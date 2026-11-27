using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;
using AntigravityQuotaTray.Tray;
using AntigravityQuotaTray.UI;

namespace AntigravityQuotaTray;

public partial class App : Application
{
    private const string MutexName = @"Local\AntigravityQuotaTray_SingleInstance";

    private Mutex? _singleInstanceMutex;
    private bool _ownsMutex;
    private AppLogger? _logger;
    private SettingsStore? _settingsStore;
    private HistoryStore? _historyStore;
    private ModelActivityTracker? _modelActivityTracker;
    private AutostartManager? _autostartManager;
    private AgyQuotaFetcher? _fetcher;
    private readonly CodexQuotaFetcher _codexFetcher = new();
    private ProviderAvailability _providers;
    private QuotaSnapshot? _latestAntigravity;
    private CodexQuotaResult? _latestCodex;
    private IReadOnlyList<ModelUsageEvent> _antigravityEvents = [];
    private bool _providerRefreshPending;
    private bool _manualRefreshPending;
    private bool _shuttingDown;
    private PopupWindow? _popup;
    private TrayManager? _trayManager;
    private SessionPopupWindow? _sessionPopup;
    private SessionTrayManager? _sessionTrayManager;
    private SessionMonitorService? _sessionMonitor;
    private LiveHudStateController? _hudController;
    private LiveHudToastWindow? _hudWindow;
    private DispatcherTimer? _hudTimer;
    private DispatcherTimer? _pollTimer;

    internal static readonly TimeSpan AutoRefreshCooldown = TimeSpan.FromSeconds(90);

    private AppSettings _settings = new();
    private bool _isFetching;
    private DateTimeOffset _lastRefreshUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastPruneUtc = DateTimeOffset.MinValue;

    protected override void OnStartup(StartupEventArgs e)
    {
        _logger = new AppLogger();
        RegisterGlobalExceptionHandlers();
        _logger.Info($"Starting AntigravityQuotaTray (exe: {Environment.ProcessPath ?? "unknown"})");

        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(initiallyOwned: true, MutexName, out var createdNew);
        _ownsMutex = createdNew;
        if (!createdNew)
        {
            _logger.Info("Another instance is already running (tray icon active). Exiting secondary instance.");
            Shutdown();
            return;
        }

        try
        {
            _settingsStore = new SettingsStore();
            _historyStore = new HistoryStore();
            _modelActivityTracker = new ModelActivityTracker(logger: _logger);
            _autostartManager = new AutostartManager();
            _fetcher = new AgyQuotaFetcher(logger: _logger);

            _settings = _settingsStore.Load();
            if (!System.IO.File.Exists(_settingsStore.FilePath))
            {
                _settingsStore.Save(_settings);
            }

            _logger.Info($"Settings loaded: poll={_settings.PollIntervalMinutes}m, style={_settings.TrayIconStyle}, hover={_settings.OpenOnHover}, autostart={_settings.AutostartEnabled}, range={_settings.ChartRangeHours}h, lang={_settings.Language}");

            try
            {
                _autostartManager.SetEnabled(_settings.AutostartEnabled);
            }
            catch (Exception ex)
            {
                _logger.Warn("Failed to update Windows autostart registry entry.", ex);
            }

            _historyStore.PruneOlderThan(TimeSpan.FromDays(30));
            _lastPruneUtc = DateTimeOffset.UtcNow;

            _popup = new PopupWindow(_settings);
            var popupCoordinator = new TrayPopupCoordinator();
            _trayManager = new TrayManager(_popup, _settings, popupCoordinator);
            _sessionPopup = new SessionPopupWindow(_settings.Language);
            _sessionTrayManager = new SessionTrayManager(_sessionPopup, _settings, popupCoordinator);
            _sessionMonitor = new SessionMonitorService(history: _historyStore, logger: _logger);
            _hudController = new LiveHudStateController();
            _hudController.UpdateSettings(_settings.EnableLiveHudNotifications, _settings.ShowCacheTtlHudCountdown, _settings.Language);
            _hudWindow = new LiveHudToastWindow();
            _hudTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _hudTimer.Tick += (_, _) => OnHudTimerTick();

            WireEvents();

            _providers = DetectProviders();
            UpdateDisplay();

            _pollTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMinutes(Math.Max(1, _settings.PollIntervalMinutes))
            };
            _pollTimer.Tick += async (_, _) => await RefreshQuotaAsync();
            _pollTimer.Start();

            _logger.Info($"Startup complete. Tray icon initialized. Triggering initial quota fetch.");
            _ = RefreshQuotaAsync();
            _ = StartSessionMonitorAsync(_sessionMonitor);
        }
        catch (Exception ex)
        {
            _logger.Error("Fatal error during application startup.", ex);
            Shutdown(1);
        }
    }

    private void RegisterGlobalExceptionHandlers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            _logger?.Error("Unhandled WPF Dispatcher exception.", args.Exception);
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            var ex = args.ExceptionObject as Exception;
            _logger?.Error($"Unhandled AppDomain exception (IsTerminating={args.IsTerminating}).", ex);
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            _logger?.Error("Unobserved Task exception.", args.Exception);
            args.SetObserved();
        };
    }

    private void WireEvents()
    {
        if (_popup is null || _trayManager is null || _sessionTrayManager is null || _sessionMonitor is null)
        {
            return;
        }

        _popup.RefreshRequested += async () => await RefreshQuotaAsync(manual: true);
        _popup.SettingsChanged += OnSettingsChanged;
        _popup.OpenDataFolderRequested += OpenDataFolder;
        _popup.ExitRequested += ShutdownApp;

        _trayManager.RefreshRequested += async () => await RefreshQuotaAsync(manual: true);
        _trayManager.PopupOpening += OnPopupOpening;
        _trayManager.AutostartToggledFromMenu += OnAutostartToggledFromMenu;
        _trayManager.OpenDataFolderRequested += OpenDataFolder;
        _trayManager.ExitRequested += ShutdownApp;

        _sessionTrayManager.RefreshRequested += async () => await RefreshSessionsAsync();
        _sessionTrayManager.OpenLimitsRequested += _trayManager.ShowPopupFromClick;
        _sessionTrayManager.HideIconRequested += () =>
        {
            _settings.ShowSessionMonitorIcon = false;
            OnSettingsChanged(_settings);
        };
        _sessionTrayManager.ExitRequested += ShutdownApp;
        _sessionMonitor.SnapshotChanged += OnSessionSnapshotChanged;
        if (_sessionPopup is not null)
        {
            _sessionPopup.IsVisibleChanged += OnSessionPopupVisibilityChanged;
        }

        if (_hudWindow is not null)
        {
            _hudWindow.NotificationClicked += OnHudNotificationClicked;
            _hudWindow.DismissedByUser += OnHudDismissedByUser;
        }
    }

    private async Task StartSessionMonitorAsync(SessionMonitorService monitor)
    {
        try
        {
            await Task.Run(monitor.Start);
        }
        catch (Exception exception) when (!_shuttingDown || exception is not ObjectDisposedException)
        {
            _logger?.Warn("Unable to start session monitoring.", exception);
        }
        catch (ObjectDisposedException)
        {
            // Shutdown completed before the background startup ran.
        }
    }

    private async Task RefreshSessionsAsync()
    {
        if (_sessionMonitor is not { } monitor)
        {
            return;
        }

        try
        {
            var snapshot = await Task.Run(monitor.Refresh);
            ApplySessionSnapshot(snapshot);
        }
        catch (Exception exception) when (!_shuttingDown || exception is not ObjectDisposedException)
        {
            _logger?.Warn("Unable to refresh session telemetry.", exception);
        }
        catch (ObjectDisposedException)
        {
            // Shutdown completed before the background refresh ran.
        }
    }

    private void OnSessionSnapshotChanged(object? sender, SessionMonitorSnapshot snapshot)
    {
        _ = Dispatcher.InvokeAsync(() => ApplySessionSnapshot(snapshot), DispatcherPriority.Background);
    }

    private void ApplySessionSnapshot(SessionMonitorSnapshot snapshot)
    {
        if (!_shuttingDown)
        {
            _sessionTrayManager?.UpdateSnapshot(snapshot);
            if (_hudController is not null)
            {
                _hudController.UpdateSnapshot(snapshot, _providers);
                SyncHudWindow();
            }
        }
    }

    private void OnSessionPopupVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_sessionPopup is { IsVisible: true } && _hudController is not null && _hudController.NotifySessionPopupOpened())
        {
            SyncHudWindow();
        }
    }

    private void OnHudNotificationClicked(AiProvider provider, string sessionId)
    {
        _hudController?.DismissByClick();
        SyncHudWindow();
        _sessionTrayManager?.ShowPopupForSession(provider, sessionId);
    }

    private void OnHudDismissedByUser()
    {
        _hudController?.DismissByUser();
        SyncHudWindow();
    }

    private void OnHudTimerTick()
    {
        if (_shuttingDown || _hudController is null)
        {
            _hudTimer?.Stop();
            return;
        }

        if (_hudController.Tick(DateTimeOffset.UtcNow))
        {
            SyncHudWindow();
        }
    }

    private void SyncHudWindow()
    {
        if (_shuttingDown || _hudWindow is null || _hudController is null)
        {
            return;
        }

        if (_sessionPopup is { IsVisible: true })
        {
            _hudTimer?.Stop();
            _hudWindow.HideAnimated();
            return;
        }

        var active = _hudController.ActiveNotification;
        if (active is null)
        {
            _hudTimer?.Stop();
            _hudWindow.HideAnimated();
            return;
        }

        _hudWindow.ShowNotification(active, _popup, _sessionPopup);
        if (active.IsCacheCountdown && active.CacheTtl is { TotalSeconds: > 0 })
        {
            _hudTimer?.Start();
        }
        else
        {
            _hudTimer?.Stop();
        }
    }

    internal static bool ShouldAutoRefreshOnPopupOpen(bool isFetching, DateTimeOffset lastRefreshUtc, DateTimeOffset nowUtc) =>
        !isFetching && (nowUtc - lastRefreshUtc) >= AutoRefreshCooldown;

    private void OnPopupOpening()
    {
        if (ShouldAutoRefreshOnPopupOpen(_isFetching, _lastRefreshUtc, DateTimeOffset.UtcNow))
        {
            _ = RefreshQuotaAsync();
        }
    }

    private ProviderAvailability DetectProviders() => new(
        IsProviderActive(_settings.AntigravityProviderMode, AgyQuotaFetcher.IsInstalled),
        IsProviderActive(_settings.CodexProviderMode, () => _codexFetcher.IsInstalled));

    internal static bool IsProviderActive(ProviderDetectionMode mode, Func<bool> detect) =>
        mode == ProviderDetectionMode.Enabled || (mode == ProviderDetectionMode.AutoDetect && detect());

    internal static bool ShouldPollAntigravity(
        bool active, bool manual, bool pauseWhenIdeClosed, Func<bool> isIdeRunning) =>
        active && (manual || !pauseWhenIdeClosed || isIdeRunning());

    private async Task RefreshQuotaAsync(bool manual = false)
    {
        if (_shuttingDown || _fetcher is null || _historyStore is null || _popup is null)
        {
            return;
        }

        if (_isFetching)
        {
            _manualRefreshPending |= manual;
            return;
        }

        _isFetching = true;
        _lastRefreshUtc = DateTimeOffset.UtcNow;
        try
        {
            var providers = DetectProviders();
            _providers = providers;
            var pollAntigravity = ShouldPollAntigravity(
                providers.Antigravity, manual, _settings.PausePollingWhenIdeClosed, AgyQuotaFetcher.IsIdeRunning);
            _popup.SetLoading(pollAntigravity || providers.Codex);
            var language = _settings.Language;
            var antigravityTask = pollAntigravity ? _fetcher.FetchAsync(language) : null;
            var modelTask = providers.Antigravity && _modelActivityTracker is { } tracker
                ? Task.Run(() => tracker.LoadEvents(TimeSpan.FromDays(7)))
                : Task.FromResult<IReadOnlyList<ModelUsageEvent>>([]);
            var codexTask = providers.Codex ? Task.Run(ReadCodex) : Task.FromResult<CodexQuotaResult?>(null);
            await Task.WhenAll((Task?)antigravityTask ?? Task.CompletedTask, modelTask, codexTask);

            if (_shuttingDown)
            {
                return;
            }

            var antigravity = antigravityTask is null ? null : await antigravityTask;
            _antigravityEvents = await modelTask;
            QuotaSnapshot? freshAntigravity = null;
            if (antigravity is not null)
            {
                if (string.IsNullOrWhiteSpace(antigravity.ErrorMessage))
                {
                    freshAntigravity = _latestAntigravity = antigravity;
                }
                else
                {
                    _logger?.Warn($"Antigravity quota refresh failed: {antigravity.ErrorMessage}");
                    _latestAntigravity = _latestAntigravity is { } previous
                        ? previous with { ErrorMessage = antigravity.ErrorMessage }
                        : antigravity;
                }
            }

            var codex = await codexTask;
            var freshCodex = codex?.Quota != _latestCodex?.Quota ? codex?.Quota : null;
            if (codex is not null)
            {
                _latestCodex = codex;
            }

            var pollWindow = TimeSpan.FromMinutes(Math.Max(2, _settings.PollIntervalMinutes + 1));
            if (freshAntigravity is not null && _providers.Antigravity)
            {
                _historyStore.Append(freshAntigravity,
                    SummarizeModels(_antigravityEvents, freshAntigravity.TimestampUtc, pollWindow));
            }

            if (freshCodex is not null && _providers.Codex && freshCodex.TimestampUtc >= DateTimeOffset.UtcNow.AddDays(-30))
            {
                var timestamp = freshCodex.TimestampUtc;
                _historyStore.Append(CombineSnapshots(null, freshCodex, timestamp),
                    codexActiveModelsSummary: SummarizeModels(codex!.ModelEvents, timestamp, pollWindow));
            }

            if ((DateTimeOffset.UtcNow - _lastPruneUtc).TotalHours >= 24)
            {
                _historyStore.PruneOlderThan(TimeSpan.FromDays(30));
                _lastPruneUtc = DateTimeOffset.UtcNow;
            }

            UpdateDisplay();
        }
        catch (Exception ex)
        {
            _logger?.Error("Unexpected error during quota refresh.", ex);
        }
        finally
        {
            _isFetching = false;
            _popup.SetLoading(false);
            if (_pollTimer is { IsEnabled: true })
            {
                _pollTimer.Stop();
                _pollTimer.Start();
            }

            if (_manualRefreshPending || _providerRefreshPending)
            {
                var manualPending = _manualRefreshPending;
                _manualRefreshPending = _providerRefreshPending = false;
                _ = RefreshQuotaAsync(manualPending);
            }
        }
    }

    private CodexQuotaResult? ReadCodex()
    {
        try
        {
            return _codexFetcher.Read();
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            _logger?.Warn("Failed to read Codex session files.", ex);
            return null;
        }
    }

    private static string? SummarizeModels(
        IReadOnlyList<ModelUsageEvent> events, DateTimeOffset timestamp, TimeSpan window) =>
        ModelActivityTracker.FormatCompactSummary(
            ModelActivityTracker.SummarizeWindow(events, timestamp - window, timestamp));

    private static QuotaSnapshot CombineSnapshots(
        QuotaSnapshot? antigravity, CodexQuotaReading? codex, DateTimeOffset timestamp) =>
        (antigravity ?? new QuotaSnapshot(timestamp, null, null, null, null, null, null, null)) with
        {
            TimestampUtc = timestamp,
            Codex5h = codex?.FiveHour,
            CodexWeekly = codex?.Weekly
        };

    private void UpdateDisplay()
    {
        var antigravity = _providers.Antigravity ? _latestAntigravity : null;
        var codex = _providers.Codex ? _latestCodex : null;
        var timestamp = antigravity?.TimestampUtc ?? DateTimeOffset.MinValue;
        if (codex?.Quota is { } quota && quota.TimestampUtc > timestamp)
        {
            timestamp = quota.TimestampUtc;
        }

        var snapshot = timestamp == DateTimeOffset.MinValue ? null : CombineSnapshots(antigravity, codex?.Quota, timestamp);
        var history = _historyStore?.LoadRange(TimeSpan.FromDays(7)) ?? [];
        _popup?.UpdateView(snapshot, history, _settings, _antigravityEvents, codex?.ModelEvents, _providers);
        _trayManager?.UpdateDisplay(snapshot, _settings, _providers);
        _sessionTrayManager?.UpdateProviders(_providers);
        if (_hudController is not null && _hudController.UpdateProviders(_providers))
        {
            SyncHudWindow();
        }
    }

    private void OnSettingsChanged(AppSettings updated)
    {
        _settings = updated;
        _settingsStore?.Save(updated);
        _sessionTrayManager?.ApplySettings(updated);
        if (_hudController is not null &&
            _hudController.UpdateSettings(updated.EnableLiveHudNotifications, updated.ShowCacheTtlHudCountdown, updated.Language))
        {
            SyncHudWindow();
        }

        try
        {
            _autostartManager?.SetEnabled(updated.AutostartEnabled);
        }
        catch (Exception ex)
        {
            _logger?.Warn("Failed to update Windows autostart registry entry.", ex);
        }

        if (_pollTimer is not null)
        {
            var targetInterval = TimeSpan.FromMinutes(Math.Max(1, updated.PollIntervalMinutes));
            if (_pollTimer.Interval != targetInterval)
            {
                _pollTimer.Interval = targetInterval;
            }
        }

        var providers = DetectProviders();
        var changed = _providers != providers;
        _providers = providers;
        UpdateDisplay();
        if (changed)
        {
            if (_isFetching)
            {
                _providerRefreshPending = true;
            }
            else
            {
                _ = RefreshQuotaAsync();
            }
        }
    }

    private void OnAutostartToggledFromMenu(bool enabled)
    {
        _settings.AutostartEnabled = enabled;
        OnSettingsChanged(_settings);
    }

    private void OpenDataFolder()
    {
        if (_settingsStore is null)
        {
            return;
        }

        System.IO.Directory.CreateDirectory(_settingsStore.DirectoryPath);
        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = $"\"{_settingsStore.DirectoryPath}\"",
            UseShellExecute = true
        });
    }

    private void ShutdownApp()
    {
        _shuttingDown = true;
        _logger?.Info("Shutdown requested by user.");
        _pollTimer?.Stop();
        _hudTimer?.Stop();
        DisposeTrayAndSessionMonitor();
        _hudWindow?.CloseForShutdown();
        _sessionPopup?.CloseForShutdown();
        _popup?.Close();
        Shutdown();
    }

    private void DisposeTrayAndSessionMonitor()
    {
        _trayManager?.Dispose();
        _sessionTrayManager?.Dispose();
        if (_sessionMonitor is { } monitor)
        {
            monitor.SnapshotChanged -= OnSessionSnapshotChanged;
            monitor.Dispose();
            _sessionMonitor = null;
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _shuttingDown = true;
        _logger?.Info($"Application exiting (code={e.ApplicationExitCode}, ownsMutex={_ownsMutex}).");
        _pollTimer?.Stop();
        DisposeTrayAndSessionMonitor();
        if (_ownsMutex)
        {
            try
            {
                _singleInstanceMutex?.ReleaseMutex();
            }
            catch (Exception ex)
            {
                _logger?.Warn("Failed to release single-instance mutex.", ex);
            }
        }

        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
