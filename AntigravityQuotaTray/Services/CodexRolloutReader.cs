using System.IO;
using System.Text.Json;
using AntigravityQuotaTray.Models;

namespace AntigravityQuotaTray.Services;

public sealed class CodexRolloutReader(string? codexDirectory = null) : ISessionTelemetrySource
{
    private readonly Dictionary<string, SessionLogReader.Cursor> _cursors = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, long> _modelWindows = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _modelsUpdated;

    public AiProvider Provider => AiProvider.Codex;
    public string WatchRoot { get; } = CodexQuotaFetcher.ResolveHome(codexDirectory);

    public IReadOnlyList<SessionTelemetryLog> ReadSessions()
    {
        RefreshModelWindows();
        var titles = ReadTitles();
        return SessionLogReader.Read(FindRollouts, _cursors, (file, cursor) =>
        {
            var log = Project(file, cursor);
            if (log.ContextWindow is null && log.CurrentModel is { } model && _modelWindows.TryGetValue(model, out var window))
                log = log with { EstimatedContextWindow = window };
            return titles.TryGetValue(log.Id, out var entry) && log.Title != entry.Title
                ? log with { Title = entry.Title } : log;
        }, Parse);
    }

    private Dictionary<string, (string Title, DateTimeOffset Updated)> ReadTitles()
    {
        var titles = new Dictionary<string, (string Title, DateTimeOffset Updated)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var stream = File.Open(Path.Combine(WatchRoot, "session_index.jsonl"), FileMode.Open, FileAccess.Read, SessionLogReader.Sharing);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                try
                {
                    using var document = JsonDocument.Parse(line);
                    var entry = document.RootElement;
                    var id = entry.Text("id");
                    var title = entry.Text("thread_name")?.Trim();
                    var updated = entry.Timestamp("updated_at") ?? DateTimeOffset.MinValue;
                    if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(title) &&
                        (!titles.TryGetValue(id, out var previous) || updated >= previous.Updated))
                    {
                        titles[id] = (title, updated);
                    }
                }
                catch (JsonException)
                {
                    // The final line can be incomplete while Codex appends an entry.
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        return titles;
    }

    private void RefreshModelWindows()
    {
        var file = new FileInfo(Path.Combine(WatchRoot, "models_cache.json"));
        try
        {
            if (!file.Exists || file.LastWriteTimeUtc == _modelsUpdated)
                return;

            using var stream = file.Open(FileMode.Open, FileAccess.Read, SessionLogReader.Sharing);
            using var document = JsonDocument.Parse(stream);
            if (document.RootElement.Property("models") is not { ValueKind: JsonValueKind.Array } models)
                return;

            _modelWindows.Clear();
            foreach (var model in models.EnumerateArray())
            {
                if (model.Text("slug") is not { } slug || model.Count("context_window") is not long window)
                    continue;

                var percent = model.Count("effective_context_window_percent") ?? 100;
                if (percent is > 0 and <= 100 && window * percent / 100 > 0)
                    _modelWindows[slug] = window * percent / 100;
            }
            _modelsUpdated = file.LastWriteTimeUtc;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (JsonException) { } // Codex may still be writing the cache.
    }

    private FileInfo[] FindRollouts()
    {
        var sessions = new DirectoryInfo(Path.Combine(WatchRoot, "sessions"));
        return sessions.Exists ? sessions.GetFiles("rollout-*.jsonl", SessionLogReader.Recursive) : [];
    }

    private SessionTelemetryLog Project(FileInfo file, SessionLogReader.Cursor cursor)
    {
        if (cursor.Snapshot?.LastByteOffset != cursor.LastByteOffset)
        {
            cursor.Snapshot = cursor.Builder.Snapshot(Provider, Path.GetFileNameWithoutExtension(file.Name)["rollout-".Length..],
                cursor.LastByteOffset);
        }

        return cursor.Snapshot;
    }

    private static void Parse(JsonElement record, SessionLogBuilder log, DateTimeOffset fileWriteUtc)
    {
        var payload = record.Property("payload");
        var timestamp = record.Timestamp("timestamp") ?? payload.Timestamp("timestamp") ?? fileWriteUtc;
        switch (record.Text("type"))
        {
            case "session_meta":
                // Forked or subagent rollouts can replay metadata after their own session header.
                if (log.Id is null)
                {
                    log.Id = payload.Text("id") ?? payload.Text("session_id");
                    log.IsSubagent = IsSubagentSession(payload);
                    log.IsNonInteractive = log.IsSubagent ||
                        string.Equals(payload.Text("originator"), "codex_exec", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(payload.Text("source"), "exec", StringComparison.OrdinalIgnoreCase);
                    SetTitle(payload, log);
                    log.ParentSessionId = payload.Text("forked_from_id");
                    if (log.IsSubagent)
                    {
                        var spawn = payload.Property("source").Property("subagent").Property("thread_spawn");
                        log.ParentSessionId = payload.Text("parent_thread_id") ?? spawn.Text("parent_thread_id") ??
                            log.ParentSessionId;
                        log.Title ??= payload.Text("agent_nickname") ?? spawn.Text("agent_nickname");
                    }
                }
                else if (!log.IsSubagent)
                {
                    SetTitle(payload, log);
                }
                break;
            case "turn_context":
                log.ChangeModel(payload.Text("model"));
                log.SetContextWindow(payload.Count("model_context_window"));
                log.Effort = payload.Text("effort") ?? payload.Text("reasoning_effort");
                break;
            case "compacted":
                log.Compact(timestamp);
                break;
            case "event_msg":
                ParseEvent(payload, log, timestamp);
                break;
            case "token_usage_record":
                AddUsage(log, timestamp, payload.Property("usage"), payload.Property("thread_token_usage"),
                    payload.Text("model"));
                break;
            case "response_item":
                ParseResponse(payload, log, timestamp);
                break;
        }
    }

    private static void ParseEvent(JsonElement payload, SessionLogBuilder log, DateTimeOffset timestamp)
    {
        switch (payload.Text("type"))
        {
            case "task_started" or "turn_started":
                log.StartContextWindow(payload.Count("model_context_window"));
                log.Think(timestamp);
                break;
            case "agent_message" when payload.Text("phase") is null or "commentary" or "final_answer":
                log.RecordMessage(timestamp, payload.Text("message"),
                    payload.Text("phase") == "final_answer" ? ActivityKind.Answer : ActivityKind.Message, fromEvent: true);
                break;
            case "user_message":
                log.StartCodexPrompt(payload.Text("message"), timestamp, fromEvent: true);
                break;
            case "task_complete" or "turn_completed":
            case "turn_aborted" when log.State != SessionRunState.Idle:
                if (payload.Text("type") != "turn_aborted")
                    log.RecordMessage(timestamp, payload.Text("last_agent_message"), ActivityKind.Answer, fromEvent: true);
                log.FlushTools(timestamp);
                log.Complete(timestamp, aborted: payload.Text("type") == "turn_aborted");
                break;
            case "thread_settings_applied" when log.Model is null || log.LastActivity == default:
                // Settings can precede the first turn and do not mark the chat as active.
                var settings = payload.Property("thread_settings");
                log.ChangeModel(settings.Text("model"));
                log.Effort = settings.Text("reasoning_effort") ?? log.Effort;
                break;
            case "context_compacted":
                log.Compact(timestamp);
                break;
            case "thread_name_updated" or "session_name_updated":
                SetTitle(payload, log);
                break;
            case "token_count":
                ParseUsage(payload, log, timestamp);
                break;
        }
    }

    private static void ParseResponse(JsonElement payload, SessionLogBuilder log, DateTimeOffset timestamp)
    {
        switch (payload.Text("type"))
        {
            case "reasoning":
                log.RecordReasoning(timestamp);
                break;
            case "message" when payload.Text("role") == "assistant" &&
                payload.Text("phase") is null or "commentary" or "final_answer" &&
                payload.Text("channel") is null or "commentary" or "final":
                var body = payload.Property("content");
                var message = body.ValueKind == JsonValueKind.Array
                    ? string.Join("\n", body.EnumerateArray().Where(part => part.Text("type") is "output_text" or "text")
                        .Select(part => part.Text("text")).OfType<string>())
                    : payload.Text("content");
                log.RecordMessage(timestamp, message,
                    payload.Text("phase") == "final_answer" ? ActivityKind.Answer : ActivityKind.Message);
                break;
            case "message" when payload.Text("role") == "user":
                var content = SessionLogReader.Content(payload.Property("content"));
                if (content is not null && !IsCodexContextMessage(content, log.ParentSessionId is not null))
                {
                    log.StartCodexPrompt(content, timestamp, fromEvent: false);
                }
                break;
            case "function_call" or "custom_tool_call" or "local_shell_call" or "web_search_call":
                var command = SessionToolCommand.Read(payload.Property("arguments")) ??
                    SessionToolCommand.Read(payload.Property("input")) ?? SessionToolCommand.Read(payload.Property("action"));
                log.QueueTool(payload.Text("name") ?? payload.Text("type")!, timestamp,
                    payload.Text("type") == "web_search_call" ? null : payload.Text("call_id"), command);
                log.RecordCommand(timestamp, command);
                break;
            case "function_call_output" or "custom_tool_call_output" or "local_shell_call_output":
                log.ReceiveToolResult(payload.Text("call_id"), timestamp);
                break;
        }
    }

    private static bool IsCodexContextMessage(string content, bool hasParent)
    {
        // Codex stores injected context and side conversation markers as user-role messages.
        var text = content.TrimStart();
        return text.StartsWith("<environment_context>", StringComparison.Ordinal) ||
            text.StartsWith("# AGENTS.md instructions", StringComparison.Ordinal) ||
            text.StartsWith("<user_instructions>", StringComparison.Ordinal) ||
            text.StartsWith("<turn_aborted>", StringComparison.Ordinal) ||
            (hasParent && text.StartsWith("Side conversation boundary.", StringComparison.Ordinal));
    }

    private static void SetTitle(JsonElement payload, SessionLogBuilder log) =>
        log.Title = payload.Text("title") ?? payload.Text("thread_name") ?? payload.Text("session_name") ??
            payload.Text("name") ?? log.Title;

    private static bool IsSubagentSession(JsonElement payload)
    {
        var source = payload.Property("source");
        return string.Equals(payload.Text("thread_source"), "subagent", StringComparison.OrdinalIgnoreCase) ||
            (source.ValueKind == JsonValueKind.Object && source.Property("subagent").ValueKind != JsonValueKind.Undefined);
    }

    private static void ParseUsage(JsonElement payload, SessionLogBuilder log, DateTimeOffset timestamp)
    {
        if (CodexQuotaFetcher.ReadQuota(payload, timestamp) is { } quota)
        {
            log.AddQuota(new SessionQuotaReading(timestamp, quota.FiveHour, quota.Weekly)
            {
                PlanType = payload.Property("rate_limits").Text("plan_type")
            });
        }

        var info = payload.Property("info");
        AddUsage(log, timestamp, info.Property("last_token_usage"), info.Property("total_token_usage"),
            payload.Text("model"), info.Property("last_usage_includes_reasoning").ValueKind == JsonValueKind.False);
        // The usage may be a duplicate while the window is new.
        log.SetContextWindow(info.Count("model_context_window"));
    }

    private static void AddUsage(SessionLogBuilder log, DateTimeOffset timestamp, JsonElement last, JsonElement total,
        string? model, bool reasoningExcluded = false)
    {
        var hasTotal = HasUsage(total);
        var totalCount = total.Count("total_tokens");
        var totalUsage = ReadUsage(total);
        var previous = log.CodexLastTotal;
        // A token_count event can repeat usage already emitted as a token_usage_record.
        var repeated = totalCount is not null ? totalCount == log.CodexLastTotalCount : hasTotal && totalUsage == previous;
        if (hasTotal)
        {
            log.CodexLastTotal = totalUsage;
        }

        if (totalCount.HasValue)
        {
            log.CodexLastTotalCount = totalCount;
        }

        if (repeated)
        {
            return;
        }

        var usage = HasUsage(last) ? ReadUsage(last, reasoningExcluded) :
            hasTotal ? Difference(totalUsage, previous ?? default) : default;
        if (usage != default)
        {
            log.ChangeModel(model);
            log.AddTurn(timestamp, usage, log.TakeTools());
        }
    }

    private static bool HasUsage(JsonElement value) =>
        value.Count("input_tokens") is not null || value.Count("output_tokens") is not null ||
        value.Count("cached_input_tokens") is not null || value.Count("reasoning_output_tokens") is not null;

    private static SessionTokenUsage ReadUsage(JsonElement value, bool reasoningExcluded = false)
    {
        var input = value.Count("input_tokens") ?? 0;
        var cache = Math.Min(input, value.Count("cached_input_tokens") ?? 0);
        var reasoning = value.Count("reasoning_output_tokens") ?? 0;
        var output = value.Count("output_tokens") ?? 0;
        return new SessionTokenUsage(input - cache, cache, output + (reasoningExcluded ? reasoning : 0), reasoning);
    }

    private static SessionTokenUsage Difference(SessionTokenUsage current, SessionTokenUsage previous) =>
        current.Context < previous.Context || current.Out < previous.Out
            ? current
            : new SessionTokenUsage(Math.Max(0, current.Fresh - previous.Fresh), Math.Max(0, current.Cache - previous.Cache),
                current.Out - previous.Out, Math.Max(0, current.Reasoning - previous.Reasoning));

}
