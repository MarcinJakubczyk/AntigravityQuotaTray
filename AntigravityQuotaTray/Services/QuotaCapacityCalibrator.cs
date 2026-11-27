using AntigravityQuotaTray.Models;

namespace AntigravityQuotaTray.Services;

public sealed class QuotaCapacityCalibrator
{
    public static QuotaCapacityEstimate StartingPool(AiProvider provider) => provider switch
    {
        AiProvider.Antigravity => new(provider, 2_000_000, 10_000_000),
        AiProvider.Codex => new(provider, 1_000_000, 5_000_000),
        _ => throw new ArgumentOutOfRangeException(nameof(provider))
    };

    public IReadOnlyDictionary<AiProvider, QuotaCapacityEstimate> Calibrate(
        IEnumerable<SessionTelemetryLog> sessions, IEnumerable<HistoryPoint> history) =>
        Analyze(sessions, history).Capacities;

    internal static Calibration Analyze(IEnumerable<SessionTelemetryLog> sessions, IEnumerable<HistoryPoint> history)
    {
        var logs = sessions.ToArray();
        var points = history.OrderBy(point => point.T).ToArray();
        var weighted = logs.SelectMany(session => session.Turns.Select(turn =>
                new WeightedTurn(session.Provider, session.Id, turn,
                    QuotaCapacityEstimate.WeightTokens(session.Provider, turn.Tokens, turn.Model))))
            .Where(turn => turn.Weight > 0).OrderBy(turn => turn.Turn.TimestampUtc).ToArray();
        var observations = new Dictionary<ReceiptKey, ObservedCost>();
        var capacities = new Dictionary<AiProvider, QuotaCapacityEstimate>();
        foreach (var provider in Enum.GetValues<AiProvider>())
        {
            var providerTurns = weighted.Where(turn => turn.Provider == provider).ToArray();
            var fiveHour = new List<double>();
            var weekly = new List<double>();
            if (provider == AiProvider.Antigravity)
            {
                AddHistorySamples(points, providerTurns, fiveHour, weekly, observations);
            }
            else
            {
                var quotas = logs.Where(log => log.Provider == provider).SelectMany(log => log.QuotaReadings).ToArray();
                AddSamples(quotas.Select(quota => ToPoint(quota.TimestampUtc, quota.FiveHour)), providerTurns,
                    TimeSpan.FromHours(5), fiveHour, observations, weekly: false);
                AddSamples(quotas.Select(quota => ToPoint(quota.TimestampUtc, quota.Weekly)), providerTurns,
                    TimeSpan.FromDays(7), weekly, observations, weekly: true);
            }

            var basis = StartingPool(provider);
            capacities[provider] = new QuotaCapacityEstimate(provider,
                Median(fiveHour, basis.Estimated5hPoolWeightedTokens),
                Median(weekly, basis.EstimatedWeeklyPoolWeightedTokens), fiveHour.Count, weekly.Count);
        }

        return new Calibration(new System.Collections.ObjectModel.ReadOnlyDictionary<AiProvider, QuotaCapacityEstimate>(capacities),
            observations);
    }

    private static void AddHistorySamples(HistoryPoint[] history, WeightedTurn[] turns, List<double> fiveHour,
        List<double> weekly, Dictionary<ReceiptKey, ObservedCost> observations)
    {
        var gemini = turns.Where(turn => !IsClaude(turn.Turn.Model)).ToArray();
        var claude = turns.Where(turn => IsClaude(turn.Turn.Model)).ToArray();
        AddSamples(history.Select(p => ToPoint(p.T, p.G5, p.Gemini5hResetUtc)), gemini, TimeSpan.FromHours(5),
            fiveHour, observations, weekly: false);
        AddSamples(history.Select(p => ToPoint(p.T, p.C5, p.Claude5hResetUtc)), claude, TimeSpan.FromHours(5),
            fiveHour, observations, weekly: false);
        AddSamples(history.Select(p => ToPoint(p.T, p.Gw, p.GeminiWeeklyResetUtc)), gemini, TimeSpan.FromDays(7),
            weekly, observations, weekly: true);
        AddSamples(history.Select(p => ToPoint(p.T, p.Cw, p.ClaudeWeeklyResetUtc)), claude, TimeSpan.FromDays(7),
            weekly, observations, weekly: true);
    }

    private static bool IsClaude(string? model) =>
        ModelNameFormatter.Parse(model).FamilyKey.StartsWith("claude-", StringComparison.Ordinal) ||
        model?.StartsWith("claude", StringComparison.OrdinalIgnoreCase) == true;

    private static SamplePoint? ToPoint(DateTimeOffset time, int? remaining, DateTimeOffset? reset) =>
        remaining is >= 0 and <= 100 ? new SamplePoint(time, remaining.Value, reset) : null;

    private static SamplePoint? ToPoint(DateTimeOffset time, QuotaBucket? bucket) =>
        bucket is null ? null : new SamplePoint(time, bucket.RemainingFraction * 100,
            bucket.HasResetTime ? bucket.ResetUtc : null);

    private static void AddSamples(IEnumerable<SamplePoint?> points, WeightedTurn[] turns, TimeSpan window,
        List<double> pools, Dictionary<ReceiptKey, ObservedCost> observations, bool weekly)
    {
        SamplePoint? anchor = null;
        var first = 0;
        var last = 0;
        foreach (var end in points.OfType<SamplePoint>().OrderBy(p => p.Timestamp).DistinctBy(p => p.Timestamp))
        {
            while (last < turns.Length && turns[last].Turn.TimestampUtc <= end.Timestamp)
            {
                last++;
            }

            if (anchor is not { } start || end.Timestamp - start.Timestamp >= window ||
                end.Remaining > start.Remaining + 1e-8 ||
                (start.Reset is { } reset && (end.Timestamp >= reset ||
                    (end.Reset is { } nextReset && (nextReset - reset).Duration() > TimeSpan.FromSeconds(1)))))
            {
                anchor = end;
                first = last;
                continue;
            }

            var drop = start.Remaining - end.Remaining;
            if (drop <= 1e-8)
            {
                // Keep sub-percent usage until the next visible drop in integer-precision history.
                if (first == last)
                {
                    anchor = end;
                }

                continue;
            }

            var weight = 0.0;
            var receipt = turns.Length > first ? turns[first].Receipt : null;
            for (var i = first; i < last; i++)
            {
                weight += turns[i].Weight;
                if (receipt != turns[i].Receipt)
                {
                    receipt = null;
                }
            }

            if (weight > 0)
            {
                pools.Add(100 * weight / drop);
                // Provider readings can only be attributed directly if one prompt owns the interval.
                if (receipt is { } key)
                {
                    var cost = observations.GetValueOrDefault(key);
                    observations[key] = weekly
                        ? cost with { WeeklyPercent = cost.WeeklyPercent + drop, WeeklyWeight = cost.WeeklyWeight + weight }
                        : cost with { FiveHourPercent = cost.FiveHourPercent + drop, FiveHourWeight = cost.FiveHourWeight + weight };
                }
            }

            anchor = end;
            first = last;
        }
    }

    private static double Median(List<double> values, double fallback)
    {
        if (values.Count == 0)
        {
            return fallback;
        }

        values.Sort();
        return (values[(values.Count - 1) / 2] + values[values.Count / 2]) / 2;
    }

    private readonly record struct SamplePoint(DateTimeOffset Timestamp, double Remaining, DateTimeOffset? Reset);
    private sealed record WeightedTurn(AiProvider Provider, string SessionId, SessionTurn Turn, double Weight)
    {
        public ReceiptKey? Receipt => Turn.PromptIndex is int index ? new ReceiptKey(Provider, SessionId, index) : null;
    }

    internal readonly record struct ReceiptKey(AiProvider Provider, string SessionId, int PromptIndex);
    internal readonly record struct ObservedCost(double FiveHourPercent, double FiveHourWeight,
        double WeeklyPercent, double WeeklyWeight)
    {
        internal QuotaCost Combine(double weight, QuotaCapacityEstimate estimate) => new(
            FiveHourPercent + estimate.Estimate(Math.Max(0, weight - FiveHourWeight)).FiveHourPercent,
            WeeklyPercent + estimate.Estimate(Math.Max(0, weight - WeeklyWeight)).WeeklyPercent);
    }

    internal sealed record Calibration(IReadOnlyDictionary<AiProvider, QuotaCapacityEstimate> Capacities,
        Dictionary<ReceiptKey, ObservedCost> Observations);
}

