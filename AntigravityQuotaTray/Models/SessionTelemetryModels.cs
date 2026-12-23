namespace AntigravityQuotaTray.Models;

public enum AiProvider { Antigravity, Codex }
public enum SessionIconStyle { ContextFireIceRing, ContextNumberWithCacheBar, TokenSparkBars }
public enum SessionRunState { Idle, Thinking, RunningTools }
public enum CacheWarmthState { Hot, Cooling, Cold, Warm }
public enum SessionWindow { Last30Minutes, Last2Hours, Last24Hours, Last5Minutes, Last10Minutes, Last15Minutes }
public enum WasteWindow { Last24Hours, Last7Days, Last21Days }
public enum WasteCategory { NeedsCompaction, ModelSwitch, ColdCache, ToolLoop, Optimal }
public enum SessionWeight { Under50k, From50kTo100k, From100kTo250k, Over250k }
public enum PromptCostTag { HeavyPrompt, HeavyContext, ModelSwitch, ColdCache, ToolLoop, HighCacheHit }
public enum SessionAdviceKind { CacheHot, CacheCooling, CacheCold, ModelSwitch, ToolLoop, HeavyPrompt, HeavyContext, HighCacheHit }

public readonly record struct SessionTokenUsage(long Fresh, long Cache, long Out, long Reasoning = 0)
{
    public long Context => Fresh + Cache;
    public long Total => Context + Out;
    public double CacheHit => Context == 0 ? 0 : (double)Cache / Context;

    public static SessionTokenUsage operator +(SessionTokenUsage left, SessionTokenUsage right) =>
        new(left.Fresh + right.Fresh, left.Cache + right.Cache, left.Out + right.Out, left.Reasoning + right.Reasoning);
}

public readonly record struct QuotaCost(double FiveHourPercent, double WeeklyPercent);

public readonly record struct PrepaidCreditCost(
    double Credits,
    double ObservedCredits = 0,
    double ObservedWeight = 0,
    double CreditWeight = 0)
{
    public bool HasUsage => Credits > 0;
    public bool IsFullyObserved => ObservedCredits > 0 && ObservedWeight >= CreditWeight - 1e-8;
}

internal readonly record struct QuotaWeights(double FiveHour, double Weekly);

internal sealed record ModelCalibration(double Multiplier, int Samples, double Confidence);

public sealed record QuotaCapacityEstimate(
    AiProvider Provider,
    double Estimated5hPoolWeightedTokens,
    double EstimatedWeeklyPoolWeightedTokens,
    int FiveHourSampleCount = 0,
    int WeeklySampleCount = 0,
    double EstimatedWeightedTokensPerCredit = 5_000,
    int CreditSampleCount = 0)
{
    public double FiveHourWindowsPerWeek => EstimatedWeeklyPoolWeightedTokens / Estimated5hPoolWeightedTokens;

    public double EstimateCredits(double weightedTokens) =>
        EstimatedWeightedTokensPerCredit > 0 ? weightedTokens / EstimatedWeightedTokensPerCredit : 0;

    public double Estimate5hPercent(SessionTokenUsage tokens, string? model) =>
        Estimate(Weight(tokens, model)).FiveHourPercent;

    public double EstimateWeeklyPercent(SessionTokenUsage tokens, string? model) =>
        Estimate(Weight(tokens, model)).WeeklyPercent;

    public QuotaCost Estimate(double weightedTokens) =>
        new(100 * weightedTokens / Estimated5hPoolWeightedTokens, 100 * weightedTokens / EstimatedWeeklyPoolWeightedTokens);

    public string ReferenceSummary => FormattableString.Invariant(
        $"{Provider}: 5h {Estimated5hPoolWeightedTokens:N0} weighted tokens ({FiveHourSampleCount} samples), weekly {EstimatedWeeklyPoolWeightedTokens:N0} weighted tokens ({WeeklySampleCount} samples).");

    internal IReadOnlyDictionary<string, ModelCalibration>? ModelRates { get; init; }

    internal double Weight(SessionTokenUsage tokens, string? model)
    {
        var baseline = WeightTokens(Provider, tokens, model);
        return model != null && ModelRates != null && ModelRates.TryGetValue(model.Trim(), out var rate)
            ? baseline * rate.Multiplier : baseline;
    }

    // These relative weights are estimation inputs. Quota observations calibrate the pools.
    public static double WeightTokens(AiProvider provider, SessionTokenUsage tokens, string? model)
    {
        var family = ModelNameFormatter.Parse(model).FamilyKey;
        var familyWeight = provider switch
        {
            AiProvider.Codex when model?.Contains("mini", StringComparison.OrdinalIgnoreCase) == true => 0.5,
            AiProvider.Antigravity when family is "flash" or "argon" => 0.5,
            AiProvider.Antigravity when family is "claude-opus" or "hydrogen" => 2,
            _ => 1
        };
        return familyWeight * (tokens.Fresh + 0.1 * tokens.Cache + (provider == AiProvider.Codex ? 1 : 4) * (double)tokens.Out);
    }
}

public sealed record SessionTurn(
    DateTimeOffset TimestampUtc,
    string? Model,
    SessionTokenUsage Tokens,
    int? PromptIndex = null,
    IReadOnlyList<string>? ToolCalls = null,
    TimeSpan? SincePreviousTurn = null,
    bool ModelChanged = false,
    string? Effort = null)
{
    public bool HasThinking { get; init; }
    public bool CacheBust => ModelChanged && Tokens.Context > 0 && Tokens.Cache == 0;
}

public sealed record SessionPrompt(int Index, string Text, DateTimeOffset StartedUtc, DateTimeOffset? CompletedUtc);

public sealed record SessionQuotaReading(
    DateTimeOffset TimestampUtc, QuotaBucket? FiveHour, QuotaBucket? Weekly)
{
    internal string? PlanType { get; init; }
}

internal enum ActivityKind { Prompt, Thinking, Tool, Result, Usage, Compact, Completed, Aborted, Message, Answer, Progress, Plan }

internal sealed record SessionActivity(DateTimeOffset Time, ActivityKind Kind, string? Detail = null,
    TimeSpan? Duration = null, SessionTokenUsage Tokens = default, string? Preview = null)
{
    internal bool IsChat => Kind is ActivityKind.Prompt or ActivityKind.Message or ActivityKind.Answer or ActivityKind.Progress;
}

public sealed record SessionTelemetryLog(
    AiProvider Provider,
    string Id,
    string Title,
    string? CurrentModel,
    DateTimeOffset LastActivityUtc,
    SessionRunState RunState,
    IReadOnlyList<SessionTurn> Turns,
    IReadOnlyList<SessionPrompt> Prompts,
    IReadOnlyList<SessionQuotaReading> QuotaReadings)
{
    public string? CurrentEffort { get; init; }
    public long LastByteOffset { get; init; }
    public DateTimeOffset? LastCacheActivityUtc { get; init; }
    public long ContextTokens { get; init; }
    public long? ContextWindow { get; init; }
    internal long? EstimatedContextWindow { get; init; }
    public bool CacheInvalidated { get; init; }
    internal IReadOnlyList<SessionActivity> Activity { get; init; } = [];
    internal bool HasPendingToolResult { get; init; }
    public bool IsNonInteractive { get; init; }
    public bool IsSubagent { get; init; }
    public bool IsArchived { get; init; }
    public string? ParentSessionId { get; init; }
    public IReadOnlyList<SessionDelegationCommand> DelegationCommands { get; init; } = [];
}

public sealed record SessionDelegationCommand(int? PromptIndex, DateTimeOffset TimestampUtc, string Command);

public sealed record LinkedDelegationSummary(
    AiProvider Provider, string SessionId, string SessionTitle, bool IsOutgoing);

public sealed record UserPromptReceipt(
    SessionPrompt Prompt,
    int StepCount,
    SessionTokenUsage Tokens,
    double WeightedTokens,
    QuotaCost Cost,
    bool ObservedFiveHour,
    bool ObservedWeekly,
    double SessionCostShare,
    IReadOnlyList<PromptCostTag> Tags,
    IReadOnlyList<LinkedDelegationSummary> Delegations)
{
    internal double ObservedFiveHourWeight { get; init; }
    internal double ObservedWeeklyWeight { get; init; }
    internal QuotaWeights? QuotaWeights { get; init; }
    internal PrepaidCreditCost PrepaidCredits { get; init; }
}

internal readonly record struct TurnCost(double? FiveHour, double? Weekly, double Credits = 0);

public sealed record ConversationSession(
    SessionTelemetryLog Log,
    SessionRunState RunState,
    CacheWarmthState CacheWarmth,
    TimeSpan? CacheTtl,
    long ContextTokens,
    SessionTokenUsage Tokens,
    double WeightedTokens,
    QuotaCost Cost,
    IReadOnlyList<UserPromptReceipt> Receipts,
    IReadOnlyList<LinkedDelegationSummary> Delegations)
{
    internal CacheProfile CacheProfile { get; init; } = CacheProfile.Default;
    internal double PhaseFraction => CacheProfile.Fraction(CacheWarmth, CacheTtl);
    public bool IsRunning => RunState != SessionRunState.Idle;
    internal bool IsWaitingForToolResult => !IsRunning && Log.HasPendingToolResult;
    internal bool CanShowCacheReminder => !IsRunning && Log.RunState == SessionRunState.Idle &&
        Log.Prompts.LastOrDefault() is not { CompletedUtc: null };
    public AiProvider Provider => Log.Provider;
    public string Id => Log.Id;
    public string Title => Log.Title;
    internal QuotaCapacityEstimate? Capacity { get; init; }

    internal double Weight(SessionTurn turn) => Capacity?.Weight(turn.Tokens, turn.Model)
        ?? QuotaCapacityEstimate.WeightTokens(Provider, turn.Tokens, turn.Model);

    internal IReadOnlyList<TurnCost> TurnCosts { get; init; } = [];
    public IReadOnlyList<SessionTurn> Turns => Log.Turns;
    public DateTimeOffset LastActivityUtc => Log.LastActivityUtc;
    internal QuotaWeights? QuotaWeights { get; init; }
    internal PrepaidCreditCost PrepaidCredits { get; init; }
}

public sealed record SessionAdvice(
    SessionAdviceKind Kind, string Message, SessionTokenUsage Tokens, QuotaCost Cost,
    int? PromptIndex = null, int? StepThreshold = null, double EstimatedFreshTokens = 0);

public sealed record SessionMonitorSnapshot(
    DateTimeOffset TimestampUtc,
    IReadOnlyList<ConversationSession> Sessions,
    IReadOnlyDictionary<AiProvider, QuotaCapacityEstimate> Capacities)
{
    internal IReadOnlyList<HistoryPoint> History { get; init; } = [];
}
