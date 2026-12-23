namespace Safelight.Core;

/// <summary>All photos and videos from the source folders with all their subfolders, newest first.</summary>
public sealed class Library : IDisposable
{
    public List<MediaItem> Items { get; private set; } = [];
    public bool Loading { get; private set; }
    /// <summary>Raised on a worker thread.</summary>
    public event Action? Changed;

    readonly List<FileSystemWatcher> _watchers = [];
    readonly Timer _debounce;
    CancellationTokenSource _cts = new();
    IReadOnlyList<string> _roots = [];

    public Library() => _debounce = new Timer(_ => Rescan(), null, Timeout.Infinite, Timeout.Infinite);

    public void Open(IReadOnlyList<string> roots)
    {
        _roots = roots;
        foreach (var w in _watchers) w.Dispose();
        _watchers.Clear();
        foreach (var r in roots)
        {
            try
            {
                if (!Directory.Exists(r)) continue;
                var w = new FileSystemWatcher(r) { IncludeSubdirectories = true, InternalBufferSize = 65536, NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite };
                FileSystemEventHandler h = (_, e) => { if (Formats.IsMedia(e.FullPath) || !Path.HasExtension(e.FullPath)) Bump(); };
                w.Created += h; w.Deleted += h; w.Changed += (_, e) => { if (Formats.IsMedia(e.FullPath)) Bump(); };
                w.Renamed += (_, _) => Bump(); w.Error += (_, _) => Bump();
                w.EnableRaisingEvents = true;
                _watchers.Add(w);
            }
            catch { }
        }
        Rescan();
    }

    void Bump() => _debounce.Change(1200, Timeout.Infinite);

    public void Rescan()
    {
        _cts.Cancel();
        var cts = _cts = new CancellationTokenSource();
        Loading = true;
        Task.Run(() =>
        {
            try { Scan(cts.Token); }
            catch (OperationCanceledException) { }
            catch (Exception e) { Paths.LogError("scan", e); if (_cts == cts) { Loading = false; Changed?.Invoke(); } }
        });
    }

    void Scan(CancellationToken ct)
    {
        // Nested roots must not give duplicates.
        var roots = _roots.Select(r => r.TrimEnd('\\') + "\\").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        roots = roots.Where(r => !roots.Any(o => o.Length < r.Length && r.StartsWith(o, StringComparison.OrdinalIgnoreCase))).ToList();
        var list = new List<MediaItem>();
        foreach (var r in roots) list.AddRange(FileScan.Media(r, true, ct));

        var known = Cache.LoadMeta();
        var fresh = new List<MediaItem>();
        foreach (var m in list)
        {
            if (known.TryGetValue(m.Path, out var k) && k.size == m.Size && k.mtime == m.Modified.ToUniversalTime().Ticks)
            { m.Taken = k.taken is { } t ? new DateTime(t) : null; m.Width = k.w; m.Height = k.h; m.Duration = k.dur; }
            else if (!m.Offline) fresh.Add(m);
        }
        Publish(list, fresh.Count == 0, ct);
        if (fresh.Count == 0) return;

        var batch = new List<MediaItem>();
        var last = Environment.TickCount64;
        // Newest first: the top of the gallery settles at once.
        Parallel.ForEach(fresh.OrderByDescending(m => m.Modified), new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct }, m =>
        {
            var t = Thread.CurrentThread;
            t.Priority = ThreadPriority.BelowNormal;   // scrolling comes first
            try { MetaReader.Fill(m); } finally { t.Priority = ThreadPriority.Normal; }
            lock (batch)
            {
                batch.Add(m);
                if (batch.Count >= 400) { Cache.PutMeta(batch); batch.Clear(); }
                if (Environment.TickCount64 - last > 2500) { last = Environment.TickCount64; Publish(list, false, ct); }
            }
        });
        Cache.PutMeta(batch);
        Publish(list, true, ct);
    }

    void Publish(List<MediaItem> list, bool done, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Dates change while metadata is being read: sort by a snapshot.
        Items = [.. list.Select(m => (m, d: m.Date)).OrderByDescending(x => x.d).ThenBy(x => x.m.Path, StringComparer.OrdinalIgnoreCase).Select(x => x.m)];
        Loading = !done;
        Changed?.Invoke();
    }

    public void Dispose() { _cts.Cancel(); foreach (var w in _watchers) w.Dispose(); _debounce.Dispose(); }
}
