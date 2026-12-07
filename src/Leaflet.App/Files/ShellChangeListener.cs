using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Leaflet.Core.Files;

namespace Leaflet.App.Files;

/// <summary>
/// The changes to files that the shell reports (SHChangeNotifyRegister), on the UI thread: what Explorer and
/// other apps do with files through the shell, with the old and the new path of a move or a rename.
/// </summary>
public sealed class ShellChangeListener : IDisposable
{
    private const int WmApp = 0x8000;
    private const uint Message = WmApp + 0x146;

    private const int ShcnrfShellLevel = 0x0002;
    private const int ShcnrfNewDelivery = 0x8000;

    private const int ShcneRenameItem = 0x00000001;
    private const int ShcneCreate = 0x00000002;
    private const int ShcneDelete = 0x00000004;
    private const int ShcneMkDir = 0x00000008;
    private const int ShcneRmDir = 0x00000010;
    private const int ShcneRenameFolder = 0x00020000;

    private readonly HwndSource _source;
    private readonly uint _id;
    private nint _desktop;

    /// <summary>A file or folder changed: the kind, the path, and the new path of a rename.</summary>
    public event Action<ShellChangeKind, string, string?>? Changed;

    public ShellChangeListener(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        _source = HwndSource.FromHwnd(handle) ?? throw new InvalidOperationException("The window has no handle yet.");
        _source.AddHook(Hook);
        Marshal.ThrowExceptionForHR(SHGetSpecialFolderLocation(0, 0 /* CSIDL_DESKTOP */, out _desktop));
        var entry = new ChangeNotifyEntry { Pidl = _desktop, Recursive = true };
        _id = SHChangeNotifyRegister(handle, ShcnrfShellLevel | ShcnrfNewDelivery,
            ShcneRenameItem | ShcneCreate | ShcneDelete | ShcneMkDir | ShcneRmDir | ShcneRenameFolder, Message, 1, ref entry);
        if (_id == 0)
        {
            Dispose();
            throw new InvalidOperationException("SHChangeNotifyRegister failed.");
        }
    }

    private nint Hook(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg != Message) return 0;
        handled = true;
        var locked = SHChangeNotification_Lock(wParam, (uint)lParam, out var pidls, out var shellEvent);
        if (locked == 0) return 0;
        string? path, newPath;
        try
        {
            path = pidls == 0 ? null : PathOf(Marshal.ReadIntPtr(pidls, 0));
            newPath = pidls == 0 ? null : PathOf(Marshal.ReadIntPtr(pidls, nint.Size));
        }
        finally
        {
            SHChangeNotification_Unlock(locked);
        }
        if (path is null) return 0;
        ShellChangeKind? kind = (shellEvent & 0x7FFFFFFF) switch
        {
            ShcneRenameItem or ShcneRenameFolder => ShellChangeKind.Renamed,
            ShcneCreate or ShcneMkDir => ShellChangeKind.Created,
            ShcneDelete or ShcneRmDir => ShellChangeKind.Deleted,
            _ => null,
        };
        if (kind is { } known) Changed?.Invoke(known, path, known == ShellChangeKind.Renamed ? newPath : null);
        return 0;
    }

    /// <summary>The file system path of an item, or null for one that is not a file or folder.</summary>
    private static string? PathOf(nint pidl)
    {
        if (pidl == 0) return null;
        var buffer = new char[32768];
        return SHGetPathFromIDListEx(pidl, buffer, buffer.Length, 0) ? new string(buffer, 0, Array.IndexOf(buffer, '\0')) : null;
    }

    public void Dispose()
    {
        if (_id != 0) SHChangeNotifyDeregister(_id);
        _source.RemoveHook(Hook);
        if (_desktop != 0)
        {
            Marshal.FreeCoTaskMem(_desktop);
            _desktop = 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ChangeNotifyEntry
    {
        public nint Pidl;
        [MarshalAs(UnmanagedType.Bool)] public bool Recursive;
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetSpecialFolderLocation(nint hwnd, int csidl, out nint pidl);

    [DllImport("shell32.dll")]
    private static extern uint SHChangeNotifyRegister(nint hwnd, int sources, int events, uint message, int entries, ref ChangeNotifyEntry entry);

    [DllImport("shell32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SHChangeNotifyDeregister(uint id);

    [DllImport("shell32.dll")]
    private static extern nint SHChangeNotification_Lock(nint change, uint processId, out nint pidls, out int shellEvent);

    [DllImport("shell32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SHChangeNotification_Unlock(nint locked);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SHGetPathFromIDListEx(nint pidl, [Out] char[] path, int length, int options);
}
