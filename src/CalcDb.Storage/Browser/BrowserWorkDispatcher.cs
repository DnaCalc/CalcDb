namespace CalcDb.Storage.Browser;

/// <summary>
/// Explicit execution dispatcher for browser storage broker wakes and async continuations (<c>II-14 §§4, 6</c>,
/// <c>W-08</c>). Defaults to deterministic single-thread inline execution (<see cref="InlineBrowserWorkDispatcher"/>)
/// suitable for <c>wasm32</c> where OS thread pools do not exist; multi-threaded hosts may explicitly supply a
/// host-configured dispatcher via <see cref="DelegateBrowserWorkDispatcher"/>.
/// </summary>
public interface IBrowserWorkDispatcher
{
    /// <summary>
    /// <c>true</c> when work executes deterministically on the caller's single thread without spawning background
    /// <see cref="System.Threading.ThreadPool"/> or OS thread work.
    /// </summary>
    bool IsSingleThreaded { get; }

    /// <summary>Dispatches a synchronous broker work item (for example a mailbox wake hint).</summary>
    void Dispatch(Action work);

    /// <summary>
    /// Starts an asynchronous broker continuation (for example OPFS handle acquisition) and returns its tracking task.
    /// Single-thread dispatchers execute up to the first genuinely asynchronous suspension point without spawning threads.
    /// </summary>
    Task DispatchAsync(Func<Task> work);
}

/// <summary>
/// Default single-thread-safe <see cref="IBrowserWorkDispatcher"/> executing synchronous work and async continuation
/// prefixes inline on the calling thread with zero background threads or <c>Task.Run</c> scheduling (<c>II-14 §§4, 6</c>).
/// </summary>
public sealed class InlineBrowserWorkDispatcher : IBrowserWorkDispatcher
{
    public static InlineBrowserWorkDispatcher Instance { get; } = new();

    private InlineBrowserWorkDispatcher()
    {
    }

    public bool IsSingleThreaded => true;

    public void Dispatch(Action work)
    {
        ArgumentNullException.ThrowIfNull(work);
        work();
    }

    public Task DispatchAsync(Func<Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        try
        {
            return work() ?? Task.CompletedTask;
        }
        catch (Exception ex)
        {
            return Task.FromException(ex);
        }
    }
}

/// <summary>
/// Single-thread cooperative microtask/event-loop <see cref="IBrowserWorkDispatcher"/> for <c>wasm32</c> hosts that
/// queue broker wakes and async acquisitions for deterministic pumping via <see cref="TryStepOne"/> or
/// <see cref="DrainPending"/> without spawning OS threads or <c>ThreadPool</c> work items.
/// </summary>
public sealed class CooperativeBrowserWorkDispatcher : IBrowserWorkDispatcher
{
    private readonly Lock _gate = new();
    private readonly Queue<Action> _queue = new();
    private long _executedCount;

    public bool IsSingleThreaded => true;

    public int PendingCount
    {
        get
        {
            lock (_gate)
            {
                return _queue.Count;
            }
        }
    }

    public long ExecutedCount => Volatile.Read(ref _executedCount);

    public void Dispatch(Action work)
    {
        ArgumentNullException.ThrowIfNull(work);
        lock (_gate)
        {
            _queue.Enqueue(work);
        }
    }

    public Task DispatchAsync(Func<Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        TaskCompletionSource tcs = new(TaskCreationOptions.None);
        lock (_gate)
        {
            _queue.Enqueue(() =>
            {
                Task? inner;
                try
                {
                    inner = work();
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                    return;
                }

                if (inner is null)
                {
                    tcs.TrySetResult();
                    return;
                }

                if (inner.IsCompleted)
                {
                    CompleteFromTask(tcs, inner);
                }
                else
                {
                    _ = inner.ContinueWith(
                        static (completed, state) => CompleteFromTask((TaskCompletionSource)state!, completed),
                        tcs,
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
            });
        }
        return tcs.Task;
    }

    /// <summary>Dequeues and executes at most one queued work item on the current thread.</summary>
    public bool TryStepOne()
    {
        Action? next;
        lock (_gate)
        {
            if (!_queue.TryDequeue(out next))
            {
                return false;
            }
        }

        try
        {
            next();
        }
        finally
        {
            Interlocked.Increment(ref _executedCount);
        }
        return true;
    }

    /// <summary>Drains all currently queued work items on the current thread and returns the number executed.</summary>
    public int DrainPending()
    {
        int executed = 0;
        while (TryStepOne())
        {
            executed++;
        }
        return executed;
    }

    private static void CompleteFromTask(TaskCompletionSource tcs, Task completed)
    {
        if (completed.IsCanceled)
        {
            tcs.TrySetCanceled();
        }
        else if (completed.IsFaulted)
        {
            tcs.TrySetException(completed.Exception!.InnerExceptions);
        }
        else
        {
            tcs.TrySetResult();
        }
    }
}

/// <summary>
/// Explicit host-configured <see cref="IBrowserWorkDispatcher"/> allowing multi-threaded hosts or dedicated worker
/// harnesses to plug in their own scheduling delegates without introducing implicit <c>Task.Run</c> inside browser paths.
/// </summary>
public sealed class DelegateBrowserWorkDispatcher : IBrowserWorkDispatcher
{
    private readonly Action<Action> _dispatchSync;
    private readonly Func<Func<Task>, Task> _dispatchAsync;

    public DelegateBrowserWorkDispatcher(
        Action<Action> dispatchSync,
        Func<Func<Task>, Task> dispatchAsync,
        bool isSingleThreaded = false)
    {
        ArgumentNullException.ThrowIfNull(dispatchSync);
        ArgumentNullException.ThrowIfNull(dispatchAsync);
        _dispatchSync = dispatchSync;
        _dispatchAsync = dispatchAsync;
        IsSingleThreaded = isSingleThreaded;
    }

    public bool IsSingleThreaded { get; }

    public void Dispatch(Action work)
    {
        ArgumentNullException.ThrowIfNull(work);
        _dispatchSync(work);
    }

    public Task DispatchAsync(Func<Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        return _dispatchAsync(work);
    }
}
