namespace Leaflet.Core.Files;

/// <summary>
/// Tells when folders, files or archives are added, removed or renamed directly in a folder, without keeping
/// the folder open.
/// </summary>
/// <remarks>
/// A <see cref="FileSystemWatcher"/> on a folder holds a handle on it, and Windows then refuses to rename or
/// move any folder above it (to the recycle bin too) for as long as it watches: with one watcher per folder
/// the tree had expanded, the folders above the ones browsed could not be moved or deleted. Here one watcher
/// per drive (or network share) watches the whole drive from its root, which cannot be moved anyway, and each
/// event goes to those who watch the folder it happened in. The drive's watcher closes with its last one.
/// </remarks>
public sealed class FolderWatchHub
{
    /// <summary>Largest buffer a network share allows; changes beyond it come as an overflow (all watchers told).</summary>
    private const int BufferSize = 64 * 1024;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Root> _roots = new(StringComparer.OrdinalIgnoreCase);

    public static FolderWatchHub Shared { get; } = new();

    /// <summary>
    /// Calls <paramref name="changed"/> (on a pool thread, often several times in a row) when something is
    /// added, removed or renamed directly in <paramref name="folder"/>, or when changes were lost. Dispose the
    /// result to stop. Null when the drive cannot be watched: the folder is then listed again on F5 only.
    /// </summary>
    public IDisposable? Watch(string folder, Action changed)
    {
        string key, rootPath;
        try
        {
            key = Normalize(folder);
            rootPath = Path.GetPathRoot(key) is { Length: > 0 } r ? r : throw new ArgumentException("No root.", nameof(folder));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
        lock (_lock)
        {
            if (!_roots.TryGetValue(rootPath, out var root))
            {
                root = Root.TryStart(this, rootPath);
                if (root is null) return null;
                _roots[rootPath] = root;
            }
            var watch = new Subscription(this, root, key, changed);
            if (!root.Folders.TryGetValue(key, out var list)) root.Folders[key] = list = [];
            list.Add(watch);
            return watch;
        }
    }

    /// <summary>How many drives are watched now (for the tests).</summary>
    public int WatchedRoots
    {
        get
        {
            lock (_lock) return _roots.Count;
        }
    }

    /// <summary>The full path without a trailing separator (a drive root keeps its own: "C:\").</summary>
    private static string Normalize(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full) ?? "";
        return full.Length > root.Length ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : full;
    }

    private void Stop(Subscription watch)
    {
        FileSystemWatcher? closing = null;
        lock (_lock)
        {
            var root = watch.Root;
            if (!root.Folders.TryGetValue(watch.Folder, out var list) || !list.Remove(watch)) return;
            if (list.Count == 0) root.Folders.Remove(watch.Folder);
            if (root.Folders.Count == 0 && _roots.TryGetValue(root.Path, out var current) && ReferenceEquals(current, root))
            {
                _roots.Remove(root.Path);
                closing = root.Watcher;
            }
        }
        if (closing is not null)
        {
            closing.EnableRaisingEvents = false;
            closing.Dispose();
        }
    }

    /// <summary>An event in <paramref name="paths"/> (the changed items): tells those who watch the folders holding them.</summary>
    private void Raise(Root root, params string?[] paths)
    {
        List<Action> calls = [];
        lock (_lock)
        {
            foreach (var path in paths)
            {
                if (path is null) continue;
                string parent;
                try
                {
                    parent = Path.GetDirectoryName(Normalize(path)) is { } p ? Normalize(p) : "";
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    continue;
                }
                if (root.Folders.TryGetValue(parent, out var list)) calls.AddRange(list.Select(w => w.Changed));
            }
        }
        foreach (var call in calls.Distinct()) call();
    }

    private void RaiseAll(Root root)
    {
        List<Action> calls;
        lock (_lock) calls = root.Folders.Values.SelectMany(l => l.Select(w => w.Changed)).ToList();
        foreach (var call in calls) call();
    }

    private sealed class Root
    {
        private Root(string path, FileSystemWatcher watcher)
        {
            Path = path;
            Watcher = watcher;
        }

        public string Path { get; }

        public FileSystemWatcher Watcher { get; }

        /// <summary>Watched folders (normalized) and who watches each. Changed under the hub's lock.</summary>
        public Dictionary<string, List<Subscription>> Folders { get; } = new(StringComparer.OrdinalIgnoreCase);

        public static Root? TryStart(FolderWatchHub hub, string path)
        {
            FileSystemWatcher? watcher = null;
            try
            {
                watcher = new FileSystemWatcher(path)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.DirectoryName | NotifyFilters.FileName,
                    InternalBufferSize = BufferSize,
                };
                var root = new Root(path, watcher);
                watcher.Created += (_, e) => hub.Raise(root, e.FullPath);
                watcher.Deleted += (_, e) => hub.Raise(root, e.FullPath);
                watcher.Renamed += (_, e) => hub.Raise(root, e.OldFullPath, e.FullPath);
                watcher.Error += (_, _) => hub.RaiseAll(root);
                watcher.EnableRaisingEvents = true;
                return root;
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                // A drive that cannot be watched (gone, a share that does not allow it).
                watcher?.Dispose();
                return null;
            }
        }
    }

    private sealed class Subscription(FolderWatchHub hub, Root root, string folder, Action changed) : IDisposable
    {
        public Root Root { get; } = root;

        public string Folder { get; } = folder;

        public Action Changed { get; } = changed;

        public void Dispose() => hub.Stop(this);
    }
}
