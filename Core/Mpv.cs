using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using static Safelight.Core.Loc;

namespace Safelight.Core;

public static unsafe partial class MpvApi
{
    const string Lib = "libmpv-2";
    [LibraryImport(Lib)] public static partial nint mpv_create();
    [LibraryImport(Lib)] public static partial int mpv_initialize(nint h);
    [LibraryImport(Lib)] public static partial void mpv_terminate_destroy(nint h);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial int mpv_set_option_string(nint h, string name, string value);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial int mpv_set_property_string(nint h, string name, string value);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial nint mpv_get_property_string(nint h, string name);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial int mpv_get_property(nint h, string name, int format, void* data);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial int mpv_observe_property(nint h, ulong id, string name, int format);
    [LibraryImport(Lib)] public static partial int mpv_command(nint h, byte** args);
    [LibraryImport(Lib)] public static partial int mpv_command_async(nint h, ulong id, byte** args);
    [LibraryImport(Lib)] public static partial MpvEvent* mpv_wait_event(nint h, double timeout);
    [LibraryImport(Lib)] public static partial void mpv_free(nint p);
    [LibraryImport(Lib)] public static partial void mpv_wakeup(nint h);
    [LibraryImport(Lib)] public static partial int mpv_render_context_create(out nint ctx, nint h, RenderParam* p);
    [LibraryImport(Lib)] public static partial ulong mpv_render_context_update(nint ctx);
    [LibraryImport(Lib)] public static partial int mpv_render_context_render(nint ctx, RenderParam* p);
    [LibraryImport(Lib)] public static partial void mpv_render_context_free(nint ctx);

    public struct MpvEvent { public int Id; public int Error; public ulong UserData; public void* Data; }
    public struct EventProperty { public nint Name; public int Format; public void* Data; }
    public struct EventEndFile { public int Reason; public int Error; }
    public struct RenderParam { public int Type; public void* Data; }

    public const int EvShutdown = 1, EvEndFile = 7, EvFileLoaded = 8, EvPropertyChange = 22, EvPlaybackRestart = 21;
    public const int FmtNone = 0, FmtString = 1, FmtFlag = 3, FmtInt64 = 4, FmtDouble = 5;

    public static int Command(nint h, bool async, params string[] args)
    {
        var ptrs = stackalloc byte*[args.Length + 1];
        for (var i = 0; i < args.Length; i++) ptrs[i] = (byte*)Marshal.StringToCoTaskMemUTF8(args[i]);
        ptrs[args.Length] = null;
        try { return async ? mpv_command_async(h, 0, ptrs) : mpv_command(h, ptrs); }
        finally { for (var i = 0; i < args.Length; i++) Marshal.FreeCoTaskMem((nint)ptrs[i]); }
    }

    public static string? GetString(nint h, string name)
    {
        var p = mpv_get_property_string(h, name);
        if (p == 0) return null;
        var s = Marshal.PtrToStringUTF8(p);
        mpv_free(p);
        return s;
    }
    public static double GetDouble(nint h, string name) { double d = 0; return mpv_get_property(h, name, FmtDouble, &d) >= 0 ? d : 0; }
    public static long GetInt(nint h, string name) { long d = 0; return mpv_get_property(h, name, FmtInt64, &d) >= 0 ? d : 0; }

    /// <summary>Options shared by the player and the thumbnailer: never touch user files outside our folder.</summary>
    public static void CommonOptions(nint h)
    {
        void O(string n, string v) => mpv_set_option_string(h, n, v);
        O("config", "no"); O("load-scripts", "no"); O("ytdl", "no"); O("osc", "no"); O("osd-level", "0");
        O("input-default-bindings", "no"); O("input-vo-keyboard", "no"); O("input-cursor", "no"); O("input-media-keys", "no");
        O("gpu-shader-cache-dir", Path.Combine(Paths.Data, "shaders")); O("icc-cache-dir", Path.Combine(Paths.Data, "shaders"));
        O("save-position-on-quit", "no"); O("resume-playback", "no"); O("save-watch-history", "no"); O("audio-client-name", "Safelight");
        O("autoload-files", "no"); O("idle", "yes"); O("terminal", "no");
    }
}

/// <summary>Plays video into a composition swap chain hosted by a SwapChainPanel.</summary>
public sealed unsafe class MpvPlayer : IDisposable
{
    readonly nint _h;
    readonly Thread _thread;
    volatile bool _closing;

    /// <summary>Raised on the mpv thread.</summary>
    public event Action<nint>? SwapChain;
    public event Action<string, object?>? Property;
    public event Action? Loaded;
    public event Action<int>? Failed;

    public MpvPlayer(int width, int height)
    {
        _h = MpvApi.mpv_create();
        if (_h == 0) throw new InvalidOperationException("mpv_create");
        MpvApi.CommonOptions(_h);
        O("vo", "gpu-next"); O("gpu-api", "d3d11"); O("gpu-context", "d3d11");
        O("d3d11-output-mode", "composition"); Resize(width, height);
        O("hwdec", "auto-safe"); O("keep-open", "yes"); O("target-colorspace-hint", "no");
        O("background", "color"); O("background-color", "#000000"); O("force-window", "no");
        O("volume-max", "100"); O("sub-auto", "fuzzy"); O("autoload-files", "yes"); O("cover-art-auto", "no"); O("audio-file-auto", "no");
        var r = MpvApi.mpv_initialize(_h);
        if (r < 0) throw new InvalidOperationException($"mpv_initialize {r}");
        foreach (var (n, f) in new[] { ("display-swapchain", MpvApi.FmtInt64), ("time-pos", MpvApi.FmtDouble), ("duration", MpvApi.FmtDouble),
                     ("pause", MpvApi.FmtFlag), ("eof-reached", MpvApi.FmtFlag), ("track-list/count", MpvApi.FmtInt64) })
            MpvApi.mpv_observe_property(_h, 1, n, f);
        _thread = new Thread(Loop) { IsBackground = true, Name = "mpv events" };
        _thread.Start();
    }

    void O(string n, string v) => MpvApi.mpv_set_option_string(_h, n, v);

    public void Resize(int w, int h) => Set("d3d11-composition-size", $"{Math.Max(8, w)}x{Math.Max(8, h)}");
    public void Set(string n, string v) { if (!_closing) MpvApi.mpv_set_property_string(_h, n, v); }
    public void Set(string n, double v) => Set(n, v.ToString(CultureInfo.InvariantCulture));
    public void Set(string n, bool v) => Set(n, v ? "yes" : "no");
    public string? Get(string n) => _closing ? null : MpvApi.GetString(_h, n);
    public double GetDouble(string n) => _closing ? 0 : MpvApi.GetDouble(_h, n);
    public long GetInt(string n) => _closing ? 0 : MpvApi.GetInt(_h, n);
    public void Command(params string[] a) { if (!_closing) MpvApi.Command(_h, true, a); }
    public void Play(string path) => Command("loadfile", path);

    void Loop()
    {
        while (true)
        {
            var e = MpvApi.mpv_wait_event(_h, -1);
            if (_closing || e->Id == MpvApi.EvShutdown) break;
            switch (e->Id)
            {
                case MpvApi.EvFileLoaded: Loaded?.Invoke(); break;
                case MpvApi.EvEndFile:
                    var end = (MpvApi.EventEndFile*)e->Data;
                    if (end->Reason == 4) Failed?.Invoke(end->Error);
                    break;
                case MpvApi.EvPropertyChange:
                    var p = (MpvApi.EventProperty*)e->Data;
                    var name = Marshal.PtrToStringUTF8(p->Name)!;
                    object? v = p->Format switch
                    {
                        MpvApi.FmtDouble => *(double*)p->Data, MpvApi.FmtFlag => *(int*)p->Data != 0, MpvApi.FmtInt64 => *(long*)p->Data, _ => null
                    };
                    if (name == "display-swapchain") { if (v is long and not 0) SwapChain?.Invoke((nint)(long)v); }
                    else Property?.Invoke(name, v);
                    break;
            }
        }
    }

    /// <summary>The panel must have let go of the swap chain before this is called.</summary>
    public void Dispose()
    {
        if (_closing) return;
        _closing = true;
        MpvApi.mpv_wakeup(_h);
        // Closing the decoder can take a moment, do not hold the interface.
        Task.Run(() => { _thread.Join(2000); MpvApi.mpv_terminate_destroy(_h); });
    }
}

/// <summary>Grabs one frame from a video with the software renderer. Used by one thread.</summary>
public sealed unsafe class VideoThumbnailer : IDisposable
{
    readonly nint _h, _ctx;

    public VideoThumbnailer()
    {
        _h = MpvApi.mpv_create();
        MpvApi.CommonOptions(_h);
        void O(string n, string v) => MpvApi.mpv_set_option_string(_h, n, v);
        O("vo", "libmpv"); O("hwdec", "no"); O("aid", "no"); O("sid", "no"); O("ao", "null"); O("pause", "yes"); O("start", "10%"); O("hr-seek", "no");
        O("vd-lavc-threads", "4"); O("vd-lavc-skiploopfilter", "all"); O("sws-fast", "yes"); O("demuxer-max-bytes", "8MiB"); O("demuxer-readahead-secs", "0");
        O("keep-open", "yes");
        if (MpvApi.mpv_initialize(_h) < 0) throw new InvalidOperationException("mpv_initialize");
        fixed (byte* sw = "sw\0"u8)
        {
            var p = stackalloc MpvApi.RenderParam[2];
            p[0] = new() { Type = 1, Data = sw };
            p[1] = default;
            var r = MpvApi.mpv_render_context_create(out _ctx, _h, p);
            if (r < 0) throw new InvalidOperationException($"mpv_render_context_create {r}");
        }
    }

    public (byte[] px, int w, int h, int fw, int fh, double dur)? Grab(string path, int minSide)
    {
        while (MpvApi.mpv_wait_event(_h, 0)->Id != 0) { }
        if (MpvApi.Command(_h, false, "loadfile", path) < 0) return null;
        try
        {
            var until = Environment.TickCount64 + 8000;
            var ready = false;
            var started = false;
            while (!ready && Environment.TickCount64 < until)
            {
                var e = MpvApi.mpv_wait_event(_h, 0.02);
                if (e->Id == MpvApi.EvFileLoaded) { started = true; if (MpvApi.GetString(_h, "vid") is null or "no") return null; }
                if (e->Id == MpvApi.EvEndFile && (started || ((MpvApi.EventEndFile*)e->Data)->Reason == 4)) return null;
                if (started && (MpvApi.mpv_render_context_update(_ctx) & 1) != 0 && MpvApi.GetInt(_h, "dwidth") > 0) ready = true;
            }
            if (!ready) return null;
            int fw = (int)MpvApi.GetInt(_h, "dwidth"), fh = (int)MpvApi.GetInt(_h, "dheight");
            var k = Math.Min(1.0, Math.Min((double)minSide / Math.Min(fw, fh), minSide * 2.5 / Math.Max(fw, fh)));
            int w = Math.Max(2, (int)(fw * k)), h = Math.Max(2, (int)(fh * k));
            var stride = (nuint)((w * 4 + 63) & ~63);
            var buf = (byte*)NativeMemory.AlignedAlloc(stride * (nuint)h, 64);
            try
            {
                var size = stackalloc int[2] { w, h };
                fixed (byte* fmt = "bgr0\0"u8)
                {
                    var p = stackalloc MpvApi.RenderParam[5];
                    p[0] = new() { Type = 17, Data = size }; p[1] = new() { Type = 18, Data = fmt };
                    p[2] = new() { Type = 19, Data = &stride }; p[3] = new() { Type = 20, Data = buf }; p[4] = default;
                    if (MpvApi.mpv_render_context_render(_ctx, p) < 0) return null;
                }
                var px = new byte[w * h * 4];
                for (var y = 0; y < h; y++) new ReadOnlySpan<byte>(buf + (nuint)y * stride, w * 4).CopyTo(px.AsSpan(y * w * 4));
                for (var i = 3; i < px.Length; i += 4) px[i] = 255;
                return (px, w, h, fw, fh, MpvApi.GetDouble(_h, "duration"));
            }
            finally { NativeMemory.AlignedFree(buf); }
        }
        finally { MpvApi.Command(_h, false, "stop"); }
    }

    public void Dispose() { MpvApi.mpv_render_context_free(_ctx); MpvApi.mpv_terminate_destroy(_h); }
}
