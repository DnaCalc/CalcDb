using CalcDb.Expressions;
using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 81 ACE 16 parity regression tests for <c>CalcDb.Sql</c> (<c>W-06</c>, <c>W-07</c>, <c>R-EXPR-1</c>,
/// <c>R-SQL-1</c>, <c>R-DDL-1</c>), replaying the exact sealed ACE 16 records targeted in Wave 81 Track 1.
/// </summary>
public sealed unsafe class Wave81SqlAceParityTests
{
    private const string Expr1MainAccdb = "04a50670cf8352110bd1d9ed48ff1033bfb94340e524c5dcc16b01c6a5475a54";
    private const string Expr1Main2Accdb = "7ed546fef3762795c4ed1383d2003850dce1c42fee8be0e38d8072a0e7158df0";
    private const string Expr1bMainAccdb = "6f70f90da3388c4a27c3c518ba774019a9419ae45c5e5a060bdae5ccc039c337";
    private const string DefCatTxnRelAccdb = "35a5476c66ac933457a4d71bb52c15e87206924a81929dca575fc1b7bc7784d3";
    private const string DefSqlAccdb = "c654a4d6142d98748ef099461d0ee4b116a784449653052206edad0c65910b70";

    // 1.1 r-expr-1b/arith-overflow-promotion (8e33d497ff.a1 call 32[0].1[0].1): CLng(-2147483648) - CLng(1) -> Field.Type = 4, Value = Overflow (6).
    [Fact]
    public void Long_minus_long_overflow_has_field_type_4_and_overflow_on_value()
    {
        var db = new SqlFixture(Expr1bMainAccdb);
        using BoundSelect? plan = BoundSelect.Prepare(
            "SELECT CLng(-2147483648) - CLng(1) AS v, VarType(CLng(-2147483648) - CLng(1)) AS vt, TypeName(CLng(-2147483648) - CLng(1)) AS tn FROM One",
            db,
            out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? rs = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? openFail);
        Assert.Null(openFail);
        Assert.False(rs!.Eof);

        Assert.Equal(4, rs.FieldType(0, out string? open));
        Assert.Null(open);
        Assert.False(rs.Read(0, out _, out SqlFailure? readFail));
        Assert.NotNull(readFail);
        Assert.Equal(6, readFail!.Number);

        Assert.True(rs.Read(1, out NativeVariant vt, out _));
        Assert.Equal(5, (int)vt.Int64);
        Assert.True(rs.Read(2, out NativeVariant tn, out _));
        Assert.Equal("Double", Bstrs.Chars(tn.Pointer).ToString());
    }

    // 1.2 r-expr-1/a-null-empty-error-literals (fe6064464b.a1 calls 30[0].1[0].1, 34[0].1[0].1): IsError(1) & IsError(Null) -> Field.Type = 3, Value = 0.
    [Theory]
    [InlineData("SELECT IsError(1) FROM One")]
    [InlineData("SELECT IsError(Null) FROM One")]
    public void IsError_has_field_type_3_and_value_0(string sql)
    {
        var db = new SqlFixture(Expr1Main2Accdb);
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? rs = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? openFail);
        Assert.Null(openFail);
        Assert.False(rs!.Eof);

        Assert.Equal(3, rs.FieldType(0, out string? open));
        Assert.Null(open);
        Assert.True(rs.Read(0, out NativeVariant v, out SqlFailure? readFail), readFail?.ToString());
        Assert.Equal((ushort)VarType.I2, v.Vt);
        Assert.Equal(0, (short)v.Int64);
    }

    // 1.3 r-expr-1/b-mixed-precedence (b8da1929d2.a1 calls 10[0].1[14].1, 10[0].1[15].1): M Decimal(38,0) + C and C + M -> Field.Type = 20.
    [Fact]
    public void Stored_decimal_scale_0_plus_currency_has_field_type_20()
    {
        var db = new SqlFixture(Expr1Main2Accdb);
        using BoundSelect? plan = BoundSelect.Prepare(
            "SELECT M + C AS e14, C + M AS e15, M + L AS e16, M * L AS e17 FROM Vals",
            db,
            out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? rs = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? openFail);
        Assert.Null(openFail);
        Assert.False(rs!.Eof);

        Assert.Equal(20, rs.FieldType(0, out _));
        Assert.Equal(20, rs.FieldType(1, out _));
        Assert.Equal(20, rs.FieldType(2, out string? open2));
        Assert.Null(open2);
        Assert.Equal(20, rs.FieldType(3, out string? open3));
        Assert.Null(open3);
        // Scale-0 M + C / C + M keeps InnerMatchesDao=false and unset static DecimalScale (r-expr-1/b-mixed-precedence has Null M).
        Assert.Equal(ColumnTypeRule.NotModelled, plan!.Columns[0].TypeRule);
        Assert.Null(plan.Columns[0].DecimalScale);
        Assert.Equal(ColumnTypeRule.NotModelled, plan.Columns[1].TypeRule);
        Assert.Null(plan.Columns[1].DecimalScale);
    }

    // 1.4 r-expr-1/b-integer-widening (f50cf473da.a1 calls 106[0].1[1].1, 106[1].1[1].1) &
    //     r-def-expr-sql/expr-bigint-stored-arith (900de097f5.a1 call 107[0].1[0].1): BigInt + DecimalLiteral -> Field.Type = 16, InnerMatchesDao = false.
    [Fact]
    public void BigInt_plus_decimal_literal_has_field_type_16_and_inner_matches_dao_false()
    {
        var db = new SqlFixture(Expr1MainAccdb);
        using BoundSelect? plan = BoundSelect.Prepare("SELECT ID, LL + 0.5 AS v FROM Big ORDER BY ID", db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        ResultColumn vCol = plan!.Columns[1];
        Assert.Equal(16, vCol.FieldType);
        Assert.Equal(ColumnTypeRule.NotModelled, vCol.TypeRule);

        using SelectCursor? rs = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? openFail);
        Assert.Null(openFail);
        Assert.False(rs!.Eof);
        Assert.Equal(16, rs.FieldType(1, out _));
        // evidence/r-expr-1/b-integer-widening (f50cf473da.a1 calls 361, 376) &
        // evidence/r-q78-dao-inproc-ready-gate/bigint-decimal-overflow-and-cdec-2arg (1482e5369b.a1):
        // Row 1 (LL = Int64.MaxValue): LL + 0.5 has hi32 != 0 -> DAO 3464; Row 2 (LL = -1): -0.5 rounds to VT_I8 0.
        Assert.False(rs.Read(1, out _, out SqlFailure? readFail));
        Assert.False(readFail!.IsNotModelled, readFail.ToString());
        Assert.Equal(3464, readFail.Number);
        Assert.Equal(CalcDb.Isam.MoveOutcome.Moved, rs.MoveNext());
        Assert.False(rs.Eof);
        Assert.True(rs.Read(1, out NativeVariant row2Val, out SqlFailure? row2Fail), row2Fail?.ToString());
        Assert.Equal((ushort)VarType.I8, row2Val.Vt);
        Assert.Equal(0L, row2Val.Int64);

        // Sealed in r-q129-expr-funcs/scalar-decimal-and-null-args-accdb (bg_mul): BigInt * Decimal evaluates in Decimal.
        using BoundSelect? mulPlan = BoundSelect.Prepare("SELECT ID, LL * 0.5 AS v FROM Big ORDER BY ID", db, out SqlFailure? mulBindFail);
        Assert.Null(mulBindFail);
        using SelectCursor? mulRs = SelectCursor.Open(mulPlan!, db, ResultKind.Snapshot, out SqlFailure? mulOpenFail);
        Assert.Null(mulOpenFail);
        Assert.True(mulRs!.Read(1, out NativeVariant mulVal, out SqlFailure? mulReadFail), mulReadFail?.ToString());
        Assert.Equal((ushort)VarType.Decimal, mulVal.Vt);
    }

    // 1.5 r-expr-1/b-plus-versus-concat (b0f05ab3a9.a1 calls 102, 110, 125, 133, 148, 156):
    //     [pe] + 7 and [pe] + [pe] -> Field.Type = 7 (Double), [pe] & 'x' -> Field.Type = 10 (Text).
    [Theory]
    [InlineData("SELECT [pe] + 7 AS v FROM One", 7)]
    [InlineData("SELECT [pe] + [pe] AS v FROM One", 7)]
    [InlineData("SELECT [pe] & 'x' AS v FROM One", 10)]
    public void Undeclared_parameter_plus_and_concat_match_ace_field_types(string sql, int expectedFieldType)
    {
        var db = new SqlFixture(Expr1MainAccdb);
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);

        NativeVariant nullVal = new() { Vt = (ushort)VarType.Null };
        using SelectCursor? rs = SelectCursor.Open(plan!, db, ResultKind.Snapshot, [nullVal], out SqlFailure? openFail);
        Assert.Null(openFail);
        Assert.False(rs!.Eof);
        Assert.Equal(expectedFieldType, rs.FieldType(0, out _));

        Assert.True(rs.Read(0, out NativeVariant v, out SqlFailure? readFail), readFail?.ToString());
        if (expectedFieldType == 10)
        {
            Assert.Equal("x", Bstrs.Chars(v.Pointer).ToString());
        }
        else
        {
            Assert.Equal((ushort)VarType.Null, v.Vt);
        }
    }

    // 4.1 r-expr-1/bind-names-and-literals (6d103e5942.a1 call 61): SELECT NoSuchFunc(1) FROM One -> 3085.
    [Fact]
    public void NoSuchFunc_in_select_fails_3085_with_exact_description()
    {
        var db = new SqlFixture(Expr1MainAccdb);
        using BoundSelect? plan = BoundSelect.Prepare("SELECT NoSuchFunc(1) FROM One", db, out SqlFailure? bindFail);
        Assert.Null(plan);
        Assert.NotNull(bindFail);
        Assert.False(bindFail!.IsNotModelled, bindFail.ToString());
        Assert.Equal(3085, bindFail.Number);
        Assert.Equal("Undefined function 'NoSuchFunc' in expression.", bindFail.Message);
    }

    // 4.2 r-expr-1b/cond-switch-choose-forms (393479eddd.a1 call 127): 20-pair Switch 3075 omits final closing ')'.
    [Fact]
    public void Twenty_pair_switch_3075_omits_final_closing_paren_while_iif_keeps_it()
    {
        var db = new SqlFixture(Expr1bMainAccdb);
        const string switch20 = "Switch(False, 1, False, 2, False, 3, False, 4, False, 5, False, 6, False, 7, False, 8, False, 9, False, 10, False, 11, False, 12, False, 13, False, 14, False, 15, False, 16, False, 17, False, 18, False, 19, True, 20)";
        using (BoundSelect? plan = BoundSelect.Prepare($"SELECT {switch20} AS v FROM One", db, out SqlFailure? fail))
        {
            Assert.Null(plan);
            Assert.NotNull(fail);
            Assert.Equal(3075, fail!.Number);
            Assert.True(fail.ExcerptExact);
            Assert.Equal(
                $"Expression too complex in query expression '{switch20[..^1]}'.",
                fail.Message);
        }

        // Regression guard: r-expr-1b/cond-iif-forms 20-deep IIf keeps its final closing ')'.
        string iif20 = "1";
        for (int i = 0; i < 20; i++)
        {
            iif20 = $"IIf(True, {iif20}, 0)";
        }
        using (BoundSelect? plan = BoundSelect.Prepare($"SELECT {iif20} AS v FROM One", db, out SqlFailure? fail))
        {
            Assert.Null(plan);
            Assert.NotNull(fail);
            Assert.Equal(3075, fail!.Number);
            Assert.Equal($"Expression too complex in query expression '{iif20}'.", fail.Message);
        }
    }

    // 4.3 r-expr-1b/null-propagation-functions (b2d04aed9f.a1 calls 95, 99): InStrRev(Null, 'a') & InStrRev('a', Null) -> 3464 at open.
    [Theory]
    [InlineData("SELECT InStrRev(Null, 'a') FROM One")]
    [InlineData("SELECT InStrRev('a', Null) FROM One")]
    public void InStrRev_with_null_operand_fails_3464_at_open(string sql)
    {
        var db = new SqlFixture(Expr1bMainAccdb);
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? rs = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? openFail);
        Assert.Null(rs);
        Assert.NotNull(openFail);
        Assert.False(openFail!.IsNotModelled, openFail.ToString());
        Assert.Equal(3464, openFail.Number);
        Assert.Equal(SqlMessages.DataTypeMismatch, openFail.Message);
    }

    // 4.4 r-def-expr-sql/expr-bigint-stored-compare-convert (014eddcefe.a1 call 186[0].1[1].2) &
    //     r-fix-expr-sql/bigint-stored-compare-convert (30231878df.a1 calls 320[0..1]): Hex(B) on stored BigInt.
    [Fact]
    public void Stored_bigint_hex_returns_uppercase_64bit_hex_string()
    {
        using var db = new WritableSqlFixture(DefSqlAccdb);
        Assert.True(ActionExecutor.Execute("CREATE TABLE Bg (ID LONG CONSTRAINT PK_Bg PRIMARY KEY, B BIGINT)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Bg (ID, B) VALUES (1, 9223372036854775807)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Bg (ID, B) VALUES (3, 5)", db, options: 128).Succeeded);

        using BoundSelect? plan = BoundSelect.Prepare("SELECT ID, Hex(B) AS v FROM Bg WHERE ID In (1, 3) ORDER BY ID", db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? rs = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? openFail);
        Assert.Null(openFail);

        Assert.False(rs!.Eof);
        Assert.Equal(10, rs.FieldType(1, out _));
        Assert.True(rs.Read(1, out NativeVariant v1, out _));
        Assert.Equal("7FFFFFFFFFFFFFFF", Bstrs.Chars(v1.Pointer).ToString());
        rs.MoveNext();

        Assert.False(rs.Eof);
        Assert.True(rs.Read(1, out NativeVariant v3, out _));
        Assert.Equal("5", Bstrs.Chars(v3.Pointer).ToString());
        rs.MoveNext();
        Assert.True(rs.Eof);
    }

    // 2. r-def-cat-txn/cat-drop-table-in-relation (53e902b4c1.a1 calls 13, 26, 39),
    //    r-fix-cat-txn/cat-drop-table-in-relation (a4ef5f985a.a1 calls 20, 40, 60, 82-93),
    //    r-def-expr-sql/ddl-drop-and-missing-objects (calls 62, 67, 72, 77):
    //    DROP TABLE Parent fails 3281; DROP TABLE Child succeeds and removes R_Child;
    //    dropping all remaining children unblocks DROP TABLE Parent.
    [Fact]
    public void Drop_table_on_child_side_of_relationship_succeeds_and_removes_relation_while_parent_fails_3281()
    {
        using var db = new WritableSqlFixture(DefCatTxnRelAccdb);

        // Parent is primary side of R_CD, R_Child, R_CU -> 3281.
        ActionOutcome dropParent1 = ActionExecutor.Execute("DROP TABLE Parent", db, options: 128);
        Assert.False(dropParent1.Succeeded);
        Assert.Equal(3281, dropParent1.Failure?.Number);
        Assert.Equal(SqlMessages.CannotDeleteRelatedObject, dropParent1.Failure?.Message);

        // Child is foreign/child side of R_Child only -> succeeds and removes R_Child.
        ActionOutcome dropChild = ActionExecutor.Execute("DROP TABLE Child", db, options: 128);
        Assert.True(dropChild.Succeeded, dropChild.Failure?.ToString());
        Assert.Null(db.Table("Child"));
        Assert.False(db.HasRelationshipNamed("Parent", "R_Child"));
        Assert.True(db.HasRelationshipNamed("Parent", "R_CD"));
        Assert.True(db.HasRelationshipNamed("Parent", "R_CU"));

        // SELECT * FROM Child now fails 3078 (r-fix-cat-txn call 93).
        using (BoundSelect? missing = BoundSelect.Prepare("SELECT * FROM Child ORDER BY ID", db, out SqlFailure? selFail))
        {
            Assert.Null(missing);
            Assert.NotNull(selFail);
            Assert.Equal(3078, selFail!.Number);
        }

        // Parent still participates in R_CD and R_CU -> still 3281 (r-fix-cat-txn call 60).
        ActionOutcome dropParent2 = ActionExecutor.Execute("DROP TABLE Parent", db, options: 128);
        Assert.False(dropParent2.Succeeded);
        Assert.Equal(3281, dropParent2.Failure?.Number);

        // Dropping remaining child tables ChildCD and ChildCU unblocks DROP TABLE Parent (r-def-expr-sql/ddl-drop-and-missing-objects calls 72, 77).
        Assert.True(ActionExecutor.Execute("DROP TABLE ChildCD", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("DROP TABLE ChildCU", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("DROP TABLE Parent", db, options: 128).Succeeded);
        Assert.Null(db.Table("Parent"));
    }
}
