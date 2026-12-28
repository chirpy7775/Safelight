using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using static Safelight.Core.Loc;

namespace Safelight.Core;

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
    public string? Opened { get; set; }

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
