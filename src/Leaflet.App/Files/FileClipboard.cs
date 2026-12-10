using System.Collections.Specialized;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Imaging;

namespace Leaflet.App.Files;

/// <summary>
/// Files on the clipboard the way Explorer puts them there, so that Ctrl+C / Ctrl+X in Leaflet pastes in
/// Explorer and the other way round: the file list plus "Preferred DropEffect" (move for a cut, copy otherwise).
/// </summary>
public static class FileClipboard
{
    private const string DropEffectFormat = "Preferred DropEffect";
    private const int DropEffectCopy = 1;
    private const int DropEffectMove = 2;
    private const int DropEffectLink = 4;

    /// <summary>
    /// Puts files on the clipboard, and with <paramref name="picture"/> the picture too (for programs that paste
    /// images rather than files). Returns an error message, or null.
    /// </summary>
    public static string? Put(IReadOnlyList<string> paths, bool cut, BitmapSource? picture = null)
    {
        var data = Data(paths, cut ? DropEffectMove : DropEffectCopy | DropEffectLink);
        if (picture is not null) data.SetImage(picture);
        try
        {
            Clipboard.SetDataObject(data, copy: true);
            return null;
        }
        catch (Exception ex) when (ex is COMException or ExternalException)
        {
            return "クリップボードを使えませんでした: " + ex.Message;
        }
    }

    /// <summary>A drag of these files (to Explorer or within Leaflet), with Explorer's formats.</summary>
    public static DataObject Data(IReadOnlyList<string> paths, int dropEffect = DropEffectCopy | DropEffectLink)
    {
        var list = new StringCollection();
        foreach (var path in paths) list.Add(path);
        var data = new DataObject();
        data.SetFileDropList(list);
        data.SetData(DropEffectFormat, new MemoryStream(BitConverter.GetBytes(dropEffect)));
        return data;
    }

    /// <summary>The files on the clipboard and whether they were cut, or null when there are none.</summary>
    public static (List<string> Paths, bool Cut)? Get()
    {
        try
        {
            if (!Clipboard.ContainsFileDropList()) return null;
            var paths = Clipboard.GetFileDropList().Cast<string>().ToList();
            var cut = false;
            if (Clipboard.GetData(DropEffectFormat) is MemoryStream stream && stream.Length >= 4)
            {
                var bytes = new byte[4];
                stream.ReadExactly(bytes);
                var effect = BitConverter.ToInt32(bytes);
                cut = (effect & DropEffectMove) != 0 && (effect & DropEffectCopy) == 0;
            }
            return paths.Count == 0 ? null : (paths, cut);
        }
        catch (Exception ex) when (ex is COMException or ExternalException)
        {
            return null;
        }
    }

    /// <summary>After a cut was pasted, the clipboard is emptied, as Explorer does.</summary>
    public static void ClearAfterMove()
    {
        try
        {
            Clipboard.Clear();
        }
        catch (Exception ex) when (ex is COMException or ExternalException)
        {
            // Busy: the files are gone from where they were anyway.
        }
    }

    /// <summary>The paths cut to the clipboard (here or in Explorer) and not pasted yet: shown faded.</summary>
    public static HashSet<string> CutPaths()
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Get() is { Cut: true } cut)
        {
            foreach (var path in cut.Paths) paths.Add(path.TrimEnd('\\'));
        }
        return paths;
    }
}
