using System.Text;
using System.Text.Json;
using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;
using AntigravityQuotaTray.UI;

namespace AntigravityQuotaTray.Tests;

public sealed class SessionTelemetryReaderTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "TelemetryTests", Guid.NewGuid().ToString("N"));
    private string AntigravityRoot => Path.Combine(_root, "antigravity");
    private string CodexRoot => Path.Combine(_root, "codex");
    private HistoryStore History => new(Path.Combine(_root, "history"));

    [Fact]
    public void AntigravityTracksExactUtf8OffsetsAndCompletesReceiptsWithoutReplaying()
    {
        var path = Transcript("antigravity-id");
        var annotation = Path.Combine(AntigravityRoot, "annotations", "antigravity-id.pbtxt");
        Directory.CreateDirectory(Path.GetDirectoryName(annotation)!);
        File.WriteAllText(annotation, """
            # title: "Ignored"
            description: "title: ignored" title: "Zaż\303\263łć " # Adjacent protobuf strings
                'gęślą \"jaźń\" \u0141 \xC4\x85'
            """);
        var input = Agy("USER_INPUT", Now, "  Sprawdź\n    rozliczenie  ");
        File.WriteAllText(path, input + "\r\n", new UTF8Encoding(true));
        var reader = new AntigravityTranscriptReader(AntigravityRoot);
        var clock = new ManualClock(Now);
        using var monitor = Monitor(clock, reader);
        var initial = Assert.Single(monitor.Refresh().Sessions);
        Assert.Equal("Zażółć gęślą \"jaźń\" Ł ą", initial.Title);
        Assert.Equal(SessionRunState.Thinking, initial.RunState);
        Assert.Equal(new FileInfo(path).Length, initial.Log.LastByteOffset);
        Assert.Null(Assert.Single(initial.Receipts).Prompt.CompletedUtc);

        var response = Agy("PLANNER_RESPONSE", Now.AddSeconds(1), model: "gemini-pro",
            fresh: 8_000, cache: 32_000, output: 150, calls: [new { name = "run_command", args = new { CommandLine = "dir" } }]);
        var responseBytes = Encoding.UTF8.GetBytes(response);
        using (var producer = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            producer.Write(responseBytes.AsSpan(0, responseBytes.Length - 1));
            producer.Flush();
            Assert.Equal(initial.Log.LastByteOffset, Assert.Single(monitor.Refresh().Sessions).Log.LastByteOffset);

            producer.Write(responseBytes.AsSpan(responseBytes.Length - 1));
            producer.Flush();
            clock.Now = Now.AddSeconds(1);
            var running = Assert.Single(monitor.Refresh().Sessions);
            Assert.Equal(SessionRunState.RunningTools, running.RunState);
            Assert.Equal("run_command", Assert.Single(Assert.Single(running.Turns).ToolCalls!));
            Assert.Equal(CacheWarmthState.Hot, running.CacheWarmth);
            Assert.Equal(CacheProfile.Default.HotEnd, running.CacheTtl);
            Assert.Equal(new FileInfo(path).Length, running.Log.LastByteOffset);
        }

        Append(path, "\n{malformed}", Agy("GENERIC", Now.AddSeconds(2)));
        clock.Now = Now.AddSeconds(2);
        Assert.Equal(SessionRunState.Thinking, Assert.Single(monitor.Refresh().Sessions).RunState);
        Append(path, Agy("PLANNER_RESPONSE", Now.AddSeconds(3), model: "gemini-pro", fresh: 500, cache: 39_500, output: 100));
        clock.Now = Now.AddSeconds(3);
        var completed = Assert.Single(monitor.Refresh().Sessions);
        Assert.False(completed.IsRunning);
        var receipt = Assert.Single(completed.Receipts);
        Assert.Equal("  Sprawdź\n    rozliczenie  ", receipt.Prompt.Text);
        Assert.Equal(clock.Now, receipt.Prompt.CompletedUtc);
        Assert.Equal(2, receipt.StepCount);
        Assert.Equal(new SessionTokenUsage(8_500, 71_500, 250), receipt.Tokens);
        Assert.Equal(1, receipt.SessionCostShare);
        Assert.Contains(PromptCostTag.HighCacheHit, receipt.Tags);
        Assert.Same(completed.Log, Assert.Single(monitor.Refresh().Sessions).Log);
    }

    [Fact]
    public void AntigravityCombinesStreamActivityWithStalenessAndTitleFallback()
    {
        var path = Transcript("id");
        File.WriteAllLines(path, [Agy("USER_INPUT", Now, "  Zażółć \r\n gęślą ")]);
        File.SetLastWriteTimeUtc(path, Now.UtcDateTime);
        var chunkFolder = Path.Combine(Path.GetDirectoryName(path)!, "chunks", "transcript_full");
        Directory.CreateDirectory(chunkFolder);
        var chunk = Path.Combine(chunkFolder, "0");
        File.WriteAllText(chunk, "streaming");
        File.SetLastWriteTimeUtc(chunk, Now.AddMinutes(2).UtcDateTime);
        var clock = new ManualClock(Now.AddMinutes(4));
        using var monitor = Monitor(clock, new AntigravityTranscriptReader(AntigravityRoot));
        var running = Assert.Single(monitor.Refresh().Sessions);
        Assert.Equal("Zażółć gęślą", running.Title);
        Assert.True(running.IsRunning);
        Assert.Null(running.CacheTtl);

        clock.Now = Now.AddMinutes(5);
        Assert.False(Assert.Single(monitor.GetSnapshot(SessionWindow.Last30Minutes).Sessions).IsRunning);

        Append(path, Agy("PLANNER_RESPONSE", Now.AddMinutes(6), "answer"));
        File.SetLastWriteTimeUtc(path, Now.AddMinutes(6).AddSeconds(1).UtcDateTime);
        // Antigravity flushes chunks/transcript_full a few milliseconds after transcript.jsonl for the same turn.
        File.SetLastWriteTimeUtc(chunk, Now.AddMinutes(6).AddSeconds(1).AddMilliseconds(20).UtcDateTime);
        clock.Now = Now.AddMinutes(6).AddSeconds(2);
        Assert.False(Assert.Single(monitor.Refresh().Sessions).IsRunning);

        // Genuinely newer stream activity after the flush grace window marks the session active again.
        File.SetLastWriteTimeUtc(chunk, Now.AddMinutes(6).AddSeconds(5).UtcDateTime);
        clock.Now = Now.AddMinutes(6).AddSeconds(6);
        Assert.True(Assert.Single(monitor.Refresh().Sessions).IsRunning);
    }

    [Fact]
    public void AntigravityDetectsTruncationAndReplacementWithoutDuplicatingTurns()
    {
        var path = Transcript("id");
        File.WriteAllLines(path, [Agy("USER_INPUT", Now, "first"), Agy("PLANNER_RESPONSE", Now, fresh: 100)]);
        var reader = new AntigravityTranscriptReader(AntigravityRoot);
        Assert.Single(Assert.Single(reader.ReadSessions()).Turns);

        File.WriteAllLines(path, [Agy("USER_INPUT", Now, "replacement")]);
        var replacement = Assert.Single(reader.ReadSessions());
        Assert.Empty(replacement.Turns);
        Assert.Equal("replacement", replacement.Title);

        File.WriteAllLines(path, [Agy("USER_INPUT", Now, new string('x', 300)), Agy("PLANNER_RESPONSE", Now, fresh: 200)]);
        Assert.Equal(200, Assert.Single(Assert.Single(reader.ReadSessions()).Turns).Tokens.Fresh);
        File.Delete(path);
        Assert.Empty(reader.ReadSessions());
    }

    [Fact]
    public void CacheReminderWaitsForTurnCompletionEvenAfterTheToolReturns()
    {
        var path = Rollout("waiting");
        Append(path, Codex(Now, "session_meta", new { id = "waiting" }),
            Event(Now, new { type = "user_message", message = "Wait for the result" }),
            TokenCount(Now, 80_200, 80_000, 70_000, 200, 75, 10, 2),
            Codex(Now.AddSeconds(1), "response_item", new { type = "function_call", name = "wait", call_id = "one" }),
            Codex(Now.AddSeconds(1), "response_item", new { type = "function_call", name = "wait", call_id = "two" }),
            Codex(Now.AddSeconds(2), "response_item", new { type = "function_call_output", call_id = "one" }));
        var clock = new ManualClock(Now.AddMinutes(4.5));
        using var monitor = Monitor(clock, new CodexRolloutReader(CodexRoot));
        var controller = new LiveHudStateController();

        var waiting = monitor.Refresh();
        var session = Assert.Single(waiting.Sessions);
        Assert.False(session.IsRunning);
        Assert.True(session.IsWaitingForToolResult);
        var result = session.Log.Activity.First();
        Assert.Equal(ActivityKind.Result, result.Kind);
        Assert.Equal("wait", result.Detail);
        Assert.Equal(TimeSpan.FromSeconds(1), result.Duration);
        Assert.Equal(2, session.Log.Activity.Count(item => item.Kind == ActivityKind.Tool));
        Assert.Equal(CacheWarmthState.Cooling, session.CacheWarmth);
        Assert.False(controller.UpdateSnapshot(waiting));

        clock.Now = clock.Now.AddSeconds(1);
        Append(path, Codex(clock.Now, "response_item", new { type = "function_call_output", call_id = "two" }));
        var processing = monitor.Refresh();
        Assert.False(Assert.Single(processing.Sessions).IsWaitingForToolResult);
        Assert.False(controller.UpdateSnapshot(processing));

        clock.Now = clock.Now.AddSeconds(1);
        Append(path, Event(clock.Now, new { type = "turn_completed" }));
        Assert.True(controller.UpdateSnapshot(monitor.Refresh()));
        Assert.Equal(LiveHudKind.CacheCooling, controller.ActiveNotification?.Kind);
    }

    [Fact]
    public void CodexReadsNamesToolStepsReasoningAndQuotaOnlyUpdates()
    {
        var path = Rollout("id");
        Append(path, Codex(Now, "session_meta", new { id = "codex-id" }),
            Event(Now, new { type = "task_started" }),
            Codex(Now, "response_item", new { type = "message", role = "user", content = new[] { new { text = "Check telemetry" } } }),
            Event(Now, new { type = "user_message", message = "Check telemetry" }),
            Codex(Now, "turn_context", new { model = "gpt-test", effort = "xhigh" }));
        var reader = new CodexRolloutReader(CodexRoot);
        var clock = new ManualClock(Now);
        using var monitor = Monitor(clock, reader);
        Assert.Equal(SessionRunState.Thinking, Assert.Single(monitor.Refresh().Sessions).RunState);

        Append(path, Codex(Now.AddSeconds(1), "response_item", new { type = "function_call", name = "exec_command",
            arguments = """{"cmd":"dir"}""" }),
            TokenCount(Now.AddSeconds(2), 50_200, 50_000, 40_000, 200, 75, 10, 2));
        clock.Now = Now.AddSeconds(2);
        var running = Assert.Single(monitor.Refresh().Sessions);
        Assert.Equal(SessionRunState.RunningTools, running.RunState);
        Assert.Equal("codex-id", running.Id);
        Assert.Equal("Check telemetry", running.Title);
        var turn = Assert.Single(running.Turns);
        Assert.Equal(new SessionTokenUsage(10_000, 40_000, 200, 75), turn.Tokens);
        Assert.Equal("exec_command", Assert.Single(turn.ToolCalls!));
        Assert.Equal("xhigh", turn.Effort);
        Assert.Equal(CacheWarmthState.Hot, running.CacheWarmth);

        Append(path, TokenCount(Now.AddSeconds(3), 50_200, 50_000, 40_000, 200, 75, 11.25, 2.5),
            Event(Now.AddSeconds(4), new { type = "thread_name_updated", thread_name = "Codex telemetry" }),
            Event(Now.AddSeconds(5), new { type = "task_complete" }));
        clock.Now = Now.AddSeconds(5);
        var completed = Assert.Single(monitor.Refresh().Sessions);
        Assert.False(completed.IsRunning);
        Assert.Equal("Codex telemetry", completed.Title);
        Assert.Equal(new FileInfo(path).Length, completed.Log.LastByteOffset);
        Assert.Equal(clock.Now, Assert.Single(completed.Receipts).Prompt.CompletedUtc);
        Assert.Single(completed.Turns);
        Assert.Equal(2, completed.Log.QuotaReadings.Count);
        Assert.Equal(0.8875, completed.Log.QuotaReadings[1].FiveHour!.RemainingFraction, 8);
        Assert.Equal(97.5, completed.Log.QuotaReadings[1].Weekly!.RemainingFraction * 100, 8);
    }

    [Fact]
    public void CodexIndexTitleRefreshesWithoutChangingTheRollout()
    {
        var path = Rollout("indexed");
        Append(path, Codex(Now, "session_meta", new { id = "indexed" }),
            Event(Now, new { type = "user_message", message = "First prompt" }));
        var reader = new CodexRolloutReader(CodexRoot);
        Assert.Equal("First prompt", Assert.Single(reader.ReadSessions()).Title);

        var index = Path.Combine(CodexRoot, "session_index.jsonl");
        File.WriteAllLines(index,
        [
            JsonSerializer.Serialize(new { id = "indexed", thread_name = "New chat title", updated_at = Now }),
            JsonSerializer.Serialize(new { id = "indexed", thread_name = "Old title", updated_at = Now.AddMinutes(-1) }),
            "{"
        ]);
        Assert.Equal("New chat title", Assert.Single(reader.ReadSessions()).Title);
    }

    [Fact]
    public void AntigravityExtractsTheUserRequestFromTranscriptMetadata()
    {
        var path = Transcript("wrapped");
        Append(path, Agy("USER_INPUT", Now, "<USER_REQUEST>\r\nFix the timeline\r\n</USER_REQUEST>\n<USER_INFORMATION>metadata</USER_INFORMATION>"));
        var session = Assert.Single(new AntigravityTranscriptReader(AntigravityRoot).ReadSessions());
        Assert.Equal("Fix the timeline", Assert.Single(session.Prompts).Text);
    }

    [Fact]
    public void CodexUpdatesReceiptsBeforeTheQuotaEventWithoutCountingTheUsageTwice()
    {
        var path = Rollout("separate-usage");
        var usage = new
        {
            total_tokens = 30_100, input_tokens = 30_000, cached_input_tokens = 20_000,
            output_tokens = 100, reasoning_output_tokens = 50
        };
        Append(path, Event(Now, new { type = "user_message", message = "Check usage" }),
            Codex(Now, "turn_context", new { model = "gpt-test" }),
            Codex(Now, "response_item", new { type = "function_call", name = "exec_command" }),
            Codex(Now, "token_usage_record", new { usage, thread_token_usage = usage }));

        var clock = new ManualClock(Now);
        using var monitor = Monitor(clock, new CodexRolloutReader(CodexRoot));
        var first = Assert.Single(monitor.Refresh().Sessions);
        Assert.Equal(SessionRunState.RunningTools, first.RunState);
        Assert.Equal(CacheWarmthState.Hot, first.CacheWarmth);
        Assert.Equal(CacheProfile.Default.HotEnd, first.CacheTtl);
        var receipt = Assert.Single(first.Receipts);
        Assert.Equal(1, receipt.StepCount);
        Assert.Equal(new SessionTokenUsage(10_000, 20_000, 100, 50), receipt.Tokens);
        Assert.Equal("exec_command", Assert.Single(Assert.Single(first.Turns).ToolCalls!));
        Assert.Empty(first.Log.QuotaReadings);

        clock.Now = Now.AddSeconds(1);
        Append(path, TokenCount(clock.Now, 30_100, 30_000, 20_000, 100, 50, 10, 2));
        var second = Assert.Single(monitor.Refresh().Sessions);
        Assert.Equal(receipt.Tokens, Assert.Single(second.Receipts).Tokens);
        Assert.Single(second.Turns);
        Assert.Single(second.Log.QuotaReadings);
        Assert.Equal(CacheProfile.Default.HotEnd - TimeSpan.FromSeconds(1), second.CacheTtl);
    }

    [Fact]
    public void CodexTracksWindowsAcrossModelChangesAndDuplicateUsage()
    {
        var path = Rollout("windows");
        var reader = new CodexRolloutReader(CodexRoot);
        SessionTelemetryLog Read() => Assert.Single(reader.ReadSessions());
        var usage = new { input_tokens = 100000, cached_input_tokens = 80000, total_tokens = 100100, output_tokens = 100 };
        Append(path, Event(Now, new { type = "task_started", model_context_window = 258400 }),
            Codex(Now, "turn_context", new { model = "first" }),
            Codex(Now, "token_usage_record", new { usage, thread_token_usage = usage }));
        Assert.Equal(258400, Read().ContextWindow);
        Append(path, Event(Now, new { type = "token_count", info = new
            { total_token_usage = usage, last_token_usage = usage, model_context_window = 260000 } }));
        var updated = Read();
        Assert.Single(updated.Turns);
        Assert.Equal(100000, updated.ContextTokens);
        Assert.Equal(260000, updated.ContextWindow);
        Append(path, Event(Now, new { type = "task_started", model_context_window = 475000 }),
            Codex(Now, "turn_context", new { model = "second" }));
        Assert.Equal(475000, Read().ContextWindow);
        Append(path, Codex(Now, "turn_context", new { model = "third" }));
        Assert.Null(Read().ContextWindow);
    }

    [Fact]
    public void CodexUsesEffectiveModelEstimateOnlyUntilSessionReportsItsWindow()
    {
        var path = Rollout("estimate");
        Append(path, Codex(Now, "turn_context", new { model = "large" }));
        File.WriteAllText(Path.Combine(CodexRoot, "models_cache.json"), """
            {"models":[{"slug":"large","context_window":500000,"effective_context_window_percent":95}]}
            """);
        var reader = new CodexRolloutReader(CodexRoot);
        Assert.Equal(475000, Assert.Single(reader.ReadSessions()).EstimatedContextWindow);
        Append(path, Event(Now, new { type = "task_started", model_context_window = 400000 }));
        var log = Assert.Single(reader.ReadSessions());
        Assert.Null(log.EstimatedContextWindow);
        Assert.Equal(400000, log.ContextWindow);
    }

    [Fact]
    public void AntigravityUsesReportedWindowWhenAvailable()
    {
        var path = Transcript("window");
        Append(path, Agy("USER_INPUT", Now, "Test"), JsonSerializer.Serialize(new
            { type = "PLANNER_RESPONSE", created_at = Now, model = "test", context_window = 400000,
              input_tokens = 10000, cache_read_tokens = 90000 }));
        var log = Assert.Single(new AntigravityTranscriptReader(AntigravityRoot).ReadSessions());
        Assert.Equal(400000, log.ContextWindow);
        Assert.Equal(100000, log.ContextTokens);
    }

    [Fact]
    public void CodexKeepsPartialRecordsForNextReadAndDerivesDeltasFromTotals()
    {
        var path = Rollout("partial");
        Append(path, Codex(Now, "turn_context", new { model = "gpt-test" }));
        var reader = new CodexRolloutReader(CodexRoot);
        var initial = Assert.Single(reader.ReadSessions());
        var record = Event(Now, new { type = "token_count", info = new { total_token_usage = new
        {
            total_tokens = 130, input_tokens = 100, cached_input_tokens = 25, output_tokens = 30, reasoning_output_tokens = 10
        } } });
        File.AppendAllText(path, record[..^1]);
        Assert.Equal(initial.LastByteOffset, Assert.Single(reader.ReadSessions()).LastByteOffset);
        File.AppendAllText(path, "}\n");
        Append(path, Event(Now.AddSeconds(1), new { type = "token_count", info = new { total_token_usage = new
        {
            total_tokens = 195, input_tokens = 150, cached_input_tokens = 50, output_tokens = 45, reasoning_output_tokens = 12
        } } }));
        var log = Assert.Single(reader.ReadSessions());
        Assert.Equal(new FileInfo(path).Length, log.LastByteOffset);
        Assert.Equal(new SessionTokenUsage(75, 25, 30, 10), log.Turns[0].Tokens);
        Assert.Equal(new SessionTokenUsage(25, 25, 15, 2), log.Turns[1].Tokens);
    }

    [Fact]
    public void MonitorLinksCliDelegationsInBothDirectionsAndDoesNotChargeOtherProvider()
    {
        var agy = Transcript("agy-id");
        var codex = Rollout("codex");
        Append(agy, Agy("USER_INPUT", Now, "Start project"),
            Agy("PLANNER_RESPONSE", Now.AddSeconds(1), fresh: 200, calls:
                [new { name = "run_command", args = new { CommandLine = "codex exec \"Audit telemetry\"" } }]));
        Append(codex, Codex(Now.AddSeconds(2), "session_meta", new { id = "codex-id" }),
            Event(Now.AddSeconds(2), new { type = "user_message", message = "Audit telemetry" }),
            Codex(Now.AddSeconds(3), "response_item", new { type = "function_call", name = "exec_command",
                arguments = """{"cmd":"antigravity --session-id agy-id"}""" }),
            TokenCount(Now.AddSeconds(4), 350, 300, 0, 50, 10, 4, 2));
        using var monitor = Monitor(new ManualClock(Now.AddSeconds(5)),
            new AntigravityTranscriptReader(AntigravityRoot), new CodexRolloutReader(CodexRoot));
        var snapshot = monitor.Refresh();
        var first = Assert.Single(snapshot.Sessions, s => s.Provider == AiProvider.Antigravity);
        var second = Assert.Single(snapshot.Sessions, s => s.Provider == AiProvider.Codex);
        Assert.Equal(200, first.Tokens.Fresh);
        Assert.Equal(350, second.Tokens.Total);
        Assert.Contains(first.Delegations, d => d.IsOutgoing && d.SessionId == "codex-id");
        Assert.Contains(first.Delegations, d => !d.IsOutgoing && d.SessionId == "codex-id");
        Assert.Contains(second.Delegations, d => d.IsOutgoing && d.SessionId == "agy-id");
        Assert.Contains(second.Delegations, d => !d.IsOutgoing && d.SessionId == "agy-id");
        Assert.Equal(2, Assert.Single(first.Receipts).Delegations.Count);
        Assert.Equal(2, Assert.Single(second.Receipts).Delegations.Count);
    }

    [Fact]
    public void MonitorFiltersTimeAndProviderAndFallsBackOnlyForThirtyMinutes()
    {
        var minutes = new[] { 31, 90, 180, 600, 1500 };
        foreach (var age in minutes)
        {
            var time = Now.AddMinutes(-age);
            File.WriteAllLines(Transcript($"agy-{age}"), [Agy("USER_INPUT", time, "Antigravity")]);
            File.WriteAllLines(Rollout($"codex-{age}"), [Event(time, new { type = "user_message", message = "Codex" })]);
        }

        using var monitor = Monitor(new ManualClock(Now),
            new AntigravityTranscriptReader(AntigravityRoot), new CodexRolloutReader(CodexRoot));
        monitor.Refresh();
        Assert.Equal(new[] { "codex-31", "codex-90", "codex-180" },
            monitor.GetSnapshot(SessionWindow.Last30Minutes, AiProvider.Codex).Sessions.Select(s => s.Id));
        Assert.Equal(4, monitor.GetSnapshot(SessionWindow.Last2Hours).Sessions.Count);
        Assert.Equal(8, monitor.GetSnapshot(SessionWindow.Last24Hours).Sessions.Count);
    }

    [Fact]
    public async Task WatcherPublishesAppendedTurnsWithoutManualRefresh()
    {
        var path = Transcript("watched");
        Append(path, Agy("USER_INPUT", Now, "Check watcher"));
        using var monitor = Monitor(new ManualClock(Now), new AntigravityTranscriptReader(AntigravityRoot));
        var result = new TaskCompletionSource<SessionMonitorSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        monitor.SnapshotChanged += (_, snapshot) =>
        {
            if (snapshot.Sessions.SingleOrDefault()?.Receipts.SingleOrDefault()?.StepCount == 1)
            {
                result.TrySetResult(snapshot);
            }
        };
        monitor.Start();

        var timer = System.Diagnostics.Stopwatch.StartNew();
        Append(path, Agy("PLANNER_RESPONSE", Now, fresh: 500));
        var updated = await result.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(timer.Elapsed >= TimeSpan.FromMilliseconds(200));
        Assert.False(Assert.Single(updated.Sessions).IsRunning);
    }

    [Fact]
    public async Task WatcherHidesAndRestoresAntigravityChatWhenOnlyItsAnnotationChanges()
    {
        var path = Transcript("archivable");
        Append(path, Agy("USER_INPUT", Now.AddMinutes(-1), "Archive test"),
            Agy("PLANNER_RESPONSE", Now.AddMinutes(-1), fresh: 500));
        var annotation = Path.Combine(AntigravityRoot, "annotations", "archivable.pbtxt");
        Directory.CreateDirectory(Path.GetDirectoryName(annotation)!);
        File.WriteAllText(annotation, """title: "Archive test" """);
        using var monitor = Monitor(new ManualClock(Now), new AntigravityTranscriptReader(AntigravityRoot));
        var updates = System.Threading.Channels.Channel.CreateUnbounded<SessionMonitorSnapshot>();
        monitor.SnapshotChanged += (_, snapshot) => updates.Writer.TryWrite(snapshot);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        monitor.Start();

        Assert.Single(Rows(await updates.Reader.ReadAsync(timeout.Token), SessionWindow.Last30Minutes));
        File.WriteAllText(annotation, """title: "Archived" archived: true""");
        var archived = await ReadUpdate("Archived");
        foreach (var window in Enum.GetValues<SessionWindow>())
        {
            Assert.Empty(Rows(archived, window));
        }
        Assert.Equal(500, Assert.Single(archived.Sessions).Tokens.Fresh);

        File.WriteAllText(annotation, """archived: false title: "Restored" metadata { archived: true }""");
        Assert.Equal("archivable", Assert.Single(Rows(await ReadUpdate("Restored"), SessionWindow.Last30Minutes)).Session.Id);

        static IReadOnlyList<SessionTreeEntry> Rows(SessionMonitorSnapshot snapshot, SessionWindow window) =>
            SessionPopupState.Sessions(snapshot, new(true, false), null, window);

        async Task<SessionMonitorSnapshot> ReadUpdate(string title)
        {
            while (true)
            {
                var snapshot = await updates.Reader.ReadAsync(timeout.Token);
                if (Assert.Single(snapshot.Sessions).Title == title)
                {
                    return snapshot;
                }
            }
        }
    }

    [Fact]
    public void CodexForkedRolloutKeepsOwnIdAndMonitorDeduplicatesSameKey()
    {
        var parent = Rollout("parent");
        var forkedChild = Rollout("child");
        var duplicate = Rollout("duplicate");
        Append(parent,
            Codex(Now, "session_meta", new { id = "parent-id", title = "Parent session" }),
            Event(Now.AddSeconds(1), new { type = "user_message", message = "Parent work" }));
        Append(forkedChild,
            Codex(Now.AddSeconds(2), "session_meta", new { id = "child-id", forked_from_id = "parent-id" }),
            Codex(Now.AddSeconds(2), "session_meta", new { id = "parent-id" }),
            Event(Now.AddSeconds(3), new { type = "user_message", message = "Child subagent work" }));
        Append(duplicate,
            Codex(Now.AddSeconds(4), "session_meta", new { id = "parent-id" }),
            Event(Now.AddSeconds(5), new { type = "user_message", message = "Duplicate file for parent" }));

        using var monitor = Monitor(new ManualClock(Now.AddSeconds(10)), new CodexRolloutReader(CodexRoot));
        var sessions = monitor.Refresh().Sessions;

        Assert.Equal(2, sessions.Count);
        var branch = Assert.Single(sessions, s => s.Id == "child-id");
        Assert.False(branch.Log.IsSubagent);
        Assert.Equal("parent-id", branch.Log.ParentSessionId);
        Assert.Single(sessions, s => s.Id == "parent-id");
    }

    [Fact]
    public void CodexSideConversationDoesNotCountAsActiveUntilRealWorkStarts()
    {
        var parent = Rollout("parent");
        var fork = Rollout("side");
        var old = Now.AddHours(-2);
        Append(parent,
            Codex(old, "session_meta", new { id = "parent-id" }),
            Event(old, new { type = "user_message", message = "Original prompt" }),
            Event(old.AddSeconds(1), new { type = "task_complete" }));
        Append(fork,
            Codex(Now, "session_meta", new { id = "side-id", forked_from_id = "parent-id" }),
            Event(Now, new
            {
                type = "thread_settings_applied",
                thread_settings = new { model = "gpt-6.2-astra", reasoning_effort = "medium" }
            }),
            UserItem(Now, "<turn_aborted>\nThe previous turn was interrupted.\n</turn_aborted>"),
            Event(Now, new { type = "turn_aborted" }),
            UserItem(Now, "Side conversation boundary.\n\nEverything before this boundary is inherited history from the parent thread."));

        var reader = new CodexRolloutReader(CodexRoot);
        using var monitor = Monitor(new ManualClock(Now.AddSeconds(5)), reader);
        var idle = Assert.Single(reader.ReadSessions(), log => log.Id == "side-id");
        Assert.Equal(default, idle.LastActivityUtc);
        Assert.Equal(SessionRunState.Idle, idle.RunState);
        Assert.Empty(idle.Prompts);
        Assert.Equal("gpt-6.2-astra", idle.CurrentModel);
        Assert.Equal("medium", idle.CurrentEffort);
        Assert.Empty(Rows(monitor.Refresh()));

        var start = Now.AddSeconds(1);
        Append(fork,
            Event(start, new { type = "task_started" }),
            Codex(start, "turn_context", new { model = "gpt-6.2-sol", effort = "high" }),
            UserItem(start, "A new message"));
        var activeRows = Rows(monitor.Refresh());
        Assert.Equal(new[] { "parent-id", "side-id" }, activeRows.Select(row => row.Session.Id));
        var active = activeRows[1].Session;
        Assert.True(active.IsRunning);
        Assert.Equal("gpt-6.2-sol", active.Log.CurrentModel);
        Assert.Equal("high", active.Log.CurrentEffort);
        Assert.Equal("A new message", Assert.Single(active.Log.Prompts).Text);

        Append(fork, Event(start.AddSeconds(1), new { type = "turn_aborted" }));
        Assert.False(Rows(monitor.Refresh())[1].Session.IsRunning);

        static IReadOnlyList<SessionTreeEntry> Rows(SessionMonitorSnapshot snapshot) =>
            SessionPopupState.Sessions(snapshot, new(false, true), null, SessionWindow.Last30Minutes);

        static string UserItem(DateTimeOffset time, string text) => Codex(time, "response_item",
            new { type = "message", role = "user", content = new[] { new { text } } });
    }

    [Fact]
    public void CodexMarksExecAndSubagentRolloutsAsNonInteractive()
    {
        var execRollout = Rollout("exec-worker");
        var subagentRollout = Rollout("subagent-worker");
        var desktopSubagentRollout = Rollout("desktop-subagent-worker");
        var interactiveRollout = Rollout("interactive-cli");
        Append(execRollout,
            Codex(Now, "session_meta", new { id = "exec-id", source = "exec", originator = "codex_exec" }),
            Event(Now.AddSeconds(1), new { type = "user_message", message = "Run worker" }));
        Append(subagentRollout,
            Codex(Now, "session_meta", new { id = "sub-id", source = new { subagent = new
            {
                thread_spawn = new { parent_thread_id = "cli-id", agent_nickname = "Reviewer" }
            } } }),
            Codex(Now, "session_meta", new { id = "cli-id", source = "cli", title = "Parent chat" }),
            Event(Now.AddSeconds(1), new { type = "user_message", message = "Subagent slice" }));
        Append(desktopSubagentRollout,
            Codex(Now, "session_meta", new { id = "desktop-sub-id", thread_source = "subagent", parent_thread_id = "sub-id" }),
            Event(Now.AddSeconds(1), new { type = "user_message", message = "Desktop subagent slice" }));
        Append(interactiveRollout,
            Codex(Now, "session_meta", new { id = "cli-id", source = "cli", originator = "codex_cli_rs" }),
            Event(Now.AddSeconds(1), new { type = "user_message", message = "Interactive chat" }));

        var logs = new CodexRolloutReader(CodexRoot).ReadSessions();
        Assert.True(Assert.Single(logs, l => l.Id == "exec-id").IsNonInteractive);
        Assert.False(Assert.Single(logs, l => l.Id == "exec-id").IsSubagent);
        var worker = Assert.Single(logs, l => l.Id == "sub-id");
        Assert.True(worker.IsNonInteractive);
        Assert.True(worker.IsSubagent);
        Assert.Equal("Reviewer", worker.Title);
        Assert.Equal("cli-id", worker.ParentSessionId);
        var nested = Assert.Single(logs, l => l.Id == "desktop-sub-id");
        Assert.True(nested.IsSubagent);
        Assert.Equal("sub-id", nested.ParentSessionId);
        Assert.False(Assert.Single(logs, l => l.Id == "cli-id").IsNonInteractive);
    }

    [Fact]
    public void AntigravityLinksSubagentsToParentAndUsesRoleOrPromptTitle()
    {
        const string parentId = "3013bc5e-d326-4754-b85b-4d5121accfff";
        const string childOneId = "a9c6d218-43f3-4dc4-9496-c1bd632a42b4";
        const string childTwoId = "f221a3ce-bc07-405b-8554-7a27fbc7469d";
        const string orphanChildId = "263b4369-512b-49ef-8dad-4ac0c41a945a";

        var parentTranscript = Transcript(parentId);
        var childOneTranscript = Transcript(childOneId);
        var childTwoTranscript = Transcript(childTwoId);
        var orphanTranscript = Transcript(orphanChildId);
        File.WriteAllText(MakePath(AntigravityRoot, "annotations", parentId + ".pbtxt"), "title: \"Start Performing Backlog Tasks\"\n");

        Append(parentTranscript,
            Agy("USER_INPUT", Now, "<USER_REQUEST>\nRun backlog\n</USER_REQUEST>"),
            Agy("PLANNER_RESPONSE", Now.AddSeconds(1), model: "gemini-4-neon-medium", fresh: 200, output: 50, calls:
            [
                new
                {
                    name = "invoke_subagent",
                    args = new
                    {
                        Role = "\"B-01 Cursor Trail Worker\"",
                        TypeName = "\"self\"",
                        Prompt = "\"Implement B-01 cursor trail in ScrabbleBoardView.\""
                    }
                },
                new
                {
                    name = "invoke_subagent",
                    args = new
                    {
                        Role = "\"Sunny Beach Backdrop Artist\"",
                        TypeName = "\"image-generator\"",
                        Prompt = "\"Generate sunny daytime beach backdrop image.\""
                    }
                }
            ]),
            // Reverse creation order to verify prompt-based matching beats positional order.
            Agy("GENERIC", Now.AddSeconds(2), $"Created the following subagent:\n{{\n  \"conversationId\":  \"{childTwoId}\"\n}}"),
            Agy("GENERIC", Now.AddSeconds(3), $"Created the following subagent:\n{{\n  \"conversationId\":  \"{childOneId}\"\n}}"),
            Agy("SYSTEM_MESSAGE", Now.AddSeconds(10),
                $"<SYSTEM_MESSAGE>\n[Message] timestamp=2026-11-27T12:00:10Z sender={childOneId} priority=MESSAGE_PRIORITY_HIGH content=STATUS: DONE\n</SYSTEM_MESSAGE>"));

        Append(childOneTranscript,
            Agy("SYSTEM_MESSAGE", Now.AddSeconds(3), "<SYSTEM_MESSAGE>\nSessionStart hook reminder\n</SYSTEM_MESSAGE>"),
            Agy("SYSTEM_MESSAGE", Now.AddSeconds(4),
                $"<SYSTEM_MESSAGE>\n[Message] timestamp=2026-11-27T12:00:04Z sender={parentId} priority=MESSAGE_PRIORITY_HIGH content=Implement B-01 cursor trail in ScrabbleBoardView.\n</SYSTEM_MESSAGE>"),
            Agy("PLANNER_RESPONSE", Now.AddSeconds(5), model: "gemini-4-neon-medium", fresh: 100, output: 30),
            Agy("SYSTEM_MESSAGE", Now.AddSeconds(6),
                $"<SYSTEM_MESSAGE>\n[Message] timestamp=2026-11-27T12:00:06Z sender={childOneId}/task-18 priority=MESSAGE_PRIORITY_HIGH content=Task finished\n</SYSTEM_MESSAGE>"));

        Append(childTwoTranscript,
            Agy("SYSTEM_MESSAGE", Now.AddSeconds(4),
                $"<SYSTEM_MESSAGE>\n[Message] timestamp=2026-11-27T12:00:04Z sender={parentId} priority=MESSAGE_PRIORITY_HIGH content=Generate sunny daytime beach backdrop image.\n</SYSTEM_MESSAGE>"),
            Agy("PLANNER_RESPONSE", Now.AddSeconds(5), model: "gemini-4-neon-medium", fresh: 100, output: 30));

        Append(orphanTranscript,
            Agy("SYSTEM_MESSAGE", Now.AddSeconds(4),
                "<SYSTEM_MESSAGE>\n[Message] timestamp=2026-11-27T12:00:04Z sender=missing-parent-id priority=MESSAGE_PRIORITY_HIGH content=Read-only audit of repository layout\n</SYSTEM_MESSAGE>"),
            Agy("PLANNER_RESPONSE", Now.AddSeconds(5), model: "gemini-4-neon-medium", fresh: 100, output: 30));

        var logs = new AntigravityTranscriptReader(AntigravityRoot).ReadSessions();

        var parent = Assert.Single(logs, l => l.Id == parentId);
        Assert.False(parent.IsSubagent);
        Assert.False(parent.IsNonInteractive);
        Assert.Null(parent.ParentSessionId);
        Assert.Equal("Start Performing Backlog Tasks", parent.Title);

        var childOne = Assert.Single(logs, l => l.Id == childOneId);
        Assert.True(childOne.IsSubagent);
        Assert.True(childOne.IsNonInteractive);
        Assert.Equal(parentId, childOne.ParentSessionId);
        Assert.Equal("B-01 Cursor Trail Worker", childOne.Title);
        Assert.Equal("Implement B-01 cursor trail in ScrabbleBoardView.", Assert.Single(childOne.Prompts).Text);

        var childTwo = Assert.Single(logs, l => l.Id == childTwoId);
        Assert.True(childTwo.IsSubagent);
        Assert.True(childTwo.IsNonInteractive);
        Assert.Equal(parentId, childTwo.ParentSessionId);
        Assert.Equal("Sunny Beach Backdrop Artist", childTwo.Title);

        var orphan = Assert.Single(logs, l => l.Id == orphanChildId);
        Assert.True(orphan.IsSubagent);
        Assert.True(orphan.IsNonInteractive);
        Assert.Equal("missing-parent-id", orphan.ParentSessionId);
        Assert.Equal("Read-only audit of repository layout", orphan.Title);
    }

    private SessionMonitorService Monitor(ManualClock clock, params ISessionTelemetrySource[] sources) =>
        new(sources, History, clock);

    private string Transcript(string name) => MakePath(AntigravityRoot, "brain", name, ".system_generated", "logs", "transcript.jsonl");
    [Fact]
    public void AntigravitySideChatLinksToParentFromConversationDbAndNestsAsFork()
    {
        var parentId = "af6617d9-f224-4bbc-980a-d9d0305dfec3";
        var sideChatId = "368ee911-9112-4346-b384-a6b376c1fc64";
        var selfRefId = "c1c08d00-f9ee-4422-b63a-b87a96bc4490";

        Append(Transcript(parentId),
            Agy("USER_INPUT", Now.AddMinutes(-25), "<USER_REQUEST>\nPlan B-09\n</USER_REQUEST>"),
            Agy("PLANNER_RESPONSE", Now.AddMinutes(-25), fresh: 2000, cache: 120000, output: 1000, model: "gemini-4-carbon-medium"));
        Append(Transcript(sideChatId),
            Agy("USER_INPUT", Now.AddMinutes(-1), "<USER_REQUEST>\n@[Quote] Explain GPU worker\n</USER_REQUEST>"),
            Agy("PLANNER_RESPONSE", Now.AddMinutes(-1), fresh: 138000, cache: 0, output: 1400, model: "gemini-4-neon-medium"));
        Append(Transcript(selfRefId),
            Agy("USER_INPUT", Now.AddMinutes(-2), "<USER_REQUEST>\nNormal chat\n</USER_REQUEST>"),
            Agy("PLANNER_RESPONSE", Now.AddMinutes(-2), fresh: 500, output: 200));

        WriteConversationDb(sideChatId, BuildParentRefProtobuf("1908cf18-14dd-4842-a8f6-15e46c6518e5", 48, parentId));
        WriteConversationDb(selfRefId, BuildParentRefProtobuf("00f90f75-9f9a-496c-bf13-10bea1604d6f", 0, selfRefId));

        using var monitor = Monitor(new ManualClock(Now), new AntigravityTranscriptReader(AntigravityRoot));
        var snapshot = monitor.Refresh();

        var sideChat = Assert.Single(snapshot.Sessions, s => s.Id == sideChatId);
        Assert.False(sideChat.Log.IsSubagent);
        Assert.False(sideChat.Log.IsNonInteractive);
        Assert.Equal(parentId, sideChat.Log.ParentSessionId);

        var selfRef = Assert.Single(snapshot.Sessions, s => s.Id == selfRefId);
        Assert.Null(selfRef.Log.ParentSessionId);

        var tree = SessionPopupState.Sessions(snapshot, new(true, false), null, SessionWindow.Last15Minutes);
        var parentRow = Assert.Single(tree, row => row.Session.Id == parentId);
        var sideRow = Assert.Single(tree, row => row.Session.Id == sideChatId);
        Assert.Null(parentRow.Parent);
        Assert.Equal(SessionKey.From(parentRow.Session), sideRow.Parent);
    }

    [Fact]
    public void AntigravityConversationDbReaderHandlesProtobufEdgeCases()
    {
        var valid = BuildParentRefProtobuf("1908cf18-14dd-4842-a8f6-15e46c6518e5", 48, "af6617d9-f224-4bbc-980a-d9d0305dfec3");
        Assert.Equal("af6617d9-f224-4bbc-980a-d9d0305dfec3", AntigravityConversationDbReader.TryParseParentCascadeId(valid));
        Assert.Null(AntigravityConversationDbReader.TryParseParentCascadeId([]));
        Assert.Null(AntigravityConversationDbReader.TryParseParentCascadeId([0xFF, 0xFF]));
    }

    [Fact]
    public void AntigravitySideQuestionsInheritParentArchiveStatusAndTitles()
    {
        const string parentId = "11bbf443-b631-4449-bf93-aefa6d15c7b3";
        const string untitledSideId = "11901362-c154-4ec9-97a6-15e7bac6b9e1";
        const string titledSideId = "22901362-c154-4ec9-97a6-15e7bac6b9e2";

        Append(Transcript(parentId),
            Agy("USER_INPUT", Now.AddMinutes(-5), "Main chat prompt"),
            Agy("PLANNER_RESPONSE", Now.AddMinutes(-4), "Main reply", "gemini-4-neon-medium", 500, 0, 100));
        Append(Transcript(untitledSideId),
            Agy("USER_INPUT", Now.AddMinutes(-2), "Raw side question prompt"),
            Agy("PLANNER_RESPONSE", Now.AddMinutes(-1), "Side reply", "gemini-4-neon-medium", 300, 0, 80));
        Append(Transcript(titledSideId),
            Agy("USER_INPUT", Now.AddMinutes(-2), "Another side prompt"),
            Agy("PLANNER_RESPONSE", Now.AddMinutes(-1), "Another reply", "gemini-4-neon-medium", 300, 0, 80));

        var parentAnnotation = MakePath(AntigravityRoot, "annotations", parentId + ".pbtxt");
        File.WriteAllText(parentAnnotation, $$"""
            title:"Managing Side Chats and Models"
            side_question_cascade_ids:"{{untitledSideId}}"
            side_question_cascade_ids:"{{titledSideId}}"
            side_question_titles:{key:"{{untitledSideId}}" value:"AI Mention Chat References Explained"}
            side_question_titles:{key:"{{titledSideId}}" value:"Ignored Parent Side Title"}
            plan_execute:true
            """);
        File.WriteAllText(MakePath(AntigravityRoot, "annotations", untitledSideId + ".pbtxt"), "plan_execute:true");
        File.WriteAllText(MakePath(AntigravityRoot, "annotations", titledSideId + ".pbtxt"), "title:\"Custom Side Title\" plan_execute:true");

        using var monitor = Monitor(new ManualClock(Now), new AntigravityTranscriptReader(AntigravityRoot));
        var active = monitor.Refresh();

        var untitledSide = Assert.Single(active.Sessions, s => s.Id == untitledSideId);
        Assert.Equal("AI Mention Chat References Explained", untitledSide.Title);
        Assert.Equal(parentId, untitledSide.Log.ParentSessionId);
        Assert.False(untitledSide.Log.IsArchived);

        var titledSide = Assert.Single(active.Sessions, s => s.Id == titledSideId);
        Assert.Equal("Custom Side Title", titledSide.Title);
        Assert.Equal(parentId, titledSide.Log.ParentSessionId);
        Assert.False(titledSide.Log.IsArchived);

        var activeTree = SessionPopupState.Sessions(active, new(true, false), null, SessionWindow.Last15Minutes);
        var parentRow = Assert.Single(activeTree, row => row.Session.Id == parentId);
        Assert.Equal(SessionKey.From(parentRow.Session), Assert.Single(activeTree, row => row.Session.Id == untitledSideId).Parent);
        Assert.Equal(SessionKey.From(parentRow.Session), Assert.Single(activeTree, row => row.Session.Id == titledSideId).Parent);

        File.WriteAllText(parentAnnotation, $$"""
            title:"Managing Side Chats and Models"
            archived:true
            side_question_cascade_ids:"{{untitledSideId}}"
            side_question_cascade_ids:"{{titledSideId}}"
            side_question_titles:{key:"{{untitledSideId}}" value:"AI Mention Chat References Explained"}
            plan_execute:true
            """);

        var archived = monitor.Refresh();
        Assert.True(Assert.Single(archived.Sessions, s => s.Id == parentId).Log.IsArchived);
        Assert.True(Assert.Single(archived.Sessions, s => s.Id == untitledSideId).Log.IsArchived);
        Assert.True(Assert.Single(archived.Sessions, s => s.Id == titledSideId).Log.IsArchived);
        Assert.Empty(SessionPopupState.Sessions(archived, new(true, false), null, SessionWindow.Last15Minutes));
    }

    [Fact]
    public void AntigravitySideQuestionInheritsArchiveEvenWhenParentTranscriptIsMissing()
    {
        const string parentId = "33bbf443-b631-4449-bf93-aefa6d15c7b3";
        const string sideId = "44901362-c154-4ec9-97a6-15e7bac6b9e4";

        Append(Transcript(sideId),
            Agy("USER_INPUT", Now.AddMinutes(-2), "Orphan side prompt"),
            Agy("PLANNER_RESPONSE", Now.AddMinutes(-1), "Reply", "gemini-4-neon-medium", 300, 0, 80));
        WriteConversationDb(sideId, BuildParentRefProtobuf("17ab9ab7-389e-4e1a-a4b2-7568b39f1122", 12, parentId));
        File.WriteAllText(MakePath(AntigravityRoot, "annotations", parentId + ".pbtxt"), $$"""
            title:"Archived Parent Without Transcript"
            archived:true
            side_question_cascade_ids:"{{sideId}}"
            side_question_titles:{key:"{{sideId}}" value:"Side Chat Title From Parent"}
            """);
        File.WriteAllText(MakePath(AntigravityRoot, "annotations", sideId + ".pbtxt"), "plan_execute:true");

        using var monitor = Monitor(new ManualClock(Now), new AntigravityTranscriptReader(AntigravityRoot));
        var snapshot = monitor.Refresh();

        var side = Assert.Single(snapshot.Sessions, s => s.Id == sideId);
        Assert.True(side.Log.IsArchived);
        Assert.Equal("Side Chat Title From Parent", side.Title);
        Assert.Empty(SessionPopupState.Sessions(snapshot, new(true, false), null, SessionWindow.Last15Minutes));
    }

    private void WriteConversationDb(string sessionId, byte[] parentRefBlob)
    {
        const int pageSize = 4096;
        var db = new byte[pageSize * 2];
        System.Text.Encoding.ASCII.GetBytes("SQLite format 3\0").CopyTo(db, 0);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(db.AsSpan(16, 2), pageSize);
        db[18] = 1;
        db[19] = 1;

        // Page 1: sqlite_master leaf table with 1 row pointing parent_references to rootpage 2.
        var masterPayload = BuildSqliteRecord(
            ("table", true), ("parent_references", true), ("parent_references", true), (2, false),
            ("CREATE TABLE parent_references (idx integer, data blob)", true));
        WriteLeafPage(db.AsSpan(0, pageSize), headerOffset: 100, rowId: 1, payload: masterPayload);

        // Page 2: parent_references leaf table with 1 row (idx=0, data=parentRefBlob).
        var refPayload = BuildSqliteRecord((0, false), (parentRefBlob, false));
        WriteLeafPage(db.AsSpan(pageSize, pageSize), headerOffset: 0, rowId: 0, payload: refPayload);

        var path = MakePath(AntigravityRoot, "conversations", sessionId + ".db");
        File.WriteAllBytes(path, db);
    }

    private static void WriteLeafPage(Span<byte> page, int headerOffset, int rowId, byte[] payload)
    {
        var cell = new List<byte>();
        WriteSqliteVarint(cell, payload.Length);
        WriteSqliteVarint(cell, rowId);
        cell.AddRange(payload);

        var cellOffset = page.Length - cell.Count;
        cell.CopyTo(page[cellOffset..]);

        page[headerOffset] = 0x0D; // leaf table B-tree page
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(page.Slice(headerOffset + 3, 2), 1);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(page.Slice(headerOffset + 5, 2), (ushort)cellOffset);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(page.Slice(headerOffset + 8, 2), (ushort)cellOffset);
    }

    private static byte[] BuildSqliteRecord(params (object Value, bool IsText)[] columns)
    {
        var serials = new List<byte>();
        var body = new List<byte>();
        foreach (var (value, isText) in columns)
        {
            switch (value)
            {
                case string text when isText:
                    var textBytes = System.Text.Encoding.UTF8.GetBytes(text);
                    WriteSqliteVarint(serials, textBytes.Length * 2 + 13);
                    body.AddRange(textBytes);
                    break;
                case byte[] blob:
                    WriteSqliteVarint(serials, blob.Length * 2 + 12);
                    body.AddRange(blob);
                    break;
                case int intVal:
                    WriteSqliteVarint(serials, 1);
                    body.Add((byte)intVal);
                    break;
            }
        }

        var headerSize = 1 + serials.Count;
        var record = new List<byte>(headerSize + body.Count);
        WriteSqliteVarint(record, headerSize);
        record.AddRange(serials);
        record.AddRange(body);
        return [.. record];
    }

    private static void WriteSqliteVarint(List<byte> output, int value)
    {
        if (value < 0x80)
        {
            output.Add((byte)value);
            return;
        }

        output.Add((byte)(((value >> 7) & 0x7F) | 0x80));
        output.Add((byte)(value & 0x7F));
    }

    private static byte[] BuildParentRefProtobuf(string parentTrajectoryId, int stepIndex, string parentCascadeId)
    {
        var bytes = new List<byte>();
        var trajBytes = System.Text.Encoding.UTF8.GetBytes(parentTrajectoryId);
        bytes.Add(0x0A); // field 1, length-delimited
        bytes.Add((byte)trajBytes.Length);
        bytes.AddRange(trajBytes);
        bytes.Add(0x10); // field 2, varint
        bytes.Add((byte)stepIndex);
        bytes.Add(0x18); // field 3, varint
        bytes.Add(0x04);
        var cascadeBytes = System.Text.Encoding.UTF8.GetBytes(parentCascadeId);
        bytes.Add(0x32); // field 6, length-delimited
        bytes.Add((byte)cascadeBytes.Length);
        bytes.AddRange(cascadeBytes);
        return [.. bytes];
    }

    private string Rollout(string name) => MakePath(CodexRoot, "sessions", "2026", "11", "27", $"rollout-{name}.jsonl");

    private static string MakePath(params string[] segments)
    {
        var path = Path.Combine(segments);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }

    private static void Append(string path, params string[] records) => File.AppendAllLines(path, records);

    private static string Agy(string type, DateTimeOffset time, string? content = null, string? model = null,
        long fresh = 0, long cache = 0, long output = 0, object[]? calls = null) =>
        JsonSerializer.Serialize(new { type, created_at = time, content, model, input_tokens = fresh,
            cache_read_tokens = cache, output_tokens = output, tool_calls = calls });

    private static string Codex(DateTimeOffset timestamp, string type, object payload) => JsonSerializer.Serialize(new { timestamp, type, payload });
    private static string Event(DateTimeOffset timestamp, object payload) => Codex(timestamp, "event_msg", payload);
    private static string TokenCount(DateTimeOffset timestamp, long total, long input, long cache, long output, long reasoning,
        double fiveHour, double weekly) => Event(timestamp, new
    {
        type = "token_count",
        info = new
        {
            total_token_usage = new { total_tokens = total },
            last_token_usage = new { input_tokens = input, cached_input_tokens = cache, output_tokens = output, reasoning_output_tokens = reasoning }
        },
        rate_limits = new
        {
            primary = new { used_percent = fiveHour, window_minutes = 300 },
            secondary = new { used_percent = weekly, window_minutes = 10080 }
        }
    });

    [Fact]
    public void ToolPreviewRecognizesCommandWrappersAndSuppressesSensitiveArguments()
    {
        var shell = SessionToolPreview.Create(Now, "exec", """await tools.exec_command({cmd:"Get-Process; adb devices"})""");
        Assert.Equal("exec · PowerShell · ADB", shell.Detail);
        Assert.Equal("Get-Process; adb devices", shell.Preview);
        var wrapped = SessionToolPreview.Create(Now, "exec", """await eval(load('p'))(`Get-Content README.md; git status`)""");
        Assert.Equal("exec · PowerShell · git", wrapped.Detail);
        Assert.Equal("exec · write_stdin", SessionToolPreview.Create(Now, "exec", "await tools.write_stdin({})").Detail);
        var hidden = SessionToolPreview.Create(Now, "exec_command", "adb shell login --password example");
        Assert.Null(hidden.Preview);
        Assert.DoesNotContain("example", hidden.Detail);
    }

    [Fact]
    public void AntigravityRestoresLateFullAnswerAndReadsPublicTaskUpdates()
    {
        var path = Transcript("chat");
        var answer = new { type = "PLANNER_RESPONSE", step_index = 3, created_at = Now, content = "Partial",
            truncated_fields = new[] { "content" } };
        Append(path, Agy("USER_INPUT", Now, "Review"),
            Agy("PLANNER_RESPONSE", Now, "Checking", "gemini", calls: [
                new { name = "update_focus", args = new { focus = JsonSerializer.Serialize("Testing") } },
                new { name = "update_steps", args = new { steps = JsonSerializer.Serialize(new[] { new { title = "Build", status = "done" } }) } }]),
            JsonSerializer.Serialize(answer));
        var reader = new AntigravityTranscriptReader(AntigravityRoot);
        var first = Assert.Single(reader.ReadSessions());
        Assert.Contains(first.Activity, a => a.Kind == ActivityKind.Plan && a.Detail!.Contains("Build"));
        Assert.Equal(new[] { "Partial", "Testing", "Checking", "Review" }, first.Activity.Where(a => a.IsChat).Select(a => a.Detail));
        var full = new string('a', 4500) + "\nComplete";
        Append(Path.Combine(Path.GetDirectoryName(path)!, "transcript_full.jsonl"),
            JsonSerializer.Serialize(answer with { content = full, truncated_fields = Array.Empty<string>() }));
        var updated = Assert.Single(reader.ReadSessions());
        Assert.Equal(full, Assert.Single(updated.Activity, a => a.Kind == ActivityKind.Answer).Detail);
        Assert.Equal(first.Turns, updated.Turns);
    }

    [Fact]
    public void CodexKeepsMultilineChatAcrossLongToolRunsWithoutMirroredReplies()
    {
        var path = Rollout("messages");
        var prompt = new string('p', 160);
        Append(path, Event(Now, new { type = "user_message", message = prompt }),
            Event(Now, new { type = "agent_message", message = "Progress" }),
            Codex(Now, "response_item", new { type = "message", role = "assistant",
                content = new[] { new { type = "output_text", text = "Progress" }, new { type = "reasoning", text = "private" } } }));
        Append(path, Enumerable.Repeat(Codex(Now, "response_item", new { type = "reasoning" }), 125).ToArray());
        Append(path, Event(Now, new { type = "task_complete", last_agent_message = "Tests\npassed" }));
        var log = Assert.Single(new CodexRolloutReader(CodexRoot).ReadSessions());
        Assert.Equal(new[] { "Tests\npassed", "Progress", prompt }, log.Activity.Where(a => a.IsChat).Select(a => a.Detail));
    }

    [Fact]
    public void ActivityReadsPublicProgressAndKeepsReasoningAndToolPayloadsOut()
    {
        Append(Rollout("activity"),
            Event(Now, new { type = "user_message", message = "Check" }),
            Codex(Now, "response_item", new { type = "reasoning", summary = "private" }),
            Codex(Now, "response_item", new { type = "message", role = "assistant", phase = "commentary",
                content = new[] { new { type = "output_text", text = "Testing" } } }),
            Codex(Now, "response_item", new { type = "custom_tool_call", name = "exec", call_id = "a", input = "private" }),
            Codex(Now.AddSeconds(1), "response_item", new { type = "custom_tool_call_output", call_id = "a", output = "private" }));
        var log = Assert.Single(new CodexRolloutReader(CodexRoot).ReadSessions());
        Assert.Equal(new[] { ActivityKind.Result, ActivityKind.Tool, ActivityKind.Message, ActivityKind.Thinking, ActivityKind.Prompt },
            log.Activity.Select(item => item.Kind));
        Assert.Equal("Testing", log.Activity[2].Detail);
        Assert.DoesNotContain(log.Activity, item => item.Detail?.Contains("private") == true);
    }

    [Fact]
    public void RefreshKeepsRowsThroughReadGapsAndDatesSnapshotAfterRead()
    {
        var clock = new ManualClock(Now);
        var source = new VariableSource(CodexRoot);
        using var monitor = Monitor(clock, source);
        var log = new SessionTelemetryLog(AiProvider.Codex, "a", "A", null, Now.AddMilliseconds(10),
            SessionRunState.Thinking, [], [], []);
        source.Read = () =>
        {
            clock.Now = log.LastActivityUtc;
            return [log, log with { Id = "b" }];
        };
        var snapshot = monitor.Refresh();
        Assert.Equal(2, SessionPopupState.Sessions(snapshot, new(true, true), null, SessionWindow.Last5Minutes).Count);
        source.Read = () => [log];
        Assert.Equal(2, monitor.Refresh().Sessions.Count);
        source.Read = () => [];
        clock.Now = Now.AddSeconds(3);
        Assert.Equal(2, monitor.Refresh().Sessions.Count);
        source.Read = () => [log with { IsArchived = true }];
        Assert.True(monitor.Refresh().Sessions.Single(s => s.Id == "a").Log.IsArchived);
        clock.Now = Now.AddSeconds(20);
        Assert.Equal("a", Assert.Single(monitor.Refresh().Sessions).Id);
    }

    private sealed class VariableSource(string root) : ISessionTelemetrySource
    {
        public AiProvider Provider => AiProvider.Codex;
        public string WatchRoot => root;
        public Func<IReadOnlyList<SessionTelemetryLog>> Read { get; set; } = () => [];
        public IReadOnlyList<SessionTelemetryLog> ReadSessions() => Read();
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}

