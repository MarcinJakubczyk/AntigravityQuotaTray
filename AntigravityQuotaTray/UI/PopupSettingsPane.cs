using System.Windows;
using System.Windows.Controls;
using AntigravityQuotaTray.Tray;
using Point = System.Drawing.Point;

namespace AntigravityQuotaTray.UI;

internal sealed class PopupSettingsPane(Window window, ColumnDefinition bodyColumn,
    ColumnDefinition settingsColumn, Border panel)
{
    private const double PanelWidth = 310;
    private double _expandedWidth;
    private Point _restoreOffset;

    public bool IsOpen => panel.Visibility == Visibility.Visible;
    public double CompactWidth => IsOpen && window.Width == _expandedWidth ? window.Width - PanelWidth : window.Width;

    public void SetVisible(bool visible)
    {
        if (visible == IsOpen)
        {
            return;
        }

        var compactWidth = CompactWidth;
        var offset = PopupPlacementHelper.ResizeWithinWorkingArea(window, () =>
        {
            panel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            bodyColumn.Width = new GridLength(visible ? compactWidth - 30 : 1, GridUnitType.Star);
            settingsColumn.Width = new GridLength(visible ? PanelWidth : 0, GridUnitType.Star);
            window.Width = visible ? compactWidth + PanelWidth : compactWidth;
            _expandedWidth = visible ? window.Width : 0;
        }, _restoreOffset);
        _restoreOffset = visible ? offset : default;
    }

    public void ResetPositionOffset() => _restoreOffset = default;
}
