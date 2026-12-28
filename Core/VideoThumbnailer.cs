using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Safelight.Core;

/// <summary>One picture of a video.</summary>
/// <param name="Duration">Of the video, in seconds.</param>
public sealed record VideoFrame(DecodedImage Picture, double Duration);

/// <summary>Takes one picture out of a video, without a window and without the graphics card. For one thread.</summary>
public sealed unsafe class VideoThumbnailer : IDisposable
{
    const int LongestMs = 8000;   // for one file

    readonly nint _player, _renderer;

    /// <param name="exact">The picture at exactly this place, not the key frame before it, which may still be black. Slower.</param>
    public VideoThumbnailer(bool exact = false)
    {
        _player = MpvApi.mpv_create();
        MpvApi.CommonOptions(_player);
        foreach (var (name, value) in new[]
        {
            ("vo", "libmpv"), ("hwdec", "no"), ("ao", "null"), ("aid", "no"), ("sid", "no"),
            ("pause", "yes"), ("keep-open", "yes"), ("start", "10%"), ("hr-seek", exact ? "yes" : "no"),
            ("vd-lavc-threads", "4"), ("vd-lavc-skiploopfilter", "all"), ("sws-fast", "yes"),
            // One picture is needed, so nothing is read ahead, not on network drives either
            ("cache", "no"), ("demuxer-readahead-secs", "0"), ("demuxer-max-bytes", "8MiB")
        })
            MpvApi.mpv_set_option_string(_player, name, value);
        if (MpvApi.mpv_initialize(_player) < 0)
            throw new InvalidOperationException("mpv_initialize");

        fixed (byte* software = "sw\0"u8)
        {
            var options = stackalloc MpvApi.RenderParam[2];
            options[0] = new()
            {
                Type = MpvApi.RenderApi,
                Data = software
            };
            options[1] = default;
            var error = MpvApi.mpv_render_context_create(out _renderer, _player, options);
            if (error < 0)
                throw new InvalidOperationException($"mpv_render_context_create {error}");
        }
    }

    public void Dispose()
    {
        MpvApi.mpv_render_context_free(_renderer);
        MpvApi.mpv_terminate_destroy(_player);
    }

    /// <param name="side">The shorter side of the picture need not be larger than this.</param>
    /// <returns>Null when the file cannot be played.</returns>
    public VideoFrame? Grab(string path, int side)
    {
        // The player gets its orders without waiting for them: it may still be busy with the file before
        MpvApi.Command(_player, true, "loadfile", path);
        try
        {
            return Open() ? Picture(side) : null;
        }
        finally { MpvApi.Command(_player, true, "stop"); }
    }

    /// <summary>Waits until the first picture is ready.</summary>
    bool Open()
    {
        var started = false;
        for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < LongestMs;)
        {
            var e = MpvApi.mpv_wait_event(_player, 0.002);
            if (e->Id == MpvApi.EvStartFile)
                started = true;   // what came before belongs to the last file
            else if (e->Id == MpvApi.EvEndFile && started)
                return false;
            else if (e->Id == MpvApi.EvPlaybackRestart && started)
                return true;
            // The player shows each picture and stands still for 0.2 seconds unless it is taken away
            if ((MpvApi.mpv_render_context_update(_renderer) & MpvApi.RenderNewFrame) != 0)
                Render(null, 0, 0, 0);
        }
        return false;
    }

    VideoFrame? Picture(int side)
    {
        int fullWidth = (int)MpvApi.GetInt(_player, "dwidth"), fullHeight = (int)MpvApi.GetInt(_player, "dheight");
        if (fullWidth <= 0 || fullHeight <= 0)
            return null;
        var k = Math.Min(1.0, Math.Min((double)side / Math.Min(fullWidth, fullHeight), side * 2.5 / Math.Max(fullWidth, fullHeight)));
        int width = Math.Max(2, (int)(fullWidth * k)), height = Math.Max(2, (int)(fullHeight * k));

        var pixels = new byte[width * height * 4];
        var stride = (width * 4 + 63) & ~63;   // the player is fast with lines like these
        var buffer = (byte*)NativeMemory.AlignedAlloc((nuint)(stride * height), 64);
        try
        {
            if (Render(buffer, width, height, stride) < 0)
                return null;
            for (var y = 0; y < height; y++)
                new ReadOnlySpan<byte>(buffer + y * stride, width * 4).CopyTo(pixels.AsSpan(y * width * 4));
        }
        finally { NativeMemory.AlignedFree(buffer); }
        for (var i = 3; i < pixels.Length; i += 4)
            pixels[i] = 255;

        // Videos of a phone held upright come lying on their side
        var orientation = MpvApi.GetInt(_player, "video-params/rotate") switch
        {
            90 => 6,
            180 => 3,
            270 => 8,
            _ => 1
        };
        return new(Pixels.Turn(new(pixels, width, height, fullWidth, fullHeight), orientation), MpvApi.GetDouble(_player, "duration"));
    }

    /// <param name="to">Null: the picture is only taken away from the player. It can be drawn later.</param>
    int Render(byte* to, int width, int height, int stride)
    {
        int no = 0, skip = to == null ? 1 : 0;
        var size = stackalloc int[2] { width, height };
        var line = (nuint)stride;
        fixed (byte* format = "bgr0\0"u8)
        {
            var options = stackalloc MpvApi.RenderParam[]
            {
                new() { Type = MpvApi.RenderWait, Data = &no }, new() { Type = MpvApi.RenderSkip, Data = &skip },
                new() { Type = MpvApi.RenderSize, Data = size }, new() { Type = MpvApi.RenderFormat, Data = format },
                new() { Type = MpvApi.RenderStride, Data = &line }, new() { Type = MpvApi.RenderPixels, Data = to },
                default
            };
            return MpvApi.mpv_render_context_render(_renderer, options);
        }
    }

    // ---- from a stream, for Explorer ----

    static Stream? _source;

    /// <summary>The same for a video that is not a file. One at a time in the whole process.</summary>
    public VideoFrame? Grab(Stream source, string ext, int side)
    {
        _source = source;
        MpvApi.mpv_stream_cb_add_ro(_player, "safelight", null, &OpenSource);
        // A dark scene says nothing at the size of an icon: look for a brighter one further on
        VideoFrame? best = null;
        var light = -1.0;
        foreach (var at in new[] { "10%", "30%", "50%", "70%" })
        {
            MpvApi.mpv_set_property_string(_player, "start", at);
            if (Grab("safelight://video" + ext, side) is not { } frame)
                break;
            var mean = Light(frame.Picture.Pixels);
            if (mean > light)
                (light, best) = (mean, frame);
            if (mean >= 40)
                break;
        }
        return best;
    }

    /// <summary>From 0 to 255.</summary>
    static double Light(byte[] bgra)
    {
        long sum = 0;
        for (var i = 0; i < bgra.Length; i += 4)
            sum += bgra[i] + bgra[i + 1] * 6 + bgra[i + 2] * 3;
        return sum / 10.0 / (bgra.Length / 4);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int OpenSource(void* data, byte* uri, MpvApi.StreamInfo* i)
    {
        if (_source == null)
            return -13;   // MPV_ERROR_LOADING_FAILED
        _source.Position = 0;
        i->Read = &ReadSource;
        i->Seek = &SeekSource;
        i->Size = &SizeSource;
        i->Close = &CloseSource;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static long ReadSource(void* c, byte* to, ulong n)
    {
        try
        {
            return _source!.Read(new Span<byte>(to, (int)Math.Min(n, 1 << 20)));
        }
        catch { return -1; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static long SeekSource(void* c, long at)
    {
        try
        {
            return _source!.Seek(at, SeekOrigin.Begin);
        }
        catch { return -1; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static long SizeSource(void* c) => _source!.Length;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void CloseSource(void* c)
    {
    }
}
