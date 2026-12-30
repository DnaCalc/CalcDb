using CalcDb.Sql.Spill;

namespace CalcDb.Sql.Specialization;

/// <summary>
/// Explicit pure effect class admitted on internal workers (II-11 §31, D-PAR-1).
/// Internal workers NEVER invoke providers, default members, foreign AddRef/Release, record-copy code, or semantic mutation.
/// </summary>
public enum PureEffectClass : byte
{
    /// <summary>Not pure / touches host, COM, UDF, or mutation; strictly forbidden on internal workers.</summary>
    None = 0,

    /// <summary>Immutable retained native page/row byte inspection.</summary>
    NativeByteInspection = 1,

    /// <summary>Qualified decode and primitive scalar/filter preparation over immutable retained inputs.</summary>
    QualifiedDecodeAndPrimitive = 2,

    /// <summary>Pure sorting of already-accepted keys under a pure key comparator.</summary>
    SortAcceptedKeys = 3,
}

/// <summary>Lifecycle state of a worker submission receipt (II-09, II-11 §31, T-SQL-78).</summary>
public enum WorkerSubmissionReceiptState : int
{
    Submitting = 0,
    Accepted = 1,
    Rejected = 2,
    Uncertain = 3,
    Ready = 4,
    Discarded = 5,
    Consumed = 6,
}

/// <summary>Immediate transport return value for a worker submission attempt (II-09, II-11 §31).</summary>
public enum WorkerSubmissionOutcome : byte
{
    Accepted = 1,
    Rejected = 2,
    Uncertain = 3,
}

/// <summary>Result of attempting to submit a work item into <see cref="BoundedOrderedWorkerCoordinator{TResult}"/>.</summary>
public enum WorkerSubmitStatus : byte
{
    Submitted = 0,
    RejectedByTransport = 1,
    UncertainTransport = 2,
    WindowFull = 3,
    BudgetExhausted = 4,
    ForbiddenEffectClass = 5,
    ClosedOrStaleGeneration = 6,
}

/// <summary>
/// Explicit cleanup owner recorded on every worker item so old-generation, canceled, or discarded results are always
/// settled through their recorded owner on the appropriate context rather than hidden inside a worker destructor
/// (II-11 §31, D-PAR-1, T-SQL-78, T-SQL-79).
/// </summary>
public sealed class WorkerCleanupOwner
{
    private readonly Action<object?>? _cleanupCallback;
    private int _cleanedCount;
    private int _disposed;

    public WorkerCleanupOwner(
        ulong ownerId,
        long generation,
        long ownedBytes,
        Action<object?>? cleanupCallback = null)
    {
        OwnerId = ownerId;
        Generation = generation;
        OwnedBytes = Math.Max(0, ownedBytes);
        _cleanupCallback = cleanupCallback;
    }

    public ulong OwnerId { get; }
    public long Generation { get; }
    public long OwnedBytes { get; }
    public int CleanedCount => Volatile.Read(ref _cleanedCount);
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    internal void SettlePayload(object? payload)
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            Interlocked.Increment(ref _cleanedCount);
            if (_cleanupCallback is not null)
            {
                _cleanupCallback(payload);
            }
            else if (payload is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
    }
}

/// <summary>
/// Immutable descriptor identifying one bounded pure worker unit (II-11 §31, T-SQL-78).
/// </summary>
public sealed record WorkerWorkItemDescriptor(
    ulong ExecutionId,
    long PlanGeneration,
    int OperatorId,
    long IntervalOrdinal,
    long ContextGeneration,
    long ByteReservation,
    int ResultSlotId,
    PureEffectClass PureEffectClass,
    WorkerCleanupOwner CleanupOwner);

/// <summary>
/// Monotonic atomic submission receipt distinguishing Submitting, Accepted, Rejected, Uncertain, Ready, Discarded,
/// and Consumed states (II-09, II-11 §31, T-SQL-78).
/// Guarantees:
/// - An immediate worker completion (<see cref="WorkerSubmissionReceiptState.Ready"/>) can NEVER be overwritten by a
///   late submission-status update.
/// - Rejected work is NEVER counted as consumed.
/// - Close counts <see cref="WorkerSubmissionReceiptState.Submitting"/> and <see cref="WorkerSubmissionReceiptState.Uncertain"/>
///   as live until settled.
/// </summary>
public sealed class WorkerSubmissionReceipt
{
    private int _state = (int)WorkerSubmissionReceiptState.Submitting;
    private int _lateTransportOutcome;

    public WorkerSubmissionReceipt(WorkerWorkItemDescriptor item)
    {
        ArgumentNullException.ThrowIfNull(item);
        Item = item;
    }

    public WorkerWorkItemDescriptor Item { get; }

    public WorkerSubmissionReceiptState State => (WorkerSubmissionReceiptState)Volatile.Read(ref _state);

    /// <summary>Transport outcome observed if Submit returned after the worker had already reached Ready or Discarded.</summary>
    public WorkerSubmissionOutcome? LateTransportOutcome
    {
        get
        {
            int v = Volatile.Read(ref _lateTransportOutcome);
            return v == 0 ? null : (WorkerSubmissionOutcome)v;
        }
    }

    public bool IsLiveForClose => State is WorkerSubmissionReceiptState.Submitting
        or WorkerSubmissionReceiptState.Accepted
        or WorkerSubmissionReceiptState.Uncertain
        or WorkerSubmissionReceiptState.Ready;

    public bool WasConsumed => State == WorkerSubmissionReceiptState.Consumed;
    public bool WasRejected => State == WorkerSubmissionReceiptState.Rejected;
    public bool WasDiscarded => State == WorkerSubmissionReceiptState.Discarded;

    /// <summary>
    /// Atomically records the transport return outcome. Never overwrites <see cref="WorkerSubmissionReceiptState.Ready"/>,
    /// <see cref="WorkerSubmissionReceiptState.Consumed"/>, or <see cref="WorkerSubmissionReceiptState.Discarded"/>.
    /// </summary>
    public bool TryRecordSubmissionOutcome(WorkerSubmissionOutcome outcome)
    {
        int target = outcome switch
        {
            WorkerSubmissionOutcome.Accepted => (int)WorkerSubmissionReceiptState.Accepted,
            WorkerSubmissionOutcome.Rejected => (int)WorkerSubmissionReceiptState.Rejected,
            WorkerSubmissionOutcome.Uncertain => (int)WorkerSubmissionReceiptState.Uncertain,
            _ => throw new ArgumentOutOfRangeException(nameof(outcome)),
        };

        int prev = Interlocked.CompareExchange(ref _state, target, (int)WorkerSubmissionReceiptState.Submitting);
        if (prev == (int)WorkerSubmissionReceiptState.Submitting)
        {
            return true;
        }

        // Immediate worker completion (or discard) beat the submission return: never regress state!
        Interlocked.CompareExchange(ref _lateTransportOutcome, (int)outcome, 0);
        return false;
    }

    /// <summary>
    /// Atomically transitions Submitting, Accepted, or Uncertain -> Ready. Rejected or terminal states cannot become Ready.
    /// </summary>
    public bool TryTransitionToReady()
    {
        while (true)
        {
            int current = Volatile.Read(ref _state);
            if (current is not ((int)WorkerSubmissionReceiptState.Submitting
                or (int)WorkerSubmissionReceiptState.Accepted
                or (int)WorkerSubmissionReceiptState.Uncertain))
            {
                return false;
            }
            if (Interlocked.CompareExchange(ref _state, (int)WorkerSubmissionReceiptState.Ready, current) == current)
            {
                return true;
            }
        }
    }

    /// <summary>Atomically transitions Ready -> Consumed (serial caller consumption).</summary>
    public bool TryTransitionToConsumed() =>
        Interlocked.CompareExchange(
            ref _state,
            (int)WorkerSubmissionReceiptState.Consumed,
            (int)WorkerSubmissionReceiptState.Ready) == (int)WorkerSubmissionReceiptState.Ready;

    /// <summary>
    /// Atomically transitions Ready, Accepted, Submitting, or (when explicitly settled) Uncertain -> Discarded.
    /// </summary>
    public bool TryTransitionToDiscarded(bool allowUncertain = false)
    {
        while (true)
        {
            int current = Volatile.Read(ref _state);
            bool eligible = current is (int)WorkerSubmissionReceiptState.Ready
                or (int)WorkerSubmissionReceiptState.Accepted
                or (int)WorkerSubmissionReceiptState.Submitting
                || (allowUncertain && current == (int)WorkerSubmissionReceiptState.Uncertain);
            if (!eligible)
            {
                return false;
            }
            if (Interlocked.CompareExchange(ref _state, (int)WorkerSubmissionReceiptState.Discarded, current) == current)
            {
                return true;
            }
        }
    }

    /// <summary>Explicitly settles a previously Uncertain submission once transport settlement is confirmed.</summary>
    public bool TrySettleUncertainToDiscarded() =>
        Interlocked.CompareExchange(
            ref _state,
            (int)WorkerSubmissionReceiptState.Discarded,
            (int)WorkerSubmissionReceiptState.Uncertain) == (int)WorkerSubmissionReceiptState.Uncertain;
}

/// <summary>Outcome produced by a pure worker for one interval (either prepared data or a deferred pure failure).</summary>
public readonly record struct WorkerSlotOutcome<TResult>(
    long IntervalOrdinal,
    long PlanGeneration,
    long ContextGeneration,
    bool Succeeded,
    TResult? Value,
    SqlFailure? PureFailure,
    long DecodedBytes = 0,
    int WorkerThreadId = 0);

/// <summary>
/// Pluggable worker transport boundary allowing real background execution (<see cref="ThreadPoolWorkerTransport{TResult}"/>)
/// and deterministic schedule/fault injection for T-SQL-78/79/80/81.
/// </summary>
public interface IWorkerSubmissionTransport<TResult>
{
    WorkerSubmissionOutcome Submit(
        WorkerWorkItemDescriptor item,
        Func<WorkerWorkItemDescriptor, WorkerSlotOutcome<TResult>> pureWork,
        Action<WorkerSlotOutcome<TResult>> onCompleted);
}

/// <summary>Real managed ThreadPool worker transport executing strictly pure preparation off the caller thread (D-PAR-1).</summary>
public sealed class ThreadPoolWorkerTransport<TResult> : IWorkerSubmissionTransport<TResult>
{
    public WorkerSubmissionOutcome Submit(
        WorkerWorkItemDescriptor item,
        Func<WorkerWorkItemDescriptor, WorkerSlotOutcome<TResult>> pureWork,
        Action<WorkerSlotOutcome<TResult>> onCompleted)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(pureWork);
        ArgumentNullException.ThrowIfNull(onCompleted);

        bool queued = ThreadPool.UnsafeQueueUserWorkItem(
            static state =>
            {
                (WorkerWorkItemDescriptor desc, Func<WorkerWorkItemDescriptor, WorkerSlotOutcome<TResult>> work, Action<WorkerSlotOutcome<TResult>> done) = state;
                WorkerSlotOutcome<TResult> outcome;
                try
                {
                    outcome = work(desc);
                }
                catch (Exception ex)
                {
                    outcome = new WorkerSlotOutcome<TResult>(
                        desc.IntervalOrdinal,
                        desc.PlanGeneration,
                        desc.ContextGeneration,
                        Succeeded: false,
                        Value: default,
                        PureFailure: SqlFailure.TempWork(SqlPhase.Fetch, "Worker.PurePreparationException", ex.Message),
                        WorkerThreadId: Environment.CurrentManagedThreadId);
                }
                done(outcome);
            },
            (item, pureWork, onCompleted),
            preferLocal: false);

        return queued ? WorkerSubmissionOutcome.Accepted : WorkerSubmissionOutcome.Rejected;
    }
}

/// <summary>
/// Per-thread reentry, generation validation, and queued-ancestor dependency guard (II-11 §31, T-SQL-81,
/// R-PAR-1: PAR-GENERATION, PAR-ANCESTOR).
/// </summary>
public sealed class ReentryAndAncestorGuard
{
    private readonly record struct ActiveExecutionFrame(
        ulong ExecutionId,
        long PlanGeneration,
        ulong? HeldGrantId,
        ulong? QueuedPredecessorQueueId,
        long? QueuedPredecessorOrdinal);

    [ThreadStatic]
    private static List<ActiveExecutionFrame>? s_threadFrames;

    private readonly Lock _lock = new();
    private long _planGeneration;
    private long _contextGeneration;
    private bool _closed;
    private string? _invalidationReason;
    private long _acceptedSemanticFrontier;
    private readonly HashSet<long> _acceptedOccurrences = [];

    public ReentryAndAncestorGuard(ulong executionId, long initialPlanGeneration = 1, long initialContextGeneration = 1)
    {
        ExecutionId = executionId;
        _planGeneration = initialPlanGeneration;
        _contextGeneration = initialContextGeneration;
    }

    public ulong ExecutionId { get; }

    public long PlanGeneration
    {
        get { lock (_lock) { return _planGeneration; } }
    }

    public long ContextGeneration
    {
        get { lock (_lock) { return _contextGeneration; } }
    }

    public bool IsClosed
    {
        get { lock (_lock) { return _closed; } }
    }

    public long AcceptedSemanticFrontier
    {
        get { lock (_lock) { return _acceptedSemanticFrontier; } }
    }

    public string? LastInvalidationReason
    {
        get { lock (_lock) { return _invalidationReason; } }
    }

    /// <summary>
    /// Enters a blocking call / callback frame on the current thread so nested waits detect ancestor cycles.
    /// <paramref name="queuedPredecessorQueueId"/> scopes <paramref name="queuedPredecessorOrdinal"/> to a shared
    /// queue identity (defaulting to <see cref="ExecutionId"/>) so independent nested executions do not false-positive.
    /// </summary>
    public IDisposable EnterCallFrame(
        ulong? heldGrantId = null,
        long? queuedPredecessorOrdinal = null,
        ulong? queuedPredecessorQueueId = null)
    {
        s_threadFrames ??= [];
        ulong? queueScope = queuedPredecessorOrdinal.HasValue
            ? (queuedPredecessorQueueId ?? ExecutionId)
            : null;
        var frame = new ActiveExecutionFrame(ExecutionId, PlanGeneration, heldGrantId, queueScope, queuedPredecessorOrdinal);
        s_threadFrames.Add(frame);
        return new FrameScope(s_threadFrames, frame);
    }

    /// <summary>
    /// Checks whether the current thread may safely wait for a worker item without waiting on its own suspended call,
    /// an ancestor-held grant, or a queued predecessor on the same queue owned by an ancestor (II-11 §31, T-SQL-81, PAR-ANCESTOR).
    /// </summary>
    public bool CanWaitForWorker(
        ulong targetExecutionId,
        long? requiredPredecessorOrdinal,
        ulong? requiredGrantId,
        out SqlFailure? refusal,
        ulong? requiredPredecessorQueueId = null)
    {
        refusal = null;
        List<ActiveExecutionFrame>? frames = s_threadFrames;
        if (frames is null || frames.Count == 0)
        {
            return true;
        }

        ulong queueScope = requiredPredecessorQueueId ?? targetExecutionId;

        for (int i = frames.Count - 1; i >= 0; i--)
        {
            ActiveExecutionFrame ancestor = frames[i];
            if (ancestor.ExecutionId == targetExecutionId)
            {
                refusal = SqlFailure.Open(
                    SqlPhase.Fetch,
                    "Worker.AncestorDependencyDeadlockPrevented",
                    $"nested wait on execution {targetExecutionId} would depend on suspended ancestor frame (PAR-ANCESTOR)");
                return false;
            }
            if (requiredGrantId is ulong g && ancestor.HeldGrantId == g)
            {
                refusal = SqlFailure.Open(
                    SqlPhase.Fetch,
                    "Worker.AncestorGrantDeadlockPrevented",
                    $"nested wait requires grant {g} already held by suspended ancestor execution {ancestor.ExecutionId} (PAR-ANCESTOR)");
                return false;
            }
            if (requiredPredecessorOrdinal is long pred
                && ancestor.QueuedPredecessorOrdinal == pred
                && ancestor.QueuedPredecessorQueueId == queueScope)
            {
                refusal = SqlFailure.Open(
                    SqlPhase.Fetch,
                    "Worker.QueuedPredecessorDeadlockPrevented",
                    $"nested wait depends on queued predecessor ordinal {pred} on queue {queueScope} owned by suspended ancestor execution {ancestor.ExecutionId} (PAR-ANCESTOR)");
                return false;
            }
        }
        return true;
    }

    /// <summary>Records a generation-changing reentrant invalidation (schema, parameter, view, cursor, or plan edit).</summary>
    public long InvalidatePlan(string reason)
    {
        lock (_lock)
        {
            _planGeneration++;
            _invalidationReason = reason;
            return _planGeneration;
        }
    }

    public long InvalidateContext(string reason)
    {
        lock (_lock)
        {
            _contextGeneration++;
            _invalidationReason = reason;
            return _contextGeneration;
        }
    }

    public void MarkClosed(string reason = "closed during execution")
    {
        lock (_lock)
        {
            _closed = true;
            _planGeneration++;
            _invalidationReason = reason;
        }
    }

    /// <summary>
    /// Validates generations and open state before the next dependent publication after a reentry boundary (T-SQL-81).
    /// </summary>
    public bool ValidateGenerations(long expectedPlanGeneration, long expectedContextGeneration, out SqlFailure? invalidation)
    {
        lock (_lock)
        {
            if (_closed)
            {
                invalidation = SqlFailure.Canceled(SqlPhase.Fetch, $"execution {ExecutionId} closed during reentry: {_invalidationReason}");
                return false;
            }
            if (_planGeneration != expectedPlanGeneration || _contextGeneration != expectedContextGeneration)
            {
                invalidation = SqlFailure.Open(
                    SqlPhase.Fetch,
                    "Worker.GenerationInvalidated",
                    $"plan/context generation changed from ({expectedPlanGeneration},{expectedContextGeneration}) to ({_planGeneration},{_contextGeneration}): {_invalidationReason}");
                return false;
            }
            invalidation = null;
            return true;
        }
    }

    /// <summary>
    /// Records an already-accepted semantic occurrence (callback or aggregate step) so physical re-preparation after
    /// reentry can NEVER replay it (II-11 §31, T-SQL-81).
    /// </summary>
    public bool TryAcceptOccurrenceOnce(long occurrenceOrdinal)
    {
        lock (_lock)
        {
            if (!_acceptedOccurrences.Add(occurrenceOrdinal))
            {
                return false;
            }
            if (occurrenceOrdinal + 1 > _acceptedSemanticFrontier)
            {
                _acceptedSemanticFrontier = occurrenceOrdinal + 1;
            }
            return true;
        }
    }

    public bool IsOccurrenceAccepted(long occurrenceOrdinal)
    {
        lock (_lock)
        {
            return _acceptedOccurrences.Contains(occurrenceOrdinal);
        }
    }

    private sealed class FrameScope(List<ActiveExecutionFrame> stack, ActiveExecutionFrame frame) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            for (int i = stack.Count - 1; i >= 0; i--)
            {
                if (stack[i] == frame)
                {
                    stack.RemoveAt(i);
                    break;
                }
            }
        }
    }
}

/// <summary>Summary returned when closing or draining <see cref="BoundedOrderedWorkerCoordinator{TResult}"/>.</summary>
public sealed record WorkerCoordinatorCloseReport(
    int LiveSubmittingAtCloseCount,
    int UncertainAtCloseCount,
    int InFlightAcceptedAtCloseCount,
    int DiscardedReadyCount,
    int StaleGenerationDiscardedCount,
    int ConsumedCount,
    int RejectedCount,
    long RemainingReservedBytes,
    bool CleanSettlement);

/// <summary>
/// Bounded out-of-order worker coordinator enforcing II-11 §31 and D-PAR-1:
/// - Explicit item-count AND retained-byte out-of-order windows (T-SQL-79: stalled interval 0 never authorizes unbounded admission).
/// - Exact serial consumption order (0, 1, 2, ...).
/// - Atomic monotonic submission receipts (T-SQL-78: immediate Ready before Submit returns, Rejected never consumed, Close counts Submitting as live).
/// - Per-slot callback binding so late old-generation completions can NEVER collide with reused ordinals and always settle
///   through their original <see cref="WorkerCleanupOwner"/> strictly outside internal locks.
/// - Deferred pure failure publication (T-SQL-79: later pure failures are suppressed and cleaned up if TOP or earlier error ends demand first).
/// </summary>
public sealed class BoundedOrderedWorkerCoordinator<TResult> : IDisposable
{
    private sealed class WindowSlot
    {
        public required int SlotId { get; init; }
        public required WorkerSubmissionReceipt Receipt { get; init; }
        public BudgetLease BudgetLease;
        public bool HasOutcome;
        public WorkerSlotOutcome<TResult> Outcome;
        public bool ReservationReleased;
        public bool DiscardedWhileInFlight;
    }

    private readonly Lock _lock = new();
    private readonly ManualResetEventSlim _readySignal = new(false);
    private readonly Dictionary<long, WindowSlot> _window = [];
    private readonly List<WindowSlot> _inFlightSettlement = [];
    private readonly IWorkerSubmissionTransport<TResult> _transport;
    private readonly SqlExecutionBudget? _budget;
    private readonly PlanExecutionTracker? _tracker;
    private readonly int _operatorId;
    private readonly string _segmentId;
    private readonly ReentryAndAncestorGuard _guard;

    private int _nextSlotId = 1;
    private long _nextConsumeOrdinal;
    private long _retainedWindowBytes;
    private long _peakRetainedWindowBytes;
    private int _peakWindowItems;
    private int _consumedCount;
    private int _rejectedCount;
    private int _staleDiscardedCount;
    private int _discardedReadyCount;
    private bool _stoppedEarly;
    private bool _closed;

    public BoundedOrderedWorkerCoordinator(
        ulong executionId,
        int maxOutOfOrderItems,
        long maxOutOfOrderBytes,
        IWorkerSubmissionTransport<TResult>? transport = null,
        SqlExecutionBudget? budget = null,
        PlanExecutionTracker? tracker = null,
        int operatorId = 0,
        string segmentId = "worker-prepare",
        ReentryAndAncestorGuard? guard = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxOutOfOrderItems);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxOutOfOrderBytes);
        ExecutionId = executionId;
        MaxOutOfOrderItems = maxOutOfOrderItems;
        MaxOutOfOrderBytes = maxOutOfOrderBytes;
        _transport = transport ?? new ThreadPoolWorkerTransport<TResult>();
        _budget = budget;
        _tracker = tracker;
        _operatorId = operatorId;
        _segmentId = segmentId;
        _guard = guard ?? new ReentryAndAncestorGuard(executionId);
    }

    public ulong ExecutionId { get; }
    public int MaxOutOfOrderItems { get; }
    public long MaxOutOfOrderBytes { get; }
    public ReentryAndAncestorGuard Guard => _guard;

    public long NextConsumeOrdinal { get { lock (_lock) { return _nextConsumeOrdinal; } } }
    public int ActiveWindowItems { get { lock (_lock) { return _window.Count; } } }
    public long RetainedWindowBytes { get { lock (_lock) { return _retainedWindowBytes; } } }
    public long PeakRetainedWindowBytes { get { lock (_lock) { return _peakRetainedWindowBytes; } } }
    public int PeakWindowItems { get { lock (_lock) { return _peakWindowItems; } } }
    public int ConsumedCount { get { lock (_lock) { return _consumedCount; } } }
    public int RejectedCount { get { lock (_lock) { return _rejectedCount; } } }
    public int StaleDiscardedCount { get { lock (_lock) { return _staleDiscardedCount; } } }
    public int DiscardedReadyCount { get { lock (_lock) { return _discardedReadyCount; } } }
    public int UnsettledUncertainCount { get { lock (_lock) { return _inFlightSettlement.Count; } } }

    /// <summary>
    /// Attempts to submit one bounded pure work item into the out-of-order window.
    /// Enforces D-PAR-1 pure effect class, item-count bound, retained-byte bound, and generation validity.
    /// </summary>
    public WorkerSubmitStatus TrySubmit(
        long intervalOrdinal,
        long byteReservation,
        PureEffectClass pureEffectClass,
        WorkerCleanupOwner cleanupOwner,
        Func<WorkerWorkItemDescriptor, WorkerSlotOutcome<TResult>> pureWork,
        out WorkerSubmissionReceipt? receipt)
    {
        ArgumentNullException.ThrowIfNull(cleanupOwner);
        ArgumentNullException.ThrowIfNull(pureWork);
        receipt = null;

        if (pureEffectClass == PureEffectClass.None)
        {
            return WorkerSubmitStatus.ForbiddenEffectClass;
        }
        ArgumentOutOfRangeException.ThrowIfNegative(byteReservation);

        WindowSlot slot;
        WorkerWorkItemDescriptor descriptor;
        lock (_lock)
        {
            if (_closed || _stoppedEarly || _guard.IsClosed)
            {
                return WorkerSubmitStatus.ClosedOrStaleGeneration;
            }
            if (_window.ContainsKey(intervalOrdinal))
            {
                return WorkerSubmitStatus.ClosedOrStaleGeneration;
            }
            if (_window.Count >= MaxOutOfOrderItems)
            {
                return WorkerSubmitStatus.WindowFull;
            }
            if (_retainedWindowBytes + byteReservation > MaxOutOfOrderBytes)
            {
                return WorkerSubmitStatus.WindowFull;
            }

            BudgetLease lease = default;
            if (_budget is not null && byteReservation > 0)
            {
                if (!_budget.TryReserve(BudgetAccount.OperatorState, byteReservation, out lease))
                {
                    return WorkerSubmitStatus.BudgetExhausted;
                }
            }

            int slotId = _nextSlotId++;
            descriptor = new WorkerWorkItemDescriptor(
                ExecutionId: ExecutionId,
                PlanGeneration: _guard.PlanGeneration,
                OperatorId: _operatorId,
                IntervalOrdinal: intervalOrdinal,
                ContextGeneration: _guard.ContextGeneration,
                ByteReservation: byteReservation,
                ResultSlotId: slotId,
                PureEffectClass: pureEffectClass,
                CleanupOwner: cleanupOwner);

            receipt = new WorkerSubmissionReceipt(descriptor);
            slot = new WindowSlot
            {
                SlotId = slotId,
                Receipt = receipt,
                BudgetLease = lease,
            };

            _window[intervalOrdinal] = slot;
            _retainedWindowBytes += byteReservation;
            if (_retainedWindowBytes > _peakRetainedWindowBytes)
            {
                _peakRetainedWindowBytes = _retainedWindowBytes;
            }
            if (_window.Count > _peakWindowItems)
            {
                _peakWindowItems = _window.Count;
            }
            UpdateTrackerRetentionLocked();
        }

        _tracker?.CountersFor(_operatorId).AddWorkerSubmissions(1);

        // Bind this exact WindowSlot into the callback so late completions NEVER collide with reused ordinals!
        // Invoke transport outside _lock so synchronous completion or Close during Submit never deadlocks.
        WorkerSubmissionOutcome outcome;
        try
        {
            outcome = _transport.Submit(descriptor, pureWork, completed => OnWorkerCompleted(slot, completed));
        }
        catch
        {
            // Transport exception leaves execution uncertain: never free backing prematurely (II-09, T-SQL-78)!
            outcome = WorkerSubmissionOutcome.Uncertain;
        }

        bool recorded = receipt.TryRecordSubmissionOutcome(outcome);

        if (outcome == WorkerSubmissionOutcome.Rejected && recorded)
        {
            lock (_lock)
            {
                _rejectedCount++;
                RemoveSlotIfMatchingLocked(intervalOrdinal, slot);
                _inFlightSettlement.Remove(slot);
                ReleaseSlotReservationLocked(slot);
            }
            slot.Receipt.Item.CleanupOwner.SettlePayload(null);
            return WorkerSubmitStatus.RejectedByTransport;
        }

        if (outcome == WorkerSubmissionOutcome.Uncertain)
        {
            return WorkerSubmitStatus.UncertainTransport;
        }

        return WorkerSubmitStatus.Submitted;
    }

    private void OnWorkerCompleted(WindowSlot slot, WorkerSlotOutcome<TResult> outcome)
    {
        bool shouldSettleDiscarded = false;
        WorkerCleanupOwner? ownerToSettle = null;
        object? payloadToSettle = null;

        lock (_lock)
        {
            WorkerWorkItemDescriptor item = slot.Receipt.Item;
            bool stillActiveInWindow = _window.TryGetValue(item.IntervalOrdinal, out WindowSlot? current)
                && ReferenceEquals(current, slot);
            bool generationMatches = stillActiveInWindow
                && !slot.DiscardedWhileInFlight
                && !_closed
                && !_stoppedEarly
                && !_guard.IsClosed
                && outcome.PlanGeneration == _guard.PlanGeneration
                && outcome.ContextGeneration == _guard.ContextGeneration
                && item.PlanGeneration == _guard.PlanGeneration
                && item.ContextGeneration == _guard.ContextGeneration;

            if (!generationMatches)
            {
                // Stale generation, closed, stopped early, or already evicted from window:
                // NEVER publish into any slot; always settle through THIS slot's original CleanupOwner!
                bool wasAlreadyCountedDiscard = slot.DiscardedWhileInFlight;
                slot.Receipt.TryTransitionToDiscarded(allowUncertain: true);
                if (!wasAlreadyCountedDiscard)
                {
                    _staleDiscardedCount++;
                }
                else
                {
                    _discardedReadyCount++;
                }

                RemoveSlotIfMatchingLocked(item.IntervalOrdinal, slot);
                _inFlightSettlement.Remove(slot);
                ReleaseSlotReservationLocked(slot);

                ownerToSettle = item.CleanupOwner;
                payloadToSettle = outcome.Value;
                shouldSettleDiscarded = true;

                _tracker?.RecordContinuation(
                    PlanContinuationEventKind.SpeculativePreparationDiscarded,
                    _operatorId,
                    oldSegmentId: $"{_segmentId}:slot-{slot.SlotId}:gen-{item.PlanGeneration}",
                    newSegmentId: $"{_segmentId}:gen-{_guard.PlanGeneration}",
                    cause: wasAlreadyCountedDiscard
                        ? "in-flight worker settled after early stop or close"
                        : "stale plan/context generation or closed execution",
                    acceptedSemanticFrontier: _guard.AcceptedSemanticFrontier,
                    retainedInputReceipt: $"ordinal={item.IntervalOrdinal},owner={item.CleanupOwner.OwnerId}");
                _readySignal.Set();
            }
            else if (slot.Receipt.TryTransitionToReady())
            {
                slot.Outcome = outcome;
                slot.HasOutcome = true;
                if (outcome.DecodedBytes > 0)
                {
                    _tracker?.CountersFor(_operatorId).AddBytesDecoded(outcome.DecodedBytes);
                }
                _readySignal.Set();
            }
        }

        // Invoke CleanupOwner strictly outside internal latches (D-PAR-1)!
        if (shouldSettleDiscarded && ownerToSettle is not null)
        {
            ownerToSettle.SettlePayload(payloadToSettle);
        }
    }

    /// <summary>
    /// Attempts to consume the next serially required interval (<see cref="NextConsumeOrdinal"/>) without blocking.
    /// Validates plan/context generations before publication and releases its window slot and byte reservation.
    /// </summary>
    public bool TryConsumeNext(out WorkerSlotOutcome<TResult> outcome, out SqlFailure? generationOrAncestorFailure)
    {
        outcome = default;
        generationOrAncestorFailure = null;
        WorkerCleanupOwner? staleOwnerToSettle = null;
        object? stalePayloadToSettle = null;
        bool consumedItem = false;

        lock (_lock)
        {
            if (!_window.TryGetValue(_nextConsumeOrdinal, out WindowSlot? slot) || !slot.HasOutcome)
            {
                return false;
            }

            WorkerWorkItemDescriptor item = slot.Receipt.Item;
            if (!_guard.ValidateGenerations(item.PlanGeneration, item.ContextGeneration, out SqlFailure? genFail))
            {
                // Stale generation detected at consumption boundary: discard through original CleanupOwner!
                slot.Receipt.TryTransitionToDiscarded();
                _staleDiscardedCount++;
                stalePayloadToSettle = slot.Outcome.Value;
                staleOwnerToSettle = item.CleanupOwner;
                RemoveSlotIfMatchingLocked(_nextConsumeOrdinal, slot);
                ReleaseSlotReservationLocked(slot);

                _tracker?.RecordContinuation(
                    PlanContinuationEventKind.SpeculativePreparationDiscarded,
                    _operatorId,
                    oldSegmentId: $"{_segmentId}:slot-{slot.SlotId}:gen-{item.PlanGeneration}",
                    newSegmentId: $"{_segmentId}:gen-{_guard.PlanGeneration}",
                    cause: "generation invalidated before serial consumption",
                    acceptedSemanticFrontier: _guard.AcceptedSemanticFrontier,
                    retainedInputReceipt: $"ordinal={item.IntervalOrdinal},owner={item.CleanupOwner.OwnerId}");

                generationOrAncestorFailure = genFail;
            }
            else if (slot.Receipt.TryTransitionToConsumed())
            {
                outcome = slot.Outcome;
                _consumedCount++;
                _nextConsumeOrdinal++;
                RemoveSlotIfMatchingLocked(item.IntervalOrdinal, slot);
                ReleaseSlotReservationLocked(slot);
                consumedItem = true;
            }
        }

        if (staleOwnerToSettle is not null)
        {
            staleOwnerToSettle.SettlePayload(stalePayloadToSettle);
            return false;
        }
        if (!consumedItem)
        {
            return false;
        }

        _tracker?.CountersFor(_operatorId).AddWorkerConsumptions(1);
        return true;
    }

    /// <summary>
    /// Waits for <see cref="NextConsumeOrdinal"/> to become ready, first enforcing the PAR-ANCESTOR deadlock check
    /// so a nested call NEVER blocks waiting on its suspended ancestor or ancestor-held grant (T-SQL-81).
    /// Always populates <paramref name="failure"/> when returning <c>false</c>.
    /// </summary>
    public bool WaitAndConsumeNext(
        TimeSpan timeout,
        out WorkerSlotOutcome<TResult> outcome,
        out SqlFailure? failure,
        ulong? requiredGrantId = null)
    {
        outcome = default;
        if (!_guard.CanWaitForWorker(ExecutionId, NextConsumeOrdinal, requiredGrantId, out failure, requiredPredecessorQueueId: ExecutionId))
        {
            return false;
        }

        long deadline = Environment.TickCount64 + (long)Math.Max(0, timeout.TotalMilliseconds);
        while (true)
        {
            if (TryConsumeNext(out outcome, out failure))
            {
                return true;
            }
            if (failure is not null)
            {
                return false;
            }
            lock (_lock)
            {
                if (_closed || _stoppedEarly)
                {
                    failure = SqlFailure.Canceled(SqlPhase.Fetch, "worker coordinator closed before next ordinal completed");
                    return false;
                }
                if (!_window.TryGetValue(_nextConsumeOrdinal, out WindowSlot? awaited))
                {
                    failure = SqlFailure.TempWork(
                        SqlPhase.Fetch,
                        "Worker.OrdinalNotScheduled",
                        $"serial interval {_nextConsumeOrdinal} is not scheduled in the worker window (empty window or discarded by generation change)");
                    return false;
                }
                if (awaited.HasOutcome)
                {
                    // Avoid lost-wakeup race: re-loop immediately without resetting _readySignal!
                    continue;
                }
                _readySignal.Reset();
            }

            long remaining = deadline - Environment.TickCount64;
            if (remaining <= 0)
            {
                failure = SqlFailure.Canceled(SqlPhase.Fetch, $"timed out waiting for serial interval {NextConsumeOrdinal}");
                return false;
            }
            _readySignal.Wait((int)Math.Min(remaining, 50));
        }
    }

    /// <summary>
    /// Stops demand early (e.g. TOP cutoff reached or earlier serial error published).
    /// Already-ready intervals &gt;= <see cref="NextConsumeOrdinal"/> are discarded and settled immediately through their
    /// recorded <see cref="WorkerCleanupOwner"/>s; still-running (<see cref="WorkerSubmissionReceiptState.Submitting"/> /
    /// in-flight <see cref="WorkerSubmissionReceiptState.Accepted"/> / <see cref="WorkerSubmissionReceiptState.Uncertain"/>)
    /// intervals keep their owners and reservations until worker completion or explicit settlement so backing memory is
    /// NEVER freed while a worker is still executing (II-11 §31, D-PAR-1, T-SQL-79).
    /// </summary>
    public int StopEarly(string cause)
    {
        var toSettle = new List<(WorkerCleanupOwner Owner, object? Payload)>();
        int discarded = 0;

        lock (_lock)
        {
            _stoppedEarly = true;
            var ordinals = new List<long>(_window.Keys);
            foreach (long ord in ordinals)
            {
                WindowSlot slot = _window[ord];
                WorkerSubmissionReceiptState state = slot.Receipt.State;
                if (state == WorkerSubmissionReceiptState.Ready && slot.Receipt.TryTransitionToDiscarded())
                {
                    discarded++;
                    _discardedReadyCount++;
                    toSettle.Add((slot.Receipt.Item.CleanupOwner, slot.HasOutcome ? slot.Outcome.Value : null));
                    RemoveSlotIfMatchingLocked(ord, slot);
                    ReleaseSlotReservationLocked(slot);

                    _tracker?.RecordContinuation(
                        PlanContinuationEventKind.SpeculativePreparationDiscarded,
                        _operatorId,
                        oldSegmentId: $"{_segmentId}:slot-{slot.SlotId}",
                        newSegmentId: $"{_segmentId}:stopped",
                        cause: cause,
                        acceptedSemanticFrontier: _guard.AcceptedSemanticFrontier,
                        retainedInputReceipt: $"ordinal={ord},owner={slot.Receipt.Item.CleanupOwner.OwnerId}");
                }
                else
                {
                    // Submitting, in-flight Accepted, or Uncertain: mark discarded-in-flight and keep owner/reservation
                    // alive until OnWorkerCompleted / Rejected / TrySettleUncertain settles it cleanly!
                    slot.DiscardedWhileInFlight = true;
                    _window.Remove(ord);
                    if (!_inFlightSettlement.Contains(slot))
                    {
                        _inFlightSettlement.Add(slot);
                    }
                }
            }
            _readySignal.Set();
        }

        foreach ((WorkerCleanupOwner owner, object? payload) in toSettle)
        {
            owner.SettlePayload(payload);
        }
        return discarded;
    }

    /// <summary>
    /// Explicitly resolves a previously Uncertain slot once transport confirms it is no longer queued/running,
    /// releasing its reservation and settling its recorded <see cref="WorkerCleanupOwner"/> (T-SQL-78).
    /// </summary>
    public bool TrySettleUncertain(long intervalOrdinal)
    {
        WorkerCleanupOwner? owner = null;
        lock (_lock)
        {
            for (int i = 0; i < _inFlightSettlement.Count; i++)
            {
                WindowSlot slot = _inFlightSettlement[i];
                if (slot.Receipt.Item.IntervalOrdinal == intervalOrdinal
                    && slot.Receipt.TrySettleUncertainToDiscarded())
                {
                    _inFlightSettlement.RemoveAt(i);
                    ReleaseSlotReservationLocked(slot);
                    owner = slot.Receipt.Item.CleanupOwner;
                    break;
                }
            }
            if (owner is null && _window.TryGetValue(intervalOrdinal, out WindowSlot? live)
                && live.Receipt.TrySettleUncertainToDiscarded())
            {
                RemoveSlotIfMatchingLocked(intervalOrdinal, live);
                ReleaseSlotReservationLocked(live);
                owner = live.Receipt.Item.CleanupOwner;
            }
        }
        owner?.SettlePayload(null);
        return owner is not null;
    }

    /// <summary>
    /// Closes the coordinator, counting any <see cref="WorkerSubmissionReceiptState.Submitting"/>, in-flight
    /// <see cref="WorkerSubmissionReceiptState.Accepted"/>, or <see cref="WorkerSubmissionReceiptState.Uncertain"/>
    /// items as live without freeing their backing prematurely, and settling all <see cref="WorkerSubmissionReceiptState.Ready"/>
    /// items through their recorded <see cref="WorkerCleanupOwner"/>s outside internal locks (T-SQL-78).
    /// </summary>
    public WorkerCoordinatorCloseReport Close()
    {
        var toSettle = new List<(WorkerCleanupOwner Owner, object? Payload)>();
        WorkerCoordinatorCloseReport report;

        lock (_lock)
        {
            _closed = true;
            _guard.MarkClosed("coordinator closed");

            var ordinals = new List<long>(_window.Keys);
            foreach (long ord in ordinals)
            {
                WindowSlot slot = _window[ord];
                WorkerSubmissionReceiptState state = slot.Receipt.State;
                if (state == WorkerSubmissionReceiptState.Ready && slot.Receipt.TryTransitionToDiscarded())
                {
                    _discardedReadyCount++;
                    toSettle.Add((slot.Receipt.Item.CleanupOwner, slot.HasOutcome ? slot.Outcome.Value : null));
                    RemoveSlotIfMatchingLocked(ord, slot);
                    ReleaseSlotReservationLocked(slot);
                }
                else
                {
                    // Submitting, in-flight Accepted, or Uncertain stay live until completion or explicit settlement!
                    slot.DiscardedWhileInFlight = true;
                    _window.Remove(ord);
                    if (!_inFlightSettlement.Contains(slot))
                    {
                        _inFlightSettlement.Add(slot);
                    }
                }
            }

            int liveSubmitting = 0;
            int uncertainCount = 0;
            int inFlightAccepted = 0;
            foreach (WindowSlot u in _inFlightSettlement)
            {
                switch (u.Receipt.State)
                {
                    case WorkerSubmissionReceiptState.Submitting:
                        liveSubmitting++;
                        break;
                    case WorkerSubmissionReceiptState.Uncertain:
                        uncertainCount++;
                        break;
                    case WorkerSubmissionReceiptState.Accepted:
                        inFlightAccepted++;
                        break;
                }
            }
            _readySignal.Set();

            bool clean = liveSubmitting == 0
                && uncertainCount == 0
                && inFlightAccepted == 0
                && _retainedWindowBytes == 0;
            report = new WorkerCoordinatorCloseReport(
                LiveSubmittingAtCloseCount: liveSubmitting,
                UncertainAtCloseCount: uncertainCount,
                InFlightAcceptedAtCloseCount: inFlightAccepted,
                DiscardedReadyCount: _discardedReadyCount,
                StaleGenerationDiscardedCount: _staleDiscardedCount,
                ConsumedCount: _consumedCount,
                RejectedCount: _rejectedCount,
                RemainingReservedBytes: _retainedWindowBytes,
                CleanSettlement: clean);
        }

        // Invoke cleanup owners strictly outside internal latches (D-PAR-1)!
        foreach ((WorkerCleanupOwner owner, object? payload) in toSettle)
        {
            owner.SettlePayload(payload);
        }

        return report;
    }

    private void RemoveSlotIfMatchingLocked(long ordinal, WindowSlot slot)
    {
        if (_window.TryGetValue(ordinal, out WindowSlot? existing) && ReferenceEquals(existing, slot))
        {
            _window.Remove(ordinal);
        }
    }

    private void ReleaseSlotReservationLocked(WindowSlot slot)
    {
        if (slot.ReservationReleased)
        {
            return;
        }
        slot.ReservationReleased = true;
        _retainedWindowBytes = Math.Max(0, _retainedWindowBytes - slot.Receipt.Item.ByteReservation);
        if (_budget is not null && slot.BudgetLease.IsActive)
        {
            _budget.Release(ref slot.BudgetLease);
        }
        UpdateTrackerRetentionLocked();
    }

    private void UpdateTrackerRetentionLocked()
    {
        _tracker?.CountersFor(_operatorId).SetRetainedBytes(_retainedWindowBytes);
    }

    public void Dispose()
    {
        Close();
        _readySignal.Dispose();
    }
}

/// <summary>
/// Enforces Book Figure F-115 and R-PAR-1/PAR-FOLD (II-11 §31, T-SQL-80):
/// IEEE-754 binary64 addition is non-associative, so deterministic chunk-order partial sums can diverge from ACE's
/// strictly left-to-right serial fold (e.g. <c>[2^53, 1, -2^53]</c> yields <c>0.0</c> serially vs <c>1.0</c> by chunk sum).
/// </summary>
public static class SerialDoubleFoldEnforcer
{
    /// <summary>Exact F-115 witness sequence: <c>[2^53, 1.0, -2^53]</c>.</summary>
    public static ReadOnlySpan<double> Figure115Witness => [9007199254740992.0, 1.0, -9007199254740992.0];

    /// <summary>
    /// Checks whether an aggregate may legally fold independent partial states in parallel without breaking serial bit parity.
    /// Binary64 SUM/AVG/VAR/VARP/STDEV/STDEVP are refused with <see cref="RewriteIneligibilityReason.UnprovedAssociativeFold"/>.
    /// </summary>
    internal static bool CanUseParallelPartialStateFold(
        AggregateKind kind,
        bool isFloatingPoint,
        out RewriteIneligibilityReason reason)
    {
        if (isFloatingPoint && kind is AggregateKind.Sum
            or AggregateKind.Avg
            or AggregateKind.Var
            or AggregateKind.VarP
            or AggregateKind.StDev
            or AggregateKind.StDevP)
        {
            reason = RewriteIneligibilityReason.UnprovedAssociativeFold;
            return false;
        }
        if (kind is AggregateKind.First or AggregateKind.Last)
        {
            reason = RewriteIneligibilityReason.IncompatibleOrdering;
            return false;
        }
        reason = RewriteIneligibilityReason.None;
        return true;
    }

    /// <summary>
    /// Public wrapper checking parallel partial-state fold eligibility by SQL aggregate name (e.g. "SUM", "AVG", "VAR", "STDEV").
    /// </summary>
    public static bool CanUseParallelPartialStateFold(
        string aggregateName,
        bool isFloatingPoint,
        out RewriteIneligibilityReason reason)
    {
        ArgumentException.ThrowIfNullOrEmpty(aggregateName);
        AggregateKind kind = aggregateName.ToUpperInvariant() switch
        {
            "SUM" => AggregateKind.Sum,
            "AVG" => AggregateKind.Avg,
            "VAR" => AggregateKind.Var,
            "VARP" => AggregateKind.VarP,
            "STDEV" => AggregateKind.StDev,
            "STDEVP" => AggregateKind.StDevP,
            "FIRST" => AggregateKind.First,
            "LAST" => AggregateKind.Last,
            "COUNT" or "COUNT(*)" => AggregateKind.Count,
            "MIN" => AggregateKind.Min,
            "MAX" => AggregateKind.Max,
            _ => AggregateKind.Sum,
        };
        return CanUseParallelPartialStateFold(kind, isFloatingPoint, out reason);
    }

    /// <summary>Accumulates binary64 values in exact left-to-right serial order matching ACE's SUM accumulator.</summary>
    public static double AccumulateSerial(ReadOnlySpan<double> values)
    {
        double sum = 0.0;
        for (int i = 0; i < values.Length; i++)
        {
            sum += values[i];
        }
        return sum;
    }

    /// <summary>
    /// Executes parallel pure preparation of contiguous intervals via <see cref="BoundedOrderedWorkerCoordinator{TResult}"/>
    /// while stepping the caller's exact left-to-right serial binary64 accumulator in strict interval order (F-115 row 3, T-SQL-80).
    /// Enforces ACE overflow parity (error 6 on running <see cref="double.IsInfinity(double)"/>, <c>r-sql-13b/agg-sum-boundary</c>)
    /// and falls back cleanly to exact serial accumulation if a single interval exceeds the byte budget.
    /// </summary>
    public static bool TryExecuteWorkerPreparedSerialSum(
        ReadOnlyMemory<double> sourceValues,
        int chunkSize,
        out double serialSum,
        out SqlFailure? failure,
        int maxOutOfOrderItems = 4,
        long maxOutOfOrderBytes = 64 * 1024,
        IWorkerSubmissionTransport<double[]>? transport = null,
        SqlExecutionBudget? budget = null,
        PlanExecutionTracker? tracker = null,
        int operatorId = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkSize);
        serialSum = 0.0;
        failure = null;
        if (sourceValues.IsEmpty)
        {
            return true;
        }

        int totalIntervals = (sourceValues.Length + chunkSize - 1) / chunkSize;
        using var coordinator = new BoundedOrderedWorkerCoordinator<double[]>(
            executionId: tracker?.ExecutionId ?? 1,
            maxOutOfOrderItems: maxOutOfOrderItems,
            maxOutOfOrderBytes: maxOutOfOrderBytes,
            transport: transport,
            budget: budget,
            tracker: tracker,
            operatorId: operatorId,
            segmentId: "worker-double-prep");

        int nextToSubmit = 0;
        int consumed = 0;

        while (consumed < totalIntervals)
        {
            while (nextToSubmit < totalIntervals)
            {
                int start = nextToSubmit * chunkSize;
                int len = Math.Min(chunkSize, sourceValues.Length - start);
                long bytes = len * sizeof(double);
                ReadOnlyMemory<double> slice = sourceValues.Slice(start, len);
                var owner = new WorkerCleanupOwner((ulong)(nextToSubmit + 1), coordinator.Guard.PlanGeneration, bytes);

                WorkerSubmitStatus status = coordinator.TrySubmit(
                    intervalOrdinal: nextToSubmit,
                    byteReservation: bytes,
                    pureEffectClass: PureEffectClass.QualifiedDecodeAndPrimitive,
                    cleanupOwner: owner,
                    pureWork: desc =>
                    {
                        // Workers retain the original values in order (NO partial-sum folding on workers!).
                        double[] retained = slice.ToArray();
                        return new WorkerSlotOutcome<double[]>(
                            IntervalOrdinal: desc.IntervalOrdinal,
                            PlanGeneration: desc.PlanGeneration,
                            ContextGeneration: desc.ContextGeneration,
                            Succeeded: true,
                            Value: retained,
                            PureFailure: null,
                            DecodedBytes: bytes,
                            WorkerThreadId: Environment.CurrentManagedThreadId);
                    },
                    out _);

                if (status is WorkerSubmitStatus.WindowFull or WorkerSubmitStatus.BudgetExhausted)
                {
                    if (nextToSubmit == consumed)
                    {
                        // Single interval exceeds window/budget: finish remaining intervals serially on caller!
                        tracker?.RecordContinuation(
                            PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced,
                            operatorId,
                            oldSegmentId: "worker-double-prep",
                            newSegmentId: "serial-double-sum-fallback",
                            cause: $"interval reservation {bytes} exceeded worker window or budget ({status})",
                            acceptedSemanticFrontier: consumed,
                            retainedInputReceipt: $"remainingIntervals={totalIntervals - consumed}");
                        ReadOnlySpan<double> rem = sourceValues.Span.Slice(start);
                        for (int i = 0; i < rem.Length; i++)
                        {
                            serialSum += rem[i];
                            if (double.IsInfinity(serialSum))
                            {
                                failure = SqlFailure.Ace(SqlPhase.Open, 6, "Overflow");
                                return false;
                            }
                        }
                        return true;
                    }
                    break;
                }
                if (status != WorkerSubmitStatus.Submitted)
                {
                    failure = SqlFailure.TempWork(SqlPhase.Open, "Worker.SubmissionFailed", $"worker submission returned {status}");
                    return false;
                }
                nextToSubmit++;
            }

            if (!coordinator.WaitAndConsumeNext(TimeSpan.FromSeconds(10), out WorkerSlotOutcome<double[]> ready, out failure))
            {
                return false;
            }
            if (!ready.Succeeded || ready.Value is null)
            {
                failure = ready.PureFailure ?? SqlFailure.TempWork(SqlPhase.Open, "Worker.PreparationFailed", "worker preparation failed");
                return false;
            }

            // Blocking caller steps the exact serial accumulator in interval order with per-step overflow check.
            double[] vals = ready.Value;
            for (int i = 0; i < vals.Length; i++)
            {
                serialSum += vals[i];
                if (double.IsInfinity(serialSum))
                {
                    coordinator.StopEarly("Double sum overflow (ACE 6)");
                    failure = SqlFailure.Ace(SqlPhase.Open, 6, "Overflow");
                    return false;
                }
            }
            consumed++;
        }

        return true;
    }

    /// <summary>Convenience wrapper returning the exact serial Double sum or throwing on failure.</summary>
    public static double ExecuteWorkerPreparedSerialSum(
        ReadOnlyMemory<double> sourceValues,
        int chunkSize,
        int maxOutOfOrderItems = 4,
        long maxOutOfOrderBytes = 64 * 1024,
        IWorkerSubmissionTransport<double[]>? transport = null,
        SqlExecutionBudget? budget = null,
        PlanExecutionTracker? tracker = null,
        int operatorId = 0)
    {
        if (!TryExecuteWorkerPreparedSerialSum(
                sourceValues,
                chunkSize,
                out double sum,
                out SqlFailure? failure,
                maxOutOfOrderItems,
                maxOutOfOrderBytes,
                transport,
                budget,
                tracker,
                operatorId))
        {
            throw new InvalidOperationException(failure?.Message ?? "Worker-prepared serial sum failed.");
        }
        return sum;
    }
}
