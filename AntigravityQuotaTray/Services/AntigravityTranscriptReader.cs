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

    private readonly record struct AnnotationMetadata(
        string? Title,
        bool Archived,
        IReadOnlyList<string>? SideQuestionIds,
        IReadOnlyDictionary<string, string>? SideQuestionTitles);

    private readonly record struct SideQuestionMetadata(string ParentId, bool ParentArchived, string? Title);

    public AiProvider Provider => AiProvider.Antigravity;
    public string WatchRoot { get; } = Path.GetFullPath(antigravityDirectory ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity"));

    public IReadOnlyList<SessionTelemetryLog> ReadSessions()
    {
        var titledByAnnotation = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenAnnotations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sideQuestions = new Dictionary<string, SideQuestionMetadata>(StringComparer.OrdinalIgnoreCase);
        var sessions = SessionLogReader.Read(FindTranscripts, _cursors,
            (file, cursor) => Project(file, cursor, titledByAnnotation, seenAnnotations, sideQuestions), Parse);
        return EnrichRelatedSessions(sessions, titledByAnnotation, seenAnnotations, sideQuestions);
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

    private SessionTelemetryLog? Project(FileInfo file, SessionLogReader.Cursor cursor,
        HashSet<string> titledByAnnotation, HashSet<string> seenAnnotations,
        Dictionary<string, SideQuestionMetadata> sideQuestions)
    {
        var logs = file.Directory!;
        var id = logs.Parent!.Parent!.Name;
        if (cursor.Builder.TruncatedMessages.Count > 0)
            RestoreMessages(Path.Combine(logs.FullName, "transcript_full.jsonl"), cursor);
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

        var annotationPath = Path.Combine(WatchRoot, "annotations", id + ".pbtxt");
        var annotation = ReadAnnotation(annotationPath);
        seenAnnotations.Add(id);
        RegisterSideQuestions(id, annotation, sideQuestions);
        if (annotation.Title is not null)
        {
            titledByAnnotation.Add(id);
        }

        var parentId = session.ParentSessionId;
        if (parentId is null && !session.IsSubagent)
        {
            parentId = ReadForkParentId(id);
        }

        return annotation.Title is null && !annotation.Archived && parentId is null
            ? session
            : session with
            {
                Title = annotation.Title ?? session.Title,
                IsArchived = annotation.Archived,
                ParentSessionId = parentId ?? session.ParentSessionId
            };
    }

    private static void RegisterSideQuestions(string parentId, AnnotationMetadata annotation,
        Dictionary<string, SideQuestionMetadata> sideQuestions)
    {
        if (annotation.SideQuestionIds is not null)
        {
            foreach (var childId in annotation.SideQuestionIds)
            {
                if (string.IsNullOrWhiteSpace(childId) ||
                    string.Equals(childId, parentId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string? sideTitle = null;
                annotation.SideQuestionTitles?.TryGetValue(childId, out sideTitle);
                MergeSideQuestion(sideQuestions, childId, parentId, annotation.Archived, sideTitle);
            }
        }

        if (annotation.SideQuestionTitles is not null)
        {
            foreach (var (childId, sideTitle) in annotation.SideQuestionTitles)
            {
                if (string.IsNullOrWhiteSpace(childId) ||
                    string.Equals(childId, parentId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                MergeSideQuestion(sideQuestions, childId, parentId, annotation.Archived, sideTitle);
            }
        }
    }

    private static void MergeSideQuestion(Dictionary<string, SideQuestionMetadata> sideQuestions,
        string childId, string parentId, bool parentArchived, string? title)
    {
        if (sideQuestions.TryGetValue(childId, out var existing))
        {
            sideQuestions[childId] = existing with
            {
                ParentArchived = existing.ParentArchived || parentArchived,
                Title = existing.Title ?? title
            };
            return;
        }

        sideQuestions[childId] = new SideQuestionMetadata(parentId, parentArchived, title);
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

    private IReadOnlyList<SessionTelemetryLog> EnrichRelatedSessions(IReadOnlyList<SessionTelemetryLog> sessions,
        HashSet<string> titledByAnnotation, HashSet<string> seenAnnotations,
        Dictionary<string, SideQuestionMetadata> sideQuestions)
    {
        foreach (var session in sessions)
        {
            if (session.ParentSessionId is { } parentId && !session.IsSubagent &&
                !sideQuestions.ContainsKey(session.Id) && seenAnnotations.Add(parentId))
            {
                var parentAnnotation = ReadAnnotation(Path.Combine(WatchRoot, "annotations", parentId + ".pbtxt"));
                RegisterSideQuestions(parentId, parentAnnotation, sideQuestions);
            }
        }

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

        if (invocationsByParent.Count == 0 && spawnedBy.Count == 0 && sideQuestions.Count == 0)
        {
            return sessions;
        }

        List<SessionTelemetryLog>? updated = null;
        for (var i = 0; i < sessions.Count; i++)
        {
            var session = sessions[i];
            var hasSpawn = spawnedBy.TryGetValue(session.Id, out var spawn);
            var hasSideQuestion = sideQuestions.TryGetValue(session.Id, out var sideQuestion);
            var parentId = session.ParentSessionId ?? (hasSpawn ? spawn.ParentId : hasSideQuestion ? sideQuestion.ParentId : null);
            var isSubagent = session.IsSubagent || hasSpawn;
            var isArchived = session.IsArchived || (hasSideQuestion && IsSideQuestionAncestorArchived(session.Id, sideQuestions));
            var resolvedTitle = session.Title;

            if (!isSubagent)
            {
                if (hasSideQuestion && !titledByAnnotation.Contains(session.Id) && sideQuestion.Title is not null)
                {
                    resolvedTitle = sideQuestion.Title;
                }

                if (session.IsArchived == isArchived &&
                    string.Equals(session.ParentSessionId, parentId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(session.Title, resolvedTitle, StringComparison.Ordinal))
                {
                    continue;
                }

                updated ??= [.. sessions];
                updated[i] = session with
                {
                    Title = resolvedTitle,
                    IsArchived = isArchived,
                    ParentSessionId = parentId
                };
                continue;
            }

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
                session.IsArchived == isArchived &&
                string.Equals(session.ParentSessionId, parentId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(session.Title, resolvedTitle, StringComparison.Ordinal))
            {
                continue;
            }

            updated ??= [.. sessions];
            updated[i] = session with
            {
                Title = resolvedTitle,
                IsArchived = isArchived,
                IsSubagent = true,
                IsNonInteractive = true,
                ParentSessionId = parentId
            };
        }

        return updated?.AsReadOnly() ?? sessions;
    }

    private static bool IsSideQuestionAncestorArchived(string sessionId,
        Dictionary<string, SideQuestionMetadata> sideQuestions)
    {
        HashSet<string>? visited = null;
        var current = sessionId;
        while (sideQuestions.TryGetValue(current, out var info))
        {
            if (info.ParentArchived)
            {
                return true;
            }

            visited ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase) { sessionId };
            if (!visited.Add(info.ParentId))
            {
                break;
            }

            current = info.ParentId;
        }

        return false;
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

    private static long? TruncatedStep(JsonElement record) =>
        record.Property("truncated_fields") is { ValueKind: JsonValueKind.Array } fields &&
        fields.EnumerateArray().Any(field => field.ValueKind == JsonValueKind.String && field.GetString() == "content")
            ? record.Count("step_index") : null;

    // The compact transcript drives telemetry. Only recover missing public text from its full counterpart.
    private static void RestoreMessages(string path, SessionLogReader.Cursor cursor)
    {
        var builder = cursor.Builder;
        var pending = builder.TruncatedMessages.Count;
        var file = new FileInfo(path);
        if (!file.Exists || cursor.RecoveryVersion == (file.Length, file.LastWriteTimeUtc, cursor.LastByteOffset)) return;
        try
        {
            using var reader = new StreamReader(file.Open(FileMode.Open, FileAccess.Read, SessionLogReader.Sharing));
            while (builder.TruncatedMessages.Count > 0 && reader.ReadLine() is { } line)
            {
                if (!line.Contains("PLANNER_RESPONSE") && !line.Contains("USER_INPUT")) continue;
                try
                {
                    using var document = JsonDocument.Parse(line);
                    var record = document.RootElement;
                    if (record.Count("step_index") is not { } step || !builder.TruncatedMessages.ContainsKey(step) ||
                        record.Text("type") is not ("PLANNER_RESPONSE" or "USER_INPUT") ||
                        (record.Timestamp("created_at") ?? record.Timestamp("timestamp")) is not { } time ||
                        SessionLogReader.Content(record.Property("content")) is not { } text) continue;
                    var prompt = record.Text("type") == "USER_INPUT";
                    builder.RestoreMessage(step, time, prompt ? UserText(text) : text.Trim(), prompt);
                }
                catch (JsonException) { /* A live transcript may end with a partial record. */ }
            }
            cursor.RecoveryVersion = (file.Length, file.LastWriteTimeUtc, cursor.LastByteOffset);
        }
        catch (IOException) { /* Keep the compact text during rotation. */ }
        catch (UnauthorizedAccessException) { /* The full transcript is optional. */ }
        if (builder.TruncatedMessages.Count != pending) cursor.Snapshot = null;
    }

    private static string UserText(string prompt)
    {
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
        return prompt;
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
                prompt = UserText(prompt);
                log.StartPrompt(prompt, timestamp, TruncatedStep(record));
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
                log.SetContextWindow(record.Count("model_context_window") ?? record.Count("context_window"));
                log.Effort = record.Text("reasoning_effort") ?? record.Text("effort") ?? log.Effort;
                var usage = new SessionTokenUsage(record.Count("input_tokens") ?? 0, record.Count("cache_read_tokens") ?? 0,
                    record.Count("output_tokens") ?? 0, record.Count("thinking_tokens") ?? 0);
                if (!string.IsNullOrWhiteSpace(record.Text("thinking")))
                    log.RecordReasoning(timestamp);
                var calls = record.Property("tool_calls");
                log.RecordMessage(timestamp, SessionLogReader.Content(record.Property("content")) ?? record.Text("text"),
                    calls.ValueKind == JsonValueKind.Array && calls.GetArrayLength() > 0 ? ActivityKind.Message : ActivityKind.Answer,
                    truncatedStep: TruncatedStep(record));
                var tools = new List<string>();
                if (calls.ValueKind == JsonValueKind.Array)
                {
                    foreach (var call in calls.EnumerateArray())
                    {
                        var function = call.Property("function");
                        var toolName = call.Text("name") ?? call.Text("tool_name") ?? function.Text("name") ??
                            SessionLogReader.Content(call) ?? "tool";
                        tools.Add(toolName);
                        RecordProgress(log, timestamp, toolName, call.Property("args"));
                        var command = Command(call) ?? Command(function);
                        log.RecordActivity(SessionToolPreview.Create(timestamp,
                            call.Text("name") ?? call.Text("tool_name") ?? function.Text("name") ?? "tool", command));
                        log.RecordCommand(timestamp, command);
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

    private static void RecordProgress(SessionLogBuilder log, DateTimeOffset time, string tool, JsonElement args)
    {
        var summary = UnwrapJsonString(args.Text(tool == "update_focus" ? "focus" : "toolSummary"));
        if (!string.IsNullOrWhiteSpace(summary))
            log.RecordActivity(new(time, ActivityKind.Progress, summary));
        if (tool != "update_steps") return;

        var steps = args.Property("steps");
        if (steps.ValueKind == JsonValueKind.String)
        {
            try { steps = JsonSerializer.Deserialize<JsonElement>(steps.GetString()!); }
            catch (JsonException) { return; }
        }
        if (steps.ValueKind != JsonValueKind.Array) return;
        var lines = steps.EnumerateArray().Where(step => !string.IsNullOrWhiteSpace(step.Text("title")))
            .Select(step => string.Join(" · ", new[] { step.Text("status"), step.Text("title") }.OfType<string>()));
        var plan = string.Join("\n", lines);
        if (plan.Length > 0) log.RecordActivity(new(time, ActivityKind.Plan, plan));
    }

    private static string? Command(JsonElement value) => value.Text("command") ?? value.Text("command_line") ??
        value.Text("CommandLine") ?? SessionToolCommand.Read(value.Property("arguments")) ??
        SessionToolCommand.Read(value.Property("input")) ?? SessionToolCommand.Read(value.Property("args")) ??
        SessionToolCommand.Read(value.Property("parameters"));

    private static AnnotationMetadata ReadAnnotation(string path)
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
            List<string>? sideQuestionIds = null;
            Dictionary<string, string>? sideQuestionTitles = null;
            var depth = 0;
            for (var i = 0; i < tokens.Length; i++)
            {
                var field = tokens[i].Value;
                if (field is "{" or "<" or "[")
                {
                    depth++;
                    continue;
                }

                if (field is "}" or ">" or "]")
                {
                    depth--;
                    continue;
                }

                if (depth != 0)
                {
                    continue;
                }

                if (field == "side_question_titles")
                {
                    var openIndex = i + 1;
                    if (openIndex < tokens.Length && tokens[openIndex].Value == ":")
                    {
                        openIndex++;
                    }

                    if (openIndex < tokens.Length && tokens[openIndex].Value is "{" or "<")
                    {
                        string? key = null;
                        string? value = null;
                        var blockDepth = 1;
                        var j = openIndex + 1;
                        while (j < tokens.Length && blockDepth > 0)
                        {
                            var inner = tokens[j].Value;
                            if (inner is "{" or "<" or "[")
                            {
                                blockDepth++;
                                j++;
                                continue;
                            }

                            if (inner is "}" or ">" or "]")
                            {
                                blockDepth--;
                                j++;
                                continue;
                            }

                            if (blockDepth == 1 && j + 2 < tokens.Length && tokens[j + 1].Value == ":" &&
                                tokens[j + 2].Groups["quoted"].Success)
                            {
                                var next = j + 2;
                                var decoded = ReadQuotedValue(tokens, ref next);
                                if (inner == "key")
                                {
                                    key = decoded.Trim();
                                }
                                else if (inner == "value")
                                {
                                    value = SessionLogBuilder.CleanTitle(decoded);
                                }

                                j = next;
                                continue;
                            }

                            j++;
                        }

                        if (!string.IsNullOrWhiteSpace(key) && value is not null)
                        {
                            sideQuestionTitles ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                            sideQuestionTitles[key] = value;
                        }

                        i = j - 1;
                        continue;
                    }
                }

                if (i + 2 >= tokens.Length || tokens[i + 1].Value != ":")
                {
                    continue;
                }

                if (field == "archived")
                {
                    archived = tokens[i + 2].Value == "true";
                }
                else if (field == "title" && title is null && tokens[i + 2].Groups["quoted"].Success)
                {
                    var next = i + 2;
                    title = SessionLogBuilder.CleanTitle(ReadQuotedValue(tokens, ref next));
                    i = next - 1;
                }
                else if (field == "side_question_cascade_ids" && tokens[i + 2].Groups["quoted"].Success)
                {
                    var next = i + 2;
                    var childId = ReadQuotedValue(tokens, ref next).Trim();
                    if (childId.Length > 0)
                    {
                        sideQuestionIds ??= [];
                        sideQuestionIds.Add(childId);
                    }

                    i = next - 1;
                }
            }

            return new AnnotationMetadata(title, archived, sideQuestionIds, sideQuestionTitles);
        }
        catch (IOException) { return default; }
        catch (UnauthorizedAccessException) { return default; }
    }

    private static string ReadQuotedValue(Match[] tokens, ref int index)
    {
        using var bytes = new MemoryStream();
        while (index < tokens.Length && tokens[index].Groups["quoted"].Success)
        {
            DecodeQuoted(tokens[index].Value, bytes);
            index++;
        }

        return Encoding.UTF8.GetString(bytes.GetBuffer(), 0, (int)bytes.Length);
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
