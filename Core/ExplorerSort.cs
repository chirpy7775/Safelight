using System.Runtime.InteropServices;

#pragma warning disable CS0649 // filled in by Explorer

namespace Safelight.Core;

/// <summary>Finds the Explorer window showing a folder and reads its sort order, so that
/// "next photo" means the same as in Explorer - this is what the Windows Photos app does.</summary>
public static unsafe class ExplorerSort
{
    [DllImport("ole32.dll")] static extern int CoCreateInstance(in Guid clsid, nint outer, uint ctx, in Guid iid, out nint p);
    [DllImport("ole32.dll")] static extern void CoTaskMemFree(nint p);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern bool SHGetPathFromIDListEx(nint pidl, char* path, int length, uint flags);

    static readonly Guid ShellWindows = new("9ba05972-f6a8-11cf-a442-00a0c90a8f39"), IShellWindows = new("85cb6900-4d95-11cf-960c-0080c7f4ee85"),
        IServiceProvider = new("6d5140c1-7436-11ce-8034-00aa006009fa"), TopLevelBrowser = new("4c96be40-915c-11cf-99d3-00aa004ae837"),
        IShellBrowser = new("000214e2-0000-0000-c000-000000000046"), IFolderView2 = new("1af3a467-214f-4298-908e-06b03e0b39f9"),
        IPersistFolder2 = new("1ac3d9f0-175c-11d1-95be-00609797ea4f");
    static readonly Guid Storage = new("b725f130-47ef-101a-a5f1-02608c9eebac"), ItemDate = new("f7db74b4-4287-4103-afba-f1b13dcd75cf"), Photo = new("14b81da1-0135-4d31-96d9-6cbfc9671a99");

    struct Variant
    {
        public long Type, Value, More;
    }   // type 3 is a 32-bit number

    struct SortColumn
    {
        public Guid Set; public uint Id; public int Direction;
    }

    static void** V(nint p) => *(void***)p;

    static void Free(nint p)
    {
        if (p != 0)
            Marshal.Release(p);
    }

    public static Sorting? For(string folder) => Read(folder.TrimEnd('\\')).TryGetValue(folder.TrimEnd('\\'), out var s) ? s : null;

    /// <summary>All folders that are open in Explorer, without a backslash at the end.</summary>
    public static Dictionary<string, Sorting> All() => Read(null);

    /// <param name="only">Stop at this folder.</param>
    static Dictionary<string, Sorting> Read(string? only)
    {
        var found = new Dictionary<string, Sorting>(StringComparer.OrdinalIgnoreCase);
        var t = new Thread(() =>
        {
            try
            {
                Find(only, found);
            }
            catch { }
        })
        {
            IsBackground = true
        };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        // An Explorer window that hangs must not hold the viewer
        return t.Join(1500) ? found : [];
    }

    static void Find(string? only, Dictionary<string, Sorting> found)
    {
        if (CoCreateInstance(ShellWindows, 0, 4, IShellWindows, out var all) < 0)
            return;
        try
        {
            int n;
            if (((delegate* unmanaged<nint, int*, int>)V(all)[7])(all, &n) < 0)
                return;
            for (var i = 0; i < n; i++)
            {
                nint w = 0;
                if (((delegate* unmanaged<nint, Variant, nint*, int>)V(all)[8])(all, new()
                {
                    Type = 3,
                    Value = i
                }, &w) != 0 || w == 0)
                    continue;
                try
                {
                    if (Window(w, only) is { } r && found.TryAdd(r.folder, r.sort) && only != null)
                        return;
                }
                finally { Free(w); }
            }
        }
        finally { Free(all); }
    }

    static (string folder, Sorting sort)? Window(nint w, string? only)
    {
        nint sp = 0, browser = 0, view = 0, fv = 0, pf = 0, pidl = 0;
        try
        {
            if (Marshal.QueryInterface(w, in IServiceProvider, out sp) < 0)
                return null;
            Guid top = TopLevelBrowser, browse = IShellBrowser, persist = IPersistFolder2;
            if (((delegate* unmanaged<nint, Guid*, Guid*, nint*, int>)V(sp)[3])(sp, &top, &browse, &browser) < 0)
                return null;
            if (((delegate* unmanaged<nint, nint*, int>)V(browser)[15])(browser, &view) != 0 || view == 0)
                return null;
            if (Marshal.QueryInterface(view, in IFolderView2, out fv) < 0)
                return null;
            if (((delegate* unmanaged<nint, Guid*, nint*, int>)V(fv)[5])(fv, &persist, &pf) < 0)
                return null;
            if (((delegate* unmanaged<nint, nint*, int>)V(pf)[5])(pf, &pidl) != 0)
                return null;
            var path = stackalloc char[2048];
            if (!SHGetPathFromIDListEx(pidl, path, 2048, 0))
                return null;
            var folder = new string(path).TrimEnd('\\');
            if (only != null && !string.Equals(folder, only, StringComparison.OrdinalIgnoreCase))
                return null;
            int count;
            if (((delegate* unmanaged<nint, int*, int>)V(fv)[26])(fv, &count) < 0 || count < 1)
                return null;
            var many = stackalloc SortColumn[count];
            if (((delegate* unmanaged<nint, SortColumn*, int, int>)V(fv)[28])(fv, many, count) < 0)
                return null;
            var c = many[0];
            SortBy? by = c.Set == Storage ? c.Id switch
            {
                10 => SortBy.Name,
                12 => SortBy.Size,
                4 => SortBy.Type,
                14 => SortBy.Modified,
                15 => SortBy.Created,
                _ => null
            }
                : c.Set == ItemDate && c.Id == 100 || c.Set == Photo && c.Id == 36867 ? SortBy.Date : null;
            return by is { } b ? (folder, (b, c.Direction < 0)) : null;
        }
        finally
        {
            CoTaskMemFree(pidl);
            Free(pf);
            Free(fv);
            Free(view);
            Free(browser);
            Free(sp);
        }
    }
}
