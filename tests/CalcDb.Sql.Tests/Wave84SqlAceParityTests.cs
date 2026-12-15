using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Values.Windows;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 84 ACE 16 SQL parity tests (<c>W-06/W-07/R-EXPR-1/R-SQL-1/R-DDL-1</c>):
/// <list type="bullet">
///   <item>Cluster 1: <c>r-expr-1b/route-action-query-expressions</c>, <c>r-expr-1/a-parameter-inputs</c>,
///     <c>r-expr-1/b-floating-fidelity</c>, <c>r-expr-1/c-date-payloads</c>.</item>
///   <item>Cluster 2: <c>r-wire/create-sql</c> (<c>FBool</c> 0.5 -> False), <c>r-wire/param-select-money-date-bool-decimal</c>
///     &amp; <c>create-param</c> (Decimal parameter 3139), <c>r-def-expr-sql/str-stored-instr-strcomp</c>,
///     <c>str-self-join-equality-classes</c>, <c>str-parameter-compare-and-length</c>, <c>str-sql-text-edge-bytes</c>.</item>
///   <item>Cluster 3: <c>r-def-cat-txn/cx-ddl-complex-keywords</c>.</item>
/// </list>
/// </summary>
public sealed class Wave84SqlAceParityTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string Expr1MainSha = "04a50670cf8352110bd1d9ed48ff1033bfb94340e524c5dcc16b01c6a5475a54";
    private const string Expr1bMainSha = "6f70f90da3388c4a27c3c518ba774019a9419ae45c5e5a060bdae5ccc039c337";
    private const string DefExprSqlMainSha = "c654a4d6142d98748ef099461d0ee4b116a784449653052206edad0c65910b70";
    private const int DbFailOnError = 128;

    [Fact]
    public void Insert_select_without_failOnError_stores_null_on_error_rows_and_excludes_from_records_affected()
    {
        // evidence/r-expr-1b/route-action-query-expressions (92a71c40cb.a1 #26..#29, #38..#47, #56):
        using var db = new WritableSqlFixture(Expr1bMainSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE W (ID LONG CONSTRAINT PK_W PRIMARY KEY, V TEXT(50))", db).Succeeded);

        // #26: INSERT INTO W (ID, V) SELECT ID + 100, CStr(CInt(T)) FROM Mx (without dbFailOnError)
        ActionOutcome ins = ActionExecutor.Execute("INSERT INTO W (ID, V) SELECT ID + 100, CStr(CInt(T)) FROM Mx", db, options: 0);
        Assert.True(ins.Succeeded, ins.Failure?.ToString());
        Assert.Equal(2, ins.RecordsAffected);

        List<(int Id, string? V)> rows = ReadIdTextRows(db, "SELECT ID, V FROM W ORDER BY ID");
        Assert.Equal(
            [(101, "7"), (102, null), (103, null), (104, null), (105, "12")],
            rows);

        // #38: UPDATE W SET V = CStr(1 / (ID - ID)) -> RecordsAffected = 0, all rows V = Null
        ActionOutcome upd0 = ActionExecutor.Execute("UPDATE W SET V = CStr(1 / (ID - ID))", db, options: 0);
        Assert.True(upd0.Succeeded, upd0.Failure?.ToString());
        Assert.Equal(0, upd0.RecordsAffected);
        Assert.All(ReadIdTextRows(db, "SELECT ID, V FROM W ORDER BY ID"), r => Assert.Null(r.V));

        // #56: sandboxed Environ fails 3085
        ActionOutcome envFail = ActionExecutor.Execute("UPDATE W SET V = Environ('PATH')", db, options: 0);
        Assert.False(envFail.Succeeded);
        Assert.Equal(3085, envFail.Failure?.Number);
    }

    [Fact]
    public unsafe void Undeclared_bare_parameter_field_type_is_0_for_null_and_10_for_bstr()
    {
        // evidence/r-expr-1/a-parameter-inputs (d375f6c653.a1 #160..#256):
        // SELECT [pv] AS v, IsNull([pv]) AS n FROM One
        using var db = new WritableSqlFixture(Expr1MainSha);
        using BoundSelect? plan = BoundSelect.Prepare("SELECT [pv] AS v, IsNull([pv]) AS n FROM One", db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        Assert.NotNull(plan);

        // VT_NULL -> Field.Type = 0
        NativeVariant nullParam = new() { Vt = (ushort)VarType.Null };
        using (SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, [nullParam], out SqlFailure? openFail))
        {
            Assert.Null(openFail);
            Assert.NotNull(cur);
            Assert.Equal(0, cur!.FieldType(0, out string? open0));
            Assert.Null(open0);
            Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
            Assert.True(cur.Read(0, out NativeVariant v, out _));
            Assert.Equal((ushort)VarType.Null, v.Vt);
        }

        // VT_BSTR "abc" -> Field.Type = 10
        using OwnedVariant textParam = OwnedVariant.FromText("abc");
        using (SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, [*textParam.Pointer], out SqlFailure? openFail))
        {
            Assert.Null(openFail);
            Assert.NotNull(cur);
            Assert.Equal(10, cur!.FieldType(0, out string? open0));
            Assert.Null(open0);
            Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
            Assert.True(cur.Read(0, out NativeVariant v, out _));
            Assert.Equal((ushort)VarType.Bstr, v.Vt);
            Assert.Equal("abc", Bstrs.Chars(v.Pointer).ToString());
        }
    }

    [Fact]
    public unsafe void Floating_fidelity_undeclared_param_comparison_and_tail_queries()
    {
        // evidence/r-expr-1/b-floating-fidelity (b3769829ab.a1 #95..#177)
        using var db = new WritableSqlFixture(Expr1MainSha);
        using BoundSelect? paramPlan = BoundSelect.Prepare("SELECT [u] AS v, [u] = 0 AS z FROM One", db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        Assert.NotNull(paramPlan);

        AssertUndeclaredFloatParam(db, paramPlan!, "-0", expectedZ: -1);
        AssertUndeclaredFloatParam(db, paramPlan!, "4.94065645841247E-324", expectedZ: 0);
        AssertUndeclaredFloatParam(db, paramPlan!, "1.401298E-45", expectedZ: 0);

        // "nan", "inf", "-inf" -> OpenRecordset fails 3464
        foreach (string bad in new[] { "nan", "inf", "-inf" })
        {
            using OwnedVariant p = OwnedVariant.FromText(bad);
            using SelectCursor? cur = SelectCursor.Open(paramPlan!, db, ResultKind.Snapshot, [*p.Pointer], out SqlFailure? openFail);
            Assert.Null(cur);
            Assert.NotNull(openFail);
            Assert.False(openFail!.IsNotModelled);
            Assert.Equal(3464, openFail.Number);
        }

        // #166: SELECT CSng(0.1) = 0.1 FROM One -> Type 3, -1
        using (BoundSelect? p166 = BoundSelect.Prepare("SELECT CSng(0.1) = 0.1 FROM One", db, out SqlFailure? f166))
        {
            Assert.Null(f166);
            using SelectCursor? cur = SelectCursor.Open(p166!, db, ResultKind.Snapshot, out SqlFailure? of166);
            Assert.Null(of166);
            Assert.Equal(3, cur!.FieldType(0, out _));
            Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
            Assert.True(cur.Read(0, out NativeVariant v, out _));
            Assert.Equal((short)-1, (short)v.Int64);
        }

        // #174: SELECT -0.0 FROM One -> Type 4, VT_I4 0
        using (BoundSelect? p174 = BoundSelect.Prepare("SELECT -0.0 FROM One", db, out SqlFailure? f174))
        {
            Assert.Null(f174);
            using SelectCursor? cur = SelectCursor.Open(p174!, db, ResultKind.Snapshot, out SqlFailure? of174);
            Assert.Null(of174);
            Assert.Equal(4, cur!.FieldType(0, out _));
            Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
            Assert.True(cur.Read(0, out NativeVariant v, out _));
            Assert.Equal((ushort)VarType.I4, v.Vt);
            Assert.Equal(0, (int)v.Int64);
        }
    }

    [Fact]
    public unsafe void Date_payloads_undeclared_parameter_subtraction_resolves_double_at_open_only()
    {
        // evidence/r-expr-1/c-date-payloads (bd3dea3b00.a1 #180[0].1[2].1):
        // SELECT [ua] = [ub] AS eq, [ua] < [ub] AS lt, [ua] - [ub] AS diff FROM One
        using var db = new WritableSqlFixture(Expr1MainSha);
        using BoundSelect? plan = BoundSelect.Prepare(
            "SELECT [ua] = [ub] AS eq, [ua] < [ub] AS lt, [ua] - [ub] AS diff FROM One",
            db,
            out SqlFailure? bindFail);
        Assert.Null(bindFail);
        Assert.NotNull(plan);

        // Pre-open QueryDef.Fields metadata stays refused cleanly.
        Assert.Null(plan!.Columns[2].FieldType);
        Assert.Equal("NotModelled.ExpressionFieldType", plan.Columns[2].TypeOpen);

        // Open with "-0.25", "0.25" -> eq=0 (Type 3), lt=0 (Type 3), diff=-0.5 (Type 7)
        using (OwnedVariant pa = OwnedVariant.FromText("-0.25"))
        using (OwnedVariant pb = OwnedVariant.FromText("0.25"))
        using (SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, [*pa.Pointer, *pb.Pointer], out SqlFailure? openFail))
        {
            Assert.Null(openFail);
            Assert.NotNull(cur);
            Assert.Equal(3, cur!.FieldType(0, out _));
            Assert.Equal(3, cur.FieldType(1, out _));
            Assert.Equal(7, cur.FieldType(2, out string? diffOpen));
            Assert.Null(diffOpen);
            Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
            Assert.True(cur.Read(2, out NativeVariant diffVal, out _));
            Assert.Equal((ushort)VarType.R8, diffVal.Vt);
            Assert.Equal(-0.5, BitConverter.Int64BitsToDouble(diffVal.Int64));
        }

        // Open with Null -> unrecorded, diff FieldType remains null/NotModelled.ExpressionFieldType.
        NativeVariant pNull = new() { Vt = (ushort)VarType.Null };
        using (SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, [pNull, pNull], out SqlFailure? openFail))
        {
            Assert.Null(openFail);
            Assert.Null(cur!.FieldType(2, out string? diffOpen));
            Assert.Equal("NotModelled.ExpressionFieldType", diffOpen);
        }
    }

    [Fact]
    public void Insert_into_yesno_rounds_fractional_numbers_via_clng()
    {
        // evidence/r-wire/create-sql (6fbd2ee0bf.a1 #84..#92) and evidence/r-wire/read-sql (85[5]):
        // INSERT INTO W (ID, FBool) VALUES (1205, 0.5) stores False (0).
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE W (ID LONG CONSTRAINT PK_W PRIMARY KEY, FBool YESNO)", db).Succeeded);

        Assert.True(ActionExecutor.Execute("INSERT INTO W (ID, FBool) VALUES (1200, True)", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO W (ID, FBool) VALUES (1201, False)", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO W (ID, FBool) VALUES (1202, 1)", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO W (ID, FBool) VALUES (1203, 2)", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO W (ID, FBool) VALUES (1204, -1)", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO W (ID, FBool) VALUES (1205, 0.5)", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO W (ID, FBool) VALUES (1207, '0')", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO W (ID, FBool) VALUES (1208, 255)", db, options: DbFailOnError).Succeeded);

        ActionOutcome badWord = ActionExecutor.Execute("INSERT INTO W (ID, FBool) VALUES (1206, 'True')", db, options: DbFailOnError);
        Assert.False(badWord.Succeeded);
        Assert.Equal(3464, badWord.Failure?.Number);

        using BoundSelect? plan = BoundSelect.Prepare("SELECT ID, FBool FROM W ORDER BY ID", db, out _);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out _);
        var actual = new List<(int Id, bool Flag)>();
        for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            Assert.True(cur.Read(0, out NativeVariant id, out _));
            Assert.True(cur.Read(1, out NativeVariant fb, out _));
            actual.Add(((int)id.Int64, (short)fb.Int64 != 0));
        }

        Assert.Equal(
            [
                (1200, true),
                (1201, false),
                (1202, true),
                (1203, true),
                (1204, true),
                (1205, false),
                (1207, false),
                (1208, true),
            ],
            actual);
    }

    [Fact]
    public void Decimal_parameter_declaration_fails_3139_in_both_select_and_action_parsers()
    {
        // evidence/r-wire/param-select-money-date-bool-decimal (#217) & evidence/r-wire/create-param (#480):
        // PARAMETERS ... Decimal; fails 3139 ("Syntax error in PARAMETER clause.").
        using SelectSyntax? sel = SqlParser.Parse("PARAMETERS pV Decimal; SELECT pV AS V FROM One;", out SqlFailure? selFail);
        Assert.Null(sel);
        Assert.NotNull(selFail);
        Assert.Equal(3139, selFail!.Number);
        Assert.Equal(SqlParser.ParameterClauseError, selFail.Message);

        using ActionSyntax? act = ActionParser.Parse("PARAMETERS pId Long, pV Decimal; INSERT INTO W (ID, FDec) VALUES (pId, pV);", out SqlFailure? actFail);
        Assert.Null(act);
        Assert.NotNull(actFail);
        Assert.Equal(3139, actFail!.Number);
        Assert.Equal(SqlParser.ParameterClauseError, actFail.Message);
    }

    [Fact]
    public void Stored_instr_strcomp_and_self_join_equality_classes_succeed_across_all_tx_rows()
    {
        // evidence/r-def-expr-sql/str-stored-instr-strcomp (f8c292089f.a1) &
        // evidence/r-def-expr-sql/str-self-join-equality-classes (04a21bafe9.a1 #21).
        using var db = new WritableSqlFixture(DefExprSqlMainSha);

        // #7: InStr(T, 'a') — ID=22 ('\uFF21') -> 0, ID=35 ('a\0') -> 1, ID=36 ('\0a') -> 2
        Dictionary<int, int> instrA = ReadIdIntMap(db, "SELECT ID, InStr(T, 'a') AS v FROM Tx WHERE T Is Not Null ORDER BY ID");
        Assert.Equal(35, instrA.Count);
        Assert.Equal(0, instrA[22]);
        Assert.Equal(1, instrA[35]);
        Assert.Equal(2, instrA[36]);

        // #14: InStr(T, 'b') — ID=9 ('\uFEFFbom') -> 1
        Dictionary<int, int> instrB = ReadIdIntMap(db, "SELECT ID, InStr(T, 'b') AS v FROM Tx WHERE T Is Not Null ORDER BY ID");
        Assert.Equal(35, instrB.Count);
        Assert.Equal(1, instrB[9]);

        // #21: InStr(T, Chr(0)) — ID=3 -> 1, ID=35 -> 2, ID=36 -> 1, ID=37 -> 2
        Dictionary<int, int> instrNul = ReadIdIntMap(db, "SELECT ID, InStr(T, Chr(0)) AS v FROM Tx WHERE T Is Not Null ORDER BY ID");
        Assert.Equal(35, instrNul.Count);
        Assert.Equal(1, instrNul[3]);
        Assert.Equal(2, instrNul[35]);
        Assert.Equal(1, instrNul[36]);
        Assert.Equal(2, instrNul[37]);

        // #35, #56, #63, #77, #98, #112: all succeed across all 35 rows without NotModelled refusals
        Assert.Equal(35, ReadIdIntMap(db, "SELECT ID, InStr(1, T, 'A', 1) AS v FROM Tx WHERE T Is Not Null ORDER BY ID").Count);
        Assert.Equal(35, ReadIdIntMap(db, "SELECT ID, InStr(T, T) AS v FROM Tx WHERE T Is Not Null ORDER BY ID").Count);
        Assert.Equal(35, ReadIdIntMap(db, "SELECT ID, InStr(1, T, T, 1) AS v FROM Tx WHERE T Is Not Null ORDER BY ID").Count);

        Dictionary<int, short> sc1 = ReadIdShortMap(db, "SELECT ID, StrComp(T, 'a', 1) AS v FROM Tx WHERE T Is Not Null ORDER BY ID");
        Assert.Equal(35, sc1.Count);
        Assert.Equal((short)0, sc1[35]);
        Assert.Equal((short)0, sc1[36]);

        Dictionary<int, short> scSelf = ReadIdShortMap(db, "SELECT ID, StrComp(T, T, 1) AS v FROM Tx WHERE T Is Not Null ORDER BY ID");
        Assert.Equal(35, scSelf.Count);
        Assert.All(scSelf.Values, v => Assert.Equal((short)0, v));

        // str-self-join-equality-classes #21: StrComp(a.T, b.T, 1) = 0 self-join
        using BoundSelect? joinPlan = BoundSelect.Prepare(
            "SELECT a.ID AS A, b.ID AS B FROM Tx AS a, Tx AS b WHERE a.T Is Not Null AND b.T Is Not Null AND a.ID < b.ID AND StrComp(a.T, b.T, 1) = 0 ORDER BY a.ID, b.ID",
            db,
            out SqlFailure? jf);
        Assert.Null(jf);
        using SelectCursor? jcur = SelectCursor.Open(joinPlan!, db, ResultKind.Snapshot, out SqlFailure? jof);
        Assert.Null(jof);
        var pairs = new List<(int A, int B)>();
        for (MoveOutcome m = jcur!.MoveFirst(); m == MoveOutcome.Moved; m = jcur.MoveNext())
        {
            Assert.True(jcur.Read(0, out NativeVariant aId, out _));
            Assert.True(jcur.Read(1, out NativeVariant bId, out _));
            pairs.Add(((int)aId.Int64, (int)bId.Int64));
        }
        // ID=24 ("") must NOT match any non-empty zero-weight row; ID=3 ("\0") matches ID=10 ("\uFFFE") and ID=35 matches ID=36.
        Assert.DoesNotContain(pairs, p => p.A == 24 || p.B == 24);
        Assert.Contains((3, 10), pairs);
        Assert.Contains((35, 36), pairs);
    }

    [Fact]
    public unsafe void LongText_parameter_in_where_fails_3061_on_non_null_and_succeeds_on_null()
    {
        // evidence/r-def-expr-sql/str-parameter-compare-and-length (4eef9022d1.a1 #79..#144):
        using var db = new WritableSqlFixture(DefExprSqlMainSha);
        using BoundSelect? plan = BoundSelect.Prepare(
            "PARAMETERS pp LongText; SELECT ID FROM Tx WHERE M = pp ORDER BY ID;",
            db,
            out SqlFailure? bindFail);
        Assert.Null(bindFail);
        Assert.NotNull(plan);

        foreach (string s in new[] { "a", "a ", "a\0", "", "\uFF21" })
        {
            using OwnedVariant p = OwnedVariant.FromText(s);
            using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, [*p.Pointer], out SqlFailure? openFail);
            Assert.Null(cur);
            Assert.NotNull(openFail);
            Assert.False(openFail!.IsNotModelled);
            Assert.Equal(3061, openFail.Number);
            Assert.Equal("Too few parameters. Expected 1.", openFail.Message);
        }

        // VT_NULL succeeds with 0 rows (#132, #138)
        NativeVariant pNull = new() { Vt = (ushort)VarType.Null };
        using (SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, [pNull], out SqlFailure? openFail))
        {
            Assert.Null(openFail);
            Assert.NotNull(cur);
            Assert.Equal(MoveOutcome.NoCurrentRecord, cur!.MoveFirst());
            Assert.True(cur.Eof);
        }

        // Guardrail: LongText parameter in SELECT projection without WHERE still succeeds (r-wire/param-select-text).
        using BoundSelect? projPlan = BoundSelect.Prepare("PARAMETERS pV LongText; SELECT pV AS V FROM One;", db, out SqlFailure? pf);
        Assert.Null(pf);
        using OwnedVariant pv = OwnedVariant.FromText("hello");
        using (SelectCursor? cur = SelectCursor.Open(projPlan!, db, ResultKind.Snapshot, [*pv.Pointer], out SqlFailure? pof))
        {
            Assert.Null(pof);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
        }
    }

    [Fact]
    public void Sql_text_edge_bytes_alias_length_64_vs_65_and_embedded_nul_truncation()
    {
        // evidence/r-def-expr-sql/str-sql-text-edge-bytes (ce1931d13d.a1 #84..#185)
        string a64 = new('a', 64);
        string a65 = new('a', 65);

        using (SelectSyntax? ok64 = SqlParser.Parse($"SELECT 1 AS [{a64}] FROM One", out SqlFailure? f64))
        {
            Assert.Null(f64);
            Assert.NotNull(ok64);
            Assert.Equal(a64, ok64!.Items[0].Alias);
        }

        using (SelectSyntax? bad65 = SqlParser.Parse($"SELECT 1 AS [{a65}] FROM One", out SqlFailure? f65))
        {
            Assert.Null(bad65);
            Assert.NotNull(f65);
            Assert.Equal(3068, f65!.Number);
            Assert.Equal("Not a valid alias name.", f65.Message);
        }

        // #91: embedded NUL truncates SQL text
        using (SelectSyntax? truncSel = SqlParser.Parse("SELECT 1 AS v\0 FROM One", out SqlFailure? fTrunc))
        {
            Assert.Null(fTrunc);
            Assert.NotNull(truncSel);
        }

        // #126: NUL inside string literal -> 3075
        using (SelectSyntax? badStr = SqlParser.Parse("SELECT 'a\0b' AS v FROM One", out SqlFailure? fStr))
        {
            Assert.Null(badStr);
            Assert.NotNull(fStr);
            Assert.Equal(3075, fStr!.Number);
        }

        // #185: INSERT with NUL inside string literal -> 3075
        using (ActionSyntax? badIns = ActionParser.Parse("INSERT INTO U (ID, K) VALUES (3, 'c\0d')", out SqlFailure? fIns))
        {
            Assert.Null(badIns);
            Assert.NotNull(fIns);
            Assert.Equal(3075, fIns!.Number);
        }
    }

    [Fact]
    public void Ddl_complex_keywords_match_ace16_create_and_alter_table_rules()
    {
        // evidence/r-def-cat-txn/cx-ddl-complex-keywords (5a768c4a5b.a1 #4..#48):
        using var db = new WritableSqlFixture(EmptyAccdbSha);

        Assert.Equal(3292, ActionExecutor.Execute("CREATE TABLE X1 (ID COUNTER CONSTRAINT PK_X1 PRIMARY KEY, A ATTACHMENT)", db).Failure?.Number);
        Assert.Equal(3292, ActionExecutor.Execute("CREATE TABLE X2 (ID COUNTER CONSTRAINT PK_X2 PRIMARY KEY, A MULTIVALUE)", db).Failure?.Number);
        Assert.Equal(3290, ActionExecutor.Execute("CREATE TABLE X3 (ID COUNTER CONSTRAINT PK_X3 PRIMARY KEY, A LONG MULTIVALUE)", db).Failure?.Number);
        Assert.Equal(3290, ActionExecutor.Execute("CREATE TABLE X4 (ID COUNTER CONSTRAINT PK_X4 PRIMARY KEY, A TEXT(20) MULTIVALUE)", db).Failure?.Number);
        Assert.Equal(3292, ActionExecutor.Execute("CREATE TABLE X6 (ID COUNTER CONSTRAINT PK_X6 PRIMARY KEY, A COMPLEX)", db).Failure?.Number);

        Assert.True(ActionExecutor.Execute("CREATE TABLE X7 (ID COUNTER CONSTRAINT PK_X7 PRIMARY KEY, F LONG)", db).Succeeded);

        // #28: ALTER TABLE X7 ADD COLUMN A ATTACHMENT -> 3292
        ActionOutcome altAttach = ActionExecutor.Execute("ALTER TABLE X7 ADD COLUMN A ATTACHMENT", db);
        Assert.False(altAttach.Succeeded);
        Assert.Equal(3292, altAttach.Failure?.Number);
        Assert.Equal(SqlMessages.FieldDefinitionSyntaxError, altAttach.Failure?.Message);

        // #32 & #48[2]: ALTER TABLE X7 ADD COLUMN B LONG MULTIVALUE -> succeeds as plain LONG column
        ActionOutcome altMv = ActionExecutor.Execute("ALTER TABLE X7 ADD COLUMN B LONG MULTIVALUE", db);
        Assert.True(altMv.Succeeded, altMv.Failure?.ToString());
        TableDefinition? x7 = db.Table("X7");
        Assert.NotNull(x7);
        Assert.Equal(3, x7!.Columns.Count);
        Assert.Equal("B", x7.Columns[2].Name);
        Assert.Equal(NativeTypes.Long, x7.Columns[2].TypeCode);

        // Gate 4 guardrails: unrecorded ALTER TABLE COMPLEX/ALTER COLUMN ATTACHMENT stay NotModelled.DdlAlterTypeSyntax;
        // repeated MULTIVALUE modifier fails 3293.
        Assert.Equal("NotModelled.DdlAlterTypeSyntax", ActionExecutor.Execute("ALTER TABLE X7 ADD COLUMN C COMPLEX", db).Failure?.NotModelled);
        Assert.Equal("NotModelled.DdlAlterTypeSyntax", ActionExecutor.Execute("ALTER TABLE X7 ALTER COLUMN F ATTACHMENT", db).Failure?.NotModelled);
        Assert.Equal(3293, ActionExecutor.Execute("ALTER TABLE X7 ADD COLUMN D LONG MULTIVALUE MULTIVALUE", db).Failure?.Number);
    }

    [Fact]
    public void Mutual_cascade_cycle_allows_null_to_nonnull_fk_update_and_terminates_delete_cascade()
    {
        // Replay evidence/r-def-cat-txn/cat-rel-cascade-cycle (58eafda6ec.a1 #4..#49).
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE A (ID LONG CONSTRAINT PK_A PRIMARY KEY, BID LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE B (ID LONG CONSTRAINT PK_B PRIMARY KEY, AID LONG)", db).Succeeded);

        AddDaoRelation(db, "R_AB", parentTable: "A", parentCol: "ID", childTable: "B", childCol: "AID", onDeleteCascade: true);
        AddDaoRelation(db, "R_BA", parentTable: "B", parentCol: "ID", childTable: "A", childCol: "BID", onDeleteCascade: true);

        Assert.True(ActionExecutor.Execute("INSERT INTO A (ID, BID) VALUES (1, Null)", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO B (ID, AID) VALUES (1, 1)", db, options: DbFailOnError).Succeeded);

        // Guardrail: Null -> orphan parent 99 fails 3201.
        ActionOutcome badUpd = ActionExecutor.Execute("UPDATE A SET BID = 99 WHERE ID = 1", db, options: DbFailOnError);
        Assert.False(badUpd.Succeeded);
        Assert.Equal(3201, badUpd.Failure?.Number);

        // #45: UPDATE A SET BID = 1 WHERE ID = 1 (Null -> non-Null FK)
        ActionOutcome okUpd = ActionExecutor.Execute("UPDATE A SET BID = 1 WHERE ID = 1", db, options: DbFailOnError);
        Assert.True(okUpd.Succeeded, okUpd.Failure?.ToString());
        Assert.Equal(1, okUpd.RecordsAffected);

        // Guardrail: updating FK back to Null stays honestly refused.
        ActionOutcome toNullUpd = ActionExecutor.Execute("UPDATE A SET BID = Null WHERE ID = 1", db, options: DbFailOnError);
        Assert.False(toNullUpd.Succeeded);
        Assert.True(toNullUpd.Failure?.IsNotModelled);

        // #49: DELETE FROM A WHERE ID = 1 cascades through cycle A(1) <-> B(1) cleanly.
        ActionOutcome del = ActionExecutor.Execute("DELETE FROM A WHERE ID = 1", db, options: DbFailOnError);
        Assert.True(del.Succeeded, del.Failure?.ToString());
        Assert.Empty(ReadIdIntMap(db, "SELECT ID, ID AS v FROM A"));
        Assert.Empty(ReadIdIntMap(db, "SELECT ID, ID AS v FROM B"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Populated_self_referencing_dao_relation_blocks_or_recursively_cascades_delete(bool onDeleteCascade)
    {
        // Replay evidence/r-def-cat-txn/cat-rel-self-reference-plain (306145f8bc.a1 #4..#40) &
        // evidence/r-def-cat-txn/cat-rel-self-reference-cascade (304e55f8dd.a1 #4..#40).
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE S (ID LONG CONSTRAINT PK_S PRIMARY KEY, Up LONG, N TEXT(10))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO S (ID, Up, N) VALUES (1, Null, 'root')", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO S (ID, Up, N) VALUES (2, 1, 'mid')", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO S (ID, Up, N) VALUES (3, 2, 'leaf')", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO S (ID, Up, N) VALUES (4, 1, 'leaf2')", db, options: DbFailOnError).Succeeded);

        // #15: append self-referencing DAO Relation on populated S with NULL root FK.
        AddDaoRelation(db, "R_Self", parentTable: "S", parentCol: "ID", childTable: "S", childCol: "Up", onDeleteCascade: onDeleteCascade);

        // #32: DELETE FROM S WHERE ID = 3 (leaf) succeeds in both plain and cascade modes.
        ActionOutcome delLeaf = ActionExecutor.Execute("DELETE FROM S WHERE ID = 3", db, options: DbFailOnError);
        Assert.True(delLeaf.Succeeded, delLeaf.Failure?.ToString());
        Assert.Equal([1, 2, 4], ReadIdTextRows(db, "SELECT ID, N FROM S ORDER BY ID").Select(r => r.Id).ToArray());

        // #40: DELETE FROM S WHERE ID = 1 (root with children 2 and 4).
        ActionOutcome delRoot = ActionExecutor.Execute("DELETE FROM S WHERE ID = 1", db, options: DbFailOnError);
        if (!onDeleteCascade)
        {
            Assert.False(delRoot.Succeeded);
            Assert.Equal(3200, delRoot.Failure?.Number);
            Assert.Equal([1, 2, 4], ReadIdTextRows(db, "SELECT ID, N FROM S ORDER BY ID").Select(r => r.Id).ToArray());
        }
        else
        {
            Assert.True(delRoot.Succeeded, delRoot.Failure?.ToString());
            Assert.Empty(ReadIdTextRows(db, "SELECT ID, N FROM S ORDER BY ID"));
        }
    }

    [Fact]
    public void Self_referencing_delete_cascade_recursively_deletes_multi_level_descendants()
    {
        // Multi-level recursion: deleting root (1) while leaf (3 -> 2 -> 1) and sibling (4 -> 1) exist deletes all 4 rows.
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE S (ID LONG CONSTRAINT PK_S PRIMARY KEY, Up LONG, N TEXT(10))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO S (ID, Up, N) VALUES (1, Null, 'root')", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO S (ID, Up, N) VALUES (2, 1, 'mid')", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO S (ID, Up, N) VALUES (3, 2, 'leaf')", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO S (ID, Up, N) VALUES (4, 1, 'leaf2')", db, options: DbFailOnError).Succeeded);

        AddDaoRelation(db, "R_Self", parentTable: "S", parentCol: "ID", childTable: "S", childCol: "Up", onDeleteCascade: true);

        ActionOutcome delRoot = ActionExecutor.Execute("DELETE FROM S WHERE ID = 1", db, options: DbFailOnError);
        Assert.True(delRoot.Succeeded, delRoot.Failure?.ToString());
        Assert.Empty(ReadIdTextRows(db, "SELECT ID, N FROM S ORDER BY ID"));

        // Gate 4 guardrail: multi-row DELETE whose earlier cascade removes a later candidate row refuses by name (never guesses 3188).
        Assert.True(ActionExecutor.Execute("INSERT INTO S (ID, Up, N) VALUES (1, Null, 'root')", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO S (ID, Up, N) VALUES (2, 1, 'mid')", db, options: DbFailOnError).Succeeded);
        ActionOutcome multiDel = ActionExecutor.Execute("DELETE FROM S WHERE ID IN (1, 2)", db, options: DbFailOnError);
        Assert.False(multiDel.Succeeded);
        Assert.True(multiDel.Failure?.IsNotModelled);
        Assert.NotEqual(3188, multiDel.Failure?.Number);

        ActionOutcome multiDelNoFail = ActionExecutor.Execute("DELETE FROM S WHERE ID IN (1, 2)", db, options: 0);
        Assert.False(multiDelNoFail.Succeeded);
        Assert.True(multiDelNoFail.Failure?.IsNotModelled);
        Assert.NotEqual(3188, multiDelNoFail.Failure?.Number);
    }

    private static void AddDaoRelation(
        WritableSqlFixture db,
        string name,
        string parentTable,
        string parentCol,
        string childTable,
        string childCol,
        bool onDeleteCascade)
    {
        SchemaWriter writer = db.OpenSchemaWriter(out string? writerFail)!;
        Assert.Null(writerFail);
        ulong ts = SchemaWriter.DateBits(new DateTime(2026, 12, 15, 10, 0, 1));
        SchemaOutcome outcome = writer.AddForeignKey(
            db.Workspace,
            new AddForeignKeyRequest(childTable, new NewForeignKey(name, [childCol], parentTable, [parentCol], OnDeleteCascade: onDeleteCascade), SchemaRoute.Dao),
            ts,
            ts);
        Assert.True(outcome.Succeeded, $"{outcome.Refused} {outcome.Accepted}");
        db.OnSchemaPublished(outcome.ExtentPages);
    }

    private static unsafe void AssertUndeclaredFloatParam(WritableSqlFixture db, BoundSelect plan, string text, short expectedZ)
    {
        using OwnedVariant p = OwnedVariant.FromText(text);
        using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, [*p.Pointer], out SqlFailure? openFail);
        Assert.Null(openFail);
        Assert.Equal(10, cur!.FieldType(0, out _));
        Assert.Equal(3, cur.FieldType(1, out _));
        Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
        Assert.True(cur.Read(0, out NativeVariant v, out _));
        Assert.Equal(text, Bstrs.Chars(v.Pointer).ToString());
        Assert.True(cur.Read(1, out NativeVariant z, out _));
        Assert.Equal(expectedZ, (short)z.Int64);
    }

    private static List<(int Id, string? V)> ReadIdTextRows(WritableSqlFixture db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.Null(bf);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
        Assert.Null(of);
        var list = new List<(int, string?)>();
        for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            Assert.True(cur.Read(0, out NativeVariant id, out _));
            Assert.True(cur.Read(1, out NativeVariant v, out _));
            string? text = v.Vt == (ushort)VarType.Null ? null : Bstrs.Chars(v.Pointer).ToString();
            list.Add(((int)id.Int64, text));
        }
        return list;
    }

    private static Dictionary<int, int> ReadIdIntMap(WritableSqlFixture db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.Null(bf);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
        Assert.Null(of);
        var map = new Dictionary<int, int>();
        for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            Assert.True(cur.Read(0, out NativeVariant id, out _));
            Assert.True(cur.Read(1, out NativeVariant v, out SqlFailure? rf));
            Assert.Null(rf);
            map[(int)id.Int64] = (int)v.Int64;
        }
        return map;
    }

    private static Dictionary<int, short> ReadIdShortMap(WritableSqlFixture db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.Null(bf);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
        Assert.Null(of);
        var map = new Dictionary<int, short>();
        for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            Assert.True(cur.Read(0, out NativeVariant id, out _));
            Assert.True(cur.Read(1, out NativeVariant v, out SqlFailure? rf));
            Assert.Null(rf);
            map[(int)id.Int64] = (short)v.Int64;
        }
        return map;
    }
}
