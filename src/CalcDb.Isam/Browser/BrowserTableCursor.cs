using CalcDb.Format;
using CalcDb.Storage;
using CalcDb.Storage.Browser;

namespace CalcDb.Isam.Browser;

/// <summary>
/// Browser table-type and index reader cursor (<c>W-04/browser-reader-cursor</c>, II-16 §24, II-07 §§2–4, II-14 §§10–12):
/// wraps the shared <see cref="TableCursor"/> directly over <see cref="BrowserReadCacheSession"/> with zero duplicated
/// row/index/LVAL decoders, enforcing <see cref="BrowserMemoryBudget"/> reservations, <see cref="VersionedLinearMemoryBuffer"/>
/// view checks, and <see cref="BrowserCloseCoordinator"/> lifecycle drain.
/// </summary>
public sealed class BrowserTableCursor : IDisposable, IBrowserManagedCursor
{
    private readonly BrowserCursorSession _session;
    private readonly TableCursor _inner;
    private readonly ulong _reloadSourceId;
    private readonly BrowserMemoryReservation? _stateReservation;
    private BrowserMemoryReservation? _indexScratchReservation;
    private SupervisorFailureRecord? _brokerLossFailure;
    private int _closed;

    internal BrowserTableCursor(
        BrowserCursorSession session,
        TableCursor inner,
        ulong reloadSourceId,
        BrowserMemoryReservation? stateReservation)
    {
        _session = session;
        _inner = inner;
        _reloadSourceId = reloadSourceId;
        _stateReservation = stateReservation;
    }

    public TableDefinition Table => _inner.Table;

    public ulong FileIncarnation => _inner.FileIncarnation;

    public ulong TableIncarnation => _inner.TableIncarnation;

    public LogicalIndex? Index => _inner.Index;

    public bool Bof => _inner.Bof;

    public bool Eof => _inner.Eof;

    public bool NoMatch => _inner.NoMatch;

    public PositionTag PositionTag => _inner.PositionTag;

    public long RecordCount => _inner.RecordCount;

    public RowId? CurrentRow => _inner.CurrentRow;

    public RowToken? Current => _inner.Current;

    public bool IsClosed => Volatile.Read(ref _closed) != 0 || _session.IsClosed;

    public bool IsFaulted => Volatile.Read(ref _brokerLossFailure) is not null || _session.IsFaulted;

    public SupervisorFailureRecord? BrokerLossFailure => Volatile.Read(ref _brokerLossFailure) ?? _session.BrokerLossFailure;

    public BrowserVerificationOrigin VerificationOrigin => _session.VerificationOrigin;

    public bool IsObservedBrowserRuntime => _session.IsObservedBrowserRuntime;

    public BrowserMoveResult MoveFirst() => ExecuteMove(static c => c.MoveFirst());

    public BrowserMoveResult MoveLast() => ExecuteMove(static c => c.MoveLast());

    public BrowserMoveResult MoveNext() => ExecuteMove(static c => c.MoveNext());

    public BrowserMoveResult MovePrevious() => ExecuteMove(static c => c.MovePrevious());

    public BrowserMoveResult Move(long rows) => ExecuteMove(c => c.Move(rows));

    public BrowserIndexResult SetIndex(string? name)
    {
        if (CheckOpen() is { } closed)
        {
            return new BrowserIndexResult(false, IndexRefusal.Storage, closed);
        }

        BrowserMemoryReservation? nextScratch = null;
        bool needsScratch = !string.IsNullOrEmpty(name) &&
                            Volatile.Read(ref _indexScratchReservation) is null &&
                            _session.MemoryBudget is not null &&
                            _session.DomainOptions.IndexScratchReservationBytes > 0;
        if (needsScratch)
        {
            BrowserMemoryReservationResult res = _session.MemoryBudget!.TryReserveLinear(
                BrowserLinearMemoryCategory.QueryState,
                _session.DomainOptions.IndexScratchReservationBytes,
                $"BrowserTableCursor.IndexScratch({Table.FirstPage},{name})");
            if (!res.Admitted)
            {
                return new BrowserIndexResult(
                    false,
                    IndexRefusal.Storage,
                    new BrowserReaderFailure(
                        BrowserReaderFailureKind.MemoryBudgetExhausted,
                        res.RefusalReason ?? "BrowserMemory.LinearBudgetExhausted",
                        res.Detail));
            }
            nextScratch = res.Reservation;
        }

        long failedBefore = _session.Crossings.FailedCalls;
        long cancelledBefore = _session.Crossings.CancelledCalls;
        TraversalFailure? failureBefore = _inner.LastTraversalFailure;
        IndexRefusal refusal;
        try
        {
            refusal = _inner.SetIndex(name);
        }
        catch
        {
            nextScratch?.Dispose();
            throw;
        }

        if (refusal != IndexRefusal.None)
        {
            nextScratch?.Dispose();
            TraversalFailure? currentFailure = _inner.LastTraversalFailure;
            string? detail = refusal == IndexRefusal.Storage && currentFailure is not null && !ReferenceEquals(currentFailure, failureBefore)
                ? currentFailure.Predicate
                : $"SetIndex('{name}') refused: {refusal}.";
            return new BrowserIndexResult(
                false,
                refusal,
                BrowserReaderFailureClassifier.FromIndexRefusal(
                    _session.CacheSession,
                    failedBefore,
                    refusal,
                    detail,
                    cancelledBefore));
        }

        if (string.IsNullOrEmpty(name))
        {
            Interlocked.Exchange(ref _indexScratchReservation, null)?.Dispose();
        }
        else if (nextScratch is not null)
        {
            BrowserMemoryReservation? previous = Interlocked.Exchange(ref _indexScratchReservation, nextScratch);
            previous?.Dispose();
            if (Volatile.Read(ref _closed) != 0)
            {
                Interlocked.Exchange(ref _indexScratchReservation, null)?.Dispose();
            }
        }

        return new BrowserIndexResult(true, IndexRefusal.None, null);
    }

    public BrowserSeekResult Seek(SeekOperator op, ReadOnlySpan<SeekKey> keys)
    {
        if (CheckOpen() is { } closed)
        {
            return new BrowserSeekResult(false, false, IndexRefusal.Storage, closed);
        }

        long failedBefore = _session.Crossings.FailedCalls;
        long cancelledBefore = _session.Crossings.CancelledCalls;
        TraversalFailure? failureBefore = _inner.LastTraversalFailure;
        IndexRefusal refusal = _inner.Seek(op, keys, out bool found);
        if (refusal != IndexRefusal.None)
        {
            TraversalFailure? currentFailure = _inner.LastTraversalFailure;
            string? detail = refusal == IndexRefusal.Storage && currentFailure is not null && !ReferenceEquals(currentFailure, failureBefore)
                ? currentFailure.Predicate
                : $"Seek({op}) refused: {refusal}.";
            return new BrowserSeekResult(
                false,
                false,
                refusal,
                BrowserReaderFailureClassifier.FromIndexRefusal(
                    _session.CacheSession,
                    failedBefore,
                    refusal,
                    detail,
                    cancelledBefore));
        }

        return new BrowserSeekResult(true, found, IndexRefusal.None, null);
    }

    public BrowserBookmarkResult GetBookmark()
    {
        if (CheckOpen() is { } closed)
        {
            return new BrowserBookmarkResult(false, null, closed);
        }

        long failedBefore = _session.Crossings.FailedCalls;
        byte[]? bookmark = _inner.GetBookmark(out CursorFailure? failure);
        if (failure is { } cf)
        {
            return new BrowserBookmarkResult(
                false,
                null,
                BrowserReaderFailureClassifier.FromCursorFailure(_session.CacheSession, failedBefore, cf, null));
        }

        return new BrowserBookmarkResult(true, bookmark, null);
    }

    public BrowserOperationOutcome SetBookmark(ReadOnlySpan<byte> bookmark)
    {
        if (CheckOpen() is { } closed)
        {
            return BrowserOperationOutcome.Fail(closed);
        }

        long failedBefore = _session.Crossings.FailedCalls;
        CursorFailure? failure = _inner.SetBookmark(bookmark);
        return failure is { } cf
            ? BrowserOperationOutcome.Fail(BrowserReaderFailureClassifier.FromCursorFailure(_session.CacheSession, failedBefore, cf, null))
            : BrowserOperationOutcome.Ok;
    }

    public BrowserPercentResult GetPercentPosition()
    {
        if (CheckOpen() is { } closed)
        {
            return new BrowserPercentResult(false, null, closed);
        }

        long failedBefore = _session.Crossings.FailedCalls;
        float? pct = _inner.PercentPosition(out CursorFailure? failure);
        return failure is { } cf
            ? new BrowserPercentResult(false, null, BrowserReaderFailureClassifier.FromCursorFailure(_session.CacheSession, failedBefore, cf, null))
            : new BrowserPercentResult(true, pct, null);
    }

    public BrowserOperationOutcome SetPercentPosition(float percent)
    {
        if (CheckOpen() is { } closed)
        {
            return BrowserOperationOutcome.Fail(closed);
        }

        long failedBefore = _session.Crossings.FailedCalls;
        CursorFailure? failure = _inner.SetPercentPosition(percent);
        return failure is { } cf
            ? BrowserOperationOutcome.Fail(BrowserReaderFailureClassifier.FromCursorFailure(_session.CacheSession, failedBefore, cf, null))
            : BrowserOperationOutcome.Ok;
    }

    public BrowserFieldReadResult Read(string fieldName)
    {
        if (CheckOpen() is { } closed)
        {
            return new BrowserFieldReadResult(false, default, closed);
        }

        ColumnDescriptor? column = Table.Columns.FirstOrDefault(c => c.Name == fieldName);
        if (column is null)
        {
            return new BrowserFieldReadResult(
                false,
                default,
                new BrowserReaderFailure(
                    BrowserReaderFailureKind.CursorFailure,
                    "BrowserCursor.UnknownField",
                    $"Unknown column '{fieldName}'.",
                    CursorFailure: CursorFailure.UnknownField));
        }

        return Read(column);
    }

    public BrowserFieldReadResult Read(ColumnDescriptor column)
    {
        ArgumentNullException.ThrowIfNull(column);
        if (CheckOpen() is { } closed)
        {
            return new BrowserFieldReadResult(false, default, closed);
        }

        return BrowserFieldReadGuard.ReadField(_session, _inner, Table, _inner.CurrentRow, column);
    }

    public BrowserOwnedValueReadResult ReadOwnedValue(string fieldName)
    {
        if (CheckOpen() is { } closed)
        {
            return new BrowserOwnedValueReadResult(false, null, closed);
        }

        ColumnDescriptor? column = Table.Columns.FirstOrDefault(c => c.Name == fieldName);
        if (column is null)
        {
            return new BrowserOwnedValueReadResult(
                false,
                null,
                new BrowserReaderFailure(
                    BrowserReaderFailureKind.CursorFailure,
                    "BrowserCursor.UnknownField",
                    $"Unknown column '{fieldName}'.",
                    CursorFailure: CursorFailure.UnknownField));
        }

        return ReadOwnedValue(column);
    }

    /// <summary>
    /// Read a field value and retain its <see cref="BrowserLinearMemoryCategory.OwnedValues"/> charge in
    /// <see cref="BrowserMemoryBudget"/> until the returned <see cref="BrowserOwnedValueLease"/> is disposed (II-14 §10, T-PLAT-16).
    /// </summary>
    public BrowserOwnedValueReadResult ReadOwnedValue(ColumnDescriptor column)
    {
        ArgumentNullException.ThrowIfNull(column);
        if (CheckOpen() is { } closed)
        {
            return new BrowserOwnedValueReadResult(false, null, closed);
        }

        return BrowserFieldReadGuard.ReadOwnedValue(_session, _inner, Table, _inner.CurrentRow, column);
    }

    /// <summary>Read a Text or Memo field through the shared zero-copy <see cref="TableCursor.ReadText"/> path with browser guards.</summary>
    public bool TryReadText(ColumnDescriptor column, out string? text, out BrowserReaderFailure? failure)
    {
        ArgumentNullException.ThrowIfNull(column);
        text = null;
        if (CheckOpen() is { } closed)
        {
            failure = closed;
            return false;
        }

        return BrowserFieldReadGuard.TryReadText(_session, _inner, Table, _inner.CurrentRow, column, out text, out failure);
    }

    /// <summary>
    /// Copy a decoded field's payload into <see cref="VersionedLinearMemoryBuffer"/> at <paramref name="wasmPointer"/>,
    /// validating 32-bit <c>pointer + length</c> overflow and reacquiring a fresh linear-memory view after any growth
    /// boundary (II-14 §10, T-PLAT-15).
    /// </summary>
    public bool TryCopyFieldToLinearMemory(
        ColumnDescriptor column,
        uint wasmPointer,
        uint capacity,
        out uint bytesWritten,
        out ulong memoryGeneration,
        out bool reacquiredAfterGrowth,
        out BrowserReaderFailure? failure,
        Action? onBeforeViewReacquire = null)
    {
        ArgumentNullException.ThrowIfNull(column);
        bytesWritten = 0;
        memoryGeneration = _session.LinearMemory?.MemoryGeneration ?? 0;
        reacquiredAfterGrowth = false;

        if (CheckOpen() is { } closed)
        {
            failure = closed;
            return false;
        }

        if (_session.LinearMemory is not { } linear)
        {
            failure = new BrowserReaderFailure(
                BrowserReaderFailureKind.LinearMemoryViewInvalid,
                "WasmMemory.NoLinearMemoryAttached",
                "BrowserReadCacheSession has no VersionedLinearMemoryBuffer attached.");
            return false;
        }

        WasmSpanValidationResult preSpan = linear.ValidateSpan(wasmPointer, capacity);
        if (!preSpan.IsValid)
        {
            failure = new BrowserReaderFailure(
                BrowserReaderFailureKind.LinearMemoryViewInvalid,
                preSpan.RefusalReason ?? "WasmMemory.SpanOutOfBounds",
                preSpan.Detail);
            return false;
        }

        ulong genBeforeRead = linear.MemoryGeneration;
        BrowserFieldReadResult field = Read(column);
        if (!field.Succeeded)
        {
            failure = field.Failure;
            return false;
        }

        onBeforeViewReacquire?.Invoke();

        byte[] payload = BrowserOwnedValueLease.EncodeTransferPayload(field.Value);
        if ((uint)payload.Length > capacity)
        {
            failure = new BrowserReaderFailure(
                BrowserReaderFailureKind.LinearMemoryViewInvalid,
                "WasmMemory.DestinationCapacityTooSmall",
                $"Field '{column.Name}' payload ({payload.Length} bytes) exceeds destination capacity {capacity}.");
            return false;
        }

        if (!linear.TryAcquireView(wasmPointer, (uint)payload.Length, out LinearMemoryViewGuard? view, out string? viewRefusal))
        {
            failure = new BrowserReaderFailure(
                BrowserReaderFailureKind.LinearMemoryViewInvalid,
                viewRefusal ?? "WasmMemory.SpanOutOfBounds",
                $"Unable to acquire fresh linear-memory view at 0x{wasmPointer:X8} len {payload.Length}.");
            return false;
        }

        using (view)
        {
            if (!view.TryGetSpan(out Span<byte> dest, out string? spanRefusal))
            {
                failure = new BrowserReaderFailure(
                    BrowserReaderFailureKind.LinearMemoryViewInvalid,
                    spanRefusal ?? "WasmMemory.StaleDetachedView",
                    "Linear memory grew before field payload could be copied into view.");
                return false;
            }

            payload.CopyTo(dest);
            if (view.NeedsReacquisition)
            {
                string detachedCode = view.IsDetached ? "WasmMemory.StaleDetachedView" : "WasmMemory.ViewRequiresReacquisition";
                failure = new BrowserReaderFailure(
                    BrowserReaderFailureKind.LinearMemoryViewInvalid,
                    detachedCode,
                    "Linear memory grew concurrently during field copy; destination view became stale (II-14 §10, T-PLAT-15).");
                return false;
            }
            bytesWritten = (uint)payload.Length;
            memoryGeneration = view.CapturedGeneration;
            reacquiredAfterGrowth = view.CapturedGeneration != genBeforeRead;
            failure = null;
            return true;
        }
    }

    /// <summary>
    /// Attempt to copy a field payload into an already-acquired <see cref="LinearMemoryViewGuard"/>: refuses stale or
    /// detached views after memory growth without touching storage or corrupting memory (II-14 §10, T-PLAT-15).
    /// </summary>
    public bool TryCopyFieldToExistingView(
        ColumnDescriptor column,
        LinearMemoryViewGuard view,
        out uint bytesWritten,
        out BrowserReaderFailure? failure)
    {
        ArgumentNullException.ThrowIfNull(column);
        ArgumentNullException.ThrowIfNull(view);
        bytesWritten = 0;

        if (view.NeedsReacquisition)
        {
            string code = view.IsDisposed
                ? "WasmMemory.ViewDisposed"
                : (view.IsDetached ? "WasmMemory.StaleDetachedView" : "WasmMemory.ViewRequiresReacquisition");
            failure = new BrowserReaderFailure(
                BrowserReaderFailureKind.LinearMemoryViewInvalid,
                code,
                $"Existing LinearMemoryViewGuard(gen={view.CapturedGeneration}) is stale/detached and must be reacquired (II-14 §10, T-PLAT-15).");
            return false;
        }

        if (CheckOpen() is { } closed)
        {
            failure = closed;
            return false;
        }

        BrowserFieldReadResult field = Read(column);
        if (!field.Succeeded)
        {
            failure = field.Failure;
            return false;
        }

        byte[] payload = BrowserOwnedValueLease.EncodeTransferPayload(field.Value);
        if (!view.TryGetSpan(out Span<byte> dest, out string? spanRefusal))
        {
            failure = new BrowserReaderFailure(
                BrowserReaderFailureKind.LinearMemoryViewInvalid,
                spanRefusal ?? "WasmMemory.StaleDetachedView",
                "LinearMemoryViewGuard became invalid before field payload write.");
            return false;
        }

        if (payload.Length > dest.Length)
        {
            failure = new BrowserReaderFailure(
                BrowserReaderFailureKind.LinearMemoryViewInvalid,
                "WasmMemory.DestinationCapacityTooSmall",
                $"Field '{column.Name}' payload ({payload.Length} bytes) exceeds view length {dest.Length}.");
            return false;
        }

        payload.CopyTo(dest);
        if (view.NeedsReacquisition)
        {
            string detachedCode = view.IsDetached ? "WasmMemory.StaleDetachedView" : "WasmMemory.ViewRequiresReacquisition";
            failure = new BrowserReaderFailure(
                BrowserReaderFailureKind.LinearMemoryViewInvalid,
                detachedCode,
                "Linear memory grew concurrently during existing-view field copy; view became stale (II-14 §10, T-PLAT-15).");
            return false;
        }
        bytesWritten = (uint)payload.Length;
        failure = null;
        return true;
    }

    public BrowserTableCursorOpenResult Clone()
    {
        if (CheckOpen() is { } closed)
        {
            return new BrowserTableCursorOpenResult(false, null, closed);
        }

        long failedBefore = _session.Crossings.FailedCalls;
        TableCursor? cloned = _inner.Clone(out TraversalFailure? failure);
        if (cloned is null)
        {
            return new BrowserTableCursorOpenResult(
                false,
                null,
                BrowserReaderFailureClassifier.FromStorageFailureIfNew(
                    _session.CacheSession,
                    failedBefore,
                    BrowserReaderFailureKind.FormatMalformed,
                    "BrowserTableCursor.CloneFailed",
                    failure?.Predicate ?? "Failed to clone table cursor."));
        }

        return _session.WrapClonedTableCursor(cloned, $"BrowserTableCursor.Clone({Table.FirstPage})");
    }

    public void Close() => Dispose();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            _session.UntrackCursor(this);
            ReleaseOwnedResources();
        }
    }

    void IBrowserManagedCursor.ForceCloseFromSession()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            ReleaseOwnedResources();
        }
    }

    void IBrowserManagedCursor.ForceFaultFromBrokerLoss(SupervisorFailureRecord failureRecord)
    {
        Interlocked.CompareExchange(ref _brokerLossFailure, failureRecord, null);
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            ReleaseOwnedResources();
        }
    }

    private void ReleaseOwnedResources()
    {
        _inner.Dispose();
        Interlocked.Exchange(ref _indexScratchReservation, null)?.Dispose();
        _stateReservation?.Dispose();
        _session.ReleaseReloadSource(_reloadSourceId);
    }

    private BrowserReaderFailure? CheckOpen()
    {
        if (BrowserCursorSession.CreateBrokerLossFailure(Volatile.Read(ref _brokerLossFailure)) is { } brokerLoss)
        {
            return brokerLoss;
        }

        if (Volatile.Read(ref _closed) != 0)
        {
            return new BrowserReaderFailure(
                BrowserReaderFailureKind.SessionClosed,
                "BrowserCursor.Closed",
                "Browser table cursor is closed; post-close operations are refused.");
        }

        return _session.CheckActive();
    }

    private BrowserMoveResult ExecuteMove(Func<TableCursor, MoveOutcome> action)
    {
        if (CheckOpen() is { } closed)
        {
            return new BrowserMoveResult(false, MoveOutcome.NotModelled, closed);
        }

        long failedBefore = _session.Crossings.FailedCalls;
        long cancelledBefore = _session.Crossings.CancelledCalls;
        TraversalFailure? failureBefore = _inner.LastTraversalFailure;
        MoveOutcome outcome = action(_inner);
        TraversalFailure? traversalFailure = _inner.LastTraversalFailure;
        bool hasNewTraversalFailure = traversalFailure is not null && !ReferenceEquals(traversalFailure, failureBefore);
        bool hasNewStorageFailure = BrowserReaderFailureClassifier.HasNewStorageFailure(_session.CacheSession, failedBefore, cancelledBefore);
        if (hasNewTraversalFailure || hasNewStorageFailure)
        {
            BrowserReaderFailure failure = BrowserReaderFailureClassifier.FromStorageFailureIfNew(
                _session.CacheSession,
                failedBefore,
                BrowserReaderFailureKind.FormatMalformed,
                "BrowserCursor.TraversalFailed",
                (hasNewTraversalFailure ? traversalFailure?.Predicate : null) ?? "Cursor movement encountered a storage failure.",
                cancelledCallsBefore: cancelledBefore);
            return new BrowserMoveResult(false, outcome, failure);
        }

        return new BrowserMoveResult(true, outcome, null);
    }
}

/// <summary>
/// Browser dynaset/snapshot/forward-only reader cursor (<c>W-04/browser-reader-cursor</c>, II-16 §24, II-07 §§5–11):
/// wraps the shared <see cref="PopulationCursor"/> for <c>AbsolutePosition</c>, <c>PercentPosition</c>,
/// <c>KeysetBookmark</c>, <c>Find</c>, and <c>Clone</c> parity over <see cref="BrowserReadCacheSession"/>.
/// </summary>
public sealed class BrowserPopulationCursor : IDisposable, IBrowserManagedCursor
{
    private readonly BrowserCursorSession _session;
    private readonly PopulationCursor _inner;
    private readonly ulong _reloadSourceId;
    private readonly BrowserMemoryReservation? _stateReservation;
    private SupervisorFailureRecord? _brokerLossFailure;
    private int _closed;

    internal BrowserPopulationCursor(
        BrowserCursorSession session,
        PopulationCursor inner,
        BrowserPopulationCursorMode mode,
        ulong reloadSourceId,
        BrowserMemoryReservation? stateReservation)
    {
        _session = session;
        _inner = inner;
        Mode = mode;
        _reloadSourceId = reloadSourceId;
        _stateReservation = stateReservation;
    }

    public TableDefinition Table => _inner.Table;

    public BrowserPopulationCursorMode Mode { get; }

    public bool Bof => _inner.Bof;

    public bool Eof => _inner.Eof;

    public bool NoMatch => _inner.NoMatch;

    public PositionTag PositionTag => _inner.PositionTag;

    public long RecordCount => _inner.RecordCount;

    public RowId? CurrentRow => _inner.CurrentRow;

    /// <summary>Zero-based current occurrence ordinal (DAO <c>AbsolutePosition</c>), or null without a current row.</summary>
    public int? AbsolutePosition => _inner.Ordinal;

    public uint? BookmarkBase => _inner.BookmarkBase;

    public bool ForwardOnly => _inner.ForwardOnly;

    public bool IsClosed => Volatile.Read(ref _closed) != 0 || _session.IsClosed;

    public bool IsFaulted => Volatile.Read(ref _brokerLossFailure) is not null || _session.IsFaulted;

    public SupervisorFailureRecord? BrokerLossFailure => Volatile.Read(ref _brokerLossFailure) ?? _session.BrokerLossFailure;

    public BrowserVerificationOrigin VerificationOrigin => _session.VerificationOrigin;

    public bool IsObservedBrowserRuntime => _session.IsObservedBrowserRuntime;

    public BrowserMoveResult MoveFirst() => ExecuteMove(static c => c.MoveFirst());

    public BrowserMoveResult MoveLast() => ExecuteMove(static c => c.MoveLast());

    public BrowserMoveResult MoveNext() => ExecuteMove(static c => c.MoveNext());

    public BrowserMoveResult MovePrevious() => ExecuteMove(static c => c.MovePrevious());

    public BrowserMoveResult Move(long rows) => ExecuteMove(c => c.Move(rows));

    public BrowserBookmarkResult GetBookmark()
    {
        if (CheckOpen() is { } closed)
        {
            return new BrowserBookmarkResult(false, null, closed);
        }

        long failedBefore = _session.Crossings.FailedCalls;
        byte[]? bookmark = _inner.GetBookmark(out CursorFailure? failure);
        return failure is { } cf
            ? new BrowserBookmarkResult(false, null, BrowserReaderFailureClassifier.FromCursorFailure(_session.CacheSession, failedBefore, cf, null))
            : new BrowserBookmarkResult(true, bookmark, null);
    }

    public BrowserOperationOutcome SetBookmark(ReadOnlySpan<byte> bookmark)
    {
        if (CheckOpen() is { } closed)
        {
            return BrowserOperationOutcome.Fail(closed);
        }

        long failedBefore = _session.Crossings.FailedCalls;
        CursorFailure? failure = _inner.SetBookmark(bookmark);
        return failure is { } cf
            ? BrowserOperationOutcome.Fail(BrowserReaderFailureClassifier.FromCursorFailure(_session.CacheSession, failedBefore, cf, null))
            : BrowserOperationOutcome.Ok;
    }

    public BrowserOperationOutcome SetAbsolutePosition(int target)
    {
        if (CheckOpen() is { } closed)
        {
            return BrowserOperationOutcome.Fail(closed);
        }

        long failedBefore = _session.Crossings.FailedCalls;
        CursorFailure? failure = _inner.SetAbsolutePosition(target);
        return failure is { } cf
            ? BrowserOperationOutcome.Fail(BrowserReaderFailureClassifier.FromCursorFailure(_session.CacheSession, failedBefore, cf, null))
            : BrowserOperationOutcome.Ok;
    }

    public BrowserPercentResult GetPercentPosition()
    {
        if (CheckOpen() is { } closed)
        {
            return new BrowserPercentResult(false, null, closed);
        }

        long failedBefore = _session.Crossings.FailedCalls;
        float? pct = _inner.PercentPosition(out CursorFailure? failure);
        return failure is { } cf
            ? new BrowserPercentResult(false, null, BrowserReaderFailureClassifier.FromCursorFailure(_session.CacheSession, failedBefore, cf, null))
            : new BrowserPercentResult(true, pct, null);
    }

    public BrowserOperationOutcome SetPercentPosition(float percent)
    {
        if (CheckOpen() is { } closed)
        {
            return BrowserOperationOutcome.Fail(closed);
        }

        long failedBefore = _session.Crossings.FailedCalls;
        CursorFailure? failure = _inner.SetPercentPosition(percent);
        return failure is { } cf
            ? BrowserOperationOutcome.Fail(BrowserReaderFailureClassifier.FromCursorFailure(_session.CacheSession, failedBefore, cf, null))
            : BrowserOperationOutcome.Ok;
    }

    public BrowserFindResult Find(FindDirection direction, IRowPredicate predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        if (CheckOpen() is { } closed)
        {
            return new BrowserFindResult(false, new FindResult(FindOutcome.Failed), closed);
        }

        if (ForwardOnly)
        {
            return new BrowserFindResult(
                false,
                new FindResult(FindOutcome.Failed),
                new BrowserReaderFailure(
                    BrowserReaderFailureKind.CursorFailure,
                    "BrowserCursor.FindNotSupportedForwardOnly",
                    "Find methods are not supported on a forward-only cursor."));
        }

        long failedBefore = _session.Crossings.FailedCalls;
        FindResult result = _inner.Find(direction, predicate);
        if (_session.Crossings.FailedCalls > failedBefore)
        {
            return new BrowserFindResult(
                false,
                result,
                BrowserReaderFailureClassifier.FromStorageFailureIfNew(
                    _session.CacheSession,
                    failedBefore,
                    BrowserReaderFailureKind.FormatMalformed,
                    "BrowserCursor.FindStorageFailure",
                    $"Find({direction}) encountered a storage failure."));
        }

        return new BrowserFindResult(true, result, null);
    }

    public BrowserFieldReadResult Read(string fieldName)
    {
        if (CheckOpen() is { } closed)
        {
            return new BrowserFieldReadResult(false, default, closed);
        }

        ColumnDescriptor? column = Table.Columns.FirstOrDefault(c => c.Name == fieldName);
        if (column is null)
        {
            return new BrowserFieldReadResult(
                false,
                default,
                new BrowserReaderFailure(
                    BrowserReaderFailureKind.CursorFailure,
                    "BrowserCursor.UnknownField",
                    $"Unknown column '{fieldName}'.",
                    CursorFailure: CursorFailure.UnknownField));
        }

        return Read(column);
    }

    public BrowserFieldReadResult Read(ColumnDescriptor column)
    {
        ArgumentNullException.ThrowIfNull(column);
        if (CheckOpen() is { } closed)
        {
            return new BrowserFieldReadResult(false, default, closed);
        }

        return BrowserFieldReadGuard.ReadField(_session, _inner, Table, _inner.CurrentRow, column);
    }

    public BrowserOwnedValueReadResult ReadOwnedValue(string fieldName)
    {
        if (CheckOpen() is { } closed)
        {
            return new BrowserOwnedValueReadResult(false, null, closed);
        }

        ColumnDescriptor? column = Table.Columns.FirstOrDefault(c => c.Name == fieldName);
        if (column is null)
        {
            return new BrowserOwnedValueReadResult(
                false,
                null,
                new BrowserReaderFailure(
                    BrowserReaderFailureKind.CursorFailure,
                    "BrowserCursor.UnknownField",
                    $"Unknown column '{fieldName}'.",
                    CursorFailure: CursorFailure.UnknownField));
        }

        return ReadOwnedValue(column);
    }

    public BrowserOwnedValueReadResult ReadOwnedValue(ColumnDescriptor column)
    {
        ArgumentNullException.ThrowIfNull(column);
        if (CheckOpen() is { } closed)
        {
            return new BrowserOwnedValueReadResult(false, null, closed);
        }

        return BrowserFieldReadGuard.ReadOwnedValue(_session, _inner, Table, _inner.CurrentRow, column);
    }

    public bool TryReadText(ColumnDescriptor column, out string? text, out BrowserReaderFailure? failure)
    {
        ArgumentNullException.ThrowIfNull(column);
        text = null;
        if (CheckOpen() is { } closed)
        {
            failure = closed;
            return false;
        }

        return BrowserFieldReadGuard.TryReadText(_session, _inner, Table, _inner.CurrentRow, column, out text, out failure);
    }

    public BrowserPopulationCursorOpenResult Clone()
    {
        if (CheckOpen() is { } closed)
        {
            return new BrowserPopulationCursorOpenResult(false, null, closed);
        }

        PopulationCursor? cloned = _inner.Clone();
        if (cloned is null)
        {
            return new BrowserPopulationCursorOpenResult(
                false,
                null,
                new BrowserReaderFailure(
                    BrowserReaderFailureKind.CursorFailure,
                    "BrowserCursor.CloneNotSupportedForwardOnly",
                    "Clone is not supported on a forward-only cursor."));
        }

        return _session.WrapClonedPopulationCursor(cloned, Mode, $"BrowserPopulationCursor.Clone({Table.FirstPage},{Mode})");
    }

    public void Close() => Dispose();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            _session.UntrackCursor(this);
            ReleaseOwnedResources();
        }
    }

    void IBrowserManagedCursor.ForceCloseFromSession()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            ReleaseOwnedResources();
        }
    }

    void IBrowserManagedCursor.ForceFaultFromBrokerLoss(SupervisorFailureRecord failureRecord)
    {
        Interlocked.CompareExchange(ref _brokerLossFailure, failureRecord, null);
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            ReleaseOwnedResources();
        }
    }

    private void ReleaseOwnedResources()
    {
        _inner.Dispose();
        _stateReservation?.Dispose();
        _session.ReleaseReloadSource(_reloadSourceId);
    }

    private BrowserReaderFailure? CheckOpen()
    {
        if (BrowserCursorSession.CreateBrokerLossFailure(Volatile.Read(ref _brokerLossFailure)) is { } brokerLoss)
        {
            return brokerLoss;
        }

        if (Volatile.Read(ref _closed) != 0)
        {
            return new BrowserReaderFailure(
                BrowserReaderFailureKind.SessionClosed,
                "BrowserCursor.Closed",
                "Browser population cursor is closed; post-close operations are refused.");
        }

        return _session.CheckActive();
    }

    private BrowserMoveResult ExecuteMove(Func<PopulationCursor, MoveOutcome> action)
    {
        if (CheckOpen() is { } closed)
        {
            return new BrowserMoveResult(false, MoveOutcome.NotModelled, closed);
        }

        long failedBefore = _session.Crossings.FailedCalls;
        long cancelledBefore = _session.Crossings.CancelledCalls;
        MoveOutcome outcome = action(_inner);
        if (BrowserReaderFailureClassifier.HasNewStorageFailure(_session.CacheSession, failedBefore, cancelledBefore))
        {
            return new BrowserMoveResult(
                false,
                outcome,
                BrowserReaderFailureClassifier.FromStorageFailureIfNew(
                    _session.CacheSession,
                    failedBefore,
                    BrowserReaderFailureKind.FormatMalformed,
                    "BrowserCursor.TraversalFailed",
                    "Population cursor movement encountered a storage failure.",
                    cancelledCallsBefore: cancelledBefore));
        }

        return new BrowserMoveResult(true, outcome, null);
    }
}

/// <summary>
/// Shared browser field-read budget enforcement (T-PLAT-16): reserves <see cref="BrowserLinearMemoryCategory.LongValueWorkspace"/>
/// for Memo/OLE payloads using the shared <see cref="LongValuePlan.Inspect"/> length before materializing LVAL chains,
/// and transient <see cref="BrowserLinearMemoryCategory.OwnedValues"/> buffers without duplicating any row or LVAL decoder.
/// </summary>
internal static class BrowserFieldReadGuard
{
    public static BrowserFieldReadResult ReadField(
        BrowserCursorSession session,
        IRecordCursor cursor,
        TableDefinition table,
        RowId? currentRow,
        ColumnDescriptor column)
    {
        if (!TryReserveReadWorkspace(session, table, currentRow, column, out BrowserMemoryReservation? workspace, out BrowserReaderFailure? budgetFailure))
        {
            return new BrowserFieldReadResult(false, default, budgetFailure);
        }

        try
        {
            long failedBefore = session.Crossings.FailedCalls;
            FieldResult res = cursor.Read(column);
            if (!res.Succeeded)
            {
                CursorFailure cf = res.Failure ?? CursorFailure.Storage;
                return new BrowserFieldReadResult(
                    false,
                    res.Value,
                    BrowserReaderFailureClassifier.FromCursorFailure(session.CacheSession, failedBefore, cf, res.Detail ?? res.Value.Failure));
            }

            return new BrowserFieldReadResult(true, res.Value, null);
        }
        finally
        {
            workspace?.Dispose();
        }
    }

    public static BrowserOwnedValueReadResult ReadOwnedValue(
        BrowserCursorSession session,
        IRecordCursor cursor,
        TableDefinition table,
        RowId? currentRow,
        ColumnDescriptor column)
    {
        BrowserFieldReadResult read = ReadField(session, cursor, table, currentRow, column);
        if (!read.Succeeded)
        {
            return new BrowserOwnedValueReadResult(false, null, read.Failure);
        }

        long ownedBytes = BrowserOwnedValueLease.EstimateOwnedValueBytes(read.Value);
        BrowserMemoryReservation? retained = null;
        if (session.MemoryBudget is { } budget)
        {
            BrowserMemoryReservationResult res = budget.TryReserveLinear(
                BrowserLinearMemoryCategory.OwnedValues,
                ownedBytes,
                $"OwnedValue({table.FirstPage}.{column.Name})");
            if (!res.Admitted)
            {
                return new BrowserOwnedValueReadResult(
                    false,
                    null,
                    new BrowserReaderFailure(
                        BrowserReaderFailureKind.MemoryBudgetExhausted,
                        res.RefusalReason ?? "BrowserMemory.LinearBudgetExhausted",
                        res.Detail));
            }
            retained = res.Reservation;
        }

        return new BrowserOwnedValueReadResult(true, new BrowserOwnedValueLease(read.Value, ownedBytes, retained), null);
    }

    public static bool TryReadText(
        BrowserCursorSession session,
        IRecordCursor cursor,
        TableDefinition table,
        RowId? currentRow,
        ColumnDescriptor column,
        out string? text,
        out BrowserReaderFailure? failure)
    {
        text = null;
        if (!TryReserveReadWorkspace(session, table, currentRow, column, out BrowserMemoryReservation? workspace, out failure))
        {
            return false;
        }

        try
        {
            long failedBefore = session.Crossings.FailedCalls;
            TextFieldRead tr = cursor.ReadText(column);
            if (tr.HasText)
            {
                text = string.Create(tr.Shape.Units, tr, static (dest, state) => state.DecodeInto(dest));
                failure = null;
                return true;
            }

            if (!tr.Result.Succeeded)
            {
                CursorFailure cf = tr.Result.Failure ?? CursorFailure.Storage;
                failure = BrowserReaderFailureClassifier.FromCursorFailure(
                    session.CacheSession,
                    failedBefore,
                    cf,
                    tr.Result.Detail ?? tr.Result.Value.Failure);
                return false;
            }

            text = tr.Result.Value.Kind == NativeKind.Null ? null : tr.Result.Value.Text;
            failure = null;
            return true;
        }
        finally
        {
            workspace?.Dispose();
        }
    }

    private static bool TryReserveReadWorkspace(
        BrowserCursorSession session,
        TableDefinition table,
        RowId? currentRow,
        ColumnDescriptor column,
        out BrowserMemoryReservation? reservation,
        out BrowserReaderFailure? failure)
    {
        reservation = null;
        failure = null;

        bool isLongValue = column.UsesLongValueStorage
            || column.TypeCode is NativeTypes.Memo or NativeTypes.Ole
            || column.CalculatedResultType is NativeTypes.Memo or NativeTypes.Ole;

        long? inspectedLvLength = null;
        if (isLongValue && currentRow is { } root)
        {
            long failedBeforeInspect = session.Crossings.FailedCalls;
            using RowView? row = RowResolver.Resolve(session.CacheSession.Cache, session.Descriptor, root, out TraversalFailure? resolveFailure);
            if (row is null && (resolveFailure is not null || session.Crossings.FailedCalls > failedBeforeInspect))
            {
                if (session.Crossings.FailedCalls > failedBeforeInspect)
                {
                    failure = BrowserReaderFailureClassifier.FromStorageFailureIfNew(
                        session.CacheSession,
                        failedBeforeInspect,
                        BrowserReaderFailureKind.FormatMalformed,
                        "BrowserCursor.StorageOrFormatFailure",
                        resolveFailure?.Predicate ?? "Failed to resolve row page before LVAL read.",
                        cursorFailure: CursorFailure.Storage);
                    return false;
                }
            }
            if (row is { } resolved && RowEnvelope.TryOpen(resolved.Body, session.Descriptor, out RowEnvelope env, out _))
            {
                FieldRead fr = env.ReadField(column, table.KnownFixedEnd(env.ColumnCount, session.Descriptor));
                if (fr.Outcome == FieldOutcome.Bytes)
                {
                    LongValuePlan? plan = LongValuePlan.Inspect(resolved.Body[fr.Start..fr.End], out _);
                    if (plan is not null)
                    {
                        inspectedLvLength = plan.Length;
                        if (plan.Length > session.DomainOptions.MaxLongValueBytes)
                        {
                            failure = new BrowserReaderFailure(
                                BrowserReaderFailureKind.MemoryBudgetExhausted,
                                "BrowserMemory.LongValueExceedsLimit",
                                $"Long value of {plan.Length} bytes exceeds configured MaxLongValueBytes={session.DomainOptions.MaxLongValueBytes} (T-PLAT-16).");
                            return false;
                        }
                    }
                }
            }
        }

        if (session.MemoryBudget is not { } budget)
        {
            return true;
        }

        if (isLongValue)
        {
            long lvBytes = Math.Max(inspectedLvLength ?? 0L, session.DomainOptions.ReadBufferReservationBytes);
            if (lvBytes > 0)
            {
                BrowserMemoryReservationResult lvRes = budget.TryReserveLinear(
                    BrowserLinearMemoryCategory.LongValueWorkspace,
                    lvBytes,
                    $"LvalRead({table.FirstPage}.{column.Name})");
                if (!lvRes.Admitted)
                {
                    failure = new BrowserReaderFailure(
                        BrowserReaderFailureKind.MemoryBudgetExhausted,
                        lvRes.RefusalReason ?? "BrowserMemory.LinearBudgetExhausted",
                        lvRes.Detail);
                    return false;
                }
                reservation = lvRes.Reservation;
            }
            return true;
        }

        if (session.DomainOptions.ReadBufferReservationBytes > 0)
        {
            BrowserMemoryReservationResult bufRes = budget.TryReserveLinear(
                BrowserLinearMemoryCategory.OwnedValues,
                session.DomainOptions.ReadBufferReservationBytes,
                $"ReadBuffer({table.FirstPage}.{column.Name})");
            if (!bufRes.Admitted)
            {
                failure = new BrowserReaderFailure(
                    BrowserReaderFailureKind.MemoryBudgetExhausted,
                    bufRes.RefusalReason ?? "BrowserMemory.LinearBudgetExhausted",
                    bufRes.Detail);
                return false;
            }
            reservation = bufRes.Reservation;
        }

        return true;
    }
}
