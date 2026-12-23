using System.Threading;

namespace CalcDb.Com.Ado;

/// <summary>
/// Test-only deterministic synchronization hook for observing in-flight ADO asynchronous states
/// (<c>adStateConnecting</c>, <c>adStateExecuting</c>, <c>adStateFetching</c>) without racing the ThreadPool
/// under CPU contention. Production code never sets a gate, so <see cref="WaitIfPaused"/> is a single null check.
/// </summary>
internal static class AdoAsyncTestHooks
{
    private static readonly AsyncLocal<ManualResetEventSlim?> PauseGate = new();

    internal static bool IsPaused => PauseGate.Value is { IsSet: false };

    internal static void ReleaseIfPaused() => PauseGate.Value?.Set();

    internal static PauseScope PauseAsyncCompletion()
    {
        var gate = new ManualResetEventSlim(initialState: false);
        ManualResetEventSlim? previous = PauseGate.Value;
        PauseGate.Value = gate;
        return new PauseScope(gate, previous);
    }

    internal static bool WaitIfPaused(CancellationToken ct = default)
    {
        if (PauseGate.Value is not { } gate)
        {
            return false;
        }
        try
        {
            gate.Wait(ct);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        return true;
    }

    internal sealed class PauseScope(ManualResetEventSlim gate, ManualResetEventSlim? previous) : IDisposable
    {
        private bool _released;
        private bool _disposed;

        public void Release()
        {
            if (!_released)
            {
                _released = true;
                gate.Set();
            }
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                Release();
                PauseGate.Value = previous;
            }
        }
    }
}
