namespace Safelight.Core;

/// <summary>Memory shared by several threads. Who asks for too much waits for the others; who asks for more than there is works alone.</summary>
public sealed class Room(long size)
{
    readonly object _lock = new();
    long _used;

    public void Take(long n)
    {
        lock (_lock)
        {
            while (_used > 0 && _used + n > size)
                Monitor.Wait(_lock);
            _used += n;
        }
    }

    public void Free(long n)
    {
        lock (_lock)
        {
            _used -= n;
            Monitor.PulseAll(_lock);
        }
    }
}
