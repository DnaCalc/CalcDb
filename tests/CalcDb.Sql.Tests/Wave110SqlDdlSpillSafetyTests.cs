using System.Buffers.Binary;

using CalcDb.Catalog;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql.LinkedSource;
using CalcDb.Sql.Spill;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Isam.Edit;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 110 Track 1 SQL, DDL, spill, linked-outcome, and parameter parity regression tests
/// (<c>II-06</c>, <c>II-08</c>, <c>II-10</c>, <c>II-11</c>, <c>II-14</c>, <c>W-05</c>, <c>W-07</c>,
/// <c>R-SQL-1</c>, <c>R-SQL-2</c>, <c>R-SQL-3</c>, <c>R-CAT-1</c>, <c>R-TXN-1</c>, <c>R-LINK-1</c>,
/// <c>T-PLAT-34</c>, <c>T-PLAT-44</c>, <c>BUG-CRB-035</c>, <c>BUG-CRB-042</c>, <c>BUG-CRB-050</c>):
/// <list type="bullet">
///   <item>Bundle 1 (<c>BUG-CRB-035</c>): crosstab <c>SELECT DISTINCT</c> refuses unprojected <c>GROUP BY</c> keys
///     as <c>NotModelled.CrosstabDistinct</c> while keeping recorded projected-key <c>r-def-expr-sql/crosstab-syntax-errors</c>
///     #133 green; <c>ClassifyPopulation</c> refuses <c>RecordCount</c> on crosstab <c>DISTINCT</c>;
///     <c>ExecuteInsertSelect</c> passes <c>r8OverflowAs6</c> on <c>BigInt</c> expressions widened to <c>VT_R8</c>.</item>
///   <item>Bundle 2 (<c>BUG-CRB-042</c>): non-read-only depth-0 SQL <c>CREATE TABLE</c> <c>3010</c> routes through
///     <see cref="SchemaWriter.CreateTable"/> so <c>r-q66</c>/<c>r-q67</c> page-0/page-1 side effects fire (preserving
///     inside-transaction and read-only <c>3010</c>/<c>NotModelled</c>); <see cref="DdlBinder"/> maps
///     <c>Decimal</c>, <c>BigInt</c>, and <c>DateTime2</c> in <c>DdlTypeToNativeType</c>;
///     <see cref="ISqlDatabase.TryResolveLinkedTableFailure"/> surfaces linked-table errors in
///     <see cref="DomainEvaluator.Evaluate"/> and <see cref="BoundSelect.Prepare"/>;
///     <see cref="MultiParticipantOutcomeLedger.RollbackAll"/> requires explicit rollback confirmation.</item>
///   <item>Bundle 3 (<c>BUG-CRB-050</c>): <see cref="SpillableHashDistinct"/> preserves resident-vs-spilled equivalence
///     on <c>inserted</c>, <c>_duplicateValidator</c>, and first-inserted winner selection via monotonic insertion sequence
///     and frozen-resident probing; <see cref="SpillableAggregateStore"/> and <see cref="ExternalMergeSort"/> account
///     for merge <c>_frameBuffer</c> growth via <see cref="SqlExecutionBudget"/> and release chunk files in
///     <see cref="SpillableAggregateStore.TryDrainInKeyOrder"/> <c>finally</c>;
///     <see cref="QueryDefinitionCompiler.ClassifyFamily"/> handles quoted/bracketed semicolons in <c>PARAMETERS</c>.</item>
///   <item>Bundle 4 (<c>r-sql-13b/params-positions</c> calls 269..286): <c>ps11</c> (<c>UNION</c> arm parameter)
///     SQL-layer binding, family classification, metadata, and row replay against <c>r-sql-13b-main.accdb</c>.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave110SqlDdlSpillSafetyTests
{
    private const int DbFailOnError = 128;
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string DefSqlAccdbSha = "c654a4d6142d98748ef099461d0ee4b116a784449653052206edad0c65910b70";
    private const string Sql13bMainSha = "930a84695c32fb2984135ed60e828bf6f54288bcac39ced94ff8abeeb401100a";

    private static readonly DatabaseCollation GeneralCollation = DatabaseCollation.For(NewDatabaseRequest.GeneralLegacySort)!;

    private static readonly SourceSchema SampleOdbcSchema = new(
        schemaGeneration: 1,
        sourceTableName: "RemoteTbl",
        columns:
        [
            new SourceColumnSchema(1, "ID", new SourceSqlTypeDescriptor("LONG", 4, Nullable: false), NativeTypes.Long, VarType.I4, IsUpdatable: true),
        ],
        keys:
        [
            new SourceKeyDeclaration("PK_RemoteTbl", IsPrimary: true, DeclaredUnique: true, SourceVerifiedUnique: true, AllowsNulls: false, ["ID"]),
        ],
        comparisonEvidence: "General case-insensitive",
        typeMapEvidence: "Access-16-to-SQL");

    private static SourceBinding CreateTransactionalOdbcBinding() =>
        new(
            bindingGeneration: 1,
            SourceAdapterFamily.Odbc,
            "odbc-driver-adapter",
            "odbc://server/db#RemoteTbl",
            sourceIncarnation: 10,
            sessionIncarnation: 20,
            definitionGeneration: 1,
            SourceCapabilities.ConservativeOdbc(
                capabilityGeneration: 1,
                remoteCollationIdentity: "Latin1_General_CS_AS",
                caseSensitiveTextComparison: true,
                supportsTransactions: true,
                supportsNesting: false,
                preservesShortCircuitAndErrorOrder: false),
            SampleOdbcSchema);

    // =================================================================================================================
    // Bundle 1: BUG-CRB-035 (Crosstab SELECT DISTINCT & INSERT ... SELECT BigInt r8OverflowAs6)
    // =================================================================================================================

    [Fact]
    public void Bundle1_CrosstabDistinct_RefusesUnprojectedGroupByKey_PreservesRecordedCall133_AndRefusesRecordCount()
    {
        var db = new SqlFixture(DefSqlAccdbSha);

        // Recorded case (evidence/r-def-expr-sql/crosstab-syntax-errors d13571b02d.a1 call 133):
        // every GROUP BY key (G) is directly projected, so TRANSFORM Count(*) SELECT DISTINCT G FROM Dm GROUP BY G PIVOT S succeeds.
        using (BoundSelect? recorded = BoundSelect.Prepare("TRANSFORM Count(*) SELECT DISTINCT G FROM Dm GROUP BY G PIVOT S", db, out SqlFailure? recFail))
        {
            Assert.Null(recFail);
            Assert.NotNull(recorded);
            using SelectCursor? cur = SelectCursor.Open(recorded!, db, ResultKind.Snapshot, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.NotNull(cur);

            int count = 0;
            for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
            {
                count++;
            }
            Assert.Equal(4, count);

            // evidence/r-q109-ready-gate/vba-dao-ado-idioms-and-recordcount-matrix-accdb-mdb (765275189b.a1
            // calls 231..246 ACCDB & 649..664 MDB): TRANSFORM ... SELECT DISTINCT steps 1 -> 2 -> full.
            Assert.True(cur.TryRecordCount(out long rc, out _, out _));
            Assert.Equal(4, rc);
        }

        // Unprojected GROUP BY key (S is in GROUP BY but not projected in SELECT) must refuse explicitly instead of
        // silently emitting duplicate rows (BUG-CRB-035).
        using (BoundSelect? unprojected = BoundSelect.Prepare("TRANSFORM Count(*) SELECT DISTINCT G FROM Dm GROUP BY G, S PIVOT S", db, out SqlFailure? unprojFail))
        {
            Assert.Null(unprojected);
            Assert.NotNull(unprojFail);
            Assert.Equal("NotModelled.CrosstabDistinct", unprojFail!.NotModelled);
        }

        // Constant SELECT projection over GROUP BY key also has an unprojected key and refuses cleanly.
        using (BoundSelect? constProj = BoundSelect.Prepare("TRANSFORM Count(*) SELECT DISTINCT 1 AS k FROM Dm GROUP BY G PIVOT S", db, out SqlFailure? constFail))
        {
            Assert.Null(constProj);
            Assert.NotNull(constFail);
            Assert.Equal("NotModelled.CrosstabDistinct", constFail!.NotModelled);
        }
    }

    [Fact]
    public void Bundle1_InsertSelect_BigIntExpressionWidenedToR8_FailsAce6_WhileLiteral1E19Fails3464()
    {
        // evidence/r-q78-dao-inproc-ready-gate/bigint-decimal-overflow-and-cdec-2arg (1482e5369b.a1 calls 51..84):
        // literal VT_R8 1E19 -> BIGINT fails 3464; BigInt expression arithmetic widened to VT_R8 overflowing Int64 fails 6.
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE Src (ID LONG PRIMARY KEY, B BIGINT)", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE Dst (ID LONG PRIMARY KEY, B BIGINT)", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Src (ID, B) VALUES (1, 9223372036854775807)", db, options: DbFailOnError).Succeeded);

        // Literal VT_R8 1E19 (no BigInt column in expression) -> 3464 (Data type mismatch).
        ActionOutcome litOverflow = ActionExecutor.Execute(
            "INSERT INTO Dst (ID, B) SELECT 1, 1E19 FROM Src WHERE ID = 1",
            db,
            options: DbFailOnError);
        Assert.False(litOverflow.Succeeded);
        Assert.Equal(3464, litOverflow.Failure?.Number);

        // BigInt expression widened to VT_R8 (CDbl(B) * 2.0 produces VT_R8 = 1.8446744073709552E+19 without overflowing in SelectCursor.Read)
        // must fail ACE 6 (Overflow) in ExecuteInsertSelect, matching ExecuteUpdate (BUG-CRB-035).
        ActionOutcome exprOverflow = ActionExecutor.Execute(
            "INSERT INTO Dst (ID, B) SELECT 2, CDbl(B) * 2.0 FROM Src WHERE ID = 1",
            db,
            options: DbFailOnError);
        Assert.False(exprOverflow.Succeeded);
        Assert.Equal(6, exprOverflow.Failure?.Number);

        // Verify grouped, derived-table, and UNION source projections also detect BigInt columns (Gate 4 finding 1).
        ActionOutcome groupedOverflow = ActionExecutor.Execute(
            "INSERT INTO Dst (ID, B) SELECT 3, CDbl(B) * 2.0 FROM Src GROUP BY B",
            db,
            options: DbFailOnError);
        Assert.False(groupedOverflow.Succeeded);
        Assert.Equal(6, groupedOverflow.Failure?.Number);

        ActionOutcome derivedOverflow = ActionExecutor.Execute(
            "INSERT INTO Dst (ID, B) SELECT 4, CDbl(x) * 2.0 FROM (SELECT B AS x FROM Src WHERE ID = 1) AS Sub",
            db,
            options: DbFailOnError);
        Assert.False(derivedOverflow.Succeeded);
        Assert.Equal(6, derivedOverflow.Failure?.Number);

        ActionOutcome aggOverflow = ActionExecutor.Execute(
            "INSERT INTO Dst (ID, B) SELECT 5, Max(CDbl(B) * 2.0) FROM Src",
            db,
            options: DbFailOnError);
        Assert.False(aggOverflow.Succeeded);
        Assert.Equal(6, aggOverflow.Failure?.Number);

        using BoundSelect? unionBound = BoundSelect.Prepare(
            "SELECT 6 AS K, CDbl(B) * 2.0 AS V FROM Src WHERE ID = 1 UNION ALL SELECT 7 AS K, CDbl(1E19) AS V FROM Src WHERE ID = 1",
            db,
            out SqlFailure? unionFail);
        Assert.Null(unionFail);
        Assert.NotNull(unionBound);
        Assert.False(ActionExecutor.ColumnUsesBigInt(unionBound!, 0));
        Assert.True(ActionExecutor.ColumnUsesBigInt(unionBound!, 1));

        // Verify parity with ExecuteUpdate on the same expression.
        Assert.True(ActionExecutor.Execute("INSERT INTO Dst (ID, B) VALUES (2, 0)", db, options: DbFailOnError).Succeeded);
        ActionOutcome updOverflow = ActionExecutor.Execute(
            "UPDATE Src SET B = CDbl(B) * 2.0 WHERE ID = 1",
            db,
            options: DbFailOnError);
        Assert.False(updOverflow.Succeeded);
        Assert.Equal(6, updOverflow.Failure?.Number);
    }

    // =================================================================================================================
    // Bundle 2: BUG-CRB-042 (SQL CREATE TABLE 3010 side effects, DdlTypeToNativeType, ISqlDatabase linked hook, RollbackAll)
    // =================================================================================================================

    [Fact]
    public void Bundle2_SqlCreateTable3010_RoutesThroughSchemaWriter_AtDepth0_AndPreservesTxnAndRefusalSafety()
    {
        // evidence/r-q66-ready-gate/value-diff-defaults-and-dup-create-sql-accdb (69b549cbae.a1 calls 125-144, 159-179)
        // & evidence/r-q67-ready-gate/coll-append-and-enum-mutation-accdb (9757512bd7.a1 calls 63[1..11]):
        // Depth-0 SQL CREATE TABLE 3010 routes through SchemaWriter.CreateTable, advancing the page-0 commit counter
        // (offset 0xE02 on shared ACCDB) and reserving/rolling back the GlobalMap extent.
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE Existing (ID LONG)", db).Succeeded);

        // Publish close-commit on the initial session so GlobalMap pending extents are released before re-opening (matching r-q66).
        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);

        // Re-open fresh session on the post-CREATE image so session has no prior extent reservation yet (matching r-q66).
        using var fresh = new WritableSqlFixture(db.Image.Snapshot());
        byte[] before3010 = fresh.Image.Snapshot();
        uint counterBefore = BinaryPrimitives.ReadUInt16LittleEndian(before3010.AsSpan(0xE02, 2));

        // 1. Caller refuses 3010 -> acceptsFailure returns false -> zero bytes written.
        ActionOutcome refusedByCaller = DdlExecutor.Execute(
            "CREATE TABLE Existing (ID LONG)",
            fresh,
            source: ActionErrorSource.Database,
            acceptsFailure: static f => f.Number != 3010);
        Assert.False(refusedByCaller.Succeeded);
        Assert.Equal(3010, refusedByCaller.Failure?.Number);
        Assert.Equal(before3010, fresh.Image.Snapshot());

        // 2. Depth > 0 (inside BeginTrans) -> returns ACE 3010 without NotModelled.TransactionalDdlOverlay and without depth-0 write.
        Assert.Null(fresh.Workspace.BeginTrans());
        ActionOutcome inTxn = DdlExecutor.Execute("CREATE TABLE Existing (ID LONG)", fresh, source: ActionErrorSource.Database);
        Assert.False(inTxn.Succeeded);
        Assert.Equal(3010, inTxn.Failure?.Number);
        Assert.True(fresh.Workspace.Rollback().Succeeded);
        Assert.Equal(before3010, fresh.Image.Snapshot());

        // 3. Depth 0 shared SQL CREATE TABLE 3010 -> fires r-q66 extent reservation (+1 commit counter at 0xE02).
        ActionOutcome first3010 = DdlExecutor.Execute("CREATE TABLE Existing (ID LONG)", fresh, source: ActionErrorSource.Database);
        Assert.False(first3010.Succeeded);
        Assert.Equal(3010, first3010.Failure?.Number);
        Assert.Equal("Table 'Existing' already exists.", first3010.Failure?.Message);

        byte[] afterFirst = fresh.Image.Snapshot();
        uint counterAfterFirst = BinaryPrimitives.ReadUInt16LittleEndian(afterFirst.AsSpan(0xE02, 2));
        Assert.Equal(counterBefore + 1, counterAfterFirst);

        // 4. Close-commit on fresh frees the r-q66 reserved extent (+1 commit counter at 0xE02).
        Assert.Equal(MutationOpen.None, fresh.Workspace.PublishCloseCommit(fresh.Cache).Open);
        byte[] afterClose = fresh.Image.Snapshot();
        uint counterAfterClose = BinaryPrimitives.ReadUInt16LittleEndian(afterClose.AsSpan(0xE02, 2));
        Assert.Equal(counterAfterFirst + 1, counterAfterClose);

        // 5. Session with an active GlobalMap extent reservation (SessionReservedPages > 0):
        // repeated SQL CREATE TABLE 3010 fires r-q67 loop rollback, consuming 2 reserved pages into PendingRolledBackPages
        // on the first duplicate and freeing those 2 pages in page 1 (+1 on 0xE02) on the second duplicate.
        using var loopDb = new WritableSqlFixture(EmptyAccdbSha);
        for (int t = 0; t < 16 && loopDb.Workspace.SessionReservedPages(loopDb.Cache).Count < 4; t++)
        {
            Assert.True(ActionExecutor.Execute($"CREATE TABLE LoopT{t} (ID LONG)", loopDb).Succeeded);
        }
        int reservedBefore = loopDb.Workspace.SessionReservedPages(loopDb.Cache).Count;
        Assert.True(reservedBefore >= 4);
        uint loopCounter0 = BinaryPrimitives.ReadUInt16LittleEndian(loopDb.Image.Snapshot().AsSpan(0xE02, 2));

        ActionOutcome loop1 = DdlExecutor.Execute("CREATE TABLE LoopT0 (ID LONG)", loopDb, source: ActionErrorSource.Database);
        Assert.False(loop1.Succeeded);
        Assert.Equal(3010, loop1.Failure?.Number);
        IReadOnlyList<uint> pending1 = loopDb.Workspace.PendingRolledBackPages(loopDb.Cache);
        Assert.Equal(2, pending1.Count);
        Assert.Equal(reservedBefore - 2, loopDb.Workspace.SessionReservedPages(loopDb.Cache).Count);

        ActionOutcome loop2 = DdlExecutor.Execute("CREATE TABLE LoopT0 (ID LONG)", loopDb, source: ActionErrorSource.Database);
        Assert.False(loop2.Succeeded);
        Assert.Equal(3010, loop2.Failure?.Number);
        IReadOnlyList<uint> pending2 = loopDb.Workspace.PendingRolledBackPages(loopDb.Cache);
        Assert.Equal(2, pending2.Count);
        Assert.NotEqual(pending1, pending2);
        uint loopCounter2 = BinaryPrimitives.ReadUInt16LittleEndian(loopDb.Image.Snapshot().AsSpan(0xE02, 2));
        Assert.Equal(loopCounter0 + 1, loopCounter2);
    }

    [Fact]
    public void Bundle2_DdlTypeToNativeType_ValidatesDecimalBigIntDateTime2ForeignKeysAccurately()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE P_Long (ID LONG PRIMARY KEY)", db).Succeeded);
        TableDefinition template = db.Table("P_Long")!;
        ColumnDescriptor pkCol = template.Columns[0];

        var syntheticDb = new SyntheticParentSqlDatabase(
            db,
            new Dictionary<string, TableDefinition>(StringComparer.OrdinalIgnoreCase)
            {
                ["P_Big"] = template with { Columns = [pkCol with { TypeCode = NativeTypes.BigInt }] },
                ["P_Dec"] = template with { Columns = [pkCol with { TypeCode = NativeTypes.Numeric }] },
                ["P_Dt2"] = template with { Columns = [pkCol with { TypeCode = NativeTypes.ExtendedDateTime }] },
            });

        // 1. Self-referencing FK between BigInt and DateTime2 must NOT match (previously both mapped to 0!).
        DdlStatement? selfMismatchStmt = DdlParser.Parse(
            "CREATE TABLE BadSelf (ID BIGINT PRIMARY KEY, ParentDt DATETIME2 REFERENCES BadSelf (ID))",
            out SqlFailure? parseFail);
        Assert.Null(parseFail);
        Assert.NotNull(selfMismatchStmt);
        BoundDdl? selfMismatchPlan = DdlBinder.Bind(selfMismatchStmt!, syntheticDb, out SqlFailure? bindFail);
        Assert.Null(selfMismatchPlan);
        Assert.Equal("NotModelled.DdlForeignKeyTypeMismatch", bindFail?.NotModelled);

        // 2. Self-referencing FK between Decimal and BigInt must NOT match.
        DdlStatement? decVsBigStmt = DdlParser.Parse(
            "CREATE TABLE BadSelf2 (ID DECIMAL(18, 4) PRIMARY KEY, ParentB BIGINT REFERENCES BadSelf2 (ID))",
            out SqlFailure? parseFail2,
            allowAdoCheck: true);
        Assert.Null(parseFail2);
        BoundDdl? decVsBigPlan = DdlBinder.Bind(decVsBigStmt!, syntheticDb, out SqlFailure? bindFail2, SchemaRoute.Ado);
        Assert.Null(decVsBigPlan);
        Assert.Equal("NotModelled.DdlForeignKeyTypeMismatch", bindFail2?.NotModelled);

        // 3. Cross-table FK from BigInt column to BigInt PK passes type validation; cross-table FK from Long to BigInt fails type mismatch.
        DdlStatement? bigCrossStmt = DdlParser.Parse(
            "CREATE TABLE C_Big (ID LONG PRIMARY KEY, PID BIGINT REFERENCES P_Big (ID))",
            out SqlFailure? parseFail3);
        Assert.Null(parseFail3);
        _ = DdlBinder.Bind(bigCrossStmt!, syntheticDb, out SqlFailure? bindFail3);
        Assert.NotEqual("NotModelled.DdlForeignKeyTypeMismatch", bindFail3?.NotModelled);

        DdlStatement? bigCrossMismatch = DdlParser.Parse(
            "CREATE TABLE C_BigBad (ID LONG PRIMARY KEY, PID LONG REFERENCES P_Big (ID))",
            out SqlFailure? parseFail3b);
        Assert.Null(parseFail3b);
        Assert.Null(DdlBinder.Bind(bigCrossMismatch!, syntheticDb, out SqlFailure? bindFail3b));
        Assert.Equal("NotModelled.DdlForeignKeyTypeMismatch", bindFail3b?.NotModelled);

        // 4. Cross-table FK from Decimal column to Decimal PK passes type validation; mismatched type fails.
        DdlStatement? decCrossStmt = DdlParser.Parse(
            "CREATE TABLE C_Dec (ID LONG PRIMARY KEY, PID DECIMAL(18, 4) REFERENCES P_Dec (ID))",
            out SqlFailure? parseFail4,
            allowAdoCheck: true);
        Assert.Null(parseFail4);
        _ = DdlBinder.Bind(decCrossStmt!, syntheticDb, out SqlFailure? bindFail4, SchemaRoute.Ado);
        Assert.NotEqual("NotModelled.DdlForeignKeyTypeMismatch", bindFail4?.NotModelled);

        // 5. Cross-table FK from DateTime2 column to DateTime2 PK passes type validation; mismatched DateTime fails.
        DdlStatement? dt2CrossStmt = DdlParser.Parse(
            "CREATE TABLE C_Dt2 (ID LONG PRIMARY KEY, PID DATETIME2 REFERENCES P_Dt2 (ID))",
            out SqlFailure? parseFail5);
        Assert.Null(parseFail5);
        _ = DdlBinder.Bind(dt2CrossStmt!, syntheticDb, out SqlFailure? bindFail5);
        Assert.NotEqual("NotModelled.DdlForeignKeyTypeMismatch", bindFail5?.NotModelled);

        DdlStatement? dt2CrossMismatch = DdlParser.Parse(
            "CREATE TABLE C_Dt2Bad (ID LONG PRIMARY KEY, PID DATETIME REFERENCES P_Dt2 (ID))",
            out SqlFailure? parseFail5b);
        Assert.Null(parseFail5b);
        Assert.Null(DdlBinder.Bind(dt2CrossMismatch!, syntheticDb, out SqlFailure? bindFail5b));
        Assert.Equal("NotModelled.DdlForeignKeyTypeMismatch", bindFail5b?.NotModelled);
    }

    private sealed class LinkedFailureSqlDatabase(ISqlDatabase inner, Dictionary<string, SqlFailure> linkedFailures) : ISqlDatabase
    {
        public TableDefinition? Table(string name) => inner.Table(name);
        public bool IsQuery(string name) => inner.IsQuery(name);
        public string? SavedSelectSql(string name) => inner.SavedSelectSql(name);
        public RowReader? OpenRows(TableDefinition table, out string? failure) => inner.OpenRows(table, out failure);
        public IndexNavigator? OpenIndex(TableDefinition table, PhysicalIndex index, out string? failure) => inner.OpenIndex(table, index, out failure);
        public ExpressionContext Context => inner.Context;
        public SqlFailure? TryResolveLinkedTableFailure(string name) =>
            linkedFailures.TryGetValue(name, out SqlFailure? f) ? f : null;
    }

    [Fact]
    public void Bundle2_ISqlDatabase_LinkedTableFailureHook_SurfacesInDomainEvaluatorAndSqlBinder()
    {
        var baseDb = new SqlFixture(DefSqlAccdbSha);
        var linkedDb = new LinkedFailureSqlDatabase(
            baseDb,
            new Dictionary<string, SqlFailure>(StringComparer.OrdinalIgnoreCase)
            {
                ["LkMissingFile"] = SqlFailure.Ace(SqlPhase.Bind, 3024, "Could not find file 'C:\\missing\\back.accdb'."),
                ["LkOdbc"] = SqlFailure.Open(SqlPhase.Bind, "NotModelled.LinkedTable", "ODBC linked table 'LkOdbc' is not modelled"),
            });

        // 1. DomainEvaluator.Evaluate surfaces linked ACE 3024 instead of 3078.
        using OwnedVariant exprArg = OwnedVariant.FromText("ID");
        using OwnedVariant missingLinkArg = OwnedVariant.FromText("LkMissingFile");
        Assert.False(DomainEvaluator.Evaluate(linkedDb, DomainFunction.DLookup, [*exprArg.Pointer, *missingLinkArg.Pointer], site: 0, out _, out ExpressionFailure? f3024));
        Assert.NotNull(f3024);
        Assert.False(f3024!.IsNotModelled);
        Assert.Equal(3024, f3024.Number);
        Assert.Contains("Could not find file", f3024.Message);

        // 2. DomainEvaluator.Evaluate surfaces NotModelled.LinkedTable instead of 3078.
        using OwnedVariant odbcLinkArg = OwnedVariant.FromText("LkOdbc");
        Assert.False(DomainEvaluator.Evaluate(linkedDb, DomainFunction.DCount, [*exprArg.Pointer, *odbcLinkArg.Pointer], site: 0, out _, out ExpressionFailure? fOdbc));
        Assert.NotNull(fOdbc);
        Assert.True(fOdbc!.IsNotModelled);
        Assert.Equal("NotModelled.LinkedTable", fOdbc.NotModelled);

        // 3. Truly non-existent table still fails ACE 3078.
        using OwnedVariant absentArg = OwnedVariant.FromText("NoSuchTable");
        Assert.False(DomainEvaluator.Evaluate(linkedDb, DomainFunction.DLookup, [*exprArg.Pointer, *absentArg.Pointer], site: 0, out _, out ExpressionFailure? f3078));
        Assert.NotNull(f3078);
        Assert.Equal(3078, f3078!.Number);

        // 4. SqlBinder also uses TryResolveLinkedTableFailure before falling back to 3078.
        using BoundSelect? sel3024 = BoundSelect.Prepare("SELECT * FROM LkMissingFile", linkedDb, out SqlFailure? selFail3024);
        Assert.Null(sel3024);
        Assert.Equal(3024, selFail3024?.Number);

        using BoundSelect? selOdbc = BoundSelect.Prepare("SELECT * FROM LkOdbc", linkedDb, out SqlFailure? selFailOdbc);
        Assert.Null(selOdbc);
        Assert.Equal("NotModelled.LinkedTable", selFailOdbc?.NotModelled);
    }

    [Fact]
    public void Bundle2_MultiParticipantOutcomeLedger_RollbackAll_RequiresExplicitConfirmation()
    {
        var sessionKey = new SourceSessionKey(SourceAdapterFamily.Odbc, "odbc://server/db#RemoteTbl", isolateOdbcTrans: true, "ws1", "cred1");

        // 1. Null rollback callback must NOT report Succeeded / AllRolledBack -> Unresolved + UnresolvedRequiresObservation.
        using (SourceBinding binding = CreateTransactionalOdbcBinding())
        {
            var ledger = new MultiParticipantOutcomeLedger();
            ledger.EnlistParticipant("p1", binding, sessionKey);
            Assert.True(ledger.TryBeginTransaction(out _));
            ledger.MarkSubmitted("p1", acceptedOperationId: 101, provisionalRowsAffected: 2);

            MultiParticipantLedgerReceipt receipt = ledger.RollbackAll();
            Assert.Equal(MultiParticipantCommitOutcome.UnresolvedRequiresObservation, receipt.OverallOutcome);
            Assert.Equal(SourceParticipantOutcome.Unresolved, receipt.LinkedParticipants[0].Outcome);
            Assert.Contains("RollbackConfirmationMissing", receipt.LinkedParticipants[0].SettlementNote!, StringComparison.Ordinal);
        }

        // 2. Throwing rollback callback marks failing participant Unresolved and still rolls back remaining participants.
        using (SourceBinding binding = CreateTransactionalOdbcBinding())
        {
            var ledger = new MultiParticipantOutcomeLedger();
            ledger.EnlistParticipant("p1", binding, sessionKey);
            ledger.EnlistParticipant("p2", binding, sessionKey);
            Assert.True(ledger.TryBeginTransaction(out _));
            ledger.MarkSubmitted("p1", acceptedOperationId: 201, provisionalRowsAffected: 1);
            ledger.MarkSubmitted("p2", acceptedOperationId: 202, provisionalRowsAffected: 1);

            var rolledIds = new List<string>();
            MultiParticipantLedgerReceipt receipt = ledger.RollbackAll(id =>
            {
                rolledIds.Add(id);
                if (id == "p1")
                {
                    throw new IOException("connection reset during ROLLBACK");
                }
            });

            Assert.Equal(["p1", "p2"], rolledIds);
            Assert.Equal(MultiParticipantCommitOutcome.UnresolvedRequiresObservation, receipt.OverallOutcome);
            Assert.Equal(SourceParticipantOutcome.Unresolved, receipt.LinkedParticipants[0].Outcome);
            Assert.Contains("connection reset", receipt.LinkedParticipants[0].FailureDetail!, StringComparison.Ordinal);
            Assert.Equal(SourceParticipantOutcome.Succeeded, receipt.LinkedParticipants[1].Outcome);
            Assert.Contains("rolled back", receipt.LinkedParticipants[1].SettlementNote!, StringComparison.OrdinalIgnoreCase);
        }

        // 3. Func<string, bool> returning false marks participant Unresolved; returning true confirms AllRolledBack.
        using (SourceBinding binding = CreateTransactionalOdbcBinding())
        {
            var ledgerFalse = new MultiParticipantOutcomeLedger();
            ledgerFalse.EnlistParticipant("p1", binding, sessionKey);
            Assert.True(ledgerFalse.TryBeginTransaction(out _));
            ledgerFalse.MarkSubmitted("p1", acceptedOperationId: 301, provisionalRowsAffected: 1);
            MultiParticipantLedgerReceipt unconfirmed = ledgerFalse.RollbackAll(_ => false);
            Assert.Equal(MultiParticipantCommitOutcome.UnresolvedRequiresObservation, unconfirmed.OverallOutcome);
            Assert.Equal(SourceParticipantOutcome.Unresolved, unconfirmed.LinkedParticipants[0].Outcome);

            var ledgerTrue = new MultiParticipantOutcomeLedger();
            ledgerTrue.EnlistParticipant("p1", binding, sessionKey);
            Assert.True(ledgerTrue.TryBeginTransaction(out _));
            ledgerTrue.MarkSubmitted("p1", acceptedOperationId: 302, provisionalRowsAffected: 1);
            MultiParticipantLedgerReceipt confirmed = ledgerTrue.RollbackAll(_ => true);
            Assert.Equal(MultiParticipantCommitOutcome.AllRolledBack, confirmed.OverallOutcome);
            Assert.Equal(SourceParticipantOutcome.Succeeded, confirmed.LinkedParticipants[0].Outcome);
        }

        // 4. Already-committed participant cannot be silently declared rolled back -> FailedWithKnownEffect + PartialOrMixedOutcome.
        using (SourceBinding binding = CreateTransactionalOdbcBinding())
        {
            var ledger = new MultiParticipantOutcomeLedger();
            ledger.EnlistParticipant("p1", binding, sessionKey);
            Assert.True(ledger.TryBeginTransaction(out _));
            ledger.MarkSubmitted("p1", acceptedOperationId: 401, provisionalRowsAffected: 1);
            ledger.RecordCommitSuccess("p1", rowsAffected: 1);

            MultiParticipantLedgerReceipt receipt = ledger.RollbackAll(_ => true);
            Assert.Equal(MultiParticipantCommitOutcome.PartialOrMixedOutcome, receipt.OverallOutcome);
            Assert.Equal(SourceParticipantOutcome.FailedWithKnownEffect, receipt.LinkedParticipants[0].Outcome);
            Assert.Contains("AlreadyCommittedParticipantCannotBeRolledBack", receipt.LinkedParticipants[0].SettlementNote!, StringComparison.Ordinal);
        }

        // 5. Confirmed rollback followed by SettleCommit must NOT report AllCommitted (Gate 4 finding 3).
        using (SourceBinding binding = CreateTransactionalOdbcBinding())
        {
            var ledger = new MultiParticipantOutcomeLedger();
            ledger.EnlistParticipant("p1", binding, sessionKey);
            Assert.True(ledger.TryBeginTransaction(out _));
            ledger.MarkSubmitted("p1", acceptedOperationId: 501, provisionalRowsAffected: 1);

            MultiParticipantLedgerReceipt rb = ledger.RollbackAll(_ => true);
            Assert.Equal(MultiParticipantCommitOutcome.AllRolledBack, rb.OverallOutcome);

            MultiParticipantLedgerReceipt laterCommit = ledger.SettleCommit(simulatedLocalDisposition: LocalParticipantDisposition.Committed);
            Assert.Equal(MultiParticipantCommitOutcome.PartialOrMixedOutcome, laterCommit.OverallOutcome);
        }
    }

    // =================================================================================================================
    // Bundle 3: BUG-CRB-050 (SpillableHashDistinct equivalence, budgeted merge frame buffers, chunk cleanup, LeadKeyword)
    // =================================================================================================================

    [Fact]
    public void Bundle3_SpillableHashDistinct_ResidentVsSpilledEquivalence_FirstInsertedWinnerAndFrozenProbe()
    {
        var comparer = new SqlKeyComparer(GeneralCollation);

        // Input sequence with REVERSED caller orderTokens (so orderToken disagrees with insertion order!)
        // and mixed casing on duplicates so winner casing, payload, and caller OrderToken are observable.
        var inputs = new List<(string Key, int Payload, long OrderToken)>();
        for (int i = 0; i < 30; i++)
        {
            inputs.Add(($"Key_{i:D2}_First", i * 10 + 1, 10000 - i));
        }
        // Re-insert duplicates of both resident (0..11) and spilled (12..29) keys with LOWER orderTokens and UPPERCASE spelling.
        for (int i = 0; i < 30; i++)
        {
            inputs.Add(($"KEY_{i:D2}_FIRST", i * 10 + 9, 100 + i));
        }

        List<(string Key, int Payload, long OrderToken)> Run(long budgetBytes, long dirBytes, out bool spilled, out List<bool> insertedFlags, out List<(string Winner, string Incoming)> validatorCalls)
        {
            using var store = new MemorySqlTempStore();
            var budget = new SqlExecutionBudget(ordinaryLimitBytes: budgetBytes, cleanupReserveBytes: 4096, residentDirectoryLimitBytes: dirBytes);
            var opts = new SqlExecutionOptions { Budget = budget, TempStore = store, HashSeed = 777UL };
            var calls = new List<(string Winner, string Incoming)>();
            var flags = new List<bool>(inputs.Count);

            using var distinct = new SpillableHashDistinct(
                comparer,
                keyCount: 1,
                payloadCount: 1,
                budget,
                store,
                opts,
                duplicateValidator: (rep, cur) =>
                {
                    calls.Add((Bstrs.Chars(rep[0].Pointer).ToString(), Bstrs.Chars(cur[0].Pointer).ToString()));
                    return null;
                });

            for (int i = 0; i < inputs.Count; i++)
            {
                (string k, int p, long tok) = inputs[i];
                using OwnedVariant kv = OwnedVariant.FromText(k);
                using OwnedVariant pv = OwnedVariant.FromInt32(p);
                Assert.True(distinct.TryInsert([*kv.Pointer], [*pv.Pointer], tok, (uint)i, out bool ins, out SqlFailure? f), f?.ToString());
                flags.Add(ins);
            }

            spilled = distinct.SpilledToContinuation;
            insertedFlags = flags;

            Assert.True(distinct.TryDrainAscending(out HashDrainCursor? cursor, out SqlFailure? df), df?.ToString());
            var output = new List<(string, int, long)>();
            using (cursor!)
            {
                while (cursor.TryNext(out SortSpillRecord rec, out SqlFailure? nf))
                {
                    Assert.Null(nf);
                    output.Add((Bstrs.Chars(rec.KeyCells[0].Pointer).ToString(), (int)rec.PayloadCells[0].Int64, rec.OrderToken));
                    rec.Dispose();
                }
            }
            validatorCalls = calls;
            Assert.Equal(0L, budget.OrdinaryUsedBytes);
            Assert.Equal(store.CreatedCount, store.DeletedCount);
            return output;
        }

        var residentRows = Run(budgetBytes: 256 * 1024, dirBytes: 128 * 1024, out bool resSpilled, out List<bool> resFlags, out List<(string Winner, string Incoming)> resValidator);
        var spilledRows = Run(budgetBytes: 3200, dirBytes: 1800, out bool spillSpilled, out List<bool> spillFlags, out List<(string Winner, string Incoming)> spillValidator);

        Assert.False(resSpilled);
        Assert.True(spillSpilled);

        // Exact winner casing, payload, AND caller OrderToken equivalence between resident and spilled paths!
        Assert.Equal(residentRows, spilledRows);
        Assert.Equal(30, spilledRows.Count);
        for (int i = 0; i < 30; i++)
        {
            Assert.Equal($"Key_{i:D2}_First", spilledRows[i].Key);
            Assert.Equal(i * 10 + 1, spilledRows[i].Payload);
            Assert.Equal(10000 - i, spilledRows[i].OrderToken);
        }

        // Frozen resident probing catches duplicates of resident keys (0..11) immediately during TryInsert with inserted == false.
        for (int i = 0; i < 12; i++)
        {
            Assert.True(resFlags[i]);
            Assert.True(spillFlags[i]);
            Assert.False(resFlags[30 + i]);
            Assert.False(spillFlags[30 + i]);
        }

        // Every duplicateValidator invocation passes (first-inserted winner, later duplicate) in the exact same orientation!
        Assert.Equal(30, resValidator.Count);
        Assert.Equal(30, spillValidator.Count);
        Assert.All(spillValidator, static pair =>
        {
            Assert.Contains("_First", pair.Winner, StringComparison.Ordinal);
            Assert.Contains("_FIRST", pair.Incoming, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void Bundle3_SpillableAggregateStore_And_ExternalMergeSort_BudgetMergeFrameBuffers_AndReleaseChunksInDrain()
    {
        var comparer = new SqlKeyComparer(GeneralCollation);

        // 1. SpillableAggregateStore.TryDrainInKeyOrder releases chunk files in finally BEFORE store disposal.
        using (var store = new MemorySqlTempStore())
        {
            var budget = new SqlExecutionBudget(ordinaryLimitBytes: 64 * 1024, cleanupReserveBytes: 4096);
            // Tiny ChunkThresholdBytes forces chunk files when encoding the aggregate state's retained Memo value.
            var opts = new SqlExecutionOptions { Budget = budget, TempStore = store, ChunkThresholdBytes = 32, MaxDirectoryEntries = 4, MaxMergeFanIn = 2 };

            using var aggStore = new SpillableAggregateStore(comparer, keyCount: 1, aggregateCount: 1, budget, store, opts);
            using OwnedVariant k1 = OwnedVariant.FromInt32(1);
            Assert.True(aggStore.TryGetOrCreateGroup([*k1.Pointer], out AggregateGroupState? grp, out _, out SqlFailure? gf), gf?.ToString());
            using OwnedVariant bigText = OwnedVariant.FromText(new string('Z', 120));
            var acc = new SqlAggregateAccumulator { Count = 1, Seen = true, Value = SelectValues.Copy(*bigText.Pointer) };
            Assert.True(aggStore.TryCommitCellStep(grp!, 0, acc, out SqlFailure? cf), cf?.ToString());
            Assert.True(aggStore.EvictAllResident(out SqlFailure? ef), ef?.ToString());

            // At least one chunk file plus the run file was created during eviction and remains live before drain.
            Assert.True(store.CreatedCount >= 2);
            Assert.True(store.CreatedCount > store.DeletedCount);

            string? drainedText = null;
            Assert.True(aggStore.TryDrainInKeyOrder(
                state =>
                {
                    drainedText = Bstrs.Chars(state.Accumulators[0].Value.Pointer).ToString();
                    return null;
                },
                out SqlFailure? df), df?.ToString());
            Assert.Equal(new string('Z', 120), drainedText);

            // Crucially: BEFORE aggStore.Dispose() is called, TryDrainInKeyOrder's finally already released all run + chunk files!
            Assert.Equal(store.CreatedCount, store.DeletedCount);
        }

        // 2. ExternalMergeSort.RunCursor accounts for _frameBuffer growth via SqlExecutionBudget (T-PLAT-44).
        using (var store = new MemorySqlTempStore())
        {
            // Budget large enough to spill a ~4 KB record into Run 0, then follow with a small record that flushes
            // Run 1 while keeping _resident tiny (~1 KB). Blocking remaining ordinary budget before TryFinish leaves
            // enough for ComputeMergeFanIn and base RunCursor buffer, but NOT enough for Run 0's ~4 KB frame growth!
            var budget = new SqlExecutionBudget(ordinaryLimitBytes: 6000, cleanupReserveBytes: 4096);
            var opts = new SqlExecutionOptions { Budget = budget, TempStore = store, ChunkThresholdBytes = 64 * 1024 };
            using var sorter = new ExternalMergeSort(comparer, keyCount: 1, payloadCount: 1, budget, store, opts);

            using (OwnedVariant k0 = OwnedVariant.FromInt32(2))
            using (OwnedVariant p0 = OwnedVariant.FromText(new string('A', 2048))) // ~4096 UTF-16 bytes
            {
                Assert.True(sorter.TryAdd([*k0.Pointer], [*p0.Pointer], 0, 0, out SqlFailure? af0), af0?.ToString());
            }
            using (OwnedVariant k1 = OwnedVariant.FromInt32(1))
            using (OwnedVariant p1 = OwnedVariant.FromText(new string('B', 2048))) // triggers Run 0 spill
            {
                Assert.True(sorter.TryAdd([*k1.Pointer], [*p1.Pointer], 1, 1, out SqlFailure? af1), af1?.ToString());
            }
            using (OwnedVariant k2 = OwnedVariant.FromInt32(3))
            using (OwnedVariant p2 = OwnedVariant.FromText(new string('C', 600))) // ~1200 bytes -> flushes Run 1, leaves _resident small
            {
                Assert.True(sorter.TryAdd([*k2.Pointer], [*p2.Pointer], 2, 2, out SqlFailure? af2), af2?.ToString());
            }
            Assert.True(sorter.SpilledRunCount >= 1);

            // Occupy remaining ordinary budget leaving ~400 bytes (+ ~1300 released when _resident flushes = ~1700 total),
            // enough for ComputeMergeFanIn and initial RunCursor header buffer, NOT enough for the > 4 KB frame!
            long blockBytes = Math.Max(0, budget.OrdinaryRemainingBytes - 400);
            Assert.True(budget.TryReserve(BudgetAccount.OperatorState, blockBytes, out BudgetLease blocker));
            try
            {
                Assert.False(sorter.TryFinish(out _, out SqlFailure? finishFail));
                Assert.NotNull(finishFail);
                Assert.Equal(SqlFailureKind.ResourceLimit, finishFail!.Kind);
                Assert.Equal(3035, finishFail.Number);
                Assert.Equal("Resource.SortMergeFrameBudget", finishFail.FailureCode);
            }
            finally
            {
                budget.Release(ref blocker);
            }
        }

        // 3. SpillableAggregateStore.StateRunReader accounts for _frameBuffer growth via SqlExecutionBudget (T-PLAT-44).
        using (var store = new MemorySqlTempStore())
        {
            var budget = new SqlExecutionBudget(ordinaryLimitBytes: 12 * 1024, cleanupReserveBytes: 4096);
            var opts = new SqlExecutionOptions { Budget = budget, TempStore = store, ChunkThresholdBytes = 64 * 1024 };
            using var aggStore = new SpillableAggregateStore(comparer, keyCount: 1, aggregateCount: 1, budget, store, opts);

            using OwnedVariant k1 = OwnedVariant.FromInt32(1);
            Assert.True(aggStore.TryGetOrCreateGroup([*k1.Pointer], out AggregateGroupState? grp, out _, out SqlFailure? gf), gf?.ToString());
            using OwnedVariant bigText = OwnedVariant.FromText(new string('M', 2048)); // 4096 UTF-16 bytes inline
            var acc = new SqlAggregateAccumulator { Count = 1, Seen = true, Value = SelectValues.Copy(*bigText.Pointer) };
            Assert.True(aggStore.TryCommitCellStep(grp!, 0, acc, out SqlFailure? cf), cf?.ToString());
            Assert.True(aggStore.EvictAllResident(out SqlFailure? ef), ef?.ToString());

            // Leave only 600 bytes: enough for StateRunReader's 128-byte initial buffer, NOT enough to grow to > 4 KB frame!
            long blockBytes = Math.Max(0, budget.OrdinaryRemainingBytes - 600);
            Assert.True(budget.TryReserve(BudgetAccount.OperatorState, blockBytes, out BudgetLease blocker));
            try
            {
                Assert.False(aggStore.TryDrainInKeyOrder(_ => null, out SqlFailure? drainFail));
                Assert.NotNull(drainFail);
                Assert.Equal(SqlFailureKind.ResourceLimit, drainFail!.Kind);
                Assert.Equal(3035, drainFail.Number);
                Assert.Equal("Resource.AggregateMergeFrameBudget", drainFail.FailureCode);
            }
            finally
            {
                budget.Release(ref blocker);
            }
        }
    }

    [Fact]
    public void Bundle3_QueryDefinitionCompiler_LeadKeyword_SkipsBracketedBacktickAndQuotedSemicolonsInParameters()
    {
        Assert.Equal(QueryFamily.Update, QueryDefinitionCompiler.ClassifyFamily("PARAMETERS [p;1] Long; UPDATE T SET X = [p;1];"));
        Assert.Equal(QueryFamily.Delete, QueryDefinitionCompiler.ClassifyFamily("PARAMETERS `p;1` Long; DELETE FROM T WHERE X = `p;1`;"));
        Assert.Equal(QueryFamily.Append, QueryDefinitionCompiler.ClassifyFamily("PARAMETERS [p;1] Text(10); INSERT INTO T (X) VALUES ([p;1]);"));
        Assert.Equal(QueryFamily.Select, QueryDefinitionCompiler.ClassifyFamily("PARAMETERS [a;b] Long; SELECT [a;b] FROM T;"));
        Assert.Equal(QueryFamily.Union, QueryDefinitionCompiler.ClassifyFamily("PARAMETERS [p;1] Long; SELECT x FROM CX UNION SELECT [p;1] FROM ONE;"));
    }

    // =================================================================================================================
    // Bundle 4: r-sql-13b/params-positions calls 269..286 (ps11) SQL-layer replay
    // =================================================================================================================

    [Fact]
    public void Bundle4_ParamsPositions_Ps11_UnionArmParameter_SqlLayerMatchesRecordCalls269To286()
    {
        // evidence/r-sql-13b/params-positions (5c6047d0f4.a1 calls 269..286):
        // PARAMETERS p Long; SELECT x FROM CX UNION SELECT p FROM ONE; -> p (Type 4), column x (Type 4, Size 4), rows 1, 2.
        const string sql = "PARAMETERS p Long; SELECT x FROM CX UNION SELECT p FROM ONE;";
        Assert.Equal(QueryFamily.Union, QueryDefinitionCompiler.ClassifyFamily(sql));

        var db = new SqlFixture(Sql13bMainSha);
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        Assert.NotNull(plan);

        Assert.Single(plan!.Parameters);
        Assert.Equal("p", plan.Parameters[0].Name);
        Assert.Equal(4, plan.Parameters[0].DaoType);
        Assert.True(plan.Parameters[0].Declared);

        Assert.Single(plan.Columns);
        Assert.Equal("x", plan.Columns[0].Name);
        Assert.Equal(4, plan.Columns[0].FieldType);
        Assert.Equal(4, plan.Columns[0].Size);

        NativeVariant?[] param2 = [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 2 }];
        using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, param2, out SqlFailure? openFail);
        Assert.Null(openFail);
        Assert.NotNull(cur);

        var values = new List<int>();
        for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? readFail), readFail?.ToString());
            Assert.Equal((ushort)VarType.I4, v.Vt);
            values.Add((int)v.Int64);
        }
        Assert.Equal([1, 2], values);
    }

    private sealed class SyntheticParentSqlDatabase(
        ISqlDatabase inner,
        Dictionary<string, TableDefinition> syntheticTables) : ISqlDatabase
    {
        public TableDefinition? Table(string name) =>
            syntheticTables.TryGetValue(name, out TableDefinition? tbl) ? tbl : inner.Table(name);
        public bool IsQuery(string name) => inner.IsQuery(name);
        public string? SavedSelectSql(string name) => inner.SavedSelectSql(name);
        public RowReader? OpenRows(TableDefinition table, out string? failure) => inner.OpenRows(table, out failure);
        public IndexNavigator? OpenIndex(TableDefinition table, PhysicalIndex index, out string? failure) => inner.OpenIndex(table, index, out failure);
        public ExpressionContext Context => inner.Context;
    }

}
