using System.Windows;
using System.Windows.Media;
using AntigravityQuotaTray.Models;

namespace AntigravityQuotaTray.UI;

public sealed class HistoryMiniature : FrameworkElement
{
    private const double PlotStart = 4;
    private const double PlotEnd = 82;
    private const double PlotTop = 3;
    private const double PlotBottom = 16;
    private const double SmoothingSigma = (PlotEnd - PlotStart) * 0.039;
    private const int SamplesPerSigma = 8;
    private const int KernelRadius = 3 * SamplesPerSigma;
    private static readonly double[] SmoothingWeights = Enumerable.Range(-KernelRadius, 2 * KernelRadius + 1)
        .Select(offset =>
        {
            double distance = (double)offset / SamplesPerSigma;
            return Math.Exp(-0.5 * distance * distance);
        }).ToArray();
    private static readonly double WeightSum = SmoothingWeights.Sum();
    private DrawingGroup _drawing = new();

    public HistoryMiniature()
    {
        Width = 86;
        Height = 19;
        RenderOptions.SetEdgeMode(this, EdgeMode.Unspecified);
    }

    internal void Update(IReadOnlyList<HistoryPoint> points, DateTimeOffset start, DateTimeOffset end,
        Func<HistoryPoint, int?> primary, Func<HistoryPoint, int?>? weekly = null, bool autoScale = false,
        Func<HistoryPoint, DateTimeOffset?>? primaryReset = null, Func<HistoryPoint, DateTimeOffset?>? weeklyReset = null)
    {
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open())
        {
            var first = Samples(primary);
            var second = weekly is null ? [] : Samples(weekly);
            double high = 100;
            if (autoScale)
            {
                var max = first.Concat(second).Select(p => p.Value).DefaultIfEmpty(0).Max();
                high = Math.Max(10, max);
            }
            var hasData = Draw(first, weekly is null ? Brushes.Goldenrod : Brushes.DeepSkyBlue, primaryReset);
            if (weekly != null)
                hasData |= Draw(second, Brushes.MediumAquamarine, weeklyReset);
            if (!hasData)
                dc.DrawLine(new Pen(Brushes.Gray, 1) { DashStyle = DashStyles.Dash }, new Point(5, 10), new Point(81, 10));

            double MapX(DateTimeOffset time) => end > start
                ? PlotStart + (PlotEnd - PlotStart) * Math.Max(0, (time - start) / (end - start))
                : PlotEnd;

            List<(HistoryPoint Point, int Value)> Samples(Func<HistoryPoint, int?> select)
            {
                var samples = new List<(HistoryPoint Point, int Value)>();
                foreach (var point in points)
                {
                    if (point.T > end || select(point) is not int value)
                        continue;
                    if (point.T <= start)
                        samples.Clear();
                    if (samples.Count > 0 && point.T == samples[^1].Point.T)
                        samples[^1] = (point, value);
                    else
                        samples.Add((point, value));
                }
                return samples;
            }

            bool Draw(List<(HistoryPoint Point, int Value)> samples, Brush color,
                Func<HistoryPoint, DateTimeOffset?>? selectReset)
            {
                if (samples.Count == 0)
                    return false;

                double MapY(int value) => PlotBottom - (PlotBottom - PlotTop) * Math.Clamp(value / high, 0, 1);
                var coordinates = new List<double> { MapX(samples[0].Point.T) };
                var heights = new List<double> { MapY(samples[0].Value) };
                var path = new StreamGeometry();
                using (var line = path.Open())
                {
                    line.BeginFigure(new Point(coordinates[0], heights[0]), false, false);
                    for (int i = 1; i < samples.Count; i++)
                    {
                        var (previous, previousValue) = samples[i - 1];
                        var (current, value) = samples[i];
                        var scheduledReset = selectReset?.Invoke(previous);
                        double height = MapY(value);
                        if (!autoScale && value > previousValue &&
                            FindResetTime(previous.T, current.T, scheduledReset, value, previousValue) is { } reset)
                        {
                            double resetX = MapX(reset);
                            ExtendTo(resetX, heights[^1]);
                            AppendCurve(line, coordinates, heights);
                            line.LineTo(new Point(resetX, height), isStroked: true, isSmoothJoin: false);
                            coordinates.Clear();
                            heights.Clear();
                            coordinates.Add(resetX);
                            heights.Add(height);
                        }
                        ExtendTo(MapX(current.T), height);
                    }
                    ExtendTo(PlotEnd, heights[^1]);
                    AppendCurve(line, coordinates, heights);
                }
                var last = new Point(PlotEnd, heights[^1]);
                dc.DrawGeometry(null, new Pen(color, 1.4)
                {
                    LineJoin = PenLineJoin.Round,
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round
                }, path);
                dc.DrawEllipse(color, null, last, 1.8, 1.8);
                return true;

                void ExtendTo(double x, double height)
                {
                    if (x > coordinates[^1])
                    {
                        coordinates.Add(x);
                        heights.Add(height);
                    }
                }
            }
        }
        drawing.Freeze();
        _drawing = drawing;
        InvalidateVisual();
    }

    private static DateTimeOffset? FindResetTime(DateTimeOffset previous, DateTimeOffset current,
        DateTimeOffset? scheduledReset, int value, int previousValue)
    {
        if (scheduledReset is { } reset && previous < reset && reset <= current)
            return reset;

        // Without a reset time in this interval, only treat a large jump back near full quota as a reset.
        return value >= 90 && value - previousValue >= 25 ? current : null;
    }

    private static void AppendCurve(StreamGeometryContext line, List<double> coordinates, List<double> heights)
    {
        if (coordinates.Count < 2)
            return;

        var slopes = new double[coordinates.Count - 1];
        for (int i = 0; i < slopes.Length; i++)
            slopes[i] = (heights[i + 1] - heights[i]) / (coordinates[i + 1] - coordinates[i]);

        var tangents = new double[coordinates.Count];
        for (int i = 1; i < tangents.Length - 1; i++)
        {
            double left = slopes[i - 1], right = slopes[i];
            // A monotone cubic rounds changes without creating peaks between readings.
            if (left * right > 0)
                tangents[i] = 2 * left * right / (left + right);
        }

        double start = coordinates[0];
        double end = coordinates[^1];
        for (double x = start + 0.25; x < end; x += 0.25)
        {
            double weightedHeight = 0;
            for (int i = -KernelRadius; i <= KernelRadius; i++)
                weightedHeight += SmoothingWeights[i + KernelRadius] * Interpolate(x + i * SmoothingSigma / SamplesPerSigma);

            // Fade the filter at the edges to preserve readings next to resets and at the plot boundaries.
            double edge = Math.Min(1, Math.Min(x - start, end - x) / (2 * SmoothingSigma));
            double blend = edge * edge * (3 - 2 * edge);
            double y = (1 - blend) * Interpolate(x) + blend * weightedHeight / WeightSum;
            line.LineTo(new Point(x, y), true, true);
        }
        line.LineTo(new Point(end, heights[^1]), true, false);

        double Interpolate(double x)
        {
            if (x <= start)
                return heights[0];
            if (x >= end)
                return heights[^1];

            int index = coordinates.BinarySearch(x);
            if (index >= 0)
                return heights[index];

            index = ~index - 1;
            double span = coordinates[index + 1] - coordinates[index];
            double t = (x - coordinates[index]) / span;
            double remaining = 1 - t;
            return remaining * remaining * ((1 + 2 * t) * heights[index] + t * span * tangents[index])
                + t * t * ((3 - 2 * t) * heights[index + 1] - remaining * span * tangents[index + 1]);
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        dc.DrawDrawing(_drawing);
    }
}
