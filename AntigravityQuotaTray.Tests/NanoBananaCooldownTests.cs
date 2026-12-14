using System.IO;
using System.Text;
using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;
using AntigravityQuotaTray.UI;

namespace AntigravityQuotaTray.Tests;

[Collection("Tray and WPF integration")]
public sealed class NanoBananaCooldownTests : IDisposable
{
    private readonly string _tempDir;

    public NanoBananaCooldownTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "NanoBananaCooldownTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup lock
        }
    }

    [Theory]
    [InlineData("Your quota will reset after 4h51m33s.", 4, 51, 33)]
    [InlineData("Your quota will reset after 12m5s.", 0, 12, 5)]
    [InlineData("Your quota will reset after 40s.", 0, 0, 40)]
    [InlineData("Your quota will reset after 1h5m.", 1, 5, 0)]
    [InlineData("Your quota will reset after 2h.", 2, 0, 0)]
    [InlineData("Your quota will reset after 3h10s.", 3, 0, 10)]
    [InlineData("Your quota will reset after 45m12s", 0, 45, 12)]
    public void TryParseResetDuration_ParsesAllCombinations(string text, int hours, int minutes, int seconds)
    {
        var ok = NanoBananaCooldownScanner.TryParseResetDuration(text, out var duration);

        Assert.True(ok);
        Assert.Equal(new TimeSpan(hours, minutes, seconds), duration);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Your quota will reset after soon.")]
    [InlineData("Your quota will reset after 0s.")]
    [InlineData("unrelated error text")]
    public void TryParseResetDuration_RejectsInvalidOrZeroDurations(string text)
    {
        var ok = NanoBananaCooldownScanner.TryParseResetDuration(text, out _);

        Assert.False(ok);
    }

    [Fact]
    public void TryParseTranscriptLine_CalculatesResetAtUtcFromExactTranscriptFormat()
    {
        const string line =
            """{"status":"ERROR","error":"image generation quota exceeded, try again later: transport error (ResourceExhausted, HTTP 429): You have exhausted your capacity on this model. Your quota will reset after 4h51m33s.: RESOURCE_EXHAUSTED (code 429): ...","created_at":"2026-12-14T22:57:47Z"}""";

        var ok = NanoBananaCooldownScanner.TryParseTranscriptLine(line, out var cooldown);

        Assert.True(ok);
        Assert.NotNull(cooldown);
        Assert.Equal(DateTimeOffset.Parse("2026-12-14T22:57:47Z"), cooldown.CreatedAtUtc);
        Assert.Equal(new TimeSpan(4, 51, 33), cooldown.ReportedDuration);
        Assert.Equal(DateTimeOffset.Parse("2026-12-15T03:49:20Z"), cooldown.ResetUtc);
    }

    [Fact]
    public void TryParseTranscriptLine_IgnoresNonErrorTruncatedAndUnrelatedLines()
    {
        Assert.False(NanoBananaCooldownScanner.TryParseTranscriptLine(
            """{"status":"OK","error":"image generation quota exceeded. Your quota will reset after 1h.","created_at":"2026-12-14T22:57:47Z"}""",
            out _));
        Assert.False(NanoBananaCooldownScanner.TryParseTranscriptLine(
            """{"status":"ERROR","error":"rate limit exceeded. Your quota will reset after 1h.","created_at":"2026-12-14T22:57:47Z"}""",
            out _));
        Assert.False(NanoBananaCooldownScanner.TryParseTranscriptLine(
            """{"status":"ERROR","error":"image generation quota exceeded. Your quota will reset after 1h""",
            out _));
    }

    [Fact]
    public void Scan_MissingBrainDirectory_ReturnsNull()
    {
        var scanner = new NanoBananaCooldownScanner(Path.Combine(_tempDir, "does-not-exist"));
        Assert.Null(scanner.Scan(DateTimeOffset.Parse("2026-12-15T00:00:00Z")));
    }

    [Fact]
    public void Scan_SelectsNewestEventAndAutoHidesAfterReset()
    {
        var nowUtc = DateTimeOffset.Parse("2026-12-15T00:10:00Z");

        WriteTranscript("conv-older",
            [
                """{"status":"ERROR","error":"image generation quota exceeded: Your quota will reset after 1h.","created_at":"2026-12-14T23:30:00Z"}"""
            ],
            lastWriteUtc: nowUtc.AddMinutes(-30));

        WriteTranscript("conv-newer",
            [
                """{"status":"ERROR","error":"image generation quota exceeded: truncated json""",
                """{"status":"ERROR","error":"image generation quota exceeded: Your quota will reset after 2h15m10s.","created_at":"2026-12-14T23:55:00Z"}"""
            ],
            lastWriteUtc: nowUtc.AddMinutes(-5));

        var scanner = new NanoBananaCooldownScanner(_tempDir);

        var active = scanner.Scan(nowUtc);
        Assert.NotNull(active);
        Assert.Equal(DateTimeOffset.Parse("2026-12-14T23:55:00Z"), active.CreatedAtUtc);
        Assert.Equal(DateTimeOffset.Parse("2026-12-15T02:10:10Z"), active.ResetUtc);

        // At or after reset time, scanner automatically hides the cooldown (returns null).
        Assert.Null(scanner.Scan(DateTimeOffset.Parse("2026-12-15T02:10:10Z")));
        Assert.Null(scanner.Scan(DateTimeOffset.Parse("2026-12-15T02:15:00Z")));
    }

    [Fact]
    public void Scan_IgnoresTranscriptsOlderThanSixHours()
    {
        var nowUtc = DateTimeOffset.Parse("2026-12-15T00:10:00Z");

        WriteTranscript("conv-stale",
            [
                """{"status":"ERROR","error":"image generation quota exceeded: Your quota will reset after 4h.","created_at":"2026-12-14T23:50:00Z"}"""
            ],
            lastWriteUtc: nowUtc.AddHours(-7));

        var scanner = new NanoBananaCooldownScanner(_tempDir);
        Assert.Null(scanner.Scan(nowUtc));
    }

    [Fact]
    public void Scan_ReadsTranscriptHeldOpenForWrite()
    {
        var nowUtc = DateTimeOffset.Parse("2026-12-15T00:10:00Z");
        var path = GetTranscriptPath("conv-live");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        using (var writerStream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
        using (var writer = new StreamWriter(writerStream, Encoding.UTF8, leaveOpen: true))
        {
            writer.WriteLine(
                """{"status":"ERROR","error":"image generation quota exceeded: Your quota will reset after 30m.","created_at":"2026-12-15T00:00:00Z"}""");
            writer.Flush();

            var scanner = new NanoBananaCooldownScanner(_tempDir);
            var active = scanner.Scan(nowUtc);

            Assert.NotNull(active);
            Assert.Equal(DateTimeOffset.Parse("2026-12-15T00:30:00Z"), active.ResetUtc);
        }
    }

    [Fact]
    public void GetCooldownProgressFraction_ClampsAgainstFiveHourWindow()
    {
        var created = DateTimeOffset.Parse("2026-12-15T00:00:00Z");
        var reset = created.AddHours(5);
        var cooldown = new ImageQuotaCooldown(created, reset, TimeSpan.FromHours(5));

        Assert.Equal(0.0, cooldown.GetCooldownProgressFraction(created), 4);
        Assert.Equal(0.5, cooldown.GetCooldownProgressFraction(created.AddHours(2.5)), 4);
        Assert.Equal(1.0, cooldown.GetCooldownProgressFraction(reset), 4);
        Assert.Equal(1.0, cooldown.GetCooldownProgressFraction(reset.AddMinutes(10)), 4);
        Assert.Equal(0.0, cooldown.GetCooldownProgressFraction(created.AddHours(-1)), 4);
    }

    [Fact]
    public void PopupWindow_ShowsNanoBananaRowOnlyWhileActiveAndHidesAfterReset()
    {
        RunOnSta(() =>
        {
            var settings = new AppSettings { Language = AppLanguage.Pl };
            var popup = new PopupWindow(settings);
            try
            {
                var nowUtc = DateTimeOffset.UtcNow;
                var cooldown = new ImageQuotaCooldown(nowUtc.AddMinutes(-10), nowUtc.AddHours(2), TimeSpan.FromHours(2).Add(TimeSpan.FromMinutes(10)));
                var activeSnapshot = new QuotaSnapshot(nowUtc, null, null, null, null, 1000, true, null)
                {
                    ImageCooldown = cooldown
                };

                popup.UpdateView(activeSnapshot, [], settings, providers: new ProviderAvailability(true, false));
                Assert.True(popup.IsNanoBananaCooldownVisible);

                popup.RefreshBucketsDisplay(cooldown.ResetUtc.AddSeconds(1));
                Assert.False(popup.IsNanoBananaCooldownVisible);

                var cleanSnapshot = new QuotaSnapshot(nowUtc, null, null, null, null, 1000, true, null);
                popup.UpdateView(cleanSnapshot, [], settings, providers: new ProviderAvailability(true, false));
                Assert.False(popup.IsNanoBananaCooldownVisible);
            }
            finally
            {
                popup.Close();
            }
        });
    }

    private string GetTranscriptPath(string conversationId) =>
        Path.Combine(_tempDir, conversationId, ".system_generated", "logs", "transcript.jsonl");

    private void WriteTranscript(string conversationId, IEnumerable<string> lines, DateTimeOffset lastWriteUtc)
    {
        var path = GetTranscriptPath(conversationId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path, lines, Encoding.UTF8);
        File.SetLastWriteTimeUtc(path, lastWriteUtc.UtcDateTime);
    }

    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
        {
            throw new Exception("STA test failed.", failure);
        }
    }
}
