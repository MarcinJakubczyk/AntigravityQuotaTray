using AntigravityQuotaTray.UI;
using System.Drawing;
using System.Globalization;
using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;

namespace AntigravityQuotaTray.Tray;

internal readonly record struct SessionSparkBars(int First, int Second, int Third, int Fourth, int Fifth)
{
    public int this[int index] => index switch
    {
        0 => First,
        1 => Second,
        2 => Third,
        3 => Fourth,
        4 => Fifth,
        _ => throw new ArgumentOutOfRangeException(nameof(index))
    };
}

internal readonly record struct SessionIconKey(
    SessionIconStyle Style, string ContextLabel, Color ContextColor, int CachePercent,
    CacheWarmthState Warmth, Color ActivityColor, SessionSparkBars SparkBars, bool IsRunning, int ContextFill = 0,
    int ActiveCount = 0);

internal static class SessionTrayState
{
    private static readonly TimeSpan ThroughputWindow = TimeSpan.FromSeconds(12);

    public static ConversationSession? SelectSession(IReadOnlyList<ConversationSession> sessions)
    {
        ConversationSession? selected = null;
        foreach (var session in sessions)
        {
            if (selected is null ||
                (session.IsRunning && !selected.IsRunning) ||
                (session.IsRunning == selected.IsRunning && session.LastActivityUtc > selected.LastActivityUtc))
            {
                selected = session;
            }
        }

        return selected;
    }

    public static (ConversationSession? Session, int ActiveCount) SelectIconSession(IReadOnlyList<ConversationSession> sessions)
    {
        ConversationSession? highestContext = null;
        var activeCount = 0;
        foreach (var session in sessions)
        {
            if (!session.IsRunning)
            {
                continue;
            }

            activeCount++;
            if (highestContext is null || session.ContextTokens > highestContext.ContextTokens ||
                (session.ContextTokens == highestContext.ContextTokens && session.LastActivityUtc > highestContext.LastActivityUtc))
            {
                highestContext = session;
            }
        }

        return (highestContext ?? SelectSession(sessions), activeCount);
    }

    public static SessionIconKey GetIconKey(SessionIconStyle style, ConversationSession? session, int activeCount = 0)
    {
        var context = session?.ContextTokens ?? 0;
        var isRunning = session?.IsRunning == true;
        return new SessionIconKey(
            style,
            style == SessionIconStyle.ContextNumberWithCacheBar ? FormatContext(context) : "",
            style == SessionIconStyle.TokenSparkBars && activeCount < 2 ? Color.Empty : ContextColor(context),
            style == SessionIconStyle.ContextNumberWithCacheBar ? GetCachePercent(session) : 0,
            style == SessionIconStyle.ContextFireIceRing ? session?.CacheWarmth ?? CacheWarmthState.Cold : default,
            isRunning ? GetActivityColor(session!) : Color.Empty,
            style == SessionIconStyle.TokenSparkBars ? GetSparkBars(session) : default,
            isRunning,
            style == SessionIconStyle.ContextFireIceRing ? (int)Math.Clamp(context / (SessionAnalysisRules.HeavyContextThreshold / 100), 0, 100) : 0,
            activeCount >= 2 ? activeCount : 0);
    }

    public static string FormatContext(long tokens)
    {
        if (tokens <= 0)
        {
            return "—";
        }

        if (tokens < 1_000)
        {
            return tokens.ToString(CultureInfo.InvariantCulture);
        }

        return tokens < 1_000_000
            ? FormattableString.Invariant($"{tokens / 1_000.0:0}k")
            : FormattableString.Invariant($"{tokens / 1_000_000.0:0.#}m");
    }

    private static Color ContextColor(long tokens)
    {
        var color = SessionPopupWindow.ContextColor(tokens).Color;
        return Color.FromArgb(color.R, color.G, color.B);
    }

    public static int GetCachePercent(ConversationSession? session)
    {
        if (session is not null)
        {
            for (var i = session.Turns.Count - 1; i >= 0; i--)
            {
                var tokens = session.Turns[i].Tokens;
                if (tokens.Context > 0)
                {
                    return (int)Math.Round(100 * Math.Clamp(tokens.CacheHit, 0, 1));
                }
            }
        }

        return 0;
    }

    public static string ModelName(ConversationSession session)
    {
        var model = session.Log.CurrentModel;
        return string.IsNullOrWhiteSpace(model) ? session.Provider.ToString() :
            session.Provider == AiProvider.Codex ? model : ModelNameFormatter.Parse(model).DisplayName;
    }

    public static string Status(ConversationSession session, StringBundle strings)
    {
        if (session.IsRunning)
        {
            return strings.DescribeSessionRunState(session.RunState);
        }

        if (session.IsWaitingForToolResult)
        {
            return strings.SessionWaitingForToolResult;
        }

        var status = strings.DescribeCacheState(session.CacheWarmth);
        return session.CacheTtl is { } ttl && ttl > TimeSpan.Zero
            ? FormattableString.Invariant($"{status} ({(int)ttl.TotalMinutes}:{ttl.Seconds:00})")
            : status;
    }

    public static string ContextAndCache(ConversationSession session) =>
        FormattableString.Invariant($"{FormatContext(session.ContextTokens)} ctx · Cache {GetCachePercent(session)}%");

    public static string EstimatedCost(ConversationSession session, StringBundle strings) =>
        "~" + strings.FormatSessionFiveHourCost(session.Cost.FiveHourPercent);

    public static string BuildTooltip(ConversationSession? session, StringBundle strings, QuotaWindows windows = QuotaWindows.Both,
        bool exactContext = false)
    {
        const int maxLength = 63;
        if (session is null)
        {
            return strings.SessionTitle;
        }

        var status = Status(session, strings);
        var context = exactContext ? SessionPopupText.Number(session.ContextTokens, strings) : FormatContext(session.ContextTokens);
        if (session.IsRunning)
        {
            var suffix = $" · {context} ctx · Cache {GetCachePercent(session)}%";
            var model = ModelName(session);
            var budget = maxLength - status.Length - suffix.Length - 3;
            if (budget < 2)
            {
                return $"{status}{suffix}"[..Math.Min(maxLength, status.Length + suffix.Length)];
            }
            if (model.Length > budget)
            {
                var end = budget - 1;
                if (char.IsHighSurrogate(model[end - 1]))
                {
                    end--;
                }

                model = model[..end] + "…";
            }

            return $"{status} ({model}){suffix}";
        }

        var cost = SessionPopupText.Cost(session.Cost, strings, SessionPopupText.ChargedWindows(windows, session.QuotaWeights),
            compact: true, prefix: "~");
        var summary = $"{status} · {context} ctx";
        return cost.Length > 0 && summary.Length + cost.Length + 3 <= maxLength ? $"{summary} · {cost}" : summary;
    }

    private static Color GetActivityColor(ConversationSession session)
    {
        if (session.Provider == AiProvider.Codex)
        {
            return Color.FromArgb(105, 239, 197);
        }

        var (r, g, b) = ModelNameFormatter.GetFamilyRgb(ModelNameFormatter.Parse(session.Log.CurrentModel).FamilyKey);
        return Color.FromArgb(r, g, b);
    }

    internal static SessionSparkBars GetSparkBars(ConversationSession? session)
    {
        if (session is null)
        {
            return default;
        }

        Span<double> costs = stackalloc double[5];
        costs.Clear();
        var count = Math.Min(session.Turns.Count, costs.Length);
        for (var i = 0; i < count; i++)
        {
            var turn = session.Turns[session.Turns.Count - count + i];
            costs[costs.Length - count + i] = QuotaCapacityEstimate.WeightTokens(session.Provider, turn.Tokens, turn.Model);
        }

        var peak = 0.0;
        foreach (var cost in costs)
        {
            peak = Math.Max(peak, cost);
        }

        return peak > 0
            ? new(BarHeight(costs[0], peak), BarHeight(costs[1], peak), BarHeight(costs[2], peak),
                BarHeight(costs[3], peak), BarHeight(costs[4], peak))
            : default;
    }

    private static int BarHeight(double cost, double peak) => cost > 0 ? Math.Max(2, (int)Math.Round(18 * cost / peak)) : 0;

    public static double GetFrameStep(ConversationSession? session, DateTimeOffset now)
    {
        if (session?.IsRunning != true)
        {
            return 0;
        }

        var cutoff = now - ThroughputWindow;
        double output = 0;
        for (var i = session.Turns.Count - 1; i >= 0; i--)
        {
            var turn = session.Turns[i];
            if (turn.TimestampUtc < cutoff)
            {
                break;
            }

            if (turn.TimestampUtc <= now)
            {
                output += turn.Tokens.Out;
            }
        }

        var tokensPerSecond = output / ThroughputWindow.TotalSeconds;
        return 1 + Math.Clamp(tokensPerSecond / 180, 0, 1.5);
    }
}
