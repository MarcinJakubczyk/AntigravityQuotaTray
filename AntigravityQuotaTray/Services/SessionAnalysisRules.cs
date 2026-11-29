using AntigravityQuotaTray.Models;

namespace AntigravityQuotaTray.Services;

internal static class SessionAnalysisRules
{
    internal const long CacheContextThreshold = 25_000;
    internal const long CompactionThreshold = 80_000;
    internal const long HeavyContextThreshold = 100_000;
    internal const int WasteLoopThreshold = 15;
    internal const double HeavyPromptPercent = 2.5;
    internal const double HighCacheHit = 0.8;
    internal static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(3);
    internal static readonly TimeSpan CoolingAfter = TimeSpan.FromMinutes(4);
    internal static readonly TimeSpan ColdGap = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(5.5);

    internal static DateTimeOffset Cutoff(DateTimeOffset now, SessionWindow window) => window switch
    {
        SessionWindow.Last5Minutes => now.AddMinutes(-5),
        SessionWindow.Last10Minutes => now.AddMinutes(-10),
        SessionWindow.Last15Minutes => now.AddMinutes(-15),
        SessionWindow.Last30Minutes => now.AddMinutes(-30),
        SessionWindow.Last2Hours => now.AddHours(-2),
        SessionWindow.Last24Hours => now.AddHours(-24),
        _ => throw new ArgumentOutOfRangeException(nameof(window))
    };

    internal static bool ColdMiss(SessionTurn turn) =>
        turn.SincePreviousTurn > ColdGap && turn.Tokens.Context > 0 && turn.Tokens.Cache == 0;

    internal static SessionRunState RunState(SessionTelemetryLog log, DateTimeOffset now) =>
        now - log.LastActivityUtc >= StaleAfter ? SessionRunState.Idle : log.RunState;

    internal static ConversationSession AtTime(ConversationSession session, DateTimeOffset now)
    {
        var (warmth, ttl) = Cache(session.Log, now);
        return session with { RunState = RunState(session.Log, now), CacheWarmth = warmth, CacheTtl = ttl };
    }

    internal static (CacheWarmthState Warmth, TimeSpan? Ttl) Cache(SessionTelemetryLog log, DateTimeOffset now)
    {
        if (log.LastCacheActivityUtc is not { } timestamp || log.CacheInvalidated)
        {
            return (CacheWarmthState.Cold, log.ContextTokens >= CacheContextThreshold ? TimeSpan.Zero : null);
        }

        var elapsed = now > timestamp ? now - timestamp : TimeSpan.Zero;
        var warmth = elapsed <= CoolingAfter ? CacheWarmthState.Hot :
            elapsed <= CacheLifetime ? CacheWarmthState.Cooling : CacheWarmthState.Cold;
        var ttl = elapsed < CacheLifetime ? CacheLifetime - elapsed : TimeSpan.Zero;
        return (warmth, log.ContextTokens >= CacheContextThreshold ? ttl : null);
    }
}

