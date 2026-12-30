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

namespace CalcDb.Com.Ado;

/// <summary>Lifecycle state of one buffered row in a client-side <see cref="ClientRowBuffer"/> (W-09/edit-client-batch).</summary>
internal enum ClientRowState : byte
{
    /// <summary>Unmodified against the server (<c>adRecUnmodified = 8</c>, or <c>adRecOK = 0</c> right after immediate <c>(3,3,3)</c> <c>Update</c>).</summary>
    Clean,

    /// <summary>Staged <c>AddNew</c> not yet flushed (<c>adRecNew = 1</c>, <c>EditMode = 2</c>).</summary>
    New,

    /// <summary>Staged modification to an existing row not yet flushed (<c>adRecModified = 2</c>, <c>EditMode = 1</c>).</summary>
    Modified,

    /// <summary>Staged <c>Delete</c> of an existing row not yet flushed (<c>adRecDeleted = 4</c>, <c>EditMode = 4</c>).</summary>
    Deleted,

    /// <summary>Removed from the buffer (committed delete, cancelled/deleted <c>AddNew</c>, or removed by <c>Resync</c>; <c>adRecDBDeleted = 262144</c>).</summary>
    Purged,
}

/// <summary>
/// One buffered row inside a client-side <see cref="ClientRowBuffer"/> (W-09/edit-client-batch; R-ADO-1 ADO-BATCH,
/// ADO-VALUES, r-q48-ado-batch-edits). Holds the three ADO value channels (<see cref="Current"/>, <see cref="Original"/>,
/// <see cref="Underlying"/>), per-column dirty bits for <c>Update Criteria = adCriteriaUpdCols (2)</c>, conflict status,
/// stable bookmark ID, and staging sequence for deterministic <c>UpdateBatch</c> ordering.
/// </summary>
internal sealed class ClientRow : IDisposable
{
    public ClientRow(
        long bookmarkId,
        RowId? storedRowId,
        OwnedVariant[] current,
        OwnedVariant[] original,
        OwnedVariant[] underlying,
        ClientRowState state,
        long stagingOrder,
        bool isPersistedNew = false)
    {
        BookmarkId = bookmarkId;
        StoredRowId = storedRowId;
        Current = current;
        Original = original;
        Underlying = underlying;
        ModifiedColumns = new bool[current.Length];
        State = state;
        StagingOrder = stagingOrder;
        IsPersistedNew = isPersistedNew;
    }

    public long BookmarkId { get; }

    public RowId? StoredRowId { get; set; }

    public OwnedVariant[] Current { get; private set; }

    public OwnedVariant[] Original { get; private set; }

    public OwnedVariant[] Underlying { get; private set; }

    public bool[] ModifiedColumns { get; }

    public ClientRowState State { get; set; }

    /// <summary>True when this <c>New</c> row was loaded from ADTG/XML persistence so non-AutoNumber <c>Null</c> cells override table <c>DefaultValue</c>s on reconnected <c>UpdateBatch</c> (BUG-CRB-091).</summary>
    public bool IsPersistedNew { get; set; }

    /// <summary>True when the last <c>UpdateBatch</c> failed with <c>0x80040E38</c> on this row (<c>adRecConcurrencyViolation = 2048</c>).</summary>
    public bool ConcurrencyConflict { get; set; }

    /// <summary>True while this row is a member of <c>Filter = adFilterConflictingRecords (5)</c>.</summary>
    public bool InConflictingGroup { get; set; }

    /// <summary>True while this row is a member of <c>Filter = adFilterAffectedRecords (2)</c>.</summary>
    public bool InAffectedGroup { get; set; }

    /// <summary>True between a local <c>Field.Value</c> put and local <c>Update()</c> / implicit move commit.</summary>
    public bool HasUnpostedPut { get; set; }

    /// <summary>True between <c>AddNew()</c> and local <c>Update()</c> / implicit move commit / cancel (covers zero-put pending adds).</summary>
    public bool HasUnpostedAdd { get; set; }

    /// <summary>True immediately after a successful immediate <c>(3,3,3)</c> <c>Update()</c> so <c>Status</c> reads <c>0</c> (<c>adRecOK</c>; r-q48-ado-batch-edits/client-deferred-vs-immediate-accdb, r-q48-ado-batch-edits/client-deferred-vs-immediate-mdb).</summary>
    public bool ImmediateOk { get; set; }

    /// <summary>Monotonic sequence assigned when a row enters pending state (for staging-order <c>UpdateBatch</c>).</summary>
    public long StagingOrder { get; set; }

    /// <summary>Accumulated <c>Field.AppendChunk</c> binary buffers keyed by column ordinal during an unposted <c>AddNew</c>.</summary>
    public Dictionary<int, byte[]>? ChunkBinary { get; set; }

    /// <summary>Accumulated <c>Field.AppendChunk</c> text buffers keyed by column ordinal during an unposted <c>AddNew</c>.</summary>
    public Dictionary<int, string>? ChunkText { get; set; }

    /// <summary>Column ordinals on this row that received <c>Field.AppendChunk(VT_NULL)</c> during the current <c>AddNew</c>.</summary>
    public HashSet<int>? ChunkNullOrdinals { get; set; }

    /// <summary>Column ordinals on this row that staged an unrecorded readback/persistence chunk (e.g. odd-byte <c>VT_UI1</c> on Memo or <c>VT_NULL</c> on LongBinary/Memo).</summary>
    public HashSet<int>? UnrecordedAppendChunkOrdinals { get; set; }

    /// <summary>Column ordinals on this row modified via direct <c>Field.Value</c> put during the current <c>AddNew</c>.</summary>
    public HashSet<int>? DirectPutColumns { get; set; }

    public bool HasAppendChunkState(int ordinal) =>
        (ChunkBinary is not null && ChunkBinary.ContainsKey(ordinal))
        || (ChunkText is not null && ChunkText.ContainsKey(ordinal))
        || (ChunkNullOrdinals is not null && ChunkNullOrdinals.Contains(ordinal))
        || (UnrecordedAppendChunkOrdinals is not null && UnrecordedAppendChunkOrdinals.Contains(ordinal));

    public void ClearAppendChunkState()
    {
        ChunkBinary?.Clear();
        ChunkText?.Clear();
        ChunkNullOrdinals?.Clear();
        UnrecordedAppendChunkOrdinals?.Clear();
        DirectPutColumns?.Clear();
    }

    public bool IsPending => State is ClientRowState.New or ClientRowState.Modified or ClientRowState.Deleted;

    public int StatusValue => State switch
    {
        ClientRowState.Clean => ImmediateOk ? 0 : 8,
        ClientRowState.New => 1 | (ConcurrencyConflict ? 2048 : 0),
        ClientRowState.Modified => 2 | (ConcurrencyConflict ? 2048 : 0),
        ClientRowState.Deleted => 4 | (ConcurrencyConflict ? 2048 : 0),
        ClientRowState.Purged => 262144,
        _ => 8,
    };

    public int EditModeValue => State switch
    {
        ClientRowState.Clean => 0,
        ClientRowState.New => 2,
        ClientRowState.Modified => 1,
        ClientRowState.Deleted => 4,
        ClientRowState.Purged => 0,
        _ => 0,
    };

    public void SetCurrent(int ordinal, OwnedVariant value)
    {
        Current[ordinal].Dispose();
        Current[ordinal] = value;
    }

    public void SetOriginal(int ordinal, OwnedVariant value)
    {
        Original[ordinal].Dispose();
        Original[ordinal] = value;
    }

    public void SetUnderlying(int ordinal, OwnedVariant value)
    {
        Underlying[ordinal].Dispose();
        Underlying[ordinal] = value;
    }

    public void RevertToOriginal()
    {
        for (int i = 0; i < Current.Length; i++)
        {
            SetCurrent(i, Original[i].CopyPreservingReference());
            ModifiedColumns[i] = false;
        }
        State = ClientRowState.Clean;
        ConcurrencyConflict = false;
        InConflictingGroup = false;
        InAffectedGroup = false;
        HasUnpostedPut = false;
        HasUnpostedAdd = false;
        ImmediateOk = false;
        IsPersistedNew = false;
        StagingOrder = 0;
        ClearAppendChunkState();
    }

    public void AcceptCurrentAsClean(bool immediateOk)
    {
        for (int i = 0; i < Current.Length; i++)
        {
            SetOriginal(i, Current[i].CopyPreservingReference());
            SetUnderlying(i, Current[i].CopyPreservingReference());
            ModifiedColumns[i] = false;
        }
        State = ClientRowState.Clean;
        ConcurrencyConflict = false;
        InConflictingGroup = false;
        InAffectedGroup = false;
        HasUnpostedPut = false;
        HasUnpostedAdd = false;
        ImmediateOk = immediateOk;
        IsPersistedNew = false;
        StagingOrder = 0;
        ClearAppendChunkState();
    }

    /// <summary>
    /// Transition this row to <see cref="ClientRowState.Purged"/> in O(1), immediately disposing all native
    /// <see cref="OwnedVariant"/> BSTR/SAFEARRAY payloads and clearing cached row addresses while keeping
    /// <see cref="StatusValue"/> (<c>262144</c> / <c>adRecDBDeleted</c>) intact for held cursor/clone references (BUG-CRB-091).
    /// </summary>
    public void Purge()
    {
        if (State == ClientRowState.Purged)
        {
            return;
        }
        DisposeVariants();
        State = ClientRowState.Purged;
        StoredRowId = null;
        ConcurrencyConflict = false;
        InConflictingGroup = false;
        InAffectedGroup = false;
        HasUnpostedPut = false;
        HasUnpostedAdd = false;
        ImmediateOk = false;
        IsPersistedNew = false;
        StagingOrder = 0;
        ClearAppendChunkState();
    }

    private void DisposeVariants()
    {
        for (int i = 0; i < Current.Length; i++)
        {
            Current[i].Dispose();
        }
        for (int i = 0; i < Original.Length; i++)
        {
            Original[i].Dispose();
        }
        for (int i = 0; i < Underlying.Length; i++)
        {
            Underlying[i].Dispose();
        }
        Current = [];
        Original = [];
        Underlying = [];
    }

    public void Dispose() => DisposeVariants();
}

/// <summary>Outcome of one row attempted during <c>UpdateBatch</c> or immediate <c>(3,3,3)</c> flush.</summary>
internal readonly record struct BatchRowOutcome(
    ClientRow Row,
    bool Succeeded,
    MappedProviderError? ProviderError,
    Failure? Refusal);

/// <summary>
/// Shared client-side row buffer backing updatable client static Recordsets (<c>(3,3,4)</c> <c>adLockBatchOptimistic</c>
/// and <c>(3,3,3)</c> <c>adLockOptimistic</c>) and all their <c>Clone()</c>s on both ACCDB and Jet 4 MDB
/// (W-09/edit-client-batch; R-ADO-1 ADO-BATCH, ADO-BATCH-SCOPE, ADO-VALUES, ADO-TXN, r-q48-ado-batch-edits).
/// All database writes execute through CalcDb's single ISAM <see cref="EditFrame"/> and the connection's
/// <see cref="TransactionCoordinator"/> so transactions, constraints, AutoNumber generation, and page-0 commit
/// counters stay unified with every other CalcDb write path.
/// </summary>
internal sealed unsafe class ClientRowBuffer
{
    private AdoOpenSession? _session;
    private readonly string _persistedTableName;
    private readonly int[] _persistedPkSelectedOrdinals;
    private string _tableName;
    private TableDefinition? _table;
    private TableEditContext? _editContext;
    private readonly AdoFieldDescriptor[] _columns;
    private ColumnDescriptor[]? _columnMap;
    private int[] _pkSelectedOrdinals;
    private readonly string[] _baseColumnNames;
    private readonly bool _liveBinaryGuard;
    private readonly bool _isMdb;
    private readonly bool _isFabricated;
    private readonly List<ClientRow> _rows;
    private long _nextBookmarkId;
    private long _nextStagingOrder;
    private long _version;
    private Failure? _unrecordedAffectedFilterRefusal;
    private int _refCount = 1;
    private bool _disposed;

    private ClientRowBuffer(
        AdoOpenSession? session,
        string tableName,
        TableDefinition? table,
        TableEditContext? editContext,
        AdoFieldDescriptor[] columns,
        ColumnDescriptor[]? columnMap,
        int[] pkSelectedOrdinals,
        List<ClientRow> rows,
        string[]? baseColumnNames = null,
        bool liveBinaryGuard = false,
        long initialStagingOrder = 0,
        bool isFabricated = false)
    {
        _session = session;
        _persistedTableName = tableName;
        _persistedPkSelectedOrdinals = pkSelectedOrdinals;
        _tableName = tableName;
        _table = table;
        _editContext = editContext;
        _columns = columns;
        _columnMap = columnMap;
        _pkSelectedOrdinals = pkSelectedOrdinals;
        _baseColumnNames = baseColumnNames ?? [.. columns.Select((c, i) => columnMap is not null ? columnMap[i].Name : c.Name)];
        _liveBinaryGuard = liveBinaryGuard;
        _isMdb = session is not null && !session.Profile.IsAce;
        _isFabricated = isFabricated;
        _rows = rows;
        _nextBookmarkId = rows.Count;
        _nextStagingOrder = initialStagingOrder;
    }

    public bool IsFabricated => _isFabricated;

    public AdoFieldDescriptor[] Columns => _columns;

    public ColumnDescriptor[]? ColumnMap => _columnMap;

    public int[] PkSelectedOrdinals => _pkSelectedOrdinals;

    public string[] BaseColumnNames => _baseColumnNames;

    public IReadOnlyList<ClientRow> Rows => _rows;

    public AdoOpenSession? Session => _session;

    public bool IsDisconnected => _session is null;

    public bool IsLiveBinaryGuard => _liveBinaryGuard;

    public bool IsMdb => _isMdb;

    public string TableName => _tableName;

    public long Version => _version;

    public bool HasSharedClones => _refCount > 1;

    public int IndexOfRow(ClientRow row) => _rows.IndexOf(row);

    public void BumpVersion() => _version++;

    public void AddRef() => _refCount++;

    public void Release()
    {
        if (--_refCount > 0 || _disposed)
        {
            return;
        }
        _disposed = true;
        foreach (ClientRow row in _rows)
        {
            row.Dispose();
        }
        _rows.Clear();
    }

    public static ClientRowBuffer? TryOpenTable(
        AdoOpenSession session,
        string tableName,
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
            refusal = Failure.NotImplemented($"Client batch table definition failure for '{tableName}': {defFail}");
            return null;
        }
        TableEditContext? editContext = session.EditContext(entry, out string? editFail);
        if (editContext is null)
        {
            refusal = Failure.NotImplemented($"Client batch edit context failure for '{tableName}': {editFail}");
            return null;
        }

        PrivateOverlay? overlay = session.Transactions.OverlayOf(session.Cache);
        ulong extent = PageAllocator.ExtentOf(session.Cache, session.PageCount, overlay);
        using RowReader? reader = RowReader.Open(new PageSource(session.Cache, overlay), session.Format, table, extent, out TraversalFailure? tf);
        if (reader is null)
        {
            refusal = Failure.NotImplemented($"Client batch table scan failure for '{tableName}': {tf?.Predicate}");
            return null;
        }

        IReadOnlyList<ComplexColumnInfo>? complexInfos = session.Sql.ComplexColumns(tableName, table, out _);
        AdoFieldDescriptor[] columns = [.. table.Columns.Select(c =>
        {
            ComplexColumnInfo? info = c.TypeCode == NativeTypes.Complex
                ? complexInfos?.FirstOrDefault(i => string.Equals(i.ColumnName, c.Name, StringComparison.OrdinalIgnoreCase))
                : null;
            return AdoFieldDescriptor.FromTableColumn(c, complexInfo: info, baseTableName: tableName);
        })];
        AdoFieldDescriptor.AssignClientKeyColumns(
            columns,
            tblName => string.Equals(tblName, tableName, StringComparison.OrdinalIgnoreCase) ? table : null,
            session.Format);
        bool hasBinaryOrOleColumn = columns.Any(static c => c.AdoType is 204 or 205);
        ColumnDescriptor[] columnMap = [.. table.Columns];
        int[] pkOrdinals = ResolvePrimaryKeyOrdinals(table, session.Format, columnMap);

        var rows = new List<ClientRow>();
        RowId? prev = null;
        long bookmarkId = 0;
        while (reader.Scan.Next(prev) is { } next)
        {
            reader.Position(next);
            ClientRow? buffered = MaterializeRow(session, ++bookmarkId, next, reader, columns, columnMap, out refusal);
            if (buffered is null)
            {
                DisposeList(rows);
                return null;
            }
            rows.Add(buffered);
            prev = next;
        }
        if (reader.Scan.LastFailure is { } scanFail)
        {
            DisposeList(rows);
            refusal = Failure.NotImplemented($"Client batch table scan failure for '{tableName}': {scanFail.Predicate}");
            return null;
        }

        return new ClientRowBuffer(session, tableName, table, editContext, columns, columnMap, pkOrdinals, rows, liveBinaryGuard: hasBinaryOrOleColumn);
    }

    public static ClientRowBuffer? TryOpenSelect(
        AdoOpenSession session,
        string sql,
        bool isSavedQuery,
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
            providerError = AdoSqlErrors.TryMap(failure!, isSavedQuery, out refusal, isSelect: !isSavedQuery);
            return null;
        }

        try
        {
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
                refusal = Failure.NotImplemented($"Client batch table definition failure for '{tableName}': {defFail}");
                return null;
            }
            TableEditContext? editContext = session.EditContext(entry, out string? editFail);
            if (editContext is null)
            {
                refusal = Failure.NotImplemented($"Client batch edit context failure for '{tableName}': {editFail}");
                return null;
            }

            SqlExecutionOptions execOptions = AdoSqlExecution.CreateOnDemandOptions(session.ActivePlanCache);
            using ISqlTempStore? tempStore = execOptions.TempStore;
            using SelectCursor? select = SelectCursor.Open(plan, session.SqlWithViews, ResultKind.Snapshot, null, execOptions, out failure);
            if (select is null)
            {
                providerError = AdoSqlErrors.TryMap(failure!, isSavedQuery, out refusal, isSelect: !isSavedQuery);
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
            bool hasBinaryOrOleColumn = false;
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
                    session.Format);
                if (columns[i].AdoType is 204 or 205)
                {
                    // r-str-ado-act/ado-persist opens (3,3,4) on SELECT * FROM K ORDER BY ID (which includes OLE B),
                    // edits T, and calls Save(); live (3,3,4) Field.Value/ActualSize are supported while unrecorded
                    // OriginalValue/UnderlyingValue/Put/Filter/Find/GetString stay guarded via liveBinaryGuard.
                    hasBinaryOrOleColumn = true;
                }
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
                    select.Read(0, out _, out SqlFailure? readFail);
                    if (readFail is { IsNotModelled: true, NotModelled: "NotModelled.RowOrder" })
                    {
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
            using RowReader? reader = RowReader.Open(new PageSource(session.Cache, overlay), session.Format, table, extent, out TraversalFailure? tf);
            if (reader is null)
            {
                refusal = Failure.NotImplemented($"Client batch RowReader failure for '{tableName}': {tf?.Predicate}");
                return null;
            }
            // r-q36-publication-bytes/feff-*, r-wire/ado-command-parameters #359/#602 (row 812 [FF FE FD] -> ""):
            // SQL SELECT client cursors round-trip uncompressed Text through ACE's compressed-text decode rules.
            reader.QueryTextRoundTrip = true;

            int[] pkOrdinals = ResolvePrimaryKeyOrdinals(table, session.Format, columnMap);
            var rows = new List<ClientRow>(rowIds.Count);
            long bookmarkId = 0;
            foreach (RowId rid in rowIds)
            {
                reader.Position(rid);
                ClientRow? buffered = MaterializeRow(session, ++bookmarkId, rid, reader, columns, columnMap, out refusal);
                if (buffered is null)
                {
                    DisposeList(rows);
                    return null;
                }
                rows.Add(buffered);
            }

            return new ClientRowBuffer(session, tableName, table, editContext, columns, columnMap, pkOrdinals, rows, liveBinaryGuard: hasBinaryOrOleColumn);
        }
        finally
        {
            plan.Dispose();
        }
    }

    /// <summary>
    /// Construct a disconnected <see cref="ClientRowBuffer"/> from a persisted ADTG or XML Recordset snapshot
    /// (R-ADO-1 ADO-PERSIST; r-str-ado-act/ado-persist, r-ado-1b/persist-roundtrip-typed, persist-stream-roundtrip,
    /// persist-reconnect-adtg, persist-reconnect-xml). Can later be bound to an open ACE connection via
    /// <see cref="TryBindToSession"/> for <c>UpdateBatch</c>.
    /// </summary>
    public static ClientRowBuffer FromPersisted(PersistedRecordsetData data)
    {
        int colCount = data.Columns.Length;
        var columns = new AdoFieldDescriptor[colCount];
        var baseColumnNames = new string[colCount];
        var pkList = new List<int>();
        string tableName = data.BaseTableName ?? "";
        for (int i = 0; i < colCount; i++)
        {
            PersistedColumn pc = data.Columns[i];
            columns[i] = pc.ToFieldDescriptor();
            baseColumnNames[i] = string.IsNullOrEmpty(pc.BaseColumnName) ? pc.Name : pc.BaseColumnName;
            if (string.IsNullOrEmpty(tableName) && !string.IsNullOrEmpty(pc.BaseTableName))
            {
                tableName = pc.BaseTableName;
            }
            if (pc.IsKeyColumn)
            {
                pkList.Add(i);
            }
        }

        var rows = new List<ClientRow>(data.Rows.Count);
        long bookmarkId = 0;
        long maxStaging = 0;
        foreach (PersistedRow pr in data.Rows)
        {
            var cur = new OwnedVariant[colCount];
            var orig = new OwnedVariant[colCount];
            var under = new OwnedVariant[colCount];
            for (int c = 0; c < colCount; c++)
            {
                cur[c] = pr.Current[c].CopyPreservingReference();
                orig[c] = pr.Original[c].CopyPreservingReference();
                under[c] = pr.State == ClientRowState.New
                    ? OwnedVariant.Null()
                    : pr.Original[c].CopyPreservingReference();
            }
            long staging = pr.StagingOrder;
            if (pr.State is ClientRowState.New or ClientRowState.Modified or ClientRowState.Deleted && staging <= 0)
            {
                staging = ++maxStaging;
            }
            else if (staging > maxStaging)
            {
                maxStaging = staging;
            }

            var row = new ClientRow(++bookmarkId, storedRowId: null, cur, orig, under, pr.State, staging, isPersistedNew: pr.State == ClientRowState.New);
            for (int c = 0; c < colCount; c++)
            {
                if (c < pr.ModifiedColumns.Length && pr.ModifiedColumns[c])
                {
                    row.ModifiedColumns[c] = true;
                }
                else if (pr.State == ClientRowState.New && cur[c].Type != VarType.Null)
                {
                    row.ModifiedColumns[c] = true;
                }
                else if (pr.State == ClientRowState.Modified && !VariantEquals(cur[c], orig[c]))
                {
                    row.ModifiedColumns[c] = true;
                }
            }
            rows.Add(row);
        }

        return new ClientRowBuffer(
            session: null,
            tableName,
            table: null,
            editContext: null,
            columns,
            columnMap: null,
            [.. pkList],
            rows,
            baseColumnNames,
            liveBinaryGuard: false,
            initialStagingOrder: maxStaging);
    }

    /// <summary>
    /// Construct an empty in-memory <see cref="ClientRowBuffer"/> for a fabricated connectionless Recordset
    /// built via <c>Fields.Append</c> + <c>Recordset.Open()</c> (r-q-wire/ado-connectionless-recordset #4-#23).
    /// </summary>
    public static ClientRowBuffer FromFabricated(AdoFieldDescriptor[] columns) =>
        new(
            session: null,
            tableName: "",
            table: null,
            editContext: null,
            columns,
            columnMap: null,
            pkSelectedOrdinals: [],
            rows: [],
            baseColumnNames: [.. columns.Select(static c => c.Name)],
            liveBinaryGuard: false,
            initialStagingOrder: 0,
            isFabricated: true);

    /// <summary>
    /// Whether this buffer requires binding or rebinding to <paramref name="session"/> (for example a disconnected
    /// persisted snapshot, a switched <c>ActiveConnection</c>, or a changed/cleared <c>Unique Table</c> override).
    /// </summary>
    public bool NeedsSessionBind(AdoOpenSession session, string? uniqueTableOverride)
    {
        if (_session is null
            || !ReferenceEquals(_session, session)
            || _table is null
            || _editContext is null
            || _columnMap is null)
        {
            return true;
        }
        string expectedTable = !string.IsNullOrWhiteSpace(uniqueTableOverride)
            ? uniqueTableOverride
            : _persistedTableName;
        return !string.IsNullOrWhiteSpace(expectedTable)
            && !string.Equals(_tableName, expectedTable, StringComparison.OrdinalIgnoreCase);
    }

    private void ClearStoredRowIds()
    {
        for (int i = 0; i < _rows.Count; i++)
        {
            _rows[i].StoredRowId = null;
        }
    }

    /// <summary>
    /// Detach any previous session binding (preserving original persisted table/key metadata and clearing cached
    /// physical <see cref="ClientRow.StoredRowId"/> pointers) so switching <c>ActiveConnection</c> or target table
    /// never leaves <see cref="_session"/> or physical row addresses pointing to a stale connection/table.
    /// </summary>
    public void ClearSessionBinding()
    {
        _session = null;
        _table = null;
        _editContext = null;
        _columnMap = null;
        _tableName = _persistedTableName;
        _pkSelectedOrdinals = _persistedPkSelectedOrdinals;
        ClearStoredRowIds();
    }

    /// <summary>
    /// Bind a disconnected or connection-switched persisted <see cref="ClientRowBuffer"/> to an open ACE session
    /// (r-ado-1b/persist-reconnect-adtg #41-57, r-ado-1b/persist-reconnect-xml #41-57).
    /// </summary>
    public bool TryBindToSession(
        AdoOpenSession session,
        string? uniqueTableOverride,
        out MappedProviderError? providerError,
        out Failure? refusal)
    {
        providerError = null;
        refusal = null;
        string targetTable = !string.IsNullOrWhiteSpace(uniqueTableOverride)
            ? uniqueTableOverride
            : (!string.IsNullOrWhiteSpace(_persistedTableName) ? _persistedTableName : _tableName);
        if (string.IsNullOrWhiteSpace(targetTable))
        {
            if (_session is not null && !ReferenceEquals(_session, session))
            {
                ClearSessionBinding();
            }
            refusal = Failure.NotModelled(
                "NotModelled.AdoPersistReconnectNoTable",
                "UpdateBatch on a reconnected persisted Recordset without base table metadata or Unique Table is not recorded");
            return false;
        }
        CatalogEntry? entry = FindLocalTable(session, targetTable);
        if (entry is null)
        {
            if (_session is not null && !ReferenceEquals(_session, session))
            {
                ClearSessionBinding();
            }
            providerError = AdoSqlErrors.TableOrQueryNotFound(targetTable);
            return false;
        }
        TableDefinition? table = session.Definition(entry, out string? defFail);
        if (table is null)
        {
            if (_session is not null && !ReferenceEquals(_session, session))
            {
                ClearSessionBinding();
            }
            refusal = Failure.NotImplemented($"Persisted reconnect table definition failure for '{targetTable}': {defFail}");
            return false;
        }
        TableEditContext? editContext = session.EditContext(entry, out string? editFail);
        if (editContext is null)
        {
            if (_session is not null && !ReferenceEquals(_session, session))
            {
                ClearSessionBinding();
            }
            refusal = Failure.NotImplemented($"Persisted reconnect edit context failure for '{targetTable}': {editFail}");
            return false;
        }

        var columnMap = new ColumnDescriptor[_columns.Length];
        for (int i = 0; i < _columns.Length; i++)
        {
            string lookupName = !string.IsNullOrEmpty(_baseColumnNames[i]) ? _baseColumnNames[i] : _columns[i].Name;
            ColumnDescriptor? matched = null;
            foreach (ColumnDescriptor tc in table.Columns)
            {
                if (string.Equals(tc.Name, lookupName, StringComparison.OrdinalIgnoreCase))
                {
                    matched = tc;
                    break;
                }
            }
            if (matched is null)
            {
                if (_session is not null && !ReferenceEquals(_session, session))
                {
                    ClearSessionBinding();
                }
                refusal = Failure.NotModelled(
                    "NotModelled.AdoPersistReconnectColumnMismatch",
                    $"Persisted column '{lookupName}' was not found in target table '{targetTable}'");
                return false;
            }
            columnMap[i] = matched;
        }

        int[] resolvedPk = ResolvePrimaryKeyOrdinals(table, session.Format, columnMap);
        bool targetChanged = !ReferenceEquals(_session, session)
            || !string.Equals(_tableName, targetTable, StringComparison.OrdinalIgnoreCase);
        _session = session;
        _tableName = targetTable;
        _table = table;
        _editContext = editContext;
        _columnMap = columnMap;
        _pkSelectedOrdinals = resolvedPk.Length > 0 ? resolvedPk : _persistedPkSelectedOrdinals;
        if (targetChanged)
        {
            ClearStoredRowIds();
        }
        return true;
    }

    public ClientRow AddNewRow()
    {
        int n = _columns.Length;
        var current = new OwnedVariant[n];
        var original = new OwnedVariant[n];
        var underlying = new OwnedVariant[n];
        for (int i = 0; i < n; i++)
        {
            current[i] = OwnedVariant.Null();
            original[i] = OwnedVariant.Null();
            underlying[i] = OwnedVariant.Null();
        }
        var row = new ClientRow(
            ++_nextBookmarkId,
            storedRowId: null,
            current,
            original,
            underlying,
            ClientRowState.New,
            ++_nextStagingOrder)
        {
            HasUnpostedAdd = true,
        };
        _rows.Add(row);
        _version++;
        return row;
    }

    /// <summary>
    /// Stage a local <c>Field.Value</c> assignment into <paramref name="row"/> (0 B disk write).
    /// Coerces the incoming variant to the column's ADO scalar/text/binary type; on coercion failure returns the
    /// exact Provider error and leaves the row unmodified.
    /// </summary>
    public bool TryStageFieldPut(
        ClientRow row,
        int ordinal,
        nint rawArg,
        in Guid errorIid,
        out MappedProviderError? providerError,
        out Failure? refusal,
        bool isBatchOptimistic = false)
    {
        providerError = null;
        refusal = null;
        if (row.State is ClientRowState.Deleted or ClientRowState.Purged)
        {
            providerError = AdoSqlErrors.ClientDeletedRowHandle();
            return false;
        }

        // evidence/r-q101-ready-gate/ado-appendchunk-and-binary-cursor-accdb (ac0e9be10d.a1 calls 584-589):
        // Live ACCDB Client Batch (3, 3, 4) SQL SELECT admits existing-row Field.Value puts on BINARY/VARBINARY (204)
        // and LONGBINARY (205); MDB, Client Optimistic (3, 3, 3), and AddNew binary puts remain refused by name.
        bool allowLiveBinary = isBatchOptimistic && !_isMdb && row.State != ClientRowState.New && !row.HasUnpostedAdd;
        if (_liveBinaryGuard && !allowLiveBinary && _columns[ordinal].AdoType is 204 or 205)
        {
            refusal = Failure.NotModelled(
                "NotModelled.AdoSqlBinaryCursor",
                $"Assigning Binary/OLE field '{_columns[ordinal].Name}' on live client batch SELECT is not recorded");
            return false;
        }
        if (_isFabricated)
        {
            NativeVariant incomingFab = ByRefValues.Dereference((NativeVariant*)rawArg);
            OwnedVariant? coercedFab = CoerceForFabricatedColumn(in incomingFab, _columns[ordinal], errorIid, out providerError, out refusal);
            if (coercedFab is null)
            {
                return false;
            }
            row.SetCurrent(ordinal, coercedFab);
            row.ModifiedColumns[ordinal] = true;
            row.HasUnpostedPut = true;
            row.ImmediateOk = false;
            if (row.State == ClientRowState.Clean)
            {
                row.State = ClientRowState.Modified;
                row.StagingOrder = ++_nextStagingOrder;
            }
            return true;
        }
        if (_columnMap is null)
        {
            NativeVariant incomingDisc = ByRefValues.Dereference((NativeVariant*)rawArg);
            OwnedVariant? coercedDisc = CoerceForDisconnectedColumn(in incomingDisc, _columns[ordinal], errorIid, out providerError, out refusal);
            if (coercedDisc is null)
            {
                return false;
            }
            row.SetCurrent(ordinal, coercedDisc);
            row.ModifiedColumns[ordinal] = true;
            row.HasUnpostedPut = true;
            row.ImmediateOk = false;
            if (row.State == ClientRowState.Clean)
            {
                row.State = ClientRowState.Modified;
                row.StagingOrder = ++_nextStagingOrder;
            }
            return true;
        }

        ColumnDescriptor col = _columnMap[ordinal];
        if (row.HasAppendChunkState(ordinal))
        {
            refusal = Failure.NotModelled(
                "NotModelled.AdoFieldPutAfterAppendChunk",
                $"Field.Value assignment on '{col.Name}' after Field.AppendChunk in the same edit is not recorded");
            return false;
        }
        if (col.IsAutoNumber)
        {
            if (row.State == ClientRowState.New)
            {
                refusal = Failure.NotModelled(
                    "NotModelled.AdoAutoNumberAddNew",
                    $"Assigning AutoNumber field '{col.Name}' during client Recordset.AddNew has no retained ADO record");
                return false;
            }
            providerError = AdoSqlErrors.FieldCannotBeUpdated();
            return false;
        }

        NativeVariant incoming = ByRefValues.Dereference((NativeVariant*)rawArg);
        OwnedVariant? coerced = CoerceForClientColumn(in incoming, col, errorIid, out providerError, out refusal);
        if (coerced is null)
        {
            return false;
        }

        row.SetCurrent(ordinal, coerced);
        if (row.HasUnpostedAdd)
        {
            (row.DirectPutColumns ??= []).Add(ordinal);
        }
        row.ModifiedColumns[ordinal] = true;
        row.HasUnpostedPut = true;
        row.ImmediateOk = false;
        if (row.State == ClientRowState.Clean)
        {
            row.State = ClientRowState.Modified;
            row.StagingOrder = ++_nextStagingOrder;
        }
        return true;
    }

    /// <summary>
    /// Stage <c>Field.AppendChunk(Data)</c> on an unposted <c>AddNew</c> row of a live Client Batch (<c>3, 3, 4</c>)
    /// SQL SELECT cursor across ACCDB and Jet 4 MDB
    /// (<c>evidence/r-q108-ready-gate/ado-appendchunk-and-readonly-actions-accdb-mdb</c> <c>1f936240d0.a1</c> calls
    /// 131–163 ACCDB, 405–437 Jet 4 MDB):
    /// <list type="bullet">
    /// <item>LongBinary (205): chained non-empty 1-D zero-based <c>VT_ARRAY|VT_UI1</c>, non-empty even-byte
    /// <c>VT_BSTR</c> (UTF-16LE bytes), and <c>VT_NULL</c> (clears/resets); <c>VT_I4</c> fails <c>0x800A0BB9</c>
    /// (<c>ADODB.Field</c>, helpContext <c>1240641</c>) without disturbing prior chunks.</item>
    /// <item>Memo (203): chained non-empty even-byte <c>VT_BSTR</c>, even-byte <c>VT_ARRAY|VT_UI1</c> (UTF-16LE),
    /// odd-byte <c>VT_ARRAY|VT_UI1</c> (admitted on client batch staging; persistence refuses if not reset/cancelled),
    /// and <c>VT_NULL</c>; <c>VT_I4</c> fails <c>0x800A0BB9</c> without disturbing prior chunks.</item>
    /// </list>
    /// </summary>
    public bool TryStageAppendChunk(
        ClientRow row,
        int ordinal,
        nint rawArg,
        in Guid errorIid,
        out MappedProviderError? providerError,
        out Failure? refusal)
    {
        providerError = null;
        refusal = null;
        if (row.State is ClientRowState.Deleted or ClientRowState.Purged)
        {
            providerError = AdoSqlErrors.ClientDeletedRowHandle();
            return false;
        }
        if (!row.HasUnpostedAdd || row.State != ClientRowState.New)
        {
            refusal = Failure.NotModelled(
                "NotModelled.AdoFieldAppendChunkExistingRow",
                "Field.AppendChunk on an existing or already-posted row of a Client Batch cursor is not recorded");
            return false;
        }
        if (row.DirectPutColumns is not null && row.DirectPutColumns.Contains(ordinal))
        {
            refusal = Failure.NotModelled(
                "NotModelled.AdoFieldAppendChunkAfterPut",
                $"Field.AppendChunk after Field.Value put on '{_columns[ordinal].Name}' in the same edit is not recorded");
            return false;
        }
        if (rawArg == 0 || TypedCall.IsMissing(Args.Cell(rawArg)))
        {
            refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkArg", "Field.AppendChunk with missing or null argument is not recorded");
            return false;
        }
        NativeVariant* cell = Args.Cell(rawArg);
        VarType vt = cell->Type;
        if ((vt & VarType.ByRef) != 0)
        {
            refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkArg", $"Field.AppendChunk with ByRef argument ({vt}) on Client Batch is not recorded");
            return false;
        }
        AdoFieldDescriptor desc = _columns[ordinal];
        if (desc.AdoType is not (203 or 205))
        {
            refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkType", $"Field.AppendChunk on field '{desc.Name}' (AdoType={desc.AdoType}) on Client Batch is not recorded");
            return false;
        }
        if (vt == VarType.I4)
        {
            // evidence/r-q108-ready-gate/ado-appendchunk-and-readonly-actions-accdb-mdb (1f936240d0.a1 calls 157-158, 431-432):
            // AppendChunk(VT_I4) on Client Batch fails 0x800A0BB9 (ADODB.Field, helpContext 1240641, Field IID).
            refusal = AdoObject.AdoFailure(AdoErrors.ArgumentsWrongType, "ADODB.Field", errorIid);
            return false;
        }
        if (desc.AdoType == 205)
        {
            if (vt == VarType.Null)
            {
                row.ChunkBinary?.Remove(ordinal);
                row.SetCurrent(ordinal, OwnedVariant.Null());
                // evidence/r-q108-ready-gate/ado-appendchunk-and-readonly-actions-accdb-mdb (1f936240d0.a1 calls 159, 163, 433, 437):
                // AppendChunk(VT_NULL) on Client Batch LongBinary succeeds before CancelBatch; readback, persistence, and
                // subsequent non-null chunks after VT_NULL are unrecorded.
                (row.ChunkNullOrdinals ??= []).Add(ordinal);
                (row.UnrecordedAppendChunkOrdinals ??= []).Add(ordinal);
                row.ModifiedColumns[ordinal] = true;
                row.HasUnpostedPut = true;
                return true;
            }
            if (row.ChunkNullOrdinals is not null && row.ChunkNullOrdinals.Contains(ordinal))
            {
                refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkAfterNull", "Field.AppendChunk with non-empty data after Null chunk on Client Batch is not recorded");
                return false;
            }
            ReadOnlySpan<byte> piece;
            if (vt == (VarType.Array | VarType.UI1) && cell->Pointer != 0)
            {
                (int Lower, int Count)[] shape = SafeArrays.Shape(cell->Pointer);
                if (shape.Length != 1 || shape[0].Lower != 0)
                {
                    refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkArg", $"Field.AppendChunk on LongBinary '{desc.Name}' with {shape.Length}-D array (lower={(shape.Length > 0 ? shape[0].Lower : 0)}) is not recorded");
                    return false;
                }
                if (shape[0].Count == 0)
                {
                    refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkArg", $"Field.AppendChunk on LongBinary '{desc.Name}' with 0-byte UI1 array on Client Batch is not recorded");
                    return false;
                }
                piece = new ReadOnlySpan<byte>(SafeArrays.ElementPointer(cell->Pointer, 0), shape[0].Count);
            }
            else if (vt == VarType.Bstr)
            {
                ReadOnlySpan<byte> bstrBytes = Bstrs.Bytes(cell->Pointer);
                if (bstrBytes.Length == 0 || (bstrBytes.Length & 1) != 0)
                {
                    refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkArg", $"Field.AppendChunk on LongBinary '{desc.Name}' with {bstrBytes.Length}-byte BSTR on Client Batch is not recorded");
                    return false;
                }
                piece = bstrBytes;
            }
            else
            {
                refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkArg", $"Field.AppendChunk on LongBinary '{desc.Name}' with VarType {vt} on Client Batch is not recorded");
                return false;
            }

            byte[] combined;
            if (row.ChunkBinary is not null && row.ChunkBinary.TryGetValue(ordinal, out byte[]? prior))
            {
                combined = new byte[checked(prior.Length + piece.Length)];
                prior.CopyTo(combined, 0);
                piece.CopyTo(combined.AsSpan(prior.Length));
            }
            else
            {
                combined = piece.ToArray();
            }
            nint psa = SafeArrays.Create(VarType.UI1, (0, combined.Length));
            combined.CopyTo(new Span<byte>(SafeArrays.ElementPointer(psa, 0), combined.Length));
            row.SetCurrent(ordinal, OwnedVariant.TakeArray(psa, VarType.UI1));
            (row.ChunkBinary ??= [])[ordinal] = combined;
            row.ModifiedColumns[ordinal] = true;
            row.HasUnpostedPut = true;
            return true;
        }

        // Memo (203)
        if (vt == VarType.Null)
        {
            row.ChunkText?.Remove(ordinal);
            row.SetCurrent(ordinal, OwnedVariant.Null());
            // evidence/r-q108-ready-gate/ado-appendchunk-and-readonly-actions-accdb-mdb (1f936240d0.a1 calls 160, 163, 434, 437):
            // AppendChunk(VT_NULL) on Client Batch Memo succeeds before CancelBatch; readback/persistence ("" vs NULL)
            // and subsequent non-null chunks after VT_NULL are unrecorded.
            (row.ChunkNullOrdinals ??= []).Add(ordinal);
            (row.UnrecordedAppendChunkOrdinals ??= []).Add(ordinal);
            row.ModifiedColumns[ordinal] = true;
            row.HasUnpostedPut = true;
            return true;
        }
        if (row.ChunkNullOrdinals is not null && row.ChunkNullOrdinals.Contains(ordinal))
        {
            refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkAfterNull", "Field.AppendChunk with non-empty data after Null chunk on Client Batch is not recorded");
            return false;
        }
        string textPiece;
        bool isOddByteUi1 = false;
        if (vt == VarType.Bstr)
        {
            ReadOnlySpan<byte> bstrBytes = Bstrs.Bytes(cell->Pointer);
            if (bstrBytes.Length == 0 || (bstrBytes.Length & 1) != 0)
            {
                refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkArg", $"Field.AppendChunk on Memo '{desc.Name}' with {bstrBytes.Length}-byte BSTR on Client Batch is not recorded");
                return false;
            }
            textPiece = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, char>(bstrBytes).ToString();
        }
        else if (vt == (VarType.Array | VarType.UI1) && cell->Pointer != 0)
        {
            (int Lower, int Count)[] shape = SafeArrays.Shape(cell->Pointer);
            if (shape.Length != 1 || shape[0].Lower != 0)
            {
                refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkArg", $"Field.AppendChunk on Memo '{desc.Name}' with {shape.Length}-D array (lower={(shape.Length > 0 ? shape[0].Lower : 0)}) is not recorded");
                return false;
            }
            int byteLen = shape[0].Count;
            if (byteLen == 0)
            {
                refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkArg", $"Field.AppendChunk on Memo '{desc.Name}' with 0-byte UI1 array on Client Batch is not recorded");
                return false;
            }
            ReadOnlySpan<byte> bytesSpan = new(SafeArrays.ElementPointer(cell->Pointer, 0), byteLen);
            int evenLen = byteLen & ~1;
            isOddByteUi1 = (byteLen & 1) != 0;
            textPiece = evenLen == 0
                ? ""
                : System.Runtime.InteropServices.MemoryMarshal.Cast<byte, char>(bytesSpan[..evenLen]).ToString();
        }
        else
        {
            refusal = Failure.NotModelled("NotModelled.AdoFieldAppendChunkArg", $"Field.AppendChunk on Memo '{desc.Name}' with VarType {vt} on Client Batch is not recorded");
            return false;
        }

        string combinedText = row.ChunkText is not null && row.ChunkText.TryGetValue(ordinal, out string? priorText)
            ? priorText + textPiece
            : textPiece;
        row.SetCurrent(ordinal, OwnedVariant.FromText(combinedText));
        (row.ChunkText ??= [])[ordinal] = combinedText;
        if (isOddByteUi1)
        {
            (row.UnrecordedAppendChunkOrdinals ??= []).Add(ordinal);
        }
        row.ModifiedColumns[ordinal] = true;
        row.HasUnpostedPut = true;
        return true;
    }

    /// <summary>Stage a local <c>Delete</c> on <paramref name="row"/> (0 B disk write on <c>(3,3,4)</c>).</summary>
    public void StageDelete(ClientRow row)
    {
        if (row.State == ClientRowState.Purged)
        {
            return;
        }
        row.HasUnpostedPut = false;
        row.HasUnpostedAdd = false;
        row.ImmediateOk = false;
        if (row.State == ClientRowState.New)
        {
            // r-q48-ado-batch-edits/batch-delete-scopes-accdb, r-q48-ado-batch-edits/batch-delete-scopes-mdb:
            // deleting a pending AddNew row removes it completely (Status 262144).
            PurgeRow(row);
            return;
        }
        if (row.State == ClientRowState.Clean)
        {
            row.StagingOrder = ++_nextStagingOrder;
        }
        row.State = ClientRowState.Deleted;
        _version++;
    }

    /// <summary>Cancel pending changes on <paramref name="row"/> (<c>CancelUpdate</c> or <c>CancelBatch</c>).</summary>
    public void CancelRow(ClientRow row)
    {
        if (row.State == ClientRowState.New)
        {
            PurgeRow(row);
        }
        else if (row.State is ClientRowState.Modified or ClientRowState.Deleted)
        {
            row.RevertToOriginal();
            _version++;
        }
        else
        {
            row.ConcurrencyConflict = false;
            row.InConflictingGroup = false;
            row.InAffectedGroup = false;
            row.HasUnpostedPut = false;
            row.HasUnpostedAdd = false;
        }
    }

    public void ClearConflictingGroup()
    {
        foreach (ClientRow row in _rows)
        {
            row.InConflictingGroup = false;
        }
    }

    public Failure? UnrecordedAffectedFilterRefusal => _unrecordedAffectedFilterRefusal;

    public void ClearAffectedGroup()
    {
        _unrecordedAffectedFilterRefusal = null;
        foreach (ClientRow row in _rows)
        {
            row.InAffectedGroup = false;
        }
    }

    /// <summary>
    /// Cancel pending changes on <paramref name="targets"/> for <c>Recordset.CancelBatch</c> and mark surviving
    /// reverted <see cref="ClientRowState.Modified"/> rows in <see cref="ClientRow.InAffectedGroup"/> for the recorded
    /// <c>adAffectCurrent (1)</c> and <c>adAffectAll (3)</c> scopes so a subsequent <c>Filter = adFilterAffectedRecords (2)</c>
    /// surfaces them (evidence/r-q82-ready-gate/ado-filter-affected-records-after-updatebatch-accdb 11045743cd.a1 calls 81-86;
    /// evidence/r-q93-ready-gate/ado-batch-edits-kept-pages-discriminator-accdb 1c60aa37fc.a1 calls 68-72).
    /// Unrecorded <c>CancelBatch</c> scope (<c>adAffectGroup (2)</c>) and cancelled
    /// pending <c>Delete</c>/<c>AddNew</c> rows record an explicit refusal for an immediate <c>Filter = 2</c>.
    /// </summary>
    public void CancelBatchRows(IReadOnlyList<ClientRow> targets, int affectScope)
    {
        ClearAffectedGroup();
        foreach (ClientRow row in targets)
        {
            ClientRowState prior = row.State;
            CancelRow(row);
            if (affectScope is 1 or 3)
            {
                if (prior == ClientRowState.Modified && row.State != ClientRowState.Purged)
                {
                    row.InAffectedGroup = true;
                }
                else if (prior == ClientRowState.Deleted && row.State != ClientRowState.Purged)
                {
                    _unrecordedAffectedFilterRefusal ??= Failure.NotModelled(
                        "NotModelled.AdoFilterAffectedCancelledDelete",
                        "Recordset.Filter = adFilterAffectedRecords (2) immediately after CancelBatch of a pending Delete is not recorded");
                }
                else if (prior == ClientRowState.New)
                {
                    _unrecordedAffectedFilterRefusal ??= Failure.NotModelled(
                        "NotModelled.AdoFilterAffectedCancelledNew",
                        "Recordset.Filter = adFilterAffectedRecords (2) immediately after CancelBatch of a pending AddNew is not recorded");
                }
            }
            else if (prior is ClientRowState.Modified or ClientRowState.Deleted or ClientRowState.New)
            {
                _unrecordedAffectedFilterRefusal ??= Failure.NotModelled(
                    "NotModelled.AdoFilterAffectedCancelBatchScope",
                    $"Recordset.Filter = adFilterAffectedRecords (2) immediately after CancelBatch({affectScope}) on pending row(s) is not recorded");
            }
        }
    }

    public ClientRow? FindByBookmark(long bookmarkId)
    {
        foreach (ClientRow row in _rows)
        {
            if (row.BookmarkId == bookmarkId && row.State != ClientRowState.Purged)
            {
                return row;
            }
        }
        return null;
    }

    /// <summary>
    /// Flush one row immediately for a client <c>(3,3,3)</c> <c>adLockOptimistic</c> <c>Update()</c> or <c>Delete()</c>
    /// (r-q48-ado-batch-edits/client-deferred-vs-immediate-accdb, r-q48-ado-batch-edits/client-deferred-vs-immediate-mdb).
    /// </summary>
    public BatchRowOutcome FlushImmediateRow(ClientRow row, int updateCriteria, int updateResync)
    {
        _session?.Core.RefreshTableBeforeWrite(_tableName);
        BatchRowOutcome outcome = ApplySingleRow(row, updateCriteria, updateResync, isImmediate: true);
        _version++;
        return outcome;
    }

    /// <summary>
    /// Flush all pending rows in <paramref name="targets"/> in staging order, continuing past row-level conflicts and
    /// constraint errors so non-failing rows commit while failing rows stay pending
    /// (R-ADO-1 ADO-BATCH; r-q48-ado-batch-edits/conflict-*, r-ado-1b/batch-conflict-*, batch-fk-failure).
    /// </summary>
    public List<BatchRowOutcome> FlushBatch(
        IReadOnlyList<ClientRow> targets,
        int updateCriteria,
        int updateResync,
        Action<ClientRow>? onWillRow = null,
        Action<BatchRowOutcome>? onRowComplete = null)
    {
        var pending = new List<ClientRow>();
        foreach (ClientRow row in targets)
        {
            if (row.IsPending)
            {
                pending.Add(row);
            }
        }
        pending.Sort(static (a, b) => a.StagingOrder.CompareTo(b.StagingOrder));

        // Reset conflicting-group membership for the rows being attempted in this batch, and post any unposted
        // Field.Value puts (r-q2-ado-misc/ado-events-recordset-batch #43/#53/#60/#67: a row whose UpdateBatch
        // fails with 0x80040E38 is subsequently refreshed by Resync(3, 1) rather than skipped as an unposted put).
        ClearAffectedGroup();
        foreach (ClientRow row in pending)
        {
            row.InConflictingGroup = false;
            row.HasUnpostedPut = false;
            row.HasUnpostedAdd = false;
        }

        // r-q2-ado-misc/ado-events-recordset-batch: WillChangeRecord fires for all rows in batch before RecordChangeComplete.
        if (onWillRow is not null)
        {
            foreach (ClientRow row in pending)
            {
                onWillRow(row);
            }
        }

        var outcomes = new List<BatchRowOutcome>(pending.Count);
        foreach (ClientRow row in pending)
        {
            BatchRowOutcome outcome = ApplySingleRow(row, updateCriteria, updateResync, isImmediate: false);
            if (outcome.Succeeded && row.State != ClientRowState.Purged)
            {
                row.InAffectedGroup = true;
            }
            outcomes.Add(outcome);
        }

        if (onRowComplete is not null)
        {
            foreach (BatchRowOutcome outcome in outcomes)
            {
                onRowComplete(outcome);
            }
        }

        _version++;
        return outcomes;
    }

    /// <summary>
    /// Execute <c>Recordset.Resync(AffectRecords, ResyncValues)</c> on <paramref name="targets"/>
    /// (r-q48-ado-batch-edits/resync-underlying-trigger-accdb, resync-omitted-and-group-accdb,
    /// resync-all-vs-underlying-mdb, r-q2-ado-misc/resync-underlying-clean-row).
    /// </summary>
    public bool TryResync(
        IReadOnlyList<ClientRow> targets,
        int affectRecords,
        int resyncValues,
        out List<MappedProviderError> errors,
        out Failure? refusal)
    {
        errors = [];
        refusal = null;

        if (_session is null || _table is null)
        {
            refusal = Failure.NotModelled("NotModelled.AdoDisconnectedResync", "Resync on a disconnected persisted Recordset is not recorded");
            return false;
        }

        _session.Core.RefreshExternallyModifiedPages();
        PrivateOverlay? overlay = _session.Transactions.OverlayOf(_session.Cache);
        ulong extent = PageAllocator.ExtentOf(_session.Cache, _session.PageCount, overlay);
        using RowReader? reader = RowReader.Open(new PageSource(_session.Cache, overlay), _session.Format, _table, extent, out TraversalFailure? tf);
        if (reader is null)
        {
            refusal = Failure.NotImplemented($"Client Resync RowReader failure for '{_tableName}': {tf?.Predicate}");
            return false;
        }

        foreach (ClientRow row in targets)
        {
            if (row.State == ClientRowState.Purged)
            {
                continue;
            }
            if (resyncValues == 1) // adResyncUnderlyingValues
            {
                // r-q2-ado-misc/resync-underlying-clean-row, r-q48-ado-batch-edits/resync-underlying-trigger-accdb:
                // Clean rows (Status=8), New rows (Status=1), and unposted Field.Value puts (HasUnpostedPut)
                // are skipped without touching UnderlyingValue; posted pending edits refresh UnderlyingValue.
                if (row.State is ClientRowState.Clean or ClientRowState.New || row.HasUnpostedPut)
                {
                    continue;
                }
                if (TryLocateLiveRow(reader, row, out RowId liveId, out OwnedVariant[]? liveValues, out refusal))
                {
                    row.StoredRowId = liveId;
                    for (int i = 0; i < _columns.Length; i++)
                    {
                        row.SetUnderlying(i, liveValues![i]);
                    }
                    // r-q48-ado-batch-edits/resync-underlying-trigger-accdb #78-#85 vs #201-#202, r-q48-ado-batch-edits/batch-filter-groups-lifecycle-accdb #209-#210:
                    // Resync(1|3, 1) clears the 2048 concurrency bit (2050 -> 2); Resync(2, 1) under Filter=5 keeps Status=2050.
                    if (affectRecords != 2)
                    {
                        row.ConcurrencyConflict = false;
                    }
                }
                else if (refusal is not null)
                {
                    return false;
                }
                else
                {
                    // r-ado-1b/batch-conflict-delete #52 and r-fix-wire-ado/batch-conflict-delete-readback #52:
                    // client Resync(adResyncUnderlyingValues) on an externally deleted row fails with 3167
                    // (0x80004005, "Record is deleted.", IidCommand) while preserving the local row state.
                    errors.Add(AdoSqlErrors.RecordIsDeletedOnCommand());
                    return false;
                }
                continue;
            }

            // resyncValues == 2 (adResyncAllValues)
            if (row.State == ClientRowState.Deleted)
            {
                refusal = Failure.NotModelled(
                    "NotModelled.AdoResyncPendingDeletedRow",
                    "Client Recordset.Resync on a row with a pending batch Delete is not recorded");
                return false;
            }
            if (row.State == ClientRowState.New)
            {
                // Pending AddNew not in DB: removing it fails 0x80040E23.
                PurgeRow(row);
                errors.Add(AdoSqlErrors.ClientResyncDeletedRow());
                continue;
            }

            if (TryLocateLiveRow(reader, row, out RowId foundId, out OwnedVariant[]? freshValues, out refusal))
            {
                row.StoredRowId = foundId;
                for (int i = 0; i < _columns.Length; i++)
                {
                    row.SetCurrent(i, freshValues![i]);
                    row.SetOriginal(i, freshValues[i].CopyPreservingReference());
                    row.SetUnderlying(i, freshValues[i].CopyPreservingReference());
                    row.ModifiedColumns[i] = false;
                }
                row.State = ClientRowState.Clean;
                row.ConcurrencyConflict = false;
                row.InConflictingGroup = false;
                row.HasUnpostedPut = false;
                row.HasUnpostedAdd = false;
                row.ImmediateOk = false;
                row.StagingOrder = 0;
                _version++;
            }
            else if (refusal is not null)
            {
                return false;
            }
            else
            {
                // r-q48-ado-batch-edits/resync-all-vs-underlying-mdb #114, r-q48-ado-batch-edits/txn-updatebatch-rollback-accdb:
                // missing row at data store fails 0x80040E23 (NativeError 1029) and deletes the local row.
                PurgeRow(row);
                errors.Add(AdoSqlErrors.ClientResyncDeletedRow());
            }
        }

        return errors.Count == 0;
    }

    private void PurgeRow(ClientRow row)
    {
        if (row.State == ClientRowState.Purged)
        {
            return;
        }
        row.Purge();
        _rows.Remove(row);
        _version++;
    }

    private BatchRowOutcome ApplySingleRow(ClientRow row, int updateCriteria, int updateResync, bool isImmediate)
    {
        if (_session is null || _table is null || _editContext is null || _columnMap is null)
        {
            return new BatchRowOutcome(row, Succeeded: false, null, Failure.NotModelled("NotModelled.AdoDisconnectedUpdate", "Updating a disconnected Recordset without binding to a session is not recorded"));
        }
        if (_session.ReadOnly)
        {
            // r-ado-1b/rs-readonly-mode-edit #116-126: UpdateBatch on a Mode=1 read-only connection fails 3073 on ICommand.
            return new BatchRowOutcome(row, Succeeded: false, AdoSqlErrors.ReadOnlyAction(), null);
        }
        if (row.State == ClientRowState.New)
        {
            return ApplyInsert(row, updateResync, isImmediate);
        }
        if (row.State == ClientRowState.Modified)
        {
            return ApplyUpdate(row, updateCriteria, updateResync, isImmediate);
        }
        if (row.State == ClientRowState.Deleted)
        {
            return ApplyDelete(row, updateCriteria);
        }
        return new BatchRowOutcome(row, Succeeded: true, null, null);
    }

    private BatchRowOutcome ApplyInsert(ClientRow row, int updateResync, bool isImmediate)
    {
        if (row.UnrecordedAppendChunkOrdinals is { Count: > 0 })
        {
            return new BatchRowOutcome(row, false, null, Failure.NotModelled(
                "NotModelled.AdoFieldAppendChunkArg",
                "Persisting an unrecorded Client Batch AppendChunk (odd-byte UI1 Memo or VT_NULL) via UpdateBatch is not recorded"));
        }
        AdoOpenSession session = _session!;
        TableDefinition table = _table!;
        TableEditContext editContext = _editContext!;
        ColumnDescriptor[] columnMap = _columnMap!;
        using var cursor = new SingleRowBatchCursor(session, table, currentRow: null);
        using var frame = new EditFrame(editContext, cursor, session.Transactions, updatable: true)
        {
            ConflictSource = MutationErrorSource.Database,
            LockEdits = false,
        };

        EditOutcome addRes = frame.AddNew();
        if (!addRes.Succeeded)
        {
            return MapFrameFailure(row, addRes.Error, addRes.Open, addRes.Detail);
        }

        bool hasNullAutoNumberPk = false;
        for (int i = 0; i < _columns.Length; i++)
        {
            ColumnDescriptor col = columnMap[i];
            if (col.IsAutoNumber && !row.ModifiedColumns[i])
            {
                if (_pkSelectedOrdinals.Contains(i))
                {
                    hasNullAutoNumberPk = true;
                }
                continue;
            }
            ColumnSemantics colSem = editContext.Semantics.Columns[col.Ordinal];
            // Interim BUG-CRB-091 policy pending an ACE/MSPersist DefaultValue discriminator probe:
            // assign persisted Null explicitly onto nullable non-AutoNumber/non-Boolean/non-calculated/non-complex
            // columns so table DefaultValues do not overwrite persisted Null, while preserving AutoNumber generation,
            // Required+DefaultValue columns, and non-nullable YesNo DefaultValues.
            bool assignPersistedNull = row.IsPersistedNew
                && !col.IsAutoNumber
                && !colSem.Required
                && col.TypeCode != NativeTypes.Boolean
                && col.CalculatedResultType is null
                && colSem.CalculatedStatus == CalculatedBindStatus.None
                && (col.ExtendedFlags & 0xC0) == 0
                && col.TypeCode != NativeTypes.Complex;
            if (!row.ModifiedColumns[i] && !assignPersistedNull && row.Current[i].Type == VarType.Null)
            {
                continue;
            }
            NativeVariant val = *row.Current[i].Pointer;
            EditOutcome assignRes = frame.Assign(col, in val);
            if (!assignRes.Succeeded)
            {
                frame.CancelUpdate();
                return MapFrameFailure(row, assignRes.Error, assignRes.Open, assignRes.Detail);
            }
        }

        UpdateOutcome updRes = frame.Update();
        if (!updRes.Succeeded)
        {
            frame.CancelUpdate();
            return MapFrameFailure(row, updRes.Error, updRes.Open, updRes.Detail);
        }

        bool resyncInserts = (updateResync & 8) != 0;
        bool resyncAutoInc = (updateResync & 1) != 0;
        if (updRes.Change is { } change)
        {
            row.StoredRowId = change.Inserted;
            ColumnDescriptor? autoCol = table.Columns.FirstOrDefault(c => c.IsAutoNumber);
            if (autoCol is not null && change.Values[autoCol.Ordinal].Kind == NativeKind.Long)
            {
                session.LastIdentity = (int)change.Values[autoCol.Ordinal].Integer;
            }

            // r-ado-1b/batch-update-resync #176-185: Update Resync = adResyncInserts (8) WITHOUT adResyncAutoIncrement (1)
            // inserts the row into the DB, then tries to re-fetch it using the still-Null AutoNumber PK, fails to locate it,
            // and marks the local row deleted (Status=262144, Field.Value -> 0x80040E23).
            if (resyncInserts && !resyncAutoInc && hasNullAutoNumberPk)
            {
                PurgeRow(row);
                return new BatchRowOutcome(row, Succeeded: true, null, null);
            }

            // Honor "Update Resync" bitmask (r-ado-1b/batch-mixed-generated, r-q48-ado-batch-edits/client-addnew-channels-status-accdb):
            // bit 1 = adResyncAutoIncrement (default), bit 8 = adResyncInserts, 0 = adResyncNone.
            if (resyncInserts || resyncAutoInc)
            {
                for (int i = 0; i < _columns.Length; i++)
                {
                    ColumnDescriptor col = columnMap[i];
                    if (resyncInserts || (resyncAutoInc && col.IsAutoNumber))
                    {
                        OwnedVariant? refreshed = AdoFieldValues.FromNative(change.Values[col.Ordinal], _columns[i], isClientCursor: true, out _);
                        if (refreshed is not null)
                        {
                            row.SetCurrent(i, refreshed);
                        }
                    }
                }
            }
        }

        row.AcceptCurrentAsClean(immediateOk: isImmediate);
        return new BatchRowOutcome(row, Succeeded: true, null, null);
    }

    private BatchRowOutcome ApplyUpdate(ClientRow row, int updateCriteria, int updateResync, bool isImmediate)
    {
        AdoOpenSession session = _session!;
        TableDefinition table = _table!;
        TableEditContext editContext = _editContext!;
        ColumnDescriptor[] columnMap = _columnMap!;
        PrivateOverlay? overlay = session.Transactions.OverlayOf(session.Cache);
        ulong extent = PageAllocator.ExtentOf(session.Cache, session.PageCount, overlay);
        using RowReader? reader = RowReader.Open(new PageSource(session.Cache, overlay), session.Format, table, extent, out TraversalFailure? tf);
        if (reader is null)
        {
            return new BatchRowOutcome(row, false, null, Failure.NotImplemented($"Client UpdateBatch RowReader failure for '{_tableName}': {tf?.Predicate}"));
        }

        if (!TryLocateLiveRow(reader, row, out RowId liveId, out OwnedVariant[]? liveValues, out Failure? locateRefusal))
        {
            if (locateRefusal is not null)
            {
                return new BatchRowOutcome(row, false, null, locateRefusal);
            }
            // r-ado-1b/batch-conflict-delete #39, r-fix-wire-ado/batch-conflict-delete-readback #39:
            // updating a row externally deleted at the store fails 0x80004005 "Record is deleted." (3167 on ICommand)
            // and leaves Status=2 (without 2048 concurrency bit) and Value/Original/Underlying as read.
            return new BatchRowOutcome(row, Succeeded: false, AdoSqlErrors.RecordIsDeletedOnCommand(), null);
        }

        try
        {
            if (!MatchesUpdateCriteria(row, liveValues!, updateCriteria, isDelete: false))
            {
                return MarkConcurrencyConflict(row);
            }
        }
        finally
        {
            DisposeVariants(liveValues!);
        }

        row.StoredRowId = liveId;
        using var cursor = new SingleRowBatchCursor(session, table, liveId);
        using var frame = new EditFrame(editContext, cursor, session.Transactions, updatable: true)
        {
            ConflictSource = MutationErrorSource.Database,
            LockEdits = false,
        };

        EditOutcome editRes = frame.Edit();
        if (!editRes.Succeeded)
        {
            return MapFrameFailure(row, editRes.Error, editRes.Open, editRes.Detail);
        }

        for (int i = 0; i < _columns.Length; i++)
        {
            if (!row.ModifiedColumns[i])
            {
                continue;
            }
            ColumnDescriptor col = columnMap[i];
            if (col.IsAutoNumber)
            {
                continue;
            }
            NativeVariant val = *row.Current[i].Pointer;
            // evidence/r-q101-ready-gate/ado-appendchunk-and-binary-cursor-accdb (ac0e9be10d.a1 calls 588-589, 611):
            // Client Batch UpdateBatch(3) writing a 0-byte SAFEARRAY into LONGBINARY (Ole) persists a non-null 0-byte
            // LongBinary payload (read back through DAO as VT_ARRAY|VT_UI1 null SAFEARRAY), distinct from VT_NULL.
            EditOutcome assignRes = frame.Assign(col, in val, allowEmptyLongBinary: col.TypeCode == NativeTypes.Ole);
            if (!assignRes.Succeeded)
            {
                frame.CancelUpdate();
                return MapFrameFailure(row, assignRes.Error, assignRes.Open, assignRes.Detail);
            }
        }

        UpdateOutcome updRes = frame.Update();
        if (!updRes.Succeeded)
        {
            frame.CancelUpdate();
            return MapFrameFailure(row, updRes.Error, updRes.Open, updRes.Detail);
        }

        if ((updateResync & 4) != 0 && updRes.Change is { } change) // adResyncUpdates
        {
            for (int i = 0; i < _columns.Length; i++)
            {
                OwnedVariant? refreshed = AdoFieldValues.FromNative(change.Values[columnMap[i].Ordinal], _columns[i], isClientCursor: true, out _);
                if (refreshed is not null)
                {
                    row.SetCurrent(i, refreshed);
                }
            }
        }

        row.AcceptCurrentAsClean(immediateOk: isImmediate);
        return new BatchRowOutcome(row, Succeeded: true, null, null);
    }

    private BatchRowOutcome ApplyDelete(ClientRow row, int updateCriteria)
    {
        AdoOpenSession session = _session!;
        TableDefinition table = _table!;
        TableEditContext editContext = _editContext!;
        PrivateOverlay? overlay = session.Transactions.OverlayOf(session.Cache);
        ulong extent = PageAllocator.ExtentOf(session.Cache, session.PageCount, overlay);
        using RowReader? reader = RowReader.Open(new PageSource(session.Cache, overlay), session.Format, table, extent, out TraversalFailure? tf);
        if (reader is null)
        {
            return new BatchRowOutcome(row, false, null, Failure.NotImplemented($"Client Delete RowReader failure for '{_tableName}': {tf?.Predicate}"));
        }

        if (!TryLocateLiveRow(reader, row, out RowId liveId, out OwnedVariant[]? liveValues, out Failure? locateRefusal))
        {
            if (locateRefusal is not null)
            {
                return new BatchRowOutcome(row, false, null, locateRefusal);
            }
            return MarkConcurrencyConflict(row);
        }

        try
        {
            if (!MatchesUpdateCriteria(row, liveValues!, updateCriteria, isDelete: true))
            {
                return MarkConcurrencyConflict(row);
            }
        }
        finally
        {
            DisposeVariants(liveValues!);
        }

        row.StoredRowId = liveId;
        using var cursor = new SingleRowBatchCursor(session, table, liveId);
        using var frame = new EditFrame(editContext, cursor, session.Transactions, updatable: true)
        {
            ConflictSource = MutationErrorSource.Database,
            LockEdits = false,
        };

        UpdateOutcome delRes = frame.Delete();
        if (!delRes.Succeeded)
        {
            return MapFrameFailure(row, delRes.Error, delRes.Open, delRes.Detail);
        }

        PurgeRow(row);
        return new BatchRowOutcome(row, Succeeded: true, null, null);
    }

    private static BatchRowOutcome MarkConcurrencyConflict(ClientRow row)
    {
        row.ConcurrencyConflict = true;
        row.InConflictingGroup = true;
        return new BatchRowOutcome(row, Succeeded: false, AdoSqlErrors.ConcurrencyConflict(), null);
    }

    private static BatchRowOutcome MapFrameFailure(ClientRow row, MutationError? mutErr, MutationOpen open, string? detail)
    {
        if (mutErr is { } err)
        {
            MappedProviderError? mapped = AdoEditErrors.MapClientBatchError(err, out Failure? unmodelled);
            if (mapped is { } pe)
            {
                if (pe.ComFailure.Scode == AdoObject.HResultConcurrencyConflict)
                {
                    row.ConcurrencyConflict = true;
                    row.InConflictingGroup = true;
                }
                return new BatchRowOutcome(row, Succeeded: false, pe, null);
            }
            return new BatchRowOutcome(row, Succeeded: false, null, unmodelled);
        }
        return new BatchRowOutcome(row, Succeeded: false, null, AdoEditErrors.MapOpen(open, detail));
    }

    /// <summary>
    /// Evaluate <c>Update Criteria</c> (<c>0=adCriteriaKey</c>, <c>1=adCriteriaAllCols</c>, <c>2=adCriteriaUpdCols</c>,
    /// <c>3=adCriteriaTimeStamp</c> falling back to AllCols because Jet/ACE has no timestamp column) against the row's
    /// <see cref="ClientRow.Underlying"/> channel (r-q48-ado-batch-edits/conflict-update-criteria-mdb,
    /// conflict-local-delete-ext-mod-accdb, resync-underlying-trigger-accdb).
    /// </summary>
    private bool MatchesUpdateCriteria(ClientRow row, OwnedVariant[] liveValues, int updateCriteria, bool isDelete)
    {
        // Primary key columns were already matched by TryLocateLiveRow.
        if (updateCriteria == 0) // adCriteriaKey
        {
            return true;
        }
        if (updateCriteria is 1 or 3) // adCriteriaAllCols or adCriteriaTimeStamp (Jet/ACE fallback)
        {
            for (int i = 0; i < _columns.Length; i++)
            {
                if (!VariantEquals(liveValues[i], row.Underlying[i]))
                {
                    return false;
                }
            }
            return true;
        }
        // Default: adCriteriaUpdCols (2) — PK + locally-modified columns for UPDATE; PK only for DELETE.
        if (isDelete)
        {
            return true;
        }
        for (int i = 0; i < _columns.Length; i++)
        {
            if (row.ModifiedColumns[i] && !VariantEquals(liveValues[i], row.Underlying[i]))
            {
                return false;
            }
        }
        return true;
    }

    private bool TryLocateLiveRow(
        RowReader reader,
        ClientRow row,
        out RowId foundId,
        out OwnedVariant[]? liveValues,
        out Failure? refusal)
    {
        foundId = default;
        liveValues = null;
        refusal = null;

        // Fast path: check StoredRowId first and verify PK equality when PK columns are selected.
        // Any CursorFailure on the hint (e.g., slot/page vanished after RollbackTrans) falls through to the PK scan.
        if (row.StoredRowId is { } hint)
        {
            reader.Position(null);
            reader.Position(hint);
            if (TryReadAllColumns(reader, out OwnedVariant[]? candidate, out _, out Failure? hintRefusal, treatCursorFailureAsDeleted: true))
            {
                bool matched = _pkSelectedOrdinals.Length > 0
                    ? MatchesPrimaryKey(candidate!, row.Underlying)
                    : MatchesAllColumns(candidate!, row.Underlying);
                if (matched)
                {
                    foundId = hint;
                    liveValues = candidate;
                    return true;
                }
                DisposeVariants(candidate!);
            }
            else if (hintRefusal is not null)
            {
                refusal = hintRefusal;
                return false;
            }
        }

        if (_pkSelectedOrdinals.Length == 0)
        {
            return false;
        }

        // Full table scan fallback by PK values in Underlying[].
        RowId? prev = null;
        while (reader.Scan.Next(prev) is { } next)
        {
            reader.Position(next);
            if (TryReadAllColumns(reader, out OwnedVariant[]? candidate, out _, out refusal))
            {
                if (MatchesPrimaryKey(candidate!, row.Underlying))
                {
                    foundId = next;
                    liveValues = candidate;
                    return true;
                }
                DisposeVariants(candidate!);
            }
            else if (refusal is not null)
            {
                return false;
            }
            prev = next;
        }
        if (reader.Scan.LastFailure is { } scanFail)
        {
            refusal = Failure.NotImplemented($"Client batch table scan failure for '{_tableName}': {scanFail.Predicate}");
            return false;
        }
        return false;
    }

    private bool MatchesPrimaryKey(OwnedVariant[] liveValues, OwnedVariant[] expectedKeySource)
    {
        foreach (int pkOrd in _pkSelectedOrdinals)
        {
            if (!VariantEquals(liveValues[pkOrd], expectedKeySource[pkOrd]))
            {
                return false;
            }
        }
        return true;
    }

    private bool MatchesAllColumns(OwnedVariant[] liveValues, OwnedVariant[] expectedUnderlying)
    {
        for (int i = 0; i < _columns.Length; i++)
        {
            if (!VariantEquals(liveValues[i], expectedUnderlying[i]))
            {
                return false;
            }
        }
        return true;
    }

    private bool TryReadAllColumns(
        RowReader reader,
        out OwnedVariant[]? values,
        out bool deleted,
        out Failure? refusal,
        bool treatCursorFailureAsDeleted = false)
    {
        values = null;
        deleted = false;
        refusal = null;
        var arr = new OwnedVariant[_columns.Length];
        try
        {
            ColumnDescriptor[] columnMap = _columnMap!;
            for (int i = 0; i < _columns.Length; i++)
            {
                ColumnDescriptor col = columnMap[i];
                OwnedVariant? v;
                if (col.TypeCode is NativeTypes.Text or NativeTypes.Memo)
                {
                    // D-STRING-1 / RQ-PERF-01 (perf-text-borrowed-consumers): decode borrowed Text/Memo directly into BSTR.
                    TextFieldRead text = reader.ReadText(col);
                    if (text.HasText)
                    {
                        v = AdoFieldValues.FromTextRead(text, _columns[i], isClientCursor: true, out refusal);
                    }
                    else if (!text.Result.Succeeded)
                    {
                        DisposeVariants(arr, i);
                        if (treatCursorFailureAsDeleted || text.Result.Failure is CursorFailure.DeletedRecord or CursorFailure.NoCurrentRecord)
                        {
                            deleted = true;
                            return false;
                        }
                        refusal = Failure.NotImplemented($"Client batch row read failed: {text.Result.Failure} {text.Result.Detail}");
                        return false;
                    }
                    else
                    {
                        v = AdoFieldValues.FromNative(text.Result.Value, _columns[i], isClientCursor: true, out refusal);
                    }
                }
                else
                {
                    FieldResult raw = reader.Read(col);
                    if (!raw.Succeeded)
                    {
                        DisposeVariants(arr, i);
                        if (treatCursorFailureAsDeleted || raw.Failure is CursorFailure.DeletedRecord or CursorFailure.NoCurrentRecord)
                        {
                            deleted = true;
                            return false;
                        }
                        refusal = Failure.NotImplemented($"Client batch row read failed: {raw.Failure} {raw.Detail}");
                        return false;
                    }
                    v = col.TypeCode == NativeTypes.Complex && _session is not null
                        ? SelectRowSource.ReadComplexFieldValue(_session, _columns[i], raw.Value, out refusal)
                        : AdoFieldValues.FromNative(raw.Value, _columns[i], isClientCursor: true, out refusal);
                }
                if (v is null)
                {
                    DisposeVariants(arr, i);
                    return false;
                }
                arr[i] = v;
            }
            values = arr;
            return true;
        }
        catch
        {
            DisposeVariants(arr);
            throw;
        }
    }

    private static ClientRow? MaterializeRow(
        AdoOpenSession session,
        long bookmarkId,
        RowId rowId,
        RowReader reader,
        AdoFieldDescriptor[] columns,
        ColumnDescriptor[] columnMap,
        out Failure? refusal)
    {
        refusal = null;
        int n = columns.Length;
        var current = new OwnedVariant[n];
        var original = new OwnedVariant[n];
        var underlying = new OwnedVariant[n];
        int filled = 0;
        try
        {
            for (int i = 0; i < n; i++)
            {
                ColumnDescriptor col = columnMap[i];
                OwnedVariant? v;
                if (col.TypeCode is NativeTypes.Text or NativeTypes.Memo)
                {
                    // D-STRING-1 / RQ-PERF-01 (perf-text-borrowed-consumers): decode borrowed Text/Memo directly into BSTR.
                    TextFieldRead text = reader.ReadText(col);
                    if (text.HasText)
                    {
                        v = AdoFieldValues.FromTextRead(text, columns[i], isClientCursor: true, out refusal);
                    }
                    else if (!text.Result.Succeeded)
                    {
                        refusal = Failure.NotImplemented($"Client batch open row read failed: {text.Result.Failure} {text.Result.Detail}");
                        DisposePartial(current, original, underlying, filled);
                        return null;
                    }
                    else
                    {
                        v = AdoFieldValues.FromNative(text.Result.Value, columns[i], isClientCursor: true, out refusal);
                    }
                }
                else
                {
                    FieldResult raw = reader.Read(col);
                    if (!raw.Succeeded)
                    {
                        refusal = Failure.NotImplemented($"Client batch open row read failed: {raw.Failure} {raw.Detail}");
                        DisposePartial(current, original, underlying, filled);
                        return null;
                    }
                    v = col.TypeCode == NativeTypes.Complex
                        ? SelectRowSource.ReadComplexFieldValue(session, columns[i], raw.Value, out refusal)
                        : AdoFieldValues.FromNative(raw.Value, columns[i], isClientCursor: true, out refusal);
                }
                if (v is null)
                {
                    DisposePartial(current, original, underlying, filled);
                    return null;
                }
                current[i] = v;
                original[i] = v.CopyPreservingReference();
                underlying[i] = v.CopyPreservingReference();
                filled++;
            }
            return new ClientRow(bookmarkId, rowId, current, original, underlying, ClientRowState.Clean, stagingOrder: 0);
        }
        catch
        {
            DisposePartial(current, original, underlying, filled);
            throw;
        }
    }

    private static OwnedVariant? CoerceForDisconnectedColumn(
        in NativeVariant incoming,
        AdoFieldDescriptor desc,
        in Guid errorIid,
        out MappedProviderError? providerError,
        out Failure? refusal)
    {
        providerError = null;
        refusal = null;
        if (incoming.Type == VarType.Null)
        {
            return OwnedVariant.Null();
        }
        if (incoming.Type == VarType.Empty)
        {
            refusal = Failure.NotModelled(
                "NotModelled.AdoAssignEmpty",
                $"Disconnected Field.Value assignment of VT_EMPTY into column '{desc.Name}' is not recorded");
            return null;
        }
        switch (desc.AdoType)
        {
            case 11:
                return CoerceScalarForAdoType(in incoming, VarType.Bool, isByte: false, errorIid, out providerError);
            case 17:
                return CoerceScalarForAdoType(in incoming, VarType.UI1, isByte: true, errorIid, out providerError);
            case 2:
                return CoerceScalarForAdoType(in incoming, VarType.I2, isByte: false, errorIid, out providerError);
            case 3:
                return CoerceScalarForAdoType(in incoming, VarType.I4, isByte: false, errorIid, out providerError);
            case 20:
                return CoerceScalarForAdoType(in incoming, VarType.I8, isByte: false, errorIid, out providerError);
            case 4:
                return CoerceScalarForAdoType(in incoming, VarType.R4, isByte: false, errorIid, out providerError);
            case 5:
                return CoerceScalarForAdoType(in incoming, VarType.R8, isByte: false, errorIid, out providerError);
            case 6:
                return CoerceScalarForAdoType(in incoming, VarType.Currency, isByte: false, errorIid, out providerError);
            case 7:
                return CoerceScalarForAdoType(in incoming, VarType.Date, isByte: false, errorIid, out providerError);
            case 131:
                {
                    OwnedVariant? coercedDec = CoerceScalarForAdoType(in incoming, VarType.Decimal, isByte: false, errorIid, out providerError);
                    return coercedDec is null
                        ? null
                        : RescaleNumericForClient(coercedDec, desc.Precision, desc.NumericScale, errorIid, out providerError, out refusal);
                }
            case 202 or 203:
                {
                    OwnedVariant? coercedText = incoming.Type == VarType.Bstr
                        ? OwnedVariant.FromText(Args.Text((nint)System.Runtime.CompilerServices.Unsafe.AsPointer(ref System.Runtime.CompilerServices.Unsafe.AsRef(in incoming))) ?? "")
                        : CoerceScalarForAdoType(in incoming, VarType.Bstr, isByte: false, errorIid, out providerError);
                    if (coercedText is null)
                    {
                        return null;
                    }
                    if (desc.AdoType == 202 && desc.DefinedSize > 0)
                    {
                        string text = Args.Text((nint)coercedText.Pointer) ?? "";
                        if (text.Length > desc.DefinedSize)
                        {
                            coercedText.Dispose();
                            providerError = AdoSqlErrors.MultipleStepOn(errorIid);
                            return null;
                        }
                    }
                    return coercedText;
                }
            case 204 or 205:
                if (incoming.Type == (VarType.Array | VarType.UI1))
                {
                    nint psa = incoming.Pointer;
                    if (psa == 0)
                    {
                        return OwnedVariant.Null();
                    }
                    (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
                    if (shape.Length != 1)
                    {
                        providerError = AdoSqlErrors.MultipleStepOn(errorIid);
                        return null;
                    }
                    int len = shape[0].Count;
                    if (desc.AdoType == 204 && desc.DefinedSize > 0 && len > desc.DefinedSize)
                    {
                        providerError = AdoSqlErrors.MultipleStepOn(errorIid);
                        return null;
                    }
                    nint copy = SafeArrays.Create(VarType.UI1, (0, len));
                    if (len > 0)
                    {
                        new ReadOnlySpan<byte>(SafeArrays.ElementPointer(psa, shape[0].Lower), len)
                            .CopyTo(new Span<byte>(SafeArrays.ElementPointer(copy, 0), len));
                    }
                    return OwnedVariant.TakeArray(copy, VarType.UI1);
                }
                providerError = AdoSqlErrors.MultipleStepOn(errorIid);
                return null;
            case 72:
                if (incoming.Type == VarType.Bstr)
                {
                    string text = Args.Text((nint)System.Runtime.CompilerServices.Unsafe.AsPointer(ref System.Runtime.CompilerServices.Unsafe.AsRef(in incoming))) ?? "";
                    if (Guid.TryParse(text, out Guid g))
                    {
                        return OwnedVariant.FromText(g.ToString("B").ToUpperInvariant());
                    }
                }
                providerError = AdoSqlErrors.MultipleStepOn(errorIid);
                return null;
            default:
                refusal = Failure.NotModelled(
                    "NotModelled.AdoDisconnectedPersistedEdit",
                    $"Editing field '{desc.Name}' (ADO type {desc.AdoType}) on a disconnected persisted Recordset is not recorded");
                return null;
        }
    }

    private static OwnedVariant? CoerceScalarForAdoType(
        in NativeVariant incoming,
        VarType target,
        bool isByte,
        in Guid errorIid,
        out MappedProviderError? providerError)
    {
        providerError = null;
        NativeVariant copy = incoming;
        OwnedVariant? converted = OwnedVariant.ChangeType(&copy, target, SessionLocale.Lcid, out int hr);
        if (converted is not null)
        {
            return converted;
        }
        if (hr == AdoObject.HResultOutOfRange)
        {
            providerError = isByte
                ? AdoSqlErrors.MultipleStepOn(errorIid)
                : AdoSqlErrors.OutOfRangeOn(errorIid);
            return null;
        }
        if (hr == AdoObject.HResultTypeMismatch)
        {
            providerError = AdoSqlErrors.TypeMismatchOn(errorIid);
            return null;
        }
        providerError = AdoSqlErrors.MultipleStepOn(errorIid);
        return null;
    }

    private static OwnedVariant? CoerceForFabricatedColumn(
        in NativeVariant incoming,
        AdoFieldDescriptor desc,
        in Guid errorIid,
        out MappedProviderError? providerError,
        out Failure? refusal)
    {
        providerError = null;
        refusal = null;
        if (incoming.Type == VarType.Empty)
        {
            refusal = Failure.NotModelled(
                "NotModelled.AdoAssignEmpty",
                $"Fabricated Field.Value assignment of VT_EMPTY into column '{desc.Name}' is not recorded");
            return null;
        }
        // r-q-wire/ado-connectionless-recordset #12, #15 and
        // evidence/r-q85-ready-gate/ado-fabricated-connectionless-recordset-accdb (bc82cbdce7.a1 seq 43-55):
        // VT_I4 -> adInteger(3), VT_CY -> adCurrency(6), VT_BSTR (within DefinedSize) -> adVarWChar(202),
        // and VT_NULL -> nullable (adFldIsNullable=32) fabricated columns.
        if (incoming.Type == VarType.Null)
        {
            if ((desc.Attributes & 32) != 0)
            {
                return OwnedVariant.Null();
            }
            refusal = Failure.NotModelled(
                "NotModelled.AdoFabricatedAssign",
                $"Field.Value assignment of VT_NULL into non-nullable fabricated column '{desc.Name}' is not recorded");
            return null;
        }
        if (desc.AdoType == 3 && incoming.Type == VarType.I4)
        {
            return OwnedVariant.FromInt32((int)incoming.Int64);
        }
        if (desc.AdoType == 6 && incoming.Type == VarType.Currency)
        {
            return OwnedVariant.FromCurrency(incoming.Int64);
        }
        if (desc.AdoType == 202 && incoming.Type == VarType.Bstr)
        {
            string s = Args.Text((nint)System.Runtime.CompilerServices.Unsafe.AsPointer(ref System.Runtime.CompilerServices.Unsafe.AsRef(in incoming))) ?? "";
            if (desc.DefinedSize <= 0 || s.Length <= desc.DefinedSize)
            {
                return OwnedVariant.FromText(s);
            }
        }
        refusal = Failure.NotModelled(
            "NotModelled.AdoFabricatedAssign",
            $"Field.Value assignment of {incoming.Type} into fabricated ADO type {desc.AdoType} ('{desc.Name}') is not recorded");
        return null;
    }

    private static OwnedVariant? CoerceForClientColumn(
        in NativeVariant incoming,
        ColumnDescriptor col,
        in Guid errorIid,
        out MappedProviderError? providerError,
        out Failure? refusal)
    {
        providerError = null;
        refusal = null;
        if (incoming.Type == VarType.Null)
        {
            return OwnedVariant.Null();
        }
        if (incoming.Type == VarType.Empty)
        {
            refusal = Failure.NotModelled(
                "NotModelled.AdoAssignEmpty",
                $"Client Field.Value assignment of VT_EMPTY into column '{col.Name}' is not recorded");
            return null;
        }

        switch (col.TypeCode)
        {
            case NativeTypes.Boolean:
                return CoerceScalar(in incoming, VarType.Bool, col, errorIid, out providerError, out refusal);
            case NativeTypes.Byte:
                return CoerceScalar(in incoming, VarType.UI1, col, errorIid, out providerError, out refusal);
            case NativeTypes.Integer:
                return CoerceScalar(in incoming, VarType.I2, col, errorIid, out providerError, out refusal);
            case NativeTypes.Long:
                return CoerceScalar(in incoming, VarType.I4, col, errorIid, out providerError, out refusal);
            case NativeTypes.Single:
                return CoerceScalar(in incoming, VarType.R4, col, errorIid, out providerError, out refusal);
            case NativeTypes.Double:
                return CoerceScalar(in incoming, VarType.R8, col, errorIid, out providerError, out refusal);
            case NativeTypes.Currency:
                return CoerceScalar(in incoming, VarType.Currency, col, errorIid, out providerError, out refusal);
            case NativeTypes.DateTime:
                return CoerceScalar(in incoming, VarType.Date, col, errorIid, out providerError, out refusal);
            case NativeTypes.Text or NativeTypes.Memo:
                OwnedVariant? coercedText = incoming.Type == VarType.Bstr
                    ? OwnedVariant.FromText(Args.Text((nint)System.Runtime.CompilerServices.Unsafe.AsPointer(ref System.Runtime.CompilerServices.Unsafe.AsRef(in incoming))) ?? "")
                    : CoerceScalar(in incoming, VarType.Bstr, col, errorIid, out providerError, out refusal);
                if (coercedText is null)
                {
                    return null;
                }
                if (col.TypeCode == NativeTypes.Text && col.Length > 0)
                {
                    string text = Args.Text((nint)coercedText.Pointer) ?? "";
                    if (text.Length > col.Length / 2)
                    {
                        coercedText.Dispose();
                        providerError = AdoSqlErrors.MultipleStepOn(errorIid);
                        return null;
                    }
                }
                return coercedText;
            case NativeTypes.Binary or NativeTypes.Ole:
                if (incoming.Type == (VarType.Array | VarType.UI1))
                {
                    nint psa = incoming.Pointer;
                    if (psa == 0)
                    {
                        return OwnedVariant.Null();
                    }
                    (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
                    if (shape.Length != 1)
                    {
                        providerError = AdoSqlErrors.MultipleStepOn(errorIid);
                        return null;
                    }
                    int len = shape[0].Count;
                    if (col.TypeCode == NativeTypes.Binary && col.Length > 0 && len > col.Length)
                    {
                        providerError = AdoSqlErrors.MultipleStepOn(errorIid);
                        return null;
                    }
                    nint copy = SafeArrays.Create(VarType.UI1, (0, len));
                    if (len > 0)
                    {
                        new ReadOnlySpan<byte>(SafeArrays.ElementPointer(psa, shape[0].Lower), len)
                            .CopyTo(new Span<byte>(SafeArrays.ElementPointer(copy, 0), len));
                    }
                    return OwnedVariant.TakeArray(copy, VarType.UI1);
                }
                providerError = AdoSqlErrors.MultipleStepOn(errorIid);
                return null;
            case NativeTypes.Guid:
                if (incoming.Type == VarType.Bstr)
                {
                    string text = Args.Text((nint)System.Runtime.CompilerServices.Unsafe.AsPointer(ref System.Runtime.CompilerServices.Unsafe.AsRef(in incoming))) ?? "";
                    if (Guid.TryParse(text, out Guid g))
                    {
                        return OwnedVariant.FromText(g.ToString("B").ToUpperInvariant());
                    }
                }
                providerError = AdoSqlErrors.MultipleStepOn(errorIid);
                return null;
            case NativeTypes.Numeric:
                {
                    OwnedVariant? coercedDec = CoerceScalar(in incoming, VarType.Decimal, col, errorIid, out providerError, out refusal);
                    return coercedDec is null
                        ? null
                        : RescaleNumericForClient(coercedDec, col.NumericPrecision, col.NumericScale, errorIid, out providerError, out refusal);
                }
            case NativeTypes.Complex:
                refusal = Failure.NotModelled(
                    "NotModelled.AdoComplexWrite",
                    $"Writing to complex column '{col.Name}' through ADO client cursor is not recorded");
                return null;
            default:
                refusal = Failure.NotModelled(
                    "NotModelled.AdoAssignConversion",
                    $"Client Field.Value assignment of {incoming.Type} into column '{col.Name}' (type {col.TypeCode}) is not recorded");
                return null;
        }
    }

    private static OwnedVariant? RescaleNumericForClient(
        OwnedVariant converted,
        byte precision,
        byte numericScale,
        in Guid errorIid,
        out MappedProviderError? providerError,
        out Failure? refusal)
    {
        providerError = null;
        refusal = null;
        bool isDraftDecimal38 = precision == 38 && numericScale == 0;
        if (!isDraftDecimal38 && (precision is 0 or > 28 || numericScale > precision))
        {
            return converted;
        }
        DecimalValue dv = converted.AsDecimal();
        UInt128 magnitude = ((UInt128)dv.High32 << 64) | dv.Low64;
        byte scale = dv.Scale;
        if (magnitude == 0)
        {
            scale = numericScale;
        }
        else
        {
            while (scale > numericScale && magnitude % 10 == 0)
            {
                magnitude /= 10;
                scale--;
            }
        }
        if (scale > numericScale)
        {
            converted.Dispose();
            refusal = Failure.NotModelled(
                "NotModelled.AdoClientNumericScale",
                $"Client cursor adNumeric(131) assignment with fractional scale {scale} exceeding column NumericScale {numericScale} (Precision {precision}) is not recorded");
            return null;
        }
        if (!isDraftDecimal38)
        {
            UInt128 limit = UInt128.One;
            for (int i = 0; i < precision; i++)
            {
                limit *= 10;
            }
            UInt128 maxBeforeScale = (limit - UInt128.One) / 10;
            while (scale < numericScale)
            {
                if (magnitude > maxBeforeScale)
                {
                    converted.Dispose();
                    providerError = AdoSqlErrors.MultipleStepOn(errorIid);
                    return null;
                }
                magnitude *= 10;
                scale++;
            }
            if (magnitude >= limit)
            {
                converted.Dispose();
                providerError = AdoSqlErrors.MultipleStepOn(errorIid);
                return null;
            }
        }
        bool negative = magnitude != 0 && dv.Negative;
        if (negative == dv.Negative
            && scale == dv.Scale
            && magnitude == (((UInt128)dv.High32 << 64) | dv.Low64))
        {
            return converted;
        }
        converted.Dispose();
        return OwnedVariant.FromDecimal(new DecimalValue(scale, negative, (uint)(magnitude >> 64), (ulong)magnitude));
    }

    private static OwnedVariant? CoerceScalar(
        in NativeVariant incoming,
        VarType target,
        ColumnDescriptor col,
        in Guid errorIid,
        out MappedProviderError? providerError,
        out Failure? refusal)
    {
        providerError = null;
        refusal = null;
        NativeVariant copy = incoming;
        OwnedVariant? converted = OwnedVariant.ChangeType(&copy, target, SessionLocale.Lcid, out int hr);
        if (converted is not null)
        {
            return converted;
        }
        if (hr == AdoObject.HResultOutOfRange)
        {
            providerError = col.TypeCode == NativeTypes.Byte
                ? AdoSqlErrors.MultipleStepOn(errorIid)
                : AdoSqlErrors.OutOfRangeOn(errorIid);
            return null;
        }
        if (hr == AdoObject.HResultTypeMismatch)
        {
            providerError = AdoSqlErrors.TypeMismatchOn(errorIid);
            return null;
        }
        providerError = AdoSqlErrors.MultipleStepOn(errorIid);
        return null;
    }

    private static bool VariantEquals(OwnedVariant a, OwnedVariant b)
    {
        VarType ta = a.Type;
        VarType tb = b.Type;
        if (ta == VarType.Null || ta == VarType.Empty)
        {
            return tb is VarType.Null or VarType.Empty;
        }
        if (tb is VarType.Null or VarType.Empty)
        {
            return false;
        }
        if (ta == VarType.Bstr && tb == VarType.Bstr)
        {
            // Note: uses Ordinal comparison; whether ACE Update Criteria WHERE compares Text case-insensitively is unrecorded.
            string sa = Args.Text((nint)a.Pointer) ?? "";
            string sb = Args.Text((nint)b.Pointer) ?? "";
            return string.Equals(sa, sb, StringComparison.Ordinal);
        }
        if (ta == (VarType.Array | VarType.UI1) && tb == (VarType.Array | VarType.UI1))
        {
            nint pa = a.Pointer->Pointer;
            nint pb = b.Pointer->Pointer;
            if (pa == 0 || pb == 0)
            {
                return pa == pb;
            }
            (int Lower, int Count)[] shapeA = SafeArrays.Shape(pa);
            (int Lower, int Count)[] shapeB = SafeArrays.Shape(pb);
            if (shapeA.Length != 1 || shapeB.Length != 1 || shapeA[0].Count != shapeB[0].Count)
            {
                return false;
            }
            int len = shapeA[0].Count;
            if (len == 0)
            {
                return true;
            }
            return new ReadOnlySpan<byte>(SafeArrays.ElementPointer(pa, shapeA[0].Lower), len)
                .SequenceEqual(new ReadOnlySpan<byte>(SafeArrays.ElementPointer(pb, shapeB[0].Lower), len));
        }
        if (ta == tb)
        {
            return ta switch
            {
                VarType.Bool => (short)a.Pointer->Int64 == (short)b.Pointer->Int64,
                VarType.I1 or VarType.UI1 => (byte)a.Pointer->Int64 == (byte)b.Pointer->Int64,
                VarType.I2 or VarType.UI2 => (short)a.Pointer->Int64 == (short)b.Pointer->Int64,
                VarType.I4 or VarType.UI4 or VarType.Error => (int)a.Pointer->Int64 == (int)b.Pointer->Int64,
                VarType.I8 or VarType.UI8 => a.Pointer->Int64 == b.Pointer->Int64,
                VarType.R4 => BitConverter.Int32BitsToSingle((int)a.Pointer->Int64) == BitConverter.Int32BitsToSingle((int)b.Pointer->Int64),
                VarType.R8 or VarType.Date => BitConverter.Int64BitsToDouble(a.Pointer->Int64) == BitConverter.Int64BitsToDouble(b.Pointer->Int64),
                VarType.Currency => a.Pointer->Int64 == b.Pointer->Int64,
                VarType.Decimal => AdoFilterExpression.CellAsDecimal(a) == AdoFilterExpression.CellAsDecimal(b),
                _ => a.Pointer->Int64 == b.Pointer->Int64,
            };
        }
        return false;
    }

    internal static int[] ResolvePrimaryKeyOrdinals(TableDefinition table, FormatDescriptor format, ColumnDescriptor[] columnMap)
    {
        LogicalIndex? pkLogical = table.LogicalIndexes.FirstOrDefault(ix => ix.IndexType == format.IndexDescriptor.PrimaryKeyType);
        if (pkLogical is null)
        {
            return [];
        }
        PhysicalIndex? pkPhys = table.PhysicalIndexes.FirstOrDefault(p => p.Number == pkLogical.PhysicalNumber);
        if (pkPhys is null || pkPhys.Columns.Count == 0)
        {
            return [];
        }
        var ordinals = new List<int>(pkPhys.Columns.Count);
        foreach (IndexColumn ixCol in pkPhys.Columns)
        {
            int selected = -1;
            for (int i = 0; i < columnMap.Length; i++)
            {
                if (columnMap[i].PhysicalNumber == ixCol.PhysicalNumber)
                {
                    selected = i;
                    break;
                }
            }
            if (selected < 0)
            {
                // Not all PK columns are present in the SELECT list; fall back to StoredRowId matching.
                return [];
            }
            ordinals.Add(selected);
        }
        return [.. ordinals];
    }

    internal static CatalogEntry? FindLocalTable(AdoOpenSession session, string tableName) =>
        session.Catalog.LocalTables(session.Format)
            .FirstOrDefault(e => CatalogRelationshipContext.NamesEqual(e.Name, tableName));

    private static void DisposeList(List<ClientRow> rows)
    {
        foreach (ClientRow row in rows)
        {
            row.Dispose();
        }
        rows.Clear();
    }

    private static void DisposeVariants(OwnedVariant[] arr, int? count = null)
    {
        int n = count ?? arr.Length;
        for (int i = 0; i < n; i++)
        {
            arr[i]?.Dispose();
        }
    }

    private static void DisposePartial(OwnedVariant[] a, OwnedVariant[] b, OwnedVariant[] c, int count)
    {
        for (int i = 0; i < count; i++)
        {
            a[i]?.Dispose();
            b[i]?.Dispose();
            c[i]?.Dispose();
        }
    }

    /// <summary>Minimal single-row <see cref="IMutableCursor"/> adapter so client batch mutations reuse <see cref="EditFrame"/>.</summary>
    internal sealed class SingleRowBatchCursor(AdoOpenSession session, TableDefinition table, RowId? currentRow)
        : IRecordCursor, IRowPositioned, IMutableCursor
    {
        private RowId? _currentRow = currentRow;
        private RowReader? _reader;
        private PrivateOverlay? _readerOverlay;
        private ulong _readerExtent;

        public TableDefinition Table => table;

        public RowId? CurrentRow => _currentRow;

        public bool Bof => _currentRow is null;

        public bool Eof => _currentRow is null;

        public bool NoMatch => false;

        public long RecordCount => _currentRow is null ? 0 : 1;

        public MoveOutcome MoveFirst() => MoveOutcome.NotSupported;
        public MoveOutcome MoveLast() => MoveOutcome.NotSupported;
        public MoveOutcome MoveNext() => MoveOutcome.NotSupported;
        public MoveOutcome MovePrevious() => MoveOutcome.NotSupported;
        public MoveOutcome Move(long rows) => MoveOutcome.NotSupported;

        public byte[]? GetBookmark(out CursorFailure? failure)
        {
            if (_currentRow is not { } row)
            {
                failure = CursorFailure.NoCurrentRecord;
                return null;
            }
            failure = null;
            return TableBookmark.Encode(row);
        }

        public CursorFailure? SetBookmark(ReadOnlySpan<byte> bookmark) => CursorFailure.InvalidBookmark;

        public FieldResult Read(ColumnDescriptor column)
        {
            if (_currentRow is not { } row)
            {
                return new FieldResult(default, CursorFailure.NoCurrentRecord);
            }
            // BUG-CRB-020: surface a structured cursor storage failure instead of NRE if RowReader.Open returns null.
            RowReader? reader = EnsureReader(out string? openDetail);
            if (reader is null)
            {
                return new FieldResult(default, CursorFailure.Storage, openDetail);
            }
            reader.Position(null);
            reader.Position(row);
            return reader.Read(column);
        }

        public TextFieldRead ReadText(ColumnDescriptor column)
        {
            if (_currentRow is not { } row)
            {
                return new TextFieldRead(new FieldResult(default, CursorFailure.NoCurrentRecord));
            }
            RowReader? reader = EnsureReader(out string? openDetail);
            if (reader is null)
            {
                return new TextFieldRead(new FieldResult(default, CursorFailure.Storage, openDetail));
            }
            reader.Position(null);
            reader.Position(row);
            return reader.ReadText(column);
        }

        public void OnRowDeleted() => _currentRow = null;

        public int? OnRowInserted(RowId row)
        {
            _currentRow = row;
            return 0;
        }

        public void Dispose()
        {
            _reader?.Dispose();
            _reader = null;
            _readerOverlay = null;
            _readerExtent = 0;
        }

        private RowReader? EnsureReader(out string? openDetail)
        {
            openDetail = null;
            PrivateOverlay? live = session.Transactions.OverlayOf(session.Cache);
            ulong liveExtent = PageAllocator.ExtentOf(session.Cache, session.PageCount, live);
            if (!ReferenceEquals(live, _readerOverlay) || liveExtent != _readerExtent || _reader is null)
            {
                _reader?.Dispose();
                _reader = null;
                _readerOverlay = live;
                _readerExtent = liveExtent;
                _reader = RowReader.Open(new PageSource(session.Cache, live), session.Format, table, liveExtent, out TraversalFailure? fail);
                if (_reader is null)
                {
                    _readerOverlay = null;
                    _readerExtent = 0;
                    openDetail = fail?.ToString() ?? "RowReader.Open returned null";
                }
            }
            return _reader;
        }
    }
}

/// <summary>
/// Per-<see cref="RecordsetObject"/> view and cursor wrapper over a shared <see cref="ClientRowBuffer"/>
/// (W-09/edit-client-batch). Each original client Recordset and each <c>Clone()</c> owns its own
/// <see cref="ClientBatchRowSource"/> with independent Filter/Sort/position/deleted-current state while sharing
/// the underlying <see cref="ClientRowBuffer"/>.
/// </summary>
internal sealed class ClientBatchRowSource : IAdoRowSource
{
    private readonly ClientRowBuffer _buffer;
    private readonly bool _isBatchOptimistic;
    private readonly bool _fromTable;
    private readonly bool _fromSavedQuery;
    private readonly bool _isPersisted;
    private readonly List<ClientRow> _view = [];
    private long _syncedVersion = -1;
    private int _lastFilterGroup;
    private AdoFilterExpression? _lastFilterExpr;
    private AdoSortSpec? _lastSortSpec;
    private ClientRow[]? _lastFetchedRows;
    private ClientRow? _currentRow;
    private ClientRow? _deletedCurrentRow;
    private int _deletedSlotIndex = -1;
    private bool _noCurrentAfterCancelAdd;
    private bool _hasMutated;
    private bool _disposed;

    public ClientBatchRowSource(
        ClientRowBuffer buffer,
        bool isBatchOptimistic,
        bool fromTable,
        bool fromSavedQuery,
        bool isPersisted = false)
    {
        _buffer = buffer;
        _isBatchOptimistic = isBatchOptimistic;
        _fromTable = fromTable;
        _fromSavedQuery = fromSavedQuery;
        _isPersisted = isPersisted;
        RebuildView(0, null, null, null, out _);
        _currentRow = _view.Count > 0 ? _view[0] : null;
    }

    public ClientRowBuffer Buffer => _buffer;

    public bool IsBatchOptimistic => _isBatchOptimistic;

    public bool IsTableSource => _fromTable;

    public bool IsSavedQuery => _fromSavedQuery;

    public bool IsPersisted => _isPersisted;

    public AdoFieldDescriptor[] Columns => _buffer.Columns;

    /// <summary>Client cursors do not hold server tables open.</summary>
    public IReadOnlyList<string> HeldTables => [];

    public int KnownCount
    {
        get
        {
            EnsureViewSynced();
            return _view.Count;
        }
    }

    public bool IsEmpty
    {
        get
        {
            EnsureViewSynced();
            return _view.Count == 0;
        }
    }

    public IReadOnlyList<ClientRow> View
    {
        get
        {
            EnsureViewSynced();
            return _view;
        }
    }

    public ClientRow? ActiveRow => _noCurrentAfterCancelAdd ? null : (_deletedCurrentRow ?? _currentRow);

    public ClientRow? CurrentRow => _noCurrentAfterCancelAdd ? null : _currentRow;

    public bool IsDeletedCurrent => _deletedCurrentRow is not null;

    public int DeletedSlotIndex => _deletedSlotIndex;

    public bool NoCurrentAfterCancelAdd => _noCurrentAfterCancelAdd;

    /// <summary>True once this Recordset has staged or flushed any mutation (used for <c>(3,3,3)</c> <c>Status = 0</c> per r-ado-1b/edit-pending-ops).</summary>
    public bool HasMutated
    {
        get => _hasMutated;
        set => _hasMutated = value;
    }

    public void SetOffViewCurrent(ClientRow row)
    {
        _currentRow = row;
        _deletedCurrentRow = null;
        _deletedSlotIndex = -1;
        _noCurrentAfterCancelAdd = false;
    }

    public ClientBatchRowSource CreateClone()
    {
        _buffer.AddRef();
        return new ClientBatchRowSource(_buffer, _isBatchOptimistic, _fromTable, _fromSavedQuery, _isPersisted);
    }

    /// <summary>Snapshot schema and rows (including pending Modified/New/Deleted states) for <c>Recordset.Save</c>.</summary>
    public PersistedRecordsetData SnapshotForPersist(bool isUpdatable)
    {
        EnsureViewSynced();
        AdoFieldDescriptor[] cols = _buffer.Columns;
        int colCount = cols.Length;
        var persistedCols = new PersistedColumn[colCount];
        string? baseTable = string.IsNullOrEmpty(_buffer.TableName) ? null : _buffer.TableName;
        for (int i = 0; i < colCount; i++)
        {
            AdoFieldDescriptor c = cols[i];
            persistedCols[i] = new PersistedColumn(
                c.Name,
                c.AdoType,
                c.DefinedSize,
                c.Precision,
                c.NumericScale,
                c.Attributes,
                BaseTableName: baseTable,
                BaseColumnName: _buffer.BaseColumnNames[i],
                IsKeyColumn: _buffer.PkSelectedOrdinals.Contains(i));
        }

        bool hasFilter = _lastFilterGroup != 0 || _lastFilterExpr is not null;
        bool hasSort = _lastSortSpec is { Keys.Length: > 0 };
        IEnumerable<ClientRow> sourceRows;
        if (hasFilter)
        {
            sourceRows = _view;
        }
        else if (hasSort)
        {
            sourceRows = _view.Concat(_buffer.Rows.Where(static r => r.State == ClientRowState.Deleted));
        }
        else
        {
            sourceRows = _buffer.Rows;
        }

        var rows = new List<PersistedRow>(_view.Count);
        foreach (ClientRow r in sourceRows)
        {
            if (r.State == ClientRowState.Purged)
            {
                continue;
            }
            var cur = new OwnedVariant[colCount];
            var orig = new OwnedVariant[colCount];
            var mods = new bool[colCount];
            for (int c = 0; c < colCount; c++)
            {
                cur[c] = r.Current[c].CopyPreservingReference();
                orig[c] = r.Original[c].CopyPreservingReference();
                mods[c] = r.ModifiedColumns[c];
            }
            rows.Add(new PersistedRow(r.State, cur, orig, mods, r.StagingOrder));
        }

        return new PersistedRecordsetData(persistedCols, rows, baseTable, isUpdatable);
    }

    public bool TrySeek(int index, out Failure? failure)
    {
        failure = null;
        EnsureViewSynced();
        if (index < 0 || index >= _view.Count)
        {
            return false;
        }
        _currentRow = _view[index];
        _deletedCurrentRow = null;
        _deletedSlotIndex = -1;
        _noCurrentAfterCancelAdd = false;
        return true;
    }

    public OwnedVariant? ReadValue(int ordinal, bool isClientCursor, out Failure? failure)
    {
        failure = null;
        ClientRow? row = ActiveRow;
        if (row is null)
        {
            failure = AdoObject.AdoFailure(AdoErrors.NoCurrentRecord, "ADODB.Field", AdoTypes.Field.Iid);
            return null;
        }
        if (row.State is ClientRowState.Deleted or ClientRowState.Purged)
        {
            failure = AdoSqlErrors.ClientDeletedRowHandle().ComFailure;
            return null;
        }
        if (row.UnrecordedAppendChunkOrdinals is not null && row.UnrecordedAppendChunkOrdinals.Contains(ordinal))
        {
            failure = Failure.NotModelled(
                "NotModelled.AdoFieldAppendChunkArg",
                $"Reading field '{_buffer.Columns[ordinal].Name}' after unrecorded Client Batch AppendChunk is not recorded");
            return null;
        }
        if (_buffer.IsLiveBinaryGuard && !_isBatchOptimistic && _buffer.Columns[ordinal].AdoType is 204 or 205)
        {
            failure = Failure.NotModelled(
                "NotModelled.AdoSqlBinaryCursor",
                $"Reading Binary/OLE field '{_buffer.Columns[ordinal].Name}' on live client batch SELECT is not recorded");
            return null;
        }
        return row.Current[ordinal].CopyPreservingReference();
    }

    public CallResult ReadCallResult(int ordinal, bool isClientCursor, out Failure? failure)
    {
        failure = null;
        ClientRow? row = ActiveRow;
        if (row is null)
        {
            failure = AdoObject.AdoFailure(AdoErrors.NoCurrentRecord, "ADODB.Field", AdoTypes.Field.Iid);
            return default;
        }
        if (row.State is ClientRowState.Deleted or ClientRowState.Purged)
        {
            failure = AdoSqlErrors.ClientDeletedRowHandle().ComFailure;
            return default;
        }
        if (row.UnrecordedAppendChunkOrdinals is not null && row.UnrecordedAppendChunkOrdinals.Contains(ordinal))
        {
            failure = Failure.NotModelled(
                "NotModelled.AdoFieldAppendChunkArg",
                $"Reading field '{_buffer.Columns[ordinal].Name}' after unrecorded Client Batch AppendChunk is not recorded");
            return default;
        }
        if (_buffer.IsLiveBinaryGuard && !_isBatchOptimistic && _buffer.Columns[ordinal].AdoType is 204 or 205)
        {
            failure = Failure.NotModelled(
                "NotModelled.AdoSqlBinaryCursor",
                $"Reading Binary/OLE field '{_buffer.Columns[ordinal].Name}' on live client batch SELECT is not recorded");
            return default;
        }
        return AdoFieldValues.CallResultFromOwnedVariant(row.Current[ordinal], preserveReference: true);
    }

    public OwnedVariant? ReadOriginalValue(int ordinal, out Failure? failure)
    {
        failure = null;
        ClientRow? row = ActiveRow;
        if (row is null)
        {
            failure = AdoObject.AdoFailure(AdoErrors.NoCurrentRecord, "ADODB.Field", AdoTypes.Field.Iid);
            return null;
        }
        if (row.State is ClientRowState.Deleted or ClientRowState.Purged)
        {
            failure = AdoSqlErrors.ClientDeletedRowHandle().ComFailure;
            return null;
        }
        if (_buffer.IsLiveBinaryGuard && _buffer.Columns[ordinal].AdoType is 204 or 205)
        {
            failure = Failure.NotModelled(
                "NotModelled.AdoSqlBinaryCursor",
                $"Reading OriginalValue of Binary/OLE field '{_buffer.Columns[ordinal].Name}' on live client batch SELECT is not recorded");
            return null;
        }
        return row.Original[ordinal].CopyPreservingReference();
    }

    public OwnedVariant? ReadUnderlyingValue(int ordinal, out Failure? failure)
    {
        failure = null;
        ClientRow? row = ActiveRow;
        if (row is null)
        {
            failure = AdoObject.AdoFailure(AdoErrors.NoCurrentRecord, "ADODB.Field", AdoTypes.Field.Iid);
            return null;
        }
        if (row.State is ClientRowState.Deleted or ClientRowState.Purged)
        {
            failure = AdoSqlErrors.ClientDeletedRowHandle().ComFailure;
            return null;
        }
        if (_buffer.IsLiveBinaryGuard && _buffer.Columns[ordinal].AdoType is 204 or 205)
        {
            failure = Failure.NotModelled(
                "NotModelled.AdoSqlBinaryCursor",
                $"Reading UnderlyingValue of Binary/OLE field '{_buffer.Columns[ordinal].Name}' on live client batch SELECT is not recorded");
            return null;
        }
        return row.Underlying[ordinal].CopyPreservingReference();
    }

    public bool RebuildView(
        int filterGroup,
        AdoFilterExpression? filterExpr,
        AdoSortSpec? sortSpec,
        ClientRow[]? fetchedRows,
        out Failure? failure)
    {
        failure = null;
        if (_buffer.IsLiveBinaryGuard && filterExpr is not null && filterExpr.ReferencesBinaryColumn(_buffer.Columns, out string? binCol))
        {
            failure = Failure.NotModelled(
                "NotModelled.AdoSqlBinaryCursor",
                $"Filtering on Binary/OLE field '{binCol}' on live client batch SELECT is not recorded");
            return false;
        }
        if (filterGroup == 2 && _buffer.UnrecordedAffectedFilterRefusal is { } affectedRefusal)
        {
            failure = affectedRefusal;
            return false;
        }
        ClientRow[]? nextFetched = filterGroup != 3 ? null : (fetchedRows ?? _lastFetchedRows);
        var nextView = new List<ClientRow>();

        if (filterGroup == 3) // adFilterFetchedRecords
        {
            // evidence/r-q93-ready-gate/ado-batch-edits-kept-pages-discriminator-accdb 1c60aa37fc.a1 calls 49-53:
            // adFilterFetchedRecords preserves every non-purged row captured from the prior view, including
            // pending-deleted rows captured from Filter = adFilterPendingRecords (1).
            if (nextFetched is { Length: > 0 })
            {
                foreach (ClientRow fetchedRow in nextFetched)
                {
                    if (fetchedRow.State != ClientRowState.Purged)
                    {
                        if (filterExpr is null || filterExpr.MatchesClientRow(fetchedRow, out failure))
                        {
                            if (failure is not null)
                            {
                                return false;
                            }
                            nextView.Add(fetchedRow);
                        }
                        else if (failure is not null)
                        {
                            return false;
                        }
                    }
                }
            }
        }
        else
        {
            foreach (ClientRow row in _buffer.Rows)
            {
                bool groupMatch = filterGroup switch
                {
                    0 => row.State is ClientRowState.Clean or ClientRowState.New or ClientRowState.Modified,
                    1 => row.IsPending,
                    2 => row.InAffectedGroup && row.State != ClientRowState.Purged,
                    5 => row.InConflictingGroup && row.State != ClientRowState.Purged,
                    _ => false,
                };
                if (!groupMatch)
                {
                    continue;
                }
                if (filterExpr is not null)
                {
                    bool matched = filterExpr.MatchesClientRow(row, out failure);
                    if (failure is not null)
                    {
                        return false;
                    }
                    if (!matched)
                    {
                        continue;
                    }
                }
                nextView.Add(row);
            }
        }

        if (sortSpec is not null && sortSpec.Keys.Length > 0)
        {
            if (!sortSpec.SortClientRows(nextView, out failure))
            {
                return false;
            }
        }

        _lastFilterGroup = filterGroup;
        _lastFilterExpr = filterExpr;
        _lastSortSpec = sortSpec;
        _lastFetchedRows = nextFetched;
        _view.Clear();
        _view.AddRange(nextView);
        _syncedVersion = _buffer.Version;
        return true;
    }

    public void EnsureViewSynced()
    {
        if (_syncedVersion == _buffer.Version)
        {
            return;
        }
        // r-fix-wire-ado/batch-scope-group-unposted-edit #48-#63 & r-q75 f3a72f48de.a1: after UpdateBatch(2)
        // under group filters (1, 2, 3, 5), existing rows stay in the view until Filter is re-applied; Purged rows drop out.
        if (_lastFilterGroup is 1 or 2 or 3 or 5)
        {
            _view.RemoveAll(static r => r.State == ClientRowState.Purged);
            _syncedVersion = _buffer.Version;
            return;
        }
        RebuildView(_lastFilterGroup, _lastFilterExpr, _lastSortSpec, null, out _);
    }

    public int AppendAddedRowToView(ClientRow newRow)
    {
        EnsureViewSynced();
        int existing = _view.IndexOf(newRow);
        if (existing < 0)
        {
            _view.Add(newRow);
            existing = _view.Count - 1;
        }
        _currentRow = newRow;
        _deletedCurrentRow = null;
        _deletedSlotIndex = -1;
        _noCurrentAfterCancelAdd = false;
        _syncedVersion = _buffer.Version;
        return existing;
    }

    public int ReSortKeepingCurrent(AdoSortSpec? sortSpec, out Failure? failure)
    {
        failure = null;
        EnsureViewSynced();
        if (sortSpec is not null && sortSpec.Keys.Length > 0)
        {
            if (!sortSpec.SortClientRows(_view, out failure))
            {
                return -1;
            }
        }
        return _currentRow is null ? -1 : _view.IndexOf(_currentRow);
    }

    public void SetDeletedCurrent(ClientRow deletedRow, int slotIndex)
    {
        EnsureViewSynced();
        _deletedCurrentRow = deletedRow;
        _deletedSlotIndex = Math.Clamp(slotIndex, 0, _view.Count);
        _currentRow = null;
        _noCurrentAfterCancelAdd = false;
    }

    public void ClampDeletedSlotIndex(int clampedSlot)
    {
        if (_deletedCurrentRow is not null)
        {
            _deletedSlotIndex = Math.Clamp(clampedSlot, 0, _view.Count);
        }
    }

    /// <summary>
    /// Computes the view slot where a row deleted by a sibling <c>Clone</c> logically sits in the synced view,
    /// accounting for any earlier rows also removed before this cursor re-synced (BUG-CRB-040).
    /// </summary>
    public int EstimateResumeSlot(ClientRow deletedRow, int fallbackSlot)
    {
        EnsureViewSynced();
        if (_lastSortSpec is null || _lastSortSpec.Keys.Length == 0)
        {
            int bufIdx = _buffer.IndexOfRow(deletedRow);
            if (bufIdx >= 0)
            {
                int before = 0;
                foreach (ClientRow v in _view)
                {
                    int vi = _buffer.IndexOfRow(v);
                    if (vi >= 0 && vi < bufIdx)
                    {
                        before++;
                    }
                }
                return before;
            }
        }
        return Math.Clamp(fallbackSlot, 0, _view.Count);
    }

    public void SetNoCurrentAfterCancelAdd()
    {
        EnsureViewSynced();
        _deletedCurrentRow = null;
        _deletedSlotIndex = -1;
        _currentRow = null;
        _noCurrentAfterCancelAdd = true;
    }

    public void ClearTransientRowState()
    {
        _deletedCurrentRow = null;
        _deletedSlotIndex = -1;
        _noCurrentAfterCancelAdd = false;
    }

    public bool ConsumeDeletedCurrent(out int resumeSlotIndex)
    {
        if (_deletedCurrentRow is null)
        {
            resumeSlotIndex = -1;
            return false;
        }
        resumeSlotIndex = _deletedSlotIndex;
        _deletedCurrentRow = null;
        _deletedSlotIndex = -1;
        _noCurrentAfterCancelAdd = false;
        return true;
    }

    public int IndexOfRow(ClientRow? row)
    {
        if (row is null)
        {
            return -1;
        }
        EnsureViewSynced();
        return _view.IndexOf(row);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _view.Clear();
        _currentRow = null;
        _deletedCurrentRow = null;
        _buffer.Release();
    }
}
