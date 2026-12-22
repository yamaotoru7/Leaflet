using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using Leaflet.App.Tree;
using Leaflet.Core.Books;
using Leaflet.Core.Search;

namespace Leaflet.App.Thumbnails;

/// <summary>One folder or file in the thumbnail list (and in the file list while the thumbnails are shown).</summary>
public sealed class ThumbnailItem : INotifyPropertyChanged, Files.IFileItem
{
    private bool _isRenaming;
    private bool _isDropTarget;
    private bool _isCut;
    private ImageSource? _image;
    private bool _isLoaded;
    private int? _pageCount;
    private readonly string _authorlessName;

    /// <param name="lastPage">The first page of the spread the book was left at, if it was read.</param>
    /// <param name="hasBookmark">The book has a bookmark.</param>
    public ThumbnailItem(FileSystemInfo info, int? lastPage, bool hasBookmark)
        : this(info.FullName, isFolder: info is DirectoryInfo, info.LastWriteTimeUtc, (info as FileInfo)?.Length, lastPage, hasBookmark)
    {
    }

    /// <summary>A folder or archive found by a search (from the folder index, without reading the disk again).</summary>
    public ThumbnailItem(IndexEntry entry, int? lastPage, bool hasBookmark)
        : this(entry.Path, isFolder: entry.IsFolder, new DateTime(entry.LastWriteTicksUtc, DateTimeKind.Utc),
            entry.IsFolder ? null : entry.Length, lastPage, hasBookmark)
    {
    }

    private ThumbnailItem(string path, bool isFolder, DateTime lastWriteUtc, long? length, int? lastPage, bool hasBookmark)
    {
        Path = path;
        Name = System.IO.Path.GetFileName(path);
        _authorlessName = FolderListing.AuthorlessName(path);
        IsFolderItem = isFolder;
        IsImage = !isFolder && FileTypes.IsImage(path);
        IsArchive = !isFolder && FileTypes.IsArchive(path);
        LastPage = lastPage;
        HasBookmark = hasBookmark;
        var extension = System.IO.Path.GetExtension(path);
        KindIcon = isFolder ? ShellInfo.TypeIcon(folder: true) : ShellInfo.TypeIcon(folder: false, extension);
        LargeIcon = KindIcon;
        if (IsUnsupported)
        {
            // Nothing to load: the icon of its type and the extension stand for it from the start.
            LargeIcon = ShellInfo.TypeIcon(folder: false, extension, large: true);
            UnsupportedLabel = extension.Length > 1 ? extension[1..].ToUpperInvariant() : "ファイル";
            State = ThumbnailState.Done;
            _isLoaded = true;
        }
        // A changed archive (or a folder whose contents changed) gets a new picture.
        Key = $"{Path}|{lastWriteUtc.Ticks}|{length}";
        SizeText = length is { } bytes ? $"{(bytes + 1023) / 1024:N0} KB" : "";
        TypeText = !isFolder ? (extension.TrimStart('.').ToUpperInvariant() + " ファイル").TrimStart() : "ファイル フォルダー";
        DateText = lastWriteUtc.ToLocalTime().ToString("yyyy/MM/dd HH:mm");
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Path { get; }

    public string Name { get; }

    /// <summary>The name shown: in an author's folder, without "[作者名]" (<see cref="AuthorPrefix"/>).</summary>
    public string ShownName => FolderListing.HideAuthors ? _authorlessName : Name;

    /// <summary>The setting that hides authors was changed.</summary>
    internal void NotifyShownName() => OnPropertyChanged(nameof(ShownName));

    public bool IsArchive { get; }

    /// <summary>An image file of the folder shown: opens the folder as a book at this image.</summary>
    public bool IsImage { get; }

    /// <summary>A file Leaflet cannot open, listed only to show that it is there.</summary>
    public bool IsUnsupported => !IsFolderItem && !IsArchive && !IsImage;

    /// <summary>For an unsupported file: its extension, shown under the icon in place of a picture; otherwise null.</summary>
    public string? UnsupportedLabel { get; }

    /// <summary>Said of the item where it is shown, such as why it is recommended; null for nothing.</summary>
    public string? Note { get; init; }

    /// <summary>For a folder: the item in it to select when it is browsed (the volume recommended from a series), or null.</summary>
    public string? SelectInside { get; init; }

    /// <summary>The whole name, with the note under it.</summary>
    public string ToolTipText => Note is null ? Name : Name + "\n" + Note;

    public bool IsFolderItem { get; }

    public bool IsRenaming
    {
        get => _isRenaming;
        set
        {
            if (_isRenaming == value) return;
            _isRenaming = value;
            OnPropertyChanged();
        }
    }

    public bool IsDropTarget
    {
        get => _isDropTarget;
        set
        {
            if (_isDropTarget == value) return;
            _isDropTarget = value;
            OnPropertyChanged();
        }
    }

    public bool IsCut
    {
        get => _isCut;
        set
        {
            if (_isCut == value) return;
            _isCut = value;
            OnPropertyChanged();
        }
    }

    /// <summary>The small icon of the item's kind at the corner.</summary>
    public ImageSource? KindIcon { get; }

    /// <summary>Stands in for the picture when there is none.</summary>
    public ImageSource? LargeIcon { get; }

    /// <summary>Identifies the picture in the memory cache.</summary>
    internal string Key { get; }

    /// <summary>Where the item is in loading. Changed under the loader's lock.</summary>
    internal ThumbnailState State { get; set; }

    // Columns of the file list.
    public string SizeText { get; }

    public string TypeText { get; }

    public string DateText { get; }

    /// <summary>The file list paints the page on screen red; no item here is a page on screen.</summary>
    public bool IsShown => false;

    public int? LastPage { get; }

    public bool HasBookmark { get; }

    public ImageSource? Image
    {
        get => _image;
        private set
        {
            _image = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Loading has finished, with or without a picture.</summary>
    public bool IsLoaded
    {
        get => _isLoaded;
        private set
        {
            _isLoaded = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsLoading));
            OnPropertyChanged(nameof(ShowsIcon));
        }
    }

    public bool IsLoading => !_isLoaded;

    /// <summary>No picture could be found or read: the icon stands in for it.</summary>
    public bool ShowsIcon => _isLoaded && _image is null;

    /// <summary>Pages of the book the item is, known once its picture is made; null for a folder of books.</summary>
    public int? PageCount
    {
        get => _pageCount;
        private set
        {
            _pageCount = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowsProgress));
            OnPropertyChanged(nameof(Progress));
            OnPropertyChanged(nameof(IsFinished));
        }
    }

    /// <summary>The book was read and its length is known: the bar under the picture shows how far.</summary>
    public bool ShowsProgress => LastPage is not null && _pageCount is > 0;

    /// <summary>
    /// The book was left at its last spread. Its first page is at most two pages from the end,
    /// as for reopening a book from the start (<see cref="Leaflet.Core.Settings.AppSettings.ResumePage"/>).
    /// </summary>
    public bool IsFinished => ShowsProgress && LastPage >= Math.Max(1, _pageCount!.Value - 2);

    /// <summary>How far the book was read, 0 to 1.</summary>
    public double Progress => !ShowsProgress ? 0 : IsFinished ? 1 : Math.Clamp((LastPage!.Value + 1.0) / _pageCount!.Value, 0, 1);

    /// <summary>On the UI thread: the picture (or null for none) is ready.</summary>
    internal void SetResult(ImageSource? image, int? pageCount)
    {
        Image = image;
        PageCount = pageCount;
        IsLoaded = true;
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

internal enum ThumbnailState
{
    Waiting,
    Loading,
    Done,
}
