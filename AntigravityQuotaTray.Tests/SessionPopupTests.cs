using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;
using AntigravityQuotaTray.UI;
using Xunit;

namespace AntigravityQuotaTray.Tests;

public sealed class SessionPopupTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
    private static readonly ProviderAvailability Both = new(true, true);

    [Theory]
    [InlineData(AiProvider.Codex, "00112233-4455-6677-8899-aabbccddeeff", "codex://threads/00112233-4455-6677-8899-aabbccddeeff")]
    [InlineData(AiProvider.Codex, "../settings", "codex://launch")]
    [InlineData(AiProvider.Antigravity, "chat", "antigravity://focus")]
    public void MiddleClickTargetsTheRegisteredApp(AiProvider provider, string id, string expected) =>
        Assert.Equal(expected, new SessionKey(provider, id).AppTarget);

    [Fact]
    public void AntigravityActivationPrefersMatchingWindowAndFallsBackToProtocolOnlyWhenHidden()
    {
        var first = new AppWindow(101, 1000, "Other chat - Antigravity", false);
        var truncated = new AppWindow(202, 1000, "Home controls - ani…", true);
        nint? focused = null;
        string? launched = null;

        SessionAppActivator.Activate(
            new SessionKey(AiProvider.Antigravity, "chat-1"),
            "Home controls - animation",
            () => [first, truncated],
            window => { focused = window.Handle; return true; },
            uri => launched = uri);

        Assert.Equal(202, focused);
        Assert.Null(launched);

        focused = null;
        string? switchedTo = null;
        SessionAppActivator.Activate(
            new SessionKey(AiProvider.Antigravity, "chat-2"),
            "Unmatched session",
            () => [first, truncated],
            window => { focused = window.Handle; return true; },
            uri => launched = uri,
            (_, title) => switchedTo = title);

        Assert.Equal(101, focused);
        Assert.Equal("Unmatched session", switchedTo);
        Assert.Null(launched);

        Assert.Equal(2, SessionAppActivator.SidebarNameMatchRank("Poprawki Do Streszczenia TLDR", "Poprawki Do Streszczenia TLDR"));
        Assert.Equal(1, SessionAppActivator.SidebarNameMatchRank("Poprawki Do Streszczenia TLDR 5m", "Poprawki Do Streszczenia TLDR"));
        Assert.Equal(1, SessionAppActivator.SidebarNameMatchRank("Poprawki Do Streszczenia…", "Poprawki Do Streszczenia TLDR"));
        Assert.Equal(0, SessionAppActivator.SidebarNameMatchRank("Inna sesja", "Poprawki Do Streszczenia TLDR"));

        focused = null;
        SessionAppActivator.Activate(
            new SessionKey(AiProvider.Antigravity, "chat-3"),
            "Any session",
            () => [],
            window => { focused = window.Handle; return true; },
            uri => launched = uri);

        Assert.Null(focused);
        Assert.Equal("antigravity://focus", launched);

        launched = null;
        SessionAppActivator.Activate(
            new SessionKey(AiProvider.Codex, "00112233-4455-6677-8899-aabbccddeeff"),
            "Codex session",
            () => [first],
            window => { focused = window.Handle; return true; },
            uri => launched = uri);

        Assert.Null(focused);
        Assert.Equal("codex://threads/00112233-4455-6677-8899-aabbccddeeff", launched);
    }

    [Theory]
    [InlineData(AiProvider.Codex)]
    [InlineData(AiProvider.Antigravity)]
    public void ImportedProviderIconSurvivesReloadAndFallsBackAfterDeletion(AiProvider provider)
    {
        SessionTrayTests.RunSta(() =>
        {
            var directory = System.IO.Directory.CreateTempSubdirectory();
            try
            {
                var store = new SettingsStore(directory.FullName);
                store.Save(new AppSettings { CustomIconFolder = directory.FullName });
                var icons = new SessionIconLibrary();
                icons.Configure(directory.FullName);
                var fallback = icons.Provider(provider);
                Assert.IsType<DrawingImage>(fallback);
                var exe = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                icons.Import(exe, directory.FullName, provider, false);
                Assert.IsAssignableFrom<BitmapSource>(icons.Provider(provider));
                Assert.Throws<System.IO.IOException>(() => icons.Import(exe, directory.FullName, provider, false));

                var restored = new SessionIconLibrary();
                restored.Configure(store.Load().CustomIconFolder);
                Assert.IsAssignableFrom<BitmapSource>(restored.Provider(provider));
                var file = System.IO.Path.Combine(directory.FullName, SessionIconLibrary.ProviderName(provider) + ".png");
                System.IO.File.Delete(file);
                Assert.True(restored.Refresh());
                Assert.Same(fallback, restored.Provider(provider));
                System.IO.File.WriteAllText(file, "invalid");
                Assert.True(restored.Refresh());
                Assert.Same(fallback, restored.Provider(provider));
            }
            finally { directory.Delete(true); }
        });
    }

    [Fact]
    public void LocalArtworkIsOptionalAndReleasesItsFile()
    {
        SessionTrayTests.RunSta(() =>
        {
            var path = System.IO.Path.GetTempFileName();
            try
            {
                System.IO.File.WriteAllText(path, "invalid image");
                Assert.Null(SessionIconLibrary.ReadOverride(path));
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(new WriteableBitmap(2, 2, 96, 96, PixelFormats.Bgra32, null)));
                using (var stream = System.IO.File.Create(path))
                    encoder.Save(stream);
                Assert.Equal(2, SessionIconLibrary.ReadOverride(path)!.PixelWidth);
                System.IO.File.Delete(path);
                Assert.Null(SessionIconLibrary.ReadOverride(path));
            }
            finally { System.IO.File.Delete(path); }
        });
    }

    [Fact]
    public void ModelBadgeUpdatesInPlaceAndKeepsOpacityWhenBackgroundIsDisabled()
    {
        SessionTrayTests.RunSta(() =>
        {
            var popup = new SessionPopupWindow(AppLanguage.En);
            try
            {
                var session = Session(AiProvider.Antigravity, "chat", Now);
                void Show(string model, string? effort) => popup.UpdateView(new(Now,
                    [session with { Log = session.Log with { CurrentModel = model, CurrentEffort = effort } }],
                    new Dictionary<AiProvider, QuotaCapacityEstimate>()), Both, AppStrings.English);
                Show("gemini-4-carbon-medium", null);
                var header = (ToggleButton)((StackPanel)popup.Accordion.Children[0]).Children[0];
                Assert.Equal(0.30, ((Brush)header.Tag).Opacity);
                Assert.Null(header.ToolTip);
                Assert.Contains("Medium", AutomationProperties.GetName(header));
                Show("gemini-4-neon", "high");
                Assert.Null(header.ToolTip);
                Assert.Contains("Gemini 4 Neon", AutomationProperties.GetName(header));
                Assert.Contains("High", AutomationProperties.GetName(header));
                popup.BackdropSlider.Value = 47;
                Assert.Equal(0.47, ((Brush)header.Tag).Opacity);
                popup.ModelBackdropCheck.IsChecked = false;
                popup.ModelBackdropCheck.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Null(header.Tag);
                Assert.Equal(47, popup.BackdropSlider.Value);
            }
            finally { popup.CloseForShutdown(); }
        });
    }

    [Fact]
    public void WindowFiltersKeepProviderQuotasAndPeriodUsageSeparate()
    {
        var old = Session(AiProvider.Antigravity, "old", Now.AddHours(-1));
        var future = Session(AiProvider.Codex, "future", Now.AddMinutes(1));
        var recent = Session(AiProvider.Codex, "recent", Now.AddMinutes(-1)) with { RunState = SessionRunState.Thinking };
        var worker = Session(AiProvider.Codex, "worker", Now.AddSeconds(-5));
        worker = worker with { Log = worker.Log with { IsSubagent = true } };
        var calibration = new QuotaCapacityEstimate(AiProvider.Codex, 100_000, 400_000);
        var snapshot = new SessionMonitorSnapshot(Now, [old, future, recent, worker],
            new Dictionary<AiProvider, QuotaCapacityEstimate> { [AiProvider.Codex] = calibration });

        Assert.Equal(new[] { recent, old }, SessionPopupState.Sessions(snapshot, Both, null, SessionWindow.Last2Hours).Select(entry => entry.Session));
        Assert.Equal([recent], SessionPopupState.Sessions(snapshot, Both, null, SessionWindow.Last30Minutes).Select(entry => entry.Session));
        Assert.Empty(SessionPopupState.Sessions(snapshot, Both, AiProvider.Antigravity, SessionWindow.Last30Minutes));
        Assert.Empty(SessionPopupState.Sessions(snapshot, new(true, false), AiProvider.Codex, SessionWindow.Last24Hours));

        var usage = SessionPopupState.Usage(snapshot, Both, null, SessionWindow.Last30Minutes);
        Assert.Equal(default, usage[0].Tokens);
        Assert.Equal(default, usage[0].Cost);
        Assert.Equal(recent.Tokens + worker.Tokens, usage[1].Tokens);
        Assert.Equal(calibration.Estimate(recent.WeightedTokens + worker.WeightedTokens), usage[1].Cost);
    }

    [Fact]
    public void ForegroundChatHighlightTracksProviderAndUniqueTitleWithoutExpandingRows()
    {
        SessionTrayTests.RunSta(() =>
        {
            var popup = new SessionPopupWindow(AppLanguage.En);
            try
            {
                var codex = Session(AiProvider.Codex, "codex", Now.AddMinutes(-20));
                codex = codex with { Log = codex.Log with { Title = "Shared title" } };
                var antigravity = Session(AiProvider.Antigravity, "antigravity", Now);
                antigravity = antigravity with { Log = antigravity.Log with { Title = codex.Title } };
                var snapshot = new SessionMonitorSnapshot(Now, [codex, antigravity],
                    new Dictionary<AiProvider, QuotaCapacityEstimate>());
                popup.UpdateView(snapshot, Both, AppStrings.English);
                var headers = popup.Accordion.Children.Cast<StackPanel>()
                    .Select(container => (ToggleButton)container.Children[0]).ToArray();
                var antigravityHeader = headers[0];
                var codexHeader = headers[1];
                Assert.True(codexHeader.Opacity < 1);

                popup.UpdateForegroundChat(new(AiProvider.Codex, codex.Title));
                Assert.Null(antigravityHeader.BorderBrush);
                Assert.NotNull(codexHeader.BorderBrush);
                Assert.Equal(1, codexHeader.Opacity);
                Assert.Equal("Active chat in Codex", AutomationProperties.GetItemStatus(codexHeader));
                Assert.False(codexHeader.IsChecked);

                var duplicate = codex with { Log = codex.Log with { Id = "duplicate" } };
                popup.UpdateView(snapshot with { Sessions = [codex, antigravity, duplicate] }, Both, AppStrings.English);
                Assert.Null(codexHeader.BorderBrush);

                popup.UpdateForegroundChat(new(AiProvider.Antigravity, antigravity.Title));
                Assert.NotNull(antigravityHeader.BorderBrush);
                Assert.Equal("Active chat in Antigravity", AutomationProperties.GetItemStatus(antigravityHeader));
                Assert.Null(codexHeader.BorderBrush);

                popup.UpdateView(snapshot, Both, AppStrings.English);
                popup.UpdateForegroundChat(new(AiProvider.Codex, codex.Title));
                Assert.NotNull(codexHeader.BorderBrush);
                popup.UpdateForegroundChat(null);
                Assert.Null(codexHeader.BorderBrush);
                Assert.Empty(AutomationProperties.GetItemStatus(codexHeader));
                Assert.True(codexHeader.Opacity < 1);
            }
            finally { popup.CloseForShutdown(); }
        });
    }

    [Fact]
    public void SwitchingSessionsCarriesChatTabAndScrollsToNewHeader()
    {
        SessionTrayTests.RunSta(() =>
        {
            var popup = new SessionPopupWindow(AppLanguage.En) { MaxHeight = 250, Left = -3000, Top = -3000 };
            try
            {
                var sessions = Enumerable.Range(0, 15)
                    .Select(index => Session(AiProvider.Codex, $"chat-{index}", Now.AddSeconds(-index))).ToArray();
                var snapshot = new SessionMonitorSnapshot(Now, sessions, new Dictionary<AiProvider, QuotaCapacityEstimate>());
                popup.UpdateView(snapshot, Both, AppStrings.English);
                popup.UpdateForegroundChat(new(AiProvider.Codex, sessions[0].Title));
                popup.Show();
                popup.UpdateLayout();
                ToggleButton Header(int index) => (ToggleButton)((StackPanel)popup.Accordion.Children[index]).Children[0];
                Click(Header(0));
                var details = Assert.IsType<SessionDetailsView>(DetailsBody(popup, 0).Child);
                details.SetMode(SessionDetailsView.ViewMode.Chat);

                popup.UpdateForegroundChat(new(AiProvider.Codex, sessions[12].Title));
                popup.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                popup.UpdateLayout();
                Assert.False(Header(0).IsChecked);
                Assert.True(Header(12).IsChecked);
                Assert.Equal(SessionDetailsView.ViewMode.Chat, Assert.IsType<SessionDetailsView>(DetailsBody(popup, 12).Child).Mode);
                Assert.True(popup.BodyScrollViewer.VerticalOffset > 0);
                Assert.InRange(Header(12).TranslatePoint(new Point(), popup.BodyScrollViewer).Y, -1, 2);

                Click(Header(4));
                popup.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                popup.UpdateLayout();
                Assert.True(Header(4).IsChecked);
                Assert.Equal(SessionDetailsView.ViewMode.Chat, Assert.IsType<SessionDetailsView>(DetailsBody(popup, 4).Child).Mode);
                Assert.InRange(Header(4).TranslatePoint(new Point(), popup.BodyScrollViewer).Y, -1, 2);
                popup.UpdateView(snapshot, Both, AppStrings.English);
                Assert.True(Header(4).IsChecked);
            }
            finally
            {
                popup.CloseForShutdown();
                popup.Dispatcher.InvokeShutdown();
            }
        });
    }

    [Fact]
    public void OldForegroundChatTemporarilyAppearsFirstWithoutChangingItsActivity()
    {
        SessionTrayTests.RunSta(() =>
        {
            var popup = new SessionPopupWindow(AppLanguage.En);
            try
            {
                var now = DateTimeOffset.UtcNow;
                var old = Session(AiProvider.Codex, "old", now.AddDays(-2));
                var recent = Session(AiProvider.Antigravity, "recent", now.AddMinutes(-1));
                var snapshot = new SessionMonitorSnapshot(now, [old],
                    new Dictionary<AiProvider, QuotaCapacityEstimate>());
                popup.UpdateView(snapshot, Both, AppStrings.English);
                Assert.Empty(popup.Accordion.Children);

                popup.UpdateForegroundChat(new(AiProvider.Codex, old.Title));
                var oldHeader = (ToggleButton)Assert.Single(popup.Accordion.Children.Cast<StackPanel>()).Children[0];
                Assert.NotNull(oldHeader.BorderBrush);
                Assert.Equal(1, oldHeader.Opacity);
                Assert.False(oldHeader.IsChecked);
                Assert.Equal(System.Windows.Visibility.Collapsed, popup.EmptyIllustration.Visibility);

                popup.UpdateView(snapshot with { Sessions = [old, recent] }, Both, AppStrings.English);
                Assert.Equal(2, popup.Accordion.Children.Count);
                Assert.Same(oldHeader, ((StackPanel)popup.Accordion.Children[0]).Children[0]);
                popup.UpdateForegroundChat(new(AiProvider.Antigravity, recent.Title));
                var recentHeader = (ToggleButton)Assert.Single(popup.Accordion.Children.Cast<StackPanel>()).Children[0];
                Assert.NotNull(recentHeader.BorderBrush);

                var resumed = old with { Log = old.Log with { LastActivityUtc = now } };
                popup.UpdateView(snapshot with { Sessions = [resumed, recent] }, Both, AppStrings.English);
                popup.UpdateForegroundChat(new(AiProvider.Codex, old.Title));
                popup.UpdateForegroundChat(null);
                Assert.Equal(2, popup.Accordion.Children.Count);
                Assert.Null(((ToggleButton)((StackPanel)popup.Accordion.Children[0]).Children[0]).BorderBrush);
            }
            finally { popup.CloseForShutdown(); }
        });
    }

    [Fact]
    public void AntigravityWindowTitleUsesTheFullDocumentTitleWhenTheCaptionIsShortened()
    {
        Assert.Equal("Home controls - animation", ForegroundChatTracker.AntigravityChatTitle("Home controls - ani...",
            ["Home controls - animation - Workspace - Antigravity", "Other session - Workspace - Antigravity"]));
        Assert.Equal("Short title", ForegroundChatTracker.AntigravityChatTitle("Short title", []));
        Assert.Null(ForegroundChatTracker.AntigravityChatTitle("Home controls - ani…",
            ["Home controls - animation - Workspace - Antigravity", "Home controls - animations - Workspace - Antigravity"]));
        Assert.Null(ForegroundChatTracker.AntigravityChatTitle("Home controls - ani...", ["Workspace - Antigravity"]));
    }

    [Fact]
    public void EmptyIllustrationAndHeaderStatusTrackTheFilteredSessionList()
    {
        SessionTrayTests.RunSta(() =>
        {
            var popup = new SessionPopupWindow(AppLanguage.Pl);
            try
            {
                var old = Session(AiProvider.Codex, "old", Now.AddHours(-1));
                var archived = old with { Log = old.Log with { Id = "archived", IsArchived = true } };
                var recent = Session(AiProvider.Codex, "recent", Now);
                var snapshot = new SessionMonitorSnapshot(Now, [old, archived], new Dictionary<AiProvider, QuotaCapacityEstimate>());
                popup.UpdateView(snapshot, Both, AppStrings.Polish);
                Assert.Empty(popup.Accordion.Children);
                Assert.Equal(Visibility.Visible, popup.EmptyIllustration.Visibility);
                Assert.Equal(Visibility.Collapsed, popup.StatusText.Visibility);
                Assert.Equal(Visibility.Collapsed, popup.StatusDot.Visibility);

                Click((Button)popup.PeriodFilters.Children[4]); // 2h
                Assert.Single(popup.Accordion.Children);
                Assert.Equal(Visibility.Collapsed, popup.EmptyIllustration.Visibility);
                Assert.Equal(Visibility.Visible, popup.StatusText.Visibility);
                Assert.Equal(Visibility.Visible, popup.StatusDot.Visibility);
                Click((Button)popup.PeriodFilters.Children[3]); // 30m
                Assert.Empty(popup.Accordion.Children);
                Assert.Equal(Visibility.Visible, popup.EmptyIllustration.Visibility);
                Assert.Equal(Visibility.Collapsed, popup.StatusText.Visibility);

                popup.UpdateView(snapshot with { Sessions = [old, recent] }, Both, AppStrings.Polish);
                Assert.Single(popup.Accordion.Children);
                Assert.Equal(Visibility.Collapsed, popup.EmptyIllustration.Visibility);

                popup.UpdateView(snapshot with { Sessions = [archived] }, Both, AppStrings.Polish);
                Assert.Empty(popup.Accordion.Children);
                Assert.Equal(Visibility.Visible, popup.EmptyIllustration.Visibility);
            }
            finally { popup.CloseForShutdown(); }
        });
    }

    [Fact]
    public void HistoryMiniatureSoftensSmallReboundsAndKeepsTheLatestReading()
    {
        SessionTrayTests.RunSta(() =>
        {
            var chart = new HistoryMiniature();
            double[] times = [0, .08, .23, .36, .40, .455, .49, .53, .59, .66, .71, .76, .86, .94, 1];
            int[] readings = [100, 100, 93, 88, 73, 66, 81, 68, 64, 56, 53, 15, 7, 0, 0];
            var history = times.Select((time, i) => new HistoryPoint(Now.AddHours(time), readings[i], null, null, null, null))
                .ToArray();
            chart.Update(history, Now, Now.AddHours(1), point => point.G5);
            chart.Measure(new Size(86, 19));
            chart.Arrange(new Rect(0, 0, 86, 19));
            var bitmap = new RenderTargetBitmap(86, 19, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(chart);
            var pixels = new byte[86 * 19 * 4];
            bitmap.CopyPixels(pixels, 86 * 4, 0);

            Assert.True(Alpha(42, 6) > Alpha(42, 5)); // The brief rebound is softened.
            Assert.Equal(0, Alpha(53, 12));
            Assert.Contains(Enumerable.Range(59, 7), x => Alpha(x, 12) > 0); // The larger drop stays local.
            Assert.Equal(0, Alpha(70, 12));
            Assert.InRange(Alpha(8, 2), 1, 254);
            Assert.Equal(255, Alpha(82, 16));
            byte Alpha(int x, int y) => pixels[(y * 86 + x) * 4 + 3];
        });
    }

    [Theory]
    [InlineData(false, 62)]
    [InlineData(true, 43)]
    public void HistoryMiniatureKeepsQuotaResetVerticalAcrossSparseReadings(bool hasResetTime, int resetX)
    {
        SessionTrayTests.RunSta(() =>
        {
            var chart = new HistoryMiniature();
            var end = Now.AddHours(1);
            HistoryPoint[] history =
            [
                new(Now.AddMinutes(-5), null, 8, null, null, null)
                {
                    GeminiWeeklyResetUtc = hasResetTime ? Now.AddMinutes(30) : null
                },
                new(Now.AddMinutes(45), null, hasResetTime ? 85 : 100, null, null, null)
            ];
            chart.Update(history, Now, end, point => point.G5, point => point.Gw,
                weeklyReset: point => point.GeminiWeeklyResetUtc);
            chart.Measure(new Size(86, 19));
            chart.Arrange(new Rect(0, 0, 86, 19));
            var bitmap = new RenderTargetBitmap(86, 19, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(chart);
            var pixels = new byte[86 * 19 * 4];
            bitmap.CopyPixels(pixels, 86 * 4, 0);

            Assert.All(Enumerable.Range(5, 76).Where(x => Math.Abs(x - resetX) > 1),
                x => Assert.Equal(0, Alpha(x, 9)));
            Assert.Contains(Enumerable.Range(resetX - 1, 3), x => Alpha(x, 9) > 0);
            Assert.Contains(new[] { 14, 15, 16 }, y => Alpha(resetX - 5, y) > 0);
            int resetRow = hasResetTime ? 5 : 3;
            Assert.Contains(Enumerable.Range(resetRow - 1, 3), y => Alpha(resetX + 5, y) is > 0 and < 255);
            byte Alpha(int x, int y) => pixels[(y * 86 + x) * 4 + 3];
        });
    }

    [Theory]
    [InlineData(100, 99, 3)]
    [InlineData(70, 70, 7)]
    [InlineData(1, 0, 16)]
    [InlineData(0, 1, 16)]
    public void HistoryMiniaturePlacesQuotaReadingsOnTheFullPercentScale(int opening, int latest, int row)
    {
        SessionTrayTests.RunSta(() =>
        {
            var chart = new HistoryMiniature();
            var end = Now.AddHours(1);
            HistoryPoint[] history =
            [
                new(Now, opening, null, null, null, null),
                new(end, latest, null, null, null, null)
            ];
            chart.Update(history, Now, end, point => point.G5);
            chart.Measure(new Size(86, 19));
            chart.Arrange(new Rect(0, 0, 86, 19));
            var bitmap = new RenderTargetBitmap(86, 19, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(chart);
            var pixel = new byte[4];
            bitmap.CopyPixels(new Int32Rect(82, row, 1, 1), pixel, 4, 0);

            Assert.Equal(255, pixel[3]);
        });
    }

    [Theory]
    [InlineData(2000, 1980, 3)]
    [InlineData(2000, 2000, 3)]
    [InlineData(2000, 1000, 10)]
    [InlineData(2000, 0, 16)]
    [InlineData(0, 0, 16)]
    public void HistoryMiniaturePlacesPrepaidCreditsOnZeroBasedScale(int opening, int latest, int row)
    {
        SessionTrayTests.RunSta(() =>
        {
            var chart = new HistoryMiniature();
            var end = Now.AddHours(1);
            HistoryPoint[] history =
            [
                new(Now, null, null, null, null, opening),
                new(end, null, null, null, null, latest)
            ];
            chart.Update(history, Now, end, point => point.Cr, autoScale: true);
            chart.Measure(new Size(86, 19));
            chart.Arrange(new Rect(0, 0, 86, 19));
            var bitmap = new RenderTargetBitmap(86, 19, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(chart);
            var pixel = new byte[4];
            bitmap.CopyPixels(new Int32Rect(82, row, 1, 1), pixel, 4, 0);

            Assert.Equal(255, pixel[3]);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HeaderActionsCloseOnOutsideClickAndKeepClicksWithinTheMenu(bool monitor)
    {
        SessionTrayTests.RunSta(() =>
        {
            var session = monitor ? new SessionPopupWindow(AppLanguage.En) : null;
            Window popup = session is not null ? session : new PopupWindow(new AppSettings());
            try
            {
                var toggle = Assert.IsType<ToggleButton>(popup.FindName("HeaderActionsToggle"));
                var actions = Assert.IsType<StackPanel>(popup.FindName("HeaderActions"));
                toggle.IsChecked = true;
                var button = Assert.IsType<Button>(actions.Children[0]);
                PressMouse(button);
                Assert.True(toggle.IsChecked);
                PressMouse(toggle);
                Assert.True(toggle.IsChecked);
                Assert.False(PressMouse(Assert.IsType<ScrollViewer>(popup.FindName("BodyScrollViewer"))));
                Assert.False(toggle.IsChecked);
            }
            finally
            {
                if (session is not null)
                    session.CloseForShutdown();
                else
                    popup.Close();
            }

            static bool PressMouse(UIElement target)
            {
                var press = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                {
                    RoutedEvent = Mouse.PreviewMouseDownEvent
                };
                target.RaiseEvent(press);
                return press.Handled;
            }
        });
    }

    [Fact]
    public void ShortFiltersKeepRecentForksUnderTheirOriginalChat()
    {
        var source = Session(AiProvider.Codex, "source", Now.AddHours(-2));
        var fork = Session(AiProvider.Codex, "fork", Now.AddMinutes(-7));
        fork = fork with { Log = fork.Log with { ParentSessionId = "SOURCE" } };
        var other = Session(AiProvider.Codex, "other", Now.AddMinutes(-13));
        var snapshot = new SessionMonitorSnapshot(Now, [fork, source, other], new Dictionary<AiProvider, QuotaCapacityEstimate>());

        Assert.Empty(SessionPopupState.Sessions(snapshot, Both, null, SessionWindow.Last5Minutes));
        var entries = SessionPopupState.Sessions(snapshot, Both, null, SessionWindow.Last10Minutes);
        Assert.Equal([new(source, null), new(fork, SessionKey.From(source))], entries);
        Assert.Equal([source, fork, other], SessionPopupState.Sessions(snapshot, Both, null, SessionWindow.Last15Minutes)
            .Select(entry => entry.Session));
        var withoutParent = snapshot with { Sessions = [fork] };
        Assert.Empty(SessionPopupState.Sessions(withoutParent, Both, null, SessionWindow.Last10Minutes));
        Assert.Equal(fork, Assert.Single(SessionPopupState.Sessions(withoutParent, Both, null,
            SessionWindow.Last10Minutes, SessionKey.From(fork))).Session);
    }

    [Fact]
    public void ArchivedParentHidesIdleDescendantsButRunningForkRemainsVisibleUntilItStops()
    {
        var parent = Session(AiProvider.Codex, "parent", Now);
        parent = parent with { Log = parent.Log with { IsArchived = true } };
        var fork = Session(AiProvider.Codex, "fork", Now);
        fork = fork with { Log = fork.Log with { ParentSessionId = parent.Id } };
        var nested = Session(AiProvider.Codex, "nested", Now);
        nested = nested with { Log = nested.Log with { ParentSessionId = fork.Id } };
        var snapshot = new SessionMonitorSnapshot(Now, [parent, fork, nested],
            new Dictionary<AiProvider, QuotaCapacityEstimate>());
        var active = nested with { RunState = SessionRunState.RunningTools };
        var running = snapshot with { Sessions = [parent, fork, active] };
        Assert.Equal(active, Assert.Single(SessionPopupState.Sessions(running, Both, null, SessionWindow.Last5Minutes)).Session);
        Assert.Empty(SessionPopupState.Sessions(snapshot, Both, null, SessionWindow.Last5Minutes));
    }

    [Fact]
    public void ActiveForkPromotesEntireBranchAboveNewerStandaloneSessions()
    {
        var oldParent = Session(AiProvider.Antigravity, "old-parent", Now.AddHours(-5));
        var runningFork = Session(AiProvider.Antigravity, "running-fork", Now.AddMinutes(-2));
        runningFork = runningFork with
        {
            RunState = SessionRunState.Thinking,
            Log = runningFork.Log with
            {
                ParentSessionId = "old-parent",
                RunState = SessionRunState.Thinking
            }
        };
        var newerStandalone = Session(AiProvider.Antigravity, "newer-standalone", Now.AddMinutes(-1));
        var snapshot = new SessionMonitorSnapshot(Now, [newerStandalone, oldParent, runningFork],
            new Dictionary<AiProvider, QuotaCapacityEstimate>());

        var entries = SessionPopupState.Sessions(snapshot, Both, null, SessionWindow.Last30Minutes);

        Assert.Equal([oldParent, runningFork, newerStandalone], entries.Select(entry => entry.Session));
        Assert.Equal(SessionPopupState.MinimumRowOpacity,
            SessionPopupState.RowOpacity(SessionPopupState.RowActivity(oldParent), Now));
        Assert.Equal(1,
            SessionPopupState.RowOpacity(SessionPopupState.RowActivity(runningFork), Now));
    }

    [Fact]
    public void RecentSubagentsKeepTheirAncestorsInTheTreeAndOpenTheirOwnDetails()
    {
        var chat = Session(AiProvider.Codex, "chat", Now.AddHours(-2));
        var worker = Worker("worker", "CHAT", Now.AddHours(-1));
        var nested = Worker("nested", "worker", Now.AddMinutes(-3));
        var otherWorker = Worker("other-worker", "chat", Now.AddMinutes(-5));
        var orphan = Worker("orphan", "missing", Now);
        var snapshot = new SessionMonitorSnapshot(Now, [nested, otherWorker, orphan, chat, worker],
            QuotaCapacityCalibrator.Analyze([], []).Capacities);

        SessionTrayTests.RunSta(() =>
        {
            var popup = new SessionPopupWindow(AppLanguage.Pl);
            try
            {
                popup.UpdateView(snapshot, Both, AppStrings.Polish);
                Assert.Single(popup.Accordion.Children);
                var root = Assert.IsType<StackPanel>(popup.Accordion.Children[0]);
                var rootHeader = Assert.IsType<ToggleButton>(root.Children[0]);
                var branch = Assert.IsType<StackPanel>(((Border)root.Children[1]).Child);
                Assert.Equal(2, branch.Children.Count);
                var parent = Assert.IsType<StackPanel>(branch.Children[0]);
                var childBranch = Assert.IsType<StackPanel>(((Border)parent.Children[1]).Child);
                Assert.Single(childBranch.Children);
                var child = Assert.IsType<StackPanel>(childBranch.Children[0]);
                var childHeader = Assert.IsType<ToggleButton>(child.Children[0]);
                Assert.Equal(0.3, rootHeader.Opacity);
                Assert.Equal(1, childHeader.Opacity);
                Assert.Contains("Podagent ·", AutomationProperties.GetName(childHeader));
                Assert.Contains("nested", AutomationProperties.GetName(childHeader));
                Click(childHeader);
                var body = Assert.IsType<Border>(child.Children[2]);
                Assert.Equal(Visibility.Visible, body.Visibility);
                Assert.Contains(Descendants(body).OfType<TextBlock>(), text => text.Text == "Request nested");
                Assert.Equal(Visibility.Collapsed, ((Border)root.Children[2]).Visibility);
            }
            finally
            {
                popup.CloseForShutdown();
            }
        });

        static ConversationSession Worker(string id, string parent, DateTimeOffset time)
        {
            var session = Session(AiProvider.Codex, id, time);
            return session with { Log = session.Log with { IsSubagent = true, ParentSessionId = parent } };
        }
    }

    [Fact]
    public void LiveListTransitionsReuseMovingRowsAndDiscardDepartures()
    {
        SessionTrayTests.RunSta(() =>
        {
            var popup = new SessionPopupWindow(AppLanguage.En)
            {
                SizeToContent = SizeToContent.Manual,
                Height = 440,
                ShowActivated = false
            };
            try
            {
                var now = DateTimeOffset.UtcNow;
                var departing = Session(AiProvider.Codex, "departing", now.AddSeconds(-1));
                var staying = Session(AiProvider.Codex, "staying", now.AddSeconds(-2));
                var moving = Session(AiProvider.Codex, "moving", now.AddSeconds(-3));
                var arriving = Session(AiProvider.Codex, "arriving", now.AddSeconds(-4));
                var snapshot = new SessionMonitorSnapshot(now, [departing, staying, moving],
                    new Dictionary<AiProvider, QuotaCapacityEstimate>());
                popup.UpdateView(snapshot, Both, AppStrings.English);
                popup.Show();
                popup.UpdateLayout();
                var movingRow = popup.Accordion.Children[2];

                popup.UpdateView(snapshot with
                {
                    Sessions = [staying, moving with { RunState = SessionRunState.Thinking }, arriving]
                }, Both, AppStrings.English);

                Assert.Same(movingRow, popup.Accordion.Children[0]);
                Assert.Equal(3, popup.Accordion.Children.Count);
                var movingHeader = (ToggleButton)((StackPanel)movingRow).Children[0];
                var arrivingHeader = (ToggleButton)((StackPanel)popup.Accordion.Children[2]).Children[0];
                Assert.False(popup.SessionTransitionOverlay.IsHitTestVisible);
                if (SystemParameters.ClientAreaAnimation)
                {
                    Assert.True(Assert.IsType<TranslateTransform>(movingHeader.RenderTransform).HasAnimatedProperties);
                    Assert.True(arrivingHeader.HasAnimatedProperties);
                    Assert.IsType<Image>(Assert.Single(popup.SessionTransitionOverlay.Children.Cast<UIElement>()));

                    var frame = new DispatcherFrame();
                    var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(500) };
                    timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
                    timer.Start();
                    Dispatcher.PushFrame(frame);
                }

                Assert.Empty(popup.SessionTransitionOverlay.Children);
                Assert.True(movingHeader.RenderTransform.Value.IsIdentity);
                Assert.Equal(1, arrivingHeader.Opacity);
            }
            finally
            {
                popup.CloseForShutdown();
            }
        });
    }

    [Fact]
    public void IdleSessionFadesAfterGracePeriodAndRestoresWhenExpandedOrRunning()
    {
        SessionTrayTests.RunSta(() =>
        {
            var popup = new SessionPopupWindow(AppLanguage.En);
            try
            {
                var idle = Session(AiProvider.Codex, "chat", Now);
                var capacities = QuotaCapacityCalibrator.Analyze([], []).Capacities;
                var afterGrace = Now.AddMinutes(6.5);
                var halfway = Now.AddMinutes(18.25);
                popup.UpdateView(new(afterGrace, [idle], capacities), Both, AppStrings.English);
                Click((Button)popup.PeriodFilters.Children[4]); // 2h keeps the row visible beyond the fade threshold.
                var header = Assert.IsType<ToggleButton>(((StackPanel)popup.Accordion.Children[0]).Children[0]);
                Assert.Equal(1, header.Opacity);

                popup.UpdateView(new(halfway, [idle], capacities), Both, AppStrings.English);
                Assert.Equal(0.65, header.Opacity, 3);
                Click(header);
                Assert.Equal(1, header.Opacity);
                Click(header);
                Assert.Equal(0.65, header.Opacity, 3);

                popup.UpdateView(new(Now.AddMinutes(31), [idle], capacities), Both, AppStrings.English);
                Assert.Equal(0.3, header.Opacity);
                popup.UpdateView(new(Now.AddMinutes(31), [idle with { RunState = SessionRunState.Thinking }], capacities), Both, AppStrings.English);
                Assert.Equal(1, header.Opacity);
            }
            finally
            {
                popup.CloseForShutdown();
            }
        });
    }

    [Fact]
    public void AccordionDefaultsToCollapsedAndPreservesManualChoice()
    {
        var first = Session(AiProvider.Antigravity, "same", Now);
        var second = Session(AiProvider.Codex, "same", Now);
        var state = new SessionAccordionState();
        Assert.Null(state.Update([first, second]));
        Assert.Null(state.Update([second, first]));
        state.Toggle(SessionKey.From(first));
        Assert.Equal(SessionKey.From(first), state.Update([second, first]));
        state.Toggle(SessionKey.From(first));
        Assert.Null(state.Update([second, first]));
        state.Reset();
        Assert.Null(state.Update([first, second]));
        state.Toggle(SessionKey.From(second));
        Assert.Null(state.Update([first]));
    }

    [Fact]
    public void WindowRendersBothProvidersAndKeepsSelectionThroughClockAndLanguageUpdates()
    {
        SessionTrayTests.RunSta(() =>
        {
            var agy = Session(AiProvider.Antigravity, "alpha", Now);
            var codex = Session(AiProvider.Codex, "beta", Now.AddMinutes(-2));
            var snapshot = new SessionMonitorSnapshot(Now, [agy, codex], new Dictionary<AiProvider, QuotaCapacityEstimate>());
            var popup = new SessionPopupWindow(AppLanguage.En);
            try
            {
                popup.UpdateView(snapshot, Both, AppStrings.English);
                Assert.Equal(436, popup.Width);
                Assert.Equal(Visibility.Collapsed, popup.Filters.Visibility);
                Assert.Equal(Visibility.Collapsed, popup.Diagnostics.Visibility);
                Assert.Equal(Visibility.Collapsed, DetailsBody(popup, 0).Visibility);
                Click((ToggleButton)((StackPanel)popup.Accordion.Children[0]).Children[0]);
                Assert.DoesNotContain(VisibleDetails(popup, 0).OfType<TextBlock>(), block => block.Text == "Cost Coach");
                Click(popup.DetailsButton);
                Assert.Contains("Codex", popup.UsageText.Text);
                Assert.Contains("Cost Coach", VisibleDetails(popup, 0).OfType<TextBlock>().Select(block => block.Text));
                Assert.Contains("Requests", VisibleDetails(popup, 0).OfType<TextBlock>().Select(block => block.Text));
                Assert.Empty(VisibleDetails(popup, 0).OfType<UniformGrid>());

                Click((ToggleButton)((StackPanel)popup.Accordion.Children[1]).Children[0]);
                Assert.Contains("Request beta", VisibleDetails(popup, 1).OfType<TextBlock>().Select(block => block.Text));
                var quota = QuotaSnapshot.Failure(Now, "") with
                {
                    CodexWeekly = new("Codex", "subscription", "weekly", 0.8, 80, QuotaStatus.Ok, Now.AddDays(1))
                };
                popup.UpdateView(snapshot with { TimestampUtc = Now.AddSeconds(1) }, Both, AppStrings.Polish, quota);
                Assert.Contains("Doradca kosztów", VisibleDetails(popup, 1).OfType<TextBlock>().Select(block => block.Text));
                Assert.Contains("Pytania", VisibleDetails(popup, 1).OfType<TextBlock>().Select(block => block.Text));
                Assert.Contains(VisibleDetails(popup, 1).OfType<TextBlock>(), block => block.Text.EndsWith("% tyg."));
                Assert.DoesNotContain(VisibleDetails(popup, 1).OfType<TextBlock>(), block => block.Text.Contains("% 5h"));
                Click(popup.DetailsButton);
                Assert.Contains("Request beta", VisibleDetails(popup, 1).OfType<TextBlock>().Select(block => block.Text));
                Click(popup.DetailsButton);

                Click(popup.FiltersButton);
                Assert.Equal(Visibility.Visible, popup.Filters.Visibility);
                Assert.Equal(Visibility.Visible, popup.ProviderFilters.Visibility);
                Click((Button)popup.ProviderFilters.Children[2]);
                Assert.Single(popup.Accordion.Children);
                Assert.Equal(Visibility.Collapsed, DetailsBody(popup, 0).Visibility);
                Assert.Contains("OpenAI Codex", popup.PoolText.Text);
                popup.UpdateView(snapshot, new(true, false), AppStrings.Polish);
                Assert.Equal(Visibility.Collapsed, popup.ProviderFilters.Visibility);
                Assert.Equal(Visibility.Collapsed, DetailsBody(popup, 0).Visibility);
                Click(popup.FiltersButton);
                Assert.Equal(Visibility.Collapsed, popup.Filters.Visibility);

                var refreshes = 0;
                popup.RefreshRequested += () => refreshes++;
                Click(popup.RefreshButton);
                Assert.Equal(1, refreshes);
                Click(popup.PinButton);
                Assert.True(popup.IsPinned);
                popup.UpdateView(snapshot with { Sessions = [] }, default, AppStrings.Polish);
                Assert.Empty(popup.Accordion.Children);
                Assert.Equal(Visibility.Collapsed, popup.PoolCard.Visibility);
            }
            finally
            {
                popup.CloseForShutdown();
            }
        });
    }

    [Fact]
    public void DonutRendersAndHitTestsAllViewsIncludingEmptyAndSingleSlice()
    {
        SessionTrayTests.RunSta(() =>
        {
            var agy = Session(AiProvider.Antigravity, "a", Now);
            var codex = Session(AiProvider.Codex, "b", Now.AddDays(-3));
            var calculator = new WasteBreakdownCalculator();
            var capacities = new Dictionary<AiProvider, QuotaCapacityEstimate>();
            var chart = new WasteBreakdownChartControl();
            chart.Update(calculator.Calculate([agy.Log, codex.Log], WasteWindow.Last24Hours, Now, capacities), true, AppStrings.Polish);
            Render(chart, 385, 180);
            Assert.Single(chart.Slices);
            Assert.Equal(0, chart.HitSlice(new(60, 33)));
            Assert.Equal(-1, chart.HitSlice(new(60, 86)));
            Assert.Contains("Żonglowanie modelami", chart.Slices[0].Label);
            Assert.Contains("Antigravity", Assert.Single(chart.Slices[0].Costs));

            var week = calculator.Calculate([agy.Log, codex.Log], WasteWindow.Last7Days, Now, capacities);
            chart.Update(week, true, AppStrings.English);
            ClickChart(chart);
            Assert.Equal(WasteChartMode.Model, chart.Mode);
            Assert.Contains(chart.Slices, slice => slice.Label.Contains("high"));
            ClickChart(chart);
            Assert.Equal(WasteChartMode.Weight, chart.Mode);
            ClickChart(chart);
            Assert.Equal(WasteChartMode.Provider, chart.Mode);
            Assert.Equal(2, chart.Slices.Count);
            Assert.Contains(chart.Slices, slice => slice.Label == "OpenAI Codex");
            chart.Update(week, false, AppStrings.English);
            Assert.Equal(WasteChartMode.Category, chart.Mode);
            chart.Update(calculator.Calculate([], WasteWindow.Last21Days, Now, capacities), false, AppStrings.English);
            Render(chart, 385, 180);
            Assert.Equal(-1, chart.HitSlice(new(60, 33)));
        });
    }

    [Fact]
    public void RightClickSharesRunningTotalsAcrossCostViewsAndPreservesTurnValues()
    {
        SessionTrayTests.RunSta(() =>
        {
            var session = Session(AiProvider.Codex, "costs", Now);
            session = session with
            {
                Log = session.Log with { Turns = Enumerable.Repeat(session.Turns[0], 5).ToArray() },
                TurnCosts = [new(1, 0.1), default, new(null, null, 10), new(2, 0.2), new(null, null, 15)]
            };
            var chart = new SessionTimelineChartControl();
            var capacity = QuotaCapacityCalibrator.StartingPool(session.Provider);
            chart.Update(session, capacity, AppStrings.English);
            RightClickChart(chart);
            ClickChart(chart);
            var original = chart.TipText(4);
            Assert.DoesNotContain("Cumulative", original);
            chart.ShowTurn(4);
            RightClickChart(chart);
            Assert.Equal(SessionTimelineMode.Cost, chart.Mode);
            Assert.Contains("~$0.25", chart.HoveredText);
            Assert.Contains("~$0.15", chart.HoveredText);
            Assert.Contains(AppStrings.English.TooltipNoData, chart.TipText(1));
            Assert.DoesNotContain("~$0.25", chart.TipText(2));
            Assert.Contains("0.3%", chart.TipText(3));
            Render(chart, 380, 138);
            ClickChart(chart);
            Assert.Equal(SessionTimelineMode.Combined, chart.Mode);
            Assert.Contains("~$0.25", chart.TipText(4));
            chart.Update(session, capacity, AppStrings.English, QuotaWindows.FiveHour);
            Assert.Contains("3%", chart.TipText(4));
            Render(chart, 380, 138);
            RightClickChart(chart);
            Assert.Equal(original, chart.TipText(4));
        });
    }

    private static void RightClickChart(FrameworkElement chart) =>
        chart.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Right) { RoutedEvent = UIElement.MouseRightButtonUpEvent });

    [Theory]
    [InlineData(AiProvider.Antigravity)]
    [InlineData(AiProvider.Codex)]
    public void TimelineRendersThreeModesAndLocalizesTurnDiagnosis(AiProvider provider)
    {
        SessionTrayTests.RunSta(() =>
        {
            var session = Session(provider, "test", Now);
            var chart = new SessionTimelineChartControl();
            var capacity = QuotaCapacityCalibrator.StartingPool(provider);
            chart.Update(session, capacity, AppStrings.Polish);
            Render(chart, 380, 138);
            Assert.Equal(0, chart.HitTurn(new(100, 50)));
            Assert.Equal(-1, chart.HitTurn(new(2, 50)));
            var tip = chart.TipText(0);
            Assert.Contains("Narzędzia: shell", tip);
            Assert.Contains("Wysiłek high", tip);
            chart.Update(session with { Log = session.Log with
                {
                    Turns = [session.Turns[0] with { Effort = "low" }, session.Turns[0] with { Effort = null }]
                } }, capacity, AppStrings.English);
            Assert.Contains("Effort low", chart.TipText(0));
            Assert.DoesNotContain("Effort", chart.TipText(1));
            chart.Update(session, capacity, AppStrings.Polish);
            Assert.Contains("Zmiana modelu", tip);
            Assert.Contains("Rozważ /compact", tip);
            if (provider == AiProvider.Codex)
                Assert.DoesNotContain("%", tip);
            else
                Assert.Contains(SessionPopupText.Cost(capacity.Estimate(session.WeightedTokens), AppStrings.Polish, QuotaWindows.Weekly), tip);
            ClickChart(chart);
            Assert.Equal(SessionTimelineMode.Cost, chart.Mode);
            Assert.Equal("Koszt w kolejnych turach", AutomationProperties.GetName(chart));
            if (provider == AiProvider.Codex) Assert.Contains("brak danych", chart.TipText(0));
            Render(chart, 380, 138);
            ClickChart(chart);
            Assert.Equal(SessionTimelineMode.Combined, chart.Mode);
            Assert.Equal("Kontekst i koszt", AutomationProperties.GetName(chart));
            chart.Update(session with { TurnCosts = [new(null, 0.125)] }, capacity, AppStrings.Polish, QuotaWindows.Weekly);
            Assert.Contains("tyg.", chart.TipText(0));
            Assert.DoesNotContain("5h", chart.TipText(0));
            chart.Update(session with { TurnCosts = [new(null, null, 10)] }, capacity, AppStrings.English);
            Assert.Contains("~$0.10", chart.TipText(0));
            Render(chart, 380, 138);
            chart.Update(session with { Log = session.Log with { Turns = [] } }, capacity, AppStrings.English);
            Render(chart, 380, 138);
            Assert.Equal(-1, chart.HitTurn(new(100, 50)));
            ClickChart(chart);
            Assert.Equal(SessionTimelineMode.Tokens, chart.Mode);
        });
    }

    [Fact]
    public void ReceiptHandlesEmptyAndUnicodePreviewsAndDistinguishesMeasuredQuota()
    {
        Assert.Equal("Untitled request", SessionPopupText.Prompt(new(0, " \n ", Now, null), AppStrings.English));
        Assert.Equal("First line…", SessionPopupText.Prompt(new(0, "First line\nSecond line", Now, null), AppStrings.English));
        var text = new string('a', 159) + "🔥more";
        Assert.Equal(new string('a', 159) + "…", SessionPopupText.Prompt(new(0, text, Now, null), AppStrings.English));
        SessionTrayTests.RunSta(() =>
        {
            var session = Session(AiProvider.Codex, "receipt", Now);
            var source = session.Receipts[0];
            var longPrompt = "First line\r\n\r\n" + new string('a', 188) + "🔥 and more";
            var turns = new[]
            {
                session.Turns[0] with { ToolCalls = ["shell", "read_file"] },
                session.Turns[0] with { Model = "other", Effort = null, ToolCalls = ["shell"] }
            };
            var receipt = SessionDetailsView.RenderReceipt(
                source with { Prompt = source.Prompt with { Text = longPrompt } }, AppStrings.English, turns: turns);
            Assert.Null(receipt.ToolTip);
            var details = Assert.Single(Descendants(receipt).OfType<StackPanel>(),
                panel => panel.Visibility == Visibility.Collapsed);
            ClickChart(receipt);
            Assert.Equal(Visibility.Visible, details.Visibility);
            var detailTexts = Descendants(details).OfType<TextBlock>().Select(block => block.Text).ToArray();
            Assert.Contains("Model  gpt-5.1-codex (high) · other", detailTexts);
            Assert.Contains("shell ×2", detailTexts);
            Assert.Contains("read_file", detailTexts);
            Assert.Contains("First line " + new string('a', 188) + "…", detailTexts);
            Assert.Contains(detailTexts, text => text.Contains("Measured quota usage"));
            Assert.Contains(detailTexts, text => text.Contains("Estimated quota usage"));
            Assert.Contains(Descendants(receipt).OfType<TextBlock>(), block => block.Text == "Model switch");
            var localTime = source.Prompt.StartedUtc.ToLocalTime();
            Assert.Contains(Descendants(receipt).OfType<TextBlock>(), block => block.Text == $"{localTime:HH:mm} · Steps: 1");
            Assert.Contains($"Sent · {localTime.ToString("g", SessionPopupText.Culture(AppStrings.English))}", detailTexts);
        });
    }

    [Fact]
    public void ReceiptSeparatesTokenTotalsFromQuotaSharesAndExplainsToolLoop()
    {
        Assert.Equal("1 mln", SessionPopupText.CompactTokens(1_000_000, AppStrings.Polish));
        Assert.Equal("265 tys.", SessionPopupText.CompactTokens(265_100, AppStrings.Polish));
        SessionTrayTests.RunSta(() =>
        {
            var source = Session(AiProvider.Codex, "receipt", Now).Receipts[0] with
            {
                StepCount = 16,
                Tags = [PromptCostTag.ToolLoop],
                Tokens = new(265_100, 0, 0),
                QuotaWeights = new(0, 0)
            };
            var fallback = SessionDetailsView.RenderReceipt(source, AppStrings.English, QuotaWindows.Weekly);
            Assert.Null(fallback.ToolTip);
            var total = Assert.Single(Descendants(fallback).OfType<TextBlock>(), block => block.Text == "265K tok");
            Assert.Same(SessionChartDrawing.Muted, total.Foreground);
            var badge = Assert.Single(Descendants(fallback).OfType<Border>(),
                border => border.Child is TextBlock { Text: "Tool loop" });
            Assert.Null(badge.ToolTip);
            var details = Assert.Single(Descendants(fallback).OfType<StackPanel>(),
                panel => panel.Visibility == Visibility.Collapsed);
            ClickChart(fallback);
            Assert.Equal(Visibility.Visible, details.Visibility);
            var detailText = string.Join("\n", Descendants(details).OfType<TextBlock>().Select(block => block.Text));
            Assert.Contains("265,100 total tokens", detailText);
            Assert.Contains("latest reading", detailText);
            Assert.Contains("16 steps", detailText);

            var scoped = SessionDetailsView.RenderReceipt(
                source with { QuotaWeights = new(0, 265_100), Cost = new(0, 0.001) }, AppStrings.English, QuotaWindows.Weekly);
            var share = Assert.Single(Descendants(scoped).OfType<TextBlock>(), block => block.Text.StartsWith("~0.001%"));
            Assert.Same(SessionChartDrawing.Fresh, share.Foreground);
        });
    }

    [Fact]
    public void SessionContextColorChangesNearAndAtTheCompactionThreshold()
    {
        Assert.Same(SessionChartDrawing.Output, SessionPopupWindow.ContextColor(79_999));
        Assert.Same(SessionChartDrawing.Fresh, SessionPopupWindow.ContextColor(80_000));
        Assert.NotSame(SessionChartDrawing.Fresh, SessionPopupWindow.ContextColor(100_000));
    }

    [Theory]
    [InlineData(0, "0%", "0%")]
    [InlineData(0.0009, "<0.001%", "<0,001%")]
    [InlineData(0.001, "0.001%", "0,001%")]
    [InlineData(0.0126, "0.013%", "0,013%")]
    [InlineData(0.1, "0.1%", "0,1%")]
    [InlineData(0.1234, "0.12%", "0,12%")]
    [InlineData(1, "1%", "1%")]
    [InlineData(1.2345, "1.2%", "1,2%")]
    public void SessionQuotaLabelsUseAdaptivePrecision(double amount, string english, string polish)
    {
        var cost = new QuotaCost(amount, amount);
        Assert.Equal($"~{english} 5h",
            SessionPopupText.Cost(cost, AppStrings.English, QuotaWindows.FiveHour, compact: true, prefix: "~"));
        Assert.Equal($"~{polish} tyg.",
            SessionPopupText.Cost(cost, AppStrings.Polish, QuotaWindows.Weekly, compact: true, prefix: "~"));
    }

    [Fact]
    public void HudOptionsFollowTheMasterSwitchAndSaveIndividually()
    {
        SessionTrayTests.RunSta(() =>
        {
            var popup = new SessionPopupWindow(AppLanguage.En);
            try
            {
                var settings = new AppSettings { EnableLiveHudNotifications = false };
                popup.ApplySettings(settings);
                Click(popup.SettingsButton);
                var options = Assert.IsType<StackPanel>(popup.PromptCompletedHudCheck.Parent);
                Assert.Equal(Visibility.Collapsed, options.Visibility);
                Assert.Contains("Codex", Assert.IsType<TextBlock>(popup.EnableLiveHudCheck.ToolTip).Text);

                popup.EnableLiveHudCheck.IsChecked = true;
                Assert.Equal(Visibility.Visible, options.Visibility);
                Assert.Equal(9, options.Children.OfType<CheckBox>().Count());
                popup.HeavyPromptHudCheck.IsChecked = false;
                Click(popup.HeavyPromptHudCheck);
                Assert.False(settings.ShowHeavyPromptHud);
                Assert.True(settings.ShowBackgroundCostHud);

                popup.EnableLiveHudCheck.IsChecked = false;
                popup.EnableLiveHudCheck.IsChecked = true;
                Assert.False(popup.HeavyPromptHudCheck.IsChecked);
                Assert.True(popup.ExpiringCacheHudCheck.IsChecked);
            }
            finally
            {
                popup.CloseForShutdown();
            }
        });
    }

    [Fact]
    public void SessionPopupDeduplicatesRepeatedSessionKeysAcrossUpdates()
    {
        SessionTrayTests.RunSta(() =>
        {
            var popup = new SessionPopupWindow(AppLanguage.En);
            var first = Session(AiProvider.Codex, "dup-id", Now);
            var duplicate = Session(AiProvider.Codex, "dup-id", Now.AddSeconds(-5));
            var other = Session(AiProvider.Antigravity, "other-id", Now.AddSeconds(-10));
            var capacities = QuotaCapacityCalibrator.Analyze([], []).Capacities;
            var providers = new ProviderAvailability(true, true);

            popup.UpdateView(new(Now, [first, duplicate], capacities), providers, AppStrings.English);
            Assert.Single(popup.Accordion.Children);

            popup.UpdateView(new(Now.AddSeconds(1), [first, duplicate, other], capacities), providers, AppStrings.English);
            Assert.Equal(2, popup.Accordion.Children.Count);
            popup.Close();
        });
    }

    [Fact]
    public void WasteChartFiltersBySelectedProviderInSessionPopup()
    {
        SessionTrayTests.RunSta(() =>
        {
            var agy = Session(AiProvider.Antigravity, "agy-switch", Now);
            var codexTurn = new SessionTurn(Now.AddMinutes(-1), "gpt-6.2-sol", new SessionTokenUsage(20_000, 10_000, 100), 0);
            var codexPrompt = new SessionPrompt(0, "Codex clean", Now.AddMinutes(-2), Now.AddMinutes(-1));
            var codexLog = new SessionTelemetryLog(AiProvider.Codex, "codex-opt", "Codex clean", "gpt-6.2-sol",
                Now.AddMinutes(-1), SessionRunState.Idle, [codexTurn], [codexPrompt], [])
            {
                ContextTokens = 30_000,
                LastCacheActivityUtc = Now.AddMinutes(-1),
                IsNonInteractive = true
            };
            var codexWeight = QuotaCapacityEstimate.WeightTokens(AiProvider.Codex, codexTurn.Tokens, codexTurn.Model);
            var codexCost = new QuotaCost(2.1, 0.4);
            var codex = new ConversationSession(codexLog, SessionRunState.Idle, CacheWarmthState.Hot, TimeSpan.FromMinutes(4),
                30_000, codexTurn.Tokens, codexWeight, codexCost,
                [new UserPromptReceipt(codexPrompt, 1, codexTurn.Tokens, codexWeight, codexCost, true, false, 1, [], [])], []);

            var popup = new SessionPopupWindow(AppLanguage.Pl);
            try
            {
                popup.UpdateView(new(Now, [agy, codex], QuotaCapacityCalibrator.Analyze([], []).Capacities), Both, AppStrings.Polish);
                Click(popup.DetailsButton);
                Assert.Equal(2, popup.WasteChart.Slices.Count);

                Click((Button)popup.ProviderFilters.Children[2]); // Codex only
                var codexSlice = Assert.Single(popup.WasteChart.Slices);
                Assert.Contains("Optymalna praca", codexSlice.Label);
                Assert.DoesNotContain(popup.WasteChart.Slices, s => s.Label.Contains("Żonglowanie"));

                Click((Button)popup.ProviderFilters.Children[1]); // Antigravity only
                var agySlice = Assert.Single(popup.WasteChart.Slices);
                Assert.Contains("Żonglowanie modelami", agySlice.Label);
            }
            finally
            {
                popup.CloseForShutdown();
            }
        });
    }

    [Fact]
    public void SessionMonitorReplacesTooltipsWithInlineReadoutsExceptThreeDotsMenuAndSettings()
    {
        SessionTrayTests.RunSta(() =>
        {
            var session = Session(AiProvider.Antigravity, "chat", Now);
            var timeline = new SessionTimelineChartControl();
            timeline.Update(session, QuotaCapacityCalibrator.StartingPool(AiProvider.Antigravity), AppStrings.Polish);
            var timelineEvents = new List<string?>();
            timeline.HoveredTextChanged += timelineEvents.Add;
            timeline.ShowTurn(0);
            timeline.ShowTurn(-1);
            Assert.Equal(2, timelineEvents.Count);
            Assert.Contains("Narzędzia: shell", timelineEvents[0]);
            Assert.Null(timelineEvents[1]);

            var calculator = new WasteBreakdownCalculator();
            var waste = new WasteBreakdownChartControl();
            waste.Update(calculator.Calculate([session.Log], WasteWindow.Last24Hours, Now, new Dictionary<AiProvider, QuotaCapacityEstimate>()), false, AppStrings.Polish);
            var wasteEvents = new List<string?>();
            waste.HoveredAdviceChanged += wasteEvents.Add;
            waste.ShowSlice(0);
            waste.ShowSlice(-1);
            Assert.Equal(2, wasteEvents.Count);
            Assert.NotNull(wasteEvents[0]);
            Assert.Null(wasteEvents[1]);

            var popup = new SessionPopupWindow(AppLanguage.Pl);
            try
            {
                popup.ApplySettings(new AppSettings());
                popup.UpdateView(new(Now, [session], new Dictionary<AiProvider, QuotaCapacityEstimate>()), Both, AppStrings.Polish);

                Assert.NotNull(popup.StatsButton.ToolTip);
                Assert.NotNull(popup.SettingsButton.ToolTip);
                Assert.NotNull(popup.FiltersButton.ToolTip);
                Assert.NotNull(popup.DetailsButton.ToolTip);
                Assert.NotNull(popup.RefreshButton.ToolTip);
                Assert.NotNull(popup.PinButton.ToolTip);

                Assert.NotNull(popup.EnableLiveHudCheck.ToolTip);
                Assert.NotNull(popup.ResetIconFolder.ToolTip);
                Assert.NotNull(popup.HeavyPromptThresholdInput.ToolTip);
                Assert.NotNull(popup.IconFolderPath.ToolTip);

                Assert.Null(popup.HeaderActionsToggle.ToolTip);
                Assert.Null(popup.DragHeader.ToolTip);
                Assert.Null(popup.PoolCard.ToolTip);
                Assert.Null(popup.StatusText.ToolTip);

                var rowContainer = (StackPanel)popup.Accordion.Children[0];
                foreach (var element in Descendants(rowContainer).OfType<FrameworkElement>())
                {
                    Assert.Null(element.ToolTip);
                }
            }
            finally
            {
                popup.CloseForShutdown();
            }
        });
    }

    [Fact]
    public void SessionCostsKeepPrepaidCurrencyVisibleWhenQuotaResumes()
    {
        SessionTrayTests.RunSta(() =>
        {
            var baseSession = Session(AiProvider.Antigravity, "Antigravity session", Now);
            var prepaid = new PrepaidCreditCost(10, 10, 50_000, 50_000);
            var prepaidSession = baseSession with
            {
                Cost = default,
                Log = baseSession.Log with { CurrentModel = "gemini-3-pro-high" },
                PrepaidCredits = prepaid,
                Receipts = [baseSession.Receipts[0] with { Cost = default, PrepaidCredits = prepaid }]
            };
            var normalSession = Session(AiProvider.Antigravity, "agy-normal", Now.AddSeconds(-10));
            var codexSession = Session(AiProvider.Codex, "codex-normal", Now.AddSeconds(-20));
            var quota = new QuotaSnapshot(
                Now.AddMinutes(-1),
                new QuotaBucket("Gemini", "subscription", "5h", 0.9, 90, QuotaStatus.Ok, Now.AddHours(4)),
                new QuotaBucket("Gemini", "subscription", "weekly", 0.0, 0, QuotaStatus.Low, Now.AddDays(3)),
                new QuotaBucket("Claude", "subscription", "5h", 1.0, 100, QuotaStatus.Ok, Now.AddHours(4)),
                new QuotaBucket("Claude", "subscription", "weekly", 0.5, 50, QuotaStatus.Ok, Now.AddDays(3)),
                500,
                true,
                null)
            {
                Codex5h = new QuotaBucket("Codex", "subscription", "5h", 0.8, 80, QuotaStatus.Ok, Now.AddHours(4))
            };

            var popup = new SessionPopupWindow(AppLanguage.Pl);
            try
            {
                popup.ApplySettings(new AppSettings());
                popup.UpdateView(
                    new(Now, [prepaidSession, normalSession, codexSession], new Dictionary<AiProvider, QuotaCapacityEstimate>()),
                    Both,
                    AppStrings.Polish,
                    quota);

                var row0 = (StackPanel)popup.Accordion.Children[0];
                var row1 = (StackPanel)popup.Accordion.Children[1];
                var row2 = (StackPanel)popup.Accordion.Children[2];
                var header0 = (ToggleButton)row0.Children[0];
                var cost0 = ((DockPanel)header0.Content).Children.OfType<TextBlock>().First();
                var cost1 = ((DockPanel)((ToggleButton)row1.Children[0]).Content).Children.OfType<TextBlock>().First();
                var cost2 = ((DockPanel)((ToggleButton)row2.Children[0]).Content).Children.OfType<TextBlock>().First();

                Assert.Equal("~0,49 zł", cost0.Text);
                Assert.NotNull(cost0.ToolTip);
                Assert.Contains("% 5h", cost1.Text);
                Assert.Contains("% 5h", cost2.Text);

                Click(header0);
                var detailTexts = VisibleDetails(popup, 0).OfType<TextBlock>().Select(tb => tb.Text).ToArray();
                Assert.Contains("~0,49 zł", detailTexts);

                popup.UpdateView(
                    new(Now, [prepaidSession, normalSession, codexSession], new Dictionary<AiProvider, QuotaCapacityEstimate>()),
                    Both,
                    AppStrings.English,
                    quota);
                Assert.Equal("~$0.10", cost0.Text);
                Assert.Contains("% 5h", cost1.Text);

                var mixedSession = prepaidSession with
                {
                    Cost = baseSession.Cost,
                    Receipts = [baseSession.Receipts[0] with { PrepaidCredits = prepaid }]
                };
                popup.UpdateView(
                    new(Now, [mixedSession, normalSession, codexSession], new Dictionary<AiProvider, QuotaCapacityEstimate>()),
                    Both,
                    AppStrings.English,
                    quota);
                Assert.Equal("~$0.10 + ~2.6% 5h", cost0.Text);

                var resumedQuota = quota with
                {
                    GeminiWeekly = quota.GeminiWeekly! with { RemainingFraction = 0.9, RemainingPercent = 90, Status = QuotaStatus.Ok }
                };
                popup.UpdateView(
                    new(Now, [mixedSession, normalSession, codexSession], new Dictionary<AiProvider, QuotaCapacityEstimate>()),
                    Both,
                    AppStrings.Polish,
                    resumedQuota);

                Assert.Equal("~2,6% 5h + ~0,49 zł", cost0.Text);
                Assert.Contains("~2,6% 5h + ~0,49 zł", VisibleDetails(popup, 0).OfType<TextBlock>().Select(tb => tb.Text));

                // Live fallback before history.jsonl records a Cr drop when Gemini quota is exhausted and credits are enabled.
                var liveGemini = Session(AiProvider.Antigravity, "agy-live", Now) with
                {
                    Log = baseSession.Log with
                    {
                        Id = "agy-live",
                        Title = "agy-live",
                        CurrentModel = "gemini-3-pro-high",
                        Turns = [baseSession.Log.Turns[0] with { Model = "gemini-3-pro-high" }]
                    }
                };
                popup.UpdateView(
                    new(Now, [liveGemini], new Dictionary<AiProvider, QuotaCapacityEstimate>()),
                    Both,
                    AppStrings.English,
                    quota);
                var liveRow = (StackPanel)popup.Accordion.Children[0];
                var liveCost = ((DockPanel)((ToggleButton)liveRow.Children[0]).Content).Children.OfType<TextBlock>().First();
                Assert.StartsWith("~$", liveCost.Text);
            }
            finally
            {
                popup.CloseForShutdown();
            }
        });
    }

    [Fact]
    public void TimelinePopupOverlaysControlsWithoutChangingLayout()
    {
        SessionTrayTests.RunSta(() =>
        {
            var window = new SessionPopupWindow(AppLanguage.Pl) { Left = -3000, Top = -3000 };
            try
            {
                var session = Session(AiProvider.Codex, "Test", Now);
                window.UpdateView(new(Now, [session], new Dictionary<AiProvider, QuotaCapacityEstimate>()), Both, AppStrings.Polish);
                Click((ToggleButton)((StackPanel)window.Accordion.Children[0]).Children[0]);
                window.Show();
                window.UpdateLayout();
                var details = Assert.IsType<SessionDetailsView>(DetailsBody(window, 0).Child);
                var chart = Descendants(details).OfType<SessionTimelineChartControl>().Single();
                var popup = details.Children.OfType<Popup>().Single();
                var modes = Descendants(details).OfType<StackPanel>().Single(panel => panel.Orientation == Orientation.Horizontal &&
                    panel.Children.OfType<Button>().Count() == 3);
                var position = modes.TranslatePoint(new Point(), chart);
                var height = window.ActualHeight;
                Assert.InRange(position.Y, 117, 121);
                Assert.True(position.X > 35);
                Assert.True(position.X + modes.ActualWidth < chart.ActualWidth - 35);
                Assert.Equal(chart.ActualHeight, details.Children.OfType<StackPanel>().First().TranslatePoint(new Point(), chart).Y);
                Assert.False(popup.IsOpen);
                chart.ShowTurn(0);
                window.UpdateLayout();
                Assert.True(popup.IsOpen);
                Assert.False(popup.IsHitTestVisible);
                Assert.Contains("Narzędzia: shell", ((TextBlock)((Border)popup.Child).Child).Text);
                Assert.Equal(position, modes.TranslatePoint(new Point(), chart));
                Assert.Equal(height, window.ActualHeight);
                chart.ShowTurn(-1);
                Assert.False(popup.IsOpen);
                chart.ShowTurn(0);
                Click((ToggleButton)((StackPanel)window.Accordion.Children[0]).Children[0]);
                Assert.False(popup.IsOpen);
            }
            finally
            {
                window.CloseForShutdown();
                // Allow WPF to destroy the popup HWND before the dedicated STA exits.
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                window.Dispatcher.InvokeShutdown();
            }
        });
    }

    [Fact]
    public void StreamKeepsModeAcrossRefreshAndShowsLatestEventsFirst()
    {
        SessionTrayTests.RunSta(() =>
        {
            var popup = new SessionPopupWindow(AppLanguage.En);
            try
            {
                var session = Session(AiProvider.Codex, "Session monitor", Now);
                var builder = new SessionLogBuilder();
                builder.ChangeModel("gpt-5.1-codex");
                builder.StartPrompt("Check the session timeline", Now.AddSeconds(-15));
                builder.Effort = "high";
                builder.RecordReasoning(Now.AddSeconds(-12));
                builder.QueueTool("exec", Now.AddSeconds(-9), "call", "Get-Process; adb devices");
                builder.ReceiveToolResult("call", Now.AddSeconds(-7));
                builder.AddTurn(Now.AddSeconds(-6), new(1200, 99800, 380, 120), builder.TakeTools());
                builder.RecordActivity(new(Now.AddSeconds(-4), ActivityKind.Message, "Running the regression tests."));
                builder.QueueTool("exec", Now, "test", "dotnet test AntigravityQuotaTray.sln --verbosity minimal");
                builder.RecordMessage(Now.AddSeconds(4), "All regression tests passed.\nThe timeline now includes every request.", ActivityKind.Answer);
                var log = builder.Snapshot(AiProvider.Codex, session.Id, 0);
                session = session with { Log = session.Log with { Activity = log.Activity }, RunState = SessionRunState.RunningTools };
                var snapshot = new SessionMonitorSnapshot(Now, [session], new Dictionary<AiProvider, QuotaCapacityEstimate>());
                popup.UpdateView(snapshot, Both, AppStrings.English);
                Click((ToggleButton)((StackPanel)popup.Accordion.Children[0]).Children[0]);
                Click(VisibleDetails(popup, 0).OfType<Button>().Single(b => b.Content is TextBlock { Text: "Activity" }));
                popup.UpdateView(snapshot with { TimestampUtc = Now.AddSeconds(1) }, Both, AppStrings.English);
                var lines = VisibleDetails(popup, 0).OfType<TextBlock>()
                    .Select(t => new System.Windows.Documents.TextRange(t.ContentStart, t.ContentEnd).Text).ToArray();
                var call = Array.FindIndex(lines, line => line.StartsWith("Call   exec · dotnet"));
                Assert.True(call >= 0 && call < Array.FindIndex(lines, line => line.StartsWith("Reasoning")));
                Assert.Contains(lines, line => line.Contains("THINK 120"));
                Assert.All(VisibleDetails(popup, 0).OfType<TextBlock>(), text => Assert.Null(text.ToolTip));
                Button Entry(string prefix) => VisibleDetails(popup, 0).OfType<Button>().Single(b =>
                    b.Content is TextBlock t && new System.Windows.Documents.TextRange(t.ContentStart, t.ContentEnd).Text.StartsWith(prefix));
                Click(Entry("Call   exec · dotnet"));
                Click(Entry("Reasoning"));
                popup.UpdateView(snapshot with { Sessions = [session with { Log = session.Log with { LastByteOffset = 1 } }] },
                    Both, AppStrings.English);
                var expanded = VisibleDetails(popup, 0).OfType<Border>().Where(b => b.Visibility == Visibility.Visible)
                    .Select(b => (b.Child as TextBlock)?.Text).OfType<string>();
                Assert.Contains(expanded, value => value.StartsWith("dotnet test"));
                Assert.Contains(expanded, value => value.Contains("Effort  high") && value.Contains("Until next event"));
                Click(Entry("Reasoning"));
                Assert.DoesNotContain(expanded, value => value.Contains("Effort  high"));
                Click(Entry("Chat"));
                var chat = VisibleDetails(popup, 0).OfType<TextBlock>().Select(t => t.Text).ToArray();
                Assert.Contains("Check the session timeline", chat);
                Assert.Contains("Running the regression tests.", chat);
                Assert.Contains(chat, text => text.EndsWith("every request."));
                Assert.DoesNotContain(chat, text => text.Contains("THINK 120"));
                var history = Enumerable.Range(1, 61).Select(index =>
                    new SessionActivity(Now.AddSeconds(-index), ActivityKind.Message, $"Message {index}")).ToArray();
                var longer = session with { Log = session.Log with { Activity = history } };
                popup.UpdateView(snapshot with { Sessions = [longer] }, Both, AppStrings.English);
                Assert.DoesNotContain(VisibleDetails(popup, 0).OfType<TextBlock>(), text => text.Text == "Message 61");
                Click(Entry("Show older"));
                Assert.Contains(VisibleDetails(popup, 0).OfType<TextBlock>(), text => text.Text == "Message 61");
                Click(VisibleDetails(popup, 0).OfType<Button>().Single(b => b.Content is TextBlock { Text: "Requests" }));
                Assert.Contains(VisibleDetails(popup, 0).OfType<TextBlock>(), text => text.Text == "Request Session monitor");
            }
            finally { popup.Close(); }
        });
    }

    [Fact]
    public void CacheGuideShowsThresholdsAndDistinctIdleSnowflakes()
    {
        SessionTrayTests.RunSta(() =>
        {
            var popup = new SessionPopupWindow(AppLanguage.En);
            try
            {
                var cooling = SessionAnalysisRules.AtTime(Session(AiProvider.Codex, "cooling", Now.AddMinutes(-5)), Now);
                var frozen = SessionAnalysisRules.AtTime(Session(AiProvider.Antigravity, "frozen", Now.AddMinutes(-6)), Now);
                popup.UpdateView(new(Now, [cooling, frozen], new Dictionary<AiProvider, QuotaCapacityEstimate>()),
                    Both, AppStrings.English);
                Click(popup.DetailsButton);
                var guide = Descendants(popup.CacheGuide).OfType<TextBlock>().Select(block => block.Text).ToArray();
                Assert.Contains("~3:00", guide);
                Assert.Contains("claude-opus", guide);
                Assert.Contains("gpt-5.1-codex", guide);
                var labels = Descendants(popup.Accordion).OfType<TextBlock>().ToArray();
                Assert.Contains(labels, block => block.Text == "❆ ~0:30" && block.Foreground == Brushes.White);
                Assert.Contains(labels, block => block.Text == "❄" && block.Foreground == SessionChartDrawing.Cold);
            }
            finally { popup.Close(); }
        });
    }

    private static ConversationSession Session(AiProvider provider, string id, DateTimeOffset timestamp)
    {
        var model = provider == AiProvider.Antigravity ? "claude-opus" : "gpt-5.1-codex";
        var tokens = new SessionTokenUsage(101_000, 0, 100);
        var turn = new SessionTurn(timestamp, model, tokens, 0, ["shell"], TimeSpan.FromMinutes(6), true, "high");
        var prompt = new SessionPrompt(0, $"Request {id}", timestamp.AddSeconds(-1), timestamp);
        var log = new SessionTelemetryLog(provider, id, id, model, timestamp, SessionRunState.Idle, [turn], [prompt], [])
        {
            ContextTokens = tokens.Context,
            LastCacheActivityUtc = timestamp
        };
        var weight = QuotaCapacityEstimate.WeightTokens(provider, tokens, model);
        var cost = new QuotaCost(2.6, 0.9);
        var receipt = new UserPromptReceipt(prompt, 1, tokens, weight, cost, true, false, 1, [PromptCostTag.ModelSwitch], []);
        return new(log, SessionRunState.Idle, CacheWarmthState.Hot, TimeSpan.FromMinutes(4), tokens.Context, tokens, weight, cost, [receipt], []);
    }

    private static IEnumerable<DependencyObject> VisibleDetails(SessionPopupWindow popup, int index)
    {
        var body = DetailsBody(popup, index);
        Assert.Equal(Visibility.Visible, body.Visibility);
        return Descendants(body);
    }

    private static Border DetailsBody(SessionPopupWindow popup, int index) => (Border)((StackPanel)popup.Accordion.Children[index]).Children[2];

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        yield return root;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        foreach (var element in Descendants(child))
        {
            yield return element;
        }
    }

    private static void Render(FrameworkElement chart, int width, int height)
    {
        chart.Measure(new Size(width, height));
        chart.Arrange(new Rect(0, 0, width, height));
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(chart);
        Assert.NotEmpty(VisualTreeHelper.GetDrawing(chart).Children);
    }

    private static void Click(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static void ClickChart(FrameworkElement chart) =>
        chart.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
}
