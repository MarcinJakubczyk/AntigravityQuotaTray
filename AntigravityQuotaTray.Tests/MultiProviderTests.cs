using System.Globalization;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;
using AntigravityQuotaTray.Tray;
using AntigravityQuotaTray.UI;
using Xunit;

namespace AntigravityQuotaTray.Tests;

[Collection("Tray and WPF integration")]
public sealed class MultiProviderTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "AgyQuotaTests", Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-27T15:00:00Z", CultureInfo.InvariantCulture);

    public MultiProviderTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void CodexReader_ChoosesNewestSubscriptionEventAndTracksModelsAcrossSessions()
    {
        var first = SessionPath(Now, "first");
        File.WriteAllLines(first,
        [
            Rollout(Now.AddHours(-2), "turn_context", new { model = "gpt-5.4" }),
            Rollout(Now.AddHours(-1), "event_msg", TokenCount(14.5, 80, total: 150)),
            Rollout(Now.AddMinutes(-50), "event_msg", TokenCount(14.5, 80, total: 150)),
            Rollout(Now.AddMinutes(-2), "event_msg", TokenCount(99, 99, limitId: "codex_other")),
            "{\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\""
        ]);

        var second = SessionPath(Now.AddDays(-1), "second");
        File.WriteAllLines(second,
        [
            Rollout(Now.AddMinutes(-40), "turn_context", new { model = "gpt-5.4-mini" }),
            Rollout(Now.AddMinutes(-30), "event_msg", TokenCount(27.5, 100, total: 150)),
            Rollout(Now.AddMinutes(-10), "event_msg", TokenCount(null, null))
        ]);
        File.SetLastWriteTimeUtc(first, Now.UtcDateTime);
        File.SetLastWriteTimeUtc(second, Now.AddMinutes(-5).UtcDateTime);

        var reader = new CodexQuotaFetcher(_directory);
        var reading = reader.Read(Now);
        Assert.True(reader.IsInstalled);
        var quota = Assert.IsType<CodexQuotaReading>(reading.Quota);
        Assert.Equal(Now.AddMinutes(-30), quota.TimestampUtc);
        Assert.Equal(73, quota.FiveHour?.RemainingPercent);
        Assert.Equal(0, quota.Weekly?.RemainingPercent);
        Assert.Equal(QuotaStatus.Low, quota.Weekly?.Status);
        Assert.Equal(Now.AddHours(2), quota.FiveHour?.ResetUtc);
        Assert.Equal(Now.AddDays(5), quota.Weekly?.ResetUtc);
        Assert.Collection(reading.ModelEvents,
            entry =>
            {
                Assert.Equal("gpt-5.4", entry.RawModel);
                Assert.Equal(10, entry.CacheReadTokens);
                Assert.Equal(121, entry.WeightedTokens);
            },
            entry => Assert.Equal("gpt-5.4-mini", entry.RawModel));
        Assert.Equal(reading.ModelEvents, reader.Read(Now).ModelEvents);
    }

    [Fact]
    public void CodexReader_ResumesPartialRecordAndReadsWeeklyOnlyAndOlderQuota()
    {
        var path = SessionPath(Now.AddDays(-9), "long-running");
        var old = Rollout(Now.AddDays(-8), "event_msg", TokenCount(10, 20, model: "gpt-5.4"));
        var newReading = Rollout(Now.AddMinutes(-2), "event_msg", new
        {
            type = "token_count",
            model = "gpt-5.4",
            rate_limits = new { primary = new { used_percent = -10, window_minutes = 10080, resets_at = long.MaxValue } }
        });
        File.WriteAllLines(path, [new string(' ', 70_000), old]);
        File.AppendAllText(path, newReading[..^5]);

        var reader = new CodexQuotaFetcher(_directory);
        var beforeAppend = reader.Read(Now);
        Assert.Equal(90, beforeAppend.Quota?.FiveHour?.RemainingPercent);
        Assert.Empty(beforeAppend.ModelEvents);

        File.AppendAllText(path, newReading[^5..]);
        var completed = reader.Read(Now);
        Assert.Null(completed.Quota?.FiveHour);
        Assert.Equal(100, completed.Quota?.Weekly?.RemainingPercent);
        Assert.False(completed.Quota?.Weekly?.HasResetTime);
        Assert.Equal("gpt-5.4", Assert.Single(completed.ModelEvents).RawModel);

        File.AppendAllText(path, Environment.NewLine);
        Assert.Single(reader.Read(Now).ModelEvents);

        File.WriteAllText(path, old);
        var truncated = reader.Read(Now);
        Assert.Equal(90, truncated.Quota?.FiveHour?.RemainingPercent);
        Assert.Empty(truncated.ModelEvents);
    }

    [Fact]
    public void CodexReader_ResetsEachExpiredWindowWithoutAnyFileChange()
    {
        var path = SessionPath(Now, "reset");
        File.WriteAllLines(path, [Rollout(Now, "event_msg", TokenCount(39, 37))]);
        var reader = new CodexQuotaFetcher(_directory);
        var reset = Now.AddHours(2);

        Assert.Equal(61, reader.Read(reset.AddTicks(-1)).Quota?.FiveHour?.RemainingPercent);
        var quota = Assert.IsType<CodexQuotaReading>(reader.Read(reset).Quota);
        var fiveHour = Assert.IsType<QuotaBucket>(quota.FiveHour);
        Assert.Equal(100, fiveHour.RemainingPercent);
        Assert.Equal(1, fiveHour.RemainingFraction);
        Assert.Equal(QuotaStatus.Ok, fiveHour.Status);
        Assert.False(fiveHour.HasResetTime);
        Assert.Equal(63, quota.Weekly?.RemainingPercent);
        Assert.Equal(Now, quota.TimestampUtc);
        Assert.Equal(100, reader.Read(Now.AddDays(5)).Quota?.Weekly?.RemainingPercent);

        var nextReset = reset.AddHours(5);
        File.AppendAllLines(path, [Rollout(reset.AddMinutes(1), "event_msg", TokenCount(4, 38, reset: nextReset))]);
        var updated = Assert.IsType<QuotaBucket>(reader.Read(reset.AddMinutes(2)).Quota?.FiveHour);
        Assert.Equal(96, updated.RemainingPercent);
        Assert.Equal(nextReset, updated.ResetUtc);
    }

    [Fact]
    public void CodexReader_DiscoversArchivedSnapshotWithNewerEventAndOlderFileTime()
    {
        var active = SessionPath(Now, "active");
        File.WriteAllLines(active, [Rollout(Now.AddMinutes(-5), "event_msg", TokenCount(20, 30))]);
        File.SetLastWriteTimeUtc(active, Now.UtcDateTime);
        var reader = new CodexQuotaFetcher(_directory);
        Assert.Equal(80, reader.Read(Now).Quota?.FiveHour?.RemainingPercent);

        var archived = Path.Combine(_directory, "archived_sessions", "rollout-archived.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(archived)!);
        File.WriteAllLines(archived, [Rollout(Now.AddMinutes(-2), "event_msg", TokenCount(30, 40))]);
        File.SetLastWriteTimeUtc(archived, Now.AddDays(-10).UtcDateTime);
        Assert.Equal(70, reader.Read(Now).Quota?.FiveHour?.RemainingPercent);
    }

    [Fact]
    public void CodexReader_EmptyOrMissingSessionsReturnsNoData()
    {
        var reader = new CodexQuotaFetcher(Path.Combine(_directory, "missing"));
        Assert.False(reader.IsInstalled);
        Assert.Null(reader.Read(Now).Quota);
        Assert.Empty(reader.Read(Now).ModelEvents);

        File.WriteAllText(SessionPath(Now, "empty"), "{}");
        Assert.Null(new CodexQuotaFetcher(_directory).Read(Now).Quota);
    }

    [Fact]
    public void HistoryStore_PersistsLegacyAntigravityCodexAndCombinedSamples()
    {
        var store = new HistoryStore(_directory);
        File.WriteAllText(store.FilePath, """{"t":"2026-11-27T14:00:00Z","g5":89}""" + Environment.NewLine);
        var agyOnly = BlankSnapshot(Now.AddMinutes(-40)) with { ClaudeWeekly = Bucket(22, "weekly") };
        var codexOnly = BlankSnapshot(Now.AddMinutes(-30)) with { CodexWeekly = Bucket(0, "weekly") };
        var both = BlankSnapshot(Now.AddMinutes(-20)) with { RemainingCredits = 0, Codex5h = Bucket(65, "5h") };
        store.Append(agyOnly, "Claude");
        store.Append(codexOnly, codexActiveModelsSummary: "gpt-5.4");
        store.Append(both, "Gemini", "gpt-5.4-mini");
        store.Append(BlankSnapshot(Now));

        var points = store.LoadRange(TimeSpan.FromHours(2), Now);
        Assert.Equal(4, points.Count);
        Assert.Equal(89, points[0].G5);
        Assert.Null(points[0].Codex5hPercent);
        Assert.Equal(3, points.Count(p => p.HasAntigravityData));
        Assert.Equal(2, points.Count(p => p.HasCodexData));
        Assert.Equal("Claude", points[1].Models);
        Assert.Equal(22, points[1].Cw);
        Assert.False(points[2].HasAntigravityData);
        Assert.Equal(0, points[2].CodexWeeklyPercent);
        Assert.Equal("gpt-5.4", points[2].CodexActiveModels);
        Assert.Equal(0, points[3].Cr);
        Assert.Equal(65, points[3].Codex5hPercent);
        Assert.Equal("Gemini", points[3].Models);
        Assert.Equal("gpt-5.4-mini", points[3].CodexActiveModels);
    }

    [Fact]
    public void HistoryStore_ChartRangeKeepsLatestReadingBeforeSevenDaysForEachQuotaSeries()
    {
        var store = new HistoryStore(_directory);
        var cutoff = Now.AddDays(-7);
        var latestGemini = cutoff.AddMinutes(-20);
        var latestCodexFiveHour = cutoff.AddHours(-2);
        var latestCodexWeekly = cutoff.AddHours(-3);
        store.Append(BlankSnapshot(latestGemini) with { Gemini5h = Bucket(75, "5h"), GeminiWeekly = Bucket(90, "weekly") });
        store.Append(BlankSnapshot(latestCodexFiveHour) with { Codex5h = Bucket(65, "5h") });
        store.Append(BlankSnapshot(latestCodexWeekly) with { CodexWeekly = Bucket(0, "weekly") });
        store.Append(BlankSnapshot(cutoff.AddDays(-1)) with { Gemini5h = Bucket(82, "5h") });
        store.Append(BlankSnapshot(cutoff.AddMinutes(-5)) with { RemainingCredits = 200 });
        store.Append(BlankSnapshot(cutoff) with { Gemini5h = Bucket(74, "5h") });

        var chart = store.LoadChartRange(TimeSpan.FromDays(7), Now);
        Assert.Equal(new[] { latestCodexWeekly, latestCodexFiveHour, latestGemini, cutoff }, chart.Select(p => p.T));
        Assert.Equal(0, chart[0].CodexWeeklyPercent);
        Assert.Equal(cutoff, Assert.Single(store.LoadRange(TimeSpan.FromDays(7), Now)).T);
    }

    [Theory]
    [InlineData(6)]
    [InlineData(24)]
    [InlineData(168)]
    public void HistoryChart_CarriesEachQuotaSeriesUntilItsOwnFirstReading(int rangeHours)
    {
        var cutoff = Now.AddHours(-rangeHours);
        var oldFiveHour = new HistoryPoint(cutoff.AddMinutes(-10), 80, null, null, null, null);
        var oldWeekly = new HistoryPoint(cutoff.AddMinutes(-5), null, 0, null, null, null, CodexWeeklyPercent: 70);
        var firstFiveHour = oldFiveHour with { T = cutoff.AddHours(1), G5 = 65 };
        var firstWeekly = oldWeekly with { T = cutoff.AddHours(2), Gw = 1, CodexWeeklyPercent = null };
        HistoryPoint[] points = [oldFiveHour, oldWeekly, firstFiveHour, firstWeekly];

        var fiveHour = HistoryChartControl.FindOpeningSegment(points, cutoff, Now, p => p.G5);
        var weekly = HistoryChartControl.FindOpeningSegment(points, cutoff, Now, p => p.Gw);
        var codexWeekly = HistoryChartControl.FindOpeningSegment(points, cutoff, Now, p => p.CodexWeeklyPercent);

        Assert.Equal(new HistoryChartControl.OpeningSegment(oldFiveHour.T, 80, firstFiveHour, 65), fiveHour);
        Assert.Equal(new HistoryChartControl.OpeningSegment(oldWeekly.T, 0, firstWeekly, 1), weekly);
        Assert.Equal(new HistoryChartControl.OpeningSegment(oldWeekly.T, 70, null, null), codexWeekly);
        Assert.Null(HistoryChartControl.FindOpeningSegment(points, cutoff, Now, p => p.Codex5hPercent));
        Assert.Null(HistoryChartControl.FindOpeningSegment([firstFiveHour], cutoff, Now, p => p.G5));
        Assert.Null(HistoryChartControl.FindOpeningSegment(
            [oldFiveHour, firstFiveHour with { T = cutoff }], cutoff, Now, p => p.G5));
    }

    [Theory]
    [InlineData(24, false, 70, 95)]
    [InlineData(24, false, 95, 70)]
    [InlineData(168, true, 95, 70)]
    public void HistoryChart_StepsAtTheFirstReadingAfterAQuotaGap(int hours, bool modelBreakdown, int before, int after)
    {
        SessionTrayTests.RunSta(() =>
        {
            var start = Now.AddHours(-hours);
            var lastBefore = start.AddHours(hours / 3.0).AddMinutes(-4);
            var firstAfter = start.AddHours(hours * 2.0 / 3).AddMinutes(4);
            var readings = Enumerable.Range(0, hours * 12 + 1)
                .Select(i => Sample(start.AddMinutes(i * 5), null))
                .Append(Sample(lastBefore, before))
                .Append(Sample(firstAfter, after))
                .OrderBy(p => p.T)
                .ToArray();
            var chart = new HistoryChartControl { IsCodexChart = true };
            chart.SetData(readings, hours, false, endUtc: Now);
            if (modelBreakdown)
            {
                chart.ToggleModelBreakdown();
            }
            chart.Measure(new Size(760, 150));
            chart.Arrange(new Rect(0, 0, 760, 150));

            var color = modelBreakdown ? Color.FromRgb(100, 116, 139) : Color.FromRgb(52, 211, 153);
            var line = Assert.Single(Lines(VisualTreeHelper.GetDrawing(chart), color));
            var gapX = (X(lastBefore) + X(firstAfter)) / 2;
            var middleY = Y((before + after) / 2.0);
            Assert.True(line.Geometry.StrokeContains(line.Pen, new Point(gapX, Y(before))));
            Assert.False(line.Geometry.StrokeContains(line.Pen, new Point(gapX, middleY)));
            Assert.True(line.Geometry.StrokeContains(line.Pen, new Point(X(firstAfter), middleY)));

            HistoryPoint Sample(DateTimeOffset t, int? value) => new(t, null, null, null, null, null,
                Codex5hPercent: modelBreakdown ? value : 100,
                CodexWeeklyPercent: modelBreakdown ? 100 : value);
            double X(DateTimeOffset t) => 30 + 720 * (t - start).TotalHours / hours;
            static double Y(double percent) => 130 - 120 * percent / 100;

            static IEnumerable<GeometryDrawing> Lines(Drawing drawing, Color color) => drawing switch
            {
                DrawingGroup group => group.Children.SelectMany(child => Lines(child, color)),
                GeometryDrawing { Geometry: StreamGeometry, Pen.Brush: SolidColorBrush brush } line
                    when brush.Color == color => [line],
                _ => []
            };
        });
    }

    [Fact]
    public void SettingsStore_UsesProviderDefaultsAndValidatesFieldsIndividually()
    {
        var store = new SettingsStore(_directory);
        File.WriteAllText(store.FilePath, """{"PollIntervalMinutes":1,"Language":"Pl"}""");
        var legacy = store.Load();
        Assert.Equal(1, legacy.PollIntervalMinutes);
        Assert.Equal(AppLanguage.Pl, legacy.Language);
        Assert.Equal(ProviderDetectionMode.AutoDetect, legacy.AntigravityProviderMode);
        Assert.Equal(ProviderDetectionMode.AutoDetect, legacy.CodexProviderMode);
        Assert.Equal(PrimaryQuotaSource.Auto, legacy.PrimaryQuotaSource);
        Assert.False(legacy.ShowCodexTrayIcon);
        Assert.Equal(24, legacy.CodexChartRangeHours);

        File.WriteAllText(store.FilePath, """
            {"PollIntervalMinutes":0,"ChartRangeHours":7,"CodexChartRangeHours":-1,"Language":"Pl",
             "AntigravityProviderMode":"unknown","CodexProviderMode":99,"PrimaryQuotaSource":{"bad":true},
             "PausePollingWhenIdeClosed":true}
            """);
        var validated = store.Load();
        Assert.Equal(AppSettings.DefaultPollIntervalMinutes, validated.PollIntervalMinutes);
        Assert.Equal(24, validated.ChartRangeHours);
        Assert.Equal(24, validated.CodexChartRangeHours);
        Assert.Equal(AppLanguage.Pl, validated.Language);
        Assert.Equal(ProviderDetectionMode.AutoDetect, validated.AntigravityProviderMode);
        Assert.Equal(ProviderDetectionMode.AutoDetect, validated.CodexProviderMode);
        Assert.Equal(PrimaryQuotaSource.Auto, validated.PrimaryQuotaSource);

        validated.AntigravityProviderMode = ProviderDetectionMode.Disabled;
        validated.CodexProviderMode = ProviderDetectionMode.Enabled;
        validated.PrimaryQuotaSource = PrimaryQuotaSource.OpenAiCodex;
        validated.CodexChartRangeHours = 168;
        validated.ShowCodexTrayIcon = true;
        store.Save(validated);
        Assert.DoesNotContain("PausePollingWhenIdeClosed", File.ReadAllText(store.FilePath));
        var reloaded = store.Load();
        Assert.Equal(ProviderDetectionMode.Disabled, reloaded.AntigravityProviderMode);
        Assert.Equal(ProviderDetectionMode.Enabled, reloaded.CodexProviderMode);
        Assert.Equal(PrimaryQuotaSource.OpenAiCodex, reloaded.PrimaryQuotaSource);
        Assert.Equal(168, reloaded.CodexChartRangeHours);
        Assert.True(reloaded.ShowCodexTrayIcon);

        reloaded.ShowCodexTrayIcon = false;
        store.Save(reloaded);
        Assert.False(store.Load().ShowCodexTrayIcon);
    }

    [Fact]
    public void ProviderDetection_OnlyProbesWhenUsingAutoDetect()
    {
        static bool UnexpectedProbe() => throw new InvalidOperationException("Unexpected detection call.");
        Assert.True(App.IsProviderActive(ProviderDetectionMode.Enabled, UnexpectedProbe));
        Assert.False(App.IsProviderActive(ProviderDetectionMode.Disabled, UnexpectedProbe));
        Assert.True(App.IsProviderActive(ProviderDetectionMode.AutoDetect, () => true));
        Assert.False(App.IsProviderActive(ProviderDetectionMode.AutoDetect, () => false));
    }

    [Fact]
    public void Tray_UsesCodexAutomaticallyAndHonorsExplicitProviderSelection()
    {
        var codexOnly = new ProviderAvailability(false, true);
        Assert.Equal(PrimaryQuotaSource.OpenAiCodex, codexOnly.GetTrayPreference(PrimaryQuotaSource.AntigravityGemini));
        var antigravityOnly = new ProviderAvailability(true, false);
        Assert.Equal(PrimaryQuotaSource.Auto, antigravityOnly.GetTrayPreference(PrimaryQuotaSource.OpenAiCodex));

        var codex = BlankSnapshot(Now) with { Codex5h = Bucket(39, "5h"), CodexWeekly = Bucket(58, "weekly") };
        var both = codex with { Gemini5h = Bucket(70, "5h"), Claude5h = Bucket(25, "5h") };
        Assert.Contains("OpenAI Codex Quota · 5h: 39% · Wk: 58%", TrayIconRenderer.BuildTooltipText(codex));
        Assert.Contains("Gemini Quota · 5h: 70%", TrayIconRenderer.BuildTooltipText(both));
        Assert.Contains("Claude & GPT Quota · 5h: 25%", TrayIconRenderer.BuildTooltipText(
            both, source: PrimaryQuotaSource.AntigravityClaude));
        Assert.Contains("Tyg: 58%", TrayIconRenderer.BuildTooltipText(both, AppLanguage.Pl, PrimaryQuotaSource.OpenAiCodex));

        using var automaticIcon = TrayIconRenderer.RenderIcon(codex, TrayIconStyle.DualBars, PrimaryQuotaSource.Auto);
        using var codexIcon = TrayIconRenderer.RenderIcon(both, TrayIconStyle.DualBars, PrimaryQuotaSource.OpenAiCodex);
        using var geminiIcon = TrayIconRenderer.RenderIcon(both, TrayIconStyle.DualBars, PrimaryQuotaSource.AntigravityGemini);
        using var automaticBitmap = automaticIcon.ToBitmap();
        using var codexBitmap = codexIcon.ToBitmap();
        using var geminiBitmap = geminiIcon.ToBitmap();
        static IEnumerable<int> Pixels(System.Drawing.Bitmap bitmap)
        {
            for (var y = 0; y < bitmap.Height; y++)
            {
                for (var x = 0; x < bitmap.Width; x++)
                {
                    yield return bitmap.GetPixel(x, y).ToArgb();
                }
            }
        }

        var automaticPixels = Pixels(automaticBitmap).ToArray();
        Assert.Equal(automaticPixels, Pixels(codexBitmap));
        Assert.False(automaticPixels.SequenceEqual(Pixels(geminiBitmap)));
    }

    [Fact]
    public void Tray_CodexBarsAndNumberKeepDistinctBlueWindowsAtSmallSizes()
    {
        var snapshot = BlankSnapshot(Now) with
        {
            Codex5h = Bucket(90, "5h"),
            CodexWeekly = Bucket(90, "weekly")
        };

        foreach (var style in new[] { TrayIconStyle.DualBars, TrayIconStyle.NumberWithWeeklyBar })
        {
            using var icon = TrayIconRenderer.RenderIcon(snapshot, style, PrimaryQuotaSource.OpenAiCodex);
            using var bitmap = icon.ToBitmap();
            using var small = new System.Drawing.Bitmap(bitmap, 16, 16);
            var pixels = Enumerable.Range(0, 16)
                .SelectMany(y => Enumerable.Range(0, 16).Select(x => small.GetPixel(x, y)))
                .ToArray();
            Assert.Contains(pixels, color => color.B > 170 && color.G > 160 && color.R < 100);
            Assert.Contains(pixels, color => color.B > 155 && color.B - color.G > 65 && color.R < 130);
        }

        Assert.Contains("OpenAI Codex", TrayIconRenderer.BuildTooltipText(null, AppLanguage.Pl, PrimaryQuotaSource.OpenAiCodex));
    }

    [Theory]
    [InlineData(100, 0x8291FF)]
    [InlineData(40, 0x8291FF)]
    [InlineData(39, 0xF59E0B)]
    [InlineData(20, 0xF59E0B)]
    [InlineData(19, 0xEF4444)]
    [InlineData(1, 0xEF4444)]
    [InlineData(0, 0x8E343A)]
    public void Tray_WeeklyOnlyCodexRingFollowsPopupThresholds(int percent, int expected)
    {
        var snapshot = BlankSnapshot(Now) with { CodexWeekly = Bucket(percent, "weekly") };
        using var icon = TrayIconRenderer.RenderIcon(snapshot, TrayIconStyle.RingGauge, PrimaryQuotaSource.Auto);
        using var bitmap = icon.ToBitmap();
        Assert.Equal(expected, Rgb(bitmap, 16, 4));
        Assert.Equal(0x8291FF, Rgb(bitmap, 16, 16));
    }

    [Fact]
    public void Tray_EqualWarningsKeepDifferentProviderCores()
    {
        var snapshot = BlankSnapshot(Now) with { Gemini5h = Bucket(39, "5h"), CodexWeekly = Bucket(39, "weekly") };
        using var gemini = TrayIconRenderer.RenderGeminiIcon(snapshot, TrayIconStyle.RingGauge);
        using var codex = TrayIconRenderer.RenderIcon(snapshot, TrayIconStyle.RingGauge, PrimaryQuotaSource.OpenAiCodex);
        using var circle = gemini.ToBitmap();
        using var diamond = codex.ToBitmap();
        Assert.Equal(0xF59E0B, Rgb(circle, 16, 4));
        Assert.Equal(0xF59E0B, Rgb(diamond, 16, 4));
        // The circle extends farther along the diagonal than the diamond.
        Assert.True(circle.GetPixel(19, 20).G > 150);
        Assert.True(diamond.GetPixel(19, 20).B < 130);
        using var smallCircle = new System.Drawing.Bitmap(circle, 16, 16);
        using var smallDiamond = new System.Drawing.Bitmap(diamond, 16, 16);
        Assert.Equal(0x30D483, Rgb(smallCircle, 8, 8));
        Assert.Equal(0x8291FF, Rgb(smallDiamond, 8, 8));
    }

    [Fact]
    public void Tray_DualRingsShowEachStatusAndKeepGeminiWeeklyBlock()
    {
        var snapshot = BlankSnapshot(Now) with
        {
            Codex5h = Bucket(19, "5h"), CodexWeekly = Bucket(39, "weekly"),
            Gemini5h = Bucket(72, "5h"), GeminiWeekly = Bucket(0, "weekly")
        };
        using var codex = TrayIconRenderer.RenderIcon(snapshot, TrayIconStyle.RingGauge, PrimaryQuotaSource.OpenAiCodex);
        using var bitmap = codex.ToBitmap();
        Assert.Equal(0xF59E0B, Rgb(bitmap, 16, 4));
        Assert.Equal(0x765425, Rgb(bitmap, 4, 16));
        Assert.Equal(0xEF4444, Rgb(bitmap, 16, 10));
        Assert.Equal(0x82363E, Rgb(bitmap, 10, 16));
        Assert.Equal(0x8291FF, Rgb(bitmap, 16, 16));

        using var gemini = TrayIconRenderer.RenderGeminiIcon(snapshot, TrayIconStyle.RingGauge);
        using var blocked = gemini.ToBitmap();
        Assert.Equal(0x8E343A, Rgb(blocked, 16, 4));
        Assert.Equal(0x39404B, Rgb(blocked, 16, 10));
        Assert.Equal(0x30D483, Rgb(blocked, 16, 16));
    }

    [Fact]
    public void Tray_WeeklyResetRestoresBothHealthyRings()
    {
        var snapshot = BlankSnapshot(Now) with { Gemini5h = Bucket(100, "5h"), GeminiWeekly = Bucket(8, "weekly") };
        using var low = TrayIconRenderer.RenderGeminiIcon(snapshot, TrayIconStyle.RingGauge);
        using var before = low.ToBitmap();
        Assert.Equal(0xEF4444, Rgb(before, 16, 4));
        Assert.Equal(0x82363E, Rgb(before, 4, 16));
        Assert.Equal(0x359C74, Rgb(before, 16, 10));

        using var reset = TrayIconRenderer.RenderGeminiIcon(
            snapshot with { GeminiWeekly = Bucket(100, "weekly") }, TrayIconStyle.RingGauge);
        using var after = reset.ToBitmap();
        Assert.Equal(0x30D483, Rgb(after, 4, 16));
        Assert.Equal(0x30D483, Rgb(after, 16, 10));
    }

    [Fact]
    public void Tray_UnknownReadingIsNotExhausted()
    {
        var weekly = Bucket(0, "weekly") with { Status = QuotaStatus.Unknown };
        var snapshot = BlankSnapshot(Now) with { CodexWeekly = weekly };
        using var icon = TrayIconRenderer.RenderIcon(snapshot, TrayIconStyle.RingGauge, PrimaryQuotaSource.OpenAiCodex);
        using var bitmap = icon.ToBitmap();
        Assert.Equal(0x39404B, Rgb(bitmap, 16, 4));
    }

    private static int Rgb(System.Drawing.Bitmap bitmap, int x, int y) => bitmap.GetPixel(x, y).ToArgb() & 0xFFFFFF;

    [Fact]
    public void Popup_CollapsesInactiveSectionsAndKeepsChartRangesIndependent()
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var settings = new AppSettings();
                var window = new PopupWindow(settings);
                try
                {
                    var agySection = (StackPanel)window.FindName("AntigravitySection");
                    var codexSection = (StackPanel)window.FindName("CodexSection");
                    var agyHeader = (ToggleButton)window.FindName("AntigravityHeader");
                    var codexHeader = (ToggleButton)window.FindName("CodexHeader");
                    var codexContent = (StackPanel)window.FindName("CodexContent");
                    var snapshot = BlankSnapshot(Now) with { Codex5h = Bucket(44, "5h") };
                    using var tray = new TrayManager(window, settings);

                    window.UpdateView(snapshot, [], settings, providers: new ProviderAvailability(false, true));
                    Assert.Equal(Visibility.Collapsed, agySection.Visibility);
                    Assert.Equal(Visibility.Visible, codexSection.Visibility);
                    Assert.Equal(Visibility.Collapsed, codexHeader.Visibility);
                    var fiveHourRow = (FrameworkElement)window.FindName("CodexFiveHourRow");
                    var weeklyRow = (FrameworkElement)window.FindName("CodexWeeklyRow");
                    Assert.Equal(Visibility.Visible, fiveHourRow.Visibility);
                    Assert.Equal(Visibility.Collapsed, weeklyRow.Visibility);

                    var weeklyOnly = snapshot with { Codex5h = null, CodexWeekly = Bucket(80, "weekly") };
                    window.UpdateView(weeklyOnly, [], settings, providers: new ProviderAvailability(false, true));
                    Assert.Equal(Visibility.Collapsed, fiveHourRow.Visibility);
                    Assert.Equal(Visibility.Visible, weeklyRow.Visibility);
                    var codexChart = (HistoryChartControl)window.FindName("CodexHistoryChart");
                    var codexLegend = (WrapPanel)window.FindName("CodexChartLegendPanel");
                    Assert.Equal(Visibility.Collapsed, codexLegend.Visibility);
                    codexChart.ToggleModelBreakdown();
                    Assert.Equal(Visibility.Visible, codexLegend.Visibility);
                    Assert.Single(codexLegend.Children.Cast<StackPanel>());
                    codexChart.ToggleModelBreakdown();
                    Assert.Equal(Visibility.Collapsed, codexLegend.Visibility);

                    var both = new ProviderAvailability(true, true);
                    settings.PrimaryQuotaSource = PrimaryQuotaSource.OpenAiCodex;
                    settings.ShowCodexTrayIcon = true;
                    window.UpdateView(snapshot, [], settings, providers: both);
                    tray.UpdateDisplay(snapshot, settings, both);
                    Assert.True(tray.IsCodexTrayIconVisible);

                    settings.ShowCodexTrayIcon = false;
                    window.UpdateView(snapshot, [], settings, providers: both);
                    tray.UpdateDisplay(snapshot, settings, both);
                    Assert.False(tray.IsCodexTrayIconVisible);
                    Assert.Equal(Visibility.Visible, agyHeader.Visibility);
                    Assert.Equal(Visibility.Visible, codexHeader.Visibility);

                    var scrollViewer = (ScrollViewer)window.FindName("BodyScrollViewer");
                    var sections = (StackPanel)scrollViewer.Content;
                    var extraSection = new Border { Height = 180 };
                    var trailingSection = new Border { Height = 300 };
                    sections.Children.Insert(sections.Children.IndexOf(codexSection), extraSection);
                    sections.Children.Add(trailingSection);
                    window.SizeToContent = SizeToContent.Manual;
                    window.Height = 200;
                    window.ShowActivated = false;
                    window.Show();
                    window.ScrollToQuotaSource(PrimaryQuotaSource.OpenAiCodex);
                    window.UpdateLayout();
                    Assert.True(scrollViewer.VerticalOffset > extraSection.Height);
                    Assert.InRange(codexHeader.TranslatePoint(new Point(), scrollViewer).Y, 0, 1);
                    extraSection.Height += 60;
                    window.ScrollToQuotaSource(PrimaryQuotaSource.OpenAiCodex);
                    window.UpdateLayout();
                    Assert.InRange(codexHeader.TranslatePoint(new Point(), scrollViewer).Y, 0, 1);
                    window.ScrollToQuotaSource(PrimaryQuotaSource.AntigravityClaude);
                    window.UpdateLayout();
                    Assert.Equal(0, scrollViewer.VerticalOffset);
                    window.Hide();
                    sections.Children.Remove(extraSection);
                    sections.Children.Remove(trailingSection);

                    var store = new SettingsStore(_directory);
                    window.SettingsChanged += store.Save;
                    codexHeader.IsChecked = false;
                    codexHeader.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    window.UpdateLayout();
                    Assert.Equal(Visibility.Collapsed, codexContent.Visibility);
                    Assert.True(store.Load().AntigravityQuotaSectionExpanded);
                    Assert.False(store.Load().CodexQuotaSectionExpanded);

                    var codexRange = (ComboBox)window.FindName("CodexRangeCombo");
                    codexRange.SelectedIndex = 2;
                    Assert.Equal(24, settings.ChartRangeHours);
                    Assert.Equal(168, settings.CodexChartRangeHours);

                    window.UpdateView(snapshot, [], settings, providers: new ProviderAvailability(true, false));
                    Assert.Equal(Visibility.Visible, agySection.Visibility);
                    Assert.Equal(Visibility.Collapsed, codexSection.Visibility);
                    Assert.Equal(Visibility.Collapsed, agyHeader.Visibility);
                    window.UpdateView(snapshot, [], settings, providers: new ProviderAvailability(false, true));
                    Assert.Equal(Visibility.Visible, codexContent.Visibility);
                    window.UpdateView(snapshot, [], store.Load(), providers: both);
                    Assert.Equal(Visibility.Collapsed, codexContent.Visibility);
                }
                finally
                {
                    window.Close();
                }
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)));
        failure?.Throw();
    }

    private string SessionPath(DateTimeOffset date, string name)
    {
        var folder = Path.Combine(_directory, "sessions", date.ToString("yyyy", CultureInfo.InvariantCulture),
            date.ToString("MM", CultureInfo.InvariantCulture), date.ToString("dd", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, $"rollout-{name}.jsonl");
    }

    private static string Rollout(DateTimeOffset timestamp, string type, object payload) =>
        JsonSerializer.Serialize(new { timestamp, type, payload });

    private static object TokenCount(double? primary, double? secondary, long? total = null,
        string? model = null, string? limitId = "codex", DateTimeOffset? reset = null) => new
    {
        type = "token_count",
        model,
        info = total is null ? null : new
        {
            total_token_usage = new { total_tokens = total },
            last_token_usage = new { input_tokens = 100, cached_input_tokens = 10, output_tokens = 30 }
        },
        rate_limits = new
        {
            limit_id = limitId,
            primary = primary is null ? null : new { used_percent = primary, resets_at = (reset ?? Now.AddHours(2)).ToUnixTimeSeconds() },
            secondary = secondary is null ? null : new { used_percent = secondary, resets_at = Now.AddDays(5).ToUnixTimeSeconds() }
        }
    };

    private static QuotaSnapshot BlankSnapshot(DateTimeOffset time) =>
        new(time, null, null, null, null, null, null, null);

    private static QuotaBucket Bucket(int remaining, string window) =>
        new("Subscription", "subscription", window, remaining / 100.0, remaining,
            QuotaSnapshot.StatusFromPercent(remaining), Now.AddHours(1));
}
