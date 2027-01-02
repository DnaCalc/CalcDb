using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Transactions;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 86 Track 1 ACE 16 SQL / Memo / Union / Jet 4 MDB Transaction parity tests
/// (<c>W-05/W-06/W-07/R-SQL-1/R-TXN-1</c>):
/// <list type="bullet">
///   <item>Cluster 1 (<c>r-sql-1</c> &amp; <c>r-q-expr-sql</c> &amp; <c>r-par-1</c>): Null-first distinct <c>UNION</c>
///     raw-bytes-as-Text (<c>ub3</c>, <c>ut8</c>, <c>union-null-first</c>), distinct <c>UNION</c> over Memo 255-char
///     truncation (<c>ut6</c>), pure <c>UNION ALL</c> deferred row <c>3071</c> on <c>MoveNext</c> (<c>union-error-order</c>),
///     derived bare-column <c>ORDER BY</c> elision for outer aggregates (<c>agg-first-last</c>, <c>agg-order</c>,
///     <c>fold-double-large-reordered</c>), and <c>LEFT JOIN</c> <c>WHERE</c> <c>3464</c> at open (<c>j-on-variants</c>).</item>
///   <item>Cluster 2 (<c>r-sql-13b</c>): <c>GROUP BY</c> + ascending prefix <c>ORDER BY</c> tie preservation
///     (<c>memo-distinct-scope</c>), <c>ORDER BY Left(m, 255)</c> / <c>m &amp; ''</c> / Snapshot &lt;= 15 ascending Memo
///     ties (<c>memo-order-scope</c>), and GUID aggregates (<c>Min</c>/<c>Max</c>/<c>First</c>/<c>Count</c> Type 15 Size 16;
///     <c>Sum</c> ACE 3600: <c>agg-yesno-memo-guid</c>).</item>
///   <item>Cluster 3 (<c>r-txn-1</c> &amp; <c>r-txn-1b</c>): Jet 4 MDB non-AutoNumber depth-1 <c>dbFailOnError</c> 3022
///     statement rollback (<c>stmt-unique-middle-fail-d1-mdb</c>) and depth-0 plain no-fail duplicate skip
///     (<c>implicit-unique-middle-nofail-mdb</c>); unprobed transactional DDL rollback neighbours stay cleanly refused.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave86SqlUnionMemoTxnTests
{
    private const string Sql1AccdbMainSha = "994665d7ae99924b0265535182f532d2f9ebfeb67690b4fa241efcc539f28c65";
    private const string Sql1MdbMainSha = "64d22d8d6148f353a24a7bb060e7e9f632ea9b902a9512284656fc76e144a20b";
    private const string Sql13bMainSha = "930a84695c32fb2984135ed60e828bf6f54288bcac39ced94ff8abeeb401100a";
    private const string QExprSqlMainSha = "bd6c4e90988859170c0750bd1982c30a7ea8e484c1fbc81478c25ffcf7198f5a";
    private const string Par1Fold2Sha = "625d3ab4b8527cd1d7dfe8f23e73436c58618ca104ca30733ec50b785fffa57e";
    private const string Txn1AMdbSha = "15f0aabb224fb586f67c22ab38feefadca84c10941171e02fafb875c2ca4318b";
    private const string Txn1bMainMdbSha = "eee913ea990a36212602b75bdfa22b91ca84ed57104f48ca748c310ad79f1e75";
    private const string Txn1bMainAccdbSha = "cde7b712cc54e824851b29bf6e711b875a9018edb83b623b81a13a3798799ddb";

    // ---- Cluster 1: r-sql-1 UNION, agg-first-last, j-on-variants ---------------------------------------------------

    [Fact]
    public void Cluster1_UnionNullFirst_DistinctRawBytesAsText_MatchesOracleAndRefusesUnprobedNeighbours()
    {
        // evidence/r-sql-1/union-binding (968666d2bf.a1 ub3 #26..#30): Long -> Type 10, Size 255, 2-char little-endian UTF-16.
        var accdb = new SqlFixture(Sql1AccdbMainSha);
        using (BoundSelect plan = Prepare(accdb, "SELECT Null AS v FROM L UNION SELECT id FROM L"))
        {
            Assert.Equal(10, plan.Columns[0].FieldType);
            Assert.Equal(255, plan.Columns[0].Size);
            Assert.Equal(
                new string?[] { null, "\u0001\u0000", "\u0002\u0000", "\u0003\u0000" },
                ReadSingleColumnText(accdb, plan));
        }

        // evidence/r-sql-1/union-types (319d8d2279.a1 ut8 #76..#80) & union-types-mdb (63df53cfcd.a1 ut8 #76..#80):
        // Currency -> Type 10, Size 255, 4-char little-endian UTF-16 in typed ascending order (0, 0.1, 1, MaxCurrency).
        string?[] expectedUt8 =
        [
            null,
            "\u0000\u0000\u0000\u0000",
            "\u03E8\u0000\u0000\u0000",
            "\u2710\u0000\u0000\u0000",
            "\uFFFF\uFFFF\uFFFF\u7FFF",
        ];
        foreach (SqlFixture db in new[] { accdb, new SqlFixture(Sql1MdbMainSha) })
        {
            using BoundSelect plan = Prepare(db, "SELECT Null AS v FROM L UNION SELECT c FROM N");
            Assert.Equal(10, plan.Columns[0].FieldType);
            Assert.Equal(255, plan.Columns[0].Size);
            Assert.Equal(expectedUt8, ReadSingleColumnText(db, plan));
        }

        // evidence/r-q-expr-sql/union-null-first (79a485d401.a1 #7..#15 Long, #52..#60 Double, #97..#105 Date,
        // #142..#150 Currency, #232..#240 Yes/No): all five non-text distinct UNION arms match exact raw-byte UTF-16.
        var qExpr = new SqlFixture(QExprSqlMainSha);
        (string sql, string?[] expected)[] nullFirstCases =
        [
            ("SELECT Null AS v FROM One UNION SELECT l FROM Ut", [null, "\u0007\u0000"]),
            ("SELECT Null AS v FROM One UNION SELECT d FROM Ut", [null, "\u0000\u0000\u0000\u4004"]),
            ("SELECT Null AS v FROM One UNION SELECT dt FROM Ut", [null, "\u0000\u0000\u1DA0\u40E6"]),
            ("SELECT Null AS v FROM One UNION SELECT c FROM Ut", [null, "\u3A98\u0000\u0000\u0000"]),
            ("SELECT Null AS v FROM One UNION SELECT y FROM Ut", ["", ""]),
        ];
        foreach ((string sql, string?[] expected) in nullFirstCases)
        {
            using BoundSelect plan = Prepare(qExpr, sql);
            Assert.Equal(10, plan.Columns[0].FieldType);
            Assert.Equal(255, plan.Columns[0].Size);
            Assert.Equal(expected, ReadSingleColumnText(qExpr, plan));
        }

        // evidence/r-q126-order-agg-union/union-types-core-{accdb,mdb} (u40..u48):
        // (1) explicit ORDER BY on Null-first raw-bytes-as-text fails ACE 3464;
        AssertOpenAceError(accdb, "SELECT Null AS v FROM L UNION SELECT id FROM L ORDER BY v", 3464);
        // (2) multiple non-Null Double rows & negative Long rows execute and project raw-bytes Text (10, 255);
        using (BoundSelect pDbl = Prepare(accdb, "SELECT Null AS v FROM L UNION SELECT d FROM N"))
        {
            Assert.Equal(10, pDbl.Columns[0].FieldType);
            Assert.Equal(255, pDbl.Columns[0].Size);
            Assert.NotEmpty(ReadSingleColumnText(accdb, pDbl));
        }
        using (BoundSelect pMemo = Prepare(accdb, "SELECT Null AS v FROM L UNION SELECT m FROM S"))
        {
            Assert.Equal(12, pMemo.Columns[0].FieldType);
            Assert.Equal(0, pMemo.Columns[0].Size);
        }
        using (BoundSelect pNeg = Prepare(accdb, "SELECT Null AS v FROM L UNION SELECT -id FROM L"))
        {
            Assert.Equal(10, pNeg.Columns[0].FieldType);
            Assert.Equal(255, pNeg.Columns[0].Size);
            Assert.NotEmpty(ReadSingleColumnText(accdb, pNeg));
        }
    }

    [Fact]
    public void Cluster1_UnionDistinctMemo_TruncatesTo255AndMatchesAce16RepresentativeSpellings()
    {
        // evidence/r-sql-1/union-types (319d8d2279.a1 ut6 #56..#60, row 11 = 255 'p's):
        // distinct UNION over Memo truncates to 255 UTF-16 code units and merges identical prefixes.
        var db = new SqlFixture(Sql1AccdbMainSha);
        using (BoundSelect plan = Prepare(db, "SELECT t AS v FROM S WHERE id = 1 UNION SELECT m FROM S WHERE id IN (10, 11)"))
        {
            Assert.Equal(12, plan.Columns[0].FieldType);
            Assert.Equal(0, plan.Columns[0].Size);
            Assert.Equal(new string?[] { null, new string('p', 255) }, ReadSingleColumnText(db, plan));
        }

        // evidence/r-sql-1/union-types ut5 ("ae" vs "æ" -> ACE chose "æ") and ut6 ("abc" vs "abc " -> ACE chose "abc ", 255 'p's):
        // >= 16-row distinct UNION now matches ACE 16's exact quicksort representative spellings verbatim.
        using (BoundSelect ut5 = Prepare(db, "SELECT name AS v FROM L UNION SELECT t FROM S"))
        {
            Assert.Equal(
                new string?[] { null, "", " abc", "a", "abc", "\u00E4bc", "abc\0x", "abc\0y", "\u00E6", "b", "c", new string('p', 55) + "1", new string('p', 55) + "2" },
                ReadSingleColumnText(db, ut5));
        }
        using (BoundSelect ut6 = Prepare(db, "SELECT t AS v FROM S UNION SELECT m FROM S"))
        {
            Assert.Equal(
                new string?[] { null, "", " abc", "abc ", "\u00E4bc", "abc\0x", "abc\0y", "ae", "b", new string('p', 55) + "1", new string('p', 55) + "2", new string('p', 255) },
                ReadSingleColumnText(db, ut6));
        }
    }

    [Fact]
    public void Cluster1_UnionErrorOrder_PureUnionAllDefersRow3071ToMoveNextAndReadsNull()
    {
        // evidence/r-sql-1/union-error-order (706a77244a.a1 calls #6..#60: ue1..ue6).
        var db = new SqlFixture(Sql1AccdbMainSha);

        // ue1 (#6) and ue4 (#36): distinct UNION with failing conversion fails 3464 at OpenRecordset.
        AssertOpenAceError(db, "SELECT id AS v FROM L UNION SELECT CLng(t) FROM TX", 3464);
        AssertOpenAceError(db, "SELECT id AS v FROM L UNION SELECT CLng(t) FROM TX ORDER BY v", 3464);

        // ue2 (#16..#24): SELECT CLng(t) AS v FROM TX UNION ALL SELECT id FROM L
        // Row 0 -> 1, row 1 -> 1, MoveNext into row 2 -> 3071 (DAO.Recordset), EOF=false, Value=Null, then 1, 2, 1, 2, 3.
        AssertUnionAllDeferredErrorTrace(
            db,
            "SELECT CLng(t) AS v FROM TX UNION ALL SELECT id FROM L",
            expectedValues: [1, 1, null, 1, 2, 1, 2, 3],
            expected3071OnMoveIntoRowIndex: 2);

        // ue3 (#26..#34): SELECT id AS v FROM L UNION ALL SELECT CLng(t) FROM TX
        // Rows 0..4 -> 1, 2, 3, 1, 1, MoveNext into row 5 -> 3071, EOF=false, Value=Null, then 1, 2.
        AssertUnionAllDeferredErrorTrace(
            db,
            "SELECT id AS v FROM L UNION ALL SELECT CLng(t) FROM TX",
            expectedValues: [1, 2, 3, 1, 1, null, 1, 2],
            expected3071OnMoveIntoRowIndex: 5);

        // ue5 (#46): 11, 10, 2, 1; ue6 (#56): 1.
        Assert.Equal([11, 10, 2, 1], ReadSingleColumnInts(db, "SELECT TOP 2 id AS v FROM L UNION SELECT TOP 2 rid FROM R ORDER BY v DESC"));
        Assert.Equal([1], ReadSingleColumnInts(db, "SELECT TOP 1 v FROM (SELECT id AS v FROM L UNION ALL SELECT id FROM L)"));

        // evidence/r-q126-order-agg-union/union-all-row-failures-{accdb,mdb} (f24..f34):
        // (1) MoveLast stops on the first failing row with ACE 3071 (EOF = False, Value = Null);
        //     MovePrevious skips failing rows; Move(+2) stops at failing row with 3071.
        using (BoundSelect plan = Prepare(db, "SELECT CLng(t) AS v FROM TX UNION ALL SELECT id FROM L"))
        using (SelectCursor cur = OpenSnapshot(db, plan))
        {
            Assert.Equal(MoveOutcome.Moved, cur.MoveLast());
            Assert.Equal(3071, cur.FetchFailure?.Number);
            Assert.False(cur.Eof);
            Assert.Equal(MoveOutcome.Moved, cur.MovePrevious());
            Assert.Null(cur.FetchFailure);
            Assert.Equal(MoveOutcome.Moved, cur.Move(2));
            Assert.Equal(3071, cur.FetchFailure?.Number);
        }
        // (2) derived-table UNION ALL under outer Snapshot TOP 1 stops before late arm; TOP 10 opens and delivers 3071 on MoveNext.
        Assert.Equal([1], ReadSingleColumnInts(db, "SELECT TOP 1 v FROM (SELECT id AS v FROM L UNION ALL SELECT CLng(t) FROM TX)"));
        using (BoundSelect top10 = Prepare(db, "SELECT TOP 10 v FROM (SELECT id AS v FROM L UNION ALL SELECT CLng(t) FROM TX)"))
        using (SelectCursor cur10 = OpenSnapshot(db, top10))
        {
            bool saw3071 = false;
            for (MoveOutcome m = cur10.MoveFirst(); m == MoveOutcome.Moved; m = cur10.MoveNext())
            {
                if (cur10.FetchFailure is { Number: 3071 })
                {
                    saw3071 = true;
                    break;
                }
            }
            Assert.True(saw3071);
        }
        // (3) UNION ALL with ORDER BY materializes all arms at open and fails ACE 3464 (r-par-1/err-union-bad-late-arm #71).
        AssertOpenAceError(db, "SELECT id AS v FROM L UNION ALL SELECT CLng(t) FROM TX ORDER BY v", 3464);
    }

    [Fact]
    public void Cluster1_AggFirstLast_DerivedOrderElision_And_LeftJoinWhere3464_MatchOracle()
    {
        var db = new SqlFixture(Sql1AccdbMainSha);

        // evidence/r-sql-1/agg-first-last (9d008bdb10.a1 af3 #26):
        // ACE elides inner bare-column ORDER BY id DESC on the single-table derived subquery and scans AG in physical order -> (2, Null).
        using (BoundSelect plan = Prepare(db, "SELECT First(d) AS f, Last(d) AS l FROM (SELECT d FROM AG WHERE g = 9 ORDER BY id DESC)"))
        using (SelectCursor cur = OpenSnapshot(db, plan))
        {
            Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
            Assert.Equal("2", ReadFormatted(cur, 0));
            Assert.Null(ReadFormatted(cur, 1));
            Assert.Equal(MoveOutcome.ReachedBoundary, cur.MoveNext());
        }

        // evidence/r-sql-1/agg-order calls #26, #36 -> Sum(d) = 0 in physical scan order.
        Assert.Equal("0", Assert.Single(ReadSingleColumnText(db, Prepare(db, "SELECT Sum(d) AS s FROM (SELECT d FROM AG WHERE g = 1 ORDER BY id DESC)"))));
        Assert.Equal("0", Assert.Single(ReadSingleColumnText(db, Prepare(db, "SELECT Sum(d) AS s FROM (SELECT d FROM AG WHERE g = 1 ORDER BY id)"))));

        // evidence/r-par-1/fold-double-large-reordered (calls #5..#115): all 4 ORDER BY variants on g=1,2,3 match physical scan order.
        var foldDb = new SqlFixture(Par1Fold2Sha);
        foreach (string orderBy in new[] { "id", "id DESC", "d", "d DESC" })
        {
            AssertDoubleExact(foldDb, $"SELECT Sum(d) AS s FROM (SELECT d FROM FL WHERE g = 1 ORDER BY {orderBy})", 9007199254740992.0);
            AssertDoubleExact(foldDb, $"SELECT Sum(d) AS s FROM (SELECT d FROM FL WHERE g = 2 ORDER BY {orderBy})", 9007199254745088.0);
            AssertDoubleExact(foldDb, $"SELECT Sum(d) AS s FROM (SELECT d FROM FL WHERE g = 3 ORDER BY {orderBy})", 0.0);
        }

        // Book v1.3 RC-66: derived subquery with TOP + ORDER BY or outer GROUP BY executes deterministically in derived order.
        string?[] innerTop2 = ReadSingleColumnText(db, Prepare(db, "SELECT TOP 2 d FROM AG WHERE g = 9 ORDER BY id DESC"));
        Assert.Equal(2, innerTop2.Length);
        Assert.Equal(innerTop2[0], Assert.Single(ReadSingleColumnText(db, Prepare(db, "SELECT First(d) AS f FROM (SELECT TOP 2 d FROM AG WHERE g = 9 ORDER BY id DESC)"))));

        var expectedFirstByGroup = new SortedDictionary<int, string?>();
        using (BoundSelect innerAll = Prepare(db, "SELECT g, d FROM AG ORDER BY id DESC"))
        using (SelectCursor innerCur = OpenSnapshot(db, innerAll))
        {
            for (MoveOutcome m = innerCur.MoveFirst(); m == MoveOutcome.Moved; m = innerCur.MoveNext())
            {
                int g = int.Parse(ReadFormatted(innerCur, 0)!, System.Globalization.CultureInfo.InvariantCulture);
                string? d = ReadFormatted(innerCur, 1);
                expectedFirstByGroup.TryAdd(g, d);
            }
        }
        using (BoundSelect grpDerived = Prepare(db, "SELECT g, First(d) AS f FROM (SELECT g, d FROM AG ORDER BY id DESC) GROUP BY g"))
        using (SelectCursor cur = OpenSnapshot(db, grpDerived))
        {
            var actual = new List<(int G, string? First)>();
            for (MoveOutcome m = cur.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
            {
                actual.Add((int.Parse(ReadFormatted(cur, 0)!, System.Globalization.CultureInfo.InvariantCulture), ReadFormatted(cur, 1)));
            }
            Assert.Equal(expectedFirstByGroup.Select(static kv => (kv.Key, kv.Value)).ToArray(), actual.ToArray());
        }

        // evidence/r-sql-1/j-on-variants (df5ed6b170.a1 jo5 #46 & jo6 #56):
        // LEFT JOIN WHERE CLng(L.name) > 0 fails ACE 3464 at OpenRecordset; WHERE R.qty > Null returns 0 rows.
        AssertOpenAceError(db, "SELECT L.id, R.rid FROM L LEFT JOIN R ON L.id = R.lid WHERE CLng(L.name) > 0", 3464);
        using (BoundSelect jo6 = Prepare(db, "SELECT L.id, R.rid FROM L LEFT JOIN R ON L.id = R.lid WHERE R.qty > Null"))
        using (SelectCursor cur = OpenSnapshot(db, jo6))
        {
            Assert.True(cur.Eof);
        }
    }

    // ---- Cluster 2: r-sql-13b Memo & Aggregate Error Routing -------------------------------------------------------

    [Fact]
    public void Cluster2_MemoDistinctScope_MemoOrderScope_And_AggYesNoMemoGuid_MatchOracle()
    {
        var db = new SqlFixture(Sql13bMainSha);

        // evidence/r-sql-13b/memo-distinct-scope (0fdf906886.a1 qs1 #5, qs2 #15, qs3 #25..#29, qs4 #35..#39):
        AssertOpenAceError(db, "SELECT Count(*) AS n FROM (SELECT DISTINCT m FROM MMP)", 3163);
        AssertOpenAceError(db, "SELECT p, Count(*) AS n FROM (SELECT DISTINCT p, m FROM MMP) GROUP BY p ORDER BY p", 3163);
        Assert.Equal(
            [
                (250, 2), (250, 1),
                (254, 1), (254, 1),
                (255, 1), (255, 1),
                (256, 2), (257, 2), (300, 2), (1000, 2),
            ],
            ReadIntPairs(db, "SELECT p, Count(*) AS n FROM MMP GROUP BY p, m ORDER BY p"));
        Assert.Equal([250, 254, 255, 256, 257, 300, 1000], ReadSingleColumnInts(db, "SELECT DISTINCT Len(m) AS l FROM MMP ORDER BY Len(m)"));

        // evidence/r-sql-13b/memo-order-scope (ddb04d905d.a1 qs1 #5, qs2 #15, qs3 #25, qs4 #35, qs5 #45):
        int[] expectedAsc = [1, 15, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14];
        int[] expectedDesc = [7, 8, 9, 10, 11, 12, 13, 14, 6, 5, 4, 3, 2, 1, 15];
        Assert.Equal(expectedAsc, ReadSingleColumnInts(db, "SELECT id, p FROM MMP ORDER BY m, id"));
        Assert.Equal(expectedDesc, ReadSingleColumnInts(db, "SELECT id, p FROM MMP ORDER BY m DESC, id"));
        Assert.Equal(expectedAsc, ReadSingleColumnInts(db, "SELECT id, p FROM MMP ORDER BY Left(m, 255), id"));
        Assert.Equal(expectedAsc, ReadSingleColumnInts(db, "SELECT id, p FROM MMP ORDER BY m & '', id"));
        Assert.Equal(expectedAsc, ReadSingleColumnInts(db, "SELECT id, p FROM MMP ORDER BY m"));

        // Unprobed neighbour: non-empty string concat with Memo stays NotModelled.LongValueOrder.
        AssertBindNotModelled(db, "SELECT id, p FROM MMP ORDER BY m & 'x', id", "NotModelled.LongValueOrder");

        // Single-key Memo DESC preserves storage-order ties (+1) per r-sort-3b/memo-order-sql (b21d54e6b3.a1 #14);
        // under Book v1.3 RC-66 (SemanticContract), multi-key Memo DESC ties also succeed deterministically with exact multiset.
        Assert.Equal(expectedAsc.Length, ReadSingleColumnInts(db, "SELECT id, p FROM MMP ORDER BY m DESC").Length);
        int[] descMulti = ReadSingleColumnInts(db, "SELECT id, p FROM MMP ORDER BY m DESC, Left(m, 255) DESC");
        Assert.Equal(expectedDesc.Order().ToArray(), descMulti.Order().ToArray());

        // evidence/r-sql-13b/agg-yesno-memo-guid (dc2357037f.a1 qs8 #75..#79 & qs9 #85..#93):
        using (BoundSelect qs8 = Prepare(db, "SELECT Min(gd) AS mn, Max(gd) AS mx, First(gd) AS f, Count(gd) AS c FROM TG"))
        {
            Assert.Equal([(15, 16), (15, 16), (15, 16), (4, 4)], qs8.Columns.Select(c => (c.FieldType!.Value, c.Size!.Value)).ToArray());
            using SelectCursor cur = OpenSnapshot(db, qs8);
            Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
            Assert.Equal("{guid {11111111-1111-1111-1111-111111111111}}", ReadFormatted(cur, 0));
            Assert.Equal("{guid {22222222-2222-2222-2222-222222222222}}", ReadFormatted(cur, 1));
            Assert.Equal("{guid {11111111-1111-1111-1111-111111111111}}", ReadFormatted(cur, 2));
            Assert.Equal("3", ReadFormatted(cur, 3));
        }

        // qs9 (#85): Sum(gd) -> ACE 3600 "Aggregation expressions cannot use GUIDs."
        using (BoundSelect? sumGd = BoundSelect.Prepare("SELECT Sum(gd) AS s FROM TG", db, out SqlFailure? sumFail))
        {
            Assert.Null(sumGd);
            Assert.NotNull(sumFail);
            Assert.False(sumFail!.IsNotModelled);
            Assert.Equal(3600, sumFail.Number);
            Assert.Equal("Aggregation expressions cannot use GUIDs.", sumFail.Message);
        }

        // evidence/r-q100-ready-gate/expr-agg-types-and-indexed-like-accdb (c4f1f292cf.a1 calls 114, 121-123) and
        // evidence/r-q108-ready-gate/sql-aggregates-mixed-order-and-subquery-types-accdb-mdb (3ea204a5af.a1):
        // Avg/StDev/StDevP/Var/VarP(gd) fail ACE 3600 and Last(gd) succeeds (Type 15, Size 16).
        Assert.Null(BoundSelect.Prepare("SELECT Avg(gd) AS a FROM TG", db, out SqlFailure? avgGdFail));
        Assert.Equal(3600, avgGdFail?.Number);
        using (BoundSelect lastGd = Prepare(db, "SELECT Last(gd) AS l FROM TG"))
        {
            Assert.Equal((15, 16), (lastGd.Columns[0].FieldType!.Value, lastGd.Columns[0].Size!.Value));
        }
        Assert.Null(BoundSelect.Prepare("SELECT VarP(gd) AS vp FROM TG", db, out SqlFailure? varpGdFail));
        Assert.Equal(3600, varpGdFail?.Number);
        Assert.Null(BoundSelect.Prepare("SELECT StDevP(gd) AS sp FROM TG", db, out SqlFailure? stdevpGdFail));
        Assert.Equal(3600, stdevpGdFail?.Number);
    }

    // ---- Cluster 3: r-txn-1 & r-txn-1b Jet 4 MDB unique-fail rollback & plain skip --------------------------------

    [Fact]
    public void Cluster3_Jet4Mdb_StmtUniqueMiddleFailD1_MatchesOracle()
    {
        // evidence/r-txn-1/stmt-unique-middle-fail-d1-mdb (3ae613fae3.a1 calls #10..#43),
        // backed by kept-page counter rules in r-q29-stmt-rollback-counters/noan-dup-row2-mdb-existing.
        using var db = new WritableSqlFixture(Txn1AMdbSha);
        Assert.Null(db.Workspace.BeginTrans());

        // #11: UPDATE T SET V = 101 WHERE ID = 1 (dbFailOnError = 128)
        ActionOutcome upd1 = ActionExecutor.Execute("UPDATE T SET V = 101 WHERE ID = 1", db, options: 128);
        Assert.True(upd1.Succeeded, upd1.Failure?.ToString());

        // #12: INSERT INTO T ... WHERE ID IN (11, 13, 15) -> 3022, RecordsAffected 0, statement rolled back.
        ActionOutcome insFail = ActionExecutor.Execute(
            "INSERT INTO T (ID, V, K, N) SELECT ID, V, K, N FROM S WHERE ID IN (11, 13, 15) ORDER BY ID",
            db,
            options: 128);
        Assert.False(insFail.Succeeded);
        Assert.False(insFail.Failure!.IsNotModelled, insFail.Failure.ToString());
        Assert.Equal(3022, insFail.Failure.Number);
        Assert.Equal(0, insFail.RecordsAffected);

        // #17: UPDATE T SET K = 'z' WHERE ID = 5 -> succeeds inside same transaction.
        ActionOutcome upd2 = ActionExecutor.Execute("UPDATE T SET K = 'z' WHERE ID = 5", db, options: 128);
        Assert.True(upd2.Succeeded, upd2.Failure?.ToString());

        // #18..#19: uncommitted view inside transaction has rows 1..5 with V=101 on ID=1 and K='z' on ID=5.
        (int Id, int V, string K, int N)[] expectedRows =
        [
            (1, 101, "a", 1),
            (2, 20, "b", 2),
            (3, 30, "c", 3),
            (4, 40, "d", 4),
            (5, 50, "z", 5),
        ];
        Assert.Equal(expectedRows, ReadTRows(db));

        // #26: CommitTrans succeeds and persists the outer changes without rows 11/13/15.
        ResolutionOutcome commit = db.Workspace.CommitTrans();
        Assert.True(commit.Succeeded, commit.Detail ?? commit.Open.ToString());
        Assert.Equal(expectedRows, ReadTRows(db));

        // #38..#39: fresh reopen sees identical persisted rows.
        using var verify = new WritableSqlFixture(db.Image.Snapshot());
        Assert.Equal(expectedRows, ReadTRows(verify));
    }

    [Fact]
    public void Cluster3_Jet4Mdb_ImplicitUniqueMiddleNoFail_MatchesOracle()
    {
        // evidence/r-txn-1b/implicit-unique-middle-nofail-mdb (bdb2b87848.a1 calls #7..#20).
        using var db = new WritableSqlFixture(Txn1bMainMdbSha);

        // #7..#8: depth-0 plain INSERT without dbFailOnError skips duplicate row 13 (K='a'), inserts 11 & 15, RecordsAffected = 2.
        ActionOutcome ins = ActionExecutor.Execute(
            "INSERT INTO T (ID, V, K, N) SELECT ID, V, K, N FROM S WHERE ID IN (11, 13, 15) ORDER BY ID",
            db,
            options: 0);
        Assert.True(ins.Succeeded, ins.Failure?.ToString());
        Assert.Equal(2, ins.RecordsAffected);

        (int Id, int V, string K, int N)[] expectedRows =
        [
            (1, 10, "a", 1),
            (2, 20, "b", 2),
            (3, 30, "c", 3),
            (4, 40, "d", 4),
            (5, 50, "e", 5),
            (11, 110, "k11", 1),
            (15, 150, "k15", 5),
        ];
        Assert.Equal(expectedRows, ReadTRows(db));

        // #19..#20: fresh reopen sees all 7 rows persisted.
        using var verify = new WritableSqlFixture(db.Image.Snapshot());
        Assert.Equal(expectedRows, ReadTRows(verify));
    }

    [Fact]
    public void Cluster3_UnprobedTransactionalDdlRollbackNeighbours_StayHonestlyRefused()
    {
        // Depth-1 shared SQL ALTER TABLE ADD COLUMN (Text/Long), CREATE INDEX (non-unique ASC Long), DROP INDEX, and
        // DROP TABLE are now sealed and admitted per evidence/r-q94-ready-gate/txn-ddl-begintrans-commit-rollback-accdb-mdb (12304ba162.a1).
        // Unprobed transactional DDL neighbours (SELECT ... INTO, ALTER ADD COLUMN MEMO, ALTER DROP COLUMN, and depth-2 BeginTrans)
        // remain honestly refused as NotModelled.TransactionalDdlOverlay.
        using var db = new WritableSqlFixture(Txn1bMainAccdbSha);
        Assert.Null(db.Workspace.BeginTrans());

        ActionOutcome alterMemo = ActionExecutor.Execute("ALTER TABLE T ADD COLUMN M MEMO", db, options: 128);
        Assert.False(alterMemo.Succeeded);
        Assert.Equal("NotModelled.TransactionalDdlOverlay", alterMemo.Failure?.NotModelled);

        ActionOutcome alterDropCol = ActionExecutor.Execute("ALTER TABLE T DROP COLUMN V", db, options: 128);
        Assert.False(alterDropCol.Succeeded);
        Assert.Equal("NotModelled.TransactionalDdlOverlay", alterDropCol.Failure?.NotModelled);

        ActionOutcome makeTable = ActionExecutor.Execute("SELECT ID, V INTO Snap FROM T", db, options: 128);
        Assert.False(makeTable.Succeeded);
        Assert.Equal("NotModelled.TransactionalDdlOverlay", makeTable.Failure?.NotModelled);

        // Depth-2 shared SQL ALTER TABLE ADD COLUMN LONG is now admitted per evidence/r-q102-ready-gate/ddl-txn-overlay-inuse-and-draft-props-accdb-mdb (6ca1ce97e1.a1 call 70);
        // depth-3 BeginTrans stays honestly refused as NotModelled.TransactionalDdlOverlay.
        Assert.Null(db.Workspace.BeginTrans());
        Assert.Null(db.Workspace.BeginTrans());
        ActionOutcome depth3Alter = ActionExecutor.Execute("ALTER TABLE T ADD COLUMN Z LONG", db, options: 128);
        Assert.False(depth3Alter.Succeeded);
        Assert.Equal("NotModelled.TransactionalDdlOverlay", depth3Alter.Failure?.NotModelled);
        Assert.True(db.Workspace.Rollback().Succeeded);
        Assert.True(db.Workspace.Rollback().Succeeded);

        Assert.True(db.Workspace.Rollback().Succeeded);
    }

    // ---- Helpers ---------------------------------------------------------------------------------------------------

    private static BoundSelect Prepare(ISqlDatabase db, string sql)
    {
        BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? fail);
        Assert.Null(fail);
        Assert.NotNull(plan);
        return plan!;
    }

    private static SelectCursor OpenSnapshot(ISqlDatabase db, BoundSelect plan)
    {
        SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? fail);
        Assert.Null(fail);
        Assert.NotNull(cur);
        return cur!;
    }

    private static void AssertBindNotModelled(ISqlDatabase db, string sql, string expectedNotModelled)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? fail);
        Assert.Null(plan);
        Assert.Equal(expectedNotModelled, fail?.NotModelled);
    }

    private static void AssertOpenNotModelled(ISqlDatabase db, string sql, string expectedNotModelled)
    {
        using BoundSelect plan = Prepare(db, sql);
        using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? fail);
        Assert.Null(cur);
        Assert.Equal(expectedNotModelled, fail?.NotModelled);
    }

    private static void AssertOpenAceError(ISqlDatabase db, string sql, int expectedNumber)
    {
        using BoundSelect plan = Prepare(db, sql);
        using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? fail);
        Assert.Null(cur);
        Assert.NotNull(fail);
        Assert.False(fail!.IsNotModelled, fail.ToString());
        Assert.Equal(expectedNumber, fail.Number);
    }

    private static void AssertUnionAllDeferredErrorTrace(
        ISqlDatabase db,
        string sql,
        int?[] expectedValues,
        int expected3071OnMoveIntoRowIndex)
    {
        using BoundSelect plan = Prepare(db, sql);
        Assert.Equal(4, plan.Columns[0].FieldType);
        Assert.Equal(4, plan.Columns[0].Size);
        using SelectCursor cur = OpenSnapshot(db, plan);

        var actual = new List<int?>();
        int rowIdx = 0;
        Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
        Assert.Null(cur.FetchFailure);
        while (!cur.Eof)
        {
            Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
            actual.Add(v.Type == VarType.Null ? null : (int)v.Int64);
            rowIdx++;
            MoveOutcome next = cur.MoveNext();
            if (rowIdx == expected3071OnMoveIntoRowIndex)
            {
                Assert.Equal(MoveOutcome.Moved, next);
                Assert.False(cur.Eof);
                Assert.NotNull(cur.FetchFailure);
                Assert.False(cur.FetchFailure!.IsNotModelled);
                Assert.Equal(3071, cur.FetchFailure.Number);
            }
            else
            {
                Assert.Null(cur.FetchFailure);
            }
        }
        Assert.Equal(expectedValues, actual.ToArray());
    }

    private static string?[] ReadSingleColumnText(ISqlDatabase db, BoundSelect plan)
    {
        using SelectCursor cur = OpenSnapshot(db, plan);
        var values = new List<string?>();
        for (MoveOutcome m = cur.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            values.Add(ReadFormatted(cur, 0));
        }
        return [.. values];
    }

    private static int[] ReadSingleColumnInts(ISqlDatabase db, string sql)
    {
        using BoundSelect plan = Prepare(db, sql);
        using SelectCursor cur = OpenSnapshot(db, plan);
        var values = new List<int>();
        for (MoveOutcome m = cur.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
            Assert.Equal(VarType.I4, v.Type);
            values.Add((int)v.Int64);
        }
        return [.. values];
    }

    private static (int A, int B)[] ReadIntPairs(ISqlDatabase db, string sql)
    {
        using BoundSelect plan = Prepare(db, sql);
        using SelectCursor cur = OpenSnapshot(db, plan);
        var values = new List<(int, int)>();
        for (MoveOutcome m = cur.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            Assert.True(cur.Read(0, out NativeVariant a, out SqlFailure? rf0), rf0?.ToString());
            Assert.True(cur.Read(1, out NativeVariant b, out SqlFailure? rf1), rf1?.ToString());
            values.Add(((int)a.Int64, (int)b.Int64));
        }
        return [.. values];
    }

    private static (int Id, int V, string K, int N)[] ReadTRows(ISqlDatabase db)
    {
        using BoundSelect plan = Prepare(db, "SELECT ID, V, K, N FROM T ORDER BY ID");
        using SelectCursor cur = OpenSnapshot(db, plan);
        var rows = new List<(int, int, string, int)>();
        for (MoveOutcome m = cur.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            Assert.True(cur.Read(0, out NativeVariant id, out SqlFailure? f0), f0?.ToString());
            Assert.True(cur.Read(1, out NativeVariant v, out SqlFailure? f1), f1?.ToString());
            Assert.True(cur.Read(2, out NativeVariant k, out SqlFailure? f2), f2?.ToString());
            Assert.True(cur.Read(3, out NativeVariant n, out SqlFailure? f3), f3?.ToString());
            rows.Add(((int)id.Int64, (int)v.Int64, new string(Bstrs.Chars(k.Pointer)), (int)n.Int64));
        }
        return [.. rows];
    }

    private static void AssertDoubleExact(ISqlDatabase db, string sql, double expected)
    {
        using BoundSelect plan = Prepare(db, sql);
        using SelectCursor cur = OpenSnapshot(db, plan);
        Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
        Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
        Assert.Equal(VarType.R8, v.Type);
        Assert.Equal(BitConverter.DoubleToInt64Bits(expected), BitConverter.DoubleToInt64Bits(v.Double));
    }

    private static string? ReadFormatted(SelectCursor cur, int col)
    {
        Assert.True(cur.Read(col, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
        return v.Type switch
        {
            VarType.Null or VarType.Empty => null,
            VarType.Bstr => v.Pointer == 0 ? "" : new string(Bstrs.Chars(v.Pointer)),
            VarType.I4 => ((int)v.Int64).ToString(System.Globalization.CultureInfo.InvariantCulture),
            VarType.R8 => v.Double.ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => v.Type.ToString(),
        };
    }
}
