using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;

internal sealed class ReviewWindow : Form
{
    private readonly PictureBox preview;
    private readonly TextBox amount, number, code, date, seller;
    private readonly ComboBox kind, related;
    private readonly Invoice[] candidates;
    private decimal? parsedAmount;

    public ReviewWindow(Invoice item, string imagePath, IList<Invoice> library)
    {
        Theme.Configure(this);
        Text = "核对发票";
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(1000, 650);
        MinimumSize = new Size(800, 550);
        var body = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Padding = new Padding(16) };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 320));
        Controls.Add(body);
        preview = new PictureBox { Image = Image.FromFile(imagePath), SizeMode = PictureBoxSizeMode.Zoom, Dock = DockStyle.Fill,
            BackColor = Color.White, Margin = new Padding(0, 0, 14, 0) };
        body.Controls.Add(preview, 0, 0);
        var fields = new TableLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty, Padding = new Padding(14), BackColor = Color.White, ColumnCount = 2 };
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 89));
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        body.Controls.Add(fields, 1, 0);
        var title = Theme.Label(item.Source, Theme.Emphasis, Theme.Ink);
        title.Dock = DockStyle.Fill;
        fields.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
        fields.Controls.Add(title, 0, 0); fields.SetColumnSpan(title, 2);
        amount = Field(fields, 1, "金额（元）", item.Amount.HasValue ? item.Amount.Value.ToString("0.00", CultureInfo.InvariantCulture) : "");
        number = Field(fields, 2, "发票号码", item.Number);
        code = Field(fields, 3, "发票代码", item.Code);
        date = Field(fields, 4, "开票日期", item.Date);
        seller = Field(fields, 5, "销售方", item.Seller);
        kind = Choice(fields, 6, "票据类型", new[] { "发票", "发票清单 / 行程单" });
        kind.SelectedIndex = item.IsAttachment ? 1 : 0;
        var linked = InvoiceLinks.Resolve(item, library);
        candidates = library.Where(i => i != item && !i.IsAttachment)
            .OrderBy(i => i.Source).ToArray();
        related = Choice(fields, 7, "关联发票", new[] {
                linked != null && item.RelatedInvoiceId == null ? "自动匹配 · " + linked.Source : "自动匹配",
                "独立打印" }
            .Concat(candidates.Select(i => i.Source + (String.IsNullOrEmpty(i.Number) ? "" : " · " + i.Number))).ToArray());
        related.DropDownWidth = 390;
        related.SelectedIndex = item.RelatedInvoiceId == null ? 0 : linked != null ? Array.IndexOf(candidates, linked) + 2 : 1;
        related.Enabled = item.IsAttachment;
        kind.SelectedIndexChanged += delegate { related.Enabled = kind.SelectedIndex == 1; };
        var rawLabel = Theme.Label(item.OcrWarning ?? "OCR 识别原文", Theme.Small, Theme.Muted);
        rawLabel.Dock = DockStyle.Fill;
        fields.RowStyles.Add(new RowStyle(SizeType.Absolute, item.OcrWarning == null ? 26 : 54));
        fields.Controls.Add(rawLabel, 0, 8); fields.SetColumnSpan(rawLabel, 2);
        var raw = new TextBox { Text = (item.OcrText ?? "").Replace("\n", Environment.NewLine), Multiline = true, ReadOnly = true,
            ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, Margin = Padding.Empty };
        fields.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        fields.Controls.Add(raw, 0, 9); fields.SetColumnSpan(raw, 2);
        var actions = Theme.Actions();
        actions.Anchor = AnchorStyles.Right | AnchorStyles.Bottom;
        var cancel = Theme.Button("取消", 74);
        cancel.DialogResult = DialogResult.Cancel;
        var save = Theme.Button("保存核对", 101, true);
        save.Click += Save;
        actions.Controls.AddRange(new Control[] { cancel, save });
        fields.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
        fields.Controls.Add(actions, 0, 10); fields.SetColumnSpan(actions, 2);
        CancelButton = cancel;
        AcceptButton = save;
    }

    private static TextBox Field(TableLayoutPanel panel, int row, string caption, string value)
    {
        var field = new TextBox { Text = value ?? "", Anchor = AnchorStyles.Left | AnchorStyles.Right, AccessibleName = caption };
        AddField(panel, row, caption, field);
        return field;
    }

    private static ComboBox Choice(TableLayoutPanel panel, int row, string caption, string[] choices)
    {
        var field = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList,
            Anchor = AnchorStyles.Left | AnchorStyles.Right, AccessibleName = caption };
        field.Items.AddRange(choices);
        AddField(panel, row, caption, field);
        return field;
    }

    private static void AddField(TableLayoutPanel panel, int row, string caption, Control field)
    {
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 37));
        var label = Theme.Label(caption, Theme.Body, Theme.Ink);
        label.Dock = DockStyle.Fill;
        panel.Controls.Add(label, 0, row);
        panel.Controls.Add(field, 1, row);
    }

    private void Save(object sender, EventArgs e)
    {
        decimal value;
        parsedAmount = null;
        if (amount.Text.Trim().Length > 0)
        {
            if (!InvoiceFields.ParseMoney(amount.Text, out value) || value != Math.Round(value, 2))
            {
                MessageBox.Show(this, "请输入有效的人民币金额，最多两位小数。", Text);
                amount.SelectAll(); amount.Focus();
                return;
            }
            parsedAmount = value;
        }
        DialogResult = DialogResult.OK;
    }

    public void Apply(Invoice item)
    {
        item.Amount = parsedAmount;
        item.Number = number.Text.Trim();
        item.Code = code.Text.Trim();
        item.Date = date.Text.Trim();
        item.Seller = seller.Text.Trim();
        item.Reviewed = true;
        item.AttachmentOverride = kind.SelectedIndex == 1;
        item.RelatedInvoiceId = !item.IsAttachment || related.SelectedIndex == 0 ? null :
            related.SelectedIndex == 1 ? "" : candidates[related.SelectedIndex - 2].Id;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && preview != null && preview.Image != null) preview.Image.Dispose();
        base.Dispose(disposing);
    }
}
