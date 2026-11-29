using AntigravityQuotaTray.Models;

namespace AntigravityQuotaTray.Services;

public sealed class SessionCostAdvisor
{
    public IReadOnlyList<SessionAdvice> Evaluate(ConversationSession session, QuotaCapacityEstimate capacity)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(capacity);
        if (session.Provider != capacity.Provider)
        {
            throw new ArgumentException("The capacity estimate must match the session provider.", nameof(capacity));
        }

        var advice = new List<SessionAdvice>();
        if (session.CacheTtl.HasValue)
        {
            advice.Add(CacheAdvice(session, capacity));
        }

        var latest = session.Turns.LastOrDefault();
        if (latest is not null)
        {
            var turnCost = capacity.Estimate(QuotaCapacityEstimate.WeightTokens(session.Provider, latest.Tokens, latest.Model));
            if (latest.CacheBust)
            {
                advice.Add(new SessionAdvice(SessionAdviceKind.ModelSwitch,
                    "The model changed and reloaded the context without a cache hit.", latest.Tokens, turnCost, latest.PromptIndex));
            }

            if (!session.Log.IsNonInteractive && session.ContextTokens >= SessionAnalysisRules.HeavyContextThreshold)
            {
                advice.Add(new SessionAdvice(SessionAdviceKind.HeavyContext, "Consider /compact before the next request.",
                    latest.Tokens, turnCost, latest.PromptIndex));
            }

            if (latest.Tokens.CacheHit >= SessionAnalysisRules.HighCacheHit)
            {
                advice.Add(new SessionAdvice(SessionAdviceKind.HighCacheHit, "At least 80% of the input came from cache.",
                    latest.Tokens, turnCost, latest.PromptIndex));
            }
        }

        var latestReceipt = session.Receipts.LastOrDefault();
        if (latestReceipt is not null)
        {
            if (latestReceipt.Prompt.CompletedUtc.HasValue && latestReceipt.Cost.FiveHourPercent >= SessionAnalysisRules.HeavyPromptPercent)
            {
                advice.Add(new SessionAdvice(SessionAdviceKind.HeavyPrompt, "This request used at least 2.5% of the five-hour limit.",
                    latestReceipt.Tokens, latestReceipt.Cost, latestReceipt.Prompt.Index));
            }

            var threshold = latestReceipt.StepCount switch { >= 75 => 75, >= 40 => 40, >= 20 => 20, _ => 0 };
            if (session.IsRunning && latestReceipt.Prompt.CompletedUtc is null && threshold > 0 &&
                session.Turns.Any(turn => turn.PromptIndex == latestReceipt.Prompt.Index && turn.ToolCalls is { Count: > 0 }))
            {
                advice.Add(new SessionAdvice(SessionAdviceKind.ToolLoop,
                    FormattableString.Invariant($"The active tool loop has reached {threshold} steps."),
                    latestReceipt.Tokens, latestReceipt.Cost, latestReceipt.Prompt.Index, threshold));
            }
        }

        return advice.AsReadOnly();
    }

    private static SessionAdvice CacheAdvice(ConversationSession session, QuotaCapacityEstimate capacity)
    {
        var (kind, message) = session.CacheWarmth switch
        {
            CacheWarmthState.Hot => (SessionAdviceKind.CacheHot, "The prompt cache is warm."),
            CacheWarmthState.Cooling => (SessionAdviceKind.CacheCooling, "The prompt cache is nearing expiry."),
            _ => (SessionAdviceKind.CacheCold, "Resuming may reload the context as fresh input.")
        };
        return new SessionAdvice(kind, message, new SessionTokenUsage(session.ContextTokens, 0, 0),
            ResumeCost(session, capacity), EstimatedFreshTokens: session.ContextTokens);
    }

    internal static QuotaCost ResumeCost(ConversationSession session, QuotaCapacityEstimate capacity)
    {
        var context = session.ContextTokens;
        var model = session.Log.CurrentModel;
        var cold = new SessionTokenUsage(context, 0, 0);
        var hot = new SessionTokenUsage(0, context, 0);
        var difference = QuotaCapacityEstimate.WeightTokens(session.Provider, cold, model) -
            QuotaCapacityEstimate.WeightTokens(session.Provider, hot, model);
        return capacity.Estimate(difference);
    }
}
