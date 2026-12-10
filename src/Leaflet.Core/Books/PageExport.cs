namespace Leaflet.Core.Books;

/// <summary>Writes pages of a book out as files (to copy them to the clipboard or to save them).</summary>
public static class PageExport
{
    /// <summary>
    /// The file names the pages get in one folder: their own names, with " (2)", " (3)" … added when two pages
    /// of different folders in the book have the same name.
    /// </summary>
    public static List<string> FileNames(IEnumerable<PageEntry> pages)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new List<string>();
        foreach (var page in pages)
        {
            var name = page.FileName;
            var stem = Path.GetFileNameWithoutExtension(name);
            var extension = Path.GetExtension(name);
            for (var n = 2; !used.Add(name); n++) name = $"{stem} ({n}){extension}";
            names.Add(name);
        }
        return names;
    }

    /// <summary>
    /// Writes the pages into <paramref name="folder"/> and returns the paths written. An existing file of the
    /// same name is replaced. Throws on the first page that cannot be read or written.
    /// </summary>
    public static List<string> Write(IBook book, IReadOnlyList<int> indices, string folder, CancellationToken cancel = default)
    {
        Directory.CreateDirectory(folder);
        var names = FileNames(indices.Select(i => book.Pages[i]));
        var written = new List<string>();
        for (var k = 0; k < indices.Count; k++)
        {
            cancel.ThrowIfCancellationRequested();
            var path = Path.Combine(folder, names[k]);
            File.WriteAllBytes(path, book.ReadPage(indices[k]));
            if (book.Pages[indices[k]].LastModified is { } time) File.SetLastWriteTime(path, time);
            written.Add(path);
        }
        return written;
    }

    /// <summary>The files of the pages if they are files already (a folder book), or null (pages in an archive).</summary>
    public static List<string>? OwnFiles(IBook book, IReadOnlyList<int> indices) =>
        book is FolderBook ? indices.Select(i => Path.Combine(book.Path, book.Pages[i].Name)).ToList() : null;

    /// <summary>
    /// A new folder under <paramref name="parent"/> to write pages copied to the clipboard into. Folders made
    /// there more than a day ago are deleted (their files were pasted long ago, or never).
    /// </summary>
    public static string NewCopyFolder(string parent)
    {
        try
        {
            if (Directory.Exists(parent))
            {
                foreach (var old in new DirectoryInfo(parent).EnumerateDirectories())
                {
                    if (old.CreationTimeUtc >= DateTime.UtcNow.AddDays(-1)) continue;
                    try
                    {
                        old.Delete(recursive: true);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // In use: next time.
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Cleaning up is not needed for the copy.
        }
        var folder = Path.Combine(parent, DateTime.Now.ToString("yyyyMMdd-HHmmss-") + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        return folder;
    }
}
