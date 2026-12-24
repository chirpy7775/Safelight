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
    bool _updating, _paused, _pausedBefore, _ended, _plain;
    double _duration, _subPos = 100;
    long _seekHold;
    Windows.Foundation.Point _at;
    readonly DispatcherTimer _hide = new() { Interval = TimeSpan.FromSeconds(2.5) };

    public event Action? FullScreenRequested;
    public event Action? Ended;
    public bool Failed { get; private set; }
    /// <summary>Leaves room for the viewer's own bar, which lies over the video in full screen.</summary>
    public void LiftBar(bool on) { Bar.Margin = new(24, 0, 24, on ? 64 : 16); Subtitles(); }
    public string? Path { get; private set; }

    public VideoView()
    {
        InitializeComponent();
        _hide.Tick += (_, _) => { _hide.Stop(); if (!_paused && _p != null) { Bar.Opacity = 0; Bar.IsHitTestVisible = false; Subtitles(); } };
        Root.PointerMoved += (_, e) => { var q = e.GetCurrentPoint(Root).Position; if (Math.Abs(q.X - _at.X) + Math.Abs(q.Y - _at.Y) > 2) Wake(); _at = q; };
        Root.PointerExited += (_, _) => { if (!_paused) { _hide.Stop(); _hide.Start(); } };
        Panel.Tapped += (_, _) => { _pausedBefore = _paused; TogglePlay(); };
        // The first click of the two has already paused or resumed the video: undo that.
        Panel.DoubleTapped += (_, _) => { if (!_plain) _p?.Set("pause", _pausedBefore); FullScreenRequested?.Invoke(); };
        Panel.SizeChanged += (_, _) => { Resize(); Subtitles(); };
        Bar.SizeChanged += (_, _) => Subtitles();
        Panel.CompositionScaleChanged += (_, _) => Resize();
        Seek.ValueChanged += (_, e) => { if (!_updating) { _seekHold = Environment.TickCount64; SeekTo(e.NewValue); } };
        Vol.Value = Settings.Current.Volume;
        Vol.ValueChanged += (_, e) => { Settings.Current.Volume = e.NewValue; Settings.Current.Muted = false; ApplyVolume(); };
        LoopBtn.IsChecked = Settings.Current.LoopVideo;
    }

    /// <summary>The bar would cover the subtitles at the bottom, so they stand above it while it is there.</summary>
    void Subtitles()
    {
        var bar = Bar.Opacity > 0 ? Bar.ActualHeight + Bar.Margin.Bottom : 0;
        var at = Math.Round(100 * (1 - bar / Math.Max(1, Panel.ActualHeight)));
        if (_p == null || at < 50 || at == _subPos) return;
        _p.Set("sub-pos", _subPos = at);
    }

    int PxW => (int)Math.Round(Math.Max(8, Panel.ActualWidth * Panel.CompositionScaleX));
    int PxH => (int)Math.Round(Math.Max(8, Panel.ActualHeight * Panel.CompositionScaleY));

    void Resize() { _p?.Resize(PxW, PxH); ApplyScale(); }

    /// <param name="plain">An animated picture: loops silently without controls.</param>
    /// <param name="once">Slide show: play at once and do not repeat.</param>
    public void Play(string path, bool plain, bool once = false)
    {
        Path = path; _plain = plain; _ended = Failed = false; _duration = 0;
        ErrorText.Visibility = Visibility.Collapsed;
        Bar.Visibility = plain ? Visibility.Collapsed : Visibility.Visible;
        if (_p == null)
        {
            try { _p = Program.TakePlayer(path) ?? new MpvPlayer(PxW, PxH); }
            catch (Exception e) { Paths.LogError("mpv", e); Fail(Tr("Can’t start the video player")); return; }
            var p = _p;
            p.SwapChain += c => DispatcherQueue.TryEnqueue(() => { if (_p == p) { SetChain(c); Resize(); } });
            p.Property += (n, v) => DispatcherQueue.TryEnqueue(() => { if (_p == p) OnProperty(n, v); });
            p.Failed += e => DispatcherQueue.TryEnqueue(() => { if (_p == p) Fail(Tr("Can’t play this file")); });
            p.Listen();
            Resize();
        }
        ApplyVolume();
        // Animated pictures look like the other pictures: not enlarged, on the window background.
        _p.Set("video-unscaled", plain ? "downscale-big" : "no");
        _p.Set("background-color", !plain ? "#000000" : ActualTheme == ElementTheme.Dark ? "#202020" : "#F3F3F3");
        _p.Set("speed", 1.0); SpeedText.Text = "1×";
        _p.Set("loop-file", plain || Settings.Current.LoopVideo && !once ? "inf" : "no");
        if (_p.Opened != path) _p.Play(path);
        _p.Opened = null;
        _p.Set("pause", !(plain || once || Settings.Current.AutoplayVideo));
        Wake();
    }

    /// <summary>The slide show has started on this video.</summary>
    public void PlayOnce()
    {
        _p?.Set("loop-file", "no");
        if (_ended) SeekTo(0);
        _p?.Set("pause", false);
    }

    public void Stop()
    {
        if (Path == null) return;
        Path = null;
        _hide.Stop();
        _p?.Set("pause", true);
        _p?.Command("stop");
    }

    public void Close()
    {
        _hide.Stop();
        SetChain(0);
        _p?.Dispose();
        _p = null; Path = null;
    }

    void Fail(string s) { Failed = true; ErrorText.Text = s; ErrorText.Visibility = Visibility.Visible; }

    void OnProperty(string n, object? v)
    {
        switch (n)
        {
            case "time-pos" when v is double t:
                PosText.Text = Format(t);
                if (Environment.TickCount64 - _seekHold > 400) { _updating = true; Seek.Value = t; _updating = false; }
                break;
            case "duration" when v is double d:
                _duration = d; DurText.Text = Format(d);
                _updating = true; Seek.Maximum = Math.Max(0.1, d); Seek.StepFrequency = Math.Max(0.01, d / 2000); _updating = false;
                break;
            case "pause" when v is bool b: _paused = b; Icon(); Wake(); break;
            case "eof-reached": _ended = v is true; Icon(); if (_ended) { Wake(); Ended?.Invoke(); } break;
            case "track-list/count": TracksBtn.Visibility = v is long and > 2 ? Visibility.Visible : Visibility.Collapsed; break;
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
        if (_plain) return;
        Bar.Opacity = 1; Bar.IsHitTestVisible = true;
        Subtitles();
        _hide.Stop();
        if (!_paused && !_ended) _hide.Start();
    }

    public void TogglePlay()
    {
        if (_plain) return;
        if (_ended) { SeekTo(0); _p?.Set("pause", false); }
        else _p?.Set("pause", !_paused);
    }

    void SeekTo(double s) => _p?.Command("seek", s.ToString("0.###", CultureInfo.InvariantCulture), "absolute+exact");
    public void SeekBy(double s) { _p?.Command("seek", s.ToString(CultureInfo.InvariantCulture), "relative+exact"); Wake(); }
    public void VolumeBy(double d) { Vol.Value = Math.Clamp(Vol.Value + d, 0, 100); Wake(); }

    void ApplyVolume()
    {
        var m = _plain || Settings.Current.Muted;
        _p?.Set("volume", Settings.Current.Volume); _p?.Set("mute", m);
        MuteIcon.Glyph = m || Settings.Current.Volume == 0 ? "\uE74F" : "\uE767";
    }

    public void ToggleMute() { Settings.Current.Muted = !Settings.Current.Muted; ApplyVolume(); Wake(); }

    void Mute_Click(object s, RoutedEventArgs e) => ToggleMute();
    void Play_Click(object s, RoutedEventArgs e) => TogglePlay();
    void Back10_Click(object s, RoutedEventArgs e) => SeekBy(-10);
    void Fwd30_Click(object s, RoutedEventArgs e) => SeekBy(30);
    void Loop_Click(object s, RoutedEventArgs e) { Settings.Current.LoopVideo = LoopBtn.IsChecked == true; _p?.Set("loop-file", Settings.Current.LoopVideo ? "inf" : "no"); }

    void Speed_Click(object s, RoutedEventArgs e)
    {
        var f = new MenuFlyout();
        foreach (var v in new[] { 0.25, 0.5, 0.75, 1, 1.25, 1.5, 2, 3 })
        {
            var i = new RadioMenuFlyoutItem { Text = $"{v:0.##}×", IsChecked = SpeedText.Text == $"{v:0.##}×", GroupName = "speed" };
            i.Click += (_, _) => { _p?.Set("speed", v); SpeedText.Text = i.Text; };
            f.Items.Add(i);
        }
        f.ShowAt(SpeedBtn);
    }

    void Tracks_Click(object s, RoutedEventArgs e)
    {
        if (_p == null) return;
        var f = new MenuFlyout();
        foreach (var (type, prop, title) in new[] { ("audio", "aid", Tr("Audio")), ("sub", "sid", Tr("Subtitles")) })
        {
            var sub = new MenuFlyoutSubItem { Text = title };
            var cur = _p.Get(prop);
            void Add(string text, string id)
            {
                var i = new RadioMenuFlyoutItem { Text = text, GroupName = type, IsChecked = cur == id };   // the group first, or the subtitles take the mark from the audio
                i.Click += (_, _) => _p?.Set(prop, id);
                sub.Items.Add(i);
            }
            if (type == "sub") Add(Tr("Off"), "no");
            for (long i = 0, n = _p.GetInt("track-list/count"); i < n; i++)
            {
                if (_p.Get($"track-list/{i}/type") != type) continue;
                var id = _p.Get($"track-list/{i}/id") ?? "1";
                var name = string.Join(" · ", new[] { _p.Get($"track-list/{i}/lang"), _p.Get($"track-list/{i}/title"), _p.Get($"track-list/{i}/codec") }.Where(x => !string.IsNullOrEmpty(x)));
                Add(name.Length > 0 ? name : Tr("Track {0}", id), id);
            }
            if (sub.Items.Count > 0) f.Items.Add(sub);
        }
        f.ShowAt(TracksBtn);
    }

    public List<(string, string)> Details()
    {
        var r = new List<(string, string)>();
        if (_p == null) return r;
        var codec = _p.Get("video-codec-name") ?? _p.Get("video-format");
        if (codec != null)
        {
            var hw = _p.Get("hwdec-current");
            r.Add((Tr("Video"), $"{codec.ToUpperInvariant()}  ·  {_p.GetDouble("container-fps"):0.##} {Tr("fps")}  ·  {Tr(hw is null or "no" or "" ? "software decoding" : "hardware decoding")}"));
        }
        if (_p.Get("audio-codec-name") is { } a) r.Add((Tr("Audio"), $"{a.ToUpperInvariant()}  ·  {_p.GetInt("audio-params/channel-count")} {Tr("ch")}  ·  {_p.GetInt("audio-params/samplerate") / 1000.0:0.#} {Tr("kHz")}"));
        return r;
    }

    // ---- hosting of the swap chain made by mpv ----

    static readonly Guid PanelNative = new("63aad0b8-7c24-40ff-85a8-640d944cc325"), SwapChain2 = new("a8be2ac4-199f-4946-b331-79599fb98de7");

    unsafe void SetChain(nint chain)
    {
        if (chain == 0 && _chain == 0) return;
        _chain = chain;
        var unk = ((WinRT.IWinRTObject)Panel).NativeObject.ThisPtr;
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unk, in PanelNative, out var native));
        try { Marshal.ThrowExceptionForHR(((delegate* unmanaged<nint, nint, int>)(*(void***)native)[3])(native, chain)); }
        finally { Marshal.Release(native); }
    }

    struct Matrix { public float M11, M12, M21, M22, Dx, Dy; }

    /// <summary>The chain is in physical pixels, the panel in DIPs.</summary>
    unsafe void ApplyScale()
    {
        if (_chain == 0 || Marshal.QueryInterface(_chain, in SwapChain2, out var sc) < 0) return;
        var m = new Matrix { M11 = 1 / Panel.CompositionScaleX, M22 = 1 / Panel.CompositionScaleY };
        ((delegate* unmanaged<nint, Matrix*, int>)(*(void***)sc)[34])(sc, &m);
        Marshal.Release(sc);
    }
}
