using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;
using static AntigravityQuotaTray.UI.SessionChartDrawing;

namespace AntigravityQuotaTray.UI;

internal enum WasteChartMode { Category, Model, Weight, Provider }

internal sealed record WasteChartSlice(string Label, string Advice, IReadOnlyList<string> Costs, double Share, Brush Color);

public sealed class WasteBreakdownChartControl : FrameworkElement
{
    private const double RingSize = 120;
    private const double LegendLeft = 134;
    private const double LegendTop = 26;
    private const double Thickness = 15;
    private static readonly Pen TrackPen = SessionChartDrawing.Pen(Track, Thickness);
    private static readonly string[] WeightRanges = ["<50k", "50–100k", "100–250k", ">250k"];
    private readonly ToolTip _tooltip = new() { Placement = System.Windows.Controls.Primitives.PlacementMode.Mouse };
    private WasteBreakdown? _breakdown;
    private StringBundle _strings = AppStrings.English;
    private bool _showProviders;
    private IReadOnlyList<WasteChartSlice> _slices = [];
    private IReadOnlyList<Pen> _pens = [];
    private int _hovered = -1;
    private string _center = "";

    public WasteBreakdownChartControl()
    {
        Cursor = System.Windows.Input.Cursors.Hand;
        Focusable = true;
        _tooltip.PlacementTarget = this;
        Unloaded += (_, _) => ShowSlice(-1);
    }

    internal WasteChartMode Mode { get; private set; }
    internal IReadOnlyList<WasteChartSlice> Slices => _slices;

    private Func<AiProvider, QuotaWindows>? _windows;

    internal void Update(WasteBreakdown breakdown, bool showProviders, StringBundle strings, Func<AiProvider, QuotaWindows>? windows = null)
    {
        if (ReferenceEquals(_breakdown, breakdown) && _showProviders == showProviders && _strings == strings)
        {
            return;
        }

        _breakdown = breakdown;
        _strings = strings;
        _windows = windows;
        _showProviders = showProviders;
        if (!_showProviders && Mode == WasteChartMode.Provider)
        {
            Mode = WasteChartMode.Category;
        }

        RefreshSlices();
    }

    internal void AdvanceMode()
    {
        var count = _showProviders ? 4 : 3;
        Mode = (WasteChartMode)(((int)Mode + 1) % count);
        RefreshSlices();
    }

    private void RefreshSlices()
    {
        ShowSlice(-1);
        var labels = _strings.Analytics;
        AutomationProperties.SetName(this, labels.WasteModes[(int)Mode]);
        AutomationProperties.SetHelpText(this, labels.SwitchView);
        if (_breakdown is null)
        {
            return;
        }

        _slices = Mode switch
        {
            WasteChartMode.Category => _breakdown.ByCategory.OrderBy(slice => slice.Key)
                .Select(slice => Project(slice, labels.Categories[(int)slice.Key], labels.CategoryTips[(int)slice.Key], (int)slice.Key)).ToArray(),
            WasteChartMode.Model => _breakdown.ByModel.Select((slice, index) =>
                Project(slice, LocalizeModel(slice.Key, labels), labels.CategoryTips[(int)WasteCategory.ModelSwitch], index)).ToArray(),
            WasteChartMode.Weight => _breakdown.BySessionWeight.OrderBy(slice => slice.Key)
                .Select(slice => Project(slice, WeightRanges[(int)slice.Key], labels.WeightTips[(int)slice.Key], (int)slice.Key)).ToArray(),
            _ => _breakdown.ByProvider.OrderBy(slice => slice.Key).Select(slice =>
                Project(slice, SessionPopupText.Provider(slice.Key), labels.WeightTips[0], (int)slice.Key)).ToArray()
        };
        var salvage = _breakdown.ByCategory.Where(slice => slice.Key != WasteCategory.Optimal).Sum(slice => slice.Share);
        _center = _slices.Count == 0 ? "—" : Mode == WasteChartMode.Category
            ? SessionPopupText.Share(salvage, _strings) : "100%";
        _pens = _slices.Select(slice => SessionChartDrawing.Pen(slice.Color, Thickness)).ToArray();
        InvalidateMeasure();
        InvalidateVisual();
    }

    private static string LocalizeModel(string model, SessionAnalyticsStrings labels) =>
        model == "Unknown" ? labels.UnknownModel :
        model.StartsWith("Unknown (", StringComparison.Ordinal) ? labels.UnknownModel + model["Unknown".Length..] : model;

    private WasteChartSlice Project<TKey>(WasteSlice<TKey> slice, string label, string advice, int index) where TKey : notnull
    {
        var costs = slice.CostByProvider.OrderBy(pair => pair.Key)
            .Where(pair => _windows?.Invoke(pair.Key) != QuotaWindows.None).Select(pair =>
            $"{SessionPopupText.Provider(pair.Key, compact: true)} {SessionPopupText.Cost(pair.Value, _strings, _windows?.Invoke(pair.Key) ?? QuotaWindows.Both)}");
        return new(label, advice, costs.ToArray(), slice.Share, Palette[index % Palette.Count]);
    }

    private static double RowHeight(WasteChartSlice slice) => 22 + 14 * slice.Costs.Count;

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsFinite(availableSize.Width) ? availableSize.Width : 390, LegendTop + Math.Max(RingSize, _slices.Sum(RowHeight)) + 2);

    protected override void OnRender(DrawingContext drawing)
    {
        drawing.DrawRectangle(System.Windows.Media.Brushes.Transparent, null, new Rect(RenderSize));
        var culture = CultureInfo.GetCultureInfo(_strings.NumberLocale);
        var labels = _strings.Analytics;
        DrawLabel(drawing, labels.WasteModes[(int)Mode], culture, 12, Text, 0, 0, ActualWidth);
        var center = RingCenter;
        var radius = (RingSize - Thickness - 3) / 2;
        drawing.DrawEllipse(null, TrackPen, center, radius, radius);
        double start = 0;
        double y = LegendTop;
        for (var i = 0; i < _slices.Count; i++)
        {
            var slice = _slices[i];
            var sweep = slice.Share * 360;
            DrawArc(drawing, _pens[i], center, radius, start, sweep);
            var height = RowHeight(slice);
            if (_hovered == i)
            {
                drawing.DrawRoundedRectangle(Track, null, new Rect(LegendLeft - 4, y - 2,
                    Math.Max(0, ActualWidth - LegendLeft + 4), height), 4, 4);
            }

            drawing.DrawEllipse(slice.Color, null, new Point(LegendLeft + 4, y + 7), 3.5, 3.5);
            var width = ActualWidth - LegendLeft - 14;
            DrawLabel(drawing, $"{SessionPopupText.Share(slice.Share, _strings)}  {slice.Label}", culture, 11, Text, LegendLeft + 14, y, width);
            for (var cost = 0; cost < slice.Costs.Count; cost++)
            {
                DrawLabel(drawing, slice.Costs[cost], culture, 10, Muted, LegendLeft + 14, y + 15 + cost * 14, width);
            }
            y += height;
            start += sweep;
        }

        DrawCentered(drawing, _center, culture, 20, Text, center.Y - 17);
        if (Mode == WasteChartMode.Category && _slices.Count > 0)
        {
            DrawCentered(drawing, labels.WasteShare, culture, 9, Muted, center.Y + 8);
        }
        if (_slices.Count == 0)
        {
            DrawLabel(drawing, labels.NoUsage, culture, 11, Muted, LegendLeft, center.Y - 8, ActualWidth - LegendLeft);
        }
    }

    private static void DrawArc(DrawingContext drawing, Pen pen, Point center, double radius, double start, double sweep)
    {
        if (sweep >= 360 - 1e-9)
        {
            drawing.DrawEllipse(null, pen, center, radius, radius);
            return;
        }

        var geometry = new StreamGeometry();
        using (var path = geometry.Open())
        {
            path.BeginFigure(Polar(center, radius, start), false, false);
            path.ArcTo(Polar(center, radius, start + sweep), new Size(radius, radius),
                0, sweep > 180, SweepDirection.Clockwise, true, false);
        }
        geometry.Freeze();
        drawing.DrawGeometry(null, pen, geometry);
    }

    private static Point Polar(Point center, double radius, double degrees)
    {
        var radians = degrees * Math.PI / 180;
        return new Point(center.X + radius * Math.Sin(radians), center.Y - radius * Math.Cos(radians));
    }

    private Point RingCenter => new(RingSize / 2, 26 + RingSize / 2);

    internal int HitSlice(Point point)
    {
        if (point.X >= LegendLeft && point.X < ActualWidth && point.Y >= LegendTop)
        {
            double endY = LegendTop;
            for (var i = 0; i < _slices.Count; i++)
            {
                endY += RowHeight(_slices[i]);
                if (point.Y < endY)
                {
                    return i;
                }
            }
            return -1;
        }

        var delta = point - RingCenter;
        if (delta.Length < RingSize / 2 - Thickness - 2 || delta.Length > RingSize / 2)
        {
            return -1;
        }

        var angle = (Math.Atan2(delta.X, -delta.Y) * 180 / Math.PI + 360) % 360;
        double end = 0;
        for (var i = 0; i < _slices.Count; i++)
        {
            end += _slices[i].Share * 360;
            if (angle < end)
            {
                return i;
            }
        }

        return -1;
    }

    protected override void OnMouseMove(System.Windows.Input.MouseEventArgs e) => ShowSlice(HitSlice(e.GetPosition(this)));
    protected override void OnMouseLeave(System.Windows.Input.MouseEventArgs e) => ShowSlice(-1);

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        Focus();
        AdvanceMode();
        e.Handled = true;
    }

    protected override void OnKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Space)
        {
            AdvanceMode();
            e.Handled = true;
        }
    }

    private void ShowSlice(int index)
    {
        if (_hovered == index)
        {
            return;
        }

        _hovered = index;
        _tooltip.IsOpen = false;
        if (index >= 0)
        {
            var slice = _slices[index];
            _tooltip.Content = new TextBlock
            {
                Text = $"{slice.Label} · {SessionPopupText.Share(slice.Share, _strings)}\n{string.Join("\n", slice.Costs)}\n{slice.Advice}",
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 300
            };
            _tooltip.IsOpen = true;
        }
        InvalidateVisual();
    }

    private void DrawCentered(DrawingContext drawing, string text, CultureInfo culture, double size, Brush brush, double y)
    {
        var label = Label(this, text, culture, size, brush, FontWeights.SemiBold);
        drawing.DrawText(label, new Point(RingCenter.X - label.Width / 2, y));
    }

    private void DrawLabel(DrawingContext drawing, string text, CultureInfo culture, double size, Brush brush,
        double x, double y, double width)
    {
        if (width <= 0)
        {
            return;
        }

        var label = Label(this, text, culture, size, brush);
        label.MaxTextWidth = width;
        label.MaxLineCount = 1;
        label.Trimming = TextTrimming.CharacterEllipsis;
        drawing.DrawText(label, new Point(x, y));
    }
}
