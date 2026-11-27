using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;
using static AntigravityQuotaTray.UI.SessionChartDrawing;

namespace AntigravityQuotaTray.UI;

internal sealed class SessionDetailsView : StackPanel
{
    private readonly TextBlock _cacheTitle = Heading("");
    private readonly ProgressBar _ttl = new()
    {
        Height = 7, Background = SessionChartDrawing.Track, BorderThickness = new Thickness(0),
        Maximum = SessionAnalysisRules.CacheLifetime.TotalSeconds, Margin = new Thickness(0, 4, 0, 3)
    };
    private readonly TextBlock _resume = Caption("");
    private readonly UniformGrid _kpis = new() { Columns = 4, Margin = new Thickness(0, 8, 0, 9) };
    private readonly SessionTimelineChartControl _timeline = new();
    private readonly StackPanel _receipts = new();
    private readonly StackPanel _coach = new();
    private readonly SessionCostAdvisor _advisor = new();
    private ConversationSession? _previous;
    private QuotaCapacityEstimate? _capacity;
    private StringBundle? _strings;

    public SessionDetailsView()
    {
        foreach (var child in new UIElement[] { _cacheTitle, _ttl, _resume, _kpis, _timeline, _receipts, _coach })
        {
            Children.Add(child);
        }
    }

    public void Update(ConversationSession session, QuotaCapacityEstimate capacity, StringBundle strings)
    {
        var previous = _previous;
        var dataChanged = !ReferenceEquals(previous?.Log, session.Log) || !ReferenceEquals(previous?.Receipts, session.Receipts) ||
            previous?.Tokens != session.Tokens || previous?.Cost != session.Cost || _capacity != capacity || _strings != strings;
        var adviceChanged = dataChanged || previous?.RunState != session.RunState || previous?.CacheWarmth != session.CacheWarmth ||
            previous?.CacheTtl.HasValue != session.CacheTtl.HasValue;
        var labels = strings.Analytics;
        var state = strings.DescribeCacheState(session.CacheWarmth);
        var ttl = session.CacheTtl.GetValueOrDefault();
        _cacheTitle.Text = $"{labels.FireAndIce} · {state}" + (ttl > TimeSpan.Zero ? $" {ttl:m\\:ss}" : "");
        _ttl.Value = Math.Clamp(ttl.TotalSeconds, 0, _ttl.Maximum);
        _ttl.Foreground = SessionPopupWindow.WarmthColor(session.CacheWarmth);
        _ttl.ToolTip = session.CacheTtl.HasValue ? _cacheTitle.Text : labels.NoCacheTtl;
        _resume.Text = session.ContextTokens > 0 ? SessionPopupText.Format(strings, labels.Resume,
            SessionPopupText.Cost(SessionCostAdvisor.ResumeCost(session, capacity), strings)) : labels.NoCacheTtl;
        if (dataChanged)
        {
            RenderKpis(session, capacity, strings);
            _timeline.Update(session, capacity, strings);
            RenderReceipts(session, strings);
        }
        if (adviceChanged)
        {
            RenderAdvice(session, capacity, strings);
        }

        _previous = session;
        _capacity = capacity;
        _strings = strings;
    }

    private void RenderKpis(ConversationSession session, QuotaCapacityEstimate capacity, StringBundle strings)
    {
        _kpis.Children.Clear();
        var labels = strings.Analytics;
        var costs = SessionPopupState.TokenCosts(session, capacity);
        var tiles = new[]
        {
            (labels.Fresh, session.Tokens.Fresh, Fresh), (labels.Cache, session.Tokens.Cache, Cache),
            (labels.Output, session.Tokens.Out, Output), (labels.Total, session.Tokens.Total, Text)
        };
        for (var i = 0; i < tiles.Length; i++)
        {
            var (title, tokens, color) = tiles[i];
            var tile = new StackPanel();
            tile.Children.Add(new TextBlock { Text = title, Foreground = color, FontSize = 10, TextTrimming = TextTrimming.CharacterEllipsis });
            var amount = Caption(SessionPopupText.Number(tokens, strings), Text);
            amount.TextTrimming = TextTrimming.CharacterEllipsis;
            amount.TextWrapping = TextWrapping.NoWrap;
            tile.Children.Add(amount);
            tile.Children.Add(Caption(SessionPopupText.FiveHour(costs[i].FiveHourPercent, strings)));
            var box = Box(tile);
            box.Margin = new Thickness(0, 0, i == tiles.Length - 1 ? 0 : 4, 0);
            box.ToolTip = $"{title} · {amount.Text}\n{SessionPopupText.Cost(costs[i], strings)}";
            _kpis.Children.Add(box);
        }
    }

    private void RenderReceipts(ConversationSession session, StringBundle strings)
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
            _receipts.Children.Add(RenderReceipt(receipt, strings));
        }
    }

    internal static Border RenderReceipt(UserPromptReceipt receipt, StringBundle strings)
    {
        var labels = strings.Analytics;
        var body = new StackPanel();
        var summary = new DockPanel();
        var cost = Heading("−" + SessionPopupText.FiveHour(receipt.Cost.FiveHourPercent, strings));
        cost.Foreground = Fresh;
        cost.Margin = new Thickness(7, 0, 0, 0);
        DockPanel.SetDock(cost, Dock.Right);
        summary.Children.Add(cost);
        var prompt = Heading(SessionPopupText.Prompt(receipt.Prompt, strings));
        prompt.TextTrimming = TextTrimming.CharacterEllipsis;
        summary.Children.Add(prompt);
        body.Children.Add(summary);
        body.Children.Add(Caption(SessionPopupText.Format(strings, labels.Steps, receipt.StepCount)));
        if (receipt.Tags.Count > 0)
        {
            var tags = new WrapPanel { Margin = new Thickness(0, 3, 0, 0) };
            foreach (var tag in receipt.Tags)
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

        var box = Box(body);
        box.ToolTip = $"{prompt.Text}\n{SessionPopupText.FiveHour(receipt.Cost.FiveHourPercent, strings)} · " +
            $"{(receipt.ObservedFiveHour ? labels.Observed : labels.Estimated)}\n" +
            $"{SessionPopupText.Share(receipt.Cost.WeeklyPercent / 100, strings)} {labels.Weekly} · " +
            (receipt.ObservedWeekly ? labels.Observed : labels.Estimated);
        return box;
    }

    private void RenderAdvice(ConversationSession session, QuotaCapacityEstimate capacity, StringBundle strings)
    {
        _coach.Children.Clear();
        var labels = strings.Analytics;
        _coach.Children.Add(SectionTitle(labels.Coach));
        var advice = _advisor.Evaluate(session, capacity);
        if (advice.Count == 0)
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
            card.ToolTip = SessionPopupText.Cost(tip.Cost, strings);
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
