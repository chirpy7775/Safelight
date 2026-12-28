using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Safelight.Core;
using Windows.Foundation;

namespace Safelight.Views;

/// <summary>Shows one picture with smooth zoom, pan and rotation.</summary>
public sealed partial class ZoomCanvas : UserControl
{
    readonly CanvasControl _c = new() { ClearColor = Microsoft.UI.Colors.Transparent, UseSharedDevice = true };
    CanvasBitmap? _bmp;
    double _iw, _ih;                 // full picture size in pixels
    double _z = 1, _tz = 1;          // current and target zoom: DIPs per picture pixel
    Vector2 _o, _to;                 // offset of the picture centre from the view centre
    double _a, _ta;                  // rotation, degrees
    bool _fit = true, _animating;
    Point _mouse;
    long _last;

    public event Action? ZoomChanged;
    /// <summary>A swipe: +1 is the next picture.</summary>
    public event Action<int>? Swiped;
    public event Action? DeviceLost;
    /// <summary>With the mouse. Two taps of a finger zoom.</summary>
    public event Action? DoubleClicked, TripleClicked;
    readonly Clicks _clicks = new(three: true);
    readonly TaskCompletionSource _drawn = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>The first picture is on the screen.</summary>
    public Task Drawn => _drawn.Task;

    MonitorColours? _colours;
    /// <summary>Of the window that this canvas is in.</summary>
    public MonitorColours? Colours
    {
        set
        {
            if (_colours != null)
                _colours.Changed -= _c.Invalidate;
            _colours = value;
            if (value == null)
                return;
            value.Changed += _c.Invalidate;
            if (value.Profile != null)
                _c.Invalidate();
        }
    }

    public ZoomCanvas()
    {
        Content = _c;
        IsTabStop = false;
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        _c.Draw += OnDraw;
        _c.CreateResources += (_, e) =>
        {
            if (e.Reason == Microsoft.Graphics.Canvas.UI.CanvasCreateResourcesReason.NewDevice)
            {
                _bmp = null;
                DeviceLost?.Invoke();
            }
        };
        SizeChanged += (_, _) =>
        {
            if (_fit)
                Fit(false);
            else
            {
                Clamp();
                Snap();
            }
        };
        ManipulationMode = ManipulationModes.TranslateX | ManipulationModes.TranslateY | ManipulationModes.Scale | ManipulationModes.TranslateInertia;
        ManipulationDelta += OnManipulation;
        ManipulationCompleted += (_, e) =>
        {
            if (_fit && e.PointerDeviceType == PointerDeviceType.Touch && Math.Abs(e.Cumulative.Translation.X) > 60 && Math.Abs(e.Cumulative.Scale - 1) < 0.05)
                Swiped?.Invoke(e.Cumulative.Translation.X < 0 ? 1 : -1);
        };
        DoubleTapped += (_, e) =>
        {
            e.Handled = true;
            if (e.PointerDeviceType != PointerDeviceType.Mouse)
                ToggleFit(e.GetPosition(this));
        };
        _clicks.Two += () => DoubleClicked?.Invoke();
        _clicks.Three += () => TripleClicked?.Invoke();
        _hold.Tick += (_, _) => Hold();
        Unloaded += (_, _) =>
        {
            StopAnimation();
            _hold.Stop();
            _clicks.Stop();
        };
    }

    double Raster => XamlRoot?.RasterizationScale ?? 1;
    bool Sideways => ((int)Math.Round(_ta / 90) & 1) != 0;
    double ViewW => Sideways ? _ih : _iw;
    double ViewH => Sideways ? _iw : _ih;
    double FitZoom => _iw == 0 || ActualWidth == 0 ? 1 : Math.Min(1 / Raster, Math.Min(ActualWidth / ViewW, ActualHeight / ViewH));
    double MinZoom => Math.Min(FitZoom, 0.1 / Raster);
    double MaxZoom => Math.Max(16 / Raster, FitZoom * 4);

    public bool HasImage => _bmp != null;
    public CanvasBitmap? Image => _bmp;
    public bool IsFit => _fit;
    /// <summary>1 means one picture pixel per screen pixel.</summary>
    public double Zoom => _tz * Raster;
    /// <summary>The left button is held down and magnifies the picture.</summary>
    public bool Held
    {
        get; private set;
    }
    /// <summary>One to one. A picture that is shown so anyway is doubled.</summary>
    double Closer => FitZoom * Raster > 0.95 ? 2 : 1;

    /// <param name="keepView">The same picture in better quality: do not reset zoom.</param>
    public void SetImage(CanvasBitmap? bmp, int fullW, int fullH, bool keepView = false)
    {
        if (bmp == null)
            LetGo();
        _bmp = bmp;
        if (!keepView || fullW != (int)_iw || fullH != (int)_ih)
        {
            _iw = fullW;
            _ih = fullH;
            if (!keepView)
                _a = _ta = 0;
            if (Held)
                Magnify(_size);
            else
                Fit(false);   // the same place at the same size: two shots can be compared
        }
        _c.Invalidate();
    }

    public void SetPixels(byte[] px)
    {
        if (_bmp != null)
        {
            _bmp.SetPixelBytes(px);
            _c.Invalidate();
        }
    }

    public void Fit(bool animate = true)
    {
        _fit = true;
        _tz = FitZoom;
        _to = default;
        if (animate)
            Animate();
        else
            Snap();
        ZoomChanged?.Invoke();
    }

    public void ZoomTo(double zoom, Point? at = null)
    {
        var z = Math.Clamp(zoom / Raster, MinZoom, MaxZoom);
        var p = at is { } q ? new Vector2((float)(q.X - ActualWidth / 2), (float)(q.Y - ActualHeight / 2)) : default;
        _to = p - (p - _to) * (float)(z / _tz);
        _tz = z;
        _fit = Math.Abs(z - FitZoom) < 1e-4;
        Clamp();
        Animate();
        ZoomChanged?.Invoke();
    }

    public void ZoomBy(double k, Point? at = null)
    {
        double from = _tz, to = _tz * k, fit = FitZoom;
        // Stop at "fit" when passing it, like the stock app.
        if ((from < fit * 0.999 && to > fit) || (from > fit * 1.001 && to < fit))
            to = fit;
        ZoomTo(to * Raster, at);
    }

    public void ToggleFit(Point? at = null)
    {
        if (_fit)
            ZoomTo(Closer, at);
        else
            Fit();
    }

    // ---- the magnifier: only while the left button is held down, and without animation ----

    /// <summary>A click is shorter than this: the picture must not jump at every one.</summary>
    readonly DispatcherTimer _hold = new() { Interval = TimeSpan.FromMilliseconds(120) };

    // Both stay the same for all pictures that are seen until the button is released. So a copy in another size shows the same details
    // in the same size on the screen, and after any other pictures the first one looks as before
    double _size;       // of the magnified picture on the screen: the side of a square as large as it
    double _part = 1;   // of the view that the whole picture takes. A small one does not fill it

    /// <summary>To the edges of the view, also when the picture is small.</summary>
    double FullZoom => _iw == 0 || ActualWidth == 0 ? 1 : Math.Min(ActualWidth / ViewW, ActualHeight / ViewH);
    double Side => Math.Max(1, Math.Sqrt(ViewW * ViewH));

    void Hold()
    {
        _hold.Stop();
        Held = true;
        _part = FitZoom / FullZoom;
        Magnify(Closer / Raster * Side);
        Cursor();
    }

    void Magnify(double size)
    {
        _size = size;
        double fit = FullZoom * _part, z = Math.Clamp(size / Side, FitZoom, Math.Max(MaxZoom, FullZoom * 4));
        var changed = z != _tz;
        _tz = z;
        _fit = false;
        // The place under the mouse is the same as in the whole picture, so every corner can be reached without letting go
        _to = new Vector2((float)(_mouse.X - ActualWidth / 2), (float)(_mouse.Y - ActualHeight / 2)) * (float)(1 - z / fit);
        Clamp(true);
        Snap();
        if (changed)
            ZoomChanged?.Invoke();
    }

    /// <summary>Only until the button is released: the next time it begins at one to one again.</summary>
    public void MagnifyBy(double k)
    {
        if (Held)
            Magnify(_tz * k * Side);
    }

    void LetGo()
    {
        var waiting = _hold.IsEnabled;
        _hold.Stop();
        if (!Held)
        {
            if (waiting)
                ReleasePointerCaptures();
            return;
        }
        Held = false;
        ReleasePointerCaptures();
        Fit(false);
        Cursor();
    }

    protected override void OnPointerPressed(PointerRoutedEventArgs e)
    {
        base.OnPointerPressed(e);
        var p = e.GetCurrentPoint(this);
        if (e.Pointer.PointerDeviceType != PointerDeviceType.Mouse || !p.Properties.IsLeftButtonPressed)
            return;
        if (_clicks.Down(p) == 3)
            return;
        // A picture that is zoomed already is moved with the mouse instead
        if (!_fit || _bmp == null || !CapturePointer(e.Pointer))
            return;
        _mouse = p.Position;
        _hold.Start();
    }

    protected override void OnPointerReleased(PointerRoutedEventArgs e)
    {
        base.OnPointerReleased(e);
        LetGo();
        _clicks.Up(e.GetCurrentPoint(this));
    }

    protected override void OnPointerCanceled(PointerRoutedEventArgs e)
    {
        base.OnPointerCanceled(e);
        LetGo();
    }
    protected override void OnPointerCaptureLost(PointerRoutedEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        LetGo();
    }

    public void Rotate(bool cw)
    {
        _ta += cw ? 90 : -90;
        Fit();
    }

    /// <param name="loose">A picture smaller than the view may be anywhere in it, not only in the middle.</param>
    void Clamp(bool loose = false)
    {
        double x = (ViewW * _tz - ActualWidth) / 2, y = (ViewH * _tz - ActualHeight) / 2;
        var mx = (float)(loose ? Math.Abs(x) : Math.Max(0, x));
        var my = (float)(loose ? Math.Abs(y) : Math.Max(0, y));
        _to = new(Math.Clamp(_to.X, -mx, mx), Math.Clamp(_to.Y, -my, my));
    }

    void OnManipulation(object s, ManipulationDeltaRoutedEventArgs e)
    {
        if (Held)
            return;
        if (e.Delta.Scale != 1)
        {
            ZoomTo(_tz * e.Delta.Scale * Raster, e.Position);
            _z = _tz;
            _o = _to;
        }
        if (!_fit)
        {
            _to += new Vector2((float)e.Delta.Translation.X, (float)e.Delta.Translation.Y);
            Clamp();
            _o = _to;
        }
        else if (e.IsInertial)
            e.Complete();
        _c.Invalidate();
    }

    protected override void OnPointerMoved(PointerRoutedEventArgs e)
    {
        base.OnPointerMoved(e);
        if (Held || _hold.IsEnabled)
        {
            var p = e.GetCurrentPoint(this);
            if (!Held && p.Properties.IsLeftButtonPressed)
            {
                if (Math.Abs(p.Position.X - _mouse.X) + Math.Abs(p.Position.Y - _mouse.Y) < 5)
                    return;
                Hold();   // who moves the mouse is not clicking
            }
            if (p.Properties.IsLeftButtonPressed)
            {
                _mouse = p.Position;
                Magnify(_size);
            }
            else
                LetGo();   // another button is still down
        }
        Cursor();
    }

    InputSystemCursorShape _shape = InputSystemCursorShape.Arrow;

    void Cursor()
    {
        var shape = Held ? InputSystemCursorShape.Cross
            : !_fit && (ViewW * _tz > ActualWidth + 1 || ViewH * _tz > ActualHeight + 1) ? InputSystemCursorShape.SizeAll : InputSystemCursorShape.Arrow;
        // A new one only when it changes, not with every move of the mouse
        if (shape != _shape)
            ProtectedCursor = InputSystemCursor.Create(_shape = shape);
    }

    void Snap()
    {
        _z = _tz;
        _o = _to;
        _a = _ta;
        StopAnimation();
        _c.Invalidate();
    }
    void StopAnimation()
    {
        if (_animating)
        {
            _animating = false;
            CompositionTarget.Rendering -= Tick;
        }
    }
    void Animate()
    {
        if (_animating)
            return;
        _animating = true;
        _last = Environment.TickCount64;
        CompositionTarget.Rendering += Tick;
    }

    void Tick(object? s, object e)
    {
        var now = Environment.TickCount64;
        var k = 1 - Math.Exp(-Math.Clamp(now - _last, 1, 50) / 45.0);
        _last = now;
        _z *= Math.Pow(_tz / _z, k);
        _o += (_to - _o) * (float)k;
        _a += (_ta - _a) * k;
        if (Math.Abs(_tz / _z - 1) < 0.001 && (_to - _o).Length() < 0.3 && Math.Abs(_ta - _a) < 0.1)
        {
            Snap();
            return;
        }
        _c.Invalidate();
    }

    void OnDraw(CanvasControl s, CanvasDrawEventArgs e)
    {
        if (_bmp == null)
            return;
        try
        {
            var b = _bmp.SizeInPixels;
            var centre = new Vector2((float)ActualWidth / 2, (float)ActualHeight / 2) + _o;
            if (!_animating)
            {
                // Pixel-exact position at 100 %, otherwise the picture is slightly blurred.
                double r = Raster, w = ViewW * _z, h = ViewH * _z;
                centre = new((float)(Math.Round((centre.X - w / 2) * r) / r + w / 2), (float)(Math.Round((centre.Y - h / 2) * r) / r + h / 2));
            }
            var place = Matrix3x2.CreateScale((float)(_z * _iw / b.Width), (float)(_z * _ih / b.Height))
                * Matrix3x2.CreateRotation((float)(_a * Math.PI / 180)) * Matrix3x2.CreateTranslation(centre);
            MonitorColours.Draw(e.DrawingSession, _bmp, place, new(0, 0, ActualWidth, ActualHeight),
                _animating ? CanvasImageInterpolation.MultiSampleLinear : CanvasImageInterpolation.HighQualityCubic, _colours?.Profile);
            _drawn.TrySetResult();
        }
        catch (Exception x) when (x is ObjectDisposedException || _c.Device.IsDeviceLost(x.HResult)) { _bmp = null; }
    }
}
