using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Leaflet.App.Controls;
using Leaflet.App.Imaging;
using Leaflet.App.Thumbnails;
using Leaflet.App.Tree;
using Leaflet.App.Updates;
using Leaflet.Core.Updates;
using System.Net.Http;
using System.Runtime.InteropServices;
using Leaflet.Core.Books;
using Leaflet.Core.Search;
using Leaflet.Core.Settings;
using Leaflet.Core.Thumbnails;
using Leaflet.Core.Viewing;
using Microsoft.Win32;

namespace Leaflet.App;

public partial class MainWindow : Window
{
    /// <summary>Pages decoded ahead of and behind the current spread (Leeyes: 4 and 4).</summary>
    private const int PrefetchAhead = 4;
    private const int PrefetchBehind = 4;

    private readonly SemaphoreSlim _navigation = new(1);
    private readonly FolderTreeModel _tree = new();
    private int _queuedMoves;
    private bool _switchingBook;

    /// <summary>Reading past the last page opens the next book (Leeyes: [MOVE] LastFileMove=1).</summary>
    private bool _moveToNextBook = true;
    private PageCache? _cache;
    private List<PageItem> _items = [];
    private Spread _spread;
    private int _wheelDelta;

    /// <summary>
    /// Turning past the end (or start) of a book moves to the next (or previous) one only after the page turns
    /// have paused this long, so a fast wheel or a held key stops at the last page instead of running into the next book.
    /// </summary>
    private const long BookChangePauseMs = 500;

    /// <summary>When the last page turn (wheel or key) was asked for, in <see cref="Environment.TickCount64"/>.</summary>
    private long _lastTurnRequest = long.MinValue / 2;

    private PageMode _mode = PageMode.Auto;
    private bool _coverSingle;
    private LayoutOptions _layout = new();

    private bool _isFullScreen;
    private GridLength _leftWidth;
    private WindowState _restoreState;

    /// <summary>
    /// %LOCALAPPDATA%\Leaflet\settings.json. The LEAFLET_SETTINGS environment variable points elsewhere,
    /// so that a development build can be tried without touching the settings of the installed app.
    /// </summary>
    private static readonly string SettingsPath = AppLog.SettingsPath;

    /// <summary>Why the window is closing, for the log (<see cref="AppLog"/>); null until a reason is known.</summary>
    private string? _closeReason;

    private readonly AppSettings _settings;
    private readonly string? _settingsError;

    private ReleaseInfo? _availableUpdate;
    private bool _checkingUpdate;

    private readonly ThumbnailLoader _thumbnails;

    /// <summary>The folder the thumbnail list shows, or null when the list is hidden.</summary>
    private string? _thumbnailFolder;

    /// <summary>Counts the folders shown in the thumbnail list, so that a slow listing of an old one is dropped.</summary>
    private int _thumbnailVersion;

    /// <summary>
    /// How to show a folder that is being selected in the tree on behalf of the thumbnail list.
    /// With <paramref name="Search"/>, the folder shows that search instead of its own contents.
    /// </summary>
    private sealed record ThumbnailRequest(string Folder, string? Select, bool Focus, SearchState? Search = null);

    /// <summary>A search (Ctrl+F) of the names under <paramref name="Root"/>.</summary>
    private sealed record SearchState(string Root, string Query);

    /// <summary>
    /// The search shown in the thumbnail list, or kept while a book found by it is read, so that going back
    /// to the shelf comes back to it. Null when there is none.
    /// </summary>
    private SearchState? _search;

    /// <summary>The folder indexes the search reads (docs/03-search.md).</summary>
    private readonly FolderSearchCache _folderSearch;

    /// <summary>The walk of the folders being read for the search, and the folder it reads.</summary>
    private Task<FolderIndex?>? _walkTask;
    private string? _walkRoot;
    private CancellationTokenSource? _walkCancel;

    /// <summary>Waits for the typing to pause before searching.</summary>
    private DispatcherTimer? _searchTimer;
    private bool _settingSearchText;

    /// <summary>Set while a book found by the search is being opened, so that the search is kept.</summary>
    private bool _openingFromSearch;

    /// <summary>
    /// The book opened from the results (of a search or recommendations). Selected on coming back to them when
    /// the book read last, reached by turning the pages on from it, is not one of them.
    /// </summary>
    private string? _openedFromFound;

    /// <summary>At most this many results are shown.</summary>
    private const int SearchLimit = 1000;

    /// <summary>The search results are on screen (not only kept for coming back from a book).</summary>
    private bool IsSearchShown => _search is not null && _thumbnailFolder is not null;

    private ThumbnailRequest? _thumbnailRequest;

    private static readonly int[] ThumbnailSizes = [120, 180, 240];

    public MainWindow()
    {
        InitializeComponent();
        // The disk cache of the thumbnails sits next to the settings (a development build keeps its own).
        var settingsFolder = Path.GetDirectoryName(Path.GetFullPath(SettingsPath))!;
        var thumbnailStore = new ThumbnailStore(Path.Combine(settingsFolder, "Thumbnails"));
        _thumbnails = new ThumbnailLoader(Dispatcher, thumbnailStore);
        _ = Task.Run(thumbnailStore.Prune);
        // The folder indexes of the search sit there too. One read in the last 10 minutes is not read again.
        _folderSearch = new FolderSearchCache(new FolderIndexStore(Path.Combine(settingsFolder, "SearchIndex")), TimeSpan.FromMinutes(10));
        try
        {
            _settings = AppSettings.Load(SettingsPath);
        }
        catch (Exception ex)
        {
            // Broken settings: start with the defaults and say so, rather than refusing to start.
            _settings = new AppSettings();
            _settingsError = "設定を読めなかったため、既定の設定で起動しました: " + ex.Message;
        }
        ApplySettings();
        StartReadingServer();
        Closing += (_, _) => AppLog.Write("ウィンドウを閉じます: " + (_closeReason ?? "理由不明"));
        Closing += (_, _) => SaveSettings();
        Closing += (_, _) => FinishReading();
        Loaded += OnLoaded;
        PreviewKeyDown += OnPreviewKeyDown;
        PreviewMouseMove += OnPreviewMouseMove;
        PreviewMouseDown += OnPreviewMouseDown;
        Drop += OnDrop;
        Viewer.Rendered += (_, _) => UpdateTitle();
        Viewer.SelectionChanged += Viewer_SelectionChanged;
        Closed += (_, _) => _cache?.Dispose();
        SourceInitialized += (_, _) => HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(WndProc);
        // A drive can come or go while the window is not looking (e.g. a network drive mapped elsewhere).
        Activated += (_, _) =>
        {
            if (_tree.Roots.Count > 0 && _tree.DrivesChanged()) _ = _tree.RefreshDrivesAsync();
        };
    }

    private const int WM_DEVICECHANGE = 0x0219;
    private const int WM_CLOSE = 0x0010;
    private const int WM_QUERYENDSESSION = 0x0011;
    private const int WM_SYSCOMMAND = 0x0112;
    private const int SC_CLOSE = 0xF060;

    private DispatcherTimer? _driveTimer;

    /// <summary>A drive or a disc was added or removed: list the drives once the burst of messages settles.</summary>
    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        // The × button, Alt+F4 and the taskbar close through the system menu; a bare WM_CLOSE comes from
        // another program (or the installer of an update).
        if (msg == WM_SYSCOMMAND && ((int)wParam & 0xFFF0) == SC_CLOSE) _closeReason ??= "× ボタン、Alt+F4 またはタスクバー";
        else if (msg == WM_CLOSE) _closeReason ??= "ほかのプログラムから閉じる指示（WM_CLOSE）";
        else if (msg == WM_QUERYENDSESSION) _closeReason ??= "Windows の終了・サインアウト";
        if (msg == WM_DEVICECHANGE && _tree.Roots.Count > 0)
        {
            if (_driveTimer is null)
            {
                _driveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                _driveTimer.Tick += (_, _) =>
                {
                    _driveTimer.Stop();
                    _ = _tree.RefreshDrivesAsync();
                };
            }
            _driveTimer.Stop();
            _driveTimer.Start();
        }
        return 0;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Viewer.Focus();
        FolderTree.ItemsSource = _tree.Roots;
        await _tree.LoadDrivesAsync();
        if (_settingsError is not null) StatusText.Text = _settingsError;
        var args = Environment.GetCommandLineArgs();
        CheckForUpdatesOnStartup();
        if (args.Length > 1) await OpenOrBrowseAsync(args[1], focus: false);
        else if (_settings.LastLocation is { } last && _settings.LastLocationIsFolder) await BrowseFolderAsync(last, select: null, focus: false);
        else if (_settings.LastLocation is { } book) await OpenAsync(book);
    }

    // ---- Updates ----------------------------------------------------------------------------

    /// <summary>The installed copy checks the GitHub releases at most once per Updater.Interval, without dialogs.</summary>
    private async void CheckForUpdatesOnStartup()
    {
        if (!_settings.CheckForUpdates || !InstalledCopy.IsThisOne || !Updater.IsDue(_settings.LastUpdateCheck, DateTimeOffset.Now)) return;
        await Task.Delay(TimeSpan.FromSeconds(5));
        await CheckForUpdatesAsync(interactive: false);
    }

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_availableUpdate is { } known) OfferUpdate(known);
        else await CheckForUpdatesAsync(interactive: true);
    }

    private void UpdateAvailable_Click(object sender, RoutedEventArgs e)
    {
        if (_availableUpdate is { } known) OfferUpdate(known);
    }

    private async Task CheckForUpdatesAsync(bool interactive)
    {
        if (_checkingUpdate) return;
        _checkingUpdate = true;
        CheckUpdateMenu.IsEnabled = false;
        if (interactive) StatusText.Text = "更新を確認しています…";
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var latest = await Updater.GetLatestAsync(timeout.Token);
            _settings.LastUpdateCheck = DateTimeOffset.Now;
            if (latest is not null && Updater.IsNewer(latest, Updater.CurrentVersion))
            {
                latest = await Updater.WithNotesSinceAsync(latest, Updater.CurrentVersion, timeout.Token);
                _availableUpdate = latest;
                UpdateAvailableMenu.Header = $"{latest.Version} に更新(_N)";
                UpdateAvailableMenu.ToolTip = $"Leaflet {latest.Version} があります（現在 {Updater.CurrentVersion}）。";
                UpdateAvailableMenu.Visibility = Visibility.Visible;
                if (interactive) OfferUpdate(latest);
            }
            else if (interactive)
            {
                MessageBox.Show(this, $"Leaflet {Updater.CurrentVersion} は最新です。", "更新の確認", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        // A connection lost while reading the response surfaces as HttpIOException (an IOException).
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException or System.Text.Json.JsonException)
        {
            System.Diagnostics.Trace.TraceWarning($"更新を確認できませんでした。 {error}");
            if (interactive)
            {
                MessageBox.Show(this, $"更新を確認できませんでした。\n{error.Message}", "更新の確認", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        finally
        {
            _checkingUpdate = false;
            CheckUpdateMenu.IsEnabled = true;
            if (interactive && StatusText.Text == "更新を確認しています…") StatusText.Text = "";
        }
    }

    private void OfferUpdate(ReleaseInfo release)
    {
        var dialog = new UpdateWindow(release) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.InstallerPath is not { } installer) return;
        try
        {
            InstalledCopy.StartInstaller(installer, Path.GetDirectoryName(Path.GetFullPath(SettingsPath))!);
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, $"インストーラーを起動できませんでした。\n{error.Message}", "更新", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        // Settings (and where the book was left) are saved on closing; the installer relaunches the app.
        _closeReason = "更新をインストールするため";
        Close();
    }

    private void ReleasesPage_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Updater.ReleasesPage) { UseShellExecute = true });
        }
        catch (Exception error)
        {
            StatusText.Text = $"ブラウザーを開けませんでした: {error.Message}";
        }
    }

    private void About_Click(object sender, RoutedEventArgs e) =>
        MessageBox.Show(this, $"Leaflet {Updater.CurrentVersion}\n\nマンガ・画像ビューアー\n{Updater.ReleasesPage}",
            "Leaflet について", MessageBoxButton.OK, MessageBoxImage.Information);

    // ---- Settings ---------------------------------------------------------------------------

    private void ApplySettings()
    {
        _mode = _settings.Mode;
        _coverSingle = _settings.CoverSingle;
        _layout = _settings.Layout;
        _moveToNextBook = _settings.MoveToNextBook;
        FolderListing.HideAuthors = _settings.HideAuthorInAuthorFolder;
        HideAuthorMenu.IsChecked = FolderListing.HideAuthors;
        Viewer.Options = _layout;
        if (Enum.TryParse<BitmapScalingMode>(_settings.Scaling, out var scaling)) Viewer.ScalingMode = scaling;
        SetThumbnailSize(_settings.ThumbnailSize);
        LeftColumn.Width = new GridLength(Math.Max(120, _settings.LeftPaneWidth));
        var share = Math.Clamp(_settings.TreeShare, 0.1, 0.9);
        TreeRow.Height = new GridLength(share, GridUnitType.Star);
        ListRow.Height = new GridLength(1 - share, GridUnitType.Star);

        if (_settings.Window is { } w && IsOnScreen(w))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = w.Left;
            Top = w.Top;
            Width = w.Width;
            Height = w.Height;
            if (w.Maximized) WindowState = WindowState.Maximized;
        }
    }

    /// <summary>A saved window position on a monitor that is gone would put the window out of reach.</summary>
    private static bool IsOnScreen(WindowPlacement w) =>
        w.Width >= 200 && w.Height >= 150
        && w.Left + 100 < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth
        && w.Top + 50 < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight
        && w.Left + w.Width - 100 > SystemParameters.VirtualScreenLeft
        && w.Top >= SystemParameters.VirtualScreenTop - 20;

    private void SaveSettings()
    {
        _settings.Mode = _mode;
        _settings.CoverSingle = _coverSingle;
        _settings.Layout = _layout;
        _settings.MoveToNextBook = _moveToNextBook;
        _settings.HideAuthorInAuthorFolder = FolderListing.HideAuthors;
        _settings.Scaling = Viewer.ScalingMode.ToString();
        _settings.ThumbnailSize = _thumbnailSize;
        if (!_isFullScreen)
        {
            _settings.LeftPaneWidth = LeftColumn.ActualWidth;
            var total = TreeRow.ActualHeight + ListRow.ActualHeight;
            if (total > 0) _settings.TreeShare = TreeRow.ActualHeight / total;
            var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
            _settings.Window = new WindowPlacement(bounds.Left, bounds.Top, bounds.Width, bounds.Height, WindowState == WindowState.Maximized);
        }
        _settings.LastLocation = _cache?.Book.Location ?? _thumbnailFolder;
        _settings.LastLocationIsFolder = _cache is null && _thumbnailFolder is not null;
        try
        {
            _settings.Save(SettingsPath);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "設定を保存できませんでした: " + ex.Message, "Leaflet", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ---- Folder tree ------------------------------------------------------------------------

    private async void FolderTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is not TreeNode node) return;
        // Selecting the node of the open book (when the tree follows the book) must not reopen it.
        if (_cache is not null && string.Equals(node.Path, _cache.Book.Location, StringComparison.OrdinalIgnoreCase)) return;
        switch (node.Kind)
        {
            case NodeKind.Archive or NodeKind.ArchiveFolder:
                await OpenAsync(node.Path, revealInTree: false);
                break;
            case NodeKind.Folder or NodeKind.Drive when node.Path.Length > 0:
                // A folder closes the book that is open and shows its subfolders, archives and images as thumbnails,
                // even when it holds images: an image (a double-click, Enter) opens the folder as a book at it.
                var request = _thumbnailRequest is { } r && AppSettings.SameLocation(r.Folder, node.Path) ? r : null;
                _thumbnailRequest = null;
                if (request?.Search is { } search) await ShowSearchAsync(search, request.Select, request.Focus);
                else await ShowThumbnailsAsync(node.Path, request?.Select, request?.Focus ?? false);
                break;
        }
    }

    private void FolderTreeItem_Selected(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is TreeViewItem item) item.BringIntoView();
    }

    /// <summary>
    /// F5: lists the selected folder again (with the expanded folders under it) and the drives.
    /// For a node inside an archive, or a folder that is gone, the nearest folder above it is listed.
    /// With nothing selected, every expanded root is listed.
    /// </summary>
    private async Task RefreshTreeAsync()
    {
        var refreshing = _tree.RefreshDrivesAsync();
        var node = FolderTree.SelectedItem as TreeNode;
        // Directory.Exists can be slow on a share that is gone: ask in the background.
        while (node is not null && (node.Kind is NodeKind.Archive or NodeKind.ArchiveFolder || !await Task.Run(() => Directory.Exists(node.Path))))
        {
            node = node.Parent;
        }
        if (node is not null)
        {
            await node.RefreshExpandedAsync();
        }
        else
        {
            foreach (var root in _tree.Roots.ToList())
            {
                if (root.IsExpanded) await root.RefreshExpandedAsync();
            }
        }
        await refreshing;
    }

    /// <summary>Expands the tree to the open book and selects it.</summary>
    private async Task RevealInTree(string location)
    {
        var node = await _tree.RevealAsync(location);
        if (node is not null) node.IsSelected = true;
    }

    // ---- Thumbnails -------------------------------------------------------------------------
    //
    // A folder shows its subfolders, archives and images as thumbnails in place of the image
    // (docs/02-thumbnails.md). The list follows the tree: opening a folder in it selects that folder in
    // the tree, which then shows the folder's thumbnails. Opening an image opens its folder as a book.

    private int _thumbnailSize = 180;
    private bool _thumbnailRequestQueued;

    /// <summary>Shows the thumbnails of <paramref name="folder"/> in place of the image, closing the open book.</summary>
    /// <param name="select">The item to select (the folder that was left by going up), or null for the first.</param>
    /// <param name="focus">Give the list the focus (when moving inside it); otherwise the focus stays, e.g. in the tree.</param>
    private async Task ShowThumbnailsAsync(string folder, string? select, bool focus)
    {
        EndSearch();
        await ListFolderAsync(folder, select, focus);
    }

    /// <summary>
    /// Closes the book and turns the image area into the thumbnail list of <paramref name="folder"/>.
    /// Returns the number that tells whether the list still shows this, and whether to focus it.
    /// </summary>
    private (int Version, bool Focus) BeginThumbnails(string folder, bool focus)
    {
        CloseBook(folder);
        var version = ++_thumbnailVersion;
        _thumbnailFolder = folder;
        _thumbnails.Clear();
        ShowAddress(folder);
        Title = "Leaflet - " + folder;
        var hadFocus = Viewer.IsKeyboardFocusWithin;
        Viewer.Visibility = Visibility.Collapsed;
        Thumbs.Visibility = Visibility.Visible;
        SearchBar.Visibility = _search is null ? Visibility.Collapsed : Visibility.Visible;
        return (version, focus || hadFocus);  // the focus was on the image, which is gone
    }

    /// <summary>The subfolders and files of <paramref name="folder"/> as thumbnails.</summary>
    private async Task ListFolderAsync(string folder, string? select, bool focus)
    {
        // Another folder than the series opened from the recommendations: Esc no longer goes back to them.
        if (_seriesFromRecommend is { } series && !AppSettings.SameLocation(series.Folder, folder)) _seriesFromRecommend = null;
        (var version, focus) = BeginThumbnails(folder, focus);
        WatchShownFolder(folder);
        StatusText.Text = "読み込んでいます: " + folder;

        List<FileSystemInfo> children;
        try
        {
            children = await Task.Run(() => FolderListing.Entries(folder));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            if (version != _thumbnailVersion) return;
            Thumbs.ItemsSource = null;
            FileList.ItemsSource = null;
            PageStatus.Text = "";
            StatusText.Text = "開けません: " + ex.Message;
            return;
        }
        if (version != _thumbnailVersion) return;

        var (lastPage, marked) = ReadingMarks();
        var items = children.Select(c => new ThumbnailItem(c, lastPage(c.FullName), marked(c.FullName))).ToList();
        FillThumbnails(items, select, focus, version, "フォルダーは空です");
        PageStatus.Text = $"{items.Count} 個";
    }

    /// <summary>
    /// Where each book was left and whether it has bookmarks, by path, for the bar and the star on the thumbnails.
    /// </summary>
    private (Func<string, int?> LastPage, Func<string, bool> Marked) ReadingMarks()
    {
        var lastPages = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var position in _settings.Positions) lastPages.TryAdd(position.Location.TrimEnd('\\'), position.PageIndex);
        var marked = _settings.Bookmarks.Select(b => b.Location.TrimEnd('\\')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (path => lastPages.TryGetValue(path, out var page) ? page : null, marked.Contains);
    }

    /// <summary>Puts <paramref name="items"/> in the thumbnail list and the file list, and selects one.</summary>
    /// <param name="select">The item to select, or null for the first.</param>
    /// <param name="none">The status when there are no items.</param>
    private void FillThumbnails(List<ThumbnailItem> items, string? select, bool focus, int version, string none)
    {
        Thumbs.ItemsSource = items;
        // The file list shows the same items, and the two keep the same ones selected.
        FileList.ItemsSource = items;
        MarkCut();
        SizeStatus.Text = "";
        StatusText.Text = items.Count == 0 ? none : "";
        ThumbnailItem? Item(string? path) => path is null ? null : items.FirstOrDefault(i => AppSettings.SameLocation(i.Path, path));
        var selected = Item(select) ?? (IsFoundShown && select is not null ? Item(_openedFromFound) : null) ?? items.FirstOrDefault();
        _openedFromFound = null;
        Thumbs.SelectedItem = selected;
        Thumbs.UpdateLayout();
        if (selected is not null) Thumbs.ScrollIntoView(selected);
        if (focus)
        {
            // The arrow keys go on from the item that has the focus: wait for the items to be laid out.
            Thumbs.Focus();
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (version == _thumbnailVersion) FocusInside(Thumbs);
            });
        }
        RequestVisibleThumbnails();
    }

    /// <summary>Hides the thumbnail list (a book is being shown).</summary>
    private void HideThumbnails()
    {
        if (_thumbnailFolder is null) return;
        var hadFocus = Thumbs.IsKeyboardFocusWithin;
        _thumbnailFolder = null;
        _thumbnailVersion++;
        _thumbnails.Clear();
        SearchBar.Visibility = Visibility.Collapsed;  // the search is kept to come back to (see _search)
        WatchShownFolder(null);
        Thumbs.Visibility = Visibility.Collapsed;
        Thumbs.ItemsSource = null;
        Viewer.Visibility = Visibility.Visible;
        if (hadFocus) Viewer.Focus();
    }

    /// <summary>
    /// Moves the tree to <paramref name="folder"/>, which then shows its thumbnails.
    /// </summary>
    /// <param name="search">Show this search of the folder instead of its contents.</param>
    private async Task BrowseFolderAsync(string folder, string? select, bool focus, SearchState? search = null)
    {
        if (FolderTree.SelectedItem is TreeNode current && AppSettings.SameLocation(current.Path, folder))
        {
            // Already selected: the tree would not report a change.
            await (search is null ? ShowThumbnailsAsync(folder, select, focus) : ShowSearchAsync(search, select, focus));
            return;
        }
        _thumbnailRequest = new ThumbnailRequest(folder, select, focus, search);
        var node = await _tree.RevealAsync(folder);
        if (node is null || !AppSettings.SameLocation(node.Path, folder))
        {
            // Not in the tree (under a hidden system folder, say): show it all the same.
            _thumbnailRequest = null;
            await (search is null ? ShowThumbnailsAsync(folder, select, focus) : ShowSearchAsync(search, select, focus));
            return;
        }
        node.IsSelected = true;
    }

    private async Task OpenThumbnailAsync(ThumbnailItem item)
    {
        if (item.IsUnsupported)
        {
            await OpenWithDefaultAppAsync(item.Path);
            return;
        }
        // An archive found by the search (or recommended) opens with the search kept, so that going back
        // comes back to it. A folder is browsed as usual, which ends the search.
        if (IsSearchShown) _settings.RememberSearch(_search!.Query);  // the words found something worth opening
        if (IsFoundShown && item.IsArchive)
        {
            _openingFromSearch = true;
            _openedFromFound = item.Path;
            try
            {
                await OpenAsync(item.Path);
            }
            finally
            {
                _openingFromSearch = false;
            }
            return;
        }
        // An image opens its folder as a book at that image.
        if (item.IsArchive || item.IsImage)
        {
            await OpenAsync(item.Path);
            return;
        }
        // The folder of a recommended series: Esc in it comes back to the recommendations.
        if (IsRecommendShown && item.SelectInside is not null) _seriesFromRecommend = new SeriesFromRecommend(_recommend!, item.Path);
        await BrowseFolderAsync(item.Path, select: item.SelectInside, focus: true);
    }

    /// <summary>
    /// Goes up to the folder above the one shown, with the one left selected. A search goes back to its folder,
    /// and the folder of a series opened from the recommendations to them.
    /// </summary>
    private async Task ThumbnailsUpAsync()
    {
        // The folder of a series opened from the recommendations goes back to them, as Esc does.
        if (IsRecommendedSeriesShown)
        {
            await BackToRecommendationsAsync();
            return;
        }
        if (IsRecommendShown)
        {
            await CloseRecommendationsAsync();
            return;
        }
        if (IsSearchShown)
        {
            await CloseSearchAsync();
            return;
        }
        if (_thumbnailFolder is not { } folder || Path.GetDirectoryName(folder.TrimEnd('\\')) is not { } parent) return;
        await BrowseFolderAsync(parent, select: folder, focus: true);
    }

    // ---- Search -----------------------------------------------------------------------------
    //
    // Ctrl+F searches the names of the folders and archives under a folder (docs/03-search.md). The results
    // are shown as thumbnails, like a folder. The folders are read once into an index (FolderSearchCache),
    // kept in memory and on disk, and read again in the background when the index is old.

    /// <summary>Ctrl+F: opens the search bar for the folder shown or selected, or goes back to the search box.</summary>
    private async Task StartSearchAsync()
    {
        if (IsSearchShown)
        {
            FocusSearchBox();
            return;
        }
        if (SearchRoot() is not { } root) return;
        var select = _thumbnailFolder is { } shown && AppSettings.SameLocation(shown, root) ? (Thumbs.SelectedItem as ThumbnailItem)?.Path : null;
        var search = new SearchState(root, "");
        await BrowseFolderAsync(root, select, focus: false, search);
        if (_search != search) return;  // something else was shown meanwhile
        FocusSearchBox();
        // Read the folders now, so the first search is quick.
        _ = IndexForAsync(root);
    }

    /// <summary>
    /// Where Ctrl+F searches: the folder selected in the tree when the tree has the focus, otherwise the folder
    /// of the thumbnail list, otherwise the tree's selection or the open book. For a book, the folder it is in.
    /// </summary>
    private string? SearchRoot()
    {
        if (FolderTree.IsKeyboardFocusWithin && FolderTree.SelectedItem is TreeNode focused) return FolderOf(focused);
        if (_thumbnailFolder is { } shown) return shown;
        if (FolderTree.SelectedItem is TreeNode selected) return FolderOf(selected);
        return _cache is null ? null : FolderOfBook(_cache.Book.Location);

        static string? FolderOf(TreeNode node) => node.Kind switch
        {
            NodeKind.Folder or NodeKind.Drive when node.Path.Length > 0 => node.Path,
            NodeKind.Archive or NodeKind.ArchiveFolder => FolderOfBook(node.Path),
            _ => null,
        };

        static string? FolderOfBook(string location) =>
            Path.GetDirectoryName((BookOpener.SplitArchivePath(location)?.Archive ?? location).TrimEnd('\\'));
    }

    private void FocusSearchBox()
    {
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    /// <summary>
    /// Shows a search: the bar with its words, and the matching folders and archives under its folder.
    /// With no words, the folder's own contents.
    /// </summary>
    private async Task ShowSearchAsync(SearchState search, string? select, bool focus)
    {
        _search = search;
        _recommend = null;
        if (SearchBox.Text != search.Query)
        {
            _settingSearchText = true;
            SearchBox.Text = search.Query;
            SearchBox.CaretIndex = search.Query.Length;
            _settingSearchText = false;
        }
        SearchScope.Text = search.Root;
        SearchScope.ToolTip = search.Root + " の下を検索します";
        var query = new NameQuery(search.Query);
        if (query.IsEmpty)
        {
            await ListFolderAsync(search.Root, select, focus);
            return;
        }

        (var version, focus) = BeginThumbnails(search.Root, focus);
        WatchShownFolder(null);
        Title = $"Leaflet - 検索: {search.Query} - {search.Root}";
        ShowAddressLabel($"検索: {search.Query}");  // the folder searched is in the search bar
        var index = await IndexForAsync(search.Root);
        if (version != _thumbnailVersion) return;
        if (index is null)
        {
            FillThumbnails([], null, focus, version, "フォルダーを読めませんでした");
            PageStatus.Text = "";
            return;
        }
        var found = await Task.Run(() => index.Search(search.Root, query, SearchLimit + 1));
        if (version != _thumbnailVersion) return;
        var more = found.Count > SearchLimit;
        if (more) found.RemoveAt(SearchLimit);
        var (lastPage, marked) = ReadingMarks();
        var items = found.Select(e => new ThumbnailItem(e, lastPage(e.Path), marked(e.Path))).ToList();
        FillThumbnails(items, select, focus, version, "見つかりません");
        PageStatus.Text = more ? $"{SearchLimit:N0} 件以上" : $"{items.Count:N0} 件";
        if (more) StatusText.Text = $"{SearchLimit:N0} 件までを出しています。言葉を足して絞り込んでください";
    }

    /// <summary>
    /// The index to search <paramref name="root"/> with: a known one at once (read again in the background when
    /// old), or else a new walk of the folders, awaited. Null when the walk failed or was stopped.
    /// </summary>
    private async Task<FolderIndex?> IndexForAsync(string root)
    {
        var index = await Task.Run(() => _folderSearch.Find(root));
        if (index is null) return await WalkAsync(root);
        if (!_folderSearch.IsFresh(root, DateTime.UtcNow)) _ = RefreshInBackgroundAsync(root);
        return index;
    }

    private async Task RefreshInBackgroundAsync(string root)
    {
        if (await WalkAsync(root) is not null) await UpdateSearchResultsAsync(always: false);
    }

    /// <summary>
    /// Reads the folders under <paramref name="root"/> into the index. A walk of it (or of a folder above it)
    /// that is running is waited for instead; any other walk is stopped.
    /// </summary>
    private Task<FolderIndex?> WalkAsync(string root)
    {
        if (_walkTask is { } running && _walkRoot is { } walking && FolderIndex.IsSameOrUnder(root, walking)) return running;
        _walkCancel?.Cancel();
        var cancel = new CancellationTokenSource();
        _walkCancel = cancel;
        _walkRoot = root;
        var progress = new Progress<int>(count =>
        {
            if (IsSearchShown && FolderIndex.IsSameOrUnder(_search!.Root, root)) StatusText.Text = $"フォルダーを読んでいます… {count:N0}";
        });
        _walkTask = Walk();
        return _walkTask;

        async Task<FolderIndex?> Walk()
        {
            try
            {
                if (IsSearchShown) StatusText.Text = "フォルダーを読んでいます…";
                return await _folderSearch.RefreshAsync(root, progress, cancel.Token);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning($"フォルダーを読めませんでした: {root}: {ex}");
                return null;
            }
            finally
            {
                if (_walkCancel == cancel)
                {
                    _walkCancel = null;
                    _walkTask = null;
                    _walkRoot = null;
                }
                cancel.Dispose();
            }
        }
    }

    /// <summary>
    /// After the folders were read again: shows the results anew, keeping the selection and the focus.
    /// Unless <paramref name="always"/>, only when they changed.
    /// </summary>
    private async Task UpdateSearchResultsAsync(bool always)
    {
        if (!IsSearchShown || _search is not { } search) return;
        var query = new NameQuery(search.Query);
        if (!always && !query.IsEmpty && Thumbs.ItemsSource is List<ThumbnailItem> shown
            && await Task.Run(() => _folderSearch.Find(search.Root)) is { } index)
        {
            var found = await Task.Run(() => index.Search(search.Root, query, SearchLimit));
            if (shown.Select(i => i.Path).SequenceEqual(found.Select(f => f.Path), StringComparer.OrdinalIgnoreCase))
            {
                if (IsSearchShown && _search == search && StatusText.Text.StartsWith("フォルダーを読んでいます", StringComparison.Ordinal))
                {
                    StatusText.Text = "";
                }
                return;
            }
        }
        if (!IsSearchShown || _search != search) return;
        if (!always && query.IsEmpty) return;  // the folder's own contents do not come from the index
        await ShowSearchAsync(search, (Thumbs.SelectedItem as ThumbnailItem)?.Path, Thumbs.IsKeyboardFocusWithin);
    }

    /// <summary>What was typed before going through the history, put back by Esc or by going past the ends.</summary>
    private string _typedQuery = "";

    /// <summary>Set while the history puts its words in the box (the history stays open; the search runs).</summary>
    private bool _fillingFromHistory;

    /// <summary>
    /// ↑ / ↓ in the search box: opens the history (↓ at the newest, ↑ at the oldest) or moves in it, putting the
    /// words in the box and searching for them. Past either end, the words typed come back.
    /// </summary>
    private void MoveInSearchHistory(int step)
    {
        var history = _settings.SearchHistory;
        if (history.Count == 0) return;
        int index;
        if (!SearchHistoryPopup.IsOpen)
        {
            _typedQuery = SearchBox.Text;
            SearchHistoryList.ItemsSource = history.ToList();
            SearchHistoryPopup.IsOpen = true;
            index = step > 0 ? 0 : history.Count - 1;
        }
        else
        {
            index = SearchHistoryList.SelectedIndex + step;
            var count = SearchHistoryList.Items.Count;
            // -1 stands for the words typed, between the last and the first.
            if (index < -1) index = count - 1;
            else if (index >= count) index = -1;
        }
        SearchHistoryList.SelectedIndex = index;
        if (index >= 0) SearchHistoryList.ScrollIntoView(SearchHistoryList.SelectedItem);
        PutInSearchBox(index >= 0 ? (string)SearchHistoryList.SelectedItem : _typedQuery);
    }

    private void PutInSearchBox(string text)
    {
        _fillingFromHistory = true;
        SearchBox.Text = text;
        SearchBox.CaretIndex = text.Length;
        _fillingFromHistory = false;
    }

    /// <param name="restore">Put back the words typed before going through the history (Esc).</param>
    private void CloseSearchHistory(bool restore)
    {
        if (!SearchHistoryPopup.IsOpen) return;
        SearchHistoryPopup.IsOpen = false;
        if (restore) PutInSearchBox(_typedQuery);
    }

    private async void SearchHistoryItem_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBoxItem { DataContext: string query }) return;
        e.Handled = true;
        CloseSearchHistory(restore: false);
        PutInSearchBox(query);
        SearchBox.Focus();
        await SearchNowAsync();
    }

    private void SearchBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => CloseSearchHistory(restore: false);

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_settingSearchText || _search is null) return;
        // Typing closes the history; the words it put in are searched like typed ones.
        if (!_fillingFromHistory) CloseSearchHistory(restore: false);
        if (_searchTimer is null)
        {
            _searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            _searchTimer.Tick += async (_, _) => await SearchNowAsync();
        }
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    /// <summary>Searches for the words in the box (when the typing pauses, or on Enter).</summary>
    private async Task SearchNowAsync()
    {
        _searchTimer?.Stop();
        if (_search is not { } search || search.Query == SearchBox.Text) return;
        await ShowSearchAsync(search with { Query = SearchBox.Text }, select: null, focus: false);
    }

    /// <summary>Esc, Backspace, the back button or ✕: ends the search and shows its folder, with the result selected (or the folder holding it).</summary>
    private async Task CloseSearchAsync()
    {
        if (_search is not { } search) return;
        var selected = (Thumbs.SelectedItem as ThumbnailItem)?.Path;
        EndSearch();
        string? select = null;
        if (selected is not null && FolderIndex.IsSameOrUnder(selected, search.Root))
        {
            // The item directly in the folder that holds the result.
            var relative = Path.GetRelativePath(search.Root, selected);
            select = Path.Combine(search.Root, relative.Split('\\')[0]);
        }
        await BrowseFolderAsync(search.Root, select, focus: true);
    }

    private async void CloseSearch_Click(object sender, RoutedEventArgs e) => await CloseSearchAsync();

    /// <summary>Forgets the search and hides its bar. A walk of the folders for it stops.</summary>
    private void EndSearch()
    {
        _searchTimer?.Stop();
        _walkCancel?.Cancel();
        _search = null;
        _recommend = null;
        SearchBar.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// View menu: the thumbnails of the folder selected in the tree, or of the folder that holds the archive
    /// open now (with the archive selected).
    /// </summary>
    private async Task ShowThumbnailsOfCurrentAsync()
    {
        if (_thumbnailFolder is not null) return;
        var node = FolderTree.SelectedItem as TreeNode;
        var location = node?.Path is { Length: > 0 } selected ? selected : _cache?.Book.Location;
        if (location is null) return;
        var isFolder = node is not null && AppSettings.SameLocation(node.Path, location)
            ? node.Kind is NodeKind.Folder or NodeKind.Drive
            : _cache?.Book is FolderBook;
        if (isFolder)
        {
            await BrowseFolderAsync(location, select: null, focus: true);
            return;
        }
        var archive = BookOpener.SplitArchivePath(location)?.Archive ?? location;
        if (Path.GetDirectoryName(archive) is { } folder) await BrowseFolderAsync(folder, select: archive, focus: true);
    }

    /// <summary>Asks for the pictures on screen and of the screen after it, once the layout has settled.</summary>
    private void RequestVisibleThumbnails()
    {
        if (_thumbnailRequestQueued) return;
        _thumbnailRequestQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _thumbnailRequestQueued = false;
            if (_thumbnailFolder is null || Thumbs.ItemsSource is not List<ThumbnailItem>
                || FindChild<ScrollViewer>(Thumbs) is not { } scroller)
            {
                return;
            }
            var screen = new Rect(0, 0, scroller.ViewportWidth, scroller.ViewportHeight);
            var next = new Rect(0, 0, scroller.ViewportWidth, scroller.ViewportHeight * 2);
            var onScreen = new List<(Rect Bounds, ThumbnailItem Item)>();
            var after = new List<(Rect Bounds, ThumbnailItem Item)>();
            // Only the items near the screen have containers (VirtualizingWrapPanel).
            if (FindChild<VirtualizingWrapPanel>(Thumbs) is not { } panel) return;
            foreach (var container in panel.Children.OfType<ListBoxItem>())
            {
                if (container.DataContext is not ThumbnailItem { IsLoaded: false } item || !container.IsVisible) continue;
                var bounds = container.TransformToAncestor(scroller).TransformBounds(new Rect(container.RenderSize));
                if (bounds.IntersectsWith(screen)) onScreen.Add((bounds, item));
                else if (bounds.IntersectsWith(next)) after.Add((bounds, item));
            }
            // From the top left, as they are read.
            static IEnumerable<ThumbnailItem> InOrder(List<(Rect Bounds, ThumbnailItem Item)> list) =>
                list.OrderBy(e => e.Bounds.Y).ThenBy(e => e.Bounds.X).Select(e => e.Item);
            _thumbnails.Want(InOrder(onScreen).Concat(InOrder(after)));
        });
    }

    private void Thumbs_ScrollChanged(object sender, ScrollChangedEventArgs e) => RequestVisibleThumbnails();

    private void Thumbs_SizeChanged(object sender, SizeChangedEventArgs e) => RequestVisibleThumbnails();

    /// <summary>Set while one list copies its selection to the other.</summary>
    private bool _syncingSelection;

    private void Thumbs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Thumbs.SelectedItem is not ThumbnailItem item) return;
        // A search result is told with where it is under the folder searched.
        var count = Thumbs.SelectedItems.Count;
        StatusText.Text = count > 1 ? $"{count} 個を選んでいます"
            : IsSearchShown ? Path.GetRelativePath(_search!.Root, item.Path)
            : item.Note is { } note ? $"{item.Name}  ・  {note}" : item.Name;
        if (_syncingSelection || !ReferenceEquals(FileList.ItemsSource, Thumbs.ItemsSource)) return;
        CopySelection(e, FileList);
    }

    private void FileList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSelection || _thumbnailFolder is null || FileList.SelectedItem is not ThumbnailItem
            || !ReferenceEquals(FileList.ItemsSource, Thumbs.ItemsSource))
        {
            return;
        }
        CopySelection(e, Thumbs);
    }

    /// <summary>Makes the same change of the selection in the other list (both show the thumbnail items).</summary>
    private void CopySelection(SelectionChangedEventArgs e, ListBox other)
    {
        _syncingSelection = true;
        try
        {
            foreach (var removed in e.RemovedItems) other.SelectedItems.Remove(removed);
            foreach (var added in e.AddedItems)
            {
                if (!other.SelectedItems.Contains(added)) other.SelectedItems.Add(added);
            }
            if (e.AddedItems.Count > 0) other.ScrollIntoView(e.AddedItems[^1]!);
        }
        finally
        {
            _syncingSelection = false;
        }
    }

    private async void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        ShowMenuForAWhile();
        // The mouse's back and forward buttons: see BackButtonAsync and ForwardButtonAsync.
        // Handling them also keeps Windows from turning them into browser commands as well.
        if (e.ChangedButton == MouseButton.XButton1)
        {
            e.Handled = true;
            await BackButtonAsync();
        }
        else if (e.ChangedButton == MouseButton.XButton2)
        {
            e.Handled = true;
            await ForwardButtonAsync();
        }
    }

    /// <summary>
    /// The forward button (the mouse's, or the browser-forward key): with a book shown, one page as → does
    /// (back with right binding, on with left binding). On the thumbnails it does nothing.
    /// </summary>
    private async Task ForwardButtonAsync()
    {
        if (_thumbnailFolder is not null || _cache is null) return;
        await (_layout.Binding == Binding.Right ? StepBack() : StepForward());
    }

    /// <summary>
    /// The back button (the mouse's, or the browser-back key a mouse utility may send instead): on the
    /// thumbnails it goes up to the folder above (like Backspace); with a book open it goes back to the
    /// shelf (like Esc). With neither it does nothing, where Esc would quit.
    /// </summary>
    private async Task BackButtonAsync()
    {
        if (_thumbnailFolder is not null)
        {
            await ThumbnailsUpAsync();
            return;
        }
        if (_cache is null) return;
        if (_isFullScreen) ToggleFullScreen();
        await BackToShelfAsync();
    }

    /// <summary>
    /// Esc: closes the book and goes back to the shelf, the thumbnails of the folder that holds the book,
    /// with the book selected. Enter (or a double-click) on it opens it again where it was left.
    /// A book opened from the results of a search or the recommendations goes back to them, and so do the books
    /// reached from it by turning the pages on (wherever they are). Choosing a folder or a book anywhere else
    /// forgets the results (<see cref="EndSearch"/>), so that they are only kept here in that case.
    /// </summary>
    private async Task BackToShelfAsync()
    {
        if (_cache is null) return;
        var book = _cache.Book is ArchiveBook archive ? archive.Path : _cache.Book.Location;
        if (_recommend is { } recommend)
        {
            await ShowKeptRecommendationsAsync(recommend, select: book);
            return;
        }
        if (_search is { } search)
        {
            await BrowseFolderAsync(search.Root, select: book, focus: true, search);
            return;
        }
        // A folder of images goes back to its own thumbnails, with the image on screen selected.
        if (_cache.Book is FolderBook folderBook)
        {
            var page = _spread.First < folderBook.Pages.Count ? Path.Combine(folderBook.Path, folderBook.Pages[_spread.First].Name) : null;
            await BrowseFolderAsync(folderBook.Path, select: page, focus: true);
            return;
        }
        if (Path.GetDirectoryName(book.TrimEnd('\\')) is { } folder) await BrowseFolderAsync(folder, select: book, focus: true);
        else await BrowseFolderAsync(book, select: null, focus: true);  // a drive root: its own subfolders
    }

    private async void Thumbs_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is TextBox) return;  // a name edited in place
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            // Held down, Enter opens once.
            if (!e.IsRepeat && Thumbs.SelectedItem is ThumbnailItem item) await OpenThumbnailAsync(item);
        }
        else if ((key == Key.Back && Keyboard.Modifiers == ModifierKeys.None)
                 || (key == Key.Up && Keyboard.Modifiers == ModifierKeys.Alt))
        {
            e.Handled = true;
            await ThumbnailsUpAsync();
        }
    }

    private async void ThumbItem_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || sender is not ListBoxItem { DataContext: ThumbnailItem item }
            || (e.OriginalSource is DependencyObject source && FindAncestor<TextBox>(source) is not null))
        {
            return;
        }
        e.Handled = true;
        await OpenThumbnailAsync(item);
    }

    /// <summary>Ctrl+wheel changes the size of the thumbnails.</summary>
    private void Thumbs_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) return;
        e.Handled = true;
        var index = Array.IndexOf(ThumbnailSizes, _thumbnailSize);
        index = Math.Clamp(index + (e.Delta > 0 ? 1 : -1), 0, ThumbnailSizes.Length - 1);
        SetThumbnailSize(ThumbnailSizes[index]);
    }

    private void SetThumbnailSize(int height)
    {
        _thumbnailSize = ThumbnailSizes.Contains(height) ? height : 180;
        var width = Math.Round(_thumbnailSize * 0.75);
        Thumbs.Resources["ThumbPictureHeight"] = (double)_thumbnailSize;
        Thumbs.Resources["ThumbPictureWidth"] = width;
        Thumbs.Resources["ThumbCellWidth"] = Math.Max(width, 100) + 8;
        if (Thumbs.SelectedItem is { } selected) Thumbs.ScrollIntoView(selected);
        RequestVisibleThumbnails();
    }

    private async void ShowThumbnails_Click(object sender, RoutedEventArgs e) => await ShowThumbnailsOfCurrentAsync();

    private void ThumbnailSizeMenu_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource != ThumbnailSizeMenu) return;
        ThumbnailSizeMenu.Items.Clear();
        foreach (var (name, size) in new[] { ("小", 120), ("中", 180), ("大", 240) })
        {
            ThumbnailSizeMenu.Items.Add(Item(name, _thumbnailSize == size, () => SetThumbnailSize(size), size == 180 ? "Ctrl+ホイール" : null));
        }
    }

    /// <summary>表示 > 作者名フォルダーでは [作者名] を省く: the names change at once, the order on listing again.</summary>
    private async void HideAuthor_Click(object sender, RoutedEventArgs e)
    {
        FolderListing.HideAuthors = HideAuthorMenu.IsChecked;
        foreach (var root in _tree.Roots) root.NotifyShownText();
        if (Thumbs.ItemsSource is IEnumerable<ThumbnailItem> items)
        {
            foreach (var item in items) item.NotifyShownName();
        }
        foreach (var root in _tree.Roots.ToList()) await root.RefreshExpandedAsync();
        if (!IsRecommendShown && !IsSearchShown && _thumbnailFolder is { } shown && Thumbs.Visibility == Visibility.Visible)
        {
            await ShowThumbnailsAsync(shown, (Thumbs.SelectedItem as ThumbnailItem)?.Path, Thumbs.IsKeyboardFocusWithin);
        }
    }

    // ---- Opening ----------------------------------------------------------------------------

    /// <summary>Opens a folder, an archive, a folder inside an archive, or the folder of an image file.</summary>
    /// <param name="pageName">Open at this page (a bookmark). Otherwise an image path opens at that image,
    /// and a book opens where it was left.</param>
    /// <param name="keepSearch">Keep the search (or the recommendations) to go back to: the book open is opened again.</param>
    private async Task OpenAsync(string path, bool revealInTree = true, string? pageName = null, bool keepSearch = false)
    {
        StatusText.Text = "開いています: " + path;
        IBook book;
        try
        {
            book = await Task.Run(() => BookOpener.Open(path));
        }
        catch (Exception ex)
        {
            StatusText.Text = "開けません: " + ex.Message;
            return;
        }
        if (book.Pages.Count == 0)
        {
            book.Dispose();
            // A folder without images (typed in the address bar, the last one shown) shows its thumbnails.
            if (book is FolderBook folder)
            {
                await BrowseFolderAsync(folder.Path, select: null, focus: false);
                return;
            }
            StatusText.Text = "画像がありません: " + path;
            return;
        }
        var names = book.Pages.Select(p => p.Name).ToList();
        int start;
        if (pageName is not null)
        {
            start = Math.Max(0, names.FindIndex(n => string.Equals(n, pageName, StringComparison.OrdinalIgnoreCase)));
        }
        else if (FileTypes.IsImage(path) && File.Exists(path))
        {
            start = BookOpener.InitialPage(book, path);
        }
        else
        {
            start = _settings.ResumePage(book.Location, names, lastSpreadFirst: Math.Max(1, names.Count - 2)) ?? 0;
        }
        await ShowBookAsync(book, nav => nav.At(start), revealInTree, keepSearch: keepSearch || _openingFromSearch);
    }

    /// <param name="keepSearch">Keep the search the book was found by (or the book next to it), to go back to it.</param>
    private async Task ShowBookAsync(IBook book, Func<SpreadNavigator, Spread?> start, bool revealInTree, bool keepSearch = false)
    {
        if (!keepSearch) EndSearch();
        HideThumbnails();
        _cache?.Dispose();
        _cache = new PageCache(book);
        _items = book.Pages.Select((p, i) => new PageItem(i, p)).ToList();
        FileList.ItemsSource = _items;
        ShowAddress(book.Location);
        _spread = default;
        StatusText.Text = "";

        var moving = MoveAsync(start);
        if (revealInTree) await RevealInTree(book.Location);
        await moving;
    }

    /// <summary>
    /// Opens the next (or previous) book next to the current one (Leeyes: move on from the last file).
    /// Going back opens the previous book at its last spread. Books without images are skipped.
    /// </summary>
    private async Task GoToBookAsync(bool forward, bool openAtEnd)
    {
        if (_cache is null || _switchingBook) return;
        _switchingBook = true;
        try
        {
            var location = _cache.Book.Location;
            for (var tries = 0; tries < 100; tries++)
            {
                StatusText.Text = forward ? "次の書庫を探しています…" : "前の書庫を探しています…";
                var from = location;
                var found = await Task.Run(() => BookWalker.Find(from, forward));
                if (found is null)
                {
                    StatusText.Text = forward ? "次の書庫はありません" : "前の書庫はありません";
                    return;
                }
                location = found;
                IBook book;
                try
                {
                    book = await Task.Run(() => BookOpener.Open(found));
                }
                catch (Exception)
                {
                    continue;  // a broken archive: try the one after it
                }
                if (book.Pages.Count == 0)
                {
                    book.Dispose();
                    continue;
                }
                // Page moves are accepted again from here: the new book's first move must go through.
                _switchingBook = false;
                await ShowBookAsync(book, nav => openAtEnd ? nav.LastSpread() : nav.FirstSpread(), revealInTree: true, keepSearch: true);
                return;
            }
        }
        finally
        {
            _switchingBook = false;
        }
    }

    // ---- Page turning -----------------------------------------------------------------------

    private SpreadNavigator CreateNavigator(PageCache cache) =>
        new(cache.Book.Pages.Count, i => cache.Peek(i)?.IsWide ?? false, _mode, _coverSingle);

    /// <summary>
    /// Moves to the spread chosen by <paramref name="move"/>. Moves run one at a time in the order requested.
    /// </summary>
    /// <param name="bookStep">At the end (or start) of the book, +1 moves on to the next book, -1 back to the previous one.</param>
    private async Task MoveAsync(Func<SpreadNavigator, Spread?> move, int bookStep = 0)
    {
        // Every turn counts as activity, even one dropped below or made while a book is opening.
        var now = Environment.TickCount64;
        var paused = now - _lastTurnRequest >= BookChangePauseMs;
        if (bookStep != 0) _lastTurnRequest = now;
        if (_cache is null || _switchingBook) return;
        var changeBook = false;
        if (Interlocked.Increment(ref _queuedMoves) > 3)
        {
            // Too many key repeats waiting: drop this one rather than lag behind.
            Interlocked.Decrement(ref _queuedMoves);
            return;
        }
        await _navigation.WaitAsync();
        try
        {
            var cache = _cache;
            if (cache is null) return;
            var count = cache.Book.Pages.Count;

            // Whether a page is landscape decides the pairing, so the sizes near the spread must be known.
            await LoadRange(cache, _spread.First - 2, _spread.First + _spread.Count + 2);
            var target = move(CreateNavigator(cache));
            if (target is null)
            {
                if (bookStep != 0 && _moveToNextBook && paused) changeBook = true;
                else if (bookStep != 0 && _moveToNextBook)
                {
                    StatusText.Text = bookStep > 0
                        ? "最後のページです（手を止めてからもう一度で次へ）"
                        : "最初のページです（手を止めてからもう一度で前へ）";
                }
                else StatusText.Text = _spread.First == 0 ? "最初のページです" : "最後のページです";
                return;
            }
            // A far jump (Home, End, a click in the list) lands where sizes may be unknown: load and decide again.
            await LoadRange(cache, target.Value.First - 2, target.Value.Last + 2);
            if (cache != _cache) return;
            target = move(CreateNavigator(cache)) ?? target;

            var spread = target.Value;
            var pages = await Task.WhenAll(spread.Pages.Select(cache.Get));
            if (cache != _cache) return;
            Show(spread, pages);
            cache.Prefetch(spread.First - PrefetchBehind, spread.Last + PrefetchAhead);
        }
        finally
        {
            _navigation.Release();
            Interlocked.Decrement(ref _queuedMoves);
            if (changeBook) await GoToBookAsync(bookStep > 0, openAtEnd: bookStep < 0);
        }
    }

    private static Task LoadRange(PageCache cache, int first, int last)
    {
        first = Math.Max(first, 0);
        last = Math.Min(last, cache.Book.Pages.Count - 1);
        return Task.WhenAll(Enumerable.Range(first, Math.Max(0, last - first + 1)).Select(cache.Get));
    }

    private void Show(Spread spread, PageImage[] pages)
    {
        _settings.Remember(_cache!.Book.Location, spread.First, _items[spread.First].Entry.Name, DateTime.Now);
        NoteReading(_cache.Book, spread);
        foreach (var item in _items.Skip(_spread.First).Take(_spread.Count)) item.IsShown = false;
        _spread = spread;
        foreach (var item in _items.Skip(spread.First).Take(spread.Count)) item.IsShown = true;

        Viewer.Pages = pages;
        // Like Leeyes, the address goes down to the folder inside the archive.
        var folder = _items[spread.First].Entry.Folder;
        ShowAddress(folder.Length == 0 ? _cache!.Book.Path : Path.Combine(_cache!.Book.Path, folder));
        FileList.ScrollIntoView(_items[spread.Last]);
        FileList.ScrollIntoView(_items[spread.First]);
        // While the list has the focus, its selection follows the spread on screen.
        if (FileList.IsKeyboardFocusWithin)
        {
            SelectShownFiles();
            FocusSelectedFile();
        }

        var size = _items.Skip(spread.First).Take(spread.Count).Sum(i => i.Size);
        SizeStatus.Text = $"{(size + 1023) / 1024:N0} KB";
        PageStatus.Text = $"{spread.Last + 1} / {_items.Count} ファイル";
        StatusText.Text = string.Join(" / ", pages.Where(p => p.Error is not null).Select(p => $"{p.Name}: {p.Error}"));
    }

    /// <summary>Title like Leeyes: "Leaflet - 0002.jpg (962 x 1232 x 24bit) [75%] &lt;&lt; 0001.jpg (...)".</summary>
    private void UpdateTitle()
    {
        var pages = Viewer.Pages;
        var scales = Viewer.Scales;
        if (pages.Count == 0 || scales.Count != pages.Count)
        {
            Title = "Leaflet";
            return;
        }
        var parts = pages.Select((p, i) => p.Bitmap is null
            ? $"{Path.GetFileName(p.Name)} (読み込めません)"
            : $"{Path.GetFileName(p.Name)} ({p.PixelWidth} x {p.PixelHeight} x {p.BitsPerPixel}bit) [{scales[i] * 100:0}%]");
        // Screen order, left to right.
        var ordered = _layout.Binding == Binding.Right ? parts.Reverse() : parts;
        Title = "Leaflet - " + string.Join(_layout.Binding == Binding.Right ? "  <<  " : "  >>  ", ordered);
    }

    private Task NextSpread() => MoveAsync(nav => nav.Next(_spread), bookStep: 1);

    private Task PreviousSpread() => MoveAsync(nav => nav.Previous(_spread), bookStep: -1);

    private Task StepForward() => MoveAsync(nav => nav.StepForward(_spread), bookStep: 1);

    private Task StepBack() => MoveAsync(nav => nav.StepBack(_spread), bookStep: -1);

    private Task NextBook() => GoToBookAsync(forward: true, openAtEnd: false);

    private Task PreviousBook() => GoToBookAsync(forward: false, openAtEnd: false);

    private Task FirstPage() => MoveAsync(nav => nav.FirstSpread());

    private Task LastPage() => MoveAsync(nav => nav.LastSpread());

    /// <summary>Lays out again from the current first page after the spread settings change.</summary>
    private Task Relayout() => MoveAsync(nav => nav.At(_spread.First));

    // ---- Input ------------------------------------------------------------------------------

    private async void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);

        if (_isFullScreen && !IsPageKey(key)) ShowMenuForAWhile();

        // An open menu uses the arrow keys and Enter itself.
        if (Keyboard.FocusedElement is MenuItem || MainMenu.IsKeyboardFocusWithin) return;

        // The selection on the image: Esc ends it (before Esc closes the book), Ctrl+C and Ctrl+S copy and save it.
        if (Viewer.HasSelection && Viewer.IsKeyboardFocused)
        {
            if (key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None)
            {
                e.Handled = true;
                Viewer.ClearSelection();
                return;
            }
            if (key is Key.C or Key.S && Keyboard.Modifiers == ModifierKeys.Control)
            {
                e.Handled = true;
                await (key == Key.C ? CopySelectionAsync() : SaveSelectionAsync());
                return;
            }
        }

        // A name edited in place (F2) keeps the keys for typing: Enter keeps the name, Esc puts it back.
        if (Keyboard.FocusedElement is TextBox { Tag: "rename" } renameBox)
        {
            if (key == Key.Enter)
            {
                e.Handled = true;
                await CommitRenameAsync(renameBox);
            }
            else if (key == Key.Escape)
            {
                e.Handled = true;
                CancelRename(renameBox);
            }
            return;
        }

        // Tab and Shift+Tab move only between the address bar, the tree, the list and the image.
        if (key == Key.Tab && Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Shift)
        {
            e.Handled = true;
            MoveFocus(forward: Keyboard.Modifiers == ModifierKeys.None);
            return;
        }

        if (ctrl && key == Key.O)
        {
            e.Handled = true;
            await ShowOpenDialog();
            return;
        }
        if (ctrl && key == Key.D)
        {
            e.Handled = true;
            AddBookmark();
            return;
        }
        if (ctrl && key == Key.F)
        {
            e.Handled = true;
            await StartSearchAsync();
            return;
        }
        // The search box keeps the keys for typing, except these.
        if (SearchBox.IsKeyboardFocusWithin && key is not (Key.F5 or Key.F11))
        {
            if (key is Key.Up or Key.Down && Keyboard.Modifiers == ModifierKeys.None)
            {
                // ↑ / ↓ go through the words searched before.
                e.Handled = true;
                MoveInSearchHistory(key == Key.Down ? 1 : -1);
            }
            else if (key == Key.Escape)
            {
                e.Handled = true;
                if (SearchHistoryPopup.IsOpen) CloseSearchHistory(restore: true);
                else await CloseSearchAsync();
            }
            else if (key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
            {
                // To the results, after searching for what was typed last.
                e.Handled = true;
                CloseSearchHistory(restore: false);
                await SearchNowAsync();
                if (_search is { } search) _settings.RememberSearch(search.Query);
                if (IsSearchShown && Thumbs.HasItems) FocusInside(Thumbs);
            }
            return;
        }
        // Ctrl+C / X / V, Delete, F2 and Ctrl+Shift+N on the thumbnails, the file list showing them and the tree;
        // Ctrl+C and Ctrl+S on the pages of the file list.
        if (key is Key.C or Key.X or Key.V or Key.Delete or Key.F2 or Key.N or Key.S)
        {
            e.Handled = true;
            if (await HandleFileKeyAsync(key)) return;
            e.Handled = false;
        }
        if (key == Key.F5 && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            await RefreshTreeAsync();
            if (IsRecommendShown)
            {
                await ShowRecommendationsAsync();  // others
            }
            else if (IsSearchShown && _search is { } search)
            {
                // The folders are read again for the search too.
                _thumbnails.ForgetUncertain();
                await WalkAsync(search.Root);
                await UpdateSearchResultsAsync(always: true);
            }
            else if (_thumbnailFolder is { } shown)
            {
                _thumbnails.ForgetUncertain();
                await ShowThumbnailsAsync(shown, (Thumbs.SelectedItem as ThumbnailItem)?.Path, Thumbs.IsKeyboardFocusWithin);
            }
            return;
        }
        if (key == Key.F11)
        {
            e.Handled = true;
            ToggleFullScreen();
            return;
        }
        // Backspace with a book shown does what the back button does (not while typing in a box;
        // the thumbnails handle their own Backspace).
        if (key == Key.BrowserBack
            || (key == Key.Back && Keyboard.Modifiers == ModifierKeys.None && _thumbnailFolder is null && _cache is not null
                && Keyboard.FocusedElement is not TextBox))
        {
            e.Handled = true;
            await BackButtonAsync();
            return;
        }
        if (key == Key.BrowserForward)
        {
            e.Handled = true;
            await ForwardButtonAsync();
            return;
        }
        // Esc in full screen goes back to the window and to the shelf the book is on.
        if (key == Key.Escape && _isFullScreen)
        {
            e.Handled = true;
            ToggleFullScreen();
            await BackToShelfAsync();
            return;
        }
        // Esc (and Ctrl+F4) closes the book and shows the thumbnails of its folder with the book selected.
        // Esc with no book open quits the app, as in Leeyes.
        if ((key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None) || (ctrl && key == Key.F4))
        {
            e.Handled = true;
            // Esc on the search results ends the search (rather than quitting).
            if (key == Key.Escape && IsRecommendShown) await CloseRecommendationsAsync();
            else if (key == Key.Escape && IsSearchShown) await CloseSearchAsync();
            else if (key == Key.Escape && IsRecommendedSeriesShown) await BackToRecommendationsAsync();
            else if (key == Key.Escape && _cache is null)
            {
                _closeReason = "Esc（本を開いていないとき）";
                Close();
            }
            else await BackToShelfAsync();
            return;
        }

        if (ctrl && !AddressBox.IsKeyboardFocusWithin && key is Key.Down or Key.Up)
        {
            e.Handled = true;
            await (key == Key.Down ? NextBook() : PreviousBook());
            return;
        }

        // Enter toggles full screen from anywhere (also right after picking a book in the tree),
        // except in the address bar (opens the path) and in the thumbnails or the file list showing them (opens the item).
        if (key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None && !AddressBox.IsKeyboardFocusWithin
            && !(_thumbnailFolder is not null && FileList.IsKeyboardFocusWithin) && !Thumbs.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            ToggleFullScreen();
            return;
        }

        // In the list with the image shown, ↑ and ↓ move by spread (the selection follows the spread).
        if (FileList.IsKeyboardFocusWithin && _cache is not null
            && Keyboard.Modifiers == ModifierKeys.None && key is Key.Down or Key.Up)
        {
            e.Handled = true;
            await (key == Key.Down ? NextSpread() : PreviousSpread());
            return;
        }

        // The address bar, the tree and the lists use the arrow keys themselves.
        if (AddressBox.IsKeyboardFocusWithin || FolderTree.IsKeyboardFocusWithin || FileList.IsKeyboardFocusWithin
            || Thumbs.IsKeyboardFocusWithin) return;

        Func<Task>? action = key switch
        {
            Key.Down or Key.PageDown => NextSpread,
            Key.Up or Key.PageUp => PreviousSpread,
            Key.Left => _layout.Binding == Binding.Right ? StepForward : StepBack,
            Key.Right => _layout.Binding == Binding.Right ? StepBack : StepForward,
            Key.Home => FirstPage,
            Key.End => LastPage,
            _ => null,
        };
        if (action is null || ctrl) return;
        e.Handled = true;
        await action();
    }

    /// <summary>The places Tab goes round, in order.</summary>
    private FrameworkElement[] FocusStops => [AddressBox, FolderTree, FileList, SearchBox, Thumbs.IsVisible ? Thumbs : Viewer];

    private void MoveFocus(bool forward)
    {
        var stops = FocusStops;
        var current = Array.FindIndex(stops, s => s.IsKeyboardFocusWithin);
        for (var step = 1; step <= stops.Length; step++)
        {
            // From outside the stops (nothing focused), Tab starts at the first and Shift+Tab at the last.
            var index = current < 0
                ? (forward ? step - 1 : stops.Length - step)
                : ((current + (forward ? step : -step)) % stops.Length + stops.Length) % stops.Length;
            var stop = stops[index];
            if (stop.IsVisible && stop.IsEnabled && FocusInside(stop)) return;
        }
    }

    /// <summary>Focuses the selected item of the tree or the list (so the arrow keys go on from it), or the element itself.</summary>
    private bool FocusInside(FrameworkElement stop)
    {
        if (stop == FileList) SelectShownFiles();
        Control? container = stop switch
        {
            TreeView tree when tree.SelectedItem is TreeNode node => FindTreeItem(tree, node),
            ListBox list when list.SelectedItem is { } item => list.ItemContainerGenerator.ContainerFromItem(item) as ListBoxItem,
            _ => null,
        };
        if (container is not null && container.Focus()) return true;
        if (stop is TextBox box)
        {
            box.Focus();
            box.SelectAll();
            return box.IsKeyboardFocusWithin;
        }
        return stop.Focus() || stop.IsKeyboardFocusWithin;
    }

    /// <summary>
    /// Selects the files of the spread on screen, so that the list picks up from the current page.
    /// </summary>
    private void SelectShownFiles()
    {
        if (_cache is null || _items.Count == 0) return;
        var shown = _items.Skip(_spread.First).Take(_spread.Count).ToList();
        if (shown.Count == 0) return;
        FileList.SelectedItems.Clear();
        foreach (var item in shown) FileList.SelectedItems.Add(item);
        FileList.ScrollIntoView(shown[0]);
        FileList.UpdateLayout();  // so that the container of the first file exists to take the focus
    }

    /// <summary>Puts the focus on the (first) selected file, where the arrow keys go on from.</summary>
    private void FocusSelectedFile()
    {
        if (FileList.SelectedItem is { } item && FileList.ItemContainerGenerator.ContainerFromItem(item) is ListViewItem container)
        {
            container.Focus();
        }
    }

    private static TreeViewItem? FindTreeItem(ItemsControl parent, TreeNode node)
    {
        // The path from the root to the node, then down the generated containers.
        var chain = new Stack<TreeNode>();
        for (var n = node; n is not null; n = n.Parent) chain.Push(n);
        ItemsControl current = parent;
        while (chain.Count > 0)
        {
            if (current.ItemContainerGenerator.ContainerFromItem(chain.Pop()) is not TreeViewItem item) return null;
            current = item;
        }
        return current as TreeViewItem;
    }

    private async void Viewer_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        // Turning pages with the wheel makes the image the focus, so the arrow keys turn pages next
        // (not move the selection in the tree or the list the focus was in).
        if (!Viewer.IsKeyboardFocused) Viewer.Focus();
        _wheelDelta += e.Delta;
        while (Math.Abs(_wheelDelta) >= Mouse.MouseWheelDeltaForOneLine)
        {
            var forward = _wheelDelta < 0;
            _wheelDelta -= Math.Sign(_wheelDelta) * Mouse.MouseWheelDeltaForOneLine;
            await (forward ? NextSpread() : PreviousSpread());
        }
    }

    private void Viewer_MouseDown(object sender, MouseButtonEventArgs e) => Viewer.Focus();

    private async void FileList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        FileDrag_PreviewMouseLeftButtonUp(sender, e);
        if (FileList.SelectedItem is PageItem item) await GoToPage(item.Index);
    }

    /// <summary>Enter went down in the file list: its release opens the item, unlike that of an Enter that closed a dialog.</summary>
    private bool _enterDownInList;

    private void FileList_PreviewKeyDown(object sender, KeyEventArgs e) => _enterDownInList = e.Key == Key.Enter;

    private async void FileList_KeyUp(object sender, KeyEventArgs e)
    {
        var entered = e.Key == Key.Enter && _enterDownInList;
        _enterDownInList = false;
        // While the thumbnails are shown the list holds their items: Enter opens one, Backspace goes up.
        if (FileList.SelectedItem is ThumbnailItem thumbnail)
        {
            if (entered && Keyboard.Modifiers == ModifierKeys.None) await OpenThumbnailAsync(thumbnail);
            else if ((e.Key == Key.Back && Keyboard.Modifiers == ModifierKeys.None) || (e.Key == Key.System && e.SystemKey == Key.Up)) await ThumbnailsUpAsync();
            return;
        }
        if (FileList.SelectedItem is not PageItem item) return;
        // ↑ and ↓ move by spread in OnPreviewKeyDown, and Enter toggles full screen there.
        if (e.Key is Key.PageUp or Key.PageDown or Key.Home or Key.End) await GoToPage(item.Index);
    }

    private async void FileList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || FileList.SelectedItem is not ThumbnailItem item
            || ItemsControl.ContainerFromElement(FileList, (DependencyObject)e.OriginalSource) is not ListViewItem)
        {
            return;
        }
        e.Handled = true;
        await OpenThumbnailAsync(item);
    }

    // ---- File list columns -------------------------------------------------------------------
    //
    // The name column takes the width the other columns leave, so that the list does not scroll
    // sideways while there is room. Only when the pane is narrower than the other columns plus a
    // minimum name width does the horizontal scroll bar appear.

    private const double MinNameWidth = 80;
    private const double RowChrome = 10;  // borders and item padding around the columns
    private bool _otherColumnsWatched;

    private void FileList_SizeChanged(object sender, SizeChangedEventArgs e) => FitNameColumn();

    private void FileList_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // The vertical scroll bar coming or going changes the room for the columns.
        if (e.ViewportWidthChange != 0 || e.ExtentHeightChange != 0) FitNameColumn();
    }

    private void FitNameColumn()
    {
        if (FileList.View is not GridView view) return;
        if (!_otherColumnsWatched)
        {
            // Widening another column by hand takes the room from the name column.
            var width = System.ComponentModel.DependencyPropertyDescriptor.FromProperty(GridViewColumn.WidthProperty, typeof(GridViewColumn));
            foreach (var column in view.Columns.Where(c => c != NameColumn)) width.AddValueChanged(column, (_, _) => FitNameColumn());
            _otherColumnsWatched = true;
        }
        var scroller = FindChild<ScrollViewer>(FileList);
        var room = (scroller?.ActualWidth ?? FileList.ActualWidth) - RowChrome;
        if (scroller?.ComputedVerticalScrollBarVisibility == Visibility.Visible) room -= SystemParameters.VerticalScrollBarWidth;
        var others = view.Columns.Where(c => c != NameColumn).Sum(c => double.IsNaN(c.Width) ? c.ActualWidth : c.Width);
        var name = Math.Max(MinNameWidth, Math.Floor(room - others));
        if (Math.Abs(NameColumn.Width - name) >= 1) NameColumn.Width = name;
    }

    private static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T found) return found;
            if (FindChild<T>(child) is { } deeper) return deeper;
        }
        return null;
    }

    private Task GoToPage(int index) =>
        index >= _spread.First && index <= _spread.Last ? Task.CompletedTask : MoveAsync(nav => nav.At(index));

    /// <summary>
    /// What the address shows in place of a path (おすすめ, a search), in gray; null while it shows a path.
    /// Enter on it does nothing; typing over it makes it a path again.
    /// </summary>
    private string? _addressLabel;

    /// <summary>The address shows <paramref name="path"/>, the folder or book shown.</summary>
    private void ShowAddress(string path)
    {
        _addressLabel = null;
        AddressBox.Text = path;
        AddressBox.ClearValue(ForegroundProperty);
    }

    /// <summary>The address shows <paramref name="label"/>: what is shown is not a folder (おすすめ, a search).</summary>
    private void ShowAddressLabel(string label)
    {
        _addressLabel = label;
        AddressBox.Text = label;
        AddressBox.SetResourceReference(ForegroundProperty, SystemColors.GrayTextBrushKey);
    }

    private void AddressBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_addressLabel is null || AddressBox.Text == _addressLabel) return;
        _addressLabel = null;  // typed over: a path
        AddressBox.ClearValue(ForegroundProperty);
    }

    private void AddressBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // Typing replaces the label; after the click that gave the focus has placed the caret.
        if (_addressLabel is not null) Dispatcher.BeginInvoke(AddressBox.SelectAll, DispatcherPriority.Input);
    }

    private async void AddressBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        if (_addressLabel is not null) return;  // not a path
        await OpenOrBrowseAsync(AddressBox.Text.Trim().Trim('"'), focus: true);
        if (_thumbnailFolder is null) Viewer.Focus();
    }

    /// <summary>
    /// Opens a path typed, dropped or given at start: a folder shows its thumbnails (images and all),
    /// anything else opens as a book (an image: its folder, at that image).
    /// </summary>
    private async Task OpenOrBrowseAsync(string path, bool focus)
    {
        var folder = await Task.Run(() =>
        {
            try
            {
                var full = Path.GetFullPath(path.Trim().Trim('"'));
                return Directory.Exists(full) ? full : null;
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or System.Security.SecurityException)
            {
                return null;
            }
        });
        if (folder is not null) await BrowseFolderAsync(folder, select: null, focus);
        else await OpenAsync(path);
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files) await OpenOrBrowseAsync(files[0], focus: false);
    }

    // ---- Menus ------------------------------------------------------------------------------

    private async Task ShowOpenDialog()
    {
        var dialog = new OpenFileDialog
        {
            Filter = "書庫と画像|*.zip;*.cbz;*.rar;*.cbr;*.7z;*.cb7;*.jpg;*.jpeg;*.png;*.gif;*.bmp;*.tif;*.tiff;*.webp;*.avif;*.jxl|すべてのファイル|*.*",
        };
        if (dialog.ShowDialog(this) == true) await OpenAsync(dialog.FileName);
    }

    private async void Open_Click(object sender, RoutedEventArgs e) => await ShowOpenDialog();

    private void Exit_Click(object sender, RoutedEventArgs e)
    {
        _closeReason = "メニューの終了";
        Close();
    }

    private async void CloseBook_Click(object sender, RoutedEventArgs e) => await BackToShelfAsync();

    /// <summary>
    /// Closes the open book altogether: the image, the file list and the cache. The address shows
    /// <paramref name="location"/>, the folder picked in the tree.
    /// </summary>
    private void CloseBook(string location)
    {
        if (_cache is null) return;
        CloseReading();
        _cache.Dispose();
        _cache = null;
        _items = [];
        FileList.ItemsSource = null;
        _spread = default;
        Viewer.Pages = [];
        Title = "Leaflet";
        ShowAddress(location);
        SizeStatus.Text = "";
        PageStatus.Text = "";
        StatusText.Text = "";
    }

    private async void NextSpread_Click(object sender, RoutedEventArgs e) => await NextSpread();

    private async void PreviousSpread_Click(object sender, RoutedEventArgs e) => await PreviousSpread();

    private async void StepForward_Click(object sender, RoutedEventArgs e) => await StepForward();

    private async void StepBack_Click(object sender, RoutedEventArgs e) => await StepBack();

    private async void FirstPage_Click(object sender, RoutedEventArgs e) => await FirstPage();

    private async void LastPage_Click(object sender, RoutedEventArgs e) => await LastPage();

    private async void NextBook_Click(object sender, RoutedEventArgs e) => await NextBook();

    private async void PreviousBook_Click(object sender, RoutedEventArgs e) => await PreviousBook();

    private void FullScreen_Click(object sender, RoutedEventArgs e) => ToggleFullScreen();

    private void RecentMenu_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource != RecentMenu) return;
        RecentMenu.Items.Clear();
        foreach (var recent in _settings.Recent)
        {
            var location = recent.Location;
            RecentMenu.Items.Add(Item(MenuText(location), false, () => _ = OpenAsync(location)));
        }
        if (RecentMenu.Items.Count == 0) RecentMenu.Items.Add(new MenuItem { Header = "(なし)", IsEnabled = false });
    }

    private void BookmarkMenu_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource != BookmarkMenu) return;
        var items = BookmarkMenu.Items;
        items.Clear();
        var add = Item("ブックマークに追加", false, AddBookmark, "Ctrl+D");
        add.IsEnabled = _cache is not null;
        items.Add(add);
        var remove = new MenuItem { Header = "ブックマークを削除", IsEnabled = _settings.Bookmarks.Count > 0 };
        items.Add(remove);
        if (_settings.Bookmarks.Count > 0) items.Add(new Separator());
        foreach (var mark in _settings.Bookmarks)
        {
            var text = $"{MenuText(mark.Location)}  -  {Path.GetFileName(mark.PageName).Replace("_", "__")}";
            items.Add(Item(text, false, () => _ = OpenAsync(mark.Location, pageName: mark.PageName)));
            remove.Items.Add(Item(text, false, () => _settings.Bookmarks.Remove(mark)));
        }
    }

    private void AddBookmark()
    {
        if (_cache is null || _items.Count == 0) return;
        var page = _items[_spread.First].Entry.Name;
        _settings.AddBookmark(_cache.Book.Location, _spread.First, page, DateTime.Now);
        StatusText.Text = $"ブックマークに追加しました: {Path.GetFileName(_cache.Book.Location)} - {Path.GetFileName(page)}";
    }

    /// <summary>A path shortened for a menu: the last two parts. Underscores are doubled so they are not access keys.</summary>
    private static string MenuText(string location)
    {
        var parts = location.TrimEnd('\\').Split('\\');
        var text = parts.Length >= 2 ? $"{parts[^1]}  ({parts[^2]})" : location;
        return text.Replace("_", "__");
    }

    private void ImageMenuRoot_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource == ImageMenuRoot) FillImageMenu(ImageMenuRoot.Items);
    }

    private void Viewer_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var menu = Viewer.ContextMenu;
        FillImageMenu(menu.Items);
        AddSelectionItems(menu.Items);
        menu.Items.Add(new Separator());
        menu.Items.Add(Item(_isFullScreen ? "全画面表示を終了" : "全画面表示", _isFullScreen, ToggleFullScreen, "Enter"));
    }

    /// <summary>The image menu, shared by the menu bar and the right-click menu.</summary>
    private void FillImageMenu(ItemCollection items)
    {
        items.Clear();
        items.Add(Item("自動判定", _mode == PageMode.Auto, () => SetMode(PageMode.Auto)));
        items.Add(Item("単ページ", _mode == PageMode.Single, () => SetMode(PageMode.Single)));
        items.Add(Item("見開き", _mode == PageMode.Spread, () => SetMode(PageMode.Spread)));
        items.Add(Item("表紙を単ページにする", _coverSingle, () =>
        {
            _coverSingle = !_coverSingle;
            _ = Relayout();
        }));
        items.Add(new Separator());
        items.Add(Item("右綴じ", _layout.Binding == Binding.Right, () => SetLayout(_layout with { Binding = Binding.Right })));
        items.Add(Item("左綴じ", _layout.Binding == Binding.Left, () => SetLayout(_layout with { Binding = Binding.Left })));
        items.Add(new Separator());
        items.Add(Item("ウィンドウに合わせる", _layout.Fit == FitMode.Window, () => SetLayout(_layout with { Fit = FitMode.Window })));
        items.Add(Item("幅に合わせる", _layout.Fit == FitMode.Width, () => SetLayout(_layout with { Fit = FitMode.Width })));
        items.Add(Item("高さに合わせる", _layout.Fit == FitMode.Height, () => SetLayout(_layout with { Fit = FitMode.Height })));
        items.Add(Item("原寸", _layout.Fit == FitMode.Original, () => SetLayout(_layout with { Fit = FitMode.Original })));
        items.Add(Item("拡大はしない", _layout.NoEnlarge, () => SetLayout(_layout with { NoEnlarge = !_layout.NoEnlarge })));
        items.Add(Item("2 枚の高さを揃える", _layout.EqualHeight, () => SetLayout(_layout with { EqualHeight = !_layout.EqualHeight })));
        items.Add(new Separator());
        var scaling = new MenuItem { Header = "補間" };
        foreach (var (name, mode) in new[]
                 {
                     ("高品質", BitmapScalingMode.HighQuality),
                     ("標準", BitmapScalingMode.Linear),
                     ("ニアレストネイバー", BitmapScalingMode.NearestNeighbor),
                 })
        {
            scaling.Items.Add(Item(name, Viewer.ScalingMode == mode, () => Viewer.ScalingMode = mode));
        }
        items.Add(scaling);
    }

    private static MenuItem Item(string header, bool isChecked, Action action, string? gesture = null)
    {
        var item = new MenuItem { Header = header, IsChecked = isChecked, InputGestureText = gesture ?? "" };
        item.Click += (_, _) => action();
        return item;
    }

    private void SetMode(PageMode mode)
    {
        _mode = mode;
        _ = Relayout();
    }

    private void SetLayout(LayoutOptions layout)
    {
        _layout = layout;
        Viewer.Options = layout;
    }

    private void ToggleFullScreen()
    {
        _isFullScreen = !_isFullScreen;
        var visibility = _isFullScreen ? Visibility.Collapsed : Visibility.Visible;
        if (_isFullScreen)
        {
            _leftWidth = LeftColumn.Width;
            _restoreState = WindowState;
            LeftColumn.Width = new GridLength(0);
            SplitterColumn.Width = new GridLength(0);
            WindowStyle = WindowStyle.None;
            // Re-maximize so that the borderless window covers the taskbar.
            WindowState = WindowState.Normal;
            WindowState = WindowState.Maximized;
        }
        else
        {
            LeftColumn.Width = _leftWidth;
            SplitterColumn.Width = new GridLength(4);
            WindowStyle = WindowStyle.SingleBorderWindow;
            WindowState = _restoreState;
        }
        LeftPane.Visibility = visibility;
        MainSplitter.Visibility = visibility;
        AddressPanel.Visibility = visibility;
        StatusPanel.Visibility = visibility;
        PlaceMenu(overlay: _isFullScreen);
        if (Thumbs.IsVisible) FocusInside(Thumbs);
        else Viewer.Focus();
    }

    // ---- Menu in full screen ----------------------------------------------------------------
    //
    // In full screen the menu lies over the top of the image, so showing and hiding it does not move
    // the image. It hides after a few seconds and comes back on mouse moves, clicks and keys other than
    // page turning.

    private static readonly TimeSpan MenuHideDelay = TimeSpan.FromSeconds(3);
    private DispatcherTimer? _menuTimer;
    private Point? _lastMousePosition;

    private void PlaceMenu(bool overlay)
    {
        if (overlay == (MainMenu.Parent == RootGrid)) return;
        ((Panel)MainMenu.Parent).Children.Remove(MainMenu);
        if (overlay)
        {
            MainMenu.VerticalAlignment = VerticalAlignment.Top;
            Panel.SetZIndex(MainMenu, 1);
            RootGrid.Children.Add(MainMenu);
            // Full screen starts with the menu hidden; a real mouse move shows it. The cursor's place on
            // the screen now is the start, so the "move" WPF reports when the window grows under a still
            // mouse does not count. (The window may not have moved yet, so ask the screen, not the window.)
            _menuTimer?.Stop();
            MainMenu.Visibility = Visibility.Collapsed;
            _lastMousePosition = GetCursorPos(out var cursor) ? new Point(cursor.X, cursor.Y) : null;
        }
        else
        {
            _menuTimer?.Stop();
            MainMenu.Visibility = Visibility.Visible;
            RootDock.Children.Insert(0, MainMenu);
        }
    }

    /// <summary>In full screen: shows the menu and hides it again after <see cref="MenuHideDelay"/>.</summary>
    private void ShowMenuForAWhile()
    {
        if (!_isFullScreen) return;
        MainMenu.Visibility = Visibility.Visible;
        if (_menuTimer is null)
        {
            _menuTimer = new DispatcherTimer { Interval = MenuHideDelay };
            _menuTimer.Tick += (_, _) =>
            {
                // Keep it while it is in use: a submenu open, the keyboard in it, or the mouse over it.
                if (MainMenu.IsKeyboardFocusWithin || MainMenu.IsMouseOver
                    || MainMenu.Items.OfType<MenuItem>().Any(i => i.IsSubmenuOpen))
                {
                    return;
                }
                _menuTimer.Stop();
                if (_isFullScreen) MainMenu.Visibility = Visibility.Collapsed;
            };
        }
        _menuTimer.Stop();
        _menuTimer.Start();
    }

    private void OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isFullScreen) return;
        // WPF also reports a "move" when the layout changes under a still mouse: only real moves count.
        var position = PointToScreen(e.GetPosition(this));
        if (_lastMousePosition is { } last && Math.Abs(position.X - last.X) + Math.Abs(position.Y - last.Y) < 4) return;
        _lastMousePosition = position;
        ShowMenuForAWhile();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out NativePoint point);

    /// <summary>Keys that turn pages (or modifiers on their own) leave the menu hidden.</summary>
    private static bool IsPageKey(Key key) => key is Key.Up or Key.Down or Key.Left or Key.Right
        or Key.PageUp or Key.PageDown or Key.Home or Key.End
        or Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift;
}
