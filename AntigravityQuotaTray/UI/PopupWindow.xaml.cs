using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;
using AntigravityQuotaTray.Tray;

namespace AntigravityQuotaTray.UI;

public partial class PopupWindow : Window
{
    private const double ProgressTrackWidth = 342.0;
    private const double SettingsColumnWidth = 310;

    private static readonly SolidColorBrush OkBrush = CreateFrozen(Color.FromRgb(34, 197, 94));
    private static readonly SolidColorBrush ModerateBrush = CreateFrozen(Color.FromRgb(245, 158, 11));
    private static readonly SolidColorBrush LowBrush = CreateFrozen(Color.FromRgb(239, 68, 68));
    private static readonly SolidColorBrush RefreshingBrush = CreateFrozen(Color.FromRgb(96, 165, 250));
    private static readonly SolidColorBrush UnknownBrush = CreateFrozen(Color.FromRgb(148, 163, 184));
    private static readonly SolidColorBrush InactiveRangeFg = CreateFrozen(Color.FromRgb(161, 161, 170));

    private AppSettings _settings;
    private QuotaSnapshot? _snapshot;
    private IReadOnlyList<HistoryPoint> _historyPoints = [];
    private IReadOnlyList<ModelUsageEvent> _modelEvents = [];
    private IReadOnlyList<ModelUsageEvent> _codexModelEvents = [];
    private ProviderAvailability _providers = new(true, false);
    private readonly DispatcherTimer _countdownTimer;
    private readonly DispatcherTimer _refreshFeedbackTimer;
    private readonly double _compactWidth;
    private bool _isLoading;
    private bool _suppressSettingEvents;
    private int _settingsRestoreOffset;

    public bool IsPinned { get; private set; }
    public bool IsSettingsOpen => SettingsPanel.Visibility == Visibility.Visible;
    public bool IsCreditsChartVisible => CreditsChartSection.Visibility == Visibility.Visible;

    public event Action? RefreshRequested;
    public event Action<AppSettings>? SettingsChanged;
    public event Action<bool>? PinChanged;
    internal event Action? Dragged;
    internal event Action? PositionPinned;
    public event Action? OpenDataFolderRequested;
    public event Action? ExitRequested;

    public PopupWindow(AppSettings initialSettings)
    {
        InitializeComponent();
        _compactWidth = Width;
        _settings = initialSettings;
        AntigravityHistoryChart.ModelBreakdownToggled += _ => RebuildChartLegends();
        CodexHistoryChart.ModelBreakdownToggled += _ => RebuildChartLegends();
        ApplySettingsToControls(initialSettings);
        UpdateProviderSections();

        _countdownTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(5)
        };
        _countdownTimer.Tick += (_, _) =>
        {
            RefreshBucketsDisplay();
            UpdateHeaderStatus();
        };
        _refreshFeedbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _refreshFeedbackTimer.Tick += (_, _) =>
        {
            _refreshFeedbackTimer.Stop();
            UpdateHeaderStatus();
        };
        IsVisibleChanged += OnPopupIsVisibleChanged;
        Closed += (_, _) =>
        {
            _countdownTimer.Stop();
            _refreshFeedbackTimer.Stop();
        };
        UpdateHeaderStatus();
    }

    private void OnHeaderMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.ButtonState != MouseButtonState.Pressed)
        {
            return;
        }

        if (!IsPinned)
        {
            SetPinned(true);
        }

        try
        {
            DragMove();
            _settingsRestoreOffset = 0;
            SizeToContent = SizeToContent.Height;
            Dragged?.Invoke();
        }
        catch (InvalidOperationException)
        {
            // Ignore if mouse button was released before DragMove started
        }
    }

    public void SetPinned(bool pinned)
    {
        var changed = IsPinned != pinned;
        IsPinned = pinned;
        PinButton.Background = pinned
            ? CreateFrozen(Color.FromRgb(37, 99, 235))
            : CreateFrozen(Color.FromRgb(39, 39, 42));

        if (changed)
        {
            PinChanged?.Invoke(pinned);
        }
    }

    public void SetLoading(bool isLoading)
    {
        if (_isLoading == isLoading)
        {
            return;
        }

        _isLoading = isLoading;
        if (isLoading && IsVisible)
        {
            _refreshFeedbackTimer.Start();
        }
        RefreshButton.IsEnabled = !isLoading;
        UpdateHeaderStatus();
    }

    public void UpdateView(
        QuotaSnapshot? snapshot,
        IReadOnlyList<HistoryPoint> historyPoints,
        AppSettings settings,
        IReadOnlyList<ModelUsageEvent>? modelEvents = null,
        IReadOnlyList<ModelUsageEvent>? codexModelEvents = null,
        ProviderAvailability? providers = null)
    {
        _providers = providers ?? _providers;
        _snapshot = snapshot;
        _historyPoints = historyPoints;
        _modelEvents = modelEvents ?? [];
        _codexModelEvents = codexModelEvents ?? [];
        _settings = settings;

        ApplySettingsToControls(settings);
        UpdateProviderSections();
        UpdateHeaderStatus();

        if (snapshot is not null && !string.IsNullOrWhiteSpace(snapshot.ErrorMessage))
        {
            ErrorBanner.Visibility = Visibility.Visible;
            ErrorBannerText.Text = snapshot.ErrorMessage;
        }
        else
        {
            ErrorBanner.Visibility = Visibility.Collapsed;
        }

        var strings = AppStrings.For(_settings.Language);
        RefreshBucketsDisplay();

        if (snapshot?.RemainingCredits is int credits)
        {
            CreditsValueText.Text = credits.ToString("N0", CultureInfo.GetCultureInfo(strings.NumberLocale));
        }
        else
        {
            CreditsValueText.Text = "--";
        }

        if (snapshot?.UseAiCreditsEnabled is bool enabled)
        {
            UseAiCreditsText.Text = enabled ? strings.UseAiCreditsOn : strings.UseAiCreditsOff;
            UseAiCreditsBadge.Background = enabled
                ? CreateFrozen(Color.FromRgb(20, 48, 35))
                : CreateFrozen(Color.FromRgb(39, 39, 42));
            UseAiCreditsText.Foreground = enabled ? OkBrush : InactiveRangeFg;
        }
        else
        {
            UseAiCreditsText.Text = strings.UseAiCreditsUnknown;
            UseAiCreditsBadge.Background = CreateFrozen(Color.FromRgb(39, 39, 42));
            UseAiCreditsText.Foreground = InactiveRangeFg;
        }

        UpdateCharts(_settings.ChartRangeHours, _settings.CodexChartRangeHours, _settings.Language);
    }

    public void UpdateChartOnly(
        IReadOnlyList<HistoryPoint> historyPoints,
        int rangeHours,
        AppLanguage language = AppLanguage.En,
        IReadOnlyList<ModelUsageEvent>? modelEvents = null)
    {
        _historyPoints = historyPoints;
        _modelEvents = modelEvents ?? [];
        UpdateCharts(rangeHours, _settings.CodexChartRangeHours, language);
    }

    private void UpdateCharts(int antigravityRange, int codexRange, AppLanguage language)
    {
        var now = DateTimeOffset.UtcNow;
        var antigravityCutoff = now.AddHours(-antigravityRange);
        var codexCutoff = now.AddHours(-codexRange);

        if (_providers.Antigravity)
        {
            var history = _historyPoints.Where(p => p.HasAntigravityData && p.T >= antigravityCutoff).ToArray();
            var events = _modelEvents.Where(e => e.TimestampUtc >= antigravityCutoff).ToArray();
            AntigravityHistoryChart.SetData(history, antigravityRange, false, language, events);
            UpdateCreditsChart(history, antigravityRange, language, events);
        }

        if (_providers.Codex)
        {
            var hasFiveHour = _snapshot?.Codex5h is not null;
            var hasWeekly = _snapshot?.CodexWeekly is not null;
            var history = _historyPoints.Where(p => p.HasCodexData && p.T >= codexCutoff)
                .Select(p => p with
                {
                    Codex5hPercent = hasFiveHour ? p.Codex5hPercent : null,
                    CodexWeeklyPercent = hasWeekly ? p.CodexWeeklyPercent : null
                })
                .Where(p => p.HasCodexData)
                .ToArray();
            var events = _codexModelEvents.Where(e => e.TimestampUtc >= codexCutoff).ToArray();
            CodexHistoryChart.SetData(history, codexRange, false, language, events);
        }

        RebuildChartLegends();
    }

    private PrimaryQuotaSource EffectiveTraySource => _providers.ResolveTraySource(_settings, _snapshot);

    private void UpdateProviderSections()
    {
        var both = _providers.Antigravity && _providers.Codex;
        AntigravitySection.Visibility = _providers.Antigravity ? Visibility.Visible : Visibility.Collapsed;
        CodexSection.Visibility = _providers.Codex ? Visibility.Visible : Visibility.Collapsed;
        AntigravityHeader.Visibility = CodexHeader.Visibility = both ? Visibility.Visible : Visibility.Collapsed;
        CodexSection.Margin = both ? new Thickness(0, 10, 0, 0) : new Thickness(0);
        CodexFiveHourRow.Visibility = _snapshot?.Codex5h is null ? Visibility.Collapsed : Visibility.Visible;
        CodexWeeklyRow.Visibility = _snapshot?.CodexWeekly is null ? Visibility.Collapsed : Visibility.Visible;

        if (!both)
        {
            AntigravityHeader.IsChecked = CodexHeader.IsChecked = true;
        }

        var source = EffectiveTraySource;
        GeminiTrayBadge.Visibility = source == PrimaryQuotaSource.AntigravityGemini ? Visibility.Visible : Visibility.Collapsed;
        CodexTrayBadge.Visibility = source == PrimaryQuotaSource.OpenAiCodex || _providers.HasSeparateCodexTrayIcon(_settings)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void UpdateCreditsChart(
        IReadOnlyList<HistoryPoint> historyPoints,
        int rangeHours,
        AppLanguage language,
        IReadOnlyList<ModelUsageEvent> modelEvents)
    {
        var summary = CreditsChartControl.AnalyzeCredits(historyPoints);
        if (!summary.HasConsumption)
        {
            CreditsChartSection.Visibility = Visibility.Collapsed;
            return;
        }

        var strings = AppStrings.For(language);
        var locale = CultureInfo.GetCultureInfo(strings.NumberLocale);
        CreditsChartSummaryText.Text = string.Format(
            locale,
            strings.CreditsUsedInRangeFormat,
            FormatRangeShort(rangeHours),
            summary.TotalConsumed.ToString("N0", locale));
        CreditsChartDeltaRangeText.Text =
            $"{summary.FirstCredits.ToString("N0", locale)} → {summary.LastCredits.ToString("N0", locale)}";

        CreditsChart.SetData(historyPoints, rangeHours, language, modelEvents);
        CreditsChartSection.Visibility = Visibility.Visible;
    }

    private static string FormatRangeShort(int rangeHours) => rangeHours switch
    {
        6 => "6h",
        168 => "7d",
        _ => "24h"
    };

    private void RebuildChartLegends()
    {
        var strings = AppStrings.For(_settings.Language);
        ChartLegendPanel.Children.Clear();
        CodexChartLegendPanel.Children.Clear();
        var showAntigravity = _providers.Antigravity && AntigravityHistoryChart.ShowModelBreakdownOnChart;
        var showCodex = _providers.Codex && CodexHistoryChart.ShowModelBreakdownOnChart;
        ChartLegendPanel.Visibility = showAntigravity ? Visibility.Visible : Visibility.Collapsed;
        CodexChartLegendPanel.Visibility = showCodex ? Visibility.Visible : Visibility.Collapsed;

        if (showAntigravity)
        {
            AddLegendItem(ChartLegendPanel, Color.FromRgb(56, 189, 248), "Gemini 5h");
            AddLegendItem(ChartLegendPanel, Color.FromRgb(52, 211, 153), strings.LegendGeminiWeekly);
            AddModelLegend(ChartLegendPanel, _modelEvents, _settings.ChartRangeHours);
        }

        if (showCodex)
        {
            if (_snapshot?.Codex5h is not null)
            {
                AddLegendItem(CodexChartLegendPanel, Color.FromRgb(56, 189, 248), "Codex 5h");
            }

            if (_snapshot?.CodexWeekly is not null)
            {
                AddLegendItem(CodexChartLegendPanel, Color.FromRgb(52, 211, 153), strings.LegendCodexWeekly);
            }

            AddModelLegend(CodexChartLegendPanel, _codexModelEvents, _settings.CodexChartRangeHours);
        }
    }

    private static void AddModelLegend(WrapPanel panel, IReadOnlyList<ModelUsageEvent> events, int hours)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var share in ModelActivityTracker.SummarizeWindow(events, now.AddHours(-hours), now).Take(5))
        {
            var (r, g, b) = ModelNameFormatter.GetFamilyRgb(share.FamilyKey);
            AddLegendItem(panel, Color.FromRgb(r, g, b), share.DisplayName);
        }
    }

    private static void AddLegendItem(WrapPanel panel, Color dotColor, string label)
    {
        var item = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 11, 2)
        };
        item.Children.Add(new System.Windows.Shapes.Ellipse
        {
            Width = 7,
            Height = 7,
            Fill = CreateFrozen(dotColor),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0)
        });
        item.Children.Add(new TextBlock
        {
            Text = label,
            Foreground = InactiveRangeFg,
            FontSize = 10.5
        });
        panel.Children.Add(item);
    }

    private void UpdateHeaderStatus()
    {
        var source = EffectiveTraySource;
        var codex = source == PrimaryQuotaSource.OpenAiCodex;
        var strings = AppStrings.For(_settings.Language);
        var status = GetReadingStatus(_snapshot, source, _settings.PollIntervalMinutes, DateTimeOffset.UtcNow);
        var refreshing = _isLoading || _refreshFeedbackTimer.IsEnabled;
        var observed = codex ? _snapshot?.CodexObservedUtc : _snapshot?.AntigravityObservedUtc;
        var localTime = (observed ?? _snapshot?.TimestampUtc)?.ToLocalTime()
            .ToString("g", CultureInfo.GetCultureInfo(strings.NumberLocale));
        var statusText = status switch
        {
            ReadingStatus.Current => string.Format(CultureInfo.InvariantCulture, strings.StatusLastUpdatedFormat, localTime),
            ReadingStatus.Stale => string.Format(CultureInfo.InvariantCulture, strings.StatusStaleFormat, localTime),
            ReadingStatus.Failed => strings.StatusReadFailed,
            _ => strings.StatusWaiting
        };
        HeaderStatusDot.Fill = refreshing ? RefreshingBrush : status switch
        {
            ReadingStatus.Current => OkBrush,
            ReadingStatus.Stale => ModerateBrush,
            ReadingStatus.Failed => LowBrush,
            _ => UnknownBrush
        };
        LastUpdatedText.Text = refreshing ? strings.StatusRefreshing : statusText;
        var sourceText = codex ? strings.StatusCodexSource : strings.StatusAntigravitySource;
        var tooltip = refreshing
            ? strings.StatusRefreshing
            : $"{sourceText}\n{statusText}";
        HeaderStatusDot.ToolTip = LastUpdatedText.ToolTip = tooltip;
    }

    internal enum ReadingStatus { Missing, Current, Stale, Failed }

    internal static ReadingStatus GetReadingStatus(
        QuotaSnapshot? snapshot, PrimaryQuotaSource source, int pollIntervalMinutes, DateTimeOffset now)
    {
        if (snapshot is null)
        {
            return ReadingStatus.Missing;
        }

        var codex = source == PrimaryQuotaSource.OpenAiCodex;
        if (!codex && !string.IsNullOrWhiteSpace(snapshot.ErrorMessage))
        {
            return ReadingStatus.Failed;
        }

        var (fiveHour, weekly) = snapshot.GetBuckets(source);
        if (fiveHour is null && weekly is null)
        {
            return ReadingStatus.Missing;
        }

        var observed = (codex ? snapshot.CodexObservedUtc : snapshot.AntigravityObservedUtc) ?? snapshot.TimestampUtc;
        var maxAge = codex ? TimeSpan.FromMinutes(15) : TimeSpan.FromMinutes(pollIntervalMinutes) + TimeSpan.FromSeconds(30);
        var resetDue = fiveHour?.IsResetDue(now) == true || weekly?.IsResetDue(now) == true;
        return resetDue || (codex && snapshot.CodexResetEstimated) || now - observed >= maxAge
            ? ReadingStatus.Stale
            : ReadingStatus.Current;
    }

    private void ApplySettingsToControls(AppSettings settings)
    {
        _suppressSettingEvents = true;
        try
        {
            ApplyLanguage(settings.Language);
            SelectComboByTag(LanguageCombo, settings.Language.ToString());
            SelectComboByTag(PollIntervalCombo, settings.PollIntervalMinutes.ToString(CultureInfo.InvariantCulture));
            SelectComboByTag(AntigravityRangeCombo, settings.ChartRangeHours.ToString(CultureInfo.InvariantCulture));
            SelectComboByTag(CodexRangeCombo, settings.CodexChartRangeHours.ToString(CultureInfo.InvariantCulture));
            SelectComboByTag(AntigravityProviderCombo, settings.AntigravityProviderMode.ToString());
            SelectComboByTag(CodexProviderCombo, settings.CodexProviderMode.ToString());
            SelectComboByTag(PrimarySourceCombo, settings.PrimaryQuotaSource.ToString());
            ShowCodexIconCheck.IsChecked = settings.ShowCodexTrayIcon;
            PausePollingCheck.IsChecked = settings.PausePollingWhenIdeClosed;
            SelectComboByTag(TrayStyleCombo, settings.TrayIconStyle.ToString());
            ShowSessionIconCheck.IsChecked = settings.ShowSessionMonitorIcon;
            SelectComboByTag(SessionStyleCombo, settings.SessionIconStyle.ToString());
            EnableLiveHudCheck.IsChecked = settings.EnableLiveHudNotifications;
            ShowToolLoopHudCheck.IsChecked = settings.ShowToolLoopHudNotifications;
            ShowToolLoopHudCheck.IsEnabled = settings.EnableLiveHudNotifications;
            ShowCacheTtlHudCheck.IsChecked = settings.ShowCacheTtlHudCountdown;
            ShowCacheTtlHudCheck.IsEnabled = settings.EnableLiveHudNotifications;
            OpenOnHoverCheck.IsChecked = settings.OpenOnHover;
            AutostartCheck.IsChecked = settings.AutostartEnabled;
        }
        finally
        {
            _suppressSettingEvents = false;
        }
    }

    private void ApplyLanguage(AppLanguage language)
    {
        var s = AppStrings.For(language);
        HeaderBar.ToolTip = s.HeaderDragTooltip;
        RefreshButton.ToolTip = s.RefreshTooltip;
        PinButton.ToolTip = s.PinTooltip;
        SettingsButton.ToolTip = s.SettingsTooltip;

        TrayBadgeText.Text = CodexTrayBadgeText.Text = s.TrayBadgeText;
        Codex5hLabel.Text = s.Limit5hLabel;
        CodexWeeklyLabel.Text = s.LimitWeeklyLabel;
        CodexHistoryTitleText.Text = s.HistoryTitle;
        CodexHistoryTitleText.ToolTip = s.ChartToggleModelsTooltip;
        Gemini5hLabel.Text = s.Limit5hLabel;
        GeminiWeeklyLabel.Text = s.LimitWeeklyLabel;
        CreditsLabelText.Text = s.PrepaidCreditsLabel;
        HistoryTitleText.Text = s.HistoryTitle;
        HistoryTitleText.ToolTip = s.ChartToggleModelsTooltip;

        SettingsTitleText.Text = s.SettingsTitle;
        LanguageLabelText.Text = s.LanguageLabel;
        PollIntervalLabelText.Text = s.PollIntervalLabel;
        Poll1Item.Content = s.Poll1Min;
        Poll2Item.Content = s.Poll2Min;
        Poll5Item.Content = s.Poll5Min;
        Poll10Item.Content = s.Poll10Min;
        Poll15Item.Content = s.Poll15Min;
        Poll30Item.Content = s.Poll30Min;
        Poll60Item.Content = s.Poll60Min;

        foreach (var range in new[] { AntigravityRangeCombo, CodexRangeCombo })
        {
            range.ToolTip = s.HistoryRangeLabel;
            ((ComboBoxItem)range.Items[0]).ToolTip = s.HistoryRange6h;
            ((ComboBoxItem)range.Items[1]).ToolTip = s.HistoryRange24h;
            ((ComboBoxItem)range.Items[2]).ToolTip = s.HistoryRange7d;
        }

        AntigravityProviderLabel.Text = s.AntigravityProviderLabel;
        CodexProviderLabel.Text = s.CodexProviderLabel;
        PrimarySourceLabel.Text = s.PrimarySourceLabel;
        foreach (var mode in new[] { AntigravityProviderCombo, CodexProviderCombo })
        {
            ((ComboBoxItem)mode.Items[0]).Content = s.ProviderAutoDetect;
            ((ComboBoxItem)mode.Items[1]).Content = s.ProviderEnabled;
            ((ComboBoxItem)mode.Items[2]).Content = s.ProviderDisabled;
        }

        ((ComboBoxItem)PrimarySourceCombo.Items[0]).Content = s.PrimarySourceAuto;
        ((ComboBoxItem)PrimarySourceCombo.Items[1]).Content = "Antigravity Gemini";
        ((ComboBoxItem)PrimarySourceCombo.Items[2]).Content = "Antigravity Claude & GPT";
        ((ComboBoxItem)PrimarySourceCombo.Items[3]).Content = "OpenAI Codex";
        ShowCodexIconCheck.Content = s.MenuSeparateCodexTrayIcon;
        PausePollingCheck.Content = s.PausePollingWhenIdeClosed;

        TrayStyleLabelText.Text = s.TrayStyleLabel;
        StyleNumberItem.Content = s.StyleNumberWithWeeklyBar;
        StyleDualBarsItem.Content = s.StyleDualBars;
        StyleRingGaugeItem.Content = s.StyleRingGauge;
        ShowSessionIconCheck.Content = s.ShowSessionMonitorIcon;
        SessionStyleLabelText.Text = s.SessionIconStyleLabel;
        SessionRingItem.Content = s.SessionStyleRing;
        SessionCacheBarItem.Content = s.SessionStyleCacheBar;
        SessionSparkBarsItem.Content = s.SessionStyleSparkBars;
        EnableLiveHudCheck.Content = language == AppLanguage.Pl
            ? "Pływające powiadomienia HUD „Ogień i Lód”"
            : "Floating Fire & Ice HUD notifications";
        ShowToolLoopHudCheck.Content = language == AppLanguage.Pl
            ? "Powiadomienia HUD o długich pętlach"
            : "HUD notifications for long tool loops";
        ShowCacheTtlHudCheck.Content = language == AppLanguage.Pl
            ? "Odliczanie 5-min TTL cache na HUD"
            : "Show 5-min cache TTL countdown on HUD";

        OpenOnHoverCheck.Content = s.OpenOnHoverCheck;
        AutostartCheck.Content = s.AutostartCheck;
        OpenDataFolderBtn.Content = s.OpenDataFolderBtn;
        ExitAppBtn.Content = s.ExitAppBtn;
    }

    private static void SelectComboByTag(ComboBox combo, string tag)
    {
        foreach (var item in combo.Items)
        {
            if (item is ComboBoxItem cbi && string.Equals(cbi.Tag?.ToString(), tag, StringComparison.Ordinal))
            {
                combo.SelectedItem = cbi;
                return;
            }
        }
    }

    private void OnPopupIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible)
        {
            if (_isLoading)
            {
                _refreshFeedbackTimer.Start();
            }
            UpdateHeaderStatus();
            RefreshBucketsDisplay();
            if (!_countdownTimer.IsEnabled)
            {
                _countdownTimer.Start();
            }
        }
        else
        {
            _settingsRestoreOffset = 0;
            _refreshFeedbackTimer.Stop();
            _countdownTimer.Stop();
        }
    }

    private void RefreshBucketsDisplay()
    {
        var nowUtc = DateTimeOffset.UtcNow;
        var strings = AppStrings.For(_settings.Language);
        ApplyBucket(_snapshot?.Gemini5h, Gemini5hPctText, Gemini5hResetPill, Gemini5hBarFill, nowUtc, _settings.Language, strings);
        ApplyBucket(_snapshot?.GeminiWeekly, GeminiWeeklyPctText, GeminiWeeklyResetPill, GeminiWeeklyBarFill, nowUtc, _settings.Language, strings);
        ApplyBucket(QuotaBucket.AfterCodexReset(_snapshot?.Codex5h, nowUtc), Codex5hPctText,
            Codex5hResetPill, Codex5hBarFill, nowUtc, _settings.Language, strings);
        ApplyBucket(QuotaBucket.AfterCodexReset(_snapshot?.CodexWeekly, nowUtc), CodexWeeklyPctText,
            CodexWeeklyResetPill, CodexWeeklyBarFill, nowUtc, _settings.Language, strings);
    }

    private static void ApplyBucket(
        QuotaBucket? bucket,
        TextBlock pctText,
        ResetProgressPill resetPill,
        Border barFill,
        DateTimeOffset nowUtc,
        AppLanguage language,
        StringBundle strings)
    {
        if (bucket is null)
        {
            pctText.Text = "--";
            pctText.Foreground = UnknownBrush;
            resetPill.Visibility = Visibility.Visible;
            resetPill.SetState("-", null, null);
            barFill.Width = 0;
            barFill.Background = UnknownBrush;
            return;
        }

        var brush = BrushForStatus(bucket.Status);
        pctText.Text = $"{bucket.RemainingPercent}%";
        pctText.Foreground = brush;

        if (!bucket.HasResetTime)
        {
            resetPill.Visibility = Visibility.Collapsed;
            resetPill.SetState(string.Empty, null, null);
        }
        else if (bucket.IsResetDue(nowUtc))
        {
            resetPill.Visibility = Visibility.Visible;
            resetPill.SetState(strings.ResetTimePassed, null, null);
        }
        else
        {
            resetPill.Visibility = Visibility.Visible;
            var resetIn = bucket.FormatResetIn(nowUtc, language);
            var label = string.Format(
                CultureInfo.InvariantCulture,
                strings.ResetFormat,
                bucket.ResetLocalText,
                resetIn);
            var progress = bucket.GetResetProgressFraction(nowUtc);
            string? tooltip = null;
            if (progress is double p)
            {
                var pct = (int)Math.Round(p * 100.0, MidpointRounding.AwayFromZero);
                tooltip = string.Format(
                    CultureInfo.InvariantCulture,
                    strings.ResetProgressTooltipFormat,
                    pct,
                    resetIn);
            }

            resetPill.SetState(label, progress, tooltip);
        }
        barFill.Background = brush;
        barFill.Width = Math.Max(0, ProgressTrackWidth * (Math.Clamp(bucket.RemainingPercent, 0, 100) / 100.0));
    }

    private static SolidColorBrush BrushForStatus(QuotaStatus status) => status switch
    {
        QuotaStatus.Ok => OkBrush,
        QuotaStatus.Moderate => ModerateBrush,
        QuotaStatus.Low => LowBrush,
        _ => UnknownBrush
    };

    private static SolidColorBrush CreateFrozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e) => RefreshRequested?.Invoke();

    private void OnPinClick(object sender, RoutedEventArgs e)
    {
        SetPinned(!IsPinned);
        if (IsPinned)
        {
            PositionPinned?.Invoke();
        }
    }

    private void OnSettingsToggleClick(object sender, RoutedEventArgs e)
    {
        var opening = !IsSettingsOpen;
        var leftShift = PopupPlacementHelper.ResizeWithinWorkingArea(this, () =>
        {
            SettingsPanel.Visibility = opening ? Visibility.Visible : Visibility.Collapsed;
            SettingsColumn.Width = opening ? new GridLength(SettingsColumnWidth, GridUnitType.Star) : new GridLength(0);
            Width = opening ? _compactWidth + SettingsColumnWidth : _compactWidth;
        }, _settingsRestoreOffset);
        _settingsRestoreOffset = opening ? leftShift : 0;
    }

    private void OnHistoryRangeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSettingEvents || sender is not ComboBox { SelectedItem: ComboBoxItem item } ||
            !int.TryParse(item.Tag?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var hours))
        {
            return;
        }

        if (ReferenceEquals(sender, CodexRangeCombo))
        {
            _settings.CodexChartRangeHours = hours;
        }
        else
        {
            _settings.ChartRangeHours = hours;
        }

        UpdateCharts(_settings.ChartRangeHours, _settings.CodexChartRangeHours, _settings.Language);
        SettingsChanged?.Invoke(_settings);
    }

    private void OnProviderSettingChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSettingEvents || sender is not ComboBox { SelectedItem: ComboBoxItem item }) return;
        var tag = item.Tag?.ToString();
        if (ReferenceEquals(sender, PrimarySourceCombo) && Enum.TryParse<PrimaryQuotaSource>(tag, out var source))
        {
            _settings.PrimaryQuotaSource = source;
        }
        else if (Enum.TryParse<ProviderDetectionMode>(tag, out var mode))
        {
            if (ReferenceEquals(sender, AntigravityProviderCombo))
            {
                _settings.AntigravityProviderMode = mode;
            }
            else
            {
                _settings.CodexProviderMode = mode;
            }
        }

        SettingsChanged?.Invoke(_settings);
    }

    private void OnShowCodexIconChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressSettingEvents) return;
        _settings.ShowCodexTrayIcon = ShowCodexIconCheck.IsChecked == true;
        SettingsChanged?.Invoke(_settings);
    }

    private void OnPausePollingChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressSettingEvents) return;
        _settings.PausePollingWhenIdeClosed = PausePollingCheck.IsChecked == true;
        SettingsChanged?.Invoke(_settings);
    }

    private void OnLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSettingEvents) return;
        if (LanguageCombo.SelectedItem is ComboBoxItem cbi &&
            Enum.TryParse<AppLanguage>(cbi.Tag?.ToString(), out var language))
        {
            _settings.Language = language;
            UpdateView(_snapshot, _historyPoints, _settings, _modelEvents, _codexModelEvents);
            SettingsChanged?.Invoke(_settings);
        }
    }

    private void OnPollIntervalChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSettingEvents) return;
        if (PollIntervalCombo.SelectedItem is ComboBoxItem cbi &&
            int.TryParse(cbi.Tag?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes))
        {
            _settings.PollIntervalMinutes = minutes;
            UpdateHeaderStatus();
            SettingsChanged?.Invoke(_settings);
        }
    }

    private void OnTrayStyleChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSettingEvents) return;
        if (TrayStyleCombo.SelectedItem is ComboBoxItem cbi &&
            Enum.TryParse<TrayIconStyle>(cbi.Tag?.ToString(), out var style))
        {
            _settings.TrayIconStyle = style;
            SettingsChanged?.Invoke(_settings);
        }
    }

    private void OnShowSessionIconChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressSettingEvents) return;
        _settings.ShowSessionMonitorIcon = ShowSessionIconCheck.IsChecked == true;
        SettingsChanged?.Invoke(_settings);
    }

    private void OnSessionStyleChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_suppressSettingEvents && SessionStyleCombo.SelectedItem is ComboBoxItem item &&
            Enum.TryParse<SessionIconStyle>(item.Tag?.ToString(), out var style))
        {
            _settings.SessionIconStyle = style;
            SettingsChanged?.Invoke(_settings);
        }
    }

    private void OnEnableLiveHudChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressSettingEvents) return;
        _settings.EnableLiveHudNotifications = EnableLiveHudCheck.IsChecked == true;
        ShowToolLoopHudCheck.IsEnabled = _settings.EnableLiveHudNotifications;
        ShowCacheTtlHudCheck.IsEnabled = _settings.EnableLiveHudNotifications;
        SettingsChanged?.Invoke(_settings);
    }

    private void OnShowToolLoopHudChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressSettingEvents) return;
        _settings.ShowToolLoopHudNotifications = ShowToolLoopHudCheck.IsChecked == true;
        SettingsChanged?.Invoke(_settings);
    }

    private void OnShowCacheTtlHudChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressSettingEvents) return;
        _settings.ShowCacheTtlHudCountdown = ShowCacheTtlHudCheck.IsChecked == true;
        SettingsChanged?.Invoke(_settings);
    }

    private void OnOpenOnHoverChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressSettingEvents) return;
        _settings.OpenOnHover = OpenOnHoverCheck.IsChecked == true;
        SettingsChanged?.Invoke(_settings);
    }

    private void OnAutostartChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressSettingEvents) return;
        _settings.AutostartEnabled = AutostartCheck.IsChecked == true;
        SettingsChanged?.Invoke(_settings);
    }

    private void OnOpenDataFolderClick(object sender, RoutedEventArgs e) => OpenDataFolderRequested?.Invoke();

    private void OnExitAppClick(object sender, RoutedEventArgs e) => ExitRequested?.Invoke();
}
