using System.Security.Cryptography;
using System.Text;

namespace Leaflet.Core.Search;

/// <summary>
/// Keeps folder indexes on disk, so that a search under a folder searched before (on a slow network drive
/// above all) answers at once, even after the app restarts.
/// </summary>
/// <remarks>
/// One file per indexed folder, named by the SHA-256 of its path: "LFX1", the folder, when it was read, then
/// the entries with paths relative to the folder. Only the most recently used <c>maxFiles</c> are kept.
/// Every failure is swallowed: a missing or broken file only means the folder is read again.
/// </remarks>
public sealed class FolderIndexStore(string folder, int maxFiles = FolderIndexStore.DefaultMaxFiles)
{
    public const int DefaultMaxFiles = 30;

    private const string Magic = "LFX1";

    public string Folder { get; } = folder;

    /// <summary>The index kept for <paramref name="root"/> exactly, or null.</summary>
    public FolderIndex? TryRead(string root)
    {
        var path = PathOf(root);
        try
        {
            using (var reader = new BinaryReader(File.OpenRead(path), Encoding.UTF8))
            {
                if (reader.ReadString() != Magic) return null;
                var stored = reader.ReadString();
                if (!string.Equals(stored.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return null;
                var walked = new DateTime(reader.ReadInt64(), DateTimeKind.Utc);
                var count = reader.ReadInt32();
                var entries = new List<IndexEntry>(count);
                for (var i = 0; i < count; i++)
                {
                    var relative = reader.ReadString();
                    var isFolder = reader.ReadBoolean();
                    var ticks = reader.ReadInt64();
                    var length = reader.ReadInt64();
                    entries.Add(new IndexEntry(Path.Join(stored.TrimEnd('\\'), relative), isFolder, ticks, length));
                }
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow);  // still in use: pruned last
                return new FolderIndex(stored, entries, walked);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EndOfStreamException
                                       or FormatException or ArgumentException)
        {
            return null;
        }
    }

    public void Write(FolderIndex index)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            var path = PathOf(index.Root);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var prefix = index.Root.TrimEnd('\\') + "\\";
            using (var writer = new BinaryWriter(File.Create(temp), Encoding.UTF8))
            {
                writer.Write(Magic);
                writer.Write(index.Root);
                writer.Write(index.WalkedUtc.Ticks);
                writer.Write(index.Entries.Count);
                foreach (var entry in index.Entries)
                {
                    writer.Write(entry.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? entry.Path[prefix.Length..] : entry.Path);
                    writer.Write(entry.IsFolder);
                    writer.Write(entry.LastWriteTicksUtc);
                    writer.Write(entry.Length);
                }
            }
            // Written whole under another name first, so that a reader never sees half a file.
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }
        Prune();
    }

    /// <summary>Forgets the index kept for <paramref name="root"/> (a bigger one now holds it).</summary>
    public void Delete(string root)
    {
        try
        {
            File.Delete(PathOf(root));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Deleted next time, or pruned.
        }
    }

    /// <summary>Deletes the files used longest ago, keeping <c>maxFiles</c>.</summary>
    public void Prune()
    {
        try
        {
            foreach (var file in new DirectoryInfo(Folder).EnumerateFiles("*.index")
                         .OrderByDescending(f => f.LastWriteTimeUtc).Skip(maxFiles))
            {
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
            // No folder yet: nothing to prune.
        }
    }

    private string PathOf(string root)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(root.TrimEnd('\\').ToLowerInvariant()));
        return Path.Combine(Folder, Convert.ToHexStringLower(hash) + ".index");
    }
}
