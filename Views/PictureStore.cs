using Safelight.Core;
using Microsoft.Graphics.Canvas;

namespace Safelight.Views;

/// <param name="Bytes">In video memory. A huge picture is decoded smaller than it is.</param>
sealed record Picture(CanvasBitmap Bitmap, int Width, int Height, long Bytes)
{
    public Picture(CanvasBitmap bitmap, DecodedImage from) : this(bitmap, from.FullWidth, from.FullHeight, (long)from.Width * from.Height * 4) { }
}

/// <summary>The decoded pictures: the one that is open and its neighbours, so that the next one appears at once.</summary>
/// <param name="current">The file that is open.</param>
/// <param name="shown">What is on the screen.</param>
sealed class PictureStore(Func<MediaItem?> current, Func<CanvasBitmap?> shown)
{
    const long Memory = 300_000_000, Large = 80_000_000, Huge = 300_000_000;
    const int Always = 2, Most = 5;   // the current picture and two neighbours on each side

    sealed class Work
    {
        public Task<Picture> Task = null!;
        public readonly CancellationTokenSource Stop = new();
        public readonly TaskCompletionSource Hurry = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    static readonly SemaphoreSlim Decoders = new(3);   // for the neighbours; the picture that is waited for goes past the queue
    readonly LinkedList<(string Key, Picture Picture)> _ready = [];   // the last used one is the first
    readonly Dictionary<string, Work> _work = [];
    int _turn, _dropped;
    bool _closed;

    static string Key(MediaItem m) => $"{m.Path}|{m.Modified.Ticks}";

    public bool Decoding(MediaItem m) => _work.ContainsKey(Key(m));

    public Picture? Find(MediaItem m)
    {
        for (var n = _ready.First; n != null; n = n.Next)
            if (n.Value.Key == Key(m))
            {
                _ready.Remove(n);
                _ready.AddFirst(n);
                return n.Value.Picture;
            }
        return null;
    }

    /// <summary>A picture that is being decoded already, as a neighbour of the last one, is not started again.</summary>
    /// <param name="now">The user waits for it.</param>
    public Task<Picture> Get(MediaItem m, bool now = false)
    {
        if (Find(m) is { } ready)
            return Task.FromResult(ready);
        var key = Key(m);
        if (!_work.TryGetValue(key, out var work))
        {
            work = new Work();
            if (now)
                work.Hurry.SetResult();
            work.Task = Make(m.Path, key, work);
            if (!work.Task.IsCompleted)
                _work[key] = work;
        }
        else if (now)
            work.Hurry.TrySetResult();
        return work.Task;
    }

    /// <param name="near">The nearest one first. Of large pictures only two are made ready, of huge ones only the next.</param>
    public void Prepare(IEnumerable<MediaItem> near)
    {
        if (current() is { } m && _ready.FirstOrDefault(x => x.Key == Key(m)).Picture is { Bytes: > Large } open)
            near = near.Take(open.Bytes > Huge ? 1 : 2);
        foreach (var next in near)
            if (Find(next) == null)
                _ = Get(next).ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
    }

    /// <summary>Stops decoding everything else.</summary>
    public void KeepOnly(IEnumerable<MediaItem> near)
    {
        _turn++;
        var keep = near.Select(Key).ToHashSet();
        foreach (var (key, work) in _work.Where(w => !keep.Contains(w.Key)).ToList())
        {
            _work.Remove(key);
            work.Stop.Cancel();
        }
    }

    /// <summary>Nothing reads the files after that.</summary>
    public Task Finished() => Task.WhenAll(_work.Values.Select(w => w.Task));

    /// <summary>The graphics card has lost them.</summary>
    public void Forget() => _ready.Clear();

    public void Close()
    {
        _closed = true;
        KeepOnly([]);
        foreach (var (_, picture) in _ready)
            picture.Bitmap.Dispose();
        _ready.Clear();
    }

    async Task<Picture> Make(string path, string key, Work work)
    {
        try
        {
            var picture = await (FromStart(path) ?? Task.Run(() => Decode(path, work), work.Stop.Token));
            if (_closed)
            {
                picture.Bitmap.Dispose();
                throw new OperationCanceledException();
            }
            _ready.AddFirst((key, picture));
            DropOld();
            return picture;
        }
        finally
        {
            if (_work.TryGetValue(key, out var w) && w == work)
                _work.Remove(key);
            if (_work.Count == 0)
                _ = Tidy();
        }
    }

    /// <summary>The first picture is decoded before there is a window.</summary>
    static Task<Picture>? FromStart(string path)
    {
        if (Interlocked.Exchange(ref Program.Prefetch, null) is not { } first || !string.Equals(Program.PrefetchPath, path, StringComparison.OrdinalIgnoreCase))
            return null;
        return Wait();

        async Task<Picture> Wait()
        {
            var (bitmap, image) = await first;
            return new Picture(bitmap, image);
        }
    }

    static async Task<Picture> Decode(string path, Work work)
    {
        var ct = work.Stop.Token;
        var place = Decoders.WaitAsync(ct);
        var queued = await Task.WhenAny(place, work.Hurry.Task) == place;
        if (queued)
            await place;
        else
            _ = place.ContinueWith(_ => Decoders.Release(), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
        try
        {
            var image = ImageLoader.Load(path, 0, ct);
            ct.ThrowIfCancellationRequested();
            return new Picture(ImageLoader.Upload(image), image);
        }
        finally
        {
            if (queued)
                Decoders.Release();
        }
    }

    void DropOld()
    {
        long sum = 0;
        var count = 0;
        for (var n = _ready.First; n != null;)
        {
            var (key, picture) = n.Value;
            var next = n.Next;
            sum += picture.Bytes;
            if (++count > Always && (sum > Memory || count > Most))
            {
                _ready.Remove(n);
                // Without this the driver keeps the memory of closed pictures, up to gigabytes of it
                if (picture.Bitmap != shown() && (current() is not { } m || key != Key(m)))
                {
                    picture.Bitmap.Dispose();
                    if (++_dropped % 4 == 0)
                        _ = Task.Run(Trim);
                }
            }
            n = next;
        }
    }

    /// <summary>When everything around is ready and nobody is flipping, the memory used for decoding goes back to Windows.</summary>
    async Task Tidy()
    {
        var turn = _turn;
        await Task.Delay(1500);
        if (turn == _turn && _work.Count == 0)
            await Task.Run(() =>
            {
                GC.Collect(2, GCCollectionMode.Aggressive, true, true);
                Trim();
            });
    }

    static void Trim()
    {
        try
        {
            CanvasDevice.GetSharedDevice().Trim();
        }
        catch { }
    }
}
