using System.Windows;
using System.Windows.Media;
using AntigravityQuotaTray.Models;

namespace AntigravityQuotaTray.UI;

public sealed class HistoryMiniature : FrameworkElement
{
    private const double MaxTransitionWidth = 3;
    private DrawingGroup _drawing = new();

    public HistoryMiniature()
    {
        Width = 86;
        Height = 19;
        RenderOptions.SetEdgeMode(this, EdgeMode.Unspecified);
    }

    internal void Update(IReadOnlyList<HistoryPoint> points, DateTimeOffset start, DateTimeOffset end,
        Func<HistoryPoint, int?> primary, Func<HistoryPoint, int?>? weekly = null)
    {
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open())
        {
            var first = Samples(primary);
            var second = weekly is null ? [] : Samples(weekly);
            var values = first.Concat(second).Select(p => p.Value).DefaultIfEmpty();
            double low = values.Min();
            double high = values.Max();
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
                    samples.Add((4 + 78 * Math.Max(0, (point.T - start) / (end - start)), value));
                }
                return samples;
            }

            bool Draw(List<(double X, int Value)> samples, Brush color)
            {
                if (samples.Count == 0)
                    return false;

                var path = new StreamGeometry();
                Point last = default;
                using (var line = path.Open())
                {
                    for (int i = 0; i < samples.Count; i++)
                    {
                        var (x, value) = samples[i];
                        var y = high == low ? 9.5 : 16 - 13 * Math.Clamp((value - low) / (high - low), 0, 1);
                        var next = new Point(x, y);
                        if (i == 0)
                            line.BeginFigure(next, false, false);
                        else if (y == last.Y)
                        {
                            line.LineTo(next, true, true);
                        }
                        else
                        {
                            // Keep the new reading at its original time and soften only the preceding edge.
                            var startX = Math.Max(last.X, x - MaxTransitionWidth);
                            var controlX = (startX + x) / 2;
                            line.LineTo(new Point(startX, last.Y), true, true);
                            line.BezierTo(new Point(controlX, last.Y), new Point(controlX, y), next, true, true);
                        }
                        last = next;
                    }
                    last.X = 82;
                    line.LineTo(last, true, true);
                }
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

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        dc.DrawDrawing(_drawing);
    }
}
