namespace Safelight.Core;

/// <summary>Reads the photos and videos of a folder, alone or with all its subfolders, and puts them in order.</summary>
public static class FolderReader
{
    /// <summary>The photos and videos of one folder.</summary>
    public static List<MediaItem> Read(string dir, SortBy by, bool desc)
    {
        var list = FileScan.Media(dir, false);
        if (by == SortBy.Date)
            ReadDates(list).GetAwaiter().GetResult();
        FileScan.Sort(list, by, desc);
        return list;
    }

    /// <summary>The same, and the order is as in Explorer if the folder is open there, or else as on the page with the folders. Empty when the drive is gone.</summary>
    public static SortedFiles Read(string dir)
    {
        var sort = ExplorerSort.For(dir) ?? (Settings.Current.FolderSort, Settings.Current.FolderSortDesc);
        try
        {
            return (Read(dir, sort.by, sort.desc), sort);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Paths.LogError(dir, e);
            return ([], sort);
        }
    }

    /// <summary>The photos and videos of a folder and of all its subfolders. Empty when the drive is gone or nobody waits for them any more.</summary>
    /// <param name="asInTree">Folder after folder, and the answer tells how those that are open in Explorer are sorted.</param>
    /// <returns>Also the files whose dates have to be read before the order is quite right: nobody should wait for that with thousands of them.</returns>
    public static (List<MediaItem> files, Dictionary<string, Sorting>? sorts, List<MediaItem> unread) ReadDeep(string dir, bool asInTree, CancellationToken ct)
    {
        try
        {
            var list = FileScan.Media(dir, true, ct);
            var sorts = asInTree ? ExplorerSort.All() : null;
            List<MediaItem> dated = [];
            if (sorts != null)
                dated = [.. list.Where(m => SortOf(m, sorts).by == SortBy.Date)];
            else if (!Settings.Current.FolderList || Settings.Current.FolderSort == SortBy.Date)
                dated = list;
            List<MediaItem> unread = [];
            if (dated.Count > 0)
            {
                var known = Cache.LoadMeta(dir);
                unread = [.. dated.Where(m => !m.Read && !Cache.Fill(m, known) && !m.Offline)];
            }
            return (Order(list, sorts), sorts, unread);
        }
        catch (OperationCanceledException) { return ([], null, []); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Paths.LogError(dir, e);
            return ([], null, []);
        }
    }

    /// <param name="sorts">Null: as on the page with the folders.</param>
    public static List<MediaItem> Order(IEnumerable<MediaItem> files, Dictionary<string, Sorting>? sorts) =>
        sorts == null ? Together(files) : AsInTree(files, sorts);

    /// <summary>The order of files from many folders: the newest first, but on the page with the folders the list can be sorted in another way.</summary>
    public static List<MediaItem> Together(IEnumerable<MediaItem> files)
    {
        if (!Settings.Current.FolderList)
            return [.. files.OrderByDescending(m => m.Date)];
        List<MediaItem> list = [.. files];
        FileScan.Sort(list, Settings.Current.FolderSort, Settings.Current.FolderSortDesc);
        return list;
    }

    static string FolderOf(MediaItem m) => Path.GetDirectoryName(m.Path)!.TrimEnd('\\');

    static Sorting SortOf(MediaItem m, Dictionary<string, Sorting> sorts) =>
        sorts.TryGetValue(FolderOf(m), out var s) ? s : (Settings.Current.FolderSort, Settings.Current.FolderSortDesc);

    /// <summary>Folder after folder like the lines of the tree: the subfolders come before the files, and each folder has its own order.</summary>
    static List<MediaItem> AsInTree(IEnumerable<MediaItem> files, Dictionary<string, Sorting> sorts)
    {
        var folders = files.GroupBy(FolderOf, StringComparer.OrdinalIgnoreCase).Select(g => (way: g.Key.Split('\\'), files: g.ToList())).ToList();
        foreach (var (_, l) in folders)
            if (SortOf(l[0], sorts) is var s)
                FileScan.Sort(l, s.by, s.desc);
        folders.Sort((a, b) =>
        {
            for (var i = 0; i < Math.Min(a.way.Length, b.way.Length); i++)
            {
                if (string.Equals(a.way[i], b.way[i], StringComparison.OrdinalIgnoreCase))
                    continue;
                var r = NaturalComparer.Instance.Compare(a.way[i], b.way[i]);
                return r != 0 ? r : string.CompareOrdinal(a.way[i], b.way[i]);
            }
            return b.way.Length - a.way.Length;
        });
        return [.. folders.SelectMany(f => f.files)];
    }

    /// <summary>The dates of files that nobody has looked at yet: from the records, or else from the files.</summary>
    public static async Task ReadDates(IReadOnlyCollection<MediaItem> files, CancellationToken ct = default)
    {
        if (files.All(m => m.Read || m.Offline))
            return;
        var known = Cache.LoadMeta();
        await ReadUnknown([.. files.Where(m => !m.Read && !Cache.Fill(m, known) && !m.Offline)], ct);
    }

    /// <summary>The same for files that the records do not know.</summary>
    public static async Task ReadUnknown(IReadOnlyCollection<MediaItem> files, CancellationToken ct = default, Gate? gate = null)
    {
        // In parts: when nobody waits any more, the work is not lost
        foreach (var part in files.Chunk(500))
        {
            try
            {
                await Parallel.ForEachAsync(part, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct }, async (m, _) =>
                {
                    if (gate != null)
                        await gate.Wait(ct);
                    if (m.Read)
                        return;   // somebody else has needed it meanwhile
                    try
                    {
                        MetaReader.Fill(m);
                    }
                    catch (Exception e) { Paths.LogError(m.Path, e); }   // the others are not to blame
                });
            }
            finally { Cache.PutMeta([.. part.Where(m => m.Read)]); }
        }
    }
}
