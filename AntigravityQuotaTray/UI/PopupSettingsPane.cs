using System.Windows;
using System.Windows.Controls;
using AntigravityQuotaTray.Tray;
using Point = System.Drawing.Point;

namespace AntigravityQuotaTray.UI;

internal sealed class PopupSettingsPane(Window window, ColumnDefinition settingsColumn, Border panel)
{
    private const double PanelWidth = 310;
    private Point _restoreOffset;

    public bool IsOpen => panel.Visibility == Visibility.Visible;
    public double CompactWidth => Math.Max(window.MinWidth, window.Width - WidthOffset);
    public double MinimumResizeWidth => window.MinWidth + WidthOffset;
    private double WidthOffset => IsOpen && !PopupPresentation.IsActive(window) ? PanelWidth * PopupZoom.For(window).CompactFactor : 0;

    public void SetCompactWidth(double width) => window.Width = width + WidthOffset;

    public void SetVisible(bool visible)
    {
        if (!PopupPresentation.IsActive(window))
        {
            panel.ClearValue(Grid.ColumnProperty);
            Grid.SetColumn(panel, 1);
            panel.ClearValue(FrameworkElement.HorizontalAlignmentProperty);
            panel.ClearValue(FrameworkElement.WidthProperty);
        }
        if (visible == IsOpen)
        {
            return;
        }

        if (PopupPresentation.IsActive(window))
        {
            panel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            settingsColumn.Width = new GridLength(0);
            Grid.SetColumn(panel, 0);
            panel.HorizontalAlignment = HorizontalAlignment.Right;
            panel.Width = PanelWidth;
            return;
        }

        var compactWidth = CompactWidth;
        var offset = PopupPlacementHelper.ResizeWithinWorkingArea(window, () =>
        {
            panel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            settingsColumn.Width = new GridLength(visible ? PanelWidth : 0);
            SetCompactWidth(compactWidth);
        }, _restoreOffset);
        _restoreOffset = visible ? offset : default;
    }

    public void ResetPositionOffset() => _restoreOffset = default;
}
