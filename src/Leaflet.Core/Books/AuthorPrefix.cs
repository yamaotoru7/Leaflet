namespace Leaflet.Core.Books;

/// <summary>
/// Names in an author's folder: "[作者名] タイトル.zip" in the folder "作者名" is shown, and sorted, as "タイトル.zip".
/// The bracket is "[作者名]" or "[サークル名 (作者名, 作者名)]"; it is the folder's when the folder's name
/// holds the circle or one of the authors (symbols and spaces ignored, a one-letter name only when it is the whole
/// folder name), as the folders that sort books by author are named.
/// </summary>
public static class AuthorPrefix
{
    /// <summary>
    /// <paramref name="name"/> without its leading "[...]" when that names the author of <paramref name="folderName"/>;
    /// otherwise <paramref name="name"/> itself.
    /// </summary>
    public static string Strip(string folderName, string name)
    {
        if (name.Length < 3 || name[0] != '[') return name;
        var close = name.IndexOf(']');
        if (close < 2) return name;
        var rest = name[(close + 1)..].TrimStart();
        // "[作者名].zip": nothing would be left of the name.
        if (Path.GetFileNameWithoutExtension(rest).Trim().Length == 0) return name;
        var folder = Normalize(folderName);
        if (folder.Length == 0) return name;
        return Names(name[1..close]).Any(n => Matches(folder, Normalize(n))) ? rest : name;
    }

    private static bool Matches(string folder, string name) =>
        name.Length > 1 ? folder.Contains(name, StringComparison.Ordinal) : name.Length == 1 && folder == name;

    /// <summary>The circle and the authors of "サークル名 (作者名, 作者名)".</summary>
    private static IEnumerable<string> Names(string bracket)
    {
        bracket = bracket.Trim();
        var end = bracket.Length > 0 ? bracket[^1] : '\0';
        var open = end == ')' ? bracket.LastIndexOf('(') : end == '）' ? bracket.LastIndexOf('（') : -1;
        if (open < 0)
        {
            yield return bracket;
            yield break;
        }
        yield return bracket[..open];
        foreach (var author in bracket[(open + 1)..^1].Split([',', '、', '，']))
        {
            yield return author;
        }
    }

    /// <summary>Letters and digits only, in lower case and in half width.</summary>
    private static string Normalize(string text)
    {
        var folded = text.Normalize(System.Text.NormalizationForm.FormKC);
        return string.Concat(folded.Where(char.IsLetterOrDigit)).ToLowerInvariant();
    }
}
