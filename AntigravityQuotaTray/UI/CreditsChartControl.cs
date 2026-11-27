using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;

namespace AntigravityQuotaTray.UI;

public readonly record struct CreditsWindowSummary(
    bool HasConsumption,
    int TotalConsumed,
    int FirstCredits,
    int LastCredits,
    int MinCredits,
    int MaxCredits);

public sealed class CreditsChartControl : FrameworkElement
{
    private static readonly SolidColorBrush BgBrush = CreateFrozenBrush(Color.FromRgb(18, 18, 22));
    private static readonly Pen BorderPen = CreateFrozenPen(Color.FromRgb(42, 42, 52), 1.0);
    private static readonly Pen GridPen = CreateFrozenPen(Color.FromRgb(34, 34, 44), 1.0);
    private static readonly Pen CrosshairPen = CreateFrozenPen(Color.FromArgb(120, 244, 244, 245), 1.0);
    private static readonly SolidColorBrush AxisTextBrush = CreateFrozenBrush(Color.FromRgb(113, 113, 122));

    private static readonly Color CreditsLineColor = Color.FromRgb(251, 191, 36); // #FBBF24 (warm gold)
    private static readonly Pen CreditsLinePen = CreateFrozenRoundPen(CreditsLineColor, 2.0);
    private static readonly Brush CreditsAreaBrush = CreateAreaGradient(CreditsLineColor);
    private static readonly SolidColorBrush CreditsDotBrush = CreateFrozenBrush(CreditsLineColor);

    private static readonly SolidColorBrush TooltipBgBrush = CreateFrozenBrush(Color.FromArgb(240, 28, 28, 35));
    private static readonly Pen TooltipBorderPen = CreateFrozenPen(Color.FromRgb(75, 75, 90), 1.0);
    private static readonly SolidColorBrush TooltipTextBrush = CreateFrozenBrush(Color.FromRgb(244, 244, 245));
    private static readonly SolidColorBrush TooltipHeaderBrush = CreateFrozenBrush(Color.FromRgb(161, 161, 170));
    private static readonly Typeface UiTypeface = new("Segoe UI");

    private IReadOnlyList<HistoryPoint> _points = [];
    private IReadOnlyList<ModelUsageEvent> _modelEvents = [];
    private int _rangeHours = 24;
    private AppLanguage _language = AppLanguage.En;
    private Point? _hoverPos;

    public CreditsChartControl()
    {
        ClipToBounds = true;
        SnapsToDevicePixels = true;
    }

    public static CreditsWindowSummary AnalyzeCredits(IReadOnlyList<HistoryPoint> points)
    {
        int? first = null;
        int? prev = null;
        var min = int.MaxValue;
        var max = int.MinValue;
        var totalConsumed = 0;
        var count = 0;

        foreach (var p in points)
        {
            if (!p.Cr.HasValue)
            {
                continue;
            }

            var val = p.Cr.Value;
            first ??= val;
            if (prev.HasValue && val < prev.Value)
            {
                totalConsumed += prev.Value - val;
            }

            if (val < min) min = val;
            if (val > max) max = val;
            prev = val;
            count++;
        }

        if (count < 2 || !first.HasValue || !prev.HasValue)
        {
            return new CreditsWindowSummary(false, 0, first ?? 0, prev ?? 0, first ?? 0, first ?? 0);
        }

        return new CreditsWindowSummary(
            HasConsumption: totalConsumed > 0,
            TotalConsumed: totalConsumed,
            FirstCredits: first.Value,
            LastCredits: prev.Value,
            MinCredits: min,
            MaxCredits: max);
    }

    public static (int YMin, int YMax) ComputeYAxisBounds(int minCredits, int maxCredits)
    {
        var span = Math.Max(0, maxCredits - minCredits);
        var pad = Math.Max(2, (int)Math.Ceiling(span * 0.15));
        var yMin = Math.Max(0, minCredits - pad);
        var yMax = maxCredits + pad;

        if (yMax <= yMin)
        {
            yMax = yMin + 10;
        }

        return (yMin, yMax);
    }

    public void SetData(
        IReadOnlyList<HistoryPoint> points,
        int rangeHours,
        AppLanguage language = AppLanguage.En,
        IReadOnlyList<ModelUsageEvent>? modelEvents = null)
    {
        _points = points;
        _rangeHours = Math.Max(1, rangeHours);
        _language = language;
        _modelEvents = modelEvents ?? [];
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        _hoverPos = e.GetPosition(this);
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _hoverPos = null;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width < 60 || height < 45)
        {
            return;
        }

        var fullRect = new Rect(0.5, 0.5, width - 1, height - 1);
        dc.DrawRoundedRectangle(BgBrush, BorderPen, fullRect, 8, 8);

        var creditPoints = new List<HistoryPoint>(_points.Count);
        var minCr = int.MaxValue;
        var maxCr = int.MinValue;
        foreach (var p in _points)
        {
            if (p.Cr.HasValue)
            {
                creditPoints.Add(p);
                var v = p.Cr.Value;
                if (v < minCr) minCr = v;
                if (v > maxCr) maxCr = v;
            }
        }

        if (creditPoints.Count == 0)
        {
            return;
        }

        var (yMin, yMax) = ComputeYAxisBounds(minCr, maxCr);
        var pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        var topLabel = CreateText(FormatAxisNumber(yMax), 9.0, AxisTextBrush, pixelsPerDip);
        var botLabel = CreateText(FormatAxisNumber(yMin), 9.0, AxisTextBrush, pixelsPerDip);
        var midVal = (int)Math.Round((yMin + yMax) / 2.0, MidpointRounding.AwayFromZero);
        var midLabel = CreateText(FormatAxisNumber(midVal), 9.0, AxisTextBrush, pixelsPerDip);

        var labelColW = Math.Max(28.0, Math.Max(topLabel.Width, Math.Max(midLabel.Width, botLabel.Width)) + 9.0);
        var padLeft = labelColW;
        const double padTop = 9;
        const double padRight = 10;
        const double padBottom = 18;

        var plot = new Rect(
            padLeft,
            padTop,
            Math.Max(10, width - padLeft - padRight),
            Math.Max(10, height - padTop - padBottom));

        double MapY(int val)
        {
            var ratio = (val - yMin) / (double)Math.Max(1, yMax - yMin);
            return plot.Bottom - (plot.Height * Math.Clamp(ratio, 0.0, 1.0));
        }

        // Horizontal grid & Y labels (bottom, mid, top)
        var gridLevels = new (int Val, FormattedText Label)[]
        {
            (yMin, botLabel),
            (midVal, midLabel),
            (yMax, topLabel)
        };

        foreach (var (val, label) in gridLevels)
        {
            var y = MapY(val);
            dc.DrawLine(GridPen, new Point(plot.Left, y), new Point(plot.Right, y));
            dc.DrawText(label, new Point(4, y - (label.Height / 2.0)));
        }

        var endUtc = DateTimeOffset.UtcNow;
        var startUtc = endUtc - TimeSpan.FromHours(_rangeHours);
        var spanSeconds = Math.Max(1.0, (endUtc - startUtc).TotalSeconds);

        // X-axis time ticks
        const int tickCount = 3;
        for (var i = 0; i <= tickCount; i++)
        {
            var ratio = i / (double)tickCount;
            var tickTime = startUtc.AddSeconds(spanSeconds * ratio).ToLocalTime();
            var tickText = _rangeHours <= 24
                ? tickTime.ToString("HH:mm", CultureInfo.InvariantCulture)
                : tickTime.ToString("dd.MM", CultureInfo.InvariantCulture);

            var formatted = CreateText(tickText, 9.0, AxisTextBrush, pixelsPerDip);
            var x = plot.Left + (plot.Width * ratio);
            var textX = i == 0 ? plot.Left : (i == tickCount ? plot.Right - formatted.Width : x - (formatted.Width / 2.0));
            dc.DrawText(formatted, new Point(textX, plot.Bottom + 2));
        }

        double MapTimeX(DateTimeOffset t)
        {
            var rel = (t.ToUniversalTime() - startUtc).TotalSeconds / spanSeconds;
            return plot.Left + (Math.Clamp(rel, 0.0, 1.0) * plot.Width);
        }

        var visible = Downsample(creditPoints, 220);
        var coords = new List<Point>(visible.Count);
        foreach (var p in visible)
        {
            coords.Add(new Point(MapTimeX(p.T), MapY(p.Cr!.Value)));
        }

        dc.PushClip(new RectangleGeometry(plot));
        try
        {
            if (coords.Count >= 2)
            {
                var areaGeo = new StreamGeometry();
                using (var ctx = areaGeo.Open())
                {
                    ctx.BeginFigure(new Point(coords[0].X, plot.Bottom), isFilled: true, isClosed: true);
                    ctx.LineTo(coords[0], isStroked: false, isSmoothJoin: false);
                    for (var i = 1; i < coords.Count; i++)
                    {
                        ctx.LineTo(coords[i], isStroked: false, isSmoothJoin: false);
                    }

                    ctx.LineTo(new Point(coords[^1].X, plot.Bottom), isStroked: false, isSmoothJoin: false);
                }

                areaGeo.Freeze();
                dc.DrawGeometry(CreditsAreaBrush, null, areaGeo);

                var lineGeo = new StreamGeometry();
                using (var ctx = lineGeo.Open())
                {
                    ctx.BeginFigure(coords[0], isFilled: false, isClosed: false);
                    for (var i = 1; i < coords.Count; i++)
                    {
                        ctx.LineTo(coords[i], isStroked: true, isSmoothJoin: true);
                    }
                }

                lineGeo.Freeze();
                dc.DrawGeometry(null, CreditsLinePen, lineGeo);
            }
        }
        finally
        {
            dc.Pop();
        }

        dc.DrawEllipse(CreditsDotBrush, null, coords[^1], 3.0, 3.0);

        if (_hoverPos is { } hp && plot.Contains(hp))
        {
            DrawHoverOverlay(dc, visible, hp, MapTimeX, MapY, plot, pixelsPerDip);
        }
    }

    private void DrawHoverOverlay(
        DrawingContext dc,
        IReadOnlyList<HistoryPoint> points,
        Point hoverPos,
        Func<DateTimeOffset, double> mapX,
        Func<int, double> mapY,
        Rect plot,
        double pixelsPerDip)
    {
        HistoryPoint? nearest = null;
        var nearestIdx = -1;
        var bestDist = double.MaxValue;
        double nearestX = 0;

        for (var i = 0; i < points.Count; i++)
        {
            var p = points[i];
            var px = mapX(p.T);
            var dist = Math.Abs(px - hoverPos.X);
            if (dist < bestDist)
            {
                bestDist = dist;
                nearest = p;
                nearestIdx = i;
                nearestX = px;
            }
        }

        if (nearest is null || !nearest.Cr.HasValue)
        {
            return;
        }

        dc.DrawLine(CrosshairPen, new Point(nearestX, plot.Top), new Point(nearestX, plot.Bottom));
        dc.DrawEllipse(CreditsDotBrush, null, new Point(nearestX, mapY(nearest.Cr.Value)), 3.8, 3.8);

        var strings = AppStrings.For(_language);
        var locale = CultureInfo.GetCultureInfo(strings.NumberLocale);
        var localTime = nearest.T.ToLocalTime();
        var timeLabel = _rangeHours <= 24
            ? localTime.ToString("HH:mm", CultureInfo.InvariantCulture)
            : localTime.ToString("dd.MM HH:mm", CultureInfo.InvariantCulture);

        var crValue = nearest.Cr.Value;
        var prevCr = nearestIdx > 0 ? points[nearestIdx - 1].Cr : null;
        var deltaStr = string.Empty;
        if (prevCr.HasValue && crValue != prevCr.Value)
        {
            var diff = crValue - prevCr.Value;
            deltaStr = diff > 0 ? $" (+{diff.ToString("N0", locale)})" : $" ({diff.ToString("N0", locale)})";
        }

        var headerStr = $"{timeLabel}  ·  {strings.CreditsChartTooltipCredits}: {crValue.ToString("N0", locale)}{deltaStr}";
        var headerText = CreateText(headerStr, 9.5, TooltipHeaderBrush, pixelsPerDip);

        var modelRows = new List<(Color DotColor, FormattedText Text)>(2);
        if (_modelEvents.Count > 0)
        {
            var prevPointTime = nearestIdx > 0 ? points[nearestIdx - 1].T : nearest.T;
            var minLookback = TimeSpan.FromMinutes(Math.Max(2, _rangeHours <= 6 ? 3 : _rangeHours <= 24 ? 5 : 15));
            var windowStart = (nearest.T - prevPointTime) > minLookback ? prevPointTime : nearest.T - minLookback;
            var shares = ModelActivityTracker.SummarizeWindow(_modelEvents, windowStart, nearest.T.AddMinutes(1));

            foreach (var share in shares)
            {
                if (share.Share >= 0.15 || modelRows.Count == 0)
                {
                    var rgb = ModelNameFormatter.GetFamilyRgb(share.FamilyKey);
                    var textStr = shares.Count == 1
                        ? share.DisplayName
                        : $"{share.DisplayName} ({(int)Math.Round(share.Share * 100.0, MidpointRounding.AwayFromZero)}%)";
                    modelRows.Add((Color.FromRgb(rgb.R, rgb.G, rgb.B), CreateText(textStr, 9.0, TooltipTextBrush, pixelsPerDip)));
                    if (modelRows.Count == 2)
                    {
                        break;
                    }
                }
            }
        }

        const double padX = 7;
        const double padY = 4;
        const double dotColW = 10;
        const double rowGap = 2.0;

        var contentW = headerText.Width;
        var contentH = headerText.Height;

        foreach (var (_, rowText) in modelRows)
        {
            contentW = Math.Max(contentW, dotColW + rowText.Width);
            contentH += rowGap + rowText.Height;
        }

        var boxW = contentW + (padX * 2);
        var boxH = contentH + (padY * 2);

        var boxX = nearestX + 8;
        if (boxX + boxW > plot.Right)
        {
            boxX = Math.Max(plot.Left, nearestX - boxW - 8);
        }

        var boxY = Math.Min(plot.Top + 3, Math.Max(plot.Top, plot.Bottom - boxH));
        dc.DrawRoundedRectangle(TooltipBgBrush, TooltipBorderPen, new Rect(boxX, boxY, boxW, boxH), 5, 5);

        var curY = boxY + padY;
        dc.DrawText(headerText, new Point(boxX + padX, curY));
        curY += headerText.Height;

        foreach (var (dotColor, rowText) in modelRows)
        {
            curY += rowGap;
            var dotCenter = new Point(boxX + padX + 2.8, curY + (rowText.Height / 2.0));
            dc.DrawEllipse(CreateFrozenBrush(dotColor), null, dotCenter, 2.5, 2.5);
            dc.DrawText(rowText, new Point(boxX + padX + dotColW, curY));
            curY += rowText.Height;
        }
    }

    private static string FormatAxisNumber(int value)
    {
        if (value >= 10000)
        {
            return (value / 1000.0).ToString("0.#k", CultureInfo.InvariantCulture);
        }

        return value.ToString(CultureInfo.InvariantCulture);
    }

    private static IReadOnlyList<HistoryPoint> Downsample(IReadOnlyList<HistoryPoint> points, int maxCount)
    {
        if (points.Count <= maxCount)
        {
            return points;
        }

        var sampled = new List<HistoryPoint>(maxCount);
        var step = (points.Count - 1) / (double)(maxCount - 1);
        for (var i = 0; i < maxCount; i++)
        {
            var idx = (int)Math.Round(i * step);
            sampled.Add(points[Math.Clamp(idx, 0, points.Count - 1)]);
        }

        return sampled;
    }

    private static FormattedText CreateText(string text, double size, Brush brush, double pixelsPerDip) =>
        new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, UiTypeface, size, brush, pixelsPerDip);

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }

    private static Pen CreateFrozenPen(Color color, double thickness)
    {
        var pen = new Pen(CreateFrozenBrush(color), thickness);
        pen.Freeze();
        return pen;
    }

    private static Pen CreateFrozenRoundPen(Color color, double thickness)
    {
        var pen = new Pen(CreateFrozenBrush(color), thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        pen.Freeze();
        return pen;
    }

    private static Brush CreateAreaGradient(Color baseColor)
    {
        var brush = new LinearGradientBrush(
            Color.FromArgb(65, baseColor.R, baseColor.G, baseColor.B),
            Color.FromArgb(4, baseColor.R, baseColor.G, baseColor.B),
            new Point(0, 0),
            new Point(0, 1));
        brush.Freeze();
        return brush;
    }
}
