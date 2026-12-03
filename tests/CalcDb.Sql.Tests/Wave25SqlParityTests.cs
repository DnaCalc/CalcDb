using System.Text;

using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 25 SQL / Catalog / DDL behavioral parity tests covering the <c>wave24-1</c> target stops
/// (items 1, 2, 3, 4, 6, 7, 8).
/// </summary>
public sealed class Wave25SqlParityTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string RCat1QueriesSha = "d53c7ee6e0f16c69107e0be625e15f985312a22f5c03c74b05cb7f6744550b01";
    private const string StrAccdbSha = "22b81465269ae9b0dd729590d416c3778eb3385aaa2721a160665537a2cbc5a7";
    private const string Sort3bLgSha = "a9f42cfc94a8907aaa00c139401d8f1a6b5e0619e284de100e3dbbfd9610e629";

    [Fact]
    public void CreateTable_wide_254_columns_uses_multipage_TableDef()
    {
        // evidence/r-q-fmt-sort/wide-accdb (#7): 254-column CREATE TABLE without ArgumentOutOfRangeException.
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        var sb = new StringBuilder("CREATE TABLE Wide (ID LONG CONSTRAINT PK_Wide PRIMARY KEY");
        for (int i = 1; i <= 253; i++)
        {
            sb.Append(", C").Append(i.ToString("D3")).Append(" LONG");
        }
        sb.Append(')');

        ActionOutcome created = ActionExecutor.Execute(sb.ToString(), db);
        Assert.True(created.Succeeded, created.Failure?.ToString());

        TableDefinition? wide = db.Table("Wide");
        Assert.NotNull(wide);
        Assert.Equal(254, wide!.Columns.Count);
        ActionOutcome ins = ActionExecutor.Execute("INSERT INTO Wide (ID, C253) VALUES (1, 42)", db);
        Assert.True(ins.Succeeded, ins.Failure?.ToString());
        List<CapturedValue[]> rows = db.ReadSelect("SELECT ID, C253 FROM Wide");
        Assert.Single(rows);
        Assert.Equal("42", rows[0][1].Integer);
    }

    [Fact]
    public void Nested_saved_query_expands_recursively_and_propagates_missing_source_3078()
    {
        // evidence/r-cat-1/nested-querydef (#8): QNested -> QBase returns [10, 20, Null, 40].
        using (var db = new WritableSqlFixture(RCat1QueriesSha))
        {
            List<CapturedValue[]> rows = db.ReadSelect("SELECT B FROM QNested");
            Assert.Equal(4, rows.Count);
            Assert.Equal("10", rows[0][0].Integer);
            Assert.Equal("20", rows[1][0].Integer);
            Assert.Equal((int)VarType.Null, rows[2][0].Vt);
            Assert.Equal("40", rows[3][0].Integer);
        }

        // evidence/r-cat-1b/rename-query-dependent-query (#6): missing source referenced by a saved query surfaces 3078.
        using (var db = new WritableSqlFixture(EmptyAccdbSha))
        {
            ActionOutcome c = ActionExecutor.Execute("CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V LONG)", db);
            Assert.True(c.Succeeded);
            var viewDb = new OverlayViewDatabase(db, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["QDep"] = "SELECT ID, V FROM MissingBase",
            });
            Assert.Null(BoundSelect.Prepare("SELECT ID FROM QDep", viewDb, out SqlFailure? fail));
            Assert.NotNull(fail);
            Assert.False(fail!.IsNotModelled, fail.ToString());
            Assert.Equal(3078, fail.Number);
        }
    }

    [Fact]
    public void AlterTable_AddColumn_on_table_in_use_returns_3211()
    {
        // evidence/r-fix-wire-ado/str-schema-change-isolated (#8): locked-table 3211 precedes unmodelled ALTER checks.
        using var db = new WritableSqlFixture(StrAccdbSha);
        var locked = new TableInUseSchemaDatabase(db, "S");
        BoundDdl? ddl = DdlBinder.Prepare("ALTER TABLE S ADD COLUMN X TEXT(10)", locked, out SqlFailure? fail);
        Assert.Null(ddl);
        Assert.NotNull(fail);
        Assert.False(fail!.IsNotModelled, fail.ToString());
        Assert.Equal(3211, fail.Number);
    }

    [Fact]
    public void Currency_overflow_in_insert_fails_3464()
    {
        // evidence/r-q-fmt-sort/money-ties-accdb (#74): inserting literal > Currency max into CURRENCY with dbFailOnError fails 3464.
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE MT (ID LONG CONSTRAINT PK_MT PRIMARY KEY, Fc CURRENCY)", db).Succeeded);
        ActionOutcome ovf = ActionExecutor.Execute("INSERT INTO MT (ID, Fc) VALUES (1, 922337203685477.5808)", db, options: 128);
        Assert.False(ovf.Succeeded);
        Assert.NotNull(ovf.Failure);
        Assert.False(ovf.Failure!.IsNotModelled, ovf.Failure.ToString());
        Assert.Equal(3464, ovf.Failure.Number);
    }

    [Fact]
    public void NegZero_double_index_range_equality_and_inequality()
    {
        // evidence/r-q-fmt-sort/neg-zero-accdb (#77, #78, #81, qualified.md:941):
        // when -0.0 is written via DAO/ISAM into an indexed DOUBLE column (SQL literals normalize -0.0 -> +0.0),
        // index key order places -0.0 before +0.0 so D = 0 returns only +0.0 ('2') and D < 0 returns -0.0 and -1.5 ('1', '3').
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE NZ (ID LONG CONSTRAINT PK_NZ PRIMARY KEY, D DOUBLE)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_D ON NZ (D)", db).Succeeded);

        TableDefinition nz = db.Table("NZ")!;
        TableEditContext ctx = db.EditContext("NZ", out string? ctxErr)!;
        Assert.Null(ctxErr);
        using (TableCursor cursor = db.OpenCursor(nz, out string? curErr)!)
        {
            Assert.Null(curErr);
            using var frame = new EditFrame(ctx, cursor, db.Workspace);
            Assert.True(frame.AddNew().Succeeded);
            Assert.True(frame.Assign(nz.Columns.Single(c => c.Name == "ID"), new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }).Succeeded);
            Assert.True(frame.Assign(nz.Columns.Single(c => c.Name == "D"), new NativeVariant { Vt = (ushort)VarType.R8, Double = -0.0 }).Succeeded);
            Assert.True(frame.Update().Succeeded);
        }
        Assert.True(ActionExecutor.Execute("INSERT INTO NZ (ID, D) VALUES (2, 0.0)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO NZ (ID, D) VALUES (3, -1.5)", db).Succeeded);

        List<CapturedValue[]> eqZero = db.ReadSelect("SELECT ID FROM NZ WHERE D = 0 ORDER BY ID");
        Assert.Equal(["2"], eqZero.Select(r => r[0].Integer!).ToArray());

        List<CapturedValue[]> ltZero = db.ReadSelect("SELECT ID FROM NZ WHERE D < 0 ORDER BY ID");
        Assert.Equal(["1", "3"], ltZero.Select(r => r[0].Integer!).ToArray());

        List<CapturedValue[]> leZero = db.ReadSelect("SELECT ID FROM NZ WHERE D <= 0 ORDER BY ID");
        Assert.Equal(["1", "2", "3"], leZero.Select(r => r[0].Integer!).ToArray());
    }

    [Fact]
    public void Feff_text_where_reads_raw_stored_text_while_projection_round_trips()
    {
        // evidence/r-q2-wire/feff-compare-copy (#22): stored '\uFEFFab' has raw length 3 in WHERE Len(T) = 2 (matches rows 3 and 4 only),
        // while SELECT Len(T) round-trips uncompressed Text through QueryTextRoundTrip (returns length 2 for row 2).
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE W (ID LONG CONSTRAINT PK_W PRIMARY KEY, T TEXT(255))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO W (ID, T) VALUES (1, ChrW(65279))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO W (ID, T) VALUES (2, ChrW(65279) & 'ab')", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO W (ID, T) VALUES (3, ChrW(65279) & ChrW(8364))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO W (ID, T) VALUES (4, 'ab')", db).Succeeded);

        List<CapturedValue[]> len2 = db.ReadSelect("SELECT ID FROM W WHERE Len(T) = 2 ORDER BY ID");
        Assert.Equal(["3", "4"], len2.Select(r => r[0].Integer!).ToArray());

        List<CapturedValue[]> proj = db.ReadSelect("SELECT ID, Len(T) FROM W WHERE ID = 2 ORDER BY ID");
        Assert.Single(proj);
        Assert.Equal(["2", "2"], [proj[0][0].Integer!, proj[0][1].Integer!]);
    }

    [Fact]
    public unsafe void Hex_bytes_insert_into_binary_and_longbinary_columns()
    {
        // evidence/r-fix-wire-ado/create-sql-extra (#20..#48): 0x... hex byte literal inserts into BINARY(4) and LONGBINARY.
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE B (ID LONG CONSTRAINT PK_B PRIMARY KEY, F4 BINARY(4), FL LONGBINARY)", db).Succeeded);
        ActionOutcome ins = ActionExecutor.Execute("INSERT INTO B (ID, F4, FL) VALUES (1, 0x01020304, 0xAABBCCDD)", db);
        Assert.True(ins.Succeeded, ins.Failure?.ToString());

        using BoundSelect plan = BoundSelect.Prepare("SELECT ID, F4, FL FROM B", db, out SqlFailure? bindFail)!;
        Assert.Null(bindFail);
        using SelectCursor cursor = SelectCursor.Open(plan, db, ResultKind.Snapshot, null, out SqlFailure? openFail)!;
        Assert.Null(openFail);
        Assert.Equal(MoveOutcome.Moved, cursor.MoveFirst());
        Assert.True(cursor.Read(1, out NativeVariant f4, out _));
        Assert.True(cursor.Read(2, out NativeVariant fl, out _));
        Assert.Equal([0x01, 0x02, 0x03, 0x04], new ReadOnlySpan<byte>(SafeArrays.ElementPointer(f4.Pointer, 0), 4).ToArray());
        Assert.Equal([0xAA, 0xBB, 0xCC, 0xDD], new ReadOnlySpan<byte>(SafeArrays.ElementPointer(fl.Pointer, 0), 4).ToArray());
    }

    [Fact]
    public void Ddl_guid_syntax_and_crosstab_refusal()
    {
        // evidence/r-q2-fmt-sort/ado-ddl-guid-accdb: UNIQUEIDENTIFIER CREATE TABLE succeeds; DEFAULT GenGUID() and ALTER ADD GUID
        // bind cleanly without 3292 parse errors.
        using (var db = new WritableSqlFixture(EmptyAccdbSha))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE G (ID LONG CONSTRAINT PK_G PRIMARY KEY, U UNIQUEIDENTIFIER)", db, source: ActionErrorSource.Ado).Succeeded);
            ActionOutcome daoUniqueIdFail = ActionExecutor.Execute("CREATE TABLE AG2 (ID LONG CONSTRAINT PK_AG2 PRIMARY KEY, G UNIQUEIDENTIFIER DEFAULT GenGUID())", db);
            Assert.False(daoUniqueIdFail.Succeeded);
            Assert.Equal(3292, daoUniqueIdFail.Failure?.Number);
            ActionOutcome daoGuidDefaultFail = ActionExecutor.Execute("CREATE TABLE AG3 (ID LONG CONSTRAINT PK_AG3 PRIMARY KEY, G GUID DEFAULT GenGUID())", db);
            Assert.False(daoGuidDefaultFail.Succeeded);
            Assert.Equal(3290, daoGuidDefaultFail.Failure?.Number);
            TableDefinition? g = db.Table("G");
            Assert.NotNull(g);
            Assert.Equal(NativeTypes.Guid, g!.Columns.Single(c => c.Name == "U").TypeCode);

            BoundDdl defGuid = DdlBinder.Prepare("CREATE TABLE GD (ID LONG CONSTRAINT PK_GD PRIMARY KEY, U UNIQUEIDENTIFIER DEFAULT GenGUID())", db, out SqlFailure? f1, SchemaRoute.Ado)!;
            Assert.Null(f1);
            Assert.NotNull(defGuid);
            ActionOutcome execDefGuid = ActionExecutor.Execute("CREATE TABLE GD (ID LONG CONSTRAINT PK_GD PRIMARY KEY, U UNIQUEIDENTIFIER DEFAULT GenGUID())", db, source: ActionErrorSource.Ado);
            Assert.True(execDefGuid.Succeeded, execDefGuid.Failure?.ToString());

            BoundDdl addGuid = DdlBinder.Prepare("ALTER TABLE G ADD COLUMN U2 GUID", db, out SqlFailure? f2)!;
            Assert.Null(f2);
            Assert.NotNull(addGuid);
            ActionOutcome execAddGuid = ActionExecutor.Execute("ALTER TABLE G ADD COLUMN U2 GUID", db);
            Assert.False(execAddGuid.Succeeded);
            Assert.True(execAddGuid.Failure!.IsNotModelled);
        }

        // evidence/r-cat-1b/qd-create-invalid-sql (#34): WHERE '(ID > 1;' fails 3075 with exact excerpt.
        // evidence/r-sql-13b/pivot-parameter-positions (#142): crosstab with unknown column K fails 3070.
        using (var db = new WritableSqlFixture(EmptyAccdbSha))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY)", db).Succeeded);
            Assert.Null(BoundSelect.Prepare("SELECT ID FROM T WHERE (ID > 1;", db, out SqlFailure? synFail));
            Assert.NotNull(synFail);
            Assert.Equal(3075, synFail!.Number);
            Assert.Contains("(ID > 1;", synFail.Message, StringComparison.Ordinal);

            Assert.Null(BoundSelect.Prepare("TRANSFORM Count(ID) SELECT ID FROM T GROUP BY ID PIVOT K", db, out SqlFailure? crossFail));
            Assert.NotNull(crossFail);
            Assert.Equal(3070, crossFail!.Number);

            Assert.True(ActionExecutor.Execute("CREATE TABLE T2 (ID LONG CONSTRAINT PK_T2 PRIMARY KEY, K TEXT(10))", db).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO T2 (ID, K) VALUES (1, 'a')", db).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO T2 (ID, K) VALUES (2, 'b')", db).Succeeded);
            using BoundSelect? crossPlan = BoundSelect.Prepare("TRANSFORM Count(ID) SELECT ID FROM T2 GROUP BY ID PIVOT K", db, out SqlFailure? okFail);
            Assert.Null(okFail);
            Assert.NotNull(crossPlan);
            using SelectCursor? crossCursor = SelectCursor.Open(crossPlan!, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.NotNull(crossCursor);
            Assert.Equal(["ID", "a", "b"], crossCursor!.Columns.Select(c => c.Name).ToArray());
        }
    }

    [Theory]
    [InlineData("SELECT ID FROM T WHERE K LIKE 'a%' ORDER BY K, ID", new[] { 1, 2, 34, 32, 36, 35, 14, 15, 16 })]
    [InlineData("SELECT ID FROM T WHERE K LIKE 'a*' ORDER BY K, ID", new int[0])]
    [InlineData("SELECT ID FROM T WHERE K LIKE 'a_' ORDER BY K, ID", new[] { 32, 36, 14 })]
    [InlineData("SELECT ID FROM T WHERE K LIKE '[a-c]%' ORDER BY K, ID", new[] { 1, 2, 34, 32, 36, 35, 14, 3, 4, 25, 26, 27 })]
    [InlineData("SELECT ID FROM T WHERE K LIKE '%e%' ORDER BY K, ID", new[] { 14, 5, 6, 10, 24 })]
    [InlineData("SELECT ID FROM T WHERE K LIKE 'a' ORDER BY K, ID", new[] { 1, 2 })]
    public void Ansi92_like_select_matches_lg_ado_like_record(string sql, int[] expectedIds)
    {
        // evidence/r-sort-3b/lg-ado-like (#20, #24, #28, #32, #36, #40): BoundSelect.Prepare(..., ansi92Like: true)
        // matches ADO ANSI-92 LIKE semantics exactly against r-sort-3b-lg.accdb.
        using var db = new WritableSqlFixture(Sort3bLgSha, readOnly: true);
        using BoundSelect plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail, ansi92Like: true)!;
        Assert.Null(bindFail);
        Assert.True(plan.Ansi92Like);

        using SelectCursor cursor = SelectCursor.Open(plan, db, ResultKind.ForwardOnly, null, out SqlFailure? openFail)!;
        Assert.Null(openFail);
        var actual = new List<int>();
        while (!cursor.Eof)
        {
            Assert.True(cursor.Read(0, out NativeVariant v, out SqlFailure? readFail), readFail?.ToString());
            actual.Add((int)v.Int64);
            cursor.MoveNext();
        }
        Assert.Equal(expectedIds, actual.ToArray());
    }

    [Fact]
    public void Ansi92_like_forwards_into_derived_table_and_embedded_subquery()
    {
        // Gate 4 check (SqlBinder.SubquerySource & BindEmbeddedSubqueryCore): ansi92Like: true propagates into derived tables and EXISTS subqueries.
        using var db = new WritableSqlFixture(Sort3bLgSha, readOnly: true);
        using BoundSelect derived = BoundSelect.Prepare(
            "SELECT ID FROM (SELECT ID, K FROM T WHERE K LIKE 'a_') AS D ORDER BY K, ID",
            db,
            out SqlFailure? f1,
            ansi92Like: true)!;
        Assert.Null(f1);
        using SelectCursor c1 = SelectCursor.Open(derived, db, ResultKind.Snapshot, null, out SqlFailure? o1)!;
        Assert.Null(o1);
        var dIds = new List<int>();
        for (MoveOutcome m = c1.MoveFirst(); m == MoveOutcome.Moved; m = c1.MoveNext())
        {
            Assert.True(c1.Read(0, out NativeVariant v, out _));
            dIds.Add((int)v.Int64);
        }
        Assert.Equal([32, 36, 14], dIds.ToArray());

        using BoundSelect subq = BoundSelect.Prepare(
            "SELECT ID FROM T WHERE EXISTS (SELECT 1 FROM T AS S WHERE S.ID = T.ID AND S.K LIKE 'a_') ORDER BY K, ID",
            db,
            out SqlFailure? f2,
            ansi92Like: true)!;
        Assert.Null(f2);
        using SelectCursor c2 = SelectCursor.Open(subq, db, ResultKind.Snapshot, null, out SqlFailure? o2)!;
        Assert.Null(o2);
        var sIds = new List<int>();
        for (MoveOutcome m = c2.MoveFirst(); m == MoveOutcome.Moved; m = c2.MoveNext())
        {
            Assert.True(c2.Read(0, out NativeVariant v, out _));
            sIds.Add((int)v.Int64);
        }
        Assert.Equal([32, 36, 14], sIds.ToArray());
    }

    private sealed class OverlayViewDatabase(ISqlDatabase inner, IReadOnlyDictionary<string, string> views) : ISqlDatabase
    {
        public ExpressionContext Context => inner.Context;
        public TableDefinition? Table(string name) => inner.Table(name);
        public bool IsQuery(string name) => views.ContainsKey(name) || inner.IsQuery(name);
        public string? SavedSelectSql(string name) => views.TryGetValue(name, out string? sql) ? sql : inner.SavedSelectSql(name);
        public RowReader? OpenRows(TableDefinition table, out string? failure) => inner.OpenRows(table, out failure);
        public IndexNavigator? OpenIndex(TableDefinition table, PhysicalIndex index, out string? failure) => inner.OpenIndex(table, index, out failure);
    }

    private sealed class TableInUseSchemaDatabase(WritableSqlFixture inner, string lockedTable) : ISqlSchemaDatabase
    {
        public ExpressionContext Context => inner.Context;
        public bool ReadOnly => inner.ReadOnly;
        public TransactionCoordinator Workspace => inner.Workspace;
        public ulong PageCount => inner.PageCount;
        public TableDefinition? Table(string name) => inner.Table(name);
        public bool IsQuery(string name) => inner.IsQuery(name);
        public string? SavedSelectSql(string name) => inner.SavedSelectSql(name);
        public RowReader? OpenRows(TableDefinition table, out string? failure) => inner.OpenRows(table, out failure);
        public IndexNavigator? OpenIndex(TableDefinition table, PhysicalIndex index, out string? failure) => inner.OpenIndex(table, index, out failure);
        public TableEditContext? EditContext(string tableName, out string? failure) => inner.EditContext(tableName, out failure);
        public TableCursor? OpenCursor(TableDefinition table, out string? failure) => inner.OpenCursor(table, out failure);
        public SchemaWriter? OpenSchemaWriter(out string? failure) => inner.OpenSchemaWriter(out failure);
        public void OnSchemaPublished(ulong extentPages) => inner.OnSchemaPublished(extentPages);
        public ulong NowDateBits() => inner.NowDateBits();
        public bool IsLinkedTable(string name) => inner.IsLinkedTable(name);
        public bool IsTableInRelationship(string tableName) => inner.IsTableInRelationship(tableName);
        public bool IsColumnInRelationship(string tableName, string columnName) => inner.IsColumnInRelationship(tableName, columnName);
        public bool IsIndexInRelationship(string tableName, string indexName) => inner.IsIndexInRelationship(tableName, indexName);
        public bool HasRelationshipNamed(string tableName, string constraintName) => inner.HasRelationshipNamed(tableName, constraintName);
        public bool IsTableInUse(string tableName) => string.Equals(tableName, lockedTable, StringComparison.OrdinalIgnoreCase);
    }
}
