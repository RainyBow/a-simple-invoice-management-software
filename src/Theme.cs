using System;
using System.Drawing;
using System.Windows.Forms;

internal static class Theme
{
    public static readonly Color Canvas = Color.FromArgb(244, 246, 241);
    public static readonly Color Ink = Color.FromArgb(24, 45, 37);
    public static readonly Color Muted = Color.FromArgb(80, 105, 94);
    public static readonly Color Green = Color.FromArgb(19, 104, 75);
    public static readonly Color Mint = Color.FromArgb(225, 240, 230);
    public static readonly Color Line = Color.FromArgb(218, 226, 219);
    public static readonly Color Amber = Color.FromArgb(255, 239, 211);
    public static readonly Color AmberInk = Color.FromArgb(122, 67, 12);
    public static readonly Font Body = new Font("Microsoft YaHei UI", 9F);
    public static readonly Font Small = new Font("Microsoft YaHei UI", 8.5F);
    public static readonly Font Emphasis = new Font("Microsoft YaHei UI", 10F, FontStyle.Bold);
    public static readonly Font Title = new Font("Microsoft YaHei UI", 19, FontStyle.Bold);
    public static readonly Font Metric = new Font("Segoe UI", 24F, FontStyle.Bold);
    public static readonly Font Symbol = new Font("Segoe MDL2 Assets", 19F);

    public static Label Label(string caption, Font font, Color color)
    {
        return new Label { Text = caption, Font = font, ForeColor = color, AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft, Margin = Padding.Empty };
    }

    public static Button Button(string caption, int width, bool primary = false)
    {
        var button = new Button { Text = caption, Width = width, Height = 36, Font = Emphasis,
            AutoEllipsis = true, Cursor = Cursors.Hand, FlatStyle = FlatStyle.Flat,
            BackColor = primary ? Green : Color.White, ForeColor = primary ? Color.White : Ink,
            Margin = new Padding(0, 0, 8, 0), UseVisualStyleBackColor = false };
        button.FlatAppearance.BorderColor = primary ? Green : Line;
        button.FlatAppearance.MouseOverBackColor = primary ? Color.FromArgb(14, 83, 59) : Mint;
        button.FlatAppearance.MouseDownBackColor = primary ? Ink : Line;
        return button;
    }

    public static void Configure(Form form)
    {
        form.AutoScaleMode = AutoScaleMode.Dpi;
        form.Font = Body;
        form.ForeColor = Ink;
        form.BackColor = Canvas;
        form.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
    }

    public static RectangleF Fit(Size image, RectangleF target)
    {
        float scale = Math.Min(target.Width / image.Width, target.Height / image.Height);
        float width = image.Width * scale, height = image.Height * scale;
        return new RectangleF(target.X + (target.Width - width) / 2, target.Y + (target.Height - height) / 2, width, height);
    }

    public static FlowLayoutPanel Actions()
    {
        return new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
    }

    public static string Currency(decimal amount)
    {
        return "¥ " + amount.ToString("N2");
    }
}
