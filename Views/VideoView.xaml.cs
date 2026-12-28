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
    MpvPlayer? _player;
    nint _chain;
    bool _updating, _paused, _ended, _plain, _barOff, _barBefore;
    bool _making, _closed, _once, _hold;   // being made; closed for good; and how the file is to begin
    TaskCompletionSource _shown = new();
    double _duration, _subPos = 100;
    long _seekHold, _woke;
    Windows.Foundation.Point _at;
    readonly Delay _hide;

    public event Action? FullScreenRequested;
    public event Action? DoubleClicked;
    readonly Clicks _clicks = new(three: true);
    public event Action? Ended;
    public bool Failed { get; private set; }

    /// <summary>Leaves room for the viewer's own bar, which lies over the video in full screen.</summary>
    public void LiftBar(bool on)
    {
        Bar.Margin = new(24, 0, 24, on ? 64 : 16);
        Subtitles();
    }

    public string? Path { get; private set; }

    public VideoView()
    {
        _hide = new(2500, () => { if (!_paused && _player != null) HideBar(); });
        InitializeComponent();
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
        if (_player == null || at < 50 || at == _subPos)
            return;
        _player.Set("sub-pos", _subPos = at);
    }

    int PxW => (int)Math.Round(Math.Max(8, Panel.ActualWidth * Panel.CompositionScaleX));
    int PxH => (int)Math.Round(Math.Max(8, Panel.ActualHeight * Panel.CompositionScaleY));

    void Resize()
    {
        _player?.Resize(PxW, PxH);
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
        if (_player != null)
            Begin(_player);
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
        _player = p;
        p.SwapChain += c =>
        {
            if (!DispatcherQueue.TryEnqueue(() =>
            {
                if (_player == p)
                {
                    SetChain(c);
                    Resize();
                }
                Marshal.Release(c);
            }))
                Marshal.Release(c);
        };   // the panel keeps its own reference
        p.Property += (n, v) => DispatcherQueue.TryEnqueue(() => { if (_player == p) OnProperty(n, v); });
        p.Shown += () => DispatcherQueue.TryEnqueue(() => { if (_player == p) _shown.TrySetResult(); });
        p.Failed += e => DispatcherQueue.TryEnqueue(() => { if (_player == p) Fail(Tr("Can’t play this file")); });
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
        _player?.Set("loop-file", "no");
        if (_ended)
            SeekTo(0);
        _player?.Set("pause", false);
    }

    public void Stop()
    {
        if (Path == null)
            return;
        Path = null;
        _shown.TrySetResult();
        _hide.Stop();
        _clicks.Stop();
        _player?.Set("pause", true);
        _player?.Command("stop");
        VideoCrash.Open(this, null);
    }

    public void Close()
    {
        _closed = true;
        _shown.TrySetResult();
        _hide.Stop();
        _clicks.Stop();
        SetChain(0);
        _player?.Dispose();
        _player = null;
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
        if (_player == null)
        {
            _hold = _paused = !_hold;
            Icon();
        }   // it is not ready yet
        else if (_ended)
        {
            SeekTo(0);
            _player.Set("pause", false);
        }
        else
            _player.Set("pause", !_paused);
    }

    void SeekTo(double s) => _player?.Command("seek", s.ToString("0.###", CultureInfo.InvariantCulture), "absolute+exact");

    public void SeekBy(double s)
    {
        _player?.Command("seek", s.ToString(CultureInfo.InvariantCulture), "relative+exact");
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
        _player?.Set("volume", Settings.Current.Volume);
        _player?.Set("mute", m);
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
        _player?.Set("loop-file", Settings.Current.LoopVideo ? "inf" : "no");
    }

    void Speed_Click(object s, RoutedEventArgs e)
    {
        var f = new MenuFlyout();
        foreach (var v in new[] { 0.25, 0.5, 0.75, 1, 1.25, 1.5, 2, 3 })
        {
            var i = new RadioMenuFlyoutItem { Text = $"{v:0.##}×", IsChecked = SpeedText.Text == $"{v:0.##}×", GroupName = "speed" };
            i.Click += (_, _) =>
            {
                _player?.Set("speed", v);
                SpeedText.Text = i.Text;
            };
            f.Items.Add(i);
        }
        f.ShowAt(SpeedBtn);
    }

    async void Tracks_Click(object s, RoutedEventArgs e)
    {
        if (_player is not { } p)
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
        if (_player != p)
            return;
        var f = new MenuFlyout();
        foreach (var (type, prop, title, cur) in new[] { ("audio", "aid", Tr("Audio"), audio), ("sub", "sid", Tr("Subtitles"), subs) })
        {
            var sub = new MenuFlyoutSubItem { Text = title };
            void Add(string text, string id)
            {
                var i = new RadioMenuFlyoutItem { Text = text, GroupName = type, IsChecked = cur == id };   // the group first, or the subtitles take the mark from the audio
                i.Click += (_, _) => _player?.Set(prop, id);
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
    public async Task<List<(string label, string text)>> Details() => _player is { } p && Path is { } path ? await Task.Run(() => VideoInfo.Of(p, path)) : [];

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
