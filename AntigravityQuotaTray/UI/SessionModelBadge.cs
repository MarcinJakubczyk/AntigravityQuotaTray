using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AntigravityQuotaTray.Models;

namespace AntigravityQuotaTray.UI;

internal sealed class SessionModelBadge : FrameworkElement
{
    private static readonly Dictionary<string, TileBrush> Symbols = new();
    private TileBrush? _symbol;
    private int _level;
    internal Brush? Backdrop { get; private set; }

    internal void Update(SessionTelemetryLog log, AppSettings settings, bool polish)
    {
        var model = log.CurrentModel?.Trim();
        var words = (model ?? "").ToLowerInvariant().Split(['-', ' ', '(', ')', '_'], StringSplitOptions.RemoveEmptyEntries);
        var family = words.FirstOrDefault(w => w is "hydrogen" or "neon" or "carbon" or "argon" or
            "astra" or "sol" or "terra" or "luna" or "opus" or "sonnet" or "haiku" or "flash" or "pro")
            ?? words.FirstOrDefault() ?? "?";
        var effort = log.CurrentEffort ?? words.LastOrDefault(w => w is "low" or "medium" or "high" or "xhigh" or "max" or "ultra");
        var level = effort?.ToLowerInvariant() switch
        {
            "minimal" or "low" => 1,
            "medium" => 2,
            "high" => 3,
            "extra" or "xhigh" or "extra high" => 4,
            "max" => 5,
            "ultra" => 6,
            _ => 0
        };
        var missing = polish ? "Brak danych" : "Unknown";
        var label = polish ? "Wysiłek" : "Effort";
        var title = model ?? missing;
        if (model != null && model.Contains('-'))
        {
            var parts = model.Split('-');
            var length = parts.Length;
            if (length > 1 && string.Equals(parts[^1], effort, StringComparison.OrdinalIgnoreCase))
                length--;
            title = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(string.Join(" ", parts, 0, length))
                .Replace("Gpt ", "GPT-", StringComparison.OrdinalIgnoreCase);
        }
        var budget = effort == "xhigh" ? "Extra High" : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(effort ?? missing);
        ToolTip = $"{title}\n{label} · {budget}";

        var symbol = Symbol(family);
        var opacity = settings.ShowSessionModelBackground ? settings.SessionModelOpacity / 100.0 : 0;
        if (_symbol != symbol || (Backdrop?.Opacity ?? 0) != opacity)
        {
            var background = symbol.Clone();
            background.Stretch = Stretch.UniformToFill;
            background.Opacity = opacity;
            background.Freeze();
            Backdrop = opacity > 0 ? background : null;
        }
        if (_symbol != symbol || _level != level)
        {
            _symbol = symbol;
            _level = level;
            InvalidateVisual();
        }
    }

    private static TileBrush Symbol(string family)
    {
        lock (Symbols)
        {
            if (Symbols.TryGetValue(family, out var cached))
                return cached;
            TileBrush brush;
            if (family is "carbon" or "hydrogen" or "neon" or "argon" or "astra" or "sol" or "terra" or "luna")
            {
                var uri = new Uri($"pack://application:,,,/AntigravityQuotaTray;component/Assets/Models/{family}.png");
                var path = Path.Combine(AppContext.BaseDirectory, "ModelOverrides", family + ".png");
                brush = new ImageBrush(ReadOverride(path) ?? new BitmapImage(uri));
            }
            else
            {
                var color = family switch
                {
                    "opus" or "sonnet" or "haiku" => Color.FromRgb(134, 67, 46),
                    _ => Color.FromRgb(62, 83, 116)
                };
                var drawing = new DrawingGroup();
                using (var dc = drawing.Open())
                {
                    dc.DrawRectangle(new SolidColorBrush(color), null, new Rect(0, 0, 32, 32));
                    var text = new FormattedText(family[..1].ToUpperInvariant(), CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight, new Typeface("Segoe UI Semibold"), 21, Brushes.White, 1);
                    dc.DrawText(text, new Point((32 - text.Width) / 2, (32 - text.Height) / 2));
                }
                brush = new DrawingBrush(drawing);
            }
            brush.Freeze();
            Symbols[family] = brush;
            return brush;
        }
    }

    internal static BitmapSource? ReadOverride(string path)
    {
        if (!File.Exists(path))
            return null;
        try
        {
            using var stream = File.OpenRead(path);
            var decoder = new PngBitmapDecoder(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];
            frame.Freeze();
            return frame;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException
            or NotSupportedException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        var size = ActualHeight;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        dc.DrawEllipse(_symbol, null, new Point(size / 2, size / 2), size / 2, size / 2);
        var count = Math.Max(4, _level);
        var step = (ActualWidth - size - 4) / count;
        for (var i = 0; i < count; i++)
        {
            var height = size * (0.25 + 0.55 * (i + 1) / count);
            dc.DrawRoundedRectangle(i < _level ? Brushes.LightSkyBlue : Brushes.DimGray, null,
                new Rect(size + 4 + i * step, size * 0.9 - height, step * 0.65, height), 0.6, 0.6);
        }
    }
}
