using System.Runtime.InteropServices;

namespace Leaflet.App.Files;

/// <summary>Windows' dialog to choose the app a file is opened with ("プログラムから開く").</summary>
/// <remarks>
/// SHOpenWithDialog, the documented way, only opens the file once: since Windows 10 it ignores the flags that offer
/// to keep the choice. The verb below, which Windows registers for files of an unknown type, has "常に使う" too and
/// works for any file when that class is named. SHOpenWithDialog stands in where the verb is missing.
/// </remarks>
internal static class OpenWithDialog
{
    private const string SetDefaultVerb = "OpenWithSetDefaultOn";
    private const string SetDefaultClass = "Unknown";
    private const uint SEE_MASK_CLASSNAME = 0x1;
    private const uint SEE_MASK_NOASYNC = 0x100;
    private const uint SEE_MASK_FLAG_NO_UI = 0x400;
    private const int SW_SHOWNORMAL = 1;
    private const int Execute = 0x4;
    private const int Cancelled = unchecked((int)0x800704C7);

    /// <summary>Shows the dialog and opens the file with the app chosen. Call on the UI thread. Throws when it cannot be shown.</summary>
    public static void Show(nint owner, string path)
    {
        var execute = new SHELLEXECUTEINFO
        {
            Size = Marshal.SizeOf<SHELLEXECUTEINFO>(),
            Mask = SEE_MASK_CLASSNAME | SEE_MASK_NOASYNC | SEE_MASK_FLAG_NO_UI,
            Owner = owner,
            Verb = SetDefaultVerb,
            File = path,
            Class = SetDefaultClass,
            Show = SW_SHOWNORMAL,
        };
        if (ShellExecuteExW(ref execute)) return;

        var info = new OPENASINFO { File = path, Flags = Execute };
        var result = SHOpenWithDialog(owner, ref info);
        if (result != Cancelled) Marshal.ThrowExceptionForHR(result);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OPENASINFO
    {
        [MarshalAs(UnmanagedType.LPWStr)]
        public string File;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? Class;
        public int Flags;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHELLEXECUTEINFO
    {
        public int Size;
        public uint Mask;
        public nint Owner;
        public string? Verb;
        public string? File;
        public string? Parameters;
        public string? Directory;
        public int Show;
        public nint Instance;
        public nint IdList;
        public string? Class;
        public nint ClassKey;
        public uint HotKey;
        public nint Icon;
        public nint Process;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShellExecuteExW(ref SHELLEXECUTEINFO info);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHOpenWithDialog(nint owner, ref OPENASINFO info);
}
