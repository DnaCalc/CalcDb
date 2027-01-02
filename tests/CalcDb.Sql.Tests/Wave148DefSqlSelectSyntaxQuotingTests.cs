using CalcDb.Expressions;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 148 Track 1 SQL parser/binder/cursor unit &amp; negative-boundary tests (<c>R-SQL-1</c>, <c>W-06/parser-binder-scan</c>)
/// grounded in 5 sealed ACE 16 records:
/// <list type="bullet">
///   <item><c>evidence/r-def-expr-sql/sql-foreign-identifier-quoting</c> (<c>3c65830983.a1</c>)</item>
///   <item><c>evidence/r-def-expr-sql/sql-nonstandard-clauses-select</c> (<c>995228bf04.a1</c>)</item>
///   <item><c>evidence/r-def-expr-sql/sql-select-modifier-order</c> (<c>91a29d217e.a1</c>)</item>
///   <item><c>evidence/r-def-expr-sql/sql-text-framing-forms</c> (<c>851f4c3811.a1</c>)</item>
///   <item><c>evidence/r-def-expr-sql/str-group-distinct-order-union</c> (<c>1b97fd21ef.a1</c>)</item>
/// </list>
/// </summary>
public sealed unsafe class Wave148DefSqlSelectSyntaxQuotingTests
{
    private const string DefExprSqlMainSha = "c654a4d6142d98748ef099461d0ee4b116a784449653052206edad0c65910b70"; // r-def-expr-sql-main.accdb

    [Fact]
    public void Foreign_identifier_quoting_rules_and_negative_boundaries_match_3c65830983()
    {
        var db = new SqlFixture(DefExprSqlMainSha);

        // Calls 21, 28, 35: FROM "Dm" / 'Dm' -> 3450; FROM #Dm# -> 3131.
        AssertAceFailure(db, "SELECT ID FROM \"Dm\"", 3450, SqlParser.IncompleteQueryClause);
        AssertAceFailure(db, "SELECT ID FROM 'Dm'", 3450, SqlParser.IncompleteQueryClause);
        AssertAceFailure(db, "SELECT ID FROM #Dm#", 3131, SqlParser.FromSyntaxError);

        // Calls 42, 49, 63, 70, 77, 84: single foreign parameter markers (@ID, :ID, ?, @p, :p) -> 3061 Expected 1.
        foreach (string sql in new[]
        {
            "SELECT @ID FROM Dm",
            "SELECT :ID FROM Dm",
            "SELECT ? FROM One",
            "SELECT ID FROM Dm WHERE ID = ?",
            "SELECT ID FROM Dm WHERE ID = @p",
            "SELECT ID FROM Dm WHERE ID = :p",
        })
        {
            AssertAceFailure(db, sql, 3061, "Too few parameters. Expected 1.");
        }

        // evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb (3ecc609562.a1 calls 201, 317):
        // multiple positional '?' markers bind as distinct undeclared parameters -> 3061 "Too few parameters. Expected 2.".
        AssertAceFailure(db, "SELECT ID FROM Dm WHERE ID = ? AND G = ?", 3061, "Too few parameters. Expected 2.");

        // Sealed in r-q129-expr-funcs/param-markers-contexts-{accdb,mdb} (sq_2at..sq_union_q, lx_bare_at, lx_bare_col, lx_at_call, qd_w_at):
        AssertAceFailure(db, "SELECT @ID, :ID FROM Dm", 3061, "Too few parameters. Expected 2.");
        AssertAceFailure(db, "SELECT ? FROM One UNION SELECT ? FROM One", 3061, "Too few parameters. Expected 2.");
        AssertAceFailure(db, "SELECT ID FROM Dm WHERE ID IN (SELECT ID FROM Dm WHERE ID = @p)", 3061, "Too few parameters. Expected 1.");
        AssertAceFailure(db, "SELECT ID FROM Dm WHERE ID = @p AND G = [x]", 3061, "Too few parameters. Expected 2.");
        AssertAceFailure(db, "PARAMETERS [@p] Long; SELECT ID FROM Dm WHERE ID = @p", 3061, "Too few parameters. Expected 1.");
        AssertAceFailure(db, "SELECT ID FROM Dm ORDER BY @p", 3061, "Too few parameters. Expected 1.");
        AssertNotModelled(db, "SELECT @@IDENTITY FROM One", "NotModelled.IdentityQuery");
        AssertAceFailure(db, "SELECT @ FROM Dm", 3061, "Too few parameters. Expected 1.");
        AssertAceFailure(db, "SELECT : FROM Dm", 3061, "Too few parameters. Expected 1.");
        AssertAceFailure(db, "SELECT @f(1) FROM Dm", 3085, "Undefined function '@f' in expression.");
        using (BoundSelect? markerPlan = BoundSelect.Prepare("SELECT ID FROM Dm WHERE ID = @p", db, out SqlFailure? markerBindFail))
        {
            Assert.Null(markerBindFail);
            Assert.NotNull(markerPlan);
            NativeVariant?[] supplied = [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }];
            using SelectCursor? cur = SelectCursor.Open(markerPlan!, db, ResultKind.Snapshot, supplied, out SqlFailure? suppliedFail);
            Assert.Null(suppliedFail);
            Assert.NotNull(cur);
            Assert.False(cur!.Eof);
        }

        // Call 56: SELECT $ID FROM Dm -> 3075 "Syntax error in query expression '$ID'."
        AssertAceFailure(db, "SELECT $ID FROM Dm", 3075, "Syntax error in query expression '$ID'.");

        // Calls 126, 133, 140: bang-qualified and single-bracketed dotted column names vs [Dm].[ID] and refused mixed-bracket bang forms.
        AssertSingleColumnNameAndCount(db, "SELECT [Dm]![ID] FROM Dm", "Dm]![ID", expectedRows: 8);
        AssertSingleColumnNameAndCount(db, "SELECT Dm!ID FROM Dm", "Dm!ID", expectedRows: 8);
        AssertSingleColumnNameAndCount(db, "SELECT [Dm.ID] FROM Dm", "Dm.ID", expectedRows: 8);
        AssertSingleColumnNameAndCount(db, "SELECT [Dm].[ID] FROM Dm", "ID", expectedRows: 8);
        AssertNotModelled(db, "SELECT [Dm]!ID FROM Dm", "NotModelled.BangColumnName");
        AssertNotModelled(db, "SELECT Dm![ID] FROM Dm", "NotModelled.BangColumnName");

        // Calls 147, 154, 161: whitespace around '.' in qualified name -> 3075 Invalid use of '.', '!', or '()' with final char trimmed.
        AssertAceFailure(db, "SELECT Dm . ID FROM Dm", 3075, "Invalid use of '.', '!', or '()'. in query expression 'Dm . I'.");
        AssertAceFailure(db, "SELECT Dm. ID FROM Dm", 3075, "Invalid use of '.', '!', or '()'. in query expression 'Dm. I'.");
        AssertAceFailure(db, "SELECT [Dm] . [ID] FROM Dm", 3075, "Invalid use of '.', '!', or '()'. in query expression '[Dm] . [ID'.");

        // Calls 168, 175, 224, 231, 266, 273: digit-alpha aliases, quoted aliases, [] -> 3068, [ ] -> 3126; negative boundaries AS 5, AS [ a].
        AssertSingleColumnNameAndCount(db, "SELECT ID FROM Dm AS 1x", "ID", expectedRows: 8);
        AssertSingleColumnNameAndCount(db, "SELECT ID AS 1x FROM Dm", "1x", expectedRows: 8);
        AssertSingleColumnNameAndCount(db, "SELECT ID AS 'x' FROM Dm", "'x'", expectedRows: 8);
        AssertSingleColumnNameAndCount(db, "SELECT ID AS \"x\" FROM Dm", "\"x\"", expectedRows: 8);
        AssertAceFailure(db, "SELECT ID AS 5 FROM Dm", 3141, SqlParser.SelectSyntaxError);
        AssertAceFailure(db, "SELECT ID AS [] FROM Dm", 3068, "Not a valid alias name.");
        AssertAceFailure(db, "SELECT ID AS [ ] FROM Dm", 3126, "Invalid bracketing of name ' '.");
        AssertNotModelled(db, "SELECT ID AS [ a] FROM Dm", "NotModelled.AliasName");
        AssertNotModelled(db, "SELECT ID AS '' FROM Dm", "NotModelled.AliasName");
        AssertNotModelled(db, "SELECT ID AS 'a''b' FROM Dm", "NotModelled.AliasName");
        AssertAceFailure(db, "SELECT ID AS a\u00A0b FROM Dm", 3141, SqlParser.SelectSyntaxError);
    }

    [Fact]
    public void Nonstandard_clauses_and_modifier_order_rules_and_negative_boundaries_match_995228bf04_and_91a29d217e()
    {
        var db = new SqlFixture(DefExprSqlMainSha);

        // r-def-expr-sql/sql-nonstandard-clauses-select call 70: WITH (NOLOCK) -> 3257.
        AssertAceFailure(db, "SELECT ID FROM Dm WITH (NOLOCK)", 3257, SqlParser.WithClauseSyntaxError);

        // Calls 154, 161: [SELECT ID FROM Dm;]. AS d opens 8 rows; missing alias -> 3450.
        AssertSingleColumnNameAndCount(db, "SELECT d.ID FROM [SELECT ID FROM Dm;]. AS d", "ID", expectedRows: 8);
        AssertAceFailure(db, "SELECT ID FROM [SELECT ID FROM Dm;].", 3450, SqlParser.IncompleteQueryClause);

        // Call 224: SELECT * FROM Dm GROUP BY ... -> 3121; negative boundaries stay NotModelled.GroupedStar.
        AssertAceFailure(db, "SELECT * FROM Dm GROUP BY ID, G, V, N, S, DT", 3121, "Cannot group on fields selected with '*'.");
        AssertNotModelled(db, "SELECT Dm.* FROM Dm GROUP BY ID, G, V, N, S, DT", "NotModelled.GroupedStar");
        AssertNotModelled(db, "SELECT *, Count(*) AS c FROM Dm", "NotModelled.GroupedStar");

        // Calls 238, 245: single-table SELECT *, ID and SELECT ID, * deduplicate to 6 columns; unrecorded neighbours stay NotModelled.DuplicateOutputName.
        using (BoundSelect? starCol = BoundSelect.Prepare("SELECT *, ID FROM Dm", db, out SqlFailure? f1))
        {
            Assert.Null(f1);
            Assert.Equal(["ID", "G", "V", "N", "S", "DT"], starCol!.Columns.Select(c => c.Name).ToArray());
        }
        using (BoundSelect? colStar = BoundSelect.Prepare("SELECT ID, * FROM Dm WHERE ID = 1", db, out SqlFailure? f2))
        {
            Assert.Null(f2);
            Assert.Equal(["ID", "G", "V", "N", "S", "DT"], colStar!.Columns.Select(c => c.Name).ToArray());
        }
        AssertNotModelled(db, "SELECT Dm.ID, * FROM Dm", "NotModelled.DuplicateOutputName");
        AssertNotModelled(db, "SELECT G, * FROM Dm", "NotModelled.DuplicateOutputName");
        AssertNotModelled(db, "SELECT DISTINCT *, ID FROM Dm", "NotModelled.DuplicateOutputName");
        AssertNotModelled(db, "SELECT *, ID FROM Dm AS d", "NotModelled.DuplicateOutputName");

        // Call 343: WHERE MissingOperator does not truncate at nested FROM keyword.
        AssertAceFailure(db, "SELECT ID FROM Dm WHERE ID = 1 INTERSECT SELECT ID FROM Dm", 3075, "Syntax error (missing operator) in query expression 'ID = 1 INTERSECT SELECT ID FROM Dm'.");

        // r-def-expr-sql/sql-select-modifier-order call 140: SELECT TOP 1 WITH TIES -> 3141 (while TOP 2 DISTINCT stays 3075).
        AssertAceFailure(db, "SELECT TOP 1 WITH TIES G FROM Dm ORDER BY G", 3141, SqlParser.SelectSyntaxError);
        AssertAceFailure(db, "SELECT TOP 2 DISTINCT G FROM Dm", 3075, "Syntax error (missing operator) in query expression 'DISTINCT G'.");
    }

    [Fact]
    public void Text_framing_and_string_grouping_rules_and_negative_boundaries_match_851f4c3811_and_1b97fd21ef()
    {
        var db = new SqlFixture(DefExprSqlMainSha);

        // r-def-expr-sql/sql-text-framing-forms calls 112, 119, 126, 133: non-ASCII whitespace is not a SQL token separator.
        AssertAceFailure(db, "SELECT\u00A01 AS v FROM One", 3129, SqlParser.InvalidStatement);
        AssertAceFailure(db, "SELECT\u30001 AS v FROM One", 3129, SqlParser.InvalidStatement);
        AssertAceFailure(db, "SELECT\u2003 1 AS v FROM One", 3129, SqlParser.InvalidStatement);
        AssertAceFailure(db, "SELECT 1 AS v FROM\u00A0One", 3141, SqlParser.SelectSyntaxError);

        // Calls 147, 168, 217, 224, 266, 287, 322, 350, 357, 364: empty clauses, comments after alias, SELECT *, FROM One., ((SELECT)), Extra ).
        AssertAceFailure(db, "SELECT 1 AS v FROM ONE WHERE", 3145, "Syntax error in WHERE clause.");
        AssertAceFailure(db, "SELECT 1 AS v /* c */ FROM One", 3141, SqlParser.SelectSyntaxError);
        AssertAceFailure(db, "SELECT", 3141, SqlParser.SelectSyntaxError);
        AssertAceFailure(db, "SELECT , 1 AS v FROM One", 3141, SqlParser.SelectSyntaxError);
        AssertAceFailure(db, "SELECT *", 3066, "Query must have at least one destination field.");
        AssertNotModelled(db, "SELECT DISTINCT 1", "NotModelled.NoFrom");
        AssertAceFailure(db, "SELECT * FROM One.", 3450, SqlParser.IncompleteQueryClause);
        AssertNotModelled(db, "SELECT * FROM One.Two", "NotModelled.SqlSyntax");
        AssertSingleColumnNameAndCount(db, "((SELECT 1 AS v FROM One))", "v", expectedRows: 1);
        AssertAceFailure(db, "SELECT 1 AS v FROM One WHERE ID = 1)", 3075, "Extra ) in query expression 'ID = 1)'.");
        AssertAceFailure(db, "SELECT 1 AS v FROM One ORDER BY", 3138, "Syntax error in ORDER BY clause.");
        AssertAceFailure(db, "SELECT 1 AS v FROM One GROUP BY", 3132, "Syntax error in GROUP BY clause.");

        // r-def-expr-sql/str-group-distinct-order-union calls 7, 14, 21, 28, 56, 70, 98:
        // GROUP BY and >= 16-row DISTINCT / UNION now all match ACE 16's exact 18 rows & representative spellings.
        AssertRowCount(db, "SELECT T, Count(*) AS c FROM Tx GROUP BY T ORDER BY T", 18);
        AssertRowCount(db, "SELECT M, Count(*) AS c FROM Tx GROUP BY M", 18);
        AssertRowCount(db, "SELECT Min(T) AS a, Max(T) AS b FROM Tx", 1);
        // evidence/r-q126-order-agg-union/agg-mixed-and-edge-types-{accdb,mdb} (a54..a58):
        // Min/Max on equal-collation spellings preserve first-seen spelling cleanly.
        AssertRowCount(db, "SELECT Max(T) AS hi FROM Tx WHERE ID IN (14, 15)", 1);
        AssertRowCount(db, "SELECT Min(T) AS lo FROM Tx WHERE ID IN (32, 33)", 1);
        AssertRowCount(db, "SELECT DISTINCT T FROM Tx ORDER BY T", 18);
        AssertRowCount(db, "SELECT DISTINCT M FROM Tx", 18);
        AssertRowCount(db, "SELECT T FROM Tx UNION SELECT T FROM Tx ORDER BY 1", 18);
        AssertRowCount(db, "SELECT DISTINCT UCase(T) AS u FROM Tx ORDER BY 1", 18);
    }

    private static void AssertAceFailure(SqlFixture db, string sql, int expectedNumber, string expectedMessage)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? fail);
        if (fail is null)
        {
            using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? openFail);
            fail = openFail;
        }
        Assert.NotNull(fail);
        Assert.False(fail!.IsNotModelled, $"{sql}: expected ACE {expectedNumber}, got {fail}");
        Assert.Equal(expectedNumber, fail.Number);
        Assert.Equal(expectedMessage, fail.Message);
    }

    private static void AssertNotModelled(SqlFixture db, string sql, string expectedNotModelled)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? fail);
        if (fail is null)
        {
            using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? openFail);
            fail = openFail;
        }
        Assert.NotNull(fail);
        Assert.Equal(expectedNotModelled, fail!.NotModelled);
    }

    private static void AssertSingleColumnNameAndCount(SqlFixture db, string sql, string expectedName, int expectedRows)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        Assert.Single(plan!.Columns);
        Assert.Equal(expectedName, plan.Columns[0].Name);
        using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? openFail);
        Assert.Null(openFail);
        int count = 0;
        cur!.MoveFirst();
        while (!cur.Eof)
        {
            count++;
            cur.MoveNext();
        }
        Assert.Equal(expectedRows, count);
    }

    private static void AssertRowCount(SqlFixture db, string sql, int expectedRows)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? openFail);
        Assert.Null(openFail);
        int count = 0;
        cur!.MoveFirst();
        while (!cur.Eof)
        {
            count++;
            cur.MoveNext();
        }
        Assert.Equal(expectedRows, count);
    }
}
