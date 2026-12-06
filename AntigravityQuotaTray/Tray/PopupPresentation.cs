using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using AntigravityQuotaTray.UI;
using Rectangle = System.Drawing.Rectangle;

namespace AntigravityQuotaTray.Tray;

internal sealed class PopupPresentation(Window window)
{
    private static readonly DependencyProperty ActiveProperty =
        DependencyProperty.RegisterAttached("Active", typeof(bool), typeof(PopupPresentation));
    private const int ShiftIntervalMs = 60_000;
    private static readonly (int X, int Y)[] Offsets =
        [(0, 0), (3, 0), (3, 3), (0, 3), (-3, 3), (-3, 0), (-3, -3), (0, -3), (3, -3)];

    private SizeToContent _sizeToContent;
    private double _width;
    private double _compactZoom;
    private double _height;
    private Rectangle? _bounds;
    private bool _dimmed;
    private int _shiftStep = -1;
    private long _entered;
    private BorderState? _frameState;

    public static bool IsActive(Window window) => (bool)window.GetValue(ActiveProperty);

    public void Show(Rectangle bounds)
    {
        if (_bounds == bounds && PopupPlacementHelper.GetBounds(window) == bounds)
        {
            return;
        }

        var handle = new WindowInteropHelper(window).Handle;
        if (_bounds is null)
        {
            CloseSettings();
            _width = window.Width;
            _compactZoom = PopupZoom.For(window).Factor;
            _height = window.Height;
            _sizeToContent = window.SizeToContent;
            var frame = (System.Windows.Controls.Border)window.Content;
            _frameState = new(frame.BorderThickness, frame.CornerRadius, window.Background);
            frame.CornerRadius = new CornerRadius(0);
            frame.BorderThickness = new Thickness(0);
            window.Background = Brushes.Black;
            _entered = Environment.TickCount64;
            window.SetValue(ActiveProperty, true);
            window.SizeToContent = SizeToContent.Manual;
        }

        _bounds = bounds;
        window.MaxWidth = double.PositiveInfinity;
        window.MaxHeight = double.PositiveInfinity;
        NativeMethods.SetWindowBounds(handle, bounds);
        var dpi = Math.Max(96u, NativeMethods.GetDpiForWindow(handle)) / 96.0;
        window.Width = bounds.Width / dpi;
        window.Height = bounds.Height / dpi;
        var layoutHeight = window is PopupWindow ? 460 : 435;
        var scale = Math.Clamp(Math.Min(window.Width / 390, window.Height / layoutHeight), 0.6, 2.8);
        switch (window)
        {
            case PopupWindow quota: quota.SetPresentation(true, scale); break;
            case SessionPopupWindow session: session.SetPresentation(true, scale); break;
        }
        window.UpdateLayout();
        NativeMethods.SetWindowBounds(handle, bounds);
    }

    public void SetProtection(bool dim, long now)
    {
        if (_bounds is null || window.Content is not FrameworkElement frame)
        {
            return;
        }

        if (_dimmed != dim)
        {
            _dimmed = dim;
            var brightness = dim ? 0.2 : 1;
            if (SystemParameters.ClientAreaAnimation)
            {
                frame.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(brightness,
                    TimeSpan.FromSeconds(dim ? 3 : 0.2)));
            }
            else
            {
                frame.Opacity = brightness;
            }
        }

        var step = (int)(((now - _entered) / ShiftIntervalMs) % Offsets.Length);
        if (step != _shiftStep && frame is System.Windows.Controls.Border border && border.Child is FrameworkElement content)
        {
            _shiftStep = step;
            var offset = Offsets[step];
            var dpi = VisualTreeHelper.GetDpi(window);
            content.RenderTransform = new TranslateTransform(offset.X / dpi.DpiScaleX, offset.Y / dpi.DpiScaleY);
        }
    }

    public void Restore()
    {
        if (_frameState is not { } state)
        {
            return;
        }

        CloseSettings();
        var frame = (System.Windows.Controls.Border)window.Content;
        frame.BeginAnimation(UIElement.OpacityProperty, null);
        frame.Opacity = 1;
        if (frame.Child is FrameworkElement content)
        {
            content.RenderTransform = Transform.Identity;
        }
        frame.CornerRadius = state.Radius;
        frame.BorderThickness = state.Thickness;
        window.Background = state.Background;
        _frameState = null;
        _bounds = null;
        _dimmed = false;
        _shiftStep = -1;
        window.SetValue(ActiveProperty, false);
        switch (window)
        {
            case PopupWindow quota: quota.SetPresentation(false, 1); break;
            case SessionPopupWindow session: session.SetPresentation(false, 1); break;
        }
        window.Width = _width * PopupZoom.For(window).CompactWidthRatio(_compactZoom);
        window.Height = _height;
        window.SizeToContent = _sizeToContent;
    }

    private void CloseSettings()
    {
        switch (window)
        {
            case PopupWindow quota: quota.CloseSettingsForPresentation(); break;
            case SessionPopupWindow session: session.CloseSettingsForPresentation(); break;
        }
    }

    private sealed record BorderState(Thickness Thickness, CornerRadius Radius, Brush Background);
}
