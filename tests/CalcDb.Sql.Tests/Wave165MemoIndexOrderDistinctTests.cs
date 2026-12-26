using System.Text.Json;

using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Transactions;
using CalcDb.Sql;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Foundation;
using CalcDb.Isam.Edit;
using CalcDb.Sql.Spill;
using CalcDb.Expressions;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 165 Track 1 (<c>R-SORT-3</c>, <c>R-CAT-1</c>, <c>R-SQL-1</c>, <c>R-FMT-1</c>):
/// <list type="bullet">
/// <item>Kept-page byte-exact replay of <c>evidence/r-q93-ready-gate/memo-index-and-order-by-memo-accdb-mdb</c>
/// (<c>75e53236cb.a1</c>) on both ACCDB (128) and Jet 4 MDB (64): SQL <c>CREATE INDEX IX_M ON TM (M)</c> +
/// DAO <c>CreateIndex("IX_DAO_M")</c> sharing one physical Memo B-tree, followed by all 11 inserts (including
/// 4002..4117-char multi-page LVAL chains) verified with <c>0</c>-finding <see cref="NativeImageComparison"/>
/// (ACCDB pages 42..59 incl. Memo B-tree leaf page 45; MDB pages 19..36 incl. Memo B-tree leaf page 22) and
/// <see cref="NativeImageInspector"/>.</item>
/// <item>Full SQL query verification on both ACCDB and Jet 4 MDB <c>r-q93</c> snapshots + unindexed <c>TMU</c>:
/// <c>ORDER BY M</c> (255-char prefix, storage-order ties), <c>ORDER BY M, ID</c>, <c>GROUP BY M</c> (255-char
/// truncated <c>VT_BSTR</c>s, both resident and spilled), <c>WHERE M LIKE</c> over full &gt;4000-char Memo text,
/// and direct <c>SELECT DISTINCT M</c> failing ACE <c>3049</c> on 4006-char chain LVAL rows.</item>
/// <item>Full replay of <c>evidence/r-sort-3b/memo-order-sql</c> (<c>b21d54e6b3.a1</c>) with <c>0</c> mismatches and
/// <c>0</c> <c>NotModelled.RowOrder</c> refusals across <c>ORDER BY MK</c> and <c>ORDER BY MK DESC</c>.</item>
/// <item>Full <c>SELECT DISTINCT Memo</c> direct vs derived-table matrix from
/// <c>evidence/r-q94-ready-gate/distinct-memo-and-w163-com-edges-accdb-mdb</c> (<c>8c2c193330.a1</c>, ACCDB &amp; MDB)
/// and <c>evidence/r-q76-lab-ready-gate/calc-decimal00-avg-currency-and-joined-delete</c> (<c>6e2891041b.a1</c> #167..#177),
/// plus honest negative-boundary guards for unrecorded neighbours.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave165MemoIndexOrderDistinctTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const int DbFailOnError = 128;
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string EmptyMdbSha = "99da59149c57559b5658a9a08625236a936808d2be0ead100da977bd3716bdb4";

    private static readonly string[] Rq93InsertSqls =
    [
        "INSERT INTO TM (ID, M) VALUES (1, 'beta')",
        "INSERT INTO TM (ID, M) VALUES (2, 'alpha')",
        "INSERT INTO TM (ID, M) VALUES (3, 'Alpha')",
        "INSERT INTO TM (ID, M) VALUES (4, '')",
        "INSERT INTO TM (ID, M) VALUES (5, NULL)",
        "INSERT INTO TM (ID, M) VALUES (6, String(4000, 'a') & '_tailB')",
        "INSERT INTO TM (ID, M) VALUES (7, String(4000, 'a') & '_tailA')",
        "INSERT INTO TM (ID, M) VALUES (8, String(254, 'a') & 'b' & String(3800, 'z') & '_tail')",
        "INSERT INTO TM (ID, M) VALUES (9, String(255, 'a') & 'b' & String(3800, 'z') & '_tail')",
        "INSERT INTO TM (ID, M) VALUES (10, String(511, 'a') & 'b' & String(3600, 'z') & '_tail')",
        "INSERT INTO TM (ID, M) VALUES (11, 'bb' & String(4000, 'c'))",
    ];

    [Theory]
    [InlineData("q93-p2-memo.accdb", "accdb-before-ddl", "accdb-after-ddl", "accdb-after-inserts", 45)]
    [InlineData("q93-p2-memo.mdb", "mdb-before-ddl", "mdb-after-ddl", "mdb-after-inserts", 22)]
    public void R_q93_memo_index_ddl_and_inserts_match_oracle_bytes_with_zero_findings(
        string fileName,
        string beforeDdlLabel,
        string afterDdlLabel,
        string afterInsertsLabel,
        int memoLeafPage)
    {
        string recordPath = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q93-ready-gate",
            "memo-index-and-order-by-memo-accdb-mdb",
            "r-q93-ready-gate.memo-index-and-order-by-memo-accdb-mdb.75e53236cb.a1.json");
        Dictionary<string, byte[]> snaps = ReadRecordSnapshots(recordPath, fileName);

        // Phase 1: before-ddl -> SQL CREATE INDEX IX_M ON TM (M) + DAO CreateIndex IX_DAO_M (aliased) -> Close.
        using (var dbDdl = new WritableSqlFixture(snaps[beforeDdlLabel]))
        {
            ulong dateUpdate = ReadObjectDateUpdate(snaps[afterDdlLabel], "TM");
            dbDdl.DateBitsProvider = () => dateUpdate;

            ActionOutcome sqlIx = ActionExecutor.Execute("CREATE INDEX IX_M ON TM (M)", dbDdl, DbFailOnError);
            Assert.True(sqlIx.Succeeded, sqlIx.Failure?.ToString());

            // DAO Indexes.Append("IX_DAO_M") on TM(M) shares physical index 1 with IX_M.
            SchemaWriter writer = dbDdl.OpenSchemaWriter(out string? writerFail)!;
            Assert.Null(writerFail);
            SchemaOutcome daoIx = writer.CreateIndex(
                dbDdl.Workspace,
                new CreateIndexRequest("TM", new NewIndex("IX_DAO_M", ["M"], PrimaryKey: false, Unique: false, DisallowNull: false, IgnoreNull: false), SchemaRoute.Dao),
                dateUpdate);
            Assert.Null(daoIx.Refused);
            Assert.True(daoIx.PublishedAny, daoIx.Accepted.Detail);
            dbDdl.OnSchemaPublished(daoIx.ExtentPages);

            Assert.Equal(MutationOpen.None, dbDdl.Workspace.PublishCloseCommit(dbDdl.Cache).Open);
            byte[] afterDdl = dbDdl.Image.Snapshot();
            AssertNativeImageMatched(afterDdlLabel, snaps[afterDdlLabel], afterDdl);
            AssertDatabaseInspectorClean(afterDdlLabel, afterDdl);
        }

        // Phase 2: after-ddl -> all 11 inserts (including 4002..4117-char LVAL chains) -> Close.
        using (var dbIns = new WritableSqlFixture(snaps[afterDdlLabel]))
        {
            foreach (string sql in Rq93InsertSqls)
            {
                ActionOutcome ins = ActionExecutor.Execute(sql, dbIns, DbFailOnError);
                Assert.True(ins.Succeeded, $"{fileName} '{sql}': {ins.Failure}");
                Assert.Equal(1, ins.RecordsAffected);
            }

            Assert.Equal(MutationOpen.None, dbIns.Workspace.PublishCloseCommit(dbIns.Cache).Open);
            byte[] afterInserts = dbIns.Image.Snapshot();

            // Verify the 255-char Memo index B-tree leaf page bytes match ACE 16 byte-for-byte.
            ReadOnlySpan<byte> oracleLeaf = snaps[afterInsertsLabel].AsSpan(memoLeafPage * D.PageSize, D.PageSize);
            ReadOnlySpan<byte> candidateLeaf = afterInserts.AsSpan(memoLeafPage * D.PageSize, D.PageSize);
            Assert.True(oracleLeaf.SequenceEqual(candidateLeaf), $"{afterInsertsLabel}: Memo B-tree leaf page {memoLeafPage} bytes diverged from oracle.");

            AssertNativeImageMatched(afterInsertsLabel, snaps[afterInsertsLabel], afterInserts);
            AssertDatabaseInspectorClean(afterInsertsLabel, afterInserts);
        }
    }

    [Theory]
    [InlineData("q93-p2-memo.accdb", "accdb-after-inserts")]
    [InlineData("q93-p2-memo.mdb", "mdb-after-inserts")]
    public void R_q93_order_by_group_by_like_and_distinct_3049_match_oracle_on_accdb_and_mdb(
        string fileName,
        string snapshotLabel)
    {
        string recordPath = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q93-ready-gate",
            "memo-index-and-order-by-memo-accdb-mdb",
            "r-q93-ready-gate.memo-index-and-order-by-memo-accdb-mdb.75e53236cb.a1.json");
        Dictionary<string, byte[]> snaps = ReadRecordSnapshots(recordPath, fileName);

        using var db = new WritableSqlFixture(snaps[snapshotLabel]);

        // 1. ORDER BY M (255-char prefix, storage-order ties [6,7,9,10] & [2,3]) and ORDER BY M, ID.
        (int Id, int? Len)[] expectedOrder =
        [
            (5, null), (4, 0), (6, 4006), (7, 4006), (9, 4061), (10, 4117), (8, 4060),
            (2, 5), (3, 5), (11, 4002), (1, 4),
        ];
        Assert.Equal(expectedOrder, ReadIdAndNullableInt(db, "SELECT ID, Len(M) AS L FROM TM ORDER BY M"));
        Assert.Equal(expectedOrder, ReadIdAndNullableInt(db, "SELECT ID, Len(M) AS L FROM TM ORDER BY M, ID"));

        // 2. SELECT DISTINCT M on 4006-char chain LVAL rows fails ACE 3049 on both indexed TM and unindexed TMU.
        AssertDirectDistinct3049(db, "SELECT DISTINCT M FROM TM");
        Assert.True(ActionExecutor.Execute("CREATE TABLE TMU (ID LONG PRIMARY KEY, M LONGTEXT)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TMU (ID, M) VALUES (1, 'alpha')", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TMU (ID, M) VALUES (2, 'Alpha')", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TMU (ID, M) VALUES (3, String(4000, 'a') & '_tailB')", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TMU (ID, M) VALUES (4, String(4000, 'a') & '_tailA')", db, DbFailOnError).Succeeded);
        AssertDirectDistinct3049(db, "SELECT DISTINCT M FROM TMU");

        // 3. GROUP BY M groups on 255-char prefix and returns 255-char truncated BSTRs (resident and spilled).
        (string? M, int Count)[] expectedGroups =
        [
            (null, 1),
            ("", 1),
            (new string('a', 255), 4),
            (new string('a', 254) + "b", 1),
            ("alpha", 2),
            ("bb" + new string('c', 253), 1),
            ("beta", 1),
        ];
        Assert.Equal(expectedGroups, ReadNullableTextAndInt(db, "SELECT M, COUNT(*) AS C FROM TM GROUP BY M"));
        using (var store = new MemorySqlTempStore())
        {
            Assert.Equal(expectedGroups, ReadNullableTextAndInt(db, "SELECT M, COUNT(*) AS C FROM TM GROUP BY M", TightSpillOptions(store)));
        }

        // 4. WHERE M LIKE evaluates over full >4000-char Memo text (never truncated at 255 chars even when indexed).
        Assert.Equal([2, 3], ReadInts(db, "SELECT ID FROM TM WHERE M LIKE 'al*' ORDER BY ID"));
        Assert.Equal([8, 9, 10], ReadInts(db, "SELECT ID FROM TM WHERE M LIKE '*tail' ORDER BY ID"));
        Assert.Equal([7], ReadInts(db, "SELECT ID FROM TM WHERE M LIKE '*tailA' ORDER BY ID"));

        // 5. Unrecorded indexed-Memo LIKE neighbours stay refused by name (NotModelled.IndexedLike);
        // non-ASCII prefix 'é*' is now admitted (r-q107 4d1cb69a5a.a1 calls 210, 401, 576).
        Assert.Equal([], ReadInts(db, "SELECT ID FROM TM WHERE M LIKE 'é*' ORDER BY ID"));
        string[] refusedIndexedMemoLike =
        [
            "SELECT ID FROM TM WHERE M NOT LIKE '*tail' ORDER BY ID",
            "SELECT ID FROM TM WHERE NOT (M LIKE '*tail') ORDER BY ID",
            "SELECT ID FROM TM WHERE M ALIKE '%tail' ORDER BY ID",
            "SELECT ID FROM TM WHERE M LIKE '*tai*' ORDER BY ID",
            "SELECT ID FROM TM WHERE M LIKE '*é*' ORDER BY ID",
        ];
        foreach (string badLike in refusedIndexedMemoLike)
        {
            using BoundSelect? badPlan = BoundSelect.Prepare(badLike, db, out SqlFailure? badFail);
            Assert.Null(badPlan);
            Assert.Equal("NotModelled.IndexedLike", badFail?.NotModelled);
        }
    }

    [Theory]
    [InlineData(EmptyAccdbSha)]
    [InlineData(EmptyMdbSha)]
    public void R_q94_distinct_memo_direct_vs_derived_matches_oracle_on_accdb_and_mdb(string emptyFixtureSha)
    {
        // evidence/r-q94-ready-gate/distinct-memo-and-w163-com-edges-accdb-mdb (8c2c193330.a1 calls 4..39 ACCDB & 93..128 MDB)
        using var db = new WritableSqlFixture(emptyFixtureSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE TDist (Id LONG CONSTRAINT PK_TDist PRIMARY KEY, M LONGTEXT)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TDist (Id, M) VALUES (1, 'm2')", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TDist (Id, M) VALUES (2, 'm1')", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TDist (Id, M) VALUES (3, 'm2')", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TDist (Id, M) VALUES (4, NULL)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TDist (Id, M) VALUES (5, '')", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TDist (Id, M) VALUES (6, String(255, 'a') & 'XXXXX')", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TDist (Id, M) VALUES (7, String(255, 'a') & 'YYYYY')", db, DbFailOnError).Succeeded);

        string longX = new string('a', 255) + "XXXXX";
        string longY = new string('a', 255) + "YYYYY";

        // 1. Direct SELECT DISTINCT M and SELECT DISTINCT M, Id fail ACE 3163 on 260-char rows (resident and spilled).
        AssertDirectDistinct3163(db, "SELECT DISTINCT M FROM TDist");
        AssertDirectDistinct3163(db, "SELECT DISTINCT M, Id FROM TDist");

        // 2. Direct SELECT DISTINCT M over <= 255-char rows succeeds sorted & deduped.
        Assert.Equal(["m1", "m2"], ReadNullableTexts(db, "SELECT DISTINCT M FROM TDist WHERE Id IN (1, 2, 3)").AsEnumerable());

        // 3. Derived-table unfiltered without ORDER BY collapses to first row ['m2'] (r-q94 #20/#109, r-q76 #172).
        Assert.Equal(["m2"], ReadNullableTexts(db, "SELECT DISTINCT M FROM (SELECT M FROM TDist) AS sub").AsEnumerable());

        // 4. Derived-table with inner WHERE and pairwise-distinct full Memo values returns unsorted inner scan order,
        //    preserving full >255-char values sharing a 255-char prefix (r-q94 #24/#28/#113/#117).
        Assert.Equal(["m2", "m1"], ReadNullableTexts(db, "SELECT DISTINCT M FROM (SELECT M FROM TDist WHERE Id IN (1, 2)) AS sub").AsEnumerable());
        Assert.Equal([null, "", longX, longY], ReadNullableTexts(db, "SELECT DISTINCT M FROM (SELECT M FROM TDist WHERE Id IN (4, 5, 6, 7)) AS sub").AsEnumerable());

        // 5. Derived-table unfiltered with ORDER BY M returns ALL 7 rows (including both 'm2' duplicates) sorted by
        //    255-char prefix with storage-order ties and full 260-char values preserved (r-q94 #36/#125).
        Assert.Equal([null, "", longX, longY, "m1", "m2", "m2"], ReadNullableTexts(db, "SELECT DISTINCT M FROM (SELECT M FROM TDist) AS sub ORDER BY M").AsEnumerable());
    }

    [Fact]
    public void Unrecorded_distinct_memo_neighbours_stay_honestly_refused()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE TEdge (Id LONG CONSTRAINT PK_TE PRIMARY KEY, M LONGTEXT)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TEdge (Id, M) VALUES (1, 'm2')", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TEdge (Id, M) VALUES (2, 'm2')", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TEdge (Id, M) VALUES (3, String(1500, 'q'))", db, DbFailOnError).Succeeded);

        // 1. Direct SELECT DISTINCT Memo in the unprobed 1001..3999 length gap refuses NotModelled.DistinctMemoOverflowThreshold.
        using (BoundSelect? midPlan = BoundSelect.Prepare("SELECT DISTINCT M FROM TEdge", db, out SqlFailure? midBind))
        {
            Assert.Null(midBind);
            Assert.Null(SelectCursor.Open(midPlan!, db, ResultKind.Snapshot, out SqlFailure? midOpen));
            Assert.Equal("NotModelled.DistinctMemoOverflowThreshold", midOpen?.NotModelled);
        }

        // 2. Derived-table SELECT DISTINCT Memo bind-time unrecorded neighbours stay NotModelled.DistinctMemo.
        string[] refusedAtBind =
        [
            "SELECT DISTINCT * FROM (SELECT M FROM TEdge) AS sub",
            "SELECT DISTINCT Id, M FROM (SELECT Id, M FROM TEdge) AS sub",
            "SELECT DISTINCT M FROM (SELECT M FROM TEdge) AS sub WHERE M IS NOT NULL",
            "SELECT DISTINCT M FROM (SELECT M FROM TEdge) AS sub ORDER BY M DESC",
            "SELECT DISTINCT M FROM (SELECT M FROM TEdge WHERE Id IN (1, 2)) AS sub ORDER BY M",
        ];
        foreach (string sql in refusedAtBind)
        {
            using BoundSelect? bad = BoundSelect.Prepare(sql, db, out SqlFailure? fail);
            Assert.Null(bad);
            Assert.Equal("NotModelled.DistinctMemo", fail?.NotModelled);
        }

        // 3. Derived-table with inner WHERE and <= 255-char duplicate Memo values preserves all rows in scan order
        // (evidence/r-q100-ready-gate/sql-mixed-order-subquery-and-distinct-memo-accdb d1cd977115.a1 calls 189-192);
        // duplicate > 255-char Memo values in this shape stay refused at open as NotModelled.DistinctMemo.
        Assert.Equal<string?>((IEnumerable<string?>)["m2", "m2"], ReadNullableTexts(db, "SELECT DISTINCT M FROM (SELECT M FROM TEdge WHERE Id IN (1, 2)) AS sub"));
        Assert.True(ActionExecutor.Execute($"INSERT INTO TEdge (Id, M) VALUES (4, '{new string('z', 260)}')", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute($"INSERT INTO TEdge (Id, M) VALUES (5, '{new string('z', 260)}')", db, DbFailOnError).Succeeded);
        using (BoundSelect? dupWherePlan = BoundSelect.Prepare("SELECT DISTINCT M FROM (SELECT M FROM TEdge WHERE Id IN (4, 5)) AS sub", db, out SqlFailure? dupBind))
        {
            Assert.Null(dupBind);
            Assert.Null(SelectCursor.Open(dupWherePlan!, db, ResultKind.Snapshot, out SqlFailure? dupOpen));
            Assert.Equal("NotModelled.DistinctMemo", dupOpen?.NotModelled);
        }

        // 4. Derived-table SELECT DISTINCT Memo on non-Snapshot cursor kind (Dynaset / ForwardOnly) stays refused.
        using (BoundSelect? dynPlan = BoundSelect.Prepare("SELECT DISTINCT M FROM (SELECT M FROM TEdge) AS sub", db, out SqlFailure? dynBind))
        {
            Assert.Null(dynBind);
            Assert.Null(SelectCursor.Open(dynPlan!, db, ResultKind.Dynaset, out SqlFailure? dynOpen));
            Assert.Equal("NotModelled.DistinctMemo", dynOpen?.NotModelled);
            Assert.Null(SelectCursor.Open(dynPlan!, db, ResultKind.ForwardOnly, out SqlFailure? fwdOpen));
            Assert.Equal("NotModelled.DistinctMemo", fwdOpen?.NotModelled);
        }
    }

    private static void AssertDirectDistinct3163(ISqlDatabase db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        Assert.Null(SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? resFail));
        Assert.Equal(3163, resFail?.Number);

        using var store = new MemorySqlTempStore();
        Assert.Null(SelectCursor.Open(plan!, db, ResultKind.Snapshot, null, TightSpillOptions(store), out SqlFailure? spFail));
        Assert.Equal(3163, spFail?.Number);
    }

    private static void AssertDirectDistinct3049(ISqlDatabase db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        string expectedMsg = $"Cannot open database '{sql}'. It may not be a database that your application recognizes, or the file may be corrupt.";
        Assert.Null(SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? resFail));
        Assert.Equal(3049, resFail?.Number);
        Assert.Equal(expectedMsg, resFail?.Message);

        using var store = new MemorySqlTempStore();
        Assert.Null(SelectCursor.Open(plan!, db, ResultKind.Snapshot, null, TightSpillOptions(store), out SqlFailure? spFail));
        Assert.Equal(3049, spFail?.Number);
        Assert.Equal(expectedMsg, spFail?.Message);
    }

    private static int[] ReadInts(ISqlDatabase db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.Null(bf);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
        Assert.Null(of);
        var result = new List<int>();
        while (!cur!.Eof)
        {
            Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
            result.Add((int)v.Int64);
            cur.MoveNext();
        }
        return [.. result];
    }

    private static string?[] ReadNullableTexts(ISqlDatabase db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.Null(bf);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
        Assert.Null(of);
        var result = new List<string?>();
        while (!cur!.Eof)
        {
            Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
            result.Add(v.Vt == (ushort)VarType.Null ? null : new string(Bstrs.Chars(v.Pointer)));
            cur.MoveNext();
        }
        return [.. result];
    }

    private static (int Id, int? Len)[] ReadIdAndNullableInt(ISqlDatabase db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.Null(bf);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
        Assert.Null(of);
        var result = new List<(int, int?)>();
        while (!cur!.Eof)
        {
            Assert.True(cur.Read(0, out NativeVariant v0, out SqlFailure? rf0), rf0?.ToString());
            Assert.True(cur.Read(1, out NativeVariant v1, out SqlFailure? rf1), rf1?.ToString());
            result.Add(((int)v0.Int64, v1.Vt == (ushort)VarType.Null ? null : (int)v1.Int64));
            cur.MoveNext();
        }
        return [.. result];
    }

    private static (string? Text, int Count)[] ReadNullableTextAndInt(ISqlDatabase db, string sql, SqlExecutionOptions? options = null)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.Null(bf);
        SqlFailure? of;
        using SelectCursor? cur = options is null
            ? SelectCursor.Open(plan!, db, ResultKind.Snapshot, out of)
            : SelectCursor.Open(plan!, db, ResultKind.Snapshot, null, options, out of);
        Assert.Null(of);
        var result = new List<(string?, int)>();
        while (!cur!.Eof)
        {
            Assert.True(cur.Read(0, out NativeVariant v0, out SqlFailure? rf0), rf0?.ToString());
            Assert.True(cur.Read(1, out NativeVariant v1, out SqlFailure? rf1), rf1?.ToString());
            result.Add((v0.Vt == (ushort)VarType.Null ? null : new string(Bstrs.Chars(v0.Pointer)), (int)v1.Int64));
            cur.MoveNext();
        }
        return [.. result];
    }

    private static SqlExecutionOptions TightSpillOptions(ISqlTempStore tempStore) => new()
    {
        Budget = new SqlExecutionBudget(ordinaryLimitBytes: 1536, cleanupReserveBytes: 8192, residentDirectoryLimitBytes: 2048),
        TempStore = tempStore,
        MaxDirectoryEntries = 4,
    };

    private static void AssertNativeImageMatched(string label, byte[] oracleBytes, byte[] candidateBytes)
    {
        NativeImageVerdict verdict = NativeImageComparison.Compare(oracleBytes, candidateBytes, D);
        if (verdict.Status != ComparisonStatus.Matched || verdict.Findings.Count > 0)
        {
            string details = string.Join(
                Environment.NewLine,
                verdict.Findings.Take(20).Select(f => $"  [{f.View}/{f.Severity}] {f.Code} @ {f.Path}: {f.Message} (exp={f.Expected}, act={f.Actual})"));
            Assert.Fail($"{label}: NativeImageComparison returned {verdict.Status} with {verdict.Findings.Count} finding(s):{Environment.NewLine}{details}");
        }
    }

    private static void AssertDatabaseInspectorClean(string label, byte[] image)
    {
        NativeImageReport report = NativeImageInspector.VerifyStandalone(image, D);
        if (!report.IsValid || report.Findings.Count > 0)
        {
            string details = string.Join(
                Environment.NewLine,
                report.Findings.Take(20).Select(f => $"  [{f.View}/{f.Severity}] {f.Code} @ {f.Path}: {f.Message}"));
            Assert.Fail($"{label}: NativeImageInspector reported {report.Findings.Count} finding(s):{Environment.NewLine}{details}");
        }
    }

    private static ulong ReadObjectDateUpdate(byte[] image, string objectName)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 128);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? fail)!;
        Assert.Null(fail);
        TableDefinition objs = cat.ObjectTable;
        ColumnDescriptor nameCol = objs.FindColumn("Name")!;
        ColumnDescriptor dateCol = objs.FindColumn("DateUpdate")!;
        using TableCursor cur = TableCursor.Open(new PageSource(cache), D, objs, file.PageCount, 0, out _)!;
        for (MoveOutcome m = cur.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            FieldResult name = cur.Read(nameCol);
            if (name.Succeeded && string.Equals(name.Value.Text, objectName, StringComparison.OrdinalIgnoreCase))
            {
                FieldResult dt = cur.Read(dateCol);
                Assert.True(dt.Succeeded && dt.Value.Kind == NativeKind.DateTime);
                return dt.Value.Bits;
            }
        }
        throw new InvalidOperationException($"MSysObjects row '{objectName}' not found.");
    }

    private static Dictionary<string, byte[]> ReadRecordSnapshots(string recordPath, string fileName)
    {
        var snapshots = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        using FileStream stream = File.OpenRead(recordPath);
        using JsonDocument doc = JsonDocument.Parse(stream);
        string? lastLabel = null;
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            string kind = ev.GetProperty("event").GetString()!;
            if (kind == "files" && ev.TryGetProperty("label", out JsonElement labelEl))
            {
                lastLabel = labelEl.GetString();
            }
            else if (kind == "handle"
                && lastLabel is not null
                && ev.TryGetProperty("op", out JsonElement opEl) && opEl.GetString() == "read"
                && ev.TryGetProperty("relativePath", out JsonElement pathEl) && pathEl.GetString()!.EndsWith(fileName, StringComparison.OrdinalIgnoreCase)
                && ev.TryGetProperty("bytes", out JsonElement bytesEl)
                && !snapshots.ContainsKey(lastLabel))
            {
                snapshots[lastLabel] = Convert.FromHexString(bytesEl.GetString()!);
            }
        }
        return snapshots;
    }

    private static string RepoRoot()
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "CalcDb.slnx")))
            {
                return dir.FullName;
            }
        }
        throw new InvalidOperationException("Repository root not found.");
    }

    [Fact]
    public void Gate4_NegativeBoundaries_RefuseUnrecordedNeighboursAndPreservePrecedence()
    {
        // (a) B-1: Non-aliased Jet 4 MDB DAO Memo CreateIndex (no pre-existing physical Memo index) stays refused.
        {
            using var db = new WritableSqlFixture(EmptyMdbSha);
            Assert.True(ActionExecutor.Execute("CREATE TABLE TM (ID LONG PRIMARY KEY, M MEMO)", db, DbFailOnError).Succeeded);
            SchemaWriter writer = db.OpenSchemaWriter(out string? writerFail)!;
            Assert.Null(writerFail);
            SchemaOutcome nonAliasedDao = writer.CreateIndex(
                db.Workspace,
                new CreateIndexRequest("TM", new NewIndex("IX_DAO_ONLY", ["M"], PrimaryKey: false, Unique: false, DisallowNull: false, IgnoreNull: false), SchemaRoute.Dao),
                0);
            Assert.NotNull(nonAliasedDao.Refused);
            Assert.Contains("not recorded", nonAliasedDao.Refused!.Value.NotWritten, StringComparison.OrdinalIgnoreCase);
        }

        // (b) B-2: Memo ORDER BY storage-order ties are restricted to Snapshot single-table plain bare Memo column:
        // ForwardOnly distinct-key ties, SQL derived-table Memo ties, and ORDER BY M & '' ties stay refused (NotModelled.RowOrder).
        {
            const string sort3bMemoSha = "75c5396af6bc118572f97337ae8f3033df537b73c2da936c866ecb52164afd6c";
            var memoDb = new SqlFixture(sort3bMemoSha);
            AssertRowOrderRefused(memoDb, "SELECT ID FROM MM ORDER BY MK", ResultKind.ForwardOnly);
            AssertRowOrderRefused(memoDb, "SELECT ID FROM MM ORDER BY MK DESC", ResultKind.ForwardOnly);
            AssertRowOrderRefused(memoDb, "SELECT ID FROM (SELECT ID, MK FROM MM) AS s ORDER BY MK", ResultKind.Snapshot);
            AssertRowOrderRefused(memoDb, "SELECT ID FROM MM ORDER BY MK & ''", ResultKind.Snapshot);
        }

        // (c) B-3: Indexed Memo LIKE prefix patterns outside recorded safe ASCII prefix domain ('a-b*', 'a''b*', 'a *', >255 chars)
        // stay refused as NotModelled.IndexedLike.
        {
            string recordPath = Path.Combine(
                RepoRoot(),
                "evidence",
                "r-q93-ready-gate",
                "memo-index-and-order-by-memo-accdb-mdb",
                "r-q93-ready-gate.memo-index-and-order-by-memo-accdb-mdb.75e53236cb.a1.json");
            Dictionary<string, byte[]> snaps = ReadRecordSnapshots(recordPath, "q93-p2-memo.accdb");
            using var db = new WritableSqlFixture(snaps["accdb-after-inserts"]);

            AssertPrepareNotModelled(db, "SELECT ID FROM TM WHERE M LIKE 'a-b*'", "NotModelled.IndexedLike");
            AssertPrepareNotModelled(db, "SELECT ID FROM TM WHERE M LIKE 'a''b*'", "NotModelled.IndexedLike");
            AssertPrepareNotModelled(db, "SELECT ID FROM TM WHERE M LIKE 'a *'", "NotModelled.IndexedLike");
            // >255-char prefix and NOT (M LIKE '<prefix>*') are now admitted (r-q107 4d1cb69a5a.a1 calls 190, 218, 222, 409, 568, 584, 588);
            // NOT (M LIKE '*tail'), double negation, non-ASCII NOT LIKE, and <=255-char collation-divergent Memo prefix stay refused (Gate 4 Findings 2 & 4).
            string over255 = new string('a', 256) + "*";
            Assert.Equal([6, 7, 10], ReadInts(db, $"SELECT ID FROM TM WHERE M LIKE '{over255}' ORDER BY ID"));
            Assert.NotEmpty(ReadInts(db, "SELECT ID FROM TM WHERE NOT (M LIKE 'al*') ORDER BY ID"));
            AssertPrepareNotModelled(db, "SELECT ID FROM TM WHERE NOT (M LIKE '*tail')", "NotModelled.IndexedLike");
            AssertPrepareNotModelled(db, "SELECT ID FROM TM WHERE NOT (M LIKE 'ß*')", "NotModelled.IndexedLike");
            AssertPrepareNotModelled(db, "SELECT ID FROM TM WHERE M LIKE [p]", "NotModelled.IndexedLike");
            Assert.True(ActionExecutor.Execute("INSERT INTO TM VALUES (99, 'sseta2')", db, DbFailOnError).Succeeded);
            AssertOpenNotModelled(db, "SELECT ID FROM TM WHERE M LIKE 'ß*'", "NotModelled.IndexedLike", ResultKind.Snapshot);

            // (e) M-3: Projected GROUP BY plain Memo > 255 chars on non-Snapshot (Dynaset) stays refused as NotModelled.GroupByLongValue.
            AssertOpenNotModelled(db, "SELECT M, Count(*) AS C FROM TM GROUP BY M", "NotModelled.GroupByLongValue", ResultKind.Dynaset);

            // (d2) M-2: Direct SELECT DISTINCT Memo inside a derived subquery on >= 4002 chars stays refused as NotModelled.DistinctMemoOverflowThreshold.
            AssertOpenNotModelled(db, "SELECT * FROM (SELECT DISTINCT M FROM TM) AS s", "NotModelled.DistinctMemoOverflowThreshold", ResultKind.Snapshot);
        }

        // (d1) M-1 + M-2: Resident vs Spilled error-precedence parity on SELECT DISTINCT 1/0, M FROM T,
        // plus exact 4001-char refusal vs 4002-char ACE 3049 threshold.
        {
            using var db = new WritableSqlFixture(EmptyAccdbSha);
            Assert.True(ActionExecutor.Execute("CREATE TABLE TPrec (ID LONG PRIMARY KEY, M MEMO)", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute($"INSERT INTO TPrec VALUES (1, '{new string('x', 260)}')", db, DbFailOnError).Succeeded);

            using BoundSelect? precPlan = BoundSelect.Prepare("SELECT DISTINCT 1/0 AS E, M FROM TPrec", db, out SqlFailure? pbf);
            Assert.Null(pbf);
            Assert.Null(SelectCursor.Open(precPlan!, db, ResultKind.Snapshot, out SqlFailure? resFail));
            Assert.NotNull(resFail);
            Assert.False(resFail!.IsNotModelled);
            Assert.Equal(11, resFail.Number); // Division by zero fires before Memo overflow (column 0 before column 1)

            using var store = new MemorySqlTempStore();
            Assert.Null(SelectCursor.Open(precPlan!, db, ResultKind.Snapshot, null, TightSpillOptions(store), out SqlFailure? spFail));
            Assert.NotNull(spFail);
            Assert.False(spFail!.IsNotModelled);
            Assert.Equal(resFail.Number, spFail.Number);

            // 4001 chars -> unprobed NotModelled.DistinctMemoOverflowThreshold; 4002 chars -> ACE 3049.
            Assert.True(ActionExecutor.Execute("CREATE TABLE T4001 (ID LONG PRIMARY KEY, M MEMO)", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute($"INSERT INTO T4001 VALUES (1, '{new string('a', 4001)}')", db, DbFailOnError).Succeeded);
            AssertOpenNotModelled(db, "SELECT DISTINCT M FROM T4001", "NotModelled.DistinctMemoOverflowThreshold", ResultKind.Snapshot);

            Assert.True(ActionExecutor.Execute("CREATE TABLE T4002 (ID LONG PRIMARY KEY, M MEMO)", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute($"INSERT INTO T4002 VALUES (1, '{new string('a', 4002)}')", db, DbFailOnError).Succeeded);
            using BoundSelect? plan4002 = BoundSelect.Prepare("SELECT DISTINCT M FROM T4002", db, out SqlFailure? bf4002);
            Assert.Null(bf4002);
            Assert.Null(SelectCursor.Open(plan4002!, db, ResultKind.Snapshot, out SqlFailure? fail4002));
            Assert.Equal(3049, fail4002?.Number);
        }

        // (f) M-4: Derived-table SELECT DISTINCT Memo on non-General collation stays refused as NotModelled.DistinctMemo,
        // and spill-mode derived-table WHERE shape detects duplicate full Memo values cleanly under tight spill budget.
        {
            using var db = new WritableSqlFixture(EmptyAccdbSha);
            Assert.True(ActionExecutor.Execute("CREATE TABLE TD (ID LONG PRIMARY KEY, M MEMO)", db, DbFailOnError).Succeeded);
            string m260 = new string('p', 255) + "tail1";
            Assert.True(ActionExecutor.Execute($"INSERT INTO TD VALUES (1, '{m260}')", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute($"INSERT INTO TD VALUES (2, '{m260}')", db, DbFailOnError).Succeeded);

            var spanishDb = new NonGeneralCollationSqlDatabase(db);
            AssertOpenNotModelled(spanishDb, "SELECT DISTINCT M FROM (SELECT M FROM TD) AS sub", "NotModelled.DistinctMemo", ResultKind.Snapshot);

            using BoundSelect? dupPlan = BoundSelect.Prepare("SELECT DISTINCT M FROM (SELECT M FROM TD WHERE ID IN (1, 2)) AS sub", db, out SqlFailure? dbf);
            Assert.Null(dbf);
            using var dupStore = new MemorySqlTempStore();
            Assert.Null(SelectCursor.Open(dupPlan!, db, ResultKind.Snapshot, null, TightSpillOptions(dupStore), out SqlFailure? dupFail));
            Assert.True(dupFail?.IsNotModelled);
            Assert.Equal("NotModelled.DistinctMemo", dupFail?.NotModelled);
        }
    }

    private static void AssertPrepareNotModelled(ISqlDatabase db, string sql, string expectedNotModelled)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.Null(plan);
        Assert.NotNull(bf);
        Assert.True(bf!.IsNotModelled, $"Expected {expectedNotModelled}, got {bf}");
        Assert.Equal(expectedNotModelled, bf.NotModelled);
    }

    private static void AssertOpenNotModelled(ISqlDatabase db, string sql, string expectedNotModelled, ResultKind kind)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.Null(bf);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, kind, out SqlFailure? of);
        Assert.Null(cur);
        Assert.NotNull(of);
        Assert.True(of!.IsNotModelled, $"Expected {expectedNotModelled}, got {of}");
        Assert.Equal(expectedNotModelled, of.NotModelled);
    }

    private sealed class NonGeneralCollationSqlDatabase(WritableSqlFixture inner) : ISqlDatabase
    {
        public ExpressionContext Context { get; } = new(
            0x040A,
            TextCompareMode.Database,
            DatabaseCollation.For(new TextSortOrder(0x040A, 0, 0)),
            ExpressionUse.Query,
            inner.Context.TextOrder);
        public TableDefinition? Table(string name) => inner.Table(name);
        public bool IsQuery(string name) => inner.IsQuery(name);
        public RowReader? OpenRows(TableDefinition table, out string? failure) => inner.OpenRows(table, out failure);
        public IndexNavigator? OpenIndex(TableDefinition table, PhysicalIndex index, out string? failure) => inner.OpenIndex(table, index, out failure);
    }

    private static void AssertRowOrderRefused(ISqlDatabase db, string sql, ResultKind kind)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.Null(bf);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, kind, out SqlFailure? of);
        if (of is not null)
        {
            Assert.True(of.IsNotModelled, $"Expected NotModelled.RowOrder, got {of}");
            Assert.Equal("NotModelled.RowOrder", of.NotModelled);
            return;
        }
        Assert.NotNull(cur);
        bool sawRowOrder = false;
        while (!cur!.Eof)
        {
            if (!cur.Read(0, out _, out SqlFailure? rf))
            {
                Assert.True(rf?.IsNotModelled, $"Expected NotModelled.RowOrder, got {rf}");
                Assert.Equal("NotModelled.RowOrder", rf?.NotModelled);
                sawRowOrder = true;
                break;
            }
            cur.MoveNext();
        }
        Assert.True(sawRowOrder, $"{sql}: expected NotModelled.RowOrder");
    }
}
