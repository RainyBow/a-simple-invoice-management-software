using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static class Program
{
    [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();

    [STAThread]
    private static void Main()
    {
        EmbeddedLibraries.Register();
        SetProcessDPIAware();
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        bool firstInstance;
        using (var instance = new Mutex(true, @"Local\InvoiceDesk_53D17968", out firstInstance))
        {
            if (!firstInstance)
            {
                MessageBox.Show("发票管理已打开。", "发票管理");
                return;
            }
            try
            {
                string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InvoiceDesk");
                Application.Run(new MainWindow(new InvoiceStore(root)));
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, "发票管理", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        }
    }
}

internal sealed class MainWindow : Form
{
    private readonly InvoiceStore store;
    private readonly PrintOptions printOptions = new PrintOptions();
    private readonly DataGridView grid = new DataGridView();
    private readonly TextBox search = new TextBox();
    private readonly ComboBox filter = new ComboBox();
    private readonly CheckBox all = new CheckBox { Text = "全选当前列表", AutoSize = true };
    private readonly Label status = Theme.Label("", Theme.Small, Theme.Muted);
    private readonly Label count = Theme.Label("", Theme.Metric, Theme.Ink);
    private readonly Label total = Theme.Label("", Theme.Metric, Theme.Green);
    private readonly Label review = Theme.Label("", Theme.Metric, Theme.Ink);
    private readonly Label empty = Theme.Label("拖入发票，或点击上方按钮导入 PDF 和图片", Theme.Emphasis, Theme.Muted);
    private readonly Button add = Theme.Button("＋  导入发票", 124, true);
    private readonly Button folder = Theme.Button("导入文件夹", 112);
    private readonly Button remove = Theme.Button("删除已勾选", 116);
    private readonly Button print = Theme.Button("打印预览", 118, true);
    private readonly HashSet<Invoice> duplicates = new HashSet<Invoice>();
    private bool updating;
    private bool busy;

    public MainWindow(InvoiceStore store)
    {
        this.store = store;
        Theme.Configure(this);
        Text = "发票管理";
        ClientSize = new Size(1120, 717);
        MinimumSize = new Size(860, 575);
        StartPosition = FormStartPosition.CenterScreen;
        AllowDrop = true;
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 82));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        Controls.Add(root);
        root.Controls.Add(Header(), 0, 0);
        var body = new TableLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty, Padding = new Padding(24, 18, 24, 14), RowCount = 5 };
        body.RowStyles.Add(new RowStyle(SizeType.Absolute, 82));
        body.RowStyles.Add(new RowStyle(SizeType.Absolute, 62));
        body.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        body.RowStyles.Add(new RowStyle(SizeType.Absolute, 43));
        body.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
        root.Controls.Add(body, 0, 1);
        body.Controls.Add(Metrics(), 0, 0);
        body.Controls.Add(Toolbar(), 0, 1);
        body.Controls.Add(InvoiceList(), 0, 2);
        body.Controls.Add(SelectionBar(), 0, 3);
        body.Controls.Add(Footer(), 0, 4);
        add.Click += async delegate
        {
            using (var dialog = new OpenFileDialog { Title = "导入发票", Multiselect = true,
                Filter = "发票文件|*.pdf;*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff;*.gif|PDF|*.pdf|图片|*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff;*.gif" })
                if (dialog.ShowDialog(this) == DialogResult.OK) await ImportFiles(dialog.FileNames);
        };
        folder.Click += async delegate
        {
            using (var dialog = new FolderBrowserDialog { Description = "选择发票文件夹（包含子文件夹）", ShowNewFolderButton = false })
                if (dialog.ShowDialog(this) == DialogResult.OK) await ImportFiles(new[] { dialog.SelectedPath });
        };
        search.TextChanged += delegate { RefreshList(); };
        filter.SelectedIndexChanged += delegate { RefreshList(); };
        all.CheckedChanged += delegate { if (!updating) SelectVisible(all.Checked); };
        print.Click += delegate { OpenPrint(); };
        remove.Click += delegate { DeleteChecked(); };
        DragEnter += delegate(object sender, DragEventArgs e)
        {
            if (!busy && e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy;
        };
        DragDrop += async delegate(object sender, DragEventArgs e) { if (!busy) await ImportFiles((string[])e.Data.GetData(DataFormats.FileDrop)); };
        FormClosing += delegate(object sender, FormClosingEventArgs e) { e.Cancel = busy; };
        KeyPreview = true;
        KeyDown += delegate(object sender, KeyEventArgs e)
        {
            if (e.Control && e.KeyCode == Keys.O && add.Enabled) { e.SuppressKeyPress = true; add.PerformClick(); }
            if (e.Control && e.KeyCode == Keys.P && print.Enabled) { e.SuppressKeyPress = true; print.PerformClick(); }
        };
        status.Text = "支持 PDF、PNG、JPG、BMP、TIFF 和 GIF";
        RefreshList();
        Shown += async delegate { await RefreshRecognition(); };
    }

    private Control Header()
    {
        var header = new Panel { BackColor = Theme.Ink, Dock = DockStyle.Fill, Margin = Padding.Empty };
        var emblem = Theme.Label("\uE8A5", Theme.Symbol, Color.White);
        emblem.SetBounds(24, 20, 42, 42);
        emblem.BackColor = Theme.Green;
        emblem.TextAlign = ContentAlignment.MiddleCenter;
        var title = Theme.Label("发票管理", Theme.Title, Color.White);
        title.SetBounds(80, 11, 220, 38);
        var subtitle = Theme.Label("导入、核对与打印", Theme.Small, Color.FromArgb(190, 216, 201));
        subtitle.SetBounds(82, 50, 245, 20);
        header.Controls.AddRange(new Control[] { emblem, title, subtitle });
        return header;
    }

    private Control Metrics()
    {
        var metrics = new TableLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty, ColumnCount = 3 };
        metrics.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 30));
        metrics.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 40));
        metrics.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 30));
        metrics.Controls.Add(Card("已勾选（发票和清单）", count, Color.White, true), 0, 0);
        metrics.Controls.Add(Card("勾选金额合计", total, Theme.Mint, true), 1, 0);
        metrics.Controls.Add(Card("待核对", review, Color.White, false), 2, 0);
        return metrics;
    }

    private static Control Card(string caption, Label value, Color color, bool gap)
    {
        var card = new Panel { BackColor = color, Dock = DockStyle.Fill, Margin = new Padding(0, 0, gap ? 12 : 0, 0) };
        var name = Theme.Label(caption, Theme.Small, Theme.Muted);
        name.SetBounds(16, 9, 190, 22);
        value.SetBounds(14, 30, 240, 45);
        value.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;
        card.Controls.AddRange(new Control[] { name, value });
        card.Resize += delegate { value.Width = Math.Max(40, card.ClientSize.Width - 28); };
        return card;
    }

    private Control Toolbar()
    {
        var bar = new TableLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty, ColumnCount = 3, Padding = new Padding(0, 13, 0, 8) };
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var actions = Theme.Actions();
        actions.Controls.AddRange(new Control[] { add, folder });
        bar.Controls.Add(actions, 0, 0);
        var lookup = Theme.Actions();
        var label = Theme.Label("搜索", Theme.Small, Theme.Muted);
        label.Size = new Size(36, 34);
        search.Width = 170;
        search.Margin = new Padding(0, 6, 8, 0);
        search.AccessibleName = "搜索发票文件名、号码或销售方";
        filter.Width = 112;
        filter.Margin = new Padding(0, 5, 0, 0);
        filter.DropDownStyle = ComboBoxStyle.DropDownList;
        filter.Items.AddRange(new object[] { "全部状态", "待核对", "重复条目", "已提交打印", "未打印", "发票清单" });
        filter.SelectedIndex = 0;
        lookup.Controls.AddRange(new Control[] { label, search, filter });
        bar.Controls.Add(lookup, 2, 0);
        return bar;
    }

    private Control InvoiceList()
    {
        var card = new Panel { BackColor = Color.White, Dock = DockStyle.Fill, Margin = Padding.Empty, Padding = new Padding(1) };
        grid.Dock = DockStyle.Fill;
        grid.BorderStyle = BorderStyle.None;
        grid.BackgroundColor = Color.White;
        grid.AllowUserToAddRows = grid.AllowUserToDeleteRows = grid.AllowUserToResizeRows = false;
        grid.MultiSelect = true;
        grid.RowHeadersVisible = false;
        grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        grid.EditMode = DataGridViewEditMode.EditOnEnter;
        grid.ColumnHeadersHeight = 38;
        grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        grid.RowTemplate.Height = 38;
        grid.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
        grid.GridColor = Theme.Line;
        grid.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None;
        grid.EnableHeadersVisualStyles = false;
        grid.ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle { BackColor = Theme.Mint, ForeColor = Theme.Ink, Font = Theme.Emphasis,
            SelectionBackColor = Theme.Mint, SelectionForeColor = Theme.Ink };
        grid.DefaultCellStyle = new DataGridViewCellStyle { BackColor = Color.White, ForeColor = Theme.Ink, Font = Theme.Body,
            SelectionBackColor = Color.FromArgb(215, 235, 223), SelectionForeColor = Theme.Ink };
        grid.Columns.Add(new DataGridViewCheckBoxColumn { Name = "Included", HeaderText = "勾选", Width = 55, SortMode = DataGridViewColumnSortMode.NotSortable });
        Column("Source", "发票文件", 156, 110, true);
        Column("Number", "发票号码", 174, 124, false);
        Column("Date", "开票日期", 104, 92, false);
        Column("Seller", "销售方", 170, 110, true);
        Column("Amount", "金额（元）", 112, 96, false);
        grid.Columns["Amount"].DefaultCellStyle.Format = "N2";
        grid.Columns["Amount"].DefaultCellStyle.NullValue = "—";
        grid.Columns["Amount"].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
        grid.Columns["Amount"].DefaultCellStyle.Padding = new Padding(0, 0, 9, 0);
        Column("State", "状态", 151, 132, false);
        grid.CurrentCellDirtyStateChanged += delegate { if (grid.IsCurrentCellDirty) grid.CommitEdit(DataGridViewDataErrorContexts.Commit); };
        grid.CellValueChanged += delegate(object sender, DataGridViewCellEventArgs e)
        {
            if (updating || e.RowIndex < 0 || e.ColumnIndex != 0) return;
            var row = grid.Rows[e.RowIndex];
            var item = (Invoice)row.Tag;
            bool prior = item.Included;
            item.Included = (bool)row.Cells[0].Value;
            if (!TrySave()) { item.Included = prior; updating = true; row.Cells[0].Value = prior; updating = false; }
            UpdateSelection();
        };
        grid.CellDoubleClick += delegate(object sender, DataGridViewCellEventArgs e)
        {
            if (e.RowIndex >= 0 && e.ColumnIndex > 0)
                ReviewInvoice((Invoice)grid.Rows[e.RowIndex].Tag);
        };
        grid.CellPainting += DrawState;
        empty.AutoSize = false;
        empty.TextAlign = ContentAlignment.MiddleCenter;
        empty.BackColor = Color.White;
        empty.Bounds = new Rectangle(0, 64, card.ClientSize.Width, 94);
        empty.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        card.Controls.Add(grid);
        card.Controls.Add(empty);
        return card;
    }

    private void Column(string name, string title, int width, int min, bool fill)
    {
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = name, HeaderText = title, Width = width, MinimumWidth = min,
            AutoSizeMode = fill ? DataGridViewAutoSizeColumnMode.Fill : DataGridViewAutoSizeColumnMode.None,
            ReadOnly = true, SortMode = DataGridViewColumnSortMode.Automatic });
    }

    private Control SelectionBar()
    {
        var bar = new Panel { Dock = DockStyle.Fill, BackColor = Color.White, Margin = Padding.Empty };
        all.Location = new Point(14, 10);
        status.SetBounds(150, 0, 600, 39);
        status.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;
        bar.Controls.AddRange(new Control[] { all, status });
        bar.Resize += delegate { status.Width = Math.Max(50, bar.ClientSize.Width - 164); };
        return bar;
    }

    private Control Footer()
    {
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, Margin = Padding.Empty, Padding = new Padding(0, 11, 0, 0) };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        panel.Controls.Add(remove, 0, 0);
        print.Margin = Padding.Empty;
        panel.Controls.Add(print, 2, 0);
        return panel;
    }

    private void DrawState(object sender, DataGridViewCellPaintingEventArgs e)
    {
        if (e.RowIndex < 0 || e.ColumnIndex != grid.Columns["State"].Index) return;
        var item = (Invoice)grid.Rows[e.RowIndex].Tag;
        if (item == null) return;
        e.PaintBackground(e.ClipBounds, true);
        e.Paint(e.ClipBounds, DataGridViewPaintParts.Border);
        bool alert = duplicates.Contains(item) || item.NeedsReview;
        string caption = Convert.ToString(e.FormattedValue);
        int width = TextRenderer.MeasureText(caption, Theme.Small).Width + 12;
        var chip = new Rectangle(e.CellBounds.Left + 6, e.CellBounds.Top + 7, width, e.CellBounds.Height - 14);
        using (var brush = new SolidBrush(alert ? Theme.Amber : (item.Printed ? Theme.Mint : Theme.Canvas)))
            e.Graphics.FillRectangle(brush, chip);
        TextRenderer.DrawText(e.Graphics, caption, Theme.Small, chip, alert ? Theme.AmberInk : Theme.Green,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        e.Handled = true;
    }

    private string State(Invoice item)
    {
        var labels = new List<string>();
        if (item.IsAttachment) labels.Add("清单");
        if (duplicates.Contains(item)) labels.Add("重复");
        if (item.NeedsReview) labels.Add("待核对");
        if (labels.Count == 0 || item.Printed) labels.Add(item.Printed ? "已提交" : "待打印");
        return String.Join(" · ", labels);
    }

    private void FindDuplicates()
    {
        duplicates.Clear();
        var known = new HashSet<string>();
        foreach (Invoice item in store.Items)
        {
            foreach (string key in InvoiceFields.DuplicateKeys(item))
                if (!known.Add(key)) duplicates.Add(item);
        }
    }

    private void RefreshList()
    {
        FindDuplicates();
        updating = true;
        grid.Rows.Clear();
        string query = search.Text.Trim();
        foreach (Invoice item in store.Items)
        {
            if (filter.SelectedIndex == 1 && !item.NeedsReview || filter.SelectedIndex == 2 && !duplicates.Contains(item) ||
                filter.SelectedIndex == 3 && !item.Printed || filter.SelectedIndex == 4 && item.Printed ||
                filter.SelectedIndex == 5 && !item.IsAttachment) continue;
            if (!String.IsNullOrEmpty(query) && !new[] { item.Source, item.Number, item.Seller, item.Date }
                .Any(value => value != null && value.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0)) continue;
            int index = grid.Rows.Add(item.Included, item.Source, item.Number, item.Date, item.Seller, item.BillableAmount, State(item));
            grid.Rows[index].Tag = item;
            grid.Rows[index].Cells["Source"].ToolTipText = item.Source;
            grid.Rows[index].Cells["State"].ToolTipText = item.ReviewReason;
        }
        grid.ClearSelection();
        empty.Visible = grid.Rows.Count == 0;
        empty.Text = store.Items.Count == 0 ? "拖入发票，或点击上方按钮导入 PDF 和图片" : "没有符合当前筛选的发票";
        updating = false;
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        var selected = store.Items.Where(item => item.Included).ToArray();
        count.Text = selected.Length + " 张";
        total.Text = selected.Any(item => item.BillableAmount.HasValue) || selected.All(item => item.IsAttachment)
            ? Theme.Currency(selected.Sum(item => item.BillableAmount ?? 0m)) : "—";
        review.Text = store.Items.Count(item => item.NeedsReview) + " 张";
        updating = true;
        all.Checked = grid.Rows.Count > 0 && grid.Rows.Cast<DataGridViewRow>().All(row => ((Invoice)row.Tag).Included);
        updating = false;
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        add.Enabled = folder.Enabled = grid.Enabled = search.Enabled = filter.Enabled = !busy;
        all.Enabled = !busy && grid.Rows.Count > 0;
        print.Enabled = remove.Enabled = !busy && store.Items.Any(item => item.Included);
    }

    private void SelectVisible(bool selected)
    {
        var changed = grid.Rows.Cast<DataGridViewRow>().Select(row => (Invoice)row.Tag).Where(i => i.Included != selected).ToList();
        foreach (var item in changed) item.Included = selected;
        if (!TrySave()) foreach (var item in changed) item.Included = !selected;
        updating = true;
        foreach (DataGridViewRow row in grid.Rows) row.Cells[0].Value = ((Invoice)row.Tag).Included;
        updating = false;
        UpdateSelection();
    }

    private async Task ImportFiles(IEnumerable<string> input)
    {
        if (busy) return;
        busy = true;
        UpdateButtons();
        var extensions = new HashSet<string>(new[] { ".pdf", ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff", ".gif" }, StringComparer.OrdinalIgnoreCase);
        var failures = new List<string>();
        var added = new List<Invoice>();
        try
        {
            var paths = new List<string>();
            foreach (string path in input)
            {
                try
                {
                    if (Directory.Exists(path))
                        paths.AddRange(Directory.GetFiles(path, "*", SearchOption.AllDirectories));
                    else paths.Add(path);
                }
                catch (Exception ex) { failures.Add(Path.GetFileName(path) + " — " + ex.Message); }
            }
            paths = paths.Where(path => extensions.Contains(Path.GetExtension(path)))
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(path => path, StringComparer.CurrentCultureIgnoreCase).ToList();
            var importer = new InvoiceImporter(store);
            for (int index = 0; index < paths.Count; index++)
            {
                string path = paths[index];
                try
                {
                    added.AddRange(await importer.Import(path, (page, pages) => status.Text =
                        "正在导入 " + (index + 1) + " / " + paths.Count + "  ·  " + Path.GetFileName(path) + "  ·  " + page + "/" + pages));
                }
                catch (Exception ex) { failures.Add(Path.GetFileName(path) + " — " + ex.Message); }
            }
            FindDuplicates();
            int repeated = added.Count(duplicates.Contains);
            status.Text = added.Count == 0 ? "未导入发票" : "已导入 " + added.Count + " 张，重复 " + repeated + " 张，待核对 " + added.Count(i => i.NeedsReview) + " 张";
            if (!String.IsNullOrEmpty(importer.Warning) && added.Count > 0)
                MessageBox.Show(this, importer.Warning, "识别提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
            if (failures.Count > 0)
                MessageBox.Show(this, "有 " + failures.Count + " 个文件或文件夹无法导入。\n\n" + String.Join("\n", failures.Take(10)), "导入结果", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            busy = false;
            RefreshList();
        }
    }

    private async Task RefreshRecognition()
    {
        var outdated = store.Items.Where(item => item.RecognitionVersion < InvoiceImporter.RecognitionVersion &&
            (!item.Reviewed || item.NeedsReview)).ToArray();
        if (outdated.Length == 0) return;
        busy = true;
        UpdateButtons();
        var importer = new InvoiceImporter(store);
        int failures = 0;
        try
        {
            for (int index = 0; index < outdated.Length; index++)
            {
                status.Text = "正在更新已导入发票的识别结果 " + (index + 1) + " / " + outdated.Length;
                try { await importer.Refresh(outdated[index]); }
                catch (Exception) { failures++; }
            }
            TrySave();
            status.Text = "已更新 " + (outdated.Length - failures) + " 张票据的识别结果" +
                (failures == 0 ? "" : "，有 " + failures + " 张未能更新");
        }
        finally
        {
            busy = false;
            RefreshList();
        }
    }

    private void ReviewInvoice(Invoice item)
    {
        if (busy) return;
        try
        {
            using (var dialog = new ReviewWindow(item, store.ImagePath(item), store.Items))
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                string number = item.Number, code = item.Code, date = item.Date, seller = item.Seller;
                decimal? amount = item.Amount;
                bool reviewed = item.Reviewed;
                bool? attachment = item.AttachmentOverride;
                string related = item.RelatedInvoiceId;
                dialog.Apply(item);
                if (!TrySave())
                {
                    item.Number = number; item.Code = code; item.Date = date;
                    item.Seller = seller; item.Amount = amount; item.Reviewed = reviewed;
                    item.AttachmentOverride = attachment; item.RelatedInvoiceId = related;
                }
            }
            RefreshList();
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "无法打开票面"); }
    }

    private void DeleteChecked()
    {
        if (busy) return;
        var items = store.Items.Where(item => item.Included).ToArray();
        if (items.Length == 0) return;
        string preview = String.Join("\n", items.Take(5).Select(item => item.Source));
        if (items.Length > 5) preview += "\n还有 " + (items.Length - 5) + " 条";
        int hidden = items.Length - grid.Rows.Cast<DataGridViewRow>().Count(row => row.Visible && ((Invoice)row.Tag).Included);
        string scope = hidden > 0 ? "\n其中 " + hidden + " 条被当前筛选隐藏。" : "";
        if (MessageBox.Show(this, "删除全部已勾选的 " + items.Length + " 条记录？" + scope + "\n\n" + preview,
            "删除发票记录", MessageBoxButtons.OKCancel, MessageBoxIcon.Question,
            MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
        var previous = store.Items.ToArray();
        store.Items.RemoveAll(items.Contains);
        if (TrySave())
        {
            foreach (var item in items) store.DiscardImage(item);
            status.Text = "已删除 " + items.Length + " 条记录";
        }
        else { store.Items.Clear(); store.Items.AddRange(previous); }
        RefreshList();
    }

    private void OpenPrint()
    {
        var items = store.Items.Where(item => item.Included).ToList();
        if (items.Count == 0) return;
        using (var dialog = new PrintWindow(store, items, printOptions))
        {
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            var marked = items.Where(i => !i.Printed).ToArray();
            foreach (var item in marked) item.Printed = true;
            if (!TrySave()) foreach (var item in marked) item.Printed = false;
            status.Text = "已提交 " + items.Count + " 张票据的打印任务";
        }
        RefreshList();
    }

    private bool TrySave()
    {
        try { store.Save(); return true; }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "无法保存发票记录", MessageBoxButtons.OK, MessageBoxIcon.Error); return false; }
    }
}
