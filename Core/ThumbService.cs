using Microsoft.UI.Xaml.Media.Imaging;

namespace Safelight.Core;

/// <summary>Thumbnails: memory, then database, then decoding. Latest requests go first,
/// so what is on screen now is served before what has been scrolled past.</summary>
public static class ThumbService
{
    // The large ones only for large tiles: they take five times more memory and time
    const int Side = 288, LargeSide = 640;
    const long Keep = 320 << 20;

    sealed record Job(MediaItem Item, long Key, bool Large, TaskCompletionSource<Thumb?> Tcs, CancellationToken Ct);

    sealed record Entry(long key, BitmapImage img, int W, int H, double Dur, long Bytes);

    sealed class Lifo
    {
        readonly LinkedList<Job> _l = [];
        readonly SemaphoreSlim _s = new(0);
        public void Push(Job j) { lock (_l) _l.AddFirst(j); _s.Release(); }
        public Job Pop() { _s.Wait(); lock (_l) { var j = _l.First!.Value; _l.RemoveFirst(); return j; } }
    }

    static readonly Lifo Images = new(), Videos = new();
    static readonly Dictionary<long, LinkedListNode<Entry>> Map = [];
    static readonly LinkedList<Entry> Lru = [];
    static readonly HashSet<long> Bad = [];
    static long _bytes;
    static bool _started;

    /// <summary>Is the usual thumbnail too small for this many pixels on the screen?</summary>
    public static bool NeedsLarge(double pixels) => pixels > Side * 1.1;
    public static long Key(MediaItem m, bool large) => Cache.Key(m) ^ (large ? 0x5AFE_1167_0000_0001 : 0);

    static void Start()
    {
        if (_started) return;
        _started = true;
        for (var i = 0; i < Math.Clamp(Environment.ProcessorCount / 2, 2, 8); i++) Run(() => Work(Images, null), "thumb");
        // The player library is large: it is loaded only when there is a video
        Run(() => Work(Videos, new(() =>
        {
            try { return new(); } catch (Exception e) { Paths.LogError("mpv", e); return null; }
        })), "video thumb");
    }

    static void Run(ThreadStart a, string name) =>
        new Thread(a) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = name }.Start();

    static void Work(Lifo q, Lazy<VideoThumbnailer?>? video)
    {
        while (true)
        {
            var j = q.Pop();
            if (j.Ct.IsCancellationRequested) { j.Tcs.TrySetCanceled(); continue; }
            try
            {
                var t = Cache.GetThumb(j.Key);
                if (t == null && !j.Item.Offline)
                {
                    if (j.Item.IsVideo && q == Images) { Videos.Push(j); continue; }
                    t = j.Item.IsVideo ? MakeVideo(j.Item, video, j.Large ? LargeSide : Side) : MakeImage(j.Item, j.Large ? LargeSide : Side);
                    if (t != null) Cache.PutThumb(j.Key, t);
                }
                if (t == null) lock (Bad) Bad.Add(j.Key);
                j.Tcs.TrySetResult(t);
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { j.Tcs.TrySetResult(null); }
            catch (Exception) { lock (Bad) Bad.Add(j.Key); j.Tcs.TrySetResult(null); }
        }
    }

    static readonly Room Memory = new(Math.Clamp(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 8, 400L << 20, 1500L << 20));

    static Thumb? MakeImage(MediaItem m, int side)
    {
        long taken = 0;
        try
        {
            // Fills a square cell sharply without storing more than needed.
            var d = ImageLoader.Load(m.Path, side * 5 / 2, default, side, n => Memory.Take(taken = n));
            var t = new Thumb(ImageLoader.Encode(d.Pixels, d.Width, d.Height), d.FullWidth, d.FullHeight, 0);
            Pixels.Done(d.Pixels);
            return t;
        }
        finally { if (taken > 0) Memory.Free(taken); }
    }

    static Thumb? MakeVideo(MediaItem m, Lazy<VideoThumbnailer?>? v, int side)
    {
        if (v?.Value?.Grab(m.Path, side) is not { } g) return null;
        return new Thumb(ImageLoader.Encode(g.px, g.w, g.h), g.fw, g.fh, g.dur);
    }

    static void Describe(MediaItem m, int w, int h, double dur) { m.Width = w; m.Height = h; if (dur > 0) m.Duration = dur; }

    /// <summary>From memory only, to avoid flicker while scrolling back.</summary>
    public static BitmapImage? Peek(MediaItem m, bool large = false)
    {
        if (!Map.TryGetValue(Key(m, large), out var n)) return null;
        Lru.Remove(n); Lru.AddFirst(n);
        Describe(m, n.Value.W, n.Value.H, n.Value.Dur);
        return n.Value.img;
    }

    /// <summary>Call on the UI thread. Null when the file cannot be decoded.</summary>
    public static async Task<BitmapImage?> GetAsync(MediaItem m, CancellationToken ct, bool large = false)
    {
        if (Peek(m, large) is { } hit) return hit;
        var key = Key(m, large);
        lock (Bad) if (Bad.Contains(key)) return null;
        Start();
        var tcs = new TaskCompletionSource<Thumb?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Images.Push(new Job(m, key, large, tcs, ct));
        var t = await tcs.Task;
        if (t == null) return null;
        Describe(m, t.Width, t.Height, t.Duration);
        ct.ThrowIfCancellationRequested();
        var img = new BitmapImage();
        using (var ms = new MemoryStream(t.Data)) await img.SetSourceAsync(ms.AsRandomAccessStream());
        if (!Map.ContainsKey(key))
        {
            var bytes = (long)img.PixelWidth * img.PixelHeight * 4;
            Map[key] = Lru.AddFirst(new Entry(key, img, t.Width, t.Height, t.Duration, bytes));
            for (_bytes += bytes; _bytes > Keep && Lru.Count > 1; Lru.RemoveLast()) { _bytes -= Lru.Last!.Value.Bytes; Map.Remove(Lru.Last.Value.key); }
        }
        return img;
    }

    public static void Reset() { Map.Clear(); Lru.Clear(); _bytes = 0; lock (Bad) Bad.Clear(); }
}

/// <summary>Memory shared by several threads. Who asks for too much waits for the others; who asks for more than there is works alone.</summary>
public sealed class Room(long size)
{
    readonly object _lock = new();
    long _used;
    public void Take(long n) { lock (_lock) { while (_used > 0 && _used + n > size) Monitor.Wait(_lock); _used += n; } }
    public void Free(long n) { lock (_lock) { _used -= n; Monitor.PulseAll(_lock); } }
}
