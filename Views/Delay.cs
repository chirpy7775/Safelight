using Microsoft.UI.Xaml;

namespace Safelight.Views;

/// <summary>Does something once, when it was not asked for again for some time.</summary>
sealed class Delay
{
    readonly DispatcherTimer _timer = new();

    public Delay(int milliseconds, Action what)
    {
        _timer.Interval = TimeSpan.FromMilliseconds(milliseconds);
        _timer.Tick += (_, _) =>
        {
            _timer.Stop();
            what();
        };
    }

    public bool Waiting => _timer.IsEnabled;

    public void Start()
    {
        _timer.Stop();
        _timer.Start();
    }

    public void Stop() => _timer.Stop();
}
