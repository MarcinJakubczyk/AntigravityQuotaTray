using System.Drawing;
using System.Windows.Forms;
using System.Windows.Threading;
using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;
using AntigravityQuotaTray.UI;

namespace AntigravityQuotaTray.Tray;

internal sealed class SessionTrayManager : IDisposable
{
    internal static readonly TimeSpan FrameInterval = TimeSpan.FromMilliseconds(120);

    private readonly SessionPopupWindow _popup;
    private readonly TrayPopupController _popupController;
    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _refreshItem = new();
    private readonly ToolStripMenuItem _toggleItem = new();
    private readonly ToolStripMenuItem _limitsItem = new();
    private readonly ToolStripMenuItem _hideItem = new();
    private readonly ToolStripMenuItem _exitItem = new();
    private readonly DispatcherTimer _animationTimer;
    private readonly DispatcherTimer _popupClock;
    private AppSettings _settings;
    private SessionMonitorSnapshot? _snapshot;
    private ConversationSession? _session;
    private ForegroundChat? _foregroundChat;
    private int _activeCount;
    private Color? _backgroundActivityColor;
    private ProviderAvailability? _providers;
    private SessionIconKey? _iconKey;
    private Icon[] _frames = [];
    private double _phase;
    private double _frameStep;
    private bool _disposed;

    public event Action? RefreshRequested;
    public event Action? OpenLimitsRequested;
    public event Action? HideIconRequested;
    public event Action? ExitRequested;
    internal event Action<PopupGeometry>? PopupGeometryChanged;

    internal bool IsVisible => _notifyIcon.Visible;
    internal TrayPopupController PopupController => _popupController;
    internal bool IsAnimationActive => _animationTimer.IsEnabled;
    internal int BufferedFrameCount => _iconKey is { ShouldAnimate: true } ? _frames.Length : 0;

    public SessionTrayManager(SessionPopupWindow popup, AppSettings settings, TrayPopupCoordinator coordinator)
    {
        _popup = popup;
        _settings = settings;
        _popupController = new TrayPopupController(popup, () => popup.IsPinned, popup.SetPinned,
            () => popup.IsSettingsOpen, coordinator, settings.OpenOnHover, settings.SessionPopupGeometry,
            rememberSize: true, savedWidth: () => popup.CompactWidth, setSavedWidth: popup.SetCompactWidth,
            zoomSettings: settings.SessionPopupZoom);
        _popupController.PopupOpening += UpdatePopup;
        _popupController.GeometryChanged += geometry => PopupGeometryChanged?.Invoke(geometry);
        _popup.Dragged += _popupController.OnPopupDragged;
        _popup.ResizeStarted += _popupController.OnPopupResizeStarted;
        _popup.Resized += _popupController.OnPopupResizing;
        _popup.PositionPinned += _popupController.SavePopupGeometry;
        _popup.PinChanged += _popupController.OnPinChanged;
        _popup.RefreshRequested += RequestRefresh;

        _refreshItem.Click += (_, _) => RequestRefresh();
        _toggleItem.Click += (_, _) => _popupController.ToggleVisibility();
        _limitsItem.Click += (_, _) => OpenLimitsRequested?.Invoke();
        _hideItem.Click += (_, _) => HideIconRequested?.Invoke();
        _exitItem.Click += (_, _) => ExitRequested?.Invoke();
        _menu = DarkMenuRenderer.CreateMenu();
        _menu.Items.AddRange([_refreshItem, _toggleItem, _limitsItem, _hideItem, new ToolStripSeparator(), _exitItem]);

        _notifyIcon = new NotifyIcon { ContextMenuStrip = _menu };
        _notifyIcon.MouseMove += _popupController.OnMouseMove;
        _notifyIcon.MouseClick += _popupController.OnMouseClick;
        _animationTimer = new DispatcherTimer(DispatcherPriority.Background, popup.Dispatcher) { Interval = FrameInterval };
        _animationTimer.Tick += OnAnimationTick;
        _popupClock = new DispatcherTimer(DispatcherPriority.Background, popup.Dispatcher) { Interval = TimeSpan.FromSeconds(15) };
        _popupClock.Tick += OnPopupClock;
        _popup.IsVisibleChanged += OnPopupVisibilityChanged;

        ApplySettings(settings);
    }

    public void ApplySettings(AppSettings settings)
    {
        _settings = settings;
        _popup.ApplySettings(settings);
        var strings = AppStrings.For(settings.Language);
        _refreshItem.Text = strings.SessionRefresh;
        _toggleItem.Text = strings.SessionToggle;
        _limitsItem.Text = strings.SessionOpenLimits;
        _hideItem.Text = strings.SessionHideIcon;
        _exitItem.Text = strings.ExitAppBtn;
        _popupController.SetOpenOnHover(settings.ShowSessionMonitorIcon && settings.OpenOnHover);
        UpdateDisplay();
    }

    internal void ShowSettings()
    {
        _popupController.ShowFromClick();
        _popup.SetSettingsVisible(true);
    }

    public void UpdateSnapshot(SessionMonitorSnapshot snapshot)
    {
        if (_disposed || (_snapshot is not null && snapshot.TimestampUtc < _snapshot.TimestampUtc))
        {
            return;
        }

        _snapshot = snapshot;
        UpdateDisplay();
    }

    private QuotaSnapshot? _quota;

    public void UpdateForegroundChat(ForegroundChat? chat)
    {
        if (_disposed || _foregroundChat == chat)
        {
            return;
        }

        _foregroundChat = chat;
        UpdateDisplay();
    }

    public void UpdateProviders(ProviderAvailability providers, QuotaSnapshot? quota = null)
    {
        if (_providers != providers || _quota != quota)
        {
            _providers = providers;
            _quota = quota;
            UpdateDisplay();
        }
    }

    public void ShowPopupForSession(AiProvider provider, string sessionId)
    {
        if (_disposed)
        {
            return;
        }

        UpdatePopup();
        _popup.FocusSession(provider, sessionId);
        if (!_popup.IsVisible)
        {
            _popupController.ToggleVisibility();
        }
        else
        {
            _popup.SetPinned(true);
            _popup.Activate();
        }
    }

    private void SelectSession()
    {
        if (_snapshot is not { } snapshot)
        {
            _session = null;
            _activeCount = 0;
            _backgroundActivityColor = null;
            return;
        }

        var filtered = SessionTrayState.FilterTraySessions(snapshot, ActiveProviders);
        (_session, _activeCount) = SessionTrayState.SelectIconSession(
            filtered,
            _settings.SessionIconStyle,
            SessionTrayState.ResolveForegroundSession(snapshot, ActiveProviders, _foregroundChat));
        _backgroundActivityColor = SessionTrayState.GetBackgroundActivityColor(filtered);
    }

    private ProviderAvailability ActiveProviders => _providers ?? new(
        _snapshot?.Sessions.Any(session => session.Provider == AiProvider.Antigravity) == true,
        _snapshot?.Sessions.Any(session => session.Provider == AiProvider.Codex) == true);

    private void RequestRefresh() => RefreshRequested?.Invoke();

    private void UpdateDisplay()
    {
        if (_popup.IsVisible || _popup.StatisticsOpen)
        {
            UpdatePopup();
        }

        if (!_settings.ShowSessionMonitorIcon)
        {
            _animationTimer.Stop();
            _notifyIcon.Visible = false;
            _notifyIcon.Icon = null;
            ReplaceFrames([]);
            _iconKey = null;
            return;
        }

        SelectSession();
        var key = SessionTrayState.GetIconKey(_settings.SessionIconStyle, _session, _activeCount, _backgroundActivityColor);
        if (!key.ShouldAnimate)
        {
            _animationTimer.Stop();
        }

        if (_iconKey != key)
        {
            var frames = RenderFrames(key);
            if (_iconKey is not { ShouldAnimate: true } || !key.ShouldAnimate)
            {
                _phase = 0;
            }

            _notifyIcon.Icon = frames[(int)_phase];
            ReplaceFrames(frames);
            _iconKey = key;
        }

        _notifyIcon.Visible = true;
        if (key.ShouldAnimate)
        {
            _frameStep = key.IsRunning
                ? SessionTrayState.GetFrameStep(_session, _snapshot!.TimestampUtc)
                : SessionTrayState.BackgroundRadarFrameStep;
            _animationTimer.Start();
        }
    }

    private void UpdatePopup()
    {
        var snapshot = _snapshot;
        var now = DateTimeOffset.UtcNow;
        if (snapshot is not null && now - snapshot.TimestampUtc >= _popupClock.Interval)
        {
            snapshot = snapshot with
            {
                TimestampUtc = now,
                Sessions = snapshot.Sessions.Select(session => SessionAnalysisRules.AtTime(session, now)).ToArray()
            };
        }

        _popup.UpdateView(snapshot, ActiveProviders, AppStrings.For(_settings.Language), _quota);
    }

    private void OnPopupVisibilityChanged(object sender, System.Windows.DependencyPropertyChangedEventArgs e)
    {
        _popupClock.IsEnabled = _popup.IsVisible || _popup.StatisticsOpen;
    }

    private void OnPopupClock(object? sender, EventArgs e)
    {
        // The monitor stops ticking when all sessions are idle and their caches have expired.
        if (_snapshot is { } snapshot && DateTimeOffset.UtcNow - snapshot.TimestampUtc >= _popupClock.Interval)
        {
            UpdatePopup();
        }
    }

    private static Icon[] RenderFrames(SessionIconKey key)
    {
        var frames = new Icon[key.ShouldAnimate ? SessionTrayIconRenderer.FrameCount : 1];
        try
        {
            for (var i = 0; i < frames.Length; i++)
            {
                frames[i] = SessionTrayIconRenderer.Render(key, i);
            }

            return frames;
        }
        catch
        {
            foreach (var frame in frames)
            {
                frame?.Dispose();
            }

            throw;
        }
    }

    private void ReplaceFrames(Icon[] frames)
    {
        foreach (var icon in _frames)
        {
            icon.Dispose();
        }

        _frames = frames;
    }

    private void OnAnimationTick(object? sender, EventArgs e)
    {
        _phase = (_phase + _frameStep) % _frames.Length;
        _notifyIcon.Icon = _frames[(int)_phase];
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _popupClock.Stop();
        _popup.IsVisibleChanged -= OnPopupVisibilityChanged;
        _animationTimer.Stop();
        _popup.PinChanged -= _popupController.OnPinChanged;
        _popup.Dragged -= _popupController.OnPopupDragged;
        _popup.ResizeStarted -= _popupController.OnPopupResizeStarted;
        _popup.Resized -= _popupController.OnPopupResizing;
        _popup.PositionPinned -= _popupController.SavePopupGeometry;
        _popup.RefreshRequested -= RequestRefresh;
        _popupController.Dispose();
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        ReplaceFrames([]);
        _menu.Dispose();
    }
}
