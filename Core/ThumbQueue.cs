namespace Safelight.Core;

/// <param name="Stop">Nobody waits for the answer any more.</param>
/// <param name="Ahead">Not in sight yet: after everything else, and only if it has been made before.</param>
sealed record ThumbJob(MediaItem Item, long Key, bool Large, TaskCompletionSource<Thumb?> Answer, CancellationToken Stop, bool Ahead);

/// <summary>The latest one that was asked for is the first to be done.</summary>
sealed class ThumbQueue
{
    readonly LinkedList<ThumbJob> _jobs = [];
    readonly SemaphoreSlim _count = new(0);

    public void Push(ThumbJob job)
    {
        lock (_jobs)
            if (job.Ahead)
                _jobs.AddLast(job);
            else
                _jobs.AddFirst(job);
        _count.Release();
    }

    /// <summary>Waits until there is one.</summary>
    public ThumbJob Pop()
    {
        _count.Wait();
        lock (_jobs)
        {
            var job = _jobs.First!.Value;
            _jobs.RemoveFirst();
            return job;
        }
    }
}
