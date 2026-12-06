using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace AntigravityQuotaTray.UI;

internal static class PopupHeaderActions
{
    public static void Attach(Window window, ToggleButton toggle, FrameworkElement actions)
    {
        window.Deactivated += (_, _) => toggle.IsChecked = false;
        window.IsVisibleChanged += (_, _) =>
        {
            if (!window.IsVisible)
                toggle.IsChecked = false;
        };
        window.AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler((_, e) =>
        {
            if (toggle.IsChecked == true && !Contains(e.OriginalSource as DependencyObject))
                toggle.IsChecked = false;
        }), handledEventsToo: true);

        bool Contains(DependencyObject? source)
        {
            while (source is FrameworkContentElement content)
                source = content.Parent;

            return source is Visual visual &&
                (visual == toggle || visual == actions || toggle.IsAncestorOf(visual) || actions.IsAncestorOf(visual));
        }
    }
}
