namespace Leaflet.Core.Search;

/// <summary>
/// The folder indexes known to the app: in memory, and on disk through <see cref="FolderIndexStore"/>. A search
/// under a folder uses the index of that folder or of any folder above it, so searching deeper after searching
/// a folder needs no new walk.
/// </summary>
/// <remarks>
/// An index is used as it is, at once, and read again in the background when it is older than
/// <c>freshFor</c> (the caller decides; see <see cref="IsFresh"/>). A new walk of a folder goes into the index
/// that holds it, replacing what was under that folder.
/// </remarks>
public sealed class FolderSearchCache(FolderIndexStore? store, TimeSpan freshFor)
{
    private readonly Lock _lock = new();
    private readonly List<FolderIndex> _indexes = [];

    /// <summary>The folders walked in this session, and when; a folder under one of them is fresh too.</summary>
    private readonly Dictionary<string, DateTime> _walked = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The index that can answer for <paramref name="folder"/>, from memory or disk, or null when none is known.
    /// May read the disk: call it off the UI thread.
    /// </summary>
    public FolderIndex? Find(string folder)
    {
        lock (_lock)
        {
            if (Covering(folder) is { } known) return known;
        }
        if (store is null) return null;
        // On disk, by the folder itself and then each folder above it.
        for (var candidate = folder.TrimEnd('\\'); candidate.Length > 0; candidate = Parent(candidate))
        {
            if (store.TryRead(candidate) is not { } read) continue;
            lock (_lock)
            {
                if (Covering(folder) is { } meanwhile) return meanwhile;
                _indexes.Add(read);
                Remember(read.Root, read.WalkedUtc);
            }
            return read;
        }
        return null;
    }

    /// <summary>Whether an index in memory holds <paramref name="folder"/> (so a change in it should go into the index).</summary>
    public bool Holds(string folder)
    {
        lock (_lock)
        {
            return Covering(folder) is not null;
        }
    }

    /// <summary>Whether <paramref name="folder"/> (or a folder above it) was read less than <c>freshFor</c> ago.</summary>
    public bool IsFresh(string folder, DateTime nowUtc)
    {
        lock (_lock)
        {
            return _walked.Any(w => FolderIndex.IsSameOrUnder(folder, w.Key) && nowUtc - w.Value < freshFor);
        }
    }

    /// <summary>
    /// Reads every folder under <paramref name="folder"/> again and keeps the result: in the index that holds the
    /// folder, or as a new index that takes the place of the ones under it. Returns the index that now holds it.
    /// </summary>
    public async Task<FolderIndex> RefreshAsync(string folder, IProgress<int>? progress, CancellationToken cancel)
    {
        var walked = await FolderWalker.WalkAsync(folder, progress, cancel);
        var now = DateTime.UtcNow;
        FolderIndex result;
        List<FolderIndex> replaced;
        lock (_lock)
        {
            var holder = Covering(folder);
            result = holder?.Splice(folder, walked, now) ?? new FolderIndex(folder, walked, now);
            // The indexes under the folder are now part of this one.
            replaced = _indexes.Where(i => FolderIndex.IsSameOrUnder(i.Root, folder)).ToList();
            if (holder is not null) replaced.Add(holder);
            _indexes.RemoveAll(replaced.Contains);
            _indexes.Add(result);
            Remember(folder, now);
        }
        if (store is not null)
        {
            await Task.Run(() =>
            {
                foreach (var old in replaced.Where(o => !string.Equals(o.Root.TrimEnd('\\'), result.Root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)))
                {
                    store.Delete(old.Root);
                }
                store.Write(result);
            }, CancellationToken.None);
        }
        return result;
    }

    /// <summary>The narrowest index in memory that holds <paramref name="folder"/>. Under the lock.</summary>
    private FolderIndex? Covering(string folder) =>
        _indexes.Where(i => i.Covers(folder)).MaxBy(i => i.Root.TrimEnd('\\').Length);

    private void Remember(string folder, DateTime walkedUtc)
    {
        if (!_walked.TryGetValue(folder.TrimEnd('\\'), out var known) || known < walkedUtc) _walked[folder.TrimEnd('\\')] = walkedUtc;
    }

    /// <summary>"C:\a\b" gives "C:\a", "C:\a" gives "C:", "C:" gives "".</summary>
    private static string Parent(string folder)
    {
        var cut = folder.LastIndexOf('\\');
        return cut <= 0 ? "" : folder[..cut];
    }
}
