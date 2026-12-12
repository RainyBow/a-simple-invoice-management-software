using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Windows.Data.Pdf;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage;
using Windows.Storage.Streams;

internal sealed class InvoiceImporter
{
    public const int RecognitionVersion = 3;
    private const int ImageLimit = 3000;
    private readonly InvoiceStore store;
    private readonly OcrEngine engine;
    private readonly OcrEngine digitEngine;
    public readonly string Warning;

    public InvoiceImporter(InvoiceStore store)
    {
        this.store = store;
        try
        {
            var language = new Language("zh-Hans");
            if (OcrEngine.IsLanguageSupported(language)) engine = OcrEngine.TryCreateFromLanguage(language);
            if (engine == null)
            {
                Warning = "本机缺少简体中文 OCR 组件。可在 Windows 语言选项中添加简体中文的光学字符识别，或手工核对。";
                engine = OcrEngine.TryCreateFromUserProfileLanguages();
            }
        }
        catch (Exception ex) { Warning = "Windows OCR 无法启动：" + ex.Message; }
        try
        {
            var english = new Language("en-US");
            if (OcrEngine.IsLanguageSupported(english)) digitEngine = OcrEngine.TryCreateFromLanguage(english);
        }
        catch (Exception) { /* The localized recognizer can still read the heading. */ }
    }

    public async Task<List<Invoice>> Import(string path, Action<int, int> report)
    {
        string hash;
        using (var stream = File.OpenRead(path)) hash = await Task.Run(() => InvoiceFields.Digest(stream));
        var added = new List<Invoice>();
        string name = Path.GetFileName(path);
        string folder = Path.GetDirectoryName(path);
        try
        {
            if (String.Equals(Path.GetExtension(path), ".pdf", StringComparison.OrdinalIgnoreCase))
            {
                StorageFile file = await StorageFile.GetFileFromPathAsync(path).AsTask();
                PdfDocument pdf = await PdfDocument.LoadFromFileAsync(file).AsTask();
                string[] text = await Task.Run(() => PdfText.Read(path));
                for (uint index = 0; index < pdf.PageCount; index++)
                {
                    report((int)index + 1, (int)pdf.PageCount);
                    using (PdfPage page = pdf.GetPage(index))
                    using (var memory = new InMemoryRandomAccessStream())
                    {
                        var options = new PdfPageRenderOptions();
                        if (page.Size.Width >= page.Size.Height) options.DestinationWidth = ImageLimit;
                        else options.DestinationHeight = ImageLimit;
                        await page.RenderToStreamAsync(memory, options).AsTask();
                        memory.Seek(0);
                        using (Stream stream = memory.AsStreamForRead())
                        using (Image image = Image.FromStream(stream))
                        using (Bitmap bitmap = Normalize(image))
                            added.Add(await Process(bitmap, name, hash, (int)index + 1, text.ElementAtOrDefault((int)index)));
                    }
                }
            }
            else
            {
                using (Image image = Image.FromFile(path))
                {
                    FrameDimension dimension = image.FrameDimensionsList.Contains(FrameDimension.Page.Guid) ? FrameDimension.Page : null;
                    int count = dimension == null ? 1 : image.GetFrameCount(dimension);
                    for (int index = 0; index < count; index++)
                    {
                        report(index + 1, count);
                        if (dimension != null) image.SelectActiveFrame(dimension, index);
                        using (Bitmap bitmap = Normalize(image))
                            added.Add(await Process(bitmap, name, hash, count > 1 ? index + 1 : 0));
                    }
                }
            }
            bool documentIsAttachment = added.Count > 0 && InvoiceLinks.DetectAttachment(name, added[0].OcrText);
            foreach (Invoice item in added)
            {
                item.SourceFolder = folder;
                item.DetectedAttachment = documentIsAttachment || InvoiceLinks.DetectAttachment(name, item.OcrText);
            }
            store.Commit(added);
            return added;
        }
        catch
        {
            foreach (var item in added) store.DiscardImage(item);
            throw;
        }
    }

    private async Task<Invoice> Process(Bitmap bitmap, string name, string documentHash, int page, string pdfText = null)
    {
        var best = new Invoice { Id = Guid.NewGuid().ToString("N"), FileName = name, DocumentHash = documentHash,
            Page = page, Included = true, RecognitionVersion = RecognitionVersion };
        int chosenRotation = 0;
        try
        {
            using (var bytes = new MemoryStream())
            {
                bitmap.Save(bytes, ImageFormat.Png);
                bytes.Position = 0;
                best.ImageHash = InvoiceFields.Digest(bytes);
            }

            var fields = new Invoice();
            if (!String.IsNullOrWhiteSpace(pdfText)) InvoiceFields.Read(fields, pdfText, true);
            if (MissingFields(fields) && engine != null)
            {
                try
                {
                    Invoice recognized = await RecognizeFields(bitmap);
                    chosenRotation = recognized.Page;
                    Merge(fields, recognized);
                    if (!String.IsNullOrEmpty(recognized.OcrText) && recognized.OcrText != pdfText)
                        fields.OcrText = String.IsNullOrEmpty(pdfText) ? recognized.OcrText : pdfText + "\n\n" + recognized.OcrText;
                    if (MissingFields(fields)) best.OcrWarning = Warning;
                }
                catch (Exception ex) { best.OcrWarning = "OCR 识别失败：" + ex.Message; }
            }
            else if (MissingFields(fields)) best.OcrWarning = Warning;
            Merge(best, fields);
            best.OcrText = fields.OcrText;

            if (chosenRotation > 0 && String.IsNullOrWhiteSpace(pdfText)) bitmap.RotateFlip((RotateFlipType)chosenRotation);
            bitmap.Save(store.ImagePath(best), ImageFormat.Png);
            return best;
        }
        catch
        {
            store.DiscardImage(best);
            throw;
        }
    }

    public async Task Refresh(Invoice item)
    {
        if (item.RecognitionVersion >= RecognitionVersion) return;
        var fields = new Invoice();
        if (item.Page > 0 && !String.IsNullOrEmpty(item.DocumentHash) && !String.IsNullOrEmpty(item.SourceFolder) &&
            String.Equals(Path.GetExtension(item.FileName), ".pdf", StringComparison.OrdinalIgnoreCase))
        {
            string path = Path.Combine(item.SourceFolder, item.FileName);
            string[] pdfText = await Task.Run(() =>
            {
                if (!File.Exists(path)) return new string[0];
                using (Stream source = File.OpenRead(path))
                    return InvoiceFields.Digest(source) == item.DocumentHash ? PdfText.Read(path) : new string[0];
            });
            string text = pdfText.ElementAtOrDefault(item.Page - 1);
            if (!String.IsNullOrWhiteSpace(text)) InvoiceFields.Read(fields, text, true);
        }

        var previous = new Invoice();
        if (!String.IsNullOrEmpty(item.OcrText)) InvoiceFields.Read(previous, item.OcrText);
        if (String.IsNullOrEmpty(fields.OcrText)) fields.OcrText = previous.OcrText;
        if (!item.IsAttachment && MissingFields(fields) && engine != null && File.Exists(store.ImagePath(item)))
        {
            using (var bitmap = new Bitmap(store.ImagePath(item)))
            {
                Invoice recognized = await RecognizeFields(bitmap);
                Merge(fields, recognized);
                if (!String.IsNullOrEmpty(recognized.OcrText) && recognized.OcrText != fields.OcrText)
                    fields.OcrText = String.IsNullOrEmpty(fields.OcrText) ? recognized.OcrText : fields.OcrText + "\n\n" + recognized.OcrText;
            }
        }
        Merge(fields, previous);
        Merge(fields, item);
        if (item.Reviewed)
        {
            Merge(item, fields);
            item.OcrText = fields.OcrText;
            item.RecognitionVersion = RecognitionVersion;
            return;
        }
        item.Amount = fields.Amount;
        item.Number = fields.Number;
        item.Code = fields.Code;
        item.Date = fields.Date;
        item.Seller = fields.Seller;
        item.OcrText = fields.OcrText;
        if (!MissingFields(fields)) item.OcrWarning = null;
        item.RecognitionVersion = RecognitionVersion;
    }

    private async Task<Invoice> RecognizeFields(Bitmap bitmap)
    {
        var best = new Invoice();
        using (Bitmap sample = OcrSample(bitmap, (int)OcrEngine.MaxImageDimension))
        {
            for (int rotation = 0; rotation < 4; rotation++)
            {
                if (rotation > 0) sample.RotateFlip(RotateFlipType.Rotate90FlipNone);
                var fields = new Invoice { Page = rotation };
                InvoiceFields.Read(fields, await Recognize(sample));
                if (rotation == 0 || Score(fields) > Score(best)) best = fields;
                if (Score(best) >= 7) break;
            }
        }
        if (MissingFields(best))
            await ReadElectronicInvoiceRegions(bitmap, best);
        return best;
    }

    private async Task ReadElectronicInvoiceRegions(Bitmap bitmap, Invoice best)
    {
        using (Bitmap upright = (Bitmap)bitmap.Clone())
        {
            upright.RotateFlip((RotateFlipType)best.Page);
            double aspect = (double)upright.Width / upright.Height;
            if (aspect < 1.35 || aspect > 1.70 || InvoiceFields.IsRailTicket(best.OcrText))
            {
                await ReadGenericHeading(upright, best);
                return;
            }

            string heading = await RecognizeRegion(upright, .728, .053, .98, .163, 5, engine);
            string compact = Regex.Replace(heading, @"\s+", "");
            if (!compact.Contains("发票号码") || !Regex.IsMatch(compact, @"开票日期|开日期"))
            {
                await ReadGenericHeading(upright, best);
                return;
            }
            var header = new Invoice();
            InvoiceFields.Read(header, heading);

            if (String.IsNullOrEmpty(best.Number))
            {
                best.Number = header.Number;
                if (String.IsNullOrEmpty(best.Number) && digitEngine != null)
                {
                    string number = await RecognizeRegion(upright, .802, .066, .97, .113, 3, digitEngine);
                    Match digits = Regex.Match(Regex.Replace(number, @"\s+", ""), @"^[^\d\p{L}]*([0-9]{20})[^\d\p{L}]*$");
                    if (digits.Success) best.Number = digits.Groups[1].Value;
                }
            }

            if (String.IsNullOrEmpty(best.Date))
            {
                string date = await RecognizeRegion(upright, .80, .111, .97, .156, 5, engine);
                best.Date = header.Date ?? InvoiceFields.ReadIssueDate(date);
            }

            string seller = await RecognizeRegion(upright, .531, .215, .975, .292, 5, engine);
            Match name = Regex.Match(Regex.Replace(seller.Normalize(System.Text.NormalizationForm.FormKC), @"[^\S\n]+", ""),
                @"^名称[:!]([\p{L}0-9()·&、\-]{2,70})$", RegexOptions.Multiline);
            if (name.Success) best.Seller = name.Groups[1].Value;
        }
    }

    private async Task ReadGenericHeading(Bitmap upright, Invoice best)
    {
        if (!String.IsNullOrEmpty(best.Number)) return;
        string text = await RecognizeRegion(upright, .5, 0, 1, .2, 2, engine);
        var heading = new Invoice();
        InvoiceFields.Read(heading, text);
        best.Number = heading.Number;
    }

    private async Task<string> RecognizeRegion(Bitmap bitmap, double left, double top, double right, double bottom,
        int scale, OcrEngine recognizer)
    {
        var source = Rectangle.FromLTRB((int)(bitmap.Width * left), (int)(bitmap.Height * top),
            (int)(bitmap.Width * right), (int)(bitmap.Height * bottom));
        const int padding = 22;
        float fit = Math.Min(scale, ((int)OcrEngine.MaxImageDimension - padding * 2f) / Math.Max(source.Width, source.Height));
        int width = Math.Max(1, (int)(source.Width * fit)), height = Math.Max(1, (int)(source.Height * fit));
        using (Bitmap crop = bitmap.Clone(source, PixelFormat.Format24bppRgb))
        using (Bitmap sample = OcrResize.Enlarge(crop, width, height, padding))
            return await Recognize(sample, recognizer);
    }

    private static bool MissingFields(Invoice invoice)
    {
        return !invoice.Amount.HasValue || String.IsNullOrEmpty(invoice.Number) ||
            String.IsNullOrEmpty(invoice.Date) || String.IsNullOrEmpty(invoice.Seller);
    }

    private static void Merge(Invoice target, Invoice fallback)
    {
        target.Amount = target.Amount ?? fallback.Amount;
        if (String.IsNullOrEmpty(target.Number)) target.Number = fallback.Number;
        if (String.IsNullOrEmpty(target.Code)) target.Code = fallback.Code;
        if (String.IsNullOrEmpty(target.Date)) target.Date = fallback.Date;
        if (String.IsNullOrEmpty(target.Seller)) target.Seller = fallback.Seller;
    }

    private static Bitmap OcrSample(Bitmap bitmap, int limit)
    {
        int longest = Math.Max(bitmap.Width, bitmap.Height);
        return Normalize(bitmap, Math.Min(limit, Math.Max(1800, longest)), true);
    }

    private async Task<string> Recognize(Bitmap bitmap, OcrEngine recognizer = null)
    {
        using (var bytes = new MemoryStream())
        {
            bitmap.Save(bytes, ImageFormat.Bmp);
            bytes.Position = 0;
            using (IRandomAccessStream stream = bytes.AsRandomAccessStream())
            {
                BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream).AsTask();
                using (SoftwareBitmap image = await decoder.GetSoftwareBitmapAsync(
                    BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore).AsTask())
                {
                    OcrResult result = await (recognizer ?? engine).RecognizeAsync(image).AsTask();
                    var lines = result.Lines.OrderBy(line => line.Words.Count == 0 ? 0 : line.Words[0].BoundingRect.Top)
                        .Select(line => line.Text);
                    return String.Join("\n", lines);
                }
            }
        }
    }

    private static int Score(Invoice fields)
    {
        return (fields.Amount.HasValue ? 4 : 0) + (!String.IsNullOrEmpty(fields.Number) ? 3 : 0) +
            (!String.IsNullOrEmpty(fields.Date) ? 1 : 0) + (!String.IsNullOrEmpty(fields.Seller) ? 1 : 0);
    }

    private static Bitmap Normalize(Image image, int limit = ImageLimit, bool enlarge = false)
    {
        const int orientationId = 0x0112;
        if (Array.IndexOf(image.PropertyIdList, orientationId) >= 0)
        {
            byte orientation = image.GetPropertyItem(orientationId).Value[0];
            var transforms = new[] { RotateFlipType.RotateNoneFlipNone, RotateFlipType.RotateNoneFlipNone,
                RotateFlipType.RotateNoneFlipX, RotateFlipType.Rotate180FlipNone, RotateFlipType.Rotate180FlipX,
                RotateFlipType.Rotate90FlipX, RotateFlipType.Rotate90FlipNone, RotateFlipType.Rotate270FlipX,
                RotateFlipType.Rotate270FlipNone };
            if (orientation < transforms.Length) image.RotateFlip(transforms[orientation]);
        }
        double scale = (double)limit / Math.Max(image.Width, image.Height);
        if (!enlarge) scale = Math.Min(1, scale);
        var bitmap = new Bitmap(Math.Max(1, (int)Math.Round(image.Width * scale)),
            Math.Max(1, (int)Math.Round(image.Height * scale)), PixelFormat.Format24bppRgb);
        using (Graphics graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(Color.White);
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.DrawImage(image, new Rectangle(0, 0, bitmap.Width, bitmap.Height));
        }
        return bitmap;
    }
}
