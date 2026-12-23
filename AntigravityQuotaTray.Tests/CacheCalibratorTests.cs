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
