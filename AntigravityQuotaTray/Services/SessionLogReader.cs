using System.Buffers;
using System.Globalization;
using System.IO;
using System.Text.Json;
using AntigravityQuotaTray.Models;

namespace AntigravityQuotaTray.Services;

internal static class SessionLogReader
{
    internal const FileShare Sharing = FileShare.ReadWrite | FileShare.Delete;
    internal static readonly EnumerationOptions Recursive = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    internal static JsonElement Property(this JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) ? value : default;

    internal static string? Text(this JsonElement obj, string name) =>
        obj.Property(name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    internal static long? Count(this JsonElement obj, string name) =>
        obj.Property(name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var number) && number >= 0
            ? Math.Min(number, int.MaxValue)
            : null;

    internal static DateTimeOffset? Timestamp(this JsonElement obj, string name) =>
        DateTimeOffset.TryParse(obj.Text(name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
            ? time.ToUniversalTime() : null;

    internal static string? Content(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Object => value.Text("text") ?? value.Text("content") ?? value.Text("message"),
        JsonValueKind.Array => string.Join("\n", value.EnumerateArray().Select(Content).OfType<string>()),
        _ => null
    };

    internal static IReadOnlyList<SessionTelemetryLog> Read(
        Func<FileInfo[]> discover, Dictionary<string, Cursor> cursors,
        Func<FileInfo, Cursor, SessionTelemetryLog?> project, Action<JsonElement, SessionLogBuilder, DateTimeOffset> parse)
    {
        lock (cursors)
        {
            FileInfo[] files;
            try
            {
                files = discover();
            }
            catch (IOException) { return []; }
            catch (UnauthorizedAccessException) { return []; }

            var paths = files.Select(file => file.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var path in cursors.Keys.Where(path => !paths.Contains(path)).ToArray())
            {
                cursors.Remove(path);
            }

            var sessions = new List<SessionTelemetryLog>();
            foreach (var file in files)
            {
                try
                {
                    if (!cursors.TryGetValue(file.FullName, out var cursor))
                    {
                        cursors[file.FullName] = cursor = new Cursor();
                    }

                    if (file.Exists)
                    {
                        cursor.Read(file, parse);
                    }
                    else if (cursor.LastByteOffset > 0)
                    {
                        cursors[file.FullName] = cursor = new Cursor();
                    }

                    if (project(file, cursor) is { } session)
                    {
                        sessions.Add(session);
                    }
                }
                catch (IOException) { /* The producer may be rotating the file. */ }
                catch (UnauthorizedAccessException) { /* Continue with other sessions. */ }
            }

            return sessions.AsReadOnly();
        }
    }

    internal sealed class Cursor
    {
        private DateTime _creationUtc;
        private DateTime _writeUtc;
        private long _length = -1;
        private byte[] _boundary = [];
        internal SessionLogBuilder Builder { get; private set; } = new();
        internal long LastByteOffset { get; private set; }
        internal (long Length, DateTime Written, long Offset)? RecoveryVersion { get; set; }
        internal SessionTelemetryLog? Snapshot { get; set; }

        internal void Read(FileInfo file, Action<JsonElement, SessionLogBuilder, DateTimeOffset> parse)
        {
            var creation = file.CreationTimeUtc;
            var write = file.LastWriteTimeUtc;
            // On Windows, directory metadata can lag behind a writer that keeps the file open.
            using var stream = file.Open(FileMode.Open, FileAccess.Read, Sharing);
            var length = stream.Length;
            if (_length == length && _writeUtc == write && _creationUtc == creation)
            {
                return;
            }

            if (_creationUtc != creation || length < LastByteOffset || !HasSameBoundary(stream))
            {
                Builder = new SessionLogBuilder();
                RecoveryVersion = null;
                Snapshot = null;
                LastByteOffset = 0;
                _boundary = [];
            }

            _creationUtc = creation;
            stream.Position = LastByteOffset;
            var remaining = length - LastByteOffset;
            var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            using var line = new MemoryStream();
            try
            {
                while (remaining > 0)
                {
                    var count = stream.Read(buffer, 0, (int)Math.Min(remaining, buffer.Length));
                    if (count == 0)
                    {
                        break;
                    }

                    remaining -= count;
                    var fragment = buffer.AsMemory(0, count);
                    int newline;
                    while ((newline = fragment.Span.IndexOf((byte)'\n')) >= 0)
                    {
                        if (line.Length == 0)
                        {
                            Parse(fragment[..newline], parse, write);
                            LastByteOffset += newline + 1;
                        }
                        else
                        {
                            line.Write(fragment.Span[..newline]);
                            Parse(line.GetBuffer().AsMemory(0, (int)line.Length), parse, write);
                            LastByteOffset += line.Length + 1;
                            line.SetLength(0);
                        }

                        fragment = fragment[(newline + 1)..];
                    }

                    line.Write(fragment.Span);
                }

                if (line.Length > 0 && Parse(line.GetBuffer().AsMemory(0, (int)line.Length), parse, write))
                {
                    LastByteOffset += line.Length;
                }

                _boundary = ReadBoundary(stream);
                _length = remaining == 0 ? length : -1;
                _writeUtc = write;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
        }

        private bool HasSameBoundary(FileStream stream) =>
            _boundary.AsSpan().SequenceEqual(ReadBoundary(stream));

        private byte[] ReadBoundary(FileStream stream)
        {
            var size = (int)Math.Min(64, LastByteOffset);
            var bytes = new byte[size];
            stream.Position = LastByteOffset - size;
            stream.ReadExactly(bytes);
            return bytes;
        }

        private bool Parse(ReadOnlyMemory<byte> line, Action<JsonElement, SessionLogBuilder, DateTimeOffset> parse,
            DateTimeOffset fileWriteUtc)
        {
            if (LastByteOffset == 0 && line.Span.StartsWith("\uFEFF"u8))
            {
                line = line[3..];
            }

            try
            {
                using var json = JsonDocument.Parse(line);
                parse(json.RootElement, Builder, fileWriteUtc);
                Snapshot = null;
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }
    }
}
