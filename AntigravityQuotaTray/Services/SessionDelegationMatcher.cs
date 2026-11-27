using System.Text.RegularExpressions;
using AntigravityQuotaTray.Models;

namespace AntigravityQuotaTray.Services;

internal static partial class SessionDelegationMatcher
{
    private static readonly TimeSpan MatchWindow = TimeSpan.FromMinutes(2);

    internal static IReadOnlyList<Delegation> Match(IReadOnlyList<SessionTelemetryLog> logs)
    {
        var byProvider = logs.ToLookup(log => log.Provider);
        var matches = new List<Delegation>();
        foreach (var source in logs)
        {
            foreach (var command in source.DelegationCommands)
            {
                var match = CliCommand().Match(command.Command);
                if (!match.Success)
                {
                    continue;
                }

                var targetProvider = match.Groups["cli"].Value.Equals("codex", StringComparison.OrdinalIgnoreCase)
                    ? AiProvider.Codex : AiProvider.Antigravity;
                if (targetProvider == source.Provider)
                {
                    continue;
                }

                var arguments = command.Command[(match.Index + match.Length)..];
                var explicitId = SessionArgument().Match(arguments).Groups["id"].Value;
                var targets = byProvider[targetProvider];
                var target = explicitId.Length > 0
                    ? targets.FirstOrDefault(log => explicitId.Equals(log.Id, StringComparison.OrdinalIgnoreCase))
                    : MatchPrompt(targets, arguments, command.TimestampUtc);
                if (target is not null)
                {
                    matches.Add(new Delegation(source, target, command.PromptIndex));
                }
            }
        }

        return matches;
    }

    private static SessionTelemetryLog? MatchPrompt(IEnumerable<SessionTelemetryLog> targets, string arguments, DateTimeOffset time)
    {
        // Commands without a session ID need a matching quoted initial prompt and a nearby start.
        var quoted = QuotedArgument().Matches(arguments).Select(match => match.Groups["prompt"].Value.Trim())
            .Where(prompt => prompt.Length > 0).ToHashSet(StringComparer.Ordinal);
        var candidates = targets.Where(log => log.Prompts.FirstOrDefault() is { } first &&
            (first.StartedUtc - time).Duration() <= MatchWindow && quoted.Contains(first.Text.Trim())).Take(2).ToArray();
        return candidates.Length == 1 ? candidates[0] : null;
    }

    [GeneratedRegex("""(?:\A|[;&|\r\n])\s*(?:&\s*)?(?:"[^"\r\n]*[/\\]|'[^'\r\n]*[/\\]|[^\s"';&|]*[/\\])?(?<cli>codex|antigravity|agy)(?:\.(?:exe|cmd|ps1|bat))?["']?(?=\s|$)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CliCommand();

    [GeneratedRegex("""(?:^|\s)(?:--(?:session-id|conversation-id|resume|session|conversation)(?:=|\s+)|resume\s+)["']?(?<id>[\w-]+)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SessionArgument();

    [GeneratedRegex("""(?:^|\s)(?:"(?<prompt>[^"]+)"|'(?<prompt>[^']+)')""", RegexOptions.CultureInvariant)]
    private static partial Regex QuotedArgument();

    internal sealed record Delegation(SessionTelemetryLog Source, SessionTelemetryLog Target, int? PromptIndex);
}

