using System.Collections.Concurrent;

namespace SjolystInnovation.AppKit.Storage.Images;

/// <summary>
/// A few long-lived threads that run every decode and encode. Native allocators such as glibc keep freed
/// memory per thread, so work that always runs on the same threads takes again what it freed before,
/// instead of growing the process on each new thread pool thread.
/// </summary>
internal sealed class RenderThreads : IDisposable
{
    private readonly BlockingCollection<Action> _work = [];
    private readonly List<Thread> _threads = [];

    /// <param name="count">The number of threads, as many as decodes may run at once.</param>
    public RenderThreads(int count)
    {
        for (var i = 0; i < count; i++)
        {
            var thread = new Thread(Run) { IsBackground = true, Name = "AppKit image render" };
            _threads.Add(thread);
            thread.Start();
        }
    }

    /// <summary>Runs <paramref name="work"/> on one of the threads, with the caller's logging scopes and trace.</summary>
    public Task<T> RunAsync<T>(Func<T> work)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var context = ExecutionContext.Capture();
        _work.Add(() =>
        {
            void Invoke()
            {
                try
                {
                    result.SetResult(work());
                }
                catch (OperationCanceledException ex)
                {
                    result.SetCanceled(ex.CancellationToken);
                }
#pragma warning disable CA1031 // The caller gets the exception from the task.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    result.SetException(ex);
                }
            }
            if (context is null)
                Invoke();
            else
                ExecutionContext.Run(context, _ => Invoke(), null);
        });
        return result.Task;
    }

    private void Run()
    {
        foreach (var work in _work.GetConsumingEnumerable())
            work();
    }

    /// <summary>Lets the renders that run finish, for up to ten seconds, and stops the threads.</summary>
    public void Dispose()
    {
        _work.CompleteAdding();
        var stopped = true;
        foreach (var thread in _threads)
            stopped &= thread.Join(TimeSpan.FromSeconds(10));
        if (stopped)
            _work.Dispose();
    }
}
