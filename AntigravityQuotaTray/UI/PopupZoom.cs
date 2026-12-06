using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace AntigravityQuotaTray.UI;

internal sealed class PopupZoom(Window window)
{
    private static readonly DependencyProperty ZoomProperty =
        DependencyProperty.RegisterAttached("Zoom", typeof(PopupZoom), typeof(PopupZoom));

    private const int DefaultPercent = 100;
    private int _compactPercent = DefaultPercent;
    private int _presentationPercent = DefaultPercent;
    private double? _presentationScale;

    public static PopupZoom For(Window window)
    {
        if (window.GetValue(ZoomProperty) is PopupZoom zoom)
            return zoom;

        zoom = new PopupZoom(window);
        window.SetValue(ZoomProperty, zoom);
        return zoom;
    }

    public double CompactFactor => _compactPercent / 100.0;

    public double CompactWidthRatio(double previousFactor) => Math.Max(1, CompactFactor) / Math.Max(1, previousFactor);

    public bool TryApply(Key key, ModifierKeys modifiers, int steps)
    {
        if (modifiers != ModifierKeys.Control &&
            !(modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && key == Key.OemPlus))
            return false;

        ref var percent = ref (_presentationScale.HasValue ? ref _presentationPercent : ref _compactPercent);
        var target = key switch
        {
            Key.Add or Key.OemPlus => Math.Min(150, percent + 10 * steps),
            Key.Subtract or Key.OemMinus => Math.Max(80, percent - 10 * steps),
            Key.D0 or Key.NumPad0 => DefaultPercent,
            _ => 0
        };
        if (target == 0)
            return false;

        if (target != percent)
        {
            percent = target;
            ApplyScale();
        }
        return true;
    }

    public void SetPresentationScale(double? scale)
    {
        _presentationScale = scale;
        ApplyScale();
    }

    private void ApplyScale()
    {
        if (window.Content is Border { Child: FrameworkElement content })
        {
            var scale = _presentationScale is { } fit ? fit * (_presentationPercent / 100.0) : CompactFactor;
            content.LayoutTransform = scale == 1 ? Transform.Identity : new ScaleTransform(scale, scale);
        }
    }
}
