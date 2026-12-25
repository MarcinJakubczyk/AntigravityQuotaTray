using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;
using AntigravityQuotaTray.Tray;
using AntigravityQuotaTray.UI;
using Xunit;
using Key = System.Windows.Input.Key;
using ModifierKeys = System.Windows.Input.ModifierKeys;
using RoutedEventArgs = System.Windows.RoutedEventArgs;
using Window = System.Windows.Window;

namespace AntigravityQuotaTray.Tests;

public sealed class SessionTrayTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

    public static TheoryData<SessionIconStyle, CacheWarmthState> StylesAndWarmth
    {
        get
        {
            var data = new TheoryData<SessionIconStyle, CacheWarmthState>();
            foreach (var style in Enum.GetValues<SessionIconStyle>())
            foreach (var warmth in Enum.GetValues<CacheWarmthState>())
            {
                data.Add(style, warmth);
            }
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(StylesAndWarmth))]
    public void SessionIconsRenderStaticAndAllTwelveFrames(SessionIconStyle style, CacheWarmthState warmth)
    {
        var session = CreateSession() with { CacheWarmth = warmth };
        using var idle = SessionTrayIconRenderer.Render(SessionTrayState.GetIconKey(style, session));
        Assert.Equal(new Size(32, 32), idle.Size);
        using var idleBitmap = idle.ToBitmap();
        Assert.Equal(0, idleBitmap.GetPixel(0, 0).A);
        Assert.NotEqual(0, idleBitmap.GetPixel(16, 16).A);

        var running = SessionTrayState.GetIconKey(style, session with { RunState = SessionRunState.Thinking });
        var distinct = new HashSet<int>();
        for (var frame = 0; frame < SessionTrayIconRenderer.FrameCount; frame++)
        {
            using var icon = SessionTrayIconRenderer.Render(running, frame);
            Assert.Equal(idle.Size, icon.Size);
            distinct.Add(PixelHash(icon));
        }

        Assert.True(distinct.Count >= (style == SessionIconStyle.TokenSparkBars ? 7 : 12));
    }

    [Theory]
    [InlineData(0, 258400L, 0)]
    [InlineData(100000, 258400L, 39)]
    [InlineData(100000, 475000L, 21)]
    [InlineData(129200, 258400L, 50)]
    [InlineData(258399, 258400L, 99)]
    [InlineData(258400, 258400L, 100)]
    [InlineData(300000, 258400L, 100)]
    [InlineData(300000, null, 99)]
    public void RingTracksTheSessionWindow(long tokens, long? window, int expected)
    {
        var session = CreateSession(provider: AiProvider.Codex);
        session = session with { ContextTokens = tokens, Log = session.Log with { ContextWindow = window } };
        var key = SessionTrayState.GetIconKey(SessionIconStyle.ContextFireIceRing, session);
        Assert.Equal(expected, key.ContextFill);
        Assert.Equal(window is null, SessionTrayState.ContextLevel(session).Estimated);
        using var icon = SessionTrayIconRenderer.Render(key);
        using var pixels = icon.ToBitmap();
        Assert.Equal(expected == 100, pixels.GetPixel(16, 8).R > 200);
    }

    [Fact]
    public void FullContextFillLeavesDarkSpaceInsideTheAnimatedRim()
    {
        var session = CreateSession() with { RunState = SessionRunState.Thinking };
        session = session with { Log = session.Log with { ContextWindow = session.ContextTokens } };
        var key = SessionTrayState.GetIconKey(SessionIconStyle.ContextFireIceRing, session);
        Assert.Equal(100, key.ContextFill);
        for (var frame = 0; frame < SessionTrayIconRenderer.FrameCount; frame++)
        {
            using var icon = SessionTrayIconRenderer.Render(key, frame);
            using var bitmap = icon.ToBitmap();
            Assert.True(bitmap.GetPixel(6, 16).R < 45);
            Assert.True(bitmap.GetPixel(16, 16).R > 200);
            Assert.True(bitmap.GetPixel(3, 16).R > 100);
        }
    }

    [Fact]
    public void FireIceRingChangesAcrossServiceCachePhases()
    {
        var session = CreateSession();
        var phases = new[] { Now, Now.AddMinutes(4).AddSeconds(1), Now.AddMinutes(5).AddSeconds(31) };
        var colors = phases.Select(time =>
        {
            using var icon = SessionTrayIconRenderer.Render(
                SessionTrayState.GetIconKey(SessionIconStyle.ContextFireIceRing, SessionAnalysisRules.AtTime(session, time)));
            using var bitmap = icon.ToBitmap();
            return (Ring: bitmap.GetPixel(16, 3), Accent: bitmap.GetPixel(16, 1));
        }).ToArray();

        Assert.True(colors[0].Ring.R > colors[0].Ring.B);
        Assert.True(colors[1].Ring.B > colors[1].Ring.R);
        Assert.True(colors[2].Ring.B > colors[2].Ring.R);
        Assert.True(colors[1].Ring.R > colors[2].Ring.R);
        Assert.Equal(0, colors[2].Accent.A);
    }

    [Fact]
    public void IdleRingLosesItsColoredArcAsCacheExpires()
    {
        var session = CreateSession();
        var lifetime = CacheProfile.Default.HotEnd;
        var full = SessionTrayState.GetIconKey(SessionIconStyle.ContextFireIceRing, SessionAnalysisRules.AtTime(session, Now));
        var half = SessionTrayState.GetIconKey(SessionIconStyle.ContextFireIceRing, SessionAnalysisRules.AtTime(session, Now + lifetime / 2));
        var expired = SessionTrayState.GetIconKey(SessionIconStyle.ContextFireIceRing, SessionAnalysisRules.AtTime(session, Now + CacheProfile.Default.CoolingEnd));

        Assert.Equal(100, full.CacheTtlPercent);
        Assert.Equal(50, half.CacheTtlPercent);
        Assert.Equal(0, expired.CacheTtlPercent);

        using var fullIcon = SessionTrayIconRenderer.Render(full);
        using var halfIcon = SessionTrayIconRenderer.Render(half);
        using var expiredIcon = SessionTrayIconRenderer.Render(expired);
        using var fullPixels = fullIcon.ToBitmap();
        using var halfPixels = halfIcon.ToBitmap();
        using var expiredPixels = expiredIcon.ToBitmap();
        Assert.Equal(fullPixels.GetPixel(28, 16), halfPixels.GetPixel(28, 16));
        Assert.Equal(expiredPixels.GetPixel(3, 16), halfPixels.GetPixel(3, 16));
        Assert.NotEqual(fullPixels.GetPixel(3, 16), halfPixels.GetPixel(3, 16));
        Assert.NotEqual(expiredPixels.GetPixel(28, 16), halfPixels.GetPixel(28, 16));

        var running = session with { RunState = SessionRunState.Thinking };
        Assert.Equal(SessionTrayState.GetIconKey(SessionIconStyle.ContextFireIceRing, running),
            SessionTrayState.GetIconKey(SessionIconStyle.ContextFireIceRing, running with { CacheTtl = TimeSpan.Zero }));
    }

    [Fact]
    public void RunningRingAlwaysUsesHotOrangeAcrossCachePhases()
    {
        var baseSession = CreateSession() with { RunState = SessionRunState.Thinking };
        var hotKey = SessionTrayState.GetIconKey(
            SessionIconStyle.ContextFireIceRing,
            baseSession with { CacheWarmth = CacheWarmthState.Hot });

        foreach (var warmth in Enum.GetValues<CacheWarmthState>())
        {
            var key = SessionTrayState.GetIconKey(
                SessionIconStyle.ContextFireIceRing,
                baseSession with { CacheWarmth = warmth });
            Assert.Equal(CacheWarmthState.Hot, key.Warmth);
            Assert.Equal(hotKey, key);

            using var icon = SessionTrayIconRenderer.Render(key, frame: 0);
            using var bitmap = icon.ToBitmap();
            var ringPixel = bitmap.GetPixel(16, 29);
            Assert.True(ringPixel.R > ringPixel.G && ringPixel.R > ringPixel.B,
                $"Expected orange ring pixel for {warmth}, got {ringPixel}");
        }
    }

    [Theory]
    [InlineData(CacheWarmthState.Cooling, 30)]
    [InlineData(CacheWarmthState.Cold, 0)]
    public void IdleCoolingAndColdRingsDoNotDrawSnowflake(CacheWarmthState warmth, int ttlSeconds)
    {
        var session = CreateSession() with
        {
            ContextTokens = 0,
            CacheWarmth = warmth,
            CacheTtl = TimeSpan.FromSeconds(ttlSeconds)
        };
        var key = SessionTrayState.GetIconKey(SessionIconStyle.ContextFireIceRing, session);
        using var icon = SessionTrayIconRenderer.Render(key);
        using var bitmap = icon.ToBitmap();
        var center = bitmap.GetPixel(16, 14);
        Assert.True(center.R < 40 && center.G < 40 && center.B < 50,
            $"Expected dark background at center without snowflake for {warmth}, got {center}");
    }

    [Fact]
    public void SnapshotPrefersAnyActiveSessionAndSpeedsUpWithOutput()
    {
        var recentIdle = CreateSession();
        var working = CreateSession(now: Now.AddSeconds(-1), provider: AiProvider.Codex) with
        {
            RunState = SessionRunState.RunningTools
        };

        Assert.Same(working, SessionTrayState.SelectSession([recentIdle, working]));
        Assert.Same(recentIdle, SessionTrayState.SelectSession([working with { RunState = SessionRunState.Idle }, recentIdle]));
        Assert.Null(SessionTrayState.SelectSession([]));
        Assert.Equal(0, SessionTrayState.GetFrameStep(recentIdle, Now));
        Assert.Equal(1, SessionTrayState.GetFrameStep(working, Now.AddSeconds(20)));
        Assert.True(SessionTrayState.GetFrameStep(working, Now) > 1);
        Assert.NotEqual(
            SessionTrayState.GetIconKey(SessionIconStyle.ContextFireIceRing, working).ActivityColor,
            SessionTrayState.GetIconKey(SessionIconStyle.ContextFireIceRing,
                recentIdle with { RunState = SessionRunState.Thinking }).ActivityColor);
    }

    [Fact]
    public void ConcurrentSessionsShowTheirCountAndKeepTheFocusedContext()
    {
        var recent = CreateSession() with { RunState = SessionRunState.Thinking, ContextTokens = 60_000 };
        var heavy = CreateSession(now: Now.AddSeconds(-1), provider: AiProvider.Codex) with
        {
            RunState = SessionRunState.RunningTools,
            ContextTokens = 105_000
        };
        var idle = CreateSession() with { ContextTokens = 200_000 };
        var running = SessionTrayState.RunningSessions(Snapshot(recent) with
        {
            Sessions = [recent, idle, heavy]
        }, new ProviderAvailability(true, true));
        Assert.Equal([recent, heavy], running);
        var expected = SessionTrayState.GetIconKey(SessionIconStyle.ContextFireIceRing, recent).ContextColor;

        foreach (var style in Enum.GetValues<SessionIconStyle>())
        {
            var key = SessionTrayState.GetIconKey(style, recent, running.Count);
            Assert.Equal(2, key.ActiveCount);
            Assert.Equal(expected, key.ContextColor);
            Assert.Equal(0, SessionTrayState.GetIconKey(style, recent, 1).ActiveCount);

            using var two = SessionTrayIconRenderer.Render(key);
            using var three = SessionTrayIconRenderer.Render(key with { ActiveCount = 3 });
            Assert.NotEqual(PixelHash(two), PixelHash(three));
        }
    }

    [Theory]
    [MemberData(nameof(StylesAndWarmth))]
    public void IdleForegroundShowsCountAndAnimatesRadarUnlessCountingDown(SessionIconStyle style, CacheWarmthState warmth)
    {
        var ttl = warmth switch
        {
            CacheWarmthState.Hot or CacheWarmthState.Warm => TimeSpan.FromMinutes(1),
            CacheWarmthState.Cooling => TimeSpan.FromSeconds(30),
            _ => TimeSpan.Zero
        };
        var idleForeground = CreateSession() with { CacheWarmth = warmth, CacheTtl = ttl };
        var countdown = style == SessionIconStyle.ContextFireIceRing && ttl > TimeSpan.Zero;
        var idleKey = SessionTrayState.GetIconKey(style, idleForeground, activeCount: 0);
        var bgKey = SessionTrayState.GetIconKey(style, idleForeground, activeCount: 1);

        Assert.False(idleKey.HasBackgroundActivity);
        Assert.False(idleKey.ShouldAnimate);
        Assert.Equal(0, idleKey.ActiveCount);

        Assert.False(bgKey.IsRunning);
        Assert.True(bgKey.HasBackgroundActivity);
        Assert.Equal(!countdown, bgKey.ShouldAnimate);
        Assert.Equal(1, bgKey.ActiveCount);

        using var idleIcon = SessionTrayIconRenderer.Render(idleKey);
        var idleHash = PixelHash(idleIcon);
        var distinct = new HashSet<int>();
        for (var frame = 0; frame < SessionTrayIconRenderer.FrameCount; frame++)
        {
            using var icon = SessionTrayIconRenderer.Render(bgKey, frame);
            Assert.Equal(new Size(32, 32), icon.Size);
            using var bitmap = icon.ToBitmap();
            Assert.Equal(0, bitmap.GetPixel(0, 0).A);
            var hash = PixelHash(icon);
            Assert.NotEqual(idleHash, hash);
            distinct.Add(hash);
        }

        Assert.Equal(countdown ? 1 : SessionTrayIconRenderer.FrameCount, distinct.Count);
    }

    [Fact]
    public void UnfocusedTrayShowsIdlePalmOrHollowBackgroundRadar()
    {
        var cold = CreateSession() with { CacheWarmth = CacheWarmthState.Cold, CacheTtl = TimeSpan.Zero };
        foreach (var style in Enum.GetValues<SessionIconStyle>())
        {
            var emptyKey = SessionTrayState.GetIconKey(style, null);
            Assert.False(emptyKey.HasSession);
            Assert.Equal(0, emptyKey.CacheTtlPercent);

            using var palm = SessionTrayIconRenderer.Render(emptyKey);
            using var coldIcon = SessionTrayIconRenderer.Render(SessionTrayState.GetIconKey(style, cold));
            Assert.Equal(new Size(32, 32), palm.Size);
            using var bitmap = palm.ToBitmap();
            Assert.Equal(0, bitmap.GetPixel(0, 0).A);
            Assert.Equal(0, bitmap.GetPixel(16, 1).A);
            Assert.NotEqual(0, bitmap.GetPixel(16, 16).A);
            Assert.False(emptyKey.ShouldAnimate);
            var radar = SessionTrayState.GetIconKey(style, null, 2, Color.Cyan);
            Assert.True(radar.ShouldAnimate);
            Assert.False(radar.HasSession);
            Assert.Equal(Color.Cyan, radar.ActivityColor);
            using var first = SessionTrayIconRenderer.Render(radar);
            using var next = SessionTrayIconRenderer.Render(radar, 3);
            using var radarBitmap = first.ToBitmap();
            Assert.Equal(0, radarBitmap.GetPixel(16, 16).A);
            Assert.NotEqual(PixelHash(first), PixelHash(next));
            Assert.NotEqual(PixelHash(coldIcon), PixelHash(palm));
        }
    }

    [Fact]
    public void RadarExcludesArchivedAndIdleSessions()
    {
        var archivedBase = CreateSession() with { RunState = SessionRunState.Thinking };
        var archived = archivedBase with { Log = archivedBase.Log with { IsArchived = true } };
        var stale = CreateSession(Now.AddMinutes(-31)) with { CacheWarmth = CacheWarmthState.Cold, CacheTtl = TimeSpan.Zero };
        var recentIdle = CreateSession(Now.AddMinutes(-10)) with { CacheWarmth = CacheWarmthState.Cold, CacheTtl = TimeSpan.Zero };
        var warm = CreateSession(Now.AddMinutes(-2), AiProvider.Codex);
        var running = CreateSession(Now.AddMinutes(-40)) with { RunState = SessionRunState.Thinking };
        var providers = new ProviderAvailability(true, true);

        var filtered = SessionTrayState.RunningSessions(
            new SessionMonitorSnapshot(Now, [archived, stale, recentIdle, warm, running], new Dictionary<AiProvider, QuotaCapacityEstimate>()),
            providers);
        Assert.Equal([running], filtered);

        var empty = SessionTrayState.RunningSessions(
            new SessionMonitorSnapshot(Now, [archived, stale], new Dictionary<AiProvider, QuotaCapacityEstimate>()),
            providers);
        Assert.Empty(empty);
    }

    [Fact]
    public void SessionTrayManagerStopsRadarWhenNoEligibleWorkRemains()
    {
        RunSta(() =>
        {
            var settings = new AppSettings { ShowSessionMonitorIcon = true };
            var popup = new SessionPopupWindow(settings.Language);
            using var tray = new SessionTrayManager(popup, settings, new TrayPopupCoordinator());
            try
            {
                var running = CreateSession() with { RunState = SessionRunState.Thinking };
                tray.UpdateSnapshot(Snapshot(running));
                Assert.True(tray.IsAnimationActive);

                var archivedBase = CreateSession() with { RunState = SessionRunState.Thinking };
                var archived = archivedBase with { Log = archivedBase.Log with { IsArchived = true } };
                var stale = CreateSession(Now.AddMinutes(-31)) with { CacheWarmth = CacheWarmthState.Cold, CacheTtl = TimeSpan.Zero };
                tray.UpdateSnapshot(new SessionMonitorSnapshot(Now.AddSeconds(1), [archived, stale],
                    new Dictionary<AiProvider, QuotaCapacityEstimate>()));

                Assert.False(tray.IsAnimationActive);
                Assert.Equal(0, tray.BufferedFrameCount);
                var key = Assert.IsType<SessionIconKey>(typeof(SessionTrayManager)
                    .GetField("_iconKey", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(tray));
                Assert.False(key.HasSession);
            }
            finally
            {
                popup.CloseForShutdown();
            }
        });
    }

    [Fact]
    public void ForegroundSessionTakesPriorityOverRunningAndRecentSessions()
    {
        var running = CreateSession(Now) with
        {
            RunState = SessionRunState.Thinking,
            ContextTokens = 140_000
        };
        running = running with { Log = running.Log with { Id = "running", Title = "Background agent" } };

        var focused = CreateSession(Now.AddHours(-2), AiProvider.Codex) with
        {
            CacheWarmth = CacheWarmthState.Cold,
            CacheTtl = TimeSpan.Zero,
            ContextTokens = 45_000
        };
        focused = focused with { Log = focused.Log with { Id = "focused", Title = "Focused chat" } };

        var snapshot = new SessionMonitorSnapshot(Now, [running, focused],
            new Dictionary<AiProvider, QuotaCapacityEstimate>());
        var both = new ProviderAvailability(true, true);
        var onlyAntigravity = new ProviderAvailability(true, false);

        var resolved = SessionTrayState.ResolveForegroundSession(
            snapshot, both, new ForegroundChat(AiProvider.Codex, focused.Title));
        Assert.Same(focused, resolved);
        Assert.Null(SessionTrayState.ResolveForegroundSession(
            snapshot, onlyAntigravity, new ForegroundChat(AiProvider.Codex, focused.Title)));

        var filtered = SessionTrayState.RunningSessions(snapshot, both);
        Assert.Equal([running], filtered);
        var duplicate = focused with { Log = focused.Log with { Id = "focused-2" } };
        var ambiguous = snapshot with { Sessions = [running, focused, duplicate] };
        Assert.Null(SessionTrayState.ResolveForegroundSession(
            ambiguous, both, new ForegroundChat(AiProvider.Codex, focused.Title)));
    }

    [Fact]
    public void SessionTrayManagerClearsContextOnDesktopAndNewChat()
    {
        RunSta(() =>
        {
            var settings = new AppSettings { ShowSessionMonitorIcon = true };
            var popup = new SessionPopupWindow(settings.Language);
            using var tray = new SessionTrayManager(popup, settings, new TrayPopupCoordinator());
            try
            {
                var running = CreateSession(Now) with
                {
                    RunState = SessionRunState.Thinking,
                    ContextTokens = 150_000
                };
                running = running with { Log = running.Log with { Id = "running", Title = "Background work" } };

                var olderFocused = CreateSession(Now.AddHours(-2), AiProvider.Codex) with
                {
                    CacheWarmth = CacheWarmthState.Cold,
                    CacheTtl = TimeSpan.Zero,
                    ContextTokens = 40_000
                };
                olderFocused = olderFocused with { Log = olderFocused.Log with { Id = "focused", Title = "Focused chat" } };

                var snapshot = new SessionMonitorSnapshot(Now, [running, olderFocused],
                    new Dictionary<AiProvider, QuotaCapacityEstimate>());
                tray.UpdateProviders(new ProviderAvailability(true, true));
                tray.UpdateSnapshot(snapshot);
                Assert.True(tray.IsAnimationActive);

                var warm = olderFocused with { CacheWarmth = CacheWarmthState.Hot, CacheTtl = TimeSpan.FromMinutes(4) };
                tray.UpdateSnapshot(snapshot with { Sessions = [running, warm] });
                tray.UpdateForegroundChat(new ForegroundChat(AiProvider.Codex, olderFocused.Title));
                Assert.False(tray.IsAnimationActive);
                Assert.Equal(0, tray.BufferedFrameCount);

                tray.UpdateSnapshot(snapshot);
                Assert.True(tray.IsAnimationActive);
                Assert.Equal(SessionTrayIconRenderer.FrameCount, tray.BufferedFrameCount);
                var focusedKey = Assert.IsType<SessionIconKey>(typeof(SessionTrayManager)
                    .GetField("_iconKey", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(tray));
                Assert.False(focusedKey.IsRunning);
                Assert.True(focusedKey.HasBackgroundActivity);
                Assert.Equal(1, focusedKey.ActiveCount);
                Assert.Equal(
                    SessionTrayState.GetIconKey(settings.SessionIconStyle, olderFocused, 1,
                        SessionTrayState.GetBackgroundActivityColor([running])),
                    focusedKey);

                tray.UpdateForegroundChat(null);
                Assert.True(tray.IsAnimationActive);
                var desktopKey = Assert.IsType<SessionIconKey>(typeof(SessionTrayManager)
                    .GetField("_iconKey", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(tray));
                Assert.Equal(SessionTrayState.GetIconKey(settings.SessionIconStyle, null, 1,
                    SessionTrayState.GetBackgroundActivityColor([running])), desktopKey);

                tray.UpdateForegroundChat(new ForegroundChat(AiProvider.Codex, "New chat"));
                tray.UpdateSnapshot(new SessionMonitorSnapshot(Now.AddSeconds(1),
                    [running with { RunState = SessionRunState.Idle }, olderFocused],
                    new Dictionary<AiProvider, QuotaCapacityEstimate>()));
                Assert.False(tray.IsAnimationActive);
                Assert.Equal(0, tray.BufferedFrameCount);
                var newChatKey = Assert.IsType<SessionIconKey>(typeof(SessionTrayManager)
                    .GetField("_iconKey", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(tray));
                Assert.Equal(SessionTrayState.GetIconKey(settings.SessionIconStyle, null), newChatKey);
            }
            finally
            {
                popup.CloseForShutdown();
            }
        });
    }

    [Fact]
    public void CacheBarAndSparkBarsUseLatestTurns()
    {
        var session = CreateSession();
        Assert.Equal(82, SessionTrayState.GetCachePercent(session));
        Assert.Equal("108k", SessionTrayState.FormatContext(session.ContextTokens));
        Assert.Equal(new SessionSparkBars(0, 0, 0, 10, 18), SessionTrayState.GetSparkBars(session));

        var turns = Enumerable.Range(1, 6).Select(i =>
            new SessionTurn(Now.AddSeconds(i - 6), "gpt-6", new SessionTokenUsage(i * 1_000, 0, 0))).ToArray();
        Assert.Equal(new SessionSparkBars(6, 9, 12, 15, 18),
            SessionTrayState.GetSparkBars(session with { Log = session.Log with { Turns = turns } }));
    }

    [Theory]
    [InlineData(79_999)]
    [InlineData(80_000)]
    [InlineData(99_999)]
    [InlineData(100_000)]
    public void BothTrayContextStylesUseTheSameColorAsTheSessionList(long tokens)
    {
        var session = CreateSession() with { ContextTokens = tokens };
        var text = SessionPopupWindow.ContextColor(tokens).Color;
        var expected = Color.FromArgb(text.R, text.G, text.B);
        var number = SessionTrayState.GetIconKey(SessionIconStyle.ContextNumberWithCacheBar, session);
        var ring = SessionTrayState.GetIconKey(SessionIconStyle.ContextFireIceRing, session);
        Assert.Equal(expected, number.ContextColor);
        Assert.Equal(expected, ring.ContextColor);
        using var icon = SessionTrayIconRenderer.Render(ring);
        using var pixels = icon.ToBitmap();
        Assert.Equal(expected.ToArgb(), pixels.GetPixel(16, 23).ToArgb());
    }

    [Fact]
    public void TrayIconsHaveNoTooltipsBeforeOrAfterRefresh()
    {
        RunSta(() =>
        {
            var settings = new AppSettings { ShowCodexTrayIcon = true, ShowSessionMonitorIcon = true };
            var quotaPopup = new PopupWindow(settings);
            var sessionPopup = new SessionPopupWindow(settings.Language);
            using var quotaTray = new TrayManager(quotaPopup, settings);
            using var sessionTray = new SessionTrayManager(sessionPopup, settings, new TrayPopupCoordinator());
            try
            {
                var primary = GetTrayIcon(quotaTray, "_notifyIcon");
                var monitor = GetTrayIcon(sessionTray, "_notifyIcon");
                Assert.Empty(primary.Text);
                Assert.Empty(monitor.Text);

                var providers = new ProviderAvailability(true, true);
                quotaTray.UpdateDisplay(null, settings, providers);
                var codex = GetTrayIcon(quotaTray, "_codexNotifyIcon");
                Assert.Empty(codex.Text);

                quotaTray.UpdateDisplay(null, settings, providers);
                sessionTray.UpdateSnapshot(Snapshot(CreateSession()));
                Assert.All(new[] { primary, codex, monitor }, icon =>
                {
                    Assert.True(icon.Visible);
                    Assert.Empty(icon.Text);
                });
            }
            finally
            {
                sessionPopup.CloseForShutdown();
                quotaPopup.Close();
            }
        });

        static System.Windows.Forms.NotifyIcon GetTrayIcon(object manager, string field) =>
            Assert.IsType<System.Windows.Forms.NotifyIcon>(manager.GetType()
                .GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(manager));
    }

    [Theory]
    [InlineData(0, 0, 1920, 1040, 1880, 1060, 1, 1510, 730)]
    [InlineData(-1920, -1080, 1920, 1040, -50, -25, 1.5, -415, -355)]
    [InlineData(0, 40, 1920, 1040, 500, 16, 1, 300, 50)]
    [InlineData(40, 0, 1880, 1080, 14, 660, 1, 50, 510)]
    [InlineData(0, 0, 1880, 1080, 1905, 600, 1, 1470, 450)]
    public void PopupPlacementUsesPhysicalScreenBoundsAndScaledMargins(
        int left, int top, int width, int height, int anchorX, int anchorY, double scale, int expectedX, int expectedY)
    {
        var screen = new Rectangle(left < 0 ? left : 0, top < 0 ? top : 0, 1920, 1080);
        var result = PopupPlacementHelper.CalculatePosition(screen, new Rectangle(left, top, width, height),
            new Point(anchorX, anchorY), new Size(400, 300), scale);
        Assert.Equal(new Point(expectedX, expectedY), result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SettingsExpandWithinTheWorkingAreaAndRestoreCompactPlacement(bool monitor)
    {
        RunSta(() =>
        {
            Window window = monitor ? new SessionPopupWindow(AppLanguage.Pl) : new PopupWindow(new AppSettings());
            try
            {
                var screen = System.Windows.Forms.Screen.PrimaryScreen!;
                var workArea = screen.WorkingArea;
                PopupPlacementHelper.Show(window,
                    new NativeMethods.POINT { X = workArea.Right - 1, Y = workArea.Bottom - 1 }, activate: false);
                var handle = new WindowInteropHelper(window).Handle;
                var gear = (Button)window.FindName("SettingsButton");
                var headerActions = (ToggleButton)window.FindName("HeaderActionsToggle");
                Assert.True(headerActions.IsVisible);
                Assert.False(gear.IsVisible);
                headerActions.IsChecked = true;
                Assert.True(gear.IsVisible);
                var body = (ScrollViewer)window.FindName("BodyScrollViewer");
                var settingsPanel = (Border)window.FindName("SettingsPanel");
                var versionText = (TextBlock)window.FindName("SettingsVersionText");
                var compactWidth = window.ActualWidth;
                var compactHeight = window.ActualHeight;
                var compactBodyWidth = body.ActualWidth;
                Assert.True(NativeMethods.GetWindowRect(handle, out var compact));

                gear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                Assert.True(settingsPanel.IsVisible);
                Assert.Equal("v2.0.0", versionText.Text);
                Assert.True(versionText.IsVisible);
                Assert.True(window.ActualWidth > compactWidth);
                if (!monitor)
                {
                    Assert.Equal(compactHeight, window.ActualHeight, precision: 2);
                }
                Assert.InRange(body.ActualWidth, compactBodyWidth - 1, compactBodyWidth + 1);
                Assert.True(settingsPanel.TranslatePoint(new System.Windows.Point(), body).X >= body.ActualWidth);
                Assert.True(NativeMethods.GetWindowRect(handle, out var expanded));
                Assert.True(expanded.Left < compact.Left);
                Assert.InRange(expanded.Left, workArea.Left, workArea.Right);
                Assert.InRange(expanded.Right, expanded.Left, workArea.Right);
                Assert.InRange(expanded.Top, workArea.Top, workArea.Bottom);
                Assert.InRange(expanded.Bottom, expanded.Top, workArea.Bottom);

                gear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                Assert.False(settingsPanel.IsVisible);
                AssertWithinDevicePixel(window, compactWidth, window.ActualWidth);
                Assert.True(NativeMethods.GetWindowRect(handle, out var restored));
                // At fractional DPI the restored width can round outward by one physical pixel.
                Assert.InRange(restored.Left, compact.Left - 1, compact.Left + 1);
                Assert.InRange(restored.Right, compact.Right - 1, compact.Right + 1);
                Assert.Equal(compact.Top, restored.Top);
                Assert.InRange(restored.Right, restored.Left, workArea.Right);
            }
            finally
            {
                if (window is SessionPopupWindow session)
                {
                    session.CloseForShutdown();
                }
                else
                {
                    window.Close();
                }
            }
        });
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void ExpandingAndCollapsingSectionsRespectsThePopupAnchor(bool monitor, bool followTray)
    {
        RunSta(() =>
        {
            var settings = new AppSettings();
            Window window = monitor ? new SessionPopupWindow(settings.Language) : new PopupWindow(settings);
            Action toggle;
            if (window is PopupWindow quota)
            {
                quota.UpdateView(null, [], settings, providers: new ProviderAvailability(true, true));
                var header = (ToggleButton)quota.FindName("CodexHeader");
                header.IsChecked = false;
                toggle = () => header.IsChecked = header.IsChecked != true;
            }
            else
            {
                var details = (Button)window.FindName("DetailsButton");
                toggle = () => details.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }

            using var controller = new TrayPopupController(window, () => true, _ => { },
                () => false, new TrayPopupCoordinator(), true);
            try
            {
                var workArea = System.Windows.Forms.Screen.PrimaryScreen!.WorkingArea;
                var anchor = new NativeMethods.POINT
                {
                    X = workArea.Right - 1,
                    Y = workArea.Bottom - 1
                };
                controller.ShowPopupAtAnchor(anchor, pinned: true, activate: false);
                var handle = new WindowInteropHelper(window).Handle;
                if (!followTray)
                {
                    NativeMethods.MoveWindowWithoutActivation(handle, workArea.Left + 30, workArea.Top + 30);
                    controller.OnPopupDragged();
                }

                SettleLayout(window);

                Assert.True(NativeMethods.GetWindowRect(handle, out var collapsed));
                toggle();
                SettleLayout(window);
                Assert.True(NativeMethods.GetWindowRect(handle, out var expanded));
                Assert.True(expanded.Bottom - expanded.Top > collapsed.Bottom - collapsed.Top);
                if (followTray)
                {
                    Assert.Equal(collapsed.Bottom, expanded.Bottom);
                }
                else
                {
                    Assert.Equal(collapsed.Top, expanded.Top);
                }

                Assert.True(expanded.Top >= workArea.Top);
                Assert.True(expanded.Bottom <= workArea.Bottom);

                toggle();
                SettleLayout(window);
                Assert.True(NativeMethods.GetWindowRect(handle, out var restored));
                Assert.Equal(collapsed.Top, restored.Top);
                Assert.Equal(collapsed.Bottom, restored.Bottom);
            }
            finally
            {
                if (window is SessionPopupWindow session)
                {
                    session.CloseForShutdown();
                }
                else
                {
                    window.Close();
                }
            }
        });
    }

    private static void SettleLayout(Window window)
    {
        window.UpdateLayout();
        window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
    }

    [Fact]
    public void TrayClickRestoresSavedGeometryWhileHoverAndPinInPlaceKeepThePreview()
    {
        RunSta(() =>
        {
            var area = System.Windows.Forms.Screen.PrimaryScreen!.WorkingArea;
            var anchor = new NativeMethods.POINT { X = area.Right - 1, Y = area.Bottom - 1 };
            var saved = new PopupGeometry(area.Left + 45, area.Top + 55, 370, 235);
            var popup = new SessionPopupWindow(AppLanguage.En);
            using var controller = new TrayPopupController(popup, () => popup.IsPinned, popup.SetPinned,
                () => false, new TrayPopupCoordinator(), true, saved, rememberSize: true);
            try
            {
                controller.ShowPopupAtAnchor(anchor, pinned: false, activate: false);
                SettleLayout(popup);
                var preview = PopupPlacementHelper.GetBounds(popup);
                Assert.Null(controller.CapturePinnedPopup());
                Assert.NotNull(preview);
                Assert.NotEqual(saved.Y, preview.Value.Top);
                AssertWithinDevicePixel(popup, 370, popup.Width);
                AssertWithinDevicePixel(popup, 235, popup.Height);

                popup.SetPinned(true);
                Assert.Equal(preview, PopupPlacementHelper.GetBounds(popup));
                controller.ToggleFromClick();
                Assert.Null(controller.CapturePinnedPopup());
                controller.RestorePinnedPopup();
                Assert.True(popup.IsPinned);
                AssertPopupGeometry(popup, saved, controller.CapturePinnedPopup());
                controller.ToggleFromClick();
                controller.ShowPopupAtAnchor(anchor, pinned: false, activate: false);
                controller.ToggleFromClick();
                SettleLayout(popup);
                var restored = PopupPlacementHelper.GetBounds(popup);
                Assert.NotNull(restored);
                Assert.Equal(saved.X, restored.Value.Left);
                Assert.Equal(saved.Y, restored.Value.Top);

                PopupGeometry? changed = null;
                controller.GeometryChanged += geometry => changed = geometry;
                controller.OnPopupResizeStarted();
                popup.Width = 390;
                popup.Height = 250;
                SettleLayout(popup);
                controller.OnPopupDragged();
                AssertPopupGeometry(popup, saved with { Width = 390, Height = 250 }, changed);
            }
            finally
            {
                popup.CloseForShutdown();
            }
        });
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public void DroppingOnAnOccupiedEdgeStacksThePopupsAndMatchesThePinnedWidth(bool moveSession, bool leftEdge, bool clickUpper)
    {
        RunSta(() =>
        {
            var area = System.Windows.Forms.Screen.PrimaryScreen!.WorkingArea;
            var anchor = new NativeMethods.POINT { X = area.Right - 1, Y = area.Bottom - 1 };
            var settings = new AppSettings { AntigravityQuotaSectionExpanded = false, CodexQuotaSectionExpanded = false };
            var quota = new PopupWindow(settings);
            var session = new SessionPopupWindow(AppLanguage.En);
            var coordinator = new TrayPopupCoordinator();
            using var quotaController = new TrayPopupController(quota, () => quota.IsPinned, quota.SetPinned,
                () => false, coordinator, true, rememberSize: true, savedWidth: () => quota.CompactWidth,
                setSavedWidth: quota.SetCompactWidth);
            using var sessionController = new TrayPopupController(session, () => session.IsPinned, session.SetPinned,
                () => false, coordinator, true, rememberSize: true);
            quota.PinChanged += quotaController.OnPinChanged;
            session.PinChanged += sessionController.OnPinChanged;
            try
            {
                var providers = new ProviderAvailability(true, true);
                quota.UpdateView(null, [], settings, providers: providers);
                Window lower = moveSession ? quota : session;
                Window upper = moveSession ? session : quota;
                var lowerController = moveSession ? quotaController : sessionController;
                var upperController = moveSession ? sessionController : quotaController;
                var saved = default(PopupGeometry);
                upperController.GeometryChanged += geometry => saved = geometry;

                lowerController.ShowPopupAtAnchor(anchor, pinned: true, activate: false);
                SettleLayout(lower);
                DropAtCorner(lower, lowerController);
                SettleLayout(lower);
                var pinned = PopupPlacementHelper.GetBounds(lower)!.Value;
                var scale = NativeMethods.GetDpiForWindow(new WindowInteropHelper(lower).Handle) / 96d;
                var margin = (int)Math.Round(PopupPlacementHelper.MarginDip * scale);
                Assert.Equal(area.Bottom - margin, pinned.Bottom);
                Assert.Equal(leftEdge ? area.Left + margin : area.Right - margin,
                    leftEdge ? pinned.Left : pinned.Right);

                upperController.ShowPopupAtAnchor(anchor, pinned: true, activate: false);
                SettleLayout(upper);
                DropAtCorner(upper, upperController);
                SettleLayout(upper);
                AssertStacked(pinned);
                Assert.Equal(upper.Width, saved!.Width);

                // Content can change after docking, including a provider section being expanded.
                settings.CodexQuotaSectionExpanded = true;
                quota.UpdateView(null, [], settings, providers: providers);
                SettleLayout(quota);
                SettleLayout(upper);
                AssertStacked(PopupPlacementHelper.GetBounds(lower)!.Value);

                var oldQuotaHeight = quota.ActualHeight;
                sessionController.OnPopupResizeStarted();
                session.Width = 350;
                sessionController.OnPopupResizing(widthChanged: true);
                Assert.Equal(session.Width, quota.Width);
                sessionController.OnPopupDragged();
                SettleLayout(upper);
                AssertStacked(PopupPlacementHelper.GetBounds(lower)!.Value);
                Assert.Equal(oldQuotaHeight, quota.ActualHeight);

                quotaController.OnPopupResizeStarted();
                quota.Width = 380;
                quota.Height = 180;
                quota.SizeToContent = System.Windows.SizeToContent.Manual;
                quotaController.OnPopupResizing(widthChanged: true);
                quotaController.OnPopupDragged();
                SettleLayout(upper);
                AssertStacked(PopupPlacementHelper.GetBounds(lower)!.Value);
                Assert.Equal(quota.Width, session.Width);
                Assert.Equal(180, quotaController.CapturePinnedPopup()!.Height);

                var reopened = moveSession ? lowerController : upperController;
                var originalBounds = PopupPlacementHelper.GetBounds(reopened.Window);
                reopened.ToggleVisibility();
                Assert.False(reopened.Window.IsVisible);
                Assert.Null(coordinator.IsStackedAbove(upperController, lowerController));
                reopened.ToggleFromClick();
                SettleLayout(upper);
                Assert.Equal(originalBounds, PopupPlacementHelper.GetBounds(reopened.Window));
                Assert.True(coordinator.IsStackedAbove(upperController, lowerController));

                reopened.OnPopupResizeStarted();
                reopened.Window.Width = 360;
                reopened.OnPopupResizing(widthChanged: true);
                reopened.OnPopupDragged();
                SettleLayout(upper);
                Assert.Equal(360, upper.Width);
                Assert.Equal(360, lower.Width);
                AssertStacked(PopupPlacementHelper.GetBounds(lower)!.Value);

                var savedUpper = upperController.CapturePinnedPopup();
                var savedLower = lowerController.CapturePinnedPopup();
                Assert.True(coordinator.IsStackedAbove(upperController, lowerController));
                (clickUpper ? upperController : lowerController).OnMouseClick(null, new System.Windows.Forms.MouseEventArgs(
                    System.Windows.Forms.MouseButtons.Left, 1, 0, 0, 0));
                Assert.False(upper.IsVisible);
                Assert.False(lower.IsVisible);
                Assert.Null(upperController.CapturePinnedPopup());
                Assert.Null(lowerController.CapturePinnedPopup());
                lowerController.RestorePinnedPopup();
                upperController.RestorePinnedPopup();
                coordinator.RestoreStack(upperController, lowerController);
                SettleLayout(upper);
                Assert.Equal(savedUpper, upperController.CapturePinnedPopup());
                Assert.Equal(savedLower, lowerController.CapturePinnedPopup());
                Assert.True(coordinator.IsStackedAbove(upperController, lowerController));

                if (moveSession)
                {
                    session.SetPinned(false);
                }
                else
                {
                    quota.SetPinned(false);
                }
                Assert.True(lower.IsVisible);
                Assert.True(lowerController.IsPinned);
                Assert.Null(coordinator.IsStackedAbove(upperController, lowerController));
                upperController.ShowFromClick();
                SettleLayout(upper);
                Assert.True(coordinator.IsStackedAbove(upperController, lowerController));

                // A window on the same screen edge with a different vertical gap stays independent.
                lowerController.ToggleVisibility();
                var above = PopupPlacementHelper.GetBounds(upper)!.Value;
                NativeMethods.MoveWindowWithoutActivation(new WindowInteropHelper(upper).Handle,
                    above.Left, above.Top + 20);
                upperController.OnPopupDragged();
                lowerController.ToggleFromClick();
                SettleLayout(upper);
                Assert.Null(coordinator.IsStackedAbove(upperController, lowerController));

                void DropAtCorner(Window window, TrayPopupController controller)
                {
                    var bounds = PopupPlacementHelper.GetBounds(window)!.Value;
                    NativeMethods.MoveWindowWithoutActivation(new WindowInteropHelper(window).Handle,
                        leftEdge ? area.Left - 16 : area.Right - bounds.Width + 16, area.Bottom - bounds.Height + 20);
                    controller.OnPopupDragged();
                }

                void AssertStacked(Rectangle expectedLower)
                {
                    var actualUpper = PopupPlacementHelper.GetBounds(upper)!.Value;
                    Assert.InRange(actualUpper.Left, expectedLower.Left - 1, expectedLower.Left + 1);
                    Assert.InRange(actualUpper.Width, expectedLower.Width - 1, expectedLower.Width + 1);
                    Assert.Equal(expectedLower.Top - margin, actualUpper.Bottom);
                    Assert.True(actualUpper.Top >= area.Top + margin);
                    Assert.Equal(expectedLower, PopupPlacementHelper.GetBounds(lower));
                }
            }
            finally
            {
                quota.Close();
                session.CloseForShutdown();
            }
        });
    }

    [Fact]
    public void SharedControllerHidesTheOtherUnpinnedPopupAndKeepsPinnedWindows()
    {
        RunSta(() =>
        {
            var coordinator = new TrayPopupCoordinator();
            var settings = new AppSettings();
            var limits = new PopupWindow(settings);
            var session = new SessionPopupWindow(settings.Language);
            using var limitsController = new TrayPopupController(limits, () => limits.IsPinned, limits.SetPinned,
                () => limits.IsSettingsOpen, coordinator, true);
            using var sessionController = new TrayPopupController(session, () => session.IsPinned, session.SetPinned,
                () => false, coordinator, true);

            try
            {
                limits.Show();
                sessionController.ShowFromClick();
                Assert.False(limits.IsVisible);
                Assert.True(session.IsVisible);
                Assert.True(session.IsPinned);

                limitsController.ShowFromClick();
                Assert.True(limits.IsVisible);
                Assert.True(session.IsVisible);

                session.SetPinned(false);
                coordinator.Opening(limitsController);
                Assert.False(session.IsVisible);
                Assert.True(limits.IsVisible);
            }
            finally
            {
                session.CloseForShutdown();
                limits.Close();
            }
        });
    }

    [Fact]
    public void SettingsControlsApplyVisibilityStyleAndAnimationWithoutRestart()
    {
        RunSta(() =>
        {
            var settings = new AppSettings();
            var limits = new PopupWindow(settings);
            var popup = new SessionPopupWindow(settings.Language);
            using var tray = new SessionTrayManager(popup, settings, new TrayPopupCoordinator());
            try
            {
                popup.SettingsChanged += tray.ApplySettings;
                Assert.Null(limits.FindName("ShowSessionIconCheck"));
                Assert.Null(limits.FindName("EnableLiveHudCheck"));
                Assert.Null(limits.FindName("PausePollingCheck"));
                var checkbox = Assert.IsType<CheckBox>(popup.FindName("ShowSessionIconCheck"));
                var styles = Assert.IsType<ComboBox>(popup.FindName("SessionStyleCombo"));
                Assert.Equal("Show Session Monitor icon in the system tray", checkbox.Content);
                var running = CreateSession() with { RunState = SessionRunState.RunningTools };
                Assert.True(tray.IsVisible);
                Assert.False(tray.IsAnimationActive);

                tray.UpdateSnapshot(Snapshot(running));
                Assert.True(tray.IsAnimationActive);
                Assert.Equal(12, tray.BufferedFrameCount);

                checkbox.IsChecked = false;
                Assert.False(settings.ShowSessionMonitorIcon);
                Assert.False(tray.IsVisible);
                Assert.False(tray.IsAnimationActive);
                Assert.Equal(0, tray.BufferedFrameCount);

                tray.ShowSettings();
                Assert.True(popup.IsVisible);
                Assert.True(popup.IsSettingsOpen);
                Assert.False(tray.IsVisible);

                styles.SelectedIndex = 2;
                Assert.Equal(SessionIconStyle.TokenSparkBars, settings.SessionIconStyle);
                checkbox.IsChecked = true;
                Assert.True(tray.IsVisible);
                Assert.True(tray.IsAnimationActive);
                Assert.Equal(12, tray.BufferedFrameCount);

                tray.UpdateSnapshot(Snapshot(running with { RunState = SessionRunState.Idle }));
                Assert.False(tray.IsAnimationActive);
                Assert.Equal(0, tray.BufferedFrameCount);
                Assert.True(tray.IsVisible);

                var hud = Assert.IsType<CheckBox>(popup.FindName("EnableLiveHudCheck"));
                var loop = popup.ToolLoopHudCheck;
                var countdown = popup.CacheTtlHudCheck;
                hud.IsChecked = true;
                Assert.True(loop.IsVisible);
                Assert.True(countdown.IsVisible);
                loop.IsChecked = false;
                loop.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                countdown.IsChecked = false;
                countdown.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                hud.IsChecked = false;
                Assert.False(settings.EnableLiveHudNotifications);
                Assert.False(settings.ShowToolLoopHudNotifications);
                Assert.False(settings.ShowCacheTtlHudCountdown);
                Assert.False(loop.IsVisible);
                Assert.False(countdown.IsVisible);
            }
            finally
            {
                popup.CloseForShutdown();
                limits.Close();
            }
        });
    }

    [Fact]
    public void SettingsPersistVisibilityAndStylesAndDefaultOlderSettings()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var store = new SettingsStore(directory.FullName);
            Assert.True(store.Load().ShowSessionMonitorIcon);

            File.WriteAllText(store.FilePath, """{"PollIntervalMinutes":10}""");
            var settings = store.Load();
            Assert.True(settings.ShowSessionMonitorIcon);
            Assert.Equal(SessionIconStyle.ContextFireIceRing, settings.SessionIconStyle);

            foreach (var style in Enum.GetValues<SessionIconStyle>())
            {
                settings.ShowSessionMonitorIcon = false;
                settings.SessionIconStyle = style;
                store.Save(settings);

                Assert.Contains($"\"SessionIconStyle\": \"{style}\"", File.ReadAllText(store.FilePath));
                var reloaded = store.Load();
                Assert.False(reloaded.ShowSessionMonitorIcon);
                Assert.Equal(style, reloaded.SessionIconStyle);
                Assert.Equal(10, reloaded.PollIntervalMinutes);
            }

            File.WriteAllText(store.FilePath, """{"ShowSessionMonitorIcon":false,"SessionIconStyle":"FutureStyle"}""");
            var unknown = store.Load();
            Assert.False(unknown.ShowSessionMonitorIcon);
            Assert.Equal(SessionIconStyle.ContextFireIceRing, unknown.SessionIconStyle);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static int PixelHash(Icon icon)
    {
        using var bitmap = icon.ToBitmap();
        var hash = new HashCode();
        for (var x = 0; x < bitmap.Width; x++)
        for (var y = 0; y < bitmap.Height; y++)
        {
            hash.Add(bitmap.GetPixel(x, y).ToArgb());
        }
        return hash.ToHashCode();
    }

    private static ConversationSession CreateSession(DateTimeOffset? now = null, AiProvider provider = AiProvider.Antigravity)
    {
        var timestamp = now ?? Now;
        var model = provider == AiProvider.Codex ? "gpt-6" : "Carbon Hi";
        SessionTurn[] turns =
        [
            new(timestamp.AddSeconds(-2), model, new SessionTokenUsage(18_500, 0, 0)),
            new(timestamp, model, new SessionTokenUsage(19_440, 88_560, 1_500))
        ];
        var log = new SessionTelemetryLog(provider, "session", "Session", model, timestamp,
            SessionRunState.Idle, turns, [], [])
        {
            ContextTokens = 108_000,
            LastCacheActivityUtc = timestamp
        };
        return new ConversationSession(log, SessionRunState.Idle, CacheWarmthState.Hot, TimeSpan.FromSeconds(220),
            log.ContextTokens, turns[1].Tokens, 0, new QuotaCost(14.2, 1), [], []);
    }

    private static SessionMonitorSnapshot Snapshot(ConversationSession session) =>
        new(Now, [session], new Dictionary<AiProvider, QuotaCapacityEstimate>());

    internal static void RunSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception exception)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }

    [Fact]
    public void FullScreenPopupsShareTheDisplayAndRestoreTheirSavedMode()
    {
        RunSta(() =>
        {
            var screen = System.Windows.Forms.Screen.PrimaryScreen!;
            var bounds = screen.Bounds;
            var display = NativeMethods.DisplayId(screen.DeviceName);
            var position = new PopupGeometry(bounds.Left + 40, bounds.Top + 40, FullScreenDisplay: display);
            var quota = new PopupWindow(new AppSettings());
            var session = new SessionPopupWindow(AppLanguage.En);
            var coordinator = new TrayPopupCoordinator();
            using var left = new TrayPopupController(quota, () => quota.IsPinned, quota.SetPinned,
                () => false, coordinator, false, position);
            using var right = new TrayPopupController(session, () => session.IsPinned, session.SetPinned,
                () => false, coordinator, false, position);
            try
            {
                left.RestorePinnedPopup();
                Assert.Equal(bounds, PopupPlacementHelper.GetBounds(quota));

                right.RestorePinnedPopup();
                var half = bounds.Width / 2;
                Assert.Equal(new Rectangle(bounds.Left, bounds.Top, half, bounds.Height),
                    PopupPlacementHelper.GetBounds(quota));
                Assert.Equal(new Rectangle(bounds.Left + half, bounds.Top, bounds.Width - half, bounds.Height),
                    PopupPlacementHelper.GetBounds(session));

                right.ToggleVisibility();
                Assert.Equal(bounds, PopupPlacementHelper.GetBounds(quota));
                right.ToggleVisibility();
                Assert.Equal(display, right.CapturePinnedPopup()?.FullScreenDisplay);

                PressKey(quota, Key.F11);
                Assert.False(PopupPresentation.IsActive(quota));
                Assert.Null(left.CapturePinnedPopup()?.FullScreenDisplay);
                PressKey(quota, Key.F11);
                Assert.True(PopupPresentation.IsActive(quota));
                PressKey(session, Key.F11);
                Assert.False(PopupPresentation.IsActive(session));

                PressKey(quota, Key.Escape);
                Assert.False(PopupPresentation.IsActive(quota));
                Assert.True(quota.IsVisible);
                Assert.True(quota.IsPinned);

                PressKey(quota, Key.Escape);
                Assert.False(quota.IsVisible);
                Assert.False(quota.IsPinned);
                Assert.True(session.IsVisible);
            }
            finally
            {
                quota.Hide();
                session.CloseForShutdown();
                quota.Close();
            }
        });
    }

    [Fact]
    public void FullScreenPopupsFollowNativeMovesBetweenDisplays()
    {
        var source = System.Windows.Forms.Screen.PrimaryScreen!;
        var destination = System.Windows.Forms.Screen.AllScreens.FirstOrDefault(screen => !screen.Primary);
        if (destination is null)
            return;

        RunSta(() =>
        {
            var sourceId = NativeMethods.DisplayId(source.DeviceName);
            var destinationId = NativeMethods.DisplayId(destination.DeviceName);
            var position = new PopupGeometry(source.Bounds.Left + 40, source.Bounds.Top + 40, FullScreenDisplay: sourceId);
            var quota = new PopupWindow(new AppSettings());
            var session = new SessionPopupWindow(AppLanguage.En);
            var coordinator = new TrayPopupCoordinator();
            using var left = new TrayPopupController(quota, () => quota.IsPinned, quota.SetPinned,
                () => false, coordinator, false, position);
            using var right = new TrayPopupController(session, () => session.IsPinned, session.SetPinned,
                () => false, coordinator, false, position);
            try
            {
                left.RestorePinnedPopup();
                right.RestorePinnedPopup();
                var handle = new WindowInteropHelper(session).Handle;
                var bounds = destination.Bounds;
                NativeMethods.SetWindowBounds(handle, new Rectangle(bounds.X + 24, bounds.Y + 24, 450, 450));
                session.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
                coordinator.UpdatePresentation();

                Assert.Equal(source.Bounds, PopupPlacementHelper.GetBounds(quota));
                Assert.Equal(bounds, PopupPlacementHelper.GetBounds(session));
                Assert.Equal(position with { FullScreenDisplay = destinationId }, right.CapturePinnedPopup());

                NativeMethods.SetWindowBounds(handle, new Rectangle(source.Bounds.X + 24, source.Bounds.Y + 24, 450, 450));
                session.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
                var half = source.Bounds.Width / 2;
                Assert.Equal(new Rectangle(source.Bounds.X + half, source.Bounds.Y, source.Bounds.Width - half, source.Bounds.Height),
                    PopupPlacementHelper.GetBounds(session));
                Assert.Equal(sourceId, right.FullScreenDisplay);
            }
            finally
            {
                session.CloseForShutdown();
                quota.Close();
            }
        });
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public void RightClickHidesEitherPopupImmediatelyFromItsBackground(bool monitor, bool pinned)
    {
        RunSta(() =>
        {
            var quota = new PopupWindow(new AppSettings());
            var session = new SessionPopupWindow(AppLanguage.En);
            Window window = monitor ? session : quota;
            Func<bool> isPinned = monitor ? () => session.IsPinned : () => quota.IsPinned;
            Action<bool> setPinned = monitor ? session.SetPinned : quota.SetPinned;
            using var controller = new TrayPopupController(window, isPinned, setPinned,
                () => false, new TrayPopupCoordinator(), true);
            try
            {
                var area = System.Windows.Forms.Screen.PrimaryScreen!.WorkingArea;
                var anchor = new NativeMethods.POINT { X = area.Right - 1, Y = area.Bottom - 1 };
                controller.ShowPopupAtAnchor(anchor, pinned, activate: false);
                Assert.Equal(pinned, isPinned());

                var toggle = (ToggleButton)window.FindName("HeaderActionsToggle");
                Assert.False(RightClick(toggle));
                Assert.True(window.IsVisible);

                var header = (System.Windows.UIElement)window.FindName(monitor ? "DragHeader" : "HeaderBar");
                Assert.True(RightClick(header));
                Assert.False(window.IsVisible);
                Assert.False(isPinned());
                Assert.False(controller.IsHoverWatchActive);
            }
            finally
            {
                session.CloseForShutdown();
                quota.Close();
            }
        });
    }

    private static bool RightClick(System.Windows.UIElement target)
    {
        var input = new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice,
            Environment.TickCount, System.Windows.Input.MouseButton.Right)
        {
            RoutedEvent = System.Windows.Input.Mouse.PreviewMouseDownEvent
        };
        target.RaiseEvent(input);
        return input.Handled;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PopupZoomScalesAndResetsEachModeIndependently(bool monitor)
    {
        RunSta(() =>
        {
            var quota = new PopupWindow(new AppSettings());
            var session = new SessionPopupWindow(AppLanguage.En);
            Window window = monitor ? session : quota;
            using var controller = new TrayPopupController(window, () => false, _ => { },
                () => false, new TrayPopupCoordinator(), true);
            try
            {
                var width = window.Width;
                var content = (System.Windows.FrameworkElement)((Border)window.Content).Child;
                Assert.False(controller.TryZoom(Key.Add, ModifierKeys.None));
                Assert.False(controller.TryZoom(Key.OemPlus, ModifierKeys.Control | ModifierKeys.Alt));
                Assert.True(controller.TryZoom(Key.OemPlus, ModifierKeys.Control | ModifierKeys.Shift));
                Assert.Equal(1.1, content.LayoutTransform.Value.M11, 6);
                Assert.Equal(width * 1.1, window.Width, 6);
                Assert.True(controller.TryZoom(Key.Add, ModifierKeys.Control));
                Assert.Equal(1.2, content.LayoutTransform.Value.M22, 6);
                Assert.True(controller.TryZoom(Key.Subtract, ModifierKeys.Control));
                Assert.True(controller.TryZoom(Key.OemMinus, ModifierKeys.Control));
                Assert.True(controller.TryZoom(Key.OemMinus, ModifierKeys.Control));
                Assert.Equal(0.9, content.LayoutTransform.Value.M11, 6);
                Assert.Equal(width, window.Width, 6);
                Assert.True(controller.TryZoom(Key.NumPad0, ModifierKeys.Control));
                Assert.True(content.LayoutTransform.Value.IsIdentity);
                Assert.Equal(width, window.Width, 6);

                window.ShowActivated = false;
                window.Show();
                SendWheel(window, 120, control: false);
                SendWheel(window, -120, control: false);
                Assert.True(content.LayoutTransform.Value.IsIdentity);
                SendWheel(window, 60, control: true);
                Assert.True(content.LayoutTransform.Value.IsIdentity);
                SendWheel(window, 60, control: true);
                Assert.Equal(1.1, content.LayoutTransform.Value.M11, 6);
                var presentation = new PopupPresentation(window);
                var bounds = System.Windows.Forms.Screen.PrimaryScreen!.Bounds;
                presentation.Show(bounds);
                var fit = Math.Clamp(Math.Min(window.Width / 390, window.Height / (monitor ? 435 : 460)), 0.6, 2.8);
                Assert.Equal(fit, content.LayoutTransform.Value.M11, 6);
                SendWheel(window, 240, control: true);
                Assert.Equal(fit * 1.2, content.LayoutTransform.Value.M11, 6);
                SendWheel(window, -120, control: true);
                Assert.Equal(fit * 1.1, content.LayoutTransform.Value.M11, 6);
                presentation.Restore();
                Assert.Equal(1.1, content.LayoutTransform.Value.M11, 6);
                AssertWithinDevicePixel(window, width * 1.1, window.Width);
                Assert.True(controller.TryZoom(Key.D0, ModifierKeys.Control));
                Assert.True(content.LayoutTransform.Value.IsIdentity);
                presentation.Show(bounds);
                Assert.Equal(fit * 1.1, content.LayoutTransform.Value.M11, 6);
                Assert.True(controller.TryZoom(Key.D0, ModifierKeys.Control));
                Assert.Equal(fit, content.LayoutTransform.Value.M11, 6);
                presentation.Restore();
                Assert.True(content.LayoutTransform.Value.IsIdentity);
                AssertWithinDevicePixel(window, width, window.Width);
            }
            finally
            {
                session.CloseForShutdown();
                quota.Close();
            }
        });
    }

    [Theory]
    [InlineData(false, 120, 90)]
    [InlineData(true, 130, 150)]
    public void PopupZoomRestoresBothModesWithTheSavedWindowGeometry(bool monitor, int compact, int fullScreen)
    {
        RunSta(() =>
        {
            var screen = System.Windows.Forms.Screen.PrimaryScreen!;
            var bounds = screen.Bounds;
            var geometry = new PopupGeometry(bounds.Left + 40, bounds.Top + 40, Width: 390,
                FullScreenDisplay: NativeMethods.DisplayId(screen.DeviceName));
            var quota = new PopupWindow(new AppSettings());
            var session = new SessionPopupWindow(AppLanguage.En);
            Window window = monitor ? session : quota;
            var pinned = false;
            var zoom = new PopupZoomSettings(compact, fullScreen);
            using var controller = new TrayPopupController(window, () => pinned, value => pinned = value,
                () => false, new TrayPopupCoordinator(), false, geometry, rememberSize: true, zoomSettings: zoom);
            try
            {
                var content = (System.Windows.FrameworkElement)((Border)window.Content).Child;
                Assert.Equal(compact / 100.0, content.LayoutTransform.Value.M11, 6);
                var restoredWidth = 390 * compact / 100.0;
                Assert.Equal(restoredWidth, window.Width, 6);

                controller.RestorePinnedPopup();
                var fit = Math.Clamp(Math.Min(window.Width / 390, window.Height / (monitor ? 435 : 460)), 0.6, 2.8);
                Assert.Equal(fit * fullScreen / 100, content.LayoutTransform.Value.M11, 6);
                Assert.Equal(geometry, controller.CapturePinnedPopup());

                var changes = 0;
                controller.ZoomChanged += () => changes++;
                Assert.True(controller.TryZoom(Key.D0, ModifierKeys.Control));
                Assert.True(controller.TryZoom(Key.D0, ModifierKeys.Control));
                Assert.Equal(1, changes);
                Assert.Equal(zoom with { FullScreenPercent = 100 }, controller.ZoomSettings);

                controller.TogglePresentation();
                Assert.Equal(compact / 100.0, content.LayoutTransform.Value.M11, 6);
                AssertWithinDevicePixel(window, restoredWidth, window.Width);
                AssertWithinDevicePixel(window, 390, controller.CapturePinnedPopup()!.Width!.Value);
            }
            finally
            {
                session.CloseForShutdown();
                quota.Close();
            }
        });
    }

    private static void SendWheel(Window window, short delta, bool control)
    {
        var wheelData = (unchecked((uint)delta) << 16) | (control ? 0x0008u : 0u);
        SendMessage(new WindowInteropHelper(window).Handle, 0x020A, unchecked((nint)(nuint)wheelData), IntPtr.Zero);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr handle, int message, IntPtr wParam, IntPtr lParam);

    [Fact]
    public void FullScreenDoubleClickAcceptsBackgroundAndSkipsInteractiveContent()
    {
        RunSta(() =>
        {
            var blank = new Grid();
            var scroll = new ScrollViewer { Content = blank };
            Assert.True(TrayPopupController.IsPresentationBackground(blank));
            Assert.True(TrayPopupController.IsPresentationBackground(scroll));

            var text = new TextBlock { Text = "Open details" };
            blank.Children.Add(new ToggleButton { Content = text });
            Assert.False(TrayPopupController.IsPresentationBackground(text));
            Assert.False(TrayPopupController.IsPresentationBackground(new ScrollBar()));
            Assert.False(TrayPopupController.IsPresentationBackground(new HistoryChartControl()));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PopupDragHitTestAcceptsEmptySpaceBelowContent(bool sessionMonitor)
    {
        RunSta(() =>
        {
            Window popup = sessionMonitor ? new SessionPopupWindow(AppLanguage.En) : new PopupWindow(new AppSettings());
            try
            {
                var frame = (Border)popup.Content;
                var body = (ScrollViewer)popup.FindName("BodyScrollViewer");
                popup.ShowActivated = false;
                popup.Left = -3000;
                popup.SizeToContent = System.Windows.SizeToContent.Manual;
                popup.Width = 460;
                popup.Height = 960;
                popup.Show();
                popup.UpdateLayout();

                var belowContent = body.TranslatePoint(new System.Windows.Point(body.ActualWidth / 2, body.ActualHeight - 20), frame);
                var source = frame.InputHitTest(belowContent);
                Assert.NotNull(source);
                Assert.True(PopupBackgroundDrag.IsBackground(frame, body, source), $"Hit {source.GetType().Name}");

                var toggle = (ToggleButton)popup.FindName("HeaderActionsToggle");
                var overToggle = toggle.TranslatePoint(new System.Windows.Point(toggle.ActualWidth / 2, toggle.ActualHeight / 2), frame);
                Assert.False(PopupBackgroundDrag.IsBackground(frame, body, frame.InputHitTest(overToggle)));
                var scrollbar = Assert.IsType<ScrollBar>(body.Template.FindName("PART_VerticalScrollBar", body));
                Assert.False(PopupBackgroundDrag.IsBackground(frame, body, scrollbar));
            }
            finally
            {
                if (popup is SessionPopupWindow session)
                    session.CloseForShutdown();
                else
                    popup.Close();
            }
        });
    }

    private static void PressKey(Window window, Key key)
    {
        var input = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
            System.Windows.PresentationSource.FromVisual(window)!, Environment.TickCount, key)
        {
            RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent
        };
        window.RaiseEvent(input);
        if (!input.Handled)
        {
            input.RoutedEvent = System.Windows.Input.Keyboard.KeyDownEvent;
            window.RaiseEvent(input);
        }
        Assert.True(input.Handled);
    }

    private static void AssertWithinDevicePixel(Window window, double expected, double actual)
    {
        var handle = new WindowInteropHelper(window).Handle;
        var pixels = Math.Abs(expected - actual) * NativeMethods.GetDpiForWindow(handle) / 96d;
        Assert.InRange(pixels, 0, 1.00001);
    }

    private static void AssertPopupGeometry(Window window, PopupGeometry expected, PopupGeometry? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(expected with { Width = null, Height = null }, actual with { Width = null, Height = null });
        AssertWithinDevicePixel(window, expected.Width!.Value, actual.Width!.Value);
        AssertWithinDevicePixel(window, expected.Height!.Value, actual.Height!.Value);
    }
}
