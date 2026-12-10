namespace Leaflet.Core.Books;

/// <summary>
/// Orders the image files of one folder as pages: a cover ("cover" in the name, as in "000_cover.jpg") first,
/// then the rest in natural order. Without this "000.jpg" would come before "000_cover.jpg".
/// </summary>
public sealed class PageNameComparer : IComparer<string>
{
    public static readonly PageNameComparer Instance = new();

    /// <summary>The name, without its extension, has "cover" in it (any case).</summary>
    public static bool IsCover(string name) =>
        System.IO.Path.GetFileNameWithoutExtension(name).Contains("cover", StringComparison.OrdinalIgnoreCase);

    public int Compare(string? x, string? y)
    {
        if (x is not null && y is not null)
        {
            var c = IsCover(y).CompareTo(IsCover(x));
            if (c != 0) return c;
        }
        return NaturalComparer.Instance.Compare(x, y);
    }
}
