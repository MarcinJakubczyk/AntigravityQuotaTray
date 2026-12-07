using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace AntigravityQuotaTray.Services;

/// <summary>
/// Reads the parent conversation ID from an Antigravity conversation SQLite database
/// (<c>conversations/&lt;id&gt;.db</c>, table <c>parent_references</c>) without native SQLite dependencies.
/// </summary>
internal static class AntigravityConversationDbReader
{
    private const int SqliteHeaderSize = 100;
    private const int WalHeaderSize = 32;
    private const int WalFrameHeaderSize = 24;
    private const byte TableInteriorPage = 0x05;
    private const byte TableLeafPage = 0x0D;
    private const uint WalMagicLittleEndian = 0x377F0682;
    private const uint WalMagicBigEndian = 0x377F0683;

    private static ReadOnlySpan<byte> SqliteMagic => "SQLite format 3\0"u8;

    internal static string? TryReadParentSessionId(string dbPath, string sessionId)
    {
        if (!File.Exists(dbPath))
        {
            return null;
        }

        try
        {
            using var dbStream = new FileStream(dbPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            if (dbStream.Length < SqliteHeaderSize)
            {
                return null;
            }

            Span<byte> header = stackalloc byte[SqliteHeaderSize];
            if (!ReadExact(dbStream, 0, header) || !header[..16].SequenceEqual(SqliteMagic))
            {
                return null;
            }

            var rawPageSize = BinaryPrimitives.ReadUInt16BigEndian(header.Slice(16, 2));
            var pageSize = rawPageSize == 1 ? 65536 : (int)rawPageSize;
            if (pageSize < 512 || pageSize > 65536 || (pageSize & (pageSize - 1)) != 0)
            {
                return null;
            }

            var walPages = ReadCommittedWalPages(dbPath + "-wal", pageSize);
            var rootPage = FindTableRootPage(dbStream, walPages, pageSize, "parent_references");
            if (rootPage <= 1)
            {
                return null;
            }

            return ReadParentIdFromTable(dbStream, walPages, pageSize, rootPage, sessionId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static string? TryParseParentCascadeId(ReadOnlySpan<byte> protobuf)
    {
        var offset = 0;
        while (offset < protobuf.Length)
        {
            if (!TryReadProtoVarint(protobuf, ref offset, out var tag))
            {
                return null;
            }

            var fieldNumber = tag >> 3;
            var wireType = (int)(tag & 0x7);
            switch (wireType)
            {
                case 0:
                    if (!TryReadProtoVarint(protobuf, ref offset, out _))
                    {
                        return null;
                    }
                    break;
                case 1:
                    if (offset + 8 > protobuf.Length)
                    {
                        return null;
                    }
                    offset += 8;
                    break;
                case 2:
                    if (!TryReadProtoVarint(protobuf, ref offset, out var length) ||
                        length > int.MaxValue ||
                        offset + (int)length > protobuf.Length)
                    {
                        return null;
                    }

                    var slice = protobuf.Slice(offset, (int)length);
                    offset += (int)length;
                    if (fieldNumber == 6 && slice.Length > 0)
                    {
                        var candidate = Encoding.UTF8.GetString(slice).Trim();
                        return candidate.Length > 0 ? candidate : null;
                    }
                    break;
                case 5:
                    if (offset + 4 > protobuf.Length)
                    {
                        return null;
                    }
                    offset += 4;
                    break;
                default:
                    return null;
            }
        }

        return null;
    }

    private static Dictionary<int, byte[]>? ReadCommittedWalPages(string walPath, int expectedPageSize)
    {
        if (!File.Exists(walPath))
        {
            return null;
        }

        try
        {
            using var wal = new FileStream(walPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            if (wal.Length < WalHeaderSize + WalFrameHeaderSize + expectedPageSize)
            {
                return null;
            }

            Span<byte> walHeader = stackalloc byte[WalHeaderSize];
            if (!ReadExact(wal, 0, walHeader))
            {
                return null;
            }

            var magic = BinaryPrimitives.ReadUInt32BigEndian(walHeader[..4]);
            if (magic is not (WalMagicLittleEndian or WalMagicBigEndian))
            {
                return null;
            }

            var walPageSize = BinaryPrimitives.ReadInt32BigEndian(walHeader.Slice(8, 4));
            if (walPageSize != expectedPageSize)
            {
                return null;
            }

            var salt1 = BinaryPrimitives.ReadUInt32BigEndian(walHeader.Slice(16, 4));
            var salt2 = BinaryPrimitives.ReadUInt32BigEndian(walHeader.Slice(20, 4));

            Dictionary<int, byte[]>? committed = null;
            var pending = new Dictionary<int, byte[]>();
            var frameSize = WalFrameHeaderSize + expectedPageSize;
            Span<byte> frameHeader = stackalloc byte[WalFrameHeaderSize];
            long pos = WalHeaderSize;

            while (pos + frameSize <= wal.Length)
            {
                if (!ReadExact(wal, pos, frameHeader))
                {
                    break;
                }

                var frameSalt1 = BinaryPrimitives.ReadUInt32BigEndian(frameHeader.Slice(8, 4));
                var frameSalt2 = BinaryPrimitives.ReadUInt32BigEndian(frameHeader.Slice(12, 4));
                if (frameSalt1 != salt1 || frameSalt2 != salt2)
                {
                    break;
                }

                var pageNumber = BinaryPrimitives.ReadInt32BigEndian(frameHeader[..4]);
                var dbSizeAfterCommit = BinaryPrimitives.ReadUInt32BigEndian(frameHeader.Slice(4, 4));
                if (pageNumber > 0)
                {
                    var pageBytes = new byte[expectedPageSize];
                    if (!ReadExact(wal, pos + WalFrameHeaderSize, pageBytes))
                    {
                        break;
                    }

                    pending[pageNumber] = pageBytes;
                }

                if (dbSizeAfterCommit != 0)
                {
                    committed ??= [];
                    foreach (var (pg, bytes) in pending)
                    {
                        committed[pg] = bytes;
                    }
                    pending.Clear();
                }

                pos += frameSize;
            }

            return committed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static int FindTableRootPage(FileStream dbStream, Dictionary<int, byte[]>? walPages,
        int pageSize, string tableName)
    {
        var visited = new HashSet<int>();
        var queue = new Queue<int>();
        queue.Enqueue(1);

        while (queue.Count > 0 && visited.Count < 32)
        {
            var pageNumber = queue.Dequeue();
            if (!visited.Add(pageNumber))
            {
                continue;
            }

            var page = ReadPage(dbStream, walPages, pageSize, pageNumber);
            if (page is null)
            {
                continue;
            }

            var headerOffset = pageNumber == 1 ? SqliteHeaderSize : 0;
            if (headerOffset + 8 > page.Length)
            {
                continue;
            }

            var pageType = page[headerOffset];
            var cellCount = BinaryPrimitives.ReadUInt16BigEndian(page.AsSpan(headerOffset + 3, 2));

            if (pageType == TableInteriorPage)
            {
                if (headerOffset + 12 > page.Length)
                {
                    continue;
                }

                var cellPtrBase = headerOffset + 12;
                for (var i = 0; i < cellCount && cellPtrBase + i * 2 + 2 <= page.Length; i++)
                {
                    var cellOffset = BinaryPrimitives.ReadUInt16BigEndian(page.AsSpan(cellPtrBase + i * 2, 2));
                    if (cellOffset + 4 <= page.Length)
                    {
                        var childPage = BinaryPrimitives.ReadInt32BigEndian(page.AsSpan(cellOffset, 4));
                        if (childPage > 0)
                        {
                            queue.Enqueue(childPage);
                        }
                    }
                }

                var rightMost = BinaryPrimitives.ReadInt32BigEndian(page.AsSpan(headerOffset + 8, 4));
                if (rightMost > 0)
                {
                    queue.Enqueue(rightMost);
                }
                continue;
            }

            if (pageType != TableLeafPage)
            {
                continue;
            }

            var leafPtrBase = headerOffset + 8;
            for (var i = 0; i < cellCount && leafPtrBase + i * 2 + 2 <= page.Length; i++)
            {
                var cellOffset = BinaryPrimitives.ReadUInt16BigEndian(page.AsSpan(leafPtrBase + i * 2, 2));
                if (!TryReadLeafCellPayload(page, cellOffset, out var payload))
                {
                    continue;
                }

                if (TryParseSqliteMasterRow(payload, out var type, out var name, out var rootPage) &&
                    string.Equals(type, "table", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(name, tableName, StringComparison.OrdinalIgnoreCase))
                {
                    return rootPage;
                }
            }
        }

        return -1;
    }

    private static string? ReadParentIdFromTable(FileStream dbStream, Dictionary<int, byte[]>? walPages,
        int pageSize, int rootPage, string sessionId)
    {
        var visited = new HashSet<int>();
        var queue = new Queue<int>();
        queue.Enqueue(rootPage);

        while (queue.Count > 0 && visited.Count < 16)
        {
            var pageNumber = queue.Dequeue();
            if (!visited.Add(pageNumber))
            {
                continue;
            }

            var page = ReadPage(dbStream, walPages, pageSize, pageNumber);
            if (page is null || page.Length < 12)
            {
                continue;
            }

            var pageType = page[0];
            var cellCount = BinaryPrimitives.ReadUInt16BigEndian(page.AsSpan(3, 2));

            if (pageType == TableInteriorPage)
            {
                for (var i = 0; i < cellCount && 12 + i * 2 + 2 <= page.Length; i++)
                {
                    var cellOffset = BinaryPrimitives.ReadUInt16BigEndian(page.AsSpan(12 + i * 2, 2));
                    if (cellOffset + 4 <= page.Length)
                    {
                        var childPage = BinaryPrimitives.ReadInt32BigEndian(page.AsSpan(cellOffset, 4));
                        if (childPage > 0)
                        {
                            queue.Enqueue(childPage);
                        }
                    }
                }

                var rightMost = BinaryPrimitives.ReadInt32BigEndian(page.AsSpan(8, 4));
                if (rightMost > 0)
                {
                    queue.Enqueue(rightMost);
                }
                continue;
            }

            if (pageType != TableLeafPage)
            {
                continue;
            }

            for (var i = 0; i < cellCount && 8 + i * 2 + 2 <= page.Length; i++)
            {
                var cellOffset = BinaryPrimitives.ReadUInt16BigEndian(page.AsSpan(8 + i * 2, 2));
                if (!TryReadLeafCellPayload(page, cellOffset, out var payload))
                {
                    continue;
                }

                if (TryReadColumnBlob(payload, columnIndex: 1, out var blob) &&
                    TryParseParentCascadeId(blob) is { } parentId &&
                    !string.Equals(parentId, sessionId, StringComparison.OrdinalIgnoreCase))
                {
                    return parentId;
                }
            }
        }

        return null;
    }

    private static byte[]? ReadPage(FileStream dbStream, Dictionary<int, byte[]>? walPages, int pageSize, int pageNumber)
    {
        if (pageNumber <= 0)
        {
            return null;
        }

        if (walPages is not null && walPages.TryGetValue(pageNumber, out var walPage))
        {
            return walPage;
        }

        var offset = (long)(pageNumber - 1) * pageSize;
        if (offset < 0 || offset + pageSize > dbStream.Length)
        {
            return null;
        }

        var buffer = new byte[pageSize];
        return ReadExact(dbStream, offset, buffer) ? buffer : null;
    }

    private static bool TryReadLeafCellPayload(byte[] page, int cellOffset, out ReadOnlySpan<byte> payload)
    {
        payload = default;
        if (cellOffset < 0 || cellOffset >= page.Length)
        {
            return false;
        }

        var pos = cellOffset;
        if (!TryReadSqliteVarint(page, ref pos, out var payloadSize) ||
            !TryReadSqliteVarint(page, ref pos, out _) ||
            payloadSize <= 0)
        {
            return false;
        }

        var available = page.Length - pos;
        var length = (int)Math.Min(payloadSize, available);
        if (length <= 0)
        {
            return false;
        }

        payload = page.AsSpan(pos, length);
        return true;
    }

    private static bool TryParseSqliteMasterRow(ReadOnlySpan<byte> payload,
        out string? type, out string? name, out int rootPage)
    {
        type = null;
        name = null;
        rootPage = -1;

        var pos = 0;
        if (!TryReadSqliteVarint(payload, ref pos, out var headerSize) ||
            headerSize <= 0 || headerSize > payload.Length)
        {
            return false;
        }

        Span<long> serialTypes = stackalloc long[5];
        var colCount = 0;
        var headerEnd = (int)headerSize;
        while (pos < headerEnd && colCount < serialTypes.Length)
        {
            if (!TryReadSqliteVarint(payload, ref pos, out var st))
            {
                return false;
            }
            serialTypes[colCount++] = st;
        }

        if (colCount < 4)
        {
            return false;
        }

        var dataPos = headerEnd;
        for (var col = 0; col < 4; col++)
        {
            var st = serialTypes[col];
            var size = SerialTypeSize(st);
            if (size < 0 || dataPos + size > payload.Length)
            {
                return false;
            }

            var slice = payload.Slice(dataPos, size);
            dataPos += size;

            switch (col)
            {
                case 0 when st >= 13 && (st & 1) == 1:
                    type = Encoding.UTF8.GetString(slice);
                    break;
                case 1 when st >= 13 && (st & 1) == 1:
                    name = Encoding.UTF8.GetString(slice);
                    break;
                case 3:
                    rootPage = (int)ReadSignedInt(st, slice);
                    break;
            }
        }

        return type is not null && name is not null && rootPage > 0;
    }

    private static bool TryReadColumnBlob(ReadOnlySpan<byte> payload, int columnIndex, out ReadOnlySpan<byte> blob)
    {
        blob = default;
        var pos = 0;
        if (!TryReadSqliteVarint(payload, ref pos, out var headerSize) ||
            headerSize <= 0 || headerSize > payload.Length)
        {
            return false;
        }

        var headerEnd = (int)headerSize;
        Span<long> serialTypes = stackalloc long[8];
        var colCount = 0;
        while (pos < headerEnd && colCount < serialTypes.Length)
        {
            if (!TryReadSqliteVarint(payload, ref pos, out var st))
            {
                return false;
            }
            serialTypes[colCount++] = st;
        }

        if (columnIndex >= colCount)
        {
            return false;
        }

        var dataPos = headerEnd;
        for (var col = 0; col <= columnIndex; col++)
        {
            var st = serialTypes[col];
            var size = SerialTypeSize(st);
            if (size < 0 || dataPos + size > payload.Length)
            {
                return false;
            }

            if (col == columnIndex)
            {
                if (st < 12 || (st & 1) != 0)
                {
                    return false;
                }

                blob = payload.Slice(dataPos, size);
                return true;
            }

            dataPos += size;
        }

        return false;
    }

    private static int SerialTypeSize(long serialType) => serialType switch
    {
        0 or 8 or 9 => 0,
        1 => 1,
        2 => 2,
        3 => 3,
        4 => 4,
        5 => 6,
        6 or 7 => 8,
        >= 12 when (serialType & 1) == 0 => (int)((serialType - 12) / 2),
        >= 13 when (serialType & 1) == 1 => (int)((serialType - 13) / 2),
        _ => -1
    };

    private static long ReadSignedInt(long serialType, ReadOnlySpan<byte> slice) => serialType switch
    {
        8 => 0,
        9 => 1,
        1 => (sbyte)slice[0],
        2 => BinaryPrimitives.ReadInt16BigEndian(slice),
        3 => (slice[0] & 0x80) != 0
            ? (long)(0xFF000000u | ((uint)slice[0] << 16) | ((uint)slice[1] << 8) | slice[2]) - 0x100000000L
            : ((long)slice[0] << 16) | ((long)slice[1] << 8) | slice[2],
        4 => BinaryPrimitives.ReadInt32BigEndian(slice),
        5 => ReadBigEndianSigned(slice),
        6 => BinaryPrimitives.ReadInt64BigEndian(slice),
        _ => -1
    };

    private static long ReadBigEndianSigned(ReadOnlySpan<byte> slice)
    {
        long value = (slice[0] & 0x80) != 0 ? -1 : 0;
        foreach (var b in slice)
        {
            value = (value << 8) | b;
        }
        return value;
    }

    private static bool TryReadSqliteVarint(ReadOnlySpan<byte> data, ref int offset, out long value)
    {
        value = 0;
        for (var i = 0; i < 9; i++)
        {
            if (offset >= data.Length)
            {
                return false;
            }

            var b = data[offset++];
            if (i == 8)
            {
                value = (value << 8) | b;
                return true;
            }

            value = (value << 7) | (uint)(b & 0x7F);
            if ((b & 0x80) == 0)
            {
                return true;
            }
        }

        return true;
    }

    private static bool TryReadProtoVarint(ReadOnlySpan<byte> data, ref int offset, out ulong value)
    {
        value = 0;
        var shift = 0;
        while (offset < data.Length && shift < 64)
        {
            var b = data[offset++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return true;
            }
            shift += 7;
        }

        return false;
    }

    private static bool ReadExact(FileStream stream, long offset, Span<byte> buffer)
    {
        stream.Seek(offset, SeekOrigin.Begin);
        var total = 0;
        while (total < buffer.Length)
        {
            var read = stream.Read(buffer[total..]);
            if (read == 0)
            {
                return false;
            }
            total += read;
        }
        return true;
    }
}
