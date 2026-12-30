using CalcDb.Com.Com;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Ado;

/// <summary>One materialized cell in a <see cref="MemoryRowSource"/>: either an owned value or a deferred per-cell refusal sentinel.</summary>
internal readonly struct MemoryCell(OwnedVariant? value, Failure? refusal)
{
    public OwnedVariant? Value { get; } = value;

    public Failure? Refusal { get; } = refusal;
}

/// <summary>
/// Materialized in-memory row source used for <c>adUseClient</c> cursors (releasing all server table holds at Open;
/// r-fix-wire-ado/str-schema-change-isolated) and <c>SELECT @@IDENTITY</c> (r-str-ado-act/ado-execute-action #25-30).
/// </summary>
internal sealed class MemoryRowSource : IAdoRowSource
{
    private readonly Lock _fetchGate = new();
    private readonly AdoFieldDescriptor[] _columns;
    private readonly List<MemoryCell[]> _rows;
    private readonly Dictionary<int, MappedProviderError>? _deferredSeekErrors;
    private readonly MappedProviderError? _clientDeferredFetchError;
    private bool _consumedDeferredSeekError;
    private List<MemoryCell[]>? _pendingRows;
    private CancellationTokenSource? _fetchCts;
    private ExecutionContext? _capturedContext;
    private Task? _fetchTask;
    private Action? _onAsyncFetchCompleted;
    private bool _fetchComplete = true;
    private bool _observedFetchingState;
    private readonly IReadOnlyList<string> _heldTables;
    private readonly PersistedColumn[]? _persistColumns;
    private int _current = -1;

    public MappedProviderError? LastSeekProviderError { get; private set; }

    public MappedProviderError? ClientDeferredFetchError => _clientDeferredFetchError;

    public bool HasDeferredSeekErrors
    {
        get
        {
            lock (_fetchGate)
            {
                return _deferredSeekErrors is { Count: > 0 } || _consumedDeferredSeekError;
            }
        }
    }

    private MemoryRowSource(
        AdoFieldDescriptor[] columns,
        List<MemoryCell[]> rows,
        IReadOnlyList<string>? heldTables = null,
        PersistedColumn[]? persistColumns = null,
        List<MemoryCell[]>? pendingAsyncRows = null,
        Dictionary<int, MappedProviderError>? deferredSeekErrors = null,
        bool consumedDeferredSeekError = false,
        MappedProviderError? clientDeferredFetchError = null)
    {
        _columns = columns;
        _rows = rows;
        _deferredSeekErrors = deferredSeekErrors is { Count: > 0 } ? deferredSeekErrors : null;
        _clientDeferredFetchError = clientDeferredFetchError;
        _consumedDeferredSeekError = consumedDeferredSeekError;
        _heldTables = heldTables ?? [];
        _persistColumns = persistColumns;
        if (rows.Count > 0)
        {
            _current = 0;
        }
        if (pendingAsyncRows is { Count: > 0 })
        {
            _pendingRows = pendingAsyncRows;
            _fetchComplete = false;
            _observedFetchingState = false;
            _capturedContext = ExecutionContext.Capture();
        }
    }

    public bool IsFetching
    {
        get
        {
            lock (_fetchGate)
            {
                return !_fetchComplete;
            }
        }
    }

    /// <summary>
    /// Deterministic progress observation for <c>Recordset.State</c> (<c>W-09/async-operation-semantics</c>):
    /// returns <see langword="true"/> on the initial read so callers observe <c>adStateFetching (9)</c> without
    /// racing an immediate <c>RecordCount</c> probe or parking any ThreadPool thread; a subsequent <c>State</c>
    /// read without an intervening <c>RecordCount</c> completes deterministically unless paused by
    /// <see cref="AdoAsyncTestHooks"/>.
    /// </summary>
    public bool ObserveFetchingState()
    {
        lock (_fetchGate)
        {
            if (_fetchComplete)
            {
                return false;
            }
            if (!_observedFetchingState)
            {
                _observedFetchingState = true;
                return true;
            }
            if (_fetchTask is null)
            {
                if (AdoAsyncTestHooks.IsPaused)
                {
                    StartBackgroundMergeLocked();
                    return true;
                }
                MergePendingRowsLocked();
                return false;
            }
            return true;
        }
    }

    /// <summary>
    /// Deterministic progress observation for <c>Recordset.RecordCount</c> (<c>W-09/async-operation-semantics</c>):
    /// returns the currently fetched row count and lazily schedules the background merge of remaining rows without
    /// any wall-clock sleep or eagerly parked ThreadPool thread.
    /// </summary>
    public int ObserveRecordCount()
    {
        lock (_fetchGate)
        {
            int count = _rows.Count;
            if (!_fetchComplete && _fetchTask is null)
            {
                StartBackgroundMergeLocked();
            }
            return count;
        }
    }

    public void EnsureFetchComplete()
    {
        Task? task;
        lock (_fetchGate)
        {
            if (_fetchComplete)
            {
                return;
            }
            if (_fetchTask is null && !AdoAsyncTestHooks.IsPaused)
            {
                MergePendingRowsLocked();
                return;
            }
            StartBackgroundMergeLocked();
            task = _fetchTask;
        }
        task?.GetAwaiter().GetResult();
    }

    private void StartBackgroundMergeLocked()
    {
        if (_fetchComplete || _fetchTask is not null)
        {
            return;
        }
        var cts = new CancellationTokenSource();
        ExecutionContext? captured = _capturedContext;
        _capturedContext = null;
        _fetchCts = cts;
        _fetchTask = Task.Run(() =>
        {
            try
            {
                if (captured is not null)
                {
                    ExecutionContext.Run(captured, static state =>
                    {
                        (MemoryRowSource self, CancellationToken token) = ((MemoryRowSource, CancellationToken))state!;
                        self.CompleteAsyncFetch(token);
                    }, (this, cts.Token));
                }
                else
                {
                    CompleteAsyncFetch(cts.Token);
                }
            }
            finally
            {
                captured?.Dispose();
            }
        });
    }

    private void MergePendingRowsLocked()
    {
        if (_pendingRows is { Count: > 0 } remaining)
        {
            _rows.AddRange(remaining);
            remaining.Clear();
            _pendingRows = null;
        }
        _fetchComplete = true;
        _capturedContext?.Dispose();
        _capturedContext = null;
    }

    public void SetOnFetchCompletedCallback(Action callback)
    {
        bool alreadyComplete;
        lock (_fetchGate)
        {
            alreadyComplete = _fetchComplete;
            if (!alreadyComplete)
            {
                _onAsyncFetchCompleted = callback;
                StartBackgroundMergeLocked();
            }
        }
        if (alreadyComplete)
        {
            callback();
        }
    }

    private void CompleteAsyncFetch(CancellationToken ct)
    {
        Action? onCompleted = null;
        try
        {
            AdoAsyncTestHooks.WaitIfPaused(ct);
            if (ct.IsCancellationRequested)
            {
                return;
            }
            lock (_fetchGate)
            {
                if (ct.IsCancellationRequested || _fetchComplete)
                {
                    return;
                }
                MergePendingRowsLocked();
                onCompleted = _onAsyncFetchCompleted;
                _onAsyncFetchCompleted = null;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        onCompleted?.Invoke();
    }

    public static MemoryRowSource SingleInt32(AdoFieldDescriptor column, int value) =>
        new([column], [[new MemoryCell(OwnedVariant.FromInt32(value), null)]]);

    public static MemoryRowSource FromRows(AdoFieldDescriptor[] columns, List<MemoryCell[]> rows) =>
        new(columns, rows);

    public static MemoryRowSource? Materialize(
        IAdoRowSource inner,
        bool isClientCursor,
        out Failure? failure,
        IReadOnlyList<string>? heldTables = null,
        PersistedColumn[]? persistColumns = null,
        bool asyncNonBlocking = false)
    {
        failure = null;
        var rows = new List<MemoryCell[]>();
        AdoFieldDescriptor[] columns = inner.Columns;
        int cols = columns.Length;
        if (isClientCursor)
        {
            bool recordedClientDateTime2 = inner is SelectRowSource srsDt2
                && !srsDt2.Context.IsMdb
                && srsDt2.Context.Route == AdoSelectRoute.RecordsetOpenSql
                && (srsDt2.Context.CursorLocation, srsDt2.Context.CursorType, srsDt2.Context.LockType) == (3, 3, 1);
            if (!recordedClientDateTime2)
            {
                for (int c = 0; c < cols; c++)
                {
                    if (columns[c].AdoType == 135)
                    {
                        failure = Failure.NotModelled(
                            "NotModelled.AdoClientCursorDateTime2",
                            $"Opening a client-cursor ADO Recordset over DATETIME2 column '{columns[c].Name}' is only recorded on ACCDB Client Static (3, 3, 1) Recordset.Open SQL SELECT");
                        return null;
                    }
                }
            }
        }
        try
        {
            Dictionary<int, MappedProviderError>? deferredSeekErrors = null;
            MappedProviderError? clientDeferredFetchError = null;
            for (int rowIndex = 0; ;)
            {
                if (!inner.TrySeek(rowIndex, out failure))
                {
                    if (failure is not null)
                    {
                        if (!isClientCursor
                            && rows.Count > 0
                            && failure.Kind != FailureKind.NotModelled
                            && inner is SelectRowSource srs
                            && srs.LastSeekProviderError is { } provErr)
                        {
                            // r-q68-ready-gate/ado-events-async-and-persist-accdb (6b6ddc9645.a1 ar2):
                            // Retain post-row-0 WHERE provider failures per slot so server static cursors
                            // open cleanly and surface each failure when MoveNext crosses that slot.
                            // Terminate immediately if SelectCursor is in a sticky-failure state (e.g. CompleteAtOpen ORDER BY).
                            bool sticky = srs.IsLastSeekSticky;
                            if (!sticky || deferredSeekErrors is null || !deferredSeekErrors.ContainsKey(rows.Count - 1))
                            {
                                deferredSeekErrors ??= [];
                                deferredSeekErrors[rows.Count] = provErr;
                                rows.Add([]);
                            }
                            failure = null;
                            if (sticky)
                            {
                                break;
                            }
                            continue;
                        }
                        DisposeRows(rows);
                        return null;
                    }
                    break;
                }
                var cells = new MemoryCell[cols];
                bool stoppedOnClientDeferredFetchError = false;
                for (int c = 0; c < cols; c++)
                {
                    OwnedVariant? val = inner.ReadValue(c, isClientCursor, out Failure? cellFail);
                    if (val is null)
                    {
                        // Finding 5: Opening a recordset must not fail because of an unrecorded Binary, OLE, or complex column.
                        // Keep a per-cell refusal sentinel so Open()/Execute() succeed and metadata, RecordCount,
                        // and other columns remain readable while reading this cell refuses by name.
                        if ((columns[c].MetadataRefusal is not null
                                || ((columns[c].IsBaseTableColumn || columns[c].IsComplexChildValue) && columns[c].AdoType is 204 or 205))
                            && cellFail is { Kind: FailureKind.NotModelled })
                        {
                            cells[c] = new MemoryCell(null, cellFail);
                            continue;
                        }
                        if (isClientCursor
                            && columns[c].AdoType == 135
                            && cellFail is { Scode: AdoObject.HResultErrorsOccurred, Source: AdoObject.CursorEngineSource })
                        {
                            // evidence/r-q77-lab-ready-gate/sql-replace-default-dt2-forms-and-guid-where (c92cc58be8.a1 #234-#240):
                            // Open() succeeds; ActualSize is 16 and Field.Value fails Cursor Engine 0x80040E21 on invalid DBTIMESTAMP rows.
                            cells[c] = new MemoryCell(null, cellFail);
                            continue;
                        }
                        if (isClientCursor
                            && columns[c].AdoType == 135
                            && cellFail is { Scode: AdoObject.HResultFail, Source: AdoObject.CursorEngineSource })
                        {
                            for (int k = 0; k < c; k++)
                            {
                                cells[k].Value?.Dispose();
                            }
                            if (rowIndex == 0)
                            {
                                DisposeRows(rows);
                                failure = Failure.NotModelled(
                                    "NotModelled.AdoClientCursorCorruptDateTime2AtRow0",
                                    $"Opening a client-cursor ADO Recordset whose first row has a non-ASCII DATETIME2 value in column '{columns[c].Name}' is not recorded");
                                return null;
                            }
                            // evidence/r-q87-ready-gate/dao-readback-corrupt-dt2-and-indexed-ado-dt2-accdb (1f7121b281.a1 #182-#216):
                            // Open() succeeds on Client Static (3, 3, 1); MoveNext onto the raw DBTIMESTAMP row fails
                            // Cursor Engine 0x80004005 staying on the prior row (EOF=0), and RecordCount fails 0x80004005.
                            MappedProviderError eFail = AdoSqlErrors.CursorEngineProviderEFail();
                            deferredSeekErrors ??= [];
                            deferredSeekErrors[rows.Count] = eFail;
                            clientDeferredFetchError = eFail;
                            rows.Add([]);
                            stoppedOnClientDeferredFetchError = true;
                            break;
                        }
                        for (int k = 0; k < c; k++)
                        {
                            cells[k].Value?.Dispose();
                        }
                        DisposeRows(rows);
                        failure = cellFail;
                        return null;
                    }
                    cells[c] = new MemoryCell(val, null);
                }
                if (stoppedOnClientDeferredFetchError)
                {
                    break;
                }
                rows.Add(cells);
                rowIndex++;
            }
            if (asyncNonBlocking && rows.Count > 1)
            {
                int initialCount = Math.Min(1000, Math.Max(1, rows.Count / 4));
                List<MemoryCell[]> initialRows = rows.GetRange(0, initialCount);
                List<MemoryCell[]> remainingRows = rows.GetRange(initialCount, rows.Count - initialCount);
                return new MemoryRowSource(columns, initialRows, heldTables, persistColumns, remainingRows, deferredSeekErrors, clientDeferredFetchError: clientDeferredFetchError);
            }
            return new MemoryRowSource(columns, rows, heldTables, persistColumns, deferredSeekErrors: deferredSeekErrors, clientDeferredFetchError: clientDeferredFetchError);
        }
        catch
        {
            DisposeRows(rows);
            throw;
        }
    }

    internal bool HasBaseTableColumns =>
        _persistColumns is not null && Array.Exists(_persistColumns, static c => !string.IsNullOrEmpty(c.BaseTableName));

    public PersistedRecordsetData? SnapshotForPersist(bool isUpdatable, int[]? viewMap, out Failure? refusal)
    {
        EnsureFetchComplete();
        refusal = null;
        int colCount = _columns.Length;
        PersistedColumn[] pCols = _persistColumns ?? [.. _columns.Select(static c => new PersistedColumn(
            c.Name, c.AdoType, c.DefinedSize, c.Precision, c.NumericScale, c.Attributes,
            BaseTableName: null, BaseColumnName: c.BaseColumn?.Name, IsKeyColumn: false))];
        if (isUpdatable)
        {
            // evidence/r-ado-stream-record-adox/ado-record-and-mspersist-edges-accdb (0aa3112f59.a1 output_join.adtg):
            // updatable client-batch multi-table JOIN columns carry adFldUnknownUpdatable (0x08) -> 122 (fixed) / 106 (var).
            PersistedColumn[] adjusted = new PersistedColumn[pCols.Length];
            for (int i = 0; i < pCols.Length; i++)
            {
                adjusted[i] = !string.IsNullOrEmpty(pCols[i].BaseTableName)
                    ? pCols[i] with { Attributes = pCols[i].Attributes | 8 }
                    : pCols[i];
            }
            pCols = adjusted;
        }
        string? baseTable = pCols.FirstOrDefault(static c => !string.IsNullOrEmpty(c.BaseTableName))?.BaseTableName;

        lock (_fetchGate)
        {
            int targetCount = viewMap?.Length ?? _rows.Count;
            var rows = new List<PersistedRow>(targetCount);
            for (int pos = 0; pos < targetCount; pos++)
            {
                int rowIndex = viewMap is not null ? viewMap[pos] : pos;
                MemoryCell[] row = _rows[rowIndex];
                if (row.Length < colCount)
                {
                    foreach (PersistedRow pr in rows)
                    {
                        pr.Dispose();
                    }
                    refusal = _deferredSeekErrors is not null && _deferredSeekErrors.TryGetValue(rowIndex, out MappedProviderError seekErr)
                        ? seekErr.ComFailure
                        : Failure.NotModelled(
                            "NotModelled.AdoPersistDeferredRowError",
                            "Persisting a Recordset with a deferred row-evaluation error has no retained ACE record");
                    return null;
                }
                var cur = new OwnedVariant[colCount];
                var orig = new OwnedVariant[colCount];
                for (int c = 0; c < colCount; c++)
                {
                    if (row[c].Refusal is { } cellRefusal)
                    {
                        for (int k = 0; k < c; k++)
                        {
                            cur[k].Dispose();
                            orig[k].Dispose();
                        }
                        foreach (PersistedRow pr in rows)
                        {
                            pr.Dispose();
                        }
                        refusal = cellRefusal;
                        return null;
                    }
                    cur[c] = AdoFieldValues.Clone(row[c].Value!);
                    orig[c] = AdoFieldValues.Clone(row[c].Value!);
                }
                rows.Add(new PersistedRow(ClientRowState.Clean, cur, orig, new bool[colCount], stagingOrder: 0));
            }

            return new PersistedRecordsetData(pCols, rows, baseTable, isUpdatable);
        }
    }

    public AdoFieldDescriptor[] Columns => _columns;

    internal IReadOnlyList<MemoryCell[]> SnapshotRows
    {
        get
        {
            EnsureFetchComplete();
            lock (_fetchGate)
            {
                return [.. _rows];
            }
        }
    }

    public IReadOnlyList<string> HeldTables => _heldTables;

    public int KnownCount
    {
        get
        {
            lock (_fetchGate)
            {
                return _rows.Count;
            }
        }
    }

    public bool IsEmpty
    {
        get
        {
            lock (_fetchGate)
            {
                return _rows.Count == 0;
            }
        }
    }

    public bool TrySeek(int index, out Failure? failure)
    {
        LastSeekProviderError = null;
        failure = null;
        if (index < 0)
        {
            return false;
        }
        bool needsWait;
        lock (_fetchGate)
        {
            needsWait = !_fetchComplete && index >= _rows.Count;
        }
        if (needsWait)
        {
            EnsureFetchComplete();
        }
        lock (_fetchGate)
        {
            if (index >= _rows.Count)
            {
                return false;
            }
            if (_consumedDeferredSeekError && index < _current)
            {
                failure = Failure.NotModelled(
                    "NotModelled.AdoCursorRevisitAfterRowError",
                    "Repositioning backward after a deferred WHERE row error on a server static Recordset has no retained ACE record");
                return false;
            }
            if (_deferredSeekErrors is not null && _deferredSeekErrors.TryGetValue(index, out MappedProviderError seekErr))
            {
                if (_clientDeferredFetchError is not null)
                {
                    LastSeekProviderError = seekErr;
                    failure = seekErr.ComFailure;
                    return false;
                }
                RemoveDeferredSeekRowLocked(index);
                LastSeekProviderError = seekErr;
                failure = seekErr.ComFailure;
                return false;
            }
            _current = index;
            return true;
        }
    }

    private void RemoveDeferredSeekRowLocked(int index)
    {
        _rows.RemoveAt(index);
        _deferredSeekErrors!.Remove(index);
        _consumedDeferredSeekError = true;
        if (_deferredSeekErrors.Count > 0)
        {
            List<KeyValuePair<int, MappedProviderError>> shifted = [];
            foreach (KeyValuePair<int, MappedProviderError> kv in _deferredSeekErrors)
            {
                if (kv.Key > index)
                {
                    shifted.Add(kv);
                }
            }
            foreach (KeyValuePair<int, MappedProviderError> kv in shifted)
            {
                _deferredSeekErrors.Remove(kv.Key);
                _deferredSeekErrors[kv.Key - 1] = kv.Value;
            }
        }
    }

    public OwnedVariant? ReadValue(int ordinal, bool isClientCursor, out Failure? failure) =>
        ReadValueAt(_current, ordinal, out failure);

    public CallResult ReadCallResult(int ordinal, bool isClientCursor, out Failure? failure)
    {
        lock (_fetchGate)
        {
            MemoryCell[] row = _rows[_current];
            if (row.Length == 0 && _deferredSeekErrors is not null && _deferredSeekErrors.TryGetValue(_current, out MappedProviderError seekErr))
            {
                failure = seekErr.ComFailure;
                return default;
            }
            MemoryCell cell = row[ordinal];
            if (cell.Refusal is { } refusal)
            {
                failure = refusal;
                return default;
            }
            failure = null;
            return AdoFieldValues.CallResultFromOwnedVariant(cell.Value!, preserveReference: false);
        }
    }

    internal OwnedVariant? ReadValueAt(int rowIndex, int ordinal, out Failure? failure)
    {
        lock (_fetchGate)
        {
            MemoryCell[] row = _rows[rowIndex];
            if (row.Length == 0 && _deferredSeekErrors is not null && _deferredSeekErrors.TryGetValue(rowIndex, out MappedProviderError seekErr))
            {
                failure = seekErr.ComFailure;
                return null;
            }
            MemoryCell cell = row[ordinal];
            if (cell.Refusal is { } refusal)
            {
                failure = refusal;
                return null;
            }
            failure = null;
            return AdoFieldValues.Clone(cell.Value!);
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? cts;
        Task? task;
        ExecutionContext? captured;
        lock (_fetchGate)
        {
            cts = _fetchCts;
            task = _fetchTask;
            captured = _capturedContext;
            _fetchCts = null;
            _fetchTask = null;
            _capturedContext = null;
        }
        if (cts is not null)
        {
            cts.Cancel();
            task?.GetAwaiter().GetResult();
            cts.Dispose();
        }
        captured?.Dispose();
        lock (_fetchGate)
        {
            DisposeRows(_rows);
            if (_pendingRows is { } pending)
            {
                DisposeRows(pending);
                _pendingRows = null;
            }
            _fetchComplete = true;
        }
    }

    public MemoryRowSource CreateClone()
    {
        EnsureFetchComplete();
        lock (_fetchGate)
        {
            var copy = new List<MemoryCell[]>(_rows.Count);
            foreach (MemoryCell[] row in _rows)
            {
                var cells = new MemoryCell[row.Length];
                for (int c = 0; c < row.Length; c++)
                {
                    cells[c] = row[c].Refusal is { } r
                        ? new MemoryCell(null, r)
                        : new MemoryCell(AdoFieldValues.Clone(row[c].Value!), null);
                }
                copy.Add(cells);
            }
            Dictionary<int, MappedProviderError>? clonedErrors = _deferredSeekErrors is { Count: > 0 }
                ? new Dictionary<int, MappedProviderError>(_deferredSeekErrors)
                : null;
            return new MemoryRowSource(
                _columns,
                copy,
                _heldTables,
                _persistColumns,
                deferredSeekErrors: clonedErrors,
                consumedDeferredSeekError: _consumedDeferredSeekError,
                clientDeferredFetchError: _clientDeferredFetchError);
        }
    }

    internal static void DisposeRows(List<MemoryCell[]> rows)
    {
        foreach (MemoryCell[] row in rows)
        {
            foreach (MemoryCell cell in row)
            {
                cell.Value?.Dispose();
            }
        }
        rows.Clear();
    }
}
