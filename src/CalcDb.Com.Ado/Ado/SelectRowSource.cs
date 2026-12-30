using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Com.Declarations;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql;
using CalcDb.Sql.Spill;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Values.Windows;

namespace CalcDb.Com.Ado;

internal enum AdoSelectRoute
{
    RecordsetOpenSql,
    RecordsetOpenCommand,
    ConnectionExecuteSql,
    CommandExecuteSql,
    SavedQuery,
}

internal readonly record struct AdoSelectContext(
    bool IsMdb,
    AdoSelectRoute Route,
    int CursorLocation,
    int CursorType,
    int LockType,
    bool IsAdCmdText = false,
    bool NoRecords = false);

/// <summary>
/// SQL shape classification for ADO <c>Recordset.RecordCount</c> against retained ACE records
/// (r-q2-expr-sql/demand-ado-events-shapes, r-str-ado-act/ado-rs-cursors, r-fix-wire-ado/ado-rs-cursors-writable,
/// r-ado-1b/rs-source-kinds, r-ado-1b/rs-lock-matrix, r-ado-1b/conn-cursorlocation-inherit, r-ado-1b/view-sort-server,
/// r-q-ado-misc/cursor-external-visibility).
/// </summary>
internal enum AdoSelectShape : byte
{
    PlainSingleTable,
    GroupByUnordered,
    DistinctUnordered,
    TopOrdered,
    Union,
    Crosstab,
    Subquery,
    NoFrom,
    Join,
    UngroupedAggregate,
    GroupByHaving,
    GroupByOrderBy,
    GroupByCombined,
    DistinctOrderBy,
    DistinctCombined,
    DistinctRow,
    TopPercent,
    TopWithoutOrderBy,
}

/// <summary>Server-side row source over <see cref="SelectCursor"/> (shared through <see cref="CalcDb.Sql"/>).</summary>
internal sealed unsafe class SelectRowSource : IAdoRowSource
{
    private readonly AdoOpenSession _session;
    private readonly BoundSelect _plan;
    private readonly SelectCursor _cursor;
    private readonly ISqlTempStore? _tempStore;
    private readonly SqlExecutionOptions _executionOptions;
    private readonly AdoFieldDescriptor[] _columns;
    private readonly string[] _heldTables;
    private readonly AdoSelectContext _context;
    private readonly AdoSelectShape _shape;
    private readonly bool _isSavedQuery;
    private readonly bool _hasSavedQueryFromSource;
    private readonly bool _stickyAtOpen;
    private SqlFailure? _lastFetchFailure;
    private long _lastFetchRecordCount = -1;
    private int _cursorIndex;
    private int _knownCount;
    private HashSet<int>? _corruptDateTime2Columns;

    private SelectRowSource(
        AdoOpenSession session,
        BoundSelect plan,
        SelectCursor cursor,
        ISqlTempStore? tempStore,
        SqlExecutionOptions executionOptions,
        AdoFieldDescriptor[] columns,
        string[] heldTables,
        int knownCount,
        AdoSelectContext context,
        AdoSelectShape shape,
        bool isSavedQuery,
        bool hasSavedQueryFromSource)
    {
        _session = session;
        _plan = plan;
        _cursor = cursor;
        _tempStore = tempStore;
        _executionOptions = executionOptions;
        _columns = columns;
        _heldTables = heldTables;
        _context = context;
        _shape = shape;
        _isSavedQuery = isSavedQuery;
        _hasSavedQueryFromSource = hasSavedQueryFromSource;
        _stickyAtOpen = cursor.FetchFailure is not null;
        _knownCount = knownCount;
        _cursorIndex = cursor.Eof ? -1 : 0;
    }

    internal SqlExecutionOptions ExecutionOptions => _executionOptions;

    internal LazySqlTempStore? LazyTempStore => _tempStore as LazySqlTempStore;

    public AdoSelectContext Context => _context;

    public AdoSelectShape Shape => _shape;

    public bool HasSavedQueryFromSource => _hasSavedQueryFromSource;

    internal PersistedColumn[] BuildPersistColumns(AdoOpenSession session)
    {
        string? singleTable = _plan.Sources.Count == 1 && _plan.Sources[0].TableName.Length > 0
            ? _plan.Sources[0].TableName
            : null;
        // Resolve PK columns per source table so multi-table INNER JOIN queries (evidence/r-ado-stream-record-adox/
        // ado-record-and-mspersist-edges-accdb 0aa3112f59.a1 output_join.adtg & output_join.xml) mark key columns
        // on every participating base table (e.g. P.PID and C.CID).
        var pkPhysicalBySource = new HashSet<int>?[_plan.Sources.Count];
        for (int s = 0; s < _plan.Sources.Count; s++)
        {
            string srcTable = _plan.Sources[s].TableName;
            if (srcTable.Length == 0
                || ClientRowBuffer.FindLocalTable(session, srcTable) is not { } entry
                || session.Definition(entry, out _) is not { } tableDef)
            {
                continue;
            }
            LogicalIndex? pkLogical = tableDef.LogicalIndexes.FirstOrDefault(ix => ix.IndexType == session.Format.IndexDescriptor.PrimaryKeyType);
            PhysicalIndex? pkPhys = pkLogical is null ? null : tableDef.PhysicalIndexes.FirstOrDefault(p => p.Number == pkLogical.PhysicalNumber);
            if (pkPhys is not null && pkPhys.Columns.Count > 0)
            {
                pkPhysicalBySource[s] = [.. pkPhys.Columns.Select(static c => c.PhysicalNumber)];
            }
        }

        var result = new PersistedColumn[_columns.Length];
        for (int i = 0; i < _columns.Length; i++)
        {
            AdoFieldDescriptor c = _columns[i];
            int srcIdx = c.IsBaseTableColumn && c.BaseSourceIndex >= 0 && c.BaseSourceIndex < _plan.Sources.Count
                ? c.BaseSourceIndex
                : (singleTable is not null ? 0 : -1);
            string? baseTable = srcIdx >= 0 ? _plan.Sources[srcIdx].TableName : singleTable;
            string? baseCol = c.BaseColumn?.Name;
            HashSet<int>? pkPhysical = srcIdx >= 0 ? pkPhysicalBySource[srcIdx] : null;
            bool isKey = c.BaseColumn is { } bc && pkPhysical is not null && pkPhysical.Contains(bc.PhysicalNumber);
            result[i] = new PersistedColumn(
                c.Name,
                c.AdoType,
                c.DefinedSize,
                c.Precision,
                c.NumericScale,
                c.Attributes,
                BaseTableName: string.IsNullOrEmpty(baseTable) ? null : baseTable,
                BaseColumnName: baseCol,
                IsKeyColumn: isKey);
        }
        return result;
    }

    public static SelectRowSource? Open(
        AdoOpenSession session,
        string sql,
        bool isSavedQuery,
        AdoSelectContext context,
        out MappedProviderError? providerError,
        out Failure? refusal,
        out AdoFieldDescriptor[]? failedOpenColumns,
        IReadOnlyList<AdoCommandParam>? commandParameters = null,
        bool commandPrepared = false,
        CancellationToken cancellationToken = default)
    {
        providerError = null;
        refusal = null;
        failedOpenColumns = null;
        // evidence/r-oledb-odbc/error-record-channels (#122): rewrite positional '?' placeholders on direct SQL even when
        // executed via Connection.Execute without a Command, so unbound '?' surfaces 0x80040E10 (3061) instead of syntax error.
        string effectiveSql = !isSavedQuery
            ? AdoSqlText.RewriteQuestionMarkParameters(sql, out _)
            : sql;
        session.Sql.ClearLastLinkedError();
        BoundSelect? plan = BoundSelect.Prepare(effectiveSql, session.SqlWithViews, out SqlFailure? failure, ansi92Like: true);
        if (plan is null)
        {
            if (session.TryLinkedTargetRefusal(failure!, out refusal))
            {
                return null;
            }
            providerError = AdoSqlErrors.TryMap(failure!, isSavedQuery, out refusal, isSelect: true, session: session.Core);
            return null;
        }
        // evidence/r-q50-jk44-ddl-vis/vis-cross-ddl-accdb, vis-cross-ddl-mdb calls 124-147:
        // direct single-table SELECT on a table dropped by another in-process session while this Connection's catalog
        // is stale fails 0x80040E37 / 3011 / -543884569 without refreshing Connection.Catalog (OpenSchema(20) still lists it).
        if (!isSavedQuery && plan.Sources.Count == 1
            && plan.Sources[0].TableName is { Length: > 0 } droppedTable
            && session.Core.IsTableExternallyDropped(droppedTable))
        {
            plan.Dispose();
            providerError = AdoSqlErrors.ObjectNotFound(droppedTable);
            return null;
        }
        NativeVariant?[]? boundParams = null;
        if (plan.Parameters.Count > 0 && commandParameters is not null)
        {
            boundParams = AdoCommandParameters.BindPositional(
                session,
                plan.Parameters,
                commandParameters,
                isSavedQuery,
                out providerError,
                out refusal,
                prepared: commandPrepared,
                effectiveSql: effectiveSql,
                isCommandExecute: context.Route == AdoSelectRoute.CommandExecuteSql
                    && context.CursorLocation == 2
                    && context.IsAdCmdText
                    && !context.NoRecords);
            if (providerError is not null || refusal is not null)
            {
                plan.Dispose();
                return null;
            }
        }
        // Snapshot ResultKind allows MoveFirst even on ForwardOnly ADO cursors (r-oledb-odbc/fetch-moves #37).
        SqlExecutionOptions execOptions = AdoSqlExecution.CreateOnDemandOptions(session.ActivePlanCache);
        ISqlTempStore? tempStore = execOptions.TempStore;
        SelectCursor? cursor;
        try
        {
            session.Sql.ClearLastLinkedError();
            cursor = SelectCursor.Open(
                plan,
                session.Sql,
                ResultKind.Snapshot,
                boundParams,
                execOptions,
                out failure,
                cancellationToken: cancellationToken);
        }
        catch
        {
            tempStore?.Dispose();
            plan.Dispose();
            throw;
        }
        finally
        {
            AdoCommandParameters.Release(boundParams);
        }
        if (cursor is null)
        {
            tempStore?.Dispose();
            if (session.TryLinkedTargetRefusal(failure!, out refusal))
            {
                plan.Dispose();
                return null;
            }
            if (failure is { IsNotModelled: false } f && (f.FromDomainFunction || f.Number is 3354 or 6))
            {
                // r-q53-conv-abspos-subq-loc/subq-grp-decagg-ado-* (3354, Overflow 6), r-q52-ddl-make-domain/domain-ado-* (3078, 3061, 3075):
                // ACE retains the prepared column schema on Recordset.Fields when execution fails after prepare.
                failedOpenColumns = BuildSelectColumns(session, plan, cursor: null, out _);
            }
            plan.Dispose();
            providerError = AdoSqlErrors.TryMap(failure!, isSavedQuery, out refusal, isSelect: true, session: session.Core);
            return null;
        }

        try
        {
            bool allowFixedChar = !context.IsMdb
                && context.Route == AdoSelectRoute.RecordsetOpenSql
                && context.CursorLocation == 3
                && context.CursorType == 3
                && context.LockType == 1;
            AdoFieldDescriptor[] columns = BuildSelectColumns(session, plan, cursor, out AdoSelectShape shape, allowFixedChar);

            string[] heldTables = [.. plan.Sources.Where(s => s.TableName.Length > 0).Select(s => s.TableName).Distinct(StringComparer.OrdinalIgnoreCase)];
            bool hasSavedQueryFromSource = !plan.HasSubqueryFromSource
                && plan.Sources.Count == 1
                && plan.Sources[0].TableName.Length == 0
                && !string.IsNullOrEmpty(plan.Sources[0].ScopeName)
                && session.FindSavedQuery(plan.Sources[0].ScopeName) is not null;
            int knownCount = cursor.Eof ? 0 : -1;
            return new SelectRowSource(session, plan, cursor, tempStore, execOptions, columns, heldTables, knownCount, context, shape, isSavedQuery, hasSavedQueryFromSource);
        }
        catch
        {
            cursor.Dispose();
            tempStore?.Dispose();
            plan.Dispose();
            throw;
        }
    }

    internal static bool TryPrepareColumns(AdoOpenSession session, string sql, out AdoFieldDescriptor[] columns)
    {
        columns = [];
        using BoundSelect? plan = BoundSelect.Prepare(sql, session.SqlWithViews, out _, ansi92Like: true);
        if (plan is null)
        {
            return false;
        }
        columns = BuildSelectColumns(session, plan, cursor: null, out _);
        return true;
    }

    private static AdoFieldDescriptor[] BuildSelectColumns(AdoOpenSession session, BoundSelect plan, SelectCursor? cursor, out AdoSelectShape shape, bool allowFixedChar = false)
    {
        IReadOnlyList<ResultColumn> resultCols = cursor is not null ? cursor.Columns : plan.Columns;
        int colCount = resultCols.Count;
        var columns = new AdoFieldDescriptor[colCount];
        Dictionary<string, TableDefinition?>? tableCache = null;
        TableDefinition? ResolveTable(string tableName)
        {
            tableCache ??= new Dictionary<string, TableDefinition?>(StringComparer.OrdinalIgnoreCase);
            if (!tableCache.TryGetValue(tableName, out TableDefinition? tbl))
            {
                tbl = session.Sql.Table(tableName);
                tableCache[tableName] = tbl;
            }
            return tbl;
        }
        Dictionary<string, IReadOnlyList<ComplexColumnInfo>?>? complexCache = null;
        ComplexColumnInfo? ResolveComplexColumn(string tableName, string columnName)
        {
            complexCache ??= new Dictionary<string, IReadOnlyList<ComplexColumnInfo>?>(StringComparer.OrdinalIgnoreCase);
            if (!complexCache.TryGetValue(tableName, out IReadOnlyList<ComplexColumnInfo>? infos))
            {
                TableDefinition? tbl = ResolveTable(tableName);
                infos = tbl is null ? null : session.Sql.ComplexColumns(tableName, tbl, out _);
                complexCache[tableName] = infos;
            }
            return infos?.FirstOrDefault(i => string.Equals(i.ColumnName, columnName, StringComparison.OrdinalIgnoreCase));
        }
        shape = ClassifySelectShape(plan);
        bool allowSameTableMultiColServerOrigin = !plan.HasGroupBy && !plan.IsGrouped && plan.Parameters.Count == 0;
        for (int i = 0; i < colCount; i++)
        {
            int? daoType;
            string? typeOpen;
            if (cursor is not null)
            {
                daoType = cursor.FieldType(i, out typeOpen);
            }
            else
            {
                daoType = resultCols[i].FieldType;
                typeOpen = resultCols[i].TypeOpen;
            }
            columns[i] = AdoFieldDescriptor.FromSelectColumn(
                resultCols[i],
                daoType,
                typeOpen,
                plan.Sources,
                ResolveComplexColumn,
                ResolveTable,
                session.Format,
                allowFixedChar,
                allowSameTableMultiColServerOrigin);
        }
        AdoFieldDescriptor.AssignClientKeyColumns(columns, ResolveTable, session.Format);
        return columns;
    }

    internal static AdoSelectShape ClassifySelectShape(BoundSelect plan)
    {
        if (plan.IsUnion)
        {
            return AdoSelectShape.Union;
        }
        if (plan.IsCrosstab)
        {
            return AdoSelectShape.Crosstab;
        }
        if (!plan.HasFrom)
        {
            return AdoSelectShape.NoFrom;
        }
        if (plan.HasSubqueryFromSource)
        {
            return AdoSelectShape.Subquery;
        }
        if (plan.HasMultiOrJoinFromSource)
        {
            return AdoSelectShape.Join;
        }
        if (plan.Sources.Count != 1 || plan.Sources[0].TableName.Length == 0)
        {
            return AdoSelectShape.Subquery;
        }
        if (plan.Predicate == SelectPredicate.DistinctRow)
        {
            return AdoSelectShape.DistinctRow;
        }
        if (plan.HasGroupBy)
        {
            if (plan.Predicate != SelectPredicate.All || plan.Top is not null)
            {
                return AdoSelectShape.GroupByCombined;
            }
            if (plan.HasHaving)
            {
                return AdoSelectShape.GroupByHaving;
            }
            if (plan.HasOrderBy)
            {
                return AdoSelectShape.GroupByOrderBy;
            }
            return AdoSelectShape.GroupByUnordered;
        }
        if (plan.HasHaving || plan.IsGrouped)
        {
            return AdoSelectShape.UngroupedAggregate;
        }
        if (plan.Predicate == SelectPredicate.Distinct)
        {
            if (plan.Top is not null)
            {
                return AdoSelectShape.DistinctCombined;
            }
            if (plan.HasOrderBy)
            {
                return AdoSelectShape.DistinctOrderBy;
            }
            return AdoSelectShape.DistinctUnordered;
        }
        if (plan.Top is { } top)
        {
            if (top.Percent)
            {
                return AdoSelectShape.TopPercent;
            }
            if (!plan.HasOrderBy)
            {
                return AdoSelectShape.TopWithoutOrderBy;
            }
            return AdoSelectShape.TopOrdered;
        }
        return AdoSelectShape.PlainSingleTable;
    }

    public AdoFieldDescriptor[] Columns => _columns;

    public IReadOnlyList<string> HeldTables => _heldTables;

    public int KnownCount => _knownCount;

    public bool IsEmpty => _knownCount == 0 || (_cursor.Bof && _cursor.Eof);

    public MappedProviderError? LastSeekProviderError { get; private set; }

    public bool IsLastSeekSticky { get; private set; }

    public bool TrySeek(int index, out Failure? failure)
    {
        LastSeekProviderError = null;
        IsLastSeekSticky = false;
        failure = null;
        if (index < 0 || (_knownCount >= 0 && index >= _knownCount))
        {
            return false;
        }
        if (index == _cursorIndex)
        {
            return true;
        }
        MoveOutcome outcome;
        _session.Sql.ClearLastLinkedError();
        if (index == 0)
        {
            outcome = _cursor.MoveFirst();
        }
        else if (_cursorIndex >= 0)
        {
            outcome = _cursor.Move(index - _cursorIndex);
        }
        else
        {
            outcome = _cursor.MoveFirst();
            if (outcome == MoveOutcome.Moved && index > 0)
            {
                outcome = _cursor.Move(index);
            }
        }
        if (_cursor.FetchFailure is { } fetch)
        {
            failure = RecordAndMapFetchFailure(fetch);
            return false;
        }
        _lastFetchFailure = null;
        _lastFetchRecordCount = -1;
        if (outcome != MoveOutcome.Moved || _cursor.Eof || _cursor.Bof)
        {
            if (_knownCount < 0)
            {
                if (_cursor.TryRecordCount(out long cursorCount, out string? openName, out string? openDetail))
                {
                    _knownCount = (int)cursorCount;
                }
                else if (_cursor.Eof && _cursorIndex >= 0 && index == _cursorIndex + 1)
                {
                    _knownCount = _cursorIndex + 1;
                }
                else if (string.Equals(openName, "NotModelled.QueryRecordCount.FetchFailure", StringComparison.Ordinal))
                {
                    _cursorIndex = -1;
                    failure = Failure.NotModelled(openName!, openDetail!);
                    return false;
                }
            }
            _cursorIndex = -1;
            return false;
        }
        _cursorIndex = index;
        return true;
    }

    public OwnedVariant? ReadValue(int ordinal, bool isClientCursor, out Failure? failure)
    {
        failure = null;
        AdoFieldDescriptor desc = _columns[ordinal];
        if (desc.MetadataRefusal is { } metaRefusal)
        {
            failure = metaRefusal;
            return null;
        }
        if (desc.IsBaseTableColumn && desc.AdoType is 204 or 205
            && !IsRecordedBinaryOrOleRead(desc.AdoType, out failure))
        {
            return null;
        }

        _session.Sql.ClearLastLinkedError();
        bool ok = _cursor.Read(ordinal, out NativeVariant sqlVal, out SqlFailure? sqlFail);
        if (!ok && _session.TryLinkedTargetRefusal(sqlFail!, out failure))
        {
            return null;
        }

        // Base table Guid, Precision-38 Decimal, or Complex columns: SelectCursor.Read already stood
        // on the row before evaluating ExpressionProgram / ExpressionEvaluator, so read directly through the positioned IRecordCursor.
        // Base table Binary (204) and OLE (205) columns now flow through CalcDb.Sql -> AdoFieldValues.FromSqlVariant.
        if (desc.IsBaseTableColumn && desc.BaseColumn is { } baseCol
            && baseCol.TypeCode is NativeTypes.Guid or NativeTypes.Numeric or NativeTypes.Complex)
        {
            if (!ok && sqlFail is { Number: 3021 })
            {
                failure = AdoObject.AdoFailure(AdoErrors.NoCurrentRecord, "ADODB.Field", AdoTypes.Field.Iid);
                return null;
            }
            if (!ok && sqlFail is { IsNotModelled: true, NotModelled: "NotModelled.RowOrder" })
            {
                failure = Failure.NotModelled(sqlFail.NotModelled, sqlFail.Message);
                return null;
            }
            IRecordCursor? reader = ((IExpressionRow)_cursor).Source(desc.BaseSourceIndex);
            if (reader is null)
            {
                return OwnedVariant.Null();
            }
            FieldResult raw = reader.Read(baseCol);
            if (!raw.Succeeded)
            {
                failure = raw.Failure == CursorFailure.DeletedRecord
                    ? AdoSqlErrors.RecordIsDeleted().ComFailure
                    : Failure.NotImplemented($"ADO Field.Value raw read failed: {raw.Failure} {raw.Detail}");
                return null;
            }
            if (baseCol.TypeCode == NativeTypes.Complex)
            {
                return ReadComplexFieldValue(_session, desc, raw.Value, out failure);
            }
            return AdoFieldValues.FromNative(raw.Value, desc, isClientCursor, out failure);
        }

        if (!ok)
        {
            if (sqlFail is { Number: 3021 })
            {
                failure = AdoObject.AdoFailure(AdoErrors.NoCurrentRecord, "ADODB.Field", AdoTypes.Field.Iid);
                return null;
            }
            if (sqlFail!.IsNotModelled)
            {
                failure = Failure.NotModelled(sqlFail.NotModelled!, sqlFail.Message);
                return null;
            }
            // r-q47-bigint-expr-edges/meta-dollar-str-dao-ado-accdb (#340), bi-select-conversions-dao-ado-accdb (#226/#292),
            // r-q49-dt2-draftprops/dt2-select-funcs-convert-dao-ado-accdb (#465/#478), r-q2-expr-sql/demand-ado-events-failing-row (ar0/ar1/ar4):
            // row-level expression errors on ad-hoc SELECT return VT_EMPTY on ADO Field.Value (DAO Field.Value fails).
            if (!_isSavedQuery && !desc.IsBaseTableColumn && sqlFail.Number is 3464 or 11 or 6 or 94 or 3071)
            {
                return OwnedVariant.Empty();
            }
            MappedProviderError? mapped = AdoSqlErrors.TryMap(sqlFail, _isSavedQuery, out Failure? unmodelled, isSelect: true);
            failure = mapped?.ComFailure ?? unmodelled;
            return null;
        }

        if (isClientCursor && desc.AdoType == 135)
        {
            return ReadClientDateTime2Value(in sqlVal, out failure);
        }
        if (TryFailServerDateTime2Read(ordinal, desc, in sqlVal, isClientCursor, out failure))
        {
            return null;
        }

        if (!desc.IsBaseTableColumn && !desc.IsComplexChildValue && (VarType)sqlVal.Vt == (VarType.Array | VarType.UI1))
        {
            failure = Failure.NotModelled(
                "NotModelled.AdoSqlBinaryNonBaseColumn",
                $"ADO SQL SELECT byte-array value for non-base-table column '{desc.Name}' is not recorded");
            return null;
        }

        return AdoFieldValues.FromSqlVariant(sqlVal, desc, isClientCursor, out failure);
    }

    public CallResult ReadCallResult(int ordinal, bool isClientCursor, out Failure? failure)
    {
        failure = null;
        AdoFieldDescriptor desc = _columns[ordinal];
        if (desc.MetadataRefusal is { } metaRefusal)
        {
            failure = metaRefusal;
            return default;
        }
        if (desc.IsBaseTableColumn
            && (desc.AdoType is 204 or 205
                || desc.BaseColumn?.TypeCode is NativeTypes.Guid or NativeTypes.Numeric or NativeTypes.Complex))
        {
            OwnedVariant? special = ReadValue(ordinal, isClientCursor, out failure);
            return special is null ? default : CallResult.Of(special);
        }

        _session.Sql.ClearLastLinkedError();
        bool ok = _cursor.Read(ordinal, out NativeVariant sqlVal, out SqlFailure? sqlFail);
        if (!ok)
        {
            if (_session.TryLinkedTargetRefusal(sqlFail!, out failure))
            {
                return default;
            }
            if (sqlFail is { Number: 3021 })
            {
                failure = AdoObject.AdoFailure(AdoErrors.NoCurrentRecord, "ADODB.Field", AdoTypes.Field.Iid);
                return default;
            }
            if (sqlFail!.IsNotModelled)
            {
                failure = Failure.NotModelled(sqlFail.NotModelled!, sqlFail.Message);
                return default;
            }
            if (!_isSavedQuery && !desc.IsBaseTableColumn && sqlFail.Number is 3464 or 11 or 6 or 94 or 3071)
            {
                return CallResult.OfScalar(VarType.Empty, 0);
            }
            MappedProviderError? mapped = AdoSqlErrors.TryMap(sqlFail, _isSavedQuery, out Failure? unmodelled, isSelect: true);
            failure = mapped?.ComFailure ?? unmodelled;
            return default;
        }
        if (isClientCursor && desc.AdoType == 135)
        {
            OwnedVariant? clientDt2 = ReadClientDateTime2Value(in sqlVal, out failure);
            return clientDt2 is null ? default : CallResult.Of(clientDt2);
        }
        if (TryFailServerDateTime2Read(ordinal, desc, in sqlVal, isClientCursor, out failure))
        {
            return default;
        }
        if (!desc.IsBaseTableColumn && !desc.IsComplexChildValue && (VarType)sqlVal.Vt == (VarType.Array | VarType.UI1))
        {
            failure = Failure.NotModelled(
                "NotModelled.AdoSqlBinaryNonBaseColumn",
                $"ADO SQL SELECT byte-array value for non-base-table column '{desc.Name}' is not recorded");
            return default;
        }
        return AdoFieldValues.CallResultFromSqlVariant(sqlVal, desc, isClientCursor, out failure);
    }

    /// <summary>
    /// Client Static (3, 3, 1) <c>DATETIME2</c> (<c>adDBTimeStamp = 135</c>) conversion matching ACE 16's
    /// <c>ACEOLEDB.DLL</c> + Microsoft Cursor Engine (<c>evidence/r-q77-lab-ready-gate/sql-replace-default-dt2-forms-and-guid-where</c>
    /// c92cc58be8.a1 #224-#255; <c>evidence/r-q87-ready-gate/dao-readback-corrupt-dt2-and-indexed-ado-dt2-accdb</c>
    /// 1f7121b281.a1 #194-#201): ACE populates <c>DBTIMESTAMP</c> with a 0-based month (<c>month - 1</c>) and places
    /// the 7-digit 100ns fractional field directly into <c>DBTIMESTAMP.fraction</c> nanoseconds (truncating to
    /// <c>frac7 / 1_000_000</c> ms). Valid resulting OLE dates return <c>VT_DATE</c>; invalid dates (e.g. Jan -> month 0,
    /// Dec 31 -> Nov 31, year &lt; 100) fail Cursor Engine <c>0x80040E21</c>; raw non-ASCII 42-byte payloads fail
    /// Cursor Engine <c>0x80004005</c> (<c>E_FAIL</c>).
    /// </summary>
    private static OwnedVariant? ReadClientDateTime2Value(in NativeVariant sqlVal, out Failure? failure)
    {
        failure = null;
        if ((VarType)sqlVal.Vt is VarType.Null or VarType.Empty)
        {
            return OwnedVariant.Null();
        }
        if ((VarType)sqlVal.Vt == (VarType.Array | VarType.UI1) && sqlVal.Pointer != 0)
        {
            (int Lower, int Count)[] shape = SafeArrays.Shape(sqlVal.Pointer);
            if (shape.Length == 1 && shape[0].Count == ExtendedDateTimeCodec.PayloadBytes)
            {
                ReadOnlySpan<byte> dt2Bytes = new(SafeArrays.ElementPointer(sqlVal.Pointer, shape[0].Lower), ExtendedDateTimeCodec.PayloadBytes);
                if (!ExtendedDateTimeCodec.TryDecode(dt2Bytes, out ExtendedDateTimeValue dt2))
                {
                    failure = AdoSqlErrors.CursorEngineProviderEFail().ComFailure;
                    return null;
                }
                dt2.ToComponents(out int year, out int month, out int day, out int hour, out int minute, out int second, out int frac7);
                int aceMonth = month - 1;
                if (year >= 100
                    && year <= 9999
                    && aceMonth >= 1
                    && aceMonth <= 12
                    && day >= 1
                    && day <= DateTime.DaysInMonth(year, aceMonth)
                    && dt2.Ticks100ns < ExtendedDateTimeValue.TicksPerDay)
                {
                    int ms = frac7 / 1_000_000;
                    double oaDate = new DateTime(year, aceMonth, day, hour, minute, second, ms).ToOADate();
                    return OwnedVariant.FromDate(oaDate);
                }
                failure = AdoSqlErrors.CursorEngineDateTime2ConversionFailure().ComFailure;
                return null;
            }
        }
        failure = AdoSqlErrors.CursorEngineDateTime2ConversionFailure().ComFailure;
        return null;
    }

    private bool TryFailServerDateTime2Read(
        int ordinal,
        AdoFieldDescriptor desc,
        in NativeVariant sqlVal,
        bool isClientCursor,
        out Failure? failure)
    {
        failure = null;
        if (desc.AdoType != 135)
        {
            return false;
        }
        // r-q49-dt2-draftprops/dt2-ado-addnew-edit-accdb #210[2..7].1[1].1: once a forward-only server rowset reads a
        // non-ASCII 42-byte DATETIME2 cell (written via ADO VT_DATE), that column fails 0x80040E39 (ACE 3049) on
        // that row and stays poisoned across subsequent rows (including NULL rows).
        if (!isClientCursor && _corruptDateTime2Columns is { } poisoned && poisoned.Contains(ordinal))
        {
            failure = AdoSqlErrors.DateTime2CorruptReadFailure().ComFailure;
            return true;
        }
        if ((VarType)sqlVal.Vt is VarType.Null or VarType.Empty)
        {
            return false;
        }
        if (!isClientCursor
            && (VarType)sqlVal.Vt == (VarType.Array | VarType.UI1)
            && sqlVal.Pointer != 0)
        {
            (int Lower, int Count)[] shape = SafeArrays.Shape(sqlVal.Pointer);
            if (shape.Length == 1 && shape[0].Count == ExtendedDateTimeCodec.PayloadBytes)
            {
                ReadOnlySpan<byte> dt2Bytes = new(SafeArrays.ElementPointer(sqlVal.Pointer, shape[0].Lower), ExtendedDateTimeCodec.PayloadBytes);
                if (!ExtendedDateTimeCodec.TryDecode(dt2Bytes, out _))
                {
                    if (!IsRecordedForwardOnlyCorruptDateTime2Context)
                    {
                        failure = Failure.NotModelled(
                            "NotModelled.AdoCorruptDateTime2Read",
                            $"ADO server cursor (route={_context.Route}, type={_context.CursorType}, lock={_context.LockType}) read of non-ASCII DATETIME2 column '{desc.Name}' is not recorded");
                        return true;
                    }
                    (_corruptDateTime2Columns ??= []).Add(ordinal);
                    failure = AdoSqlErrors.DateTime2CorruptReadFailure().ComFailure;
                    return true;
                }
            }
        }
        // r-q49-dt2-draftprops/dt2-ado-addnew-edit-accdb #210[0].1[1].1, dt2-params-ado-cmd-accdb, dt2-select-aggregates-dao-ado-accdb #98:
        // ACE OLE DB fails 0x80040E21 on IID_IRowset when reading any non-Null DATETIME2 value (base column or MIN/MAX aggregate).
        failure = AdoSqlErrors.DateTime2ReadFailure().ComFailure;
        return true;
    }

    internal static OwnedVariant? ReadComplexFieldValue(
        AdoOpenSession session,
        AdoFieldDescriptor desc,
        NativeValue rawValue,
        out Failure? failure)
    {
        failure = null;
        if (desc.MetadataRefusal is { } metaRefusal)
        {
            failure = metaRefusal;
            return null;
        }
        if (desc.ComplexInfo is not { } cxInfo)
        {
            failure = Failure.NotModelled(
                "NotModelled.AdoComplexFieldType",
                $"ADO Field.Value for complex column '{desc.Name}' (unidentified complex metadata) is not recorded");
            return null;
        }
        if (rawValue.Kind == NativeKind.Null)
        {
            return OwnedVariant.Null();
        }
        if (rawValue.Kind != NativeKind.Long)
        {
            failure = Failure.NotImplemented($"ADO complex FK value had unexpected kind {rawValue.Kind}");
            return null;
        }
        return ReadComplexDisplayValue(session, cxInfo, (int)rawValue.Integer, out failure);
    }

    internal static OwnedVariant? ReadComplexDisplayValue(
        AdoOpenSession session,
        ComplexColumnInfo cxInfo,
        int fkId,
        out Failure? failure)
    {
        failure = null;
        TableDefinition? flatTable = session.Sql.OpenComplexFlatTable(cxInfo.FlatTableId, out string? flatFail);
        if (flatTable is null)
        {
            failure = Failure.NotImplemented($"ADO complex flat table '{cxInfo.FlatTableName}' open failed: {flatFail}");
            return null;
        }
        ColumnDescriptor? fkCol = flatTable.Columns.FirstOrDefault(c => (c.ExtendedFlags & 0x08) != 0);
        if (fkCol is null)
        {
            failure = Failure.NotImplemented($"ADO complex flat table '{cxInfo.FlatTableName}' has no FK column");
            return null;
        }
        ColumnDescriptor? displayCol = cxInfo.DaoComplexType == 101
            ? flatTable.Columns.FirstOrDefault(c => string.Equals(c.Name, "FileName", StringComparison.OrdinalIgnoreCase))
            : flatTable.Columns.FirstOrDefault(ComplexColumnsCatalog.IsValueColumn);
        if (displayCol is null)
        {
            failure = Failure.NotModelled(
                "NotModelled.AdoComplexFieldType",
                $"ADO complex flat table '{cxInfo.FlatTableName}' display column for DAO type {cxInfo.DaoComplexType} is not recorded");
            return null;
        }
        RowReader? flatReader = session.Sql.OpenRows(flatTable, out string? readerFail);
        if (flatReader is null)
        {
            failure = Failure.NotImplemented($"ADO complex flat table '{cxInfo.FlatTableName}' read failed: {readerFail}");
            return null;
        }
        var values = new List<string>();
        using (flatReader)
        {
            for (RowId? cr = flatReader.Scan.Next(null); cr is { } childRow; cr = flatReader.Scan.Next(childRow))
            {
                flatReader.Position(childRow);
                FieldResult fkRead = flatReader.Read(fkCol);
                if (!fkRead.Succeeded || fkRead.Value.Kind != NativeKind.Long || (int)fkRead.Value.Integer != fkId)
                {
                    continue;
                }
                FieldResult valRead = flatReader.Read(displayCol);
                if (!valRead.Succeeded)
                {
                    failure = Failure.NotImplemented($"ADO complex child read failed: {valRead.Failure} {valRead.Detail}");
                    return null;
                }
                if (valRead.Value.Kind == NativeKind.Null)
                {
                    continue;
                }
                if (valRead.Value.Kind != NativeKind.Text)
                {
                    failure = Failure.NotModelled(
                        "NotModelled.AdoComplexFieldType",
                        $"ADO complex child display value kind {valRead.Value.Kind} is not recorded");
                    return null;
                }
                values.Add(valRead.Value.Text ?? "");
            }
            if (flatReader.Scan.LastFailure is { } scanFail)
            {
                failure = Failure.NotImplemented($"ADO complex flat table '{cxInfo.FlatTableName}' scan failed: {scanFail.Predicate}");
                return null;
            }
        }
        // evidence/r-cplx-rebuild/read-cx-ado a1/a2/a5 (f6ba571307.a1):
        // Through ADO, bare complex columns surface semicolon-joined text in storage scan order, or VT_NULL when empty.
        return values.Count == 0
            ? OwnedVariant.Null()
            : OwnedVariant.FromText(string.Join(";", values));
    }

    private bool IsRecordedBinaryOrOleRead(int adoType, out Failure? refusal)
    {
        refusal = null;
        // evidence/r-q121-ado-field-props-and-binary-getrows/binary-getrows-alltypes-accdb (28879229d7.a1),
        // binary-getrows-alltypes-mdb (903d4e2167.a1), binary-getrows-items-routes-accdb (4f957f0be1.a1),
        // binary-getrows-items-routes-mdb (bfacb77f51.a1):
        // Binary (204) and OLE (205) reads are uniform across ACCDB and Jet 4 MDB on SQL Recordset.Open
        // server (2,0,1), (2,1,1), (2,1,3), (2,3,1) and client (3,3,1), (3,3,4), and Connection.Execute
        // (2,0,1) and (3,3,1). Unrecorded routes (Open(Command), Command.Execute, SavedQuery) and cursors stay refused.
        bool recorded = (_context.Route, _context.CursorLocation, _context.CursorType, _context.LockType, adoType) switch
        {
            (AdoSelectRoute.RecordsetOpenSql, 2, 0, 1, 204 or 205) => true,
            (AdoSelectRoute.RecordsetOpenSql, 2, 1, 1, 204 or 205) => true,
            (AdoSelectRoute.RecordsetOpenSql, 2, 1, 3, 204 or 205) => true,
            (AdoSelectRoute.RecordsetOpenSql, 2, 3, 1, 204 or 205) => true,
            (AdoSelectRoute.RecordsetOpenSql, 3, 3, 1, 204 or 205) => true,
            (AdoSelectRoute.RecordsetOpenSql, 3, 3, 4, 204 or 205) => true,
            (AdoSelectRoute.ConnectionExecuteSql, 2, 0, 1, 204 or 205) => true,
            (AdoSelectRoute.ConnectionExecuteSql, 3, 3, 1, 204 or 205) => true,
            _ => false,
        };
        if (recorded)
        {
            return true;
        }
        refusal = Failure.NotModelled(
            _context.Route is AdoSelectRoute.RecordsetOpenSql or AdoSelectRoute.ConnectionExecuteSql
                ? "NotModelled.AdoSqlBinaryCursor"
                : "NotModelled.AdoSqlBinaryRoute",
            $"ADO SQL SELECT read of field type {adoType} on {(_context.IsMdb ? "MDB" : "ACCDB")} ({_context.Route}, loc={_context.CursorLocation}, type={_context.CursorType}, lock={_context.LockType}) is not recorded");
        return false;
    }

    private Failure? RecordAndMapFetchFailure(SqlFailure fetch)
    {
        MappedProviderError? mapped = null;
        Failure? unmodelled = null;
        if (_session.TryLinkedTargetRefusal(fetch, out unmodelled))
        {
            // Keep mapped null so unmodelled refusal surfaces instead of 3078.
        }
        else if (fetch.Number == 11 && !_isSavedQuery)
        {
            if (_context.CursorLocation == 2)
            {
                mapped = AdoSqlErrors.DivisionByZeroOnRowset();
            }
            else
            {
                unmodelled = Failure.NotModelled(
                    "NotModelled.AdoClientCursorFetchDivZero",
                    "Division by zero during client-cursor SQL SELECT materialization has no retained ACE record");
            }
        }
        else
        {
            mapped = AdoSqlErrors.TryMap(fetch, _isSavedQuery, out unmodelled, isSelect: true);
        }
        IsLastSeekSticky = _stickyAtOpen
            || fetch.IsNotModelled
            || (ReferenceEquals(_lastFetchFailure, fetch) && _lastFetchRecordCount == _cursor.RecordCount);
        _lastFetchFailure = fetch;
        _lastFetchRecordCount = _cursor.RecordCount;
        LastSeekProviderError = mapped;
        return mapped?.ComFailure ?? unmodelled;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <see cref="SelectCursor.ReadBatch"/> can bulk-read all columns in ordinal
    /// order for a server-side <c>GetRows</c> call with exact ADO coercion parity (Perf-4, W-09, W-14).
    /// Excludes client cursors, column subsets/reorders, fixed NCHAR (130), DATETIME2 (135), non-base expressions
    /// (whose row-level SQL errors coerce to <c>VT_EMPTY</c>), and base GUID/Numeric/Complex columns that read
    /// directly from <see cref="IRecordCursor"/>.
    /// </summary>
    internal bool CanUseReadBatchFastPath(bool isClientCursor, int[] colOrdinals)
    {
        if (isClientCursor || colOrdinals.Length == 0 || colOrdinals.Length != _columns.Length)
        {
            return false;
        }
        for (int c = 0; c < colOrdinals.Length; c++)
        {
            if (colOrdinals[c] != c)
            {
                return false;
            }
            AdoFieldDescriptor desc = _columns[c];
            if (desc.MetadataRefusal is not null
                || !desc.IsBaseTableColumn
                || desc.AdoType is 130 or 135
                || desc.BaseColumn is { TypeCode: NativeTypes.Guid or NativeTypes.Numeric or NativeTypes.Complex })
            {
                return false;
            }
            if (desc.AdoType is 204 or 205 && !IsRecordedBinaryOrOleRead(desc.AdoType, out _))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Bulk-reads up to <paramref name="maxRows"/> rows starting at <paramref name="startIndex"/> into
    /// <paramref name="destination"/> (row-major <c>(row * Columns.Length) + col</c>) via
    /// <see cref="SelectCursor.ReadBatch"/> and applies exact server-cursor ADO wire normalizations in-place.
    /// Guarantees zero leaked <c>BSTR</c>/<c>SAFEARRAY</c> payloads on every failure or exception path.
    /// </summary>
    internal bool TryReadBatchFrom(
        int startIndex,
        int maxRows,
        Span<NativeVariant> destination,
        bool stopAtLimit,
        out int rowsRead,
        out bool postLimitSeekFailed,
        out MappedProviderError? seekProviderError,
        out Failure? failure)
    {
        rowsRead = 0;
        postLimitSeekFailed = false;
        seekProviderError = null;
        failure = null;

        if (!TrySeek(startIndex, out Failure? seekFail))
        {
            seekProviderError = LastSeekProviderError;
            failure = seekFail;
            return false;
        }

        int colCount = _columns.Length;
        _session.Sql.ClearLastLinkedError();
        bool ok;
        int batchRead;
        SqlFailure? batchFail;
        try
        {
            ok = _cursor.ReadBatch(maxRows, destination, out batchRead, out batchFail);
        }
        catch
        {
            // Gate 4 M-3: SelectCursor.ReadBatch clears only a failing partial row on throw; clear every slot
            // up to maxRows * colCount (unwritten slots are VT_EMPTY) so zero owned variants ever leak.
            ClearVariants(destination, maxRows * colCount);
            throw;
        }
        int writtenCells = batchRead * colCount;

        if (!ok && stopAtLimit && batchRead == maxRows && _cursor.FetchFailure is { } postLimitFetch && ReferenceEquals(batchFail, postLimitFetch))
        {
            // Gate 4 M-2: all requested limit rows succeeded and only the post-limit MoveNext hit a WHERE FetchFailure
            // (which already consumed any one-shot IPendingWhereSource failure). Record the failure state and signal
            // AdvancePositionAfterBulk not to re-probe TrySeekView(startIndex + maxRows).
            ok = true;
            batchFail = null;
            _cursorIndex = -1;
            _ = RecordAndMapFetchFailure(postLimitFetch);
            postLimitSeekFailed = true;
        }
        else if (!ok)
        {
            ClearVariants(destination, writtenCells);
            if (_cursor.FetchFailure is { } fetch && ReferenceEquals(batchFail, fetch))
            {
                _cursorIndex = -1;
                failure = RecordAndMapFetchFailure(fetch);
                seekProviderError = LastSeekProviderError;
            }
            else
            {
                _cursorIndex = _cursor.Eof ? -1 : startIndex + batchRead;
                if (_session.TryLinkedTargetRefusal(batchFail!, out failure))
                {
                    return false;
                }
                if (batchFail is { Number: 3021 })
                {
                    failure = AdoObject.AdoFailure(AdoErrors.NoCurrentRecord, "ADODB.Field", AdoTypes.Field.Iid);
                }
                else if (batchFail!.IsNotModelled)
                {
                    failure = Failure.NotModelled(batchFail.NotModelled!, batchFail.Message);
                }
                else
                {
                    MappedProviderError? mapped = AdoSqlErrors.TryMap(batchFail, _isSavedQuery, out Failure? unmodelled, isSelect: true);
                    failure = mapped?.ComFailure ?? unmodelled;
                }
            }
            return false;
        }
        else
        {
            int nextIndex = startIndex + batchRead;
            if (_cursor.Eof)
            {
                if (_knownCount < 0)
                {
                    _knownCount = nextIndex;
                }
                _cursorIndex = -1;
            }
            else
            {
                _cursorIndex = nextIndex;
            }
        }

        try
        {
            if (!NormalizeBatchCellsForAdo(destination, batchRead, out failure))
            {
                ClearVariants(destination, writtenCells);
                return false;
            }
        }
        catch
        {
            ClearVariants(destination, writtenCells);
            throw;
        }

        rowsRead = batchRead;
        return true;
    }

    private bool NormalizeBatchCellsForAdo(Span<NativeVariant> destination, int rowCount, out Failure? refusal)
    {
        refusal = null;
        int colCount = _columns.Length;
        for (int r = 0; r < rowCount; r++)
        {
            int rowBase = r * colCount;
            for (int c = 0; c < colCount; c++)
            {
                ref NativeVariant cell = ref destination[rowBase + c];
                AdoFieldDescriptor desc = _columns[c];
                switch ((VarType)cell.Vt)
                {
                    case VarType.Empty:
                    case VarType.Null:
                    case VarType.Currency:
                    case VarType.R8:
                    case VarType.Date:
                    case VarType.Decimal:
                        break;
                    case VarType.I2:
                        cell = new NativeVariant { Vt = (ushort)VarType.I2, Int64 = (ushort)(short)cell.Int64 };
                        break;
                    case VarType.I4:
                        cell = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)(int)cell.Int64 };
                        break;
                    case VarType.R4:
                        cell = new NativeVariant { Vt = (ushort)VarType.R4, Int64 = (uint)(int)cell.Int64 };
                        break;
                    case VarType.Bool:
                        {
                            bool b = (short)cell.Int64 != 0;
                            cell = desc.AdoType == 2
                                ? new NativeVariant { Vt = (ushort)VarType.I2, Int64 = b ? (ushort)0xFFFF : 0 }
                                : new NativeVariant { Vt = (ushort)VarType.Bool, Int64 = b ? 0xFFFF : 0 };
                            break;
                        }
                    case VarType.UI1:
                        // Server cursor widens Byte (VT_UI1) to VT_I2 (r-ado-1b/fields-meta-mdb).
                        cell = new NativeVariant { Vt = (ushort)VarType.I2, Int64 = (byte)cell.Int64 };
                        break;
                    case VarType.I8:
                        if (desc.AdoType != 20)
                        {
                            refusal = Failure.NotModelled(
                                "NotModelled.AdoSqlInt64FieldType",
                                $"ADO Field.Value of SQL VT_I8 for ADO field type {desc.AdoType} ('{desc.Name}') is not recorded");
                            return false;
                        }
                        {
                            long v64 = cell.Int64;
                            bool negative = v64 < 0;
                            ulong mag = negative ? unchecked((ulong)(-(v64 + 1)) + 1UL) : (ulong)v64;
                            using OwnedVariant dec = OwnedVariant.FromDecimal(new DecimalValue(0, negative, 0, mag));
                            NativeVariant rawDec = default;
                            dec.TransferTo(&rawDec);
                            cell = rawDec;
                            break;
                        }
                    case VarType.Bstr:
                        if (cell.Pointer == 0)
                        {
                            cell.Pointer = Bstrs.FromUnits(0, 0, static (_, _) => { });
                        }
                        break;
                    case VarType.Array | VarType.UI1:
                        if (desc.AdoType is not (204 or 205))
                        {
                            refusal = Failure.NotModelled(
                                "NotModelled.AdoSqlBinaryFieldType",
                                $"ADO Field.Value of SQL VT_ARRAY|VT_UI1 for ADO field type {desc.AdoType} ('{desc.Name}') is not recorded");
                            return false;
                        }
                        if (cell.Pointer == 0)
                        {
                            refusal = Failure.NotModelled(
                                "NotModelled.AdoSqlBinaryNullArray",
                                $"ADO Field.Value of null SQL VT_ARRAY|VT_UI1 SAFEARRAY for '{desc.Name}' is not recorded");
                            return false;
                        }
                        {
                            (int Lower, int Count)[] shape = SafeArrays.Shape(cell.Pointer);
                            if (shape.Length != 1 || shape[0].Lower != 0 || shape[0].Count <= 0)
                            {
                                refusal = Failure.NotModelled(
                                    "NotModelled.AdoSqlBinaryArrayShape",
                                    $"ADO Field.Value of SQL VT_ARRAY|VT_UI1 with shape dims={shape.Length}, lower={(shape.Length > 0 ? shape[0].Lower : 0)}, count={(shape.Length > 0 ? shape[0].Count : 0)} for '{desc.Name}' is not recorded");
                                return false;
                            }
                            break;
                        }
                    default:
                        refusal = Failure.NotImplemented($"ADO Field.Value of SQL VarType {(VarType)cell.Vt}");
                        return false;
                }
            }
        }
        return true;
    }

    private static void ClearVariants(Span<NativeVariant> span, int count)
    {
        for (int i = 0; i < count; i++)
        {
            NativeVariant v = span[i];
            span[i] = default;
            if (v.Vt != 0)
            {
                OleAut.VariantClear(&v);
            }
        }
    }

    public void Dispose()
    {
        _cursor.Dispose();
        _tempStore?.Dispose();
        _plan.Dispose();
    }

    private bool IsRecordedForwardOnlyCorruptDateTime2Context =>
        !_context.IsMdb
        && _context.CursorType == 0
        && _context.LockType == 1
        && _context.Route is AdoSelectRoute.ConnectionExecuteSql or AdoSelectRoute.RecordsetOpenSql;

    internal bool TryReadDateTime2ActualSize(int ordinal, out int actualSize, out Failure? failure)
    {
        actualSize = 0;
        failure = null;
        if (_corruptDateTime2Columns is { } poisoned && poisoned.Contains(ordinal))
        {
            failure = Failure.NotModelled(
                "NotModelled.AdoCorruptDateTime2ActualSize",
                $"Field.ActualSize on poisoned non-ASCII DATETIME2 column '{_columns[ordinal].Name}' is not recorded");
            return false;
        }
        _session.Sql.ClearLastLinkedError();
        if (!_cursor.Read(ordinal, out NativeVariant sqlVal, out _))
        {
            return false;
        }
        if ((VarType)sqlVal.Vt is VarType.Null or VarType.Empty)
        {
            actualSize = 0;
            return true;
        }
        if ((VarType)sqlVal.Vt == (VarType.Array | VarType.UI1) && sqlVal.Pointer != 0)
        {
            (int Lower, int Count)[] shape = SafeArrays.Shape(sqlVal.Pointer);
            if (shape.Length == 1 && shape[0].Count == ExtendedDateTimeCodec.PayloadBytes)
            {
                ReadOnlySpan<byte> dt2Bytes = new(SafeArrays.ElementPointer(sqlVal.Pointer, shape[0].Lower), ExtendedDateTimeCodec.PayloadBytes);
                if (!ExtendedDateTimeCodec.TryDecode(dt2Bytes, out _))
                {
                    if (IsRecordedForwardOnlyCorruptDateTime2Context)
                    {
                        // evidence/r-q87-ready-gate/dao-readback-corrupt-dt2-and-indexed-ado-dt2-accdb (1f7121b281.a1 #103):
                        // Forward-only server cursor Field.ActualSize returns 42 on an unpoisoned non-ASCII 42-byte DATETIME2 cell.
                        actualSize = ExtendedDateTimeCodec.PayloadBytes;
                        return true;
                    }
                    failure = Failure.NotModelled(
                        "NotModelled.AdoCorruptDateTime2ActualSize",
                        $"Field.ActualSize on non-ASCII DATETIME2 column '{_columns[ordinal].Name}' is not recorded");
                    return false;
                }
            }
        }
        actualSize = ExtendedDateTimeCodec.PayloadBytes;
        return true;
    }
}
