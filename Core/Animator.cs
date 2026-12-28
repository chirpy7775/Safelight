using ImageMagick;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Safelight.Core;

/// <summary>Produces the frames of an animated picture one by one.</summary>
public abstract class Animator : IDisposable
{
    public int Width, Height;
    /// <summary>Next full frame (premultiplied BGRA) and how long to show it. Called on a worker thread.
    /// The same buffer comes every time: it is good until the next call.</summary>
    public abstract (byte[] pixels, TimeSpan delay) Next();
    public virtual void Dispose()
    {
    }

    public static bool MayNeedPlayer(string path) => Path.GetExtension(path).ToLowerInvariant() is ".png" or ".apng" or ".avif" or ".avifs";

    /// <summary>Animated PNG and AVIF sequences are played by mpv.</summary>
    public static bool NeedsPlayer(string path)
    {
        try
        {
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (!MayNeedPlayer(path))
                return false;
            var head = Head(path, ext is ".png" or ".apng" ? 65536 : 64);
            if (ext is ".png" or ".apng")
            {
                int a = head.AsSpan().IndexOf("acTL"u8), d = head.AsSpan().IndexOf("IDAT"u8);
                return a > 0 && (d < 0 || a < d);
            }
            return head.AsSpan().IndexOf("ftypavis"u8) >= 0;
        }
        catch { return false; }
    }

    // Some formats can only be decoded whole, so not several of them at once
    static readonly SemaphoreSlim Whole = new(1);
    const double MostMemory = 2e9;

    public static Animator? TryOpen(string path, CancellationToken ct = default)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".gif":
                    var g = new GifAnimator(path);
                    if (g.Count > 1)
                        return g;
                    g.Dispose();
                    return null;
                case ".webp":
                    var h = Head(path, 32);
                    return h.Length > 20 && h.AsSpan(12, 4).SequenceEqual("VP8X"u8) && (h[20] & 2) != 0 ? new Webp.Animation(path) : null;
                case ".jxl":
                    ImageLoader.NeedMagick();
                    var all = MagickImageInfo.ReadCollection(path).ToList();
                    if (all.Count < 2)
                        return null;
                    // Too long for the memory: the first frame stays on the screen
                    if (all.Max(f => (double)f.Width * f.Height) * 4 * all.Count is var size && size > MostMemory)
                    {
                        Paths.LogError(path, new InvalidDataException($"The animation needs {size / 1e9:0.0} GB, only its first frame is shown"));
                        return null;
                    }
                    Whole.Wait(ct);
                    try
                    {
                        return new MagickAnimator(path, ct);
                    }
                    finally { Whole.Release(); }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Paths.LogError(path, e); }
        return null;
    }

    static byte[] Head(string path, int n)
    {
        using var f = File.OpenRead(path);
        var b = new byte[(int)Math.Min(n, f.Length)];
        f.ReadExactly(b);
        return b;
    }
}

sealed class GifAnimator : Animator
{
    readonly Windows.Storage.Streams.IRandomAccessStream _s;
    readonly BitmapDecoder _d;
    readonly byte[] _canvas;
    byte[]? _saved;
    int _i, _disposal, _x, _y, _w, _h;
    public int Count
    {
        get;
    }

    public GifAnimator(string path)
    {
        _s = ImageLoader.Open(path);
        _d = ImageLoader.Wait(BitmapDecoder.CreateAsync(_s));
        Count = (int)_d.FrameCount;
        var p = ImageLoader.Wait(_d.BitmapContainerProperties.GetPropertiesAsync(["/logscrdesc/Width", "/logscrdesc/Height"]));
        Width = Get(p, "/logscrdesc/Width", (int)_d.PixelWidth);
        Height = Get(p, "/logscrdesc/Height", (int)_d.PixelHeight);
        _canvas = new byte[Width * Height * 4];
    }

    static int Get(IDictionary<string, BitmapTypedValue> p, string k, int def) =>
        p.TryGetValue(k, out var v) && v.Value != null ? Convert.ToInt32(v.Value) : def;

    public override (byte[], TimeSpan) Next()
    {
        if (_i >= Count)
        {
            _i = 0;
            _disposal = 0;
            Array.Clear(_canvas);
        }
        if (_disposal == 2)
            ClearRect();
        else if (_disposal == 3 && _saved != null)
            _saved.CopyTo(_canvas, 0);

        var f = ImageLoader.Wait(_d.GetFrameAsync((uint)_i++));
        IDictionary<string, BitmapTypedValue> p;
        try
        {
            p = ImageLoader.Wait(f.BitmapProperties.GetPropertiesAsync(["/grctlext/Delay", "/grctlext/Disposal", "/imgdesc/Left", "/imgdesc/Top"]));
        }
        catch { p = new Dictionary<string, BitmapTypedValue>(); }
        _disposal = Get(p, "/grctlext/Disposal", 0);
        _x = Get(p, "/imgdesc/Left", 0);
        _y = Get(p, "/imgdesc/Top", 0);
        _w = (int)f.PixelWidth;
        _h = (int)f.PixelHeight;
        if (_disposal == 3)
        {
            _saved ??= new byte[_canvas.Length];
            _canvas.CopyTo(_saved, 0);
        }
        var px = ImageLoader.Wait(f.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, new BitmapTransform(),
            ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage)).DetachPixelData();
        for (var y = 0; y < _h && y + _y < Height; y++)
            for (var x = 0; x < _w && x + _x < Width; x++)
            {
                var s = (y * _w + x) * 4;
                if (px[s + 3] == 0)
                    continue;
                var t = ((y + _y) * Width + x + _x) * 4;
                _canvas[t] = px[s];
                _canvas[t + 1] = px[s + 1];
                _canvas[t + 2] = px[s + 2];
                _canvas[t + 3] = px[s + 3];
            }
        var delay = Get(p, "/grctlext/Delay", 10);
        return (_canvas, TimeSpan.FromMilliseconds(delay < 2 ? 100 : delay * 10));
    }

    void ClearRect()
    {
        for (var y = _y; y < Math.Min(_y + _h, Height); y++)
            Array.Clear(_canvas, (y * Width + _x) * 4, Math.Max(0, Math.Min(_w, Width - _x)) * 4);
    }

    public override void Dispose() => _s.Dispose();
}

sealed class MagickAnimator : Animator
{
    readonly List<(byte[] px, TimeSpan delay)> _frames = [];
    int _i;

    public MagickAnimator(string path, CancellationToken ct)
    {
        ImageLoader.NeedMagick();
        using var c = new MagickImageCollection(path);
        ct.ThrowIfCancellationRequested();
        c.Coalesce();
        // Decoded frames are kept in memory: shrink very long or large animations to about 1 GB.
        var total = c.Sum(f => (double)f.Width * f.Height * 4);
        var k = Math.Min(1, Math.Sqrt(1e9 / total));
        foreach (var f in c)
        {
            ct.ThrowIfCancellationRequested();
            if (k < 1)
                f.Resize(new Percentage(k * 100));
            using var px = f.GetPixelsUnsafe();
            var b = px.ToByteArray(PixelMapping.BGRA)!;
            if (f.HasAlpha)
                ImageLoader.Premultiply(b);
            Width = (int)f.Width;
            Height = (int)f.Height;
            var tps = f.AnimationTicksPerSecond > 0 ? f.AnimationTicksPerSecond : 100;
            var ms = f.AnimationDelay * 1000.0 / tps;
            _frames.Add((b, TimeSpan.FromMilliseconds(ms < 11 ? 100 : ms)));
        }
    }

    public override (byte[], TimeSpan) Next() => _frames[_i++ % _frames.Count];
}
