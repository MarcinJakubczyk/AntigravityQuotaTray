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
                    matches.Add(new Delegation(source, target, command.PromptIndex) { Time = command.TimestampUtc, Probable = explicitId.Length == 0 });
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

    [GeneratedRegex("""(?:\A|[;&|\r\n])\s*(?:&\s*)?(?:(?:powershell|pwsh)(?:\.exe)?\s+[^;|\r\n]*?-File\s+)?(?:"[^"\r\n]*[/\\]|'[^'\r\n]*[/\\]|[^\s"';&|]*[/\\])?(?:invoke_)?(?<cli>codex|antigravity|agy)(?:\.(?:exe|cmd|ps1|bat))?["']?(?=\s|$)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CliCommand();

    [GeneratedRegex("""(?:^|\s)(?:--(?:session-id|conversation-id|resume|session|conversation)(?:=|\s+)|-ResumeThreadId\s+|resume\s+)["']?(?<id>[\w-]+)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SessionArgument();

    [GeneratedRegex("""(?:^|\s)(?:"(?<prompt>[^"]+)"|'(?<prompt>[^']+)')""", RegexOptions.CultureInvariant)]
    private static partial Regex QuotedArgument();

    internal sealed record Delegation(SessionTelemetryLog Source, SessionTelemetryLog Target, int? PromptIndex)
    {
        internal DateTimeOffset Time { get; init; }
        internal bool Probable { get; init; }
    }

    internal record LocalLink(string Source, string Target, DateTimeOffset Time, Guid Invocation);

    internal static IEnumerable<LocalLink> ReadLinks()
    {
        var folder = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AntigravityQuotaTray", "links");
        string[] files;
        try { files = System.IO.Directory.GetFiles(folder, "*.json"); }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { yield break; }
        foreach (var file in files)
        {
            LocalLink? link;
            try { link = System.Text.Json.JsonSerializer.Deserialize<LocalLink>(System.IO.File.ReadAllText(file)); }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { continue; }
            if (link != null) yield return link;
        }
    }

    internal static IReadOnlyList<Delegation> Combine(IReadOnlyList<SessionTelemetryLog> logs, IEnumerable<LocalLink> links)
    {
        var matches = Match(logs).ToList();
        var confirmed = new List<Delegation>();
        foreach (var link in links.DistinctBy(l => l.Invocation))
        {
            var source = logs.FirstOrDefault(l => l.Provider == AiProvider.Antigravity && l.Id == link.Source);
            var target = logs.FirstOrDefault(l => l.Provider == AiProvider.Codex && l.Id == link.Target);
            if (source == null || target == null || link.Invocation == Guid.Empty || link.Time == default) continue;
            matches.RemoveAll(m => m.Source == source && m.Target == target && (m.Time - link.Time).Duration() <= MatchWindow);
            confirmed.Add(new(source, target, source.Prompts.LastOrDefault(p => p.StartedUtc <= link.Time)?.Index) { Time = link.Time });
        }
        return [.. matches, .. confirmed];
    }
}

