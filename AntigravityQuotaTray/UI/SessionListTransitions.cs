using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace AntigravityQuotaTray.UI;

internal sealed class SessionListTransitions(Canvas overlay)
{
    private const int MaxDepartures = 8;
    private static readonly TimeSpan EnterDuration = TimeSpan.FromMilliseconds(220);
    private static readonly TimeSpan MoveDuration = TimeSpan.FromMilliseconds(240);
    private static readonly TimeSpan ExitDuration = TimeSpan.FromMilliseconds(140);

    public Dictionary<FrameworkElement, Rect> Capture(IEnumerable<FrameworkElement> elements,
        HashSet<FrameworkElement> retained)
    {
        var positions = new Dictionary<FrameworkElement, Rect>();
        var viewport = new Rect(overlay.RenderSize);
        foreach (var element in elements)
        {
            if (element.IsVisible && Bounds(element) is { } bounds && bounds.IntersectsWith(viewport))
            {
                if (retained.Contains(element))
                {
                    positions.Add(element, bounds);
                }
                else if (overlay.Children.Count < MaxDepartures)
                {
                    FadeOut(element, bounds);
                }
            }
        }
        return positions;
    }

    public void Play(IEnumerable<FrameworkElement> elements, Dictionary<FrameworkElement, Rect> previous)
    {
        foreach (var element in elements)
        {
            element.RenderTransform = Transform.Identity;
        }
        overlay.UpdateLayout();

        var viewport = new Rect(overlay.RenderSize);
        foreach (var element in elements)
        {
            if (Bounds(element) is not { } target || !target.IntersectsWith(viewport))
                continue;

            if (previous.TryGetValue(element, out var from))
            {
                var dx = from.X - target.X;
                var dy = from.Y - target.Y;
                if (Math.Abs(dx) >= 1 || Math.Abs(dy) >= 1)
                    Slide(element, dx, dy, 0, 0, MoveDuration);
            }
            else
            {
                // A short horizontal reveal leaves the vertical movement to rows changing places.
                Slide(element, 10, 0, 0, 0, EnterDuration);
                element.BeginAnimation(UIElement.OpacityProperty, Animate(0, element.Opacity, EnterDuration));
            }
        }
    }

    public void Clear() => overlay.Children.Clear();

    private Rect? Bounds(FrameworkElement element)
    {
        if (element.ActualWidth <= 0 || element.ActualHeight <= 0 ||
            PresentationSource.FromVisual(element) is null)
            return null;

        return element.TransformToVisual(overlay).TransformBounds(new Rect(element.RenderSize));
    }

    private void FadeOut(FrameworkElement element, Rect bounds)
    {
        // Snapshot only the visible area. The old row can leave the layout and input tree immediately.
        var visible = Rect.Intersect(bounds, new Rect(overlay.RenderSize));
        if (visible.Width <= 0 || visible.Height <= 0)
            return;

        var dpi = VisualTreeHelper.GetDpi(overlay);
        var snapshot = new RenderTargetBitmap((int)Math.Ceiling(visible.Width * dpi.DpiScaleX),
            (int)Math.Ceiling(visible.Height * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        var drawing = new DrawingVisual();
        using (var context = drawing.RenderOpen())
        {
            context.DrawRectangle(new VisualBrush(element) { Stretch = Stretch.Fill }, null,
                new Rect(bounds.X - visible.X, bounds.Y - visible.Y, bounds.Width, bounds.Height));
        }
        snapshot.Render(drawing);
        snapshot.Freeze();

        var image = new Image { Source = snapshot, Width = visible.Width, Height = visible.Height };
        Canvas.SetLeft(image, visible.X);
        Canvas.SetTop(image, visible.Y);
        overlay.Children.Add(image);
        Slide(image, 0, 0, -8, 0, ExitDuration);
        var fade = Animate(1, 0, ExitDuration);
        fade.Completed += (_, _) => overlay.Children.Remove(image);
        image.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    private static void Slide(UIElement element, double fromX, double fromY, double toX, double toY, TimeSpan duration)
    {
        var translation = new TranslateTransform();
        element.RenderTransform = translation;
        if (fromX != toX)
            translation.BeginAnimation(TranslateTransform.XProperty, Animate(fromX, toX, duration));
        if (fromY != toY)
            translation.BeginAnimation(TranslateTransform.YProperty, Animate(fromY, toY, duration));
    }

    private static DoubleAnimation Animate(double from, double to, TimeSpan duration) => new(from, to, duration)
    {
        EasingFunction = new QuinticEase { EasingMode = EasingMode.EaseOut },
        FillBehavior = FillBehavior.Stop
    };
}
