using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Transactions;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 23 catalog/DDL index build validation and SQL/Expressions follow-ups
/// (W-06, W-07, R-CAT-1, R-SQL-1, R-SORT-3).
/// </summary>
public sealed class Wave23CatSqlIdxDdlTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string RqCursorDaoMainSha = "37cb1596da09f7b6ba43f90571a8d381a057852eb7d762c73044c0a839134012";
    private const string Rq2CursorDaoMainSha = "1473d5a4c26300ae8206b5c014d9179b424cca71dfbb02144ed21ce064d473c2";
    private const string Rq2AdoMiscMainSha = "dfe5bf3ce6e08aeb6e9f3b4edb71b33feda26e2cd4b1380709b9bfb6ef642c5b";
    private const string Rado1bMainSha = "612dea90cd639ee52fd6abacf9033b19957eb30aa50f187b3774d50a74e33ea7";
    private const string RfixWireAdo5Sha = "f0e5a1384126593d7cd78696de7102db28c8d805a628e7789fe3b9ec4fa81cb3";
    private const string RfixWireAdoFdecDaoPutSha = "a52d39cecc9d61a545bca35995a2a95bfbba7b47773539d01650431f0ccebd19";

    private const string Sort3bMixSha = "b2ce06328efc99cd7f9d422ec16f173656f75b0a23dce96912884ede2cd8fe51";
    private const string Sort3bLgSha = "a9f42cfc94a8907aaa00c139401d8f1a6b5e0619e284de100e3dbbfd9610e629";
    private const string Sort3bMemoSha = "75c5396af6bc118572f97337ae8f3033df537b73c2da936c866ecb52164afd6c";
    private const string Sort3KeysAccdbSha = "1969595a7bf160ed36ce7ce610a78a5ae4385f66a945e1fb57cbd0346eeab7e1";
    private const string Sort3KeysMdbSha = "c5f0617ab966c6d48ccfb8043bfff93c513b43cbc663b3d1a8f4b85e0a101919";
    private const string Sort3CorpusAccdbSha = "433b610ae464f91cac0b1c0fe1b261b3db57b1e01e0177cd2045591ead422f3a";
    private const string Sort3CorpusMdbSha = "3e2357003d810aa2065a6ce8ab49034dae83b23885abdeeacca3619087bccc0c";
    private const string Rq3SqlMainSha = "f1d52fdbd7e5ea6db7b891d3a571671745b3c00a85f26b36df01a1cc5f7828c9";

    [Theory]
    [InlineData(RqCursorDaoMainSha, "Ib1", "UxA", "UxC", true)]
    [InlineData(RqCursorDaoMainSha, "Ib2", "UxB", "UxC", true)]
    [InlineData(Rq2CursorDaoMainSha, "IbA", "UxA", "UxC", false)]
    [InlineData(Rq2CursorDaoMainSha, "IbB", "UxB", "UxC", false)]
    public void CreateIndex_disallow_null_3058_precedes_duplicate_3022_regardless_of_row_or_key_order(
        string fixtureSha,
        string table,
        string disallowNullIndex,
        string duplicateIndex,
        bool hasCleanTailExtent)
    {
        // evidence/r-q-cursor-dao/index-build-order-failure (calls #10, #20 -> 3058; #30 -> 3022) &
        // evidence/r-q2-cursor-dao/index-null-sorts-after-duplicate (call #11 -> 3058 even when Null key sorts after duplicate).
        using (var daoDb = new WritableSqlFixture(fixtureSha))
        {
            SchemaWriter writer = daoDb.OpenSchemaWriter(out string? err)!;
            Assert.Null(err);
            var req = new CreateIndexRequest(
                table,
                new NewIndex(disallowNullIndex, ["A", "B"], PrimaryKey: false, Unique: true, DisallowNull: true),
                SchemaRoute.Dao);
            if (hasCleanTailExtent)
            {
                SchemaOutcome daoDisallow = writer.CreateIndex(daoDb.Workspace, req, daoDb.NowDateBits());
                Assert.Equal(3058, daoDisallow.Refused?.Error);
            }
            else
            {
                // r-q2-cursor-dao-main.accdb has an interior free page (125 < 192: R-CRASH-1 CRASH-ORDER Open)
                // preventing 32-page tail reservation; acceptsError probe still verifies Null (3058) wins over 3022.
                SchemaOutcome probed = writer.CreateIndex(daoDb.Workspace, req, daoDb.NowDateBits(), acceptsError: _ => false);
                Assert.Equal(3058, probed.Refused?.Error);
            }
        }

        using var sqlDb = new WritableSqlFixture(fixtureSha);
        byte[] startBytes = sqlDb.Image.Snapshot();

        if (hasCleanTailExtent)
        {
            // r-q57-ready-gate/idx-disallow-null-3058-accdb (df99dec5f1), r-q-cursor-dao/index-build-order-failure (#10):
            // fresh-session DISALLOW NULL returns ACE 3058, reserves the 32-page session extent + 1 rolled-back page,
            // and subsequent duplicates (3022) and DISALLOW NULL (3058) continue flushing/consuming that extent.
            ActionOutcome freshDisallow = ActionExecutor.Execute(
                $"CREATE UNIQUE INDEX {disallowNullIndex} ON {table} (A, B) WITH DISALLOW NULL",
                sqlDb);
            Assert.False(freshDisallow.Succeeded);
            Assert.False(freshDisallow.Failure?.IsNotModelled);
            Assert.Equal(3058, freshDisallow.Failure?.Number);

            ActionOutcome dupOutcome = ActionExecutor.Execute(
                $"CREATE UNIQUE INDEX {duplicateIndex} ON {table} (A, B)",
                sqlDb);
            Assert.False(dupOutcome.Succeeded);
            Assert.False(dupOutcome.Failure?.IsNotModelled);
            Assert.Equal(3022, dupOutcome.Failure?.Number);

            ActionOutcome postResDisallow = ActionExecutor.Execute(
                $"CREATE UNIQUE INDEX {disallowNullIndex} ON {table} (A, B) WITH DISALLOW NULL",
                sqlDb);
            Assert.False(postResDisallow.Succeeded);
            Assert.False(postResDisallow.Failure?.IsNotModelled);
            Assert.Equal(3058, postResDisallow.Failure?.Number);
        }
        else
        {
            // evidence/r-q72-polish-ready-gate/interior-free-multi-ddl-and-index-accdb (r-q72-q1.a1.json calls 32, 37, 42):
            // failed DISALLOW NULL 3058 over 1..2 interior free pages (125..127 < 192) returns ACE 3058, transiently marks
            // page 1:4047 while open, and restores page 1 at Close with clean PublishCloseCommit.
            ActionOutcome postActivityDisallow = ActionExecutor.Execute(
                $"CREATE UNIQUE INDEX {disallowNullIndex} ON {table} (A, B) WITH DISALLOW NULL",
                sqlDb);
            Assert.False(postActivityDisallow.Succeeded);
            Assert.False(postActivityDisallow.Failure?.IsNotModelled);
            Assert.Equal(3058, postActivityDisallow.Failure?.Number);
            Assert.Equal(default, sqlDb.Workspace.PublishCloseCommit(sqlDb.Cache).Open);
        }
    }

    [Fact]
    public void CreateIndex_null_sorting_after_duplicate_returns_3058_with_full_rollback_on_clean_db()
    {
        // Clean accdb reproduction of r-q2-cursor-dao/index-null-sorts-after-duplicate (IbA: duplicate (1,1) before Null (9,Null)):
        using var setupDb = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE IbA (A LONG, B LONG)", setupDb).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO IbA (A, B) VALUES (1, 1)", setupDb).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO IbA (A, B) VALUES (1, 1)", setupDb).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO IbA (A, B) VALUES (9, NULL)", setupDb).Succeeded);
        Assert.Equal(default, setupDb.Workspace.PublishCloseCommit(setupDb.Cache).Open);
        byte[] cleanBytes = setupDb.Image.Snapshot();

        using var daoDb = new WritableSqlFixture(cleanBytes);
        SchemaWriter writer = daoDb.OpenSchemaWriter(out _)!;
        SchemaOutcome daoOutcome = writer.CreateIndex(
            daoDb.Workspace,
            new CreateIndexRequest("IbA", new NewIndex("UxA", ["A", "B"], PrimaryKey: false, Unique: true, DisallowNull: true), SchemaRoute.Dao),
            daoDb.NowDateBits());
        Assert.Equal(3058, daoOutcome.Refused?.Error);
    }

    [Fact]
    public void CreateIndex_unique_text_admits_existing_nulls_and_keeps_unrecorded_post_ddl_3022_open()
    {
        // evidence/r-fix-fmt-sort/sort3b-existing-nulls-isolated (E_uk: CREATE UNIQUE INDEX UX ON E_uk (K) on TEXT(20), 7 rows from BK -> DistinctCount = 5)
        using (var db = new WritableSqlFixture(EmptyAccdbSha))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE E_uk (K TEXT(20), N LONG)", db).Succeeded);
            foreach (string sql in (string[])
                [
                    "INSERT INTO E_uk (K, N) VALUES (NULL, 1)",
                    "INSERT INTO E_uk (K, N) VALUES (NULL, 2)",
                    "INSERT INTO E_uk (K, N) VALUES (NULL, 3)",
                    "INSERT INTO E_uk (K, N) VALUES ('a', 4)",
                    "INSERT INTO E_uk (K, N) VALUES ('b', 5)",
                    "INSERT INTO E_uk (K, N) VALUES ('', 6)",
                    "INSERT INTO E_uk (K, N) VALUES ('c', 7)",
                ])
            {
                Assert.True(ActionExecutor.Execute(sql, db).Succeeded);
            }

            ActionOutcome ux = ActionExecutor.Execute("CREATE UNIQUE INDEX UX ON E_uk (K)", db);
            Assert.True(ux.Succeeded, ux.Failure?.ToString());

            TableDefinition eUk = db.Table("E_uk")!;
            LogicalIndex logUx = Assert.Single(eUk.LogicalIndexes);
            Assert.Equal("UX", logUx.Name);
            PhysicalIndex physUx = Assert.Single(eUk.PhysicalIndexes);
            Assert.True(physUx.Unique(FormatDescriptor.Jet4Family.IndexDescriptor));
            Assert.Equal(5u, physUx.UniqueEntryCount);
            Assert.Equal(7u, physUx.EntryCount);
        }

        // evidence/r-sort-3b/index-on-existing-nulls (call #46 CREATE UNIQUE INDEX UX1 ON X (K) -> 3022):
        // BuildIndexLeaf now scans past Null Text rows to hit the duplicate key (3022), while post-DDL
        // 0-byte 3022 in a single-table CREATE+INSERT session stays refused as NotModelled.SchemaAccept.Publication.
        using (var dupDb = new WritableSqlFixture(EmptyAccdbSha))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE X (K TEXT(20), N LONG)", dupDb).Succeeded);
            foreach (string sql in (string[])
                [
                    "INSERT INTO X (K, N) VALUES (NULL, 1)",
                    "INSERT INTO X (K, N) VALUES ('dup', 2)",
                    "INSERT INTO X (K, N) VALUES (NULL, 3)",
                    "INSERT INTO X (K, N) VALUES ('dup', 4)",
                ])
            {
                Assert.True(ActionExecutor.Execute(sql, dupDb).Succeeded);
            }

            byte[] before = dupDb.Image.Snapshot();
            ActionOutcome dupFail = ActionExecutor.Execute("CREATE UNIQUE INDEX UX1 ON X (K)", dupDb);
            Assert.False(dupFail.Succeeded);
            Assert.Equal("NotModelled.SchemaAccept.Publication", dupFail.Failure?.NotModelled);
            Assert.Contains("3022", dupFail.Failure?.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("UNIQUE 0x0A Null keys is not recorded", dupFail.Failure?.Message, StringComparison.Ordinal);
            Assert.Equal(before, dupDb.Image.Snapshot());
        }
    }

    [Fact]
    public void CreateIndex_dao_ole_field_refuses_3409_and_memo_succeeds()
    {
        // evidence/r-q-cursor-dao/index-nonindexable-types call #31 (ixs.Append(IxDaoO) -> 3409) and
        // evidence/r-q60-ready-gate/dao-indexes-flags-and-nonindexable-accdb (IxDaoMemo succeeds).
        using var db = new WritableSqlFixture(RqCursorDaoMainSha);
        byte[] startBytes = db.Image.Snapshot();
        SchemaWriter writer = db.OpenSchemaWriter(out string? err)!;
        Assert.Null(err);

        SchemaOutcome oleOutcome = writer.CreateIndex(
            db.Workspace,
            new CreateIndexRequest("Ob", new NewIndex("IxDaoO", ["O"], PrimaryKey: false), SchemaRoute.Dao),
            db.NowDateBits());
        Assert.Equal(new SchemaRefusal(3409, "O"), oleOutcome.Refused);
        Assert.False(oleOutcome.PublishedAny);
        Assert.Equal(startBytes, db.Image.Snapshot());

        SchemaOutcome memoOutcome = writer.CreateIndex(
            db.Workspace,
            new CreateIndexRequest("Ob", new NewIndex("IxDaoMm", ["Mm"], PrimaryKey: false), SchemaRoute.Dao),
            db.NowDateBits());
        Assert.True(memoOutcome.Succeeded, memoOutcome.Refused?.NotWritten ?? memoOutcome.Accepted.Detail);
        Assert.True(memoOutcome.PublishedAny);
        db.OnSchemaPublished(memoOutcome.ExtentPages);
        TableDefinition ob = db.Table("Ob")!;
        Assert.Contains(ob.LogicalIndexes, ix => ix.Name == "IxDaoMm");
    }

    [Fact]
    public void Update_unknown_unqualified_set_column_fails_3061_while_qualified_stays_open()
    {
        // evidence/r-q2-ado-misc/ado-recordsaffected-byref calls #110, #117:
        // UPDATE K SET NoSuchColumn = 1 -> 0x80040E10 "No value given for one or more required parameters." (ACE 3061).
        using var db = new WritableSqlFixture(Rq2AdoMiscMainSha);
        byte[] startBytes = db.Image.Snapshot();

        ActionOutcome outcome = ActionExecutor.Execute("UPDATE K SET NoSuchColumn = 1", db, options: 1);
        Assert.False(outcome.Succeeded);
        Assert.False(outcome.Failure?.IsNotModelled);
        Assert.Equal(3061, outcome.Failure?.Number);
        Assert.Equal("Too few parameters. Expected 1.", outcome.Failure?.Message);
        Assert.Equal(startBytes, db.Image.Snapshot());

        ActionOutcome qualified = ActionExecutor.Execute("UPDATE K SET K.NoSuchColumn = 1", db, options: 1);
        Assert.False(qualified.Succeeded);
        Assert.Equal("NotModelled.UnknownUpdateColumn", qualified.Failure?.NotModelled);

        ActionOutcome multi = ActionExecutor.Execute("UPDATE K SET V = 1, NoSuchColumn = 1", db, options: 1);
        Assert.False(multi.Succeeded);
        Assert.Equal("NotModelled.UnknownUpdateColumn", multi.Failure?.NotModelled);
        Assert.Equal(startBytes, db.Image.Snapshot());
    }

    [Fact]
    public void Fields_meta_expressions_cdec_single_arg_fails_3075_and_clock_functions_bind_and_evaluate()
    {
        // evidence/r-ado-1b/fields-meta-expressions calls #83/#100 (CDec(L) -> 3075) and #15 (Now() -> Type 8 Date).
        var db = new SqlFixture(Rado1bMainSha);

        using BoundSelect? cdecPlan = BoundSelect.Prepare("SELECT CDec(L) AS x1 FROM T WHERE ID = 1", db, out SqlFailure? cdecFailure);
        Assert.Null(cdecPlan);
        Assert.NotNull(cdecFailure);
        Assert.False(cdecFailure!.IsNotModelled);
        Assert.Equal(3075, cdecFailure.Number);
        Assert.Equal("Wrong number of arguments used with function in query expression 'CDec(L'.", cdecFailure.Message);

        var fixedNow = new DateTime(2026, 4, 5, 13, 45, 29);
        using IDisposable clock = CalcDb.Expressions.ExpressionProgram.PushClock(() => fixedNow);

        using BoundSelect? nowPlan = BoundSelect.Prepare(
            "SELECT L + 1 AS e1, Now() AS e18, Date() AS d1, Time() AS t1 FROM T ORDER BY ID",
            db,
            out SqlFailure? nowFailure);
        Assert.Null(nowFailure);
        Assert.NotNull(nowPlan);
        Assert.Equal(4, nowPlan.Columns.Count);
        for (int i = 1; i <= 3; i++)
        {
            Assert.Equal(8, nowPlan.Columns[i].FieldType);
            Assert.Null(nowPlan.Columns[i].Size);
            Assert.Equal("", nowPlan.Columns[i].SourceTable);
            Assert.Equal("", nowPlan.Columns[i].SourceField);
        }

        // evidence/r-expr-1/runtime-rnd-now calls 37..39: Now() evaluates to identical VT_DATE across all rows.
        using SelectCursor? cur = SelectCursor.Open(nowPlan, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
        Assert.Null(openFail);
        Assert.NotNull(cur);
        double expectedNow = new DateTime(2026, 4, 5, 13, 45, 29).ToOADate();
        double expectedDate = new DateTime(2026, 4, 5, 0, 0, 0).ToOADate();
        double expectedTime = new DateTime(1899, 12, 30, 13, 45, 29).ToOADate();
        int rows = 0;
        while (cur.MoveNext() == MoveOutcome.Moved)
        {
            rows++;
            Assert.True(cur.Read(1, out NativeVariant nv, out _));
            Assert.Equal(VarType.Date, nv.Type);
            Assert.Equal(expectedNow, nv.Double);
            Assert.True(cur.Read(2, out NativeVariant dv, out _));
            Assert.Equal(VarType.Date, dv.Type);
            Assert.Equal(expectedDate, dv.Double);
            Assert.True(cur.Read(3, out NativeVariant tv, out _));
            Assert.Equal(VarType.Date, tv.Type);
            Assert.Equal(expectedTime, tv.Double);
        }
        Assert.True(rows >= 2);
    }

    [Fact]
    public void Timer_sql_select_projects_field_type_7_double_and_wrong_arity_fails_3075()
    {
        // evidence/r-wire/expr-clock-random #5/#10 & evidence/r-q72-polish-ready-gate/timer-find-ado-dao-defaults-accdb #19/#27/#36:
        // SELECT Timer() AS T1 projects FieldType=7 (dbDouble, Size=8, CollatingOrder=1033, no SourceTable/SourceField)
        // with Single-quantized Double values; Timer(1) fails bind with ACE 3075.
        var db = new SqlFixture(Rado1bMainSha);

        using BoundSelect? badPlan = BoundSelect.Prepare("SELECT Timer(1) AS T1 FROM T WHERE ID = 1", db, out SqlFailure? badFail);
        Assert.Null(badPlan);
        Assert.NotNull(badFail);
        Assert.False(badFail!.IsNotModelled);
        Assert.Equal(3075, badFail.Number);

        var fixedNow = new DateTime(2026, 12, 5, 2, 53, 48, 827);
        double expected = (double)(float)fixedNow.TimeOfDay.TotalSeconds;
        using IDisposable clock = CalcDb.Expressions.ExpressionProgram.PushClock(() => fixedNow);

        using BoundSelect? plan = BoundSelect.Prepare("SELECT Timer() AS T1 FROM T ORDER BY ID", db, out SqlFailure? prepFail);
        Assert.Null(prepFail);
        Assert.NotNull(plan);
        Assert.Single(plan.Columns);
        Assert.Equal("T1", plan.Columns[0].Name);
        Assert.Equal(7, plan.Columns[0].FieldType);
        Assert.Null(plan.Columns[0].Size);
        Assert.Equal("", plan.Columns[0].SourceTable);
        Assert.Equal("", plan.Columns[0].SourceField);

        using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
        Assert.Null(openFail);
        Assert.NotNull(cur);
        Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
        Assert.True(cur.Read(0, out NativeVariant v, out _));
        Assert.Equal(VarType.R8, v.Type);
        Assert.Equal(expected, v.Double);
    }

    public static TheoryData<string, string, string[]> RowOrderSnapshotAdmittedCases() => new()
    {
        { "r-sort-3b/mix-order-c", Sort3bMixSha, ["SELECT ID FROM MC ORDER BY K, V1", "SELECT ID FROM MC ORDER BY V1, K", "SELECT ID FROM MC ORDER BY K DESC, V1", "SELECT ID FROM MC ORDER BY K, V1 DESC", "SELECT ID FROM MC ORDER BY K DESC, V1 DESC"] },
        { "r-sort-3b/mix-order-d", Sort3bMixSha, ["SELECT ID FROM MD ORDER BY K, V1", "SELECT ID FROM MD ORDER BY V1, K", "SELECT ID FROM MD ORDER BY K DESC, V1", "SELECT ID FROM MD ORDER BY K, V1 DESC", "SELECT ID FROM MD ORDER BY K DESC, V1 DESC"] },
        { "r-sort-3b/mix-order-n", Sort3bMixSha, ["SELECT ID FROM MN ORDER BY K, V1", "SELECT ID FROM MN ORDER BY V1, K", "SELECT ID FROM MN ORDER BY K DESC, V1", "SELECT ID FROM MN ORDER BY K, V1 DESC", "SELECT ID FROM MN ORDER BY K DESC, V1 DESC"] },
        { "r-sort-3b/mix-order-r", Sort3bMixSha, ["SELECT ID FROM MR ORDER BY K, V1", "SELECT ID FROM MR ORDER BY V1, K", "SELECT ID FROM MR ORDER BY K DESC, V1", "SELECT ID FROM MR ORDER BY K, V1 DESC", "SELECT ID FROM MR ORDER BY K DESC, V1 DESC"] },
        { "r-sort-3b/mix-order-y", Sort3bMixSha, ["SELECT ID FROM MY ORDER BY K, V1", "SELECT ID FROM MY ORDER BY V1, K", "SELECT ID FROM MY ORDER BY K DESC, V1", "SELECT ID FROM MY ORDER BY K, V1 DESC", "SELECT ID FROM MY ORDER BY K DESC, V1 DESC"] },
        { "r-sort-3b/lg-sql-order", Sort3bLgSha, ["SELECT ID FROM T ORDER BY K", "SELECT ID FROM T ORDER BY K DESC", "SELECT TOP 5 ID FROM T ORDER BY K", "SELECT TOP 5 ID FROM T ORDER BY K DESC", "SELECT ID FROM T0 ORDER BY K", "SELECT ID FROM T0 ORDER BY K DESC"] },
        { "r-sort-3b/memo-order-sql", Sort3bMemoSha, ["SELECT ID FROM MM ORDER BY MK", "SELECT ID FROM MM ORDER BY MK DESC", "SELECT ID FROM MM ORDER BY TK", "SELECT ID FROM MM ORDER BY TK DESC"] },
        { "r-sort-3/keys-order-sql-accdb", Sort3KeysAccdbSha, ["SELECT ID FROM LK ORDER BY K, N", "SELECT ID FROM LK ORDER BY K DESC, N DESC", "SELECT ID FROM FR ORDER BY K, N"] },
        { "r-sort-3/keys-order-sql-mdb", Sort3KeysMdbSha, ["SELECT ID FROM LK ORDER BY K, N", "SELECT ID FROM LK ORDER BY K DESC, N DESC", "SELECT ID FROM FR ORDER BY K, N"] },
        { "r-sort-3/order-sql-accdb", Sort3CorpusAccdbSha, ["SELECT ID FROM T ORDER BY K", "SELECT ID FROM T ORDER BY K DESC", "SELECT ID FROM T2 ORDER BY K", "SELECT ID FROM U ORDER BY K", "SELECT ID FROM U ORDER BY K DESC"] },
        { "r-sort-3/order-sql-mdb", Sort3CorpusMdbSha, ["SELECT ID FROM T ORDER BY K", "SELECT ID FROM T ORDER BY K DESC", "SELECT ID FROM T2 ORDER BY K", "SELECT ID FROM U ORDER BY K", "SELECT ID FROM U ORDER BY K DESC"] },
        { "r-q3-sql/ties-t50", Rq3SqlMainSha, ["SELECT ID, K FROM T50 ORDER BY K", "SELECT ID, K FROM T50 ORDER BY K DESC"] },
        { "r-q3-sql/ties-t200", Rq3SqlMainSha, ["SELECT ID, K FROM T200 ORDER BY K", "SELECT ID, K FROM T200 ORDER BY K DESC"] },
        { "r-q3-sql/ties-t1000", Rq3SqlMainSha, ["SELECT ID, K FROM T1000 ORDER BY K", "SELECT ID, K FROM T1000 ORDER BY K DESC"] },
    };

    [Fact]
    public void Mix_order_b_15_row_snapshot_ties_replay_zero_mismatches()
    {
        // r-sort-3b/mix-order-b has 15 rows (<= 15 threshold from r-q62 roworder-snapshot-ties-and-top-accdb 3366f553c4.a1).
        var replay = new SelectReplayTests.Replay("r-sort-3b/mix-order-b/r-sort-3b.mix-order-b.d15681ab36.a1.json");
        replay.Run();
        Assert.Empty(replay.Mismatches);
        Assert.True(replay.Matched > 0);
        Assert.DoesNotContain(replay.Open, o => o.Contains("NotModelled.RowOrder", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(RowOrderSnapshotAdmittedCases))]
    public void Snapshot_sort_ties_over_15_rows_execute_without_row_order_refusal(
        string question,
        string fixtureSha,
        string[] sqls)
    {
        // Wave 159 Track 2: non-Memo Snapshot >= 16 distinct-key sorts use ACE 16's exact Hoare quicksort + insertion-sort
        // permutation (verified verbatim against all sealed records in Wave159N16QSortRowOrderTests).
        var db = new SqlFixture(fixtureSha);
        foreach (string sql in sqls)
        {
            using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
            Assert.True(bindFail is null, $"{question} '{sql}': {bindFail}");
            using SelectCursor? cursor = SelectCursor.Open(plan!, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
            Assert.True(openFail is null, $"{question} '{sql}': {openFail}");
            Assert.NotNull(cursor);

            int rows = 0;
            while (!cursor!.Eof)
            {
                Assert.True(cursor.Read(0, out _, out SqlFailure? readFail), $"{question} '{sql}': {readFail}");
                rows++;
                cursor.MoveNext();
            }
            Assert.True(rows > 0, $"{question} '{sql}': expected rows");
        }
    }

    [Fact]
    public void Memo_order_by_distinct_key_ties_still_stop_at_row_order_on_cursor_value_read()
    {
        // Book v1.3 RC-66 (SemanticContract): multi-key Memo ORDER BY with remaining distinct-key ties succeeds
        // deterministically with exact row-multiset completeness.
        var db = new SqlFixture(Sort3bMemoSha);
        var expectedIds = new List<int>();
        using (BoundSelect? basePlan = BoundSelect.Prepare("SELECT ID FROM MM", db, out SqlFailure? bf))
        {
            Assert.Null(bf);
            using SelectCursor? baseCur = SelectCursor.Open(basePlan!, db, ResultKind.Snapshot, null, out SqlFailure? of);
            Assert.Null(of);
            while (!baseCur!.Eof)
            {
                Assert.True(baseCur.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
                expectedIds.Add((int)v.Int64);
                baseCur.MoveNext();
            }
        }
        expectedIds.Sort();
        foreach (string sql in new[] { "SELECT ID FROM MM ORDER BY MK, TK", "SELECT ID FROM MM ORDER BY MK DESC, TK DESC" })
        {
            using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
            Assert.True(bindFail is null, sql);
            using SelectCursor? cursor = SelectCursor.Open(plan!, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
            Assert.True(openFail is null, sql);
            Assert.NotNull(cursor);

            var actualIds = new List<int>();
            while (!cursor!.Eof)
            {
                Assert.True(cursor.Read(0, out NativeVariant v, out SqlFailure? readFail), $"{sql}: {readFail}");
                actualIds.Add((int)v.Int64);
                cursor.MoveNext();
            }
            actualIds.Sort();
            Assert.Equal(expectedIds, actualIds);
        }
    }

    [Fact]
    public void Stored_decimal_arithmetic_field_types_match_fields_meta_and_fdec_records()
    {
        // evidence/r-fix-wire-ado/fields-meta-decimal-expressions (calls 49..214):
        // N is DECIMAL(18, 4) = 3.1250 on K WHERE ID = 1.
        var ado5Db = new SqlFixture(RfixWireAdo5Sha);
        (string Sql, decimal Expected)[] ado5Cases =
        [
            ("SELECT N + 1 AS x1 FROM K WHERE ID = 1", 4.1250m),
            ("SELECT N / 2 AS x3 FROM K WHERE ID = 1", 1.5625m),
            ("SELECT -N AS x4 FROM K WHERE ID = 1", -3.1250m),
            ("SELECT N + N AS x5 FROM K WHERE ID = 1", 6.2500m),
        ];
        foreach ((string sql, decimal expected) in ado5Cases)
        {
            using BoundSelect? plan = BoundSelect.Prepare(sql, ado5Db, out SqlFailure? bindFail);
            Assert.Null(bindFail);
            ResultColumn col = plan!.Columns[0];
            Assert.Equal(ColumnTypeRule.Bound, col.TypeRule);
            Assert.Equal(20, col.FieldType);
            Assert.Equal((byte)18, col.DecimalPrecision);
            Assert.Equal((byte)4, col.DecimalScale);
            using SelectCursor? cur = SelectCursor.Open(plan, ado5Db, ResultKind.Dynaset, null, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.False(cur!.Eof);
            Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? readFail), $"{sql}: {readFail}");
            Assert.Equal(VarType.Decimal, v.Type);
            Assert.Equal(expected, OwnedVariant.ReadDecimal(v).ToDecimal());
        }

        // N * 1.5 AS x2 is ADO Type 5 (Double) / VT_R8 = 4.6875 in fields-meta-decimal-expressions (calls 83..114);
        // FieldType is 7 (Double) while TypeRule remains NotModelled (inner VarType not recorded).
        using (BoundSelect? mulDecLit = BoundSelect.Prepare("SELECT N * 1.5 AS x2 FROM K WHERE ID = 1", ado5Db, out SqlFailure? mulFail))
        {
            Assert.Null(mulFail);
            Assert.Equal(ColumnTypeRule.NotModelled, mulDecLit!.Columns[0].TypeRule);
            Assert.Equal(7, mulDecLit.Columns[0].FieldType);
            Assert.Equal("NotModelled.ExpressionFieldType", mulDecLit.Columns[0].TypeOpen);
            using SelectCursor? cur = SelectCursor.Open(mulDecLit, ado5Db, ResultKind.Dynaset, null, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.False(cur!.Eof);
            Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? readFail), $"x2: {readFail}");
            Assert.Equal(VarType.R8, v.Type);
            Assert.Equal(4.6875, v.Double);
        }

        // evidence/r-fix-wire-ado/create-fdec-dao-put & create-fdec-sql-literal (calls 185..284 / 130..225):
        // FDecS DECIMAL(18,4) and FDecI DECIMAL(28,0) arithmetic & Sum() report DAO Field.Type = 20 and exact VT_DECIMAL values.
        var fdecDb = new SqlFixture(RfixWireAdoFdecDaoPutSha);
        (string Sql, int RowIndex, decimal ExpectedNonNull)[] fdecSqls =
        [
            ("SELECT FDecS + 1 AS V FROM WD ORDER BY ID", 0, 2.5000m),
            ("SELECT FDecS * 3 AS V FROM WD ORDER BY ID", 0, 4.5000m),
            ("SELECT FDecS / 3 AS V FROM WD ORDER BY ID", 0, 0.5m),
            ("SELECT -FDecS AS V FROM WD ORDER BY ID", 0, -1.5000m),
            ("SELECT FDecS + FDecS AS V FROM WD ORDER BY ID", 0, 3.0000m),
            ("SELECT FDecI + 1 AS V FROM WD ORDER BY ID", 6, 7922816251426433759354395034m),
            ("SELECT FDecI * 2 AS V FROM WD ORDER BY ID", 6, 15845632502852867518708790066m),
            ("SELECT FDecI / 7 AS V FROM WD ORDER BY ID", 6, 1131830893060919108479199290.4m),
            ("SELECT Sum(FDecS) AS V FROM WD", 0, 12345678901243.6677m),
            ("SELECT Sum(FDecI) AS V FROM WD", 0, 7922816251426433759354395033m),
        ];
        foreach ((string sql, int rowIndex, decimal expected) in fdecSqls)
        {
            using BoundSelect? plan = BoundSelect.Prepare(sql, fdecDb, out SqlFailure? bindFail);
            Assert.Null(bindFail);
            ResultColumn col = plan!.Columns[0];
            Assert.Equal(ColumnTypeRule.Bound, col.TypeRule);
            Assert.Equal(20, col.FieldType);
            using SelectCursor? cur = SelectCursor.Open(plan, fdecDb, ResultKind.Snapshot, null, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.Equal(20, cur!.FieldType(0, out _));
            int row = 0;
            bool verifiedTarget = false;
            while (!cur.Eof)
            {
                Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? readFail), $"{sql} row {row}: {readFail}");
                if (row == rowIndex)
                {
                    Assert.Equal(VarType.Decimal, v.Type);
                    Assert.Equal(expected, OwnedVariant.ReadDecimal(v).ToDecimal());
                    verifiedTarget = true;
                }
                else if (v.Type != VarType.Null)
                {
                    Assert.Equal(VarType.Decimal, v.Type);
                }
                row++;
                cur.MoveNext();
            }
            Assert.True(verifiedTarget, $"{sql}: missing expected row {rowIndex}");
        }

        // evidence/r-fix-expr-sql/dec-mixed-precedence & dec-fixed-point-fidelity:
        const string rFixExprSqlSha = "14e62bb80b399f2f7110153e276e8f44d3c244e57506f40dacf1d6ffd3fe9bbf";
        var valsDb = new SqlFixture(rFixExprSqlSha);
        (string Sql, int ExpectedFieldType, bool ExpectDecimal, decimal ExpectedDec, double ExpectedDbl)[] valsCases =
        [
            ("SELECT M + 0 AS v FROM Vals", 20, true, -1844674407370955.1621m, 0),
            ("SELECT M * 1 AS v FROM Vals", 20, true, -1844674407370955.1621m, 0),
            ("SELECT M / 1 AS v FROM Vals", 20, true, -1844674407370955.1621m, 0),
            ("SELECT M + L AS v FROM Vals", 20, true, -1844672259887308.1621m, 0),
            ("SELECT M * L AS v FROM Vals", 20, true, -3961408123868542473379984.1787m, 0),
            ("SELECT M + C AS v FROM Vals", 20, true, -1844674407370942.8165m, 0),
            ("SELECT C + M AS v FROM Vals", 20, true, -1844674407370942.8165m, 0),
            ("SELECT M + D AS v FROM Vals", 7, false, 0m, -1844674407370952.8),
            ("SELECT D + M AS v FROM Vals", 7, false, 0m, -1844674407370952.8),
            ("SELECT M * C AS v FROM Vals", 7, false, 0m, -22773612363638864.0),
        ];
        foreach ((string sql, int expectedFieldType, bool expectDecimal, decimal expectedDec, double expectedDbl) in valsCases)
        {
            using BoundSelect? plan = BoundSelect.Prepare(sql, valsDb, out SqlFailure? bindFail);
            Assert.Null(bindFail);
            Assert.Equal(expectedFieldType, plan!.Columns[0].FieldType);
            using SelectCursor? cur = SelectCursor.Open(plan, valsDb, ResultKind.Snapshot, null, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.True(cur!.Read(0, out NativeVariant v, out SqlFailure? readFail), $"{sql}: {readFail}");
            if (expectDecimal)
            {
                Assert.Equal(VarType.Decimal, v.Type);
                Assert.Equal(expectedDec, OwnedVariant.ReadDecimal(v).ToDecimal());
            }
            else
            {
                Assert.Equal(VarType.R8, v.Type);
                Assert.Equal(expectedDbl, v.Double);
            }
        }
        // VarType(M + L), VarType(M * L), VarType(M + C), VarType(C + M), VarType(M + D), VarType(D + M) are all 14 (VT_DECIMAL).
        using (BoundSelect? vtPlan = BoundSelect.Prepare("SELECT VarType(M + L) AS vt1, VarType(M * L) AS vt2, VarType(M + C) AS vt3, VarType(M + D) AS vt4 FROM Vals", valsDb, out SqlFailure? vtFail))
        {
            Assert.Null(vtFail);
            using SelectCursor? cur = SelectCursor.Open(vtPlan!, valsDb, ResultKind.Snapshot, null, out SqlFailure? openFail);
            Assert.Null(openFail);
            for (int i = 0; i < 4; i++)
            {
                Assert.True(cur!.Read(i, out NativeVariant v, out _));
                Assert.Equal(14, (int)v.Int64);
            }
        }

        // evidence/r-q-expr-sql/dec-scale-compare (DT.a (28,4), DT.b (28,20), DT.c (28,28)):
        const string rQExprSqlSha = "bd6c4e90988859170c0750bd1982c30a7ea8e484c1fbc81478c25ffcf7198f5a";
        var dtDb = new SqlFixture(rQExprSqlSha);
        using (BoundSelect? abPlan = BoundSelect.Prepare("SELECT id, a + b AS s, a * b AS m, a - b AS d FROM DT ORDER BY id", dtDb, out SqlFailure? abFail))
        {
            Assert.Null(abFail);
            for (int i = 1; i <= 3; i++)
            {
                Assert.Equal(7, abPlan!.Columns[i].FieldType);
            }
            using SelectCursor? cur = SelectCursor.Open(abPlan!, dtDb, ResultKind.Snapshot, null, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.True(cur!.Read(1, out NativeVariant s, out _));
            Assert.Equal(3.0, s.Double);
            Assert.True(cur.Read(2, out NativeVariant m, out _));
            Assert.Equal(2.25, m.Double);
            Assert.True(cur.Read(3, out NativeVariant d, out _));
            Assert.Equal(0.0, d.Double);
        }
        using (BoundSelect? cPlan = BoundSelect.Prepare("SELECT id, c + c AS cc, c * 1 AS c1 FROM DT ORDER BY id", dtDb, out SqlFailure? cFail))
        {
            Assert.Null(cFail);
            Assert.Equal(20, cPlan!.Columns[1].FieldType);
            Assert.Equal(7, cPlan.Columns[2].FieldType);
            using SelectCursor? cur = SelectCursor.Open(cPlan, dtDb, ResultKind.Snapshot, null, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.True(cur!.Read(1, out NativeVariant cc0, out _));
            Assert.Equal(0.0000000000000000000000000002m, OwnedVariant.ReadDecimal(cc0).ToDecimal());
            Assert.True(cur.Read(2, out NativeVariant c10, out _));
            Assert.Equal(1.0000000000000001E-28, c10.Double);
        }
    }
}
