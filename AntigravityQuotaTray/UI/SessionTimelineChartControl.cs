using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;
using static AntigravityQuotaTray.UI.SessionChartDrawing;

namespace AntigravityQuotaTray.UI;

internal enum SessionTimelineMode { Tokens, Cost, Combined }

public sealed class SessionTimelineChartControl : FrameworkElement
{
    private const double PlotTop = 39;
    private const double PlotLeft = 8;
    private const double PlotBottom = 111;
    private static readonly Pen AxisPen = SessionChartDrawing.Pen(Track, 1);
    private static readonly Pen OutputPen = SessionChartDrawing.Pen(Output, 1.5);
    private static readonly Pen ContextOutline = SessionChartDrawing.Pen(Card, 4);
    private static readonly Pen ContextPen = SessionChartDrawing.Pen(Cache, 1.5);
    private static readonly Pen WarningPen = SessionChartDrawing.Pen(Fresh, 1, DashStyles.Dash);
    private static readonly Pen CursorPen = SessionChartDrawing.Pen(Muted, 1, DashStyles.Dot);
    private IReadOnlyList<Brush> _modelColors = [];

    private IReadOnlyList<SessionTurn> _turns = [];
    private IReadOnlyList<bool> _loops = [];
    private AiProvider _provider;
    private bool _nonInteractive;
    private IReadOnlyList<TurnCost> _costs = [];
    private double _peakQuota;
    private double _peakCredits;
    private StringBundle _strings = AppStrings.English;
    private int _hovered = -1;
    private long _peakTokens;
    private long _peakContext;
    private QuotaWindows _windows;

    public SessionTimelineChartControl()
    {
        Height = 138;
        Focusable = true;
        Cursor = System.Windows.Input.Cursors.Hand;
        Unloaded += (_, _) => ShowTurn(-1);
    }

    internal event Action<string?>? HoveredTextChanged;
    internal string? HoveredText => _hovered >= 0 && _hovered < _turns.Count ? TipText(_hovered) : null;

    internal SessionTimelineMode Mode { get; private set; }

    internal void Update(ConversationSession session, QuotaCapacityEstimate capacity, StringBundle strings, QuotaWindows windows = QuotaWindows.Both)
    {
        if (!ReferenceEquals(_turns, session.Turns) || _provider != session.Provider || _nonInteractive != session.Log.IsNonInteractive)
        {
            _turns = session.Turns;
            _hovered = IsMouseOver ? HitTurn(Mouse.GetPosition(this)) : -1;
            _provider = session.Provider;
            _nonInteractive = session.Log.IsNonInteractive;
            var colors = new Dictionary<string, Brush>(StringComparer.OrdinalIgnoreCase);
            _modelColors = _turns.Select(turn => ModelColor(turn, colors)).ToArray();
            var counts = new Dictionary<int, (int Steps, bool HasToolsOrHighEffort)>();
            _loops = _turns.Select(turn =>
            {
                var key = turn.PromptIndex ?? -1;
                var (steps, costly) = counts.GetValueOrDefault(key);
                costly |= SessionReceiptBuilder.HasToolsOrHighEffort(turn);
                counts[key] = (++steps, costly);
                return steps > SessionAnalysisRules.WasteLoopThreshold && costly;
            }).ToArray();
            _peakContext = Math.Max(1,
                _turns.Count == 0 ? 0 : _turns.Max(turn => turn.Tokens.Context));
            _peakTokens = Math.Max(1, _turns.Count == 0 ? 0 : _turns.Max(turn => Math.Max(turn.Tokens.Context, turn.Tokens.Out)));
        }

        _costs = session.TurnCosts;
        _windows = windows;
        if (_costs.Count != _turns.Count)
        {
            _costs = _turns.Select(turn =>
            {
                if (_provider == AiProvider.Codex) return default;
                var cost = capacity.Estimate(QuotaCapacityEstimate.WeightTokens(_provider, turn.Tokens, turn.Model));
                return new TurnCost(cost.FiveHourPercent, cost.WeeklyPercent);
            }).ToArray();
        }
        if (windows == QuotaWindows.Both)
        {
            _windows = _costs.Any(cost => cost.Weekly.HasValue) ? QuotaWindows.Weekly : QuotaWindows.FiveHour;
        }
        _peakQuota = _costs.Count == 0 ? 0 : _costs.Max(cost => Percent(cost) ?? 0);
        _peakCredits = _costs.Count == 0 ? 0 : _costs.Max(cost => cost.Credits);
        _strings = strings;
        UpdatePresentation();
    }

    internal void AdvanceMode()
    {
        Mode = Mode switch
        {
            SessionTimelineMode.Tokens => SessionTimelineMode.Cost,
            SessionTimelineMode.Cost => SessionTimelineMode.Combined,
            _ => SessionTimelineMode.Tokens
        };
        UpdatePresentation();
    }

    private void UpdatePresentation()
    {
        AutomationProperties.SetName(this, _strings.Analytics.TimelineModes[(int)Mode]);
        AutomationProperties.SetHelpText(this, _strings.Analytics.SwitchView);
        HoveredTextChanged?.Invoke(HoveredText);

        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawing)
    {
        drawing.DrawRectangle(System.Windows.Media.Brushes.Transparent, null, new Rect(RenderSize));
        var labels = _strings.Analytics;
        DrawLabel(drawing, labels.TimelineModes[(int)Mode], 0, 0, Text, 12);
        if (_turns.Count == 0)
        {
            DrawLabel(drawing, labels.NoUsage, 0, PlotTop, Muted);
            return;
        }

        if (PlotWidth <= 0)
        {
            return;
        }

        var right = PlotLeft + PlotWidth;
        drawing.DrawLine(AxisPen, new Point(PlotLeft, PlotBottom), new Point(right, PlotBottom));
        if (Mode == SessionTimelineMode.Tokens)
        {
            DrawTokenLegend(drawing);
            DrawTokens(drawing);
            if (_peakTokens >= SessionAnalysisRules.HeavyContextThreshold)
            {
                DrawThreshold(drawing, _peakTokens);
            }
            else
            {
                DrawLabel(drawing, ThresholdLabel, right, 0, Fresh, alignRight: true);
            }
        }
        else
        {
            DrawSpending(drawing);
        }

        DrawLabel(drawing, "#1", PlotLeft, 121, Muted);
        if (_turns.Count > 1)
        {
            DrawLabel(drawing, $"#{_turns.Count}", right, 121, Muted, alignRight: true);
        }

        if (_hovered >= 0)
        {
            var x = CenterX(_hovered);
            drawing.DrawLine(CursorPen, new Point(x, PlotTop), new Point(x, PlotBottom + 6));
            if (Mode != SessionTimelineMode.Cost)
            {
                var y = ValueY(_turns[_hovered].Tokens.Context, Mode == SessionTimelineMode.Tokens ? _peakTokens : _peakContext);
                drawing.DrawLine(CursorPen, new Point(PlotLeft, y), new Point(right, y));
                drawing.DrawEllipse(Text, null, new Point(x, y), 2.5, 2.5);
            }
            if (Mode != SessionTimelineMode.Tokens && CostY(_costs[_hovered]) is { } costY)
            {
                drawing.DrawEllipse(Text, null, new Point(x, costY), 2.5, 2.5);
            }
        }
    }

    private double DrawLabel(DrawingContext drawing, string value, double x, double y, Brush brush,
        double size = 10, bool alignRight = false)
    {
        var label = Label(this, value, SessionPopupText.Culture(_strings), size, brush);
        drawing.DrawText(label, new Point(alignRight ? x - label.Width : x, y));
        return label.Width;
    }

    private void DrawTokenLegend(DrawingContext drawing)
    {
        var labels = _strings.Analytics;
        var x = PlotLeft;
        foreach (var (name, brush) in new[] { (labels.Cache, Cache), (labels.Fresh, Fresh), (labels.Output, Output) })
        {
            drawing.DrawRectangle(brush, null, new Rect(x, 22, 7, 5));
            x += 11;
            x += DrawLabel(drawing, name, x, 17, Muted) + 13;
        }
    }

    private void DrawTokens(DrawingContext drawing)
    {
        var width = SlotWidth;
        var barWidth = Math.Min(20, width * 0.75);
        Point? previous = null;
        for (var i = 0; i < _turns.Count; i++)
        {
            var turn = _turns[i];
            var x = CenterX(i);
            var left = x - barWidth / 2;
            var cacheY = ValueY(turn.Tokens.Cache, _peakTokens);
            var inputY = ValueY(turn.Tokens.Context, _peakTokens);
            drawing.DrawRectangle(Cache, null, new Rect(left, cacheY, barWidth, PlotBottom - cacheY));
            drawing.DrawRectangle(Fresh, null, new Rect(left, inputY, barWidth, Math.Max(0, cacheY - inputY)));
            drawing.DrawRectangle(_modelColors[i], null, new Rect(x - width / 2, PlotBottom + 2, width, 4));
            var output = new Point(x, ValueY(turn.Tokens.Out, _peakTokens));
            if (previous is { } point)
            {
                drawing.DrawLine(OutputPen, point, output);
            }
            else
            {
                drawing.DrawEllipse(Output, null, output, 2, 2);
            }
            previous = output;

            if (turn.CacheBust || SessionAnalysisRules.ColdMiss(turn))
            {
                if (width >= 16)
                {
                    DrawLabel(drawing, "💥", x - 6, Math.Max(29, inputY - 12), Fresh);
                }
                else
                {
                    drawing.DrawLine(WarningPen, new Point(x, PlotTop), new Point(x, inputY));
                }
            }
        }
    }

    private Brush ModelColor(SessionTurn turn, IDictionary<string, Brush> colors)
    {
        if (string.IsNullOrWhiteSpace(turn.Model))
        {
            return Muted;
        }

        var key = _provider == AiProvider.Codex ? $"codex:{turn.Model.ToLowerInvariant()}" :
            ModelNameFormatter.Parse(turn.Model).FamilyKey;
        if (!colors.TryGetValue(key, out var color))
        {
            var (r, g, b) = ModelNameFormatter.GetFamilyRgb(key);
            colors[key] = color = SessionChartDrawing.Brush(r, g, b);
        }

        return color;
    }

    private double? Percent(TurnCost cost) => _windows switch
    {
        QuotaWindows.Weekly => cost.Weekly,
        QuotaWindows.FiveHour => cost.FiveHour,
        _ => null
    };

    private string QuotaLabel(double percent) =>
        SessionPopupText.Cost(new(percent, percent), _strings, _windows, prefix: "~");

    private double? CostY(TurnCost cost) => cost.Credits > 0
        ? ValueY(cost.Credits, _peakCredits)
        : Percent(cost) is { } percent ? ValueY(percent, _peakQuota) : null;

    private void DrawSpending(DrawingContext drawing)
    {
        var combined = Mode == SessionTimelineMode.Combined;
        var left = PlotLeft;
        void Legend(Brush brush, string value)
        {
            drawing.DrawRectangle(brush, null, new Rect(left, 22, 7, 5));
            left += 11;
            left += DrawLabel(drawing, value, left, 17, Text) + 13;
        }

        var hasQuota = _costs.Any(cost => Percent(cost).HasValue);
        if (hasQuota || _peakCredits > 0 || combined)
        {
            left += DrawLabel(drawing, _strings.NumberLocale == "pl-PL" ? "Maks." : "Max.", left, 17, Muted) + 10;
        }
        if (hasQuota) Legend(Fresh, QuotaLabel(_peakQuota));
        if (_peakCredits > 0) Legend(Output, SessionPopupText.PrepaidMoney(_peakCredits, _strings));
        if (!hasQuota && _peakCredits == 0)
        {
            left += DrawLabel(drawing, _strings.TooltipNoData, left, 17, Muted) + 13;
        }
        if (combined)
        {
            drawing.DrawLine(ContextPen, new Point(left, 24), new Point(left + 12, 24));
            DrawLabel(drawing, $"{_strings.Analytics.Context} {SessionPopupText.CompactTokens(_peakContext, _strings)}",
                left + 16, 17, Text);
        }

        var width = Math.Min(20, SlotWidth * 0.75);
        for (var i = 0; i < _costs.Count; i++)
        {
            var cost = _costs[i];
            var x = CenterX(i);
            if (CostY(cost) is { } y)
            {
                drawing.DrawRectangle(cost.Credits > 0 ? Output : Fresh, null, new Rect(x - width / 2, y, width, PlotBottom - y));
            }
            else
            {
                drawing.DrawRectangle(Track, null, new Rect(x - width / 2, PlotBottom + 2, width, 3));
            }
        }

        if (!combined) return;
        Point? previous = null;
        for (var i = 0; i < _turns.Count; i++)
        {
            var point = new Point(CenterX(i), ValueY(_turns[i].Tokens.Context, _peakContext));
            if (previous is { } last)
            {
                drawing.DrawLine(ContextOutline, last, point);
                drawing.DrawLine(ContextPen, last, point);
            }
            previous = point;
        }
        if (SlotWidth > 10 || _turns.Count == 1)
        {
            for (var i = 0; i < _turns.Count; i++)
            {
                drawing.DrawEllipse(Cache, null, new Point(CenterX(i), ValueY(_turns[i].Tokens.Context, _peakContext)), 2, 2);
            }
        }
    }

    private double PlotWidth => Math.Max(0, ActualWidth - 2 * PlotLeft);
    private double SlotWidth => PlotWidth / _turns.Count;
    private double CenterX(int index) => PlotLeft + (index + 0.5) * SlotWidth;
    private static double ValueY(double value, double maximum) =>
        maximum > 0 ? PlotBottom - (PlotBottom - PlotTop) * Math.Clamp(value / maximum, 0, 1) : PlotBottom;

    internal int HitTurn(Point point) =>
        _turns.Count == 0 || PlotWidth <= 0 || point.X < PlotLeft || point.X >= PlotLeft + PlotWidth ||
        point.Y < PlotTop - 10 || point.Y > 138
            ? -1 : Math.Min(_turns.Count - 1, (int)((point.X - PlotLeft) / SlotWidth));

    private string ThresholdLabel => _nonInteractive
        ? $"100k · {_strings.Analytics.Tags[(int)PromptCostTag.HeavyContext]}"
        : $"100k · {_strings.Analytics.Compact}";

    private void DrawThreshold(DrawingContext drawing, long peak)
    {
        var y = ValueY(SessionAnalysisRules.HeavyContextThreshold, peak);
        drawing.DrawLine(WarningPen, new Point(PlotLeft, y), new Point(PlotLeft + PlotWidth, y));
        DrawLabel(drawing, ThresholdLabel, PlotLeft + 2, Math.Max(PlotTop - 11, y - 13), Fresh);
    }

    internal string TipText(int index)
    {
        var turn = _turns[index];
        var tokens = turn.Tokens;
        var labels = _strings.Analytics;
        var cost = _costs[index];
        var spending = cost.Credits > 0 ? SessionPopupText.PrepaidMoney(cost.Credits, _strings) :
            Percent(cost) is { } percent ? QuotaLabel(percent) : _strings.TooltipNoData;
        var tags = new List<string>();
        if (turn.CacheBust) tags.Add(labels.Tags[(int)PromptCostTag.ModelSwitch]);
        if (SessionAnalysisRules.ColdMiss(turn)) tags.Add(labels.Tags[(int)PromptCostTag.ColdCache]);
        if (tokens.Context >= SessionAnalysisRules.HeavyContextThreshold)
        {
            tags.Add(_nonInteractive ? labels.Tags[(int)PromptCostTag.HeavyContext] : labels.Compact);
        }
        if (_loops[index]) tags.Add(labels.Tags[(int)PromptCostTag.ToolLoop]);
        if (tokens.CacheHit >= SessionAnalysisRules.HighCacheHit) tags.Add(labels.Tags[(int)PromptCostTag.HighCacheHit]);

        var tools = turn.ToolCalls is { Count: > 0 } ? string.Join(", ", turn.ToolCalls) : labels.NoTools;
        var time = turn.TimestampUtc.ToLocalTime().ToString("T", SessionPopupText.Culture(_strings));
        var effort = string.IsNullOrWhiteSpace(turn.Effort) ? "" :
            $" · {(_strings.NumberLocale == "pl-PL" ? "Wysiłek" : "Effort")} {turn.Effort}";
        return $"#{index + 1} · {time} · {SessionPopupText.Model(_provider, turn.Model, _strings)}{effort}\n" +
            $"{labels.Fresh} {SessionPopupText.Number(tokens.Fresh, _strings)} · " +
            $"{labels.Cache} {SessionPopupText.Number(tokens.Cache, _strings)} · " +
            $"{labels.Output} {SessionPopupText.Number(tokens.Out, _strings)}\n" +
            (Mode == SessionTimelineMode.Tokens && _provider == AiProvider.Codex ? "" :
                $"{labels.Context} {SessionPopupText.Number(tokens.Context, _strings)} · {spending}\n") +
            $"{labels.Tools}: {tools}\n" +
            (tags.Count == 0 ? labels.NoTurnWarning : string.Join(" · ", tags));
    }

    protected override void OnMouseMove(System.Windows.Input.MouseEventArgs e) => ShowTurn(HitTurn(e.GetPosition(this)));
    protected override void OnMouseLeave(System.Windows.Input.MouseEventArgs e) => ShowTurn(-1);

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        Focus();
        AdvanceMode();
        e.Handled = true;
    }

    protected override void OnKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Space)
        {
            AdvanceMode();
            e.Handled = true;
        }
    }

    internal void ShowTurn(int index)
    {
        if (_hovered == index)
        {
            return;
        }

        _hovered = index;
        HoveredTextChanged?.Invoke(HoveredText);
        InvalidateVisual();
    }
}
