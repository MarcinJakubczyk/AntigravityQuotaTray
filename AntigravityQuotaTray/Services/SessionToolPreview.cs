using System.Text.RegularExpressions;
using AntigravityQuotaTray.Models;

namespace AntigravityQuotaTray.Services;

internal static partial class SessionToolPreview
{
    // Match literal invocations only. Never evaluate scripts or resolve shell variables.
    [GeneratedRegex("""(?:\b(?:cmd|command)\s*["']?\s*:|eval\(load\([^)]*\)\)\()\s*(?<quote>["'`])(?<value>(?:\\.|(?!\k<quote>).)+)\k<quote>""",
        RegexOptions.Singleline, 100)]
    private static partial Regex LiteralCommand();

    [GeneratedRegex(@"\btools\.([a-z][a-z0-9_]{1,60})\s*\(")]
    private static partial Regex NestedTool();

    [GeneratedRegex(@"(?i)(?:^|[;|&\n])\s*(?:[& ]*[""']?(?:[^""'\r\n;|]*[\\/])?)(adb|pwsh|powershell|cmd|dotnet|git|python3?|node|npm|npx|gradlew|rg|bash|wsl)(?:\.exe|\.cmd|\.bat)?\b",
        RegexOptions.NonBacktracking)]
    private static partial Regex ProgramName();

    [GeneratedRegex(@"(?i)\b(?:Get|Set|Select|Remove|Start|Stop|Test|New|Write|Read|Invoke|ForEach|Where|Copy|Add|Import|Out|ConvertTo|ConvertFrom)-[A-Za-z]+\b")]
    private static partial Regex PowerShellCmdlet();

    [GeneratedRegex(@"(?i)password|passwd|secret|token\s*[:=]|--token\b|api[_-]?key|authorization|bearer\s|private.key|credential|://[^\s/]+@|\b(?:sk-|gh[pousr]_|AKIA)[\w-]{12,}")]
    private static partial Regex Sensitive();

    [GeneratedRegex(@"(?i)^(?:adb|git|dotnet|npm)\s+(?:devices|shell|install|logcat|push|pull|status|diff|log|add|commit|test|build|publish|run|restore|start)\b")]
    private static partial Regex SafeVerb();

    internal static SessionActivity Create(DateTimeOffset time, string name, string? command)
    {
        var tool = SessionLogBuilder.CleanTitle(name) ?? "tool";
        var item = new SessionActivity(time, ActivityKind.Tool, tool);
        if (string.IsNullOrWhiteSpace(command)) return item;

        if (tool is "apply_patch" or "web_search_call") return item;
        var input = command.Trim();
        if (input.Length > 4096) input = input[..4096];
        var nested = NestedTool().Match(input);
        if (tool == "exec")
        {
            Match literal;
            try { literal = LiteralCommand().Match(input); }
            catch (RegexMatchTimeoutException) { return item; }
            if (literal.Success)
                input = literal.Groups["value"].Value.Replace("\\\"", "\"").Replace("\\\\", "\\");
            else if (nested.Success)
                return item with { Detail = $"{tool} · {nested.Groups[1].Value}" };
        }

        var programs = ProgramName().Matches(input).Select(m => m.Groups[1].Value.ToLowerInvariant())
            .Select(program => program is "pwsh" or "powershell" ? "PowerShell" : program == "adb" ? "ADB" : program)
            .Distinct().Take(3).ToList();
        if (PowerShellCmdlet().IsMatch(input) && !programs.Contains("PowerShell"))
            programs.Insert(0, "PowerShell");
        if (programs.Count == 0 && tool is not ("exec_command" or "shell" or "local_shell_call" or "run_command"))
            return item;

        var summary = programs.Count == 0 ? tool : $"{tool} · {string.Join(" · ", programs)}";
        if (Sensitive().IsMatch(input)) return item with { Detail = summary };
        // Keep arguments out of the collapsed feed, including potentially private paths.
        var verb = SafeVerb().Match(input);
        if (verb.Success && programs.Count == 1)
            summary = $"{tool} · {verb.Value}";
        var preview = input.Length > 900 ? input[..900] + "…" : input;
        return item with { Detail = summary, Preview = preview };
    }
}
