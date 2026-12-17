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
    int ActiveCount = 0, int CacheTtlPercent = 0, bool HasSession = true)
{
    public bool HasBackgroundActivity => HasSession && !IsRunning && ActiveCount >= 1;
    public bool ShouldAnimate => IsRunning || HasBackgroundActivity;
}

internal static class SessionTrayState
{
    internal const double BackgroundRadarFrameStep = 0.8;
    private static readonly TimeSpan ThroughputWindow = TimeSpan.FromSeconds(12);
    private static readonly Color DefaultBackgroundActivityColor = Color.FromArgb(105, 239, 197);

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

    public static IReadOnlyList<ConversationSession> FilterTraySessions(
        SessionMonitorSnapshot snapshot, ProviderAvailability providers)
    {
        var cutoff = SessionAnalysisRules.Cutoff(snapshot.TimestampUtc, SessionWindow.Last30Minutes);
        return snapshot.Sessions
            .Where(session => !session.Log.IsArchived &&
                SessionPopupState.Includes(providers, session.Provider) &&
                session.LastActivityUtc <= snapshot.TimestampUtc &&
                (session.IsRunning || session.CacheTtl > TimeSpan.Zero || session.LastActivityUtc >= cutoff))
            .ToArray();
    }

    public static ConversationSession? ResolveForegroundSession(
        SessionMonitorSnapshot snapshot, ProviderAvailability providers, ForegroundChat? foreground)
    {
        if (SessionPopupState.ForegroundSession(snapshot, foreground) is not { } key ||
            !SessionPopupState.Includes(providers, key.Provider))
        {
            return null;
        }

        return snapshot.Sessions.FirstOrDefault(session => SessionKey.From(session) == key);
    }

    public static (ConversationSession? Session, int ActiveCount) SelectIconSession(
        IReadOnlyList<ConversationSession> sessions, SessionIconStyle style, ConversationSession? foreground = null)
    {
        ConversationSession? highestContext = null;
        ConversationSession? latestWithCache = null;
        var activeCount = 0;
        foreach (var session in sessions)
        {
            if (!session.IsRunning)
            {
                if (style == SessionIconStyle.ContextFireIceRing && session.CacheTtl > TimeSpan.Zero &&
                    (latestWithCache is null || session.LastActivityUtc > latestWithCache.LastActivityUtc))
                {
                    latestWithCache = session;
                }

                continue;
            }

            activeCount++;
            if (highestContext is null || session.ContextTokens > highestContext.ContextTokens ||
                (session.ContextTokens == highestContext.ContextTokens && session.LastActivityUtc > highestContext.LastActivityUtc))
            {
                highestContext = session;
            }
        }

        return (foreground ?? highestContext ?? latestWithCache ?? SelectSession(sessions), activeCount);
    }

    public static Color? GetBackgroundActivityColor(IReadOnlyList<ConversationSession> sessions)
    {
        ConversationSession? highestContext = null;
        foreach (var session in sessions)
        {
            if (!session.IsRunning)
            {
                continue;
            }

            if (highestContext is null || session.ContextTokens > highestContext.ContextTokens ||
                (session.ContextTokens == highestContext.ContextTokens && session.LastActivityUtc > highestContext.LastActivityUtc))
            {
                highestContext = session;
            }
        }

        return highestContext is not null ? GetActivityColor(highestContext) : null;
    }

    public static SessionIconKey GetIconKey(
        SessionIconStyle style, ConversationSession? session, int activeCount = 0, Color? backgroundActivityColor = null)
    {
        if (session is null)
        {
            return new SessionIconKey(style, "", Color.Empty, 0, default, Color.Empty, default, false, 0, 0, 0, HasSession: false);
        }

        var context = session.ContextTokens;
        var isRunning = session.IsRunning;
        var visibleActiveCount = isRunning ? (activeCount >= 2 ? activeCount : 0) : Math.Max(0, activeCount);
        var hasBackgroundActivity = !isRunning && visibleActiveCount >= 1;
        var isRing = style == SessionIconStyle.ContextFireIceRing;
        var cacheTtlPercent = isRing && !isRunning && session.CacheTtl is { } ttl
            ? (int)Math.Ceiling(100 * Math.Clamp(ttl / SessionAnalysisRules.CacheLifetime, 0, 1))
            : 0;
        return new SessionIconKey(
            style,
            style == SessionIconStyle.ContextNumberWithCacheBar ? FormatContext(context) : "",
            style == SessionIconStyle.TokenSparkBars && visibleActiveCount == 0 ? Color.Empty : ContextColor(context),
            style == SessionIconStyle.ContextNumberWithCacheBar ? GetCachePercent(session) : 0,
            isRing ? session.CacheWarmth : default,
            isRunning ? GetActivityColor(session) : hasBackgroundActivity ? backgroundActivityColor ?? DefaultBackgroundActivityColor : Color.Empty,
            style == SessionIconStyle.TokenSparkBars ? GetSparkBars(session) : default,
            isRunning,
            isRing ? ContextLevel(session).Percent : 0,
            visibleActiveCount,
            cacheTtlPercent,
            HasSession: true);
    }

    internal static (long Window, int Percent, bool Estimated) ContextLevel(ConversationSession session)
    {
        var estimated = session.Log.ContextWindow is not > 0;
        var window = estimated
            ? session.Log.EstimatedContextWindow ?? (session.Provider == AiProvider.Codex ? 258_400L : 524_288L)
            : session.Log.ContextWindow.GetValueOrDefault();
        var percent = !estimated && session.ContextTokens >= window ? 100
            : (int)Math.Clamp(Math.Round(100d * session.ContextTokens / window), 0, 99);
        return (window, percent, estimated);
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
