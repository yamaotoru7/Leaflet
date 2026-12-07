using System.Text;

namespace Leaflet.Core.Search;

/// <summary>
/// A name search: words separated by spaces, all of which must appear in a name (AND). Case, full-width and
/// half-width forms and spaces do not matter: "ＡＢＣ　ｄｅ" finds "abc de" and "ABCDE".
/// </summary>
public sealed class NameQuery
{
    private readonly string[] _terms;

    public NameQuery(string text)
    {
        // Full-width spaces become spaces in the normal form, so they separate words too.
        _terms = text.Normalize(NormalizationForm.FormKC)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(Normalize)
            .Where(t => t.Length > 0)
            .Distinct()
            .ToArray();
    }

    /// <summary>No words: nothing to search for.</summary>
    public bool IsEmpty => _terms.Length == 0;

    /// <summary>Whether a name normalized by <see cref="Normalize"/> holds every word.</summary>
    public bool Matches(string normalizedName)
    {
        foreach (var term in _terms)
        {
            if (!normalizedName.Contains(term, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    /// <summary>
    /// The form names and words are compared in: NFKC (full-width letters and digits and half-width kana
    /// become their usual forms), lower case, without spaces.
    /// </summary>
    public static string Normalize(string text)
    {
        var normal = text.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        var builder = new StringBuilder(normal.Length);
        foreach (var c in normal)
        {
            if (!char.IsWhiteSpace(c)) builder.Append(c);
        }
        return builder.ToString();
    }
}
