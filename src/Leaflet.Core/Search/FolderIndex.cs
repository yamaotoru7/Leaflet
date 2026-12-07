namespace Leaflet.Core.Search;

/// <summary>A folder or an archive found under the folder that was indexed.</summary>
public sealed record IndexEntry(string Path, bool IsFolder, long LastWriteTicksUtc, long Length)
{
    /// <summary>The name searched in: the folder name, or the archive name without its extension.</summary>
    public string SearchKey { get; } = NameQuery.Normalize(
        IsFolder ? System.IO.Path.GetFileName(Path) : System.IO.Path.GetFileNameWithoutExtension(Path));
}

/// <summary>
/// Every folder and archive under <see cref="Root"/>, in the order the tree shows them, read depth first
/// (a folder, then what is under it, then the next folder). Everything under one folder is therefore one
/// run of entries, which a search under that folder reads and a new walk of that folder replaces.
/// </summary>
/// <remarks>Never changed once made: <see cref="Splice"/> makes a new index.</remarks>
public sealed class FolderIndex(string root, IReadOnlyList<IndexEntry> entries, DateTime walkedUtc)
{
    public string Root { get; } = root;

    public IReadOnlyList<IndexEntry> Entries { get; } = entries;

    /// <summary>When the folders were read (the oldest part, after a splice).</summary>
    public DateTime WalkedUtc { get; } = walkedUtc;

    /// <summary>Whether <paramref name="folder"/> is <see cref="Root"/> or under it, so that this index can answer for it.</summary>
    public bool Covers(string folder) => IsSameOrUnder(folder, Root);

    /// <summary>The folders and archives under <paramref name="folder"/> whose names match, in tree order.</summary>
    /// <param name="limit">Stop after this many.</param>
    public List<IndexEntry> Search(string folder, NameQuery query, int limit = int.MaxValue)
    {
        var found = new List<IndexEntry>();
        if (query.IsEmpty) return found;
        var prefix = PrefixOf(folder);
        foreach (var entry in Entries)
        {
            if (!entry.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !query.Matches(entry.SearchKey)) continue;
            found.Add(entry);
            if (found.Count >= limit) break;
        }
        return found;
    }

    /// <summary>
    /// This index with what is under <paramref name="folder"/> replaced by <paramref name="walked"/>, a new
    /// walk of that folder. The entries of a folder that no longer exists in this index are added at the end.
    /// </summary>
    public FolderIndex Splice(string folder, IReadOnlyList<IndexEntry> walked, DateTime walkedUtc)
    {
        if (string.Equals(folder.TrimEnd('\\'), Root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            return new FolderIndex(Root, walked, walkedUtc);
        }
        var prefix = PrefixOf(folder);
        var result = new List<IndexEntry>(Entries.Count + walked.Count);
        var inserted = false;
        foreach (var entry in Entries)
        {
            if (entry.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                if (!inserted) result.AddRange(walked);
                inserted = true;
                continue;
            }
            result.Add(entry);
            // A folder that had nothing under it: what is under it now goes right after it.
            if (!inserted && entry.IsFolder && string.Equals(entry.Path, folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                result.AddRange(walked);
                inserted = true;
            }
        }
        if (!inserted) result.AddRange(walked);
        return new FolderIndex(Root, result, WalkedUtc < walkedUtc ? WalkedUtc : walkedUtc);
    }

    /// <summary>Whether <paramref name="path"/> is <paramref name="folder"/> or under it.</summary>
    public static bool IsSameOrUnder(string path, string folder) =>
        string.Equals(path.TrimEnd('\\'), folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(PrefixOf(folder), StringComparison.OrdinalIgnoreCase);

    /// <summary>"C:\a" and "C:\a\" give "C:\a\"; "C:\" gives "C:\".</summary>
    private static string PrefixOf(string folder) => folder.TrimEnd('\\') + "\\";
}
