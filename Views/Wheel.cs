using System.Runtime.InteropServices;
using Microsoft.UI.Input;

namespace Safelight.Views;

/// <summary>Scrolls a list with the wheel at once and stops at once, as Explorer does. The stock controls glide for a while after every click of the wheel.</summary>
sealed class Wheel(Func<double> place, Func<double> end, Action<double> go)
{
    [DllImport("user32.dll")] static extern bool SystemParametersInfoW(uint action, uint size, out int value, uint flags);
    double _to;
    long _when;

    /// <param name="page">The visible height.</param>
    /// <param name="line">The height of one of the lines that Windows counts for a click of the wheel, usually three.</param>
    public bool Turn(PointerPoint p, double page, double line)
    {
        if (p.Properties.IsHorizontalMouseWheel || p.Properties.MouseWheelDelta == 0)
            return false;
        if (!SystemParametersInfoW(0x68, 0, out var lines, 0))
            lines = 3;
        var step = lines < 0 ? page : Math.Min(page, lines * line);
        // The list tells its new place only in the next frame, and a fast wheel does not wait for it
        var now = Environment.TickCount64;
        var from = now - _when < 150 ? _to : place();
        _to = Math.Clamp(from - p.Properties.MouseWheelDelta / 120.0 * step, 0, Math.Max(0, end()));
        _when = now;
        go(_to);
        return true;
    }
}
