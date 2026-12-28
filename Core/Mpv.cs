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
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial int mpv_set_property_async(nint h, ulong id, string name, int format, void* data);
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
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial int mpv_stream_cb_add_ro(nint h, string protocol, void* data, delegate* unmanaged[Cdecl]<void*, byte*, StreamInfo*, int> open);

    public struct StreamInfo
    {
        public void* Cookie;
        public delegate* unmanaged[Cdecl]<void*, byte*, ulong, long> Read;
        public delegate* unmanaged[Cdecl]<void*, long, long> Seek;
        public delegate* unmanaged[Cdecl]<void*, long> Size;
        public delegate* unmanaged[Cdecl]<void*, void> Close;
        public delegate* unmanaged[Cdecl]<void*, void> Cancel;
    }

    public struct MpvEvent
    {
        public int Id; public int Error; public ulong UserData; public void* Data;
    }
    public struct EventProperty
    {
        public nint Name; public int Format; public void* Data;
    }
    public struct EventEndFile
    {
        public int Reason; public int Error;
    }
    public struct RenderParam
    {
        public int Type; public void* Data;
    }

    public const int EvShutdown = 1, EvStartFile = 6, EvEndFile = 7, EvPlaybackRestart = 21, EvPropertyChange = 22;
    public const int RenderApi = 1, RenderWait = 12, RenderSkip = 13, RenderSize = 17, RenderFormat = 18, RenderStride = 19, RenderPixels = 20;
    public const ulong RenderNewFrame = 1;
    public const int FmtNone = 0, FmtString = 1, FmtFlag = 3, FmtInt64 = 4, FmtDouble = 5;

    public static int Command(nint h, bool async, params string[] args)
    {
        var ptrs = stackalloc byte*[args.Length + 1];
        for (var i = 0; i < args.Length; i++)
            ptrs[i] = (byte*)Marshal.StringToCoTaskMemUTF8(args[i]);
        ptrs[args.Length] = null;
        try
        {
            return async ? mpv_command_async(h, 0, ptrs) : mpv_command(h, ptrs);
        }
        finally { for (var i = 0; i < args.Length; i++) Marshal.FreeCoTaskMem((nint)ptrs[i]); }
    }

    public static string? GetString(nint h, string name)
    {
        var p = mpv_get_property_string(h, name);
        if (p == 0)
            return null;
        var s = Marshal.PtrToStringUTF8(p);
        mpv_free(p);
        return s;
    }
    public static double GetDouble(nint h, string name)
    {
        double d = 0;
        return mpv_get_property(h, name, FmtDouble, &d) >= 0 ? d : 0;
    }
    public static long GetInt(nint h, string name)
    {
        long d = 0;
        return mpv_get_property(h, name, FmtInt64, &d) >= 0 ? d : 0;
    }

    /// <summary>Options shared by the player and the thumbnailer: never touch user files outside our folder.</summary>
    public static void CommonOptions(nint h)
    {
        void O(string n, string v) => mpv_set_option_string(h, n, v);
        O("config", "no");
        O("load-scripts", "no");
        O("ytdl", "no");
        O("osc", "no");
        O("osd-level", "0");
        O("input-default-bindings", "no");
        O("input-vo-keyboard", "no");
        O("input-cursor", "no");
        O("input-media-keys", "no");
        O("gpu-shader-cache-dir", Path.Combine(Paths.Data, "shaders"));
        O("icc-cache-dir", Path.Combine(Paths.Data, "shaders"));
        O("save-position-on-quit", "no");
        O("resume-playback", "no");
        O("save-watch-history", "no");
        O("audio-client-name", "Safelight");
        O("autoload-files", "no");
        O("idle", "yes");
        O("terminal", "no");
    }
}

/// <summary>Plays video into a composition swap chain hosted by a SwapChainPanel.</summary>
public sealed unsafe class MpvPlayer : IDisposable
{
    readonly nint _h;
    readonly Thread _thread;
    volatile bool _closing;

    /// <summary>Raised on the mpv thread. Whoever listens has to release it: the player may have thrown it away before the window comes to it.</summary>
    public event Action<nint>? SwapChain;
    public event Action<string, object?>? Property;
    /// <summary>The first picture of the file is there, or the one of another place in it.</summary>
    public event Action? Shown;
    public event Action<int>? Failed;

    /// <summary>The file that is being opened already.</summary>
    public string? Opened
    {
        get; set;
    }

    /// <param name="open">Start opening this file at once, paused.</param>
    public MpvPlayer(int width, int height, string? open = null)
    {
        _h = MpvApi.mpv_create();
        if (_h == 0)
            throw new InvalidOperationException("mpv_create");
        MpvApi.CommonOptions(_h);
        O("vo", "gpu-next");
        O("gpu-api", "d3d11");
        O("gpu-context", "d3d11");
        O("d3d11-output-mode", "composition");
        O("d3d11-composition-size", $"{Math.Max(8, width)}x{Math.Max(8, height)}");
        if (VideoCrash.Card)
            O("hwdec", "auto-safe");
        else
        {
            O("hwdec", "no");
            O("vd-lavc-film-grain", "cpu");
        }
        O("keep-open", "yes");
        O("target-colorspace-hint", "no");
        O("background", "color");
        O("background-color", "#000000");
        O("force-window", "yes");   // the swap chain is not made anew for every file
        O("volume-max", "100");
        O("sub-auto", "fuzzy");
        O("autoload-files", "yes");
        O("cover-art-auto", "no");
        O("audio-file-auto", "no");
        var r = MpvApi.mpv_initialize(_h);
        if (r < 0)
            throw new InvalidOperationException($"mpv_initialize {r}");
        foreach (var (n, f) in new[] { ("display-swapchain", MpvApi.FmtInt64), ("time-pos", MpvApi.FmtDouble), ("duration", MpvApi.FmtDouble),
                     ("pause", MpvApi.FmtFlag), ("eof-reached", MpvApi.FmtFlag), ("track-list/count", MpvApi.FmtInt64) })
            MpvApi.mpv_observe_property(_h, 1, n, f);
        _thread = new Thread(Loop) { IsBackground = true, Name = "mpv events" };
        if (open != null)
        {
            Set("pause", true);
            Play(open);
            Opened = open;
        }
    }

    /// <summary>To be called after subscribing to the events.</summary>
    public void Listen() => _thread.Start();

    void O(string n, string v) => MpvApi.mpv_set_option_string(_h, n, v);

    public void Resize(int w, int h) => Set("d3d11-composition-size", $"{Math.Max(8, w)}x{Math.Max(8, h)}");
    /// <summary>Does not wait: the player may be busy opening a file for a second, and the window would hang meanwhile.</summary>
    public void Set(string n, string v)
    {
        if (_closing)
            return;
        var s = (byte*)Marshal.StringToCoTaskMemUTF8(v);
        try
        {
            MpvApi.mpv_set_property_async(_h, 0, n, MpvApi.FmtString, &s);
        }
        finally { Marshal.FreeCoTaskMem((nint)s); }
    }
    public void Set(string n, double v) => Set(n, v.ToString(CultureInfo.InvariantCulture));
    public void Set(string n, bool v) => Set(n, v ? "yes" : "no");

    // These wait until the player has time to answer, and while it opens a file that takes up to some seconds. So never on the thread of the window
    public string? Get(string n) => Ask(() => MpvApi.GetString(_h, n));
    public double GetDouble(string n) => Ask(() => MpvApi.GetDouble(_h, n));
    public long GetInt(string n) => Ask(() => MpvApi.GetInt(_h, n));

    int _asking;
    T? Ask<T>(Func<T> what)
    {
        Interlocked.Increment(ref _asking);
        try
        {
            return _closing ? default : what();
        }
        finally { Interlocked.Decrement(ref _asking); }
    }

    public void Command(params string[] a)
    {
        if (!_closing)
            MpvApi.Command(_h, true, a);
    }
    public void Play(string path) => Command("loadfile", path);

    void Loop()
    {
        while (true)
        {
            var e = MpvApi.mpv_wait_event(_h, -1);
            if (_closing || e->Id == MpvApi.EvShutdown)
                break;
            switch (e->Id)
            {
                case MpvApi.EvPlaybackRestart:
                    Shown?.Invoke();
                    break;
                case MpvApi.EvEndFile:
                    var end = (MpvApi.EventEndFile*)e->Data;
                    if (end->Reason == 4)
                        Failed?.Invoke(end->Error);
                    break;
                case MpvApi.EvPropertyChange:
                    var p = (MpvApi.EventProperty*)e->Data;
                    var name = Marshal.PtrToStringUTF8(p->Name)!;
                    object? v = p->Format switch
                    {
                        MpvApi.FmtDouble => *(double*)p->Data,
                        MpvApi.FmtFlag => *(int*)p->Data != 0,
                        MpvApi.FmtInt64 => *(long*)p->Data,
                        _ => null
                    };
                    if (name == "display-swapchain")
                    {
                        if (v is long and not 0 && SwapChain is { } take && GetInt(name) is not 0 and var now)
                        {
                            Marshal.AddRef((nint)now);
                            take((nint)now);
                        }
                    }
                    else
                        Property?.Invoke(name, v);
                    break;
            }
        }
    }

    /// <summary>The panel must have let go of the swap chain before this is called.</summary>
    public void Dispose()
    {
        if (_closing)
            return;
        _closing = true;
        Interlocked.MemoryBarrier();
        MpvApi.mpv_wakeup(_h);
        // Closing the decoder can take a moment, do not hold the interface. And nobody may be waiting for an answer any more
        Task.Run(() =>
        {
            if (_thread.IsAlive)
                _thread.Join(2000);
            while (Volatile.Read(ref _asking) > 0)
                Thread.Sleep(5);
            MpvApi.mpv_terminate_destroy(_h);
        });
    }
}
