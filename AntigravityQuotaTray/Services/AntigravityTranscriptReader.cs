using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using AntigravityQuotaTray.Models;

namespace AntigravityQuotaTray.Services;

public sealed partial class AntigravityTranscriptReader(string? antigravityDirectory = null) : ISessionTelemetrySource
{
    // Antigravity flushes chunks/transcript_full a few milliseconds after transcript.jsonl for the same turn.
    private static readonly TimeSpan IdleStreamFlushGrace = TimeSpan.FromSeconds(2);
    private readonly Dictionary<string, SessionLogReader.Cursor> _cursors = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ParentRefCacheEntry> _parentRefCache = new(StringComparer.OrdinalIgnoreCase);

    private readonly record struct ParentRefCacheEntry(
        long DbLength, DateTime DbWriteUtc, long WalLength, DateTime WalWriteUtc, string? ParentId);

    public AiProvider Provider => AiProvider.Antigravity;
    public string WatchRoot { get; } = Path.GetFullPath(antigravityDirectory ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity"));

    public IReadOnlyList<SessionTelemetryLog> ReadSessions()
    {
        var titledByAnnotation = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sessions = SessionLogReader.Read(FindTranscripts, _cursors,
            (file, cursor) => Project(file, cursor, titledByAnnotation), Parse);
        return EnrichSubagents(sessions, titledByAnnotation);
    }

    private FileInfo[] FindTranscripts()
    {
        var brain = new DirectoryInfo(Path.Combine(WatchRoot, "brain"));
        if (!brain.Exists)
        {
            return [];
        }

        var options = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };
        return brain.EnumerateDirectories("*", options)
            .Select(session => new FileInfo(Path.Combine(session.FullName, ".system_generated", "logs", "transcript.jsonl")))
            .ToArray();
    }

    private SessionTelemetryLog? Project(FileInfo file, SessionLogReader.Cursor cursor, HashSet<string> titledByAnnotation)
    {
        var logs = file.Directory!;
        var id = logs.Parent!.Parent!.Name;
        if (cursor.Snapshot?.LastByteOffset != cursor.LastByteOffset)
        {
            cursor.Snapshot = cursor.Builder.Snapshot(Provider, id, cursor.LastByteOffset);
        }

        var session = cursor.Snapshot;
        var streamActivity = StreamActivity(Path.Combine(logs.FullName, "chunks", "transcript_full"));
        if (!file.Exists && streamActivity == default)
        {
            return null;
        }

        if (streamActivity > session.LastActivityUtc &&
            (session.RunState != SessionRunState.Idle || !file.Exists ||
             streamActivity - file.LastWriteTimeUtc > IdleStreamFlushGrace))
        {
            session = session with
            {
                LastActivityUtc = streamActivity,
                RunState = session.RunState == SessionRunState.Idle ? SessionRunState.Thinking : session.RunState
            };
        }

        var annotation = Path.Combine(WatchRoot, "annotations", id + ".pbtxt");
        var (title, archived) = ReadAnnotation(annotation);
        if (title is not null)
        {
            titledByAnnotation.Add(id);
        }

        var parentId = session.ParentSessionId;
        if (parentId is null && !session.IsSubagent)
        {
            parentId = ReadForkParentId(id);
        }

        return title is null && !archived && parentId is null
            ? session
            : session with
            {
                Title = title ?? session.Title,
                IsArchived = archived,
                ParentSessionId = parentId ?? session.ParentSessionId
            };
    }

    private string? ReadForkParentId(string sessionId)
    {
        var dbPath = Path.Combine(WatchRoot, "conversations", sessionId + ".db");
        var dbFile = new FileInfo(dbPath);
        if (!dbFile.Exists)
        {
            return null;
        }

        var walFile = new FileInfo(dbPath + "-wal");
        var dbLen = dbFile.Length;
        var dbWrite = dbFile.LastWriteTimeUtc;
        var walLen = walFile.Exists ? walFile.Length : -1L;
        var walWrite = walFile.Exists ? walFile.LastWriteTimeUtc : default;

        lock (_parentRefCache)
        {
            if (_parentRefCache.TryGetValue(sessionId, out var cached) &&
                cached.DbLength == dbLen && cached.DbWriteUtc == dbWrite &&
                cached.WalLength == walLen && cached.WalWriteUtc == walWrite)
            {
                return cached.ParentId;
            }
        }

        var parentId = AntigravityConversationDbReader.TryReadParentSessionId(dbPath, sessionId);
        lock (_parentRefCache)
        {
            _parentRefCache[sessionId] = new ParentRefCacheEntry(dbLen, dbWrite, walLen, walWrite, parentId);
        }

        return parentId;
    }

    private IReadOnlyList<SessionTelemetryLog> EnrichSubagents(IReadOnlyList<SessionTelemetryLog> sessions,
        HashSet<string> titledByAnnotation)
    {
        var invocationsByParent = new Dictionary<string, IReadOnlyList<SessionLogBuilder.SubagentInvocation>>(StringComparer.OrdinalIgnoreCase);
        var spawnedBy = new Dictionary<string, (string ParentId, int SpawnIndex)>(StringComparer.OrdinalIgnoreCase);

        lock (_cursors)
        {
            foreach (var cursor in _cursors.Values)
            {
                var parentId = cursor.Snapshot?.Id;
                if (string.IsNullOrWhiteSpace(parentId))
                {
                    continue;
                }

                if (cursor.Builder.SubagentInvocations.Count > 0)
                {
                    invocationsByParent[parentId] = cursor.Builder.SubagentInvocations.ToArray();
                }

                for (var i = 0; i < cursor.Builder.SpawnedSubagentIds.Count; i++)
                {
                    var childId = cursor.Builder.SpawnedSubagentIds[i];
                    if (!string.Equals(childId, parentId, StringComparison.OrdinalIgnoreCase))
                    {
                        spawnedBy.TryAdd(childId, (parentId, i));
                    }
                }
            }
        }

        if (invocationsByParent.Count == 0 && spawnedBy.Count == 0)
        {
            return sessions;
        }

        List<SessionTelemetryLog>? updated = null;
        for (var i = 0; i < sessions.Count; i++)
        {
            var session = sessions[i];
            var hasSpawn = spawnedBy.TryGetValue(session.Id, out var spawn);
            var parentId = session.ParentSessionId ?? (hasSpawn ? spawn.ParentId : null);
            var isSubagent = session.IsSubagent || hasSpawn;
            if (!isSubagent)
            {
                continue;
            }

            var resolvedTitle = session.Title;
            if (!titledByAnnotation.Contains(session.Id) &&
                parentId is not null &&
                invocationsByParent.TryGetValue(parentId, out var invocations) &&
                invocations.Count > 0)
            {
                var invocation = MatchInvocation(session, invocations, hasSpawn ? spawn.SpawnIndex : null);
                if (invocation is { } matched)
                {
                    var roleTitle = SessionLogBuilder.CleanTitle(matched.Role);
                    if (roleTitle is not null)
                    {
                        resolvedTitle = roleTitle;
                    }
                    else if (string.Equals(resolvedTitle, session.Id, StringComparison.OrdinalIgnoreCase) &&
                             SessionLogBuilder.CleanTitle(matched.TypeName) is { } typeTitle)
                    {
                        resolvedTitle = typeTitle;
                    }
                }
            }

            if (session.IsSubagent && session.IsNonInteractive &&
                string.Equals(session.ParentSessionId, parentId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(session.Title, resolvedTitle, StringComparison.Ordinal))
            {
                continue;
            }

            updated ??= [.. sessions];
            updated[i] = session with
            {
                Title = resolvedTitle,
                IsSubagent = true,
                IsNonInteractive = true,
                ParentSessionId = parentId
            };
        }

        return updated?.AsReadOnly() ?? sessions;
    }

    private static SessionLogBuilder.SubagentInvocation? MatchInvocation(SessionTelemetryLog session,
        IReadOnlyList<SessionLogBuilder.SubagentInvocation> invocations, int? spawnIndex)
    {
        var childPrompt = NormalizePromptForMatch(session.Prompts.FirstOrDefault()?.Text);
        if (childPrompt.Length > 0)
        {
            foreach (var invocation in invocations)
            {
                var parentPrompt = NormalizePromptForMatch(invocation.Prompt);
                if (PromptsMatch(childPrompt, parentPrompt))
                {
                    return invocation;
                }
            }
        }

        if (spawnIndex is int index && index >= 0 && index < invocations.Count)
        {
            return invocations[index];
        }

        return invocations.Count == 1 ? invocations[0] : null;
    }

    private static string NormalizePromptForMatch(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var collapsed = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return collapsed.TrimEnd('.', '…').Trim();
    }

    private static bool PromptsMatch(string childPrompt, string parentPrompt)
    {
        if (childPrompt.Length == 0 || parentPrompt.Length == 0)
        {
            return false;
        }

        if (string.Equals(childPrompt, parentPrompt, StringComparison.Ordinal))
        {
            return true;
        }

        var minLength = Math.Min(childPrompt.Length, parentPrompt.Length);
        return minLength >= 20 &&
            (childPrompt.StartsWith(parentPrompt, StringComparison.Ordinal) ||
             parentPrompt.StartsWith(childPrompt, StringComparison.Ordinal));
    }

    private static DateTimeOffset StreamActivity(string path)
    {
        var file = new FileInfo(path);
        if (file.Exists && file.Length > 0)
        {
            return file.LastWriteTimeUtc;
        }

        var directory = new DirectoryInfo(path);
        return directory.Exists
            ? directory.EnumerateFiles("*", SessionLogReader.Recursive).Where(item => item.Length > 0)
                .Select(item => (DateTimeOffset)item.LastWriteTimeUtc).DefaultIfEmpty().Max()
            : default;
    }

    private static void Parse(JsonElement record, SessionLogBuilder log, DateTimeOffset fileWriteUtc)
    {
        var timestamp = record.Timestamp("created_at") ?? record.Timestamp("timestamp") ?? fileWriteUtc;
        var type = record.Text("type");
        switch (type)
        {
            case "USER_INPUT":
                log.HasUserInput = true;
                var prompt = SessionLogReader.Content(record.Property("content")) ?? record.Text("text") ?? "";
                log.ChangeModel(record.Text("model"));
                log.Effort = record.Text("reasoning_effort") ?? record.Text("effort") ?? log.Effort;
                const string start = "<USER_REQUEST>";
                const string end = "</USER_REQUEST>";
                var startIndex = prompt.IndexOf(start, StringComparison.OrdinalIgnoreCase);
                if (startIndex >= 0)
                {
                    var contentStart = startIndex + start.Length;
                    var endIndex = prompt.IndexOf(end, contentStart, StringComparison.OrdinalIgnoreCase);
                    if (endIndex >= 0)
                    {
                        prompt = prompt[contentStart..endIndex].Trim();
                    }
                }

                log.StartPrompt(prompt, timestamp);
                if (prompt.Trim().Equals("/compact", StringComparison.OrdinalIgnoreCase))
                {
                    log.Compact(timestamp);
                }
                break;
            case "SYSTEM_MESSAGE":
                var systemContent = SessionLogReader.Content(record.Property("content")) ?? record.Text("text");
                if (TryParseAgentMessage(systemContent, out var sender, out var agentPrompt))
                {
                    if (!log.HasUserInput && log.ParentSessionId is null)
                    {
                        log.IsSubagent = true;
                        log.IsNonInteractive = true;
                        log.ParentSessionId = sender;
                        log.StartPrompt(agentPrompt, timestamp);
                    }
                    else if (log.IsSubagent && string.Equals(log.ParentSessionId, sender, StringComparison.OrdinalIgnoreCase))
                    {
                        log.StartPrompt(agentPrompt, timestamp);
                    }
                }
                break;
            case "GENERIC":
                log.Think(timestamp);
                log.RecordCommand(timestamp, Command(record));
                if (record.Text("content") is { } genericContent &&
                    CreatedSubagentPattern().Match(genericContent) is { Success: true } createdSubagent)
                {
                    var childId = createdSubagent.Groups["id"].Value.Trim();
                    if (childId.Length > 0 && !log.SpawnedSubagentIds.Contains(childId, StringComparer.OrdinalIgnoreCase))
                    {
                        log.SpawnedSubagentIds.Add(childId);
                    }
                }
                if (record.Text("subtype") is "compact" or "context_compacted")
                {
                    log.Compact(timestamp);
                }
                break;
            case "PLANNER_RESPONSE":
                log.ChangeModel(record.Text("model"));
                log.Effort = record.Text("reasoning_effort") ?? record.Text("effort") ?? log.Effort;
                var usage = new SessionTokenUsage(record.Count("input_tokens") ?? 0, record.Count("cache_read_tokens") ?? 0,
                    record.Count("output_tokens") ?? 0, record.Count("thinking_tokens") ?? 0);
                var calls = record.Property("tool_calls");
                var tools = new List<string>();
                if (calls.ValueKind == JsonValueKind.Array)
                {
                    foreach (var call in calls.EnumerateArray())
                    {
                        var function = call.Property("function");
                        var toolName = call.Text("name") ?? call.Text("tool_name") ?? function.Text("name") ??
                            SessionLogReader.Content(call) ?? "tool";
                        tools.Add(toolName);
                        log.RecordCommand(timestamp, Command(call) ?? Command(function));
                        if (string.Equals(toolName, "invoke_subagent", StringComparison.OrdinalIgnoreCase) &&
                            TryParseSubagentInvocation(call, function) is { } invocation)
                        {
                            log.SubagentInvocations.Add(invocation);
                        }
                    }
                }
                log.AddTurn(timestamp, usage, tools.AsReadOnly(), hasThinking: !string.IsNullOrWhiteSpace(record.Text("thinking")));
                if (tools.Count > 0)
                {
                    log.RunTools(timestamp);
                }
                else
                {
                    log.Complete(timestamp);
                }
                break;
        }
    }

    private static string? Command(JsonElement value) => value.Text("command") ?? value.Text("command_line") ??
        value.Text("CommandLine") ?? SessionToolCommand.Read(value.Property("arguments")) ??
        SessionToolCommand.Read(value.Property("input")) ?? SessionToolCommand.Read(value.Property("args")) ??
        SessionToolCommand.Read(value.Property("parameters"));

    private static (string? Title, bool Archived) ReadAnnotation(string path)
    {
        if (!File.Exists(path))
        {
            return default;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, SessionLogReader.Sharing);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var tokens = AnnotationTokens().Matches(reader.ReadToEnd()).Where(match => !match.Groups["comment"].Success).ToArray();
            string? title = null;
            var archived = false;
            var depth = 0;
            for (var i = 0; i < tokens.Length; i++)
            {
                var field = tokens[i].Value;
                if (field is "{" or "<" or "[")
                    depth++;
                else if (field is "}" or ">" or "]")
                    depth--;

                if (i + 2 >= tokens.Length || tokens[i + 1].Value != ":")
                    continue;

                if (depth == 0 && field == "archived")
                    archived = tokens[i + 2].Value == "true";

                if (title is not null || field != "title" || !tokens[i + 2].Groups["quoted"].Success)
                {
                    continue;
                }

                using var bytes = new MemoryStream();
                for (var j = i + 2; j < tokens.Length && tokens[j].Groups["quoted"].Success; j++)
                {
                    DecodeQuoted(tokens[j].Value, bytes);
                }

                title = SessionLogBuilder.CleanTitle(Encoding.UTF8.GetString(bytes.GetBuffer(), 0, (int)bytes.Length));
            }

            return (title, archived);
        }
        catch (IOException) { return default; }
        catch (UnauthorizedAccessException) { return default; }
    }

    private static void DecodeQuoted(string token, Stream output)
    {
        var text = new StringBuilder();
        var ceiling = token.Length - 1;
        for (var i = 1; i < ceiling; i++)
        {
            var ch = token[i];
            if (ch != '\\' || i + 1 >= ceiling)
            {
                text.Append(ch);
                continue;
            }

            var escape = token[++i];
            if (escape is >= '0' and <= '7' || escape is 'x' or 'X')
            {
                var octal = escape is >= '0' and <= '7';
                var start = octal ? i : i + 1;
                var length = 0;
                var value = 0;
                while (start + length < ceiling && length < (octal ? 3 : 2))
                {
                    var digit = Hex(token[start + length]);
                    if (digit < 0 || (octal && digit >= 8))
                    {
                        break;
                    }

                    value = value * (octal ? 8 : 16) + digit;
                    length++;
                }

                if (length > 0)
                {
                    FlushText(text, output);
                    output.WriteByte((byte)value);
                    i = start + length - 1;
                    continue;
                }
            }

            var unicodeDigits = escape == 'u' ? 4 : escape == 'U' ? 8 : 0;
            if (unicodeDigits > 0 && i + unicodeDigits < ceiling &&
                int.TryParse(token.AsSpan(i + 1, unicodeDigits), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var scalar))
            {
                if (escape == 'u')
                {
                    text.Append((char)scalar);
                    i += unicodeDigits;
                    continue;
                }

                if (Rune.TryCreate(scalar, out var rune))
                {
                    text.Append(rune.ToString());
                    i += unicodeDigits;
                    continue;
                }
            }

            text.Append(escape switch
            {
                'a' => '\a', 'b' => '\b', 'f' => '\f', 'n' => '\n',
                'r' => '\r', 't' => '\t', 'v' => '\v', _ => escape
            });
        }

        FlushText(text, output);
    }

    private static void FlushText(StringBuilder text, Stream output)
    {
        if (text.Length > 0)
        {
            output.Write(Encoding.UTF8.GetBytes(text.ToString()));
            text.Clear();
        }
    }

    private static int Hex(char character) =>
        character switch
        {
            >= '0' and <= '9' => character - '0',
            >= 'a' and <= 'f' => character - 'a' + 10,
            >= 'A' and <= 'F' => character - 'A' + 10,
            _ => -1
        };

    private static bool TryParseAgentMessage(string? content, out string sender, out string message)
    {
        sender = string.Empty;
        message = string.Empty;
        if (string.IsNullOrWhiteSpace(content))
        {
            return false;
        }

        var match = AgentMessagePattern().Match(content);
        if (!match.Success)
        {
            return false;
        }

        var parsedSender = match.Groups["sender"].Value.Trim();
        if (parsedSender.Length == 0 || parsedSender.Contains('/'))
        {
            return false;
        }

        var body = match.Groups["content"].Value;
        const string closingTag = "</SYSTEM_MESSAGE>";
        var closingIndex = body.LastIndexOf(closingTag, StringComparison.OrdinalIgnoreCase);
        if (closingIndex >= 0 && string.IsNullOrWhiteSpace(body[(closingIndex + closingTag.Length)..]))
        {
            body = body[..closingIndex];
        }

        sender = parsedSender;
        message = body.Trim();
        return true;
    }

    private static SessionLogBuilder.SubagentInvocation? TryParseSubagentInvocation(JsonElement call, JsonElement function)
    {
        var args = call.Property("args");
        if (args.ValueKind == JsonValueKind.Undefined)
        {
            args = call.Property("arguments");
        }

        if (args.ValueKind == JsonValueKind.Undefined)
        {
            args = function.Property("arguments");
        }

        if (args.ValueKind == JsonValueKind.String)
        {
            var raw = args.GetString();
            if (!string.IsNullOrWhiteSpace(raw) && raw.TrimStart().StartsWith('{'))
            {
                try
                {
                    using var doc = JsonDocument.Parse(raw);
                    return ReadSubagentInvocation(doc.RootElement);
                }
                catch (JsonException)
                {
                    return null;
                }
            }

            return null;
        }

        return args.ValueKind == JsonValueKind.Object ? ReadSubagentInvocation(args) : null;
    }

    private static SessionLogBuilder.SubagentInvocation? ReadSubagentInvocation(JsonElement args)
    {
        var role = UnwrapJsonString(args.Text("Role") ?? args.Text("role"));
        var typeName = UnwrapJsonString(args.Text("TypeName") ?? args.Text("type_name") ?? args.Text("typeName"));
        var prompt = UnwrapJsonString(args.Text("Prompt") ?? args.Text("prompt"));
        return string.IsNullOrWhiteSpace(role) && string.IsNullOrWhiteSpace(typeName) && string.IsNullOrWhiteSpace(prompt)
            ? null
            : new SessionLogBuilder.SubagentInvocation(role, typeName, prompt);
    }

    private static string? UnwrapJsonString(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
        {
            try
            {
                return JsonSerializer.Deserialize<string>(trimmed);
            }
            catch (JsonException)
            {
                // Fall back to the raw value if it is not a valid JSON string literal.
            }
        }

        return raw;
    }

    [GeneratedRegex("""(?<comment>\#[^\r\n]*|//[^\r\n]*)|(?<quoted>"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*')|[A-Za-z_][A-Za-z_0-9]*|[^\s]""",
        RegexOptions.CultureInvariant)]
    private static partial Regex AnnotationTokens();

    [GeneratedRegex(@"\[Message\]\s+timestamp=\S+\s+sender=(?<sender>\S+)\s+(?:priority=\S+\s+)?content=(?<content>.*)",
        RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex AgentMessagePattern();

    [GeneratedRegex(@"Created the following subagent:\s*\{[^{}]*""conversationId""\s*:\s*""(?<id>[^""]+)""",
        RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex CreatedSubagentPattern();
}
