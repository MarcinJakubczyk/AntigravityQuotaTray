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

    internal static Calibration Analyze(IEnumerable<SessionTelemetryLog> sessions, IEnumerable<HistoryPoint> history,
        DateTimeOffset? now = null)
    {
        var logs = sessions.ToArray();
        var points = history.OrderBy(point => point.T).ToArray();
        var weighted = logs.SelectMany(session =>
        {
            var promptIndices = session.Prompts.Select(prompt => prompt.Index).ToHashSet();
            return session.Turns.Select(turn => new WeightedTurn(session.Provider, session.Id, turn,
                QuotaCapacityEstimate.WeightTokens(session.Provider, turn.Tokens, turn.Model),
                turn.PromptIndex is { } index && promptIndices.Contains(index)
                    ? new ReceiptKey(session.Provider, session.Id, index) : null));
        })
            .Where(turn => turn.Weight > 0).OrderBy(turn => turn.Turn.TimestampUtc).ToArray();
        var observations = new Dictionary<ReceiptKey, ObservedCost>();
        var turnCredits = new Dictionary<SessionTurn, double>(ReferenceEqualityComparer.Instance);
        var creditObservations = new Dictionary<ReceiptKey, ObservedCreditCost>();
        var unattributedSessionCredits = new Dictionary<string, ObservedCreditCost>(StringComparer.OrdinalIgnoreCase);
        var capacities = new Dictionary<AiProvider, QuotaCapacityEstimate>();
        var codex = default(CodexAttribution);
        foreach (var provider in Enum.GetValues<AiProvider>())
        {
            var providerTurns = weighted.Where(turn => turn.Provider == provider).ToArray();
            var fiveHour = new List<double>();
            var weekly = new List<double>();
            var creditRates = new List<double>();
            var basis = StartingPool(provider);
            var latestActivity = providerTurns.LastOrDefault()?.Turn.TimestampUtc;
            var training = new ModelTraining(now ?? latestActivity ?? DateTimeOffset.UtcNow);
            if (provider == AiProvider.Antigravity)
            {
                AddHistorySamples(points, providerTurns, [], [], [], training);
                basis = training.Apply(basis, providerTurns);
                AddHistorySamples(points, providerTurns, fiveHour, weekly, observations);
                AddCreditSamples(points, providerTurns, creditRates, creditObservations, unattributedSessionCredits, turnCredits);
            }
            else
            {
                var readings = logs.Where(log => log.Provider == provider).SelectMany(log => log.QuotaReadings)
                    .OrderByDescending(quota => quota.TimestampUtc).ToArray();
                var current = readings.FirstOrDefault();
                var quotas = readings.TakeWhile(quota => (quota.FiveHour is null) == (current?.FiveHour is null) &&
                    (quota.Weekly is null) == (current?.Weekly is null) &&
                    (current?.PlanType is null || quota.PlanType is null || quota.PlanType == current.PlanType)).ToArray();
                // Learn across completed windows of the same plan. Attribution below stays in the current window.
                AddSamples(quotas.Select(q => ToPoint(q.TimestampUtc, q.FiveHour)), providerTurns,
                    TimeSpan.FromHours(5), [], [], false, training);
                AddSamples(quotas.Select(q => ToPoint(q.TimestampUtc, q.Weekly)), providerTurns,
                    TimeSpan.FromDays(7), [], [], true, training);
                basis = training.Apply(basis, providerTurns);
                var transition = readings.Skip(quotas.Length).FirstOrDefault()?.TimestampUtc;
                codex = new CodexAttribution(
                    AnalyzeCodexWindow(quotas, quota => quota.FiveHour, providerTurns, TimeSpan.FromHours(5),
                        transition, now, fiveHour, observations, basis.Estimated5hPoolWeightedTokens, training, weekly: false),
                    AnalyzeCodexWindow(quotas, quota => quota.Weekly, providerTurns, TimeSpan.FromDays(7),
                        transition, now, weekly, observations, basis.EstimatedWeeklyPoolWeightedTokens, training, weekly: true), basis);
            }

            capacities[provider] = new QuotaCapacityEstimate(provider,
                training.Pool(false, fiveHour, basis.Estimated5hPoolWeightedTokens),
                training.Pool(true, weekly, basis.EstimatedWeeklyPoolWeightedTokens),
                fiveHour.Count,
                weekly.Count,
                Median(creditRates, basis.EstimatedWeightedTokensPerCredit),
                creditRates.Count) { ModelRates = basis.ModelRates };
        }

        return new Calibration(new System.Collections.ObjectModel.ReadOnlyDictionary<AiProvider, QuotaCapacityEstimate>(capacities),
            observations, codex, creditObservations, unattributedSessionCredits, turnCredits);
    }

    private static WindowAttribution AnalyzeCodexWindow(SessionQuotaReading[] readings,
        Func<SessionQuotaReading, QuotaBucket?> bucket, WeightedTurn[] turns, TimeSpan duration,
        DateTimeOffset? transition, DateTimeOffset? now, List<double> pools, Dictionary<ReceiptKey, ObservedCost> observations,
        double fallback, ModelTraining training, bool weekly)
    {
        var points = readings.Select(reading => ToPoint(reading.TimestampUtc, bucket(reading))).OfType<SamplePoint>().ToArray();
        if (points.Length == 0)
        {
            return default;
        }

        var latest = points[0];
        if (latest.Reset is { } reset && now >= reset)
        {
            return default;
        }

        var current = points.TakeWhile(point => point.Timestamp > latest.Timestamp - duration &&
            (latest.Reset is null || point.Reset is null ||
                (latest.Reset.Value - point.Reset.Value).Duration() <= TimeSpan.FromSeconds(1)) &&
            point.Remaining >= latest.Remaining - 1e-8).ToArray();
        var from = latest.Reset - duration ?? current[^1].Timestamp;
        if (transition >= from)
        {
            // With no new reset time to mark the plan change, usage before the first new reading is ambiguous.
            from = current[^1].Timestamp;
        }

        var windowTurns = turns.Where(turn => turn.Turn.TimestampUtc >= from && turn.Turn.TimestampUtc <= latest.Timestamp).ToArray();
        var measured = AddSamples(current.Where(point => point.Timestamp >= from).Select(point => (SamplePoint?)point),
            windowTurns, duration, pools, observations, weekly);
        // Share only the part of the provider's total that wasn't already linked to a specific prompt.
        var budget = Math.Max(0, 100 - latest.Remaining - measured.Percent);
        var unattributed = Math.Max(0, windowTurns.Sum(turn => turn.Weight) - measured.Weight);
        var rate = unattributed > 0 ? Math.Min(100 / training.Pool(weekly, pools, fallback), budget / unattributed) : 0;
        return new WindowAttribution(from, latest.Timestamp, rate);
    }

    private static void AddHistorySamples(HistoryPoint[] history, WeightedTurn[] turns, List<double> fiveHour,
        List<double> weekly, Dictionary<ReceiptKey, ObservedCost> observations, ModelTraining? training = null)
    {
        var gemini = turns.Where(turn => !IsClaude(turn.Turn.Model)).ToArray();
        var claude = turns.Where(turn => IsClaude(turn.Turn.Model)).ToArray();
        AddSamples(history.Select(p => ToPoint(p.T, p.G5, p.Gemini5hResetUtc)), gemini, TimeSpan.FromHours(5),
            fiveHour, observations, false, training);
        AddSamples(history.Select(p => ToPoint(p.T, p.C5, p.Claude5hResetUtc)), claude, TimeSpan.FromHours(5),
            fiveHour, observations, false, training);
        AddSamples(history.Select(p => ToPoint(p.T, p.Gw, p.GeminiWeeklyResetUtc)), gemini, TimeSpan.FromDays(7),
            weekly, observations, true, training);
        AddSamples(history.Select(p => ToPoint(p.T, p.Cw, p.ClaudeWeeklyResetUtc)), claude, TimeSpan.FromDays(7),
            weekly, observations, true, training);
    }

    internal static bool IsClaude(string? model) =>
        ModelNameFormatter.Parse(model).FamilyKey.StartsWith("claude-", StringComparison.Ordinal) ||
        model?.StartsWith("claude", StringComparison.OrdinalIgnoreCase) == true ||
        model?.Contains("gpt", StringComparison.OrdinalIgnoreCase) == true;

    internal static bool IsFamilyExhausted(HistoryPoint point, bool isClaude) =>
        isClaude ? (point.C5 == 0 || point.Cw == 0) : (point.G5 == 0 || point.Gw == 0);

    internal static bool IsFamilyExhausted(QuotaSnapshot snapshot, bool isClaude) =>
        isClaude
            ? (snapshot.Claude5h?.RemainingPercent == 0 || snapshot.ClaudeWeekly?.RemainingPercent == 0)
            : (snapshot.Gemini5h?.RemainingPercent == 0 || snapshot.GeminiWeekly?.RemainingPercent == 0);

    private static void AddCreditSamples(
        HistoryPoint[] history,
        WeightedTurn[] turns,
        List<double> creditRates,
        Dictionary<ReceiptKey, ObservedCreditCost> promptCredits,
        Dictionary<string, ObservedCreditCost> unattributedCredits,
        Dictionary<SessionTurn, double> turnCredits)
    {
        HistoryPoint? anchor = null;
        var first = 0;
        var last = 0;
        foreach (var end in history.Where(p => p.Cr.HasValue).OrderBy(p => p.T).DistinctBy(p => p.T))
        {
            while (last < turns.Length && turns[last].Turn.TimestampUtc <= end.T)
            {
                last++;
            }

            if (anchor is null || end.Cr!.Value > anchor.Cr!.Value || end.T - anchor.T >= TimeSpan.FromHours(5))
            {
                anchor = end;
                first = last;
                continue;
            }

            var drop = anchor.Cr!.Value - end.Cr!.Value;
            if (drop <= 0)
            {
                if (first == last)
                {
                    anchor = end;
                }

                continue;
            }

            var intervalTurns = turns[first..last];
            var exhaustedTurns = intervalTurns.Where(t =>
            {
                var isClaude = IsClaude(t.Turn.Model);
                return IsFamilyExhausted(anchor, isClaude) || IsFamilyExhausted(end, isClaude);
            }).ToArray();
            var creditTurns = exhaustedTurns.Length > 0 ? exhaustedTurns : intervalTurns;
            var totalWeight = creditTurns.Sum(t => t.Weight);
            if (totalWeight > 0)
            {
                creditRates.Add(totalWeight / drop);
                foreach (var turn in creditTurns)
                {
                    turnCredits[turn.Turn] = drop * turn.Weight / totalWeight;
                }
                var singleKey = creditTurns[0].Receipt;
                if (singleKey is { } key && creditTurns.All(t => t.Receipt == key))
                {
                    var existing = promptCredits.GetValueOrDefault(key);
                    promptCredits[key] = existing with
                    {
                        Credits = existing.Credits + drop,
                        ObservedCredits = existing.ObservedCredits + drop,
                        ObservedWeight = existing.ObservedWeight + totalWeight,
                        AttributedWeight = existing.AttributedWeight + totalWeight
                    };
                }
                else
                {
                    foreach (var group in creditTurns.GroupBy(t => t.Receipt))
                    {
                        if (group.Key is { } receiptKey)
                        {
                            var w = group.Sum(x => x.Weight);
                            var share = drop * (w / totalWeight);
                            var existing = promptCredits.GetValueOrDefault(receiptKey);
                            promptCredits[receiptKey] = existing with
                            {
                                Credits = existing.Credits + share,
                                AttributedWeight = existing.AttributedWeight + w
                            };
                        }
                        else
                        {
                            foreach (var sessionGroup in group.GroupBy(x => x.SessionId, StringComparer.OrdinalIgnoreCase))
                            {
                                var w = sessionGroup.Sum(x => x.Weight);
                                var share = drop * (w / totalWeight);
                                var existing = unattributedCredits.GetValueOrDefault(sessionGroup.Key);
                                unattributedCredits[sessionGroup.Key] = existing with
                                {
                                    Credits = existing.Credits + share,
                                    AttributedWeight = existing.AttributedWeight + w
                                };
                            }
                        }
                    }
                }
            }

            anchor = end;
            first = last;
        }

        if (first >= turns.Length || history.Length == 0)
        {
            return;
        }

        var orderedHistory = history.OrderBy(p => p.T).ToArray();
        var latestCrPoint = orderedHistory.LastOrDefault(p => p.Cr.HasValue);
        if (latestCrPoint is not { Cr: > 0 })
        {
            return;
        }

        for (var i = first; i < turns.Length; i++)
        {
            var turn = turns[i];
            var point = orderedHistory.LastOrDefault(p => p.T <= turn.Turn.TimestampUtc) ?? orderedHistory[^1];
            if (!IsFamilyExhausted(point, IsClaude(turn.Turn.Model)) || (point.Cr ?? latestCrPoint.Cr) <= 0)
            {
                continue;
            }

            // The interval is still open. Apply the calibrated rate once available.
            turnCredits[turn.Turn] = 0;
            if (turn.Receipt is { } key)
            {
                var existing = promptCredits.GetValueOrDefault(key);
                promptCredits[key] = existing with { UnobservedWeight = existing.UnobservedWeight + turn.Weight };
            }
            else
            {
                var existing = unattributedCredits.GetValueOrDefault(turn.SessionId);
                unattributedCredits[turn.SessionId] = existing with { UnobservedWeight = existing.UnobservedWeight + turn.Weight };
            }
        }
    }

    private static SamplePoint? ToPoint(DateTimeOffset time, int? remaining, DateTimeOffset? reset) =>
        remaining is >= 0 and <= 100 ? new SamplePoint(time, remaining.Value, reset) : null;

    private static SamplePoint? ToPoint(DateTimeOffset time, QuotaBucket? bucket) =>
        bucket is null ? null : new SamplePoint(time, bucket.RemainingFraction * 100,
            bucket.HasResetTime ? bucket.ResetUtc : null);

    private static (double Percent, double Weight) AddSamples(IEnumerable<SamplePoint?> points, WeightedTurn[] turns, TimeSpan window,
        List<double> pools, Dictionary<ReceiptKey, ObservedCost> observations, bool weekly, ModelTraining? training = null)
    {
        SamplePoint? anchor = null;
        var first = 0;
        var last = 0;
        var observedPercent = 0.0;
        var observedWeight = 0.0;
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

            var model = turns.Length > first ? turns[first].Turn.Model?.Trim() : null;
            var weight = 0.0;
            var receipt = turns.Length > first ? turns[first].Receipt : null;
            for (var i = first; i < last; i++)
            {
                weight += turns[i].Weight;
                if (training != null && !string.Equals(model, turns[i].Turn.Model?.Trim(), StringComparison.OrdinalIgnoreCase))
                    model = null;
                if (receipt != turns[i].Receipt)
                {
                    receipt = null;
                }
            }

            if (weight > 0)
            {
                if (training != null)
                {
                    if (end.Remaining > 0 && end.Timestamp - start.Timestamp <= TimeSpan.FromMinutes(30))
                        training.Add(model, end.Timestamp, weekly, weight, drop);
                }
                else
                    pools.Add(100 * weight / drop);
                // Provider readings can only be attributed directly if one prompt owns the interval.
                if (training == null && receipt is { } key)
                {
                    observedPercent += drop;
                    observedWeight += weight;
                    var cost = observations.GetValueOrDefault(key);
                    observations[key] = weekly
                        ? cost with { WeeklyPercent = cost.WeeklyPercent + drop, WeeklyWeight = cost.WeeklyWeight + weight }
                        : cost with { FiveHourPercent = cost.FiveHourPercent + drop, FiveHourWeight = cost.FiveHourWeight + weight };
                }
            }

            anchor = end;
            first = last;
        }

        return (observedPercent, observedWeight);
    }

    private sealed class ModelTraining(DateTimeOffset now)
    {
        private sealed record Sample(string Model, bool Weekly, double Rate, double Support);
        private readonly List<Sample> samples = [];
        private readonly Dictionary<bool, double> referencePools = [];

        // Re-fitting the pool to old turns with today's multiplier would cancel a price change.
        public double Pool(bool weekly, List<double> pools, double fallback) =>
            pools.Count > 0 && referencePools.TryGetValue(weekly, out var reference)
                ? reference : Median(pools, fallback);

        public void Add(string? model, DateTimeOffset time, bool weekly, double weight, double drop)
        {
            if (string.IsNullOrWhiteSpace(model) || model.Equals("unknown", StringComparison.OrdinalIgnoreCase))
                return;

            // Limit the influence of a single large drop. Evidence halves every three days.
            var freshness = Math.Pow(0.5, Math.Max(0, (now - time).TotalDays) / 3);
            samples.Add(new(model, weekly, drop / weight, freshness * Math.Min(drop, 2)));
        }

        public QuotaCapacityEstimate Apply(QuotaCapacityEstimate basis, WeightedTurn[] turns)
        {
            var rates = new Dictionary<string, ModelCalibration>(StringComparer.OrdinalIgnoreCase);
            foreach (var window in samples.GroupBy(sample => sample.Weekly))
            {
                // Both counters measure the same work. Use the better supported one for each model.
                var reference = Median(window.Select(sample => sample.Rate).ToList(), 1);
                foreach (var group in window.GroupBy(sample => sample.Model, StringComparer.OrdinalIgnoreCase))
                {
                    if (group.Count() < 3) continue;
                    var support = group.Sum(sample => sample.Support);
                    // Five effective percentage points give full weight to the measured ratio.
                    var confidence = Math.Min(1, support / 5);
                    if (rates.TryGetValue(group.Key, out var previous) && previous.Confidence >= confidence)
                        continue;

                    double cumulative = 0;
                    foreach (var sample in group.OrderBy(sample => sample.Rate))
                    {
                        cumulative += sample.Support;
                        if (cumulative < support / 2) continue;
                        referencePools[window.Key] = 100 / reference;
                        var ratio = Math.Clamp(sample.Rate / reference, 0.1, 10);
                        rates[group.Key] = new(Math.Pow(ratio, confidence), group.Count(), confidence);
                        break;
                    }
                }
            }

            if (rates.Count == 0) return basis;
            var calibrated = basis with { ModelRates = rates };
            for (var i = 0; i < turns.Length; i++)
            {
                var turn = turns[i].Turn;
                turns[i] = turns[i] with { Weight = calibrated.Weight(turn.Tokens, turn.Model) };
            }
            return calibrated;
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
    private sealed record WeightedTurn(AiProvider Provider, string SessionId, SessionTurn Turn, double Weight, ReceiptKey? Receipt);

    internal readonly record struct ReceiptKey(AiProvider Provider, string SessionId, int PromptIndex);
    internal readonly record struct ObservedCost(double FiveHourPercent, double FiveHourWeight,
        double WeeklyPercent, double WeeklyWeight)
    {
        internal QuotaCost Combine(double weight, QuotaCapacityEstimate estimate) => new(
            FiveHourPercent + estimate.Estimate(Math.Max(0, weight - FiveHourWeight)).FiveHourPercent,
            WeeklyPercent + estimate.Estimate(Math.Max(0, weight - WeeklyWeight)).WeeklyPercent);
    }

    internal readonly record struct ObservedCreditCost(
        double Credits,
        double ObservedCredits,
        double ObservedWeight,
        double AttributedWeight,
        double UnobservedWeight)
    {
        internal PrepaidCreditCost Combine(QuotaCapacityEstimate estimate) => new(
            Credits + estimate.EstimateCredits(UnobservedWeight),
            ObservedCredits,
            ObservedWeight,
            AttributedWeight + UnobservedWeight);
    }

    internal readonly record struct WindowAttribution(DateTimeOffset From, DateTimeOffset Through, double PercentPerWeight)
    {
        internal bool Contains(DateTimeOffset time) => Through != default && time >= From && time <= Through;
    }

    internal readonly record struct CodexAttribution(WindowAttribution FiveHour, WindowAttribution Weekly, QuotaCapacityEstimate Basis)
    {
        internal QuotaWeights Weights(IEnumerable<SessionTurn> turns)
        {
            double fiveHour = 0, weekly = 0;
            foreach (var turn in turns)
            {
                var weight = Basis.Weight(turn.Tokens, turn.Model);
                if (FiveHour.Contains(turn.TimestampUtc)) fiveHour += weight;
                if (Weekly.Contains(turn.TimestampUtc)) weekly += weight;
            }

            return new QuotaWeights(fiveHour, weekly);
        }

        internal QuotaCost Cost(QuotaWeights weights, ObservedCost observed) => new(
            observed.FiveHourPercent + Math.Max(0, weights.FiveHour - observed.FiveHourWeight) * FiveHour.PercentPerWeight,
            observed.WeeklyPercent + Math.Max(0, weights.Weekly - observed.WeeklyWeight) * Weekly.PercentPerWeight);
    }

    internal sealed record Calibration(IReadOnlyDictionary<AiProvider, QuotaCapacityEstimate> Capacities,
        Dictionary<ReceiptKey, ObservedCost> Observations, CodexAttribution Codex,
        IReadOnlyDictionary<ReceiptKey, ObservedCreditCost> CreditObservations,
        IReadOnlyDictionary<string, ObservedCreditCost> UnattributedSessionCredits,
        IReadOnlyDictionary<SessionTurn, double> TurnCredits);
}

