namespace CalcDb.Storage.Browser;

/// <summary>
/// Which supervisor observation triggered sticky session failure (II-14 §8, T-PLAT-13).
/// Kept strictly separate from storage receipts and worker-death assumptions.
/// </summary>
public enum FailureObservationKind
{
    TerminateDecision,
    WorkerError,
    FailureRequest,
    NoProgressExpiry,
}

/// <summary>Host failure exit strategy selected by <see cref="BrowserLifecycleSupervisor"/> (II-14 §8, T-PLAT-13).</summary>
public enum BrowserFailureExitKind
{
    /// <summary>Initial profile: revokes cohort, quarantines mailbox, parks caller with no inner DAO/ADO return.</summary>
    EndSession,

    /// <summary>Alternative requiring demonstrated residual owner transfer and revoked bindings before unwinding.</summary>
    ReturnError,
}

/// <summary>
/// Request ownership state diagram from Figure F-163 (II-14 §8).
/// Separate from the mailbox's atomic request state cell (bytes 0–3).
/// </summary>
public enum RequestOwnershipState
{
    Idle,
    Requested,
    Accepted,
    Done,
    Residual,
    AbandonedSession,
    FailedCall,
}

/// <summary>Serialized outer host invocation result gate (II-14 §§6, 8; T-PLAT-09, T-PLAT-14).</summary>
public enum HostResultGateState
{
    Open,
    DeliveredBeforeRevocation,
    ClosedByFailure,
}

/// <summary>
/// Explicit precondition proof required to select <see cref="BrowserFailureExitKind.ReturnError"/> over
/// <see cref="BrowserFailureExitKind.EndSession"/> (II-14 §8, T-PLAT-13). Any missing item downgrades to EndSession.
/// </summary>
public sealed record ResidualOwnerTransferProof(
    bool HasSurvivingResidualOwner,
    bool AllLiveOwnersTransferred,
    bool AffectedBindingsRevoked,
    bool SafeCleanupDemonstrated,
    bool PublicErrorBoundaryDemonstrated)
{
    public bool IsComplete =>
        HasSurvivingResidualOwner &&
        AllLiveOwnersTransferred &&
        AffectedBindingsRevoked &&
        SafeCleanupDemonstrated &&
        PublicErrorBoundaryDemonstrated;
}

/// <summary>
/// Serialized outer host invocation record (II-14 §§6, 8; T-PLAT-14).
/// A late success reaching a retired/failed invocation is rejected and never reopens the gate;
/// a UI retry never triggers an automatic replay of accepted storage effects.
/// </summary>
public sealed class HostInvocationRecord
{
    private readonly Lock _gate = new();

    public HostInvocationRecord(ulong invocationId, string operationName)
    {
        if (invocationId == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(invocationId), "InvocationId must be non-zero.");
        }
        InvocationId = invocationId;
        OperationName = operationName ?? string.Empty;
        GateState = HostResultGateState.Open;
    }

    public ulong InvocationId { get; }

    public string OperationName { get; }

    public HostResultGateState GateState { get; private set; }

    public object? DeliveredResult { get; private set; }

    public bool HasUncertainEffects { get; private set; }

    public string? FailureDetail { get; private set; }

    public int RejectedLateSuccessCount { get; private set; }

    /// <summary>UI timeout or reply loss never licenses automatic replay of accepted effects (T-PLAT-14).</summary>
    public bool AutomaticReplayPermitted => false;

    public bool TryDeliverSuccess(object result)
    {
        lock (_gate)
        {
            if (GateState != HostResultGateState.Open)
            {
                RejectedLateSuccessCount++;
                return false;
            }

            DeliveredResult = result;
            GateState = HostResultGateState.DeliveredBeforeRevocation;
            return true;
        }
    }

    public bool CloseByFailure(string detail, bool hasUncertainEffects)
    {
        lock (_gate)
        {
            if (GateState == HostResultGateState.DeliveredBeforeRevocation)
            {
                // Failure declared after completed delivery does not retroactively erase the delivered result (II-14 §6).
                return false;
            }

            GateState = HostResultGateState.ClosedByFailure;
            FailureDetail ??= detail;
            HasUncertainEffects |= hasUncertainEffects;
            return true;
        }
    }
}

/// <summary>
/// Supervisor failure declaration record kept separate from storage receipts (II-14 §8, T-PLAT-13).
/// Explicitly distinguishes a host failure decision/timeout from proof of worker death, I/O settlement, or rollback.
/// </summary>
public sealed record SupervisorFailureRecord
{
    public required FailureObservationKind ObservationKind { get; init; }

    public BrowserFailureRequestReason? ObservedFailureRequest { get; init; }

    public required string Detail { get; init; }

    public required DateTimeOffset ObservedAtUtc { get; init; }

    public required bool FailedCellStored { get; init; }

    public required bool CallerTerminationRequested { get; init; }

    public required bool BrokerTerminationRequested { get; init; }

    public required BrowserFailureExitKind SelectedExit { get; init; }

    public required bool RequestedReturnErrorDowngradedToEndSession { get; init; }

    /// <summary>A timeout, failure decision, or Worker.terminate() call never proves the worker died (T-PLAT-13).</summary>
    public bool ProvesWorkerDeath => false;

    /// <summary>A supervisor failure observation never proves pending I/O settled (II-14 §8, T-PLAT-13).</summary>
    public bool ProvesIoSettled => false;

    /// <summary>A supervisor failure observation never proves storage rollback occurred (T-PLAT-13).</summary>
    public bool ProvesRollback => false;
}

/// <summary>
/// Host-retained attempt metadata surviving caller or broker loss (II-14 §8, Figure F-163, T-PLAT-12, T-PLAT-13).
/// Tracks exact request/session/handle identity, ownership state transitions, quarantined arena status, and late receipts.
/// </summary>
public sealed class ResidualAttemptRecord
{
    private readonly Lock _gate = new();
    private readonly List<RequestOwnershipState> _stateHistory = [];
    private readonly List<string> _rejectedReceipts = [];

    public ResidualAttemptRecord(
        ulong attemptId,
        ulong mailboxIncarnationId,
        uint sessionGeneration,
        uint requestGeneration,
        BrokerHandle inputHandle,
        ulong fileIncarnation,
        string canonicalEntryKey,
        BrowserMailboxOp operation,
        ByteRange attemptedRange)
    {
        AttemptId = attemptId;
        MailboxIncarnationId = mailboxIncarnationId;
        SessionGeneration = sessionGeneration;
        RequestGeneration = requestGeneration;
        InputHandle = inputHandle;
        FileIncarnation = fileIncarnation;
        CanonicalEntryKey = canonicalEntryKey;
        Operation = operation;
        AttemptedRange = attemptedRange;
        OwnershipState = RequestOwnershipState.Idle;
        _stateHistory.Add(RequestOwnershipState.Idle);
    }

    public ulong AttemptId { get; }

    public ulong MailboxIncarnationId { get; }

    public uint SessionGeneration { get; }

    public uint RequestGeneration { get; }

    public BrokerHandle InputHandle { get; }

    public ulong FileIncarnation { get; }

    public string CanonicalEntryKey { get; }

    public BrowserMailboxOp Operation { get; }

    public ByteRange AttemptedRange { get; }

    public RequestOwnershipState OwnershipState { get; private set; }

    public bool ArenaQuarantined { get; private set; }

    public bool CallerParkedForTermination { get; internal set; }

    public TransferReceipt? SettledReceipt { get; private set; }

    public bool LateReceiptAppliedForCleanupOnly { get; private set; }

    public bool EffectUncertain =>
        OwnershipState is RequestOwnershipState.Residual or RequestOwnershipState.AbandonedSession or RequestOwnershipState.FailedCall &&
        SettledReceipt is null;

    public IReadOnlyList<RequestOwnershipState> StateHistory
    {
        get
        {
            lock (_gate)
            {
                return [.. _stateHistory];
            }
        }
    }

    public IReadOnlyList<string> RejectedReceipts
    {
        get
        {
            lock (_gate)
            {
                return [.. _rejectedReceipts];
            }
        }
    }

    public void TransitionTo(RequestOwnershipState next)
    {
        lock (_gate)
        {
            if (OwnershipState == next)
            {
                return;
            }
            if (!IsLegalF163Transition(OwnershipState, next))
            {
                throw new InvalidOperationException($"Illegal Figure F-163 ownership transition: {OwnershipState} -> {next}.");
            }
            OwnershipState = next;
            _stateHistory.Add(next);
            if (next is RequestOwnershipState.Residual or RequestOwnershipState.AbandonedSession or RequestOwnershipState.FailedCall)
            {
                ArenaQuarantined = true;
            }
        }
    }

    private static bool IsLegalF163Transition(RequestOwnershipState from, RequestOwnershipState to) => (from, to) switch
    {
        (RequestOwnershipState.Idle, RequestOwnershipState.Requested) => true,
        (RequestOwnershipState.Requested, RequestOwnershipState.Accepted) => true,
        (RequestOwnershipState.Requested, RequestOwnershipState.Done) => true, // Completion observed before Accepted was polled by caller
        (RequestOwnershipState.Requested, RequestOwnershipState.Residual) => true,
        (RequestOwnershipState.Accepted, RequestOwnershipState.Done) => true,
        (RequestOwnershipState.Accepted, RequestOwnershipState.Residual) => true,
        (RequestOwnershipState.Done, RequestOwnershipState.Idle) => true,
        (RequestOwnershipState.Done, RequestOwnershipState.Residual) => true,
        (RequestOwnershipState.Residual, RequestOwnershipState.AbandonedSession) => true,
        (RequestOwnershipState.Residual, RequestOwnershipState.FailedCall) => true,
        _ => false,
    };

    public void RecordLiveSettledReceipt(TransferReceipt receipt)
    {
        lock (_gate)
        {
            SettledReceipt = receipt;
        }
    }

    internal void RecordLateCleanupReceipt(TransferReceipt receipt)
    {
        lock (_gate)
        {
            SettledReceipt = receipt;
            LateReceiptAppliedForCleanupOnly = true;
        }
    }

    internal void RecordRejectedReceipt(string reason)
    {
        lock (_gate)
        {
            _rejectedReceipts.Add(reason);
        }
    }
}

/// <summary>Outcome of evaluating no-progress availability watchdog on <see cref="BrowserLifecycleSupervisor"/> (II-14 §8).</summary>
public enum NoProgressEvaluationOutcome
{
    NoOutstandingRequest,
    WithinAllowance,
    SuspendedNoBound,
    FailureDeclared,
    AlreadyFailed,
}

/// <summary>
/// Exception raised internally when the caller's <c>ResolveHostFailure</c> enters the <see cref="BrowserFailureExitKind.EndSession"/>
/// abandoned-cohort path (II-14 §8, T-PLAT-13). Distinct from a normal DAO/ADO public error return.
/// </summary>
public sealed class BrowserCohortAbandonedException : Exception
{
    public BrowserCohortAbandonedException()
        : base("Browser storage cohort ended via EndSession; caller has no normal or error return (II-14 §8).")
    {
    }

    public BrowserCohortAbandonedException(string message)
        : base(message)
    {
    }

    public BrowserCohortAbandonedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public BrowserCohortAbandonedException(SupervisorFailureRecord? failureRecord, ResidualAttemptRecord? attempt, string message)
        : base(message)
    {
        FailureRecord = failureRecord;
        Attempt = attempt;
    }

    public SupervisorFailureRecord? FailureRecord { get; }

    public ResidualAttemptRecord? Attempt { get; }
}

/// <summary>
/// Host lifecycle supervisor registered outside the caller and storage broker workers (II-14 §§4, 6, 8; F-160, F-163).
/// Sole writer of the sticky <c>Failed</c> cell (mailbox bytes 12–15). Tracks failure observations separately from
/// storage receipts, closes the host result gate, transitions in-flight attempts to <c>Residual</c> without
/// overwriting mailbox state/echoes or recycling the arena, and enforces <c>EndSession</c> vs gated <c>ReturnError</c>.
/// </summary>
public sealed class BrowserLifecycleSupervisor
{
    private readonly Lock _gate = new();
    private readonly List<BrowserFileSession> _sessions = [];
    private readonly List<HostInvocationRecord> _invocations = [];
    private readonly List<ResidualAttemptRecord> _attempts = [];
    private readonly List<FailureObserverSubscription> _failureObservers = [];
    private long _nextAttemptId;
    private long _nextInvocationId;

    private sealed class FailureObserverSubscription(
        BrowserLifecycleSupervisor supervisor,
        Action<SupervisorFailureRecord> callback) : IDisposable
    {
        private int _disposed;
        public Action<SupervisorFailureRecord> Callback { get; } = callback;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                supervisor.UnsubscribeFailureObserver(this);
            }
        }
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public static NoOpDisposable Instance { get; } = new();
        public void Dispose()
        {
        }
    }

    public BrowserLifecycleSupervisor(
        string callerWorkerId,
        string brokerWorkerId,
        BrowserMailbox mailbox,
        BrowserFaultProfile faultProfile)
    {
        if (string.IsNullOrWhiteSpace(callerWorkerId))
        {
            throw new ArgumentException("CallerWorkerId is required.", nameof(callerWorkerId));
        }
        if (string.IsNullOrWhiteSpace(brokerWorkerId))
        {
            throw new ArgumentException("BrokerWorkerId is required.", nameof(brokerWorkerId));
        }
        ArgumentNullException.ThrowIfNull(mailbox);
        ArgumentNullException.ThrowIfNull(faultProfile);

        CallerWorkerId = callerWorkerId;
        BrokerWorkerId = brokerWorkerId;
        Mailbox = mailbox;
        FaultProfile = faultProfile;
    }

    public string CallerWorkerId { get; }

    public string BrokerWorkerId { get; }

    public BrowserMailbox Mailbox { get; }

    public BrowserFaultProfile FaultProfile { get; }

    /// <summary>While the supervisor itself is suspended, no wall-clock no-progress detection bound is promised (II-14 §8).</summary>
    public bool IsSupervisorSuspended { get; set; }

    public bool IsSessionFailed
    {
        get
        {
            lock (_gate)
            {
                return FailureRecord is not null;
            }
        }
    }

    public SupervisorFailureRecord? FailureRecord { get; private set; }

    public Action? OnRequestCallerTermination { get; set; }

    public Action? OnRequestBrokerTermination { get; set; }

    public IReadOnlyList<ResidualAttemptRecord> RetainedAttempts
    {
        get
        {
            lock (_gate)
            {
                return [.. _attempts];
            }
        }
    }

    public void RegisterSession(BrowserFileSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (_gate)
        {
            if (FailureRecord is not null)
            {
                session.Revoke($"CohortAlreadyFailed:{FailureRecord.ObservationKind}");
            }
            _sessions.Add(session);
        }
    }

    /// <summary>
    /// Unregisters a short-lived disposed session (e.g. a reclaimed <c>WASM-SPILL</c> backing session) so the
    /// supervisor's live session list stays bounded across long query runs (<c>T-PLAT-16</c>).
    /// </summary>
    public bool UnregisterSession(BrowserFileSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (_gate)
        {
            return _sessions.Remove(session);
        }
    }

    /// <summary>
    /// Subscribe a deterministic cohort failure observer invoked whenever <see cref="DeclareFailure"/> triggers
    /// (for both <see cref="BrowserFailureExitKind.EndSession"/> and <see cref="BrowserFailureExitKind.ReturnError"/>;
    /// <c>W-10/browser-readers-only</c>, <c>WASM-BROKER-LOSS</c>). If failure was already declared, invokes
    /// <paramref name="onFailure"/> immediately outside the supervisor lock.
    /// </summary>
    public IDisposable RegisterFailureObserver(Action<SupervisorFailureRecord> onFailure)
    {
        ArgumentNullException.ThrowIfNull(onFailure);

        SupervisorFailureRecord? existing;
        FailureObserverSubscription? subscription = null;
        lock (_gate)
        {
            existing = FailureRecord;
            if (existing is null)
            {
                subscription = new FailureObserverSubscription(this, onFailure);
                _failureObservers.Add(subscription);
            }
        }

        if (existing is not null)
        {
            onFailure(existing);
            return NoOpDisposable.Instance;
        }

        return subscription!;
    }

    private void UnsubscribeFailureObserver(FailureObserverSubscription subscription)
    {
        lock (_gate)
        {
            _failureObservers.Remove(subscription);
        }
    }

    public HostInvocationRecord BeginHostInvocation(string operationName)
    {
        HostInvocationRecord record = new((ulong)Interlocked.Increment(ref _nextInvocationId), operationName);
        lock (_gate)
        {
            if (FailureRecord is not null)
            {
                record.CloseByFailure(FailureRecord.Detail, hasUncertainEffects: false);
            }
            _invocations.Add(record);
        }
        return record;
    }

    /// <summary>
    /// Pre-register an attempt outside the caller worker before publishing <c>Requested</c> (II-14 §8, T-PLAT-12).
    /// Ensures affected file and attempted range remain known if the caller dies mid-operation.
    /// </summary>
    public ResidualAttemptRecord RegisterAttemptBeforePublication(
        uint requestGeneration,
        BrokerHandle inputHandle,
        ulong fileIncarnation,
        string canonicalEntryKey,
        BrowserMailboxOp operation,
        ByteRange attemptedRange)
    {
        ResidualAttemptRecord attempt = new(
            (ulong)Interlocked.Increment(ref _nextAttemptId),
            Mailbox.MailboxIncarnationId,
            Mailbox.SessionGeneration,
            requestGeneration,
            inputHandle,
            fileIncarnation,
            canonicalEntryKey,
            operation,
            attemptedRange);

        lock (_gate)
        {
            _attempts.Add(attempt);
        }
        return attempt;
    }

    /// <summary>
    /// Poll the shared failure-request cell (bytes 4–7) independently of message delivery (II-14 §§6, 8).
    /// If a caller or broker recorded Transport or Protocol failure, declare sticky session failure.
    /// </summary>
    public bool PollControlState(
        BrowserFailureExitKind requestedExit = BrowserFailureExitKind.EndSession,
        ResidualOwnerTransferProof? transferProof = null)
    {
        BrowserFailureRequestReason requestReason = Mailbox.LoadFailureRequest();
        if (requestReason == BrowserFailureRequestReason.None)
        {
            return IsSessionFailed;
        }

        DeclareFailure(
            FailureObservationKind.FailureRequest,
            $"Observed atomic failure request '{requestReason}' in mailbox bytes 4–7.",
            requestedExit,
            transferProof);
        return true;
    }

    /// <summary>
    /// Evaluate no-progress allowance for an outstanding request (II-14 §8, T-PLAT-13).
    /// This is host availability policy, not proof of worker death, I/O settlement, or rollback.
    /// </summary>
    public NoProgressEvaluationOutcome EvaluateNoProgress(
        TimeSpan elapsedSinceLastProgress,
        BrowserFailureExitKind requestedExit = BrowserFailureExitKind.EndSession,
        ResidualOwnerTransferProof? transferProof = null)
    {
        lock (_gate)
        {
            if (FailureRecord is not null)
            {
                return NoProgressEvaluationOutcome.AlreadyFailed;
            }
            if (IsSupervisorSuspended)
            {
                return NoProgressEvaluationOutcome.SuspendedNoBound;
            }

            bool hasOutstanding = _attempts.Any(a => a.OwnershipState is RequestOwnershipState.Requested or RequestOwnershipState.Accepted);
            if (!hasOutstanding)
            {
                return NoProgressEvaluationOutcome.NoOutstandingRequest;
            }
            if (elapsedSinceLastProgress < FaultProfile.NoProgressAllowance)
            {
                return NoProgressEvaluationOutcome.WithinAllowance;
            }
        }

        DeclareFailure(
            FailureObservationKind.NoProgressExpiry,
            $"No-progress allowance ({FaultProfile.NoProgressAllowance.TotalMilliseconds:F0} ms) expired after {elapsedSinceLastProgress.TotalMilliseconds:F0} ms (availability policy only; proves neither worker death nor rollback).",
            requestedExit,
            transferProof);
        return NoProgressEvaluationOutcome.FailureDeclared;
    }

    /// <summary>
    /// Declare sticky cohort failure as sole writer of mailbox bytes 12–15 (II-14 §8, F-163, T-PLAT-13).
    /// Never overwrites mailbox request state (0–3), response echoes (64–79), or payload arena bytes.
    /// </summary>
    public SupervisorFailureRecord DeclareFailure(
        FailureObservationKind observationKind,
        string detail,
        BrowserFailureExitKind requestedExit = BrowserFailureExitKind.EndSession,
        ResidualOwnerTransferProof? transferProof = null)
    {
        Action? terminateCaller = null;
        Action? terminateBroker = null;
        Action<SupervisorFailureRecord>[] observers;
        SupervisorFailureRecord record;

        lock (_gate)
        {
            if (FailureRecord is not null)
            {
                return FailureRecord;
            }

            bool canUseReturnError =
                requestedExit == BrowserFailureExitKind.ReturnError &&
                FaultProfile.SupportsReturnErrorExit &&
                transferProof is { IsComplete: true };

            BrowserFailureExitKind selectedExit = canUseReturnError
                ? BrowserFailureExitKind.ReturnError
                : BrowserFailureExitKind.EndSession;

            bool downgraded = requestedExit == BrowserFailureExitKind.ReturnError && selectedExit == BrowserFailureExitKind.EndSession;
            BrowserFailureRequestReason observedReq = Mailbox.LoadFailureRequest();

            // 1. Store sticky Failed cell (bytes 12–15) and retire mailbox; NEVER alter bytes 0–3, 64–79, or arena.
            bool failedCellStored = Mailbox.MarkSessionFailedBySupervisor();

            // 2. Transition any in-flight or Residual attempts to Residual -> AbandonedSession or FailedCall (F-163).
            bool anyUncertain = false;
            foreach (ResidualAttemptRecord attempt in _attempts)
            {
                if (attempt.OwnershipState is RequestOwnershipState.Requested or RequestOwnershipState.Accepted or RequestOwnershipState.Done or RequestOwnershipState.Residual)
                {
                    if (attempt.OwnershipState != RequestOwnershipState.Residual)
                    {
                        attempt.TransitionTo(RequestOwnershipState.Residual);
                    }
                    attempt.TransitionTo(selectedExit == BrowserFailureExitKind.ReturnError
                        ? RequestOwnershipState.FailedCall
                        : RequestOwnershipState.AbandonedSession);
                    if (attempt.EffectUncertain)
                    {
                        anyUncertain = true;
                    }
                }
                else if (attempt.EffectUncertain)
                {
                    anyUncertain = true;
                }
            }

            // 3. Revoke cohort file/reload sessions so surviving callers cannot use expired leases or reload sources.
            foreach (BrowserFileSession session in _sessions)
            {
                session.Revoke($"SupervisorFailure:{observationKind}");
            }

            // 4. Close every open outer host invocation result gate.
            foreach (HostInvocationRecord invocation in _invocations)
            {
                invocation.CloseByFailure(detail, anyUncertain);
            }

            bool requestTerminations = selectedExit == BrowserFailureExitKind.EndSession;
            record = new SupervisorFailureRecord
            {
                ObservationKind = observationKind,
                ObservedFailureRequest = observedReq == BrowserFailureRequestReason.None ? null : observedReq,
                Detail = detail,
                ObservedAtUtc = TimeProvider.System.GetUtcNow(),
                FailedCellStored = failedCellStored,
                CallerTerminationRequested = requestTerminations,
                BrokerTerminationRequested = requestTerminations,
                SelectedExit = selectedExit,
                RequestedReturnErrorDowngradedToEndSession = downgraded,
            };
            FailureRecord = record;

            if (requestTerminations)
            {
                terminateCaller = OnRequestCallerTermination;
                terminateBroker = OnRequestBrokerTermination;
            }

            observers = _failureObservers.Count == 0
                ? []
                : _failureObservers.Select(static s => s.Callback).ToArray();
            _failureObservers.Clear();
        }

        // Propagate deterministic broker-loss faults to registered cohort observers (cooperating readers, leases, cursors)
        // outside the supervisor gate so observers can release Web Locks and drain cursors without deadlocking.
        // Isolate per-observer/hook exceptions so a failing observer never wedges sibling leases or skips termination hooks.
        List<Exception>? callbackExceptions = null;
        foreach (Action<SupervisorFailureRecord> observer in observers)
        {
            try
            {
                observer(record);
            }
            catch (Exception ex)
            {
                callbackExceptions ??= [];
                callbackExceptions.Add(ex);
            }
        }

        // Invoke termination hooks outside supervisor gate.
        if (terminateCaller is not null)
        {
            try
            {
                terminateCaller();
            }
            catch (Exception ex)
            {
                callbackExceptions ??= [];
                callbackExceptions.Add(ex);
            }
        }

        if (terminateBroker is not null)
        {
            try
            {
                terminateBroker();
            }
            catch (Exception ex)
            {
                callbackExceptions ??= [];
                callbackExceptions.Add(ex);
            }
        }

        if (callbackExceptions is { Count: > 0 })
        {
            throw new AggregateException("One or more broker-loss failure observers or termination hooks threw.", callbackExceptions);
        }

        return record;
    }

    /// <summary>
    /// Record a late valid receipt arriving after failure declaration (II-14 §§6, 8; T-PLAT-09, T-PLAT-14).
    /// Requires exact mailbox/session/request/handle identity match; settles residual cleanup bookkeeping ONLY
    /// and never reopens a closed host result gate.
    /// </summary>
    public bool TryRecordLateReceiptForResidualCleanup(
        ulong mailboxIncarnationId,
        uint sessionGeneration,
        uint requestGeneration,
        BrokerHandle echoedHandle,
        TransferReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        lock (_gate)
        {
            foreach (ResidualAttemptRecord attempt in _attempts)
            {
                bool handleMatches =
                    attempt.InputHandle.Slot == echoedHandle.Slot &&
                    attempt.InputHandle.Generation == echoedHandle.Generation &&
                    (echoedHandle.IsAbsent || attempt.InputHandle.SessionNonce == echoedHandle.SessionNonce);

                if (attempt.MailboxIncarnationId == mailboxIncarnationId &&
                    attempt.SessionGeneration == sessionGeneration &&
                    attempt.RequestGeneration == requestGeneration &&
                    handleMatches)
                {
                    if (attempt.OwnershipState is RequestOwnershipState.Residual or RequestOwnershipState.AbandonedSession or RequestOwnershipState.FailedCall &&
                        attempt.SettledReceipt is null)
                    {
                        attempt.RecordLateCleanupReceipt(receipt);
                        return true;
                    }
                    return false;
                }
            }

            // Stale or mismatched identity cannot settle another request's owners (II-14 §8).
            foreach (ResidualAttemptRecord attempt in _attempts)
            {
                if (attempt.OwnershipState is RequestOwnershipState.Residual or RequestOwnershipState.AbandonedSession or RequestOwnershipState.FailedCall)
                {
                    attempt.RecordRejectedReceipt(
                        $"Rejected mismatched late receipt (mailbox={mailboxIncarnationId}, sess={sessionGeneration}, req={requestGeneration}, handle={echoedHandle}).");
                }
            }
            return false;
        }
    }
}

/// <summary>Refusal reason from controlled close coordination (II-14 §8, II-09, WASM-CLOSE).</summary>
public enum BrowserCloseRefusal
{
    None,
    AncestorSelfWaitRefused,
    SessionAlreadyClosed,
    ReloadSourcesStillActive,
    CleanupErrorsObserved,
}

/// <summary>
/// Distinct close observations kept separate per II-14 §8 (handle close, Web Lock release, flush, discarded UI reply).
/// </summary>
public sealed record BrowserCloseObservation
{
    public required bool Succeeded { get; init; }

    public required BrowserCloseRefusal Refusal { get; init; }

    public string? RefusalReason { get; init; }

    public bool NewAdmissionStopped { get; init; }

    public bool AcceptedRequestsDrained { get; init; }

    public bool LateAcquisitionsSettled { get; init; }

    public bool ReloadSourcesEnded { get; init; }

    public bool FlushRequested { get; init; }

    public bool FlushObserved { get; init; }

    public bool HandleCloseObserved { get; init; }

    public bool LeaseReleaseObserved { get; init; }

    public bool DiscardedUiReplyObserved { get; init; }

    public IReadOnlyList<string> CleanupErrors { get; init; } = [];

    public IReadOnlyList<string> RemainingObligations { get; init; } = [];
}

/// <summary>
/// Controlled browser Close coordinator honoring II-09 ancestor/self-wait reentry refusal, accepted-work draining,
/// reload-source retention before lease release, and separate cleanup observations (II-14 §8, WASM-CLOSE).
/// </summary>
public static class BrowserCloseCoordinator
{
    public static BrowserCloseObservation ExecuteControlledClose(
        BrowserFileSession session,
        string? currentCallbackOwner = null,
        IReadOnlySet<string>? suspendedAncestorOwners = null,
        Action? drainAcceptedRequests = null,
        Action? settleLateAcquisitions = null,
        Func<BrowserOperationReceipt>? optionalExplicitFlush = null,
        Func<BrowserPrimitiveResult>? closeBackendHandle = null,
        Action? releaseLease = null,
        bool uiReplyDiscarded = false)
    {
        ArgumentNullException.ThrowIfNull(session);

        // II-09 / II-14 §8: Close inside a VBA callback must obey ancestor/self-wait refusal instead of sleeping,
        // whether identified by callback owner ID or by the session lease's owning ancestor ID.
        bool isSelfOrAncestorWait = suspendedAncestorOwners is not null && (
            (!string.IsNullOrEmpty(currentCallbackOwner) && suspendedAncestorOwners.Contains(currentCallbackOwner)) ||
            (session.Lease is CooperatingLockGrant grant && suspendedAncestorOwners.Contains(grant.OwnerId)));
        if (isSelfOrAncestorWait)
        {
            return new BrowserCloseObservation
            {
                Succeeded = false,
                Refusal = BrowserCloseRefusal.AncestorSelfWaitRefused,
                RefusalReason = "BrowserClose.AncestorSelfWaitRefused",
                RemainingObligations = ["Close deferred/refused because callback would wait on suspended ancestor owner (II-09, II-14 §8)."],
            };
        }

        if (session.IsClosed)
        {
            return new BrowserCloseObservation
            {
                Succeeded = false,
                Refusal = BrowserCloseRefusal.SessionAlreadyClosed,
                RefusalReason = "BrowserClose.AlreadyClosed",
            };
        }

        List<string> cleanupErrors = [];
        List<string> obligations = [];

        // 1. Stop new admission to the closing public binding.
        session.BeginClose();

        // 2. Drain already-accepted requests and settle any late acquisitions BEFORE handle close / lease release.
        bool drained = true;
        try
        {
            drainAcceptedRequests?.Invoke();
        }
        catch (Exception ex)
        {
            drained = false;
            cleanupErrors.Add($"DrainAcceptedRequests failed: {ex.Message}");
            obligations.Add("Accepted requests remain unsettled.");
        }

        bool lateSettled = true;
        try
        {
            settleLateAcquisitions?.Invoke();
        }
        catch (Exception ex)
        {
            lateSettled = false;
            cleanupErrors.Add($"SettleLateAcquisitions failed: {ex.Message}");
            obligations.Add("Late acquisition handle cleanup remains owed.");
        }

        // 3. Keep file lease until final request AND every permitted reload source under that lease have ended.
        if (session.ActiveRequestCount > 0 || session.RetainedReloadSourceCount > 0)
        {
            obligations.Add($"Retained lease held: ActiveRequests={session.ActiveRequestCount}, ReloadSources={session.RetainedReloadSourceCount}.");
            return new BrowserCloseObservation
            {
                Succeeded = false,
                Refusal = BrowserCloseRefusal.ReloadSourcesStillActive,
                RefusalReason = "BrowserClose.ActiveRequestsOrReloadSourcesRemain",
                NewAdmissionStopped = true,
                AcceptedRequestsDrained = drained && session.ActiveRequestCount == 0,
                LateAcquisitionsSettled = lateSettled,
                ReloadSourcesEnded = session.RetainedReloadSourceCount == 0,
                DiscardedUiReplyObserved = uiReplyDiscarded,
                CleanupErrors = cleanupErrors,
                RemainingObligations = obligations,
            };
        }

        // 4. Optional explicit flush (never implied by close).
        bool flushRequested = optionalExplicitFlush is not null;
        bool flushObserved = false;
        if (optionalExplicitFlush is not null)
        {
            try
            {
                BrowserOperationReceipt flushReceipt = optionalExplicitFlush();
                flushObserved = flushReceipt.Succeeded;
                if (!flushReceipt.Succeeded)
                {
                    cleanupErrors.Add($"ExplicitFlush failed: {flushReceipt.Detail ?? flushReceipt.ExceptionName}");
                    obligations.Add("Explicit flush durability unestablished.");
                }
            }
            catch (Exception ex)
            {
                cleanupErrors.Add($"ExplicitFlush threw: {ex.Message}");
                obligations.Add("Explicit flush threw before settlement.");
            }
        }

        // 5. Close backend handle (distinct from lease release and flush).
        bool handleClosed = false;
        if (closeBackendHandle is not null)
        {
            try
            {
                BrowserPrimitiveResult closeResult = closeBackendHandle();
                handleClosed = closeResult.Succeeded;
                if (!closeResult.Succeeded)
                {
                    cleanupErrors.Add($"HandleClose failed: {closeResult.Detail ?? closeResult.ExceptionName}");
                    obligations.Add("Backend handle close failed.");
                }
            }
            catch (Exception ex)
            {
                cleanupErrors.Add($"HandleClose threw: {ex.Message}");
                obligations.Add("Backend handle close threw.");
            }
        }
        else
        {
            handleClosed = true;
        }

        // 6. Release file lease (distinct from handle close).
        bool leaseReleased = false;
        try
        {
            if (releaseLease is not null)
            {
                releaseLease();
                if (session.Lease is { IsHeld: true })
                {
                    cleanupErrors.Add("Custom releaseLease delegate completed without releasing the session's active lease.");
                    obligations.Add("File lease remains held.");
                    leaseReleased = false;
                }
                else
                {
                    leaseReleased = true;
                }
            }
            else if (session.Lease is { } sessionLease)
            {
                sessionLease.Release();
                leaseReleased = !sessionLease.IsHeld;
            }
            else
            {
                leaseReleased = true;
            }
        }
        catch (Exception ex)
        {
            cleanupErrors.Add($"LeaseRelease failed: {ex.Message}");
            obligations.Add("File lease release failed.");
        }

        if (cleanupErrors.Count == 0)
        {
            session.MarkClosed();
        }

        return new BrowserCloseObservation
        {
            Succeeded = cleanupErrors.Count == 0,
            Refusal = cleanupErrors.Count == 0 ? BrowserCloseRefusal.None : BrowserCloseRefusal.CleanupErrorsObserved,
            RefusalReason = cleanupErrors.Count == 0 ? null : "BrowserClose.CleanupErrorsObserved",
            NewAdmissionStopped = true,
            AcceptedRequestsDrained = drained,
            LateAcquisitionsSettled = lateSettled,
            ReloadSourcesEnded = true,
            FlushRequested = flushRequested,
            FlushObserved = flushObserved,
            HandleCloseObserved = handleClosed,
            LeaseReleaseObserved = leaseReleased,
            DiscardedUiReplyObserved = uiReplyDiscarded,
            CleanupErrors = cleanupErrors,
            RemainingObligations = obligations,
        };
    }
}
