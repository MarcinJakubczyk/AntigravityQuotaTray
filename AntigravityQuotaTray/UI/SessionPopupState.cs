using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;

namespace AntigravityQuotaTray.UI;

internal readonly record struct SessionKey(AiProvider Provider, string Id)
{
    public static SessionKey From(ConversationSession session) => new(session.Provider, session.Id);
}

internal sealed class SessionAccordionState
{
    private SessionKey? _selection;
    private bool _automatic = true;

    public SessionKey? Update(IReadOnlyList<ConversationSession> sessions)
    {
        if (_automatic || (_selection is { } key && !sessions.Any(session => SessionKey.From(session) == key)))
        {
            _selection = sessions.Count > 0 ? SessionKey.From(sessions[0]) : null;
            _automatic = true;
        }

        return _selection;
    }

    public void Toggle(SessionKey key)
    {
        _selection = _selection == key ? null : key;
        _automatic = false;
    }

    public void Select(SessionKey key)
    {
        _selection = key;
        _automatic = false;
    }

    public void Reset() => _automatic = true;
}

internal static class SessionPopupState
{
    public static bool Includes(ProviderAvailability providers, AiProvider provider) => provider switch
    {
        AiProvider.Antigravity => providers.Antigravity,
        AiProvider.Codex => providers.Codex,
        _ => false
    };

    public static QuotaCapacityEstimate Capacity(SessionMonitorSnapshot snapshot, AiProvider provider) =>
        snapshot.Capacities.GetValueOrDefault(provider) ?? QuotaCapacityCalibrator.StartingPool(provider);

    public static IReadOnlyList<ConversationSession> Sessions(SessionMonitorSnapshot snapshot,
        ProviderAvailability providers, AiProvider? provider, SessionWindow window)
    {
        var cutoff = SessionAnalysisRules.Cutoff(snapshot.TimestampUtc, window);
        var eligible = snapshot.Sessions.Where(session => Includes(providers, session.Provider) &&
            (provider is null || session.Provider == provider) && session.LastActivityUtc <= snapshot.TimestampUtc)
            .OrderByDescending(session => session.IsRunning).ThenByDescending(session => session.LastActivityUtc).ToArray();
        var recent = eligible.Where(session => session.LastActivityUtc >= cutoff).ToArray();
        return recent.Length == 0 && window == SessionWindow.Last30Minutes ? eligible.Take(3).ToArray() : recent;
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
