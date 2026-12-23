using System.Globalization;
using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.UI;

namespace AntigravityQuotaTray.Services;

public enum LiveHudKind
{
    CacheHot = 1,
    CacheCooling = 2,
    CacheCold = 3,
    HeavyQueryReceipt = 4,
    ToolLoop = 5,
    CacheBust = 6,
    BackgroundCostReceipt = 7,
    PromptCompleted = 8
}

public sealed record LiveHudNotification(
    string EventKey,
    LiveHudKind Kind,
    AiProvider Provider,
    string SessionId,
    string SessionTitle,
    string AssetFileName,
    string AccentHex,
    string HeadlineMetric,
    string Title,
    string Explanation,
    string Advice,
    TimeSpan? CacheTtl,
    double? CacheTtlFraction,
    bool IsCacheCountdown,
    DateTimeOffset CreatedAtUtc)
{
    internal CacheWarmthState Warmth { get; init; }
    internal bool IsEstimate { get; init; }
}

public sealed class LiveHudStateController
{
    internal static readonly TimeSpan FreshEventWindow = TimeSpan.FromMinutes(8);
    internal const long HeavyContextThreshold = 50_000;
    internal const long CompactionThreshold = 80_000;
    private const double BackgroundCostQuotaThreshold = 2.0;
    internal const int ToolLoopStepThreshold = 15;

    private readonly HashSet<string> _dismissedKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SessionBaseline> _baselines = new(StringComparer.Ordinal);
    private SessionMonitorSnapshot? _latestSnapshot;
    private ProviderAvailability _providers = new(true, true);
    private QuotaWindows _codexWindows;
    private bool _enabled = true;
    private bool _showCacheTtlCountdown = true;
    private HudOptions _options = new(new AppSettings());
    private DateTimeOffset? _monitoringStartedUtc;
    private AppLanguage _language = AppLanguage.En;
    private bool _hasPrimed;

    public LiveHudNotification? ActiveNotification { get; private set; }

    public bool UpdateSettings(AppSettings settings, DateTimeOffset? nowUtc = null)
    {
        var options = new HudOptions(settings);
        var changed = _enabled != settings.EnableLiveHudNotifications ||
            _showCacheTtlCountdown != settings.ShowCacheTtlHudCountdown ||
            _options != options ||
            _language != settings.Language;
        _enabled = settings.EnableLiveHudNotifications;
        _showCacheTtlCountdown = settings.ShowCacheTtlHudCountdown;
        _options = options;
        _language = settings.Language;

        if (!_enabled)
        {
            return ClearActive();
        }

        if (changed && _latestSnapshot is not null)
        {
            return Evaluate(_latestSnapshot, _providers, nowUtc ?? _latestSnapshot.TimestampUtc);
        }

        return false;
    }

    public bool UpdateProviders(ProviderAvailability providers, QuotaSnapshot? quota, DateTimeOffset? nowUtc = null)
    {
        var codexWindows = SessionPopupText.Windows(quota, AiProvider.Codex);
        if (_providers == providers && _codexWindows == codexWindows)
        {
            return false;
        }

        _providers = providers;
        _codexWindows = codexWindows;
        if (_latestSnapshot is not null)
        {
            return Evaluate(_latestSnapshot, _providers, nowUtc ?? _latestSnapshot.TimestampUtc);
        }

        return false;
    }

    public bool UpdateSnapshot(SessionMonitorSnapshot snapshot, ProviderAvailability? providers = null)
    {
        _monitoringStartedUtc ??= snapshot.TimestampUtc;
        _latestSnapshot = snapshot;
        if (providers.HasValue)
        {
            _providers = providers.Value;
        }

        if (!_enabled)
        {
            RecordBaselines(snapshot);
            return ClearActive();
        }

        return Evaluate(snapshot, _providers, snapshot.TimestampUtc);
    }

    public bool Tick(DateTimeOffset nowUtc)
    {
        if (!_enabled || _latestSnapshot is null)
        {
            return ClearActive();
        }

        if (ActiveNotification is null)
        {
            return false;
        }

        return Evaluate(_latestSnapshot, _providers, nowUtc);
    }

    public bool DismissByUser()
    {
        if (ActiveNotification is { } current)
        {
            _dismissedKeys.Add(current.EventKey);
            ActiveNotification = null;
            return true;
        }

        return false;
    }

    public bool DismissByClick() => DismissByUser();

    private bool ClearActive()
    {
        if (ActiveNotification is null)
        {
            return false;
        }

        ActiveNotification = null;
        return true;
    }

    private bool Evaluate(SessionMonitorSnapshot rawSnapshot, ProviderAvailability providers, DateTimeOffset nowUtc)
    {
        var previous = ActiveNotification;
        var sessions = rawSnapshot.Sessions
            .Where(s => IsProviderIncluded(providers, s.Provider))
            .Select(s => nowUtc > rawSnapshot.TimestampUtc ? SessionAnalysisRules.AtTime(s, nowUtc) : s)
            .ToArray();

        // State-driven dismissal: check if currently displayed notification was invalidated by a state change.
        if (ActiveNotification is { } active)
        {
            var matching = sessions.FirstOrDefault(s => s.Provider == active.Provider && s.Id == active.SessionId);
            var permanentlyDismiss = false;
            if (!_options.Allows(active.Kind) || matching is null ||
                IsInvalidatedBySessionState(active, matching, out permanentlyDismiss))
            {
                if (permanentlyDismiss)
                {
                    _dismissedKeys.Add(active.EventKey);
                }

                ActiveNotification = null;
            }
        }

        var candidates = new List<LiveHudNotification>();
        foreach (var session in sessions)
        {
            var sessionKey = MakeSessionKey(session.Provider, session.Id);
            _baselines.TryGetValue(sessionKey, out var baseline);

            var capacity = rawSnapshot.Capacities.TryGetValue(session.Provider, out var cap)
                ? cap
                : QuotaCapacityCalibrator.StartingPool(session.Provider);

            // Detect candidate events for this session.
            var start = candidates.Count;
            AddCandidates(candidates, session, baseline, capacity, nowUtc);
            for (var i = start; i < candidates.Count; i++)
            {
                if (candidates[i].IsCacheCountdown)
                    candidates[i] = candidates[i] with
                    {
                        Warmth = session.CacheWarmth,
                        IsEstimate = !session.CacheProfile.Measured(session.CacheWarmth)
                    };
            }
        }

        RecordBaselines(rawSnapshot);
        _hasPrimed = true;

        var best = candidates
            .Where(c => _options.Allows(c.Kind) && !_dismissedKeys.Contains(c.EventKey))
            .OrderByDescending(c => c.Kind switch
            {
                LiveHudKind.CacheBust => 6,
                LiveHudKind.ToolLoop => 5,
                LiveHudKind.HeavyQueryReceipt or LiveHudKind.BackgroundCostReceipt => 4,
                LiveHudKind.PromptCompleted => 3,
                LiveHudKind.CacheCold => 2,
                LiveHudKind.CacheCooling => 1,
                _ => 0
            })
            .ThenByDescending(c => c.CreatedAtUtc)
            .FirstOrDefault();

        ActiveNotification = best;
        return previous != ActiveNotification;
    }

    private bool IsInvalidatedBySessionState(LiveHudNotification active, ConversationSession session, out bool permanentlyDismiss)
    {
        var key = MakeSessionKey(session.Provider, session.Id);
        _baselines.TryGetValue(key, out var baseline);

        // If a new prompt or new turn started while showing a completed receipt or cache alert, dismiss immediately.
        var startedNewActivity = baseline is not null &&
            (session.Receipts.Count > baseline.ReceiptCount ||
             (session.IsRunning && !baseline.WasRunning) ||
             session.Turns.Count > baseline.TurnCount);

        permanentlyDismiss = false;
        switch (active.Kind)
        {
            case LiveHudKind.HeavyQueryReceipt:
            case LiveHudKind.BackgroundCostReceipt:
            case LiveHudKind.PromptCompleted:
                if (startedNewActivity || session.IsRunning)
                {
                    permanentlyDismiss = true;
                    return true;
                }
                return false;
            case LiveHudKind.CacheCold:
                if (startedNewActivity || session.IsRunning || session.CacheWarmth != CacheWarmthState.Cold)
                {
                    permanentlyDismiss = startedNewActivity || session.IsRunning;
                    return true;
                }
                return false;
            case LiveHudKind.CacheCooling:
                if (startedNewActivity || session.IsRunning || session.CacheWarmth != CacheWarmthState.Cooling)
                {
                    permanentlyDismiss = startedNewActivity || session.IsRunning;
                    return true;
                }
                return false;
            case LiveHudKind.CacheHot:
                if (startedNewActivity || session.IsRunning || session.CacheWarmth is not (CacheWarmthState.Hot or CacheWarmthState.Warm))
                {
                    permanentlyDismiss = startedNewActivity || session.IsRunning;
                    return true;
                }
                return false;
            case LiveHudKind.ToolLoop:
                return !session.IsRunning;
            case LiveHudKind.CacheBust:
                if (startedNewActivity && session.Turns.LastOrDefault()?.CacheBust != true)
                {
                    permanentlyDismiss = true;
                    return true;
                }
                return false;
            default:
                return false;
        }
    }

    private void AddCandidates(
        List<LiveHudNotification> target,
        ConversationSession session,
        SessionBaseline? baseline,
        QuotaCapacityEstimate capacity,
        DateTimeOffset nowUtc)
    {
        var pl = _language == AppLanguage.Pl;
        var strings = AppStrings.For(_language);
        var weekly = session.Provider == AiProvider.Codex && _codexWindows != QuotaWindows.FiveHour;
        var window = weekly ? QuotaWindows.Weekly : QuotaWindows.FiveHour;
        var quotaLabel = weekly
            ? (pl ? "limitu tygodniowego" : "of weekly quota")
            : (pl ? "limitu 5h" : "of 5h quota");
        string QuotaText(QuotaCost cost) =>
            $"{SessionPopupText.Percent(WindowPercent(cost, weekly), strings)} {quotaLabel}";
        var sessionSummary = WindowPercent(session.Cost, weekly) > 0
            ? (pl ? $"\nSesja łącznie: {QuotaText(session.Cost)}" : $"\nSession total: {QuotaText(session.Cost)}")
            : "";
        string PromptMetric(UserPromptReceipt receipt) =>
            SessionPopupText.ChargedWindows(window, receipt.QuotaWeights) == QuotaWindows.None
                ? (pl ? "Brak rozliczenia zapytania" : "Prompt usage unavailable")
                : QuotaText(receipt.Cost);
        var lastTurn = session.Turns.LastOrDefault();
        var lastReceipt = session.Receipts.LastOrDefault();
        var interactive = !session.Log.IsNonInteractive && !session.Log.IsSubagent;

        // 1. Cache bust (model switch / reload without cache)
        if (interactive && lastTurn is { CacheBust: true } && nowUtc - lastTurn.TimestampUtc <= FreshEventWindow)
        {
            var bustWeight = capacity.Weight(lastTurn.Tokens, lastTurn.Model);
            target.Add(new LiveHudNotification(
                EventKey: $"bust:{session.Provider}:{session.Id}:{lastTurn.TimestampUtc.ToUnixTimeSeconds()}",
                Kind: LiveHudKind.CacheBust,
                Provider: session.Provider,
                SessionId: session.Id,
                SessionTitle: session.Title,
                AssetFileName: "hud-cache-bust.png",
                AccentHex: "#A855F7",
                HeadlineMetric: $"~{QuotaText(capacity.Estimate(bustWeight))}",
                Title: pl ? "Przeładowanie bez cache" : "Cache bust on model switch",
                Explanation: (pl
                    ? $"Zmiana modelu przeładowała {FormatTokens(lastTurn.Tokens.Fresh)} świeżych tokenów."
                    : $"Switching models reloaded {FormatTokens(lastTurn.Tokens.Fresh)} fresh tokens.") + sessionSummary,
                Advice: pl
                    ? "Jeśli planujesz kolejną zmianę modelu, rozważ najpierw skrócenie kontekstu."
                    : "If you plan another model switch, consider shortening the context first.",
                CacheTtl: null,
                CacheTtlFraction: null,
                IsCacheCountdown: false,
                CreatedAtUtc: lastTurn.TimestampUtc));
        }

        // 2. Long tool loop in progress
        if (interactive && session.IsRunning &&
            lastReceipt is { Prompt.CompletedUtc: null, StepCount: >= ToolLoopStepThreshold } &&
            session.Turns.Any(turn => turn.PromptIndex == lastReceipt.Prompt.Index && turn.ToolCalls is { Count: > 0 }))
        {
            target.Add(new LiveHudNotification(
                EventKey: $"loop:{session.Provider}:{session.Id}:{lastReceipt.Prompt.Index}",
                Kind: LiveHudKind.ToolLoop,
                Provider: session.Provider,
                SessionId: session.Id,
                SessionTitle: session.Title,
                AssetFileName: "hud-loop-vortex.png",
                AccentHex: "#10B981",
                HeadlineMetric: PromptMetric(lastReceipt),
                Title: pl ? $"Długie zadanie ({lastReceipt.StepCount} kroków)" : $"Long prompt ({lastReceipt.StepCount} steps)",
                Explanation: (pl
                    ? "Zapytanie nadal trwa i korzystało już z narzędzi."
                    : "This prompt is still running and has used tools.") + sessionSummary,
                Advice: pl
                    ? "Sprawdź postęp. Jeśli agent utknął, przerwij i doprecyzuj cel."
                    : "Check the progress. If the agent is stuck, pause and clarify the goal.",
                CacheTtl: null,
                CacheTtlFraction: null,
                IsCacheCountdown: false,
                CreatedAtUtc: session.LastActivityUtc));
        }

        // 3. Cost receipt (completed prompt)
        var receiptThreshold = interactive ? _options.HeavyPromptPercent : BackgroundCostQuotaThreshold;
        if (lastReceipt is { Prompt.CompletedUtc: { } completedUtc } &&
            !session.IsRunning && nowUtc - completedUtc <= FreshEventWindow &&
            WindowPercent(lastReceipt.Cost, weekly) >= receiptThreshold)
        {
            var isNewOrExisting = !interactive || !_hasPrimed || baseline is null || baseline.WasRunning ||
                session.Receipts.Count > baseline.ReceiptCount ||
                ActiveNotification?.EventKey == $"receipt:{session.Provider}:{session.Id}:{lastReceipt.Prompt.Index}";
            if (isNewOrExisting)
            {
                var needsCompact = interactive && session.ContextTokens >= CompactionThreshold;
                var receiptTtl = interactive && _showCacheTtlCountdown ? session.CacheTtl : null;
                target.Add(new LiveHudNotification(
                    EventKey: $"receipt:{session.Provider}:{session.Id}:{lastReceipt.Prompt.Index}",
                    Kind: interactive ? LiveHudKind.HeavyQueryReceipt : LiveHudKind.BackgroundCostReceipt,
                    Provider: session.Provider,
                    SessionId: session.Id,
                    SessionTitle: session.Title,
                    AssetFileName: "hud-query-receipt.png",
                    AccentHex: "#F59E0B",
                    HeadlineMetric: PromptMetric(lastReceipt),
                    Title: interactive
                        ? (pl ? "Rachunek za ciężkie zapytanie" : "Heavy prompt receipt")
                        : (pl ? "Koszt zadania w tle" : "Background task cost"),
                    Explanation: (pl
                        ? $"{lastReceipt.StepCount} kroków · kontekst {FormatTokens(session.ContextTokens)} · {FormatTokens(lastReceipt.Tokens.Total)} tok."
                        : $"{lastReceipt.StepCount} steps · {FormatTokens(session.ContextTokens)} context · {FormatTokens(lastReceipt.Tokens.Total)} tok.") + sessionSummary,
                    Advice: needsCompact
                        ? (pl ? "Kontekst przekroczył 80k — uruchom /compact przed kolejnym pytaniem." : "Context exceeded 80k — run /compact before the next prompt.")
                        : (pl ? "Kliknij kartę, aby sprawdzić szczegóły użycia." : "Click the card to inspect usage details."),
                    CacheTtl: receiptTtl,
                    CacheTtlFraction: receiptTtl.HasValue ? session.PhaseFraction : null,
                    IsCacheCountdown: receiptTtl is { TotalSeconds: > 0 },
                    CreatedAtUtc: completedUtc));
            }
        }

        if (_options.PromptCompleted && interactive && !session.IsRunning &&
            lastReceipt?.Prompt.CompletedUtc is { } finishedUtc &&
            finishedUtc > _monitoringStartedUtc && nowUtc >= finishedUtc &&
            nowUtc - finishedUtc < TimeSpan.FromSeconds(12))
        {
            target.Add(new LiveHudNotification(
                EventKey: $"receipt:{session.Provider}:{session.Id}:{lastReceipt.Prompt.Index}",
                Kind: LiveHudKind.PromptCompleted,
                Provider: session.Provider,
                SessionId: session.Id,
                SessionTitle: session.Title,
                AssetFileName: "hud-query-receipt.png",
                AccentHex: "#34D399",
                HeadlineMetric: "",
                Title: strings.PromptCompletedHudLabel,
                Explanation: "",
                Advice: "",
                CacheTtl: null,
                CacheTtlFraction: null,
                IsCacheCountdown: false,
                CreatedAtUtc: finishedUtc));
        }

        if (!interactive || !session.CanShowCacheReminder || session.ContextTokens < HeavyContextThreshold ||
            session.Log.CacheInvalidated || session.Log.LastCacheActivityUtc is not { } lastCacheActivity)
        {
            return;
        }

        var reloadQuota = QuotaText(EstimateColdReloadSavings(session, capacity));
        var saveMetric = pl ? $"Oszczędź ~{reloadQuota}" : $"Save ~{reloadQuota}";

        if (session.CacheWarmth == CacheWarmthState.Cold)
        {
            var expiredAt = lastCacheActivity + session.CacheProfile.CoolingEnd;
            if (nowUtc >= expiredAt && nowUtc - expiredAt <= TimeSpan.FromMinutes(3))
            {
                target.Add(new LiveHudNotification(
                    EventKey: $"cold:{session.Provider}:{session.Id}:{lastCacheActivity.ToUnixTimeSeconds()}",
                    Kind: LiveHudKind.CacheCold,
                    Provider: session.Provider,
                    SessionId: session.Id,
                    SessionTitle: session.Title,
                    AssetFileName: "hud-cache-frost.png",
                    AccentHex: "#38BDF8",
                    HeadlineMetric: pl ? $"~{reloadQuota} przy wznowieniu" : $"~{reloadQuota} on resume",
                    Title: pl ? "Cache prawdopodobnie zamrożony" : "Cache likely frozen",
                    Explanation: pl
                        ? $"Wznowienie sesji może przeładować {FormatTokens(session.ContextTokens)} tokenów kontekstu."
                        : $"Resuming this session may reload {FormatTokens(session.ContextTokens)} context tokens.",
                    Advice: pl
                        ? "Jeśli zmieniasz temat, zacznij nowy wątek."
                        : "If you're switching topics, start a fresh thread.",
                    CacheTtl: TimeSpan.Zero,
                    CacheTtlFraction: 0.0,
                    IsCacheCountdown: true,
                    CreatedAtUtc: expiredAt));
            }
        }
        else if (session.CacheWarmth == CacheWarmthState.Cooling && session.CacheTtl is { TotalSeconds: > 0 } coolingTtl)
        {
            target.Add(new LiveHudNotification(
                EventKey: $"ttl:{session.Provider}:{session.Id}:{session.LastActivityUtc.ToUnixTimeSeconds()}",
                Kind: LiveHudKind.CacheCooling,
                Provider: session.Provider,
                SessionId: session.Id,
                SessionTitle: session.Title,
                AssetFileName: "hud-cache-transition.png",
                AccentHex: "#38BDF8",
                HeadlineMetric: saveMetric,
                Title: strings.ExpiringCacheHudLabel,
                Explanation: pl
                    ? $"Szansa na ponowne użycie kontekstu ({FormatTokens(session.ContextTokens)}) spada."
                    : $"Reuse of {FormatTokens(session.ContextTokens)} context tokens is less likely.",
                Advice: pl
                    ? "Jeśli masz już kolejne powiązane pytanie, możesz jeszcze wykorzystać cache."
                    : "If your next related prompt is ready, it can still reuse the cache.",
                CacheTtl: coolingTtl,
                CacheTtlFraction: session.PhaseFraction,
                IsCacheCountdown: true,
                CreatedAtUtc: session.LastActivityUtc));
        }
        else if (session.CacheWarmth is CacheWarmthState.Hot or CacheWarmthState.Warm && session.CacheTtl is { TotalSeconds: > 0 } hotTtl)
        {
            target.Add(new LiveHudNotification(
                EventKey: $"ttl:{session.Provider}:{session.Id}:{session.LastActivityUtc.ToUnixTimeSeconds()}",
                Kind: LiveHudKind.CacheHot,
                Provider: session.Provider,
                SessionId: session.Id,
                SessionTitle: session.Title,
                AssetFileName: "hud-cache-fire.png",
                AccentHex: session.CacheWarmth == CacheWarmthState.Warm ? "#34D399" : "#F97316",
                HeadlineMetric: saveMetric,
                Title: strings.DescribeCacheState(session.CacheWarmth),
                Explanation: pl
                    ? $"Szacowany czas do kolejnego progu dla {FormatTokens(session.ContextTokens)} tokenów."
                    : $"Estimated time to the next threshold for {FormatTokens(session.ContextTokens)} tokens.",
                Advice: pl
                    ? "Kolejne powiązane pytanie może wykorzystać ten cache."
                    : "Your next related prompt may reuse this cache.",
                CacheTtl: hotTtl,
                CacheTtlFraction: session.PhaseFraction,
                IsCacheCountdown: true,
                CreatedAtUtc: session.LastActivityUtc));
        }
    }

    private void RecordBaselines(SessionMonitorSnapshot snapshot)
    {
        foreach (var session in snapshot.Sessions)
        {
            var key = MakeSessionKey(session.Provider, session.Id);
            _baselines[key] = new SessionBaseline(
                session.IsRunning,
                session.Receipts.Count,
                session.Turns.Count);
        }
    }

    private static QuotaCost EstimateColdReloadSavings(ConversationSession session, QuotaCapacityEstimate capacity)
    {
        var freshWeight = capacity.Weight(new SessionTokenUsage(session.ContextTokens, 0, 0), session.Log.CurrentModel);
        var warmWeight = capacity.Weight(new SessionTokenUsage(0, session.ContextTokens, 0), session.Log.CurrentModel);
        return capacity.Estimate(Math.Max(0, freshWeight - warmWeight));
    }

    private static bool IsProviderIncluded(ProviderAvailability providers, AiProvider provider) =>
        provider == AiProvider.Antigravity ? providers.Antigravity : providers.Codex;

    private static string MakeSessionKey(AiProvider provider, string id) => $"{provider}:{id}";

    private static double WindowPercent(QuotaCost cost, bool weekly) =>
        weekly ? cost.WeeklyPercent : cost.FiveHourPercent;

    internal static string FormatTtl(TimeSpan ttl)
    {
        var clamped = TimeSpan.FromSeconds(Math.Ceiling(Math.Max(0, ttl.TotalSeconds)));
        return $"{(int)clamped.TotalMinutes}:{clamped.Seconds:00}";
    }

    private static string FormatTokens(long tokens) => tokens switch
    {
        >= 1_000_000 => $"{tokens / 1_000_000.0:0.0}M",
        >= 1_000 => $"{tokens / 1_000.0:0}k",
        _ => tokens.ToString(CultureInfo.InvariantCulture)
    };

    private sealed record SessionBaseline(
        bool WasRunning,
        int ReceiptCount,
        int TurnCount);

    private sealed record HudOptions(
        bool PromptCompleted, bool HeavyPrompt, double HeavyPromptPercent, bool BackgroundCost, bool ToolLoop,
        bool CacheBust, bool CacheHot, bool CacheCooling, bool CacheCold)
    {
        public HudOptions(AppSettings settings) : this(
            settings.ShowPromptCompletedHud, settings.ShowHeavyPromptHud, settings.HeavyPromptHudPercent, settings.ShowBackgroundCostHud,
            settings.ShowToolLoopHudNotifications, settings.ShowCacheBustHud, settings.ShowWarmCacheHud,
            settings.ShowExpiringCacheHud, settings.ShowExpiredCacheHud)
        {
        }

        public bool Allows(LiveHudKind kind) => kind switch
        {
            LiveHudKind.PromptCompleted => PromptCompleted,
            LiveHudKind.HeavyQueryReceipt => HeavyPrompt,
            LiveHudKind.BackgroundCostReceipt => BackgroundCost,
            LiveHudKind.ToolLoop => ToolLoop,
            LiveHudKind.CacheBust => CacheBust,
            LiveHudKind.CacheHot => CacheHot,
            LiveHudKind.CacheCooling => CacheCooling,
            LiveHudKind.CacheCold => CacheCold,
            _ => false
        };
    }
}
