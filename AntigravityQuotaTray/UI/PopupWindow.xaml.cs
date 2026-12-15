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
    private readonly PopupSettingsPane _settingsPane;
    private bool _isLoading;
    internal bool IsHistoryOpen => GeminiPreview.IsOpen || CodexPreview.IsOpen || CreditsPreview.IsOpen;
    private bool _suppressSettingEvents;

    public bool IsPinned { get; private set; }
    public bool IsSettingsOpen => _settingsPane.IsOpen;
    public bool IsCreditsChartVisible => CreditsChartSection.Visibility == Visibility.Visible;
    internal bool IsNanoBananaCooldownVisible => NanoBananaCooldownRow.Visibility == Visibility.Visible;
    internal double CompactWidth => _settingsPane.CompactWidth;
    internal void SetCompactWidth(double width) => _settingsPane.SetCompactWidth(width);

    public event Action? RefreshRequested;
    public event Action<AppSettings>? SettingsChanged;
    public event Action<bool>? PinChanged;
    internal event Action? Dragged;
    internal event Action? DragCancelled;
    internal event Action? ResizeStarted;
    internal event Action<bool>? Resized;
    internal event Action? PositionPinned;
    public event Action? OpenDataFolderRequested;
    public event Action? ExitRequested;

    public PopupWindow(AppSettings initialSettings)
    {
        InitializeComponent();
        PopupHeaderActions.Attach(this, HeaderActionsToggle, HeaderActions);
        ConnectPreview(GeminiMini, GeminiPreview, AntigravityRangeCombo);
        ConnectPreview(CodexMini, CodexPreview, CodexRangeCombo);
        ConnectPreview(CreditsMini, CreditsPreview, CreditsRangeCombo);
        _settingsPane = new(this, SettingsColumn, SettingsPanel);
        _ = new PopupResize(this, () => _settingsPane.MinimumResizeWidth, BeginManualResize,
            widthChanged => Resized?.Invoke(widthChanged), () => Dragged?.Invoke());
        _ = new PopupBackgroundDrag(this, BodyScrollViewer, SettingsPanel, MovePopup);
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
            UpdateProviderIcons();
            RefreshBucketsDisplay();
            UpdateHeaderStatus();
        };
        _refreshFeedbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _refreshFeedbackTimer.Tick += (_, _) =>
        {
            _refreshFeedbackTimer.Stop();
            UpdateHeaderStatus();
        };
        IsVisibleChanged += (_, _) => { if (IsVisible) UpdateProviderIcons(); };
        IsVisibleChanged += OnPopupIsVisibleChanged;
        Closed += (_, _) =>
        {
            _countdownTimer.Stop();
            _refreshFeedbackTimer.Stop();
        };
        UpdateHeaderStatus();
    }

    internal void CloseSettingsForPresentation() => _settingsPane.SetVisible(false);

    internal void SetPresentation(bool active, double scale)
    {
        PopupZoom.For(this).SetPresentationScale(active ? scale : null);
        foreach (var bar in new[] { Gemini5hBarFill, GeminiWeeklyBarFill, NanoBananaBarFill, Codex5hBarFill, CodexWeeklyBarFill })
        {
            var track = (Grid)bar.Parent;
            track.Height = active ? 12 : 7;
        }

        GeminiLimitCard.Padding = CodexLimitCard.Padding = active ? new Thickness(11, 13, 11, 13) : new Thickness(11, 9, 11, 9);
    }

    private void ConnectPreview(HistoryMiniature mini, System.Windows.Controls.Primitives.Popup preview, ComboBox range)
    {
        var close = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(240) };
        void Open()
        {
            foreach (var other in new[] { GeminiPreview, CodexPreview, CreditsPreview })
                if (other != preview)
                    other.IsOpen = false;
            close.Stop();
            preview.IsOpen = true;
        }
        void ScheduleClose()
        {
            close.Stop();
            if (preview.IsOpen)
                close.Start();
        }
        close.Tick += (_, _) =>
        {
            close.Stop();
            if (!mini.IsMouseOver && !preview.Child.IsMouseOver && !range.IsDropDownOpen)
                preview.IsOpen = false;
        };
        mini.MouseEnter += (_, _) => Open();
        mini.MouseLeave += (_, _) => ScheduleClose();
        mini.MouseLeftButtonDown += (_, e) => { Open(); e.Handled = true; };
        mini.KeyDown += (_, e) =>
        {
            if (e.Key is Key.Enter or Key.Space)
            {
                Open();
                range.Focus();
                e.Handled = true;
            }
        };
        preview.Child.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && !range.IsDropDownOpen)
            {
                preview.IsOpen = false;
                mini.Focus();
                e.Handled = true;
            }
        };
        preview.Child.MouseEnter += (_, _) => close.Stop();
        preview.Child.MouseLeave += (_, _) => ScheduleClose();
        range.DropDownClosed += (_, _) => ScheduleClose();
        preview.Closed += (_, _) => close.Stop();
        mini.IsVisibleChanged += (_, _) =>
        {
            if (!mini.IsVisible)
                preview.IsOpen = false;
        };
    }

    private void OnHeaderMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.ButtonState != MouseButtonState.Pressed)
        {
            return;
        }

        MovePopup();
    }

    private void MovePopup()
    {
        if (PopupPresentation.IsActive(this))
            return;

        if (!IsPinned)
        {
            SetPinned(true);
        }

        try
        {
            var before = PopupPlacementHelper.GetBounds(this);
            DragMove();
            if (PopupPlacementHelper.GetBounds(this) != before)
            {
                _settingsPane.ResetPositionOffset();
                Dragged?.Invoke();
            }
            else
            {
                DragCancelled?.Invoke();
            }
        }
        catch (InvalidOperationException)
        {
            // Ignore if mouse button was released before DragMove started
        }
    }

    private void BeginManualResize()
    {
        _settingsPane.ResetPositionOffset();
        SetPinned(true);
        ResizeStarted?.Invoke();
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

    protected override void OnKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape && !e.Handled)
        {
            Hide();
            SetPinned(false);
            e.Handled = true;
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
            var history = _historyPoints.Where(p => p.HasAntigravityData).ToArray();
            var events = _modelEvents.Where(e => e.TimestampUtc >= antigravityCutoff).ToArray();
            AntigravityHistoryChart.SetData(history, antigravityRange, false, language, events, now,
                _settings.PollIntervalMinutes);
            GeminiMini.Update(history, antigravityCutoff, now, p => p.G5, p => p.Gw,
                primaryReset: p => p.Gemini5hResetUtc, weeklyReset: p => p.GeminiWeeklyResetUtc);
            var creditsRange = _settings.CreditsChartRangeHours ?? antigravityRange;
            var creditsCutoff = now.AddHours(-creditsRange);
            var credits = history.Where(p => p.T >= creditsCutoff && p.T <= now && p.Cr.HasValue).ToArray();
            CreditsMini.Update(credits, creditsCutoff, now, p => p.Cr, autoScale: true);
            UpdateCreditsChart(credits, creditsRange, language, _modelEvents.Where(e => e.TimestampUtc >= creditsCutoff).ToArray());
        }

        if (_providers.Codex)
        {
            var hasFiveHour = _snapshot?.Codex5h is not null;
            var hasWeekly = _snapshot?.CodexWeekly is not null;
            var history = _historyPoints.Where(p => p.HasCodexData)
                .Select(p => p with
                {
                    Codex5hPercent = hasFiveHour ? p.Codex5hPercent : null,
                    CodexWeeklyPercent = hasWeekly ? p.CodexWeeklyPercent : null
                })
                .Where(p => p.HasCodexData)
                .ToArray();
            var events = _codexModelEvents.Where(e => e.TimestampUtc >= codexCutoff).ToArray();
            CodexMini.Update(history, codexCutoff, now, p => p.Codex5hPercent, p => p.CodexWeeklyPercent,
                primaryReset: p => p.Codex5hResetUtc, weeklyReset: p => p.CodexWeeklyResetUtc);
            CodexHistoryChart.SetData(history, codexRange, false, language, events, now);
        }

        RebuildChartLegends();
    }

    private PrimaryQuotaSource EffectiveTraySource => _providers.ResolveTraySource(_settings, _snapshot);

    internal void ScrollToQuotaSource(PrimaryQuotaSource source)
    {
        var section = source switch
        {
            PrimaryQuotaSource.AntigravityGemini or PrimaryQuotaSource.AntigravityClaude => AntigravitySection,
            PrimaryQuotaSource.OpenAiCodex => CodexSection,
            _ => null
        };
        if (section?.IsVisible != true || BodyScrollViewer.Content is not Visual content)
        {
            return;
        }

        BodyScrollViewer.UpdateLayout();
        var top = section.TransformToAncestor(content).Transform(new Point()).Y;
        BodyScrollViewer.ScrollToVerticalOffset(top);
    }

    private readonly SessionIconLibrary _icons = new();

    private void UpdateProviderIcons()
    {
        _icons.Configure(_settings.CustomIconFolder);
        _icons.Refresh();
        AntigravityHeaderIcon.Source = AntigravityCardIcon.Source = _icons.Provider(AiProvider.Antigravity);
        CodexHeaderIcon.Source = CodexCardIcon.Source = _icons.Provider(AiProvider.Codex);
    }

    private void UpdateProviderSections()
    {
        var both = _providers.Antigravity && _providers.Codex;
        AntigravitySection.Visibility = _providers.Antigravity ? Visibility.Visible : Visibility.Collapsed;
        CodexSection.Visibility = _providers.Codex ? Visibility.Visible : Visibility.Collapsed;
        UpdateProviderIcons();
        AntigravityCardIcon.Visibility = CodexCardIcon.Visibility = both ? Visibility.Collapsed : Visibility.Visible;
        AntigravityHeader.Visibility = CodexHeader.Visibility = both ? Visibility.Visible : Visibility.Collapsed;
        CodexSection.Margin = both ? new Thickness(0, 10, 0, 0) : new Thickness(0);
        CodexFiveHourRow.Visibility = _snapshot?.Codex5h is null ? Visibility.Collapsed : Visibility.Visible;
        CodexWeeklyRow.Visibility = _snapshot?.CodexWeekly is null ? Visibility.Collapsed : Visibility.Visible;

        AntigravityHeader.IsChecked = !both || _settings.AntigravityQuotaSectionExpanded;
        CodexHeader.IsChecked = !both || _settings.CodexQuotaSectionExpanded;
    }

    private void OnProviderSectionClick(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, AntigravityHeader))
        {
            _settings.AntigravityQuotaSectionExpanded = AntigravityHeader.IsChecked == true;
        }
        else
        {
            _settings.CodexQuotaSectionExpanded = CodexHeader.IsChecked == true;
        }
        SettingsChanged?.Invoke(_settings);
    }

    private void UpdateCreditsChart(
        IReadOnlyList<HistoryPoint> historyPoints,
        int rangeHours,
        AppLanguage language,
        IReadOnlyList<ModelUsageEvent> modelEvents)
    {
        var summary = CreditsChartControl.AnalyzeCredits(historyPoints);
        CreditsChart.SetData(historyPoints, rangeHours, language, modelEvents);
        CreditsChartSection.Visibility = summary.HasConsumption ? Visibility.Visible : Visibility.Collapsed;
        CreditsSpentText.Visibility = CreditsChartSection.Visibility;
        CreditsChart.Visibility = historyPoints.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!summary.HasConsumption)
            return;

        var strings = AppStrings.For(language);
        var locale = CultureInfo.GetCultureInfo(strings.NumberLocale);
        var range = FormatRangeShort(rangeHours);
        var consumed = summary.TotalConsumed.ToString("N0", locale);
        var cost = SessionPopupText.PrepaidMoney(summary.TotalConsumed, strings);
        CreditsSpentText.Text = $"-{consumed} ({range}) · {cost}";
        CreditsChartSummaryText.Text = string.Format(locale, strings.CreditsUsedInRangeFormat, range, consumed);
        CreditsChartDeltaRangeText.Text =
            $"{summary.FirstCredits.ToString("N0", locale)} → {summary.LastCredits.ToString("N0", locale)}";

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
            settings.CreditsChartRangeHours ??= settings.ChartRangeHours;
            SelectComboByTag(CreditsRangeCombo, settings.CreditsChartRangeHours.Value.ToString(CultureInfo.InvariantCulture));
            SelectComboByTag(CodexRangeCombo, settings.CodexChartRangeHours.ToString(CultureInfo.InvariantCulture));
            SelectComboByTag(AntigravityProviderCombo, settings.AntigravityProviderMode.ToString());
            SelectComboByTag(CodexProviderCombo, settings.CodexProviderMode.ToString());
            SelectComboByTag(PrimarySourceCombo, settings.PrimaryQuotaSource.ToString());
            ShowCodexIconCheck.IsChecked = settings.ShowCodexTrayIcon;
            SelectComboByTag(TrayStyleCombo, settings.TrayIconStyle.ToString());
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
        HeaderActionsToggle.ToolTip = s.QuotaHeaderActions;
        System.Windows.Automation.AutomationProperties.SetName(HeaderActionsToggle, s.QuotaHeaderActions);
        RefreshButton.ToolTip = s.RefreshTooltip;
        PinButton.ToolTip = s.PinTooltip;
        SettingsButton.ToolTip = s.SettingsTooltip;

        Codex5hLabel.Text = s.Limit5hLabel;
        CodexWeeklyLabel.Text = s.LimitWeeklyLabel;
        CodexHistoryTitleText.Text = s.HistoryTitle;
        CodexHistoryTitleText.ToolTip = s.ChartToggleModelsTooltip;
        Gemini5hLabel.Text = s.Limit5hLabel;
        GeminiWeeklyLabel.Text = s.LimitWeeklyLabel;
        NanoBananaCooldownLabel.Text = s.LimitImageCooldownLabel;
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

        foreach (var range in new[] { AntigravityRangeCombo, CodexRangeCombo, CreditsRangeCombo })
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

        TrayStyleLabelText.Text = s.TrayStyleLabel;
        StyleNumberItem.Content = s.StyleNumberWithWeeklyBar;
        StyleDualBarsItem.Content = s.StyleDualBars;
        StyleRingGaugeItem.Content = s.StyleRingGauge;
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
            _settingsPane.ResetPositionOffset();
            _refreshFeedbackTimer.Stop();
            _countdownTimer.Stop();
        }
    }

    private void RefreshBucketsDisplay() => RefreshBucketsDisplay(DateTimeOffset.UtcNow);

    internal void RefreshBucketsDisplay(DateTimeOffset nowUtc)
    {
        var strings = AppStrings.For(_settings.Language);
        ApplyBucket(_snapshot?.Gemini5h, Gemini5hPctText, Gemini5hResetPill, Gemini5hBarFill, nowUtc, _settings.Language, strings);
        ApplyBucket(_snapshot?.GeminiWeekly, GeminiWeeklyPctText, GeminiWeeklyResetPill, GeminiWeeklyBarFill, nowUtc, _settings.Language, strings);
        ApplyImageCooldown(_snapshot?.ImageCooldown, nowUtc, _settings.Language, strings);
        ApplyBucket(QuotaBucket.AfterCodexReset(_snapshot?.Codex5h, nowUtc), Codex5hPctText,
            Codex5hResetPill, Codex5hBarFill, nowUtc, _settings.Language, strings);
        ApplyBucket(QuotaBucket.AfterCodexReset(_snapshot?.CodexWeekly, nowUtc), CodexWeeklyPctText,
            CodexWeeklyResetPill, CodexWeeklyBarFill, nowUtc, _settings.Language, strings);
    }

    private void ApplyImageCooldown(
        ImageQuotaCooldown? cooldown,
        DateTimeOffset nowUtc,
        AppLanguage language,
        StringBundle strings)
    {
        if (cooldown is null || !cooldown.IsActive(nowUtc))
        {
            NanoBananaCooldownRow.Visibility = Visibility.Collapsed;
            return;
        }

        NanoBananaCooldownRow.Visibility = Visibility.Visible;
        var bucket = cooldown.ToBucket();
        NanoBananaPctText.Text = "0%";
        NanoBananaPctText.Foreground = LowBrush;

        var resetIn = bucket.FormatResetIn(nowUtc, language);
        var label = string.Format(
            CultureInfo.InvariantCulture,
            strings.ResetFormat,
            bucket.ResetLocalText,
            resetIn);
        var progress = cooldown.GetCooldownProgressFraction(nowUtc);
        var pct = (int)Math.Round(progress * 100.0, MidpointRounding.AwayFromZero);
        var tooltip = string.Format(
            CultureInfo.InvariantCulture,
            strings.ResetProgressTooltipFormat,
            pct,
            resetIn);

        NanoBananaResetPill.Visibility = Visibility.Visible;
        NanoBananaResetPill.SetState(label, progress, tooltip);
        NanoBananaBarFill.Background = LowBrush;
        NanoBananaBarFill.RenderTransform = new ScaleTransform(0, 1);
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
            barFill.RenderTransform = new ScaleTransform(0, 1);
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
        barFill.RenderTransform = new ScaleTransform(Math.Clamp(bucket.RemainingPercent, 0, 100) / 100.0, 1);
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

    private void OnSettingsToggleClick(object sender, RoutedEventArgs e) => _settingsPane.SetVisible(!IsSettingsOpen);

    private void OnHistoryRangeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSettingEvents || sender is not ComboBox { SelectedItem: ComboBoxItem item } ||
            !int.TryParse(item.Tag?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var hours))
        {
            return;
        }

        if (ReferenceEquals(sender, CreditsRangeCombo))
        {
            _settings.CreditsChartRangeHours = hours;
        }
        else if (ReferenceEquals(sender, CodexRangeCombo))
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
