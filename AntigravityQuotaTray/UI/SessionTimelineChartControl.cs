using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;
using static AntigravityQuotaTray.UI.SessionChartDrawing;

namespace AntigravityQuotaTray.UI;

internal enum SessionTimelineMode { Cost, Context }

public sealed class SessionTimelineChartControl : FrameworkElement
{
    private const double PlotTop = 39;
    private const double PlotLeft = 8;
    private const double PlotBottom = 111;
    private static readonly Pen AxisPen = SessionChartDrawing.Pen(Track, 1);
    private static readonly Pen OutputPen = SessionChartDrawing.Pen(Output, 1.5);
    private static readonly Pen ContextPen = SessionChartDrawing.Pen(Cache, 1.5);
    private static readonly Pen WarningPen = SessionChartDrawing.Pen(Fresh, 1, DashStyles.Dash);
    private static readonly Pen CursorPen = SessionChartDrawing.Pen(Muted, 1, DashStyles.Dot);
    private IReadOnlyList<Brush> _modelColors = [];

    private readonly TextBlock _tipBody = new() { TextWrapping = TextWrapping.Wrap, MaxWidth = 290 };
    private readonly ToolTip _tooltip = new() { Placement = System.Windows.Controls.Primitives.PlacementMode.Mouse };
    private IReadOnlyList<SessionTurn> _turns = [];
    private IReadOnlyList<bool> _loops = [];
    private AiProvider _provider;
    private bool _nonInteractive;
    private QuotaCapacityEstimate? _capacity;
    private StringBundle _strings = AppStrings.English;
    private int _hovered = -1;
    private long _peakCost;
    private long _peakContext;
    private QuotaWindows _windows;

    public SessionTimelineChartControl()
    {
        Height = 138;
        Focusable = true;
        Cursor = System.Windows.Input.Cursors.Hand;
        _tooltip.PlacementTarget = this;
        _tooltip.Content = _tipBody;
        Unloaded += (_, _) => ShowTurn(-1);
    }

    internal SessionTimelineMode Mode { get; private set; }

    internal void Update(ConversationSession session, QuotaCapacityEstimate capacity, StringBundle strings, QuotaWindows windows = QuotaWindows.Both)
    {
        if (!ReferenceEquals(_turns, session.Turns) || _provider != session.Provider || _nonInteractive != session.Log.IsNonInteractive)
        {
            ShowTurn(-1);
            _turns = session.Turns;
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
            _peakContext = Math.Max(SessionAnalysisRules.HeavyContextThreshold,
                _turns.Count == 0 ? 0 : _turns.Max(turn => turn.Tokens.Context));
            _peakCost = Math.Max(1, _turns.Count == 0 ? 0 : _turns.Max(turn => Math.Max(turn.Tokens.Context, turn.Tokens.Out)));
        }

        _capacity = capacity;
        _windows = windows;
        _strings = strings;
        UpdatePresentation();
    }

    internal void AdvanceMode()
    {
        Mode = Mode == SessionTimelineMode.Cost ? SessionTimelineMode.Context : SessionTimelineMode.Cost;
        UpdatePresentation();
    }

    private void UpdatePresentation()
    {
        AutomationProperties.SetName(this, _strings.Analytics.TimelineModes[(int)Mode]);
        AutomationProperties.SetHelpText(this, _strings.Analytics.SwitchView);
        if (_hovered >= 0)
        {
            _tipBody.Text = TipText(_hovered);
        }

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
        if (Mode == SessionTimelineMode.Cost)
        {
            DrawCostLegend(drawing);
            DrawCosts(drawing);
            if (_peakCost >= SessionAnalysisRules.HeavyContextThreshold)
            {
                DrawThreshold(drawing, _peakCost);
            }
            else
            {
                DrawLabel(drawing, ThresholdLabel, right, 0, Fresh, alignRight: true);
            }
        }
        else
        {
            DrawContext(drawing);
        }

        DrawLabel(drawing, "#1", PlotLeft, 121, Muted);
        if (_turns.Count > 1)
        {
            DrawLabel(drawing, $"#{_turns.Count}", right, 121, Muted, alignRight: true);
        }

        if (_hovered >= 0)
        {
            var x = CenterX(_hovered);
            var y = ValueY(_turns[_hovered].Tokens.Context, Mode == SessionTimelineMode.Context ? _peakContext : _peakCost);
            drawing.DrawLine(CursorPen, new Point(x, PlotTop), new Point(x, PlotBottom + 6));
            drawing.DrawLine(CursorPen, new Point(PlotLeft, y), new Point(right, y));
            drawing.DrawEllipse(Text, null, new Point(x, y), 2.5, 2.5);
        }
    }

    private double DrawLabel(DrawingContext drawing, string value, double x, double y, Brush brush,
        double size = 10, bool alignRight = false)
    {
        var label = Label(this, value, SessionPopupText.Culture(_strings), size, brush);
        drawing.DrawText(label, new Point(alignRight ? x - label.Width : x, y));
        return label.Width;
    }

    private void DrawCostLegend(DrawingContext drawing)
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

    private void DrawCosts(DrawingContext drawing)
    {
        var width = SlotWidth;
        var barWidth = Math.Min(20, width * 0.75);
        Point? previous = null;
        for (var i = 0; i < _turns.Count; i++)
        {
            var turn = _turns[i];
            var x = CenterX(i);
            var left = x - barWidth / 2;
            var cacheY = ValueY(turn.Tokens.Cache, _peakCost);
            var inputY = ValueY(turn.Tokens.Context, _peakCost);
            drawing.DrawRectangle(Cache, null, new Rect(left, cacheY, barWidth, PlotBottom - cacheY));
            drawing.DrawRectangle(Fresh, null, new Rect(left, inputY, barWidth, Math.Max(0, cacheY - inputY)));
            drawing.DrawRectangle(_modelColors[i], null, new Rect(x - width / 2, PlotBottom + 2, width, 4));
            var output = new Point(x, ValueY(turn.Tokens.Out, _peakCost));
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

    private void DrawContext(DrawingContext drawing)
    {
        DrawThreshold(drawing, _peakContext);



        double? previousY = null;
        for (var i = 0; i < _turns.Count; i++)
        {
            var x = PlotLeft + i * SlotWidth;
            var y = ValueY(_turns[i].Tokens.Context, _peakContext);
            if (previousY is { } last)
            {
                drawing.DrawLine(ContextPen, new Point(x, last), new Point(x, y));
            }
            drawing.DrawLine(ContextPen, new Point(x, y), new Point(x + SlotWidth, y));
            previousY = y;
        }
    }

    private double PlotWidth => Math.Max(0, ActualWidth - 2 * PlotLeft);
    private double SlotWidth => PlotWidth / _turns.Count;
    private double CenterX(int index) => PlotLeft + (index + 0.5) * SlotWidth;
    private static double ValueY(long value, long maximum) =>
        PlotBottom - (PlotBottom - PlotTop) * Math.Clamp((double)value / maximum, 0, 1);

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
        var capacity = _capacity ?? QuotaCapacityCalibrator.StartingPool(_provider);
        var cost = capacity.Estimate(QuotaCapacityEstimate.WeightTokens(_provider, tokens, turn.Model));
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
        return $"#{index + 1} · {time} · {SessionPopupText.Model(_provider, turn.Model, _strings)}\n" +
            $"{labels.Fresh} {SessionPopupText.Number(tokens.Fresh, _strings)} · " +
            $"{labels.Cache} {SessionPopupText.Number(tokens.Cache, _strings)} · " +
            $"{labels.Output} {SessionPopupText.Number(tokens.Out, _strings)}\n" +
            (_provider == AiProvider.Codex ? "" : SessionPopupText.Cost(cost, _strings, _windows, prefix: "~") + " ") +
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

    private void ShowTurn(int index)
    {
        if (_hovered == index)
        {
            return;
        }

        _hovered = index;
        _tooltip.IsOpen = false;
        if (index >= 0)
        {
            _tipBody.Text = TipText(index);
            _tooltip.IsOpen = true;
        }
        InvalidateVisual();
    }
}
