using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;
using AntigravityQuotaTray.UI;
using Xunit;

namespace AntigravityQuotaTray.Tests;

public sealed class SessionPopupTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
    private static readonly ProviderAvailability Both = new(true, true);

    [Fact]
    public void WindowFiltersKeepProviderQuotasSeparateAndExcludeFallbackUsage()
    {
        var old = Session(AiProvider.Antigravity, "old", Now.AddHours(-1));
        var future = Session(AiProvider.Codex, "future", Now.AddMinutes(1));
        var recent = Session(AiProvider.Codex, "recent", Now.AddMinutes(-1)) with { RunState = SessionRunState.Thinking };
        var calibration = new QuotaCapacityEstimate(AiProvider.Codex, 100_000, 400_000);
        var snapshot = new SessionMonitorSnapshot(Now, [old, future, recent],
            new Dictionary<AiProvider, QuotaCapacityEstimate> { [AiProvider.Codex] = calibration });

        Assert.Equal(new[] { recent, old }, SessionPopupState.Sessions(snapshot, Both, null, SessionWindow.Last2Hours));
        Assert.Equal([recent], SessionPopupState.Sessions(snapshot, Both, null, SessionWindow.Last30Minutes));
        Assert.Equal([old], SessionPopupState.Sessions(snapshot, Both, AiProvider.Antigravity, SessionWindow.Last30Minutes));
        Assert.Empty(SessionPopupState.Sessions(snapshot, new(true, false), AiProvider.Codex, SessionWindow.Last24Hours));

        var usage = SessionPopupState.Usage(snapshot, Both, null, SessionWindow.Last30Minutes);
        Assert.Equal(default, usage[0].Tokens);
        Assert.Equal(default, usage[0].Cost);
        Assert.Equal(recent.Tokens, usage[1].Tokens);
        Assert.Equal(calibration.Estimate(recent.WeightedTokens), usage[1].Cost);
    }

    [Fact]
    public void AccordionDefaultsToActivePreservesChoiceAndRemembersManualCollapse()
    {
        var first = Session(AiProvider.Antigravity, "same", Now);
        var second = Session(AiProvider.Codex, "same", Now);
        var state = new SessionAccordionState();
        Assert.Equal(SessionKey.From(first), state.Update([first, second]));
        Assert.Equal(SessionKey.From(second), state.Update([second, first]));
        state.Toggle(SessionKey.From(first));
        Assert.Equal(SessionKey.From(first), state.Update([second, first]));
        state.Toggle(SessionKey.From(first));
        Assert.Null(state.Update([second, first]));
        state.Reset();
        Assert.Equal(SessionKey.From(first), state.Update([first, second]));
        state.Toggle(SessionKey.From(second));
        Assert.Equal(SessionKey.From(first), state.Update([first]));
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
                Assert.Equal(Visibility.Visible, popup.ProviderFilters.Visibility);
                Assert.Contains("Antigravity", popup.PoolText.Text);
                Assert.Contains("Codex", popup.UsageText.Text);
                Assert.Contains("Cost Coach", VisibleDetails(popup, 0).OfType<TextBlock>().Select(block => block.Text));
                Assert.Contains("Your requests in this session", VisibleDetails(popup, 0).OfType<TextBlock>().Select(block => block.Text));
                Assert.Single(VisibleDetails(popup, 0).OfType<UniformGrid>(), grid => grid.Children.Count == 4);

                Click((ToggleButton)((StackPanel)popup.Accordion.Children[1]).Children[0]);
                Assert.Contains("Request beta", VisibleDetails(popup, 1).OfType<TextBlock>().Select(block => block.Text));
                popup.UpdateView(snapshot with { TimestampUtc = Now.AddSeconds(1) }, Both, AppStrings.Polish);
                Assert.Contains("Ogień i Lód", VisibleDetails(popup, 1).OfType<TextBlock>().First().Text);
                Assert.Contains("Doradca kosztów", VisibleDetails(popup, 1).OfType<TextBlock>().Select(block => block.Text));
                Assert.Contains("Twoje zapytania w tej sesji", VisibleDetails(popup, 1).OfType<TextBlock>().Select(block => block.Text));
                Assert.Contains("−2,6% 5h", VisibleDetails(popup, 1).OfType<TextBlock>().Select(block => block.Text));

                Click((Button)popup.ProviderFilters.Children[2]);
                Assert.Single(popup.Accordion.Children);
                Assert.Contains("OpenAI Codex", popup.PoolText.Text);
                popup.UpdateView(snapshot, new(true, false), AppStrings.Polish);
                Assert.Equal(Visibility.Collapsed, popup.ProviderFilters.Visibility);
                Assert.Contains("Request alpha", VisibleDetails(popup, 0).OfType<TextBlock>().Select(block => block.Text));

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

    [Theory]
    [InlineData(AiProvider.Antigravity)]
    [InlineData(AiProvider.Codex)]
    public void TimelineRendersBothModesAndLocalizesTurnDiagnosis(AiProvider provider)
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
            Assert.Contains("Zmiana modelu", tip);
            Assert.Contains("Rozważ /compact", tip);
            Assert.Contains(SessionPopupText.FiveHour(capacity.Estimate5hPercent(session.Tokens, session.Turns[0].Model), AppStrings.Polish), tip);
            ClickChart(chart);
            Assert.Equal(SessionTimelineMode.Context, chart.Mode);
            Assert.Equal("Wzrost kontekstu w czasie", AutomationProperties.GetName(chart));
            Render(chart, 380, 138);
            chart.Update(session with { Log = session.Log with { Turns = [] } }, capacity, AppStrings.English);
            Render(chart, 380, 138);
            Assert.Equal(-1, chart.HitTurn(new(100, 50)));
            ClickChart(chart);
            Assert.Equal(SessionTimelineMode.Cost, chart.Mode);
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
            var receipt = SessionDetailsView.RenderReceipt(session.Receipts[0], AppStrings.English);
            Assert.Contains("Measured quota usage", Assert.IsType<string>(receipt.ToolTip));
            Assert.Contains("Estimated quota usage", Assert.IsType<string>(receipt.ToolTip));
            Assert.Contains(Descendants(receipt).OfType<TextBlock>(), block => block.Text == "Model switch");
            Assert.Contains(Descendants(receipt).OfType<TextBlock>(), block => block.Text == "Steps: 1");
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
        var row = (StackPanel)popup.Accordion.Children[index];
        var body = (Border)row.Children[1];
        Assert.Equal(Visibility.Visible, body.Visibility);
        return Descendants(body);
    }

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
