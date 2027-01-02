using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 138 Track 2 SQL tests backed by sealed ACE 16 records in <c>evidence/r-q82-ready-gate/</c>:
/// <list type="bullet">
/// <item><c>BUG-HRV-111</c> (<c>R-EXPR-1</c>, <c>R-SQL-1</c>, <c>R-CURSOR-1</c>): Jet/Access boolean literals
/// <c>Yes</c>/<c>No</c>/<c>On</c>/<c>Off</c> in <c>WHERE</c>, <c>SELECT</c> projections, and column-shadowing
/// (<c>SELECT Yes, No, [Yes], [No] FROM Shadow</c>), plus <c>JOIN ... ON</c> / <c>T.On</c> / <c>T.Yes</c>
/// non-regression (<c>evidence/r-q82-ready-gate/yes-no-on-off-boolean-literals-accdb</c>, <c>ffb0ab8a4c.a1</c>).</item>
/// <item><c>BUG-HRV-126</c> &amp; <c>BUG-HRV-131</c> (<c>R-SQL-1</c>, <c>R-EXPR-1</c>): row-level arithmetic
/// (<c>1 - Double</c>, <c>Double - 1</c>, <c>Single - 1</c>, <c>Short - 1</c>, <c>Long +/- Long</c>,
/// <c>Price/Fee * (1 - Discount)</c>) and grouped <c>Sum(...)</c> over arithmetic with <c>Null</c> propagation
/// (<c>evidence/r-q82-ready-gate/sql-arith-long-double-sub-and-sum-diff-accdb</c>, <c>1361c6c8ec.a1</c>).</item>
/// </list>
/// </summary>
public sealed class Wave138YesNoAndArithSumTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";

    [Fact]
    public void BUG_HRV_111_Yes_No_On_Off_literals_and_column_shadowing_match_ffb0ab8a4c()
    {
        // evidence/r-q82-ready-gate/yes-no-on-off-boolean-literals-accdb (ffb0ab8a4c.a1 calls 4-37).
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute(
            "CREATE TABLE Products (ProductID LONG CONSTRAINT PK_Products PRIMARY KEY, ProductName TEXT(40), Discontinued YESNO)",
            db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute(
            "INSERT INTO Products (ProductID, ProductName, Discontinued) VALUES (1, 'Chai', False)",
            db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute(
            "INSERT INTO Products (ProductID, ProductName, Discontinued) VALUES (2, 'Chang', True)",
            db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute(
            "INSERT INTO Products (ProductID, ProductName, Discontinued) VALUES (3, 'Aniseed Syrup', False)",
            db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute(
            "CREATE TABLE Shadow (ID LONG CONSTRAINT PK_Shadow PRIMARY KEY, [Yes] LONG, [No] LONG)",
            db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute(
            "INSERT INTO Shadow (ID, [Yes], [No]) VALUES (1, 10, 20)",
            db, options: 128).Succeeded);

        // rsA (calls 10-14): Northwind Current Product List shape with Discontinued = No.
        List<Cell[]> rsA = ReadAllRows(
            db,
            "SELECT [Product List].ProductID, [Product List].ProductName FROM Products AS [Product List] WHERE ((([Product List].Discontinued)=No)) ORDER BY [Product List].ProductName",
            out IReadOnlyList<ResultColumn> colsA);
        Assert.Equal(["ProductID", "ProductName"], colsA.Select(static c => c.Name).ToArray());
        Assert.Equal([4, 10], colsA.Select(static c => c.FieldType!.Value).ToArray());
        Assert.Equal([4, 40], colsA.Select(static c => c.Size!.Value).ToArray());
        Assert.Equal(2, rsA.Count);
        Assert.Equal((VarType.I4, 3), (rsA[0][0].Vt, rsA[0][0].I4));
        Assert.Equal((VarType.Bstr, "Aniseed Syrup"), (rsA[0][1].Vt, rsA[0][1].Text));
        Assert.Equal((VarType.I4, 1), (rsA[1][0].Vt, rsA[1][0].I4));
        Assert.Equal((VarType.Bstr, "Chai"), (rsA[1][1].Vt, rsA[1][1].Text));

        // rsB1 (calls 17-18): Discontinued = Yes.
        List<Cell[]> rsB1 = ReadAllRows(
            db,
            "SELECT ProductID, ProductName FROM Products WHERE Discontinued = Yes ORDER BY ProductID",
            out _);
        Assert.Single(rsB1);
        Assert.Equal((VarType.I4, 2), (rsB1[0][0].Vt, rsB1[0][0].I4));
        Assert.Equal((VarType.Bstr, "Chang"), (rsB1[0][1].Vt, rsB1[0][1].Text));

        // rsB2 (calls 21-22): Discontinued = On.
        List<Cell[]> rsB2 = ReadAllRows(
            db,
            "SELECT ProductID, ProductName FROM Products WHERE Discontinued = On ORDER BY ProductID",
            out _);
        Assert.Single(rsB2);
        Assert.Equal((VarType.I4, 2), (rsB2[0][0].Vt, rsB2[0][0].I4));
        Assert.Equal((VarType.Bstr, "Chang"), (rsB2[0][1].Vt, rsB2[0][1].Text));

        // rsB3 (calls 25-26): Discontinued = Off.
        List<Cell[]> rsB3 = ReadAllRows(
            db,
            "SELECT ProductID, ProductName FROM Products WHERE Discontinued = Off ORDER BY ProductID",
            out _);
        Assert.Equal(2, rsB3.Count);
        Assert.Equal((VarType.I4, 1), (rsB3[0][0].Vt, rsB3[0][0].I4));
        Assert.Equal((VarType.Bstr, "Chai"), (rsB3[0][1].Vt, rsB3[0][1].Text));
        Assert.Equal((VarType.I4, 3), (rsB3[1][0].Vt, rsB3[1][0].I4));
        Assert.Equal((VarType.Bstr, "Aniseed Syrup"), (rsB3[1][1].Vt, rsB3[1][1].Text));

        // rsC (calls 29-31): SELECT Yes AS Y, No AS N, On AS O1, Off AS O0, True AS T, False AS F.
        List<Cell[]> rsC = ReadAllRows(
            db,
            "SELECT Yes AS Y, No AS N, On AS O1, Off AS O0, True AS T, False AS F FROM Products WHERE ProductID = 1",
            out IReadOnlyList<ResultColumn> colsC);
        Assert.Single(rsC);
        Assert.Equal(["Y", "N", "O1", "O0", "T", "F"], colsC.Select(static c => c.Name).ToArray());
        Assert.Equal([3, 3, 3, 3, 3, 3], colsC.Select(static c => c.FieldType!.Value).ToArray());
        Assert.All(colsC, static c => Assert.Equal(ColumnTypeRule.Bound, c.TypeRule));
        Assert.Equal((VarType.I2, (short)-1), (rsC[0][0].Vt, rsC[0][0].I2));
        Assert.Equal((VarType.I2, (short)0), (rsC[0][1].Vt, rsC[0][1].I2));
        Assert.Equal((VarType.I2, (short)-1), (rsC[0][2].Vt, rsC[0][2].I2));
        Assert.Equal((VarType.I2, (short)0), (rsC[0][3].Vt, rsC[0][3].I2));
        Assert.Equal((VarType.I2, (short)-1), (rsC[0][4].Vt, rsC[0][4].I2));
        Assert.Equal((VarType.I2, (short)0), (rsC[0][5].Vt, rsC[0][5].I2));

        // rsD (calls 35-37): column-shadowing discriminator SELECT Yes, No, [Yes], [No] FROM Shadow WHERE ID = 1.
        List<Cell[]> rsD = ReadAllRows(
            db,
            "SELECT Yes, No, [Yes], [No] FROM Shadow WHERE ID = 1",
            out IReadOnlyList<ResultColumn> colsD);
        Assert.Single(rsD);
        Assert.Equal(["Expr1000", "Expr1001", "Yes", "No"], colsD.Select(static c => c.Name).ToArray());
        Assert.Equal([3, 3, 4, 4], colsD.Select(static c => c.FieldType!.Value).ToArray());
        Assert.Equal(4, colsD[2].Size);
        Assert.Equal(4, colsD[3].Size);
        Assert.Equal((VarType.I2, (short)-1), (rsD[0][0].Vt, rsD[0][0].I2));
        Assert.Equal((VarType.I2, (short)0), (rsD[0][1].Vt, rsD[0][1].I2));
        Assert.Equal((VarType.I4, 10), (rsD[0][2].Vt, rsD[0][2].I4));
        Assert.Equal((VarType.I4, 20), (rsD[0][3].Vt, rsD[0][3].I4));
    }

    [Fact]
    public void Join_ON_qualified_T_On_T_Yes_DDL_ON_and_QueryDef_identifier_guards_do_not_regress()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute(
            "CREATE TABLE Parent (ID LONG CONSTRAINT PK_Parent PRIMARY KEY, [On] LONG, [Yes] LONG, Flag YESNO)",
            db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute(
            "CREATE TABLE Child (CID LONG CONSTRAINT PK_Child PRIMARY KEY, PID LONG, Active YESNO)",
            db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute(
            "CREATE INDEX IX_Child_PID ON Child (PID)",
            db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute(
            "INSERT INTO Parent (ID, [On], [Yes], Flag) VALUES (1, 100, 200, True)",
            db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute(
            "INSERT INTO Parent (ID, [On], [Yes], Flag) VALUES (2, 300, 400, False)",
            db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute(
            "INSERT INTO Child (CID, PID, Active) VALUES (10, 1, True)",
            db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute(
            "INSERT INTO Child (CID, PID, Active) VALUES (20, 2, False)",
            db, options: 128).Succeeded);

        // INNER JOIN ... ON with qualified Parent.On, Parent.Yes, bracketed [On], and ON boolean literal in WHERE predicate.
        List<Cell[]> joined = ReadAllRows(
            db,
            "SELECT Parent.ID, Parent.On AS QualOn, Parent.Yes, [On], Child.CID FROM Parent INNER JOIN Child ON Parent.ID = Child.PID WHERE Child.Active = On ORDER BY Parent.ID",
            out IReadOnlyList<ResultColumn> jCols);
        Assert.Single(joined);
        Assert.Equal(["ID", "QualOn", "Yes", "On", "CID"], jCols.Select(static c => c.Name).ToArray());
        Assert.Equal((VarType.I4, 1), (joined[0][0].Vt, joined[0][0].I4));
        Assert.Equal((VarType.I4, 100), (joined[0][1].Vt, joined[0][1].I4));
        Assert.Equal((VarType.I4, 200), (joined[0][2].Vt, joined[0][2].I4));
        Assert.Equal((VarType.I4, 100), (joined[0][3].Vt, joined[0][3].I4));
        Assert.Equal((VarType.I4, 10), (joined[0][4].Vt, joined[0][4].I4));

        // Duplicate ON after JOIN condition still fails 3075 (r-sql-13b/join-keyword-forms call 95).
        using (BoundSelect? dupOn = BoundSelect.Prepare(
            "SELECT Parent.ID FROM Parent INNER JOIN Child ON Parent.ID = Child.PID ON Parent.ID = 1",
            db, out SqlFailure? dupFail))
        {
            Assert.Null(dupOn);
            Assert.NotNull(dupFail);
            Assert.Equal(SqlPhase.Parse, dupFail!.Phase);
            Assert.Equal(3075, dupFail.Number);
        }

        // Unbracketed AS On still fails 3141 (r-q25-nz-3141/alias-clause-words), while AS [On] succeeds.
        using (BoundSelect? badAlias = BoundSelect.Prepare("SELECT 1 AS On FROM Parent", db, out SqlFailure? aliasFail))
        {
            Assert.Null(badAlias);
            Assert.NotNull(aliasFail);
            Assert.Equal(SqlPhase.Parse, aliasFail!.Phase);
            Assert.Equal(3141, aliasFail.Number);
        }

        List<Cell[]> goodAlias = ReadAllRows(db, "SELECT 1 AS [On] FROM Parent WHERE ID = 1", out IReadOnlyList<ResultColumn> goodCols);
        Assert.Single(goodAlias);
        Assert.Equal("On", goodCols[0].Name);
        Assert.Equal((VarType.I4, 1), (goodAlias[0][0].Vt, goodAlias[0][0].I4));

        // QueryDefinitionCompiler keeps unbracketed Yes/No/Off identifiers refused as NotModelled.QueryDefDelimitedIdentifier
        // so CreateQueryDef cannot drop brackets and turn a column/alias name into a boolean literal on re-parse.
        QueryDefinitionCompilation qdef = QueryDefinitionCompiler.Compile("SELECT 1 AS Yes FROM Parent");
        Assert.False(qdef.Succeeded);
        Assert.Equal("NotModelled.QueryDefDelimitedIdentifier", qdef.Failure?.NotModelled);
    }

    [Fact]
    public void BUG_HRV_126_and_131_Row_level_arithmetic_and_grouped_Sum_match_1361c6c8ec()
    {
        // evidence/r-q82-ready-gate/sql-arith-long-double-sub-and-sum-diff-accdb (1361c6c8ec.a1 calls 4-27).
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute(
            "CREATE TABLE LineItems (ID LONG CONSTRAINT PK_LineItems PRIMARY KEY, Grp TEXT(10), Price DOUBLE, Discount DOUBLE, Qty LONG, Cost LONG, Fee CURRENCY, SShort SHORT, SSingle SINGLE)",
            db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute(
            "INSERT INTO LineItems (ID, Grp, Price, Discount, Qty, Cost, Fee, SShort, SSingle) VALUES (1, 'A', 100.0, 0.1, 10, 4, 25.50, 5, 2.5)",
            db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute(
            "INSERT INTO LineItems (ID, Grp, Price, Discount, Qty, Cost, Fee, SShort, SSingle) VALUES (2, 'A', 200.0, 0.25, 20, 7, 40.00, 8, 3.5)",
            db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute(
            "INSERT INTO LineItems (ID, Grp, Price, Discount, Qty, Cost, Fee, SShort, SSingle) VALUES (3, 'B', 150.0, Null, 15, Null, 10.25, 3, 1.5)",
            db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute(
            "INSERT INTO LineItems (ID, Grp, Price, Discount, Qty, Cost, Fee, SShort, SSingle) VALUES (4, 'B', 50.0, 0.2, 5, 2, 12.00, 4, 4.0)",
            db, options: 128).Succeeded);

        // rsA (calls 9-13): grouped Sum(Price * (1 - Discount)), Sum(1 - Discount), Sum(Qty - Cost), Sum(Qty + Cost).
        List<Cell[]> rsA = ReadAllRows(
            db,
            "SELECT Grp, Sum(Price * (1 - Discount)) AS Rev, Sum(1 - Discount) AS SumOneMinusDisc, Sum(Qty - Cost) AS SumLongDiff, Sum(Qty + Cost) AS SumLongAdd FROM LineItems GROUP BY Grp ORDER BY Grp",
            out IReadOnlyList<ResultColumn> colsA);
        Assert.Equal(["Grp", "Rev", "SumOneMinusDisc", "SumLongDiff", "SumLongAdd"], colsA.Select(static c => c.Name).ToArray());
        Assert.Equal([10, 7, 7, 7, 7], colsA.Select(static c => c.FieldType!.Value).ToArray());
        Assert.Equal([10, 8, 8, 8, 8], colsA.Select(static c => c.Size!.Value).ToArray());
        Assert.Equal(2, rsA.Count);
        Assert.Equal((VarType.Bstr, "A"), (rsA[0][0].Vt, rsA[0][0].Text));
        Assert.Equal((VarType.R8, 240.0), (rsA[0][1].Vt, rsA[0][1].R8));
        Assert.Equal((VarType.R8, 1.65), (rsA[0][2].Vt, rsA[0][2].R8));
        Assert.Equal((VarType.R8, 19.0), (rsA[0][3].Vt, rsA[0][3].R8));
        Assert.Equal((VarType.R8, 41.0), (rsA[0][4].Vt, rsA[0][4].R8));
        Assert.Equal((VarType.Bstr, "B"), (rsA[1][0].Vt, rsA[1][0].Text));
        Assert.Equal((VarType.R8, 40.0), (rsA[1][1].Vt, rsA[1][1].R8));
        Assert.Equal((VarType.R8, 0.8), (rsA[1][2].Vt, rsA[1][2].R8));
        Assert.Equal((VarType.R8, 3.0), (rsA[1][3].Vt, rsA[1][3].R8));
        Assert.Equal((VarType.R8, 7.0), (rsA[1][4].Vt, rsA[1][4].R8));

        // rsB (calls 16-20): row-level arithmetic with Null propagation.
        List<Cell[]> rsB = ReadAllRows(
            db,
            "SELECT ID, 1 - Discount AS OneMinusD, Discount - 1 AS DMinusOne, Qty - Cost AS LngDiff, Qty + Cost AS LngAdd, Price * (1 - Discount) AS RowRev, Fee * (1 - Discount) AS CurRev, SShort - 1 AS ShDiff, SSingle - 1 AS SngDiff FROM LineItems ORDER BY ID",
            out IReadOnlyList<ResultColumn> colsB);
        Assert.Equal(["ID", "OneMinusD", "DMinusOne", "LngDiff", "LngAdd", "RowRev", "CurRev", "ShDiff", "SngDiff"], colsB.Select(static c => c.Name).ToArray());
        Assert.Equal([4, 7, 7, 4, 4, 7, 7, 4, 7], colsB.Select(static c => c.FieldType!.Value).ToArray());
        Assert.All(colsB, static c => Assert.Equal(ColumnTypeRule.Bound, c.TypeRule));
        Assert.Equal(4, rsB.Count);

        // Row 0 (ID = 1)
        Assert.Equal((VarType.I4, 1), (rsB[0][0].Vt, rsB[0][0].I4));
        Assert.Equal((VarType.R8, 0.9), (rsB[0][1].Vt, rsB[0][1].R8));
        Assert.Equal((VarType.R8, -0.9), (rsB[0][2].Vt, rsB[0][2].R8));
        Assert.Equal((VarType.I4, 6), (rsB[0][3].Vt, rsB[0][3].I4));
        Assert.Equal((VarType.I4, 14), (rsB[0][4].Vt, rsB[0][4].I4));
        Assert.Equal((VarType.R8, 90.0), (rsB[0][5].Vt, rsB[0][5].R8));
        Assert.Equal((VarType.R8, 22.95), (rsB[0][6].Vt, rsB[0][6].R8));
        Assert.Equal((VarType.I4, 4), (rsB[0][7].Vt, rsB[0][7].I4));
        Assert.Equal((VarType.R8, 1.5), (rsB[0][8].Vt, rsB[0][8].R8));

        // Row 1 (ID = 2)
        Assert.Equal((VarType.I4, 2), (rsB[1][0].Vt, rsB[1][0].I4));
        Assert.Equal((VarType.R8, 0.75), (rsB[1][1].Vt, rsB[1][1].R8));
        Assert.Equal((VarType.R8, -0.75), (rsB[1][2].Vt, rsB[1][2].R8));
        Assert.Equal((VarType.I4, 13), (rsB[1][3].Vt, rsB[1][3].I4));
        Assert.Equal((VarType.I4, 27), (rsB[1][4].Vt, rsB[1][4].I4));
        Assert.Equal((VarType.R8, 150.0), (rsB[1][5].Vt, rsB[1][5].R8));
        Assert.Equal((VarType.R8, 30.0), (rsB[1][6].Vt, rsB[1][6].R8));
        Assert.Equal((VarType.I4, 7), (rsB[1][7].Vt, rsB[1][7].I4));
        Assert.Equal((VarType.R8, 2.5), (rsB[1][8].Vt, rsB[1][8].R8));

        // Row 2 (ID = 3): Null Discount and Null Cost propagate VT_NULL cleanly.
        Assert.Equal((VarType.I4, 3), (rsB[2][0].Vt, rsB[2][0].I4));
        Assert.Equal(VarType.Null, rsB[2][1].Vt);
        Assert.Equal(VarType.Null, rsB[2][2].Vt);
        Assert.Equal(VarType.Null, rsB[2][3].Vt);
        Assert.Equal(VarType.Null, rsB[2][4].Vt);
        Assert.Equal(VarType.Null, rsB[2][5].Vt);
        Assert.Equal(VarType.Null, rsB[2][6].Vt);
        Assert.Equal((VarType.I4, 2), (rsB[2][7].Vt, rsB[2][7].I4));
        Assert.Equal((VarType.R8, 0.5), (rsB[2][8].Vt, rsB[2][8].R8));

        // Row 3 (ID = 4): exact IEEE 754 double 9.600000000000001 for Fee * (1 - Discount).
        Assert.Equal((VarType.I4, 4), (rsB[3][0].Vt, rsB[3][0].I4));
        Assert.Equal((VarType.R8, 0.8), (rsB[3][1].Vt, rsB[3][1].R8));
        Assert.Equal((VarType.R8, -0.8), (rsB[3][2].Vt, rsB[3][2].R8));
        Assert.Equal((VarType.I4, 3), (rsB[3][3].Vt, rsB[3][3].I4));
        Assert.Equal((VarType.I4, 7), (rsB[3][4].Vt, rsB[3][4].I4));
        Assert.Equal((VarType.R8, 40.0), (rsB[3][5].Vt, rsB[3][5].R8));
        Assert.Equal((VarType.R8, 9.600000000000001), (rsB[3][6].Vt, rsB[3][6].R8));
        Assert.Equal((VarType.I4, 3), (rsB[3][7].Vt, rsB[3][7].I4));
        Assert.Equal((VarType.R8, 3.0), (rsB[3][8].Vt, rsB[3][8].R8));

        // rsC (calls 23-27): grouped Sum(SShort - 1), Sum(SSingle - 1), Sum(Fee * (1 - Discount)).
        List<Cell[]> rsC = ReadAllRows(
            db,
            "SELECT Grp, Sum(SShort - 1) AS SumShDiff, Sum(SSingle - 1) AS SumSngDiff, Sum(Fee * (1 - Discount)) AS SumCurRev FROM LineItems GROUP BY Grp ORDER BY Grp",
            out IReadOnlyList<ResultColumn> colsC);
        Assert.Equal(["Grp", "SumShDiff", "SumSngDiff", "SumCurRev"], colsC.Select(static c => c.Name).ToArray());
        Assert.Equal([10, 7, 7, 7], colsC.Select(static c => c.FieldType!.Value).ToArray());
        Assert.Equal([10, 8, 8, 8], colsC.Select(static c => c.Size!.Value).ToArray());
        Assert.Equal(2, rsC.Count);
        Assert.Equal((VarType.Bstr, "A"), (rsC[0][0].Vt, rsC[0][0].Text));
        Assert.Equal((VarType.R8, 11.0), (rsC[0][1].Vt, rsC[0][1].R8));
        Assert.Equal((VarType.R8, 4.0), (rsC[0][2].Vt, rsC[0][2].R8));
        Assert.Equal((VarType.R8, 52.95), (rsC[0][3].Vt, rsC[0][3].R8));
        Assert.Equal((VarType.Bstr, "B"), (rsC[1][0].Vt, rsC[1][0].Text));
        Assert.Equal((VarType.R8, 5.0), (rsC[1][1].Vt, rsC[1][1].R8));
        Assert.Equal((VarType.R8, 3.5), (rsC[1][2].Vt, rsC[1][2].R8));
        Assert.Equal((VarType.R8, 9.600000000000001), (rsC[1][3].Vt, rsC[1][3].R8));
    }

    [Theory]
    [InlineData("SELECT 1 - SShort AS v FROM LineItems")]
    [InlineData("SELECT 1 - SSingle AS v FROM LineItems")]
    [InlineData("SELECT 1 - Qty AS v FROM LineItems")]
    [InlineData("SELECT Qty - Discount AS v FROM LineItems")]
    [InlineData("SELECT Discount - Qty AS v FROM LineItems")]
    [InlineData("SELECT Fee - 1 AS v FROM LineItems")]
    [InlineData("SELECT Fee - Discount AS v FROM LineItems")]
    [InlineData("SELECT SSingle - SSingle AS v FROM LineItems")]
    [InlineData("SELECT SShort - Qty AS v FROM LineItems")]
    public void Unrecorded_subtraction_pairs_stay_NotModelled_ExpressionFieldType(string sql)
    {
        using var db = CreateLineItemsFixture();
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        Assert.NotNull(plan);
        ResultColumn col = Assert.Single(plan!.Columns);
        Assert.Null(col.FieldType);
        Assert.Equal(ColumnTypeRule.NotModelled, col.TypeRule);
        Assert.Equal("NotModelled.ExpressionFieldType", col.TypeOpen);
    }

    [Theory]
    [InlineData("SELECT Sum(1 - SShort) AS v FROM LineItems")]
    [InlineData("SELECT Sum(1 - SSingle) AS v FROM LineItems")]
    [InlineData("SELECT Sum(1 - Qty) AS v FROM LineItems")]
    [InlineData("SELECT Sum(Fee - 1) AS v FROM LineItems")]
    public void Unrecorded_aggregates_over_arithmetic_stay_NotModelled_AggregateArgumentType(string sql)
    {
        using var db = CreateLineItemsFixture();
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(plan);
        Assert.NotNull(bindFail);
        Assert.Equal("NotModelled.AggregateArgumentType", bindFail!.NotModelled);
    }

    [Theory]
    [InlineData("SELECT First(1 - Discount) AS v FROM LineItems", 7)]
    [InlineData("SELECT Last(SShort - 1) AS v FROM LineItems", 4)]
    [InlineData("SELECT Var(1 - Discount) AS v FROM LineItems", 7)]
    [InlineData("SELECT StDev(SShort - 1) AS v FROM LineItems", 7)]
    public void R_q126_expression_aggregates_bind_with_unified_static_type(string sql, int expectedType)
    {
        // evidence/r-q126-order-agg-union/agg-mixed-and-edge-types-{accdb,mdb} (a47..a49).
        using var db = CreateLineItemsFixture();
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        Assert.Equal(expectedType, plan!.Columns[0].FieldType);
    }

    private static WritableSqlFixture CreateLineItemsFixture()
    {
        var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute(
            "CREATE TABLE LineItems (ID LONG CONSTRAINT PK_LineItems PRIMARY KEY, Grp TEXT(10), Price DOUBLE, Discount DOUBLE, Qty LONG, Cost LONG, Fee CURRENCY, SShort SHORT, SSingle SINGLE)",
            db, options: 128).Succeeded);
        return db;
    }

    private readonly record struct Cell(VarType Vt, short I2, int I4, double R8, string? Text);

    private static List<Cell[]> ReadAllRows(ISqlDatabase db, string sql, out IReadOnlyList<ResultColumn> columns)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        Assert.NotNull(plan);
        columns = [.. plan!.Columns];
        using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? openFail);
        Assert.Null(openFail);
        Assert.NotNull(cur);

        var rows = new List<Cell[]>();
        while (!cur!.Eof)
        {
            var row = new Cell[columns.Count];
            for (int i = 0; i < columns.Count; i++)
            {
                Assert.True(cur.Read(i, out NativeVariant v, out SqlFailure? readFail), readFail?.ToString());
                VarType vt = (VarType)v.Vt;
                row[i] = vt switch
                {
                    VarType.Null => new Cell(VarType.Null, 0, 0, 0, null),
                    VarType.I2 => new Cell(VarType.I2, (short)v.Int64, 0, 0, null),
                    VarType.I4 => new Cell(VarType.I4, 0, (int)v.Int64, 0, null),
                    VarType.R8 => new Cell(VarType.R8, 0, 0, v.Double, null),
                    VarType.Bstr => new Cell(VarType.Bstr, 0, 0, 0, new string(Bstrs.Chars(v.Pointer))),
                    _ => throw new InvalidOperationException($"Unexpected VarType {vt} at column {i} ({columns[i].Name})."),
                };
            }
            rows.Add(row);
            cur.MoveNext();
        }
        return rows;
    }
}
