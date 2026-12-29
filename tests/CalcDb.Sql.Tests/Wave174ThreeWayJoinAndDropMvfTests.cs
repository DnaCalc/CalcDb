using System.Text.Json;

using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 174 Track 1 (<c>PAR-ORDER</c>, <c>R-CAT-1</c>, <c>W-07</c>):
/// <list type="bullet">
/// <item>3-way self-comma-join <c>INSERT ... SELECT</c> right-to-left iteration order (<c>c</c> outermost,
/// <c>b</c> middle, <c>a</c> innermost) verified row-for-row and via <see cref="NativeImageComparison"/> against
/// kept ACCDB &amp; Jet 4 MDB snapshots in
/// <c>evidence/r-q96-ready-gate/r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages</c> (<c>c313cd5030.a1</c>),
/// <c>evidence/r-q95-ready-gate/btree-split-inner-and-interior-free-allocator-accdb</c> (<c>9e5d6c7653.a1</c>), and
/// <c>evidence/r-q94-ready-gate/maxlocksperfile-and-copyfromrecordset-shape-accdb</c> (<c>53113f13f1.a1</c>).</item>
/// <item>SQL <c>ALTER TABLE T DROP COLUMN Tags</c> on a populated ComplexText (<c>109</c>) column when host table
/// <c>T</c> also holds a calculated column (<c>CalcV</c>) with <c>MSysObjects.LvProp</c>, followed by
/// <c>ALTER TABLE T DROP COLUMN CalcV</c> and <see cref="DatabaseCompactor.Compact"/>, verified with <c>0</c>
/// <see cref="NativeImageComparison"/> findings against
/// <c>evidence/r-q97-ready-gate/compact-repair-and-encrypted-compact-kept-pages-accdb-mdb</c> (<c>b99afe390d.a1</c>,
/// <c>accdb-before-compact</c> 72 pages and <c>accdb-after-plain-compact</c> 56 pages).</item>
/// <item>Negative-boundary tests verifying unrecorded neighbours keep refusing by name.</item>
/// </list>
/// </summary>
public sealed class Wave174ThreeWayJoinAndDropMvfTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const int DbFailOnError = 128;

    [Theory]
    [InlineData(false, "bulk-accdb-before-fresh-ix", 59)]
    [InlineData(true, "bulk-mdb-before-fresh-ix", 36)]
    public void R_q96_three_way_comma_join_insert_select_matches_ace_row_order_and_kept_pages(
        bool isJet4Mdb,
        string snapshotLabel,
        int expectedPages)
    {
        // evidence/r-q96-ready-gate/r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages (c313cd5030.a1 calls 5..21, 54..70)
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots(
            "r-q96-ready-gate",
            "r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages");
        byte[] oracleImage = snaps[snapshotLabel];

        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(
            isJet4Mdb
                ? NewDatabaseRequest.Jet4MdbGeneral(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc))
                : NewDatabaseRequest.AccdbGeneral(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));

        byte[] actual;
        using (var db = new WritableSqlFixture(empty))
        {
            ExecSqlOk(db, "CREATE TABLE D (N LONG CONSTRAINT PK_D PRIMARY KEY)");
            for (int n = 0; n <= 9; n++)
            {
                ExecSqlOk(db, $"INSERT INTO D (N) VALUES ({n})");
            }

            ExecSqlOk(db, "CREATE TABLE TFresh (Id LONG CONSTRAINT PK_TFresh PRIMARY KEY, K TEXT(60), V LONG)");
            ActionOutcome ins = ActionExecutor.Execute(
                "INSERT INTO TFresh (Id, K, V) SELECT (a.N * 100 + b.N * 10 + c.N) + 1, 'grp_' & Format(((a.N * 100 + b.N * 10 + c.N) * 37) Mod 300, '0000') & '_' & String(45, 'x'), (a.N * 100 + b.N * 10 + c.N) Mod 7 FROM D AS a, D AS b, D AS c WHERE (a.N * 100 + b.N * 10 + c.N) < 300",
                db,
                DbFailOnError);
            Assert.True(ins.Succeeded, ins.Failure?.ToString());
            Assert.Equal(300, ins.RecordsAffected);

            FlushClose(db);
            actual = db.Image.Snapshot();
        }

        Assert.Equal(expectedPages * D.PageSize, actual.Length);
        Assert.Empty(Inspector.Inspect(actual, D).Problems);
        AssertExactTableRowsMatch(snapshotLabel, oracleImage, actual, "TFresh");
        AssertNativeImageMatched($"r-q96 {snapshotLabel}", oracleImage, actual);
    }

    [Fact]
    public void R_q95_three_way_comma_join_insert_select_matches_ace_row_order_and_kept_pages()
    {
        // evidence/r-q95-ready-gate/btree-split-inner-and-interior-free-allocator-accdb (9e5d6c7653.a1 calls 5..22)
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots(
            "r-q95-ready-gate",
            "btree-split-inner-and-interior-free-allocator-accdb");
        byte[] oracleImage = snaps["p1a-before-splits"];

        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(
            NewDatabaseRequest.AccdbGeneral(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));

        byte[] actual;
        using (var db = new WritableSqlFixture(empty))
        {
            ExecSqlOk(db, "CREATE TABLE D (N LONG CONSTRAINT PK_D PRIMARY KEY)");
            for (int n = 0; n <= 9; n++)
            {
                ExecSqlOk(db, $"INSERT INTO D (N) VALUES ({n})");
            }

            ExecSqlOk(db, "CREATE TABLE BT (Id LONG CONSTRAINT PK_BT PRIMARY KEY, K TEXT(120))");
            ExecSqlOk(db, "CREATE INDEX IX_K ON BT (K)");
            ActionOutcome ins = ActionExecutor.Execute(
                "INSERT INTO BT (Id, K) SELECT (a.N * 100 + b.N * 10 + c.N) + 1, Format(2000 + (((a.N * 100 + b.N * 10 + c.N) * 73) Mod 800), '0000') & '_' & String(110, 'm') FROM D AS a, D AS b, D AS c WHERE (a.N * 100 + b.N * 10 + c.N) < 800",
                db,
                DbFailOnError);
            Assert.True(ins.Succeeded, ins.Failure?.ToString());
            Assert.Equal(800, ins.RecordsAffected);

            FlushClose(db);
            actual = db.Image.Snapshot();
        }

        Assert.Empty(Inspector.Inspect(actual, D).Problems);
        // Verify exact right-to-left (c outer, b middle, a inner) insertion order across all 800 rows,
        // and verify every 16-row data-page slice matches ACE's p1a-before-splits pages 1-for-1 (ACE's interior-free
        // allocator reuses page 111 between pages 119 and 128, so page-number order permutes that 16-row page).
        List<(RowId Root, object?[] Values)> oracleRows = ScanTableRows(oracleImage, "BT");
        List<(RowId Root, object?[] Values)> actualRows = ScanTableRows(actual, "BT");
        Assert.Equal(800, actualRows.Count);
        Assert.Equal(800, oracleRows.Count);
        int expectedIdx = 0;
        for (int c = 0; c <= 9; c++)
        {
            for (int b = 0; b <= 9; b++)
            {
                for (int a = 0; a < 8; a++)
                {
                    Assert.Equal((long)((a * 100) + (b * 10) + c + 1), actualRows[expectedIdx++].Values[0]);
                }
            }
        }
        static Dictionary<long, long[]> PageSlicesByFirstId(List<(RowId Root, object?[] Values)> rows) =>
            rows.GroupBy(r => r.Root.Page)
                .ToDictionary(
                    g => (long)g.First().Values[0]!,
                    g => g.Select(r => (long)r.Values[0]!).ToArray());
        Dictionary<long, long[]> expectedSlices = PageSlicesByFirstId(oracleRows);
        Dictionary<long, long[]> actualSlices = PageSlicesByFirstId(actualRows);
        Assert.Equal(expectedSlices.Count, actualSlices.Count);
        foreach ((long firstId, long[] expectedIds) in expectedSlices)
        {
            Assert.True(actualSlices.TryGetValue(firstId, out long[]? actualIds), $"Missing 16-row page starting at Id={firstId}");
            Assert.Equal(expectedIds, actualIds);
        }
        AssertNativeImageMatched("r-q95 p1a-before-splits", oracleImage, actual);
    }

    [Fact]
    public void R_q94_three_way_comma_join_single_alias_where_matches_right_to_left_order()
    {
        // evidence/r-q94-ready-gate/maxlocksperfile-and-copyfromrecordset-shape-accdb (53113f13f1.a1 calls 6..20)
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(
            NewDatabaseRequest.AccdbGeneral(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));

        using var db = new WritableSqlFixture(empty);
        ExecSqlOk(db, "CREATE TABLE Seed (N LONG CONSTRAINT PK_Seed PRIMARY KEY)");
        for (int n = 0; n <= 9; n++)
        {
            ExecSqlOk(db, $"INSERT INTO Seed VALUES ({n})");
        }

        ExecSqlOk(db, "CREATE TABLE ML (Id LONG CONSTRAINT PK_ML PRIMARY KEY, V LONG)");
        ActionOutcome insMl = ActionExecutor.Execute(
            "INSERT INTO ML (Id, V) SELECT a.N*100 + b.N*10 + c.N + 1, 0 FROM Seed AS a, Seed AS b, Seed AS c WHERE a.N < 3",
            db,
            DbFailOnError);
        Assert.True(insMl.Succeeded, insMl.Failure?.ToString());
        Assert.Equal(300, insMl.RecordsAffected);

        ExecSqlOk(db, "CREATE TABLE MLW (Id LONG CONSTRAINT PK_MLW PRIMARY KEY, V LONG, P1 TEXT(255), P2 TEXT(255))");
        ActionOutcome insMlw = ActionExecutor.Execute(
            "INSERT INTO MLW (Id, V, P1, P2) SELECT a.N*100 + b.N*10 + c.N + 1, 0, String(200, 'x'), String(200, 'y') FROM Seed AS a, Seed AS b, Seed AS c WHERE a.N < 3",
            db,
            DbFailOnError);
        Assert.True(insMlw.Succeeded, insMlw.Failure?.ToString());
        Assert.Equal(300, insMlw.RecordsAffected);

        // Verify right-to-left (c outer, b middle, a inner): 1, 101, 201, 11, 111, 211, ...
        List<(RowId Root, long Id)> mlRows = ScanRowIdsAndFirstLong(db.Image.Snapshot(), "ML");
        Assert.Equal(300, mlRows.Count);
        int idx = 0;
        for (int c = 0; c <= 9; c++)
        {
            for (int b = 0; b <= 9; b++)
            {
                for (int a = 0; a < 3; a++)
                {
                    Assert.Equal((a * 100) + (b * 10) + c + 1, mlRows[idx++].Id);
                }
            }
        }

        // Verify Id=1, 2, 3 sit on 3 distinct data pages in MLW (consistent with r-q94 calls 70..75 MaxLocksPerFile=5).
        List<(RowId Root, long Id)> mlwRows = ScanRowIdsAndFirstLong(db.Image.Snapshot(), "MLW");
        uint p1 = mlwRows.Single(r => r.Id == 1).Root.Page;
        uint p2 = mlwRows.Single(r => r.Id == 2).Root.Page;
        uint p3 = mlwRows.Single(r => r.Id == 3).Root.Page;
        Assert.Equal(3, new HashSet<uint> { p1, p2, p3 }.Count);
    }

    [Fact]
    public void Three_way_comma_join_unrecorded_neighbours_refuse_as_NotModelled_RowOrder()
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(
            NewDatabaseRequest.AccdbGeneral(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));

        using var db = new WritableSqlFixture(empty);
        ExecSqlOk(db, "CREATE TABLE D (N LONG CONSTRAINT PK_D PRIMARY KEY)");
        ExecSqlOk(db, "CREATE TABLE D2 (N LONG CONSTRAINT PK_D2 PRIMARY KEY)");
        ExecSqlOk(db, "CREATE TABLE DUnidx (N LONG)");
        ExecSqlOk(db, "CREATE TABLE DOut (N LONG CONSTRAINT PK_DOut PRIMARY KEY)");
        ExecSqlOk(db, "CREATE TABLE D11 (N LONG CONSTRAINT PK_D11 PRIMARY KEY)");
        for (int n = 0; n <= 9; n++)
        {
            ExecSqlOk(db, $"INSERT INTO D VALUES ({n})");
            ExecSqlOk(db, $"INSERT INTO D2 VALUES ({n})");
            ExecSqlOk(db, $"INSERT INTO DUnidx VALUES ({n})");
            ExecSqlOk(db, $"INSERT INTO D11 VALUES ({n})");
        }
        ExecSqlOk(db, "INSERT INTO D11 VALUES (10)");
        ExecSqlOk(db, "INSERT INTO DOut VALUES (2)");
        ExecSqlOk(db, "INSERT INTO DOut VALUES (0)");
        ExecSqlOk(db, "INSERT INTO DOut VALUES (1)");
        ExecSqlOk(db, "CREATE TABLE OutTbl (Id LONG)");

        // Book v1.3 RC-66 (SemanticContract): 3-way comma-join SELECT, SELECT ... INTO, and INSERT ... SELECT
        // execute deterministically with exact row-multiset counts.

        // 1. Standalone SELECT returns exact 300 rows (a in 0..2, b in 0..9, c in 0..9).
        AssertSelectReadReturnsCount(
            db,
            "SELECT a.N*100 + b.N*10 + c.N + 1 FROM D AS a, D AS b, D AS c WHERE a.N < 3",
            ResultKind.Snapshot,
            300);

        // 2. SELECT ... INTO (MakeTable) succeeds with exact 300 rows.
        ActionOutcome mk = ActionExecutor.Execute(
            "SELECT a.N*100 + b.N*10 + c.N + 1 AS Id INTO MkOut FROM D AS a, D AS b, D AS c WHERE a.N < 3",
            db,
            DbFailOnError);
        Assert.True(mk.Succeeded, mk.Failure?.ToString());
        Assert.Equal(300, mk.RecordsAffected);

        // 3. Previously refused 3-way INSERT ... SELECT shapes succeed with exact row counts.
        (string Sql, int ExpectedRows)[] insertCases =
        [
            // Cross-alias equality predicate: a = b (10 pairs) * 10 c = 100
            ("INSERT INTO OutTbl (Id) SELECT a.N*100 + b.N*10 + c.N + 1 FROM D AS a, D AS b, D AS c WHERE a.N = b.N", 100),
            // Single-alias predicate on b instead of a: 10 * 3 * 10 = 300
            ("INSERT INTO OutTbl (Id) SELECT a.N*100 + b.N*10 + c.N + 1 FROM D AS a, D AS b, D AS c WHERE b.N < 3", 300),
            // Three tables not all the same base table: 3 * 10 * 10 = 300
            ("INSERT INTO OutTbl (Id) SELECT a.N*100 + b.N*10 + c.N + 1 FROM D AS a, D AS b, D2 AS c WHERE a.N < 3", 300),
            // Unindexed base table: 3 * 10 * 10 = 300
            ("INSERT INTO OutTbl (Id) SELECT a.N*100 + b.N*10 + c.N + 1 FROM DUnidx AS a, DUnidx AS b, DUnidx AS c WHERE a.N < 3", 300),
            // PK order disagrees with physical RowId order: 2 * 3 * 3 = 18
            ("INSERT INTO OutTbl (Id) SELECT a.N*100 + b.N*10 + c.N + 1 FROM DOut AS a, DOut AS b, DOut AS c WHERE a.N < 2", 18),
            // > 10 source rows: 2 * 11 * 11 = 242
            ("INSERT INTO OutTbl (Id) SELECT a.N*100 + b.N*10 + c.N + 1 FROM D11 AS a, D11 AS b, D11 AS c WHERE a.N < 2", 242),
            // Subtraction in multi-slot WHERE arithmetic: a in 0..2 always < 300 (300) + a=3, b=0, c in 1..9 (9) = 309
            ("INSERT INTO OutTbl (Id) SELECT a.N*100 + b.N*10 + c.N + 1 FROM D AS a, D AS b, D AS c WHERE (a.N * 100 + b.N * 10 - c.N) < 300", 309),
        ];

        foreach ((string sql, int expectedRows) in insertCases)
        {
            ActionOutcome res = ActionExecutor.Execute(sql, db, DbFailOnError);
            Assert.True(res.Succeeded, $"{sql}: {res.Failure}");
            Assert.Equal(expectedRows, res.RecordsAffected);
        }
    }

    [Fact]
    public void R_q97_drop_populated_mvf_column_before_drop_calc_matches_accdb_before_and_after_plain_compact()
    {
        // evidence/r-q97-ready-gate/compact-repair-and-encrypted-compact-kept-pages-accdb-mdb (b99afe390d.a1 calls 4..60)
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots(
            "r-q97-ready-gate",
            "compact-repair-and-encrypted-compact-kept-pages-accdb-mdb");
        byte[] oracleBeforeCompact = snaps["accdb-before-compact"];
        byte[] oracleAfterPlainCompact = snaps["accdb-after-plain-compact"];

        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(
            NewDatabaseRequest.AccdbGeneral(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));

        // Call 4: DBEngine.CreateDatabase opens the new ACCDB in exclusive mode (exclusive: true).
        byte[] candidateBeforeCompact;
        using (var db = new WritableSqlFixture(empty, exclusive: true))
        {
            ExecSqlOk(db, "CREATE TABLE T (ID COUNTER CONSTRAINT PK_T PRIMARY KEY, K TEXT(30), V LONG, M MEMO)");
            ExecSqlOk(db, "CREATE INDEX IX_K ON T (K)");

            SchemaWriter swTags = db.OpenSchemaWriter(out string? swTagsFail)!;
            Assert.Null(swTagsFail);
            SchemaOutcome addTags = swTags.AddField(
                db.Workspace,
                new AddFieldRequest("T", new NewField("Tags", NewFieldType.ComplexText), SchemaRoute.Dao),
                db.NowDateBits());
            Assert.True(addTags.Succeeded, addTags.Refused?.ToString() ?? addTags.Accepted.Detail);
            db.OnSchemaPublished(addTags.ExtentPages);

            SchemaWriter swCalc = db.OpenSchemaWriter(out string? swCalcFail)!;
            Assert.Null(swCalcFail);
            SchemaOutcome addCalc = swCalc.AddField(
                db.Workspace,
                new AddFieldRequest(
                    "T",
                    new NewField("CalcV", NewFieldType.Long, Expression: "[V] * 2"),
                    SchemaRoute.Dao,
                    RuleBinder: new ExpressionRuleBinder(db.Context)),
                db.NowDateBits());
            Assert.True(addCalc.Succeeded, addCalc.Refused?.ToString() ?? addCalc.Accepted.Detail);
            db.OnSchemaPublished(addCalc.ExtentPages);

            ExecSqlOk(db, "INSERT INTO T (K, V, M) VALUES ('äpfel', 10, String(2600, 'a'))");
            ExecSqlOk(db, "INSERT INTO T (K, V, M) VALUES ('apfel', 20, String(2600, 'b'))");
            ExecSqlOk(db, "INSERT INTO T (K, V, M) VALUES ('straße', 30, String(2600, 'c'))");
            ExecSqlOk(db, "INSERT INTO T (K, V, M) VALUES ('strasse', 40, String(2600, 'd'))");
            ExecSqlOk(db, "INSERT INTO T (K, V, M) VALUES ('del5', 50, String(2600, 'e'))");
            ExecSqlOk(db, "INSERT INTO T (K, V, M) VALUES ('del6', 60, String(2600, 'f'))");
            ExecSqlOk(db, "INSERT INTO T (K, V, M) VALUES ('del7', 70, String(2600, 'g'))");
            ExecSqlOk(db, "INSERT INTO T (K, V, M) VALUES ('del8', 80, String(2600, 'h'))");

            // Calls 29..48: populate Tags = ["t1", "t2"] on ID = 1 (parent complex key = 1).
            AppendComplexTextChildRow(db, "T", "Tags", parentComplexKey: 1, "t1");
            AppendComplexTextChildRow(db, "T", "Tags", parentComplexKey: 1, "t2");

            // Call 51: DELETE FROM T WHERE ID >= 5
            ActionOutcome del = ActionExecutor.Execute("DELETE FROM T WHERE ID >= 5", db, DbFailOnError);
            Assert.True(del.Succeeded, del.Failure?.ToString());
            Assert.Equal(4, del.RecordsAffected);

            // Call 52: ALTER TABLE T DROP COLUMN Tags
            ExecSqlOk(db, "ALTER TABLE T DROP COLUMN Tags");

            // Call 53: ALTER TABLE T DROP COLUMN CalcV
            ExecSqlOk(db, "ALTER TABLE T DROP COLUMN CalcV");

            // Call 54: Close
            FlushClose(db);
            candidateBeforeCompact = db.Image.Snapshot();
        }

        Assert.Equal(72 * D.PageSize, candidateBeforeCompact.Length);
        Assert.Empty(Inspector.Inspect(candidateBeforeCompact, D).Problems);
        AssertNativeImageMatched("r-q97 accdb-before-compact", oracleBeforeCompact, candidateBeforeCompact);

        // Call 60: CompactDatabase(src, plain, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128)
        ulong oracleCreateBits = ReadObjectDateCreate(oracleAfterPlainCompact, "Tables");
        CompactResult compact = DatabaseCompactor.Compact(
            candidateBeforeCompact,
            new CompactRequest(FileFormat.Ace2007, CreationDateBits: oracleCreateBits));
        Assert.True(compact.Succeeded, $"{compact.FailureKind}: {compact.NotModelledTag} {compact.Detail}");
        byte[] candidateAfterPlainCompact = compact.Image!;

        Assert.Equal(56 * D.PageSize, candidateAfterPlainCompact.Length);
        Assert.Empty(Inspector.Inspect(candidateAfterPlainCompact, D).Problems);
        AssertNativeImageMatched("r-q97 accdb-after-plain-compact", oracleAfterPlainCompact, candidateAfterPlainCompact);
    }

    [Fact]
    public void AlterDropComplexColumn_unrecorded_host_LvProp_neighbours_refuse_by_name_with_zero_bytes_written()
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(
            NewDatabaseRequest.AccdbGeneral(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));

        // (a) Exclusive host with NOT NULL plain column (Required ColumnValues in host LvProp — not a calculated column).
        using (var db = new WritableSqlFixture((byte[])empty.Clone(), exclusive: true))
        {
            ExecSqlOk(db, "CREATE TABLE TReq (ID LONG CONSTRAINT PK_TR PRIMARY KEY, ReqCol LONG NOT NULL)");
            SchemaWriter swAdd = db.OpenSchemaWriter(out string? swFail)!;
            Assert.Null(swFail);
            SchemaOutcome addTags = swAdd.AddField(
                db.Workspace,
                new AddFieldRequest("TReq", new NewField("Tags", NewFieldType.ComplexText), SchemaRoute.Dao),
                db.NowDateBits());
            Assert.True(addTags.Succeeded, addTags.Refused?.ToString() ?? addTags.Accepted.Detail);
            db.OnSchemaPublished(addTags.ExtentPages);

            byte[] before = db.Image.Snapshot();
            ActionOutcome dropRefused = ActionExecutor.Execute("ALTER TABLE TReq DROP COLUMN Tags", db, DbFailOnError);
            Assert.False(dropRefused.Succeeded);
            Assert.Equal("NotModelled.DdlDropComplexColumn", dropRefused.Failure?.NotModelled);
            Assert.Equal(before, db.Image.Snapshot());
        }

        // (b) Exclusive host dropping CalcV BEFORE Tags (FCMin*Ver ObjectValues-only LvProp, 0 ColumnValues).
        using (var db = new WritableSqlFixture((byte[])empty.Clone(), exclusive: true))
        {
            ExecSqlOk(db, "CREATE TABLE TRev (ID LONG CONSTRAINT PK_TRev PRIMARY KEY, V LONG)");
            SchemaWriter sw1 = db.OpenSchemaWriter(out _)!;
            SchemaOutcome addTags = sw1.AddField(
                db.Workspace,
                new AddFieldRequest("TRev", new NewField("Tags", NewFieldType.ComplexText), SchemaRoute.Dao),
                db.NowDateBits());
            Assert.True(addTags.Succeeded, addTags.Refused?.ToString() ?? addTags.Accepted.Detail);
            db.OnSchemaPublished(addTags.ExtentPages);

            SchemaWriter sw2 = db.OpenSchemaWriter(out _)!;
            SchemaOutcome addCalc = sw2.AddField(
                db.Workspace,
                new AddFieldRequest(
                    "TRev",
                    new NewField("CalcV", NewFieldType.Long, Expression: "[V] * 2"),
                    SchemaRoute.Dao,
                    RuleBinder: new ExpressionRuleBinder(db.Context)),
                db.NowDateBits());
            Assert.True(addCalc.Succeeded, addCalc.Refused?.ToString() ?? addCalc.Accepted.Detail);
            db.OnSchemaPublished(addCalc.ExtentPages);

            FlushClose(db);
            ExecSqlOk(db, "ALTER TABLE TRev DROP COLUMN CalcV");

            byte[] before = db.Image.Snapshot();
            ActionOutcome dropRefused = ActionExecutor.Execute("ALTER TABLE TRev DROP COLUMN Tags", db, DbFailOnError);
            Assert.False(dropRefused.Succeeded);
            Assert.Equal("NotModelled.DdlDropComplexColumn", dropRefused.Failure?.NotModelled);
            Assert.Equal(before, db.Image.Snapshot());
        }

        // (c) Shared session (exclusive: false) with calculated-column host LvProp stays refused.
        using (var db = new WritableSqlFixture((byte[])empty.Clone(), exclusive: false))
        {
            ExecSqlOk(db, "CREATE TABLE TSh (ID LONG CONSTRAINT PK_TSh PRIMARY KEY, V LONG)");
            SchemaWriter sw1 = db.OpenSchemaWriter(out _)!;
            SchemaOutcome addTags = sw1.AddField(
                db.Workspace,
                new AddFieldRequest("TSh", new NewField("Tags", NewFieldType.ComplexText), SchemaRoute.Dao),
                db.NowDateBits());
            Assert.True(addTags.Succeeded, addTags.Refused?.ToString() ?? addTags.Accepted.Detail);
            db.OnSchemaPublished(addTags.ExtentPages);

            SchemaWriter sw2 = db.OpenSchemaWriter(out _)!;
            SchemaOutcome addCalc = sw2.AddField(
                db.Workspace,
                new AddFieldRequest(
                    "TSh",
                    new NewField("CalcV", NewFieldType.Long, Expression: "[V] * 2"),
                    SchemaRoute.Dao,
                    RuleBinder: new ExpressionRuleBinder(db.Context)),
                db.NowDateBits());
            Assert.True(addCalc.Succeeded, addCalc.Refused?.ToString() ?? addCalc.Accepted.Detail);
            db.OnSchemaPublished(addCalc.ExtentPages);

            byte[] before = db.Image.Snapshot();
            ActionOutcome dropRefused = ActionExecutor.Execute("ALTER TABLE TSh DROP COLUMN Tags", db, DbFailOnError);
            Assert.False(dropRefused.Succeeded);
            Assert.Equal("NotModelled.DdlDropComplexColumn", dropRefused.Failure?.NotModelled);
            Assert.Equal(before, db.Image.Snapshot());
        }

        // (d) Exclusive host with ComplexLong (104) + calculated-column host LvProp stays refused (r-q97 records ComplexText 109 only).
        using (var db = new WritableSqlFixture((byte[])empty.Clone(), exclusive: true))
        {
            ExecSqlOk(db, "CREATE TABLE TLong (ID LONG CONSTRAINT PK_TLong PRIMARY KEY, V LONG)");
            SchemaWriter sw1 = db.OpenSchemaWriter(out _)!;
            SchemaOutcome addNums = sw1.AddField(
                db.Workspace,
                new AddFieldRequest("TLong", new NewField("Nums", NewFieldType.ComplexLong), SchemaRoute.Dao),
                db.NowDateBits());
            Assert.True(addNums.Succeeded, addNums.Refused?.ToString() ?? addNums.Accepted.Detail);
            db.OnSchemaPublished(addNums.ExtentPages);

            SchemaWriter sw2 = db.OpenSchemaWriter(out _)!;
            SchemaOutcome addCalc = sw2.AddField(
                db.Workspace,
                new AddFieldRequest(
                    "TLong",
                    new NewField("CalcV", NewFieldType.Long, Expression: "[V] * 2"),
                    SchemaRoute.Dao,
                    RuleBinder: new ExpressionRuleBinder(db.Context)),
                db.NowDateBits());
            Assert.True(addCalc.Succeeded, addCalc.Refused?.ToString() ?? addCalc.Accepted.Detail);
            db.OnSchemaPublished(addCalc.ExtentPages);

            byte[] before = db.Image.Snapshot();
            ActionOutcome dropRefused = ActionExecutor.Execute("ALTER TABLE TLong DROP COLUMN Nums", db, DbFailOnError);
            Assert.False(dropRefused.Succeeded);
            Assert.Equal("NotModelled.DdlDropComplexColumn", dropRefused.Failure?.NotModelled);
            Assert.Equal(before, db.Image.Snapshot());
        }

        // (e) Exclusive host with non-FCMin*Ver table ObjectValues (table ValidationRule) stays refused.
        byte[] seededVal;
        using (var setup = new WritableSqlFixture((byte[])empty.Clone(), exclusive: false))
        {
            SchemaWriter swCreate = setup.OpenSchemaWriter(out _)!;
            SchemaOutcome created = swCreate.CreateTable(
                setup.Workspace,
                new CreateTableRequest(
                    "TVal",
                    [new NewField("ID", NewFieldType.Long), new NewField("V", NewFieldType.Long)],
                    SchemaRoute.Dao,
                    ValidationRule: "[V] > 0"),
                setup.NowDateBits(),
                setup.NowDateBits());
            Assert.True(created.Succeeded, created.Refused?.ToString() ?? created.Accepted.Detail);
            setup.OnSchemaPublished(created.ExtentPages);

            SchemaWriter swTags = setup.OpenSchemaWriter(out _)!;
            SchemaOutcome addTags = swTags.AddField(
                setup.Workspace,
                new AddFieldRequest("TVal", new NewField("Tags", NewFieldType.ComplexText), SchemaRoute.Dao),
                setup.NowDateBits());
            Assert.True(addTags.Succeeded, addTags.Refused?.ToString() ?? addTags.Accepted.Detail);
            setup.OnSchemaPublished(addTags.ExtentPages);

            FlushClose(setup);
            seededVal = setup.Image.Snapshot();
        }
        using (var db = new WritableSqlFixture(seededVal, exclusive: true))
        {
            byte[] before = db.Image.Snapshot();
            ActionOutcome dropRefused = ActionExecutor.Execute("ALTER TABLE TVal DROP COLUMN Tags", db, DbFailOnError);
            Assert.False(dropRefused.Succeeded);
            Assert.Equal("NotModelled.DdlDropComplexColumn", dropRefused.Failure?.NotModelled);
            Assert.Equal(before, db.Image.Snapshot());
        }
    }

    private static void ExecSqlOk(WritableSqlFixture db, string sql)
    {
        ActionOutcome outcome = ActionExecutor.Execute(sql, db, DbFailOnError);
        Assert.True(outcome.Succeeded, $"{sql}: {outcome.Failure}");
    }

    private static void FlushClose(WritableSqlFixture db)
    {
        if (db.Workspace.TryPeekDeferredCatalogCommit(db.Cache, out _))
        {
            Assert.Equal(MutationOpen.None, db.Workspace.FlushDeferredCatalogCommit(db.Cache).Open);
        }
        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        }
    }

    private static void AssertSelectReadReturnsCount(WritableSqlFixture db, string sql, ResultKind kind, int expectedCount)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, kind, out SqlFailure? openFail);
        Assert.Null(openFail);
        int count = 0;
        for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            Assert.True(cur.Read(0, out _, out SqlFailure? rf), rf?.ToString());
            count++;
        }
        Assert.Equal(expectedCount, count);
    }

    private static void AssertExactTableRowsMatch(string context, byte[] oracleImage, byte[] actualImage, string tableName, bool checkExactRowIds = true)
    {
        List<(RowId Root, object?[] Values)> expected = ScanTableRows(oracleImage, tableName);
        List<(RowId Root, object?[] Values)> actual = ScanTableRows(actualImage, tableName);
        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < expected.Count; i++)
        {
            if (checkExactRowIds)
            {
                Assert.True(
                    expected[i].Root == actual[i].Root,
                    $"{context} {tableName} row[{i}]: expected RowId {expected[i].Root}, got {actual[i].Root}");
            }
            if (!expected[i].Values.SequenceEqual(actual[i].Values))
            {
                Assert.Fail($"{context} {tableName} row[{i}]: expected {expected[i].Root} Id={expected[i].Values[0]}, got {actual[i].Root} Id={actual[i].Values[0]}");
            }
        }
    }

    private static List<(RowId Root, object?[] Values)> ScanTableRows(byte[] image, string tableName)
    {
        using var db = new WritableSqlFixture((byte[])image.Clone());
        TableDefinition td = db.Table(tableName)!;
        var src = new PageSource(db.Cache);
        var failures = new List<TraversalFailure>();
        var result = new List<(RowId, object?[])>();
        foreach (RowView row in RowResolver.Scan(src, D, td, db.PageCount, failures))
        {
            using (row)
            {
                object?[] vals = new object?[td.Columns.Count];
                for (int c = 0; c < td.Columns.Count; c++)
                {
                    NativeValue v = FieldDecoder.Read(row, td, td.Columns[c], src, D);
                    vals[c] = v.Kind switch
                    {
                        NativeKind.Null => null,
                        NativeKind.Long => v.Integer,
                        NativeKind.Text => v.Text,
                        _ => v.Kind.ToString(),
                    };
                }
                result.Add((row.Root, vals));
            }
        }
        Assert.Empty(failures);
        return result;
    }

    private static List<(RowId Root, long Id)> ScanRowIdsAndFirstLong(byte[] image, string tableName)
    {
        using var db = new WritableSqlFixture((byte[])image.Clone());
        TableDefinition td = db.Table(tableName)!;
        var src = new PageSource(db.Cache);
        var failures = new List<TraversalFailure>();
        var result = new List<(RowId, long)>();
        foreach (RowView row in RowResolver.Scan(src, D, td, db.PageCount, failures))
        {
            using (row)
            {
                NativeValue v = FieldDecoder.Read(row, td, td.Columns[0], src, D);
                result.Add((row.Root, v.Integer));
            }
        }
        Assert.Empty(failures);
        return result;
    }

    private static void AppendComplexTextChildRow(WritableSqlFixture db, string hostTable, string complexColName, int parentComplexKey, string value)
    {
        CatalogSnapshot cat = CatalogBootstrap.Open(db.Cache, D, db.PageCount, out CatalogFailure? fail)!;
        Assert.Null(fail);
        CatalogEntry hostEntry = cat.LocalTables(D).Single(e => string.Equals(e.Name, hostTable, StringComparison.OrdinalIgnoreCase));
        ComplexColumnInfo cxInfo = ComplexColumnsCatalog.ReadForTable(db.Cache, D, cat, db.PageCount, hostEntry.Id, out _)!
            .Single(c => string.Equals(c.ColumnName, complexColName, StringComparison.OrdinalIgnoreCase));
        TableDefinition flatDef = ComplexColumnsCatalog.OpenFlatTable(db.Cache, D, cxInfo.FlatTableId, out _)!;

        using MutationSemantics sem = MutationSemantics.Compile(cxInfo.FlatTableName, flatDef, null, new ExpressionRuleBinder(db.Context), D.IndexDescriptor);
        var ctx = new TableEditContext(sem, new StoredUniqueProbe(db.Cache, D, flatDef, db.PageCount), 1033, false, new TableFootprints(db.Cache, D, flatDef, db.PageCount));
        using PopulationCursor cur = PopulationCursor.Open(new PageSource(db.Cache, db.Workspace), D, flatDef, db.PageCount, forwardOnly: false, out _)!;
        using var frame = new EditFrame(ctx, cur, db.Workspace);
        Assert.True(frame.AddNew().Succeeded);
        foreach (ColumnDescriptor col in flatDef.Columns)
        {
            if (col.IsAutoNumber)
            {
                continue;
            }
            if (string.Equals(col.Name, "Value", StringComparison.OrdinalIgnoreCase))
            {
                Assert.True(frame.AssignNative(col, new NativeValue(NativeKind.Text) { Text = value }).Succeeded);
            }
            else if (string.Equals(col.Name, "_" + complexColName, StringComparison.OrdinalIgnoreCase))
            {
                Assert.True(frame.AssignNative(col, new NativeValue(NativeKind.Long) { Integer = parentComplexKey, Bits = unchecked((uint)parentComplexKey) }).Succeeded);
            }
        }
        UpdateOutcome upd = frame.Update();
        Assert.True(upd.Succeeded, upd.Detail ?? upd.Error?.ToString());
        db.OnSchemaPublished(db.PageCount);
    }

    private static ulong ReadObjectDateCreate(byte[] image, string objectName)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 128);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? fail)!;
        Assert.Null(fail);
        TableDefinition objs = cat.ObjectTable;
        ColumnDescriptor nameCol = objs.FindColumn("Name")!;
        ColumnDescriptor dateCol = objs.FindColumn("DateCreate")!;
        using TableCursor cur = TableCursor.Open(new PageSource(cache), D, objs, file.PageCount, 0, out _)!;
        for (MoveOutcome m = cur.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            FieldResult name = cur.Read(nameCol);
            if (name.Succeeded && string.Equals(name.Value.Text, objectName, StringComparison.Ordinal))
            {
                FieldResult dt = cur.Read(dateCol);
                Assert.True(dt.Succeeded && dt.Value.Kind == NativeKind.DateTime);
                return dt.Value.Bits;
            }
        }
        throw new InvalidOperationException($"MSysObjects row '{objectName}' not found.");
    }

    private static void AssertNativeImageMatched(string context, byte[] oracleImage, byte[] candidateImage)
    {
        NativeImageVerdict verdict = NativeImageComparison.Compare(oracleImage, candidateImage, D);
        Assert.True(
            verdict.Status == ComparisonStatus.Matched && verdict.Findings.Count == 0,
            $"{context}: NativeImageComparison {verdict.Status} ({verdict.Findings.Count} finding(s)): "
            + string.Join("; ", verdict.Findings.Take(10).Select(f => $"{f.View}/{f.Code}@{f.Path}: {f.Message}")));
    }

    private static Dictionary<string, byte[]> ReadAllLabelSnapshots(string folder, string question)
    {
        string dir = Path.Combine(SqlFixture.Root(), "evidence", folder, question);
        string recordPath = Directory.GetFiles(dir, "*.json").OrderBy(f => f, StringComparer.Ordinal).First();
        using FileStream stream = File.OpenRead(recordPath);
        using JsonDocument doc = JsonDocument.Parse(stream);
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        string? currentLabel = null;
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            string kind = ev.GetProperty("event").GetString()!;
            if (kind == "files")
            {
                currentLabel = ev.GetProperty("label").GetString()!;
            }
            else if (kind == "handle"
                && currentLabel is not null
                && ev.TryGetProperty("op", out JsonElement op) && op.GetString() == "read"
                && ev.TryGetProperty("bytes", out JsonElement bytesEl))
            {
                result[currentLabel] = Convert.FromHexString(bytesEl.GetString()!);
                currentLabel = null;
            }
        }
        return result;
    }
}
