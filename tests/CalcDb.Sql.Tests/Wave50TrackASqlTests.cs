using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;
using Xunit;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 50 Track A SQL verification for r-q68-ready-gate records:
/// ACE 16 Snapshot/ForwardOnly all-equal N >= 16 quicksort vs N <= 15 insertion-sort reversal,
/// honest NotModelled.RowOrder boundaries for distinct-key N >= 16 ties,
/// and dbFailOnError / Options=0 PK and FK rollback semantics.
/// </summary>
public sealed class Wave50TrackASqlTests
{
    private const string EmptyAccdb = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string ErrPartialBaseAccdb = "814d9ec44538034c82755f043907e7bbff8c9bcaf872ad732fdfd5680c97e248";

    [Fact]
    public void R_q68_all_equal_snapshot_sort_matches_ace16_and_distinct_key_n16_refuses_honestly()
    {
        using var db = new WritableSqlFixture(EmptyAccdb);
        SeedQsortTables(db);

        // evidence/r-q68-ready-gate/roworder-n16-qsort-pivot-discriminator-accdb (d120e1943d.a1 calls 36-71):
        // All-equal Snapshot N=15 (insertion-sort reversal) and N=16..40 (5-element sample quicksort).
        Assert.Equal([15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1], ReadIds(db, "SELECT ID FROM T WHERE ID <= 15 ORDER BY K", ResultKind.Snapshot));
        Assert.Equal([9, 2, 3, 4, 5, 6, 1, 8, 16, 10, 11, 12, 13, 14, 15, 7], ReadIds(db, "SELECT ID FROM T WHERE ID <= 16 ORDER BY K", ResultKind.Snapshot));
        Assert.Equal([10, 2, 3, 4, 5, 6, 7, 1, 9, 17, 11, 12, 13, 14, 15, 16, 8], ReadIds(db, "SELECT ID FROM T WHERE ID <= 17 ORDER BY K", ResultKind.Snapshot));
        Assert.Equal([10, 2, 3, 4, 5, 6, 7, 1, 9, 18, 11, 12, 13, 14, 15, 16, 17, 8], ReadIds(db, "SELECT ID FROM T WHERE ID <= 18 ORDER BY K", ResultKind.Snapshot));
        Assert.Equal([13, 2, 3, 4, 5, 6, 7, 8, 9, 10, 1, 12, 24, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 11], ReadIds(db, "SELECT ID FROM T WHERE ID <= 24 ORDER BY K", ResultKind.Snapshot));
        Assert.Equal([17, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 1, 23, 30, 29, 28, 27, 26, 15, 24, 16, 22, 21, 20, 19, 18, 31, 25], ReadIds(db, "SELECT ID FROM T WHERE ID <= 31 ORDER BY K", ResultKind.Snapshot));
        Assert.Equal([8, 1, 14, 13, 12, 11, 16, 9, 17, 7, 6, 5, 4, 3, 2, 10, 24, 31, 30, 29, 28, 27, 15, 25, 32, 23, 22, 21, 20, 19, 18, 26], ReadIds(db, "SELECT ID FROM T WHERE ID <= 32 ORDER BY K", ResultKind.Snapshot));
        Assert.Equal([8, 15, 14, 13, 12, 11, 1, 9, 18, 7, 6, 5, 4, 3, 2, 10, 24, 32, 31, 30, 29, 28, 27, 16, 25, 17, 23, 22, 21, 20, 19, 33, 26], ReadIds(db, "SELECT ID FROM T WHERE ID <= 33 ORDER BY K", ResultKind.Snapshot));
        Assert.Equal([10, 1, 18, 17, 16, 15, 14, 13, 20, 11, 21, 9, 8, 7, 6, 5, 4, 3, 2, 12, 30, 39, 38, 37, 36, 35, 34, 33, 19, 31, 40, 29, 28, 27, 26, 25, 24, 23, 22, 32], ReadIds(db, "SELECT ID FROM T WHERE ID <= 40 ORDER BY K", ResultKind.Snapshot));

        // d120e1943d.a1 calls 72-75, 132-135: distinct-key N <= 15 Snapshot insertion-sort reversal matches exactly.
        Assert.Equal([2, 1, 4, 3, 6, 5, 8, 7, 10, 9, 12, 11, 14, 13, 15], ReadIds(db, "SELECT ID FROM TPair WHERE ID <= 15 ORDER BY K", ResultKind.Snapshot));
        Assert.Equal([12, 8, 4, 13, 9, 5, 1, 14, 10, 6, 2, 15, 11, 7, 3], ReadIds(db, "SELECT ID FROM TMix WHERE ID <= 15 ORDER BY K1 ASC, K2 DESC", ResultKind.Snapshot));

        // d120e1943d.a1 distinct-key N >= 16 Snapshot/ForwardOnly ties keep honest NotModelled.RowOrder refusal.
        AssertRowOrderNotModelled(db, "SELECT ID FROM TPair WHERE ID <= 16 ORDER BY K", ResultKind.Snapshot);
        AssertRowOrderNotModelled(db, "SELECT ID FROM TPair WHERE ID <= 16 ORDER BY K DESC", ResultKind.ForwardOnly);
        AssertRowOrderNotModelled(db, "SELECT ID FROM TMix WHERE ID <= 16 ORDER BY K1 ASC, K2 DESC", ResultKind.Snapshot);
        AssertRowOrderNotModelled(db, "SELECT ID FROM TSamp16A ORDER BY K", ResultKind.Snapshot);
        AssertRowOrderNotModelled(db, "SELECT ID FROM TSamp16B ORDER BY K", ResultKind.Snapshot);
        AssertRowOrderNotModelled(db, "SELECT ID FROM TSamp32A ORDER BY K", ResultKind.Snapshot);
    }

    [Fact]
    public void R_q68_fail_on_error_pk_and_fk_rollback_match_ace16()
    {
        using var db = new WritableSqlFixture(ErrPartialBaseAccdb);

        // evidence/r-q68-ready-gate/adox-autogenerate-and-ado-ddl-guid-accdb (4081d67d77.a1 calls 220-229):
        // dbFailOnError (128) rolls back batch on PK 3022 (RecordsAffected=0); Options=0 inserts non-failing rows (RecordsAffected=2).
        ActionOutcome fail1 = ActionExecutor.Execute("INSERT INTO T (ID, V, N) SELECT ID, V, G FROM S WHERE G = 1 ORDER BY K", db, options: 128);
        Assert.False(fail1.Succeeded);
        Assert.Equal(3022, fail1.Failure!.Number);
        Assert.Equal(0, fail1.RecordsAffected);

        ActionOutcome fail2 = ActionExecutor.Execute("INSERT INTO T (ID, V, N) SELECT ID, V, G FROM S WHERE G = 2 ORDER BY K", db, options: 128);
        Assert.False(fail2.Succeeded);
        Assert.Equal(3022, fail2.Failure!.Number);
        Assert.Equal(0, fail2.RecordsAffected);

        ActionOutcome partial = ActionExecutor.Execute("INSERT INTO T (ID, V, N) SELECT ID, V, G FROM S WHERE G = 2 ORDER BY K", db, options: 0);
        Assert.True(partial.Succeeded, partial.Failure?.ToString());
        Assert.Equal(2, partial.RecordsAffected);

        ActionOutcome fkFail = ActionExecutor.Execute("UPDATE T SET ID = ID + 1", db, options: 128);
        Assert.False(fkFail.Succeeded);
        Assert.Equal(3200, fkFail.Failure!.Number);
        Assert.Equal(0, fkFail.RecordsAffected);

        Assert.Equal([1, 2, 3, 4, 5, 10, 11], ReadIds(db, "SELECT ID FROM T ORDER BY ID", ResultKind.Snapshot));
    }

    private static void SeedQsortTables(WritableSqlFixture db)
    {
        Assert.True(ActionExecutor.Execute("CREATE TABLE Seq (n LONG CONSTRAINT PK_Seq PRIMARY KEY)", db, options: 128).Succeeded);
        for (int i = 1; i <= 5; i++)
        {
            Assert.True(ActionExecutor.Execute($"INSERT INTO Seq VALUES ({i})", db, options: 128).Succeeded);
        }

        Assert.True(ActionExecutor.Execute("INSERT INTO Seq (n) SELECT n + 5 FROM Seq", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Seq (n) SELECT n + 10 FROM Seq", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Seq (n) SELECT n + 20 FROM Seq", db, options: 128).Succeeded);

        Assert.True(ActionExecutor.Execute("CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, K LONG, K2 LONG)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO T (ID, K, K2) SELECT n, 1, n FROM Seq", db, options: 128).Succeeded);

        Assert.True(ActionExecutor.Execute("CREATE TABLE TPair (ID LONG CONSTRAINT PK_TP PRIMARY KEY, K LONG)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TPair (ID, K) SELECT n, (n + 1) \\ 2 FROM Seq", db, options: 128).Succeeded);

        Assert.True(ActionExecutor.Execute("CREATE TABLE TMix (ID LONG CONSTRAINT PK_TM PRIMARY KEY, K1 LONG, K2 LONG)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TMix (ID, K1, K2) SELECT n, n Mod 4, n Mod 2 FROM Seq", db, options: 128).Succeeded);

        Assert.True(ActionExecutor.Execute("CREATE TABLE TSamp16A (ID LONG CONSTRAINT PK_S16A PRIMARY KEY, K LONG)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TSamp16A (ID, K) SELECT n, IIf(n = 1, 3, IIf(n = 7, 1, IIf(n = 8, 5, IIf(n = 9, 2, IIf(n = 16, 4, 3))))) FROM Seq WHERE n <= 16", db, options: 128).Succeeded);

        Assert.True(ActionExecutor.Execute("CREATE TABLE TSamp16B (ID LONG CONSTRAINT PK_S16B PRIMARY KEY, K LONG)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TSamp16B (ID, K) SELECT n, IIf(n = 1, 5, IIf(n = 7, 4, IIf(n = 8, 3, IIf(n = 9, 2, IIf(n = 16, 1, 3))))) FROM Seq WHERE n <= 16", db, options: 128).Succeeded);

        Assert.True(ActionExecutor.Execute("CREATE TABLE TSamp32A (ID LONG CONSTRAINT PK_S32A PRIMARY KEY, K LONG)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TSamp32A (ID, K) SELECT n, IIf(n = 1, 3, IIf(n = 15, 1, IIf(n = 16, 5, IIf(n = 17, 2, IIf(n = 32, 4, 3))))) FROM Seq WHERE n <= 32", db, options: 128).Succeeded);
    }

    private static List<int> ReadIds(ISqlDatabase db, string sql, ResultKind kind)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        Assert.NotNull(plan);

        using SelectCursor? cursor = SelectCursor.Open(plan!, db, kind, null, out SqlFailure? openFail);
        Assert.Null(openFail);
        Assert.NotNull(cursor);

        List<int> ids = [];
        if (!cursor!.Eof)
        {
            do
            {
                Assert.True(cursor.Read(0, out NativeVariant v, out SqlFailure? readFail), readFail?.ToString());
                Assert.Null(readFail);
                Assert.Equal(VarType.I4, (VarType)v.Vt);
                ids.Add((int)v.Int64);
            }
            while (cursor.MoveNext() == MoveOutcome.Moved);
        }

        return ids;
    }

    private static void AssertRowOrderNotModelled(ISqlDatabase db, string sql, ResultKind kind)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        Assert.NotNull(plan);

        using SelectCursor? cursor = SelectCursor.Open(plan!, db, kind, null, out SqlFailure? openFail);
        if (openFail is not null)
        {
            Assert.Equal("NotModelled.RowOrder", openFail.NotModelled);
            return;
        }

        Assert.NotNull(cursor);
        bool sawNotModelled = false;
        if (!cursor!.Eof)
        {
            do
            {
                if (!cursor.Read(0, out _, out SqlFailure? readFail))
                {
                    Assert.NotNull(readFail);
                    Assert.Equal("NotModelled.RowOrder", readFail!.NotModelled);
                    sawNotModelled = true;
                    break;
                }
            }
            while (cursor.MoveNext() == MoveOutcome.Moved);
        }

        Assert.True(sawNotModelled, $"Expected NotModelled.RowOrder for {sql}");
    }
}
