using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;
using AntigravityQuotaTray.UI;
using Xunit;

namespace AntigravityQuotaTray.Tests;

public sealed class CacheCalibratorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    private static SessionTelemetryLog Sample(int seconds, bool hit, string model = "test",
        AiProvider provider = AiProvider.Codex, int age = 0)
    {
        var time = Now.AddDays(-age);
        var gap = TimeSpan.FromSeconds(seconds);
        var first = new SessionTurn(time - gap, model, new(50_000, 0, 100));
        var next = new SessionTurn(time, model, new(60_000, hit ? 40_000 : 0, 100), SincePreviousTurn: gap);
        return new(provider, Guid.NewGuid().ToString(), "Session", model, time, SessionRunState.Idle,
            [first, next], [], []) { ContextTokens = next.Tokens.Context, LastCacheActivityUtc = time };
    }

    [Fact]
    public void LearnsSeparateThresholdsAndCountsOnlyComparableCalls()
    {
        var logs = Enumerable.Range(0, 10).SelectMany(_ => new[]
        {
            Sample(60, true), Sample(660, false), Sample(60, false, "other"),
            Sample(60, false, provider: AiProvider.Antigravity), Sample(60, false, age: 22)
        }).ToList();
        var changed = Sample(120, false);
        logs.Add(changed with { Turns = [changed.Turns[0], changed.Turns[1] with { ModelChanged = true }] });
        logs.Add(changed with { Turns = [changed.Turns[0], changed.Turns[1] with { SincePreviousTurn = null }] });
        var profiles = CacheCalibrator.Analyze(logs, Now);
        var profile = profiles[(AiProvider.Codex, "TEST")];
        Assert.Equal(20, profile.Samples);
        Assert.Equal(TimeSpan.FromSeconds(90), profile.HotEnd);
        Assert.Equal(TimeSpan.FromSeconds(360), profile.WarmEnd);
        Assert.Equal(TimeSpan.FromSeconds(600), profile.CoolingEnd);
        Assert.False(profile.WarmMeasured);
        Assert.Equal(CacheProfile.Default with { Samples = 10 }, profiles[(AiProvider.Antigravity, "TEST")]);
        Assert.Equal(CacheProfile.Default with { Samples = 10 }, profiles[(AiProvider.Codex, "OTHER")]);
    }

    private static CacheProfile Shift(bool extend, int confirmations, int spacingHours = 2, bool reverse = false)
    {
        var logs = Enumerable.Range(0, 100).SelectMany(_ => new[]
        {
            Sample(120, true, age: 7), Sample(240, !extend, age: 7),
            Sample(300, !extend, age: 7), Sample(480, false, age: 7)
        }).ToList();
        for (var i = 0; i < confirmations; i++)
        {
            var sample = Sample(extend ? 300 : 240, extend);
            var turns = sample.Turns.Select(turn => turn with
            {
                TimestampUtc = turn.TimestampUtc.AddHours(-i * spacingHours)
            }).ToArray();
            logs.Add(sample with { Turns = turns, LastActivityUtc = turns[1].TimestampUtc });
        }
        if (reverse) logs.Reverse();
        return CacheCalibrator.Analyze(logs, Now).Single().Value;
    }

    [Fact]
    public void ThreeRecentMissesOverrideOlderHitsIncludingLongerIntervals()
    {
        Assert.True(Shift(false, 1).WarmEnd > TimeSpan.FromSeconds(300));
        Assert.True(Shift(false, 2).WarmEnd > TimeSpan.FromSeconds(300));
        var shorter = Shift(false, 3);
        Assert.True(shorter.WarmEnd < TimeSpan.FromSeconds(240));
        Assert.True(shorter.CoolingEnd <= TimeSpan.FromSeconds(240));
        Assert.Equal(403, shorter.Samples);
        Assert.Equal(shorter, Shift(false, 3, reverse: true));
        Assert.True(Shift(false, 3, spacingHours: 40).WarmEnd > TimeSpan.FromSeconds(300));
    }

    [Fact]
    public void ExtensionNeedsSixHitsAndIgnoresStaleConfirmations()
    {
        Assert.True(Shift(true, 5).WarmEnd < TimeSpan.FromSeconds(240));
        Assert.True(Shift(true, 6).WarmEnd > TimeSpan.FromSeconds(300));
        Assert.True(Shift(true, 6, spacingHours: 16).WarmEnd < TimeSpan.FromSeconds(240));
    }

    [Fact]
    public void FreshNeighboringHitsSurviveTheConfirmationWindow()
    {
        var logs = Enumerable.Range(0, 40).SelectMany(_ => new[]
        {
            Sample(120, true, age: 7), Sample(240, true, age: 7),
            Sample(300, true, age: 7), Sample(480, false, age: 7)
        }).ToList();
        logs.Add(Sample(240, false, age: 2));
        logs.AddRange(Enumerable.Range(0, 20).Select(_ => Sample(300, true, age: 1)));
        logs.Add(Sample(240, false, age: 1));
        logs.Add(Sample(240, false));
        var profile = CacheCalibrator.Analyze(logs, Now).Single().Value;
        Assert.True(profile.WarmEnd > TimeSpan.FromSeconds(300));
    }

    [Fact]
    public void RecentMissesShortenTheTimerAndResetThePhaseFraction()
    {
        var logs = Enumerable.Range(0, 10).SelectMany(_ => new[]
        {
            Sample(120, true), Sample(240, false), Sample(240, true, age: 14), Sample(480, false)
        }).ToArray();
        var profile = CacheCalibrator.Analyze(logs, Now).Single().Value;
        Assert.True(profile.WarmMeasured);
        Assert.Equal(TimeSpan.FromSeconds(195), profile.WarmEnd);
        var (state, remaining) = SessionAnalysisRules.Cache(logs[0], Now + profile.WarmEnd, profile);
        Assert.Equal(CacheWarmthState.Cooling, state);
        Assert.Equal(1, profile.Fraction(state, remaining));
        Assert.Equal("❆ 2:00", SessionPopupWindow.PhaseLabel(state, "2:00"));
        Assert.Equal("❄", SessionPopupWindow.PhaseLabel(CacheWarmthState.Cold, "0:00"));
    }
}
