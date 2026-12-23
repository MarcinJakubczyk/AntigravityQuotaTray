using AntigravityQuotaTray.Models;
using static AntigravityQuotaTray.Services.QuotaCapacityCalibrator;

namespace AntigravityQuotaTray.Services;

internal static class SessionReceiptBuilder
{
    internal static ConversationSession Build(SessionTelemetryLog log, Calibration calibration,
        IReadOnlyList<SessionDelegationMatcher.Delegation> links, DateTimeOffset now, CacheProfile? profile = null)
    {
        var estimate = calibration.Capacities[log.Provider];
        var turnsByPrompt = log.Turns.ToLookup(turn => turn.PromptIndex);
        var (sessionTokens, sessionWeight) = Sum(log.Turns, estimate);
        var isCodex = log.Provider == AiProvider.Codex;
        var promptIndices = log.Prompts.Select(prompt => prompt.Index).ToHashSet();
        var unattributed = log.Turns.Where(turn => turn.PromptIndex is not { } index || !promptIndices.Contains(index));
        var sessionPrepaid = !isCodex && calibration.UnattributedSessionCredits.TryGetValue(log.Id, out var unattributedCredits)
            ? unattributedCredits.Combine(estimate)
            : default;
        var sessionCost = isCodex ? calibration.Codex.Cost(calibration.Codex.Weights(unattributed), default) :
            estimate.Estimate(Math.Max(0, Sum(unattributed, estimate).Weight - sessionPrepaid.CreditWeight));
        var receipts = new List<UserPromptReceipt>(log.Prompts.Count);

        foreach (var prompt in log.Prompts)
        {
            var turns = turnsByPrompt[prompt.Index].ToArray();
            var (tokens, weight) = Sum(turns, estimate);
            var observed = calibration.Observations.GetValueOrDefault(new ReceiptKey(log.Provider, log.Id, prompt.Index));
            QuotaWeights? quotaWeights = isCodex ? calibration.Codex.Weights(turns) : null;
            var prepaid = !isCodex && calibration.CreditObservations.TryGetValue(new ReceiptKey(log.Provider, log.Id, prompt.Index), out var observedCredits)
                ? observedCredits.Combine(estimate)
                : default;
            var cost = quotaWeights is { } scoped ? calibration.Codex.Cost(scoped, observed) :
                observed.Combine(weight - prepaid.CreditWeight, estimate);
            sessionCost = new QuotaCost(sessionCost.FiveHourPercent + cost.FiveHourPercent,
                sessionCost.WeeklyPercent + cost.WeeklyPercent);
            if (prepaid.HasUsage)
            {
                sessionPrepaid = new PrepaidCreditCost(
                    sessionPrepaid.Credits + prepaid.Credits,
                    sessionPrepaid.ObservedCredits + prepaid.ObservedCredits,
                    sessionPrepaid.ObservedWeight + prepaid.ObservedWeight,
                    sessionPrepaid.CreditWeight + prepaid.CreditWeight);
            }
            receipts.Add(new UserPromptReceipt(prompt, turns.Length, tokens, weight, cost, observed.FiveHourWeight > 0,
                observed.WeeklyWeight > 0, sessionWeight == 0 ? 0 : weight / sessionWeight,
                Tags(turns, tokens, cost, prompt.CompletedUtc.HasValue), Summaries(log, links, prompt.Index))
            {
                ObservedFiveHourWeight = observed.FiveHourWeight,
                ObservedWeeklyWeight = observed.WeeklyWeight,
                QuotaWeights = quotaWeights,
                PrepaidCredits = prepaid
            });
        }

        var byIndex = receipts.ToDictionary(receipt => receipt.Prompt.Index);
        TurnCost EstimateTurn(SessionTurn turn)
        {
            var weight = estimate.Weight(turn.Tokens, turn.Model);
            if (!isCodex && calibration.TurnCredits.TryGetValue(turn, out var credits))
            {
                return new(null, null, credits > 0 ? credits : estimate.EstimateCredits(weight));
            }

            // Apportion each receipt only across turns charged to the same window.
            var receipt = turn.PromptIndex is { } index ? byIndex.GetValueOrDefault(index) : null;
            if (isCodex)
            {
                double? Share(WindowAttribution window, double? total, double? percent) =>
                    !window.Contains(turn.TimestampUtc) ? null :
                    total is > 0 ? percent * weight / total : weight * window.PercentPerWeight;
                return new(
                    Share(calibration.Codex.FiveHour, receipt?.QuotaWeights?.FiveHour, receipt?.Cost.FiveHourPercent),
                    Share(calibration.Codex.Weekly, receipt?.QuotaWeights?.Weekly, receipt?.Cost.WeeklyPercent));
            }

            var quotaWeight = receipt is null ? 0 : receipt.WeightedTokens - receipt.PrepaidCredits.CreditWeight;
            var cost = receipt is not null && quotaWeight > 0
                ? new QuotaCost(receipt.Cost.FiveHourPercent * weight / quotaWeight, receipt.Cost.WeeklyPercent * weight / quotaWeight)
                : estimate.Estimate(weight);
            return new(cost.FiveHourPercent, cost.WeeklyPercent);
        }

        profile ??= CacheProfile.Default;
        var (warmth, ttl) = SessionAnalysisRules.Cache(log, now, profile);
        return new ConversationSession(log, SessionAnalysisRules.RunState(log, now), warmth, ttl, log.ContextTokens,
            sessionTokens, sessionWeight, sessionCost, receipts.AsReadOnly(), Summaries(log, links))
        {
            QuotaWeights = isCodex ? calibration.Codex.Weights(log.Turns) : null,
            PrepaidCredits = sessionPrepaid,
            CacheProfile = profile,
            Capacity = estimate,
            TurnCosts = log.Turns.Select(EstimateTurn).ToArray()
        };
    }

    private static (SessionTokenUsage Tokens, double Weight) Sum(IEnumerable<SessionTurn> turns, QuotaCapacityEstimate estimate)
    {
        var tokens = new SessionTokenUsage();
        var weight = 0.0;
        foreach (var turn in turns)
        {
            tokens += turn.Tokens;
            weight += estimate.Weight(turn.Tokens, turn.Model);
        }

        return (tokens, weight);
    }

    private static IReadOnlyList<PromptCostTag> Tags(SessionTurn[] turns, SessionTokenUsage tokens, QuotaCost cost,
        bool complete)
    {
        var tags = new List<PromptCostTag>();
        if (complete && cost.FiveHourPercent >= SessionAnalysisRules.HeavyPromptPercent)
        {
            tags.Add(PromptCostTag.HeavyPrompt);
        }

        if (turns.Any(turn => turn.Tokens.Context >= SessionAnalysisRules.HeavyContextThreshold))
        {
            tags.Add(PromptCostTag.HeavyContext);
        }

        if (turns.Any(turn => turn.CacheBust))
        {
            tags.Add(PromptCostTag.ModelSwitch);
        }

        if (turns.Any(SessionAnalysisRules.ColdMiss))
        {
            tags.Add(PromptCostTag.ColdCache);
        }

        if (turns.Length > SessionAnalysisRules.WasteLoopThreshold && turns.Any(HasToolsOrHighEffort))
        {
            tags.Add(PromptCostTag.ToolLoop);
        }

        if (tokens.CacheHit >= SessionAnalysisRules.HighCacheHit)
        {
            tags.Add(PromptCostTag.HighCacheHit);
        }

        return tags.AsReadOnly();
    }

    internal static bool HasToolsOrHighEffort(SessionTurn turn) =>
        turn.ToolCalls is { Count: > 0 } ||
        (turn.Effort?.Contains("xhigh", StringComparison.OrdinalIgnoreCase) ?? false) ||
        (turn.Model?.Contains("xhigh", StringComparison.OrdinalIgnoreCase) ?? false);

    private static IReadOnlyList<LinkedDelegationSummary> Summaries(SessionTelemetryLog log,
        IReadOnlyList<SessionDelegationMatcher.Delegation> links, int? promptIndex = null)
    {
        var summaries = new List<LinkedDelegationSummary>();
        foreach (var link in links)
        {
            if (ReferenceEquals(link.Source, log) && (promptIndex is null || link.PromptIndex == promptIndex))
            {
                summaries.Add(new LinkedDelegationSummary(link.Target.Provider, link.Target.Id, link.Target.Title, true));
            }

            if (ReferenceEquals(link.Target, log) && (promptIndex is null || promptIndex == log.Prompts.FirstOrDefault()?.Index))
            {
                summaries.Add(new LinkedDelegationSummary(link.Source.Provider, link.Source.Id, link.Source.Title, false));
            }
        }

        return Array.AsReadOnly(summaries.Distinct().ToArray());
    }
}

