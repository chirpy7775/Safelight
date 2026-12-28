using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Display;
using Microsoft.UI.Windowing;
using Windows.Foundation;

namespace Safelight.Core;

/// <summary>
/// The colours of the monitor that a window is on. Windows shows sRGB numbers as they are, so a photo is too vivid on a wide-gamut
/// monitor and slightly wrong on a calibrated one, unless the program converts it to the profile of the monitor.
/// With HDR or automatic colour management Windows does that itself.
/// </summary>
public sealed class MonitorColours : IDisposable
{
    [DllImport("user32.dll")] static extern nint MonitorFromWindow(nint h, uint flags);

    readonly nint _hwnd;
    readonly AppWindow _window;
    readonly DisplayInformation _display;
    nint _monitor;
    byte[]? _icc;
    bool _closed;

    /// <summary>Null when the picture can be drawn as it is.</summary>
    public ColorManagementProfile? Profile { get; private set; }
    public event Action? Changed;

    public MonitorColours(nint hwnd, AppWindow window)
    {
        (_hwnd, _window) = (hwnd, window);
        _display = DisplayInformation.CreateForWindowId(window.Id);
        _display.ColorProfileChanged += OnDisplay;
        _display.AdvancedColorInfoChanged += OnDisplay;
        _window.Changed += OnWindow;
        _ = Update();
    }

    void OnDisplay(DisplayInformation s, object e) => _ = Update();

    void OnWindow(AppWindow s, AppWindowChangedEventArgs e)
    {
        if ((e.DidPositionChange || e.DidSizeChange) && MonitorFromWindow(_hwnd, 2) != _monitor)
            _ = Update();
    }

    async Task Update()
    {
        _monitor = MonitorFromWindow(_hwnd, 2);
        byte[]? icc = null;
        try
        {
            if (_display.GetAdvancedColorInfo().CurrentAdvancedColorKind == DisplayAdvancedColorKind.StandardDynamicRange
                && await _display.GetColorProfileAsync() is { } s)
                using (var r = s.AsStreamForRead())
                {
                    var m = new MemoryStream();
                    await r.CopyToAsync(m);
                    icc = m.ToArray();
                }
        }
        catch (Exception e) { Paths.LogError("monitor profile", e); }
        if (_closed || (icc ?? []).AsSpan().SequenceEqual(_icc))
            return;
        _icc = icc;
        Profile = Make(icc);
        Changed?.Invoke();
    }

    public void Dispose()
    {
        _closed = true;
        _window.Changed -= OnWindow;
        _display.ColorProfileChanged -= OnDisplay;
        _display.AdvancedColorInfoChanged -= OnDisplay;
    }

    /// <summary>Null for sRGB and for what is not a profile of a monitor.</summary>
    public static ColorManagementProfile? Make(byte[]? icc)
    {
        if (icc is not { Length: > 128 } || !icc.AsSpan(16, 4).SequenceEqual("RGB "u8))
            return null;
        if (ColourProfile.Parse(icc, out var ok) == null && ok)
            return null;
        try
        {
            return ColorManagementProfile.CreateCustom(icc);
        }
        catch (Exception e)
        {
            Paths.LogError("monitor profile", e);
            return null;
        }
    }

    /// <summary>Draws a picture in the colours of the monitor. The conversion comes after the scaling: only what is visible is converted.</summary>
    public static void Draw(CanvasDrawingSession to, CanvasBitmap picture, Matrix3x2 place, Rect visible, CanvasImageInterpolation how, ColorManagementProfile? profile)
    {
        var b = picture.SizeInPixels;
        Rect all = new(0, 0, b.Width, b.Height), centred = new(-b.Width / 2.0, -b.Height / 2.0, b.Width, b.Height);
        if (profile == null)
        {
            to.Transform = place;
            to.DrawImage(picture, centred, all, 1, how);
            return;
        }
        using var list = new CanvasCommandList(to);
        using (var s = list.CreateDrawingSession())
        {
            s.Transform = place;
            s.DrawImage(picture, centred, all, 1, how);
        }
        using var colours = new ColorManagementEffect { Source = list, OutputColorProfile = profile };
        to.DrawImage(colours, visible, visible);
    }
}
