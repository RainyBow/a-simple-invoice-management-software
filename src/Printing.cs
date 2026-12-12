using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Printing;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

internal sealed class PrintOptions
{
    public string Printer;
    public int InvoicesPerPage = 4;
    public int Copies = 1;
    public bool CutLines = true;
    public decimal Top = 10, Right = 10, Bottom = 10, Left = 10;
}

internal sealed class InvoicePrintJob
{
    [DllImport("gdi32.dll")]
    private static extern int GetDeviceCaps(IntPtr hdc, int index);

    private readonly InvoiceStore store;
    private readonly PrintOptions options;
    private readonly List<List<Invoice>> groups = new List<List<Invoice>>();
    private List<List<Invoice>> pages;
    private int pageCapacity;
    private int InvoicesPerPage { get { return options.InvoicesPerPage; } }
    private bool Landscape { get { return InvoicesPerPage == 4; } }
    public int PageCount { get { return Pages.Count; } }
    public SizeF PaperSize { get { return Landscape ? new SizeF(1169, 827) : new SizeF(827, 1169); } }
    public bool ValidMargins { get { return LayoutArea(PaperSize).Width >= 160 && LayoutArea(PaperSize).Height >= 160; } }

    public InvoicePrintJob(InvoiceStore store, IList<Invoice> items, PrintOptions options)
    {
        this.store = store;
        this.options = options;
        var linked = items.Where(item => item.IsAttachment)
            .Select(item => new { Attachment = item, Invoice = InvoiceLinks.Resolve(item, store.Items) })
            .Where(link => link.Invoice != null && items.Contains(link.Invoice)).ToList();
        var attachments = new HashSet<Invoice>(linked.Select(link => link.Attachment));
        var byInvoice = linked.ToLookup(link => link.Invoice, link => link.Attachment);
        foreach (Invoice item in items.Where(item => !attachments.Contains(item)))
        {
            var group = new List<Invoice> { item };
            group.AddRange(byInvoice[item]);
            groups.Add(group);
        }
    }

    public IReadOnlyList<IReadOnlyList<Invoice>> Pages
    {
        get
        {
            if (pageCapacity == InvoicesPerPage && pages != null) return pages;
            pageCapacity = InvoicesPerPage;
            pages = new List<List<Invoice>>();
            var chunks = new List<List<Invoice>>();
            foreach (var group in groups)
            {
                for (int offset = 0; offset < group.Count; offset += pageCapacity)
                {
                    int slots = Math.Min(pageCapacity, group.Count - offset);
                    chunks.Add(group.GetRange(offset, slots));
                }
            }
            // Reserve space for linked documents first, then fill open slots with single entries.
            foreach (var chunk in chunks.OrderByDescending(group => group.Count))
            {
                var page = pages.FirstOrDefault(p => p.Count + chunk.Count <= pageCapacity);
                if (page == null)
                {
                    page = new List<Invoice>();
                    pages.Add(page);
                }
                page.AddRange(chunk);
            }
            pages = pages.OrderByDescending(page => page.Count).ToList();
            return pages;
        }
    }

    private static float Millimeters(decimal value) { return (float)(value * 100m / 25.4m); }

    private RectangleF LayoutArea(SizeF paper)
    {
        return RectangleF.FromLTRB(Millimeters(options.Left), Millimeters(options.Top),
            paper.Width - Millimeters(options.Right), paper.Height - Millimeters(options.Bottom));
    }

    public void DrawPage(Graphics graphics, int page, SizeF paper, RectangleF? printable = null)
    {
        RectangleF area = LayoutArea(paper);
        if (printable.HasValue) area = RectangleF.Intersect(area, printable.Value);
        const float gap = 12;
        if (area.Width < 160 || area.Height < 160) throw new InvalidOperationException("页边距超出可打印范围，请调小页边距。");
        int columns = Landscape ? 2 : 1;
        int rows = InvoicesPerPage / columns;
        float width = (area.Width - (columns - 1) * gap) / columns;
        float height = (area.Height - (rows - 1) * gap) / rows;
        graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
        var items = Pages[page];
        for (int slot = 0; slot < items.Count; slot++)
        {
            var position = new RectangleF(area.X + (slot % columns) * (width + gap),
                area.Y + (slot / columns) * (height + gap), width, height);
            using (Image image = Image.FromFile(store.ImagePath(items[slot])))
                graphics.DrawImage(image, Theme.Fit(image.Size, position));
        }
        if (options.CutLines && rows > 1)
        {
            using (var pen = new Pen(Color.Gray, 0.6f) { DashPattern = new[] { 5f, 5f } })
            {
                float middleX = area.Left + area.Width / 2, middleY = area.Top + area.Height / 2;
                if (columns > 1) graphics.DrawLine(pen, middleX, area.Top, middleX, area.Bottom);
                graphics.DrawLine(pen, area.Left, middleY, area.Right, middleY);
            }
        }
    }

    public PageSettings Settings(PrinterSettings printer)
    {
        if (!printer.IsValid) throw new InvalidOperationException("所选打印机不可用。");
        var page = new PageSettings(printer);
        PaperSize a4 = printer.PaperSizes.Cast<PaperSize>().FirstOrDefault(size => size.Kind == PaperKind.A4) ??
            printer.PaperSizes.Cast<PaperSize>().FirstOrDefault(size => Math.Abs(size.Width - 827) <= 2 && Math.Abs(size.Height - 1169) <= 2);
        if (a4 == null)
            throw new InvalidOperationException("所选打印机未提供 A4 纸张。");
        page.PaperSize = a4;
        page.Landscape = Landscape;
        page.Margins = new Margins(0, 0, 0, 0);
        return page;
    }

    public RectangleF PrintableArea(PageSettings settings)
    {
        using (Graphics graphics = settings.PrinterSettings.CreateMeasurementGraphics(settings))
            return DevicePrintableArea(graphics);
    }

    private static RectangleF DevicePrintableArea(Graphics graphics)
    {
        // The job's device context has the actual orientation, offsets and printable resolution.
        const int horizontalResolution = 8, verticalResolution = 10;
        const int dpiX = 88, dpiY = 90, offsetX = 112, offsetY = 113;
        IntPtr hdc = graphics.GetHdc();
        try
        {
            float x = 100f / GetDeviceCaps(hdc, dpiX);
            float y = 100f / GetDeviceCaps(hdc, dpiY);
            return new RectangleF(GetDeviceCaps(hdc, offsetX) * x, GetDeviceCaps(hdc, offsetY) * y,
                GetDeviceCaps(hdc, horizontalResolution) * x, GetDeviceCaps(hdc, verticalResolution) * y);
        }
        finally { graphics.ReleaseHdc(hdc); }
    }

    public void Print(string output)
    {
        if (!ValidMargins) throw new InvalidOperationException("请调小页边距。");
        var printer = new PrinterSettings { PrinterName = options.Printer, Copies = 1 };
        if (!String.IsNullOrEmpty(output))
        {
            printer.PrintToFile = true;
            printer.PrintFileName = output;
        }
        using (var doc = new PrintDocument { DocumentName = "发票管理 · A4", PrinterSettings = printer,
            DefaultPageSettings = Settings(printer), OriginAtMargins = false, PrintController = new StandardPrintController() })
        {
            int page = 0;
            doc.PrintPage += delegate(object sender, PrintPageEventArgs e)
            {
                RectangleF printable = DevicePrintableArea(e.Graphics);
                e.Graphics.PageUnit = GraphicsUnit.Inch;
                e.Graphics.ScaleTransform(0.01f, 0.01f);
                e.Graphics.TranslateTransform(-printable.Left, -printable.Top);
                DrawPage(e.Graphics, page % PageCount, e.PageBounds.Size, printable);
                page++;
                e.HasMorePages = page < PageCount * options.Copies;
            };
            doc.Print();
        }
    }
}

internal sealed class PrintWindow : Form
{
    private static readonly int[] PageSizes = { 1, 2, 4 };
    private readonly PrintOptions options;
    private readonly InvoicePrintJob job;
    private readonly Panel sheet = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Mint, Margin = Padding.Empty };
    private readonly ComboBox printers = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly Label pageNumber = Theme.Label("", Theme.Emphasis, Theme.Ink);
    private readonly Label heading = Theme.Label("", Theme.Title, Theme.Ink);
    private readonly Label summary = Theme.Label("", Theme.Emphasis, Theme.Ink);
    private readonly string summaryAmount;
    private readonly int invoiceCount;
    private readonly int attachmentCount;
    private readonly Button previous = Theme.Button("上一页", 78);
    private readonly Button next = Theme.Button("下一页", 78);
    private readonly Button submit = Theme.Button("开始打印", 135, true);
    private readonly Label feedback = Theme.Label("", Theme.Small, Theme.AmberInk);
    private readonly CheckBox cut = new CheckBox { Text = "添加裁剪线", AutoSize = true, Anchor = AnchorStyles.Left };
    private RectangleF? printable;
    private int page;

    public PrintWindow(InvoiceStore store, IList<Invoice> items, PrintOptions options)
    {
        this.options = options;
        invoiceCount = items.Count(item => !item.IsAttachment);
        attachmentCount = items.Count - invoiceCount;
        int missing = items.Count(item => !item.IsAttachment && !item.Amount.HasValue);
        summaryAmount = invoiceCount > 0 && missing == invoiceCount ? "金额待核对" : Theme.Currency(items.Sum(item => item.BillableAmount ?? 0m));
        if (missing > 0 && missing < invoiceCount) summaryAmount += "  ·  " + missing + " 张缺金额";
        job = new InvoicePrintJob(store, items, options);
        Theme.Configure(this);
        Text = "打印预览";
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(1050, 685);
        MinimumSize = new Size(795, 630);
        var body = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Padding = new Padding(18) };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 308));
        Controls.Add(body);
        body.Controls.Add(Preview(), 0, 0);
        body.Controls.Add(ControlsPanel(), 1, 0);
        LoadPrinters();
        UpdatePreview();
    }

    private Control Preview()
    {
        var preview = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3, Margin = new Padding(0, 0, 14, 0) };
        preview.RowStyles.Add(new RowStyle(SizeType.Absolute, 45));
        preview.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        preview.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
        heading.Dock = DockStyle.Fill;
        preview.Controls.Add(heading, 0, 0);
        sheet.Resize += delegate { sheet.Invalidate(); };
        sheet.Paint += PaintPreview;
        preview.Controls.Add(sheet, 0, 1);
        var nav = Theme.Actions();
        nav.Anchor = AnchorStyles.None;
        pageNumber.Size = new Size(98, 36);
        pageNumber.TextAlign = ContentAlignment.MiddleCenter;
        previous.Click += delegate { page--; UpdatePreview(); };
        next.Click += delegate { page++; UpdatePreview(); };
        next.Margin = Padding.Empty;
        nav.Controls.AddRange(new Control[] { previous, pageNumber, next });
        preview.Controls.Add(nav, 0, 2);
        return preview;
    }

    private Control ControlsPanel()
    {
        var card = new TableLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty, Padding = new Padding(16),
            BackColor = Color.White, ColumnCount = 2, RowCount = 13 };
        card.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 78));
        card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        AddHeading(card, 0, "打印设置", 42);
        printers.Dock = DockStyle.Fill;
        printers.SelectedIndexChanged += delegate { options.Printer = printers.SelectedItem as string; UpdatePreview(); };
        AddSetting(card, 1, "打印机", printers);
        AddSetting(card, 2, "份数", Numeric(options.Copies, 1, 99, value => options.Copies = (int)value, false));
        var layout = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
        layout.Items.AddRange(new object[] { "每页 1 张 · A4 纵向", "每页 2 张 · A4 纵向", "每页 4 张 · A4 横向" });
        layout.SelectedIndex = Array.IndexOf(PageSizes, options.InvoicesPerPage);
        layout.SelectedIndexChanged += delegate { options.InvoicesPerPage = PageSizes[layout.SelectedIndex]; page = 0; UpdatePreview(); };
        AddSetting(card, 3, "版式", layout);
        AddHeading(card, 4, "页边距（毫米）", 38);
        AddSetting(card, 5, "上", Numeric(options.Top, 0, 100, value => options.Top = value));
        AddSetting(card, 6, "右", Numeric(options.Right, 0, 100, value => options.Right = value));
        AddSetting(card, 7, "下", Numeric(options.Bottom, 0, 100, value => options.Bottom = value));
        AddSetting(card, 8, "左", Numeric(options.Left, 0, 100, value => options.Left = value));
        cut.Checked = options.CutLines;
        cut.CheckedChanged += delegate { options.CutLines = cut.Checked; UpdatePreview(); };
        AddFullRow(card, 9, cut, new RowStyle(SizeType.Absolute, 36));
        feedback.Dock = DockStyle.Fill;
        feedback.AutoEllipsis = false;
        AddFullRow(card, 10, feedback, new RowStyle(SizeType.Percent, 100));

        summary.Dock = DockStyle.Fill;
        AddFullRow(card, 11, summary, new RowStyle(SizeType.Absolute, 56));
        var actions = Theme.Actions();
        actions.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
        var close = Theme.Button("关闭", 84);
        close.DialogResult = DialogResult.Cancel;
        submit.Click += Submit;
        actions.Controls.AddRange(new Control[] { close, submit });
        AddFullRow(card, 12, actions, new RowStyle(SizeType.Absolute, 44));
        CancelButton = close;
        return card;
    }

    private static void AddSetting(TableLayoutPanel card, int row, string caption, Control control)
    {
        card.RowStyles.Add(new RowStyle(SizeType.Absolute, 35));
        var label = Theme.Label(caption, Theme.Body, Theme.Muted);
        label.Dock = DockStyle.Fill;
        control.AccessibleName = caption;
        card.Controls.Add(label, 0, row);
        card.Controls.Add(control, 1, row);
    }

    private static void AddHeading(TableLayoutPanel card, int row, string caption, int height)
    {
        var heading = Theme.Label(caption, Theme.Emphasis, Theme.Ink);
        heading.Dock = DockStyle.Fill;
        AddFullRow(card, row, heading, new RowStyle(SizeType.Absolute, height));
    }

    private static void AddFullRow(TableLayoutPanel card, int row, Control control, RowStyle style)
    {
        card.RowStyles.Add(style);
        card.Controls.Add(control, 0, row);
        card.SetColumnSpan(control, 2);
    }

    private NumericUpDown Numeric(decimal value, int min, int max, Action<decimal> changed, bool fractional = true)
    {
        var control = new NumericUpDown { Minimum = min, Maximum = max, DecimalPlaces = fractional ? 1 : 0,
            Value = value, Width = 102, Anchor = AnchorStyles.Left };
        control.ValueChanged += delegate { changed(control.Value); UpdatePreview(); };
        return control;
    }

    private void LoadPrinters()
    {
        try
        {
            printers.Items.AddRange(PrinterSettings.InstalledPrinters.Cast<string>().ToArray());
            string preferred = options.Printer ?? new PrinterSettings().PrinterName;
            if (printers.Items.Contains(preferred)) printers.SelectedItem = preferred;
            else if (printers.Items.Count > 0) printers.SelectedIndex = 0;
        }
        catch (InvalidPrinterException) { }
    }

    private void UpdatePreview()
    {
        heading.Text = "A4 打印预览";
        cut.Enabled = options.InvoicesPerPage > 1;
        summary.Text = invoiceCount + " 张发票" + (attachmentCount > 0 ? " + " + attachmentCount + " 张清单" : "") +
            "  ·  " + job.PageCount + " 页 A4\n" + summaryAmount;
        pageNumber.Text = (page + 1) + " / " + job.PageCount;
        previous.Enabled = page > 0;
        next.Enabled = page + 1 < job.PageCount;
        printable = null;
        string error = null;
        try
        {
            if (printers.SelectedIndex < 0) error = "未找到可用打印机。";
            else printable = job.PrintableArea(job.Settings(new PrinterSettings { PrinterName = options.Printer }));
        }
        catch (Exception ex) { error = ex.Message; }
        if (!job.ValidMargins) error = "页边距过大，请调小后再打印。";
        feedback.Text = error ?? "";
        submit.Enabled = error == null;
        sheet.Invalidate();
    }

    private void PaintPreview(object sender, PaintEventArgs e)
    {
        if (sheet.Width < 60 || sheet.Height < 60) return;
        SizeF size = job.PaperSize;
        float scale = Math.Min((sheet.Width - 42) / size.Width, (sheet.Height - 42) / size.Height);
        var pageBounds = new RectangleF((sheet.Width - size.Width * scale) / 2, (sheet.Height - size.Height * scale) / 2,
            size.Width * scale, size.Height * scale);
        using (var shadow = new SolidBrush(Color.FromArgb(26, 30, 60, 42)))
            e.Graphics.FillRectangle(shadow, pageBounds.X + 4, pageBounds.Y + 5, pageBounds.Width, pageBounds.Height);
        e.Graphics.FillRectangle(Brushes.White, pageBounds);
        if (!job.ValidMargins) return;
        GraphicsState state = e.Graphics.Save();
        try
        {
            e.Graphics.TranslateTransform(pageBounds.X, pageBounds.Y);
            e.Graphics.ScaleTransform(scale, scale);
            job.DrawPage(e.Graphics, page, size, printable);
        }
        catch (Exception ex)
        {
            feedback.Text = "无法绘制预览：" + ex.Message;
            submit.Enabled = false;
        }
        finally { e.Graphics.Restore(state); }
    }

    private void Submit(object sender, EventArgs e)
    {
        string output = null;
        if (String.Equals(options.Printer, "Microsoft Print to PDF", StringComparison.OrdinalIgnoreCase))
        {
            using (var save = new SaveFileDialog { Filter = "PDF 文件|*.pdf", DefaultExt = "pdf", AddExtension = true,
                FileName = "发票-" + DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".pdf", Title = "保存打印的 PDF" })
            {
                if (save.ShowDialog(this) != DialogResult.OK) return;
                output = save.FileName;
            }
        }
        try
        {
            Cursor = Cursors.WaitCursor;
            job.Print(output);
            DialogResult = DialogResult.OK;
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "打印失败", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        finally { Cursor = Cursors.Default; }
    }
}
