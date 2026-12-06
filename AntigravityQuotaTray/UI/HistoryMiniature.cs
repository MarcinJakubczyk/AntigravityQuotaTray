using System.Windows;
using System.Windows.Media;
using AntigravityQuotaTray.Models;

namespace AntigravityQuotaTray.UI;

public sealed class HistoryMiniature : FrameworkElement
{
    private const double GentleTransitionWidth = 20;
    private const double SteepTransitionWidth = 8;
    private const double PlotHeight = 13;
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
                var last = PlotPoint(samples[0]);
                using (var line = path.Open())
                {
                    line.BeginFigure(last, false, false);
                    for (int i = 1; i < samples.Count; i++)
                    {
                        var next = PlotPoint(samples[i]);
                        if (next.Y == last.Y)
                            continue;

                        // Repeated readings leave room to curve into the next change.
                        // Larger moves in the plot transition over a shorter distance.
                        var change = Math.Abs(next.Y - last.Y) / PlotHeight;
                        var width = GentleTransitionWidth - (GentleTransitionWidth - SteepTransitionWidth) * change;
                        var startX = Math.Max(last.X, next.X - width);
                        var controlX = (startX + next.X) / 2;
                        line.LineTo(new Point(startX, last.Y), true, true);
                        line.BezierTo(new Point(controlX, last.Y), new Point(controlX, next.Y), next, true, true);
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

            Point PlotPoint((double X, int Value) sample)
            {
                var y = high == low ? 9.5 : 16 - PlotHeight * Math.Clamp((sample.Value - low) / (high - low), 0, 1);
                return new Point(sample.X, y);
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
