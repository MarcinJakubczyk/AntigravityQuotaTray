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
    private int _percent = DefaultPercent;
    private double _presentationScale = 1;

    public static PopupZoom For(Window window)
    {
        if (window.GetValue(ZoomProperty) is PopupZoom zoom)
            return zoom;

        zoom = new PopupZoom(window);
        window.SetValue(ZoomProperty, zoom);
        return zoom;
    }

    public double Factor => _percent / 100.0;

    public double CompactWidthRatio(double previousFactor) => Math.Max(1, Factor) / Math.Max(1, previousFactor);

    public bool TryApply(Key key, ModifierKeys modifiers)
    {
        if (modifiers != ModifierKeys.Control &&
            !(modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && key == Key.OemPlus))
            return false;

        var target = key switch
        {
            Key.Add or Key.OemPlus => Math.Min(150, _percent + 10),
            Key.Subtract or Key.OemMinus => Math.Max(80, _percent - 10),
            Key.D0 or Key.NumPad0 => DefaultPercent,
            _ => 0
        };
        if (target == 0)
            return false;

        if (target != _percent)
        {
            _percent = target;
            ApplyScale();
        }
        return true;
    }

    public void SetPresentationScale(double scale)
    {
        _presentationScale = scale;
        ApplyScale();
    }

    private void ApplyScale()
    {
        if (window.Content is Border { Child: FrameworkElement content })
        {
            var scale = Factor * _presentationScale;
            content.LayoutTransform = scale == 1 ? Transform.Identity : new ScaleTransform(scale, scale);
        }
    }
}
