using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using AntigravityQuotaTray.Models;

namespace AntigravityQuotaTray.Services;

public sealed class AgyQuotaFetcher
{
    private readonly int _timeoutSeconds;
    private readonly AppLogger? _logger;

    public AgyQuotaFetcher(int timeoutSeconds = 15, AppLogger? logger = null)
    {
        _timeoutSeconds = Math.Max(5, timeoutSeconds);
        _logger = logger;
    }

    public static string? ResolveAgyPath()
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var candidate = Path.Combine(dir, "agy.exe");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
                // Ignore invalid PATH entries
            }
        }

        var profileExe = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".gemini", "bin", "agy.exe");
        if (File.Exists(profileExe))
        {
            return profileExe;
        }

        return null;
    }

    public static bool IsInstalled() =>
        Directory.Exists(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity")) ||
        ResolveAgyPath() is not null;

    public static bool IsIdeRunning()
    {
        var processes = Process.GetProcessesByName("Antigravity");
        try
        {
            return processes.Length > 0;
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }
    }

    public static bool? ReadUseAiCreditsSetting()
    {
        try
        {
            var configPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".gemini", "config", "config.json");
            if (!File.Exists(configPath))
            {
                return null;
            }

            using var stream = File.OpenRead(configPath);
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.TryGetProperty("userSettings", out var userSettings) &&
                userSettings.TryGetProperty("useAiCredits", out var flag) &&
                (flag.ValueKind == JsonValueKind.True || flag.ValueKind == JsonValueKind.False))
            {
                return flag.GetBoolean();
            }
        }
        catch
        {
            // Best-effort read
        }

        return null;
    }

    public Task<QuotaSnapshot> FetchAsync(CancellationToken cancellationToken = default) =>
        FetchAsync(AppLanguage.En, cancellationToken);

    public async Task<QuotaSnapshot> FetchAsync(AppLanguage language, CancellationToken cancellationToken = default)
    {
        var strings = AppStrings.For(language);
        var useAiCredits = ReadUseAiCreditsSetting();
        var agyPath = ResolveAgyPath();
        if (string.IsNullOrEmpty(agyPath))
        {
            _logger?.Warn("agy.exe not found in PATH or ~/.gemini/bin.");
            return QuotaSnapshot.Failure(DateTimeOffset.UtcNow, strings.ErrAgyNotFound, useAiCredits);
        }

        using var pollCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        pollCts.CancelAfter(TimeSpan.FromSeconds(_timeoutSeconds));
        Task<string?>? creditsTask = null;
        try
        {
            var usageTask = RunAgyCommandAsync(agyPath, "/usage", pollCts.Token);
            creditsTask = ReadCreditsAsync(agyPath, pollCts.Token);
            var usageRes = await usageTask.ConfigureAwait(false);

            if (usageRes.ExitCode != 0 || string.IsNullOrWhiteSpace(usageRes.Stdout))
            {
                var err = !string.IsNullOrWhiteSpace(usageRes.Stderr)
                    ? usageRes.Stderr.Trim()
                    : string.Format(CultureInfo.InvariantCulture, strings.ErrUsageExitCodeFormat, usageRes.ExitCode);
                _logger?.Warn($"agy /usage failed (exit={usageRes.ExitCode}): {err}");
                return QuotaSnapshot.Failure(DateTimeOffset.UtcNow, err, useAiCredits);
            }

            var nowUtc = DateTimeOffset.UtcNow;
            var creditsStdout = await creditsTask.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return ParseResponses(usageRes.Stdout, creditsStdout, useAiCredits, nowUtc, language);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger?.Warn($"agy.exe timed out after {_timeoutSeconds}s.", ex);
            return QuotaSnapshot.Failure(DateTimeOffset.UtcNow, strings.ErrAgyTimeout, useAiCredits);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.Error("agy.exe execution failed.", ex);
            return QuotaSnapshot.Failure(
                DateTimeOffset.UtcNow,
                string.Format(CultureInfo.InvariantCulture, strings.ErrAgyExecutionFormat, ex.Message),
                useAiCredits);
        }
        finally
        {
            if (creditsTask is { IsCompleted: false })
            {
                await pollCts.CancelAsync().ConfigureAwait(false);
                await creditsTask.ConfigureAwait(false);
            }
        }
    }

    private async Task<string?> ReadCreditsAsync(string agyPath, CancellationToken cancellationToken)
    {
        try
        {
            var result = await RunAgyCommandAsync(agyPath, "/credits", cancellationToken).ConfigureAwait(false);
            if (result.ExitCode == 0)
            {
                return result.Stdout;
            }

            _logger?.Warn($"agy /credits returned exit={result.ExitCode}: {result.Stderr.Trim()}");
        }
        catch (Exception ex)
        {
            _logger?.Warn("Unable to refresh Antigravity credits.", ex);
        }

        return null;
    }

    public static QuotaSnapshot ParseResponses(
        string usageJson,
        string? creditsJson,
        bool? useAiCreditsEnabled,
        DateTimeOffset nowUtc,
        AppLanguage language = AppLanguage.En)
    {
        var strings = AppStrings.For(language);
        try
        {
            using var usageDoc = JsonDocument.Parse(usageJson);
            var root = usageDoc.RootElement;

            if (!root.TryGetProperty("command", out var cmd) ||
                !cmd.TryGetProperty("data", out var data) ||
                !data.TryGetProperty("groups", out var groups) ||
                groups.ValueKind != JsonValueKind.Array)
            {
                return QuotaSnapshot.Failure(nowUtc, strings.ErrUnexpectedUsageJson, useAiCreditsEnabled);
            }

            QuotaBucket? gemini5h = null;
            QuotaBucket? geminiWeekly = null;
            QuotaBucket? claude5h = null;
            QuotaBucket? claudeWeekly = null;

            foreach (var group in groups.EnumerateArray())
            {
                var groupName = group.TryGetProperty("name", out var gn) ? gn.GetString() ?? string.Empty : string.Empty;
                if (!group.TryGetProperty("buckets", out var buckets) || buckets.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                var isGemini = groupName.Contains("Gemini", StringComparison.OrdinalIgnoreCase);
                var isClaudeOrGpt = groupName.Contains("Claude", StringComparison.OrdinalIgnoreCase) ||
                                    groupName.Contains("GPT", StringComparison.OrdinalIgnoreCase);

                foreach (var bucket in buckets.EnumerateArray())
                {
                    var limitType = bucket.TryGetProperty("name", out var bn) ? bn.GetString() ?? string.Empty : string.Empty;
                    var window = bucket.TryGetProperty("window", out var bw) ? bw.GetString() ?? string.Empty : string.Empty;

                    double fraction = 0;
                    if (bucket.TryGetProperty("remaining_fraction", out var rf) && rf.TryGetDouble(out var parsedFraction))
                    {
                        fraction = Math.Clamp(parsedFraction, 0.0, 1.0);
                    }

                    var percent = Math.Clamp((int)Math.Round(fraction * 100.0, MidpointRounding.AwayFromZero), 0, 100);
                    var resetUtc = DateTimeOffset.MinValue;
                    if (bucket.TryGetProperty("reset_time", out var rt))
                    {
                        var resetStr = rt.GetString();
                        if (!string.IsNullOrWhiteSpace(resetStr))
                        {
                            DateTimeOffset.TryParse(
                                resetStr,
                                CultureInfo.InvariantCulture,
                                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                                out resetUtc);
                        }
                    }

                    var parsedBucket = new QuotaBucket(
                        groupName,
                        limitType,
                        window,
                        fraction,
                        percent,
                        QuotaSnapshot.StatusFromPercent(percent),
                        resetUtc);

                    if (isGemini)
                    {
                        if (window.Equals("5h", StringComparison.OrdinalIgnoreCase))
                        {
                            gemini5h = parsedBucket;
                        }
                        else if (window.Equals("weekly", StringComparison.OrdinalIgnoreCase))
                        {
                            geminiWeekly = parsedBucket;
                        }
                    }
                    else if (isClaudeOrGpt)
                    {
                        if (window.Equals("5h", StringComparison.OrdinalIgnoreCase))
                        {
                            claude5h = parsedBucket;
                        }
                        else if (window.Equals("weekly", StringComparison.OrdinalIgnoreCase))
                        {
                            claudeWeekly = parsedBucket;
                        }
                    }
                }
            }

            int? remainingCredits = ParseCreditsJson(creditsJson);

            return new QuotaSnapshot(
                nowUtc,
                gemini5h,
                geminiWeekly,
                claude5h,
                claudeWeekly,
                remainingCredits,
                useAiCreditsEnabled,
                null);
        }
        catch (JsonException ex)
        {
            return QuotaSnapshot.Failure(
                nowUtc,
                string.Format(CultureInfo.InvariantCulture, strings.ErrJsonParseFormat, ex.Message),
                useAiCreditsEnabled);
        }
        catch (Exception ex)
        {
            return QuotaSnapshot.Failure(
                nowUtc,
                string.Format(CultureInfo.InvariantCulture, strings.ErrDataAnalysisFormat, ex.Message),
                useAiCreditsEnabled);
        }
    }

    private static int? ParseCreditsJson(string? creditsJson)
    {
        if (string.IsNullOrWhiteSpace(creditsJson))
        {
            return null;
        }

        try
        {
            using var creditsDoc = JsonDocument.Parse(creditsJson);
            if (creditsDoc.RootElement.TryGetProperty("command", out var cmd) &&
                cmd.TryGetProperty("data", out var data) &&
                data.TryGetProperty("remaining_credits", out var rc) &&
                rc.TryGetInt32(out var credits))
            {
                return credits;
            }
        }
        catch
        {
            // Non-fatal
        }

        return null;
    }

    /// <summary>
    /// Runs a console command silently in the background without creating a visible window.
    /// </summary>
    public static async Task<(int ExitCode, string Stdout, string Stderr)> RunProcessAsync(
        string fileName,
        string arguments,
        string? workingDirectory,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var workDir = string.IsNullOrWhiteSpace(workingDirectory)
            ? Path.GetTempPath()
            : workingDirectory;

        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            WorkingDirectory = workDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        using var process = new Process { StartInfo = psi };
        process.Start();
        process.StandardInput.Close();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            return (process.ExitCode, stdout, stderr);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Ignore kill errors
            }

            _ = stdoutTask.ContinueWith(task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted);
            _ = stderrTask.ContinueWith(task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted);
            throw;
        }
    }

    private Task<(int ExitCode, string Stdout, string Stderr)> RunAgyCommandAsync(
        string agyPath,
        string slashCommand,
        CancellationToken cancellationToken)
    {
        var arguments = $"-p \"{slashCommand}\" --output-format json --print-timeout {_timeoutSeconds}s";
        return RunProcessAsync(
            agyPath,
            arguments,
            Path.GetTempPath(),
            TimeSpan.FromSeconds(_timeoutSeconds + 5),
            cancellationToken);
    }
}
