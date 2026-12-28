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

    sealed record Entry(long Key, BitmapImage Image, int Width, int Height, double Duration, long Bytes);

    static readonly ThumbQueue Images = new(), Videos = new();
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
        catch (Exception e)
        {
            Paths.LogError("mpv", e);
            return null;
        }
    }

    static void Run(ThreadStart work, string name) => new Thread(work) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = name }.Start();

    static void Work(ThumbQueue queue, Lazy<VideoThumbnailer?>? thumbnailer)
    {
        while (true)
        {
            var job = queue.Pop();
            if (job.Stop.IsCancellationRequested)
                continue;
            try
            {
                var thumb = Cache.GetThumb(job.Key);
                if (thumb == null && !job.Item.Offline)
                {
                    if (job.Item.IsVideo && queue == Images)
                    {
                        Videos.Push(job);
                        continue;
                    }
                    var side = job.Large ? LargeSide : Side;
                    thumb = job.Item.IsVideo ? MakeVideo(job.Item, thumbnailer?.Value, side) : MakeImage(job.Item, side);
                    if (thumb != null)
                        Cache.PutThumb(job.Key, thumb);
                }
                if (thumb == null)
                    Fail(job);
                Answer(job, thumb);
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { Answer(job, null); }
            catch (Exception)
            {
                Fail(job);
                Answer(job, null);
            }
        }
    }

    static void Fail(ThumbJob job)
    {
        lock (Bad)
            Bad.Add(job.Key);
    }

    static readonly ConcurrentQueue<(ThumbJob job, Thumb? thumb)> Answers = new();
    static DispatcherQueue? _ui;
    static int _answering;

    /// <summary>The window takes the pictures when it has nothing else to do, and only a few at a time: scrolling comes first.</summary>
    static void Answer(ThumbJob job, Thumb? thumb)
    {
        Answers.Enqueue((job, thumb));
        if (Interlocked.Exchange(ref _answering, 1) == 0)
            _ui!.TryEnqueue(DispatcherQueuePriority.Low, Take);
    }

    static void Take()
    {
        var start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start).TotalMilliseconds < 4 && Answers.TryDequeue(out var a))
            a.job.Answer.TrySetResult(a.thumb);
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
            var image = ImageLoader.Load(m.Path, side * 5 / 2, default, side, n => Memory.Take(taken = n));
            var thumb = new Thumb(ImageLoader.Encode(image.Pixels, image.Width, image.Height), image.FullWidth, image.FullHeight, 0);
            Pixels.Done(image.Pixels);
            return thumb;
        }
        finally
        {
            if (taken > 0)
                Memory.Free(taken);
        }
    }

    static Thumb? MakeVideo(MediaItem m, VideoThumbnailer? thumbnailer, int side)
    {
        if (thumbnailer?.Grab(m.Path, side) is not { } frame)
            return null;
        var picture = frame.Picture;
        return new Thumb(ImageLoader.Encode(picture.Pixels, picture.Width, picture.Height), picture.FullWidth, picture.FullHeight, frame.Duration);
    }

    static void Describe(MediaItem m, int width, int height, double duration)
    {
        (m.Width, m.Height) = (width, height);
        if (duration > 0)
            m.Duration = duration;
    }

    /// <summary>From memory only, to avoid flicker while scrolling back.</summary>
    public static BitmapImage? Peek(MediaItem m, ThumbSize size = ThumbSize.Usual)
    {
        if (!Map.TryGetValue(InMemory(m, size), out var n) && (size != ThumbSize.Small || !Map.TryGetValue(Key(m, false), out n)))
            return null;
        Lru.Remove(n);
        Lru.AddFirst(n);
        Describe(m, n.Value.Width, n.Value.Height, n.Value.Duration);
        return n.Value.Image;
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
        var answer = new TaskCompletionSource<Thumb?>();   // comes on this thread
        Images.Push(new ThumbJob(m, key, large, answer, ct) { Ahead = ahead });
        var t = await answer.Task;
        if (t == null)
            return null;
        Describe(m, t.Width, t.Height, t.Duration);
        if (ct.IsCancellationRequested)
            return null;
        var image = await Open(t, size == ThumbSize.Small);
        Remember(InMemory(m, size), image, t);
        return image;
    }

    static async Task<BitmapImage> Open(Thumb t, bool small)
    {
        var image = new BitmapImage();
        // Sharp on its shorter side. A panorama is low enough as it is
        if (small && Math.Max(t.Width, t.Height) < 2 * Math.Min(t.Width, t.Height))
        {
            if (t.Width > t.Height)
                image.DecodePixelHeight = SmallSide;
            else
                image.DecodePixelWidth = SmallSide;
        }
        using var data = new MemoryStream(t.Data);
        await image.SetSourceAsync(data.AsRandomAccessStream());
        return image;
    }

    static void Remember(long key, BitmapImage image, Thumb t)
    {
        if (Map.ContainsKey(key))
            return;
        var bytes = (long)image.PixelWidth * image.PixelHeight * 4;
        Map[key] = Lru.AddFirst(new Entry(key, image, t.Width, t.Height, t.Duration, bytes));
        for (_bytes += bytes; _bytes > Keep && Lru.Count > 1; Lru.RemoveLast())
        {
            _bytes -= Lru.Last!.Value.Bytes;
            Map.Remove(Lru.Last.Value.Key);
        }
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
