using System.Collections.Concurrent;
using System.Text;

namespace CalcDb.Storage.Browser;

/// <summary>Result of asynchronous namespace acquisition inside <see cref="IBrowserNamespaceBackend"/> (II-14 §5).</summary>
public sealed record BrowserNamespaceOpenResult(
    bool Succeeded,
    EntryBinding? Binding,
    IBrowserSyncHandleBackend? BackendHandle,
    bool ExistedBefore,
    int? NativeCauseCode = null,
    string? ExceptionName = null,
    string? FailureDetail = null);

/// <summary>
/// Asynchronous browser OPFS / namespace acquisition abstraction consumed exclusively by <see cref="BrowserStorageBroker"/>
/// (II-14 §§4, 5). Never invoked on a blocked caller worker's event loop.
/// </summary>
public interface IBrowserNamespaceBackend
{
    BrowserVerificationOrigin VerificationOrigin { get; }

    Task<BrowserNamespaceOpenResult> AcquireEntryAsync(
        string canonicalEntryKey,
        string originalRequestedPath,
        BrowserAccessRights requestedRights,
        bool createIfAbsent,
        bool exclusiveCreate,
        AcquisitionAttempt attempt,
        CancellationToken cancellation);
}

/// <summary>Deterministic broker interruption points for WASM-BROKER-LOSS / T-PLAT-13 testing.</summary>
public enum BrokerKillCut
{
    None,
    BeforeClaim,
    AfterClaimBeforePrimitive,
    AfterPrimitiveBeforePublishDone,
    AfterPublishDone,
    NoErrorEventKill,
}

/// <summary>
/// Deterministic, fault-injectable in-memory browser handle backend for constructed-model testing
/// (II-14 §§6, 7; T-PLAT-04..14, T-PLAT-19). Explicitly marked <see cref="BrowserVerificationOrigin.ConstructedModel"/>.
/// </summary>
public sealed class InMemoryBrowserBackend : IBrowserSyncHandleBackend
{
    private readonly Lock _gate = new();
    private byte[] _data;
    private ulong _length;
    private ulong _incarnation = 1;
    private bool _closed;

    public InMemoryBrowserBackend(
        string backendHandleId,
        ReadOnlySpan<byte> initialBytes = default,
        string modeRequested = "readwrite",
        string? modeEffective = null)
    {
        if (string.IsNullOrWhiteSpace(backendHandleId))
        {
            throw new ArgumentException("BackendHandleId is required.", nameof(backendHandleId));
        }

        BrowserAdmissionDecision modeCheck = BrowserAdmissionPolicy.ValidateRequestedHandleMode(modeRequested, modeEffective ?? modeRequested);
        if (!modeCheck.IsAdmitted)
        {
            throw new InvalidOperationException($"{modeCheck.RefusalReason}: {modeCheck.Detail}");
        }

        BackendHandleId = backendHandleId;
        ModeRequested = modeRequested;
        ModeEffective = modeEffective ?? modeRequested;
        _data = initialBytes.ToArray();
        _length = (ulong)_data.Length;
    }

    public string BackendHandleId { get; }

    public BrowserVerificationOrigin VerificationOrigin => BrowserVerificationOrigin.ConstructedModel;

    public string ModeRequested { get; }

    public string ModeEffective { get; }

    public bool IsClosed
    {
        get
        {
            lock (_gate)
            {
                return _closed;
            }
        }
    }

    public ulong CurrentIncarnation
    {
        get
        {
            lock (_gate)
            {
                return _incarnation;
            }
        }
    }

    public int ReadCalls { get; private set; }

    public int WriteCalls { get; private set; }

    public int FlushCalls { get; private set; }

    public int TruncateCalls { get; private set; }

    public int CloseCalls { get; private set; }

    /// <summary>Optional fault hooks for testing short transfers, exceptions, quota exhaustion, etc.</summary>
    public Func<ulong, int, BrowserPrimitiveResult?>? ReadFaultHook { get; set; }

    public Func<ulong, ReadOnlyMemory<byte>, BrowserPrimitiveResult?>? WriteFaultHook { get; set; }

    public Func<ulong, BrowserPrimitiveResult?>? TruncateFaultHook { get; set; }

    public Func<BrowserPrimitiveResult?>? FlushFaultHook { get; set; }

    public Func<BrowserPrimitiveResult?>? CloseFaultHook { get; set; }

    public byte[] SnapshotBytes()
    {
        lock (_gate)
        {
            byte[] copy = new byte[_length];
            Array.Copy(_data, 0, copy, 0, (int)_length);
            return copy;
        }
    }

    /// <summary>Simulate entry removal and recreation at the same path (advances incarnation; T-PLAT-19).</summary>
    public ulong SimulateRemoveAndRecreate(ReadOnlySpan<byte> replacementBytes)
    {
        lock (_gate)
        {
            _data = replacementBytes.ToArray();
            _length = (ulong)_data.Length;
            _incarnation++;
            return _incarnation;
        }
    }

    /// <summary>Simulate an unauthorized same-origin writer bypassing cooperating locks (T-PLAT-19).</summary>
    public void SimulateUnauthorizedBypassWrite(ulong offset, ReadOnlySpan<byte> bytes)
    {
        lock (_gate)
        {
            int end = checked((int)(offset + (ulong)bytes.Length));
            EnsureCapacityLocked(end);
            bytes.CopyTo(_data.AsSpan((int)offset, bytes.Length));
            if ((ulong)end > _length)
            {
                _length = (ulong)end;
            }
        }
    }

    public BrowserPrimitiveResult Read(ulong offset, Span<byte> destination)
    {
        lock (_gate)
        {
            ReadCalls++;
            if (_closed)
            {
                return BrowserPrimitiveResult.Failure(BrowserReceiptTranslator.CauseSessionRevoked, "InvalidStateError", "Handle is closed.");
            }
            if (ReadFaultHook?.Invoke(offset, destination.Length) is { } fault)
            {
                return fault;
            }
            if (offset >= _length || destination.Length == 0)
            {
                return BrowserPrimitiveResult.OkTransfer(0, _length);
            }

            ulong available = _length - offset;
            int toCopy = (int)Math.Min((ulong)destination.Length, available);
            _data.AsSpan((int)offset, toCopy).CopyTo(destination[..toCopy]);
            // Short read intentionally does NOT zero-fill destination[toCopy..] (II-14 §7, F-162).
            return BrowserPrimitiveResult.OkTransfer((ulong)toCopy, _length);
        }
    }

    public BrowserPrimitiveResult Write(ulong offset, ReadOnlySpan<byte> source)
    {
        lock (_gate)
        {
            WriteCalls++;
            if (_closed)
            {
                return BrowserPrimitiveResult.Failure(BrowserReceiptTranslator.CauseSessionRevoked, "InvalidStateError", "Handle is closed.");
            }
            if (string.Equals(ModeEffective, "read-only", StringComparison.OrdinalIgnoreCase))
            {
                return BrowserPrimitiveResult.Failure(BrowserReceiptTranslator.CausePermissionDenied, "NoModificationAllowedError", "Write prohibited on read-only handle.");
            }
            if (WriteFaultHook is not null)
            {
                BrowserPrimitiveResult? fault = WriteFaultHook(offset, source.ToArray());
                if (fault is not null)
                {
                    // If a fault hook simulated a partial write with a reported count, write those bytes to the backing store
                    // so tests can inspect exact file bytes and suffix continuation behavior.
                    if (fault.Succeeded && fault.RawByteCount is { } partial && partial > 0 && partial <= (ulong)source.Length)
                    {
                        int partialLen = checked((int)partial);
                        int partialEnd = checked((int)(offset + partial));
                        EnsureCapacityLocked(partialEnd);
                        source[..partialLen].CopyTo(_data.AsSpan((int)offset, partialLen));
                        if ((ulong)partialEnd > _length)
                        {
                            _length = (ulong)partialEnd;
                        }
                    }
                    return fault;
                }
            }

            int end = checked((int)(offset + (ulong)source.Length));
            EnsureCapacityLocked(end);
            source.CopyTo(_data.AsSpan((int)offset, source.Length));
            if ((ulong)end > _length)
            {
                _length = (ulong)end;
            }
            return BrowserPrimitiveResult.OkTransfer((ulong)source.Length, _length);
        }
    }

    public BrowserPrimitiveResult Flush()
    {
        lock (_gate)
        {
            FlushCalls++;
            if (_closed)
            {
                return BrowserPrimitiveResult.Failure(BrowserReceiptTranslator.CauseSessionRevoked, "InvalidStateError", "Handle is closed.");
            }
            if (FlushFaultHook?.Invoke() is { } fault)
            {
                return fault;
            }
            return BrowserPrimitiveResult.OkOperation(_length);
        }
    }

    public BrowserPrimitiveResult GetSize()
    {
        lock (_gate)
        {
            if (_closed)
            {
                return BrowserPrimitiveResult.Failure(BrowserReceiptTranslator.CauseSessionRevoked, "InvalidStateError", "Handle is closed.");
            }
            return BrowserPrimitiveResult.OkOperation(_length);
        }
    }

    public BrowserPrimitiveResult Truncate(ulong newSize)
    {
        lock (_gate)
        {
            TruncateCalls++;
            if (_closed)
            {
                return BrowserPrimitiveResult.Failure(BrowserReceiptTranslator.CauseSessionRevoked, "InvalidStateError", "Handle is closed.");
            }
            if (string.Equals(ModeEffective, "read-only", StringComparison.OrdinalIgnoreCase))
            {
                return BrowserPrimitiveResult.Failure(BrowserReceiptTranslator.CausePermissionDenied, "NoModificationAllowedError", "Truncate prohibited on read-only handle.");
            }
            if (TruncateFaultHook?.Invoke(newSize) is { } fault)
            {
                return fault;
            }

            int target = checked((int)newSize);
            if (newSize > _length)
            {
                EnsureCapacityLocked(target);
                _data.AsSpan((int)_length, target - (int)_length).Clear();
            }
            _length = newSize;
            return BrowserPrimitiveResult.OkOperation(_length);
        }
    }

    public BrowserPrimitiveResult Close()
    {
        lock (_gate)
        {
            CloseCalls++;
            if (CloseFaultHook?.Invoke() is { } fault)
            {
                return fault;
            }
            _closed = true;
            return BrowserPrimitiveResult.OkOperation(_length);
        }
    }

    public void Dispose() => Close();

    private void EnsureCapacityLocked(int required)
    {
        if (required <= _data.Length)
        {
            return;
        }
        int nextSize = Math.Max(required, Math.Max(4096, _data.Length * 2));
        Array.Resize(ref _data, nextSize);
    }
}

/// <summary>
/// Event-driven dedicated storage broker executing <c>OnBrokerWake</c> over a fixed <see cref="BrowserMailbox"/>
/// (II-14 §§4–8, F-160, F-161, T-PLAT-05, 07, 08, 09, 12, 13).
/// Never invokes CalcVBA, never blocks its event loop waiting on its own async acquisition, claims each requested
/// generation once, echoes its claimed identity (never rereads mutable request slots), and serializes effects per handle.
/// </summary>
public sealed class BrowserStorageBroker
{
    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<uint, Lock> _perSlotLocks = new();
    private readonly List<AcquisitionAttempt> _acquisitions = [];
    private readonly List<Task> _pendingAsyncContinuations = [];
    private long _nextAcquisitionAttemptId;
    private long _nextBrokerRequestId;
    private uint _acknowledgedCancellationGeneration;
    private int _isDead;

    public BrowserStorageBroker(
        BrowserMailbox mailbox,
        BrowserMount mount,
        BrokerHandleTable handleTable,
        BrowserFaultProfile faultProfile,
        IBrowserNamespaceBackend? namespaceBackend = null,
        BrowserLifecycleSupervisor? supervisor = null,
        ulong maxFormatExtent = ulong.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(mailbox);
        ArgumentNullException.ThrowIfNull(mount);
        ArgumentNullException.ThrowIfNull(handleTable);
        ArgumentNullException.ThrowIfNull(faultProfile);

        Mailbox = mailbox;
        Mount = mount;
        HandleTable = handleTable;
        FaultProfile = faultProfile;
        NamespaceBackend = namespaceBackend;
        Supervisor = supervisor;
        MaxFormatExtent = maxFormatExtent;
    }

    public BrowserMailbox Mailbox { get; }

    public BrowserMount Mount { get; }

    public BrokerHandleTable HandleTable { get; }

    public BrowserFaultProfile FaultProfile { get; }

    public IBrowserNamespaceBackend? NamespaceBackend { get; }

    public BrowserLifecycleSupervisor? Supervisor { get; }

    public ulong MaxFormatExtent { get; }

    /// <summary>Controlled fault-injection cut point for WASM-BROKER-LOSS / T-PLAT-13 tests.</summary>
    public BrokerKillCut KillCut { get; set; } = BrokerKillCut.None;

    /// <summary>Optional hook invoked right after claiming Requested -> Accepted (useful for race / cancellation tests).</summary>
    public Action<BrowserMailboxRequestFields>? OnAfterClaimForTest { get; set; }

    /// <summary>Optional hook invoked right before publishing Done (useful for Failure-races-Done tests; T-PLAT-09).</summary>
    public Action<BrowserMailboxRequestFields>? OnBeforePublishDoneForTest { get; set; }

    public bool IsKilled => Volatile.Read(ref _isDead) != 0;

    public int DuplicateWakesIgnored { get; private set; }

    public int StaleOrWrongSessionWakesIgnored { get; private set; }

    public int ClaimedRequestsCount { get; private set; }

    public IReadOnlyList<AcquisitionAttempt> RecordedAcquisitions
    {
        get
        {
            lock (_gate)
            {
                return [.. _acquisitions];
            }
        }
    }

    /// <summary>Advance the broker's acknowledged cancellation baseline when a new outer admitted call starts (II-14 §8).</summary>
    public void AcknowledgeCancellationBaseline(uint cancellationGeneration) =>
        _acknowledgedCancellationGeneration = cancellationGeneration;

    /// <summary>Simulate abrupt worker kill (browser-level kill with or without error event; T-PLAT-13).</summary>
    public void KillBroker() => Interlocked.Exchange(ref _isDead, 1);

    /// <summary>Wait for any in-flight asynchronous broker continuations (used during controlled Close drain).</summary>
    public void DrainAsyncContinuations(TimeSpan timeout)
    {
        Task[] snapshot;
        lock (_gate)
        {
            snapshot = [.. _pendingAsyncContinuations];
        }
        if (snapshot.Length > 0)
        {
            Task.WaitAll(snapshot, timeout);
        }
    }

    /// <summary>
    /// Exact <c>OnBrokerWake(mailbox, announced_generation)</c> dispatch (II-14 §6).
    /// Duplicate wake hints for the same generation never execute twice; stale wakes are ignored;
    /// failed/failure-requested sessions retain state without mutating the mailbox.
    /// </summary>
    public bool OnBrokerWake(BrowserMailbox mailbox, uint announcedSessionGeneration, uint announcedRequestGeneration)
    {
        ArgumentNullException.ThrowIfNull(mailbox);

        if (IsKilled || KillCut == BrokerKillCut.NoErrorEventKill)
        {
            KillBroker();
            return false;
        }

        if (!ReferenceEquals(mailbox, Mailbox) ||
            mailbox.MailboxIncarnationId != Mailbox.MailboxIncarnationId ||
            announcedSessionGeneration != Mailbox.SessionGeneration)
        {
            StaleOrWrongSessionWakesIgnored++;
            return false;
        }

        if (Mailbox.LoadSessionFailure() == BrowserSessionFailureState.Failed ||
            Mailbox.LoadFailureRequest() != BrowserFailureRequestReason.None)
        {
            return false;
        }

        if (KillCut == BrokerKillCut.BeforeClaim)
        {
            KillBroker();
            return false;
        }

        if (!Mailbox.TryBrokerClaimRequested(announcedSessionGeneration, announcedRequestGeneration, out BrowserMailboxRequestFields claimed))
        {
            DuplicateWakesIgnored++;
            return false;
        }

        ClaimedRequestsCount++;
        OnAfterClaimForTest?.Invoke(claimed);

        if (KillCut == BrokerKillCut.AfterClaimBeforePrimitive)
        {
            KillBroker();
            return false;
        }

        // Validate protocol version, reserved context, and operation before any file effect (T-PLAT-07).
        if (claimed.ProtocolVersion != BrowserMailbox.CurrentProtocolVersion || claimed.ReservedContext != 0)
        {
            PublishPreSubmissionRejection(claimed, BrowserReceiptTranslator.CauseAdapterViolation);
            return true;
        }

        if (claimed.Operation == BrowserMailboxOp.AcquireHandle)
        {
            StartAsyncAcquisition(claimed);
            return true;
        }

        // Check atomic cancellation before starting a synchronous file effect (II-14 §8, WASM-CANCEL).
        // Cleanup CloseHandle is exempt so a prior call's cancellation never blocks releasing handles (WASM-CLOSE).
        if (claimed.Operation != BrowserMailboxOp.CloseHandle &&
            Mailbox.LoadCancellationGeneration() > _acknowledgedCancellationGeneration)
        {
            PublishPreSubmissionCancelled(claimed);
            return true;
        }

        ExecuteSynchronousOperation(claimed);
        return true;
    }

    private void StartAsyncAcquisition(BrowserMailboxRequestFields claimed)
    {
        // Acquisition requests must carry the absent input-handle sentinel (0, 0); acquired handle returns in bytes 120–127 (F-161, T-PLAT-07).
        if (claimed.HandleSlot != 0 || claimed.HandleGeneration != 0)
        {
            PublishPreSubmissionRejection(claimed, BrowserReceiptTranslator.CauseAdapterViolation);
            return;
        }
        if (claimed.PayloadDescriptor == 0 || claimed.PayloadDescriptor > (uint)Mailbox.ArenaCapacity)
        {
            PublishPreSubmissionRejection(claimed, BrowserReceiptTranslator.CauseRangeOverflow);
            return;
        }

        string requestedPath = Encoding.UTF8.GetString(Mailbox.ReadArenaPayload((int)claimed.PayloadDescriptor));
        bool createIfAbsent = (claimed.Flags & BrowserMailboxRequestOptions.CreateIfAbsent) != 0;
        bool exclusiveCreate = (claimed.Flags & BrowserMailboxRequestOptions.ExclusiveCreate) != 0;
        BrowserAccessRights requestedRights = (claimed.Flags & BrowserMailboxRequestOptions.ReadOnly) != 0
            ? BrowserAccessRights.ReadOnly
            : (createIfAbsent ? BrowserAccessRights.CreateAndReadWrite : BrowserAccessRights.ReadWrite);

        BrowserPathResolutionResult resolution = Mount.ResolvePath(requestedPath, forCreate: createIfAbsent);
        if (!resolution.IsAdmitted || resolution.CanonicalEntryKey is null)
        {
            PublishPreSubmissionRejection(claimed, BrowserReceiptTranslator.CausePermissionDenied);
            return;
        }
        if (requestedRights > resolution.AdmittedRights)
        {
            PublishPreSubmissionRejection(claimed, BrowserReceiptTranslator.CausePermissionDenied);
            return;
        }
        if (NamespaceBackend is null)
        {
            PublishPreSubmissionRejection(claimed, BrowserReceiptTranslator.CauseBackendException);
            return;
        }

        ulong attemptId = (ulong)Interlocked.Increment(ref _nextAcquisitionAttemptId);
        if (!HandleTable.TryReserveSlot(attemptId, out BrokerHandleReservation? reservation, out _) || reservation is null)
        {
            PublishPreSubmissionRejection(claimed, BrowserReceiptTranslator.CauseQuotaExceeded);
            return;
        }

        AcquisitionAttempt attempt = new(attemptId, requestedPath, requestedRights, createIfAbsent, reservation);
        lock (_gate)
        {
            _acquisitions.Add(attempt);
        }

        uint cancelGenAtStart = Mailbox.LoadCancellationGeneration();
        bool alreadyCancelledBeforeStart = cancelGenAtStart > _acknowledgedCancellationGeneration;

        // Start exactly one owned async continuation and immediately return to broker event loop (II-14 §§4, 6; T-PLAT-05).
        Task continuation = Task.Run(async () =>
        {
            try
            {
                attempt.BeginLookup();

                // Check cancellation BEFORE issuing getFileHandle(create=true) so pre-call cancellation preserves KnownAbsent (II-14 §5).
                if (alreadyCancelledBeforeStart || Mailbox.LoadCancellationGeneration() != cancelGenAtStart)
                {
                    attempt.RequestCancel("Cancelled before async backend acquisition.");
                    HandleTable.ReleaseReservation(reservation);
                    PublishAcquisitionOutcome(claimed, attempt, BrowserMailboxTerminalStatus.Cancelled, 0, BrokerHandle.Absent);
                    return;
                }

                if (createIfAbsent)
                {
                    attempt.RecordCreationRequested();
                }

                BrowserNamespaceOpenResult openResult = await NamespaceBackend.AcquireEntryAsync(
                    resolution.CanonicalEntryKey,
                    requestedPath,
                    requestedRights,
                    createIfAbsent,
                    exclusiveCreate,
                    attempt,
                    CancellationToken.None);

                // Re-check session failure and cancellation after await (II-14 §§5, 6).
                bool cancelledAfterAwait = Mailbox.LoadCancellationGeneration() != cancelGenAtStart;
                bool sessionFailed = Mailbox.LoadSessionFailure() == BrowserSessionFailureState.Failed ||
                                     Mailbox.LoadFailureRequest() != BrowserFailureRequestReason.None;

                if (!openResult.Succeeded || openResult.Binding is null || openResult.BackendHandle is null)
                {
                    attempt.MarkFailed(openResult.FailureDetail ?? "Backend acquisition failed.");
                    HandleTable.ReleaseReservation(reservation);
                    if (!sessionFailed)
                    {
                        PublishAcquisitionOutcome(
                            claimed,
                            attempt,
                            cancelledAfterAwait ? BrowserMailboxTerminalStatus.Cancelled : BrowserMailboxTerminalStatus.Failed,
                            openResult.NativeCauseCode ?? BrowserReceiptTranslator.MapExceptionCause(openResult.ExceptionName),
                            BrokerHandle.Absent);
                    }
                    return;
                }

                attempt.RecordEntryObserved(openResult.Binding, openResult.ExistedBefore);

                if (cancelledAfterAwait || sessionFailed)
                {
                    // Late acquired handle MUST still be owned and explicitly closed before settling (II-14 §5, WASM-OPEN).
                    attempt.RequestCancel(sessionFailed ? "Session failed during async acquisition." : "Cancelled while async acquisition was in flight.");
                    BrokerHandle tempToken = new(HandleTable.SessionNonce, reservation.Slot, 0);
                    attempt.RecordHandleAcquired(tempToken);
                    attempt.SettleCleanup(() => openResult.BackendHandle.Close(), "Closed late acquired backend handle after cancellation/failure.");
                    HandleTable.ReleaseReservation(reservation);

                    if (!sessionFailed)
                    {
                        PublishAcquisitionOutcome(claimed, attempt, BrowserMailboxTerminalStatus.Cancelled, 0, BrokerHandle.Absent);
                    }
                    return;
                }

                // Bind into pre-reserved slot; if anything fails unexpectedly, close backend handle so it never leaks (II-14 §5).
                BrokerHandle acquiredHandle;
                try
                {
                    acquiredHandle = HandleTable.BindReservedSlot(reservation, openResult.Binding, openResult.BackendHandle);
                }
                catch
                {
                    attempt.MarkFailed("Handle table insertion failed unexpectedly.", cleanupOwed: true);
                    attempt.SettleCleanup(() => openResult.BackendHandle.Close(), "Closed backend handle after table insertion failure.");
                    HandleTable.ReleaseReservation(reservation);
                    PublishAcquisitionOutcome(claimed, attempt, BrowserMailboxTerminalStatus.Failed, BrowserReceiptTranslator.CauseBackendException, BrokerHandle.Absent);
                    return;
                }

                attempt.RecordHandleAcquired(acquiredHandle);
                bool published = PublishAcquisitionOutcome(claimed, attempt, BrowserMailboxTerminalStatus.Complete, 0, acquiredHandle);
                if (published)
                {
                    attempt.MarkPublished();
                }
                else
                {
                    // Publication failed or session died before Done: retire handle and close backend handle so nothing leaks (II-14 §5).
                    HandleTable.TryRetireHandle(acquiredHandle, out _);
                    attempt.MarkFailed("Session failed or broker stopped before acquisition publication.", cleanupOwed: true);
                    attempt.SettleCleanup(() => openResult.BackendHandle.Close(), "Closed acquired backend handle after failed publication.");
                }
            }
            catch (Exception ex)
            {
                attempt.MarkFailed($"Async acquisition threw {ex.GetType().Name}: {ex.Message}");
                HandleTable.ReleaseReservation(reservation);
                if (Mailbox.LoadSessionFailure() == BrowserSessionFailureState.Live)
                {
                    PublishAcquisitionOutcome(claimed, attempt, BrowserMailboxTerminalStatus.Failed, BrowserReceiptTranslator.CauseBackendException, BrokerHandle.Absent);
                }
            }
        });

        lock (_gate)
        {
            _pendingAsyncContinuations.RemoveAll(static t => t.IsCompleted);
            _pendingAsyncContinuations.Add(continuation);
        }
    }

    private bool PublishAcquisitionOutcome(
        BrowserMailboxRequestFields claimed,
        AcquisitionAttempt attempt,
        BrowserMailboxTerminalStatus status,
        int nativeCause,
        BrokerHandle acquiredHandle)
    {
        if (IsKilled)
        {
            return false;
        }
        OnBeforePublishDoneForTest?.Invoke(claimed);

        if (Mailbox.LoadSessionFailure() == BrowserSessionFailureState.Failed)
        {
            // Session failed before publication: retain attempt evidence, do not corrupt or overwrite mailbox.
            return false;
        }

        // Echo absent input handle (0,0) at bytes 72–79; return acquired handle (slot, gen) at bytes 120–127 (F-161).
        BrowserMailboxResponseIndicators flags = status == BrowserMailboxTerminalStatus.Complete && !acquiredHandle.IsAbsent
            ? BrowserMailboxResponseIndicators.ResultIsAcquiredHandle
            : BrowserMailboxResponseIndicators.None;

        ulong packedResult = flags != BrowserMailboxResponseIndicators.None
            ? BrowserMailbox.PackHandlePair(acquiredHandle.Slot, acquiredHandle.Generation)
            : 0UL;

        BrowserMailboxResponseFields response = new(
            EchoedRequestGeneration: claimed.RequestGeneration,
            EchoedSessionGeneration: claimed.SessionGeneration,
            EchoedHandleSlot: claimed.HandleSlot,
            EchoedHandleGeneration: claimed.HandleGeneration,
            TerminalStatus: status,
            NativeCauseCode: nativeCause,
            RawBackendByteCount: 0,
            ProvedPrefixBytes: 0,
            ResponseFlags: flags,
            PossibleEffect: null,
            OperationResultOrHandlePacked: packedResult);

        _ = attempt;
        return Mailbox.TryBrokerPublishDone(in response, ReadOnlySpan<byte>.Empty);
    }

    private void ExecuteSynchronousOperation(BrowserMailboxRequestFields claimed)
    {
        BrokerHandle requestedHandle = new(HandleTable.SessionNonce, claimed.HandleSlot, claimed.HandleGeneration);
        if (!HandleTable.TryAcquireReference(requestedHandle, out BrokerHandleEntry? entry) || entry is null)
        {
            PublishPreSubmissionRejection(claimed, BrowserReceiptTranslator.CauseSessionRevoked);
            return;
        }

        Lock slotLock = _perSlotLocks.GetOrAdd(claimed.HandleSlot, static _ => new Lock());
        try
        {
            // Serialize overlapping effects on each retained handle (II-14 §6).
            lock (slotLock)
            {
                switch (claimed.Operation)
                {
                    case BrowserMailboxOp.Read:
                        ExecuteRead(claimed, entry);
                        break;
                    case BrowserMailboxOp.Write:
                        ExecuteWrite(claimed, entry);
                        break;
                    case BrowserMailboxOp.Flush:
                        ExecuteFlush(claimed, entry);
                        break;
                    case BrowserMailboxOp.GetExtent:
                        ExecuteGetExtent(claimed, entry);
                        break;
                    case BrowserMailboxOp.Truncate:
                        ExecuteTruncate(claimed, entry);
                        break;
                    case BrowserMailboxOp.CloseHandle:
                        ExecuteCloseHandle(claimed, entry);
                        break;
                    default:
                        PublishPreSubmissionRejection(claimed, BrowserReceiptTranslator.CauseAdapterViolation);
                        break;
                }
            }
        }
        finally
        {
            HandleTable.ReleaseReference(entry);
        }
    }

    private void ExecuteRead(BrowserMailboxRequestFields claimed, BrokerHandleEntry entry)
    {
        if (claimed.RequestedByteCount > (uint)Mailbox.ArenaCapacity)
        {
            PublishPreSubmissionRejection(claimed, BrowserReceiptTranslator.CauseRangeOverflow);
            return;
        }

        BrowserRangeValidation rangeCheck = BrowserReceiptTranslator.ValidateRange(claimed.FileOffset, claimed.RequestedByteCount, MaxFormatExtent);
        if (!rangeCheck.IsValid)
        {
            PublishPreSubmissionRejection(claimed, BrowserReceiptTranslator.CauseRangeOverflow);
            return;
        }

        byte[] readBuffer = claimed.RequestedByteCount > 0 ? new byte[claimed.RequestedByteCount] : [];
        BrowserPrimitiveResult raw;
        try
        {
            raw = entry.Backend.Read(claimed.FileOffset, readBuffer);
        }
        catch (Exception ex)
        {
            raw = BrowserPrimitiveResult.Failure(BrowserReceiptTranslator.CauseBackendException, ex.GetType().Name, ex.Message);
        }

        if (KillCut == BrokerKillCut.AfterPrimitiveBeforePublishDone)
        {
            KillBroker();
            return;
        }

        ulong reqId = (ulong)Interlocked.Increment(ref _nextBrokerRequestId);
        TransferReceipt receipt = BrowserReceiptTranslator.TranslateRead(
            entry.Binding.EntryIncarnation,
            reqId,
            claimed.RequestGeneration,
            rangeCheck.Range,
            raw);

        PublishTransferDone(claimed, receipt, readBuffer.AsSpan(0, (int)receipt.ProvenPrefixBytes));
    }

    private void ExecuteWrite(BrowserMailboxRequestFields claimed, BrokerHandleEntry entry)
    {
        if (entry.Binding.EffectiveRights == BrowserAccessRights.ReadOnly)
        {
            PublishPreSubmissionRejection(claimed, BrowserReceiptTranslator.CausePermissionDenied);
            return;
        }
        if (claimed.RequestedByteCount > (uint)Mailbox.ArenaCapacity || claimed.PayloadDescriptor != claimed.RequestedByteCount)
        {
            PublishPreSubmissionRejection(claimed, BrowserReceiptTranslator.CauseRangeOverflow);
            return;
        }

        BrowserRangeValidation rangeCheck = BrowserReceiptTranslator.ValidateRange(claimed.FileOffset, claimed.RequestedByteCount, MaxFormatExtent);
        if (!rangeCheck.IsValid)
        {
            PublishPreSubmissionRejection(claimed, BrowserReceiptTranslator.CauseRangeOverflow);
            return;
        }

        // Copy write payload from mailbox arena while holding exclusive Accepted ownership.
        byte[] writePayload = Mailbox.ReadArenaPayload((int)claimed.RequestedByteCount).ToArray();
        BrowserPrimitiveResult raw;
        try
        {
            raw = entry.Backend.Write(claimed.FileOffset, writePayload);
        }
        catch (Exception ex)
        {
            raw = BrowserPrimitiveResult.Failure(BrowserReceiptTranslator.CauseBackendException, ex.GetType().Name, ex.Message);
        }

        if (KillCut == BrokerKillCut.AfterPrimitiveBeforePublishDone)
        {
            KillBroker();
            return;
        }

        ulong reqId = (ulong)Interlocked.Increment(ref _nextBrokerRequestId);
        TransferReceipt receipt = BrowserReceiptTranslator.TranslateWrite(
            entry.Binding.EntryIncarnation,
            reqId,
            claimed.RequestGeneration,
            rangeCheck.Range,
            raw,
            FaultProfile);

        PublishTransferDone(claimed, receipt, ReadOnlySpan<byte>.Empty);
    }

    private void ExecuteFlush(BrowserMailboxRequestFields claimed, BrokerHandleEntry entry)
    {
        BrowserPrimitiveResult raw;
        try
        {
            raw = entry.Backend.Flush();
        }
        catch (Exception ex)
        {
            raw = BrowserPrimitiveResult.Failure(BrowserReceiptTranslator.CauseBackendException, ex.GetType().Name, ex.Message);
        }

        if (KillCut == BrokerKillCut.AfterPrimitiveBeforePublishDone)
        {
            KillBroker();
            return;
        }

        BrowserOperationReceipt opReceipt = BrowserReceiptTranslator.TranslateFlush(raw);
        BrowserMailboxResponseFields response = new(
            EchoedRequestGeneration: claimed.RequestGeneration,
            EchoedSessionGeneration: claimed.SessionGeneration,
            EchoedHandleSlot: claimed.HandleSlot,
            EchoedHandleGeneration: claimed.HandleGeneration,
            TerminalStatus: opReceipt.Succeeded ? BrowserMailboxTerminalStatus.Complete : BrowserMailboxTerminalStatus.Failed,
            NativeCauseCode: opReceipt.NativeError ?? 0,
            RawBackendByteCount: 0,
            ProvedPrefixBytes: 0,
            ResponseFlags: opReceipt.ObservedExtentAfter.HasValue ? BrowserMailboxResponseIndicators.ResultIsExtent : BrowserMailboxResponseIndicators.None,
            PossibleEffect: null,
            OperationResultOrHandlePacked: opReceipt.ObservedExtentAfter ?? 0UL);

        PublishResponseIfLive(claimed, in response, ReadOnlySpan<byte>.Empty, lateReceipt: null);
    }

    private void ExecuteGetExtent(BrowserMailboxRequestFields claimed, BrokerHandleEntry entry)
    {
        BrowserPrimitiveResult raw;
        try
        {
            raw = entry.Backend.GetSize();
        }
        catch (Exception ex)
        {
            raw = BrowserPrimitiveResult.Failure(BrowserReceiptTranslator.CauseBackendException, ex.GetType().Name, ex.Message);
        }

        BrowserMailboxResponseFields response = new(
            EchoedRequestGeneration: claimed.RequestGeneration,
            EchoedSessionGeneration: claimed.SessionGeneration,
            EchoedHandleSlot: claimed.HandleSlot,
            EchoedHandleGeneration: claimed.HandleGeneration,
            TerminalStatus: raw.Succeeded ? BrowserMailboxTerminalStatus.Complete : BrowserMailboxTerminalStatus.Failed,
            NativeCauseCode: raw.NativeCauseCode ?? 0,
            RawBackendByteCount: 0,
            ProvedPrefixBytes: 0,
            ResponseFlags: raw.Succeeded ? BrowserMailboxResponseIndicators.ResultIsExtent : BrowserMailboxResponseIndicators.None,
            PossibleEffect: null,
            OperationResultOrHandlePacked: raw.ObservedExtent ?? 0UL);

        PublishResponseIfLive(claimed, in response, ReadOnlySpan<byte>.Empty, lateReceipt: null);
    }

    private void ExecuteTruncate(BrowserMailboxRequestFields claimed, BrokerHandleEntry entry)
    {
        if (entry.Binding.EffectiveRights == BrowserAccessRights.ReadOnly)
        {
            PublishPreSubmissionRejection(claimed, BrowserReceiptTranslator.CausePermissionDenied);
            return;
        }

        BrowserRangeValidation rangeCheck = BrowserReceiptTranslator.ValidateRange(claimed.FileOffset, 0, MaxFormatExtent);
        if (!rangeCheck.IsValid)
        {
            PublishPreSubmissionRejection(claimed, BrowserReceiptTranslator.CauseRangeOverflow);
            return;
        }

        ulong? extentBefore = null;
        try
        {
            BrowserPrimitiveResult sizeBefore = entry.Backend.GetSize();
            if (sizeBefore.Succeeded && sizeBefore.ObservedExtent.HasValue)
            {
                extentBefore = sizeBefore.ObservedExtent.Value;
            }
        }
        catch
        {
            extentBefore = null;
        }

        BrowserPrimitiveResult raw;
        try
        {
            raw = entry.Backend.Truncate(claimed.FileOffset);
        }
        catch (Exception ex)
        {
            raw = BrowserPrimitiveResult.Failure(BrowserReceiptTranslator.CauseBackendException, ex.GetType().Name, ex.Message);
        }

        if (KillCut == BrokerKillCut.AfterPrimitiveBeforePublishDone)
        {
            KillBroker();
            return;
        }

        ulong? observedAfter = null;
        try
        {
            BrowserPrimitiveResult sizeAfter = entry.Backend.GetSize();
            if (sizeAfter.Succeeded && sizeAfter.ObservedExtent.HasValue)
            {
                observedAfter = sizeAfter.ObservedExtent.Value;
            }
        }
        catch
        {
            observedAfter = null;
        }

        BrowserOperationReceipt opReceipt = BrowserReceiptTranslator.TranslateTruncate(extentBefore, claimed.FileOffset, raw, observedAfter);
        BrowserMailboxResponseIndicators flags = BrowserMailboxResponseIndicators.None;
        if (opReceipt.PossibleEffect is not null)
        {
            flags |= BrowserMailboxResponseIndicators.HasPossibleEffect;
        }
        if (opReceipt.ObservedExtentAfter.HasValue)
        {
            flags |= BrowserMailboxResponseIndicators.ResultIsExtent;
        }

        BrowserMailboxResponseFields response = new(
            EchoedRequestGeneration: claimed.RequestGeneration,
            EchoedSessionGeneration: claimed.SessionGeneration,
            EchoedHandleSlot: claimed.HandleSlot,
            EchoedHandleGeneration: claimed.HandleGeneration,
            TerminalStatus: opReceipt.Succeeded ? BrowserMailboxTerminalStatus.Complete : BrowserMailboxTerminalStatus.Failed,
            NativeCauseCode: opReceipt.NativeError ?? 0,
            RawBackendByteCount: 0,
            ProvedPrefixBytes: 0,
            ResponseFlags: flags,
            PossibleEffect: opReceipt.PossibleEffect,
            OperationResultOrHandlePacked: opReceipt.ObservedExtentAfter ?? 0UL);

        PublishResponseIfLive(claimed, in response, ReadOnlySpan<byte>.Empty, lateReceipt: null);
    }

    private void ExecuteCloseHandle(BrowserMailboxRequestFields claimed, BrokerHandleEntry entry)
    {
        BrowserPrimitiveResult raw;
        try
        {
            raw = entry.Backend.Close();
        }
        catch (Exception ex)
        {
            raw = BrowserPrimitiveResult.Failure(BrowserReceiptTranslator.CauseBackendException, ex.GetType().Name, ex.Message);
        }

        HandleTable.TryRetireHandle(entry.Handle, out _);

        BrowserMailboxResponseFields response = new(
            EchoedRequestGeneration: claimed.RequestGeneration,
            EchoedSessionGeneration: claimed.SessionGeneration,
            EchoedHandleSlot: claimed.HandleSlot,
            EchoedHandleGeneration: claimed.HandleGeneration,
            TerminalStatus: raw.Succeeded ? BrowserMailboxTerminalStatus.Complete : BrowserMailboxTerminalStatus.Failed,
            NativeCauseCode: raw.NativeCauseCode ?? 0,
            RawBackendByteCount: 0,
            ProvedPrefixBytes: 0,
            ResponseFlags: BrowserMailboxResponseIndicators.None,
            PossibleEffect: null,
            OperationResultOrHandlePacked: 0UL);

        PublishResponseIfLive(claimed, in response, ReadOnlySpan<byte>.Empty, lateReceipt: null);
    }

    private void PublishTransferDone(BrowserMailboxRequestFields claimed, TransferReceipt receipt, ReadOnlySpan<byte> readPayload)
    {
        BrowserMailboxResponseIndicators flags = BrowserMailboxResponseIndicators.None;
        if (receipt.BackendReportedCount.HasValue)
        {
            flags |= BrowserMailboxResponseIndicators.HasRawCount;
        }
        if (receipt.ProvenPrefixBytes > 0 || receipt.Status == TransferStatus.Complete)
        {
            flags |= BrowserMailboxResponseIndicators.HasProvedPrefix;
        }
        if (receipt.PossibleEffect.HasValue)
        {
            flags |= BrowserMailboxResponseIndicators.HasPossibleEffect;
        }

        BrowserMailboxTerminalStatus terminal = receipt.Status switch
        {
            TransferStatus.Complete => BrowserMailboxTerminalStatus.Complete,
            TransferStatus.EndOfFile => BrowserMailboxTerminalStatus.EndOfFile,
            TransferStatus.Cancelled => BrowserMailboxTerminalStatus.Cancelled,
            _ => BrowserMailboxTerminalStatus.Failed,
        };

        BrowserMailboxResponseFields response = new(
            EchoedRequestGeneration: claimed.RequestGeneration,
            EchoedSessionGeneration: claimed.SessionGeneration,
            EchoedHandleSlot: claimed.HandleSlot,
            EchoedHandleGeneration: claimed.HandleGeneration,
            TerminalStatus: terminal,
            NativeCauseCode: receipt.NativeError ?? 0,
            RawBackendByteCount: receipt.BackendReportedCount ?? 0UL,
            ProvedPrefixBytes: checked((uint)receipt.ProvenPrefixBytes),
            ResponseFlags: flags,
            PossibleEffect: receipt.PossibleEffect,
            OperationResultOrHandlePacked: 0UL);

        PublishResponseIfLive(claimed, in response, readPayload, receipt);
    }

    private void PublishResponseIfLive(
        BrowserMailboxRequestFields claimed,
        in BrowserMailboxResponseFields response,
        ReadOnlySpan<byte> readPayload,
        TransferReceipt? lateReceipt)
    {
        OnBeforePublishDoneForTest?.Invoke(claimed);

        if (Mailbox.LoadSessionFailure() == BrowserSessionFailureState.Failed)
        {
            // Session already failed: settle residual ownership ONLY (never overwrite mailbox or reopen host result gate; II-14 §§6, 8).
            if (lateReceipt is not null)
            {
                Supervisor?.TryRecordLateReceiptForResidualCleanup(
                    Mailbox.MailboxIncarnationId,
                    claimed.SessionGeneration,
                    claimed.RequestGeneration,
                    new BrokerHandle(HandleTable.SessionNonce, claimed.HandleSlot, claimed.HandleGeneration),
                    lateReceipt);
            }
            return;
        }

        Mailbox.TryBrokerPublishDone(in response, readPayload);
        if (KillCut == BrokerKillCut.AfterPublishDone)
        {
            KillBroker();
        }
    }

    private void PublishPreSubmissionCancelled(BrowserMailboxRequestFields claimed)
    {
        BrowserMailboxResponseFields response = new(
            EchoedRequestGeneration: claimed.RequestGeneration,
            EchoedSessionGeneration: claimed.SessionGeneration,
            EchoedHandleSlot: claimed.HandleSlot,
            EchoedHandleGeneration: claimed.HandleGeneration,
            TerminalStatus: BrowserMailboxTerminalStatus.Cancelled,
            NativeCauseCode: 0,
            RawBackendByteCount: 0,
            ProvedPrefixBytes: 0,
            ResponseFlags: BrowserMailboxResponseIndicators.None,
            PossibleEffect: null,
            OperationResultOrHandlePacked: 0UL);

        PublishResponseIfLive(claimed, in response, ReadOnlySpan<byte>.Empty, lateReceipt: null);
    }

    private void PublishPreSubmissionRejection(BrowserMailboxRequestFields claimed, int causeCode)
    {
        BrowserMailboxResponseFields response = new(
            EchoedRequestGeneration: claimed.RequestGeneration,
            EchoedSessionGeneration: claimed.SessionGeneration,
            EchoedHandleSlot: claimed.HandleSlot,
            EchoedHandleGeneration: claimed.HandleGeneration,
            TerminalStatus: BrowserMailboxTerminalStatus.PreSubmissionRejected,
            NativeCauseCode: causeCode,
            RawBackendByteCount: 0,
            ProvedPrefixBytes: 0,
            ResponseFlags: BrowserMailboxResponseIndicators.None,
            PossibleEffect: null,
            OperationResultOrHandlePacked: 0UL);

        PublishResponseIfLive(claimed, in response, ReadOnlySpan<byte>.Empty, lateReceipt: null);
    }
}

/// <summary>Outcome classification of one caller-side mailbox transaction (II-14 §§6, 8; F-163).</summary>
public enum BrowserTransferOutcomeKind
{
    Completed,
    PreSubmissionRejected,
    MailboxRetiredOrExhausted,
    AbandonedSession,
    FailedCall,
}

/// <summary>Result of one caller-side mailbox request via <see cref="BrowserMailboxTransferClient"/>.</summary>
public sealed record BrowserTransferResult
{
    public required BrowserTransferOutcomeKind OutcomeKind { get; init; }

    public BrowserMailboxResponseFields? Response { get; init; }

    public TransferReceipt? TransferReceipt { get; init; }

    public BrokerHandle? AcquiredHandle { get; init; }

    public ulong? ResultExtent { get; init; }

    public ResidualAttemptRecord? Attempt { get; init; }

    public SupervisorFailureRecord? FailureRecord { get; init; }

    public string? Detail { get; init; }
}

/// <summary>
/// Caller-side <c>BrowserTransfer</c> implementation over a fixed <see cref="BrowserMailbox"/> (II-14 §6, F-161, F-162, F-163).
/// Enforces:
/// <list type="bullet">
/// <item>Failure / failure_request priority over Done at every check and before adopting a receipt or frame.</item>
/// <item>Stale/mismatched Done echoes request Protocol failure, never clear Done to Idle, and publish no frame.</item>
/// <item>Failed wake send requests Transport failure while retaining publication.</item>
/// <item>Generation exhaustion permanently retires the mailbox without wraparound.</item>
/// <item>Oversized requests split cleanly before publication without reordering.</item>
/// </list>
/// </summary>
public sealed class BrowserMailboxTransferClient
{
    private readonly BrowserMailbox _mailbox;
    private readonly BrowserLifecycleSupervisor _supervisor;
    private readonly Func<uint, uint, bool> _sendWakeHint;
    private readonly Action? _onWaitLoopTick;
    private readonly bool _autoPollSupervisorInCaller;
    private long _nextRequestId;

    public BrowserMailboxTransferClient(
        BrowserMailbox mailbox,
        BrowserLifecycleSupervisor supervisor,
        Func<uint, uint, bool> sendWakeHint,
        Action? onWaitLoopTick = null,
        bool autoPollSupervisorInCaller = true)
    {
        ArgumentNullException.ThrowIfNull(mailbox);
        ArgumentNullException.ThrowIfNull(supervisor);
        ArgumentNullException.ThrowIfNull(sendWakeHint);

        _mailbox = mailbox;
        _supervisor = supervisor;
        _sendWakeHint = sendWakeHint;
        _onWaitLoopTick = onWaitLoopTick;
        _autoPollSupervisorInCaller = autoPollSupervisorInCaller;
    }

    /// <summary>Optional hook invoked right after copying a valid read payload into an unpublished buffer, before the final failure recheck (T-PLAT-09).</summary>
    public Action? OnBeforeFinalAdoptCheckForTest { get; set; }

    /// <summary>Execute one single-arena-bounded mailbox request following the exact II-14 §6 predicate loop.</summary>
    public BrowserTransferResult ExecuteSingleRequest(
        BrowserMailboxOp operation,
        BrokerHandle inputHandle,
        ulong fileIncarnation,
        string canonicalEntryKey,
        ulong fileOffset,
        uint requestedByteCount,
        ReadOnlySpan<byte> writeOrPathPayload,
        Span<byte> readDestination,
        BrowserMailboxRequestOptions flags = BrowserMailboxRequestOptions.None,
        CancellationToken cancellation = default)
    {
        if (_mailbox.IsRetired || _mailbox.LoadSessionFailure() == BrowserSessionFailureState.Failed)
        {
            return new BrowserTransferResult
            {
                OutcomeKind = _supervisor.FailureRecord?.SelectedExit == BrowserFailureExitKind.ReturnError
                    ? BrowserTransferOutcomeKind.FailedCall
                    : BrowserTransferOutcomeKind.MailboxRetiredOrExhausted,
                FailureRecord = _supervisor.FailureRecord,
                Detail = "Mailbox is retired or session already failed; a fresh session requires a fresh mailbox (II-14 §§6, 8).",
            };
        }

        if (!_mailbox.TryAllocateNextRequestGeneration(out uint reqGen))
        {
            return new BrowserTransferResult
            {
                OutcomeKind = BrowserTransferOutcomeKind.MailboxRetiredOrExhausted,
                Detail = "Request generation exhausted; mailbox permanently retired without wraparound (II-14 §6, T-PLAT-08).",
            };
        }

        uint expectedSessGen = _mailbox.SessionGeneration;
        ulong attemptedEnd = fileOffset <= ulong.MaxValue - requestedByteCount ? fileOffset + requestedByteCount : ulong.MaxValue;
        ByteRange attemptedRange = new(fileOffset, attemptedEnd);
        ResidualAttemptRecord attempt = _supervisor.RegisterAttemptBeforePublication(
            reqGen,
            inputHandle,
            fileIncarnation,
            canonicalEntryKey,
            operation,
            attemptedRange);

        BrowserMailboxRequestFields request = new(
            RequestGeneration: reqGen,
            SessionGeneration: expectedSessGen,
            HandleSlot: inputHandle.Slot,
            HandleGeneration: inputHandle.Generation,
            Operation: operation,
            Flags: flags,
            FileOffset: fileOffset,
            RequestedByteCount: requestedByteCount,
            PayloadDescriptor: (uint)writeOrPathPayload.Length,
            ProtocolVersion: _mailbox.ProtocolVersion,
            ReservedContext: 0);

        if (!_mailbox.TryPublishRequest(in request, writeOrPathPayload))
        {
            if (_mailbox.LoadSessionFailure() == BrowserSessionFailureState.Failed || _mailbox.IsRetired)
            {
                return new BrowserTransferResult
                {
                    OutcomeKind = _supervisor.FailureRecord?.SelectedExit == BrowserFailureExitKind.ReturnError
                        ? BrowserTransferOutcomeKind.FailedCall
                        : BrowserTransferOutcomeKind.MailboxRetiredOrExhausted,
                    Attempt = attempt,
                    FailureRecord = _supervisor.FailureRecord,
                    Detail = "Mailbox retired or failed before Requested publication (attempt stayed Idle).",
                };
            }

            return new BrowserTransferResult
            {
                OutcomeKind = BrowserTransferOutcomeKind.PreSubmissionRejected,
                Attempt = attempt,
                Detail = "Mailbox slot was not Idle; request was not published (II-14 §6).",
            };
        }

        attempt.TransitionTo(RequestOwnershipState.Requested);

        bool cancellationPublishedForThisRequest = false;
        if (cancellation.IsCancellationRequested)
        {
            cancellationPublishedForThisRequest = true;
            _mailbox.IncrementCancellationGeneration();
        }

        // Send wake hint carrying only session and request generation; failed wake requests Transport failure (II-14 §6).
        bool wakeSent;
        try
        {
            wakeSent = _sendWakeHint(expectedSessGen, reqGen);
        }
        catch
        {
            wakeSent = false;
        }

        if (!wakeSent)
        {
            _mailbox.TryRequestFailure(BrowserFailureRequestReason.Transport);
        }

        TimeSpan waitInterval = _supervisor.FaultProfile.WaitObservationInterval;

        // Exact BrowserTransfer predicate loop (II-14 §6).
        while (true)
        {
            // 1. Failure has priority over Done at EVERY observation.
            if (_mailbox.LoadSessionFailure() == BrowserSessionFailureState.Failed)
            {
                return ResolveHostFailure(attempt, "Observed sticky Failed cell before receipt adoption.");
            }

            // 2. If any failure request is pending, wait for supervisor's decision; retain every owner; no normal continuation.
            if (_mailbox.LoadFailureRequest() != BrowserFailureRequestReason.None)
            {
                if (_autoPollSupervisorInCaller)
                {
                    _supervisor.PollControlState();
                }
                if (_mailbox.LoadSessionFailure() == BrowserSessionFailureState.Failed)
                {
                    return ResolveHostFailure(attempt, "Supervisor declared failure for pending FailureRequest.");
                }
                _onWaitLoopTick?.Invoke();
                _mailbox.WaitForSessionFailureDecision(waitInterval);
                continue;
            }

            BrowserMailboxState state = _mailbox.LoadState();
            if (state == BrowserMailboxState.Accepted && attempt.OwnershipState == RequestOwnershipState.Requested)
            {
                attempt.TransitionTo(RequestOwnershipState.Accepted);
            }

            if (state == BrowserMailboxState.Done)
            {
                attempt.TransitionTo(RequestOwnershipState.Done);
                BrowserMailboxResponseFields response = _mailbox.ReadResponseFields();

                // Validate echoes and bounds BEFORE copying any payload or adopting any receipt (F-162, T-PLAT-07, T-PLAT-08).
                if (!IsValidResponse(in response, expectedSessGen, reqGen, inputHandle, operation, requestedByteCount, readDestination.Length))
                {
                    _mailbox.TryRequestFailure(BrowserFailureRequestReason.Protocol);
                    attempt.TransitionTo(RequestOwnershipState.Residual);
                    attempt.RecordRejectedReceipt(
                        $"Mismatched/invalid Done response (echoSess={response.EchoedSessionGeneration}, echoReq={response.EchoedRequestGeneration}, echoHandle=({response.EchoedHandleSlot},{response.EchoedHandleGeneration}), status={response.TerminalStatus}, proved={response.ProvedPrefixBytes}).");
                    // NEVER clear Done to Idle, NEVER publish read bytes!
                    continue;
                }

                // Copy only proved received bytes into an UNPUBLISHED temporary buffer first (II-14 §6).
                byte[]? unpublishedReadFrame = null;
                if (operation == BrowserMailboxOp.Read && response.ProvedPrefixBytes > 0)
                {
                    unpublishedReadFrame = _mailbox.ReadArenaPayload((int)response.ProvedPrefixBytes).ToArray();
                }

                OnBeforeFinalAdoptCheckForTest?.Invoke();

                // Final failure priority check BEFORE consuming Done or publishing frame (T-PLAT-09).
                if (_mailbox.LoadSessionFailure() == BrowserSessionFailureState.Failed)
                {
                    // Do NOT publish unpublishedReadFrame to caller's readDestination!
                    return ResolveHostFailure(attempt, "Session failed before adopting validated Done response.");
                }

                if (_mailbox.LoadFailureRequest() != BrowserFailureRequestReason.None)
                {
                    // Retain copied result and unpublished frame; wait for supervisor decision.
                    continue;
                }

                // End broker payload ownership and publish Idle BEFORE mutating caller's readDestination (II-14 §6, T-PLAT-09).
                if (!_mailbox.TryCallerConsumeDoneToIdle())
                {
                    // Failure or failure_request arrived concurrently with Idle transition; do NOT publish frame!
                    continue;
                }

                if (unpublishedReadFrame is not null && unpublishedReadFrame.Length > 0)
                {
                    unpublishedReadFrame.AsSpan().CopyTo(readDestination[..unpublishedReadFrame.Length]);
                }

                attempt.TransitionTo(RequestOwnershipState.Idle);

                TransferReceipt? transferReceipt = null;
                if (operation is BrowserMailboxOp.Read or BrowserMailboxOp.Write)
                {
                    transferReceipt = BuildTransferReceipt(fileIncarnation, reqGen, attemptedRange, in response);
                    attempt.RecordLiveSettledReceipt(transferReceipt);
                }

                BrokerHandle? acquiredHandle =
                    operation == BrowserMailboxOp.AcquireHandle &&
                    response.TerminalStatus == BrowserMailboxTerminalStatus.Complete &&
                    (response.ResponseFlags & BrowserMailboxResponseIndicators.ResultIsAcquiredHandle) != 0
                        ? new BrokerHandle(_mailbox.SessionNonce, response.AcquiredHandleSlot, response.AcquiredHandleGeneration)
                        : null;

                ulong? resultExtent =
                    (response.ResponseFlags & BrowserMailboxResponseIndicators.ResultIsExtent) != 0
                        ? response.ResultExtent
                        : null;

                return new BrowserTransferResult
                {
                    OutcomeKind = response.TerminalStatus == BrowserMailboxTerminalStatus.PreSubmissionRejected
                        ? BrowserTransferOutcomeKind.PreSubmissionRejected
                        : BrowserTransferOutcomeKind.Completed,
                    Response = response,
                    TransferReceipt = transferReceipt,
                    AcquiredHandle = acquiredHandle,
                    ResultExtent = resultExtent,
                    Attempt = attempt,
                    Detail = $"Completed {operation} reqGen={reqGen} status={response.TerminalStatus}.",
                };
            }

            // Observe cancellation once per request (II-14 §§6, 8).
            if (cancellation.IsCancellationRequested && !cancellationPublishedForThisRequest)
            {
                cancellationPublishedForThisRequest = true;
                _mailbox.IncrementCancellationGeneration();
            }

            _onWaitLoopTick?.Invoke();
            _mailbox.WaitWhileStateUnchanged(state, waitInterval);
        }
    }

    private bool IsValidResponse(
        in BrowserMailboxResponseFields response,
        uint expectedSessGen,
        uint expectedReqGen,
        BrokerHandle expectedInputHandle,
        BrowserMailboxOp operation,
        uint requestedByteCount,
        int readDestinationLength)
    {
        if (response.EchoedSessionGeneration != expectedSessGen ||
            response.EchoedRequestGeneration != expectedReqGen ||
            response.EchoedHandleSlot != expectedInputHandle.Slot ||
            response.EchoedHandleGeneration != expectedInputHandle.Generation)
        {
            return false;
        }

        if (response.TerminalStatus == BrowserMailboxTerminalStatus.None ||
            !Enum.IsDefined(response.TerminalStatus))
        {
            return false;
        }

        if (response.ProvedPrefixBytes > requestedByteCount ||
            response.ProvedPrefixBytes > (uint)_mailbox.ArenaCapacity ||
            (operation == BrowserMailboxOp.Read && response.ProvedPrefixBytes > (uint)readDestinationLength))
        {
            return false;
        }

        if (response.PossibleEffect is { } eff && eff.Start > eff.End)
        {
            return false;
        }

        if (operation == BrowserMailboxOp.AcquireHandle &&
            response.TerminalStatus == BrowserMailboxTerminalStatus.Complete &&
            ((response.ResponseFlags & BrowserMailboxResponseIndicators.ResultIsAcquiredHandle) == 0 ||
             response.AcquiredHandleSlot == 0 ||
             response.AcquiredHandleGeneration == 0))
        {
            return false;
        }

        if (operation == BrowserMailboxOp.Read &&
            response.TerminalStatus == BrowserMailboxTerminalStatus.Complete &&
            response.ProvedPrefixBytes != requestedByteCount)
        {
            return false;
        }

        return true;
    }

    private TransferReceipt BuildTransferReceipt(
        ulong fileIncarnation,
        uint reqGen,
        ByteRange attempted,
        in BrowserMailboxResponseFields response)
    {
        TransferStatus status = response.TerminalStatus switch
        {
            BrowserMailboxTerminalStatus.Complete => TransferStatus.Complete,
            BrowserMailboxTerminalStatus.EndOfFile => TransferStatus.EndOfFile,
            BrowserMailboxTerminalStatus.Cancelled => TransferStatus.Cancelled,
            _ => TransferStatus.Failed,
        };

        return new TransferReceipt
        {
            FileIncarnation = fileIncarnation,
            RequestId = (ulong)Interlocked.Increment(ref _nextRequestId),
            RequestGeneration = reqGen,
            Attempted = attempted,
            Status = status,
            BackendReportedCount = (response.ResponseFlags & BrowserMailboxResponseIndicators.HasRawCount) != 0
                ? response.RawBackendByteCount
                : null,
            ProvenPrefixBytes = response.ProvedPrefixBytes,
            PossibleEffect = response.PossibleEffect,
            NativeError = response.NativeCauseCode == 0 ? null : response.NativeCauseCode,
        };
    }

    private BrowserTransferResult ResolveHostFailure(ResidualAttemptRecord attempt, string detail)
    {
        SupervisorFailureRecord? failure = _supervisor.FailureRecord;
        if (failure is null)
        {
            _supervisor.PollControlState();
            failure = _supervisor.FailureRecord;
        }

        if (attempt.OwnershipState is RequestOwnershipState.Requested or RequestOwnershipState.Accepted or RequestOwnershipState.Done)
        {
            attempt.TransitionTo(RequestOwnershipState.Residual);
        }

        if (failure?.SelectedExit == BrowserFailureExitKind.ReturnError)
        {
            attempt.TransitionTo(RequestOwnershipState.FailedCall);
            return new BrowserTransferResult
            {
                OutcomeKind = BrowserTransferOutcomeKind.FailedCall,
                Attempt = attempt,
                FailureRecord = failure,
                Detail = detail,
            };
        }

        // Initial EndSession profile: caller parks for termination and never returns a normal/error DAO value (II-14 §8).
        attempt.CallerParkedForTermination = true;
        attempt.TransitionTo(RequestOwnershipState.AbandonedSession);
        return new BrowserTransferResult
        {
            OutcomeKind = BrowserTransferOutcomeKind.AbandonedSession,
            Attempt = attempt,
            FailureRecord = failure,
            Detail = detail,
        };
    }
}
