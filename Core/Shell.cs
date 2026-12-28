using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace Safelight.Core;

public static class Shell
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHFILEOPSTRUCT
    {
        public nint hwnd; public uint wFunc; public string pFrom; public string? pTo; public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool aborted; public nint nameMappings; public string? title;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHFileOperationW(ref SHFILEOPSTRUCT op);
    [DllImport("shell32.dll")] static extern void SHChangeNotify(int ev, uint flags, nint a, nint b);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern bool SHObjectProperties(nint hwnd, uint type, string name, string? page);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool SystemParametersInfoW(uint a, uint b, string c, uint d);

    const uint MoveOp = 1, CopyOp = 2, DeleteOp = 3;
    const ushort AllowUndo = 0x40, NoConfirm = 0x10, RenameOnCollision = 8;

    static Task<bool> Op(nint hwnd, uint func, IEnumerable<string> from, string? to, ushort flags) => Sta(() =>
    {
        var op = new SHFILEOPSTRUCT { hwnd = hwnd, wFunc = func, pFrom = string.Join('\0', from) + "\0\0", pTo = to == null ? null : to + "\0\0", fFlags = flags };
        var r = SHFileOperationW(ref op);
        return r == 0 && !op.aborted;
    });

    static Task<T> Sta<T>(Func<T> f)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var t = new Thread(() =>
        {
            try
            {
                tcs.SetResult(f());
            }
            catch (Exception e) { tcs.SetException(e); }
        })
        {
            IsBackground = true
        };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        return tcs.Task;
    }

    /// <summary>To the Recycle Bin. Returns the files that have no bin to go to: they are still in place.</summary>
    public static Task<List<string>> Recycle(nint hwnd, IEnumerable<string> p) => Sta(() => RecycleBin.Delete(hwnd, p));
    /// <summary>Past the Recycle Bin: only after the user has agreed to exactly that.</summary>
    public static Task<bool> DeleteForever(nint hwnd, IEnumerable<string> p) => Op(hwnd, DeleteOp, p, null, NoConfirm);

    /// <summary>False when the user has stopped it or some files could not be copied.</summary>
    public static Task<bool> CopyTo(nint hwnd, IEnumerable<string> p, string dir)
    {
        var l = p.ToList();
        var same = l.All(x => string.Equals(Path.GetDirectoryName(x), dir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
        return Op(hwnd, CopyOp, l, dir, (ushort)(AllowUndo | (same ? RenameOnCollision : 0)));
    }

    public static Task<bool> MoveTo(nint hwnd, IEnumerable<string> p, string dir) => Op(hwnd, MoveOp, p, dir, AllowUndo);

    public static void Reveal(string path) => Process.Start("explorer.exe", $"/select,\"{path}\"");
    public static void OpenFolder(string path) => Process.Start("explorer.exe", $"\"{path}\"");
    public static void OpenWith(string path) => Process.Start("rundll32.exe", $"shell32.dll,OpenAs_RunDLL {path}");

    public static void OpenUri(string uri)
    {
        try
        {
            Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
        }
        catch { }
    }

    public static bool Verb(string path, string verb)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, Verb = verb });
            return true;
        }
        catch { return false; }
    }

    /// <summary>The Properties window of Windows. It is not a verb of the file type, so Verb cannot open it.</summary>
    public static bool Properties(nint hwnd, string path) => SHObjectProperties(hwnd, 2, path, null);
    public static bool SetWallpaper(string path) => SystemParametersInfoW(0x14, 0, path, 3);

    /// <summary>What Windows needs to give files to another program, in the same order. Files that are gone are left out;
    /// any other trouble is an error, because giving only a part of the files without a word could cost the rest.</summary>
    public static Task<List<IStorageItem>> Items(IReadOnlyList<string> paths) => Task.Run(async () =>
    {
        var r = new IStorageItem?[paths.Count];
        await Parallel.ForAsync(0, paths.Count, new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (i, _) =>
        {
            var p = paths[i];
            try
            {
                r[i] = Directory.Exists(p) ? await StorageFolder.GetFolderFromPathAsync(p) : await StorageFile.GetFileFromPathAsync(p);
            }
            catch (Exception) when (!File.Exists(p) && !Directory.Exists(p)) { }
        });
        return r.OfType<IStorageItem>().ToList();
    });

    /// <summary>Puts files on the clipboard so that they paste into Explorer, and a picture into editors. Returns how many files are there.</summary>
    public static async Task<int> CopyToClipboard(IReadOnlyList<string> paths, bool cut = false)
    {
        var items = await Items(paths);
        if (items.Count == 0)
            throw new FileNotFoundException(Loc.Tr("The file has been deleted or moved"));
        var d = new DataPackage { RequestedOperation = cut ? DataPackageOperation.Move : DataPackageOperation.Copy };
        d.SetStorageItems(items);
        if (paths.Count == 1 && !cut && Formats.IsImage(paths[0]))
        {
            try
            {
                var png = await Task.Run(() =>
                {
                    var i = ImageLoader.Load(paths[0]);
                    return ImageLoader.Encode(i.Pixels, i.Width, i.Height);
                });
                var ms = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                await ms.WriteAsync(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(png));
                ms.Seek(0);
                d.SetBitmap(Windows.Storage.Streams.RandomAccessStreamReference.CreateFromStream(ms));
            }
            catch { }
        }
        Clipboard.SetContent(d);
        Clipboard.Flush();
        return items.Count;
    }

    /// <summary>The files on the clipboard and whether they were cut.</summary>
    public static async Task<(List<string> files, bool move)> Clipped()
    {
        var v = Clipboard.GetContent();
        if (!v.Contains(StandardDataFormats.StorageItems))
            return ([], false);
        var items = (await v.GetStorageItemsAsync()).Select(i => i.Path).Where(p => p.Length > 0).ToList();
        return (items, v.RequestedOperation.HasFlag(DataPackageOperation.Move) && !v.RequestedOperation.HasFlag(DataPackageOperation.Copy));
    }

    // ---- file associations: optional, only on the user's button ----

    const string Classes = @"Software\Classes\", App = @"Software\Safelight";

    public static string? RegisteredExe
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(Classes + @"Safelight.Image\shell\open\command");
            return (k?.GetValue(null) as string)?.Split('"').ElementAtOrDefault(1);
        }
    }

    /// <summary>False after the folder has been moved: the entries still point to the old place until the user presses the button.</summary>
    public static bool Registered => string.Equals(RegisteredExe, Paths.Exe, StringComparison.OrdinalIgnoreCase);

    public static void Register()
    {
        var cmd = $"\"{Paths.Exe}\" \"%1\"";
        void Prog(string id, string name)
        {
            using var k = Registry.CurrentUser.CreateSubKey(Classes + id);
            k.SetValue(null, name);
            using (var i = k.CreateSubKey("DefaultIcon"))
                i.SetValue(null, $"\"{Paths.Exe}\",0");
            using (var c = k.CreateSubKey(@"shell\open\command"))
                c.SetValue(null, cmd);
        }
        Prog("Safelight.Image", "Image");
        Prog("Safelight.Video", "Video");
        using var a = Registry.CurrentUser.CreateSubKey(Classes + @"Applications\Safelight.exe");
        a.SetValue("FriendlyAppName", "Safelight");
        using (var c = a.CreateSubKey(@"shell\open\command"))
            c.SetValue(null, cmd);
        using var cap = Registry.CurrentUser.CreateSubKey(App + @"\Capabilities");
        cap.SetValue("ApplicationName", "Safelight");
        cap.SetValue("ApplicationDescription", "Photo and video viewer");
        using var types = a.CreateSubKey("SupportedTypes");
        using var fa = cap.CreateSubKey("FileAssociations");
        foreach (var (e, id) in Formats.ImageExtensions.Select(e => (e, "Safelight.Image")).Concat(Formats.VideoExtensions.Select(e => (e, "Safelight.Video"))))
        {
            types.SetValue(e, "");
            fa.SetValue(e, id);
            using var o = Registry.CurrentUser.CreateSubKey(Classes + e + @"\OpenWithProgids");
            o.SetValue(id, Array.Empty<byte>(), RegistryValueKind.None);
        }
        using (var r = Registry.CurrentUser.CreateSubKey(@"Software\RegisteredApplications"))
            r.SetValue("Safelight", App + @"\Capabilities");
        if (Thumbnails.Available && Thumbnails.RegisteredDll != null)
            Thumbnails.Set(true);   // the entries above have just reset the icons
        SHChangeNotify(0x08000000, 0, 0, 0);
    }

    public static void Unregister()
    {
        Thumbnails.Set(false);
        foreach (var k in new[] { Classes + "Safelight.Image", Classes + "Safelight.Video", Classes + @"Applications\Safelight.exe", App })
            Registry.CurrentUser.DeleteSubKeyTree(k, false);
        foreach (var e in Formats.ImageExtensions.Concat(Formats.VideoExtensions))
        {
            using (var o = Registry.CurrentUser.OpenSubKey(Classes + e + @"\OpenWithProgids", true))
            {
                if (o == null)
                    continue;
                o.DeleteValue("Safelight.Image", false);
                o.DeleteValue("Safelight.Video", false);
            }
            DropIfEmpty(Classes + e + @"\OpenWithProgids");
            DropIfEmpty(Classes + e);
        }
        using (var r = Registry.CurrentUser.OpenSubKey(@"Software\RegisteredApplications", true))
            r?.DeleteValue("Safelight", false);
        SHChangeNotify(0x08000000, 0, 0, 0);
    }

    internal static void DropIfEmpty(string key)
    {
        using (var k = Registry.CurrentUser.OpenSubKey(key))
            if (k == null || k.ValueCount > 0 || k.SubKeyCount > 0)
                return;
        Registry.CurrentUser.DeleteSubKey(key, false);
    }
}
