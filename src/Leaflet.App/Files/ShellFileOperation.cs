using System.Runtime.InteropServices;

namespace Leaflet.App.Files;

/// <summary>What a file operation did.</summary>
/// <param name="Aborted">The user stopped it (or skipped items) in Windows' dialog.</param>
/// <param name="Moved">Each item moved or renamed, from where to where (for the settings to follow).</param>
/// <param name="Created">The items made in the destination: copies, moved items, a renamed item, a new folder.</param>
public sealed record FileOperationResult(bool Aborted, IReadOnlyList<(string From, string To)> Moved, IReadOnlyList<string> Created);

/// <summary>
/// Copies, moves, deletes and renames with Windows' own file operation (IFileOperation), as Explorer does:
/// its progress window, its questions when a name is taken, the recycle bin, and Ctrl+Z in Explorer.
/// </summary>
/// <remarks>
/// The operation runs on a thread of its own (a copy to a network drive can take minutes), with the main
/// window as the owner of Windows' dialogs. Failures of single items are shown by Windows itself.
/// </remarks>
public static class ShellFileOperation
{
    private const uint FOF_RENAMEONCOLLISION = 0x0008;
    private const uint FOF_NOCONFIRMATION = 0x0010;
    private const uint FOF_ALLOWUNDO = 0x0040;
    private const uint FOF_NOCONFIRMMKDIR = 0x0200;
    private const uint FOF_WANTNUKEWARNING = 0x4000;
    private const uint FOFX_RECYCLEONDELETE = 0x00080000;
    private const uint FileAttributeDirectory = 0x10;

    public static Task<FileOperationResult> CopyAsync(nint owner, IReadOnlyList<string> sources, string folder, bool renameOnCollision) =>
        RunAsync(owner, FOF_ALLOWUNDO | FOF_NOCONFIRMMKDIR | (renameOnCollision ? FOF_RENAMEONCOLLISION : 0), (op, sink) =>
        {
            var target = Item(folder);
            foreach (var source in sources) op.CopyItem(Item(source), target, null, sink);
        });

    public static Task<FileOperationResult> MoveAsync(nint owner, IReadOnlyList<string> sources, string folder) =>
        RunAsync(owner, FOF_ALLOWUNDO | FOF_NOCONFIRMMKDIR, (op, sink) =>
        {
            var target = Item(folder);
            foreach (var source in sources) op.MoveItem(Item(source), target, null, sink);
        });

    /// <param name="recycle">To the recycle bin (Windows warns when a network drive has none); otherwise for good.</param>
    /// <param name="confirm">Windows asks first. Without it, only the warning that a file will be deleted for good is left.</param>
    public static Task<FileOperationResult> DeleteAsync(nint owner, IReadOnlyList<string> paths, bool recycle, bool confirm = true) =>
        RunAsync(owner, FOF_WANTNUKEWARNING | (recycle ? FOF_ALLOWUNDO | FOFX_RECYCLEONDELETE : 0) | (confirm ? 0 : FOF_NOCONFIRMATION), (op, sink) =>
        {
            foreach (var path in paths) op.DeleteItem(Item(path), sink);
        });

    public static Task<FileOperationResult> RenameAsync(nint owner, string path, string newName) =>
        RunAsync(owner, FOF_ALLOWUNDO, (op, sink) => op.RenameItem(Item(path), newName, sink));

    public static Task<FileOperationResult> NewFolderAsync(nint owner, string folder, string name) =>
        RunAsync(owner, FOF_ALLOWUNDO | FOF_RENAMEONCOLLISION, (op, sink) => op.NewItem(Item(folder), FileAttributeDirectory, name, null, sink));

    private static Task<FileOperationResult> RunAsync(nint owner, uint flags, Action<IFileOperation, ProgressSink> queue)
    {
        var done = new TaskCompletionSource<FileOperationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        // IFileOperation wants a single-threaded apartment; this thread is its own, so the window stays free.
        var thread = new Thread(() =>
        {
            try
            {
                var op = (IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("3ad05575-8857-4850-9277-11b85bdb8e09"))!)!;
                try
                {
                    var sink = new ProgressSink();
                    op.SetOwnerWindow(owner);
                    op.SetOperationFlags(flags);
                    queue(op, sink);
                    var hr = op.PerformOperations();
                    // Stopped by the user: what was done before stopping is still reported.
                    var aborted = hr < 0 || op.GetAnyOperationsAborted();
                    done.SetResult(new FileOperationResult(aborted, sink.Moved, sink.Created));
                }
                finally
                {
                    Marshal.ReleaseComObject(op);
                }
            }
            catch (Exception ex)
            {
                done.SetException(ex);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return done.Task;
    }

    private static IShellItem Item(string path)
    {
        var iid = typeof(IShellItem).GUID;
        Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(path, 0, ref iid, out var item));
        return item;
    }

    private static string? PathOf(IShellItem? item)
    {
        if (item is null || item.GetDisplayName(SIGDN_FILESYSPATH, out var name) < 0) return null;
        try
        {
            return Marshal.PtrToStringUni(name);
        }
        finally
        {
            Marshal.FreeCoTaskMem(name);
        }
    }

    private const uint SIGDN_FILESYSPATH = 0x80058000;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(string pszPath, nint pbc, ref Guid riid, out IShellItem ppv);

    /// <summary>Hears from Windows where each item went.</summary>
    [ComVisible(true)]
    private sealed class ProgressSink : IFileOperationProgressSink
    {
        public List<(string From, string To)> Moved { get; } = [];

        public List<string> Created { get; } = [];

        private void Done(IShellItem item, int hr, IShellItem? created, bool moved)
        {
            if (hr < 0 || PathOf(created) is not { } to) return;
            Created.Add(to);
            if (moved && PathOf(item) is { } from) Moved.Add((from, to));
        }

        public int StartOperations() => 0;
        public int FinishOperations(int hrResult) => 0;
        public int PreRenameItem(uint flags, IShellItem item, string newName) => 0;
        public int PostRenameItem(uint flags, IShellItem item, string newName, int hr, IShellItem created)
        {
            Done(item, hr, created, moved: true);
            return 0;
        }
        public int PreMoveItem(uint flags, IShellItem item, IShellItem folder, string newName) => 0;
        public int PostMoveItem(uint flags, IShellItem item, IShellItem folder, string newName, int hr, IShellItem created)
        {
            Done(item, hr, created, moved: true);
            return 0;
        }
        public int PreCopyItem(uint flags, IShellItem item, IShellItem folder, string newName) => 0;
        public int PostCopyItem(uint flags, IShellItem item, IShellItem folder, string newName, int hr, IShellItem created)
        {
            Done(item, hr, created, moved: false);
            return 0;
        }
        public int PreDeleteItem(uint flags, IShellItem item) => 0;
        public int PostDeleteItem(uint flags, IShellItem item, int hr, IShellItem created) => 0;
        public int PreNewItem(uint flags, IShellItem folder, string newName) => 0;
        public int PostNewItem(uint flags, IShellItem folder, string newName, string templateName, uint attributes, int hr, IShellItem item)
        {
            if (hr >= 0 && PathOf(item) is { } path) Created.Add(path);
            return 0;
        }
        public int UpdateProgress(uint workTotal, uint workSoFar) => 0;
        public int ResetTimer() => 0;
        public int PauseTimer() => 0;
        public int ResumeTimer() => 0;
    }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(nint pbc, ref Guid bhid, ref Guid riid, out nint ppv);
        void GetParent(out IShellItem ppsi);
        [PreserveSig] int GetDisplayName(uint sigdnName, out nint ppszName);
        void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        void Compare(IShellItem psi, uint hint, out int piOrder);
    }

    [ComImport, Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        uint Advise(IFileOperationProgressSink pfops);
        void Unadvise(uint dwCookie);
        void SetOperationFlags(uint dwOperationFlags);
        void SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string pszMessage);
        void SetProgressDialog(nint popd);
        void SetProperties(nint pproparray);
        void SetOwnerWindow(nint hwndOwner);
        void ApplyPropertiesToItem(IShellItem psiItem);
        void ApplyPropertiesToItems([MarshalAs(UnmanagedType.IUnknown)] object punkItems);
        void RenameItem(IShellItem psiItem, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, IFileOperationProgressSink? pfopsItem);
        void RenameItems([MarshalAs(UnmanagedType.IUnknown)] object pUnkItems, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
        void MoveItem(IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName, IFileOperationProgressSink? pfopsItem);
        void MoveItems([MarshalAs(UnmanagedType.IUnknown)] object punkItems, IShellItem psiDestinationFolder);
        void CopyItem(IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszCopyName, IFileOperationProgressSink? pfopsItem);
        void CopyItems([MarshalAs(UnmanagedType.IUnknown)] object punkItems, IShellItem psiDestinationFolder);
        void DeleteItem(IShellItem psiItem, IFileOperationProgressSink? pfopsItem);
        void DeleteItems([MarshalAs(UnmanagedType.IUnknown)] object punkItems);
        void NewItem(IShellItem psiDestinationFolder, uint dwFileAttributes, [MarshalAs(UnmanagedType.LPWStr)] string pszName,
            [MarshalAs(UnmanagedType.LPWStr)] string? pszTemplateName, IFileOperationProgressSink? pfopsItem);
        [PreserveSig] int PerformOperations();
        [return: MarshalAs(UnmanagedType.Bool)] bool GetAnyOperationsAborted();
    }

    [ComImport, Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperationProgressSink
    {
        [PreserveSig] int StartOperations();
        [PreserveSig] int FinishOperations(int hrResult);
        [PreserveSig] int PreRenameItem(uint dwFlags, IShellItem psiItem, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
        [PreserveSig] int PostRenameItem(uint dwFlags, IShellItem psiItem, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, int hrRename, IShellItem psiNewlyCreated);
        [PreserveSig] int PreMoveItem(uint dwFlags, IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
        [PreserveSig] int PostMoveItem(uint dwFlags, IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, int hrMove, IShellItem psiNewlyCreated);
        [PreserveSig] int PreCopyItem(uint dwFlags, IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
        [PreserveSig] int PostCopyItem(uint dwFlags, IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, int hrCopy, IShellItem psiNewlyCreated);
        [PreserveSig] int PreDeleteItem(uint dwFlags, IShellItem psiItem);
        [PreserveSig] int PostDeleteItem(uint dwFlags, IShellItem psiItem, int hrDelete, IShellItem psiNewlyCreated);
        [PreserveSig] int PreNewItem(uint dwFlags, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
        [PreserveSig] int PostNewItem(uint dwFlags, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName,
            [MarshalAs(UnmanagedType.LPWStr)] string pszTemplateName, uint dwFileAttributes, int hrNew, IShellItem psiNewItem);
        [PreserveSig] int UpdateProgress(uint iWorkTotal, uint iWorkSoFar);
        [PreserveSig] int ResetTimer();
        [PreserveSig] int PauseTimer();
        [PreserveSig] int ResumeTimer();
    }
}
