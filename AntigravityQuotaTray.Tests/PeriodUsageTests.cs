using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;
using AntigravityQuotaTray.UI;
using Xunit;

namespace AntigravityQuotaTray.Tests;

public class PeriodUsageTests
{
    static readonly DateTimeOffset Reset = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    static ConversationSession Chat(string id, double cost, int day = 0)
    {
        var t = Reset.AddDays(day);
        var tokens = new SessionTokenUsage(1000, 0, 50);
        var log = new SessionTelemetryLog(AiProvider.Codex, id, id, "gpt", t, SessionRunState.Idle,
            [new(t, "gpt", tokens, 0), new(t.AddMinutes(2 * cost), "gpt", tokens, 0)],
            [new(0, "task", t, t.AddMinutes(2 * cost))], []);
        return new(log, SessionRunState.Idle, CacheWarmthState.Cold, null, 0, tokens, 1, new(cost * 5, cost), [], []);
    }
    static SessionMonitorSnapshot Snapshot(params ConversationSession[] chats) => new(Reset.AddDays(4), chats, new Dictionary<AiProvider, QuotaCapacityEstimate>())
    {
        History = [new(Reset.AddHours(-1),null,null,null,null,null,CodexWeeklyPercent:10){CodexWeeklyResetUtc=Reset},
            new(Reset.AddDays(4),null,null,null,null,null,CodexWeeklyPercent:68){CodexWeeklyResetUtc=Reset.AddDays(7)}]
    };

    [Fact]
    public void PoolCalibrationUsesMatchedDropsOnlyAndSeparatesFiveHourCosts()
    {
        var c = Chat("source", 60);
        var turns = Enumerable.Range(1, 3).Select(i => new SessionTurn(Reset.AddMinutes(i), "gemini", new(1000, 0, 50))).ToArray();
        c = c with { Log = c.Log with { Provider = AiProvider.Antigravity, Turns = turns } };
        var history = Enumerable.Range(0, 5).Select(i => new HistoryPoint(Reset.AddMinutes(i), 100 - i * 4, 100 - i * 2, null, null, null)
        { GeminiWeeklyResetUtc = Reset.AddDays(7), Gemini5hResetUtc = Reset.AddHours(5) }).ToArray();
        var data = new PeriodUsage(Snapshot(c) with { History = history }, null);
        Assert.Equal(6, data.Charges.Sum(e => e.Weekly), 6);
        Assert.Equal(12, data.Charges.Sum(e => e.Short), 6);
        Assert.Empty(data.Periods(Pool.Claude, true));
    }

    [Fact]
    public void ResetAndLocalMidnightPartitionEventsWithoutDuplicatingCosts()
    {
        var c = Chat("a", 8);
        foreach (var boundary in new[] { Reset, new DateTimeOffset(Reset.LocalDateTime.Date.AddDays(1)) })
        {
            var turns = c.Turns;
            var data = new PeriodUsage(Snapshot(c with { Log = c.Log with { Turns = [turns[0] with { TimestampUtc = boundary.AddTicks(-1) }, turns[1] with { TimestampUtc = boundary }] } }), null);
            Assert.Equal(4, Assert.Single(data.Rows(Pool.Codex, false, boundary.AddDays(-1), boundary)).Cost);
            Assert.Equal(4, Assert.Single(data.Rows(Pool.Codex, false, boundary, boundary.AddDays(1))).Cost);
            Assert.Equal(2, data.Periods(Pool.Codex, false).Length);
            Assert.Empty(data.Periods(Pool.Codex, true));
            Assert.Empty(data.Periods(Pool.Gemini, false));
        }
        Assert.Equal(new Interval(Reset, Reset.AddMinutes(6)), Assert.Single(PeriodUsage.Merge(
            [new(Reset.AddMinutes(-1), Reset.AddMinutes(4)), new(Reset.AddMinutes(2), Reset.AddMinutes(8))], Reset, Reset.AddMinutes(6))));
    }

    [Fact]
    public void AmbiguousPromptsNeedExplicitLinksAndDuplicateInvocationsCountOnce()
    {
        var a = Chat("a", 1).Log with { Provider = AiProvider.Antigravity, DelegationCommands = [new(0, Reset, "powershell -File invoke_codex.ps1 -Prompt 'task'")] };
        var b = Chat("b", 2).Log;
        var c = Chat("c", 3).Log;
        Assert.True(Assert.Single(SessionDelegationMatcher.Match([a, b])).Probable);
        Assert.Empty(SessionDelegationMatcher.Match([a, b, c]));
        var link = new SessionDelegationMatcher.LocalLink("a", "b", Reset, Guid.NewGuid());
        Assert.Equal(2, SessionDelegationMatcher.Combine([a, b, c], [link, link, link with { Target = "c", Invocation = Guid.NewGuid() }]).Count);
    }

    [Fact]
    public void BothViewsPreserveSelectionAndTotals() => SessionTrayTests.RunSta(() =>
    {
        var popup = new SessionPopupWindow(AppLanguage.Pl);
        var sample = Snapshot(Chat("Przebudowa panelu", 12, 2), Chat("Diagnoza błędu", 8, 3), Chat("Testy integracyjne", 4, 1),
            Chat("Import danych", 2), Chat("Ustawienia", 1.5, 1), Chat("Eksport", 1.3), Chat("Ikony", 1.2));
        var source = Chat("Projekt panelu", 3, 2);
        source = source with
        {
            Log = source.Log with
            {
                Provider = AiProvider.Antigravity,
                Turns = source.Turns.Select(t => t with { Model = "gemini" }).ToArray(),
                DelegationCommands = [new(0, Reset.AddDays(2).AddMinutes(1), "codex resume worker")]
            }
        };
        var worker = sample.Sessions[0];
        sample = sample with
        {
            Sessions = [worker with { Log = worker.Log with { Id = "worker" } }, .. sample.Sessions.Skip(1), source],
            History = [.. sample.History, new(Reset.AddDays(4), null, 96, null, null, null) { GeminiWeeklyResetUtc = Reset.AddDays(7) }]
        };
        popup.UpdateView(sample, new(true, true), AppStrings.For(AppLanguage.Pl));
        void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Same(popup.HeaderActions, popup.StatsButton.Parent);
        var view = new StatisticsView(Pool.Codex);
        view.Update(sample, null, true);
        IEnumerable<DependencyObject> Walk(DependencyObject root)
        {
            yield return root;
            foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
                foreach (var descendant in Walk(child)) yield return descendant;
        }
        Button Find(string text) => Walk(view).OfType<Button>().First(b => b.ToolTip?.ToString()?.StartsWith(text) == true);
        var folder = Environment.GetEnvironmentVariable("USAGE_SCREENSHOTS");
        void Capture(string file)
        {
            var root = view;
            root.Measure(new Size(1440, double.PositiveInfinity));
            root.Arrange(new Rect(0, 0, 1440, root.DesiredSize.Height));
            root.UpdateLayout();
            if (folder == null) return;
            var bitmap = new RenderTargetBitmap(1440, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(root);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = System.IO.File.Create(System.IO.Path.Combine(folder, file + ".png"));
            encoder.Save(stream);
        }
        Capture("usage-ranking");
        Click(Find("Przebudowa"));
        Click(Find("Mapa"));
        Assert.Contains(Walk(view).OfType<TextBlock>(), t => t.Text == "Przebudowa panelu");
        Assert.Contains(Walk(view).OfType<TextBlock>(), t => t.Text.Contains("30%"));
        Capture("usage-map");
        Assert.Contains(Walk(view).OfType<TextBlock>(), t => t.Text.Contains("Projekt panelu"));
        Click(Find("Delegacja"));
        Assert.Contains(Walk(view).OfType<TextBlock>(), t => t.Text == "Projekt panelu");

        Assert.IsType<Grid>(popup.BodyScrollViewer.Content);
        if (folder != null)
        {
            popup.Show();
            Click(popup.StatsButton);
            Assert.True(popup.StatisticsOpen);
            var dashboard = (Window)typeof(SessionPopupWindow).GetField("_dashboard", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(popup)!;
            Assert.Equal(WindowState.Maximized, dashboard.WindowState);
            dashboard.Close();
            Assert.True(popup.IsVisible);
        }
        popup.CloseForShutdown();
    });

    [Fact]
    public void OptionalLocalSmokeTest()
    {
        if (Environment.GetEnvironmentVariable("USAGE_SCREENSHOTS") == null) return;
        using var monitor = new SessionMonitorService();
        var snapshot = monitor.Refresh();
        var data = new PeriodUsage(snapshot, null);
        foreach (var pool in Enum.GetValues<Pool>())
        {
            var period = data.Periods(pool, false).FirstOrDefault();
            if (period == null) continue;
            var rows = data.Rows(pool, false, period.Start, period.End);
            Console.WriteLine($"{pool}: {period.Start} - {period.End}, {rows.Length} chats, {rows.Sum(r => r.Cost):F2}%");
            Assert.All(rows, r => Assert.True(double.IsFinite(r.Cost)));
        }
    }
}
