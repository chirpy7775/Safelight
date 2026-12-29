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
    readonly CanvasControl _canvas = new() { ClearColor = Microsoft.UI.Colors.Transparent, UseSharedDevice = true };
    CanvasBitmap? _picture;
    double _width, _height;                 // full picture size in pixels
    double _zoom = 1, _zoomTo = 1;          // current and target zoom: DIPs per picture pixel
    Vector2 _offset, _offsetTo;                 // offset of the picture centre from the view centre
    double _angle, _angleTo;                  // rotation, degrees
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
                _colours.Changed -= _canvas.Invalidate;
            _colours = value;
            if (value == null)
                return;
            value.Changed += _canvas.Invalidate;
            if (value.Profile != null)
                _canvas.Invalidate();
        }
    }

    public ZoomCanvas()
    {
        Content = _canvas;
        IsTabStop = false;
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        _canvas.Draw += OnDraw;
        _canvas.CreateResources += (_, e) =>
        {
            if (e.Reason == Microsoft.Graphics.Canvas.UI.CanvasCreateResourcesReason.NewDevice)
            {
                _picture = null;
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
        _hold = new(180, Hold);
        _another = new(280, _clicks.Stop);
        Unloaded += (_, _) =>
        {
            StopAnimation();
            _hold.Stop();
            _another.Stop();
            _clicks.Stop();
        };
    }

    double Raster => XamlRoot?.RasterizationScale ?? 1;
    bool Sideways => ((int)Math.Round(_angleTo / 90) & 1) != 0;
    double ViewW => Sideways ? _height : _width;
    double ViewH => Sideways ? _width : _height;
    double FitZoom => _width == 0 || ActualWidth == 0 ? 1 : Math.Min(1 / Raster, Math.Min(ActualWidth / ViewW, ActualHeight / ViewH));
    double MinZoom => Math.Min(FitZoom, 0.1 / Raster);
    double MaxZoom => Math.Max(16 / Raster, FitZoom * 4);

    public bool HasImage => _picture != null;
    public CanvasBitmap? Image => _picture;
    public bool IsFit => _fit;
    /// <summary>1 means one picture pixel per screen pixel.</summary>
    public double Zoom => _zoomTo * Raster;
    /// <summary>The left button is held down and magnifies the picture.</summary>
    public bool Held { get; private set; }
    /// <summary>One to one. A picture that is shown so anyway is doubled.</summary>
    double Closer => FitZoom * Raster > 0.95 ? 2 : 1;

    /// <param name="keepView">The same picture in better quality: do not reset zoom.</param>
    public void SetImage(CanvasBitmap? bmp, int fullW, int fullH, bool keepView = false)
    {
        if (bmp == null)
            LetGo();
        _picture = bmp;
        if (!keepView || fullW != (int)_width || fullH != (int)_height)
        {
            _width = fullW;
            _height = fullH;
            if (!keepView)
                _angle = _angleTo = 0;
            _before = null;
            // The same place at the same size: two shots can be compared
            if (Held)
                Magnify(_size);
            else if (_closer && bmp != null)
                Stay();
            else
                Fit(false);
        }
        _canvas.Invalidate();
    }

    public void SetPixels(byte[] px)
    {
        if (_picture != null)
        {
            _picture.SetPixelBytes(px);
            _canvas.Invalidate();
        }
    }

    public void Fit(bool animate = true)
    {
        _fit = true;
        _closer = false;
        _zoomTo = FitZoom;
        _offsetTo = default;
        if (animate)
            Animate();
        else
            Snap();
        ZoomChanged?.Invoke();
    }

    public void ZoomTo(double zoom, Point? at = null, bool animate = true)
    {
        var z = Math.Clamp(zoom / Raster, MinZoom, MaxZoom);
        var p = at is { } q ? new Vector2((float)(q.X - ActualWidth / 2), (float)(q.Y - ActualHeight / 2)) : default;
        _offsetTo = p - (p - _offsetTo) * (float)(z / _zoomTo);
        _zoomTo = z;
        _fit = Math.Abs(z - FitZoom) < 1e-4;
        Clamp();
        if (!Held)
            (_size, _place) = (z * Side, _offsetTo);
        if (animate)
            Animate();
        else
            Snap();
        ZoomChanged?.Invoke();
    }

    public void ZoomBy(double k, Point? at = null)
    {
        double from = _zoomTo, to = _zoomTo * k, fit = FitZoom;
        // Stop at "fit" when passing it, like the stock app.
        if ((from < fit * 0.999 && to > fit) || (from > fit * 1.001 && to < fit))
            to = fit;
        ZoomTo(to * Raster, at);
    }

    public void ToggleFit(Point? at = null, bool animate = true)
    {
        if (_fit)
            ZoomTo(Closer, at, animate);
        else
            Fit(animate);
    }

    // ---- a click: closer at this place, then the mouse moves the picture. The next click shows the whole one again ----

    /// <summary>A click works at once. For a moment after it another one can still make it a double click, later that is a click of its own.</summary>
    readonly Delay _another;
    /// <summary>What was seen before the click. Two and three clicks mean something else, so the second one brings it back.</summary>
    (bool fit, bool closer, double zoom, Vector2 offset, double size, Vector2 place)? _before;
    bool _closer;       // by a click: the pictures that come next are seen in the same way
    Vector2 _place;     // the offset that was chosen. A small picture may not allow it
    Point? _drag;       // where the mouse was when it moved the zoomed picture last

    void Click()
    {
        if (_picture == null)
            return;
        _before = (_fit, _closer, _zoomTo, _offsetTo, _size, _place);
        var closer = _fit;
        ToggleFit(_mouse, false);
        _closer = closer;
        Cursor();
    }

    void TakeBack()
    {
        if (_before is not { } b)
            return;
        _before = null;
        (_fit, _closer, _zoomTo, _offsetTo, _size, _place) = b;
        Snap();
        ZoomChanged?.Invoke();
        Cursor();
    }

    void Stay()
    {
        _zoomTo = Math.Clamp(_size / Side, FitZoom, MaxZoom);
        _fit = Math.Abs(_zoomTo - FitZoom) < 1e-4;
        _offsetTo = _place;
        Clamp();
        Snap();
        ZoomChanged?.Invoke();
    }

    // ---- the magnifier: only while the left button is held down, and without animation ----

    /// <summary>A click is shorter than this: the picture must not jump at every one.</summary>
    readonly Delay _hold;

    // Both stay the same for all pictures that are seen until the button is released or clicked again. So a copy in another size shows the same details
    // in the same size on the screen, and after any other pictures the first one looks as before
    double _size;       // of the magnified picture on the screen: the side of a square as large as it
    double _part = 1;   // of the view that the whole picture takes. A small one does not fill it

    /// <summary>To the edges of the view, also when the picture is small.</summary>
    double FullZoom => _width == 0 || ActualWidth == 0 ? 1 : Math.Min(ActualWidth / ViewW, ActualHeight / ViewH);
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
        var changed = z != _zoomTo;
        _zoomTo = z;
        _fit = false;
        // The place under the mouse is the same as in the whole picture, so every corner can be reached without letting go
        _offsetTo = new Vector2((float)(_mouse.X - ActualWidth / 2), (float)(_mouse.Y - ActualHeight / 2)) * (float)(1 - z / fit);
        Clamp(true);
        Snap();
        if (changed)
            ZoomChanged?.Invoke();
    }

    /// <summary>Only until the button is released: the next time it begins at one to one again.</summary>
    public void MagnifyBy(double k)
    {
        if (Held)
            Magnify(_zoomTo * k * Side);
    }

    void LetGo()
    {
        var waiting = _hold.Waiting || _drag != null;
        _hold.Stop();
        _drag = null;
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
        _another.Stop();
        _mouse = p.Position;
        if (_clicks.Down(p) == 3)
            return;
        if (_picture == null || !CapturePointer(e.Pointer))
            return;
        if (_fit)
            _hold.Start();
        else
            _drag = p.Position;
    }

    protected override void OnPointerReleased(PointerRoutedEventArgs e)
    {
        base.OnPointerReleased(e);
        var held = Held;
        LetGo();
        var click = _clicks.Up(e.GetCurrentPoint(this));
        if (held)
            return;
        if (click == 1)
        {
            Click();
            _another.Start();
        }
        else if (click == 2)
            TakeBack();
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
        _angleTo += cw ? 90 : -90;
        Fit();
    }

    /// <param name="loose">A picture smaller than the view may be anywhere in it, not only in the middle.</param>
    void Clamp(bool loose = false)
    {
        double x = (ViewW * _zoomTo - ActualWidth) / 2, y = (ViewH * _zoomTo - ActualHeight) / 2;
        var mx = (float)(loose ? Math.Abs(x) : Math.Max(0, x));
        var my = (float)(loose ? Math.Abs(y) : Math.Max(0, y));
        _offsetTo = new(Math.Clamp(_offsetTo.X, -mx, mx), Math.Clamp(_offsetTo.Y, -my, my));
    }

    /// <summary>The picture goes exactly as far as the mouse or the finger.</summary>
    void MoveBy(Point d)
    {
        var from = _offsetTo;
        _offsetTo += new Vector2((float)d.X, (float)d.Y);
        Clamp();
        _offset += _offsetTo - from;
        _place = _offsetTo;
        _canvas.Invalidate();
    }

    /// <summary>Fingers. The mouse would go on moving the picture after it is let go.</summary>
    void OnManipulation(object s, ManipulationDeltaRoutedEventArgs e)
    {
        if (Held || e.PointerDeviceType == PointerDeviceType.Mouse)
            return;
        if (e.Delta.Scale != 1)
        {
            ZoomTo(_zoomTo * e.Delta.Scale * Raster, e.Position);
            _zoom = _zoomTo;
            _offset = _offsetTo;
        }
        if (!_fit)
            MoveBy(e.Delta.Translation);
        else if (e.IsInertial)
            e.Complete();
        _canvas.Invalidate();
    }

    protected override void OnPointerMoved(PointerRoutedEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_drag is { } from)
        {
            var p = e.GetCurrentPoint(this);
            if (p.Properties.IsLeftButtonPressed)
            {
                _drag = p.Position;
                MoveBy(new(p.Position.X - from.X, p.Position.Y - from.Y));
            }
            else
                LetGo();   // another button is still down
        }
        else if (Held || _hold.Waiting)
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
            : !_fit && (ViewW * _zoomTo > ActualWidth + 1 || ViewH * _zoomTo > ActualHeight + 1) ? InputSystemCursorShape.SizeAll : InputSystemCursorShape.Arrow;
        // A new one only when it changes, not with every move of the mouse
        if (shape != _shape)
            ProtectedCursor = InputSystemCursor.Create(_shape = shape);
    }

    void Snap()
    {
        _zoom = _zoomTo;
        _offset = _offsetTo;
        _angle = _angleTo;
        StopAnimation();
        _canvas.Invalidate();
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
        _zoom *= Math.Pow(_zoomTo / _zoom, k);
        _offset += (_offsetTo - _offset) * (float)k;
        _angle += (_angleTo - _angle) * k;
        if (Math.Abs(_zoomTo / _zoom - 1) < 0.001 && (_offsetTo - _offset).Length() < 0.3 && Math.Abs(_angleTo - _angle) < 0.1)
        {
            Snap();
            return;
        }
        _canvas.Invalidate();
    }

    void OnDraw(CanvasControl s, CanvasDrawEventArgs e)
    {
        if (_picture == null)
            return;
        try
        {
            var b = _picture.SizeInPixels;
            var centre = new Vector2((float)ActualWidth / 2, (float)ActualHeight / 2) + _offset;
            if (!_animating)
            {
                // Pixel-exact position at 100 %, otherwise the picture is slightly blurred.
                double r = Raster, w = ViewW * _zoom, h = ViewH * _zoom;
                centre = new((float)(Math.Round((centre.X - w / 2) * r) / r + w / 2), (float)(Math.Round((centre.Y - h / 2) * r) / r + h / 2));
            }
            var place = Matrix3x2.CreateScale((float)(_zoom * _width / b.Width), (float)(_zoom * _height / b.Height))
                * Matrix3x2.CreateRotation((float)(_angle * Math.PI / 180)) * Matrix3x2.CreateTranslation(centre);
            MonitorColours.Draw(e.DrawingSession, _picture, place, new(0, 0, ActualWidth, ActualHeight),
                _animating ? CanvasImageInterpolation.MultiSampleLinear : CanvasImageInterpolation.HighQualityCubic, _colours?.Profile);
            _drawn.TrySetResult();
        }
        catch (Exception x) when (x is ObjectDisposedException || _canvas.Device.IsDeviceLost(x.HResult)) { _picture = null; }
    }
}
