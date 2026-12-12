using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;

namespace AntigravityQuotaTray.UI;

internal readonly record struct SessionKey(AiProvider Provider, string Id)
{
    internal string AppTarget => Provider switch
    {
        AiProvider.Codex when Guid.TryParse(Id, out var id) => $"codex://threads/{id:D}",
        AiProvider.Codex => "codex://launch",
        _ => "antigravity://focus"
    };

    public static SessionKey From(ConversationSession session) => new(session.Provider, session.Id);
}

internal readonly record struct SessionTreeEntry(ConversationSession Session, SessionKey? Parent);

internal sealed class SessionAccordionState
{
    private SessionKey? _selection;

    public SessionKey? Update(IReadOnlyList<ConversationSession> sessions)
    {
        if (_selection is { } key && !sessions.Any(session => SessionKey.From(session) == key))
        {
            Reset();
        }

        return _selection;
    }

    public void Toggle(SessionKey key)
    {
        _selection = _selection == key ? null : key;
    }

    public void Select(SessionKey key) => _selection = key;

    public void Reset() => _selection = null;
}

internal static class SessionPopupState
{
    public const double MinimumRowOpacity = 0.3;
    private static readonly TimeSpan FullOpacityTime = SessionAnalysisRules.CacheLifetime + TimeSpan.FromMinutes(1);
    private static readonly TimeSpan FullyFadedAge = TimeSpan.FromMinutes(30);

    public static DateTimeOffset? RowActivity(ConversationSession session)
    {
        if (session.IsRunning)
            return null;

        return !session.Log.CacheInvalidated && session.Log.LastCacheActivityUtc is { } cacheActivity &&
            cacheActivity > session.LastActivityUtc ? cacheActivity : session.LastActivityUtc;
    }

    public static double RowOpacity(DateTimeOffset? activityUtc, DateTimeOffset now)
    {
        if (activityUtc is null)
            return 1;

        var age = now - activityUtc.Value;
        if (age >= FullyFadedAge)
            return MinimumRowOpacity;

        var progress = Math.Max(0, (age - FullOpacityTime) / (FullyFadedAge - FullOpacityTime));
        return 1 - (1 - MinimumRowOpacity) * progress;
    }

    public static bool Includes(ProviderAvailability providers, AiProvider provider) => provider switch
    {
        AiProvider.Antigravity => providers.Antigravity,
        AiProvider.Codex => providers.Codex,
        _ => false
    };

    public static SessionKey? ForegroundSession(SessionMonitorSnapshot snapshot, ForegroundChat? foreground)
    {
        if (foreground is not { } chat || SessionLogBuilder.CleanTitle(chat.Title) is not { } title)
            return null;

        var matches = snapshot.Sessions
            .Where(session => session.Provider == chat.Provider && !session.Log.IsArchived &&
                !session.Log.IsSubagent && !session.Log.IsNonInteractive &&
                session.LastActivityUtc <= snapshot.TimestampUtc &&
                string.Equals(session.Title.Trim(), title, StringComparison.Ordinal))
            .Select(SessionKey.From).Distinct().Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    public static QuotaCapacityEstimate Capacity(SessionMonitorSnapshot snapshot, AiProvider provider) =>
        snapshot.Capacities.GetValueOrDefault(provider) ?? QuotaCapacityCalibrator.StartingPool(provider);

    public static IReadOnlyList<SessionTreeEntry> Sessions(SessionMonitorSnapshot snapshot,
        ProviderAvailability providers, AiProvider? provider, SessionWindow window, SessionKey? foreground = null)
    {
        var cutoff = SessionAnalysisRules.Cutoff(snapshot.TimestampUtc, window);
        var eligible = snapshot.Sessions.Where(session => !session.Log.IsArchived && Includes(providers, session.Provider) &&
            (provider is null || session.Provider == provider) && session.LastActivityUtc <= snapshot.TimestampUtc)
            .OrderByDescending(session => session.IsRunning).ThenByDescending(session => session.LastActivityUtc)
            .DistinctBy(session => Key(session.Provider, session.Id)).ToArray();
        var byId = eligible.ToDictionary(session => Key(session.Provider, session.Id));
        var children = eligible.ToLookup(ParentKey);
        var visible = new HashSet<SessionKey>();
        foreach (var session in eligible.Where(session => session.LastActivityUtc >= cutoff))
        {
            ConversationSession? current = session;
            while (current is not null && visible.Add(Key(current.Provider, current.Id)) &&
                   ParentKey(current) is { } parent)
            {
                current = byId.GetValueOrDefault(parent);
            }
        }

        var branchActivity = new Dictionary<SessionKey, (bool IsRunning, DateTimeOffset LastActivityUtc)>();
        var visiting = new HashSet<SessionKey>();

        var result = new List<SessionTreeEntry>();
        var roots = eligible.Where(session => !session.Log.IsSubagent &&
            (ParentKey(session) is not { } parent || !byId.ContainsKey(parent))).ToArray();
        var placed = new HashSet<SessionKey>();
        foreach (var root in roots
            .Where(session => visible.Contains(Key(session.Provider, session.Id)))
            .OrderByDescending(session => BranchActivity(Key(session.Provider, session.Id)).IsRunning)
            .ThenByDescending(session => BranchActivity(Key(session.Provider, session.Id)).LastActivityUtc))
        {
            AddBranch(root, null);
        }

        // An interactive branch still belongs in the list if its ancestors cannot be displayed.
        foreach (var session in eligible
            .Where(session => !session.Log.IsSubagent && visible.Contains(Key(session.Provider, session.Id)))
            .OrderByDescending(session => BranchActivity(Key(session.Provider, session.Id)).IsRunning)
            .ThenByDescending(session => BranchActivity(Key(session.Provider, session.Id)).LastActivityUtc))
        {
            AddBranch(session, null);
        }

        if (foreground is { } focused && byId.TryGetValue(Key(focused.Provider, focused.Id), out var active) &&
            !placed.Contains(Key(active.Provider, active.Id)))
        {
            result.Insert(0, new SessionTreeEntry(active, null));
        }

        return result;

        (bool IsRunning, DateTimeOffset LastActivityUtc) BranchActivity(SessionKey key)
        {
            if (branchActivity.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var session = byId[key];
            var isRunning = session.IsRunning;
            var latest = session.LastActivityUtc;
            if (!visiting.Add(key))
            {
                return (isRunning, latest);
            }

            foreach (var child in children[key])
            {
                var childKey = Key(child.Provider, child.Id);
                if (!visible.Contains(childKey))
                {
                    continue;
                }

                var childActivity = BranchActivity(childKey);
                isRunning |= childActivity.IsRunning;
                if (childActivity.LastActivityUtc > latest)
                {
                    latest = childActivity.LastActivityUtc;
                }
            }

            visiting.Remove(key);
            return branchActivity[key] = (isRunning, latest);
        }

        void AddBranch(ConversationSession session, SessionKey? parent)
        {
            var key = Key(session.Provider, session.Id);
            if (!placed.Add(key))
            {
                return;
            }

            result.Add(new SessionTreeEntry(session, parent));
            foreach (var child in children[key]
                .Where(child => visible.Contains(Key(child.Provider, child.Id)))
                .OrderByDescending(child => BranchActivity(Key(child.Provider, child.Id)).IsRunning)
                .ThenByDescending(child => BranchActivity(Key(child.Provider, child.Id)).LastActivityUtc))
            {
                AddBranch(child, SessionKey.From(session));
            }
        }

        static SessionKey? ParentKey(ConversationSession session) =>
            string.IsNullOrWhiteSpace(session.Log.ParentSessionId) ||
            string.Equals(session.Log.ParentSessionId, session.Id, StringComparison.OrdinalIgnoreCase)
                ? null : Key(session.Provider, session.Log.ParentSessionId);

        static SessionKey Key(AiProvider provider, string id) => new(provider, id.ToUpperInvariant());
    }

    public static IReadOnlyList<WindowUsage> Usage(SessionMonitorSnapshot snapshot, ProviderAvailability providers,
        AiProvider? filter, SessionWindow window)
    {
        var cutoff = SessionAnalysisRules.Cutoff(snapshot.TimestampUtc, window);
        return Enum.GetValues<AiProvider>().Where(provider => Includes(providers, provider) &&
            (filter is null || provider == filter)).Select(provider =>
        {
            var capacity = Capacity(snapshot, provider);
            var tokens = new SessionTokenUsage();
            double weighted = 0;
            foreach (var turn in snapshot.Sessions.Where(session => session.Provider == provider)
                         .SelectMany(session => session.Turns)
                         .Where(turn => turn.TimestampUtc >= cutoff && turn.TimestampUtc <= snapshot.TimestampUtc))
            {
                tokens += turn.Tokens;
                weighted += QuotaCapacityEstimate.WeightTokens(provider, turn.Tokens, turn.Model);
            }

            return new WindowUsage(provider, tokens, capacity.Estimate(weighted));
        }).ToArray();
    }

    public static IReadOnlyList<QuotaCost> TokenCosts(ConversationSession session, QuotaCapacityEstimate capacity)
    {
        double fresh = 0, cache = 0, output = 0;
        foreach (var turn in session.Turns)
        {
            fresh += QuotaCapacityEstimate.WeightTokens(session.Provider, new(turn.Tokens.Fresh, 0, 0), turn.Model);
            cache += QuotaCapacityEstimate.WeightTokens(session.Provider, new(0, turn.Tokens.Cache, 0), turn.Model);
            output += QuotaCapacityEstimate.WeightTokens(session.Provider, new(0, 0, turn.Tokens.Out), turn.Model);
        }

        return [capacity.Estimate(fresh), capacity.Estimate(cache), capacity.Estimate(output), session.Cost];
    }
}

internal readonly record struct WindowUsage(AiProvider Provider, SessionTokenUsage Tokens, QuotaCost Cost);
