namespace Safelight.Core;

/// <summary>All photos and videos from the source folders with all their subfolders, newest first.
/// The folders are read whole once. After that only what Windows reports as changed is looked at, and the items that
/// stay the same remain the same objects, so the grid keeps its tiles.</summary>
public sealed class Library : IDisposable
{
    /// <summary>Replaced as a whole and never changed, so any thread may read it.</summary>
    public IReadOnlyList<MediaItem> Items { get; private set; } = [];
    public bool Loading
    {
        get; private set;
    }
    /// <summary>Raised on a worker thread.</summary>
    public event Action? Changed;

    const int Quiet = 1200, Longest = 10000, TooMany = 3000, Prompt = 500;

    readonly Dictionary<string, MediaItem> _all = new(StringComparer.OrdinalIgnoreCase);   // also the lock for itself and for Items
    readonly SemaphoreSlim _one = new(1);   // one job at a time
    readonly HashSet<string> _dirty = new(StringComparer.OrdinalIgnoreCase);
    readonly Timer _soon;
    bool _lost;             // Windows could not tell everything
    long _since;            // of the first change that is still waiting
    readonly Dictionary<string, FileSystemWatcher> _watchers = new(StringComparer.OrdinalIgnoreCase);
    CancellationTokenSource _cts = new();
    IReadOnlyList<string> _roots = [];
    volatile bool _closed;

    public Library() => _soon = new Timer(_ => _ = Run(Update, _cts.Token), null, Timeout.Infinite, Timeout.Infinite);

    public void Open(IReadOnlyList<string> roots)
    {
        _roots = roots;
        Rescan();
    }

    /// <summary>Reads everything again.</summary>
    public void Rescan() => _ = Run(Scan, Restart());

    CancellationToken Restart()
    {
        _cts.Cancel();
        Loading = true;
        return (_cts = new()).Token;
    }

    Task Run(Action<CancellationToken> work, CancellationToken ct) => Task.Run(async () =>
    {
        try
        {
            await _one.WaitAsync(ct);
            try
            {
                ct.ThrowIfCancellationRequested();
                work(ct);
            }
            finally { _one.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            Paths.LogError("scan", e);
            if (!ct.IsCancellationRequested)
            {
                Loading = false;
                Changed?.Invoke();
            }
        }
    });

    // ---- changes ----

    void Watch(string root)
    {
        // Windows stops watching a drive that was disconnected
        lock (_watchers)
            if (_watchers.TryGetValue(root, out var old))
            {
                if (old.EnableRaisingEvents)
                    return;
                old.Dispose();
                _watchers.Remove(root);
            }
        try
        {
            var w = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 65536,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.Attributes
            };
            w.Created += (_, e) => Note(e.FullPath);
            w.Deleted += (_, e) => Note(e.FullPath);
            w.Changed += (_, e) => { if (Formats.IsMedia(e.FullPath)) Note(e.FullPath); };
            w.Renamed += (_, e) =>
            {
                Note(e.OldFullPath);
                Note(e.FullPath);
            };
            w.Error += (_, _) =>
            {
                lock (_dirty)
                    _lost = true;
                Note(null);
            };
            w.EnableRaisingEvents = true;
            lock (_watchers)
                if (_closed)
                    w.Dispose();
                else
                    _watchers[root] = w;
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { Paths.LogError("watch", e); }
    }

    /// <summary>Waits until the changes stop, but not for ever: a download can go on for hours.</summary>
    void Note(string? path)
    {
        if (_closed)
            return;
        lock (_dirty)
        {
            var now = Environment.TickCount64;
            if (_dirty.Count == 0)
                _since = now;
            if (path != null && _dirty.Count <= TooMany)
                _dirty.Add(path);
            try
            {
                _soon.Change(Math.Clamp(_since + Longest - now, 0, Quiet), Timeout.Infinite);
            }
            catch (ObjectDisposedException) { }
        }
    }

    void Update(CancellationToken ct)
    {
        List<string> paths;
        bool lost;
        lock (_dirty)
        {
            paths = [.. _dirty];
            lost = _lost || _dirty.Count > TooMany;
            _dirty.Clear();
            _lost = false;
        }
        if (lost)
        {
            Scan(ct);
            return;
        }
        if (paths.Count == 0)
            return;

        List<string> roots = Roots(_roots);
        var found = new List<MediaItem>();
        var gone = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seen = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in paths)
        {
            ct.ThrowIfCancellationRequested();
            var root = roots.Find(r => p.StartsWith(r, StringComparison.OrdinalIgnoreCase));
            gone.Add(p);   // unless it is found again below
            if (root == null || !Visible(p, root, seen))
                continue;
            if (Directory.Exists(p))
                found.AddRange(FileScan.Media(p, true, ct));
            else if (Formats.IsMedia(p) && MediaItem.FromFile(p) is { } m && Formats.LooksLikeMedia(p, m.Size))
                found.Add(m);
        }

        var changed = false;
        var fresh = new List<MediaItem>();
        lock (_all)
        {
            var now = found.GroupBy(m => m.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            foreach (var old in _all.Keys.Where(k => !now.ContainsKey(k) && Under(k, gone)).ToList())
            {
                _all.Remove(old);
                changed = true;
            }
            foreach (var (path, m) in now)
            {
                if (_all.TryGetValue(path, out var old) && old.Same(m))
                    continue;
                _all[path] = m;
                changed = true;
                if (!m.Offline)
                    fresh.Add(m);
            }
        }
        if (!changed)
            return;
        ReadMeta(fresh, ct);
        Publish(true, ct);
    }

    /// <summary>The path itself or one of the folders above it is in the set.</summary>
    static bool Under(string path, HashSet<string> set)
    {
        for (string? p = path; p != null; p = Path.GetDirectoryName(p))
            if (set.Contains(p))
                return true;
        return false;
    }

    /// <summary>Not in a hidden folder and not behind a link, the same as in a full scan.</summary>
    static bool Visible(string path, string root, Dictionary<string, bool> seen)
    {
        for (var p = path; p != null && p.TrimEnd('\\').Length >= root.Length; p = Path.GetDirectoryName(p))
        {
            if (!seen.TryGetValue(p, out var ok))
            {
                try
                {
                    ok = FileScan.Listed(File.GetAttributes(p));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { ok = false; }
                seen[p] = ok;
            }
            if (!ok)
                return false;
        }
        return true;
    }

    /// <summary>The files are deleted or moved by Safelight itself: no need to wait for the news from Windows.</summary>
    public void Remove(IEnumerable<string> paths)
    {
        var set = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (set.Count == 0)
            return;
        lock (_all)
        {
            foreach (var k in _all.Keys.Where(k => Under(k, set)).ToList())
                _all.Remove(k);
            Items = [.. Items.Where(m => !Under(m.Path, set))];
        }
    }

    /// <summary>Renamed by Safelight itself.</summary>
    /// <param name="now">The files under their new names, by the old paths.</param>
    public void Renamed(IReadOnlyDictionary<string, MediaItem> now)
    {
        lock (_all)
        {
            var moved = now.Where(x => _all.Remove(x.Key)).Select(x => x.Value).ToList();
            foreach (var m in moved)
                _all[m.Path] = m;
            Items = [.. Items.Select(m => now.GetValueOrDefault(m.Path, m))];
        }
    }

    /// <summary>The photos and videos of one folder.</summary>
    public static List<MediaItem> Folder(string dir, SortBy by, bool desc)
    {
        var list = FileScan.Media(dir, false);
        if (by == SortBy.Date)
            ReadDates(list);
        FileScan.Sort(list, by, desc);
        return list;
    }

    /// <summary>The same, and the order is as in Explorer if the folder is open there, or else as on the page with the folders. Empty when the drive is gone.</summary>
    public static (List<MediaItem> files, (SortBy by, bool desc) sort) Folder(string dir)
    {
        var sort = ExplorerSort.For(dir) ?? (Settings.Current.FolderSort, Settings.Current.FolderSortDesc);
        try
        {
            return (Folder(dir, sort.by, sort.desc), sort);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Paths.LogError(dir, e); return ([], sort); }
    }

    /// <summary>The photos and videos of a folder and of all its subfolders. Empty when the drive is gone or nobody waits for them any more.</summary>
    /// <param name="asInTree">Folder after folder, and the answer tells how those that are open in Explorer are sorted.</param>
    /// <returns>Also the files whose dates have to be read before the order is quite right: nobody should wait for that with thousands of them.</returns>
    public static (List<MediaItem> files, Dictionary<string, (SortBy by, bool desc)>? sorts, List<MediaItem> unread) Deep(string dir, bool asInTree, CancellationToken ct)
    {
        try
        {
            var list = FileScan.Media(dir, true, ct);
            var sorts = asInTree ? ExplorerSort.All() : null;
            var dated = sorts != null ? [.. list.Where(m => SortOf(m, sorts).by == SortBy.Date)] : !Settings.Current.FolderList || Settings.Current.FolderSort == SortBy.Date ? list : [];
            List<MediaItem> unread = [];
            if (dated.Count > 0)
            {
                var known = Cache.LoadMeta(dir);
                unread = [.. dated.Where(m => !m.Read && !Cache.Fill(m, known) && !m.Offline)];
            }
            return (Order(list, sorts), sorts, unread);
        }
        catch (OperationCanceledException) { return ([], null, []); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Paths.LogError(dir, e); return ([], null, []); }
    }

    /// <param name="sorts">Null: as on the page with the folders.</param>
    public static List<MediaItem> Order(IEnumerable<MediaItem> files, Dictionary<string, (SortBy by, bool desc)>? sorts) => sorts == null ? Together(files) : AsInTree(files, sorts);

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
    static (SortBy by, bool desc) SortOf(MediaItem m, Dictionary<string, (SortBy, bool)> sorts) => sorts.TryGetValue(FolderOf(m), out var s) ? s : (Settings.Current.FolderSort, Settings.Current.FolderSortDesc);

    /// <summary>Folder after folder like the lines of the tree: the subfolders come before the files, and each folder has its own order.</summary>
    static List<MediaItem> AsInTree(IEnumerable<MediaItem> files, Dictionary<string, (SortBy by, bool desc)> sorts)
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
    /// <param name="background">It can wait while a photo is open.</param>
    public static void ReadDates(IReadOnlyCollection<MediaItem> files, CancellationToken ct = default, bool background = false)
    {
        if (files.All(m => m.Read || m.Offline))
            return;
        var known = Cache.LoadMeta();
        var unread = files.Where(m => !m.Read && !Cache.Fill(m, known) && !m.Offline).ToList();
        // In parts: when nobody waits any more, the work is not lost
        foreach (var part in unread.Chunk(500))
        {
            try
            {
                Parallel.ForEach(part, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct }, m =>
                {
                    if (background)
                        BackgroundReading.Wait(ct);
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

    // ---- everything ----

    /// <summary>With a backslash at the end. Nested ones must not give duplicates.</summary>
    static List<string> Roots(IReadOnlyList<string> from)
    {
        var roots = from.Select(r => r.TrimEnd('\\') + "\\").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return roots.Where(r => !roots.Any(o => o.Length < r.Length && r.StartsWith(o, StringComparison.OrdinalIgnoreCase))).ToList();
    }

    /// <summary>A sleeping drive or a lost network folder answers after many seconds. The others do not wait for it: each folder is shown when it has answered.</summary>
    void Scan(CancellationToken ct)
    {
        Loading = true;
        var roots = Roots(_roots);
        lock (_watchers)
            foreach (var r in _watchers.Keys.Except(roots, StringComparer.OrdinalIgnoreCase).ToList())
            {
                _watchers[r].Dispose();
                _watchers.Remove(r);
            }
        var waiting = roots.Select(r => (path: r, there: Task.Run(() => There(r)))).ToList();
        Task.WaitAll([.. waiting.Select(x => x.there)], Prompt, ct);   // mostly all of them answer at once, and then there is only one pass
        do
        {
            if (waiting.Count > 0)
                Task.WaitAny([.. waiting.Select(x => x.there)], ct);
            var now = waiting.Where(x => x.there.IsCompleted).ToList();
            waiting = [.. waiting.Except(now)];
            Read([.. now.Where(x => x.there.Result).Select(x => x.path)], [.. roots.Except(now.Select(x => x.path))], waiting.Count == 0, ct);
        } while (waiting.Count > 0);
    }

    /// <summary>For the tests: a folder that answers late.</summary>
    internal Func<string, bool> There { get; init; } = Directory.Exists;

    /// <summary>Reads these folders. What is known about the others stays.</summary>
    void Read(List<string> roots, List<string> others, bool last, CancellationToken ct)
    {
        foreach (var r in roots)
            Watch(r);
        var list = new List<MediaItem>();
        foreach (var r in roots)
            list.AddRange(FileScan.Media(r, true, ct));

        var known = Cache.LoadMeta();
        var fresh = new List<MediaItem>();
        lock (_all)
        {
            for (var i = 0; i < list.Count; i++)
            {
                var m = list[i];
                if (_all.TryGetValue(m.Path, out var old) && old.Same(m))
                    m = list[i] = old;
                if (!m.Read && !Cache.Fill(m, known) && !m.Offline)
                    fresh.Add(m);
            }
            foreach (var k in _all.Keys.Where(k => !others.Any(r => k.StartsWith(r, StringComparison.OrdinalIgnoreCase))).ToList())
                _all.Remove(k);
            foreach (var m in list)
                _all[m.Path] = m;
        }
        Publish(last && fresh.Count == 0, ct);
        if (fresh.Count > 0)
        {
            ReadMeta(fresh, ct);
            Publish(last, ct);
        }
        // Records of deleted files. A drive that is not connected now keeps its own
        roots.RemoveAll(r => !Directory.Exists(r));
        List<string> deleted;
        lock (_all)
            deleted = known.Keys.Where(k => !_all.ContainsKey(k) && roots.Any(r => k.StartsWith(r, StringComparison.OrdinalIgnoreCase))).ToList();
        Cache.DropMeta(deleted);
    }

    void ReadMeta(List<MediaItem> fresh, CancellationToken ct)
    {
        var batch = new List<MediaItem>();
        var last = Environment.TickCount64;
        try
        {
            // Newest first: the top of the gallery settles at once.
            Parallel.ForEach(fresh.OrderByDescending(m => m.Modified), new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct }, m =>
            {
                BackgroundReading.Wait(ct);
                var t = Thread.CurrentThread;
                t.Priority = ThreadPriority.BelowNormal;   // scrolling comes first
                try
                {
                    MetaReader.Fill(m);
                }
                catch (Exception e) { Paths.LogError(m.Path, e); }
                finally { t.Priority = ThreadPriority.Normal; }
                List<MediaItem>? full = null;
                var show = false;
                lock (batch)
                {
                    batch.Add(m);
                    if (batch.Count >= 400)
                    {
                        full = [.. batch];
                        batch.Clear();
                    }
                    if (Environment.TickCount64 - last > 2500)
                    {
                        last = Environment.TickCount64;
                        show = true;
                    }
                }
                if (full != null)
                    Cache.PutMeta(full);
                if (show)
                    Publish(false, ct);
            });
        }
        finally { Cache.PutMeta(batch); }   // also when it is interrupted: this work must not be done again
    }

    void Publish(bool done, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        MediaItem[] all;
        lock (_all)
            all = [.. _all.Values];
        // Dates change while metadata is being read: sort by a snapshot.
        var sorted = all.Select(m => (m, d: m.Date)).OrderByDescending(x => x.d).ThenBy(x => x.m.Path, StringComparer.OrdinalIgnoreCase).Select(x => x.m).ToList();
        lock (_all)
            Items = _all.Count == sorted.Count ? sorted : [.. sorted.Where(m => _all.ContainsKey(m.Path))];
        Loading = !done;
        Changed?.Invoke();
    }

    public void Dispose()
    {
        _closed = true;
        _cts.Cancel();
        _soon.Dispose();
        lock (_watchers)
            foreach (var w in _watchers.Values)
                w.Dispose();
    }
}
