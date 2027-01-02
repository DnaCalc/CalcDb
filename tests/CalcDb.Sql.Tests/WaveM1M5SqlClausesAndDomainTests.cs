using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// End-to-end verification tests for Milestones M1 (SQL join nesting, outer-join preserved-side ON,
/// GROUP BY/HAVING/ORDER BY, action subqueries &amp; joined/derived DML) and M5 (DomainEvaluator
/// DFirst/DLast/DStDev/DStDevP/DVar/DVarP, foreign/positional parameter markers, and StoredDecimalArithmetic
/// SQL projection) sealed against ACE 16 evidence rounds <c>r-q125-sql-clauses</c> and <c>r-q129-expr-funcs</c>.
/// </summary>
public sealed class WaveM1M5SqlClausesAndDomainTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";

    private static WritableSqlFixture NewDb() => new(EmptyAccdbSha);

    private static void Exec(WritableSqlFixture db, string sql, int options = 128)
    {
        ActionOutcome outcome = ActionExecutor.Execute(sql, db, options: options);
        Assert.True(outcome.Succeeded, $"{sql} failed: {outcome.Failure}");
    }

    private static void AssertSelectAce(ISqlDatabase db, string sql, int expectedAce, IReadOnlyList<NativeVariant?>? parameters = null)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        if (plan is null)
        {
            Assert.NotNull(bindFail);
            Assert.False(bindFail!.IsNotModelled, $"{sql} returned NotModelled: {bindFail}");
            Assert.Equal(expectedAce, bindFail.Number);
            return;
        }
        using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, parameters, out SqlFailure? openFail);
        if (cur is null)
        {
            Assert.NotNull(openFail);
            Assert.False(openFail!.IsNotModelled, $"{sql} returned NotModelled: {openFail}");
            Assert.Equal(expectedAce, openFail.Number);
            return;
        }
        Assert.False(cur.Eof, $"{sql} unexpectedly returned empty rows instead of ACE {expectedAce}");
        Assert.False(cur.Read(0, out _, out SqlFailure? readFail), $"{sql} unexpectedly succeeded instead of ACE {expectedAce}");
        Assert.NotNull(readFail);
        Assert.False(readFail!.IsNotModelled, $"{sql} returned NotModelled: {readFail}");
        Assert.Equal(expectedAce, readFail.Number);
    }

    private static void AssertActionAce(WritableSqlFixture db, string sql, int expectedAce, int options = 128)
    {
        ActionOutcome outcome = ActionExecutor.Execute(sql, db, options: options);
        Assert.False(outcome.Succeeded, $"{sql} unexpectedly succeeded");
        Assert.NotNull(outcome.Failure);
        Assert.False(outcome.Failure!.IsNotModelled, $"{sql} returned NotModelled: {outcome.Failure}");
        Assert.Equal(expectedAce, outcome.Failure.Number);
    }

    private static List<object?[]> ReadAll(ISqlDatabase db, string sql, ResultKind kind = ResultKind.Snapshot, IReadOnlyList<NativeVariant?>? parameters = null)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.True(plan is not null, $"{sql} bind failed: {bindFail}");
        using SelectCursor? cur = SelectCursor.Open(plan!, db, kind, parameters, out SqlFailure? openFail);
        Assert.True(cur is not null, $"{sql} open failed: {openFail}");
        var rows = new List<object?[]>();
        for (; !cur!.Eof; cur.MoveNext())
        {
            var row = new object?[cur.Columns.Count];
            for (int c = 0; c < row.Length; c++)
            {
                Assert.True(cur.Read(c, out NativeVariant v, out SqlFailure? rf), $"{sql} col {c} read failed: {rf}");
                row[c] = (VarType)v.Vt switch
                {
                    VarType.Null or VarType.Empty => null,
                    VarType.I2 => (short)v.Int64,
                    VarType.I4 => (int)v.Int64,
                    VarType.I8 => v.Int64,
                    VarType.Bool => (short)v.Int64,
                    VarType.R4 => BitConverter.Int32BitsToSingle((int)v.Int64),
                    VarType.R8 => v.Double,
                    VarType.Currency => decimal.FromOACurrency(v.Int64),
                    VarType.Decimal => OwnedVariant.ReadDecimal(v).ToDecimal(),
                    VarType.Bstr => Bstrs.Chars(v.Pointer).ToString(),
                    VarType.Array | VarType.UI1 => ReadBytes(v),
                    _ => v.ToString(),
                };
            }
            rows.Add(row);
        }
        return rows;
    }

    private static unsafe byte[] ReadBytes(NativeVariant v)
    {
        (int lower, int count) = SafeArrays.Shape(v.Pointer)[0];
        return new ReadOnlySpan<byte>(SafeArrays.ElementPointer(v.Pointer, lower), count).ToArray();
    }

    // =========================================================================
    // Deliverable 1A: M1 Recursive Join-Tree Binder (r-q125 join-nesting)
    // =========================================================================

    [Fact]
    public void M1_JoinNesting_All22_Shapes_Match_RQ125_Ace16()
    {
        using WritableSqlFixture db = NewDb();
        Exec(db, "CREATE TABLE A (Id LONG PRIMARY KEY, Val LONG)");
        Exec(db, "CREATE TABLE B (Id LONG PRIMARY KEY, AId LONG, Val LONG)");
        Exec(db, "CREATE TABLE C (Id LONG PRIMARY KEY, AId LONG, BId LONG, Val LONG)");
        Exec(db, "CREATE TABLE D (Id LONG PRIMARY KEY, AId LONG, CId LONG, Val LONG)");
        Exec(db, "INSERT INTO A VALUES (1, 10)");
        Exec(db, "INSERT INTO A VALUES (2, 20)");
        Exec(db, "INSERT INTO A VALUES (3, 30)");
        Exec(db, "INSERT INTO A VALUES (4, 40)");
        Exec(db, "INSERT INTO B VALUES (10, 1, 100)");
        Exec(db, "INSERT INTO B VALUES (20, 1, 110)");
        Exec(db, "INSERT INTO B VALUES (30, 2, 200)");
        Exec(db, "INSERT INTO B VALUES (40, 5, 500)");
        Exec(db, "INSERT INTO C VALUES (100, 1, 10, 1000)");
        Exec(db, "INSERT INTO C VALUES (200, 2, 30, 2000)");
        Exec(db, "INSERT INTO C VALUES (300, 3, 99, 3000)");
        Exec(db, "INSERT INTO C VALUES (400, 6, 40, 4000)");
        Exec(db, "INSERT INTO D VALUES (1000, 1, 100, 10000)");
        Exec(db, "INSERT INTO D VALUES (2000, 2, 200, 20000)");
        Exec(db, "INSERT INTO D VALUES (3000, 3, 300, 30000)");
        Exec(db, "INSERT INTO D VALUES (4000, 7, 999, 40000)");

        // Admitted shapes with exact r-q125 row counts:
        (string Sql, int ExpectedRows)[] okCases =
        [
            ("SELECT A.Id, B.Id, C.Id FROM (A LEFT JOIN B ON A.Id = B.AId) INNER JOIN C ON A.Id = C.AId ORDER BY A.Id, B.Id, C.Id", 4),
            ("SELECT A.Id, B.Id, C.Id FROM A INNER JOIN (B LEFT JOIN C ON B.Id = C.BId) ON A.Id = B.AId ORDER BY A.Id, B.Id, C.Id", 3),
            ("SELECT A.Id, B.Id, C.Id FROM A RIGHT JOIN (B INNER JOIN C ON B.Id = C.BId) ON A.Id = B.AId ORDER BY A.Id, B.Id, C.Id", 3),
            ("SELECT A.Id, B.Id, C.Id FROM (A LEFT JOIN B ON A.Id = B.AId) RIGHT JOIN C ON A.Id = C.AId ORDER BY A.Id, B.Id, C.Id", 5),
            ("SELECT A.Id, B.Id, C.Id FROM (A RIGHT JOIN B ON A.Id = B.AId) LEFT JOIN C ON B.Id = C.BId ORDER BY A.Id, B.Id, C.Id", 4),
            ("SELECT A.Id, B.Id, C.Id FROM (A RIGHT JOIN B ON A.Id = B.AId) LEFT JOIN C ON A.Id = C.AId ORDER BY A.Id, B.Id, C.Id", 4),
            ("SELECT A.Id, B.Id, C.Id FROM A LEFT JOIN (B RIGHT JOIN C ON B.Id = C.BId) ON A.Id = C.AId ORDER BY A.Id, B.Id, C.Id", 4),
            ("SELECT A.Id, B.Id, C.Id FROM A RIGHT JOIN (B LEFT JOIN C ON B.Id = C.BId) ON A.Id = B.AId ORDER BY A.Id, B.Id, C.Id", 4),
            ("SELECT A.Id, B.Id, C.Id FROM A RIGHT JOIN (B LEFT JOIN C ON B.Id = C.BId) ON A.Id = C.AId ORDER BY A.Id, B.Id, C.Id", 4),
            ("SELECT A.Id, B.Id, C.Id, D.Id FROM ((A LEFT JOIN B ON A.Id = B.AId) LEFT JOIN C ON A.Id = C.AId) INNER JOIN D ON A.Id = D.AId ORDER BY A.Id, B.Id, C.Id, D.Id", 4),
            ("SELECT A.Id, B.Id, C.Id, D.Id FROM ((A LEFT JOIN B ON A.Id = B.AId) INNER JOIN C ON A.Id = C.AId) INNER JOIN D ON C.Id = D.CId ORDER BY A.Id, B.Id, C.Id, D.Id", 4),
            ("SELECT A.Id, B.Id, C.Id, D.Id FROM ((A RIGHT JOIN B ON A.Id = B.AId) LEFT JOIN C ON B.Id = C.BId) LEFT JOIN D ON C.Id = D.CId ORDER BY A.Id, B.Id, C.Id, D.Id", 4),
            ("SELECT A.Id, B.Id, C.Id, D.Id FROM (A LEFT JOIN B ON A.Id = B.AId) LEFT JOIN (C RIGHT JOIN D ON C.Id = D.CId) ON A.Id = D.AId ORDER BY A.Id, B.Id, C.Id, D.Id", 5),
        ];
        foreach ((string sql, int expectedRows) in okCases)
        {
            Assert.Equal(expectedRows, ReadAll(db, sql).Count);
        }

        // Refused shapes failing ACE 3296 ("JOIN expression not supported."):
        string[] fail3296Cases =
        [
            "SELECT A.Id, B.Id, C.Id FROM (A LEFT JOIN B ON A.Id = B.AId) INNER JOIN C ON B.Id = C.BId",
            "SELECT A.Id, B.Id, C.Id FROM A INNER JOIN (B LEFT JOIN C ON B.Id = C.BId) ON A.Id = C.AId",
            "SELECT A.Id, B.Id, C.Id FROM A LEFT JOIN (B INNER JOIN C ON B.Id = C.BId) ON A.Id = B.AId",
            "SELECT A.Id, B.Id, C.Id FROM (A INNER JOIN B ON A.Id = B.AId) RIGHT JOIN C ON B.Id = C.BId",
            "SELECT A.Id, B.Id, C.Id FROM (A LEFT JOIN B ON A.Id = B.AId) RIGHT JOIN C ON B.Id = C.BId",
            "SELECT A.Id, B.Id, C.Id FROM A LEFT JOIN (B RIGHT JOIN C ON B.Id = C.BId) ON A.Id = B.AId",
            "SELECT A.Id, B.Id, C.Id, D.Id FROM A LEFT JOIN ((B INNER JOIN C ON B.Id = C.BId) LEFT JOIN D ON C.Id = D.CId) ON A.Id = B.AId",
            "SELECT A.Id, B.Id, C.Id, D.Id FROM ((A LEFT JOIN B ON A.Id = B.AId) LEFT JOIN C ON B.Id = C.BId) INNER JOIN D ON C.Id = D.CId",
            "SELECT A.Id, B.Id, C.Id, D.Id FROM ((A INNER JOIN B ON A.Id = B.AId) LEFT JOIN C ON A.Id = C.AId) RIGHT JOIN D ON A.Id = D.AId",
        ];
        foreach (string sql in fail3296Cases)
        {
            AssertSelectAce(db, sql, 3296);
        }
    }

    // =========================================================================
    // Deliverable 1B: M1 Outer-Join Preserved-Side ON (r-q125)
    // =========================================================================

    [Fact]
    public void M1_OuterJoin_PreservedSideOn_Matches_RQ125_Ace16()
    {
        using WritableSqlFixture db = NewDb();
        Exec(db, "CREATE TABLE A (Id LONG PRIMARY KEY, Tag TEXT(10), Val LONG, Val2 LONG)");
        Exec(db, "CREATE TABLE B (Id LONG PRIMARY KEY, AId LONG, Tag TEXT(10))");
        Exec(db, "CREATE TABLE C (Id LONG PRIMARY KEY, AId LONG)");
        Exec(db, "INSERT INTO A VALUES (1, 'X', 10, 10)");
        Exec(db, "INSERT INTO A VALUES (2, 'X', 20, 20)");
        Exec(db, "INSERT INTO A VALUES (3, 'Y', 30, 99)");
        Exec(db, "INSERT INTO A VALUES (4, Null, Null, 40)");
        Exec(db, "INSERT INTO A VALUES (5, 'X', 5, 5)");
        Exec(db, "INSERT INTO B VALUES (10, 1, 'Y')");
        Exec(db, "INSERT INTO B VALUES (20, 3, 'Y')");
        Exec(db, "INSERT INTO B VALUES (30, 3, 'Z')");
        Exec(db, "INSERT INTO B VALUES (40, 4, 'Y')");
        Exec(db, "INSERT INTO B VALUES (50, 5, 'Z')");
        Exec(db, "INSERT INTO B VALUES (60, 9, 'Y')");
        Exec(db, "INSERT INTO C VALUES (100, 1)");
        Exec(db, "INSERT INTO C VALUES (700, 2)");

        // Unparenthesized p01..p05 -> ACE 3296.
        AssertSelectAce(db, "SELECT A.Id, B.Id FROM A LEFT JOIN B ON A.Id = B.AId AND A.Tag = 'X'", 3296);
        AssertSelectAce(db, "SELECT A.Id, B.Id FROM A LEFT JOIN B ON A.Id = B.AId AND A.Val = A.Val2", 3296);
        AssertSelectAce(db, "SELECT A.Id, B.Id FROM A RIGHT JOIN B ON A.Id = B.AId AND B.Tag = 'Y'", 3296);

        // Parenthesized p06..p10 across Snapshot, Dynaset, ForwardOnly (unmatched A(2,'X') preserved with NULL B.Id).
        const string pEq = "SELECT A.Id, A.Tag, B.Id FROM A LEFT JOIN B ON (A.Id = B.AId AND A.Tag = 'X') ORDER BY A.Id, B.Id";
        foreach (ResultKind kind in new[] { ResultKind.Snapshot, ResultKind.Dynaset, ResultKind.ForwardOnly })
        {
            List<object?[]> rows = ReadAll(db, pEq, kind);
            Assert.Equal(3, rows.Count);
            Assert.Equal(new object?[] { 1, "X", 10 }, rows[0]);
            Assert.Equal(new object?[] { 2, "X", null }, rows[1]);
            Assert.Equal(new object?[] { 5, "X", 50 }, rows[2]);
        }

        // p13_par_cols: A.Val = A.Val2
        Assert.Equal(3, ReadAll(db, "SELECT A.Id, B.Id FROM A LEFT JOIN B ON (A.Id = B.AId AND A.Val = A.Val2) ORDER BY A.Id, B.Id").Count);

        // p14_par_right: RIGHT JOIN with preserved-side B.Tag = 'Y' (unmatched B(60,'Y') preserved with NULL A.Id).
        List<object?[]> rightRows = ReadAll(db, "SELECT A.Id, B.Id, B.Tag FROM A RIGHT JOIN B ON (A.Id = B.AId AND B.Tag = 'Y') ORDER BY B.Id, A.Id");
        Assert.Equal(4, rightRows.Count);
        Assert.Equal(new object?[] { 1, 10, "Y" }, rightRows[0]);
        Assert.Equal(new object?[] { 3, 20, "Y" }, rightRows[1]);
        Assert.Equal(new object?[] { 4, 40, "Y" }, rightRows[2]);
        Assert.Equal(new object?[] { null, 60, "Y" }, rightRows[3]);

        // p15_par_where: preserved-side ON combined with WHERE -> ACE 3072.
        AssertSelectAce(db, "SELECT A.Id, B.Id FROM A LEFT JOIN B ON (A.Id = B.AId AND A.Tag = 'X') WHERE A.Id <= 4 ORDER BY A.Id", 3072);

        // p16_par_both: preserved-side A.Tag = 'X' AND inner-side B.Tag = 'Y' (A(5) gets NULL B because B(50).Tag='Z').
        List<object?[]> bothRows = ReadAll(db, "SELECT A.Id, A.Tag, B.Id, B.Tag FROM A LEFT JOIN B ON (A.Id = B.AId AND A.Tag = 'X' AND B.Tag = 'Y') ORDER BY A.Id, B.Id");
        Assert.Equal(3, bothRows.Count);
        Assert.Equal(new object?[] { 1, "X", 10, "Y" }, bothRows[0]);
        Assert.Equal(new object?[] { 2, "X", null, null }, bothRows[1]);
        Assert.Equal(new object?[] { 5, "X", null, null }, bothRows[2]);

        // p19_par_groupby & p20_par_3tbl:
        List<object?[]> grpRows = ReadAll(db, "SELECT A.Tag, Count(*) AS Cnt FROM A LEFT JOIN B ON (A.Id = B.AId AND A.Tag = 'X') GROUP BY A.Tag ORDER BY A.Tag");
        Assert.Single(grpRows);
        Assert.Equal(new object?[] { "X", 3 }, grpRows[0]);

        List<object?[]> nested3 = ReadAll(db, "SELECT A.Id, B.Id, C.Id FROM (A LEFT JOIN B ON (A.Id = B.AId AND A.Tag = 'X')) LEFT JOIN C ON A.Id = C.AId ORDER BY A.Id, B.Id, C.Id");
        Assert.Equal(3, nested3.Count);
        Assert.Equal(new object?[] { 1, 10, 100 }, nested3[0]);
        Assert.Equal(new object?[] { 2, null, 700 }, nested3[1]);
        Assert.Equal(new object?[] { 5, 50, null }, nested3[2]);

        // p21_par_or: OR spans both sides -> 21 rows.
        Assert.Equal(21, ReadAll(db, "SELECT A.Id, B.Id FROM A LEFT JOIN B ON (A.Id = B.AId OR A.Tag = 'X') ORDER BY A.Id, B.Id").Count);
    }

    // =========================================================================
    // Deliverable 2: M1 GROUP BY / HAVING / Positional ORDER BY (r-q125)
    // =========================================================================

    [Fact]
    public void M1_GroupBy_Having_OrderBy_Match_RQ125_Ace16()
    {
        using WritableSqlFixture db = NewDb();
        Exec(db, "CREATE TABLE G (Id LONG PRIMARY KEY, Grp LONG, Name TEXT(20), Val LONG)");
        Exec(db, "CREATE TABLE G2 (Id LONG PRIMARY KEY, Val LONG)");
        Exec(db, "CREATE TABLE GBin (Id LONG PRIMARY KEY, Flag YESNO, B1 BINARY(4), B2 BINARY(4), U1 GUID, U2 GUID)");
        Exec(db, "INSERT INTO G VALUES (1, 1, 'Alpha', 10)");
        Exec(db, "INSERT INTO G VALUES (2, 1, 'Ant', -10)");
        Exec(db, "INSERT INTO G VALUES (3, 2, 'Beta', 20)");
        Exec(db, "INSERT INTO G VALUES (4, 2, 'Bear', 5)");
        Exec(db, "INSERT INTO G VALUES (5, 3, 'Gamma', Null)");
        Exec(db, "INSERT INTO G VALUES (6, 3, 'Goat', 15)");
        Exec(db, "INSERT INTO G2 VALUES (10, 100)");
        Exec(db, "INSERT INTO G2 VALUES (11, 200)");
        Exec(db, "INSERT INTO GBin VALUES (1, True, 0x01020304, 0x09090909, {guid {00000001-0000-0000-0000-000000000000}}, {guid {00000009-0000-0000-0000-000000000000}})");
        Exec(db, "INSERT INTO GBin VALUES (2, False, 0x05060708, 0x02030405, {guid {00000005-0000-0000-0000-000000000000}}, {guid {00000002-0000-0000-0000-000000000000}})");
        Exec(db, "INSERT INTO GBin VALUES (3, True, 0x01020304, 0x09090909, {guid {00000001-0000-0000-0000-000000000000}}, {guid {00000009-0000-0000-0000-000000000000}})");

        // g04_abs: GROUP BY Abs(Val) projects Double (Field.Type 7).
        List<object?[]> absRows = ReadAll(db, "SELECT Abs(Val) AS AV, Count(*) AS Cnt FROM G GROUP BY Abs(Val) ORDER BY Abs(Val)");
        Assert.Equal(5, absRows.Count);
        Assert.Equal(new object?[] { null, 1 }, absRows[0]);
        Assert.Equal(new object?[] { 5.0, 1 }, absRows[1]);
        Assert.Equal(new object?[] { 10.0, 2 }, absRows[2]);
        Assert.Equal(new object?[] { 15.0, 1 }, absRows[3]);
        Assert.Equal(new object?[] { 20.0, 1 }, absRows[4]);

        // g06_subq_key -> ACE 3075.
        AssertSelectAce(db, "SELECT Count(*) AS Cnt FROM G GROUP BY (SELECT Max(Val) FROM G2)", 3075);

        // g07_der_bool, g08_der_guid, g09_der_bin:
        List<object?[]> derBool = ReadAll(db, "SELECT d.Flag, Count(*) AS Cnt FROM (SELECT Flag FROM GBin) AS d GROUP BY d.Flag ORDER BY d.Flag");
        Assert.Equal(2, derBool.Count);
        Assert.Equal(new object?[] { (short)-1, 2 }, derBool[0]);
        Assert.Equal(new object?[] { (short)0, 1 }, derBool[1]);

        Assert.Equal(2, ReadAll(db, "SELECT d.U1, Count(*) AS Cnt FROM (SELECT U1 FROM GBin) AS d GROUP BY d.U1").Count);
        Assert.Equal(2, ReadAll(db, "SELECT d.B1, Count(*) AS Cnt FROM (SELECT B1 FROM GBin) AS d GROUP BY d.B1").Count);

        // g11_null_key: GROUP BY Null -> single group (Null, 6) with Field.Type 0.
        using (BoundSelect? nullPlan = BoundSelect.Prepare("SELECT Null AS N, Count(*) AS Cnt FROM G GROUP BY Null", db, out SqlFailure? nf))
        {
            Assert.Null(nf);
            Assert.Equal(0, nullPlan!.Columns[0].FieldType);
        }
        List<object?[]> nullKey = ReadAll(db, "SELECT Null AS N, Count(*) AS Cnt FROM G GROUP BY Null");
        Assert.Single(nullKey);
        Assert.Equal(new object?[] { null, 6 }, nullKey[0]);

        // h05_whr_havfld & h06_mix_fld_agg:
        Assert.Equal(new object?[] { 2 }, ReadAll(db, "SELECT Count(*) AS Cnt FROM G WHERE Grp <= 2 HAVING Val > 5")[0]);
        Assert.Equal(new object?[] { 3 }, ReadAll(db, "SELECT Count(*) AS Cnt FROM G HAVING Val > 5 AND Count(*) > 1")[0]);

        // o11_union_1p5 -> ACE 3351.
        AssertSelectAce(db, "SELECT Id, Val FROM G UNION SELECT Id, Val FROM G2 ORDER BY 1.5", 3351);

        // o15_bin_iif_pos & o16_gid_iif_pos:
        List<object?[]> binPos = ReadAll(db, "SELECT Id, IIf(Flag, B1, B2) AS Bx FROM GBin ORDER BY 2, 1");
        Assert.Equal([1, 3, 2], binPos.Select(r => (int)r[0]!).ToArray());
        List<object?[]> gidPos = ReadAll(db, "SELECT Id, IIf(Flag, U1, U2) AS Ux FROM GBin ORDER BY 2, 1");
        Assert.Equal([1, 3, 2], gidPos.Select(r => (int)r[0]!).ToArray());

        // o18_der_unali_c: unaliased derived table in comma FROM.
        List<object?[]> unaliased = ReadAll(db, "SELECT G2.Id FROM (SELECT Id FROM G WHERE Id <= 2), G2 ORDER BY G2.Id");
        Assert.Equal([10, 10, 11, 11], unaliased.Select(r => (int)r[0]!).ToArray());
    }

    // =========================================================================
    // Deliverable 3: M1 Action Subqueries & Joined/Derived UPDATE/DELETE (r-q125)
    // =========================================================================

    [Fact]
    public void M1_ActionSubqueries_And_JoinedDerivedDml_Match_RQ125_Ace16()
    {
        using WritableSqlFixture db = NewDb();
        Exec(db, "CREATE TABLE T (Id LONG PRIMARY KEY, Val LONG, Tag TEXT(10))");
        Exec(db, "CREATE TABLE SPk (RefId LONG PRIMARY KEY, Amt LONG, Flag LONG)");
        Exec(db, "CREATE TABLE S (Id LONG PRIMARY KEY, RefId LONG, Amt LONG, Flag LONG)");
        Exec(db, "INSERT INTO T VALUES (1, 10, 'a')");
        Exec(db, "INSERT INTO T VALUES (2, 20, 'b')");
        Exec(db, "INSERT INTO T VALUES (3, 30, 'c')");
        Exec(db, "INSERT INTO T VALUES (4, 40, 'd')");
        Exec(db, "INSERT INTO T VALUES (5, 50, 'e')");
        Exec(db, "INSERT INTO T VALUES (6, 60, 'f')");
        Exec(db, "INSERT INTO T VALUES (7, 70, 'g')");
        Exec(db, "INSERT INTO SPk VALUES (1, 100, 1)");
        Exec(db, "INSERT INTO SPk VALUES (2, 200, 1)");
        Exec(db, "INSERT INTO SPk VALUES (4, 400, 1)");
        Exec(db, "INSERT INTO SPk VALUES (6, 600, 1)");
        Exec(db, "INSERT INTO SPk VALUES (7, 700, 1)");
        Exec(db, "INSERT INTO S VALUES (101, 1, 111, 1)");
        Exec(db, "INSERT INTO S VALUES (102, 2, 222, 1)");
        Exec(db, "INSERT INTO S VALUES (103, 2, 250, 0)");
        Exec(db, "INSERT INTO S VALUES (106, 6, 666, 1)");

        // Action subqueries: INSERT VALUES / FROM-less SELECT -> 3067; UPDATE SET -> 3073; FROM-bearing INSERT SELECT -> OK.
        AssertActionAce(db, "INSERT INTO T (Id, Val, Tag) VALUES (99, (SELECT Max(Amt) FROM S), 'v1')", 3067);
        AssertActionAce(db, "INSERT INTO T (Id, Val, Tag) VALUES (98, 1 + (SELECT Max(Amt) FROM S), 'v2')", 3067);
        AssertActionAce(db, "INSERT INTO T (Id, Val, Tag) SELECT 97, (SELECT Max(Amt) FROM S), 'v3'", 3067);
        AssertActionAce(db, "UPDATE T SET Val = (SELECT Max(Amt) FROM S) WHERE Id = 1", 3073);
        AssertActionAce(db, "UPDATE T SET Val = 1 + (SELECT Max(Amt) FROM S) WHERE Id = 1", 3073);

        // u05: multi-table UPDATE with options = 0 (no dbFailOnError).
        ActionOutcome u05 = ActionExecutor.Execute("UPDATE T INNER JOIN SPk ON T.Id = SPk.RefId SET T.Val = T.Val + 1, SPk.Amt = SPk.Amt + 1 WHERE T.Id = 1", db, options: 0);
        Assert.True(u05.Succeeded, u05.Failure?.ToString());
        Assert.Equal(1, u05.RecordsAffected);
        Assert.Equal(11, (int)ReadAll(db, "SELECT Val FROM T WHERE Id = 1")[0][0]!);
        Assert.Equal(101, (int)ReadAll(db, "SELECT Amt FROM SPk WHERE RefId = 1")[0][0]!);

        // u06: UPDATE (SELECT Id, Val FROM T) AS d SET d.Val = 777 WHERE d.Id = 1.
        ActionOutcome u06 = ActionExecutor.Execute("UPDATE (SELECT Id, Val FROM T) AS d SET d.Val = 777 WHERE d.Id = 1", db, options: 128);
        Assert.True(u06.Succeeded, u06.Failure?.ToString());
        Assert.Equal(1, u06.RecordsAffected);
        Assert.Equal(777, (int)ReadAll(db, "SELECT Val FROM T WHERE Id = 1")[0][0]!);

        // u07, u08 (3073), u10 (SET derived column writes through to SPk):
        ActionOutcome u07 = ActionExecutor.Execute("UPDATE T INNER JOIN (SELECT RefId, Amt FROM SPk WHERE Flag = 1) AS d ON T.Id = d.RefId SET T.Val = d.Amt WHERE T.Id = 4", db, options: 128);
        Assert.True(u07.Succeeded, u07.Failure?.ToString());
        Assert.Equal(400, (int)ReadAll(db, "SELECT Val FROM T WHERE Id = 4")[0][0]!);

        AssertActionAce(db, "UPDATE T INNER JOIN (SELECT RefId, Max(Amt) AS MA FROM S GROUP BY RefId) AS d ON T.Id = d.RefId SET T.Val = d.MA", 3073);

        ActionOutcome u10 = ActionExecutor.Execute("UPDATE T INNER JOIN (SELECT RefId, Amt FROM SPk) AS d ON T.Id = d.RefId SET d.Amt = 888 WHERE T.Id = 2", db, options: 128);
        Assert.True(u10.Succeeded, u10.Failure?.ToString());
        Assert.Equal(888, (int)ReadAll(db, "SELECT Amt FROM SPk WHERE RefId = 2")[0][0]!);

        // Joined/derived DELETE (d01..d17):
        AssertActionAce(db, "DELETE * FROM T INNER JOIN SPk ON T.Id = SPk.RefId", 3128);
        AssertActionAce(db, "DELETE T.Id FROM T INNER JOIN SPk ON T.Id = SPk.RefId", 3128);
        AssertActionAce(db, "DELETE T.Id FROM (T INNER JOIN SPk ON T.Id = SPk.RefId)", 3128);
        AssertActionAce(db, "DELETE NoSuch.* FROM T INNER JOIN SPk ON T.Id = SPk.RefId", 3070);

        // d06: comma DELETE T.* FROM T, SPk.
        ActionOutcome d06 = ActionExecutor.Execute("DELETE T.* FROM T, SPk WHERE T.Id = SPk.RefId AND SPk.RefId = 7", db, options: 128);
        Assert.True(d06.Succeeded, d06.Failure?.ToString());
        Assert.Equal(1, d06.RecordsAffected);

        // d10: duplicate target match without dbFailOnError succeeds with RecordsAffected = 1.
        ActionOutcome d10 = ActionExecutor.Execute("DELETE T.* FROM T INNER JOIN S ON T.Id = S.RefId WHERE S.RefId = 2", db, options: 0);
        Assert.True(d10.Succeeded, d10.Failure?.ToString());
        Assert.Equal(1, d10.RecordsAffected);

        // d12: ungrouped derived subquery joined DELETE succeeds without DISTINCTROW.
        ActionOutcome d12 = ActionExecutor.Execute("DELETE T.* FROM T INNER JOIN (SELECT RefId FROM SPk WHERE RefId = 4) AS d ON T.Id = d.RefId", db, options: 128);
        Assert.True(d12.Succeeded, d12.Failure?.ToString());
        Assert.Equal(1, d12.RecordsAffected);

        // d14 -> 3086 without DISTINCTROW; d15 -> OK with DISTINCTROW.
        AssertActionAce(db, "DELETE T.* FROM T INNER JOIN (SELECT RefId, Max(Amt) AS MA FROM S GROUP BY RefId) AS d ON T.Id = d.RefId WHERE d.RefId = 6", 3086);
        ActionOutcome d15 = ActionExecutor.Execute("DELETE DISTINCTROW T.* FROM T INNER JOIN (SELECT RefId, Max(Amt) AS MA FROM S GROUP BY RefId) AS d ON T.Id = d.RefId WHERE d.RefId = 6", db, options: 128);
        Assert.True(d15.Succeeded, d15.Failure?.ToString());
        Assert.Equal(1, d15.RecordsAffected);

        // d16: DELETE SPk.* over LEFT JOIN where T(5) has no SPk match -> OK (RecordsAffected = 1, SPk unmodified).
        int spkBefore = ReadAll(db, "SELECT RefId FROM SPk").Count;
        ActionOutcome d16 = ActionExecutor.Execute("DELETE SPk.* FROM T LEFT JOIN SPk ON T.Id = SPk.RefId WHERE T.Id = 5", db, options: 128);
        Assert.True(d16.Succeeded, d16.Failure?.ToString());
        Assert.Equal(1, d16.RecordsAffected);
        Assert.Equal(spkBefore, ReadAll(db, "SELECT RefId FROM SPk").Count);

        // d17: DELETE T.* over LEFT JOIN deletes T(5).
        ActionOutcome d17 = ActionExecutor.Execute("DELETE T.* FROM T LEFT JOIN SPk ON T.Id = SPk.RefId WHERE T.Id = 5", db, options: 128);
        Assert.True(d17.Succeeded, d17.Failure?.ToString());
        Assert.Equal(1, d17.RecordsAffected);
    }

    // =========================================================================
    // Deliverables 4, 5, 6: M5 DomainEvaluator, ParameterMarkers, StoredDecimal
    // =========================================================================

    [Fact]
    public void M5_DomainFunctions_ParameterMarkers_And_StoredDecimalProjection_Match_RQ129_Ace16()
    {
        using WritableSqlFixture db = NewDb();
        Exec(db, "CREATE TABLE One (Id LONG PRIMARY KEY)");
        Exec(db, "INSERT INTO One VALUES (1)");
        ActionOutcome createTDom = ActionExecutor.Execute(
            "CREATE TABLE TDom (Id LONG PRIMARY KEY, Grp LONG, CLng LONG, CCur CURRENCY, CTxtNum TEXT(20), CTxt TEXT(20), CMemo MEMO, CGuid GUID, CBin BINARY(4), D2 DECIMAL(18,2), D4 DECIMAL(18,4))",
            db,
            options: 128,
            source: ActionErrorSource.Ado);
        Assert.True(createTDom.Succeeded, createTDom.Failure?.ToString());
        Exec(db, "INSERT INTO TDom VALUES (1, 2, 10, 10, '10', 'notnum1', 'memo-a', {guid {22222222-2222-2222-2222-222222222222}}, 0x02030405, 12.34, 1.2345)");
        Exec(db, "INSERT INTO TDom VALUES (2, 2, 20, 20, '20', 'notnum2', 'memo-b', {guid {33333333-3333-3333-3333-333333333333}}, 0x06070809, 22.34, 2.2345)");
        Exec(db, "INSERT INTO TDom VALUES (3, 2, Null, Null, Null, Null, Null, Null, Null, Null, Null)");

        // Deliverable 4: DStDev/DStDevP/DVar/DVarP on Currency, Decimal, numeric Text, non-numeric Text (3464), Memo (3115), GUID (3600), Binary (3464), aggregate expr (3095).
        Assert.Equal(25.0, (double)ReadAll(db, "SELECT DVarP('CCur', 'TDom', 'Grp = 2') FROM One")[0][0]!, 10);
        Assert.Equal(5.0, (double)ReadAll(db, "SELECT DStDevP('D2', 'TDom', 'Grp = 2') FROM One")[0][0]!, 10);
        Assert.Equal(50.0, (double)ReadAll(db, "SELECT DVar('CTxtNum', 'TDom', 'Grp = 2') FROM One")[0][0]!, 10);
        Assert.Equal(25.0, (double)ReadAll(db, "SELECT DVarP('CTxtNum', 'TDom', 'Grp = 2') FROM One")[0][0]!, 10);
        Assert.Equal("10", (string)ReadAll(db, "SELECT DFirst('CTxtNum', 'TDom', 'Grp = 2') FROM One")[0][0]!);
        Assert.Null(ReadAll(db, "SELECT DLast('CTxtNum', 'TDom', 'Grp = 2') FROM One")[0][0]);

        AssertSelectAce(db, "SELECT DStDev('CTxt', 'TDom', 'Grp = 2') FROM One", 3464);
        AssertSelectAce(db, "SELECT DStDev('CMemo', 'TDom', 'Grp = 2') FROM One", 3115);
        AssertSelectAce(db, "SELECT DVarP('CMemo', 'TDom', 'Grp = 2') FROM One", 3115);
        AssertSelectAce(db, "SELECT DStDev('CGuid', 'TDom', 'Grp = 2') FROM One", 3600);
        AssertSelectAce(db, "SELECT DVarP('CGuid', 'TDom', 'Grp = 2') FROM One", 3600);
        AssertSelectAce(db, "SELECT DStDev('CBin', 'TDom', 'Grp = 2') FROM One", 3464);
        AssertSelectAce(db, "SELECT DFirst('Sum(CLng)', 'TDom', 'Grp = 2') FROM One", 3095);
        AssertSelectAce(db, "SELECT DStDev('Sum(CLng)', 'TDom', 'Grp = 2') FROM One", 3095);

        // Deliverable 5: ParameterMarker contexts (multi @/:, subquery, UNION, ORDER BY, GROUP BY, crosstab @->3070 vs ?->3061, supplied values).
        AssertSelectAce(db, "SELECT Id FROM TDom WHERE CLng = @a AND Grp = @b", 3061);
        AssertSelectAce(db, "SELECT Id FROM TDom WHERE CLng = :a OR Grp = :b", 3061);
        AssertSelectAce(db, "SELECT Id FROM TDom WHERE Id IN (SELECT Id FROM TDom WHERE CLng = @p)", 3061);
        AssertSelectAce(db, "SELECT Id FROM TDom WHERE Id IN (SELECT Id FROM TDom WHERE CLng = ?)", 3061);
        AssertSelectAce(db, "SELECT Id FROM TDom ORDER BY ?", 3061);
        AssertSelectAce(db, "SELECT Count(Id) FROM TDom GROUP BY ?", 3061);
        AssertSelectAce(db, "TRANSFORM Count(Id) SELECT Grp FROM TDom WHERE CLng = @p GROUP BY Grp PIVOT Id", 3070);
        AssertSelectAce(db, "TRANSFORM Count(Id) SELECT Grp FROM TDom WHERE CLng = ? GROUP BY Grp PIVOT Id", 3061);

        NativeVariant p10 = new() { Vt = (ushort)VarType.I4, Int64 = 10 };
        NativeVariant p2 = new() { Vt = (ushort)VarType.I4, Int64 = 2 };
        Assert.Equal(10, (int)ReadAll(db, "SELECT @p AS V FROM One", parameters: [p10])[0][0]!);
        Assert.Equal(10, (int)ReadAll(db, "SELECT :p AS V FROM One", parameters: [p10])[0][0]!);
        Assert.Equal(10, (int)ReadAll(db, "SELECT ? AS V FROM One", parameters: [p10])[0][0]!);
        Assert.Equal(1, (int)ReadAll(db, "SELECT Id FROM TDom WHERE CLng = @a AND Grp = @b", parameters: [p10, p2])[0][0]!);
        Assert.Equal(1, (int)ReadAll(db, "SELECT Id FROM TDom WHERE Id IN (SELECT Id FROM TDom WHERE CLng = ?)", parameters: [p10])[0][0]!);

        // Deliverable 6: StoredDecimalArithmetic SQL projection & ADO Precision/Scale.
        using (BoundSelect? decPlan = BoundSelect.Prepare(
            "SELECT D2 + D4 AS A, D2 - D4 AS S, D2 * D4 AS M, D2 / D4 AS Q, D2 + CCur AS AC, D2 * CCur AS MC, D2 \\ D4 AS IDiv, D2 Mod D4 AS Md, D2 ^ D4 AS Pw FROM TDom WHERE Id = 1",
            db,
            out SqlFailure? df))
        {
            Assert.Null(df);
            Assert.Equal(20, decPlan!.Columns[0].FieldType);
            Assert.Equal((byte)20, decPlan.Columns[0].DecimalPrecision);
            Assert.Equal((byte)4, decPlan.Columns[0].DecimalScale);
            Assert.Equal(20, decPlan.Columns[1].FieldType);
            Assert.Equal(20, decPlan.Columns[2].FieldType);
            Assert.Equal(20, decPlan.Columns[3].FieldType);
            Assert.Equal(20, decPlan.Columns[4].FieldType);
            Assert.Equal(7, decPlan.Columns[5].FieldType); // D2 * CCur -> Double (7)
            Assert.Equal(4, decPlan.Columns[6].FieldType); // D2 \ D4 -> Long (4)
            Assert.Equal(4, decPlan.Columns[7].FieldType); // D2 Mod D4 -> Long (4)
            Assert.Equal(7, decPlan.Columns[8].FieldType); // D2 ^ D4 -> Double (7)
        }

        List<object?[]> decRow = ReadAll(db, "SELECT D2 + D4 AS A, D2 * CCur AS MC, VarType(D2 * CCur) AS VTM FROM TDom WHERE Id = 1");
        Assert.Equal(13.5745m, (decimal)decRow[0][0]!);
        Assert.Equal(123.4, (double)decRow[0][1]!, 10);
        Assert.Equal(14, (int)decRow[0][2]!); // inner VarType is Decimal (14) even though projected as Double (7)!
    }

    [Fact]
    public void WaveR2A_Gate4_Regressions_HavingPreFilter_DecimalMeta_BigInt_Identity_And_Actions()
    {
        using WritableSqlFixture db = NewDb();
        Exec(db, "CREATE TABLE T (Id LONG PRIMARY KEY, Val LONG, Tag TEXT(10))");
        Exec(db, "INSERT INTO T VALUES (1, 10, 'X')");
        Exec(db, "INSERT INTO T VALUES (2, 20, 'Y')");
        Exec(db, "INSERT INTO T VALUES (3, 30, 'X')");
        Exec(db, "CREATE TABLE B (Id LONG PRIMARY KEY, TId LONG, Amt LONG)");
        Exec(db, "INSERT INTO B VALUES (10, 1, 100)");
        Exec(db, "INSERT INTO B VALUES (20, 2, 200)");

        // (a) Indexed WHERE Id = 1 HAVING Val > 100 without GROUP BY -> Count(*) == 0 (NOT 1, skipWhereRecheck must not skip HavingPreFilter!).
        List<object?[]> idxHavEmpty = ReadAll(db, "SELECT Count(*) AS C FROM T WHERE Id = 1 HAVING Val > 100");
        Assert.Single(idxHavEmpty);
        Assert.Equal(0, (int)idxHavEmpty[0][0]!);

        List<object?[]> idxHavMatch = ReadAll(db, "SELECT Count(*) AS C FROM T WHERE Id = 1 HAVING Val > 5");
        Assert.Single(idxHavMatch);
        Assert.Equal(1, (int)idxHavMatch[0][0]!);

        // Verify WHERE subqueries are NOT duplicated when HavingPreFilter is bound.
        using (BoundSelect? subqPlan = BoundSelect.Prepare(
            "SELECT Count(*) AS C FROM T WHERE Id = 1 AND (SELECT Max(Amt) FROM B) > 0 HAVING Val > 100",
            db,
            out SqlFailure? subqFail))
        {
            Assert.Null(subqFail);
            Assert.NotNull(subqPlan);
            Assert.Single(subqPlan!.Subqueries);
            Assert.NotNull(subqPlan.Where);
            Assert.NotNull(subqPlan.HavingPreFilter);
        }

        // (b) Parameter-only HAVING [p] > 0 without GROUP BY stays post-aggregation (0 rows / EOF when [p] = -1).
        NativeVariant pNeg1 = new() { Vt = (ushort)VarType.I4, Int64 = -1 };
        NativeVariant pPos1 = new() { Vt = (ushort)VarType.I4, Int64 = 1 };
        Assert.Empty(ReadAll(db, "SELECT Count(*) AS C FROM T HAVING [p] > 0", parameters: [pNeg1]));
        Assert.Empty(ReadAll(db, "PARAMETERS [p] LONG; SELECT Count(*) AS C FROM T HAVING [p] > 0", parameters: [pNeg1]));
        List<object?[]> paramPos = ReadAll(db, "SELECT Count(*) AS C FROM T HAVING [p] > 0", parameters: [pPos1]);
        Assert.Single(paramPos);
        Assert.Equal(3, (int)paramPos[0][0]!);

        // (e) Mixed OR in HAVING without GROUP BY -> honest NotModelled.HavingField.
        using (BoundSelect? mixedOrPlan = BoundSelect.Prepare("SELECT Count(*) FROM T HAVING Val > 5 OR Count(*) > 1", db, out SqlFailure? mixedOrFail))
        {
            Assert.Null(mixedOrPlan);
            Assert.NotNull(mixedOrFail);
            Assert.True(mixedOrFail!.IsNotModelled);
            Assert.Equal("NotModelled.HavingField", mixedOrFail.NotModelled);
        }

        // (e2) Nested grouped derived UPDATE -> ACE 3073.
        AssertActionAce(
            db,
            "UPDATE T INNER JOIN (SELECT TId, MA FROM (SELECT TId, Max(Amt) AS MA FROM B GROUP BY TId) AS innerG) AS outerD ON T.Id = outerD.TId SET T.Val = outerD.MA",
            3073);

        // Joined UPDATE / DELETE with parenthesized outer-join preserved-side ON + WHERE -> ACE 3072 ("Invalid argument to function.").
        ActionOutcome updPresWhere = ActionExecutor.Execute(
            "UPDATE T LEFT JOIN B ON (T.Id = B.TId AND T.Tag = 'X') SET T.Val = 99 WHERE T.Id <= 2",
            db,
            options: 128);
        Assert.False(updPresWhere.Succeeded);
        Assert.NotNull(updPresWhere.Failure);
        Assert.False(updPresWhere.Failure!.IsNotModelled);
        Assert.Equal(3072, updPresWhere.Failure.Number);
        Assert.Equal("Invalid argument to function.", updPresWhere.Failure.Message);

        ActionOutcome delPresWhere = ActionExecutor.Execute(
            "DELETE T.* FROM T LEFT JOIN B ON (T.Id = B.TId AND T.Tag = 'X') WHERE T.Id <= 2",
            db,
            options: 128);
        Assert.False(delPresWhere.Succeeded);
        Assert.NotNull(delPresWhere.Failure);
        Assert.False(delPresWhere.Failure!.IsNotModelled);
        Assert.Equal(3072, delPresWhere.Failure.Number);
        Assert.Equal("Invalid argument to function.", delPresWhere.Failure.Message);

        // @@IDENTITY anywhere in expression -> NotModelled.IdentityQuery, while @@FOO -> ACE 3075.
        foreach (string idSql in new[] { "SELECT @@IDENTITY", "SELECT 1 + @@IDENTITY", "SELECT (@@IDENTITY)" })
        {
            using BoundSelect? idPlan = BoundSelect.Prepare(idSql, db, out SqlFailure? idFail);
            Assert.Null(idPlan);
            Assert.NotNull(idFail);
            Assert.True(idFail!.IsNotModelled, $"{idSql} should be NotModelled, got {idFail}");
            Assert.Equal("NotModelled.IdentityQuery", idFail.NotModelled);
        }
        AssertSelectAce(db, "SELECT @@FOO", 3075);
        AssertSelectAce(db, "SELECT 1 + @@FOO", 3075);

        // (c) & (d) Exact DecimalPrecision/DecimalScale and BigInt op StoredDecimal.
        ActionOutcome createDec = ActionExecutor.Execute(
            "CREATE TABLE TDec (Id LONG PRIMARY KEY, D2 DECIMAL(18,2), CCur CURRENCY, CDt DATETIME, CTxtNum TEXT(20), CLng LONG, CBig BIGINT)",
            db,
            options: 128,
            source: ActionErrorSource.Ado);
        Assert.True(createDec.Succeeded, createDec.Failure?.ToString());
        Exec(db, "INSERT INTO TDec VALUES (1, 12.50, 10, #2020-01-01#, '10', 5, 100)");

        using (BoundSelect? metaPlan = BoundSelect.Prepare(
            "SELECT D2 + CCur AS AddCur, D2 - CCur AS SubCur, D2 + CDt AS AddDt, D2 + CTxtNum AS AddTxt, D2 + CLng AS AddLng FROM TDec WHERE Id = 1",
            db,
            out SqlFailure? metaFail))
        {
            Assert.Null(metaFail);
            Assert.NotNull(metaPlan);
            // D2(18,2) + CCur -> Decimal(28, 4)
            Assert.Equal(20, metaPlan!.Columns[0].FieldType);
            Assert.Equal((byte)28, metaPlan.Columns[0].DecimalPrecision);
            Assert.Equal((byte)4, metaPlan.Columns[0].DecimalScale);
            // D2(18,2) - CCur -> Decimal(28, 4)
            Assert.Equal(20, metaPlan.Columns[1].FieldType);
            Assert.Equal((byte)28, metaPlan.Columns[1].DecimalPrecision);
            Assert.Equal((byte)4, metaPlan.Columns[1].DecimalScale);
            // D2(18,2) + CDt -> Decimal(28, 2)
            Assert.Equal(20, metaPlan.Columns[2].FieldType);
            Assert.Equal((byte)28, metaPlan.Columns[2].DecimalPrecision);
            Assert.Equal((byte)2, metaPlan.Columns[2].DecimalScale);
            // D2(18,2) + CTxtNum -> Decimal(28, 2)
            Assert.Equal(20, metaPlan.Columns[3].FieldType);
            Assert.Equal((byte)28, metaPlan.Columns[3].DecimalPrecision);
            Assert.Equal((byte)2, metaPlan.Columns[3].DecimalScale);
            // D2(18,2) + CLng -> preserves Decimal(18, 2)
            Assert.Equal(20, metaPlan.Columns[4].FieldType);
            Assert.Equal((byte)18, metaPlan.Columns[4].DecimalPrecision);
            Assert.Equal((byte)2, metaPlan.Columns[4].DecimalScale);
        }

        // (d) BigInt op StoredDecimal (bg_add, bg_sub, bg_mul, bg_div): FieldType == 16, VT_I8, inner VarType == 14.
        const string bigDecSql =
            "SELECT CBig + D2 AS bg_add, CBig - D2 AS bg_sub, CBig * D2 AS bg_mul, CBig / D2 AS bg_div, " +
            "VarType(CBig + D2) AS vt_add, VarType(CBig - D2) AS vt_sub, VarType(CBig * D2) AS vt_mul, VarType(CBig / D2) AS vt_div " +
            "FROM TDec WHERE Id = 1";
        using (BoundSelect? bgPlan = BoundSelect.Prepare(bigDecSql, db, out SqlFailure? bgBindFail))
        {
            Assert.Null(bgBindFail);
            Assert.NotNull(bgPlan);
            for (int c = 0; c < 4; c++)
            {
                Assert.Equal(16, bgPlan!.Columns[c].FieldType);
            }
            using SelectCursor? bgCur = SelectCursor.Open(bgPlan!, db, ResultKind.Snapshot, null, out SqlFailure? bgOpenFail);
            Assert.Null(bgOpenFail);
            Assert.NotNull(bgCur);
            Assert.False(bgCur!.Eof);
            for (int c = 0; c < 4; c++)
            {
                Assert.True(bgCur.Read(c, out NativeVariant v, out SqlFailure? rf), $"col {c}: {rf}");
                Assert.Equal((ushort)VarType.I8, v.Vt);
            }
            for (int c = 4; c < 8; c++)
            {
                Assert.True(bgCur.Read(c, out NativeVariant vt, out SqlFailure? rf), $"col {c}: {rf}");
                Assert.Equal(14, (int)vt.Int64);
            }
        }
    }
}
