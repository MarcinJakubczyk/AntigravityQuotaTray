using System.Drawing;
using System.Windows.Forms;
using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;
using AntigravityQuotaTray.UI;

namespace AntigravityQuotaTray.Tray;

public sealed class TrayManager : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly PopupWindow _popup;
    private readonly ToolStripMenuItem _refreshMenuItem;
    private readonly ToolStripMenuItem _toggleMenuItem;
    private readonly ToolStripMenuItem _autostartMenuItem;
    private readonly ToolStripMenuItem _openFolderMenuItem;
    private readonly ToolStripMenuItem _exitMenuItem;
    private readonly TrayPopupController _popupController;

    private Icon? _currentIcon;
    private bool _disposed;

    public event Action? RefreshRequested;
    public event Action? PopupOpening;
    public event Action<bool>? AutostartToggledFromMenu;
    public event Action? OpenDataFolderRequested;
    public event Action? ExitRequested;

    internal bool IsHoverWatchActive => _popupController.IsHoverWatchActive;

    public TrayManager(PopupWindow popup, AppSettings initialSettings)
        : this(popup, initialSettings, new TrayPopupCoordinator())
    {
    }

    internal TrayManager(PopupWindow popup, AppSettings initialSettings, TrayPopupCoordinator coordinator)
    {
        _popup = popup;

        _popupController = new TrayPopupController(popup, () => popup.IsPinned, popup.SetPinned,
            () => popup.IsSettingsOpen, coordinator, initialSettings.OpenOnHover);
        _popupController.PopupOpening += () => PopupOpening?.Invoke();
        _popup.PinChanged += _popupController.OnPinChanged;

        var menu = DarkMenuRenderer.CreateMenu();

        _refreshMenuItem = new ToolStripMenuItem();
        _refreshMenuItem.Click += (_, _) => RefreshRequested?.Invoke();

        _toggleMenuItem = new ToolStripMenuItem();
        _toggleMenuItem.Click += (_, _) => _popupController.ToggleFromClick();

        _autostartMenuItem = new ToolStripMenuItem
        {
            Checked = initialSettings.AutostartEnabled,
            CheckOnClick = true
        };
        _autostartMenuItem.Click += (_, _) => AutostartToggledFromMenu?.Invoke(_autostartMenuItem.Checked);

        _openFolderMenuItem = new ToolStripMenuItem();
        _openFolderMenuItem.Click += (_, _) => OpenDataFolderRequested?.Invoke();

        _exitMenuItem = new ToolStripMenuItem();
        _exitMenuItem.Click += (_, _) => ExitRequested?.Invoke();

        ApplyLanguage(initialSettings.Language);

        menu.Items.Add(_refreshMenuItem);
        menu.Items.Add(_toggleMenuItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_autostartMenuItem);
        menu.Items.Add(_openFolderMenuItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_exitMenuItem);

        _currentIcon = TrayIconRenderer.RenderGeminiIcon(null, initialSettings.TrayIconStyle);

        _notifyIcon = new NotifyIcon
        {
            Icon = _currentIcon,
            Text = TrayIconRenderer.BuildTooltipText(null, initialSettings.Language),
            ContextMenuStrip = menu,
            Visible = true
        };

        _notifyIcon.MouseMove += _popupController.OnMouseMove;
        _notifyIcon.MouseClick += _popupController.OnMouseClick;
    }

    public void UpdateDisplay(QuotaSnapshot? snapshot, AppSettings settings, ProviderAvailability providers)
    {
        _popupController.SetOpenOnHover(settings.OpenOnHover);
        var source = providers.GetTrayPreference(settings.PrimaryQuotaSource);
        _autostartMenuItem.Checked = settings.AutostartEnabled;
        ApplyLanguage(settings.Language);

        var newIcon = TrayIconRenderer.RenderIcon(snapshot, settings.TrayIconStyle, source);
        var oldIcon = _currentIcon;
        _currentIcon = newIcon;
        _notifyIcon.Icon = newIcon;
        _notifyIcon.Text = TrayIconRenderer.BuildTooltipText(snapshot, settings.Language, source);
        oldIcon?.Dispose();
    }

    private void ApplyLanguage(AppLanguage language)
    {
        var s = AppStrings.For(language);
        _refreshMenuItem.Text = s.MenuRefreshNow;
        _toggleMenuItem.Text = s.MenuToggleWindow;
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
        _popupController.Dispose();
        _notifyIcon.Visible = false;
        _notifyIcon.ContextMenuStrip?.Dispose();
        _notifyIcon.Dispose();
        _currentIcon?.Dispose();
    }
}
