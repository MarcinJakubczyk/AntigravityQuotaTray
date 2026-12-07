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
        Func<HistoryPoint, int?> primary, Func<HistoryPoint, int?>? weekly = null, bool autoScale = false)
    {
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open())
        {
            var first = Samples(primary);
            var second = weekly is null ? [] : Samples(weekly);
            double low = 0;
            double high = 100;
            if (autoScale)
            {
                var values = first.Concat(second).Select(p => p.Value).DefaultIfEmpty();
                low = values.Min();
                high = values.Max();
            }
            var hasData = Draw(first, weekly is null ? Brushes.Goldenrod : Brushes.DeepSkyBlue);
            if (weekly != null)
                hasData |= Draw(second, Brushes.MediumAquamarine);
            if (!hasData)
                dc.DrawLine(new Pen(Brushes.Gray, 1) { DashStyle = DashStyles.Dash }, new Point(5, 10), new Point(81, 10));

            List<(double X, int Value)> Samples(Func<HistoryPoint, int?> select)
            {
                var samples = new List<(double X, int Value)>();
                foreach (var point in points)
                {
                    if (point.T > end || select(point) is not int value)
                        continue;
                    if (point.T <= start)
                        samples.Clear();
                    var x = end > start
                        ? PlotStart + (PlotEnd - PlotStart) * Math.Max(0, (point.T - start) / (end - start))
                        : PlotEnd;
                    if (samples.Count > 0 && x == samples[^1].X)
                        samples[^1] = (x, value);
                    else
                        samples.Add((x, value));
                }
                return samples;
            }

            bool Draw(List<(double X, int Value)> samples, Brush color)
            {
                if (samples.Count == 0)
                    return false;

                var coordinates = samples.Select(sample => sample.X).ToList();
                var heights = samples.Select(sample => high == low
                    ? (PlotTop + PlotBottom) / 2
                    : PlotBottom - (PlotBottom - PlotTop) * Math.Clamp((sample.Value - low) / (high - low), 0, 1))
                    .ToList();
                var last = new Point(PlotEnd, heights[^1]);
                if (coordinates[^1] < PlotEnd)
                {
                    coordinates.Add(PlotEnd);
                    heights.Add(last.Y);
                }
                var path = BuildCurve(coordinates, heights);
                dc.DrawGeometry(null, new Pen(color, 1.4)
                {
                    LineJoin = PenLineJoin.Round,
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round
                }, path);
                dc.DrawEllipse(color, null, last, 1.8, 1.8);
                return true;
            }
        }
        drawing.Freeze();
        _drawing = drawing;
        InvalidateVisual();
    }

    private static StreamGeometry BuildCurve(List<double> coordinates, List<double> heights)
    {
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
        var path = new StreamGeometry();
        using var line = path.Open();
        line.BeginFigure(new Point(start, heights[0]), false, false);
        for (double x = start + 0.25; x < PlotEnd; x += 0.25)
        {
            double weightedHeight = 0;
            for (int i = -KernelRadius; i <= KernelRadius; i++)
                weightedHeight += SmoothingWeights[i + KernelRadius] * Interpolate(x + i * SmoothingSigma / SamplesPerSigma);

            // Fade the filter at the edges to preserve the first and latest readings.
            double edge = Math.Min(1, Math.Min(x - start, PlotEnd - x) / (2 * SmoothingSigma));
            double blend = edge * edge * (3 - 2 * edge);
            double y = (1 - blend) * Interpolate(x) + blend * weightedHeight / WeightSum;
            line.LineTo(new Point(x, y), true, true);
        }
        line.LineTo(new Point(PlotEnd, heights[^1]), true, true);
        return path;

        double Interpolate(double x)
        {
            if (x <= start)
                return heights[0];
            if (x >= PlotEnd)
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
