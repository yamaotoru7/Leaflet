using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Leaflet.App.Files;
using Leaflet.App.Imaging;
using Leaflet.App.Thumbnails;
using Leaflet.App.Tree;
using Leaflet.Core.Books;
using Leaflet.Core.Files;
using Leaflet.Core.Search;
using Leaflet.Core.Settings;
using Leaflet.Core.Thumbnails;

namespace Leaflet.App;

// ---- Files: copy, move, delete, rename, new folder ---------------------------------------
//
// The thumbnail list, the file list showing it and the folder tree handle files the way Explorer does
// (docs/04-file-operations.md): several items selected, Ctrl+C / Ctrl+X / Ctrl+V through the clipboard
// (to and from Explorer), Delete to the recycle bin, F2 to rename in place, Ctrl+Shift+N for a new folder,
// dragging to and from Explorer and onto the folders of the tree and the list, and a right-click menu.
// Windows' own file operation does the work (ShellFileOperation); Leaflet then lists the folders again
// and lets the settings follow the books that moved.
public partial class MainWindow
{
    private nint OwnerHandle => new WindowInteropHelper(this).Handle;

    /// <summary>The tree node right-clicked last: the tree's menu acts on it without selecting it.</summary>
    private TreeNode? _contextNode;

    /// <summary>The item whose name is being edited in place.</summary>
    private IFileItem? _renaming;

    /// <summary>Tree nodes shown faded as cut, to unmark them.</summary>
    private List<TreeNode> _cutNodes = [];

    // ---- What the keys act on ----------------------------------------------------------

    /// <summary>The items the keys act on: the selected thumbnails (or the file list rows showing them), or the tree's selected node.</summary>
    private List<IFileItem> FocusedItems()
    {
        if (FolderTree.IsKeyboardFocusWithin) return FolderTree.SelectedItem is TreeNode { IsFileItem: true } node ? [node] : [];
        if (Thumbs.IsKeyboardFocusWithin || (FileList.IsKeyboardFocusWithin && _thumbnailFolder is not null)) return SelectedThumbnails();
        return [];
    }

    /// <summary>The selected thumbnails, in the order of the list.</summary>
    private List<IFileItem> SelectedThumbnails()
    {
        if (Thumbs.ItemsSource is not List<ThumbnailItem> items) return [];
        var selected = Thumbs.SelectedItems.Cast<object>().ToHashSet();
        return items.Where(selected.Contains).Cast<IFileItem>().ToList();
    }

    /// <summary>Where Ctrl+V and a new folder go: the tree's folder, or the folder shown as thumbnails (not search results).</summary>
    private string? FocusedFolder()
    {
        if (FolderTree.IsKeyboardFocusWithin) return FolderTree.SelectedItem is TreeNode { IsFolderItem: true } node ? node.Path : null;
        if ((Thumbs.IsKeyboardFocusWithin || FileList.IsKeyboardFocusWithin) && _thumbnailFolder is { } shown && !IsFoundShown) return shown;
        return null;
    }

    /// <summary>The keys for files. Returns whether the key was one of them and had something to act on.</summary>
    private async Task<bool> HandleFileKeyAsync(Key key)
    {
        var modifiers = Keyboard.Modifiers;
        var inTree = FolderTree.IsKeyboardFocusWithin;
        if (FileList.IsKeyboardFocusWithin && _thumbnailFolder is null && _cache is not null && modifiers == ModifierKeys.Control
            && key is Key.C or Key.S && SelectedPages() is { Count: > 0 } pages)
        {
            await (key == Key.C ? CopyPagesAsync(pages) : SavePagesAsync(pages));
            return true;
        }
        if (!inTree && !Thumbs.IsKeyboardFocusWithin && !(FileList.IsKeyboardFocusWithin && _thumbnailFolder is not null)) return false;
        switch (key)
        {
            case Key.C or Key.X when modifiers == ModifierKeys.Control:
                var items = FocusedItems();
                if (items.Count == 0) return false;
                PutOnClipboard(items, cut: key == Key.X);
                return true;
            case Key.V when modifiers == ModifierKeys.Control:
                if (FocusedFolder() is not { } target) return false;
                await PasteAsync(target);
                return true;
            case Key.Delete when modifiers is ModifierKeys.None or ModifierKeys.Shift:
                var doomed = FocusedItems();
                if (doomed.Count == 0) return false;
                await DeleteAsync(doomed, permanently: modifiers == ModifierKeys.Shift);
                return true;
            case Key.F2 when modifiers == ModifierKeys.None:
                if (FocusedItems() is not [var one]) return false;
                BeginRename(one);
                return true;
            case Key.N when modifiers == (ModifierKeys.Control | ModifierKeys.Shift):
                if (FocusedFolder() is not { } folder) return false;
                await NewFolderAsync(folder, inTree);
                return true;
        }
        return false;
    }

    // ---- Clipboard ---------------------------------------------------------------------

    private void PutOnClipboard(IReadOnlyList<IFileItem> items, bool cut)
    {
        if (items.Count == 0) return;
        var error = FileClipboard.Put(items.Select(i => i.Path).ToList(), cut);
        StatusText.Text = error ?? (items.Count == 1 ? items[0].Name : $"{items.Count} 個") + (cut ? " を切り取りました" : " をコピーしました");
        MarkCut();
    }

    /// <summary>Fades the items Leaflet cut that are still on the clipboard, in the list and in the tree.</summary>
    private void MarkCut()
    {
        var cut = FileClipboard.CutPaths();
        if (Thumbs.ItemsSource is List<ThumbnailItem> items)
        {
            foreach (var item in items) item.IsCut = cut.Contains(item.Path);
        }
        foreach (var node in _cutNodes) node.IsCut = false;
        _cutNodes = [];
        foreach (var path in cut)
        {
            if (Path.GetDirectoryName(path) is not { } parent) continue;
            foreach (var folder in _tree.FindListed(parent))
            {
                foreach (var node in folder.Children.Where(c => string.Equals(c.Path, path, StringComparison.OrdinalIgnoreCase)))
                {
                    node.IsCut = true;
                    _cutNodes.Add(node);
                }
            }
        }
    }

    private async Task PasteAsync(string folder)
    {
        if (FileClipboard.Get() is not { } clipboard)
        {
            StatusText.Text = "貼り付けるファイルがありません";
            return;
        }
        var (paths, cut) = clipboard;
        await TransferAsync(paths, folder, cut ? FileAction.Move : FileAction.Copy, clearClipboard: cut);
    }

    // ---- Operations --------------------------------------------------------------------

    /// <summary>Copies or moves files into a folder (paste, drop).</summary>
    /// <param name="clearClipboard">A cut was pasted: empty the clipboard once moved.</param>
    private async Task TransferAsync(IReadOnlyList<string> sources, string folder, FileAction action, bool clearClipboard = false)
    {
        if (FileRules.IntoItself(sources, folder))
        {
            StatusText.Text = "フォルダーをそれ自身の中へは" + (action == FileAction.Move ? "移せません" : "コピーできません");
            return;
        }
        // Moving to where they are does nothing.
        if (action == FileAction.Move) sources = sources.Where(s => !FileRules.IsIn(s, folder)).ToList();
        if (sources.Count == 0 || action == FileAction.None) return;
        var focus = CaptureFocus();
        if (action == FileAction.Move) await CloseBookUnder(sources);
        FileOperationResult result;
        try
        {
            if (action == FileAction.Move)
            {
                result = await ShellFileOperation.MoveAsync(OwnerHandle, sources, folder);
            }
            else
            {
                // A copy into the folder it is in becomes "… - コピー", as in Explorer; the others ask when a name is taken.
                var here = sources.Where(s => FileRules.IsIn(s, folder)).ToList();
                var elsewhere = sources.Except(here).ToList();
                var parts = new List<FileOperationResult>();
                if (elsewhere.Count > 0) parts.Add(await ShellFileOperation.CopyAsync(OwnerHandle, elsewhere, folder, renameOnCollision: false));
                if (here.Count > 0) parts.Add(await ShellFileOperation.CopyAsync(OwnerHandle, here, folder, renameOnCollision: true));
                result = new FileOperationResult(parts.Any(p => p.Aborted), parts.SelectMany(p => p.Moved).ToList(), parts.SelectMany(p => p.Created).ToList());
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = (action == FileAction.Move ? "移動" : "コピー") + "できませんでした: " + ex.Message;
            return;
        }
        if (clearClipboard && result.Moved.Count > 0) FileClipboard.ClearAfterMove();
        var changed = new List<string> { folder };
        if (action == FileAction.Move) changed.AddRange(sources.Select(s => Path.GetDirectoryName(s.TrimEnd('\\'))).OfType<string>());
        await AfterFileOperationAsync(result, changed, result.Created, focus);
        StatusText.Text = $"{result.Created.Count} 個を{(action == FileAction.Move ? "移動" : "コピー")}しました" + (result.Aborted ? "（中止したものがあります）" : "");
    }

    private async Task DeleteAsync(IReadOnlyList<IFileItem> items, bool permanently)
    {
        var paths = items.Select(i => i.Path).ToList();
        var focus = CaptureFocus();
        // After deleting, the item after the deleted ones is selected (or the one before them).
        string? next = null;
        if (items[0] is ThumbnailItem && Thumbs.ItemsSource is List<ThumbnailItem> shown)
        {
            var doomed = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var last = shown.FindLastIndex(i => doomed.Contains(i.Path));
            var first = shown.FindIndex(i => doomed.Contains(i.Path));
            next = shown.Skip(last + 1).FirstOrDefault(i => !doomed.Contains(i.Path))?.Path
                ?? shown.Take(Math.Max(0, first)).LastOrDefault(i => !doomed.Contains(i.Path))?.Path;
        }
        await CloseBookUnder(paths);
        FileOperationResult result;
        try
        {
            result = await ShellFileOperation.DeleteAsync(OwnerHandle, paths, recycle: !permanently);
        }
        catch (Exception ex)
        {
            StatusText.Text = "削除できませんでした: " + ex.Message;
            return;
        }
        var parents = paths.Select(p => Path.GetDirectoryName(p.TrimEnd('\\'))).OfType<string>().ToList();
        await AfterFileOperationAsync(result, parents, next is null ? [] : [next], focus);
        var gone = await Task.Run(() => paths.Count(p => !Directory.Exists(p) && !File.Exists(p)));
        StatusText.Text = gone == 0 ? "削除しませんでした" : $"{gone} 個を{(permanently ? "削除しました" : "ごみ箱に移しました")}";
    }

    /// <summary>Ctrl+Shift+N or the menu: a new folder, then its name is edited in place, as in Explorer.</summary>
    /// <param name="inTree">Edit the name in the tree (otherwise in the thumbnail list).</param>
    private async Task NewFolderAsync(string folder, bool inTree)
    {
        var name = await Task.Run(() => FileRules.UniqueName("新しいフォルダー",
            n => Directory.Exists(Path.Combine(folder, n)) || File.Exists(Path.Combine(folder, n))));
        var focus = CaptureFocus();
        FileOperationResult result;
        try
        {
            result = await ShellFileOperation.NewFolderAsync(OwnerHandle, folder, name);
        }
        catch (Exception ex)
        {
            StatusText.Text = "フォルダーを作れませんでした: " + ex.Message;
            return;
        }
        if (result.Created is not [var created, ..]) return;
        await AfterFileOperationAsync(result, [folder], [created], focus);
        IFileItem? item = null;
        if (!inTree && Thumbs.ItemsSource is List<ThumbnailItem> items)
        {
            item = items.FirstOrDefault(i => string.Equals(i.Path, created, StringComparison.OrdinalIgnoreCase));
        }
        if (item is null)
        {
            // In the tree: the folder it is in is opened to show it.
            foreach (var parent in _tree.FindListed(folder))
            {
                parent.IsExpanded = true;
                await parent.RefreshAsync();
                item ??= parent.Children.FirstOrDefault(c => string.Equals(c.Path, created, StringComparison.OrdinalIgnoreCase));
            }
        }
        if (item is not null) BeginRename(item);
    }

    // ---- Rename in place ---------------------------------------------------------------

    private void BeginRename(IFileItem item)
    {
        if (_renaming is { } other) other.IsRenaming = false;
        if (item is ThumbnailItem thumbnail)
        {
            Thumbs.SelectedItem = thumbnail;
            Thumbs.ScrollIntoView(thumbnail);
        }
        else if (item is TreeNode node && FindTreeItem(FolderTree, node) is { } container)
        {
            container.BringIntoView();
        }
        _renaming = item;
        item.IsRenaming = true;  // the box appears: RenameBox_IsVisibleChanged
    }

    private void RenameBox_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not TextBox box || !box.IsVisible || box.DataContext is not IFileItem { IsRenaming: true } item) return;
        box.Text = item.Name;
        // As in Explorer, the name without the extension is selected.
        var stem = item.IsFolderItem ? item.Name.Length : Path.GetFileNameWithoutExtension(item.Name).Length;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            box.Focus();
            box.Select(0, stem);
        });
    }

    private async void RenameBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // Clicking elsewhere keeps the new name, as in Explorer.
        if (sender is TextBox box) await CommitRenameAsync(box);
    }

    private void CancelRename(TextBox box)
    {
        if (box.DataContext is not IFileItem { IsRenaming: true } item) return;
        item.IsRenaming = false;
        _renaming = null;
        RefocusAfterRename(item);
    }

    private async Task CommitRenameAsync(TextBox box)
    {
        if (box.DataContext is not IFileItem { IsRenaming: true } item) return;
        item.IsRenaming = false;
        _renaming = null;
        var name = box.Text.Trim();
        if (name.Length == 0 || name == item.Name)
        {
            RefocusAfterRename(item);
            return;
        }
        if (FileRules.NameProblem(name) is { } problem)
        {
            MessageBox.Show(this, problem, "名前の変更", MessageBoxButton.OK, MessageBoxImage.Warning);
            BeginRename(item);
            return;
        }
        if (!item.IsFolderItem && !string.Equals(Path.GetExtension(name), Path.GetExtension(item.Name), StringComparison.OrdinalIgnoreCase)
            && MessageBox.Show(this, "拡張子を変更すると、書庫として開けなくなることがあります。\n変更しますか?", "名前の変更",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            RefocusAfterRename(item);
            return;
        }
        Action focus = item is TreeNode ? () => FocusInside(FolderTree) : CaptureFocus();
        await CloseBookUnder([item.Path]);
        FileOperationResult result;
        try
        {
            result = await ShellFileOperation.RenameAsync(OwnerHandle, item.Path, name);
        }
        catch (Exception ex)
        {
            StatusText.Text = "名前を変えられませんでした: " + ex.Message;
            return;
        }
        var parent = Path.GetDirectoryName(item.Path.TrimEnd('\\'));
        await AfterFileOperationAsync(result, parent is null ? [] : [parent], result.Created, focus);
    }

    private void RefocusAfterRename(IFileItem item)
    {
        if (item is TreeNode) FocusInside(FolderTree);
        else if (Thumbs.IsVisible) FocusInside(Thumbs);
    }

    // ---- After an operation ------------------------------------------------------------

    /// <summary>Remembers where the keyboard focus was (the dialogs of Windows take it), to put it back.</summary>
    private Action CaptureFocus()
    {
        if (FolderTree.IsKeyboardFocusWithin) return () => FocusInside(FolderTree);
        if (FileList.IsKeyboardFocusWithin) return () => FocusInside(FileList);
        if (Thumbs.IsKeyboardFocusWithin) return () => FocusInside(Thumbs);
        return () => { };
    }

    /// <summary>A book being moved, renamed or deleted is closed first (its archive is open), back to the shelf.</summary>
    private async Task CloseBookUnder(IReadOnlyList<string> paths)
    {
        if (_cache is null) return;
        var book = _cache.Book is ArchiveBook archive ? archive.Path : _cache.Book.Location;
        if (paths.Any(p => FolderIndex.IsSameOrUnder(book, p))) await BackToShelfAsync();
    }

    /// <summary>
    /// After files changed in <paramref name="folders"/>: the settings follow what moved, the tree, the search
    /// indexes and the thumbnail list are listed again, and <paramref name="select"/> is selected.
    /// </summary>
    private async Task AfterFileOperationAsync(FileOperationResult result, IEnumerable<string> folders, IReadOnlyList<string> select, Action focus)
    {
        foreach (var (from, to) in result.Moved) _settings.Relocate(from, to);
        var changed = folders.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var folder in changed)
        {
            foreach (var node in _tree.FindListed(folder)) _ = node.RefreshAsync();
        }
        // The indexes of the search that hold these folders read them again (only them).
        var reindexing = changed.Where(_folderSearch.Holds).Select(ReindexAsync).ToList();

        if (_thumbnailFolder is { } shown)
        {
            // The folder shown was moved or renamed: show it where it is now.
            foreach (var (from, to) in result.Moved)
            {
                if (FileRules.Relocate(shown, from, to) is { } now && !AppSettings.SameLocation(now, shown))
                {
                    EndSearch();
                    await BrowseFolderAsync(now, select.FirstOrDefault(), focus: true);
                    MarkCut();
                    return;
                }
            }
            if (!await Task.Run(() => Directory.Exists(shown)))
            {
                // Deleted: the folder above it.
                if (Path.GetDirectoryName(shown.TrimEnd('\\')) is { } above)
                {
                    EndSearch();
                    await BrowseFolderAsync(above, shown, focus: true);
                }
            }
            else if (IsSearchShown)
            {
                await Task.WhenAll(reindexing);
                await UpdateSearchResultsAsync(always: false);
                SelectThumbnails(select);
            }
            else if (!IsRecommendShown && changed.Any(f => AppSettings.SameLocation(f, shown)))
            {
                var keep = select.Count > 0 ? select : SelectedThumbnails().Select(i => i.Path).ToList();
                await ListFolderAsync(shown, keep.FirstOrDefault(), focus: false);
                SelectThumbnails(keep);
            }
        }
        MarkCut();
        focus();
    }

    private async Task ReindexAsync(string folder)
    {
        try
        {
            await _folderSearch.RefreshAsync(folder, null, CancellationToken.None);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"索引を更新できませんでした: {folder}: {ex.Message}");
        }
    }

    /// <summary>Selects these items of the thumbnail list (the first one leads), when they are in it.</summary>
    private void SelectThumbnails(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0 || Thumbs.ItemsSource is not List<ThumbnailItem> items) return;
        var wanted = paths.Select(p => p.TrimEnd('\\')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var found = items.Where(i => wanted.Contains(i.Path)).ToList();
        if (found.Count == 0) return;
        Thumbs.SelectedItems.Clear();
        foreach (var item in found) Thumbs.SelectedItems.Add(item);
        Thumbs.ScrollIntoView(found[0]);
    }

    // ---- Watching the folder shown -----------------------------------------------------

    private IDisposable? _shownWatcher;
    private string? _shownWatched;
    private DispatcherTimer? _shownTimer;

    /// <summary>
    /// The thumbnail list follows changes made elsewhere (Explorer, a drag to it) in the folder it shows.
    /// Null stops watching.
    /// </summary>
    private void WatchShownFolder(string? folder)
    {
        if (_shownWatcher is not null && folder is not null && _shownWatched is { } old && AppSettings.SameLocation(old, folder)) return;
        _shownWatcher?.Dispose();
        _shownWatcher = null;
        _shownWatched = null;
        _shownTimer?.Stop();
        if (folder is null) return;
        // Watched from the drive's root, so that the folder is not held open (FolderWatchHub).
        // A drive that cannot be watched follows on F5 only.
        IDisposable? watcher = null;
        watcher = FolderWatchHub.Shared.Watch(folder, () => Dispatcher.BeginInvoke(() => ScheduleRelist(watcher!)));
        _shownWatcher = watcher;
        _shownWatched = folder;
    }

    private void ScheduleRelist(IDisposable watcher)
    {
        if (!ReferenceEquals(watcher, _shownWatcher)) return;
        if (_shownTimer is null)
        {
            _shownTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _shownTimer.Tick += async (_, _) =>
            {
                _shownTimer.Stop();
                await RelistIfChangedAsync();
            };
        }
        _shownTimer.Stop();
        _shownTimer.Start();
    }

    /// <summary>Lists the folder shown again when what is in it changed, keeping the selection and the focus.</summary>
    private async Task RelistIfChangedAsync()
    {
        if (_thumbnailFolder is not { } folder || IsFoundShown) return;
        if (_renaming is not null || _dragStart is not null)
        {
            _shownTimer?.Start();  // not while a name is edited or a drag is starting: later
            return;
        }
        var children = await Task.Run(() =>
        {
            try
            {
                return FolderListing.Entries(folder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                return [];
            }
        });
        if (!AppSettings.SameLocation(_thumbnailFolder ?? "", folder) || IsFoundShown || Thumbs.ItemsSource is not List<ThumbnailItem> shown) return;
        if (shown.Select(i => i.Path).SequenceEqual(children.Select(c => c.FullName), StringComparer.OrdinalIgnoreCase)) return;
        var keep = SelectedThumbnails().Select(i => i.Path).ToList();
        var focus = Thumbs.IsKeyboardFocusWithin;
        await ListFolderAsync(folder, keep.FirstOrDefault(), focus);
        SelectThumbnails(keep);
    }

    // ---- Dragging out ------------------------------------------------------------------

    /// <summary>Where the left button went down on an item that may be dragged, and on which list or tree.</summary>
    private Point? _dragStart;
    private FrameworkElement? _dragOrigin;

    /// <summary>A click on one of several selected items selects it alone on release, unless it starts a drag.</summary>
    private object? _deferredClick;

    private void FileDrag_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = null;
        _deferredClick = null;
        if (e.OriginalSource is not DependencyObject source || FindAncestor<TextBox>(source) is not null
            || FindAncestor<ScrollBar>(source) is not null)
        {
            return;
        }
        if (sender == FolderTree)
        {
            if (FindAncestor<TreeViewItem>(source)?.DataContext is TreeNode { IsFileItem: true })
            {
                _dragStart = e.GetPosition(this);
                _dragOrigin = FolderTree;
            }
            return;
        }
        if (sender is not ListBox list || (list == FileList && _thumbnailFolder is null)) return;
        if (ItemsControl.ContainerFromElement(list, source) is not ListBoxItem container) return;
        _dragStart = e.GetPosition(this);
        _dragOrigin = list;
        if (container.IsSelected && list.SelectedItems.Count > 1 && Keyboard.Modifiers == ModifierKeys.None && e.ClickCount == 1)
        {
            // Keep the selection for a drag of all of them.
            e.Handled = true;
            container.Focus();
            _deferredClick = container.DataContext;
        }
    }

    private void FileDrag_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_deferredClick is { } item && sender is ListBox list)
        {
            list.SelectedItems.Clear();
            list.SelectedItem = item;
        }
        _deferredClick = null;
        _dragStart = null;
    }

    private void FileDrag_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragStart is not { } start || e.LeftButton != MouseButtonState.Pressed || !ReferenceEquals(sender, _dragOrigin)) return;
        var now = e.GetPosition(this);
        if (Math.Abs(now.X - start.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(now.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }
        _dragStart = null;
        _deferredClick = null;
        List<string> paths = sender == FolderTree
            ? FolderTree.SelectedItem is TreeNode { IsFileItem: true } node ? [node.Path] : []
            : SelectedThumbnails().Select(i => i.Path).ToList();
        if (paths.Count == 0) return;
        _droppedHere = false;
        BeginDragOut(paths);
        _draggingOut = true;
        try
        {
            // To Explorer, the desktop, another app, or a folder in Leaflet (FileDrop_Drop).
            DragDrop.DoDragDrop((DependencyObject)sender, FileClipboard.Data(paths), DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);
        }
        finally
        {
            _draggingOut = false;
            SetDropTarget(null);
            EndDragOut(paths);
        }
    }

    // ---- Following what was dragged out ------------------------------------------------

    /// <summary>The files dragged to another app, until it is known whether it moved them (and where to).</summary>
    private readonly DragOutTracker _dragOut = new(TimeSpan.FromMinutes(10));

    private ShellChangeListener? _shellChanges;
    private DispatcherTimer? _dragOutTimer;

    /// <summary>A drag from Leaflet's own tree or lists is going on.</summary>
    private bool _draggingOut;

    /// <summary>The drag ended in Leaflet, which moves the files itself (TransferAsync).</summary>
    private bool _droppedHere;

    private void BeginDragOut(IReadOnlyList<string> paths)
    {
        _dragOut.Begin(paths, DateTime.UtcNow);
        if (_shellChanges is not null) return;
        try
        {
            _shellChanges = new ShellChangeListener(this);
            _shellChanges.Changed += (kind, path, newPath) =>
            {
                if (_dragOut.Observe(kind, path, newPath)) ScheduleDragOutCheck(TimeSpan.FromMilliseconds(500));
            };
        }
        catch (Exception ex)
        {
            // Without the shell's reports, files moved elsewhere are still seen to be gone (CheckDragOutAsync).
            System.Diagnostics.Trace.TraceWarning("シェルの変更通知を受け取れません: " + ex.Message);
        }
    }

    private void EndDragOut(IReadOnlyList<string> paths)
    {
        if (_droppedHere)
        {
            _dragOut.Forget(paths);
            StopFollowingDragOut();
            return;
        }
        // Explorer usually has moved them by now; a long move ends later and is reported then.
        ScheduleDragOutCheck(TimeSpan.FromMilliseconds(300));
        // A copy is never reported as gone: stop following it in the end.
        var expiry = new DispatcherTimer { Interval = TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(5) };
        expiry.Tick += async (_, _) =>
        {
            expiry.Stop();
            await CheckDragOutAsync();
        };
        expiry.Start();
    }

    private void ScheduleDragOutCheck(TimeSpan after)
    {
        if (_dragOutTimer is null)
        {
            _dragOutTimer = new DispatcherTimer();
            _dragOutTimer.Tick += async (_, _) =>
            {
                _dragOutTimer.Stop();
                await CheckDragOutAsync();
            };
        }
        _dragOutTimer.Stop();
        _dragOutTimer.Interval = after;
        _dragOutTimer.Start();
    }

    /// <summary>
    /// Files dragged out that another app moved (or deleted): as after a move in Leaflet, the lists and the
    /// tree are read again, the folder shown follows to its new place, and the settings follow the books.
    /// </summary>
    private async Task CheckDragOutAsync()
    {
        var gone = await Task.Run(() => _dragOut.Resolve(p => Directory.Exists(p) || File.Exists(p), DateTime.UtcNow));
        StopFollowingDragOut();
        if (gone.Count == 0) return;
        var moved = gone.Where(g => g.To is not null).Select(g => (g.From, To: g.To!)).ToList();
        var folders = gone.Select(g => Path.GetDirectoryName(g.From))
            .Concat(moved.Select(m => Path.GetDirectoryName(m.To)))
            .OfType<string>();
        await CloseBookUnder(gone.Select(g => g.From).ToList());
        var result = new FileOperationResult(false, moved, moved.Select(m => m.To).ToList());
        await AfterFileOperationAsync(result, folders, [], CaptureFocus());
        StatusText.Text = moved.Count == gone.Count ? $"{gone.Count} 個がほかの場所へ移動しました" : $"{gone.Count} 個がこの場所から無くなりました";
    }

    private void StopFollowingDragOut()
    {
        if (_dragOut.Active || _shellChanges is null) return;
        _shellChanges.Dispose();
        _shellChanges = null;
    }

    // ---- Dropping in -------------------------------------------------------------------

    private IFileItem? _dropTarget;
    private TreeNode? _hoverNode;
    private DispatcherTimer? _expandTimer;

    /// <summary>
    /// The folder files dropped here would go into: a folder in the tree or the list, or (on the list
    /// elsewhere) the folder shown. Null where a drop opens the file instead (the image, the search results).
    /// </summary>
    private (string? Folder, IFileItem? Item) DropFolder(object sender, object originalSource)
    {
        if (originalSource is not DependencyObject source) return (null, null);
        if (sender == FolderTree)
        {
            return FindAncestor<TreeViewItem>(source)?.DataContext is TreeNode { IsFolderItem: true } node ? (node.Path, node) : (null, null);
        }
        if (sender is not ListBox list || _thumbnailFolder is null) return (null, null);
        if (ItemsControl.ContainerFromElement(list, source) is ListBoxItem { DataContext: ThumbnailItem { IsFolderItem: true } folder })
        {
            return (folder.Path, folder);
        }
        return IsFoundShown ? (null, null) : (_thumbnailFolder, null);
    }

    private void FileDrop_DragOver(object sender, DragEventArgs e)
    {
        var (folder, item) = DropFolder(sender, e.OriginalSource);
        if (sender == FolderTree) FollowDragInTree(e);
        else if (sender is ListBox list) ScrollNearEdge(list, e);
        if (folder is null || e.Data.GetData(DataFormats.FileDrop) is not string[] sources)
        {
            // Not files, or not a folder here: the window may open the file instead.
            SetDropTarget(null);
            return;
        }
        e.Handled = true;
        var action = DropActionOf(e, sources, folder);
        e.Effects = action switch
        {
            FileAction.Copy => DragDropEffects.Copy,
            FileAction.Move => DragDropEffects.Move,
            _ => DragDropEffects.None,
        };
        SetDropTarget(action == FileAction.None ? null : item);
    }

    private void FileDrop_DragLeave(object sender, DragEventArgs e) => SetDropTarget(null);

    private void FileDrop_Drop(object sender, DragEventArgs e)
    {
        SetDropTarget(null);
        _expandTimer?.Stop();
        var (folder, _) = DropFolder(sender, e.OriginalSource);
        if (folder is null || e.Data.GetData(DataFormats.FileDrop) is not string[] sources) return;
        e.Handled = true;
        _droppedHere = true;
        var action = DropActionOf(e, sources, folder);
        // A move is done here: the source must not delete the files itself (Explorer's "optimized move").
        e.Effects = action == FileAction.Copy ? DragDropEffects.Copy : DragDropEffects.None;
        if (action == FileAction.None) return;
        // After the drag has ended, so that the source (Explorer) is not kept waiting.
        Dispatcher.BeginInvoke(async () => await TransferAsync(sources, folder, action));
    }

    private FileAction DropActionOf(DragEventArgs e, string[] sources, string folder)
    {
        // Dragged from Leaflet back into the folder the files are in: nothing, even with Ctrl. A Ctrl+click that
        // moves a little starts a drag, and the copies ("… - コピー") it would make are never what was meant.
        if (_draggingOut && sources.All(s => FileRules.IsIn(s, folder))) return FileAction.None;
        var ctrl = e.KeyStates.HasFlag(DragDropKeyStates.ControlKey);
        var shift = e.KeyStates.HasFlag(DragDropKeyStates.ShiftKey);
        var action = FileRules.DropAction(sources, folder, ctrl, shift);
        // The source may not allow a move (or a copy).
        if (action == FileAction.Move && !e.AllowedEffects.HasFlag(DragDropEffects.Move)) action = e.AllowedEffects.HasFlag(DragDropEffects.Copy) ? FileAction.Copy : FileAction.None;
        if (action == FileAction.Copy && !e.AllowedEffects.HasFlag(DragDropEffects.Copy)) action = FileAction.None;
        return action;
    }

    private void SetDropTarget(IFileItem? item)
    {
        if (ReferenceEquals(item, _dropTarget)) return;
        if (_dropTarget is not null) _dropTarget.IsDropTarget = false;
        _dropTarget = item;
        if (item is not null) item.IsDropTarget = true;
    }

    /// <summary>While dragging over the tree: a folder held over opens, and the tree scrolls near its top and bottom.</summary>
    private void FollowDragInTree(DragEventArgs e)
    {
        var node = e.OriginalSource is DependencyObject source ? FindAncestor<TreeViewItem>(source)?.DataContext as TreeNode : null;
        if (!ReferenceEquals(node, _hoverNode))
        {
            _hoverNode = node;
            if (_expandTimer is null)
            {
                _expandTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
                _expandTimer.Tick += (_, _) =>
                {
                    _expandTimer.Stop();
                    if (_hoverNode is { IsExpanded: false, IsFolderItem: true } hovered) hovered.IsExpanded = true;
                };
            }
            _expandTimer.Stop();
            if (node is not null) _expandTimer.Start();
        }
        ScrollNearEdge(FolderTree, e);
    }

    private static void ScrollNearEdge(FrameworkElement element, DragEventArgs e)
    {
        if (FindChild<ScrollViewer>(element) is not { } scroller) return;
        var y = e.GetPosition(element).Y;
        if (y < 20) scroller.LineUp();
        else if (y > element.ActualHeight - 20) scroller.LineDown();
    }

    // ---- Right-click menu --------------------------------------------------------------

    private void FolderTree_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        _contextNode = e.OriginalSource is DependencyObject source ? FindAncestor<TreeViewItem>(source)?.DataContext as TreeNode : null;
    }

    private void FileMenu_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && FindAncestor<TextBox>(source) is not null) return;  // the box's own menu
        var element = (FrameworkElement)sender;
        var menu = element.ContextMenu;
        menu.Items.Clear();
        List<IFileItem> items;
        string? folder;
        Action? open = null;
        var inTree = sender == FolderTree;
        if (inTree)
        {
            if ((_contextNode ?? FolderTree.SelectedItem as TreeNode) is not { } node)
            {
                e.Handled = true;
                return;
            }
            items = node.IsFileItem ? [node] : [];
            folder = node.IsFolderItem ? node.Path : null;
            open = () => node.IsSelected = true;
        }
        else
        {
            if (_thumbnailFolder is null)
            {
                // The file list showing the pages of a book: copy or save the pages.
                var clickedPage = e.OriginalSource is DependencyObject row
                    && ItemsControl.ContainerFromElement(FileList, row) is ListViewItem { DataContext: PageItem p } ? p : null;
                var pages = MenuPages(clickedPage);
                if (_cache is null || pages.Count == 0)
                {
                    e.Handled = true;
                    return;
                }
                menu.Items.Add(Item("コピー(_C)", false, () => _ = CopyPagesAsync(pages), "Ctrl+C"));
                menu.Items.Add(Item("ファイルへ保存(_S)...", false, () => _ = SavePagesAsync(pages), "Ctrl+S"));
                var deletable = CanDeletePages(_cache.Book);
                menu.Items.Add(Enabled(Item(deletable ? "削除(_D)" : "削除（フォルダーと ZIP の書庫だけ）", false,
                    () => _ = DeletePagesAsync(pages)), deletable));
                if (pages is [var renamePage])
                {
                    menu.Items.Add(Enabled(Item(deletable ? "名前の変更(_M)..." : "名前の変更（フォルダーと ZIP の書庫だけ）", false,
                        () => _ = RenamePageAsync(renamePage)), deletable));
                }
                if (pages is [var titlePage] && !(titlePage.Index == 0 && IsBookTitle(_cache.Book, titlePage.Entry)))
                {
                    var book = _cache.Book;
                    menu.Items.Add(new Separator());
                    var writable = CanTakeTitle(book);
                    menu.Items.Add(Enabled(Item(writable ? "タイトルに設定(_L)" : "タイトルに設定（ZIP の書庫だけ）", false,
                        () => _ = SetPageAsTitleAsync(titlePage)), writable));
                }
                if (_cache.Book is FolderBook folderBook)
                {
                    var first = Path.Combine(folderBook.Path, pages[0].Entry.Name);
                    menu.Items.Add(new Separator());
                    menu.Items.Add(Item("エクスプローラーで表示(_E)", false, () => ShowInExplorer(first, select: true)));
                }
                return;
            }
            var onItem = e.OriginalSource is DependencyObject clicked && ItemsControl.ContainerFromElement((ItemsControl)sender, clicked) is not null;
            items = onItem ? SelectedThumbnails() : [];
            folder = IsFoundShown ? null : _thumbnailFolder;
            if (items is [ThumbnailItem only]) open = () => _ = OpenThumbnailAsync(only);
        }

        if (open is not null) menu.Items.Add(Item(items is [ThumbnailItem { IsUnsupported: true }] ? "標準のアプリで開く(_O)" : "開く(_O)", false, open, inTree ? null : "Enter"));
        if (items is [{ IsFolderItem: false } file])
        {
            menu.Items.Add(Item("アプリを指定して開く(_A)...", false, () => OpenWithChosenApp(file.Path)));
        }
        if (!inTree && items is [ThumbnailItem { IsUnsupported: false } titleSource] && !CoverFinder.IsTitle(titleSource.Name))
        {
            menu.Items.Add(Item("タイトルにする(_L)", false, () => _ = MakeTitleAsync(titleSource)));
        }
        if (items.Count > 0)
        {
            var first = items[0].Path;
            menu.Items.Add(Item("エクスプローラーで表示(_E)", false, () => ShowInExplorer(first, select: true)));
        }
        else if (folder is not null)
        {
            menu.Items.Add(Item("エクスプローラーで開く(_E)", false, () => ShowInExplorer(folder, select: false)));
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(Enabled(Item("切り取り(_T)", false, () => PutOnClipboard(items, cut: true), "Ctrl+X"), items.Count > 0));
        menu.Items.Add(Enabled(Item("コピー(_C)", false, () => PutOnClipboard(items, cut: false), "Ctrl+C"), items.Count > 0));
        var pasteInto = folder;
        menu.Items.Add(Enabled(Item("貼り付け(_P)", false, () => _ = PasteAsync(pasteInto!), "Ctrl+V"), pasteInto is not null && FileClipboard.Get() is not null));
        menu.Items.Add(new Separator());
        menu.Items.Add(Enabled(Item("削除(_D)", false, () => _ = DeleteAsync(items, permanently: false), "Delete"), items.Count > 0));
        menu.Items.Add(Enabled(Item("名前の変更(_M)", false, () => BeginRename(items[0]), "F2"), items.Count == 1));
        menu.Items.Add(new Separator());
        menu.Items.Add(Enabled(Item("新しいフォルダー(_W)", false, () => _ = NewFolderAsync(pasteInto!, inTree), "Ctrl+Shift+N"), pasteInto is not null));
    }

    /// <summary>
    /// The menu's "タイトルにする": the picture of an image, archive (its first page) or folder becomes the title
    /// image ("_title") of the folder it is in, and so that folder's picture. An old title goes to the recycle bin.
    /// </summary>
    private async Task MakeTitleAsync(ThumbnailItem item)
    {
        if (Path.GetDirectoryName(item.Path.TrimEnd('\\')) is not { } folder) return;
        StatusText.Text = "タイトルを作っています: " + item.Name;
        (string Extension, byte[] Bytes)? source;
        List<string> old;
        try
        {
            (source, old) = await Task.Run(() => (TitleImage.ReadSource(item.Path), TitleImage.Existing(folder)));
        }
        catch (Exception ex)
        {
            StatusText.Text = "タイトルにできませんでした: " + ex.Message;
            return;
        }
        if (source is not var (extension, bytes))
        {
            StatusText.Text = "画像がありません: " + item.Name;
            return;
        }
        if (old.Count > 0)
        {
            try
            {
                await ShellFileOperation.DeleteAsync(OwnerHandle, old, recycle: true, confirm: false);  // asked for by the menu
            }
            catch (Exception ex)
            {
                StatusText.Text = "前のタイトルを削除できませんでした: " + ex.Message;
                return;
            }
            if (await Task.Run(() => old.Any(File.Exists)))
            {
                StatusText.Text = "前のタイトルが残っているので、置き換えませんでした";
                return;
            }
        }
        string written;
        try
        {
            written = await Task.Run(() => TitleImage.Write(folder, extension, bytes));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText.Text = "タイトルを書き出せませんでした: " + ex.Message;
            return;
        }
        // The folders above it may show its picture: made again when seen (their own time has not changed).
        _thumbnails.ForgetAround(folder);
        // The folder watcher lists it again too; this shows it at once, with the new title selected.
        if (_thumbnailFolder is { } shown && !IsFoundShown && AppSettings.SameLocation(shown, folder))
        {
            await ShowThumbnailsAsync(shown, written, Thumbs.IsKeyboardFocusWithin);
        }
        StatusText.Text = $"{item.Name} を {Path.GetFileName(written)} にしました";
    }

    // ---- Pages of the book: copy and save -----------------------------------------------

    /// <summary>The pages selected in the file list, in page order.</summary>
    private List<PageItem> SelectedPages() => FileList.SelectedItems.OfType<PageItem>().OrderBy(p => p.Index).ToList();

    /// <summary>
    /// The pages the right-click menu acts on: the page clicked, unless pages were chosen by hand and it is one of
    /// them. The selection that only follows the spread on screen (two pages) does not count as chosen.
    /// </summary>
    private List<PageItem> MenuPages(PageItem? clicked)
    {
        var selected = SelectedPages();
        if (clicked is null) return selected;
        var chosen = selected.Count > 1 && selected.Contains(clicked) && !selected.All(p => p.IsShown);
        return chosen ? selected : [clicked];
    }

    /// <summary>
    /// Copies pages to the clipboard as files, to paste in Explorer (and a single page as a picture too, to
    /// paste in a paint program). The pages of an archive are written to a temporary folder first.
    /// </summary>
    private async Task CopyPagesAsync(IReadOnlyList<PageItem> pages)
    {
        if (_cache is not { } cache) return;
        var book = cache.Book;
        var indices = pages.Select(p => p.Index).ToList();
        StatusText.Text = "コピーしています…";
        List<string> files;
        try
        {
            files = PageExport.OwnFiles(book, indices) ?? await Task.Run(() =>
                PageExport.Write(book, indices, PageExport.NewCopyFolder(Path.Combine(Path.GetTempPath(), "Leaflet", "Copied"))));
        }
        catch (Exception ex)
        {
            StatusText.Text = "コピーできませんでした: " + ex.Message;
            return;
        }
        var picture = indices is [var only] ? (await cache.Get(only)).Bitmap : null;
        var error = FileClipboard.Put(files, cut: false, picture);
        StatusText.Text = error ?? (pages.Count == 1 ? pages[0].Name : $"{pages.Count} ページ") + " をコピーしました";
    }

    /// <summary>Saves pages as files: one page to a file named in the dialog, several to a folder chosen.</summary>
    private async Task SavePagesAsync(IReadOnlyList<PageItem> pages)
    {
        if (_cache is not { } cache) return;
        var book = cache.Book;
        var indices = pages.Select(p => p.Index).ToList();
        var start = _settings.LastSaveFolder is { } last && Directory.Exists(last)
            ? last
            : Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        string folder;
        string? fileName = null;
        if (pages is [var page])
        {
            var extension = Path.GetExtension(page.Name);
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "ファイルへ保存",
                FileName = page.Name,
                InitialDirectory = start,
                DefaultExt = extension,
                Filter = $"{extension.TrimStart('.').ToUpperInvariant()} ファイル|*{extension}|すべてのファイル|*.*",
            };
            if (dialog.ShowDialog(this) != true) return;
            folder = Path.GetDirectoryName(dialog.FileName)!;
            fileName = dialog.FileName;
        }
        else
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = $"{pages.Count} ページを保存するフォルダー", InitialDirectory = start };
            if (dialog.ShowDialog(this) != true) return;
            folder = dialog.FolderName;
            var names = PageExport.FileNames(indices.Select(i => book.Pages[i]));
            var existing = names.Where(n => File.Exists(Path.Combine(folder, n))).ToList();
            if (existing.Count > 0
                && MessageBox.Show(this, $"{existing.Count} 個のファイルが同じ名前で既にあります（{existing[0]} など）。置き換えますか？",
                    "ファイルへ保存", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        }
        _settings.LastSaveFolder = folder;
        StatusText.Text = "保存しています…";
        try
        {
            await Task.Run(() =>
            {
                if (fileName is not null) File.WriteAllBytes(fileName, book.ReadPage(indices[0]));
                else PageExport.Write(book, indices, folder);
            });
        }
        catch (Exception ex)
        {
            StatusText.Text = "保存できませんでした: " + ex.Message;
            return;
        }
        StatusText.Text = fileName is not null
            ? $"{Path.GetFileName(fileName)} を保存しました"
            : $"{pages.Count} ページを {folder} に保存しました";
    }

    private static bool IsBookTitle(IBook book, PageEntry page) =>
        book is FolderBook ? CoverFinder.IsTitle(page.Name) : ZipTitle.IsTopTitle(page.Name);

    /// <summary>
    /// The menu's "タイトルに設定": a copy of the page becomes the book's title image, its first page and its
    /// thumbnail. In a folder it is the file "_title" (an old one goes to the recycle bin); in a ZIP archive, an
    /// entry "_title" at the top of the archive. The book is opened again at the page shown.
    /// </summary>
    private async Task SetPageAsTitleAsync(PageItem page)
    {
        if (_cache is not { } cache) return;
        var book = cache.Book;
        StatusText.Text = "タイトルにしています: " + page.Name;
        byte[] bytes;
        try
        {
            bytes = await Task.Run(() => book.ReadPage(page.Index));
        }
        catch (Exception ex)
        {
            StatusText.Text = "ページを読めませんでした: " + ex.Message;
            return;
        }
        await SetTitleAsync(Path.GetExtension(page.Entry.Name), bytes, page.Name);
    }

    /// <summary>The open book can take a title image: a folder, or a ZIP archive that can be written to.</summary>
    private static bool CanTakeTitle(IBook book) => book is FolderBook || (book is ArchiveBook && ZipTitle.CanWrite(book.Path));

    /// <summary>
    /// Makes this picture the open book's title image (as <see cref="SetPageAsTitleAsync"/> does with a page), and
    /// opens the book again at the page shown. <paramref name="label"/> names the picture in the status bar.
    /// </summary>
    private async Task SetTitleAsync(string extension, byte[] bytes, string label)
    {
        if (_cache is not { } cache) return;
        var book = cache.Book;
        var shown = _spread.First < book.Pages.Count ? book.Pages[_spread.First].Name : null;
        StatusText.Text = "タイトルにしています: " + label;

        string? error = null;
        var written = "";
        if (book is FolderBook folderBook)
        {
            var old = await Task.Run(() => TitleImage.Existing(folderBook.Path));
            if (old.Count > 0)
            {
                try
                {
                    await ShellFileOperation.DeleteAsync(OwnerHandle, old, recycle: true, confirm: false);  // asked for by the menu
                }
                catch (Exception ex)
                {
                    StatusText.Text = "前のタイトルを削除できませんでした: " + ex.Message;
                    return;
                }
                if (await Task.Run(() => old.Any(File.Exists)))
                {
                    StatusText.Text = "前のタイトルが残っているので、置き換えませんでした";
                    return;
                }
            }
            try
            {
                written = Path.GetFileName(await Task.Run(() => TitleImage.Write(folderBook.Path, extension, bytes)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                StatusText.Text = "タイトルを書き出せませんでした: " + ex.Message;
                return;
            }
            await ReopenBookAsync(book, shown);
        }
        else
        {
            BusyDialog.Run(this, Path.GetFileName(book.Path), "タイトルを書き込んでいます…", async busy =>
            {
                // The archive is closed while it is written, and opened again after.
                _cache = null;
                await cache.CloseAsync();
                try
                {
                    written = await Task.Run(() => ZipTitle.Write(book.Path, extension, bytes));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or InvalidDataException)
                {
                    error = "タイトルを書き込めませんでした: " + ex.Message;
                }
                await ReopenBookAsync(book, shown, busy);
            });
        }
        StatusText.Text = error ?? $"{label} を {written} にしました";
    }

    /// <summary>
    /// Opens the book again after its pages changed, at the page <paramref name="shown"/>. The search or the
    /// recommendations it was opened from are kept to go back to.
    /// </summary>
    private async Task ReopenBookAsync(IBook book, string? shown, BusyDialog? busy = null)
    {
        busy?.Step("書庫を開き直しています…");
        // The folders above the book may show its picture: made again when seen (their own time has not changed).
        _thumbnails.ForgetAround(book.Path);
        await OpenAsync(book.Location, revealInTree: false, pageName: shown, keepSearch: true);
    }

    /// <summary>The pages of the open book can be deleted: a folder, or a ZIP archive that can be written to.</summary>
    private static bool CanDeletePages(IBook book) => CanTakeTitle(book);

    /// <summary>
    /// The page list's "削除" (only from the menu, not the Delete key): in a folder the image files go to the recycle bin, as Windows asks; in a
    /// ZIP archive, after asking, the archive is written again without them and the old one goes to the recycle bin.
    /// The book is opened again at the page shown, or the page after the ones deleted.
    /// </summary>
    private async Task DeletePagesAsync(IReadOnlyList<PageItem> pages)
    {
        if (_cache is not { } cache || pages.Count == 0) return;
        var book = cache.Book;
        if (!CanDeletePages(book)) return;
        var doomed = pages.Select(p => p.Index).ToHashSet();
        if (doomed.Count >= book.Pages.Count)
        {
            StatusText.Text = "すべてのページは削除できません（書庫やフォルダーごと削除してください）";
            return;
        }
        // The page shown stays shown; if it goes, the first page after it that stays (or the last before it).
        var from = Math.Min(_spread.First, book.Pages.Count - 1);
        var stay = Enumerable.Range(from, book.Pages.Count - from).Concat(Enumerable.Range(0, from).Reverse()).First(i => !doomed.Contains(i));
        var shown = book.Pages[stay].Name;
        var label = pages.Count == 1 ? pages[0].Name : $"{pages.Count} ページ";

        string? error = null;
        if (book is FolderBook folderBook)
        {
            var paths = pages.Select(p => Path.Combine(folderBook.Path, p.Entry.Name)).ToList();
            try
            {
                await ShellFileOperation.DeleteAsync(OwnerHandle, paths, recycle: true);
            }
            catch (Exception ex)
            {
                StatusText.Text = "削除できませんでした: " + ex.Message;
                return;
            }
            var gone = await Task.Run(() => paths.Count(p => !File.Exists(p)));
            if (gone == 0)
            {
                StatusText.Text = "削除しませんでした";
                return;
            }
            label = gone == 1 && pages.Count == 1 ? pages[0].Name : $"{gone} ページ";
            await ReopenBookAsync(book, shown);
        }
        else
        {
            var message = $"{label} を書庫から削除します。\n\n書庫を作り直し、元の書庫はごみ箱に移します（ごみ箱から元に戻せます）。";
            if (MessageBox.Show(this, message, "ページの削除", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
            var names = pages.Select(p => p.Entry.Name).ToList();
            error = RewriteArchive(cache, shown, (path, temporary, progress) => ZipPages.WriteWithout(path, names, temporary, progress));
            if (error is not null) error = "削除できませんでした: " + error;
        }
        StatusText.Text = error ?? $"{label} を削除しました";
    }

    /// <summary>
    /// The page list's "名前の変更" for one page: asks for the new name, then renames the image file in a folder, or
    /// in a ZIP archive writes the archive again with the new name (the old archive goes to the recycle bin). The
    /// book is opened again at the page shown.
    /// </summary>
    private async Task RenamePageAsync(PageItem page)
    {
        if (_cache is not { } cache) return;
        var book = cache.Book;
        if (!CanDeletePages(book)) return;
        var name = page.Name;
        while (true)
        {
            if (NameDialog.Ask(this, "名前の変更", $"{page.Name} の新しい名前:", name) is not { } typed) return;
            name = typed;
            if (name.Length == 0 || name == page.Name) return;
            if (FileRules.NameProblem(name) is not { } problem) break;
            MessageBox.Show(this, problem, "名前の変更", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        if (!FileTypes.IsImage(name)
            && MessageBox.Show(this, "画像の拡張子ではない名前にすると、ページとして表示されなくなります。\n変更しますか?", "名前の変更",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }
        var newEntryName = page.Entry.Folder.Length == 0 ? name : page.Entry.Folder + "\\" + name;
        // The page shown stays shown, under its new name; one that is no longer a page gives way to the next.
        var from = Math.Min(_spread.First, book.Pages.Count - 1);
        var shown = from != page.Index ? book.Pages[from].Name
            : FileTypes.IsImage(name) ? newEntryName
            : book.Pages.Count > 1 ? book.Pages[from + 1 < book.Pages.Count ? from + 1 : from - 1].Name : null;

        string? error = null;
        if (book is FolderBook folderBook)
        {
            var path = Path.Combine(folderBook.Path, page.Entry.Name);
            var target = Path.Combine(folderBook.Path, newEntryName);
            var caseOnly = string.Equals(path, target, StringComparison.OrdinalIgnoreCase);
            if (!caseOnly && await Task.Run(() => File.Exists(target) || Directory.Exists(target)))
            {
                StatusText.Text = "同じ名前のファイルがあります: " + name;
                return;
            }
            try
            {
                await ShellFileOperation.RenameAsync(OwnerHandle, path, name);
            }
            catch (Exception ex)
            {
                StatusText.Text = "名前を変えられませんでした: " + ex.Message;
                return;
            }
            if (!caseOnly && await Task.Run(() => File.Exists(path)))
            {
                StatusText.Text = "名前を変えませんでした";
                return;
            }
            await ReopenBookAsync(book, shown);
        }
        else
        {
            error = RewriteArchive(cache, shown, (path, temporary, progress) => ZipPages.WriteRenamed(path, page.Entry.Name, name, temporary, progress));
            if (error is not null) error = "名前を変えられませんでした: " + error;
        }
        StatusText.Text = error ?? $"{page.Name} を {name} にしました";
    }

    /// <summary>
    /// Writes the open ZIP archive again: <paramref name="write"/> writes the new archive (from the archive's path to
    /// a temporary file beside it), which then takes the archive's place, and the old archive goes to the recycle
    /// bin. The book is closed first, and opened again after, at the page <paramref name="shown"/>. A window tells how
    /// far it is. Returns what went wrong, or null.
    /// </summary>
    private string? RewriteArchive(PageCache cache, string? shown, Action<string, string, Action<double>> write)
    {
        string? error = null;
        BusyDialog.Run(this, Path.GetFileName(cache.Book.Path), "書庫を作り直しています…", async busy =>
        {
            error = await RewriteArchiveAsync(cache, busy, write);
            await ReopenBookAsync(cache.Book, shown, busy);
        });
        return error;
    }

    private async Task<string?> RewriteArchiveAsync(PageCache cache, BusyDialog busy, Action<string, string, Action<double>> write)
    {
        var path = cache.Book.Path;
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        string? error = null;
        if (_cache == cache) _cache = null;
        await cache.CloseAsync();
        try
        {
            await Task.Run(() => write(path, temporary, busy.Report));
            busy.Step("元の書庫と入れ替えています…");
            await ShellFileOperation.DeleteAsync(busy.Handle, [path], recycle: true, confirm: false);  // asked for by the caller
            if (await Task.Run(() => File.Exists(path))) throw new IOException("元の書庫をごみ箱に移せませんでした。");
            await Task.Run(() => File.Move(temporary, path));
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            try
            {
                // Left only when something failed before the copy took the archive's place.
                if (File.Exists(temporary) && File.Exists(path)) File.Delete(temporary);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A stray temporary file; nothing more to do.
            }
        }
        if (error is not null && !File.Exists(path) && File.Exists(temporary))
        {
            error += $"（作り直した書庫は {temporary} にあります）";
        }
        return error;
    }

    private static MenuItem Enabled(MenuItem item, bool enabled)
    {
        item.IsEnabled = enabled;
        return item;
    }

    /// <summary>
    /// Opens a file Leaflet cannot show as Explorer does: with the app Windows has for its type,
    /// or, when there is none, with Windows' dialog to choose one.
    /// </summary>
    private async Task OpenWithDefaultAppAsync(string path)
    {
        const int noAssociation = 1155, cancelled = 1223;
        StatusText.Text = "標準のアプリで開いています: " + Path.GetFileName(path);
        try
        {
            // Not on the UI thread: a network drive or the app's start can take a while.
            await Task.Run(() =>
            {
                using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path)
                {
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(path) ?? "",
                });
            });
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == noAssociation)
        {
            OpenWithChosenApp(path);
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == cancelled)
        {
            StatusText.Text = "";
        }
        catch (Exception ex)
        {
            StatusText.Text = "開けませんでした: " + ex.Message;
        }
    }

    /// <summary>Asks with Windows' dialog which app to open a file with, and opens it.</summary>
    private void OpenWithChosenApp(string path)
    {
        StatusText.Text = "";
        try
        {
            OpenWithDialog.Show(OwnerHandle, path);
        }
        catch (Exception ex)
        {
            StatusText.Text = "開けませんでした: " + ex.Message;
        }
    }

    private void ShowInExplorer(string path, bool select)
    {
        try
        {
            var arguments = select ? $"/select,\"{path}\"" : $"\"{path}\"";
            using var _ = System.Diagnostics.Process.Start("explorer.exe", arguments);
        }
        catch (Exception ex)
        {
            StatusText.Text = "エクスプローラーを開けませんでした: " + ex.Message;
        }
    }

    private static T? FindAncestor<T>(DependencyObject? element) where T : DependencyObject
    {
        while (element is not null)
        {
            if (element is T found) return found;
            element = element is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);
        }
        return null;
    }
}
