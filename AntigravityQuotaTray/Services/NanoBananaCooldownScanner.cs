using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AntigravityQuotaTray.Models;

namespace AntigravityQuotaTray.Services;

public sealed partial class NanoBananaCooldownScanner
{
    public static readonly TimeSpan MaxTranscriptAge = TimeSpan.FromHours(6);
    private const string QuotaExceededMarker = "image generation quota exceeded";

    private readonly string _brainDirectory;
    private readonly AppLogger? _logger;

    public NanoBananaCooldownScanner(string? brainDirectory = null, AppLogger? logger = null)
    {
        _brainDirectory = string.IsNullOrWhiteSpace(brainDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".gemini", "antigravity", "brain")
            : Path.GetFullPath(brainDirectory);
        _logger = logger;
    }

    public string BrainDirectory => _brainDirectory;

    public ImageQuotaCooldown? Scan(DateTimeOffset? nowUtc = null)
    {
        var now = (nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
        if (!Directory.Exists(_brainDirectory))
        {
            return null;
        }

        ImageQuotaCooldown? latest = null;
        var options = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        try
        {
            var cutoffUtc = now - MaxTranscriptAge;
            foreach (var sessionDir in Directory.EnumerateDirectories(_brainDirectory, "*", options))
            {
                var transcriptPath = Path.Combine(sessionDir, ".system_generated", "logs", "transcript.jsonl");
                FileInfo fileInfo;
                try
                {
                    fileInfo = new FileInfo(transcriptPath);
                    if (!fileInfo.Exists || fileInfo.LastWriteTimeUtc < cutoffUtc.UtcDateTime)
                    {
                        continue;
                    }
                }
                catch
                {
                    continue;
                }

                var candidate = ScanTranscriptFile(fileInfo.FullName);
                if (candidate is not null && IsNewer(candidate, latest))
                {
                    latest = candidate;
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.Warn("Failed to scan Antigravity transcripts for image quota cooldown.", ex);
        }

        return latest is not null && latest.IsActive(now) ? latest : null;
    }

    public static ImageQuotaCooldown? ScanTranscriptFile(string path)
    {
        ImageQuotaCooldown? latest = null;
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

            while (reader.ReadLine() is { } line)
            {
                if (!line.Contains(QuotaExceededMarker, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (TryParseTranscriptLine(line, out var cooldown) &&
                    cooldown is not null &&
                    IsNewer(cooldown, latest))
                {
                    latest = cooldown;
                }
            }
        }
        catch
        {
            // Ignore unreadable, locked, or concurrently deleted files
        }

        return latest;
    }

    public static bool TryParseTranscriptLine(string line, out ImageQuotaCooldown? cooldown)
    {
        cooldown = null;
        if (string.IsNullOrWhiteSpace(line) ||
            !line.Contains(QuotaExceededMarker, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!root.TryGetProperty("status", out var statusEl) ||
                statusEl.ValueKind != JsonValueKind.String ||
                !string.Equals(statusEl.GetString(), "ERROR", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!root.TryGetProperty("error", out var errorEl) ||
                errorEl.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var errorText = errorEl.GetString();
            if (string.IsNullOrWhiteSpace(errorText) ||
                !errorText.Contains(QuotaExceededMarker, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!root.TryGetProperty("created_at", out var createdAtEl) ||
                createdAtEl.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var createdAtText = createdAtEl.GetString();
            if (string.IsNullOrWhiteSpace(createdAtText) ||
                !DateTimeOffset.TryParse(
                    createdAtText,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var createdAtUtc))
            {
                return false;
            }

            if (!TryParseResetDuration(errorText, out var duration))
            {
                return false;
            }

            var resetUtc = createdAtUtc + duration;
            cooldown = new ImageQuotaCooldown(createdAtUtc, resetUtc, duration);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static bool TryParseResetDuration(string text, out TimeSpan duration)
    {
        duration = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var match = ResetAfterRegex().Match(text);
        if (!match.Success)
        {
            return false;
        }

        var hasHours = match.Groups["h"].Success;
        var hasMinutes = match.Groups["m"].Success;
        var hasSeconds = match.Groups["s"].Success;
        if (!hasHours && !hasMinutes && !hasSeconds)
        {
            return false;
        }

        if (!TryParseGroupInt(match.Groups["h"], out var hours) ||
            !TryParseGroupInt(match.Groups["m"], out var minutes) ||
            !TryParseGroupInt(match.Groups["s"], out var seconds))
        {
            return false;
        }

        try
        {
            var computed = TimeSpan.FromHours(hours) + TimeSpan.FromMinutes(minutes) + TimeSpan.FromSeconds(seconds);
            if (computed <= TimeSpan.Zero)
            {
                return false;
            }

            duration = computed;
            return true;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private static bool TryParseGroupInt(Group group, out int value)
    {
        if (!group.Success)
        {
            value = 0;
            return true;
        }

        return int.TryParse(group.Value, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static bool IsNewer(ImageQuotaCooldown candidate, ImageQuotaCooldown? current)
    {
        if (current is null)
        {
            return true;
        }

        if (candidate.CreatedAtUtc != current.CreatedAtUtc)
        {
            return candidate.CreatedAtUtc > current.CreatedAtUtc;
        }

        return candidate.ResetUtc > current.ResetUtc;
    }

    [GeneratedRegex(@"Your quota will reset after\s+(?:(?<h>\d+)h)?(?:(?<m>\d+)m)?(?:(?<s>\d+)s)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ResetAfterRegex();
}
