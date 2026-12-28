namespace Safelight.Core;

/// <param name="Stop">Nobody waits for the answer any more. It also tells the one who asked.</param>
sealed record ThumbJob(MediaItem Item, long Key, bool Large, TaskCompletionSource<Thumb?> Answer, CancellationToken Stop)
{
    /// <summary>Not in sight yet: after everything else.</summary>
    public bool Ahead { get; set; }
}

/// <summary>The latest one that was asked for is the first to be done.</summary>
sealed class ThumbQueue
{
    readonly LinkedList<ThumbJob> _jobs = [];
    readonly Dictionary<CancellationToken, LinkedListNode<ThumbJob>> _nodes = [];
    readonly SemaphoreSlim _count = new(0);

    public void Push(ThumbJob job)
    {
        lock (_jobs)
            Add(_nodes[job.Stop] = new(job));
        _count.Release();
    }

    /// <summary>Waits until there is one.</summary>
    public ThumbJob Pop()
    {
        _count.Wait();
        lock (_jobs)
        {
            var node = _jobs.First!;
            var job = node.Value;
            _jobs.RemoveFirst();
            if (_nodes.TryGetValue(job.Stop, out var last) && last == node)
                _nodes.Remove(job.Stop);
            return job;
        }
    }

    /// <summary>What was asked for has come into sight, or has gone out of it.</summary>
    public void Move(CancellationToken who, bool ahead)
    {
        lock (_jobs)
        {
            if (!_nodes.TryGetValue(who, out var node))
                return;
            _jobs.Remove(node);
            node.Value.Ahead = ahead;
            Add(node);
        }
    }

    void Add(LinkedListNode<ThumbJob> node)
    {
        if (node.Value.Ahead)
            _jobs.AddLast(node);
        else
            _jobs.AddFirst(node);
    }
}
