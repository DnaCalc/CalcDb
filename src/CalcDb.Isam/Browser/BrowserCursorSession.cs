using CalcDb.Format;
using CalcDb.Storage;
using CalcDb.Storage.Browser;

namespace CalcDb.Isam.Browser;

/// <summary>Cursor policy for <see cref="BrowserPopulationCursor"/> wrapping <see cref="PopulationCursor"/>.</summary>
public enum BrowserPopulationCursorMode
{
    Dynaset,
    Snapshot,
    ForwardOnly,
}

/// <summary>Outcome of creating a <see cref="BrowserCursorSession"/>.</summary>
public sealed record BrowserCursorSessionCreateResult(
    bool Succeeded,
    BrowserCursorSession? Session,
    BrowserReaderFailure? Failure);

/// <summary>Outcome of opening a <see cref="BrowserTableCursor"/>.</summary>
public sealed record BrowserTableCursorOpenResult(
    bool Succeeded,
    BrowserTableCursor? Cursor,
    BrowserReaderFailure? Failure);

/// <summary>Outcome of opening a <see cref="BrowserPopulationCursor"/>.</summary>
public sealed record BrowserPopulationCursorOpenResult(
    bool Succeeded,
    BrowserPopulationCursor? Cursor,
    BrowserReaderFailure? Failure);

/// <summary>Outcome of a cursor move operation.</summary>
public sealed record BrowserMoveResult(
    bool Succeeded,
    MoveOutcome Outcome,
    BrowserReaderFailure? Failure);

/// <summary>Outcome of setting or clearing a logical index on <see cref="BrowserTableCursor"/>.</summary>
public sealed record BrowserIndexResult(
    bool Succeeded,
    IndexRefusal Refusal,
    BrowserReaderFailure? Failure);

/// <summary>Outcome of an indexed <c>Seek</c> on <see cref="BrowserTableCursor"/>.</summary>
public sealed record BrowserSeekResult(
    bool Succeeded,
    bool Found,
    IndexRefusal Refusal,
    BrowserReaderFailure? Failure);

/// <summary>Outcome of reading a bookmark.</summary>
public sealed record BrowserBookmarkResult(
    bool Succeeded,
    byte[]? Bookmark,
    BrowserReaderFailure? Failure);

/// <summary>Outcome of reading <c>PercentPosition</c>.</summary>
public sealed record BrowserPercentResult(
    bool Succeeded,
    float? Percent,
    BrowserReaderFailure? Failure);

/// <summary>Outcome of a void cursor positioning operation (SetBookmark, SetPercentPosition, SetAbsolutePosition).</summary>
public sealed record BrowserOperationOutcome(
    bool Succeeded,
    BrowserReaderFailure? Failure)
{
    public static BrowserOperationOutcome Ok { get; } = new(true, null);

    public static BrowserOperationOutcome Fail(BrowserReaderFailure failure) => new(false, failure);
}

/// <summary>Outcome of reading a native field value through a browser cursor.</summary>
public sealed record BrowserFieldReadResult(
    bool Succeeded,
    NativeValue Value,
    BrowserReaderFailure? Failure);

/// <summary>Outcome of reading a native field value with a retained <see cref="BrowserOwnedValueLease"/> (T-PLAT-16).</summary>
public sealed record BrowserOwnedValueReadResult(
    bool Succeeded,
    BrowserOwnedValueLease? Lease,
    BrowserReaderFailure? Failure);

/// <summary>Outcome of a <c>FindFirst</c>/<c>FindNext</c>/<c>FindPrevious</c>/<c>FindLast</c> search on <see cref="BrowserPopulationCursor"/>.</summary>
public sealed record BrowserFindResult(
    bool Succeeded,
    FindResult Result,
    BrowserReaderFailure? Failure);

internal interface IBrowserManagedCursor
{
    void ForceCloseFromSession();

    void ForceFaultFromBrokerLoss(SupervisorFailureRecord failureRecord);
}

/// <summary>
/// Read-only browser cursor session (<c>W-04/browser-reader-cursor</c>, II-16 §24, II-14 §§4–12):
/// binds the shared <see cref="TableCursor"/> and <see cref="PopulationCursor"/> (<c>W-04/cursor-algorithms</c>)
/// over <see cref="BrowserReadCacheSession"/> (<c>W-03/browser-read-cache</c>) and a validated
/// <see cref="BrowserReaderDomainOptions"/> (<c>W-02/portable-domain</c>).
/// Enforces <see cref="BrowserMemoryBudget"/> reservations, <see cref="VersionedLinearMemoryBuffer"/> view guards,
/// 64-bit <c>0x1_0000_0000</c> offset rejection, <see cref="BrowserCloseCoordinator"/> lifecycle drain, and
/// <see cref="BrowserStorageCrossingCounters"/> visibility.
/// </summary>
public sealed class BrowserCursorSession : IDisposable
{
    private static long s_nextReloadSourceId;
    private readonly Lock _gate = new();
    private readonly HashSet<IBrowserManagedCursor> _openCursors = [];
    private SupervisorFailureRecord? _brokerLossFailure;
    private int _closed;

    private BrowserCursorSession(
        BrowserReadCacheSession cacheSession,
        FormatDescriptor descriptor,
        ulong pageCount,
        BrowserReaderDomainOptions domainOptions)
    {
        CacheSession = cacheSession;
        Descriptor = descriptor;
        PageCount = pageCount;
        DomainOptions = domainOptions;
    }

    public BrowserReadCacheSession CacheSession { get; }

    public FormatDescriptor Descriptor { get; }

    public ulong PageCount { get; }

    public ulong FileIncarnation => CacheSession.File.Incarnation;

    public BrowserReaderDomainOptions DomainOptions { get; }

    public BrowserMemoryBudget? MemoryBudget => CacheSession.MemoryBudget;

    public VersionedLinearMemoryBuffer? LinearMemory => CacheSession.LinearMemory;

    public BrowserStorageCrossingCounters Crossings => CacheSession.Crossings;

    public BrowserVerificationOrigin VerificationOrigin => CacheSession.VerificationOrigin;

    /// <summary>Honest runtime provenance marker: false for constructed-model and controlled-backend tests (R-WASM-1).</summary>
    public bool IsObservedBrowserRuntime => CacheSession.IsObservedBrowserRuntime;

    public bool IsClosed => Volatile.Read(ref _closed) != 0 || CacheSession.IsClosed;

    /// <summary>True when this reader cursor session transitioned to faulted state due to broker/cohort loss (<c>WASM-BROKER-LOSS</c>).</summary>
    public bool IsFaulted => Volatile.Read(ref _brokerLossFailure) is not null;

    /// <summary>Supervisor failure record captured when broker loss terminated this session, if any.</summary>
    public SupervisorFailureRecord? BrokerLossFailure => Volatile.Read(ref _brokerLossFailure);

    public int ActiveCursorCount
    {
        get
        {
            lock (_gate)
            {
                return _openCursors.Count;
            }
        }
    }

    /// <summary>
    /// Validate W-02/portable-domain options, file extent / page-count bounds, and live browser session state before
    /// constructing a <see cref="BrowserCursorSession"/>.
    /// </summary>
    public static BrowserCursorSessionCreateResult TryCreate(
        BrowserReadCacheSession cacheSession,
        FormatDescriptor descriptor,
        ulong pageCount,
        BrowserReaderDomainOptions? domainOptions = null)
    {
        ArgumentNullException.ThrowIfNull(cacheSession);
        ArgumentNullException.ThrowIfNull(descriptor);

        if (BrowserReaderFailureClassifier.CheckSessionActive(cacheSession, localClosed: false) is { } stateFailure)
        {
            return new BrowserCursorSessionCreateResult(false, null, stateFailure);
        }

        if (cacheSession.Cache.PageSize != descriptor.PageSize)
        {
            return new BrowserCursorSessionCreateResult(
                false,
                null,
                new BrowserReaderFailure(
                    BrowserReaderFailureKind.FormatMalformed,
                    "BrowserCursorSession.PageSizeMismatch",
                    $"BrowserReadCacheSession page size ({cacheSession.Cache.PageSize}) does not match FormatDescriptor.PageSize ({descriptor.PageSize})."));
        }

        BrowserReaderDomainOptions effectiveDomain = domainOptions ?? BrowserReaderDomainOptions.ForSession(cacheSession);
        BrowserReaderDomainValidationResult domainCheck = BrowserReaderDomainValidator.Validate(cacheSession, effectiveDomain);
        if (!domainCheck.IsValid)
        {
            return new BrowserCursorSessionCreateResult(false, null, domainCheck.Failure);
        }

        if (pageCount == 0)
        {
            return new BrowserCursorSessionCreateResult(
                false,
                null,
                new BrowserReaderFailure(
                    BrowserReaderFailureKind.OffsetOutOfRange,
                    "BrowserRange.EmptyDatabaseExtent",
                    "Browser cursor session requires at least one complete page (page 0)."));
        }

        BrowserRangeValidation extentCheck = BrowserFileOffsetValidation.ValidatePageRange(
            pageCount - 1,
            checked((uint)descriptor.PageSize),
            maximumPageNumber: 0xFF_FFFFUL,
            maximumFileExtent: effectiveDomain.MaximumFileExtent);
        if (!extentCheck.IsValid)
        {
            return new BrowserCursorSessionCreateResult(
                false,
                null,
                new BrowserReaderFailure(
                    BrowserReaderFailureKind.OffsetOutOfRange,
                    extentCheck.RefusalReason ?? "BrowserRange.ExceedsFormatExtentLimit",
                    extentCheck.Detail));
        }

        return new BrowserCursorSessionCreateResult(
            true,
            new BrowserCursorSession(cacheSession, descriptor, pageCount, effectiveDomain),
            null);
    }

    /// <summary>Validate an arbitrary 64-bit file offset and length against the format extent limit (rejects <c>0x1_0000_0000</c>; T-PLAT-15).</summary>
    public BrowserRangeValidation ValidateFileOffset(ulong offset, ulong length) =>
        BrowserReceiptTranslator.ValidateRange(offset, length, DomainOptions.MaximumFileExtent);

    /// <summary>Validate a page number against both the format extent ceiling (rejecting <c>&gt;= 4 GiB</c>) and this database's observed extent (T-PLAT-15).</summary>
    public BrowserRangeValidation ValidatePageNumber(ulong pageNumber)
    {
        ulong observedExtent = checked(PageCount * (ulong)Descriptor.PageSize);
        return BrowserFileOffsetValidation.ValidatePageRange(
            pageNumber,
            checked((uint)Descriptor.PageSize),
            maximumPageNumber: 0xFF_FFFFUL,
            maximumFileExtent: DomainOptions.MaximumFileExtent,
            observedFileExtent: observedExtent);
    }

    /// <summary>
    /// Read one page into a wasm32 <see cref="VersionedLinearMemoryBuffer"/> with checked 64-bit offset validation
    /// (rejecting <c>0x1_0000_0000</c>), checked 32-bit pointer+length validation, and stale-view reacquisition across
    /// linear-memory growth (II-14 §10, T-PLAT-15).
    /// </summary>
    public bool TryReadPageIntoLinearMemory(
        ulong pageNumber,
        uint wasmPointer,
        out ulong memoryGeneration,
        out bool reacquiredAfterGrowth,
        out BrowserReaderFailure? failure,
        Action? onAfterBrokerTransferBeforeReacquire = null,
        CancellationToken cancellation = default)
    {
        memoryGeneration = LinearMemory?.MemoryGeneration ?? 0;
        reacquiredAfterGrowth = false;

        if (CheckActive() is { } activeFailure)
        {
            failure = activeFailure;
            return false;
        }

        if (LinearMemory is not { } linear)
        {
            failure = new BrowserReaderFailure(
                BrowserReaderFailureKind.LinearMemoryViewInvalid,
                "WasmMemory.NoLinearMemoryAttached",
                "BrowserReadCacheSession has no VersionedLinearMemoryBuffer attached for linear-memory transfers.");
            return false;
        }

        BrowserRangeValidation pageRange = ValidatePageNumber(pageNumber);
        if (!pageRange.IsValid)
        {
            failure = new BrowserReaderFailure(
                BrowserReaderFailureKind.OffsetOutOfRange,
                pageRange.RefusalReason ?? "BrowserRange.ExceedsFormatExtentLimit",
                pageRange.Detail);
            return false;
        }

        uint pageSize = checked((uint)Descriptor.PageSize);
        LinearMemoryTransferOutcome outcome = CacheSession.File.Session.Route == BrowserRouteKind.BrokerOwnedHandle
            ? linear.ExecuteBrokerReadIntoLinearMemory(
                CacheSession.File,
                pageRange.Range.Start,
                wasmPointer,
                pageSize,
                DomainOptions.MaximumFileExtent,
                onAfterBrokerTransferBeforeReacquire,
                cancellation)
            : linear.ExecuteDirectReadIntoLinearMemory(
                CacheSession.File,
                pageRange.Range.Start,
                wasmPointer,
                pageSize,
                DomainOptions.MaximumFileExtent,
                cancellation);

        memoryGeneration = outcome.MemoryGenerationAtCopy;
        reacquiredAfterGrowth = outcome.ReacquiredAfterGrowth;
        if (!outcome.Succeeded)
        {
            BrowserReaderFailureKind kind;
            if (outcome.RefusalReason is { } code && code.StartsWith("BrowserRange.", StringComparison.Ordinal))
            {
                kind = BrowserReaderFailureKind.OffsetOutOfRange;
            }
            else if (outcome.RefusalReason is { } memCode && memCode.StartsWith("WasmMemory.", StringComparison.Ordinal))
            {
                kind = BrowserReaderFailureKind.LinearMemoryViewInvalid;
            }
            else if (outcome.RefusalReason is { } readCode && readCode.StartsWith("BrowserRead.", StringComparison.Ordinal))
            {
                kind = CacheSession.File.Session.IsClosed || CacheSession.File.Session.IsClosing
                    ? BrowserReaderFailureKind.SessionClosed
                    : (CacheSession.File.Session.IsRevoked || CacheSession.File.Session.Lease is { IsHeld: false }
                        ? BrowserReaderFailureKind.SessionRevoked
                        : (outcome.Receipt?.Status == TransferStatus.Cancelled
                            ? BrowserReaderFailureKind.Cancelled
                            : BrowserReaderFailureKind.FormatMalformed));
            }
            else
            {
                kind = BrowserReaderFailureKind.LinearMemoryViewInvalid;
            }

            failure = new BrowserReaderFailure(
                kind,
                outcome.RefusalReason ?? "WasmMemory.TransferFailed",
                outcome.Detail);
            return false;
        }

        failure = null;
        return true;
    }

    /// <summary>Open a browser-bound <see cref="BrowserTableCursor"/> wrapping the shared <see cref="TableCursor"/>.</summary>
    public BrowserTableCursorOpenResult TryOpenTableCursor(TableDefinition table, ulong tableIncarnation = 1)
    {
        ArgumentNullException.ThrowIfNull(table);

        if (CheckActive() is { } activeFailure)
        {
            return new BrowserTableCursorOpenResult(false, null, activeFailure);
        }

        if (!TryReserveCursorState($"BrowserTableCursor({table.FirstPage})", out BrowserMemoryReservation? stateReservation, out BrowserReaderFailure? budgetFailure))
        {
            return new BrowserTableCursorOpenResult(false, null, budgetFailure);
        }

        long failedBefore = Crossings.FailedCalls;
        TableCursor? inner = null;
        ulong reloadSourceId = 0;
        bool registeredReload = false;
        try
        {
            inner = TableCursor.Open(CacheSession.Cache, Descriptor, table, PageCount, tableIncarnation, out TraversalFailure? openFailure);
            if (inner is null)
            {
                stateReservation?.Dispose();
                BrowserReaderFailure classified = BrowserReaderFailureClassifier.FromStorageFailureIfNew(
                    CacheSession,
                    failedBefore,
                    BrowserReaderFailureKind.FormatMalformed,
                    "BrowserTableCursor.OpenFailed",
                    openFailure?.Predicate ?? $"Failed to open table cursor for TableDef page {table.FirstPage}.");
                return new BrowserTableCursorOpenResult(false, null, classified);
            }

            if (!TryRegisterReloadSource(out reloadSourceId, out BrowserReaderFailure? registerFailure))
            {
                inner.Dispose();
                stateReservation?.Dispose();
                return new BrowserTableCursorOpenResult(false, null, registerFailure);
            }
            registeredReload = true;

            BrowserTableCursor cursor = new(this, inner, reloadSourceId, stateReservation);
            if (!TryTrackCursor(cursor))
            {
                ((IBrowserManagedCursor)cursor).ForceCloseFromSession();
                return new BrowserTableCursorOpenResult(false, null, CreateBrokerLossFailure() ?? ClosedSessionFailure());
            }
            return new BrowserTableCursorOpenResult(true, cursor, null);
        }
        catch
        {
            if (registeredReload)
            {
                CacheSession.File.Session.ReleaseReloadSource(reloadSourceId);
            }
            inner?.Dispose();
            stateReservation?.Dispose();
            throw;
        }
    }

    /// <summary>Open a browser-bound <see cref="BrowserPopulationCursor"/> wrapping the shared <see cref="PopulationCursor"/>.</summary>
    public BrowserPopulationCursorOpenResult TryOpenPopulationCursor(
        TableDefinition table,
        BrowserPopulationCursorMode mode = BrowserPopulationCursorMode.Dynaset,
        uint? bookmarkBase = KeysetBookmark.FirstBase,
        IComparer<string>? databaseOrder = null)
    {
        ArgumentNullException.ThrowIfNull(table);

        if (CheckActive() is { } activeFailure)
        {
            return new BrowserPopulationCursorOpenResult(false, null, activeFailure);
        }

        if (!TryReserveCursorState($"BrowserPopulationCursor({table.FirstPage},{mode})", out BrowserMemoryReservation? stateReservation, out BrowserReaderFailure? budgetFailure))
        {
            return new BrowserPopulationCursorOpenResult(false, null, budgetFailure);
        }

        long failedBefore = Crossings.FailedCalls;
        PopulationCursor? inner = null;
        ulong reloadSourceId = 0;
        bool registeredReload = false;
        try
        {
            bool forwardOnly = mode == BrowserPopulationCursorMode.ForwardOnly;
            bool snapshot = mode == BrowserPopulationCursorMode.Snapshot;
            inner = PopulationCursor.Open(
                CacheSession.Cache,
                Descriptor,
                table,
                PageCount,
                forwardOnly: forwardOnly,
                out TraversalFailure? openFailure,
                bookmarkBase: bookmarkBase,
                snapshot: snapshot,
                appendOnly: false,
                databaseOrder: databaseOrder);
            if (inner is null)
            {
                stateReservation?.Dispose();
                BrowserReaderFailureKind fallbackKind = openFailure?.Predicate.StartsWith("NotModelled.", StringComparison.Ordinal) == true
                    ? BrowserReaderFailureKind.NotModelled
                    : BrowserReaderFailureKind.FormatMalformed;
                BrowserReaderFailure classified = BrowserReaderFailureClassifier.FromStorageFailureIfNew(
                    CacheSession,
                    failedBefore,
                    fallbackKind,
                    fallbackKind == BrowserReaderFailureKind.NotModelled ? "NotModelled.DynasetOrder" : "BrowserPopulationCursor.OpenFailed",
                    openFailure?.Predicate ?? $"Failed to open {mode} cursor for TableDef page {table.FirstPage}.");
                return new BrowserPopulationCursorOpenResult(false, null, classified);
            }

            if (!TryRegisterReloadSource(out reloadSourceId, out BrowserReaderFailure? registerFailure))
            {
                inner.Dispose();
                stateReservation?.Dispose();
                return new BrowserPopulationCursorOpenResult(false, null, registerFailure);
            }
            registeredReload = true;

            BrowserPopulationCursor cursor = new(this, inner, mode, reloadSourceId, stateReservation);
            if (!TryTrackCursor(cursor))
            {
                ((IBrowserManagedCursor)cursor).ForceCloseFromSession();
                return new BrowserPopulationCursorOpenResult(false, null, CreateBrokerLossFailure() ?? ClosedSessionFailure());
            }
            return new BrowserPopulationCursorOpenResult(true, cursor, null);
        }
        catch
        {
            if (registeredReload)
            {
                CacheSession.File.Session.ReleaseReloadSource(reloadSourceId);
            }
            inner?.Dispose();
            stateReservation?.Dispose();
            throw;
        }
    }

    /// <summary>Snapshot page-boundary crossings, warm hits, mailbox copy bytes, queue occupancy, and peak memory (II-14 §12).</summary>
    public BrowserStorageCrossingSnapshot SnapshotMetrics() => CacheSession.SnapshotMetrics();

    /// <summary>
    /// Register a <see cref="ReadView"/> (<c>VIEW-ADMIT</c>, <c>T-LOCK-19..24/66</c>) over this session's
    /// <see cref="BrowserReadCacheSession"/>, refusing registration if this cursor session is closed or faulted.
    /// </summary>
    public ViewResult RegisterView(PublicationAttempt? within = null, CancellationToken cancellation = default)
    {
        if (CreateBrokerLossFailure() is { } brokerLoss)
        {
            return new ViewResult(null, ViewFailureKind.SessionClosed, $"{brokerLoss.Code}: {brokerLoss.Detail}");
        }
        if (Volatile.Read(ref _closed) != 0)
        {
            return new ViewResult(null, ViewFailureKind.SessionClosed, "BrowserCursorSession is closed; cannot register ReadView.");
        }
        return CacheSession.RegisterView(within, cancellation);
    }

    /// <summary>
    /// Deterministically fault and terminate this cursor session and every open cursor on broker/worker loss
    /// (<c>W-10/browser-readers-only</c>, <c>WASM-BROKER-LOSS</c>, <c>II-14 §8</c>): closes open cursors, releases
    /// reload sources and memory reservations, closes cache admission, and ensures subsequent reads refuse cleanly by name.
    /// </summary>
    public void FaultFromBrokerLoss(SupervisorFailureRecord failureRecord)
    {
        ArgumentNullException.ThrowIfNull(failureRecord);
        Interlocked.CompareExchange(ref _brokerLossFailure, failureRecord, null);
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            FaultAllCursors(failureRecord);
        }
        CacheSession.Close();
    }

    /// <summary>
    /// Controlled session close through <see cref="BrowserCloseCoordinator"/> (II-14 §8, WASM-CLOSE):
    /// honors ancestor/self-wait refusal, drains open cursors (when <paramref name="drainOpenCursors"/> is true),
    /// refuses lease release while reload sources remain active, and closes cache admission.
    /// </summary>
    public BrowserCloseObservation Close(
        bool drainOpenCursors = true,
        string? currentCallbackOwner = null,
        IReadOnlySet<string>? suspendedAncestorOwners = null,
        Func<BrowserPrimitiveResult>? closeBackendHandle = null,
        Action? releaseLease = null,
        bool uiReplyDiscarded = false)
    {
        BrowserCloseObservation obs = BrowserCloseCoordinator.ExecuteControlledClose(
            CacheSession.File.Session,
            currentCallbackOwner: currentCallbackOwner,
            suspendedAncestorOwners: suspendedAncestorOwners,
            drainAcceptedRequests: drainOpenCursors ? CloseAllCursors : null,
            closeBackendHandle: closeBackendHandle,
            releaseLease: releaseLease,
            uiReplyDiscarded: uiReplyDiscarded);

        if (obs.Succeeded)
        {
            MarkClosed();
            CacheSession.Close();
        }

        return obs;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            CloseAllCursors();
        }
    }

    internal BrowserReaderFailure? CheckActive() =>
        CreateBrokerLossFailure() ??
        BrowserReaderFailureClassifier.CheckSessionActive(CacheSession, Volatile.Read(ref _closed) != 0);

    /// <summary>Returns a named broker-loss <see cref="BrowserReaderFailure"/> when this session was faulted by broker loss, otherwise null.</summary>
    public BrowserReaderFailure? CreateBrokerLossFailure() =>
        CreateBrokerLossFailure(Volatile.Read(ref _brokerLossFailure));

    internal static BrowserReaderFailure? CreateBrokerLossFailure(SupervisorFailureRecord? record)
    {
        if (record is null)
        {
            return null;
        }
        bool returnError = record.SelectedExit == BrowserFailureExitKind.ReturnError;
        return new BrowserReaderFailure(
            BrowserReaderFailureKind.SessionRevoked,
            returnError ? "BrowserRead.BrokerLossReturnError" : "BrowserRead.BrokerCohortAbandoned",
            record.Detail,
            StorageFailure: returnError
                ? BrowserLoadFailureKind.BrokerLossReturnError
                : BrowserLoadFailureKind.BrokerCohortAbandoned);
    }

    internal bool TryReserveCursorState(string ownerLabel, out BrowserMemoryReservation? reservation, out BrowserReaderFailure? failure)
    {
        reservation = null;
        failure = null;
        if (MemoryBudget is null || DomainOptions.CursorStateReservationBytes == 0)
        {
            return true;
        }

        BrowserMemoryReservationResult res = MemoryBudget.TryReserveLinear(
            BrowserLinearMemoryCategory.QueryState,
            DomainOptions.CursorStateReservationBytes,
            ownerLabel);
        if (!res.Admitted)
        {
            failure = new BrowserReaderFailure(
                BrowserReaderFailureKind.MemoryBudgetExhausted,
                res.RefusalReason ?? "BrowserMemory.LinearBudgetExhausted",
                res.Detail);
            return false;
        }

        reservation = res.Reservation;
        return true;
    }

    internal bool TryRegisterReloadSource(out ulong reloadSourceId, out BrowserReaderFailure? failure)
    {
        reloadSourceId = (ulong)Interlocked.Increment(ref s_nextReloadSourceId);
        try
        {
            CacheSession.File.Session.RegisterReloadSource(reloadSourceId);
            failure = null;
            return true;
        }
        catch (InvalidOperationException ex)
        {
            reloadSourceId = 0;
            bool revoked = CacheSession.File.Session.IsRevoked;
            failure = new BrowserReaderFailure(
                revoked ? BrowserReaderFailureKind.SessionRevoked : BrowserReaderFailureKind.SessionClosed,
                revoked ? "BrowserReader.SessionRevoked" : "BrowserReader.SessionClosed",
                ex.Message);
            return false;
        }
    }

    internal void ReleaseReloadSource(ulong reloadSourceId)
    {
        if (reloadSourceId != 0)
        {
            CacheSession.File.Session.ReleaseReloadSource(reloadSourceId);
        }
    }

    internal bool TryTrackCursor(IBrowserManagedCursor cursor)
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _closed) != 0 || CacheSession.IsClosed)
            {
                return false;
            }
            _openCursors.Add(cursor);
            return true;
        }
    }

    private static BrowserReaderFailure ClosedSessionFailure() =>
        new(BrowserReaderFailureKind.SessionClosed, "BrowserReader.SessionClosed", "Browser cursor session closed concurrently while opening cursor.");

    internal void UntrackCursor(IBrowserManagedCursor cursor)
    {
        lock (_gate)
        {
            _openCursors.Remove(cursor);
        }
    }

    /// <summary>Close and release every open cursor owned by this session (used during controlled Close drain).</summary>
    internal void CloseAllCursors()
    {
        IBrowserManagedCursor[] snapshot;
        lock (_gate)
        {
            snapshot = [.. _openCursors];
            _openCursors.Clear();
        }

        foreach (IBrowserManagedCursor cursor in snapshot)
        {
            cursor.ForceCloseFromSession();
        }
    }

    private void FaultAllCursors(SupervisorFailureRecord failureRecord)
    {
        IBrowserManagedCursor[] snapshot;
        lock (_gate)
        {
            snapshot = [.. _openCursors];
            _openCursors.Clear();
        }

        foreach (IBrowserManagedCursor cursor in snapshot)
        {
            cursor.ForceFaultFromBrokerLoss(failureRecord);
        }
    }

    internal void MarkClosed()
    {
        Interlocked.Exchange(ref _closed, 1);
    }

    internal BrowserTableCursorOpenResult WrapClonedTableCursor(TableCursor clonedInner, string ownerLabel)
    {
        if (CheckActive() is { } activeFailure)
        {
            clonedInner.Dispose();
            return new BrowserTableCursorOpenResult(false, null, activeFailure);
        }

        if (!TryReserveCursorState(ownerLabel, out BrowserMemoryReservation? stateReservation, out BrowserReaderFailure? budgetFailure))
        {
            clonedInner.Dispose();
            return new BrowserTableCursorOpenResult(false, null, budgetFailure);
        }

        if (!TryRegisterReloadSource(out ulong reloadSourceId, out BrowserReaderFailure? registerFailure))
        {
            clonedInner.Dispose();
            stateReservation?.Dispose();
            return new BrowserTableCursorOpenResult(false, null, registerFailure);
        }

        BrowserTableCursor cursor = new(this, clonedInner, reloadSourceId, stateReservation);
        if (!TryTrackCursor(cursor))
        {
            ((IBrowserManagedCursor)cursor).ForceCloseFromSession();
            return new BrowserTableCursorOpenResult(false, null, CreateBrokerLossFailure() ?? ClosedSessionFailure());
        }
        return new BrowserTableCursorOpenResult(true, cursor, null);
    }

    internal BrowserPopulationCursorOpenResult WrapClonedPopulationCursor(
        PopulationCursor clonedInner,
        BrowserPopulationCursorMode mode,
        string ownerLabel)
    {
        if (CheckActive() is { } activeFailure)
        {
            clonedInner.Dispose();
            return new BrowserPopulationCursorOpenResult(false, null, activeFailure);
        }

        if (!TryReserveCursorState(ownerLabel, out BrowserMemoryReservation? stateReservation, out BrowserReaderFailure? budgetFailure))
        {
            clonedInner.Dispose();
            return new BrowserPopulationCursorOpenResult(false, null, budgetFailure);
        }

        if (!TryRegisterReloadSource(out ulong reloadSourceId, out BrowserReaderFailure? registerFailure))
        {
            clonedInner.Dispose();
            stateReservation?.Dispose();
            return new BrowserPopulationCursorOpenResult(false, null, registerFailure);
        }

        BrowserPopulationCursor cursor = new(this, clonedInner, mode, reloadSourceId, stateReservation);
        if (!TryTrackCursor(cursor))
        {
            ((IBrowserManagedCursor)cursor).ForceCloseFromSession();
            return new BrowserPopulationCursorOpenResult(false, null, CreateBrokerLossFailure() ?? ClosedSessionFailure());
        }
        return new BrowserPopulationCursorOpenResult(true, cursor, null);
    }
}
