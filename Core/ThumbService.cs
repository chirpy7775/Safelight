using Microsoft.UI.Xaml.Media.Imaging;

namespace Safelight.Core;

/// <summary>Thumbnails: memory, then database, then decoding. Latest requests go first,
/// so what is on screen now is served before what has been scrolled past.</summary>
public static class ThumbService
{
    const int Side = 288, MaxSide = 720, Keep = 700;

    sealed record Job(MediaItem Item, long Key, TaskCompletionSource<Thumb?> Tcs, CancellationToken Ct);

    sealed record Entry(long key, BitmapImage img, int W, int H, double Dur);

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
    static bool _started;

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
                    t = j.Item.IsVideo ? MakeVideo(j.Item, video) : MakeImage(j.Item);
                    if (t != null) Cache.PutThumb(j.Key, t);
                }
                if (t == null) lock (Bad) Bad.Add(j.Key);
                j.Tcs.TrySetResult(t);
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { j.Tcs.TrySetResult(null); }
            catch (Exception) { lock (Bad) Bad.Add(j.Key); j.Tcs.TrySetResult(null); }
        }
    }

    static Thumb? MakeImage(MediaItem m)
    {
        // Fills a square cell sharply without storing more than needed.
        var d = ImageLoader.Load(m.Path, MaxSide, default, Side);
        var t = new Thumb(ImageLoader.Encode(d.Pixels, d.Width, d.Height), d.FullWidth, d.FullHeight, 0);
        Pixels.Done(d.Pixels);
        return t;
    }

    static Thumb? MakeVideo(MediaItem m, Lazy<VideoThumbnailer?>? v)
    {
        if (v?.Value?.Grab(m.Path, Side) is not { } g) return null;
        return new Thumb(ImageLoader.Encode(g.px, g.w, g.h), g.fw, g.fh, g.dur);
    }

    static void Describe(MediaItem m, int w, int h, double dur) { m.Width = w; m.Height = h; if (dur > 0) m.Duration = dur; }

    /// <summary>From memory only, to avoid flicker while scrolling back.</summary>
    public static BitmapImage? Peek(MediaItem m)
    {
        if (!Map.TryGetValue(Cache.Key(m), out var n)) return null;
        Lru.Remove(n); Lru.AddFirst(n);
        Describe(m, n.Value.W, n.Value.H, n.Value.Dur);
        return n.Value.img;
    }

    /// <summary>Call on the UI thread. Null when the file cannot be decoded.</summary>
    public static async Task<BitmapImage?> GetAsync(MediaItem m, CancellationToken ct)
    {
        if (Peek(m) is { } hit) return hit;
        var key = Cache.Key(m);
        lock (Bad) if (Bad.Contains(key)) return null;
        Start();
        var tcs = new TaskCompletionSource<Thumb?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Images.Push(new Job(m, key, tcs, ct));
        var t = await tcs.Task;
        if (t == null) return null;
        Describe(m, t.Width, t.Height, t.Duration);
        ct.ThrowIfCancellationRequested();
        var img = new BitmapImage();
        using (var ms = new MemoryStream(t.Data)) await img.SetSourceAsync(ms.AsRandomAccessStream());
        if (!Map.ContainsKey(key))
        {
            Map[key] = Lru.AddFirst(new Entry(key, img, t.Width, t.Height, t.Duration));
            if (Lru.Count > Keep) { Map.Remove(Lru.Last!.Value.key); Lru.RemoveLast(); }
        }
        return img;
    }

    public static void Reset() { Map.Clear(); Lru.Clear(); lock (Bad) Bad.Clear(); }
}
