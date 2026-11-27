using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;
using AntigravityQuotaTray.Tray;
using static AntigravityQuotaTray.UI.SessionChartDrawing;

namespace AntigravityQuotaTray.UI;

public partial class SessionPopupWindow : Window
{
    private readonly SessionAccordionState _selection = new();
    private readonly WasteBreakdownCalculator _wasteCalculator = new();
    private readonly List<SessionRow> _rows = [];
    private SessionMonitorSnapshot _snapshot = new(DateTimeOffset.UtcNow, [], new Dictionary<AiProvider, QuotaCapacityEstimate>());
    private StringBundle _strings;
    private ProviderAvailability _providers;
    private AiProvider? _provider;
    private SessionWindow _period;
    private WasteWindow _wastePeriod;
    private WasteBreakdown? _waste;
    private DateTimeOffset _nextWasteChange;
    private bool _closing;

    public bool IsPinned { get; private set; }
    public event Action<bool>? PinChanged;
    internal event Action? RefreshRequested;

    public SessionPopupWindow(AppLanguage language)
    {
        _strings = AppStrings.For(language);
        InitializeComponent();
        ApplyLanguage();
        Render();
        SizeChanged += (_, e) =>
        {
            if (e.HeightChanged && IsVisible)
            {
                PopupPlacementHelper.EnsureWithinWorkingArea(this);
            }
        };
    }

    internal void UpdateView(SessionMonitorSnapshot? snapshot, ProviderAvailability providers, StringBundle strings)
    {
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
    }

    private bool HasBothProviders => _providers.Antigravity && _providers.Codex;

    private void ApplyLanguage()
    {
        Title = TitleText.Text = _strings.SessionTitle;
        SetLabel(PinButton, _strings.PinTooltip);
        SetLabel(RefreshButton, _strings.RefreshTooltip);
        DragHeader.ToolTip = _strings.HeaderDragTooltip;
        PoolTitle.Text = _strings.Analytics.StartingPool;
        WasteToggle.Content = _strings.Analytics.Waste;
        foreach (var row in _rows)
        {
            row.Details = null;
        }

        RebuildFilters();
    }

    private static void SetLabel(Button button, string label)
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
            _selection.Reset();
            RebuildFilters();
            Render();
        });
        SetOptions(PeriodFilters, new[]
        {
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
        var current = SessionTrayState.SelectSession(available.Where(session => _provider is null || session.Provider == _provider).ToArray());
        StatusDot.Fill = current is null ? Muted : current.IsRunning ? Cache : WarmthColor(current.CacheWarmth);
        StatusText.Text = current is null ? _strings.SessionNoData :
            $"{SessionTrayState.Status(current, _strings)} · {SessionPopupText.Model(current.Provider, current.Log.CurrentModel, _strings)}";
        StatusText.ToolTip = StatusText.Text;
        ProviderFilters.Visibility = HasBothProviders ? Visibility.Visible : Visibility.Collapsed;

        RenderPool(available, current);
        RenderWaste();

        var sessions = SessionPopupState.Sessions(_snapshot, _providers, _provider, _period);
        var usage = SessionPopupState.Usage(_snapshot, _providers, _provider, _period);
        UsageText.Text = string.Join("\n", usage.Select(entry =>
            (HasBothProviders && _provider is null ? SessionPopupText.Provider(entry.Provider, compact: true) + " · " : "") +
            $"{SessionPopupText.Number(entry.Tokens.Total, _strings)} tok · {SessionPopupText.Cost(entry.Cost, _strings)}"));
        UsageText.Visibility = usage.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Text = sessions.Count == 0 ? _strings.Analytics.NoRecent :
            sessions.All(session => session.LastActivityUtc < SessionAnalysisRules.Cutoff(_snapshot.TimestampUtc, _period)) ? _strings.Analytics.RecentFallback : "";
        EmptyText.Visibility = EmptyText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        RenderAccordion(sessions);
    }

    private void RenderPool(IReadOnlyList<ConversationSession> available, ConversationSession? current)
    {
        var active = _provider ?? current?.Provider ?? Enum.GetValues<AiProvider>()
            .Where(provider => SessionPopupState.Includes(_providers, provider)).Select(provider => (AiProvider?)provider).FirstOrDefault();
        PoolCard.Visibility = active.HasValue ? Visibility.Visible : Visibility.Collapsed;
        if (active is not { } key)
        {
            return;
        }

        var capacity = SessionPopupState.Capacity(_snapshot, key);
        var labels = _strings.Analytics;
        var culture = SessionPopupText.Culture(_strings);
        PoolText.Text = $"{SessionPopupText.Provider(key)} · 100% 5h ≈ {capacity.Estimated5hPoolWeightedTokens.ToString("N0", culture)}\n" +
            $"100% {labels.Weekly} ≈ {capacity.EstimatedWeeklyPoolWeightedTokens.ToString("N0", culture)} {labels.WeightedTokens}";
        var models = available.Where(session => session.Provider == key).Select(session => session.Log.CurrentModel)
            .Where(model => !string.IsNullOrWhiteSpace(model)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (models.Length == 0)
        {
            models = key == AiProvider.Codex ? [null, "GPT mini"] : [null, "Gemini Flash", "Claude Opus"];
        }

        var lines = models.Select(model =>
        {
            var name = model is null ? labels.DefaultModel : SessionPopupText.Model(key, model, _strings);
            return $"{name} · {SessionPopupText.Cost(capacity.Estimate(QuotaCapacityEstimate.WeightTokens(key, new(100_000, 0, 0), model)), _strings)}";
        }).Distinct();
        PoolCard.ToolTip = labels.Reference + "\n" + string.Join("\n", lines);
    }

    private void RenderWaste()
    {
        if (WasteToggle.IsChecked != true)
        {
            return;
        }

        if (_waste is null || _snapshot.TimestampUtc >= _nextWasteChange)
        {
            var logs = _snapshot.Sessions.Where(session => SessionPopupState.Includes(_providers, session.Provider))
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

        WasteChart.Update(_waste, HasBothProviders, _strings);
    }

    private void RenderAccordion(IReadOnlyList<ConversationSession> sessions)
    {
        var uniqueSessions = sessions.DistinctBy(SessionKey.From).ToArray();
        if (!_rows.Select(row => row.Key).SequenceEqual(uniqueSessions.Select(SessionKey.From)))
        {
            var existing = new Dictionary<SessionKey, SessionRow>(_rows.Count);
            foreach (var row in _rows)
            {
                existing.TryAdd(row.Key, row);
            }

            _rows.Clear();
            Accordion.Children.Clear();
            foreach (var session in uniqueSessions)
            {
                var key = SessionKey.From(session);
                var row = existing.GetValueOrDefault(key) ?? CreateRow(key);
                _rows.Add(row);
                Accordion.Children.Add(row.Container);
            }
        }

        var selected = _selection.Update(uniqueSessions);
        for (var i = 0; i < uniqueSessions.Length; i++)
        {
            var session = uniqueSessions[i];
            var row = _rows[i];
            RenderHeader(row, session);
            row.Header.IsChecked = row.Key == selected;
            if (row.Key == selected)
            {
                row.Details ??= new SessionDetailsView();
                row.Details.Update(session, SessionPopupState.Capacity(_snapshot, session.Provider), _strings);
                row.Body.Child = row.Details;
                row.Body.Visibility = Visibility.Visible;
            }
            else
            {
                row.Body.Visibility = Visibility.Collapsed;
            }
        }
    }

    private SessionRow CreateRow(SessionKey key)
    {
        var header = new ToggleButton { Style = (Style)FindResource("ProviderHeaderStyle") };
        var body = new Border { Background = Card, Padding = new Thickness(8), Margin = new Thickness(0, 0, 0, 7), CornerRadius = new CornerRadius(6) };
        var container = new StackPanel();
        container.Children.Add(header);
        container.Children.Add(body);
        var status = new TextBlock { Margin = new Thickness(0, 0, 5, 0), FontSize = 11 };
        var cost = new TextBlock { Margin = new Thickness(5, 0, 4, 0), Foreground = Fresh, FontSize = 11 };
        var context = new TextBlock { FontSize = 10, Foreground = Output };
        var pill = new Border
        {
            Child = context, Background = Card, Padding = new Thickness(4, 1, 4, 1),
            CornerRadius = new CornerRadius(4)
        };
        var provider = new TextBlock { FontSize = 10, Foreground = Output, Margin = new Thickness(0, 0, 4, 0) };
        var badge = new Border
        {
            Child = provider, Background = Card, Padding = new Thickness(4, 1, 0, 1),
            Margin = new Thickness(0, 0, 5, 0), CornerRadius = new CornerRadius(4)
        };
        var model = new TextBlock
        {
            FontSize = 10, Foreground = Muted, TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 82, Margin = new Thickness(5, 0, 5, 0)
        };
        var name = new TextBlock { FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis };
        DockPanel.SetDock(model, Dock.Right);
        DockPanel.SetDock(pill, Dock.Right);
        DockPanel.SetDock(cost, Dock.Right);
        var line = new DockPanel();
        line.Children.Add(status);
        line.Children.Add(cost);
        line.Children.Add(pill);
        line.Children.Add(model);
        line.Children.Add(badge);
        line.Children.Add(name);
        header.Content = line;
        header.Click += (_, _) =>
        {
            _selection.Toggle(key);
            RenderAccordion(SessionPopupState.Sessions(_snapshot, _providers, _provider, _period));
        };
        return new SessionRow(key, container, header, body, status, cost, context, badge, provider, model, name);
    }

    private void RenderHeader(SessionRow row, ConversationSession session)
    {
        var ttl = session.CacheTtl.GetValueOrDefault();
        row.Status.Text = session.IsRunning ? "⚡" : ttl > TimeSpan.Zero
            ? $"🔥 {(int)ttl.TotalMinutes}:{ttl.Seconds:00}" : "❄";
        row.Status.Foreground = session.IsRunning ? Cache : WarmthColor(session.CacheWarmth);
        var status = SessionTrayState.Status(session, _strings);
        row.Status.ToolTip = status;
        row.Cost.Text = "~" + SessionPopupText.FiveHour(session.Cost.FiveHourPercent, _strings);
        row.Context.Text = SessionTrayState.FormatContext(session.ContextTokens);
        row.Provider.Text = SessionPopupText.Provider(session.Provider, compact: true);
        row.Badge.Visibility = HasBothProviders && _provider is null ? Visibility.Visible : Visibility.Collapsed;
        var model = SessionPopupText.Model(session.Provider, session.Log.CurrentModel, _strings);
        row.Model.Text = model;
        row.Name.Text = session.Title;
        row.Header.ToolTip = $"{row.Name.Text} · {model}\n{status} · {SessionPopupText.Cost(session.Cost, _strings)}";
        AutomationProperties.SetName(row.Header, (row.Badge.Visibility == Visibility.Visible ? row.Provider.Text + " · " : "") +
            $"{row.Name.Text} · {model} · {status} · {row.Context.Text} · {row.Cost.Text}");
    }

    internal static System.Windows.Media.Brush WarmthColor(CacheWarmthState warmth) =>
        warmth == CacheWarmthState.Cold ? Cold : warmth == CacheWarmthState.Cooling ? Fresh : Hot;

    internal void FocusSession(AiProvider provider, string sessionId)
    {
        if (_provider is not null && _provider != provider)
        {
            _provider = null;
        }

        var targetKey = new SessionKey(provider, sessionId);
        var visibleInPeriod = SessionPopupState.Sessions(_snapshot, _providers, _provider, _period)
            .Any(s => SessionKey.From(s) == targetKey);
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
        SetPinned(true);
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
            PopupPlacementHelper.EnsureWithinWorkingArea(this);
        }
    }

    private void OnPinClick(object sender, RoutedEventArgs e) => SetPinned(!IsPinned);
    private void OnRefreshClick(object sender, RoutedEventArgs e) => RefreshRequested?.Invoke();
    private void OnWasteToggle(object sender, RoutedEventArgs e) => RenderWaste();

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
        Close();
    }

    private sealed record SessionRow(SessionKey Key, StackPanel Container, ToggleButton Header, Border Body,
        TextBlock Status, TextBlock Cost, TextBlock Context, Border Badge, TextBlock Provider, TextBlock Model, TextBlock Name)
    {
        public SessionDetailsView? Details { get; set; }
    }
}
