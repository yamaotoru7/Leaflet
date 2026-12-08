using Leaflet.Core.Books;

namespace Leaflet.Core.Thumbnails;

/// <summary>Where the picture for a thumbnail comes from: an image file, or the first page of an archive.</summary>
/// <param name="Path">The image file or the archive file.</param>
/// <param name="Key">
/// Names the picture in the disk cache without depending on where it is (<see cref="CoverFinder.KeyOf"/>).
/// </param>
/// <param name="PageCount">For an image: the number of images in its folder (the book the folder makes).
/// For an archive it is known only once the archive is read.</param>
public sealed record Cover(string Path, bool IsArchive, string Key, int? PageCount = null)
{
    /// <summary>The book the picture is the first page of: the archive, or the folder of the image.</summary>
    public string Book => IsArchive ? Path : System.IO.Path.GetDirectoryName(Path) ?? Path;
}

/// <summary>The picture of a cover and the number of pages of its book.</summary>
public sealed record CoverImage(byte[] Bytes, int PageCount);

/// <summary>
/// Picks the picture that stands for a folder or an archive in the thumbnail list.
/// </summary>
/// <remarks>
/// An archive stands for itself (its first page), an image file for itself. A folder with images shows its
/// title image (<see cref="IsTitle"/>) or else its first image; a folder without them borrows the picture
/// of its first child (folder or archive, in the tree's order) that has one.
/// The search stops after <see cref="MaxDepth"/> levels and <see cref="MaxChildren"/> children per folder,
/// so that a big folder tree on a network drive does not keep it busy.
/// </remarks>
public static class CoverFinder
{
    public const int MaxDepth = 3;
    public const int MaxChildren = 10;

    /// <summary>Bytes a solid archive may decompress to reach its first page.</summary>
    public const long SolidLimit = 64L * 1024 * 1024;

    /// <summary>The cover of a folder or an archive, or null when none is found.</summary>
    public static Cover? Find(string path) => Find(path, MaxDepth);

    private static Cover? Find(string path, int depth)
    {
        if (File.Exists(path))
        {
            if (FileTypes.IsArchive(path)) return new Cover(path, true, KeyOf(new FileInfo(path), isArchive: true));
            return FileTypes.IsImage(path) ? new Cover(path, false, KeyOf(new FileInfo(path), isArchive: false)) : null;
        }
        var images = FolderListing.Images(path);
        if (images.Count > 0)
        {
            var cover = images.FirstOrDefault(i => IsTitle(i.Name)) ?? images[0];
            return new Cover(cover.FullName, false, KeyOf(cover, isArchive: false), images.Count);
        }
        if (depth <= 0) return null;
        foreach (var child in FolderListing.ChildrenOrNone(path).Take(MaxChildren))
        {
            if (Find(child.FullName, depth - 1) is { } found) return found;
        }
        return null;
    }

    /// <summary>
    /// An image named "_title" (any image extension) is the picture of the folder it is in,
    /// wherever it comes in the order of the images.
    /// </summary>
    public static bool IsTitle(string name) =>
        FileTypes.IsImage(name) && string.Equals(Path.GetFileNameWithoutExtension(name), "_title", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The disk cache key of a picture. Full paths are not used, so that moving an archive or a folder elsewhere,
    /// or renaming the folders above it, keeps its picture: an archive is its file name, size and time; an image
    /// is its folder's name and its own file name, size and time.
    /// </summary>
    public static string KeyOf(FileInfo file, bool isArchive)
    {
        var name = isArchive ? file.Name : $"{file.Directory?.Name}\\{file.Name}";
        return $"{name}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
    }

    /// <summary>
    /// Reads the picture of a cover. Throws when the image or the archive cannot be read,
    /// and returns null when the archive holds no images.
    /// </summary>
    public static CoverImage? Read(Cover cover)
    {
        if (!cover.IsArchive) return new CoverImage(File.ReadAllBytes(cover.Path), cover.PageCount ?? 1);
        return ArchiveBook.ReadFirstPage(cover.Path, SolidLimit) is var (_, bytes, count) ? new CoverImage(bytes, count) : null;
    }
}
