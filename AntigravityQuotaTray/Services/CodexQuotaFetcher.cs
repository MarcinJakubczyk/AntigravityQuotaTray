using System.Buffers;
using System.Globalization;
using System.IO;
using System.Text.Json;
using AntigravityQuotaTray.Models;

namespace AntigravityQuotaTray.Services;

public sealed record CodexQuotaReading(DateTimeOffset TimestampUtc, QuotaBucket? FiveHour, QuotaBucket? Weekly)
{
    internal CodexQuotaReading AtTime(DateTimeOffset nowUtc) => this with
    {
        FiveHour = QuotaBucket.AfterCodexReset(FiveHour, nowUtc),
        Weekly = QuotaBucket.AfterCodexReset(Weekly, nowUtc)
    };
}

public sealed record CodexQuotaResult(CodexQuotaReading? Quota, IReadOnlyList<ModelUsageEvent> ModelEvents)
{
    internal CodexQuotaReading? ObservedQuota { get; init; } = Quota;
}

public sealed class CodexQuotaFetcher
{
    private static readonly EnumerationOptions SessionFiles = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    private readonly string _codexDirectory;
    private readonly object _gate = new();
    private readonly Dictionary<string, Session> _sessions = new(StringComparer.OrdinalIgnoreCase);

    public CodexQuotaFetcher(string? codexDirectory = null)
    {
        _codexDirectory = ResolveHome(codexDirectory);
    }

    internal static string ResolveHome(string? codexDirectory = null)
    {
        var configuredHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        return Path.GetFullPath(codexDirectory ?? (string.IsNullOrWhiteSpace(configuredHome)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex")
            : configuredHome));
    }

    public bool IsInstalled => Directory.Exists(_codexDirectory);

    public CodexQuotaResult Read(DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var cutoff = now.AddDays(-7);
        lock (_gate)
        {
            var files = new[] { "sessions", "archived_sessions" }
                .Select(name => new DirectoryInfo(Path.Combine(_codexDirectory, name)))
                .Where(directory => directory.Exists)
                .SelectMany(directory => directory.EnumerateFiles("rollout-*.jsonl", SessionFiles))
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .ThenBy(file => file.FullName, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var paths = files.Select(file => file.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var path in _sessions.Keys.Where(path => !paths.Contains(path)).ToArray())
            {
                _sessions.Remove(path);
            }

            CodexQuotaReading? latest = null;
            var events = new List<ModelUsageEvent>();
            foreach (var file in files)
            {
                _sessions.TryGetValue(file.FullName, out var session);
                try
                {
                    if (session is null || session.CreationUtc != file.CreationTimeUtc ||
                        file.Length < Math.Max(session.Length, session.Offset) ||
                        (file.Length == session.Length && session.LastWriteUtc != file.LastWriteTimeUtc))
                    {
                        var replacement = new Session(file.CreationTimeUtc);
                        ReadSession(file, replacement, cutoff);
                        session = _sessions[file.FullName] = replacement;
                    }
                    else if (session.Length != file.Length || session.LastWriteUtc != file.LastWriteTimeUtc)
                    {
                        ReadSession(file, session, cutoff);
                    }
                }
                catch (IOException)
                {
                    // A rollout may rotate between directory enumeration and opening the file.
                }
                catch (UnauthorizedAccessException)
                {
                    // An unreadable rollout should not prevent reading the other sessions.
                }

                if (session?.Quota is { } quota && (latest is null || quota.TimestampUtc > latest.TimestampUtc))
                {
                    latest = quota;
                }

                if (session is { Events.Count: > 0 })
                {
                    session.Events.RemoveAll(e => e.TimestampUtc < cutoff);
                    events.AddRange(session.Events.Where(e => e.TimestampUtc <= now));
                }
            }

            return new CodexQuotaResult(latest?.AtTime(nowUtc ?? DateTimeOffset.UtcNow),
                events.OrderBy(e => e.TimestampUtc).ToArray()) { ObservedQuota = latest };
        }
    }

    private static void ReadSession(FileInfo file, Session session, DateTimeOffset cutoff)
    {
        using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        stream.Position = session.Offset;
        // Read through the observed length so a busy writer cannot prolong a refresh indefinitely.
        var unread = file.Length - session.Offset;
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        using var line = new MemoryStream();
        try
        {
            while (unread > 0)
            {
                var count = stream.Read(buffer, 0, (int)Math.Min(unread, buffer.Length));
                if (count == 0)
                {
                    break;
                }

                unread -= count;
                var remaining = buffer.AsSpan(0, count);
                int newline;
                while ((newline = remaining.IndexOf((byte)'\n')) >= 0)
                {
                    var fragment = remaining[..newline];
                    if (line.Length > 0)
                    {
                        line.Write(fragment);
                        ParseLine(line.GetBuffer().AsMemory(0, (int)line.Length), session, cutoff);
                        session.Offset += line.Length + 1;
                        line.SetLength(0);
                    }
                    else
                    {
                        ParseLine(buffer.AsMemory(count - remaining.Length, newline), session, cutoff);
                        session.Offset += newline + 1;
                    }

                    remaining = remaining[(newline + 1)..];
                }

                line.Write(remaining);
            }

            // A complete record is usable even if the writer has not appended a final newline.
            if (line.Length > 0 && ParseLine(line.GetBuffer().AsMemory(0, (int)line.Length), session, cutoff))
            {
                session.Offset += line.Length;
            }

            if (unread == 0)
            {
                session.Length = file.Length;
                session.LastWriteUtc = file.LastWriteTimeUtc;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static bool ParseLine(ReadOnlyMemory<byte> line, Session session, DateTimeOffset cutoff)
    {
        var span = line.Span;
        if (span.IndexOf("\"token_count\""u8) < 0 && span.IndexOf("\"turn_context\""u8) < 0)
        {
            return false;
        }

        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
        {
            line = line[3..];
        }

        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            var payload = Property(root, "payload");
            var type = Text(root, "type");
            if (type == "turn_context")
            {
                session.CurrentModel = Text(payload, "model");
                return true;
            }

            var time = Property(root, "timestamp");
            if (type != "event_msg" || Text(payload, "type") != "token_count" ||
                time.ValueKind != JsonValueKind.String || !time.TryGetDateTimeOffset(out var timestamp))
            {
                return true;
            }

            if ((session.Quota is null || timestamp >= session.Quota.TimestampUtc) &&
                ReadQuota(payload, timestamp) is { } quota)
            {
                session.Quota = quota;
            }

            var info = Property(payload, "info");
            var total = NonnegativeInteger(Property(info, "total_token_usage"), "total_tokens");
            var repeated = total.HasValue && total == session.LastTotal;
            session.LastTotal = total ?? session.LastTotal;
            var model = Text(payload, "model") ?? session.CurrentModel;
            if (timestamp < cutoff || repeated || string.IsNullOrWhiteSpace(model))
            {
                return true;
            }

            var usage = Property(info, "last_token_usage");
            var input = NonnegativeInteger(usage, "input_tokens") ?? 0;
            var cached = NonnegativeInteger(usage, "cached_input_tokens") ?? 0;
            var output = NonnegativeInteger(usage, "output_tokens") ?? 0;
            var weight = Math.Max(0, input - cached) + cached * 0.1 + output;
            if (weight > 0 || (usage.ValueKind != JsonValueKind.Object && Text(payload, "model") is not null))
            {
                var display = model.Trim();
                var shortLabel = display.StartsWith("gpt-", StringComparison.OrdinalIgnoreCase) ? display[4..] : display;
                session.Events.Add(new ModelUsageEvent(timestamp, display, $"codex:{display.ToLowerInvariant()}",
                    display, shortLabel, Math.Max(1, weight), input, cached, output));
            }

            return true;
        }
        catch (JsonException)
        {
            // Leave an incomplete final record available for the next read.
            return false;
        }
    }

    internal static CodexQuotaReading? ReadQuota(JsonElement payload, DateTimeOffset timestamp)
    {
        var limits = Property(payload, "rate_limits");
        var id = Text(limits, "limit_id");
        if (!string.IsNullOrEmpty(id) && !id.Equals("codex", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var primary = ReadBucket(Property(limits, "primary"), 300);
        var secondary = ReadBucket(Property(limits, "secondary"), 10080);
        var fiveHour = primary?.Window == "5h" ? primary : secondary?.Window == "5h" ? secondary : null;
        var weekly = secondary?.Window == "weekly" ? secondary : primary?.Window == "weekly" ? primary : null;
        return fiveHour is null && weekly is null ? null : new CodexQuotaReading(timestamp, fiveHour, weekly);
    }

    private static QuotaBucket? ReadBucket(JsonElement value, int fallbackMinutes)
    {
        var used = Property(value, "used_percent");
        if (used.ValueKind != JsonValueKind.Number || !used.TryGetDouble(out var percent) || !double.IsFinite(percent))
        {
            return null;
        }

        var window = (NonnegativeInteger(value, "window_minutes") ?? fallbackMinutes) switch
        {
            300 => "5h",
            10080 => "weekly",
            _ => null
        };
        if (window is null)
        {
            return null;
        }

        var resetsAt = Property(value, "resets_at");
        var reset = DateTimeOffset.UnixEpoch;
        if (resetsAt.ValueKind == JsonValueKind.Number && resetsAt.TryGetInt64(out var seconds) &&
            seconds is > 0 and <= 253402300799)
        {
            reset = DateTimeOffset.FromUnixTimeSeconds(seconds);
        }
        else if (resetsAt.ValueKind == JsonValueKind.String &&
                 DateTimeOffset.TryParse(resetsAt.GetString(), CultureInfo.InvariantCulture,
                     DateTimeStyles.AssumeUniversal, out var legacyReset))
        {
            reset = legacyReset.ToUniversalTime();
        }

        var remaining = 100 - Math.Clamp(percent, 0, 100);
        var rounded = (int)Math.Round(remaining, MidpointRounding.AwayFromZero);
        return new QuotaBucket("OpenAI Codex", "subscription", window, remaining / 100, rounded,
            QuotaSnapshot.StatusFromPercent(rounded), reset);
    }

    private static JsonElement Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    private static string? Text(JsonElement element, string name)
    {
        var value = Property(element, name);
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static long? NonnegativeInteger(JsonElement element, string name)
    {
        var value = Property(element, name);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) && number >= 0
            ? number
            : null;
    }

    private sealed class Session(DateTime creationUtc)
    {
        public DateTime CreationUtc { get; } = creationUtc;
        public DateTime LastWriteUtc { get; set; }
        public long Length { get; set; }
        public long Offset { get; set; }
        public CodexQuotaReading? Quota { get; set; }
        public string? CurrentModel { get; set; }
        public long? LastTotal { get; set; }
        public List<ModelUsageEvent> Events { get; } = [];
    }
}
