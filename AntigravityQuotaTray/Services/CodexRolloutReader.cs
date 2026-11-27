using System.IO;
using System.Text.Json;
using AntigravityQuotaTray.Models;

namespace AntigravityQuotaTray.Services;

public sealed class CodexRolloutReader(string? codexDirectory = null) : ISessionTelemetrySource
{
    private readonly Dictionary<string, SessionLogReader.Cursor> _cursors = new(StringComparer.OrdinalIgnoreCase);

    public AiProvider Provider => AiProvider.Codex;
    public string WatchRoot { get; } = Path.GetFullPath(codexDirectory ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex"));

    public IReadOnlyList<SessionTelemetryLog> ReadSessions() =>
        SessionLogReader.Read(FindRollouts, _cursors, Project, Parse);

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
                // Forked or subagent rollouts replay the parent's session_meta after their own; keep the first id.
                log.Id ??= payload.Text("id") ?? payload.Text("session_id");
                SetTitle(payload, log);
                break;
            case "turn_context":
                log.ChangeModel(payload.Text("model"));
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
                log.Think(timestamp);
                break;
            case "user_message":
                log.StartCodexPrompt(payload.Text("message"), timestamp, fromEvent: true);
                break;
            case "task_complete" or "turn_completed" or "turn_aborted":
                log.FlushTools(timestamp);
                log.Complete(timestamp);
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
            case "message" when payload.Text("role") == "user":
                var content = SessionLogReader.Content(payload.Property("content"));
                // Environment and instruction messages also use role=user in rollouts.
                if (content is not null && !content.TrimStart().StartsWith("<environment_context>", StringComparison.Ordinal) &&
                    !content.TrimStart().StartsWith("# AGENTS.md instructions", StringComparison.Ordinal) &&
                    !content.TrimStart().StartsWith("<user_instructions>", StringComparison.Ordinal))
                {
                    log.StartCodexPrompt(content, timestamp, fromEvent: false);
                }
                break;
            case "function_call" or "custom_tool_call" or "local_shell_call" or "web_search_call":
                log.QueueTool(payload.Text("name") ?? payload.Text("type")!, timestamp);
                log.RecordCommand(timestamp, SessionToolCommand.Read(payload.Property("arguments")) ??
                    SessionToolCommand.Read(payload.Property("input")) ?? SessionToolCommand.Read(payload.Property("action")));
                break;
            case "function_call_output" or "custom_tool_call_output":
                if (log.State != SessionRunState.Idle)
                {
                    log.Think(timestamp);
                }
                break;
        }
    }

    private static void SetTitle(JsonElement payload, SessionLogBuilder log) =>
        log.Title = payload.Text("title") ?? payload.Text("thread_name") ?? payload.Text("session_name") ??
            payload.Text("name") ?? log.Title;

    private static void ParseUsage(JsonElement payload, SessionLogBuilder log, DateTimeOffset timestamp)
    {
        if (CodexQuotaFetcher.ReadQuota(payload, timestamp) is { } quota)
        {
            log.AddQuota(new SessionQuotaReading(timestamp, quota.FiveHour, quota.Weekly));
        }

        var info = payload.Property("info");
        AddUsage(log, timestamp, info.Property("last_token_usage"), info.Property("total_token_usage"),
            payload.Text("model"), info.Property("last_usage_includes_reasoning").ValueKind == JsonValueKind.False);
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
