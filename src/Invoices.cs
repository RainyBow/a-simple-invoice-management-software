using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

public sealed class Invoice
{
    public string Id { get; set; }
    public string FileName { get; set; }
    public string SourceFolder { get; set; }
    public string ImageHash { get; set; }
    public string DocumentHash { get; set; }
    public int Page { get; set; }
    public string Number { get; set; }
    public string Code { get; set; }
    public string Date { get; set; }
    public string Seller { get; set; }
    public decimal? Amount { get; set; }
    public string OcrText { get; set; }
    public string OcrWarning { get; set; }
    public bool Reviewed { get; set; }
    public int RecognitionVersion { get; set; }
    public bool Printed { get; set; }
    public bool Included { get; set; }
    public bool? AttachmentOverride { get; set; }
    public bool DetectedAttachment { get; set; }
    public string RelatedInvoiceId { get; set; }

    public string Source { get { return FileName + (Page > 0 ? " · 第 " + Page + " 页" : ""); } }
    public bool IsAttachment { get { return AttachmentOverride ?? DetectedAttachment; } }
    public decimal? BillableAmount { get { return IsAttachment ? null : Amount; } }
    public bool NeedsReview { get { return !IsAttachment && (!Amount.HasValue || String.IsNullOrEmpty(Number) ||
        String.IsNullOrEmpty(Date) || String.IsNullOrEmpty(Seller) || (!Reviewed && !String.IsNullOrEmpty(OcrWarning))); } }
    public string ReviewReason
    {
        get
        {
            if (!NeedsReview) return "";
            var reasons = new List<string>();
            if (!Amount.HasValue) reasons.Add("金额未识别");
            if (String.IsNullOrEmpty(Number)) reasons.Add("发票号码未识别");
            if (String.IsNullOrEmpty(Date)) reasons.Add("开票日期未识别");
            if (String.IsNullOrEmpty(Seller)) reasons.Add("销售方未识别");
            if (!Reviewed && !String.IsNullOrEmpty(OcrWarning)) reasons.Add(OcrWarning);
            return String.Join("、", reasons);
        }
    }
}

internal sealed class InvoiceStore
{
    private readonly string index;
    private readonly string images;
    private readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = Int32.MaxValue };
    public readonly List<Invoice> Items;

    public InvoiceStore(string root)
    {
        index = Path.Combine(root, "invoices.json");
        images = Path.Combine(root, "images");
        Directory.CreateDirectory(images);
        Items = File.Exists(index) ? json.Deserialize<List<Invoice>>(File.ReadAllText(index)) : new List<Invoice>();
    }

    public string ImagePath(Invoice item) { return Path.Combine(images, item.Id + ".png"); }

    public void Save()
    {
        string pending = index + ".tmp";
        File.WriteAllText(pending, json.Serialize(Items), new UTF8Encoding(false));
        if (File.Exists(index)) File.Replace(pending, index, null);
        else File.Move(pending, index);
    }

    public void Commit(List<Invoice> added)
    {
        var seen = new HashSet<string>(Items.SelectMany(InvoiceFields.DuplicateKeys));
        foreach (var item in added)
        {
            bool repeated = false;
            foreach (string key in InvoiceFields.DuplicateKeys(item))
                if (!seen.Add(key)) repeated = true;
            if (repeated) item.Included = false;
        }
        Items.AddRange(added);
        try { Save(); }
        catch
        {
            Items.RemoveRange(Items.Count - added.Count, added.Count);
            foreach (Invoice item in added) DiscardImage(item);
            throw;
        }
    }

    public void DiscardImage(Invoice item)
    {
        try { File.Delete(ImagePath(item)); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

internal static class InvoiceFields
{
    private const string Money = @"[+\-−－]?[¥￥]?[+\-−－]?\d[\d,，]*\.\d{2}(?!\d)";
    private static readonly Regex DatePattern = new Regex(@"(20\d{2})[年./-](\d{1,2})[月./-](\d{1,2})日?");
    private static readonly Regex IssueDatePattern = new Regex(@"开票日期[:：·.]*(?:\n)?");
    private static readonly Regex NumberPattern = new Regex(@"(?:发票号码|票据号码|票号)[:·.]*\n?[:·.]*(\d{20}|\d{8})(?!\d)");
    private static readonly Regex CodePattern = new Regex(@"发票代码[:：]?(?:\n)?(\d{12}|\d{10})(?!\d)");

    public static void Read(Invoice item, string text, bool textLayer = false)
    {
        item.OcrText = text;
        string compact = Regex.Replace(text.Normalize(NormalizationForm.FormKC), @"[^\S\r\n]+", "").Replace("\r", "");
        item.Number = NumberPattern.Match(compact).Groups[1].Value;
        item.Code = CodePattern.Match(compact).Groups[1].Value;
        item.Date = ReadIssueDate(compact);
        item.Seller = ReadSeller(compact);
        string amounts = Regex.Replace(compact, @"(?<=\d)[·•‧。．](?=\d)", ".");
        amounts = Regex.Replace(amounts, @"(?<=\d)&(?=\d{2}(?!\d))", ".");
        item.Amount = ReadAmount(amounts, textLayer);
    }

    public static string ReadIssueDate(string text)
    {
        string compact = Regex.Replace(text.Normalize(NormalizationForm.FormKC), @"[^\S\n]+", "");
        Match label = IssueDatePattern.Match(compact);
        Match date = label.Success ? DatePattern.Match(compact.Substring(label.Index + label.Length)) : DatePattern.Match(compact);
        DateTime issue;
        if (date.Success && (!label.Success || date.Index == 0) &&
            DateTime.TryParseExact(date.Groups[1].Value + "-" + date.Groups[2].Value + "-" +
            date.Groups[3].Value, "yyyy-M-d", CultureInfo.InvariantCulture, DateTimeStyles.None, out issue))
            return issue.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return null;
    }

    private static string ReadSeller(string text)
    {
        if (IsRailTicket(text))
        {
            string passenger = ReadPassenger(text);
            return passenger == null ? null : "火车票--" + passenger;
        }

        const string value = @"([\p{L}\d（）()·&、\-]{2,70}?)";
        const string end = @"(?=(?:(?:购(?:买方|方)?|销售方|销方|销)?名称[:!]|统一社会信用|纳税人识别号|地址|电话|$|\n))";
        // Both labels on a single row identify the buyer on the left and seller on the right.
        foreach (string row in text.Split('\n'))
        {
            var names = Regex.Matches(row, @"(?<!项目)(?:(购(?:买方|方)?)?名称)[:!]" + value + end);
            if (names.Count == 2 && !names[1].Groups[1].Success)
                return names[1].Groups[2].Value;
        }

        Match explicitName = Regex.Match(text, @"(?:(?:销售方|销方|收款方)(?:信息)?(?:[:!]?\n?名称[:!]|:)|(?<!购)销名称[:!])\n?" + value + end);
        if (explicitName.Success) return explicitName.Groups[1].Value;

        Match buyer = Regex.Match(text, @"购(?:买方|方)?名称[:!]" + value + end);
        var unlabelled = Regex.Matches(text, @"^名称[:!]" + value + end, RegexOptions.Multiline);
        if (buyer.Success && unlabelled.Count == 1)
            return unlabelled[0].Groups[1].Value;
        return null;
    }

    public static bool IsRailTicket(string text)
    {
        return Regex.IsMatch(text ?? "", @"铁\s*路\s*电\s*子\s*客\s*票|电\s*子\s*客\s*票\s*号|中\s*国\s*铁\s*路\s*祝\s*您\s*旅\s*途");
    }

    private static string ReadPassenger(string text)
    {
        const string name = @"[\p{IsCJKUnifiedIdeographs}·]{2,12}";
        const string maskedId = @"[\dA-Z]{5,14}\*{3,10}[\dX]{2,6}";
        Match passenger = Regex.Match(text, @"乘车人(?:姓名)?:\n?(" + name + @")(?=$|\n|证件|身份证)");
        if (!passenger.Success)
            passenger = Regex.Match(text, @"^" + maskedId + "(" + name + ")$", RegexOptions.Multiline);
        if (!passenger.Success)
            passenger = Regex.Match(text, @"^(" + name + @")\n" + maskedId + "$", RegexOptions.Multiline);
        if (!passenger.Success)
            passenger = Regex.Match(text, @"^" + maskedId + "\n(" + name + @")\n电子客票号", RegexOptions.Multiline);
        if (!passenger.Success || Regex.IsMatch(passenger.Groups[1].Value, @"等座|无座|卧铺|补票|乘车|客票|身份证"))
            return null;
        return passenger.Groups[1].Value;
    }

    private static decimal? ReadAmount(string text, bool textLayer)
    {
        var amounts = new HashSet<decimal>();
        Collect(amounts, text, @"小写[)\]〕冫]?:?\n?[Yy]?(" + Money + ")");
        const string financial = @"[负零〇壹贰貳叁參肆伍陆陸柒捌玖拾佰仟万萬亿億元圆圓元角分整正]";
        const string uppercaseLabel = @"价[税说][合今]计[(〈]?大[写§][)冫]?";
        Match uppercase = Regex.Match(text, uppercaseLabel + @":?\n?(" + financial + "+)");
        decimal words = 0m;
        bool hasWords = uppercase.Success && ParseUppercase(uppercase.Groups[1].Value, out words);
        if (!hasWords && !textLayer)
        {
            Match adjacent = Regex.Match(text, @"(?:^|\n)[.·》¥*]*(" + financial + @"+)\n" + uppercaseLabel);
            hasWords = adjacent.Success && ParseUppercase(adjacent.Groups[1].Value, out words);
        }
        if (amounts.Count == 1) return !hasWords || amounts.Single() == words ? (decimal?)amounts.Single() : null;
        if (amounts.Count > 1) return null;
        if (hasWords) return words;

        const string labels = @"(?:实付金额|实收金额|票价|票款|应付金额|金额合计|合计(?=\d[\d,.]*元))[:：]?";
        Collect(amounts, text, labels + @"\n?(" + Money + ")");
        if (amounts.Count == 1) return amounts.Single();
        if (amounts.Count > 1) return null;

        if (textLayer) return null;

        Collect(amounts, text, @"价税合计\(?[:：]?(?:\n)?(" + Money + ")");
        if (amounts.Count == 1) return amounts.Single();
        if (amounts.Count > 1) return null;

        // Standard VAT invoices print two currency amounts immediately after the subtotal label.
        Match subtotal = Regex.Match(text, @"(?:^|\n)合计[:：]?([¥￥]" + Money + @")([¥￥]" + Money + @"|\*{3})(?:\n|$)");
        decimal net, tax = 0;
        if (subtotal.Success && ParseMoney(subtotal.Groups[1].Value, out net) &&
            (subtotal.Groups[2].Value == "***" || ParseMoney(subtotal.Groups[2].Value, out tax)))
            return net + tax;

        string[] marked = Regex.Matches(text, @"[+\-−－]?[¥￥][+\-−－]?\d[\d,，]*\.\d{2}(?!\d)")
            .Cast<Match>().Select(m => m.Value).Distinct().ToArray();
        decimal only;
        return marked.Length == 1 && ParseMoney(marked[0], out only) ? (decimal?)only : null;
    }

    private static bool ParseUppercase(string text, out decimal amount)
    {
        amount = 0m;
        if (text.Length < 2 || "整正角分".IndexOf(text[text.Length - 1]) < 0) return false;
        decimal whole = 0, section = 0, digit = 0, fraction = 0;
        bool hasYuan = text.IndexOfAny(new[] { '元', '圆', '圓' }) >= 0;
        bool pending = false;
        foreach (char c in text)
        {
            int index = "零壹贰叁肆伍陆柒捌玖".IndexOf(c);
            if (index < 0) index = "〇壹貳參肆伍陸柒捌玖".IndexOf(c);
            if (index >= 0)
            {
                if (pending && digit != 0) return false;
                digit = index;
                pending = true;
                continue;
            }
            switch (c)
            {
                case '拾': section += (pending ? digit : 1) * 10; break;
                case '佰': if (!pending) return false; section += digit * 100; break;
                case '仟': if (!pending) return false; section += digit * 1000; break;
                case '万': case '萬': whole += (section + digit) * 10000; section = 0; break;
                case '亿': case '億': whole = (whole + section + digit) * 100000000; section = 0; break;
                case '元': case '圆': case '圓': whole += section + digit; section = 0; break;
                case '角': if (!pending) return false; fraction += digit / 10; break;
                case '分': if (!pending) return false; fraction += digit / 100; break;
                case '整': case '正':
                    if (!hasYuan) { whole += section + digit; section = 0; }
                    break;
            }
            digit = 0;
            pending = false;
        }
        amount = (whole + fraction) * (text[0] == '负' ? -1 : 1);
        return (whole != 0 || fraction != 0 || text.StartsWith("零", StringComparison.Ordinal)) &&
            amount >= -999999999999m && amount <= 999999999999m;
    }

    private static void Collect(HashSet<decimal> values, string text, string pattern)
    {
        foreach (Match match in Regex.Matches(text, pattern))
        {
            decimal amount;
            if (ParseMoney(match.Groups[1].Value, out amount)) values.Add(amount);
        }
    }

    public static bool ParseMoney(string text, out decimal amount)
    {
        return Decimal.TryParse(text.Normalize(NormalizationForm.FormKC).Replace("¥", "").Replace("−", "-").Trim(),
            NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowThousands,
            CultureInfo.InvariantCulture, out amount) && amount >= -999999999999m && amount <= 999999999999m;
    }

    public static string Digest(Stream stream)
    {
        using (var sha = SHA256.Create()) return Convert.ToBase64String(sha.ComputeHash(stream));
    }

    public static IEnumerable<string> DuplicateKeys(Invoice item)
    {
        if (!String.IsNullOrEmpty(item.DocumentHash)) yield return "file:" + item.DocumentHash + ":" + item.Page;
        if (!String.IsNullOrEmpty(item.ImageHash)) yield return "image:" + item.ImageHash;
        if (item.IsAttachment || String.IsNullOrEmpty(item.Number)) yield break;
        if (item.Number.Length == 20) yield return "id:" + item.Number;
        if (item.Number.Length == 8 && !String.IsNullOrEmpty(item.Code)) yield return "id:" + item.Code + ":" + item.Number;
    }
}

internal static class InvoiceLinks
{
    public static bool DetectAttachment(string fileName, string ocr)
    {
        const string title = @"行程(?:报销)?(?:清单|明细|单)|乘车(?:清单|明细)|(?:发票|货物|服务|销货)(?:明细)?清单";
        if (Regex.IsMatch(fileName, title)) return true;
        if (String.IsNullOrEmpty(ocr)) return false;
        string heading = Regex.Replace(String.Join("", ocr.Split('\n').Take(10)), @"\s+", "");
        return Regex.IsMatch(heading, title) && !Regex.IsMatch(heading, @"电子发票|增值税(?:专用|普通)发票");
    }

    public static Invoice Resolve(Invoice attachment, IEnumerable<Invoice> library)
    {
        var invoices = library.Where(i => !i.IsAttachment).ToArray();
        if (attachment.RelatedInvoiceId != null)
            return invoices.FirstOrDefault(i => i.Id == attachment.RelatedInvoiceId);
        string text = Regex.Replace((attachment.OcrText ?? "") + "\n" + attachment.FileName, @"[^\S\r\n]+", "");
        var numbered = DistinctInvoices(invoices.Where(i => !String.IsNullOrEmpty(i.Number) &&
            Regex.IsMatch(text, @"(?<!\d)" + Regex.Escape(i.Number) + @"(?!\d)"))).Take(2).ToArray();
        if (numbered.Length == 1) return numbered[0];
        if (numbered.Length > 1) return null;

        string provider = Provider(attachment);
        if (provider == null || !attachment.Amount.HasValue || String.IsNullOrEmpty(attachment.SourceFolder)) return null;
        var matching = DistinctInvoices(invoices.Where(i => i.Amount == attachment.Amount && Provider(i) == provider &&
            String.Equals(i.SourceFolder, attachment.SourceFolder, StringComparison.OrdinalIgnoreCase))).Take(2).ToArray();
        return matching.Length == 1 ? matching[0] : null;
    }

    private static IEnumerable<Invoice> DistinctInvoices(IEnumerable<Invoice> invoices)
    {
        var known = new HashSet<string>();
        foreach (Invoice invoice in invoices)
        {
            bool repeated = false;
            foreach (string key in InvoiceFields.DuplicateKeys(invoice))
                if (!known.Add(key)) repeated = true;
            if (!repeated) yield return invoice;
        }
    }

    private static string Provider(Invoice item)
    {
        string text = item.FileName + item.Seller + Regex.Replace(item.OcrText ?? "", @"[^\S\r\n]+", "");
        return new[] { "滴滴", "高德", "曹操", "享道", "首汽", "T3出行", "花小猪" }
            .FirstOrDefault(label => text.IndexOf(label, StringComparison.OrdinalIgnoreCase) >= 0);
    }
}
