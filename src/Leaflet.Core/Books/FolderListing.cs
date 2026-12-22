namespace Leaflet.Core.Books;

/// <summary>
/// What a folder holds as the tree shows it: its subfolders, then its archives, each in natural order
/// of the names shown (<see cref="ShownName(FileSystemInfo)"/>).
/// The tree, the thumbnails and the walk to the next book all list folders this way, so that the book
/// next to another one is the same everywhere.
/// </summary>
public static class FolderListing
{
    /// <summary>Subfolders (without system folders) and archives of a folder. Throws when the folder cannot be read.</summary>
    public static List<FileSystemInfo> Children(string folder) =>
        new DirectoryInfo(folder).EnumerateFileSystemInfos()
            .Where(i => i is DirectoryInfo d ? !d.Attributes.HasFlag(FileAttributes.System) : FileTypes.IsArchive(i.Name))
            .OrderBy(i => i is DirectoryInfo ? 0 : 1)
            .ThenBy(i => ShownName(i), NaturalComparer.Instance)
            .ThenBy(i => i.Name, NaturalComparer.Instance)
            .ToList();

    /// <summary>
    /// What the thumbnail list shows of a folder: its title image ("_title", the folder's picture) first,
    /// then its subfolders (without system folders) in natural order, then its files together in natural order,
    /// as Explorer puts folders before files. Files Leaflet cannot open are listed too, so that a folder of them
    /// does not look empty; only the hidden ones (desktop.ini, Thumbs.db) are left out.
    /// Throws when the folder cannot be read.
    /// </summary>
    public static List<FileSystemInfo> Entries(string folder) =>
        new DirectoryInfo(folder).EnumerateFileSystemInfos()
            .Where(i => i is DirectoryInfo d ? !d.Attributes.HasFlag(FileAttributes.System) : FileTypes.CanOpen(i.Name) || (i.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0)
            .OrderBy(i => i is DirectoryInfo ? 1 : Thumbnails.CoverFinder.IsTitle(i.Name) ? 0 : 2)
            .ThenBy(i => ShownName(i), NaturalComparer.Instance)
            .ThenBy(i => i.Name, NaturalComparer.Instance)
            .ToList();

    /// <summary>
    /// In an author's folder, names are shown and sorted without the author ("[作者名] " ahead of them,
    /// <see cref="AuthorPrefix"/>). Set from the settings (AppSettings.HideAuthorInAuthorFolder).
    /// </summary>
    public static volatile bool HideAuthors = true;

    /// <summary>The name an entry is shown and sorted by (<see cref="HideAuthors"/>).</summary>
    public static string ShownName(FileSystemInfo entry) => ShownName(entry.FullName);

    /// <inheritdoc cref="ShownName(FileSystemInfo)"/>
    public static string ShownName(string path) => HideAuthors ? AuthorlessName(path) : Path.GetFileName(path.TrimEnd('\\'));

    /// <summary>The name of <paramref name="path"/> without the author of the folder it is in, whatever <see cref="HideAuthors"/> says.</summary>
    public static string AuthorlessName(string path)
    {
        var name = Path.GetFileName(path.TrimEnd('\\'));
        var folder = Path.GetFileName(Path.GetDirectoryName(path.TrimEnd('\\')) ?? "");
        return AuthorPrefix.Strip(folder, name);
    }

    /// <summary>Like <see cref="Children"/>, but an unreadable folder has none.</summary>
    public static List<FileSystemInfo> ChildrenOrNone(string folder)
    {
        try
        {
            return Children(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>The images directly in a folder, in page order (<see cref="PageNameComparer"/>). An unreadable folder has none.</summary>
    public static List<FileInfo> Images(string folder)
    {
        try
        {
            return new DirectoryInfo(folder).EnumerateFiles()
                .Where(f => FileTypes.IsImage(f.Name))
                .OrderBy(f => f.Name, PageNameComparer.Instance)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
