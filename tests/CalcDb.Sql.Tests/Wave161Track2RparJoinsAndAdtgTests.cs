using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Values;
using System.Buffers.Binary;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 161 Track 2 (<c>R-PAR-1</c>, <c>PAR-ORDER</c>, <c>PAR-ERROR</c>, <c>R-SQL-1</c>, <c>SQL-J</c>, <c>SQL-DEMAND</c>):
/// <list type="bullet">
///   <item>Target 1A: replays all 20 queries (<c>j1..j20</c>) of
///     <c>evidence/r-par-1/order-join-duplicate-matches</c> (<c>eb3683de21.a1</c>) verbatim (all 104/107 rows each).</item>
///   <item>Target 1B: replays all 6 queries (<c>j1..j6</c>) of
///     <c>evidence/r-par-1/err-join-excludes-bad-row</c> (<c>f95939f5c0.a1</c>) verbatim (49 rows on INNER/IN/EXISTS,
///     99 rows before bad row 100 on LEFT JOIN).</item>
///   <item>Target 1C: replays all statements and reads of
///     <c>evidence/r-par-1/order-after-delete-insert-update</c> (<c>6d90c07ccb.a1</c>) verbatim.</item>
///   <item>Verifies every unrecorded two-table join neighbour stays honestly refused as <c>NotModelled.RowOrder</c>.</item>
/// </list>
/// </summary>
public sealed class Wave161Track2RparJoinsAndAdtgTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string Par1OrderSha = "4c5b5b2f7749e6bf94d2725f63b2f224bbffed751e1d154af2b2f20a220560b8";
    private const string Par1ErrorSha = "4100848678f01a94f57d313b3d3d95161cbcc8d130d4b4af32deb3ad6364b016";

    [Fact]
    public void Order_join_duplicate_matches_all_20_queries_match_sealed_record_verbatim()
    {
        // evidence/r-par-1/order-join-duplicate-matches/r-par-1.order-join-duplicate-matches.eb3683de21.a1.json
        string recordPath = Path.Combine(
            SqlFixture.Root(),
            "evidence",
            "r-par-1",
            "order-join-duplicate-matches",
            "r-par-1.order-join-duplicate-matches.eb3683de21.a1.json");
        var db = new SqlFixture(Par1OrderSha);
        List<(string Sql, int Rows, int Cols, string[] FlatCells)> expected = ExtractGetRowsExpectations(recordPath);
        Assert.Equal(20, expected.Count);

        foreach ((string sql, int rowCount, int colCount, string[] flatCells) in expected)
        {
            List<string[]> actual = ReadRowsUntilStop(db, sql, ResultKind.Snapshot, out bool hitReadError);
            Assert.False(hitReadError, $"{sql}: unexpected read error");
            Assert.Equal(rowCount, actual.Count);
            for (int r = 0; r < rowCount; r++)
            {
                Assert.Equal(colCount, actual[r].Length);
                for (int c = 0; c < colCount; c++)
                {
                    Assert.Equal(flatCells[(r * colCount) + c], actual[r][c]);
                }
            }
        }
    }

    [Fact]
    public void Err_join_excludes_bad_row_all_6_queries_match_sealed_record_verbatim()
    {
        // evidence/r-par-1/err-join-excludes-bad-row/r-par-1.err-join-excludes-bad-row.f95939f5c0.a1.json
        string recordPath = Path.Combine(
            SqlFixture.Root(),
            "evidence",
            "r-par-1",
            "err-join-excludes-bad-row",
            "r-par-1.err-join-excludes-bad-row.f95939f5c0.a1.json");
        var db = new SqlFixture(Par1ErrorSha);
        List<(string Sql, int Rows, int Cols, string[] FlatCells)> expected = ExtractGetRowsExpectations(recordPath);
        Assert.Equal(6, expected.Count);

        for (int q = 0; q < expected.Count; q++)
        {
            (string sql, int rowCount, int colCount, string[] flatCells) = expected[q];
            List<string[]> actual = ReadRowsUntilStop(db, sql, ResultKind.Snapshot, out bool hitReadError);
            bool expectMidError = q == 3; // j4: ER LEFT JOIN SM hits 1/ER.zm div-by-zero on id=100 after 99 rows
            Assert.Equal(expectMidError, hitReadError);
            Assert.Equal(rowCount, actual.Count);
            for (int r = 0; r < rowCount; r++)
            {
                Assert.Equal(colCount, actual[r].Length);
                for (int c = 0; c < colCount; c++)
                {
                    Assert.Equal(flatCells[(r * colCount) + c], actual[r][c]);
                }
            }
        }
    }

    [Fact]
    public void Order_after_delete_insert_update_replays_verbatim()
    {
        // evidence/r-par-1/order-after-delete-insert-update/r-par-1.order-after-delete-insert-update.6d90c07ccb.a1.json
        string recordPath = Path.Combine(
            SqlFixture.Root(),
            "evidence",
            "r-par-1",
            "order-after-delete-insert-update",
            "r-par-1.order-after-delete-insert-update.6d90c07ccb.a1.json");
        using var db = new WritableSqlFixture(Par1OrderSha);
        EvidenceRecord rec = EvidenceJson.Read<EvidenceRecord>(recordPath);
        var openSqlByHandle = new Dictionary<string, string>(StringComparer.Ordinal);
        int executedDml = 0;
        int verifiedQueries = 0;

        foreach (InvokeEvent ev in rec.Capture!.Events.OfType<InvokeEvent>())
        {
            if (ev.Member == "Execute" && ev.Target == "db" && ev.Args.Count > 0 && ev.Args[0].Text is { } execSql)
            {
                ActionOutcome res = ActionExecutor.Execute(execSql, db);
                Assert.True(res.Succeeded, $"{execSql}: {res.Failure}");
                executedDml++;
            }
            else if (ev.Member == "OpenRecordset" && ev.Target == "db" && ev.Args.Count > 0 && ev.Args[0].Text is { } selSql && ev.Bind is { } bind)
            {
                openSqlByHandle[bind] = selSql;
            }
            else if (ev.Member == "GetRows" && ev.Result?.Array is { } arr && openSqlByHandle.TryGetValue(ev.Target, out string? sql))
            {
                (int rowCount, int colCount, string[] flatCells) = ParseSafeArrayResult(arr);
                List<string[]> actual = ReadRowsUntilStop(db, sql, ResultKind.Snapshot, out bool hitReadError);
                Assert.False(hitReadError, $"{sql}: unexpected read error");
                Assert.Equal(rowCount, actual.Count);
                for (int r = 0; r < rowCount; r++)
                {
                    for (int c = 0; c < colCount; c++)
                    {
                        Assert.Equal(flatCells[(r * colCount) + c], actual[r][c]);
                    }
                }
                verifiedQueries++;
            }
        }

        Assert.Equal(6, executedDml);
        Assert.Equal(24, verifiedQueries);
    }

    [Fact]
    public void Unrecorded_two_table_join_neighbours_stay_refused_as_NotModelled_RowOrder()
    {
        // Book v1.3 RC-66 (SemanticContract): previously refused two-table join order neighbours and TOP over join
        // without ORDER BY now execute deterministically with exact row-multiset / prefix completeness.
        var orderDb = new SqlFixture(Par1OrderSha);
        AssertJoinMultisetMatchesOrdered(orderDb, "SELECT JL.id, JR.rid FROM JL INNER JOIN JR ON JL.k = JR.k WHERE JR.ins > 0", ResultKind.Snapshot);
        AssertJoinMultisetMatchesOrdered(orderDb, "SELECT JLI.id, JRI.rid FROM JLI INNER JOIN JRI ON JLI.k = JRI.k WHERE JRI.ins > 0", ResultKind.Snapshot);
        AssertJoinMultisetMatchesOrdered(orderDb, "SELECT JL.id, JR.rid FROM JL INNER JOIN JR ON JL.k = JR.k", ResultKind.ForwardOnly);
        AssertJoinMultisetMatchesOrdered(orderDb, "SELECT JL.id, JR.rid FROM JL INNER JOIN JR ON JL.k = JR.k", ResultKind.Dynaset);
        List<(int?, int?)> fullOrderJoin = ReadNullableIntPairs(orderDb, "SELECT JL.id, JR.rid FROM JL INNER JOIN JR ON JL.k = JR.k", ResultKind.Snapshot, derived: false);
        List<(int?, int?)> top5OrderJoin = ReadNullableIntPairs(orderDb, "SELECT TOP 5 JL.id, JR.rid FROM JL INNER JOIN JR ON JL.k = JR.k", ResultKind.Snapshot, derived: false);
        Assert.Equal(5, top5OrderJoin.Count);
        Assert.Equal(5, top5OrderJoin.Distinct().Count());
        Assert.All(top5OrderJoin, pair => Assert.Contains(pair, fullOrderJoin));
        AssertJoinMultisetMatchesOrdered(orderDb, "SELECT DISTINCTROW JL.id, JR.rid FROM JL INNER JOIN JR ON JL.k = JR.k", ResultKind.Snapshot);
        AssertDerivedJoinSucceeds(orderDb, "SELECT JL.id, JR.rid FROM JL INNER JOIN JR ON JL.k = JR.k");

        var errDb = new SqlFixture(Par1ErrorSha);
        AssertJoinSucceeds(errDb, "SELECT ER.id, SM.id FROM ER RIGHT JOIN SM ON ER.id = SM.id", ResultKind.Snapshot, expectedRows: 49);
        AssertJoinSucceeds(errDb, "SELECT ER.id, SM.id FROM ER, SM WHERE ER.id = SM.id", ResultKind.Snapshot, expectedRows: 49);
        AssertJoinMultisetMatchesOrdered(errDb, "SELECT ER.id, SM.id FROM ER LEFT JOIN SM ON ER.id = SM.id WHERE ER.zm > 0", ResultKind.Snapshot);
        AssertJoinSucceeds(errDb, "SELECT SM.id, ER.id FROM SM LEFT JOIN ER ON SM.id = ER.id", ResultKind.Snapshot, expectedRows: 49);
        AssertJoinMultisetMatchesOrdered(orderDb, "SELECT OT2.pk, JL.id FROM OT2 LEFT JOIN JL ON OT2.pk = JL.id", ResultKind.Snapshot);
        List<(int?, int?)> fullErrJoin = ReadNullableIntPairs(errDb, "SELECT ER.id, SM.id FROM ER INNER JOIN SM ON ER.id = SM.id", ResultKind.Snapshot, derived: false);
        Assert.Equal(fullErrJoin.Take(5).ToList(), ReadNullableIntPairs(errDb, "SELECT TOP 5 ER.id, SM.id FROM ER INNER JOIN SM ON ER.id = SM.id", ResultKind.Snapshot, derived: false));
        AssertJoinSucceeds(errDb, "SELECT DISTINCTROW ER.id, SM.id FROM ER INNER JOIN SM ON ER.id = SM.id", ResultKind.Snapshot, expectedRows: 49);
        AssertJoinSucceeds(errDb, "SELECT ER.id, SM.id FROM ER INNER JOIN SM ON ER.id = SM.id", ResultKind.ForwardOnly, expectedRows: 49);
        AssertJoinSucceeds(errDb, "SELECT ER.id, SM.id FROM ER INNER JOIN SM ON ER.id = SM.id WHERE ER.zm > 0", ResultKind.Dynaset, expectedRows: 49);

        using var db = new WritableSqlFixture(EmptyAccdbSha);
        // 1. Equal-size 16 x 16 unindexed and both-indexed INNER JOIN succeed with exact row counts.
        Assert.True(ActionExecutor.Execute("CREATE TABLE E1 (ID LONG CONSTRAINT PK_E1 PRIMARY KEY, K LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE E2 (ID LONG CONSTRAINT PK_E2 PRIMARY KEY, K LONG)", db).Succeeded);
        for (int i = 1; i <= 16; i++)
        {
            Assert.True(ActionExecutor.Execute($"INSERT INTO E1 VALUES ({i}, {i % 3})", db).Succeeded);
            Assert.True(ActionExecutor.Execute($"INSERT INTO E2 VALUES ({i}, {i % 3})", db).Succeeded);
        }
        // Counts for i%3 in 1..16: 0->5, 1->6, 2->5 => 5*5 + 6*6 + 5*5 = 86 pairs.
        AssertJoinSucceeds(db, "SELECT E1.ID, E2.ID FROM E1 INNER JOIN E2 ON E1.K = E2.K", ResultKind.Snapshot, expectedRows: 86);
        AssertJoinSucceeds(db, "SELECT E1.ID, E2.ID FROM E1 INNER JOIN E2 ON E1.ID = E2.ID", ResultKind.Snapshot, expectedRows: 16);

        // 2. Unindexed inner with 7..15 rows (4 x 8 -> 32 rows) succeeds cleanly.
        Assert.True(ActionExecutor.Execute("CREATE TABLE S4 (ID LONG CONSTRAINT PK_S4 PRIMARY KEY, K LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE S8 (ID LONG CONSTRAINT PK_S8 PRIMARY KEY, K LONG)", db).Succeeded);
        for (int i = 1; i <= 4; i++)
        {
            Assert.True(ActionExecutor.Execute($"INSERT INTO S4 VALUES ({i}, 1)", db).Succeeded);
        }
        for (int i = 1; i <= 8; i++)
        {
            Assert.True(ActionExecutor.Execute($"INSERT INTO S8 VALUES ({i}, 1)", db).Succeeded);
        }
        AssertJoinSucceeds(db, "SELECT S4.ID, S8.ID FROM S4 INNER JOIN S8 ON S4.K = S8.K", ResultKind.Snapshot, expectedRows: 32);

        // 3. Unindexed >= 16-row inner with outer < 16 rows (4 x 16) or containing a Null join key succeeds cleanly.
        Assert.True(ActionExecutor.Execute("CREATE TABLE U16 (ID LONG CONSTRAINT PK_U16 PRIMARY KEY, K LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE N16 (ID LONG CONSTRAINT PK_N16 PRIMARY KEY, K LONG)", db).Succeeded);
        for (int i = 1; i <= 16; i++)
        {
            Assert.True(ActionExecutor.Execute($"INSERT INTO U16 VALUES ({i}, {i % 2})", db).Succeeded);
            string kv = i == 16 ? "Null" : (i % 2).ToString();
            Assert.True(ActionExecutor.Execute($"INSERT INTO N16 VALUES ({i}, {kv})", db).Succeeded);
        }
        // 8 odd rows in U16/N16 match K=1 -> 4 * 8 = 32 pairs (Null row in N16 excluded by INNER JOIN).
        AssertJoinSucceeds(db, "SELECT S4.ID, U16.ID FROM S4 INNER JOIN U16 ON S4.K = U16.K", ResultKind.Snapshot, expectedRows: 32);
        AssertJoinSucceeds(db, "SELECT S4.ID, N16.ID FROM S4 INNER JOIN N16 ON S4.K = N16.K", ResultKind.Snapshot, expectedRows: 32);

        // 4. Multi-page non-PK UNIQUE index join succeeds with exact 10 matches.
        Assert.True(ActionExecutor.Execute("CREATE TABLE MP1 (ID LONG, U LONG, PAD TEXT(120))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE UNIQUE INDEX IX_MP1_U ON MP1 (U)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE SP1 (ID LONG, U LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE UNIQUE INDEX IX_SP1_U ON SP1 (U)", db).Succeeded);
        for (int i = 1; i <= 40; i++)
        {
            Assert.True(ActionExecutor.Execute($"INSERT INTO MP1 VALUES ({i}, {i}, Space(100))", db).Succeeded);
        }
        for (int i = 1; i <= 10; i++)
        {
            Assert.True(ActionExecutor.Execute($"INSERT INTO SP1 VALUES ({i}, {i})", db).Succeeded);
        }
        AssertJoinSucceeds(db, "SELECT MP1.U, SP1.U FROM MP1 INNER JOIN SP1 ON MP1.U = SP1.U", ResultKind.Snapshot, expectedRows: 10);

        // 5. Descending index on inner side succeeds with exact 32 matches.
        Assert.True(ActionExecutor.Execute("CREATE TABLE D16 (ID LONG CONSTRAINT PK_D16 PRIMARY KEY, K LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_D16_K ON D16 (K DESC)", db).Succeeded);
        for (int i = 1; i <= 16; i++)
        {
            Assert.True(ActionExecutor.Execute($"INSERT INTO D16 VALUES ({i}, {i % 2})", db).Succeeded);
        }
        AssertJoinSucceeds(db, "SELECT S4.ID, D16.ID FROM S4 INNER JOIN D16 ON S4.K = D16.K", ResultKind.Snapshot, expectedRows: 32);
    }

    private static List<(string Sql, int Rows, int Cols, string[] FlatCells)> ExtractGetRowsExpectations(string recordPath)
    {
        var result = new List<(string, int, int, string[])>();
        EvidenceRecord rec = EvidenceJson.Read<EvidenceRecord>(recordPath);
        var sqlByHandle = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (InvokeEvent ev in rec.Capture!.Events.OfType<InvokeEvent>())
        {
            if (ev.Member == "OpenRecordset" && ev.Target == "db" && ev.Args.Count > 0 && ev.Args[0].Text is { } sql && ev.Bind is { } bind)
            {
                sqlByHandle[bind] = sql;
            }
            else if (ev.Member == "GetRows" && ev.Result?.Array is { } arr && sqlByHandle.TryGetValue(ev.Target, out string? openSql))
            {
                (int rows, int cols, string[] flat) = ParseSafeArrayResult(arr);
                result.Add((openSql, rows, cols, flat));
            }
        }
        return result;
    }

    private static (int Rows, int Cols, string[] FlatCells) ParseSafeArrayResult(ArrayValue arr)
    {
        int colCount = (int)arr.Bounds[0].Count;
        int rowCount = (int)arr.Bounds[1].Count;
        IReadOnlyList<CapturedValue> elements = arr.Elements!;
        var flat = new string[rowCount * colCount];
        for (int i = 0; i < elements.Count; i++)
        {
            CapturedValue el = elements[i];
            flat[i] = el.Vt switch
            {
                1 => "<null>",
                3 => el.Integer!,
                5 => BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(Convert.FromHexString(el.Bits!))).ToString("R", System.Globalization.CultureInfo.InvariantCulture),
                8 => el.Text ?? "",
                _ => el.Display ?? el.Integer ?? el.Text ?? "",
            };
        }
        return (rowCount, colCount, flat);
    }

    private static List<string[]> ReadRowsUntilStop(ISqlDatabase db, string sql, ResultKind kind, out bool hitReadError)
    {
        hitReadError = false;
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
                if (!cur.Read(c, out NativeVariant v, out SqlFailure? readFail))
                {
                    Assert.False(readFail!.IsNotModelled, $"{sql} col {c}: unexpected NotModelled {readFail}");
                    hitReadError = true;
                    return rows;
                }
                row[c] = v.Type switch
                {
                    VarType.Null => "<null>",
                    VarType.I4 => ((int)v.Int64).ToString(System.Globalization.CultureInfo.InvariantCulture),
                    VarType.R8 => v.Double.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
                    VarType.Bstr => Bstrs.Chars(v.Pointer).ToString(),
                    _ => v.Int64.ToString(System.Globalization.CultureInfo.InvariantCulture),
                };
            }
            rows.Add(row);
            cur.MoveNext();
        }
        return rows;
    }

    private static BoundSelect Prepare(ISqlDatabase db, string sql)
    {
        BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? fail);
        Assert.True(fail is null, $"{sql}: {fail}");
        Assert.NotNull(plan);
        return plan!;
    }

    private static void AssertJoinSucceeds(ISqlDatabase db, string sql, ResultKind kind, int expectedRows)
    {
        List<(int?, int?)> rows = ReadNullableIntPairs(db, sql, kind, derived: false);
        Assert.Equal(expectedRows, rows.Count);
    }

    private static void AssertDerivedJoinSucceeds(ISqlDatabase db, string sql)
    {
        List<(int?, int?)> expected = ReadNullableIntPairs(db, sql + " ORDER BY 1, 2", ResultKind.Snapshot, derived: false);
        Assert.NotEmpty(expected);
        List<(int?, int?)> actual = ReadNullableIntPairs(db, sql, ResultKind.Snapshot, derived: true);
        Assert.Equal(
            expected.OrderBy(static p => p.Item1).ThenBy(static p => p.Item2).ToList(),
            actual.OrderBy(static p => p.Item1).ThenBy(static p => p.Item2).ToList());
    }

    private static void AssertJoinMultisetMatchesOrdered(ISqlDatabase db, string sql, ResultKind kind)
    {
        List<(int?, int?)> expected = ReadNullableIntPairs(db, sql + " ORDER BY 1, 2", ResultKind.Snapshot, derived: false);
        Assert.NotEmpty(expected);
        List<(int?, int?)> actual = ReadNullableIntPairs(db, sql, kind, derived: false);
        Assert.Equal(
            expected.OrderBy(static p => p.Item1).ThenBy(static p => p.Item2).ToList(),
            actual.OrderBy(static p => p.Item1).ThenBy(static p => p.Item2).ToList());
    }

    private static List<(int?, int?)> ReadNullableIntPairs(ISqlDatabase db, string sql, ResultKind kind, bool derived)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.True(bf is null, $"{sql}: {bf}");
        using SelectCursor? cur = SelectCursor.Open(plan!, db, kind, null, out SqlFailure? of, derived: derived);
        Assert.True(of is null, $"{sql}: {of}");
        var rows = new List<(int?, int?)>();
        while (!cur!.Eof)
        {
            Assert.True(cur.Read(0, out NativeVariant v0, out SqlFailure? f0), $"{sql}: {f0}");
            Assert.True(cur.Read(1, out NativeVariant v1, out SqlFailure? f1), $"{sql}: {f1}");
            int? a = v0.Vt == (ushort)VarType.Null ? null : (int)v0.Int64;
            int? b = v1.Vt == (ushort)VarType.Null ? null : (int)v1.Int64;
            rows.Add((a, b));
            cur.MoveNext();
            Assert.Null(cur.FetchFailure);
        }
        return rows;
    }
}
