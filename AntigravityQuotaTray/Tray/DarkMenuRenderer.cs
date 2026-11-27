using System.Drawing;
using System.Windows.Forms;

namespace AntigravityQuotaTray.Tray;

internal sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
{
    public static readonly Color BgColor = Color.FromArgb(24, 24, 27);
    public static readonly Color HoverColor = Color.FromArgb(46, 46, 56);
    public static readonly Color PressedColor = Color.FromArgb(63, 63, 70);
    public static readonly Color BorderColor = Color.FromArgb(63, 63, 70);
    public static readonly Color TextColor = Color.FromArgb(244, 244, 245);
    public static readonly Color MutedTextColor = Color.FromArgb(161, 161, 170);
    public static readonly Color CheckColor = Color.FromArgb(52, 211, 153);

    public static ContextMenuStrip CreateMenu() => new()
    {
        Renderer = new DarkMenuRenderer(),
        ForeColor = TextColor,
        BackColor = BgColor,
        ShowImageMargin = false
    };

    public DarkMenuRenderer() : base(new DarkColorTable())
    {
        RoundedEdges = false;
    }

    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
    {
        using var brush = new SolidBrush(BgColor);
        e.Graphics.FillRectangle(brush, e.AffectedBounds);
    }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        if (e.AffectedBounds.Width <= 1 || e.AffectedBounds.Height <= 1)
        {
            return;
        }

        using var pen = new Pen(BorderColor);
        e.Graphics.DrawRectangle(
            pen,
            e.AffectedBounds.X,
            e.AffectedBounds.Y,
            e.AffectedBounds.Width - 1,
            e.AffectedBounds.Height - 1);
    }

    protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
    {
        using var brush = new SolidBrush(BgColor);
        e.Graphics.FillRectangle(brush, e.AffectedBounds);
    }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        var fullRect = new Rectangle(Point.Empty, e.Item.Size);
        using (var bgBrush = new SolidBrush(BgColor))
        {
            e.Graphics.FillRectangle(bgBrush, fullRect);
        }

        if (!e.Item.Enabled || (!e.Item.Selected && !e.Item.Pressed))
        {
            return;
        }

        var highlightRect = new Rectangle(
            3,
            1,
            Math.Max(0, e.Item.Width - 7),
            Math.Max(0, e.Item.Height - 3));
        if (highlightRect.Width <= 0 || highlightRect.Height <= 0)
        {
            return;
        }

        var fill = e.Item.Pressed ? PressedColor : HoverColor;
        using var fillBrush = new SolidBrush(fill);
        using var borderPen = new Pen(BorderColor);
        e.Graphics.FillRectangle(fillBrush, highlightRect);
        e.Graphics.DrawRectangle(borderPen, highlightRect);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        var rect = e.ImageRectangle;
        var box = new Rectangle(rect.X + 2, rect.Y + 2, Math.Max(8, rect.Width - 4), Math.Max(8, rect.Height - 4));
        using var bgBrush = new SolidBrush(HoverColor);
        using var borderPen = new Pen(BorderColor);
        e.Graphics.FillRectangle(bgBrush, box);
        e.Graphics.DrawRectangle(borderPen, box);

        var prevMode = e.Graphics.SmoothingMode;
        e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using var checkPen = new Pen(CheckColor, 1.8f);
        var p1 = new PointF(box.Left + box.Width * 0.24f, box.Top + box.Height * 0.54f);
        var p2 = new PointF(box.Left + box.Width * 0.44f, box.Top + box.Height * 0.74f);
        var p3 = new PointF(box.Left + box.Width * 0.78f, box.Top + box.Height * 0.30f);
        e.Graphics.DrawLines(checkPen, [p1, p2, p3]);
        e.Graphics.SmoothingMode = prevMode;
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        var fullRect = new Rectangle(Point.Empty, e.Item.Size);
        using (var bgBrush = new SolidBrush(BgColor))
        {
            e.Graphics.FillRectangle(bgBrush, fullRect);
        }

        var y = e.Item.Height / 2;
        var xEnd = Math.Max(8, e.Item.Width - 8);
        using var pen = new Pen(BorderColor);
        e.Graphics.DrawLine(pen, 8, y, xEnd, y);
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled ? TextColor : MutedTextColor;
        base.OnRenderItemText(e);
    }

    private sealed class DarkColorTable : ProfessionalColorTable
    {
        public DarkColorTable()
        {
            UseSystemColors = false;
        }

        public override Color MenuItemSelected => DarkMenuRenderer.HoverColor;
        public override Color MenuItemSelectedGradientBegin => DarkMenuRenderer.HoverColor;
        public override Color MenuItemSelectedGradientEnd => DarkMenuRenderer.HoverColor;
        public override Color MenuItemPressedGradientBegin => DarkMenuRenderer.PressedColor;
        public override Color MenuItemPressedGradientMiddle => DarkMenuRenderer.PressedColor;
        public override Color MenuItemPressedGradientEnd => DarkMenuRenderer.PressedColor;
        public override Color MenuItemBorder => DarkMenuRenderer.BorderColor;
        public override Color MenuBorder => DarkMenuRenderer.BorderColor;
        public override Color ToolStripBorder => DarkMenuRenderer.BorderColor;
        public override Color ToolStripDropDownBackground => DarkMenuRenderer.BgColor;
        public override Color ImageMarginGradientBegin => DarkMenuRenderer.BgColor;
        public override Color ImageMarginGradientMiddle => DarkMenuRenderer.BgColor;
        public override Color ImageMarginGradientEnd => DarkMenuRenderer.BgColor;
        public override Color CheckBackground => DarkMenuRenderer.HoverColor;
        public override Color CheckSelectedBackground => DarkMenuRenderer.HoverColor;
        public override Color CheckPressedBackground => DarkMenuRenderer.PressedColor;
        public override Color SeparatorDark => DarkMenuRenderer.BorderColor;
        public override Color SeparatorLight => DarkMenuRenderer.BorderColor;
    }
}
