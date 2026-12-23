using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;
using AntigravityQuotaTray.Tray;
using AntigravityQuotaTray.UI;
using Xunit;
using Drawing = System.Drawing;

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

        Assert.True(controller.Tick(activity.AddMinutes(3)));
        Assert.Equal(CacheWarmthState.Warm, controller.ActiveNotification!.Warmth);
        Assert.Equal(TimeSpan.FromMinutes(1), controller.ActiveNotification.CacheTtl);
        Assert.Equal(1d, controller.ActiveNotification.CacheTtlFraction);

        // Tick to 4m20s after activity -> Cooling (70s remaining)
        Assert.True(controller.Tick(activity.AddMinutes(4).AddSeconds(20)));
        Assert.Equal(LiveHudKind.CacheCooling, controller.ActiveNotification!.Kind);
        Assert.Equal("hud-cache-transition.png", controller.ActiveNotification.AssetFileName);

        // Tick to 5m40s after activity -> Cold (0s remaining, past 5.5m CacheLifetime)
        Assert.True(controller.Tick(activity.AddMinutes(5).AddSeconds(40)));
        Assert.Equal(LiveHudKind.CacheCold, controller.ActiveNotification!.Kind);
        Assert.Equal("hud-cache-frost.png", controller.ActiveNotification.AssetFileName);
    }

    [Theory]
    [InlineData(CacheWarmthState.Hot)]
    [InlineData(CacheWarmthState.Cooling)]
    [InlineData(CacheWarmthState.Cold)]
    public void SubagentCacheAlertsDoNotDisplaceInteractiveAlerts(CacheWarmthState warmth)
    {
        var worker = BuildSession(AiProvider.Codex, "worker", "Background work", SessionRunState.Idle,
            warmth, warmth == CacheWarmthState.Cold ? TimeSpan.Zero : TimeSpan.FromSeconds(50),
            110_000, [], [], BaseTime.AddMinutes(-6));
        worker = worker with { Log = worker.Log with { IsSubagent = true } };
        var root = BuildSession(AiProvider.Codex, "root", "Interactive chat", SessionRunState.Idle,
            CacheWarmthState.Hot, TimeSpan.FromMinutes(3), 90_000, [], [], BaseTime.AddMinutes(-2));
        var controller = new LiveHudStateController();

        Assert.False(controller.UpdateSnapshot(BuildSnapshot(BaseTime, worker)));
        Assert.True(controller.UpdateSnapshot(BuildSnapshot(BaseTime, worker, root)));
        Assert.Equal(root.Id, controller.ActiveNotification?.SessionId);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(1, true)]
    [InlineData(9, false)]
    public void ColdCacheAlertRequiresARecentExpiryFromKnownCacheActivity(int? cacheAgeMinutes, bool invalidated)
    {
        var session = BuildSession(AiProvider.Codex, "root", "Interactive chat", SessionRunState.Idle,
            CacheWarmthState.Cold, TimeSpan.Zero, 90_000, [], [], BaseTime.AddSeconds(-10));
        session = session with
        {
            Log = session.Log with
            {
                LastCacheActivityUtc = cacheAgeMinutes is { } age ? BaseTime.AddMinutes(-age) : null,
                CacheInvalidated = invalidated
            }
        };

        var controller = new LiveHudStateController();
        Assert.False(controller.UpdateSnapshot(BuildSnapshot(BaseTime, session)));
    }

    [Fact]
    public void BackgroundWorkOnlyShowsAReceiptAfterSignificantQuotaUseAndCompletion()
    {
        var controller = new LiveHudStateController();
        controller.UpdateSettings(new AppSettings { HeavyPromptHudPercent = 10 });
        var session = BuildToolLoopSession() with { ContextTokens = 110_000, CacheTtl = TimeSpan.FromMinutes(4) };
        var bust = session.Turns[0] with { ModelChanged = true };
        session = session with
        {
            Log = session.Log with { IsNonInteractive = true, IsSubagent = true, Turns = [bust] }
        };
        Assert.False(controller.UpdateSnapshot(BuildSnapshot(BaseTime, session)));

        var receipt = session.Receipts[0] with
        {
            Prompt = session.Receipts[0].Prompt with { CompletedUtc = BaseTime.AddSeconds(1) },
            Tags = [PromptCostTag.HeavyContext]
        };
        session = session with { RunState = SessionRunState.Idle, Receipts = [receipt] };
        Assert.False(controller.UpdateSnapshot(BuildSnapshot(BaseTime.AddSeconds(1), session)));

        session = session with { Receipts = [receipt with { Cost = new QuotaCost(0, 3.2) }] };
        Assert.True(controller.UpdateSnapshot(BuildSnapshot(BaseTime.AddSeconds(2), session)));
        var notification = Assert.IsType<LiveHudNotification>(controller.ActiveNotification);
        Assert.Equal("Background task cost", notification.Title);
        Assert.Equal("3.2% of weekly quota", notification.HeadlineMetric);
        Assert.Equal("Session logs", notification.SessionTitle);
        Assert.Equal("Click the card to inspect usage details.", notification.Advice);
        Assert.Null(notification.CacheTtl);
        Assert.False(notification.IsCacheCountdown);
    }

    [Fact]
    public void LongPromptAlertRequiresToolsFromTheActivePrompt()
    {
        var controller = new LiveHudStateController();
        var session = BuildToolLoopSession();
        Assert.True(controller.UpdateSnapshot(BuildSnapshot(BaseTime, session)));
        Assert.Equal(LiveHudKind.ToolLoop, controller.ActiveNotification?.Kind);

        var unfinished = session.Receipts[0];
        var completed = unfinished with { Prompt = unfinished.Prompt with { CompletedUtc = BaseTime } };
        Assert.True(controller.UpdateSnapshot(BuildSnapshot(BaseTime, session with { Receipts = [completed] })));
        Assert.Null(controller.ActiveNotification);

        var toolFromOlderPrompt = session.Turns[0] with { PromptIndex = 0 };
        session = session with { Log = session.Log with { Turns = [toolFromOlderPrompt] } };
        Assert.False(controller.UpdateSnapshot(BuildSnapshot(BaseTime, session)));
    }

    [Fact]
    public void CodexHudUsesTheReportedWindowAndShowsTheSessionTotalSeparately()
    {
        var controller = new LiveHudStateController();
        controller.UpdateSettings(new AppSettings { Language = AppLanguage.Pl });
        var session = BuildToolLoopSession();
        var receipt = session.Receipts[0] with { Cost = new QuotaCost(0.5, 0.004) };
        session = session with { Cost = new QuotaCost(2.5, 24), Receipts = [receipt] };
        var fiveHour = new QuotaBucket("Codex", "subscription", "5h", 0.5, 50, QuotaStatus.Ok, BaseTime.AddHours(1));
        var quota = new QuotaSnapshot(BaseTime, null, null, null, null, null, false, null) { Codex5h = fiveHour };
        var providers = new ProviderAvailability(true, true);

        controller.UpdateProviders(providers, quota);
        Assert.True(controller.UpdateSnapshot(BuildSnapshot(BaseTime, session)));
        var initial = Assert.IsType<LiveHudNotification>(controller.ActiveNotification);
        Assert.Equal("0,5% limitu 5h", initial.HeadlineMetric);

        var weeklyOnly = quota with
        {
            Codex5h = null,
            CodexWeekly = fiveHour with { Window = "weekly", ResetUtc = BaseTime.AddDays(1) }
        };
        Assert.True(controller.UpdateProviders(providers, weeklyOnly));
        var weekly = Assert.IsType<LiveHudNotification>(controller.ActiveNotification);
        Assert.Equal(initial.EventKey, weekly.EventKey);
        Assert.Equal("<0,01% limitu tygodniowego", weekly.HeadlineMetric);
        Assert.Contains("Sesja łącznie: 24% limitu tygodniowego", weekly.Explanation);

        session = session with { Receipts = [receipt with { Cost = default, QuotaWeights = new(0, 0) }] };
        controller.UpdateSnapshot(BuildSnapshot(BaseTime, session));
        var unaccounted = Assert.IsType<LiveHudNotification>(controller.ActiveNotification);
        Assert.Equal("Brak rozliczenia zapytania", unaccounted.HeadlineMetric);
        Assert.Contains("Sesja łącznie: 24% limitu tygodniowego", unaccounted.Explanation);
    }

    [Fact]
    public void AHeavyWeeklyCodexPromptTriggersAReceiptWithoutFiveHourUsage()
    {
        var session = BuildToolLoopSession();
        var receipt = session.Receipts[0] with
        {
            Prompt = session.Receipts[0].Prompt with { CompletedUtc = BaseTime },
            Cost = new QuotaCost(0, 3.2)
        };
        session = session with { RunState = SessionRunState.Idle, Receipts = [receipt] };
        var controller = new LiveHudStateController();

        Assert.True(controller.UpdateSnapshot(BuildSnapshot(BaseTime, session)));
        var notification = Assert.IsType<LiveHudNotification>(controller.ActiveNotification);
        Assert.Equal(LiveHudKind.HeavyQueryReceipt, notification.Kind);
        Assert.Equal("3.2% of weekly quota", notification.HeadlineMetric);
    }

    [Theory]
    [InlineData(AiProvider.Antigravity)]
    [InlineData(AiProvider.Codex)]
    public void HeavyPromptReceiptUsesTheConfiguredThresholdForTheDisplayedWindow(AiProvider provider)
    {
        var session = BuildToolLoopSession();
        var receipt = session.Receipts[0] with
        {
            Prompt = session.Receipts[0].Prompt with { CompletedUtc = BaseTime },
            Cost = provider == AiProvider.Codex ? new QuotaCost(15, 3.2) : new QuotaCost(3.2, 15),
            Tags = [PromptCostTag.HeavyPrompt, PromptCostTag.HeavyContext]
        };
        session = session with { Log = session.Log with { Provider = provider }, RunState = SessionRunState.Idle, Receipts = [receipt] };
        var settings = new AppSettings { HeavyPromptHudPercent = 3.2 };
        var controller = new LiveHudStateController();
        controller.UpdateSettings(settings);

        Assert.True(controller.UpdateSnapshot(BuildSnapshot(BaseTime, session)));
        Assert.Equal(LiveHudKind.HeavyQueryReceipt, controller.ActiveNotification?.Kind);

        settings.HeavyPromptHudPercent = 3.21;
        Assert.True(controller.UpdateSettings(settings));
        Assert.Null(controller.ActiveNotification);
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
    public void DismissByUserPreventsReShowingSameEvent()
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

        Assert.True(controller.DismissByUser());
        Assert.Null(controller.ActiveNotification);

        // Same snapshot should not re-trigger dismissed notification
        Assert.False(controller.UpdateSnapshot(snapshot));
        Assert.Null(controller.ActiveNotification);
    }

    [Theory]
    [InlineData(40, 402)]
    [InlineData(400, 208)]
    public void HudFindsSpaceBelowOrAboveTheEntireStack(int stackTop, int expectedTop)
    {
        var workArea = new Drawing.Rectangle(-1240, 0, 1240, 800);
        var upper = new Drawing.Rectangle(-330, stackTop, 320, 150);
        var lower = new Drawing.Rectangle(-330, stackTop + 160, 320, 190);
        var size = new Drawing.Size(320, 180);
        var point = LiveHudToastWindow.FindPosition(workArea, size, [upper, lower], 1, allowSide: false);

        Assert.Equal(new Drawing.Point(upper.Left, expectedTop), point);
        var hud = new Drawing.Rectangle(point!.Value, size);
        Assert.False(hud.IntersectsWith(upper));
        Assert.False(hud.IntersectsWith(lower));
        Assert.True(workArea.Contains(hud));
    }

    [Fact]
    public void HudCanFitInACompactLayoutWhenTheFullLayoutWouldOverlap()
    {
        var area = new Drawing.Rectangle(0, 0, 500, 500);
        Drawing.Rectangle[] popups = [new(90, 130, 320, 160), new(90, 300, 320, 190)];

        Assert.Null(LiveHudToastWindow.FindPosition(area, new(320, 140), popups, 1, allowSide: true));
        Assert.Equal(new Drawing.Point(90, 18),
            LiveHudToastWindow.FindPosition(area, new(320, 100), popups, 1, allowSide: false));
    }

    [Fact]
    public void LiveHudMatchesVisiblePopupWidthAndReturnsToDefaultWhenItCloses()
    {
        var controller = new LiveHudStateController();
        controller.UpdateSnapshot(BuildSnapshot(BaseTime, BuildToolLoopSession()));
        var notification = Assert.IsType<LiveHudNotification>(controller.ActiveNotification);
        RunSta(() =>
        {
            var workArea = System.Windows.Forms.Screen.PrimaryScreen!.WorkingArea;
            var popup = new Window { Width = 320, Height = 160, WindowStyle = WindowStyle.None };
            var hud = new LiveHudToastWindow();
            try
            {
                var anchor = new NativeMethods.POINT { X = workArea.Right - 1, Y = workArea.Bottom - 1 };
                PopupPlacementHelper.Show(popup, anchor, activate: false);
                var popupBounds = PopupPlacementHelper.GetBounds(popup)!.Value;
                hud.ShowNotification(notification, popup);
                var hudBounds = PopupPlacementHelper.GetBounds(hud)!.Value;

                Assert.Equal(popupBounds.Left, hudBounds.Left);
                Assert.InRange(hudBounds.Width, popupBounds.Width - 1, popupBounds.Width + 1);
                Assert.True(hudBounds.Bottom < popupBounds.Top);
                Assert.True(Assert.IsType<Viewbox>(hud.FindName("Artwork")).Width < 82);
                Assert.Equal(notification.SessionTitle, Assert.IsType<TextBlock>(hud.FindName("SessionTitleText")).Text);

                popup.Width = 390;
                PopupPlacementHelper.EnsureWithinWorkingArea(popup);
                hud.ShowNotification(notification, popup);
                var newWidth = PopupPlacementHelper.GetBounds(popup)!.Value.Width;
                Assert.InRange(PopupPlacementHelper.GetBounds(hud)!.Value.Width, newWidth - 1, newWidth + 1);

                popup.Hide();
                hud.ShowNotification(notification, popup);
                Assert.Equal(396, hud.Width);
                Assert.Equal(82, Assert.IsType<Viewbox>(hud.FindName("Artwork")).Width);
            }
            finally
            {
                hud.CloseForShutdown();
                popup.Close();
            }
        });
    }

    [Fact]
    public void WarmCacheHudDistinguishesSessionsWithTheSameContextSize()
    {
        var first = BuildSession(AiProvider.Codex, "first", "Review the tray layout on a small screen and verify HUD placement",
            SessionRunState.Idle, CacheWarmthState.Hot, TimeSpan.FromMinutes(4), 264_000, [], [], BaseTime);
        var second = first with { Log = first.Log with { Id = "second", Title = "Plan the next release" } };
        var controller = new LiveHudStateController();
        var snapshot = BuildSnapshot(BaseTime, first, second);

        RunSta(() =>
        {
            var hud = new LiveHudToastWindow();
            try
            {
                Assert.True(controller.UpdateSnapshot(snapshot));
                var firstNotification = Assert.IsType<LiveHudNotification>(controller.ActiveNotification);
                Assert.Equal(LiveHudKind.CacheHot, firstNotification.Kind);
                hud.ShowNotification(firstNotification);
                var title = Assert.IsType<TextBlock>(hud.FindName("SessionTitleText"));
                Assert.Equal(first.Title, title.Text);
                Assert.Equal(FontWeights.Bold, title.FontWeight);
                Assert.Equal(TextTrimming.CharacterEllipsis, title.TextTrimming);
                Assert.Equal(first.Title, title.ToolTip);

                Assert.True(controller.DismissByUser());
                Assert.True(controller.UpdateSnapshot(snapshot));
                var secondNotification = Assert.IsType<LiveHudNotification>(controller.ActiveNotification);
                hud.ShowNotification(secondNotification);
                Assert.Equal(firstNotification.Explanation, secondNotification.Explanation);
                Assert.Equal(second.Title, title.Text);
                Assert.Equal(second.Title, title.ToolTip);
            }
            finally
            {
                hud.CloseForShutdown();
            }
        });
    }

    [Fact]
    public void SettingsDisableHudOrCacheTtlCountdown()
    {
        var controller = new LiveHudStateController();
        var settings = new AppSettings { Language = AppLanguage.Pl, ShowCacheTtlHudCountdown = false };
        var session = BuildSession(
            AiProvider.Antigravity, "s-3", "Cache countdown", SessionRunState.Idle,
            CacheWarmthState.Hot, TimeSpan.FromMinutes(4), 95_000,
            [new SessionTurn(BaseTime.AddMinutes(-1), "gemini-pro", new SessionTokenUsage(5_000, 90_000, 500), PromptIndex: 1)],
            [], BaseTime.AddMinutes(-1));

        Assert.True(controller.UpdateSnapshot(BuildSnapshot(BaseTime, session)));
        Assert.Equal(LiveHudKind.CacheHot, controller.ActiveNotification!.Kind);

        Assert.True(controller.UpdateSettings(settings, BaseTime));
        Assert.Null(controller.ActiveNotification);

        settings.ShowCacheTtlHudCountdown = true;
        Assert.True(controller.UpdateSettings(settings, BaseTime));
        Assert.NotNull(controller.ActiveNotification);
        Assert.Contains("Oszczędź", controller.ActiveNotification!.HeadlineMetric);

        settings.EnableLiveHudNotifications = false;
        Assert.True(controller.UpdateSettings(settings, BaseTime));
        Assert.Null(controller.ActiveNotification);
    }

    [Fact]
    public void ToolLoopSettingSuppressesNewNotificationsAndClearsAnActiveLoop()
    {
        var controller = new LiveHudStateController();
        var settings = new AppSettings { ShowToolLoopHudNotifications = false };
        var session = BuildToolLoopSession();

        controller.UpdateSettings(settings, BaseTime);
        Assert.False(controller.UpdateSnapshot(BuildSnapshot(BaseTime, session)));
        Assert.Null(controller.ActiveNotification);

        settings.ShowToolLoopHudNotifications = true;
        Assert.True(controller.UpdateSettings(settings, BaseTime));
        Assert.Equal(LiveHudKind.ToolLoop, controller.ActiveNotification!.Kind);

        settings.ShowToolLoopHudNotifications = false;
        Assert.True(controller.UpdateSettings(settings, BaseTime));
        Assert.Null(controller.ActiveNotification);
        Assert.False(controller.UpdateSnapshot(BuildSnapshot(BaseTime.AddSeconds(1), session)));
        Assert.Null(controller.ActiveNotification);
    }

    [Fact]
    public void ToolLoopRefreshKeepsTheToastVisibleAndUpdatesItsTextInPlace()
    {
        var controller = new LiveHudStateController();
        var session = BuildToolLoopSession();
        Assert.True(controller.UpdateSnapshot(BuildSnapshot(BaseTime, session)));
        var first = Assert.IsType<LiveHudNotification>(controller.ActiveNotification);
        Assert.False(controller.UpdateSnapshot(BuildSnapshot(BaseTime.AddMilliseconds(500), session)));

        var updatedSession = session with
        {
            Receipts = [session.Receipts[0] with { StepCount = 17 }],
            Log = session.Log with { LastActivityUtc = BaseTime.AddSeconds(1) }
        };
        Assert.True(controller.UpdateSnapshot(BuildSnapshot(BaseTime.AddSeconds(1), updatedSession)));
        var updated = Assert.IsType<LiveHudNotification>(controller.ActiveNotification);
        Assert.Equal(first.EventKey, updated.EventKey);

        var finishedSession = updatedSession with { RunState = SessionRunState.Idle };
        Assert.True(controller.UpdateSnapshot(BuildSnapshot(BaseTime.AddSeconds(2), finishedSession)));
        Assert.Null(controller.ActiveNotification);

        RunSta(() =>
        {
            var window = new LiveHudToastWindow();
            try
            {
                window.ShowNotification(first);
                WaitForHudAnimation();
                Assert.True(window.IsVisible);
                Assert.Equal(1.0, window.Opacity);

                window.ShowNotification(first);
                Assert.Equal(1.0, window.Opacity);

                window.ShowNotification(updated);
                Assert.True(window.IsVisible);
                Assert.Equal(1.0, window.Opacity);
                Assert.Equal(updated.Title, Assert.IsType<TextBlock>(window.FindName("TitleText")).Text);

                window.HideAnimated();
                WaitForHudAnimation();
                Assert.False(window.IsVisible);
            }
            finally
            {
                window.CloseForShutdown();
            }
        });
    }

    [Fact]
    public void PromptCompletionCanReplaceAHeavyReceiptWhileOnlyTheCacheWarningIsEnabled()
    {
        var controller = new LiveHudStateController();
        var settings = new AppSettings
        {
            ShowPromptCompletedHud = true,
            ShowHeavyPromptHud = false,
            ShowToolLoopHudNotifications = false,
            ShowWarmCacheHud = false,
            ShowExpiredCacheHud = false
        };
        controller.UpdateSettings(settings);
        var running = BuildToolLoopSession();
        Assert.False(controller.UpdateSnapshot(BuildSnapshot(BaseTime, running)));

        var finishedAt = BaseTime.AddSeconds(1);
        var receipt = running.Receipts[0] with
        {
            Prompt = running.Receipts[0].Prompt with { CompletedUtc = finishedAt },
            Cost = new QuotaCost(3, 3)
        };
        var finished = running with
        {
            RunState = SessionRunState.Idle,
            ContextTokens = 60_000,
            CacheTtl = TimeSpan.FromMinutes(5),
            Receipts = [receipt],
            Log = running.Log with { RunState = SessionRunState.Idle, ContextTokens = 60_000, Prompts = [receipt.Prompt] }
        };
        Assert.True(controller.UpdateSnapshot(BuildSnapshot(finishedAt, finished)));
        Assert.Equal(LiveHudKind.PromptCompleted, controller.ActiveNotification?.Kind);
        Assert.True(controller.Tick(finishedAt.AddSeconds(12)));
        Assert.Null(controller.ActiveNotification);

        var cooling = BaseTime.AddMinutes(4).AddSeconds(30);
        Assert.True(controller.UpdateSnapshot(BuildSnapshot(cooling, SessionAnalysisRules.AtTime(finished, cooling))));
        Assert.Equal(LiveHudKind.CacheCooling, controller.ActiveNotification?.Kind);
        settings.ShowExpiringCacheHud = false;
        Assert.True(controller.UpdateSettings(settings, cooling));
        Assert.Null(controller.ActiveNotification);

        var cold = BaseTime.AddMinutes(6);
        Assert.False(controller.UpdateSnapshot(BuildSnapshot(cold, SessionAnalysisRules.AtTime(finished, cold))));
        Assert.Null(controller.ActiveNotification);
    }

    [Fact]
    public void HistoricalCompletionsDoNotAlertAtStartup()
    {
        var controller = new LiveHudStateController();
        controller.UpdateSettings(new AppSettings { ShowPromptCompletedHud = true });
        var session = BuildToolLoopSession();
        var receipt = session.Receipts[0] with
        {
            Prompt = session.Receipts[0].Prompt with { CompletedUtc = BaseTime.AddSeconds(-1) }
        };
        Assert.False(controller.UpdateSnapshot(BuildSnapshot(BaseTime,
            session with { RunState = SessionRunState.Idle, Receipts = [receipt] })));
        Assert.Null(controller.ActiveNotification);
    }

    [Fact]
    public void SettingsStorePersistsLiveHudFlags()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aqt-hud-settings-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SettingsStore(dir);
            Assert.True(store.Load().ShowToolLoopHudNotifications);
            var settings = new AppSettings
            {
                EnableLiveHudNotifications = false,
                ShowCacheTtlHudCountdown = false,
                ShowToolLoopHudNotifications = false,
                ShowPromptCompletedHud = true,
                HeavyPromptHudPercent = 3.25,
                ShowExpiringCacheHud = true,
                ShowCacheBustHud = false
            };
            store.Save(settings);
            var reloaded = store.Load();
            Assert.False(reloaded.EnableLiveHudNotifications);
            Assert.False(reloaded.ShowCacheTtlHudCountdown);
            Assert.False(reloaded.ShowToolLoopHudNotifications);
            Assert.True(reloaded.ShowPromptCompletedHud);
            Assert.Equal(3.25, reloaded.HeavyPromptHudPercent);
            Assert.True(reloaded.ShowExpiringCacheHud);
            Assert.False(reloaded.ShowWarmCacheHud);
            Assert.False(reloaded.ShowExpiredCacheHud);
            Assert.False(reloaded.ShowCacheBustHud);

            using var json = JsonDocument.Parse(File.ReadAllText(store.FilePath));
            Assert.False(json.RootElement.GetProperty(nameof(AppSettings.ShowToolLoopHudNotifications)).GetBoolean());

            File.WriteAllText(store.FilePath, """{"EnableLiveHudNotifications":false,"ShowCacheTtlHudCountdown":false}""");
            var legacy = store.Load();
            Assert.False(legacy.EnableLiveHudNotifications);
            Assert.True(legacy.ShowToolLoopHudNotifications);
            Assert.False(legacy.ShowWarmCacheHud);
            Assert.False(legacy.ShowExpiringCacheHud);
            Assert.False(legacy.ShowExpiredCacheHud);
            Assert.Equal(2, legacy.HeavyPromptHudPercent);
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

    private static ConversationSession BuildToolLoopSession()
    {
        var receipt = new UserPromptReceipt(
            new SessionPrompt(1, "Inspect session logs", BaseTime.AddMinutes(-1), null),
            StepCount: 16,
            Tokens: new SessionTokenUsage(8_000, 0, 1_000),
            WeightedTokens: 9_000,
            Cost: new QuotaCost(0.5, 0.1),
            ObservedFiveHour: false,
            ObservedWeekly: false,
            SessionCostShare: 1.0,
            Tags: [PromptCostTag.ToolLoop],
            Delegations: []);
        return BuildSession(AiProvider.Codex, "loop", "Session logs", SessionRunState.RunningTools,
            CacheWarmthState.Hot, null, 10_000,
            [new SessionTurn(BaseTime, "gpt-6.2-sol", receipt.Tokens, PromptIndex: 1, ToolCalls: ["read"])],
            [receipt], BaseTime);
    }

    private static void WaitForHudAnimation()
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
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
