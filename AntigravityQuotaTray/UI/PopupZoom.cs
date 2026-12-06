using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AntigravityQuotaTray.Models;

namespace AntigravityQuotaTray.UI;

internal sealed class PopupZoom(Window window)
{
    private static readonly DependencyProperty ZoomProperty =
        DependencyProperty.RegisterAttached("Zoom", typeof(PopupZoom), typeof(PopupZoom));

    private const int DefaultPercent = 100;
    private const int MinimumPercent = 80;
    private const int MaximumPercent = 150;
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
    public double CompactWidthFactor => Math.Max(1, CompactFactor);
    public PopupZoomSettings Settings => new(_compactPercent, _presentationPercent);

    public void Restore(PopupZoomSettings settings)
    {
        _compactPercent = Normalize(settings.CompactPercent);
        _presentationPercent = Normalize(settings.FullScreenPercent);
        ApplyScale();
    }

    private static int Normalize(int percent) =>
        percent is >= MinimumPercent and <= MaximumPercent && percent % 10 == 0 ? percent : DefaultPercent;

    public bool TryApply(Key key, ModifierKeys modifiers, int steps)
    {
        if (modifiers != ModifierKeys.Control &&
            !(modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && key == Key.OemPlus))
            return false;

        ref var percent = ref (_presentationScale.HasValue ? ref _presentationPercent : ref _compactPercent);
        var target = key switch
        {
            Key.Add or Key.OemPlus => Math.Min(MaximumPercent, percent + 10 * steps),
            Key.Subtract or Key.OemMinus => Math.Max(MinimumPercent, percent - 10 * steps),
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
