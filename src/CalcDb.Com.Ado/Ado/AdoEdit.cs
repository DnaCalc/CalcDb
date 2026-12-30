using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Com.Declarations;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Sql;
using CalcDb.Sql.Spill;
using CalcDb.Storage;
using CalcDb.Values;
using System.Buffers.Binary;

namespace CalcDb.Com.Ado;

/// <summary>
/// Server-side keyset row source (W-09/immediate-edit; R-ADO-1 ADO-EDIT, ADO-VALUES, ADO-TXN; R-CURSOR-1 CUR-EDIT):
/// holds an ordered keyset of <see cref="RowId"/>s over a single local table, refreshes its <see cref="RowReader"/>
/// dynamically whenever the connection's transaction <see cref="PrivateOverlay"/> changes so uncommitted edits,
/// commits, rollbacks, and same-process cross-connection writes are immediately visible, and drives all edits,
/// inserts, deletes, optimistic/pessimistic conflict checks, and assignment conversions through CalcDb's single
/// ISAM <see cref="EditFrame"/>.
/// </summary>
internal sealed unsafe class KeysetRowSource : IAdoRowSource
{
    private readonly record struct DeletedKeysetRow(int Index, RowId RowId, int InsertDepth, int DeleteDepth);

    private sealed class KeysetMembership
    {
        public List<RowId> RowIds { get; }
        public List<int> RowDepths { get; }
        public List<DeletedKeysetRow> DeletedTombstones { get; } = [];
        public List<KeysetRowSource> Peers { get; } = [];
        public HashSet<RowId> PendingDeletedRows { get; } = [];
        public bool HasMutated { get; set; }
        public bool LastRollbackChangedShape { get; set; }

        private AdoOpenSession? _lazySession;
        private TableDefinition? _lazyTable;
        private ulong _lazyExtent;
        private RowId? _lastScannedRowId;
        private string _lazyTableName = string.Empty;

        public bool ScanComplete => _lazySession is null;

        public KeysetMembership(List<RowId> rowIds)
        {
            RowIds = rowIds;
            RowDepths = new List<int>(rowIds.Count);
            for (int i = 0; i < rowIds.Count; i++)
            {
                RowDepths.Add(0);
            }
        }

        public KeysetMembership(
            List<RowId> initialRowIds,
            AdoOpenSession? lazySession,
            TableDefinition? lazyTable,
            ulong lazyExtent,
            RowId? lastScannedRowId,
            string tableName)
            : this(initialRowIds)
        {
            _lazySession = lazySession;
            _lazyTable = lazyTable;
            _lazyExtent = lazyExtent;
            _lastScannedRowId = lastScannedRowId;
            _lazyTableName = tableName;
        }

        /// <summary>
        /// Progressively populate <see cref="RowIds"/> up to <paramref name="targetIndex"/> (inclusive) using a
        /// short-lived <see cref="RowReader"/> that releases its <see cref="PagePin"/> immediately upon return
        /// (no idle page pins, no stale transactional <see cref="PrivateOverlay"/>; A-04 §6.6, <c>P9</c>, <c>T-LARGE-15</c>).
        /// </summary>
        public bool EnsurePopulatedUpTo(int targetIndex, out Failure? failure)
        {
            failure = null;
            if (_lazySession is null || _lazyTable is null || targetIndex < RowIds.Count)
            {
                return true;
            }
            using RowReader? scanReader = RowReader.Open(new PageSource(_lazySession.Cache), _lazySession.Format, _lazyTable, _lazyExtent, out TraversalFailure? openTf);
            if (scanReader is null)
            {
                DisposeLazyReader();
                failure = Failure.NotImplemented($"Keyset table scan failure for '{_lazyTableName}': {openTf?.Predicate}");
                return false;
            }
            while (RowIds.Count <= targetIndex)
            {
                RowId? next = scanReader.Scan.Next(_lastScannedRowId);
                if (next is { } rid)
                {
                    RowIds.Add(rid);
                    RowDepths.Add(0);
                    _lastScannedRowId = rid;
                }
                else
                {
                    TraversalFailure? scanFail = scanReader.Scan.LastFailure;
                    DisposeLazyReader();
                    if (scanFail is not null)
                    {
                        failure = Failure.NotImplemented($"Keyset table scan failure for '{_lazyTableName}': {scanFail.Predicate}");
                        return false;
                    }
                    break;
                }
            }
            return true;
        }

        public bool EnsureFullyPopulated(out Failure? failure) =>
            EnsurePopulatedUpTo(int.MaxValue - 1, out failure);

        public void DisposeLazyReader()
        {
            _lazySession = null;
            _lazyTable = null;
        }

        public void NotifyPeerRowRemovedAt(KeysetRowSource source, int removedIndex)
        {
            for (int i = 0; i < Peers.Count; i++)
            {
                KeysetRowSource peer = Peers[i];
                if (ReferenceEquals(peer, source))
                {
                    continue;
                }
                peer.OnPeerRowRemoved(removedIndex);
            }
        }
    }

    private readonly AdoOpenSession _session;
    private readonly TableDefinition _table;
    private readonly AdoFieldDescriptor[] _columns;
    private readonly ColumnDescriptor[] _columnMap;
    private readonly string[] _heldTables;
    private readonly KeysetMembership _membership;
    private readonly TableEditContext? _editContext;
    private List<RowId> _rowIds => _membership.RowIds;
    private List<int> _rowDepths => _membership.RowDepths;
    private List<DeletedKeysetRow> _deletedTombstones => _membership.DeletedTombstones;
    private bool _hasKeysetShapeMutated
    {
        get => _membership.HasMutated;
        set => _membership.HasMutated = value;
    }
    private readonly AdoKeysetCursor _cursor;
    private readonly EditFrame? _frame;
    private readonly bool _lockPessimistic;
    private readonly bool _fromTable;
    private readonly bool _fromSavedQuery;
    private Dictionary<int, byte[]>? _chunkBinary;
    private Dictionary<int, string>? _chunkText;
    private HashSet<int>? _chunkNull;
    private HashSet<int>? _chunkEmpty;
    private HashSet<int>? _chunkEmptyBstr;
    private HashSet<int>? _chunkFailedOddMemo;
    private HashSet<int>? _directPutColumns;
    internal Action<int>? OnPeerRowRemovedAt { get; set; }
    private RowReader? _reader;
    private PrivateOverlay? _readerOverlay;
    private ulong _readerExtent;
    private int _currentIndex;
    private bool _deletedCurrent;
    private bool _removedFromMembership;
    private int _deletedAtDepth = -1;
    private bool _failedAddPut;
    private int _failedAddPutOrdinal = -1;
    private bool _failedAddPutRead;
    private bool _failedAddPutIsNumeric;

    internal bool IsFailedAddPutUnconsumed => _failedAddPut && !_failedAddPutRead;
    internal bool IsFailedAddPutNumericRead => _failedAddPut && _failedAddPutRead && _failedAddPutIsNumeric;
    private bool _failedDelete;
    private HashSet<int>? _pendingDateTime2BstrColumns;
    private HashSet<int>? _corruptDateTime2ReadOrdinals;
    private int _recordStatus;
    private OwnedVariant?[]? _originalSnapshot;
    private PageHold? _fetchHold;
    private byte[]? _fetchedRawRow;
    private int _fetchedRawRowLen;
    private int _fetchedRowIndex = -1;
    private RowId _fetchedRowId;
    private bool _staleFetchedConflict;
    private bool _hasSeeked;
    private string? _activeIndexName;
    private LogicalIndex? _activeLogicalIndex;
    private PhysicalIndex? _activePhysicalIndex;
    private Dictionary<RowId, int>? _rowIdToIndex;
    private ulong _externalLockedPage;
    private int _externalLockedRowSlot = -1;
    private bool _externalLockIsRowLevel;
    private ulong _externalTableLockPage;
    private bool _externalTableLockIntent;

    private KeysetRowSource(
        AdoOpenSession session,
        string tableName,
        TableDefinition table,
        AdoFieldDescriptor[] columns,
        ColumnDescriptor[] columnMap,
        KeysetMembership membership,
        RowReader reader,
        PrivateOverlay? readerOverlay,
        ulong readerExtent,
        TableEditContext? editContext,
        bool lockPessimistic,
        bool fromTable,
        bool fromSavedQuery)
    {
        _session = session;
        _table = table;
        _columns = columns;
        _columnMap = columnMap;
        _heldTables = [tableName];
        _membership = membership;
        _membership.Peers.Add(this);
        _editContext = editContext;
        _reader = reader;
        _readerOverlay = readerOverlay;
        _readerExtent = readerExtent;
        _currentIndex = membership.RowIds.Count > 0 ? 0 : -1;
        _lockPessimistic = lockPessimistic;
        _fromTable = fromTable;
        _fromSavedQuery = fromSavedQuery;
        _cursor = new AdoKeysetCursor(this);
        if (editContext is not null && !session.Core.Exclusive && session.Core.HasExternalLockFile && table.FirstPage > 0)
        {
            // evidence/r-q104-ready-gate/lock-xproc-compact-and-ddl-under-ado-accdb-mdb (41c3afcc2c.a1 calls a:70-98, a:193-221):
            // an open updatable ADO server Keyset cursor (2, 1, 3) holds an OS table-open lock on its base table so
            // cross-process DDL on that table fails 3211 (DAO) / 0x80040E14 SQLState "3211" (ADO) until Recordset.Close() releases it.
            if (session.Core.TryAcquireExternalTableOpenLock(
                table.FirstPage,
                LockWaitPolicy.Default,
                readOnly: false,
                isTableType: false,
                out bool downgradedReadOnly,
                out _,
                out _,
                out _))
            {
                _externalTableLockPage = table.FirstPage;
                _externalTableLockIntent = !downgradedReadOnly;
            }
        }
        if (editContext is not null)
        {
            _frame = new EditFrame(editContext, _cursor, session.Transactions, updatable: true)
            {
                ConflictSource = MutationErrorSource.Database,
                LockEdits = lockPessimistic && (session.LockingMode == 0 || !session.Core.HasExternalLockFile),
                UseAdoOleDbDateTime2Timestamp = true,
            };
        }
    }

    private KeysetRowSource(
        AdoOpenSession session,
        string tableName,
        TableDefinition table,
        AdoFieldDescriptor[] columns,
        ColumnDescriptor[] columnMap,
        List<RowId> rowIds,
        RowReader reader,
        PrivateOverlay? readerOverlay,
        ulong readerExtent,
        TableEditContext? editContext,
        bool lockPessimistic,
        bool fromTable,
        bool fromSavedQuery)
        : this(session, tableName, table, columns, columnMap, new KeysetMembership(rowIds), reader, readerOverlay, readerExtent, editContext, lockPessimistic, fromTable, fromSavedQuery)
    {
    }

    /// <summary>
    /// Create a live server keyset clone sharing the underlying <see cref="KeysetMembership"/> while owning an
    /// independent cursor position, <see cref="RowReader"/>, and <see cref="EditFrame"/>
    /// (<c>evidence/r-oledb-odbc/rowlife-clone-delete-requery</c> <c>2e2d332056.a1</c> calls 16-59).
    /// </summary>
    public KeysetRowSource? CreateClone(out Failure? refusal)
    {
        refusal = null;
        PrivateOverlay? overlay = _session.Transactions.OverlayOf(_session.Cache);
        ulong extent = PageAllocator.ExtentOf(_session.Cache, _session.PageCount, overlay);
        RowReader? reader = RowReader.Open(new PageSource(_session.Cache, overlay), _session.Format, _table, extent, out TraversalFailure? tf);
        if (reader is null)
        {
            refusal = Failure.NotImplemented($"Keyset clone RowReader failure for '{_heldTables[0]}': {tf?.Predicate}");
            return null;
        }
        return new KeysetRowSource(
            _session,
            _heldTables[0],
            _table,
            _columns,
            _columnMap,
            _membership,
            reader,
            overlay,
            extent,
            _editContext,
            _lockPessimistic,
            _fromTable,
            _fromSavedQuery);
    }

    private void OnPeerRowRemoved(int removedIndex)
    {
        DisposeFetchedRow();
        if (_currentIndex > removedIndex)
        {
            _currentIndex--;
        }
        else if (_currentIndex == removedIndex)
        {
            _deletedCurrent = true;
            _removedFromMembership = true;
            _deletedAtDepth = _session.Transactions.Depth;
            _recordStatus = 262144;
        }
        OnPeerRowRemovedAt?.Invoke(removedIndex);
    }

    public void MarkCancelledAddStatus() => _recordStatus = 262144;

    public void ClearRecordStatusOnNavigate()
    {
        if (!_deletedCurrent)
        {
            _recordStatus = 0;
        }
    }

    private void ClearAppendChunkState()
    {
        _chunkBinary?.Clear();
        _chunkText?.Clear();
        _chunkNull?.Clear();
        _chunkEmpty?.Clear();
        _chunkEmptyBstr?.Clear();
        _chunkFailedOddMemo?.Clear();
        _directPutColumns?.Clear();
    }

    public static KeysetRowSource? TryOpenTable(
        AdoOpenSession session,
        string tableName,
        bool updatable,
        bool lockPessimistic,
        out MappedProviderError? providerError,
        out Failure? refusal)
    {
        providerError = null;
        refusal = null;
        CatalogEntry? entry = FindLocalTable(session, tableName);
        if (entry is null)
        {
            providerError = AdoSqlErrors.TableOrQueryNotFound(tableName);
            return null;
        }
        TableDefinition? table = session.Definition(entry, out string? defFail);
        if (table is null)
        {
            refusal = Failure.NotImplemented($"Keyset table definition failure for '{tableName}': {defFail}");
            return null;
        }
        PrivateOverlay? overlay = session.Transactions.OverlayOf(session.Cache);
        ulong extent = PageAllocator.ExtentOf(session.Cache, session.PageCount, overlay);
        RowReader? reader = RowReader.Open(new PageSource(session.Cache, overlay), session.Format, table, extent, out TraversalFailure? tf);
        if (reader is null)
        {
            refusal = Failure.NotImplemented($"Keyset table scan failure for '{tableName}': {tf?.Predicate}");
            return null;
        }

        TableEditContext? editContext = null;
        if (updatable)
        {
            editContext = session.EditContext(entry, out string? editFail);
            if (editContext is null)
            {
                reader.Dispose();
                refusal = Failure.NotImplemented($"Keyset edit context failure for '{tableName}': {editFail}");
                return null;
            }
        }

        // Lazy progressive keyset population (A-04 §6.6, P9, T-LARGE-15; Gate 4 Finding #4):
        // when opened inside an active BeginTrans (overlay != null), populate eagerly so a later RollbackTrans
        // can never leave a lazy scan pointing at a disposed PrivateOverlay. Outside a transaction, probe only
        // the first row and dispose the temporary RowReader immediately (zero idle PagePins!).
        var rowIds = new List<RowId>();
        RowId? firstRow = null;
        bool lazyPending = false;
        using (RowReader? probeScanner = RowReader.Open(new PageSource(session.Cache, overlay), session.Format, table, extent, out TraversalFailure? scanOpenTf))
        {
            if (probeScanner is null)
            {
                reader.Dispose();
                refusal = Failure.NotImplemented($"Keyset table scan failure for '{tableName}': {scanOpenTf?.Predicate}");
                return null;
            }
            if (overlay is not null)
            {
                RowId? cur = probeScanner.Scan.Next(null);
                while (cur is { } rid)
                {
                    rowIds.Add(rid);
                    cur = probeScanner.Scan.Next(rid);
                }
                if (probeScanner.Scan.LastFailure is { } txnScanFail)
                {
                    reader.Dispose();
                    refusal = Failure.NotImplemented($"Keyset table scan failure for '{tableName}': {txnScanFail.Predicate}");
                    return null;
                }
            }
            else
            {
                firstRow = probeScanner.Scan.Next(null);
                if (probeScanner.Scan.LastFailure is { } scanFail)
                {
                    reader.Dispose();
                    refusal = Failure.NotImplemented($"Keyset table scan failure for '{tableName}': {scanFail.Predicate}");
                    return null;
                }
                if (firstRow is { } first)
                {
                    rowIds.Add(first);
                    lazyPending = true;
                }
            }
        }

        IReadOnlyList<ComplexColumnInfo>? complexInfos = session.Sql.ComplexColumns(tableName, table, out _);
        AdoFieldDescriptor[] columns = [.. table.Columns.Select(c =>
        {
            ComplexColumnInfo? info = c.TypeCode == NativeTypes.Complex
                ? complexInfos?.FirstOrDefault(i => string.Equals(i.ColumnName, c.Name, StringComparison.OrdinalIgnoreCase))
                : null;
            return AdoFieldDescriptor.FromTableColumn(c, complexInfo: info, baseTableName: tableName).WithServerKeysetUpdatable(updatable);
        })];
        AdoFieldDescriptor.AssignClientKeyColumns(
            columns,
            tblName => string.Equals(tblName, tableName, StringComparison.OrdinalIgnoreCase) ? table : null,
            session.Format);
        ColumnDescriptor[] columnMap = [.. table.Columns];
        var membership = lazyPending
            ? new KeysetMembership(rowIds, session, table, extent, firstRow, tableName)
            : new KeysetMembership(rowIds);
        return new KeysetRowSource(session, tableName, table, columns, columnMap, membership, reader, overlay, extent, editContext, lockPessimistic, fromTable: true, fromSavedQuery: false);
    }

    /// <summary>
    /// Open a server keyset over a single-table, all-base-column, non-grouped SELECT (without UNION, DISTINCT, GROUP BY,
    /// HAVING, aggregates, or TOP). Sets <paramref name="ineligible"/> true and returns null when the query shape is not
    /// eligible so the caller falls back to <see cref="SelectRowSource"/>.
    /// </summary>
    public static KeysetRowSource? TryOpenSelect(
        AdoOpenSession session,
        string sql,
        bool isSavedQuery,
        bool updatable,
        bool lockPessimistic,
        out MappedProviderError? providerError,
        out Failure? refusal,
        out bool ineligible)
    {
        providerError = null;
        refusal = null;
        ineligible = false;

        session.Sql.ClearLastLinkedError();
        BoundSelect? plan = BoundSelect.Prepare(sql, session.SqlWithViews, out SqlFailure? failure, ansi92Like: true);
        if (plan is null)
        {
            if (AdoSqlErrors.TryLinkedTargetExclusiveConflict(session, failure!, out refusal))
            {
                return null;
            }
            providerError = AdoSqlErrors.TryMap(failure!, isSavedQuery, out refusal, isSelect: !isSavedQuery, session: session.Core);
            return null;
        }

        try
        {
            // BoundSelect.TryUpdatable rejects UNION, GROUP BY / HAVING / aggregates, DISTINCT, and derived tables
            // even when the underlying table is empty (Finding #4).
            if (plan.IsUnion
                || plan.Predicate != SelectPredicate.All
                || plan.Top is not null
                || plan.Sources.Count != 1
                || string.IsNullOrEmpty(plan.Sources[0].TableName)
                || plan.Columns.Count == 0
                || plan.Columns.Any(c => c.Origin != ColumnOrigin.BaseColumn || c.SourceColumn is not { SourceIndex: 0 })
                || plan.TryUpdatable(ResultKind.Dynaset, out _) != true)
            {
                ineligible = true;
                return null;
            }

            string tableName = plan.Sources[0].TableName;
            CatalogEntry? entry = FindLocalTable(session, tableName);
            if (entry is null)
            {
                ineligible = true;
                return null;
            }

            TableDefinition? table = session.Definition(entry, out string? defFail);
            if (table is null)
            {
                refusal = Failure.NotImplemented($"Keyset table definition failure for '{tableName}': {defFail}");
                return null;
            }

            SqlExecutionOptions execOptions = AdoSqlExecution.CreateOnDemandOptions(session.ActivePlanCache);
            using ISqlTempStore? tempStore = execOptions.TempStore;
            using SelectCursor? select = SelectCursor.Open(plan, session.SqlWithViews, ResultKind.Snapshot, null, execOptions, out failure);
            if (select is null)
            {
                providerError = AdoSqlErrors.TryMap(failure!, isSavedQuery, out refusal, isSelect: !isSavedQuery, session: session.Core);
                return null;
            }

            IReadOnlyList<ComplexColumnInfo>? complexInfos = session.Sql.ComplexColumns(tableName, table, out _);
            ComplexColumnInfo? ResolveComplex(string tblName, string colName) =>
                string.Equals(tblName, tableName, StringComparison.OrdinalIgnoreCase)
                    ? complexInfos?.FirstOrDefault(ci => string.Equals(ci.ColumnName, colName, StringComparison.OrdinalIgnoreCase))
                    : null;

            int colCount = select.Columns.Count;
            var columns = new AdoFieldDescriptor[colCount];
            var columnMap = new ColumnDescriptor[colCount];
            for (int i = 0; i < colCount; i++)
            {
                int? daoType = select.FieldType(i, out string? typeOpen);
                columns[i] = AdoFieldDescriptor.FromSelectColumn(
                    select.Columns[i],
                    daoType,
                    typeOpen,
                    plan.Sources,
                    ResolveComplex,
                    tblName => string.Equals(tblName, tableName, StringComparison.OrdinalIgnoreCase) ? table : null,
                    session.Format)
                    .WithServerKeysetUpdatable(updatable);
                columnMap[i] = select.Columns[i].SourceColumn!.Column;
            }
            AdoFieldDescriptor.AssignClientKeyColumns(
                columns,
                tblName => string.Equals(tblName, tableName, StringComparison.OrdinalIgnoreCase) ? table : null,
                session.Format);

            var rowIds = new List<RowId>();
            if (!select.Eof)
            {
                while (!select.Eof)
                {
                    // Stand SelectCursor on the current row before inspecting the underlying RowReader.
                    select.Read(0, out _, out SqlFailure? readFail);
                    if (readFail is { IsNotModelled: true, NotModelled: "NotModelled.RowOrder" })
                    {
                        // Preserve SelectRowSource's exact NotModelled.RowOrder reporting on ambiguous row order.
                        ineligible = true;
                        return null;
                    }
                    if (((IExpressionRow)select).Source(0) is not RowReader rr || rr.Current is not { } rid)
                    {
                        ineligible = true;
                        return null;
                    }
                    rowIds.Add(rid);
                    MoveOutcome moved = select.MoveNext();
                    if (select.FetchFailure is { } fetch)
                    {
                        providerError = AdoSqlErrors.TryMap(fetch, isSavedQuery, out refusal, isSelect: !isSavedQuery);
                        return null;
                    }
                    if (moved != MoveOutcome.Moved)
                    {
                        break;
                    }
                }
            }

            PrivateOverlay? overlay = session.Transactions.OverlayOf(session.Cache);
            ulong extent = PageAllocator.ExtentOf(session.Cache, session.PageCount, overlay);
            RowReader? reader = RowReader.Open(new PageSource(session.Cache, overlay), session.Format, table, extent, out TraversalFailure? tf);
            if (reader is null)
            {
                refusal = Failure.NotImplemented($"Keyset RowReader failure for '{tableName}': {tf?.Predicate}");
                return null;
            }

            TableEditContext? editContext = null;
            if (updatable)
            {
                editContext = session.EditContext(entry, out string? editFail);
                if (editContext is null)
                {
                    reader.Dispose();
                    refusal = Failure.NotImplemented($"Keyset edit context failure for '{tableName}': {editFail}");
                    return null;
                }
            }

            return new KeysetRowSource(session, tableName, table, columns, columnMap, rowIds, reader, overlay, extent, editContext, lockPessimistic, fromTable: false, fromSavedQuery: isSavedQuery);
        }
        finally
        {
            plan.Dispose();
        }
    }

    public AdoFieldDescriptor[] Columns => _columns;

    public IReadOnlyList<string> HeldTables => _heldTables;

    /// <summary>Number of <see cref="RowId"/>s materialized so far without forcing full table population (diagnostic for lazy keyset tests).</summary>
    internal int LoadedRowCount => _rowIds.Count;

    public int KnownCount
    {
        get
        {
            _membership.EnsureFullyPopulated(out _);
            return _rowIds.Count;
        }
    }

    public bool IsEmpty
    {
        get
        {
            if (_rowIds.Count == 0 && !_membership.ScanComplete)
            {
                _membership.EnsurePopulatedUpTo(0, out _);
            }
            return _rowIds.Count == 0;
        }
    }

    public bool IsUpdatable => _frame is not null;

    public bool IsTableSource => _fromTable;

    public bool IsSavedQuery => _fromSavedQuery;

    public int EditModeValue => _frame is null ? 0 : (int)_frame.Mode;

    public int RecordStatus => _recordStatus;

    public int CurrentIndex => _currentIndex;

    public bool IsDeletedCurrent => _deletedCurrent;

    public bool HasSharedPeers => _membership.Peers.Count > 1;

    public bool HasUnconsumedPeerDelete => !_deletedCurrent && _membership.PendingDeletedRows.Count > 0;

    public bool HasPendingFailedDelete => _failedDelete;

    public string? ActiveIndexName => _activeIndexName;

    /// <summary>
    /// Switch a server-side <c>adCmdTableDirect</c> keyset to the named logical index and repopulate
    /// <see cref="_rowIds"/> in index walk order, resetting the current row to the first row of the index
    /// (evidence/r-q85-ready-gate/ado-tabledirect-index-seek-and-absolutepage-accdb, c092001e29.a1 seq 35-93;
    /// evidence/r-q93-ready-gate/ado-tabledirect-seek-conflict-and-persist-bytes-accdb, 0102a9877d.a1 calls 35, 73, 80, 122).
    /// </summary>
    public bool TrySetIndex(string indexName, out MappedProviderError? providerError, out Failure? refusal)
    {
        providerError = null;
        refusal = null;
        if (_hasSeeked)
        {
            // evidence/r-q93-ready-gate/ado-tabledirect-seek-conflict-and-persist-bytes-accdb (0102a9877d.a1 calls 73-74):
            // changing Index after Seek fails 0x80040E25 (DB_E_ROWSNOTRELEASED) on IID_IRowsetCurrentIndex and leaves Index unchanged.
            providerError = AdoSqlErrors.RowsMustBeReleased();
            return false;
        }
        string tableName = _heldTables.Length > 0 ? _heldTables[0] : "";
        LogicalIndex? logical = _table.FindIndex(indexName);
        PhysicalIndex? physical = logical is null ? null : _table.PhysicalOf(logical);
        if (logical is null || physical is null)
        {
            // evidence/r-q93-ready-gate/ado-tabledirect-seek-conflict-and-persist-bytes-accdb (0102a9877d.a1 calls 122-126):
            // unknown Index name fails 0x80040E35 (DB_E_NOINDEX, SQLState 3800, NativeError -544343420, HelpContext 5003015)
            // on IID_IRowsetCurrentIndex and leaves Index unchanged.
            providerError = AdoSqlErrors.IndexNotInTable(indexName);
            return false;
        }
        if (!string.Equals(logical.Name, indexName, StringComparison.Ordinal))
        {
            refusal = Failure.NotModelled(
                "NotModelled.AdoTableDirectIndexCase",
                $"Case-variant Recordset.Index '{indexName}' (catalog name '{logical.Name}') is not recorded");
            return false;
        }

        PrivateOverlay? overlay = _session.Transactions.OverlayOf(_session.Cache);
        ulong extent = PageAllocator.ExtentOf(_session.Cache, _session.PageCount, overlay);
        using TableCursor? cursor = TableCursor.Open(
            new PageSource(_session.Cache, overlay),
            _session.Format,
            _table,
            extent,
            0,
            out TraversalFailure? tf);
        if (cursor is null)
        {
            refusal = Failure.NotImplemented($"Recordset.Index cursor open failed for '{tableName}': {tf?.Predicate}");
            return false;
        }
        IndexRefusal setRef = cursor.SetIndex(indexName);
        if (setRef != IndexRefusal.None)
        {
            refusal = Failure.NotImplemented($"Recordset.Index '{indexName}' failed: {setRef} {cursor.LastTraversalFailure?.Predicate}");
            return false;
        }

        var newRowIds = new List<RowId>();
        var newRowIdToIndex = new Dictionary<RowId, int>();
        if (!cursor.Eof)
        {
            do
            {
                if (cursor.CurrentRow is { } rid)
                {
                    newRowIdToIndex[rid] = newRowIds.Count;
                    newRowIds.Add(rid);
                }
            }
            while (cursor.MoveNext() == MoveOutcome.Moved);
            if (cursor.LastTraversalFailure is { } walkFail)
            {
                refusal = Failure.NotImplemented($"Recordset.Index '{indexName}' walk failed: {walkFail.Predicate}");
                return false;
            }
        }

        DisposeOriginalSnapshot();
        DisposeFetchedRow();
        _membership.DisposeLazyReader();
        _rowIds.Clear();
        _rowIds.AddRange(newRowIds);
        _rowDepths.Clear();
        for (int i = 0; i < newRowIds.Count; i++)
        {
            _rowDepths.Add(0);
        }
        _deletedTombstones.Clear();
        _deletedCurrent = false;
        _removedFromMembership = false;
        _deletedAtDepth = -1;
        _failedDelete = false;
        _recordStatus = 0;
        _activeIndexName = indexName;
        _activeLogicalIndex = logical;
        _activePhysicalIndex = physical;
        _rowIdToIndex = newRowIdToIndex;
        _currentIndex = newRowIds.Count > 0 ? 0 : -1;
        return true;
    }

    /// <summary>
    /// Seek on the active <c>adCmdTableDirect</c> index using CalcDb's single ISAM <see cref="TableCursor.Seek"/>
    /// (evidence/r-q85-ready-gate/ado-tabledirect-index-seek-and-absolutepage-accdb, c092001e29.a1 seq 98-121;
    /// evidence/r-q93-ready-gate/ado-tabledirect-seek-conflict-and-persist-bytes-accdb, 0102a9877d.a1 calls 38-72, 82-116).
    /// Admits all six <c>SeekEnum</c> modes (<c>1=FirstEQ</c>, <c>2=LastEQ</c>, <c>4=AfterEQ</c>, <c>8=After</c>,
    /// <c>16=BeforeEQ</c>, <c>32=Before</c>) with by-value <c>VT_I4</c> on a single-column ascending <c>LONG</c> index
    /// or by-value <c>VT_BSTR</c> on a single-column ascending <c>TEXT</c> index (unique or non-unique); refuses
    /// unrecorded seek options, multi-column/descending/SAFEARRAY/ByRef keys, and other index/key types by name.
    /// </summary>
    public bool TrySeekIndex(nint keyArg, int seekOption, out bool found, out int foundIndex, out Failure? refusal)
    {
        found = false;
        foundIndex = -1;
        refusal = null;
        string tableName = _heldTables.Length > 0 ? _heldTables[0] : "";
        if (_activeIndexName is null || _activeLogicalIndex is null || _activePhysicalIndex is null)
        {
            refusal = Failure.NotModelled(
                "NotModelled.AdoTableDirectSeekNoIndex",
                "Recordset.Seek before setting Recordset.Index is not recorded");
            return false;
        }
        SeekOperator? op = seekOption switch
        {
            1 => SeekOperator.Equal,          // adSeekFirstEQ
            2 => SeekOperator.Equal,          // adSeekLastEQ (resolved to last duplicate below)
            4 => SeekOperator.GreaterOrEqual, // adSeekAfterEQ
            8 => SeekOperator.Greater,        // adSeekAfter
            16 => SeekOperator.LessOrEqual,   // adSeekBeforeEQ (lands on first matching duplicate)
            32 => SeekOperator.Less,          // adSeekBefore
            _ => null,
        };
        if (op is null)
        {
            refusal = Failure.NotModelled(
                "NotModelled.AdoTableDirectSeekOption",
                $"Recordset.Seek with SeekOption={seekOption} is not recorded (only SeekEnum 1, 2, 4, 8, 16, 32 are recorded)");
            return false;
        }
        if (_activePhysicalIndex.Columns.Count != 1)
        {
            refusal = Failure.NotModelled(
                "NotModelled.AdoTableDirectSeekMultiColumn",
                $"Recordset.Seek on {_activePhysicalIndex.Columns.Count}-column index '{_activeIndexName}' is not recorded (only single-column Long/Text index is recorded)");
            return false;
        }
        if (!_activePhysicalIndex.Columns[0].Ascending)
        {
            refusal = Failure.NotModelled(
                "NotModelled.AdoTableDirectSeekDescending",
                $"Recordset.Seek on descending index '{_activeIndexName}' is not recorded");
            return false;
        }
        ColumnDescriptor? keyCol = _table.Columns.FirstOrDefault(c => c.PhysicalNumber == _activePhysicalIndex.Columns[0].PhysicalNumber);
        if (keyCol is not { TypeCode: NativeTypes.Text or NativeTypes.Long })
        {
            refusal = Failure.NotModelled(
                "NotModelled.AdoTableDirectSeekKeyType",
                $"Recordset.Seek on index '{_activeIndexName}' with native column type {keyCol?.TypeCode} is not recorded (only Long and Text indexes are recorded)");
            return false;
        }
        if (keyArg == 0 || TypedCall.IsMissing(Args.Cell(keyArg)))
        {
            refusal = Failure.NotModelled(
                "NotModelled.AdoTableDirectSeekArg",
                "Recordset.Seek with missing KeyValues argument is not recorded");
            return false;
        }
        NativeVariant* cell = Args.Cell(keyArg);
        VarType rawVt = (VarType)cell->Vt;
        if ((rawVt & VarType.ByRef) != 0)
        {
            refusal = Failure.NotModelled(
                "NotModelled.AdoTableDirectSeekByRef",
                $"Recordset.Seek with ByRef KeyValues ({rawVt}) is not recorded");
            return false;
        }
        if ((rawVt & VarType.Array) != 0)
        {
            refusal = Failure.NotModelled(
                "NotModelled.AdoTableDirectSeekKeyArray",
                $"Recordset.Seek with SAFEARRAY KeyValues ({rawVt}) is not recorded");
            return false;
        }
        KeyValue keyValue;
        if (keyCol.TypeCode == NativeTypes.Text && rawVt == VarType.Bstr)
        {
            string text = cell->Pointer == 0 ? "" : Bstrs.Chars(cell->Pointer).ToString();
            keyValue = KeyValue.OfText(text.AsMemory());
        }
        else if (keyCol.TypeCode == NativeTypes.Long && rawVt == VarType.I4)
        {
            keyValue = new KeyValue(KeyValueKind.Integer, Integer: (int)cell->Int64);
        }
        else
        {
            refusal = Failure.NotModelled(
                "NotModelled.AdoTableDirectSeekKeyType",
                $"Recordset.Seek with {rawVt} KeyValues on column type {keyCol.TypeCode} is not recorded (only VT_BSTR on Text and VT_I4 on Long are recorded)");
            return false;
        }

        PrivateOverlay? overlay = _session.Transactions.OverlayOf(_session.Cache);
        ulong extent = PageAllocator.ExtentOf(_session.Cache, _session.PageCount, overlay);
        using TableCursor? cursor = TableCursor.Open(
            new PageSource(_session.Cache, overlay),
            _session.Format,
            _table,
            extent,
            0,
            out TraversalFailure? tf);
        if (cursor is null)
        {
            refusal = Failure.NotImplemented($"Recordset.Seek cursor open failed for '{tableName}': {tf?.Predicate}");
            return false;
        }
        IndexRefusal setRef = cursor.SetIndex(_activeIndexName);
        if (setRef != IndexRefusal.None)
        {
            refusal = Failure.NotImplemented($"Recordset.Seek SetIndex('{_activeIndexName}') failed: {setRef} {cursor.LastTraversalFailure?.Predicate}");
            return false;
        }

        ReadOnlySpan<SeekKey> keys = [new SeekKey(keyValue)];
        IndexRefusal seekRef = cursor.Seek(op.Value, keys, out bool matched);
        if (seekRef != IndexRefusal.None)
        {
            refusal = seekRef == IndexRefusal.SortOrderNotModelled
                ? Failure.NotModelled("NotModelled.SortOrder", "ADO Recordset.Seek on a Text index sort order outside General/General-Legacy/General-97 is not modelled")
                : Failure.NotImplemented($"Recordset.Seek failed: {seekRef} {cursor.LastTraversalFailure?.Predicate}");
            return false;
        }
        _hasSeeked = true;
        if (seekOption == 2 && matched)
        {
            // adSeekLastEQ (2): advance to the final matching duplicate (0102a9877d.a1 calls 43-45, 86-89).
            IndexRefusal afterRef = cursor.Seek(SeekOperator.Greater, keys, out bool hasAfter);
            if (afterRef != IndexRefusal.None)
            {
                refusal = afterRef == IndexRefusal.SortOrderNotModelled
                    ? Failure.NotModelled("NotModelled.SortOrder", "ADO Recordset.Seek on a Text index sort order outside General/General-Legacy/General-97 is not modelled")
                    : Failure.NotImplemented($"Recordset.Seek LastEQ upper-bound failed: {afterRef} {cursor.LastTraversalFailure?.Predicate}");
                return false;
            }
            MoveOutcome tailMove = hasAfter ? cursor.MovePrevious() : cursor.MoveLast();
            if (tailMove != MoveOutcome.Moved)
            {
                refusal = Failure.NotImplemented($"Recordset.Seek LastEQ tail move failed: {tailMove} {cursor.LastTraversalFailure?.Predicate}");
                return false;
            }
        }
        if (!matched)
        {
            // evidence/r-q85-ready-gate/ado-tabledirect-index-seek-and-absolutepage-accdb (c092001e29.a1 seq 104-106),
            // evidence/r-q93-ready-gate/ado-tabledirect-seek-conflict-and-persist-bytes-accdb (0102a9877d.a1 calls 46-48, 58-60, 70-72, 102-104, 111-116):
            // Seek miss across all SeekEnum modes positions at EOF (BOF=False, EOF=True).
            DisposeFetchedRow();
            found = false;
            foundIndex = -1;
            _currentIndex = -1;
            return true;
        }
        if (cursor.CurrentRow is not { } hitRow || _rowIdToIndex is null || !_rowIdToIndex.TryGetValue(hitRow, out int idx))
        {
            refusal = Failure.NotImplemented($"Recordset.Seek matched row missing from TableDirect keyset on '{_activeIndexName}'");
            return false;
        }
        found = true;
        foundIndex = idx;
        DisposeFetchedRow();
        TrySeek(idx, out _);
        ClearRecordStatusOnNavigate();
        return true;
    }

    /// <summary>
    /// Remove a row deleted through this same server keyset when the cursor moves away from it
    /// (r-oledb-odbc/rowlife-clone-delete-requery #24-40: MoveNext lands on next live row, MovePrevious skips deleted row,
    /// RecordCount decreases by 1). Returns true when the row at <see cref="CurrentIndex"/> was removed.
    /// </summary>
    public bool ConsumeDeletedCurrent()
    {
        if (!_deletedCurrent)
        {
            return false;
        }
        int removedIndex = -1;
        if (!_removedFromMembership && _currentIndex >= 0 && _currentIndex < _rowIds.Count)
        {
            removedIndex = _currentIndex;
            RowId removedRowId = _rowIds[_currentIndex];
            _membership.PendingDeletedRows.Remove(removedRowId);
            if (_deletedAtDepth > 0)
            {
                // W-09 / R-ADO-1 ADO-TXN: retain a tombstone while an explicit transaction is active
                // so RollbackTrans restores the deleted RowId into _rowIds in exact order.
                _deletedTombstones.Add(new DeletedKeysetRow(_currentIndex, removedRowId, _rowDepths[_currentIndex], _deletedAtDepth));
            }
            _rowIds.RemoveAt(_currentIndex);
            _rowDepths.RemoveAt(_currentIndex);
            _hasKeysetShapeMutated = true;
        }
        DisposeOriginalSnapshot();
        DisposeFetchedRow();
        ClearAppendChunkState();
        _deletedCurrent = false;
        _removedFromMembership = false;
        _deletedAtDepth = -1;
        _failedDelete = false;
        _pendingDateTime2BstrColumns?.Clear();
        _recordStatus = 0;
        _currentIndex = -1;
        if (removedIndex >= 0)
        {
            _membership.NotifyPeerRowRemovedAt(this, removedIndex);
        }
        return true;
    }

    public int KeysetCount
    {
        get
        {
            _membership.EnsureFullyPopulated(out _);
            return _rowIds.Count;
        }
    }

    /// <summary>
    /// True when the current row was deleted via this keyset and has not yet been removed from <see cref="_rowIds"/>
    /// by <see cref="ConsumeDeletedCurrent"/> (<c>44e0dc019b.a1</c> calls 213-214, 586-587: <c>RecordCount</c>
    /// immediately reflects the deletion before navigation).
    /// </summary>
    public bool HasUnconsumedDeletedCurrent => _deletedCurrent && !_removedFromMembership;

    /// <summary>Snapshot unconsumed self-deleted row state so a failed Filter rebuild can restore it cleanly.</summary>
    public void SaveDeletedCurrentState(out int deletedIndex, out int deletedAtDepth, out int recordStatus)
    {
        deletedIndex = _currentIndex;
        deletedAtDepth = _deletedAtDepth;
        recordStatus = _recordStatus;
    }

    /// <summary>Restore unconsumed self-deleted row state after a failed or aborted scan (no _rowIds/peer mutation).</summary>
    public void RestoreDeletedCurrentState(int deletedIndex, int deletedAtDepth, int recordStatus)
    {
        DisposeOriginalSnapshot();
        DisposeFetchedRow();
        ClearAppendChunkState();
        _currentIndex = deletedIndex;
        _deletedCurrent = true;
        _removedFromMembership = false;
        _deletedAtDepth = deletedAtDepth;
        _failedDelete = false;
        _recordStatus = recordStatus;
    }

    public bool HasKeysetShapeMutated => _hasKeysetShapeMutated || _deletedCurrent;

    public bool TrySeek(int index, out Failure? failure)
    {
        failure = null;
        if (index < 0)
        {
            return false;
        }
        if (!_membership.EnsurePopulatedUpTo(index, out failure))
        {
            return false;
        }
        if (index >= _rowIds.Count)
        {
            return false;
        }
        if (index != _currentIndex)
        {
            DisposeOriginalSnapshot();
            DisposeFetchedRow();
            ClearAppendChunkState();
            if (_frame is null || _frame.Mode == EditMode.None)
            {
                _pendingDateTime2BstrColumns?.Clear();
            }
            _deletedCurrent = false;
            _removedFromMembership = false;
            _deletedAtDepth = -1;
            _failedDelete = false;
            _recordStatus = 0;
        }
        _currentIndex = index;
        return true;
    }

    public OwnedVariant? ReadValue(int ordinal, bool isClientCursor, out Failure? failure)
    {
        failure = null;
        if (_deletedCurrent && (_frame is null || _frame.Mode == EditMode.None))
        {
            // r-oledb-odbc/rowlife-clone-delete-requery #26: reading a field on a self-deleted row fails 0x80040E23 / 5000000.
            failure = AdoSqlErrors.SelfDeletedRow().ComFailure;
            return null;
        }
        if (_failedAddPut && _frame is { Mode: EditMode.AddNew })
        {
            if (_failedAddPutRead && _failedAddPutIsNumeric)
            {
                // evidence/r-dec-read/{accdb,mdb}-{ado-put,daofield-ado-put} (calls 80/89/93/102/106, 48/57/61/...):
                // reading any field after a poisoned Numeric AddNew put was read back fails ACE 0x80004005 on IID_IRowset.
                failure = AdoSqlErrors.AceUnspecifiedErrorOnRowset().ComFailure;
                return null;
            }
            if (ordinal == _failedAddPutOrdinal)
            {
                // r-fix-wire-ado/ado-write-values-text-binary #381, #420, #491, #978;
                // evidence/r-dec-read/{accdb,mdb}-{ado-put,daofield-ado-put} (calls 76 / 44):
                // reading back a field whose put poisoned AddNew returns VT_EMPTY.
                _failedAddPutRead = true;
                return OwnedVariant.Empty();
            }
        }
        AdoFieldDescriptor desc = _columns[ordinal];
        if (desc.MetadataRefusal is { } metaRefusal)
        {
            failure = metaRefusal;
            return null;
        }
        ColumnDescriptor col = _columnMap[ordinal];
        bool editing = _frame is not null && _frame.Mode != EditMode.None;
        if (editing && _chunkFailedOddMemo is not null && _chunkFailedOddMemo.Contains(ordinal))
        {
            failure = Failure.NotModelled(
                "NotModelled.AdoFieldAppendChunkArg",
                $"Field.Value/ActualSize read on Memo column '{col.Name}' during AddNew after a failed odd-byte UI1 AppendChunk is not recorded");
            return null;
        }
        if (!editing && !isClientCursor && IsOptimisticKeyset)
        {
            if (TryReadBufferedFetchedVariant(ordinal, out OwnedVariant? bufferedVal))
            {
                return bufferedVal;
            }
        }
        if (!editing && col.TypeCode is NativeTypes.Text or NativeTypes.Memo)
        {
            // D-STRING-1 / RQ-PERF-01 (perf-text-borrowed-consumers): decode borrowed Text/Memo bytes directly into BSTR.
            TextFieldRead text = ReadStoredText(col);
            if (text.HasText)
            {
                return AdoFieldValues.FromTextRead(text, desc, isClientCursor, out failure);
            }
            if (!text.Result.Succeeded)
            {
                failure = MapReadFailure(text.Result);
                return null;
            }
            return AdoFieldValues.FromNative(text.Result.Value, desc, isClientCursor, out failure);
        }
        FieldResult raw = editing
            ? _frame!.Read(col)
            : ReadStored(col);
        if (!raw.Succeeded)
        {
            failure = MapReadFailure(raw);
            return null;
        }
        if (col.TypeCode == NativeTypes.Complex)
        {
            return SelectRowSource.ReadComplexFieldValue(_session, desc, raw.Value, out failure);
        }
        if (!isClientCursor && !editing && col.TypeCode == NativeTypes.ExtendedDateTime
            && TryFailServerDateTime2Read(ordinal, desc, raw.Value, out failure))
        {
            return null;
        }
        return AdoFieldValues.FromNative(raw.Value, desc, isClientCursor, out failure);
    }

    public CallResult ReadCallResult(int ordinal, bool isClientCursor, out Failure? failure)
    {
        failure = null;
        if (_deletedCurrent && (_frame is null || _frame.Mode == EditMode.None))
        {
            failure = AdoSqlErrors.SelfDeletedRow().ComFailure;
            return default;
        }
        if (_failedAddPut && _frame is { Mode: EditMode.AddNew })
        {
            if (_failedAddPutRead && _failedAddPutIsNumeric)
            {
                failure = AdoSqlErrors.AceUnspecifiedErrorOnRowset().ComFailure;
                return default;
            }
            if (ordinal == _failedAddPutOrdinal)
            {
                _failedAddPutRead = true;
                return CallResult.OfScalar(VarType.Empty, 0);
            }
        }
        AdoFieldDescriptor desc = _columns[ordinal];
        if (desc.MetadataRefusal is { } metaRefusal)
        {
            failure = metaRefusal;
            return default;
        }
        ColumnDescriptor col = _columnMap[ordinal];
        bool editing = _frame is not null && _frame.Mode != EditMode.None;
        if (editing && _chunkFailedOddMemo is not null && _chunkFailedOddMemo.Contains(ordinal))
        {
            failure = Failure.NotModelled(
                "NotModelled.AdoFieldAppendChunkArg",
                $"Field.Value read on Memo column '{col.Name}' during AddNew after a failed odd-byte UI1 AppendChunk is not recorded");
            return default;
        }
        if (!editing && !isClientCursor && IsOptimisticKeyset)
        {
            if (TryReadBufferedFetchedVariant(ordinal, out OwnedVariant? bufferedVal))
            {
                return CallResult.Of(bufferedVal!);
            }
        }
        if (!editing && col.TypeCode is NativeTypes.Text or NativeTypes.Memo)
        {
            // D-STRING-1 / RQ-PERF-01 (perf-text-borrowed-consumers): decode borrowed Text/Memo bytes directly into inline owned BSTR.
            TextFieldRead text = ReadStoredText(col);
            if (text.HasText)
            {
                return AdoFieldValues.CallResultFromTextRead(text, desc, isClientCursor, out failure);
            }
            if (!text.Result.Succeeded)
            {
                failure = MapReadFailure(text.Result);
                return default;
            }
            return AdoFieldValues.CallResultFromNative(text.Result.Value, desc, isClientCursor, out failure);
        }
        FieldResult raw = editing
            ? _frame!.Read(col)
            : ReadStored(col);
        if (!raw.Succeeded)
        {
            failure = MapReadFailure(raw);
            return default;
        }
        if (col.TypeCode == NativeTypes.Complex)
        {
            OwnedVariant? cx = SelectRowSource.ReadComplexFieldValue(_session, desc, raw.Value, out failure);
            return cx is null ? default : CallResult.Of(cx);
        }
        if (!isClientCursor && !editing && col.TypeCode == NativeTypes.ExtendedDateTime
            && TryFailServerDateTime2Read(ordinal, desc, raw.Value, out failure))
        {
            return default;
        }
        return AdoFieldValues.CallResultFromNative(raw.Value, desc, isClientCursor, out failure);
    }

    private bool IsOptimisticKeyset => _frame is not null && !_lockPessimistic && _session.Profile.Format != FileFormat.Jet4;

    private bool IsRecordedOptimisticSelectKeyset => _frame is not null && !_lockPessimistic && !_fromTable && !_fromSavedQuery;

    public void InvalidateFetchedRow() => DisposeFetchedRow();

    private bool TryFailServerDateTime2Read(int ordinal, AdoFieldDescriptor desc, NativeValue rawValue, out Failure? failure)
    {
        failure = null;
        if (_corruptDateTime2ReadOrdinals is { } prior && prior.Contains(ordinal))
        {
            // evidence/r-q87-ready-gate/dao-readback-corrupt-dt2-and-indexed-ado-dt2-accdb (1f7121b281.a1 #160-#174):
            // the non-ASCII DATETIME2 row is the last row of the keyset; subsequent reads after 0x80040E39 on KeysetRowSource are not recorded.
            failure = Failure.NotModelled(
                "NotModelled.AdoKeysetCorruptDateTime2AfterError",
                $"ADO server keyset read of DATETIME2 column '{desc.Name}' after a prior 0x80040E39 read failure is not recorded");
            return true;
        }
        if (rawValue.Kind == NativeKind.Null)
        {
            return false;
        }
        if (rawValue.Kind == NativeKind.ExtendedDateTime
            && rawValue.Bytes is { Length: ExtendedDateTimeCodec.PayloadBytes } dt2Bytes
            && !ExtendedDateTimeCodec.TryDecode(dt2Bytes, out _))
        {
            if (IsRecordedOptimisticSelectKeyset)
            {
                // evidence/r-q87-ready-gate/dao-readback-corrupt-dt2-and-indexed-ado-dt2-accdb (1f7121b281.a1 #160-#169):
                // Server Keyset (2, 1, 3) fails 0x80040E39 (ACE 3049, NativeError=-78972086, SQLState="3049", helpContext=5003049).
                (_corruptDateTime2ReadOrdinals ??= []).Add(ordinal);
                failure = AdoSqlErrors.DateTime2CorruptReadFailure().ComFailure;
                return true;
            }
            failure = Failure.NotModelled(
                "NotModelled.AdoCorruptDateTime2Read",
                $"ADO server keyset read of non-ASCII DATETIME2 column '{desc.Name}' is only recorded on updatable (2, 1, 3) SQL SELECT cursors");
            return true;
        }
        return false;
    }

    internal bool TryReadDateTime2ActualSize(int ordinal, out int actualSize, out Failure? failure)
    {
        actualSize = 0;
        failure = null;
        if (_corruptDateTime2ReadOrdinals is { } prior && prior.Contains(ordinal))
        {
            failure = Failure.NotModelled(
                "NotModelled.AdoCorruptDateTime2ActualSize",
                $"Field.ActualSize on server keyset DATETIME2 column '{_columns[ordinal].Name}' after a prior 0x80040E39 failure is not recorded");
            return false;
        }
        ColumnDescriptor col = _columnMap[ordinal];
        bool editing = _frame is not null && _frame.Mode != EditMode.None;
        FieldResult raw = editing ? _frame!.Read(col) : ReadStored(col);
        if (!raw.Succeeded)
        {
            failure = MapReadFailure(raw);
            return false;
        }
        if (raw.Value.Kind == NativeKind.Null)
        {
            actualSize = 0;
            return true;
        }
        if (raw.Value.Kind == NativeKind.ExtendedDateTime
            && raw.Value.Bytes is { Length: ExtendedDateTimeCodec.PayloadBytes } dt2Bytes
            && !ExtendedDateTimeCodec.TryDecode(dt2Bytes, out _))
        {
            if (IsRecordedOptimisticSelectKeyset)
            {
                // evidence/r-q87-ready-gate/dao-readback-corrupt-dt2-and-indexed-ado-dt2-accdb (1f7121b281.a1 #159):
                // Server Keyset (2, 1, 3) Field.ActualSize returns 42 on a non-ASCII 42-byte DBTIMESTAMP payload without error.
                actualSize = ExtendedDateTimeCodec.PayloadBytes;
                return true;
            }
            failure = Failure.NotModelled(
                "NotModelled.AdoCorruptDateTime2ActualSize",
                $"Field.ActualSize on non-ASCII DATETIME2 column '{_columns[ordinal].Name}' is only recorded on Forward-Only and (2, 1, 3) Keyset SQL SELECT cursors");
            return false;
        }
        actualSize = ExtendedDateTimeCodec.PayloadBytes;
        return true;
    }

    public OwnedVariant? ReadOriginalValue(int ordinal, bool isClientCursor, out Failure? failure)
    {
        failure = null;
        if (_originalSnapshot is not null)
        {
            if (_originalSnapshot[ordinal] is { } snapVal)
            {
                return AdoFieldValues.Clone(snapVal);
            }
            failure = Failure.NotModelled(
                "NotModelled.AdoStaleConflictOriginalValue",
                $"Field.OriginalValue on column '{_columns[ordinal].Name}' (type {_columnMap[ordinal].TypeCode}) during a stale-fetched optimistic conflict is not modelled");
            return null;
        }
        if (!isClientCursor && IsOptimisticKeyset && TryReadBufferedFetchedVariant(ordinal, out OwnedVariant? bufferedOrig))
        {
            return bufferedOrig;
        }
        if (_deletedCurrent)
        {
            failure = AdoSqlErrors.SelfDeletedRow().ComFailure;
            return null;
        }
        AdoFieldDescriptor desc = _columns[ordinal];
        if (desc.MetadataRefusal is { } metaRefusal)
        {
            failure = metaRefusal;
            return null;
        }
        ColumnDescriptor col = _columnMap[ordinal];
        if (col.TypeCode is NativeTypes.Text or NativeTypes.Memo)
        {
            TextFieldRead text = ReadStoredText(col);
            if (text.HasText)
            {
                return AdoFieldValues.FromTextRead(text, desc, isClientCursor, out failure);
            }
            if (!text.Result.Succeeded)
            {
                failure = MapReadFailure(text.Result);
                return null;
            }
            return AdoFieldValues.FromNative(text.Result.Value, desc, isClientCursor, out failure);
        }
        FieldResult raw = ReadStored(col);
        if (!raw.Succeeded)
        {
            failure = MapReadFailure(raw);
            return null;
        }
        if (col.TypeCode == NativeTypes.Complex)
        {
            return SelectRowSource.ReadComplexFieldValue(_session, desc, raw.Value, out failure);
        }
        return AdoFieldValues.FromNative(raw.Value, desc, isClientCursor, out failure);
    }

    public bool TryWriteValue(
        int ordinal,
        nint rawArg,
        in Guid errorIid,
        out MappedProviderError? providerError,
        out Failure? refusal)
    {
        providerError = null;
        refusal = null;
        if (_frame is null)
        {
            refusal = Failure.NotImplemented("Field.Value put on a non-updatable keyset cursor");
            return false;
        }
        ColumnDescriptor col = _columnMap[ordinal];
        if (col.IsAutoNumber)
        {
            if (_frame.Mode == EditMode.AddNew)
            {
                // Finding #7: no ADO record covers assigning an AutoNumber field during AddNew.
                refusal = Failure.NotModelled(
                    "NotModelled.AdoAutoNumberAddNew",
                    $"Assigning AutoNumber field '{col.Name}' during Recordset.AddNew has no retained ADO record");
                return false;
            }
            // r-ado-1b/fields-assign-conversion #194: assigning AutoNumber on existing row fails 5003164 before Edit.
            providerError = AdoSqlErrors.FieldCannotBeUpdated();
            return false;
        }

        NativeVariant incoming = ByRefValues.Dereference((NativeVariant*)rawArg);
        if (!IsRecordedAssignPair(incoming.Type, col.TypeCode))
        {
            // Finding #5: restrict (incoming VarType, target ColumnType) conversions to pairs observed in retained ADO records.
            refusal = Failure.NotModelled(
                "NotModelled.AdoAssignConversion",
                $"Field.Value assignment of {incoming.Type} into column '{col.Name}' (type {col.TypeCode}) is not recorded");
            return false;
        }
        if (col.TypeCode == NativeTypes.ExtendedDateTime && incoming.Type == VarType.Date)
        {
            // evidence/r-q87-ready-gate/dao-readback-corrupt-dt2-and-indexed-ado-dt2-accdb (1f7121b281.a1 #47-#67,
            // after-ado-close page 49 IX_D & page 51): ADO (2, 1, 3) SQL SELECT AddNew/Update VT_DATE into a single
            // single-column non-unique ascending indexed DATETIME2 column stores the raw 42-byte DBTIMESTAMP and
            // indexes it with the standard 55-byte chunk key. Unrecorded indexed neighbours (non-(2,1,3) cursors,
            // existing-row Edit, UNIQUE, DESC, composite, or multiple indexes on the column) stay refused by name.
            int matchingIndexes = 0;
            foreach (PhysicalIndex idx in _table.PhysicalIndexes)
            {
                foreach (IndexColumn ic in idx.Columns)
                {
                    if (ic.PhysicalNumber == col.PhysicalNumber)
                    {
                        matchingIndexes++;
                        bool recordedIndexedAddNew = IsRecordedOptimisticSelectKeyset
                            && _frame.Mode == EditMode.AddNew
                            && matchingIndexes == 1
                            && idx.Columns.Count == 1
                            && ic.Ascending
                            && !idx.Unique(_session.Format.IndexDescriptor);
                        if (!recordedIndexedAddNew)
                        {
                            refusal = Failure.NotModelled(
                                "NotModelled.AdoIndexedDateTime2Put",
                                $"Field.Value assignment of Date into indexed DATETIME2 column '{col.Name}' (mode={_frame.Mode}, optSelect={IsRecordedOptimisticSelectKeyset}, idxCount={matchingIndexes}, cols={idx.Columns.Count}, asc={ic.Ascending}, unique={idx.Unique(_session.Format.IndexDescriptor)}) is not recorded");
                            return false;
                        }
                    }
                }
            }
        }

        if ((_chunkBinary is not null && _chunkBinary.ContainsKey(ordinal))
            || (_chunkText is not null && _chunkText.ContainsKey(ordinal))
            || (_chunkNull is not null && _chunkNull.Contains(ordinal))
            || (_chunkEmpty is not null && _chunkEmpty.Contains(ordinal))
            || (_chunkEmptyBstr is not null && _chunkEmptyBstr.Contains(ordinal))
            || (_chunkFailedOddMemo is not null && _chunkFailedOddMemo.Contains(ordinal)))
        {
            refusal = Failure.NotModelled(
                "NotModelled.AdoFieldPutAfterAppendChunk",
                $"Field.Value assignment on '{col.Name}' after Field.AppendChunk in the same edit is not recorded");
            return false;
        }
        bool startedImplicitEdit = false;
        if (_frame.Mode == EditMode.None)
        {
            if (!TryAcquireExternalEditLockForCurrentRow(out providerError))
            {
                DisposeFetchedRow();
                return false;
            }
            EditOutcome editRes = _frame.Edit();
            if (!editRes.Succeeded)
            {
                ReleaseExternalEditLock(transferToTransaction: false);
                DisposeFetchedRow();
                MapEditOutcome(editRes, isAccdbOptimistic: IsOptimisticKeyset, out providerError, out refusal);
                return false;
            }
            _recordStatus = 0;
            bool staleFetched = false;
            if (IsOptimisticKeyset
                && _fetchedRowIndex == _currentIndex
                && _currentIndex >= 0
                && _currentIndex < _rowIds.Count
                && _fetchedRowId == _rowIds[_currentIndex]
                && _fetchedRawRow is not null)
            {
                staleFetched = !TryRowBytesEqual(_fetchedRowId, _fetchedRawRow.AsSpan(0, _fetchedRawRowLen));
            }
            _staleFetchedConflict = staleFetched;
            if (staleFetched && _fetchedRawRow is not null)
            {
                CaptureOriginalSnapshotFromFetchedBytes(_fetchedRawRow.AsSpan(0, _fetchedRawRowLen));
            }
            else
            {
                CaptureOriginalSnapshot(fromFrame: false);
            }
            _pendingDateTime2BstrColumns?.Clear();
            startedImplicitEdit = true;
        }

        if (_frame.Mode == EditMode.AddNew && _failedAddPut)
        {
            if (_failedAddPutRead)
            {
                if (_failedAddPutIsNumeric)
                {
                    // evidence/r-dec-read/{accdb,mdb}-{ado-put,daofield-ado-put} (calls 79/85/88/92/98/101/105, 47/53/56/60/...):
                    // writing any field after a poisoned Numeric AddNew put was read back fails Provider 0x80004005.
                    providerError = AdoSqlErrors.UnspecifiedErrorOn(errorIid);
                    return false;
                }
                refusal = Failure.NotModelled(
                    "NotModelled.AdoPoisonedAddPutAfterRead",
                    $"Field.Value put on '{col.Name}' after reading back a poisoned AddNew field has no retained ADO record");
                return false;
            }
            // r-wire/ado-write-values #274-#383: after an engine put failure (such as 5004043) poisons an AddNew
            // buffer, client-side conversion failures (such as non-hex VT_BSTR on FOle #383) still surface Provider
            // 0x80040E21 (helpContext 1240640, Field IID), while recorded post-poison puts that pass client conversion
            // fail ACE 3020 "Update or CancelUpdate without AddNew or Edit." on IID_IRowset ({0C733A7C-...}).
            if (col.TypeCode is NativeTypes.Binary or NativeTypes.Ole && incoming.Type == VarType.Bstr)
            {
                if (!TryCoerceToBinaryVariant(col.TypeCode, in incoming, out OwnedVariant? discarded))
                {
                    providerError = AdoSqlErrors.MultipleStepOn(errorIid);
                    return false;
                }
                discarded?.Dispose();
                providerError = AdoSqlErrors.UpdateWithoutAddNewOrEditOnRowset();
                return false;
            }
            if ((col.TypeCode == NativeTypes.Long && incoming.Type == VarType.I4)
                || (col.TypeCode is NativeTypes.Text or NativeTypes.Memo && incoming.Type == VarType.Bstr)
                || (col.TypeCode is NativeTypes.Binary or NativeTypes.Ole && incoming.Type == (VarType.Array | VarType.UI1)))
            {
                providerError = AdoSqlErrors.UpdateWithoutAddNewOrEditOnRowset();
                return false;
            }
            refusal = Failure.NotModelled(
                "NotModelled.AdoPoisonedAddPutConversion",
                $"Field.Value put of {incoming.Type} into '{col.Name}' (type {col.TypeCode}) on a poisoned AddNew buffer has no retained ADO record");
            return false;
        }

        if (col.TypeCode == NativeTypes.Text
            && incoming.Type == VarType.Bstr
            && incoming.Pointer != 0
            && ((*(uint*)(incoming.Pointer - 4)) & 1) != 0)
        {
            // r-fix-wire-ado/ado-write-values-text-binary #340, #372, #404: odd-byte BSTR on FText fails
            // ACE engine 0x80040E21 ("Number of bytes of a UNICODE string is not even.") and poisons AddNew.
            if (startedImplicitEdit)
            {
                _frame.Discard();
                ReleaseExternalEditLock(transferToTransaction: false);
                DisposeOriginalSnapshot();
            }
            providerError = AdoSqlErrors.OddUnicodeStringLength();
            if (!startedImplicitEdit && _frame.Mode == EditMode.AddNew)
            {
                _failedAddPut = true;
                _failedAddPutOrdinal = ordinal;
                _failedAddPutRead = false;
            }
            return false;
        }

        OwnedVariant? tempConverted = null;
        NativeVariant effective = incoming;
        if (incoming.Type == VarType.Empty && col.TypeCode == NativeTypes.Long)
        {
            // r-ado-1b/fields-assign-conversion #44-45: VT_EMPTY into Long stores Null.
            effective = new NativeVariant { Vt = (ushort)VarType.Null };
        }
        else if (col.TypeCode == NativeTypes.ExtendedDateTime && incoming.Type == VarType.Bstr)
        {
            // r-q49-dt2-draftprops/dt2-ado-addnew-edit-accdb #42/#71/#80/#89/#120/#134/#148:
            // ACE OLE DB coerces BSTR puts on DATETIME2 (adDBTimeStamp=135) via VariantChangeTypeEx(..., VT_DATE),
            // failing Provider 0x80020005 "Type mismatch." for fractional seconds / out-of-range / non-dates while
            // accepting OLE-parseable strings like "0000-01-01 00:00:00".
            NativeVariant copy = incoming;
            tempConverted = OwnedVariant.ChangeType(&copy, VarType.Date, SessionLocale.Lcid, flags: 0, out _);
            if (tempConverted is null)
            {
                if (startedImplicitEdit)
                {
                    _frame.Discard();
                    ReleaseExternalEditLock(transferToTransaction: false);
                    DisposeOriginalSnapshot();
                }
                providerError = AdoSqlErrors.TypeMismatchOn(errorIid);
                return false;
            }
            effective = *tempConverted.Pointer;
        }
        else if (col.TypeCode is NativeTypes.Text or NativeTypes.Memo && incoming.Type != VarType.Bstr && incoming.Type != VarType.Null)
        {
            if (TryCoerceToTextVariant(col.TypeCode, in incoming, out tempConverted))
            {
                effective = *tempConverted!.Pointer;
            }
        }
        else if (col.TypeCode == NativeTypes.Numeric
            && col.NumericPrecision is > 0 and <= 28
            && col.NumericScale <= col.NumericPrecision
            && incoming.Type is VarType.Bstr or VarType.Currency)
        {
            // evidence/r-dec-read/{accdb,mdb}-ado-put (calls 23/27/36/40/49/53/62/66/75):
            // ADO server-cursor Field.Value accepts VT_BSTR and VT_CY on DECIMAL(p, s) (p <= 28), coercing to
            // VT_DECIMAL and failing ACE 3761 (0x80040E21, IID_IRowset) with AddNew poisoning on precision overflow.
            NativeVariant copy = incoming;
            tempConverted = OwnedVariant.ChangeType(&copy, VarType.Decimal, SessionLocale.Lcid, flags: 0, out _);
            if (tempConverted is not null)
            {
                DecimalValue dv = tempConverted.AsDecimal();
                UInt128 magnitude = ((UInt128)dv.High32 << 64) | dv.Low64;
                byte scale = dv.Scale;
                if (magnitude == 0)
                {
                    scale = col.NumericScale;
                }
                else
                {
                    while (scale > col.NumericScale && magnitude % 10 == 0)
                    {
                        magnitude /= 10;
                        scale--;
                    }
                }
                if (scale > col.NumericScale)
                {
                    tempConverted.Dispose();
                    if (startedImplicitEdit)
                    {
                        _frame.Discard();
                        ReleaseExternalEditLock(transferToTransaction: false);
                        DisposeOriginalSnapshot();
                    }
                    refusal = Failure.NotModelled(
                        "NotModelled.AdoNumericScale",
                        $"Server cursor adNumeric(131) assignment with fractional scale {scale} exceeding column NumericScale {col.NumericScale} (Precision {col.NumericPrecision}) is not recorded");
                    return false;
                }
                UInt128 limit = UInt128.One;
                for (int i = 0; i < col.NumericPrecision; i++)
                {
                    limit *= 10;
                }
                UInt128 maxBeforeScale = (limit - UInt128.One) / 10;
                bool overflow = false;
                while (scale < col.NumericScale)
                {
                    if (magnitude > maxBeforeScale)
                    {
                        overflow = true;
                        break;
                    }
                    magnitude *= 10;
                    scale++;
                }
                if (overflow || magnitude >= limit)
                {
                    tempConverted.Dispose();
                    if (startedImplicitEdit)
                    {
                        _frame.Discard();
                        ReleaseExternalEditLock(transferToTransaction: false);
                        DisposeOriginalSnapshot();
                    }
                    providerError = AdoSqlErrors.DecimalPrecisionTooSmall();
                    if (!startedImplicitEdit && _frame.Mode == EditMode.AddNew)
                    {
                        _failedAddPut = true;
                        _failedAddPutOrdinal = ordinal;
                        _failedAddPutRead = false;
                        _failedAddPutIsNumeric = true;
                    }
                    return false;
                }
                effective = *tempConverted.Pointer;
            }
        }
        else if (col.TypeCode is NativeTypes.Binary or NativeTypes.Ole && incoming.Type == VarType.Bstr)
        {
            if (TryCoerceToBinaryVariant(col.TypeCode, in incoming, out tempConverted))
            {
                effective = *tempConverted!.Pointer;
            }
        }

        EditOutcome assignRes;
        try
        {
            assignRes = _frame.Assign(col, in effective);
        }
        finally
        {
            tempConverted?.Dispose();
        }
        if (!assignRes.Succeeded)
        {
            if (startedImplicitEdit)
            {
                _frame.Discard();
                ReleaseExternalEditLock(transferToTransaction: false);
                DisposeOriginalSnapshot();
            }
            if (assignRes.Error is { } mutErr)
            {
                providerError = AdoEditErrors.MapAssignError(mutErr, in incoming, col, SessionLocale.Lcid, errorIid, out refusal);
            }
            else if (AdoEditErrors.TryMapOpenAssignError(assignRes.Open, in incoming, col, SessionLocale.Lcid, errorIid) is { } openErr)
            {
                providerError = openErr;
            }
            else
            {
                refusal = AdoEditErrors.MapOpen(assignRes.Open, assignRes.Detail);
            }
            // Finding #1 (r-oledb-odbc/update-errors #257-276; r-fix-wire-ado/ado-write-values-text-binary #490-493;
            // evidence/r-dec-read/{accdb,mdb}-daofield-ado-put calls 43-115):
            // An ACE engine put failure (e.g. 3163) or a Provider 0x80040E21 write failure on a Precision-38 Decimal
            // column inside AddNew poisons the pending add buffer so reading back returns VT_EMPTY and Update() fails.
            bool isNumericDraftAddPutFailure = col.TypeCode == NativeTypes.Numeric
                && col.NumericPrecision == 38
                && col.NumericScale == 0
                && providerError is { ErrorEntry.Number: AdoObject.HResultErrorsOccurred };
            if (!startedImplicitEdit && _frame.Mode == EditMode.AddNew
                && (providerError is { ErrorEntry.Source: AdoObject.AceEngineSource } || isNumericDraftAddPutFailure))
            {
                _failedAddPut = true;
                _failedAddPutOrdinal = ordinal;
                _failedAddPutRead = false;
                _failedAddPutIsNumeric = isNumericDraftAddPutFailure;
            }
            return false;
        }
        _chunkBinary?.Remove(ordinal);
        _chunkText?.Remove(ordinal);
        _chunkNull?.Remove(ordinal);
        _chunkEmpty?.Remove(ordinal);
        _chunkEmptyBstr?.Remove(ordinal);
        _chunkFailedOddMemo?.Remove(ordinal);
        (_directPutColumns ??= []).Add(ordinal);
        if (col.TypeCode == NativeTypes.ExtendedDateTime && incoming.Type == VarType.Bstr)
        {
            // r-q49-dt2-draftprops/dt2-ado-addnew-edit-accdb #134/#140: OLE-parseable BSTR put on DATETIME2 is
            // accepted in-buffer and cancelled via CancelUpdate(); committing it via Update() is refused by name.
            (_pendingDateTime2BstrColumns ??= []).Add(ordinal);
        }
        else if (col.TypeCode == NativeTypes.ExtendedDateTime && incoming.Type is VarType.Null or VarType.Date)
        {
            _pendingDateTime2BstrColumns?.Remove(ordinal);
        }
        return true;
    }

    /// <summary>
    /// Bounded (incoming <see cref="VarType"/>, target <see cref="NativeTypes"/>) assignment matrix recorded across
    /// <c>r-ado-1b/fields-assign-conversion</c>, <c>r-oledb-odbc/update-errors</c>,
    /// <c>r-fix-wire-ado/ado-write-values-numeric</c>, <c>r-fix-wire-ado/ado-write-values-text-binary</c>,
    /// <c>r-fix-wire-ado/ado-edit-fresh</c>, <c>r-ado-1b/edit-update-args</c>, and <c>r-ado-1b/values-keyset-conflict</c>.
    /// </summary>
    private static bool IsRecordedAssignPair(VarType vt, byte columnTypeCode) => columnTypeCode switch
    {
        NativeTypes.Boolean => vt is VarType.Bool or VarType.I4 or VarType.R8 or VarType.Bstr or VarType.Null,
        NativeTypes.Byte => vt is VarType.UI1 or VarType.I4 or VarType.Null,
        NativeTypes.Integer => vt is VarType.I2 or VarType.I4 or VarType.Null,
        NativeTypes.Long => vt is VarType.I4 or VarType.R8 or VarType.Bool or VarType.Bstr or VarType.Null or VarType.Empty,
        NativeTypes.Single => vt is VarType.R4 or VarType.R8 or VarType.Null,
        NativeTypes.Double => vt is VarType.R8 or VarType.R4 or VarType.Bool or VarType.Bstr or VarType.Null,
        NativeTypes.Currency => vt is VarType.Currency or VarType.R8 or VarType.Bstr or VarType.Null,
        NativeTypes.DateTime => vt is VarType.Date or VarType.I4 or VarType.R8 or VarType.Bstr or VarType.Null,
        NativeTypes.Text => vt is VarType.Bstr or VarType.I4 or VarType.R8 or VarType.Bool or VarType.Date or VarType.Currency or (VarType.Array | VarType.UI1) or VarType.Null,
        NativeTypes.Memo => vt is VarType.Bstr or VarType.I4 or VarType.Null,
        NativeTypes.Binary or NativeTypes.Ole => vt is (VarType.Array | VarType.UI1) or VarType.Bstr or VarType.Null,
        NativeTypes.Guid => vt is VarType.Bstr or VarType.Null,
        NativeTypes.Numeric => vt is VarType.Bstr or VarType.R8 or VarType.Currency,
        // r-q49-dt2-draftprops/dt2-ado-addnew-edit-accdb (312634245f.a2): VT_NULL + Update, VT_DATE + Update
        // (storing ACE OLE DB's 42-byte raw DBTIMESTAMP struct), failing BSTR 0x80020005, and OLE-parseable
        // BSTR + CancelUpdate are modelled.
        NativeTypes.ExtendedDateTime => vt is VarType.Bstr or VarType.Date or VarType.Null,
        _ => false,
    };

    /// <summary>
    /// Convert ADO-recorded non-BSTR values assigned to a Text or Memo field into a temporary BSTR variant before
    /// handing to <see cref="EditFrame.Assign"/> so <c>EditFrame</c> enforces length checks (3163) and owns the edit
    /// cell (r-ado-1b/fields-assign-conversion #49-75 for Text; #189-190 for Memo).
    /// </summary>
    private static bool TryCoerceToTextVariant(byte columnTypeCode, in NativeVariant incoming, out OwnedVariant? converted)
    {
        converted = null;
        if (columnTypeCode == NativeTypes.Text)
        {
            if (incoming.Type is VarType.I4 or VarType.R8 or VarType.Bool or VarType.Date or VarType.Currency)
            {
                NativeVariant copy = incoming;
                converted = OwnedVariant.ChangeType(&copy, VarType.Bstr, SessionLocale.Lcid, flags: 0, out _);
                return converted is not null;
            }
            if (incoming.Type == (VarType.Array | VarType.UI1) && incoming.Pointer != 0)
            {
                (int Lower, int Count)[] shape = SafeArrays.Shape(incoming.Pointer);
                if (shape.Length == 1 && (shape[0].Count & 1) == 0)
                {
                    // r-ado-1b/fields-assign-conversion #74-75: even-length 1-D byte array reinterprets as UTF-16LE code units.
                    int byteLen = shape[0].Count;
                    string text = byteLen == 0
                        ? ""
                        : new string(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, char>(
                            new ReadOnlySpan<byte>(SafeArrays.ElementPointer(incoming.Pointer, shape[0].Lower), byteLen)));
                    converted = OwnedVariant.FromText(text);
                    return true;
                }
            }
            return false;
        }
        if (columnTypeCode == NativeTypes.Memo && incoming.Type == VarType.I4)
        {
            // r-ado-1b/fields-assign-conversion #189-190: VT_I4 into Memo converts to BSTR.
            NativeVariant copy = incoming;
            converted = OwnedVariant.ChangeType(&copy, VarType.Bstr, SessionLocale.Lcid, flags: 0, out _);
            return converted is not null;
        }
        return false;
    }

    /// <summary>
    /// Convert ADO-recorded <c>VT_BSTR</c> puts into <see cref="NativeTypes.Binary"/> or <see cref="NativeTypes.Ole"/>:
    /// an even-length hex string (e.g. <c>"AB"</c>) decodes to bytes (<c>0xAB</c>;
    /// <c>r-fix-wire-ado/ado-write-values-text-binary</c> #980, #1204), while an odd-byte BSTR with valid UTF-16 hex
    /// prefix on <see cref="NativeTypes.Binary"/> (<c>410042</c>, 3 B; #1012) coerces to <c>VT_NULL</c>; odd-length
    /// hex (<c>"abc"</c>; <c>r-ado-1b/fields-assign-conversion</c> #183) and non-hex strings (<c>010203</c>; #1236) stay
    /// uncoerced so <c>EditFrame.Assign</c> rejects them as Provider <c>0x80040E21</c>.
    /// </summary>
    private static bool TryCoerceToBinaryVariant(byte columnTypeCode, in NativeVariant incoming, out OwnedVariant? converted)
    {
        converted = null;
        if (columnTypeCode is not (NativeTypes.Binary or NativeTypes.Ole) || incoming.Type != VarType.Bstr || incoming.Pointer == 0)
        {
            return false;
        }
        uint byteLen = *(uint*)(incoming.Pointer - 4);
        if ((byteLen & 1) != 0)
        {
            if (columnTypeCode == NativeTypes.Binary)
            {
                ReadOnlySpan<char> prefixChars = new((void*)incoming.Pointer, (int)(byteLen / 2));
                if ((prefixChars.Length & 1) == 1 && AllHexDigits(prefixChars))
                {
                    converted = OwnedVariant.Null();
                    return true;
                }
            }
            return false;
        }
        if (byteLen == 0)
        {
            return false;
        }
        ReadOnlySpan<char> chars = new((void*)incoming.Pointer, (int)(byteLen / 2));
        if ((chars.Length & 1) != 0 || !AllHexDigits(chars))
        {
            return false;
        }
        int outLen = chars.Length / 2;
        nint psa = SafeArrays.Create(VarType.UI1, (0, outLen));
        Span<byte> dst = new(SafeArrays.ElementPointer(psa, 0), outLen);
        for (int i = 0; i < outLen; i++)
        {
            int hi = HexValue(chars[i * 2]);
            int lo = HexValue(chars[i * 2 + 1]);
            dst[i] = (byte)((hi << 4) | lo);
        }
        converted = OwnedVariant.TakeArray(psa, VarType.UI1);
        return true;
    }

    private static bool AllHexDigits(ReadOnlySpan<char> chars)
    {
        foreach (char c in chars)
        {
            if (HexValue(c) < 0)
            {
                return false;
            }
        }
        return true;
    }

    private static int HexValue(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => -1,
    };

    public bool TryAddNew(out MappedProviderError? providerError, out Failure? refusal)
    {
        providerError = null;
        refusal = null;
        if (_frame is null)
        {
            refusal = Failure.NotImplemented("Recordset.AddNew on a non-updatable keyset cursor");
            return false;
        }
        if (_membership.Peers.Count > 1)
        {
            refusal = Failure.NotModelled(
                "NotModelled.AdoKeysetCloneAddNew",
                "Recordset.AddNew on a server keyset with an open Clone() is not recorded");
            return false;
        }
        EditOutcome res = _frame.AddNew();
        if (!res.Succeeded)
        {
            MapEditOutcome(res, isAccdbOptimistic: IsOptimisticKeyset, out providerError, out refusal);
            return false;
        }
        DisposeFetchedRow();
        ClearAppendChunkState();
        _deletedCurrent = false;
        _removedFromMembership = false;
        _deletedAtDepth = -1;
        _failedAddPut = false;
        _failedAddPutOrdinal = -1;
        _failedAddPutRead = false;
        _failedAddPutIsNumeric = false;
        _failedDelete = false;
        _pendingDateTime2BstrColumns?.Clear();
        _recordStatus = 0;
        // Finding #12: Field.OriginalValue during AddNew is not recorded and is refused before reaching ReadOriginalValue.
        DisposeOriginalSnapshot();
        return true;
    }

    public bool TryUpdate(out int? newPosition, out MappedProviderError? providerError, out Failure? refusal)
    {
        newPosition = null;
        providerError = null;
        refusal = null;
        if (_frame is null)
        {
            refusal = Failure.NotImplemented("Recordset.Update on a non-updatable keyset cursor");
            return false;
        }
        if (_frame.Mode == EditMode.None)
        {
            return true;
        }
        if (_failedAddPut)
        {
            if (_failedAddPutRead)
            {
                // r-fix-wire-ado/ado-write-values-text-binary #490-493, #977-980: reading the poisoned field then calling Update() fails Provider 0x80040E21.
                providerError = AdoSqlErrors.MultipleStepOn(AdoTypes.Recordset.Iid);
                return false;
            }
            // r-oledb-odbc/update-errors #257-276: calling Update() right after a failed ACE Field.Value put in AddNew fails 3020 with EditMode=2 and Status=16.
            _recordStatus = 16;
            providerError = AdoSqlErrors.UpdateWithoutAddNewOrEdit();
            return false;
        }

        if (_pendingDateTime2BstrColumns is { Count: > 0 })
        {
            refusal = Failure.NotModelled(
                "NotModelled.AdoDateTime2Commit",
                "Committing a non-Null BSTR put on a DATETIME2 column via ADO Recordset.Update has no retained ACE commit-byte record");
            return false;
        }

        bool wasAddNew = _frame.Mode == EditMode.AddNew;
        if (wasAddNew && !_membership.EnsureFullyPopulated(out refusal))
        {
            return false;
        }
        if (!wasAddNew && _staleFetchedConflict)
        {
            // evidence/r-oledb-odbc/update-optimistic-conflict calls 24-27,
            // evidence/r-q93-ready-gate/ado-tabledirect-seek-conflict-and-persist-bytes-accdb (0102a9877d.a1 calls 166-171):
            // row changed externally after fetch and before implicit Edit -> 0x80040E21 (3197 on IID_IRowsetUpdate),
            // keep EditMode=1 and proposed Value, refresh OriginalValue to stored row, set Status=16.
            _recordStatus = 16;
            CaptureOriginalSnapshot(fromFrame: false);
            providerError = AdoSqlErrors.WriteConflict();
            return false;
        }
        if (!wasAddNew && !_lockPessimistic && _session.Transactions.Depth == 0)
        {
            _session.Core.RefreshExternallyModifiedPages(filterPages: null);
        }
        else if (!wasAddNew && _lockPessimistic && _externalLockedPage != 0 && _session.Transactions.Depth == 0)
        {
            // Refresh the edited page before writing our row delta so concurrent row-level commits
            // on sibling rows of the same 4 KB page survive (r-q100-ready-gate/lock-xproc-pessimistic-page-vs-row-and-timeout-accdb-mdb).
            _session.Core.RefreshExternallyModifiedPages([0UL, _externalLockedPage]);
        }
        UpdateOutcome res = _frame.Update();
        if (!res.Succeeded)
        {
            if (res.Error is { } mutErr)
            {
                if (mutErr.Number == MutationError.WriteConflict)
                {
                    // r-ado-1b/values-keyset-conflict #46-64, r-q-ado-misc/values-witness-keyset #65-75:
                    // keep EditMode=1 and proposed Value, refresh OriginalValue to stored row, set Status=16.
                    _recordStatus = 16;
                    CaptureOriginalSnapshot(fromFrame: false);
                }
                else if (mutErr.Number == MutationError.Duplicate)
                {
                    // r-oledb-odbc/update-errors #86-88, #131-133, #236-238: duplicate key keeps EditMode active and sets Status=4096 (adRecIntegrityViolation).
                    _recordStatus = 4096;
                }
                else if (mutErr.Number is MutationError.Required or MutationError.RuleWithText or MutationError.RuleWithoutText)
                {
                    // r-oledb-odbc/update-errors #187-189 (3314), #212-214 (3316): schema violation keeps EditMode active and sets Status=131072 (adRecSchemaViolation).
                    _recordStatus = 131072;
                }
                providerError = AdoEditErrors.MapUpdateError(mutErr, allowOptimisticLockConflict: !_lockPessimistic, out refusal, _session.Core);
            }
            else if (res.Open == MutationOpen.Conflict && !_lockPessimistic)
            {
                // evidence/r-q50-jk44-ddl-vis/vis-cross-conflict-accdb call 47, vis-two-ado-txn-accdb call 71:
                // ADO optimistic keyset Update against another session's transaction lock maps to 3260 (DAO) or 3218 (peer ADO).
                providerError = AdoEditErrors.MapUpdateError(
                    new MutationError(MutationError.LockedBySession, MutationErrorSource.Recordset),
                    allowOptimisticLockConflict: true,
                    out refusal,
                    _session.Core);
            }
            else
            {
                refusal = AdoEditErrors.MapOpen(res.Open, res.Detail);
            }
            return false;
        }

        ReleaseExternalEditLock(transferToTransaction: true);
        DisposeOriginalSnapshot();
        DisposeFetchedRow();
        ClearAppendChunkState();
        _recordStatus = 0;
        _deletedCurrent = false;
        _removedFromMembership = false;
        _deletedAtDepth = -1;
        _failedAddPut = false;
        _failedAddPutOrdinal = -1;
        _failedAddPutRead = false;
        _failedAddPutIsNumeric = false;
        _failedDelete = false;
        _pendingDateTime2BstrColumns?.Clear();

        if (wasAddNew)
        {
            if (res.InsertedOrdinal is int insertedOrd)
            {
                _currentIndex = insertedOrd;
                newPosition = insertedOrd;
            }
            else if (res.Change?.Inserted is { } insertedRow)
            {
                // Inside an explicit transaction, EditFrame does not invoke OnRowInserted; record with current depth.
                _rowIds.Add(insertedRow);
                _rowDepths.Add(_session.Transactions.Depth);
                _hasKeysetShapeMutated = true;
                _currentIndex = _rowIds.Count - 1;
                newPosition = _currentIndex;
            }

            if (res.Change is { } change)
            {
                ColumnDescriptor? autoCol = _table.Columns.FirstOrDefault(c => c.IsAutoNumber);
                if (autoCol is not null && change.Values[autoCol.Ordinal].Kind == NativeKind.Long)
                {
                    _session.LastIdentity = (int)change.Values[autoCol.Ordinal].Integer;
                }
            }
        }
        return true;
    }

    public void CancelUpdate()
    {
        if (_frame is not null && _frame.Mode != EditMode.None)
        {
            _frame.CancelUpdate();
        }
        ReleaseExternalEditLock(transferToTransaction: false);
        DisposeOriginalSnapshot();
        DisposeFetchedRow();
        ClearAppendChunkState();
        if (!_lockPessimistic && _session.Transactions.Depth == 0)
        {
            _session.Core.RefreshExternallyModifiedPages(filterPages: null);
        }
        _failedAddPut = false;
        _failedAddPutOrdinal = -1;
        _failedAddPutRead = false;
        _failedAddPutIsNumeric = false;
        _failedDelete = false;
        _pendingDateTime2BstrColumns?.Clear();
        _recordStatus = 0;
    }

    public bool TryDelete(out MappedProviderError? providerError, out Failure? refusal)
    {
        providerError = null;
        refusal = null;
        if (_frame is null)
        {
            refusal = Failure.NotImplemented("Recordset.Delete on a non-updatable keyset cursor");
            return false;
        }
        DisposeOriginalSnapshot();
        DisposeFetchedRow();
        ClearAppendChunkState();
        _recordStatus = 0;
        _failedDelete = false;
        UpdateOutcome res = _frame.Delete();
        if (!res.Succeeded)
        {
            if (res.Error is { } mutErr)
            {
                if (mutErr.Number == MutationError.RelatedRecordsExist)
                {
                    // r-oledb-odbc/update-errors #153-175: FK Delete failure sets Status=4096 and blocks subsequent Close() with 0x800A0C93.
                    _recordStatus = 4096;
                    _failedDelete = true;
                }
                providerError = AdoEditErrors.MapDeleteError(mutErr, out refusal);
            }
            else
            {
                refusal = AdoEditErrors.MapOpen(res.Open, res.Detail);
            }
            return false;
        }
        // r-oledb-odbc/rowlife-clone-delete-requery #24-25: self-Delete sets Status = 262144 (adRecDBDeleted).
        // Release any active pessimistic OS edit lock (or transfer to transaction) if Delete() ran during EditMode=1.
        ReleaseExternalEditLock(transferToTransaction: true);
        _pendingDateTime2BstrColumns?.Clear();
        _deletedCurrent = true;
        _removedFromMembership = false;
        _deletedAtDepth = _session.Transactions.Depth;
        _recordStatus = 262144;
        if (_membership.Peers.Count > 1 && _currentIndex >= 0 && _currentIndex < _rowIds.Count)
        {
            _membership.PendingDeletedRows.Add(_rowIds[_currentIndex]);
        }
        return true;
    }

    public void OnTransactionCommitted(int newDepth)
    {
        if (_membership.Peers.Count == 0 || ReferenceEquals(this, _membership.Peers[0]))
        {
            for (int i = 0; i < _rowDepths.Count; i++)
            {
                if (_rowDepths[i] > newDepth)
                {
                    _rowDepths[i] = newDepth;
                }
            }
            if (newDepth == 0)
            {
                _deletedTombstones.Clear();
            }
            else
            {
                for (int i = 0; i < _deletedTombstones.Count; i++)
                {
                    DeletedKeysetRow t = _deletedTombstones[i];
                    int clampedIns = t.InsertDepth > newDepth ? newDepth : t.InsertDepth;
                    int clampedDel = t.DeleteDepth > newDepth ? newDepth : t.DeleteDepth;
                    if (clampedIns != t.InsertDepth || clampedDel != t.DeleteDepth)
                    {
                        _deletedTombstones[i] = t with { InsertDepth = clampedIns, DeleteDepth = clampedDel };
                    }
                }
            }
        }
        if (_deletedAtDepth > newDepth)
        {
            _deletedAtDepth = newDepth;
        }
    }

    public bool OnTransactionRolledBack(int newDepth, out int clampedCount)
    {
        bool shapeChanged = false;
        if (_membership.Peers.Count == 0 || ReferenceEquals(this, _membership.Peers[0]))
        {
            // Replay consumed delete tombstones in reverse chronological order BEFORE dropping rolled-back inserts,
            // restoring each RowId at its exact original keyset index (W-09 / R-ADO-1 ADO-TXN).
            for (int i = _deletedTombstones.Count - 1; i >= 0; i--)
            {
                DeletedKeysetRow t = _deletedTombstones[i];
                if (t.DeleteDepth > newDepth)
                {
                    _deletedTombstones.RemoveAt(i);
                    int insertAt = Math.Clamp(t.Index, 0, _rowIds.Count);
                    _rowIds.Insert(insertAt, t.RowId);
                    if (t.InsertDepth <= newDepth)
                    {
                        _rowDepths.Insert(insertAt, t.InsertDepth);
                        shapeChanged = true;
                    }
                    else
                    {
                        // Alignment placeholder for a row both inserted and deleted in the rolled-back scope;
                        // removed below without falsely flagging shapeChanged.
                        _rowDepths.Insert(insertAt, -1);
                    }
                }
            }
            for (int i = _rowIds.Count - 1; i >= 0; i--)
            {
                int depth = _rowDepths[i];
                if (depth < 0)
                {
                    _rowIds.RemoveAt(i);
                    _rowDepths.RemoveAt(i);
                }
                else if (depth > newDepth)
                {
                    _rowIds.RemoveAt(i);
                    _rowDepths.RemoveAt(i);
                    shapeChanged = true;
                }
            }
            _membership.LastRollbackChangedShape = shapeChanged;
        }
        else
        {
            shapeChanged = _membership.LastRollbackChangedShape;
        }
        // Finding #2: only clear _deletedCurrent when the delete belonged to a rolled-back scope (_deletedAtDepth > newDepth).
        if (_deletedCurrent && _deletedAtDepth > newDepth)
        {
            _deletedCurrent = false;
            _removedFromMembership = false;
            _deletedAtDepth = -1;
            _recordStatus = 0;
        }
        if (newDepth == 0)
        {
            // TransactionCoordinator.Rollback() already dropped active EditFrames at outer rollback (and refuses inner rollback with a pending edit).
            ReleaseExternalEditLock(transferToTransaction: false);
            DisposeOriginalSnapshot();
            DisposeFetchedRow();
            ClearAppendChunkState();
            _pendingDateTime2BstrColumns?.Clear();
            _failedAddPut = false;
            _failedAddPutOrdinal = -1;
            _failedAddPutRead = false;
            _failedAddPutIsNumeric = false;
            _failedDelete = false;
            if (!_deletedCurrent)
            {
                _recordStatus = 0;
            }
        }
        if (_currentIndex >= _rowIds.Count)
        {
            _currentIndex = _rowIds.Count - 1;
        }
        clampedCount = _rowIds.Count;
        return shapeChanged;
    }

    public void Dispose()
    {
        if (_deletedCurrent && !_removedFromMembership && _membership.Peers.Count > 1)
        {
            ConsumeDeletedCurrent();
        }
        _membership.Peers.Remove(this);
        if (_membership.Peers.Count == 0)
        {
            _membership.DisposeLazyReader();
        }
        OnPeerRowRemovedAt = null;
        ReleaseExternalEditLock(transferToTransaction: false);
        if (_externalTableLockPage > 0)
        {
            _session.Core.ReleaseExternalTableOpenLock(_externalTableLockPage, releaseRead: true, releaseIntent: _externalTableLockIntent);
            _externalTableLockPage = 0;
            _externalTableLockIntent = false;
        }
        ClearAppendChunkState();
        DisposeOriginalSnapshot();
        DisposeFetchedRow();
        _fetchHold?.Dispose();
        _fetchHold = null;
        _frame?.Dispose();
        _reader?.Dispose();
        _reader = null;
        _readerOverlay = null;
        _readerExtent = 0;
    }

    private RowReader? EnsureLiveReader(out string? openDetail)
    {
        openDetail = null;
        PrivateOverlay? live = _session.Transactions.OverlayOf(_session.Cache);
        ulong liveExtent = PageAllocator.ExtentOf(_session.Cache, _session.PageCount, live);
        if (!ReferenceEquals(live, _readerOverlay) || liveExtent != _readerExtent || _reader is null)
        {
            _reader?.Dispose();
            _reader = null;
            _readerOverlay = live;
            _readerExtent = liveExtent;
            _reader = RowReader.Open(new PageSource(_session.Cache, live), _session.Format, _table, liveExtent, out TraversalFailure? fail);
            if (_reader is null)
            {
                _readerOverlay = null;
                _readerExtent = 0;
                openDetail = fail?.ToString() ?? "RowReader.Open returned null";
            }
        }
        return _reader;
    }

    private FieldResult ReadStored(ColumnDescriptor column)
    {
        if (_currentIndex < 0 || _currentIndex >= _rowIds.Count)
        {
            return new FieldResult(default, CursorFailure.NoCurrentRecord);
        }
        // BUG-CRB-020: surface a structured cursor storage failure instead of NRE if RowReader.Open returns null.
        RowReader? reader = EnsureLiveReader(out string? openDetail);
        if (reader is null)
        {
            return new FieldResult(default, CursorFailure.Storage, openDetail);
        }
        // Force a fresh page pin so external same-process writes or transaction commits/rollbacks are never stale.
        reader.Position(null);
        reader.Position(_rowIds[_currentIndex]);
        return reader.Read(column);
    }

    private TextFieldRead ReadStoredText(ColumnDescriptor column)
    {
        if (_currentIndex < 0 || _currentIndex >= _rowIds.Count)
        {
            return new TextFieldRead(new FieldResult(default, CursorFailure.NoCurrentRecord));
        }
        // BUG-CRB-020: surface a structured cursor storage failure instead of NRE if RowReader.Open returns null.
        RowReader? reader = EnsureLiveReader(out string? openDetail);
        if (reader is null)
        {
            return new TextFieldRead(new FieldResult(default, CursorFailure.Storage, openDetail));
        }
        // Force a fresh page pin so external same-process writes or transaction commits/rollbacks are never stale.
        reader.Position(null);
        reader.Position(_rowIds[_currentIndex]);
        return reader.ReadText(column);
    }

    private void CaptureOriginalSnapshot(bool fromFrame)
    {
        DisposeOriginalSnapshot();
        var snap = new OwnedVariant[_columns.Length];
        try
        {
            for (int i = 0; i < _columns.Length; i++)
            {
                ColumnDescriptor col = _columnMap[i];
                if (!(fromFrame && _frame is not null) && col.TypeCode is NativeTypes.Text or NativeTypes.Memo)
                {
                    TextFieldRead text = ReadStoredText(col);
                    snap[i] = text.HasText
                        ? AdoFieldValues.FromTextRead(text, _columns[i], isClientCursor: false, out _) ?? OwnedVariant.Null()
                        : text.Result.Succeeded
                            ? AdoFieldValues.FromNative(text.Result.Value, _columns[i], isClientCursor: false, out _) ?? OwnedVariant.Null()
                            : OwnedVariant.Null();
                    continue;
                }
                FieldResult raw = fromFrame && _frame is not null
                    ? _frame.Read(col)
                    : ReadStored(col);
                if (raw.Succeeded)
                {
                    if (col.TypeCode == NativeTypes.Complex)
                    {
                        snap[i] = SelectRowSource.ReadComplexFieldValue(_session, _columns[i], raw.Value, out _) ?? OwnedVariant.Null();
                    }
                    else
                    {
                        snap[i] = AdoFieldValues.FromNative(raw.Value, _columns[i], isClientCursor: false, out _) ?? OwnedVariant.Null();
                    }
                }
                else
                {
                    snap[i] = OwnedVariant.Null();
                }
            }
            _originalSnapshot = snap;
        }
        catch
        {
            foreach (OwnedVariant? v in snap)
            {
                v?.Dispose();
            }
            throw;
        }
    }

    private void DisposeOriginalSnapshot()
    {
        _staleFetchedConflict = false;
        if (_originalSnapshot is null)
        {
            return;
        }
        foreach (OwnedVariant? v in _originalSnapshot)
        {
            v?.Dispose();
        }
        _originalSnapshot = null;
    }

    private void DisposeFetchedRow()
    {
        _fetchedRowIndex = -1;
        _fetchedRawRowLen = 0;
        _staleFetchedConflict = false;
    }

    /// <summary>
    /// Zero-allocation optimistic fetched-row baseline: on the first read of a row, copies the raw data-page row bytes
    /// into a single reusable buffer (0 B/row steady-state allocation); on repeat reads of the same row, returns true
    /// with the decoded buffered variant ONLY if the stored row bytes changed externally while positioned on this row.
    /// </summary>
    private bool TryReadBufferedFetchedVariant(int ordinal, out OwnedVariant? variant)
    {
        variant = null;
        if (_deletedCurrent
            || _currentIndex < 0
            || _currentIndex >= _rowIds.Count
            || (_frame is not null && _frame.Mode != EditMode.None))
        {
            return false;
        }
        RowId rid = _rowIds[_currentIndex];
        if (_fetchedRowIndex != _currentIndex || _fetchedRowId != rid || _fetchedRawRow is null)
        {
            _fetchedRawRow ??= new byte[_session.Format.PageSize];
            if (TrySnapshotRowBytes(rid, _fetchedRawRow, out int len))
            {
                _fetchedRawRowLen = len;
                _fetchedRowIndex = _currentIndex;
                _fetchedRowId = rid;
            }
            return false;
        }
        ReadOnlySpan<byte> fetched = _fetchedRawRow.AsSpan(0, _fetchedRawRowLen);
        if (TryRowBytesEqual(rid, fetched))
        {
            return false;
        }
        return TryDecodeFetchedColumnVariant(fetched, ordinal, out variant);
    }

    private bool TrySnapshotRowBytes(RowId root, Span<byte> destination, out int length)
    {
        length = 0;
        FormatDescriptor d = _session.Format;
        PrivateOverlay? overlay = _session.Transactions.OverlayOf(_session.Cache);
        RowId at = root;
        bool atRoot = true;
        for (int hop = 0; hop < 8; hop++)
        {
            PagePin? ownedPin = null;
            ReadOnlySpan<byte> page;
            if (overlay is null)
            {
                _fetchHold ??= new PageHold(_session.Cache);
                if (!_fetchHold.TryGetLease(at.Page, out ReadOnlyMemory<byte> mem, out _, out _, out _))
                {
                    return false;
                }
                page = mem.Span;
            }
            else
            {
                PinResult pinned = new PageSource(_session.Cache, overlay).Pin(at.Page);
                if (pinned.Pin is not { } p)
                {
                    return false;
                }
                ownedPin = p;
                page = p.Bytes;
            }
            try
            {
                if ((atRoot && page[d.DataPage.Kind.Offset] == d.DataPage.ReleasedDataKind)
                    || page[d.DataPage.Kind.Offset] != 0x01
                    || DataPages.IsLvalPage(page, d))
                {
                    return false;
                }
                if (DataPages.CheckedSlot(page, at.Row, d, out _) is not { } slot)
                {
                    return false;
                }
                if (atRoot && slot.Deleted)
                {
                    return false;
                }
                if (!slot.Overflow)
                {
                    if (slot.Length > destination.Length)
                    {
                        return false;
                    }
                    page.Slice(slot.Start, slot.Length).CopyTo(destination);
                    length = slot.Length;
                    return true;
                }
                if (slot.Length < 4)
                {
                    return false;
                }
                RowLocator next = RowLocator.Decode(page.Slice(slot.Start, 4));
                at = RowId.From(next);
                atRoot = false;
            }
            finally
            {
                ownedPin?.Dispose();
            }
        }
        return false;
    }

    private bool TryRowBytesEqual(RowId root, ReadOnlySpan<byte> expected)
    {
        FormatDescriptor d = _session.Format;
        PrivateOverlay? overlay = _session.Transactions.OverlayOf(_session.Cache);
        RowId at = root;
        bool atRoot = true;
        for (int hop = 0; hop < 8; hop++)
        {
            PagePin? ownedPin = null;
            ReadOnlySpan<byte> page;
            if (overlay is null)
            {
                _fetchHold ??= new PageHold(_session.Cache);
                if (!_fetchHold.TryGetLease(at.Page, out ReadOnlyMemory<byte> mem, out _, out _, out _))
                {
                    return false;
                }
                page = mem.Span;
            }
            else
            {
                PinResult pinned = new PageSource(_session.Cache, overlay).Pin(at.Page);
                if (pinned.Pin is not { } p)
                {
                    return false;
                }
                ownedPin = p;
                page = p.Bytes;
            }
            try
            {
                if ((atRoot && page[d.DataPage.Kind.Offset] == d.DataPage.ReleasedDataKind)
                    || page[d.DataPage.Kind.Offset] != 0x01
                    || DataPages.IsLvalPage(page, d))
                {
                    return false;
                }
                if (DataPages.CheckedSlot(page, at.Row, d, out _) is not { } slot)
                {
                    return false;
                }
                if (atRoot && slot.Deleted)
                {
                    return false;
                }
                if (!slot.Overflow)
                {
                    return page.Slice(slot.Start, slot.Length).SequenceEqual(expected);
                }
                if (slot.Length < 4)
                {
                    return false;
                }
                RowLocator next = RowLocator.Decode(page.Slice(slot.Start, 4));
                at = RowId.From(next);
                atRoot = false;
            }
            finally
            {
                ownedPin?.Dispose();
            }
        }
        return false;
    }

    private bool TryDecodeFetchedColumnVariant(ReadOnlySpan<byte> rowBody, int ordinal, out OwnedVariant? variant)
    {
        variant = null;
        AdoFieldDescriptor desc = _columns[ordinal];
        ColumnDescriptor col = _columnMap[ordinal];
        FormatDescriptor d = _session.Format;
        if (desc.MetadataRefusal is not null
            || ScalarCodecs.IsCalculated(col, d.Payload)
            || col.TypeCode is NativeTypes.Complex or NativeTypes.ExtendedDateTime or NativeTypes.Ole)
        {
            return false;
        }
        if (!RowEnvelope.TryOpen(rowBody, d, out RowEnvelope env, out _))
        {
            return false;
        }
        FieldRead field = env.ReadField(col, _table.KnownFixedEnd(env.ColumnCount, d));
        NativeValue val;
        switch (field.Outcome)
        {
            case FieldOutcome.Null:
                val = NativeValue.Null;
                break;
            case FieldOutcome.Boolean:
                val = new NativeValue(NativeKind.Boolean) { Boolean = field.Value };
                break;
            case FieldOutcome.Bytes:
                {
                    ReadOnlySpan<byte> bytes = rowBody[field.Start..field.End];
                    if (col.TypeCode == NativeTypes.Text)
                    {
                        bool allowCompressed = FieldDecoder.AllowCompressedText(col, bytes);
                        TextDecode td = TextCodec.Decode(bytes, allowCompressed: allowCompressed);
                        if (!td.Succeeded)
                        {
                            return false;
                        }
                        val = new NativeValue(NativeKind.Text) { Text = td.Text };
                    }
                    else if (col.TypeCode == NativeTypes.Memo)
                    {
                        LongValuePlan? plan = LongValuePlan.Inspect(bytes, out _);
                        if (plan is null || plan.Form != LongValueForm.Inline)
                        {
                            return false;
                        }
                        ReadOnlySpan<byte> inline = bytes.Slice(plan.InlineStart, (int)plan.Length);
                        TextDecode td = TextCodec.Decode(inline, allowCompressed: true);
                        if (!td.Succeeded)
                        {
                            return false;
                        }
                        val = new NativeValue(NativeKind.Text) { Text = td.Text };
                    }
                    else
                    {
                        val = col.TypeCode switch
                        {
                            NativeTypes.Byte when bytes.Length == 1 => new NativeValue(NativeKind.Byte) { Integer = bytes[0], Bits = bytes[0] },
                            NativeTypes.Integer when bytes.Length == 2 => new NativeValue(NativeKind.Integer) { Integer = BinaryPrimitives.ReadInt16LittleEndian(bytes), Bits = BinaryPrimitives.ReadUInt16LittleEndian(bytes) },
                            NativeTypes.Long when bytes.Length == 4 => new NativeValue(NativeKind.Long) { Integer = BinaryPrimitives.ReadInt32LittleEndian(bytes), Bits = BinaryPrimitives.ReadUInt32LittleEndian(bytes) },
                            NativeTypes.Currency when bytes.Length == 8 => new NativeValue(NativeKind.Currency) { Integer = BinaryPrimitives.ReadInt64LittleEndian(bytes), Bits = BinaryPrimitives.ReadUInt64LittleEndian(bytes) },
                            NativeTypes.Single when bytes.Length == 4 => new NativeValue(NativeKind.Single) { Bits = BinaryPrimitives.ReadUInt32LittleEndian(bytes) },
                            NativeTypes.Double when bytes.Length == 8 => new NativeValue(NativeKind.Double) { Bits = BinaryPrimitives.ReadUInt64LittleEndian(bytes) },
                            NativeTypes.DateTime when bytes.Length == 8 => new NativeValue(NativeKind.DateTime) { Bits = BinaryPrimitives.ReadUInt64LittleEndian(bytes) },
                            NativeTypes.BigInt when bytes.Length == 8 => new NativeValue(NativeKind.BigInt) { Integer = BinaryPrimitives.ReadInt64LittleEndian(bytes), Bits = BinaryPrimitives.ReadUInt64LittleEndian(bytes) },
                            NativeTypes.Guid when bytes.Length == 16 => new NativeValue(NativeKind.Guid) { Bytes = bytes.ToArray() },
                            NativeTypes.Binary => new NativeValue(NativeKind.Binary) { Bytes = bytes.ToArray() },
                            NativeTypes.Numeric when ScalarCodecs.TryDecodeNumeric(bytes, d.Payload, col.NumericScale, out NativeDecimal dec, out _) => NativeValue.Of(dec),
                            _ => NativeValue.Fail("unhandled"),
                        };
                        if (val.Kind == NativeKind.Failed)
                        {
                            return false;
                        }
                    }
                    break;
                }
            default:
                return false;
        }
        variant = AdoFieldValues.FromNative(val, desc, isClientCursor: false, out _);
        return variant is not null;
    }

    private void CaptureOriginalSnapshotFromFetchedBytes(ReadOnlySpan<byte> rowBody)
    {
        bool keepStale = _staleFetchedConflict;
        DisposeOriginalSnapshot();
        _staleFetchedConflict = keepStale;
        var snap = new OwnedVariant?[_columns.Length];
        try
        {
            for (int i = 0; i < _columns.Length; i++)
            {
                if (TryDecodeFetchedColumnVariant(rowBody, i, out OwnedVariant? decoded))
                {
                    snap[i] = decoded;
                }
            }
            _originalSnapshot = snap;
        }
        catch
        {
            foreach (OwnedVariant? v in snap)
            {
                v?.Dispose();
            }
            throw;
        }
    }

    private static Failure MapReadFailure(FieldResult raw) => raw.Failure switch
    {
        CursorFailure.DeletedRecord => AdoSqlErrors.RecordIsDeleted().ComFailure,
        CursorFailure.NoCurrentRecord => AdoObject.AdoFailure(AdoErrors.NoCurrentRecord, "ADODB.Field", AdoTypes.Field.Iid),
        _ => Failure.NotImplemented($"ADO Field.Value keyset read failed: {raw.Failure} {raw.Detail}"),
    };

    private static void MapEditOutcome(EditOutcome outcome, bool isAccdbOptimistic, out MappedProviderError? providerError, out Failure? refusal)
    {
        providerError = null;
        refusal = null;
        if (outcome.Error is { } mutErr)
        {
            if (mutErr.Number == MutationError.NoCurrentRecord)
            {
                refusal = AdoObject.AdoFailure(AdoErrors.NoCurrentRecord, "ADODB.Recordset", AdoTypes.Recordset.Iid);
                return;
            }
            if (mutErr.Number == MutationError.RecordDeleted && isAccdbOptimistic)
            {
                // evidence/r-oledb-odbc/update-optimistic-conflict call 55,
                // evidence/r-q93-ready-gate/ado-tabledirect-seek-conflict-and-persist-bytes-accdb (0102a9877d.a1 call 177):
                // Field.Value put on an externally deleted ACCDB optimistic server keyset row fails 0x80004005 (3197 on IID_IRowset)
                // and leaves EditMode=0 so subsequent Update() is a no-op.
                providerError = AdoSqlErrors.WriteConflictOnRowset();
                return;
            }
            // Finding #8: pessimistic Field.Value put lock conflict and MDB/pessimistic RecordDeleted on Edit have no retained ADO record.
            refusal = Failure.NotModelled(
                "NotModelled.AdoProviderError",
                $"ADO OLE DB rowset edit mapping for ACE error {mutErr.Number} ('{mutErr.Describe()}') is not recorded");
        }
        else
        {
            refusal = AdoEditErrors.MapOpen(outcome.Open, outcome.Detail);
        }
    }

    private static CatalogEntry? FindLocalTable(AdoOpenSession session, string tableName) =>
        session.Catalog.LocalTables(session.Format)
            .FirstOrDefault(e => CatalogRelationshipContext.NamesEqual(e.Name, tableName));

    private sealed class AdoKeysetCursor(KeysetRowSource owner) : IRecordCursor, IRowPositioned, IMutableCursor
    {
        public TableDefinition Table => owner._table;

        public RowId? CurrentRow =>
            owner._deletedCurrent || owner._currentIndex < 0 || owner._currentIndex >= owner._rowIds.Count
                ? null
                : owner._rowIds[owner._currentIndex];

        public bool Bof => owner._currentIndex < 0;

        public bool Eof => owner._currentIndex >= owner._rowIds.Count || owner._rowIds.Count == 0;

        public bool NoMatch => false;

        public long RecordCount => owner._rowIds.Count;

        public MoveOutcome MoveFirst() => MoveOutcome.NotSupported;

        public MoveOutcome MoveLast() => MoveOutcome.NotSupported;

        public MoveOutcome MoveNext() => MoveOutcome.NotSupported;

        public MoveOutcome MovePrevious() => MoveOutcome.NotSupported;

        public MoveOutcome Move(long rows) => MoveOutcome.NotSupported;

        public byte[]? GetBookmark(out CursorFailure? failure)
        {
            if (CurrentRow is not { } row)
            {
                failure = CursorFailure.NoCurrentRecord;
                return null;
            }
            failure = null;
            return TableBookmark.Encode(row);
        }

        public CursorFailure? SetBookmark(ReadOnlySpan<byte> bookmark) => CursorFailure.InvalidBookmark;

        public FieldResult Read(ColumnDescriptor column) => owner.ReadStored(column);

        public TextFieldRead ReadText(ColumnDescriptor column) => owner.ReadStoredText(column);

        public void OnRowDeleted()
        {
            owner._deletedCurrent = true;
            owner._deletedAtDepth = owner._session.Transactions.Depth;
        }

        public int? OnRowInserted(RowId row)
        {
            owner._rowIds.Add(row);
            owner._rowDepths.Add(owner._session.Transactions.Depth);
            owner._hasKeysetShapeMutated = true;
            return owner._rowIds.Count - 1;
        }

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// <c>Field.AppendChunk(Data)</c> on an ACCDB updatable server keyset (<c>2, 1, 3</c>) SQL SELECT cursor
    /// (<c>evidence/r-oledb-odbc/stream-appendchunk</c> <c>389512d0b0.a1</c> calls 21-65;
    /// <c>evidence/r-q101-ready-gate/ado-appendchunk-and-binary-cursor-accdb</c> <c>ac0e9be10d.a1</c> calls 65-132):
    /// <list type="bullet">
    /// <item>LongBinary (<c>NativeTypes.Ole</c>, 205): chained non-empty 1-D zero-based <c>VT_ARRAY|VT_UI1</c> and
    /// <c>VT_BSTR</c> (UTF-16LE bytes, odd byte count truncated to even) chunks accumulate on <c>AddNew</c> and
    /// implicit existing-row <c>Edit</c> (replacing the stored value); <c>VT_NULL</c> or a 0-byte <c>VT_ARRAY|VT_UI1</c>
    /// alone on <c>AddNew</c> stores <c>VT_NULL</c> (<c>ActualSize == 0</c>), and a 0-byte chunk followed by a non-empty
    /// chunk stores the non-empty chunk.</item>
    /// <item>Memo (<c>NativeTypes.Memo</c>, 203): chained non-empty <c>VT_BSTR</c> (odd byte count truncated to even)
    /// and even-byte <c>VT_ARRAY|VT_UI1</c> (decoded UTF-16LE) chunks accumulate on <c>AddNew</c> and implicit
    /// existing-row <c>Edit</c>; <c>VT_NULL</c> on <c>AddNew</c> stores <c>VT_BSTR ""</c> (<c>ActualSize == 0</c>);
    /// 0-byte <c>VT_BSTR ""</c> alone on <c>AddNew</c> stores <c>VT_NULL</c> (<c>ActualSize == 0</c>), and 0-byte
    /// <c>""</c> followed by non-empty text stores the non-empty text.</item>
    /// <item>Both untyped <c>VT_BYREF|VT_VARIANT</c> (holding <c>VT_BSTR</c>) and typed <c>VT_BYREF|VT_BSTR</c>
    /// dereference as by-value without modifying caller storage; <c>VT_EMPTY</c> and <c>VT_I4</c> fail
    /// <c>0x800A0BB9</c> (<c>ADODB.Field</c>, helpContext <c>1240641</c>) without poisoning <c>AddNew</c>.</item>
    /// </list>
    /// </summary>
    public bool TryAppendChunk(
        int ordinal,
        nint dataArg,
        in Guid errorIid,
        out MappedProviderError? providerError,
        out Failure? refusal)
    {
        providerError = null;
        refusal = null;
        if (_frame is null)
        {
            refusal = Failure.NotImplemented("Field.AppendChunk on a non-updatable keyset cursor");
            return false;
        }
        if (dataArg == 0 || TypedCall.IsMissing(Args.Cell(dataArg)))
        {
            refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkArg", "Field.AppendChunk with missing or null argument is not recorded");
            return false;
        }
        bool isMdb = _session.Profile.Format == FileFormat.Jet4;
        if (isMdb && _frame.Mode != EditMode.AddNew)
        {
            refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkExistingRow", "Field.AppendChunk on an existing row of a Jet 4 MDB server keyset is not recorded");
            return false;
        }
        NativeVariant* rawCell = Args.Cell(dataArg);
        VarType rawVt = rawCell->Type;
        NativeVariant derefCopy = default;
        NativeVariant* cell = rawCell;
        VarType vt = rawVt;
        if ((rawVt & VarType.ByRef) != 0)
        {
            if (isMdb)
            {
                refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkArg", $"Field.AppendChunk with ByRef argument ({rawVt}) on Jet 4 MDB is not recorded");
                return false;
            }
            if (_frame.Mode != EditMode.AddNew)
            {
                refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkExistingRow", "Field.AppendChunk with ByRef argument on an existing row is not recorded");
                return false;
            }
            if (rawVt == (VarType.ByRef | VarType.Bstr))
            {
                derefCopy = ByRefValues.Dereference(rawCell);
                cell = &derefCopy;
                vt = derefCopy.Type;
            }
            else if (rawVt == (VarType.ByRef | VarType.Variant))
            {
                derefCopy = ByRefValues.Dereference(rawCell);
                if (derefCopy.Type != VarType.Bstr)
                {
                    refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkArg", $"Field.AppendChunk with ByRef Variant holding {derefCopy.Type} is not recorded");
                    return false;
                }
                cell = &derefCopy;
                vt = derefCopy.Type;
            }
            else
            {
                refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkArg", $"Field.AppendChunk with ByRef argument ({rawVt}) is not recorded");
                return false;
            }
        }
        if (_frame.Mode == EditMode.AddNew && _failedAddPut)
        {
            refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkPoisoned", "Field.AppendChunk on a poisoned AddNew buffer is not recorded");
            return false;
        }
        if (_directPutColumns is not null && _directPutColumns.Contains(ordinal))
        {
            refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkAfterPut", "Field.AppendChunk after Field.Value put on the same column in the same edit is not recorded");
            return false;
        }

        ColumnDescriptor col = _columnMap[ordinal];
        if (col.TypeCode is not (NativeTypes.Ole or NativeTypes.Memo))
        {
            refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkType", $"Field.AppendChunk on column '{col.Name}' (type {col.TypeCode}) is not recorded");
            return false;
        }
        if (col.TypeCode == NativeTypes.Memo && _chunkFailedOddMemo is not null && _chunkFailedOddMemo.Contains(ordinal))
        {
            refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkArg", "Field.AppendChunk on Memo after a failed odd-byte UI1 AppendChunk in the same edit is not recorded");
            return false;
        }
        if (vt is VarType.Empty or VarType.I4)
        {
            if (_frame.Mode != EditMode.AddNew)
            {
                refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkExistingRow", $"Field.AppendChunk({vt}) on an existing row is not recorded");
                return false;
            }
            // evidence/r-q101-ready-gate/ado-appendchunk-and-binary-cursor-accdb (ac0e9be10d.a1 calls 95-96, 107-108):
            // AppendChunk(VT_EMPTY) and AppendChunk(VT_I4) fail 0x800A0BB9 (ADODB.Field, helpContext 1240641,
            // Field IErrorInfo) without poisoning an active AddNew buffer.
            refusal = AdoObject.AdoFailure(AdoErrors.ArgumentsWrongType, "ADODB.Field", errorIid);
            return false;
        }

        if (col.TypeCode == NativeTypes.Ole)
        {
            if (vt == VarType.Null)
            {
                if (_frame.Mode != EditMode.AddNew)
                {
                    refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkExistingRow", "Field.AppendChunk(Null) on an existing row is not recorded");
                    return false;
                }
                if ((_chunkBinary is not null && _chunkBinary.ContainsKey(ordinal))
                    || (_chunkNull is not null && _chunkNull.Contains(ordinal))
                    || (_chunkEmpty is not null && _chunkEmpty.Contains(ordinal))
                    || (_chunkEmptyBstr is not null && _chunkEmptyBstr.Contains(ordinal)))
                {
                    refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkNullAfterData", "Field.AppendChunk(Null) after a prior chunk in the same edit is not recorded");
                    return false;
                }
                NativeVariant nullVar = new() { Vt = (ushort)VarType.Null };
                EditOutcome res = _frame.Assign(col, in nullVar);
                if (!res.Succeeded)
                {
                    MapAppendChunkAssignFailure(res, in nullVar, col, errorIid, out providerError, out refusal);
                    return false;
                }
                (_chunkNull ??= []).Add(ordinal);
                return true;
            }
            if (vt == VarType.Bstr)
            {
                if (_frame.Mode != EditMode.AddNew)
                {
                    refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkExistingRow", "Field.AppendChunk(BSTR) on LongBinary on an existing row is not recorded");
                    return false;
                }
                ReadOnlySpan<byte> bstrBytes = Bstrs.Bytes(cell->Pointer);
                if (bstrBytes.Length == 0)
                {
                    if ((_chunkBinary is not null && _chunkBinary.ContainsKey(ordinal))
                        || (_chunkNull is not null && _chunkNull.Contains(ordinal))
                        || (_chunkEmpty is not null && _chunkEmpty.Contains(ordinal))
                        || (_chunkEmptyBstr is not null && _chunkEmptyBstr.Contains(ordinal)))
                    {
                        refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkEmptyAfterData", "Field.AppendChunk(\"\") on LongBinary after a prior chunk in the same edit is not recorded");
                        return false;
                    }
                    // evidence/r-q108-ready-gate/ado-appendchunk-and-readonly-actions-accdb-mdb (1f936240d0.a1 calls 86,
                    // 89-90 ACCDB; 360, 363-364 Jet 4 MDB): AppendChunk(BSTR "") on LongBinary during AddNew stores
                    // VT_NULL with ActualSize == 0.
                    NativeVariant nullVar = new() { Vt = (ushort)VarType.Null };
                    EditOutcome res = _frame.Assign(col, in nullVar);
                    if (!res.Succeeded)
                    {
                        MapAppendChunkAssignFailure(res, in nullVar, col, errorIid, out providerError, out refusal);
                        return false;
                    }
                    (_chunkEmptyBstr ??= []).Add(ordinal);
                    return true;
                }
                int evenLen = bstrBytes.Length & ~1;
                if (evenLen == 0)
                {
                    refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkArg", $"Field.AppendChunk on LongBinary column '{col.Name}' with {bstrBytes.Length}-byte BSTR is not recorded");
                    return false;
                }
                if (_chunkNull is not null && _chunkNull.Contains(ordinal))
                {
                    refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkAfterNull", "Field.AppendChunk with non-empty data after Null chunk in the same edit is not recorded");
                    return false;
                }
                if (_chunkEmptyBstr is not null && _chunkEmptyBstr.Contains(ordinal))
                {
                    refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkAfterEmpty", "Field.AppendChunk with non-empty data after empty BSTR on LongBinary in the same edit is not recorded");
                    return false;
                }
                if (!EnsureEditingForAppendChunk(out bool startedBstrEdit, out providerError, out refusal))
                {
                    return false;
                }
                _chunkEmpty?.Remove(ordinal);
                return AppendBinaryChunkBytes(ordinal, col, bstrBytes[..evenLen], startedBstrEdit, errorIid, out providerError, out refusal);
            }
            if (vt != (VarType.Array | VarType.UI1) || cell->Pointer == 0)
            {
                refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkArg", $"Field.AppendChunk on LongBinary column '{col.Name}' with VarType {vt} is not recorded");
                return false;
            }
            (int Lower, int Count)[] shape = SafeArrays.Shape(cell->Pointer);
            if (shape.Length != 1 || shape[0].Lower != 0)
            {
                refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkArg", $"Field.AppendChunk on LongBinary column '{col.Name}' with {shape.Length}-D array (lower={(shape.Length > 0 ? shape[0].Lower : 0)}) is not recorded");
                return false;
            }
            int chunkLen = shape[0].Count;
            if (chunkLen == 0)
            {
                if (isMdb)
                {
                    refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkArg", $"Field.AppendChunk on LongBinary column '{col.Name}' with 0-byte UI1 array on Jet 4 MDB is not recorded");
                    return false;
                }
                if (_frame.Mode != EditMode.AddNew)
                {
                    refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkExistingRow", "Field.AppendChunk(empty array) on an existing row is not recorded");
                    return false;
                }
                if ((_chunkBinary is not null && _chunkBinary.ContainsKey(ordinal))
                    || (_chunkNull is not null && _chunkNull.Contains(ordinal))
                    || (_chunkEmpty is not null && _chunkEmpty.Contains(ordinal))
                    || (_chunkEmptyBstr is not null && _chunkEmptyBstr.Contains(ordinal)))
                {
                    refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkEmptyAfterData", "Field.AppendChunk(empty array) after a prior chunk in the same edit is not recorded");
                    return false;
                }
                NativeVariant nullVar = new() { Vt = (ushort)VarType.Null };
                EditOutcome res = _frame.Assign(col, in nullVar);
                if (!res.Succeeded)
                {
                    MapAppendChunkAssignFailure(res, in nullVar, col, errorIid, out providerError, out refusal);
                    return false;
                }
                (_chunkEmpty ??= []).Add(ordinal);
                return true;
            }
            if (_chunkNull is not null && _chunkNull.Contains(ordinal))
            {
                refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkAfterNull", "Field.AppendChunk with non-empty data after Null chunk in the same edit is not recorded");
                return false;
            }
            if (_chunkEmptyBstr is not null && _chunkEmptyBstr.Contains(ordinal))
            {
                refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkAfterEmpty", "Field.AppendChunk with non-empty data after empty BSTR on LongBinary in the same edit is not recorded");
                return false;
            }
            if (!EnsureEditingForAppendChunk(out bool startedBinEdit, out providerError, out refusal))
            {
                return false;
            }
            _chunkEmpty?.Remove(ordinal);
            ReadOnlySpan<byte> chunkSpan = new(SafeArrays.ElementPointer(cell->Pointer, 0), chunkLen);
            return AppendBinaryChunkBytes(ordinal, col, chunkSpan, startedBinEdit, errorIid, out providerError, out refusal);
        }

        // NativeTypes.Memo
        if (vt == VarType.Null)
        {
            if (_frame.Mode != EditMode.AddNew)
            {
                refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkExistingRow", "Field.AppendChunk(Null) on Memo on an existing row is not recorded");
                return false;
            }
            if ((_chunkText is not null && _chunkText.ContainsKey(ordinal))
                || (_chunkNull is not null && _chunkNull.Contains(ordinal))
                || (_chunkEmpty is not null && _chunkEmpty.Contains(ordinal)))
            {
                refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkNullAfterData", "Field.AppendChunk(Null) after a prior chunk in the same edit is not recorded");
                return false;
            }
            // evidence/r-q101-ready-gate/ado-appendchunk-and-binary-cursor-accdb (ac0e9be10d.a1 calls 91, 210-211):
            // AppendChunk(VT_NULL) on Memo during AddNew persists VT_BSTR "" (ActualSize == 0).
            using OwnedVariant emptyText = OwnedVariant.FromText("");
            EditOutcome res = _frame.Assign(col, in *emptyText.Pointer);
            if (!res.Succeeded)
            {
                MapAppendChunkAssignFailure(res, in *emptyText.Pointer, col, errorIid, out providerError, out refusal);
                return false;
            }
            (_chunkNull ??= []).Add(ordinal);
            return true;
        }
        if (vt == VarType.Bstr)
        {
            ReadOnlySpan<byte> rawBytes = Bstrs.Bytes(cell->Pointer);
            if (rawBytes.Length == 0)
            {
                if (_frame.Mode != EditMode.AddNew)
                {
                    refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkExistingRow", "Field.AppendChunk(\"\") on Memo on an existing row is not recorded");
                    return false;
                }
                if ((_chunkText is not null && _chunkText.ContainsKey(ordinal))
                    || (_chunkNull is not null && _chunkNull.Contains(ordinal))
                    || (_chunkEmpty is not null && _chunkEmpty.Contains(ordinal)))
                {
                    refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkEmptyAfterData", "Field.AppendChunk(\"\") after a prior chunk in the same edit is not recorded");
                    return false;
                }
                // evidence/r-q101-ready-gate/ado-appendchunk-and-binary-cursor-accdb (ac0e9be10d.a1 calls 80-81, 86, 180-181, 195-196):
                // 0-byte "" alone stores VT_NULL (ActualSize == 0); followed by non-empty text stores the non-empty text.
                NativeVariant nullVar = new() { Vt = (ushort)VarType.Null };
                EditOutcome res = _frame.Assign(col, in nullVar);
                if (!res.Succeeded)
                {
                    MapAppendChunkAssignFailure(res, in nullVar, col, errorIid, out providerError, out refusal);
                    return false;
                }
                (_chunkEmpty ??= []).Add(ordinal);
                return true;
            }
            int evenLen = rawBytes.Length & ~1;
            if (evenLen == 0)
            {
                refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkArg", $"Field.AppendChunk on Memo column '{col.Name}' with 1-byte BSTR is not recorded");
                return false;
            }
            if ((rawBytes.Length & 1) != 0 && isMdb)
            {
                refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkArg", $"Field.AppendChunk on Memo column '{col.Name}' with odd-byte ({rawBytes.Length}-byte) BSTR on Jet 4 MDB is not recorded");
                return false;
            }
            if ((rawBytes.Length & 1) != 0 && _frame.Mode != EditMode.AddNew)
            {
                refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkExistingRow", "Field.AppendChunk with odd-byte BSTR on Memo on an existing row is not recorded");
                return false;
            }
            if (_chunkNull is not null && _chunkNull.Contains(ordinal))
            {
                refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkAfterNull", "Field.AppendChunk with text after Null chunk in the same edit is not recorded");
                return false;
            }
            if (!EnsureEditingForAppendChunk(out bool startedMemoEdit, out providerError, out refusal))
            {
                return false;
            }
            _chunkEmpty?.Remove(ordinal);
            string piece = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, char>(rawBytes[..evenLen]).ToString();
            return AppendMemoChunkText(ordinal, col, piece, startedMemoEdit, errorIid, out providerError, out refusal);
        }
        if (vt == (VarType.Array | VarType.UI1) && cell->Pointer != 0)
        {
            if (_frame.Mode != EditMode.AddNew)
            {
                refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkExistingRow", "Field.AppendChunk(byte[]) on Memo on an existing row is not recorded");
                return false;
            }
            (int Lower, int Count)[] shape = SafeArrays.Shape(cell->Pointer);
            if (shape.Length != 1 || shape[0].Lower != 0)
            {
                refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkArg", $"Field.AppendChunk on Memo column '{col.Name}' with {shape.Length}-D array (lower={(shape.Length > 0 ? shape[0].Lower : 0)}) is not recorded");
                return false;
            }
            int byteLen = shape[0].Count;
            if (byteLen == 0)
            {
                refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkArg", $"Field.AppendChunk on Memo column '{col.Name}' with 0-byte UI1 array is not recorded");
                return false;
            }
            if ((byteLen & 1) != 0)
            {
                if ((_chunkText is not null && _chunkText.ContainsKey(ordinal))
                    || (_chunkNull is not null && _chunkNull.Contains(ordinal))
                    || (_chunkEmpty is not null && _chunkEmpty.Contains(ordinal)))
                {
                    refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkArg", "Field.AppendChunk with odd-byte UI1 array on Memo after a prior chunk in the same edit is not recorded");
                    return false;
                }
                // evidence/r-q108-ready-gate/ado-appendchunk-and-readonly-actions-accdb-mdb (1f936240d0.a1 calls 69,
                // 70-74 & ha1 ACCDB; 343, 344-348 & hm1 Jet 4 MDB): odd-byte VT_ARRAY|VT_UI1 on a fresh Memo field
                // during AddNew over a server keyset initializes the Memo field to empty string "" (persisted on
                // subsequent Update() as a 0-byte empty string, NOT NULL) and fails 0x80004005 (E_FAIL, Provider
                // "Unspecified error", helpContext 1240640, Field IID) without poisoning AddNew.
                using OwnedVariant emptyText = OwnedVariant.FromText("");
                EditOutcome initRes = _frame.Assign(col, in *emptyText.Pointer);
                if (!initRes.Succeeded)
                {
                    MapAppendChunkAssignFailure(initRes, in *emptyText.Pointer, col, errorIid, out providerError, out refusal);
                    return false;
                }
                (_chunkFailedOddMemo ??= []).Add(ordinal);
                providerError = AdoSqlErrors.UnspecifiedErrorOn(errorIid);
                return false;
            }
            if (_chunkNull is not null && _chunkNull.Contains(ordinal))
            {
                refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkAfterNull", "Field.AppendChunk with bytes after Null chunk in the same edit is not recorded");
                return false;
            }
            if (!EnsureEditingForAppendChunk(out bool startedMemoBinEdit, out providerError, out refusal))
            {
                return false;
            }
            _chunkEmpty?.Remove(ordinal);
            ReadOnlySpan<byte> bytesSpan = new(SafeArrays.ElementPointer(cell->Pointer, 0), byteLen);
            string piece = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, char>(bytesSpan).ToString();
            return AppendMemoChunkText(ordinal, col, piece, startedMemoBinEdit, errorIid, out providerError, out refusal);
        }

        refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkArg", $"Field.AppendChunk on Memo column '{col.Name}' with VarType {vt} is not recorded");
        return false;
    }

    private bool AppendBinaryChunkBytes(
        int ordinal,
        ColumnDescriptor col,
        ReadOnlySpan<byte> chunkSpan,
        bool startedImplicitEdit,
        in Guid errorIid,
        out MappedProviderError? providerError,
        out Failure? refusal)
    {
        providerError = null;
        refusal = null;
        byte[] combined;
        if (_chunkBinary is not null && _chunkBinary.TryGetValue(ordinal, out byte[]? prior))
        {
            combined = new byte[checked(prior.Length + chunkSpan.Length)];
            prior.CopyTo(combined, 0);
            chunkSpan.CopyTo(combined.AsSpan(prior.Length));
        }
        else
        {
            combined = chunkSpan.ToArray();
        }
        nint psa = SafeArrays.Create(VarType.UI1, (0, combined.Length));
        combined.CopyTo(new Span<byte>(SafeArrays.ElementPointer(psa, 0), combined.Length));
        using OwnedVariant binVar = OwnedVariant.TakeArray(psa, VarType.UI1);
        EditOutcome binRes = _frame!.Assign(col, in *binVar.Pointer);
        if (!binRes.Succeeded)
        {
            if (startedImplicitEdit)
            {
                _frame.Discard();
                ReleaseExternalEditLock(transferToTransaction: false);
                DisposeOriginalSnapshot();
            }
            MapAppendChunkAssignFailure(binRes, in *binVar.Pointer, col, errorIid, out providerError, out refusal);
            return false;
        }
        (_chunkBinary ??= [])[ordinal] = combined;
        return true;
    }

    private bool AppendMemoChunkText(
        int ordinal,
        ColumnDescriptor col,
        string piece,
        bool startedImplicitEdit,
        in Guid errorIid,
        out MappedProviderError? providerError,
        out Failure? refusal)
    {
        providerError = null;
        refusal = null;
        string combined = _chunkText is not null && _chunkText.TryGetValue(ordinal, out string? priorText)
            ? priorText + piece
            : piece;
        using OwnedVariant textVar = OwnedVariant.FromText(combined);
        EditOutcome memoRes = _frame!.Assign(col, in *textVar.Pointer);
        if (!memoRes.Succeeded)
        {
            if (startedImplicitEdit)
            {
                _frame.Discard();
                ReleaseExternalEditLock(transferToTransaction: false);
                DisposeOriginalSnapshot();
            }
            MapAppendChunkAssignFailure(memoRes, in *textVar.Pointer, col, errorIid, out providerError, out refusal);
            return false;
        }
        (_chunkText ??= [])[ordinal] = combined;
        return true;
    }

    private bool EnsureEditingForAppendChunk(out bool startedImplicitEdit, out MappedProviderError? providerError, out Failure? refusal)
    {
        startedImplicitEdit = false;
        providerError = null;
        refusal = null;
        if (_frame!.Mode != EditMode.None)
        {
            return true;
        }
        if (!TryAcquireExternalEditLockForCurrentRow(out providerError))
        {
            DisposeFetchedRow();
            return false;
        }
        EditOutcome editRes = _frame.Edit();
        if (!editRes.Succeeded)
        {
            ReleaseExternalEditLock(transferToTransaction: false);
            DisposeFetchedRow();
            MapEditOutcome(editRes, isAccdbOptimistic: IsOptimisticKeyset, out providerError, out refusal);
            return false;
        }
        _recordStatus = 0;
        bool staleFetched = false;
        if (IsOptimisticKeyset
            && _fetchedRowIndex == _currentIndex
            && _currentIndex >= 0
            && _currentIndex < _rowIds.Count
            && _fetchedRowId == _rowIds[_currentIndex]
            && _fetchedRawRow is not null)
        {
            staleFetched = !TryRowBytesEqual(_fetchedRowId, _fetchedRawRow.AsSpan(0, _fetchedRawRowLen));
        }
        _staleFetchedConflict = staleFetched;
        if (staleFetched && _fetchedRawRow is not null)
        {
            CaptureOriginalSnapshotFromFetchedBytes(_fetchedRawRow.AsSpan(0, _fetchedRawRowLen));
        }
        else
        {
            CaptureOriginalSnapshot(fromFrame: false);
        }
        _pendingDateTime2BstrColumns?.Clear();
        startedImplicitEdit = true;
        return true;
    }

    private static void MapAppendChunkAssignFailure(
        EditOutcome assignRes,
        in NativeVariant incoming,
        ColumnDescriptor col,
        in Guid errorIid,
        out MappedProviderError? providerError,
        out Failure? refusal)
    {
        providerError = null;
        refusal = null;
        if (assignRes.Error is { } mutErr)
        {
            providerError = AdoEditErrors.MapAssignError(mutErr, in incoming, col, SessionLocale.Lcid, errorIid, out refusal);
        }
        else if (AdoEditErrors.TryMapOpenAssignError(assignRes.Open, in incoming, col, SessionLocale.Lcid, errorIid) is { } openErr)
        {
            providerError = openErr;
        }
        else
        {
            refusal = AdoEditErrors.MapOpen(assignRes.Open, assignRes.Detail);
        }
    }

    private bool TryAcquireExternalEditLockForCurrentRow(out MappedProviderError? providerError)
    {
        providerError = null;
        if (!_lockPessimistic
            || !_session.Core.HasExternalLockFile
            || _externalLockedPage != 0
            || _deletedCurrent
            || _currentIndex < 0
            || _currentIndex >= _rowIds.Count)
        {
            return true;
        }

        RowId row = _rowIds[_currentIndex];
        ulong page = row.Page;
        if (_session.LockingMode == 0)
        {
            // evidence/r-q100-ready-gate/lock-xproc-pessimistic-page-vs-row-and-timeout-accdb-mdb (9e1e971ea2.a1
            // calls a:30, b:20, b:22, a:151, b:157, b:159): Jet OLEDB:Database Locking Mode = 0 holds a page-level lock
            // on the edited row's 4 KB page; peer pessimistic edits on the same page fail 0x80004005 / 5003218 / IID_IRowset
            // with holder user and machine.
            if (!_session.Core.TryAcquireExternalPageLock(page, LockWaitPolicy.Default, out string holderUser, out string holderMachine, out ExternalPageLockConflict conflict))
            {
                providerError = conflict == ExternalPageLockConflict.RowLocked
                    ? AdoSqlErrors.CurrentlyLockedOnRowsetEdit(null, null)
                    : AdoSqlErrors.CurrentlyLockedOnRowsetEdit(holderUser, holderMachine);
                return false;
            }
            _externalLockedPage = page;
            _externalLockedRowSlot = -1;
            _externalLockIsRowLevel = false;
            return true;
        }

        // evidence/r-q100-ready-gate/lock-xproc-pessimistic-page-vs-row-and-timeout-accdb-mdb (9e1e971ea2.a1
        // calls a:59, b:49..52, a:179, b:186..189): Jet OLEDB:Database Locking Mode = 1 (and default) holds a row-level
        // lock on (page, rowSlot) plus a shared lock on the page; peer row-level edits on another row of the same page
        // succeed while editing the same row fails 0x80004005 / 5003218 / IID_IRowset bare "Could not update; currently locked.".
        if (!_session.Core.TryAcquireExternalRowLock(page, row.Row, LockWaitPolicy.Default, out string rowHolderUser, out string rowHolderMachine, out ExternalPageLockConflict rowConflict))
        {
            providerError = rowConflict == ExternalPageLockConflict.RowLocked
                ? AdoSqlErrors.CurrentlyLockedOnRowsetEdit(null, null)
                : AdoSqlErrors.CurrentlyLockedOnRowsetEdit(rowHolderUser, rowHolderMachine);
            return false;
        }
        _externalLockedPage = page;
        _externalLockedRowSlot = row.Row;
        _externalLockIsRowLevel = true;
        return true;
    }

    private void ReleaseExternalEditLock(bool transferToTransaction)
    {
        if (_externalLockedPage == 0)
        {
            return;
        }
        ulong page = _externalLockedPage;
        int rowSlot = _externalLockedRowSlot;
        bool isRowLevel = _externalLockIsRowLevel;
        _externalLockedPage = 0;
        _externalLockedRowSlot = -1;
        _externalLockIsRowLevel = false;

        if (transferToTransaction && _session.Transactions.Depth > 0)
        {
            if (isRowLevel)
            {
                _session.TrackTxnExternalRowLock(page, rowSlot);
            }
            else
            {
                _session.TrackTxnExternalPageLock(page);
            }
            return;
        }

        if (isRowLevel)
        {
            _session.Core.ReleaseExternalRowLock(page, rowSlot);
        }
        else
        {
            _session.Core.ReleaseExternalPageLock(page);
        }
    }
}
