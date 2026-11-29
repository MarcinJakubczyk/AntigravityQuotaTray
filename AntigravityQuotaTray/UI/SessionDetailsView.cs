using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;
using static AntigravityQuotaTray.UI.SessionChartDrawing;

namespace AntigravityQuotaTray.UI;

internal sealed class SessionDetailsView : StackPanel
{
    private readonly SessionTimelineChartControl _timeline = new();
    private readonly StackPanel _receipts = new();
    private readonly StackPanel _coach = new();
    private readonly SessionCostAdvisor _advisor = new();
    private ConversationSession? _previous;
    private QuotaCapacityEstimate? _capacity;
    private StringBundle? _strings;
    private QuotaWindows _windows;
    private readonly TextBlock _totals = Caption("");

    public SessionDetailsView()
    {
        foreach (var child in new UIElement[] { _timeline, _receipts, _totals, _coach })
        {
            Children.Add(child);
        }
    }

    public void Update(ConversationSession session, QuotaCapacityEstimate capacity, StringBundle strings,
        QuotaWindows windows = QuotaWindows.Both, bool showDiagnostics = false)
    {
        var previous = _previous;
        var dataChanged = !ReferenceEquals(previous?.Log, session.Log) || !ReferenceEquals(previous?.Receipts, session.Receipts) ||
            previous?.Tokens != session.Tokens || previous?.Cost != session.Cost || _capacity != capacity || _strings != strings || _windows != windows;
        var adviceChanged = dataChanged || previous?.RunState != session.RunState || previous?.CacheWarmth != session.CacheWarmth ||
            previous?.CacheTtl.HasValue != session.CacheTtl.HasValue;
        var labels = strings.Analytics;
        _totals.Visibility = _coach.Visibility = showDiagnostics ? Visibility.Visible : Visibility.Collapsed;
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

        foreach (var receipt in session.Receipts)
        {
            _receipts.Children.Add(RenderReceipt(receipt, strings, windows));
        }
    }

    internal static Border RenderReceipt(UserPromptReceipt receipt, StringBundle strings, QuotaWindows windows = QuotaWindows.Both)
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
        var cost = Heading(!showsQuota
            ? $"{SessionPopupText.CompactTokens(receipt.Tokens.Total, strings)} tok"
            : SessionPopupText.Cost(receipt.Cost, strings, windows, compact: true, prefix: mainObserved ? "" : "~"));
        cost.Foreground = showsQuota ? Fresh : Muted;
        cost.Margin = new Thickness(7, 0, 0, 0);
        DockPanel.SetDock(cost, Dock.Right);
        summary.Children.Add(cost);
        var prompt = Heading(SessionPopupText.Prompt(receipt.Prompt, strings));
        prompt.TextTrimming = TextTrimming.CharacterEllipsis;
        summary.Children.Add(prompt);
        body.Children.Add(summary);
        var started = receipt.Prompt.StartedUtc.ToLocalTime();
        var culture = SessionPopupText.Culture(strings);
        body.Children.Add(Caption($"{started.ToString("HH:mm", culture)} · " +
            SessionPopupText.Format(strings, labels.Steps, receipt.StepCount)));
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
                    Child = Caption(labels.Tags[(int)tag], tag == PromptCostTag.HighCacheHit ? Cache : Output),
                    ToolTip = tag == PromptCostTag.ToolLoop ? SessionPopupText.Tooltip(polish
                        ? $"Zapytanie miało {receipt.StepCount} kroków (próg to ponad {SessionAnalysisRules.WasteLoopThreshold}) i obejmowało użycie narzędzi lub wysoki wysiłek modelu. Odznaka opisuje przebieg zapytania. Koszt jest podany osobno."
                        : $"This request had {receipt.StepCount} steps (the threshold is over {SessionAnalysisRules.WasteLoopThreshold}) and included tool use or high reasoning effort. The badge describes how the request ran. Usage is shown separately.") : null
                });
            }

            body.Children.Add(tags);
        }

        var box = Box(body);
        var explanation = new List<string>
        {
            SessionPopupText.PromptTooltipPreview(receipt.Prompt, strings),
            $"{(polish ? "Wysłano" : "Sent")} · {started.ToString("g", culture)}"
        };
        if (showsQuota)
        {
            explanation.Add(SessionPopupText.Scope(strings, request: true, currentWindow: receipt.QuotaWeights.HasValue));
        }
        else
        {
            var total = SessionPopupText.Number(receipt.Tokens.Total, strings);
            explanation.Add(polish ? $"{total} tokenów łącznie · wejście, cache i wyjście" :
                $"{total} total tokens · fresh input, cache and output");
            explanation.Add((polish, hasQuotaWindows) switch
            {
                (true, true) => "Brak tur przypisanych do bieżącego okna limitu na podstawie ostatniego odczytu.",
                (true, false) => "Brak dostępnego odczytu limitu.",
                (false, true) => "No turns are attributable to the current quota window through the latest reading.",
                _ => "No quota reading is available."
            });
        }
        foreach (var window in SessionPopupText.IndividualWindows(windows))
        {
            var observed = window == QuotaWindows.FiveHour ? receipt.ObservedFiveHourWeight : receipt.ObservedWeeklyWeight;
            var hasObservation = window == QuotaWindows.FiveHour ? receipt.ObservedFiveHour : receipt.ObservedWeekly;
            var evidence = observed <= 0 && hasObservation ? labels.Observed :
                SessionPopupText.Evidence(strings, observed, SessionPopupText.Weight(receipt.QuotaWeights, window, receipt.WeightedTokens));
            explanation.Add($"{SessionPopupText.Cost(receipt.Cost, strings, window)} · {evidence}");
        }
        box.ToolTip = SessionPopupText.Tooltip(string.Join("\n", explanation));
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
            card.ToolTip = SessionPopupText.Cost(tip.Cost, strings, windows);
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
