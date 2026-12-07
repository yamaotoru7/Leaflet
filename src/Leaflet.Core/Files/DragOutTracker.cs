namespace Leaflet.Core.Files;

/// <summary>A change to a file or folder that the shell reported.</summary>
public enum ShellChangeKind
{
    /// <summary>Renamed or moved within a drive: the old path and the new one.</summary>
    Renamed,

    /// <summary>A file or folder made (also the new copy of one moved to another drive).</summary>
    Created,

    /// <summary>A file or folder deleted (also the old one of one moved to another drive).</summary>
    Deleted,
}

/// <summary>
/// The files dragged out of Leaflet to another app (Explorer): the other app moves them, and this works out
/// which of them were moved and where to, from the changes the shell reports and from what is gone.
/// </summary>
/// <remarks>
/// A move within a drive is reported as a rename from the old path to the new one. A move to another drive
/// is a new file or folder of the same name and the old one deleted. A file that is gone with no new place
/// known (deleted, or put in the recycle bin) is reported with no destination.
/// </remarks>
public sealed class DragOutTracker(TimeSpan keepFor)
{
    private readonly Lock _lock = new();
    private readonly List<Pending> _pending = [];

    private sealed class Pending(string path, DateTime sinceUtc)
    {
        public string Path { get; } = path;
        public DateTime SinceUtc { get; } = sinceUtc;
        public string? To { get; set; }
    }

    /// <summary>Whether files dragged out are still followed.</summary>
    public bool Active
    {
        get
        {
            lock (_lock)
            {
                return _pending.Count > 0;
            }
        }
    }

    /// <summary>Starts following files dragged out (a drag of the same file again starts over).</summary>
    public void Begin(IEnumerable<string> paths, DateTime nowUtc)
    {
        lock (_lock)
        {
            foreach (var path in paths.Select(p => p.TrimEnd('\\')))
            {
                _pending.RemoveAll(p => FileRules.Same(p.Path, path));
                _pending.Add(new Pending(path, nowUtc));
            }
        }
    }

    /// <summary>Stops following these files (they were dropped in Leaflet, which moves them itself).</summary>
    public void Forget(IEnumerable<string> paths)
    {
        lock (_lock)
        {
            foreach (var path in paths) _pending.RemoveAll(p => FileRules.Same(p.Path, path));
        }
    }

    /// <summary>A change reported by the shell. Returns whether it may concern a file dragged out.</summary>
    public bool Observe(ShellChangeKind kind, string path, string? newPath)
    {
        var concerns = false;
        lock (_lock)
        {
            foreach (var pending in _pending)
            {
                switch (kind)
                {
                    case ShellChangeKind.Renamed when newPath is not null && FileRules.Same(path, pending.Path):
                        pending.To = newPath.TrimEnd('\\');
                        concerns = true;
                        break;
                    case ShellChangeKind.Created when !FileRules.Same(path, pending.Path) && SameName(path, pending.Path):
                        // Moved to another drive: the first new one of that name (the rename of a move wins).
                        pending.To ??= path.TrimEnd('\\');
                        concerns = true;
                        break;
                    case ShellChangeKind.Deleted when FileRules.IsSameOrUnder(path, pending.Path):
                        concerns = true;
                        break;
                }
            }
        }
        return concerns;
    }

    /// <summary>
    /// The files dragged out that are gone, each with where it is now (null when not known, or in the
    /// recycle bin); these are no longer followed. Files followed longer than <c>keepFor</c> are dropped.
    /// Reads the disk through <paramref name="exists"/>: call it off the UI thread.
    /// </summary>
    public IReadOnlyList<(string From, string? To)> Resolve(Func<string, bool> exists, DateTime nowUtc)
    {
        List<Pending> followed;
        lock (_lock)
        {
            _pending.RemoveAll(p => nowUtc - p.SinceUtc > keepFor);
            followed = [.. _pending];
        }
        var gone = followed.Where(p => !exists(p.Path)).ToList();
        if (gone.Count == 0) return [];
        lock (_lock)
        {
            _pending.RemoveAll(gone.Contains);
        }
        return gone.Select(p => (p.Path, p.To is { } to && !InRecycleBin(to) && exists(to) ? to : null)).ToList();
    }

    private static bool SameName(string a, string b) =>
        string.Equals(Path.GetFileName(a.TrimEnd('\\')), Path.GetFileName(b.TrimEnd('\\')), StringComparison.OrdinalIgnoreCase);

    private static bool InRecycleBin(string path) =>
        path.Contains(@"\$Recycle.Bin\", StringComparison.OrdinalIgnoreCase);
}
