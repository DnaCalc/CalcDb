using System.Buffers.Binary;

namespace CalcDb.Storage;

/// <summary>Lifecycle state of a <see cref="LockRequest"/> (II-09 §28, Figure F-78).</summary>
public enum LockRequestState : byte
{
    Reserved,
    LocallyQueued,
    LocallyGranted,
    Submitting,
    Granted,
    CancelledPendingSettlement,
    LateGrantAwaitingRelease,
    Releasing,
    RetainedReleaseObligation,
    Settled,
    Failed,
}

/// <summary>Primary acquisition outcome of a <see cref="LockRequest"/> (II-09 §28).</summary>
public enum LockRequestPrimaryOutcome : byte
{
    Pending,
    Granted,
    LocalConflict,
    ExternalWaitExhausted,
    CancelledBeforeGrant,
    CancelledWithLateGrant,
    BudgetExceeded,
    PlanFailed,
    PlanUnresolved,
}

/// <summary>Secondary cleanup/release outcome of a <see cref="LockRequest"/> (II-09 §28, Figure F-78).</summary>
public enum SecondaryReleaseOutcome : byte
{
    None,
    NotNeeded,
    Released,
    ReleaseFailedRetained,
    ReleaseUncertain,
}

/// <summary>Captured effective option snapshot retained by a <see cref="LockRequest"/> (II-09 §28).</summary>
public sealed record LockOptionSnapshot(
    int LockRetry,
    int LockDelayMs,
    int PageTimeoutMs,
    int MaxLocksPerFile,
    string RequestedPublicSetting = "Default",
    string EffectiveObservedSetting = "PageMode");

/// <summary>
/// Single unified request record resolving both in-process local contention and native byte-range acquisitions
/// (II-09 §28, Figure F-78). Retains exact generation, request/grant owners, cancellation state, and late-grant
/// settlement obligations so a cancelled or closing request never leaks or erases a native grant.
/// </summary>
public sealed class LockRequest
{
    public required ulong RequestId { get; init; }

    public required ulong SlotGeneration { get; init; }

    public required LockerId LockerId { get; init; }

    public string OwnerHandle { get; init; } = "default";

    public required ulong OwnerIncarnation { get; init; }

    public required ulong FileSessionIncarnation { get; init; }

    public required string ProtocolId { get; init; }

    public IReadOnlyList<string> SemanticResourceSet { get; init; } = [];

    public IReadOnlyList<LockResource> LocalConflictFootprint { get; init; } = [];

    public IReadOnlyList<NativeRangeRequest> ExpandedNativePlan { get; init; } = [];

    public ulong PlanGeneration { get; init; }

    public LockWaitPolicy SelectedWaitPolicy { get; init; } = LockWaitPolicy.Default;

    public LockOptionSnapshot EffectiveOptionSnapshot { get; init; } = new(20, 100, 5000, 9500);

    public int RetryState { get; set; }

    public DateTimeOffset? RetryEnd { get; set; }

    public LockRequestState State { get; set; } = LockRequestState.Reserved;

    public bool CancellationRequested { get; set; }

    public ulong CompletionGeneration { get; set; }

    public List<LockConflict> LocalBlockers { get; } = [];

    public List<ulong> NativeRequestOwners { get; } = [];

    public List<NativeGrant> AcquiredGrantOwners { get; } = [];

    public LockRequestPrimaryOutcome PrimaryOutcome { get; set; } = LockRequestPrimaryOutcome.Pending;

    public SecondaryReleaseOutcome SecondaryReleaseOutcome { get; set; } = SecondaryReleaseOutcome.None;

    public string? FailureDetail { get; set; }

    public int? DaoError { get; set; }

    public int? NativeError { get; set; }

    public NativeRangeOutcome? NativeFailureOutcome { get; set; }
}

/// <summary>
/// Owned logical and exact native grants held by a locker or operation (II-09 §28). Adjacent native grants remain
/// distinct <see cref="NativeGrant"/> records and are never coalesced for unlock; failed releases stay recorded in
/// <see cref="RemainingReleaseObligations"/> until settled by a qualified continuation.
/// </summary>
public sealed class HeldGrantSet
{
    private readonly List<LockResource> _localClaimHandles = [];
    private readonly List<NativeGrant> _exactNativeGrantHandles = [];
    private readonly List<string> _qualifiedBorrowReceipts = [];
    private readonly List<NativeGrant> _remainingReleaseObligations = [];

    public HeldGrantSet(LockerId lockerId, string logicalOwner, ulong planGeneration)
    {
        LockerId = lockerId;
        LogicalOwner = logicalOwner;
        PlanGeneration = planGeneration;
    }

    public LockerId LockerId { get; }

    public string LogicalOwner { get; }

    public ulong PlanGeneration { get; }

    public IReadOnlyList<LockResource> LocalClaimHandles => _localClaimHandles;

    public IReadOnlyList<NativeGrant> ExactNativeGrantHandles => _exactNativeGrantHandles;

    public IReadOnlyList<string> QualifiedBorrowReceipts => _qualifiedBorrowReceipts;

    public IReadOnlyList<NativeGrant> RemainingReleaseObligations => _remainingReleaseObligations;

    public void AddLocalClaims(IEnumerable<LockResource> claims)
    {
        foreach (LockResource claim in claims)
        {
            if (!_localClaimHandles.Contains(claim))
            {
                _localClaimHandles.Add(claim);
            }
        }
    }

    public void AddExactNativeGrant(NativeGrant grant, bool borrowed, string? borrowReceipt = null)
    {
        ArgumentNullException.ThrowIfNull(grant);
        if (!_exactNativeGrantHandles.Contains(grant))
        {
            _exactNativeGrantHandles.Add(grant);
        }
        if (borrowed && !string.IsNullOrWhiteSpace(borrowReceipt))
        {
            _qualifiedBorrowReceipts.Add(borrowReceipt);
        }
    }

    public void RecordRemainingReleaseObligation(NativeGrant grant)
    {
        ArgumentNullException.ThrowIfNull(grant);
        if (!_remainingReleaseObligations.Contains(grant))
        {
            _remainingReleaseObligations.Add(grant);
        }
    }

    public bool RemoveSettledObligation(NativeGrant grant)
    {
        _exactNativeGrantHandles.Remove(grant);
        return _remainingReleaseObligations.Remove(grant);
    }

    public void ClearLocalClaims() => _localClaimHandles.Clear();
}

/// <summary>Result of <see cref="SharedLockRequestCoordinator.AcquireResources"/>.</summary>
public sealed record LockRequestResult(
    bool Succeeded,
    LockRequest Request,
    HeldGrantSet? Grants,
    string? FailureDetail = null,
    int? DaoError = null,
    int? NativeError = null,
    NativeRangeOutcome? NativeFailureOutcome = null);

/// <summary>
/// Coordinates <see cref="LockRequest"/> reservation, finite local conflict wait outside latches, native range
/// acquisition via <see cref="INativeRangeAdapter"/>, and F-78 late-grant settlement on cancellation/failure
/// (II-09 §28).
/// </summary>
public sealed class SharedLockRequestCoordinator
{
    private sealed class ActiveRequestSlot(LockRequest request)
    {
        public LockRequest Request { get; } = request;

        public CancellationTokenSource Cancellation { get; } = new();
    }

    private readonly Lock _latch = new();
    private readonly Dictionary<ulong, ActiveRequestSlot> _activeRequests = [];
    private ulong _nextRequestId;
    private ulong _nextSlotGeneration;

    public IReadOnlyCollection<LockRequest> ActiveRequests
    {
        get
        {
            lock (_latch)
            {
                return [.. _activeRequests.Values.Select(static s => s.Request)];
            }
        }
    }

    public LockRequest ReserveRequest(
        LockerId lockerId,
        string ownerHandle,
        ulong ownerIncarnation,
        ulong fileSessionIncarnation,
        string protocolId,
        IReadOnlyList<string> semanticResourceSet,
        IReadOnlyList<LockResource> localFootprint,
        IReadOnlyList<NativeRangeRequest> expandedNativePlan,
        ulong planGeneration,
        LockWaitPolicy waitPolicy,
        LockOptionSnapshot? optionSnapshot = null)
    {
        lock (_latch)
        {
            ulong requestId = ++_nextRequestId;
            ulong slotGen = ++_nextSlotGeneration;
            var request = new LockRequest
            {
                RequestId = requestId,
                SlotGeneration = slotGen,
                LockerId = lockerId,
                OwnerHandle = ownerHandle,
                OwnerIncarnation = ownerIncarnation,
                FileSessionIncarnation = fileSessionIncarnation,
                ProtocolId = protocolId,
                SemanticResourceSet = semanticResourceSet,
                LocalConflictFootprint = localFootprint,
                ExpandedNativePlan = expandedNativePlan,
                PlanGeneration = planGeneration,
                SelectedWaitPolicy = waitPolicy,
                EffectiveOptionSnapshot = optionSnapshot ?? new LockOptionSnapshot(
                    waitPolicy.Retries,
                    (int)waitPolicy.Delay.TotalMilliseconds,
                    5000,
                    9500),
                State = LockRequestState.Reserved,
            };
            _activeRequests[requestId] = new ActiveRequestSlot(request);
            return request;
        }
    }

    public bool RequestCancellation(ulong requestId, ulong expectedSlotGeneration)
    {
        CancellationTokenSource? toCancel;
        lock (_latch)
        {
            if (!_activeRequests.TryGetValue(requestId, out ActiveRequestSlot? slot)
                || slot.Request.SlotGeneration != expectedSlotGeneration)
            {
                return false;
            }
            slot.Request.CancellationRequested = true;
            if (slot.Request.State is LockRequestState.Reserved or LockRequestState.LocallyQueued or LockRequestState.Submitting)
            {
                slot.Request.State = LockRequestState.CancelledPendingSettlement;
            }
            toCancel = slot.Cancellation;
        }
        try
        {
            toCancel.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Request already settled and disposed its slot CancellationTokenSource after removal.
        }
        return true;
    }

    /// <summary>
    /// Execute the II-09 §28 <c>AcquireResources</c> flow: local conflict check/wait through
    /// <see cref="LocalLockManager"/>, optional <see cref="LockBudgetPolicy"/> check, then outside-latch native
    /// range submission through <paramref name="nativeAdapter"/>, retaining or cleanly releasing any late or partial
    /// native grants if cancelled or failed mid-plan (F-78).
    /// </summary>
    public LockRequestResult AcquireResources(
        LockRequest request,
        LocalLockManager localLocks,
        LockLifetime localLifetime,
        ILockScheduler scheduler,
        INativeRangeAdapter? nativeAdapter = null,
        LockBudgetPolicy? budgetPolicy = null,
        IReadOnlyCollection<LockResource>? existingHeldLocalLocks = null,
        Func<ulong>? currentOwnerIncarnation = null,
        Action<LockRequest, NativeRangeRequest>? beforeNativeStep = null,
        CoordinationMeasurementTracker? tracker = null,
        NetworkSessionSupervisor? networkSupervisor = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(localLocks);
        ArgumentNullException.ThrowIfNull(scheduler);

        CancellationTokenSource? slotCts = null;
        lock (_latch)
        {
            if (_activeRequests.TryGetValue(request.RequestId, out ActiveRequestSlot? activeSlot)
                && ReferenceEquals(activeSlot.Request, request))
            {
                slotCts = activeSlot.Cancellation;
            }
        }

        try
        {
            return AcquireResourcesCore(
                request,
                localLocks,
                localLifetime,
                scheduler,
                nativeAdapter,
                budgetPolicy,
                existingHeldLocalLocks,
                currentOwnerIncarnation,
                beforeNativeStep,
                slotCts,
                tracker,
                networkSupervisor,
                cancellation);
        }
        finally
        {
            if (slotCts is not null)
            {
                lock (_latch)
                {
                    if (_activeRequests.TryGetValue(request.RequestId, out ActiveRequestSlot? current)
                        && ReferenceEquals(current.Request, request))
                    {
                        _activeRequests.Remove(request.RequestId);
                    }
                }
                slotCts.Dispose();
            }
        }
    }

    private LockRequestResult AcquireResourcesCore(
        LockRequest request,
        LocalLockManager localLocks,
        LockLifetime localLifetime,
        ILockScheduler scheduler,
        INativeRangeAdapter? nativeAdapter,
        LockBudgetPolicy? budgetPolicy,
        IReadOnlyCollection<LockResource>? existingHeldLocalLocks,
        Func<ulong>? currentOwnerIncarnation,
        Action<LockRequest, NativeRangeRequest>? beforeNativeStep,
        CancellationTokenSource? slotCts,
        CoordinationMeasurementTracker? tracker,
        NetworkSessionSupervisor? networkSupervisor,
        CancellationToken cancellation)
    {
        if (request.ExpandedNativePlan.Count > 0 && nativeAdapter is null)
        {
            const string missingAdapterDetail = "ExpandedNativePlan is non-empty but no INativeRangeAdapter was supplied.";
            lock (_latch)
            {
                request.State = LockRequestState.Failed;
                request.PrimaryOutcome = LockRequestPrimaryOutcome.PlanFailed;
                request.SecondaryReleaseOutcome = SecondaryReleaseOutcome.NotNeeded;
                request.FailureDetail = missingAdapterDetail;
                request.CompletionGeneration++;
                _activeRequests.Remove(request.RequestId);
            }
            return new LockRequestResult(false, request, null, missingAdapterDetail);
        }

        if (networkSupervisor is not null && !networkSupervisor.CanAdmitFreshOperation(isMutation: false, out string? netRefusal))
        {
            lock (_latch)
            {
                request.State = LockRequestState.Failed;
                request.PrimaryOutcome = LockRequestPrimaryOutcome.PlanFailed;
                request.SecondaryReleaseOutcome = SecondaryReleaseOutcome.NotNeeded;
                request.FailureDetail = netRefusal;
                request.CompletionGeneration++;
                _activeRequests.Remove(request.RequestId);
            }
            return new LockRequestResult(false, request, null, netRefusal);
        }

        if (budgetPolicy is not null)
        {
            HashSet<LockResource> existingSet = existingHeldLocalLocks is { Count: > 0 }
                ? [.. existingHeldLocalLocks]
                : [];
            int additionalLocks = CountDistinctAdditionalLockUnits(
                request.LocalConflictFootprint,
                request.ExpandedNativePlan,
                existingSet);
            LockBudgetOutcome budgetOutcome = budgetPolicy.TryReserve(
                request.LockerId,
                additionalLocks,
                existingSet);
            if (budgetOutcome.Exceeded)
            {
                lock (_latch)
                {
                    request.State = LockRequestState.Settled;
                    request.PrimaryOutcome = LockRequestPrimaryOutcome.BudgetExceeded;
                    request.SecondaryReleaseOutcome = SecondaryReleaseOutcome.NotNeeded;
                    request.DaoError = LockBudgetPolicy.MaxLocksPerFileDaoError;
                    request.FailureDetail = budgetOutcome.Detail;
                    request.CompletionGeneration++;
                    _activeRequests.Remove(request.RequestId);
                }
                return new LockRequestResult(false, request, null, budgetOutcome.Detail, LockBudgetPolicy.MaxLocksPerFileDaoError);
            }
        }

        // Step 1: Acquire local footprint via finite wait policy outside manager latch (never waits indefinitely on
        // another locker's future CommitTrans/Rollback).
        if (request.LocalConflictFootprint.Count > 0)
        {
            if (IsCancelledOrStale(request, currentOwnerIncarnation, cancellation))
            {
                return SettlePreNativeCancellation(request);
            }

            lock (_latch)
            {
                request.State = LockRequestState.LocallyQueued;
            }

            tracker?.RecordLocalOwnerLookup(request.LocalConflictFootprint.Count);
            LockAcquisition localAcq = localLocks.Acquire(
                request.LockerId,
                [.. request.LocalConflictFootprint],
                localLifetime,
                request.SelectedWaitPolicy,
                scheduler);

            if (localAcq.Waits > 0)
            {
                tracker?.RecordWaitNodeCreation(localAcq.Waits);
            }

            if (!localAcq.Granted)
            {
                if (localAcq.Conflict is { } contended)
                {
                    tracker?.RecordContendedPage(contended.Resource.Page);
                }
                lock (_latch)
                {
                    if (localAcq.Conflict is { } c)
                    {
                        request.LocalBlockers.Add(c);
                    }
                    request.RetryState = localAcq.Waits;
                    request.State = LockRequestState.Settled;
                    request.PrimaryOutcome = LockRequestPrimaryOutcome.LocalConflict;
                    request.SecondaryReleaseOutcome = SecondaryReleaseOutcome.NotNeeded;
                    request.FailureDetail = localAcq.Conflict is { } conflict
                        ? $"Local conflict on page {conflict.Resource.Page} held by locker {conflict.Holder.Value} ({conflict.HolderLifetime})."
                        : "Local conflict exhausted finite wait policy.";
                    request.CompletionGeneration++;
                    _activeRequests.Remove(request.RequestId);
                }
                return new LockRequestResult(false, request, null, request.FailureDetail);
            }

            lock (_latch)
            {
                request.RetryState = localAcq.Waits;
                request.State = LockRequestState.LocallyGranted;
            }
        }

        // Step 2: Revalidate cancellation / owner incarnation before submitting native requests.
        if (IsCancelledOrStale(request, currentOwnerIncarnation, cancellation))
        {
            if (request.LocalConflictFootprint.Count > 0)
            {
                localLocks.Release(request.LockerId, [.. request.LocalConflictFootprint], localLifetime);
            }
            return SettlePreNativeCancellation(request);
        }

        var held = new HeldGrantSet(request.LockerId, request.OwnerHandle, request.PlanGeneration);
        held.AddLocalClaims(request.LocalConflictFootprint);

        if (request.ExpandedNativePlan.Count == 0)
        {
            lock (_latch)
            {
                request.State = LockRequestState.Granted;
                request.PrimaryOutcome = LockRequestPrimaryOutcome.Granted;
                request.SecondaryReleaseOutcome = SecondaryReleaseOutcome.NotNeeded;
                request.CompletionGeneration++;
                _activeRequests.Remove(request.RequestId);
            }
            return new LockRequestResult(true, request, held);
        }

        INativeRangeAdapter activeNativeAdapter = nativeAdapter!;

        // Step 3: Submit native plan outside metadata latches; track every acquired grant (including late grants on
        // cancellation races, F-78) and settle them explicitly on cancellation or partial-plan failure.
        lock (_latch)
        {
            request.State = LockRequestState.Submitting;
        }

        using CancellationTokenSource linkedCts = slotCts is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellation, slotCts.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellation);

        List<(NativeGrant Grant, bool Borrowed)> acquiredNative = [];
        for (int i = 0; i < request.ExpandedNativePlan.Count; i++)
        {
            NativeRangeRequest nativeReq = request.ExpandedNativePlan[i];
            beforeNativeStep?.Invoke(request, nativeReq);

            if (IsCancelledOrStale(request, currentOwnerIncarnation, cancellation))
            {
                // Stop unsubmitted acquisitions; release any previously acquired native grants and local claims.
                return SettleCancelledOrFailedWithGrants(
                    request,
                    held,
                    acquiredNative,
                    localLocks,
                    localLifetime,
                    activeNativeAdapter,
                    isCancellation: true,
                    lateGrantReceived: false,
                    failureDetail: "Request cancelled before submitting remaining native range acquisitions.",
                    nativeError: null,
                    nativeFailureOutcome: NativeRangeOutcome.Aborted,
                    networkSupervisor: networkSupervisor);
            }

            lock (_latch)
            {
                request.NativeRequestOwners.Add(nativeReq.RequestId);
            }

            if (networkSupervisor is not null)
            {
                if (!networkSupervisor.TryRegisterPendingRequest(nativeReq, out string? pendingRefusal))
                {
                    return SettleCancelledOrFailedWithGrants(
                        request,
                        held,
                        acquiredNative,
                        localLocks,
                        localLifetime,
                        activeNativeAdapter,
                        isCancellation: false,
                        lateGrantReceived: false,
                        failureDetail: pendingRefusal ?? "Network supervisor refused pending request registration.",
                        nativeError: null,
                        nativeFailureOutcome: NativeRangeOutcome.Failed,
                        networkSupervisor: networkSupervisor);
                }

                NetworkFaultInjectionDecision acqFault = networkSupervisor.CheckFaultBoundary(
                    NetworkFaultBoundary.Acquisition,
                    nativeReq.RequestId,
                    nativeReq.ParentAttemptId,
                    request.LockerId,
                    targetDetail: $"{nativeReq.ResourceNamespace}:0x{nativeReq.Offset:X}+0x{nativeReq.Length:X}");
                if (acqFault.InjectFault)
                {
                    return SettleCancelledOrFailedWithGrants(
                        request,
                        held,
                        acquiredNative,
                        localLocks,
                        localLifetime,
                        activeNativeAdapter,
                        isCancellation: false,
                        lateGrantReceived: false,
                        failureDetail: acqFault.Detail ?? $"Network fault at Acquisition ({acqFault.Disposition}).",
                        nativeError: acqFault.NativeError,
                        nativeFailureOutcome: NativeRangeOutcome.Failed,
                        networkSupervisor: networkSupervisor);
                }
            }

            // Pass the linked cancellation token (caller token + per-slot RequestCancellation token) so blocking
            // native waits cancel promptly, while late grants arriving after a cancel race still settle via F-78.
            tracker?.RecordExternalAcquisition();
            tracker?.RecordSynchronizationCrossing();
            NativeRangeAcquireResult natResult = activeNativeAdapter.Acquire(nativeReq, canonicalAliasGroup: null, linkedCts.Token);
            if (natResult.Granted && natResult.Grant is { } grant)
            {
                if (networkSupervisor is not null)
                {
                    NetworkFaultInjectionDecision notifyFault = networkSupervisor.CheckFaultBoundary(
                        NetworkFaultBoundary.GrantNotification,
                        nativeReq.RequestId,
                        nativeReq.ParentAttemptId,
                        request.LockerId,
                        targetDetail: $"grant={grant.GrantId}");
                    if (notifyFault.InjectFault)
                    {
                        acquiredNative.Add((grant, natResult.BorrowedExisting));
                        lock (_latch)
                        {
                            request.AcquiredGrantOwners.Add(grant);
                        }
                        held.AddExactNativeGrant(grant, natResult.BorrowedExisting);
                        if (notifyFault.Disposition == NetworkChannelDisposition.DurableOpenPreservedEvidenceSuspended)
                        {
                            // Preserve EVERY acquired grant/request identity 0..i under suspended durable open (M1, F-78).
                            for (int k = 0; k < acquiredNative.Count; k++)
                            {
                                NativeGrant retainedGrant = acquiredNative[k].Grant;
                                NativeRangeRequest? reqForGrant = k == acquiredNative.Count - 1 ? nativeReq : null;
                                networkSupervisor.RetainGrantUnderSuspendedEvidence(retainedGrant, reqForGrant);
                                held.RecordRemainingReleaseObligation(retainedGrant);
                            }
                            lock (_latch)
                            {
                                request.State = LockRequestState.RetainedReleaseObligation;
                                request.PrimaryOutcome = LockRequestPrimaryOutcome.PlanUnresolved;
                                request.SecondaryReleaseOutcome = SecondaryReleaseOutcome.ReleaseUncertain;
                                request.FailureDetail = notifyFault.Detail ?? "Durable-open interruption during GrantNotification; grants retained.";
                                request.NativeError = notifyFault.NativeError;
                                request.NativeFailureOutcome = NativeRangeOutcome.Failed;
                                request.CompletionGeneration++;
                                _activeRequests.Remove(request.RequestId);
                            }
                            return new LockRequestResult(false, request, held, request.FailureDetail, DaoError: null, NativeError: notifyFault.NativeError, NativeFailureOutcome: NativeRangeOutcome.Failed);
                        }

                        return SettleCancelledOrFailedWithGrants(
                            request,
                            held,
                            acquiredNative,
                            localLocks,
                            localLifetime,
                            activeNativeAdapter,
                            isCancellation: false,
                            lateGrantReceived: true,
                            failureDetail: notifyFault.Detail ?? $"Network fault during GrantNotification ({notifyFault.Disposition}).",
                            nativeError: notifyFault.NativeError,
                            nativeFailureOutcome: NativeRangeOutcome.Failed,
                            networkSupervisor: networkSupervisor);
                    }

                    if (!networkSupervisor.TryRegisterGrant(grant, nativeReq, out string? grantRegRefusal))
                    {
                        acquiredNative.Add((grant, natResult.BorrowedExisting));
                        lock (_latch)
                        {
                            request.AcquiredGrantOwners.Add(grant);
                        }
                        held.AddExactNativeGrant(grant, natResult.BorrowedExisting);
                        return SettleCancelledOrFailedWithGrants(
                            request,
                            held,
                            acquiredNative,
                            localLocks,
                            localLifetime,
                            activeNativeAdapter,
                            isCancellation: false,
                            lateGrantReceived: true,
                            failureDetail: grantRegRefusal ?? "Network supervisor refused grant registration after acquisition.",
                            nativeError: null,
                            nativeFailureOutcome: NativeRangeOutcome.Failed,
                            networkSupervisor: networkSupervisor);
                    }
                }

                acquiredNative.Add((grant, natResult.BorrowedExisting));
                lock (_latch)
                {
                    request.AcquiredGrantOwners.Add(grant);
                }
                held.AddExactNativeGrant(grant, natResult.BorrowedExisting);

                // F-78: If cancellation or stale incarnation occurred while the native call was in flight and a grant
                // arrived anyway, that late grant remains owned until explicitly released!
                if (IsCancelledOrStale(request, currentOwnerIncarnation, cancellation))
                {
                    return SettleCancelledOrFailedWithGrants(
                        request,
                        held,
                        acquiredNative,
                        localLocks,
                        localLifetime,
                        activeNativeAdapter,
                        isCancellation: true,
                        lateGrantReceived: true,
                        failureDetail: "Late native grant arrived after cancellation or Close; grant retained and settled via exact release (F-78).",
                        nativeError: null,
                        nativeFailureOutcome: NativeRangeOutcome.Aborted,
                        networkSupervisor: networkSupervisor);
                }
                continue;
            }

            // Native acquisition i failed or aborted. Release any earlier native grants 0..i-1 and local claims.
            bool abortedByCancellation = natResult.Outcome == NativeRangeOutcome.Aborted
                || IsCancelledOrStale(request, currentOwnerIncarnation, cancellation);
            return SettleCancelledOrFailedWithGrants(
                request,
                held,
                acquiredNative,
                localLocks,
                localLifetime,
                activeNativeAdapter,
                isCancellation: abortedByCancellation,
                lateGrantReceived: false,
                failureDetail: natResult.FailureDetail ?? $"Native range request {nativeReq.RequestId} failed ({natResult.Outcome}).",
                nativeError: natResult.NativeError,
                nativeFailureOutcome: abortedByCancellation ? NativeRangeOutcome.Aborted : natResult.Outcome,
                networkSupervisor: networkSupervisor);
        }

        lock (_latch)
        {
            request.State = LockRequestState.Granted;
            request.PrimaryOutcome = LockRequestPrimaryOutcome.Granted;
            request.SecondaryReleaseOutcome = SecondaryReleaseOutcome.NotNeeded;
            request.CompletionGeneration++;
            _activeRequests.Remove(request.RequestId);
        }
        return new LockRequestResult(true, request, held);
    }

    /// <summary>
    /// Retry releasing any <see cref="HeldGrantSet.RemainingReleaseObligations"/> retained after a failed/uncertain
    /// release (II-09 §28 F-78).
    /// </summary>
    public bool RetryRetainedReleases(LockRequest request, HeldGrantSet grants, INativeRangeAdapter adapter)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(grants);
        ArgumentNullException.ThrowIfNull(adapter);

        List<NativeGrant> pending = [.. grants.RemainingReleaseObligations];
        bool allReleased = true;
        for (int i = pending.Count - 1; i >= 0; i--)
        {
            NativeGrant grant = pending[i];
            NativeRangeReleaseResult rel = ReleaseGrantExact(adapter, grant, request.LockerId);
            if (rel.Succeeded)
            {
                grants.RemoveSettledObligation(grant);
            }
            else
            {
                allReleased = false;
            }
        }

        lock (_latch)
        {
            if (allReleased)
            {
                request.State = LockRequestState.Settled;
                request.SecondaryReleaseOutcome = SecondaryReleaseOutcome.Released;
                request.CompletionGeneration++;
            }
            else
            {
                request.State = LockRequestState.RetainedReleaseObligation;
                request.SecondaryReleaseOutcome = SecondaryReleaseOutcome.ReleaseFailedRetained;
            }
        }
        return allReleased;
    }

    private bool IsCancelledOrStale(LockRequest request, Func<ulong>? currentOwnerIncarnation, CancellationToken cancellation)
    {
        bool cancelled;
        lock (_latch)
        {
            if (cancellation.IsCancellationRequested)
            {
                request.CancellationRequested = true;
            }
            cancelled = request.CancellationRequested;
        }
        if (cancelled)
        {
            return true;
        }
        if (currentOwnerIncarnation is not null && currentOwnerIncarnation() != request.OwnerIncarnation)
        {
            return true;
        }
        return false;
    }

    private LockRequestResult SettlePreNativeCancellation(LockRequest request)
    {
        lock (_latch)
        {
            request.State = LockRequestState.Settled;
            request.PrimaryOutcome = LockRequestPrimaryOutcome.CancelledBeforeGrant;
            request.SecondaryReleaseOutcome = SecondaryReleaseOutcome.NotNeeded;
            request.FailureDetail = "Request cancelled or owner incarnation closed before native submission.";
            request.CompletionGeneration++;
            _activeRequests.Remove(request.RequestId);
        }
        return new LockRequestResult(false, request, null, request.FailureDetail);
    }

    private LockRequestResult SettleCancelledOrFailedWithGrants(
        LockRequest request,
        HeldGrantSet held,
        List<(NativeGrant Grant, bool Borrowed)> acquiredNative,
        LocalLockManager localLocks,
        LockLifetime localLifetime,
        INativeRangeAdapter nativeAdapter,
        bool isCancellation,
        bool lateGrantReceived,
        string failureDetail,
        int? nativeError,
        NativeRangeOutcome? nativeFailureOutcome = null,
        NetworkSessionSupervisor? networkSupervisor = null)
    {
        lock (_latch)
        {
            request.State = lateGrantReceived
                ? LockRequestState.LateGrantAwaitingRelease
                : LockRequestState.Releasing;
        }

        bool anyReleaseFailed = false;
        for (int j = acquiredNative.Count - 1; j >= 0; j--)
        {
            NativeGrant grant = acquiredNative[j].Grant;
            if (networkSupervisor is not null)
            {
                NetworkFaultInjectionDecision unlockFault = networkSupervisor.CheckFaultBoundary(
                    NetworkFaultBoundary.Unlock,
                    grant.OriginalRequestId,
                    request.RequestId,
                    request.LockerId,
                    targetDetail: $"grant={grant.GrantId}");
                if (unlockFault.InjectFault)
                {
                    grant.MarkReleaseFailedRetained(unlockFault.Detail ?? $"Network fault at Unlock ({unlockFault.Disposition}).");
                    anyReleaseFailed = true;
                    held.RecordRemainingReleaseObligation(grant);
                    continue;
                }
            }
            NativeRangeReleaseResult rel = ReleaseGrantExact(nativeAdapter, grant, request.LockerId);
            if (rel.Succeeded)
            {
                held.RemoveSettledObligation(grant);
            }
            else
            {
                anyReleaseFailed = true;
                held.RecordRemainingReleaseObligation(grant);
            }
        }

        if (request.LocalConflictFootprint.Count > 0)
        {
            localLocks.Release(request.LockerId, [.. request.LocalConflictFootprint], localLifetime);
            held.ClearLocalClaims();
        }

        lock (_latch)
        {
            request.PrimaryOutcome = isCancellation
                ? (lateGrantReceived ? LockRequestPrimaryOutcome.CancelledWithLateGrant : LockRequestPrimaryOutcome.CancelledBeforeGrant)
                : LockRequestPrimaryOutcome.PlanFailed;

            if (acquiredNative.Count == 0)
            {
                request.SecondaryReleaseOutcome = SecondaryReleaseOutcome.NotNeeded;
                request.State = isCancellation ? LockRequestState.Settled : LockRequestState.Failed;
            }
            else if (anyReleaseFailed)
            {
                request.SecondaryReleaseOutcome = SecondaryReleaseOutcome.ReleaseFailedRetained;
                request.State = LockRequestState.RetainedReleaseObligation;
            }
            else
            {
                request.SecondaryReleaseOutcome = SecondaryReleaseOutcome.Released;
                request.State = isCancellation ? LockRequestState.Settled : LockRequestState.Failed;
            }
            request.FailureDetail = failureDetail;
            request.NativeError = nativeError;
            request.NativeFailureOutcome = nativeFailureOutcome;
            request.CompletionGeneration++;
            _activeRequests.Remove(request.RequestId);
        }

        return new LockRequestResult(
            false,
            request,
            anyReleaseFailed ? held : null,
            failureDetail,
            DaoError: null,
            NativeError: nativeError,
            NativeFailureOutcome: nativeFailureOutcome);
    }

    private static int CountDistinctAdditionalLockUnits(
        IReadOnlyList<LockResource> localFootprint,
        IReadOnlyList<NativeRangeRequest> expandedNativePlan,
        HashSet<LockResource> existingHeld)
    {
        HashSet<LockResource>? distinctLocal = null;
        int newLocalCount = 0;
        if (localFootprint.Count > 0)
        {
            distinctLocal = new HashSet<LockResource>(localFootprint.Count);
            foreach (LockResource res in localFootprint)
            {
                if (distinctLocal.Add(res) && !existingHeld.Contains(res))
                {
                    newLocalCount++;
                }
            }
        }
        int distinctLocalCount = distinctLocal?.Count ?? 0;

        int distinctNativeCount = 0;
        if (expandedNativePlan.Count > 0)
        {
            var distinctNative = new HashSet<(NativeResourceNamespace, ulong, ulong, NativeLockMode)>(expandedNativePlan.Count);
            foreach (NativeRangeRequest nativeReq in expandedNativePlan)
            {
                distinctNative.Add((nativeReq.ResourceNamespace, nativeReq.Offset, nativeReq.Length, nativeReq.SharedOrExclusive));
            }
            distinctNativeCount = distinctNative.Count;
        }

        // LocalConflictFootprint and ExpandedNativePlan are the local and native projections of the same logical locks;
        // never charge 2x by summing both counts, and charge only native ranges that exceed the local footprint.
        int extraNativeBeyondLocal = Math.Max(0, distinctNativeCount - distinctLocalCount);
        return newLocalCount + extraNativeBeyondLocal;
    }

    private static NativeRangeReleaseResult ReleaseGrantExact(INativeRangeAdapter adapter, NativeGrant grant, LockerId locker) =>
        adapter.Release(grant, locker);
}

/// <summary>Owned lease on a per-file <see cref="ExternalPublicationGate"/> (II-09 §24, F-77).</summary>
public sealed class ExternalPublicationGateLease : IDisposable
{
    private readonly ExternalPublicationGate _gate;
    private int _released;

    internal ExternalPublicationGateLease(
        ExternalPublicationGate gate,
        ulong attemptSerial,
        LockerId ownerLockerId,
        ulong gateEpoch)
    {
        _gate = gate;
        AttemptSerial = attemptSerial;
        OwnerLockerId = ownerLockerId;
        GateEpoch = gateEpoch;
    }

    public ulong AttemptSerial { get; }

    public LockerId OwnerLockerId { get; }

    public ulong GateEpoch { get; }

    public bool IsReleased => Volatile.Read(ref _released) != 0;

    public void ReleaseForReplan() => _gate.ReleaseForReplan(this);

    internal bool MarkReleased() => Interlocked.Exchange(ref _released, 1) == 0;

    public void Dispose() => _gate.Release(this);
}

/// <summary>
/// Per-file publication gate owned by a single <c>ResolutionAttempt</c> — never by a transaction lifetime
/// (II-09 §24, F-77). Releasing a still-private gate during <c>ReplanPhysicalPreparation</c> leaves transaction
/// grants and accepted semantic receipts untouched; waiting never spans another locker's future transaction-ending call.
/// </summary>
public sealed class ExternalPublicationGate
{
    private readonly Lock _latch = new();
    private ExternalPublicationGateLease? _current;
    private ulong _epoch;
    private ulong _replanReleases;

    public bool IsHeld
    {
        get
        {
            lock (_latch)
            {
                return _current is not null;
            }
        }
    }

    public ulong? OwnerAttemptSerial
    {
        get
        {
            lock (_latch)
            {
                return _current?.AttemptSerial;
            }
        }
    }

    public LockerId? OwnerLockerId
    {
        get
        {
            lock (_latch)
            {
                return _current?.OwnerLockerId;
            }
        }
    }

    public ulong ReplanReleases
    {
        get
        {
            lock (_latch)
            {
                return _replanReleases;
            }
        }
    }

    public bool TryEnter(
        ulong attemptSerial,
        LockerId ownerLockerId,
        out ExternalPublicationGateLease? lease,
        out string? refusalReason)
    {
        lock (_latch)
        {
            if (_current is { } active)
            {
                if (active.AttemptSerial == attemptSerial)
                {
                    lease = null;
                    refusalReason = $"Attempt {attemptSerial} already holds this file's publication gate (never reacquire as another transaction).";
                    return false;
                }
                lease = null;
                refusalReason = $"Publication gate is currently held by active ResolutionAttempt {active.AttemptSerial} (locker {active.OwnerLockerId.Value}).";
                return false;
            }

            lease = new ExternalPublicationGateLease(this, attemptSerial, ownerLockerId, ++_epoch);
            _current = lease;
            refusalReason = null;
            return true;
        }
    }

    /// <summary>
    /// Bounded wait for an active publication attempt (never waiting for another locker's future transaction-ending
    /// call). Calls <paramref name="scheduler"/> outside the gate latch.
    /// </summary>
    public bool TryEnterBounded(
        ulong attemptSerial,
        LockerId ownerLockerId,
        LockWaitPolicy waitPolicy,
        ILockScheduler scheduler,
        LockResource gateResource,
        out ExternalPublicationGateLease? lease,
        out string? refusalReason)
    {
        ArgumentNullException.ThrowIfNull(scheduler);
        int waits = 0;
        while (true)
        {
            LockerId currentHolder;
            lock (_latch)
            {
                if (_current is null)
                {
                    lease = new ExternalPublicationGateLease(this, attemptSerial, ownerLockerId, ++_epoch);
                    _current = lease;
                    refusalReason = null;
                    return true;
                }
                if (_current.AttemptSerial == attemptSerial)
                {
                    lease = null;
                    refusalReason = $"Attempt {attemptSerial} already holds this file's publication gate.";
                    return false;
                }
                currentHolder = _current.OwnerLockerId;
                if (waits >= waitPolicy.Retries)
                {
                    lease = null;
                    refusalReason = $"Publication gate held by active ResolutionAttempt {_current.AttemptSerial} after {waits} finite retries.";
                    return false;
                }
                waits++;
            }

            // Outside the latch: never block inside metadata latch while waiting for an active bounded attempt.
            scheduler.Wait(ownerLockerId, new LockConflict(gateResource, currentHolder, LockLifetime.UntilPublished), waitPolicy.Delay);
        }
    }

    public void Release(ExternalPublicationGateLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lock (_latch)
        {
            if (!ReferenceEquals(_current, lease) || !lease.MarkReleased())
            {
                return;
            }
            _current = null;
        }
    }

    public void ReleaseForReplan(ExternalPublicationGateLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lock (_latch)
        {
            if (!ReferenceEquals(_current, lease) || !lease.MarkReleased())
            {
                return;
            }
            _replanReleases++;
            _current = null;
        }
    }
}

/// <summary>One private page allocation reservation for <see cref="SharedAllocatorRebase"/> (II-09 §23, F-76).</summary>
public readonly record struct AllocationReservation(
    uint PageNumber,
    int GlobalByteOffset,
    byte GlobalFreeBitMask,
    int OwnerByteOffset,
    byte OwnerOwnedBitMask);

/// <summary>Conflict detected while rebasing private allocations onto a fresh committed bitmap (II-09 §23).</summary>
public readonly record struct AllocationRebaseConflict(
    uint PageNumber,
    bool GlobalBitAlreadyCleared,
    bool OwnerBitAlreadySet,
    string Detail);

/// <summary>Result of rebasing private allocation bitmaps onto fresh committed pages (II-09 §23, T-LOCK-43).</summary>
public sealed record AllocatorRebaseResult(
    bool Succeeded,
    byte[]? RebasedGlobalPage,
    byte[]? RebasedOwnerPage,
    AllocationRebaseConflict? Conflict = null);

/// <summary>
/// Rebase helper for shared global-free and owner-usage bitmaps (II-09 §23, Figure F-76, T-LOCK-43):
/// preserves sibling committed allocations on commit (<c>FF -> FD -> FC</c>, <c>00 -> 02 -> 03</c>) and discards
/// only private allocations on private rollback without overwriting sibling bits (<c>FD</c>/<c>02</c>).
/// </summary>
public static class SharedAllocatorRebase
{
    /// <summary>
    /// Construct an <see cref="AllocationReservation"/> matching Jet 4 / ACE inline usage-map layout where the global
    /// free map marks free=1 / allocated=0 and the owner bitmap marks unowned=0 / owned=1.
    /// </summary>
    public static AllocationReservation CreateReservation(
        uint pageNumber,
        int globalByteOffset = 0x0FCA,
        int ownerByteOffset = 0x0FCA,
        int bitShiftOffset = 80)
    {
        int bitIndex = checked((int)pageNumber - bitShiftOffset);
        if (bitIndex is < 0 or >= 8)
        {
            throw new ArgumentOutOfRangeException(nameof(pageNumber), $"Page {pageNumber} falls outside the single-byte window [{bitShiftOffset}, {bitShiftOffset + 7}].");
        }
        byte mask = (byte)(1 << bitIndex);
        return new AllocationReservation(pageNumber, globalByteOffset, mask, ownerByteOffset, mask);
    }

    public static AllocatorRebaseResult RebaseAllocations(
        ReadOnlySpan<byte> freshCommittedGlobalPage,
        ReadOnlySpan<byte> freshCommittedOwnerPage,
        IReadOnlyList<AllocationReservation> privateAllocations)
    {
        ArgumentNullException.ThrowIfNull(privateAllocations);

        byte[] globalCopy = freshCommittedGlobalPage.ToArray();
        byte[] ownerCopy = freshCommittedOwnerPage.ToArray();

        foreach (AllocationReservation alloc in privateAllocations)
        {
            if (alloc.GlobalByteOffset < 0 || alloc.GlobalByteOffset >= globalCopy.Length)
            {
                return new AllocatorRebaseResult(
                    false,
                    null,
                    null,
                    new AllocationRebaseConflict(alloc.PageNumber, false, false, $"Global bitmap offset 0x{alloc.GlobalByteOffset:X} is out of page bounds."));
            }
            if (alloc.OwnerByteOffset < 0 || alloc.OwnerByteOffset >= ownerCopy.Length)
            {
                return new AllocatorRebaseResult(
                    false,
                    null,
                    null,
                    new AllocationRebaseConflict(alloc.PageNumber, false, false, $"Owner bitmap offset 0x{alloc.OwnerByteOffset:X} is out of page bounds."));
            }

            bool globalCleared = (globalCopy[alloc.GlobalByteOffset] & alloc.GlobalFreeBitMask) == 0;
            bool ownerSet = (ownerCopy[alloc.OwnerByteOffset] & alloc.OwnerOwnedBitMask) != 0;
            if (globalCleared || ownerSet)
            {
                return new AllocatorRebaseResult(
                    false,
                    null,
                    null,
                    new AllocationRebaseConflict(
                        alloc.PageNumber,
                        globalCleared,
                        ownerSet,
                        $"Allocation rebase conflict on page {alloc.PageNumber}: sibling already claimed bitmap bit (globalFreeCleared={globalCleared}, ownerBitSet={ownerSet})."));
            }

            globalCopy[alloc.GlobalByteOffset] = (byte)(globalCopy[alloc.GlobalByteOffset] & ~alloc.GlobalFreeBitMask);
            ownerCopy[alloc.OwnerByteOffset] = (byte)(ownerCopy[alloc.OwnerByteOffset] | alloc.OwnerOwnedBitMask);
        }

        return new AllocatorRebaseResult(true, globalCopy, ownerCopy);
    }

    /// <summary>
    /// Record private bitmap deltas in <paramref name="overlay"/> using <see cref="BitDelta"/> so cache publication
    /// rebases cleanly onto sibling committed bitmap bits (T-LOCK-43).
    /// </summary>
    public static EditResult ApplyToOverlay(
        PrivateOverlay overlay,
        ulong globalMapPage,
        ulong ownerMapPage,
        in AllocationReservation reservation)
    {
        ArgumentNullException.ThrowIfNull(overlay);
        overlay.BeginScope();
        bool committed = false;
        try
        {
            EditResult globalEdit = overlay.Edit(globalMapPage, new BitDelta(reservation.GlobalByteOffset, Set: 0, Clear: reservation.GlobalFreeBitMask));
            if (!globalEdit.Succeeded)
            {
                return globalEdit;
            }
            EditResult ownerEdit = overlay.Edit(ownerMapPage, new BitDelta(reservation.OwnerByteOffset, Set: reservation.OwnerOwnedBitMask, Clear: 0));
            if (!ownerEdit.Succeeded)
            {
                return ownerEdit;
            }
            overlay.CommitScope();
            committed = true;
            return ownerEdit;
        }
        finally
        {
            if (!committed && !overlay.Disposed && !overlay.Cache.IsClosed)
            {
                overlay.RollbackScope();
            }
        }
    }
}

/// <summary>Profile-controlled disposition policy for retired LV/data pages (II-09 §26, T-LOCK-47).</summary>
public enum RetiredPageReusePolicy : byte
{
    Unqualified,
    DelayUntilLastUserCloses,
    RequireSingleUserAndLaterLvAdd,
}

/// <summary>Lifecycle state of a retired page inside <see cref="RetiredPageQuarantine"/>.</summary>
public enum RetiredPageState : byte
{
    Quarantined,
    EligibleForReuse,
    Reused,
}

/// <summary>Snapshot entry for a retired page tracked by <see cref="RetiredPageQuarantine"/>.</summary>
public sealed record RetiredPageRecord(
    uint PageNumber,
    LockerId RetiringOwner,
    RetiredPageState State,
    bool IsNativeMapFree,
    IReadOnlyList<LockerId> ActiveParticipantsAtRetirement);

/// <summary>Active memo-value read hold matching R-LOCK-4 WRITE-LV (<c>3186</c>, <c>q2/write-lv-replace-after-memo-read</c>).</summary>
public readonly record struct MemoReadHold(LockerId Reader, uint RowRootPage, byte RowSlot, uint LvPage);

/// <summary>
/// Active LV-definition-to-chunk capture or registered <see cref="ReadView"/> hold preventing early LVAL retirement,
/// native-map freeing, or reuse while a local or external reader references <see cref="LvPage"/> (II-09 §26, T-LOCK-47).
/// </summary>
public readonly record struct ActiveLvCaptureHold(
    ulong CaptureId,
    LockerId Reader,
    uint LvPage,
    ulong? RegisteredViewSerial,
    bool IsExternalReader);

/// <summary>
/// Manages retired LV/data pages, active memo-reader holds, and live LV-definition->chunk / <see cref="ReadView"/>
/// captures (II-09 §26, R-LOCK-4 <c>WRITE-LV</c>, T-LOCK-47).
/// Ensures a quarantined page stays marked non-free in the native allocation map until the active sharing profile's
/// reuse transition completes and every referencing local/external view or capture releases it (never putting a page
/// on a private-only do-not-reuse list while marking it free for external ACE).
/// </summary>
public sealed class RetiredPageQuarantine
{
    private readonly Lock _latch = new();
    private readonly Dictionary<uint, RetiredPageEntry> _retired = [];
    private readonly List<MemoReadHold> _memoHolds = [];
    private readonly List<ActiveLvCaptureHold> _lvCaptureHolds = [];
    private readonly HashSet<LockerId> _activeParticipants = [];
    private ulong _nextCaptureId;

    public RetiredPageQuarantine(RetiredPageReusePolicy policy, IReadOnlyList<string> supportingCaptureIds)
    {
        Policy = policy;
        SupportingCaptureIds = supportingCaptureIds ?? [];
    }

    public RetiredPageReusePolicy Policy { get; }

    public IReadOnlyList<string> SupportingCaptureIds { get; }

    public bool IsQualified => Policy != RetiredPageReusePolicy.Unqualified && SupportingCaptureIds.Count > 0;

    public void RegisterParticipant(LockerId participant)
    {
        lock (_latch)
        {
            if (_activeParticipants.Add(participant))
            {
                OnParticipantJoinedLocked();
            }
        }
    }

    public void UnregisterParticipant(LockerId participant)
    {
        lock (_latch)
        {
            _activeParticipants.Remove(participant);
            _memoHolds.RemoveAll(h => h.Reader == participant);
            _lvCaptureHolds.RemoveAll(h => h.Reader == participant && h.RegisteredViewSerial is null);
            foreach (RetiredPageEntry entry in _retired.Values)
            {
                entry.RemainingConcurrentParticipants.Remove(participant);
            }
            EvaluateEligibilityLocked();
        }
    }

    /// <summary>
    /// Register an active LV-definition-to-chunk capture or registered <see cref="ReadView"/> reference to
    /// <paramref name="lvPage"/> (II-09 §26, T-LOCK-47). While held, <paramref name="lvPage"/> cannot be marked free
    /// in the native global/object map or reused.
    /// </summary>
    public ActiveLvCaptureHold RegisterLvCaptureHold(
        LockerId reader,
        uint lvPage,
        ulong? registeredViewSerial = null,
        bool isExternalReader = false)
    {
        lock (_latch)
        {
            if (_activeParticipants.Add(reader))
            {
                OnParticipantJoinedLocked();
            }
            var hold = new ActiveLvCaptureHold(++_nextCaptureId, reader, lvPage, registeredViewSerial, isExternalReader);
            _lvCaptureHolds.Add(hold);
            return hold;
        }
    }

    /// <summary>Release a previously registered <see cref="ActiveLvCaptureHold"/> and re-evaluate reuse eligibility.</summary>
    public bool ReleaseLvCaptureHold(ulong captureId)
    {
        lock (_latch)
        {
            int removed = _lvCaptureHolds.RemoveAll(h => h.CaptureId == captureId);
            if (removed > 0)
            {
                EvaluateEligibilityLocked();
                return true;
            }
            return false;
        }
    }

    /// <summary>Release all LV capture holds associated with a closed <see cref="ReadView"/> serial.</summary>
    public int ReleaseReadViewHolds(ulong registeredViewSerial)
    {
        lock (_latch)
        {
            int removed = _lvCaptureHolds.RemoveAll(h => h.RegisteredViewSerial == registeredViewSerial);
            if (removed > 0)
            {
                EvaluateEligibilityLocked();
            }
            return removed;
        }
    }

    /// <summary>Active LV-definition->chunk or <see cref="ReadView"/> holds referencing <paramref name="lvPage"/>.</summary>
    public IReadOnlyList<ActiveLvCaptureHold> GetActiveLvHolds(uint lvPage)
    {
        lock (_latch)
        {
            return [.. _lvCaptureHolds.Where(h => h.LvPage == lvPage)];
        }
    }

    /// <summary>
    /// Guard native global/object allocation map release for a retired LVAL page (II-09 §26, T-LOCK-47): refuses to
    /// mark the native map bit free while the page is quarantined or referenced by any active local/external view or
    /// LV capture (preventing private-only quarantine with a prematurely freed native bitmap).
    /// </summary>
    public bool TryReleaseNativeMapBit(uint pageNumber, LockerId owner, out string? refusalReason)
    {
        lock (_latch)
        {
            if (!_retired.TryGetValue(pageNumber, out RetiredPageEntry? entry))
            {
                refusalReason = null;
                return true;
            }

            if (!IsQualified)
            {
                refusalReason = $"NotModelled.UnqualifiedRetiredPagePolicy: cannot mark native map free for retired page {pageNumber} without qualified capture.";
                return false;
            }

            if (HasActiveLvReferenceLocked(pageNumber, out string? activeRefDetail))
            {
                refusalReason = $"Cannot mark native map free for retired LV page {pageNumber}: {activeRefDetail}";
                return false;
            }

            if (Policy == RetiredPageReusePolicy.DelayUntilLastUserCloses && !entry.AllUsersClosedSinceRetirement)
            {
                if (_activeParticipants.Count > 1
                    || (_activeParticipants.Count == 1 && !_activeParticipants.Contains(owner))
                    || entry.RemainingConcurrentParticipants.Count > 0)
                {
                    refusalReason = $"Retired LV page {pageNumber} remains quarantined while other participants are active (activeParticipants={_activeParticipants.Count}, remainingConcurrent={entry.RemainingConcurrentParticipants.Count}); native map bit must remain non-free (II-09 §26).";
                    return false;
                }
            }

            bool singleUserDelayEligible = Policy == RetiredPageReusePolicy.DelayUntilLastUserCloses
                && owner == entry.RetiringOwner
                && _activeParticipants.Count == 1
                && _activeParticipants.Contains(owner)
                && entry.RemainingConcurrentParticipants.Count == 0;
            if (entry.State != RetiredPageState.EligibleForReuse && !singleUserDelayEligible)
            {
                refusalReason = $"Retired LV page {pageNumber} is still {entry.State} (activeParticipants={_activeParticipants.Count}); native map bit must remain non-free (II-09 §26).";
                return false;
            }

            if (singleUserDelayEligible)
            {
                entry.State = RetiredPageState.EligibleForReuse;
            }
            entry.IsNativeMapFree = true;
            refusalReason = null;
            return true;
        }
    }

    /// <summary>
    /// Register that <paramref name="reader"/> has read the memo field of <c>(rowRootPage, rowSlot)</c> backed by
    /// <paramref name="lvPage"/> (R-LOCK-4 WRITE-LV: blocks replacing that row's memo with DAO <c>3186</c> until closed).
    /// </summary>
    public void RegisterMemoRead(LockerId reader, uint rowRootPage, byte rowSlot, uint lvPage)
    {
        lock (_latch)
        {
            if (_activeParticipants.Add(reader))
            {
                OnParticipantJoinedLocked();
            }
            var hold = new MemoReadHold(reader, rowRootPage, rowSlot, lvPage);
            if (!_memoHolds.Contains(hold))
            {
                _memoHolds.Add(hold);
            }
        }
    }

    public void ReleaseMemoReads(LockerId reader)
    {
        lock (_latch)
        {
            _memoHolds.RemoveAll(h => h.Reader == reader);
            EvaluateEligibilityLocked();
        }
    }

    /// <summary>
    /// Side-effect-free check whether <paramref name="writer"/> may replace the memo on <c>(rowRootPage, rowSlot)</c>
    /// without retiring any LVAL page yet (II-09 §26, R-LOCK-4 <c>WRITE-LV</c>, H2).
    /// </summary>
    public bool CanReplaceMemo(
        LockerId writer,
        uint rowRootPage,
        byte rowSlot,
        out int? daoError,
        out string? detail)
    {
        lock (_latch)
        {
            foreach (MemoReadHold hold in _memoHolds)
            {
                if (hold.Reader != writer && hold.RowRootPage == rowRootPage && hold.RowSlot == rowSlot)
                {
                    daoError = 3186;
                    detail = $"Could not save; currently locked by user 'admin' (memo reader {hold.Reader.Value} holds row ({rowRootPage},{rowSlot})).";
                    return false;
                }
            }

            daoError = null;
            detail = null;
            return true;
        }
    }

    /// <summary>
    /// Commit-time atomic check and LVAL retirement (II-09 §26, R-LOCK-4 <c>WRITE-LV</c>): validates no other reader
    /// holds a memo read on <c>(rowRootPage, rowSlot)</c> and retires <paramref name="oldLvPage"/> only once publication
    /// commits. Call <see cref="CanReplaceMemo"/> during pre-flight validation so aborted writes never leak live pages
    /// into quarantine, or call <see cref="TryRollbackRetiredPage"/> if a speculative retirement rolls back.
    /// </summary>
    public bool CommitMemoReplacement(
        LockerId writer,
        uint rowRootPage,
        byte rowSlot,
        uint oldLvPage,
        out int? daoError,
        out string? detail,
        out RetiredPageRecord? retiredRecord)
    {
        lock (_latch)
        {
            foreach (MemoReadHold hold in _memoHolds)
            {
                if (hold.Reader != writer && hold.RowRootPage == rowRootPage && hold.RowSlot == rowSlot)
                {
                    daoError = 3186;
                    detail = $"Could not save; currently locked by user 'admin' (memo reader {hold.Reader.Value} holds row ({rowRootPage},{rowSlot})).";
                    retiredRecord = null;
                    return false;
                }
            }

            retiredRecord = oldLvPage != 0 ? RetirePageLocked(oldLvPage, writer) : null;
            daoError = null;
            detail = null;
            return true;
        }
    }

    /// <summary>
    /// Check whether <paramref name="writer"/> may replace the memo on <c>(rowRootPage, rowSlot)</c> and retire
    /// <paramref name="oldLvPage"/>. Active memo reads by another reader on the same row fail with <c>3186</c>
    /// (<c>q2/write-lv-replace-after-memo-read</c>); pending edits on the data page are checked separately (<c>3260</c>).
    /// </summary>
    public bool TryReplaceMemo(
        LockerId writer,
        uint rowRootPage,
        byte rowSlot,
        uint oldLvPage,
        out int? daoError,
        out string? detail) =>
        CommitMemoReplacement(writer, rowRootPage, rowSlot, oldLvPage, out daoError, out detail, out _);

    /// <summary>
    /// Roll back a pre-commit page retirement owned by <paramref name="retiringOwner"/> when the enclosing write or
    /// publication aborts before commit, provided the page has not already been marked free in the native map or reused.
    /// </summary>
    public bool TryRollbackRetiredPage(uint pageNumber, LockerId retiringOwner)
    {
        lock (_latch)
        {
            if (!_retired.TryGetValue(pageNumber, out RetiredPageEntry? entry)
                || entry.RetiringOwner != retiringOwner
                || entry.State == RetiredPageState.Reused
                || entry.IsNativeMapFree)
            {
                return false;
            }
            return _retired.Remove(pageNumber);
        }
    }

    public RetiredPageRecord RetirePage(uint pageNumber, LockerId retiringOwner)
    {
        lock (_latch)
        {
            return RetirePageLocked(pageNumber, retiringOwner);
        }
    }

    public bool TryAllocateRetiredPage(
        uint pageNumber,
        LockerId allocator,
        bool isLaterLvAddition,
        out string? refusalReason)
    {
        lock (_latch)
        {
            if (!_retired.TryGetValue(pageNumber, out RetiredPageEntry? entry))
            {
                refusalReason = null;
                return true;
            }

            if (!IsQualified)
            {
                refusalReason = $"NotModelled.UnqualifiedRetiredPagePolicy: retired page {pageNumber} reuse has no qualified profile capture.";
                return false;
            }

            if (HasActiveLvReferenceLocked(pageNumber, out string? activeRefDetail))
            {
                refusalReason = $"Retired page {pageNumber} cannot be reused while live references remain: {activeRefDetail}";
                return false;
            }

            if (Policy == RetiredPageReusePolicy.DelayUntilLastUserCloses)
            {
                if (_activeParticipants.Count > 1 || (_activeParticipants.Count == 1 && !_activeParticipants.Contains(allocator)))
                {
                    refusalReason = $"Retired page {pageNumber} remains quarantined until other active participants close ({_activeParticipants.Count} active).";
                    return false;
                }
                if (entry.RemainingConcurrentParticipants.Count > 0)
                {
                    refusalReason = $"Retired page {pageNumber} remains quarantined until concurrent retirement participants close ({entry.RemainingConcurrentParticipants.Count} remaining).";
                    return false;
                }
                bool soleRetiringOwner = _activeParticipants.Count == 1
                    && _activeParticipants.Contains(allocator)
                    && allocator == entry.RetiringOwner;
                if (entry.State == RetiredPageState.Quarantined && _activeParticipants.Count > 0 && !soleRetiringOwner)
                {
                    refusalReason = $"Retired page {pageNumber} awaits last-user close before native map reuse.";
                    return false;
                }
            }
            else if (Policy == RetiredPageReusePolicy.RequireSingleUserAndLaterLvAdd)
            {
                if (_activeParticipants.Count > 1
                    || (_activeParticipants.Count == 1 && !_activeParticipants.Contains(allocator))
                    || !isLaterLvAddition)
                {
                    refusalReason = $"Retired page {pageNumber} requires single-user condition and a later LV addition before reuse.";
                    return false;
                }
            }

            entry.State = RetiredPageState.Reused;
            entry.IsNativeMapFree = false;
            _retired.Remove(pageNumber);
            refusalReason = null;
            return true;
        }
    }

    public RetiredPageRecord? GetRecord(uint pageNumber)
    {
        lock (_latch)
        {
            return _retired.TryGetValue(pageNumber, out RetiredPageEntry? entry) ? entry.ToRecord() : null;
        }
    }

    private RetiredPageRecord RetirePageLocked(uint pageNumber, LockerId retiringOwner)
    {
        _activeParticipants.Add(retiringOwner);
        var otherAtRetirement = new HashSet<LockerId>(_activeParticipants);
        otherAtRetirement.Remove(retiringOwner);
        var entry = new RetiredPageEntry(pageNumber, retiringOwner, [.. _activeParticipants], otherAtRetirement)
        {
            State = RetiredPageState.Quarantined,
            IsNativeMapFree = false, // II-09 §26: keep retired page non-free in native map while quarantined
        };
        _retired[pageNumber] = entry;
        return entry.ToRecord();
    }

    private bool HasActiveLvReferenceLocked(uint pageNumber, out string? detail)
    {
        foreach (MemoReadHold hold in _memoHolds)
        {
            if (hold.LvPage == pageNumber)
            {
                detail = $"active memo reader hold by locker {hold.Reader.Value} on row ({hold.RowRootPage},{hold.RowSlot}); native map remains non-free.";
                return true;
            }
        }
        foreach (ActiveLvCaptureHold hold in _lvCaptureHolds)
        {
            if (hold.LvPage == pageNumber)
            {
                string kind = hold.IsExternalReader ? "external" : "local";
                string viewSuffix = hold.RegisteredViewSerial is { } serial ? $" (ReadView serial {serial})" : string.Empty;
                detail = $"active {kind} LV capture {hold.CaptureId} held by locker {hold.Reader.Value}{viewSuffix}; native map remains non-free.";
                return true;
            }
        }
        detail = null;
        return false;
    }

    private void OnParticipantJoinedLocked()
    {
        if (Policy != RetiredPageReusePolicy.DelayUntilLastUserCloses)
        {
            return;
        }
        foreach (RetiredPageEntry entry in _retired.Values)
        {
            if (!entry.AllUsersClosedSinceRetirement
                && !entry.IsNativeMapFree
                && entry.State == RetiredPageState.EligibleForReuse
                && (_activeParticipants.Count > 1 || !_activeParticipants.Contains(entry.RetiringOwner)))
            {
                entry.State = RetiredPageState.Quarantined;
            }
        }
    }

    private void EvaluateEligibilityLocked()
    {
        if (!IsQualified)
        {
            return;
        }
        foreach (RetiredPageEntry entry in _retired.Values)
        {
            if (entry.State != RetiredPageState.Quarantined || HasActiveLvReferenceLocked(entry.PageNumber, out _))
            {
                continue;
            }
            bool allClosed = _activeParticipants.Count == 0;
            if (allClosed)
            {
                entry.AllUsersClosedSinceRetirement = true;
                entry.State = RetiredPageState.EligibleForReuse;
                continue;
            }
            bool soleRetiringOwnerLeft = Policy == RetiredPageReusePolicy.DelayUntilLastUserCloses
                && _activeParticipants.Count == 1
                && _activeParticipants.Contains(entry.RetiringOwner)
                && entry.RemainingConcurrentParticipants.Count == 0;
            if (soleRetiringOwnerLeft)
            {
                entry.State = RetiredPageState.EligibleForReuse;
            }
        }
    }

    private sealed class RetiredPageEntry(
        uint pageNumber,
        LockerId retiringOwner,
        IReadOnlyList<LockerId> participants,
        HashSet<LockerId> remainingConcurrentParticipants)
    {
        public uint PageNumber { get; } = pageNumber;
        public LockerId RetiringOwner { get; } = retiringOwner;
        public RetiredPageState State { get; set; } = RetiredPageState.Quarantined;
        public bool IsNativeMapFree { get; set; }
        public bool AllUsersClosedSinceRetirement { get; set; }
        public IReadOnlyList<LockerId> Participants { get; } = participants;
        public HashSet<LockerId> RemainingConcurrentParticipants { get; } = remainingConcurrentParticipants;

        public RetiredPageRecord ToRecord() => new(PageNumber, RetiringOwner, State, IsNativeMapFree, Participants);
    }
}

/// <summary>Result of checking <c>dbMaxLocksPerFile</c> before acquiring additional locks (II-09 §26, WRITE-PROMOTE).</summary>
public readonly record struct LockBudgetOutcome(
    bool Exceeded,
    int? DaoError,
    int RecordsAffected,
    bool TransactionRemainsUsable,
    bool RollbackAvailable,
    int HeldLockCount,
    int RequestedLockCount,
    int MaxLocksPerFile,
    string? Detail = null);

/// <summary>Result of attempting a profile-controlled page-to-table lock promotion (II-09 §26, T-LOCK-47).</summary>
public sealed record LockPromotionOutcome(
    bool Promoted,
    bool RetainedOriginalPageGrants,
    NativeGrant? TableGrant,
    IReadOnlyList<NativeGrant> RetainedPageGrants,
    string Detail);

/// <summary>
/// Enforces <c>dbMaxLocksPerFile</c> (<c>3035</c>) without silently committing, splitting transactions, or dropping
/// required transaction locks, and guards page-to-table promotion retention (II-09 §26, R-LOCK-4 <c>WRITE-PROMOTE</c>,
/// <c>evidence/r-lock-3-4-txn/write-promote-bulk-update</c>, <c>T-LOCK-47</c>).
/// </summary>
public sealed class LockBudgetPolicy
{
    public const int MaxLocksPerFileDaoError = 3035;

    public LockBudgetPolicy(int maxLocksPerFile = 9500)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxLocksPerFile);
        MaxLocksPerFile = maxLocksPerFile;
    }

    public int MaxLocksPerFile { get; }

    public LockBudgetOutcome TryReserve(
        LockerId locker,
        int additionalLocks,
        IReadOnlyCollection<LockResource> currentHeldLocks)
    {
        ArgumentNullException.ThrowIfNull(currentHeldLocks);
        int current = currentHeldLocks.Count;
        int total = checked(current + Math.Max(additionalLocks, 0));
        if (total > MaxLocksPerFile)
        {
            return new LockBudgetOutcome(
                Exceeded: true,
                DaoError: MaxLocksPerFileDaoError,
                RecordsAffected: 0,
                TransactionRemainsUsable: true,
                RollbackAvailable: true,
                HeldLockCount: current,
                RequestedLockCount: additionalLocks,
                MaxLocksPerFile: MaxLocksPerFile,
                Detail: $"File sharing lock count exceeded ({total} > dbMaxLocksPerFile={MaxLocksPerFile}) for locker {locker.Value}; statement refused 3035 without silent commit or dropped grants.");
        }

        return new LockBudgetOutcome(
            Exceeded: false,
            DaoError: null,
            RecordsAffected: 0,
            TransactionRemainsUsable: true,
            RollbackAvailable: true,
            HeldLockCount: current,
            RequestedLockCount: additionalLocks,
            MaxLocksPerFile: MaxLocksPerFile);
    }

    /// <summary>
    /// Attempt page-to-table lock promotion only when <paramref name="profile"/> establishes a qualified threshold.
    /// Individual page <see cref="NativeGrant"/>s remain retained throughout and are NEVER released if promotion fails,
    /// is uncertain, or is unqualified (II-09 §26, T-LOCK-47).
    /// </summary>
    public static LockPromotionOutcome TryPromotePageLocksToTable(
        LockerId locker,
        IReadOnlyList<NativeGrant> heldPageGrants,
        NativeSharingProfile profile,
        INativeRangeAdapter adapter,
        NativeRangeRequest tablePromotionRequest)
    {
        ArgumentNullException.ThrowIfNull(heldPageGrants);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(adapter);
        ArgumentNullException.ThrowIfNull(tablePromotionRequest);

        int? threshold = profile.EngineAndFileContext.PageToTablePromotionThreshold;
        if (threshold is null)
        {
            return new LockPromotionOutcome(
                Promoted: false,
                RetainedOriginalPageGrants: true,
                TableGrant: null,
                RetainedPageGrants: [.. heldPageGrants],
                Detail: "No page-to-table promotion observed in active profile (WRITE-PROMOTE); all page grants retained intact.");
        }

        if (!profile.StructuralAndAllocationRecipes.IsQualified)
        {
            return new LockPromotionOutcome(
                Promoted: false,
                RetainedOriginalPageGrants: true,
                TableGrant: null,
                RetainedPageGrants: [.. heldPageGrants],
                Detail: "NotModelled.UnqualifiedPromotionPolicy: StructuralAndAllocationRecipes lacks supporting captures; page grants retained intact.");
        }

        if (heldPageGrants.Count < threshold.Value)
        {
            return new LockPromotionOutcome(
                Promoted: false,
                RetainedOriginalPageGrants: true,
                TableGrant: null,
                RetainedPageGrants: [.. heldPageGrants],
                Detail: $"Held page grants ({heldPageGrants.Count}) below profile promotion threshold ({threshold.Value}); page grants retained.");
        }

        NativeRangeAcquireResult promotedResult = adapter.Acquire(tablePromotionRequest, canonicalAliasGroup: null);
        if (!promotedResult.Granted || promotedResult.Grant is null)
        {
            return new LockPromotionOutcome(
                Promoted: false,
                RetainedOriginalPageGrants: true,
                TableGrant: null,
                RetainedPageGrants: [.. heldPageGrants],
                Detail: $"Table promotion acquisition failed or remained uncertain ({promotedResult.FailureDetail ?? promotedResult.Outcome.ToString()}); all {heldPageGrants.Count} page grants retained intact.");
        }

        // Only after broader table lock succeeds may individual page grants be released by protocol order.
        List<NativeGrant> stillRetained = [];
        foreach (NativeGrant pageGrant in heldPageGrants)
        {
            NativeRangeReleaseResult rel = adapter.Release(pageGrant, locker);
            if (!rel.Succeeded)
            {
                stillRetained.Add(pageGrant);
            }
        }

        return new LockPromotionOutcome(
            Promoted: true,
            RetainedOriginalPageGrants: stillRetained.Count > 0,
            TableGrant: promotedResult.Grant,
            RetainedPageGrants: stillRetained,
            Detail: stillRetained.Count == 0
                ? $"Promoted {heldPageGrants.Count} page grants to table grant {promotedResult.Grant.GrantId} and released individual grants."
                : $"Table grant {promotedResult.Grant.GrantId} acquired; retained {stillRetained.Count} page grants whose release failed.");
    }
}

/// <summary>Lifecycle state of an explicit <see cref="LockPromotionAttempt"/> (II-09 §26, T-LOCK-47).</summary>
public enum LockPromotionState : byte
{
    Prepared,
    AcquiringTableGrant,
    ReleasingPageGrants,
    Promoted,
    ContentionRolledBack,
    UnqualifiedRetained,
    PartialReleaseRetained,
}

/// <summary>Reason why page-to-table lock promotion was attempted (II-09 §26, R-LOCK-4 WRITE-PROMOTE).</summary>
public enum LockPromotionTrigger : byte
{
    LockBudgetThresholdExceeded,
    SchemaOrBulkPromotionRequested,
}

/// <summary>
/// Full typed outcome of an atomic <see cref="LockPromotionAttempt"/> (II-09 §26, R-LOCK-4 WRITE-PROMOTE, T-LOCK-47).
/// Guarantees original page grants are NEVER silently dropped before table confirmation and promotion failure NEVER
/// causes an early commit.
/// </summary>
public sealed record LockPromotionAttemptResult(
    bool Promoted,
    LockPromotionState State,
    LockPromotionTrigger Trigger,
    bool OriginalPageGrantsRetained,
    bool CommittedEarly,
    int? DaoError,
    NativeGrant? TableGrant,
    IReadOnlyList<NativeGrant> RetainedPageGrants,
    IReadOnlyList<NativeGrant> RetainedReleaseObligations,
    string Detail);

/// <summary>
/// Explicit page-to-table lock promotion state machine (II-09 §26, R-LOCK-4 <c>WRITE-PROMOTE</c>, <c>T-LOCK-47</c>).
/// Upgrades held page/record locks to a table-level lock while preserving atomic lock-order safety:
/// <list type="bullet">
/// <item>Validates handle incarnation (if a <see cref="NetworkSessionSupervisor"/> is bound) before promotion.</item>
/// <item>Retains all original page grants until the broader table grant is confirmed (zero silent gap).</item>
/// <item>On contention with another active participant, keeps original page grants intact, never commits early, and
/// surfaces exact ACE contention (<c>3260</c> cross-process, <c>3188</c> same-process session, <c>3218</c> row-mode).</item>
/// </list>
/// </summary>
public sealed class LockPromotionAttempt
{
    public LockPromotionAttempt(
        LockerId locker,
        ulong tableDefPage,
        LockPromotionTrigger trigger,
        IReadOnlyList<NativeGrant> heldPageGrants,
        NativeRangeRequest tablePromotionRequest,
        bool isSameProcessConflictMode = false,
        bool isRowLockGranularity = false)
    {
        ArgumentNullException.ThrowIfNull(heldPageGrants);
        ArgumentNullException.ThrowIfNull(tablePromotionRequest);
        Locker = locker;
        TableDefPage = tableDefPage;
        Trigger = trigger;
        HeldPageGrants = [.. heldPageGrants];
        TablePromotionRequest = tablePromotionRequest;
        IsSameProcessConflictMode = isSameProcessConflictMode;
        IsRowLockGranularity = isRowLockGranularity;
    }

    public LockerId Locker { get; }

    public ulong TableDefPage { get; }

    public LockPromotionTrigger Trigger { get; }

    public IReadOnlyList<NativeGrant> HeldPageGrants { get; }

    public NativeRangeRequest TablePromotionRequest { get; }

    public bool IsSameProcessConflictMode { get; }

    public bool IsRowLockGranularity { get; }

    public LockPromotionState State { get; private set; } = LockPromotionState.Prepared;

    public LockPromotionAttemptResult Execute(
        NativeSharingProfile profile,
        INativeRangeAdapter adapter,
        LockBudgetPolicy? budgetPolicy = null,
        LocalLockManager? localLocks = null,
        NetworkSessionSupervisor? networkSupervisor = null,
        CoordinationMeasurementTracker? tracker = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(adapter);
        if (State != LockPromotionState.Prepared)
        {
            throw new InvalidOperationException($"LockPromotionAttempt has already executed (State={State}); create a new attempt.");
        }

        // Verify network handle incarnation validity for every original page grant before attempting promotion.
        if (networkSupervisor is not null)
        {
            if (!networkSupervisor.CanAdmitFreshOperation(isMutation: true, out string? netRefusal))
            {
                State = LockPromotionState.ContentionRolledBack;
                return new LockPromotionAttemptResult(
                    Promoted: false,
                    State: State,
                    Trigger: Trigger,
                    OriginalPageGrantsRetained: true,
                    CommittedEarly: false,
                    DaoError: 3260,
                    TableGrant: null,
                    RetainedPageGrants: HeldPageGrants,
                    RetainedReleaseObligations: [],
                    Detail: $"Promotion refused by network session supervisor without dropping page grants or committing early: {netRefusal}");
            }

            foreach (NativeGrant pageGrant in HeldPageGrants)
            {
                GrantOwnershipCheck check = networkSupervisor.ValidateGrantForCurrentIncarnation(pageGrant);
                if (!check.ValidForCurrentHandle)
                {
                    State = LockPromotionState.ContentionRolledBack;
                    return new LockPromotionAttemptResult(
                        Promoted: false,
                        State: State,
                        Trigger: Trigger,
                        OriginalPageGrantsRetained: true,
                        CommittedEarly: false,
                        DaoError: 3260,
                        TableGrant: null,
                        RetainedPageGrants: HeldPageGrants,
                        RetainedReleaseObligations: [],
                        Detail: $"Promotion refused because page grant {pageGrant.GrantId} failed incarnation check: {check.Reason}");
                }
            }
        }

        int? threshold = profile.EngineAndFileContext.PageToTablePromotionThreshold;
        bool triggeredByBudget = Trigger == LockPromotionTrigger.LockBudgetThresholdExceeded
            && budgetPolicy is not null
            && HeldPageGrants.Count >= budgetPolicy.MaxLocksPerFile;

        if (!profile.StructuralAndAllocationRecipes.IsQualified)
        {
            State = LockPromotionState.UnqualifiedRetained;
            return new LockPromotionAttemptResult(
                Promoted: false,
                State: State,
                Trigger: Trigger,
                OriginalPageGrantsRetained: true,
                CommittedEarly: false,
                DaoError: triggeredByBudget ? LockBudgetPolicy.MaxLocksPerFileDaoError : null,
                TableGrant: null,
                RetainedPageGrants: HeldPageGrants,
                RetainedReleaseObligations: [],
                Detail: "NotModelled.UnqualifiedPromotionPolicy: StructuralAndAllocationRecipes lacks supporting captures; original page grants retained intact without early commit.");
        }

        if (threshold is null && Trigger == LockPromotionTrigger.LockBudgetThresholdExceeded)
        {
            State = LockPromotionState.UnqualifiedRetained;
            return new LockPromotionAttemptResult(
                Promoted: false,
                State: State,
                Trigger: Trigger,
                OriginalPageGrantsRetained: true,
                CommittedEarly: false,
                DaoError: triggeredByBudget ? LockBudgetPolicy.MaxLocksPerFileDaoError : null,
                TableGrant: null,
                RetainedPageGrants: HeldPageGrants,
                RetainedReleaseObligations: [],
                Detail: "No page-to-table promotion threshold observed in active profile (WRITE-PROMOTE); original page grants retained intact.");
        }

        if (threshold is int minGrants && Trigger == LockPromotionTrigger.LockBudgetThresholdExceeded && HeldPageGrants.Count < minGrants && !triggeredByBudget)
        {
            State = LockPromotionState.UnqualifiedRetained;
            return new LockPromotionAttemptResult(
                Promoted: false,
                State: State,
                Trigger: Trigger,
                OriginalPageGrantsRetained: true,
                CommittedEarly: false,
                DaoError: null,
                TableGrant: null,
                RetainedPageGrants: HeldPageGrants,
                RetainedReleaseObligations: [],
                Detail: $"Held page grants ({HeldPageGrants.Count}) below profile promotion threshold ({minGrants}); original page grants retained.");
        }

        // Atomic lock-order safety: acquire broader table lock while EVERY original page grant remains actively held.
        State = LockPromotionState.AcquiringTableGrant;

        LockResource tableLocalRes = new(TableDefPage, LockPurpose.TableDef);
        bool acquiredLocalTableLock = false;
        if (localLocks is not null)
        {
            tracker?.RecordLocalOwnerLookup();
            LockConflict? probe = localLocks.Probe(Locker, [tableLocalRes]);
            if (probe is not null)
            {
                tracker?.RecordContendedPage(TableDefPage);
                State = LockPromotionState.ContentionRolledBack;
                return new LockPromotionAttemptResult(
                    Promoted: false,
                    State: State,
                    Trigger: Trigger,
                    OriginalPageGrantsRetained: true,
                    CommittedEarly: false,
                    DaoError: 3188,
                    TableGrant: null,
                    RetainedPageGrants: HeldPageGrants,
                    RetainedReleaseObligations: [],
                    Detail: $"Table promotion collided with same-process locker {probe.Value.Holder.Value} on table page {TableDefPage} (3188); all {HeldPageGrants.Count} page grants retained intact without early commit.");
            }
            LockAcquisition localAcq = localLocks.Acquire(
                Locker,
                [tableLocalRes],
                LockLifetime.Transaction,
                LockWaitPolicy.NoWait,
                ThreadLockScheduler.System);
            if (!localAcq.Granted)
            {
                tracker?.RecordContendedPage(TableDefPage);
                State = LockPromotionState.ContentionRolledBack;
                return new LockPromotionAttemptResult(
                    Promoted: false,
                    State: State,
                    Trigger: Trigger,
                    OriginalPageGrantsRetained: true,
                    CommittedEarly: false,
                    DaoError: 3188,
                    TableGrant: null,
                    RetainedPageGrants: HeldPageGrants,
                    RetainedReleaseObligations: [],
                    Detail: $"Local table lock acquisition for promotion failed on page {TableDefPage} (3188); all {HeldPageGrants.Count} page grants retained intact without early commit.");
            }
            acquiredLocalTableLock = true;
        }

        if (networkSupervisor is not null)
        {
            if (!networkSupervisor.TryRegisterPendingRequest(TablePromotionRequest, out string? pendingRefusal))
            {
                if (acquiredLocalTableLock && localLocks is not null)
                {
                    localLocks.Release(Locker, [tableLocalRes], LockLifetime.Transaction);
                }
                State = LockPromotionState.ContentionRolledBack;
                return new LockPromotionAttemptResult(
                    Promoted: false,
                    State: State,
                    Trigger: Trigger,
                    OriginalPageGrantsRetained: true,
                    CommittedEarly: false,
                    DaoError: 3260,
                    TableGrant: null,
                    RetainedPageGrants: HeldPageGrants,
                    RetainedReleaseObligations: [],
                    Detail: $"Table promotion pending request refused by network supervisor without dropping page grants: {pendingRefusal}");
            }

            NetworkFaultInjectionDecision acqFault = networkSupervisor.CheckFaultBoundary(
                NetworkFaultBoundary.Acquisition,
                TablePromotionRequest.RequestId,
                TablePromotionRequest.ParentAttemptId,
                Locker,
                targetDetail: $"promote-table={TableDefPage}");
            if (acqFault.InjectFault)
            {
                if (acquiredLocalTableLock && localLocks is not null)
                {
                    localLocks.Release(Locker, [tableLocalRes], LockLifetime.Transaction);
                }
                State = LockPromotionState.ContentionRolledBack;
                return new LockPromotionAttemptResult(
                    Promoted: false,
                    State: State,
                    Trigger: Trigger,
                    OriginalPageGrantsRetained: true,
                    CommittedEarly: false,
                    DaoError: 3260,
                    TableGrant: null,
                    RetainedPageGrants: HeldPageGrants,
                    RetainedReleaseObligations: [],
                    Detail: $"Table promotion interrupted at Acquisition boundary ({acqFault.Disposition}); all {HeldPageGrants.Count} original page grants retained intact without early commit.");
            }
        }

        tracker?.RecordExternalAcquisition();
        tracker?.RecordSynchronizationCrossing();
        NativeRangeAcquireResult promotedResult;
        try
        {
            promotedResult = adapter.Acquire(TablePromotionRequest, canonicalAliasGroup: null);
        }
        catch
        {
            if (acquiredLocalTableLock && localLocks is not null)
            {
                localLocks.Release(Locker, [tableLocalRes], LockLifetime.Transaction);
            }
            State = LockPromotionState.ContentionRolledBack;
            throw;
        }

        if (!promotedResult.Granted || promotedResult.Grant is null)
        {
            if (acquiredLocalTableLock && localLocks is not null)
            {
                localLocks.Release(Locker, [tableLocalRes], LockLifetime.Transaction);
            }
            tracker?.RecordContendedPage(TableDefPage);
            int aceError = IsSameProcessConflictMode
                ? 3188
                : IsRowLockGranularity ? 3218 : 3260;
            State = LockPromotionState.ContentionRolledBack;
            return new LockPromotionAttemptResult(
                Promoted: false,
                State: State,
                Trigger: Trigger,
                OriginalPageGrantsRetained: true,
                CommittedEarly: false,
                DaoError: aceError,
                TableGrant: null,
                RetainedPageGrants: HeldPageGrants,
                RetainedReleaseObligations: [],
                Detail: $"Table promotion native acquisition collided with active participant (ACE {aceError}: {promotedResult.FailureDetail ?? promotedResult.Outcome.ToString()}); all {HeldPageGrants.Count} original page grants retained intact without early commit.");
        }

        if (networkSupervisor is not null)
        {
            NetworkFaultInjectionDecision notifyFault = networkSupervisor.CheckFaultBoundary(
                NetworkFaultBoundary.GrantNotification,
                TablePromotionRequest.RequestId,
                TablePromotionRequest.ParentAttemptId,
                Locker,
                targetDetail: $"table-grant={promotedResult.Grant.GrantId}");
            if (notifyFault.InjectFault)
            {
                if (acquiredLocalTableLock && localLocks is not null)
                {
                    localLocks.Release(Locker, [tableLocalRes], LockLifetime.Transaction);
                }
                List<NativeGrant> retainedObligations = [];
                if (notifyFault.Disposition == NetworkChannelDisposition.DurableOpenPreservedEvidenceSuspended)
                {
                    networkSupervisor.RetainGrantUnderSuspendedEvidence(promotedResult.Grant, TablePromotionRequest);
                    retainedObligations.Add(promotedResult.Grant);
                }
                else
                {
                    NativeRangeReleaseResult rollbackTableRel = adapter.Release(promotedResult.Grant, Locker);
                    if (!rollbackTableRel.Succeeded)
                    {
                        retainedObligations.Add(promotedResult.Grant);
                    }
                }
                State = LockPromotionState.ContentionRolledBack;
                return new LockPromotionAttemptResult(
                    Promoted: false,
                    State: State,
                    Trigger: Trigger,
                    OriginalPageGrantsRetained: true,
                    CommittedEarly: false,
                    DaoError: 3260,
                    TableGrant: null,
                    RetainedPageGrants: HeldPageGrants,
                    RetainedReleaseObligations: retainedObligations,
                    Detail: $"Table promotion interrupted at GrantNotification ({notifyFault.Disposition}); all {HeldPageGrants.Count} original page grants retained intact without early commit.");
            }

            if (!networkSupervisor.TryRegisterGrant(promotedResult.Grant, TablePromotionRequest, out string? regRefusal))
            {
                if (acquiredLocalTableLock && localLocks is not null)
                {
                    localLocks.Release(Locker, [tableLocalRes], LockLifetime.Transaction);
                }
                List<NativeGrant> retainedObligations = [];
                NativeRangeReleaseResult rollbackTableRel = adapter.Release(promotedResult.Grant, Locker);
                if (!rollbackTableRel.Succeeded)
                {
                    retainedObligations.Add(promotedResult.Grant);
                }
                State = LockPromotionState.ContentionRolledBack;
                return new LockPromotionAttemptResult(
                    Promoted: false,
                    State: State,
                    Trigger: Trigger,
                    OriginalPageGrantsRetained: true,
                    CommittedEarly: false,
                    DaoError: 3260,
                    TableGrant: null,
                    RetainedPageGrants: HeldPageGrants,
                    RetainedReleaseObligations: retainedObligations,
                    Detail: $"Table grant registration refused by network supervisor ({regRefusal}); original page grants retained intact without early commit.");
            }
        }

        // Table grant confirmed! Now release individual page grants in reverse acquisition order using the borrower-aware overload.
        State = LockPromotionState.ReleasingPageGrants;
        List<NativeGrant> failedReleases = [];
        for (int i = HeldPageGrants.Count - 1; i >= 0; i--)
        {
            NativeGrant pageGrant = HeldPageGrants[i];
            if (networkSupervisor is not null)
            {
                NetworkFaultInjectionDecision unlockFault = networkSupervisor.CheckFaultBoundary(
                    NetworkFaultBoundary.Unlock,
                    pageGrant.OriginalRequestId,
                    TablePromotionRequest.ParentAttemptId,
                    Locker,
                    targetDetail: $"promote-release-page-grant={pageGrant.GrantId}");
                if (unlockFault.InjectFault)
                {
                    pageGrant.MarkReleaseFailedRetained(unlockFault.Detail ?? $"Network fault at Unlock ({unlockFault.Disposition}).");
                    failedReleases.Add(pageGrant);
                    continue;
                }
            }
            try
            {
                NativeRangeReleaseResult rel = adapter.Release(pageGrant, Locker);
                if (!rel.Succeeded)
                {
                    failedReleases.Add(pageGrant);
                }
            }
            catch (Exception ex)
            {
                pageGrant.MarkReleaseFailedRetained($"Exception releasing page grant {pageGrant.GrantId} during promotion: {ex.Message}");
                failedReleases.Add(pageGrant);
            }
        }

        if (failedReleases.Count > 0)
        {
            State = LockPromotionState.PartialReleaseRetained;
            return new LockPromotionAttemptResult(
                Promoted: true,
                State: State,
                Trigger: Trigger,
                OriginalPageGrantsRetained: true,
                CommittedEarly: false,
                DaoError: null,
                TableGrant: promotedResult.Grant,
                RetainedPageGrants: failedReleases,
                RetainedReleaseObligations: failedReleases,
                Detail: $"Table grant {promotedResult.Grant.GrantId} confirmed; retained {failedReleases.Count} page grant(s) whose native release failed.");
        }

        State = LockPromotionState.Promoted;
        return new LockPromotionAttemptResult(
            Promoted: true,
            State: State,
            Trigger: Trigger,
            OriginalPageGrantsRetained: false,
            CommittedEarly: false,
            DaoError: null,
            TableGrant: promotedResult.Grant,
            RetainedPageGrants: [],
            RetainedReleaseObligations: [],
            Detail: $"Atomically promoted {HeldPageGrants.Count} page grants on table page {TableDefPage} to table grant {promotedResult.Grant.GrantId}.");
    }
}
