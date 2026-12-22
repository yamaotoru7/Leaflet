using System.Buffers.Binary;
using System.Text;

namespace Leaflet.Core.Books;

/// <summary>Removes or renames pages (entries) in a ZIP archive.</summary>
/// <remarks>
/// A copy of the archive is written without them, or with the new name: the other entries are copied byte for byte
/// (compressed data, names in Shift_JIS and all), only their offsets change. The archive itself is not touched, so the caller decides what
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
    /// <param name="progress">Told how far the copy is, from 0 to 1, at each percent.</param>
    /// <exception cref="NotSupportedException">Not a ZIP archive this can write.</exception>
    public static int WriteWithout(string path, IReadOnlyCollection<string> names, string output, Action<double>? progress = null)
    {
        var doomed = names.ToHashSet(StringComparer.Ordinal);
        var removed = 0;
        Rewrite(path, output, name =>
        {
            if (!doomed.Contains(name)) return name;
            removed++;
            return null;
        }, progress);
        return removed;
    }

    /// <summary>
    /// Writes to <paramref name="output"/> a copy of the archive at <paramref name="path"/> with the entry
    /// <paramref name="name"/> ("a\b.jpg") called <paramref name="newFileName"/>, in the same folder of the archive.
    /// Returns the entry's new name ("a\c.jpg"). Only the name changes: the data is copied as it is.
    /// </summary>
    /// <param name="progress">Told how far the copy is, from 0 to 1, at each percent.</param>
    /// <exception cref="NotSupportedException">Not a ZIP archive this can write.</exception>
    /// <exception cref="InvalidOperationException">No such entry, or another entry has the new name.</exception>
    public static string WriteRenamed(string path, string name, string newFileName, string output, Action<double>? progress = null)
    {
        if (newFileName.Length == 0 || newFileName.IndexOfAny(['/', '\\']) >= 0) throw new ArgumentException("名前にフォルダーは入れられません。", nameof(newFileName));
        var folder = name.LastIndexOf('\\') is var i and >= 0 ? name[..(i + 1)] : "";
        var newName = folder + newFileName;
        var found = false;
        Rewrite(path, output, entry =>
        {
            if (entry == name)
            {
                found = true;
                return newName;
            }
            if (string.Equals(entry.TrimEnd('\\'), newName, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"書庫に同じ名前のファイルがあります: {newFileName}");
            }
            return entry;
        }, progress);
        if (!found) throw new InvalidOperationException($"書庫に {name} がありません。");
        return newName;
    }

    /// <summary>
    /// Copies the archive to <paramref name="output"/>, asking <paramref name="change"/> for each entry (by its name
    /// as <see cref="ArchiveBook"/> gives it) what it is called now: the same name to keep it as it is, another
    /// name to rename it, null to leave it out. If it throws, the output is deleted.
    /// </summary>
    private static void Rewrite(string path, string output, Func<string, string?> change, Action<double>? progress)
    {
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
        // Each entry kept: its central record, as it is or with the new name.
        var kept = new List<(byte[] Central, uint Offset, uint CompressedSize, ushort Flags, Renamed? Renamed)>();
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
            var rawName = DecodeName(flags, span.Slice(at + CentralHeaderSize, nameLength), span.Slice(at + CentralHeaderSize + nameLength, extraLength));
            var name = rawName.Replace('/', '\\').TrimStart('\\');
            var offset = BinaryPrimitives.ReadUInt32LittleEndian(span[(at + 42)..]);
            var compressedSize = BinaryPrimitives.ReadUInt32LittleEndian(span[(at + 20)..]);
            var central = directory.AsSpan(at, size).ToArray();
            at += size;
            if (change(name) is not { } newName) continue;
            if (newName == name)
            {
                kept.Add((central, offset, compressedSize, flags, null));
                continue;
            }
            // The new name in the old one's style: its separators, and Shift_JIS unless it was UTF-8 or cannot be.
            var separator = rawName.Contains('/') || !rawName.Contains('\\') ? '/' : '\\';
            var fullName = newName.Replace('\\', separator);
            var utf8 = (flags & 0x800) != 0 || !FitsShiftJis(fullName);
            var nameBytes = utf8 ? Encoding.UTF8.GetBytes(fullName) : Encoding.GetEncoding(932).GetBytes(fullName);
            if (nameBytes.Length > ushort.MaxValue) throw new NotSupportedException("名前が長すぎます。");
            var renamed = new Renamed(nameBytes, (ushort)(utf8 ? flags | 0x800 : flags));
            var extra = WithoutUnicodePath(central.AsSpan(CentralHeaderSize + nameLength, extraLength));
            var comment = central.AsSpan(CentralHeaderSize + nameLength + extraLength);
            var changed = new byte[CentralHeaderSize + nameBytes.Length + extra.Length + comment.Length];
            central.AsSpan(0, CentralHeaderSize).CopyTo(changed);
            BinaryPrimitives.WriteUInt16LittleEndian(changed.AsSpan(8), renamed.Flags);
            BinaryPrimitives.WriteUInt16LittleEndian(changed.AsSpan(28), (ushort)nameBytes.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(changed.AsSpan(30), (ushort)extra.Length);
            nameBytes.CopyTo(changed.AsSpan(CentralHeaderSize));
            extra.CopyTo(changed.AsSpan(CentralHeaderSize + nameBytes.Length));
            comment.CopyTo(changed.AsSpan(CentralHeaderSize + nameBytes.Length + extra.Length));
            kept.Add((changed, offset, compressedSize, flags, renamed));
        }

        var target = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (target)
            {
                // The entries in the order they are stored; where each goes now.
                var moved = new Dictionary<uint, uint>();
                // The entries are copied in the order they are stored: where the source is read tells how far it is.
                var percent = -1;
                void Copied()
                {
                    var now = (int)(source.Position * 100 / Math.Max(directoryOffset, 1));
                    if (now == percent) return;
                    percent = now;
                    progress?.Invoke(now / 100.0);
                }
                foreach (var entry in kept.OrderBy(e => e.Offset))
                {
                    if (moved.ContainsKey(entry.Offset)) continue;
                    var header = ReadAt(source, entry.Offset, LocalHeaderSize);
                    if (BinaryPrimitives.ReadUInt32LittleEndian(header) != LocalHeaderSignature) throw new NotSupportedException("ZIP 書庫の中身を読めません。");
                    var localNameLength = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(26));
                    var localExtraLength = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(28));
                    var dataLength = (long)entry.CompressedSize;
                    if ((entry.Flags & 0x08) != 0)
                    {
                        // A data descriptor follows the data: crc and sizes, with or without its signature.
                        var start = entry.Offset + LocalHeaderSize + localNameLength + localExtraLength + dataLength;
                        var signed = start + 4 <= directoryOffset
                            && BinaryPrimitives.ReadUInt32LittleEndian(ReadAt(source, start, 4)) == DataDescriptorSignature;
                        dataLength += signed ? 16 : 12;
                    }
                    if (entry.Offset + LocalHeaderSize + localNameLength + localExtraLength + dataLength > directoryOffset)
                    {
                        throw new NotSupportedException("ZIP 書庫の中身を読めません。");
                    }
                    moved[entry.Offset] = (uint)target.Position;
                    if (entry.Renamed is { } renamed)
                    {
                        // The local header again with the new name, and without the old name in Unicode.
                        var extra = WithoutUnicodePath(ReadAt(source, entry.Offset + LocalHeaderSize + localNameLength, localExtraLength));
                        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6), renamed.Flags);
                        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(26), (ushort)renamed.Name.Length);
                        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(28), (ushort)extra.Length);
                        target.Write(header);
                        target.Write(renamed.Name);
                        target.Write(extra);
                        source.Position = entry.Offset + LocalHeaderSize + localNameLength + localExtraLength;
                        CopyBytes(source, target, dataLength, Copied);
                    }
                    else
                    {
                        source.Position = entry.Offset;
                        CopyBytes(source, target, LocalHeaderSize + localNameLength + localExtraLength + dataLength, Copied);
                    }
                    if (target.Position >= uint.MaxValue) throw new NotSupportedException("書庫が大きすぎて書けません。");
                }
                // The central directory in its old order with the new offsets, then the end record with the comment.
                var newDirectoryOffset = (uint)target.Position;
                long newDirectorySize = 0;
                foreach (var entry in kept)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(entry.Central.AsSpan(42), moved[entry.Offset]);
                    target.Write(entry.Central);
                    newDirectorySize += entry.Central.Length;
                }
                if (newDirectoryOffset + newDirectorySize >= uint.MaxValue) throw new NotSupportedException("書庫が大きすぎて書けません。");
                var endRecord = record[..(EndSize + commentLength)].ToArray();
                BinaryPrimitives.WriteUInt16LittleEndian(endRecord.AsSpan(8), (ushort)kept.Count);
                BinaryPrimitives.WriteUInt16LittleEndian(endRecord.AsSpan(10), (ushort)kept.Count);
                BinaryPrimitives.WriteUInt32LittleEndian(endRecord.AsSpan(12), (uint)newDirectorySize);
                BinaryPrimitives.WriteUInt32LittleEndian(endRecord.AsSpan(16), newDirectoryOffset);
                target.Write(endRecord);
                target.Flush(flushToDisk: true);
            }
        }
        catch
        {
            try
            {
                File.Delete(output);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A stray copy; the first error is the one to tell.
            }
            throw;
        }
    }

    /// <summary>An entry's new name, as stored, and its flags (with the UTF-8 flag when the name is UTF-8).</summary>
    private sealed record Renamed(byte[] Name, ushort Flags);

    private static bool FitsShiftJis(string name)
    {
        var encoding = Encoding.GetEncoding(932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        try
        {
            return encoding.GetString(encoding.GetBytes(name)) == name;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    /// <summary>The extra fields without the Info-ZIP Unicode path (0x7075), which holds the old name.</summary>
    private static byte[] WithoutUnicodePath(ReadOnlySpan<byte> extra)
    {
        var result = new MemoryStream();
        var i = 0;
        while (i + 4 <= extra.Length)
        {
            var id = BinaryPrimitives.ReadUInt16LittleEndian(extra[i..]);
            var size = BinaryPrimitives.ReadUInt16LittleEndian(extra[(i + 2)..]);
            if (i + 4 + size > extra.Length) break;
            if (id != 0x7075) result.Write(extra.Slice(i, 4 + size));
            i += 4 + size;
        }
        if (i < extra.Length) result.Write(extra[i..]);  // what cannot be read as fields stays as it was
        return result.ToArray();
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

    private static void CopyBytes(Stream from, Stream to, long count, Action copied)
    {
        var buffer = new byte[81920];
        while (count > 0)
        {
            var read = from.Read(buffer, 0, (int)Math.Min(buffer.Length, count));
            if (read == 0) throw new EndOfStreamException();
            to.Write(buffer, 0, read);
            count -= read;
            copied();
        }
    }
}
