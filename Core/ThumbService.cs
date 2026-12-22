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
        Run(() =>
        {
            VideoThumbnailer? v = null;
            try { v = new VideoThumbnailer(); } catch (Exception e) { Paths.LogError("mpv", e); }
            Work(Videos, v);
        }, "video thumb");
    }

    static void Run(ThreadStart a, string name) =>
        new Thread(a) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = name }.Start();

    static void Work(Lifo q, VideoThumbnailer? video)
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
        var d = ImageLoader.Load(m.Path, MaxSide);
        // Fill a square cell sharply without storing more than needed.
        var k = Math.Min(1.0, (double)Side / Math.Min(d.Width, d.Height));
        if (k < 0.8) d = Shrink(d, k);
        return new Thumb(ImageLoader.Encode(d.Pixels, d.Width, d.Height), d.FullWidth, d.FullHeight, 0);
    }

    internal static DecodedImage Shrink(DecodedImage d, double k)
    {
        int w = Math.Max(1, (int)Math.Round(d.Width * k)), h = Math.Max(1, (int)Math.Round(d.Height * k));
        var s = d.Pixels; var r = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            int y0 = y * d.Height / h, y1 = Math.Max(y0 + 1, (y + 1) * d.Height / h);
            for (var x = 0; x < w; x++)
            {
                int x0 = x * d.Width / w, x1 = Math.Max(x0 + 1, (x + 1) * d.Width / w), a = 0, b = 0, c = 0, e = 0, n = (y1 - y0) * (x1 - x0);
                for (var yy = y0; yy < y1; yy++)
                    for (var i = (yy * d.Width + x0) * 4; i < (yy * d.Width + x1) * 4; i += 4) { a += s[i]; b += s[i + 1]; c += s[i + 2]; e += s[i + 3]; }
                var o = (y * w + x) * 4;
                r[o] = (byte)(a / n); r[o + 1] = (byte)(b / n); r[o + 2] = (byte)(c / n); r[o + 3] = (byte)(e / n);
            }
        }
        return d with { Pixels = r, Width = w, Height = h };
    }

    static Thumb? MakeVideo(MediaItem m, VideoThumbnailer? v)
    {
        if (v?.Grab(m.Path, Side) is not { } g) return null;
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
