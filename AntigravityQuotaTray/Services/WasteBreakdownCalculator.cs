using AntigravityQuotaTray.Models;

namespace AntigravityQuotaTray.Services;

public sealed record WasteSlice<TKey>(
    TKey Key, SessionTokenUsage Tokens, double WeightedTokens, double Share,
    IReadOnlyDictionary<AiProvider, QuotaCost> CostByProvider) where TKey : notnull;

public sealed record WasteBreakdown(
    IReadOnlyList<WasteSlice<WasteCategory>> ByCategory,
    IReadOnlyList<WasteSlice<string>> ByModel,
    IReadOnlyList<WasteSlice<SessionWeight>> BySessionWeight,
    IReadOnlyList<WasteSlice<AiProvider>> ByProvider);

public sealed class WasteBreakdownCalculator
{
    public WasteBreakdown Calculate(IEnumerable<SessionTelemetryLog> sessions, WasteWindow window, DateTimeOffset now,
        IReadOnlyDictionary<AiProvider, QuotaCapacityEstimate> capacities)
    {
        var cutoff = now - WindowLength(window);
        var usage = sessions.SelectMany(session => Classify(session, cutoff, now,
            capacities.GetValueOrDefault(session.Provider) ?? QuotaCapacityCalibrator.StartingPool(session.Provider))).ToArray();
        var total = usage.Sum(entry => entry.Weight);
        return new WasteBreakdown(
            Summarize(usage, entry => entry.Category, total, capacities),
            Summarize(usage, entry => entry.Model, total, capacities),
            Summarize(usage, entry => entry.SessionWeight, total, capacities),
            Summarize(usage, entry => entry.Provider, total, capacities));
    }

    internal static TimeSpan WindowLength(WasteWindow window) => TimeSpan.FromDays(window switch
    {
        WasteWindow.Last24Hours => 1,
        WasteWindow.Last7Days => 7,
        WasteWindow.Last21Days => 21,
        _ => throw new ArgumentOutOfRangeException(nameof(window))
    });

    private static IEnumerable<Usage> Classify(SessionTelemetryLog session, DateTimeOffset start, DateTimeOffset end,
        QuotaCapacityEstimate capacity)
    {
        var indexed = session.Turns.Where(turn => turn.TimestampUtc <= end).ToArray();
        var size = ClassifyWeight(indexed.Sum(turn => turn.Tokens.Total));
        foreach (var group in indexed.GroupBy(turn => turn.PromptIndex))
        {
            var step = 0;
            var loop = false;
            long? promptStartContext = null;
            foreach (var turn in group)
            {
                step++;
                promptStartContext ??= turn.Tokens.Context;
                loop |= SessionReceiptBuilder.HasToolsOrHighEffort(turn);
                var weight = capacity.Weight(turn.Tokens, turn.Model);
                if (turn.TimestampUtc >= start && weight > 0)
                {
                    var longLoop = step > SessionAnalysisRules.WasteLoopThreshold && loop;
                    yield return new Usage(session.Provider, turn.Tokens, weight, ModelLabel(session.Provider, turn),
                        size, ClassifyTurn(turn, longLoop, loop, session.IsNonInteractive, promptStartContext.Value));
                }
            }
        }
    }

    private static WasteCategory ClassifyTurn(SessionTurn turn, bool longLoop, bool hasToolsOrHighEffort, bool nonInteractive, long promptStartContext)
    {
        // Attribute each turn once. A known cache bust takes precedence over a generic context warning.
        if (turn.CacheBust)
        {
            return WasteCategory.ModelSwitch;
        }

        if (SessionAnalysisRules.ColdMiss(turn))
        {
            return WasteCategory.ColdCache;
        }

        if (turn.Tokens.Context > SessionAnalysisRules.CompactionThreshold)
        {
            // Non-interactive runs (codex exec / subagents) have no /compact command, and prompts that started
            // at <=80k only crossed the threshold mid-turn because of in-flight tool execution rather than a
            // missing /compact before the request was sent.
            if (nonInteractive)
            {
                return longLoop || hasToolsOrHighEffort ? WasteCategory.ToolLoop : WasteCategory.Optimal;
            }

            if (hasToolsOrHighEffort && promptStartContext <= SessionAnalysisRules.CompactionThreshold)
            {
                return WasteCategory.ToolLoop;
            }

            return WasteCategory.NeedsCompaction;
        }

        return longLoop ? WasteCategory.ToolLoop : WasteCategory.Optimal;
    }

    private static SessionWeight ClassifyWeight(long tokens) => tokens switch
    {
        < 50_000 => SessionWeight.Under50k,
        < 100_000 => SessionWeight.From50kTo100k,
        <= 250_000 => SessionWeight.From100kTo250k,
        _ => SessionWeight.Over250k
    };

    private static string ModelLabel(AiProvider provider, SessionTurn turn)
    {
        var model = provider == AiProvider.Codex ? turn.Model ?? "Unknown" : ModelNameFormatter.Parse(turn.Model).DisplayName;
        return string.IsNullOrWhiteSpace(turn.Effort) || model.Contains(turn.Effort, StringComparison.OrdinalIgnoreCase)
            ? model : $"{model} ({turn.Effort})";
    }

    private static IReadOnlyList<WasteSlice<TKey>> Summarize<TKey>(Usage[] usage, Func<Usage, TKey> key,
        double total, IReadOnlyDictionary<AiProvider, QuotaCapacityEstimate> capacities) where TKey : notnull =>
        Array.AsReadOnly(usage.GroupBy(key).Select(group =>
        {
            var tokens = group.Aggregate(new SessionTokenUsage(), (sum, entry) => sum + entry.Tokens);
            var weight = group.Sum(entry => entry.Weight);
            var costs = group.GroupBy(entry => entry.Provider).ToDictionary(byProvider => byProvider.Key,
                byProvider => (capacities.GetValueOrDefault(byProvider.Key) ?? QuotaCapacityCalibrator.StartingPool(byProvider.Key))
                    .Estimate(byProvider.Sum(entry => entry.Weight)));
            return new WasteSlice<TKey>(group.Key, tokens, weight, weight / total,
                new System.Collections.ObjectModel.ReadOnlyDictionary<AiProvider, QuotaCost>(costs));
        }).OrderByDescending(slice => slice.WeightedTokens).ToArray());

    private sealed record Usage(AiProvider Provider, SessionTokenUsage Tokens, double Weight, string Model,
        SessionWeight SessionWeight, WasteCategory Category);
}

