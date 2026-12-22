using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Leaflet.App.Reading;
using Leaflet.App.Thumbnails;
using Leaflet.Core.Books;
using Leaflet.Core.Reading;
using Leaflet.Core.Settings;
using Leaflet.Core.Viewing;

namespace Leaflet.App;

/// <summary>
/// The reading server (docs/05-reading-server.md): what is read is reported to it, and the "おすすめ" button
/// next to the address bar shows the books it recommends in the thumbnail list. Only archives are reported. A server that is down
/// does not get in the way of reading: what could not be sent is dropped.
/// </summary>
public partial class MainWindow
{
    private const int RecommendationCount = 48;

    /// <summary>Reports are sent at most this often while a book is read (and when it is closed).</summary>
    private static readonly TimeSpan ReadingSendInterval = TimeSpan.FromSeconds(15);

    private readonly ReadingTracker _reading = new();
    private ReadingServerClient? _readingServer;
    private DispatcherTimer? _readingTimer;

    /// <summary>The reports being sent, one after another.</summary>
    private Task _readingSend = Task.CompletedTask;

    private void StartReadingServer()
    {
        _readingServer = null;
        if (_settings.ReadingServer is { } options)
        {
            try
            {
                _readingServer = new ReadingServerClient(options);
            }
            catch (ReadingServerException ex)
            {
                Trace.TraceWarning("読書記録サーバー: " + ex.Message);
            }
        }
        RecommendButton.Visibility = _readingServer is null ? Visibility.Collapsed : Visibility.Visible;
        RecommendButton.ContextMenu ??= RecommendMenu();
        if (_readingServer is not null && _readingTimer is null)
        {
            _readingTimer = new DispatcherTimer { Interval = ReadingSendInterval };
            _readingTimer.Tick += (_, _) => SendReading();
            _readingTimer.Start();
        }
    }

    private void NoteReading(IBook book, Spread spread)
    {
        if (_readingServer is null || !FileTypes.IsArchive(book.Path)) return;
        _reading.Shown(book.Path, spread.First, spread.Last);
        if (_reading.HasNewOpening) SendReading();  // the opening is told at once, the pages every few seconds
    }

    private void CloseReading()
    {
        _reading.Close();
        SendReading();
    }

    /// <summary>The window closes: what is left is sent, waiting a little for it.</summary>
    private void FinishReading()
    {
        _reading.Close();
        SendReading();
        try
        {
            _readingSend.Wait(TimeSpan.FromSeconds(3));
        }
        catch (AggregateException)
        {
        }
    }

    private void SendReading()
    {
        var reports = _reading.Take();
        if (_readingServer is not { } client || reports.Count == 0) return;
        var previous = _readingSend;
        _readingSend = Task.Run(async () =>
        {
            await previous.ConfigureAwait(false);
            foreach (var report in reports)
            {
                try
                {
                    await client.ReportAsync(report).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is ReadingServerException or ObjectDisposedException)
                {
                    Trace.TraceWarning("読書記録サーバー: " + ex.Message);
                }
            }
        });
    }

    private void ReadingServer_Click(object sender, RoutedEventArgs e) => EditReadingServer();

    /// <summary>Asks for the reading server. True when one is set afterwards.</summary>
    private bool EditReadingServer()
    {
        if (!ReadingServerDialog.Ask(this, _settings.ReadingServer, out var options)) return _readingServer is not null;
        // What was read so far goes to the server it was read for.
        _reading.Close();
        SendReading();
        var old = _readingServer;
        _readingSend = _readingSend.ContinueWith(_ => old?.Dispose(), TaskScheduler.Default);
        _settings.ReadingServer = options;
        StartReadingServer();
        StatusText.Text = options is null ? "読書記録サーバーとの連携をやめました" : "読書記録サーバーと連携します: " + options.Url;
        return _readingServer is not null;
    }

    // ---- Recommendations ----------------------------------------------------------------------
    //
    // The button shows the books the server recommends in the thumbnail list, like the results of a search:
    // Enter opens one, Esc on the book comes back to them, and Esc on them goes to the folder of the one
    // selected. Pressing the button while they are shown asks for others. Books that are not on this
    // computer (any more) are left out. A volume of a series (the server says which) is shown as the folder
    // that holds it, once for all its volumes recommended; Enter on it browses the folder, with the volume
    // recommended first selected, and Esc in that folder comes back to the recommendations (as long as the
    // folder is shown, or a book is read from it).

    /// <summary>The recommendations shown, or kept while a book opened from them is read. Null when there are none.</summary>
    private RecommendState? _recommend;

    /// <param name="Root">The folder the list stands for (the one shown before), for what needs a folder (Ctrl+F, the settings).</param>
    private sealed record RecommendState(string Root, IReadOnlyList<Recommendation> Items);

    /// <summary>The recommendations are on screen (not only kept for coming back from a book).</summary>
    private bool IsRecommendShown => _recommend is not null && _thumbnailFolder is not null;

    /// <summary>
    /// The folder of a series opened from the recommendations, with them, for Esc to come back to them.
    /// Forgotten when another folder is shown (<see cref="ListFolderAsync"/>) or the recommendations are.
    /// </summary>
    private SeriesFromRecommend? _seriesFromRecommend;

    private sealed record SeriesFromRecommend(RecommendState State, string Folder);

    /// <summary>The folder of a series opened from the recommendations is on screen.</summary>
    private bool IsRecommendedSeriesShown =>
        _seriesFromRecommend is { } series && _thumbnailFolder is { } shown && !IsFoundShown && AppSettings.SameLocation(series.Folder, shown);

    /// <summary>The thumbnail list shows results (of a search or recommendations), not a folder's contents.</summary>
    private bool IsFoundShown => IsSearchShown || IsRecommendShown;

    private async void Recommend_Click(object sender, RoutedEventArgs e)
    {
        if (_readingServer is null && !EditReadingServer()) return;
        await ShowRecommendationsAsync();
    }

    /// <summary>Asks the server for recommendations and shows them as thumbnails.</summary>
    private async Task ShowRecommendationsAsync()
    {
        if (_readingServer is not { } client) return;
        var root = _recommend?.Root ?? SearchRoot();
        var focus = Thumbs.IsKeyboardFocusWithin || Viewer.IsKeyboardFocusWithin;
        var version = BeginRecommendations(root ?? "", focus).Version;
        StatusText.Text = "おすすめを読み込んでいます…";
        IReadOnlyList<Recommendation> items;
        try
        {
            items = await client.GetRecommendationsAsync(RecommendationCount);
        }
        catch (Exception ex) when (ex is ReadingServerException or ObjectDisposedException)
        {
            if (version != _thumbnailVersion) return;
            FillThumbnails([], null, focus, version, "おすすめを読めません: " + ex.Message);
            PageStatus.Text = "";
            return;
        }
        if (version != _thumbnailVersion) return;
        if (root is null)
        {
            root = items.Select(i => Path.GetDirectoryName(i.Path)).FirstOrDefault(d => d is not null) ?? "";
            _thumbnailFolder = root;
        }
        var state = new RecommendState(root, items);
        _recommend = state;
        await FillRecommendationsAsync(state, select: null, focus, version);
    }

    /// <summary>Shows the recommendations kept (coming back from a book opened from them), with <paramref name="select"/> selected.</summary>
    private async Task ShowKeptRecommendationsAsync(RecommendState state, string? select)
    {
        _recommend = state;
        var version = BeginRecommendations(state.Root, focus: true).Version;
        await FillRecommendationsAsync(state, select, focus: true, version);
    }

    private (int Version, bool Focus) BeginRecommendations(string root, bool focus)
    {
        _seriesFromRecommend = null;
        var kept = _recommend;
        EndSearch();  // which forgets the recommendations too
        _recommend = kept;
        var begun = BeginThumbnails(root, focus);
        WatchShownFolder(null);
        Title = "Leaflet - おすすめ";
        ShowAddressLabel("おすすめ");
        return begun;
    }

    private async Task FillRecommendationsAsync(RecommendState state, string? select, bool focus, int version)
    {
        // Only the books on this computer: the server may know of books on a drive that is not here.
        // A volume of a series is shown as the folder of the series.
        var shelf = await Task.Run(() => RecommendationShelf.Arrange(state.Items, File.Exists, IsSeriesFolder));
        if (version != _thumbnailVersion) return;
        var (lastPage, marked) = ReadingMarks();
        var items = shelf
            .Select(entry => entry.IsSeriesFolder
                ? new ThumbnailItem(new DirectoryInfo(entry.Path), lastPage(entry.Path), marked(entry.Path))
                {
                    Note = RecommendationShelf.Note(entry),
                    SelectInside = entry.Items[0].Path,
                }
                : new ThumbnailItem(new FileInfo(entry.Path), lastPage(entry.Path), marked(entry.Path)) { Note = RecommendationShelf.Note(entry) })
            .ToList();
        FillThumbnails(items, select, focus, version, "おすすめできる書庫がありません");
        var shown = shelf.Sum(e => e.Items.Count);
        var missing = state.Items.Select(i => i.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() - shown;
        var series = shelf.Count(e => e.IsSeriesFolder);
        var count = series > 0 ? $"{items.Count} 件（シリーズ {series}）" : $"{items.Count} 冊";
        PageStatus.Text = missing > 0 ? $"{count}（見つからない {missing} 冊を除く）" : count;
    }

    /// <summary>The folder holds no other folders, so it can stand for the series of a book in it.</summary>
    private static bool IsSeriesFolder(string folder)
    {
        try
        {
            return !Directory.EnumerateDirectories(folder).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    /// <summary>Esc in the folder of a series opened from the recommendations: back to them, with the folder selected.</summary>
    private async Task BackToRecommendationsAsync()
    {
        if (_seriesFromRecommend is not { } series) return;
        await ShowKeptRecommendationsAsync(series.State, select: series.Folder);
    }

    /// <summary>Esc on the recommendations: the folder of the book selected, with it selected (or the folder shown before).</summary>
    private async Task CloseRecommendationsAsync()
    {
        if (_recommend is not { } state) return;
        var selected = (Thumbs.SelectedItem as ThumbnailItem)?.Path;
        EndSearch();
        var folder = selected is null ? null : Path.GetDirectoryName(selected);
        if (folder is not null) await BrowseFolderAsync(folder, selected, focus: true);
        else if (state.Root.Length > 0) await BrowseFolderAsync(state.Root, select: null, focus: true);
    }

    /// <summary>The menu of the button (a right-click): the server's own pages and its settings.</summary>
    private ContextMenu RecommendMenu()
    {
        var menu = new ContextMenu();
        var again = new MenuItem { Header = "別のおすすめ(_R)" };
        again.Click += async (_, _) => await ShowRecommendationsAsync();
        menu.Items.Add(again);
        var browser = new MenuItem { Header = "ブラウザーで開く(_B)" };
        browser.Click += (_, _) =>
        {
            if (_readingServer is { } client) OpenInBrowser(client.BaseUri);
        };
        menu.Items.Add(browser);
        menu.Items.Add(new Separator());
        var setup = new MenuItem { Header = "読書記録サーバーとの連携(_L)..." };
        setup.Click += (_, _) => EditReadingServer();
        menu.Items.Add(setup);
        return menu;
    }

    private void OpenInBrowser(Uri uri)
    {
        try
        {
            using var _ = Process.Start(new ProcessStartInfo(uri.ToString()) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            StatusText.Text = "ブラウザーで開けません: " + ex.Message;
        }
    }
}
