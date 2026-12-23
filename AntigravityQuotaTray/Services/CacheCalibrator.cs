using AntigravityQuotaTray.Models;

namespace AntigravityQuotaTray.Services;

internal static class CacheCalibrator
{
    private static readonly int[] Limits = [60, 120, 180, 240, 300, 360, 480, 600, 900, 1200, 1800, 2700, 3600, 5400, 7200, 10800, 14400];
    private const int MinimumBaseline = 12;
    private const int MissesToShorten = 3;
    private const int HitsToExtend = 6;
    private static readonly TimeSpan ConfirmationWindow = TimeSpan.FromDays(3);
    private readonly record struct Observation(DateTimeOffset Time, int Index, bool Hit, Bucket Sample);

    private readonly record struct Bucket(double Weight, double Hits, double Seconds, int Count, bool Confirmed = false)
    {
        internal double Rate => Hits / Weight;
        internal double Center => Seconds / Weight;
        public static Bucket operator +(Bucket a, Bucket b) =>
            new(a.Weight + b.Weight, a.Hits + b.Hits, a.Seconds + b.Seconds, a.Count + b.Count, a.Confirmed || b.Confirmed);
    }

    internal static (AiProvider, string) Key(AiProvider provider, string? model) =>
        (provider, model?.Trim().ToUpperInvariant() ?? "");

    internal static Dictionary<(AiProvider, string), CacheProfile> Analyze(IEnumerable<SessionTelemetryLog> logs, DateTimeOffset now)
    {
        var groups = new Dictionary<(AiProvider, string), List<Observation>>();
        var cutoff = now.AddDays(-21);
        foreach (var log in logs)
        {
            SessionTurn? previous = null;
            foreach (var turn in log.Turns)
            {
                if (turn.Tokens.Context == 0) continue;
                var prior = previous;
                previous = turn;
                if (prior is null || prior.Tokens.Context < SessionAnalysisRules.CacheContextThreshold ||
                    turn.ModelChanged || string.IsNullOrWhiteSpace(turn.Model) ||
                    !string.Equals(prior.Model, turn.Model, StringComparison.OrdinalIgnoreCase) ||
                    turn.SincePreviousTurn is not { TotalSeconds: >= 30 and <= 14400 } gap ||
                    turn.TimestampUtc - prior.TimestampUtc != gap || turn.TimestampUtc > now ||
                    turn.TimestampUtc < cutoff) continue;

                var key = Key(log.Provider, turn.Model);
                if (!groups.TryGetValue(key, out var group)) groups[key] = group = [];
                var weight = Math.Pow(0.5, (now - turn.TimestampUtc).TotalDays / 7);
                var hit = turn.Tokens.Cache >= prior.Tokens.Context * SessionAnalysisRules.HighCacheHit;
                var index = Array.BinarySearch(Limits, (int)Math.Ceiling(gap.TotalSeconds));
                if (index < 0) index = ~index;
                var sample = new Bucket(weight, hit ? weight : 0, gap.TotalSeconds * weight, 1);
                group.Add(new Observation(turn.TimestampUtc, index, hit, sample));
            }
        }
        return groups.ToDictionary(pair => pair.Key, pair => Fit(Adapt(pair.Value), pair.Value.Count));
    }

    private static Bucket[] Adapt(List<Observation> observations)
    {
        // Find confirmed runs backwards so we can downweight history at the first
        // contradictory call, preserving neighboring observations made during the run.
        var ordered = observations.OrderBy(o => o.Time).ThenBy(o => o.Hit).ThenBy(o => o.Index).ToArray();
        var starts = new bool[ordered.Length];
        var runs = new Queue<Observation>[Limits.Length];
        for (var i = ordered.Length - 1; i >= 0; i--)
        {
            var item = ordered[i];
            var run = runs[item.Index] ??= new Queue<Observation>();
            if (run.TryPeek(out var first) && first.Hit != item.Hit) run.Clear();
            var required = item.Hit ? HitsToExtend : MissesToShorten;
            if (run.Count == required) run.Dequeue();
            run.Enqueue(item);
            starts[i] = run.Count == required && run.Peek().Time - item.Time <= ConfirmationWindow;
        }

        var bins = new Bucket[Limits.Length];
        for (var i = 0; i < ordered.Length; i++)
        {
            var item = ordered[i];
            var history = bins[item.Index];
            if (starts[i] && history.Count >= MinimumBaseline &&
                (item.Hit ? history.Rate <= .10 : history.Rate >= .90))
            {
                ReduceHistory(bins, item);
            }
            bins[item.Index] += item.Sample;
        }
        return bins;
    }

    private static void ReduceHistory(Bucket[] bins, Observation change)
    {
        // A shorter lifetime also calls older hits at longer gaps into question.
        // For an extension, discount earlier misses at shorter gaps instead.
        var step = change.Hit ? -1 : 1;
        var prior = change.Sample.Weight * .25;
        for (var i = change.Index; i >= 0 && i < bins.Length; i += step)
        {
            var history = bins[i];
            if (history.Count == 0 || (change.Hit ? history.Rate >= .95 : history.Rate <= .10)) continue;
            bins[i] = new Bucket(prior, prior * history.Rate, prior * history.Center, 0, Confirmed: i == change.Index);
        }
    }

    private static CacheProfile Fit(Bucket[] bins, int samples)
    {
        var fallback = CacheProfile.Default;
        if (samples < 20) return fallback with { Samples = samples };

        // Combine sparse adjacent intervals before fitting. Do not bridge long gaps in coverage.
        var curve = new List<Bucket>();
        var pending = new Bucket();
        foreach (var bin in bins.Where(b => b.Count > 0))
        {
            if (pending.Count > 0 && bin.Center > pending.Center * 3) pending = default;
            pending += bin;
            if (!pending.Confirmed && (pending.Count < 5 || pending.Weight < 2.5)) continue;
            curve.Add(pending);
            pending = default;
        }
        if (curve.Count == 0) return fallback with { Samples = samples };

        // Weighted isotonic regression. Keep each time coordinate when pooling noisy increases.
        var rates = new double[curve.Count];
        var blocks = new Stack<(int Start, Bucket Data)>();
        for (var i = 0; i < curve.Count; i++)
        {
            var start = i;
            var block = curve[i];
            while (blocks.TryPeek(out var prior) && prior.Data.Rate < block.Rate)
            {
                start = blocks.Pop().Start;
                block += prior.Data;
            }
            blocks.Push((start, block));
            Array.Fill(rates, block.Rate, start, i - start + 1);
        }

        // Interpolate only between observations. Unsupported tails stay marked as estimates.
        (TimeSpan End, bool Measured) Boundary(double rate, TimeSpan initial, TimeSpan minimum)
        {
            var below = Array.FindIndex(rates, value => value < rate);
            var measured = below > 0;
            double seconds;
            if (measured)
            {
                var left = curve[below - 1];
                var right = curve[below];
                var fraction = (rates[below - 1] - rate) / (rates[below - 1] - rates[below]);
                seconds = left.Center + (right.Center - left.Center) * fraction;
                measured = right.Center <= 3 * left.Center;
            }
            else if (below == 0) seconds = Math.Min(initial.TotalSeconds, curve[0].Center);
            else seconds = Math.Max(initial.TotalSeconds, curve[^1].Center);
            var rounded = TimeSpan.FromSeconds(Math.Round(seconds / 15) * 15);
            return rounded >= minimum ? (rounded, measured) : (minimum, false);
        }

        var hot = Boundary(.95, fallback.HotEnd, TimeSpan.FromSeconds(30));
        var warm = Boundary(.50, fallback.WarmEnd, hot.End.Add(TimeSpan.FromSeconds(30)));
        var cooling = Boundary(.10, fallback.CoolingEnd, warm.End.Add(TimeSpan.FromSeconds(30)));
        return new(hot.End, warm.End, cooling.End, samples, hot.Measured, warm.Measured, cooling.Measured);
    }
}
