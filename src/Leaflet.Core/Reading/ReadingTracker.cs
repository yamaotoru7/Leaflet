namespace Leaflet.Core.Reading;

/// <summary>What to tell the reading server about a book: it was opened, and how many more pages were shown.</summary>
public sealed record ReadingReport(string Path, bool Opened, int Pages);

/// <summary>
/// Counts what is read, for the reading server: each time a book is opened, and the pages shown while it is
/// open (each page once per opening). <see cref="Take"/> hands over what has not been reported yet.
/// </summary>
public sealed class ReadingTracker
{
    private readonly List<ReadingReport> _pending = [];
    private readonly HashSet<int> _seen = [];
    private string? _path;
    private bool _openReported;
    private int _unreported;

    /// <summary>The book open now, or null.</summary>
    public string? Current => _path;

    /// <summary>
    /// Pages <paramref name="first"/> to <paramref name="last"/> of the book at <paramref name="path"/> are on screen.
    /// Another book than the last one counts as a new opening.
    /// </summary>
    public void Shown(string path, int first, int last)
    {
        if (_path is null || !string.Equals(_path, path, StringComparison.OrdinalIgnoreCase))
        {
            Close();
            _path = path;
        }
        for (var i = first; i <= last; i++)
        {
            if (_seen.Add(i)) _unreported++;
        }
    }

    /// <summary>The book was closed: reopening it counts as a new opening.</summary>
    public void Close()
    {
        if (_path is not null && Report() is { } report) _pending.Add(report);
        _path = null;
        _seen.Clear();
        _openReported = false;
        _unreported = 0;
    }

    /// <summary>True when the open book's opening has not been reported yet (it is reported at once).</summary>
    public bool HasNewOpening => _path is not null && !_openReported;

    /// <summary>Everything not reported yet, oldest first. It is not handed over again.</summary>
    public IReadOnlyList<ReadingReport> Take()
    {
        var reports = new List<ReadingReport>(_pending);
        _pending.Clear();
        if (_path is not null && Report() is { } report) reports.Add(report);
        return reports;
    }

    private ReadingReport? Report()
    {
        if (_openReported && _unreported == 0) return null;
        var report = new ReadingReport(_path!, !_openReported, _unreported);
        _openReported = true;
        _unreported = 0;
        return report;
    }
}
