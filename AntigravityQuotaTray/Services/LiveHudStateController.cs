using System.Globalization;
using AntigravityQuotaTray.Models;

namespace AntigravityQuotaTray.Services;

public enum LiveHudKind
{
    CacheHot = 1,
    CacheCooling = 2,
    CacheCold = 3,
    HeavyQueryReceipt = 4,
    ToolLoop = 5,
    CacheBust = 6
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
    DateTimeOffset CreatedAtUtc);

public sealed class LiveHudStateController
{
    internal static readonly TimeSpan CacheLifetime = SessionAnalysisRules.CacheLifetime;
    internal static readonly TimeSpan CoolingThreshold = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan FreshEventWindow = TimeSpan.FromMinutes(8);
    internal const long HeavyContextThreshold = 50_000;
    internal const long CompactionThreshold = 80_000;
    internal const double HeavyPromptFiveHourThreshold = 2.0;
    internal const int ToolLoopStepThreshold = 15;

    private readonly HashSet<string> _dismissedKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SessionBaseline> _baselines = new(StringComparer.Ordinal);
    private SessionMonitorSnapshot? _latestSnapshot;
    private ProviderAvailability _providers = new(true, true);
    private bool _enabled = true;
    private bool _showCacheTtlCountdown = true;
    private bool _showToolLoopNotifications = true;
    private AppLanguage _language = AppLanguage.En;
    private bool _hasPrimed;

    public LiveHudNotification? ActiveNotification { get; private set; }

    public bool UpdateSettings(AppSettings settings, DateTimeOffset? nowUtc = null)
    {
        var changed = _enabled != settings.EnableLiveHudNotifications ||
            _showCacheTtlCountdown != settings.ShowCacheTtlHudCountdown ||
            _showToolLoopNotifications != settings.ShowToolLoopHudNotifications ||
            _language != settings.Language;
        _enabled = settings.EnableLiveHudNotifications;
        _showCacheTtlCountdown = settings.ShowCacheTtlHudCountdown;
        _showToolLoopNotifications = settings.ShowToolLoopHudNotifications;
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

    public bool UpdateProviders(ProviderAvailability providers, DateTimeOffset? nowUtc = null)
    {
        if (_providers == providers)
        {
            return false;
        }

        _providers = providers;
        if (_latestSnapshot is not null)
        {
            return Evaluate(_latestSnapshot, _providers, nowUtc ?? _latestSnapshot.TimestampUtc);
        }

        return false;
    }

    public bool UpdateSnapshot(SessionMonitorSnapshot snapshot, ProviderAvailability? providers = null)
    {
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

    public bool NotifySessionPopupOpened() => DismissByUser();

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
            if (matching is null || IsInvalidatedBySessionState(active, matching, out permanentlyDismiss))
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
            AddCandidates(candidates, session, baseline, capacity, nowUtc);
        }

        RecordBaselines(rawSnapshot);
        _hasPrimed = true;

        var best = candidates
            .Where(c => !_dismissedKeys.Contains(c.EventKey))
            .OrderByDescending(c => (int)c.Kind)
            .ThenByDescending(c => c.CreatedAtUtc)
            .FirstOrDefault();

        if (best is null)
        {
            ActiveNotification = null;
            return previous != ActiveNotification;
        }

        if (ActiveNotification is { } current)
        {
            if (current.EventKey == best.EventKey || (int)best.Kind >= (int)current.Kind)
            {
                ActiveNotification = best;
            }

            return previous != ActiveNotification;
        }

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
                return !_showCacheTtlCountdown;
            case LiveHudKind.CacheCooling:
                if (startedNewActivity || session.IsRunning || session.CacheWarmth != CacheWarmthState.Cooling || !_showCacheTtlCountdown)
                {
                    permanentlyDismiss = startedNewActivity || session.IsRunning;
                    return true;
                }
                return false;
            case LiveHudKind.CacheHot:
                if (startedNewActivity || session.IsRunning || session.CacheWarmth != CacheWarmthState.Hot || !_showCacheTtlCountdown)
                {
                    permanentlyDismiss = startedNewActivity || session.IsRunning;
                    return true;
                }
                return false;
            case LiveHudKind.ToolLoop:
                return !_showToolLoopNotifications || !session.IsRunning;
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
        var culture = CultureInfo.GetCultureInfo(pl ? "pl-PL" : "en-US");
        var lastTurn = session.Turns.LastOrDefault();
        var lastReceipt = session.Receipts.LastOrDefault();

        // 1. Cache bust (model switch / reload without cache)
        if (lastTurn is { CacheBust: true } && nowUtc - lastTurn.TimestampUtc <= FreshEventWindow)
        {
            var bustCost = capacity.Estimate5hPercent(lastTurn.Tokens, lastTurn.Model);
            var metric = FormatPercent(bustCost, culture, pl ? "-{0} limitu 5h" : "-{0} 5h quota");
            target.Add(new LiveHudNotification(
                EventKey: $"bust:{session.Provider}:{session.Id}:{lastTurn.TimestampUtc.ToUnixTimeSeconds()}",
                Kind: LiveHudKind.CacheBust,
                Provider: session.Provider,
                SessionId: session.Id,
                SessionTitle: session.Title,
                AssetFileName: "hud-cache-bust.png",
                AccentHex: "#A855F7",
                HeadlineMetric: metric,
                Title: pl ? "Przeładowanie bez cache" : "Cache bust on model switch",
                Explanation: pl
                    ? $"Zmiana modelu w „{Shorten(session.Title, 30)}” przeładowała {FormatTokens(lastTurn.Tokens.Fresh)} świeżych tokenów."
                    : $"Model switch in \"{Shorten(session.Title, 30)}\" reloaded {FormatTokens(lastTurn.Tokens.Fresh)} fresh tokens.",
                Advice: pl
                    ? "Trzymaj jeden model w długiej sesji lub użyj /compact przed przełączeniem."
                    : "Stick to one model in long sessions or run /compact before switching.",
                CacheTtl: null,
                CacheTtlFraction: null,
                IsCacheCountdown: false,
                CreatedAtUtc: lastTurn.TimestampUtc));
        }

        // 2. Long tool loop in progress
        if (_showToolLoopNotifications && session.IsRunning && lastReceipt is { StepCount: >= ToolLoopStepThreshold })
        {
            var loopMetric = FormatPercent(lastReceipt.Cost.FiveHourPercent, culture, pl ? "-{0} limitu 5h" : "-{0} 5h quota");
            target.Add(new LiveHudNotification(
                EventKey: $"loop:{session.Provider}:{session.Id}:{lastReceipt.Prompt.Index}",
                Kind: LiveHudKind.ToolLoop,
                Provider: session.Provider,
                SessionId: session.Id,
                SessionTitle: session.Title,
                AssetFileName: "hud-loop-vortex.png",
                AccentHex: "#10B981",
                HeadlineMetric: loopMetric,
                Title: pl ? $"Długa pętla ({lastReceipt.StepCount} kroków)" : $"Long tool loop ({lastReceipt.StepCount} steps)",
                Explanation: pl
                    ? $"Sesja „{Shorten(session.Title, 28)}” wykonała już {lastReceipt.StepCount} kroków w jednym pytaniu."
                    : $"\"{Shorten(session.Title, 28)}\" has run {lastReceipt.StepCount} tool steps in a single prompt.",
                Advice: pl
                    ? "Sprawdź, czy agent nie kręci się w kółko; przerwij i doprecyzuj cel."
                    : "Check if the agent is looping; pause and narrow the next instruction.",
                CacheTtl: null,
                CacheTtlFraction: null,
                IsCacheCountdown: false,
                CreatedAtUtc: session.LastActivityUtc));
        }

        // 3. Heavy query receipt (completed prompt)
        var isHeavyReceipt = lastReceipt is not null &&
            !session.IsRunning &&
            (lastReceipt.Cost.FiveHourPercent >= HeavyPromptFiveHourThreshold ||
             lastReceipt.Tags.Contains(PromptCostTag.HeavyPrompt) ||
             lastReceipt.Tags.Contains(PromptCostTag.HeavyContext));

        if (isHeavyReceipt && lastReceipt is not null && nowUtc - session.LastActivityUtc <= FreshEventWindow)
        {
            var isNewOrExisting = !_hasPrimed || baseline is null || baseline.WasRunning || session.Receipts.Count > baseline.ReceiptCount ||
                (ActiveNotification?.EventKey == $"receipt:{session.Provider}:{session.Id}:{lastReceipt.Prompt.Index}");
            if (isNewOrExisting)
            {
                var metric = FormatPercent(lastReceipt.Cost.FiveHourPercent, culture, pl ? "-{0} limitu 5h" : "-{0} 5h quota");
                var needsCompact = !session.Log.IsNonInteractive && session.ContextTokens >= CompactionThreshold;
                var nonInteractiveHeavy = session.Log.IsNonInteractive && session.ContextTokens >= CompactionThreshold;
                target.Add(new LiveHudNotification(
                    EventKey: $"receipt:{session.Provider}:{session.Id}:{lastReceipt.Prompt.Index}",
                    Kind: LiveHudKind.HeavyQueryReceipt,
                    Provider: session.Provider,
                    SessionId: session.Id,
                    SessionTitle: session.Title,
                    AssetFileName: "hud-query-receipt.png",
                    AccentHex: "#F59E0B",
                    HeadlineMetric: metric,
                    Title: pl ? "Rachunek za ciężkie zapytanie" : "Heavy prompt receipt",
                    Explanation: pl
                        ? $"{lastReceipt.StepCount} kroków · kontekst {FormatTokens(session.ContextTokens)} · {FormatTokens(lastReceipt.Tokens.Total)} tok."
                        : $"{lastReceipt.StepCount} steps · {FormatTokens(session.ContextTokens)} context · {FormatTokens(lastReceipt.Tokens.Total)} tok.",
                    Advice: needsCompact
                        ? (pl ? "Kontekst przekroczył 80k — uruchom /compact przed kolejnym pytaniem." : "Context exceeded 80k — run /compact before the next prompt.")
                        : nonInteractiveHeavy
                            ? (pl ? "Długi przebieg bez interakcji — dziel kolejne zadania na mniejsze etapy." : "Large non-interactive run — split future tasks into smaller stages.")
                            : (pl ? "Kliknij kartę, aby obejrzeć rozbicie kroków i oszczędności." : "Click to inspect step breakdown and Cost Coach tips."),
                    CacheTtl: session.CacheTtl,
                    CacheTtlFraction: ComputeTtlFraction(session.CacheTtl),
                    IsCacheCountdown: session.CacheTtl is { TotalSeconds: > 0 },
                    CreatedAtUtc: session.LastActivityUtc));
            }
        }

        // 4-6. Fire & Ice Cache TTL notifications (only when enabled & session is idle with meaningful context)
        if (!_showCacheTtlCountdown || session.IsRunning || session.ContextTokens < HeavyContextThreshold)
        {
            return;
        }

        var reloadCost = EstimateColdReloadSavingsPercent(session, capacity);
        var saveMetric = FormatPercent(reloadCost, culture, pl ? "Oszczędź ~{0} 5h" : "Save ~{0} 5h");

        if (session.CacheWarmth == CacheWarmthState.Cold)
        {
            var justExpired = (baseline is not null && baseline.CacheWarmth != CacheWarmthState.Cold) ||
                (nowUtc - session.LastActivityUtc <= CacheLifetime + TimeSpan.FromMinutes(3));
            if (justExpired)
            {
                var lostMetric = FormatPercent(reloadCost, culture, pl ? "+{0} 5h przy wznowieniu" : "+{0} 5h on resume");
                target.Add(new LiveHudNotification(
                    EventKey: $"cold:{session.Provider}:{session.Id}:{session.LastActivityUtc.ToUnixTimeSeconds()}",
                    Kind: LiveHudKind.CacheCold,
                    Provider: session.Provider,
                    SessionId: session.Id,
                    SessionTitle: session.Title,
                    AssetFileName: "hud-cache-frost.png",
                    AccentHex: "#38BDF8",
                    HeadlineMetric: lostMetric,
                    Title: pl ? "Cache sesji wystygł" : "Session cache expired",
                    Explanation: pl
                        ? $"Kontekst {FormatTokens(session.ContextTokens)} w „{Shorten(session.Title, 26)}” wymaga pełnego przeładowania."
                        : $"{FormatTokens(session.ContextTokens)} context in \"{Shorten(session.Title, 26)}\" will reload cold.",
                    Advice: pl
                        ? "Rozważ /compact albo nowy wątek, jeśli zmieniasz temat."
                        : "Consider /compact or a fresh thread if switching topics.",
                    CacheTtl: TimeSpan.Zero,
                    CacheTtlFraction: 0.0,
                    IsCacheCountdown: true,
                    CreatedAtUtc: session.LastActivityUtc + CacheLifetime));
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
                Title: pl ? "Ostatnia minuta ciepłego cache" : "Final minute of warm cache",
                Explanation: pl
                    ? $"Cache dla {FormatTokens(session.ContextTokens)} wygaśnie za {FormatTtl(coolingTtl)}."
                    : $"Cache for {FormatTokens(session.ContextTokens)} expires in {FormatTtl(coolingTtl)}.",
                Advice: pl
                    ? "Wyślij kolejne pytanie teraz, aby uniknąć pełnego przeładowania."
                    : "Send your next prompt now to avoid a cold context reload.",
                CacheTtl: coolingTtl,
                CacheTtlFraction: ComputeTtlFraction(coolingTtl),
                IsCacheCountdown: true,
                CreatedAtUtc: session.LastActivityUtc));
        }
        else if (session.CacheWarmth == CacheWarmthState.Hot && session.CacheTtl is { TotalSeconds: > 0 } hotTtl)
        {
            target.Add(new LiveHudNotification(
                EventKey: $"ttl:{session.Provider}:{session.Id}:{session.LastActivityUtc.ToUnixTimeSeconds()}",
                Kind: LiveHudKind.CacheHot,
                Provider: session.Provider,
                SessionId: session.Id,
                SessionTitle: session.Title,
                AssetFileName: "hud-cache-fire.png",
                AccentHex: "#F97316",
                HeadlineMetric: saveMetric,
                Title: pl ? "Gorący cache sesji" : "Warm session cache",
                Explanation: pl
                    ? $"Kontekst {FormatTokens(session.ContextTokens)} jest ciepły jeszcze przez {FormatTtl(hotTtl)}."
                    : $"{FormatTokens(session.ContextTokens)} context stays warm for {FormatTtl(hotTtl)}.",
                Advice: pl
                    ? "Kontynuuj w oknie 5 min, żeby płacić 10% za odczyt z cache."
                    : "Continue within 5 min to keep paying 10% cached input cost.",
                CacheTtl: hotTtl,
                CacheTtlFraction: ComputeTtlFraction(hotTtl),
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
                session.CacheWarmth,
                session.Receipts.Count,
                session.Turns.Count,
                session.LastActivityUtc);
        }
    }

    private static double EstimateColdReloadSavingsPercent(ConversationSession session, QuotaCapacityEstimate capacity)
    {
        var freshWeight = QuotaCapacityEstimate.WeightTokens(session.Provider, new SessionTokenUsage(session.ContextTokens, 0, 0), session.Log.CurrentModel);
        var warmWeight = QuotaCapacityEstimate.WeightTokens(session.Provider, new SessionTokenUsage(0, session.ContextTokens, 0), session.Log.CurrentModel);
        return Math.Max(0.1, capacity.Estimate(Math.Max(0, freshWeight - warmWeight)).FiveHourPercent);
    }

    private static double? ComputeTtlFraction(TimeSpan? ttl) =>
        ttl is { } value ? Math.Clamp(value.TotalSeconds / CacheLifetime.TotalSeconds, 0.0, 1.0) : null;

    private static bool IsProviderIncluded(ProviderAvailability providers, AiProvider provider) =>
        provider == AiProvider.Antigravity ? providers.Antigravity : providers.Codex;

    private static string MakeSessionKey(AiProvider provider, string id) => $"{provider}:{id}";

    private static string FormatPercent(double percent, CultureInfo culture, string format)
    {
        var pctText = percent >= 10
            ? percent.ToString("0.#", culture) + "%"
            : percent.ToString("0.0", culture) + "%";
        return string.Format(culture, format, pctText);
    }

    internal static string FormatTtl(TimeSpan ttl)
    {
        var clamped = ttl < TimeSpan.Zero ? TimeSpan.Zero : ttl;
        return $"{(int)clamped.TotalMinutes}:{clamped.Seconds:00}";
    }

    private static string FormatTokens(long tokens) => tokens switch
    {
        >= 1_000_000 => $"{tokens / 1_000_000.0:0.0}M",
        >= 1_000 => $"{tokens / 1_000.0:0}k",
        _ => tokens.ToString(CultureInfo.InvariantCulture)
    };

    private static string Shorten(string value, int maxLen) =>
        string.IsNullOrWhiteSpace(value) ? "Session" :
        value.Length <= maxLen ? value : value[..(maxLen - 1)] + "…";

    private sealed record SessionBaseline(
        bool WasRunning,
        CacheWarmthState CacheWarmth,
        int ReceiptCount,
        int TurnCount,
        DateTimeOffset LastActivityUtc);
}
