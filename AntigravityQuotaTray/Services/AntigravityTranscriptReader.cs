using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using AntigravityQuotaTray.Models;

namespace AntigravityQuotaTray.Services;

public sealed partial class AntigravityTranscriptReader(string? antigravityDirectory = null) : ISessionTelemetrySource
{
    // Antigravity flushes chunks/transcript_full a few milliseconds after transcript.jsonl for the same turn.
    private static readonly TimeSpan IdleStreamFlushGrace = TimeSpan.FromSeconds(2);
    private readonly Dictionary<string, SessionLogReader.Cursor> _cursors = new(StringComparer.OrdinalIgnoreCase);

    public AiProvider Provider => AiProvider.Antigravity;
    public string WatchRoot { get; } = Path.GetFullPath(antigravityDirectory ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity"));

    public IReadOnlyList<SessionTelemetryLog> ReadSessions() =>
        SessionLogReader.Read(FindTranscripts, _cursors, Project, Parse);

    private FileInfo[] FindTranscripts()
    {
        var brain = new DirectoryInfo(Path.Combine(WatchRoot, "brain"));
        if (!brain.Exists)
        {
            return [];
        }

        var options = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };
        return brain.EnumerateDirectories("*", options)
            .Select(session => new FileInfo(Path.Combine(session.FullName, ".system_generated", "logs", "transcript.jsonl")))
            .ToArray();
    }

    private SessionTelemetryLog? Project(FileInfo file, SessionLogReader.Cursor cursor)
    {
        var logs = file.Directory!;
        var id = logs.Parent!.Parent!.Name;
        if (cursor.Snapshot?.LastByteOffset != cursor.LastByteOffset)
        {
            cursor.Snapshot = cursor.Builder.Snapshot(Provider, id, cursor.LastByteOffset);
        }

        var session = cursor.Snapshot;
        var streamActivity = StreamActivity(Path.Combine(logs.FullName, "chunks", "transcript_full"));
        if (!file.Exists && streamActivity == default)
        {
            return null;
        }

        if (streamActivity > session.LastActivityUtc &&
            (session.RunState != SessionRunState.Idle || !file.Exists ||
             streamActivity - file.LastWriteTimeUtc > IdleStreamFlushGrace))
        {
            session = session with
            {
                LastActivityUtc = streamActivity,
                RunState = session.RunState == SessionRunState.Idle ? SessionRunState.Thinking : session.RunState
            };
        }

        var annotation = Path.Combine(WatchRoot, "annotations", id + ".pbtxt");
        var (title, archived) = ReadAnnotation(annotation);
        return title is null && !archived
            ? session
            : session with { Title = title ?? session.Title, IsArchived = archived };
    }

    private static DateTimeOffset StreamActivity(string path)
    {
        var file = new FileInfo(path);
        if (file.Exists && file.Length > 0)
        {
            return file.LastWriteTimeUtc;
        }

        var directory = new DirectoryInfo(path);
        return directory.Exists
            ? directory.EnumerateFiles("*", SessionLogReader.Recursive).Where(item => item.Length > 0)
                .Select(item => (DateTimeOffset)item.LastWriteTimeUtc).DefaultIfEmpty().Max()
            : default;
    }

    private static void Parse(JsonElement record, SessionLogBuilder log, DateTimeOffset fileWriteUtc)
    {
        var timestamp = record.Timestamp("created_at") ?? record.Timestamp("timestamp") ?? fileWriteUtc;
        var type = record.Text("type");
        switch (type)
        {
            case "USER_INPUT":
                var prompt = SessionLogReader.Content(record.Property("content")) ?? record.Text("text") ?? "";
                log.ChangeModel(record.Text("model"));
                log.Effort = record.Text("reasoning_effort") ?? record.Text("effort") ?? log.Effort;
                const string start = "<USER_REQUEST>";
                const string end = "</USER_REQUEST>";
                var startIndex = prompt.IndexOf(start, StringComparison.OrdinalIgnoreCase);
                if (startIndex >= 0)
                {
                    var contentStart = startIndex + start.Length;
                    var endIndex = prompt.IndexOf(end, contentStart, StringComparison.OrdinalIgnoreCase);
                    if (endIndex >= 0)
                    {
                        prompt = prompt[contentStart..endIndex].Trim();
                    }
                }

                log.StartPrompt(prompt, timestamp);
                if (prompt.Trim().Equals("/compact", StringComparison.OrdinalIgnoreCase))
                {
                    log.Compact(timestamp);
                }
                break;
            case "GENERIC":
                log.Think(timestamp);
                log.RecordCommand(timestamp, Command(record));
                if (record.Text("subtype") is "compact" or "context_compacted")
                {
                    log.Compact(timestamp);
                }
                break;
            case "PLANNER_RESPONSE":
                log.ChangeModel(record.Text("model"));
                log.Effort = record.Text("reasoning_effort") ?? record.Text("effort") ?? log.Effort;
                var usage = new SessionTokenUsage(record.Count("input_tokens") ?? 0, record.Count("cache_read_tokens") ?? 0,
                    record.Count("output_tokens") ?? 0, record.Count("thinking_tokens") ?? 0);
                var calls = record.Property("tool_calls");
                var tools = new List<string>();
                if (calls.ValueKind == JsonValueKind.Array)
                {
                    foreach (var call in calls.EnumerateArray())
                    {
                        var function = call.Property("function");
                        tools.Add(call.Text("name") ?? call.Text("tool_name") ?? function.Text("name") ??
                            SessionLogReader.Content(call) ?? "tool");
                        log.RecordCommand(timestamp, Command(call) ?? Command(function));
                    }
                }
                log.AddTurn(timestamp, usage, tools.AsReadOnly(), hasThinking: !string.IsNullOrWhiteSpace(record.Text("thinking")));
                if (tools.Count > 0)
                {
                    log.RunTools(timestamp);
                }
                else
                {
                    log.Complete(timestamp);
                }
                break;
        }
    }

    private static string? Command(JsonElement value) => value.Text("command") ?? value.Text("command_line") ??
        value.Text("CommandLine") ?? SessionToolCommand.Read(value.Property("arguments")) ??
        SessionToolCommand.Read(value.Property("input")) ?? SessionToolCommand.Read(value.Property("args")) ??
        SessionToolCommand.Read(value.Property("parameters"));

    private static (string? Title, bool Archived) ReadAnnotation(string path)
    {
        if (!File.Exists(path))
        {
            return default;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, SessionLogReader.Sharing);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var tokens = AnnotationTokens().Matches(reader.ReadToEnd()).Where(match => !match.Groups["comment"].Success).ToArray();
            string? title = null;
            var archived = false;
            var depth = 0;
            for (var i = 0; i < tokens.Length; i++)
            {
                var field = tokens[i].Value;
                if (field is "{" or "<" or "[")
                    depth++;
                else if (field is "}" or ">" or "]")
                    depth--;

                if (i + 2 >= tokens.Length || tokens[i + 1].Value != ":")
                    continue;

                if (depth == 0 && field == "archived")
                    archived = tokens[i + 2].Value == "true";

                if (title is not null || field != "title" || !tokens[i + 2].Groups["quoted"].Success)
                {
                    continue;
                }

                using var bytes = new MemoryStream();
                for (var j = i + 2; j < tokens.Length && tokens[j].Groups["quoted"].Success; j++)
                {
                    DecodeQuoted(tokens[j].Value, bytes);
                }

                title = SessionLogBuilder.CleanTitle(Encoding.UTF8.GetString(bytes.GetBuffer(), 0, (int)bytes.Length));
            }

            return (title, archived);
        }
        catch (IOException) { return default; }
        catch (UnauthorizedAccessException) { return default; }
    }

    private static void DecodeQuoted(string token, Stream output)
    {
        var text = new StringBuilder();
        var ceiling = token.Length - 1;
        for (var i = 1; i < ceiling; i++)
        {
            var ch = token[i];
            if (ch != '\\' || i + 1 >= ceiling)
            {
                text.Append(ch);
                continue;
            }

            var escape = token[++i];
            if (escape is >= '0' and <= '7' || escape is 'x' or 'X')
            {
                var octal = escape is >= '0' and <= '7';
                var start = octal ? i : i + 1;
                var length = 0;
                var value = 0;
                while (start + length < ceiling && length < (octal ? 3 : 2))
                {
                    var digit = Hex(token[start + length]);
                    if (digit < 0 || (octal && digit >= 8))
                    {
                        break;
                    }

                    value = value * (octal ? 8 : 16) + digit;
                    length++;
                }

                if (length > 0)
                {
                    FlushText(text, output);
                    output.WriteByte((byte)value);
                    i = start + length - 1;
                    continue;
                }
            }

            var unicodeDigits = escape == 'u' ? 4 : escape == 'U' ? 8 : 0;
            if (unicodeDigits > 0 && i + unicodeDigits < ceiling &&
                int.TryParse(token.AsSpan(i + 1, unicodeDigits), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var scalar))
            {
                if (escape == 'u')
                {
                    text.Append((char)scalar);
                    i += unicodeDigits;
                    continue;
                }

                if (Rune.TryCreate(scalar, out var rune))
                {
                    text.Append(rune.ToString());
                    i += unicodeDigits;
                    continue;
                }
            }

            text.Append(escape switch
            {
                'a' => '\a', 'b' => '\b', 'f' => '\f', 'n' => '\n',
                'r' => '\r', 't' => '\t', 'v' => '\v', _ => escape
            });
        }

        FlushText(text, output);
    }

    private static void FlushText(StringBuilder text, Stream output)
    {
        if (text.Length > 0)
        {
            output.Write(Encoding.UTF8.GetBytes(text.ToString()));
            text.Clear();
        }
    }

    private static int Hex(char character) =>
        character switch
        {
            >= '0' and <= '9' => character - '0',
            >= 'a' and <= 'f' => character - 'a' + 10,
            >= 'A' and <= 'F' => character - 'A' + 10,
            _ => -1
        };

    [GeneratedRegex("""(?<comment>\#[^\r\n]*|//[^\r\n]*)|(?<quoted>"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*')|[A-Za-z_][A-Za-z_0-9]*|[^\s]""",
        RegexOptions.CultureInvariant)]
    private static partial Regex AnnotationTokens();
}
