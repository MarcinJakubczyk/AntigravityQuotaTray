using System.Drawing;
using System.Windows.Forms;
using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;
using AntigravityQuotaTray.UI;

namespace AntigravityQuotaTray.Tray;

public sealed class TrayManager : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _menu;
    private readonly PopupWindow _popup;
    private readonly ToolStripMenuItem _refreshMenuItem;
    private readonly ToolStripMenuItem _toggleMenuItem;
    private readonly ToolStripMenuItem _sessionSettingsMenuItem;
    private readonly ToolStripMenuItem _autostartMenuItem;
    private readonly ToolStripMenuItem _codexIconMenuItem;
    private readonly ToolStripMenuItem _openFolderMenuItem;
    private readonly ToolStripMenuItem _exitMenuItem;
    private readonly TrayPopupController _popupController;

    private Icon? _currentIcon;
    private NotifyIcon? _codexNotifyIcon;
    private PrimaryQuotaSource _mainIconSource = PrimaryQuotaSource.AntigravityGemini;
    private bool _disposed;

    public event Action? RefreshRequested;
    public event Action? PopupOpening;
    internal event Action? SessionSettingsRequested;
    public event Action<bool>? AutostartToggledFromMenu;
    public event Action<bool>? CodexTrayIconToggledFromMenu;
    public event Action? OpenDataFolderRequested;
    public event Action? ExitRequested;
    internal event Action<PopupGeometry>? PopupGeometryChanged;

    internal bool IsHoverWatchActive => _popupController.IsHoverWatchActive;
    internal TrayPopupController PopupController => _popupController;
    internal bool IsCodexTrayIconVisible => _codexNotifyIcon?.Visible == true;

    public TrayManager(PopupWindow popup, AppSettings initialSettings)
        : this(popup, initialSettings, new TrayPopupCoordinator())
    {
    }

    internal TrayManager(PopupWindow popup, AppSettings initialSettings, TrayPopupCoordinator coordinator)
    {
        _popup = popup;

        _popupController = new TrayPopupController(popup, () => popup.IsPinned, popup.SetPinned,
            () => popup.IsSettingsOpen || popup.IsHistoryOpen, coordinator, initialSettings.OpenOnHover, initialSettings.QuotaPopupGeometry,
            rememberSize: true, savedWidth: () => popup.CompactWidth, setSavedWidth: popup.SetCompactWidth,
            zoomSettings: initialSettings.QuotaPopupZoom);
        _popupController.PopupOpening += () => PopupOpening?.Invoke();
        _popupController.TrayIconHovered += OnTrayIconHovered;
        _popupController.GeometryChanged += geometry => PopupGeometryChanged?.Invoke(geometry);
        _popup.Dragged += _popupController.OnPopupDragged;
        _popup.ResizeStarted += _popupController.OnPopupResizeStarted;
        _popup.Resized += _popupController.OnPopupResizing;
        _popup.PositionPinned += _popupController.SavePopupGeometry;
        _popup.PinChanged += _popupController.OnPinChanged;

        _menu = DarkMenuRenderer.CreateMenu();

        _refreshMenuItem = new ToolStripMenuItem();
        _refreshMenuItem.Click += (_, _) => RefreshRequested?.Invoke();

        _toggleMenuItem = new ToolStripMenuItem();
        _toggleMenuItem.Click += (_, _) => _popupController.ToggleFromClick();

        _sessionSettingsMenuItem = new ToolStripMenuItem();
        _sessionSettingsMenuItem.Click += (_, _) => SessionSettingsRequested?.Invoke();

        _autostartMenuItem = new ToolStripMenuItem
        {
            Checked = initialSettings.AutostartEnabled,
            CheckOnClick = true
        };
        _autostartMenuItem.Click += (_, _) => AutostartToggledFromMenu?.Invoke(_autostartMenuItem.Checked);

        _codexIconMenuItem = new ToolStripMenuItem
        {
            Checked = initialSettings.ShowCodexTrayIcon,
            CheckOnClick = true
        };
        _codexIconMenuItem.Click += (_, _) => CodexTrayIconToggledFromMenu?.Invoke(_codexIconMenuItem.Checked);

        _openFolderMenuItem = new ToolStripMenuItem();
        _openFolderMenuItem.Click += (_, _) => OpenDataFolderRequested?.Invoke();

        _exitMenuItem = new ToolStripMenuItem();
        _exitMenuItem.Click += (_, _) => ExitRequested?.Invoke();

        ApplyLanguage(initialSettings.Language);

        _menu.Items.Add(_refreshMenuItem);
        _menu.Items.Add(_toggleMenuItem);
        _menu.Items.Add(_sessionSettingsMenuItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_codexIconMenuItem);
        _menu.Items.Add(_autostartMenuItem);
        _menu.Items.Add(_openFolderMenuItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_exitMenuItem);

        _currentIcon = TrayIconRenderer.RenderGeminiIcon(null, initialSettings.TrayIconStyle);
        _notifyIcon = CreateNotifyIcon(_currentIcon, TrayIconRenderer.BuildTooltipText(null, initialSettings.Language));
    }

    private NotifyIcon CreateNotifyIcon(Icon icon, string tooltip)
    {
        var notifyIcon = new NotifyIcon
        {
            Icon = icon,
            Text = tooltip,
            ContextMenuStrip = _menu,
            Visible = true
        };

        notifyIcon.MouseMove += _popupController.OnMouseMove;
        notifyIcon.MouseClick += _popupController.OnMouseClick;
        return notifyIcon;
    }

    public void UpdateDisplay(QuotaSnapshot? snapshot, AppSettings settings, ProviderAvailability providers)
    {
        _popupController.SetOpenOnHover(settings.OpenOnHover);
        var source = providers.ResolveTraySource(settings, snapshot);
        _mainIconSource = source;
        _autostartMenuItem.Checked = settings.AutostartEnabled;
        _codexIconMenuItem.Checked = settings.ShowCodexTrayIcon;
        ApplyLanguage(settings.Language);

        var newIcon = TrayIconRenderer.RenderIcon(snapshot, settings.TrayIconStyle, source);
        var oldIcon = _currentIcon;
        _currentIcon = newIcon;
        _notifyIcon.Icon = newIcon;
        _notifyIcon.Text = TrayIconRenderer.BuildTooltipText(snapshot, settings.Language, source);
        oldIcon?.Dispose();

        if (providers.HasSeparateCodexTrayIcon(settings))
        {
            const PrimaryQuotaSource codex = PrimaryQuotaSource.OpenAiCodex;
            var icon = TrayIconRenderer.RenderIcon(snapshot, settings.TrayIconStyle, codex);
            var tooltip = TrayIconRenderer.BuildTooltipText(snapshot, settings.Language, codex);
            if (_codexNotifyIcon is null)
            {
                _codexNotifyIcon = CreateNotifyIcon(icon, tooltip);
            }
            else
            {
                var previous = _codexNotifyIcon.Icon;
                _codexNotifyIcon.Icon = icon;
                _codexNotifyIcon.Text = tooltip;
                previous?.Dispose();
            }
        }
        else
        {
            RemoveCodexNotifyIcon();
        }
    }

    private void OnTrayIconHovered(object? icon)
    {
        if (ReferenceEquals(icon, _notifyIcon))
        {
            _popup.ScrollToQuotaSource(_mainIconSource);
        }
        else if (_codexNotifyIcon is not null && ReferenceEquals(icon, _codexNotifyIcon))
        {
            _popup.ScrollToQuotaSource(PrimaryQuotaSource.OpenAiCodex);
        }
    }

    private void RemoveCodexNotifyIcon()
    {
        if (_codexNotifyIcon is { } notifyIcon)
        {
            _codexNotifyIcon = null;
            notifyIcon.Visible = false;
            var icon = notifyIcon.Icon;
            notifyIcon.Dispose();
            icon?.Dispose();
        }
    }

    private void ApplyLanguage(AppLanguage language)
    {
        var s = AppStrings.For(language);
        _refreshMenuItem.Text = s.MenuRefreshNow;
        _codexIconMenuItem.Text = s.MenuSeparateCodexTrayIcon;
        _toggleMenuItem.Text = s.MenuToggleWindow;
        _sessionSettingsMenuItem.Text = s.SessionSettings;
        _autostartMenuItem.Text = s.MenuAutostart;
        _openFolderMenuItem.Text = s.MenuOpenDataFolder;
        _exitMenuItem.Text = s.MenuExit;
    }

    internal void ShowPopupFromClick() => _popupController.ShowFromClick();

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _popup.PinChanged -= _popupController.OnPinChanged;
        _popup.Dragged -= _popupController.OnPopupDragged;
        _popup.ResizeStarted -= _popupController.OnPopupResizeStarted;
        _popup.Resized -= _popupController.OnPopupResizing;
        _popup.PositionPinned -= _popupController.SavePopupGeometry;
        _popupController.Dispose();
        RemoveCodexNotifyIcon();
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _menu.Dispose();
        _currentIcon?.Dispose();
    }
}
