using CalcDb.Expressions;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using Xunit.Abstractions;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Focused tests for Wave 21 (W-02, W-06, R-EXPR-1, R-SORT-3, R-CURSOR-1, R-SQL-1):
/// <list type="bullet">
/// <item><c>Filter</c> missing-operator clause excerpt (<c>r-cursor-1b/filter-expression-forms</c> call 203: <c>WHERE N &gt; 20</c>).</item>
/// <item>Indexed vs unindexed <c>FindFirst</c> criteria (<c>r-cursor-1b/find-like-patterns</c>, <c>find-text-quotes</c>;
/// <c>r-fix-cursor-dao/find-like-patterns-unindexed</c>, <c>find-text-quotes-unindexed</c>).</item>
/// <item>SQL collation / multi-key / long-text / GUID / Memo / mixed-type <c>ORDER BY</c> (<c>r-sort-3b/mix-order-*</c>,
/// <c>lg-sql-order</c>, <c>memo-order-sql</c>; <c>r-sort-3/keys-order-sql-accdb</c>, <c>keys-order-sql-mdb</c>;
/// <c>r-q2-fmt-sort/collide-*</c>).</item>
/// </list>
/// </summary>
public sealed class Wave21FindAndSortTests(ITestOutputHelper output)
{
    private const string CursorMainSha = "47f8fa36bfcd0df6185061dc39e47fd46cdac20f372942f9a8ff3a177a8bfbf6";
    private const string FixCursorDaoMainSha = "7e2eddac25f903a97383143de9fd9c8458034ba0802dc8d277e0e20d9bdf3bac";
    private const string KeysOrderAccdbSha = "1969595a7bf160ed36ce7ce610a78a5ae4385f66a945e1fb57cbd0346eeab7e1";

    [Fact]
    public void Filter_where_prefix_and_clause_missing_operator_excerpts_match_records()
    {
        var db = new SqlFixture(CursorMainSha);

        // r-cursor-1b/filter-expression-forms call 203: rs.Filter = "WHERE N > 20" -> derived WHERE WHERE N > 20
        // must fail 3075 with the full clause expression 'WHERE N > 20', not 'WHERE N'.
        using (BoundSelect? plan = BoundSelect.Prepare("SELECT * FROM [F] AS [__src] WHERE WHERE N > 20", db, out SqlFailure? f))
        {
            Assert.Null(plan);
            Assert.NotNull(f);
            Assert.Equal(3075, f!.Number);
            Assert.Equal("Syntax error (missing operator) in query expression 'WHERE N > 20'.", f.Message);
        }

        // With a trailing ORDER BY clause (e.g. derived Filter + Sort), stop before ORDER BY.
        using (BoundSelect? plan = BoundSelect.Prepare("SELECT * FROM [F] AS [__src] WHERE WHERE N > 20 ORDER BY ID", db, out SqlFailure? f))
        {
            Assert.Null(plan);
            Assert.NotNull(f);
            Assert.Equal(3075, f!.Number);
            Assert.Equal("Syntax error (missing operator) in query expression 'WHERE N > 20'.", f.Message);
        }

        // r-cursor-1b/sort-expression-forms call 165: Sort = "ID BADDIR" -> 'ID BADDIR' directly from parser.
        using (BoundSelect? plan = BoundSelect.Prepare("SELECT * FROM [F] AS [__src] ORDER BY ID BADDIR", db, out SqlFailure? f))
        {
            Assert.Null(plan);
            Assert.NotNull(f);
            Assert.Equal(3075, f!.Number);
            Assert.Equal("Syntax error (missing operator) in query expression 'ID BADDIR'.", f.Message);
        }

        // r-def-expr-sql/expr-nonjet-function-names call 665: SELECT * AS v FROM One fails 3141.
        using (BoundSelect? plan = BoundSelect.Prepare("SELECT * AS x FROM F", db, out SqlFailure? f))
        {
            Assert.Null(plan);
            Assert.NotNull(f);
            Assert.Equal(3141, f!.Number);
        }
        // Trailing unexpected tokens after a SELECT expression keep the tail before FROM.
        using (BoundSelect? plan = BoundSelect.Prepare("SELECT 1 a b FROM F", db, out SqlFailure? f))
        {
            Assert.Null(plan);
            Assert.NotNull(f);
            Assert.Equal(3075, f!.Number);
            Assert.Equal("Syntax error (missing operator) in query expression '1 a b'.", f.Message);
        }

        // Qualified .Keyword and #date# literals do not split ScanClauseExpressionEnd early.
        using (BoundSelect? plan = BoundSelect.Prepare("SELECT * FROM [F] AS [__src] WHERE WHERE T.ORDER > 1", db, out SqlFailure? f))
        {
            Assert.Null(plan);
            Assert.NotNull(f);
            Assert.Equal(3075, f!.Number);
            Assert.Equal("Syntax error (missing operator) in query expression 'WHERE T.ORDER > 1'.", f.Message);
        }
        using (BoundSelect? plan = BoundSelect.Prepare("SELECT * FROM [F] AS [__src] WHERE WHERE #2026-01-01# > 1", db, out SqlFailure? f))
        {
            Assert.Null(plan);
            Assert.NotNull(f);
            Assert.Equal(3075, f!.Number);
            Assert.Equal("Syntax error (missing operator) in query expression 'WHERE #2026-01-01# > 1'.", f.Message);
        }
    }

    [Fact]
    public void Find_criteria_keeps_unindexed_quotes_and_like_admitted_and_indexed_text_named()
    {
        var cursorDb = new SqlFixture(CursorMainSha);
        var fixDb = new SqlFixture(FixCursorDaoMainSha);
        var findContext = new ExpressionContext(
            7177,
            TextCompareMode.Database,
            cursorDb.Context.DatabaseOrder,
            ExpressionUse.Find);

        // Unindexed FU (r-fix-cursor-dao/find-text-quotes-unindexed, find-like-patterns-unindexed):
        // doubled delimiters and Like '*' bind cleanly without NotModelled.FindIndexedText.
        var fuSchema = new ExpressionSchema(fixDb.Table("FU")!);
        foreach (string expr in new[] { "S = 'O''Brien'", "S = \"a\"\"b\"", "S Like 'O''B*'", "S Like '*'", "S Like 'a[\"]b'" })
        {
            using FindCriteria? ok = FindCriteria.Bind(expr, fuSchema, findContext, out ExpressionFailure? fail);
            Assert.Null(fail);
            Assert.NotNull(ok);
        }

        // Indexed F / FI (r-cursor-1b/find-text-quotes calls 60/69/132/141, find-like-patterns calls 276/285/294/411/420;
        // r-fix-cursor-dao/find-text-quotes-unindexed call 660, find-like-patterns-unindexed call 1179):
        // single-delimiter quotes and non-indexed columns (P, Q on FI) match; recorded doubled-delimiter '=' / 'LIKE'
        // and 'LIKE *' on indexed S bind cleanly and evaluate false (NoMatch = -1); unrecorded comparisons ('<>',
        // swapped operands, 'NOT LIKE', non-ASCII LIKE patterns) stay NotModelled.FindIndexedText.
        var fSchema = new ExpressionSchema(cursorDb.Table("F")!);
        var fiSchema = new ExpressionSchema(fixDb.Table("FI")!);
        foreach (string expr in new[] { "P Like '*'", "Q Like '*'" })
        {
            using FindCriteria? ok = FindCriteria.Bind(expr, fiSchema, findContext, out ExpressionFailure? fail);
            Assert.Null(fail);
            Assert.NotNull(ok);
        }
        foreach (ExpressionSchema indexedSchema in new[] { fSchema, fiSchema })
        {
            foreach (string expr in new[] { "S = \"O'Brien\"", "S = 'a\"b'", "S Like 'a[\"]b'", "S = 'O''Brien'", "S = \"a\"\"b\"", "S Like 'O''B*'", "S Like '*'" })
            {
                using FindCriteria? ok = FindCriteria.Bind(expr, indexedSchema, findContext, out ExpressionFailure? fail);
                Assert.Null(fail);
                Assert.NotNull(ok);
            }

            foreach (string expr in new[] { "S <> 'O''Brien'", "'O''Brien' = S", "S Not Like 'O''B*'", "S Not Like '*'", "S Like '*O''B*'", "S Like 'a''b'", "S Like '\u00E9*'" })
            {
                using FindCriteria? refused = FindCriteria.Bind(expr, indexedSchema, findContext, out ExpressionFailure? fail);
                Assert.Null(refused);
                Assert.NotNull(fail);
                Assert.Equal("NotModelled.FindIndexedText", fail!.NotModelled);
            }
        }
    }

    [Theory]
    [InlineData("r-sort-3b/mix-order-b/r-sort-3b.mix-order-b.d15681ab36.a1.json")]
    [InlineData("r-sort-3b/mix-order-c/r-sort-3b.mix-order-c.4f01f1e3a2.a1.json")]
    [InlineData("r-sort-3b/mix-order-d/r-sort-3b.mix-order-d.17cd9422c2.a1.json")]
    [InlineData("r-sort-3b/mix-order-n/r-sort-3b.mix-order-n.4210196bc3.a1.json")]
    [InlineData("r-sort-3b/mix-order-r/r-sort-3b.mix-order-r.56830aaf5d.a1.json")]
    [InlineData("r-sort-3b/mix-order-y/r-sort-3b.mix-order-y.6c7b3454bf.a1.json")]
    [InlineData("r-sort-3b/lg-sql-order/r-sort-3b.lg-sql-order.4a905bc2c8.a1.json")]
    [InlineData("r-sort-3b/memo-order-sql/r-sort-3b.memo-order-sql.b21d54e6b3.a1.json")]
    [InlineData("r-sort-3/keys-order-sql-accdb/r-sort-3.keys-order-sql-accdb.17cc8c6be3.a1.json")]
    [InlineData("r-sort-3/keys-order-sql-mdb/r-sort-3.keys-order-sql-mdb.6eeeebf669.a1.json")]
    public void Sort_records_replay_on_the_executor_with_zero_mismatches(string record)
    {
        var replay = new SelectReplayTests.Replay(record);
        replay.Run();
        output.WriteLine($"{record}: {replay.Matched} matched, {replay.Mismatches.Count} mismatched, {replay.Open.Count} not modelled");
        foreach (IGrouping<string, string> open in replay.Open.GroupBy(o => o[(o.IndexOf(": ", StringComparison.Ordinal) + 2)..].Split(':')[0]).OrderByDescending(g => g.Count()))
        {
            output.WriteLine($"  open x{open.Count()}: {open.First()}");
        }
        foreach (string m in replay.Mismatches.Take(25))
        {
            output.WriteLine("  MISMATCH: " + m);
        }
        Assert.Empty(replay.Mismatches);
        Assert.True(replay.Matched > 0);
    }

    [Fact]
    public void Keys_order_sql_accdb_composite_510_digest_and_guid_order_by_match_record()
    {
        var db = new SqlFixture(KeysOrderAccdbSha);

        // r-sort-3/keys-order-sql-accdb calls 15/16 (LK), 47/48 (LK2 unindexed), 19/20 (DESC, DESC), and 43/44 (ORDER BY K, GU):
        // composite ORDER BY keys over 510 bytes use IndexKeys.FinishComposite so (e-acute x 255, N=2) [20] < (N=1) [19],
        // (sharp-s x 255, N=2) [26] < (N=1) [25], and (Han x 255, N=2) [34] < (N=1) [33].
        int[] lkAsc = ReadIds(db, "SELECT ID FROM LK WHERE ID IN (19, 20, 25, 26, 33, 34) ORDER BY K, N");
        int[] lk2Asc = ReadIds(db, "SELECT ID FROM LK2 WHERE ID IN (19, 20, 25, 26, 33, 34) ORDER BY K, N");
        int[] lkGuid = ReadIds(db, "SELECT ID FROM LK WHERE ID IN (19, 20, 25, 26, 33, 34) ORDER BY K, GU");
        Assert.Equal([20, 19, 26, 25, 34, 33], lkAsc);
        Assert.Equal(lkAsc, lk2Asc);
        Assert.Equal([19, 20, 26, 25, 33, 34], lkGuid);

        // Call 19/20: ORDER BY K DESC, N DESC places 33 before 34, 26 before 25, 20 before 19.
        int[] lkDesc = ReadIds(db, "SELECT ID FROM LK WHERE ID IN (19, 20, 25, 26, 33, 34) ORDER BY K DESC, N DESC");
        Assert.Equal([33, 34, 26, 25, 20, 19], lkDesc);

        // Explicit ordinal ORDER BY on GUID (BindPlainPositionKey) and Decimal-fallback paired GUID ORDER BY
        // both match direct ORDER BY GU (GuidTextOrder); derived GUID stays refused as NotModelled.FieldType.
        int[] directGuid = ReadIds(db, "SELECT ID FROM LK WHERE ID IN (19, 20, 25, 26, 33, 34) ORDER BY GU");
        int[] ordinalGuid = ReadIds(db, "SELECT ID, GU FROM LK WHERE ID IN (19, 20, 25, 26, 33, 34) ORDER BY 2");
        int[] fallbackMixedGuid = ReadIds(db, "SELECT ID FROM LK WHERE ID IN (19, 20, 25, 26, 33, 34) ORDER BY IIf(N = 1, 1.0, 1), GU");
        Assert.Equal(directGuid, ordinalGuid);
        Assert.Equal(directGuid, fallbackMixedGuid);

        using (BoundSelect? derivedGuid = BoundSelect.Prepare("SELECT * FROM (SELECT ID, GU FROM LK WHERE ID IN (19, 20, 25, 26, 33, 34)) AS S ORDER BY 2", db, out SqlFailure? derivedFail))
        {
            Assert.Null(derivedGuid);
            Assert.Equal("NotModelled.FieldType", derivedFail?.NotModelled);
        }

        // Ordinal ORDER BY 1 on single explicit GUID column binds cleanly.
        using (BoundSelect? posOnePlan = BoundSelect.Prepare("SELECT GU FROM LK WHERE ID IN (19, 20, 25, 26, 33, 34) ORDER BY 1 DESC", db, out SqlFailure? posOneFail))
        {
            Assert.Null(posOneFail);
            Assert.NotNull(posOnePlan);
        }
    }

    [Fact]
    public void Relational_order_ranks_double_nan_sign_magnitude_consistent_with_index_keys()
    {
        NativeVariant negNan = new() { Vt = (ushort)CalcDb.Foundation.VarType.R8, Double = BitConverter.Int64BitsToDouble(unchecked((long)0xFFF8_0000_0000_0000UL)) };
        NativeVariant negInf = new() { Vt = (ushort)CalcDb.Foundation.VarType.R8, Double = double.NegativeInfinity };
        NativeVariant posZero = new() { Vt = (ushort)CalcDb.Foundation.VarType.R8, Double = 0.0 };
        NativeVariant posNan = new() { Vt = (ushort)CalcDb.Foundation.VarType.R8, Double = BitConverter.Int64BitsToDouble(0x7FF8_0000_0000_0000L) };

        Assert.True(RelationalOrder.TryCompare(negNan, negInf, null, out int c1));
        Assert.True(c1 < 0);
        Assert.True(RelationalOrder.TryCompare(negInf, posNan, null, out int c2));
        Assert.True(c2 < 0);
        Assert.True(RelationalOrder.TryCompare(posZero, posNan, null, out int c3));
        Assert.True(c3 < 0);
        Assert.True(RelationalOrder.TryCompare(posNan, posNan, null, out int c4));
        Assert.Equal(0, c4);
    }

    [Fact]
    public void Collide_bracket_and_expansion_group_by_and_indexed_join_match_records()
    {
        const string emptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";

        // 1. r-q2-fmt-sort/collide-bracket-sharp-s-accdb (q91, q95, q99, q103, q107, q111):
        using (var db = new WritableSqlFixture(emptyAccdbSha))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE L (ID LONG CONSTRAINT PK_L PRIMARY KEY, K TEXT(255))", db, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE INDEX IX_K ON L (K)", db, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE L0 (ID LONG CONSTRAINT PK_L0 PRIMARY KEY, K TEXT(255))", db, options: 128).Succeeded);

            int[] heads = [200, 240, 245, 248, 250, 251, 252, 253, 254];
            for (int k = 0; k < heads.Length; k++)
            {
                string head = new string('\u00DF', heads[k]);
                Assert.True(ActionExecutor.Execute($"INSERT INTO L (ID, K) VALUES ({(2 * k) + 1}, '{head}x')", db, options: 128).Succeeded);
                Assert.True(ActionExecutor.Execute($"INSERT INTO L (ID, K) VALUES ({(2 * k) + 2}, '{head}y')", db, options: 128).Succeeded);
            }
            Assert.True(ActionExecutor.Execute("INSERT INTO L0 (ID, K) SELECT ID, K FROM L", db, options: 128).Succeeded);

            // q91 (L indexed): A.K = B.K matches (17, 18) ONLY; q103 (L0 unindexed): empty.
            var q91 = db.ReadSelect("SELECT A.ID, B.ID FROM L AS A INNER JOIN L AS B ON A.K = B.K WHERE A.ID < B.ID");
            Assert.Single(q91);
            Assert.Equal(["17", "18"], [q91[0][0].Integer!, q91[0][1].Integer!]);
            Assert.Empty(db.ReadSelect("SELECT A.ID, B.ID FROM L0 AS A INNER JOIN L0 AS B ON A.K = B.K WHERE A.ID < B.ID"));

            // q99 (L) and q111 (L0): GROUP BY K ORDER BY K keeps 18 before 17, 15, 16, ..., 1, 2 (18 groups, count 1 each).
            int[] expectedGroupIds = [18, 17, 15, 16, 13, 14, 11, 12, 9, 10, 7, 8, 5, 6, 3, 4, 1, 2];
            var q99 = db.ReadSelect("SELECT MIN(ID), COUNT(*) FROM L GROUP BY K ORDER BY K");
            var q111 = db.ReadSelect("SELECT MIN(ID), COUNT(*) FROM L0 GROUP BY K ORDER BY K");
            Assert.Equal(expectedGroupIds, q99.Select(r => int.Parse(r[0].Integer!)).ToArray());
            Assert.Equal(expectedGroupIds, q111.Select(r => int.Parse(r[0].Integer!)).ToArray());
            Assert.All(q99, r => Assert.Equal("1", r[1].Integer));
        }

        // 2. r-q2-fmt-sort/collide-expansion-ae-ligature and collide-expansion-sharp-s (q90, q94, q98, q110, q114, q118):
        foreach (char unit in new[] { '\u00E6', '\u00DF' })
        {
            using var db = new WritableSqlFixture(emptyAccdbSha);
            Assert.True(ActionExecutor.Execute("CREATE TABLE L (ID LONG CONSTRAINT PK_L PRIMARY KEY, K TEXT(255))", db, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE INDEX IX_K ON L (K)", db, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE L0 (ID LONG CONSTRAINT PK_L0 PRIMARY KEY, K TEXT(255))", db, options: 128).Succeeded);
            string h254 = new string(unit, 254), h200 = new string(unit, 200);
            Assert.True(ActionExecutor.Execute($"INSERT INTO L (ID, K) VALUES (1, '{h254}x')", db, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute($"INSERT INTO L (ID, K) VALUES (2, '{h254}y')", db, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute($"INSERT INTO L (ID, K) VALUES (3, '{h200}x')", db, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute($"INSERT INTO L (ID, K) VALUES (4, '{h200}y')", db, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute($"INSERT INTO L (ID, K) VALUES (5, 'y{h254}')", db, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO L0 (ID, K) SELECT ID, K FROM L", db, options: 128).Succeeded);

            Assert.Equal([2, 1, 3, 4, 5], db.ReadSelect("SELECT MIN(ID), COUNT(*) FROM L GROUP BY K ORDER BY K").Select(r => int.Parse(r[0].Integer!)));
            Assert.Equal([2, 1, 3, 4, 5], db.ReadSelect("SELECT MIN(ID), COUNT(*) FROM L0 GROUP BY K ORDER BY K").Select(r => int.Parse(r[0].Integer!)));
            Assert.Equal([2, 1, 3, 4, 5], db.ReadSelect("SELECT ID FROM L ORDER BY K, ID").Select(r => int.Parse(r[0].Integer!)));
            var jIndexed = db.ReadSelect("SELECT A.ID, B.ID FROM L AS A INNER JOIN L AS B ON A.K = B.K WHERE A.ID < B.ID");
            Assert.Single(jIndexed);
            Assert.Equal(["1", "2"], [jIndexed[0][0].Integer!, jIndexed[0][1].Integer!]);
            Assert.Empty(db.ReadSelect("SELECT A.ID, B.ID FROM L0 AS A INNER JOIN L0 AS B ON A.K = B.K WHERE A.ID < B.ID"));
        }

        // 3. r-q2-fmt-sort/collide-expansion-ffi-ligature (q90, q94, q98, q110, q114, q118):
        using (var db = new WritableSqlFixture(emptyAccdbSha))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE L (ID LONG CONSTRAINT PK_L PRIMARY KEY, K TEXT(255))", db, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE INDEX IX_K ON L (K)", db, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE L0 (ID LONG CONSTRAINT PK_L0 PRIMARY KEY, K TEXT(255))", db, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE L200 (ID LONG CONSTRAINT PK_L200 PRIMARY KEY, K TEXT(255))", db, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE INDEX IX_K200 ON L200 (K)", db, options: 128).Succeeded);
            string h254 = new string('\uFB03', 254), h200 = new string('\uFB03', 200);
            Assert.True(ActionExecutor.Execute($"INSERT INTO L (ID, K) VALUES (1, '{h254}x')", db, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute($"INSERT INTO L (ID, K) VALUES (2, '{h254}y')", db, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute($"INSERT INTO L (ID, K) VALUES (3, '{h200}x')", db, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute($"INSERT INTO L (ID, K) VALUES (4, '{h200}y')", db, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute($"INSERT INTO L (ID, K) VALUES (5, 'y{h254}')", db, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO L0 (ID, K) SELECT ID, K FROM L", db, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute($"INSERT INTO L200 (ID, K) VALUES (3, '{h200}x')", db, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute($"INSERT INTO L200 (ID, K) VALUES (4, '{h200}y')", db, options: 128).Succeeded);

            int[] q90 = db.ReadSelect("SELECT MIN(ID), COUNT(*) FROM L GROUP BY K ORDER BY K").Select(r => int.Parse(r[0].Integer!)).ToArray();
            int[] q94 = db.ReadSelect("SELECT ID FROM L ORDER BY K, ID").Select(r => int.Parse(r[0].Integer!)).ToArray();
            int[] q110 = db.ReadSelect("SELECT MIN(ID), COUNT(*) FROM L0 GROUP BY K ORDER BY K").Select(r => int.Parse(r[0].Integer!)).ToArray();
            int[] q114 = db.ReadSelect("SELECT ID FROM L0 ORDER BY K, ID").Select(r => int.Parse(r[0].Integer!)).ToArray();
            Assert.Equal([4, 3, 2, 1, 5], q90);
            Assert.Equal([2, 1, 4, 3, 5], q94);
            Assert.Equal(q90, q110);
            Assert.Equal(q94, q114);

            // Verbatim q98 on L: 254 x U+FB03 (766 encoded bytes >= 610) does not match, leaving only the 200 x U+FB03
            // pair (604 encoded bytes, IDs 3/4), matching r-q2-fmt-sort/collide-expansion-ffi-ligature call 98/99.
            var q98 = db.ReadSelect("SELECT A.ID, B.ID FROM L AS A INNER JOIN L AS B ON A.K = B.K WHERE A.ID < B.ID");
            Assert.Single(q98);
            Assert.Equal(["3", "4"], [q98[0][0].Integer!, q98[0][1].Integer!]);
            var q200Join = db.ReadSelect("SELECT A.ID, B.ID FROM L200 AS A INNER JOIN L200 AS B ON A.K = B.K WHERE A.ID < B.ID");
            Assert.Single(q200Join);
            Assert.Equal(["3", "4"], [q200Join[0][0].Integer!, q200Join[0][1].Integer!]);
            Assert.Empty(db.ReadSelect("SELECT A.ID, B.ID FROM L0 AS A INNER JOIN L0 AS B ON A.K = B.K WHERE A.ID < B.ID"));
        }
    }

    [Fact]
    public void Ffi_join_collision_cutoff_matches_at_604_ceases_at_610_and_leaves_607_boundary_named()
    {
        // evidence/r-q55-cat-pct/ffi-join-collision-cutoff-accdb call 101 & 109:
        // (1, 2) [604, 604] collide and match; (5, 6) [610, 610], (7, 8) [613, 613], (11, 12) [619, 619], and
        // (17, 18) [628, 628] have inverted CRC16 trailers in call 109 yet cease matching at >= 202 U+FB03 (>= 610 B),
        // as do cross-length pairs (1, 5..18) [604, >=610].
        const string emptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
        using var db = new WritableSqlFixture(emptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE L (ID LONG CONSTRAINT PK_L PRIMARY KEY, K TEXT(255))", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_K ON L (K)", db, options: 128).Succeeded);
        (int Id, int FfiCount, char Suffix)[] rows =
        [
            (1, 200, 'x'), (2, 200, 'y'),
            (5, 202, 'x'), (6, 202, 'y'),
            (7, 203, 'x'), (8, 203, 'y'),
            (11, 205, 'x'), (12, 205, 'y'),
            (17, 208, 'x'), (18, 208, 'y'),
        ];
        foreach ((int id, int ffiCount, char suffix) in rows)
        {
            string val = new string('\uFB03', ffiCount) + suffix;
            Assert.True(ActionExecutor.Execute($"INSERT INTO L (ID, K) VALUES ({id}, '{val}')", db, options: 128).Succeeded);
        }

        var joined = db.ReadSelect("SELECT A.ID, B.ID FROM L AS A INNER JOIN L AS B ON A.K = B.K WHERE A.ID < B.ID ORDER BY A.ID, B.ID");
        string[] actualPairs = [.. joined.Select(r => $"{r[0].Integer}-{r[1].Integer}")];
        Assert.Equal(["1-2"], actualPairs);

        // 201 * U+FB03 (607 B) stays named NotModelled.IndexedJoinCollisionUpperLength because call 101 matched (1, 3)
        // without CRC inversion while omitting CRC-inverted (1, 4), (2, 3), and (2, 4).
        using var boundaryDb = new WritableSqlFixture(emptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE LB (ID LONG CONSTRAINT PK_LB PRIMARY KEY, K TEXT(255))", boundaryDb, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_KB ON LB (K)", boundaryDb, options: 128).Succeeded);
        string h200 = new('\uFB03', 200), h201 = new('\uFB03', 201);
        Assert.True(ActionExecutor.Execute($"INSERT INTO LB (ID, K) VALUES (1, '{h200}x')", boundaryDb, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute($"INSERT INTO LB (ID, K) VALUES (3, '{h201}x')", boundaryDb, options: 128).Succeeded);
        using BoundSelect? plan = BoundSelect.Prepare("SELECT A.ID, B.ID FROM LB AS A INNER JOIN LB AS B ON A.K = B.K WHERE A.ID < B.ID", boundaryDb, out SqlFailure? prepFail);
        Assert.Null(prepFail);
        using SelectCursor? cur = SelectCursor.Open(plan!, boundaryDb, ResultKind.Snapshot, out SqlFailure? openFail);
        Assert.Null(cur);
        Assert.Equal("NotModelled.IndexedJoinCollisionUpperLength", openFail?.NotModelled);
    }

    [Fact]
    public void LenSeries_indexed_text_join_collisions_follow_crc16_order_inversion()
    {
        const string emptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";

        // r-q-fmt-sort/len-series-han-accdb q746/q747: 254*'漢'+'x'/'y' (512 bytes > 510, identical 508-byte prefix),
        // CRC16 34 4E < 3E 4E preserves value order x < y so ACE returns empty (EOF = -1).
        using (var db = new WritableSqlFixture(emptyAccdbSha))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE LD (ID LONG CONSTRAINT PK_LD PRIMARY KEY, K TEXT(255))", db, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE INDEX IX_KD ON LD (K)", db, options: 128).Succeeded);
            string han254 = new('\u6F22', 254);
            Assert.True(ActionExecutor.Execute($"INSERT INTO LD (ID, K) VALUES (81, '{han254}x')", db, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute($"INSERT INTO LD (ID, K) VALUES (82, '{han254}y')", db, options: 128).Succeeded);

            Assert.Empty(db.ReadSelect("SELECT A.ID, B.ID FROM LD AS A INNER JOIN LD AS B ON A.K = B.K WHERE A.ID < B.ID"));
        }

        // r-q-fmt-sort/len-series-sharp-s-accdb q746/q747: 254*'ß'+'x'/'y' (512 bytes > 510, identical 508-byte prefix),
        // CRC16 3B FA > 31 FA inverts value order x < y so ACE false-matches (81, 82).
        using (var db = new WritableSqlFixture(emptyAccdbSha))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE LD (ID LONG CONSTRAINT PK_LD PRIMARY KEY, K TEXT(255))", db, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE INDEX IX_KD ON LD (K)", db, options: 128).Succeeded);
            string ss254 = new('\u00DF', 254);
            Assert.True(ActionExecutor.Execute($"INSERT INTO LD (ID, K) VALUES (81, '{ss254}x')", db, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute($"INSERT INTO LD (ID, K) VALUES (82, '{ss254}y')", db, options: 128).Succeeded);

            var rows = db.ReadSelect("SELECT A.ID, B.ID FROM LD AS A INNER JOIN LD AS B ON A.K = B.K WHERE A.ID < B.ID");
            Assert.Single(rows);
            Assert.Equal(["81", "82"], [rows[0][0].Integer!, rows[0][1].Integer!]);
        }
    }

    [Fact]
    public void Prov_join_field_change_re_resolves_parent_row_on_read()
    {
        // r-def-cursor-dao/prov-join-field-change calls 15-17[0..1]: editing CH.PID from 1 to 2 on a PA INNER JOIN CH
        // dynaset and clearing source reader positions updates the tuple's parent RowId so PAID=2 and PA.V="p2" read
        // immediately before Requery.
        const string defCursorDaoMain = "e6c0d23cc00a646991cc7c6cabd74305f2bc15ce8267745527e686ac13dd8dc0";
        using var db = new WritableSqlFixture(defCursorDaoMain);
        Assert.Null(db.Workspace.BeginTrans());
        ISqlDatabase dynDb = new DynamicTransactionDb(db);

        using BoundSelect? plan = BoundSelect.Prepare(
            "SELECT PA.ID AS PAID, PA.V, CH.ID AS CHID, CH.PID, CH.W FROM PA INNER JOIN CH ON PA.ID = CH.PID ORDER BY CH.ID",
            dynDb,
            out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? cur = SelectCursor.Open(plan!, dynDb, ResultKind.Dynaset, out SqlFailure? openFail);
        Assert.Null(openFail);
        Assert.NotNull(cur);

        Assert.True(cur!.Read(0, out NativeVariant beforePaid, out _));
        Assert.Equal(1L, beforePaid.Int64);

        var rowExpr = (CalcDb.Expressions.IExpressionRow)cur;
        var parentReader = (CalcDb.Isam.RowReader)rowExpr.Source(0)!;
        var childReader = (CalcDb.Isam.RowReader)rowExpr.Source(1)!;
        CalcDb.Format.TableDefinition chTable = db.Table("CH")!;
        CalcDb.Format.ColumnDescriptor pidCol = chTable.Columns.Single(c => c.Name == "PID");
        using var frame = new CalcDb.Isam.Edit.EditFrame(db.EditContext("CH", out _)!, childReader, db.Workspace, updatable: true);
        Assert.True(frame.Edit().Succeeded);
        Assert.True(frame.Assign(pidCol, new NativeVariant { Vt = 3, Int64 = 2 }).Succeeded);
        Assert.True(frame.Update().Succeeded);

        parentReader.Position(null);
        childReader.Position(null);

        Assert.True(cur.Read(3, out NativeVariant afterPid, out SqlFailure? r3Fail), r3Fail?.ToString());
        Assert.Equal(2L, afterPid.Int64);
        Assert.True(cur.Read(0, out NativeVariant afterPaid, out SqlFailure? r0Fail), r0Fail?.ToString());
        Assert.Equal(2L, afterPaid.Int64);
        Assert.True(cur.Read(1, out NativeVariant afterV, out SqlFailure? r1Fail), r1Fail?.ToString());
        Assert.Equal("p2", Bstrs.Chars(afterV.Pointer).ToString());
    }

    private sealed class DynamicTransactionDb(WritableSqlFixture inner) : ISqlDatabase
    {
        public CalcDb.Format.TableDefinition? Table(string name) => inner.Table(name);
        public bool IsQuery(string name) => inner.IsQuery(name);
        public ExpressionContext Context => inner.Context;
        public CalcDb.Isam.RowReader? OpenRows(CalcDb.Format.TableDefinition table, out string? failure)
        {
            ulong extent = CalcDb.Isam.Transactions.PageAllocator.ExtentOf(inner.Cache, inner.Image.PageCount, inner.Workspace.OverlayOf(inner.Cache));
            CalcDb.Isam.RowReader? reader = CalcDb.Isam.RowReader.Open(new CalcDb.Isam.PageSource(inner.Cache, inner.Workspace), CalcDb.Format.FormatDescriptor.Jet4Family, table, extent, out CalcDb.Isam.TraversalFailure? f);
            failure = f?.Predicate;
            return reader;
        }
        public CalcDb.Isam.IndexNavigator? OpenIndex(CalcDb.Format.TableDefinition table, CalcDb.Format.PhysicalIndex index, out string? failure) => inner.OpenIndex(table, index, out failure);
    }

    private static int[] ReadIds(SqlFixture db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? openFail);
        Assert.Null(openFail);
        Assert.NotNull(cur);
        var ids = new List<int>();
        while (!cur!.Eof)
        {
            Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? readFail), readFail?.ToString());
            ids.Add((int)v.Int64);
            cur.MoveNext();
        }
        return [.. ids];
    }
}
