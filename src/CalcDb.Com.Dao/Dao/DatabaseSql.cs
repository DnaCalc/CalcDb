using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Com.Declarations;
using CalcDb.Expressions;
using CalcDb.Expressions.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Sql;
using CalcDb.Sql.Planning;
using CalcDb.Sql.Spill;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Com.Dao;

/// <summary>A recordset its Database closes when it closes (R-ACT-1 ACT-RETAIN: held children then fail 3420).</summary>
internal interface IDatabaseRecordset
{
    void CloseCursor();

    /// <summary>The Workspace rolled back <paramref name="level"/> (the outermost one when <paramref name="outermost"/>): qualified.md R-TXN-1 TXN-CLOSE.</summary>
    void RolledBack(Isam.Transactions.ExplicitFrame level, bool outermost);

    /// <summary>
    /// The Workspace committed <paramref name="level"/> (the outermost one when <paramref name="outermost"/>);
    /// <paramref name="hadOverlay"/> is true when this Database had an active overlay of its file before the commit.
    /// </summary>
    void Committed(Isam.Transactions.ExplicitFrame level, bool outermost, bool hadOverlay) { }

    /// <summary>How this recordset holds local table <paramref name="table"/> against a DDL statement of its Database (<see cref="TableHold"/>).</summary>
    TableHold Holds(string table);

    /// <summary>Whether this open recordset holds a linked table backed by <paramref name="targetSession"/> and <paramref name="sourceTableName"/>.</summary>
    bool HoldsLinkedTarget(ComDatabaseSession targetSession, string sourceTableName) => false;

    /// <summary>Whether this open recordset holds <c>dbDenyWrite</c> on local table <paramref name="table"/>.</summary>
    bool DeniesWrite(string table) => false;

    /// <summary>Whether this open recordset holds <c>dbDenyRead</c> on local table <paramref name="table"/>.</summary>
    bool DeniesRead(string table) => false;

    /// <summary>The recordset's DAO <c>Name</c> (table name or saved query name; empty when unnamed).</summary>
    string RecordsetName => "";
}

/// <summary>
/// How an open recordset holds a table against DDL on it. A table-type or dynaset recordset over the table, and a SELECT
/// dynaset or snapshot reading it, locks it: DROP TABLE, DROP INDEX and ALTER TABLE then fail 3211
/// (r-def-cat-txn/cat-drop-table-held-recordset: a SELECT dynaset; r-def-cursor-dao/err-drop-missing-index-column: a
/// SELECT snapshot, before the missing index or column is reported; qualified.md R-STRING-1 STR-SCHEMA: a dynaset; R-TXN-1
/// TXN-DDL: DROP under an open recordset). Whether a snapshot opened on the table itself or a forward-only recordset locks
/// it is not recorded (ADO's client cursor does not lock), so DDL beside one is refused by name, each with its own name.
/// </summary>
internal enum TableHold : byte
{
    None,
    Locked,

    /// <summary>A snapshot opened on the table itself (OpenRecordset of the table name, type 4): not recorded.</summary>
    TableSnapshot,

    /// <summary>A forward-only recordset, of the table or of a SELECT: not recorded.</summary>
    ForwardOnly,
}

/// <summary>
/// The open DAO Database as the SQL layer sees it (II-11 §1: SQL is a client of native storage; W-06/parser-binder-scan):
/// delegates to the shared <see cref="ComSqlDatabase"/> implementation over <see cref="DatabaseObject"/>.
/// </summary>
internal sealed class DatabaseSql(DatabaseObject database) : ComSqlDatabase(new Host(database)), ISqlDatabase
{
    public ExpressionHostContext? HostContext => database.EffectiveHostContext;

    /// <summary>
    /// Session-scoped <see cref="PreparedPlanCache"/> exposed ONLY at transaction depth 0 on local-only databases
    /// (Master Plan <c>Perf-7</c>, W-14 Phase 4). Uncommitted transaction DDL/writes and external linked tables never
    /// populate or read the committed plan cache.
    /// </summary>
    public override PreparedPlanCache? PlanCache =>
        database.Workspace.Transactions.Depth == 0 && !HasAnyLinkedTables
            ? database.Session.PlanCache
            : null;

    /// <summary>Monotonic catalog schema generation paired with <see cref="PlanCache"/>.</summary>
    public override long SchemaGeneration =>
        database.Workspace.Transactions.Depth == 0 && !HasAnyLinkedTables
            ? database.Session.PlanCache.CurrentSchemaGeneration
            : 0;
    private sealed class Host(DatabaseObject database) : ISqlSessionHost
    {
        public CatalogSnapshot Catalog => database.Catalog;

        public FormatDescriptor Format => database.Format;

        public TextSortOrder? SortOrder => database.Header.SortOrder;

        public PageCache Cache => database.Cache;

        public ulong PageCount => PageAllocator.ExtentOf(database.Cache, database.PageCount, database.Workspace.Transactions.OverlayOf(database.Cache));

        public bool ReadOnly => database.ReadOnly;

        public TransactionCoordinator Transactions => database.Workspace.Transactions;

        public QueryCatalog? Queries => database.Queries;

        public ExpressionContext CreateExpressionContext(ExpressionUse use) => database.CreateExpressionContext(use);

        public TableDefinition? Definition(CatalogEntry entry, out string? failure) => database.Definition(entry, out failure);

        public TableEditContext? EditContext(CatalogEntry entry, out string? failure) => database.EditContext(entry, out failure);

        public SchemaWriter? OpenSchemaWriter(out string? failure) => database.OpenSchemaWriter(out failure);

        public void SqlSchemaPublished(ulong extentPages) => database.SqlSchemaPublished(extentPages);

        public IReadOnlyList<Relationship>? Relationships(out string? failure) => database.Relationships(out failure);

        /// <summary>An open recordset of this Database (or a peer sharing its session) locks the table (<see cref="TableHold.Locked"/>; ACE's 3211).</summary>
        public bool IsTableInUse(string tableName) => database.SharedHold(tableName) == TableHold.Locked;

        public string? HostDatabasePath => database.Name;

        public ComDatabaseSession? AcquireLinkedSession(string databasePath, out LinkedTargetError error, out string? failure, out string fullPath, string? connect = null, bool exclusive = false)
        {
            ComDatabaseSession? session = database.AcquireLinkedSession(
                databasePath,
                out error,
                out failure,
                out fullPath,
                out bool invalidPassword,
                password: DatabaseObject.ExtractPasswordFromConnect(connect),
                allowUnambiguousStoredFallback: true,
                exclusive: exclusive);
            if (session is null)
            {
                if (invalidPassword)
                {
                    error = LinkedTargetError.InvalidPassword;
                }
                else if (error == LinkedTargetError.ReadFailure && failure is not null && failure.Contains("(Win32 32)", StringComparison.Ordinal))
                {
                    error = LinkedTargetError.LockedExclusively;
                }
            }
            return session;
        }
    }
}

internal sealed record PreboundSelectMetadata(
    bool HasOrderBy,
    bool HasGroupBy,
    bool HasWhere,
    bool SingleTableRowSelect,
    JoinKeys? JoinKeys,
    string? PkAscOrderColumn,
    bool HasFixedCrosstabPivotIn,
    bool IsRecordedMdbR109Dynaset,
    bool IsRecordedMdbR109Snapshot,
    bool IsRecordedMdbR109ForwardOnly,
    string[] LocalSourceTableNames,
    bool HasCalculatedSourceColumns,
    ColumnDescriptor[]? SimpleBaseColumns,
    int FastScalarStandCol,
    DerivedSourceSpec? SimpleDerivedSpec,
    DerivedSourceSpec? SimpleDerivedSpecWithPkAsc,
    DerivedSourceSpec? SubqueryDerivedSpec)
{
    private CollectionNames? _cachedFieldNames;

    public CollectionNames GetOrCreateFieldNames(IReadOnlyList<ResultColumn> columns)
    {
        if (_cachedFieldNames is { } existing)
        {
            return existing;
        }
        var names = new string[columns.Count];
        for (int i = 0; i < columns.Count; i++)
        {
            names[i] = columns[i].Name;
        }
        return _cachedFieldNames = new CollectionNames(names);
    }
}

/// <summary>
/// A SELECT through DAO (W-06/parser-binder-scan): OpenRecordset of SELECT text, of a saved select query, or of a
/// QueryDef, and Execute of a select, which ACE refuses with 3065. Failures of the open, binding included, are ACE's
/// errors from DAO.Database with EXCEPINFO alone, for a QueryDef's OpenRecordset too (r-q3-sql/constant-phase,
/// r-q-expr-sql/demand-saved-querydefs).
/// </summary>
internal static unsafe class SelectRoute
{
    /// <summary>3065 (r-err-1b/sql-execute-select: Database.Execute; r-cat-1b/qd-execute-on-row-returning: QueryDef.Execute).</summary>
    public const string CannotExecuteSelect = "Cannot execute a select query.";

    /// <summary>
    /// Open <paramref name="sql"/> as a recordset of <paramref name="type"/> (omitted: a dynaset, as DAO opens a query).
    /// Table-type and Options other than none are not modelled for a query (the option matrix was asked on tables).
    /// <paramref name="values"/> are a QueryDef's parameter values, one per parameter of the statement in its order, null
    /// where none was assigned (SelectCursor.Open fails 3061 then); the cursor keeps copies.
    /// </summary>
    public static CallResult Open(DatabaseObject database, string sql, int? type, int options, IReadOnlyList<NativeVariant?>? values = null, string? name = null, bool pessimistic = true, CatalogEntry? queryEntry = null, bool fromTempQueryDef = false, bool allowRecordedDaoBigIntParameters = false)
    {
        if (database.PendingDeferredTableDefRefusal("NotModelled.OpenRecordsetWithPendingDeferredTableDef", "OpenRecordset") is { } deferredRefusal)
        {
            return deferredRefusal;
        }
        int recordsetType = type ?? 2;
        if (recordsetType is not (2 or 4 or 8))
        {
            return CallResult.Fail(Failure.NotImplemented($"OpenRecordset of a query as type {recordsetType}"));
        }
        // r-cat-1b/qd-passthrough-option-adhoc #4: dbSQLPassThrough (64) on a snapshot SELECT is admitted in ACE.
        if (!(recordsetType == 4 && options == 64))
        {
            switch (RecordsetOptions.Admit(recordsetType, options))
            {
                case OptionAdmission.InvalidArgument:
                    return database.Fail(3001, DaoErrors.InvalidArgument);
                case OptionAdmission.NotModelled:
                    return CallResult.Fail(Failure.NotImplemented($"OpenRecordset of a query type {recordsetType} with Options {options} (RecordsetOptions)"));
            }
        }
        if (IdentitySqlParser.TryParse(sql, out string identityColumn, out bool hasAlias, out string? fromTable))
        {
            if (recordsetType != 4)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.IdentityRecordsetType",
                    $"OpenRecordset of SELECT @@IDENTITY with Type={recordsetType} is not recorded (only snapshot 4 is recorded)"));
            }
            if (fromTable is not null && database.ValidateIdentityFromTable(fromTable) is { } fromRefusal)
            {
                return fromRefusal;
            }
            if (!database.TryResolveLastIdentity(out int lastIdentity, out Failure? identityRefusal))
            {
                return CallResult.Fail(identityRefusal!);
            }
            return database.Adopt(new IdentityRecordsetObject(database, identityColumn, hasAlias, lastIdentity));
        }
        SelectSyntax? syntax = SqlParser.Parse(sql, out SqlFailure? failure);
        if (syntax is null)
        {
            if (name is null && queryEntry is null && !fromTempQueryDef
                && recordsetType is 4 or 2 && options == 0
                && (database.Profile.IsAce || database.Profile.Format == FileFormat.Jet4)
                && !database.ReadOnly
                && ((failure!.IsNotModelled && failure.NotModelled == "NotModelled.ExternalSource") || failure.Number == 3131)
                && ExternalInClauseRoute.TryOpen(database, sql, recordsetType) is { } externalResult)
            {
                return externalResult;
            }
            return Published(database, failure!);
        }
        database.RefreshAllConflictInvalidatedPages();
        bool tableDefRefreshed = false;
        if (PrepareLocalSourcesForSelectOpen(database, syntax, ref tableDefRefreshed, out ulong probedTableDefPage) is { } preOpenFailure)
        {
            syntax.Dispose();
            return preOpenFailure;
        }
        database.Sql.ClearLastLinkedError();
        BoundSelect? plan = BoundSelect.Bind(syntax, database.Sql, out failure, hostContext: database.EffectiveHostContext);
        if (plan is null)
        {
            return TryLinkedTargetFailure(database, failure!) ?? Published(database, failure!);
        }
        PreboundSelectMetadata metadata = BuildMetadata(database, syntax, plan, sql, CollectLocalSourceTableNames(syntax));
        return OpenBoundPlanCore(
            database,
            plan,
            metadata,
            planRef: null,
            ownsPlan: true,
            sql,
            recordsetType,
            options,
            values,
            name,
            pessimistic,
            queryEntry,
            fromTempQueryDef,
            allowRecordedDaoBigIntParameters,
            alreadyProbedTableDefPage: probedTableDefPage);
    }

    /// <summary>
    /// Parses, binds, and extracts reusable <see cref="PreboundSelectMetadata"/> once for a <see cref="QueryDefObject"/>
    /// so repeated <c>QueryDef.OpenRecordset()</c> calls skip SQL rendering, parsing, binding, and AST extraction
    /// (Master Plan <c>Perf-7</c>).
    /// </summary>
    public static BoundSelect? PreparePrebound(
        DatabaseObject database,
        string sql,
        out PreboundSelectMetadata? metadata,
        out SqlFailure? failure)
    {
        metadata = null;
        SelectSyntax? syntax = SqlParser.Parse(sql, out failure);
        if (syntax is null)
        {
            return null;
        }
        string[] localTables = CollectLocalSourceTableNames(syntax);
        BoundSelect? plan = BoundSelect.Bind(syntax, database.Sql, out failure, hostContext: database.EffectiveHostContext);
        if (plan is null)
        {
            return null;
        }
        metadata = BuildMetadata(database, syntax, plan, sql, localTables);
        return plan;
    }

    /// <summary>
    /// Opens an already-bound <see cref="BoundSelect"/> owned by a <see cref="QueryDefObject"/> directly against
    /// <see cref="PreparedPlanCache"/> (<c>CompiledQueryTemplate</c>) without re-rendering SQL, re-parsing, or
    /// re-binding (Master Plan <c>Perf-7</c>). Returns <see langword="false"/> ONLY when an external cross-process
    /// TableDef refresh invalidated the pre-bound plan so the caller should reset its cached plan and re-open cleanly.
    /// </summary>
    public static bool TryOpenPrebound(
        DatabaseObject database,
        BoundSelect plan,
        PreboundSelectMetadata metadata,
        SelectRecordsetObject.PlanRef planRef,
        int? type,
        int options,
        out CallResult result,
        IReadOnlyList<NativeVariant?>? values = null,
        string? name = null,
        bool pessimistic = true,
        CatalogEntry? queryEntry = null,
        bool fromTempQueryDef = false,
        bool allowRecordedDaoBigIntParameters = false)
    {
        if (database.PendingDeferredTableDefRefusal("NotModelled.OpenRecordsetWithPendingDeferredTableDef", "OpenRecordset") is { } deferredRefusal)
        {
            result = deferredRefusal;
            return true;
        }
        int recordsetType = type ?? 2;
        if (recordsetType is not (2 or 4 or 8))
        {
            result = CallResult.Fail(Failure.NotImplemented($"OpenRecordset of a query as type {recordsetType}"));
            return true;
        }
        if (!(recordsetType == 4 && options == 64))
        {
            switch (RecordsetOptions.Admit(recordsetType, options))
            {
                case OptionAdmission.InvalidArgument:
                    result = database.Fail(3001, DaoErrors.InvalidArgument);
                    return true;
                case OptionAdmission.NotModelled:
                    result = CallResult.Fail(Failure.NotImplemented($"OpenRecordset of a query type {recordsetType} with Options {options} (RecordsetOptions)"));
                    return true;
            }
        }
        database.RefreshAllConflictInvalidatedPages();
        bool tableDefRefreshed = false;
        if (PrepareLocalSourceNamesForSelectOpen(database, metadata.LocalSourceTableNames, ref tableDefRefreshed, out ulong probedTableDefPage) is { } preOpenFailure)
        {
            result = preOpenFailure;
            return true;
        }
        if (tableDefRefreshed)
        {
            result = default;
            return false;
        }
        result = OpenBoundPlanCore(
            database,
            plan,
            metadata,
            planRef,
            ownsPlan: false,
            plan.Source,
            recordsetType,
            options,
            values,
            name,
            pessimistic,
            queryEntry,
            fromTempQueryDef,
            allowRecordedDaoBigIntParameters,
            alreadyProbedTableDefPage: probedTableDefPage);
        return true;
    }

    private static PreboundSelectMetadata BuildMetadata(
        DatabaseObject database,
        SelectSyntax syntax,
        BoundSelect plan,
        string sql,
        string[] localSourceTableNames)
    {
        bool hasOrderBy = syntax.OrderBy.Count > 0;
        bool hasGroupBy = syntax.GroupBy.Count > 0;
        bool hasWhere = syntax.Where is not null;
        bool singleTableRowSelect = IsSingleTableRowSelect(plan);
        JoinKeys? joinKeys = ExtractJoinKeys(syntax, plan);
        string? pkAscOrderCol = singleTableRowSelect && !hasWhere && hasOrderBy
            ? TryMatchSingleColumnAscPrimaryKey(database, plan, syntax.OrderBy, sql)
            : null;
        bool hasFixedCrosstabPivotIn = plan.IsCrosstab && HasFixedCrosstabPivotIn(sql);
        bool isJet4 = database.Profile.Format == FileFormat.Jet4;
        bool hasCalculatedSourceColumns = HasAnyCalculatedSourceColumn(database, plan);
        ColumnDescriptor[]? simpleBaseColumns = singleTableRowSelect
            ? TryExtractSimpleBaseColumns(plan.Columns, database.Format.Payload)
            : null;
        int fastScalarStandCol = SelectRecordsetObject.FindZeroAllocStandColumn(plan.Columns);
        DerivedSourceSpec? simpleDerivedSpec = singleTableRowSelect && !hasWhere && !hasOrderBy
            ? BuildDerivedSpec(plan, baseWhere: null, baseOrderBy: null, pkAscOrderColumn: null)
            : null;
        DerivedSourceSpec? simpleDerivedSpecWithPkAsc = singleTableRowSelect && !hasWhere && pkAscOrderCol is not null
            ? BuildDerivedSpec(plan, baseWhere: null, baseOrderBy: null, pkAscOrderColumn: pkAscOrderCol)
            : null;
        DerivedSourceSpec? subqueryDerivedSpec = database.ReadOnly
            ? BuildSubqueryDerivedSpec(plan, sql)
            : null;
        return new PreboundSelectMetadata(
            HasOrderBy: hasOrderBy,
            HasGroupBy: hasGroupBy,
            HasWhere: hasWhere,
            SingleTableRowSelect: singleTableRowSelect,
            JoinKeys: joinKeys,
            PkAscOrderColumn: pkAscOrderCol,
            HasFixedCrosstabPivotIn: hasFixedCrosstabPivotIn,
            IsRecordedMdbR109Dynaset: isJet4 && IsRecordedMdbR109RecordCountShape(syntax, plan, 2, hasFixedCrosstabPivotIn),
            IsRecordedMdbR109Snapshot: isJet4 && IsRecordedMdbR109RecordCountShape(syntax, plan, 4, hasFixedCrosstabPivotIn),
            IsRecordedMdbR109ForwardOnly: isJet4 && IsRecordedMdbR109RecordCountShape(syntax, plan, 8, hasFixedCrosstabPivotIn),
            LocalSourceTableNames: localSourceTableNames,
            HasCalculatedSourceColumns: hasCalculatedSourceColumns,
            SimpleBaseColumns: simpleBaseColumns,
            FastScalarStandCol: fastScalarStandCol,
            SimpleDerivedSpec: simpleDerivedSpec,
            SimpleDerivedSpecWithPkAsc: simpleDerivedSpecWithPkAsc,
            SubqueryDerivedSpec: subqueryDerivedSpec);
    }

    private static bool HasAnyCalculatedSourceColumn(DatabaseObject database, BoundSelect plan)
    {
        IReadOnlyList<SourceSlot> sources = plan.Sources;
        for (int i = 0; i < sources.Count; i++)
        {
            SourceSlot slot = sources[i];
            if (slot.Table is { } table && slot.TableName.Length > 0)
            {
                IReadOnlyList<ColumnDescriptor> cols = table.Columns;
                for (int c = 0; c < cols.Count; c++)
                {
                    ColumnDescriptor col = cols[c];
                    if (col.CalculatedResultType is not null || ScalarCodecs.IsCalculated(col, database.Format.Payload))
                    {
                        return true;
                    }
                }
            }
        }
        foreach (BoundSelect child in plan.ChildSelects())
        {
            if (HasAnyCalculatedSourceColumn(database, child))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsAllSimpleBaseColumns(IReadOnlyList<ResultColumn> columns, ScalarPayloadRules payload)
    {
        int count = columns.Count;
        if (count == 0)
        {
            return false;
        }
        for (int i = 0; i < count; i++)
        {
            ResultColumn c = columns[i];
            if (c.Origin != ColumnOrigin.BaseColumn
                || c.SourceColumn is not { SourceIndex: 0, Column: { CalculatedResultType: null, TypeCode: not NativeTypes.Complex } col }
                || ScalarCodecs.IsCalculated(col, payload))
            {
                return false;
            }
        }
        return true;
    }

    private static ColumnDescriptor[]? TryExtractSimpleBaseColumns(IReadOnlyList<ResultColumn> columns, ScalarPayloadRules payload)
    {
        if (!IsAllSimpleBaseColumns(columns, payload))
        {
            return null;
        }
        int count = columns.Count;
        var result = new ColumnDescriptor[count];
        for (int i = 0; i < count; i++)
        {
            result[i] = columns[i].SourceColumn!.Column;
        }
        return result;
    }

    private static CallResult OpenBoundPlanCore(
        DatabaseObject database,
        BoundSelect plan,
        PreboundSelectMetadata metadata,
        SelectRecordsetObject.PlanRef? planRef,
        bool ownsPlan,
        string sql,
        int recordsetType,
        int options,
        IReadOnlyList<NativeVariant?>? values,
        string? name,
        bool pessimistic,
        CatalogEntry? queryEntry,
        bool fromTempQueryDef,
        bool allowRecordedDaoBigIntParameters,
        ulong alreadyProbedTableDefPage = 0)
    {
        IReadOnlyList<SourceSlot> sources = plan.Sources;
        for (int s = 0; s < sources.Count; s++)
        {
            SourceSlot slot = sources[s];
            if (slot.TableName.Length > 0 && database.DenyReadTable(slot.TableName) is { } deniedRead)
            {
                if (ownsPlan)
                {
                    plan.Dispose();
                }
                return database.Fail(3008, DaoErrors.TableAlreadyOpenedExclusively(deniedRead));
            }
            if (slot.Table is { FirstPage: > 0 } localTbl
                && localTbl.FirstPage != alreadyProbedTableDefPage
                && !database.Sql.IsLinkedTargetTable(localTbl)
                && database.Session.HasExternalLockFile
                && !database.Session.TryProbeExternalTableNotExclusivelyLocked(localTbl.FirstPage, database.Engine.LockWait, out string exclUser, out string exclMachine))
            {
                if (ownsPlan)
                {
                    plan.Dispose();
                }
                return database.Fail(3261, DaoErrors.TableExclusivelyLockedByUser(slot.TableName, exclUser, exclMachine));
            }
        }
        if (metadata.HasCalculatedSourceColumns && CheckCalculatedColumns(database, plan, values) is { } calcRefused)
        {
            if (ownsPlan)
            {
                plan.Dispose();
            }
            return calcRefused;
        }
        ReadView? snapshotView = null;
        bool ownsSnapshotView = true;
        PrivateOverlay? snapshotOverlay = null;
        IDisposable? linkedSnapshotScope = null;
        ISqlTempStore? tempStore = null;
        SelectCursor? cursor = null;
        SelectRecordsetObject? recordset = null;
        bool adopted = false;
        try
        {
            database.EnsureReadOnlyFirstView();
            bool singleTableRowSelect = metadata.SingleTableRowSelect;
            bool hasOrderBy = metadata.HasOrderBy;
            bool hasGroupBy = metadata.HasGroupBy;
            JoinKeys? joinKeys = metadata.JoinKeys;
            bool isUpdatableJoin = !singleTableRowSelect
                && recordsetType == 2
                && joinKeys is not null
                && plan.Sources.Count == 2
                && plan.Sources[0].Table is not null
                && plan.Sources[1].Table is not null
                && plan.TryUpdatable(ResultKind.Dynaset, out _) == true;
            database.Sql.ClearLastLinkedError();
            cursor = OpenCursor(database, plan, recordsetType, singleTableRowSelect, hasOrderBy, values, out snapshotView, out ownsSnapshotView, out snapshotOverlay, out linkedSnapshotScope, out tempStore, out SqlFailure? failure, out CallResult? viewRefusal, dynamicJoinOverlay: isUpdatableJoin, allowRecordedDaoBigIntParameters: allowRecordedDaoBigIntParameters);
            if (cursor is null)
            {
                return viewRefusal ?? TryLinkedTargetFailure(database, failure!) ?? Published(database, failure!);
            }
            string? pkAscOrderCol = recordsetType == 2 ? metadata.PkAscOrderColumn : null;
            DerivedSourceSpec? derivedSpec = singleTableRowSelect && !metadata.HasWhere && (!hasOrderBy || pkAscOrderCol is not null)
                ? (pkAscOrderCol is not null ? metadata.SimpleDerivedSpecWithPkAsc : metadata.SimpleDerivedSpec)
                : database.ReadOnly
                    ? metadata.SubqueryDerivedSpec
                    : null;
            string? resolvedName = name ?? (sql.Length <= 256 ? sql : null);
            bool hasFixedCrosstabPivotIn = metadata.HasFixedCrosstabPivotIn;
            bool isRecordedMdbR109RecordCountShape = recordsetType switch
            {
                2 => metadata.IsRecordedMdbR109Dynaset,
                4 => metadata.IsRecordedMdbR109Snapshot,
                8 => metadata.IsRecordedMdbR109ForwardOnly,
                _ => false,
            };
            recordset = new SelectRecordsetObject(database, plan, cursor, recordsetType, singleTableRowSelect, hasOrderBy, snapshotView, snapshotOverlay, options, database.Engine.NextSequence(), joinKeys, hasGroupBy, derivedSpec, name: resolvedName, pessimistic: pessimistic, queryEntry: queryEntry, planRef: planRef, initialParameterValues: values, fromTempQueryDef: fromTempQueryDef, hasFixedCrosstabPivotIn: hasFixedCrosstabPivotIn, linkedSnapshotScope: linkedSnapshotScope, hasWhere: metadata.HasWhere, isRecordedMdbR109RecordCountShape: isRecordedMdbR109RecordCountShape, tempStore: tempStore, simpleBaseColumns: metadata.SimpleBaseColumns, ownsSnapshotView: ownsSnapshotView, preboundMetadata: metadata);
            if (recordsetType == 4)
            {
                database.Workspace.Transactions.EndLazyBurst(recordset.PrimarySession.Cache);
            }
            adopted = true;
            return database.Adopt(recordset);
        }
        finally
        {
            if (!adopted)
            {
                if (recordset is not null)
                {
                    recordset.CloseCursor();
                }
                else
                {
                    cursor?.Dispose();
                    tempStore?.Dispose();
                    if (ownsPlan)
                    {
                        plan.Dispose();
                    }
                    linkedSnapshotScope?.Dispose();
                    snapshotOverlay?.Dispose();
                    if (ownsSnapshotView)
                    {
                        snapshotView?.Dispose();
                    }
                }
            }
        }
    }

    private static string? TryMatchSingleColumnAscPrimaryKey(DatabaseObject database, BoundSelect plan, IReadOnlyList<OrderItem> orderBy, string sql)
    {
        if (orderBy.Count != 1 || orderBy[0].Descending || plan.Sources.Count != 1 || plan.Sources[0].Table is not { } table)
        {
            return null;
        }
        IndexDescriptorRules idxRules = database.Format.IndexDescriptor;
        PhysicalIndex? pkPhys = null;
        foreach (LogicalIndex li in table.LogicalIndexes)
        {
            if (li.IndexType == idxRules.PrimaryKeyType && li.PhysicalNumber >= 0 && li.PhysicalNumber < table.PhysicalIndexes.Count)
            {
                pkPhys = table.PhysicalIndexes[li.PhysicalNumber];
                break;
            }
        }
        if (pkPhys is null || pkPhys.Columns.Count != 1 || !pkPhys.Columns[0].Ascending || pkPhys.IgnoreNulls(idxRules))
        {
            return null;
        }
        int pkColNum = pkPhys.Columns[0].PhysicalNumber;
        ColumnDescriptor? pkCol = null;
        foreach (ColumnDescriptor col in table.Columns)
        {
            if (col.PhysicalNumber == pkColNum)
            {
                pkCol = col;
                break;
            }
        }
        if (pkCol is null)
        {
            return null;
        }
        string rawKey = orderBy[0].Expression.Text(sql).Trim();
        if (rawKey.Length >= 2 && rawKey[0] == '[' && rawKey[^1] == ']')
        {
            rawKey = rawKey[1..^1];
        }
        return string.Equals(rawKey, pkCol.Name, StringComparison.OrdinalIgnoreCase) ? pkCol.Name : null;
    }

    internal static DerivedSourceSpec? BuildSubqueryDerivedSpec(BoundSelect plan, string sql)
    {
        if (plan.Parameters.Count > 0 || plan.IsUnion || plan.IsCrosstab || plan.Columns.Count == 0)
        {
            return null;
        }
        var cols = new List<string>(plan.Columns.Count);
        foreach (ResultColumn col in plan.Columns)
        {
            cols.Add($"[{col.Name}]");
        }
        string parentSql = sql.TrimEnd().TrimEnd(';');
        return new DerivedSourceSpec("", string.Join(", ", cols), BaseWhere: null, BaseOrderBy: null, ParentSql: parentSql);
    }

    internal static DerivedSourceSpec? BuildDerivedSpec(BoundSelect plan, string? baseWhere, string? baseOrderBy, bool hasOriginalWhere = false, bool hasOriginalOrderBy = false, string? pkAscOrderColumn = null)
    {
        if (plan.Sources.Count != 1 || plan.Sources[0].Table is null || hasOriginalWhere || hasOriginalOrderBy)
        {
            return null;
        }
        var cols = new List<string>(plan.Columns.Count);
        var projectedBaseCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hasAlias = false;
        foreach (ResultColumn col in plan.Columns)
        {
            if (col.Origin != ColumnOrigin.BaseColumn || col.SourceColumn is not { SourceIndex: 0 } sc)
            {
                return null;
            }
            string colName = sc.Column.Name;
            projectedBaseCols.Add(colName);
            bool aliased = !string.Equals(col.Name, colName, StringComparison.OrdinalIgnoreCase);
            hasAlias |= aliased;
            cols.Add(aliased ? $"[{colName}] AS [{col.Name}]" : $"[{colName}]");
        }
        if (hasAlias && pkAscOrderColumn is not null)
        {
            // Keep renamed/aliased single-table PK-ordered parents on the subquery path so aliases stay exact.
            return null;
        }
        IReadOnlySet<string>? projectedColumns = projectedBaseCols.Count < plan.Sources[0].Table!.Columns.Count ? projectedBaseCols : null;
        return new DerivedSourceSpec(plan.Sources[0].TableName, string.Join(", ", cols), baseWhere, baseOrderBy, ProjectedColumns: projectedColumns, PkAscOrderColumn: pkAscOrderColumn);
    }

    /// <summary>
    /// Open a derived recordset via <c>Recordset.OpenRecordset([Type], [Options])</c> applying the parent's
    /// <c>Filter</c> and <c>Sort</c> (r-q53-conv-abspos-subq-loc/filter-sort-openrs-read-accdb,
    /// filter-sort-openrs-read-mdb, filter-sort-edit-errors-accdb, filter-sort-edit-errors-mdb).
    /// Errors are published from <c>DAO.Recordset</c> without IErrorInfo.
    /// </summary>
    public static CallResult OpenDerived(
        DatabaseObject database,
        DaoObject caller,
        DerivedSourceSpec source,
        int parentType,
        string filter,
        string sort,
        nint typeArg,
        nint optionsArg)
    {
        if (database.PendingDeferredTableDefRefusal("NotModelled.OpenRecordsetWithPendingDeferredTableDef", "OpenRecordset") is { } deferredRefusal)
        {
            return deferredRefusal;
        }
        int? requestedType = Args.Int32(typeArg, omitted: null);
        if (typeArg != 0 && !TypedCall.IsMissing(Args.Cell(typeArg)) && (Args.TypeOf(typeArg) & ~VarType.ByRef) != VarType.Empty && requestedType is null)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.DerivedOpenRecordsetTypeArg", "Recordset.OpenRecordset with a non-numeric Type argument (not recorded)"));
        }
        int recordsetType = requestedType ?? (parentType == 1 ? 2 : parentType);
        if (recordsetType is 1 or 16)
        {
            return caller.Fail(3001, DaoErrors.InvalidArgument);
        }
        if (recordsetType is not (2 or 4 or 8))
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.DerivedOpenRecordsetType", $"Recordset.OpenRecordset with Type {recordsetType} (only 2 dynaset, 4 snapshot and 8 forward-only are recorded)"));
        }
        int? requestedOptions = Args.Int32(optionsArg, omitted: 0);
        if (requestedOptions is null)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.DerivedOpenRecordsetOptionsArg", "Recordset.OpenRecordset with a non-numeric Options argument (not recorded)"));
        }
        int options = requestedOptions.Value;
        if (options is not (0 or 4))
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.DerivedOpenRecordsetOptions", $"Recordset.OpenRecordset with Options {options} (only 0 and 4 dbReadOnly are recorded)"));
        }

        string trimmedFilter = filter.Trim();
        string trimmedSort = sort.Trim();
        if (trimmedSort.Length > 0 && trimmedSort.StartsWith("ORDER BY", StringComparison.OrdinalIgnoreCase)
            && (trimmedSort.Length == 8 || char.IsWhiteSpace(trimmedSort[8])))
        {
            // filter-sort-edit-errors-accdb, filter-sort-edit-errors-mdb call 173: Sort = "ORDER BY ID" -> 3138 "Syntax error in ORDER BY clause."
            return caller.Fail(3138, "Syntax error in ORDER BY clause.");
        }

        string? combinedWhere = (string.IsNullOrWhiteSpace(source.BaseWhere), trimmedFilter.Length == 0) switch
        {
            (true, true) => null,
            (false, true) => source.BaseWhere,
            (true, false) => trimmedFilter,
            (false, false) => $"({source.BaseWhere}) AND ({trimmedFilter})",
        };
        // When a Dynaset parent inherited single-column ascending PK order, keep ORDER BY omitted on Dynaset
        // (SelectSingleDynaset streams via FilteredIndexScan in ascending PK order), and restore ORDER BY [pk]
        // if the derived OpenRecordset requests Snapshot (4) or ForwardOnly (8).
        string? combinedOrderBy = trimmedSort.Length > 0
            ? trimmedSort
            : source.BaseOrderBy ?? (recordsetType != 2 && source.PkAscOrderColumn is { } pkCol ? $"[{pkCol}]" : null);

        string fromClause = source.ParentSql is not null
            ? $"({source.ParentSql}) AS [__src]"
            : $"[{source.TableName}] AS [__src]";
        string sql = $"SELECT {source.SelectList} FROM {fromClause}"
            + (combinedWhere is not null ? $" WHERE {combinedWhere}" : "")
            + (combinedOrderBy is not null ? $" ORDER BY {combinedOrderBy}" : "");

        SelectSyntax? syntax = SqlParser.Parse(sql, out SqlFailure? failure);
        if (syntax is null)
        {
            return PublishedDerived(caller, failure!, trimmedFilter, trimmedSort, fromParse: true);
        }
        bool hasOrderBy = syntax.OrderBy.Count > 0;
        bool hasGroupBy = syntax.GroupBy.Count > 0;
        database.RefreshAllConflictInvalidatedPages();
        database.Sql.ClearLastLinkedError();
        BoundSelect? plan = BoundSelect.Bind(syntax, database.Sql, out failure, hostContext: database.EffectiveHostContext);
        if (plan is null)
        {
            return TryLinkedTargetFailure(database, failure!, caller) ?? PublishedDerived(caller, failure!, trimmedFilter, trimmedSort);
        }
        int unprojectedColumnParams = source.ParentSql is null && source.ProjectedColumns is { } projectedSet && plan.Sources.Count == 1 && plan.Sources[0].Table is { } baseTable
            ? CountUnprojectedBaseColumns(syntax, plan.Sources[0].TableName, baseTable, projectedSet, plan.Parameters)
            : 0;
        int totalParams = plan.Parameters.Count + unprojectedColumnParams;
        if (totalParams == 1)
        {
            // filter-sort-edit-errors-accdb, filter-sort-edit-errors-mdb calls 140, 157;
            // r-expr-1b/route-recordset-filter-sort #40 (Format(D, '0') = '3'), #76 (DateDiff('d', DT, ...)), #161 (NoSuchField):
            // single unknown or unprojected column in Filter or Sort reports 3061 "Too few parameters. Expected 2."
            plan.Dispose();
            return caller.Fail(3061, "Too few parameters. Expected 2.");
        }
        if (totalParams > 1)
        {
            plan.Dispose();
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.DerivedOpenRecordsetParameters",
                $"Recordset.OpenRecordset with {totalParams} unbound parameters in Filter/Sort (only 1 is recorded)"));
        }
        foreach (SourceSlot slot in plan.Sources)
        {
            if (slot.TableName.Length > 0 && database.DenyReadTable(slot.TableName) is { } deniedRead)
            {
                plan.Dispose();
                return caller.Fail(3008, DaoErrors.TableAlreadyOpenedExclusively(deniedRead));
            }
        }
        ReadView? snapshotView = null;
        bool ownsSnapshotView = true;
        PrivateOverlay? snapshotOverlay = null;
        IDisposable? linkedSnapshotScope = null;
        ISqlTempStore? tempStore = null;
        SelectCursor? cursor = null;
        SelectRecordsetObject? recordset = null;
        bool adopted = false;
        try
        {
            database.EnsureReadOnlyFirstView();
            bool singleTableRowSelect = IsSingleTableRowSelect(plan);
            database.Sql.ClearLastLinkedError();
            cursor = OpenCursor(database, plan, recordsetType, singleTableRowSelect, hasOrderBy, values: null, out snapshotView, out ownsSnapshotView, out snapshotOverlay, out linkedSnapshotScope, out tempStore, out failure, out CallResult? viewRefusal, derived: true);
            if (cursor is null)
            {
                return viewRefusal ?? TryLinkedTargetFailure(database, failure!, caller) ?? PublishedDerived(caller, failure!, trimmedFilter, trimmedSort);
            }
            if (cursor.FetchFailure is { } initFetch)
            {
                if (TryLinkedTargetFailure(database, initFetch, caller) is { } linkedInitFail)
                {
                    return linkedInitFail;
                }
                if (initFetch.IsNotModelled)
                {
                    return CallResult.Fail(Failure.NotModelled(initFetch.NotModelled!, initFetch.Message));
                }
                if (initFetch.Number is 94 or 3464)
                {
                    // r-expr-1b/route-recordset-filter-sort #82 (Filter = "Val(T) = 12"):
                    // a Null argument or type mismatch error encountered before any row matches fails derived OpenRecordset with 3464.
                    return caller.Fail(3464, "Data type mismatch in criteria expression.");
                }
                if (initFetch.Number == 11)
                {
                    // r-expr-1b/route-recordset-filter-sort #118 (Filter = "1/0 = 1"):
                    // Division by zero at derived OpenRecordset fails DAO 11 ("Division by zero", no HelpFile, HelpContext -1).
                    return caller.Fail(11, initFetch.Message);
                }
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.DerivedWhereFailureAtOpen",
                    $"Recordset.OpenRecordset WHERE row failure {initFetch.Number}: {initFetch.Message}"));
            }
            if (hasOrderBy && recordsetType != 8 && !cursor.Eof)
            {
                // filter-sort-openrs-read-accdb, filter-sort-openrs-read-mdb calls 37, 77, 106, 129, 148:
                // a derived recordset with Sort (ORDER BY) reports its full RecordCount immediately at open.
                cursor.MoveLast();
                cursor.MoveFirst();
            }
            var childSpec = new DerivedSourceSpec(source.TableName, source.SelectList, combinedWhere, combinedOrderBy, source.ParentSql, source.ProjectedColumns, trimmedSort.Length == 0 ? source.PkAscOrderColumn : null);
            recordset = new SelectRecordsetObject(database, plan, cursor, recordsetType, singleTableRowSelect, hasOrderBy, snapshotView, snapshotOverlay, options, database.Engine.NextSequence(), joinKeys: null, hasGroupBy, childSpec, isDerived: true, linkedSnapshotScope: linkedSnapshotScope, hasWhere: syntax.Where is not null, tempStore: tempStore, ownsSnapshotView: ownsSnapshotView);
            if (recordsetType == 4)
            {
                database.Workspace.Transactions.EndLazyBurst(recordset.PrimarySession.Cache);
            }
            adopted = true;
            return database.Adopt(recordset);
        }
        finally
        {
            if (!adopted)
            {
                if (recordset is not null)
                {
                    recordset.CloseCursor();
                }
                else
                {
                    cursor?.Dispose();
                    tempStore?.Dispose();
                    plan.Dispose();
                    linkedSnapshotScope?.Dispose();
                    snapshotOverlay?.Dispose();
                    if (ownsSnapshotView)
                    {
                        snapshotView?.Dispose();
                    }
                }
            }
        }
    }

    private static int CountUnprojectedBaseColumns(SelectSyntax syntax, string tableName, TableDefinition baseTable, IReadOnlySet<string> projected, IReadOnlyList<CalcDb.Sql.QueryParameter> boundParameters)
    {
        var unprojected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ColumnDescriptor col in baseTable.Columns)
        {
            if (!projected.Contains(col.Name))
            {
                unprojected.Add(col.Name);
            }
        }
        if (unprojected.Count == 0)
        {
            return 0;
        }
        var alreadyBound = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (CalcDb.Sql.QueryParameter qp in boundParameters)
        {
            string raw = qp.Name is ['[', .., ']'] ? qp.Name[1..^1] : qp.Name;
            alreadyBound.Add(raw);
        }
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (syntax.Where?.Syntax.Root is { } whereRoot)
        {
            CollectUnprojectedNames(whereRoot, tableName, unprojected, alreadyBound, found);
        }
        foreach (OrderItem item in syntax.OrderBy)
        {
            if (item.Expression.Syntax.Root is { } orderRoot)
            {
                CollectUnprojectedNames(orderRoot, tableName, unprojected, alreadyBound, found);
            }
        }
        return found.Count;
    }

    private static void CollectUnprojectedNames(CalcDb.Expressions.SyntaxNode node, string tableName, HashSet<string> unprojected, HashSet<string> alreadyBound, HashSet<string> found)
    {
        if (node.Kind == CalcDb.Expressions.SyntaxKind.Name && node.Text is { Length: > 0 } name)
        {
            int dot = name.LastIndexOf('.');
            if (dot >= 0)
            {
                string qual = name[..dot].Trim();
                if (qual.Length >= 2 && qual[0] == '[' && qual[^1] == ']')
                {
                    qual = qual[1..^1];
                }
                if (!string.Equals(qual, tableName, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(qual, "__src", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
            string leaf = dot >= 0 ? name[(dot + 1)..] : name;
            if (unprojected.Contains(leaf) && !alreadyBound.Contains(name) && !alreadyBound.Contains(leaf))
            {
                found.Add(leaf);
            }
            return;
        }
        if (node.Left is { } left)
        {
            CollectUnprojectedNames(left, tableName, unprojected, alreadyBound, found);
        }
        if (node.Right is { } right)
        {
            CollectUnprojectedNames(right, tableName, unprojected, alreadyBound, found);
        }
        foreach (CalcDb.Expressions.SyntaxNode item in node.Items)
        {
            CollectUnprojectedNames(item, tableName, unprojected, alreadyBound, found);
        }
    }

    private static CallResult PublishedDerived(DaoObject caller, SqlFailure failure, string filter, string sort, bool fromParse = false)
    {
        if (failure.IsNotModelled)
        {
            if (fromParse && sort.Length > 0 && filter.Length == 0
                && failure.NotModelled == "NotModelled.SqlSyntax"
                && failure.Message.StartsWith("text after the statement at ", StringComparison.Ordinal))
            {
                // filter-sort-edit-errors-accdb, filter-sort-edit-errors-mdb call 165: Sort = "ID BADDIR" fails 3075 with expression 'ID BADDIR'.
                return caller.Fail(3075, $"Syntax error (missing operator) in query expression '{sort}'.");
            }
            if (failure.NotModelled is "NotModelled.WhereFailureAtOpen" or "NotModelled.WhereRowFailure"
                && failure.Message.Contains("3464", StringComparison.Ordinal))
            {
                // filter-sort-edit-errors-accdb, filter-sort-edit-errors-mdb call 148: Filter = "N = 'notanum'" fails 3464 at derived OpenRecordset.
                return caller.Fail(3464, "Data type mismatch in criteria expression.");
            }
            return CallResult.Fail(Failure.NotModelled(failure.NotModelled!, failure.Message));
        }
        if (failure.Number == 3138)
        {
            // filter-sort-edit-errors-accdb, filter-sort-edit-errors-mdb call 165: Sort = "ID BADDIR" fails 3075 with expression 'ID BADDIR'.
            if (sort.Length > 0 && !sort.StartsWith("ORDER BY", StringComparison.OrdinalIgnoreCase))
            {
                return caller.Fail(3075, $"Syntax error (missing operator) in query expression '{sort}'.");
            }
            return caller.Fail(3138, "Syntax error in ORDER BY clause.");
        }
        if (failure.Number == 3061 && failure.Message == "Too few parameters. Expected 1.")
        {
            return caller.Fail(3061, "Too few parameters. Expected 2.");
        }
        return caller.Fail(failure.Number, failure.Message);
    }

    /// <summary>
    /// True when any projected column of <paramref name="plan"/> is Memo or OLE (or has an unmodelled expression type on
    /// a table containing Memo or OLE columns): long values may be fetched later and no retained record shows them in a
    /// post-publish SELECT snapshot (task zdh5).
    /// </summary>
    internal static bool ProjectsMemoOrOle(BoundSelect plan)
    {
        bool tableHasLong = false;
        if (plan.Sources.Count == 1 && plan.Sources[0].Table is { } table)
        {
            foreach (ColumnDescriptor c in table.Columns)
            {
                if (c.TypeCode is NativeTypes.Memo or NativeTypes.Ole)
                {
                    tableHasLong = true;
                    break;
                }
            }
        }
        foreach (ResultColumn col in plan.Columns)
        {
            if (col.SourceColumn?.Column.TypeCode is NativeTypes.Memo or NativeTypes.Ole)
            {
                return true;
            }
            if (col.FieldType is NativeTypes.Memo or NativeTypes.Ole)
            {
                return true;
            }
            if (tableHasLong && col.FieldType is null)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// True for a single-table SELECT projecting base rows (no UNION, GROUP BY, aggregates, DISTINCT,
    /// TOP, joins, or derived tables; single-table DISTINCTROW projects the same base rows): the shape recorded across Workspace overlays (task dqtr).
    /// </summary>
    internal static bool IsSingleTableRowSelect(BoundSelect plan) =>
        plan.Sources.Count == 1
        && plan.Sources[0].Table is not null
        && !plan.IsUnion
        && plan.Predicate is SelectPredicate.All or SelectPredicate.DistinctRow
        && plan.Top is null
        && plan.TryUpdatable(ResultKind.Dynaset, out _) == true;

    /// <summary>
    /// True when a Jet 4 MDB DAO SELECT query matches one of the shapes whose <c>RecordCount</c> lifecycle is
    /// explicitly recorded on Jet 4 MDB in
    /// <c>evidence/r-q109-ready-gate/vba-dao-ado-idioms-and-recordcount-matrix-accdb-mdb</c> (<c>765275189b.a1</c>
    /// calls 471..664). Unrecorded MDB shapes (unordered ForwardOnly, 2-arm distinct UNION without ORDER BY, plain
    /// GROUP BY ORDER BY without TOP/DISTINCT, plain single-table TOP without GROUP BY, LEFT JOIN ORDER BY without
    /// WHERE, INNER JOIN ORDER BY, RIGHT JOIN, TOP PERCENT, HAVING, etc.) return false so
    /// <see cref="SelectRecordsetObject"/> keeps them refused as <c>NotModelled.QueryRecordCount.Mdb</c>.
    /// </summary>
    private static bool IsRecordedMdbR109RecordCountShape(
        SelectSyntax syntax,
        BoundSelect plan,
        int recordsetType,
        bool hasFixedCrosstabPivotIn)
    {
        static bool IsPlainSingleTableClauses(SelectSyntax s, bool allowOuterUnion) =>
            (allowOuterUnion || !s.IsUnion)
            && !s.IsCrosstab
            && s.From is [NamedSource]
            && s.GroupBy.Count == 0
            && s.Having is null
            && s.Predicate == SelectPredicate.All
            && s.Top is null;

        static bool IsPlainDerived(SelectSyntax s, BoundSelect p)
        {
            if (s.IsUnion
                || s.IsCrosstab
                || s.From is not [SubquerySource { Query: var inner }]
                || p.Sources.Count != 1
                || p.IsGrouped
                || s.GroupBy.Count != 0
                || s.Having is not null
                || s.Predicate != SelectPredicate.All
                || s.Top is not null
                || s.Where is not null
                || s.OrderBy.Count != 0
                || !IsPlainSingleTableClauses(inner, allowOuterUnion: false)
                || inner.Where is not null
                || inner.OrderBy.Count != 0)
            {
                return false;
            }
            BoundSelect? child = null;
            int childCount = 0;
            foreach (BoundSelect c in p.ChildSelects())
            {
                child = c;
                childCount++;
            }
            return childCount == 1
                && child is not null
                && child.Sources.Count == 1
                && child.Sources[0].Table is not null
                && !child.IsGrouped
                && !child.ChildSelects().Any();
        }

        static bool IsPlainNoFrom(SelectSyntax s, BoundSelect p) =>
            !s.IsUnion
            && !s.IsCrosstab
            && s.From.Count == 0
            && p.Sources.Count == 0
            && !p.IsGrouped
            && !p.ChildSelects().Any()
            && s.GroupBy.Count == 0
            && s.Having is null
            && s.Predicate == SelectPredicate.All
            && s.Top is null
            && s.Where is null
            && s.OrderBy.Count == 0;

        if (recordsetType == 8)
        {
            // ForwardOnly (8): plain single-table ORDER BY without WHERE (calls 471..476),
            // plain derived table (calls 543..548), or plain FROM-less SELECT (calls 563..566).
            bool plainOrderBy = IsPlainSingleTableClauses(syntax, allowOuterUnion: false)
                && !plan.IsGrouped
                && !plan.ChildSelects().Any()
                && plan.Sources.Count == 1
                && plan.Sources[0].Table is not null
                && syntax.Where is null
                && syntax.OrderBy.Count > 0;
            return plainOrderBy || IsPlainDerived(syntax, plan) || IsPlainNoFrom(syntax, plan);
        }

        if (recordsetType is not (2 or 4))
        {
            return false;
        }

        // TRANSFORM Sum(V) SELECT [DISTINCT] K FROM TX GROUP BY K PIVOT P (calls 633..664)
        if (plan.IsCrosstab)
        {
            return !hasFixedCrosstabPivotIn
                && plan.Predicate is SelectPredicate.All or SelectPredicate.Distinct
                && syntax.From is [NamedSource]
                && plan.Sources.Count == 1
                && plan.Sources[0].Table is not null
                && syntax.Where is null
                && syntax.Having is null
                && syntax.Top is null
                && !plan.ChildSelects().Any();
        }

        // UNION shapes recorded on MDB:
        // - 2-arm plain UNION ALL without ORDER BY (calls 479..494)
        // - 2-arm plain distinct UNION WITH ORDER BY (calls 495..510)
        // - 3-arm plain distinct UNION WITHOUT ORDER BY (calls 511..526)
        // Note: 2-arm distinct UNION WITHOUT ORDER BY is NOT recorded on MDB (kept refused as NotModelled.QueryRecordCount.Mdb).
        if (syntax.IsUnion && plan.IsUnion)
        {
            if (!IsPlainSingleTableClauses(syntax, allowOuterUnion: true)
                || syntax.OrderBy.Count != 0
                || !syntax.Unions.All(static arm => IsPlainSingleTableClauses(arm.Select, allowOuterUnion: false) && arm.Select.OrderBy.Count == 0))
            {
                return false;
            }
            int expectedArmCount = syntax.Unions.Count + 1;
            int boundArmCount = 0;
            foreach (BoundSelect arm in plan.ChildSelects())
            {
                if (arm.Sources.Count != 1
                    || arm.Sources[0].Table is null
                    || arm.IsGrouped
                    || arm.ChildSelects().Any())
                {
                    return false;
                }
                boundArmCount++;
            }
            if (boundArmCount != expectedArmCount)
            {
                return false;
            }
            bool anyAll = syntax.Unions.Any(static arm => arm.All);
            bool allAll = syntax.Unions.Count > 0 && syntax.Unions.All(static arm => arm.All);
            if (anyAll)
            {
                return allAll && syntax.Unions.Count == 1 && syntax.UnionOrderBy.Count == 0;
            }
            return (syntax.Unions.Count == 1 && syntax.UnionOrderBy.Count > 0)
                || (syntax.Unions.Count == 2 && syntax.UnionOrderBy.Count == 0);
        }

        // Plain derived table: SELECT * FROM (SELECT ID, V FROM T) AS D (calls 527..542)
        if (syntax.From is [SubquerySource])
        {
            return IsPlainDerived(syntax, plan);
        }

        // Plain FROM-less SELECT: SELECT 1 AS X (calls 551..562)
        if (syntax.From.Count == 0)
        {
            return IsPlainNoFrom(syntax, plan);
        }

        // Join shapes recorded on MDB:
        // - Two-table INNER JOIN without WHERE/ORDER BY/GROUP BY/DISTINCT/TOP (r-q109 calls 569..584)
        // - Two-table LEFT JOIN ... WHERE ... ORDER BY without GROUP BY/DISTINCT/TOP (r-q109 calls 585..600)
        // - Two-table INNER JOIN ... ORDER BY (with or without WHERE, base tables or grouped single-table derived subquery
        //   INNER JOIN base table; evidence/r-q115-tbo-recordcount-roworder/tbo-recordcount-and-roworder-accdb-mdb)
        if (syntax.From is [JoinSource { Left: NamedSource, Right: NamedSource } join]
            && plan.Sources.Count == 2
            && plan.Sources[0].Table is not null
            && plan.Sources[1].Table is not null
            && !plan.IsGrouped
            && !plan.ChildSelects().Any()
            && syntax.GroupBy.Count == 0
            && syntax.Having is null
            && syntax.Predicate == SelectPredicate.All
            && syntax.Top is null)
        {
            if (join.Kind == JoinKind.Inner && syntax.Where is null && syntax.OrderBy.Count == 0)
            {
                return true;
            }
            if (join.Kind == JoinKind.Inner && syntax.OrderBy.Count > 0)
            {
                return true;
            }
            if (join.Kind == JoinKind.Left && syntax.Where is not null && syntax.OrderBy.Count > 0)
            {
                return true;
            }
            return false;
        }
        if (syntax.From is [JoinSource { Kind: JoinKind.Inner, Left: SubquerySource { Query: var innerSub }, Right: NamedSource }]
            && plan.Sources.Count == 2
            && plan.Sources[1].Table is not null
            && !plan.IsGrouped
            && syntax.GroupBy.Count == 0
            && syntax.Having is null
            && syntax.Predicate == SelectPredicate.All
            && syntax.Top is null
            && syntax.Where is null
            && syntax.OrderBy.Count > 0
            && !innerSub.IsUnion
            && !innerSub.IsCrosstab
            && innerSub.From is [NamedSource]
            && innerSub.GroupBy.Count > 0
            && innerSub.Predicate == SelectPredicate.All
            && innerSub.Top is null)
        {
            BoundSelect? child = null;
            int childCount = 0;
            foreach (BoundSelect c in plan.ChildSelects())
            {
                child = c;
                childCount++;
            }
            if (childCount == 1
                && child is { IsGrouped: true, Sources.Count: 1 }
                && child.Sources[0].Table is not null
                && !child.ChildSelects().Any())
            {
                return true;
            }
        }

        // GROUP BY shapes recorded on MDB (calls 601..632):
        // - Single-table SELECT TOP n ... GROUP BY ... ORDER BY (non-PERCENT, without HAVING/DISTINCT)
        // - Single-table SELECT DISTINCT ... GROUP BY (without ORDER BY/HAVING/TOP)
        // Note: plain GROUP BY ... ORDER BY without TOP or DISTINCT is NOT recorded on MDB.
        if (plan.IsGrouped
            && !plan.ChildSelects().Any()
            && syntax.GroupBy.Count > 0
            && syntax.Having is null
            && syntax.From is [NamedSource]
            && plan.Sources.Count == 1
            && plan.Sources[0].Table is not null)
        {
            if (syntax.Predicate == SelectPredicate.All && syntax.Top is { Percent: false } && syntax.OrderBy.Count > 0)
            {
                return true;
            }
            if (syntax.Predicate == SelectPredicate.Distinct && syntax.Top is null && syntax.OrderBy.Count == 0)
            {
                return true;
            }
        }

        return false;
    }

    internal static JoinKeys? ExtractJoinKeys(SelectSyntax syntax, BoundSelect plan)
    {
        if (plan.IsUnion
            || plan.Predicate is not (SelectPredicate.All or SelectPredicate.DistinctRow)
            || plan.Top is not null
            || plan.Sources.Count != 2
            || plan.Sources[0].Table is null
            || plan.Sources[1].Table is null
            || syntax.From is not [JoinSource { Kind: JoinKind.Inner or JoinKind.Left, Left: NamedSource leftSrc, Right: NamedSource rightSrc, On.Syntax.Root: { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Equal, Left: { Kind: SyntaxKind.Name, Text: { } lhs }, Right: { Kind: SyntaxKind.Name, Text: { } rhs } } } join])
        {
            return null;
        }
        if (!TrySplitQualifiedColumn(lhs, out string? q1, out string c1) || !TrySplitQualifiedColumn(rhs, out string? q2, out string c2))
        {
            return null;
        }
        if (string.Equals(q1, leftSrc.ScopeName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(q2, rightSrc.ScopeName, StringComparison.OrdinalIgnoreCase))
        {
            return new JoinKeys(join.Kind, c1, c2);
        }
        if (string.Equals(q2, leftSrc.ScopeName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(q1, rightSrc.ScopeName, StringComparison.OrdinalIgnoreCase))
        {
            return new JoinKeys(join.Kind, c2, c1);
        }
        return null;
    }

    private static bool TrySplitQualifiedColumn(string text, out string? qualifier, out string column)
    {
        int dot = text.LastIndexOf('.');
        if (dot > 0 && dot + 1 < text.Length)
        {
            qualifier = text[..dot];
            column = text[(dot + 1)..];
            return true;
        }
        qualifier = null;
        column = text;
        return false;
    }

    /// <summary>
    /// Whether <paramref name="sql"/> is a SELECT the parser reads: Execute refuses it with 3065. Anything else, action
    /// queries and DDL included, is W-07's (null).
    /// </summary>
    public static bool IsSelect(string sql)
    {
        using SelectSyntax? syntax = SqlParser.Parse(sql, out _);
        return syntax is not null;
    }

    /// <summary>A statement failure as DatabaseObject publishes it: ACE's number and text, or the named case.</summary>
    private static CallResult? CheckCalculatedColumns(DatabaseObject database, BoundSelect plan, IReadOnlyList<NativeVariant?>? values)
    {
        bool hasUnboundParameters = false;
        for (int i = 0; i < plan.Parameters.Count; i++)
        {
            bool absent = values is null || i >= values.Count || values[i] is null
                || (plan.Parameters[i].DaoType == 20 && values[i]!.Value.Vt == (ushort)VarType.Decimal);
            if (absent)
            {
                hasUnboundParameters = true;
                break;
            }
        }
        return CheckCalculatedColumnsCore(database, plan, hasUnboundParameters, ruleBinder: null);
    }

    private static CallResult? CheckCalculatedColumnsCore(DatabaseObject database, BoundSelect plan, bool hasUnboundParameters, ExpressionRuleBinder? ruleBinder)
    {
        foreach (SourceSlot slot in plan.Sources)
        {
            if (slot.Table is not { } table || slot.TableName.Length == 0 || !table.Columns.Any(c => c.CalculatedResultType is not null || ScalarCodecs.IsCalculated(c, database.Format.Payload)))
            {
                continue;
            }
            CatalogEntry? entry = database.Catalog.LocalTables(database.Format)
                .FirstOrDefault(e => CatalogRelationshipContext.NamesEqual(e.Name, slot.TableName));
            if (entry is null || database.EditContext(entry, out _) is not { } ctx)
            {
                continue;
            }
            foreach (ColumnSemantics cs in ctx.Semantics.Columns)
            {
                if (cs.CalculatedStatus is CalculatedBindStatus.InvalidExpression or CalculatedBindStatus.Disallowed)
                {
                    // evidence/r-q61-ready-gate/calc-excl-and-eval-errors-accdb (2cc45b2b5b.a1 calls 161, 166, 171, 176)
                    // and r-q59/calc-field-expression-accdb (#117): any unbound field/parameter on a table whose
                    // calculated column references a missing field raises 3799 naming the broken calculated column's
                    // missing field even when the broken calculated column itself is omitted from SELECT.
                    if (hasUnboundParameters)
                    {
                        ruleBinder ??= new ExpressionRuleBinder(database.CreateExpressionContext(ExpressionUse.Query));
                        if (cs.CalculatedExpressionText is { } exprText
                            && ruleBinder.FindMissingCalculatedField(table, cs.Column, exprText) is { } missingField)
                        {
                            return database.Fail(3799, $"Could not find field '{missingField}'.");
                        }
                        return CallResult.Fail(Failure.NotModelled(
                            "NotModelled.SelectMissingFieldOnBrokenCalculatedTable",
                            $"SELECT with unbound parameter(s) over table '{slot.TableName}' whose calculated column '{cs.Column.Name}' has an invalid expression"));
                    }
                    if (plan.Parameters.Count > 0)
                    {
                        return CallResult.Fail(Failure.NotModelled(
                            "NotModelled.ParameterizedSelectOnBrokenCalculatedTable",
                            $"SELECT with bound parameters over table '{slot.TableName}' whose calculated column '{cs.Column.Name}' has an invalid expression is not recorded"));
                    }
                    // evidence/r-q61-ready-gate/calc-excl-and-eval-errors-accdb (call 157 vs 147, 152) and
                    // evidence/r-q2-fmt-sort/calc-recompute-accdb (calls 180, 222, 247): when there are no unbound
                    // parameters, omitting broken calculated column C succeeds; selecting/referencing C raises 3883
                    // ("This calculated column contains an invalid expression.", DAO.Database, no HelpFile/HelpContext).
                    if (!plan.ReferencesSourceColumn(slot.Index, cs.Column))
                    {
                        continue;
                    }
                    return CallResult.Fail(
                        Failure.Dao(MutationError.InvalidCalculatedExpression, "DAO.Database", "This calculated column contains an invalid expression.")
                        with
                        { HelpFile = null, HelpContext = -1 });
                }
                if (cs.CalculatedStatus == CalculatedBindStatus.NotModelled
                    && (hasUnboundParameters || plan.ReferencesSourceColumn(slot.Index, cs.Column)))
                {
                    return CallResult.Fail(Failure.NotModelled(
                        "NotModelled.CalculatedExpression",
                        cs.CalculatedStatusDetail ?? $"calculated column '{cs.Column.Name}' expression is not modelled"));
                }
            }
        }
        foreach (BoundSelect child in plan.ChildSelects())
        {
            if (CheckCalculatedColumnsCore(database, child, hasUnboundParameters, ruleBinder) is { } childRefused)
            {
                return childRefused;
            }
        }
        return null;
    }

    internal static CallResult? TryLinkedTargetFailure(
        DatabaseObject database,
        SqlFailure failure,
        DaoObject? caller = null,
        string? sourceOverride = null,
        bool publishesErrorInfo = false)
    {
        if (failure.Number != 3078 || database.Sql.LastLinkedError is not { } linked)
        {
            return null;
        }
        DaoObject owner = caller ?? database;
        CallResult DaoError(int number, string description) => sourceOverride is not null
            ? CallResult.Fail(Failure.Dao(number, sourceOverride, description) with { PublishesErrorInfo = publishesErrorInfo })
            : owner.Fail(number, description, publishesErrorInfo: publishesErrorInfo);
        return linked.Error switch
        {
            // evidence/r-q65-ready-gate/linked-tabledef-errors-and-isolate-txn-accdb (c13d226060.a1)
            LinkedTargetError.UnrecognizedFormat => DaoError(3343, $"Unrecognized database format '{linked.FullPath}'."),
            // evidence/r-enc-link/relink-bad-targets (ea64a21dcb.a1 call 11)
            LinkedTargetError.FileNotFound => DaoError(3024, DaoErrors.FileNotFound(linked.FullPath)),
            // evidence/r-def-cat-txn/link-xproc-attach-exclusive-source (1280b0fb68.a1), evidence/r-err-1b/lock-native-sharenone-open
            LinkedTargetError.LockedExclusively => DaoError(3045, DaoErrors.FileAlreadyInUse(linked.FullPath)),
            // evidence/r-enc-link/link-credentials (08abb7d03d.a1 calls 12, 28)
            LinkedTargetError.InvalidPassword => DaoError(3031, "Not a valid password."),
            LinkedTargetError.FileInUse => CallResult.Fail(Failure.NotModelled(
                "NotModelled.LinkedTargetExclusiveConflict",
                $"SQL query over linked table targeting '{linked.FullPath}' while held incompatibly in-process is not recorded")),
            LinkedTargetError.OdbcLinkedTable => CallResult.Fail(Failure.NotModelled(
                "NotModelled.LinkedTable",
                linked.Detail ?? "ODBC linked table is not modelled")),
            LinkedTargetError.AttachExclusiveUnsupported => CallResult.Fail(Failure.NotModelled(
                "NotModelled.AttachExclusiveLinkedTable",
                linked.Detail ?? "dbAttachExclusive linked table open is not recorded")),
            _ => null,
        };
    }

    /// <summary>
    /// True when a crosstab SQL statement contains a top-level <c>IN (</c> fixed heading list after its top-level
    /// <c>PIVOT</c> keyword (r-sql-1/b-in-contexts calls 28 &amp; 38).
    /// </summary>
    private static bool HasFixedCrosstabPivotIn(string sql)
    {
        int i = 0;
        int depth = 0;
        bool afterPivot = false;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (c == '\0')
            {
                break;
            }
            if (c is '\'' or '"')
            {
                char quote = c;
                i++;
                while (i < sql.Length)
                {
                    if (sql[i] == quote)
                    {
                        i++;
                        if (i < sql.Length && sql[i] == quote)
                        {
                            i++;
                            continue;
                        }
                        break;
                    }
                    i++;
                }
                continue;
            }
            if (c == '[')
            {
                i++;
                while (i < sql.Length && sql[i] != ']')
                {
                    i++;
                }
                if (i < sql.Length)
                {
                    i++;
                }
                continue;
            }
            if (c == '(')
            {
                depth++;
                i++;
                continue;
            }
            if (c == ')')
            {
                if (depth > 0)
                {
                    depth--;
                }
                i++;
                continue;
            }
            if (depth == 0 && (char.IsLetter(c) || c == '_'))
            {
                int start = i;
                while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_'))
                {
                    i++;
                }
                ReadOnlySpan<char> word = sql.AsSpan(start, i - start);
                if (!afterPivot)
                {
                    if (word.Equals("PIVOT", StringComparison.OrdinalIgnoreCase))
                    {
                        afterPivot = true;
                    }
                }
                else if (word.Equals("IN", StringComparison.OrdinalIgnoreCase))
                {
                    int j = i;
                    while (j < sql.Length && char.IsWhiteSpace(sql[j]))
                    {
                        j++;
                    }
                    if (j < sql.Length && sql[j] == '(')
                    {
                        return true;
                    }
                }
                continue;
            }
            i++;
        }
        return false;
    }

    private static CallResult Published(DatabaseObject database, SqlFailure failure) => failure.IsNotModelled
        ? CallResult.Fail(Failure.NotModelled(failure.NotModelled!, failure.Message))
        : failure.Number == 3035 && failure.Phase == SqlPhase.Parse
            ? CallResult.Fail(Failure.Dao(3035, database.Source, failure.Message) with { HelpFile = null, HelpContext = unchecked((int)0xFFFFFFFF) })
            : failure.Number == 3146
            ? CallResult.Fail(Failure.Dao(3146, database.Source, failure.Message) with
            {
                Preceding = new Failure(
                    FailureKind.Dao,
                    0,
                    "ODBC.Database",
                    "[Microsoft][ODBC Driver Manager] Data source name not found and no default driver specified",
                    "",
                    0),
            })
            : database.Fail(failure.Number, failure.Message);

    private sealed class LinkedSnapshotScope : IDisposable
    {
        private readonly Dictionary<PageCache, PrivateOverlay?> _overlays = new(ReferenceEqualityComparer.Instance);
        private readonly List<IDisposable> _owned = [];

        public static PrivateOverlay FreezeOverlay(PageCache cache, PrivateOverlay liveOverlay, ReadView? view)
        {
            PrivateOverlay frozen = cache.CreateOverlay(EngineState.NextLocker(), view);
            foreach (ulong page in liveOverlay.ChangedPages)
            {
                using PagePin? pin = liveOverlay.Pin(page).Pin;
                if (pin is not null)
                {
                    EditResult edited = frozen.Edit(page, new WholePage(pin.Bytes.ToArray()));
                    if (!edited.Succeeded)
                    {
                        frozen.Dispose();
                        throw new InvalidOperationException($"LinkedSnapshotScope.FreezeOverlay failed to copy page {page}: {edited.Failure}");
                    }
                }
            }
            return frozen;
        }

        public bool TryCapture(PageCache cache, PrivateOverlay? liveOverlay, bool registerReadView, out ReadView? callerOwnedView, out ViewResult failedView)
        {
            callerOwnedView = null;
            failedView = default;
            if (_overlays.ContainsKey(cache))
            {
                return true;
            }
            ReadView? view = null;
            if (registerReadView)
            {
                ViewResult registered = cache.RegisterView();
                if (!registered.Succeeded)
                {
                    failedView = registered;
                    return false;
                }
                view = registered.View!;
                callerOwnedView = view;
            }
            if (liveOverlay is not null)
            {
                PrivateOverlay frozen = FreezeOverlay(cache, liveOverlay, view);
                _owned.Add(frozen);
                _overlays[cache] = frozen;
            }
            else if (view is not null)
            {
                PrivateOverlay viewOverlay = cache.CreateOverlay(EngineState.NextLocker(), view);
                _owned.Add(viewOverlay);
                _overlays[cache] = viewOverlay;
            }
            else
            {
                _overlays[cache] = null;
            }
            return true;
        }

        public PrivateOverlay? GetOrCapture(PageCache cache, PrivateOverlay? liveOverlay)
        {
            if (_overlays.TryGetValue(cache, out PrivateOverlay? existing))
            {
                return existing;
            }
            if (liveOverlay is not null)
            {
                PrivateOverlay frozen = FreezeOverlay(cache, liveOverlay, view: null);
                _owned.Add(frozen);
                _overlays[cache] = frozen;
                return frozen;
            }
            _overlays[cache] = null;
            return null;
        }

        public void Dispose()
        {
            for (int i = _owned.Count - 1; i >= 0; i--)
            {
                _owned[i].Dispose();
            }
            _owned.Clear();
            _overlays.Clear();
        }
    }

    /// <summary>
    /// Thin <see cref="ISqlDatabase"/> adapter for <see cref="SelectCursor.Open"/> that opens ISAM row and index
    /// readers over a specific <see cref="PageSource"/> (such as a dynamic Workspace coordinator source) while
    /// forwarding all catalog, table and expression queries to the Database's <see cref="DatabaseSql"/>.
    /// </summary>
    private sealed class SelectSourceDatabase(DatabaseSql inner, DatabaseObject database, PageSource source, bool dynamicOverlay, PrivateOverlay? snapshotOverlay, LinkedSnapshotScope? linkedSnapshots) : ISqlDatabase
    {
        public ExpressionContext Context => inner.Context;

        public ExpressionHostContext? HostContext => inner.HostContext;

        public PreparedPlanCache? PlanCache => inner.PlanCache;

        public long SchemaGeneration => inner.SchemaGeneration;

        public TableDefinition? Table(string name) => inner.Table(name);

        public bool IsQuery(string name) => inner.IsQuery(name);

        public string? SavedSelectSql(string name) => inner.SavedSelectSql(name);

        public bool IsSystemTable(string name, TableDefinition table) => ((ISqlDatabase)inner).IsSystemTable(name, table);

        public IReadOnlyList<ComplexColumnInfo>? ComplexColumns(string tableName, TableDefinition table, out string? failure) =>
            inner.ComplexColumns(tableName, table, out failure);

        public TableDefinition? OpenComplexFlatTable(int flatTableId, out string? failure) =>
            inner.OpenComplexFlatTable(flatTableId, out failure);

        public RowReader? OpenRows(TableDefinition table, out string? failure)
        {
            if (inner.IsLinkedTargetTable(table))
            {
                if (inner.TryGetLinkedTarget(table, out ComDatabaseSession? linkedSession, out _) && linkedSession is not null)
                {
                    if (dynamicOverlay)
                    {
                        PageSource linkedSource = new(linkedSession.Cache, database.Workspace.Transactions);
                        ulong linkedExtent = PageAllocator.ExtentOf(linkedSession.Cache, linkedSession.PageCount, database.Workspace.Transactions.OverlayOf(linkedSession.Cache));
                        RowReader? linkedReader = RowReader.Open(linkedSource, linkedSession.Format, table, linkedExtent, out TraversalFailure? lf);
                        failure = lf?.Predicate;
                        return linkedReader;
                    }
                    // BUG-CRB-072 item 2: snapshot/forward-only queries on linked tables must read a frozen snapshot
                    // of the linked session's PrivateOverlay rather than exposing the live mutable workspace overlay.
                    PrivateOverlay? linkedSnap = linkedSnapshots is not null
                        ? linkedSnapshots.GetOrCapture(linkedSession.Cache, database.Workspace.Transactions.OverlayOf(linkedSession.Cache))
                        : null;
                    PageSource snapSource = new(linkedSession.Cache, linkedSnap);
                    ulong snapExtent = PageAllocator.ExtentOf(linkedSession.Cache, linkedSession.PageCount, linkedSnap);
                    RowReader? snapReader = RowReader.Open(snapSource, linkedSession.Format, table, snapExtent, out TraversalFailure? sf);
                    failure = sf?.Predicate;
                    return snapReader;
                }
                return inner.OpenRows(table, out failure);
            }
            PrivateOverlay? overlay = dynamicOverlay ? database.Workspace.Transactions.OverlayOf(database.Cache) : snapshotOverlay;
            ulong extent = PageAllocator.ExtentOf(database.Cache, database.PageCount, overlay);
            RowReader? reader = RowReader.Open(source, database.Format, table, extent, out TraversalFailure? f);
            failure = f?.Predicate;
            return reader;
        }

        public IndexNavigator? OpenIndex(TableDefinition table, PhysicalIndex index, out string? failure)
        {
            if (inner.IsLinkedTargetTable(table))
            {
                if (inner.TryGetLinkedTarget(table, out ComDatabaseSession? linkedSession, out _) && linkedSession is not null)
                {
                    if (dynamicOverlay)
                    {
                        failure = null;
                        return new IndexNavigator(new PageSource(linkedSession.Cache, database.Workspace.Transactions), linkedSession.Format, index, table.FirstPage);
                    }
                    PrivateOverlay? linkedSnap = linkedSnapshots is not null
                        ? linkedSnapshots.GetOrCapture(linkedSession.Cache, database.Workspace.Transactions.OverlayOf(linkedSession.Cache))
                        : null;
                    failure = null;
                    return new IndexNavigator(new PageSource(linkedSession.Cache, linkedSnap), linkedSession.Format, index, table.FirstPage);
                }
                return inner.OpenIndex(table, index, out failure);
            }
            failure = null;
            return new IndexNavigator(source, database.Format, index, table.FirstPage);
        }
    }

    /// <summary>
    /// Open a <see cref="SelectCursor"/> over <paramref name="plan"/> with the page-source and snapshot-view rules of
    /// <see cref="Open"/>; reused by <see cref="SelectRecordsetObject.Requery"/> and <see cref="SelectRecordsetObject.Clone"/>.
    /// On failure, disposes any snapshot view/overlay/linked scope it created and returns null with either
    /// <paramref name="viewRefusal"/> or <paramref name="failure"/>.
    /// </summary>
    internal static SelectCursor? OpenCursor(
        DatabaseObject database,
        BoundSelect plan,
        int recordsetType,
        bool singleTableRowSelect,
        bool hasOrderBy,
        IReadOnlyList<NativeVariant?>? values,
        out ReadView? snapshotView,
        out bool ownsSnapshotView,
        out PrivateOverlay? snapshotOverlay,
        out IDisposable? linkedSnapshotScope,
        out ISqlTempStore? tempStore,
        out SqlFailure? failure,
        out CallResult? viewRefusal,
        bool useReadOnlyFirstView = true,
        bool dynamicJoinOverlay = false,
        bool derived = false,
        bool allowRecordedDaoBigIntParameters = false)
    {
        tempStore = null;
        database.Session.RefreshConflictInvalidatedPages();
        if (database.Sql.HasLinkedTargetSessions)
        {
            foreach (ComDatabaseSession linkedSession in database.Sql.ActiveLinkedSessions)
            {
                linkedSession.RefreshConflictInvalidatedPages();
            }
        }
        snapshotView = null;
        ownsSnapshotView = true;
        snapshotOverlay = null;
        linkedSnapshotScope = null;
        viewRefusal = null;
        ResultKind kind = recordsetType switch
        {
            2 => ResultKind.Dynaset,
            4 => ResultKind.Snapshot,
            8 => ResultKind.ForwardOnly,
            _ => ResultKind.Snapshot,
        };
        bool primaryIsLinked = singleTableRowSelect
            && plan.Sources.Count == 1
            && plan.Sources[0].Table is { } pt
            && database.Sql.IsLinkedTargetTable(pt);
        bool hasAnyLinkedSessions = database.Sql.HasLinkedTargetSessions;
        LinkedSnapshotScope? linkedScope = null;
        ISqlDatabase scanDatabase;
        if (recordsetType == 2 && (singleTableRowSelect || dynamicJoinOverlay))
        {
            scanDatabase = new SelectSourceDatabase(database.Sql, database, new PageSource(database.Cache, database.Workspace.Transactions), dynamicOverlay: true, snapshotOverlay: null, linkedSnapshots: null);
        }
        else if (recordsetType == 4
            && singleTableRowSelect
            && !primaryIsLinked
            && hasOrderBy
            && useReadOnlyFirstView
            && database.ReadOnlyFirstView is { } staleRoView
            && database.Workspace.Transactions.Depth == 0
            && !ProjectsMemoOrOle(plan))
        {
            // W226: when ReadOnlyFirstView still matches the live committed serial with no linked sessions or active
            // overlay, defer PrivateOverlay creation until a peer write actually advances PublishedSerial (eliminating
            // per-open CreateOverlay + RowBinding.IsPageOwned TableDef re-decodes on qdf-param-loop-1000 while keeping
            // ReadOnlyFirstView owned by DatabaseObject).
            bool canDeferReadOnlyFirstOverlay = !hasAnyLinkedSessions
                && database.Cache.PublishedSerial == staleRoView.Serial
                && database.Workspace.Transactions.OverlayOf(database.Cache) is null
                && IsAllSimpleBaseColumns(plan.Columns, database.Format.Payload);
            if (canDeferReadOnlyFirstOverlay)
            {
                snapshotView = staleRoView;
                ownsSnapshotView = false;
                scanDatabase = database.Sql;
            }
            else
            {
                snapshotOverlay = database.Cache.CreateOverlay(EngineState.NextLocker(), staleRoView);
                if (hasAnyLinkedSessions)
                {
                    linkedScope = new LinkedSnapshotScope();
                    foreach (ComDatabaseSession linkedSession in database.Sql.ActiveLinkedSessions)
                    {
                        _ = linkedScope.TryCapture(linkedSession.Cache, database.Workspace.Transactions.OverlayOf(linkedSession.Cache), registerReadView: false, out _, out _);
                    }
                    linkedSnapshotScope = linkedScope;
                }
                scanDatabase = new SelectSourceDatabase(database.Sql, database, new PageSource(database.Cache, snapshotOverlay), dynamicOverlay: false, snapshotOverlay, linkedScope);
            }
        }
        else if ((recordsetType == 4
                || (recordsetType == 8
                    && !database.ReadOnly
                    && database.Profile.IsAce
                    && !derived
                    && plan.Predicate == SelectPredicate.All
                    && plan.Parameters.Count == 0))
            && singleTableRowSelect
            && !primaryIsLinked
            && hasOrderBy
            && database.Workspace.Transactions.Depth == 0
            && !ProjectsMemoOrOle(plan))
        {
            // evidence/r-fix-cat-txn/txn-view-readers-late (e1bba430ef.a1 calls b:91-95, b:109):
            // a depth-0 writable ACCDB single-table ORDER BY ForwardOnly (type 8) SELECT freezes its open-time
            // ReadView like a Snapshot so Move(0)/Fields keep pre-commit values until Requery() refreshes them.
            ViewResult registered = database.Cache.RegisterView();
            if (!registered.Succeeded)
            {
                viewRefusal = CallResult.Fail(Failure.NotModelled(
                    "NotModelled.Edit.SnapshotReadView",
                    "OpenRecordset snapshot ReadView registration failed: " + (registered.Detail ?? registered.Failure.ToString())));
                failure = null;
                return null;
            }
            snapshotView = registered.View!;
            // W225B: for local depth-0 simple base-column ORDER BY snapshots with no active overlay or linked sessions,
            // keep snapshotView registered (preserving COW pre-write pages at S0) and defer PrivateOverlay creation
            // until a concurrent write actually advances PublishedSerial, avoiding per-field TableDef re-decodes in
            // RowBinding.IsPageOwned on uncontested reads (qdf-param-loop-1000).
            bool canDeferSnapshotOverlay = recordsetType == 4
                && !hasAnyLinkedSessions
                && database.Workspace.Transactions.OverlayOf(database.Cache) is null
                && IsAllSimpleBaseColumns(plan.Columns, database.Format.Payload);
            if (canDeferSnapshotOverlay)
            {
                scanDatabase = database.Sql;
            }
            else
            {
                snapshotOverlay = database.Cache.CreateOverlay(EngineState.NextLocker(), snapshotView);
                if (hasAnyLinkedSessions)
                {
                    linkedScope = new LinkedSnapshotScope();
                    foreach (ComDatabaseSession linkedSession in database.Sql.ActiveLinkedSessions)
                    {
                        _ = linkedScope.TryCapture(linkedSession.Cache, database.Workspace.Transactions.OverlayOf(linkedSession.Cache), registerReadView: false, out _, out _);
                    }
                    linkedSnapshotScope = linkedScope;
                }
                scanDatabase = new SelectSourceDatabase(database.Sql, database, new PageSource(database.Cache, snapshotOverlay), dynamicOverlay: false, snapshotOverlay, linkedScope);
            }
        }
        else if (recordsetType is 4 or 8 && hasAnyLinkedSessions)
        {
            // BUG-CRB-072 item 2: freeze every linked session's PrivateOverlay (covering top-level tables,
            // UNION arms, derived tables, and subqueries) so snapshot/forward-only queries never expose
            // later mutable workspace transaction writes on linked backends.
            linkedScope = new LinkedSnapshotScope();
            bool registerLinkedReadView = recordsetType == 4
                && primaryIsLinked
                && hasOrderBy
                && database.Workspace.Transactions.Depth == 0
                && !ProjectsMemoOrOle(plan);
            if (registerLinkedReadView
                && plan.Sources[0].Table is { } primaryLinkedTable
                && database.Sql.TryGetLinkedTarget(primaryLinkedTable, out ComDatabaseSession? primaryLinkedSession, out _)
                && primaryLinkedSession is not null)
            {
                if (!linkedScope.TryCapture(primaryLinkedSession.Cache, database.Workspace.Transactions.OverlayOf(primaryLinkedSession.Cache), registerReadView: true, out ReadView? linkedView, out ViewResult failedView))
                {
                    linkedScope.Dispose();
                    viewRefusal = CallResult.Fail(Failure.NotModelled(
                        "NotModelled.Edit.SnapshotReadView",
                        "OpenRecordset linked snapshot ReadView registration failed: " + (failedView.Detail ?? failedView.Failure.ToString())));
                    failure = null;
                    return null;
                }
                snapshotView = linkedView;
            }
            foreach (ComDatabaseSession linkedSession in database.Sql.ActiveLinkedSessions)
            {
                _ = linkedScope.TryCapture(linkedSession.Cache, database.Workspace.Transactions.OverlayOf(linkedSession.Cache), registerReadView: false, out _, out _);
            }
            PrivateOverlay? localLive = database.Workspace.Transactions.OverlayOf(database.Cache);
            if (localLive is not null)
            {
                snapshotOverlay = LinkedSnapshotScope.FreezeOverlay(database.Cache, localLive, view: null);
            }
            linkedSnapshotScope = linkedScope;
            scanDatabase = new SelectSourceDatabase(database.Sql, database, new PageSource(database.Cache, snapshotOverlay), dynamicOverlay: false, snapshotOverlay, linkedScope);
        }
        else
        {
            scanDatabase = database.Sql;
        }
        bool linkedBigIntSource = plan.Sources.Count == 1
            && plan.Sources[0].Table is { } singleTable
            && database.Sql.IsLinkedTargetTable(singleTable);
        bool hasBigIntParameter = false;
        for (int i = 0; i < plan.Parameters.Count; i++)
        {
            if (plan.Parameters[i].DaoType == 19)
            {
                hasBigIntParameter = true;
                break;
            }
        }

        SelectCursor? cursor = null;
        try
        {
            if (hasBigIntParameter && allowRecordedDaoBigIntParameters && !linkedBigIntSource)
            {
                cursor = SelectCursor.Open(plan, scanDatabase, kind, values, out failure, derived: derived, allowRecordedDaoBigIntParameters: true);
            }
            else
            {
                // Gate 4 M-2: delegate PreparedPlanCache.GetOrCompileTemplate directly to SelectCursor.OpenCore so
                // Open-phase validations (3061 missing params, implicit aggregate params, union failures) run BEFORE
                // compiling/admitting any template, and host-bound queries never double-compile.
                bool usePlanCache = !derived && scanDatabase.PlanCache is not null && plan.HostContext is null;
                SqlExecutionOptions execOptions = database.Session.CreateOnDemandExecutionOptions(usePlanCache: usePlanCache);
                tempStore = execOptions.TempStore;
                cursor = SelectCursor.Open(plan, scanDatabase, kind, values, execOptions, out failure, derived: derived);
            }
        }
        catch
        {
            tempStore?.Dispose();
            tempStore = null;
            linkedScope?.Dispose();
            linkedSnapshotScope = null;
            snapshotOverlay?.Dispose();
            if (ownsSnapshotView)
            {
                snapshotView?.Dispose();
            }
            snapshotOverlay = null;
            snapshotView = null;
            ownsSnapshotView = false;
            throw;
        }
        if (cursor is null)
        {
            tempStore?.Dispose();
            tempStore = null;
            linkedScope?.Dispose();
            linkedSnapshotScope = null;
            snapshotOverlay?.Dispose();
            if (ownsSnapshotView)
            {
                snapshotView?.Dispose();
            }
            snapshotOverlay = null;
            snapshotView = null;
            ownsSnapshotView = false;
        }
        return cursor;
    }

    private static string[] CollectLocalSourceTableNames(SelectSyntax syntax)
    {
        List<string>? names = null;
        HashSet<string>? visited = null;
        CollectFromSelect(syntax, ref names, ref visited);
        return names is null ? [] : [.. names];

        static void CollectFromSelect(SelectSyntax s, ref List<string>? names, ref HashSet<string>? visited)
        {
            foreach (SourceSyntax src in s.From)
            {
                CollectFromSource(src, ref names, ref visited);
            }
            foreach (UnionArm arm in s.Unions)
            {
                CollectFromSelect(arm.Select, ref names, ref visited);
            }
        }

        static void CollectFromSource(SourceSyntax src, ref List<string>? names, ref HashSet<string>? visited)
        {
            switch (src)
            {
                case NamedSource named when string.IsNullOrEmpty(named.ExternalConnect):
                    if ((visited ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(named.Name))
                    {
                        (names ??= []).Add(named.Name);
                    }
                    break;
                case JoinSource join:
                    CollectFromSource(join.Left, ref names, ref visited);
                    CollectFromSource(join.Right, ref names, ref visited);
                    break;
                case SubquerySource sub:
                    CollectFromSelect(sub.Query, ref names, ref visited);
                    break;
            }
        }
    }

    private static CallResult? PrepareLocalSourceNamesForSelectOpen(DatabaseObject database, string[] localSourceTableNames, ref bool tableDefRefreshed, out ulong singleProbedTableDefPage)
    {
        singleProbedTableDefPage = 0;
        if (database.Exclusive || !database.Session.HasExternalLockFile || localSourceTableNames.Length == 0)
        {
            return null;
        }
        for (int i = 0; i < localSourceTableNames.Length; i++)
        {
            if (PrepareLocalSourceName(database, localSourceTableNames[i], ref tableDefRefreshed, out ulong probedPage) is { } fail)
            {
                return fail;
            }
            if (localSourceTableNames.Length == 1)
            {
                singleProbedTableDefPage = probedPage;
            }
        }
        return null;
    }

    private static CallResult? PrepareLocalSourcesForSelectOpen(DatabaseObject database, SelectSyntax syntax, ref bool tableDefRefreshed, out ulong singleProbedTableDefPage)
    {
        singleProbedTableDefPage = 0;
        if (database.Exclusive || !database.Session.HasExternalLockFile)
        {
            return null;
        }
        HashSet<string>? visitedNames = null;
        int probedCount = 0;
        ulong lastProbedPage = 0;
        CallResult? fail = PrepareSelectSyntaxSources(database, syntax, ref visitedNames, ref tableDefRefreshed, ref probedCount, ref lastProbedPage);
        if (fail is null && probedCount == 1)
        {
            singleProbedTableDefPage = lastProbedPage;
        }
        return fail;
    }

    private static CallResult? PrepareSelectSyntaxSources(DatabaseObject database, SelectSyntax syntax, ref HashSet<string>? visitedNames, ref bool tableDefRefreshed, ref int probedCount, ref ulong lastProbedPage)
    {
        foreach (SourceSyntax source in syntax.From)
        {
            if (PrepareSourceSyntax(database, source, ref visitedNames, ref tableDefRefreshed, ref probedCount, ref lastProbedPage) is { } fail)
            {
                return fail;
            }
        }
        foreach (UnionArm arm in syntax.Unions)
        {
            if (PrepareSelectSyntaxSources(database, arm.Select, ref visitedNames, ref tableDefRefreshed, ref probedCount, ref lastProbedPage) is { } fail)
            {
                return fail;
            }
        }
        return null;
    }

    private static CallResult? PrepareSourceSyntax(DatabaseObject database, SourceSyntax source, ref HashSet<string>? visitedNames, ref bool tableDefRefreshed, ref int probedCount, ref ulong lastProbedPage)
    {
        switch (source)
        {
            case NamedSource named when string.IsNullOrEmpty(named.ExternalConnect):
                if (!(visitedNames ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(named.Name))
                {
                    return null;
                }
                CallResult? res = PrepareLocalSourceName(database, named.Name, ref tableDefRefreshed, out ulong probedPage);
                if (res is null && probedPage != 0)
                {
                    probedCount++;
                    lastProbedPage = probedPage;
                }
                return res;
            case JoinSource join:
                return PrepareSourceSyntax(database, join.Left, ref visitedNames, ref tableDefRefreshed, ref probedCount, ref lastProbedPage)
                    ?? PrepareSourceSyntax(database, join.Right, ref visitedNames, ref tableDefRefreshed, ref probedCount, ref lastProbedPage);
            case SubquerySource sub:
                return PrepareSelectSyntaxSources(database, sub.Query, ref visitedNames, ref tableDefRefreshed, ref probedCount, ref lastProbedPage);
            default:
                return null;
        }
    }

    private static CallResult? PrepareLocalSourceName(DatabaseObject database, string name, ref bool tableDefRefreshed, out ulong probedTableDefPage)
    {
        probedTableDefPage = 0;
        CatalogEntry? entry = null;
        if (database.Catalog.TablesContainer is int container)
        {
            IReadOnlyList<CatalogEntry> localTables = database.Catalog.EntriesOfType(database.Format.Catalog.LocalTableType);
            for (int i = 0; i < localTables.Count; i++)
            {
                CatalogEntry candidate = localTables[i];
                if (candidate.ParentId == container && string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    entry = candidate;
                    break;
                }
            }
        }
        if (entry is null || entry.Id <= 0 || (entry.Flags & TableDefObject.SystemObjectFlag) != 0)
        {
            return null;
        }
        if (!database.Session.TryProbeExternalTableNotExclusivelyLocked((ulong)(uint)entry.Id, database.Engine.LockWait, out string exclUser, out string exclMachine))
        {
            return database.Fail(3261, DaoErrors.TableExclusivelyLockedByUser(entry.Name, exclUser, exclMachine));
        }
        probedTableDefPage = (ulong)(uint)entry.Id;
        if (!database.ReadOnly && database.Workspace.Transactions.Depth == 0 && database.SharedHold(entry.Name) == TableHold.None)
        {
            if (database.Session.RefreshTableDefForOpen((uint)entry.Id, entry.Name, out bool tableDefMissing))
            {
                tableDefRefreshed = true;
                database.ForgetSqlCache();
            }
            if (tableDefMissing)
            {
                return database.Fail(3011, DaoErrors.ObjectNotFound(entry.Name));
            }
        }
        return null;
    }
}

/// <summary>
/// An action or DDL statement through DAO (W-07/actions, W-07/native-metadata-write; II-11 §§22-28): Database.Execute of
/// SQL text or of a saved query's name, and QueryDef.Execute. The SQL layer's <see cref="ActionExecutor"/> runs it over
/// the Database's <see cref="DatabaseSql"/>; its ACE errors are published from the calling object (DAO.Database or
/// DAO.QueryDef: r-cat-1b/qd-execute-param-action), its named refusals stay named.
/// </summary>
internal static class ActionRoute
{
    /// <summary>Run <paramref name="sql"/>; <paramref name="recordsAffected"/> tracks the caller's RecordsAffected.</summary>
    public static CallResult Execute(DatabaseObject database, DaoObject caller, string sql, int options, IReadOnlyList<NativeVariant?>? values, ActionErrorSource source, ref RecordsAffectedState recordsAffected) =>
        ExecuteCore(database, caller, sql, preParsed: null, options, values, source, ref recordsAffected);

    private static CallResult ExecuteCore(DatabaseObject database, DaoObject caller, string sql, ActionSyntax? preParsed, int options, IReadOnlyList<NativeVariant?>? values, ActionErrorSource source, ref RecordsAffectedState recordsAffected)
    {
        if (database.SchemaFailure is { } stale)
        {
            preParsed?.Dispose();
            return CallResult.Fail(Failure.NotImplemented("Execute after a catalog change whose catalog cannot be read: " + stale));
        }
        bool ddl = DdlParser.IsDdlLeadingKeyword(sql);
        if (InheritedRefusal(database, sql, ddl, options, source) is { } inheritedRefused)
        {
            preParsed?.Dispose();
            return inheritedRefused;
        }
        // Wave 23A: parse each DDL statement once into a parser-owned DdlParseResult and share it across refusal
        // checks, lock planning, and execution.
        DdlParseResult? ddlParse = null;
        DdlStatement? ddlParsed = null;
        if (ddl)
        {
            ddlParse = DdlParser.ParseResult(sql, allowAdoCheck: source == ActionErrorSource.Ado);
            ddlParsed = ddlParse.Statement;
            if (database.DdlRefusal(ddlParse) is { } refused)
            {
                preParsed?.Dispose();
                return CallResult.Fail(refused);
            }
        }
        List<ulong>? externalDdlPages = null;
        if (ddl)
        {
            database.RefreshIfExternalOsWrite();
            bool isMissingDropTable = ddlParsed is DropTableStatement { TableNames.Count: 1 } drop
                && database.Sql.Table(drop.TableNames[0]) is null;
            if (!isMissingDropTable && database.HasPendingExternalCatalogWrites())
            {
                if (database.Profile.Format == FileFormat.Jet4)
                {
                    // r-q62-ready-gate/cross-session-refresh-cache-idle8-accdb calls 114-126: on Jet 4 MDB, DAO DDL after
                    // an in-process ADO DDL refreshes external catalog writes immediately without DBEngine.Idle(8).
                    database.RefreshFromDisk();
                }
                else
                {
                    preParsed?.Dispose();
                    return CallResult.Fail(Failure.NotModelled(
                        "NotModelled.CrossSessionDdlStaleCatalog",
                        "DDL on a DAO Database whose catalog pages were modified by another in-process session without DBEngine.Idle(dbRefreshCache) is not recorded"));
                }
            }
            if (!database.ReadOnly && database.Session.HasExternalLockFile)
            {
                HashSet<ulong>? lockedTableDefs = null;
                foreach (string targetTable in DatabaseObject.DdlTargets(ddlParsed))
                {
                    // Own-session holds stay on the normal DAO 3211 path
                    // (evidence/r-q96-ready-gate/lock-multiprocess-laccdb-conflicts-and-timeouts-accdb-mdb 95ab69ba01.a1 calls b:39, b:109;
                    // evidence/r-lock-3-4-txn/write-ddl-vs-open-transaction bc9e5dc345.a1 calls 13, 18).
                    if (database.SharedHold(targetTable) == TableHold.Locked)
                    {
                        continue;
                    }
                    CatalogEntry? targetEntry = database.Catalog.LocalTables(database.Format)
                        .FirstOrDefault(e => string.Equals(e.Name, targetTable, StringComparison.OrdinalIgnoreCase));
                    if (targetEntry is null || targetEntry.Id <= 0)
                    {
                        continue;
                    }
                    ulong tableDefPage = (ulong)(uint)targetEntry.Id;
                    if (!(lockedTableDefs ??= []).Add(tableDefPage))
                    {
                        continue;
                    }
                    if (!database.Session.TryAcquireExternalTableExclusiveLock(tableDefPage, database.Engine.LockWait, out bool acquiredDdlLock, out string holderUser, out string holderMachine))
                    {
                        if (externalDdlPages is not null)
                        {
                            for (int gi = externalDdlPages.Count - 1; gi >= 0; gi--)
                            {
                                database.Session.ReleaseExternalTableExclusiveLock(externalDdlPages[gi]);
                            }
                        }
                        preParsed?.Dispose();
                        recordsAffected.Fail();
                        if (ReferenceEquals(caller, database))
                        {
                            database.ClearDdlRecordsAffectedOverride();
                        }
                        // evidence/r-q104-ready-gate/lock-xproc-compact-and-ddl-under-ado-accdb-mdb (41c3afcc2c.a1 calls a:70-72, a:193-195):
                        // cross-process DAO DDL against a table held by an ADO server cursor ("Admin" lockfile slot) fails
                        // DAO 3211 ("already in use by another person or process"), whereas DAO peer holders ("admin") fail 3262.
                        if (string.Equals(holderUser, "Admin", StringComparison.Ordinal))
                        {
                            return caller.Fail(3211, SqlMessages.TableInUse(targetEntry.Name));
                        }
                        return caller.Fail(3262, DaoErrors.TableLockedByUser(targetEntry.Name, holderUser, holderMachine));
                    }
                    if (acquiredDdlLock)
                    {
                        (externalDdlPages ??= []).Add(tableDefPage);
                    }
                    database.RefreshTableBeforeWrite(targetEntry.Name);
                }
            }
            if (!database.ReadOnly && database.FlushPendingDeferredTableDefForExecute() is { } ddlDeferredOpen)
            {
                if (externalDdlPages is not null)
                {
                    for (int gi = externalDdlPages.Count - 1; gi >= 0; gi--)
                    {
                        database.Session.ReleaseExternalTableExclusiveLock(externalDdlPages[gi]);
                    }
                }
                preParsed?.Dispose();
                return ddlDeferredOpen;
            }
            database.RefreshBeforeWrite(allPages: false);
        }
        ActionOutcome outcome = default;
        try
        {
            int nul = sql.IndexOf('\0', StringComparison.Ordinal);
            int effectiveLength = nul >= 0 ? nul : sql.Length;
            if (!ddl && (preParsed is not null || (effectiveLength <= 65000 && ActionParser.IsSqlStatement(sql))))
            {
                SqlFailure? parseFailure = null;
                ActionSyntax? syntax = preParsed ?? ActionParser.Parse(sql, out parseFailure);
                if (syntax is null)
                {
                    if (source == ActionErrorSource.Database
                        && (database.Profile.IsAce || database.Profile.Format == FileFormat.Jet4)
                        && !database.ReadOnly
                        && options is 0 or 128
                        && parseFailure!.NotModelled is "NotModelled.ExternalDatabaseAction" or "NotModelled.ExternalSource" or "NotModelled.ExternalDatabase"
                        && ExternalInClauseRoute.TryExecute(database, caller, sql, options, ref recordsAffected) is { } externalResult)
                    {
                        return externalResult;
                    }
                    return Published(database, caller, ActionOutcome.Fail(parseFailure!), source, options, isInsertValues: false, ref recordsAffected);
                }
                bool isPkEqualityUpdate = syntax.Kind == ActionKind.Update
                    && syntax.UpdateFrom is null
                    && IsSingleRowPrimaryKeyEqualityWhere(database, syntax.TargetName, syntax.Where);
                if (isPkEqualityUpdate)
                {
                    database.RefreshTablePagesBeforeWrite(syntax.TargetName, targetDataPages: null, refreshExternalDataPages: false, retireEditContext: true);
                }
                else
                {
                    database.RefreshTableBeforeWrite(syntax.TargetName);
                }
                if (DenySyntaxLockRefusal(database, caller, syntax) is { } lockRefusal)
                {
                    syntax.Dispose();
                    recordsAffected.Fail();
                    if (ReferenceEquals(caller, database))
                    {
                        database.ClearDdlRecordsAffectedOverride();
                    }
                    return lockRefusal;
                }
                database.Sql.ClearLastLinkedError();
                BoundAction? plan = BoundAction.Bind(syntax, database.Sql, out SqlFailure? bindFailure, hostContext: database.EffectiveHostContext);
                if (plan is null)
                {
                    outcome = ActionOutcome.Fail(bindFailure!);
                }
                else
                {
                    using (plan)
                    {
                        if (DenyPlanLockRefusal(database, caller, plan) is { } boundLockRefusal)
                        {
                            recordsAffected.Fail();
                            if (ReferenceEquals(caller, database))
                            {
                                database.ClearDdlRecordsAffectedOverride();
                            }
                            return boundLockRefusal;
                        }
                        if (ExternalTableDenyRefusal(database, caller, plan) is { } externalTableRefusal)
                        {
                            recordsAffected.Fail();
                            if (ReferenceEquals(caller, database))
                            {
                                database.ClearDdlRecordsAffectedOverride();
                            }
                            return externalTableRefusal;
                        }
                        if (!database.ReadOnly && database.FlushPendingDeferredTableDefForExecute() is { } dmlDeferredOpen)
                        {
                            return dmlDeferredOpen;
                        }
                        if (!TryPrepareUpdateLocks(database, caller, plan, options, values, isPkEqualityUpdate, ref recordsAffected, out List<ulong>? externalUpdatePages, out List<ulong>? txnUpdatePages, out CallResult? updateLockFailure))
                        {
                            return updateLockFailure!.Value;
                        }
                        bool trackNewlyResidentTailPages = isPkEqualityUpdate
                            && database.Session.HasExternalLockFile
                            && !database.Sql.IsLinkedTargetTable(plan.TargetTable)
                            && externalUpdatePages is { Count: > 0 };
                        ulong pageCountBefore = trackNewlyResidentTailPages ? database.PageCount : 0;
                        PageCache.ResidentAdmissionScope admissionScope = default;
                        int allocatedTrackStart = 0;
                        bool admissionTrackingStarted = false;
                        bool allocatedTrackingStarted = false;
                        bool executedOk = false;
                        try
                        {
                            if (trackNewlyResidentTailPages)
                            {
                                admissionScope = database.Cache.BeginAdmissionTracking();
                                admissionTrackingStarted = true;
                                allocatedTrackStart = database.Workspace.Transactions.BeginAllocatedPageTracking();
                                allocatedTrackingStarted = true;
                            }
                            outcome = ActionExecutor.Execute(plan, database.Sql, options, values, source);
                            executedOk = outcome.Failure is null;
                        }
                        finally
                        {
                            try
                            {
                                List<ulong>? newlyAdmitted = admissionTrackingStarted
                                    ? database.Cache.EndAdmissionTrackingAndCollect(admissionScope, collect: executedOk, excludedPages: externalUpdatePages)
                                    : null;
                                HashSet<ulong>? allocatedPages = allocatedTrackingStarted
                                    ? database.Workspace.Transactions.EndAllocatedPageTracking(database.Cache, allocatedTrackStart, collect: executedOk && newlyAdmitted is { Count: > 0 })
                                    : null;
                                if (executedOk && newlyAdmitted is { Count: > 0 })
                                {
                                    EvictNewlyResidentTableTailPagesBestEffort(database, plan.TargetTable, newlyAdmitted, pageCountBefore, allocatedPages);
                                }
                            }
                            finally
                            {
                                SettleUpdateExternalLocks(database, externalUpdatePages, txnUpdatePages, succeeded: executedOk);
                                if (!executedOk && outcome.Failure is { Number: 3035 } && externalUpdatePages is { Count: > 0 })
                                {
                                    // R-LOCK-4 WRITE-PROMOTE (evidence/r-lock-3-4-txn/write-promote-bulk-update cdad26b040.a1
                                    // calls a:21, b:27, a:28, a:32-33): when bulk UPDATE fails DAO 3035 (dbMaxLocksPerFile),
                                    // evict clean frames scanned by TryPrepareUpdateLocks so a peer's subsequent committed
                                    // UPDATE on the released pages is read fresh after Rollback instead of stale cache.
                                    database.Cache.EvictUnpinnedCleanFramesIfNoActiveViews(externalUpdatePages);
                                }
                            }
                        }
                        if (outcome.Failure is null
                            && outcome.RecordsAffected > 0
                            && database.Workspace.Transactions.Depth > 0
                            && !database.Sql.IsLinkedTargetTable(plan.TargetTable)
                            && plan.TargetTable.FirstPage > 0)
                        {
                            database.Workspace.TrackTxnDmlTableHold(database.Session, plan.TargetTable.FirstPage);
                        }
                    }
                }
            }
            else
            {
                preParsed?.Dispose();
                database.Sql.ClearLastLinkedError();
                outcome = ddlParse is not null
                    ? ActionExecutor.Execute(ddlParse, database.Sql, options, source)
                    : ActionExecutor.Execute(sql, database.Sql, options, values, source);
            }
            if (ddl && outcome.Failure is null && database.Workspace.Transactions.Depth > 0)
            {
                if (externalDdlPages is { Count: > 0 })
                {
                    foreach (ulong lockedPage in externalDdlPages)
                    {
                        database.Workspace.TrackTxnDdlTableLock(database.Session, lockedPage, holdsExternalExclusiveLock: true);
                    }
                    externalDdlPages.Clear();
                }
                else
                {
                    foreach (string targetTable in DatabaseObject.DdlTargets(ddlParsed))
                    {
                        if (database.Catalog.LocalTables(database.Format)
                            .FirstOrDefault(e => string.Equals(e.Name, targetTable, StringComparison.OrdinalIgnoreCase)) is { Id: > 0 } targetEntry)
                        {
                            database.Workspace.TrackTxnDdlTableLock(database.Session, (ulong)(uint)targetEntry.Id, holdsExternalExclusiveLock: false);
                        }
                    }
                }
                if (ddlParsed is CreateTableStatement createdStmt
                    && database.Catalog.LocalTables(database.Format)
                        .FirstOrDefault(e => string.Equals(e.Name, createdStmt.TableName, StringComparison.OrdinalIgnoreCase)) is { Id: > 0 } createdEntry)
                {
                    database.Workspace.TrackTxnDdlTableLock(database.Session, (ulong)(uint)createdEntry.Id, holdsExternalExclusiveLock: false);
                }
            }
        }
        finally
        {
            if (externalDdlPages is not null)
            {
                for (int gi = externalDdlPages.Count - 1; gi >= 0; gi--)
                {
                    database.Session.ReleaseExternalTableExclusiveLock(externalDdlPages[gi]);
                }
            }
        }
        bool isRecordedInsertValuesAlone = !ddl && IsInsertValues(sql);
        if (ddl
            && source == ActionErrorSource.Database
            && database.Profile.IsAce
            && database.Workspace.Transactions.Depth == 0
            && options == 0
            && outcome.Failure is { IsNotModelled: true, NotModelled: "NotModelled.DdlTableInUsePrecedence" } tableInUseFailure
            && tableInUseFailure.Message.Contains("in ALTER TABLE (AddColumnsAlterAction)", StringComparison.Ordinal)
            && DdlParser.Parse(sql, out _) is AlterTableStatement { Action: AddColumnsAlterAction { Columns.Count: 1 } addCols } alterAdd
            && addCols.Columns[0] is { Constraints.Count: 0, Nullability: DdlNullability.Unspecified, WithCompression: false, DefaultExpression: null })
        {
            // r-str-ado-act/str-schema-change call 9: single-column ALTER TABLE ADD COLUMN on ACCDB depth 0 (options 0)
            // while a SELECT dynaset on the table is open fails 3211 from DAO.Database without IErrorInfo.
            recordsAffected.Fail();
            database.ClearDdlRecordsAffectedOverride();
            return caller.Fail(3211, SqlMessages.TableInUse(alterAdd.TableName));
        }
        if (ddl
            && source == ActionErrorSource.Database
            && !database.Exclusive
            && (database.Profile.IsAce || database.Profile.Format == FileFormat.Jet4)
            && database.Workspace.Transactions.Depth == 0
            && options == 128
            && outcome.Failure is { IsNotModelled: true, NotModelled: "NotModelled.DdlTableInUsePrecedence" } dropIndexedInUseFailure
            && dropIndexedInUseFailure.Message.Contains("meets ALTER TABLE error (3280)", StringComparison.Ordinal)
            && ddlParsed is AlterTableStatement { Action: DropColumnsAlterAction { ColumnNames.Count: 1 } } alterDropIndexed
            && (database.Profile.IsAce || database.HasTableTypeHold(alterDropIndexed.TableName)))
        {
            // evidence/r-q102-ready-gate/ddl-txn-overlay-inuse-and-draft-props-accdb-mdb (6ca1ce97e1.a1 calls 120, 131, 141, 277):
            // on a shared open at depth 0 (dbFailOnError=128), holding table-type (1), dynaset (2), or SELECT snapshot (4)
            // on ACCDB—or table-type (1) on Jet 4 MDB—fails ALTER TABLE DROP COLUMN of an indexed column with 3211 strictly before 3280.
            recordsAffected.Fail();
            database.ClearDdlRecordsAffectedOverride();
            return caller.Fail(3211, SqlMessages.TableInUse(alterDropIndexed.TableName));
        }
        if (source == ActionErrorSource.Database
            && outcome.Failure is { IsNotModelled: true, NotModelled: "NotModelled.ExecuteOptions" }
            && options > 0
            && (options & ~0x0FFF) != 0)
        {
            // r-err-1b/arg-execute-options-99999 calls 7, 15: Database.Execute with Options bits outside
            // DAO.RecordsetOptionEnum (0x0FFF) fails DAO 3001 ("Invalid argument.") from DAO.Database without IErrorInfo.
            recordsAffected.Fail();
            database.ClearDdlRecordsAffectedOverride();
            return caller.Fail(3001, DaoErrors.InvalidArgument);
        }
        if (outcome.Failure is { } actionFail && SelectRoute.TryLinkedTargetFailure(database, actionFail, caller) is { } linkedRefusal)
        {
            recordsAffected.Fail();
            if (ReferenceEquals(caller, database))
            {
                database.ClearDdlRecordsAffectedOverride();
            }
            return linkedRefusal;
        }
        return Published(database, caller, outcome, source, options, isRecordedInsertValuesAlone, ref recordsAffected);
    }

    private static bool IsSingleRowPrimaryKeyEqualityWhere(DatabaseObject database, string targetTableName, Fragment? where)
    {
        if (where?.Syntax.Root is not { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Equal, Left: { } left, Right: { } right })
        {
            return false;
        }
        CatalogEntry? entry = database.Catalog.LocalTables(database.Format)
            .FirstOrDefault(e => string.Equals(e.Name, targetTableName, StringComparison.OrdinalIgnoreCase));
        if (entry is null || database.Definition(entry, out _) is not { } table)
        {
            return false;
        }
        byte pkType = FormatDescriptor.Jet4Family.IndexDescriptor.PrimaryKeyType;
        LogicalIndex? pkLogical = null;
        foreach (LogicalIndex li in table.LogicalIndexes)
        {
            if (li.IndexType == pkType)
            {
                if (pkLogical is not null)
                {
                    return false;
                }
                pkLogical = li;
            }
        }
        if (pkLogical is null)
        {
            return false;
        }
        PhysicalIndex? pkPhysical = table.PhysicalIndexes.FirstOrDefault(p => p.Number == pkLogical.PhysicalNumber);
        if (pkPhysical is not { Columns.Count: 1 })
        {
            return false;
        }
        ColumnDescriptor? pkCol = table.Columns.FirstOrDefault(c => c.PhysicalNumber == pkPhysical.Columns[0].PhysicalNumber);
        if (pkCol is null)
        {
            return false;
        }
        string pkName = pkCol.Name;
        static bool IsNonNullLiteral(SyntaxNode node) =>
            node.Kind == SyntaxKind.Literal && node.Value.Type != VarType.Null;
        static bool MatchesPk(SyntaxNode node, string pkColName) =>
            node.Kind == SyntaxKind.Name && string.Equals(node.Text, pkColName, StringComparison.OrdinalIgnoreCase);
        return (MatchesPk(left, pkName) && IsNonNullLiteral(right))
            || (MatchesPk(right, pkName) && IsNonNullLiteral(left));
    }

    /// <summary>
    /// O(log N) indexed target-page resolution for <see cref="TryPrepareUpdateLocks"/> when <c>plan.Where</c> is a pure
    /// integral equality against a leading non-<c>IgnoreNulls</c> LONG index column (COM-04 / SQL-11; W-01/perf Wave 8).
    /// Returns <see langword="true"/> when the index seek resolved target pages (or <paramref name="deferToExecutor"/>
    /// requested deferring a predicate failure); returns <see langword="false"/> to fall back to the cursor scan.
    /// </summary>
    private static bool TryCollectIndexedUpdateTargetPages(
        DatabaseObject database,
        BoundAction plan,
        IReadOnlyList<NativeVariant?>? values,
        bool stopAtFirstMatch,
        HashSet<ulong> targetPages,
        out bool deferToExecutor)
    {
        deferToExecutor = false;
        const int parameterSlot0 = 1 << 20; // Matches CalcDb.Sql.BoundSelect.ParameterSlot0.
        int paramCount = values?.Count ?? 0;
        if (plan.Where is null
            || !plan.Where.TryGetSimpleFieldConstantOrParamEquality(
                parameterSlot0,
                parameterSlot0 + paramCount,
                out ColumnBinding eqField,
                out NativeVariant constVal,
                out int paramIdx,
                out bool isConstant,
                out bool rhsDeclaredIntegral)
            || eqField.Source != 0
            || eqField.Column is not { TypeCode: NativeTypes.Long, CalculatedResultType: null })
        {
            return false;
        }
        NativeVariant rhs;
        if (isConstant)
        {
            rhs = constVal;
        }
        else if (values is not null && (uint)paramIdx < (uint)values.Count && values[paramIdx] is { } pVal)
        {
            rhs = pVal;
        }
        else
        {
            return false;
        }
        if (rhs.Vt != (ushort)VarType.I4
            && !((isConstant || rhsDeclaredIntegral) && rhs.Vt is (ushort)VarType.I2 or (ushort)VarType.UI1))
        {
            return false;
        }
        int keyVal = rhs.Vt == (ushort)VarType.I4
            ? (int)rhs.Int64
            : rhs.Vt == (ushort)VarType.I2
                ? (short)rhs.Int64
                : (byte)rhs.Int64;

        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
        PhysicalIndex? bestPi = null;
        bool bestIsUniqueSingle = false;
        foreach (PhysicalIndex pi in plan.TargetTable.PhysicalIndexes)
        {
            if (pi.Columns.Count > 0
                && pi.Columns[0].PhysicalNumber == eqField.Column.PhysicalNumber
                && !pi.IgnoreNulls(idxRules))
            {
                bool isUniqueSingle = pi.Columns.Count == 1 && pi.Unique(idxRules);
                if (bestPi is null
                    || (isUniqueSingle && !bestIsUniqueSingle)
                    || (isUniqueSingle == bestIsUniqueSingle && pi.Columns.Count < bestPi.Columns.Count))
                {
                    bestPi = pi;
                    bestIsUniqueSingle = isUniqueSingle;
                }
            }
        }
        if (bestPi is null
            || IndexKeys.CodecFor(eqField.Column, out _, bestPi.Columns[0].Ascending) is not { } longCodec)
        {
            return false;
        }
        // Preserve ACE 16 forward-scan cache warming in shared bulk UPDATEs (write-promote-bulk-update)
        // and explicit shared transactions (evidence/r-lock-3-4-txn/txn-local-xproc-far-row e904f2552d.a1).
        if (database.Session.HasExternalLockFile
            && (!stopAtFirstMatch || database.Workspace.Transactions.Depth > 0))
        {
            return false;
        }
        IndexNavigator? nav = database.Sql.OpenIndex(plan.TargetTable, bestPi, out string? indexFail);
        if (indexFail is not null || nav is null)
        {
            return false;
        }
        Span<byte> keyBuf = stackalloc byte[16];
        if (!IndexKeys.TryWriteField(keyBuf, longCodec, bestPi.Columns[0].Ascending, new KeyValue(KeyValueKind.Integer, Integer: keyVal), out int keyLen))
        {
            return false;
        }
        const int MaxIndexedLockCandidates = 65_536;
        ReadOnlySpan<byte> prefix = keyBuf[..keyLen];
        List<RowId> hits = [];
        if (!nav.TryCollectPrefix(prefix, hits, exactKey: false, excludeSelf: null, stopAfterFirst: false, MaxIndexedLockCandidates, out _, out bool exceededLockLimit)
            || exceededLockLimit)
        {
            return false;
        }
        if (hits.Count == 0)
        {
            return true;
        }
        using RowReader? reader = database.Sql.OpenRows(plan.TargetTable, out _);
        if (reader is null)
        {
            return false;
        }
        var rowAdapter = new UpdatePredicateRow(reader, values);
        using ExpressionEvaluator whereEval = plan.Where.CreateEvaluator();
        for (int i = 0; i < hits.Count; i++)
        {
            RowId rowId = hits[i];
            reader.Position(rowId);
            RowTest verdict = whereEval.Test(rowAdapter);
            if (verdict == RowTest.Failed)
            {
                if (!whereEval.LastFailure!.IsNotModelled && whereEval.LastFailure.Number == 3167)
                {
                    continue;
                }
                deferToExecutor = true;
                return true;
            }
            if (verdict == RowTest.Match)
            {
                targetPages.Add(rowId.Page);
                if (stopAtFirstMatch)
                {
                    break;
                }
            }
        }
        return true;
    }

    private static bool TryPrepareUpdateLocks(
        DatabaseObject database,
        DaoObject caller,
        BoundAction plan,
        int options,
        IReadOnlyList<NativeVariant?>? values,
        bool stopAtFirstMatch,
        ref RecordsAffectedState recordsAffected,
        out List<ulong>? acquiredPages,
        out List<ulong>? trackedTxnPages,
        out CallResult? failure)
    {
        acquiredPages = null;
        trackedTxnPages = null;
        failure = null;
        if (database.ReadOnly
            || plan.Kind != ActionKind.Update
            || plan.UpdateSelect is not null
            || options is not (0 or 128)
            || database.Sql.IsLinkedTargetTable(plan.TargetTable))
        {
            return true;
        }
        if (plan.Parameters.Count > 0 && (values is null || values.Count < plan.Parameters.Count))
        {
            return true;
        }

        bool inTxn = database.Workspace.Transactions.Depth > 0;
        bool checkExternalLocks = database.Session.HasExternalLockFile;
        if (!checkExternalLocks && !inTxn)
        {
            return true;
        }

        HashSet<ulong> targetPages = [];
        for (int pass = 0; pass < 2; pass++)
        {
            bool resolvedByIndex = false;
            if (TryCollectIndexedUpdateTargetPages(database, plan, values, stopAtFirstMatch, targetPages, out bool deferToExecutor))
            {
                if (deferToExecutor)
                {
                    return true;
                }
                resolvedByIndex = true;
            }

            if (!resolvedByIndex)
            {
                using TableCursor? cursor = database.Sql.OpenCursor(plan.TargetTable, out _);
                if (cursor is null)
                {
                    return true;
                }
                UpdatePredicateRow? rowAdapter = plan.Where is not null ? new UpdatePredicateRow(cursor, values) : null;
                using ExpressionEvaluator? whereEval = plan.Where?.CreateEvaluator();
                for (MoveOutcome step = cursor.MoveFirst(); step == MoveOutcome.Moved; step = cursor.MoveNext())
                {
                    if (whereEval is not null)
                    {
                        RowTest verdict = whereEval.Test(rowAdapter!);
                        if (verdict == RowTest.Failed)
                        {
                            if (!whereEval.LastFailure!.IsNotModelled && whereEval.LastFailure.Number == 3167)
                            {
                                continue;
                            }
                            // Defer expression/subquery failures to ActionExecutor.Execute.
                            return true;
                        }
                        if (verdict == RowTest.NoMatch)
                        {
                            continue;
                        }
                    }
                    if (cursor.CurrentRow is { } current)
                    {
                        targetPages.Add(current.Page);
                        if (stopAtFirstMatch)
                        {
                            break;
                        }
                    }
                }
            }
            if (targetPages.Count > 0 || !stopAtFirstMatch || !checkExternalLocks || pass > 0)
            {
                break;
            }
            // Unique PK row was not found in cached pages: refresh all data pages of the target table once in case
            // another process inserted or rekeyed the matching row.
            database.RefreshTableBeforeWrite(plan.TargetName);
        }

        if (targetPages.Count == 0)
        {
            return true;
        }

        if (inTxn)
        {
            trackedTxnPages = [.. targetPages];
        }

        if (!checkExternalLocks)
        {
            return true;
        }

        List<ulong> sortedPages = [.. targetPages];
        sortedPages.Sort();
        List<ulong> held = new(sortedPages.Count);
        List<ulong>? lockedPages = null;
        for (int pi = 0; pi < sortedPages.Count; pi++)
        {
            ulong page = sortedPages[pi];
            if (database.Session.IsExternalPageLockHeldInProcessByOther(page, EngineKind.Ado))
            {
                for (int i = held.Count - 1; i >= 0; i--)
                {
                    database.Session.ReleaseExternalPageLock(held[i]);
                }
                return true;
            }
            if (!database.Session.TryAcquireExternalPageLock(page, database.Engine.LockWait, out string holderUser, out string holderMachine, out ExternalPageLockConflict pageConflict))
            {
                if (database.Session.IsExternalPageLockHeldInProcessByOther(page, EngineKind.Ado))
                {
                    for (int i = held.Count - 1; i >= 0; i--)
                    {
                        database.Session.ReleaseExternalPageLock(held[i]);
                    }
                    return true;
                }
                if ((options & 128) != 0)
                {
                    for (int i = held.Count - 1; i >= 0; i--)
                    {
                        database.Session.ReleaseExternalPageLock(held[i]);
                    }
                    recordsAffected.Fail();
                    if (ReferenceEquals(caller, database))
                    {
                        database.ClearDdlRecordsAffectedOverride();
                    }
                    // evidence/r-q96-ready-gate/lock-multiprocess-laccdb-conflicts-and-timeouts-accdb-mdb (95ab69ba01.a1 calls b:20, b:90):
                    // Execute("UPDATE ...", dbFailOnError) on an externally page-locked page fails DAO 3260 from DAO.Database;
                    // evidence/r-lock-3-4-txn/write-timing-ado-lock-mode-row (7d99a0f7bf.a1 calls b:6, b:11):
                    // against a peer row-level lock (ADO Database Locking Mode = 1), it fails DAO 3218 ("Could not update; currently locked.");
                    // evidence/r-q101-ready-gate/lock-xproc-recordcount-and-optimistic-partial-accdb-mdb (0694cf44ba.a1 calls a:105, a:225):
                    // multi-page bulk UPDATE with dbFailOnError=128 fails 3260 with RecordsAffected=0 leaving all pages unchanged.
                    failure = pageConflict == ExternalPageLockConflict.RowLocked
                        ? caller.Fail(3218, DaoErrors.RecordLocked)
                        : caller.Fail(3260, DaoErrors.RecordLockedByUser(holderUser, holderMachine));
                    return false;
                }
                (lockedPages ??= []).Add(page);
                continue;
            }
            held.Add(page);
        }

        if (lockedPages is { Count: > 0 })
        {
            // evidence/r-lock-3-4-txn/txn-stmt-blocked-in-txn (3f3c4fb253.a1 calls b:12-16),
            // evidence/r-lock-3-4-txn/txn-stmt-blocked-no-scope (11dfd6e300.a1 calls b:11-15), and
            // evidence/r-q101-ready-gate/lock-xproc-recordcount-and-optimistic-partial-accdb-mdb (0694cf44ba.a1 calls a:111-114, a:231-234):
            // on ACCDB and Jet 4 MDB, non-dbFailOnError Database.Execute("UPDATE ...") skips externally OS-locked pages
            // without error: all-locked returns RecordsAffected=0 with Errors unchanged; at depth 0, mixed unlocked + locked
            // pages update the unlocked pages and skip the locked pages. Explicit-transaction mixed partial skipping and
            // QueryDef.Execute remain refused by name.
            bool isSupportedFormatAndCaller = (database.Profile.IsAce || database.Profile.Format == FileFormat.Jet4)
                && ReferenceEquals(caller, database);
            if (held.Count == 0 && isSupportedFormatAndCaller)
            {
                ActionOutcome skippedOutcome = ActionOutcome.Ok(0);
                recordsAffected.Apply(skippedOutcome);
                database.OnDatabaseExecuteSucceeded(skippedOutcome);
                failure = CallResult.Nothing;
                return false;
            }
            if (held.Count > 0
                && isSupportedFormatAndCaller
                && !inTxn
                && plan.Parameters.Count == 0
                && (plan.Where is null || !plan.Where.UsesSubqueries)
                && !plan.Assignments.Any(static a => a.Value.UsesSubqueries))
            {
                return ExecutePartialUpdateOnUnlockedPages(database, caller, plan, held, ref recordsAffected, out failure);
            }
            for (int i = held.Count - 1; i >= 0; i--)
            {
                database.Session.ReleaseExternalPageLock(held[i]);
            }
            failure = CallResult.Fail(Failure.NotModelled(
                "NotModelled.ExternalUpdateSkipLockedPages",
                "non-dbFailOnError UPDATE skipping externally OS-locked pages across partially locked pages is only recorded at transaction depth 0 on Database.Execute (W-12)"));
            return false;
        }
        ulong[] refreshTargets = new ulong[held.Count + 1];
        refreshTargets[0] = 0UL;
        for (int i = 0; i < held.Count; i++)
        {
            refreshTargets[i + 1] = held[i];
        }
        try
        {
            database.Session.RefreshExternallyModifiedPages(refreshTargets);
        }
        catch
        {
            for (int i = held.Count - 1; i >= 0; i--)
            {
                database.Session.ReleaseExternalPageLock(held[i]);
            }
            throw;
        }
        acquiredPages = held;
        return true;
    }

    private static bool ExecutePartialUpdateOnUnlockedPages(
        DatabaseObject database,
        DaoObject caller,
        BoundAction plan,
        List<ulong> heldUnlockedPages,
        ref RecordsAffectedState recordsAffected,
        out CallResult? failure)
    {
        failure = null;
        try
        {
            ulong[] refreshTargets = new ulong[heldUnlockedPages.Count + 1];
            refreshTargets[0] = 0UL;
            var unlockedSet = new HashSet<ulong>(heldUnlockedPages.Count);
            for (int i = 0; i < heldUnlockedPages.Count; i++)
            {
                refreshTargets[i + 1] = heldUnlockedPages[i];
                unlockedSet.Add(heldUnlockedPages[i]);
            }
            database.Session.RefreshExternallyModifiedPages(refreshTargets);

            TableEditContext? editContext = database.Sql.EditContext(plan.TargetName, out string? editFail);
            if (editContext is null)
            {
                failure = CallResult.Fail(Failure.NotImplemented($"Partial UPDATE edit context failed: {editFail}"));
                return false;
            }
            if (editContext.Semantics.HasCheckConstraints)
            {
                failure = CallResult.Fail(Failure.NotModelled(
                    "NotModelled.ExternalUpdateSkipLockedPages",
                    "non-dbFailOnError partial-page UPDATE on a table with CHECK constraints is not recorded"));
                return false;
            }

            List<RowId> candidates = [];
            using (TableCursor? scanCursor = database.Sql.OpenCursor(plan.TargetTable, out string? scanFail))
            {
                if (scanCursor is null)
                {
                    failure = CallResult.Fail(Failure.NotImplemented($"Partial UPDATE scan cursor failed: {scanFail}"));
                    return false;
                }
                UpdatePredicateRow? whereRow = plan.Where is not null ? new UpdatePredicateRow(scanCursor, null) : null;
                using ExpressionEvaluator? whereEval = plan.Where?.CreateEvaluator();
                for (MoveOutcome step = scanCursor.MoveFirst(); step == MoveOutcome.Moved; step = scanCursor.MoveNext())
                {
                    if (scanCursor.CurrentRow is not { } rid || !unlockedSet.Contains(rid.Page))
                    {
                        continue;
                    }
                    if (whereEval is not null)
                    {
                        RowTest verdict = whereEval.Test(whereRow!);
                        if (verdict == RowTest.Failed)
                        {
                            failure = CallResult.Fail(Failure.NotModelled(
                                "NotModelled.ExternalUpdateSkipLockedPages",
                                "non-dbFailOnError partial-page UPDATE with failing WHERE expression is not recorded"));
                            return false;
                        }
                        if (verdict == RowTest.NoMatch)
                        {
                            continue;
                        }
                    }
                    candidates.Add(rid);
                }
            }

            if (candidates.Count == 0)
            {
                ActionOutcome zeroOutcome = ActionOutcome.Ok(0);
                recordsAffected.Apply(zeroOutcome);
                database.OnDatabaseExecuteSucceeded(zeroOutcome);
                failure = CallResult.Nothing;
                return false;
            }

            using TableCursor? cursor = database.Sql.OpenCursor(plan.TargetTable, out string? curFail);
            if (cursor is null)
            {
                failure = CallResult.Fail(Failure.NotImplemented($"Partial UPDATE cursor failed: {curFail}"));
                return false;
            }

            using StatementScope statement = database.Workspace.Transactions.BeginStatement();
            using var frame = new EditFrame(editContext, cursor, database.Workspace.Transactions)
            {
                ConflictSource = MutationErrorSource.Database,
            };

            var evalRow = new UpdatePredicateRow(cursor, null);
            var evaluated = new NativeVariant[plan.Assignments.Count];
            var assignEvaluators = new ExpressionEvaluator[plan.Assignments.Count];
            int affected = 0;
            int maxLocks = database.Workspace.Transactions.MaxLocksPerFile;
            HashSet<ulong> touchedPages = [];
            try
            {
                for (int i = 0; i < plan.Assignments.Count; i++)
                {
                    assignEvaluators[i] = plan.Assignments[i].Value.CreateEvaluator();
                }
                for (int r = 0; r < candidates.Count; r++)
                {
                    RowId rowId = candidates[r];
                    if (cursor.SetBookmark(TableBookmark.Encode(rowId)) is { } bmFail)
                    {
                        if (bmFail == CursorFailure.InvalidBookmark)
                        {
                            continue;
                        }
                        failure = CallResult.Fail(Failure.NotImplemented($"Partial UPDATE bookmark failed on {rowId}: {bmFail}"));
                        return false;
                    }

                    for (int i = 0; i < plan.Assignments.Count; i++)
                    {
                        if (!assignEvaluators[i].Evaluate(evalRow))
                        {
                            ClearEvaluatedVariants(evaluated);
                            failure = CallResult.Fail(Failure.NotModelled(
                                "NotModelled.ExternalUpdateSkipLockedPages",
                                "non-dbFailOnError partial-page UPDATE with failing SET expression is not recorded"));
                            return false;
                        }
                        evaluated[i] = CloneEvaluatedVariant(assignEvaluators[i].Value);
                    }

                    if (touchedPages.Add(rowId.Page)
                        && (long)TransactionCoordinator.BulkUpdateBaseLockCount + touchedPages.Count > maxLocks)
                    {
                        ClearEvaluatedVariants(evaluated);
                        statement.Abort();
                        failure = Published(database, caller, ActionOutcome.Fail(SqlFailure.Ace(SqlPhase.Execute, 3035, "System resource exceeded.")), ActionErrorSource.Database, options: 0, isInsertValues: false, ref recordsAffected);
                        return false;
                    }

                    EditOutcome editRes = frame.Edit();
                    if (!editRes.Succeeded)
                    {
                        ClearEvaluatedVariants(evaluated);
                        if (editRes.Open != MutationOpen.None)
                        {
                            statement.Abort();
                            failure = EditPublication.Open(editRes.Open, editRes.Detail);
                            return false;
                        }
                        if (editRes.Error is { Number: MutationError.LockedBySession or MutationError.WriteConflict or 3186 or 3218 or 3260 })
                        {
                            continue;
                        }
                        statement.Abort();
                        failure = CallResult.Fail(Failure.NotModelled(
                            "NotModelled.ExternalUpdateSkipLockedPages",
                            $"non-dbFailOnError partial-page UPDATE Edit failed with unrecorded error: {editRes.Error?.Describe() ?? editRes.Detail}"));
                        return false;
                    }

                    for (int i = 0; i < plan.Assignments.Count; i++)
                    {
                        EditOutcome assignRes = frame.Assign(plan.Assignments[i].Column, evaluated[i], ExtendedDateTimeWriteMode.SqlUpdateOrDynaset);
                        if (!assignRes.Succeeded)
                        {
                            frame.CancelUpdate();
                            ClearEvaluatedVariants(evaluated);
                            statement.Abort();
                            failure = assignRes.Open != MutationOpen.None
                                ? EditPublication.Open(assignRes.Open, assignRes.Detail)
                                : CallResult.Fail(Failure.NotModelled(
                                    "NotModelled.ExternalUpdateSkipLockedPages",
                                    $"non-dbFailOnError partial-page UPDATE assignment error on unlocked row is not recorded: {assignRes.Error?.Describe() ?? assignRes.Detail}"));
                            return false;
                        }
                    }
                    ClearEvaluatedVariants(evaluated);

                    UpdateOutcome updRes = frame.Update();
                    if (!updRes.Succeeded)
                    {
                        frame.CancelUpdate();
                        if (updRes.Open != MutationOpen.None)
                        {
                            statement.Abort();
                            failure = EditPublication.Open(updRes.Open, updRes.Detail);
                            return false;
                        }
                        if (updRes.Error is { Number: MutationError.LockedBySession or MutationError.WriteConflict or 3186 or 3218 or 3260 })
                        {
                            continue;
                        }
                        statement.Abort();
                        failure = CallResult.Fail(Failure.NotModelled(
                            "NotModelled.ExternalUpdateSkipLockedPages",
                            $"non-dbFailOnError partial-page UPDATE row error on unlocked row is not recorded: {updRes.Error?.Describe() ?? updRes.Detail}"));
                        return false;
                    }
                    affected++;
                }

                ResolutionOutcome complete = statement.Complete();
                if (!complete.Succeeded)
                {
                    if (complete.Error is { } compErr)
                    {
                        failure = Published(database, caller, ActionOutcome.Fail(SqlFailure.Ace(SqlPhase.Execute, compErr.Number, compErr.Describe())), ActionErrorSource.Database, options: 0, isInsertValues: false, ref recordsAffected);
                        return false;
                    }
                    failure = EditPublication.Open(complete.Open, complete.Detail);
                    return false;
                }
                ActionOutcome partialOutcome = ActionOutcome.Ok(affected);
                recordsAffected.Apply(partialOutcome);
                database.OnDatabaseExecuteSucceeded(partialOutcome);
                failure = CallResult.Nothing;
                return false;
            }
            finally
            {
                for (int i = 0; i < assignEvaluators.Length; i++)
                {
                    assignEvaluators[i]?.Dispose();
                }
                ClearEvaluatedVariants(evaluated);
                frame.Discard();
            }
        }
        finally
        {
            for (int i = heldUnlockedPages.Count - 1; i >= 0; i--)
            {
                database.Session.ReleaseExternalPageLock(heldUnlockedPages[i]);
            }
        }
    }

    private static unsafe NativeVariant CloneEvaluatedVariant(NativeVariant value)
    {
        if (value.Type == VarType.Bstr && value.Pointer != 0)
        {
            ReadOnlySpan<char> chars = Bstrs.Chars(value.Pointer);
            nint copy = Bstrs.FromUnits(chars.Length, value.Pointer, static (dest, src) => Bstrs.Chars(src).CopyTo(dest));
            return new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = copy };
        }
        if (value.Type == (VarType.Array | VarType.UI1) && value.Pointer != 0)
        {
            (int lower, int count) = SafeArrays.Shape(value.Pointer)[0];
            nint copy = SafeArrays.Create(VarType.UI1, (lower, count));
            if (count > 0)
            {
                new ReadOnlySpan<byte>(SafeArrays.ElementPointer(value.Pointer, lower), count)
                    .CopyTo(new Span<byte>(SafeArrays.ElementPointer(copy, lower), count));
            }
            return new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = copy };
        }
        return value;
    }

    private static void ClearEvaluatedVariants(NativeVariant[] values)
    {
        for (int i = 0; i < values.Length; i++)
        {
            NativeVariant v = values[i];
            if (v.Type == VarType.Bstr && v.Pointer != 0)
            {
                Bstrs.Free(v.Pointer);
            }
            else if (v.Type == (VarType.Array | VarType.UI1) && v.Pointer != 0)
            {
                OleAut.SafeArrayDestroy(v.Pointer);
            }
            values[i] = default;
        }
    }

    /// <summary>
    /// Best-effort eviction of pre-existing, unresident data pages of <paramref name="targetTable"/> that were newly
    /// admitted during a PK-equality <c>UPDATE</c> (Wave 17B: M1/M2/m1). Validated once with
    /// <see cref="UsageMaps.ReadValidated"/> and guarded against transient storage exceptions so lock settlement and
    /// the committed statement outcome are never disturbed.
    /// </summary>
    private static void EvictNewlyResidentTableTailPagesBestEffort(
        DatabaseObject database,
        TableDefinition targetTable,
        List<ulong> newlyAdmitted,
        ulong pageCountBefore,
        HashSet<ulong>? allocatedPages)
    {
        try
        {
            var committedSource = new PageSource(database.Cache);
            RowLocator effOwned = UsageMapRelocator.ResolveEffectiveMapLocator(
                targetTable,
                targetTable.OwnedMap,
                database.Cache,
                database.Format,
                seen: null,
                edits: null);
            if (effOwned.Page == 0)
            {
                return;
            }
            ValidatedMapDeclaration? validatedMap = UsageMaps.ReadValidated(
                committedSource,
                database.Format,
                effOwned,
                database.PageCount,
                out _);
            if (validatedMap is null)
            {
                return;
            }
            List<ulong>? tailPagesToEvict = null;
            for (int i = 0; i < newlyAdmitted.Count; i++)
            {
                ulong p = newlyAdmitted[i];
                if (p >= pageCountBefore
                    || p > uint.MaxValue
                    || (allocatedPages is not null && allocatedPages.Contains(p)))
                {
                    continue;
                }
                if (validatedMap.ContainsPage(committedSource, database.Format, (uint)p, out _, out TraversalFailure? mapFail)
                    && mapFail is null)
                {
                    (tailPagesToEvict ??= []).Add(p);
                }
            }
            if (tailPagesToEvict is { Count: > 0 })
            {
                database.Cache.EvictUnpinnedCleanFramesIfNoActiveViews(tailPagesToEvict);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            // Best-effort cache eviction must never mask a committed UPDATE or prevent lock settlement.
        }
    }

    private static void SettleUpdateExternalLocks(
        DatabaseObject database,
        List<ulong>? acquiredPages,
        List<ulong>? trackedTxnPages,
        bool succeeded)
    {
        if (succeeded && database.Workspace.Transactions.Depth > 0)
        {
            if (trackedTxnPages is { Count: > 0 })
            {
                _ = database.Workspace.TryReserveTxnPages(database.Session, trackedTxnPages);
            }
            if (acquiredPages is { Count: > 0 })
            {
                foreach (ulong page in acquiredPages)
                {
                    database.Workspace.TrackTxnExternalPageLock(database.Session, page);
                }
            }
            return;
        }
        if (acquiredPages is { Count: > 0 })
        {
            for (int i = acquiredPages.Count - 1; i >= 0; i--)
            {
                database.Session.ReleaseExternalPageLock(acquiredPages[i]);
            }
        }
    }

    private sealed class UpdatePredicateRow(IRecordCursor reader, IReadOnlyList<NativeVariant?>? parameters) : IExpressionRow
    {
        private const int ParameterSlot0 = 1 << 20; // Matches CalcDb.Sql.BoundSelect.ParameterSlot0.

        public IRecordCursor? Source(int source) => source == 0 ? reader : null;

        public NativeVariant Slot(int slot)
        {
            int index = slot - ParameterSlot0;
            return parameters is not null && (uint)index < (uint)parameters.Count && parameters[index] is { } value
                ? value
                : default;
        }
    }

    private static CallResult? DenySyntaxLockRefusal(DatabaseObject database, DaoObject caller, ActionSyntax syntax)
    {
        if (DenyTargetTable(database, syntax.TargetName) is { } targetDenied)
        {
            return caller.Fail(3008, DaoErrors.TableAlreadyOpenedExclusively(targetDenied));
        }
        if (syntax.SourceSelect is { } src && DenyReadSelectSyntax(database, src) is { } readDenied)
        {
            return caller.Fail(3008, DaoErrors.TableAlreadyOpenedExclusively(readDenied));
        }
        return null;
    }

    private static CallResult? DenyPlanLockRefusal(DatabaseObject database, DaoObject caller, BoundAction plan)
    {
        if (DenyTargetTable(database, plan.TargetName) is { } targetDenied)
        {
            return caller.Fail(3008, DaoErrors.TableAlreadyOpenedExclusively(targetDenied));
        }
        if (plan.SourceSelect is { } src && DenyReadBoundSelect(database, src) is { } readDenied)
        {
            return caller.Fail(3008, DaoErrors.TableAlreadyOpenedExclusively(readDenied));
        }
        return null;
    }

    private static CallResult? ExternalTableDenyRefusal(DatabaseObject database, DaoObject caller, BoundAction plan)
    {
        if (!database.Session.HasExternalLockFile)
        {
            return null;
        }
        if (plan.TargetTable is { FirstPage: > 0 } targetTable
            && !database.Sql.IsLinkedTargetTable(targetTable)
            && !database.Session.TryProbeExternalTableForWrite(targetTable.FirstPage, database.Engine.LockWait, out ExternalTableLockConflict conflict, out string holderUser, out string holderMachine))
        {
            return conflict == ExternalTableLockConflict.Exclusive
                ? caller.Fail(3261, DaoErrors.TableExclusivelyLockedByUser(plan.TargetName, holderUser, holderMachine))
                : caller.Fail(3262, DaoErrors.TableLockedByUser(plan.TargetName, holderUser, holderMachine));
        }
        if (plan.SourceSelect is { } src)
        {
            foreach (SourceSlot slot in src.Sources)
            {
                if (slot.Table is { FirstPage: > 0 } srcTbl
                    && !database.Sql.IsLinkedTargetTable(srcTbl)
                    && !database.Session.TryProbeExternalTableNotExclusivelyLocked(srcTbl.FirstPage, database.Engine.LockWait, out string srcUser, out string srcMachine))
                {
                    return caller.Fail(3261, DaoErrors.TableExclusivelyLockedByUser(slot.TableName, srcUser, srcMachine));
                }
            }
        }
        return null;
    }

    private static string? DenyTargetTable(DatabaseObject database, string tableName) =>
        database.DenyWriteTable(tableName) ?? database.DenyReadTable(tableName);

    private static string? DenyReadSelectSyntax(DatabaseObject database, SelectSyntax select)
    {
        foreach (SourceSyntax source in select.From)
        {
            if (DenyReadSourceSyntax(database, source) is { } denied)
            {
                return denied;
            }
        }
        foreach (UnionArm arm in select.Unions)
        {
            if (DenyReadSelectSyntax(database, arm.Select) is { } denied)
            {
                return denied;
            }
        }
        return null;
    }

    private static string? DenyReadSourceSyntax(DatabaseObject database, SourceSyntax source) => source switch
    {
        NamedSource named => database.DenyReadTable(named.Name),
        SubquerySource sub => DenyReadSelectSyntax(database, sub.Query),
        JoinSource join => DenyReadSourceSyntax(database, join.Left) ?? DenyReadSourceSyntax(database, join.Right),
        _ => null,
    };

    private static string? DenyReadBoundSelect(DatabaseObject database, BoundSelect select)
    {
        foreach (SourceSlot slot in select.Sources)
        {
            if (slot.TableName.Length > 0 && database.DenyReadTable(slot.TableName) is { } denied)
            {
                return denied;
            }
        }
        return null;
    }

    /// <summary>
    /// A statement through a handle that asked for ReadOnly but inherited read/write from the file's writable binding
    /// (<see cref="DatabaseObject.InheritedWritable"/>) runs as on a read/write handle when its form is one the records show
    /// through such a handle, and is refused by name otherwise (W-05 <c>6xzx</c>):
    /// <list type="bullet">
    /// <item>Shared ACCDB, same Workspace, own writer open beside, depth 0: CREATE TABLE, CREATE INDEX and single-table DROP
    /// TABLE with Options 0 (<c>r-q43-schema-lval-index/ro-ddl-disc-accdb</c> calls 22–25) and INSERT ... VALUES with
    /// Options 0 (<c>r-err-1b/lock-readonly-db-insert</c> calls 8, 16).</item>
    /// <item>Shared ACCDB or Jet 4 MDB, same or second Workspace, depth 0, writer open or closed: INSERT ... VALUES with
    /// Options 128 (<c>r-fix-cursor-dao/lock-readonly-db-insert-failonerror</c> call 17,
    /// <c>r-q46-dao-ddl-multi/mh-rwro-samews-accdb</c> call 54,
    /// <c>r-q47-bigint-expr-edges/mh-rwro-close-rw-first-accdb</c> calls 38 and 101).</item>
    /// <item>Shared ACCDB or Jet 4 MDB, same Workspace, own writer open beside, depth 0: INSERT ... VALUES, UPDATE,
    /// DELETE, and CREATE TABLE with Options 128 via <c>Database.Execute</c> and saved <c>QueryDef.Execute(128)</c>
    /// (<c>evidence/r-q108-ready-gate/ado-appendchunk-and-readonly-actions-accdb-mdb</c> <c>1f936240d0.a1</c> calls
    /// 198–210 ACCDB, 472–484 Jet 4 MDB).</item>
    /// </list>
    /// Exclusive sessions, ALTER TABLE, DROP INDEX, INSERT ... SELECT, other Options, MDB/two-WS Options-0 DDL or
    /// Options-0 INSERT, DDL or UPDATE/DELETE/QueryDef after the writer closed or across two Workspaces, and inside
    /// transactions stay refused by name.
    /// </summary>
    private static CallResult? InheritedRefusal(DatabaseObject database, string sql, bool ddl, int options, ActionErrorSource source)
    {
        if (!database.InheritedWritable)
        {
            return null;
        }
        bool sameWsWriter = database.HasOwnSameWorkspaceWriterBeside;
        bool shared = !database.Exclusive;
        bool accdbOrMdb = database.Profile.IsAce || database.Profile.Format == FileFormat.Jet4;
        bool recorded = shared
            && source == ActionErrorSource.Database
            && database.Workspace.Transactions.Depth == 0
            && (ddl
                ? sameWsWriter
                    && ((database.Profile.IsAce && options == 0
                            && DdlParser.Parse(sql, out _, allowAdoCheck: false) is CreateTableStatement or CreateIndexStatement or DropTableStatement { TableNames.Count: 1 })
                        || (accdbOrMdb && options == 128
                            && DdlParser.Parse(sql, out _, allowAdoCheck: false) is CreateTableStatement))
                : (IsInsertValues(sql) && (options == 128 || (options == 0 && database.Profile.IsAce && sameWsWriter)))
                    || (accdbOrMdb && sameWsWriter && options == 128 && IsRecordedInheritedDml(sql)));
        return recorded
            ? null
            : CallResult.Fail(Failure.NotModelled(
                "NotModelled.ReadOnlyAction",
                $"{(source == ActionErrorSource.Database ? "Database" : "QueryDef")}.Execute with Options {options} through a read-only handle that inherited read/write from the file's writable binding: only recorded shared same-Workspace DDL/DML and INSERT ... VALUES with Options 128 are admitted (r-q43-schema-lval-index/ro-ddl-disc-accdb, r-q46-dao-ddl-multi/mh-rwro-samews-accdb, r-q47-bigint-expr-edges/mh-rwro-close-rw-first-accdb, r-q108-ready-gate/ado-appendchunk-and-readonly-actions-accdb-mdb)"));
    }

    /// <summary>Run a QueryDef's bound action plan with the QueryDef's parameter values (missing ones: 3061, SQL-B).</summary>
    public static CallResult Execute(DatabaseObject database, DaoObject caller, BoundAction plan, int options, IReadOnlyList<NativeVariant?> values, ref int recordsAffected, bool allowRecordedDaoBigIntParameters = false)
    {
        if (database.SchemaFailure is { } stale)
        {
            return CallResult.Fail(Failure.NotImplemented("Execute after a catalog change whose catalog cannot be read: " + stale));
        }
        if (CheckConstraintRefusal(database, plan.TargetName, "QueryDef.Execute") is { } checkRefused)
        {
            return checkRefused;
        }
        if (database.InheritedWritable)
        {
            // evidence/r-q108-ready-gate/ado-appendchunk-and-readonly-actions-accdb-mdb (1f936240d0.a1 calls 204, 207, 210
            // ACCDB; 478, 481, 484 Jet 4 MDB): saved QueryDef.Execute(128) for INSERT/UPDATE/DELETE through a read-only
            // handle sharing a same-Workspace open writable handle succeeds at depth 0 across ACCDB & Jet 4 MDB.
            bool recordedInheritedQueryDef = !database.Exclusive
                && database.HasOwnSameWorkspaceWriterBeside
                && database.Workspace.Transactions.Depth == 0
                && (database.Profile.IsAce || database.Profile.Format == FileFormat.Jet4)
                && options == 128
                && caller is QueryDefObject { IsSaved: true }
                && plan.Parameters.Count == 0
                && plan.Kind is ActionKind.InsertValues or ActionKind.Update or ActionKind.Delete;
            if (!recordedInheritedQueryDef)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.ReadOnlyAction", "QueryDef.Execute through a read-only handle that inherited read/write from the file's writable binding: only shared ACCDB/Jet 4 MDB saved QueryDef.Execute(128) for INSERT/UPDATE/DELETE beside a same-Workspace open writer at depth 0 is recorded (r-q108-ready-gate/ado-appendchunk-and-readonly-actions-accdb-mdb)"));
            }
        }
        if (!database.ReadOnly && database.FlushPendingDeferredTableDefForExecute() is { } deferredOpen)
        {
            return deferredOpen;
        }
        if (DenyPlanLockRefusal(database, caller, plan) is { } denied)
        {
            recordsAffected = 0;
            return denied;
        }
        database.Sql.ClearLastLinkedError();
        if (!database.ReadOnly
            && database.Session.HasExternalLockFile
            && plan.Kind is ActionKind.Update or ActionKind.Delete
            && !database.Sql.IsLinkedTargetTable(plan.TargetTable))
        {
            database.RefreshTableBeforeWrite(plan.TargetName);
        }
        RecordsAffectedState qdState = default;
        if (!TryPrepareUpdateLocks(database, caller, plan, options, values, stopAtFirstMatch: false, ref qdState, out List<ulong>? qdExternalPages, out List<ulong>? qdTxnPages, out CallResult? qdUpdateFailure))
        {
            recordsAffected = 0;
            return qdUpdateFailure!.Value;
        }
        bool allowBigIntAction = allowRecordedDaoBigIntParameters
            && !database.Sql.IsLinkedTable(plan.TargetName)
            && !database.Sql.IsLinkedTargetTable(plan.TargetTable);
        ActionOutcome outcome = default;
        try
        {
            outcome = ActionExecutor.Execute(plan, database.Sql, options, values, ActionErrorSource.QueryDef, allowRecordedDaoBigIntParameters: allowBigIntAction);
        }
        finally
        {
            SettleUpdateExternalLocks(database, qdExternalPages, qdTxnPages, succeeded: outcome.Failure is null);
        }
        if (outcome.Failure is null
            && outcome.RecordsAffected > 0
            && database.Workspace.Transactions.Depth > 0
            && !database.Sql.IsLinkedTargetTable(plan.TargetTable)
            && plan.TargetTable.FirstPage > 0)
        {
            database.Workspace.TrackTxnDmlTableHold(database.Session, plan.TargetTable.FirstPage);
        }
        if (outcome.Failure is { } actionFail && SelectRoute.TryLinkedTargetFailure(database, actionFail, caller) is { } linkedRefusal)
        {
            recordsAffected = 0;
            return linkedRefusal;
        }
        RecordsAffectedState state = default;
        CallResult result = Published(database, caller, outcome, ActionErrorSource.QueryDef, options, isInsertValues: false, ref state, isNonParameterizedQueryDef: plan.Parameters.Count == 0);
        if (result.Failure?.Kind != FailureKind.NotModelled)
        {
            recordsAffected = state.Current;
        }
        return result;
    }

    /// <summary>
    /// A saved query run by Execute: a row-returning one is 3065 before any parameter is asked for (r-cat-1b/qd-execute-
    /// on-row-returning); a pass-through one would go to its ODBC source and is named; the others run their SQL as ACE
    /// renders it (QuerySql, CAT-Q) with <see cref="ActionErrorSource.QueryDef"/> and refuse CHECK-constrained targets
    /// before <see cref="ActionExecutor.Execute"/> runs so nothing is written.
    /// </summary>
    public static CallResult ExecuteSaved(DatabaseObject database, DaoObject caller, SavedQuery query, int options, IReadOnlyList<NativeVariant?>? values, ref RecordsAffectedState recordsAffected)
    {
        if (query.Family is QueryFamily.Select or QueryFamily.Crosstab or QueryFamily.Union)
        {
            if (database.PendingDeferredTableDefRefusal("NotModelled.ExecuteWithPendingDeferredTableDef", "Execute") is { } deferredRefusal)
            {
                return deferredRefusal;
            }
            recordsAffected.Fail();
            if (ReferenceEquals(caller, database))
            {
                database.ClearDdlRecordsAffectedOverride();
            }
            return caller.Fail(3065, SelectRoute.CannotExecuteSelect);
        }
        if (query.Family is not { } family || family == QueryFamily.PassThrough)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.ExecutePassThrough", $"Execute of the {query.Family?.ToString() ?? "unclassified"} query '{query.Name}'"));
        }
        RenderedSql sql = QueryDefinitionCompiler.RenderSql(query);
        if (sql.Text is not { } text)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.QuerySqlShape", $"the SQL of '{query.Name}': {sql.NotModelled}"));
        }
        return ExecuteSavedSql(database, caller, text, options, values, ref recordsAffected);
    }

    internal static CallResult ExecuteSavedSql(DatabaseObject database, DaoObject caller, string sql, int options, IReadOnlyList<NativeVariant?>? values, ref RecordsAffectedState recordsAffected)
    {
        if (database.SchemaFailure is { } stale)
        {
            return CallResult.Fail(Failure.NotImplemented("Execute after a catalog change whose catalog cannot be read: " + stale));
        }
        ActionSyntax? parsed = ActionParser.Parse(sql, out _);
        if (parsed is not null)
        {
            string routeName = caller is QueryDefObject ? "QueryDef.Execute" : "Database.Execute of a saved query";
            if (CheckConstraintRefusal(database, parsed.TargetName, routeName) is { } checkRefused)
            {
                parsed.Dispose();
                return checkRefused;
            }
        }
        return ExecuteCore(database, caller, sql, parsed, options, values, ActionErrorSource.QueryDef, ref recordsAffected);
    }

    /// <summary>QueryDef overload forwarding to <see cref="RecordsAffectedState"/> (a saved QueryDef runs one query family).</summary>
    public static CallResult ExecuteSaved(DatabaseObject database, DaoObject caller, SavedQuery query, int options, IReadOnlyList<NativeVariant?>? values, ref int recordsAffected)
    {
        RecordsAffectedState state = default;
        CallResult result = ExecuteSaved(database, caller, query, options, values, ref state);
        if (result.Failure?.Kind != FailureKind.NotModelled)
        {
            recordsAffected = state.Current;
        }
        return result;
    }

    private static CallResult? CheckConstraintRefusal(DatabaseObject database, string targetName, string routeName)
    {
        TableEditContext? editContext = database.Sql.EditContext(targetName, out _);
        if (editContext is null || !editContext.Semantics.HasCheckConstraints)
        {
            return null;
        }
        string names = editContext.Semantics.CheckConstraints.Count > 0
            ? string.Join(", ", editContext.Semantics.CheckConstraints.Select(c => $"'{c.Name}'"))
            : "(unparsed)";
        return CallResult.Fail(Failure.NotModelled(
            "NotModelled.Edit.Rule",
            $"CHECK constraint {names} on {editContext.Semantics.TableName}: {routeName} has no retained ACE record"));
    }

    /// <summary>A bind failure of a QueryDef's action plan, published as Execute would publish it.</summary>
    public static CallResult Failed(DatabaseObject database, DaoObject caller, SqlFailure failure, ref int recordsAffected)
    {
        if (SelectRoute.TryLinkedTargetFailure(database, failure, caller) is { } linkedRefusal)
        {
            if (linkedRefusal.Failure?.Kind != FailureKind.NotModelled)
            {
                recordsAffected = 0;
            }
            return linkedRefusal;
        }
        RecordsAffectedState state = default;
        CallResult result = Published(database, caller, ActionOutcome.Fail(failure), ActionErrorSource.QueryDef, options: 0, isInsertValues: false, ref state);
        if (result.Failure?.Kind != FailureKind.NotModelled)
        {
            recordsAffected = state.Current;
        }
        return result;
    }

    private static CallResult Published(DatabaseObject database, DaoObject caller, ActionOutcome outcome, ActionErrorSource source, int options, bool isInsertValues, ref RecordsAffectedState recordsAffected, bool isNonParameterizedQueryDef = false)
    {
        if (outcome.Failure is not { } failure)
        {
            recordsAffected.Apply(outcome);
            if (ReferenceEquals(caller, database))
            {
                database.OnDatabaseExecuteSucceeded(outcome);
            }
            else if (source == ActionErrorSource.QueryDef && !outcome.PreservesRecordsAffected)
            {
                database.RememberQueryDefDmlAffected(outcome.RecordsAffected);
            }
            if (outcome.LastIdentity is long id)
            {
                database.RecordLastIdentity((int)id);
            }
            return CallResult.Nothing;
        }
        if (failure.IsNotModelled)
        {
            // Read-only ACCDB / Jet 4 MDB alone (!ReadWriteBeside): surface the SQL layer's structured ReadOnlyInfo for recorded
            // Database.Execute forms:
            // - INSERT ... VALUES (3073): shared options 0 / 128 (r-q18-statements/ro-ins-plain, ro-ins-fail;
            //   evidence/r-q102-ready-gate/action-joined-readonly-and-external-in-accdb-mdb 8d25b5407e.a1 calls 125, 293)
            //   and exclusive options 128 (r-q18-statements/ro-excl-ins-fail).
            // - UPDATE (3073), DELETE (3086): shared open options 0 (r-q43-schema-lval-index/ro-ddl-disc-accdb calls 15-16,
            //   r-q54-excl-ddl-ix-cmd) and options 128 (8d25b5407e.a1 calls 129, 133, 297, 301) on ACCDB and Jet 4 MDB.
            // - DDL (3370: DROP/CREATE TABLE, CREATE INDEX, ALTER TABLE ADD COLUMN): shared open ACCDB options 0 / 128
            //   (ro-ddl-disc-accdb calls 11-14; 8d25b5407e.a1 calls 141, 145, 149, 153) and Jet 4 MDB options 128
            //   (8d25b5407e.a1 calls 309, 313, 317, 321).
            // - Saved QueryDef.Execute(128) (QIns/QUpd -> 3073, QDel -> 3086, source="DAO.QueryDef"): shared ACCDB and
            //   Jet 4 MDB alone (evidence/r-q108-ready-gate/ado-appendchunk-and-readonly-actions-accdb-mdb 1f936240d0.a1
            //   calls 185, 188, 191 ACCDB; 459, 462, 465 Jet 4 MDB).
            // A read-only handle opened before a read/write binding of the same file (ACCDB and Jet 4 MDB, same and two
            // Workspaces): INSERT ... VALUES with options 128 is 3073 (W-05 6xzx, r-q46-dao-ddl-multi/mh-rwro-* call 102).
            // Unrecorded cases (ReadOnlyInfo null, exclusive non-INSERT, QueryDef.Execute(0)/temporary/parameterized/beside-writer,
            // Database.Execute("QUpd"), Jet 4 MDB DDL options 0, other statements beside a writer) stay refused by name
            // as NotModelled.ReadOnlyAction.
            bool recordedReadOnlyAloneQueryDef = source == ActionErrorSource.QueryDef
                && caller is QueryDefObject { IsSaved: true }
                && isNonParameterizedQueryDef
                && !ReadWriteBeside(database)
                && !database.EverHadWriterPeer
                && !database.Exclusive
                && (database.Profile.IsAce || database.Profile.Format == FileFormat.Jet4)
                && options == 128
                && failure.ReadOnlyInfo is { Number: 3073 or 3086 };
            if (failure.NotModelled == "NotModelled.ReadOnlyAction"
                && failure.ReadOnlyInfo is { } readOnlyInfo
                && database.ReadOnly
                && (recordedReadOnlyAloneQueryDef
                    || (source == ActionErrorSource.Database
                        && (ReadWriteBeside(database)
                            ? isInsertValues && options == 128
                            : !database.EverHadWriterPeer
                                && IsRecordedReadOnlyAloneMode(database.Profile.IsAce, database.Exclusive, options, isInsertValues, readOnlyInfo.Number)))))
            {
                recordsAffected.Fail();
                if (ReferenceEquals(caller, database))
                {
                    database.ClearDdlRecordsAffectedOverride();
                }
                return caller.Fail(readOnlyInfo.Number, readOnlyInfo.Message);
            }
            return CallResult.Fail(Failure.NotModelled(failure.NotModelled!, failure.Message));
        }
        recordsAffected.Apply(outcome); // SQL-ACT-FAIL: RecordsAffected reads 0 after every failure without clearing last DML.
        if (ReferenceEquals(caller, database))
        {
            database.ClearDdlRecordsAffectedOverride();
        }
        if (failure.Number == MutationError.LockedBySession && database.TryResolveCrossEngineLock(out string adoUser))
        {
            // evidence/r-q50-jk44-ddl-vis/vis-cross-conflict-accdb and vis-cross-conflict-mdb calls 87, 91:
            // Cross-engine ADO transaction lock fails DAO 3260 ("locked by user 'Admin' on machine '...'"), not 3188.
            return caller.Fail(3260, $"Could not update; currently locked by user '{adoUser}' on machine '{Environment.MachineName}'.");
        }
        if (failure.Number == 3035)
        {
            // evidence/r-q94-ready-gate/maxlocksperfile-and-copyfromrecordset-shape-accdb (53113f13f1.a1 calls 34, 48, 65),
            // evidence/r-txn-1b/implicit-exhaustion-failonerror (call 9), evidence/r-txn-1b/implicit-exhaustion-nofail (call 9),
            // evidence/r-txn-1/exhaust-locks-commit (call 16):
            // 3035 ("System resource exceeded.") has HelpFile=null, HelpContext=-1 (0xFFFFFFFF), and no IErrorInfo.
            return CallResult.Fail(Failure.Dao(3035, caller.Source, failure.Message) with { HelpFile = null, HelpContext = unchecked((int)0xFFFFFFFF) });
        }
        return caller.Fail(failure.Number, failure.Message);
    }

    private static bool IsRecordedReadOnlyAloneMode(bool isAce, bool exclusive, int options, bool isInsertValues, int errorNumber) =>
        isInsertValues
            ? (!exclusive && options is 0 or 128) || (exclusive && options == 128)
            : !exclusive && (isAce || errorNumber is 3073 or 3086 ? options is 0 or 128 : options == 128);

    private static bool IsInsertValues(string sql)
    {
        using ActionSyntax? action = ActionParser.Parse(sql, out _);
        return action is { Kind: ActionKind.InsertValues };
    }

    private static bool IsRecordedInheritedDml(string sql)
    {
        using ActionSyntax? action = ActionParser.Parse(sql, out _);
        return action is { Kind: ActionKind.InsertValues or ActionKind.Update or ActionKind.Delete };
    }

    /// <summary>Whether another open Database of the process has the same file open read/write.</summary>
    private static bool ReadWriteBeside(DatabaseObject database) =>
        database.Engine.Sessions.Any(d => !ReferenceEquals(d, database) && !d.Closed && !d.ReadOnly && string.Equals(d.Name, database.Name, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Recorded external-database <c>IN '...'</c> / <c>[;DATABASE=...].T</c> SQL forms on same-format ACCDB and Jet 4 MDB
/// databases (<c>evidence/r-fix-cat-txn/link-select-in-clause-forms-columns</c>, <c>1c51682b47.a1</c> calls 7, 17, 27, 37,
/// 47, 57, 67, 78; <c>evidence/r-q97-ready-gate/linked-tables-in-clause-and-ddl-refreshed-accdb-mdb</c>, <c>0d00124a46.a1</c>
/// calls 37–43, 154–160; <c>evidence/r-q102-ready-gate/action-joined-readonly-and-external-in-accdb-mdb</c>, <c>8d25b5407e.a1</c>
/// calls 173–183, 341–351): missing <c>IN 'path'</c> on snapshot (<c>Type=4</c>) fails DAO 3024 (<c>Could not find file</c>),
/// while recorded existing same-format forms fail DAO 3251 (<c>Operation is not supported for this type of object.</c>)
/// from <c>DAO.Database</c> without <c>IErrorInfo</c> (<c>Type=4</c> <c>InPath</c>/<c>BracketDot</c> and <c>Type=2</c>
/// <c>InPath</c> on ACCDB &amp; MDB; <c>Type=4</c> <c>InEmptyWithConnect</c> and <c>Options=0</c> <c>INSERT...SELECT</c> /
/// <c>SELECT INTO</c> on ACCDB; shared depth-0 <c>Options=128</c> <c>INSERT...VALUES</c>, <c>INSERT...SELECT</c> from existing
/// local table, <c>UPDATE...SET</c>, <c>DELETE...WHERE</c>, and <c>SELECT...INTO...IN</c> from existing local table on ACCDB &amp; MDB).
/// Columnless <c>Options=0</c> ACCDB <c>INSERT INTO T IN '&lt;file&gt;' SELECT &lt;unaliased expr&gt;, ... FROM T IN '&lt;file&gt;'</c>
/// fails DAO 3352 (<c>No destination field name in INSERT INTO statement (&lt;expr&gt;).</c>) from <c>DAO.Database</c>
/// without <c>IErrorInfo</c> (<c>evidence/r-def-cat-txn/link-select-in-clause-forms</c>, <c>9488b2e273.a1</c> call 57).
/// Unrecorded neighbours (all-named/aliased/star/Options=128/MDB columnless <c>INSERT</c>, cross-format,
/// <c>Type=2</c> <c>BracketDot</c>, MDB <c>InEmptyWithConnect</c>, <c>Options=0</c> <c>INSERT...VALUES</c>/<c>UPDATE</c>/<c>DELETE</c>/<c>SELECT INTO</c>,
/// exclusive/in-transaction or missing-local-table external DML) stay refused by name.
/// </summary>
file static class ExternalInClauseRoute
{
    private enum ExternalForm : byte
    {
        InPath,
        InEmptyWithConnect,
        BracketDot,
    }

    public static CallResult? TryOpen(DatabaseObject database, string sql, int recordsetType)
    {
        if (!TryParseExternalSelect(sql, out ExternalForm form, out string path))
        {
            return null;
        }
        // evidence/r-q97-ready-gate/linked-tables-in-clause-and-ddl-refreshed-accdb-mdb (0d00124a46.a1 calls 38, 155):
        // Type=2 (dynaset) is recorded for InPath against an existing same-format file; keep non-InPath Type=2 refused by name
        // rather than falling through to the parser's 3131 syntax error on [;DATABASE=...].T.
        if (recordsetType == 2 && form != ExternalForm.InPath)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.ExternalSource",
                $"FROM external database '{path}' ({form}, Type={recordsetType}) is not recorded"));
        }
        // InEmptyWithConnect (IN '' [;DATABASE=...]) is recorded only on ACCDB (1c51682b47.a1 calls 37, 47), not Jet 4 MDB.
        if (form == ExternalForm.InEmptyWithConnect && !database.Profile.IsAce)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.ExternalSource",
                $"FROM external database '{path}' ({form}) on Jet 4 MDB is not recorded"));
        }
        return ResolveExternalTarget(database, form, path, allowMissing3024: recordsetType == 4);
    }

    public static CallResult? TryExecute(DatabaseObject database, DaoObject caller, string sql, int options, ref RecordsAffectedState recordsAffected)
    {
        if (options == 0 && database.Profile.IsAce && TryParseInsertWithColumnsAndIn(sql, out string targetPath, out string sourcePath))
        {
            if (IsExternalSameFormatTarget(database, targetPath, out _, out _, out _, out _, out _)
                && IsExternalSameFormatTarget(database, sourcePath, out _, out _, out _, out _, out _)
                && TryOpenSameFormatTarget(database, targetPath, out _, out _)
                && TryOpenSameFormatTarget(database, sourcePath, out _, out _))
            {
                return FailExternalDao(database, caller, 3251, DaoErrors.NotSupportedForType, ref recordsAffected);
            }
            return null;
        }
        // evidence/r-def-cat-txn/link-select-in-clause-forms (9488b2e273.a1 call 57, programPath 32):
        // Options=0 ACCDB columnless INSERT INTO T IN '<file>' SELECT <expr with unaliased non-field>, ... FROM T IN '<file>'
        // fails DAO 3352 ("No destination field name in INSERT INTO statement (<expr>).", DAO.Database, jeterr40.chm, 5003352, no IErrorInfo).
        if (options == 0
            && database.Profile.IsAce
            && TryParseInsertWithoutColumnsAndIn(sql, out string noColsTargetPath, out string noColsSourcePath, out string unnamedExpr))
        {
            if (IsExternalSameFormatTarget(database, noColsTargetPath, out _, out _, out _, out _, out _)
                && IsExternalSameFormatTarget(database, noColsSourcePath, out _, out _, out _, out _, out _)
                && TryOpenSameFormatTarget(database, noColsTargetPath, out _, out _)
                && TryOpenSameFormatTarget(database, noColsSourcePath, out _, out _))
            {
                return FailExternalDao(database, caller, 3352, SqlMessages.NoDestinationFieldName(unnamedExpr), ref recordsAffected);
            }
            return null;
        }
        if (options == 0 && database.Profile.IsAce && TryParseSelectIntoFromIn(sql, out string makeSourcePath))
        {
            if (IsExternalSameFormatTarget(database, makeSourcePath, out _, out _, out _, out _, out _)
                && TryOpenSameFormatTarget(database, makeSourcePath, out _, out _))
            {
                return FailExternalDao(database, caller, 3251, DaoErrors.NotSupportedForType, ref recordsAffected);
            }
            return null;
        }
        // evidence/r-q97-ready-gate/linked-tables-in-clause-and-ddl-refreshed-accdb-mdb (0d00124a46.a1 calls 41-42, 158-159):
        // Options=128 (dbFailOnError) INSERT INTO T (<cols>) IN '<file>' VALUES (...) and UPDATE T IN '<file>' SET ... -> 3251.
        if (options == 128
            && (TryParseInsertValuesWithIn(sql, out string actionPath)
                || TryParseUpdateWithIn(sql, out actionPath))
            && IsExternalSameFormatTarget(database, actionPath, out _, out _, out _, out _, out _)
            && TryOpenSameFormatTarget(database, actionPath, out _, out _))
        {
            return FailExternalDao(database, caller, 3251, DaoErrors.NotSupportedForType, ref recordsAffected);
        }
        // evidence/r-q102-ready-gate/action-joined-readonly-and-external-in-accdb-mdb (8d25b5407e.a1 calls 175-182, 343-350):
        // shared depth-0 Options=128 (dbFailOnError) INSERT SELECT (from existing local table), DELETE ... WHERE, and
        // SELECT ... INTO ... IN '<file>' (from existing local table) on ACCDB and Jet 4 MDB fail DAO 3251 without mutating the external database.
        if (options == 128
            && !database.Exclusive
            && database.Workspace.Transactions.Depth == 0)
        {
            string? r102TargetPath = null;
            if (TryParseDeleteWithIn(sql, out string delPath))
            {
                r102TargetPath = delPath;
            }
            else if ((TryParseInsertSelectLocalSourceWithTargetIn(sql, out string insPath, out string localSrc)
                    || TryParseSelectIntoTargetIn(sql, out insPath, out localSrc))
                && database.Sql.Table(localSrc) is not null)
            {
                r102TargetPath = insPath;
            }
            if (r102TargetPath is not null
                && IsExternalSameFormatTarget(database, r102TargetPath, out _, out _, out _, out _, out _)
                && TryOpenSameFormatTarget(database, r102TargetPath, out _, out _))
            {
                return FailExternalDao(database, caller, 3251, DaoErrors.NotSupportedForType, ref recordsAffected);
            }
        }
        return null;
    }

    private static CallResult FailExternalDao(DatabaseObject database, DaoObject caller, int number, string description, ref RecordsAffectedState recordsAffected)
    {
        recordsAffected.Fail();
        if (ReferenceEquals(caller, database))
        {
            database.ClearDdlRecordsAffectedOverride();
        }
        return caller.Fail(number, description);
    }

    private static CallResult ResolveExternalTarget(DatabaseObject database, ExternalForm form, string path, bool allowMissing3024)
    {
        bool sameFormat = IsExternalSameFormatTarget(database, path, out bool validPath, out bool directoryExists, out bool isSelf, out bool fileExists, out string fullPath);
        if (!sameFormat)
        {
            if (allowMissing3024 && validPath && directoryExists && !isSelf && !fileExists && form == ExternalForm.InPath)
            {
                return database.Fail(3024, DaoErrors.FileNotFound(fullPath));
            }
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.ExternalSource",
                $"FROM external database '{path}' ({form}) is not recorded"));
        }
        if (TryOpenSameFormatTarget(database, path, out LinkedTargetError err, out fullPath))
        {
            return database.Fail(3251, DaoErrors.NotSupportedForType);
        }
        return CallResult.Fail(Failure.NotModelled(
            "NotModelled.ExternalSource",
            $"FROM external database '{path}' ({form}, error={err}) is not recorded"));
    }

    private static bool IsExternalSameFormatTarget(
        DatabaseObject database,
        string path,
        out bool validPath,
        out bool directoryExists,
        out bool isSelf,
        out bool fileExists,
        out string fullPath)
    {
        validPath = false;
        directoryExists = false;
        isSelf = false;
        fileExists = false;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            fullPath = path;
            return false;
        }
        validPath = true;
        string? dir = Path.GetDirectoryName(fullPath);
        directoryExists = !string.IsNullOrEmpty(dir) && Directory.Exists(dir);
        isSelf = string.Equals(fullPath, database.Name, StringComparison.OrdinalIgnoreCase);
        if (!directoryExists || isSelf)
        {
            return false;
        }
        fileExists = File.Exists(fullPath);
        if (!fileExists)
        {
            return false;
        }
        try
        {
            byte[] header = new byte[4096];
            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            int totalRead = 0;
            while (totalRead < header.Length)
            {
                int n = fs.Read(header, totalRead, header.Length - totalRead);
                if (n <= 0)
                {
                    break;
                }
                totalRead += n;
            }
            if (totalRead < header.Length)
            {
                return false;
            }
            ProfileSelector.Select(header, out FileProfile? profile);
            bool formatMatches = profile is not null
                && (database.Profile.IsAce ? profile.IsAce : profile.Format == FileFormat.Jet4);
            return formatMatches
                && DatabaseProtection.TryAuthenticate(header, null, out _, out _, out _, profile!.Descriptor);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool TryOpenSameFormatTarget(DatabaseObject database, string path, out LinkedTargetError error, out string fullPath)
    {
        ComDatabaseSession? session = database.AcquireLinkedSession(path, out error, out _, out fullPath);
        return session is not null
            && (database.Profile.IsAce ? session.Profile.IsAce : session.Profile.Format == FileFormat.Jet4);
    }

    private static bool TryParseExternalSelect(string sql, out ExternalForm form, out string path)
    {
        form = default;
        path = "";
        int i = 0;
        SkipWs(sql, ref i);
        if (!TakeWord(sql, ref i, "SELECT"))
        {
            return false;
        }
        // Scan SELECT projection up to top-level FROM; reject SELECT ... INTO here so ActionRoute handles it.
        if (!ScanToTopLevelFrom(sql, ref i))
        {
            return false;
        }
        if (!TryParseExternalFromSource(sql, ref i, out form, out path))
        {
            return false;
        }
        SkipWs(sql, ref i);
        if (TakeWord(sql, ref i, "ORDER"))
        {
            if (!TakeWord(sql, ref i, "BY"))
            {
                return false;
            }
            if (!ScanOrderByClause(sql, ref i))
            {
                return false;
            }
        }
        SkipWs(sql, ref i);
        if (i < sql.Length && sql[i] == ';')
        {
            i++;
            SkipWs(sql, ref i);
        }
        return i == sql.Length;
    }

    private static bool TryParseInsertWithColumnsAndIn(string sql, out string targetPath, out string sourcePath)
    {
        targetPath = "";
        sourcePath = "";
        int i = 0;
        SkipWs(sql, ref i);
        if (!TakeWord(sql, ref i, "INSERT") || !TakeWord(sql, ref i, "INTO") || !TakeIdentifier(sql, ref i))
        {
            return false;
        }
        SkipWs(sql, ref i);
        if (i >= sql.Length || sql[i] != '(')
        {
            return false;
        }
        // Require a non-empty column list inside (...) so columnless INSERT INTO T IN '...' routes to TryParseInsertWithoutColumnsAndIn (3352).
        i++;
        if (!ScanColumnList(sql, ref i))
        {
            return false;
        }
        if (!TakeWord(sql, ref i, "IN") || !TakeSingleQuoted(sql, ref i, out targetPath) || targetPath.Length == 0)
        {
            return false;
        }
        if (!TakeWord(sql, ref i, "SELECT") || !ScanToTopLevelFrom(sql, ref i))
        {
            return false;
        }
        if (!TakeIdentifier(sql, ref i) || !TakeWord(sql, ref i, "IN") || !TakeSingleQuoted(sql, ref i, out sourcePath) || sourcePath.Length == 0)
        {
            return false;
        }
        SkipWs(sql, ref i);
        if (i < sql.Length && sql[i] == ';')
        {
            i++;
            SkipWs(sql, ref i);
        }
        return i == sql.Length;
    }

    private static bool TryParseInsertWithoutColumnsAndIn(string sql, out string targetPath, out string sourcePath, out string unnamedExpr)
    {
        targetPath = "";
        sourcePath = "";
        unnamedExpr = "";
        int i = 0;
        SkipWs(sql, ref i);
        if (!TakeWord(sql, ref i, "INSERT") || !TakeWord(sql, ref i, "INTO") || !TakeIdentifier(sql, ref i))
        {
            return false;
        }
        SkipWs(sql, ref i);
        if (i >= sql.Length || sql[i] == '(')
        {
            return false;
        }
        if (!TakeWord(sql, ref i, "IN") || !TakeSingleQuoted(sql, ref i, out targetPath) || targetPath.Length == 0)
        {
            return false;
        }
        if (!TakeWord(sql, ref i, "SELECT"))
        {
            return false;
        }
        int projStart = i;
        if (!ScanToTopLevelFromWithStart(sql, ref i, out int fromStart))
        {
            return false;
        }
        string projection = sql[projStart..fromStart].Trim();
        if (projection.Length == 0)
        {
            return false;
        }
        if (!TakeIdentifier(sql, ref i) || !TakeWord(sql, ref i, "IN") || !TakeSingleQuoted(sql, ref i, out sourcePath) || sourcePath.Length == 0)
        {
            return false;
        }
        SkipWs(sql, ref i);
        if (i < sql.Length && sql[i] == ';')
        {
            i++;
            SkipWs(sql, ref i);
        }
        if (i != sql.Length)
        {
            return false;
        }
        using SelectSyntax? parsedSelect = SqlParser.Parse($"SELECT {projection} FROM __t", out _);
        if (parsedSelect is not { Predicate: SelectPredicate.All, Top: null, IsUnion: false, Items.Count: > 0 })
        {
            return false;
        }
        foreach (SelectItem item in parsedSelect.Items)
        {
            if (!item.Star
                && item.Alias is null
                && item.Expression is { } expr
                && expr.Syntax.Root is not { Kind: SyntaxKind.Name })
            {
                string text = expr.Text(parsedSelect.Source).Trim();
                if (text.Length > 0)
                {
                    unnamedExpr = text;
                    return true;
                }
            }
        }
        return false;
    }

    private static bool TryParseSelectIntoFromIn(string sql, out string sourcePath)
    {
        sourcePath = "";
        int i = 0;
        SkipWs(sql, ref i);
        if (!TakeWord(sql, ref i, "SELECT"))
        {
            return false;
        }
        int depth = 0;
        bool sawProjection = false;
        bool foundInto = false;
        while (i < sql.Length)
        {
            SkipWs(sql, ref i);
            if (i >= sql.Length)
            {
                break;
            }
            if (depth == 0 && sawProjection && TakeWord(sql, ref i, "INTO"))
            {
                foundInto = true;
                break;
            }
            if (!AdvanceToken(sql, ref i, ref depth))
            {
                return false;
            }
            sawProjection = true;
        }
        if (!foundInto || !TakeIdentifier(sql, ref i) || !TakeWord(sql, ref i, "FROM"))
        {
            return false;
        }
        if (!TakeIdentifier(sql, ref i) || !TakeWord(sql, ref i, "IN") || !TakeSingleQuoted(sql, ref i, out sourcePath) || sourcePath.Length == 0)
        {
            return false;
        }
        SkipWs(sql, ref i);
        if (i < sql.Length && sql[i] == ';')
        {
            i++;
            SkipWs(sql, ref i);
        }
        return i == sql.Length;
    }

    private static bool TryParseInsertValuesWithIn(string sql, out string targetPath)
    {
        targetPath = "";
        int i = 0;
        SkipWs(sql, ref i);
        if (!TakeWord(sql, ref i, "INSERT") || !TakeWord(sql, ref i, "INTO") || !TakeIdentifier(sql, ref i))
        {
            return false;
        }
        SkipWs(sql, ref i);
        if (i >= sql.Length || sql[i] != '(')
        {
            return false;
        }
        i++;
        if (!ScanColumnList(sql, ref i))
        {
            return false;
        }
        if (!TakeWord(sql, ref i, "IN") || !TakeSingleQuoted(sql, ref i, out targetPath) || targetPath.Length == 0)
        {
            return false;
        }
        if (!TakeWord(sql, ref i, "VALUES"))
        {
            return false;
        }
        SkipWs(sql, ref i);
        if (i >= sql.Length || sql[i] != '(')
        {
            return false;
        }
        int depth = 1;
        i++;
        bool sawToken = false;
        while (i < sql.Length && depth > 0)
        {
            SkipWs(sql, ref i);
            if (i >= sql.Length)
            {
                return false;
            }
            if (!AdvanceToken(sql, ref i, ref depth))
            {
                return false;
            }
            if (depth > 0)
            {
                sawToken = true;
            }
        }
        if (depth != 0 || !sawToken)
        {
            return false;
        }
        SkipWs(sql, ref i);
        if (i < sql.Length && sql[i] == ';')
        {
            i++;
            SkipWs(sql, ref i);
        }
        return i == sql.Length;
    }

    private static bool TryParseUpdateWithIn(string sql, out string targetPath)
    {
        targetPath = "";
        int i = 0;
        SkipWs(sql, ref i);
        if (!TakeWord(sql, ref i, "UPDATE") || !TakeIdentifier(sql, ref i))
        {
            return false;
        }
        if (!TakeWord(sql, ref i, "IN") || !TakeSingleQuoted(sql, ref i, out targetPath) || targetPath.Length == 0)
        {
            return false;
        }
        if (!TakeWord(sql, ref i, "SET"))
        {
            return false;
        }
        int depth = 0;
        bool sawSetTokens = false;
        while (i < sql.Length)
        {
            SkipWs(sql, ref i);
            if (i >= sql.Length)
            {
                break;
            }
            if (depth == 0 && sql[i] == ';')
            {
                i++;
                SkipWs(sql, ref i);
                return sawSetTokens && i == sql.Length;
            }
            if (!AdvanceToken(sql, ref i, ref depth))
            {
                return false;
            }
            sawSetTokens = true;
        }
        return depth == 0 && sawSetTokens;
    }

    private static bool TryParseExternalFromSource(string sql, ref int i, out ExternalForm form, out string path)
    {
        form = default;
        path = "";
        SkipWs(sql, ref i);
        if (i < sql.Length && sql[i] == '[')
        {
            int end = sql.IndexOf(']', i + 1);
            if (end < 0)
            {
                return false;
            }
            string connect = sql[(i + 1)..end];
            i = end + 1;
            SkipWs(sql, ref i);
            if (i >= sql.Length || sql[i] != '.')
            {
                return false;
            }
            i++;
            if (!TakeIdentifier(sql, ref i))
            {
                return false;
            }
            if (!TryExtractAccessDatabaseConnect(connect, out path))
            {
                return false;
            }
            form = ExternalForm.BracketDot;
            return true;
        }
        if (!TakeIdentifier(sql, ref i) || !TakeWord(sql, ref i, "IN"))
        {
            return false;
        }
        if (!TakeSingleQuoted(sql, ref i, out string inText))
        {
            return false;
        }
        if (inText.Length > 0)
        {
            SkipWs(sql, ref i);
            if (i < sql.Length && sql[i] == '[')
            {
                return false;
            }
            form = ExternalForm.InPath;
            path = inText;
            return true;
        }
        SkipWs(sql, ref i);
        if (i >= sql.Length || sql[i] != '[')
        {
            return false;
        }
        int closeBracket = sql.IndexOf(']', i + 1);
        if (closeBracket < 0)
        {
            return false;
        }
        string bracketConnect = sql[(i + 1)..closeBracket];
        i = closeBracket + 1;
        if (!TryExtractAccessDatabaseConnect(bracketConnect, out path))
        {
            return false;
        }
        form = ExternalForm.InEmptyWithConnect;
        return true;
    }

    private static bool TryExtractAccessDatabaseConnect(string connect, out string path)
    {
        path = "";
        int semi = connect.IndexOf(';');
        if (semi < 0)
        {
            return false;
        }
        string prefix = connect[..semi].Trim();
        if (prefix.Length > 0 && !prefix.Equals("MS Access", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        string rest = connect[(semi + 1)..];
        if (rest.Contains(';'))
        {
            return false;
        }
        int eq = rest.IndexOf('=');
        if (eq <= 0 || !rest[..eq].Trim().Equals("DATABASE", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        path = rest[(eq + 1)..].Trim();
        return path.Length > 0;
    }

    private static bool ScanToTopLevelFrom(string sql, ref int i) => ScanToTopLevelFromWithStart(sql, ref i, out _);

    private static bool ScanToTopLevelFromWithStart(string sql, ref int i, out int fromStart)
    {
        fromStart = -1;
        int depth = 0;
        bool sawProjection = false;
        while (i < sql.Length)
        {
            SkipWs(sql, ref i);
            if (i >= sql.Length)
            {
                return false;
            }
            if (depth == 0 && sawProjection)
            {
                if (PeekWord(sql, i, "INTO"))
                {
                    return false;
                }
                int candidateStart = i;
                if (TakeWord(sql, ref i, "FROM"))
                {
                    fromStart = candidateStart;
                    return true;
                }
            }
            if (!AdvanceToken(sql, ref i, ref depth))
            {
                return false;
            }
            sawProjection = true;
        }
        return false;
    }

    private static bool ScanColumnList(string sql, ref int i)
    {
        bool any = false;
        while (true)
        {
            if (!TakeIdentifier(sql, ref i))
            {
                return false;
            }
            any = true;
            SkipWs(sql, ref i);
            if (i < sql.Length && sql[i] == ',')
            {
                i++;
                continue;
            }
            if (i < sql.Length && sql[i] == ')')
            {
                i++;
                return any;
            }
            return false;
        }
    }

    private static bool ScanOrderByClause(string sql, ref int i)
    {
        while (true)
        {
            if (!TakeIdentifier(sql, ref i))
            {
                return false;
            }
            _ = TakeWord(sql, ref i, "ASC") || TakeWord(sql, ref i, "DESC");
            SkipWs(sql, ref i);
            if (i < sql.Length && sql[i] == ',')
            {
                i++;
                continue;
            }
            return true;
        }
    }

    private static bool AdvanceToken(string sql, ref int i, ref int depth)
    {
        char c = sql[i];
        if (c is '\'' or '"')
        {
            return TakeQuoted(sql, ref i, c, out _);
        }
        if (c == '[')
        {
            int end = sql.IndexOf(']', i + 1);
            if (end < 0)
            {
                return false;
            }
            i = end + 1;
            return true;
        }
        if (c == '(')
        {
            depth++;
            i++;
            return true;
        }
        if (c == ')')
        {
            if (depth == 0)
            {
                return false;
            }
            depth--;
            i++;
            return true;
        }
        if (char.IsLetter(c) || c == '_')
        {
            i++;
            while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_'))
            {
                i++;
            }
            return true;
        }
        if (char.IsDigit(c))
        {
            i++;
            while (i < sql.Length && (char.IsDigit(sql[i]) || sql[i] == '.'))
            {
                i++;
            }
            return true;
        }
        i++;
        return true;
    }

    private static void SkipWs(string sql, ref int i)
    {
        while (i < sql.Length && char.IsWhiteSpace(sql[i]))
        {
            i++;
        }
    }

    private static bool PeekWord(string sql, int i, string keyword)
    {
        if (i + keyword.Length > sql.Length || !sql.AsSpan(i, keyword.Length).Equals(keyword, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        int after = i + keyword.Length;
        return after == sql.Length || (!char.IsLetterOrDigit(sql[after]) && sql[after] != '_');
    }

    private static bool TakeWord(string sql, ref int i, string keyword)
    {
        SkipWs(sql, ref i);
        if (!PeekWord(sql, i, keyword))
        {
            return false;
        }
        i += keyword.Length;
        return true;
    }

    private static bool TakeIdentifier(string sql, ref int i)
    {
        SkipWs(sql, ref i);
        if (i >= sql.Length)
        {
            return false;
        }
        if (sql[i] == '[')
        {
            int end = sql.IndexOf(']', i + 1);
            if (end <= i + 1)
            {
                return false;
            }
            i = end + 1;
            return true;
        }
        if (!char.IsLetter(sql[i]) && sql[i] != '_')
        {
            return false;
        }
        i++;
        while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_'))
        {
            i++;
        }
        return true;
    }

    private static bool TakeSingleQuoted(string sql, ref int i, out string value)
    {
        SkipWs(sql, ref i);
        return TakeQuoted(sql, ref i, '\'', out value);
    }

    private static bool TakeQuoted(string sql, ref int i, char quote, out string value)
    {
        value = "";
        if (i >= sql.Length || sql[i] != quote)
        {
            return false;
        }
        i++;
        int start = i;
        System.Text.StringBuilder? sb = null;
        while (i < sql.Length)
        {
            if (sql[i] == quote)
            {
                if (i + 1 < sql.Length && sql[i + 1] == quote)
                {
                    sb ??= new System.Text.StringBuilder(sql[start..i]);
                    sb.Append(quote);
                    i += 2;
                    continue;
                }
                value = sb is null ? sql[start..i] : sb.ToString();
                i++;
                return true;
            }
            sb?.Append(sql[i]);
            i++;
        }
        return false;
    }

    private static bool TryParseInsertSelectLocalSourceWithTargetIn(string sql, out string targetPath, out string localSourceTable)
    {
        targetPath = "";
        localSourceTable = "";
        int i = 0;
        SkipWs(sql, ref i);
        if (!TakeWord(sql, ref i, "INSERT") || !TakeWord(sql, ref i, "INTO") || !TakeIdentifier(sql, ref i))
        {
            return false;
        }
        SkipWs(sql, ref i);
        if (i >= sql.Length || sql[i] != '(')
        {
            return false;
        }
        i++;
        if (!ScanColumnList(sql, ref i))
        {
            return false;
        }
        if (!TakeWord(sql, ref i, "IN") || !TakeSingleQuoted(sql, ref i, out targetPath) || targetPath.Length == 0)
        {
            return false;
        }
        if (!TakeWord(sql, ref i, "SELECT") || !ScanToTopLevelFrom(sql, ref i))
        {
            return false;
        }
        if (!TakeIdentifierText(sql, ref i, out localSourceTable))
        {
            return false;
        }
        return ScanSimpleWhereAndEnd(sql, ref i);
    }

    private static bool TryParseDeleteWithIn(string sql, out string targetPath)
    {
        targetPath = "";
        int i = 0;
        SkipWs(sql, ref i);
        if (!TakeWord(sql, ref i, "DELETE") || !TakeWord(sql, ref i, "FROM") || !TakeIdentifier(sql, ref i))
        {
            return false;
        }
        if (!TakeWord(sql, ref i, "IN") || !TakeSingleQuoted(sql, ref i, out targetPath) || targetPath.Length == 0)
        {
            return false;
        }
        return ScanSimpleWhereAndEnd(sql, ref i);
    }

    private static bool TryParseSelectIntoTargetIn(string sql, out string targetPath, out string localSourceTable)
    {
        targetPath = "";
        localSourceTable = "";
        int i = 0;
        SkipWs(sql, ref i);
        if (!TakeWord(sql, ref i, "SELECT"))
        {
            return false;
        }
        int depth = 0;
        bool sawProjection = false;
        bool foundInto = false;
        while (i < sql.Length)
        {
            SkipWs(sql, ref i);
            if (i >= sql.Length)
            {
                break;
            }
            if (depth == 0 && sawProjection && TakeWord(sql, ref i, "INTO"))
            {
                foundInto = true;
                break;
            }
            if (PeekDisallowedClauseWord(sql, i, disallowStar: true))
            {
                return false;
            }
            if (!AdvanceToken(sql, ref i, ref depth))
            {
                return false;
            }
            sawProjection = true;
        }
        if (!foundInto || !TakeIdentifier(sql, ref i) || !TakeWord(sql, ref i, "IN") || !TakeSingleQuoted(sql, ref i, out targetPath) || targetPath.Length == 0)
        {
            return false;
        }
        if (!TakeWord(sql, ref i, "FROM") || !TakeIdentifierText(sql, ref i, out localSourceTable))
        {
            return false;
        }
        return ScanSimpleWhereAndEnd(sql, ref i);
    }

    private static bool ScanSimpleWhereAndEnd(string sql, ref int i)
    {
        SkipWs(sql, ref i);
        if (!TakeWord(sql, ref i, "WHERE"))
        {
            return false;
        }
        int depth = 0;
        bool sawWhereTokens = false;
        while (i < sql.Length)
        {
            SkipWs(sql, ref i);
            if (i >= sql.Length)
            {
                break;
            }
            if (depth == 0 && sql[i] == ';')
            {
                i++;
                SkipWs(sql, ref i);
                return sawWhereTokens && i == sql.Length;
            }
            if (PeekDisallowedClauseWord(sql, i, disallowStar: false))
            {
                return false;
            }
            if (!AdvanceToken(sql, ref i, ref depth))
            {
                return false;
            }
            sawWhereTokens = true;
        }
        return depth == 0 && sawWhereTokens;
    }

    private static bool TakeIdentifierText(string sql, ref int i, out string name)
    {
        name = "";
        SkipWs(sql, ref i);
        int start = i;
        if (!TakeIdentifier(sql, ref i))
        {
            return false;
        }
        string raw = sql[start..i];
        name = raw.Length >= 2 && ((raw[0] == '[' && raw[^1] == ']') || (raw[0] == '`' && raw[^1] == '`'))
            ? raw[1..^1]
            : raw;
        return name.Length > 0;
    }

    private static bool PeekDisallowedClauseWord(string sql, int i, bool disallowStar)
    {
        if (i >= sql.Length)
        {
            return false;
        }
        if (disallowStar && sql[i] == '*')
        {
            return true;
        }
        if (!char.IsLetter(sql[i]) && sql[i] != '_')
        {
            return false;
        }
        int end = i + 1;
        while (end < sql.Length && (char.IsLetterOrDigit(sql[end]) || sql[end] == '_'))
        {
            end++;
        }
        ReadOnlySpan<char> word = sql.AsSpan(i, end - i);
        return word.Equals("ORDER", StringComparison.OrdinalIgnoreCase)
            || word.Equals("GROUP", StringComparison.OrdinalIgnoreCase)
            || word.Equals("HAVING", StringComparison.OrdinalIgnoreCase)
            || word.Equals("UNION", StringComparison.OrdinalIgnoreCase)
            || word.Equals("SELECT", StringComparison.OrdinalIgnoreCase)
            || word.Equals("IN", StringComparison.OrdinalIgnoreCase)
            || word.Equals("EXISTS", StringComparison.OrdinalIgnoreCase)
            || (disallowStar && (word.Equals("DISTINCT", StringComparison.OrdinalIgnoreCase)
                || word.Equals("DISTINCTROW", StringComparison.OrdinalIgnoreCase)
                || word.Equals("TOP", StringComparison.OrdinalIgnoreCase)));
    }
}
