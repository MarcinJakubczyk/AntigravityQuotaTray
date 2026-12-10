using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using AntigravityQuotaTray.Tray;

namespace AntigravityQuotaTray.UI;

internal sealed class PopupBackgroundDrag
{
    private Point? _start;

    public PopupBackgroundDrag(Window window, ScrollViewer body, Border settings, Action movePopup)
    {
        var frame = (Border)window.Content;
        var settingsScroll = (ScrollViewer)settings.Child;
        frame.PreviewMouseLeftButtonDown += (_, e) =>
        {
            var position = e.GetPosition(window);
            _start = e.ClickCount == 1 && !PopupPresentation.IsActive(window) &&
                !PopupResize.IsResizeTarget(window, position) &&
                (IsBackground(frame, body, e.OriginalSource) || IsBackground(settings, settingsScroll, e.OriginalSource))
                ? position
                : null;
        };
        window.PreviewMouseLeftButtonUp += (_, _) => _start = null;
        window.MouseLeave += (_, _) => _start = null;
        window.IsVisibleChanged += (_, _) => _start = null;
        window.PreviewMouseMove += (_, e) =>
        {
            if (_start is not { } start)
                return;

            if (e.LeftButton != MouseButtonState.Pressed || PopupPresentation.IsActive(window))
            {
                _start = null;
                return;
            }

            var offset = e.GetPosition(window) - start;
            if (Math.Abs(offset.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(offset.Y) < SystemParameters.MinimumVerticalDragDistance)
            {
                return;
            }

            _start = null;
            e.Handled = true;
            movePopup();
        };
    }

    internal static bool IsBackground(Border frame, ScrollViewer body, object? source) =>
        source == frame || source == body || source == body.Content ||
        source is FrameworkElement element && element.TemplatedParent == body && element is not ScrollBar;
}
