using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Safelight.Core;

/// <summary>A small one is made from the usual one and is only in the memory.</summary>
public enum ThumbSize
{
    Small, Usual, Large
}

/// <summary>Thumbnails: memory, then database, then decoding. Latest requests go first,
/// so what is on screen now is served before what has been scrolled past.</summary>
public static class ThumbService
{
    // The large ones only for large tiles: they take five times more memory and time
    const int SmallSide = 144, Side = 288, LargeSide = 640;
    const long Keep = 320 << 20;

    sealed record Job(MediaItem Item, long Key, bool Large, TaskCompletionSource<Thumb?> Tcs, CancellationToken Ct)
    {
        public bool Ahead
        {
            get; set;
        }
    }

    sealed record Entry(long key, BitmapImage img, int W, int H, double Dur, long Bytes);

    sealed class Lifo
    {
        readonly LinkedList<Job> _l = [];
        readonly Dictionary<CancellationToken, LinkedListNode<Job>> _of = [];   // who asked
        readonly SemaphoreSlim _s = new(0);
        public void Push(Job j)
        {
            lock (_l)
                Add(_of[j.Ct] = new(j));
            _s.Release();
        }
        void Add(LinkedListNode<Job> n)
        {
            if (n.Value.Ahead)
                _l.AddLast(n);
            else
                _l.AddFirst(n);
        }
        public Job Pop()
        {
            _s.Wait();
            lock (_l)
            {
                var n = _l.First!;
                _l.RemoveFirst();
                if (_of.TryGetValue(n.Value.Ct, out var last) && last == n)
                    _of.Remove(n.Value.Ct);
                return n.Value;
            }
        }
        public void Move(CancellationToken ct, bool ahead)
        {
            lock (_l)
                if (_of.TryGetValue(ct, out var n))
                {
                    _l.Remove(n);
                    n.Value.Ahead = ahead;
                    Add(n);
                }
        }
    }

    static readonly Lifo Images = new(), Videos = new();
    static readonly Dictionary<long, LinkedListNode<Entry>> Map = [];
    static readonly LinkedList<Entry> Lru = [];
    static readonly HashSet<long> Bad = [];
    static long _bytes;
    static bool _started;

    /// <summary>What is sharp enough for this many pixels on the screen.</summary>
    public static ThumbSize For(double pixels) => pixels > Side * 1.1 ? ThumbSize.Large : pixels > SmallSide * 1.1 ? ThumbSize.Usual : ThumbSize.Small;
    static long InMemory(MediaItem m, ThumbSize s) => s == ThumbSize.Small ? Key(m, false) ^ 0x5AFE_1167_0000_0002 : Key(m, s == ThumbSize.Large);
    public static long Key(MediaItem m, bool large) => Cache.Key(m) ^ (large ? 0x5AFE_1167_0000_0001 : 0);

    static void Start()
    {
        if (_started)
            return;
        _started = true;
        _ui = DispatcherQueue.GetForCurrentThread();
        for (var i = 0; i < Math.Clamp(Environment.ProcessorCount / 2, 2, 8); i++)
            Run(() => Work(Images, null), "thumb");
        for (var i = 0; i < Math.Clamp(Environment.ProcessorCount / 4, 2, 4); i++)
            Run(() => Work(Videos, new(NewThumbnailer)), "video thumb");
    }

    /// <summary>The player library is large: it is loaded only when there is a video.</summary>
    static VideoThumbnailer? NewThumbnailer()
    {
        try
        {
            return new();
        }
        catch (Exception e) { Paths.LogError("mpv", e); return null; }
    }

    static void Run(ThreadStart a, string name) =>
        new Thread(a) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = name }.Start();

    static void Work(Lifo q, Lazy<VideoThumbnailer?>? video)
    {
        while (true)
        {
            var j = q.Pop();
            // Nobody looks at the answer any more, so there is none
            if (j.Ct.IsCancellationRequested)
                continue;
            try
            {
                var t = Cache.GetThumb(j.Key);
                if (t == null && !j.Item.Offline)
                {
                    if (j.Item.IsVideo && q == Images)
                    {
                        Videos.Push(j);
                        continue;
                    }
                    t = j.Item.IsVideo ? MakeVideo(j.Item, video, j.Large ? LargeSide : Side) : MakeImage(j.Item, j.Large ? LargeSide : Side);
                    if (t != null)
                        Cache.PutThumb(j.Key, t);
                }
                if (t == null)
                    lock (Bad)
                        Bad.Add(j.Key);
                Answer(j, t);
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { Answer(j, null); }
            catch (Exception) { lock (Bad) Bad.Add(j.Key); Answer(j, null); }
        }
    }

    static readonly ConcurrentQueue<(Job job, Thumb? thumb)> Answers = new();
    static DispatcherQueue? _ui;
    static int _answering;

    /// <summary>The window takes the pictures when it has nothing else to do, and only a few at a time: scrolling comes first.</summary>
    static void Answer(Job j, Thumb? t)
    {
        Answers.Enqueue((j, t));
        if (Interlocked.Exchange(ref _answering, 1) == 0)
            _ui!.TryEnqueue(DispatcherQueuePriority.Low, Take);
    }

    static void Take()
    {
        var start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start).TotalMilliseconds < 4 && Answers.TryDequeue(out var a))
            a.job.Tcs.TrySetResult(a.thumb);
        if (Answers.IsEmpty)
        {
            Volatile.Write(ref _answering, 0);
            // One may have come in between
            if (Answers.IsEmpty || Interlocked.Exchange(ref _answering, 1) != 0)
                return;
        }
        _ui!.TryEnqueue(DispatcherQueuePriority.Low, Take);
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
        if (v?.Value?.Grab(m.Path, side) is not { } frame)
            return null;
        var p = frame.Picture;
        return new Thumb(ImageLoader.Encode(p.Pixels, p.Width, p.Height), p.FullWidth, p.FullHeight, frame.Duration);
    }

    static void Describe(MediaItem m, int w, int h, double dur)
    {
        m.Width = w;
        m.Height = h;
        if (dur > 0)
            m.Duration = dur;
    }

    /// <summary>From memory only, to avoid flicker while scrolling back.</summary>
    public static BitmapImage? Peek(MediaItem m, ThumbSize size = ThumbSize.Usual)
    {
        if (!Map.TryGetValue(InMemory(m, size), out var n) && (size != ThumbSize.Small || !Map.TryGetValue(Key(m, false), out n)))
            return null;
        Lru.Remove(n);
        Lru.AddFirst(n);
        Describe(m, n.Value.W, n.Value.H, n.Value.Dur);
        return n.Value.img;
    }

    /// <summary>A picture of any size that is in the memory, to have something until the right one is ready.</summary>
    public static BitmapImage? Near(MediaItem m) => Peek(m) ?? Peek(m, ThumbSize.Small) ?? Peek(m, ThumbSize.Large);

    /// <summary>Call on the UI thread. Null when the file cannot be decoded. When it is cancelled, the answer may never come.</summary>
    /// <param name="ahead">Not in sight yet: after everything else.</param>
    public static async Task<BitmapImage?> GetAsync(MediaItem m, CancellationToken ct, ThumbSize size = ThumbSize.Usual, bool ahead = false)
    {
        if (Peek(m, size) is { } hit)
            return hit;
        var large = size == ThumbSize.Large;
        var key = Key(m, large);
        lock (Bad)
            if (Bad.Contains(key))
                return null;
        Start();
        var tcs = new TaskCompletionSource<Thumb?>();   // answered on this thread
        Images.Push(new Job(m, key, large, tcs, ct) { Ahead = ahead });
        var t = await tcs.Task;
        if (t == null)
            return null;
        Describe(m, t.Width, t.Height, t.Duration);
        if (ct.IsCancellationRequested)
            return null;
        var img = new BitmapImage();
        // Sharp on its shorter side. A panorama is low enough as it is
        if (size == ThumbSize.Small && Math.Max(t.Width, t.Height) < 2 * Math.Min(t.Width, t.Height))
        {
            if (t.Width > t.Height)
                img.DecodePixelHeight = SmallSide;
            else
                img.DecodePixelWidth = SmallSide;
        }
        using (var ms = new MemoryStream(t.Data))
            await img.SetSourceAsync(ms.AsRandomAccessStream());
        key = InMemory(m, size);
        if (!Map.ContainsKey(key))
        {
            var bytes = (long)img.PixelWidth * img.PixelHeight * 4;
            Map[key] = Lru.AddFirst(new Entry(key, img, t.Width, t.Height, t.Duration, bytes));
            for (_bytes += bytes; _bytes > Keep && Lru.Count > 1; Lru.RemoveLast())
            {
                _bytes -= Lru.Last!.Value.Bytes;
                Map.Remove(Lru.Last.Value.key);
            }
        }
        return img;
    }

    /// <summary>What was asked for has come into sight, or has gone out of it.</summary>
    /// <param name="ct">It was asked for with this.</param>
    public static void Move(CancellationToken ct, bool ahead)
    {
        Images.Move(ct, ahead);
        Videos.Move(ct, ahead);
    }

    public static void Reset()
    {
        Map.Clear();
        Lru.Clear();
        _bytes = 0;
        lock (Bad)
            Bad.Clear();
    }
}

/// <summary>Memory shared by several threads. Who asks for too much waits for the others; who asks for more than there is works alone.</summary>
public sealed class Room(long size)
{
    readonly object _lock = new();
    long _used;
    public void Take(long n)
    {
        lock (_lock)
        {
            while (_used > 0 && _used + n > size)
                Monitor.Wait(_lock);
            _used += n;
        }
    }
    public void Free(long n)
    {
        lock (_lock)
        {
            _used -= n;
            Monitor.PulseAll(_lock);
        }
    }
}
