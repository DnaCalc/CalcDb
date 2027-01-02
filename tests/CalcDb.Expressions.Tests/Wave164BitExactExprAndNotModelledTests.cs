using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Values.Windows;

namespace CalcDb.Expressions.Tests;

/// <summary>
/// Wave 164 Track 1 expression tests covering
/// <c>evidence/r-q93-ready-gate/expr-financial-math-bitexact-and-notmodelled-accdb</c> (<c>b4ce3ced09.a1</c>):
/// <list type="bullet">
/// <item>Bit-exact <c>MathKernel</c> (<c>Exp</c>, <c>Log</c>, <c>Atn</c>) and <c>FinancialKernel</c>
/// (<c>FV</c>, <c>PV</c>, <c>Pmt</c>, <c>IPmt</c>, <c>PPmt</c>, <c>NPer</c>, <c>Rate</c>, <c>DDB</c>, <c>SLN</c>,
/// <c>SYD</c>), including <c>Null</c> -&gt; 3464, domain errors -&gt; 5, <c>IPmt(0, 3, 10, 1000, 0, 0)</c> -&gt; <c>-0.0</c>,
/// <c>Rate(10, -100, 1000, 0, 0, 0.05)</c> -&gt; 5, <c>FV(..., 2)</c> -&gt; due=1, and <c>DDB(-1000, 100, 5, 1)</c> -&gt; <c>0.0</c>.</item>
/// <item><c>IRR</c>, <c>MIRR</c>, <c>NPV</c>, <c>COALESCE</c>, <c>SQRT</c>, <c>ColumnHistory</c>: 3085 in Query,
/// 3072 <c>"Unknown function name"</c> in FindFirst; unprobed <c>QueryOnlyUnknownFunctions</c> stay <c>NotModelled.Function</c> in Find.</item>
/// <item>2-argument <c>IIf(False, x)</c> and <c>IIf(Null, x)</c> -&gt; <c>VT_NULL</c> in Query and Find; unprobed
/// <c>DefaultValue</c>/<c>ValidationRule</c>/<c>CalculatedColumn</c> stay <c>NotModelled.IIfMissingFalsePart</c>.</item>
/// <item>2-argument <c>CDec(expr, expr)</c> with literal or non-literal 2nd arg in Query and Find -&gt; <c>VT_I4 0</c>;
/// 1-arg <c>CDec(2.5)</c> -&gt; 3075; unprobed <c>DefaultValue</c>/<c>ValidationRule</c> stay <c>NotModelled.Function</c>.</item>
/// <item><c>Date()</c>, <c>Now()</c>, <c>Time()</c> in <c>DefaultValue</c> on <c>LONG</c> columns and in field/table
/// <c>ValidationRule</c>.</item>
/// </list>
/// </summary>
[Collection(AllocationBudgets.Name)]
public sealed class Wave164BitExactExprAndNotModelledTests
{
    private static TextCollation HostTextOrder(uint lcid) =>
        OperatingSystem.IsWindows() ? WindowsTextCollation.For(lcid) : PortableTextCollation.For(lcid);

    private static ExpressionContext MakeContext(ExpressionUse use) => new(
        1033,
        TextCompareMode.Database,
        DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0)),
        use,
        HostTextOrder(1033));

    private static readonly ExpressionContext QueryContext = MakeContext(ExpressionUse.Query);
    private static readonly ExpressionContext FindContext = MakeContext(ExpressionUse.Find);
    private static readonly ExpressionContext ValidationContext = MakeContext(ExpressionUse.ValidationRule);
    private static readonly ExpressionContext DefaultContext = MakeContext(ExpressionUse.DefaultValue);
    private static readonly EmptySchema Schema = new();

    [Theory]
    [InlineData("FV(Null, 10, -100)")]
    [InlineData("PV(Null, 10, -100)")]
    [InlineData("Pmt(0.05, Null, 1000)")]
    [InlineData("IPmt(0.05, Null, 10, 1000)")]
    [InlineData("PPmt(0.05, 1, Null, 1000)")]
    [InlineData("NPer(0.05, -100, Null)")]
    [InlineData("Rate(10, Null, 1000)")]
    [InlineData("DDB(Null, 100, 5, 1)")]
    [InlineData("SLN(Null, 100, 5)")]
    [InlineData("SYD(1000, 100, Null, 1)")]
    public void All_ten_financial_functions_reject_Null_with_3464(string expression)
    {
        // evidence/r-q93-ready-gate/expr-financial-math-bitexact-and-notmodelled-accdb (b4ce3ced09.a1 calls 80..89)
        AssertEvalAce(expression, AceError.TypeMismatch);
    }

    [Theory]
    [InlineData("Rate(10, -100, 1000, 0, 0, 0.05)")]
    [InlineData("Pmt(0.05, 0, 1000)")]
    [InlineData("IPmt(0.05, 0, 10, 1000)")]
    [InlineData("IPmt(0.05, 11, 10, 1000)")]
    [InlineData("PPmt(0.05, 0, 10, 1000)")]
    [InlineData("NPer(0, 0, 1000)")]
    [InlineData("Rate(0, -150, 1000)")]
    [InlineData("Rate(10, 150, 1000)")]
    [InlineData("DDB(1000, 100, 5, 6)")]
    [InlineData("SLN(1000, 100, 0)")]
    [InlineData("SYD(1000, 100, 0, 1)")]
    [InlineData("SYD(1000, 100, 5, 6)")]
    public void Financial_domain_and_convergence_errors_fail_5(string expression)
    {
        // evidence/r-q93-ready-gate/expr-financial-math-bitexact-and-notmodelled-accdb (b4ce3ced09.a1 calls 70, 94..100, 105..108)
        AssertEvalAce(expression, AceError.InvalidProcedureCall);
    }

    [Fact]
    public void Financial_and_math_edges_match_r93_exact_bits()
    {
        // evidence/r-q93-ready-gate/expr-financial-math-bitexact-and-notmodelled-accdb (b4ce3ced09.a1):
        AssertDoubleBits("IPmt(0, 3, 10, 1000, 0, 0)", 0x8000_0000_0000_0000UL);
        AssertDoubleBits("FV(0.05, 10, -100, 0, 2)", 0x4094_A2B7_0163_599CUL);
        AssertDoubleBits("DDB(-1000, 100, 5, 1)", 0x0000_0000_0000_0000UL);
        AssertDoubleBits("DDB(1000, 100, 5, 5)", 0x403D_9999_9999_9996UL);
        AssertDoubleBits("Exp(1)", 0x4005_BF0A_8B14_5769UL);
        AssertDoubleBits("Exp(-0.5)", 0x3FE3_68B2_FC6F_960AUL);
        AssertDoubleBits("Log(2)", 0x3FE6_2E42_FEFA_39EFUL);
        AssertDoubleBits("Log(10)", 0x4002_6BB1_BBB5_5516UL);
        AssertDoubleBits("Atn(1)", 0x3FE9_21FB_5444_2D18UL);
        AssertDoubleBits("Atn(2)", 0x3FF1_B6E1_92EB_BE44UL);
    }

    [Theory]
    [InlineData("ColumnHistory('T1', 'S', 'ID=1')", "ColumnHistory")]
    [InlineData("COALESCE(1, 2)", "COALESCE")]
    [InlineData("SQRT(4)", "SQRT")]
    [InlineData("IRR(1)", "IRR")]
    [InlineData("NPV(0.1, 1)", "NPV")]
    [InlineData("MIRR(1, 0.1, 0.1)", "MIRR")]
    public void Six_recorded_unknown_functions_fail_3085_in_Query_3072_in_Find_and_stay_NotModelled_in_Default_Validation(string expr, string name)
    {
        // evidence/r-q93-ready-gate/expr-financial-math-bitexact-and-notmodelled-accdb (b4ce3ced09.a1 calls 109..111, 140..149)
        using (BoundExpression? q = BoundExpression.Compile(expr, Schema, QueryContext, out ExpressionFailure? qf))
        {
            Assert.Null(q);
            Assert.NotNull(qf);
            Assert.False(qf!.IsNotModelled, qf.ToString());
            Assert.Equal(3085, qf.Number);
            Assert.Equal($"Undefined function '{name}' in expression.", qf.Message);
        }
        using (BoundExpression? f = BoundExpression.Compile(expr, Schema, FindContext, out ExpressionFailure? ff))
        {
            Assert.Null(f);
            Assert.NotNull(ff);
            Assert.False(ff!.IsNotModelled, ff.ToString());
            Assert.Equal(3072, ff.Number);
            Assert.Equal(ExpressionMessages.UnknownFunction, ff.Message);
        }
        // evidence/r-q129-expr-funcs/func-availability-contexts-{accdb,mdb} (vr_*/dv_* ColumnHistory, COALESCE, UPPER, TotallyUnknownFn):
        // unknown functions in DefaultValue and ValidationRule fail ACE 3388.
        foreach (ExpressionContext ruleOrDefaultCtx in new[] { DefaultContext, ValidationContext })
        {
            using BoundExpression? u = BoundExpression.Compile(expr, Schema, ruleOrDefaultCtx, out ExpressionFailure? uf);
            Assert.Null(u);
            Assert.NotNull(uf);
            Assert.False(uf!.IsNotModelled);
            Assert.Equal(3388, uf.Number);
        }
    }

    [Fact]
    public void Two_arg_IIf_and_CDec_match_r93_and_preserve_unprobed_boundaries()
    {
        // evidence/r-q93-ready-gate/expr-financial-math-bitexact-and-notmodelled-accdb (b4ce3ced09.a1 calls 150..157, 160..175) &
        // evidence/r-q95-ready-gate/calcvba-shared-values-format-coercion-and-errors-accdb (bf094a5daa.a1 calls 122..152):
        // 2-arg IIf(False, 1) and IIf(Null, 1) -> VT_NULL in Query, Find, DefaultValue, and ValidationRule;
        // unprobed CalculatedColumn stays NotModelled.IIfMissingFalsePart.
        foreach (string iifExpr in new[] { "IIf(False, 1)", "IIf(Null, 1)" })
        {
            foreach (ExpressionContext admitted in new[] { QueryContext, FindContext, DefaultContext, ValidationContext })
            {
                using BoundExpression? e = BoundExpression.Compile(iifExpr, Schema, admitted, out ExpressionFailure? bf);
                Assert.Null(bf);
                Assert.True(e!.Evaluate(EmptyRow.Instance), e.LastFailure?.ToString());
                Assert.Equal((ushort)VarType.Null, e.Value.Vt);
            }
            using BoundExpression? calc = BoundExpression.CompileCalculated(iifExpr, Schema, ValidationContext, out ExpressionFailure? calcBf);
            Assert.Null(calcBf);
            Assert.False(calc!.Evaluate(EmptyRow.Instance));
            Assert.Equal("NotModelled.IIfMissingFalsePart", calc.LastFailure?.NotModelled);
        }

        // 2-arg CDec with non-literal 2nd arg (including Null column) in Query & Find -> VT_I4 0; 1-arg CDec -> 3075.
        var slotSchema = new SingleSlotSchema("N", VarType.I4, StaticType.Value);
        foreach (NativeVariant colVal in new[]
        {
            new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 },
            new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 0 },
            new NativeVariant { Vt = (ushort)VarType.Null },
        })
        {
            var row = new SingleSlotRow(colVal);
            foreach (ExpressionContext admitted in new[] { QueryContext, FindContext })
            {
                using BoundExpression? e = BoundExpression.Compile("CDec(1.234, N)", slotSchema, admitted, out ExpressionFailure? bf);
                Assert.Null(bf);
                Assert.True(e!.Evaluate(row), e.LastFailure?.ToString());
                Assert.Equal((ushort)VarType.I4, e.Value.Vt);
                Assert.Equal(0L, e.Value.Int64);
            }
        }
        using (BoundExpression? cdec1 = BoundExpression.Compile("CDec(2.5)", Schema, QueryContext, out ExpressionFailure? cdec1Fail))
        {
            Assert.Null(cdec1);
            Assert.Equal(3075, cdec1Fail?.Number);
        }
        // evidence/r-q129-expr-funcs/func-availability-contexts-{accdb,mdb} (vr_cdec2, dv_cdec2):
        // 2-arg CDec is also admitted in DefaultValue and ValidationRule and evaluates to VT_I4 0.
        foreach (ExpressionContext ruleOrDefaultCtx in new[] { DefaultContext, ValidationContext })
        {
            using BoundExpression? u = BoundExpression.Compile("CDec(1.234, 2)", Schema, ruleOrDefaultCtx, out ExpressionFailure? uf);
            Assert.Null(uf);
            Assert.NotNull(u);
            Assert.True(u!.Evaluate(EmptyRow.Instance), u.LastFailure?.ToString());
            Assert.Equal(0L, u.Value.Int64);
        }
    }

    [Fact]
    public void Date_Now_Time_admit_Long_DefaultValue_and_field_and_table_ValidationRule()
    {
        // evidence/r-q93-ready-gate/expr-financial-math-bitexact-and-notmodelled-accdb (b4ce3ced09.a1 calls 184..231):
        // Fixed clock: 2026-12-22 19:34:15 -> OA Date 46378.81545138889; CLng(Date())=46378, CLng(Now())=46379, CLng(Time())=1.
        var fixedNow = new DateTime(2026, 12, 22, 19, 34, 15);
        using IDisposable clock = BoundExpression.PushClock(() => fixedNow);

        ColumnDescriptor longCol = MakeColumn(0, "LDate", NativeTypes.Long, 4, 0);
        ColumnDescriptor dateCol = MakeColumn(1, "VDate", NativeTypes.DateTime, 8, 4);
        ColumnDescriptor intCol = MakeColumn(2, "S", NativeTypes.Integer, 2, 12);
        TableDefinition table = MakeTable(longCol, dateCol, intCol);
        var binder = new ExpressionRuleBinder(QueryContext);

        (string Expr, int ExpectedLong)[] defaults =
        [
            ("Date()", 46378),
            ("Now()", 46379),
            ("Time()", 1),
        ];
        foreach ((string expr, int expected) in defaults)
        {
            using IFieldDefault? def = binder.BindDefault(table, longCol, expr, out string? notAdmitted);
            Assert.Null(notAdmitted);
            Assert.NotNull(def);
            Assert.True(def!.Sample(out NativeVariant sampled, out string? evalErr), evalErr);
            Assert.Equal((ushort)VarType.Date, sampled.Vt);
            ConversionResult conv = AssignmentConversion.Convert(sampled, longCol, 1033, allowDaoConversions: true);
            Assert.True(conv.Succeeded);
            Assert.Equal(expected, (int)conv.Value.Integer);
        }

        // evidence/r-q95-ready-gate/calcvba-shared-values-format-coercion-and-errors-accdb (bf094a5daa.a1 calls 153..203):
        // Integer (SHORT) column now admits Date()/Now()/Time() binding (Date()/Now() overflow Int16 on conversion; Time() rounds via CInt);
        // unprobed Byte column stays refused as NotModelled.Function.
        using (IFieldDefault? shortDate = binder.BindDefault(table, intCol, "Date()", out string? intErr))
        {
            Assert.Null(intErr);
            Assert.NotNull(shortDate);
            Assert.True(shortDate!.Sample(out NativeVariant sampled, out string? sErr), sErr);
            ConversionResult conv = AssignmentConversion.Convert(sampled, intCol, 1033, allowDaoConversions: true);
            Assert.False(conv.Succeeded);
        }
        // evidence/r-q99-ready-gate/expr-clock-default-and-find-accdb (c68b9d07f5.a1 calls 138..149):
        // Byte admits Date() binding and overflows 6 on Sample; unrecorded Binary stays NotModelled.Function.
        ColumnDescriptor byteCol = intCol with { Name = "VByte", TypeCode = NativeTypes.Byte, Length = 1 };
        using (IFieldDefault? byteDate = binder.BindDefault(table, byteCol, "Date()", out string? byteErr))
        {
            Assert.Null(byteErr);
            Assert.NotNull(byteDate);
            Assert.False(byteDate!.Sample(out _, out string? ovfErr));
            Assert.Contains("Overflow", ovfErr, StringComparison.Ordinal);
        }
        // evidence/r-q129-expr-funcs/func-availability-contexts-{accdb,mdb} (clk_bin_date):
        // Binary admits Date() default binding and samples 8 little-endian OA Date bytes.
        ColumnDescriptor binCol = intCol with { Name = "VBin", TypeCode = NativeTypes.Binary, Length = 8 };
        using (IFieldDefault? okBin = binder.BindDefault(table, binCol, "Date()", out string? binErr))
        {
            Assert.Null(binErr);
            Assert.NotNull(okBin);
            Assert.True(okBin!.Sample(out NativeVariant bv, out string? sErr), sErr);
            Assert.Equal((ushort)(VarType.Array | VarType.UI1), bv.Vt);
        }

        // Field ValidationRule: <=Date(), <=Now(), <=Time() Or >=#00:00:00#
        using IMutationRule? fDateRule = binder.BindFieldRule(table, dateCol, "<=Date()", out string? fdErr);
        Assert.Null(fdErr);
        Assert.NotNull(fDateRule);
        Assert.Equal(RuleVerdict.Admit, fDateRule!.Evaluate(new SingleColumnCursor(table, dateCol, new DateTime(2000, 1, 1).ToOADate())).Verdict);
        Assert.Equal(RuleVerdict.Reject, fDateRule.Evaluate(new SingleColumnCursor(table, dateCol, new DateTime(2099, 1, 1).ToOADate())).Verdict);

        using IMutationRule? fNowRule = binder.BindFieldRule(table, dateCol, "<=Now()", out string? fnErr);
        Assert.Null(fnErr);
        Assert.NotNull(fNowRule);
        Assert.Equal(RuleVerdict.Admit, fNowRule!.Evaluate(new SingleColumnCursor(table, dateCol, new DateTime(2000, 1, 1).ToOADate())).Verdict);
        Assert.Equal(RuleVerdict.Reject, fNowRule.Evaluate(new SingleColumnCursor(table, dateCol, new DateTime(2099, 1, 1).ToOADate())).Verdict);

        using IMutationRule? fTimeRule = binder.BindFieldRule(table, dateCol, "<=Time() Or >=#00:00:00#", out string? ftErr);
        Assert.Null(ftErr);
        Assert.NotNull(fTimeRule);
        Assert.Equal(RuleVerdict.Admit, fTimeRule!.Evaluate(new SingleColumnCursor(table, dateCol, new TimeSpan(0, 0, 1).TotalDays)).Verdict);

        // Table ValidationRule: [VDate] <= Date()
        using IMutationRule? tRule = binder.BindTableRule(table, "[VDate] <= Date()", out string? trErr);
        Assert.Null(trErr);
        Assert.NotNull(tRule);
        Assert.Equal(RuleVerdict.Admit, tRule!.Evaluate(new SingleColumnCursor(table, dateCol, new DateTime(2000, 1, 1).ToOADate())).Verdict);
        Assert.Equal(RuleVerdict.Reject, tRule.Evaluate(new SingleColumnCursor(table, dateCol, new DateTime(2099, 1, 1).ToOADate())).Verdict);
    }

    private static void AssertDoubleBits(string expression, ulong expectedBits)
    {
        using BoundExpression? bound = BoundExpression.Compile(expression, Schema, QueryContext, out ExpressionFailure? fail);
        Assert.Null(fail);
        Assert.NotNull(bound);
        Assert.True(bound!.Evaluate(EmptyRow.Instance), bound.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.R8, bound.Value.Vt);
        Assert.Equal(expectedBits, BitConverter.DoubleToUInt64Bits(bound.Value.Double));
    }

    private static void AssertEvalAce(string expression, int expectedError)
    {
        using BoundExpression? bound = BoundExpression.Compile(expression, Schema, QueryContext, out ExpressionFailure? fail);
        Assert.Null(fail);
        Assert.NotNull(bound);
        Assert.False(bound!.Evaluate(EmptyRow.Instance));
        Assert.NotNull(bound.LastFailure);
        Assert.False(bound.LastFailure!.IsNotModelled, bound.LastFailure.ToString());
        Assert.Equal(expectedError, bound.LastFailure.Number);
    }

    private static ColumnDescriptor MakeColumn(int ordinal, string name, byte typeCode, ushort length, ushort offset) => new()
    {
        Ordinal = ordinal,
        Name = name,
        TypeCode = typeCode,
        PhysicalNumber = ordinal,
        VariableIndex = 0,
        ColumnId = ordinal,
        TypeInfo = 0,
        Flags = 0x03,
        ExtendedFlags = 0,
        FixedOffset = offset,
        IsFixed = true,
        Length = length,
    };

    private static TableDefinition MakeTable(params ColumnDescriptor[] columns) => new()
    {
        FirstPage = 1,
        Segments = [],
        RowCount = 0,
        TableType = 0x4E,
        MaxColumns = (ushort)columns.Length,
        VariableColumns = 0,
        ColumnCount = (ushort)columns.Length,
        LogicalIndexCount = 0,
        RealIndexCount = 0,
        OwnedMap = default,
        FreeMap = default,
        Columns = columns,
    };

    private sealed class EmptySchema : ExpressionSchema
    {
        public override ColumnBinding? Resolve(string name, out ExpressionFailure? failure)
        {
            failure = ExpressionFailure.Ace(ExpressionPhase.Bind, 3061, $"unknown {name}");
            return null;
        }
    }

    private sealed class EmptyRow : IExpressionRow
    {
        public static readonly EmptyRow Instance = new();
        public IRecordCursor? Source(int source) => null;
        public NativeVariant Slot(int slot) => default;
    }

    private sealed class SingleSlotSchema(string columnName, VarType vt, StaticType staticType) : ExpressionSchema
    {
        public override SlotBinding? Substitute(SyntaxNode node) =>
            node.Kind == SyntaxKind.Name && node.Text!.Equals(columnName, StringComparison.OrdinalIgnoreCase)
                ? new SlotBinding(0, vt, staticType)
                : null;
    }

    private sealed class SingleSlotRow(NativeVariant value) : IExpressionRow
    {
        public IRecordCursor? Source(int source) => null;
        public NativeVariant Slot(int slot) => slot == 0 ? value : default;
    }

    private sealed class SingleColumnCursor(TableDefinition table, ColumnDescriptor target, double oaDate) : IRecordCursor
    {
        public TableDefinition Table => table;
        public bool Bof => false;
        public bool Eof => false;
        public bool NoMatch => false;
        public long RecordCount => 1;
        public MoveOutcome MoveFirst() => MoveOutcome.NotSupported;
        public MoveOutcome MoveLast() => MoveOutcome.NotSupported;
        public MoveOutcome MoveNext() => MoveOutcome.NotSupported;
        public MoveOutcome MovePrevious() => MoveOutcome.NotSupported;
        public MoveOutcome Move(long rows) => MoveOutcome.NotSupported;
        public byte[]? GetBookmark(out CursorFailure? failure) { failure = CursorFailure.NotObserved; return null; }
        public CursorFailure? SetBookmark(ReadOnlySpan<byte> bookmark) => CursorFailure.NotObserved;
        public FieldResult Read(ColumnDescriptor column) =>
            column.Ordinal == target.Ordinal
                ? FieldResult.Of(new NativeValue(NativeKind.DateTime) { Bits = BitConverter.DoubleToUInt64Bits(oaDate) })
                : FieldResult.Of(new NativeValue(NativeKind.Null));
        public TextFieldRead ReadText(ColumnDescriptor column) => new(Read(column));
        public void Dispose() { }
    }
}
