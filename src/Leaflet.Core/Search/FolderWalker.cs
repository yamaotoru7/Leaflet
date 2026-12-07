using Leaflet.Core.Books;

namespace Leaflet.Core.Search;

/// <summary>Reads every folder and archive under a folder, for <see cref="FolderIndex"/>.</summary>
/// <remarks>
/// Folders are listed as the tree lists them (<see cref="FolderListing.Children"/>), several at once so that a
/// network drive answers faster. Archives are not looked into. A folder that cannot be read has nothing under
/// it; junctions and symbolic links are listed but not followed, so a link back up cannot loop.
/// </remarks>
public static class FolderWalker
{
    private const int Concurrency = 8;

    /// <param name="progress">Told the number of folders read so far, now and then.</param>
    public static async Task<List<IndexEntry>> WalkAsync(string root, IProgress<int>? progress, CancellationToken cancel)
    {
        using var gate = new SemaphoreSlim(Concurrency);
        var read = 0;
        return await WalkFolderAsync(root);

        async Task<List<IndexEntry>> WalkFolderAsync(string folder)
        {
            cancel.ThrowIfCancellationRequested();
            List<FileSystemInfo> children;
            await gate.WaitAsync(cancel);
            try
            {
                children = await Task.Run(() => FolderListing.ChildrenOrNone(folder), cancel);
            }
            finally
            {
                gate.Release();
            }
            var count = Interlocked.Increment(ref read);
            if (count % 50 == 0) progress?.Report(count);

            // The subfolders are read at the same time; their entries are then put in tree order.
            var below = children
                .Select(c => c is DirectoryInfo d && !d.Attributes.HasFlag(FileAttributes.ReparsePoint)
                    ? WalkFolderAsync(d.FullName)
                    : null)
                .ToList();
            await Task.WhenAll(below.OfType<Task<List<IndexEntry>>>());

            var entries = new List<IndexEntry>();
            for (var i = 0; i < children.Count; i++)
            {
                var child = children[i];
                entries.Add(new IndexEntry(child.FullName, child is DirectoryInfo, child.LastWriteTimeUtc.Ticks,
                    (child as FileInfo)?.Length ?? 0));
                if (below[i] is { } task) entries.AddRange(task.Result);
            }
            return entries;
        }
    }
}
