using System.Buffers.Binary;
using CalcDb.Format;
using CalcDb.Isam.Edit;
using CalcDb.Storage;

namespace CalcDb.Isam.Transactions;

/// <summary>Execution mode for <see cref="SharedWriteCoordinator.PreparePublicationProgram"/> (II-09 §24).</summary>
public enum SharedWriteMode : byte
{
    Local,
    External,
}

/// <summary>Result status of <see cref="SharedWriteCoordinator.PreparePublicationProgram"/> (II-09 §24).</summary>
public enum PrepareProgramStatus : byte
{
    Prepared,
    ReplanPhysicalPreparation,
    Failure,
    Unqualified,
}

/// <summary>
/// Accepted semantic receipts (generated AutoNumbers, accepted UDF/callback outputs) retained across physical
/// preparation and <see cref="PrepareProgramStatus.ReplanPhysicalPreparation"/> without ever replaying them
/// (II-09 §§23–24, T-LOCK-44, T-LOCK-45).
/// </summary>
public sealed class AcceptedSemanticReceipts
{
    private readonly List<(uint TableDefPage, uint Value)> _autoNumbers = [];
    private readonly List<string> _callbackReceipts = [];

    public int SemanticEvaluationCount { get; private set; }

    public IReadOnlyList<(uint TableDefPage, uint Value)> AutoNumberTickets => _autoNumbers;

    public IReadOnlyList<string> CallbackReceipts => _callbackReceipts;

    public void RecordAutoNumber(uint tableDefPage, uint value)
    {
        _autoNumbers.Add((tableDefPage, value));
        SemanticEvaluationCount++;
    }

    public void RecordCallback(string receiptId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(receiptId);
        _callbackReceipts.Add(receiptId);
        SemanticEvaluationCount++;
    }
}

/// <summary>
/// Original stored row state captured at <c>Edit</c> for optimistic conflict checking under <c>R-LOCK-4 WRITE-ORIGINAL</c>:
/// first conflicting <c>Update</c> fails <c>3197</c> keeping <c>EditMode = 1</c>; second explicit <c>Update</c> overwrites;
/// changed-then-restored equals original bytes and raises no conflict.
/// </summary>
public sealed class OptimisticOriginalState
{
    public required RowId RowRoot { get; init; }

    public required int RowOffset { get; init; }

    public required byte[] OriginalRowBytes { get; init; }

    public bool IsOptimistic { get; init; } = true;

    public bool ConflictAlreadyReported { get; set; }

    public int EditMode { get; set; } = 1;
}

/// <summary>Accepted index key/entry delta to reapply and revalidate onto a refreshed index tree (II-09 §23, T-LOCK-44).</summary>
public sealed class IndexClosureDelta
{
    public required PhysicalIndex PhysicalIndex { get; init; }

    public required uint TableDefPage { get; init; }

    public required uint TargetLeafPage { get; init; }

    public bool TraverseFromRoot { get; init; }

    public required bool IsUnique { get; init; }

    public byte[]? OldEntry { get; init; }

    public required byte[] NewEntry { get; init; }

    public required byte[] NewKeyBytes { get; init; }
}

/// <summary>Late resource discovered during fresh-base structural/allocation closure expansion (II-09 §24, T-LOCK-45).</summary>
public sealed record LateDiscoveredResource(
    LockResource LocalResource,
    ExternalResourceTarget? NativeTarget,
    string Reason);

/// <summary>Accepted effect-free mutation delta prepared for rebase onto the latest committed base (II-09 §§23–24).</summary>
public sealed class AcceptedMutationDelta
{
    public required RowId RowRoot { get; init; }

    public required uint DataPage { get; init; }

    public byte[]? BasePageBytes { get; init; }

    public IReadOnlyList<IPageDelta> PageDeltas { get; init; } = [];

    public IReadOnlyList<AllocationReservation> AllocationReservations { get; init; } = [];

    public ulong GlobalMapPage { get; init; }

    public ulong OwnerMapPage { get; init; }

    public OptimisticOriginalState? OptimisticOriginal { get; init; }

    public IReadOnlyList<IndexClosureDelta> IndexDeltas { get; init; } = [];
}

/// <summary>Inputs to <see cref="SharedWriteCoordinator.PreparePublicationProgram"/> (II-09 §24).</summary>
public sealed class SharedWritePreparationRequest
{
    public ResolutionAttempt? Attempt { get; init; }

    public required ulong AttemptSerial { get; init; }

    public required LockerId LockerId { get; init; }

    public required ulong OwnerIncarnation { get; init; }

    public required PageCache Cache { get; init; }

    public required PrivateOverlay Overlay { get; init; }

    public required FormatDescriptor Format { get; init; }

    public required SharedWriteMode Mode { get; init; }

    public required LocalLockManager LocalLocks { get; init; }

    public required ExternalPublicationGate PublicationGate { get; init; }

    public required LockBudgetPolicy LockBudget { get; init; }

    public LockWaitPolicy WaitPolicy { get; init; } = LockWaitPolicy.NoWait;

    public ILockScheduler? Scheduler { get; init; }

    public required AcceptedSemanticReceipts Receipts { get; init; }

    public required IReadOnlyList<AcceptedMutationDelta> AcceptedDeltas { get; init; }

    public IReadOnlyList<LockResource> PreflightLocalClaims { get; init; } = [];

    public IReadOnlyList<ExternalResourceTarget> PreflightNativeTargets { get; init; } = [];

    public NativeSharingProfile? Profile { get; init; }

    public INativeRangeAdapter? NativeAdapter { get; init; }

    public SharedLockRequestCoordinator? RequestCoordinator { get; init; }

    public IReadOnlyCollection<LockResource>? ExistingHeldTransactionLocks { get; init; }

    public IReadOnlyDictionary<ulong, PageRole>? PageRoles { get; init; }

    public ProgramPolicy? ProgramPolicy { get; init; }

    /// <summary>
    /// Optional gate lease already held before this preparation call (e.g. multi-file coordinator entering participant 2)
    /// so preflight discovery failures demonstrate releasing still-private gates on <see cref="PrepareProgramStatus.ReplanPhysicalPreparation"/>.
    /// </summary>
    public ExternalPublicationGateLease? ExistingPrivateGate { get; init; }

    /// <summary>Optional hook simulating late structural closure discovery after entering the publication gate (T-LOCK-45).</summary>
    public Func<IReadOnlyDictionary<ulong, byte[]>, IReadOnlyList<LateDiscoveredResource>>? LateClosureDiscovery { get; init; }

    /// <summary>Optional native read certificate for external refresh verification (II-09 §§20, 24).</summary>
    public NativeReadCertificate? ExternalReadCertificate { get; init; }

    /// <summary>Optional SMB2/network handle incarnation supervisor for II-09 §33 (<c>T-LOCK-59</c>).</summary>
    public NetworkSessionSupervisor? NetworkSupervisor { get; init; }

    /// <summary>Optional coordination boundary counter collector for II-09 §34 (<c>T-LOCK-60</c>) and II-14 §37 codec byte accounting.</summary>
    public CoordinationMeasurementTracker? MeasurementTracker { get; init; }

    /// <summary>
    /// Optional stored-vs-decoded page codec (<c>W-L1</c> + <c>W-12</c>, II-14 §37): decodes stored fresh pages before
    /// delta rebase and re-encodes modified pages before sealing <see cref="PreparedRevision"/>s; charges zero codec
    /// bytes when <see cref="IPageCodec.Transforms"/> is false.
    /// </summary>
    public IPageCodec? PageCodec { get; init; }

    /// <summary>Effective external lock granularity for mapping native lock contention to DAO 3260 (PageMode) or 3218 (RowMode) (R-LOCK-4).</summary>
    public ExternalLockGranularity LockGranularity { get; init; } = ExternalLockGranularity.PageMode;

    /// <summary>Optional cancellation token propagated into external native lock acquisition (II-09 §28, F-78).</summary>
    public CancellationToken Cancellation { get; init; }
}

/// <summary>Sealed participant publication program ready for one-shot execution or crash-cut export (II-09 §24, T-LOCK-48).</summary>
public sealed class PreparedParticipantProgram : IDisposable
{
    private int _disposed;
    private int _grantsConsumed;

    public required PreparedUnit Unit { get; init; }

    public required NativeProgram Program { get; init; }

    public required ExternalPublicationGateLease GateLease { get; init; }

    public HeldGrantSet? NativeGrants { get; init; }

    public INativeRangeAdapter? NativeAdapter { get; init; }

    public LockerId LockerId { get; init; }

    public NativeReadCertificate? BaseCertificate { get; init; }

    public required IReadOnlyDictionary<ulong, byte[]> RebasedPageImages { get; init; }

    public required AcceptedSemanticReceipts Receipts { get; init; }

    public ulong FileExtent { get; init; }

    public bool GrantsConsumed => Volatile.Read(ref _grantsConsumed) != 0;

    /// <summary>Mark <see cref="NativeGrants"/> as consumed/released by the caller so <see cref="Dispose"/> does not release them again.</summary>
    public void MarkGrantsConsumed() => Interlocked.Exchange(ref _grantsConsumed, 1);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        GateLease.Dispose();
        if (Interlocked.Exchange(ref _grantsConsumed, 1) == 0 && NativeGrants is { } grants && NativeAdapter is { } adapter)
        {
            SharedWriteCoordinator.ReleaseNativeGrantsIfOwned(grants, adapter, LockerId);
        }
    }
}

/// <summary>Outcome of <see cref="SharedWriteCoordinator.PreparePublicationProgram"/>.</summary>
public sealed record PrepareProgramResult(
    PrepareProgramStatus Status,
    PreparedParticipantProgram? Prepared = null,
    MutationError? Error = null,
    MutationOpen OpenReason = MutationOpen.None,
    string? FailureDetail = null,
    bool GateReleasedForReplan = false,
    bool TransactionGrantsRetained = true,
    bool SemanticReceiptsPreserved = true,
    IReadOnlyList<NativeGrant>? RetainedReleaseObligations = null);

/// <summary>Request to roll back a local or effectful transaction scope (II-09 §25, T-LOCK-46).</summary>
public sealed class LocalScopeRollbackRequest
{
    public required LockerId LockerId { get; init; }

    public required PageCache Cache { get; init; }

    public required PrivateOverlay Overlay { get; init; }

    public required LocalLockManager LocalLocks { get; init; }

    public bool HasNativeEffects { get; init; }

    public bool ReleasePendingEditLocks { get; init; } = true;

    public bool ReleaseTransactionLocks { get; init; }

    public IReadOnlyList<LockResource> ScopeEndedLocalClaims { get; init; } = [];

    public List<AllocationReservation>? PrivateAllocationReservations { get; init; }

    public Func<ResolutionReceipt>? CompensateEffectfulScope { get; init; }

    public Action? RebuildSurvivingOuterDeltas { get; init; }
}

/// <summary>Outcome of <see cref="SharedWriteCoordinator.RollbackLocalScope"/> (II-09 §25, T-LOCK-46).</summary>
public sealed record LocalScopeRollbackResult(
    bool Succeeded,
    bool WroteNativeRestorePages,
    bool DelegatedToEffectfulCompensation,
    ResolutionReceipt? CompensationReceipt,
    IReadOnlyList<ulong> RetainedTransactionPages,
    string Detail);

/// <summary>
/// Implements II-09 §§23–25 ISAM shared-write preparation, rebase, structural closure, scoped rollback, and
/// crash-cut export (<c>T-LOCK-42..48</c>). Portable: zero Windows P/Invokes or platform references.
/// </summary>
public static class SharedWriteCoordinator
{
    private static ulong s_nextNativeRequestId;

    private static IPageCodec ResolveCodec(SharedWritePreparationRequest request, ulong pageNumber) =>
        request.PageCodec is { } reqCodec && reqCodec.Transforms(pageNumber)
            ? reqCodec
            : request.Cache.Codec;

    private static ulong ResolveKnownExtentPages(SharedWritePreparationRequest request)
    {
        ulong extent = request.Cache.KnownExtentPages;
        if (request.Cache.TryGetSourceExtentPages(out ulong sourceExtent) && sourceExtent > extent)
        {
            extent = sourceExtent;
        }
        if (request.ExternalReadCertificate is { } cert && request.Format.PageSize > 0)
        {
            ulong certExtent = cert.AdmittedReadBoundary.FileExtentBytes / (ulong)request.Format.PageSize;
            if (certExtent > extent)
            {
                extent = certExtent;
            }
        }
        return extent;
    }

    /// <summary>
    /// Lazy decoding overlay used by <see cref="IndexNavigator"/> during encrypted/masked Step 8 traversal so
    /// interior/leaf index pages loaded from <see cref="PageCache"/> are decoded through <see cref="IPageCodec"/>
    /// without adding unmodified interior pages to <c>workingPages</c> (H3, II-14 §37, BUG-CRB-080).
    /// </summary>
    private sealed class DecodingWorkingPagesView(
        PageCache cache,
        Dictionary<ulong, byte[]> workingPages,
        IPageCodec? requestCodec,
        CoordinationMeasurementTracker? tracker) : IReadOnlyDictionary<ulong, byte[]>
    {
        private readonly Dictionary<ulong, byte[]> _decodedReadOnly = [];

        public byte[] this[ulong key] => TryGetValue(key, out byte[]? val)
            ? val
            : throw new KeyNotFoundException($"Page {key} could not be decoded.");

        public IEnumerable<ulong> Keys => workingPages.Keys;

        public IEnumerable<byte[]> Values => workingPages.Values;

        public int Count => workingPages.Count;

        public bool ContainsKey(ulong key) => TryGetValue(key, out _);

        public IEnumerator<KeyValuePair<ulong, byte[]>> GetEnumerator() => workingPages.GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        public bool TryGetValue(ulong key, out byte[] value)
        {
            if (workingPages.TryGetValue(key, out byte[]? existing))
            {
                value = existing;
                return true;
            }
            if (_decodedReadOnly.TryGetValue(key, out byte[]? cached))
            {
                value = cached;
                return true;
            }
            IPageCodec codec = requestCodec is not null && requestCodec.Transforms(key)
                ? requestCodec
                : cache.Codec;
            if (!codec.Transforms(key))
            {
                value = null!;
                return false;
            }
            PinResult pin = cache.Pin(key);
            if (!pin.Succeeded || pin.Pin is null)
            {
                value = null!;
                return false;
            }
            using (pin.Pin)
            {
                tracker?.RecordImagePin();
                byte[] decoded = new byte[pin.Pin.Bytes.Length];
                codec.Decode(key, pin.Pin.Bytes, decoded);
                if (codec is not FormatCipherPageCodecAdapter { ReportsToTracker: true } adapter
                    || !ReferenceEquals(adapter.Tracker, tracker))
                {
                    tracker?.RecordCodecBytes(decoded.Length);
                }
                _decodedReadOnly[key] = decoded;
                value = decoded;
                return true;
            }
        }
    }
    /// <summary>
    /// Prepare a sealed physical publication program over the latest committed base without ever holding a publication
    /// gate across a transaction wait or replaying accepted semantic callbacks/AutoNumbers (II-09 §24).
    /// </summary>
    public static PrepareProgramResult PreparePublicationProgram(SharedWritePreparationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ILockScheduler scheduler = request.Scheduler ?? ThreadLockScheduler.System;

        if (request.NetworkSupervisor is { } netSupervisor)
        {
            if (!netSupervisor.CanReplayOperation(request.AttemptSerial, out string? replayRefusal))
            {
                return new PrepareProgramResult(
                    PrepareProgramStatus.Failure,
                    OpenReason: MutationOpen.Publication,
                    FailureDetail: replayRefusal,
                    TransactionGrantsRetained: true,
                    SemanticReceiptsPreserved: true);
            }
            if (!netSupervisor.CanAdmitFreshOperation(isMutation: true, out string? netRefusal))
            {
                return new PrepareProgramResult(
                    PrepareProgramStatus.Failure,
                    OpenReason: MutationOpen.Publication,
                    FailureDetail: netRefusal,
                    TransactionGrantsRetained: true,
                    SemanticReceiptsPreserved: true);
            }
        }

        if (request.Mode == SharedWriteMode.External)
        {
            if (request.Profile is null || request.NativeAdapter is null)
            {
                return new PrepareProgramResult(
                    PrepareProgramStatus.Unqualified,
                    FailureDetail: "NotModelled.UnqualifiedSharingProfile: External shared write requires a qualified NativeSharingProfile and INativeRangeAdapter.");
            }
            if (!request.Profile.EditAndUpdateRecipes.IsQualified
                || !request.Profile.StructuralAndAllocationRecipes.IsQualified
                || !request.Profile.PublicationAndRollbackRecipes.IsQualified)
            {
                return new PrepareProgramResult(
                    PrepareProgramStatus.Unqualified,
                    FailureDetail: "NotModelled.UnqualifiedSharingProfile: External write/structural/publication recipes lack supporting captures.");
            }
        }

        // Step 1: Preflight local claims & lock budget (never silently committing or dropping grants on 3035).
        IReadOnlyCollection<LockResource> heldTxLocks = request.ExistingHeldTransactionLocks ?? [];
        List<LockResource> missingLocalClaims = ComputeMissingLocalClaims(request.LocalLocks, request.LockerId, request.PreflightLocalClaims);
        LockResource[]? newlyAcquiredLocalClaims = null;

        if (missingLocalClaims.Count > 0)
        {
            if (request.ExistingPrivateGate is { IsReleased: false } existingGate)
            {
                existingGate.ReleaseForReplan();
                return new PrepareProgramResult(
                    PrepareProgramStatus.ReplanPhysicalPreparation,
                    FailureDetail: "Preflight local claims missing while participant already held a private publication gate; released gate for replanning without dropping transaction grants or receipts.",
                    GateReleasedForReplan: true,
                    TransactionGrantsRetained: true,
                    SemanticReceiptsPreserved: true);
            }

            LockBudgetOutcome budgetCheck = request.LockBudget.TryReserve(request.LockerId, missingLocalClaims.Count, heldTxLocks);
            if (budgetCheck.Exceeded)
            {
                return new PrepareProgramResult(
                    PrepareProgramStatus.Failure,
                    Error: new MutationError(LockBudgetPolicy.MaxLocksPerFileDaoError, MutationErrorSource.Database),
                    FailureDetail: budgetCheck.Detail,
                    TransactionGrantsRetained: true,
                    SemanticReceiptsPreserved: true);
            }

            request.MeasurementTracker?.RecordLocalOwnerLookup(missingLocalClaims.Count);
            LockResource[] toAcquire = [.. missingLocalClaims];
            LockAcquisition localAcq = request.LocalLocks.Acquire(
                request.LockerId,
                toAcquire,
                LockLifetime.Transaction,
                request.WaitPolicy,
                scheduler);

            if (localAcq.Waits > 0)
            {
                request.MeasurementTracker?.RecordWaitNodeCreation(localAcq.Waits);
            }

            if (!localAcq.Granted)
            {
                if (localAcq.Conflict is { } contendedConflict)
                {
                    request.MeasurementTracker?.RecordContendedPage(contendedConflict.Resource.Page);
                }
                int err = request.Mode == SharedWriteMode.External ? 3260 : MutationError.LockedBySession;
                return new PrepareProgramResult(
                    PrepareProgramStatus.Failure,
                    Error: new MutationError(err, MutationErrorSource.Database),
                    FailureDetail: localAcq.Conflict is { } c
                        ? $"Local conflict on page {c.Resource.Page} held by locker {c.Holder.Value} ({c.HolderLifetime})."
                        : "Local lock acquisition failed.",
                    TransactionGrantsRetained: true,
                    SemanticReceiptsPreserved: true);
            }

            newlyAcquiredLocalClaims = heldTxLocks.Count == 0
                ? toAcquire
                : [.. toAcquire.Where(r => !heldTxLocks.Contains(r))];
        }

        bool preparedSucceeded = false;
        try
        {
            // Step 2: Acquire missing native roles in External mode outside local latches.
            HeldGrantSet? nativeGrants = null;
            if (request.Mode == SharedWriteMode.External && request.PreflightNativeTargets.Count > 0)
            {
                if (request.ExistingPrivateGate is { IsReleased: false } existingGate)
                {
                    existingGate.ReleaseForReplan();
                    return new PrepareProgramResult(
                        PrepareProgramStatus.ReplanPhysicalPreparation,
                        FailureDetail: "Preflight external native roles missing while holding a private gate; released gate for replanning.",
                        GateReleasedForReplan: true,
                        TransactionGrantsRetained: true,
                        SemanticReceiptsPreserved: true);
                }

                (bool rolesOk, HeldGrantSet? acquiredSet, PrepareProgramStatus roleFailStatus, int? roleError, MutationOpen roleOpenReason, string? roleDetail) =
                    AcquireExternalRoles(request, scheduler);
                if (!rolesOk)
                {
                    return new PrepareProgramResult(
                        roleFailStatus,
                        Error: roleError is int code ? new MutationError(code, MutationErrorSource.Database) : null,
                        OpenReason: roleOpenReason,
                        FailureDetail: roleDetail,
                        TransactionGrantsRetained: true,
                        SemanticReceiptsPreserved: true,
                        RetainedReleaseObligations: acquiredSet?.RemainingReleaseObligations);
                }
                nativeGrants = acquiredSet;
            }

            // Step 3: Enter per-file publication gate for this ResolutionAttempt (never across another locker's transaction).
            if (!request.PublicationGate.TryEnterBounded(
                    request.AttemptSerial,
                    request.LockerId,
                    request.WaitPolicy,
                    scheduler,
                    new LockResource(0, LockPurpose.TableDef),
                    out ExternalPublicationGateLease? gateLease,
                    out string? gateFailure)
                || gateLease is null)
            {
                IReadOnlyList<NativeGrant>? retained = ReleaseNativeGrantsIfOwned(nativeGrants, request.NativeAdapter, request.LockerId);
                return new PrepareProgramResult(
                    PrepareProgramStatus.Failure,
                    OpenReason: MutationOpen.Publication,
                    FailureDetail: gateFailure,
                    TransactionGrantsRetained: true,
                    SemanticReceiptsPreserved: true,
                    RetainedReleaseObligations: retained);
            }

            try
            {
                // Step 4: Refresh latest committed closure; verify external certificate freshness if supplied.
                if (request.Mode == SharedWriteMode.External && request.ExternalReadCertificate is { IsLive: false } staleCert)
                {
                    request.PublicationGate.Release(gateLease);
                    IReadOnlyList<NativeGrant>? retained = ReleaseNativeGrantsIfOwned(nativeGrants, request.NativeAdapter, request.LockerId);
                    return new PrepareProgramResult(
                        PrepareProgramStatus.Failure,
                        OpenReason: MutationOpen.Publication,
                        FailureDetail: $"External NativeReadCertificate is no longer live: {staleCert.RevocationReason}",
                        TransactionGrantsRetained: true,
                        SemanticReceiptsPreserved: true,
                        RetainedReleaseObligations: retained);
                }

                var newOverlayPages = new HashSet<ulong>();
                if (!TryLoadFreshCommittedPages(request, newOverlayPages, out Dictionary<ulong, byte[]> workingPages, out string? loadFailure))
                {
                    request.PublicationGate.Release(gateLease);
                    IReadOnlyList<NativeGrant>? retained = ReleaseNativeGrantsIfOwned(nativeGrants, request.NativeAdapter, request.LockerId);
                    return new PrepareProgramResult(
                        PrepareProgramStatus.Failure,
                        OpenReason: MutationOpen.Publication,
                        FailureDetail: loadFailure,
                        TransactionGrantsRetained: true,
                        SemanticReceiptsPreserved: true,
                        RetainedReleaseObligations: retained);
                }

                // Step 5: Compare optimistic originals (R-LOCK-4 WRITE-ORIGINAL).
                foreach (AcceptedMutationDelta delta in request.AcceptedDeltas)
                {
                    if (delta.OptimisticOriginal is { IsOptimistic: true } orig)
                    {
                        if (!workingPages.TryGetValue(delta.DataPage, out byte[]? pageBytes))
                        {
                            request.PublicationGate.Release(gateLease);
                            IReadOnlyList<NativeGrant>? retained = ReleaseNativeGrantsIfOwned(nativeGrants, request.NativeAdapter, request.LockerId);
                            return new PrepareProgramResult(
                                PrepareProgramStatus.Failure,
                                OpenReason: MutationOpen.Publication,
                                FailureDetail: $"Fresh data page {delta.DataPage} is missing during original comparison.",
                                RetainedReleaseObligations: retained);
                        }

                        ReadOnlySpan<byte> storedSlice = pageBytes.AsSpan(orig.RowOffset, orig.OriginalRowBytes.Length);
                        if (!storedSlice.SequenceEqual(orig.OriginalRowBytes) && !orig.ConflictAlreadyReported)
                        {
                            orig.ConflictAlreadyReported = true;
                            orig.EditMode = 1; // R-LOCK-4 WRITE-ORIGINAL: first Update fails 3197 keeping EditMode=1
                            request.PublicationGate.Release(gateLease);
                            IReadOnlyList<NativeGrant>? retained = ReleaseNativeGrantsIfOwned(nativeGrants, request.NativeAdapter, request.LockerId);
                            return new PrepareProgramResult(
                                PrepareProgramStatus.Failure,
                                Error: new MutationError(MutationError.WriteConflict, MutationErrorSource.Recordset),
                                FailureDetail: $"Optimistic original-row mismatch on row ({delta.RowRoot.Page},{delta.RowRoot.Row}); first Update fails 3197 keeping EditMode=1.",
                                TransactionGrantsRetained: true,
                                SemanticReceiptsPreserved: true,
                                RetainedReleaseObligations: retained);
                        }
                        // Either equal (including changed-then-restored) or second explicit Update after 3197: proceed.
                    }
                }

                // Step 6a: Replay overlay deltas for newly allocated overlay pages and existing overlay pages without a
                // duplicate AcceptedMutationDelta onto their fresh committed bases (BUG-CRB-018, II-09 §§23-24).
                if (!TryApplyOverlayPagesOntoFresh(request, newOverlayPages, workingPages, out RebaseConflict? overlayConflict, out string? overlayFailure))
                {
                    request.PublicationGate.Release(gateLease);
                    IReadOnlyList<NativeGrant>? retained = ReleaseNativeGrantsIfOwned(nativeGrants, request.NativeAdapter, request.LockerId);
                    return new PrepareProgramResult(
                        PrepareProgramStatus.Failure,
                        Error: overlayConflict is not null ? new MutationError(MutationError.WriteConflict, MutationErrorSource.Database) : null,
                        OpenReason: overlayConflict is null ? MutationOpen.Publication : MutationOpen.None,
                        FailureDetail: overlayFailure,
                        TransactionGrantsRetained: true,
                        SemanticReceiptsPreserved: true,
                        RetainedReleaseObligations: retained);
                }

                // Step 6b: Rebase accepted effect-free page deltas & allocator bitmaps onto fresh committed images (T-LOCK-42/43).
                foreach (AcceptedMutationDelta delta in request.AcceptedDeltas)
                {
                    if (!ApplyPageDeltasOntoFresh(request, delta, workingPages, out string? rebaseFailure))
                    {
                        request.PublicationGate.Release(gateLease);
                        IReadOnlyList<NativeGrant>? retained = ReleaseNativeGrantsIfOwned(nativeGrants, request.NativeAdapter, request.LockerId);
                        return new PrepareProgramResult(
                            PrepareProgramStatus.Failure,
                            Error: new MutationError(MutationError.WriteConflict, MutationErrorSource.Database),
                            FailureDetail: rebaseFailure,
                            TransactionGrantsRetained: true,
                            SemanticReceiptsPreserved: true,
                            RetainedReleaseObligations: retained);
                    }

                    if (delta.AllocationReservations.Count > 0)
                    {
                        byte[] freshGlobal = workingPages[delta.GlobalMapPage];
                        byte[] freshOwner = workingPages[delta.OwnerMapPage];
                        AllocatorRebaseResult allocRebase = SharedAllocatorRebase.RebaseAllocations(freshGlobal, freshOwner, delta.AllocationReservations);
                        if (!allocRebase.Succeeded)
                        {
                            request.PublicationGate.Release(gateLease);
                            IReadOnlyList<NativeGrant>? retained = ReleaseNativeGrantsIfOwned(nativeGrants, request.NativeAdapter, request.LockerId);
                            return new PrepareProgramResult(
                                PrepareProgramStatus.Failure,
                                Error: new MutationError(MutationError.WriteConflict, MutationErrorSource.Database),
                                FailureDetail: allocRebase.Conflict?.Detail ?? "Allocation rebase conflict.",
                                TransactionGrantsRetained: true,
                                SemanticReceiptsPreserved: true,
                                RetainedReleaseObligations: retained);
                        }
                        workingPages[delta.GlobalMapPage] = allocRebase.RebasedGlobalPage!;
                        workingPages[delta.OwnerMapPage] = allocRebase.RebasedOwnerPage!;
                    }
                }

                // Step 7: Late structural/resource discovery check before effects (T-LOCK-45).
                if (request.LateClosureDiscovery is { } discover)
                {
                    IReadOnlyList<LateDiscoveredResource> discovered = discover(workingPages);
                    if (discovered.Count > 0)
                    {
                        // Check whether any discovered resource lacks a local claim or conflicts with retained lock order.
                        bool needsReplan = false;
                        string? replanReason = null;
                        int highestPreflightRank = HighestProfileRank(request.Profile, request.PreflightNativeTargets);
                        foreach (LateDiscoveredResource item in discovered)
                        {
                            if (!HasLocalClaim(request.LocalLocks, request.LockerId, item.LocalResource))
                            {
                                needsReplan = true;
                                replanReason = item.Reason;
                                break;
                            }
                            if (item.NativeTarget is { } nt
                                && request.Profile is { } profile
                                && profile.TryResolveRecipe(nt.RequiredRole, out NativeResourceRecipe? recipe)
                                && recipe is not null
                                && recipe.OrderRank < highestPreflightRank)
                            {
                                needsReplan = true;
                                replanReason = $"Late native role {nt.RequiredRole} (rank {recipe.OrderRank}) precedes retained lock order rank {highestPreflightRank}: {item.Reason}";
                                break;
                            }
                        }

                        if (needsReplan)
                        {
                            // Zero native effects submitted: release all still-private gates, retain transaction grants & receipts!
                            request.ExistingPrivateGate?.ReleaseForReplan();
                            request.PublicationGate.ReleaseForReplan(gateLease);
                            IReadOnlyList<NativeGrant>? retained = ReleaseNativeGrantsIfOwned(nativeGrants, request.NativeAdapter, request.LockerId);
                            return new PrepareProgramResult(
                                PrepareProgramStatus.ReplanPhysicalPreparation,
                                FailureDetail: replanReason,
                                GateReleasedForReplan: true,
                                TransactionGrantsRetained: true,
                                SemanticReceiptsPreserved: true,
                                RetainedReleaseObligations: retained);
                        }
                    }
                }

                // Step 8: Expand structural index closure onto fresh committed leaves and revalidate uniqueness (T-LOCK-44).
                foreach (AcceptedMutationDelta delta in request.AcceptedDeltas)
                {
                    foreach (IndexClosureDelta idxDelta in delta.IndexDeltas)
                    {
                        uint resolvedLeafPage = idxDelta.TargetLeafPage;
                        if (idxDelta.TraverseFromRoot || resolvedLeafPage == 0)
                        {
                            IReadOnlyDictionary<ulong, byte[]> navPages =
                                request.PageCodec is not null || request.Cache.Codec is not IdentityPageCodec
                                    ? new DecodingWorkingPagesView(request.Cache, workingPages, request.PageCodec, request.MeasurementTracker)
                                    : workingPages;
                            var workingSource = new PageSource(request.Cache, navPages);
                            var nav = new IndexNavigator(workingSource, request.Format, idxDelta.PhysicalIndex, idxDelta.TableDefPage);
                            IndexPosition? found = nav.LowerBound(KeyBound.Low(idxDelta.NewKeyBytes));
                            if (nav.LastFailure is { } navFail)
                            {
                                request.PublicationGate.Release(gateLease);
                                IReadOnlyList<NativeGrant>? retained = ReleaseNativeGrantsIfOwned(nativeGrants, request.NativeAdapter, request.LockerId);
                                return new PrepareProgramResult(
                                    PrepareProgramStatus.Failure,
                                    OpenReason: MutationOpen.Conflict,
                                    FailureDetail: $"Index tree traversal failed on physical index {idxDelta.PhysicalIndex.Number}: {navFail.Predicate}",
                                    RetainedReleaseObligations: retained);
                            }
                            if (found is not { } pos)
                            {
                                IndexPosition? last = nav.Last();
                                if (nav.LastFailure is { } lastFail)
                                {
                                    request.PublicationGate.Release(gateLease);
                                    IReadOnlyList<NativeGrant>? retained = ReleaseNativeGrantsIfOwned(nativeGrants, request.NativeAdapter, request.LockerId);
                                    return new PrepareProgramResult(
                                        PrepareProgramStatus.Failure,
                                        OpenReason: MutationOpen.Conflict,
                                        FailureDetail: $"Index tree traversal failed on physical index {idxDelta.PhysicalIndex.Number}: {lastFail.Predicate}",
                                        RetainedReleaseObligations: retained);
                                }
                                if (last is null)
                                {
                                    // Empty index (e.g. first insert or all rows deleted by another locker): resolve the
                                    // root/target empty leaf cleanly instead of failing with a false conflict (II-05 §3.1).
                                    if (!TryResolveEmptyIndexLeaf(
                                            workingSource,
                                            request.Format,
                                            idxDelta.PhysicalIndex,
                                            idxDelta.TableDefPage,
                                            idxDelta.NewKeyBytes,
                                            out uint emptyLeafPage,
                                            out string? emptyLeafFailure))
                                    {
                                        request.PublicationGate.Release(gateLease);
                                        IReadOnlyList<NativeGrant>? retained = ReleaseNativeGrantsIfOwned(nativeGrants, request.NativeAdapter, request.LockerId);
                                        return new PrepareProgramResult(
                                            PrepareProgramStatus.Failure,
                                            OpenReason: MutationOpen.Conflict,
                                            FailureDetail: emptyLeafFailure ?? $"Fresh leaf page could not be resolved for physical index {idxDelta.PhysicalIndex.Number}.",
                                            RetainedReleaseObligations: retained);
                                    }
                                    resolvedLeafPage = emptyLeafPage;
                                }
                                else
                                {
                                    resolvedLeafPage = last.Value.Leaf;
                                }
                            }
                            else
                            {
                                resolvedLeafPage = pos.Leaf;
                            }
                        }

                        if (!workingPages.TryGetValue(resolvedLeafPage, out byte[]? leafBytes))
                        {
                            PinResult leafPin = request.Cache.Pin(resolvedLeafPage);
                            if (!leafPin.Succeeded || leafPin.Pin is null)
                            {
                                request.PublicationGate.Release(gateLease);
                                IReadOnlyList<NativeGrant>? retained = ReleaseNativeGrantsIfOwned(nativeGrants, request.NativeAdapter, request.LockerId);
                                return new PrepareProgramResult(
                                    PrepareProgramStatus.Failure,
                                    OpenReason: MutationOpen.Conflict,
                                    FailureDetail: $"Fresh index leaf page {resolvedLeafPage} is not available.",
                                    RetainedReleaseObligations: retained);
                            }
                            using (leafPin.Pin)
                            {
                                request.MeasurementTracker?.RecordImagePin();
                                IPageCodec leafCodec = ResolveCodec(request, resolvedLeafPage);
                                if (leafCodec.Transforms(resolvedLeafPage))
                                {
                                    leafBytes = new byte[leafPin.Pin.Bytes.Length];
                                    leafCodec.Decode(resolvedLeafPage, leafPin.Pin.Bytes, leafBytes);
                                    if (leafCodec is not FormatCipherPageCodecAdapter { ReportsToTracker: true } leafAdapter
                                        || !ReferenceEquals(leafAdapter.Tracker, request.MeasurementTracker))
                                    {
                                        request.MeasurementTracker?.RecordCodecBytes(leafBytes.Length);
                                    }
                                }
                                else
                                {
                                    leafBytes = leafPin.Pin.Bytes.ToArray();
                                }
                                workingPages[resolvedLeafPage] = leafBytes;
                            }
                        }

                        if (idxDelta.IsUnique)
                        {
                            LockConflict? leafConflict = request.LocalLocks.Probe(
                                request.LockerId,
                                [new LockResource(resolvedLeafPage, LockPurpose.IndexLeaf)]);
                            if (leafConflict is not null)
                            {
                                request.MeasurementTracker?.RecordContendedPage(resolvedLeafPage);
                                int lockErr = request.Mode == SharedWriteMode.External ? 3260 : MutationError.LockedBySession;
                                request.PublicationGate.Release(gateLease);
                                IReadOnlyList<NativeGrant>? retained = ReleaseNativeGrantsIfOwned(nativeGrants, request.NativeAdapter, request.LockerId);
                                return new PrepareProgramResult(
                                    PrepareProgramStatus.Failure,
                                    Error: new MutationError(lockErr, MutationErrorSource.Database),
                                    FailureDetail: $"Index leaf {resolvedLeafPage} is locked by locker {leafConflict.Value.Holder.Value} during uniqueness revalidation.",
                                    TransactionGrantsRetained: true,
                                    SemanticReceiptsPreserved: true,
                                    RetainedReleaseObligations: retained);
                            }
                        }

                        if (!ApplyIndexDeltaOntoFreshLeaf(leafBytes, resolvedLeafPage, idxDelta, request.Format, out int? idxError, out string? idxFailure))
                        {
                            request.PublicationGate.Release(gateLease);
                            IReadOnlyList<NativeGrant>? retained = ReleaseNativeGrantsIfOwned(nativeGrants, request.NativeAdapter, request.LockerId);
                            return new PrepareProgramResult(
                                PrepareProgramStatus.Failure,
                                Error: idxError is int code ? new MutationError(code, MutationErrorSource.Database) : null,
                                OpenReason: idxError is null ? MutationOpen.Conflict : MutationOpen.None,
                                FailureDetail: idxFailure,
                                TransactionGrantsRetained: true,
                                SemanticReceiptsPreserved: true,
                                RetainedReleaseObligations: retained);
                        }
                    }
                }

                // Step 9: Check optional network publication boundary, re-encode transformed pages (W-L1 ENC), and seal
                // PreparedUnit + NativeProgram before clearing EditMode on admitted optimistic writes.
                if (request.NetworkSupervisor is { } pubNetSupervisor)
                {
                    NetworkFaultInjectionDecision pubFault = pubNetSupervisor.CheckFaultBoundary(
                        NetworkFaultBoundary.Publication,
                        request.AttemptSerial,
                        request.AttemptSerial,
                        request.LockerId,
                        lastSubmittedEffectIndex: 0,
                        targetDetail: $"attempt={request.AttemptSerial};pages={workingPages.Count}");
                    if (pubFault.InjectFault)
                    {
                        request.PublicationGate.Release(gateLease);
                        IReadOnlyList<NativeGrant>? retained = ReleaseNativeGrantsIfOwned(nativeGrants, request.NativeAdapter, request.LockerId);
                        return new PrepareProgramResult(
                            PrepareProgramStatus.Failure,
                            OpenReason: MutationOpen.Publication,
                            FailureDetail: pubFault.Detail ?? $"Network fault at Publication boundary ({pubFault.Disposition}).",
                            TransactionGrantsRetained: true,
                            SemanticReceiptsPreserved: true,
                            RetainedReleaseObligations: retained);
                    }
                }

                List<PreparedRevision> revisions = [];
                int revId = 0;
                ulong preExtentPages = ResolveKnownExtentPages(request);
                ulong maxPagePlusOne = preExtentPages;
                foreach (KeyValuePair<ulong, byte[]> kvp in workingPages.OrderBy(k => k.Key))
                {
                    PageRole role = request.PageRoles is not null && request.PageRoles.TryGetValue(kvp.Key, out PageRole r)
                        ? r
                        : PageRole.Unclassified;
                    byte[] storedBytes;
                    IPageCodec codec = ResolveCodec(request, kvp.Key);
                    if (codec.Transforms(kvp.Key))
                    {
                        storedBytes = new byte[kvp.Value.Length];
                        codec.Encode(kvp.Key, kvp.Value, storedBytes);
                        if (codec is not FormatCipherPageCodecAdapter { ReportsToTracker: true } encAdapter
                            || !ReferenceEquals(encAdapter.Tracker, request.MeasurementTracker))
                        {
                            request.MeasurementTracker?.RecordCodecBytes(storedBytes.Length);
                        }
                    }
                    else
                    {
                        storedBytes = kvp.Value;
                    }
                    revisions.Add(new PreparedRevision(revId++, kvp.Key, storedBytes) { Role = role });
                    if (!newOverlayPages.Contains(kvp.Key) && kvp.Key + 1UL > preExtentPages)
                    {
                        preExtentPages = kvp.Key + 1UL;
                    }
                    if (kvp.Key + 1UL > maxPagePlusOne)
                    {
                        maxPagePlusOne = kvp.Key + 1UL;
                    }
                }

                if (request.MeasurementTracker is { } tracker)
                {
                    long intermediateRevisions = 0;
                    foreach (AcceptedMutationDelta delta in request.AcceptedDeltas)
                    {
                        intermediateRevisions += delta.PageDeltas.Count + delta.IndexDeltas.Count + delta.AllocationReservations.Count;
                        tracker.RecordSharedPageTouch(delta.DataPage);
                        if (delta.AllocationReservations.Count > 0)
                        {
                            tracker.RecordSharedPageTouch(delta.GlobalMapPage);
                            tracker.RecordSharedPageTouch(delta.OwnerMapPage);
                        }
                        foreach (IndexClosureDelta idx in delta.IndexDeltas)
                        {
                            if (idx.TargetLeafPage != 0)
                            {
                                tracker.RecordSharedPageTouch(idx.TargetLeafPage);
                            }
                        }
                    }
                    tracker.RecordMutationMetrics(
                        distinctChangedPages: revisions.Count,
                        intermediateRevisions: intermediateRevisions,
                        protectedReadRebaseBytes: checked((long)revisions.Count * request.Format.PageSize));
                    tracker.RecordSynchronizationCrossing();
                }

                // BUG-CRB-080 (II-03 §6.1): pass pre-growth committed extent so newly allocated pages (p >= preExtentPages)
                // compile as PageOrigin.Append with EffectKind.ResizeExtent and NewTargetsFirst ordering.
                ulong preExtentBytes = checked(preExtentPages * (ulong)request.Format.PageSize);
                ulong fileExtentBytes = checked(maxPagePlusOne * (ulong)request.Format.PageSize);
                var unit = new PreparedUnit(request.Format.PageSize, revisions);
                ProgramPolicy policy = request.ProgramPolicy ?? PublicationPolicy.Ordinary;
                ProgramCompilation compilation = NativeProgram.Compile(unit, policy, request.Cache.FileIncarnation, preExtentBytes);
                if (!compilation.Succeeded || compilation.Program is null)
                {
                    request.PublicationGate.Release(gateLease);
                    IReadOnlyList<NativeGrant>? retained = ReleaseNativeGrantsIfOwned(nativeGrants, request.NativeAdapter, request.LockerId);
                    return new PrepareProgramResult(
                        PrepareProgramStatus.Failure,
                        OpenReason: MutationOpen.Publication,
                        FailureDetail: compilation.Failure ?? "NativeProgram compilation failed.",
                        RetainedReleaseObligations: retained);
                }

                foreach (AcceptedMutationDelta delta in request.AcceptedDeltas)
                {
                    if (delta.OptimisticOriginal is { } orig)
                    {
                        orig.EditMode = 0;
                    }
                }

                var prepared = new PreparedParticipantProgram
                {
                    Unit = unit,
                    Program = compilation.Program,
                    GateLease = gateLease,
                    NativeGrants = nativeGrants,
                    NativeAdapter = request.NativeAdapter,
                    LockerId = request.LockerId,
                    BaseCertificate = request.ExternalReadCertificate,
                    RebasedPageImages = workingPages,
                    Receipts = request.Receipts,
                    FileExtent = fileExtentBytes,
                };
                preparedSucceeded = true;
                return new PrepareProgramResult(PrepareProgramStatus.Prepared, prepared);
            }
            catch
            {
                request.PublicationGate.Release(gateLease);
                ReleaseNativeGrantsIfOwned(nativeGrants, request.NativeAdapter, request.LockerId);
                throw;
            }
        }
        finally
        {
            if (!preparedSucceeded && newlyAcquiredLocalClaims is { Length: > 0 })
            {
                request.LocalLocks.Release(request.LockerId, newlyAcquiredLocalClaims, LockLifetime.Transaction);
            }
        }
    }

    /// <summary>
    /// Export crash-cut images for independent native opener verification across the selected writer policies
    /// (II-09 §23, T-LOCK-48).
    /// </summary>
    public static CrashCutEnumeration ExportCrashCuts(
        ReadOnlyMemory<byte> baseImage,
        PreparedParticipantProgram prepared,
        IReadOnlyList<ProgramPolicy> policies,
        ulong fileIncarnation,
        CrashCutModel? model = null,
        CrashCutContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        ArgumentNullException.ThrowIfNull(policies);
        return CrashCutExporter.EnumerateBranches(baseImage, prepared.Unit, policies, fileIncarnation, model, context);
    }

    /// <summary>
    /// Roll back a local or effectful scope (II-09 §25, T-LOCK-46). Purely private rollback never writes whole
    /// before-pages to disk and preserves sibling committed rows and allocator bits; effectful rollback delegates to
    /// <see cref="ResolutionAttempt"/> scoped compensation.
    /// </summary>
    public static LocalScopeRollbackResult RollbackLocalScope(LocalScopeRollbackRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.HasNativeEffects)
        {
            if (request.CompensateEffectfulScope is null)
            {
                return new LocalScopeRollbackResult(
                    Succeeded: false,
                    WroteNativeRestorePages: false,
                    DelegatedToEffectfulCompensation: true,
                    CompensationReceipt: null,
                    RetainedTransactionPages: request.LocalLocks.HeldBy(request.LockerId),
                    Detail: "Effectful rollback requires a scoped ResolutionAttempt compensation handler; unconditional whole-page restore is forbidden.");
            }

            ResolutionReceipt receipt = request.CompensateEffectfulScope();
            bool ok = receipt.LogicalScopeOutcome is ResolutionLogicalOutcome.RolledBack;
            return new LocalScopeRollbackResult(
                Succeeded: ok,
                WroteNativeRestorePages: false,
                DelegatedToEffectfulCompensation: true,
                CompensationReceipt: receipt,
                RetainedTransactionPages: request.LocalLocks.HeldBy(request.LockerId),
                Detail: ok
                    ? "Effectful rollback delegated to ResolutionAttempt scoped compensation preserving unrelated committed bytes."
                    : $"Effectful compensation retained outcome {receipt.LogicalScopeOutcome}: {receipt.PrimaryError}");
        }

        // Purely private rollback: discard only this scope's overlay deltas and private allocations; zero native writes.
        if (request.Overlay.Depth > 0)
        {
            request.Overlay.RollbackScope();
        }
        else
        {
            request.Overlay.Rollback();
        }

        request.PrivateAllocationReservations?.Clear();
        request.RebuildSurvivingOuterDeltas?.Invoke();

        if (request.ReleasePendingEditLocks)
        {
            request.LocalLocks.ReleaseAll(request.LockerId, LockLifetime.PendingEdit);
        }
        if (request.ReleaseTransactionLocks)
        {
            request.LocalLocks.ReleaseAll(request.LockerId, LockLifetime.Transaction);
        }
        else if (request.ScopeEndedLocalClaims.Count > 0)
        {
            request.LocalLocks.Release(request.LockerId, [.. request.ScopeEndedLocalClaims], LockLifetime.Transaction);
        }

        return new LocalScopeRollbackResult(
            Succeeded: true,
            WroteNativeRestorePages: false,
            DelegatedToEffectfulCompensation: false,
            CompensationReceipt: null,
            RetainedTransactionPages: request.LocalLocks.HeldBy(request.LockerId),
            Detail: "Purely private scope rolled back without native writes; sibling committed rows and bitmap bits preserved.");
    }

    private static List<LockResource> ComputeMissingLocalClaims(
        LocalLockManager locks,
        LockerId locker,
        IReadOnlyList<LockResource> required)
    {
        var missing = new List<LockResource>();
        var seenPages = new HashSet<ulong>();
        foreach (LockResource res in required)
        {
            if (!HasLocalClaim(locks, locker, res) && seenPages.Add(res.Page))
            {
                missing.Add(res);
            }
        }
        return missing;
    }

    private static bool HasLocalClaim(LocalLockManager locks, LockerId locker, LockResource resource) =>
        locks.Holding(resource.Page) is { } held && held.Holder == locker;

    private static (bool Ok, HeldGrantSet? Grants, PrepareProgramStatus FailStatus, int? ErrorCode, MutationOpen OpenReason, string? Detail) AcquireExternalRoles(
        SharedWritePreparationRequest request,
        ILockScheduler scheduler)
    {
        NativeSharingProfile profile = request.Profile!;
        INativeRangeAdapter adapter = request.NativeAdapter!;
        SharedLockRequestCoordinator coordinator = request.RequestCoordinator ?? new SharedLockRequestCoordinator();

        var orderedRequests = new List<(int Rank, NativeRangeRequest Req, NativeResourceRecipe Recipe)>();
        foreach (ExternalResourceTarget target in request.PreflightNativeTargets)
        {
            if (!profile.TryResolveRecipe(target.RequiredRole, out NativeResourceRecipe? recipe) || recipe is null || !recipe.IsQualified)
            {
                return (false, null, PrepareProgramStatus.Unqualified, null, MutationOpen.None,
                    $"NotModelled.UnqualifiedRole: no qualified recipe for {target.RequiredRole}.");
            }
            (ulong offset, ulong length) = recipe.OffsetAndLengthRule(target);
            orderedRequests.Add((recipe.OrderRank, new NativeRangeRequest
            {
                RequestId = Interlocked.Increment(ref s_nextNativeRequestId),
                Generation = profile.ProfileGeneration,
                LogicalOwnerId = request.LockerId,
                ParentAttemptId = request.AttemptSerial,
                FileSessionIncarnation = request.Cache.FileIncarnation,
                ResourceNamespace = recipe.NativeHandleRole,
                Offset = offset,
                Length = length,
                SharedOrExclusive = recipe.Mode,
            }, recipe));
        }

        orderedRequests.Sort((a, b) => a.Rank.CompareTo(b.Rank));
        NativeRangeRequest[] nativePlan = [.. orderedRequests.Select(x => x.Req)];
        LockRequest lockReq = coordinator.ReserveRequest(
            request.LockerId,
            $"Attempt-{request.AttemptSerial}",
            request.OwnerIncarnation,
            request.Cache.FileIncarnation,
            profile.EffectiveObservedSetting,
            [],
            [],
            nativePlan,
            profile.ProfileGeneration,
            request.WaitPolicy);

        LockRequestResult result = coordinator.AcquireResources(
            lockReq,
            request.LocalLocks,
            LockLifetime.Transaction,
            scheduler,
            adapter,
            budgetPolicy: request.LockBudget,
            existingHeldLocalLocks: request.ExistingHeldTransactionLocks,
            tracker: request.MeasurementTracker,
            networkSupervisor: request.NetworkSupervisor,
            cancellation: request.Cancellation);

        if (!result.Succeeded)
        {
            // Keep Jet/DAO error codes (e.g. 3035 MaxLocksPerFile) strictly separate from Win32 NativeError codes (II-09 §28, F-78, R-LOCK-4).
            if (result.DaoError is int daoError)
            {
                return (false, result.Grants, PrepareProgramStatus.Failure, daoError, MutationOpen.None, result.FailureDetail);
            }
            if (result.NativeFailureOutcome == NativeRangeOutcome.Aborted
                || result.Request.PrimaryOutcome is LockRequestPrimaryOutcome.CancelledBeforeGrant or LockRequestPrimaryOutcome.CancelledWithLateGrant)
            {
                return (false, result.Grants, PrepareProgramStatus.Failure, null, MutationOpen.Publication,
                    result.FailureDetail ?? "External native lock acquisition was cancelled.");
            }
            bool isContention = result.Request.PrimaryOutcome is LockRequestPrimaryOutcome.LocalConflict or LockRequestPrimaryOutcome.ExternalWaitExhausted
                || (result.Request.PrimaryOutcome == LockRequestPrimaryOutcome.PlanFailed
                    && result.NativeFailureOutcome == NativeRangeOutcome.Failed
                    && (result.NativeError == 33
                        || (result.NativeError is null
                            && result.FailureDetail is not null
                            && result.FailureDetail.Contains("conflicts with", StringComparison.OrdinalIgnoreCase))));
            if (isContention)
            {
                // Map external native lock contention (Win32 ERROR_LOCK_VIOLATION=33 or portable range conflict) to DAO 3260 (PageMode) or 3218 (RowMode) (r-q71-rlock4).
                bool isRowMode = request.LockGranularity == ExternalLockGranularity.RowMode
                    || string.Equals(profile.EffectiveObservedSetting, "RowMode", StringComparison.OrdinalIgnoreCase);
                return (false, result.Grants, PrepareProgramStatus.Failure, isRowMode ? 3218 : 3260, MutationOpen.None, result.FailureDetail);
            }
            // Non-contention native/OS/network failures (e.g. ERROR_INVALID_HANDLE=6, SMB errors) never leak raw Win32 codes as DAO error numbers.
            string refusalDetail = result.NativeError is int win32Error
                ? $"NotModelled.NativeLockFailure:{win32Error}: {result.FailureDetail ?? "Native range lock acquisition failed."}"
                : $"NotModelled.NativeLockFailure: {result.FailureDetail ?? "Native range lock acquisition failed."}";
            return (false, result.Grants, PrepareProgramStatus.Failure, null, MutationOpen.Publication, refusalDetail);
        }
        return (true, result.Grants, PrepareProgramStatus.Prepared, null, MutationOpen.None, null);
    }

    private static bool TryLoadFreshCommittedPages(
        SharedWritePreparationRequest request,
        HashSet<ulong> newOverlayPages,
        out Dictionary<ulong, byte[]> pages,
        out string? failure)
    {
        var loaded = new Dictionary<ulong, byte[]>();
        pages = loaded;
        ulong knownExtent = ResolveKnownExtentPages(request);

        bool TryLoadPage(ulong pageNumber, out string? loadError)
        {
            if (loaded.ContainsKey(pageNumber))
            {
                loadError = null;
                return true;
            }
            PinResult pin = request.Cache.Pin(pageNumber);
            if (!pin.Succeeded || pin.Pin is null)
            {
                loadError = $"Fresh committed page {pageNumber} could not be pinned: {pin.Failure} {pin.Detail}";
                return false;
            }
            using (pin.Pin)
            {
                request.MeasurementTracker?.RecordImagePin();
                IPageCodec codec = ResolveCodec(request, pageNumber);
                if (codec.Transforms(pageNumber))
                {
                    byte[] decoded = new byte[pin.Pin.Bytes.Length];
                    codec.Decode(pageNumber, pin.Pin.Bytes, decoded);
                    if (codec is not FormatCipherPageCodecAdapter { ReportsToTracker: true } decAdapter
                        || !ReferenceEquals(decAdapter.Tracker, request.MeasurementTracker))
                    {
                        request.MeasurementTracker?.RecordCodecBytes(decoded.Length);
                    }
                    loaded[pageNumber] = decoded;
                }
                else
                {
                    loaded[pageNumber] = pin.Pin.Bytes.ToArray();
                }
            }
            loadError = null;
            return true;
        }

        HashSet<ulong>? optimisticPages = null;
        foreach (AcceptedMutationDelta delta in request.AcceptedDeltas)
        {
            if (delta.OptimisticOriginal is { IsOptimistic: true })
            {
                (optimisticPages ??= []).Add(delta.DataPage);
            }
        }

        foreach (ulong p in request.Overlay.ChangedPages)
        {
            // BUG-CRB-018: newly allocated overlay pages past committed EOF (created via ReplacesPage/WholePage) do
            // not exist in committed backing yet; initialize a zero buffer and materialize via overlay deltas in Step 6a.
            if (p >= knownExtent
                && (optimisticPages is null || !optimisticPages.Contains(p))
                && request.Cache.OverlayPageReplacesBase(request.Overlay, p))
            {
                loaded[p] = new byte[request.Format.PageSize];
                newOverlayPages.Add(p);
                continue;
            }
            if (!TryLoadPage(p, out failure))
            {
                return false;
            }
        }
        foreach (AcceptedMutationDelta delta in request.AcceptedDeltas)
        {
            if (!TryLoadPage(delta.DataPage, out failure))
            {
                return false;
            }
            if (delta.AllocationReservations.Count > 0)
            {
                if (!TryLoadPage(delta.GlobalMapPage, out failure)
                    || !TryLoadPage(delta.OwnerMapPage, out failure))
                {
                    return false;
                }
            }
            foreach (IndexClosureDelta idx in delta.IndexDeltas)
            {
                if (!idx.TraverseFromRoot && idx.TargetLeafPage != 0 && !TryLoadPage(idx.TargetLeafPage, out failure))
                {
                    return false;
                }
            }
        }
        failure = null;
        return true;
    }

    private static bool TryApplyOverlayPagesOntoFresh(
        SharedWritePreparationRequest request,
        HashSet<ulong> newOverlayPages,
        Dictionary<ulong, byte[]> workingPages,
        out RebaseConflict? conflict,
        out string? failure)
    {
        conflict = null;
        failure = null;
        IReadOnlyCollection<ulong> changedPages = request.Overlay.ChangedPages;
        if (changedPages.Count == 0)
        {
            return true;
        }

        var acceptedDataPages = new Dictionary<ulong, (bool HasReplacesPage, HashSet<IPageDelta> Deltas)>();
        var acceptedAllocOrIndexPages = new HashSet<ulong>();
        foreach (AcceptedMutationDelta delta in request.AcceptedDeltas)
        {
            if (delta.PageDeltas.Count > 0)
            {
                if (!acceptedDataPages.TryGetValue(delta.DataPage, out (bool HasReplacesPage, HashSet<IPageDelta> Deltas) info))
                {
                    info = (false, new HashSet<IPageDelta>(ReferenceEqualityComparer.Instance));
                }
                bool hasReplaces = info.HasReplacesPage;
                foreach (IPageDelta pd in delta.PageDeltas)
                {
                    info.Deltas.Add(pd);
                    if (pd.ReplacesPage)
                    {
                        hasReplaces = true;
                    }
                }
                acceptedDataPages[delta.DataPage] = (hasReplaces, info.Deltas);
            }
            if (delta.AllocationReservations.Count > 0)
            {
                acceptedAllocOrIndexPages.Add(delta.GlobalMapPage);
                acceptedAllocOrIndexPages.Add(delta.OwnerMapPage);
            }
            foreach (IndexClosureDelta idx in delta.IndexDeltas)
            {
                // Avoid double-applying an index leaf edit from Overlay when Step 8 applies idx (even under TraverseFromRoot).
                if (idx.TargetLeafPage != 0)
                {
                    acceptedAllocOrIndexPages.Add(idx.TargetLeafPage);
                }
            }
        }

        foreach (ulong p in changedPages)
        {
            bool isNew = newOverlayPages.Contains(p);
            if (acceptedDataPages.TryGetValue(p, out (bool HasReplacesPage, HashSet<IPageDelta> Deltas) acceptedInfo))
            {
                if (!isNew || acceptedInfo.HasReplacesPage)
                {
                    continue;
                }
                if (!request.Cache.TryRebaseOverlayPageInto(
                        request.Overlay,
                        p,
                        workingPages[p],
                        out conflict,
                        out failure,
                        skipDeltas: acceptedInfo.Deltas,
                        checkFootprints: false))
                {
                    return false;
                }
                continue;
            }
            if (!isNew && acceptedAllocOrIndexPages.Contains(p))
            {
                continue;
            }
            bool crossDomainCipher = !isNew
                && request.PageCodec is { } codec
                && codec.Transforms(p)
                && !request.Cache.Codec.Transforms(p);
            bool checkFootprints = !isNew && !crossDomainCipher;
            if (!request.Cache.TryRebaseOverlayPageInto(
                    request.Overlay,
                    p,
                    workingPages[p],
                    out conflict,
                    out failure,
                    checkFootprints: checkFootprints,
                    failIfRebasedWithoutFootprints: crossDomainCipher))
            {
                return false;
            }
        }

        return true;
    }

    private static bool ApplyPageDeltasOntoFresh(
        SharedWritePreparationRequest request,
        AcceptedMutationDelta delta,
        Dictionary<ulong, byte[]> workingPages,
        out string? failure)
    {
        if (delta.PageDeltas.Count == 0)
        {
            failure = null;
            return true;
        }

        byte[] pageBytes = workingPages[delta.DataPage];
        bool allowOverwrite = delta.OptimisticOriginal is { ConflictAlreadyReported: true };
        if (!allowOverwrite && delta.BasePageBytes is { } baseBytes)
        {
            foreach (IPageDelta pageDelta in delta.PageDeltas)
            {
                DeltaFootprint fp = pageDelta.Footprint;
                if (!fp.IsNone && fp.Length > 0)
                {
                    ReadOnlySpan<byte> expected = baseBytes.AsSpan(fp.Offset, fp.Length);
                    ReadOnlySpan<byte> current = pageBytes.AsSpan(fp.Offset, fp.Length);
                    for (int i = 0; i < fp.Length; i++)
                    {
                        if (((expected[i] ^ current[i]) & fp.Mask) != 0)
                        {
                            failure = $"Rebase conflict on page {delta.DataPage} at offset 0x{fp.Offset:X} (length {fp.Length}, mask 0x{fp.Mask:X2}): another locker committed overlapping bytes.";
                            return false;
                        }
                    }
                }
            }
        }

        foreach (IPageDelta pageDelta in delta.PageDeltas)
        {
            pageDelta.Apply(pageBytes);
        }
        failure = null;
        return true;
    }

    private static bool ApplyIndexDeltaOntoFreshLeaf(
        byte[] leafBytes,
        uint resolvedLeafPage,
        IndexClosureDelta delta,
        FormatDescriptor format,
        out int? daoError,
        out string? failure)
    {
        if (IndexPages.Decode(leafBytes, format, out string? decodeFailure) is not { } leaf)
        {
            daoError = null;
            failure = decodeFailure ?? "Invalid index leaf page.";
            return false;
        }

        List<byte[]> existing = [.. IndexPages.Entries(leaf)];
        if (delta.IsUnique)
        {
            foreach (byte[] entry in existing)
            {
                if (delta.OldEntry is not null && entry.AsSpan().SequenceEqual(delta.OldEntry))
                {
                    continue;
                }
                if (entry.Length >= 4 && entry.AsSpan(0, entry.Length - 4).SequenceEqual(delta.NewKeyBytes))
                {
                    daoError = MutationError.Duplicate;
                    failure = $"Duplicate key in unique index #{delta.PhysicalIndex.Number} (3022) discovered on refreshed leaf {resolvedLeafPage}.";
                    return false;
                }
            }
        }

        bool ok = delta.OldEntry is { } oldEntry
            ? IndexEntryReplacement.TryApply(leafBytes, oldEntry, delta.NewEntry, format, out failure)
            : IndexEntryInsert.TryApply(leafBytes, delta.NewEntry, format, out failure);

        daoError = null;
        return ok;
    }

    private static bool TryResolveEmptyIndexLeaf(
        PageSource workingSource,
        FormatDescriptor format,
        PhysicalIndex physicalIndex,
        uint tableDefPage,
        byte[] newKeyBytes,
        out uint emptyLeafPage,
        out string? failure)
    {
        emptyLeafPage = 0;
        failure = null;
        uint page = physicalIndex.RootPage;
        if (page == 0)
        {
            failure = $"Physical index {physicalIndex.Number} has root page 0.";
            return false;
        }
        KeyBound bound = KeyBound.Low(newKeyBytes);
        var seen = new HashSet<uint>();
        const int maxDepth = 64;
        for (int depth = 0; depth < maxDepth; depth++)
        {
            if (!seen.Add(page))
            {
                failure = $"Empty index {physicalIndex.Number} descent revisits page {page}.";
                return false;
            }
            IndexPage? decoded;
            string? decodeFail;
            if (workingSource.TryGetWorkingPage(page, out byte[]? workingBytes))
            {
                decoded = IndexPages.Decode(workingBytes!, format, out decodeFail);
            }
            else
            {
                using PinLeaseResult pin = workingSource.Cache.PinLease(page);
                if (!pin.Succeeded)
                {
                    failure = $"Empty index {physicalIndex.Number} page {page} could not be pinned.";
                    return false;
                }
                decoded = IndexPages.Decode(pin.Bytes, format, out decodeFail);
            }
            if (decoded is not { } p)
            {
                failure = $"Empty index {physicalIndex.Number} page {page}: {decodeFail}";
                return false;
            }
            if (p.Owner != tableDefPage)
            {
                failure = $"Empty index {physicalIndex.Number} page {page} is owned by TableDef {p.Owner}, not {tableDefPage}.";
                return false;
            }
            if (p.IsLeaf)
            {
                if (p.Count != 0)
                {
                    failure = $"Index {physicalIndex.Number} leaf {page} unexpectedly has {p.Count} entries during empty-index resolution.";
                    return false;
                }
                emptyLeafPage = page;
                return true;
            }
            uint? child = null;
            for (int i = 0; i < p.Count; i++)
            {
                if (bound.Admits(p.Entry(i).Key))
                {
                    child = p.Entry(i).ChildPage;
                    break;
                }
            }
            child ??= p.TailChild != 0 ? p.TailChild : p.Count > 0 ? p.Entry(p.Count - 1).ChildPage : null;
            if (child is not uint next || next == 0)
            {
                failure = $"Empty index {physicalIndex.Number} interior page {page} has no child.";
                return false;
            }
            page = next;
        }
        failure = $"Empty index {physicalIndex.Number} descent exceeded {maxDepth} levels.";
        return false;
    }

    private static int HighestProfileRank(NativeSharingProfile? profile, IReadOnlyList<ExternalResourceTarget> targets)
    {
        if (profile is null)
        {
            return int.MinValue;
        }
        int highest = int.MinValue;
        foreach (ExternalResourceTarget target in targets)
        {
            if (profile.TryResolveRecipe(target.RequiredRole, out NativeResourceRecipe? recipe) && recipe is not null)
            {
                highest = Math.Max(highest, recipe.OrderRank);
            }
        }
        return highest;
    }

    internal static IReadOnlyList<NativeGrant>? ReleaseNativeGrantsIfOwned(HeldGrantSet? grants, INativeRangeAdapter? adapter, LockerId locker)
    {
        if (grants is null || adapter is null)
        {
            return null;
        }
        for (int i = grants.ExactNativeGrantHandles.Count - 1; i >= 0; i--)
        {
            NativeGrant grant = grants.ExactNativeGrantHandles[i];
            if (grant.ReleaseState == NativeGrantReleaseState.Released)
            {
                grants.RemoveSettledObligation(grant);
                continue;
            }
            NativeRangeReleaseResult rel = adapter.Release(grant, locker);
            if (rel.Succeeded)
            {
                grants.RemoveSettledObligation(grant);
            }
            else
            {
                grants.RecordRemainingReleaseObligation(grant);
            }
        }
        return grants.RemainingReleaseObligations.Count > 0 ? [.. grants.RemainingReleaseObligations] : null;
    }
}

/// <summary>Lock granularity observed on a connection/database open (<c>R-LOCK-4 WRITE-TIMING</c>).</summary>
public enum ExternalLockGranularity : byte
{
    PageMode = 0,
    RowMode = 1,
}

/// <summary>Result of a SQL or Recordset operation against <see cref="ExternalWriteLifecycle"/>.</summary>
public readonly record struct ExternalOperationOutcome(
    bool Succeeded,
    int RecordsAffected,
    int? DaoError = null,
    string? ErrorMessage = null);

/// <summary>
/// Portable model of multi-participant pessimistic <c>Edit</c>, <c>CancelUpdate</c>, <c>Update</c>,
/// <c>Recordset.Close</c>, <c>Database.Close</c>, and killed-holder OS lock recovery grounded in
/// <c>R-LOCK-4 WRITE-TIMING</c> and <c>WRITE-FAIL</c> (<c>evidence/r-q71-rlock4/write-fail-cancel-vs-close-release</c>,
/// <c>evidence/r-q71-rlock4/write-fail-kill-and-fast-reacquire</c>).
/// </summary>
public sealed class ExternalWriteLifecycle
{
    private readonly Lock _latch = new();
    private readonly LocalLockManager _localLocks = new();
    private readonly INativeRangeAdapter _nativeAdapter;
    private readonly List<NativeGrant> _trackedNativeGrants = [];
    private readonly Dictionary<NativeGrant, int> _trackedGrantRefs = new(ReferenceEqualityComparer.Instance);
    private readonly NativeSharingProfile _profile;
    private readonly Dictionary<LockerId, ParticipantSession> _sessions = [];
    private readonly Dictionary<ExternalCursorLifetime, PendingEditBuffer> _pendingEdits = [];
    private readonly Dictionary<ulong, byte[]> _diskPages = [];
    private ulong _nativeRequestSeq;
    private ulong _databaseIncarnationSeq;

    public ExternalWriteLifecycle(
        IReadOnlyDictionary<ulong, byte[]> initialDiskPages,
        NativeSharingProfile profile,
        INativeRangeAdapter? nativeAdapter = null)
    {
        ArgumentNullException.ThrowIfNull(initialDiskPages);
        ArgumentNullException.ThrowIfNull(profile);
        _profile = profile;
        _nativeAdapter = nativeAdapter ?? new PortableNativeRangeAdapter();
        foreach ((ulong page, byte[] bytes) in initialDiskPages)
        {
            _diskPages[page] = bytes.ToArray();
        }
    }

    private int _highWaterProcessSlots;

    public bool LockFileExists
    {
        get
        {
            lock (_latch)
            {
                return _sessions.Count > 0;
            }
        }
    }

    public int LockFileSizeBytes
    {
        get
        {
            lock (_latch)
            {
                return _sessions.Count == 0 ? 0 : _highWaterProcessSlots * 64;
            }
        }
    }

    public IReadOnlyList<NativeGrant> ActiveNativeGrants
    {
        get
        {
            if (_nativeAdapter is PortableNativeRangeAdapter portable)
            {
                return portable.ActiveGrants;
            }
            lock (_latch)
            {
                return [.. _trackedNativeGrants];
            }
        }
    }

    public ReadOnlySpan<byte> ReadCommittedDiskPage(ulong pageNumber)
    {
        lock (_latch)
        {
            return _diskPages[pageNumber];
        }
    }

    public int ReadCommittedInt32(ulong pageNumber, int byteOffset)
    {
        lock (_latch)
        {
            return BinaryPrimitives.ReadInt32LittleEndian(_diskPages[pageNumber].AsSpan(byteOffset, 4));
        }
    }

    public ExternalDatabaseLifetime OpenDatabase(LockerId locker, int processId)
    {
        lock (_latch)
        {
            if (_sessions.TryGetValue(locker, out ParticipantSession? existing))
            {
                return existing.Database;
            }
            var db = new ExternalDatabaseLifetime(++_databaseIncarnationSeq, _localLocks);
            _sessions[locker] = new ParticipantSession(locker, processId, db);
            int distinctProcs = _sessions.Values.Select(static s => s.ProcessId).Distinct().Count();
            if (distinctProcs > _highWaterProcessSlots)
            {
                _highWaterProcessSlots = distinctProcs;
            }
            return db;
        }
    }

    public ExternalCursorLifetime OpenRecordset(LockerId locker, ExternalCursorKind kind)
    {
        lock (_latch)
        {
            if (!_sessions.TryGetValue(locker, out ParticipantSession? session))
            {
                throw new InvalidOperationException($"Locker {locker.Value} has no open Database.");
            }
            ExternalCursorLifetime cursor = session.Database.OpenCursor(locker, kind);
            session.Cursors.Add(cursor);
            return cursor;
        }
    }

    public ExternalOperationOutcome BeginPessimisticEdit(
        ExternalCursorLifetime cursor,
        ulong dataPage,
        int valueOffset,
        int newValue)
    {
        ArgumentNullException.ThrowIfNull(cursor);
        lock (_latch)
        {
            if (!cursor.TryValidateUsable(out int? err, out string? msg))
            {
                return new ExternalOperationOutcome(false, 0, err, msg);
            }
            if (!_sessions.TryGetValue(cursor.LockerId, out ParticipantSession? session))
            {
                return new ExternalOperationOutcome(false, 0, ExternalCoherentErrors.ObjectInvalidOrNoLongerSet, "Object invalid or no longer set.");
            }

            if (_pendingEdits.TryGetValue(cursor, out PendingEditBuffer? existing))
            {
                if (existing.DataPage == dataPage)
                {
                    _pendingEdits[cursor] = existing with { ValueOffset = valueOffset, NewValue = newValue };
                    return new ExternalOperationOutcome(true, 0);
                }
                _pendingEdits.Remove(cursor);
                ReleasePendingBufferLocked(existing);
            }

            if (!TryCreateNativeEditRequest(session, dataPage, out NativeRangeRequest? req, out string? profileRefusal))
            {
                return new ExternalOperationOutcome(false, 0, null, profileRefusal);
            }

            bool sameProcessHolder = IsSameProcessLocalConflict(session, dataPage);
            NativeRangeAcquireResult native = _nativeAdapter.Acquire(req!, canonicalAliasGroup: $"page-{dataPage}");
            if (!native.Granted || native.Grant is null)
            {
                int conflictErr = sameProcessHolder ? MutationError.LockedBySession : 3260;
                return new ExternalOperationOutcome(false, 0, conflictErr, native.FailureDetail);
            }
            TrackNativeGrantLocked(native.Grant);

            if (!cursor.TryEnterPendingEdit([new LockResource(dataPage, LockPurpose.DataPage)]))
            {
                ReleaseNativeGrantLocked(native.Grant, cursor.LockerId);
                int conflictErr = sameProcessHolder ? MutationError.LockedBySession : 3260;
                return new ExternalOperationOutcome(false, 0, conflictErr, "Could not update; currently locked.");
            }

            _pendingEdits[cursor] = new PendingEditBuffer(session, cursor, dataPage, valueOffset, newValue, native.Grant);
            // Zero uncommitted bytes leak to disk during Edit / field assignment (r-q71-rlock4).
            return new ExternalOperationOutcome(true, 0);
        }
    }

    public int GetEditMode(ExternalCursorLifetime cursor)
    {
        lock (_latch)
        {
            return _pendingEdits.ContainsKey(cursor) ? 1 : 0;
        }
    }

    public ExternalOperationOutcome CancelUpdate(ExternalCursorLifetime cursor)
    {
        ArgumentNullException.ThrowIfNull(cursor);
        lock (_latch)
        {
            if (!cursor.TryValidateUsable(out int? err, out string? msg))
            {
                return new ExternalOperationOutcome(false, 0, err, msg);
            }
            if (!_pendingEdits.Remove(cursor, out PendingEditBuffer? pending))
            {
                return new ExternalOperationOutcome(false, 0, MutationError.NoEdit, "Update or CancelUpdate without AddNew or Edit.");
            }
            ReleasePendingBufferLocked(pending);
            return new ExternalOperationOutcome(true, 0);
        }
    }

    public ExternalOperationOutcome Update(ExternalCursorLifetime cursor)
    {
        ArgumentNullException.ThrowIfNull(cursor);
        lock (_latch)
        {
            if (!cursor.TryValidateUsable(out int? err, out string? msg))
            {
                return new ExternalOperationOutcome(false, 0, err, msg);
            }
            if (!_pendingEdits.Remove(cursor, out PendingEditBuffer? pending))
            {
                return new ExternalOperationOutcome(false, 0, MutationError.NoEdit, "Update or CancelUpdate without AddNew or Edit.");
            }

            if (pending.Session.InTransaction)
            {
                // Stage pending edit privately in memory (0 uncommitted bytes on disk) and transfer lock/grant to
                // transaction lifetime until CommitTransaction/RollbackTransaction/CloseDatabase/KillHolderProcess.
                _ = _localLocks.Acquire(
                    pending.Session.Locker,
                    [new LockResource(pending.DataPage, LockPurpose.DataPage)],
                    LockLifetime.Transaction,
                    LockWaitPolicy.NoWait,
                    NoWaitScheduler.Instance);
                pending.Session.TxNativeGrants.Add(pending.NativeGrant);
                pending.Session.TxPages.Add(pending.DataPage);
                pending.Session.TxWrites[(pending.DataPage, pending.ValueOffset)] = pending.NewValue;
                pending.Cursor.ExitPendingEdit();
                return new ExternalOperationOutcome(true, 1);
            }

            // Persist the pending change cleanly to disk and release PendingEdit + native EditOwner immediately.
            BinaryPrimitives.WriteInt32LittleEndian(_diskPages[pending.DataPage].AsSpan(pending.ValueOffset, 4), pending.NewValue);
            ReleasePendingBufferLocked(pending);
            return new ExternalOperationOutcome(true, 1);
        }
    }

    public void CloseRecordset(ExternalCursorLifetime cursor)
    {
        ArgumentNullException.ThrowIfNull(cursor);
        lock (_latch)
        {
            if (_pendingEdits.Remove(cursor, out PendingEditBuffer? pending))
            {
                ReleasePendingBufferLocked(pending);
            }
            if (_sessions.TryGetValue(cursor.LockerId, out ParticipantSession? session))
            {
                session.Cursors.Remove(cursor);
            }
            cursor.Close();
        }
    }

    public void CloseDatabase(LockerId locker)
    {
        lock (_latch)
        {
            if (!_sessions.Remove(locker, out ParticipantSession? session))
            {
                return;
            }
            foreach ((ExternalCursorLifetime cursor, PendingEditBuffer pending) in _pendingEdits.Where(kv => ReferenceEquals(kv.Value.Session, session)).ToArray())
            {
                _pendingEdits.Remove(cursor);
                ReleasePendingBufferLocked(pending);
            }
            foreach (NativeGrant grant in session.TxNativeGrants.ToArray())
            {
                ReleaseNativeGrantLocked(grant, locker);
            }
            session.TxNativeGrants.Clear();
            session.TxWrites.Clear();
            session.TxPages.Clear();
            _localLocks.ReleaseAll(locker, LockLifetime.PendingEdit);
            _localLocks.ReleaseAll(locker, LockLifetime.Transaction);
            session.Database.CloseDatabase();
            _highWaterProcessSlots = _sessions.Count == 0
                ? 0
                : _sessions.Values.Select(static s => s.ProcessId).Distinct().Count();
        }
    }

    public void BeginTransaction(LockerId locker)
    {
        lock (_latch)
        {
            if (!_sessions.TryGetValue(locker, out ParticipantSession? session))
            {
                throw new InvalidOperationException($"Locker {locker.Value} has no open Database.");
            }
            session.InTransaction = true;
        }
    }

    public ExternalOperationOutcome ExecuteUpdate(
        LockerId caller,
        ulong dataPage,
        int valueOffset,
        int delta,
        ExternalLockGranularity granularity = ExternalLockGranularity.PageMode)
    {
        lock (_latch)
        {
            if (!_sessions.TryGetValue(caller, out ParticipantSession? session))
            {
                return new ExternalOperationOutcome(false, 0, ExternalCoherentErrors.ObjectInvalidOrNoLongerSet, "Database is not open.");
            }

            // Check profile-qualified native range conflict against other process holders first (3260/3218); same-process conflicts map to 3188.
            if (!TryCreateNativeEditRequest(session, dataPage, out NativeRangeRequest? probeReq, out string? profileRefusal))
            {
                return new ExternalOperationOutcome(false, 0, null, profileRefusal);
            }
            bool sameProcessHolder = IsSameProcessLocalConflict(session, dataPage);
            NativeRangeAcquireResult acquired = _nativeAdapter.Acquire(probeReq!, canonicalAliasGroup: $"page-{dataPage}");
            if (!acquired.Granted || acquired.Grant is null)
            {
                int err = sameProcessHolder
                    ? MutationError.LockedBySession
                    : granularity == ExternalLockGranularity.RowMode ? 3218 : 3260;
                return new ExternalOperationOutcome(
                    false,
                    0,
                    err,
                    sameProcessHolder
                        ? "Could not update; currently locked by another session on this machine."
                        : "Could not update; currently locked by user 'admin' on machine 'TEST'.");
            }
            TrackNativeGrantLocked(acquired.Grant);

            if (session.InTransaction)
            {
                // Keep transaction write private in memory (0 B on disk) and retain native grant until Commit/Rollback/Kill.
                session.TxNativeGrants.Add(acquired.Grant);
                session.TxPages.Add(dataPage);
                int current = session.TxWrites.TryGetValue((dataPage, valueOffset), out int staged)
                    ? staged
                    : BinaryPrimitives.ReadInt32LittleEndian(_diskPages[dataPage].AsSpan(valueOffset, 4));
                session.TxWrites[(dataPage, valueOffset)] = current + delta;
                return new ExternalOperationOutcome(true, 1);
            }

            // Auto-commit SQL statement: write to committed disk image and release native grant immediately.
            int existing = BinaryPrimitives.ReadInt32LittleEndian(_diskPages[dataPage].AsSpan(valueOffset, 4));
            BinaryPrimitives.WriteInt32LittleEndian(_diskPages[dataPage].AsSpan(valueOffset, 4), existing + delta);
            ReleaseNativeGrantLocked(acquired.Grant, caller);
            return new ExternalOperationOutcome(true, 1);
        }
    }

    public ExternalOperationOutcome CommitTransaction(LockerId locker)
    {
        lock (_latch)
        {
            if (!_sessions.TryGetValue(locker, out ParticipantSession? session) || !session.InTransaction)
            {
                return new ExternalOperationOutcome(false, 0, MutationError.NoTransaction, "No active transaction.");
            }
            foreach (((ulong page, int offset), int val) in session.TxWrites)
            {
                BinaryPrimitives.WriteInt32LittleEndian(_diskPages[page].AsSpan(offset, 4), val);
            }
            session.TxWrites.Clear();
            session.TxPages.Clear();
            session.InTransaction = false;
            foreach (NativeGrant grant in session.TxNativeGrants.ToArray())
            {
                ReleaseNativeGrantLocked(grant, locker);
            }
            session.TxNativeGrants.Clear();
            _localLocks.ReleaseAll(locker, LockLifetime.Transaction);
            return new ExternalOperationOutcome(true, 0);
        }
    }

    public ExternalOperationOutcome RollbackTransaction(LockerId locker)
    {
        lock (_latch)
        {
            if (!_sessions.TryGetValue(locker, out ParticipantSession? session) || !session.InTransaction)
            {
                return new ExternalOperationOutcome(false, 0, MutationError.NoTransaction, "No active transaction.");
            }
            session.TxWrites.Clear();
            session.TxPages.Clear();
            session.InTransaction = false;
            foreach (NativeGrant grant in session.TxNativeGrants.ToArray())
            {
                ReleaseNativeGrantLocked(grant, locker);
            }
            session.TxNativeGrants.Clear();
            _localLocks.ReleaseAll(locker, LockLifetime.Transaction);
            return new ExternalOperationOutcome(true, 0);
        }
    }

    /// <summary>
    /// Simulate OS termination (<c>TerminateProcess</c>, <c>0xDEAD</c>) of <paramref name="holder"/>:
    /// OS immediately releases all native byte-range grants owned by the process, zero uncommitted transaction or
    /// pending-Edit bytes remain on disk, and <c>.laccdb</c> stays at 128 B while surviving sessions stay open
    /// (<c>evidence/r-q71-rlock4/write-fail-kill-and-fast-reacquire</c>).
    /// </summary>
    public void KillHolderProcess(LockerId holder)
    {
        lock (_latch)
        {
            if (!_sessions.Remove(holder, out ParticipantSession? session))
            {
                return;
            }
            foreach ((ExternalCursorLifetime cursor, PendingEditBuffer pending) in _pendingEdits.Where(kv => ReferenceEquals(kv.Value.Session, session)).ToArray())
            {
                _pendingEdits.Remove(cursor);
                ReleaseNativeGrantLocked(pending.NativeGrant, holder);
            }
            foreach (ExternalCursorLifetime cursor in session.Cursors.ToArray())
            {
                cursor.Close();
            }
            foreach (NativeGrant grant in session.TxNativeGrants.ToArray())
            {
                ReleaseNativeGrantLocked(grant, holder);
            }
            session.TxNativeGrants.Clear();
            session.TxWrites.Clear();
            session.TxPages.Clear();
            session.InTransaction = false;
            _localLocks.ReleaseAll(holder, LockLifetime.PendingEdit);
            _localLocks.ReleaseAll(holder, LockLifetime.Transaction);
            session.Database.CloseDatabase();
            if (_sessions.Count == 0)
            {
                _highWaterProcessSlots = 0;
            }
        }
    }

    private bool IsSameProcessLocalConflict(ParticipantSession caller, ulong dataPage)
    {
        if (_localLocks.Holding(dataPage) is { } held && held.Holder != caller.Locker
            && _sessions.TryGetValue(held.Holder, out ParticipantSession? holderSession))
        {
            return holderSession.ProcessId == caller.ProcessId;
        }
        foreach (ParticipantSession other in _sessions.Values)
        {
            if (other.Locker != caller.Locker && other.ProcessId == caller.ProcessId)
            {
                if (other.TxPages.Contains(dataPage)
                    || _pendingEdits.Values.Any(p => p.Session.Locker == other.Locker && p.DataPage == dataPage))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private bool TryCreateNativeEditRequest(
        ParticipantSession session,
        ulong dataPage,
        out NativeRangeRequest? request,
        out string? refusalReason)
    {
        if (!_profile.EditAndUpdateRecipes.IsQualified
            || !_profile.TryResolveRecipe(NativeIntentRole.EditOwner, out NativeResourceRecipe? recipe)
            || recipe is null
            || !recipe.IsQualified)
        {
            request = null;
            refusalReason = "NotModelled.UnqualifiedSharingProfile: EditOwner native recipe lacks supporting oracle captures.";
            return false;
        }

        var target = new ExternalResourceTarget(
            ExternalReferenceKind.DataRootPage,
            dataPage,
            Slot: null,
            ExpectedOwnerPage: null,
            RequiredRole: NativeIntentRole.EditOwner);
        (ulong offset, ulong length) = recipe.OffsetAndLengthRule(target);
        request = new NativeRangeRequest
        {
            RequestId = ++_nativeRequestSeq,
            Generation = _profile.ProfileGeneration,
            LogicalOwnerId = session.Locker,
            FileSessionIncarnation = 1,
            TargetHandleOwner = $"proc-{session.ProcessId}",
            ResourceNamespace = recipe.NativeHandleRole,
            Offset = offset,
            Length = length,
            SharedOrExclusive = recipe.Mode,
        };
        refusalReason = null;
        return true;
    }

    private void ReleasePendingBufferLocked(PendingEditBuffer pending)
    {
        ReleaseNativeGrantLocked(pending.NativeGrant, pending.Session.Locker);
        pending.Cursor.ExitPendingEdit();
    }

    private sealed class NoWaitScheduler : ILockScheduler
    {
        public static NoWaitScheduler Instance { get; } = new();

        public void Wait(LockerId waiter, LockConflict conflict, TimeSpan delay) { }
    }

    private void TrackNativeGrantLocked(NativeGrant grant)
    {
        if (_nativeAdapter is PortableNativeRangeAdapter)
        {
            return;
        }
        if (_trackedGrantRefs.TryGetValue(grant, out int count))
        {
            _trackedGrantRefs[grant] = count + 1;
        }
        else
        {
            _trackedGrantRefs[grant] = 1;
            _trackedNativeGrants.Add(grant);
        }
    }

    private void ReleaseNativeGrantLocked(NativeGrant grant, LockerId locker)
    {
        if (_nativeAdapter is PortableNativeRangeAdapter portable)
        {
            portable.Release(grant, locker);
            return;
        }
        if (_trackedGrantRefs.TryGetValue(grant, out int count))
        {
            if (count > 1)
            {
                _trackedGrantRefs[grant] = count - 1;
                _nativeAdapter.Release(grant, locker);
                return;
            }
            _trackedGrantRefs.Remove(grant);
        }
        NativeRangeReleaseResult rel = _nativeAdapter.Release(grant, locker);
        if (rel.Succeeded && grant.ReleaseState != NativeGrantReleaseState.Active)
        {
            _trackedNativeGrants.Remove(grant);
        }
    }

    private sealed class ParticipantSession(LockerId locker, int processId, ExternalDatabaseLifetime database)
    {
        public LockerId Locker { get; } = locker;
        public int ProcessId { get; } = processId;
        public ExternalDatabaseLifetime Database { get; } = database;
        public List<ExternalCursorLifetime> Cursors { get; } = [];
        public List<NativeGrant> TxNativeGrants { get; } = [];
        public HashSet<ulong> TxPages { get; } = [];
        public Dictionary<(ulong Page, int Offset), int> TxWrites { get; } = [];
        public bool InTransaction { get; set; }
    }

    private sealed record PendingEditBuffer(
        ParticipantSession Session,
        ExternalCursorLifetime Cursor,
        ulong DataPage,
        int ValueOffset,
        int NewValue,
        NativeGrant NativeGrant);
}
