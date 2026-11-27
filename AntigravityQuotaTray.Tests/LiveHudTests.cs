using System.IO;
using System.Windows;
using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;
using AntigravityQuotaTray.UI;
using Xunit;

namespace AntigravityQuotaTray.Tests;

public sealed class LiveHudTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 11, 27, 18, 0, 0, TimeSpan.Zero);

    [Fact]
    public void PriorityPrefersCacheBustOverToolLoopAndReceipt()
    {
        var controller = new LiveHudStateController();
        var turns = new[]
        {
            new SessionTurn(BaseTime.AddMinutes(-2), "gemini-pro", new SessionTokenUsage(90_000, 0, 2_000), PromptIndex: 1, ModelChanged: false),
            new SessionTurn(BaseTime.AddSeconds(-20), "claude-opus", new SessionTokenUsage(95_000, 0, 1_500), PromptIndex: 1, ModelChanged: true)
        };
        var receipt = new UserPromptReceipt(
            new SessionPrompt(1, "Refactor core engine", BaseTime.AddMinutes(-2), BaseTime.AddSeconds(-20)),
            StepCount: 16,
            Tokens: new SessionTokenUsage(185_000, 0, 3_500),
            WeightedTokens: 200_000,
            Cost: new QuotaCost(6.2, 1.1),
            ObservedFiveHour: false,
            ObservedWeekly: false,
            SessionCostShare: 1.0,
            Tags: [PromptCostTag.HeavyPrompt, PromptCostTag.ToolLoop, PromptCostTag.ModelSwitch],
            Delegations: []);
        var session = BuildSession(
            AiProvider.Antigravity, "s-1", "Core refactor", SessionRunState.RunningTools,
            CacheWarmthState.Hot, TimeSpan.FromMinutes(4), 95_000, turns, [receipt], BaseTime.AddSeconds(-20));

        var snapshot = BuildSnapshot(BaseTime, session);
        Assert.True(controller.UpdateSnapshot(snapshot));
        Assert.NotNull(controller.ActiveNotification);
        Assert.Equal(LiveHudKind.CacheBust, controller.ActiveNotification!.Kind);
        Assert.Equal("hud-cache-bust.png", controller.ActiveNotification.AssetFileName);
    }

    [Fact]
    public void CacheTtlTransitionsHotToCoolingToColdOnTick()
    {
        var controller = new LiveHudStateController();
        var activity = BaseTime;
        var session = BuildSession(
            AiProvider.Codex, "c-1", "Telemetry session", SessionRunState.Idle,
            CacheWarmthState.Hot, TimeSpan.FromMinutes(4), 120_000,
            [new SessionTurn(activity, "gpt-6.2-sol", new SessionTokenUsage(10_000, 110_000, 1_000), PromptIndex: 1)],
            [], activity);

        // Start 1 minute after activity -> Hot (4m remaining)
        Assert.True(controller.UpdateSnapshot(BuildSnapshot(activity.AddMinutes(1), session)));
        Assert.Equal(LiveHudKind.CacheHot, controller.ActiveNotification!.Kind);
        Assert.Equal("hud-cache-fire.png", controller.ActiveNotification.AssetFileName);

        // Tick to 4m20s after activity -> Cooling (40s remaining)
        Assert.True(controller.Tick(activity.AddMinutes(4).AddSeconds(20)));
        Assert.Equal(LiveHudKind.CacheCooling, controller.ActiveNotification!.Kind);
        Assert.Equal("hud-cache-transition.png", controller.ActiveNotification.AssetFileName);

        // Tick to 5m40s after activity -> Cold (0s remaining, past 5.5m CacheLifetime)
        Assert.True(controller.Tick(activity.AddMinutes(5).AddSeconds(40)));
        Assert.Equal(LiveHudKind.CacheCold, controller.ActiveNotification!.Kind);
        Assert.Equal("hud-cache-frost.png", controller.ActiveNotification.AssetFileName);
    }

    [Fact]
    public void StateDrivenDismissalClearsReceiptWhenNewPromptStarts()
    {
        var controller = new LiveHudStateController();
        var receipt = new UserPromptReceipt(
            new SessionPrompt(1, "Heavy refactor", BaseTime.AddMinutes(-3), BaseTime.AddSeconds(-30)),
            StepCount: 5,
            Tokens: new SessionTokenUsage(85_000, 20_000, 4_000),
            WeightedTokens: 103_000,
            Cost: new QuotaCost(4.5, 0.8),
            ObservedFiveHour: false,
            ObservedWeekly: false,
            SessionCostShare: 1.0,
            Tags: [PromptCostTag.HeavyPrompt],
            Delegations: []);
        var idleSession = BuildSession(
            AiProvider.Antigravity, "s-2", "Heavy work", SessionRunState.Idle,
            CacheWarmthState.Hot, TimeSpan.FromMinutes(4.5), 105_000,
            [new SessionTurn(BaseTime.AddSeconds(-30), "gemini-pro", new SessionTokenUsage(85_000, 20_000, 4_000), PromptIndex: 1)],
            [receipt], BaseTime.AddSeconds(-30));

        Assert.True(controller.UpdateSnapshot(BuildSnapshot(BaseTime, idleSession)));
        Assert.Equal(LiveHudKind.HeavyQueryReceipt, controller.ActiveNotification!.Kind);

        // User starts a new prompt -> session enters Thinking state -> old receipt immediately dismissed
        var runningSession = idleSession with
        {
            RunState = SessionRunState.Thinking,
            Log = idleSession.Log with { RunState = SessionRunState.Thinking, LastActivityUtc = BaseTime.AddSeconds(5) }
        };
        Assert.True(controller.UpdateSnapshot(BuildSnapshot(BaseTime.AddSeconds(5), runningSession)));
        Assert.Null(controller.ActiveNotification);
    }

    [Fact]
    public void DismissByPopupOpenOrUserPreventsReShowingSameEvent()
    {
        var controller = new LiveHudStateController();
        var session = BuildSession(
            AiProvider.Codex, "c-2", "Warm thread", SessionRunState.Idle,
            CacheWarmthState.Cooling, TimeSpan.FromSeconds(45), 90_000,
            [new SessionTurn(BaseTime.AddMinutes(-4).AddSeconds(-15), "gpt-6.2-sol", new SessionTokenUsage(5_000, 85_000, 800), PromptIndex: 1)],
            [], BaseTime.AddMinutes(-4).AddSeconds(-15));

        var snapshot = BuildSnapshot(BaseTime, session);
        Assert.True(controller.UpdateSnapshot(snapshot));
        Assert.Equal(LiveHudKind.CacheCooling, controller.ActiveNotification!.Kind);

        Assert.True(controller.NotifySessionPopupOpened());
        Assert.Null(controller.ActiveNotification);

        // Same snapshot should not re-trigger dismissed notification
        Assert.False(controller.UpdateSnapshot(snapshot));
        Assert.Null(controller.ActiveNotification);
    }

    [Fact]
    public void SettingsDisableHudOrCacheTtlCountdown()
    {
        var controller = new LiveHudStateController();
        var session = BuildSession(
            AiProvider.Antigravity, "s-3", "Cache countdown", SessionRunState.Idle,
            CacheWarmthState.Hot, TimeSpan.FromMinutes(4), 95_000,
            [new SessionTurn(BaseTime.AddMinutes(-1), "gemini-pro", new SessionTokenUsage(5_000, 90_000, 500), PromptIndex: 1)],
            [], BaseTime.AddMinutes(-1));

        Assert.True(controller.UpdateSnapshot(BuildSnapshot(BaseTime, session)));
        Assert.Equal(LiveHudKind.CacheHot, controller.ActiveNotification!.Kind);

        Assert.True(controller.UpdateSettings(enabled: true, showCacheTtlCountdown: false, AppLanguage.Pl, BaseTime));
        Assert.Null(controller.ActiveNotification);

        Assert.True(controller.UpdateSettings(enabled: true, showCacheTtlCountdown: true, AppLanguage.Pl, BaseTime));
        Assert.NotNull(controller.ActiveNotification);
        Assert.Contains("Oszczędź", controller.ActiveNotification!.HeadlineMetric);

        Assert.True(controller.UpdateSettings(enabled: false, showCacheTtlCountdown: true, AppLanguage.Pl, BaseTime));
        Assert.Null(controller.ActiveNotification);
    }

    [Fact]
    public void SettingsStorePersistsLiveHudFlags()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aqt-hud-settings-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SettingsStore(dir);
            var settings = new AppSettings
            {
                EnableLiveHudNotifications = false,
                ShowCacheTtlHudCountdown = false
            };
            store.Save(settings);
            var reloaded = store.Load();
            Assert.False(reloaded.EnableLiveHudNotifications);
            Assert.False(reloaded.ShowCacheTtlHudCountdown);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void AllSixHudAssetsLoadAsWpfPackResources()
    {
        RunSta(() =>
        {
            // Ensure Pack URI scheme is registered in test host.
            _ = System.Windows.Application.Current ?? new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };

            var files = new[]
            {
                "hud-cache-fire.png",
                "hud-cache-transition.png",
                "hud-cache-frost.png",
                "hud-cache-bust.png",
                "hud-loop-vortex.png",
                "hud-query-receipt.png"
            };

            foreach (var file in files)
            {
                var img = LiveHudToastWindow.LoadHudAsset(file);
                Assert.NotNull(img);
                Assert.True(img.PixelWidth > 0, $"Asset {file} should have non-zero width.");
                Assert.True(img.PixelHeight > 0, $"Asset {file} should have non-zero height.");
            }
        });
    }

    private static ConversationSession BuildSession(
        AiProvider provider,
        string id,
        string title,
        SessionRunState runState,
        CacheWarmthState warmth,
        TimeSpan? ttl,
        long contextTokens,
        IReadOnlyList<SessionTurn> turns,
        IReadOnlyList<UserPromptReceipt> receipts,
        DateTimeOffset lastActivityUtc)
    {
        var log = new SessionTelemetryLog(
            provider, id, title, turns.LastOrDefault()?.Model ?? "gemini-pro",
            lastActivityUtc, runState, turns, receipts.Select(r => r.Prompt).ToArray(), [])
        {
            LastCacheActivityUtc = lastActivityUtc,
            ContextTokens = contextTokens
        };
        return new ConversationSession(
            log, runState, warmth, ttl, contextTokens,
            turns.Aggregate(default(SessionTokenUsage), (acc, t) => acc + t.Tokens),
            100_000, new QuotaCost(2.5, 0.5), receipts, []);
    }

    private static SessionMonitorSnapshot BuildSnapshot(DateTimeOffset nowUtc, params ConversationSession[] sessions) =>
        new(nowUtc, sessions, new Dictionary<AiProvider, QuotaCapacityEstimate>
        {
            [AiProvider.Antigravity] = QuotaCapacityCalibrator.StartingPool(AiProvider.Antigravity),
            [AiProvider.Codex] = QuotaCapacityCalibrator.StartingPool(AiProvider.Codex)
        });

    private static void RunSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            throw new AggregateException(failure);
        }
    }
}
