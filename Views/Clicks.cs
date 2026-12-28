using Microsoft.UI.Xaml;

namespace Safelight.Views;

/// <summary>Tells two quick clicks of the mouse from three: the answer to two of them waits a moment for the third one.</summary>
sealed class Clicks
{
    readonly DispatcherTimer _wait = new() { Interval = TimeSpan.FromMilliseconds(280) };
    long _three = -1000;

    public event Action? Two, Three;

    public Clicks() => _wait.Tick += (_, _) => { _wait.Stop(); Two?.Invoke(); };

    /// <summary>The second click.</summary>
    public void Double() { if (Environment.TickCount64 - _three > 600) { _wait.Stop(); _wait.Start(); } }

    /// <summary>The button goes down.</summary>
    /// <returns>It was the third click, and that is all it was for.</returns>
    public bool Down()
    {
        if (!_wait.IsEnabled)
            return false;
        _wait.Stop();
        _three = Environment.TickCount64;
        Three?.Invoke();
        return true;
    }

    public void Stop() => _wait.Stop();
}
