using System.IO;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Leaflet.Core.Books;
using Leaflet.Core.Thumbnails;

namespace Leaflet.App.Thumbnails;

/// <summary>
/// Makes the pictures of the thumbnail list in the background, the items asked for last first.
/// </summary>
/// <remarks>
/// The list asks for the items on screen and the screen after them each time it scrolls; what was asked
/// before and not started yet is dropped. Only <see cref="Workers"/> pictures are made at once, so a network
/// drive is not flooded and the pages of an open book still come first. Finished pictures are kept in memory
/// (the most recent <see cref="MemoryLimit"/>), including the items that have none, so they are not tried again.
/// A folder's picture is kept by the folder's own time, which does not change when a book inside it is written to
/// (a title set in an archive): <see cref="ForgetAround"/> drops it then, and F5 (<see cref="ForgetUncertain"/>).
/// Pictures are also kept on disk (<see cref="ThumbnailStore"/>) as small JPEGs, by a key that does not depend on
/// where the book is, so a folder seen before shows at once even after the app restarts or the books move.
/// </remarks>
public sealed class ThumbnailLoader(Dispatcher dispatcher, ThumbnailStore? store)
{
    /// <summary>Height the pictures are decoded at: enough for the large size.</summary>
    public const int DecodeHeight = 256;

    private const int Workers = 2;
    private const int MemoryLimit = 500;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> _cache = [];
    private readonly LinkedList<Entry> _recent = [];
    private List<ThumbnailItem> _wanted = [];
    private int _running;

    /// <summary>On the UI thread: makes these pictures next, in this order, instead of the ones asked for before.</summary>
    public void Want(IEnumerable<ThumbnailItem> items)
    {
        lock (_lock)
        {
            _wanted = [];
            foreach (var item in items)
            {
                if (item.State != ThumbnailState.Waiting) continue;
                if (_cache.TryGetValue(item.Key, out var hit))
                {
                    _recent.Remove(hit);
                    _recent.AddFirst(hit);
                    item.State = ThumbnailState.Done;
                    item.SetResult(hit.Value.Image, hit.Value.PageCount);
                    continue;
                }
                _wanted.Add(item);
            }
        }
        Pump();
    }

    /// <summary>Drops the pictures asked for and not started (the list now shows another folder).</summary>
    public void Clear()
    {
        lock (_lock) _wanted = [];
    }

    /// <summary>
    /// Forgets the items that had no picture and the folders' pictures, so they are made again (F5): a folder's
    /// picture comes from a book inside it, which may have changed without the folder changing.
    /// </summary>
    public void ForgetUncertain() => Forget(e => e.Image is null || e.IsFolder);

    /// <summary>
    /// Forgets the pictures of <paramref name="changed"/> and of the folders above it, which may show its picture
    /// (after its title was set).
    /// </summary>
    public void ForgetAround(string changed) => Forget(e => Leaflet.Core.Search.FolderIndex.IsSameOrUnder(changed, e.Path));

    private void Forget(Func<Entry, bool> which)
    {
        lock (_lock)
        {
            foreach (var node in _cache.Values.Where(n => which(n.Value)).ToList())
            {
                _recent.Remove(node);
                _cache.Remove(node.Value.Key);
            }
        }
    }

    private void Pump()
    {
        lock (_lock)
        {
            while (_running < Workers && _wanted.Count > 0)
            {
                var item = _wanted[0];
                _wanted.RemoveAt(0);
                if (item.State != ThumbnailState.Waiting) continue;
                item.State = ThumbnailState.Loading;
                _running++;
                Task.Run(() => Load(item));
            }
        }
    }

    private void Load(ThumbnailItem item)
    {
        BitmapSource? image = null;
        int? pageCount = null;
        try
        {
            if (CoverFinder.Find(item.Path) is { } cover)
            {
                (image, var count) = LoadCover(cover);
                // The page count belongs to the item only when the item is the book itself (not a folder
                // that borrows the picture of a book inside it).
                if (image is not null && Leaflet.Core.Settings.AppSettings.SameLocation(cover.Book, item.Path)) pageCount = count;
            }
        }
        catch (Exception ex)
        {
            // A broken archive or image: the item shows its icon, the list goes on.
            System.Diagnostics.Trace.TraceWarning($"サムネイルを作れませんでした: {item.Path}: {ex.Message}");
        }
        finally
        {
            lock (_lock)
            {
                _running--;
                item.State = ThumbnailState.Done;
                Remember(new Entry(item.Key, item.Path, item.IsFolderItem, image, pageCount));
            }
            dispatcher.BeginInvoke(() => item.SetResult(image, pageCount));
            Pump();
        }
    }

    /// <summary>The picture of a cover and the page count of its book: from the disk cache, or made and kept there.</summary>
    private (BitmapSource? Image, int PageCount) LoadCover(Cover cover)
    {
        if (store?.TryRead(cover.Key) is var (jpeg, count))
        {
            try
            {
                // A folder's images are counted afresh (the same picture is kept for an image file shown by itself).
                return (Decode(jpeg), cover.PageCount ?? count);
            }
            catch (Exception)
            {
                // A damaged cache file: make the picture again below.
            }
        }
        if (CoverFinder.Read(cover) is not { } read) return (null, 0);
        var image = Decode(read.Bytes);
        store?.Write(cover.Key, Encode(image), read.PageCount);
        return (image, read.PageCount);
    }

    private void Remember(Entry entry)
    {
        if (_cache.Remove(entry.Key, out var old)) _recent.Remove(old);
        _cache[entry.Key] = _recent.AddFirst(entry);
        while (_recent.Count > MemoryLimit)
        {
            _cache.Remove(_recent.Last!.Value.Key);
            _recent.RemoveLast();
        }
    }

    /// <summary>The thumbnail as JPEG for the disk cache. Transparent parts turn black, like the list's background.</summary>
    private static byte[] Encode(BitmapSource image)
    {
        var encoder = new JpegBitmapEncoder { QualityLevel = 85 };
        encoder.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(image, System.Windows.Media.PixelFormats.Bgr24, null, 0)));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private sealed record Entry(string Key, string Path, bool IsFolder, BitmapSource? Image, int? PageCount);

    /// <summary>
    /// Decodes with WIC at thumbnail size. JPEG decoders scale while decoding, which is much faster.
    /// A JPEG whose Exif WIC refuses is decoded again without it.
    /// </summary>
    private static BitmapSource Decode(byte[] bytes)
    {
        if (bytes.Length == 0) throw new InvalidDataException("空のファイルです。");
        try
        {
            return DecodeAsIs(bytes);
        }
        catch (Exception) when (JpegExif.Strip(bytes) is { } stripped)
        {
            return DecodeAsIs(stripped);
        }
    }

    private static BitmapSource DecodeAsIs(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
        var (width, height) = (frame.PixelWidth, frame.PixelHeight);
        stream.Position = 0;

        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        // A very wide picture (a long scroll) is limited by its width instead, so it stays small.
        if (width > height * 2) image.DecodePixelWidth = Math.Min(width, DecodeHeight * 2);
        else image.DecodePixelHeight = Math.Min(height, DecodeHeight);
        image.EndInit();
        image.Freeze();
        return image;
    }
}
