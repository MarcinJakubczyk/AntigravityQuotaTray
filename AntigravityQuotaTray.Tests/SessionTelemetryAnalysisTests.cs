using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;

namespace AntigravityQuotaTray.Tests;

public sealed class SessionTelemetryAnalysisTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
    private readonly QuotaCapacityCalibrator _calibrator = new();

    [Fact]
    public void AntigravityCalibratesBothWindowsAndIgnoresResetIntervals()
    {
        var session = Log(AiProvider.Antigravity,
            [Turn(-7, 20_000), Turn(-5, 20_000), Turn(-3, 500_000), Turn(-1, 20_000)]);
        var legacyReset = new HistoryPoint(Now.AddMinutes(-4), 99, 99, null, null, null);
        var reset = Now.AddHours(2);
        var points = new[]
        {
            new HistoryPoint(Now.AddMinutes(-8), 100, 100, null, null, null),
            new HistoryPoint(Now.AddMinutes(-6), 99, 100, null, null, null),
            new HistoryPoint(Now.AddMinutes(-5), 98, 99, null, null, null),
            legacyReset with { Gemini5hResetUtc = reset, GeminiWeeklyResetUtc = reset },
            // A net drop across a reset is skipped even if consumption already exceeded the prior reading.
            new HistoryPoint(Now.AddMinutes(-2), 97, 97, null, null, null)
                { Gemini5hResetUtc = reset.AddHours(1), GeminiWeeklyResetUtc = reset.AddDays(1) },
            new HistoryPoint(Now, 96, 97, null, null, null)
        };

        var estimates = _calibrator.Calibrate([session], points);
        var agy = estimates[AiProvider.Antigravity];
        Assert.Equal(2_000_000, agy.Estimated5hPoolWeightedTokens);
        Assert.Equal(4_000_000, agy.EstimatedWeeklyPoolWeightedTokens);
        Assert.Equal(3, agy.FiveHourSampleCount);
        Assert.Equal(1, agy.WeeklySampleCount);
        Assert.Equal(2, agy.FiveHourWindowsPerWeek);
        Assert.Contains("3 samples", agy.ReferenceSummary);
        Assert.Equal(QuotaCapacityCalibrator.StartingPool(AiProvider.Codex), estimates[AiProvider.Codex]);
    }

    [Fact]
    public void CalibrationUsesProviderAndModelFamilyWeights()
    {
        var usage = new SessionTokenUsage(500, 500, 200, 100);
        var agy = QuotaCapacityCalibrator.StartingPool(AiProvider.Antigravity);
        var codex = QuotaCapacityCalibrator.StartingPool(AiProvider.Codex);
        Assert.Equal(2700, QuotaCapacityEstimate.WeightTokens(AiProvider.Antigravity, usage, "claude-opus-5-high"));
        Assert.Equal(675, QuotaCapacityEstimate.WeightTokens(AiProvider.Antigravity, usage, "gemini-flash"));
        Assert.Equal(750, QuotaCapacityEstimate.WeightTokens(AiProvider.Codex, usage, "gpt-test"));
        Assert.Equal(375, QuotaCapacityEstimate.WeightTokens(AiProvider.Codex, usage, "gpt-test-mini"));
        Assert.Equal(100.0 * 2700 / agy.Estimated5hPoolWeightedTokens, agy.Estimate5hPercent(usage, "claude-opus"));
        Assert.Equal(100.0 * 375 / codex.EstimatedWeeklyPoolWeightedTokens, codex.EstimateWeeklyPercent(usage, "gpt-test-mini"));

        var session = Log(AiProvider.Antigravity, [Turn(-1, 20_000, model: "claude-opus")]);
        var points = new HistoryPoint[]
        {
            new(Now.AddMinutes(-2), 100, null, 100, null, null),
            new(Now, 50, null, 98, null, null)
        };
        var estimate = _calibrator.Calibrate([session], points)[AiProvider.Antigravity];
        Assert.Equal(2_000_000, estimate.Estimated5hPoolWeightedTokens);
        Assert.Equal(1, estimate.FiveHourSampleCount);
        Assert.Equal(agy.EstimatedWeeklyPoolWeightedTokens, estimate.EstimatedWeeklyPoolWeightedTokens);
    }

    [Fact]
    public void CodexCorrelatesFractionalUsageAcrossSessionsAndRetainsObservedReceipts()
    {
        var prompt = new SessionPrompt(0, "First", Now.AddMinutes(-8), Now.AddMinutes(-6));
        var first = Log(AiProvider.Codex, [Turn(-6, 20_000), Turn(-5, 10_000)], [prompt], quotas:
            [Reading(-9, 5, 1), Reading(-6, 7.5, 1.5)]) with { Id = "first" };
        var second = Log(AiProvider.Codex, [Turn(-4, 50_000)], [prompt], quotas: [Reading(-4, 12.5, 2.5)]) with { Id = "second" };
        var calibration = QuotaCapacityCalibrator.Analyze([first, second], []);
        var capacity = calibration.Capacities[AiProvider.Codex];
        Assert.Equal(1_000_000, capacity.Estimated5hPoolWeightedTokens, 5);
        Assert.Equal(5_000_000, capacity.EstimatedWeeklyPoolWeightedTokens, 5);
        Assert.Equal(2, capacity.FiveHourSampleCount);
        Assert.Equal(2, capacity.WeeklySampleCount);
        var receipt = Assert.Single(SessionReceiptBuilder.Build(first, calibration, [], Now).Receipts);
        Assert.True(receipt.ObservedFiveHour);
        Assert.True(receipt.ObservedWeekly);
        Assert.Equal(3.5, receipt.Cost.FiveHourPercent, 7);
        Assert.Equal(0.7, receipt.Cost.WeeklyPercent, 7);
        Assert.Contains(PromptCostTag.HeavyPrompt, receipt.Tags);

        var sharedSample = Assert.Single(SessionReceiptBuilder.Build(second, calibration, [], Now).Receipts);
        Assert.False(sharedSample.ObservedFiveHour);
        Assert.False(sharedSample.ObservedWeekly);
        Assert.Equal(5, sharedSample.Cost.FiveHourPercent, 7);
    }

    [Fact]
    public void CodexCurrentPlanAndResetExcludeHistoricalTurnsAndReportedUsageBoundsAllChats()
    {
        var reset = Now.AddDays(6);
        SessionQuotaReading WeeklyReading(int minutes, double used, string plan, DateTimeOffset ends) =>
            new(Now.AddMinutes(minutes), null, Bucket("weekly", used) with { ResetUtc = ends }) { PlanType = plan };

        var first = Log(AiProvider.Codex,
            [Turn(-2000, 700_000), Turn(-13, 550_000, index: 1), Turn(-8, 600_000, index: 2),
                Turn(-3, 600_000, index: 2), Turn(0, 500_000, index: 3)],
            Enumerable.Range(0, 4).Select(index => new SessionPrompt(index, $"Request {index}", Now.AddDays(-2), Now)).ToArray(),
            [WeeklyReading(-2010, 30, "pro", Now.AddHours(-1)), WeeklyReading(-20, 4, "plus", reset),
                WeeklyReading(-12, 0, "pro", reset), WeeklyReading(-2, 1, "pro", reset.AddSeconds(1))]);
        var second = Log(AiProvider.Codex, [Turn(-7, 600_000), Turn(-4, 600_000)]) with { Id = "second" };

        var calibration = QuotaCapacityCalibrator.Analyze([first, second], [], Now);
        var chat = SessionReceiptBuilder.Build(first, calibration, [], Now);
        var other = SessionReceiptBuilder.Build(second, calibration, [], Now);
        Assert.All(chat.TurnCosts, cost => Assert.Null(cost.FiveHour));
        Assert.Null(chat.TurnCosts[0].Weekly);
        Assert.Null(chat.TurnCosts[1].Weekly);
        Assert.Null(chat.TurnCosts[4].Weekly);
        Assert.Equal(chat.Cost.WeeklyPercent / 2, chat.TurnCosts[2].Weekly!.Value, 7);
        Assert.Equal(chat.Cost.WeeklyPercent, chat.TurnCosts.Sum(turn => turn.Weekly ?? 0), 7);
        Assert.Equal(0, chat.Receipts[0].Cost.WeeklyPercent);
        Assert.Equal(0, chat.Receipts[1].Cost.WeeklyPercent);
        Assert.Equal(0, chat.Receipts[3].Cost.WeeklyPercent);
        Assert.Equal(500_000, chat.Receipts[3].Tokens.Fresh);
        Assert.Equal(0.5, chat.Receipts[2].Cost.WeeklyPercent, 7);
        Assert.Equal(1, chat.Cost.WeeklyPercent + other.Cost.WeeklyPercent, 7);
        var expired = QuotaCapacityCalibrator.Analyze([first, second], [], reset.AddSeconds(2));
        Assert.Equal(0, SessionReceiptBuilder.Build(first, expired, [], Now).Cost.WeeklyPercent);
    }

    [Fact]
    public void WasteBreakdownPartitionsTokensAndUsesIndependentQuotaRates()
    {
        var primary = new List<SessionTurn>
        {
            Turn(-60, 80_001),
            Turn(-59, 20_000) with { ModelChanged = true },
            Turn(-50, 20_000) with { SincePreviousTurn = TimeSpan.FromMinutes(6) },
            Turn(-49, 80_000) with { SincePreviousTurn = TimeSpan.FromMinutes(5) }
        };
        primary.AddRange(Enumerable.Range(0, 16).Select(i =>
            Turn(-30 + i, 100, index: 1, tools: ["tool"]) with { Effort = "xhigh" }));
        primary.Add(Turn(-20, 1_000, cache: 500, index: 2) with { SincePreviousTurn = TimeSpan.FromMinutes(6) });
        var sessions = new[]
        {
            Log(AiProvider.Antigravity, primary),
            Log(AiProvider.Codex, [Turn(-1440, 50_000, model: "gpt-test"), Turn(1, 1_000_000)]),
            Log(AiProvider.Codex, [Turn(-2 * 1440, 1)]),
            Log(AiProvider.Codex, [Turn(-10 * 1440, 1)]),
            Log(AiProvider.Codex, [Turn(-22 * 1440, 1)])
        };
        var capacities = _calibrator.Calibrate([], []);
        var calculator = new WasteBreakdownCalculator();
        var day = calculator.Calculate(sessions, WasteWindow.Last24Hours, Now, capacities);
        Assert.Equal(5, day.ByCategory.Count);
        Assert.Equal(80_001, Slice(WasteCategory.NeedsCompaction).Tokens.Total);
        Assert.Equal(20_000, Slice(WasteCategory.ModelSwitch).Tokens.Total);
        Assert.Equal(20_000, Slice(WasteCategory.ColdCache).Tokens.Total);
        Assert.Equal(100, Slice(WasteCategory.ToolLoop).Tokens.Total);
        Assert.Equal(133_000, Slice(WasteCategory.Optimal).Tokens.Total);
        Assert.Equal(1, day.ByCategory.Sum(slice => slice.Share), 10);
        Assert.Equal(1, day.ByModel.Sum(slice => slice.Share), 10);
        Assert.Contains(day.ByModel, slice => slice.Key.Contains("xhigh", StringComparison.Ordinal));
        Assert.Equal(1, day.BySessionWeight.Sum(slice => slice.Share), 10);
        Assert.Equal(50_000, Assert.Single(day.BySessionWeight, slice => slice.Key == SessionWeight.From50kTo100k).Tokens.Total);
        Assert.Equal(2, day.ByProvider.Count);

        var providerSlice = Assert.Single(day.ByProvider, slice => slice.Key == AiProvider.Codex);
        var codex = Assert.Single(providerSlice.CostByProvider).Value;
        Assert.Equal(5, codex.FiveHourPercent);
        Assert.Equal(1, codex.WeeklyPercent);
        Assert.Equal(50_001, CodexTokens(WasteWindow.Last7Days));
        Assert.Equal(50_002, CodexTokens(WasteWindow.Last21Days));
        Assert.Empty(calculator.Calculate([], WasteWindow.Last24Hours, Now, capacities).ByCategory);

        WasteSlice<WasteCategory> Slice(WasteCategory category) => Assert.Single(day.ByCategory, slice => slice.Key == category);
        long CodexTokens(WasteWindow window) =>
            Assert.Single(calculator.Calculate(sessions, window, Now, capacities).ByProvider,
                slice => slice.Key == AiProvider.Codex).Tokens.Total;
    }

    [Fact]
    public void NonInteractiveExecAndInFlightToolLoopsAttributeHighContextToToolLoopInsteadOfCompaction()
    {
        var execTurns = Enumerable.Range(0, 20)
            .Select(i => Turn(-20 + i, 5_000, cache: i * 6_000L, model: "gpt-6.2-sol", index: 0, tools: ["exec_command"]))
            .ToArray();
        var execPrompt = new SessionPrompt(0, "Implement feature", Now.AddMinutes(-20), Now);
        var execLog = Log(AiProvider.Codex, execTurns, [execPrompt]) with { IsNonInteractive = true };

        var capacities = _calibrator.Calibrate([], []);
        var breakdown = new WasteBreakdownCalculator().Calculate([execLog], WasteWindow.Last24Hours, Now, capacities);
        Assert.DoesNotContain(breakdown.ByCategory, slice => slice.Key == WasteCategory.NeedsCompaction);
        Assert.Contains(breakdown.ByCategory, slice => slice.Key == WasteCategory.ToolLoop);

        var session = Project(execLog);
        Assert.DoesNotContain(Evaluate(session), item => item.Kind == SessionAdviceKind.HeavyContext);

        var interactiveTurns = Enumerable.Range(0, 18)
            .Select(i => Turn(-18 + i, 5_000, cache: i * 6_000L, model: "gemini-pro", index: 0, tools: ["run_command"]))
            .ToArray();
        var interactiveLog = Log(AiProvider.Antigravity, interactiveTurns, [execPrompt]);
        var interactiveBreakdown = new WasteBreakdownCalculator().Calculate([interactiveLog], WasteWindow.Last24Hours, Now, capacities);
        Assert.DoesNotContain(interactiveBreakdown.ByCategory, slice => slice.Key == WasteCategory.NeedsCompaction);
        Assert.Contains(interactiveBreakdown.ByCategory, slice => slice.Key == WasteCategory.ToolLoop);

        var uncompactedFollowUp = interactiveTurns
            .Append(Turn(0, 2_000, cache: 110_000, model: "gemini-pro", index: 1, tools: ["run_command"]))
            .ToArray();
        var followUpLog = Log(AiProvider.Antigravity, uncompactedFollowUp, [execPrompt, new SessionPrompt(1, "Next", Now, Now)]);
        var followUpBreakdown = new WasteBreakdownCalculator().Calculate([followUpLog], WasteWindow.Last24Hours, Now, capacities);
        Assert.Equal(112_000, Assert.Single(followUpBreakdown.ByCategory, slice => slice.Key == WasteCategory.NeedsCompaction).Tokens.Total);
    }

    [Theory]
    [InlineData(49_999, SessionWeight.Under50k)]
    [InlineData(50_000, SessionWeight.From50kTo100k)]
    [InlineData(100_000, SessionWeight.From100kTo250k)]
    [InlineData(250_000, SessionWeight.From100kTo250k)]
    [InlineData(250_001, SessionWeight.Over250k)]
    public void WasteSessionWeightBoundaries(long size, SessionWeight expected)
    {
        var log = Log(AiProvider.Codex, [Turn(-1, size)]);
        var result = new WasteBreakdownCalculator().Calculate([log], WasteWindow.Last24Hours, Now,
            _calibrator.Calibrate([], []));
        Assert.Equal(expected, Assert.Single(result.BySessionWeight).Key);
    }

    [Theory]
    [InlineData(0, CacheWarmthState.Hot, SessionAdviceKind.CacheHot)]
    [InlineData(179, CacheWarmthState.Hot, SessionAdviceKind.CacheHot)]
    [InlineData(180, CacheWarmthState.Warm, SessionAdviceKind.CacheHot)]
    [InlineData(241, CacheWarmthState.Cooling, SessionAdviceKind.CacheCooling)]
    [InlineData(330, CacheWarmthState.Cold, SessionAdviceKind.CacheCold)]
    [InlineData(331, CacheWarmthState.Cold, SessionAdviceKind.CacheCold)]
    public void CoachTracksCachePhasesWithTokenAndQuotaEstimates(int elapsed, CacheWarmthState warmth, SessionAdviceKind kind)
    {
        var log = Log(AiProvider.Codex, [Turn(0, 25_000)]);
        var session = Project(log, Now.AddSeconds(elapsed));
        Assert.Equal(warmth, session.CacheWarmth);
        var next = elapsed < 180 ? 180 : elapsed < 240 ? 240 : 330;
        Assert.Equal(TimeSpan.FromSeconds(Math.Max(0, next - elapsed)), session.CacheTtl);
        var advice = Assert.Single(Evaluate(session));
        Assert.Equal(kind, advice.Kind);
        Assert.Equal(25_000, advice.Tokens.Fresh);
        Assert.Equal(2.25, advice.Cost.FiveHourPercent, 8);
        Assert.Equal(0.45, advice.Cost.WeeklyPercent, 8);
    }

    [Fact]
    public void CoachCoversModelSwitchHeavyContextHeavyPromptAndCacheHitBoundaries()
    {
        var completed = new SessionPrompt(0, "Question", Now.AddMinutes(-1), Now);
        var cold = Turn(0, 100_000) with { ModelChanged = true };
        var switched = WithObservedQuota(cold, 10, 2, cacheInvalidated: true);
        var advice = Evaluate(switched);
        Assert.Equal(CacheWarmthState.Cold, switched.CacheWarmth);
        Assert.Equal(TimeSpan.Zero, switched.CacheTtl);
        Assert.Contains(advice, entry => entry.Kind == SessionAdviceKind.ModelSwitch && entry.Cost.FiveHourPercent == 10);
        Assert.Contains(advice, entry => entry.Kind == SessionAdviceKind.HeavyContext);
        Assert.Contains(advice, entry => entry.Kind == SessionAdviceKind.HeavyPrompt && entry.Cost.WeeklyPercent == 2);
        Assert.DoesNotContain(advice, entry => entry.Kind == SessionAdviceKind.HighCacheHit);
        Assert.Contains(PromptCostTag.ModelSwitch, Assert.Single(switched.Receipts).Tags);

        var threshold = WithObservedQuota(Turn(0, 24_999) with { Tokens = new SessionTokenUsage(24_999, 0, 1) }, 2.5, 0.5);
        Assert.Null(threshold.CacheTtl);
        Assert.Equal(2.5, Assert.Single(Evaluate(threshold)).Cost.FiveHourPercent);
        var below = Project(Log(AiProvider.Codex, [Turn(0, 24_999)], [completed]));
        Assert.Empty(Evaluate(below));

        var warm = Project(Log(AiProvider.Codex, [Turn(0, 5_000, cache: 20_000) with { ModelChanged = true }], [completed]));
        Assert.Contains(Evaluate(warm), entry => entry.Kind == SessionAdviceKind.HighCacheHit && entry.Tokens.Cache == 20_000);
        Assert.DoesNotContain(Evaluate(warm), entry => entry.Kind == SessionAdviceKind.ModelSwitch);
        var nearly = Project(Log(AiProvider.Codex, [Turn(0, 5_001, cache: 19_999)], [completed]));
        Assert.DoesNotContain(Evaluate(nearly), entry => entry.Kind == SessionAdviceKind.HighCacheHit);

        ConversationSession WithObservedQuota(SessionTurn turn, double fiveHour, double weekly, bool cacheInvalidated = false)
        {
            var log = Log(AiProvider.Codex, [turn], [completed], [Reading(-1, 0, 0), Reading(0, fiveHour, weekly)])
                with { CacheInvalidated = cacheInvalidated };
            return SessionReceiptBuilder.Build(log, QuotaCapacityCalibrator.Analyze([log], []), [], Now);
        }
    }

    [Theory]
    [InlineData(19, 0)]
    [InlineData(20, 20)]
    [InlineData(39, 20)]
    [InlineData(40, 40)]
    [InlineData(74, 40)]
    [InlineData(75, 75)]
    public void CoachOnlyWarnsAboutLiveToolLoopsAtSpecifiedThresholds(int steps, int expected)
    {
        var prompt = new SessionPrompt(0, "Tool task", Now.AddMinutes(-1), null);
        var turns = Enumerable.Repeat(Turn(0, 100, tools: ["shell"]), steps).ToArray();
        var log = Log(AiProvider.Antigravity, turns, [prompt]) with { RunState = SessionRunState.RunningTools };
        var advice = Evaluate(Project(log));
        if (expected == 0)
        {
            Assert.Empty(advice);
        }
        else
        {
            var warning = Assert.Single(advice);
            Assert.Equal(SessionAdviceKind.ToolLoop, warning.Kind);
            Assert.Equal(expected, warning.StepThreshold);
            Assert.Equal(steps * 100, warning.Tokens.Fresh);
            Assert.True(warning.Cost.FiveHourPercent > 0);
            Assert.True(warning.Cost.WeeklyPercent > 0);
        }

        Assert.DoesNotContain(Evaluate(Project(log, Now.AddMinutes(3))), entry => entry.Kind == SessionAdviceKind.ToolLoop);
    }

    [Fact]
    public void AntigravityCalibratesAndAttributesPrepaidCreditsWhenFamilyExhausted()
    {
        var prompt = new SessionPrompt(0, "Credit work", Now.AddMinutes(-4), Now.AddMinutes(-2));
        var geminiLog = Log(AiProvider.Antigravity, [Turn(-3, 20_000, model: "gemini-3-pro-high", index: 0)], [prompt]) with
        {
            Id = "agy-gemini"
        };
        var claudeLog = Log(AiProvider.Antigravity, [Turn(-3, 10_000, model: "claude-sonnet", index: 0)], [prompt]) with
        {
            Id = "agy-claude"
        };
        var codexLog = Log(AiProvider.Codex, [Turn(-3, 10_000, model: "gpt-5.1-codex", index: 0)], [prompt]) with
        {
            Id = "codex-1"
        };
        var points = new HistoryPoint[]
        {
            new(Now.AddMinutes(-5), 98, 0, 100, 50, 1000),
            new(Now.AddMinutes(-1), 98, 0, 100, 50, 995)
        };

        var calibration = QuotaCapacityCalibrator.Analyze([geminiLog, claudeLog, codexLog], points, Now);
        var capacity = calibration.Capacities[AiProvider.Antigravity];
        Assert.Equal(1, capacity.CreditSampleCount);
        Assert.Equal(4_000, capacity.EstimatedWeightedTokensPerCredit, 5);

        var geminiSession = SessionReceiptBuilder.Build(geminiLog, calibration, [], Now);
        Assert.True(geminiSession.PrepaidCredits.HasUsage);
        Assert.Equal(5, geminiSession.PrepaidCredits.Credits, 5);
        Assert.True(geminiSession.PrepaidCredits.IsFullyObserved);
        Assert.Equal(5, geminiSession.Receipts[0].PrepaidCredits.Credits, 5);
        Assert.Equal(default, geminiSession.Cost);
        Assert.Equal(default, geminiSession.Receipts[0].Cost);

        var claudeSession = SessionReceiptBuilder.Build(claudeLog, calibration, [], Now);
        Assert.False(claudeSession.PrepaidCredits.HasUsage);

        var codexSession = SessionReceiptBuilder.Build(codexLog, calibration, [], Now);
        Assert.False(codexSession.PrepaidCredits.HasUsage);

        var afterReset = geminiLog with
        {
            Turns = [geminiLog.Turns[0], Turn(1, 10_000, model: "gemini-3-pro-high", index: 0)]
        };
        var restoredPoints = points.Append(new HistoryPoint(Now, 98, 100, 100, 50, 995));
        calibration = QuotaCapacityCalibrator.Analyze([afterReset], restoredPoints, Now.AddMinutes(2));
        var mixedSession = SessionReceiptBuilder.Build(afterReset, calibration, [], Now.AddMinutes(2));
        Assert.Equal(5, mixedSession.PrepaidCredits.Credits, 5);
        Assert.Equal(calibration.Capacities[AiProvider.Antigravity].Estimate(10_000), mixedSession.Cost);
        Assert.Equal(mixedSession.Cost, mixedSession.Receipts[0].Cost);
        Assert.Equal(new TurnCost(null, null, 5), mixedSession.TurnCosts[0]);
        Assert.Equal(new TurnCost(mixedSession.Cost.FiveHourPercent, mixedSession.Cost.WeeklyPercent), mixedSession.TurnCosts[1]);
    }

    [Fact]
    public void AntigravityPrepaidCreditCalibrationIgnoresTopUpsAndEstimatesLiveTail()
    {
        var prompts = new[]
        {
            new SessionPrompt(0, "Before topup", Now.AddMinutes(-6), Now.AddMinutes(-5)),
            new SessionPrompt(1, "Observed drop", Now.AddMinutes(-4), Now.AddMinutes(-3)),
            new SessionPrompt(2, "Live tail", Now.AddMinutes(-2), Now.AddMinutes(-1))
        };
        var log = Log(AiProvider.Antigravity,
        [
            Turn(-5, 10_000, model: "gemini-3-pro-high", index: 0),
            Turn(-3, 8_000, model: "gemini-3-pro-high", index: 1),
            Turn(-1, 4_000, model: "gemini-3-pro-high", index: 2)
        ], prompts);
        var points = new HistoryPoint[]
        {
            new(Now.AddMinutes(-6), 98, 0, 100, 50, 100),
            new(Now.AddMinutes(-4), 98, 0, 100, 50, 150),
            new(Now.AddMinutes(-2), 98, 0, 100, 50, 148)
        };

        var calibration = QuotaCapacityCalibrator.Analyze([log], points, Now);
        var session = SessionReceiptBuilder.Build(log, calibration, [], Now);

        Assert.False(session.Receipts[0].PrepaidCredits.HasUsage);
        Assert.Equal(2, session.Receipts[1].PrepaidCredits.Credits, 5);
        Assert.True(session.Receipts[1].PrepaidCredits.IsFullyObserved);
        Assert.Equal(1, session.Receipts[2].PrepaidCredits.Credits, 5);
        Assert.False(session.Receipts[2].PrepaidCredits.IsFullyObserved);
        Assert.Equal(3, session.PrepaidCredits.Credits, 5);
        Assert.Equal(3, session.TurnCosts.Sum(turn => turn.Credits), 5);
        Assert.False(session.PrepaidCredits.IsFullyObserved);
    }

    private static ConversationSession Project(SessionTelemetryLog log, DateTimeOffset? now = null) =>
        SessionReceiptBuilder.Build(log, QuotaCapacityCalibrator.Analyze([], []), [], now ?? Now);

    private static IReadOnlyList<SessionAdvice> Evaluate(ConversationSession session) =>
        new SessionCostAdvisor().Evaluate(session, QuotaCapacityCalibrator.StartingPool(session.Provider));

    [Fact]
    public void IsolatedVersionsTeachRelativeCostsAndMixedChatsShareTheRemainingBudget()
    {
        const string cheaper = "gpt-6.3-astra";
        const string older = "gpt-6.2-astra";
        var readings = new[] { Reading(-9, 0, 0), Reading(-8, 2, 0), Reading(-7, 4, 0),
            Reading(-6, 6, 0), Reading(-5, 10, 0), Reading(-4, 14, 0), Reading(-3, 18, 0),
            Reading(-1, 24, 0) };
        var first = Log(AiProvider.Codex,
            [Turn(-8, 5000, model: cheaper), Turn(-7, 10000, model: cheaper), Turn(-6, 10000, model: cheaper),
             Turn(-5, 10000, model: older), Turn(-4, 10000, model: older), Turn(-3, 10000, model: older),
             Turn(-1, 10000, model: cheaper, index: 1)],
            [new(0, "Training", Now.AddMinutes(-9), Now.AddMinutes(-3)), new(1, "Shared", Now.AddMinutes(-2), Now)], readings);
        var second = Log(AiProvider.Codex, [Turn(-8, 5000, model: cheaper), Turn(-1, 10000, model: older)])
            with { Id = "other" };
        var calibration = QuotaCapacityCalibrator.Analyze([first, second], [], Now);
        var rates = calibration.Capacities[AiProvider.Codex].ModelRates!;
        Assert.Equal(3, rates[cheaper].Samples);
        Assert.Equal(3, rates[older].Samples);
        var chat = SessionReceiptBuilder.Build(first, calibration, [], Now);
        var other = SessionReceiptBuilder.Build(second, calibration, [], Now);
        Assert.Equal(2, chat.Receipts[1].Cost.FiveHourPercent, 6);
        Assert.Equal(4, other.TurnCosts[1].FiveHour!.Value, 6);
        Assert.Equal(24, chat.Cost.FiveHourPercent + other.Cost.FiveHourPercent, 6);
    }

    [Fact]
    public void RecentIsolatedDropsCanOverrideOlderPricesForTheSameModel()
    {
        var times = new[] { -14404, -14403, -14402, -14401, -3, -2, -1 };
        var turns = times.Select(time => Turn(time, 10000)).ToArray();
        var history = new List<HistoryPoint> { new(Now.AddMinutes(-14405), 100, null, null, null, null) };
        for (int i = 0; i < 4; i++)
            history.Add(new(Now.AddMinutes(times[i]), 96 - 4 * i, null, null, null, null));
        history.Add(new(Now.AddMinutes(-4), 100, null, null, null, null));
        for (int i = 4; i < 7; i++)
            history.Add(new(Now.AddMinutes(times[i]), 98 - 2 * (i - 4), null, null, null, null));
        var log = Log(AiProvider.Antigravity, turns);
        var capacity = QuotaCapacityCalibrator.Analyze([log], history, Now).Capacities[AiProvider.Antigravity];
        Assert.Equal(2, capacity.Estimate5hPercent(turns[0].Tokens, "standard"), 6);
    }

    [Fact]
    public void MixedAndUnknownIntervalsCannotTrainModelRates()
    {
        var turns = Enumerable.Range(-6, 6).SelectMany(time => new[] {
            Turn(time, 1000), Turn(time, 5000, model: time < -3 ? "other" : "unknown") }).ToArray();
        var readings = Enumerable.Range(-7, 7).Select(time => Reading(time, 10 + time, 10 + time)).ToArray();
        var log = Log(AiProvider.Codex, turns, quotas: readings);
        Assert.Null(_calibrator.Calibrate([log], [])[AiProvider.Codex].ModelRates);
    }

    private static SessionTelemetryLog Log(AiProvider provider, IReadOnlyList<SessionTurn> turns,
        IReadOnlyList<SessionPrompt>? prompts = null, IReadOnlyList<SessionQuotaReading>? quotas = null)
    {
        var last = turns.LastOrDefault();
        return new SessionTelemetryLog(provider, provider.ToString(), "Telemetry", last?.Model, last?.TimestampUtc ?? Now,
            SessionRunState.Idle, turns, prompts ?? [], quotas ?? [])
        {
            ContextTokens = last?.Tokens.Context ?? 0,
            LastCacheActivityUtc = last?.TimestampUtc
        };
    }

    private static SessionTurn Turn(int minutes, long fresh, long cache = 0, string model = "standard",
        int index = 0, IReadOnlyList<string>? tools = null) =>
        new(Now.AddMinutes(minutes), model, new SessionTokenUsage(fresh, cache, 0), index, tools);

    private static SessionQuotaReading Reading(int minutes, double fiveHourUsed, double weeklyUsed) =>
        new(Now.AddMinutes(minutes), Bucket("5h", fiveHourUsed), Bucket("weekly", weeklyUsed));

    private static QuotaBucket Bucket(string window, double used) =>
        new("Codex", "subscription", window, (100 - used) / 100, (int)(100 - used), QuotaStatus.Ok, DateTimeOffset.UnixEpoch);
}

