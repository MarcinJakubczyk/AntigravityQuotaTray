using AntigravityQuotaTray.Models;

namespace AntigravityQuotaTray.Services;

internal enum Pool { Codex, Gemini, Claude }
internal record Reading(DateTimeOffset Time, DateTimeOffset Reset, double Left);
internal record Period(DateTimeOffset Start, DateTimeOffset End, Reading[] Samples);
internal record Charge(ConversationSession Chat, Pool Pool, DateTimeOffset Time, double Weekly, double Short, double Weight);
internal record Interval(DateTimeOffset Start, DateTimeOffset End);
internal record UsageRow(ConversationSession Chat, double Cost, Interval[] Work, DateTimeOffset[] Events);

internal sealed class PeriodUsage
{
    private readonly SessionMonitorSnapshot snapshot;
    private readonly QuotaSnapshot? quota;
    public Charge[] Charges { get; }

    public PeriodUsage(SessionMonitorSnapshot snapshot, QuotaSnapshot? quota)
    {
        this.snapshot = snapshot;
        this.quota = quota;
        Charges = snapshot.Sessions.SelectMany(Allocate).Where(c => c.Time <= snapshot.TimestampUtc).OrderBy(c => c.Time).ToArray();
        foreach (var pool in new[] { Pool.Gemini, Pool.Claude })
            foreach (bool small in new[] { false, true })
                Calibrate(pool, small);
    }

    // Estimate pp per weighted token from intervals containing local work and a visible drop.
    // Ignore gaps and refunds. Never distribute an unmatched drop among unrelated chats.
    private void Calibrate(Pool pool, bool small)
    {
        var indices = Enumerable.Range(0, Charges.Length).Where(i => Charges[i].Pool == pool).ToArray();
        int cursor = 0;
        foreach (var period in Periods(pool, small).Reverse())
        {
            while (cursor < indices.Length && Charges[indices[cursor]].Time < period.Start) cursor++;
            int first = cursor;
            double weight = 0, drop = 0, pending = 0;
            int observations = 0;
            Reading? previous = null;
            foreach (var sample in period.Samples)
            {
                while (cursor < indices.Length && Charges[indices[cursor]].Time <= sample.Time)
                    pending += Charges[indices[cursor++]].Weight;
                if (previous == null || sample.Time - previous.Time > TimeSpan.FromMinutes(30) || sample.Left > previous.Left)
                    pending = 0;
                else if (previous.Left > sample.Left && pending > 0)
                {
                    drop += previous.Left - sample.Left;
                    weight += pending;
                    observations++;
                    pending = 0;
                }
                previous = sample;
            }
            while (cursor < indices.Length && Charges[indices[cursor]].Time < period.End) cursor++;
            if (observations < 3 || drop < 5 || weight <= 0) continue;
            for (int j = first; j < cursor; j++)
            {
                int idx = indices[j];
                var charge = Charges[idx];
                double cost = charge.Weight * drop / weight;
                Charges[idx] = small ? charge with { Short = cost } : charge with { Weekly = cost };
            }
        }
    }

    internal static Pool Group(AiProvider provider, string? model) => provider == AiProvider.Codex ? Pool.Codex :
        QuotaCapacityCalibrator.IsClaude(model) || model?.Contains("gpt", StringComparison.OrdinalIgnoreCase) == true
            ? Pool.Claude : Pool.Gemini;

    // Distribute each receipt over its actual events, preserving observed cost and model weighting.
    internal static IEnumerable<Charge> Allocate(ConversationSession chat)
    {
        var receipts = chat.Receipts.ToDictionary(r => r.Prompt.Index);
        foreach (var group in chat.Turns.GroupBy(t => t.PromptIndex is int i && receipts.ContainsKey(i) ? i : (int?)null))
        {
            var cost = group.Key is int index ? receipts[index].Cost : new QuotaCost(
                chat.Cost.FiveHourPercent - chat.Receipts.Sum(r => r.Cost.FiveHourPercent),
                chat.Cost.WeeklyPercent - chat.Receipts.Sum(r => r.Cost.WeeklyPercent));
            var weighted = group.Select(t => (Turn: t, Weight: QuotaCapacityEstimate.WeightTokens(chat.Provider, t.Tokens, t.Model))).ToArray();
            double sum = weighted.Sum(t => t.Weight);
            foreach (var (turn, weight) in weighted)
            {
                if (chat.Provider == AiProvider.Antigravity && string.IsNullOrWhiteSpace(turn.Model)) continue;
                double share = sum > 0 ? weight / sum : 1d / weighted.Length;
                yield return new(chat, Group(chat.Provider, turn.Model), turn.TimestampUtc,
                    share * Math.Max(0, cost.WeeklyPercent), share * Math.Max(0, cost.FiveHourPercent), weight);
            }
        }
    }

    public Period[] Periods(Pool pool, bool shortWindow)
    {
        var length = shortWindow ? TimeSpan.FromHours(5) : TimeSpan.FromDays(7);
        var readings = new List<Reading>();
        void Add(DateTimeOffset time, DateTimeOffset? reset, double? left)
        {
            if (reset is { } end && left is >= 0 and <= 100 && time < end && time >= end - length &&
                time <= snapshot.TimestampUtc)
                readings.Add(new(time, end, left.Value));
        }
        foreach (var h in snapshot.History)
        {
            var (end, left) = pool switch
            {
                Pool.Gemini => shortWindow ? (h.Gemini5hResetUtc, h.G5) : (h.GeminiWeeklyResetUtc, h.Gw),
                Pool.Claude => shortWindow ? (h.Claude5hResetUtc, h.C5) : (h.ClaudeWeeklyResetUtc, h.Cw),
                _ => shortWindow ? (h.Codex5hResetUtc, h.Codex5hPercent) : (h.CodexWeeklyResetUtc, h.CodexWeeklyPercent)
            };
            Add(h.T, end, left);
        }
        void Bucket(DateTimeOffset time, QuotaBucket? b)
        {
            if (b is { HasResetTime: true }) Add(time, b.ResetUtc, b.RemainingFraction * 100);
        }
        if (pool == Pool.Codex)
            foreach (var r in snapshot.Sessions.Where(s => s.Provider == AiProvider.Codex).SelectMany(s => s.Log.QuotaReadings))
                Bucket(r.TimestampUtc, shortWindow ? r.FiveHour : r.Weekly);
        if (quota != null)
        {
            Bucket(quota.TimestampUtc, pool switch
            {
                Pool.Gemini => shortWindow ? quota.Gemini5h : quota.GeminiWeekly,
                Pool.Claude => shortWindow ? quota.Claude5h : quota.ClaudeWeekly,
                _ => shortWindow ? quota.Codex5h : quota.CodexWeekly
            });
        }
        var result = new List<Period>();
        // Coalesce clock jitter. A new reset supersedes an overlapping older window.
        var sorted = readings.OrderByDescending(r => r.Reset).ToArray();
        for (int i = 0; i < sorted.Length;)
        {
            int first = i++;
            while (i < sorted.Length && sorted[first].Reset - sorted[i].Reset < TimeSpan.FromMinutes(2)) i++;
            var samples = sorted[first..i].OrderBy(r => r.Time).ToArray();
            var end = samples[^1].Reset;
            var start = end - length;
            if (result.Count > 0 && result[^1].Start < end) end = result[^1].Start;
            samples = samples.Where(r => r.Time >= start && r.Time < end).ToArray();
            if (samples.Length > 0) result.Add(new(start, end, samples));
        }
        return result.ToArray();
    }

    internal static Interval[] Merge(IEnumerable<Interval> work, DateTimeOffset start, DateTimeOffset end)
    {
        var result = new List<Interval>();
        foreach (var item in work.OrderBy(w => w.Start))
        {
            var a = item.Start < start ? start : item.Start;
            var b = item.End > end ? end : item.End;
            if (b <= a) continue;
            if (result.Count == 0 || a > result[^1].End) result.Add(new(a, b));
            else if (b > result[^1].End) result[^1] = result[^1] with { End = b };
        }
        return result.ToArray();
    }

    public Interval[] Work(ConversationSession chat, Pool pool, DateTimeOffset start, DateTimeOffset end)
    {
        var turns = chat.Turns.ToLookup(t => t.PromptIndex);
        var intervals = new List<Interval>();
        var starts = chat.Log.Prompts.Select(p => p.StartedUtc).ToHashSet();
        foreach (var p in chat.Log.Prompts)
        {
            var cursor = p.StartedUtc;
            Pool? last = null;
            foreach (var turn in turns[p.Index].OrderBy(t => t.TimestampUtc))
            {
                last = chat.Provider == AiProvider.Antigravity && string.IsNullOrWhiteSpace(turn.Model) ? null : Group(chat.Provider, turn.Model);
                if (last == pool) intervals.Add(new(cursor, turn.TimestampUtc));
                cursor = turn.TimestampUtc;
            }
            if (last == pool && p.CompletedUtc is { } finish && !starts.Contains(finish)) intervals.Add(new(cursor, finish));
        }
        return Merge(intervals, start, end < snapshot.TimestampUtc ? end : snapshot.TimestampUtc);
    }

    public UsageRow[] Rows(Pool pool, bool shortWindow, DateTimeOffset start, DateTimeOffset end) =>
        Charges.Where(c => c.Pool == pool && c.Time >= start && c.Time < end)
        .GroupBy(c => c.Chat.Id).Select(g => new UsageRow(g.First().Chat, g.Sum(c => shortWindow ? c.Short : c.Weekly),
            Work(g.First().Chat, pool, start, end), g.Select(c => c.Time).ToArray()))
        .Where(r => r.Cost > 0).OrderByDescending(r => r.Cost).ThenBy(r => r.Chat.Id).ToArray();
}
