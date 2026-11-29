using System.Globalization;
using System.Windows;
using System.Windows.Media;
using AntigravityQuotaTray.Models;

namespace AntigravityQuotaTray.UI;

internal static class SessionChartDrawing
{
    public static readonly Brush Text = Brush(244, 244, 245);
    public static readonly Brush Muted = Brush(161, 161, 170);
    public static readonly Brush Track = Brush(63, 63, 70);
    public static readonly SolidColorBrush Fresh = Brush(251, 191, 36);
    public static readonly Brush Cache = Brush(52, 211, 153);
    public static readonly SolidColorBrush Output = Brush(147, 197, 253);
    public static readonly Brush Cold = Brush(125, 211, 252);
    public static readonly Brush Hot = Brush(251, 146, 60);
    public static readonly Brush Chip = Brush(39, 39, 42);
    public static readonly Brush Selected = Brush(37, 99, 235);
    public static readonly Brush Card = Brush(24, 24, 27);
    public static readonly IReadOnlyList<Brush> Palette =
        [Brush(251, 191, 36), Brush(192, 132, 252), Cold, Brush(251, 113, 133), Cache, Output, Hot];

    public static SolidColorBrush Brush(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }

    public static Pen Pen(Brush brush, double thickness, DashStyle? dash = null)
    {
        var pen = new Pen(brush, thickness);
        if (dash is not null)
        {
            pen.DashStyle = dash;
        }

        pen.Freeze();
        return pen;
    }

    public static FormattedText Label(FrameworkElement element, string text, CultureInfo culture,
        double size, Brush brush, FontWeight? weight = null) =>
        new(text, culture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, weight ?? FontWeights.Normal, FontStretches.Normal),
            size, brush, VisualTreeHelper.GetDpi(element).PixelsPerDip);
}
