using System.Globalization;
using System.Runtime.InteropServices;
using Safelight.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using static Safelight.Core.Loc;

namespace Safelight.Views;

public sealed partial class VideoView : UserControl
{
    MpvPlayer? _p;
    nint _chain;
    bool _updating, _paused, _ended, _plain, _barOff, _barBefore;
    bool _making, _closed, _once, _hold;   // being made; closed for good; and how the file is to begin
    TaskCompletionSource _shown = new();
    double _duration, _subPos = 100;
    long _seekHold, _woke;
    Windows.Foundation.Point _at;
    readonly DispatcherTimer _hide = new() { Interval = TimeSpan.FromSeconds(2.5) };

    public event Action? FullScreenRequested;
    public event Action? DoubleClicked;
    readonly Clicks _clicks = new(three: true);
    public event Action? Ended;
    public bool Failed
    {
        get; private set;
    }
    /// <summary>Leaves room for the viewer's own bar, which lies over the video in full screen.</summary>
    public void LiftBar(bool on)
    {
        Bar.Margin = new(24, 0, 24, on ? 64 : 16);
        Subtitles();
    }
    public string? Path
    {
        get; private set;
    }

    public VideoView()
    {
        InitializeComponent();
        _hide.Tick += (_, _) =>
        {
            _hide.Stop();
            if (!_paused && _p != null)
                HideBar();
        };
        // A click has hidden the bar: the mouse does not bring it back. A finger moves a little in every tap, so it only keeps the bar from hiding
        Root.PointerMoved += (_, e) =>
        {
            var q = e.GetCurrentPoint(Root).Position;
            if (!_barOff && (Bar.Opacity > 0 || e.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Touch) && Math.Abs(q.X - _at.X) + Math.Abs(q.Y - _at.Y) > 2)
                Wake();
            _at = q;
        };
        Root.PointerExited += (_, _) =>
        {
            if (!_paused)
            {
                _hide.Stop();
                _hide.Start();
            }
        };
        Panel.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(Panel) is { Properties.IsLeftButtonPressed: true } p)
                _clicks.Down(p);
        };
        Panel.PointerReleased += (_, e) => _clicks.Up(e.GetCurrentPoint(Panel));
        _clicks.One += () =>
        {
            _barBefore = Bar.Opacity > 0;
            ToggleBar();
        };
        _clicks.Two += () => DoubleClicked?.Invoke();
        _clicks.Three += () =>
        {
            if (_barBefore)
                Wake();
            else
                HideBar();   // the first of the clicks has hidden or shown it
            FullScreenRequested?.Invoke();
        };
        Panel.SizeChanged += (_, _) =>
        {
            Resize();
            Subtitles();
        };
        Bar.SizeChanged += (_, _) => Subtitles();
        Panel.CompositionScaleChanged += (_, _) => Resize();
        Seek.ValueChanged += (_, e) =>
        {
            if (!_updating)
            {
                _seekHold = Environment.TickCount64;
                SeekTo(e.NewValue);
            }
        };
        Vol.Value = Settings.Current.Volume;
        Vol.ValueChanged += (_, e) =>
        {
            Settings.Current.Volume = e.NewValue;
            Settings.Current.Muted = false;
            ApplyVolume();
        };
        LoopBtn.IsChecked = Settings.Current.LoopVideo;
    }

    /// <summary>The bar would cover the subtitles at the bottom, so they stand above it while it is there.</summary>
    void Subtitles()
    {
        var bar = Bar.Opacity > 0 ? Bar.ActualHeight + Bar.Margin.Bottom : 0;
        var at = Math.Round(100 * (1 - bar / Math.Max(1, Panel.ActualHeight)));
        if (_p == null || at < 50 || at == _subPos)
            return;
        _p.Set("sub-pos", _subPos = at);
    }

    int PxW => (int)Math.Round(Math.Max(8, Panel.ActualWidth * Panel.CompositionScaleX));
    int PxH => (int)Math.Round(Math.Max(8, Panel.ActualHeight * Panel.CompositionScaleY));

    void Resize()
    {
        _p?.Resize(PxW, PxH);
        ApplyScale();
    }

    /// <summary>The first picture of the file is on the screen, or it cannot be played.</summary>
    public Task Shown => _shown.Task;

    /// <param name="plain">An animated picture: loops silently without controls.</param>
    /// <param name="once">Slide show: play at once and do not repeat.</param>
    public void Play(string path, bool plain, bool once = false)
    {
        Path = path;
        _plain = plain;
        _once = once;
        _ended = Failed = false;
        _duration = 0;
        _hold = !(plain || once || Settings.Current.AutoplayVideo);
        _shown.TrySetResult();
        _shown = new(TaskCreationOptions.RunContinuationsAsynchronously);
        VideoCrash.Open(this, path);
        ErrorText.Visibility = Visibility.Collapsed;
        Bar.Visibility = plain ? Visibility.Collapsed : Visibility.Visible;
        SpeedText.Text = "1×";
        if (_p != null)
            Begin(_p);
        else
        {
            _paused = _hold;
            Icon();
            if (!_making)
                _ = Make(path);
        }
        Wake();
    }

    /// <summary>The library of the player is large, and from a slow disk it takes seconds: the window does not wait for it.
    /// Meanwhile the user may have gone on to another file.</summary>
    async Task Make(string path)
    {
        _making = true;
        MpvPlayer? p = null;
        int w = PxW, h = PxH;
        try
        {
            p = await Program.TakePlayer(path) ?? await Task.Run(() => new MpvPlayer(w, h));
        }
        catch (Exception e) { Paths.LogError("mpv", e); }
        _making = false;
        if (_closed)
        {
            p?.Dispose();
            return;
        }
        if (p == null)
        {
            if (Path != null)
                Fail(Tr("Can’t start the video player"));
            return;
        }
        _p = p;
        p.SwapChain += c =>
        {
            if (!DispatcherQueue.TryEnqueue(() =>
            {
                if (_p == p)
                {
                    SetChain(c);
                    Resize();
                }
                Marshal.Release(c);
            }))
                Marshal.Release(c);
        };   // the panel keeps its own reference
        p.Property += (n, v) => DispatcherQueue.TryEnqueue(() => { if (_p == p) OnProperty(n, v); });
        p.Shown += () => DispatcherQueue.TryEnqueue(() => { if (_p == p) _shown.TrySetResult(); });
        p.Failed += e => DispatcherQueue.TryEnqueue(() => { if (_p == p) Fail(Tr("Can’t play this file")); });
        p.Listen();
        Resize();
        if (Path != null)
            Begin(p);
        else if (p.Opened != null)
        {
            p.Command("stop");
            p.Opened = null;
        }
    }

    void Begin(MpvPlayer p)
    {
        ApplyVolume();
        // Animated pictures look like the other pictures: not enlarged, on the window background.
        p.Set("video-unscaled", _plain ? "downscale-big" : "no");
        p.Set("background-color", !_plain ? "#000000" : ActualTheme == ElementTheme.Dark ? "#202020" : "#F3F3F3");
        p.Set("speed", 1.0);
        p.Set("loop-file", _plain || Settings.Current.LoopVideo && !_once ? "inf" : "no");
        if (p.Opened != Path)
            p.Play(Path!);
        p.Opened = null;
        p.Set("pause", _hold);
    }

    /// <summary>The slide show has started on this video.</summary>
    public void PlayOnce()
    {
        _once = true;
        _hold = false;
        _p?.Set("loop-file", "no");
        if (_ended)
            SeekTo(0);
        _p?.Set("pause", false);
    }

    public void Stop()
    {
        if (Path == null)
            return;
        Path = null;
        _shown.TrySetResult();
        _hide.Stop();
        _clicks.Stop();
        _p?.Set("pause", true);
        _p?.Command("stop");
        VideoCrash.Open(this, null);
    }

    public void Close()
    {
        _closed = true;
        _shown.TrySetResult();
        _hide.Stop();
        _clicks.Stop();
        SetChain(0);
        _p?.Dispose();
        _p = null;
        Path = null;
        VideoCrash.Open(this, null);
    }

    void Fail(string s)
    {
        Failed = true;
        _shown.TrySetResult();
        ErrorText.Text = s;
        ErrorText.Visibility = Visibility.Visible;
    }

    void OnProperty(string n, object? v)
    {
        switch (n)
        {
            case "time-pos" when v is double t:
                PosText.Text = Format(t);
                if (Environment.TickCount64 - _seekHold > 400)
                {
                    _updating = true;
                    Seek.Value = t;
                    _updating = false;
                }
                break;
            case "duration" when v is double d:
                _duration = d;
                DurText.Text = Format(d);
                _updating = true;
                Seek.Maximum = Math.Max(0.1, d);
                Seek.StepFrequency = Math.Max(0.01, d / 2000);
                _updating = false;
                break;
            case "pause" when v is bool b:
                _paused = b;
                Icon();
                Wake();
                break;
            case "eof-reached":
                _ended = v is true;
                Icon();
                if (_ended)
                {
                    Wake();
                    Ended?.Invoke();
                }
                break;
            case "track-list/count":
                TracksBtn.Visibility = v is long and > 2 ? Visibility.Visible : Visibility.Collapsed;
                break;
        }
    }

    void Icon() => PlayIcon.Glyph = _paused || _ended ? "\uF5B0" : "\uF8AE";

    static string Format(double s)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, s));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t:mm\\:ss}" : $"{t.Minutes}:{t:ss}";
    }

    public void Wake()
    {
        if (_plain)
            return;
        _barOff = false;
        if (Bar.Opacity == 0)
            _woke = Environment.TickCount64;
        Bar.Opacity = 1;
        Bar.IsHitTestVisible = true;
        Subtitles();
        _hide.Stop();
        if (!_paused && !_ended)
            _hide.Start();
    }

    void HideBar()
    {
        Bar.Opacity = 0;
        Bar.IsHitTestVisible = false;
        Subtitles();
    }

    /// <summary>A click on the picture hides the bar until the next click, also while paused.</summary>
    void ToggleBar()
    {
        if (_plain)
            return;
        // The hand moves the mouse a little in a click. If that has just shown the bar, the click was meant to show it.
        if (Bar.Opacity == 0 || Environment.TickCount64 - _woke < 300)
        {
            Wake();
            return;
        }
        _hide.Stop();
        _barOff = true;
        HideBar();
    }

    public void TogglePlay()
    {
        if (_plain)
            return;
        if (_p == null)
        {
            _hold = _paused = !_hold;
            Icon();
        }   // it is not ready yet
        else if (_ended)
        {
            SeekTo(0);
            _p.Set("pause", false);
        }
        else
            _p.Set("pause", !_paused);
    }

    void SeekTo(double s) => _p?.Command("seek", s.ToString("0.###", CultureInfo.InvariantCulture), "absolute+exact");
    public void SeekBy(double s)
    {
        _p?.Command("seek", s.ToString(CultureInfo.InvariantCulture), "relative+exact");
        Wake();
    }
    public void VolumeBy(double d)
    {
        Vol.Value = Math.Clamp(Vol.Value + d, 0, 100);
        Wake();
    }

    void ApplyVolume()
    {
        var m = _plain || Settings.Current.Muted;
        _p?.Set("volume", Settings.Current.Volume);
        _p?.Set("mute", m);
        MuteIcon.Glyph = m || Settings.Current.Volume == 0 ? "\uE74F" : "\uE767";
    }

    public void ToggleMute()
    {
        Settings.Current.Muted = !Settings.Current.Muted;
        ApplyVolume();
        Wake();
    }

    void Mute_Click(object s, RoutedEventArgs e) => ToggleMute();
    void Play_Click(object s, RoutedEventArgs e) => TogglePlay();
    void Back10_Click(object s, RoutedEventArgs e) => SeekBy(-10);
    void Fwd30_Click(object s, RoutedEventArgs e) => SeekBy(30);
    void Loop_Click(object s, RoutedEventArgs e)
    {
        Settings.Current.LoopVideo = LoopBtn.IsChecked == true;
        _p?.Set("loop-file", Settings.Current.LoopVideo ? "inf" : "no");
    }

    void Speed_Click(object s, RoutedEventArgs e)
    {
        var f = new MenuFlyout();
        foreach (var v in new[] { 0.25, 0.5, 0.75, 1, 1.25, 1.5, 2, 3 })
        {
            var i = new RadioMenuFlyoutItem { Text = $"{v:0.##}×", IsChecked = SpeedText.Text == $"{v:0.##}×", GroupName = "speed" };
            i.Click += (_, _) =>
            {
                _p?.Set("speed", v);
                SpeedText.Text = i.Text;
            };
            f.Items.Add(i);
        }
        f.ShowAt(SpeedBtn);
    }

    async void Tracks_Click(object s, RoutedEventArgs e)
    {
        if (_p is not { } p)
            return;
        var (tracks, audio, subs) = await Task.Run(() =>
        {
            var l = new List<(string? type, string id, string name)>();
            for (long i = 0, n = p.GetInt("track-list/count"); i < n; i++)
            {
                string? G(string what) => p.Get($"track-list/{i}/{what}");
                l.Add((G("type"), G("id") ?? "1", string.Join(" · ", new[] { G("lang"), G("title"), G("codec") }.Where(x => !string.IsNullOrEmpty(x)))));
            }
            return (l, p.Get("aid"), p.Get("sid"));
        });
        if (_p != p)
            return;
        var f = new MenuFlyout();
        foreach (var (type, prop, title, cur) in new[] { ("audio", "aid", Tr("Audio"), audio), ("sub", "sid", Tr("Subtitles"), subs) })
        {
            var sub = new MenuFlyoutSubItem { Text = title };
            void Add(string text, string id)
            {
                var i = new RadioMenuFlyoutItem { Text = text, GroupName = type, IsChecked = cur == id };   // the group first, or the subtitles take the mark from the audio
                i.Click += (_, _) => _p?.Set(prop, id);
                sub.Items.Add(i);
            }
            if (type == "sub")
                Add(Tr("Off"), "no");
            foreach (var (_, id, name) in tracks.Where(t => t.type == type))
                Add(name.Length > 0 ? name : Tr("Track {0}", id), id);
            if (sub.Items.Count > 0)
                f.Items.Add(sub);
        }
        f.ShowAt(TracksBtn);
    }

    /// <summary>What the player knows about the file. It answers when it has time.</summary>
    public Task<List<(string, string)>> Details() => _p is { } p && Path is { } path ? Task.Run(() => Details(p, path)) : Task.FromResult(new List<(string, string)>());

    static List<(string, string)> Details(MpvPlayer p, string path)
    {
        var r = new List<(string, string)>();
        if (p.Get("path") != path)
            return r;   // it is still at the file before, or at the next one already
        static string Line(params string?[] parts) => string.Join("  ·  ", parts.Where(x => x != null));
        var audio = Written(p, "audio");
        if (audio == 0)
            audio = p.GetInt("audio-bitrate");   // measured while it plays, and for sound that is nearly the same all the time
        if ((p.Get("video-codec-name") ?? p.Get("video-format")) is { } codec)
        {
            var video = Written(p, "video");
            var rate = Rate(video);
            // Matroska may say nothing about it: the video is what the sound leaves of the file
            if (video == 0 && p.GetDouble("duration") is > 0 and var d)
                rate = Rate((long)(p.GetInt("file-size") * 8 / d) - audio, "≈ ");
            r.Add((Tr("Video"), Line(codec.ToUpperInvariant(), $"{p.GetDouble("container-fps"):0.##} {Tr("fps")}", rate)));
        }
        if (p.Get("audio-codec-name") is { } a)
            r.Add((Tr("Audio"), Line(a.ToUpperInvariant(), $"{p.GetInt("audio-params/channel-count")} {Tr("ch")}", $"{p.GetInt("audio-params/samplerate") / 1000.0:0.#} {Tr("kHz")}", Rate(audio))));
        return r;
    }

    /// <summary>The average bitrate as the file itself gives it, 0 when it does not.</summary>
    static long Written(MpvPlayer p, string type)
    {
        var track = $"current-tracks/{type}/";
        if (p.GetInt(track + "demux-bitrate") is > 0 and var rate)
            return rate;
        return long.TryParse(p.Get(track + "metadata/by-key/BPS") ?? p.Get(track + "metadata/by-key/BPS-eng"), out var tag) ? tag : 0;
    }

    static string? Rate(long bits, string about = "") => bits <= 0 ? null : about + (bits >= 1_000_000 ? $"{bits / 1e6:0.#} {Tr("Mbps")}" : $"{bits / 1000.0:0} {Tr("kbps")}");

    // ---- hosting of the swap chain made by mpv ----

    static readonly Guid PanelNative = new("63aad0b8-7c24-40ff-85a8-640d944cc325"), SwapChain2 = new("a8be2ac4-199f-4946-b331-79599fb98de7");

    unsafe void SetChain(nint chain)
    {
        if (chain == 0 && _chain == 0)
            return;
        _chain = chain;
        var unk = ((WinRT.IWinRTObject)Panel).NativeObject.ThisPtr;
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unk, in PanelNative, out var native));
        try
        {
            Marshal.ThrowExceptionForHR(((delegate* unmanaged<nint, nint, int>)(*(void***)native)[3])(native, chain));
        }
        finally { Marshal.Release(native); }
    }

    struct Matrix
    {
        public float M11, M12, M21, M22, Dx, Dy;
    }

    /// <summary>The chain is in physical pixels, the panel in DIPs.</summary>
    unsafe void ApplyScale()
    {
        if (_chain == 0 || Marshal.QueryInterface(_chain, in SwapChain2, out var sc) < 0)
            return;
        var m = new Matrix { M11 = 1 / Panel.CompositionScaleX, M22 = 1 / Panel.CompositionScaleY };
        ((delegate* unmanaged<nint, Matrix*, int>)(*(void***)sc)[34])(sc, &m);
        Marshal.Release(sc);
    }
}
