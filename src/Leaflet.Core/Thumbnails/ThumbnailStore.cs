using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Leaflet.Core.Thumbnails;

/// <summary>
/// The disk cache of thumbnail pictures, so that a folder seen before (on a slow network drive above all)
/// shows its thumbnails at once.
/// </summary>
/// <remarks>
/// One file per picture, named by the SHA-256 of its key (<see cref="CoverFinder.KeyOf"/>): "LFT1", the page
/// count of the book (int32, little endian), then the picture as JPEG. A file read is touched, and when the
/// folder grows past its limit the files touched longest ago are deleted. Every failure is swallowed: the
/// cache only saves time, and a picture it cannot give is made again.
/// </remarks>
public sealed class ThumbnailStore(string folder, long maxBytes = ThumbnailStore.DefaultMaxBytes)
{
    public const long DefaultMaxBytes = 500L * 1024 * 1024;

    private static readonly byte[] Magic = "LFT1"u8.ToArray();
    private const int HeaderSize = 8;

    /// <summary>Files written since the last pruning; the folder is pruned every so many writes.</summary>
    private int _writes;

    public string Folder { get; } = folder;

    /// <summary>The picture (JPEG) and page count kept for a key, or null.</summary>
    public (byte[] Jpeg, int PageCount)? TryRead(string key)
    {
        var path = PathOf(key);
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length <= HeaderSize || !bytes.AsSpan(0, 4).SequenceEqual(Magic)) return null;
            var pages = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4, 4));
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);  // still in use: pruned last
            return (bytes[HeaderSize..], pages);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Write(string key, byte[] jpeg, int pageCount)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            var bytes = new byte[HeaderSize + jpeg.Length];
            Magic.CopyTo(bytes, 0);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4, 4), pageCount);
            jpeg.CopyTo(bytes, HeaderSize);
            // Written whole under another name first, so that a reader never sees half a file.
            var path = PathOf(key);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }
        if (Interlocked.Increment(ref _writes) % 200 == 0) Prune();
    }

    /// <summary>Deletes the files touched longest ago until the folder is within its limit.</summary>
    public void Prune()
    {
        try
        {
            var files = new DirectoryInfo(Folder).EnumerateFiles().OrderByDescending(f => f.LastWriteTimeUtc).ToList();
            long total = 0;
            foreach (var file in files)
            {
                total += file.Length;
                if (total <= maxBytes) continue;
                try
                {
                    file.Delete();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // In use by a reader: deleted next time.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // No folder yet, or not readable: nothing to prune.
        }
    }

    private string PathOf(string key)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key.ToLowerInvariant()));
        return Path.Combine(Folder, Convert.ToHexStringLower(hash) + ".thumb");
    }
}
