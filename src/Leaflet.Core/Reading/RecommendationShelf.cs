namespace Leaflet.Core.Reading;

/// <summary>
/// One thumbnail of the recommendations: a book, or the folder of a series that stands for the volumes
/// recommended from it.
/// </summary>
/// <param name="Path">The archive, or the series folder.</param>
/// <param name="Series">The series, for a series folder; null for a book.</param>
/// <param name="Items">The recommendations the thumbnail stands for, in the server's order (one for a book).</param>
public sealed record RecommendationShelfItem(string Path, RecommendedSeries? Series, IReadOnlyList<Recommendation> Items)
{
    public bool IsSeriesFolder => Series is not null;
}

/// <summary>
/// Puts the recommendations in the order to show them: a book of a series is shown as the folder that holds it
/// (the server knows the series, not its folder), once for all the volumes recommended from it.
/// </summary>
public static class RecommendationShelf
{
    /// <param name="exists">The archive is on this computer (others are left out).</param>
    /// <param name="isSeriesFolder">
    /// The folder can stand for a series: it holds the volumes and not other folders (a folder with subfolders is
    /// rather an author's, with this one book put directly in it).
    /// </param>
    public static List<RecommendationShelfItem> Arrange(
        IEnumerable<Recommendation> recommendations, Func<string, bool> exists, Func<string, bool> isSeriesFolder)
    {
        var shelf = new List<RecommendationShelfItem>();
        var folders = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var verdicts = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in recommendations)
        {
            if (!System.IO.Path.IsPathFullyQualified(item.Path) || !seen.Add(item.Path) || !exists(item.Path)) continue;
            var folder = item.Series is null ? null : System.IO.Path.GetDirectoryName(item.Path.TrimEnd('\\'));
            if (folder is not null && System.IO.Path.GetDirectoryName(folder) is not null && IsSeries(folder))
            {
                if (folders.TryGetValue(folder, out var at))
                {
                    shelf[at] = shelf[at] with { Items = [.. shelf[at].Items, item] };
                }
                else
                {
                    folders[folder] = shelf.Count;
                    shelf.Add(new RecommendationShelfItem(folder, item.Series, [item]));
                }
                continue;
            }
            shelf.Add(new RecommendationShelfItem(item.Path, null, [item]));
        }
        return shelf;

        bool IsSeries(string folder)
        {
            if (!verdicts.TryGetValue(folder, out var verdict)) verdicts[folder] = verdict = isSeriesFolder(folder);
            return verdict;
        }
    }

    /// <summary>Why the thumbnail is recommended, for its tooltip and the status bar.</summary>
    public static string Note(RecommendationShelfItem shelfItem)
    {
        if (shelfItem.Series is not { } series) return shelfItem.Items[0].Reason;
        var books = shelfItem.Items
            .Select(i => string.IsNullOrEmpty(i.Reason) ? i.Title : $"{i.Title}（{i.Reason}）")
            .Distinct();
        var volumes = series.Volumes > 0 ? $" 全 {series.Volumes} 冊" : "";
        return $"シリーズ「{series.Title}」{volumes}: " + string.Join("、", books);
    }
}
