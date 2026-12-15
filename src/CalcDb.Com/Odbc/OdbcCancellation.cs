using static CalcDb.Com.Odbc.OdbcAbiConstants;

namespace CalcDb.Com.Odbc;

/// <summary>
/// Controllable execution checkpoints for deterministic <c>T-PLAT-63</c> / Figure F-181 race testing
/// (<c>W-L6/mutation-transaction-cancel</c>, <c>p2bs</c>). Always <see langword="null"/> on production paths.
/// </summary>
internal enum OdbcExecutionStage : byte
{
    /// <summary>Entered active execution with <see cref="OdbcOperationCancellationOwner"/> published, before work starts.</summary>
    BeforeExecute = 1,

    /// <summary>Observed cancel request and entered <see cref="OdbcStatementState.SuspendedUnresolved"/> retirement.</summary>
    DuringRetiring = 2,

    /// <summary>Native execution already succeeded/committed, immediately before final settlement check (F-181 race window).</summary>
    AfterCommitBeforeSettle = 3,
}

/// <summary>Atomic lifecycle state of an active <see cref="OdbcOperationCancellationOwner"/>.</summary>
internal enum OdbcOperationState : int
{
    Running = 0,
    CancelRequested = 1,
    Retiring = 2,
    SettledCompleted = 3,
    SettledCanceled = 4,
    SettledFailed = 5,
}

/// <summary>
/// Distinct disposition of a <c>SQLCancel</c> / <c>SQLCancelHandle</c> request, kept strictly separate from
/// the executing operation's terminal outcome (II-14 §35 Figure F-181; <c>T-PLAT-63</c>, <c>ODBC-CANCEL</c>).
/// </summary>
internal enum OdbcCancelDisposition : byte
{
    NoActiveOperation = 1,
    CanceledNeedData = 2,
    ClosedOpenCursor = 3,
    SignaledInFlightOperation = 4,
    ArrivedDuringRetirement = 5,
    ArrivedAfterOperationSettled = 6,
}

/// <summary>Immutable receipt recorded by <c>SQLCancel</c> / <c>SQLCancelHandle</c>.</summary>
internal sealed record OdbcCancelReceipt(
    short HandleType,
    nint TargetHandle,
    short CancelReturnCode,
    OdbcCancelDisposition Disposition,
    OdbcOperationState ObservedOperationState,
    bool ClearedTargetDiagnostics);

/// <summary>
/// Per-operation lock-free cross-thread cancellation owner (II-14 §35 Figure F-181; <c>W-L6/mutation-transaction-cancel</c>,
/// <c>p2bs</c>; <c>T-PLAT-63</c>, <c>ODBC-CANCEL</c>).
/// <para>
/// A second-thread <c>SQLCancel</c> or <c>SQLCancelHandle</c> entry atomically claims a cancellation request via
/// <see cref="Interlocked"/> without acquiring any statement execution lock and without clobbering the executing
/// thread's diagnostic area. A lightweight reference counter guarantees <see cref="CancellationTokenSource.Dispose()"/>
/// never races a concurrent <see cref="TryRequestCancel"/> call.
/// </para>
/// </summary>
internal sealed class OdbcOperationCancellationOwner : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private int _state = (int)OdbcOperationState.Running;
    private int _cancelClaimed;
    private int _cancelRacedWithCompletion;

    // Bit 31 (DisposingFlag) signals disposal started; low bits count active concurrent TryRequestCancel callers.
    private const int DisposingFlag = unchecked((int)0x8000_0000);
    private int _ctsRefCount;

    public OdbcOperationCancellationOwner(nint targetHandle, short handleType, long incarnation)
    {
        TargetHandle = targetHandle;
        HandleType = handleType;
        Incarnation = incarnation;
    }

    public nint TargetHandle { get; }
    public short HandleType { get; }
    public long Incarnation { get; }

    public CancellationToken Token => _cts.Token;

    public OdbcOperationState State => (OdbcOperationState)Volatile.Read(ref _state);

    public bool CancelClaimed => Volatile.Read(ref _cancelClaimed) != 0;

    public bool IsCancelRequested =>
        State is OdbcOperationState.CancelRequested or OdbcOperationState.Retiring or OdbcOperationState.SettledCanceled;

    /// <summary>True when <c>SQLCancel</c> succeeded on another thread while the original operation also settled as completed (F-181 row 3).</summary>
    public bool CancelRacedWithCompletion => Volatile.Read(ref _cancelRacedWithCompletion) != 0;

    /// <summary>
    /// Lock-free second-thread cancel entry point. Never blocks on the statement's execution lock and never touches
    /// the target handle's diagnostics.
    /// </summary>
    public OdbcCancelDisposition TryRequestCancel(out OdbcOperationState observedState)
    {
        Interlocked.Exchange(ref _cancelClaimed, 1);

        while (true)
        {
            int cur = Volatile.Read(ref _state);
            OdbcOperationState st = (OdbcOperationState)cur;
            switch (st)
            {
                case OdbcOperationState.Running:
                    if (Interlocked.CompareExchange(ref _state, (int)OdbcOperationState.CancelRequested, cur) == cur)
                    {
                        SignalCtsSafely();
                        observedState = OdbcOperationState.CancelRequested;
                        return OdbcCancelDisposition.SignaledInFlightOperation;
                    }
                    continue;

                case OdbcOperationState.CancelRequested:
                    SignalCtsSafely();
                    observedState = OdbcOperationState.CancelRequested;
                    return OdbcCancelDisposition.SignaledInFlightOperation;

                case OdbcOperationState.Retiring:
                    observedState = OdbcOperationState.Retiring;
                    return OdbcCancelDisposition.ArrivedDuringRetirement;

                case OdbcOperationState.SettledCompleted:
                    Interlocked.Exchange(ref _cancelRacedWithCompletion, 1);
                    observedState = OdbcOperationState.SettledCompleted;
                    return OdbcCancelDisposition.ArrivedAfterOperationSettled;

                case OdbcOperationState.SettledCanceled:
                case OdbcOperationState.SettledFailed:
                    observedState = st;
                    return OdbcCancelDisposition.ArrivedAfterOperationSettled;

                default:
                    observedState = st;
                    return OdbcCancelDisposition.ArrivedAfterOperationSettled;
            }
        }
    }

    /// <summary>Transitions <c>CancelRequested -> Retiring</c> when the executing thread begins aborting/retiring work.</summary>
    public bool TryBeginRetiringForCancel()
    {
        int prev = Interlocked.CompareExchange(
            ref _state,
            (int)OdbcOperationState.Retiring,
            (int)OdbcOperationState.CancelRequested);
        return prev == (int)OdbcOperationState.CancelRequested;
    }

    /// <summary>
    /// Atomically settles an operation whose work has already succeeded/committed.
    /// If a cancel request arrived concurrently after the commit point, records the genuine F-181 race
    /// (<see cref="CancelRacedWithCompletion"/>) without lying about or rolling back the already-committed effect.
    /// </summary>
    public void SettleCompleted()
    {
        while (true)
        {
            int cur = Volatile.Read(ref _state);
            if (cur is (int)OdbcOperationState.Running or (int)OdbcOperationState.CancelRequested)
            {
                if (Interlocked.CompareExchange(ref _state, (int)OdbcOperationState.SettledCompleted, cur) == cur)
                {
                    if (cur == (int)OdbcOperationState.CancelRequested || CancelClaimed)
                    {
                        Interlocked.Exchange(ref _cancelRacedWithCompletion, 1);
                    }
                    return;
                }
                continue;
            }
            return;
        }
    }

    /// <summary>Marks the operation terminally settled as canceled (<c>HY008</c>).</summary>
    public void SettleCanceled() => Interlocked.Exchange(ref _state, (int)OdbcOperationState.SettledCanceled);

    /// <summary>Marks the operation terminally settled as failed (non-cancel error).</summary>
    public void SettleFailed() => Interlocked.Exchange(ref _state, (int)OdbcOperationState.SettledFailed);

    private void SignalCtsSafely()
    {
        // Acquire a non-disposing reference to _cts so Dispose() cannot run concurrently with _cts.Cancel().
        while (true)
        {
            int current = Volatile.Read(ref _ctsRefCount);
            if ((current & DisposingFlag) != 0)
            {
                return;
            }
            if (Interlocked.CompareExchange(ref _ctsRefCount, current + 1, current) == current)
            {
                break;
            }
        }

        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Defensive: cannot happen under _ctsRefCount protocol, kept for ABI safety.
        }
        finally
        {
            Interlocked.Decrement(ref _ctsRefCount);
        }
    }

    public void Dispose()
    {
        // Atomically set DisposingFlag; if already set, do nothing.
        while (true)
        {
            int current = Volatile.Read(ref _ctsRefCount);
            if ((current & DisposingFlag) != 0)
            {
                return;
            }
            if (Interlocked.CompareExchange(ref _ctsRefCount, current | DisposingFlag, current) == current)
            {
                break;
            }
        }

        // Wait briefly for any in-flight SignalCtsSafely() caller to exit before disposing _cts.
        SpinWait spinner = default;
        while ((Volatile.Read(ref _ctsRefCount) & ~DisposingFlag) != 0)
        {
            spinner.SpinOnce();
        }

        _cts.Dispose();
    }
}

/// <summary>
/// <c>SQLCancel</c> and <c>SQLCancelHandle</c> implementations (II-14 §35 Figure F-181; <c>T-PLAT-63</c>, <c>ODBC-CANCEL</c>).
/// </summary>
internal static class OdbcCancellationManager
{
    public static short CancelStatement(OdbcStatementHandle stmt)
    {
        // 1. Lock-free check for an in-flight execution on another thread: NEVER clear stmt.Diagnostics
        // while another thread is actively executing or posting HY008 (II-14 §35; ODBC-DIAG)!
        OdbcOperationCancellationOwner? activeOp = stmt.ActiveOperation;
        if (activeOp is not null)
        {
            OdbcCancelDisposition disp = activeOp.TryRequestCancel(out OdbcOperationState observed);
            stmt.LastCancelReceipt = new OdbcCancelReceipt(
                SQL_HANDLE_STMT,
                stmt.HandleValue,
                SQL_SUCCESS,
                disp,
                observed,
                ClearedTargetDiagnostics: false);
            return SQL_SUCCESS;
        }

        // 2. No concurrent execution active on stmt: safe to clear diagnostics and process synchronous cancel.
        stmt.Diagnostics.Clear();
        stmt.LastRefusalReason = null;

        if (stmt.State == OdbcStatementState.SuspendedUnresolved)
        {
            stmt.LastCancelReceipt = new OdbcCancelReceipt(
                SQL_HANDLE_STMT,
                stmt.HandleValue,
                SQL_ERROR,
                OdbcCancelDisposition.ArrivedDuringRetirement,
                OdbcOperationState.Retiring,
                ClearedTargetDiagnostics: true);
            return stmt.Diagnostics.PostError(
                "HY010",
                0,
                "Function sequence error: statement has an unresolved operation still retiring.");
        }

        if (stmt.State == OdbcStatementState.NeedData)
        {
            // F-180 / F-181: retire DAE staging buffers cleanly without executing partial input; preserve prepared plan!
            stmt.ActiveDae?.Retire();
            stmt.ActiveDae = null;
            stmt.CloseToPostExecutionState();
            stmt.LastCancelReceipt = new OdbcCancelReceipt(
                SQL_HANDLE_STMT,
                stmt.HandleValue,
                SQL_SUCCESS,
                OdbcCancelDisposition.CanceledNeedData,
                OdbcOperationState.SettledCanceled,
                ClearedTargetDiagnostics: true);
            return SQL_SUCCESS;
        }

        if (stmt.State == OdbcStatementState.CursorOpen)
        {
            // ODBC 3.8: SQLCancel on an open cursor acts like SQLCloseCursor (preserving prepared plan).
            stmt.CloseCursor(requireOpenCursor: false);
            stmt.LastCancelReceipt = new OdbcCancelReceipt(
                SQL_HANDLE_STMT,
                stmt.HandleValue,
                SQL_SUCCESS,
                OdbcCancelDisposition.ClosedOpenCursor,
                OdbcOperationState.SettledCompleted,
                ClearedTargetDiagnostics: true);
            return SQL_SUCCESS;
        }

        // Idle statement (Allocated, Prepared, Executed): SQLCancel succeeds as a no-op per ODBC 3.8.
        stmt.LastCancelReceipt = new OdbcCancelReceipt(
            SQL_HANDLE_STMT,
            stmt.HandleValue,
            SQL_SUCCESS,
            OdbcCancelDisposition.NoActiveOperation,
            OdbcOperationState.SettledCompleted,
            ClearedTargetDiagnostics: true);
        return SQL_SUCCESS;
    }

    public static short CancelHandle(OdbcHandleTable handles, short handleType, nint inputHandle)
    {
        if (handleType == SQL_HANDLE_STMT)
        {
            if (!handles.TryGet(SQL_HANDLE_STMT, inputHandle, out OdbcStatementHandle? stmt) || stmt is null)
            {
                return SQL_INVALID_HANDLE;
            }
            return CancelStatement(stmt);
        }

        if (handleType == SQL_HANDLE_DBC)
        {
            if (!handles.TryGet(SQL_HANDLE_DBC, inputHandle, out OdbcConnectionHandle? dbc) || dbc is null)
            {
                return SQL_INVALID_HANDLE;
            }
            return CancelConnection(dbc);
        }

        return SQL_INVALID_HANDLE;
    }

    private static short CancelConnection(OdbcConnectionHandle dbc)
    {
        // Lock-free check for an in-flight connection operation (e.g., SQLEndTran) first.
        OdbcOperationCancellationOwner? connOp = dbc.ActiveConnectionOperation;
        if (connOp is not null)
        {
            OdbcCancelDisposition disp = connOp.TryRequestCancel(out OdbcOperationState observed);
            dbc.LastCancelReceipt = new OdbcCancelReceipt(
                SQL_HANDLE_DBC,
                dbc.HandleValue,
                SQL_SUCCESS,
                disp,
                observed,
                ClearedTargetDiagnostics: false);
            return SQL_SUCCESS;
        }

        // Check if any child statement has an active in-flight operation; signal it lock-free without clobbering its diagnostics.
        OdbcStatementHandle[] stmts = dbc.GetStatementsSnapshot();
        bool signaledAny = false;
        OdbcCancelDisposition lastDisp = OdbcCancelDisposition.NoActiveOperation;
        OdbcOperationState lastState = OdbcOperationState.SettledCompleted;
        foreach (OdbcStatementHandle stmt in stmts)
        {
            if (stmt.ActiveOperation is { } stmtOp)
            {
                lastDisp = stmtOp.TryRequestCancel(out lastState);
                signaledAny = true;
            }
        }

        if (signaledAny)
        {
            dbc.LastCancelReceipt = new OdbcCancelReceipt(
                SQL_HANDLE_DBC,
                dbc.HandleValue,
                SQL_SUCCESS,
                lastDisp,
                lastState,
                ClearedTargetDiagnostics: false);
            return SQL_SUCCESS;
        }

        // Idle connection: clear DBC diagnostics and return SQL_SUCCESS per ODBC 3.8 SQLCancelHandle.
        dbc.Diagnostics.Clear();
        dbc.LastRefusalReason = null;
        dbc.LastCancelReceipt = new OdbcCancelReceipt(
            SQL_HANDLE_DBC,
            dbc.HandleValue,
            SQL_SUCCESS,
            OdbcCancelDisposition.NoActiveOperation,
            OdbcOperationState.SettledCompleted,
            ClearedTargetDiagnostics: true);
        return SQL_SUCCESS;
    }
}
