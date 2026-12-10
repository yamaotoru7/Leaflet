using System.Buffers.Binary;
using System.Text;

namespace Leaflet.Core.Books;

/// <summary>Removes pages (entries) from a ZIP archive.</summary>
/// <remarks>
/// A copy of the archive is written without them: the entries kept are copied byte for byte (compressed data, names
/// in Shift_JIS and all), only their offsets change. The archive itself is not touched, so the caller decides what
/// to do with it (put it in the recycle bin and the copy in its place). ZIP64, split and self-extracting archives
/// are refused, as by <see cref="ZipTitle"/>.
/// </remarks>
public static class ZipPages
{
    private const uint LocalHeaderSignature = 0x04034b50;
    private const uint CentralHeaderSignature = 0x02014b50;
    private const uint DataDescriptorSignature = 0x08074b50;
    private const uint Zip64LocatorSignature = 0x07064b50;
    private const int EndSize = 22;
    private const int CentralHeaderSize = 46;
    private const int LocalHeaderSize = 30;

    static ZipPages()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    /// <summary>
    /// Writes to <paramref name="output"/> a copy of the archive at <paramref name="path"/> without the entries named
    /// (as <see cref="ArchiveBook"/> names its pages: "a\b.jpg"). Returns how many entries were left out.
    /// </summary>
    /// <exception cref="NotSupportedException">Not a ZIP archive this can write.</exception>
    public static int WriteWithout(string path, IReadOnlyCollection<string> names, string output)
    {
        var doomed = names.ToHashSet(StringComparer.Ordinal);
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var length = source.Length;
        var tailStart = Math.Max(0, length - EndSize - ushort.MaxValue);
        var tail = ReadAt(source, tailStart, (int)(length - tailStart));
        var end = ZipTitle.FindEnd(tail) ?? throw new NotSupportedException("ZIP 形式の書庫ではありません。");
        var record = tail.AsSpan(end);
        var entries = BinaryPrimitives.ReadUInt16LittleEndian(record[10..]);
        var directorySize = BinaryPrimitives.ReadUInt32LittleEndian(record[12..]);
        var directoryOffset = BinaryPrimitives.ReadUInt32LittleEndian(record[16..]);
        var commentLength = BinaryPrimitives.ReadUInt16LittleEndian(record[20..]);
        var endOffset = tailStart + end;
        if (BinaryPrimitives.ReadUInt16LittleEndian(record[4..]) != 0 || BinaryPrimitives.ReadUInt16LittleEndian(record[6..]) != 0
            || entries == ushort.MaxValue || directorySize == uint.MaxValue || directoryOffset == uint.MaxValue
            || (end >= 20 && BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(end - 20)) == Zip64LocatorSignature))
        {
            throw new NotSupportedException("分割や ZIP64 の書庫には書けません。");
        }
        if ((long)directoryOffset + directorySize != endOffset || endOffset + EndSize + commentLength != length)
        {
            throw new NotSupportedException("この ZIP 書庫の形には書けません（自己解凍形式など）。");
        }

        var directory = ReadAt(source, directoryOffset, (int)directorySize);
        var kept = new List<(int At, int Size, uint Offset, uint CompressedSize, ushort Flags)>();
        var removed = 0;
        for (var at = 0; at < directory.Length;)
        {
            var span = directory.AsSpan();
            if (directory.Length - at < CentralHeaderSize || BinaryPrimitives.ReadUInt32LittleEndian(span[at..]) != CentralHeaderSignature)
            {
                throw new NotSupportedException("ZIP 書庫の目録を読めません。");
            }
            var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(span[(at + 28)..]);
            var extraLength = BinaryPrimitives.ReadUInt16LittleEndian(span[(at + 30)..]);
            var size = CentralHeaderSize + nameLength + extraLength + BinaryPrimitives.ReadUInt16LittleEndian(span[(at + 32)..]);
            if (at + size > directory.Length) throw new NotSupportedException("ZIP 書庫の目録を読めません。");
            var flags = BinaryPrimitives.ReadUInt16LittleEndian(span[(at + 8)..]);
            var name = DecodeName(flags, span.Slice(at + CentralHeaderSize, nameLength), span.Slice(at + CentralHeaderSize + nameLength, extraLength));
            if (doomed.Contains(name.Replace('/', '\\').TrimStart('\\')))
            {
                removed++;
            }
            else
            {
                kept.Add((at, size, BinaryPrimitives.ReadUInt32LittleEndian(span[(at + 42)..]),
                    BinaryPrimitives.ReadUInt32LittleEndian(span[(at + 20)..]), flags));
            }
            at += size;
        }

        using var target = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        // The entries in the order they are stored; where each goes now.
        var moved = new Dictionary<uint, uint>();
        foreach (var entry in kept.OrderBy(e => e.Offset))
        {
            if (moved.ContainsKey(entry.Offset)) continue;
            var header = ReadAt(source, entry.Offset, LocalHeaderSize);
            if (BinaryPrimitives.ReadUInt32LittleEndian(header) != LocalHeaderSignature) throw new NotSupportedException("ZIP 書庫の中身を読めません。");
            var entryLength = (long)LocalHeaderSize + BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(26))
                + BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(28)) + entry.CompressedSize;
            if ((entry.Flags & 0x08) != 0)
            {
                // A data descriptor follows the data: crc and sizes, with or without its signature.
                var start = entry.Offset + entryLength;
                var signed = start + 4 <= directoryOffset
                    && BinaryPrimitives.ReadUInt32LittleEndian(ReadAt(source, start, 4)) == DataDescriptorSignature;
                entryLength += signed ? 16 : 12;
            }
            if (entry.Offset + entryLength > directoryOffset) throw new NotSupportedException("ZIP 書庫の中身を読めません。");
            if (target.Position + entryLength >= uint.MaxValue) throw new NotSupportedException("書庫が大きすぎて書けません。");
            moved[entry.Offset] = (uint)target.Position;
            source.Position = entry.Offset;
            CopyBytes(source, target, entryLength);
        }
        // The central directory in its old order with the new offsets, then the end record with the comment.
        var newDirectoryOffset = (uint)target.Position;
        long newDirectorySize = 0;
        foreach (var entry in kept)
        {
            var central = directory.AsSpan(entry.At, entry.Size).ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(central.AsSpan(42), moved[entry.Offset]);
            target.Write(central);
            newDirectorySize += central.Length;
        }
        var endRecord = record[..(EndSize + commentLength)].ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(endRecord.AsSpan(8), (ushort)kept.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(endRecord.AsSpan(10), (ushort)kept.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(endRecord.AsSpan(12), (uint)newDirectorySize);
        BinaryPrimitives.WriteUInt32LittleEndian(endRecord.AsSpan(16), newDirectoryOffset);
        target.Write(endRecord);
        target.Flush(flushToDisk: true);
        return removed;
    }

    /// <summary>
    /// An entry's name as SharpCompress reads it in <see cref="ArchiveBook"/>: UTF-8 when the flag says so, else the
    /// Info-ZIP Unicode path (extra field 0x7075) when there is one, else Shift_JIS.
    /// </summary>
    private static string DecodeName(ushort flags, ReadOnlySpan<byte> name, ReadOnlySpan<byte> extra)
    {
        if ((flags & 0x800) != 0) return Encoding.UTF8.GetString(name);
        for (var i = 0; i + 4 <= extra.Length;)
        {
            var id = BinaryPrimitives.ReadUInt16LittleEndian(extra[i..]);
            var size = BinaryPrimitives.ReadUInt16LittleEndian(extra[(i + 2)..]);
            if (i + 4 + size > extra.Length) break;
            if (id == 0x7075 && size > 5) return Encoding.UTF8.GetString(extra.Slice(i + 9, size - 5));
            i += 4 + size;
        }
        return Encoding.GetEncoding(932).GetString(name);
    }

    private static byte[] ReadAt(FileStream stream, long offset, int count)
    {
        var buffer = new byte[count];
        stream.Position = offset;
        stream.ReadExactly(buffer);
        return buffer;
    }

    private static void CopyBytes(Stream from, Stream to, long count)
    {
        var buffer = new byte[81920];
        while (count > 0)
        {
            var read = from.Read(buffer, 0, (int)Math.Min(buffer.Length, count));
            if (read == 0) throw new EndOfStreamException();
            to.Write(buffer, 0, read);
            count -= read;
        }
    }
}
