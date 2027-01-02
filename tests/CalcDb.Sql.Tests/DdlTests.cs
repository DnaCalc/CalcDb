using System.Text.Json;

using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// SQL DDL parser, binder, and executor tests (W-07/native-metadata-write stretch 2):
/// byte-exact <c>evidence/r-q11-ddl-closure</c> round-trips through <see cref="ActionExecutor.Execute"/>,
/// end-to-end DDL + DML + SELECT readback, ACE syntax/bind error numbers, <c>evidence/r-q15-ddl-open</c>
/// declaration-order / NOT NULL / 3010 rules, and named <c>NotModelled.Ddl*</c> refusals.
/// </summary>
public sealed class DdlTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string EmptyMdbSha = "99da59149c57559b5658a9a08625236a936808d2be0ead100da977bd3716bdb4";
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    [Theory]
    [InlineData("create-one-long", new[] { "T" }, new[] { "CREATE TABLE T (n LONG)" })]
    [InlineData("create-name-first", new[] { "A" }, new[] { "CREATE TABLE A (n LONG)" })]
    [InlineData("create-two-columns", new[] { "T" }, new[] { "CREATE TABLE T (n LONG, t TEXT(50))" })]
    [InlineData("create-primary-key", new[] { "T" }, new[] { "CREATE TABLE T (n LONG CONSTRAINT PK_T PRIMARY KEY)" })]
    [InlineData("create-two-tables", new[] { "T", "U" }, new[] { "CREATE TABLE T (n LONG)", "CREATE TABLE U (n LONG)" })]
    public void R_q11_ddl_closure_create_table_executes_byte_exact_through_sql_ddl(string question, string[] createdTables, string[] statements)
    {
        Kept kept = Kept.Of(question);
        byte[] fixture = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyAccdbSha);
        byte[] aceImage = kept.AceImage(fixture);
        var timestamps = new Queue<ulong>();
        foreach (string table in createdTables)
        {
            (ulong created, ulong updated) = AceDates(aceImage, table);
            timestamps.Enqueue(created);
            timestamps.Enqueue(updated);
        }

        using var db = new WritableSqlFixture(fixture);
        db.DateBitsProvider = () => timestamps.Dequeue();

        foreach (string sql in statements)
        {
            ActionOutcome outcome = ActionExecutor.Execute(sql, db);
            Assert.Null(outcome.Failure);
            Assert.True(outcome.Succeeded);
            Assert.Equal(0, outcome.RecordsAffected);
        }

        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        AssertAsAce(kept, fixture, db.Image.Snapshot());
    }

    [Fact]
    public void R_q11_ddl_closure_create_then_index_executes_byte_exact_through_sql_ddl()
    {
        Kept kept = Kept.Of("create-then-index");
        byte[] fixture = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyAccdbSha);
        (ulong created, ulong updated) = AceDates(kept.AceImage(fixture), "T");
        Assert.NotEqual(created, updated);

        var timestamps = new Queue<ulong>([created, created, updated]);
        using var db = new WritableSqlFixture(fixture);
        db.DateBitsProvider = () => timestamps.Dequeue();

        Assert.True(ActionExecutor.Execute("CREATE TABLE T (n LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_T ON T (n)", db).Succeeded);
        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        AssertAsAce(kept, fixture, db.Image.Snapshot());
    }

    [Fact]
    public void R_q15_columns_z_a_executes_byte_exact_through_sql_ddl()
    {
        // r-q15-ddl-open/columns-z-a: the column blocks in definition order (z, then a) on page 42.
        Kept kept = Kept.Of("columns-z-a", "r-q15-ddl-open");
        byte[] fixture = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyAccdbSha);
        (ulong created, ulong updated) = AceDates(kept.AceImage(fixture), "T");

        var timestamps = new Queue<ulong>([created, updated]);
        using var db = new WritableSqlFixture(fixture);
        db.DateBitsProvider = () => timestamps.Dequeue();

        ActionOutcome outcome = ActionExecutor.Execute("CREATE TABLE T (z LONG, a LONG)", db);
        Assert.Null(outcome.Failure);
        Assert.True(outcome.Succeeded);
        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        AssertAsAce(kept, fixture, db.Image.Snapshot());
    }

    [Fact]
    public void R_q11_ddl_closure_create_then_drop_executes_byte_exact_through_sql_ddl()
    {
        Kept kept = Kept.Of("create-then-drop");
        byte[] fixture = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyAccdbSha);
        byte[] ace = kept.AceImage(fixture);

        // Locate the dropped MSysObjects row slot in page 17's free gap to recover ACE's DateCreate/DateUpdate clock readings.
        ulong created, updated;
        using (var probe = new WritableSqlFixture(fixture))
        {
            probe.DateBitsProvider = () => 1;
            Assert.True(ActionExecutor.Execute("CREATE TABLE T (n LONG)", probe).Succeeded);
            CatalogSnapshot catalog = CatalogBootstrap.Open(probe.Cache, D, probe.PageCount, out _)!;
            CatalogEntry t = catalog.Entries.Single(e => e.Name == "T");
            using PagePin page = probe.Cache.Pin(t.Root.Page).Pin!;
            SlotView slot = DataPages.CheckedSlot(page.Bytes, t.Root.Row, D, out _)!.Value;
            int DateOffset(string col) => (int)(t.Root.Page * (ulong)D.PageSize) + slot.Start + D.Row.FixedBase
                + catalog.ObjectTable.Columns.Single(c => c.Name == col).FixedOffset;
            created = BitConverter.ToUInt64(ace, DateOffset("DateCreate"));
            updated = BitConverter.ToUInt64(ace, DateOffset("DateUpdate"));
        }

        var timestamps = new Queue<ulong>([created, updated]);
        using var db = new WritableSqlFixture(fixture);
        db.DateBitsProvider = () => timestamps.Dequeue();
        Assert.True(ActionExecutor.Execute("CREATE TABLE T (n LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("DROP TABLE T", db).Succeeded);
        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        AssertAsAce(kept, fixture, db.Image.Snapshot());
    }

    [Theory]
    [InlineData("col-memo", "CREATE TABLE T (n MEMO)")]
    [InlineData("col-longtext", "CREATE TABLE T (n LONGTEXT)")]
    [InlineData("col-two-memos", "CREATE TABLE T (a MEMO, b MEMO)")]
    [InlineData("col-counter", "CREATE TABLE T (n COUNTER)")]
    [InlineData("col-autoincrement", "CREATE TABLE T (n AUTOINCREMENT)")]
    [InlineData("col-counter-seed-inc", "CREATE TABLE T (n COUNTER(10, 5))")]
    [InlineData("col-counter-100-7", "CREATE TABLE T (n COUNTER(100, 7))")]
    [InlineData("col-counter-neg-inc", "CREATE TABLE T (n COUNTER(10, -2))")]
    [InlineData("col-double", "CREATE TABLE T (n DOUBLE)")]
    [InlineData("col-byte", "CREATE TABLE T (n BYTE)")]
    [InlineData("col-short", "CREATE TABLE T (n SHORT)")]
    [InlineData("col-integer", "CREATE TABLE T (n INTEGER)")]
    [InlineData("col-single", "CREATE TABLE T (n SINGLE)")]
    [InlineData("col-currency", "CREATE TABLE T (n CURRENCY)")]
    [InlineData("col-datetime", "CREATE TABLE T (n DATETIME)")]
    [InlineData("col-yesno", "CREATE TABLE T (n YESNO)")]
    [InlineData("col-bit", "CREATE TABLE T (n BIT)")]
    [InlineData("col-yesno-long", "CREATE TABLE T (a YESNO, b LONG)")]
    [InlineData("col-guid", "CREATE TABLE T (n GUID)")]
    [InlineData("col-fixed-guid-memo", "CREATE TABLE T (a LONG, b GUID, c MEMO)")]
    [InlineData("col-longbinary", "CREATE TABLE T (n LONGBINARY)")]
    [InlineData("col-oleobject", "CREATE TABLE T (n OLEOBJECT)")]
    [InlineData("col-binary-16", "CREATE TABLE T (n BINARY(16))")]
    [InlineData("col-binary-1", "CREATE TABLE T (n BINARY(1))")]
    [InlineData("col-binary-bare", "CREATE TABLE T (n BINARY)")]
    [InlineData("col-varbinary-16", "CREATE TABLE T (n VARBINARY(16))")]
    [InlineData("col-binary-long", "CREATE TABLE T (a BINARY(16), b LONG)")]
    public void R_q21_ddl_types_create_table_executes_byte_exact_through_sql_ddl(string question, string sql)
    {
        Kept kept = Kept.Of(question, "r-q21-ddl-types");
        byte[] fixture = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyAccdbSha);
        (ulong created, ulong updated) = AceDates(kept.AceImage(fixture), "T");
        var timestamps = new Queue<ulong>([created, updated]);

        using var db = new WritableSqlFixture(fixture);
        db.DateBitsProvider = () => timestamps.Dequeue();

        ActionOutcome outcome = ActionExecutor.Execute(sql, db);
        Assert.Null(outcome.Failure);
        Assert.True(outcome.Succeeded);
        Assert.True(outcome.PreservesRecordsAffected);
        Assert.Equal(0, outcome.RecordsAffected);

        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        AssertAsAce(kept, fixture, db.Image.Snapshot());
    }

    [Theory]
    [InlineData("sql-100-5-ins1", "CREATE TABLE T (n COUNTER(100, 5), v LONG)", new[] { "INSERT INTO T (v) VALUES (1)" }, new long[] { 100 })]
    [InlineData("sql-100-5-ins2", "CREATE TABLE T (n COUNTER(100, 5), v LONG)", new[] { "INSERT INTO T (v) VALUES (1)", "INSERT INTO T (v) VALUES (2)" }, new long[] { 100, 105 })]
    [InlineData("sql-100-1-ins1", "CREATE TABLE T (n COUNTER(100, 1), v LONG)", new[] { "INSERT INTO T (v) VALUES (1)" }, new long[] { 100 })]
    [InlineData("sql-10-neg2-ins1", "CREATE TABLE T (n COUNTER(10, -2), v LONG)", new[] { "INSERT INTO T (v) VALUES (1)" }, new long[] { 10 })]
    [InlineData("sql-10-neg2-ins2", "CREATE TABLE T (n COUNTER(10, -2), v LONG)", new[] { "INSERT INTO T (v) VALUES (1)", "INSERT INTO T (v) VALUES (2)" }, new long[] { 10, 8 })]
    public void R_q23_counter_step_sql_insert_executes_byte_exact_against_kept_pages(
        string question, string createSql, string[] insertSqls, long[] expectedIssued)
    {
        Kept kept = Kept.Of(question, "r-q23-counter-step");
        byte[] fixture = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyAccdbSha);
        (ulong created, ulong updated) = AceDates(kept.AceImage(fixture), "T");
        var timestamps = new Queue<ulong>([created, updated]);

        using var db = new WritableSqlFixture(fixture);
        db.DateBitsProvider = () => timestamps.Dequeue();

        ActionOutcome create = ActionExecutor.Execute(createSql, db);
        Assert.Null(create.Failure);
        Assert.True(create.Succeeded);

        foreach (string insSql in insertSqls)
        {
            ActionOutcome ins = ActionExecutor.Execute(insSql, db);
            Assert.Null(ins.Failure);
            Assert.True(ins.Succeeded);
            Assert.Equal(1, ins.RecordsAffected);
        }

        using BoundSelect plan = BoundSelect.Prepare("SELECT n, v FROM T ORDER BY v", db, out SqlFailure? selFail)!;
        Assert.Null(selFail);
        using SelectCursor cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, [], out selFail)!;
        Assert.Null(selFail);
        var issued = new List<long>();
        while (!cur.Eof)
        {
            Assert.True(cur.Read(0, out NativeVariant v, out _));
            issued.Add((int)v.Int64);
            cur.MoveNext();
        }
        Assert.Equal(expectedIssued, issued);

        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        AssertAsAce(kept, fixture, db.Image.Snapshot());
    }

    [Fact]
    public void R_q23_counter_step_dao_addnew_executes_byte_exact_against_kept_pages()
    {
        Kept kept = Kept.Of("dao-100-5-addnew1", "r-q23-counter-step");
        byte[] fixture = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyAccdbSha);
        (ulong created, ulong updated) = AceDates(kept.AceImage(fixture), "T");
        var timestamps = new Queue<ulong>([created, updated]);

        using var db = new WritableSqlFixture(fixture);
        db.DateBitsProvider = () => timestamps.Dequeue();

        ActionOutcome create = ActionExecutor.Execute("CREATE TABLE T (n COUNTER(100, 5), v LONG)", db);
        Assert.Null(create.Failure);
        Assert.True(create.Succeeded);

        TableDefinition table = db.Table("T")!;
        TableEditContext ctx = db.EditContext("T", out string? ctxFail)!;
        Assert.Null(ctxFail);
        using TableCursor cursor = db.OpenCursor(table, out string? curFail)!;
        Assert.Null(curFail);
        using var frame = new EditFrame(ctx, cursor, db.Workspace);

        Assert.True(frame.AddNew().Succeeded);
        // DAO dynaset shows the issued value (100) immediately at AddNew before Update.
        FieldResult atAddNew = frame.Read(table.Columns[0]);
        Assert.True(atAddNew.Succeeded);
        Assert.Equal(100L, atAddNew.Value.Integer);

        Assert.True(frame.Assign(table.Columns[1], new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }).Succeeded);
        UpdateOutcome upd = frame.Update();
        Assert.True(upd.Succeeded, upd.ToString());

        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        AssertAsAce(kept, fixture, db.Image.Snapshot());
    }

    [Fact]
    public void Counter_with_custom_seed_and_increment_steps_and_refuses_open_cases_by_name()
    {
        static List<long> ReadColumnA(WritableSqlFixture db, string table)
        {
            using BoundSelect plan = BoundSelect.Prepare($"SELECT A FROM {table} ORDER BY B", db, out SqlFailure? sf)!;
            Assert.Null(sf);
            using SelectCursor cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, [], out sf)!;
            Assert.Null(sf);
            var values = new List<long>();
            while (!cur.Eof)
            {
                Assert.True(cur.Read(0, out NativeVariant v, out _));
                values.Add((int)v.Int64);
                cur.MoveNext();
            }
            return values;
        }

        using var db = new WritableSqlFixture(EmptyAccdbSha);

        // r-q23-counter-step/sql-100-5-ins1, sql-100-5-ins2; r-def-expr-sql/ddl-counter-seed-increment Cs1;
        // r-q86-ready-gate/ddl-counter-seed-inc-and-overflow-accdb CInc:
        // COUNTER(100, 5) issues 100, 105; explicit 50 reseeds to 50 and next implicit issues 55.
        Assert.True(ActionExecutor.Execute("CREATE TABLE Cs1 (A COUNTER(100, 5), B LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Cs1 (B) VALUES (1)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Cs1 (B) VALUES (2)", db).Succeeded);
        ActionOutcome explicitInc5 = ActionExecutor.Execute("INSERT INTO Cs1 (A, B) VALUES (50, 3)", db, options: 128);
        Assert.True(explicitInc5.Succeeded, explicitInc5.Failure?.ToString());
        Assert.True(ActionExecutor.Execute("INSERT INTO Cs1 (B) VALUES (4)", db, options: 128).Succeeded);
        Assert.Equal([100L, 105L, 50L, 55L], ReadColumnA(db, "Cs1"));

        // r-q23-counter-step/sql-10-neg2-ins1, sql-10-neg2-ins2; r-def-expr-sql/ddl-counter-seed-increment Cs5;
        // r-q86-ready-gate/ddl-counter-seed-inc-and-overflow-accdb CNeg: negative increment steps down through 0 into negative,
        // and explicit 50 reseeds to 50 so next implicit issues 48.
        Assert.True(ActionExecutor.Execute("CREATE TABLE CsNeg (A COUNTER(10, -2), B LONG)", db).Succeeded);
        for (int b = 1; b <= 7; b++)
        {
            Assert.True(ActionExecutor.Execute($"INSERT INTO CsNeg (B) VALUES ({b})", db).Succeeded);
        }
        ActionOutcome explicitNeg = ActionExecutor.Execute("INSERT INTO CsNeg (A, B) VALUES (50, 8)", db, options: 128);
        Assert.True(explicitNeg.Succeeded, explicitNeg.Failure?.ToString());
        Assert.True(ActionExecutor.Execute("INSERT INTO CsNeg (B) VALUES (9)", db, options: 128).Succeeded);
        Assert.Equal([10L, 8L, 6L, 4L, 2L, 0L, -2L, 50L, 48L], ReadColumnA(db, "CsNeg"));

        // Negative initial TDEF 0x14 with unit increment (Cs3 COUNTER(0, 1) -> -1, 1) and positive increment (Cs6 COUNTER(-5, 2) -> -7, 2).
        Assert.True(ActionExecutor.Execute("CREATE TABLE Cs3 (A COUNTER(0, 1), B LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Cs3 (B) VALUES (1)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Cs3 (B) VALUES (2)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Cs3 (A, B) VALUES (50, 3)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Cs3 (B) VALUES (4)", db).Succeeded);
        Assert.Equal([0L, 1L, 50L, 51L], ReadColumnA(db, "Cs3"));

        Assert.True(ActionExecutor.Execute("CREATE TABLE Cs6 (A COUNTER(-5, 2), B LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Cs6 (B) VALUES (1)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Cs6 (B) VALUES (2)", db).Succeeded);
        Assert.Equal([-5L, -3L], ReadColumnA(db, "Cs6"));

        // Positive Int32 overflow under unit increment wraps unchecked in two's complement
        // (evidence/r-q86-ready-gate/ddl-counter-seed-inc-and-overflow-accdb COvf p4, r-def-expr-sql/ddl-counter-seed-increment Cs7);
        // negative underflow below int.MinValue remains refused by name.
        Assert.True(ActionExecutor.Execute("CREATE TABLE Cs7 (A COUNTER(2147483647, 1), B LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Cs7 (B) VALUES (1)", db, options: 128).Succeeded);
        ActionOutcome ovfInsert = ActionExecutor.Execute("INSERT INTO Cs7 (B) VALUES (2)", db, options: 128);
        Assert.True(ovfInsert.Succeeded, ovfInsert.Failure?.ToString());
        Assert.Equal([2147483647L, -2147483648L], ReadColumnA(db, "Cs7"));

        Assert.True(ActionExecutor.Execute("CREATE TABLE CsMin (A COUNTER(-2147483647, -2), B LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO CsMin (B) VALUES (1)", db).Succeeded);
        ActionOutcome unfInsert = ActionExecutor.Execute("INSERT INTO CsMin (B) VALUES (2)", db);
        Assert.False(unfInsert.Succeeded);
        Assert.Equal("NotModelled.Edit.AutoNumberOverflow", unfInsert.Failure?.NotModelled);
        Assert.Equal([-2147483647L], ReadColumnA(db, "CsMin"));

        // Seed - increment int32 overflow at CREATE TABLE refuses by name.
        AssertNotModelled(db, "CREATE TABLE CsOvf (A COUNTER(-2147483648, 1))", "NotModelled.DdlCounterOverflow");
    }

    [Fact]
    public void Counter_with_unit_increment_accepts_custom_seed_and_records_affected_persists_across_ddl()
    {
        // r-def-expr-sql/ddl-counter-seed-increment (Cs2 AUTOINCREMENT(10, 1); #88-89, #168-169, #328-360)
        // and r-sql-2-3/act-ddl-columns-indexes (#16-17, #31-32, #41-72, #81-82, #91-92):
        // successful DDL leaves RecordsAffected at the last successful DML count; failures read 0 without clearing it.
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        RecordsAffectedState affected = default;

        ActionOutcome create = ActionExecutor.Execute("CREATE TABLE Cs2 (A AUTOINCREMENT(10, 1), B LONG)", db);
        Assert.True(create.Succeeded);
        affected.Apply(create);
        Assert.Equal(0, affected.Current);

        ActionOutcome ins1 = ActionExecutor.Execute("INSERT INTO Cs2 (B) VALUES (1)", db);
        Assert.True(ins1.Succeeded);
        affected.Apply(ins1);
        Assert.Equal(1, affected.Current);

        ActionOutcome ins2 = ActionExecutor.Execute("INSERT INTO Cs2 (B) VALUES (2)", db);
        Assert.True(ins2.Succeeded);
        affected.Apply(ins2);
        Assert.Equal(1, affected.Current);

        ActionOutcome upd = ActionExecutor.Execute("UPDATE Cs2 SET B = B + 10", db);
        Assert.True(upd.Succeeded);
        affected.Apply(upd);
        Assert.Equal(2, affected.Current);

        // Successful DDL after DML reads the last DML count (2).
        ActionOutcome createOther = ActionExecutor.Execute("CREATE TABLE Other (K LONG)", db);
        Assert.True(createOther.Succeeded);
        affected.Apply(createOther);
        Assert.Equal(2, affected.Current);

        // Failed Execute reads 0 (SQL-ACT-FAIL) without clearing the remembered last DML count (2).
        ActionOutcome failed = ActionExecutor.Execute("CREATE TABLE Cs4 (A COUNTER(1, 0), B LONG)", db);
        Assert.False(failed.Succeeded);
        Assert.Equal(3001, failed.Failure?.Number);
        affected.Apply(failed);
        Assert.Equal(0, affected.Current);

        // Subsequent successful DDL restores the remembered last DML count (2).
        ActionOutcome createIdx = ActionExecutor.Execute("CREATE INDEX IX_Other ON Other (K)", db);
        Assert.True(createIdx.Succeeded);
        affected.Apply(createIdx);
        Assert.Equal(2, affected.Current);

        // Verify COUNTER(10, 1) generated 10, 11.
        using BoundSelect plan = BoundSelect.Prepare("SELECT A, B FROM Cs2 ORDER BY A", db, out SqlFailure? selFail)!;
        Assert.Null(selFail);
        using SelectCursor cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, [], out selFail)!;
        Assert.Null(selFail);
        var ids = new List<long>();
        while (!cur.Eof)
        {
            Assert.True(cur.Read(0, out NativeVariant v, out _));
            ids.Add(v.Int64);
            cur.MoveNext();
        }
        Assert.Equal([10L, 11L], ids);
    }

    [Fact]
    public void R_q21_ddl_types_col_decimal_dao_fails_3292_with_zero_bytes_changed()
    {
        Kept kept = Kept.Of("col-decimal-dao", "r-q21-ddl-types");
        byte[] fixture = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyAccdbSha);

        using var db = new WritableSqlFixture(fixture);
        AssertAceError(db, "CREATE TABLE T (n DECIMAL(18, 4))", 3292);
        AssertAsAce(kept, fixture, db.Image.Snapshot());
    }

    [Theory]
    [InlineData("ix-unique", "CREATE TABLE T (n LONG)", "CREATE UNIQUE INDEX IX_T ON T (n)")]
    [InlineData("ix-with-primary", "CREATE TABLE T (n LONG)", "CREATE INDEX IX_T ON T (n) WITH PRIMARY")]
    [InlineData("ix-unique-with-primary", "CREATE TABLE T (n LONG)", "CREATE UNIQUE INDEX IX_T ON T (n) WITH PRIMARY")]
    [InlineData("ix-disallow-null", "CREATE TABLE T (n LONG)", "CREATE INDEX IX_T ON T (n) WITH DISALLOW NULL")]
    [InlineData("ix-ignore-null", "CREATE TABLE T (n LONG)", "CREATE INDEX IX_T ON T (n) WITH IGNORE NULL")]
    [InlineData("ix-unique-disallow-null", "CREATE TABLE T (n LONG)", "CREATE UNIQUE INDEX IX_T ON T (n) WITH DISALLOW NULL")]
    [InlineData("ix-unique-ignore-null", "CREATE TABLE T (n LONG)", "CREATE UNIQUE INDEX IX_T ON T (n) WITH IGNORE NULL")]
    [InlineData("ix-desc", "CREATE TABLE T (n LONG)", "CREATE INDEX IX_T ON T (n DESC)")]
    [InlineData("ix-text", "CREATE TABLE T (t TEXT(50))", "CREATE INDEX IX_T ON T (t)")]
    [InlineData("ix-two-col", "CREATE TABLE T (a LONG, b LONG)", "CREATE INDEX IX_T ON T (a, b)")]
    [InlineData("ix-two-col-mixed-desc", "CREATE TABLE T (a LONG, b TEXT(50))", "CREATE INDEX IX_T ON T (a, b DESC)")]
    [InlineData("ix-on-table-with-memo", "CREATE TABLE T (a MEMO, b LONG)", "CREATE INDEX IX_T ON T (b)")]
    public void R_q21_ddl_types_create_index_executes_byte_exact_through_sql_ddl(string question, string createTableSql, string createIndexSql)
    {
        Kept kept = Kept.Of(question, "r-q21-ddl-types");
        byte[] fixture = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyAccdbSha);
        (ulong created, ulong updated) = AceDates(kept.AceImage(fixture), "T");
        var timestamps = new Queue<ulong>([created, created, updated]);

        using var db = new WritableSqlFixture(fixture);
        db.DateBitsProvider = () => timestamps.Dequeue();

        ActionOutcome t = ActionExecutor.Execute(createTableSql, db);
        Assert.Null(t.Failure);
        Assert.True(t.Succeeded);

        ActionOutcome ix = ActionExecutor.Execute(createIndexSql, db);
        Assert.Null(ix.Failure);
        Assert.True(ix.Succeeded);
        Assert.Equal(0, ix.RecordsAffected);

        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        AssertAsAce(kept, fixture, db.Image.Snapshot());
    }

    [Fact]
    public void Create_table_then_insert_and_select_readback_works_end_to_end()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);

        ActionOutcome created = ActionExecutor.Execute(
            "CREATE TABLE Items (id LONG CONSTRAINT PK_Items PRIMARY KEY, title TEXT(20))", db);
        Assert.Null(created.Failure);
        Assert.Equal(0, created.RecordsAffected);

        ActionOutcome ins1 = ActionExecutor.Execute("INSERT INTO Items (id, title) VALUES (20, 'second')", db);
        Assert.Null(ins1.Failure);
        Assert.Equal(1, ins1.RecordsAffected);

        ActionOutcome ins2 = ActionExecutor.Execute("INSERT INTO Items (id, title) VALUES (10, 'first')", db);
        Assert.Null(ins2.Failure);
        Assert.Equal(1, ins2.RecordsAffected);

        // Dynaset on a table with PK reads in PK order (10, 20); snapshot reads in storage order (20, 10).
        using BoundSelect? plan = BoundSelect.Prepare("SELECT id, title FROM Items", db, out SqlFailure? bf);
        Assert.Null(bf);

        using (SelectCursor? dyn = SelectCursor.Open(plan!, db, ResultKind.Dynaset, [], out SqlFailure? of))
        {
            Assert.Null(of);
            var ids = new List<long>();
            while (!dyn!.Eof)
            {
                Assert.True(dyn.Read(0, out NativeVariant v, out _));
                ids.Add(v.Int64);
                dyn.MoveNext();
            }
            Assert.Equal([10L, 20L], ids);
        }

        using (SelectCursor? snap = SelectCursor.Open(plan!, db, ResultKind.Snapshot, [], out SqlFailure? of))
        {
            Assert.Null(of);
            var ids = new List<long>();
            while (!snap!.Eof)
            {
                Assert.True(snap.Read(0, out NativeVariant v, out _));
                ids.Add(v.Int64);
                snap.MoveNext();
            }
            Assert.Equal([20L, 10L], ids);
        }

        // Empty table created and dropped removes the table from catalog.
        Assert.True(ActionExecutor.Execute("CREATE TABLE Scratch (a LONG)", db).Succeeded);
        Assert.NotNull(db.Table("Scratch"));
        Assert.True(ActionExecutor.Execute("DROP TABLE Scratch", db).Succeeded);
        Assert.Null(db.Table("Scratch"));
    }

    [Theory]
    [InlineData("GRANT SELECT ON T TO Admin", 3129)]
    [InlineData("REVOKE SELECT ON T FROM Admin", 3129)]
    [InlineData("CREATE TABLE T (x LONG) EXTRA", 3290)]
    [InlineData("CREATE TABLE TABLE (x LONG)", 3290)]
    [InlineData("CREATE TABLE DATE (x LONG)", 3290)]
    [InlineData("CREATE TABLE [] (x LONG)", 3290)]
    [InlineData("CREATE TABLE [T`T] (x LONG)", 3290)]
    [InlineData("CREATE TABLE T (TEXT LONG)", 3292)]
    [InlineData("CREATE TABLE T (LONG LONG)", 3292)]
    [InlineData("CREATE TABLE T ()", 3292)]
    [InlineData("CREATE TABLE T (x NOTATYPE)", 3292)]
    [InlineData("CREATE TABLE T (x LONG DEFAULT 1)", 3290)]
    [InlineData("CREATE TABLE T (x LONG CHECK (x > 0))", 3290)]
    [InlineData("CREATE TABLE T (x LONG CONSTRAINT C CHECK (x > 0))", 3289)]
    [InlineData("CREATE INDEX ON T (x)", 3291)]
    [InlineData("DROP VIEW V", 3295)]
    [InlineData("ALTER TABLE T RENAME COLUMN x TO y", 3293)]
    public void Ddl_parser_reports_recorded_ace_syntax_error_numbers(string sql, int expectedError)
    {
        DdlStatement? stmt = DdlParser.Parse(sql, out SqlFailure? failure);
        Assert.Null(stmt);
        Assert.NotNull(failure);
        Assert.False(failure!.IsNotModelled, failure.ToString());
        Assert.Equal(expectedError, failure.Number);
    }

    [Theory]
    [InlineData("CREATE TABLE T (x LONG); EXTRA", "NotModelled.DdlTrailingAfterSemicolon")]
    [InlineData("CREATE TABLE T (x LONG CONSTRAINT)", "NotModelled.DdlConstraintSyntax")]
    [InlineData("CREATE INDEX IX_T T (x)", "NotModelled.DdlCreateIndexSyntax")]
    [InlineData("DROP TABLE", "NotModelled.DdlDropSyntax")]
    [InlineData("CREATE TABLE T (x LONG NOT 1)", "NotModelled.DdlNotWithoutNull")]
    [InlineData("ALTER TABLE T ALTER COLUMN x LONG NOT 1", "NotModelled.DdlNotWithoutNull")]
    [InlineData("ALTER TABLE T ADD COLUMN x LONG(10)", "NotModelled.DdlAlterTypeSyntax")]
    [InlineData("ALTER TABLE T ADD COLUMN x NOTATYPE", "NotModelled.DdlAlterTypeSyntax")]
    [InlineData("ALTER TABLE T ALTER COLUMN x NOTATYPE", "NotModelled.DdlAlterTypeSyntax")]
    [InlineData("ALTER TABLE T ALTER COLUMN x LONG(10)", "NotModelled.DdlAlterTypeSyntax")]
    [InlineData("CREATE TABLE T (FOREIGN LONG)", "NotModelled.DdlReservedWord")]
    [InlineData("CREATE TABLE CHAR (x LONG)", "NotModelled.DdlReservedWord")]
    [InlineData("CREATE TABLE T (VARCHAR LONG)", "NotModelled.DdlReservedWord")]
    [InlineData("CREATE TABLE T (INT LONG)", "NotModelled.DdlReservedWord")]
    [InlineData("CREATE INDEX DATE ON T (x)", "NotModelled.DdlReservedWord")]
    [InlineData("CREATE INDEX IX_T ON TABLE (x)", "NotModelled.DdlReservedWord")]
    [InlineData("CREATE INDEX IX_T ON T (TEXT)", "NotModelled.DdlReservedWord")]
    [InlineData("DROP TABLE TABLE", "NotModelled.DdlReservedWord")]
    [InlineData("DROP INDEX DATE ON T", "NotModelled.DdlReservedWord")]
    [InlineData("ALTER TABLE TABLE ADD COLUMN x LONG", "NotModelled.DdlReservedWord")]
    [InlineData("ALTER TABLE T DROP COLUMN TEXT", "NotModelled.DdlReservedWord")]
    [InlineData("ALTER TABLE T ALTER COLUMN TEXT LONG", "NotModelled.DdlReservedWord")]
    [InlineData("CREATE TABLE T (a LONG, PRIMARY KEY (TEXT))", "NotModelled.DdlReservedWord")]
    [InlineData("CREATE TABLE T (a LONG REFERENCES TABLE (a))", "NotModelled.DdlReservedWord")]
    public void Ddl_parser_refuses_unrecorded_syntax_and_reserved_word_shapes_by_name(string sql, string expectedNotModelled)
    {
        DdlStatement? stmt = DdlParser.Parse(sql, out SqlFailure? failure);
        Assert.Null(stmt);
        Assert.NotNull(failure);
        Assert.True(failure!.IsNotModelled, failure.ToString());
        Assert.Equal(expectedNotModelled, failure.NotModelled);
    }

    [Fact]
    public void Ddl_parser_accepts_bracketed_reserved_names_and_unbracketed_select_where()
    {
        // r-def-expr-sql/ddl-reserved-table-names & ddl-reserved-column-names: bracketed reserved words succeed,
        // and non-DDL SQL keywords like SELECT/WHERE are accepted unbracketed by ACE.
        DdlStatement? s1 = DdlParser.Parse("CREATE TABLE [TABLE] ([TEXT] LONG, [a b] TEXT(10), [CHAR] LONG, [FOREIGN] LONG)", out SqlFailure? f1);
        Assert.Null(f1);
        var ct1 = Assert.IsType<CreateTableStatement>(s1);
        Assert.Equal("TABLE", ct1.TableName);
        Assert.Equal("TEXT", ct1.Columns[0].Name);
        Assert.Equal("a b", ct1.Columns[1].Name);
        Assert.Equal("CHAR", ct1.Columns[2].Name);
        Assert.Equal("FOREIGN", ct1.Columns[3].Name);

        DdlStatement? s2 = DdlParser.Parse("CREATE TABLE SELECT (WHERE LONG)", out SqlFailure? f2);
        Assert.Null(f2);
        var ct2 = Assert.IsType<CreateTableStatement>(s2);
        Assert.Equal("SELECT", ct2.TableName);
        Assert.Equal("WHERE", ct2.Columns[0].Name);
    }

    [Fact]
    public void Ddl_binder_enforces_recorded_ace_error_numbers()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE T (a LONG, b TEXT(10))", db).Succeeded);

        // 3010: Table already exists (r-q15-ddl-open/dup-create-sql; table names compare without case: r-cat-1/names Tbl/TBL).
        AssertAceError(db, "CREATE TABLE t (x LONG)", 3010);

        // 3380: Duplicate column name in CREATE TABLE and ALTER TABLE ADD COLUMN.
        AssertAceError(db, "CREATE TABLE U (a LONG, A TEXT(5))", 3380);
        AssertAceError(db, "ALTER TABLE T ADD COLUMN a LONG", 3380);

        // 3382: TEXT(256) out of range (r-def-expr-sql/ddl-name-and-size-limits).
        AssertAceError(db, "CREATE TABLE U (s TEXT(256))", 3382);

        // 3190: > 255 columns.
        string cols256 = string.Join(", ", Enumerable.Range(1, 256).Select(i => $"c{i:D3} LONG"));
        AssertAceError(db, $"CREATE TABLE TooWide ({cols256})", 3190);

        // 3283: Two PRIMARY KEY constraints.
        AssertAceError(db, "CREATE TABLE TwoPk (a LONG PRIMARY KEY, b LONG PRIMARY KEY)", 3283);

        // 3277: > 10 columns in one index (r-def-expr-sql/ddl-name-and-size-limits).
        string idxCols = string.Join(", ", Enumerable.Range(1, 11).Select(i => $"c{i:D2}"));
        string tblCols = string.Join(", ", Enumerable.Range(1, 11).Select(i => $"c{i:D2} LONG"));
        Assert.True(ActionExecutor.Execute($"CREATE TABLE Wide ({tblCols})", db).Succeeded);
        AssertAceError(db, $"CREATE INDEX IX_W ON Wide ({idxCols})", 3277);

        // 3376: DROP TABLE missing table; 3371: ALTER TABLE missing table (r-def-expr-sql/ddl-drop-and-missing-objects, ddl-alter-column-forms).
        AssertAceError(db, "DROP TABLE NoSuchTable", 3376);
        AssertAceError(db, "ALTER TABLE NoSuchTable ADD COLUMN x LONG", 3371);

        // 3372: DROP INDEX missing index; 3755: ALTER TABLE DROP CONSTRAINT missing constraint (r-def-expr-sql/ddl-drop-and-missing-objects, ddl-alter-column-forms).
        AssertAceError(db, "DROP INDEX NoSuchIdx ON T", 3372);
        AssertAceError(db, "ALTER TABLE T DROP CONSTRAINT NoSuchCon", 3755);

        // 3381: ALTER TABLE DROP missing column; 3018: ALTER TABLE ALTER missing column (r-def-expr-sql/ddl-alter-column-forms).
        AssertAceError(db, "ALTER TABLE T DROP COLUMN NoSuchCol", 3381);
        AssertAceError(db, "ALTER TABLE T ALTER COLUMN NoSuchCol TEXT(10)", 3018);

        // 3259: ALTER COLUMN to COUNTER on a non-AutoNumber column.
        AssertAceError(db, "ALTER TABLE T ALTER COLUMN a COUNTER(1, 1)", 3259);

        // 3409: CREATE INDEX on missing column (r-def-expr-sql/ddl-index-forms ix8).
        AssertAceError(db, "CREATE INDEX IX_Bad ON T (missing_col)", 3409);

        // 3285: Duplicate column inside one index key (r-def-expr-sql/ddl-index-forms ixg).
        AssertAceError(db, "CREATE INDEX IX_Dup ON T (a, a)", 3285);

        // 3371: CREATE INDEX on missing table (r-def-expr-sql/ddl-index-forms ix9);
        // 3609: FOREIGN KEY targeting a non-unique column (r-def-expr-sql/ddl-fk-actions Fx5).
        AssertAceError(db, "CREATE INDEX IX_Miss ON NoSuchTable (a)", 3371);
        AssertAceError(db, "CREATE TABLE FkNoUk (a LONG REFERENCES T (a))", 3609);

        // 3125: Invalid table / column / index name (dots, bangs, leading space, >64 chars).
        AssertAceError(db, "CREATE TABLE [bad!name] (a LONG)", 3125);
        AssertAceError(db, $"CREATE TABLE [{new string('a', 65)}] (a LONG)", 3125);

        // 3280: Cannot drop a column that is part of an index.
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_T_A ON T (a)", db).Succeeded);
        AssertAceError(db, "ALTER TABLE T DROP COLUMN a", 3280);

        // 3375: Duplicate index name on same table.
        AssertAceError(db, "CREATE INDEX IX_T_A ON T (b)", 3375);
    }

    [Fact]
    public void Ddl_binder_preserves_declaration_order_and_refuses_open_shapes_by_name()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);

        // r-q15-ddl-open/columns-z-a: the binder keeps declaration order, and SchemaWriter writes the column blocks in it
        // (page 42: z then a, PhysicalNumber and ColumnId 0 and 1, VariableIndex 0, FixedOffset 0 and 4, Long, Length 4,
        // fixed, TypeInfo 09 04 00 00).
        DdlStatement? parsed = DdlParser.Parse("CREATE TABLE ZFirst (z LONG, a LONG)", out SqlFailure? pf);
        Assert.Null(pf);
        BoundDdl? bound = DdlBinder.Bind(parsed!, db, out SqlFailure? bf);
        Assert.Null(bf);
        Assert.NotNull(bound);
        Assert.Equal(BoundDdlKind.CreateTable, bound!.Kind);
        Assert.NotNull(bound.CreateTable);
        Assert.Equal(["z", "a"], bound.CreateTable!.Fields.Select(f => f.Name).ToArray());

        ActionOutcome executed = ActionExecutor.Execute("CREATE TABLE ZFirst (z LONG, a LONG)", db);
        Assert.Null(executed.Failure);
        Assert.True(executed.Succeeded);
        IReadOnlyList<ColumnDescriptor> columns = db.Table("ZFirst")!.Columns;
        Assert.Equal(["z", "a"], columns.Select(c => c.Name).ToArray());
        Assert.Equal([0, 1], columns.Select(c => c.PhysicalNumber).ToArray());
        Assert.Equal([0, 1], columns.Select(c => c.ColumnId).ToArray());
        Assert.Equal([0, 0], columns.Select(c => c.VariableIndex).ToArray());
        Assert.Equal([0, 4], columns.Select(c => c.FixedOffset).ToArray());
        Assert.All(columns, c =>
        {
            Assert.Equal(NativeTypes.Long, c.TypeCode);
            Assert.Equal(4, c.Length);
            Assert.True(c.IsFixed);
            Assert.Equal(0x409u, c.TypeInfo);
        });

        // r-q34-ddl-sweep/nn-*, r-q58-ready-gate/ddl-create-table-multi-notnull-lvprop-accdb,
        // r-q73-lab-ready-gate/create-table-notnull-pk-lvprop-spill-accdb-mdb,
        // r-q82-ready-gate/ddl-short-pk-3col-pk-and-notnull-double-accdb (1eef0c664e.a1 TNotNullNums):
        // NOT NULL is admitted on ACCDB SQL BYTE, SHORT, LONG, SINGLE, DOUBLE, CURRENCY, DATETIME, YESNO/BIT, TEXT, and MEMO;
        // unrecorded BINARY NOT NULL remains refused by name.
        AssertNotModelled(db, "CREATE TABLE NnBin (a BINARY(4) NOT NULL)", "NotModelled.DdlColumnNotNull");
        using (var dbNnPk = new WritableSqlFixture(EmptyAccdbSha))
        {
            ActionOutcome nnPk = ActionExecutor.Execute("CREATE TABLE NnPk (a LONG NOT NULL CONSTRAINT PK_NnPk PRIMARY KEY)", dbNnPk);
            Assert.True(nnPk.Succeeded, nnPk.Failure?.ToString());
        }
        using (var dbNnSpill = new WritableSqlFixture(EmptyAccdbSha))
        {
            ActionOutcome nnSpill2 = ActionExecutor.Execute("CREATE TABLE NnSpill2 (aaaaaaaa LONG NOT NULL, b LONG NOT NULL)", dbNnSpill);
            Assert.True(nnSpill2.Succeeded, nnSpill2.Failure?.ToString());
        }
        using (var dbNnThree = new WritableSqlFixture(EmptyAccdbSha))
        {
            ActionOutcome nnThree = ActionExecutor.Execute("CREATE TABLE NnThree (a LONG NOT NULL, b LONG NOT NULL, c LONG NOT NULL)", dbNnThree);
            Assert.True(nnThree.Succeeded, nnThree.Failure?.ToString());
        }
        using (var dbNnPkSpill = new WritableSqlFixture(EmptyAccdbSha))
        {
            ActionOutcome nnPkSpill = ActionExecutor.Execute("CREATE TABLE NnPkSpill (ID LONG CONSTRAINT PK_NnS PRIMARY KEY, SSSSSSSS TEXT(50) NOT NULL)", dbNnPkSpill);
            Assert.True(nnPkSpill.Succeeded, nnPkSpill.Failure?.ToString());
        }

        // r-q28-schema-write-open/pair-sql-fe-FE, pair-sql-nfc-nfd: non-ASCII case and NFC/NFD collide under General (3380).
        AssertAceError(db, "CREATE TABLE Fe1 ([Fé] LONG, [FÉ] LONG)", 3380);
        AssertAceError(db, "CREATE TABLE Fe2 ([Fé] LONG, [Fe\u0301] LONG)", 3380);

        // evidence/r-q87-ready-gate/ddl-drop-index-populated-surrogate-and-text0-accdb (p3) and
        // evidence/r-q87-ready-gate/ddl-text0-and-2col-desc-index-accdb-mdb (mdb-p1, accdb-p1):
        // SQL CREATE TABLE TEXT(0) coerces to Size=255 (510 bytes); ADO / NOT NULL TEXT(0) stay refused.
        Assert.True(ActionExecutor.Execute("CREATE TABLE Tz (s TEXT(0))", db).Succeeded);
        Assert.Equal(510, db.Table("Tz")!.Columns[0].Length);
        AssertNotModelled(db, "CREATE TABLE TzAdo (s TEXT(0))", "NotModelled.DdlTextZeroSize", ActionErrorSource.Ado);
        AssertNotModelled(db, "CREATE TABLE TzNn (s TEXT(0) NOT NULL)", "NotModelled.DdlTextZeroSize");
        // evidence/r-q88-ready-gate/ddl-add-counter-notnull-uq-tilde-numeric-accdb-mdb (6b9988aeca.a1 mdb-p5-dt72, accdb-p5-dt72):
        // bare SQL NUMERIC maps to Double (0x07, 8 bytes); NOT NULL / ALTER TABLE / PRIMARY KEY NUMERIC remain refused.
        Assert.True(ActionExecutor.Execute("CREATE TABLE Nm (n NUMERIC)", db).Succeeded);
        ColumnDescriptor nmCol = Assert.Single(db.Table("Nm")!.Columns);
        Assert.Equal(NativeTypes.Double, nmCol.TypeCode);
        Assert.Equal(8, nmCol.Length);
        AssertNotModelled(db, "CREATE TABLE NmNn (n NUMERIC NOT NULL)", "NotModelled.DdlColumnNotNull");
        AssertNotModelled(db, "CREATE TABLE NmPk (n NUMERIC PRIMARY KEY)", "NotModelled.DdlFieldType");
        AssertNotModelled(db, "ALTER TABLE Nm ADD COLUMN m NUMERIC", "NotModelled.DdlAlterTable");
        AssertNotModelled(db, "CREATE TABLE Vb (b VARBINARY)", "NotModelled.DdlVarBinaryDefaultSize");
        AssertNotModelled(db, "CREATE TABLE B0 (b BINARY(0))", "NotModelled.DdlBinarySize");
        AssertNotModelled(db, "CREATE TABLE B511 (b BINARY(511))", "NotModelled.DdlBinarySize");
        AssertNotModelled(db, "CREATE TABLE Vb0 (b VARBINARY(0))", "NotModelled.DdlBinarySize");
        // evidence/r-q86-ready-gate/ddl-counter-seed-inc-and-overflow-accdb (p1): single-arg COUNTER(seed) succeeds on ACCDB SQL.
        Assert.True(ActionExecutor.Execute("CREATE TABLE Cs1 (a COUNTER(1))", db).Succeeded);
        // evidence/r-q44-ddl-alter-types/ext-bigint-create-accdb-dao, ext-largeint-create-accdb-dao:
        // BIGINT succeeds on ACCDB; LARGEINT refuses 3292 without writing.
        Assert.True(ActionExecutor.Execute("CREATE TABLE Bi (x BIGINT)", db).Succeeded);
        AssertAceError(db, "CREATE TABLE BadLargeInt (x LARGEINT)", 3292);
        // evidence/r-q86-ready-gate/ddl-fk-unique-no-pk-empty-multidrop-accdb (p2): single-col Long UNIQUE without PK succeeds on ACCDB SQL.
        Assert.True(ActionExecutor.Execute("CREATE TABLE Un (a LONG UNIQUE)", db).Succeeded);
        // 1-3 col Long/Text/DateTime/Currency/Double/Guid inline/table-level UNIQUE after inline PK is now recorded
        // (evidence/r-q34-ddl-sweep/uq-*, evidence/r-q128-ddl-targeted/unique-create-and-alter-*);
        // keep 4-col UNIQUE, Single UNIQUE, UNIQUE before PK, table-level PK + UNIQUE, and LVAL + table-level UNIQUE refused.
        AssertNotModelled(db, "CREATE TABLE Uq4 (id LONG CONSTRAINT PK_Uq4 PRIMARY KEY, a LONG, b LONG, c LONG, e LONG, CONSTRAINT UX_Uq4 UNIQUE (a, b, c, e))", "NotModelled.DdlUniqueConstraint");
        AssertNotModelled(db, "CREATE TABLE UqSng (id LONG CONSTRAINT PK_UqS PRIMARY KEY, s SINGLE CONSTRAINT UX_UqS UNIQUE)", "NotModelled.DdlUniqueConstraint");
        AssertNotModelled(db, "CREATE TABLE UqBefore (s TEXT(10) CONSTRAINT UX_UqB UNIQUE, id LONG CONSTRAINT PK_UqB PRIMARY KEY)", "NotModelled.DdlUniqueConstraint");
        AssertNotModelled(db, "CREATE TABLE UqTblLval (id LONG CONSTRAINT PK_UqTL PRIMARY KEY, s TEXT(10), m MEMO, CONSTRAINT UX_UqTL UNIQUE (s))", "NotModelled.DdlLvalWithInlineConstraint");
        AssertNotModelled(db, "CREATE TABLE UqTblPk (id LONG, s TEXT(10) CONSTRAINT UX_UqTP UNIQUE, CONSTRAINT PK_UqTP PRIMARY KEY (id))", "NotModelled.DdlUniqueConstraint");
        // evidence/r-q104-ready-gate/ddl-unique-fk-and-alter-constraints-accdb-mdb (6ff0510799.a1 calls 12-13 U2, U2M):
        // unnamed inline/table-level UNIQUE after PK (no LVAL/FK/NOT NULL) is now recorded on ACCDB SQL;
        // combining unnamed UNIQUE with LVAL remains refused by name.
        using (var dbUqUnnamed = new WritableSqlFixture(EmptyAccdbSha))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE UqUnnamed (id LONG CONSTRAINT PK_UqU PRIMARY KEY, s TEXT(10) UNIQUE)", dbUqUnnamed).Succeeded);
        }
        AssertNotModelled(db, "CREATE TABLE UqUnnamedLval (id LONG CONSTRAINT PK_UqUL PRIMARY KEY, s TEXT(10) UNIQUE, m MEMO)", "NotModelled.DdlUniqueConstraint");
        AssertNotModelled(db, "CREATE TABLE UqDupName (id LONG CONSTRAINT PK_Same PRIMARY KEY, s TEXT(10) CONSTRAINT PK_Same UNIQUE)", "NotModelled.DdlUniqueConstraint");
        AssertNotModelled(db, "CREATE TABLE UqUndecided (id LONG CONSTRAINT [ae] PRIMARY KEY, s TEXT(10) CONSTRAINT [\u00e6] UNIQUE)", "NotModelled.DdlFieldNamePair");
        AssertNotModelled(db, "CREATE TABLE LvalTblPk (id LONG, m MEMO, CONSTRAINT PK_Ltp PRIMARY KEY (id))", "NotModelled.DdlLvalWithInlineConstraint");
        AssertNotModelled(db, "CREATE TABLE LvalBeforePk (m MEMO, id LONG CONSTRAINT PK_Lbp PRIMARY KEY)", "NotModelled.DdlLvalWithInlineConstraint");
        AssertNotModelled(db, "CREATE TABLE LvalBetween (id LONG CONSTRAINT PK_Lb PRIMARY KEY, m MEMO, s TEXT(10) CONSTRAINT UX_Lb UNIQUE)", "NotModelled.DdlLvalWithInlineConstraint");
        using (var dbPkText = new WritableSqlFixture(EmptyAccdbSha))
        {
            ActionOutcome pkText = ActionExecutor.Execute("CREATE TABLE PkText (s TEXT(10) CONSTRAINT PK_Txt PRIMARY KEY)", dbPkText);
            Assert.True(pkText.Succeeded, pkText.Failure?.ToString());
        }
        // r-q82-ready-gate/ddl-short-pk-3col-pk-and-notnull-double-accdb (1eef0c664e.a1 T3Pk) admits 3-column ACCDB SQL PK;
        // 4-column composite PRIMARY KEY remains refused by name.
        AssertNotModelled(db, "CREATE TABLE PkMulti (a LONG, b LONG, c LONG, d LONG, CONSTRAINT PK_M PRIMARY KEY (a, b, c, d))", "NotModelled.DdlPrimaryKeyShape");
        Assert.True(ActionExecutor.Execute("CREATE TABLE Pk2 (a LONG, b LONG, CONSTRAINT PK_2 PRIMARY KEY (a, b))", db).Succeeded);
        // evidence/r-q55-cat-pct/ddl-unnamed-pk-accdb: column-level, table-level composite, and ALTER TABLE unnamed PK.
        Assert.True(ActionExecutor.Execute("CREATE TABLE PkU (a LONG PRIMARY KEY)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE PkUTbl (a LONG, b LONG, PRIMARY KEY (a, b))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE PkUAlt (id LONG, v TEXT(20))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("ALTER TABLE PkUAlt ADD PRIMARY KEY (id)", db).Succeeded);
        foreach (string tblName in new[] { "PkU", "PkUTbl", "PkUAlt" })
        {
            TableDefinition tdPk = db.Table(tblName)!;
            LogicalIndex liPk = Assert.Single(tdPk.LogicalIndexes);
            Assert.Matches("^Index_[0-9A-F]{8}_[0-9A-F]{4}_[0-9A-F]{4}$", liPk.Name);
            Assert.Equal(D.IndexDescriptor.PrimaryKeyType, liPk.IndexType);
            PhysicalIndex piPk = tdPk.PhysicalOf(liPk)!;
            Assert.NotEqual(0, piPk.Flags & D.IndexDescriptor.UniqueFlag);
            Assert.NotEqual(0, piPk.Flags & D.IndexDescriptor.RequiredFlag);
        }

        // Jet 4 MDB CREATE TABLE unnamed PRIMARY KEY succeeds (r-q-ado-misc/enc-password-protected-first-mdb 161c1bec14.a1 call 5);
        // ALTER TABLE ADD PRIMARY KEY unnamed constraint on Jet 4 MDB remains explicitly refused by SchemaWriter.
        using (var mdbUnnamedPk = new WritableSqlFixture(ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyMdbSha)))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE PkMdb (id LONG PRIMARY KEY)", mdbUnnamedPk).Succeeded);
            TableDefinition tdPkMdb = mdbUnnamedPk.Table("PkMdb")!;
            LogicalIndex liPkMdb = Assert.Single(tdPkMdb.LogicalIndexes);
            Assert.Matches("^Index_[0-9A-F]{8}_[0-9A-F]{4}_[0-9A-F]{4}$", liPkMdb.Name);
            Assert.Equal(D.IndexDescriptor.PrimaryKeyType, liPkMdb.IndexType);
            Assert.True(ActionExecutor.Execute("CREATE TABLE PkMdbAlt (id LONG)", mdbUnnamedPk).Succeeded);
            AssertNotModelled(mdbUnnamedPk, "ALTER TABLE PkMdbAlt ADD PRIMARY KEY (id)", "NotModelled.SchemaWriter");
        }

        Assert.True(ActionExecutor.Execute("CREATE TABLE P (a LONG CONSTRAINT PK_P PRIMARY KEY)", db).Succeeded);
        // evidence/r-q86-ready-gate/ddl-fk-unique-no-pk-empty-multidrop-accdb (p4): unnamed single-col Long FK without PK succeeds on ACCDB SQL.
        Assert.True(ActionExecutor.Execute("CREATE TABLE Fk (a LONG REFERENCES P (a))", db).Succeeded);
        // Lesser narrowings: SQL FK type mismatch and >32 CREATE TABLE constraints refuse by name.
        AssertNotModelled(db, "CREATE TABLE FkType (a TEXT(10) REFERENCES P (a))", "NotModelled.DdlForeignKeyTypeMismatch");
        string uq33 = string.Join(", ", Enumerable.Range(1, 33).Select(i => $"c{i:D2} LONG UNIQUE"));
        AssertNotModelled(db, $"CREATE TABLE C33 ({uq33})", "NotModelled.DdlTooManyTableConstraints");

        Assert.True(ActionExecutor.Execute("CREATE TABLE T (a LONG, b LONG, c LONG, d DOUBLE, s SINGLE)", db).Succeeded);
        // evidence/r-q44-ddl-alter-types/add-long-empty-accdb-dao & evidence/r-q87-ready-gate/ddl-multi-add-col-and-2col-unique-accdb (p1):
        // single-column and multi-column nullable LONG ADD COLUMN succeed on shared ACCDB SQL; Single and mixed-type multi-column ADD stay refused.
        Assert.True(ActionExecutor.Execute("ALTER TABLE T ADD COLUMN e LONG", db).Succeeded);
        AssertNotModelled(db, "ALTER TABLE T ADD COLUMN f SINGLE", "NotModelled.DdlAlterTable");
        Assert.True(ActionExecutor.Execute("ALTER TABLE T ADD COLUMN g1 LONG, COLUMN g2 LONG", db).Succeeded);
        AssertNotModelled(db, "ALTER TABLE T ADD COLUMN g3 LONG, COLUMN g4 TEXT(10)", "NotModelled.DdlAlterTable");
        AssertNotModelled(db, "CREATE INDEX IX_DI ON T (a) WITH DISALLOW NULL IGNORE NULL", "NotModelled.DdlIndexOptions");
        AssertNotModelled(db, "CREATE INDEX IX_PI ON T (a) WITH PRIMARY IGNORE NULL", "NotModelled.DdlIndexOptions");
        // evidence/r-q86-ready-gate/ddl-10col-index-and-32index-multipage-accdb records 4..10-col ascending non-unique Long SQL CREATE INDEX;
        // 4-column UNIQUE / DESC / mixed-type forms stay refused by name.
        AssertNotModelled(db, "CREATE UNIQUE INDEX IX_4 ON T (a, b, c, e)", "NotModelled.DdlIndexShape");
        // evidence/r-q44-ddl-alter-types/ixtype-double-empty-accdb-dao: Double index succeeds; unrecorded Single refuses.
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_D ON T (d)", db).Succeeded);
        AssertNotModelled(db, "CREATE INDEX IX_S ON T (s)", "NotModelled.DdlIndexKeyType");
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_T ON T (a)", db).Succeeded);
        // Second index on a table that already has one is now admitted (evidence/r-q34-ddl-sweep/ix-cat1b-*, uqix-*).
        Assert.True(ActionExecutor.Execute("CREATE UNIQUE INDEX UX_T ON T (b)", db).Succeeded);
        // FMT1-INDEX-ENUM Open: non-[A-Za-z0-9_] logical index name when 2+ indexes exist stays refused by name.
        AssertNotModelled(db, "CREATE INDEX [IX-Dash] ON T (c)", "NotModelled.SchemaWriter");
        // evidence/r-q44-ddl-alter-types/dropcon-drop-index-accdb-dao, evidence/r-q52-ddl-make-domain/dao-idx-delete-accdb,
        // evidence/r-q54-excl-ddl-ix-cmd/excl-alter-add-drop-accdb, evidence/r-q87-ready-gate/ddl-drop-index-populated-surrogate-and-text0-accdb (p1 populated last-index drop),
        // and evidence/r-def-expr-sql/ddl-index-forms (calls 117 & 142 shared ACCDB SQL non-last):
        // shared ACCDB SQL DROP INDEX succeeds for both non-last and last physical indexes; ADO DROP INDEX stays refused.
        AssertNotModelled(db, "DROP INDEX UX_T ON T", "NotModelled.DdlDropIndex", ActionErrorSource.Ado);
        Assert.True(ActionExecutor.Execute("DROP INDEX IX_D ON T", db).Succeeded);
        Assert.True(ActionExecutor.Execute("DROP INDEX UX_T ON T", db).Succeeded);
        // B11: multi-name DROP TABLE refuses by name even when one table is missing.
        AssertNotModelled(db, "DROP TABLE T, NoSuchTable", "NotModelled.DdlMultiDropTable");
        // B10: invalid index name against missing table refuses by name instead of assuming 3125 vs 3371 precedence.
        AssertNotModelled(db, "CREATE INDEX [bad!ix] ON NoSuchTable (a)", "NotModelled.DdlErrorPrecedence");
    }

    [Fact]
    public void Ddl_binder_checks_table_in_use_before_missing_column_or_index()
    {
        using var inner = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE T (a LONG)", inner).Succeeded);
        var locked = new LockedTableDatabase(inner, "T");

        // r-def-cursor-dao/err-drop-missing-index-column: open cursor on T fails 3211 for plain DROP / CREATE UNIQUE INDEX and before 3372/3381.
        AssertAceError(locked, "DROP INDEX NoSuch ON T", 3211);
        AssertAceError(locked, "ALTER TABLE T DROP COLUMN NoSuch", 3211);
        AssertAceError(locked, "ALTER TABLE T DROP COLUMN a", 3211);
        AssertAceError(locked, "DROP TABLE T", 3211);
        AssertAceError(locked, "CREATE UNIQUE INDEX UX_T ON T (a)", 3211);

        // B10: held table meeting any other bind error refuses by name instead of assuming 3211 precedence.
        AssertNotModelled(locked, "CREATE INDEX IX_Miss ON T (missing_col)", "NotModelled.DdlTableInUsePrecedence");
        AssertNotModelled(locked, "CREATE INDEX [bad!ix] ON T (a)", "NotModelled.DdlErrorPrecedence");
        AssertNotModelled(locked, "ALTER TABLE T ADD COLUMN a LONG", "NotModelled.DdlTableInUsePrecedence");
        AssertNotModelled(locked, "ALTER TABLE T ALTER COLUMN NoSuch LONG", "NotModelled.DdlTableInUsePrecedence");
        AssertNotModelled(locked, "ALTER TABLE T ALTER COLUMN a COUNTER(1, 1)", "NotModelled.DdlTableInUsePrecedence");
    }

    [Fact]
    public void R_q28_field_name_pairs_follow_general_sort_order()
    {
        byte[] fixture = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyAccdbSha);

        // Colliding pairs under General 1033/0 (evidence/r-q28-schema-write-open/pair-sql-*): fail 3380 naming the
        // second column, increment MSysObjects/MSysACEs UniqueEntryCount and write 2 page-0 commits (matching every
        // after-close pageHash and the full file SHA-256).
        (string Question, string First, string Second)[] colliding =
        [
            ("pair-sql-Aa-aA", "Aa", "aA"),
            ("pair-sql-fe-FE", "F\u00e9", "F\u00c9"),
            ("pair-sql-nfc-nfd", "F\u00e9", "Fe\u0301"),
            ("pair-sql-ae-lig", "\u00e6", "ae"),
            ("pair-sql-sz-ss", "\u00df", "ss"),
        ];
        foreach ((string question, string first, string second) in colliding)
        {
            Kept kept = Kept.Of(question, "r-q28-schema-write-open", requireReads: false);
            using var db = new WritableSqlFixture((byte[])fixture.Clone());
            ActionOutcome outcome = ActionExecutor.Execute($"CREATE TABLE T ([{first}] LONG, [{second}] LONG)", db);
            Assert.False(outcome.Succeeded, $"{question}: expected 3380");
            Assert.NotNull(outcome.Failure);
            Assert.False(outcome.Failure!.IsNotModelled);
            Assert.Equal(3380, outcome.Failure.Number);
            Assert.Equal($"Field '{second}' already exists in table 'T'.", outcome.Failure.Message);
            Assert.False(db.Workspace.NeedsCloseCommit(db.Cache));
            byte[] ours = db.Image.Snapshot();
            AssertAsAce(kept, fixture, ours);
            Assert.Equal(kept.FileSha256, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(ours)));
        }

        // Distinct pairs under General 1033/0 (evidence/r-q28-schema-write-open/pair-sql-e-eacute, pair-sql-ta-te,
        // pair-sql-o-oslash): succeed and match ACE's kept pages byte-for-byte and every unkept page's pageHash.
        (string Question, string First, string Second)[] distinct =
        [
            ("pair-sql-e-eacute", "e", "\u00e9"),
            ("pair-sql-ta-te", "T\u00e4", "T\u00e9"),
            ("pair-sql-o-oslash", "o", "\u00f8"),
        ];
        foreach ((string question, string first, string second) in distinct)
        {
            Kept kept = Kept.Of(question, "r-q28-schema-write-open");
            (ulong created, ulong updated) = AceDates(kept.AceImage(fixture), "T");
            var timestamps = new Queue<ulong>([created, updated]);
            using var db = new WritableSqlFixture((byte[])fixture.Clone()) { DateBitsProvider = () => timestamps.Dequeue() };
            ActionOutcome outcome = ActionExecutor.Execute($"CREATE TABLE T ([{first}] LONG, [{second}] LONG)", db);
            Assert.True(outcome.Succeeded, $"{question}: {outcome.Failure}");
            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
            AssertAsAce(kept, fixture, db.Image.Snapshot());
        }

        // Recorded General pairs beyond FormC/OrdinalIgnoreCase-vs-General (b3dde04c73.a1 #16, #17, #18, #137):
        // ƒ/Ƒ is recorded on both General Legacy (1033/0, #137) and General (1033/1, #17); ä/á and d/đ are recorded only
        // on General (1033/1, #16/#18), so they stay refused under 1033/0 and bind cleanly under 1033/1.
        // Unrecorded pairs (full/half-width, hiragana/katakana, trailing-space differences, µ/Μ, General-ignored
        // code points U+0218, surrogates, and unrecorded sort orders such as French 1036) stay refused by name.
        using (var db = new WritableSqlFixture((byte[])fixture.Clone()))
        {
            AssertNotModelled(db, "CREATE TABLE W ([A] LONG, [\uFF21] LONG)", "NotModelled.DdlFieldNamePair");
            AssertNotModelled(db, "CREATE TABLE K ([\u3042] LONG, [\u30A2] LONG)", "NotModelled.DdlFieldNamePair");
            AssertNotModelled(db, "CREATE TABLE S ([a] LONG, [a ] LONG)", "NotModelled.DdlFieldNamePair");
            Assert.NotNull(DdlBinder.Prepare("CREATE TABLE F1 ([\u0192] LONG, [\u0191] LONG)", db, out SqlFailure? f1Fail));
            Assert.Null(f1Fail);
            AssertNotModelled(db, "CREATE TABLE F2 ([\u00B5] LONG, [\u039C] LONG)", "NotModelled.DdlFieldNamePair");
            AssertNotModelled(db, "CREATE TABLE D1 ([\u00e4] LONG, [\u00e1] LONG)", "NotModelled.DdlFieldNamePair");
            AssertNotModelled(db, "CREATE TABLE D2 ([d] LONG, [\u0111] LONG)", "NotModelled.DdlFieldNamePair");
            AssertNotModelled(db, "CREATE TABLE I1 ([a] LONG, [a\u0218] LONG)", "NotModelled.DdlFieldNamePair");
            AssertNotModelled(db, "CREATE TABLE S1 ([a] LONG, [\uD83D\uDE00] LONG)", "NotModelled.DdlFieldNamePair");

            // b3dde04c73.a1 #19-22, #133-136: constraint/CREATE INDEX/ALTER TABLE column lookups follow collation
            // equality (ss/ß, Fé/Fe\u0301, ae/æ) in DdlBinder; SchemaWriter still checks its own lookup until Track B Phase 2.
            Assert.NotNull(DdlBinder.Prepare("CREATE TABLE P1 ([\u00e6] LONG, CONSTRAINT PK_P1 PRIMARY KEY (ae))", db, out _));
            Assert.NotNull(DdlBinder.Prepare("CREATE TABLE U1 (id LONG CONSTRAINT PK_U1 PRIMARY KEY, [\u00e6] LONG, CONSTRAINT UQ_U1 UNIQUE (ae))", db, out _));
            Assert.True(ActionExecutor.Execute("CREATE TABLE FkTarget ([\u00e6] LONG CONSTRAINT PK_FkT PRIMARY KEY)", db).Succeeded);
            Assert.NotNull(DdlBinder.Prepare("CREATE TABLE FkS (id LONG CONSTRAINT PK_FkS PRIMARY KEY, b LONG, CONSTRAINT FK_S FOREIGN KEY (b) REFERENCES FkTarget (ae))", db, out _));
            Assert.True(ActionExecutor.Execute("CREATE TABLE Ae ([\u00e6] LONG)", db).Succeeded);
            Assert.NotNull(DdlBinder.Prepare("CREATE INDEX IX_Ae ON Ae (ae)", db, out _));
            Assert.Null(DdlBinder.Prepare("ALTER TABLE Ae ADD COLUMN ae LONG", db, out SqlFailure? alterAddFail));
            Assert.Equal(3380, alterAddFail?.Number);
            Assert.NotNull(DdlBinder.Prepare("ALTER TABLE Ae ADD CONSTRAINT UQ_Ae UNIQUE (ae)", db, out _));
            Assert.NotNull(DdlBinder.Prepare("ALTER TABLE Ae ALTER COLUMN ae TEXT(10)", db, out _));
            Assert.NotNull(DdlBinder.Prepare("ALTER TABLE Ae DROP COLUMN ae", db, out _));

            // Constraint-name vs constraint-name non-ASCII pair [ae] vs [æ] stays undecided.
            AssertNotModelled(db, "CREATE TABLE UqCmp (id LONG CONSTRAINT [ae] PRIMARY KEY, s TEXT(10) CONSTRAINT [\u00e6] UNIQUE)", "NotModelled.DdlFieldNamePair");

            var nonGeneral = new AlternateSortDatabase(db, 1036u, null);
            Assert.Null(DdlBinder.Prepare("CREATE TABLE Same ([a] LONG, [a] LONG)", nonGeneral, out SqlFailure? sameFail));
            Assert.Equal(3380, sameFail?.Number);
            AssertNotModelled(nonGeneral, "CREATE TABLE Diff ([a] LONG, [b] LONG)", "NotModelled.DdlFieldNamePair");

            // b3dde04c73.a1 #10-22: General 1033/1 ACCDB binds field names and collation clashes (3380 for Aa/aA, ae/æ,
            // ss/ß, Fé/Fe\u0301; distinct pairs e/é, o/ø, ä/á, ƒ/Ƒ, d/đ and ASCII names admitted).
            var v1Db = new SchemaSortOrderDatabase(db, TextSortOrder.GeneralIdentifier, version: 1);
            Assert.Null(DdlBinder.Prepare("CREATE TABLE SameV1 ([a] LONG, [a] LONG)", v1Db, out SqlFailure? sameV1Fail));
            Assert.Equal(3380, sameV1Fail?.Number);
            Assert.NotNull(DdlBinder.Prepare("CREATE TABLE DiffV1 ([a] LONG, [b] LONG)", v1Db, out SqlFailure? diffV1Fail));
            Assert.Null(diffV1Fail);
            Assert.Null(DdlBinder.Prepare("CREATE TABLE P4V1 (ae LONG, [\u00E6] TEXT(10))", v1Db, out SqlFailure? p4V1Fail));
            Assert.Equal(3380, p4V1Fail?.Number);
            Assert.Null(DdlBinder.Prepare("CREATE TABLE P5V1 (ss LONG, [\u00DF] TEXT(10))", v1Db, out SqlFailure? p5V1Fail));
            Assert.Equal(3380, p5V1Fail?.Number);
            Assert.Null(DdlBinder.Prepare("CREATE TABLE P6V1 (F\u00E9 LONG, [Fe\u0301] TEXT(10))", v1Db, out SqlFailure? p6V1Fail));
            Assert.Equal(3380, p6V1Fail?.Number);
            Assert.NotNull(DdlBinder.Prepare("CREATE TABLE P7V1 (\u00E4 LONG, \u00E1 TEXT(10))", v1Db, out SqlFailure? p7V1Fail));
            Assert.Null(p7V1Fail);
            Assert.NotNull(DdlBinder.Prepare("CREATE TABLE P8V1 (\u0192 LONG, \u0191 TEXT(10))", v1Db, out SqlFailure? p8V1Fail));
            Assert.Null(p8V1Fail);
            Assert.NotNull(DdlBinder.Prepare("CREATE TABLE P9V1 (d LONG, \u0111 TEXT(10))", v1Db, out SqlFailure? p9V1Fail));
            Assert.Null(p9V1Fail);
        }
    }

    [Fact]
    public void R_q61_ddl_binder_locale_field_pairs_and_multi_column_index_shapes()
    {
        byte[] accdbFixture = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyAccdbSha);

        // 1. German (0x0407) & 9 extra ACCDB locales bind ASCII tables + German recorded field-name pairs (b3dde04c73.a1 #30-32,
        // r-sort-3b/locale-*, r-q-fmt-sort/locale-extra-accdb).
        using (var baseDb = new WritableSqlFixture((byte[])accdbFixture.Clone()))
        {
            var deDb = new SchemaSortOrderDatabase(baseDb, 0x0407);
            Assert.NotNull(DdlBinder.Prepare("CREATE TABLE PDE1 (a LONG, [\u00E4] TEXT(10))", deDb, out SqlFailure? f1));
            Assert.Null(f1);
            Assert.NotNull(DdlBinder.Prepare("CREATE TABLE PDE2 (ae LONG, [\u00E4] TEXT(10))", deDb, out SqlFailure? f2));
            Assert.Null(f2);
            Assert.Null(DdlBinder.Prepare("CREATE TABLE PDE3 (ss LONG, [\u00DF] TEXT(10))", deDb, out SqlFailure? f3));
            Assert.Equal(3380, f3?.Number);
            Assert.NotNull(DdlBinder.Prepare("CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, K TEXT(40))", deDb, out SqlFailure? fAscii));
            Assert.Null(fAscii);
            AssertNotModelled(deDb, "CREATE TABLE TUnk (o LONG, [\u00F8] TEXT(10))", "NotModelled.DdlFieldNamePair");

            foreach (ushort lcid in new ushort[] { 0x0405, 0x0406, 0x0408, 0x040A, 0x040C, 0x0411, 0x0419, 0x041D, 0x041F, 0x0427 })
            {
                var locDb = new SchemaSortOrderDatabase(baseDb, lcid);
                Assert.NotNull(DdlBinder.Prepare("CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, K TEXT(255))", locDb, out SqlFailure? fOk));
                Assert.Null(fOk);
                Assert.Null(DdlBinder.Prepare("CREATE TABLE TDup (K LONG, k TEXT(10))", locDb, out SqlFailure? fDup));
                Assert.Equal(3380, fDup?.Number);
            }
        }

        // 2. b3dde04c73.a1 ACCDB & Jet 4 MDB field-name lookup + index shapes through ActionExecutor
        // (P10 + IX_L1..L3, FR + IX_FKN + IX_FKNd + IX_FKN3 + IX_FDK, NP3 2-col Text+Long PK, NP1..8, NU4, NI8, UQ2).
        foreach (byte[] fixtureBytes in new[] { accdbFixture, ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyMdbSha) })
        {
            using var db = new WritableSqlFixture((byte[])fixtureBytes.Clone());
            Assert.True(ActionExecutor.Execute("CREATE TABLE P10 (ID LONG CONSTRAINT PK_P10 PRIMARY KEY, Aa LONG, F\u00E9 LONG, ss LONG)", db).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE INDEX IX_L1 ON P10 (aa)", db).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE INDEX IX_L2 ON P10 (Fe\u0301)", db).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE INDEX IX_L3 ON P10 (\u00DF)", db).Succeeded);

            Assert.True(ActionExecutor.Execute("CREATE TABLE FR (ID LONG CONSTRAINT PK_FR PRIMARY KEY, K TEXT(20), N LONG, D DOUBLE)", db).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO FR VALUES (1, 'a', 10, 1.5)", db).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO FR VALUES (2, NULL, NULL, NULL)", db).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE INDEX IX_FKN ON FR (K, N)", db).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE INDEX IX_FKNd ON FR (K, N DESC)", db).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE INDEX IX_FKN3 ON FR (K, N, D)", db).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE INDEX IX_FDK ON FR (D, K)", db).Succeeded);

            Assert.True(ActionExecutor.Execute("CREATE TABLE NP3 (K TEXT(20), N LONG, CONSTRAINT PK_NP3 PRIMARY KEY (K, N))", db).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE NP1 (K TEXT(20), N LONG)", db).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE UNIQUE INDEX UX1 ON NP1 (K, N)", db).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE NP2 (K TEXT(20), N LONG)", db).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE UNIQUE INDEX UX2 ON NP2 (K, N) WITH IGNORE NULL", db).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE NP4 (K TEXT(20), N LONG)", db).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE UNIQUE INDEX UX4 ON NP4 (K, N) WITH DISALLOW NULL", db).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE NP8 (K TEXT(20), N LONG)", db).Succeeded);
            ActionOutcome ix8 = ActionExecutor.Execute("CREATE INDEX IX8 ON NP8 (K, N) WITH IGNORE NULL", db);
            Assert.True(ix8.Succeeded, ix8.Failure?.ToString());
            ActionOutcome nu4 = ActionExecutor.Execute("CREATE TABLE NU4 (ID LONG CONSTRAINT PK_NU4 PRIMARY KEY, K TEXT(20))", db);
            Assert.True(nu4.Succeeded, nu4.Failure?.ToString());
            Assert.True(ActionExecutor.Execute("CREATE UNIQUE INDEX IX_NU4 ON NU4 (K DESC) WITH IGNORE NULL", db).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE NI8 (ID LONG CONSTRAINT PK_NI8 PRIMARY KEY, K TEXT(20))", db).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE INDEX IX_NI8 ON NI8 (K) WITH DISALLOW NULL", db).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE UQ2 (ID LONG CONSTRAINT PK_UQ2 PRIMARY KEY, K TEXT(40))", db).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE UNIQUE INDEX UX_K ON UQ2 (K)", db).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE UNIQUE INDEX UX_KD ON UQ2 (K DESC)", db).Succeeded);
        }
    }

    /// <summary>
    /// All 33 in-scope CREATE TABLE records of <c>evidence/r-q34-ddl-sweep</c> executed through
    /// <see cref="ActionExecutor.Execute"/> (SQL/DAO and ADO routes, ACCDB and Jet 4 MDB).
    /// </summary>
    public static TheoryData<string, bool, bool, string> RQ34CreateTableSqlCases() => new()
    {
        // Jet 4 MDB baseline (2)
        { "create-one-long-mdb-ado", true, true, "CREATE TABLE T (n LONG)" },
        { "create-one-long-mdb-dao", true, false, "CREATE TABLE T (n LONG)" },
        // LVAL + inline constraint (8)
        { "lval-pk-memo-accdb-ado", false, true, "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, K TEXT(10), M MEMO)" },
        { "lval-pk-memo-accdb-dao", false, false, "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, K TEXT(10), M MEMO)" },
        { "lval-pk-memo-mdb-dao", true, false, "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, K TEXT(10), M MEMO)" },
        { "lval-pk-ole-accdb-dao", false, false, "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, B LONGBINARY)" },
        { "lval-pk-ole-memo-accdb-dao", false, false, "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, FBin BINARY(16), FOle LONGBINARY, FMemo MEMO, FLong LONG, FText TEXT(32), FDouble DOUBLE)" },
        { "lval-pk-ole-memo-mdb-dao", true, false, "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, FBin BINARY(16), FOle LONGBINARY, FMemo MEMO, FLong LONG, FText TEXT(32), FDouble DOUBLE)" },
        { "lval-pk-uq-alltypes-accdb-dao", false, false, "CREATE TABLE T (ID COUNTER CONSTRAINT PK_T PRIMARY KEY, Code TEXT(10) CONSTRAINT UX_T_Code UNIQUE, L LONG, D DOUBLE, C CURRENCY, Dt DATETIME, S TEXT(50), M MEMO, B LONGBINARY, Y YESNO, Sh SHORT, Bt BYTE, Sg SINGLE, G GUID)" },
        { "lval-pk-uq-alltypes-mdb-dao", true, false, "CREATE TABLE T (ID COUNTER CONSTRAINT PK_T PRIMARY KEY, Code TEXT(10) CONSTRAINT UX_T_Code UNIQUE, L LONG, D DOUBLE, C CURRENCY, Dt DATETIME, S TEXT(50), M MEMO, B LONGBINARY, Y YESNO, Sh SHORT, Bt BYTE, Sg SINGLE, G GUID)" },
        // NOT NULL (15)
        { "nn-long-accdb-ado", false, true, "CREATE TABLE T (n LONG NOT NULL)" },
        { "nn-long-accdb-dao", false, false, "CREATE TABLE T (n LONG NOT NULL)" },
        { "nn-long-mdb-ado", true, true, "CREATE TABLE T (n LONG NOT NULL)" },
        { "nn-long-mdb-dao", true, false, "CREATE TABLE T (n LONG NOT NULL)" },
        { "nn-memo-accdb-ado", false, true, "CREATE TABLE T (M MEMO NOT NULL)" },
        { "nn-memo-accdb-dao", false, false, "CREATE TABLE T (M MEMO NOT NULL)" },
        { "nn-memo-mdb-dao", true, false, "CREATE TABLE T (M MEMO NOT NULL)" },
        { "nn-pk-text-accdb-dao", false, false, "CREATE TABLE T (ID LONG CONSTRAINT PK PRIMARY KEY, K LONG, S TEXT(50) NOT NULL)" },
        { "nn-pk-text-mdb-dao", true, false, "CREATE TABLE T (ID LONG CONSTRAINT PK PRIMARY KEY, K LONG, S TEXT(50) NOT NULL)" },
        { "nn-text-accdb-ado", false, true, "CREATE TABLE T (S TEXT(50) NOT NULL)" },
        { "nn-text-accdb-dao", false, false, "CREATE TABLE T (S TEXT(50) NOT NULL)" },
        { "nn-text-mdb-dao", true, false, "CREATE TABLE T (S TEXT(50) NOT NULL)" },
        { "nn-two-cols-accdb-ado", false, true, "CREATE TABLE T (A LONG NOT NULL, B TEXT(50) NOT NULL)" },
        { "nn-two-cols-accdb-dao", false, false, "CREATE TABLE T (A LONG NOT NULL, B TEXT(50) NOT NULL)" },
        { "nn-two-cols-mdb-dao", true, false, "CREATE TABLE T (A LONG NOT NULL, B TEXT(50) NOT NULL)" },
        // COUNTER PK + MDB LONG PK (8)
        { "pk-counter-accdb-ado", false, true, "CREATE TABLE T (ID COUNTER CONSTRAINT PK PRIMARY KEY)" },
        { "pk-counter-accdb-dao", false, false, "CREATE TABLE T (ID COUNTER CONSTRAINT PK PRIMARY KEY)" },
        { "pk-counter-cols-accdb-ado", false, true, "CREATE TABLE T (ID COUNTER CONSTRAINT PK PRIMARY KEY, K LONG, S TEXT(50), D DOUBLE)" },
        { "pk-counter-cols-accdb-dao", false, false, "CREATE TABLE T (ID COUNTER CONSTRAINT PK PRIMARY KEY, K LONG, S TEXT(50), D DOUBLE)" },
        { "pk-counter-cols-mdb-dao", true, false, "CREATE TABLE T (ID COUNTER CONSTRAINT PK PRIMARY KEY, K LONG, S TEXT(50), D DOUBLE)" },
        { "pk-counter-mdb-ado", true, true, "CREATE TABLE T (ID COUNTER CONSTRAINT PK PRIMARY KEY)" },
        { "pk-counter-mdb-dao", true, false, "CREATE TABLE T (ID COUNTER CONSTRAINT PK PRIMARY KEY)" },
        { "pk-long-mdb-dao", true, false, "CREATE TABLE T (ID LONG CONSTRAINT PK PRIMARY KEY, K LONG, S TEXT(50))" },
    };

    [Theory]
    [MemberData(nameof(RQ34CreateTableSqlCases))]
    public void R_q34_ddl_sweep_create_table_executes_byte_exact(string question, bool isMdb, bool isAdo, string sql) =>
        AssertSqlCreateTableMatchesAce("r-q34-ddl-sweep", question, isMdb ? EmptyMdbSha : EmptyAccdbSha, sql, isAdo ? ActionErrorSource.Ado : ActionErrorSource.Database);

    [Theory]
    [InlineData("lv-sql-notnull-1", 1)]
    [InlineData("lv-sql-notnull-4", 4)]
    [InlineData("lv-sql-notnull-8", 8)]
    [InlineData("lv-sql-notnull-16", 16)]
    [InlineData("lv-sql-notnull-64", 64)]
    public void R_q15_lv_sql_notnull_executes_byte_exact(string question, int nameLength) =>
        AssertSqlCreateTableMatchesAce("r-q15-ddl-open", question, EmptyAccdbSha, $"CREATE TABLE T ({new string('n', nameLength)} LONG NOT NULL)", ActionErrorSource.Database);

    [Fact]
    public void R_q11_mdb_create_one_long_executes_byte_exact() =>
        AssertSqlCreateTableMatchesAce("r-q11-ddl-closure", "mdb-create-one-long", EmptyMdbSha, "CREATE TABLE T (n LONG)", ActionErrorSource.Database);

    private static void AssertSqlCreateTableMatchesAce(string card, string question, string fixtureSha, string sql, ActionErrorSource source)
    {
        Kept kept = Kept.Of(question, card);
        byte[] fixture = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(fixtureSha);
        byte[] ace = kept.AceImage(fixture);
        (ulong created, ulong updated) = AceDates(ace, "T");

        var timestamps = new Queue<ulong>([created, updated]);
        using var db = new WritableSqlFixture(fixture);
        db.DateBitsProvider = () => timestamps.Dequeue();

        ActionOutcome outcome = ActionExecutor.Execute(sql, db, source: source);
        Assert.Null(outcome.Failure);
        Assert.True(outcome.Succeeded);
        Assert.Equal(0, outcome.RecordsAffected);
        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        byte[] ours = db.Image.Snapshot();

        // When 2 NOT NULL columns spill MSysObjects.LvProp from step 1's inline blob to step 2's LVAL page,
        // ACE's vacated inline prefix on the MSysObjects data page holds an 8-byte ghost DateUpdate field
        // (deterministically live DateUpdate + 1 ULP across the retained nn-two-cols-* records).
        List<(long Page, int Start, int Length)>? clockSpans = null;
        if (question.StartsWith("nn-two-cols-", StringComparison.Ordinal))
        {
            PropertyMap firstMap = new(PropertySectionKind.ColumnValues, "A", [new StoredProperty("Required", 0x01, NativeTypes.Boolean, [0x01])]);
            byte[] firstBlob = PropertyBlob.Encode([firstMap]);
            CatalogSnapshot catalog = CatalogBootstrap.Open(db.Cache, D, db.PageCount, out _)!;
            CatalogEntry entry = catalog.Entries.Single(e => e.Name == "T" && e.ParentId == catalog.TablesContainer);
            using PagePin objPin = db.Cache.Pin(entry.Root.Page).Pin!;
            SlotView liveSlot = DataPages.CheckedSlot(objPin.Bytes, entry.Root.Row, D, out _)!.Value;
            int ghostStart = liveSlot.Start - firstBlob.Length;
            int dateUpdateOff = ghostStart + D.Row.FixedBase + catalog.ObjectTable.Columns.Single(c => c.Name == "DateUpdate").FixedOffset;
            ulong aceGhostDateUpdate = BitConverter.ToUInt64(ace, (int)(entry.Root.Page * (ulong)D.PageSize) + dateUpdateOff);
            TimeSpan delta = DateTime.FromOADate(BitConverter.UInt64BitsToDouble(aceGhostDateUpdate)) - DateTime.FromOADate(BitConverter.UInt64BitsToDouble(updated));
            Assert.True(Math.Abs(delta.TotalSeconds) < 5.0, $"{card}/{question}: ghost DateUpdate differed from live DateUpdate by {delta}");
            clockSpans = [(entry.Root.Page, dateUpdateOff, 8)];
        }

        AssertAsAce(kept, fixture, ours, clockSpans);
    }

    private static readonly string[] Cat1bIndexSql =
    [
        "CREATE UNIQUE INDEX ixPK ON TI (ID) WITH PRIMARY",
        "CREATE UNIQUE INDEX ixU ON TI (A)",
        "CREATE INDEX ixDesc ON TI (B DESC)",
        "CREATE INDEX ixMulti ON TI (A, B DESC)",
        "CREATE INDEX ixIgn ON TI (C) WITH IGNORE NULL",
        "CREATE INDEX ixDis ON TI (D) WITH DISALLOW NULL",
    ];

    private static readonly string[] Cat1bRowInserts =
    [
        "INSERT INTO TI (ID, A, B, C, D) VALUES (1, 'alpha', 10, 'x', 100)",
        "INSERT INTO TI (ID, A, B, C, D) VALUES (2, 'beta', 10, NULL, 200)",
        "INSERT INTO TI (ID, A, B, C, D) VALUES (3, 'gamma', 20, 'z', 300)",
    ];

    private static readonly string[] NonUqRowInserts =
    [
        "INSERT INTO T (ID, K, S) VALUES (1, 10, 'a')",
        "INSERT INTO T (ID, K, S) VALUES (2, 10, 'b')",
        "INSERT INTO T (ID, K, S) VALUES (3, 20, 'c')",
    ];

    private static readonly string[] UqRowInserts =
    [
        "INSERT INTO T (ID, K, S) VALUES (1, 20, 'beta')",
        "INSERT INTO T (ID, K, S) VALUES (2, 10, 'alpha')",
        "INSERT INTO T (ID, K, S) VALUES (3, 30, 'gamma')",
    ];

    /// <summary>
    /// All 20 CREATE INDEX / CREATE UNIQUE INDEX records of evidence/r-q34-ddl-sweep (13 ACCDB + 7 Jet 4 MDB)
    /// executed end-to-end through ActionExecutor.Execute.
    /// ACCDB (empty and populated, two-session and same-session) and empty MDB run from the empty database fixture;
    /// populated MDB starts from ACE's after-setup image because MDB DML INSERT page-0 commit counters are outside ddl2.
    /// </summary>
    public static TheoryData<string, bool, bool, bool, string, string[]?, string[]> RQ34CreateIndexSqlCases()
    {
        const string tiCreate = "CREATE TABLE TI (ID LONG, A TEXT(20), B LONG, C TEXT(10), D LONG)";
        const string tNoPk = "CREATE TABLE T (ID LONG, K LONG, S TEXT(20))";
        const string tWithPk20 = "CREATE TABLE T (ID LONG CONSTRAINT PK PRIMARY KEY, K LONG, S TEXT(20))";
        const string tWithPk50 = "CREATE TABLE T (ID LONG CONSTRAINT PK PRIMARY KEY, K LONG, S TEXT(50))";

        return new()
        {
            // Six-index chain (4)
            { "ix-cat1b-chain-accdb-dao", false, false, false, "TI", [tiCreate], Cat1bIndexSql },
            { "ix-cat1b-chain-mdb-dao", true, false, false, "TI", [tiCreate], Cat1bIndexSql },
            { "ix-cat1b-rows-chain-accdb-dao", false, false, false, "TI", [tiCreate, .. Cat1bRowInserts], Cat1bIndexSql },
            { "ix-cat1b-samesess-accdb-dao", false, false, true, "TI", [tiCreate], Cat1bIndexSql },
            // Non-unique index on populated tables (5)
            { "ix-nonuq-rows-nopk-accdb-ado", false, true, false, "T", [tNoPk, .. NonUqRowInserts], ["CREATE INDEX IX_K ON T (K)"] },
            { "ix-nonuq-rows-nopk-accdb-dao", false, false, false, "T", [tNoPk, .. NonUqRowInserts], ["CREATE INDEX IX_K ON T (K)"] },
            { "ix-nonuq-rows-nopk-mdb-dao", true, false, false, "T", null, ["CREATE INDEX IX_K ON T (K)"] },
            { "ix-nonuq-rows-withpk-accdb-dao", false, false, false, "T", [tWithPk20, .. NonUqRowInserts], ["CREATE INDEX IX_K ON T (K)"] },
            { "ix-nonuq-rows-withpk-mdb-dao", true, false, false, "T", null, ["CREATE INDEX IX_K ON T (K)"] },
            // Unique index on empty tables (6)
            { "uqix-empty-1col-accdb-ado", false, true, false, "T", [tWithPk50], ["CREATE UNIQUE INDEX UK ON T (K)"] },
            { "uqix-empty-1col-accdb-dao", false, false, false, "T", [tWithPk50], ["CREATE UNIQUE INDEX UK ON T (K)"] },
            { "uqix-empty-1col-mdb-dao", true, false, false, "T", [tWithPk50], ["CREATE UNIQUE INDEX UK ON T (K)"] },
            { "uqix-empty-2col-accdb-dao", false, false, false, "T", [tWithPk50], ["CREATE UNIQUE INDEX UK ON T (K, S)"] },
            { "uqix-empty-2col-mdb-dao", true, false, false, "T", [tWithPk50], ["CREATE UNIQUE INDEX UK ON T (K, S)"] },
            { "uqix-empty-samesess-accdb-dao", false, false, true, "T", [tWithPk50], ["CREATE UNIQUE INDEX UK ON T (K)"] },
            // Unique index on populated tables (5)
            { "uqix-rows-1col-accdb-ado", false, true, false, "T", [tWithPk50, .. UqRowInserts], ["CREATE UNIQUE INDEX UK ON T (K)"] },
            { "uqix-rows-1col-accdb-dao", false, false, false, "T", [tWithPk50, .. UqRowInserts], ["CREATE UNIQUE INDEX UK ON T (K)"] },
            { "uqix-rows-1col-mdb-dao", true, false, false, "T", null, ["CREATE UNIQUE INDEX UK ON T (K)"] },
            { "uqix-rows-2col-accdb-dao", false, false, false, "T", [tWithPk50, .. UqRowInserts], ["CREATE UNIQUE INDEX UK ON T (K, S)"] },
            { "uqix-rows-2col-mdb-dao", true, false, false, "T", null, ["CREATE UNIQUE INDEX UK ON T (K, S)"] },
        };
    }

    [Theory]
    [MemberData(nameof(RQ34CreateIndexSqlCases))]
    public void R_q34_ddl_sweep_create_index_executes_byte_exact(
        string question,
        bool isMdb,
        bool isAdo,
        bool sameSession,
        string tableName,
        string[]? setupSql,
        string[] indexSql)
    {
        Kept kept = Kept.Of(question, "r-q34-ddl-sweep");
        byte[] startImage = setupSql is null
            ? Kept.AfterSetupImage(question)
            : ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(isMdb ? EmptyMdbSha : EmptyAccdbSha);
        byte[] ace = kept.AceImage(startImage);
        (ulong created, ulong updated) = AceDates(ace, tableName);
        ActionErrorSource source = isAdo ? ActionErrorSource.Ado : ActionErrorSource.Database;

        byte[] ours;
        if (setupSql is null)
        {
            using var db = new WritableSqlFixture((byte[])startImage.Clone()) { DateBitsProvider = () => updated };
            foreach (string sql in indexSql)
            {
                ActionOutcome outcome = ActionExecutor.Execute(sql, db, source: source);
                Assert.True(outcome.Succeeded, $"{question} ({sql}): {outcome.Failure}");
                Assert.Equal(0, outcome.RecordsAffected);
            }
            if (db.Workspace.NeedsCloseCommit(db.Cache))
            {
                Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
            }
            ours = db.Image.Snapshot();
        }
        else if (sameSession)
        {
            var timestamps = new Queue<ulong>([created, created]);
            using var db = new WritableSqlFixture((byte[])startImage.Clone())
            {
                DateBitsProvider = () => timestamps.Count > 0 ? timestamps.Dequeue() : updated,
            };
            foreach (string sql in setupSql)
            {
                ActionOutcome outcome = ActionExecutor.Execute(sql, db, source: source);
                Assert.True(outcome.Succeeded, $"{question} setup ({sql}): {outcome.Failure}");
            }
            foreach (string sql in indexSql)
            {
                ActionOutcome outcome = ActionExecutor.Execute(sql, db, source: source);
                Assert.True(outcome.Succeeded, $"{question} ({sql}): {outcome.Failure}");
                Assert.Equal(0, outcome.RecordsAffected);
            }
            if (db.Workspace.NeedsCloseCommit(db.Cache))
            {
                Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
            }
            ours = db.Image.Snapshot();
        }
        else
        {
            byte[] afterSetup;
            using (var setupDb = new WritableSqlFixture((byte[])startImage.Clone()) { DateBitsProvider = () => created })
            {
                foreach (string sql in setupSql)
                {
                    ActionOutcome outcome = ActionExecutor.Execute(sql, setupDb, source: source);
                    Assert.True(outcome.Succeeded, $"{question} setup ({sql}): {outcome.Failure}");
                }
                if (setupDb.Workspace.NeedsCloseCommit(setupDb.Cache))
                {
                    Assert.Equal(MutationOpen.None, setupDb.Workspace.PublishCloseCommit(setupDb.Cache).Open);
                }
                afterSetup = setupDb.Image.Snapshot();
            }
            using var ddlDb = new WritableSqlFixture(afterSetup) { DateBitsProvider = () => updated };
            foreach (string sql in indexSql)
            {
                ActionOutcome outcome = ActionExecutor.Execute(sql, ddlDb, source: source);
                Assert.True(outcome.Succeeded, $"{question} ({sql}): {outcome.Failure}");
                Assert.Equal(0, outcome.RecordsAffected);
            }
            if (ddlDb.Workspace.NeedsCloseCommit(ddlDb.Cache))
            {
                Assert.Equal(MutationOpen.None, ddlDb.Workspace.PublishCloseCommit(ddlDb.Cache).Open);
            }
            ours = ddlDb.Image.Snapshot();
        }

        AssertAsAce(kept, startImage, ours);
    }

    [Fact]
    public void CreateIndex_sql_leaf_overflow_and_out_of_scope_ddl_refuse_by_name_without_writing()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE T (id LONG CONSTRAINT PK_T PRIMARY KEY, s TEXT(200))", db).Succeeded);
        // 30 distinct 184-char Text entries exceed one uncompressed 4096-byte index leaf page while staying well under the 255-commit counter limit.
        string pad = new('x', 180);
        for (int i = 1; i <= 30; i++)
        {
            ActionOutcome ins = ActionExecutor.Execute($"INSERT INTO T (id, s) VALUES ({i}, '{i:D4}{pad}')", db);
            Assert.True(ins.Succeeded, $"insert {i}: {ins.Failure}");
        }

        // W-05/growth-structural-closure: multi-leaf bulk CREATE INDEX and ALTER TABLE ADD CONSTRAINT UNIQUE now succeed.
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_S ON T (s)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("ALTER TABLE T ADD CONSTRAINT UX_S UNIQUE (s)", db).Succeeded);

        byte[] before = db.Image.Snapshot();
        // out-of-scope DDL forms stay refused by name (or ACE 3289 for DAO CHECK) without writing.
        // Shared depth-0 empty & populated ADO DROP CONSTRAINT on PK/UNIQUE/FK is recorded in r-q107 & evidence/r-q128-ddl-targeted/drop-constraint-ado-*;
        // ADO DROP CONSTRAINT on a non-PK/non-UNIQUE plain index stays refused in SchemaWriter.
        AssertNotModelled(db, "ALTER TABLE T DROP CONSTRAINT IX_S", "NotModelled.SchemaWriter", ActionErrorSource.Ado);
        // Populated self-referencing ALTER TABLE FK reaches SchemaWriter and refuses by name (only empty SelfB is recorded in 354891b4ce.a1).
        AssertNotModelled(db, "ALTER TABLE T ADD CONSTRAINT FK_T FOREIGN KEY (id) REFERENCES T (id)", "NotModelled.SchemaWriter");
        AssertAceError(db, "CREATE TABLE Ck (n LONG, CONSTRAINT CK_N CHECK (n > 0))", 3289);
        AssertAceError(db, "ALTER TABLE T ADD CONSTRAINT CK_N CHECK (id > 0)", 3289);
        AssertAceError(db, "CREATE TABLE Ck (n LONG CHECK (n > 0))", 3292, ActionErrorSource.Ado);
        AssertAceError(db, "CREATE TABLE TC (ID INTEGER, W INTEGER CHECK (W > 0))", 3292, ActionErrorSource.Ado);
        // evidence/r-q106-ready-gate/ddl-check-constraints-and-syntax-accdb-mdb (09167f3967.a1 calls 27, 189):
        // named column-level CHECK in ADO CREATE TABLE fails ACE 3292; unnamed table-level CHECK without PK reaches SchemaWriter and refuses by name.
        AssertNotModelled(db, "CREATE TABLE Ck (n LONG, CONSTRAINT CK_N CHECK (n > 0))", "NotModelled.SchemaWriter", ActionErrorSource.Ado);
        AssertAceError(db, "CREATE TABLE Ck (n LONG CONSTRAINT CK_N CHECK (n > 0))", 3292, ActionErrorSource.Ado);
        AssertNotModelled(db, "CREATE TABLE Ck (n LONG, CHECK (n > 0))", "NotModelled.SchemaWriter", ActionErrorSource.Ado);
        AssertNotModelled(db, "CREATE TABLE Fk (id LONG PRIMARY KEY, n LONG REFERENCES T (id))", "NotModelled.DdlForeignKey");
        Assert.Equal(before, db.Image.Snapshot());

        // Finding 4c: WITH IGNORE NULL on a populated table whose indexed column is NULL in every row (0 entries) refuses without writing.
        Assert.True(ActionExecutor.Execute("CREATE TABLE AllNull (id LONG CONSTRAINT PK_AN PRIMARY KEY, k LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO AllNull (id, k) VALUES (1, NULL)", db).Succeeded);
        byte[] beforeAllNull = db.Image.Snapshot();
        AssertNotModelled(db, "CREATE INDEX IX_AN ON AllNull (k) WITH IGNORE NULL", "NotModelled.SchemaAccept.Publication");
        Assert.Equal(beforeAllNull, db.Image.Snapshot());
    }

    /// <summary>All 4 CREATE TABLE UNIQUE records of evidence/r-q34-ddl-sweep (uq-*).</summary>
    public static TheoryData<string, bool, bool, string> RQ34CreateTableUniqueSqlCases() => new()
    {
        { "uq-col-accdb-ado", false, true, "CREATE TABLE T (ID LONG CONSTRAINT PK PRIMARY KEY, K LONG CONSTRAINT UQ_K UNIQUE)" },
        { "uq-col-accdb-dao", false, false, "CREATE TABLE T (ID LONG CONSTRAINT PK PRIMARY KEY, K LONG CONSTRAINT UQ_K UNIQUE)" },
        { "uq-col-mdb-dao", true, false, "CREATE TABLE T (ID LONG CONSTRAINT PK PRIMARY KEY, K LONG CONSTRAINT UQ_K UNIQUE)" },
        { "uq-table-2col-accdb-dao", false, false, "CREATE TABLE T (ID LONG CONSTRAINT PK PRIMARY KEY, K LONG, S TEXT(50), CONSTRAINT UQ_KS UNIQUE (K, S))" },
    };

    [Theory]
    [MemberData(nameof(RQ34CreateTableUniqueSqlCases))]
    public void R_q34_ddl_sweep_create_table_unique_sql_matches_ACE_pages(string question, bool isMdb, bool isAdo, string sql)
    {
        Kept kept = Kept.Of(question, "r-q34-ddl-sweep");
        byte[] startImage = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(isMdb ? EmptyMdbSha : EmptyAccdbSha);
        byte[] ace = kept.AceImage(startImage);
        (ulong created, ulong updated) = AceDates(ace, "T");

        var timestamps = new Queue<ulong>([created, updated]);
        using var db = new WritableSqlFixture((byte[])startImage.Clone())
        {
            DateBitsProvider = () => timestamps.Count > 0 ? timestamps.Dequeue() : updated,
        };
        ActionOutcome outcome = ActionExecutor.Execute(sql, db, source: isAdo ? ActionErrorSource.Ado : ActionErrorSource.Database);
        Assert.True(outcome.Succeeded, $"{question}: {outcome.Failure}");
        Assert.Equal(0, outcome.RecordsAffected);
        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        }
        AssertAsAce(kept, startImage, db.Image.Snapshot());
    }

    /// <summary>All 15 succeeding ALTER TABLE ADD CONSTRAINT (UNIQUE, PRIMARY KEY, CHECK) records of evidence/r-q34-ddl-sweep.</summary>
    public static TheoryData<string, bool, string> RQ34AlterConstraintSqlCases() => new()
    {
        { "alt-uq-empty-accdb-ado", true, "ALTER TABLE T ADD CONSTRAINT UQ_V UNIQUE (V)" },
        { "alt-uq-empty-accdb-dao", false, "ALTER TABLE T ADD CONSTRAINT UQ_V UNIQUE (V)" },
        { "alt-uq-empty-mdb-dao", false, "ALTER TABLE T ADD CONSTRAINT UQ_V UNIQUE (V)" },
        { "alt-uq-rows-accdb-dao", false, "ALTER TABLE T ADD CONSTRAINT UQ_V UNIQUE (V)" },
        { "alt-uq-rows-mdb-dao", false, "ALTER TABLE T ADD CONSTRAINT UQ_V UNIQUE (V)" },
        { "alt-pk-empty-accdb-ado", true, "ALTER TABLE T ADD CONSTRAINT PK_T PRIMARY KEY (ID)" },
        { "alt-pk-empty-accdb-dao", false, "ALTER TABLE T ADD CONSTRAINT PK_T PRIMARY KEY (ID)" },
        { "alt-pk-empty-mdb-dao", false, "ALTER TABLE T ADD CONSTRAINT PK_T PRIMARY KEY (ID)" },
        { "alt-pk-rows-accdb-dao", false, "ALTER TABLE T ADD CONSTRAINT PK_T PRIMARY KEY (ID)" },
        { "alt-pk-rows-mdb-dao", false, "ALTER TABLE T ADD CONSTRAINT PK_T PRIMARY KEY (ID)" },
        { "alt-check-empty-accdb-ado", true, "ALTER TABLE T ADD CONSTRAINT CK_V CHECK (V >= 0)" },
        { "alt-check-empty-mdb-ado", true, "ALTER TABLE T ADD CONSTRAINT CK_V CHECK (V >= 0)" },
        { "alt-check-rows-accdb-ado", true, "ALTER TABLE T ADD CONSTRAINT CK_V CHECK (V >= 0)" },
        { "alt-check-rows-mdb-ado", true, "ALTER TABLE T ADD CONSTRAINT CK_V CHECK (V >= 0)" },
        { "alt-check-two-accdb-ado", true, "ALTER TABLE T ADD CONSTRAINT CK_B CHECK (V <= 100)" },
        { "alt-fk-empty-accdb-dao", false, "ALTER TABLE T ADD CONSTRAINT FK_T_P FOREIGN KEY (K) REFERENCES P(ID)" },
        { "alt-fk-empty-mdb-dao", false, "ALTER TABLE T ADD CONSTRAINT FK_T_P FOREIGN KEY (K) REFERENCES P(ID)" },
        { "alt-fk-rows-accdb-dao", false, "ALTER TABLE T ADD CONSTRAINT FK_T_P FOREIGN KEY (K) REFERENCES P(ID)" },
    };

    [Theory]
    [MemberData(nameof(RQ34AlterConstraintSqlCases))]
    public void R_q34_ddl_sweep_alter_table_add_constraint_sql_matches_ACE_pages(string question, bool isAdo, string sql)
    {
        Kept kept = Kept.Of(question, "r-q34-ddl-sweep");
        byte[] startImage = Kept.AfterSetupImage(question);
        byte[] ace = kept.AceImage(startImage);
        (_, ulong updated) = AceDates(ace, "T");

        using var db = new WritableSqlFixture((byte[])startImage.Clone()) { DateBitsProvider = () => updated };
        ActionOutcome outcome = ActionExecutor.Execute(sql, db, source: isAdo ? ActionErrorSource.Ado : ActionErrorSource.Database);
        Assert.True(outcome.Succeeded, $"{question} ({sql}): {outcome.Failure}");
        Assert.Equal(0, outcome.RecordsAffected);
        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        }
        IReadOnlyList<(long Page, int Start, int Length)>? clockSpans = question.StartsWith("alt-fk-", StringComparison.Ordinal)
            ? ForeignKeyClockSpans(db, ace, "P", "T", "FK_T_P", updated)
            : null;
        AssertAsAce(kept, startImage, db.Image.Snapshot(), clockSpans);
    }

    /// <summary>All 9 succeeding CREATE TABLE FOREIGN KEY records of evidence/r-q34-ddl-sweep (fk-*).</summary>
    public static TheoryData<string, bool, string> RQ34CreateTableForeignKeySqlCases() => new()
    {
        { "fk-inline-accdb-dao", false, "CREATE TABLE T (ID LONG CONSTRAINT PK PRIMARY KEY, K LONG CONSTRAINT FK_T_P REFERENCES P(ID), S TEXT(50))" },
        { "fk-inline-accdb-ado", true, "CREATE TABLE T (ID LONG CONSTRAINT PK PRIMARY KEY, K LONG CONSTRAINT FK_T_P REFERENCES P(ID), S TEXT(50))" },
        { "fk-inline-mdb-dao", false, "CREATE TABLE T (ID LONG CONSTRAINT PK PRIMARY KEY, K LONG CONSTRAINT FK_T_P REFERENCES P(ID), S TEXT(50))" },
        { "fk-inline-mdb-ado", true, "CREATE TABLE T (ID LONG CONSTRAINT PK PRIMARY KEY, K LONG CONSTRAINT FK_T_P REFERENCES P(ID), S TEXT(50))" },
        { "fk-table-1col-accdb-dao", false, "CREATE TABLE T (ID LONG CONSTRAINT PK PRIMARY KEY, K LONG, CONSTRAINT FK_T_P FOREIGN KEY (K) REFERENCES P(ID))" },
        { "fk-table-1col-mdb-dao", false, "CREATE TABLE T (ID LONG CONSTRAINT PK PRIMARY KEY, K LONG, CONSTRAINT FK_T_P FOREIGN KEY (K) REFERENCES P(ID))" },
        { "fk-table-2col-accdb-dao", false, "CREATE TABLE T (ID LONG CONSTRAINT PK PRIMARY KEY, P1 LONG, P2 LONG, CONSTRAINT FK_T_P FOREIGN KEY (P1, P2) REFERENCES P(ID1, ID2))" },
        { "fk-cascade-accdb-ado", true, "CREATE TABLE T (ID LONG CONSTRAINT PK PRIMARY KEY, K LONG, CONSTRAINT FK_T_P FOREIGN KEY (K) REFERENCES P(ID) ON DELETE CASCADE)" },
        { "fk-cascade-mdb-ado", true, "CREATE TABLE T (ID LONG CONSTRAINT PK PRIMARY KEY, K LONG, CONSTRAINT FK_T_P FOREIGN KEY (K) REFERENCES P(ID) ON DELETE CASCADE)" },
    };

    [Theory]
    [MemberData(nameof(RQ34CreateTableForeignKeySqlCases))]
    public void R_q34_ddl_sweep_create_table_foreign_key_sql_matches_ACE_pages(string question, bool isAdo, string sql)
    {
        Kept kept = Kept.Of(question, "r-q34-ddl-sweep");
        byte[] startImage = Kept.AfterSetupImage(question);
        byte[] ace = kept.AceImage(startImage);
        (ulong created, _) = AceDates(ace, "T");

        using var db = new WritableSqlFixture((byte[])startImage.Clone()) { DateBitsProvider = () => created };
        ActionOutcome outcome = ActionExecutor.Execute(sql, db, source: isAdo ? ActionErrorSource.Ado : ActionErrorSource.Database);
        Assert.True(outcome.Succeeded, $"{question} ({sql}): {outcome.Failure}");
        Assert.Equal(0, outcome.RecordsAffected);
        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        }
        IReadOnlyList<(long Page, int Start, int Length)> clockSpans = ForeignKeyClockSpans(db, ace, "P", "T", "FK_T_P", created);
        AssertAsAce(kept, startImage, db.Image.Snapshot(), clockSpans);
    }

    private static List<(long Page, int Start, int Length)> ForeignKeyClockSpans(
        WritableSqlFixture db,
        byte[] ace,
        string parentTableName,
        string childTableName,
        string relationshipName,
        ulong referenceDateBits)
    {
        CatalogSnapshot cat = CatalogBootstrap.Open(db.Cache, D, db.PageCount, out CatalogFailure? catFail)!;
        Assert.Null(catFail);
        int dateCreateFixed = D.Row.FixedBase + cat.ObjectTable.Columns.Single(c => c.Name == "DateCreate").FixedOffset;
        int dateUpdateFixed = D.Row.FixedBase + cat.ObjectTable.Columns.Single(c => c.Name == "DateUpdate").FixedOffset;
        DateTime refTime = DateTime.FromOADate(BitConverter.UInt64BitsToDouble(referenceDateBits));

        List<(long Page, int Start, int Length)> spans = [];
        void AddDateSpan(CatalogEntry entry, int colFixedOffset)
        {
            using PagePin pin = db.Cache.Pin(entry.Root.Page).Pin!;
            SlotView slot = DataPages.CheckedSlot(pin.Bytes, entry.Root.Row, D, out _)!.Value;
            int off = slot.Start + colFixedOffset;
            ulong aceBits = BitConverter.ToUInt64(ace, (int)(entry.Root.Page * (ulong)D.PageSize) + off);
            TimeSpan delta = DateTime.FromOADate(BitConverter.UInt64BitsToDouble(aceBits)) - refTime;
            Assert.True(Math.Abs(delta.TotalSeconds) < 5.0, $"MSysObjects '{entry.Name}' timestamp differed by {delta}");
            spans.Add((entry.Root.Page, off, 8));
        }

        CatalogEntry parentEntry = cat.Entries.Single(e => e.Name == parentTableName && e.ParentId == cat.TablesContainer);
        CatalogEntry childEntry = cat.Entries.Single(e => e.Name == childTableName && e.ParentId == cat.TablesContainer);
        CatalogEntry relEntry = cat.Entries.Single(e => e.Name == relationshipName && e.Type == 8);
        AddDateSpan(parentEntry, dateUpdateFixed);
        AddDateSpan(childEntry, dateUpdateFixed);
        AddDateSpan(relEntry, dateCreateFixed);
        AddDateSpan(relEntry, dateUpdateFixed);
        return spans;
    }

    [Theory]
    [InlineData("fk-cascade-accdb-dao")]
    [InlineData("fk-cascade-mdb-dao")]
    public void R_q34_ddl_sweep_create_table_fk_cascade_dao_fails_3289_and_writes_nothing(string question)
    {
        Kept kept = Kept.Of(question, "r-q34-ddl-sweep");
        byte[] startImage = Kept.AfterSetupImage(question);

        using var db = new WritableSqlFixture((byte[])startImage.Clone());
        AssertAceError(db, "CREATE TABLE T (ID LONG CONSTRAINT PK PRIMARY KEY, K LONG, CONSTRAINT FK_T_P FOREIGN KEY (K) REFERENCES P(ID) ON DELETE CASCADE)", 3289, ActionErrorSource.Database);
        Assert.False(db.Workspace.NeedsCloseCommit(db.Cache));
        byte[] after = db.Image.Snapshot();
        Assert.Equal(startImage, after);
        AssertAsAce(kept, startImage, after);
    }

    [Fact]
    public void ForeignKey_and_ado_unnamed_inline_check_sql_enforcement_and_refusals()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE P (ID LONG CONSTRAINT PKP PRIMARY KEY)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO P (ID) VALUES (10)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE C (ID LONG CONSTRAINT PKC PRIMARY KEY, K LONG, CONSTRAINT FK_C_P FOREIGN KEY (K) REFERENCES P(ID) ON DELETE CASCADE)", db, source: ActionErrorSource.Ado).Succeeded);

        // Referential integrity is live after DDL: valid child row succeeds, orphan fails 3201, parent delete cascades.
        Assert.True(ActionExecutor.Execute("INSERT INTO C (ID, K) VALUES (1, 10)", db, options: 128).Succeeded);
        AssertAceError(db, "INSERT INTO C (ID, K) VALUES (2, 99)", 3201, options: 128);
        ActionOutcome delParent = ActionExecutor.Execute("DELETE FROM P WHERE ID = 10", db, options: 128);
        Assert.True(delParent.Succeeded, $"{delParent.Failure}");
        Assert.Equal(1, delParent.RecordsAffected);
        Assert.Equal(0u, db.Table("C")!.RowCount);

        // Unnamed inline CHECK in CREATE TABLE: ADO fails ACE 3292 ("Syntax error in field definition.", ii11-ado-check-constraint seq 23);
        // DAO fails ACE 3290 ("Syntax error in CREATE TABLE statement."). Both write 0 bytes.
        byte[] beforeErrors = db.Image.Snapshot();
        ActionOutcome adoCheck3292 = ActionExecutor.Execute("CREATE TABLE TC (ID INTEGER, W INTEGER CHECK (W > 0))", db, source: ActionErrorSource.Ado);
        Assert.False(adoCheck3292.Succeeded);
        Assert.NotNull(adoCheck3292.Failure);
        Assert.False(adoCheck3292.Failure!.IsNotModelled);
        Assert.Equal(3292, adoCheck3292.Failure.Number);
        Assert.Equal(SqlMessages.FieldDefinitionSyntaxError, adoCheck3292.Failure.Message);
        AssertAceError(db, "CREATE TABLE TC (ID INTEGER, W INTEGER CHECK (W > 0))", 3290, ActionErrorSource.Database);

        // Unrecorded FK actions: DAO fails 3289; ADO refuses by name (NotModelled.DdlForeignKeyAction).
        // ON DELETE CASCADE, standalone ON UPDATE CASCADE, and BOTH are now recorded in r-q50 & evidence/r-q128-ddl-targeted/fk-create-and-alter-ado-*.
        foreach (string action in new[] { "ON DELETE SET NULL", "ON DELETE NO ACTION", "ON DELETE SET DEFAULT", "ON DELETE RESTRICT" })
        {
            string sql = $"CREATE TABLE BadAct (ID LONG CONSTRAINT PKB PRIMARY KEY, K LONG, CONSTRAINT FK_B FOREIGN KEY (K) REFERENCES P(ID) {action})";
            AssertAceError(db, sql, 3289, ActionErrorSource.Database);
            AssertNotModelled(db, sql, "NotModelled.DdlForeignKeyAction", ActionErrorSource.Ado);
        }
        Assert.Equal(beforeErrors, db.Image.Snapshot());

        // Unrecorded ALTER TABLE FK shapes (ON DELETE SET NULL, unnamed ALTER FK, 1-to-1 PK/UNIQUE-overlapping FK,
        // Counter child FK, held parent table) refuse by name without writing.
        Assert.True(ActionExecutor.Execute("CREATE TABLE P2 (ID LONG CONSTRAINT PKP2 PRIMARY KEY)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE T2 (ID LONG CONSTRAINT PKT2 PRIMARY KEY, K LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE TAuto (ID COUNTER CONSTRAINT PKTA PRIMARY KEY, K LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE TUq (ID LONG CONSTRAINT PKTU PRIMARY KEY, U LONG CONSTRAINT UQ_TU UNIQUE)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO T2 (ID, K) VALUES (1, 999)", db).Succeeded);
        byte[] beforeRefusals = db.Image.Snapshot();

        AssertNotModelled(db, "ALTER TABLE T2 ADD CONSTRAINT FK_T2_SN FOREIGN KEY (K) REFERENCES P2(ID) ON DELETE SET NULL", "NotModelled.DdlForeignKeyAction", ActionErrorSource.Ado);
        AssertNotModelled(db, "ALTER TABLE T2 ADD FOREIGN KEY (K) REFERENCES P2(ID)", "NotModelled.DdlUnnamedConstraint", ActionErrorSource.Ado);
        // 1-to-1 PK-overlapping orphan FK (FK_T2_PK on ID) is not recorded by r-q100 (calls 155, 316 record non-PK-overlapping Long FK) -> stays refused by name.
        AssertNotModelled(db, "ALTER TABLE T2 ADD CONSTRAINT FK_T2_PK FOREIGN KEY (ID) REFERENCES P2(ID)", "NotModelled.SchemaWriter");
        AssertNotModelled(db, "ALTER TABLE TAuto ADD CONSTRAINT FK_TA_ID FOREIGN KEY (ID) REFERENCES P2(ID)", "NotModelled.DdlForeignKey");
        var lockedParent = new LockedTableDatabase(db, "P2");
        AssertNotModelled(lockedParent, "CREATE TABLE CHeld (ID LONG CONSTRAINT PKCH PRIMARY KEY, K LONG CONSTRAINT FK_CH REFERENCES P2(ID))", "NotModelled.DdlTableInUsePrecedence");
        AssertNotModelled(lockedParent, "ALTER TABLE T2 ADD CONSTRAINT FK_T2_HELD FOREIGN KEY (K) REFERENCES P2(ID)", "NotModelled.DdlTableInUsePrecedence");
        AssertNotModelled(db, "CREATE TABLE OneToOne (ID LONG CONSTRAINT PK_O PRIMARY KEY, CONSTRAINT FK_O FOREIGN KEY (ID) REFERENCES P2(ID))", "NotModelled.SchemaWriter");
        AssertNotModelled(db, "ALTER TABLE TUq ADD CONSTRAINT FK_TU_U FOREIGN KEY (U) REFERENCES P2(ID)", "NotModelled.SchemaWriter");
        // Second FK referencing the same parent P is now recorded in evidence/r-q54-excl-ddl-ix-cmd/second-fk-negid-and-lvalchild-accdb and second-fk-negid-and-lvalchild-mdb.
        AssertAceError(db, "ALTER TABLE T2 ADD CONSTRAINT FK_T2_P2 FOREIGN KEY (K) REFERENCES P2(ID)", 3379);
        // Shared depth-0 ADO DROP CONSTRAINT on FK is now recorded in evidence/r-q107-ready-gate/ddl-alter-column-and-constraint-edges-accdb-mdb (12d4695c51.a1);
        // held parent table refuses DROP CONSTRAINT FK by name before rewriting the parent TableDef.
        var lockedFkParent = new LockedTableDatabase(db, "P");
        AssertNotModelled(lockedFkParent, "ALTER TABLE C DROP CONSTRAINT FK_C_P", "NotModelled.DdlTableInUsePrecedence");
        Assert.Equal(beforeRefusals, db.Image.Snapshot());

        // evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr (354891b4ce.a1 calls 113-137):
        // SQL DDL CREATE TABLE / ALTER TABLE self-referencing FK and ALTER TABLE 1-to-1 FK overlapping PK now succeed.
        Assert.True(ActionExecutor.Execute("CREATE TABLE OneC (ID LONG CONSTRAINT PK_OC PRIMARY KEY)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("ALTER TABLE OneC ADD CONSTRAINT FK_OC FOREIGN KEY (ID) REFERENCES P2(ID)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE SelfT (ID LONG CONSTRAINT PKS PRIMARY KEY, K LONG CONSTRAINT FK_SELF REFERENCES SelfT(ID))", db).Succeeded);

        // DAO DROP CONSTRAINT on FK succeeds and removes the relationship (r-q44/dropcon-fk-accdb-dao).
        ActionOutcome dropFk = ActionExecutor.Execute("ALTER TABLE C DROP CONSTRAINT FK_C_P", db);
        Assert.True(dropFk.Succeeded, $"DROP CONSTRAINT FK_C_P failed: {dropFk.Failure}");
        Assert.True(ActionExecutor.Execute("INSERT INTO C (ID, K) VALUES (99, 999)", db).Succeeded);
    }

    [Fact]
    public void R_q34_ddl_sweep_alter_table_check_dao_fails_3289_and_writes_nothing()
    {
        Kept kept = Kept.Of("alt-check-empty-accdb-dao", "r-q34-ddl-sweep");
        byte[] startImage = Kept.AfterSetupImage("alt-check-empty-accdb-dao");

        using var db = new WritableSqlFixture((byte[])startImage.Clone());
        AssertAceError(db, "ALTER TABLE T ADD CONSTRAINT CK_V CHECK (V >= 0)", 3289, ActionErrorSource.Database);
        Assert.False(db.Workspace.NeedsCloseCommit(db.Cache));
        byte[] after = db.Image.Snapshot();
        Assert.Equal(startImage, after);
        AssertAsAce(kept, startImage, after);
    }

    [Fact]
    public void Alter_table_add_check_constraint_via_ado_is_enforced_and_refuses_unrecorded_shapes()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V LONG, S TEXT(20))", db, source: ActionErrorSource.Ado).Succeeded);
        Assert.True(ActionExecutor.Execute("ALTER TABLE T ADD CONSTRAINT CK_MIN CHECK (V >= 0)", db, source: ActionErrorSource.Ado).Succeeded);

        // Valid values (positive, zero, NULL) succeed; violating value fails ACE 3317 under dbFailOnError (128).
        Assert.True(ActionExecutor.Execute("INSERT INTO T (ID, V) VALUES (1, 10)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO T (ID, V) VALUES (2, 0)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO T (ID, V) VALUES (3, NULL)", db).Succeeded);
        AssertAceError(db, "INSERT INTO T (ID, V) VALUES (4, -1)", 3317, options: 128);

        // Adding a second CHECK constraint over an existing violating row (ID=1 has V=10; r-q-cat-txn-lock/ii11-ado-check-constraint)
        // succeeds, leaves the existing row stored, and enforces both CHECKs on later writes.
        Assert.True(ActionExecutor.Execute("ALTER TABLE T ADD CONSTRAINT CK_MAX CHECK (V < 5)", db, source: ActionErrorSource.Ado).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO T (ID, V) VALUES (5, 4)", db).Succeeded);
        AssertAceError(db, "INSERT INTO T (ID, V) VALUES (6, 5)", 3317, options: 128);

        // Unrecorded CHECK neighbours refuse by name without writing.
        byte[] beforeRefusals = db.Image.Snapshot();
        AssertNotModelled(db, "ALTER TABLE T ADD CHECK (V > 0)", "NotModelled.DdlUnnamedCheckConstraint", ActionErrorSource.Ado);
        AssertNotModelled(db, "ALTER TABLE T ADD CONSTRAINT CK_COMP CHECK (V > 0 AND V < 10)", "NotModelled.DdlCheckExpression", ActionErrorSource.Ado);
        AssertNotModelled(db, "ALTER TABLE T ADD CONSTRAINT CK_MISS CHECK (Nope > 0)", "NotModelled.DdlCheckUnknownColumn", ActionErrorSource.Ado);
        AssertNotModelled(db, "ALTER TABLE T ADD CONSTRAINT CK_TEQ CHECK (S = 'x')", "NotModelled.DdlCheckExpression", ActionErrorSource.Ado);
        AssertNotModelled(db, "ALTER TABLE T ADD CONSTRAINT CK_TLEAD CHECK (S <> ' x')", "NotModelled.DdlCheckExpression", ActionErrorSource.Ado);
        AssertNotModelled(db, "ALTER TABLE T ADD CONSTRAINT CK_TNBSP CHECK (S <> 'x\u00A0')", "NotModelled.DdlCheckExpression", ActionErrorSource.Ado);
        AssertNotModelled(db, "ALTER TABLE T ADD CONSTRAINT CK_NLHS CHECK (-3 < V)", "NotModelled.DdlCheckExpression", ActionErrorSource.Ado);
        Assert.Equal(beforeRefusals, db.Image.Snapshot());

        // CHECK on a table whose LvProp already holds column NOT NULL property refuses by name without writing.
        Assert.True(ActionExecutor.Execute("CREATE TABLE WithNn (ID LONG, V LONG NOT NULL)", db, source: ActionErrorSource.Ado).Succeeded);
        byte[] beforeNnCheck = db.Image.Snapshot();
        AssertNotModelled(db, "ALTER TABLE WithNn ADD CONSTRAINT CK_V CHECK (V >= 0)", "NotModelled.SchemaWriter", ActionErrorSource.Ado);
        Assert.Equal(beforeNnCheck, db.Image.Snapshot());
    }

    private sealed class AlternateSortDatabase(WritableSqlFixture inner, uint lcid, CalcDb.Values.Scalar.TextCollation? databaseOrder) : ISqlActionDatabase
    {
        public CalcDb.Values.Scalar.ExpressionContext Context { get; } =
            new(lcid, CalcDb.Values.Scalar.TextCompareMode.Database, databaseOrder, CalcDb.Values.Scalar.ExpressionUse.Query, inner.Context.TextOrder);
        public bool ReadOnly => inner.ReadOnly;
        public CalcDb.Isam.Transactions.TransactionCoordinator Workspace => inner.Workspace;
        public TableDefinition? Table(string name) => inner.Table(name);
        public bool IsQuery(string name) => inner.IsQuery(name);
        public CalcDb.Isam.RowReader? OpenRows(TableDefinition table, out string? failure) => inner.OpenRows(table, out failure);
        public CalcDb.Isam.IndexNavigator? OpenIndex(TableDefinition table, PhysicalIndex index, out string? failure) => inner.OpenIndex(table, index, out failure);
        public CalcDb.Isam.Edit.TableEditContext? EditContext(string tableName, out string? failure) => inner.EditContext(tableName, out failure);
        public CalcDb.Isam.TableCursor? OpenCursor(TableDefinition table, out string? failure) => inner.OpenCursor(table, out failure);
    }

    private static void AssertAceError(ISqlActionDatabase db, string sql, int expectedNumber, ActionErrorSource source = ActionErrorSource.Database, int options = 0)
    {
        ActionOutcome outcome = ActionExecutor.Execute(sql, db, options: options, source: source);
        Assert.False(outcome.Succeeded, $"Expected ACE error {expectedNumber}, but succeeded.");
        Assert.NotNull(outcome.Failure);
        Assert.False(outcome.Failure!.IsNotModelled, $"Expected ACE error {expectedNumber}, got {outcome.Failure}");
        Assert.Equal(expectedNumber, outcome.Failure.Number);
    }

    private static void AssertNotModelled(ISqlActionDatabase db, string sql, string expectedName, ActionErrorSource source = ActionErrorSource.Database)
    {
        ActionOutcome outcome = ActionExecutor.Execute(sql, db, source: source);
        Assert.False(outcome.Succeeded, $"Expected {expectedName}, but succeeded.");
        Assert.NotNull(outcome.Failure);
        Assert.True(outcome.Failure!.IsNotModelled, $"Expected {expectedName}, got {outcome.Failure}");
        Assert.Equal(expectedName, outcome.Failure.NotModelled);
    }

    private sealed record Kept(IReadOnlyList<(long Offset, byte[] Bytes)> Reads, long Length, string[]? PageHashes, string? FileSha256)
    {
        public static Kept Of(string question, string card = "r-q11-ddl-closure", bool requireReads = true)
        {
            string folder = Path.Combine(SqlFixture.Root(), "evidence", card, question);
            string record = Directory.GetFiles(folder, "*.a1.json").Single();
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(record));
            List<(long, byte[])> reads = [];
            long length = -1;
            string[]? pageHashes = null;
            string? fileSha256 = null;
            Walk(doc.RootElement, reads, ref length, ref pageHashes, ref fileSha256);
            Assert.True(length > 0 && (!requireReads || reads.Count > 0), $"{card}/{question}: the record keeps no pages");
            return new Kept(reads, length, pageHashes, fileSha256);
        }

        private static void Walk(JsonElement e, List<(long, byte[])> reads, ref long length, ref string[]? pageHashes, ref string? fileSha256)
        {
            if (e.ValueKind == JsonValueKind.Object)
            {
                if (e.TryGetProperty("op", out JsonElement op) && op.ValueKind == JsonValueKind.String && op.GetString() == "read"
                    && e.TryGetProperty("bytes", out JsonElement bytes) && e.TryGetProperty("offset", out JsonElement offset))
                {
                    byte[] data = Convert.FromHexString(bytes.GetString()!);
                    if (data.Length > 0)
                    {
                        reads.Add((offset.GetInt64(), data));
                    }
                }
                if (e.TryGetProperty("label", out JsonElement label) && label.GetString() is "after-close" or "after-ddl" && e.TryGetProperty("files", out JsonElement files))
                {
                    JsonElement f0 = files[0];
                    length = f0.GetProperty("length").GetInt64();
                    if (f0.TryGetProperty("sha256", out JsonElement sha) && sha.ValueKind == JsonValueKind.String)
                    {
                        fileSha256 = sha.GetString();
                    }
                    if (f0.TryGetProperty("pageHashes", out JsonElement ph) && ph.ValueKind == JsonValueKind.Array)
                    {
                        pageHashes = [.. ph.EnumerateArray().Select(h => h.GetString()!)];
                    }
                }
                foreach (JsonProperty p in e.EnumerateObject())
                {
                    Walk(p.Value, reads, ref length, ref pageHashes, ref fileSha256);
                }
            }
            else if (e.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement x in e.EnumerateArray())
                {
                    Walk(x, reads, ref length, ref pageHashes, ref fileSha256);
                }
            }
        }

        public IEnumerable<long> Pages => Reads.SelectMany(r => Enumerable.Range(0, r.Bytes.Length / D.PageSize).Select(i => (r.Offset / D.PageSize) + i));

        public byte[] AceImage(byte[] fixture)
        {
            byte[] image = new byte[Length];
            fixture.AsSpan(0, (int)Math.Min(fixture.Length, Length)).CopyTo(image);
            foreach ((long offset, byte[] bytes) in Reads)
            {
                bytes.CopyTo(image.AsSpan((int)offset));
            }
            return image;
        }

        public static byte[] AfterSetupImage(string question, string card = "r-q34-ddl-sweep")
        {
            string folder = Path.Combine(SqlFixture.Root(), "evidence", card, question);
            string record = Directory.GetFiles(folder, "*.a1.json").Single();
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(record));
            foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
            {
                if (ev.TryGetProperty("op", out JsonElement op) && op.ValueKind == JsonValueKind.String && op.GetString() == "read"
                    && ev.TryGetProperty("handle", out JsonElement handle) && handle.ValueKind == JsonValueKind.String && handle.GetString() == "pg0"
                    && ev.TryGetProperty("bytes", out JsonElement bytes))
                {
                    return Convert.FromHexString(bytes.GetString()!);
                }
            }
            throw new InvalidOperationException($"{card}/{question}: no pg0 after-setup read in record");
        }
    }

    private static (ulong Created, ulong Updated) AceDates(byte[] aceImage, string table)
    {
        using var file = new MemoryDatabaseFile(aceImage, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 64);
        CatalogSnapshot catalog = CatalogBootstrap.Open(cache, D, file.PageCount, out _)!;
        CatalogEntry entry = catalog.Entries.Single(e => e.Name == table && e.ParentId == catalog.TablesContainer);
        return (entry.DateCreateBits!.Value, entry.DateUpdateBits!.Value);
    }

    private static void AssertAsAce(Kept kept, byte[] fixture, byte[] ours, IReadOnlyList<(long Page, int Start, int Length)>? ignoreSpans = null)
    {
        byte[] ace = kept.AceImage(fixture);
        Assert.Equal(kept.Length, ours.Length);
        HashSet<long> keptPages = [.. kept.Pages];
        List<string> differences = [];
        bool wholeFileVerified = false;
        if (kept.PageHashes is null && kept.FileSha256 is not null)
        {
            byte[] normalized = ours;
            if (ignoreSpans is not null && ignoreSpans.Count > 0)
            {
                normalized = [.. ours];
                foreach ((long p, int start, int length) in ignoreSpans)
                {
                    Assert.True(keptPages.Contains(p), $"clock span on unkept page {p} cannot be substituted when pageHashes are absent");
                    ace.AsSpan((int)(p * D.PageSize) + start, length).CopyTo(normalized.AsSpan((int)(p * D.PageSize) + start, length));
                }
            }
            string actualFileSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(normalized));
            wholeFileVerified = string.Equals(actualFileSha, kept.FileSha256, StringComparison.OrdinalIgnoreCase);
            if (!wholeFileVerified)
            {
                differences.Add($"after-close file sha256: ours {actualFileSha}, ACE {kept.FileSha256}");
            }
        }
        for (long page = 0; page < ours.Length / D.PageSize; page++)
        {
            ReadOnlySpan<byte> mine = ours.AsSpan((int)(page * D.PageSize), D.PageSize);
            if (keptPages.Contains(page))
            {
                ReadOnlySpan<byte> theirs = ace.AsSpan((int)(page * D.PageSize), D.PageSize);
                for (int i = 0; i < D.PageSize; i++)
                {
                    if (mine[i] != theirs[i] && !Ignored(ignoreSpans, page, i))
                    {
                        differences.Add($"page {page} +{i}: ours {mine[i]:X2}, ACE {theirs[i]:X2}");
                    }
                }
            }
            else if (kept.PageHashes is not null && page < kept.PageHashes.Length)
            {
                if (ignoreSpans is not null && ignoreSpans.Any(s => s.Page == page && s.Start == 0 && s.Length == D.PageSize))
                {
                    continue;
                }
                string actual = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(mine))[..8];
                if (!string.Equals(actual, kept.PageHashes[page], StringComparison.OrdinalIgnoreCase))
                {
                    differences.Add($"page {page} (unkept) sha256: ours {actual}, ACE {kept.PageHashes[page]}");
                }
            }
            else if (!wholeFileVerified
                && page * D.PageSize < fixture.Length
                && !mine.SequenceEqual(fixture.AsSpan((int)(page * D.PageSize), D.PageSize)))
            {
                differences.Add($"page {page} changed, and ACE's record keeps neither its bytes nor its hash");
            }
        }
        Assert.True(differences.Count == 0, $"{differences.Count} differences:\n" + string.Join("\n", differences.Take(40)));
    }

    private static bool Ignored(IReadOnlyList<(long Page, int Start, int Length)>? spans, long page, int offset)
    {
        if (spans is null)
        {
            return false;
        }
        foreach ((long p, int start, int length) in spans)
        {
            if (p == page && offset >= start && offset < start + length)
            {
                return true;
            }
        }
        return false;
    }

    [Fact]
    public void R_q36_setup_ddl_forms_execute_and_refuse_unrecorded_variants()
    {
        // evidence/r-q36-publication-bytes/create-feff-*, create-nullfix-*, evidence/r-q44-ddl-alter-types/ext-*:
        // ADO WITH COMPRESSION (ACCDB + MDB, nullable unconstrained Text/Memo),
        // ADO DECIMAL(p, s) (ACCDB + MDB) and bare DECIMAL (ACCDB only; MDB refuses by name),
        // and SQL BIGINT / DATETIME2 succeed on ACCDB (updating format version + MSysObjects.LvProp FCMin*Ver)
        // and fail 3001 on Jet 4 MDB (stepping MSysObjects/MSysACEs UniqueEntryCount +1 and 0xE02 +2).
        byte[] accdb = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyAccdbSha);
        byte[] mdb = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyMdbSha);

        foreach ((string label, byte[] fixture, bool isMdb) in new[] { ("ACCDB", accdb, false), ("MDB", mdb, true) })
        {
            using var db = new WritableSqlFixture(fixture);

            // 1. ADO WITH COMPRESSION on nullable, unconstrained Text and Memo sets ExtendedFlags = 0x01; DAO route keeps 3290.
            AssertAceError(db, "CREATE TABLE DaoComp (T TEXT(255) WITH COMPRESSION)", 3290);
            ActionOutcome compOk = ActionExecutor.Execute(
                "CREATE TABLE TC (ID LONG CONSTRAINT PK_TC PRIMARY KEY, T TEXT(255) WITH COMPRESSION, M MEMO WITH COMPRESSION)",
                db,
                source: ActionErrorSource.Ado);
            Assert.True(compOk.Succeeded, $"{label} WITH COMPRESSION failed: {compOk.Failure}");
            TableDefinition tc = db.Table("TC")!;
            Assert.Equal((byte)0x01, tc.Columns.Single(c => c.Name == "T").ExtendedFlags);
            Assert.Equal((byte)0x01, tc.Columns.Single(c => c.Name == "M").ExtendedFlags);
            Assert.Equal((byte)0x00, tc.Columns.Single(c => c.Name == "ID").ExtendedFlags);

            // WITH COMPRESSION on non-Text/Memo, Memo NOT NULL, or combined with UNIQUE refuses by name
            // (ADO TEXT(n) WITH COMPRESSION NOT NULL is now admitted per evidence/r-q100-ready-gate/ddl-alter-and-multidrop-edges-accdb-mdb d63ac5c958.a1 calls 17, 238).
            AssertNotModelled(db, "CREATE TABLE CompBad (N LONG WITH COMPRESSION)", "NotModelled.DdlWithCompression", ActionErrorSource.Ado);
            AssertNotModelled(db, "CREATE TABLE CompMemoNN (M MEMO WITH COMPRESSION NOT NULL)", "NotModelled.DdlWithCompression", ActionErrorSource.Ado);
            AssertAceError(db, "CREATE TABLE CompBadOrder (T TEXT(255) NOT NULL WITH COMPRESSION)", 3290, ActionErrorSource.Ado);
            AssertNotModelled(db, "CREATE TABLE CompUq (ID LONG CONSTRAINT PK_CU PRIMARY KEY, T TEXT(255) WITH COMPRESSION CONSTRAINT UQ_CU UNIQUE)", "NotModelled.DdlWithCompression", ActionErrorSource.Ado);
            AssertNotModelled(db, "CREATE TABLE CompTblUq (ID LONG CONSTRAINT PK_CTU PRIMARY KEY, T TEXT(255) WITH COMPRESSION, CONSTRAINT UQ_CTU UNIQUE (T))", "NotModelled.DdlWithCompression", ActionErrorSource.Ado);

            // 2. ADO DECIMAL(18, 2) works on both ACCDB and MDB; bare DECIMAL works on ACCDB and refuses by name on MDB; single-arg DECIMAL(18) refuses by name; DAO keeps 3292.
            AssertAceError(db, "CREATE TABLE DaoDec (D DECIMAL(18, 2))", 3292);
            string decSql = isMdb
                ? "CREATE TABLE DecT (ID LONG CONSTRAINT PK_DT PRIMARY KEY, D DECIMAL(18, 2))"
                : "CREATE TABLE DecT (ID LONG CONSTRAINT PK_DT PRIMARY KEY, D DECIMAL(18, 2), B DECIMAL)";
            ActionOutcome decOk = ActionExecutor.Execute(decSql, db, source: ActionErrorSource.Ado);
            Assert.True(decOk.Succeeded, $"{label} ADO DECIMAL failed: {decOk.Failure}");
            TableDefinition decT = db.Table("DecT")!;
            ColumnDescriptor dCol = decT.Columns.Single(c => c.Name == "D");
            Assert.Equal(NativeTypes.Numeric, dCol.TypeCode);
            Assert.True(dCol.IsFixed);
            Assert.Equal(17, dCol.Length);
            Assert.Equal(18u | (2u << 8), dCol.TypeInfo);
            if (isMdb)
            {
                AssertNotModelled(db, "CREATE TABLE DecBare (B DECIMAL)", "NotModelled.SchemaWriter", ActionErrorSource.Ado);
            }
            else
            {
                ColumnDescriptor bCol = decT.Columns.Single(c => c.Name == "B");
                Assert.Equal(18u, bCol.TypeInfo);
            }

            AssertNotModelled(db, "CREATE TABLE Dec1 (D DECIMAL(18))", "NotModelled.DdlDecimalSingleArg", ActionErrorSource.Ado);

            // 3. SQL BIGINT / DATETIME2 CREATE TABLE succeeds on ACCDB (r-q36 create-nullfix-ext-accdb, r-q44 ext-*)
            //    and fails 3001 on Jet 4 MDB (r-q44 ext-{bigint,datetime2}-mdb-{dao,ado}).
            const string extSql = "CREATE TABLE ExtTypes (ID LONG CONSTRAINT PK_ET PRIMARY KEY, FBig BIGINT, FDt2 DATETIME2, S TEXT(50))";
            if (isMdb)
            {
                AssertAceError(db, extSql, 3001);
            }
            else
            {
                ActionOutcome extOk = ActionExecutor.Execute(extSql, db);
                Assert.True(extOk.Succeeded, $"ACCDB ExtTypes failed: {extOk.Failure}");
                TableDefinition extT = db.Table("ExtTypes")!;
                ColumnDescriptor fBig = extT.Columns.Single(c => c.Name == "FBig");
                Assert.Equal(NativeTypes.BigInt, fBig.TypeCode);
                Assert.False(fBig.IsFixed);
                Assert.Equal(8, fBig.Length);
                ColumnDescriptor fDt2 = extT.Columns.Single(c => c.Name == "FDt2");
                Assert.Equal(NativeTypes.ExtendedDateTime, fDt2.TypeCode);
                Assert.True(fDt2.IsFixed);
                Assert.Equal(42, fDt2.Length);
                Assert.Equal(0x00000009u, fDt2.TypeInfo);
            }
        }
    }

    [Fact]
    public void R_q44_ddl_index_key_types_and_ext_types_sql_end_to_end()
    {
        byte[] accdb = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyAccdbSha);
        byte[] mdb = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyMdbSha);

        // ACCDB: CREATE [UNIQUE] INDEX on Double, DateTime, GUID (ASC/DESC), Memo (ASC); OLE -> 3409; unrecorded neighbours refused.
        using (var db = new WritableSqlFixture(accdb))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE AllIx (ID LONG CONSTRAINT PK PRIMARY KEY, V DOUBLE, D DATETIME, G GUID, M MEMO, O LONGBINARY)", db).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE INDEX IX_V ON AllIx (V)", db).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE UNIQUE INDEX UQ_VD ON AllIx (V DESC)", db).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE INDEX IX_D ON AllIx (D)", db).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE UNIQUE INDEX UQ_DD ON AllIx (D DESC)", db).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE INDEX IX_G ON AllIx (G)", db).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE UNIQUE INDEX UQ_GD ON AllIx (G DESC)", db).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE INDEX IX_M ON AllIx (M)", db).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE UNIQUE INDEX UQ_M ON AllIx (M)", db).Succeeded);

            // Refusals: OLE -> 3409; UNIQUE Memo DESC, ADO Double, 2-col Double, ALTER TABLE ADD CONSTRAINT on Double -> NotModelled.DdlIndexKeyType;
            // non-unique ACCDB SQL Memo DESC succeeds (evidence/r-sort-3b/memo-index-ddl 0507afe592.a1 call 64 IX_MKD);
            // ALTER TABLE ADD COLUMN BIGINT succeeds on empty ACCDB DAO (r-q44/ext-bigint-alter-accdb-dao) and empty ACCDB ADO
            // (evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr 354891b4ce.a1 call 174);
            // ALTER TABLE ADD COLUMN DATETIME2 refuses on ADO; LARGEINT -> 3292.
            AssertAceError(db, "CREATE INDEX IX_O ON AllIx (O)", 3409);
            Assert.True(ActionExecutor.Execute("CREATE INDEX IX_MD ON AllIx (M DESC)", db).Succeeded);
            AssertNotModelled(db, "CREATE UNIQUE INDEX UQ_MD ON AllIx (M DESC)", "NotModelled.DdlIndexKeyType");
            AssertNotModelled(db, "CREATE INDEX IX_AdoV ON AllIx (V)", "NotModelled.DdlIndexKeyType", ActionErrorSource.Ado);
            AssertNotModelled(db, "CREATE INDEX IX_2V ON AllIx (ID, V)", "NotModelled.DdlIndexKeyType");
            AssertNotModelled(db, "ALTER TABLE AllIx ADD COLUMN DT DATETIME2", "NotModelled.SchemaWriter", ActionErrorSource.Ado);
            Assert.True(ActionExecutor.Execute("ALTER TABLE AllIx ADD COLUMN B BIGINT", db).Succeeded);
            // Double ALTER TABLE ADD CONSTRAINT UNIQUE is now recorded in evidence/r-q128-ddl-targeted/unique-create-and-alter-*;
            // BIGINT ALTER TABLE ADD CONSTRAINT UNIQUE stays refused by name.
            AssertNotModelled(db, "ALTER TABLE AllIx ADD CONSTRAINT UQ_AltB UNIQUE (B)", "NotModelled.DdlIndexKeyType");
            // evidence/r-q104-ready-gate/dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb (db321fee93.a1 calls 23-24):
            // upgrading an empty ACCDB table's BigInt FCMin*Ver SingleRow LvProp via SQL ALTER ADD COLUMN DATETIME2 succeeds;
            // adding a second BIGINT after DATETIME2 stays unrecorded and refuses honestly.
            Assert.True(ActionExecutor.Execute("ALTER TABLE AllIx ADD COLUMN DT DATETIME2", db).Succeeded);
            AssertNotModelled(db, "ALTER TABLE AllIx ADD COLUMN B2 BIGINT", "NotModelled.SchemaWriter");
            AssertAceError(db, "CREATE TABLE BadL (B LARGEINT)", 3292);
        }

        // Fresh ACCDB: ALTER TABLE ADD COLUMN BIGINT succeeds on empty ACCDB ADO (r-q77 call 174).
        using (var dbAdoBig = new WritableSqlFixture(accdb))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE T (ID LONG CONSTRAINT PK PRIMARY KEY)", dbAdoBig).Succeeded);
            Assert.True(ActionExecutor.Execute("ALTER TABLE T ADD COLUMN B BIGINT", dbAdoBig, source: ActionErrorSource.Ado).Succeeded);
        }

        // Fresh ACCDB: ALTER TABLE ADD COLUMN DT DATETIME2 succeeds (r-q44/ext-datetime2-alter-accdb-dao).
        using (var dbDt2 = new WritableSqlFixture(accdb))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE T (ID LONG CONSTRAINT PK PRIMARY KEY)", dbDt2).Succeeded);
            Assert.True(ActionExecutor.Execute("ALTER TABLE T ADD COLUMN DT DATETIME2", dbDt2).Succeeded);
        }

        // MDB: BIGINT and DATETIME2 both fail 3001 on DAO and ADO routes.
        using (var dbMdb = new WritableSqlFixture(mdb))
        {
            AssertAceError(dbMdb, "CREATE TABLE TB (ID LONG CONSTRAINT PK PRIMARY KEY, B BIGINT)", 3001);
            AssertAceError(dbMdb, "CREATE TABLE TD (ID LONG CONSTRAINT PK PRIMARY KEY, D DATETIME2)", 3001);
            ActionOutcome adoBig = ActionExecutor.Execute("CREATE TABLE TBA (ID LONG CONSTRAINT PK PRIMARY KEY, B BIGINT)", dbMdb, source: ActionErrorSource.Ado);
            Assert.False(adoBig.Succeeded);
            Assert.Equal(3001, adoBig.Failure?.Number);
            ActionOutcome adoDt = ActionExecutor.Execute("CREATE TABLE TDA (ID LONG CONSTRAINT PK PRIMARY KEY, D DATETIME2)", dbMdb, source: ActionErrorSource.Ado);
            Assert.False(adoDt.Succeeded);
            Assert.Equal(3001, adoDt.Failure?.Number);
        }
    }

    [Fact]
    public void R_q_fmt_sort_create_index_digit_leading_0_ix_orders_before_letters()
    {
        // evidence/r-q-fmt-sort/index-enum-order-accdb calls 18..123:
        // CREATE INDEX 0_ix ON T (A) succeeds and SchemaWriter places 0_ix after _first and before a_ix.
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, A LONG, B LONG, C LONG, D LONG, E LONG)", db).Succeeded);
        foreach (string stmt in new[]
        {
            "CREATE INDEX Z_ix ON T (A)",
            "CREATE INDEX M_ix ON T (B)",
            "CREATE INDEX a_ix ON T (C)",
            "CREATE INDEX B_ix ON T (D)",
            "CREATE INDEX _first ON T (E)",
            "CREATE INDEX 0_ix ON T (A)",
        })
        {
            ActionOutcome outcome = ActionExecutor.Execute(stmt, db);
            Assert.True(outcome.Succeeded, $"{stmt}: {outcome.Failure}");
        }

        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        TableDefinition t = db.Table("T")!;
        Assert.Equal(["_first", "0_ix", "a_ix", "B_ix", "M_ix", "PK_T", "Z_ix"], [.. t.LogicalIndexes.Select(i => i.Name)]);

        // Digit-leading names outside CREATE INDEX indexName stay rejected (CREATE TABLE -> 3290),
        // and pure-numeric CREATE INDEX names stay refused.
        AssertAceError(db, "CREATE TABLE 0_t (A LONG)", 3290);
        AssertNotModelled(db, "CREATE INDEX 123 ON T (A)", "NotModelled.DdlCreateIndexSyntax");
    }

    private sealed class SchemaSortOrderDatabase(WritableSqlFixture inner, ushort lcid, sbyte version = 0) : ISqlSchemaDatabase
    {
        public CalcDb.Values.Scalar.ExpressionContext Context => inner.Context;
        public CalcDb.Format.TextSortOrder? SchemaSortOrder { get; } = new(lcid, 0, version);
        public bool ReadOnly => inner.ReadOnly;
        public CalcDb.Isam.Transactions.TransactionCoordinator Workspace => inner.Workspace;
        public ulong PageCount => inner.PageCount;
        public TableDefinition? Table(string name) => inner.Table(name);
        public bool IsQuery(string name) => inner.IsQuery(name);
        public CalcDb.Isam.RowReader? OpenRows(TableDefinition table, out string? failure) => inner.OpenRows(table, out failure);
        public CalcDb.Isam.IndexNavigator? OpenIndex(TableDefinition table, PhysicalIndex index, out string? failure) => inner.OpenIndex(table, index, out failure);
        public CalcDb.Isam.Edit.TableEditContext? EditContext(string tableName, out string? failure) => inner.EditContext(tableName, out failure);
        public CalcDb.Isam.TableCursor? OpenCursor(TableDefinition table, out string? failure) => inner.OpenCursor(table, out failure);
        public SchemaWriter? OpenSchemaWriter(out string? failure) => inner.OpenSchemaWriter(out failure);
        public void OnSchemaPublished(ulong extentPages) => inner.OnSchemaPublished(extentPages);
        public ulong NowDateBits() => inner.NowDateBits();
        public bool IsLinkedTable(string name) => inner.IsLinkedTable(name);
        public bool IsTableInRelationship(string tableName) => inner.IsTableInRelationship(tableName);
        public bool IsColumnInRelationship(string tableName, string columnName) => inner.IsColumnInRelationship(tableName, columnName);
        public bool IsIndexInRelationship(string tableName, string indexName) => inner.IsIndexInRelationship(tableName, indexName);
        public bool HasRelationshipNamed(string tableName, string constraintName) => inner.HasRelationshipNamed(tableName, constraintName);
        public bool IsTableInUse(string tableName) => inner.IsTableInUse(tableName);
    }

    private sealed class LockedTableDatabase(WritableSqlFixture inner, string lockedTable) : ISqlSchemaDatabase
    {
        public CalcDb.Values.Scalar.ExpressionContext Context => inner.Context;
        public bool ReadOnly => inner.ReadOnly;
        public CalcDb.Isam.Transactions.TransactionCoordinator Workspace => inner.Workspace;
        public ulong PageCount => inner.PageCount;
        public TableDefinition? Table(string name) => inner.Table(name);
        public bool IsQuery(string name) => inner.IsQuery(name);
        public CalcDb.Isam.RowReader? OpenRows(TableDefinition table, out string? failure) => inner.OpenRows(table, out failure);
        public CalcDb.Isam.IndexNavigator? OpenIndex(TableDefinition table, PhysicalIndex index, out string? failure) => inner.OpenIndex(table, index, out failure);
        public CalcDb.Isam.Edit.TableEditContext? EditContext(string tableName, out string? failure) => inner.EditContext(tableName, out failure);
        public CalcDb.Isam.TableCursor? OpenCursor(TableDefinition table, out string? failure) => inner.OpenCursor(table, out failure);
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
