using AntigravityQuotaTray.Models;

namespace AntigravityQuotaTray.Services;

internal sealed class SessionLogBuilder
{
    private readonly List<SessionTurn> _turns = [];
    private readonly List<SessionPrompt> _prompts = [];
    private readonly List<SessionQuotaReading> _quota = [];
    private readonly List<SessionDelegationCommand> _commands = [];
    private int? _promptIndex;
    private bool _cacheInvalidated;
    private string? _lastTurnModel;
    private DateTimeOffset? _lastCacheActivity;
    private long _contextTokens;
    private long? _contextWindow;
    private long? _pendingTurnWindow;

    // Codex emits task_started before the turn_context that identifies its model.
    internal void StartContextWindow(long? window)
    {
        _pendingTurnWindow = window is > 0 ? window : null;
        if (_pendingTurnWindow.HasValue)
            _contextWindow = _pendingTurnWindow;
    }

    internal void SetContextWindow(long? window)
    {
        if (window is > 0)
            _contextWindow = window;
    }

    internal string? Id { get; set; }
    internal string? Title { get; set; }
    internal string? Model { get; private set; }
    internal string? Effort { get; set; }
    internal bool IsNonInteractive { get; set; }
    internal bool IsSubagent { get; set; }
    internal bool HasUserInput { get; set; }
    internal string? ParentSessionId { get; set; }
    internal List<SubagentInvocation> SubagentInvocations { get; } = [];
    internal List<string> SpawnedSubagentIds { get; } = [];
    internal DateTimeOffset LastActivity { get; private set; }
    internal SessionRunState State { get; private set; }
    internal SessionTokenUsage? CodexLastTotal { get; set; }
    internal long? CodexLastTotalCount { get; set; }

    internal readonly record struct SubagentInvocation(string? Role, string? TypeName, string? Prompt);

    private readonly List<string> _pendingTools = [];
    private readonly Dictionary<string, SessionActivity> _pendingToolResults = new(StringComparer.Ordinal);
    private readonly List<SessionActivity> _activity = [];
    private (string Text, bool FromEvent, DateTimeOffset Time)? _lastMessage;

    internal Dictionary<long, int> TruncatedMessages { get; } = [];

    internal void RestoreMessage(long step, DateTimeOffset time, string text, bool prompt)
    {
        if (!TruncatedMessages.TryGetValue(step, out var index)) return;
        var item = _activity[index];
        if (time != item.Time || prompt != (item.Kind == ActivityKind.Prompt) || text.Length <= item.Detail?.Length) return;
        _activity[index] = item with { Detail = text };
        TruncatedMessages.Remove(step);
    }

    internal void RecordActivity(SessionActivity item)
    {
        _activity.Add(item);
    }

    internal void RecordMessage(DateTimeOffset time, string? text, ActivityKind kind, bool fromEvent = false, long? truncatedStep = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        text = text.Trim();
        // Codex can mirror a response in an event and again in task_complete.
        if (_lastMessage is { } last && last.Text == text &&
            ((fromEvent != last.FromEvent && (time - last.Time).Duration() <= TimeSpan.FromSeconds(5)) ||
             (fromEvent && kind == ActivityKind.Answer)))
            return;
        _lastMessage = (text, fromEvent, time);
        if (truncatedStep is { } step) TruncatedMessages[step] = _activity.Count;
        RecordActivity(new(time, kind, text));
    }

    internal void RecordReasoning(DateTimeOffset timestamp) =>
        RecordActivity(new(timestamp, ActivityKind.Thinking, Model, Preview: Effort));

    private DateTimeOffset _lastToolCall;
    private bool? _promptFromEvent;

    internal void StartCodexPrompt(string? text, DateTimeOffset timestamp, bool fromEvent)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        if (_promptIndex is int index && _promptFromEvent is bool source && source != fromEvent &&
            string.Equals(_prompts[index].Text.Trim(), text.Trim(), StringComparison.Ordinal) &&
            (timestamp - _prompts[index].StartedUtc).Duration() <= TimeSpan.FromSeconds(5))
        {
            _promptFromEvent = null;
            return;
        }

        FlushTools(timestamp);
        StartPrompt(text, timestamp);
        _promptFromEvent = fromEvent;
    }

    internal void QueueTool(string name, DateTimeOffset timestamp, string? callId, string? command = null)
    {
        _pendingTools.Add(name);
        var call = SessionToolPreview.Create(timestamp, name, command);
        RecordActivity(call);
        if (!string.IsNullOrEmpty(callId))
        {
            _pendingToolResults[callId] = call;
        }
        _lastToolCall = timestamp;
        RunTools(timestamp);
    }

    internal void ReceiveToolResult(string? callId, DateTimeOffset timestamp)
    {
        if (callId is not null && _pendingToolResults.Remove(callId, out var call))
        {
            RecordActivity(new(timestamp, ActivityKind.Result, call.Detail,
                timestamp >= call.Time ? timestamp - call.Time : null, Preview: call.Preview));
        }

        if (State != SessionRunState.Idle)
        {
            if (_pendingToolResults.Count > 0) RunTools(timestamp);
            else Think(timestamp);
        }
    }

    internal IReadOnlyList<string> TakeTools()
    {
        var tools = Array.AsReadOnly(_pendingTools.ToArray());
        _pendingTools.Clear();
        return tools;
    }

    internal void FlushTools(DateTimeOffset timestamp)
    {
        if (_pendingTools.Count > 0)
        {
            AddTurn(_lastToolCall > timestamp ? timestamp : _lastToolCall, default, TakeTools());
        }
    }

    internal void StartPrompt(string text, DateTimeOffset timestamp, long? truncatedStep = null)
    {
        _lastMessage = null;
        if (truncatedStep is { } step) TruncatedMessages[step] = _activity.Count;
        RecordActivity(new(timestamp, ActivityKind.Prompt, text.Trim()));
        Think(timestamp);
        CompletePrompt(timestamp);
        _pendingToolResults.Clear();
        _promptIndex = _prompts.Count;
        _prompts.Add(new SessionPrompt(_prompts.Count, text, timestamp, null));
    }

    internal void Think(DateTimeOffset timestamp)
    {
        Touch(timestamp);
        State = SessionRunState.Thinking;
    }

    internal void ChangeModel(string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return;
        }

        if (!string.Equals(Model, model.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            Effort = null;
            _contextWindow = _pendingTurnWindow;
        }
        _pendingTurnWindow = null;
        Model = model.Trim();
        _cacheInvalidated |= _lastTurnModel is not null &&
            !string.Equals(Model, _lastTurnModel, StringComparison.OrdinalIgnoreCase);
    }

    internal void AddTurn(DateTimeOffset timestamp, SessionTokenUsage tokens, IReadOnlyList<string> tools, bool hasThinking = false)
    {
        Touch(timestamp);
        var gap = _lastCacheActivity is { } previous && timestamp >= previous ? timestamp - previous : (TimeSpan?)null;
        _turns.Add(new SessionTurn(timestamp, Model, tokens, _promptIndex, tools, gap, _cacheInvalidated, Effort) { HasThinking = hasThinking || tokens.Reasoning > 0 });
        if (tokens != default)
            RecordActivity(new(timestamp, ActivityKind.Usage, Model, Tokens: tokens));
        if (tokens.Context > 0)
        {
            _contextTokens = tokens.Context;
            if (_lastCacheActivity is null || timestamp >= _lastCacheActivity)
            {
                _lastCacheActivity = timestamp;
                _lastTurnModel = Model;
                _cacheInvalidated = false;
            }
        }
    }

    internal void Compact(DateTimeOffset timestamp)
    {
        Touch(timestamp);
        RecordActivity(new(timestamp, ActivityKind.Compact));
        _contextTokens = 0;
        _lastCacheActivity = null;
    }

    internal void RecordCommand(DateTimeOffset timestamp, string? command)
    {
        if (!string.IsNullOrWhiteSpace(command))
        {
            _commands.Add(new SessionDelegationCommand(_promptIndex, timestamp, command));
        }
    }

    internal void RunTools(DateTimeOffset timestamp)
    {
        Touch(timestamp);
        State = SessionRunState.RunningTools;
    }

    internal void Complete(DateTimeOffset timestamp, bool aborted = false)
    {
        RecordActivity(new(timestamp, aborted ? ActivityKind.Aborted : ActivityKind.Completed));
        Touch(timestamp);
        State = SessionRunState.Idle;
        _pendingToolResults.Clear();
        CompletePrompt(timestamp);
    }

    internal void AddQuota(SessionQuotaReading quota)
    {
        // Quota-only repeats do not extend the lifetime of a running prompt.
        _quota.Add(quota);
    }

    internal SessionTelemetryLog Snapshot(AiProvider provider, string fallbackId, long offset)
    {
        var id = Id ?? fallbackId;
        return new SessionTelemetryLog(provider, id, CleanTitle(Title) ?? CleanTitle(_prompts.FirstOrDefault()?.Text) ?? id,
            Model, LastActivity, State, Array.AsReadOnly(_turns.ToArray()), Array.AsReadOnly(_prompts.ToArray()),
            Array.AsReadOnly(_quota.ToArray()))
        {
            Activity = Array.AsReadOnly(_activity.AsEnumerable().Reverse().OrderByDescending(item => item.Time).ToArray()),
            CurrentEffort = Effort,
            LastByteOffset = offset,
            ContextTokens = _contextTokens,
            ContextWindow = _contextWindow,
            LastCacheActivityUtc = _lastCacheActivity,
            CacheInvalidated = _cacheInvalidated,
            HasPendingToolResult = _pendingToolResults.Count > 0,
            IsNonInteractive = IsNonInteractive,
            IsSubagent = IsSubagent,
            ParentSessionId = ParentSessionId,
            DelegationCommands = Array.AsReadOnly(_commands.ToArray())
        };
    }

    internal static string? CleanTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        var normalized = string.Join(" ", title.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Trim('\uFEFF', '\u200B');
        return normalized.Length == 0 ? null : string.Concat(normalized.EnumerateRunes().Take(120));
    }

    private void CompletePrompt(DateTimeOffset timestamp)
    {
        if (_promptIndex is int index)
        {
            var prompt = _prompts[index];
            _prompts[index] = prompt with { CompletedUtc = timestamp < prompt.StartedUtc ? prompt.StartedUtc : timestamp };
            _promptIndex = null;
        }
    }

    private void Touch(DateTimeOffset timestamp)
    {
        if (timestamp > LastActivity)
        {
            LastActivity = timestamp;
        }
    }
}
