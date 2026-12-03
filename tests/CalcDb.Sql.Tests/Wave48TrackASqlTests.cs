using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 48 Track A SQL parity tests for r-q66-ready-gate:
/// <list type="bullet">
/// <item><c>14192f9d6a.a1</c>: <c>TBucket15</c> mixed <c>ForwardOnly</c> tie reversal, <c>TDist16</c> distinct-key ordering, and honest <c>NotModelled.RowOrder</c> refusals for distinct-key <c>N &gt;= 16</c> qsort.</item>
/// <item><c>3a9494c015.a1</c>: Subquery <c>MSys*</c> <c>3112</c> precedence, <c>ORDER BY</c> error precedence (<c>3070</c> &gt; <c>3061</c>/<c>3122</c>/<c>3093</c>/<c>3351</c>, <c>3078</c> before <c>3061</c>), alias resolution, and <c>Bä€</c> currency-symbol identifier lexing.</item>
/// <item><c>412ece7940.a1</c>: <c>[ODBC;DSN=...;].T</c> <c>3146</c> bind refusal.</item>
/// </list>
/// </summary>
public sealed class Wave48TrackASqlTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";

    [Fact]
    public void R_q66_roworder_tbucket15_mixed_forwardonly_and_tdist16_match_while_n16_ties_refuse_honestly()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);

        Assert.True(ActionExecutor.Execute("CREATE TABLE Seq (n LONG)", db).Succeeded);
        for (int n = 1; n <= 10; n++)
        {
            Assert.True(ActionExecutor.Execute($"INSERT INTO Seq VALUES ({n})", db).Succeeded);
        }

        // evidence/r-q66-ready-gate/roworder-distinct-qsort-discriminator-accdb (14192f9d6a.a1 calls 66, 69):
        // TBucket15 (<= 15 all-equal) reverses ties on both Snapshot (uniform) and ForwardOnly (mixed K1 DESC, K2 ASC).
        Assert.True(ActionExecutor.Execute("CREATE TABLE TBucket15 (ID LONG CONSTRAINT PK_TB15 PRIMARY KEY, K1 LONG, K2 TEXT(10))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TBucket15 (ID, K1, K2) SELECT n, 1, 'a' FROM Seq WHERE n <= 8", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TBucket15 (ID, K1, K2) SELECT n + 8, 2, 'a' FROM Seq WHERE n <= 7", db).Succeeded);
        Assert.Equal(
            [8, 7, 6, 5, 4, 3, 2, 1, 15, 14, 13, 12, 11, 10, 9],
            ReadIds(db, "SELECT ID FROM TBucket15 ORDER BY K1, K2", ResultKind.Snapshot));
        Assert.Equal(
            [15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1],
            ReadIds(db, "SELECT ID FROM TBucket15 ORDER BY K1 DESC, K2 ASC", ResultKind.ForwardOnly));

        // 14192f9d6a.a1 calls 374, 391: TDist16 (16 distinct keys, zero ties) succeeds cleanly.
        Assert.True(ActionExecutor.Execute("CREATE TABLE TDist16 (ID LONG CONSTRAINT PK_TD16 PRIMARY KEY, K LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TDist16 (ID, K) SELECT n, n FROM Seq", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TDist16 (ID, K) SELECT n + 10, n + 10 FROM Seq WHERE n <= 6", db).Succeeded);
        Assert.Equal(Enumerable.Range(1, 16).ToArray(), ReadIds(db, "SELECT ID FROM TDist16 ORDER BY K", ResultKind.Snapshot));
        Assert.Equal(Enumerable.Range(1, 16).Reverse().ToArray(), ReadIds(db, "SELECT ID FROM TDist16 ORDER BY K DESC", ResultKind.Snapshot));

        // 14192f9d6a.a1 >= 16 distinct-key multi-level qsort remains honestly refused as NotModelled.RowOrder.
        Assert.True(ActionExecutor.Execute("CREATE TABLE TBucket16 (ID LONG CONSTRAINT PK_TB16 PRIMARY KEY, K1 LONG, K2 TEXT(10))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TBucket16 (ID, K1, K2) SELECT n, 1, 'a' FROM Seq WHERE n <= 8", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TBucket16 (ID, K1, K2) SELECT n + 8, 2, 'a' FROM Seq WHERE n <= 8", db).Succeeded);
        AssertRowOrderRefused(db, "SELECT ID FROM TBucket16 ORDER BY K1, K2", ResultKind.Snapshot);
        AssertRowOrderRefused(db, "SELECT ID FROM TBucket16 ORDER BY K1 DESC, K2 ASC", ResultKind.Snapshot);
        AssertRowOrderRefused(db, "SELECT ID FROM TBucket16 ORDER BY K1, K2", ResultKind.ForwardOnly);

        Assert.True(ActionExecutor.Execute("CREATE TABLE TBucket20 (ID LONG CONSTRAINT PK_TB20 PRIMARY KEY, K1 LONG, K2 TEXT(10))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TBucket20 (ID, K1, K2) SELECT n, 1, 'a' FROM Seq", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TBucket20 (ID, K1, K2) SELECT n + 10, 2, 'a' FROM Seq", db).Succeeded);
        AssertRowOrderRefused(db, "SELECT ID FROM TBucket20 ORDER BY K1, K2", ResultKind.ForwardOnly);

        Assert.True(ActionExecutor.Execute("CREATE TABLE LA255 (ID LONG CONSTRAINT PK_LA255 PRIMARY KEY, K TEXT(255), N LONG)", db).Succeeded);
        string a255 = new('a', 255);
        string a254 = new('a', 254);
        Assert.True(ActionExecutor.Execute($"INSERT INTO LA255 (ID, K, N) SELECT n, '{a255}', 2 FROM Seq", db).Succeeded);
        Assert.True(ActionExecutor.Execute($"INSERT INTO LA255 (ID, K, N) SELECT n + 10, '{a255}', 1 FROM Seq", db).Succeeded);
        Assert.True(ActionExecutor.Execute($"INSERT INTO LA255 VALUES (21, '{a254}x', 2)", db).Succeeded);
        Assert.True(ActionExecutor.Execute($"INSERT INTO LA255 VALUES (22, '{a254}y', 1)", db).Succeeded);
        AssertRowOrderRefused(db, "SELECT ID FROM LA255 ORDER BY K, N", ResultKind.ForwardOnly);
        AssertRowOrderRefused(db, "SELECT ID FROM LA255 ORDER BY K DESC, N DESC", ResultKind.Snapshot);
    }

    [Fact]
    public void R_q66_order_variants_subquery_msys_precedence_and_currency_identifier()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, A TEXT(10), B LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO T VALUES (1, 'b', 20)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO T VALUES (2, 'a', 10)", db).Succeeded);

        // evidence/r-q66-ready-gate/order-variants-and-querydef-count-accdb (3a9494c015.a1 calls 60-63):
        // Subquery MSysObjects / MSysQueries 3112 permission failure precedes outer FROM binding.
        AssertBindFailure(db, "SELECT * FROM MSysQueries WHERE ObjectId IN (SELECT Id FROM MSysObjects WHERE Name IN ('QOrdA', 'QOrdB'))", 3112, "MSysObjects");
        AssertBindFailure(db, "SELECT * FROM MSysObjects WHERE Id IN (SELECT ObjectId FROM MSysQueries)", 3112, "MSysQueries");
        AssertBindFailure(db, "SELECT * FROM MSysQueries", 3112, "MSysQueries");
        AssertBindFailure(db, "SELECT * FROM MSysRelationships WHERE szObject IN (SELECT Name FROM MSysObjects)", 3112, "MSysObjects");

        // 3a9494c015.a1 calls 64-66, 86, 94, 95, 97: invalid ORDER BY ordinals -> 3070, ahead of 3061/3093/3122.
        AssertBindFailure(db, "SELECT ID, A FROM T ORDER BY 0", 3070, "'0'");
        AssertBindFailure(db, "SELECT ID, A FROM T ORDER BY 3", 3070, "'3'");
        AssertBindFailure(db, "SELECT ID, A FROM T ORDER BY -1", 3070, "'-1'");
        AssertBindFailure(db, "SELECT DISTINCT A FROM T ORDER BY 2", 3070, "'2'");
        AssertBindFailure(db, "SELECT A FROM T ORDER BY 0, NoOrd", 3070, "'0'");
        AssertBindFailure(db, "SELECT A FROM T ORDER BY NoOrd, 0", 3070, "'0'");
        AssertBindFailure(db, "SELECT A, Count(*) AS C FROM T GROUP BY A ORDER BY 0", 3070, "'0'");

        // 3a9494c015.a1 calls 67-68, 76, 79, 82: constant/expression ORDER BY variants open cleanly (Snapshot <= 15 ties reverse [2, 1]).
        Assert.Equal([2, 1], ReadIds(db, "SELECT ID, A FROM T ORDER BY 1.5", ResultKind.Snapshot));
        Assert.Equal([2, 1], ReadIds(db, "SELECT ID, A FROM T ORDER BY 'A'", ResultKind.Snapshot));
        Assert.Equal(["a", "b"], ReadTexts(db, "SELECT A FROM T ORDER BY B + 1"));
        Assert.Equal(["a", "b"], ReadTexts(db, "SELECT A FROM T ORDER BY (A)"));
        Assert.Equal(["a", "b"], ReadTexts(db, "SELECT A FROM T ORDER BY A ASC, A DESC"));

        // 3a9494c015.a1 calls 69-75, 92-93: unresolved ORDER BY & SELECT-list aliases in plain ORDER BY -> 3061 (open-time parameter failure); missing table -> 3078 first.
        AssertBindOrOpenFailure(db, "SELECT ID, A FROM T ORDER BY NoSuch", 3061, "Expected 1.");
        AssertBindOrOpenFailure(db, "SELECT ID, A FROM T ORDER BY T.NoSuch", 3061, "Expected 1.");
        AssertBindOrOpenFailure(db, "SELECT ID, A FROM T ORDER BY NoTbl.A", 3061, "Expected 1.");
        AssertBindOrOpenFailure(db, "SELECT A AS X FROM T ORDER BY X", 3061, "Expected 1.");
        AssertBindOrOpenFailure(db, "SELECT A AS X FROM T ORDER BY X & 'z'", 3061, "Expected 1.");
        AssertBindOrOpenFailure(db, "SELECT NoSel FROM T ORDER BY NoOrd", 3061, "Expected 2.");
        AssertBindFailure(db, "SELECT A FROM NoTbl ORDER BY NoOrd", 3078, "'NoTbl'");

        // 3a9494c015.a1 calls 85, 87, 90, 91, 96: DISTINCT -> 3093 (including alias), UNION -> 3351, GROUP BY -> 3122.
        AssertBindFailure(db, "SELECT DISTINCT A FROM T ORDER BY B", 3093, "(B)");
        AssertBindFailure(db, "SELECT DISTINCT A AS X FROM T ORDER BY X", 3093, "(X)");
        AssertBindFailure(db, "SELECT ID, A FROM T UNION SELECT ID, B FROM T ORDER BY B", 3351, "(B)");
        AssertBindFailure(db, "SELECT ID, A FROM T UNION SELECT ID, B FROM T ORDER BY 1 + 1", 3351, "(1+1)");
        AssertBindFailure(db, "SELECT A, Count(*) AS C FROM T GROUP BY A ORDER BY B", 3122, "'B'");

        // 3a9494c015.a1 call 19: unbracketed Unicode currency symbol in alias ('Bä€') and literal with astral char.
        using BoundSelect? uniPlan = BoundSelect.Prepare("SELECT ID AS Bä€ FROM T WHERE A <> 'Bä€ 𝄞' ORDER BY ID", db, out SqlFailure? uniFail);
        Assert.Null(uniFail);
        Assert.NotNull(uniPlan);
        Assert.Equal("Bä€", uniPlan!.Columns[0].Name);
        Assert.Equal([1, 2], ReadIds(db, "SELECT ID AS Bä€ FROM T WHERE A <> 'Bä€ 𝄞' ORDER BY ID", ResultKind.Snapshot));

        // 412ece7940.a1 call 124: inline ODBC external table connect fails 3146.
        AssertBindFailure(db, "SELECT * FROM [ODBC;DSN=CalcDbProbeNoSuchDsn;].T", 3146, "ODBC--call failed.");
    }

    private static void AssertBindOrOpenFailure(ISqlDatabase db, string sql, int expectedNumber, string expectedMessageFragment)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? failure);
        if (plan is not null && failure is null)
        {
            using var cursor = SelectCursor.Open(plan, db, ResultKind.Snapshot, parameters: null, out failure);
            Assert.Null(cursor);
        }

        Assert.NotNull(failure);
        Assert.False(failure!.IsNotModelled, failure.ToString());
        Assert.Equal(expectedNumber, failure.Number);
        Assert.Contains(expectedMessageFragment, failure.Message, StringComparison.Ordinal);
    }

    private static void AssertBindFailure(ISqlDatabase db, string sql, int expectedNumber, string expectedMessageFragment)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? failure);
        Assert.Null(plan);
        Assert.NotNull(failure);
        Assert.False(failure!.IsNotModelled, failure.ToString());
        Assert.Equal(expectedNumber, failure.Number);
        Assert.Contains(expectedMessageFragment, failure.Message, StringComparison.Ordinal);
    }

    private static int[] ReadIds(ISqlDatabase db, string sql, ResultKind kind)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.True(bindFail is null, bindFail?.ToString());
        using SelectCursor? cursor = SelectCursor.Open(plan!, db, kind, null, out SqlFailure? openFail);
        Assert.True(openFail is null, openFail?.ToString());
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

    private static string[] ReadTexts(ISqlDatabase db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.True(bindFail is null, bindFail?.ToString());
        using SelectCursor? cursor = SelectCursor.Open(plan!, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
        Assert.True(openFail is null, openFail?.ToString());
        Assert.NotNull(cursor);
        var values = new List<string>();
        while (!cursor!.Eof)
        {
            Assert.True(cursor.Read(0, out NativeVariant v, out SqlFailure? readFail), readFail?.ToString());
            values.Add(Bstrs.Chars(v.Pointer).ToString());
            cursor.MoveNext();
        }
        return [.. values];
    }

    private static void AssertRowOrderRefused(ISqlDatabase db, string sql, ResultKind kind)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.True(bindFail is null, bindFail?.ToString());
        using SelectCursor? cursor = SelectCursor.Open(plan!, db, kind, null, out SqlFailure? openFail);
        Assert.True(openFail is null, openFail?.ToString());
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
}
