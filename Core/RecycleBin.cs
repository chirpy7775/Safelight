using System.Runtime.InteropServices;

namespace Safelight.Core;

/// <summary>Deletes to the Recycle Bin and never past it. Network folders and many USB drives have no bin, and
/// Windows then deletes for good without asking, so such files are left in place and reported back.</summary>
static class RecycleBin
{
    const uint Flags = 0x40 | 0x10 | 0x4000 | 0x80000; // ALLOWUNDO, NOCONFIRMATION, WANTNUKEWARNING, RECYCLEONDELETE
    const uint RecycleIfPossible = 0x80;               // TSF_DELETE_RECYCLE_IF_POSSIBLE
    const int Abort = unchecked((int)0x80004004);

    /// <summary>Returns the files that can only be deleted permanently. Call on an STA thread.</summary>
    public static List<string> Delete(nint hwnd, IEnumerable<string> paths)
    {
        var no = new List<string>();
        // One root has one bin (or none), so files from different roots must not stop each other.
        foreach (var group in paths.GroupBy(p => Path.GetPathRoot(p) ?? "", StringComparer.OrdinalIgnoreCase))
        {
            var left = group.ToList();
            while (left.Count > 0)
            {
                var refused = Run(hwnd, left);
                if (refused == null)
                    break;
                // Without a bin the answer is the same for every file; on an ordinary drive it is one file that is too big.
                if (!HasBin(group.Key))
                {
                    no.AddRange(left.Where(Exists));
                    break;
                }
                var hit = left.FirstOrDefault(p => string.Equals(p, refused, StringComparison.OrdinalIgnoreCase));
                if (hit == null)
                {
                    no.AddRange(left.Where(Exists));
                    break;
                }
                no.Add(hit);
                left.Remove(hit);
                left.RemoveAll(p => !Exists(p));
            }
        }
        return no;
    }

    static bool Exists(string p) => File.Exists(p) || Directory.Exists(p);

    static bool HasBin(string root)
    {
        try
        {
            return !root.StartsWith(@"\\") && new DriveInfo(root).DriveType == DriveType.Fixed;
        }
        catch { return false; }
    }

    /// <summary>The path Windows was about to delete for good, or null.</summary>
    static string? Run(nint hwnd, List<string> paths)
    {
        var op = (IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(new("3ad05575-8857-4850-9277-11b85bdb8e09"))!)!;
        try
        {
            var sink = new Sink();
            op.SetOperationFlags(Flags);
            op.SetOwnerWindow(hwnd);
            var iid = typeof(IShellItem).GUID;
            var any = false;
            foreach (var p in paths)
            {
                if (SHCreateItemFromParsingName(p, 0, in iid, out var item) < 0)
                    continue; // already gone
                op.DeleteItem(item, null);
                any = true;
            }
            if (!any)
                return null;
            op.Advise(sink, out var cookie);
            var hr = op.PerformOperations();
            op.Unadvise(cookie);
            if (sink.Refused == null && hr < 0)
                Marshal.ThrowExceptionForHR(hr);
            return sink.Refused;
        }
        finally { Marshal.FinalReleaseComObject(op); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHCreateItemFromParsingName(string path, nint ctx, in Guid iid, [MarshalAs(UnmanagedType.Interface)] out IShellItem item);

    sealed class Sink : IFileOperationProgressSink
    {
        public string? Refused;
        public int PreDeleteItem(uint flags, IShellItem item)
        {
            if ((flags & RecycleIfPossible) != 0)
                return 0;
            if (Refused == null)
            {
                Refused = "";
                if (item.GetDisplayName(0x80058000, out var s) >= 0)
                {
                    Refused = Marshal.PtrToStringUni(s) ?? "";
                    Marshal.FreeCoTaskMem(s);
                }
            }
            return Abort;
        }
        public int StartOperations() => 0;
        public int FinishOperations(int hr) => 0;
        public int PreRenameItem(uint f, IShellItem i, nint n) => 0;
        public int PostRenameItem(uint f, IShellItem i, nint n, int hr, nint c) => 0;
        public int PreMoveItem(uint f, IShellItem i, nint d, nint n) => 0;
        public int PostMoveItem(uint f, IShellItem i, nint d, nint n, int hr, nint c) => 0;
        public int PreCopyItem(uint f, IShellItem i, nint d, nint n) => 0;
        public int PostCopyItem(uint f, IShellItem i, nint d, nint n, int hr, nint c) => 0;
        public int PostDeleteItem(uint f, IShellItem i, int hr, nint c) => 0;
        public int PreNewItem(uint f, nint d, nint n) => 0;
        public int PostNewItem(uint f, nint d, nint n, nint t, uint a, int hr, nint c) => 0;
        public int UpdateProgress(uint total, uint done) => 0;
        public int ResetTimer() => 0;
        public int PauseTimer() => 0;
        public int ResumeTimer() => 0;
    }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItem
    {
        [PreserveSig] int BindToHandler(nint ctx, in Guid bhid, in Guid iid, out nint r);
        [PreserveSig] int GetParent(out nint r);
        [PreserveSig] int GetDisplayName(uint kind, out nint name);
        [PreserveSig] int GetAttributes(uint mask, out uint r);
        [PreserveSig] int Compare(nint other, uint hint, out int order);
    }

    [ComImport, Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IFileOperation
    {
        void Advise(IFileOperationProgressSink sink, out uint cookie);
        void Unadvise(uint cookie);
        void SetOperationFlags(uint flags);
        void SetProgressMessage(nint text);
        void SetProgressDialog(nint dialog);
        void SetProperties(nint props);
        void SetOwnerWindow(nint hwnd);
        void ApplyPropertiesToItem(nint item);
        void ApplyPropertiesToItems(nint items);
        void RenameItem(nint item, nint name, nint sink);
        void RenameItems(nint items, nint name);
        void MoveItem(nint item, nint dir, nint name, nint sink);
        void MoveItems(nint items, nint dir);
        void CopyItem(nint item, nint dir, nint name, nint sink);
        void CopyItems(nint items, nint dir);
        void DeleteItem(IShellItem item, IFileOperationProgressSink? sink);
        void DeleteItems(nint items);
        void NewItem(nint dir, uint attributes, nint name, nint template, nint sink);
        [PreserveSig] int PerformOperations();
        void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }

    [ComImport, Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IFileOperationProgressSink
    {
        [PreserveSig] int StartOperations();
        [PreserveSig] int FinishOperations(int hr);
        [PreserveSig] int PreRenameItem(uint f, IShellItem i, nint n);
        [PreserveSig] int PostRenameItem(uint f, IShellItem i, nint n, int hr, nint c);
        [PreserveSig] int PreMoveItem(uint f, IShellItem i, nint d, nint n);
        [PreserveSig] int PostMoveItem(uint f, IShellItem i, nint d, nint n, int hr, nint c);
        [PreserveSig] int PreCopyItem(uint f, IShellItem i, nint d, nint n);
        [PreserveSig] int PostCopyItem(uint f, IShellItem i, nint d, nint n, int hr, nint c);
        [PreserveSig] int PreDeleteItem(uint f, IShellItem i);
        [PreserveSig] int PostDeleteItem(uint f, IShellItem i, int hr, nint c);
        [PreserveSig] int PreNewItem(uint f, nint d, nint n);
        [PreserveSig] int PostNewItem(uint f, nint d, nint n, nint t, uint a, int hr, nint c);
        [PreserveSig] int UpdateProgress(uint total, uint done);
        [PreserveSig] int ResetTimer();
        [PreserveSig] int PauseTimer();
        [PreserveSig] int ResumeTimer();
    }
}
