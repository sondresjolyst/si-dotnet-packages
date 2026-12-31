using Microsoft.Extensions.Hosting;

namespace SjolystInnovation.AppKit.Storage.Images;

/// <summary>
/// Coordinates the renditions that requests write, for images uploaded before renditions existed and for
/// renditions whose files are gone. It keeps one lock per image while a request uses it. It remembers the
/// images that would not decode, and for a few minutes the images whose renditions could not be written
/// again, so neither is decoded again on every request.
/// </summary>
/// <param name="lifetime">The app's lifetime. Writing renditions stops when the app stops.</param>
/// <param name="time">The clock for <see cref="WriteTimeout"/> and <see cref="HealRetryAfter"/>.</param>
internal sealed class VariantBackfill(IHostApplicationLifetime? lifetime = null, TimeProvider? time = null)
{
    /// <summary>The most failed images remembered. The oldest is forgotten first.</summary>
    internal const int MaxRemembered = 1024;

    private readonly Dictionary<string, Gate> _gates = new(StringComparer.Ordinal);
    private readonly HashSet<string> _failed = new(StringComparer.Ordinal);
    private readonly Queue<string> _failedOrder = new();
    private readonly Dictionary<string, long> _healFailed = new(StringComparer.Ordinal);
    private readonly Queue<(string Id, long At)> _healFailedOrder = new();

    /// <summary>How long a failed rewrite of lost renditions waits before the next try.</summary>
    internal static readonly TimeSpan HealRetryAfter = TimeSpan.FromMinutes(5);

    /// <summary>The longest that decoding and writing renditions may take once a decode slot is held.</summary>
    internal TimeSpan WriteTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>The clock for <see cref="WriteTimeout"/> and <see cref="HealRetryAfter"/>.</summary>
    internal TimeProvider Time { get; } = time ?? TimeProvider.System;

    /// <summary>Canceled when the app stops.</summary>
    internal CancellationToken Stopping => lifetime?.ApplicationStopping ?? CancellationToken.None;

    /// <summary>The number of locks held or waited for. The lock for an image goes away when no request uses it.</summary>
    internal int LockCount
    {
        get
        {
            lock (_gates)
                return _gates.Count;
        }
    }

    /// <summary>The number of requests that hold or wait for an image's lock.</summary>
    internal int UsersOf(string imageId)
    {
        lock (_gates)
            return _gates.TryGetValue(imageId, out var gate) ? gate.Users : 0;
    }

    /// <summary>Checks whether an image failed to decode before.</summary>
    public bool HasFailed(string imageId)
    {
        lock (_failed)
            return _failed.Contains(imageId);
    }

    /// <summary>Remembers that an image failed to decode.</summary>
    public void RememberFailure(string imageId)
    {
        lock (_failed)
        {
            if (!_failed.Add(imageId))
                return;
            _failedOrder.Enqueue(imageId);
            if (_failedOrder.Count > MaxRemembered)
                _failed.Remove(_failedOrder.Dequeue());
        }
    }

    /// <summary>Checks whether writing an image's lost renditions again failed within <see cref="HealRetryAfter"/>.</summary>
    public bool HealFailedRecently(string imageId)
    {
        lock (_healFailed)
            return _healFailed.TryGetValue(imageId, out var at) && Time.GetElapsedTime(at) < HealRetryAfter;
    }

    /// <summary>Remembers for <see cref="HealRetryAfter"/> that writing an image's lost renditions again failed.</summary>
    public void RememberHealFailure(string imageId)
    {
        var now = Time.GetTimestamp();
        lock (_healFailed)
        {
            _healFailed[imageId] = now;
            _healFailedOrder.Enqueue((imageId, now));
            // Expired entries go first, then the oldest once more than MaxRemembered are kept.
            while (_healFailedOrder.TryPeek(out var oldest)
                && (Time.GetElapsedTime(oldest.At, now) >= HealRetryAfter || _healFailedOrder.Count > MaxRemembered))
            {
                _healFailedOrder.Dequeue();
                if (_healFailed.TryGetValue(oldest.Id, out var at) && at == oldest.At)
                    _healFailed.Remove(oldest.Id);
            }
        }
    }

    /// <summary>Forgets a failed rewrite once the renditions are written.</summary>
    public void ForgetHealFailure(string imageId)
    {
        lock (_healFailed)
            _healFailed.Remove(imageId);
    }

    /// <summary>Waits for the image's lock. Dispose the result to release it.</summary>
    public async Task<IDisposable> LockAsync(string imageId, CancellationToken cancellationToken)
    {
        Gate gate;
        lock (_gates)
        {
            if (!_gates.TryGetValue(imageId, out gate!))
            {
                gate = new Gate();
                _gates[imageId] = gate;
            }
            gate.Users++;
        }
        try
        {
            await gate.Semaphore.WaitAsync(cancellationToken);
        }
        catch
        {
            Leave(imageId, gate, entered: false);
            throw;
        }
        return new Releaser(this, imageId, gate);
    }

    private void Leave(string imageId, Gate gate, bool entered)
    {
        lock (_gates)
        {
            if (entered)
                gate.Semaphore.Release();
            if (--gate.Users == 0)
            {
                _gates.Remove(imageId);
                gate.Semaphore.Dispose();
            }
        }
    }

    private sealed class Gate
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int Users { get; set; }
    }

    private sealed class Releaser(VariantBackfill owner, string imageId, Gate gate) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                owner.Leave(imageId, gate, entered: true);
        }
    }
}
