using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;
using AntigravityQuotaTray.Tray;
using AntigravityQuotaTray.UI;

namespace AntigravityQuotaTray;

public partial class App : Application
{
    public static string VersionLabel { get; } = $"v{typeof(App).Assembly.GetName().Version?.ToString(3)}";

    private const string MutexName = @"Local\AntigravityQuotaTray_SingleInstance";

    private Mutex? _singleInstanceMutex;
    private bool _ownsMutex;
    private AppLogger? _logger;
    private SettingsStore? _settingsStore;
    private HistoryStore? _historyStore;
    private ModelActivityTracker? _modelActivityTracker;
    private AutostartManager? _autostartManager;
    private AgyQuotaFetcher? _fetcher;
    private NanoBananaCooldownScanner? _imageCooldownScanner;
    private readonly CodexQuotaFetcher _codexFetcher = new();
    private ProviderAvailability _providers;
    private QuotaSnapshot? _latestAntigravity;
    private ImageQuotaCooldown? _latestImageCooldown;
    private CodexQuotaResult? _latestCodex;
    private IReadOnlyList<ModelUsageEvent> _antigravityEvents = [];
    private readonly Stopwatch _pollClock = Stopwatch.StartNew();
    private readonly QuotaPollSchedule _antigravityPoll = new();
    private readonly QuotaPollSchedule _imageCooldownPoll = new();
    private readonly QuotaPollSchedule _codexPoll = new();
    private Task<IReadOnlyList<ModelUsageEvent>>? _modelReadTask;
    private CodexQuotaReading? _displayedCodex;
    private DateTimeOffset _lastTickUtc;
    private bool _powerEventsSubscribed;
    private bool _shuttingDown;
    private readonly TrayPopupCoordinator _popupCoordinator = new();
    private PopupWindow? _popup;
    private TrayManager? _trayManager;
    private SessionPopupWindow? _sessionPopup;
    private SessionTrayManager? _sessionTrayManager;
    private SessionMonitorService? _sessionMonitor;
    private LiveHudStateController? _hudController;
    private LiveHudToastWindow? _hudWindow;
    private DispatcherTimer? _hudTimer;
    private DispatcherOperation? _hudPlacementUpdate;
    private string? _presentationHudEventKey;
    private DispatcherOperation? _popupSettingsUpdate;
    private bool _popupSettingsSaveFailed;
    private DispatcherTimer? _pollTimer;

    private static readonly TimeSpan CodexPollInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ImageCooldownPollInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan AntigravityRetryInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PopupRefreshCooldown = TimeSpan.FromSeconds(15);

    private AppSettings _settings = new();
    private IReadOnlyList<HistoryPoint> _history = [];
    private bool _historyLoading;
    private bool _historyDirty;
    private TimeSpan _configuredPollInterval;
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
            _imageCooldownScanner = new NanoBananaCooldownScanner(logger: _logger);

            _settings = _settingsStore.Load();
            _configuredPollInterval = AntigravityPollInterval;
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
            _trayManager = new TrayManager(_popup, _settings, _popupCoordinator);
            _sessionPopup = new SessionPopupWindow(_settings.Language);
            _sessionTrayManager = new SessionTrayManager(_sessionPopup, _settings, _popupCoordinator);
            var foregroundChat = new ForegroundChatTracker(chat =>
            {
                _sessionPopup.UpdateForegroundChat(chat);
                _sessionTrayManager.UpdateForegroundChat(chat);
            });
            _sessionPopup.Closed += (_, _) => foregroundChat.Dispose();
            _sessionMonitor = new SessionMonitorService(history: _historyStore, logger: _logger);
            _hudController = new LiveHudStateController();
            _hudController.UpdateSettings(_settings);
            _hudWindow = new LiveHudToastWindow();
            _hudTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _hudTimer.Tick += (_, _) => OnHudTimerTick();

            WireEvents();

            _providers = DetectProviders();
            UpdateDisplay();

            _pollTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            _pollTimer.Tick += (_, _) => PollQuotas();
            try
            {
                SystemEvents.PowerModeChanged += OnPowerModeChanged;
                _powerEventsSubscribed = true;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                _logger.Warn("Could not subscribe to power events. Quota polling will check for elapsed time.", ex);
            }

            _pollTimer.Start();

            _logger.Info($"Startup complete. Tray icon initialized. Triggering initial quota fetch.");
            RequestQuotaRefresh();
            RestorePinnedPopups();
            _ = ReloadHistoryAsync();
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

        _popup.RefreshRequested += RequestQuotaRefresh;
        _popup.SettingsChanged += OnSettingsChanged;
        _popup.PinChanged += _ => QueuePopupSettingsSave();
        _popup.OpenDataFolderRequested += OpenDataFolder;
        _popup.ExitRequested += ShutdownApp;

        _trayManager.RefreshRequested += RequestQuotaRefresh;
        _trayManager.PopupOpening += OnPopupOpening;
        _trayManager.SessionSettingsRequested += _sessionTrayManager.ShowSettings;
        _trayManager.AutostartToggledFromMenu += OnAutostartToggledFromMenu;
        _trayManager.CodexTrayIconToggledFromMenu += enabled =>
        {
            _settings.ShowCodexTrayIcon = enabled;
            OnSettingsChanged(_settings);
        };
        _trayManager.OpenDataFolderRequested += OpenDataFolder;
        _trayManager.ExitRequested += ShutdownApp;
        _trayManager.PopupGeometryChanged += _ => QueuePopupSettingsSave();
        _trayManager.PopupController.ZoomChanged += QueuePopupSettingsSave;

        _sessionTrayManager.RefreshRequested += async () => await RefreshSessionsAsync();
        _sessionTrayManager.OpenLimitsRequested += _trayManager.ShowPopupFromClick;
        _sessionTrayManager.HideIconRequested += () =>
        {
            _settings.ShowSessionMonitorIcon = false;
            OnSettingsChanged(_settings);
        };
        _sessionTrayManager.ExitRequested += ShutdownApp;
        _sessionTrayManager.PopupGeometryChanged += _ => QueuePopupSettingsSave();
        _sessionTrayManager.PopupController.ZoomChanged += QueuePopupSettingsSave;
        _sessionMonitor.SnapshotChanged += OnSessionSnapshotChanged;
        TrackPopup(_popup);
        if (_sessionPopup is not null)
        {
            TrackPopup(_sessionPopup);
            _sessionPopup.PinChanged += _ => QueuePopupSettingsSave();
            _sessionPopup.SettingsChanged += OnSettingsChanged;
        }

        if (_hudWindow is not null)
        {
            _hudWindow.NotificationClicked += OnHudNotificationClicked;
            _hudWindow.DismissedByUser += OnHudDismissedByUser;
            _hudWindow.KindDisabledByUser += OnHudKindDisabledByUser;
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

    private void TrackPopup(Window popup)
    {
        popup.IsVisibleChanged += (_, _) =>
        {
            QueuePopupSettingsSave();
            QueueHudPlacementUpdate();
        };
        popup.LocationChanged += (_, _) => QueueHudPlacementUpdate();
        popup.SizeChanged += (_, _) => QueueHudPlacementUpdate();
    }

    private void QueueHudPlacementUpdate()
    {
        if (_shuttingDown || _hudPlacementUpdate is not null || _hudController?.ActiveNotification is null)
        {
            return;
        }

        _hudPlacementUpdate = Dispatcher.InvokeAsync(() =>
        {
            _hudPlacementUpdate = null;
            SyncHudWindow();
        }, DispatcherPriority.Background);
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

    private void OnHudKindDisabledByUser(LiveHudKind kind)
    {
        switch (kind)
        {
            case LiveHudKind.CacheHot: _settings.ShowWarmCacheHud = false; break;
            case LiveHudKind.CacheCooling: _settings.ShowExpiringCacheHud = false; break;
            case LiveHudKind.CacheCold: _settings.ShowExpiredCacheHud = false; break;
            case LiveHudKind.HeavyQueryReceipt: _settings.ShowHeavyPromptHud = false; break;
            case LiveHudKind.ToolLoop: _settings.ShowToolLoopHudNotifications = false; break;
            case LiveHudKind.CacheBust: _settings.ShowCacheBustHud = false; break;
            case LiveHudKind.BackgroundCostReceipt: _settings.ShowBackgroundCostHud = false; break;
            case LiveHudKind.PromptCompleted: _settings.ShowPromptCompletedHud = false; break;
            default: return;
        }

        _hudController?.DismissByUser();
        OnSettingsChanged(_settings);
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

        var active = _hudController.ActiveNotification;
        if (active is null)
        {
            _hudTimer?.Stop();
            _presentationHudEventKey = null;
            _hudWindow.HideAnimated();
            return;
        }

        if (active.EventKey != _presentationHudEventKey)
        {
            _presentationHudEventKey = active.EventKey;
            _popupCoordinator.NotePresentationActivity();
        }
        _hudWindow.ApplyLanguage(AppStrings.For(_settings.Language));
        _hudWindow.ShowNotification(active, _sessionPopup, _popup);
        if (active.IsCacheCountdown && active.CacheTtl is { TotalSeconds: > 0 })
        {
            _hudTimer?.Start();
        }
        else
        {
            _hudTimer?.Stop();
        }
    }

    private void OnPopupOpening()
    {
        var now = _pollClock.Elapsed;
        _codexPoll.RequestOnOpen(now, TimeSpan.FromSeconds(3));
        _imageCooldownPoll.RequestOnOpen(now, TimeSpan.FromSeconds(5));
        _antigravityPoll.RequestOnOpen(now, PopupRefreshCooldown);
        PollQuotas();
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
        {
            _ = Dispatcher.InvokeAsync(() => RequestQuotaRefresh());
        }
    }

    private ProviderAvailability DetectProviders() => new(
        IsProviderActive(_settings.AntigravityProviderMode, AgyQuotaFetcher.IsInstalled),
        IsProviderActive(_settings.CodexProviderMode, () => _codexFetcher.IsInstalled));

    internal static bool IsProviderActive(ProviderDetectionMode mode, Func<bool> detect) =>
        mode == ProviderDetectionMode.Enabled || (mode == ProviderDetectionMode.AutoDetect && detect());

    private TimeSpan AntigravityPollInterval => TimeSpan.FromMinutes(_settings.PollIntervalMinutes);

    private void RequestQuotaRefresh()
    {
        if (_shuttingDown)
        {
            return;
        }

        var now = _pollClock.Elapsed;
        _antigravityPoll.BringForward(now);
        _imageCooldownPoll.BringForward(now);
        _codexPoll.BringForward(now);
        PollQuotas();
    }

    private void PollQuotas()
    {
        if (_shuttingDown)
        {
            return;
        }

        var now = _pollClock.Elapsed;
        var utc = DateTimeOffset.UtcNow;
        if (_lastTickUtc != default && (utc - _lastTickUtc).Duration() > TimeSpan.FromSeconds(10))
        {
            _antigravityPoll.BringForward(now);
            _imageCooldownPoll.BringForward(now);
            _codexPoll.BringForward(now);
        }

        _lastTickUtc = utc;
        if (_latestImageCooldown is not null && !_latestImageCooldown.IsActive(utc))
        {
            _latestImageCooldown = null;
            UpdateDisplay(utc);
        }

        if (_providers.Codex && _latestCodex?.ObservedQuota?.AtTime(utc) != _displayedCodex)
        {
            UpdateDisplay(utc);
            _codexPoll.BringForward(now);
        }

        // The local Codex cadence also keeps provider auto-detection responsive.
        var checkCodex = _codexPoll.TryStart(now, CodexPollInterval);
        var checkImageCooldown = _imageCooldownPoll.TryStart(now, ImageCooldownPollInterval);
        var checkAntigravity = _antigravityPoll.TryStart(now, AntigravityPollInterval);
        if (!checkCodex && !checkAntigravity && !checkImageCooldown)
        {
            return;
        }

        var providers = DetectProviders();
        if (_providers != providers)
        {
            _providers = providers;
            UpdateDisplay();
            if (!checkAntigravity)
            {
                _antigravityPoll.BringForward(now);
            }

            if (!checkImageCooldown)
            {
                _imageCooldownPoll.BringForward(now);
            }

            if (!checkCodex)
            {
                _codexPoll.BringForward(now);
            }
        }

        if (checkCodex)
        {
            if (providers.Codex)
            {
                _ = RefreshCodexAsync();
            }
            else
            {
                _codexPoll.Complete();
            }
        }

        if (checkImageCooldown)
        {
            if (providers.Antigravity)
            {
                _ = RefreshImageCooldownAsync();
            }
            else
            {
                _latestImageCooldown = null;
                _imageCooldownPoll.Complete();
            }
        }

        if (checkAntigravity)
        {
            if (providers.Antigravity)
            {
                _ = RefreshAntigravityAsync();
            }
            else
            {
                _antigravityPoll.Complete();
            }
        }

        UpdateLoading();
    }

    private async Task RefreshCodexAsync()
    {
        CodexQuotaReading? fresh = null;
        IReadOnlyList<ModelUsageEvent> events = [];
        try
        {
            var reading = await Task.Run(() => _codexFetcher.Read());
            if (_shuttingDown || !_providers.Codex)
            {
                return;
            }

            var previous = _latestCodex;
            _latestCodex = reading;
            var observed = reading.ObservedQuota;
            if (observed is not null && observed != previous?.ObservedQuota &&
                (previous?.ObservedQuota is not { } prior || observed.TimestampUtc >= prior.TimestampUtc))
            {
                fresh = observed;
                events = reading.ModelEvents;
            }

            if (previous?.ObservedQuota != observed ||
                previous is null || !previous.ModelEvents.SequenceEqual(reading.ModelEvents))
            {
                UpdateDisplay();
            }
        }
        catch (Exception ex)
        {
            _logger?.Warn("Codex quota refresh failed.", ex);
        }
        finally
        {
            _codexPoll.Complete();
            UpdateLoading();
        }

        try
        {
            if (fresh is not null && fresh.TimestampUtc >= DateTimeOffset.UtcNow.AddDays(-30) &&
                _historyStore is { } history)
            {
                var timestamp = fresh.TimestampUtc;
                var summary = SummarizeModels(events, timestamp, AntigravityPollInterval + TimeSpan.FromMinutes(1));
                await Task.Run(() => history.Append(CombineSnapshots(null, fresh, timestamp),
                    codexActiveModelsSummary: summary));
                await ReloadHistoryAsync();
            }
        }
        catch (Exception ex)
        {
            _logger?.Warn("Codex quota history update failed.", ex);
        }
    }

    private Task<IReadOnlyList<ModelUsageEvent>> ReadAntigravityModelsAsync()
    {
        if (_modelReadTask is { IsCompleted: false } inFlight)
        {
            return inFlight;
        }

        var tracker = _modelActivityTracker!;
        return _modelReadTask = Task.Run(() => tracker.LoadEvents(TimeSpan.FromDays(7)));
    }

    private async Task RefreshAntigravityModelsAsync()
    {
        try
        {
            var events = await ReadAntigravityModelsAsync();
            if (!_shuttingDown && _providers.Antigravity && !_antigravityEvents.SequenceEqual(events))
            {
                _antigravityEvents = events;
                UpdateDisplay();
            }
        }
        catch (Exception ex)
        {
            _logger?.Warn("Antigravity model activity refresh failed.", ex);
        }
    }

    private async Task RefreshImageCooldownAsync()
    {
        try
        {
            var scanner = _imageCooldownScanner!;
            var cooldown = await Task.Run(() => scanner.Scan());
            if (_shuttingDown || !_providers.Antigravity)
            {
                return;
            }

            if (_latestImageCooldown != cooldown)
            {
                _latestImageCooldown = cooldown;
                UpdateDisplay();
            }
        }
        catch (Exception ex)
        {
            _logger?.Warn("Antigravity image cooldown scan failed.", ex);
        }
        finally
        {
            _imageCooldownPoll.Complete();
        }
    }

    private async Task RefreshAntigravityAsync()
    {
        var fetcher = _fetcher!;
        var language = _settings.Language;
        var modelTask = RefreshAntigravityModelsAsync();
        QuotaSnapshot? fresh = null;
        try
        {
            var reading = await Task.Run(() => fetcher.FetchAsync(language));
            if (_shuttingDown || !_providers.Antigravity)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(reading.ErrorMessage))
            {
                fresh = _latestAntigravity = reading;
                var now = DateTimeOffset.UtcNow;
                var buckets = new[] { reading.Gemini5h, reading.GeminiWeekly, reading.Claude5h, reading.ClaudeWeekly };
                var reset = buckets
                    .Where(bucket => bucket is { HasResetTime: true } && !bucket.IsResetDue(now))
                    .Min(bucket => bucket?.ResetUtc);
                if (reset is { } nextReset)
                {
                    _antigravityPoll.BringForward(_pollClock.Elapsed + (nextReset - now));
                }

                if (buckets.Any(bucket => bucket?.IsResetDue(now) == true))
                {
                    _antigravityPoll.BringForward(_pollClock.Elapsed + AntigravityRetryInterval);
                }
            }
            else
            {
                _logger?.Warn($"Antigravity quota refresh failed: {reading.ErrorMessage}");
                _latestAntigravity = _latestAntigravity is { } previous
                    ? previous with { ErrorMessage = reading.ErrorMessage }
                    : reading;
                _antigravityPoll.BringForward(_pollClock.Elapsed + AntigravityRetryInterval);
            }

            UpdateDisplay();
        }
        catch (Exception ex)
        {
            _logger?.Warn("Antigravity quota refresh failed.", ex);
            _antigravityPoll.BringForward(_pollClock.Elapsed + AntigravityRetryInterval);
        }
        finally
        {
            _antigravityPoll.Complete();
            UpdateLoading();
        }

        try
        {
            await modelTask;
            if (!_shuttingDown && fresh is not null && _historyStore is { } history)
            {
                var summary = SummarizeModels(_antigravityEvents, fresh.TimestampUtc,
                    AntigravityPollInterval + TimeSpan.FromMinutes(1));
                await Task.Run(() => history.Append(fresh, summary));
                await ReloadHistoryAsync();
            }
        }
        catch (Exception ex)
        {
            _logger?.Warn("Antigravity quota history update failed.", ex);
        }
    }

    private void UpdateLoading()
    {
        if (!_shuttingDown)
        {
            _popup?.SetLoading(_antigravityPoll.IsRunning || _codexPoll.IsRunning);
        }
    }

    private async Task ReloadHistoryAsync()
    {
        _historyDirty = true;
        if (_historyLoading || _historyStore is not { } history)
        {
            return;
        }

        _historyLoading = true;
        try
        {
            while (_historyDirty && !_shuttingDown)
            {
                _historyDirty = false;
                var now = DateTimeOffset.UtcNow;
                var prune = now - _lastPruneUtc >= TimeSpan.FromDays(1);
                _history = await Task.Run(() =>
                {
                    if (prune)
                    {
                        history.PruneOlderThan(TimeSpan.FromDays(30), now);
                    }

                    return history.LoadChartRange(TimeSpan.FromDays(7), now);
                });
                if (prune)
                {
                    _lastPruneUtc = now;
                }

                if (!_shuttingDown)
                {
                    UpdateDisplay();
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.Warn("Unable to load quota history.", ex);
        }
        finally
        {
            _historyLoading = false;
        }
    }

    private static string? SummarizeModels(
        IReadOnlyList<ModelUsageEvent> events, DateTimeOffset timestamp, TimeSpan window) =>
        ModelActivityTracker.FormatCompactSummary(
            ModelActivityTracker.SummarizeWindow(events, timestamp - window, timestamp));

    private static QuotaSnapshot CombineSnapshots(
        QuotaSnapshot? antigravity, CodexQuotaReading? codex, DateTimeOffset timestamp,
        ImageQuotaCooldown? imageCooldown = null) =>
        (antigravity ?? new QuotaSnapshot(timestamp, null, null, null, null, null, null, null)) with
        {
            TimestampUtc = timestamp,
            Codex5h = codex?.FiveHour,
            CodexWeekly = codex?.Weekly,
            ImageCooldown = imageCooldown,
            AntigravityObservedUtc = antigravity?.TimestampUtc,
            CodexObservedUtc = codex?.TimestampUtc
        };

    private void UpdateDisplay(DateTimeOffset? nowUtc = null)
    {
        var utc = nowUtc ?? DateTimeOffset.UtcNow;
        var antigravity = _providers.Antigravity ? _latestAntigravity : null;
        var imageCooldown = _providers.Antigravity && _latestImageCooldown?.IsActive(utc) == true
            ? _latestImageCooldown
            : null;
        var codex = _providers.Codex ? _latestCodex : null;
        _displayedCodex = codex?.ObservedQuota?.AtTime(utc);
        var timestamp = antigravity?.TimestampUtc ?? DateTimeOffset.MinValue;
        if (_displayedCodex is { } quota && quota.TimestampUtc > timestamp)
        {
            timestamp = quota.TimestampUtc;
        }
        if (timestamp == DateTimeOffset.MinValue && imageCooldown is not null)
        {
            timestamp = imageCooldown.CreatedAtUtc;
        }

        var snapshot = timestamp == DateTimeOffset.MinValue
            ? null
            : CombineSnapshots(antigravity, _displayedCodex, timestamp, imageCooldown);
        if (snapshot is not null && codex?.ObservedQuota != _displayedCodex)
        {
            snapshot = snapshot with { CodexResetEstimated = true };
        }
        _popup?.UpdateView(snapshot, _history, _settings, _antigravityEvents, codex?.ModelEvents, _providers);
        _trayManager?.UpdateDisplay(snapshot, _settings, _providers);
        _sessionTrayManager?.UpdateProviders(_providers, snapshot);
        if (_hudController is not null && _hudController.UpdateProviders(_providers, snapshot))
        {
            SyncHudWindow();
        }
    }

    private void QueuePopupSettingsSave()
    {
        if (_shuttingDown || _popupSettingsUpdate is not null)
        {
            return;
        }

        // Pin and visibility events can fire before placement and stacking finish.
        _popupSettingsUpdate = Dispatcher.InvokeAsync(() =>
        {
            _popupSettingsUpdate = null;
            if (!_shuttingDown)
            {
                SavePinnedPopups();
            }
        }, DispatcherPriority.Loaded);
    }

    private void RestorePinnedPopups()
    {
        var quota = _trayManager!.PopupController;
        var session = _sessionTrayManager!.PopupController;
        if (_settings.RestoreQuotaPopup)
        {
            quota.RestorePinnedPopup();
        }
        if (_settings.RestoreSessionPopup)
        {
            session.RestorePinnedPopup();
        }
        if (quota.Window.IsVisible && session.Window.IsVisible &&
            quota.FullScreenDisplay is null && session.FullScreenDisplay is null &&
            _settings.SessionPopupAboveQuota is { } sessionAbove)
        {
            _popupCoordinator.RestoreStack(sessionAbove ? session : quota, sessionAbove ? quota : session);
        }
    }

    private void SavePinnedPopups()
    {
        if (_trayManager?.PopupController is not { } quota || _sessionTrayManager?.PopupController is not { } session)
        {
            return;
        }

        var quotaGeometry = quota.CapturePinnedPopup();
        var sessionGeometry = session.CapturePinnedPopup();
        var restoreQuota = quotaGeometry is not null;
        var restoreSession = sessionGeometry is not null;
        var quotaPosition = quotaGeometry ?? _settings.QuotaPopupGeometry;
        var sessionPosition = sessionGeometry ?? _settings.SessionPopupGeometry;
        var quotaZoom = quota.ZoomSettings;
        var sessionZoom = session.ZoomSettings;
        var sessionAbove = restoreQuota && restoreSession
            ? _popupCoordinator.IsStackedAbove(session, quota)
            : null;
        if (!_popupSettingsSaveFailed &&
            _settings.RestoreQuotaPopup == restoreQuota &&
            _settings.RestoreSessionPopup == restoreSession &&
            _settings.QuotaPopupGeometry == quotaPosition &&
            _settings.SessionPopupGeometry == sessionPosition &&
            _settings.QuotaPopupZoom == quotaZoom &&
            _settings.SessionPopupZoom == sessionZoom &&
            _settings.SessionPopupAboveQuota == sessionAbove)
        {
            return;
        }

        _settings.RestoreQuotaPopup = restoreQuota;
        _settings.RestoreSessionPopup = restoreSession;
        _settings.QuotaPopupGeometry = quotaPosition;
        _settings.SessionPopupGeometry = sessionPosition;
        _settings.QuotaPopupZoom = quotaZoom;
        _settings.SessionPopupZoom = sessionZoom;
        _settings.SessionPopupAboveQuota = sessionAbove;
        try
        {
            _settingsStore?.Save(_settings);
            _popupSettingsSaveFailed = false;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            _popupSettingsSaveFailed = true;
            _logger?.Warn("Failed to save popup settings.", ex);
        }
    }

    private void OnSettingsChanged(AppSettings updated)
    {
        _settings = updated;
        _settingsStore?.Save(updated);
        _sessionTrayManager?.ApplySettings(updated);
        if (_hudController is not null && _hudController.UpdateSettings(updated))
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

        if (_configuredPollInterval != AntigravityPollInterval)
        {
            _configuredPollInterval = AntigravityPollInterval;
            _antigravityPoll.ChangeInterval(_configuredPollInterval);
        }

        var providers = DetectProviders();
        var changed = _providers != providers;
        _providers = providers;
        UpdateDisplay();
        if (changed)
        {
            RequestQuotaRefresh();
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
        SavePinnedPopups();
        _pollTimer?.Stop();
        _hudTimer?.Stop();
        DisposeTrayAndSessionMonitor();
        _hudWindow?.CloseForShutdown();
        _sessionPopup?.CloseForShutdown();
        _popup?.Close();
        Shutdown();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        if (!e.Cancel)
        {
            SavePinnedPopups();
        }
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
        if (_powerEventsSubscribed)
        {
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        }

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
