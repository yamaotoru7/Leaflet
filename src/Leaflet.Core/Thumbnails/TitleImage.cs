using Leaflet.Core.Books;

namespace Leaflet.Core.Thumbnails;

/// <summary>
/// Makes the title image of a folder ("_title" plus the picture's extension, <see cref="CoverFinder.IsTitle"/>)
/// from an image, the first page of an archive, or the picture of a subfolder.
/// </summary>
public static class TitleImage
{
    public const string Name = "_title";

    /// <summary>
    /// The picture <paramref name="path"/> stands for, with its extension: an image itself, the first page of an
    /// archive (read to the end of a solid archive if need be), or a folder's cover. Null when there is none.
    /// Throws when the image or the archive cannot be read.
    /// </summary>
    public static (string Extension, byte[] Bytes)? ReadSource(string path)
    {
        if (File.Exists(path))
        {
            if (FileTypes.IsImage(path)) return (Path.GetExtension(path), File.ReadAllBytes(path));
            if (!FileTypes.IsArchive(path)) return null;
            return ArchiveBook.ReadFirstPage(path, long.MaxValue) is var (name, bytes, _) ? (Path.GetExtension(name), bytes) : null;
        }
        if (!Directory.Exists(path) || CoverFinder.Find(path) is not { } cover) return null;
        return ReadSource(cover.Path);
    }

    /// <summary>The title images in <paramref name="folder"/> now (there may be one per extension).</summary>
    public static List<string> Existing(string folder)
    {
        try
        {
            return Directory.EnumerateFiles(folder, Name + ".*").Where(f => CoverFinder.IsTitle(Path.GetFileName(f))).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// Writes the title image of <paramref name="folder"/> and returns its path. The file is written next to it
    /// first and then put in place, so a failed write does not leave half a picture.
    /// </summary>
    public static string Write(string folder, string extension, byte[] bytes)
    {
        var target = Path.Combine(folder, Name + extension.ToLowerInvariant());
        var temporary = Path.Combine(folder, $"{Name}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
        return target;
    }
}
