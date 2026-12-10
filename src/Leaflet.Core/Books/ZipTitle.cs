using System.Buffers.Binary;
using System.Text;
using Leaflet.Core.Thumbnails;

namespace Leaflet.Core.Books;

/// <summary>
/// Puts a title image ("_title" plus the picture's extension) at the top of a ZIP archive, where it becomes the
/// first page and so the archive's thumbnail.
/// </summary>
/// <remarks>
/// The archive is not rewritten: the new entry (stored, not compressed) goes where the central directory was,
/// and the central directory follows it with one record more. The entries already there keep every byte, names
/// in Shift_JIS included. A title image already at the top is dropped from the directory (its bytes stay, unused).
/// If writing fails, the old central directory is put back. ZIP64, split and self-extracting archives are refused.
/// </remarks>
public static class ZipTitle
{
    private const uint LocalHeaderSignature = 0x04034b50;
    private const uint CentralHeaderSignature = 0x02014b50;
    private const uint EndSignature = 0x06054b50;
    private const uint Zip64LocatorSignature = 0x07064b50;
    private const int EndSize = 22;
    private const int CentralHeaderSize = 46;
    private const int LocalHeaderSize = 30;

    /// <summary>Whether <paramref name="path"/> is an archive a title image can be put into (a ZIP file).</summary>
    public static bool CanWrite(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            Span<byte> head = stackalloc byte[4];
            return stream.Read(head) == 4 && BinaryPrimitives.ReadUInt32LittleEndian(head) == LocalHeaderSignature;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Writes the title image into the archive and returns the entry's name ("_title.jpg").</summary>
    /// <exception cref="NotSupportedException">Not a ZIP archive this can write into.</exception>
    public static string Write(string path, string extension, byte[] bytes)
    {
        var name = TitleImage.Name + extension.ToLowerInvariant();
        var nameBytes = Encoding.ASCII.GetBytes(name);
        if (Encoding.ASCII.GetString(nameBytes) != name) throw new NotSupportedException("この拡張子の名前は書庫に書けません。");

        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var length = stream.Length;
        var tailStart = Math.Max(0, length - EndSize - ushort.MaxValue);
        var tail = ReadAt(stream, tailStart, (int)(length - tailStart));
        var end = FindEnd(tail) ?? throw new NotSupportedException("ZIP 形式の書庫ではありません。");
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

        var oldTail = ReadAt(stream, directoryOffset, (int)(length - directoryOffset));
        var kept = new MemoryStream();
        var count = 0;
        var directory = oldTail.AsSpan(0, (int)directorySize);
        for (var at = 0; at < directory.Length;)
        {
            if (directory.Length - at < CentralHeaderSize || BinaryPrimitives.ReadUInt32LittleEndian(directory[at..]) != CentralHeaderSignature)
            {
                throw new NotSupportedException("ZIP 書庫の目録を読めません。");
            }
            var size = CentralHeaderSize + BinaryPrimitives.ReadUInt16LittleEndian(directory[(at + 28)..])
                + BinaryPrimitives.ReadUInt16LittleEndian(directory[(at + 30)..]) + BinaryPrimitives.ReadUInt16LittleEndian(directory[(at + 32)..]);
            if (at + size > directory.Length) throw new NotSupportedException("ZIP 書庫の目録を読めません。");
            var entryName = Encoding.Latin1.GetString(directory.Slice(at + CentralHeaderSize, BinaryPrimitives.ReadUInt16LittleEndian(directory[(at + 28)..])));
            if (!IsTopTitle(entryName))
            {
                kept.Write(directory.Slice(at, size));
                count++;
            }
            at += size;
        }
        if (count + 1 >= ushort.MaxValue || directoryOffset + (long)LocalHeaderSize + nameBytes.Length + bytes.Length + kept.Length + CentralHeaderSize + nameBytes.Length >= uint.MaxValue)
        {
            throw new NotSupportedException("書庫が大きすぎて書けません。");
        }

        var crc = Crc32(bytes);
        var (time, date) = DosTime(DateTime.Now);
        var output = new MemoryStream();
        // The new entry, where the central directory began.
        WriteUInt32(output, LocalHeaderSignature);
        WriteUInt16(output, 10);  // version needed: 1.0, stored
        WriteUInt16(output, 0);  // flags
        WriteUInt16(output, 0);  // stored
        WriteUInt16(output, time);
        WriteUInt16(output, date);
        WriteUInt32(output, crc);
        WriteUInt32(output, (uint)bytes.Length);
        WriteUInt32(output, (uint)bytes.Length);
        WriteUInt16(output, (ushort)nameBytes.Length);
        WriteUInt16(output, 0);
        output.Write(nameBytes);
        output.Write(bytes);
        // The central directory: the records kept, and the new entry's.
        var newDirectoryOffset = directoryOffset + output.Length;
        kept.Position = 0;
        kept.CopyTo(output);
        WriteUInt32(output, CentralHeaderSignature);
        WriteUInt16(output, 20);  // made by: MS-DOS, 2.0
        WriteUInt16(output, 10);
        WriteUInt16(output, 0);
        WriteUInt16(output, 0);
        WriteUInt16(output, time);
        WriteUInt16(output, date);
        WriteUInt32(output, crc);
        WriteUInt32(output, (uint)bytes.Length);
        WriteUInt32(output, (uint)bytes.Length);
        WriteUInt16(output, (ushort)nameBytes.Length);
        WriteUInt16(output, 0);  // extra
        WriteUInt16(output, 0);  // comment
        WriteUInt16(output, 0);  // disk
        WriteUInt16(output, 0);  // internal attributes
        WriteUInt32(output, 0x20);  // external attributes: archive
        WriteUInt32(output, directoryOffset);
        output.Write(nameBytes);
        var newDirectorySize = directoryOffset + output.Length - newDirectoryOffset;
        // The end record, with the archive's comment.
        WriteUInt32(output, EndSignature);
        WriteUInt16(output, 0);
        WriteUInt16(output, 0);
        WriteUInt16(output, (ushort)(count + 1));
        WriteUInt16(output, (ushort)(count + 1));
        WriteUInt32(output, (uint)newDirectorySize);
        WriteUInt32(output, (uint)newDirectoryOffset);
        WriteUInt16(output, commentLength);
        output.Write(record.Slice(EndSize, commentLength));

        try
        {
            stream.Position = directoryOffset;
            output.Position = 0;
            output.CopyTo(stream);
            stream.SetLength(stream.Position);
            stream.Flush(flushToDisk: true);
        }
        catch
        {
            // Put the old directory back: the archive is as it was.
            try
            {
                stream.Position = directoryOffset;
                stream.Write(oldTail);
                stream.SetLength(length);
                stream.Flush(flushToDisk: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Nothing more can be done; the first error is the one to tell.
            }
            throw;
        }
        return name;
    }

    /// <summary>A title image at the top of an archive (not in a folder inside it).</summary>
    public static bool IsTopTitle(string entryName) => entryName.IndexOfAny(['/', '\\']) < 0 && CoverFinder.IsTitle(entryName);

    internal static int? FindEnd(byte[] tail)
    {
        for (var i = tail.Length - EndSize; i >= 0; i--)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i)) == EndSignature
                && i + EndSize + BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(i + 20)) == tail.Length)
            {
                return i;
            }
        }
        return null;
    }

    private static byte[] ReadAt(FileStream stream, long offset, int count)
    {
        var buffer = new byte[count];
        stream.Position = offset;
        stream.ReadExactly(buffer);
        return buffer;
    }

    private static (ushort Time, ushort Date) DosTime(DateTime t)
    {
        if (t.Year < 1980) t = new DateTime(1980, 1, 1);
        return ((ushort)((t.Hour << 11) | (t.Minute << 5) | (t.Second / 2)), (ushort)(((t.Year - 1980) << 9) | (t.Month << 5) | t.Day));
    }

    private static void WriteUInt16(Stream s, ushort value)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(b, value);
        s.Write(b);
    }

    private static void WriteUInt32(Stream s, uint value)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, value);
        s.Write(b);
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
    {
        var c = (uint)n;
        for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    private static uint Crc32(byte[] data)
    {
        var crc = 0xFFFFFFFF;
        foreach (var b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFF;
    }
}
