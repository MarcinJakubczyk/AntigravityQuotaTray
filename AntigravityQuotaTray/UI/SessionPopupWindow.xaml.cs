using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;
using AntigravityQuotaTray.Tray;
using Path = System.Windows.Shapes.Path;
using static AntigravityQuotaTray.UI.SessionChartDrawing;

namespace AntigravityQuotaTray.UI;

public partial class SessionPopupWindow : Window
{
    private const double SessionHeaderInset = 9;
    private static readonly Geometry ActivityArc = FrozenGeometry("M 7,1.5 A 5.5,5.5 0 1 1 1.5,7");
    private static readonly Geometry SubagentIcon = FrozenGeometry(
        "M 3,5 H 11 V 11 H 3 Z M 7,5 V 2 M 6,2 H 8 M 1,7 V 9 M 13,7 V 9 M 5,7.5 V 8.5 M 9,7.5 V 8.5");
    private static readonly Geometry ForkIcon = FrozenGeometry(
        "M 4,2 V 9 A 2,2 0 0 0 6,11 H 11 M 8,8 L 11,11 L 8,14");
    private static readonly SolidColorBrush ForegroundChatOutline = SessionChartDrawing.Brush(125, 211, 252);
    private readonly SessionIconLibrary _icons = new();
    private readonly DispatcherTimer _iconRefresh = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool Polish => _strings.NumberLocale == "pl-PL";
    private readonly SessionAccordionState _selection = new();
    private readonly WasteBreakdownCalculator _wasteCalculator = new();
    private readonly List<SessionRow> _rows = [];
    private readonly SessionListTransitions _listTransitions;
    private readonly DispatcherTimer _rowFadeTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _saveBackdrop = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private readonly PopupSettingsPane _settingsPane;
    private SessionMonitorSnapshot _snapshot = new(DateTimeOffset.UtcNow, [], new Dictionary<AiProvider, QuotaCapacityEstimate>());
    private StringBundle _strings;
    private AppSettings _settings = new();
    private bool _updatingSettings = true;
    private ProviderAvailability _providers;
    private AiProvider? _provider;
    private SessionWindow _period;
    private WasteWindow _wastePeriod;
    private WasteBreakdown? _waste;
    private DateTimeOffset _nextWasteChange;
    private bool _closing;
    private bool _presentationActive;
    private SessionKey? _renderedSelection;
    private ForegroundChat? _foregroundChat;
    private SessionKey? _lastResolvedForeground;
    private QuotaSnapshot? _quota;
    private bool ShowDiagnostics => Diagnostics.Visibility == Visibility.Visible;
    private QuotaWindows Windows(AiProvider provider) => SessionPopupText.Windows(_quota, provider);

    public bool IsPinned { get; private set; }
    internal bool IsSettingsOpen => _settingsPane.IsOpen;
    internal double CompactWidth => _settingsPane.CompactWidth;
    internal void SetCompactWidth(double width) => _settingsPane.SetCompactWidth(width);
    public event Action<bool>? PinChanged;
    internal event Action<AppSettings>? SettingsChanged;
    internal event Action? Dragged;
    internal event Action? DragCancelled;
    internal event Action? ResizeStarted;
    internal event Action<bool>? Resized;
    internal event Action? PositionPinned;
    internal event Action? RefreshRequested;

    public SessionPopupWindow(AppLanguage language)
    {
        _strings = AppStrings.For(language);
        InitializeComponent();
        PopupHeaderActions.Attach(this, HeaderActionsToggle, HeaderActions);
        WasteChart.HoveredAdviceChanged += UpdateWasteReadout;
        _saveBackdrop.Tick += (_, _) =>
        {
            _saveBackdrop.Stop();
            SettingsChanged?.Invoke(_settings);
        };
        _listTransitions = new(SessionTransitionOverlay);
        _settingsPane = new(this, SettingsColumn, SettingsPanel);
        _ = new PopupResize(this, () => _settingsPane.MinimumResizeWidth, BeginManualResize,
            widthChanged => Resized?.Invoke(widthChanged), () => Dragged?.Invoke());
        _ = new PopupBackgroundDrag(this, BodyScrollViewer, SettingsPanel, MovePopup);
        _iconRefresh.Tick += (_, _) => RefreshIcons();
        Closed += (_, _) => _iconRefresh.Stop();
        _rowFadeTimer.Tick += (_, _) => UpdateRowFades(DateTimeOffset.UtcNow);
        IsVisibleChanged += (_, _) =>
        {
            _iconRefresh.IsEnabled = IsVisible;
            if (IsVisible) RefreshIcons();
            if (!IsVisible)
            {
                _listTransitions.Clear();
                _selection.Reset();
                SetFiltersVisible(false);
                SetSettingsVisible(false);
                Render();
            }
            else
            {
                UpdateRowFades(DateTimeOffset.UtcNow);
            }
        };
        ApplyLanguage();
        UpdateStatistics();
        ApplySettings(_settings);
        Render();
    }

    internal void ApplySettings(AppSettings settings)
    {
        _settings = settings;
        _updatingSettings = true;
        try
        {
            ShowSessionIconCheck.IsChecked = settings.ShowSessionMonitorIcon;
            _icons.Configure(settings.CustomIconFolder);
            IconFolderPath.Text = settings.CustomIconFolder ?? "ModelOverrides";
            IconFolderPath.ToolTip = _icons.Folder;
            ModelBackdropCheck.IsChecked = settings.ShowSessionModelBackground;
            BackdropSlider.Value = settings.SessionModelOpacity;
            UpdateBackdrops();
            SessionStyleCombo.SelectedValue = settings.SessionIconStyle.ToString();
            EnableLiveHudCheck.IsChecked = settings.EnableLiveHudNotifications;
            PromptCompletedHudCheck.IsChecked = settings.ShowPromptCompletedHud;
            WarmCacheHudCheck.IsChecked = settings.ShowWarmCacheHud;
            ExpiringCacheHudCheck.IsChecked = settings.ShowExpiringCacheHud;
            ExpiredCacheHudCheck.IsChecked = settings.ShowExpiredCacheHud;
            HeavyPromptHudCheck.IsChecked = settings.ShowHeavyPromptHud;
            if (!HeavyPromptThresholdInput.IsKeyboardFocused)
            {
                FormatHeavyPromptThreshold();
            }
            BackgroundCostHudCheck.IsChecked = settings.ShowBackgroundCostHud;
            ToolLoopHudCheck.IsChecked = settings.ShowToolLoopHudNotifications;
            CacheBustHudCheck.IsChecked = settings.ShowCacheBustHud;
            CacheTtlHudCheck.IsChecked = settings.ShowCacheTtlHudCountdown;
        }
        finally
        {
            _updatingSettings = false;
        }
    }

    internal void UpdateView(SessionMonitorSnapshot? snapshot, ProviderAvailability providers, StringBundle strings, QuotaSnapshot? quota = null)
    {
        _quota = quota;
        if (_providers != providers)
        {
            _providers = providers;
            _waste = null;
            if (!HasBothProviders && _provider is not null)
            {
                _provider = null;
                RebuildFilters();
            }
        }

        if (snapshot is not null)
        {
            if (!ReferenceEquals(_snapshot.Capacities, snapshot.Capacities) || snapshot.TimestampUtc < _snapshot.TimestampUtc ||
                !_snapshot.Sessions.Select(session => session.Log).SequenceEqual(snapshot.Sessions.Select(session => session.Log)))
            {
                _waste = null;
            }
            _snapshot = snapshot;
        }

        if (_strings != strings)
        {
            _strings = strings;
            ApplyLanguage();
        }

        Render();
        UpdateStatistics();
    }

    private bool HasBothProviders => _providers.Antigravity && _providers.Codex;

    private void ApplyLanguage()
    {
        Title = TitleText.Text = _strings.SessionTitle;
        AutomationProperties.SetName(HeaderActionsToggle, _strings.SessionHeaderActions);
        SetLabel(PinButton, _strings.PinTooltip);
        SetLabel(RefreshButton, _strings.RefreshTooltip);
        SetLabel(SettingsButton, _strings.SessionSettings);
        SetLabel(DetailsButton, _strings.NumberLocale == "pl-PL" ? "Cache i szczegóły zużycia" : "Cache and usage details");
        SetLabel(FiltersButton, _strings.NumberLocale == "pl-PL" ? "Filtry sesji" : "Session filters");
        SettingsTitleText.Text = _strings.SessionSettings;
        ShowSessionIconCheck.Content = _strings.ShowSessionMonitorIcon;
        IconFolderLabel.Text = Polish ? "Folder własnych ikon" : "Custom icon folder";
        SelectIconFolder.Content = Polish ? "Wybierz…" : "Browse…";
        ImportIconButton.Content = Polish ? "Importuj ikonę z EXE" : "Import icon from EXE";
        ResetIconFolder.ToolTip = Polish ? "Przywróć folder przy aplikacji" : "Use folder beside the app";
        ModelBackdropCheck.Content = _strings.NumberLocale == "pl-PL" ? "Symbol modelu w tle wiersza" : "Model symbol in row background";
        BackdropLabel.Text = _strings.NumberLocale == "pl-PL" ? "Krycie tła" : "Background opacity";
        SessionStyleLabelText.Text = _strings.SessionIconStyleLabel;
        SessionRingItem.Content = _strings.SessionStyleRing;
        SessionCacheBarItem.Content = _strings.SessionStyleCacheBar;
        SessionSparkBarsItem.Content = _strings.SessionStyleSparkBars;
        EnableLiveHudCheck.Content = _strings.EnableLiveHud;
        EnableLiveHudCheck.ToolTip = new TextBlock
        {
            Text = _strings.EnableLiveHudTooltip,
            MaxWidth = 250,
            TextWrapping = TextWrapping.Wrap
        };
        AutomationProperties.SetHelpText(EnableLiveHudCheck, _strings.EnableLiveHudTooltip);
        PromptCompletedHudCheck.Content = _strings.PromptCompletedHudLabel;
        WarmCacheHudCheck.Content = _strings.WarmCacheHudLabel;
        ExpiringCacheHudCheck.Content = _strings.ExpiringCacheHudLabel;
        ExpiredCacheHudCheck.Content = _strings.ExpiredCacheHudLabel;
        HeavyPromptHudCheck.Content = _strings.HeavyPromptHudLabel;
        HeavyPromptThresholdLabel.Text = _strings.HeavyPromptHudThresholdLabel;
        HeavyPromptThresholdInput.ToolTip = _strings.HeavyPromptHudThresholdTooltip;
        AutomationProperties.SetLabeledBy(HeavyPromptThresholdInput, HeavyPromptThresholdLabel);
        AutomationProperties.SetHelpText(HeavyPromptThresholdInput, _strings.HeavyPromptHudThresholdTooltip);
        FormatHeavyPromptThreshold();
        BackgroundCostHudCheck.Content = _strings.BackgroundCostHudLabel;
        ToolLoopHudCheck.Content = _strings.ToolLoopHudLabel;
        CacheBustHudCheck.Content = _strings.CacheBustHudLabel;
        CacheTtlHudCheck.Content = _strings.CacheTtlHudLabel;
        PoolTitle.Text = _strings.Analytics.StartingPool;
        WasteToggle.Content = _strings.Analytics.Waste;
        UpdateWasteReadout(WasteChart.HoveredAdvice);
        foreach (var row in _rows)
        {
            row.Details = null;
        }

        RebuildFilters();
    }

    private static void SetLabel(ButtonBase button, string label)
    {
        button.ToolTip = label;
        AutomationProperties.SetName(button, label);
    }

    private void RebuildFilters()
    {
        var providers = new (AiProvider? Value, string Label)[]
        {
            (null, _strings.Analytics.All), (AiProvider.Antigravity, "Antigravity"), (AiProvider.Codex, "Codex")
        };
        SetOptions(ProviderFilters, providers, _provider, provider =>
        {
            _provider = provider;
            _waste = null;
            _selection.Reset();
            RebuildFilters();
            Render();
        });
        SetOptions(PeriodFilters, new[]
        {
            (SessionWindow.Last5Minutes, "5m"), (SessionWindow.Last10Minutes, "10m"), (SessionWindow.Last15Minutes, "15m"),
            (SessionWindow.Last30Minutes, "30m"), (SessionWindow.Last2Hours, "2h"), (SessionWindow.Last24Hours, "24h")
        }, _period, period =>
        {
            _period = period;
            _selection.Reset();
            RebuildFilters();
            Render();
        });
        SetOptions(WasteFilters, new[]
        {
            (WasteWindow.Last24Hours, "24h"), (WasteWindow.Last7Days, "7d"), (WasteWindow.Last21Days, "21d")
        }, _wastePeriod, period =>
        {
            _wastePeriod = period;
            _waste = null;
            RebuildFilters();
            RenderWaste();
        });
    }

    private void SetOptions<T>(Panel panel, IEnumerable<(T Value, string Label)> options, T selected, Action<T> change)
    {
        panel.Children.Clear();
        foreach (var (value, label) in options)
        {
            var isSelected = EqualityComparer<T>.Default.Equals(value, selected);
            var button = new Button
            {
                Style = (Style)FindResource("ActionButtonStyle"),
                Content = label,
                Background = isSelected ? Selected : Chip,
                IsEnabled = !isSelected,
                Margin = new Thickness(0, 0, 4, 0)
            };
            button.Click += (_, _) => change(value);
            panel.Children.Add(button);
        }
    }

    private void Render()
    {
        var available = _snapshot.Sessions.Where(session => SessionPopupState.Includes(_providers, session.Provider) &&
            session.LastActivityUtc <= _snapshot.TimestampUtc).ToArray();
        var current = RenderSessionList();
        ProviderFilters.Visibility = HasBothProviders ? Visibility.Visible : Visibility.Collapsed;

        if (ShowDiagnostics)
        {
            RenderCacheGuide(available);
            RenderPool(available, current);
            RenderWaste();
        }

        if (ShowDiagnostics)
        {
            var usage = SessionPopupState.Usage(_snapshot, _providers, _provider, _period);
            UsageText.Text = string.Join("\n", usage.Select(entry =>
                (HasBothProviders && _provider is null ? SessionPopupText.Provider(entry.Provider, compact: true) + " · " : "") +
                $"{SessionPopupText.Number(entry.Tokens.Total, _strings)} tok" +
                (entry.Provider == AiProvider.Codex ? "" : $" {SessionPopupText.Cost(entry.Cost, _strings, Windows(entry.Provider))}")));
            UsageText.Visibility = usage.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private ConversationSession? RenderSessionList()
    {
        var foreground = SessionPopupState.ForegroundSession(_snapshot, _foregroundChat);
        var sessions = SessionPopupState.Sessions(_snapshot, _providers, _provider, _period, foreground);
        var empty = sessions.Count == 0;
        EmptyIllustration.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        StatusDot.Visibility = StatusText.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        if (foreground is { } active && active != _lastResolvedForeground)
        {
            _lastResolvedForeground = active;
            if (_renderedSelection is not null && sessions.Any(entry => SessionKey.From(entry.Session) == active))
                _selection.Select(active);
        }
        RenderAccordion(sessions, foreground);
        var current = SessionTrayState.SelectSession(sessions.Select(entry => entry.Session).ToArray());
        StatusDot.Fill = current is null ? Muted : current.IsRunning ? Cache : WarmthColor(current.CacheWarmth);
        StatusText.Text = current is null ? "" :
            $"{SessionTrayState.Status(current, _strings)} · {SessionPopupText.Model(current.Provider, current.Log.CurrentModel, _strings)}";
        return current;
    }

    private void RenderPool(IReadOnlyList<ConversationSession> available, ConversationSession? current)
    {
        var active = _provider ?? current?.Provider ?? Enum.GetValues<AiProvider>()
            .Where(provider => SessionPopupState.Includes(_providers, provider)).Select(provider => (AiProvider?)provider).FirstOrDefault();
        PoolCard.Visibility = active is { } p && Windows(p) != QuotaWindows.None ? Visibility.Visible : Visibility.Collapsed;
        if (active is not { } key)
        {
            return;
        }

        var capacity = SessionPopupState.Capacity(_snapshot, key);
        var labels = _strings.Analytics;
        var culture = SessionPopupText.Culture(_strings);
        var windows = Windows(key);
        var pools = new List<string>();
        if (windows.HasFlag(QuotaWindows.FiveHour))
            pools.Add($"100% 5h ≈ {capacity.Estimated5hPoolWeightedTokens.ToString("N0", culture)} ({capacity.FiveHourSampleCount})");
        if (windows.HasFlag(QuotaWindows.Weekly))
            pools.Add($"100% {labels.Weekly} ≈ {capacity.EstimatedWeeklyPoolWeightedTokens.ToString("N0", culture)} ({capacity.WeeklySampleCount})");
        if (key == AiProvider.Antigravity && capacity.CreditSampleCount > 0)
            pools.Add($"1 cr ≈ {capacity.EstimatedWeightedTokensPerCredit.ToString("N0", culture)} ({capacity.CreditSampleCount})");
        PoolText.Text = $"{SessionPopupText.Provider(key)} · {labels.WeightedTokens}\n" + string.Join("\n", pools);
    }

    private void RenderWaste()
    {
        if (!ShowDiagnostics || WasteToggle.IsChecked != true)
        {
            return;
        }

        if (_waste is null || _snapshot.TimestampUtc >= _nextWasteChange)
        {
            var logs = _snapshot.Sessions.Where(session => SessionPopupState.Includes(_providers, session.Provider) &&
                    (_provider is null || session.Provider == _provider))
                .Select(session => session.Log).ToArray();
            var duration = WasteBreakdownCalculator.WindowLength(_wastePeriod);
            var now = _snapshot.TimestampUtc;
            var cutoff = now - duration;
            _nextWasteChange = DateTimeOffset.MaxValue;
            foreach (var log in logs)
            {
                foreach (var turn in log.Turns.Where(turn => turn.TimestampUtc >= cutoff))
                {
                    var change = turn.TimestampUtc > now ? turn.TimestampUtc : (turn.TimestampUtc + duration).AddTicks(1);
                    if (change < _nextWasteChange)
                    {
                        _nextWasteChange = change;
                    }
                }
            }
            _waste = _wasteCalculator.Calculate(logs, _wastePeriod, now, _snapshot.Capacities);
        }

        WasteChart.Update(_waste, HasBothProviders && _provider is null, _strings, Windows);
        UpdateWasteReadout(WasteChart.HoveredAdvice);
    }

    private void UpdateWasteReadout(string? text)
    {
        if (text is not null)
        {
            WasteReadout.Text = text;
            WasteReadout.Foreground = Text;
            return;
        }

        WasteReadout.Text = Polish
            ? "Najedź na wycinek po wskazówkę · kliknij, aby zmienić widok"
            : "Hover a slice for advice · click to switch view";
        WasteReadout.Foreground = Muted;
    }

    private void RenderAccordion(IReadOnlyList<SessionTreeEntry> sessions, SessionKey? foreground)
    {
        var structureChanged = !_rows.Select(row => (row.Key, row.Parent)).SequenceEqual(
            sessions.Select(entry => (SessionKey.From(entry.Session), entry.Parent)));
        var selected = _selection.Update(sessions.Select(entry => entry.Session).ToArray());
        var switching = selected.HasValue && _renderedSelection.HasValue && selected != _renderedSelection;
        var previousMode = switching
            ? _rows.FirstOrDefault(row => row.Key == _renderedSelection)?.Details?.Mode
            : null;
        Dictionary<FrameworkElement, Rect>? previous = null;
        if (!switching && (structureChanged || selected != _renderedSelection) && IsVisible && SystemParameters.ClientAreaAnimation)
        {
            var incoming = sessions.Select(entry => SessionKey.From(entry.Session)).ToHashSet();
            var retained = _rows.Where(row => incoming.Contains(row.Key)).Select(row => (FrameworkElement)row.Header).ToHashSet();
            if (selected == _renderedSelection && _rows.FirstOrDefault(row => row.Key == selected) is { } expanded)
                retained.Add(expanded.Body);

            previous = _listTransitions.Capture(VisibleRowElements(), retained);
        }

        if (structureChanged)
        {
            var existing = _rows.ToDictionary(row => row.Key);
            foreach (var row in _rows)
            {
                row.Branch.Children.Clear();
            }

            _rows.Clear();
            Accordion.Children.Clear();
            var placed = new Dictionary<SessionKey, SessionRow>(sessions.Count);
            foreach (var entry in sessions)
            {
                var key = SessionKey.From(entry.Session);
                var row = existing.GetValueOrDefault(key) ?? CreateRow(key);
                row.Parent = entry.Parent;
                _rows.Add(row);
                placed.Add(key, row);
                var panel = entry.Parent is { } parent ? placed[parent].Branch : Accordion;
                panel.Children.Add(row.Container);
            }
        }

        for (var i = 0; i < sessions.Count; i++)
        {
            var session = sessions[i].Session;
            var row = _rows[i];
            row.ActivityUtc = SessionPopupState.RowActivity(session);
            RenderHeader(row, session);
            row.Header.IsChecked = row.Key == selected;
            if (row.Key == selected)
            {
                row.Details ??= new SessionDetailsView();
                row.Details.Update(session, SessionPopupState.Capacity(_snapshot, session.Provider), _strings, Windows(session.Provider), ShowDiagnostics);
                if (previousMode is { } mode)
                    row.Details.SetMode(mode);
                row.Body.Child = row.Details;
                row.Body.Visibility = Visibility.Visible;
            }
            else
            {
                row.Body.Visibility = Visibility.Collapsed;
            }
        }
        _renderedSelection = selected;
        ApplyForegroundChat(foreground);
        UpdateRowFades(IsVisible ? DateTimeOffset.UtcNow : _snapshot.TimestampUtc);
        if (previous is not null)
            _listTransitions.Play(VisibleRowElements(), previous);

        if (switching && IsVisible && _rows.FirstOrDefault(row => row.Key == selected) is { } target)
        {
            _listTransitions.Clear();
            target.Header.RenderTransform = Transform.Identity;
            target.Body.RenderTransform = Transform.Identity;
            Dispatcher.InvokeAsync(() => ScrollToSession(target), DispatcherPriority.Loaded);
        }
    }

    private void ScrollToSession(SessionRow row)
    {
        if (_renderedSelection != row.Key || !IsVisible || !row.Header.IsVisible) return;

        BodyScrollViewer.UpdateLayout();
        var viewport = BodyScrollViewer.Template.FindName("PART_ScrollContentPresenter", BodyScrollViewer) as UIElement
            ?? BodyScrollViewer;
        var top = row.Header.TranslatePoint(new Point(), viewport).Y;
        BodyScrollViewer.ScrollToVerticalOffset(Math.Clamp(BodyScrollViewer.VerticalOffset + top, 0,
            BodyScrollViewer.ScrollableHeight));
    }

    internal void UpdateForegroundChat(ForegroundChat? chat)
    {
        _foregroundChat = chat;
        RenderSessionList();
    }

    private void ApplyForegroundChat(SessionKey? key)
    {
        foreach (var row in _rows)
        {
            var foreground = row.Key == key;
            row.Header.BorderBrush = foreground ? ForegroundChatOutline : null;
            var provider = SessionPopupText.Provider(row.Key.Provider, compact: true);
            AutomationProperties.SetItemStatus(row.Header, foreground
                ? (Polish ? $"Aktywny czat w {provider}" : $"Active chat in {provider}")
                : string.Empty);
        }
    }

    private IEnumerable<FrameworkElement> VisibleRowElements()
    {
        foreach (var row in _rows)
        {
            yield return row.Header;
            if (row.Body.Visibility == Visibility.Visible)
                yield return row.Body;
        }
    }

    private void UpdateRowFades(DateTimeOffset now)
    {
        var needsTick = false;
        foreach (var row in _rows)
        {
            var opacity = UpdateRowOpacity(row, now);
            needsTick |= row.ActivityUtc.HasValue && opacity > SessionPopupState.MinimumRowOpacity;
        }

        _rowFadeTimer.IsEnabled = IsVisible && needsTick;
    }

    private static double UpdateRowOpacity(SessionRow row, DateTimeOffset now)
    {
        var opacity = SessionPopupState.RowOpacity(row.ActivityUtc, now);
        row.Header.Opacity = row.Header.BorderBrush == ForegroundChatOutline || row.Header.IsMouseOver ||
            row.Header.IsKeyboardFocusWithin || row.Header.IsChecked == true
            ? 1 : opacity;
        return opacity;
    }

    internal bool HasRunningSessions => _snapshot.Sessions.Any(session => session.IsRunning);
    internal DateTimeOffset LatestActivity => _snapshot.Sessions.Select(session => session.LastActivityUtc)
        .DefaultIfEmpty(DateTimeOffset.MinValue).Max();

    internal void CloseSettingsForPresentation() => SetSettingsVisible(false);

    internal void SetPresentation(bool active, double scale)
    {
        PopupZoom.For(this).SetPresentationScale(active ? scale : null);
        if (_presentationActive == active)
            return;

        _presentationActive = active;
        foreach (var row in _rows)
            SizeSessionHeader(row);
    }

    private void SizeSessionHeader(SessionRow row)
    {
        var verticalPadding = _presentationActive ? 7 : 5;
        row.Header.Padding = new Thickness(SessionHeaderInset, verticalPadding, SessionHeaderInset, verticalPadding);
        row.Name.FontSize = _presentationActive ? 15 : 11;
        row.Context.FontSize = _presentationActive ? 14 : 10;
        row.Cost.FontSize = _presentationActive ? 12 : 11;
        row.CacheStatus.FontSize = _presentationActive ? 15 : 11;
        row.ProviderIcon.Width = row.ProviderIcon.Height = _presentationActive ? 17 : 14;
        row.Badge.Height = _presentationActive ? 19 : 15;
        row.Badge.Width = _presentationActive ? 42 : 35;
        row.RelationIcon.Width = row.RelationIcon.Height = _presentationActive ? 15 : 12;
    }

    private SessionRow CreateRow(SessionKey key)
    {
        var header = new ToggleButton { Style = (Style)FindResource("SessionRowHeaderStyle") };
        var body = new Border { Background = Card, Padding = new Thickness(8), Margin = new Thickness(0, 0, 0, 7), CornerRadius = new CornerRadius(6) };
        var container = new StackPanel();
        var branch = new StackPanel();
        container.Children.Add(header);
        container.Children.Add(new Border
        {
            Child = branch, Margin = new Thickness(12, 0, 0, 0), Padding = new Thickness(7, 0, 0, 0),
            BorderThickness = new Thickness(1, 0, 0, 0), BorderBrush = SessionChartDrawing.Track
        });
        container.Children.Add(body);
        var cacheStatus = new TextBlock { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        var activity = CreateActivityIndicator();
        var status = new Grid { Margin = new Thickness(6, 0, 0, 0), Background = Brushes.Transparent };
        status.Children.Add(cacheStatus);
        status.Children.Add(activity);
        var cost = new TextBlock { Margin = new Thickness(5, 0, 0, 0), Foreground = Fresh, VerticalAlignment = VerticalAlignment.Center };
        var context = new TextBlock { FontSize = 10, Foreground = Output };
        Typography.SetNumeralAlignment(cacheStatus, FontNumeralAlignment.Tabular);
        Typography.SetNumeralAlignment(cost, FontNumeralAlignment.Tabular);
        Typography.SetNumeralAlignment(context, FontNumeralAlignment.Tabular);
        var pill = new Border
        {
            Child = context, Background = Card, Padding = new Thickness(4, 1, 4, 1),
            Margin = new Thickness(5, 0, 0, 0), CornerRadius = new CornerRadius(4),
            VerticalAlignment = VerticalAlignment.Center
        };
        var providerIcon = new Image
        {
            Source = _icons.Provider(key.Provider),
            VerticalAlignment = VerticalAlignment.Center
        };
        var relationIcon = new Path
        {
            Stroke = Output, StrokeThickness = 1.25, StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            Stretch = Stretch.Uniform, Margin = new Thickness(5, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        var name = new TextBlock
        {
            Margin = new Thickness(SessionHeaderInset, 0, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        DockPanel.SetDock(pill, Dock.Right);
        DockPanel.SetDock(cost, Dock.Right);
        DockPanel.SetDock(status, Dock.Right);
        var badge = new SessionModelBadge { Margin = new Thickness(5, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        header.Content = new DockPanel { Children = { cost, pill, status, providerIcon, badge, relationIcon, name } };
        var row = new SessionRow(key, container, branch, header, body, status, cacheStatus, activity, cost,
            context, providerIcon, relationIcon, name, badge);
        SizeSessionHeader(row);
        header.MouseEnter += (_, _) => UpdateContextLabel(row);
        header.MouseLeave += (_, _) => UpdateContextLabel(row);
        header.IsKeyboardFocusWithinChanged += (_, _) => UpdateContextLabel(row);
        header.MouseEnter += (_, _) => UpdateRowOpacity(row, DateTimeOffset.UtcNow);
        header.MouseLeave += (_, _) => UpdateRowOpacity(row, DateTimeOffset.UtcNow);
        header.IsKeyboardFocusWithinChanged += (_, _) => UpdateRowOpacity(row, DateTimeOffset.UtcNow);
        header.PreviewMouseDown += (_, e) =>
        {
            if (e.ChangedButton != MouseButton.Middle)
                return;

            e.Handled = true;
            try
            {
                SessionAppActivator.Activate(key, row.Name.Text);
            }
            catch (Win32Exception)
            {
                StatusText.Text = _strings.NumberLocale == "pl-PL"
                    ? "Nie udało się otworzyć aplikacji." : "Could not open the app.";
            }
        };
        header.Click += (_, _) =>
        {
            _selection.Toggle(key);
            RenderSessionList();
        };
        return row;
    }

    private static Geometry FrozenGeometry(string data)
    {
        var geometry = Geometry.Parse(data);
        geometry.Freeze();
        return geometry;
    }

    private static Path CreateActivityIndicator()
    {
        var rotation = new RotateTransform();
        var activity = new Path
        {
            Data = ActivityArc,
            Stroke = Cache,
            StrokeThickness = 1.8,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Width = 14,
            Height = 14,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransform = rotation,
            RenderTransformOrigin = new Point(0.5, 0.5),
            Visibility = Visibility.Collapsed
        };
        activity.IsVisibleChanged += (_, _) =>
        {
            var animation = activity.IsVisible && SystemParameters.ClientAreaAnimation
                ? new DoubleAnimation(0, 360, SessionTrayManager.FrameInterval * SessionTrayIconRenderer.FrameCount)
                {
                    RepeatBehavior = RepeatBehavior.Forever
                }
                : null;
            rotation.BeginAnimation(RotateTransform.AngleProperty, animation);
        };
        return activity;
    }

    private void RefreshIcons()
    {
        if (_icons.Refresh())
            Render();
    }

    private string? ChooseIconFolder()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = IconFolderLabel.Text };
        if (System.IO.Directory.Exists(_icons.Folder))
            dialog.InitialDirectory = _icons.Folder;
        return dialog.ShowDialog(this) == true ? dialog.FolderName : null;
    }

    private void SetIconFolder(string? folder)
    {
        _settings.CustomIconFolder = folder;
        ApplySettings(_settings);
        Render();
        SettingsChanged?.Invoke(_settings);
    }

    private void OnSelectIconFolder(object sender, RoutedEventArgs e)
    {
        if (ChooseIconFolder() is { } folder)
            SetIconFolder(folder);
    }

    private void OnResetIconFolder(object sender, RoutedEventArgs e) => SetIconFolder(null);

    private void OnImportIcon(object sender, RoutedEventArgs e)
    {
        var provider = ImportProvider.SelectedIndex == 0 ? AiProvider.Codex : AiProvider.Antigravity;
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "EXE (*.exe)|*.exe", Title = ImportIconButton.Content.ToString() };
        if (dialog.ShowDialog(this) != true) return;
        var folder = _settings.CustomIconFolder;
        if (!System.IO.Directory.Exists(folder))
            folder = ChooseIconFolder();
        if (folder == null) return;

        var path = System.IO.Path.Combine(folder, SessionIconLibrary.ProviderName(provider) + ".png");
        var overwrite = System.IO.File.Exists(path);
        if (overwrite && MessageBox.Show(this, (Polish ? "Zastąpić ikonę?" : "Replace icon?") + "\n" + path,
            Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        try
        {
            _icons.Import(dialog.FileName, folder, provider, overwrite);
            SetIconFolder(folder);
        }
        catch (Exception error) when (error is System.IO.IOException or System.IO.InvalidDataException
            or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Runtime.InteropServices.COMException)
        {
            var message = error is System.IO.InvalidDataException
                ? (Polish ? "Nie znaleziono ikony w zasobach EXE." : "No icon resource found in this EXE.")
                : error.Message;
            if (provider == AiProvider.Codex && error is System.IO.InvalidDataException)
                message += Polish ? " Wybierz ChatGPT.exe." : " Try ChatGPT.exe.";
            MessageBox.Show(this, message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnBackdropClick(object sender, RoutedEventArgs e)
    {
        _settings.ShowSessionModelBackground = ModelBackdropCheck.IsChecked == true;
        UpdateBackdrops();
        SettingsChanged?.Invoke(_settings);
    }

    private void OnBackdropOpacityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingSettings) return;
        _settings.SessionModelOpacity = (int)Math.Round(e.NewValue);
        UpdateBackdrops();
        _saveBackdrop.Stop();
        _saveBackdrop.Start();
    }

    private void UpdateBackdrops()
    {
        BackdropPercent.Text = $"{_settings.SessionModelOpacity}%";
        foreach (var row in _rows)
            UpdateBadge(row);
    }

    private void UpdateBadge(SessionRow row)
    {
        if (row.Log is null) return;
        row.Badge.Update(row.Log, _settings, _icons, Polish);
        row.ProviderIcon.Source = _icons.Provider(row.Key.Provider);
        var provider = SessionPopupText.Provider(row.Key.Provider, compact: true);
        AutomationProperties.SetName(row.ProviderIcon, provider);
        row.Header.Tag = row.Badge.Backdrop;
    }

    private void RenderHeader(SessionRow row, ConversationSession session)
    {
        row.Activity.Visibility = session.IsRunning ? Visibility.Visible : Visibility.Collapsed;
        row.CacheStatus.Visibility = session.IsRunning ? Visibility.Collapsed : Visibility.Visible;
        row.CacheStatus.Text = session.IsWaitingForToolResult ? _strings.SessionWaiting :
            !session.CacheTtl.HasValue ? "" : PhaseLabel(session.CacheWarmth, SessionTrayState.CacheTimer(session));
        row.CacheStatus.Foreground = session.IsWaitingForToolResult ? Muted : WarmthColor(session.CacheWarmth);
        var status = SessionTrayState.Status(session, _strings);
        var exhausted = session.Provider == AiProvider.Antigravity && _quota is { } quota &&
            QuotaCapacityCalibrator.IsFamilyExhausted(quota, QuotaCapacityCalibrator.IsClaude(session.Log.CurrentModel));
        var prepaid = session.PrepaidCredits;
        var cost = session.Cost;
        if (!prepaid.HasUsage && exhausted && _quota is { UseAiCreditsEnabled: true, RemainingCredits: > 0 } reading)
        {
            var creditWeight = session.Log.Turns.Where(turn => turn.TimestampUtc > reading.TimestampUtc &&
                    QuotaCapacityCalibrator.IsFamilyExhausted(reading, QuotaCapacityCalibrator.IsClaude(turn.Model)))
                .Sum(turn => session.Weight(turn));
            var capacity = SessionPopupState.Capacity(_snapshot, session.Provider);
            prepaid = new PrepaidCreditCost(capacity.EstimateCredits(creditWeight), CreditWeight: creditWeight);
            if (prepaid.HasUsage)
            {
                var prepaidQuota = capacity.Estimate(creditWeight);
                cost = new QuotaCost(Math.Max(0, cost.FiveHourPercent - prepaidQuota.FiveHourPercent),
                    Math.Max(0, cost.WeeklyPercent - prepaidQuota.WeeklyPercent));
            }
        }

        var windows = SessionPopupText.CostWindows(Windows(session.Provider), session.QuotaWeights, cost, prepaid);
        row.Cost.Text = SessionPopupText.CostSummary(cost, prepaid, _strings, windows, "~", prepaidFirst: exhausted);
        row.Cost.ToolTip = prepaid.HasUsage
            ? SessionPopupText.Tooltip(SessionPopupText.PrepaidTooltip(prepaid, _strings))
            : null;
        row.Cost.Visibility = row.Cost.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        row.ContextLabel = SessionTrayState.FormatContext(session.ContextTokens);
        var polish = _strings.NumberLocale == "pl-PL";
        row.Context.Foreground = ContextColor(session.ContextTokens);
        var level = SessionTrayState.ContextLevel(session);
        var culture = System.Globalization.CultureInfo.GetCultureInfo(_strings.NumberLocale);
        var estimate = level.Estimated ? (polish ? " (szacunek)" : " (estimate)") : "";
        row.ContextDetails = string.Create(culture,
            $"{session.ContextTokens:N0} / {level.Window:N0} · {level.Percent}%{estimate}");
        UpdateContextLabel(row);
        var relation = session.Log.IsSubagent ? (polish ? "Podagent" : "Subagent") :
            session.Log.ParentSessionId is not null ? (polish ? "Odgałęzienie" : "Fork") : null;
        row.RelationIcon.Data = session.Log.IsSubagent ? SubagentIcon : ForkIcon;
        row.RelationIcon.Visibility = relation is null ? Visibility.Collapsed : Visibility.Visible;
        var identity = SessionPopupText.Provider(session.Provider) + (relation is null ? "" : $" · {relation}");
        row.Log = session.Log;
        UpdateBadge(row);
        var model = row.Badge.Description;
        row.Name.Text = session.Title;
        AutomationProperties.SetName(row.Header, $"{identity} · " +
            $"{row.Name.Text} · {model} · {status} · {row.ContextDetails} · {row.Cost.Text}");
    }

    private static void UpdateContextLabel(SessionRow row) =>
        row.Context.Text = row.Header.IsMouseOver || row.Header.IsKeyboardFocusWithin
            ? row.ContextDetails : row.ContextLabel;

    internal static System.Windows.Media.Brush WarmthColor(CacheWarmthState warmth) =>
        warmth switch
        {
            CacheWarmthState.Hot => Hot,
            CacheWarmthState.Warm => Cache,
            CacheWarmthState.Cooling => Brushes.White,
            _ => Cold
        };

    internal static string PhaseLabel(CacheWarmthState state, string timer) => state switch
    {
        CacheWarmthState.Cooling => "❆ " + timer,
        CacheWarmthState.Cold => "❄",
        _ => timer
    };

    private static readonly SolidColorBrush LargeContext = SessionChartDrawing.Brush(251, 113, 133);

    internal static SolidColorBrush ContextColor(long tokens) => tokens switch
    {
        >= SessionAnalysisRules.HeavyContextThreshold => LargeContext,
        >= SessionAnalysisRules.HeavyContextThreshold * 4 / 5 => Fresh,
        _ => Output
    };

    internal void FocusSession(AiProvider provider, string sessionId)
    {
        if (_provider is not null && _provider != provider)
        {
            _provider = null;
            _waste = null;
        }

        var targetKey = new SessionKey(provider, sessionId);
        var foreground = SessionPopupState.ForegroundSession(_snapshot, _foregroundChat);
        var visibleInPeriod = SessionPopupState.Sessions(_snapshot, _providers, _provider, _period, foreground)
            .Any(entry => SessionKey.From(entry.Session) == targetKey);
        if (!visibleInPeriod && _period != SessionWindow.Last24Hours)
        {
            _period = SessionWindow.Last24Hours;
        }

        _selection.Select(targetKey);
        RebuildFilters();
        Render();
    }

    internal void SetPinned(bool pinned)
    {
        if (IsPinned == pinned)
        {
            return;
        }

        IsPinned = pinned;
        PinButton.Background = pinned ? Selected : Chip;
        PinChanged?.Invoke(pinned);
    }

    private void OnHeaderMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed)
        {
            return;
        }

        MovePopup();
    }

    private void MovePopup()
    {
        if (PopupPresentation.IsActive(this))
            return;

        SetPinned(true);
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
            // The mouse button can be released before DragMove starts.
        }
    }

    private void OnPinClick(object sender, RoutedEventArgs e)
    {
        SetPinned(!IsPinned);
        if (IsPinned)
        {
            PositionPinned?.Invoke();
        }
    }
    private void OnRefreshClick(object sender, RoutedEventArgs e) => RefreshRequested?.Invoke();
    private void OnFiltersClick(object sender, RoutedEventArgs e) => SetFiltersVisible(Filters.Visibility != Visibility.Visible);

    private void OnSettingsClick(object sender, RoutedEventArgs e) => SetSettingsVisible(!IsSettingsOpen);

    internal void SetSettingsVisible(bool visible)
    {
        _settingsPane.SetVisible(visible);
        SettingsButton.Background = visible ? Selected : Chip;
    }

    private void OnShowSessionIconChanged(object sender, RoutedEventArgs e)
    {
        if (_updatingSettings) return;
        _settings.ShowSessionMonitorIcon = ShowSessionIconCheck.IsChecked == true;
        SettingsChanged?.Invoke(_settings);
    }

    private void OnSessionStyleChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_updatingSettings && SessionStyleCombo.SelectedValue is string value &&
            Enum.TryParse<SessionIconStyle>(value, out var style))
        {
            _settings.SessionIconStyle = style;
            SettingsChanged?.Invoke(_settings);
        }
    }

    private void OnEnableLiveHudChanged(object sender, RoutedEventArgs e)
    {
        if (_updatingSettings) return;
        _settings.EnableLiveHudNotifications = EnableLiveHudCheck.IsChecked == true;
        SettingsChanged?.Invoke(_settings);
    }

    private void OnHudNoticeChanged(object sender, RoutedEventArgs e)
    {
        if (_updatingSettings) return;
        _settings.ShowPromptCompletedHud = PromptCompletedHudCheck.IsChecked == true;
        _settings.ShowWarmCacheHud = WarmCacheHudCheck.IsChecked == true;
        _settings.ShowExpiringCacheHud = ExpiringCacheHudCheck.IsChecked == true;
        _settings.ShowExpiredCacheHud = ExpiredCacheHudCheck.IsChecked == true;
        _settings.ShowHeavyPromptHud = HeavyPromptHudCheck.IsChecked == true;
        _settings.ShowBackgroundCostHud = BackgroundCostHudCheck.IsChecked == true;
        _settings.ShowToolLoopHudNotifications = ToolLoopHudCheck.IsChecked == true;
        _settings.ShowCacheBustHud = CacheBustHudCheck.IsChecked == true;
        _settings.ShowCacheTtlHudCountdown = CacheTtlHudCheck.IsChecked == true;
        SettingsChanged?.Invoke(_settings);
    }

    private void OnHeavyPromptThresholdLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!_updatingSettings) SaveHeavyPromptThreshold();
    }

    private void OnHeavyPromptThresholdKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            SaveHeavyPromptThreshold();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            FormatHeavyPromptThreshold();
            e.Handled = true;
        }
    }

    private void SaveHeavyPromptThreshold()
    {
        var text = HeavyPromptThresholdInput.Text.Trim();
        const NumberStyles style = NumberStyles.AllowDecimalPoint;
        var culture = CultureInfo.GetCultureInfo(_strings.NumberLocale);
        if ((double.TryParse(text, style, culture, out var value) ||
             double.TryParse(text, style, CultureInfo.InvariantCulture, out value)) &&
            value is >= AppSettings.MinHeavyPromptHudPercent and <= AppSettings.MaxHeavyPromptHudPercent &&
            value != _settings.HeavyPromptHudPercent)
        {
            _settings.HeavyPromptHudPercent = value;
            SettingsChanged?.Invoke(_settings);
        }

        FormatHeavyPromptThreshold();
    }

    private void FormatHeavyPromptThreshold() =>
        HeavyPromptThresholdInput.Text = _settings.HeavyPromptHudPercent.ToString("0.#######", CultureInfo.GetCultureInfo(_strings.NumberLocale));

    private void SetFiltersVisible(bool visible)
    {
        Filters.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        FiltersButton.Background = visible ? Selected : Chip;
    }

    private void BeginManualResize()
    {
        _settingsPane.ResetPositionOffset();
        SetPinned(true);
        ResizeStarted?.Invoke();
    }
    private void OnDetailsClick(object sender, RoutedEventArgs e)
    {
        Diagnostics.Visibility = ShowDiagnostics ? Visibility.Collapsed : Visibility.Visible;
        DetailsButton.Background = ShowDiagnostics ? Selected : Chip;
        if (ShowDiagnostics) BodyScrollViewer.ScrollToTop();
        Render();
    }

    private void OnWasteToggle(object sender, RoutedEventArgs e) => RenderWaste();

    protected override void OnKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape && !e.Handled)
        {
            if (HeaderActionsToggle.IsChecked == true)
            {
                HeaderActionsToggle.IsChecked = false;
                HeaderActionsToggle.Focus();
            }
            else
            {
                Hide();
                SetPinned(false);
            }
            e.Handled = true;
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!_closing)
        {
            e.Cancel = true;
            Hide();
            SetPinned(false);
        }
    }

    internal void CloseForShutdown()
    {
        _closing = true;
        _dashboard?.Close();
        Close();
    }

    private sealed record SessionRow(SessionKey Key, StackPanel Container, StackPanel Branch, ToggleButton Header, Border Body,
        Grid Status, TextBlock CacheStatus, Path Activity, TextBlock Cost, TextBlock Context,
        Image ProviderIcon, Path RelationIcon, TextBlock Name, SessionModelBadge Badge)
    {
        public string ContextLabel { get; set; } = "";
        public string ContextDetails { get; set; } = "";
        public SessionTelemetryLog? Log { get; set; }
        public SessionKey? Parent { get; set; }
        public DateTimeOffset? ActivityUtc { get; set; }
        public SessionDetailsView? Details { get; set; }
    }
}
