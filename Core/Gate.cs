namespace Safelight.Core;

/// <summary>Holds back work with thousands of files, like reading their dates, while its page is not on the screen: then the disk is not touched for it.
/// Nothing is blocked meanwhile, the threads are free for the picture that is on the screen.</summary>
public sealed class Gate
{
    volatile TaskCompletionSource _open = new();

    public Gate() => _open.SetResult();

    public bool Open
    {
        set
        {
            if (value)
                _open.TrySetResult();
            else if (_open.Task.IsCompleted)
                _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    /// <summary>To be awaited before each file.</summary>
    public Task Wait(CancellationToken ct) => _open.Task.WaitAsync(ct);
}
