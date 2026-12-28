using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Windows.Foundation;

namespace Safelight.Views;

/// <summary>Counts quick clicks of the mouse at one place. The system itself reports only double clicks, and only those of a very steady hand.</summary>
sealed class Clicks
{
    const double Near = 8;
    static readonly long Quick = new Windows.UI.ViewManagement.UISettings().DoubleClickTime;

    readonly DispatcherTimer? _third;
    int _now, _done;   // which click in a row it is, and how many are finished
    long _down;
    Point _place;
    object? _target;

    /// <summary>What was clicked.</summary>
    public object? Target => _target;
    public event Action? One, Two, Three;

    /// <param name="three">Three clicks mean something too. Then the answer to two of them waits a moment for the third one.</param>
    public Clicks(bool three)
    {
        if (!three)
            return;
        _third = new()
        {
            Interval = TimeSpan.FromMilliseconds(280)
        };
        _third.Tick += (_, _) =>
        {
            Stop();
            Two?.Invoke();
        };
    }

    /// <summary>The left button goes down.</summary>
    /// <param name="target">What is clicked. Clicks on different things do not belong together.</param>
    /// <returns>Which click in a row it is.</returns>
    public int Down(PointerPoint p, object? target = null)
    {
        var now = Environment.TickCount64;
        _now = _done < (_third == null ? 2 : 3) && now - _down < Quick && IsNear(p) && target == _target ? _done + 1 : 1;
        (_done, _down, _place, _target) = (0, now, p.Position, target);
        _third?.Stop();
        return _now;
    }

    /// <summary>The button goes up. It was no click if it was held down longer or the mouse has moved.</summary>
    public void Up(PointerPoint p)
    {
        if (_now == 0 || Environment.TickCount64 - _down > Quick || !IsNear(p))
        {
            _now = 0;
            return;
        }
        (_done, _now) = (_now, 0);
        if (_done == 1)
            One?.Invoke();
        else if (_done == 3)
            Three?.Invoke();
        else if (_third != null)
            _third.Start();
        else
            Two?.Invoke();
    }

    public void Stop()
    {
        _third?.Stop();
        _now = _done = 0;
    }

    bool IsNear(PointerPoint p) => Math.Abs(p.Position.X - _place.X) < Near && Math.Abs(p.Position.Y - _place.Y) < Near;
}
