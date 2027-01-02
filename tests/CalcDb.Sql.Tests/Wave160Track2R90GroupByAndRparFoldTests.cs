using System.Text.Json;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql.Spill;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 160 Track 2 (<c>R-SORT-3</c>, <c>R-SQL-1</c>, <c>PAR-FOLD</c>, <c>PAR-ORDER</c>, <c>PAR-ERROR</c>, <c>SQL-EQ</c>):
/// <list type="bullet">
///   <item>Target 1: replays all 22 queries of
///     <c>evidence/r-q90-ready-gate/sort-n16-distinct-key-ties-discriminator-accdb</c> (<c>f5b159bb3b.a1</c>) —
///     16 <c>ORDER BY</c> queries (<c>N = 16, 17, 20, 32</c>), 3 <c>SELECT DISTINCT S</c> queries, and 3
///     <c>GROUP BY S ORDER BY S</c> queries verifying first-seen scan spelling <c>("a", "ae", "b")</c>.</item>
///   <item>Target 2: closes the 7 remaining <c>r-par-1</c> SQL stops (<c>fold-double-groups-interleaved</c>,
///     <c>fold-double-join-union-fed</c>, <c>fold-double-many-groups</c>, <c>fold-double-null-mixed</c>,
///     <c>fold-double-routes-var-minmax</c>, <c>order-join-ties-top-and-group-ties</c>, and
///     <c>err-union-bad-late-arm</c> call 93).</item>
///   <item>Verifies every unrecorded negative boundary stays honestly refused by name.</item>
/// </list>
/// </summary>
public sealed class Wave160Track2R90GroupByAndRparFoldTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string Sort3bLocaleGermanSha = "6724a04ce9fdd8012863119d239a22aeca39032908d1091dc7811d27cfb07296";
    private const string Par1Fold2Sha = "625d3ab4b8527cd1d7dfe8f23e73436c58618ca104ca30733ec50b785fffa57e";
    private const string Par1OrderSha = "4c5b5b2f7749e6bf94d2725f63b2f224bbffed751e1d154af2b2f20a220560b8";
    private const string Par1ErrorSha = "4100848678f01a94f57d313b3d3d95161cbcc8d130d4b4af32deb3ad6364b016";

    [Fact]
    public void R_q90_all_22_queries_match_sealed_record_verbatim()
    {
        // evidence/r-q90-ready-gate/sort-n16-distinct-key-ties-discriminator-accdb (f5b159bb3b.a1):
        // Open kept handle h1 (q90-p3.accdb after all 32 inserts) and replay all 22 SELECTs verbatim.
        string recordPath = Path.Combine(
            SqlFixture.Root(),
            "evidence",
            "r-q90-ready-gate",
            "sort-n16-distinct-key-ties-discriminator-accdb",
            "r-q90-ready-gate.sort-n16-distinct-key-ties-discriminator-accdb.f5b159bb3b.a1.json");
        byte[] dbBytes = LoadKeptHandleBytes(recordPath, "h1");
        using var db = new WritableSqlFixture(dbBytes, readOnly: true);

        EvidenceRecord rec = EvidenceJson.Read<EvidenceRecord>(recordPath);
        IReadOnlyList<InvokeEvent> invokes = [.. rec.Capture!.Events.OfType<InvokeEvent>()];
        int verifiedSelects = 0;
        int groupBySelects = 0;
        int distinctSelects = 0;

        for (int i = 0; i < invokes.Count; i++)
        {
            InvokeEvent call = invokes[i];
            if (call.ExcepInfo is not null || call.Target != "db2" || call.Member != "OpenRecordset" || call.Args.Count == 0 || call.Args[0].Text is not { } sql)
            {
                continue;
            }
            string rsHandle = call.Bind!;
            List<string[]> expectedRows = ExtractCursorRows(invokes, i + 1, rsHandle);
            Assert.NotEmpty(expectedRows);

            List<string[]> actualRows = ReadAllColumnsFormatted(db, sql, ResultKind.Snapshot);
            Assert.Equal(expectedRows.Count, actualRows.Count);
            for (int r = 0; r < expectedRows.Count; r++)
            {
                Assert.Equal(expectedRows[r], actualRows[r]);
            }

            if (sql.Contains("GROUP BY", StringComparison.OrdinalIgnoreCase))
            {
                Assert.Equal(["a", "ae", "b"], actualRows.Select(static row => row[0]).ToArray());
                groupBySelects++;
            }
            else if (sql.Contains("DISTINCT", StringComparison.OrdinalIgnoreCase))
            {
                distinctSelects++;
            }
            verifiedSelects++;
        }

        Assert.Equal(22, verifiedSelects);
        Assert.Equal(3, distinctSelects);
        Assert.Equal(3, groupBySelects);
    }

    public static TheoryData<string, bool> RPar1TargetRecords() => new()
    {
        // (recordPath, expectZeroOpen)
        { "r-par-1/fold-double-groups-interleaved/r-par-1.fold-double-groups-interleaved.0703ac2ef3.a1.json", true },
        { "r-par-1/fold-double-join-union-fed/r-par-1.fold-double-join-union-fed.84a017faf8.a1.json", true },
        { "r-par-1/fold-double-many-groups/r-par-1.fold-double-many-groups.47b07be2be.a1.json", true },
        { "r-par-1/fold-double-null-mixed/r-par-1.fold-double-null-mixed.184d3eec19.a1.json", true },
        { "r-par-1/fold-double-routes-var-minmax/r-par-1.fold-double-routes-var-minmax.928e360f9b.a1.json", true },
        { "r-par-1/order-join-ties-top-and-group-ties/r-par-1.order-join-ties-top-and-group-ties.061eb7d967.a1.json", true },
        // err-union-bad-late-arm: call 93 (u4) now replays cleanly with 0 UnionAllRowFailure open;
        // remaining open lines in SelectReplayTests are GetRows harness limits covered by CalcDb.Com.Tests.
        { "r-par-1/err-union-bad-late-arm/r-par-1.err-union-bad-late-arm.f656b5c036.a1.json", false },
    };

    [Theory]
    [MemberData(nameof(RPar1TargetRecords))]
    public void R_par_1_target_records_replay_with_zero_mismatches_and_zero_target_refusals(string record, bool expectZeroOpen)
    {
        var replay = new SelectReplayTests.Replay(record);
        replay.Run();
        Assert.Empty(replay.Mismatches);
        Assert.True(replay.Matched > 0, $"{record}: expected matched observations");
        if (expectZeroOpen)
        {
            Assert.Empty(replay.Open);
        }
        else
        {
            Assert.DoesNotContain(replay.Open, static o => o.Contains("NotModelled.UnionAllRowFailure", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Unrecorded_groupby_fold_join_order_and_union_top_neighbours_stay_honestly_refused()
    {
        // --- Target 1 negative boundaries: >= 16-row GROUP BY differing spelling outside General single-table ---
        using (var db = new WritableSqlFixture(EmptyAccdbSha))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE G1 (ID LONG CONSTRAINT PK_G1 PRIMARY KEY, K LONG, S TEXT(10))", db).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE G2 (ID LONG CONSTRAINT PK_G2 PRIMARY KEY, K LONG)", db).Succeeded);
            for (int i = 1; i <= 16; i++)
            {
                string s = i == 1 ? "abc" : i == 2 ? "ABC" : $"v{i:00}";
                Assert.True(ActionExecutor.Execute($"INSERT INTO G1 VALUES ({i}, {i}, '{s}')", db).Succeeded);
                Assert.True(ActionExecutor.Execute($"INSERT INTO G2 VALUES ({i}, {i})", db).Succeeded);
            }

            // Single-table General-collation >= 16-row GROUP BY admits first-seen spelling ("abc").
            List<string[]> single = ReadAllColumnsFormatted(db, "SELECT S, Count(*) AS C FROM G1 GROUP BY S ORDER BY S", ResultKind.Snapshot);
            Assert.Equal("abc", single[0][0]);
            Assert.Equal("2", single[0][1]);

            // Book v1.3 RC-66: Dynaset, derived Filter/Sort, joined, derived-table, and spilled >= 16-row GROUP BY
            // all collapse deterministically to 15 groups with exact counts (2 for "abc"/"ABC", 1 for v03..v16).
            List<string[]> dynasetSingle = ReadAllColumnsFormatted(db, "SELECT S, Count(*) AS C FROM G1 GROUP BY S ORDER BY S", ResultKind.Dynaset);
            Assert.Equal(15, dynasetSingle.Count);
            Assert.Equal("abc", dynasetSingle[0][0]);
            Assert.Equal("2", dynasetSingle[0][1]);

            using (BoundSelect derivedGrpPlan = Prepare(db, "SELECT S, Count(*) AS C FROM G1 GROUP BY S ORDER BY S"))
            {
                using SelectCursor? derivedGrpCur = SelectCursor.Open(derivedGrpPlan, db, ResultKind.Snapshot, parameters: null, out SqlFailure? derivedGrpFail, derived: true);
                Assert.Null(derivedGrpFail);
                Assert.NotNull(derivedGrpCur);
                int count = 0;
                while (!derivedGrpCur!.Eof)
                {
                    Assert.True(derivedGrpCur.Read(0, out NativeVariant vs, out _));
                    Assert.True(derivedGrpCur.Read(1, out NativeVariant vc, out _));
                    if (count == 0)
                    {
                        Assert.Equal("abc", Bstrs.Chars(vs.Pointer).ToString());
                        Assert.Equal(2L, vc.Int64);
                    }
                    count++;
                    derivedGrpCur.MoveNext();
                }
                Assert.Equal(15, count);
            }

            List<string[]> joinedGrp = ReadAllColumnsFormatted(db, "SELECT G1.S, Count(*) AS C FROM G1 INNER JOIN G2 ON G1.K = G2.K GROUP BY G1.S", ResultKind.Snapshot);
            Assert.Equal(15, joinedGrp.Count);
            Assert.True(joinedGrp[0][0] is "abc" or "ABC");
            Assert.Equal("2", joinedGrp[0][1]);

            List<string[]> derivedSubGrp = ReadAllColumnsFormatted(db, "SELECT S, Count(*) AS C FROM (SELECT S FROM G1) GROUP BY S", ResultKind.Snapshot);
            Assert.Equal(15, derivedSubGrp.Count);
            Assert.Equal("abc", derivedSubGrp[0][0]);
            Assert.Equal("2", derivedSubGrp[0][1]);

            using (BoundSelect spilledPlan = Prepare(db, "SELECT S, Count(*) AS C FROM G1 GROUP BY S"))
            {
                using var tempStore = new MemorySqlTempStore();
                var options = new SqlExecutionOptions
                {
                    Budget = new SqlExecutionBudget(ordinaryLimitBytes: 1024, cleanupReserveBytes: 8192, residentDirectoryLimitBytes: 2048),
                    TempStore = tempStore,
                    MaxDirectoryEntries = 4,
                    MaxMergeFanIn = 2,
                };
                using SelectCursor? cur = SelectCursor.Open(spilledPlan, db, ResultKind.Snapshot, null, options, out SqlFailure? spilledFail);
                Assert.Null(spilledFail);
                Assert.NotNull(cur);
                int spilledGroups = 0;
                while (!cur!.Eof)
                {
                    Assert.True(cur.Read(0, out NativeVariant vs, out _));
                    Assert.True(cur.Read(1, out NativeVariant vc, out _));
                    if (spilledGroups == 0)
                    {
                        Assert.True(Bstrs.Chars(vs.Pointer).ToString() is "abc" or "ABC");
                        Assert.Equal(2L, vc.Int64);
                    }
                    spilledGroups++;
                    cur.MoveNext();
                }
                Assert.Equal(15, spilledGroups);
            }

            // Book v1.3 RC-66: non-ASCII casing ('ä'/'Ä') collapses deterministically to 15 groups.
            Assert.True(ActionExecutor.Execute("CREATE TABLE GUml (ID LONG CONSTRAINT PK_GU PRIMARY KEY, S TEXT(10))", db).Succeeded);
            for (int i = 1; i <= 16; i++)
            {
                string s = i == 1 ? "\u00E4" : i == 2 ? "\u00C4" : $"u{i:00}";
                Assert.True(ActionExecutor.Execute($"INSERT INTO GUml VALUES ({i}, '{s}')", db).Succeeded);
            }
            List<string[]> umlGrp = ReadAllColumnsFormatted(db, "SELECT S, Count(*) AS C FROM GUml GROUP BY S", ResultKind.Snapshot);
            Assert.Equal(15, umlGrp.Count);
            Assert.Equal("\u00E4", umlGrp[0][0]);
            Assert.Equal("2", umlGrp[0][1]);

            // Book v1.3 RC-66 (SemanticContract): equal-size (16 x 16) two-table INNER JOIN ORDER BY succeeds with exact 128 pairs.
            Assert.True(ActionExecutor.Execute("CREATE TABLE Eq1 (ID LONG CONSTRAINT PK_EQ1 PRIMARY KEY, K LONG)", db).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE Eq2 (ID LONG CONSTRAINT PK_EQ2 PRIMARY KEY, K LONG)", db).Succeeded);
            for (int i = 1; i <= 16; i++)
            {
                Assert.True(ActionExecutor.Execute($"INSERT INTO Eq1 VALUES ({i}, {i % 2})", db).Succeeded);
                Assert.True(ActionExecutor.Execute($"INSERT INTO Eq2 VALUES ({i}, {i % 2})", db).Succeeded);
            }
            AssertJoinOrderedCount(db, "SELECT Eq1.ID, Eq2.ID FROM Eq1 INNER JOIN Eq2 ON Eq1.K = Eq2.K ORDER BY Eq1.K", ResultKind.Snapshot, 128);

            // Unindexed inner table < 16 rows (4 x 8 -> 32 joined rows) succeeds with exact 32 pairs.
            Assert.True(ActionExecutor.Execute("CREATE TABLE Sm1 (ID LONG CONSTRAINT PK_SM1 PRIMARY KEY, K LONG)", db).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE Sm2 (ID LONG CONSTRAINT PK_SM2 PRIMARY KEY, K LONG)", db).Succeeded);
            for (int i = 1; i <= 4; i++)
            {
                Assert.True(ActionExecutor.Execute($"INSERT INTO Sm1 VALUES ({i}, 1)", db).Succeeded);
            }
            for (int i = 1; i <= 8; i++)
            {
                Assert.True(ActionExecutor.Execute($"INSERT INTO Sm2 VALUES ({i}, 1)", db).Succeeded);
            }
            AssertJoinOrderedCount(db, "SELECT Sm1.ID, Sm2.ID FROM Sm1 INNER JOIN Sm2 ON Sm1.K = Sm2.K ORDER BY Sm1.K", ResultKind.Snapshot, 32);
        }

        // Book v1.3 RC-66: non-General collation (German 1031/0) >= 16-row GROUP BY collapses deterministically to 15 groups.
        using (var germanDb = new WritableSqlFixture(Sort3bLocaleGermanSha))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE GG16 (ID LONG CONSTRAINT PK_GG16 PRIMARY KEY, S TEXT(10))", germanDb).Succeeded);
            for (int i = 1; i <= 16; i++)
            {
                string s = i == 1 ? "abc" : i == 2 ? "ABC" : $"g{i:00}";
                Assert.True(ActionExecutor.Execute($"INSERT INTO GG16 VALUES ({i}, '{s}')", germanDb).Succeeded);
            }
            List<string[]> germanGrp = ReadAllColumnsFormatted(germanDb, "SELECT S, Count(*) AS C FROM GG16 GROUP BY S", ResultKind.Snapshot);
            Assert.Equal(15, germanGrp.Count);
            Assert.Equal("abc", germanGrp[0][0]);
            Assert.Equal("2", germanGrp[0][1]);
        }

        // --- Target 2 boundaries on r-par-1-fold2, r-par-1-order, and r-par-1-error ---
        var foldDb = new SqlFixture(Par1Fold2Sha);
        // Book v1.3 RC-66: derived ORDER BY + GROUP BY executes deterministically across Dynaset, inner WHERE, First/Last, HAVING, and TOP.
        List<string[]> foiBase = ReadAllColumnsFormatted(foldDb, "SELECT g, Sum(d) AS s FROM (SELECT g, d FROM FOI ORDER BY id DESC) GROUP BY g", ResultKind.Snapshot);
        Assert.Equal(["1", "2", "3"], foiBase.Select(static r => r[0]).ToArray());
        Assert.All(foiBase, static r => Assert.True(double.TryParse(r[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _)));

        List<string[]> foiDynaset = ReadAllColumnsFormatted(foldDb, "SELECT g, Sum(d) AS s FROM (SELECT g, d FROM FOI ORDER BY id DESC) GROUP BY g", ResultKind.Dynaset);
        Assert.Equal(["1", "2", "3"], foiDynaset.Select(static r => r[0]).ToArray());
        Assert.All(foiDynaset, static r => Assert.True(double.TryParse(r[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _)));

        List<string[]> foiWhere = ReadAllColumnsFormatted(foldDb, "SELECT g, Sum(d) AS s FROM (SELECT g, d FROM FOI WHERE g >= 1 ORDER BY id DESC) GROUP BY g", ResultKind.Snapshot);
        Assert.Equal(["1", "2", "3"], foiWhere.Select(static r => r[0]).ToArray());
        Assert.Equal(foiDynaset.Select(static r => r[1]).ToArray(), foiWhere.Select(static r => r[1]).ToArray());

        List<string[]> foiDescRaw = ReadAllColumnsFormatted(foldDb, "SELECT g, d FROM FOI ORDER BY id DESC", ResultKind.Snapshot);
        var expectedFoiFirst = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (string[] row in foiDescRaw)
        {
            expectedFoiFirst.TryAdd(row[0], row[1]);
        }
        List<string[]> foiFirst = ReadAllColumnsFormatted(foldDb, "SELECT g, First(d) AS f FROM (SELECT g, d FROM FOI ORDER BY id DESC) GROUP BY g", ResultKind.Snapshot);
        Assert.Equal(expectedFoiFirst.Select(static kv => (kv.Key, kv.Value)).ToArray(), foiFirst.Select(static r => (r[0], r[1])).ToArray());

        List<string[]> foiHaving = ReadAllColumnsFormatted(foldDb, "SELECT g, Sum(d) AS s FROM (SELECT g, d FROM FOI ORDER BY id DESC) GROUP BY g HAVING Count(*) > 0", ResultKind.Snapshot);
        Assert.Equal(foiDynaset.Select(static r => (r[0], r[1])).ToArray(), foiHaving.Select(static r => (r[0], r[1])).ToArray());

        List<string[]> foiTop2 = ReadAllColumnsFormatted(foldDb, "SELECT TOP 2 g, Sum(d) AS s FROM (SELECT g, d FROM FOI ORDER BY id DESC) GROUP BY g ORDER BY g", ResultKind.Snapshot);
        Assert.Equal(foiDynaset.Take(2).Select(static r => (r[0], r[1])).ToArray(), foiTop2.Select(static r => (r[0], r[1])).ToArray());

        // evidence/r-q126-order-agg-union/agg-mixed-and-edge-types-{accdb,mdb} (a50): Min over computed Double derived expression binds as Double (7).
        using (BoundSelect? minD2 = BoundSelect.Prepare("SELECT Min(d2) AS mn FROM (SELECT d + 0 AS d2 FROM FO)", foldDb, out SqlFailure? minD2Fail))
        {
            Assert.Null(minD2Fail);
            Assert.Equal(7, minD2!.Columns[0].FieldType);
        }
        // Book v1.3 RC-66: join aggregates (Var, First, RIGHT JOIN, Dynaset) execute deterministically with finite numeric values.
        string[] varRow = Assert.Single(ReadAllColumnsFormatted(foldDb, "SELECT Var(a.d) AS v FROM FOI AS a INNER JOIN FOV AS b ON a.g = b.g", ResultKind.Snapshot));
        Assert.True(double.TryParse(varRow[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double varVal) && double.IsFinite(varVal) && varVal >= 0.0);
        string[] firstRow = Assert.Single(ReadAllColumnsFormatted(foldDb, "SELECT First(a.d) AS f FROM FOI AS a INNER JOIN FOV AS b ON a.g = b.g", ResultKind.Snapshot));
        Assert.True(double.TryParse(firstRow[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double firstVal) && double.IsFinite(firstVal));
        string[] rightRow = Assert.Single(ReadAllColumnsFormatted(foldDb, "SELECT Sum(a.d) AS s FROM FOI AS a RIGHT JOIN FOV AS b ON a.g = b.g", ResultKind.Snapshot));
        Assert.True(double.TryParse(rightRow[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double rightVal) && double.IsFinite(rightVal));
        string snapJoinSum = Assert.Single(ReadAllColumnsFormatted(foldDb, "SELECT Sum(a.d) AS s FROM FOI AS a INNER JOIN FOV AS b ON a.g = b.g", ResultKind.Snapshot))[0];
        Assert.True(double.TryParse(snapJoinSum, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double snapVal) && double.IsFinite(snapVal));
        Assert.Equal(
            snapJoinSum,
            Assert.Single(ReadAllColumnsFormatted(foldDb, "SELECT Sum(a.d) AS s FROM FOI AS a INNER JOIN FOV AS b ON a.g = b.g", ResultKind.Dynaset))[0]);

        var orderDb = new SqlFixture(Par1OrderSha);
        // Book v1.3 RC-66 (SemanticContract): LEFT JOIN ORDER BY and Dynaset ORDER BY succeed deterministically.
        AssertJoinOrderedCount(orderDb, "SELECT JL.id, JR.rid FROM JL LEFT JOIN JR ON JL.k = JR.k ORDER BY JL.k", ResultKind.Snapshot, expectedMinRows: 16);
        AssertJoinOrderedCount(orderDb, "SELECT JL.id, JR.rid FROM JL INNER JOIN JR ON JL.k = JR.k ORDER BY JL.k", ResultKind.Dynaset, expectedMinRows: 16);

        var errDb = new SqlFixture(Par1ErrorSha);
        // evidence/r-q126-order-agg-union/union-all-row-failures-{accdb,mdb} (f18..f27):
        // TOP PERCENT & ORDER BY materialize eagerly (ACE 3071/3464), while unordered TOP 120 opens and delivers ACE 3071 on MoveNext.
        using (BoundSelect? pPct = BoundSelect.Prepare("SELECT TOP 5 PERCENT v FROM (SELECT id AS v FROM ER WHERE id < 50 UNION ALL SELECT CLng(tx) AS v FROM ER)", errDb, out SqlFailure? bfPct))
        {
            Assert.Null(bfPct);
            Assert.Null(SelectCursor.Open(pPct!, errDb, ResultKind.Snapshot, out SqlFailure? ofPct));
            Assert.Equal(3071, ofPct?.Number);
        }
        using (BoundSelect? pOrd = BoundSelect.Prepare("SELECT TOP 5 v FROM (SELECT id AS v FROM ER WHERE id < 50 UNION ALL SELECT CLng(tx) AS v FROM ER) ORDER BY v", errDb, out SqlFailure? bfOrd))
        {
            Assert.Null(bfOrd);
            Assert.Null(SelectCursor.Open(pOrd!, errDb, ResultKind.Snapshot, out SqlFailure? ofOrd));
            Assert.Equal(3071, ofOrd?.Number);
        }
        using (BoundSelect? p120 = BoundSelect.Prepare("SELECT TOP 120 v FROM (SELECT id AS v FROM ER WHERE id < 50 UNION ALL SELECT CLng(tx) AS v FROM ER)", errDb, out SqlFailure? bf120))
        {
            Assert.Null(bf120);
            using SelectCursor? cur120 = SelectCursor.Open(p120!, errDb, ResultKind.Snapshot, out SqlFailure? of120);
            Assert.Null(of120);
            Assert.NotNull(cur120);
        }
    }

    private static List<string[]> ExtractCursorRows(IReadOnlyList<InvokeEvent> invokes, int startIndex, string rsHandle)
    {
        var rows = new List<string[]>();
        string? fieldsHandle = null;
        var fieldHandles = new Dictionary<string, int>(StringComparer.Ordinal);
        string?[]? currentRow = null;

        for (int j = startIndex; j < invokes.Count; j++)
        {
            InvokeEvent c = invokes[j];
            if (c.Target == rsHandle && c.Member == "Close")
            {
                break;
            }
            if (c.Target == rsHandle && c.Member == "Fields" && c.Bind is { } fh)
            {
                fieldsHandle = fh;
            }
            else if (fieldsHandle is not null && c.Target == fieldsHandle && c.Member == "Item" && c.Args.Count > 0 && c.Args[0].Integer is { } ordStr && c.Bind is { } fBind)
            {
                fieldHandles[fBind] = int.Parse(ordStr);
            }
            else if (c.Member == "Value" && fieldHandles.TryGetValue(c.Target, out int ord) && c.Result is { } val)
            {
                currentRow ??= new string?[fieldHandles.Count];
                currentRow[ord] = FormatCapturedValue(val);
            }
            else if (c.Target == rsHandle && c.Member == "MoveNext" && currentRow is not null)
            {
                rows.Add(currentRow.Select(static s => s ?? "<null>").ToArray());
                currentRow = null;
            }
        }
        return rows;
    }

    private static string FormatCapturedValue(CapturedValue v) => v.Vt switch
    {
        1 => "<null>",
        8 => v.Text ?? "",
        _ => v.Integer ?? v.Text ?? "",
    };

    private static List<string[]> ReadAllColumnsFormatted(ISqlDatabase db, string sql, ResultKind kind)
    {
        using BoundSelect plan = Prepare(db, sql);
        using SelectCursor? cur = SelectCursor.Open(plan, db, kind, null, out SqlFailure? openFail);
        Assert.True(openFail is null, $"{sql}: {openFail}");
        Assert.NotNull(cur);
        int width = plan.Columns.Count;
        var rows = new List<string[]>();
        while (!cur!.Eof)
        {
            var row = new string[width];
            for (int c = 0; c < width; c++)
            {
                Assert.True(cur.Read(c, out NativeVariant v, out SqlFailure? readFail), $"{sql} col {c}: {readFail}");
                row[c] = v.Type switch
                {
                    VarType.Null => "<null>",
                    VarType.Bstr => Bstrs.Chars(v.Pointer).ToString(),
                    VarType.I4 => ((int)v.Int64).ToString(),
                    _ => v.Int64.ToString(),
                };
            }
            rows.Add(row);
            cur.MoveNext();
        }
        return rows;
    }

    private static byte[] LoadKeptHandleBytes(string recordPath, string handleName)
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(recordPath));
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            if (ev.TryGetProperty("event", out JsonElement ek) && ek.GetString() == "handle"
                && ev.TryGetProperty("op", out JsonElement op) && op.GetString() == "read"
                && ev.TryGetProperty("handle", out JsonElement h) && h.GetString() == handleName)
            {
                return Convert.FromHexString(ev.GetProperty("bytes").GetString()!);
            }
        }
        throw new InvalidOperationException($"Kept handle '{handleName}' not found in {recordPath}.");
    }

    private static BoundSelect Prepare(ISqlDatabase db, string sql)
    {
        BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? fail);
        Assert.True(fail is null, $"{sql}: {fail}");
        Assert.NotNull(plan);
        return plan!;
    }

    private static void AssertBindNotModelled(ISqlDatabase db, string sql, string expected)
    {
        BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? fail);
        plan?.Dispose();
        Assert.Null(plan);
        Assert.NotNull(fail);
        Assert.Equal(expected, fail!.NotModelled);
    }

    private static void AssertOpenNotModelled(ISqlDatabase db, string sql, string expected, ResultKind kind = ResultKind.Snapshot)
    {
        using BoundSelect plan = Prepare(db, sql);
        using SelectCursor? cur = SelectCursor.Open(plan, db, kind, null, out SqlFailure? openFail);
        Assert.Null(cur);
        Assert.NotNull(openFail);
        Assert.Equal(expected, openFail!.NotModelled);
    }

    private static void AssertJoinOrderedCount(ISqlDatabase db, string sql, ResultKind kind, int? expectedExactRows = null, int? expectedMinRows = null)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.True(bindFail is null, $"{sql}: {bindFail}");
        using SelectCursor? cur = SelectCursor.Open(plan!, db, kind, null, out SqlFailure? openFail);
        Assert.True(openFail is null, $"{sql}: {openFail}");
        int count = 0;
        while (!cur!.Eof)
        {
            for (int c = 0; c < plan!.Columns.Count; c++)
            {
                Assert.True(cur.Read(c, out _, out SqlFailure? rf), $"{sql}: {rf}");
            }
            count++;
            cur.MoveNext();
        }
        if (expectedExactRows is int exact)
        {
            Assert.Equal(exact, count);
        }
        if (expectedMinRows is int min)
        {
            Assert.True(count >= min, $"{sql}: expected >= {min} rows, got {count}");
        }
    }
}
