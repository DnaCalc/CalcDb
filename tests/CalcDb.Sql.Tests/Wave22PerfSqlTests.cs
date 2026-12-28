using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Sql.Spill;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Regression tests for Round 3 Wave 22: 3-table streaming <c>Count(*)</c>, fused 2-table streaming <c>Count(*)</c>
/// under constrained <see cref="SqlExecutionBudget"/>, compact typed <c>Int32</c> <c>NOT IN</c> subquery caching, and
/// pre-encoded needle + short-window memoization in <c>InStr</c>.
/// </summary>
public sealed unsafe class Wave22PerfSqlTests
{
    private const int DbFailOnError = 128;

    private static WritableSqlFixture CreateEmptyAccdb()
    {
        NewDatabaseRequest request = NewDatabaseRequest.AccdbGeneral(new DateTime(2026, 12, 28, 12, 0, 0, DateTimeKind.Unspecified));
        byte[][] pages = NewDatabaseSynthesizer.SynthesizePages(request, FormatDescriptor.Jet4Family);
        byte[] image = new byte[pages.Length * FormatDescriptor.Jet4Family.PageSize];
        for (int i = 0; i < pages.Length; i++)
        {
            pages[i].CopyTo(image, i * FormatDescriptor.Jet4Family.PageSize);
        }
        return new WritableSqlFixture(image);
    }

    private static void Exec(WritableSqlFixture db, string sql)
    {
        ActionOutcome outcome = DdlParser.IsDdlLeadingKeyword(sql)
            ? DdlExecutor.Execute(sql, db, options: DbFailOnError, source: ActionErrorSource.Database)
            : ActionExecutor.Execute(sql, db, DbFailOnError);
        Assert.True(outcome.Succeeded, $"{sql} failed: {outcome.Failure}");
    }

    private static long ScalarLong(WritableSqlFixture db, string sql, SqlExecutionOptions? options = null)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.True(plan is not null, $"{sql}: bind failed: {bindFail}");
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, null, options, out SqlFailure? openFail);
        Assert.True(cur is not null, $"{sql}: open failed: {openFail}");
        Assert.False(cur!.Eof);
        Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? readFail), $"{sql}: read failed: {readFail}");
        try
        {
            return v.Vt switch
            {
                (ushort)VarType.I4 => (int)v.Int64,
                (ushort)VarType.I8 => v.Int64,
                (ushort)VarType.I2 => (short)v.Int64,
                _ => throw new InvalidOperationException($"Unexpected VT {v.Vt}"),
            };
        }
        finally
        {
            SelectValues.Clear(ref v);
        }
    }

    [Fact]
    public void Three_table_streaming_count_handles_duplicates_nulls_empty_leaves_and_small_budget()
    {
        using var db = CreateEmptyAccdb();
        Exec(db, "CREATE TABLE J1 (Id LONG, K LONG)");
        Exec(db, "CREATE TABLE J2 (Id LONG, K LONG)");
        Exec(db, "CREATE TABLE J3 (Id LONG)");
        Exec(db, "CREATE TABLE JEmpty (Id LONG)");

        // J1: K=1 (x3), K=2 (x2), K=NULL (x1)
        Exec(db, "INSERT INTO J1 (Id, K) VALUES (1, 1)");
        Exec(db, "INSERT INTO J1 (Id, K) VALUES (2, 1)");
        Exec(db, "INSERT INTO J1 (Id, K) VALUES (3, 1)");
        Exec(db, "INSERT INTO J1 (Id, K) VALUES (4, 2)");
        Exec(db, "INSERT INTO J1 (Id, K) VALUES (5, 2)");
        Exec(db, "INSERT INTO J1 (Id, K) VALUES (6, NULL)");

        // J2: (10, 1), (11, 1), (12, 2), (13, NULL), (NULL, 1)
        Exec(db, "INSERT INTO J2 (Id, K) VALUES (10, 1)");
        Exec(db, "INSERT INTO J2 (Id, K) VALUES (11, 1)");
        Exec(db, "INSERT INTO J2 (Id, K) VALUES (12, 2)");
        Exec(db, "INSERT INTO J2 (Id, K) VALUES (13, NULL)");
        Exec(db, "INSERT INTO J2 (Id, K) VALUES (NULL, 1)");

        // J3: 10 (x2), 11 (x1), 12 (x3), NULL (x1)
        Exec(db, "INSERT INTO J3 (Id) VALUES (10)");
        Exec(db, "INSERT INTO J3 (Id) VALUES (10)");
        Exec(db, "INSERT INTO J3 (Id) VALUES (11)");
        Exec(db, "INSERT INTO J3 (Id) VALUES (12)");
        Exec(db, "INSERT INTO J3 (Id) VALUES (12)");
        Exec(db, "INSERT INTO J3 (Id) VALUES (12)");
        Exec(db, "INSERT INTO J3 (Id) VALUES (NULL)");

        // Expected: (10,1) -> 3*2=6; (11,1) -> 3*1=3; (12,2) -> 2*3=6; total = 15.
        const string leftDeep = "SELECT Count(*) FROM (J1 INNER JOIN J2 ON J1.K = J2.K) INNER JOIN J3 ON J2.Id = J3.Id";
        const string rightDeep = "SELECT Count(*) FROM J3 INNER JOIN (J1 INNER JOIN J2 ON J1.K = J2.K) ON J3.Id = J2.Id";
        Assert.Equal(15L, ScalarLong(db, leftDeep));
        Assert.Equal(15L, ScalarLong(db, rightDeep));

        // Empty outer leaf returns 0 cleanly.
        Assert.Equal(0L, ScalarLong(db, "SELECT Count(*) FROM (J1 INNER JOIN J2 ON J1.K = J2.K) INNER JOIN JEmpty ON J2.Id = JEmpty.Id"));

        // Astra Wave 22 M2: small execution budget (4 KiB) succeeds on small tables without premature HashJoinMemoryLimit.
        // J1 JOIN J2 on K: K=1 (3 * 3 = 9, including J2=(NULL, 1)) + K=2 (2 * 1 = 2) = 11.
        var smallBudget = new SqlExecutionOptions { Budget = new SqlExecutionBudget(4096) };
        Assert.Equal(15L, ScalarLong(db, leftDeep, smallBudget));
        Assert.Equal(11L, ScalarLong(db, "SELECT Count(*) FROM J1 INNER JOIN J2 ON J1.K = J2.K", smallBudget));
    }

    [Fact]
    public void NotIn_typed_int32_cache_handles_matches_nulls_and_non_int32_left_operand()
    {
        using var db = CreateEmptyAccdb();
        Exec(db, "CREATE TABLE OuterT (Id LONG, D DOUBLE)");
        Exec(db, "CREATE TABLE InnerT (Id LONG)");
        Exec(db, "CREATE TABLE InnerWithNull (Id LONG)");

        for (int i = 1; i <= 10; i++)
        {
            Exec(db, $"INSERT INTO OuterT (Id, D) VALUES ({i}, {i}.0)");
        }
        Exec(db, "INSERT INTO InnerT (Id) VALUES (2)");
        Exec(db, "INSERT INTO InnerT (Id) VALUES (4)");
        Exec(db, "INSERT INTO InnerT (Id) VALUES (6)");

        Exec(db, "INSERT INTO InnerWithNull (Id) VALUES (2)");
        Exec(db, "INSERT INTO InnerWithNull (Id) VALUES (NULL)");

        // Pure I4 path (Int32Set fast path): 10 - 3 = 7 rows.
        Assert.Equal(7L, ScalarLong(db, "SELECT Count(*) FROM OuterT WHERE Id NOT IN (SELECT Id FROM InnerT)"));
        // Non-I4 left operand (DOUBLE) exercises lazy Values materialization from _int32Ordered: 7 rows.
        Assert.Equal(7L, ScalarLong(db, "SELECT Count(*) FROM OuterT WHERE D NOT IN (SELECT Id FROM InnerT)"));
        // NULL in NOT IN subquery yields 0 rows.
        Assert.Equal(0L, ScalarLong(db, "SELECT Count(*) FROM OuterT WHERE Id NOT IN (SELECT Id FROM InnerWithNull)"));
    }

    [Fact]
    public void Variable_width_InStr_preserves_sharp_s_and_ligature_semantics_with_memoization()
    {
        using var db = CreateEmptyAccdb();
        Exec(db, "CREATE TABLE S (Id LONG, T TEXT(255))");
        string repeatedSharpS = new string('a', 64) + new string('\u00DF', 64);
        Exec(db, $"INSERT INTO S (Id, T) VALUES (1, '{repeatedSharpS}')");
        Exec(db, $"INSERT INTO S (Id, T) VALUES (2, '{repeatedSharpS}z')");
        Exec(db, "INSERT INTO S (Id, T) VALUES (3, 'a\u00E6b')");

        Assert.Equal(0L, ScalarLong(db, "SELECT InStr(1, T, 'z', 1) FROM S WHERE Id = 1"));
        Assert.Equal(129L, ScalarLong(db, "SELECT InStr(1, T, 'z', 1) FROM S WHERE Id = 2"));
        Assert.Equal(0L, ScalarLong(db, "SELECT InStr(1, T, 'ae', 1) FROM S WHERE Id = 3"));
    }
}
