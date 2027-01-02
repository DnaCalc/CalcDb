using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 85 Track 1 ACE 16 SQL / Binder / Parameters parity tests (<c>W-05/W-06/W-07/R-SQL-1/R-SQL-2</c>):
/// <list type="bullet">
///   <item>Cluster 1 (<c>r-sql-2-3/dr-*</c>): <c>DISTINCTROW</c> physical RowId deduplication across joins, saved queries,
///     outer joins, Memo/OLE columns, and <c>SELECT DISTINCT</c> over OLE -> ACE 3114.</item>
///   <item>Cluster 2 (<c>r-sql-13b</c>): <c>SqlBinder</c> static Field.Type / Field.Size for field-bearing
///     <c>BETWEEN</c>/<c>LIKE</c> with Null, scalar subquery arithmetic operand, <c>EXISTS</c> Size 4 vs <c>NOT EXISTS</c>
///     Size 2, Memo UNION first-arm Size, and <c>PARAMETERS</c> type names / <c>Binary(n)</c> / <c>Value</c>.</item>
///   <item>Cluster 3: Jet bracket-dot derived tables <c>[SELECT ...].</c>, saved-query joins, same-source duplicate
///     output names (<c>Expr1000</c>/<c>Expr1001</c>), used-parameter 255 limit (ACE 3360), <c>CSng</c>/Date+Long/all-text
///     <c>UNION</c>, <c>Bit</c>/<c>DateTime</c> parameter coercions, and <c>AdoCommand</c> empty <c>LongBinary</c> threading.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave85SqlDistinctRowBinderParamsTests
{
    private const string SelAccdbSha = "5d31b97ff489f35a6ad7ed5ffe8265894faeb8f5d3eed2c2d1840bd8ee0bbc34";
    private const string Sql13bMainSha = "930a84695c32fb2984135ed60e828bf6f54288bcac39ced94ff8abeeb401100a";
    private const string Sql1AccdbMainSha = "994665d7ae99924b0265535182f532d2f9ebfeb67690b4fa241efcc539f28c65";
    private const string WireBlankSha = "6ac3ae9f64871e1a452e80f3164207d81c15619222251c524c527783c76090ef";

    // ---- Cluster 1: DISTINCTROW (r-sql-2-3/dr-*) ------------------------------------------------------------------

    [Fact]
    public void DistinctRow_whole_row_and_participation_deduplicate_by_contributing_base_rowid()
    {
        // evidence/r-sql-2-3/dr-whole-row (#5, #13, #17) and dr-participation (#5, #9, #13, #17, #21, #25, #29).
        var db = new SqlFixture(SelAccdbSha);

        // dr-whole-row #5: A has 3 rows with Label='x': (x,h), (x,h), (x,k) — DISTINCTROW preserves both (x,h) rows.
        Assert.Equal(
            [
                ["x", "h"],
                ["x", "h"],
                ["x", "k"],
            ],
            ReadTextRows(db, "SELECT DISTINCTROW A.Label, A.Hidden FROM A INNER JOIN B ON A.Label = B.Label"));

        // dr-whole-row #13: SELECT DISTINCT collapses equal (x,h) values.
        Assert.Equal(
            [
                ["x", "h"],
                ["x", "k"],
            ],
            ReadTextRows(db, "SELECT DISTINCT A.Label, A.Hidden FROM A INNER JOIN B ON A.Label = B.Label"));

        // dr-whole-row #17 / dr-participation #5: 1 contributing source A -> 3 rows ("x","x","x").
        Assert.Equal(
            [["x"], ["x"], ["x"]],
            ReadTextRows(db, "SELECT DISTINCTROW A.Label FROM A INNER JOIN B ON A.Label = B.Label"));

        // dr-participation #9 & #13: all sources contributing -> 6 join rows in Snapshot unindexed Text order.
        List<string?[]> allContrib = ReadTextRows(db, "SELECT DISTINCTROW A.Label, B.Tag FROM A INNER JOIN B ON A.Label = B.Label");
        List<string?[]> plainJoin = ReadTextRows(db, "SELECT A.Label, B.Tag FROM A INNER JOIN B ON A.Label = B.Label");
        Assert.Equal(6, allContrib.Count);
        Assert.Equal(plainJoin, allContrib);

        // dr-participation #17: single base table never merges equal rows.
        Assert.Equal(
            [["x"], ["x"], ["x"], ["z"], [null]],
            ReadTextRows(db, "SELECT DISTINCTROW A.Label FROM A"));

        // dr-participation #21: WHERE on non-contributing B filters before DISTINCTROW.
        Assert.Equal(
            [["x"], ["x"], ["x"]],
            ReadTextRows(db, "SELECT DISTINCTROW A.Label FROM A INNER JOIN B ON A.Label = B.Label WHERE B.Tag = 'b1'"));

        // dr-participation #25: self-join on A -> contributing X keeps 4 matching rows in RowId asc order.
        Assert.Equal(
            [["x"], ["x"], ["x"], ["z"]],
            ReadTextRows(db, "SELECT DISTINCTROW X.Label FROM A AS X INNER JOIN A AS Y ON X.Label = Y.Label"));

        // dr-participation #29: WHERE B.Tag <> 'z' matches both b1 and b2, still 3 rows for A.
        Assert.Equal(
            [["x"], ["x"], ["x"]],
            ReadTextRows(db, "SELECT DISTINCTROW A.Label FROM A INNER JOIN B ON A.Label = B.Label WHERE B.Tag <> 'z'"));
    }

    [Fact]
    public void DistinctRow_calc_saved_outer_and_long_values_match_ace16()
    {
        // evidence/r-sql-2-3/dr-calc-saved-outer (#5, #9, #13, #17, #21, #25) and dr-long-values (#5, #9, #13, #17).
        using var db = new WritableSqlFixture(SelAccdbSha);

        // dr-calc-saved-outer #5: expression referencing both A and B -> all 6 rows.
        Assert.Equal(
            [["xb1"], ["xb1"], ["xb1"], ["xb2"], ["xb2"], ["xb2"]],
            ReadTextRows(db, "SELECT DISTINCTROW A.Label & B.Tag AS LT FROM A INNER JOIN B ON A.Label = B.Label"));

        // dr-calc-saved-outer #9: expression referencing only A -> 3 rows.
        Assert.Equal(
            [["X"], ["X"], ["X"]],
            ReadTextRows(db, "SELECT DISTINCTROW UCase(A.Label) AS UL FROM A INNER JOIN B ON A.Label = B.Label"));

        // dr-calc-saved-outer #13: 0 contributing sources -> 6 rows of 1.
        Assert.Equal(
            [["1"], ["1"], ["1"], ["1"], ["1"], ["1"]],
            ReadTextRows(db, "SELECT DISTINCTROW 1 AS K FROM A INNER JOIN B ON A.Label = B.Label"));

        // dr-calc-saved-outer #17: single saved query QAB -> no dedup across saved query boundary (6 rows).
        Assert.Equal(
            [["x"], ["x"], ["x"], ["x"], ["x"], ["x"]],
            ReadTextRows(db, "SELECT DISTINCTROW QAB.Label FROM QAB"));

        // dr-calc-saved-outer #21: LEFT JOIN with both sources -> 8 rows (B reversed b2/b1 per A row, then z/Null and Null/Null).
        Assert.Equal(
            [
                ["x", "b2"], ["x", "b1"],
                ["x", "b2"], ["x", "b1"],
                ["x", "b2"], ["x", "b1"],
                ["z", null], [null, null],
            ],
            ReadTextRows(db, "SELECT DISTINCTROW A.Label, B.Tag FROM A LEFT JOIN B ON A.Label = B.Label"));

        // dr-calc-saved-outer #25: LEFT JOIN with only right source B -> unmatched rows collapse to 1 leading Null, then b1, b2.
        Assert.Equal(
            [[null], ["b1"], ["b2"]],
            ReadTextRows(db, "SELECT DISTINCTROW B.Tag FROM A LEFT JOIN B ON A.Label = B.Label"));

        // dr-long-values #5 & #9: DISTINCTROW over AM (which holds Memo M & OLE Bn) returns all 4 matching AM rows.
        Assert.Equal(
            [["x"], ["x"], ["x"], ["x"]],
            ReadTextRows(db, "SELECT DISTINCTROW AM.Label FROM AM INNER JOIN B ON AM.Label = B.Label"));
        Assert.Equal(
            [["x"], ["x"], ["x"], ["x"]],
            ReadTextRows(db, "SELECT DISTINCTROW AM.Label FROM AM"));

        // dr-long-values #13: SELECT DISTINCT AM.Label, AM.M FROM AM fails ACE 3163 at open.
        using (BoundSelect? plan = BoundSelect.Prepare("SELECT DISTINCT AM.Label, AM.M FROM AM", db, out SqlFailure? bindFail))
        {
            Assert.Null(bindFail);
            using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? openFail);
            Assert.Null(cur);
            Assert.Equal(3163, openFail?.Number);
        }

        // dr-long-values #17: SELECT DISTINCT AM.Label, AM.Bn FROM AM fails ACE 3114.
        using (BoundSelect? plan = BoundSelect.Prepare("SELECT DISTINCT AM.Label, AM.Bn FROM AM", db, out SqlFailure? bindFail))
        {
            Assert.Null(plan);
            Assert.NotNull(bindFail);
            Assert.Equal(3114, bindFail!.Number);
            Assert.Equal("Cannot include Memo, OLE, or Hyperlink Object when you select unique values (AM.Bn).", bindFail.Message);
        }
    }

    [Fact]
    public void DistinctRow_dynaset_opens_and_unrecorded_shapes_stay_refused()
    {
        // evidence/r-sql-2-3/dr-updatable #5: Dynaset DISTINCTROW over join opens in contributing-source RowId order.
        var db = new SqlFixture(SelAccdbSha);
        using (BoundSelect? plan = BoundSelect.Prepare("SELECT DISTINCTROW A.Label, A.Hidden FROM A INNER JOIN B ON A.Label = B.Label", db, out SqlFailure? bindFail))
        {
            Assert.Null(bindFail);
            Assert.True(plan!.TryUpdatable(ResultKind.Dynaset, out string? updOpen), updOpen);
            using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Dynaset, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.NotNull(cur);
            Assert.Equal(
                [["x", "h"], ["x", "h"], ["x", "k"]],
                ReadAllTextRows(cur!));
        }

        // Unrecorded neighbours stay cleanly refused with NotModelled.DistinctRow: grouped DISTINCTROW and 2-of-3 proper subset.
        using (BoundSelect? grouped = BoundSelect.Prepare("SELECT DISTINCTROW A.Label, Count(*) AS C FROM A GROUP BY A.Label", db, out SqlFailure? gBind))
        {
            Assert.Null(gBind);
            using SelectCursor? cur = SelectCursor.Open(grouped!, db, ResultKind.Snapshot, out SqlFailure? gOpen);
            Assert.Null(cur);
            Assert.Equal("NotModelled.DistinctRow", gOpen?.NotModelled);
        }

        using (BoundSelect? subset = BoundSelect.Prepare("SELECT DISTINCTROW A.Label, B.Tag FROM (A INNER JOIN B ON A.Label = B.Label) INNER JOIN AM ON A.Label = AM.Label", db, out SqlFailure? sBind))
        {
            Assert.Null(sBind);
            using SelectCursor? cur = SelectCursor.Open(subset!, db, ResultKind.Snapshot, out SqlFailure? sOpen);
            Assert.Null(cur);
            Assert.Equal("NotModelled.DistinctRow", sOpen?.NotModelled);
        }

        using (BoundSelect? orderJoin = BoundSelect.Prepare("SELECT DISTINCTROW A.Label FROM A INNER JOIN B ON A.Label = B.Label ORDER BY B.Tag", db, out SqlFailure? oBind))
        {
            Assert.Null(oBind);
            using SelectCursor? cur = SelectCursor.Open(orderJoin!, db, ResultKind.Snapshot, out SqlFailure? oOpen);
            Assert.Null(cur);
            Assert.Equal("NotModelled.DistinctRow", oOpen?.NotModelled);
        }

        using (BoundSelect? rightJoin = BoundSelect.Prepare("SELECT DISTINCTROW A.Label FROM A RIGHT JOIN B ON A.Label = B.Label", db, out SqlFailure? rBind))
        {
            Assert.Null(rBind);
            using SelectCursor? cur = SelectCursor.Open(rightJoin!, db, ResultKind.Snapshot, out SqlFailure? rOpen);
            Assert.Null(cur);
            Assert.Equal("NotModelled.DistinctRow", rOpen?.NotModelled);
        }
    }

    // ---- Cluster 2: SqlBinder Field Type & Size Inference (r-sql-13b) ---------------------------------------------

    [Fact]
    public void Field_bearing_between_and_like_with_null_bind_as_integer_while_constants_stay_null_at_open()
    {
        // evidence/r-sql-13b/between-null-mixed-types #167[4].1, like-null-pattern-edges #97[3].1,
        // vs constant forms in r-expr-1b/cmp-between-in and r-expr-1/pat-06-null-and-operand-order.
        var db = new SqlFixture(Sql13bMainSha);

        using (BoundSelect? betweenField = BoundSelect.Prepare("SELECT n BETWEEN Null AND 5 AS r FROM BT", db, out SqlFailure? f1))
        {
            Assert.Null(f1);
            Assert.Equal(ColumnTypeRule.Bound, betweenField!.Columns[0].TypeRule);
            Assert.Equal(3, betweenField.Columns[0].FieldType);
        }

        using (BoundSelect? likeField = BoundSelect.Prepare("SELECT t LIKE Null AS r FROM LK", db, out SqlFailure? f2))
        {
            Assert.Null(f2);
            Assert.Equal(ColumnTypeRule.Bound, likeField!.Columns[0].TypeRule);
            Assert.Equal(3, likeField.Columns[0].FieldType);
        }

        using (BoundSelect? betweenConst = BoundSelect.Prepare("SELECT 5 BETWEEN 1 AND Null AS r FROM ONE", db, out SqlFailure? f3))
        {
            Assert.Null(f3);
            Assert.Equal(ColumnTypeRule.NullAtOpen, betweenConst!.Columns[0].TypeRule);
            using SelectCursor? cur = SelectCursor.Open(betweenConst, db, ResultKind.Snapshot, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.Equal(9, cur!.FieldType(0, out _));
        }

        using (BoundSelect? likeConst = BoundSelect.Prepare("SELECT 'a' LIKE Null AS r FROM ONE", db, out SqlFailure? f4))
        {
            Assert.Null(f4);
            Assert.Equal(ColumnTypeRule.NullAtOpen, likeConst!.Columns[0].TypeRule);
            using SelectCursor? cur = SelectCursor.Open(likeConst, db, ResultKind.Snapshot, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.Equal(9, cur!.FieldType(0, out _));
        }
    }

    [Fact]
    public void Scalar_subquery_operand_and_exists_vs_not_exists_size_match_ace16()
    {
        // evidence/r-sql-13b/sub-correlated-select-list #107[1].1: (SELECT Count(*) FROM JB) + 1 -> Type 4 (Long).
        // evidence/r-sql-13b/sub-exists-vs-in-null #57[1].2 (EXISTS -> Type 3, Size 4) vs #67[1].2 (NOT EXISTS -> Type 3, Size 2).
        var db = new SqlFixture(Sql13bMainSha);

        using (BoundSelect? plan = BoundSelect.Prepare("SELECT a, (SELECT Count(*) FROM JB) + 1 AS n FROM JA", db, out SqlFailure? bindFail))
        {
            Assert.Null(bindFail);
            Assert.Equal(ColumnTypeRule.Bound, plan!.Columns[1].TypeRule);
            Assert.Equal(4, plan.Columns[1].FieldType);
            Assert.Equal(
                [["1", "5"], ["2", "5"], [null, "5"], ["4", "5"]],
                ReadTextRows(db, "SELECT a, (SELECT Count(*) FROM JB) + 1 AS n FROM JA"));
        }

        using (BoundSelect? existsPlan = BoundSelect.Prepare("SELECT a, (EXISTS (SELECT 1 FROM JB WHERE JB.b = JA.a)) AS r FROM JA", db, out SqlFailure? ef))
        {
            Assert.Null(ef);
            Assert.Equal(3, existsPlan!.Columns[1].FieldType);
            Assert.Equal(4, existsPlan.Columns[1].Size);
        }

        using (BoundSelect? notExistsPlan = BoundSelect.Prepare("SELECT a, (NOT EXISTS (SELECT 1 FROM JB WHERE JB.b = JA.a)) AS r FROM JA", db, out SqlFailure? nef))
        {
            Assert.Null(nef);
            Assert.Equal(3, notExistsPlan!.Columns[1].FieldType);
            Assert.Null(notExistsPlan.Columns[1].Size); // expression type 3 defaults to Size 2 in DAO
        }
    }

    [Fact]
    public void Union_all_memo_widening_keeps_non_memo_first_arm_size()
    {
        // evidence/r-sql-13b/union-all-numeric-ladder #267[0].2 (yn UNION ALL m -> Type 12, Size 1)
        // and #277[0].2 (l UNION ALL m -> Type 12, Size 4).
        var db = new SqlFixture(Sql13bMainSha);

        using (BoundSelect? ynMemo = BoundSelect.Prepare("SELECT yn AS v FROM TB WHERE id = 1 UNION ALL SELECT m FROM TB WHERE id = 1", db, out SqlFailure? f1))
        {
            Assert.Null(f1);
            Assert.Equal(12, ynMemo!.Columns[0].FieldType);
            Assert.Equal(1, ynMemo.Columns[0].Size);
        }

        using (BoundSelect? longMemo = BoundSelect.Prepare("SELECT l AS v FROM SI WHERE id = 1 UNION ALL SELECT m FROM TB WHERE id = 1", db, out SqlFailure? f2))
        {
            Assert.Null(f2);
            Assert.Equal(12, longMemo!.Columns[0].FieldType);
            Assert.Equal(4, longMemo.Columns[0].Size);
        }

        // evidence/r-sql-1/union-types #370 (t UNION m -> 0) and #499 (t UNION ALL m -> 120 = 60*2 UTF-16 bytes).
        var sql1Db = new SqlFixture(Sql1AccdbMainSha);
        using (BoundSelect? textMemoAll = BoundSelect.Prepare("SELECT t AS v FROM S UNION ALL SELECT m FROM S", sql1Db, out SqlFailure? f3))
        {
            Assert.Null(f3);
            Assert.Equal(12, textMemoAll!.Columns[0].FieldType);
            Assert.Equal(120, textMemoAll.Columns[0].Size);
        }
        using (BoundSelect? textMemoDistinct = BoundSelect.Prepare("SELECT t AS v FROM S UNION SELECT m FROM S", sql1Db, out SqlFailure? f4))
        {
            Assert.Null(f4);
            Assert.Equal(12, textMemoDistinct!.Columns[0].FieldType);
            Assert.Equal(0, textMemoDistinct.Columns[0].Size);
        }
    }

    [Theory]
    [InlineData("Date", 8, 8, 8)]
    [InlineData("YesNo", 1, 1, 1)]
    [InlineData("SmallInt", 3, 3, 2)]
    [InlineData("Money", 5, 5, 8)]
    [InlineData("Binary ( 4 )", 9, 9, 0)]
    [InlineData("Value", 10, 0, 0)]
    public void Parameters_declared_type_names_and_binary_length_match_ace16(string typeSpec, int expectedParamType, int expectedFieldType, int expectedFieldSize)
    {
        // evidence/r-sql-13b/params-declared-type-names (#13..#431).
        var db = new SqlFixture(Sql13bMainSha);
        using BoundSelect? plan = BoundSelect.Prepare($"PARAMETERS pX {typeSpec}; SELECT pX AS v FROM ONE;", db, out SqlFailure? fail);
        Assert.Null(fail);
        Assert.NotNull(plan);
        Assert.Single(plan!.Parameters);
        Assert.Equal(expectedParamType, plan.Parameters[0].DaoType);
        Assert.Equal(expectedFieldType, plan.Columns[0].FieldType);
        Assert.Equal(expectedFieldSize, plan.Columns[0].Size);
    }

    [Theory]
    [InlineData("Object")]
    [InlineData("OLEObject")]
    public void Parameters_refused_type_names_fail_ace_3139(string typeName)
    {
        // evidence/r-sql-13b/params-declared-type-names: Object and OLEObject fail ACE 3139.
        var db = new SqlFixture(Sql13bMainSha);
        using BoundSelect? plan = BoundSelect.Prepare($"PARAMETERS pX {typeName}; SELECT pX AS v FROM ONE;", db, out SqlFailure? fail);
        Assert.Null(plan);
        Assert.Equal(3139, fail?.Number);
    }

    [Fact]
    public void Parameters_value_with_length_stays_refused_by_name()
    {
        var db = new SqlFixture(Sql13bMainSha);
        using BoundSelect? plan = BoundSelect.Prepare("PARAMETERS pX Value ( 4 ); SELECT pX AS v FROM ONE;", db, out SqlFailure? fail);
        Assert.Null(plan);
        Assert.Equal("NotModelled.ParameterLength", fail?.NotModelled);
    }

    // ---- Cluster 3: Jet [SELECT ...]. Derived, Saved Joins, Output Names, Params Limit, UNION, Coercions ----------

    [Fact]
    public void Jet_bracket_dot_derived_tables_and_derived_joins_and_duplicates_match_ace16()
    {
        // evidence/r-sql-13b/sub-derived-table-forms #35, #75, #85, #135.
        var db = new SqlFixture(Sql13bMainSha);

        // #35: [SELECT a FROM JA]. AS d
        Assert.Equal(
            [["1"], ["2"], [null], ["4"]],
            ReadTextRows(db, "SELECT d.a FROM [SELECT a FROM JA]. AS d"));

        // #75: derived LEFT JOIN derived
        Assert.Equal(
            [["1", "1"], ["1", "1"], ["2", null], [null, null], ["4", null]],
            ReadTextRows(db, "SELECT d.a, e.b FROM (SELECT a FROM JA) AS d LEFT JOIN (SELECT b FROM JB) AS e ON d.a = e.b"));

        // #85: duplicate column inside derived table renames first to Expr1000, keeps second as "a".
        Assert.Equal(
            [["1"], ["2"], [null], ["4"]],
            ReadTextRows(db, "SELECT d.a FROM (SELECT a, a FROM JA) AS d"));

        using (BoundSelect? innerDup = BoundSelect.Prepare("SELECT a, a FROM JA", db, out SqlFailure? dupFail))
        {
            Assert.Null(dupFail);
            Assert.Equal(["Expr1000", "a"], innerDup!.Columns.Select(c => c.Name).ToArray());
        }

        // Collision with existing Expr1001 stays refused rather than silently emitting duplicate names.
        using (BoundSelect? colliding = BoundSelect.Prepare("SELECT 1 AS Expr1001, a, a FROM JA", db, out SqlFailure? colFail))
        {
            Assert.Null(colliding);
            Assert.Equal("NotModelled.DuplicateOutputName", colFail?.NotModelled);
        }
    }

    [Fact]
    public void Saved_query_joins_and_duplicate_output_names_match_ace16()
    {
        // evidence/r-sql-1/b-saved-nesting #26 and r-sql-1/b-output-names #26, #46.
        using var db = new WritableSqlFixture(Sql1AccdbMainSha);

        // b-saved-nesting #26: QL AS a INNER JOIN QL2 AS b ON a.id = b.id
        using (BoundSelect? plan = BoundSelect.Prepare("SELECT a.id, b.id FROM QL AS a INNER JOIN QL2 AS b ON a.id = b.id", db, out SqlFailure? fail))
        {
            Assert.Null(fail);
            Assert.Equal(["a.id", "b.id"], plan!.Columns.Select(c => c.Name).ToArray());
            using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.Equal([["1", "1"], ["2", "2"]], ReadAllTextRows(cur!));
        }

        // b-output-names #26: SELECT L.*, R.lid, R.lid -> "id", "name", "Expr1001", "lid" preserving SourceTable/SourceField.
        using (BoundSelect? plan = BoundSelect.Prepare("SELECT L.*, R.lid, R.lid FROM L INNER JOIN R ON L.id = R.lid", db, out SqlFailure? fail))
        {
            Assert.Null(fail);
            Assert.Equal(["id", "name", "Expr1001", "lid"], plan!.Columns.Select(c => c.Name).ToArray());
            Assert.Equal("R", plan.Columns[2].SourceTable);
            Assert.Equal("lid", plan.Columns[2].SourceField);
            Assert.Equal("R", plan.Columns[3].SourceTable);
            Assert.Equal("lid", plan.Columns[3].SourceField);
        }

        // b-output-names #46: scalar subquery column types as Long (4).
        using (BoundSelect? plan = BoundSelect.Prepare("SELECT id, name, id + 1 AS e, name & 'x' AS f, (SELECT Max(qty) FROM R) AS g FROM L WHERE 1 = 0", db, out SqlFailure? fail))
        {
            Assert.Null(fail);
            Assert.Equal(4, plan!.Columns[4].FieldType);
        }
    }

    [Fact]
    public void Params_count_limit_allows_300_declared_and_254_used_and_fails_3360_at_255_used()
    {
        // evidence/r-sql-13b/params-count-limit (#42..#98):
        // 255..300 declared parameters with only 1 used succeed; 254 used succeed; 255+ used fail ACE 3360.
        var db = new SqlFixture(Sql13bMainSha);

        string decl300 = string.Join(", ", Enumerable.Range(1, 300).Select(i => $"p{i} Long"));
        using (BoundSelect? plan300Decl = BoundSelect.Prepare($"PARAMETERS {decl300}; SELECT x FROM ONE WHERE x = p1;", db, out SqlFailure? fDecl))
        {
            Assert.Null(fDecl);
            Assert.Null(plan300Decl!.ParametersFailure);
            Assert.Equal(300, plan300Decl.Parameters.Count);
        }

        string decl254 = string.Join(", ", Enumerable.Range(1, 254).Select(i => $"p{i} Long"));
        string use254 = string.Join(" OR ", Enumerable.Range(1, 254).Select(i => $"x = p{i}"));
        using (BoundSelect? plan254Used = BoundSelect.Prepare($"PARAMETERS {decl254}; SELECT x FROM ONE WHERE {use254};", db, out SqlFailure? f254))
        {
            Assert.Null(f254);
            Assert.Null(plan254Used!.ParametersFailure);
            Assert.Equal(254, plan254Used.Parameters.Count);
        }

        string decl255 = string.Join(", ", Enumerable.Range(1, 255).Select(i => $"p{i} Long"));
        string use255 = string.Join(" OR ", Enumerable.Range(1, 255).Select(i => $"x = p{i}"));
        using (BoundSelect? plan255Used = BoundSelect.Prepare($"PARAMETERS {decl255}; SELECT x FROM ONE WHERE {use255};", db, out SqlFailure? f255))
        {
            Assert.Null(f255);
            Assert.NotNull(plan255Used!.ParametersFailure);
            Assert.Equal(3360, plan255Used.ParametersFailure!.Number);
            Assert.Equal("Query is too complex.", plan255Used.ParametersFailure.Message);
        }
    }

    [Fact]
    public void Union_dedup_cross_type_handles_csng_date_long_and_all_text_literal_sizes()
    {
        // evidence/r-sql-13b/union-dedup-cross-type #45, #75, #85, #95, #105, #135.
        var db = new SqlFixture(Sql13bMainSha);

        // #45: CSng(1) UNION CDbl(1) -> Type 7, Size 8, 1 deduplicated row.
        using (BoundSelect? p45 = BoundSelect.Prepare("SELECT CSng(1) AS v FROM ONE UNION SELECT CDbl(1) FROM ONE", db, out SqlFailure? f45))
        {
            Assert.Null(f45);
            Assert.Equal(7, p45!.Columns[0].FieldType);
            Assert.Equal(8, p45.Columns[0].Size);
            using SelectCursor? cur = SelectCursor.Open(p45, db, ResultKind.Snapshot, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.Single(ReadAllTextRows(cur!));
        }

        // #135: CSng(0.1) UNION CDbl(0.1) -> Type 7, Size 8, 2 distinct IEEE754 rows.
        using (BoundSelect? p135 = BoundSelect.Prepare("SELECT CSng(0.1) AS v FROM ONE UNION SELECT CDbl(0.1) FROM ONE", db, out SqlFailure? f135))
        {
            Assert.Null(f135);
            Assert.Equal(7, p135!.Columns[0].FieldType);
            Assert.Equal(8, p135.Columns[0].Size);
            using SelectCursor? cur = SelectCursor.Open(p135, db, ResultKind.Snapshot, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.Equal(2, ReadAllTextRows(cur!).Count);
        }

        // #75, #85, #95: all-expression Text/Null UNIONs report Type 10, Size 255.
        foreach (string sql in new[]
        {
            "SELECT '' AS v FROM ONE UNION SELECT Null FROM ONE",
            "SELECT 'a' AS v FROM ONE UNION SELECT 'A' FROM ONE",
            "SELECT 'a' AS v FROM ONE UNION SELECT 'a ' FROM ONE",
        })
        {
            using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? fail);
            Assert.Null(fail);
            Assert.Equal(10, plan!.Columns[0].FieldType);
            Assert.Equal(255, plan.Columns[0].Size);
        }

        // #105: Date + Long UNION -> Type 10, Size 255, 2 rows.
        using (BoundSelect? p105 = BoundSelect.Prepare("SELECT #2024-01-01# AS v FROM ONE UNION SELECT 45292 FROM ONE", db, out SqlFailure? f105))
        {
            Assert.Null(f105);
            Assert.Equal(10, p105!.Columns[0].FieldType);
            Assert.Equal(255, p105.Columns[0].Size);
            using SelectCursor? cur = SelectCursor.Open(p105, db, ResultKind.Snapshot, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.Equal(2, ReadAllTextRows(cur!).Count);
        }

        // evidence/r-q126-order-agg-union/union-types-core-{accdb,mdb} (u56): CSng(...) UNION Text widens to Text (10, Size 255).
        using (BoundSelect? csngText = BoundSelect.Prepare("SELECT CSng(1) AS v FROM ONE UNION SELECT '1' FROM ONE", db, out SqlFailure? csngFail))
        {
            Assert.Null(csngFail);
            Assert.Equal(10, csngText!.Columns[0].FieldType);
            Assert.Equal(255, csngText.Columns[0].Size);
        }
    }

    [Fact]
    public void SqlParameters_bit_and_datetime_adapt_empty_date_and_numeric_strings()
    {
        // evidence/r-sql-13b/params-value-readback (#114, #138, #188) and params-values-other (#46, #110).
        var bitParam = new QueryParameter("pB", 1, Declared: true, FieldType: 1);
        var dtParam = new QueryParameter("pD", 8, Declared: true, FieldType: 8);
        var ctx = new SqlFixture(Sql13bMainSha).Context;

        // Bit from Empty -> VT_I2 0 (#138).
        var empty = new NativeVariant { Vt = (ushort)VarType.Empty };
        Assert.Null(SqlParameters.Adapt(bitParam, empty, ctx, out NativeVariant bitEmpty));
        Assert.Equal((ushort)VarType.I2, bitEmpty.Vt);
        Assert.Equal(0, (short)bitEmpty.Int64);

        // Bit from VT_DATE 45292.5 -> VT_I2 -1 (#110), VT_DATE 0 -> VT_I2 0.
        var dateNonZero = new NativeVariant { Vt = (ushort)VarType.Date, Double = 45292.5 };
        Assert.Null(SqlParameters.Adapt(bitParam, dateNonZero, ctx, out NativeVariant bitDate));
        Assert.Equal((ushort)VarType.I2, bitDate.Vt);
        Assert.Equal(-1, (short)bitDate.Int64);

        var dateZero = new NativeVariant { Vt = (ushort)VarType.Date, Double = 0.0 };
        Assert.Null(SqlParameters.Adapt(bitParam, dateZero, ctx, out NativeVariant bitDateZero));
        Assert.Equal((ushort)VarType.I2, bitDateZero.Vt);
        Assert.Equal(0, (short)bitDateZero.Int64);

        // Bit from numeric text "5" / "12" -> VT_I2 -1 (#114 / #46); "abc" -> 3421.
        using OwnedVariant s5 = OwnedVariant.FromText("5");
        Assert.Null(SqlParameters.Adapt(bitParam, *s5.Pointer, ctx, out NativeVariant bit5));
        Assert.Equal((ushort)VarType.I2, bit5.Vt);
        Assert.Equal(-1, (short)bit5.Int64);

        using OwnedVariant s12 = OwnedVariant.FromText("12");
        Assert.Null(SqlParameters.Adapt(bitParam, *s12.Pointer, ctx, out NativeVariant bit12));
        Assert.Equal((ushort)VarType.I2, bit12.Vt);
        Assert.Equal(-1, (short)bit12.Int64);

        using OwnedVariant sBad = OwnedVariant.FromText("abc");
        SqlFailure? badFail = SqlParameters.Adapt(bitParam, *sBad.Pointer, ctx, out _);
        Assert.NotNull(badFail);
        Assert.Equal(3421, badFail!.Number);

        // DateTime from Empty -> VT_DATE 0 (#188).
        Assert.Null(SqlParameters.Adapt(dtParam, empty, ctx, out NativeVariant dtEmpty));
        Assert.Equal((ushort)VarType.Date, dtEmpty.Vt);
        Assert.Equal(0.0, dtEmpty.Double);
    }

    [Fact]
    public void ActionExecutor_threads_allowEmptyLongBinary_only_for_ado_command()
    {
        // evidence/r-wire/ado-command-parameters #461/#632,
        // evidence/r-q101-ready-gate/ado-appendchunk-and-binary-cursor-accdb (ac0e9be10d.a1 page 45), vs
        // evidence/r-wire/ado-getrows-tags #296:
        // ActionErrorSource.Database keeps default allowEmptyLongBinary=false (stores Null and succeeds),
        // while ActionErrorSource.AdoCommand threads allowEmptyLongBinary=true and writes the recorded
        // 12-byte non-null 0-byte inline OLE header (00 00 00 80 00 00 00 00 00 00 00 00) on ACCDB.
        using var db = new WritableSqlFixture(WireBlankSha);
        nint arr = SafeArrays.Create(VarType.UI1, (0, 0));
        try
        {
            var id1 = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 };
            var id2 = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 2 };
            var emptyBytes = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = arr };

            ActionOutcome daoIns = ActionExecutor.Execute(
                "PARAMETERS pI Long, pV LongBinary; INSERT INTO W (ID, FOle) VALUES (pI, pV);",
                db,
                options: 128,
                parameters: [id1, emptyBytes],
                source: ActionErrorSource.Database);
            Assert.True(daoIns.Succeeded, daoIns.Failure?.ToString());
            Assert.Equal(1, daoIns.RecordsAffected);
            Assert.Equal([[null]], ReadTextRows(db, "SELECT FOle FROM W WHERE ID = 1"));

            ActionOutcome adoCmdIns = ActionExecutor.Execute(
                "PARAMETERS pI Long, pV LongBinary; INSERT INTO W (ID, FOle) VALUES (pI, pV);",
                db,
                options: 128,
                parameters: [id2, emptyBytes],
                source: ActionErrorSource.AdoCommand);
            Assert.True(adoCmdIns.Succeeded, adoCmdIns.Failure?.ToString());
            Assert.Equal(1, adoCmdIns.RecordsAffected);

            using BoundSelect? sel = BoundSelect.Prepare("SELECT FOle FROM W WHERE ID = 2", db, out SqlFailure? bindFail);
            Assert.Null(bindFail);
            using SelectCursor? cur = SelectCursor.Open(sel!, db, ResultKind.Snapshot, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
            Assert.Equal(VarType.Array | VarType.UI1, v.Type);
            Assert.NotEqual(0, v.Pointer);
            (int Lower, int Count)[] shape = SafeArrays.Shape(v.Pointer);
            Assert.Single(shape);
            Assert.Equal((0, 0), shape[0]);
        }
        finally
        {
            using OwnedVariant owned = OwnedVariant.TakeArray(arr, VarType.UI1);
        }
    }

    private static List<string?[]> ReadTextRows(ISqlDatabase db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        Assert.NotNull(plan);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? openFail);
        Assert.Null(openFail);
        Assert.NotNull(cur);
        return ReadAllTextRows(cur!);
    }

    private static List<string?[]> ReadAllTextRows(SelectCursor cur)
    {
        var rows = new List<string?[]>();
        int cols = cur.Columns.Count;
        for (MoveOutcome m = cur.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            var row = new string?[cols];
            for (int i = 0; i < cols; i++)
            {
                Assert.True(cur.Read(i, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
                row[i] = FormatVariant(v);
            }
            rows.Add(row);
        }
        return rows;
    }

    private static string? FormatVariant(in NativeVariant v) => v.Type switch
    {
        VarType.Null or VarType.Empty => null,
        VarType.Bstr => v.Pointer == 0 ? "" : new string(Bstrs.Chars(v.Pointer)),
        VarType.I4 => ((int)v.Int64).ToString(System.Globalization.CultureInfo.InvariantCulture),
        VarType.I2 => ((short)v.Int64).ToString(System.Globalization.CultureInfo.InvariantCulture),
        VarType.Bool => ((short)v.Int64 != 0 ? -1 : 0).ToString(System.Globalization.CultureInfo.InvariantCulture),
        VarType.R8 => v.Double.ToString(System.Globalization.CultureInfo.InvariantCulture),
        VarType.R4 => BitConverter.Int32BitsToSingle((int)v.Int64).ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => v.Type.ToString(),
    };
}
