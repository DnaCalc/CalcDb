using System.Diagnostics.CodeAnalysis;

using CalcDb.Catalog;
using CalcDb.Expressions;
using CalcDb.Expressions.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql;

/// <summary>
/// A writable database for single-table SQL action execution (W-07/actions; II-11 §§22–28): extends <see cref="ISqlDatabase"/>
/// with the workspace's transaction coordinator, each table's shared <see cref="TableEditContext"/> and writable
/// <see cref="TableCursor"/>, routing every row change through the existing ISAM edit frame and publication path.
/// </summary>
public interface ISqlActionDatabase : ISqlDatabase
{
    /// <summary>Whether the database handle was opened read-only.</summary>
    bool ReadOnly { get; }

    /// <summary>The Workspace transaction coordinator that owns frames, locks, overlays and publication.</summary>
    TransactionCoordinator Workspace { get; }

    /// <summary>The shared edit state of local table <paramref name="tableName"/>, or null with the reason.</summary>
    TableEditContext? EditContext(string tableName, out string? failure);

    /// <summary>A table cursor over <paramref name="table"/> for <see cref="EditFrame"/>, or null with the reason.</summary>
    TableCursor? OpenCursor(TableDefinition table, out string? failure);
}

/// <summary>Whether an action ran via DAO <c>Database.Execute</c>, DAO <c>QueryDef.Execute</c>, ADO <c>Connection.Execute</c>, or ADO <c>Command.Execute</c>.</summary>
public enum ActionErrorSource : byte
{
    Database,
    QueryDef,
    Ado,
    AdoCommand,
}

/// <summary>
/// The outcome of executing a SQL action or DDL statement: <see cref="RecordsAffected"/> (always 0 on failure: R-SQL-2
/// SQL-ACT-FAIL, <c>r-sql-2-3/act-records-affected</c>), any <see cref="SqlFailure"/> (ACE error or named
/// <c>NotModelled.*</c> refusal), and <see cref="PreservesRecordsAffected"/> (true for a successful DDL statement,
/// which does not replace the database's last successful DML count).
/// </summary>
public readonly record struct ActionOutcome(int RecordsAffected, SqlFailure? Failure, bool PreservesRecordsAffected = false, long? LastIdentity = null)
{
    public bool Succeeded => Failure is null;

    public static ActionOutcome Ok(int recordsAffected, long? lastIdentity = null) => new(recordsAffected, null, PreservesRecordsAffected: false, LastIdentity: lastIdentity);

    /// <summary>Successful DDL statement: leaves the caller's last successful DML <c>RecordsAffected</c> intact (<see cref="RecordsAffectedState"/>).</summary>
    public static ActionOutcome OkDdl() => new(0, null, PreservesRecordsAffected: true);

    public static ActionOutcome Fail(SqlFailure failure) => new(0, failure, PreservesRecordsAffected: false);
}

/// <summary>
/// Tracks <c>RecordsAffected</c> across <c>Execute</c> calls on a DAO <c>Database</c> (or <c>QueryDef</c>).
/// A successful DML statement updates both <see cref="Current"/> and the remembered last successful DML count;
/// a successful DDL statement (<see cref="ActionOutcome.PreservesRecordsAffected"/>) sets <see cref="Current"/> to
/// that last successful DML count (0 before any DML has succeeded);
/// a failed statement sets <see cref="Current"/> to 0 (R-SQL-2 SQL-ACT-FAIL) without clearing the remembered DML count,
/// so a later successful DDL still reads the last successful DML count
/// (<c>r-def-expr-sql/ddl-counter-seed-increment</c> #88-89, #168-169, #248-249, #328-360, #449-450, #539-540, #660-661;
/// <c>r-sql-2-3/act-ddl-columns-indexes</c> #16-17, #31-32, #41-72, #81-82, #91-92).
/// </summary>
public struct RecordsAffectedState
{
    private int _lastDml;

    /// <summary>The value <c>RecordsAffected</c> currently reads.</summary>
    public int Current { get; private set; }

    /// <summary>Apply a completed (non-<c>NotModelled</c>) <see cref="ActionOutcome"/>.</summary>
    public void Apply(ActionOutcome outcome)
    {
        if (outcome.Failure is not null)
        {
            Current = 0;
        }
        else if (outcome.PreservesRecordsAffected)
        {
            Current = _lastDml;
        }
        else
        {
            _lastDml = outcome.RecordsAffected;
            Current = outcome.RecordsAffected;
        }
    }

    /// <summary>Record a failure before <see cref="ActionExecutor"/> ran (SQL-ACT-FAIL: reads 0, preserves last DML).</summary>
    public void Fail() => Current = 0;
}

/// <summary>
/// Single-table SQL action executor (W-07/actions; II-11 §§22–28; R-SQL-2 SQL-ACT-SELECT/UPDATE/INSERT/DELETE,
/// SQL-CONTINUE, SQL-ACT-FAIL, ACT-SEL-01/02, ACT-INS-01..03, ACT-UPD-01/03/04; R-ERR-1 ERR-PARTIAL; R-TXN-1 TXN-STMT).
/// Executes <c>INSERT INTO … VALUES</c>, <c>INSERT INTO … SELECT</c>, <c>UPDATE … SET … [WHERE …]</c>, and
/// <c>DELETE […] FROM … [WHERE …]</c> through the existing ISAM <see cref="EditFrame"/> and
/// <see cref="TransactionCoordinator"/> publication path. Every conversion, error disposition and partial-failure rule
/// cites its retained ACE record; unrecorded cases and ISAM/Com boundaries return explicit named <c>NotModelled.*</c>
/// outcomes without guessing.
/// </summary>
public static unsafe class ActionExecutor
{
    /// <summary>DAO RecordsetOptionEnum bits admitted by Execute (r-sql-2-3/act-upd-join, act-records-affected, SQL-ACT-FAIL; r-cat-1b/qd-passthrough-option-adhoc).</summary>
    private const int DbInconsistent = 16;
    private const int DbConsistent = 32;
    private const int DbSqlPassThrough = 64;
    private const int DbFailOnError = 128;
    private const int AdmittedOptionsMask = DbInconsistent | DbConsistent | DbFailOnError;

    /// <summary>Whether <paramref name="source"/> is an ADO route (<c>Connection.Execute</c> or <c>Command.Execute</c>).</summary>
    internal static bool IsAdo(ActionErrorSource source) => source is ActionErrorSource.Ado or ActionErrorSource.AdoCommand;

    /// <summary>Bind and execute a parser-owned <see cref="DdlParseResult"/> without re-parsing (Wave 23A).</summary>
    public static ActionOutcome Execute(
        DdlParseResult parsedDdl,
        ISqlActionDatabase database,
        int options = 0,
        ActionErrorSource source = ActionErrorSource.Database,
        Func<SqlFailure, bool>? acceptsFailure = null,
        bool abortOnSuccess = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(parsedDdl);
        bool expectedAdoCheck = source == ActionErrorSource.Ado;
        if (parsedDdl.AllowAdoCheck != expectedAdoCheck)
        {
            throw new ArgumentException(
                $"DdlParseResult dialect mismatch: parsed with allowAdoCheck={parsedDdl.AllowAdoCheck}, executed on route {source}.",
                nameof(parsedDdl));
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (parsedDdl.NormalizationFailed)
        {
            return ActionOutcome.Fail(parsedDdl.Failure!);
        }
        return abortOnSuccess
            ? ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.AdoRecordsetOpenAction", "Action SQL in Recordset.Open (only the failing case is recorded in r-ado-1b/errors-by-route #49-50)"))
            : DdlExecutor.Execute(parsedDdl, database, options, source, acceptsFailure);
    }

    /// <summary>Parse, bind and execute a SQL action or DDL statement.</summary>
    public static ActionOutcome Execute(
        string sql,
        ISqlActionDatabase database,
        int options = 0,
        IReadOnlyList<NativeVariant?>? parameters = null,
        ActionErrorSource source = ActionErrorSource.Database,
        Func<SqlFailure, bool>? acceptsFailure = null,
        bool abortOnSuccess = false,
        CancellationToken cancellationToken = default)
    {
        string normalized = sql;
        if (!SqlParser.NormalizeSource(ref normalized, out SqlFailure? normFail))
        {
            return ActionOutcome.Fail(normFail!);
        }
        if (DdlParser.IsDdlLeadingKeyword(normalized))
        {
            return abortOnSuccess
                ? ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.AdoRecordsetOpenAction", "Action SQL in Recordset.Open (only the failing case is recorded in r-ado-1b/errors-by-route #49-50)"))
                : DdlExecutor.Execute(normalized, database, options, source, acceptsFailure);
        }
        if (source is ActionErrorSource.Database or ActionErrorSource.Ado)
        {
            if (!ActionParser.IsSqlStatement(normalized))
            {
                if (database.IsQuery(normalized))
                {
                    return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Bind, "NotModelled.SavedQueryByName", $"Database.Execute of saved query '{normalized}' requires saved-query catalog dispatch"));
                }
                // r-def-expr-sql/sql-unsupported-statements, r-err-1b/sql-syntax-selec: non-SQL text is looked up as a query name and fails 3078.
                return ActionOutcome.Fail(SqlFailure.Ace(SqlPhase.Bind, 3078, $"The Microsoft Access database engine cannot find the input table or query '{normalized}'. Make sure it exists and that its name is spelled correctly."));
            }
        }
        if (ActionParser.IsMakeTable(normalized))
        {
            if (abortOnSuccess)
            {
                return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.AdoRecordsetOpenAction", "Action SQL in Recordset.Open (only the failing case is recorded in r-ado-1b/errors-by-route #49-50)"));
            }
            if (source is not (ActionErrorSource.Database or ActionErrorSource.Ado or ActionErrorSource.QueryDef))
            {
                return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.MakeTableRoute", $"SELECT ... INTO via {source} is not recorded"));
            }
            if (database.Workspace.Depth > 0)
            {
                return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.TransactionalDdlOverlay", "SELECT ... INTO inside an active Workspace transaction is not yet visible to subsequent catalog reads"));
            }
        }
        BoundAction? plan = BoundAction.Prepare(sql, database, out SqlFailure? failure);
        if (plan is null)
        {
            return ActionOutcome.Fail(failure!);
        }
        using (plan)
        {
            return Execute(plan, database, options, parameters, source, acceptsFailure, abortOnSuccess, cancellationToken: cancellationToken);
        }
    }

    /// <summary>Execute a bound single-table action plan.</summary>
    public static ActionOutcome Execute(
        BoundAction plan,
        ISqlActionDatabase database,
        int options = 0,
        IReadOnlyList<NativeVariant?>? parameters = null,
        ActionErrorSource source = ActionErrorSource.Database,
        Func<SqlFailure, bool>? acceptsFailure = null,
        bool abortOnSuccess = false,
        bool allowRecordedDaoBigIntParameters = false,
        CancellationToken cancellationToken = default)
    {
        bool validPassThrough = (options & DbSqlPassThrough) != 0 && source == ActionErrorSource.Database;
        int checkOptions = validPassThrough ? (options & ~DbSqlPassThrough) : options;
        if ((checkOptions & ~AdmittedOptionsMask) != 0)
        {
            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.ExecuteOptions", $"Execute options 0x{options:X} outside dbFailOnError/dbConsistent/dbInconsistent (or dbSQLPassThrough on Database)"));
        }
        if (database.ReadOnly)
        {
            if (plan.Kind == ActionKind.MakeTable && source == ActionErrorSource.Database && (options & DbFailOnError) != 0)
            {
                // r-q52-ddl-make-domain/maketable-errors-dao-accdb, maketable-errors-dao-mdb call 35: SELECT ... INTO with dbFailOnError on read-only DB -> 3027.
                return ActionOutcome.Fail(SqlFailure.Ace(SqlPhase.Execute, 3027, SqlMessages.CannotUpdateReadOnly));
            }
            // r-fix-cursor-dao/lock-readonly-db-insert-failonerror shows a read-only handle succeeding when the same
            // process already holds a read-write open; pure DAO read-only refusal is decided by r-q18-statements/ro-ins-fail
            // and ro-ins-plain (INSERT ... VALUES -> 3073) and r-q43-schema-lval-index/ro-ddl-disc-accdb (UPDATE -> 3073
            // call 15, DELETE -> 3086 call 16). INSERT ... SELECT and ADO Mode=Read DML have no retained read-only record
            // and keep ReadOnlyInfo null.
            ReadOnlyActionInfo? readOnlyInfo = IsAdo(source)
                ? null
                : plan.Kind switch
                {
                    ActionKind.InsertValues or ActionKind.Update =>
                        new ReadOnlyActionInfo(3073, SqlMessages.NotUpdateable, plan.TargetName),
                    ActionKind.Delete =>
                        new ReadOnlyActionInfo(3086, SqlMessages.CouldNotDeleteFromTables, plan.TargetName),
                    _ => null,
                };
            return ActionOutcome.Fail(
                SqlFailure.Open(SqlPhase.Execute, "NotModelled.ReadOnlyAction", "Execute on a read-only Database handle") with
                {
                    ReadOnlyInfo = readOnlyInfo,
                });
        }
        if (plan.ParametersFailure is { } pf)
        {
            return ActionOutcome.Fail(pf);
        }

        int missing = 0;
        for (int i = 0; i < plan.Parameters.Count; i++)
        {
            // evidence/r-q49-dt2-draftprops/dt2-params-dao-querydef-accdb: a DateTime2 parameter (DaoType 20) set via
            // VT_DATE coerces to VT_DECIMAL and still counts as missing (3061) at Execute.
            // evidence/r-wire/create-param (deb6f0bf2e.a1 #422-#423): a LongBinary parameter (DaoType 11) set via
            // empty VT_ARRAY|VT_UI1 [0+0] stores a null SAFEARRAY and counts as missing (3061) at Execute.
            bool absent = parameters is null || i >= parameters.Count || parameters[i] is null
                || (plan.Parameters[i].DaoType == 20 && parameters[i]!.Value.Vt == (ushort)VarType.Decimal)
                || (plan.Parameters[i].DaoType == 11 && parameters[i]!.Value.Vt == (ushort)(VarType.Array | VarType.UI1) && parameters[i]!.Value.Pointer == 0);
            if (absent)
            {
                missing++;
            }
        }
        if (missing > 0)
        {
            // qualified.md R-SQL-1 SQL-B, r-cat-1b/qd-execute-param-action, r-sql-2-3/act-qdef-params,
            // evidence/r-q49-dt2-draftprops/dt2-params-dao-querydef-accdb call 292 (QDtIns: 1 of 2 set -> "Expected 2.").
            return ActionOutcome.Fail(SqlFailure.Ace(SqlPhase.Execute, 3061, SqlMessages.TooFewParameters(plan.Parameters.Count)));
        }
        if (!TryBindRecordedBigIntParameters(
                plan,
                options,
                source,
                abortOnSuccess,
                allowRecordedDaoBigIntParameters,
                parameters,
                out bool[]? zeroOutBigIntParams,
                out SqlFailure? bigIntFailure))
        {
            return ActionOutcome.Fail(bigIntFailure!);
        }

        var paramValues = new NativeVariant[plan.Parameters.Count];
        for (int i = 0; i < paramValues.Length; i++)
        {
            paramValues[i] = zeroOutBigIntParams is not null && zeroOutBigIntParams[i]
                ? new NativeVariant { Vt = (ushort)VarType.I8, Int64 = 0 }
                : SelectValues.Copy(parameters![i]!.Value);
        }

        bool failOnError = (options & DbFailOnError) != 0;
        if (plan.Kind == ActionKind.MakeTable)
        {
            try
            {
                return ExecuteMakeTable(plan, database, failOnError, paramValues, source, acceptsFailure);
            }
            finally
            {
                ClearAll(paramValues);
            }
        }
        if (abortOnSuccess && plan.Kind != ActionKind.InsertValues)
        {
            ClearAll(paramValues);
            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.AdoRecordsetOpenAction", "Action SQL in Recordset.Open (only the failing case is recorded in r-ado-1b/errors-by-route #49-50)"));
        }
        // R-TXN-1 TXN-STMT (task sjws): the statement publishes once, at its end, what it changed, also the rows before a
        // failure; inside a BeginTrans level its changes join the level. When a failure is unmodelled or the caller
        // refuses to answer it, abort the statement cleanly so nothing is written or left staged.
        using StatementScope statement = database.Workspace.BeginStatement(
            isInsertSelect: plan.Kind == ActionKind.InsertSelect && plan.SourceSelect is not null,
            speculative: abortOnSuccess);
        try
        {
            ActionOutcome outcome = plan.Kind switch
            {
                ActionKind.InsertValues => ExecuteInsertValues(plan, database, failOnError, paramValues, source, isInsertValues: true, abortOnSuccess: abortOnSuccess),
                ActionKind.InsertSelect => ExecuteInsertSelect(plan, database, failOnError, paramValues, source, acceptsFailure),
                ActionKind.Update => ExecuteUpdate(plan, database, failOnError, paramValues, source),
                ActionKind.Delete => ExecuteDelete(plan, database, failOnError, paramValues, acceptsFailure),
                _ => ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.ActionKind", plan.Kind.ToString())),
            };
            if (abortOnSuccess)
            {
                statement.Abort();
                return outcome.Failure is { } probeFail && !probeFail.IsNotModelled
                    ? outcome
                    : ActionOutcome.Fail(SqlFailure.Open(
                        SqlPhase.Execute,
                        "NotModelled.AdoRecordsetOpenAction",
                        "Action SQL in Recordset.Open (only the failing case is recorded in r-ado-1b/errors-by-route #49-50)"));
            }
            if (outcome.Failure is { } fail)
            {
                if (!CallerAcceptsFailure(fail, acceptsFailure))
                {
                    statement.Abort();
                    return outcome;
                }
                // evidence/r-txn-1/exhaust-locks-commit (9cb3f53f2b.a1 calls 15, 24: Big TotalV=0 while earlier T edits commit),
                // evidence/r-q94-ready-gate/maxlocksperfile-and-copyfromrecordset-shape-accdb (53113f13f1.a1 calls 65, 74):
                // At depth >= 1 (inside BeginTrans), 3035 MaxLocksPerFile exhaustion rolls back only the failing
                // statement while preserving earlier changes in the enclosing transaction; at depth 0, earlier
                // updated rows before 3035 publish via statement.Complete() (evidence/r-txn-1b/implicit-exhaustion-failonerror
                // and evidence/r-txn-1b/implicit-exhaustion-nofail SUM=510; 53113f13f1.a1 calls 44/58 SUM=22 / SUM=84).
                if (fail.Number == 3035 && database.Workspace.Depth > 0)
                {
                    statement.Abort();
                    return outcome;
                }
            }
            if (cancellationToken.IsCancellationRequested)
            {
                statement.Abort();
                return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.Canceled", "Operation canceled."));
            }
            ResolutionOutcome published = statement.Complete();
            return !published.Succeeded
                ? ActionOutcome.Fail(MapResolutionFailure(published))
                : outcome;
        }
        finally
        {
            ClearAll(paramValues);
        }
    }

    private static bool CallerAcceptsFailure(SqlFailure failure, Func<SqlFailure, bool>? acceptsFailure) =>
        !failure.IsNotModelled && (acceptsFailure is null || acceptsFailure(failure));

    // ---- SELECT ... INTO target FROM ... (MakeTable) -------------------------------------------------------------------

    private static ActionOutcome ExecuteMakeTable(
        BoundAction plan,
        ISqlActionDatabase database,
        bool failOnError,
        NativeVariant[] paramValues,
        ActionErrorSource errorSource,
        Func<SqlFailure, bool>? acceptsFailure)
    {
        if (errorSource is not (ActionErrorSource.Database or ActionErrorSource.Ado or ActionErrorSource.QueryDef))
        {
            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.MakeTableRoute", $"SELECT ... INTO via {errorSource} is not recorded"));
        }
        if (database is not ISqlSchemaDatabase schemaDb)
        {
            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.SchemaHost", "database host does not implement ISqlSchemaDatabase"));
        }
        if (database.Workspace.Depth > 0)
        {
            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.TransactionalDdlOverlay", "SELECT ... INTO inside an active Workspace transaction is not yet visible to subsequent catalog reads"));
        }
        SchemaWriter? writer = schemaDb.OpenSchemaWriter(out string? writerFailure);
        if (writer is null)
        {
            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.SchemaWriter", writerFailure ?? "SchemaWriter unavailable"));
        }
        if (schemaDb.PageCount >= 510
            && (!writer.IsVerifiedAccdb
                || plan.MakeTableFields.Any(static f => f.Type is NewFieldType.BigInt or NewFieldType.DateTime2)))
        {
            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.SchemaWriterInlineMapRange", $"file has {schemaDb.PageCount} pages; SELECT ... INTO past page 510 is only recorded on ACCDB without BigInt/DateTime2"));
        }

        SchemaRoute route = errorSource == ActionErrorSource.Ado ? SchemaRoute.Ado : SchemaRoute.Sql;
        var createRequest = new CreateTableRequest(plan.TargetName, plan.MakeTableFields, route, IsMakeTable: true);

        if (plan.HasDuplicateMakeTableField)
        {
            if (route == SchemaRoute.Ado)
            {
                return ActionOutcome.Fail(SqlFailure.Open(
                    SqlPhase.Execute,
                    "NotModelled.MakeTableAdoDuplicateField",
                    $"SELECT ... INTO duplicate output column on ADO route for '{plan.TargetName}' is not recorded (r-q52-ddl-make-domain/maketable-ado-*)"));
            }
            // r-q52-ddl-make-domain/maketable-errors-dao-accdb, maketable-errors-dao-mdb call 22: SELECT ID, Qty AS ID INTO MT_DupCol
            // fails 3191 after SchemaWriter's 2-commit UniqueEntryCount rollback.
            SqlFailure dupFail = SqlFailure.Ace(SqlPhase.Execute, 3191, SqlMessages.CannotDefineFieldMoreThanOnce);
            if (!CallerAcceptsFailure(dupFail, acceptsFailure))
            {
                return ActionOutcome.Fail(dupFail);
            }
            ulong dupNow = schemaDb.NowDateBits();
            SchemaOutcome dupOutcome = writer.CreateTable(database.Workspace, createRequest, dupNow, dupNow);
            if (dupOutcome.PublishedAny)
            {
                DdlExecutor.NotifySchemaPublished(schemaDb, dupOutcome.ExtentPages);
            }
            return ActionOutcome.Fail(dupFail);
        }

        // Materialize all source rows before creating the target table so row-level expression failures
        // (e.g. 94 Invalid use of Null in r-q47/bi-select-into-accdb, 3071 in r-q49/dt2-select-into-accdb,
        // 3464 in r-q47/meta-select-into-funcs-accdb) leave no table created.
        var nullableParams = new NativeVariant?[paramValues.Length];
        for (int i = 0; i < paramValues.Length; i++)
        {
            nullableParams[i] = paramValues[i];
        }

        var sourceRows = new List<NativeVariant[]>();
        var sourceIsGuid = new List<bool[]>();
        var sourceRowHadError = new List<bool>();
        var convertedRows = new List<NativeVariant[]>();
        try
        {
            using (SelectCursor? source = SelectCursor.OpenCore(plan.SourceSelect!, database, ResultKind.Snapshot, nullableParams, observableColumns: null, out SqlFailure? selectFail, queryTextRoundTrip: false, skipDeletedRows: true))
            {
                if (source is null)
                {
                    return ActionOutcome.Fail(selectFail!);
                }
                int width = plan.MakeTableFields.Count;
                for (MoveOutcome move = source.MoveFirst(); move == MoveOutcome.Moved; move = source.MoveNext())
                {
                    var row = new NativeVariant[width];
                    var rowIsGuid = new bool[width];
                    bool rowHadError = false;
                    bool rowDeleted = false;
                    for (int c = 0; c < width; c++)
                    {
                        if (!source.Read(c, out NativeVariant v, out SqlFailure? readFail))
                        {
                            if (readFail!.IsNotModelled)
                            {
                                ClearAll(row);
                                return ActionOutcome.Fail(readFail);
                            }
                            if (readFail.Number == 3167)
                            {
                                // evidence/r-q106-ready-gate/action-deleted-record-and-multiuser-lock-edges-accdb-mdb
                                // (c25c5afc7d.a1 calls 60, 103 ACCDB; 255, 290 MDB): SELECT ... INTO skips peer-deleted rows cleanly.
                                ClearAll(row);
                                rowDeleted = true;
                                break;
                            }
                            SqlFailure mapped = MapSelectReadFailure(readFail);
                            if (mapped.IsNotModelled)
                            {
                                ClearAll(row);
                                return ActionOutcome.Fail(mapped);
                            }
                            if (!failOnError)
                            {
                                if (errorSource == ActionErrorSource.Database
                                    && mapped.Number == 11
                                    && writer.IsVerifiedAccdb
                                    && plan.MakeTableFields[c].Type != NewFieldType.YesNo)
                                {
                                    // evidence/r-par-1/err-write-statements-bad-row (9d02c772fd.a1 calls 70..79):
                                    // without dbFailOnError, a division-by-zero (11) expression error in ACCDB DAO
                                    // Database.Execute SELECT ... INTO stores Null in the failing nullable column,
                                    // still inserts the row (Count(*) = 240), and excludes it from RecordsAffected (239).
                                    row[c] = new NativeVariant { Vt = (ushort)VarType.Null };
                                    rowIsGuid[c] = false;
                                    rowHadError = true;
                                    continue;
                                }
                                ClearAll(row);
                                return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.MakeTableExpressionErrorWithoutFailOnError", $"SELECT ... INTO read error without dbFailOnError: {mapped}"));
                            }
                            ClearAll(row);
                            return ActionOutcome.Fail(mapped);
                        }
                        row[c] = SelectValues.Copy(v);
                        rowIsGuid[c] = source.LastReadIsGuid;
                    }
                    if (rowDeleted)
                    {
                        continue;
                    }
                    sourceRows.Add(row);
                    sourceIsGuid.Add(rowIsGuid);
                    sourceRowHadError.Add(rowHadError);
                }
                if (source.FetchFailure is { } fetchFail)
                {
                    return ActionOutcome.Fail(fetchFail);
                }
            }

            // Pre-convert all materialized rows against the planned target schema before publishing
            // writer.CreateTable so ConvertForColumn failures and NotModelled refusals never leave an
            // empty orphan table permanently committed on disk (BUG-CRB-009, r-q52-ddl-make-domain/maketable-*).
            if (sourceRows.Count > 0)
            {
                ColumnDescriptor[] plannedColumns = BuildPlannedMakeTableColumns(plan.MakeTableFields, route);
                for (int r = 0; r < sourceRows.Count; r++)
                {
                    NativeVariant[] rawRow = sourceRows[r];
                    var convertedRow = new NativeVariant[rawRow.Length];
                    for (int c = 0; c < rawRow.Length; c++)
                    {
                        if (!ConvertForColumn(
                            rawRow[c],
                            plannedColumns[c],
                            plan.Context,
                            errorSource,
                            out convertedRow[c],
                            out SqlFailure? convFail,
                            allowExtendedDateTimeBytes: true,
                            allowGuidLiteralText: sourceIsGuid[r][c]))
                        {
                            ClearAll(convertedRow);
                            if (!convFail!.IsNotModelled && !failOnError)
                            {
                                return ActionOutcome.Fail(SqlFailure.Open(
                                    SqlPhase.Execute,
                                    "NotModelled.MakeTableExpressionErrorWithoutFailOnError",
                                    $"SELECT ... INTO conversion error without dbFailOnError: {convFail}"));
                            }
                            return ActionOutcome.Fail(convFail);
                        }
                    }
                    convertedRows.Add(convertedRow);
                }
            }

            TextSortOrder? sortOrder = DdlBinder.ResolveDdlSortOrder(database);
            Func<int, bool>? acceptsSchemaError = acceptsFailure is null
                ? null
                : errNum => acceptsFailure(SqlFailure.Ace(SqlPhase.Execute, errNum, FormatMakeTableSchemaError(errNum, plan.TargetName, plan.MakeTableFields, sortOrder)));
            ulong nowBits = schemaDb.NowDateBits();
            SchemaOutcome createOutcome = writer.CreateTable(database.Workspace, createRequest, nowBits, nowBits, acceptsSchemaError);
            if (!createOutcome.Succeeded
                && !createOutcome.PublishedAny
                && DdlExecutor.IsSchemaDatabaseSizeLimit(createOutcome))
            {
                var sizeErr = new MutationError(MutationError.DatabaseSizeLimit, MutationErrorSource.Database);
                if (database.Workspace.TryAutoSealOnSizeLimit(schemaDb.SchemaCache, sizeErr, out MutationError? sealErr, out MutationOpen sealOpen, out string? sealDetail))
                {
                    if (schemaDb.OpenSchemaWriter(out string? retryWriterFailure) is { } retryWriter)
                    {
                        createOutcome = retryWriter.CreateTable(database.Workspace, createRequest, nowBits, nowBits, acceptsSchemaError);
                    }
                    else
                    {
                        return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.SchemaWriter", retryWriterFailure ?? "SchemaWriter unavailable after Large-File Mode auto-seal"));
                    }
                }
                else if (sealErr is { } deniedSeal)
                {
                    return ActionOutcome.Fail(SqlFailure.Ace(SqlPhase.Execute, deniedSeal.Number, deniedSeal.Describe()));
                }
                else if (sealOpen != MutationOpen.None)
                {
                    return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, $"NotModelled.Edit.{sealOpen}", sealDetail ?? sealOpen.ToString()));
                }
                else
                {
                    return ActionOutcome.Fail(SqlFailure.Ace(SqlPhase.Execute, sizeErr.Number, sizeErr.Describe()));
                }
                if (!createOutcome.Succeeded && DdlExecutor.IsSchemaDatabaseSizeLimit(createOutcome))
                {
                    if (createOutcome.PublishedAny)
                    {
                        DdlExecutor.NotifySchemaPublished(schemaDb, createOutcome.ExtentPages);
                    }
                    return ActionOutcome.Fail(SqlFailure.Ace(SqlPhase.Execute, sizeErr.Number, sizeErr.Describe()));
                }
            }
            if (createOutcome.PublishedAny)
            {
                DdlExecutor.NotifySchemaPublished(schemaDb, createOutcome.ExtentPages);
            }
            if (!createOutcome.Succeeded)
            {
                if (createOutcome.Refused is { } refused)
                {
                    if (refused.Error is int errNum)
                    {
                        return ActionOutcome.Fail(SqlFailure.Ace(SqlPhase.Execute, errNum, FormatMakeTableSchemaError(errNum, plan.TargetName, plan.MakeTableFields, sortOrder)));
                    }
                    return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.SchemaWriter", refused.NotWritten ?? "SchemaWriter refused SELECT ... INTO"));
                }
                if (createOutcome.Accepted.Error is { } mutErr)
                {
                    return ActionOutcome.Fail(SqlFailure.Ace(SqlPhase.Execute, mutErr.Number, mutErr.Describe()));
                }
                return ActionOutcome.Fail(SqlFailure.Open(
                    SqlPhase.Execute,
                    $"NotModelled.SchemaAccept.{createOutcome.Accepted.Open}",
                    createOutcome.Accepted.Detail ?? createOutcome.Accepted.Open.ToString()));
            }

            if (convertedRows.Count == 0)
            {
                return ActionOutcome.Ok(0);
            }

            TableDefinition? createdTable = database.Table(plan.TargetName);
            if (createdTable is null)
            {
                return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.MakeTableReload", $"created table '{plan.TargetName}' not visible after catalog reload"));
            }
            TableEditContext? editContext = database.EditContext(plan.TargetName, out string? ctxFailure);
            if (editContext is null)
            {
                return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.EditContext", ctxFailure ?? $"no edit context for '{plan.TargetName}'"));
            }
            TableCursor? cursor = database.OpenCursor(createdTable, out string? cursorFailure);
            if (cursor is null)
            {
                return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.TableCursor", cursorFailure ?? $"could not open cursor on '{plan.TargetName}'"));
            }

            using StatementScope statement = database.Workspace.BeginStatement(isInsertSelect: true);
            using (cursor)
            using (var frame = new EditFrame(editContext, cursor, database.Workspace) { ConflictSource = MutationErrorSource.Database })
            {
                int affected = 0;
                for (int r = 0; r < convertedRows.Count; r++)
                {
                    SqlFailure? rowFail = InsertOneRow(frame, database.Workspace, createdTable.Columns, convertedRows[r], failOnError, out bool inserted, allowEmptyLongBinary: errorSource == ActionErrorSource.AdoCommand);
                    if (rowFail is not null)
                    {
                        statement.Abort();
                        return ActionOutcome.Fail(rowFail);
                    }
                    if (inserted && !sourceRowHadError[r])
                    {
                        affected++;
                    }
                }

                ResolutionOutcome published = statement.Complete();
                return !published.Succeeded
                    ? ActionOutcome.Fail(MapResolutionFailure(published))
                    : ActionOutcome.Ok(affected);
            }
        }
        finally
        {
            foreach (NativeVariant[] row in convertedRows)
            {
                ClearAll(row);
            }
            foreach (NativeVariant[] row in sourceRows)
            {
                ClearAll(row);
            }
        }
    }

    private static ColumnDescriptor[] BuildPlannedMakeTableColumns(IReadOnlyList<NewField> fields, SchemaRoute route)
    {
        var planned = new ColumnDescriptor[fields.Count];
        for (int i = 0; i < fields.Count; i++)
        {
            NewField f = fields[i];
            (byte typeCode, int length, bool isFixed) = f.Type switch
            {
                NewFieldType.YesNo => (NativeTypes.Boolean, 1, true),
                NewFieldType.Byte => (NativeTypes.Byte, 1, true),
                NewFieldType.Short => (NativeTypes.Integer, 2, true),
                NewFieldType.Long => (NativeTypes.Long, 4, !f.VariableLayout),
                NewFieldType.Counter => (NativeTypes.Long, 4, true),
                NewFieldType.Currency => (NativeTypes.Currency, 8, !f.VariableLayout),
                NewFieldType.Single => (NativeTypes.Single, 4, !f.VariableLayout),
                NewFieldType.Double => (NativeTypes.Double, 8, !f.VariableLayout),
                NewFieldType.DateTime => (NativeTypes.DateTime, 8, !f.VariableLayout),
                NewFieldType.Binary => (NativeTypes.Binary, f.Size, true),
                NewFieldType.VarBinary => (NativeTypes.Binary, f.Size, false),
                NewFieldType.Text => (NativeTypes.Text, f.Size * 2, f.FixedLayout),
                NewFieldType.Ole => (NativeTypes.Ole, 0, false),
                NewFieldType.Memo => (NativeTypes.Memo, 0, false),
                NewFieldType.Guid => (NativeTypes.Guid, 16, route == SchemaRoute.Dao),
                NewFieldType.Decimal => (NativeTypes.Numeric, f.VariableLayout ? 13 : 17, !f.VariableLayout),
                NewFieldType.BigInt => (NativeTypes.BigInt, 8, route == SchemaRoute.Dao),
                NewFieldType.DateTime2 => (NativeTypes.ExtendedDateTime, 42, true),
                _ => ((byte)0, 0, false),
            };
            planned[i] = new ColumnDescriptor
            {
                Name = f.Name,
                TypeCode = typeCode,
                PhysicalNumber = i,
                VariableIndex = 0,
                ColumnId = i,
                TypeInfo = 0,
                Flags = isFixed ? (byte)0x01 : (byte)0x02,
                ExtendedFlags = 0,
                FixedOffset = 0,
                Length = length,
                IsFixed = isFixed,
                NumericPrecision = f.Type == NewFieldType.Decimal ? f.Precision : (byte)0,
                NumericScale = f.Type == NewFieldType.Decimal ? f.Scale : (byte)0,
                Ordinal = i,
                IsAutoNumber = f.Type == NewFieldType.Counter,
            };
        }
        return planned;
    }

    internal static string FormatMakeTableSchemaError(
        int errNum,
        string tableName,
        IReadOnlyList<NewField>? fields = null,
        TextSortOrder? sortOrder = null) => errNum switch
        {
            3001 => SqlMessages.InvalidArgument,
            3010 => SqlMessages.TableAlreadyExists(tableName),
            3125 => SqlMessages.InvalidObjectName(tableName),
            3191 => SqlMessages.CannotDefineFieldMoreThanOnce,
            3380 => FormatMakeTableDuplicateFieldError(tableName, fields, sortOrder),
            _ => $"ACE schema error {errNum}",
        };

    private static string FormatMakeTableDuplicateFieldError(
        string tableName,
        IReadOnlyList<NewField>? fields,
        TextSortOrder? sortOrder)
    {
        if (fields is not null)
        {
            var seen = new List<string>(fields.Count);
            foreach (NewField f in fields)
            {
                if (FieldNameComparison.FieldNameClashOf(seen, f.Name, sortOrder, out _) == FieldNameClash.Duplicate)
                {
                    return SqlMessages.FieldAlreadyExists(f.Name, tableName);
                }
                seen.Add(f.Name);
            }
        }
        return $"Field already exists in table '{tableName}'.";
    }

    /// <summary>
    /// Admits the sealed ACE 16 saved-DAO action shape with a declared <c>BigInt</c> (<c>DaoType == 19</c>) parameter
    /// (<c>QBiIns</c>: <c>PARAMETERS pid Long, pv BigInt; INSERT INTO T (ID, B) VALUES (pid, pv);</c> executed via
    /// <c>QueryDef.Execute(128)</c> on a shared read/write ACCDB at transaction depth 0:
    /// <c>evidence/r-q47-bigint-expr-edges/bi-params-dao-querydef-accdb</c>, <c>20a9cbf2ff.a2</c> calls 184–225 and kept
    /// pages 42/44/46, where ACE 16.0.20625.20044 stores exact <c>VT_I8</c> on <c>Parameter.Value</c> but evaluates the
    /// non-Null <c>BigInt</c> parameter as <c>VT_I8 0</c> during execution) and refuses every unrecorded neighbouring
    /// route, option, statement kind, target column type, expression form, or parameter value by name
    /// (<c>NotModelled.BigIntParameterExecution</c>).
    /// </summary>
    private static bool TryBindRecordedBigIntParameters(
        BoundAction plan,
        int options,
        ActionErrorSource source,
        bool abortOnSuccess,
        bool allowRecordedDaoBigIntParameters,
        IReadOnlyList<NativeVariant?>? parameters,
        out bool[]? zeroOutBigIntParams,
        out SqlFailure? failure)
    {
        zeroOutBigIntParams = null;
        failure = null;
        int firstBigInt = -1;
        for (int i = 0; i < plan.Parameters.Count; i++)
        {
            if (plan.Parameters[i].DaoType == 19)
            {
                firstBigInt = i;
                break;
            }
        }
        if (firstBigInt < 0)
        {
            return true;
        }
        SqlFailure Refuse(string detail) =>
            SqlFailure.Open(
                SqlPhase.Execute,
                "NotModelled.BigIntParameterExecution",
                $"executing an action query with bound BigInt parameter '{plan.Parameters[firstBigInt].Name}': {detail}");

        if (!allowRecordedDaoBigIntParameters
            || source != ActionErrorSource.QueryDef
            || abortOnSuccess
            || options != DbFailOnError)
        {
            failure = Refuse("only saved shared ACCDB DAO QueryDef.Execute(dbFailOnError) at transaction depth 0 is recorded (evidence/r-q47-bigint-expr-edges/bi-params-dao-querydef-accdb)");
            return false;
        }
        if (plan.Kind != ActionKind.InsertValues
            || plan.WithOwnerAccess
            || !plan.HasExplicitInsertColumns
            || plan.Subqueries.Count > 0
            || plan.InsertColumns.Count != plan.InsertValues.Count
            || plan.Parameters.Count != 2)
        {
            failure = Refuse("only plain single-table 2-parameter INSERT INTO T (c1, c2) VALUES (...) without WITH OWNERACCESS OPTION is recorded (evidence/r-q47-bigint-expr-edges/bi-params-dao-querydef-accdb)");
            return false;
        }
        var zeroOut = new bool[plan.Parameters.Count];
        int bigIntCount = 0;
        for (int i = 0; i < plan.Parameters.Count; i++)
        {
            QueryParameter p = plan.Parameters[i];
            if (p.DaoType != 19)
            {
                if (!p.Declared || p.DaoType != 4)
                {
                    failure = Refuse($"mixing BigInt with {(p.Declared ? $"DaoType {p.DaoType}" : "undeclared")} parameter '{p.Name}' in an action query is not recorded (only Long + BigInt in bi-params-dao-querydef-accdb)");
                    return false;
                }
                continue;
            }
            if (!p.Declared)
            {
                failure = Refuse("undeclared BigInt parameter in an action query is not recorded");
                return false;
            }
            bigIntCount++;
            if (bigIntCount > 1)
            {
                failure = Refuse("multiple BigInt parameters in an action query are not recorded (only single BigInt param in bi-params-dao-querydef-accdb)");
                return false;
            }
            NativeVariant raw = parameters![i]!.Value;
            if (raw.Vt != (ushort)VarType.I8)
            {
                failure = Refuse($"BigInt action parameter with variant type {(VarType)raw.Vt} is not recorded (only non-Null VT_I8 is recorded in bi-params-dao-querydef-accdb)");
                return false;
            }
            int slot = BoundSelect.ParameterSlot0 + i;
            int useCount = 0;
            for (int v = 0; v < plan.InsertValues.Count; v++)
            {
                ExpressionProgram expr = plan.InsertValues[v];
                if (!expr.UsesSlotInRange(slot, slot + 1))
                {
                    continue;
                }
                if (expr.BareSlot != slot || plan.InsertColumns[v].TypeCode != NativeTypes.BigInt)
                {
                    failure = Refuse($"BigInt action parameter '{p.Name}' must bind directly to a BIGINT target column in INSERT VALUES");
                    return false;
                }
                useCount++;
            }
            if (useCount != 1)
            {
                failure = Refuse($"BigInt action parameter '{p.Name}' used {useCount} times is not recorded (only single direct column binding in bi-params-dao-querydef-accdb)");
                return false;
            }
            zeroOut[i] = true;
        }
        zeroOutBigIntParams = zeroOut;
        return true;
    }

    // ---- INSERT INTO ... VALUES (...) ----------------------------------------------------------------------------------

    private static bool IsUnsupportedLang9999IndexedTextColumn(TableDefinition table, int physicalNumber)
    {
        for (int i = 0; i < table.PhysicalIndexes.Count; i++)
        {
            PhysicalIndex pi = table.PhysicalIndexes[i];
            for (int c = 0; c < pi.Columns.Count; c++)
            {
                if (pi.Columns[c].PhysicalNumber != physicalNumber)
                {
                    continue;
                }
                for (int k = 0; k < table.Columns.Count; k++)
                {
                    ColumnDescriptor col = table.Columns[k];
                    if (col.PhysicalNumber == physicalNumber
                        && col.TypeCode == NativeTypes.Text
                        && col.TextSort is { Identifier: LocaleTextKeys.UnsupportedLang9999Id, Reserved: 0, Version: 0 })
                    {
                        return true;
                    }
                }
            }
        }
        return false;
    }

    private static bool HasUnsupportedLang9999TextIndex(TableDefinition table)
    {
        for (int i = 0; i < table.Columns.Count; i++)
        {
            if (IsUnsupportedLang9999IndexedTextColumn(table, table.Columns[i].PhysicalNumber))
            {
                return true;
            }
        }
        return false;
    }

    private static ActionOutcome ExecuteInsertValues(
        BoundAction plan,
        ISqlActionDatabase database,
        bool failOnError,
        NativeVariant[] paramValues,
        ActionErrorSource errorSource,
        bool isInsertValues,
        bool abortOnSuccess = false)
    {
        if (!OpenTarget(plan, database, out TableEditContext? editContext, out TableCursor? cursor, out SqlFailure? openFailure))
        {
            return ActionOutcome.Fail(openFailure!);
        }
        if (abortOnSuccess && editContext!.Semantics.HasCheckConstraints)
        {
            cursor!.Dispose();
            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.AdoRecordsetOpenAction", "Action SQL in Recordset.Open (only the failing case is recorded in r-ado-1b/errors-by-route #49-50)"));
        }
        bool allowMdbCheckInsert = isInsertValues && errorSource is ActionErrorSource.Ado or ActionErrorSource.Database;
        bool allowDaoExplicitAutoCheckViol = false;
        if (editContext!.Semantics.HasCheckConstraints && editContext.Semantics.AutoNumber is { } autoCol)
        {
            bool explicitAuto = plan.InsertColumns.Any(c => c.PhysicalNumber == autoCol.PhysicalNumber);
            // r-q31-sql-check-2/autonum-viol-dao-nofail, autonum-viol-dao-nofail-identity: DAO Database.Execute
            // INSERT ... VALUES without dbFailOnError on a generated AutoNumber + CHECK table skips the violating row,
            // consumes the AutoNumber, and exposes it as @@IDENTITY.
            if (!failOnError)
            {
                bool allowedNoFail = isInsertValues && errorSource == ActionErrorSource.Database && !explicitAuto;
                if (!allowedNoFail)
                {
                    cursor!.Dispose();
                    string names = FormatCheckConstraintNames(editContext.Semantics);
                    return ActionOutcome.Fail(SqlFailure.Open(
                        SqlPhase.Execute,
                        "NotModelled.Edit.Rule",
                        $"CHECK constraint {names} on {editContext.Semantics.TableName}: INSERT without dbFailOnError on AutoNumber column '{autoCol.Name}' is recorded only for DAO Database.Execute INSERT ... VALUES with a generated AutoNumber (r-q31-sql-check-2/autonum-viol-dao-nofail)"));
                }
            }
            // r-q31-sql-check-2/autonum-explicit-viol-dao, autonum-explicit-below-viol-dao: DAO Database.Execute
            // INSERT ... VALUES with dbFailOnError supplying an explicit AutoNumber that violates CHECK fails 3317 and
            // advances TableDef offset 20 by +1 (the drawn ticket, never the explicit value). ADO, QueryDef, BeginTrans,
            // FROM-less INSERT ... SELECT, and satisfying explicit AutoNumber writes stay refused (qualified.md Open).
            if (explicitAuto)
            {
                allowDaoExplicitAutoCheckViol = isInsertValues
                    && errorSource == ActionErrorSource.Database
                    && failOnError
                    && database.Workspace.Depth == 0;
                if (!allowDaoExplicitAutoCheckViol)
                {
                    cursor!.Dispose();
                    string names = FormatCheckConstraintNames(editContext.Semantics);
                    return ActionOutcome.Fail(SqlFailure.Open(
                        SqlPhase.Execute,
                        "NotModelled.Edit.Rule",
                        $"CHECK constraint {names} on {editContext.Semantics.TableName}: explicit AutoNumber assignment on '{autoCol.Name}' is recorded only for autocommit DAO Database.Execute INSERT ... VALUES with dbFailOnError violating CHECK (r-q31-sql-check-2/autonum-explicit-viol-dao)"));
                }
            }
        }
        bool allowSingleRowDaoFkAutoNumberBurn = isInsertValues
            && failOnError
            && !abortOnSuccess
            && errorSource == ActionErrorSource.Database;
        bool allowSingleRowDaoUnindexedAccdbAutoNumber = isInsertValues
            && failOnError
            && !abortOnSuccess
            && errorSource == ActionErrorSource.Database
            && database.Workspace.Depth == 0
            && plan.TargetTable.LogicalIndexes.Count == 0
            && !editContext!.Semantics.HasCheckConstraints
            && editContext.Writer is { } singleRowAnWriter
            && singleRowAnWriter.IsAccdb(null)
            && !database.Workspace.IsExclusiveSession(singleRowAnWriter.File);
        using (cursor!)
        using (var frame = new EditFrame(editContext!, cursor!, database.Workspace)
        {
            ConflictSource = MutationErrorSource.Database,
            AllowMdbCheckInsert = allowMdbCheckInsert,
            AllowDaoExplicitAutoNumberCheckViolation = allowDaoExplicitAutoCheckViol,
            AllowSingleRowDaoFkAutoNumberBurn = allowSingleRowDaoFkAutoNumberBurn,
            AllowSingleRowDaoNullInIndexAutoNumberBurn = allowSingleRowDaoFkAutoNumberBurn,
            AllowNonUnitExplicitAutoNumber = allowSingleRowDaoUnindexedAccdbAutoNumber,
            AllowPositiveUnitAutoNumberWrap = allowSingleRowDaoUnindexedAccdbAutoNumber,
        })
        {
            var evalRow = new ActionRowContext(null, paramValues, plan.Subqueries, database, plan.HostContext);
            var converted = new NativeVariant[plan.InsertColumns.Count];
            bool rowConvertedToNull = false;
            try
            {
                for (int i = 0; i < plan.InsertValues.Count; i++)
                {
                    using ExpressionEvaluator eval = plan.InsertValues[i].CreateEvaluator();
                    if (!eval.Evaluate(evalRow))
                    {
                        SqlFailure ef = MapExpressionFailure(eval.LastFailure!, plan.Source, plan.InsertValueFragments[i]);
                        if (ef.IsNotModelled)
                        {
                            return ActionOutcome.Fail(ef);
                        }
                        return failOnError
                            ? ActionOutcome.Fail(ef)
                            : ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.InsertExpressionErrorWithoutFailOnError", $"INSERT expression error without dbFailOnError: {ef}"));
                    }
                    if (!ConvertForColumn(eval.Value, plan.InsertColumns[i], plan.Context, errorSource, out converted[i], out SqlFailure? convFail, allowGuidLiteralText: eval.ValueIsGuid, valueIsExtendedDateTime: eval.ValueIsExtendedDateTime))
                    {
                        // r-dec-read/{accdb,mdb}-sql-literal (1cb8bad712.a1 call 20): DECIMAL precision overflow (3761)
                        // fails Database.Execute INSERT VALUES even without dbFailOnError, leaving no row inserted.
                        if (convFail!.IsNotModelled
                            || failOnError
                            || (isInsertValues && errorSource == ActionErrorSource.Database && convFail.Number == MutationError.DecimalPrecisionTooSmall))
                        {
                            return ActionOutcome.Fail(convFail);
                        }
                        if (!isInsertValues)
                        {
                            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.InsertConversionWithoutFailOnError", $"INSERT SELECT conversion error without dbFailOnError: {convFail}"));
                        }
                        // r-err-1b/sql-insert-text-into-number calls 7, 15 + r-sql-2-3/act-fail-conversion +
                        // r-expr-1b/route-action-query-expressions calls 26..29 (qualified.md R-SQL-2 SQL-CONTINUE):
                        // without dbFailOnError, a conversion failure in INSERT VALUES stores Null for that column and does not count in RecordsAffected.
                        converted[i] = new NativeVariant { Vt = (ushort)VarType.Null };
                        rowConvertedToNull = true;
                    }
                }

                if (HasUnsupportedLang9999TextIndex(plan.TargetTable))
                {
                    // evidence/r-q109-ready-gate/sort-memo-indexing-and-collation-corners-accdb-mdb (88d96758fb.a1 calls 10-13):
                    // autocommit DAO Database.Execute INSERT INTO T9 VALUES (1..4, <non-null text>) with dbFailOnError (128)
                    // on a table with an indexed Text column under LANGID=0x9999 fails ACE 3228 ("Selected collating sequence
                    // not supported by the operating system.") without mutating pages. NULL/omitted text values, ADO,
                    // BeginTrans, non-dbFailOnError, and INSERT..SELECT under LANGID=0x9999 are not recorded.
                    bool hasNonNullLang9999Value = false;
                    for (int i = 0; i < plan.InsertColumns.Count; i++)
                    {
                        if (converted[i].Vt is not ((ushort)VarType.Null or (ushort)VarType.Empty)
                            && IsUnsupportedLang9999IndexedTextColumn(plan.TargetTable, plan.InsertColumns[i].PhysicalNumber))
                        {
                            hasNonNullLang9999Value = true;
                            break;
                        }
                    }
                    if (isInsertValues
                        && failOnError
                        && errorSource == ActionErrorSource.Database
                        && database.Workspace.Depth == 0
                        && hasNonNullLang9999Value)
                    {
                        return ActionOutcome.Fail(SqlFailure.Ace(SqlPhase.Execute, 3228, "Selected collating sequence not supported by the operating system."));
                    }
                    return ActionOutcome.Fail(SqlFailure.Open(
                        SqlPhase.Execute,
                        "NotModelled.SortOrder",
                        "INSERT on an indexed Text column under LANGID=0x9999 outside autocommit DAO Database.Execute INSERT ... VALUES with dbFailOnError and non-Null text value is not recorded"));
                }

                if (CheckExplicitAutoNumberIncrement(plan.InsertColumns, editContext!, allowSingleRowDaoUnindexedAccdbAutoNumber) is { } reseedOpen)
                {
                    return ActionOutcome.Fail(reseedOpen);
                }

                long? beforeCounter = editContext!.Counter?.Last;
                SqlFailure? rowFail = InsertOneRow(frame, database.Workspace, plan.InsertColumns, converted, failOnError, out bool inserted, allowEmptyLongBinary: errorSource == ActionErrorSource.AdoCommand);
                if (abortOnSuccess
                    && beforeCounter.HasValue
                    && editContext.Counter is { Increment: not 0 } abortCtr
                    && abortCtr.Last != beforeCounter.Value)
                {
                    abortCtr.Reseed(beforeCounter.Value, allowNonUnit: abortCtr.Increment != 1);
                }
                if (rowFail is not null)
                {
                    if (beforeCounter.HasValue
                        && editContext.Counter is { Increment: not 0 } ctr
                        && ctr.Last != beforeCounter.Value
                        && ((rowFail.IsNotModelled && rowFail.NotModelled == "NotModelled.Edit.Rule" && ctr.Increment == 1)
                            || (ctr.Increment != 1 && !inserted)))
                    {
                        ctr.Reseed(beforeCounter.Value, allowNonUnit: ctr.Increment != 1);
                    }
                    return ActionOutcome.Fail(rowFail);
                }
                bool skippedCheckAutoConsumed = !inserted
                    && !failOnError
                    && isInsertValues
                    && errorSource == ActionErrorSource.Database
                    && editContext.Semantics.HasCheckConstraints
                    && editContext.Semantics.AutoNumber is not null
                    && frame.LastUpdatePersistedCheckAutoNumber;
                return ActionOutcome.Ok(
                    inserted && !rowConvertedToNull ? 1 : 0,
                    (inserted || skippedCheckAutoConsumed) && editContext.Counter is { } c && c.Last != beforeCounter ? c.Last : null);
            }
            finally
            {
                ClearAll(converted);
            }
        }
    }

    // ---- INSERT INTO ... SELECT ... ------------------------------------------------------------------------------------

    private static ActionOutcome ExecuteInsertSelect(
        BoundAction plan,
        ISqlActionDatabase database,
        bool failOnError,
        NativeVariant[] paramValues,
        ActionErrorSource errorSource,
        Func<SqlFailure, bool>? acceptsFailure)
    {
        // FROM-less constant SELECT (e.g. INSERT INTO U (ID, K) SELECT 602, 'y', r-def-expr-sql/sql-insert-values-forms)
        // evaluates like a single-row VALUES insert, except Jet 4 MDB CHECK and AutoNumber+CHECK nofail/explicit
        // admission stay restricted to INSERT VALUES.
        if (plan.SourceSelect is null)
        {
            return ExecuteInsertValues(plan, database, failOnError, paramValues, errorSource, isInsertValues: false);
        }

        // Materialize all source rows before mutating the target so self-insert (INSERT INTO T SELECT * FROM T) is
        // finite and never sees its own appended rows (R-SQL-2 ACT-INS-02, r-sql-2-3/act-ins-self).
        var nullableParams = new NativeVariant?[paramValues.Length];
        for (int i = 0; i < paramValues.Length; i++)
        {
            nullableParams[i] = paramValues[i];
        }

        var sourceRows = new List<NativeVariant[]>();
        var sourceIsGuid = new List<bool[]>();
        var sourceRowHadError = new List<bool>();
        SqlFailure? lateReadFailure = null;
        try
        {
            // r-fix-cursor-dao/create-pages & pages-traverse-storage-order: an unfiltered, unordered single-table
            // INSERT INTO ... SELECT traverses the source table in Dynaset index/PK order (e.g. IX_M2 ascending ID),
            // matching ACE's storage insertion order rather than Snapshot physical page order.
            ResultKind sourceKind = ShouldUseInsertSelectDynasetScan(plan.SourceSelect)
                ? ResultKind.Dynaset
                : ResultKind.Snapshot;
            using (SelectCursor? source = SelectCursor.OpenCore(plan.SourceSelect, database, sourceKind, nullableParams, observableColumns: null, out SqlFailure? selectFail, forInsertSelect: true, skipDeletedRows: true))
            {
                if (source is null)
                {
                    return ActionOutcome.Fail(selectFail!);
                }
                int width = plan.InsertColumns.Count;
                for (MoveOutcome move = source.MoveFirst(); move == MoveOutcome.Moved; move = source.MoveNext())
                {
                    var row = new NativeVariant[width];
                    var rowIsGuid = new bool[width];
                    bool readFailed = false;
                    bool rowHadError = false;
                    bool rowDeleted = false;
                    for (int c = 0; c < width; c++)
                    {
                        if (!source.Read(c, out NativeVariant v, out SqlFailure? readFail))
                        {
                            if (readFail!.IsNotModelled)
                            {
                                ClearAll(row);
                                return ActionOutcome.Fail(readFail);
                            }
                            if (readFail.Number == 3167)
                            {
                                // evidence/r-q106-ready-gate/action-deleted-record-and-multiuser-lock-edges-accdb-mdb
                                // (c25c5afc7d.a1 calls 58, 101 ACCDB; 253, 288 MDB): INSERT ... SELECT skips peer-deleted rows cleanly.
                                ClearAll(row);
                                rowDeleted = true;
                                break;
                            }
                            SqlFailure mapped = MapSelectReadFailure(readFail);
                            if (mapped.IsNotModelled)
                            {
                                ClearAll(row);
                                return ActionOutcome.Fail(mapped);
                            }
                            if (!failOnError)
                            {
                                // evidence/r-expr-1b/route-action-query-expressions (92a71c40cb.a1 #26..#29):
                                // without dbFailOnError, an expression evaluation error in INSERT ... SELECT stores
                                // Null in the failing column, still inserts the row, and excludes the row from RecordsAffected.
                                row[c] = new NativeVariant { Vt = (ushort)VarType.Null };
                                rowIsGuid[c] = false;
                                rowHadError = true;
                                continue;
                            }
                            ClearAll(row);
                            if (sourceRows.Count > 0)
                            {
                                // W-07/actions (56cs, evidence/r-q18-statements/ins-div0-fail): stream the prefix rows
                                // before the failing row into the target so rollback records the rows and AutoNumber
                                // counters reached before the late expression failure.
                                lateReadFailure = mapped;
                                readFailed = true;
                                break;
                            }
                            return ActionOutcome.Fail(mapped);
                        }
                        row[c] = SelectValues.Copy(v);
                        rowIsGuid[c] = source.LastReadIsGuid;
                    }
                    if (readFailed)
                    {
                        break;
                    }
                    if (rowDeleted)
                    {
                        continue;
                    }
                    sourceRows.Add(row);
                    sourceIsGuid.Add(rowIsGuid);
                    sourceRowHadError.Add(rowHadError);
                }
                if (lateReadFailure is null && source.FetchFailure is { } fetchFail)
                {
                    return ActionOutcome.Fail(fetchFail);
                }
            }

            if (sourceRows.Count == 0)
            {
                return ActionOutcome.Ok(0);
            }

            if (!OpenTarget(plan, database, out TableEditContext? editContext, out TableCursor? cursor, out SqlFailure? openFailure))
            {
                return ActionOutcome.Fail(openFailure!);
            }

            if (editContext!.Semantics.HasCheckConstraints)
            {
                if (editContext.Semantics.AutoNumber is { } autoCol
                    && (!failOnError || sourceRows.Count > 1 || lateReadFailure is not null || plan.InsertColumns.Any(c => c.PhysicalNumber == autoCol.PhysicalNumber)))
                {
                    cursor!.Dispose();
                    string names = FormatCheckConstraintNames(editContext.Semantics);
                    return ActionOutcome.Fail(SqlFailure.Open(
                        SqlPhase.Execute,
                        "NotModelled.Edit.Rule",
                        $"CHECK constraint {names} on {editContext.Semantics.TableName}: INSERT ... SELECT without dbFailOnError, with multiple rows, or with explicit AutoNumber assignment on '{autoCol.Name}' is not recorded"));
                }
                if ((failOnError || errorSource == ActionErrorSource.Ado) && (sourceRows.Count > 1 || lateReadFailure is not null))
                {
                    // r-q31-sql-check-2/multi-ins-dao-fail, multi-ins-ado-exec: multi-row INSERT ... SELECT with
                    // dbFailOnError or through ADO on a CHECK table is recorded only for an empty ACCDB table with no
                    // data pages, no AutoNumber, outside BeginTrans (qualified.md Open: table already having rows or a
                    // data page, MDB multi-row statements, BeginTrans).
                    bool allowedMultiIns = errorSource is ActionErrorSource.Database or ActionErrorSource.Ado
                        && failOnError
                        && database.Workspace.Depth == 0
                        && editContext.Semantics.AutoNumber is null
                        && editContext.Writer is { } chkWriter
                        && chkWriter.IsVerifiedAccdb(database.Workspace.OverlayOf(chkWriter.File))
                        && chkWriter.IsEmptyWithoutDataPages(database.Workspace.OverlayOf(chkWriter.File));
                    if (!allowedMultiIns)
                    {
                        cursor!.Dispose();
                        string names = FormatCheckConstraintNames(editContext.Semantics);
                        return ActionOutcome.Fail(SqlFailure.Open(
                            SqlPhase.Execute,
                            "NotModelled.Edit.Rule",
                            $"CHECK constraint {names} on {editContext.Semantics.TableName}: multi-row INSERT ... SELECT with dbFailOnError or through ADO is recorded only on an empty ACCDB table with no data pages and no AutoNumber outside BeginTrans (r-q31-sql-check-2/multi-ins-dao-fail, multi-ins-ado-exec)"));
                    }
                }
            }

            // R-SQL-2 SQL-ACT-FAIL / R-ERR-1 ERR-PARTIAL / R-TXN-1 TXN-STMT:
            // Multi-row INSERT ... SELECT with dbFailOnError rolls back all rows on failure (RecordsAffected 0).
            bool externalDepthZero = database.Workspace.Depth == 0;
            bool explicitAutoNumber = plan.InsertColumns.Any(c => c.IsAutoNumber);
            bool allowAutoNumberLateDivZero = failOnError
                && lateReadFailure is { Number: 11 }
                && externalDepthZero
                && !explicitAutoNumber
                && editContext!.Semantics.AutoNumber is not null;
            // evidence/r-par-1/err-write-statements-bad-row (9d02c772fd.a1 calls 22..35):
            // autocommit shared ACCDB DAO Database.Execute INSERT ... SELECT with dbFailOnError hitting division by
            // zero (11) on an unconstrained non-AutoNumber table rolls back all earlier rows, returns ACE 11
            // ("Division by zero"), and sets RecordsAffected = 0. When the target has no AutoNumber, indexes,
            // constraints, rules, defaults, relationships, post-mutation hooks, or text/memo/binary/ole/complex
            // columns (so no prefix row can fail a storage/constraint check once ConvertForColumn succeeds), validate
            // all prefix conversions and fail cleanly before mutating pages.
            bool allowNonAutoNumberLateDivZero = failOnError
                && lateReadFailure is { Number: 11 }
                && externalDepthZero
                && errorSource == ActionErrorSource.Database
                && editContext!.Writer is { } lateWriter
                && lateWriter.IsVerifiedAccdb(database.Workspace.OverlayOf(lateWriter.File))
                && !database.Workspace.IsExclusiveSession(lateWriter.File)
                && editContext.AfterRowMutation is null
                && editContext.Semantics.AutoNumber is null
                && !editContext.Semantics.HasCheckConstraints
                && !editContext.HasRelationships
                && !editContext.Semantics.HasCalculatedColumns
                && !editContext.Semantics.HasAppendOnlyColumns
                && editContext.Semantics.TableRule is null
                && editContext.Semantics.Indexes.Count == 0
                && editContext.Semantics.Columns.All(static c =>
                    !c.Required
                    && c.Rule is null
                    && c.DefaultText is null
                    && c.Column.TypeCode is not (NativeTypes.Text or NativeTypes.Memo or NativeTypes.Binary or NativeTypes.Ole or NativeTypes.Complex));
            if (lateReadFailure is not null && allowNonAutoNumberLateDivZero)
            {
                bool[] checkBigInt = new bool[plan.InsertColumns.Count];
                for (int c = 0; c < checkBigInt.Length && c < plan.SourceSelect.ColumnList.Count; c++)
                {
                    checkBigInt[c] = ColumnUsesBigInt(plan.SourceSelect, c);
                }
                var checkConverted = new NativeVariant[plan.InsertColumns.Count];
                for (int r = 0; r < sourceRows.Count; r++)
                {
                    NativeVariant[] rawRow = sourceRows[r];
                    for (int c = 0; c < rawRow.Length; c++)
                    {
                        if (!ConvertForColumn(rawRow[c], plan.InsertColumns[c], plan.Context, errorSource, out checkConverted[c], out SqlFailure? convFail, r8OverflowAs6: checkBigInt[c], allowGuidLiteralText: sourceIsGuid[r][c]))
                        {
                            ClearAll(checkConverted);
                            cursor!.Dispose();
                            SqlFailure prefixConvFail = convFail!.IsNotModelled
                                ? convFail
                                : r > 0
                                    ? SqlFailure.Open(SqlPhase.Execute, "NotModelled.InsertSelectLateExpressionFailure", $"INSERT SELECT conversion error on row {r + 1}: {convFail}")
                                    : convFail;
                            return ActionOutcome.Fail(prefixConvFail);
                        }
                    }
                    ClearAll(checkConverted);
                }
                cursor!.Dispose();
                return ActionOutcome.Fail(lateReadFailure);
            }
            if (lateReadFailure is not null && !allowAutoNumberLateDivZero)
            {
                cursor!.Dispose();
                return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.InsertSelectLateExpressionFailure", $"INSERT SELECT expression error after earlier source rows: {lateReadFailure}"));
            }
            bool wrapStmtTxn = failOnError && (sourceRows.Count > 1 || lateReadFailure is not null);
            if (wrapStmtTxn && database.Workspace.Depth >= TransactionCoordinator.MaxWriteDepth)
            {
                cursor!.Dispose();
                return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.StatementTransactionAtMaxWriteDepth", $"INSERT SELECT with dbFailOnError at transaction depth {database.Workspace.Depth}"));
            }

            using (cursor!)
            using (var frame = new EditFrame(editContext!, cursor!, database.Workspace) { ConflictSource = MutationErrorSource.Database })
            {
                bool txnStarted = false;
                if (wrapStmtTxn)
                {
                    if (!TryBeginStatementTrans(database.Workspace, out SqlFailure? beginFail))
                    {
                        return ActionOutcome.Fail(beginFail!);
                    }
                    txnStarted = true;
                }

                int affected = 0;
                long? beforeCounter = editContext!.Counter?.Last;
                bool[] sourceHasBigInt = new bool[plan.InsertColumns.Count];
                for (int c = 0; c < sourceHasBigInt.Length && c < plan.SourceSelect.ColumnList.Count; c++)
                {
                    sourceHasBigInt[c] = ColumnUsesBigInt(plan.SourceSelect, c);
                }
                var converted = new NativeVariant[plan.InsertColumns.Count];
                SqlFailure? explicitAutoIncrementOpen = CheckExplicitAutoNumberIncrement(plan.InsertColumns, editContext!);
                try
                {
                    for (int r = 0; r < sourceRows.Count; r++)
                    {
                        NativeVariant[] rawRow = sourceRows[r];
                        bool rowHadError = sourceRowHadError[r];
                        for (int c = 0; c < rawRow.Length; c++)
                        {
                            if (!ConvertForColumn(rawRow[c], plan.InsertColumns[c], plan.Context, errorSource, out converted[c], out SqlFailure? convFail, r8OverflowAs6: sourceHasBigInt[c], allowGuidLiteralText: sourceIsGuid[r][c]))
                            {
                                ClearAll(converted);
                                if (!convFail!.IsNotModelled
                                    && failOnError
                                    && convFail.Number == 3464
                                    && r > 0
                                    && externalDepthZero
                                    && !explicitAutoNumber
                                    && editContext!.Semantics.AutoNumber is not null)
                                {
                                    if (!CallerAcceptsFailure(convFail, acceptsFailure))
                                    {
                                        txnStarted = false;
                                        return ActionOutcome.Fail(convFail);
                                    }
                                    // R-TXN-1 TXN-STMT, R-CRASH-1 CRASH-ORDER (evidence/r-q27-autonumber-txn/ins-conv-3464-fail):
                                    // a 3464 conversion refusal on a later autocommit INSERT ... SELECT row under dbFailOnError
                                    // targeting a generated AutoNumber consumes that row's ticket and rolls back the statement
                                    // writing the reached TableDef counters.
                                    UpdateOutcome convSide = frame.RecordStatementConversionFailure(3464);
                                    if (convSide.Open != MutationOpen.None)
                                    {
                                        txnStarted = false;
                                        return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.Edit." + convSide.Open, convSide.Detail ?? convSide.Open.ToString()));
                                    }
                                    if (convSide.Error is { } sideErr)
                                    {
                                        SqlFailure sideFail = SqlFailure.Ace(SqlPhase.Execute, sideErr.Number, sideErr.Describe());
                                        return FailWithRollback(database.Workspace, ref txnStarted, sideFail, acceptsFailure);
                                    }
                                    return FailWithRollback(database.Workspace, ref txnStarted, convFail, acceptsFailure);
                                }
                                SqlFailure finalFail = convFail.IsNotModelled
                                    ? convFail
                                    : !failOnError
                                        ? SqlFailure.Open(SqlPhase.Execute, "NotModelled.InsertConversionWithoutFailOnError", $"INSERT SELECT conversion error without dbFailOnError: {convFail}")
                                        : r > 0
                                            ? SqlFailure.Open(SqlPhase.Execute, "NotModelled.InsertSelectLateExpressionFailure", $"INSERT SELECT conversion error on row {r + 1}: {convFail}")
                                            : convFail;
                                return FailWithRollback(database.Workspace, ref txnStarted, finalFail, acceptsFailure);
                            }
                        }

                        if (explicitAutoIncrementOpen is { } reseedOpen)
                        {
                            ClearAll(converted);
                            return FailWithRollback(database.Workspace, ref txnStarted, reseedOpen, acceptsFailure);
                        }

                        SqlFailure? rowFail = InsertOneRow(frame, database.Workspace, plan.InsertColumns, converted, failOnError, out bool inserted, allowEmptyLongBinary: errorSource == ActionErrorSource.AdoCommand);
                        ClearAll(converted);
                        if (rowFail is not null)
                        {
                            return FailWithRollback(database.Workspace, ref txnStarted, rowFail, acceptsFailure);
                        }
                        if (inserted && !rowHadError)
                        {
                            affected++;
                        }
                    }

                    if (lateReadFailure is not null)
                    {
                        if (allowAutoNumberLateDivZero)
                        {
                            if (!CallerAcceptsFailure(lateReadFailure, acceptsFailure))
                            {
                                txnStarted = false;
                                return ActionOutcome.Fail(lateReadFailure);
                            }
                            // R-TXN-1 TXN-STMT, R-CRASH-1 CRASH-ORDER (56cs, evidence/r-q18-statements/ins-div0-fail):
                            // after inserting the rows before the failing expression, a late division-by-zero (11)
                            // on an autocommit generated-AutoNumber INSERT ... SELECT consumes that row's ticket and
                            // rolls back the statement (+3 page-0 commits, counters 2/3/2/2).
                            UpdateOutcome lateSide = frame.RecordStatementConversionFailure(lateReadFailure.Number);
                            if (lateSide.Open != MutationOpen.None)
                            {
                                txnStarted = false;
                                return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.Edit." + lateSide.Open, lateSide.Detail ?? lateSide.Open.ToString()));
                            }
                            if (lateSide.Error is { } sideErr)
                            {
                                SqlFailure sideFail = SqlFailure.Ace(SqlPhase.Execute, sideErr.Number, sideErr.Describe());
                                return FailWithRollback(database.Workspace, ref txnStarted, sideFail, acceptsFailure);
                            }
                            return FailWithRollback(database.Workspace, ref txnStarted, lateReadFailure, acceptsFailure);
                        }
                        SqlFailure openLate = SqlFailure.Open(SqlPhase.Execute, "NotModelled.InsertSelectLateExpressionFailure", $"INSERT SELECT expression error after earlier source rows: {lateReadFailure}");
                        return FailWithRollback(database.Workspace, ref txnStarted, openLate, acceptsFailure);
                    }

                    if (txnStarted)
                    {
                        ResolutionOutcome commit = database.Workspace.CommitTrans();
                        txnStarted = false;
                        if (!commit.Succeeded)
                        {
                            return ActionOutcome.Fail(MapResolutionFailure(commit));
                        }
                    }
                    return ActionOutcome.Ok(
                        affected,
                        affected > 0 && editContext.Counter is { } ctr && ctr.Last != beforeCounter ? ctr.Last : null);
                }
                finally
                {
                    ClearAll(converted);
                    if (txnStarted)
                    {
                        _ = database.Workspace.Rollback();
                    }
                }
            }
        }
        finally
        {
            foreach (NativeVariant[] row in sourceRows)
            {
                ClearAll(row);
            }
        }
    }

    private static bool ShouldUseInsertSelectDynasetScan(BoundSelect source)
    {
        if (source.IsUnion
            || source.IsCrosstab
            || source.Tree is not null
            || source.Sources.Count != 1
            || source.Sources[0].Subquery is not null
            || source.Where is not null
            || source.Grouped
            || source.Order.Count > 0
            || source.Predicate == SelectPredicate.Distinct
            || source.Top is not null
            || source.Subqueries.Count > 0
            || source.ComplexExpansionList.Count > 0)
        {
            return false;
        }
        for (int i = 0; i < source.ColumnList.Count; i++)
        {
            if (source.ColumnList[i].Program.UsesSubqueries)
            {
                return false;
            }
        }
        TableDefinition table = source.Sources[0].Table;
        if (table.PhysicalIndexes.Count == 0 || table.LogicalIndexes.Count == 0)
        {
            return false;
        }
        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
        foreach (LogicalIndex li in table.LogicalIndexes)
        {
            if (li.IndexType == idxRules.PrimaryKeyType && table.PhysicalOf(li) is { } pkPhys)
            {
                return !pkPhys.IgnoreNulls(idxRules);
            }
        }
        if (table.LogicalIndexes.Count == 1 && table.PhysicalOf(table.LogicalIndexes[0]) is { } onlyPhys)
        {
            return onlyPhys.Columns.Count == 1 && !onlyPhys.IgnoreNulls(idxRules);
        }
        return false;
    }

    // ---- UPDATE ... SET ... [WHERE ...] --------------------------------------------------------------------------------

    private static ActionOutcome ExecuteUpdate(
        BoundAction plan,
        ISqlActionDatabase database,
        bool failOnError,
        NativeVariant[] paramValues,
        ActionErrorSource errorSource)
    {
        if (plan.UpdateSelect is not null)
        {
            return ExecuteJoinedUpdate(plan, database, failOnError, paramValues, errorSource);
        }

        // Collect qualifying RowIds in storage scan order before mutating any row so key-moving updates
        // (R-SQL-2 ACT-SEL-01/02: r-q-expr-sql/act-sel-repeated-keys, r-sql-2-3/act-sel-range) visit each
        // qualifying row exactly once and never revisit or skip moved rows. Stored in fixed-size RowId chunks
        // (A-04 §6.5, O6, P17) so large tables never hit the CLR 2 GiB single-array wall.
        RowIdChunkedList? candidates = CollectCandidates(plan, database, paramValues, out SqlFailure? scanFailure);
        if (candidates is null)
        {
            return ActionOutcome.Fail(scanFailure!);
        }
        if (candidates.Count == 0)
        {
            return ActionOutcome.Ok(0);
        }

        if (!OpenTarget(plan, database, out TableEditContext? editContext, out TableCursor? cursor, out SqlFailure? openFailure))
        {
            return ActionOutcome.Fail(openFailure!);
        }
        if (CheckMultiRowCheckUpdate(editContext!, candidates.Count, database, errorSource, out SqlFailure? checkFail))
        {
            cursor!.Dispose();
            return ActionOutcome.Fail(checkFail!);
        }

        // R-SQL-2 SQL-ACT-FAIL / R-TXN-1 TXN-STMT:
        // UPDATE with dbFailOnError stops at the failing candidate and KEEPS earlier changed rows (RecordsAffected 0):
        // r-sql-2-3/act-fail-unique, act-fail-validation, act-fail-conversion, r-q-expr-sql/fail-late-candidate,
        // r-txn-1/stmt-expression-fail-d1, r-q31-sql-check-2/multi-upd-dao-fail, multi-upd-3row-dao-fail,
        // multi-upd-ado-exec, multi-upd-3row-ado-exec. Without dbFailOnError, constraint/lock failures skip the row and
        // continue (multi-upd-dao-nofail, multi-upd-3row-dao-nofail), while RHS expression/conversion failures store
        // Null and do not count the row (act-fail-conversion, r-txn-1b/implicit-expression-nofail).
        using (cursor!)
        using (var frame = new EditFrame(editContext!, cursor!, database.Workspace)
        {
            ConflictSource = MutationErrorSource.Database,
            AllowExplicitTxnReedit = (!editContext!.HasRelationships || editContext.Relationships is not null) && !editContext.Semantics.HasCheckConstraints,
            AllowInStatementExplicitTxnReedit = (!editContext.HasRelationships || editContext.Relationships is not null) && !editContext.Semantics.HasCheckConstraints,
            AllowAdoCheckNullUpdate = errorSource == ActionErrorSource.Ado
                && candidates.Count == 1
                && database.Workspace.Depth == 0
                && editContext!.Semantics.HasCheckConstraints,
            AllowMdbCheckUpdate = errorSource == ActionErrorSource.Database
                && failOnError
                && candidates.Count == 1
                && database.Workspace.Depth == 0
                && editContext!.Semantics.HasCheckConstraints,
        })
        {
            var evalRow = new ActionRowContext(cursor, paramValues, plan.Subqueries, database, plan.HostContext);
            var evaluated = new NativeVariant[plan.Assignments.Count];
            int affected = 0;
            int maxLocks = database.Workspace.MaxLocksPerFile;
            bool inExplicitTxn = database.Workspace.Depth > 0;
            PageCache? targetCache = editContext!.Footprints?.File;
            HashSet<ulong> heldDataPages = inExplicitTxn
                ? database.Workspace.SnapshotTxnLockedDataPages(targetCache)
                : [];
            HashSet<ulong>? stmtNewDataPages = inExplicitTxn ? [] : null;

            try
            {
                var assignmentEvaluators = new ExpressionEvaluator[plan.Assignments.Count];
                try
                {
                    for (int a = 0; a < plan.Assignments.Count; a++)
                    {
                        assignmentEvaluators[a] = plan.Assignments[a].Value.CreateEvaluator();
                    }
                    for (long r = 0; r < candidates.Count; r++)
                    {
                        RowId rowId = candidates[r];
                        if (cursor.SetBookmark(TableBookmark.Encode(rowId)) is { } bmFail)
                        {
                            if (bmFail == CursorFailure.InvalidBookmark)
                            {
                                // Peer deleted the row after candidate collection (R-SQL-2 ACT-SEL-03/04: 3197).
                                if (failOnError)
                                {
                                    return ActionOutcome.Fail(SqlFailure.Ace(SqlPhase.Execute, MutationError.WriteConflict, new MutationError(MutationError.WriteConflict, MutationErrorSource.Database).Describe()));
                                }
                                continue;
                            }
                            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.Storage", $"UPDATE bookmark failed on {rowId}: {bmFail}"));
                        }

                        // R-SQL-2 ACT-UPD-01 (r-sql-2-3/act-upd-assign): evaluate EVERY SET RHS against the original stored
                        // row before calling Edit/Assign so `SET V = W, W = V` swaps cleanly in either textual order.
                        if (!EvaluateUpdateRow(plan, assignmentEvaluators, evalRow, errorSource, failOnError, evaluated, out bool rowConvertedToNull, out bool rowDeleted, out SqlFailure? evalFail))
                        {
                            ClearAll(evaluated);
                            if (rowDeleted)
                            {
                                continue;
                            }
                            return ActionOutcome.Fail(evalFail!);
                        }

                        ulong dataPage = rowId.Page;
                        if (!heldDataPages.Contains(dataPage))
                        {
                            if ((long)TransactionCoordinator.BulkUpdateBaseLockCount + heldDataPages.Count + 1 > maxLocks)
                            {
                                // R-LOCK-1 / R-TXN-1 (evidence/r-q94-ready-gate/maxlocksperfile-and-copyfromrecordset-shape-accdb
                                // 53113f13f1.a1 calls 34-82; evidence/r-txn-1b/implicit-exhaustion-failonerror;
                                // evidence/r-txn-1b/implicit-exhaustion-nofail; evidence/r-txn-1/exhaust-locks-commit):
                                // Exceeding dbMaxLocksPerFile stops immediately with DAO 3035 ("System resource exceeded.",
                                // RecordsAffected=0) regardless of dbFailOnError. Depth 0 commits rows updated on earlier
                                // locked pages; depth >= 1 aborts only this statement via ActionExecutor.Execute.
                                ClearAll(evaluated);
                                return ActionOutcome.Fail(SqlFailure.Ace(SqlPhase.Execute, 3035, "System resource exceeded."));
                            }
                            heldDataPages.Add(dataPage);
                            stmtNewDataPages?.Add(dataPage);
                        }

                        if (!ApplyEvaluatedUpdateRow(plan, frame, database.Workspace, failOnError, evaluated, rowConvertedToNull, ref affected, out SqlFailure? writeFail, allowEmptyLongBinary: errorSource == ActionErrorSource.AdoCommand))
                        {
                            return ActionOutcome.Fail(writeFail!);
                        }
                    }
                }
                finally
                {
                    Execution.SelectProjectionCoercer.DisposeEvaluators(assignmentEvaluators);
                }

                return ActionOutcome.Ok(affected);
            }
            finally
            {
                // Record newly locked data pages into the active ExplicitFrame so both full success and partial
                // non-3035 failures preserve cumulative locks on statement.Complete(), while statement.Abort()
                // (3035, unmodelled failure, or cancellation) restores ExplicitFrame.LockedDataPages via checkpoint.
                if (inExplicitTxn && stmtNewDataPages is { Count: > 0 })
                {
                    database.Workspace.RecordTxnLockedDataPages(targetCache, stmtNewDataPages);
                }
                ClearAll(evaluated);
                frame.Discard();
            }
        }
    }

    private static ActionOutcome ExecuteJoinedUpdate(
        BoundAction plan,
        ISqlActionDatabase database,
        bool failOnError,
        NativeVariant[] paramValues,
        ActionErrorSource errorSource)
    {
        var boxedParams = new NativeVariant?[paramValues.Length];
        for (int i = 0; i < paramValues.Length; i++)
        {
            boxedParams[i] = paramValues[i];
        }

        using SelectCursor? joinCursor = SelectCursor.OpenCore(
            plan.UpdateSelect!,
            database,
            ResultKind.Snapshot,
            boxedParams,
            observableColumns: null,
            out SqlFailure? joinFail,
            derived: true,
            queryTextRoundTrip: false,
            skipDeletedRows: true);
        if (joinCursor is null)
        {
            return ActionOutcome.Fail(joinFail!);
        }

        var targetSlots = new List<int>();
        var slotAssignments = new List<List<int>>();
        var slotToPos = new Dictionary<int, int>();
        for (int a = 0; a < plan.Assignments.Count; a++)
        {
            int srcSlot = plan.Assignments[a].SourceSlot;
            if (!slotToPos.TryGetValue(srcSlot, out int pos))
            {
                pos = targetSlots.Count;
                slotToPos[srcSlot] = pos;
                targetSlots.Add(srcSlot);
                slotAssignments.Add([]);
            }
            slotAssignments[pos].Add(a);
        }

        var rows = new List<(RowId[] RowIds, NativeVariant[] Values, bool RowConvertedToNull)>();
        var seenRowIds = new HashSet<(int Slot, RowId RowId)>();
        bool hasDuplicateTarget = false;
        bool deferredDuplicateTargetRefusal = false;
        var slotHasDuplicate = new bool[targetSlots.Count];
        var allowDuplicateForSlot = new bool[targetSlots.Count];
        bool allowLiveTargetOverlay = false;

        // r-q-expr-sql/act-upd-join-layout (105930ad58.a1 calls 13, 34, 56, 78) and
        // evidence/r-q96-ready-gate/action-queries-upd-join-ins-mapping-make-kept-pages-accdb-mdb (9e2586f551.a1
        // calls 52, 71 ACCDB & 212, 231 MDB):
        // - INNER JOIN (1 or 2 targets): a duplicated unique-indexed target whose SET RHS reads only the other side
        //   applies in child insertion order (last match wins) while counting all joined matches.
        // - LEFT JOIN (single target on preserved left side): a duplicated unique-indexed left target whose SET RHS
        //   reads only the left side (e.g. SET P.PVal = P.PVal + 5) evaluates incrementally across matches (10 -> 15 -> 20)
        //   and counts all joined matches including NULL-extended rows.
        if (!plan.UpdateDistinctRow
            && failOnError
            && errorSource == ActionErrorSource.Database
            && database.Workspace.Depth == 0
            && plan.Where is null
            && joinCursor.JoinOrderIdentified
            && plan.UpdateSelect!.TwoTable is { Form: TwoTableJoinForm.InnerEquality or TwoTableJoinForm.LeftEquality, IsCommaJoin: false } twoTable
            && plan.Assignments.All(static a => !a.Value.UsesSubqueries && !a.Value.UsesDomainFunctions))
        {
            IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
            if (twoTable.Form == TwoTableJoinForm.InnerEquality && targetSlots.Count is 1 or 2)
            {
                for (int k = 0; k < targetSlots.Count; k++)
                {
                    int srcSlot = targetSlots[k];
                    bool plainNonTargetRhs = slotAssignments[k].All(aIdx =>
                        plan.Assignments[aIdx].Value.Fields.All(f => f.Source != srcSlot));
                    bool otherTargetReadsSlot = targetSlots.Count == 2
                        && slotAssignments[1 - k].Any(aIdx =>
                            plan.Assignments[aIdx].Value.Fields.Any(f => f.Source == srcSlot));
                    bool targetLeft = srcSlot == 0;
                    Format.PhysicalIndex? targetIndex = targetLeft ? twoTable.LeftIndex : twoTable.RightIndex;
                    bool targetAmbiguous = targetLeft ? twoTable.AmbiguousLeftIndex : twoTable.AmbiguousRightIndex;
                    Format.PhysicalIndex? childIndex = targetLeft ? twoTable.RightIndex : twoTable.LeftIndex;
                    bool childAmbiguous = targetLeft ? twoTable.AmbiguousRightIndex : twoTable.AmbiguousLeftIndex;
                    bool uniqueIndexedTarget = targetIndex is { Columns.Count: 1 }
                        && targetIndex.Columns[0].Ascending
                        && targetIndex.Unique(idxRules)
                        && !targetAmbiguous
                        && (childIndex is null || (childIndex.Columns.Count == 1 && childIndex.Columns[0].Ascending && !childAmbiguous));
                    // evidence/r-q102-ready-gate/action-joined-readonly-and-external-in-accdb-mdb (8d25b5407e.a1
                    // calls 78 ACCDB & 333 MDB: UPDATE A INNER JOIN B_NoPk ON A.K = B_NoPk.K SET A.V = B_NoPk.W):
                    // when both join columns are unindexed and the non-target table drives outer forward order,
                    // duplicate target matches apply in non-target insertion order (last match wins) while counting all matches.
                    bool unindexedForwardNonTargetDriver = targetSlots.Count == 1
                        && targetIndex is null
                        && childIndex is null
                        && joinCursor.TwoTableOuterSlot == 1 - srcSlot;
                    allowDuplicateForSlot[k] = plainNonTargetRhs
                        && !otherTargetReadsSlot
                        && (uniqueIndexedTarget || unindexedForwardNonTargetDriver);
                }
            }
            else if (twoTable.Form == TwoTableJoinForm.LeftEquality && targetSlots.Count == 1 && targetSlots[0] == 0)
            {
                bool leftOnlyScalarRhs = slotAssignments[0].All(aIdx =>
                    plan.Assignments[aIdx].Value.Fields.All(f => f.Source == 0)
                    && SupportsLiveOverlayColumn(plan.Assignments[aIdx].Column));
                bool leftEligible = leftOnlyScalarRhs
                    && twoTable.LeftIndex is { Columns.Count: 1 }
                    && twoTable.LeftIndex.Columns[0].Ascending
                    && twoTable.LeftIndex.Unique(idxRules)
                    && !twoTable.AmbiguousLeftIndex
                    && (twoTable.RightIndex is null || (twoTable.RightIndex.Columns.Count == 1 && twoTable.RightIndex.Columns[0].Ascending && !twoTable.AmbiguousRightIndex));
                allowDuplicateForSlot[0] = leftEligible;
                allowLiveTargetOverlay = leftEligible;
            }
        }

        Dictionary<RowId, Dictionary<int, NativeValue>>? liveOverlayByRow = allowLiveTargetOverlay ? [] : null;
        var joinedRow = new JoinedActionRowContext(joinCursor, plan.Subqueries, database, paramValues);
        using ExpressionEvaluator? whereEval = plan.Where?.CreateEvaluator();
        var assignmentEvaluators = new ExpressionEvaluator[plan.Assignments.Count];
        bool keepRows = false;
        try
        {
            for (int a = 0; a < plan.Assignments.Count; a++)
            {
                assignmentEvaluators[a] = plan.Assignments[a].Value.CreateEvaluator();
            }
            for (; !joinCursor.Eof; joinCursor.MoveNext())
            {
                if (!joinCursor.PrepareCurrentTupleRow(targetSlots[0], out RowId? firstRowId))
                {
                    break;
                }
                if (whereEval is not null)
                {
                    RowTest test = whereEval.Test(joinedRow);
                    if (test == RowTest.NoMatch)
                    {
                        continue;
                    }
                    if (test == RowTest.Failed)
                    {
                        if (!whereEval.LastFailure!.IsNotModelled && whereEval.LastFailure.Number == 3167)
                        {
                            continue;
                        }
                        return ActionOutcome.Fail(MapWhereFailure(plan, whereEval.LastFailure!));
                    }
                }
                var rowIds = new RowId[targetSlots.Count];
                for (int k = 0; k < targetSlots.Count; k++)
                {
                    RowId? maybeRowId;
                    if (k == 0)
                    {
                        maybeRowId = firstRowId;
                    }
                    else
                    {
                        joinCursor.PrepareCurrentTupleRow(targetSlots[k], out maybeRowId);
                    }
                    if (maybeRowId is not { } rowId)
                    {
                        // evidence/r-q96-ready-gate/action-queries-upd-join-ins-mapping-make-kept-pages-accdb-mdb
                        // (9e2586f551.a1 calls 69 & 229, U2a): assigning to the NULL-extended side of a LEFT JOIN
                        // when that table has an unassigned non-AutoNumber PK/DisallowNull index fails ACE 3058 with
                        // RecordsAffected = 0 and 0 bytes written.
                        if (!plan.UpdateDistinctRow
                            && failOnError
                            && errorSource == ActionErrorSource.Database
                            && database.Workspace.Depth == 0
                            && plan.UpdateSelect!.TwoTable is { Form: TwoTableJoinForm.LeftEquality, IsCommaJoin: false } twoTableLeft
                            && targetSlots[k] == 1
                            && HasUnassignedNullDisallowedKey(plan.UpdateSelect.SourceList[targetSlots[k]], twoTableLeft, plan, slotAssignments[k], database))
                        {
                            return ActionOutcome.Fail(SqlFailure.Ace(
                                SqlPhase.Execute,
                                MutationError.NullInIndex,
                                new MutationError(MutationError.NullInIndex, MutationErrorSource.Database).Describe()));
                        }
                        return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.NullExtendedUpdateTarget", "joined UPDATE matched a NULL-extended target row"));
                    }
                    rowIds[k] = rowId;
                }
                for (int k = 0; k < targetSlots.Count; k++)
                {
                    if (!seenRowIds.Add((targetSlots[k], rowIds[k])))
                    {
                        if (!allowDuplicateForSlot[k])
                        {
                            deferredDuplicateTargetRefusal = true;
                        }
                        else
                        {
                            slotHasDuplicate[k] = true;
                            hasDuplicateTarget = true;
                        }
                    }
                }
                if (deferredDuplicateTargetRefusal)
                {
                    continue;
                }
                if (liveOverlayByRow is not null)
                {
                    joinedRow.SetLiveOverlay(
                        targetSlots[0],
                        liveOverlayByRow.TryGetValue(rowIds[0], out Dictionary<int, NativeValue>? rowOverrides) ? rowOverrides : null);
                }
                var evaluated = new NativeVariant[plan.Assignments.Count];
                if (!EvaluateUpdateRow(plan, assignmentEvaluators, joinedRow, errorSource, failOnError, evaluated, out bool rowConvertedToNull, out bool rowDeleted, out SqlFailure? evalFail))
                {
                    ClearAll(evaluated);
                    if (rowDeleted)
                    {
                        continue;
                    }
                    return ActionOutcome.Fail(evalFail!);
                }
                if (liveOverlayByRow is not null)
                {
                    if (!liveOverlayByRow.TryGetValue(rowIds[0], out Dictionary<int, NativeValue>? rowOverrides))
                    {
                        rowOverrides = [];
                        liveOverlayByRow[rowIds[0]] = rowOverrides;
                    }
                    for (int a = 0; a < plan.Assignments.Count; a++)
                    {
                        if (!TryVariantToNativeValue(evaluated[a], plan.Assignments[a].Column, out NativeValue overlayVal))
                        {
                            ClearAll(evaluated);
                            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.DuplicateJoinedUpdateTarget", "joined UPDATE live target overlay does not support this column value"));
                        }
                        rowOverrides[plan.Assignments[a].Column.Ordinal] = overlayVal;
                    }
                }
                rows.Add((rowIds, evaluated, rowConvertedToNull));
            }
            if (joinCursor.FetchFailure is { } fetchFail)
            {
                return ActionOutcome.Fail(fetchFail);
            }
            if (deferredDuplicateTargetRefusal)
            {
                return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.DuplicateJoinedUpdateTarget", "joined UPDATE matched the same target row more than once"));
            }
            if (rows.Count == 0)
            {
                return ActionOutcome.Ok(0);
            }

            // evidence/r-q125-sql-clauses/action-joined-update-{accdb,mdb} (u05-multi-noerr):
            // multi-table UPDATE without dbFailOnError (options=0) applies updates across all target slots.

            IReadOnlyList<SourceSlot> sourceList = plan.UpdateSelect!.SourceList;
            var cursors = new TableCursor?[targetSlots.Count];
            var frames = new EditFrame?[targetSlots.Count];
            try
            {
                for (int k = 0; k < targetSlots.Count; k++)
                {
                    SourceSlot slot = sourceList[targetSlots[k]];
                    TableDefinition slotTable = slot.Subquery is { Sources: [SourceSlot subBase] } ? subBase.Table : slot.Table;
                    string slotTableName = slot.Subquery is { Sources: [SourceSlot subBase2] } ? subBase2.TableName : slot.TableName;
                    if (!OpenTargetTable(slotTable, slotTableName, database, out TableEditContext? editContext, out TableCursor? cursor, out SqlFailure? openFailure))
                    {
                        return ActionOutcome.Fail(openFailure!);
                    }
                    cursors[k] = cursor;
                    if (slotHasDuplicate[k])
                    {
                        bool assignedColumnConstrained = slotAssignments[k].Any(aIdx =>
                        {
                            int physNum = plan.Assignments[aIdx].Column.PhysicalNumber;
                            if (slotTable.PhysicalIndexes.Any(ix => ix.Columns.Any(c => c.PhysicalNumber == physNum)))
                            {
                                return true;
                            }
                            ColumnSemantics? cs = editContext!.Semantics.Columns.FirstOrDefault(c => c.Column.PhysicalNumber == physNum);
                            return cs is not null && (cs.Required || cs.AllowZeroLength == false || cs.Rule is not null);
                        });
                        if (editContext!.Semantics.HasCheckConstraints
                            || editContext.HasRelationships
                            || editContext.Semantics.HasCalculatedColumns
                            || editContext.Semantics.HasAppendOnlyColumns
                            || editContext.Semantics.TableRule is not null
                            || assignedColumnConstrained)
                        {
                            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.DuplicateJoinedUpdateTarget", "joined UPDATE matched the same target row more than once on a constrained/indexed column or table with rules/relationships"));
                        }
                    }
                    if (CheckMultiRowCheckUpdate(editContext!, rows.Count, database, errorSource, out SqlFailure? checkFail))
                    {
                        return ActionOutcome.Fail(checkFail!);
                    }
                    frames[k] = new EditFrame(editContext!, cursor!, database.Workspace)
                    {
                        ConflictSource = MutationErrorSource.Database,
                        AllowExplicitTxnReedit = (!editContext!.HasRelationships || editContext.Relationships is not null) && !editContext.Semantics.HasCheckConstraints,
                        AllowInStatementExplicitTxnReedit = (!editContext.HasRelationships || editContext.Relationships is not null) && !editContext.Semantics.HasCheckConstraints,
                        AllowAdoCheckNullUpdate = errorSource == ActionErrorSource.Ado
                            && rows.Count == 1
                            && database.Workspace.Depth == 0
                            && editContext!.Semantics.HasCheckConstraints,
                    };
                }

                // When duplicate matches target the same slot RowId (r-q-expr-sql/act-upd-join-layout and
                // evidence/r-q96-ready-gate/action-queries-upd-join-ins-mapping-make-kept-pages-accdb-mdb),
                // validate each intermediate match through Edit/Assign/Discard and commit the final match so
                // the autocommit statement writes the final value once while counting all matches.
                Dictionary<(int SlotPos, RowId RowId), int>? lastIndexBySlotRow = null;
                if (hasDuplicateTarget)
                {
                    lastIndexBySlotRow = new Dictionary<(int SlotPos, RowId RowId), int>(rows.Count);
                    for (int i = 0; i < rows.Count; i++)
                    {
                        for (int k = 0; k < targetSlots.Count; k++)
                        {
                            if (slotHasDuplicate[k])
                            {
                                lastIndexBySlotRow[(k, rows[i].RowIds[k])] = i;
                            }
                        }
                    }
                }

                int affected = 0;
                for (int i = 0; i < rows.Count; i++)
                {
                    (RowId[] rowIds, NativeVariant[] values, bool rowConvertedToNull) = rows[i];
                    try
                    {
                        bool anyApplied = false;
                        for (int k = 0; k < targetSlots.Count; k++)
                        {
                            TableCursor cursor = cursors[k]!;
                            EditFrame frame = frames[k]!;
                            RowId rowId = rowIds[k];
                            if (cursor.SetBookmark(TableBookmark.Encode(rowId)) is { } bmFail)
                            {
                                if (bmFail == CursorFailure.InvalidBookmark)
                                {
                                    if (failOnError)
                                    {
                                        return ActionOutcome.Fail(SqlFailure.Ace(SqlPhase.Execute, MutationError.WriteConflict, new MutationError(MutationError.WriteConflict, MutationErrorSource.Database).Describe()));
                                    }
                                    continue;
                                }
                                return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.Storage", $"UPDATE bookmark failed on {rowId}: {bmFail}"));
                            }
                            if (lastIndexBySlotRow is not null && lastIndexBySlotRow.TryGetValue((k, rowId), out int lastIdx) && lastIdx != i)
                            {
                                if (!ValidateSupersededSlotUpdateRow(plan, slotAssignments[k], frame, failOnError, values, out bool validated, out SqlFailure? valFail, allowEmptyLongBinary: errorSource == ActionErrorSource.AdoCommand))
                                {
                                    return ActionOutcome.Fail(valFail!);
                                }
                                anyApplied |= validated;
                                continue;
                            }
                            if (!ApplyEvaluatedSlotUpdateRow(plan, slotAssignments[k], frame, database.Workspace, failOnError, values, clearValues: false, out bool applied, out SqlFailure? writeFail, allowEmptyLongBinary: errorSource == ActionErrorSource.AdoCommand))
                            {
                                return ActionOutcome.Fail(writeFail!);
                            }
                            anyApplied |= applied;
                        }
                        if (anyApplied && !rowConvertedToNull)
                        {
                            affected++;
                        }
                    }
                    finally
                    {
                        ClearAll(values);
                    }
                }
                keepRows = true;
                return ActionOutcome.Ok(affected);
            }
            finally
            {
                for (int k = targetSlots.Count - 1; k >= 0; k--)
                {
                    frames[k]?.Discard();
                    frames[k]?.Dispose();
                    cursors[k]?.Dispose();
                }
            }
        }
        finally
        {
            Execution.SelectProjectionCoercer.DisposeEvaluators(assignmentEvaluators);
            if (!keepRows)
            {
                foreach ((_, NativeVariant[] values, _) in rows)
                {
                    ClearAll(values);
                }
            }
        }
    }

    private static bool CheckMultiRowCheckUpdate(
        TableEditContext editContext,
        long candidateCount,
        ISqlActionDatabase database,
        ActionErrorSource errorSource,
        out SqlFailure? failure)
    {
        if (candidateCount > 1 && editContext.Semantics.HasCheckConstraints)
        {
            bool allowedMultiUpd = errorSource is ActionErrorSource.Database or ActionErrorSource.Ado
                && database.Workspace.Depth == 0
                && editContext.Semantics.AutoNumber is null
                && editContext.Writer is { } updWriter
                && updWriter.IsVerifiedAccdb(database.Workspace.OverlayOf(updWriter.File));
            if (!allowedMultiUpd)
            {
                string names = FormatCheckConstraintNames(editContext.Semantics);
                failure = SqlFailure.Open(
                    SqlPhase.Execute,
                    "NotModelled.Edit.Rule",
                    $"CHECK constraint {names} on {editContext.Semantics.TableName}: multi-row UPDATE on a CHECK table is recorded only on ACCDB outside BeginTrans without an AutoNumber column (r-q31-sql-check-2/multi-upd-*)");
                return true;
            }
        }
        failure = null;
        return false;
    }

    private static bool EvaluateUpdateRow(
        BoundAction plan,
        ExpressionEvaluator[] assignmentEvaluators,
        IExpressionRow evalRow,
        ActionErrorSource errorSource,
        bool failOnError,
        NativeVariant[] evaluated,
        out bool rowConvertedToNull,
        out bool rowDeleted,
        out SqlFailure? failure)
    {
        rowConvertedToNull = false;
        rowDeleted = false;
        for (int i = 0; i < plan.Assignments.Count; i++)
        {
            BoundAssignment assign = plan.Assignments[i];
            ExpressionEvaluator eval = assignmentEvaluators[i];
            if (!eval.Evaluate(evalRow))
            {
                ExpressionFailure rawFail = eval.LastFailure!;
                if (!rawFail.IsNotModelled && rawFail.Number == 3167)
                {
                    // evidence/r-q106-ready-gate/action-deleted-record-and-multiuser-lock-edges-accdb-mdb
                    // (c25c5afc7d.a1 calls 52-55, 95-98 ACCDB; 247-250, 282-285 MDB): UPDATE skips peer-deleted rows cleanly.
                    rowDeleted = true;
                    failure = null;
                    return false;
                }
                SqlFailure ef = MapExpressionFailure(rawFail, plan.Source, assign.Syntax);
                if (ef.IsNotModelled || failOnError)
                {
                    failure = ef;
                    return false;
                }
                if (plan.Assignments.Count > 1)
                {
                    failure = SqlFailure.Open(SqlPhase.Execute, "NotModelled.MultiAssignmentErrorWithoutFailOnError", $"UPDATE with multiple SET assignments hit expression error without dbFailOnError: {ef}");
                    return false;
                }
                evaluated[i] = new NativeVariant { Vt = (ushort)VarType.Null };
                rowConvertedToNull = true;
                continue;
            }

            bool bigintExpr = assign.Value.Fields.Any(f => f.Column.TypeCode == NativeTypes.BigInt);
            if (!ConvertForColumn(eval.Value, assign.Column, plan.Context, errorSource, out evaluated[i], out SqlFailure? convFail, r8OverflowAs6: bigintExpr, allowGuidLiteralText: eval.ValueIsGuid, valueIsExtendedDateTime: eval.ValueIsExtendedDateTime))
            {
                if (convFail!.IsNotModelled || failOnError)
                {
                    failure = convFail;
                    return false;
                }
                if (plan.Assignments.Count > 1)
                {
                    failure = SqlFailure.Open(SqlPhase.Execute, "NotModelled.MultiAssignmentErrorWithoutFailOnError", $"UPDATE with multiple SET assignments hit conversion error without dbFailOnError: {convFail}");
                    return false;
                }
                evaluated[i] = new NativeVariant { Vt = (ushort)VarType.Null };
                rowConvertedToNull = true;
            }
        }
        failure = null;
        return true;
    }

    private static bool ValidateSupersededSlotUpdateRow(
        BoundAction plan,
        IReadOnlyList<int> assignmentIndexes,
        EditFrame frame,
        bool failOnError,
        NativeVariant[] evaluated,
        out bool validated,
        out SqlFailure? failure,
        bool allowEmptyLongBinary = false)
    {
        validated = false;
        EditOutcome edit = frame.Edit();
        if (!edit.Succeeded)
        {
            if (HandleEditOutcome(edit, failOnError, out SqlFailure? editFail))
            {
                failure = editFail;
                return false;
            }
            failure = null;
            return true;
        }
        try
        {
            for (int j = 0; j < assignmentIndexes.Count; j++)
            {
                int i = assignmentIndexes[j];
                EditOutcome assignOutcome = frame.Assign(plan.Assignments[i].Column, evaluated[i], ExtendedDateTimeWriteMode.SqlUpdateOrDynaset, allowEmptyLongBinary: allowEmptyLongBinary);
                if (!assignOutcome.Succeeded)
                {
                    if (HandleEditOutcome(assignOutcome, failOnError, out SqlFailure? assignFail))
                    {
                        failure = assignFail;
                        return false;
                    }
                    failure = null;
                    return true;
                }
            }
            validated = true;
            failure = null;
            return true;
        }
        finally
        {
            frame.Discard();
        }
    }

    private static bool ApplyEvaluatedSlotUpdateRow(
        BoundAction plan,
        IReadOnlyList<int> assignmentIndexes,
        EditFrame frame,
        TransactionCoordinator workspace,
        bool failOnError,
        NativeVariant[] evaluated,
        bool clearValues,
        out bool applied,
        out SqlFailure? failure,
        bool allowEmptyLongBinary = false)
    {
        applied = false;
        EditOutcome edit = frame.Edit();
        if (!edit.Succeeded)
        {
            if (clearValues)
            {
                ClearAll(evaluated);
            }
            if (HandleEditOutcome(edit, failOnError, out SqlFailure? editFail))
            {
                failure = editFail;
                return false;
            }
            failure = null;
            return true;
        }

        bool stopRow = false;
        for (int j = 0; j < assignmentIndexes.Count; j++)
        {
            int i = assignmentIndexes[j];
            EditOutcome assignOutcome = frame.Assign(plan.Assignments[i].Column, evaluated[i], ExtendedDateTimeWriteMode.SqlUpdateOrDynaset, allowEmptyLongBinary: allowEmptyLongBinary);
            if (!assignOutcome.Succeeded)
            {
                frame.Discard();
                if (clearValues)
                {
                    ClearAll(evaluated);
                }
                if (HandleEditOutcome(assignOutcome, failOnError, out SqlFailure? assignFail))
                {
                    failure = assignFail;
                    return false;
                }
                stopRow = true;
                break;
            }
        }

        if (clearValues)
        {
            ClearAll(evaluated);
        }
        if (stopRow)
        {
            failure = null;
            return true;
        }

        if (CommitRowChange(frame, workspace, () => frame.Update(), failOnError, out applied) is { } updFail)
        {
            failure = updFail;
            return false;
        }
        failure = null;
        return true;
    }

    private static bool ApplyEvaluatedUpdateRow(
        BoundAction plan,
        EditFrame frame,
        TransactionCoordinator workspace,
        bool failOnError,
        NativeVariant[] evaluated,
        bool rowConvertedToNull,
        ref int affected,
        out SqlFailure? failure,
        bool allowEmptyLongBinary = false)
    {
        EditOutcome edit = frame.Edit();
        if (!edit.Succeeded)
        {
            ClearAll(evaluated);
            if (HandleEditOutcome(edit, failOnError, out SqlFailure? editFail))
            {
                failure = editFail;
                return false;
            }
            failure = null;
            return true;
        }

        bool stopRow = false;
        for (int i = 0; i < plan.Assignments.Count; i++)
        {
            EditOutcome assignOutcome = frame.Assign(plan.Assignments[i].Column, evaluated[i], ExtendedDateTimeWriteMode.SqlUpdateOrDynaset, allowEmptyLongBinary: allowEmptyLongBinary);
            if (!assignOutcome.Succeeded)
            {
                frame.Discard();
                ClearAll(evaluated);
                if (HandleEditOutcome(assignOutcome, failOnError, out SqlFailure? assignFail))
                {
                    failure = assignFail;
                    return false;
                }
                stopRow = true;
                break;
            }
        }

        ClearAll(evaluated);
        if (stopRow)
        {
            failure = null;
            return true;
        }

        if (CommitRowChange(frame, workspace, () => frame.Update(), failOnError, out bool applied) is { } updFail)
        {
            failure = updFail;
            return false;
        }
        if (applied && !rowConvertedToNull)
        {
            affected++;
        }
        failure = null;
        return true;
    }

    // ---- DELETE [...] FROM ... [WHERE ...] -----------------------------------------------------------------------------

    private static ActionOutcome ExecuteDelete(
        BoundAction plan,
        ISqlActionDatabase database,
        bool failOnError,
        NativeVariant[] paramValues,
        Func<SqlFailure, bool>? acceptsFailure)
    {
        if (plan.UpdateSelect is not null)
        {
            return ExecuteJoinedDelete(plan, database, failOnError, paramValues, acceptsFailure);
        }
        // R-FMT-2 (qualified.md: DELETE without WHERE; evidence/r-q17-growth/retire-delete-au1,
        // evidence/r-q19-growth-open/delete-all-*): a single-table DELETE without WHERE and without a join
        // routes through EditFrame.DeleteEveryRow so ACE's page-release path runs instead of row-by-row deletion,
        // EXCEPT when the target is a parent table of an enforced relationship, where ACE deletes row by row so each
        // row is checked/cascaded or skipped without dbFailOnError and rolled back on failure with dbFailOnError
        // (r-sql-2-3/act-cascade call 31, r-q-cursor-dao/errpart-delete-ri-position-plain, -failonerror).
        if (plan.Where is null)
        {
            TableEditContext? targetCtx = database.EditContext(plan.TargetName, out string? ctxFail);
            if (targetCtx is null)
            {
                return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.EditContext", ctxFail ?? plan.TargetName));
            }
            if (targetCtx.Relationships is { } relProbe && relProbe.CheckDeleteAttributes() is { } attrOpen)
            {
                return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.Edit.Relationship", attrOpen));
            }
            if (!targetCtx.HasEnforcedParentRelations)
            {
                return ExecuteDeleteAll(plan, database, failOnError);
            }
        }

        RowIdChunkedList? candidates = CollectCandidates(plan, database, paramValues, out SqlFailure? scanFailure);
        if (candidates is null)
        {
            return ActionOutcome.Fail(scanFailure!);
        }
        return DeleteCandidateRows(plan, database, failOnError, candidates, acceptsFailure);
    }

    private static ActionOutcome ExecuteJoinedDelete(
        BoundAction plan,
        ISqlActionDatabase database,
        bool failOnError,
        NativeVariant[] paramValues,
        Func<SqlFailure, bool>? acceptsFailure)
    {
        var boxedParams = new NativeVariant?[paramValues.Length];
        for (int i = 0; i < paramValues.Length; i++)
        {
            boxedParams[i] = paramValues[i];
        }

        using SelectCursor? joinCursor = SelectCursor.OpenCore(
            plan.UpdateSelect!,
            database,
            ResultKind.Snapshot,
            boxedParams,
            observableColumns: null,
            out SqlFailure? joinFail,
            derived: true,
            queryTextRoundTrip: false,
            skipDeletedRows: true);
        if (joinCursor is null)
        {
            return ActionOutcome.Fail(joinFail!);
        }

        var candidates = new RowIdChunkedList();
        var seenRowIds = new HashSet<RowId>();
        int nullExtendedTargetCount = 0;
        var joinedRow = new JoinedActionRowContext(joinCursor, plan.Subqueries, database, paramValues);
        using ExpressionEvaluator? whereEval = plan.Where?.CreateEvaluator();
        for (; !joinCursor.Eof; joinCursor.MoveNext())
        {
            if (!joinCursor.PrepareCurrentTupleRow(plan.UpdateTargetSlot, out RowId? maybeRowId))
            {
                break;
            }
            if (whereEval is not null)
            {
                RowTest test = whereEval.Test(joinedRow);
                if (test == RowTest.NoMatch)
                {
                    continue;
                }
                if (test == RowTest.Failed)
                {
                    if (!whereEval.LastFailure!.IsNotModelled && whereEval.LastFailure.Number == 3167)
                    {
                        continue;
                    }
                    return ActionOutcome.Fail(MapWhereFailure(plan, whereEval.LastFailure!));
                }
            }
            if (maybeRowId is not { } rowId)
            {
                // evidence/r-q125-sql-clauses/action-joined-delete-{accdb,mdb} (d16-del-left-nl):
                // joined DELETE targeting the NULL-extended side of a LEFT JOIN leaves tables unchanged
                // while counting matched NULL-extended rows in RecordsAffected.
                nullExtendedTargetCount++;
                continue;
            }
            if (seenRowIds.Add(rowId))
            {
                candidates.Add(rowId);
            }
            else if (!plan.DeleteDistinctRow)
            {
                candidates.Add(rowId);
            }
        }
        if (joinCursor.FetchFailure is { } fetchFail)
        {
            return ActionOutcome.Fail(fetchFail);
        }
        // evidence/r-q125-sql-clauses/action-joined-delete-{accdb,mdb} (d10-del-dup-noer):
        // without dbFailOnError, duplicate target matches skip the already-deleted row in DeleteCandidateRows.
        ActionOutcome delOutcome = DeleteCandidateRows(plan, database, failOnError, candidates, acceptsFailure);
        if (delOutcome.Succeeded && nullExtendedTargetCount > 0)
        {
            return ActionOutcome.Ok(delOutcome.RecordsAffected + nullExtendedTargetCount);
        }
        return delOutcome;
    }

    private static ActionOutcome DeleteCandidateRows(
        BoundAction plan,
        ISqlActionDatabase database,
        bool failOnError,
        RowIdChunkedList candidates,
        Func<SqlFailure, bool>? acceptsFailure)
    {
        if (candidates.Count == 0)
        {
            return ActionOutcome.Ok(0);
        }

        if (!OpenTarget(plan, database, out TableEditContext? editContext, out TableCursor? cursor, out SqlFailure? openFailure))
        {
            return ActionOutcome.Fail(openFailure!);
        }

        // R-SQL-2 SQL-ACT-FAIL / R-ERR-1 ERR-PARTIAL:
        // Multi-row DELETE with dbFailOnError rolls back all rows on failure (RecordsAffected 0):
        // r-q-expr-sql/fail-late-candidate, errpart-delete-ri-position-failonerror.
        bool wrapStmtTxn = failOnError && candidates.Count > 1;
        if (wrapStmtTxn && database.Workspace.Depth >= TransactionCoordinator.MaxWriteDepth)
        {
            cursor!.Dispose();
            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.StatementTransactionAtMaxWriteDepth", $"DELETE with dbFailOnError at transaction depth {database.Workspace.Depth}"));
        }

        using (cursor!)
        using (var frame = new EditFrame(editContext!, cursor!, database.Workspace) { ConflictSource = MutationErrorSource.Database })
        {
            bool txnStarted = false;
            if (wrapStmtTxn)
            {
                if (!TryBeginStatementTrans(database.Workspace, out SqlFailure? beginFail))
                {
                    return ActionOutcome.Fail(beginFail!);
                }
                txnStarted = true;
            }

            int affected = 0;
            HashSet<RowId>? deletedInBatch = null;
            try
            {
                for (long r = 0; r < candidates.Count; r++)
                {
                    RowId rowId = candidates[r];
                    if (deletedInBatch is not null && deletedInBatch.Contains(rowId))
                    {
                        if (!failOnError)
                        {
                            // evidence/r-q125-sql-clauses/action-joined-delete-{accdb,mdb} (d10-del-dup-noer):
                            // without dbFailOnError, duplicate target matches skip the already-deleted row and
                            // RecordsAffected reflects the distinct rows actually deleted.
                            continue;
                        }
                        // evidence/r-q102-ready-gate/action-joined-readonly-and-external-in-accdb-mdb (8d25b5407e.a1
                        // calls 99 ACCDB & 350 MDB): non-DISTINCTROW joined DELETE matching the same target row twice
                        // fails DAO 3167 ("Record is deleted.") and rolls back under dbFailOnError.
                        SqlFailure dupDelFail = SqlFailure.Ace(SqlPhase.Execute, MutationError.RecordDeleted, ExpressionMessages.RecordDeleted);
                        return FailWithRollback(database.Workspace, ref txnStarted, dupDelFail, acceptsFailure);
                    }
                    if (cursor.SetBookmark(TableBookmark.Encode(rowId)) is { } bmFail)
                    {
                        if (bmFail == CursorFailure.InvalidBookmark)
                        {
                            if (r > 0 && editContext!.HasEnforcedParentRelations)
                            {
                                // Multi-row DELETE over a self-referencing or cyclic cascade relationship where an earlier
                                // row's delete cascaded to remove a later candidate row has no retained record
                                // (cat-rel-self-reference-cascade #32/#40 and cat-rel-cascade-cycle #49 test single-row DELETE only).
                                SqlFailure cascadeBmOpen = SqlFailure.Open(
                                    SqlPhase.Execute,
                                    "NotModelled.MultiRowCascadeDelete",
                                    $"multi-row DELETE encountered already-removed row {rowId} on a table with enforced parent relationships");
                                return FailWithRollback(database.Workspace, ref txnStarted, cascadeBmOpen, acceptsFailure);
                            }
                            if (failOnError)
                            {
                                SqlFailure conflictFail = SqlFailure.Ace(SqlPhase.Execute, MutationError.WriteConflict, new MutationError(MutationError.WriteConflict, MutationErrorSource.Database).Describe());
                                return FailWithRollback(database.Workspace, ref txnStarted, conflictFail, acceptsFailure);
                            }
                            continue;
                        }
                        SqlFailure bmSqlFail = SqlFailure.Open(SqlPhase.Execute, "NotModelled.Storage", $"DELETE bookmark failed on {rowId}: {bmFail}");
                        return FailWithRollback(database.Workspace, ref txnStarted, bmSqlFail, acceptsFailure);
                    }

                    if (CommitRowChange(frame, database.Workspace, frame.Delete, failOnError, out bool deleted) is { } delFail)
                    {
                        return FailWithRollback(database.Workspace, ref txnStarted, delFail, acceptsFailure);
                    }
                    if (!deleted)
                    {
                        continue;
                    }
                    (deletedInBatch ??= []).Add(rowId);
                    affected++;
                }

                if (txnStarted)
                {
                    ResolutionOutcome commit = database.Workspace.CommitTrans();
                    txnStarted = false;
                    if (!commit.Succeeded)
                    {
                        return ActionOutcome.Fail(MapResolutionFailure(commit));
                    }
                }
                return ActionOutcome.Ok(affected);
            }
            finally
            {
                if (txnStarted)
                {
                    _ = database.Workspace.Rollback();
                }
            }
        }
    }

    private static ActionOutcome ExecuteDeleteAll(
        BoundAction plan,
        ISqlActionDatabase database,
        bool failOnError)
    {
        // qualified.md (DELETE without WHERE Open): DELETE without WHERE inside a transaction is not recorded.
        if (database.Workspace.Depth > 0)
        {
            return ActionOutcome.Fail(SqlFailure.Open(
                SqlPhase.Execute,
                "NotModelled.DeleteAllInTransaction",
                $"DELETE without WHERE inside an explicit transaction (depth {database.Workspace.Depth}) is not recorded (qualified.md: DELETE without WHERE Open)"));
        }

        if (!OpenTarget(plan, database, out TableEditContext? editContext, out TableCursor? cursor, out SqlFailure? openFailure))
        {
            return ActionOutcome.Fail(openFailure!);
        }

        using (cursor!)
        {
            using var frame = new EditFrame(editContext!, cursor, database.Workspace) { ConflictSource = MutationErrorSource.Database };
            UpdateOutcome outcome = frame.DeleteEveryRow(out int rows);
            if (outcome.Succeeded)
            {
                return ActionOutcome.Ok(rows);
            }
            if (outcome.Open != MutationOpen.None)
            {
                return ActionOutcome.Fail(SqlFailure.Open(
                    SqlPhase.Execute,
                    "NotModelled.Edit." + outcome.Open,
                    outcome.Detail ?? outcome.Open.ToString()));
            }
            MutationError err = outcome.Error!.Value;
            if (!failOnError && IsSkippableRowError(err.Number))
            {
                return ActionOutcome.Fail(SqlFailure.Open(
                    SqlPhase.Execute,
                    "NotModelled.DeleteAllConflictWithoutFailOnError",
                    $"DELETE without WHERE encountered {err.Number} without dbFailOnError (disposition not recorded)"));
            }
            return ActionOutcome.Fail(SqlFailure.Ace(SqlPhase.Execute, err.Number, err.Describe()));
        }
    }

    // ---- Shared row helpers --------------------------------------------------------------------------------------------

    private static SqlFailure? InsertOneRow(
        EditFrame frame,
        TransactionCoordinator workspace,
        IReadOnlyList<ColumnDescriptor> columns,
        NativeVariant[] values,
        bool failOnError,
        out bool inserted,
        bool allowEmptyLongBinary = false)
    {
        inserted = false;
        EditOutcome add = frame.AddNew();
        if (!add.Succeeded)
        {
            return HandleEditOutcome(add, failOnError, out SqlFailure? addFail) ? addFail : null;
        }
        for (int i = 0; i < columns.Count; i++)
        {
            EditOutcome assign = frame.Assign(columns[i], values[i], ExtendedDateTimeWriteMode.SqlInsert, allowEmptyLongBinary: allowEmptyLongBinary);
            if (!assign.Succeeded)
            {
                frame.Discard();
                return HandleEditOutcome(assign, failOnError, out SqlFailure? assignFail) ? assignFail : null;
            }
        }
        return CommitRowChange(frame, workspace, () => frame.Update(), failOnError, out inserted);
    }

    /// <summary>
    /// One row's <see cref="EditFrame.Update"/> or <see cref="EditFrame.Delete"/> within the statement. A change the ISAM
    /// cannot write is refused by name (<c>NotModelled.Edit.Publication</c>) and withdrawn by the edit frame, and the
    /// statement publishes its changes once, at its end (<see cref="StatementScope"/>; R-TXN-1 TXN-STMT, task sjws).
    /// When a <see cref="LargeFileState.LargeCapable"/> ACCDB hits <see cref="MutationError.DatabaseSizeLimit"/>
    /// (<c>DAO 3049</c>), executes the monotonic Phase 1 exclusive Page 0 seal (<c>A-04 §4.3</c>, <c>PRD-v1.2-04</c>)
    /// and retries the triggering row change once against the freshly sealed <c>LargeActive</c> base.
    /// </summary>
    private static SqlFailure? CommitRowChange(
        EditFrame frame,
        TransactionCoordinator workspace,
        Func<UpdateOutcome> mutate,
        bool failOnError,
        out bool applied)
    {
        UpdateOutcome outcome = workspace.RetryUpdateWithAutoSeal(frame.Table.Writer?.File, mutate(), mutate);
        applied = outcome.Succeeded;
        if (applied)
        {
            return null;
        }
        frame.Discard();
        return HandleUpdateOutcome(outcome, failOnError, out SqlFailure? fail) ? fail : null;
    }

    private static RowIdChunkedList? CollectCandidates(
        BoundAction plan,
        ISqlActionDatabase database,
        NativeVariant[] paramValues,
        out SqlFailure? failure)
    {
        if (plan.Kind == ActionKind.Update && plan.Where is null)
        {
            byte pkType = FormatDescriptor.Jet4Family.IndexDescriptor.PrimaryKeyType;
            LogicalIndex? pkLogical = plan.TargetTable.LogicalIndexes.FirstOrDefault(l => l.IndexType == pkType);
            PhysicalIndex? pkPhysical = pkLogical is null
                ? null
                : plan.TargetTable.PhysicalIndexes.FirstOrDefault(p => p.Number == pkLogical.PhysicalNumber);
            if (pkPhysical is { Columns: [{ Ascending: true }] })
            {
                IndexNavigator? nav = database.OpenIndex(plan.TargetTable, pkPhysical, out string? indexFail);
                if (indexFail is not null)
                {
                    failure = SqlFailure.Open(SqlPhase.Execute, "NotModelled.Storage", indexFail);
                    return null;
                }
                if (nav is not null)
                {
                    var pkIds = new RowIdChunkedList();
                    for (IndexPosition? pos = nav.First(); pos is { } at; pos = nav.Next(at))
                    {
                        pkIds.Add(at.Row);
                    }
                    if (nav.LastFailure is { } navFailure)
                    {
                        failure = SqlFailure.Open(SqlPhase.Execute, "NotModelled.Storage", navFailure.Predicate);
                        return null;
                    }
                    failure = null;
                    return pkIds;
                }
            }
        }

        // Indexed O(log N) point seek for simple integral equality WHERE clauses (SQL-11 / ISAM-06; W-01/perf Wave 8):
        // resolves candidates via IndexNavigator prefix range, sorts by storage (Page, Row) when > 1 match to preserve
        // storage-scan execution order, and re-verifies every candidate via plan.Where.Test (preserving 3167 skipping).
        if (plan.Where is not null
            && plan.Where.TryGetSimpleFieldConstantOrParamEquality(
                BoundSelect.ParameterSlot0,
                BoundSelect.ParameterSlot0 + paramValues.Length,
                out ColumnBinding eqField,
                out NativeVariant constVal,
                out int paramIdx,
                out bool isConstant,
                out bool rhsDeclaredIntegral)
            && eqField.Source == 0
            && eqField.Column is { TypeCode: NativeTypes.Long, CalculatedResultType: null })
        {
            NativeVariant rhs = isConstant ? constVal : paramValues[paramIdx];
            if (rhs.Vt == (ushort)VarType.I4
                || ((isConstant || rhsDeclaredIntegral) && rhs.Vt is (ushort)VarType.I2 or (ushort)VarType.UI1))
            {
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
                if (bestPi is not null
                    && IndexKeys.CodecFor(eqField.Column, out _, bestPi.Columns[0].Ascending) is { } longCodec)
                {
                    IndexNavigator? nav = database.OpenIndex(plan.TargetTable, bestPi, out string? indexFail);
                    if (indexFail is not null)
                    {
                        failure = SqlFailure.Open(SqlPhase.Execute, "NotModelled.Storage", indexFail);
                        return null;
                    }
                    if (nav is not null)
                    {
                        Span<byte> keyBuf = stackalloc byte[16];
                        if (IndexKeys.TryWriteField(keyBuf, longCodec, bestPi.Columns[0].Ascending, new KeyValue(KeyValueKind.Integer, Integer: keyVal), out int keyLen))
                        {
                            const int MaxIndexedCandidates = 65_536;
                            ReadOnlySpan<byte> prefix = keyBuf[..keyLen];
                            var indexed = new List<RowId>();
                            if (!nav.TryCollectPrefix(prefix, indexed, exactKey: false, excludeSelf: null, stopAfterFirst: false, MaxIndexedCandidates, out _, out bool exceededIndexedLimit))
                            {
                                failure = SqlFailure.Open(SqlPhase.Execute, "NotModelled.Storage", nav.LastFailure?.Predicate ?? $"index {bestPi.Number} traversal failed");
                                return null;
                            }
                            if (!exceededIndexedLimit)
                            {
                                if (indexed.Count == 0)
                                {
                                    // Preserve full OwnedMap bitmap validation on empty indexed results (M2/M3).
                                    RowReader? emptyCheck = database.OpenRows(plan.TargetTable, out string? emptyReadFail);
                                    if (emptyCheck is null)
                                    {
                                        failure = SqlFailure.Open(SqlPhase.Execute, "NotModelled.Storage", emptyReadFail ?? "the target table cannot be read");
                                        return null;
                                    }
                                    using (emptyCheck)
                                    {
                                        if (!emptyCheck.Scan.Navigator.ValidateAllBitmapBlocks(out TraversalFailure? mapFail))
                                        {
                                            failure = SqlFailure.Open(SqlPhase.Execute, "NotModelled.Storage", mapFail?.Predicate ?? "the target table owned map could not be validated");
                                            return null;
                                        }
                                    }
                                    failure = null;
                                    return new RowIdChunkedList();
                                }
                                if (indexed.Count > 1)
                                {
                                    indexed.Sort(static (a, b) => a.Page != b.Page ? a.Page.CompareTo(b.Page) : a.Row.CompareTo(b.Row));
                                    for (int di = 1; di < indexed.Count; di++)
                                    {
                                        if (indexed[di] == indexed[di - 1])
                                        {
                                            failure = SqlFailure.Open(SqlPhase.Execute, "NotModelled.Storage", $"index {bestPi.Number} contains duplicate locator {indexed[di]}");
                                            return null;
                                        }
                                    }
                                }
                                RowReader? verifyReader = database.OpenRows(plan.TargetTable, out string? verifyReadFail);
                                if (verifyReader is null)
                                {
                                    failure = SqlFailure.Open(SqlPhase.Execute, "NotModelled.Storage", verifyReadFail ?? "the target table cannot be read");
                                    return null;
                                }
                                using (verifyReader)
                                using (ExpressionEvaluator whereEval = plan.Where.CreateEvaluator())
                                {
                                    var evalRow = new ActionRowContext(verifyReader, paramValues, plan.Subqueries, database, plan.HostContext);
                                    var verified = new RowIdChunkedList();
                                    for (int i = 0; i < indexed.Count; i++)
                                    {
                                        RowId id = indexed[i];
                                        verifyReader.Position(id);
                                        switch (whereEval.Test(evalRow))
                                        {
                                            case RowTest.Match:
                                                verified.Add(id);
                                                break;
                                            case RowTest.NoMatch:
                                                break;
                                            case RowTest.Failed:
                                                if (!whereEval.LastFailure!.IsNotModelled && whereEval.LastFailure.Number == 3167)
                                                {
                                                    break;
                                                }
                                                failure = MapWhereFailure(plan, whereEval.LastFailure!);
                                                return null;
                                        }
                                    }
                                    failure = null;
                                    return verified;
                                }
                            }
                        }
                    }
                }
            }
        }

        RowReader? reader = database.OpenRows(plan.TargetTable, out string? readFail);
        if (reader is null)
        {
            failure = SqlFailure.Open(SqlPhase.Execute, "NotModelled.Storage", readFail ?? "the target table cannot be read");
            return null;
        }
        using (reader)
        using (ExpressionEvaluator? whereEval = plan.Where?.CreateEvaluator())
        {
            var evalRow = new ActionRowContext(reader, paramValues, plan.Subqueries, database, plan.HostContext);
            var ids = new RowIdChunkedList();
            for (RowId? root = reader.Scan.Next(null); root is { } id; root = reader.Scan.Next(id))
            {
                if (whereEval is null)
                {
                    ids.Add(id);
                    continue;
                }
                reader.Position(id);
                switch (whereEval.Test(evalRow))
                {
                    case RowTest.Match:
                        ids.Add(id);
                        break;
                    case RowTest.NoMatch:
                        break;
                    case RowTest.Failed:
                        if (!whereEval.LastFailure!.IsNotModelled && whereEval.LastFailure.Number == 3167)
                        {
                            // evidence/r-q106-ready-gate/action-deleted-record-and-multiuser-lock-edges-accdb-mdb
                            // (c25c5afc7d.a1 calls 52-57, 95-100 ACCDB; 247-252, 282-287 MDB): UPDATE/DELETE skip peer-deleted rows cleanly.
                            break;
                        }
                        failure = MapWhereFailure(plan, whereEval.LastFailure!);
                        return null;
                }
            }
            if (reader.Scan.LastFailure is { } scanFail)
            {
                failure = SqlFailure.Open(SqlPhase.Execute, "NotModelled.Storage", scanFail.Predicate);
                return null;
            }
            failure = null;
            return ids;
        }
    }

    private static SqlFailure MapWhereFailure(BoundAction plan, ExpressionFailure wf) =>
        wf.IsNotModelled
            ? SqlFailure.Open(SqlPhase.Execute, wf.NotModelled!, wf.Message)
            : wf.Number == 3354 && plan.Kind == ActionKind.Delete
                // r-fix-expr-sql/delete-forms-reseeded call 720: DELETE FROM Dm WHERE ID = (SELECT ID FROM Dm) -> 3354.
                ? SqlFailure.Ace(SqlPhase.Execute, 3354, SqlMessages.SubqueryMultipleRows)
            : wf.Number == 3167
                ? SqlFailure.Ace(SqlPhase.Execute, 3167, ExpressionMessages.RecordDeleted)
                : SqlFailure.Open(SqlPhase.Execute, "NotModelled.ActionWhereError", $"WHERE expression failed during {plan.Kind}: {wf}");

    private static bool OpenTarget(
        BoundAction plan,
        ISqlActionDatabase database,
        [NotNullWhen(true)] out TableEditContext? editContext,
        [NotNullWhen(true)] out TableCursor? cursor,
        [NotNullWhen(false)] out SqlFailure? failure) =>
        OpenTargetTable(plan.TargetTable, plan.TargetName, database, out editContext, out cursor, out failure);

    private static bool OpenTargetTable(
        TableDefinition targetTable,
        string targetName,
        ISqlActionDatabase database,
        [NotNullWhen(true)] out TableEditContext? editContext,
        [NotNullWhen(true)] out TableCursor? cursor,
        [NotNullWhen(false)] out SqlFailure? failure)
    {
        editContext = database.EditContext(targetName, out string? ctxFail);
        if (editContext is null)
        {
            cursor = null;
            failure = SqlFailure.Open(SqlPhase.Execute, "NotModelled.EditContext", ctxFail ?? $"no edit context for '{targetName}'");
            return false;
        }
        cursor = database.OpenCursor(targetTable, out string? curFail);
        if (cursor is null)
        {
            failure = SqlFailure.Open(SqlPhase.Execute, "NotModelled.Storage", curFail ?? $"cannot open cursor on '{targetName}'");
            return false;
        }
        failure = null;
        return true;
    }

    /// <summary>
    /// Guard against unrecorded explicit AutoNumber assignments before <see cref="EditFrame.AddNew"/>:
    /// under a non-1 non-zero increment, single-row autocommit ACCDB DAO SQL INSERT VALUES on an unindexed table is
    /// recorded (<c>evidence/r-q86-ready-gate/ddl-counter-seed-inc-and-overflow-accdb</c> <c>fa4b19c855.a1</c>
    /// <c>CInc</c>/<c>CNeg</c>, <c>evidence/r-def-expr-sql/ddl-counter-seed-increment</c> <c>Cs1</c>/<c>Cs5</c>/<c>Cs6</c>);
    /// every other non-1 explicit AutoNumber shape (indexed table, INSERT...SELECT, BeginTrans, Jet 4 MDB, ADO) stays
    /// refused before issuing a ticket. Under unit increment, explicit AutoNumber values (including downward reseeds,
    /// accepted or refused 3022) are handled by <see cref="EditFrame"/>
    /// (<c>evidence/r-q27-autonumber-txn/exp-gap-5</c>, <c>exp-gap-10</c>, <c>exp-pk-dup-5</c>, <c>exp-pk-dup-10</c>,
    /// <c>exp-uk-dup-5</c>, <c>exp-uk-dup-40</c>; <c>evidence/r-q-expr-sql/act-ins-autonumber</c>).
    /// </summary>
    private static SqlFailure? CheckExplicitAutoNumberIncrement(
        IReadOnlyList<ColumnDescriptor> columns,
        TableEditContext editContext,
        bool allowSingleRowAutocommitAccdb = false)
    {
        if (editContext.Counter is not { } counter)
        {
            return null;
        }
        for (int i = 0; i < columns.Count; i++)
        {
            if (columns[i].IsAutoNumber && counter.Increment != 1 && !(allowSingleRowAutocommitAccdb && counter.Increment != 0))
            {
                return SqlFailure.Open(
                    SqlPhase.Execute,
                    "NotModelled.Edit.AutoNumberIncrement",
                    $"explicit AutoNumber value under non-1 increment ({counter.Increment}) is not modelled (qualified.md R-CAT-1 CAT-X / R-FMT-2 Open)");
            }
        }
        return null;
    }

    // ---- SQL target conversion (records cited per type) ----------------------------------------------------------------

    /// <summary>
    /// Convert an evaluated expression value into a <see cref="NativeVariant"/> matching <paramref name="column"/>'s
    /// target type under Access SQL action rules (which differ from DAO <c>Field.Value</c> put rules):
    /// <list type="bullet">
    /// <item><b>Byte</b> (<c>r-fix-cursor-dao/ovf-insert-byte-failonerror</c>, <c>r-q-wire/int-sql-literal-byte</c>):
    /// banker's-rounded via <c>CLng</c>, then wrapped mod 256 (<c>300 → 44</c>, <c>256 → 0</c>, <c>-1 → 255</c>, <c>255.5 → 0</c>).</item>
    /// <item><b>Integer</b> (<c>r-q-wire/int-sql-literal-integer</c>, <c>r-q53-conv-abspos-subq-loc/conv-sql-ins-upd-accdb</c>): banker's-rounded via <c>CInt</c>; <c>VT_I4</c> overflow fails <b>6</b> (<c>Overflow</c>), <c>VT_DECIMAL</c> overflow (<c>32767.5</c>) fails <b>3464</b>.</item>
    /// <item><b>Long</b> (<c>r-q-wire/int-sql-literal-long</c>, <c>r-def-expr-sql/sql-insert-values-forms</c>, <c>r-sql-2-3/act-fail-conversion</c>):
    /// banker's-rounded via <c>CLng</c>; overflow or non-numeric text fails <b>3464</b> (<c>Data type mismatch in criteria expression.</c>).</item>
    /// <item><b>Text</b> (<c>r-def-expr-sql/sql-insert-values-forms</c>, <c>r-oledb-odbc/error-record-channels</c>):
    /// converts via <c>CStr</c>; DAO SQL silently truncates to <c>column.Length / 2</c> UTF-16 units, ADO
    /// <c>Connection.Execute</c> fails <b>3163</b> (<c>The field is too small...</c>), and ADO
    /// <c>Command.Execute</c> refuses by name (<c>NotModelled.AdoCommandTextOverflow</c>).</item>
    /// </list>
    /// The returned <paramref name="converted"/> owns any allocated BSTR and must be cleared with <see cref="SelectValues.Clear"/>.
    /// </summary>
    private static bool ConvertForColumn(
        in NativeVariant incoming,
        ColumnDescriptor column,
        ExpressionContext context,
        ActionErrorSource errorSource,
        out NativeVariant converted,
        out SqlFailure? failure,
        bool r8OverflowAs6 = false,
        bool allowExtendedDateTimeBytes = false,
        bool allowGuidLiteralText = false,
        bool valueIsExtendedDateTime = false)
    {
        converted = default;
        failure = null;
        VarType vt = incoming.Type;
        if (vt == VarType.Null)
        {
            // evidence/r-q53-conv-abspos-subq-loc/conv-sql-ins-upd-accdb, conv-sql-ins-upd-mdb (call 39):
            // Null into Yes/No stores False (VT_BOOL 0).
            converted = column.TypeCode == NativeTypes.Boolean
                ? new NativeVariant { Vt = (ushort)VarType.Bool, Int64 = 0 }
                : new NativeVariant { Vt = (ushort)VarType.Null };
            return true;
        }
        if (valueIsExtendedDateTime && column.TypeCode != NativeTypes.ExtendedDateTime && vt == (VarType.Array | VarType.UI1))
        {
            failure = SqlFailure.Open(
                SqlPhase.Execute,
                "NotModelled.ExtendedDateTimeConversion",
                $"converting a DATETIME2 expression value into column '{column.Name}' (type {column.TypeCode}) is not recorded");
            return false;
        }
        if (allowExtendedDateTimeBytes && column.TypeCode == NativeTypes.ExtendedDateTime && vt == (VarType.Array | VarType.UI1) && incoming.Pointer != 0)
        {
            // r-q49-dt2-draftprops/dt2-select-into-accdb: SelectCursor.Read projects a stored DATETIME2 column
            // as its raw 42-byte ASCII VT_ARRAY|VT_UI1 payload; decode and format as US DAO text for EditFrame.Assign.
            (int Lower, int Count)[] shape = SafeArrays.Shape(incoming.Pointer);
            if (shape.Length == 1 && shape[0].Count == ExtendedDateTimeCodec.PayloadBytes)
            {
                byte* ptr = (byte*)SafeArrays.ElementPointer(incoming.Pointer, shape[0].Lower);
                if (ExtendedDateTimeCodec.TryDecode(new ReadOnlySpan<byte>(ptr, ExtendedDateTimeCodec.PayloadBytes), out ExtendedDateTimeValue dt))
                {
                    string text = dt.FormatDao();
                    converted = new NativeVariant
                    {
                        Vt = (ushort)VarType.Bstr,
                        Pointer = Bstrs.FromUnits(text.Length, text, static (dest, src) => src.AsSpan().CopyTo(dest)),
                    };
                    return true;
                }
            }
            failure = SqlFailure.Ace(SqlPhase.Execute, 3464, SqlMessages.DataTypeMismatch);
            return false;
        }
        if (vt is VarType.Empty or VarType.Error
            || (((ushort)vt & 0xF000) != 0
                && !(vt == (VarType.Array | VarType.UI1)
                    && ((incoming.Pointer != 0 && column.TypeCode is NativeTypes.Binary or NativeTypes.Ole)
                        || (incoming.Pointer == 0 && column.TypeCode == NativeTypes.Binary)))))
        {
            failure = SqlFailure.Open(SqlPhase.Execute, "NotModelled.ActionConversion", $"value of VarType {vt} into column '{column.Name}'");
            return false;
        }

        switch (column.TypeCode)
        {
            case NativeTypes.Binary:
            case NativeTypes.Ole:
                {
                    if (vt == (VarType.Array | VarType.UI1) && incoming.Pointer == 0 && column.TypeCode == NativeTypes.Binary && column.IsFixed && column.Length > 0)
                    {
                        // evidence/r-wire/create-param (deb6f0bf2e.a1 #389-#390) & r-wire/read-param (88facdf1cb.a1 71[0]):
                        // SQL INSERT of an empty/null-SAFEARRAY Binary parameter into fixed BINARY(N) writes N zero bytes.
                        nint zeroArr = SafeArrays.Create(VarType.UI1, (0, column.Length));
                        new Span<byte>((byte*)SafeArrays.ElementPointer(zeroArr, 0), column.Length).Clear();
                        converted = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = zeroArr };
                        return true;
                    }
                    if (vt == (VarType.Array | VarType.UI1) && incoming.Pointer != 0)
                    {
                        (int Lower, int Count)[] shape = SafeArrays.Shape(incoming.Pointer);
                        if (shape.Length == 1)
                        {
                            // evidence/r-fix-wire-ado/create-sql-extra #20-#48: SQL INSERT of 0x<hex> writes binary bytes into
                            // BINARY(N) (truncating 256 -> 255 at #32) and LONGBINARY (preserving full length at #40-#48).
                            int count = shape[0].Count;
                            int keep = column.TypeCode == NativeTypes.Binary && column.Length > 0 ? Math.Min(count, column.Length) : count;
                            nint copy = SafeArrays.Create(VarType.UI1, (0, keep));
                            if (keep > 0)
                            {
                                new ReadOnlySpan<byte>((byte*)SafeArrays.ElementPointer(incoming.Pointer, shape[0].Lower), keep)
                                    .CopyTo(new Span<byte>((byte*)SafeArrays.ElementPointer(copy, 0), keep));
                            }
                            converted = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = copy };
                            return true;
                        }
                    }
                    if (column.TypeCode == NativeTypes.Ole && vt == VarType.Bstr)
                    {
                        // evidence/r-q111-ready-gate/allocator-lval-replace-and-txn-rollback-pages-accdb-mdb (f242ae3412.a1
                        // calls 5-10, 22, 49, 65, 104, 121, 134-139, 147, 170-171, 202-203):
                        // SQL INSERT/UPDATE of a non-empty BSTR (e.g. String(n, 'A')) into a LONGBINARY column stores
                        // its raw bytes (LenB == 2 * Len); empty BSTR into LONGBINARY stays refused until probed.
                        ReadOnlySpan<byte> rawBytes = Bstrs.Bytes(incoming.Pointer);
                        if (rawBytes.Length > 0)
                        {
                            nint copy = SafeArrays.Create(VarType.UI1, (0, rawBytes.Length));
                            rawBytes.CopyTo(new Span<byte>((byte*)SafeArrays.ElementPointer(copy, 0), rawBytes.Length));
                            converted = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = copy };
                            return true;
                        }
                    }
                    failure = SqlFailure.Open(SqlPhase.Execute, "NotModelled.ActionConversion", $"value of VarType {vt} into {(column.TypeCode == NativeTypes.Binary ? "BINARY" : "LONGBINARY")} column '{column.Name}'");
                    return false;
                }
            case NativeTypes.Byte:
                {
                    ScalarOutcome whole = ScalarKernel.Apply(ScalarDescriptor.Unary(ScalarOperation.CLng, 0, OperandContract.Expression), incoming, context);
                    if (whole.Succeeded)
                    {
                        byte wrapped = unchecked((byte)(int)whole.Value.Int64);
                        whole.Clear();
                        converted = new NativeVariant { Vt = (ushort)VarType.UI1, Int64 = wrapped };
                        return true;
                    }
                    failure = MapConversionKernelFailure(whole, column, overflowIs3464: false, overflowIs6: false);
                    return false;
                }
            case NativeTypes.Integer:
                {
                    // evidence/r-q-wire/int-sql-literal-integer: out-of-range VT_I4 literals (32768, -32769) fail 6 (Overflow);
                    // evidence/r-q53-conv-abspos-subq-loc/conv-sql-ins-upd-accdb, conv-sql-ins-upd-mdb (calls 34, 79, 84):
                    // half-to-even rounding ('0.5' -> 0), bad text ('abc') and VT_DECIMAL overflow (32767.5) fail 3464.
                    ScalarOutcome r = ScalarKernel.Apply(ScalarDescriptor.Unary(ScalarOperation.CInt, 0, OperandContract.Expression), incoming, context);
                    if (r.Succeeded)
                    {
                        converted = r.Value;
                        return true;
                    }
                    failure = MapConversionKernelFailure(r, column, overflowIs3464: vt == VarType.Decimal, overflowIs6: vt == VarType.I4);
                    return false;
                }
            case NativeTypes.Long:
                {
                    ScalarOutcome r = ScalarKernel.Apply(ScalarDescriptor.Unary(ScalarOperation.CLng, 0, OperandContract.Expression), incoming, context);
                    if (r.Succeeded)
                    {
                        converted = r.Value;
                        return true;
                    }
                    failure = MapConversionKernelFailure(r, column, overflowIs3464: true, overflowIs6: false);
                    return false;
                }
            case NativeTypes.BigInt:
                {
                    // evidence/r-q47-bigint-expr-edges/bi-ddl-insert-bounds-accdb, bi-insert-overflow-accdb, bi-update-bounds-accdb;
                    // evidence/r-def-expr-sql/expr-bigint-stored-arith;
                    // evidence/r-q78-dao-inproc-ready-gate/bigint-decimal-overflow-and-cdec-2arg (1482e5369b.a1 calls 51..84):
                    // VT_DECIMAL -> BIGINT uses banker's rounding with hi32 == 0 and [Int64.MinValue, Int64.MaxValue], else 3464;
                    // SQL literal overflow (VT_R8 1E19) fails 3464; expression arithmetic overflow widened to VT_R8 (B + 1, B - 1) fails 6.
                    if (vt == VarType.Decimal)
                    {
                        if (OwnedVariant.ReadDecimal(incoming).TryToAceBigInt(out long decBigInt))
                        {
                            converted = new NativeVariant { Vt = (ushort)VarType.I8, Int64 = decBigInt };
                            return true;
                        }
                        failure = SqlFailure.Ace(SqlPhase.Execute, 3464, SqlMessages.DataTypeMismatch);
                        return false;
                    }
                    NativeVariant source = incoming;
                    if (OwnedVariant.TryChangeScalar(&source, VarType.I8, context.Lcid, out converted, out int hr))
                    {
                        return true;
                    }
                    const int DispETypeMismatch = unchecked((int)0x80020005);
                    const int DispEOverflow = unchecked((int)0x8002000A);
                    if (hr == DispEOverflow && r8OverflowAs6 && vt == VarType.R8)
                    {
                        failure = SqlFailure.Ace(SqlPhase.Execute, 6, SqlMessages.Overflow);
                        return false;
                    }
                    if (hr is DispEOverflow or DispETypeMismatch)
                    {
                        failure = SqlFailure.Ace(SqlPhase.Execute, 3464, SqlMessages.DataTypeMismatch);
                        return false;
                    }
                    failure = SqlFailure.Open(SqlPhase.Execute, "NotModelled.ActionConversion", $"converting {vt} into BIGINT column '{column.Name}' (hr 0x{hr:X8})");
                    return false;
                }
            case NativeTypes.Single:
                {
                    // evidence/r-q53-conv-abspos-subq-loc/conv-sql-ins-upd-accdb, conv-sql-ins-upd-mdb (calls 99, 104):
                    // bad text ('abc') fails 3464; Single overflow (1e39) fails 6 (Overflow).
                    ScalarOutcome r = ScalarKernel.Apply(ScalarDescriptor.Unary(ScalarOperation.CSng, 0, OperandContract.Expression), incoming, context);
                    if (r.Succeeded)
                    {
                        converted = r.Value;
                        return true;
                    }
                    failure = MapConversionKernelFailure(r, column, overflowIs3464: false, overflowIs6: true);
                    return false;
                }
            case NativeTypes.Double:
                {
                    ScalarOutcome r = ScalarKernel.Apply(ScalarDescriptor.Unary(ScalarOperation.CDbl, 0, OperandContract.Expression), incoming, context);
                    if (r.Succeeded)
                    {
                        converted = r.Value;
                        return true;
                    }
                    failure = MapConversionKernelFailure(r, column, overflowIs3464: false, overflowIs6: false);
                    return false;
                }
            case NativeTypes.Currency:
                {
                    ScalarOutcome r = ScalarKernel.Apply(ScalarDescriptor.Unary(ScalarOperation.CCur, 0, OperandContract.Expression), incoming, context);
                    if (r.Succeeded)
                    {
                        converted = r.Value;
                        return true;
                    }
                    // evidence/r-q-fmt-sort/money-ties-accdb #74: 922337203685477.58075 into Currency fails 3464.
                    failure = MapConversionKernelFailure(r, column, overflowIs3464: true, overflowIs6: false);
                    return false;
                }
            case NativeTypes.DateTime:
                {
                    ScalarOutcome r = ScalarKernel.Apply(ScalarDescriptor.Unary(ScalarOperation.CDate, 0, OperandContract.Expression), incoming, context);
                    if (r.Succeeded)
                    {
                        converted = r.Value;
                        return true;
                    }
                    failure = MapConversionKernelFailure(r, column, overflowIs3464: false, overflowIs6: false);
                    return false;
                }
            case NativeTypes.Boolean:
                {
                    if (vt == VarType.Bstr)
                    {
                        ReadOnlySpan<char> bstr = Bstrs.Chars(incoming.Pointer);
                        if (bstr.Equals("True", StringComparison.OrdinalIgnoreCase) || bstr.Equals("False", StringComparison.OrdinalIgnoreCase))
                        {
                            // evidence/r-q53-conv-abspos-subq-loc/conv-sql-ins-upd-accdb, conv-sql-ins-upd-mdb (calls 24, 29):
                            // SQL INSERT/UPDATE rejects boolean-word text ('True', 'False') into Yes/No (BIT) with 3464.
                            failure = SqlFailure.Ace(SqlPhase.Execute, 3464, SqlMessages.DataTypeMismatch);
                            return false;
                        }
                    }
                    if (vt is VarType.R4 or VarType.R8 or VarType.Decimal or VarType.Currency)
                    {
                        // evidence/r-wire/create-sql (6fbd2ee0bf.a1 #89: INSERT INTO W (ID, FBool) VALUES (1205, 0.5)) and
                        // evidence/r-wire/read-sql (85[5]): SQL INSERT/UPDATE rounds fractional numbers via CLng before
                        // testing non-zero (0.5 -> 0 -> False), unlike DAO Field.Value (CBool(0.5) -> True).
                        ScalarOutcome rounded = ScalarKernel.Apply(ScalarDescriptor.Unary(ScalarOperation.CLng, 0, OperandContract.Expression), incoming, context);
                        if (rounded.Succeeded)
                        {
                            bool b = (int)rounded.Value.Int64 != 0;
                            rounded.Clear();
                            converted = new NativeVariant { Vt = (ushort)VarType.Bool, Int64 = b ? -1L : 0L };
                            return true;
                        }
                        if (rounded.Failure.Number != AceError.Overflow)
                        {
                            failure = MapConversionKernelFailure(rounded, column, overflowIs3464: false, overflowIs6: false);
                            return false;
                        }
                    }
                    ScalarOutcome r = ScalarKernel.Apply(ScalarDescriptor.Unary(ScalarOperation.CBool, 0, OperandContract.Expression), incoming, context);
                    if (r.Succeeded)
                    {
                        bool b = (short)r.Value.Int64 != 0;
                        r.Clear();
                        converted = new NativeVariant { Vt = (ushort)VarType.Bool, Int64 = b ? -1L : 0L };
                        return true;
                    }
                    failure = MapConversionKernelFailure(r, column, overflowIs3464: false, overflowIs6: false);
                    return false;
                }
            case NativeTypes.Text or NativeTypes.Memo:
                {
                    NativeVariant textVar;
                    bool ownsTextVar;
                    if (vt == VarType.Bstr)
                    {
                        textVar = incoming;
                        ownsTextVar = false;
                    }
                    else
                    {
                        ScalarOutcome r = ScalarKernel.Apply(ScalarDescriptor.Unary(ScalarOperation.CStr, 0, OperandContract.Expression), incoming, context);
                        if (!r.Succeeded)
                        {
                            failure = MapConversionKernelFailure(r, column, overflowIs3464: false, overflowIs6: false);
                            return false;
                        }
                        textVar = r.Value;
                        ownsTextVar = true;
                    }
                    try
                    {
                        ReadOnlySpan<char> units = Bstrs.Chars(textVar.Pointer);
                        int maxUnits = column.TypeCode == NativeTypes.Text ? column.Length / 2 : units.Length;
                        if (column.TypeCode == NativeTypes.Text && units.Length > maxUnits)
                        {
                            if (errorSource == ActionErrorSource.Ado)
                            {
                                failure = SqlFailure.Ace(
                                    SqlPhase.Execute,
                                    MutationError.FieldTooSmall,
                                    new MutationError(MutationError.FieldTooSmall, MutationErrorSource.Field).Describe());
                                return false;
                            }
                            if (errorSource == ActionErrorSource.AdoCommand)
                            {
                                failure = SqlFailure.Open(
                                    SqlPhase.Execute,
                                    "NotModelled.AdoCommandTextOverflow",
                                    $"Command.Execute text value length ({units.Length}) exceeds column '{column.Name}' width ({maxUnits}); neither 3163 nor truncation is recorded on Command.Execute");
                                return false;
                            }
                        }
                        int keep = Math.Min(units.Length, maxUnits);
                        if (ownsTextVar && keep == units.Length)
                        {
                            converted = textVar;
                            ownsTextVar = false;
                        }
                        else
                        {
                            nint copy = Bstrs.FromUnits(keep, textVar.Pointer, static (dest, src) => Bstrs.Chars(src)[..dest.Length].CopyTo(dest));
                            converted = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = copy };
                        }
                        return true;
                    }
                    finally
                    {
                        if (ownsTextVar)
                        {
                            SelectValues.Clear(ref textVar);
                        }
                    }
                }
            case NativeTypes.Guid:
                {
                    if (vt == VarType.Bstr)
                    {
                        ReadOnlySpan<char> chars = Bstrs.Chars(incoming.Pointer);
                        if (allowGuidLiteralText
                            && chars.Length >= 8
                            && chars.StartsWith("{guid ", StringComparison.OrdinalIgnoreCase)
                            && chars[^1] == '}'
                            && Guid.TryParseExact(chars[6..^1].Trim(), "B", out Guid literalGuid))
                        {
                            string canonical = "{guid " + literalGuid.ToString("B").ToUpperInvariant() + "}";
                            converted = new NativeVariant
                            {
                                Vt = (ushort)VarType.Bstr,
                                Pointer = Bstrs.FromUnits(canonical.Length, canonical, static (dest, src) => src.AsSpan().CopyTo(dest)),
                            };
                            return true;
                        }
                        if (chars.Length == 38 && chars[0] == '{' && chars[^1] == '}' && Guid.TryParseExact(chars, "B", out Guid directGuid))
                        {
                            string canonical = "{guid " + directGuid.ToString("B").ToUpperInvariant() + "}";
                            converted = new NativeVariant
                            {
                                Vt = (ushort)VarType.Bstr,
                                Pointer = Bstrs.FromUnits(canonical.Length, canonical, static (dest, src) => src.AsSpan().CopyTo(dest)),
                            };
                            return true;
                        }
                        // evidence/r-q73-lab-ready-gate/guid-literal-coercion-and-dt2-put-accdb (r-q73-q5b.a1 calls 30, 32, 33):
                        // SQL INSERT/UPDATE of invalid or string-quoted GUID text ('not-a-guid', 'bad', '{guid {...}}') coerces to Guid.Empty.
                        const string emptyGuid = "{guid {00000000-0000-0000-0000-000000000000}}";
                        converted = new NativeVariant
                        {
                            Vt = (ushort)VarType.Bstr,
                            Pointer = Bstrs.FromUnits(emptyGuid.Length, emptyGuid, static (dest, src) => src.AsSpan().CopyTo(dest)),
                        };
                        return true;
                    }
                    failure = SqlFailure.Open(SqlPhase.Execute, "NotModelled.ActionConversion", $"non-text {vt} into GUID column '{column.Name}'");
                    return false;
                }
            case NativeTypes.Numeric:
                {
                    // evidence/r-q51-codecs-props-compact/dec-desc-keys-accdb, dec-desc-keys-mdb, seek-args-decimal-accdb, seek-args-decimal-mdb;
                    // evidence/r-q53-conv-abspos-subq-loc/conv-sql-ins-upd-accdb, conv-sql-ins-upd-mdb (calls 34, 129, 134),
                    // dao-draft-decimal-accdb, dao-draft-decimal-mdb (call 146: Decimal(38, 0) passthrough):
                    // SQL INSERT/UPDATE converts numeric/text values via VariantChangeTypeEx(VT_DECIMAL), truncates excess
                    // fractional digits to column.NumericScale ('12.34575' -> 12.3457), fails 3464 on bad text ('abc'),
                    // and fails 3761 when integer magnitude exceeds column.NumericPrecision ('999999999999999.0').
                    NativeVariant source = incoming;
                    bool isDraftDecimal38 = column.NumericPrecision == 38 && column.NumericScale == 0;
                    if (!isDraftDecimal38 && (column.NumericPrecision is 0 or > 28 || column.NumericScale > column.NumericPrecision))
                    {
                        failure = SqlFailure.Open(SqlPhase.Execute, "NotModelled.ActionConversion", $"DECIMAL({column.NumericPrecision},{column.NumericScale}) column '{column.Name}'");
                        return false;
                    }
                    if (!OwnedVariant.TryChangeScalar(&source, VarType.Decimal, context.Lcid, out NativeVariant decVar, out int hr))
                    {
                        const int DispETypeMismatch = unchecked((int)0x80020005);
                        const int DispEOverflow = unchecked((int)0x8002000A);
                        if (hr == DispETypeMismatch)
                        {
                            failure = SqlFailure.Ace(SqlPhase.Execute, 3464, SqlMessages.DataTypeMismatch);
                            return false;
                        }
                        if (hr == DispEOverflow)
                        {
                            // r-q-wire/dec-scale-endpoints call 42: INSERT INTO DE (ID, V) VALUES (4, 99999999999999999999999999999) -> ACE 6 Overflow.
                            failure = SqlFailure.Ace(SqlPhase.Execute, AceError.Overflow, SqlMessages.Overflow);
                            return false;
                        }
                        failure = SqlFailure.Open(SqlPhase.Execute, "NotModelled.ActionConversion", $"converting {vt} into DECIMAL({column.NumericPrecision},{column.NumericScale}) column '{column.Name}' (hr 0x{hr:X8})");
                        return false;
                    }
                    if (isDraftDecimal38)
                    {
                        converted = decVar;
                        return true;
                    }
                    DecimalValue dv = OwnedVariant.ReadDecimal(decVar);
                    UInt128 magnitude = ((UInt128)dv.High32 << 64) | dv.Low64;
                    byte scale = dv.Scale;
                    while (scale > column.NumericScale)
                    {
                        magnitude /= 10;
                        scale--;
                    }
                    UInt128 limit = UInt128.One;
                    for (int i = 0; i < column.NumericPrecision; i++)
                    {
                        limit *= 10;
                    }
                    UInt128 maxBeforeScale = (limit - UInt128.One) / 10;
                    while (scale < column.NumericScale)
                    {
                        if (magnitude > maxBeforeScale)
                        {
                            failure = SqlFailure.Ace(
                                SqlPhase.Execute,
                                MutationError.DecimalPrecisionTooSmall,
                                new MutationError(MutationError.DecimalPrecisionTooSmall, MutationErrorSource.Database).Describe());
                            return false;
                        }
                        magnitude *= 10;
                        scale++;
                    }
                    if (magnitude >= limit)
                    {
                        failure = SqlFailure.Ace(
                            SqlPhase.Execute,
                            MutationError.DecimalPrecisionTooSmall,
                            new MutationError(MutationError.DecimalPrecisionTooSmall, MutationErrorSource.Database).Describe());
                        return false;
                    }
                    bool negative = magnitude != 0 && dv.Negative;
                    converted = OwnedVariant.DecimalCell(new DecimalValue(scale, negative, (uint)(magnitude >> 64), (ulong)magnitude));
                    return true;
                }
            case NativeTypes.ExtendedDateTime:
                {
                    // evidence/r-q49-dt2-draftprops/dt2-ddl-insert-bounds-accdb, dt2-update-invalid-accdb,
                    // evidence/r-q-fmt-sort/dt2-ticks-accdb: SQL INSERT/UPDATE accepts valid ISO/date/time text and
                    // #date# (VT_DATE); invalid dates, year 0, year >= 10000, and numbers fail 3464.
                    if (vt == VarType.Bstr)
                    {
                        if (!ExtendedDateTimeCodec.TryParseText(Bstrs.Chars(incoming.Pointer), out _))
                        {
                            failure = SqlFailure.Ace(SqlPhase.Execute, 3464, SqlMessages.DataTypeMismatch);
                            return false;
                        }
                        converted = SelectValues.Copy(incoming);
                        return true;
                    }
                    if (vt == VarType.Date)
                    {
                        if (!ExtendedDateTimeCodec.TryFromOleDate(incoming.Double, out _))
                        {
                            failure = SqlFailure.Ace(SqlPhase.Execute, 3464, SqlMessages.DataTypeMismatch);
                            return false;
                        }
                        converted = incoming;
                        return true;
                    }
                    failure = SqlFailure.Ace(SqlPhase.Execute, 3464, SqlMessages.DataTypeMismatch);
                    return false;
                }
            default:
                failure = SqlFailure.Open(SqlPhase.Execute, "NotModelled.ColumnType", $"column '{column.Name}' type code {column.TypeCode}");
                return false;
        }
    }

    private static SqlFailure MapConversionKernelFailure(
        ScalarOutcome outcome,
        ColumnDescriptor column,
        bool overflowIs3464,
        bool overflowIs6)
    {
        ScalarFailure f = outcome.Failure;
        if (f.Kind == ScalarFailureKind.NotModelled)
        {
            return SqlFailure.Open(SqlPhase.Execute, "NotModelled." + f.Case, $"converting into '{column.Name}': {f.Case}");
        }
        return f.Number switch
        {
            AceError.TypeMismatch or 13 => SqlFailure.Ace(SqlPhase.Execute, 3464, SqlMessages.DataTypeMismatch),
            AceError.Overflow when overflowIs3464 => SqlFailure.Ace(SqlPhase.Execute, 3464, SqlMessages.DataTypeMismatch),
            AceError.Overflow when overflowIs6 => SqlFailure.Ace(SqlPhase.Execute, 6, SqlMessages.Overflow),
            _ => SqlFailure.Open(SqlPhase.Execute, "NotModelled.ActionConversion", $"converting into '{column.Name}' (type {column.TypeCode}): {f.Describe()}"),
        };
    }

    internal static SqlFailure MapExpressionFailure(ExpressionFailure f, string source, Fragment fragment)
    {
        if (f.IsNotModelled)
        {
            return SqlFailure.Open(SqlPhase.Execute, f.NotModelled!, f.Message);
        }
        // evidence/r-q106-ready-gate/action-deleted-record-and-multiuser-lock-edges-accdb-mdb (c25c5afc7d.a1):
        // action scan/eval loops skip peer-deleted rows cleanly before mapping; if 3167 reaches this helper directly,
        // preserve ACE 3167 rather than refusing NotModelled.ActionDeletedRecord.
        if (f.Number == 3167)
        {
            return SqlFailure.Ace(SqlPhase.Execute, 3167, ExpressionMessages.RecordDeleted);
        }
        // r-q-expr-sql/fail-late-candidate: CLng('x') in UPDATE SET fails 3464 ("Data type mismatch in criteria expression.").
        if (f.Number is AceError.TypeMismatch or 13)
        {
            return SqlFailure.Ace(SqlPhase.Execute, 3464, SqlMessages.DataTypeMismatch);
        }
        // r-txn-1/stmt-expression-fail-d1: 100 / (ID - 3) fails 11 ("Division by zero").
        if (f.Number == AceError.DivisionByZero)
        {
            return SqlFailure.Ace(SqlPhase.Execute, 11, f.Message);
        }
        if (f.Number == AceError.Overflow)
        {
            return SqlFailure.Ace(SqlPhase.Execute, 6, SqlMessages.Overflow);
        }
        return SqlFailure.Of(f, SqlPhase.Execute, source, fragment.Start, fragment.End);
    }

    internal static SqlFailure MapSelectReadFailure(SqlFailure readFail)
    {
        if (readFail.Number == 3167)
        {
            return SqlFailure.Ace(SqlPhase.Execute, 3167, ExpressionMessages.RecordDeleted);
        }
        if (readFail.Number is AceError.TypeMismatch or 13)
        {
            return SqlFailure.Ace(SqlPhase.Execute, 3464, SqlMessages.DataTypeMismatch);
        }
        return readFail with { Phase = SqlPhase.Execute };
    }

    private static bool HandleEditOutcome(EditOutcome outcome, bool failOnError, out SqlFailure? failure)
    {
        if (outcome.Open != MutationOpen.None)
        {
            failure = SqlFailure.Open(SqlPhase.Execute, "NotModelled.Edit." + outcome.Open, outcome.Detail ?? outcome.Open.ToString());
            return true;
        }
        MutationError err = outcome.Error!.Value;
        if (err.Number == MutationError.RecordDeleted)
        {
            // evidence/r-q106-ready-gate/action-deleted-record-and-multiuser-lock-edges-accdb-mdb (c25c5afc7d.a1):
            // peer-deleted row encountered at Edit skips cleanly with zero 3167.
            failure = null;
            return false;
        }
        if (!failOnError && IsSkippableRowError(err.Number))
        {
            failure = null;
            return false;
        }
        failure = SqlFailure.Ace(SqlPhase.Execute, err.Number, err.Describe());
        return true;
    }

    private static bool HandleUpdateOutcome(UpdateOutcome outcome, bool failOnError, out SqlFailure? failure)
    {
        if (outcome.Open != MutationOpen.None)
        {
            failure = SqlFailure.Open(SqlPhase.Execute, "NotModelled.Edit." + outcome.Open, outcome.Detail ?? outcome.Open.ToString());
            return true;
        }
        MutationError err = outcome.Error!.Value;
        if (err.Number == MutationError.RecordDeleted)
        {
            // evidence/r-q106-ready-gate/action-deleted-record-and-multiuser-lock-edges-accdb-mdb (c25c5afc7d.a1):
            // peer-deleted row encountered at Delete/Update skips cleanly with zero 3167 (duplicate-target joined
            // DELETE checks deletedInBatch before calling Delete, preserving 3167 for r-q102).
            failure = null;
            return false;
        }
        if (!failOnError && IsSkippableRowError(err.Number))
        {
            failure = null;
            return false;
        }
        failure = SqlFailure.Ace(SqlPhase.Execute, err.Number, err.Describe());
        return true;
    }

    /// <summary>
    /// Starts a statement-level transaction without throwing on deferred-close flush refusals (II-08, BUG-CRB-037).
    /// </summary>
    private static bool TryBeginStatementTrans(TransactionCoordinator workspace, out SqlFailure? failure)
    {
        if (workspace.BeginTrans(out MutationOpen open, out string? reason) is { } beginErr)
        {
            failure = SqlFailure.Ace(SqlPhase.Execute, beginErr.Number, beginErr.Describe());
            return false;
        }
        if (open != MutationOpen.None)
        {
            string detail = reason ?? open.ToString();
            string name = detail.StartsWith("NotModelled.", StringComparison.Ordinal)
                ? detail.Split(':')[0].Trim()
                : "NotModelled.BeginTrans." + open;
            failure = SqlFailure.Open(SqlPhase.Execute, name, detail);
            return false;
        }
        failure = null;
        return true;
    }

    private static ActionOutcome FailWithRollback(
        TransactionCoordinator workspace,
        ref bool txnStarted,
        SqlFailure failure,
        Func<SqlFailure, bool>? acceptsFailure)
    {
        if (txnStarted)
        {
            txnStarted = false;
            if (CallerAcceptsFailure(failure, acceptsFailure))
            {
                // W-07/actions (9dnf): propagate ResolutionOutcome instead of discarding Rollback() failures.
                ResolutionOutcome rb = workspace.Rollback();
                if (!rb.Succeeded)
                {
                    return ActionOutcome.Fail(MapResolutionFailure(rb));
                }
            }
        }
        return ActionOutcome.Fail(failure);
    }

    private static SqlFailure MapResolutionFailure(ResolutionOutcome outcome) =>
        outcome.Error is { } err
            ? SqlFailure.Ace(SqlPhase.Execute, err.Number, err.Describe())
            : SqlFailure.Open(SqlPhase.Execute, "NotModelled.Edit." + outcome.Open, outcome.Detail ?? outcome.Open.ToString());

    /// <summary>Row-level constraint, referential integrity, and lock refusals skipped without dbFailOnError (R-SQL-2 SQL-CONTINUE, R-ERR-1 ERR-PARTIAL).</summary>
    private static bool IsSkippableRowError(int number) => number is
        MutationError.Duplicate or
        MutationError.Required or
        MutationError.ZeroLength or
        MutationError.RuleWithText or
        MutationError.RuleWithoutText or
        MutationError.NullInIndex or
        MutationError.RelatedRecordsExist or
        MutationError.RelatedRecordRequired or
        MutationError.LockedBySession or
        MutationError.WriteConflict;

    private static string FormatCheckConstraintNames(MutationSemantics semantics) =>
        semantics.CheckConstraints.Count > 0
            ? string.Join(", ", semantics.CheckConstraints.Select(c => $"'{c.Name}'"))
            : semantics.CheckConstraintsNotAdmitted ?? "'CheckConstraints'";

    private static void ClearAll(NativeVariant[] values)
    {
        for (int i = 0; i < values.Length; i++)
        {
            SelectValues.Clear(ref values[i]);
        }
    }

    private sealed class ActionRowContext(
        IRecordCursor? cursor,
        NativeVariant[] parameters,
        IReadOnlyList<BoundSubquery>? subqueries = null,
        ISqlActionDatabase? database = null,
        ExpressionHostContext? hostContext = null) : IExpressionRow
    {
        public IRecordCursor? Source(int source) => source == 0 ? cursor : null;

        public NativeVariant Slot(int slot) => parameters[slot - BoundSelect.ParameterSlot0];

        public bool EvaluateSubquery(int subqueryId, in NativeVariant leftOperand, out NativeVariant result, out ExpressionFailure? failure)
        {
            if (subqueries is null || database is null)
            {
                result = default;
                failure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.Subquery", "subquery in this action context");
                return false;
            }
            return CalcDb.Sql.Execution.SubqueryApplyOp.EvaluateSubquery(subqueries[subqueryId], this, parameters, database, leftOperand, out result, out failure);
        }

        public bool EvaluateDomain(DomainFunction function, ReadOnlySpan<NativeVariant> args, int site, out NativeVariant result, out ExpressionFailure? failure) =>
            EvaluateDomain(function, args, site, out result, out _, out failure);

        public bool EvaluateDomain(DomainFunction function, ReadOnlySpan<NativeVariant> args, int site, out NativeVariant result, out bool isExtendedDateTime, out ExpressionFailure? failure)
        {
            if (database is null)
            {
                result = default;
                isExtendedDateTime = false;
                failure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.DomainFunction", $"domain function {function} requires a database context");
                return false;
            }
            return DomainEvaluator.Evaluate(database, function, args, site, out result, out isExtendedDateTime, out failure, hostContext);
        }
    }

    private sealed class JoinedActionRowContext(
        SelectCursor cursor,
        IReadOnlyList<BoundSubquery> subqueries,
        ISqlActionDatabase database,
        NativeVariant[] paramValues) : IExpressionRow
    {
        private readonly IExpressionRow _inner = cursor;
        private int _overlaySlot = -1;
        private Dictionary<int, NativeValue>? _overlayValues;

        public void SetLiveOverlay(int sourceSlot, Dictionary<int, NativeValue>? overrides)
        {
            if (overrides is null || overrides.Count == 0)
            {
                _overlaySlot = -1;
                _overlayValues = null;
                return;
            }
            _overlaySlot = sourceSlot;
            _overlayValues = overrides;
        }

        public IRecordCursor? Source(int source) =>
            source == _overlaySlot && _overlayValues is not null && _inner.Source(source) is { } underlying
                ? new OverlayRecordCursor(underlying, _overlayValues)
                : _inner.Source(source);

        public NativeVariant Slot(int slot) => _inner.Slot(slot);

        public bool EvaluateSubquery(int subqueryId, in NativeVariant leftOperand, out NativeVariant result, out ExpressionFailure? failure) =>
            CalcDb.Sql.Execution.SubqueryApplyOp.EvaluateSubquery(subqueries[subqueryId], this, paramValues, database, leftOperand, out result, out failure);

        public bool EvaluateDomain(DomainFunction function, ReadOnlySpan<NativeVariant> args, int site, out NativeVariant result, out ExpressionFailure? failure) =>
            _inner.EvaluateDomain(function, args, site, out result, out failure);

        public bool EvaluateDomain(DomainFunction function, ReadOnlySpan<NativeVariant> args, int site, out NativeVariant result, out bool isExtendedDateTime, out ExpressionFailure? failure) =>
            _inner.EvaluateDomain(function, args, site, out result, out isExtendedDateTime, out failure);
    }

    internal static bool ColumnUsesBigInt(BoundSelect select, int colIndex)
    {
        if (colIndex < 0)
        {
            return false;
        }
        if (select.IsUnion)
        {
            return select.Arms!.Any(arm => ColumnUsesBigInt(arm, colIndex));
        }
        if (colIndex >= select.ColumnList.Count)
        {
            return false;
        }
        return ExpressionUsesBigInt(select, select.ColumnList[colIndex].Program);
    }

    private static bool ExpressionUsesBigInt(BoundSelect select, ExpressionProgram expr)
    {
        if (expr.Fields.Any(static f => f.Column.TypeCode == NativeTypes.BigInt))
        {
            return true;
        }
        if (!expr.UsesSlots)
        {
            return false;
        }
        if (select.Grouped)
        {
            for (int k = 0; k < select.Keys.Count; k++)
            {
                if (expr.UsesSlotInRange(k, k + 1) && ExpressionUsesBigInt(select, select.Keys[k]))
                {
                    return true;
                }
            }
            for (int a = 0; a < select.Aggregates.Count; a++)
            {
                int slot = select.Keys.Count + a;
                if (expr.UsesSlotInRange(slot, slot + 1)
                    && select.Aggregates[a].Argument is { } arg
                    && ExpressionUsesBigInt(select, arg))
                {
                    return true;
                }
            }
        }
        for (int s = 0; s < select.Sources.Count; s++)
        {
            if (select.Sources[s].Subquery is not { } sub || sub.ColumnList.Count == 0)
            {
                continue;
            }
            int baseSlot = BoundSelect.EncodeDerivedSlot(s, 0);
            if (!expr.UsesSlotInRange(baseSlot, baseSlot + sub.ColumnList.Count))
            {
                continue;
            }
            for (int c = 0; c < sub.ColumnList.Count; c++)
            {
                if (expr.UsesSlotInRange(baseSlot + c, baseSlot + c + 1) && ColumnUsesBigInt(sub, c))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool SupportsLiveOverlayColumn(ColumnDescriptor column) =>
        column.TypeCode == NativeTypes.Long;

    private static bool TryVariantToNativeValue(in NativeVariant variant, ColumnDescriptor column, out NativeValue value)
    {
        VarType vt = (VarType)variant.Vt;
        if (vt is VarType.Null or VarType.Empty)
        {
            value = NativeValue.Null;
            return true;
        }
        if (column.TypeCode == NativeTypes.Long && vt == VarType.I4)
        {
            value = new NativeValue(NativeKind.Long) { Integer = (int)variant.Int64 };
            return true;
        }
        value = default;
        return false;
    }

    private static bool HasUnassignedNullDisallowedKey(
        SourceSlot slot,
        TwoTableJoin twoTable,
        BoundAction plan,
        IReadOnlyList<int> assignmentIndexes,
        ISqlActionDatabase database)
    {
        TableEditContext? editContext = database.EditContext(slot.TableName, out _);
        if (editContext is null)
        {
            return false;
        }
        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
        int? rightJoinKeyPhys = twoTable.RightKey?.PhysicalNumber;
        foreach (Format.PhysicalIndex pi in slot.Table.PhysicalIndexes)
        {
            if (!pi.Required(idxRules))
            {
                continue;
            }
            foreach (Format.IndexColumn ic in pi.Columns)
            {
                if (rightJoinKeyPhys is { } joinPhys && ic.PhysicalNumber == joinPhys)
                {
                    continue;
                }
                ColumnDescriptor? col = slot.Table.Columns.FirstOrDefault(c => c.PhysicalNumber == ic.PhysicalNumber);
                if (col is null || col.IsAutoNumber)
                {
                    continue;
                }
                bool assigned = false;
                for (int j = 0; j < assignmentIndexes.Count; j++)
                {
                    if (plan.Assignments[assignmentIndexes[j]].Column.PhysicalNumber == col.PhysicalNumber)
                    {
                        assigned = true;
                        break;
                    }
                }
                if (assigned)
                {
                    continue;
                }
                ColumnSemantics? cs = editContext.Semantics.Columns.FirstOrDefault(c => c.Column.PhysicalNumber == col.PhysicalNumber);
                if (cs?.DefaultText is null)
                {
                    return true;
                }
            }
        }
        return false;
    }

    private sealed class OverlayRecordCursor(IRecordCursor inner, Dictionary<int, NativeValue> overrides) : IRecordCursor
    {
        public TableDefinition Table => inner.Table;
        public bool Bof => inner.Bof;
        public bool Eof => inner.Eof;
        public bool NoMatch => inner.NoMatch;
        public long RecordCount => inner.RecordCount;
        public MoveOutcome MoveFirst() => inner.MoveFirst();
        public MoveOutcome MoveLast() => inner.MoveLast();
        public MoveOutcome MoveNext() => inner.MoveNext();
        public MoveOutcome MovePrevious() => inner.MovePrevious();
        public MoveOutcome Move(long rows) => inner.Move(rows);
        public byte[]? GetBookmark(out CursorFailure? failure) => inner.GetBookmark(out failure);
        public CursorFailure? SetBookmark(ReadOnlySpan<byte> bookmark) => inner.SetBookmark(bookmark);

        public FieldResult Read(ColumnDescriptor column) =>
            overrides.TryGetValue(column.Ordinal, out NativeValue overridden)
                ? new FieldResult(overridden, null)
                : inner.Read(column);

        public TextFieldRead ReadText(ColumnDescriptor column) =>
            overrides.TryGetValue(column.Ordinal, out NativeValue overridden)
                ? new TextFieldRead(new FieldResult(overridden, null))
                : inner.ReadText(column);

        public void Dispose() { }
    }

    /// <summary>
    /// Chunked <see cref="RowId"/> sequence backed by an inline single-entry fast slot (avoiding 128 KiB LOH chunk
    /// allocation on point UPDATE/DELETE) and fixed-size 16,384-entry arrays (<c>128 KiB</c>/chunk) for bulk action
    /// queries (A-04 §6.5, O6, P17; Wave 8 × W-13 m2).
    /// </summary>
    internal sealed class RowIdChunkedList
    {
        public const int ChunkSize = 16_384;
        private const int ChunkShift = 14;
        private const int ChunkMask = ChunkSize - 1;

        private RowId _single;
        private List<RowId[]>? _chunks;
        private RowId[]? _currentChunk;
        private int _currentLen;

        public long Count { get; private set; }

        public int ChunkCount => _chunks?.Count ?? 0;

        public void Add(RowId id)
        {
            if (Count == 0)
            {
                _single = id;
                Count = 1;
                return;
            }
            if (_currentChunk is null)
            {
                _chunks = [];
                _currentChunk = new RowId[ChunkSize];
                _chunks.Add(_currentChunk);
                _currentChunk[0] = _single;
                _currentChunk[1] = id;
                _currentLen = 2;
                Count = 2;
                return;
            }
            if (_currentLen == ChunkSize)
            {
                _currentChunk = new RowId[ChunkSize];
                _chunks!.Add(_currentChunk);
                _currentLen = 0;
            }
            _currentChunk[_currentLen++] = id;
            Count++;
        }

        public RowId this[long index]
        {
            get
            {
                if ((ulong)index >= (ulong)Count)
                {
                    throw new ArgumentOutOfRangeException(nameof(index));
                }
                if (_chunks is null)
                {
                    return _single;
                }
                return _chunks[(int)(index >> ChunkShift)][(int)(index & ChunkMask)];
            }
        }
    }
}
