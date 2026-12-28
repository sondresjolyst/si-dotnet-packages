namespace SjolystInnovation.AppKit.Storage.Images;

/// <summary>
/// Lets decodes run while the sum of their estimated memory stays within a total, and their number within
/// a count. Waiters are served in the order they came, so a large decode is not passed over for ever by
/// smaller ones.
/// </summary>
/// <param name="totalBytes">The most estimated bytes of all running decodes together.</param>
/// <param name="maxDecodes">The most decodes that run at once.</param>
internal sealed class DecodeBudget(long totalBytes, int maxDecodes)
{
    private readonly Lock _lock = new();
    private readonly LinkedList<Waiter> _queue = [];
    private long _bytes;
    private int _decodes;

    /// <summary>The number of decodes waiting for room.</summary>
    public int Waiting
    {
        get
        {
            lock (_lock)
                return _queue.Count;
        }
    }

    /// <summary>The estimated bytes of the running decodes.</summary>
    public long Bytes
    {
        get
        {
            lock (_lock)
                return _bytes;
        }
    }

    /// <summary>
    /// Waits until a decode of <paramref name="bytes"/> fits, then holds its room until the result is
    /// disposed. A decode larger than the total waits until no other decode runs.
    /// </summary>
    /// <param name="bytes">The estimated bytes of the decode.</param>
    /// <param name="cancellationToken">A token that stops the wait.</param>
    public async Task<IDisposable> WaitAsync(long bytes, CancellationToken cancellationToken)
    {
        bytes = Math.Clamp(bytes, 0, totalBytes);
        Waiter waiter;
        lock (_lock)
        {
            if (_queue.Count == 0 && Fits(bytes))
                return Take(bytes);
            waiter = new Waiter(bytes);
            waiter.Node = _queue.AddLast(waiter);
        }
        await using (cancellationToken.Register(() => Cancel(waiter, cancellationToken)))
            await waiter.Granted.Task;
        return new Room(this, bytes);
    }

    private bool Fits(long bytes) => _decodes < maxDecodes && _bytes + bytes <= totalBytes;

    private Room Take(long bytes)
    {
        _bytes += bytes;
        _decodes++;
        return new Room(this, bytes);
    }

    private void Cancel(Waiter waiter, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            // A waiter that was let in keeps its room. Its caller disposes it.
            if (waiter.Node?.List is null)
                return;
            _queue.Remove(waiter.Node);
            waiter.Granted.TrySetCanceled(cancellationToken);
            // The first waiter may have held back the ones behind it.
            Admit();
        }
    }

    private void Release(long bytes)
    {
        lock (_lock)
        {
            _bytes -= bytes;
            _decodes--;
            Admit();
        }
    }

    private void Admit()
    {
        while (_queue.First is { } first && Fits(first.Value.Bytes))
        {
            _queue.RemoveFirst();
            _bytes += first.Value.Bytes;
            _decodes++;
            first.Value.Granted.TrySetResult();
        }
    }

    private sealed class Waiter(long bytes)
    {
        public long Bytes { get; } = bytes;

        public LinkedListNode<Waiter>? Node { get; set; }

        public TaskCompletionSource Granted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Room(DecodeBudget budget, long bytes) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                budget.Release(bytes);
        }
    }
}
