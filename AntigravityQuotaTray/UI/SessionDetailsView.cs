using System.Windows;
using System.Windows.Controls;
using Popup = System.Windows.Controls.Primitives.Popup;
using PlacementMode = System.Windows.Controls.Primitives.PlacementMode;
using System.Windows.Input;
using System.Windows.Media;
using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;
using static AntigravityQuotaTray.UI.SessionChartDrawing;

namespace AntigravityQuotaTray.UI;

internal sealed class SessionDetailsView : StackPanel
{
    private readonly SessionTimelineChartControl _timeline = new();
    private readonly TextBlock _timelineReadout = new() { FontSize = 10.5, TextWrapping = TextWrapping.Wrap };
    private readonly Popup _timelinePopup;
    private readonly Button _requests = new();
    private readonly Button _stream = new();
    private readonly StackPanel _receipts = new();
    internal enum ViewMode { Requests, Activity, Chat }
    internal ViewMode Mode { get; private set; }
    private readonly Button _chat = new();
    private const int PageSize = 60;
    private int _visibleCount = PageSize;
    private readonly StackPanel _coach = new();
    private readonly SessionCostAdvisor _advisor = new();
    private readonly HashSet<int> _expandedPrompts = [];
    private readonly HashSet<SessionActivity> _expandedEvents = [];
    private string? _expandedSessionId;
    private ConversationSession? _previous;
    private QuotaCapacityEstimate? _capacity;
    private StringBundle? _strings;
    private QuotaWindows _windows;
    private readonly TextBlock _totals = Caption("");

    public SessionDetailsView()
    {
        _timelinePopup = new Popup
        {
            PlacementTarget = _timeline,
            Placement = PlacementMode.Bottom,
            AllowsTransparency = true,
            IsHitTestVisible = false,
            VerticalOffset = 2,
            Child = new Border
            {
                Background = SessionChartDrawing.Brush(27, 44, 63),
                BorderBrush = SessionChartDrawing.Brush(105, 167, 211),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(8, 6, 8, 6),
                Child = _timelineReadout
            }
        };
        _timelinePopup.SetBinding(WidthProperty, new System.Windows.Data.Binding(nameof(ActualWidth)) { Source = _timeline });
        _timeline.HoveredTextChanged += UpdateTimelineReadout;
        _timeline.MouseEnter += (_, _) => UpdateTimelineReadout(_timeline.HoveredText);
        _timeline.MouseLeave += (_, _) => _timelinePopup.IsOpen = false;
        _timeline.IsVisibleChanged += (_, _) =>
        {
            if (!_timeline.IsVisible) _timelinePopup.IsOpen = false;
        };
        // Use the existing space between the first and last turn numbers.
        var chart = new Grid();
        chart.Children.Add(_timeline);
        var modes = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom, Height = 19
        };
        chart.Children.Add(modes);
        foreach (var button in new[] { _requests, _stream, _chat })
        {
            button.SetResourceReference(StyleProperty, "ActionButtonStyle");
            button.Padding = new Thickness(7, 0, 7, 0);
            button.BorderThickness = new Thickness(0);
            button.Margin = new Thickness(1, 0, 1, 0);
            button.Click += (_, _) => SetMode(button == _chat ? ViewMode.Chat : button == _stream ? ViewMode.Activity : ViewMode.Requests);
            modes.Children.Add(button);
        }
        foreach (var child in new UIElement[] { chart, _timelinePopup, _receipts, _totals, _coach })
        {
            Children.Add(child);
        }
    }

    public void Update(ConversationSession session, QuotaCapacityEstimate capacity, StringBundle strings,
        QuotaWindows windows = QuotaWindows.Both, bool showDiagnostics = false)
    {
        var previous = _previous;
        var dataChanged = !ReferenceEquals(previous?.Log, session.Log) || !ReferenceEquals(previous?.Receipts, session.Receipts) ||
            previous?.Tokens != session.Tokens || previous?.Cost != session.Cost || previous?.PrepaidCredits != session.PrepaidCredits ||
            _capacity != capacity || _strings != strings || _windows != windows;
        var adviceChanged = dataChanged || previous?.RunState != session.RunState || previous?.CacheWarmth != session.CacheWarmth ||
            previous?.CacheTtl.HasValue != session.CacheTtl.HasValue;
        var labels = strings.Analytics;
        if (!string.Equals(_expandedSessionId, session.Id, StringComparison.Ordinal))
        {
            _expandedSessionId = session.Id;
            _expandedPrompts.Clear();
            _expandedEvents.Clear();
            _visibleCount = PageSize;
        }

        _totals.Visibility = _coach.Visibility = showDiagnostics ? Visibility.Visible : Visibility.Collapsed;
        if (dataChanged)
        {
            _totals.Text = $"{labels.Fresh} {SessionPopupText.Number(session.Tokens.Fresh, strings)} · " +
                $"{labels.Cache} {SessionPopupText.Number(session.Tokens.Cache, strings)} · " +
                $"{labels.Output} {SessionPopupText.Number(session.Tokens.Out, strings)} · " +
                $"{labels.Total} {SessionPopupText.Number(session.Tokens.Total, strings)}";
            _timeline.Update(session, capacity, strings, windows);
        }
        if (showDiagnostics && (adviceChanged || _coach.Children.Count == 0))
        {
            RenderAdvice(session, capacity, strings, windows);
        }

        if (!showDiagnostics)
        {
            _coach.Children.Clear();
        }

        _previous = session;
        _capacity = capacity;
        _strings = strings;
        _windows = windows;
        if (dataChanged)
        {
            RenderMode();
            UpdateTimelineReadout(_timeline.HoveredText);
        }
    }

    private void UpdateTimelineReadout(string? text)
    {
        if (!_timeline.IsVisible || (text is null && (!_timeline.IsMouseOver || _previous?.Turns.Count is not > 0)))
        {
            _timelinePopup.IsOpen = false;
            return;
        }

        _timelineReadout.Foreground = text is null ? Muted : Text;
        _timelineReadout.Text = text ?? (_strings?.NumberLocale == "pl-PL"
            ? "Najedź na słupek po szczegóły kroku · kliknij wykres, aby zmienić widok"
            : "Hover a bar for turn details · click chart to switch view");
        _timelinePopup.IsOpen = true;
    }

    internal void SetMode(ViewMode mode)
    {
        if (Mode == mode) return;
        Mode = mode;
        _visibleCount = PageSize;
        RenderMode();
    }

    private void RenderMode()
    {
        if (_previous is not { } session || _strings is not { } strings) return;
        _requests.Content = Heading(strings.NumberLocale == "pl-PL" ? "Pytania" : "Requests");
        System.Windows.Automation.AutomationProperties.SetName(_requests, strings.Analytics.Requests);
        _stream.Content = Heading(strings.NumberLocale == "pl-PL" ? "Strumień" : "Activity");
        _chat.Content = Heading(strings.NumberLocale == "pl-PL" ? "Czat" : "Chat");
        void SelectMode(Button button, ViewMode mode)
        {
            button.IsEnabled = Mode != mode;
            button.Background = Mode == mode ? Selected : Chip;
        }
        SelectMode(_requests, ViewMode.Requests);
        SelectMode(_stream, ViewMode.Activity);
        SelectMode(_chat, ViewMode.Chat);
        _receipts.Children.Clear();
        if (Mode == ViewMode.Chat)
            RenderActivity(session.Log.Activity.Where(item => item.IsChat).ToArray(), strings);
        else if (Mode == ViewMode.Activity)
            RenderActivity(session.Log.Activity, strings);
        else
            RenderReceipts(session, strings, _windows);
    }

    private void RenderActivity(IReadOnlyList<SessionActivity> activity, StringBundle strings)
    {
        var pl = strings.NumberLocale == "pl-PL";
        if (activity.Count == 0)
            _receipts.Children.Add(Caption(pl ? "Brak zarejestrowanych zdarzeń" : "No recorded events"));

        if (Mode == ViewMode.Activity) _expandedEvents.IntersectWith(activity);
        var count = Math.Min(activity.Count, _visibleCount);
        for (var index = 0; index < count; index++)
        {
            var item = activity[index];
            var (label, color) = item.Kind switch
            {
                ActivityKind.Prompt => (pl ? "Ty" : "You", Fresh),
                ActivityKind.Answer => (pl ? "Odpowiedź" : "Answer", Output),
                ActivityKind.Progress => (pl ? "Postęp" : "Progress", Cold),
                ActivityKind.Plan => (pl ? "Plan pracy" : "Plan", Cold),
                ActivityKind.Thinking => (pl ? "Rozumowanie" : "Reasoning", Palette[1]),
                ActivityKind.Tool => (pl ? "Wywołanie" : "Call", Cold),
                ActivityKind.Result => (pl ? "Wynik" : "Result", Cache),
                ActivityKind.Usage => (pl ? "Tokeny" : "Tokens", Muted),
                ActivityKind.Compact => (pl ? "Kompresja kontekstu" : "Context compacted", Hot),
                ActivityKind.Completed => (pl ? "Zakończono" : "Completed", Cache),
                ActivityKind.Aborted => (pl ? "Przerwano" : "Interrupted", Hot),
                _ => (pl ? "Asystent" : "Assistant", Output)
            };
            var row = new DockPanel { Margin = new Thickness(0, 3, 0, 4) };
            var time = Caption(item.Time.ToLocalTime().ToString("HH:mm:ss"));
            time.FontFamily = new FontFamily("Consolas");
            time.Width = 59;
            time.Margin = new Thickness(0, 2, 0, 0);
            row.Children.Add(time);
            var body = new StackPanel();
            var line = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 11, Foreground = Text };
            line.Inlines.Add(new System.Windows.Documents.Run(label) { Foreground = color, FontWeight = FontWeights.SemiBold });
            var conversation = item.IsChat || item.Kind == ActivityKind.Plan;
            if (conversation)
                line.Inlines.Add(new System.Windows.Documents.Run(item.Time.ToLocalTime().ToString("   dd.MM")) { Foreground = Muted });
            else if (item.Detail is { } detail)
                line.Inlines.Add("   " + detail);
            if (item.Duration is { } duration)
                line.Inlines.Add(new System.Windows.Documents.Run(duration.TotalSeconds < 1
                    ? $"   {duration.TotalMilliseconds:F0} ms" : $"   {duration.TotalSeconds:F2} s") { Foreground = Muted });
            body.Children.Add(line);
            if (conversation && item.Detail is { } text)
            {
                if (item.Kind == ActivityKind.Plan)
                    text = string.Join("\n", text.Split('\n').Select(step => FormatStep(step, pl)));
                var message = Caption(text, Text);
                message.FontSize = Mode == ViewMode.Chat ? 12.5 : 12;
                message.Margin = new Thickness(0, 2, 0, 4);
                body.Children.Add(message);
            }
            if (item.Kind == ActivityKind.Usage)
            {
                var t = item.Tokens;
                string N(long count) => SessionPopupText.Number(count, strings);
                var metrics = Caption($"IN {N(t.Fresh)}   CACHE {N(t.Cache)}   OUT {N(t.Out)}" +
                    (t.Reasoning > 0 ? $"   THINK {N(t.Reasoning)}" : ""));
                metrics.FontFamily = new FontFamily("Consolas");
                body.Children.Add(metrics);
            }
            if (item.Kind == ActivityKind.Thinking)
            {
                var info = new List<string> { item.Time.ToLocalTime().ToString("G", SessionPopupText.Culture(strings)) };
                if (item.Detail is { } model) info.Add($"Model  {model}");
                if (item.Preview is { } effort) info.Add((pl ? "Wysiłek  " : "Effort  ") + effort);
                if (index > 0)
                {
                    var gap = activity[index - 1].Time - item.Time;
                    info.Add((pl ? "Do kolejnego zdarzenia  " : "Until next event  ") + $"{gap.TotalSeconds:N2} s");
                }
                AddDisclosure(body, item, string.Join("\n", info));
            }
            else if (item.Preview is { } preview)
            {
                AddDisclosure(body, item, preview);
            }
            row.Children.Add(new Border { BorderBrush = color, BorderThickness = new Thickness(2, 0, 0, 0),
                Padding = new Thickness(8, 0, 0, 0), Child = body });
            _receipts.Children.Add(row);
        }
        if (count < activity.Count)
        {
            var more = new Button
            {
                Content = Heading((pl ? "Pokaż starsze" : "Show older") + $"  ·  {activity.Count - count}"),
                Background = Chip, Margin = new Thickness(0, 5, 0, 5)
            };
            more.SetResourceReference(StyleProperty, "ActionButtonStyle");
            more.Click += (_, _) =>
            {
                _visibleCount += PageSize;
                RenderMode();
            };
            _receipts.Children.Add(more);
        }
    }

    private static string FormatStep(string step, bool pl)
    {
        var parts = step.Split(" · ", 2);
        if (parts.Length < 2) return step;
        var state = parts[0] switch
        {
            "done" => pl ? "Gotowe" : "Done",
            "in_progress" => pl ? "W toku" : "In progress",
            "pending" => pl ? "Do zrobienia" : "Pending",
            _ => parts[0]
        };
        return $"{state} · {parts[1]}";
    }

    private void AddDisclosure(StackPanel body, SessionActivity item, string preview)
    {
        var line = (TextBlock)body.Children[0];
        var details = Caption(preview, Text);
        details.FontFamily = new FontFamily("Consolas");
        var panel = Box(details);
        panel.Margin = new Thickness(0, 4, 0, 0);
        var arrow = new System.Windows.Documents.Run { Foreground = Muted };
        line.Inlines.Add(arrow);
        body.Children.Clear();
        var toggle = new Button
        {
            Content = line, Padding = new Thickness(0), BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Left, Background = Brushes.Transparent
        };
        toggle.SetResourceReference(StyleProperty, "ActionButtonStyle");
        body.Children.Add(toggle);
        body.Children.Add(panel);
        void SetOpen(bool open)
        {
            panel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            arrow.Text = open ? "  ▾" : "  ▸";
        }
        SetOpen(_expandedEvents.Contains(item));
        toggle.Click += (_, _) =>
        {
            var open = _expandedEvents.Add(item);
            if (!open) _expandedEvents.Remove(item);
            SetOpen(open);
        };
    }

    private void RenderReceipts(ConversationSession session, StringBundle strings, QuotaWindows windows)
    {
        var labels = strings.Analytics;
        if (session.Receipts.Count == 0)
        {
            _receipts.Children.Add(Caption(labels.NoRequests));
        }

        var turnsByPrompt = session.Turns.Where(turn => turn.PromptIndex.HasValue)
            .GroupBy(turn => turn.PromptIndex!.Value)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<SessionTurn>)group.ToArray());

        foreach (var receipt in session.Receipts.OrderByDescending(r => r.Prompt.StartedUtc).ThenByDescending(r => r.Prompt.Index))
        {
            var promptIndex = receipt.Prompt.Index;
            var turns = turnsByPrompt.GetValueOrDefault(promptIndex);
            _receipts.Children.Add(RenderReceipt(receipt, strings, windows, turns,
                _expandedPrompts.Contains(promptIndex), isExpanded =>
                {
                    if (isExpanded) _expandedPrompts.Add(promptIndex);
                    else _expandedPrompts.Remove(promptIndex);
                }));
        }
    }

    internal static Border RenderReceipt(UserPromptReceipt receipt, StringBundle strings,
        QuotaWindows windows = QuotaWindows.Both, IReadOnlyList<SessionTurn>? turns = null,
        bool expanded = false, Action<bool>? onToggle = null)
    {
        var labels = strings.Analytics;
        var polish = strings.NumberLocale == "pl-PL";
        var body = new StackPanel();
        var summary = new DockPanel();
        var hasQuotaWindows = windows != QuotaWindows.None;
        var hasPrepaid = receipt.PrepaidCredits.HasUsage;
        windows = SessionPopupText.CostWindows(windows, receipt.QuotaWeights, receipt.Cost, receipt.PrepaidCredits);
        var showsQuota = windows != QuotaWindows.None;
        var primary = windows.HasFlag(QuotaWindows.FiveHour) ? QuotaWindows.FiveHour : QuotaWindows.Weekly;
        var coverage = primary == QuotaWindows.FiveHour ? receipt.ObservedFiveHourWeight : receipt.ObservedWeeklyWeight;
        var quotaWeight = Math.Max(0, receipt.WeightedTokens - receipt.PrepaidCredits.CreditWeight);
        var mainObserved = coverage > 0 && coverage >= SessionPopupText.Weight(receipt.QuotaWeights, primary, quotaWeight) - 1e-8;
        var cost = Heading(hasPrepaid || showsQuota
            ? SessionPopupText.CostSummary(receipt.Cost, receipt.PrepaidCredits, strings, windows, mainObserved ? "" : "~")
            : $"{SessionPopupText.CompactTokens(receipt.Tokens.Total, strings)} tok");
        cost.Foreground = hasPrepaid || showsQuota ? Fresh : Muted;
        if (hasPrepaid)
        {
            cost.ToolTip = SessionPopupText.Tooltip(SessionPopupText.PrepaidTooltip(receipt.PrepaidCredits, strings));
        }
        cost.Margin = new Thickness(7, 0, 0, 0);
        DockPanel.SetDock(cost, Dock.Right);
        summary.Children.Add(cost);
        var prompt = Heading(SessionPopupText.Prompt(receipt.Prompt, strings));
        prompt.TextTrimming = TextTrimming.CharacterEllipsis;
        summary.Children.Add(prompt);
        body.Children.Add(summary);

        var started = receipt.Prompt.StartedUtc.ToLocalTime();
        var culture = SessionPopupText.Culture(strings);
        var subtitleRow = new DockPanel();
        var chevron = Caption(expanded ? "▾" : "▸");
        chevron.Margin = new Thickness(6, 0, 0, 0);
        DockPanel.SetDock(chevron, Dock.Right);
        subtitleRow.Children.Add(chevron);
        subtitleRow.Children.Add(Caption($"{started.ToString("HH:mm", culture)} · " +
            SessionPopupText.Format(strings, labels.Steps, receipt.StepCount)));
        body.Children.Add(subtitleRow);

        if (receipt.Tags.Count > 0)
        {
            var tags = new WrapPanel { Margin = new Thickness(0, 3, 0, 0) };
            foreach (var tag in receipt.Tags.Where(tag => tag != PromptCostTag.HeavyPrompt || windows.HasFlag(QuotaWindows.FiveHour)))
            {
                tags.Children.Add(new Border
                {
                    Background = Card,
                    CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(4, 1, 4, 1),
                    Margin = new Thickness(0, 1, 4, 0),
                    Child = Caption(labels.Tags[(int)tag], tag == PromptCostTag.HighCacheHit ? Cache : Output)
                });
            }

            body.Children.Add(tags);
        }

        var detailsPanel = new StackPanel
        {
            Visibility = expanded ? Visibility.Visible : Visibility.Collapsed
        };
        detailsPanel.Children.Add(new Border
        {
            Height = 1,
            Background = Track,
            Margin = new Thickness(0, 5, 0, 5)
        });

        var models = (turns ?? []).Where(turn => !string.IsNullOrWhiteSpace(turn.Model))
            .Select(turn => string.IsNullOrWhiteSpace(turn.Effort) ? turn.Model! : $"{turn.Model} ({turn.Effort})")
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var modelNames = models.Length > 0 ? string.Join(" · ", models) : polish ? "brak danych" : "unknown";
        var modelLine = Caption($"Model  {modelNames}", Text);
        modelLine.Margin = new Thickness(0, 0, 0, 4);
        detailsPanel.Children.Add(modelLine);

        var toolsPanel = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
        var toolsPrefix = Caption($"{labels.Tools}:");
        toolsPrefix.Margin = new Thickness(0, 1, 5, 0);
        toolsPanel.Children.Add(toolsPrefix);
        var groupedTools = (turns ?? [])
            .SelectMany(turn => turn.ToolCalls ?? [])
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .GroupBy(name => name.Trim(), StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(group => group.Count())
            .Select(group => group.Count() > 1 ? $"{group.First()} ×{group.Count()}" : group.First())
            .ToArray();
        if (groupedTools.Length == 0)
        {
            var none = Caption(labels.NoTools);
            none.Margin = new Thickness(0, 1, 0, 0);
            toolsPanel.Children.Add(none);
        }
        else
        {
            foreach (var tool in groupedTools)
            {
                toolsPanel.Children.Add(new Border
                {
                    Background = Card,
                    CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(4, 1, 4, 1),
                    Margin = new Thickness(0, 1, 4, 0),
                    Child = Caption(tool, Text)
                });
            }
        }
        detailsPanel.Children.Add(toolsPanel);

        var preview = Caption(SessionPopupText.PromptTooltipPreview(receipt.Prompt, strings), Text);
        preview.Margin = new Thickness(0, 0, 0, 2);
        detailsPanel.Children.Add(preview);
        detailsPanel.Children.Add(Caption($"{(polish ? "Wysłano" : "Sent")} · {started.ToString("g", culture)}"));
        detailsPanel.Children.Add(Caption($"{labels.Fresh} {SessionPopupText.Number(receipt.Tokens.Fresh, strings)} · " +
            $"{labels.Cache} {SessionPopupText.Number(receipt.Tokens.Cache, strings)} · " +
            $"{labels.Output} {SessionPopupText.Number(receipt.Tokens.Out, strings)}"));

        if (showsQuota)
        {
            detailsPanel.Children.Add(Caption(SessionPopupText.Scope(strings, request: true, currentWindow: receipt.QuotaWeights.HasValue)));
        }
        else if (!hasPrepaid)
        {
            var total = SessionPopupText.Number(receipt.Tokens.Total, strings);
            detailsPanel.Children.Add(Caption(polish ? $"{total} tokenów łącznie · wejście, cache i wyjście" :
                $"{total} total tokens · fresh input, cache and output"));
            detailsPanel.Children.Add(Caption((polish, hasQuotaWindows) switch
            {
                (true, true) => "Brak tur przypisanych do bieżącego okna limitu na podstawie ostatniego odczytu.",
                (true, false) => "Brak dostępnego odczytu limitu.",
                (false, true) => "No turns are attributable to the current quota window through the latest reading.",
                _ => "No quota reading is available."
            }));
        }

        foreach (var window in SessionPopupText.IndividualWindows(windows))
        {
            var observed = window == QuotaWindows.FiveHour ? receipt.ObservedFiveHourWeight : receipt.ObservedWeeklyWeight;
            var hasObservation = window == QuotaWindows.FiveHour ? receipt.ObservedFiveHour : receipt.ObservedWeekly;
            var evidence = observed <= 0 && hasObservation ? labels.Observed :
                SessionPopupText.Evidence(strings, observed, SessionPopupText.Weight(receipt.QuotaWeights, window, quotaWeight));
            detailsPanel.Children.Add(Caption($"{SessionPopupText.Cost(receipt.Cost, strings, window)} · {evidence}"));
        }

        if (hasPrepaid)
        {
            var prepaidEvidence = receipt.PrepaidCredits.IsFullyObserved ? labels.Observed : labels.Estimated;
            detailsPanel.Children.Add(Caption(
                $"{SessionPopupText.PrepaidMoney(receipt.PrepaidCredits.Credits, strings)} ({SessionPopupText.PrepaidCreditsLabel(receipt.PrepaidCredits.Credits, strings, receipt.PrepaidCredits.IsFullyObserved)}) · {prepaidEvidence}"));
        }

        if (receipt.Tags.Contains(PromptCostTag.ToolLoop))
        {
            var loopNote = Caption(polish
                ? $"Zapytanie miało {receipt.StepCount} kroków (próg to ponad {SessionAnalysisRules.WasteLoopThreshold}) i obejmowało użycie narzędzi lub wysoki wysiłek modelu."
                : $"This request had {receipt.StepCount} steps (the threshold is over {SessionAnalysisRules.WasteLoopThreshold}) and included tool use or high reasoning effort.");
            loopNote.Margin = new Thickness(0, 3, 0, 0);
            detailsPanel.Children.Add(loopNote);
        }

        body.Children.Add(detailsPanel);

        var box = Box(body);
        box.Cursor = System.Windows.Input.Cursors.Hand;
        var isExpanded = expanded;
        box.MouseLeftButtonUp += (_, e) =>
        {
            isExpanded = !isExpanded;
            detailsPanel.Visibility = isExpanded ? Visibility.Visible : Visibility.Collapsed;
            chevron.Text = isExpanded ? "▾" : "▸";
            onToggle?.Invoke(isExpanded);
            e.Handled = true;
        };
        return box;
    }

    private void RenderAdvice(ConversationSession session, QuotaCapacityEstimate capacity, StringBundle strings, QuotaWindows windows)
    {
        _coach.Children.Clear();
        var labels = strings.Analytics;
        _coach.Children.Add(SectionTitle(labels.Coach));
        var advice = _advisor.Evaluate(session, capacity)
            .Where(tip => tip.Kind != SessionAdviceKind.HeavyPrompt || windows.HasFlag(QuotaWindows.FiveHour)).ToArray();
        if (advice.Length == 0)
        {
            _coach.Children.Add(Caption(labels.NoAdvice));
        }

        foreach (var tip in advice)
        {
            var message = labels.Advice[(int)tip.Kind];
            if (tip.StepThreshold is { } threshold)
            {
                message = SessionPopupText.Format(strings, message, threshold);
            }

            var card = Box(Caption(message, Text));
            _coach.Children.Add(card);
        }
    }

    private static Border Box(UIElement child) => new()
    {
        Background = Chip, CornerRadius = new CornerRadius(5), Padding = new Thickness(6, 4, 6, 4),
        Margin = new Thickness(0, 0, 0, 3), Child = child
    };

    private static TextBlock Heading(string value) =>
        new() { Text = value, Foreground = Text, FontSize = 11, FontWeight = FontWeights.SemiBold };

    private static TextBlock SectionTitle(string value)
    {
        var heading = Heading(value);
        heading.Margin = new Thickness(0, 7, 0, 4);
        return heading;
    }

    private static TextBlock Caption(string value, Brush? color = null) =>
        new() { Text = value, Foreground = color ?? Muted, FontSize = 11, TextWrapping = TextWrapping.Wrap };
}
