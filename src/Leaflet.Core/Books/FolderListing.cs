namespace Leaflet.Core.Books;

/// <summary>
/// What a folder holds as the tree shows it: its subfolders, then its archives, each in natural order.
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
            .ThenBy(i => i.Name, NaturalComparer.Instance)
            .ToList();

    /// <summary>
    /// What the thumbnail list shows of a folder: its title image ("_title", the folder's picture) first,
    /// then its subfolders (without system folders) in natural order, then its archives and images together
    /// in natural order, as Explorer puts folders before files. Throws when the folder cannot be read.
    /// </summary>
    public static List<FileSystemInfo> Entries(string folder) =>
        new DirectoryInfo(folder).EnumerateFileSystemInfos()
            .Where(i => i is DirectoryInfo d ? !d.Attributes.HasFlag(FileAttributes.System) : FileTypes.IsArchive(i.Name) || FileTypes.IsImage(i.Name))
            .OrderBy(i => i is DirectoryInfo ? 1 : Thumbnails.CoverFinder.IsTitle(i.Name) ? 0 : 2)
            .ThenBy(i => i.Name, NaturalComparer.Instance)
            .ToList();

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
