using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using Leaflet.App.Tree;

namespace Leaflet.App.Thumbnails;

/// <summary>One folder or archive in the thumbnail list (and in the file list while the thumbnails are shown).</summary>
public sealed class ThumbnailItem : INotifyPropertyChanged
{
    private ImageSource? _image;
    private bool _isLoaded;
    private int? _pageCount;

    /// <param name="lastPage">The first page of the spread the book was left at, if it was read.</param>
    /// <param name="hasBookmark">The book has a bookmark.</param>
    public ThumbnailItem(FileSystemInfo info, int? lastPage, bool hasBookmark)
    {
        Path = info.FullName;
        Name = info.Name;
        IsArchive = info is FileInfo;
        LastPage = lastPage;
        HasBookmark = hasBookmark;
        KindIcon = IsArchive ? ShellInfo.TypeIcon(folder: false, info.Extension) : ShellInfo.TypeIcon(folder: true);
        // A changed archive (or a folder whose contents changed) gets a new picture.
        Key = $"{Path}|{info.LastWriteTimeUtc.Ticks}|{(info as FileInfo)?.Length}";
        SizeText = info is FileInfo file ? $"{(file.Length + 1023) / 1024:N0} KB" : "";
        TypeText = IsArchive ? info.Extension.TrimStart('.').ToUpperInvariant() + " ファイル" : "ファイル フォルダー";
        DateText = info.LastWriteTime.ToString("yyyy/MM/dd HH:mm");
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Path { get; }

    public string Name { get; }

    public bool IsArchive { get; }

    /// <summary>The small folder or archive icon at the corner, and the picture when there is none.</summary>
    public ImageSource? KindIcon { get; }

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
