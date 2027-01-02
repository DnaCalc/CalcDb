using System.Buffers.Binary;

using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Values.Windows;

using Xunit;

namespace CalcDb.Expressions.Tests;

/// <summary>
/// Unit tests locking the sealed <c>r-q129-expr-funcs</c> rules in <see cref="CalcDb.Expressions"/>:
/// <list type="bullet">
/// <item>Unified VARIANT type-tag classification for <c>VarType</c>/<c>TypeName</c>/<c>IsDate</c>/<c>IsNumeric</c>
/// across stored <c>Binary</c>/<c>LongBinary</c>/<c>GUID</c>/<c>Byte</c>/<c>YesNo</c>/<c>BigInt</c>/<c>DateTime2</c> and typed parameters
/// (<c>evidence/r-q129-expr-funcs/info-instr-replace-bounds-{accdb,mdb}</c>).</item>
/// <item><c>InStr</c>/<c>InStrRev</c>/<c>InStrB</c>/<c>Replace</c> start, count, compare, and Null-argument bounds.</item>
/// <item><c>Mid$</c>, <c>LeftB</c>, <c>RightB</c>, <c>MidB</c>, and <c>Partition</c> Null-argument matrix.</item>
/// <item>Function availability across Query, Find, ValidationRule, DefaultValue, and CalculatedColumn, plus host-clock defaults
/// (<c>evidence/r-q129-expr-funcs/func-availability-contexts-{accdb,mdb}</c>).</item>
/// <item>Parameter markers across SQL fragments, Find, and CalculatedColumn (<c>evidence/r-q129-expr-funcs/param-markers-contexts-{accdb,mdb}</c>).</item>
/// <item><c>WHERE &lt;Date&gt;</c> predicate truthiness (<c>evidence/r-q129-expr-funcs/scalar-bool-date-coercions-{accdb,mdb}</c>).</item>
/// </list>
/// </summary>
public sealed unsafe class RQ129ExprAndScalarGatesTests
{
    private static readonly TextCollation GeneralCollation = DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0))!;
    private static readonly TextCollation HostText = OperatingSystem.IsWindows() ? WindowsTextCollation.For(7177) : PortableTextCollation.For(7177);

    private static ExpressionContext QueryCtx() => new(7177, TextCompareMode.Database, GeneralCollation, ExpressionUse.Query, HostText);
    private static ExpressionContext FindCtx() => new(7177, TextCompareMode.Database, GeneralCollation, ExpressionUse.Find, HostText);
    private static ExpressionContext RuleCtx() => new(7177, TextCompareMode.Database, GeneralCollation, ExpressionUse.ValidationRule, HostText);
    private static ExpressionContext DefaultCtx() => new(7177, TextCompareMode.Database, GeneralCollation, ExpressionUse.DefaultValue, HostText);

    private sealed class EmptySchema : ExpressionSchema;

    private sealed class EmptyRow : IExpressionRow
    {
        public static readonly EmptyRow Instance = new();
        public IRecordCursor? Source(int source) => null;
        public NativeVariant Slot(int slot) => default;
    }

    private sealed class ParamSchema(string name, SlotBinding binding) : ExpressionSchema
    {
        public override SlotBinding? Substitute(SyntaxNode node) =>
            node.Kind == SyntaxKind.Name && string.Equals(node.Text, name, StringComparison.OrdinalIgnoreCase)
                ? binding
                : null;
    }

    private sealed class ParamTupleRow(EvalCell paramCell) : ITupleExpressionRow
    {
        public IRecordCursor? Source(int source) => null;
        public NativeVariant Slot(int slot) => paramCell.Value;
        public EvalCell TupleColumn(int index) => paramCell;
        public EvalCell Param(int index) => paramCell;
        public EvalCell Outer(int index) => default;
        public EvalCell Complex(int index) => default;
        public EvalCell GroupSlot(int index) => default;
    }

    private static TableDefinition MakeTable(params ColumnDescriptor[] columns) =>
        new()
        {
            FirstPage = 42,
            Segments = [],
            RowCount = 0,
            TableType = 0x4E,
            MaxColumns = columns.Length,
            VariableColumns = columns.Count(c => !c.IsFixed),
            ColumnCount = columns.Length,
            LogicalIndexCount = 0,
            RealIndexCount = 0,
            OwnedMap = default,
            FreeMap = default,
            Columns = columns,
        };

    private static ColumnDescriptor MakeCol(int ordinal, string name, byte typeCode, ushort length)
    {
        bool isFixed = typeCode is not (NativeTypes.Text or NativeTypes.Memo or NativeTypes.Ole);
        return new()
        {
            Ordinal = ordinal,
            Name = name,
            TypeCode = typeCode,
            PhysicalNumber = (ushort)ordinal,
            VariableIndex = isFixed ? (ushort)0 : (ushort)ordinal,
            ColumnId = (ushort)ordinal,
            TypeInfo = 0,
            Flags = (byte)(isFixed ? 0x03 : 0x02),
            ExtendedFlags = 0,
            FixedOffset = 0,
            IsFixed = isFixed,
            Length = length,
        };
    }

    private static BoundExpression CompileQuery(string expr, ExpressionSchema? schema = null)
    {
        BoundExpression? b = BoundExpression.Compile(expr, schema ?? new EmptySchema(), QueryCtx(), out ExpressionFailure? f);
        Assert.Null(f);
        Assert.NotNull(b);
        return b!;
    }

    [Fact]
    public void Info_functions_report_unified_tags_for_parameters_binary_and_guid()
    {
        // evidence/r-q129-expr-funcs/info-instr-replace-bounds-{accdb,mdb} (rs_p_bit, rs_p_byte, rs_p_bin_*, rs_p_lbin_*, ex_lit_hex):
        // 1. PARAMETERS p BIT (Op.LoadParam, VT_BOOL) -> VarType=2, TypeName="Integer", IsDate=0, IsNumeric=-1.
        var bitSchema = new ParamSchema("pB", new SlotBinding(0, VarType.Bool, StaticType.Boolean, OperandOrigin.Parameter, IsDeclaredParameter: true, Arena: SlotArenaKind.Param, ArenaIndex: 0));
        var bitRow = new ParamTupleRow(new EvalCell(new NativeVariant { Vt = (ushort)VarType.Bool, Int64 = 0xFFFF }, ColumnSemanticFlags.None));
        AssertInfoRow(bitSchema, bitRow, "pB", 2, "Integer", 0, -1);

        // 2. PARAMETERS p BYTE (Op.LoadParam, VT_UI1) -> VarType=3, TypeName="Long", IsDate=0, IsNumeric=-1.
        var byteSchema = new ParamSchema("pBy", new SlotBinding(0, VarType.UI1, StaticType.Value, OperandOrigin.Parameter, IsDeclaredParameter: true, Arena: SlotArenaKind.Param, ArenaIndex: 0));
        var byteRow = new ParamTupleRow(new EvalCell(new NativeVariant { Vt = (ushort)VarType.UI1, Int64 = 7 }, ColumnSemanticFlags.None));
        AssertInfoRow(byteSchema, byteRow, "pBy", 3, "Long", 0, -1);

        // 3. PARAMETERS p BINARY / LONGBINARY (Op.LoadParam, VT_ARRAY|VT_UI1) -> VarType=8, TypeName="String", IsDate=0, IsNumeric=0.
        nint psa = SafeArrays.Create(VarType.UI1, (0, 2));
        *(byte*)SafeArrays.ElementPointer(psa, 0) = 0x01;
        *(byte*)SafeArrays.ElementPointer(psa, 1) = 0x02;
        using OwnedVariant binVal = OwnedVariant.TakeArray(psa, VarType.UI1);
        var binSchema = new ParamSchema("pBin", new SlotBinding(0, VarType.Array | VarType.UI1, StaticType.Value, OperandOrigin.Parameter, AllowBareBinary: true, IsDeclaredParameter: true, Arena: SlotArenaKind.Param, ArenaIndex: 0));
        var binRow = new ParamTupleRow(new EvalCell(*binVal.Pointer, ColumnSemanticFlags.None));
        AssertInfoRow(binSchema, binRow, "pBin", 8, "String", 0, 0);

        // 4. GUID slot -> VarType=8, TypeName="String", IsDate=0, IsNumeric=0.
        using OwnedVariant guidStr = OwnedVariant.FromText("{guid {11111111-2222-3333-4444-555555555555}}");
        var guidSchema = new ParamSchema("G", new SlotBinding(0, VarType.Bstr, StaticType.Value, OperandOrigin.Field, IsGuid: true, AllowBareGuid: true, Arena: SlotArenaKind.TupleColumn, ArenaIndex: 0));
        var guidRow = new ParamTupleRow(new EvalCell(*guidStr.Pointer, ColumnSemanticFlags.Guid));
        AssertInfoRow(guidSchema, guidRow, "G", 8, "String", 0, 0);

        // 5. Hex byte literal 0x0102 -> VarType=8, TypeName="String", IsDate=0, IsNumeric=0.
        AssertInfoRow(new EmptySchema(), EmptyRow.Instance, "0x0102", 8, "String", 0, 0);
    }

    private static void AssertInfoRow(ExpressionSchema schema, IExpressionRow row, string expr, int expectedVt, string expectedTn, short expectedDate, short expectedNum)
    {
        using (BoundExpression vt = CompileQuery($"VarType({expr})", schema))
        {
            Assert.True(vt.Evaluate(row), vt.LastFailure?.ToString());
            Assert.Equal(expectedVt, (int)vt.Value.Int64);
        }
        using (BoundExpression tn = CompileQuery($"TypeName({expr})", schema))
        {
            Assert.True(tn.Evaluate(row), tn.LastFailure?.ToString());
            Assert.Equal(expectedTn, Bstrs.Chars(tn.Value.Pointer).ToString());
        }
        using (BoundExpression id = CompileQuery($"IsDate({expr})", schema))
        {
            Assert.True(id.Evaluate(row), id.LastFailure?.ToString());
            Assert.Equal(expectedDate, (short)id.Value.Int64);
        }
        using (BoundExpression inum = CompileQuery($"IsNumeric({expr})", schema))
        {
            Assert.True(inum.Evaluate(row), inum.LastFailure?.ToString());
            Assert.Equal(expectedNum, (short)inum.Value.Int64);
        }
    }

    [Fact]
    public void InStr_InStrRev_InStrB_Replace_and_null_arg_matrix_match_r_q129()
    {
        // InStr bounds & compare & Null args (r-q129 info-instr-replace-bounds)
        AssertInt32("InStr(1073741824, 'abc', 'b')", 0);
        AssertInt32("InStr(1073741825, 'abc', '')", 1073741825);
        AssertEvalAce("InStr(1073741825, 'abc', 'b')", 5);
        AssertEvalAce("InStr(2147483646, 'abc', 'b')", 5);
        AssertEvalAce("InStr(2147483647, 'abc', 'b')", 5);
        AssertEvalAce("InStr(2147483648, 'abc', 'b')", 6);
        AssertInt32("InStr(1, 'ABC', 'b', 4)", 2);
        AssertInt32("InStr(1, 'aß', 'ss', 3)", 0);
        AssertEvalAce("InStr(1, Null, 'a', Null)", 3464);
        AssertEvalAce("InStr(1, 'a', Null, Null)", 3464);
        AssertEvalAce("InStr(Null, 'a', 'a', Null)", 3464);

        // InStrRev bounds & compare (r-q129 info-instr-replace-bounds)
        AssertInt32("InStrRev('abc', 'b', 1073741825)", 0);
        AssertInt32("InStrRev('abc', 'b', 2147483647)", 0);
        AssertEvalAce("InStrRev('abc', 'b', 2147483648)", 6);
        AssertInt32("InStrRev('ABC', 'b', -1, 4)", 2);

        // InStrB compare & Null args (r-q129 info-instr-replace-bounds & scalar-decimal-and-null-args)
        AssertInt32("InStrB(1, 'ABC', 'b', -1)", 0);
        AssertInt32("InStrB(1, 'ABC', 'b', 2)", 0);
        AssertInt32("InStrB(1, 'ABC', 'b', 3)", 0);
        AssertEvalAce("InStrB(Null, Null, 'a')", 94);
        AssertEvalAce("InStrB(Null, 'a', Null)", 94);
        AssertEvalAce("InStrB(Null, 'a', 'a', Null)", 3464);
        AssertEvalAce("InStrB(1, Null, 'a', Null)", 3464);

        // Replace count, start, compare, and Null args (r-q129 info-instr-replace-bounds)
        AssertEvalAce("Replace('aaa', 'a', 'b', 1, -2)", 5);
        AssertEvalAce("Replace('aaa', 'a', 'b', 1, -100)", 5);
        AssertEvalAce("Replace('aaa', 'a', 'b', Null)", 3464);
        AssertEvalAce("Replace('aaa', 'a', 'b', 1, Null)", 3464);
        AssertEvalAce("Replace('aaa', 'a', 'b', Null, Null)", 3464);
        AssertEvalAce("Replace(Null, 'a', 'b', Null, Null)", 3464);
        AssertText("Replace('AaA', 'a', 'b', 1, -1, 4)", "bbb");

        // Mid$, LeftB, RightB, MidB, Partition Null-arg matrix (r-q129 scalar-decimal-and-null-args)
        AssertEvalAce("Mid$('abc', Null)", 3464);
        AssertEvalAce("Mid$('abc', Null, 1)", 3464);
        AssertEvalAce("Mid$('abc', 1, Null)", 94);
        AssertEvalAce("LeftB(Null, Null)", 3464);
        AssertEvalAce("RightB(Null, Null)", 3464);
        AssertEvalAce("MidB(Null, Null)", 3464);
        AssertEvalAce("MidB(Null, Null, 1)", 3464);
        AssertEvalAce("MidB('abc', Null, Null)", 3464);
        AssertEvalAce("MidB('abc', Null)", 3464);
        AssertNull("MidB(Null, 1, Null)");

        foreach (string partExpr in new[]
        {
            "Partition(Null, -1, 10, 5)",
            "Partition(Null, 10, 5, 5)",
            "Partition(Null, 0, 10, 0)",
            "Partition('bad', Null, 10, 5)",
            "Partition(5, Null, 'bad', 5)",
            "Partition(5, 0, Null, 0)",
            "Partition(5, -1, 10, Null)",
        })
        {
            AssertNull(partExpr);
        }
    }

    [Fact]
    public void Function_availability_across_all_five_contexts_matches_r_q129()
    {
        // evidence/r-q129-expr-funcs/func-availability-contexts-{accdb,mdb}:
        TableDefinition table = MakeTable(MakeCol(0, "N", NativeTypes.Long, 4));
        var schema = new ExpressionSchema(table);

        // Query: bracketed/qualified/unknown -> 3085, Input -> 3072.
        AssertBindAce("[Abs](-1)", 3085, QueryCtx(), schema);
        AssertBindAce("VBA.Abs(-1)", 3085, QueryCtx(), schema);
        AssertBindAce("`Abs`(-1)", 3085, QueryCtx(), schema);
        AssertBindAce("TotallyUnknownFn(1)", 3085, QueryCtx(), schema);
        AssertBindAce("Input(1, 1)", 3072, QueryCtx(), schema);

        // Find: unknown/bracketed/qualified/GenGUID -> 3072 UnknownFunction; Input/DFirst -> 3072 FunctionNotAvailable.
        AssertBindAce("TotallyUnknownFn(1) = 1", 3072, FindCtx(), schema);
        AssertBindAce("[Len]('a') = 1", 3072, FindCtx(), schema);
        AssertBindAce("VBA.Abs(-1) = 1", 3072, FindCtx(), schema);
        AssertBindAce("Input(1, 1) = 'a'", 3072, FindCtx(), schema);
        AssertBindAce("GenGUID() = 'x'", 3072, FindCtx(), schema);
        AssertBindAce("DFirst('N', 'T') = 1", 3072, FindCtx(), schema);
        AssertBindAce("Nz([N], 0) = 1", 3072, FindCtx(), schema);

        // ValidationRule: unknown/bracketed/DFirst/Nz -> 3388; GenGUID -> 3313; Cos/Tan/CDec(2-arg) -> admitted.
        AssertBindAce("TotallyUnknownFn(1) = 1", 3388, RuleCtx(), schema);
        AssertBindAce("[Abs](N) > 0", 3388, RuleCtx(), schema);
        AssertBindAce("DFirst('N', 'T') > 0", 3388, RuleCtx(), schema);
        AssertBindAce("Nz([N], 0) > 0", 3388, RuleCtx(), schema);
        AssertBindAce("GenGUID() <> ''", 3313, RuleCtx(), schema);

        // DefaultValue: unknown/bracketed/DFirst/Nz -> 3388; Input -> 3072; Cos/Tan/CDec(2-arg) -> admitted.
        AssertBindAce("TotallyUnknownFn(1)", 3388, DefaultCtx(), schema);
        AssertBindAce("[Abs](-1)", 3388, DefaultCtx(), schema);
        AssertBindAce("DFirst('N', 'T')", 3388, DefaultCtx(), schema);
        AssertBindAce("Nz(Null, 1)", 3388, DefaultCtx(), schema);
        AssertBindAce("Input(1, 1)", 3072, DefaultCtx(), schema);

        // Calculated: IMEStatus/IsMissing/IsObject/bracketed/unknown/DFirst/Input -> 3859; Cos/Tan -> admitted.
        foreach (string disallowed in new[] { "IMEStatus()", "IsMissing([N])", "IsObject([N])", "[Abs]([N])", "TotallyUnknownFn([N])", "DFirst('N', 'T')", "Input(1, 1)" })
        {
            using BoundExpression? c = BoundExpression.CompileCalculated(disallowed, schema, RuleCtx(), out ExpressionFailure? cf);
            Assert.Null(c);
            Assert.NotNull(cf);
            Assert.False(cf!.IsNotModelled);
            Assert.Equal(3859, cf.Number);
        }
        foreach (string admitted in new[] { "Cos([N])", "Tan([N])" })
        {
            using BoundExpression? c = BoundExpression.CompileCalculated(admitted, schema, RuleCtx(), out ExpressionFailure? cf);
            Assert.Null(cf);
            Assert.NotNull(c);
        }
    }

    [Fact]
    public void Host_clock_defaults_on_binary_ole_guid_and_datetime2_match_r_q129()
    {
        // evidence/r-q129-expr-funcs/func-availability-contexts-{accdb,mdb} (clk_bin_timer, clk_ole_now, clk_guid_date, after_dt2_now_def, tval_row2):
        var fixedNow = new DateTime(2026, 5, 1, 15, 22, 52);
        using IDisposable clock = BoundExpression.PushClock(() => fixedNow);

        ColumnDescriptor binCol = MakeCol(0, "B", NativeTypes.Binary, 4);
        ColumnDescriptor oleCol = MakeCol(1, "O", NativeTypes.Ole, 0);
        ColumnDescriptor guidCol = MakeCol(2, "G", NativeTypes.Guid, 16);
        ColumnDescriptor dtCol = MakeCol(3, "D", NativeTypes.DateTime, 8);
        ColumnDescriptor dt2Col = MakeCol(4, "D2", NativeTypes.ExtendedDateTime, 42);
        TableDefinition table = MakeTable(binCol, oleCol, guidCol, dtCol, dt2Col);
        var binder = new ExpressionRuleBinder(QueryCtx());

        // Timer() on BINARY(4) -> 4 little-endian IEEE 754 Single bytes.
        using (IFieldDefault? binTimer = binder.BindDefault(table, binCol, "Timer()", out string? err))
        {
            Assert.Null(err);
            Assert.NotNull(binTimer);
            Assert.True(binTimer!.Sample(out NativeVariant v, out string? sErr), sErr);
            Assert.Equal((ushort)(VarType.Array | VarType.UI1), v.Vt);
            Assert.True(SafeArrays.TryGetShape(v.Pointer, out (int Lower, int Count)[] shape, out _, out _));
            Assert.Equal(4, shape[0].Count);
            float expectedTimer = (float)fixedNow.TimeOfDay.TotalSeconds;
            Span<byte> got = new(SafeArrays.ElementPointer(v.Pointer, 0), 4);
            Assert.Equal(expectedTimer, BinaryPrimitives.ReadSingleLittleEndian(got));
        }

        // Now() on LONGBINARY -> 8 little-endian IEEE 754 Double OA Date bytes.
        using (IFieldDefault? oleNow = binder.BindDefault(table, oleCol, "Now()", out string? err))
        {
            Assert.Null(err);
            Assert.NotNull(oleNow);
            Assert.True(oleNow!.Sample(out NativeVariant v, out string? sErr), sErr);
            Assert.Equal((ushort)(VarType.Array | VarType.UI1), v.Vt);
            Assert.True(SafeArrays.TryGetShape(v.Pointer, out (int Lower, int Count)[] shape, out _, out _));
            Assert.Equal(8, shape[0].Count);
            Span<byte> got = new(SafeArrays.ElementPointer(v.Pointer, 0), 8);
            Assert.Equal(fixedNow.ToOADate(), BinaryPrimitives.ReadDoubleLittleEndian(got));
        }

        // Date() on GUID and bare Date on DateTime / ExtendedDateTime -> structured ACE 13 ("Type mismatch").
        using (IFieldDefault? guidDate = binder.BindDefault(table, guidCol, "Date()", out string? err))
        {
            Assert.Null(guidDate);
            Assert.Contains("Type mismatch", err, StringComparison.Ordinal);
        }
        foreach ((ColumnDescriptor col, string expr) in new[]
        {
            (guidCol, "Date()"),
            (dtCol, "Date"),
            (dt2Col, "Date"),
        })
        {
            using IFieldDefault? failed = binder.BindDefault(table, col, expr, out string? notAdmitted, out ExpressionFailure? bindFailure);
            Assert.Null(failed);
            Assert.Null(notAdmitted);
            Assert.NotNull(bindFailure);
            Assert.False(bindFailure!.IsNotModelled, bindFailure.ToString());
            Assert.Equal(13, bindFailure.Number);
        }

        // Now() on DATETIME2 -> admitted.
        using (IFieldDefault? dt2Now = binder.BindDefault(table, dt2Col, "Now()", out string? err))
        {
            Assert.Null(err);
            Assert.NotNull(dt2Now);
        }
    }

    [Fact]
    public void Parameter_markers_and_where_date_truth_match_r_q129()
    {
        // evidence/r-q129-expr-funcs/param-markers-contexts-{accdb,mdb}:
        // 1. SQL fragments with allowForeignParameterMarkers=true:
        foreach (string callExpr in new[] { "@p(1)", ":p(1)", "?(1)" })
        {
            using ExpressionSyntax syn = ExpressionSyntax.ParseFragment(callExpr, 0, null, out _, allowForeignParameterMarkers: true);
            Assert.Null(syn.Failure);
            Assert.NotNull(syn.Root);
            using BoundExpression? b = BoundExpression.Bind(syn, new EmptySchema(), QueryCtx(), out ExpressionFailure? f);
            Assert.Null(b);
            Assert.Equal(3085, f?.Number);
        }

        foreach (string badExpr in new[] { "1@p", "1:p", "@@FOO", "?abc" })
        {
            using ExpressionSyntax syn = ExpressionSyntax.ParseFragment(badExpr, 0, null, out _, allowForeignParameterMarkers: true);
            Assert.NotNull(syn.Failure);
            Assert.False(syn.Failure!.IsNotModelled);
            Assert.Equal(ExpressionMessages.MissingOperator, syn.Failure.Message);
        }

        foreach (string bareMarker in new[] { "@", ":", "?" })
        {
            using ExpressionSyntax syn = ExpressionSyntax.ParseFragment(bareMarker, 0, null, out _, allowForeignParameterMarkers: true);
            Assert.Null(syn.Failure);
            Assert.Equal(SyntaxKind.Name, syn.Root?.Kind);
            Assert.True(syn.Root?.IsParameterMarker);
            Assert.Equal(bareMarker, syn.Root?.Text);
        }

        // 2. FindCriteria: @p / :p fail 3070; ? stays NotModelled.ParameterMarker (ACE 16 crashes 0xC0000005).
        TableDefinition table = MakeTable(MakeCol(0, "N", NativeTypes.Long, 4));
        var schema = new ExpressionSchema(table);
        foreach (string findExpr in new[] { "N = @p", "N = :p" })
        {
            Assert.Null(FindCriteria.Bind(findExpr, schema, FindCtx(), out ExpressionFailure? f));
            Assert.NotNull(f);
            Assert.False(f!.IsNotModelled);
            Assert.Equal(3070, f.Number);
        }
        Assert.Null(FindCriteria.Bind("N = ?", schema, FindCtx(), out ExpressionFailure? qFail));
        Assert.Equal("NotModelled.ParameterMarker", qFail?.NotModelled);

        // 3. Calculated column: [N] + ?, [N] + @p, [N] + :p capture FirstMissingField ("?", "@p", ":p").
        var binder = new ExpressionRuleBinder(QueryCtx());
        ColumnDescriptor calcCol = MakeCol(1, "C", NativeTypes.Long, 4);
        Assert.Equal("?", binder.FindMissingCalculatedField(table, calcCol, "[N] + ?"));
        Assert.Equal("@p", binder.FindMissingCalculatedField(table, calcCol, "[N] + @p"));
        Assert.Equal(":p", binder.FindMissingCalculatedField(table, calcCol, "[N] + :p"));

        // 4. WHERE <Date> predicate truthiness (r-q129 scalar-bool-date-coercions dv_w_lit0, dv_w_lit1).
        using (BoundExpression d0 = CompileQuery("#1899-12-30#"))
        {
            Assert.Equal(RowTest.NoMatch, d0.Test(EmptyRow.Instance));
        }
        using (BoundExpression d1 = CompileQuery("#2026-05-01#"))
        {
            Assert.Equal(RowTest.Match, d1.Test(EmptyRow.Instance));
        }
    }

    private static void AssertInt32(string expr, int expected)
    {
        using BoundExpression b = CompileQuery(expr);
        Assert.True(b.Evaluate(EmptyRow.Instance), b.LastFailure?.ToString());
        Assert.Equal(expected, (int)b.Value.Int64);
    }

    private static void AssertText(string expr, string expected)
    {
        using BoundExpression b = CompileQuery(expr);
        Assert.True(b.Evaluate(EmptyRow.Instance), b.LastFailure?.ToString());
        Assert.Equal(expected, Bstrs.Chars(b.Value.Pointer).ToString());
    }

    private static void AssertNull(string expr)
    {
        using BoundExpression b = CompileQuery(expr);
        Assert.True(b.Evaluate(EmptyRow.Instance), b.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.Null, b.Value.Vt);
    }

    private static void AssertEvalAce(string expr, int expectedAceNumber)
    {
        using BoundExpression b = CompileQuery(expr);
        Assert.False(b.Evaluate(EmptyRow.Instance));
        Assert.NotNull(b.LastFailure);
        Assert.False(b.LastFailure!.IsNotModelled, b.LastFailure.ToString());
        Assert.Equal(expectedAceNumber, b.LastFailure.Number);
    }

    private static void AssertBindAce(string expr, int expectedAceNumber, ExpressionContext ctx, ExpressionSchema schema)
    {
        using BoundExpression? b = BoundExpression.Compile(expr, schema, ctx, out ExpressionFailure? f);
        Assert.Null(b);
        Assert.NotNull(f);
        Assert.False(f!.IsNotModelled, f.ToString());
        Assert.Equal(expectedAceNumber, f.Number);
    }
}
