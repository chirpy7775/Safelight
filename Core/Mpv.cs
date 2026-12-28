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
        finally
        {
            for (var i = 0;
            i < args.Length;
            i++)
                Marshal.FreeCoTaskMem((nint)ptrs[i]);
        }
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
