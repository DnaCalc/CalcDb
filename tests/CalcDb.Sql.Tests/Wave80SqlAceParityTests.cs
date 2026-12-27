using CalcDb.Expressions;
using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 80 ACE 16 parity regression tests for <c>CalcDb.Sql</c> (<c>W-06</c>, <c>W-07</c>, <c>R-EXPR-1</c>,
/// <c>R-SQL-1</c>, <c>R-SQL-2</c>), replaying the exact target sealed ACE 16 records from
/// <c>r-def-expr-sql</c>, <c>r-expr-1</c>, <c>r-expr-1b</c>, and <c>r-err-1b</c>.
/// </summary>
public sealed unsafe class Wave80SqlAceParityTests
{
    private const string DefSqlAccdb = "c654a4d6142d98748ef099461d0ee4b116a784449653052206edad0c65910b70";
    private const string Expr1MainAccdb = "04a50670cf8352110bd1d9ed48ff1033bfb94340e524c5dcc16b01c6a5475a54";
    private const string Expr1bMainAccdb = "6f70f90da3388c4a27c3c518ba774019a9419ae45c5e5a060bdae5ccc039c337";
    private const string ErrBaseAccdb = "33192b8c7ea72f4d74393996eedd0b157654218c623c63c99de672149b49e5ed";

    // 1. r-def-expr-sql/str-stored-case-trim-reverse (884b906301.a1 call 50[19].1[1].2)
    [Fact]
    public void Stored_replace_on_fullwidth_A_matches_ace_record()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var db = new SqlFixture(DefSqlAccdb);
        using BoundSelect? plan = BoundSelect.Prepare(
            "SELECT ID, Replace(T, 'a', 'X') AS v FROM Tx WHERE T Is Not Null AND Len(T) > 0 ORDER BY ID",
            db,
            out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? rs = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? openFail);
        Assert.Null(openFail);

        string? valueAt22 = null;
        while (!rs!.Eof)
        {
            Assert.True(rs.Read(0, out NativeVariant idVar, out SqlFailure? idFail), idFail?.ToString());
            Assert.True(rs.Read(1, out NativeVariant vVar, out SqlFailure? vFail), vFail?.ToString());
            if ((int)idVar.Int64 == 22)
            {
                valueAt22 = Bstrs.Chars(vVar.Pointer).ToString();
            }
            rs.MoveNext();
        }
        Assert.Equal("\uFF21", valueAt22);
    }

    // 2. r-def-expr-sql/ddl-reserved-column-names (7795d2243d.a1 call 139)
    [Fact]
    public void Ddl_create_table_with_reserved_constraint_column_fails_3289()
    {
        using var db = new WritableSqlFixture(DefSqlAccdb);
        ActionOutcome res = ActionExecutor.Execute("CREATE TABLE Rc66 (Constraint LONG)", db, options: 128);
        Assert.False(res.Succeeded);
        Assert.NotNull(res.Failure);
        Assert.False(res.Failure!.IsNotModelled, res.Failure.ToString());
        Assert.Equal(3289, res.Failure.Number);
        Assert.Equal(SqlMessages.ConstraintSyntaxError, res.Failure.Message);
    }

    // 3. r-def-expr-sql/ddl-index-forms (0c60fbd7d6.a1 calls 32, 37)
    [Theory]
    [InlineData("CREATE INDEX ix6 ON Dm (S) WITH IGNORE NULL DISALLOW NULL")]
    [InlineData("CREATE INDEX ix7 ON Dm (S) WITH DISALLOW NULL IGNORE NULL")]
    public void Ddl_create_index_with_ignore_and_disallow_null_on_table_with_nulls_fails_3058(string sql)
    {
        using var db = new WritableSqlFixture(DefSqlAccdb);
        ActionOutcome res = ActionExecutor.Execute(sql, db, options: 128);
        Assert.False(res.Succeeded);
        Assert.NotNull(res.Failure);
        Assert.False(res.Failure!.IsNotModelled, res.Failure.ToString());
        Assert.Equal(3058, res.Failure.Number);
        Assert.Equal(SqlMessages.NullInIndex, res.Failure.Message);
    }

    // 4. r-def-expr-sql/expr-bigint-stored-compare-convert (014eddcefe.a1 call 91)
    [Fact]
    public void Stored_bigint_where_text_comparison_fails_3464_at_open()
    {
        using var db = new WritableSqlFixture(DefSqlAccdb);
        Assert.True(ActionExecutor.Execute("CREATE TABLE Bg (ID LONG CONSTRAINT PK_Bg PRIMARY KEY, B BIGINT)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Bg (ID, B) VALUES (1, 9223372036854775807)", db, options: 128).Succeeded);
        using BoundSelect? plan = BoundSelect.Prepare("SELECT ID FROM Bg WHERE B = '9223372036854775807' ORDER BY ID", db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? rs = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? openFail);
        Assert.Null(rs);
        Assert.NotNull(openFail);
        Assert.False(openFail!.IsNotModelled, openFail.ToString());
        Assert.Equal(3464, openFail.Number);
        Assert.Equal(SqlMessages.DataTypeMismatch, openFail.Message);
    }

    // 10c. r-expr-1b/cmp-stored-lanes (269e15de0b.a1 calls 131, 135, 139, 143)
    [Theory]
    [InlineData(Expr1bMainAccdb, "SELECT ID FROM Mx WHERE T = N ORDER BY ID")]
    [InlineData(Expr1bMainAccdb, "SELECT ID FROM Mx WHERE N = T ORDER BY ID")]
    [InlineData(Expr1bMainAccdb, "SELECT ID FROM Mx WHERE T < 10 ORDER BY ID")]
    [InlineData(Expr1bMainAccdb, "SELECT ID FROM Mx WHERE T = D ORDER BY ID")]
    public void Stored_column_where_type_mismatch_fails_3464_at_open(string fixtureSha, string sql)
    {
        var db = new SqlFixture(fixtureSha);
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? rs = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? openFail);
        Assert.Null(rs);
        Assert.NotNull(openFail);
        Assert.False(openFail!.IsNotModelled, openFail.ToString());
        Assert.Equal(3464, openFail.Number);
        Assert.Equal(SqlMessages.DataTypeMismatch, openFail.Message);
    }

    // 5. r-def-expr-sql/expr-clnglng-clngptr (07c24b48b6.a1 calls 161, 168)
    [Theory]
    [InlineData(
        "SELECT CLngLng(CDec(2.5)) AS v, VarType(CLngLng(CDec(2.5))) AS vt, TypeName(CLngLng(CDec(2.5))) AS tn FROM One",
        "Wrong number of arguments used with function in query expression 'CLngLng(CDec(2.5)'.")]
    [InlineData(
        "SELECT CLngLng(CDec('79228162514264337593543950335')) AS v, VarType(CLngLng(CDec('79228162514264337593543950335'))) AS vt, TypeName(CLngLng(CDec('79228162514264337593543950335'))) AS tn FROM One",
        "Wrong number of arguments used with function in query expression 'CLngLng(CDec('79228162514264337593543950335')'.")]
    public void Clnglng_wrapping_cdec_reports_exact_3075_description(string sql, string expectedMessage)
    {
        var db = new SqlFixture(DefSqlAccdb);
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? fail);
        Assert.Null(plan);
        Assert.NotNull(fail);
        Assert.False(fail!.IsNotModelled, fail.ToString());
        Assert.Equal(3075, fail.Number);
        Assert.Equal(expectedMessage, fail.Message);
    }

    // 6. r-def-expr-sql/expr-nonjet-function-names (d5108985ae.a1)
    [Theory]
    [InlineData("SELECT COALESCE(Null, 1) AS v FROM One", 3085, "Undefined function 'COALESCE' in expression.")]
    [InlineData("SELECT NULLIF(1, 1) AS v FROM One", 3085, "Undefined function 'NULLIF' in expression.")]
    [InlineData("SELECT IFNULL(Null, 1) AS v FROM One", 3085, "Undefined function 'IFNULL' in expression.")]
    [InlineData("SELECT CONVERT(1, TEXT) AS v FROM One", 3085, "Undefined function 'CONVERT' in expression.")]
    [InlineData("SELECT UPPER('a') AS v FROM One", 3085, "Undefined function 'UPPER' in expression.")]
    [InlineData("SELECT LOWER('A') AS v FROM One", 3085, "Undefined function 'LOWER' in expression.")]
    [InlineData("SELECT SUBSTRING('abc', 2, 1) AS v FROM One", 3085, "Undefined function 'SUBSTRING' in expression.")]
    [InlineData("SELECT OBJECT_ID('One') AS v FROM One", 3085, "Undefined function 'OBJECT_ID' in expression.")]
    [InlineData("SELECT POSITION('b' IN 'abc') AS v FROM One", 3075, "In operator without () in query expression 'POSITION('b' IN 'abc')'.")]
    [InlineData("SELECT 'a' || 'b' AS v FROM One", 3075, "Invalid use of vertical bars in query expression ''a' || 'b''.")]
    [InlineData("SELECT @@ROWCOUNT AS v FROM One", 3075, "Syntax error (missing operator) in query expression '@@ROWCOUNT'.")]
    [InlineData("SELECT @@VERSION AS v FROM One", 3075, "Syntax error (missing operator) in query expression '@@VERSION'.")]
    [InlineData("SELECT @@ERROR AS v FROM One", 3075, "Syntax error (missing operator) in query expression '@@ERROR'.")]
    [InlineData("SELECT @@SPID AS v FROM One", 3075, "Syntax error (missing operator) in query expression '@@SPID'.")]
    [InlineData("SELECT * AS v FROM One", 3141, "The SELECT statement includes a reserved word or an argument name that is misspelled or missing, or the punctuation is incorrect.")]
    public void Nonjet_function_names_and_operators_match_ace_errors(string sql, int expectedNumber, string expectedMessage)
    {
        var db = new SqlFixture(DefSqlAccdb);
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? fail);
        Assert.Null(plan);
        Assert.NotNull(fail);
        Assert.False(fail!.IsNotModelled, fail.ToString());
        Assert.Equal(expectedNumber, fail.Number);
        Assert.Equal(expectedMessage, fail.Message);
    }

    // 7a. r-def-expr-sql/expr-domain-criteria-and-failures (6cc34da748.a1 call 231)
    [Fact]
    public void Domain_dlookup_comma_expr_reports_exact_comma_syntax_error()
    {
        var db = new SqlFixture(DefSqlAccdb);
        using BoundSelect? plan = BoundSelect.Prepare("SELECT DLookup('ID, N', 'Dm') AS v FROM One", db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? rs = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? openFail);
        SqlFailure? f = openFail;
        if (rs is not null)
        {
            Assert.False(rs.Read(0, out _, out f));
        }
        Assert.NotNull(f);
        Assert.False(f!.IsNotModelled, f.ToString());
        Assert.Equal(3075, f.Number);
        Assert.Equal("Syntax error (comma) in query expression 'ID, N'.", f.Message);
    }

    // 7b. r-def-expr-sql/expr-domain-per-row (99176bf903.a1 call 106[2].1[1].2)
    [Fact]
    public void Domain_per_row_null_date_criteria_reports_exact_date_syntax_error()
    {
        var db = new SqlFixture(DefSqlAccdb);
        using BoundSelect? plan = BoundSelect.Prepare(
            "SELECT ID, DCount('*', 'Dm', 'DT > #' & Format(DT, 'yyyy-mm-dd hh:nn:ss') & '#') AS c FROM Dm ORDER BY ID",
            db,
            out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? rs = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? openFail);
        Assert.Null(openFail);

        // Row 0 (ID=1): c=6, Row 1 (ID=2): c=5, Row 2 (ID=3, DT is Null): Read(1) fails 3075 with exact quote 'DT > #'.
        Assert.True(rs!.Read(1, out NativeVariant c0, out _));
        Assert.Equal(6, (int)c0.Int64);
        rs.MoveNext();
        Assert.True(rs.Read(1, out NativeVariant c1, out _));
        Assert.Equal(5, (int)c1.Int64);
        rs.MoveNext();
        Assert.False(rs.Read(1, out _, out SqlFailure? readFail));
        Assert.NotNull(readFail);
        Assert.False(readFail!.IsNotModelled, readFail.ToString());
        Assert.Equal(3075, readFail.Number);
        Assert.Equal("Syntax error in date in query expression 'DT > #'.", readFail.Message);
    }

    // 7c. r-def-expr-sql/expr-domain-aggregate-values (1f10ca6730.a1 calls 161..308)
    [Fact]
    public void Domain_dmin_text_and_statistical_domain_aggregates_match_ace_record()
    {
        var db = new SqlFixture(DefSqlAccdb);

        // Call 161-162: DMin('S', 'Dm') == " pad " (skips empty string "")
        AssertScalarText(db, "SELECT DMin('S', 'Dm') AS v FROM One", " pad ");
        AssertScalarText(db, "SELECT DMax('S', 'Dm') AS v FROM One", "z");

        // Calls 231..301: DStDev, DStDevP, DVar, DVarP exact Double values & single-row Null/0
        AssertScalarDouble(db, "SELECT DStDev('V', 'Dm') AS v FROM One", 3779644728.989876);
        AssertScalarDouble(db, "SELECT DStDevP('V', 'Dm') AS v FROM One", 3499271060.098205);
        AssertScalarDouble(db, "SELECT DVar('V', 'Dm') AS v FROM One", 1.4285714277380952E+19);
        AssertScalarDouble(db, "SELECT DVarP('V', 'Dm') AS v FROM One", 1.2244897952040817E+19);
        AssertScalarNull(db, "SELECT DStDev('V', 'Dm', 'ID = 1') AS v FROM One");
        AssertScalarDouble(db, "SELECT DStDevP('V', 'Dm', 'ID = 1') AS v FROM One", 0.0);
        AssertScalarNull(db, "SELECT DVar('V', 'Dm', 'ID = 1') AS v FROM One");
        AssertScalarDouble(db, "SELECT DVarP('V', 'Dm', 'ID = 1') AS v FROM One", 0.0);
        AssertScalarDouble(db, "SELECT DVar('V', 'Dm', 'G = ''b''') AS v FROM One", 0.0);
        AssertScalarDouble(db, "SELECT DVarP('V', 'Dm', 'G = ''b''') AS v FROM One", 0.0);
        AssertScalarDouble(db, "SELECT DStDev('N', 'Dm') AS v FROM One", 26.3673679998231);

        // Call 308: DVar('S', 'Dm') fails 3464 Data type mismatch
        using BoundSelect? badPlan = BoundSelect.Prepare("SELECT DVar('S', 'Dm') AS v FROM One", db, out SqlFailure? bf);
        Assert.Null(bf);
        using SelectCursor? badRs = SelectCursor.Open(badPlan!, db, ResultKind.Snapshot, out SqlFailure? of);
        SqlFailure? err = of;
        if (badRs is not null)
        {
            Assert.False(badRs.Read(0, out _, out err));
        }
        Assert.NotNull(err);
        Assert.Equal(3464, err!.Number);
        Assert.Equal(SqlMessages.DataTypeMismatch, err.Message);
    }

    // 8a. r-def-expr-sql/sql-unsupported-statements (da59ea04fd.a1 call 37)
    // 8b. r-def-expr-sql/sql-update-assignment-order (06d888e23e.a1 call 88)
    [Theory]
    [InlineData("UPDATE U SET K = 'x' RETURNING K", "Syntax error (missing operator) in query expression ''x' RETURNING K'.")]
    [InlineData("UPDATE Dm SET N = 1 FROM One", "Syntax error (missing operator) in query expression '1 FROM One'.")]
    public void Update_trailing_clause_missing_operator_quotes_exact_clause_tail(string sql, string expectedMessage)
    {
        ActionSyntax? parsed = ActionParser.Parse(sql, out SqlFailure? fail);
        Assert.Null(parsed);
        Assert.NotNull(fail);
        Assert.False(fail!.IsNotModelled, fail.ToString());
        Assert.Equal(3075, fail.Number);
        Assert.Equal(expectedMessage, fail.Message);
    }

    // 9. r-def-expr-sql/crosstab-syntax-errors (d13571b02d.a1 call 8[0].1[2].0)
    [Fact]
    public void Crosstab_pivot_column_heading_trims_leading_and_trailing_spaces()
    {
        var db = new SqlFixture(DefSqlAccdb);
        using BoundSelect? plan = BoundSelect.Prepare(
            "TRANSFORM Count(*) SELECT G FROM Dm GROUP BY G PIVOT S",
            db,
            out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? rs = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? openFail);
        Assert.Null(openFail);
        string[] names = [.. rs!.Columns.Select(c => c.Name)];
        Assert.Equal(["G", "<>", "pad", "q'r", "x", "y", "z"], names);
    }

    // 10a. r-expr-1/bind-names-and-literals (6d103e5942.a1 call 49)
    // 10b. r-expr-1b/cmp-cross-types (e898adce72.a1 calls 143, 147)
    // 11b. r-err-1b/sql-unterminated-string (b9a9f7e5fd.a1 calls 7, 15)
    [Theory]
    [InlineData(Expr1MainAccdb, "SELECT 'A\0B' AS v FROM One", "Syntax error in string in query expression ''A'.")]
    [InlineData(Expr1bMainAccdb, "SELECT 1E308 < 1E309 FROM One", "Syntax error in number in query expression '1E308 < 1E30'.")]
    [InlineData(Expr1bMainAccdb, "SELECT -1E308 > -1E309 FROM One", "Syntax error in number in query expression '-1E308 > -1E30'.")]
    [InlineData(ErrBaseAccdb, "SELECT * FROM P WHERE Code = 'abc", "Syntax error in string in query expression 'Code = 'abc'.")]
    public void String_and_number_syntax_errors_match_exact_ace_descriptions(string fixtureSha, string sql, string expectedMessage)
    {
        var db = new SqlFixture(fixtureSha);
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? fail);
        Assert.Null(plan);
        Assert.NotNull(fail);
        Assert.False(fail!.IsNotModelled, fail.ToString());
        Assert.Equal(3075, fail.Number);
        Assert.Equal(expectedMessage, fail.Message);
    }

    // 10d. r-expr-1b/cond-iif-forms (697f48b067.a1 calls 127, 131, 135)
    [Fact]
    public void Deeply_nested_iif_truncates_3075_description_at_511_chars()
    {
        var db = new SqlFixture(Expr1bMainAccdb);
        static string NestedIif(int depth)
        {
            string s = "1";
            for (int i = 0; i < depth; i++)
            {
                s = $"IIf(True, {s}, 0)";
            }
            return $"SELECT {s} AS v FROM One";
        }

        // 20 nested IIfs: < 511 chars, keeps closing "'.", length 327
        using (BoundSelect? plan20 = BoundSelect.Prepare(NestedIif(20), db, out SqlFailure? fail20))
        {
            Assert.Null(plan20);
            Assert.NotNull(fail20);
            Assert.Equal(3075, fail20!.Number);
            Assert.Equal(327, fail20.Message.Length);
            Assert.EndsWith(", 0)'.", fail20.Message, StringComparison.Ordinal);
        }

        // 64 and 128 nested IIfs: truncated at 511 UTF-16 code units, ending with "IIf(Tru"
        foreach (int depth in new[] { 64, 128 })
        {
            using BoundSelect? plan = BoundSelect.Prepare(NestedIif(depth), db, out SqlFailure? fail);
            Assert.Null(plan);
            Assert.NotNull(fail);
            Assert.Equal(3075, fail!.Number);
            Assert.Equal(511, fail.Message.Length);
            Assert.EndsWith("IIf(True, IIf(True, IIf(Tru", fail.Message, StringComparison.Ordinal);
        }
    }

    // 11a. r-err-1b/sql-insert-text-into-number (fcc4606054.a1 calls 7, 15)
    [Fact]
    public void Insert_values_text_into_number_without_fail_on_error_succeeds_and_stores_null()
    {
        using var db = new WritableSqlFixture(ErrBaseAccdb);
        const string sql = "INSERT INTO P (ID, Code, Req, Cnt) VALUES (15, 'x15', 'r', 'abc')";

        // First call without dbFailOnError: succeeds, stores Null in Cnt, RecordsAffected = 0.
        ActionOutcome first = ActionExecutor.Execute(sql, db, options: 0);
        Assert.True(first.Succeeded, first.Failure?.ToString());
        Assert.Equal(0, first.RecordsAffected);

        // Verify row 15 was inserted with Cnt = Null.
        using (BoundSelect? plan = BoundSelect.Prepare("SELECT ID, Code, Req, Cnt FROM P WHERE ID = 15", db, out SqlFailure? bf))
        {
            Assert.Null(bf);
            using SelectCursor? rs = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
            Assert.Null(of);
            Assert.False(rs!.Eof);
            Assert.True(rs.Read(0, out NativeVariant id, out _));
            Assert.Equal(15, (int)id.Int64);
            Assert.True(rs.Read(3, out NativeVariant cnt, out _));
            Assert.Equal((ushort)VarType.Null, cnt.Vt);
        }

        // Second identical call without dbFailOnError (call 15): PK collision is skipped without error.
        ActionOutcome second = ActionExecutor.Execute(sql, db, options: 0);
        Assert.True(second.Succeeded, second.Failure?.ToString());
        Assert.Equal(0, second.RecordsAffected);
    }

    // Gate 4 boundary guards: unprobed neighbors stay honestly refused and DCount prefix / action full-clause excerpts stay exact.
    [Fact]
    public void Gate4_neighbor_refusals_and_excerpt_guards_hold()
    {
        using var db = new WritableSqlFixture(DefSqlAccdb);

        // Named table constraint with reserved word stays NotModelled.DdlReservedWord (only bare Constraint LONG is 3289).
        ActionOutcome namedCon = ActionExecutor.Execute("CREATE TABLE RcNamed (ID LONG, CONSTRAINT Date PRIMARY KEY (ID))", db, options: 128);
        Assert.False(namedCon.Succeeded);
        Assert.Equal("NotModelled.DdlReservedWord", namedCon.Failure!.NotModelled);

        // UNIQUE + DISALLOW NULL + IGNORE NULL stays NotModelled.DdlIndexOptions.
        ActionOutcome uqBoth = ActionExecutor.Execute("CREATE UNIQUE INDEX ixUqBoth ON Dm (S) WITH IGNORE NULL DISALLOW NULL", db, options: 128);
        Assert.False(uqBoth.Succeeded);
        Assert.Equal("NotModelled.DdlIndexOptions", uqBoth.Failure!.NotModelled);

        // DCount('##', 'Dm') shifts the 'Count(' prefix when slicing empty date site.
        using (BoundSelect? plan = BoundSelect.Prepare("SELECT DCount('##', 'Dm') AS v FROM One", db, out SqlFailure? bf))
        {
            Assert.Null(bf);
            using SelectCursor? rs = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
            SqlFailure? err = of;
            if (rs is not null)
            {
                Assert.False(rs.Read(0, out _, out err));
            }
            Assert.NotNull(err);
            Assert.Equal(3075, err!.Number);
            Assert.Equal("Syntax error in date in query expression 'Count(#'.", err.Message);
        }

        // Action expression FullClauseExcerpt quotes full clause expression ('a' || 'b').
        ActionSyntax? updBars = ActionParser.Parse("UPDATE U SET K = 'a' || 'b'", out SqlFailure? barFail);
        Assert.Null(updBars);
        Assert.NotNull(barFail);
        Assert.Equal(3075, barFail!.Number);
        Assert.Equal("Invalid use of vertical bars in query expression ''a' || 'b''.", barFail.Message);

        // evidence/r-access-udf-context/domain-functions-complex-and-types-accdb (b2-domain-complex-types.a1.json):
        // DVar on Currency returns VT_NULL for 1 row and VT_R8 sample variance for >= 2 rows; DVarP remains unrecorded.
        Assert.True(ActionExecutor.Execute("CREATE TABLE CurT (ID LONG, C CURRENCY)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO CurT (ID, C) VALUES (1, 10)", db, options: 128).Succeeded);
        using (BoundSelect? plan = BoundSelect.Prepare("SELECT DVar('C', 'CurT') AS v FROM One", db, out SqlFailure? bf))
        {
            Assert.Null(bf);
            using SelectCursor? rs = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
            Assert.Null(of);
            Assert.False(rs!.Eof);
            Assert.True(rs.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
            Assert.Equal((ushort)VarType.Null, v.Vt);
        }
        Assert.True(ActionExecutor.Execute("INSERT INTO CurT (ID, C) VALUES (2, 20)", db, options: 128).Succeeded);
        AssertScalarDouble(db, "SELECT DVar('C', 'CurT') AS v FROM One", 50.0);
        using (BoundSelect? plan = BoundSelect.Prepare("SELECT DVarP('C', 'CurT') AS v FROM One", db, out SqlFailure? bf))
        {
            Assert.Null(bf);
            using SelectCursor? rs = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
            SqlFailure? err = of;
            if (rs is not null)
            {
                Assert.False(rs.Read(0, out _, out err));
            }
            Assert.NotNull(err);
            Assert.Equal("NotModelled.DomainStatCurrencyDecimal", err!.NotModelled);
        }
    }

    private static void AssertScalarText(ISqlDatabase db, string sql, string expected)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.Null(bf);
        using SelectCursor? rs = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
        Assert.Null(of);
        Assert.False(rs!.Eof);
        Assert.True(rs.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
        Assert.Equal((ushort)VarType.Bstr, v.Vt);
        Assert.Equal(expected, Bstrs.Chars(v.Pointer).ToString());
    }

    private static void AssertScalarDouble(ISqlDatabase db, string sql, double expected)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.Null(bf);
        using SelectCursor? rs = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
        Assert.Null(of);
        Assert.False(rs!.Eof);
        Assert.True(rs.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
        Assert.Equal((ushort)VarType.R8, v.Vt);
        Assert.Equal(expected, v.Double, precision: 12);
    }

    private static void AssertScalarNull(ISqlDatabase db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.Null(bf);
        using SelectCursor? rs = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
        Assert.Null(of);
        Assert.False(rs!.Eof);
        Assert.True(rs.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
        Assert.Equal((ushort)VarType.Null, v.Vt);
    }
}
