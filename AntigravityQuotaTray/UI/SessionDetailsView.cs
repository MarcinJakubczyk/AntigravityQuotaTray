using System.Windows;
using System.Windows.Controls;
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
    private readonly Border _timelineReadoutBox;
    private readonly StackPanel _receipts = new();
    private readonly StackPanel _coach = new();
    private readonly SessionCostAdvisor _advisor = new();
    private readonly HashSet<int> _expandedPrompts = [];
    private string? _expandedSessionId;
    private ConversationSession? _previous;
    private QuotaCapacityEstimate? _capacity;
    private StringBundle? _strings;
    private QuotaWindows _windows;
    private readonly TextBlock _totals = Caption("");

    public SessionDetailsView()
    {
        _timelineReadoutBox = new Border
        {
            Background = Chip,
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(6, 4, 6, 4),
            Margin = new Thickness(0, 2, 0, 4),
            Height = 62,
            Child = _timelineReadout
        };
        _timeline.HoveredTextChanged += UpdateTimelineReadout;
        foreach (var child in new UIElement[] { _timeline, _timelineReadoutBox, _receipts, _totals, _coach })
        {
            Children.Add(child);
        }
        UpdateTimelineReadout(null);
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
        }

        _totals.Visibility = _coach.Visibility = showDiagnostics ? Visibility.Visible : Visibility.Collapsed;
        _timelineReadoutBox.Visibility = session.Turns.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (dataChanged)
        {
            _totals.Text = $"{labels.Fresh} {SessionPopupText.Number(session.Tokens.Fresh, strings)} · " +
                $"{labels.Cache} {SessionPopupText.Number(session.Tokens.Cache, strings)} · " +
                $"{labels.Output} {SessionPopupText.Number(session.Tokens.Out, strings)} · " +
                $"{labels.Total} {SessionPopupText.Number(session.Tokens.Total, strings)}";
            _timeline.Update(session, capacity, strings, windows);
            RenderReceipts(session, strings, windows);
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
            UpdateTimelineReadout(_timeline.HoveredText);
        }
    }

    private void UpdateTimelineReadout(string? text)
    {
        if (text is not null)
        {
            _timelineReadout.Text = text;
            _timelineReadout.Foreground = Text;
            return;
        }

        var polish = _strings?.NumberLocale == "pl-PL";
        _timelineReadout.Text = polish
            ? "Najedź na słupek po szczegóły kroku · kliknij wykres, aby zmienić widok"
            : "Hover a bar for turn details · click chart to switch view";
        _timelineReadout.Foreground = Muted;
    }

    private void RenderReceipts(ConversationSession session, StringBundle strings, QuotaWindows windows)
    {
        _receipts.Children.Clear();
        var labels = strings.Analytics;
        _receipts.Children.Add(SectionTitle(labels.Requests));
        if (session.Receipts.Count == 0)
        {
            _receipts.Children.Add(Caption(labels.NoRequests));
        }

        var turnsByPrompt = session.Turns.Where(turn => turn.PromptIndex.HasValue)
            .GroupBy(turn => turn.PromptIndex!.Value)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<SessionTurn>)group.ToArray());

        foreach (var receipt in session.Receipts)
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
        windows = SessionPopupText.ChargedWindows(windows, receipt.QuotaWeights);
        var showsQuota = windows != QuotaWindows.None;
        var primary = windows.HasFlag(QuotaWindows.FiveHour) ? QuotaWindows.FiveHour : QuotaWindows.Weekly;
        var coverage = primary == QuotaWindows.FiveHour ? receipt.ObservedFiveHourWeight : receipt.ObservedWeeklyWeight;
        var mainObserved = coverage > 0 && coverage >= SessionPopupText.Weight(receipt.QuotaWeights, primary, receipt.WeightedTokens) - 1e-8;
        var hasPrepaid = receipt.PrepaidCredits.HasUsage;
        var cost = Heading(hasPrepaid
            ? SessionPopupText.PrepaidMoney(receipt.PrepaidCredits.Credits, strings)
            : !showsQuota
                ? $"{SessionPopupText.CompactTokens(receipt.Tokens.Total, strings)} tok"
                : SessionPopupText.Cost(receipt.Cost, strings, windows, compact: true, prefix: mainObserved ? "" : "~"));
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
        else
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
                SessionPopupText.Evidence(strings, observed, SessionPopupText.Weight(receipt.QuotaWeights, window, receipt.WeightedTokens));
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
