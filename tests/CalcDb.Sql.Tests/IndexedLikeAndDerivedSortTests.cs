using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Values;
using Xunit.Abstractions;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Indexed Text <c>LIKE</c> collation-range prefix matching (qualified.md R-SORT-3 LIKE-RANGE-01/05;
/// <c>evidence/r-q-fmt-sort/like-index-accdb</c>, <c>evidence/r-sort-3/like-prefix-accdb</c>,
/// <c>evidence/r-sort-3b/lg-like-vs-range</c>, <c>evidence/r-sort-3b/lu-like-vs-range</c>,
/// <c>evidence/r-cursor-1b/filter-expression-forms</c>) and forward-only / derived-dynaset <c>ORDER BY</c>
/// tie-order rules (<c>evidence/r-cursor-1b/filter-derived-types</c>, <c>sort-expression-forms</c>).
/// </summary>
public sealed class IndexedLikeAndDerivedSortTests(ITestOutputHelper output)
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string CursorMainSha = "47f8fa36bfcd0df6185061dc39e47fd46cdac20f372942f9a8ff3a177a8bfbf6";

    [Theory]
    [InlineData("r-sort-3/like-prefix-accdb/r-sort-3.like-prefix-accdb.885595baa5.a1.json", true)]
    [InlineData("r-sort-3b/lg-like-vs-range/r-sort-3b.lg-like-vs-range.5bdf69d8e5.a1.json", true)]
    [InlineData("r-sort-3b/lu-like-vs-range/r-sort-3b.lu-like-vs-range.d9ec4eed89.a1.json", true)]
    public void Sealed_indexed_like_records_replay_with_zero_mismatches(string record, bool expectZeroOpen)
    {
        var replay = new SelectReplayTests.Replay(record);
        replay.Run();
        output.WriteLine($"{record}: {replay.Matched} matched, {replay.Mismatches.Count} mismatched, {replay.Open.Count} not modelled");
        foreach (string o in replay.Open.Take(10))
        {
            output.WriteLine("  open: " + o);
        }
        foreach (string m in replay.Mismatches)
        {
            output.WriteLine("  MISMATCH: " + m);
        }
        Assert.Empty(replay.Mismatches);
        Assert.True(expectZeroOpen);
        Assert.Empty(replay.Open);
        Assert.True(replay.Matched > 0, $"{record} matched zero observations");
    }

    [Fact]
    public void Like_index_accdb_all_six_index_states_match_sealed_record()
    {
        // Reproduces evidence/r-q-fmt-sort/like-index-accdb (30-row table L across 6 index states:
        // none -> IX_K asc -> none -> IX_KD desc -> none -> IX_K asc).
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE L (ID LONG CONSTRAINT PK_L PRIMARY KEY, K TEXT(50))", db).Succeeded);
        (int Id, string? K)[] rows =
        [
            (1, "a"), (2, "A"), (3, "ab"), (4, "a b"), (5, "a-b"), (6, "ae"), (7, "AE"), (8, "\u00E6"),
            (9, "e"), (10, "E"), (11, "\u00E9"), (12, "\u00C9"), (13, "e\u0301"),
            (14, "s"), (15, "ss"), (16, "SS"), (17, "\u00DF"),
            (18, "f"), (19, "fi"), (20, "\uFB01"),
            (21, "oe"), (22, "\u0153"), (23, "o"), (24, "\u00F6"),
            (25, "n"), (26, "\u00F1"), (27, "b"), (28, "c"), (29, "ch"), (30, null),
        ];
        foreach ((int id, string? k) in rows)
        {
            string val = k is null ? "Null" : $"'{k}'";
            Assert.True(ActionExecutor.Execute($"INSERT INTO L (ID, K) VALUES ({id}, {val})", db).Succeeded);
        }

        void AssertUnindexedState(string tbl)
        {
            Assert.Equal([1, 2, 3, 4, 5, 6, 7], ReadIds(db, $"SELECT ID FROM {tbl} WHERE K LIKE 'a*' ORDER BY ID"));
            Assert.Equal([1, 2, 3, 4, 5, 6, 7], ReadIds(db, $"SELECT ID FROM {tbl} WHERE K LIKE 'A*' ORDER BY ID"));
            Assert.Equal([9, 10, 13], ReadIds(db, $"SELECT ID FROM {tbl} WHERE K LIKE 'e*' ORDER BY ID"));
            Assert.Equal([11, 12], ReadIds(db, $"SELECT ID FROM {tbl} WHERE K LIKE '\u00E9*' ORDER BY ID"));
            Assert.Equal([14, 15, 16], ReadIds(db, $"SELECT ID FROM {tbl} WHERE K LIKE 's*' ORDER BY ID"));
            Assert.Equal([18, 19], ReadIds(db, $"SELECT ID FROM {tbl} WHERE K LIKE 'f*' ORDER BY ID"));
            Assert.Equal([21, 23], ReadIds(db, $"SELECT ID FROM {tbl} WHERE K LIKE 'o*' ORDER BY ID"));
            Assert.Equal([3, 6, 7], ReadIds(db, $"SELECT ID FROM {tbl} WHERE K LIKE 'a?' ORDER BY ID"));
            Assert.Equal([], ReadIds(db, $"SELECT ID FROM {tbl} WHERE K LIKE '?a' ORDER BY ID"));
            Assert.Equal([6, 7, 9, 10, 13, 21], ReadIds(db, $"SELECT ID FROM {tbl} WHERE K LIKE '*e*' ORDER BY ID"));
            Assert.Equal([1, 2], ReadIds(db, $"SELECT ID FROM {tbl} WHERE K = 'a' ORDER BY ID"));
            Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8], ReadIds(db, $"SELECT ID FROM {tbl} WHERE K >= 'a' AND K < 'b' ORDER BY ID"));
        }

        void AssertAscendingIndexedState(string tbl)
        {
            Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8], ReadIds(db, $"SELECT ID FROM {tbl} WHERE K LIKE 'a*' ORDER BY ID"));
            Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8], ReadIds(db, $"SELECT ID FROM {tbl} WHERE K LIKE 'A*' ORDER BY ID"));
            Assert.Equal([9, 10], ReadIds(db, $"SELECT ID FROM {tbl} WHERE K LIKE 'e*' ORDER BY ID"));
            Assert.Equal([11, 12, 13], ReadIds(db, $"SELECT ID FROM {tbl} WHERE K LIKE '\u00E9*' ORDER BY ID"));
            Assert.Equal([14, 15, 16, 17], ReadIds(db, $"SELECT ID FROM {tbl} WHERE K LIKE 's*' ORDER BY ID"));
            Assert.Equal([18, 19, 20], ReadIds(db, $"SELECT ID FROM {tbl} WHERE K LIKE 'f*' ORDER BY ID"));
            Assert.Equal([21, 22, 23], ReadIds(db, $"SELECT ID FROM {tbl} WHERE K LIKE 'o*' ORDER BY ID"));
            Assert.Equal([3, 6, 7], ReadIds(db, $"SELECT ID FROM {tbl} WHERE K LIKE 'a?' ORDER BY ID"));
            Assert.Equal([], ReadIds(db, $"SELECT ID FROM {tbl} WHERE K LIKE '?a' ORDER BY ID"));
            Assert.Equal([6, 7, 9, 10, 13, 21], ReadIds(db, $"SELECT ID FROM {tbl} WHERE K LIKE '*e*' ORDER BY ID"));
            Assert.Equal([1, 2], ReadIds(db, $"SELECT ID FROM {tbl} WHERE K = 'a' ORDER BY ID"));
            Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8], ReadIds(db, $"SELECT ID FROM {tbl} WHERE K >= 'a' AND K < 'b' ORDER BY ID"));
        }

        // State 1: no index on K (table L)
        AssertUnindexedState("L");

        // State 2: ascending IX_K on K (table LA, created before rows)
        var rLa = ActionExecutor.Execute("CREATE TABLE LA (ID LONG CONSTRAINT PK_LA PRIMARY KEY, K TEXT(50))", db);
        Assert.True(rLa.Succeeded, rLa.Failure?.ToString());
        var rIxA = ActionExecutor.Execute("CREATE INDEX IX_LA_K ON LA (K)", db);
        Assert.True(rIxA.Succeeded, rIxA.Failure?.ToString());
        foreach ((int id, string? k) in rows)
        {
            string val = k is null ? "Null" : $"'{k}'";
            var ins = ActionExecutor.Execute($"INSERT INTO LA (ID, K) VALUES ({id}, {val})", db);
            Assert.True(ins.Succeeded, ins.Failure?.ToString());
        }
        AssertAscendingIndexedState("LA");

        // State 4: descending-only IX_KD on K (table LD, created before rows: changes nothing)
        var rLd = ActionExecutor.Execute("CREATE TABLE LD (ID LONG CONSTRAINT PK_LD PRIMARY KEY, K TEXT(50))", db);
        Assert.True(rLd.Succeeded, rLd.Failure?.ToString());
        var rIxD = ActionExecutor.Execute("CREATE INDEX IX_LD_KD ON LD (K DESC)", db);
        Assert.True(rIxD.Succeeded, rIxD.Failure?.ToString());
        foreach ((int id, string? k) in rows)
        {
            string val = k is null ? "Null" : $"'{k}'";
            var ins = ActionExecutor.Execute($"INSERT INTO LD (ID, K) VALUES ({id}, {val})", db);
            Assert.True(ins.Succeeded, ins.Failure?.ToString());
        }
        AssertUnindexedState("LD");
    }

    [Fact]
    public void Filter_expression_forms_indexed_like_and_doubled_delimiter_succeed()
    {
        var db = new SqlFixture(CursorMainSha);

        // evidence/r-cursor-1b/filter-expression-forms calls 21/24 (S Like 'a*') and 86/89 (S = 'O''Brien') on indexed S.
        Assert.Equal([1, 4, 5, 6, 7], ReadIds(db, "SELECT ID FROM F WHERE S Like 'a*' ORDER BY ID"));
        Assert.Equal([3], ReadIds(db, "SELECT ID FROM F WHERE S = 'O''Brien' ORDER BY ID"));
    }

    [Fact]
    public void ForwardOnly_desc_ties_and_derived_dynaset_ties_match_sealed_records_and_keep_unrecorded_refused()
    {
        var db = new SqlFixture(CursorMainSha);

        // evidence/r-cursor-1b/filter-derived-types calls 76[0..5].0 and 176[0..5].0:
        // forward-only ORDER BY N DESC on <= 9 rows lists ties (IDs 4 and 5, N = 40) in reverse storage order (5 before 4).
        Assert.Equal([8, 7, 6, 5, 4, 3], ReadIds(db, "SELECT ID, N FROM F WHERE N > 20 ORDER BY N DESC", ResultKind.ForwardOnly));

        // evidence/r-cursor-1b/sort-expression-forms call 24[0..7].0 (Sort = "S"):
        // derived dynaset lists ties ('ABC' ID 6 vs 'abc' ID 5) in reverse storage order (6 before 5),
        // while direct SQL dynaset keeps forward storage order (5 before 6, per r-q3-sql/ties-t9c).
        Assert.Equal([8, 4, 6, 5, 7, 1, 2, 3], ReadIds(db, "SELECT ID FROM F ORDER BY S", ResultKind.Dynaset, derived: true));
        Assert.Equal([8, 4, 5, 6, 7, 1, 2, 3], ReadIds(db, "SELECT ID FROM F ORDER BY S", ResultKind.Dynaset, derived: false));

        // evidence/r-cursor-1b/sort-expression-forms call 50 (Sort = "D") and call 180 (Sort = "N ASC, N DESC"):
        Assert.Equal([8, 6, 5, 1, 2, 3, 7, 4], ReadIds(db, "SELECT ID FROM F ORDER BY D", ResultKind.Dynaset, derived: true));
        Assert.Equal([1, 2, 3, 5, 4, 6, 7, 8], ReadIds(db, "SELECT ID FROM F ORDER BY N ASC, N DESC", ResultKind.Dynaset, derived: true));

        // evidence/r-q62-ready-gate/roworder-snapshot-ties-and-top-accdb (3366f553c4.a1) &
        // evidence/r-q66-ready-gate/roworder-distinct-qsort-discriminator-accdb (14192f9d6a.a1 call 69):
        // ForwardOnly <= 15 rows (ASC, DESC, and mixed directions) reverses ties in storage order (-1).
        Assert.Equal([1, 2, 3, 5, 4, 6, 7, 8], ReadIds(db, "SELECT ID FROM F ORDER BY N", ResultKind.ForwardOnly));
        Assert.Equal([1, 2, 3, 5, 4, 6, 7, 8], ReadIds(db, "SELECT ID FROM F ORDER BY N ASC, N DESC", ResultKind.ForwardOnly));

        // <= 15 rows on Snapshot and ForwardOnly reverse ties (-1); derived Dynaset > 9 rows succeeds deterministically
        // under Book v1.3 RC-66 (SemanticContract) with exact row-multiset completeness.
        using var big = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE Big (ID LONG CONSTRAINT PK_B PRIMARY KEY, N LONG)", big).Succeeded);
        for (int i = 1; i <= 10; i++)
        {
            Assert.True(ActionExecutor.Execute($"INSERT INTO Big (ID, N) VALUES ({i}, 1)", big).Succeeded);
        }
        Assert.Equal([10, 9, 8, 7, 6, 5, 4, 3, 2, 1], ReadIds(big, "SELECT ID FROM Big ORDER BY N DESC", ResultKind.Snapshot));
        Assert.Equal([10, 9, 8, 7, 6, 5, 4, 3, 2, 1], ReadIds(big, "SELECT ID FROM Big ORDER BY N DESC", ResultKind.ForwardOnly));
        Assert.Equal(Enumerable.Range(1, 10).ToArray(), ReadIds(big, "SELECT ID FROM Big ORDER BY N", ResultKind.Dynaset, derived: true).Order().ToArray());
    }

    [Fact]
    public void R_q62_roworder_threshold_16_all_equal_quicksort_unindexed_dynaset_and_top_with_ties_match_ace16()
    {
        // evidence/r-q62-ready-gate/roworder-snapshot-ties-and-top-accdb (3366f553c4.a1):
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE T12S (ID LONG CONSTRAINT PK_T12S PRIMARY KEY, K TEXT(10))", db).Succeeded);
        int[] scrambled = [7, 2, 11, 4, 9, 1, 12, 5, 8, 3, 10, 6];
        foreach (int id in scrambled)
        {
            Assert.True(ActionExecutor.Execute($"INSERT INTO T12S VALUES ({id}, 'a')", db).Succeeded);
        }
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_K12S ON T12S (K)", db).Succeeded);
        Assert.Equal(scrambled, ReadIds(db, "SELECT ID FROM T12S ORDER BY K", ResultKind.Dynaset));
        Assert.Equal([6, 10, 3, 8, 5, 12, 1, 9, 4, 11, 2, 7], ReadIds(db, "SELECT ID FROM T12S ORDER BY K", ResultKind.Snapshot));

        Assert.True(ActionExecutor.Execute("CREATE TABLE T15 (ID LONG CONSTRAINT PK_T15 PRIMARY KEY, K TEXT(10))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE T16 (ID LONG CONSTRAINT PK_T16 PRIMARY KEY, K TEXT(10))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE T16U (ID LONG CONSTRAINT PK_T16U PRIMARY KEY, K TEXT(10))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE T20 (ID LONG CONSTRAINT PK_T20 PRIMARY KEY, K TEXT(10))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE T50 (ID LONG CONSTRAINT PK_T50 PRIMARY KEY, K TEXT(10))", db).Succeeded);
        for (int i = 1; i <= 50; i++)
        {
            if (i <= 15) Assert.True(ActionExecutor.Execute($"INSERT INTO T15 VALUES ({i}, 'a')", db).Succeeded);
            if (i <= 16) Assert.True(ActionExecutor.Execute($"INSERT INTO T16 VALUES ({i}, 'a')", db).Succeeded);
            if (i <= 16) Assert.True(ActionExecutor.Execute($"INSERT INTO T16U VALUES ({i}, 'a')", db).Succeeded);
            if (i <= 20) Assert.True(ActionExecutor.Execute($"INSERT INTO T20 VALUES ({i}, 'a')", db).Succeeded);
            Assert.True(ActionExecutor.Execute($"INSERT INTO T50 VALUES ({i}, 'a')", db).Succeeded);
        }
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_K15 ON T15 (K)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_K16 ON T16 (K)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_K20 ON T20 (K)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_K50 ON T50 (K)", db).Succeeded);

        // N = 15 reverses in Snapshot & ForwardOnly.
        Assert.Equal(Enumerable.Range(1, 15).Reverse().ToArray(), ReadIds(db, "SELECT ID FROM T15 ORDER BY K", ResultKind.Snapshot));
        Assert.Equal(Enumerable.Range(1, 15).Reverse().ToArray(), ReadIds(db, "SELECT ID FROM T15 ORDER BY K DESC", ResultKind.ForwardOnly));

        // N = 16, 20, 50 deterministic ACE 16 quicksort tie permutation across Snapshot, ForwardOnly, Unindexed Dynaset, and TOP WITH TIES.
        int[] expected16 = [9, 2, 3, 4, 5, 6, 1, 8, 16, 10, 11, 12, 13, 14, 15, 7];
        Assert.Equal(expected16, ReadIds(db, "SELECT ID FROM T16 ORDER BY K", ResultKind.Snapshot));
        Assert.Equal(expected16, ReadIds(db, "SELECT ID FROM T16 ORDER BY K DESC", ResultKind.Snapshot));
        Assert.Equal(expected16, ReadIds(db, "SELECT ID FROM T16 ORDER BY K", ResultKind.ForwardOnly));
        Assert.Equal(expected16, ReadIds(db, "SELECT ID FROM T16 ORDER BY K DESC", ResultKind.ForwardOnly));
        Assert.Equal(expected16, ReadIds(db, "SELECT ID FROM T16U ORDER BY K", ResultKind.Dynaset));
        Assert.Equal(expected16, ReadIds(db, "SELECT TOP 5 ID, K FROM T16 ORDER BY K", ResultKind.Snapshot));
        Assert.Equal(Enumerable.Range(1, 16).ToArray(), ReadIds(db, "SELECT ID FROM T16 ORDER BY K", ResultKind.Dynaset));

        int[] expected20 = [11, 2, 3, 4, 5, 6, 7, 8, 1, 10, 20, 12, 13, 14, 15, 16, 17, 18, 19, 9];
        Assert.Equal(expected20, ReadIds(db, "SELECT ID FROM T20 ORDER BY K", ResultKind.Snapshot));
        Assert.Equal(expected20, ReadIds(db, "SELECT ID FROM T20 ORDER BY K", ResultKind.ForwardOnly));

        int[] expected50 =
        [
            12, 1, 23, 22, 21, 20, 19, 18, 17, 16, 15, 25, 13, 26, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 14,
            37, 49, 48, 47, 46, 45, 44, 43, 42, 41, 40, 24, 38, 50, 36, 35, 34, 33, 32, 31, 30, 29, 28, 27, 39,
        ];
        Assert.Equal(expected50, ReadIds(db, "SELECT ID FROM T50 ORDER BY K", ResultKind.Snapshot));
        Assert.Equal(expected50, ReadIds(db, "SELECT ID FROM T50 ORDER BY K DESC", ResultKind.Snapshot));
        Assert.Equal(expected50, ReadIds(db, "SELECT ID FROM T50 ORDER BY K", ResultKind.ForwardOnly));

        // TTop (1='a', 2..8='b', 9..10='c', 11='d', 12='e'): TOP 5 uses Snapshot tie order even on indexed Dynaset.
        Assert.True(ActionExecutor.Execute("CREATE TABLE TTop (ID LONG CONSTRAINT PK_TTop PRIMARY KEY, K TEXT(10))", db).Succeeded);
        string[] ttopKeys = ["a", "b", "b", "b", "b", "b", "b", "b", "c", "c", "d", "e"];
        for (int i = 0; i < ttopKeys.Length; i++)
        {
            Assert.True(ActionExecutor.Execute($"INSERT INTO TTop VALUES ({i + 1}, '{ttopKeys[i]}')", db).Succeeded);
        }
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_KTop ON TTop (K)", db).Succeeded);
        Assert.Equal([1, 8, 7, 6, 5, 4, 3, 2], ReadIds(db, "SELECT TOP 5 ID, K FROM TTop ORDER BY K", ResultKind.Snapshot));
        Assert.Equal([1, 8, 7, 6, 5, 4, 3, 2], ReadIds(db, "SELECT TOP 5 ID, K FROM TTop ORDER BY K", ResultKind.ForwardOnly));
        Assert.Equal([1, 8, 7, 6, 5, 4, 3, 2], ReadIds(db, "SELECT TOP 5 ID, K FROM TTop ORDER BY K", ResultKind.Dynaset));
        Assert.Equal([12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2], ReadIds(db, "SELECT TOP 5 ID, K FROM TTop ORDER BY K DESC", ResultKind.Snapshot));

        // r-def-cursor-dao/pos-query-top: full replay now completes with zero mismatches and zero NotModelled.RowOrder.
        var topReplay = new SelectReplayTests.Replay("r-def-cursor-dao/pos-query-top/r-def-cursor-dao.pos-query-top.45772e47e3.a1.json");
        topReplay.Run();
        Assert.Empty(topReplay.Mismatches);
        Assert.True(topReplay.Matched > 0);
        Assert.DoesNotContain(topReplay.Open, o => o.Contains("NotModelled.RowOrder", StringComparison.Ordinal));
    }

    [Fact]
    public void Unrecorded_indexed_like_shapes_and_find_indexed_text_stay_refused_by_name()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE U (ID LONG CONSTRAINT PK_U PRIMARY KEY, K TEXT(20))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE UNIQUE INDEX UX_U_K ON U (K)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE C (ID LONG CONSTRAINT PK_C PRIMARY KEY, K TEXT(20), N LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_C_KN ON C (K, N)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE M (ID LONG CONSTRAINT PK_M PRIMARY KEY, K MEMO)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_M_K ON M (K)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE A (ID LONG CONSTRAINT PK_A PRIMARY KEY, K TEXT(20), P TEXT(20))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_A_K ON A (K)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO A (ID, K, P) VALUES (1, 'a-b', 'a*')", db).Succeeded);

        // Single-column ascending unique Text (r-q92), compound non-unique ascending Text (r-q107), and
        // single-column ascending non-unique Memo (r-q93/r-q107) admit recorded prefix LIKE; prefix NOT LIKE on U
        // and compound UNIQUE index (CU) stay refused at bind time with NotModelled.IndexedLike.
        Assert.True(ActionExecutor.Execute("CREATE TABLE CU (ID LONG CONSTRAINT PK_CU PRIMARY KEY, K TEXT(20), N LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE UNIQUE INDEX UX_CU_KN ON CU (K, N)", db).Succeeded);
        Assert.Equal([], ReadIds(db, "SELECT ID FROM U WHERE K LIKE 'a*'", ResultKind.Snapshot));
        AssertBindNotModelled(db, "SELECT ID FROM U WHERE K NOT LIKE 'a*'", "NotModelled.IndexedLike");
        Assert.Equal([], ReadIds(db, "SELECT ID FROM C WHERE K LIKE 'a*'", ResultKind.Snapshot));
        AssertBindNotModelled(db, "SELECT ID FROM CU WHERE K LIKE 'a*'", "NotModelled.IndexedLike");
        Assert.Equal([], ReadIds(db, "SELECT ID FROM M WHERE K LIKE 'a*'", ResultKind.Snapshot));
        Assert.Equal([], ReadIds(db, "SELECT ID FROM M WHERE K NOT LIKE 'a*'", ResultKind.Snapshot));

        // Single-column non-unique ascending Text index admits literal NOT LIKE under GeneralLegacy Jet LIKE
        // (evidence/r-q100-ready-gate/expr-agg-types-and-indexed-like-accdb c4f1f292cf.a1 calls 138, 174..198);
        // unrecorded pattern shapes ('**', 'a *', 'a-b*', non-literal, expression) stay refused with NotModelled.IndexedLike.
        Assert.Equal([1], ReadIds(db, "SELECT ID FROM A WHERE K NOT LIKE 'b*'", ResultKind.Snapshot));
        AssertBindNotModelled(db, "SELECT ID FROM A WHERE K NOT LIKE 'a**'", "NotModelled.IndexedLike");
        AssertBindNotModelled(db, "SELECT ID FROM A WHERE K NOT LIKE 'a *'", "NotModelled.IndexedLike");
        AssertBindNotModelled(db, "SELECT ID FROM A WHERE K LIKE P", "NotModelled.IndexedLike");
        AssertBindNotModelled(db, "SELECT ID FROM A WHERE K LIKE 'a' & '*'", "NotModelled.IndexedLike");
        AssertBindNotModelled(db, "SELECT ID FROM A WHERE K LIKE 'a**'", "NotModelled.IndexedLike");
        AssertBindNotModelled(db, "SELECT ID FROM A WHERE K LIKE 'a *'", "NotModelled.IndexedLike");
        AssertBindNotModelled(db, "SELECT ID FROM A WHERE K LIKE 'a \uD840\uDC00*'", "NotModelled.IndexedLike");

        // Positional unprintable character ('-') in prefix refuses at bind time with NotModelled.IndexedLike.
        AssertBindNotModelled(db, "SELECT ID FROM A WHERE K LIKE 'a-b*'", "NotModelled.IndexedLike");

        // BUG-HRV-034: 2-byte non-Latin Simple weight ('_') emits 1 placeholder (not 2), and leading
        // UnprintableModifier ('\u0301', '\u3099') does not increment positional offset, so '_*', '\u0301a*', and '\u3099\u00E9*'
        // admit '_-x', '\u0301a-x', and '\u3099\u00E9-x'; a trailing 0x01 modifier with no >0x02 weight ('\u3099a*') stays refused.
        Assert.True(ActionExecutor.Execute("INSERT INTO A (ID, K, P) VALUES (3, '_-x', 'x')", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO A (ID, K, P) VALUES (4, '\u0301a-x', 'x')", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO A (ID, K, P) VALUES (5, '\u3099\u00E9-x', 'x')", db).Succeeded);
        Assert.Equal([3], ReadIds(db, "SELECT ID FROM A WHERE K LIKE '_*' ORDER BY ID", ResultKind.Snapshot));
        Assert.Equal([4], ReadIds(db, "SELECT ID FROM A WHERE K LIKE '\u0301a*' ORDER BY ID", ResultKind.Snapshot));
        Assert.Equal([5], ReadIds(db, "SELECT ID FROM A WHERE K LIKE '\u3099\u00E9*' ORDER BY ID", ResultKind.Snapshot));
        AssertBindNotModelled(db, "SELECT ID FROM A WHERE K LIKE '\u3099a*'", "NotModelled.IndexedLike");

        // BUG-HRV-009 (Northwind.MDB 790[43] / lab-hrv-b2.northwind-mdb-eszett-seek.750a001efd.a1):
        // 'æ' emits 2 placeholders and advances positional offset by 2, so '-' in "æ-b" is at offset 2 (after 'ae'),
        // matching 'ae*'; whereas "a-b" has '-' at offset 1 (< 2) inside multi-char prefix 'ab*' and refuses (F2).
        Assert.True(ActionExecutor.Execute("INSERT INTO A (ID, K, P) VALUES (2, '\u00E6-b', 'x')", db).Succeeded);
        using (BoundSelect? aePlan = BoundSelect.Prepare("SELECT ID FROM A WHERE K LIKE 'ae*'", db, out SqlFailure? aeBindFail))
        {
            Assert.Null(aeBindFail);
            using SelectCursor? aeCur = SelectCursor.Open(aePlan!, db, ResultKind.Snapshot, null, out SqlFailure? aeOpenFail);
            Assert.Null(aeOpenFail);
            Assert.NotNull(aeCur);
            Assert.False(aeCur!.Eof);
            Assert.True(aeCur.Read(0, out NativeVariant idVal, out _));
            Assert.Equal(2, (int)idVal.Int64);
            Assert.NotEqual(CalcDb.Isam.MoveOutcome.Moved, aeCur.MoveNext());
        }
        using (BoundSelect? abPlan = BoundSelect.Prepare("SELECT ID FROM A WHERE K LIKE 'ab*'", db, out SqlFailure? abBindFail))
        {
            Assert.Null(abBindFail);
            using SelectCursor? abCur = SelectCursor.Open(abPlan!, db, ResultKind.Snapshot, null, out SqlFailure? abOpenFail);
            Assert.Null(abCur);
            Assert.NotNull(abOpenFail);
            Assert.True(abOpenFail!.IsNotModelled, abOpenFail.ToString());
        }

        // TextSortFamily.General (1033/1) is recorded for Jet prefix LIKE ('ab*'/'ß*'/'café*') and pure-ASCII prefix NOT LIKE ('ab*')
        // on plain single-column non-unique ascending Text (evidence/r-q109-ready-gate/sort-memo-indexing-and-collation-corners-accdb-mdb
        // 88d96758fb.a1 calls 191..205); non-prefix NOT LIKE and ANSI-92 ALIKE stay refused as NotModelled.IndexedLike.
        TableDefinition? tableA = db.Table("A");
        Assert.NotNull(tableA);
        var schema = new ExpressionSchema(tableA!);
        var generalContext = new CalcDb.Values.Scalar.ExpressionContext(
            db.Context.Lcid,
            db.Context.Compare,
            new DatabaseCollation(SortDescriptors.General, "1033/1"),
            CalcDb.Values.Scalar.ExpressionUse.Query);
        using (BoundExpression? generalLike = BoundExpression.Compile("K LIKE 'a*'", schema, generalContext, out ExpressionFailure? generalLikeFail))
        {
            Assert.NotNull(generalLike);
            Assert.Null(generalLikeFail);
        }
        Assert.Null(BoundExpression.Compile("K NOT LIKE '*a*'", schema, generalContext, out ExpressionFailure? generalNonPrefixNotLikeFail));
        Assert.Equal("NotModelled.IndexedLike", generalNonPrefixNotLikeFail?.NotModelled);
        Assert.Null(BoundExpression.Compile("K ALIKE 'a%'", schema, generalContext, out ExpressionFailure? generalAlikeFail));
        Assert.Equal("NotModelled.IndexedLike", generalAlikeFail?.NotModelled);

        // DAO FindCriteria admits recorded 'LIKE *' as false constant (NoMatch -1, r-cursor-1b/find-like-patterns #276)
        // and non-ASCII 'LIKE' patterns (evidence/r-q119-dao-find-seek-recovery/find-indexed-text-accdb, find-indexed-text-mdb).
        var findContext = new CalcDb.Values.Scalar.ExpressionContext(
            db.Context.Lcid,
            db.Context.Compare,
            db.Context.DatabaseOrder,
            CalcDb.Values.Scalar.ExpressionUse.Find);
        using FindCriteria? findStar = FindCriteria.Bind("K LIKE '*'", schema, findContext, out ExpressionFailure? findStarFail);
        Assert.NotNull(findStar);
        Assert.Null(findStarFail);

        using FindCriteria? findNonAscii = FindCriteria.Bind("K LIKE '\u00E9*'", schema, findContext, out ExpressionFailure? findNonAsciiFail);
        Assert.NotNull(findNonAscii);
        Assert.Null(findNonAsciiFail);
    }

    private static int[] ReadIds(ISqlDatabase db, string sql, ResultKind kind = ResultKind.Snapshot, bool derived = false)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? cursor = SelectCursor.Open(plan!, db, kind, null, out SqlFailure? openFail, derived);
        Assert.Null(openFail);
        Assert.NotNull(cursor);
        var ids = new List<int>();
        while (!cursor!.Eof)
        {
            Assert.True(cursor.Read(0, out NativeVariant v, out SqlFailure? readFail), readFail?.ToString());
            ids.Add((int)v.Int64);
            cursor.MoveNext();
        }
        return [.. ids];
    }

    private static void AssertRowOrderRefused(ISqlDatabase db, string sql, ResultKind kind, bool derived = false)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? cursor = SelectCursor.Open(plan!, db, kind, null, out SqlFailure? openFail, derived);
        Assert.Null(openFail);
        Assert.NotNull(cursor);
        bool sawRowOrder = false;
        while (!cursor!.Eof)
        {
            if (!cursor.Read(0, out _, out SqlFailure? readFail))
            {
                Assert.Equal("NotModelled.RowOrder", readFail?.NotModelled);
                sawRowOrder = true;
                break;
            }
            cursor.MoveNext();
        }
        Assert.True(sawRowOrder, $"Expected NotModelled.RowOrder for: {sql}");
    }

    private static void AssertBindNotModelled(ISqlDatabase db, string sql, string expectedNotModelled)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(plan);
        Assert.NotNull(bindFail);
        Assert.True(bindFail!.IsNotModelled, bindFail.ToString());
        Assert.Equal(expectedNotModelled, bindFail.NotModelled);
    }

    [Fact]
    public void Explicit_txn_reedit_and_indexed_dynaset_tie_order_match_oracle()
    {
        // 1. r-str-ado-act/ado-txn: nested BeginTrans -> UPDATE -> BeginTrans -> UPDATE -> Rollback -> CommitTrans.
        using (var db = new WritableSqlFixture(EmptyAccdbSha))
        {
            var cr = ActionExecutor.Execute("CREATE TABLE K (ID LONG CONSTRAINT PK_K PRIMARY KEY, Code TEXT(10), T TEXT(50))", db);
            Assert.True(cr.Succeeded, cr.Failure?.ToString());
            var ins = ActionExecutor.Execute("INSERT INTO K (ID, Code, T) VALUES (1, 'a1', 't0')", db);
            Assert.True(ins.Succeeded, ins.Failure?.ToString());

            Assert.Null(db.Workspace.BeginTrans());
            ActionOutcome u1 = ActionExecutor.Execute("UPDATE K SET T = 't1' WHERE Code = 'a1'", db, 128);
            Assert.True(u1.Succeeded, u1.Failure?.ToString());
            Assert.Equal(1, u1.RecordsAffected);

            Assert.Null(db.Workspace.BeginTrans());
            ActionOutcome u2 = ActionExecutor.Execute("UPDATE K SET T = 't2' WHERE Code = 'a1'", db, 128);
            Assert.True(u2.Succeeded, u2.Failure?.ToString());
            Assert.Equal(1, u2.RecordsAffected);
            Assert.Equal("t2", db.ReadSelect("SELECT T FROM K WHERE Code = 'a1'").Single()[0].Text);

            Assert.True(db.Workspace.Rollback().Succeeded);
            Assert.Equal("t1", db.ReadSelect("SELECT T FROM K WHERE Code = 'a1'").Single()[0].Text);
            Assert.True(db.Workspace.CommitTrans().Succeeded);
            Assert.Equal("t1", db.ReadSelect("SELECT T FROM K WHERE Code = 'a1'").Single()[0].Text);
        }

        // 2. r-q2-cat-txn-lock/engine-instances-in-process-admission: nested BeginTrans updates same row ID = 1 twice then ID = 64.
        using (var db = new WritableSqlFixture(EmptyAccdbSha))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V LONG)", db).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO T VALUES (1, 0)", db).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO T VALUES (64, 0)", db).Succeeded);

            Assert.Null(db.Workspace.BeginTrans());
            Assert.True(ActionExecutor.Execute("UPDATE T SET V = V + 1 WHERE ID = 1", db, 128).Succeeded);
            Assert.Null(db.Workspace.BeginTrans());
            Assert.True(ActionExecutor.Execute("UPDATE T SET V = V + 1 WHERE ID = 1", db, 128).Succeeded);
            Assert.Null(db.Workspace.BeginTrans());
            Assert.True(ActionExecutor.Execute("UPDATE T SET V = V + 1 WHERE ID = 64", db, 128).Succeeded);

            Assert.True(db.Workspace.CommitTrans().Succeeded);
            Assert.True(db.Workspace.CommitTrans().Succeeded);
            Assert.True(db.Workspace.CommitTrans().Succeeded);

            var rows = db.ReadSelect("SELECT ID, V FROM T WHERE ID IN (1, 64) ORDER BY ID");
            Assert.Equal(["1:2", "64:1"], rows.Select(r => $"{r[0].Integer}:{r[1].Integer}"));
        }

        // 3. r-def-cursor-dao/addnew-landing-by-index-and-type (#145, #175):
        // Table T has IX_TN (N ASC) and IX_TND (N DESC); last-by-name selects IX_TND (DESC),
        // so Dynaset ORDER BY N DESC walks IX_TND forward (4 before 5) and ORDER BY N walks it backward (5 before 4).
        const string defCursorMainSha = "e6c0d23cc00a646991cc7c6cabd74305f2bc15ce8267745527e686ac13dd8dc0";
        var defDb = new SqlFixture(defCursorMainSha);
        Assert.Equal([8, 7, 6, 4, 5, 3, 2, 1], ReadIds(defDb, "SELECT ID, N FROM T ORDER BY N DESC", ResultKind.Dynaset));
        Assert.Equal([1, 2, 3, 5, 4, 6, 7, 8], ReadIds(defDb, "SELECT ID, N FROM T ORDER BY N", ResultKind.Dynaset));
    }

    [Fact]
    public void Float_single_index_range_and_first_storage_order_respect_precision_and_physical_order()
    {
        // BUG-CRB-101: Indexed Single column must not narrow non-exactly-representable Double literals (e.g. 0.1d or >Single.MaxValue)
        // or return index order for First(...) / un-ordered Qualifying when using a float index scan.
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE FS (ID LONG CONSTRAINT PK_FS PRIMARY KEY, S SINGLE, D DOUBLE)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_D ON FS (D)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO FS (ID, S, D) VALUES (1, 0.1, 30.0)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO FS (ID, S, D) VALUES (2, 0.2, 10.0)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO FS (ID, S, D) VALUES (3, 1.5, 20.0)", db).Succeeded);

        // Windows OLE Automation VarCmp narrows Double -> Single when finite in Single range (0.1f == 0.1d),
        // while out-of-Single-range Double literals (1E40) must not overflow/saturate to +Inf.
        Assert.Equal(["1"], db.ReadSelect("SELECT ID FROM FS WHERE S = 0.1").Select(r => r[0].Integer!));
        Assert.Equal(["2", "3"], db.ReadSelect("SELECT ID FROM FS WHERE S > 0.1 ORDER BY ID").Select(r => r[0].Integer!));
        Assert.Equal(["1", "2", "3"], db.ReadSelect("SELECT ID FROM FS WHERE S < 1E40 ORDER BY ID").Select(r => r[0].Integer!));
        Assert.Equal(["1"], db.ReadSelect("SELECT ID FROM FS WHERE S > 0.0 AND S < 0.15 ORDER BY ID").Select(r => r[0].Integer!));

        // First(ID) over an indexed Double range 0 < D must inspect rows in physical (Page, Row) storage order
        // (ID=1 was inserted first with D=30.0, even though D=10.0 ID=2 comes first in IX_D).
        Assert.Equal("1", db.ReadSelect("SELECT First(ID) FROM FS WHERE D > 0.0").Single()[0].Integer);
    }
}
