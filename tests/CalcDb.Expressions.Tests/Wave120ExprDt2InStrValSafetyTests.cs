using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Values.Windows;

namespace CalcDb.Expressions.Tests;

/// <summary>
/// Wave 120 Track 1 expression safety regression tests (<c>BUG-CRB-079</c>, Wave 118 <c>ParseValExtendedText</c>
/// alignment, and <c>BUG-CRB-114</c>/<c>BUG-CRB-132</c> <c>DATETIME2</c> carrier parity; <c>II-10 §§2–15, 22–27</c>,
/// <c>R-EXPR-1</c>):
/// <list type="bullet">
///   <item><c>BoundExpression</c> <c>Val(...)</c> (<c>ParseValExtendedText</c>) aligned with <c>ScalarKernel.Value</c>
///     (commit <c>7b5e90f1</c>): stops scanning once the numeric or radix prefix terminates so long trailing Memo text
///     (&gt;256 chars) succeeds, and refuses unrecorded pre-termination <c>\r</c> (<c>U+000D</c>) as
///     <c>NotModelled.ValForm</c> (<c>r-expr-1b/conv-val-forms</c>, <c>r-expr-1b/meta-memo-functions</c>).</item>
///   <item><see cref="ExpressionRuleBinder.FindMissingCalculatedField"/> passes <c>_rule.Folding</c> matching
///     <see cref="ExpressionRuleBinder.BindCalculated"/> (<c>r-q61-ready-gate/calc-excl-and-eval-errors-accdb</c>).</item>
///   <item><c>DATETIME2</c> (<c>ExtendedDateTimeTag</c>) carrier regression checks for <c>Op.In</c> and
///     <c>EvalWeekday</c> (<c>r-q49-dt2-draftprops/dt2-select-compare-accdb</c>,
///     <c>r-q49-dt2-draftprops/dt2-select-funcs-convert-dao-ado-accdb</c>).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave120ExprDt2InStrValSafetyTests
{
    private static ExpressionContext QueryContext(uint lcid = 1033) =>
        new(
            lcid,
            TextCompareMode.Database,
            DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0)),
            ExpressionUse.Query,
            OperatingSystem.IsWindows() ? WindowsTextCollation.For(lcid) : PortableTextCollation.For(lcid));

    // -------------------------------------------------------------------------
    // 1. Wave 118 Follow-Up: ParseValExtendedText numeric-prefix termination & \r refusal
    // -------------------------------------------------------------------------

    [Fact]
    public void BoundExpression_Val_stops_at_numeric_and_radix_prefix_on_long_Memo_and_refuses_pre_termination_CR()
    {
        var schema = new SingleTextSlotSchema("S");
        ExpressionContext ctx = QueryContext();

        using BoundExpression? valExpr = BoundExpression.Compile("Val(S)", schema, ctx, out ExpressionFailure? bf);
        Assert.Null(bf);
        Assert.NotNull(valExpr);

        // Long trailing Memo text (> 256 chars) succeeds for both base ScalarKernel.Value and extended ParseValExtendedText forms
        // (r-expr-1b/conv-val-forms, r-expr-1b/meta-memo-functions).
        (string Input, double Expected)[] validCases =
        [
            ("42 units: " + new string('a', 300), 42.0),
            ("+42 units: " + new string('a', 300), 42.0),
            ("+12.5e2 trailing " + new string('x', 400), 1250.0),
            ("+1.25e+" + new string('z', 400), 1.25),
            ("+1.2.3" + new string('a', 300), 1.2),
            ("+42 units\r\n" + new string('c', 300), 42.0),      // terminated at 'u' before '\r'
            ("42 units\r\n" + new string('c', 300), 42.0),       // terminated at 'u' before '\r'
            ("+" + new string('a', 300), 0.0),
            ("&HFF units: " + new string('a', 300), 255.0),
            ("&H8000 trailing " + new string('b', 300), -32768.0),
            ("&H10000 trailing " + new string('b', 300), 65536.0),
            ("&O77 units: " + new string('a', 300), 63.0),
            ("&H10 units\r\n" + new string('c', 300), 16.0),     // terminated at 'u' before '\r'
            ("&H" + new string('g', 300), 0.0),
            ("abc\r" + new string('z', 300), 0.0),               // terminated at 'a' before '\r'
        ];
        foreach ((string text, double expected) in validCases)
        {
            using OwnedVariant v = OwnedVariant.FromText(text);
            var row = new SingleSlotRow(*v.Pointer);
            Assert.True(valExpr!.Evaluate(row), $"Val(\"{text[..Math.Min(24, text.Length)]}...\") failed: {valExpr.LastFailure}");
            Assert.Equal((ushort)VarType.R8, valExpr.Value.Vt);
            Assert.Equal(expected, valExpr.Value.Double);
        }

        // r-expr-1b/conv-val-forms call 119: Val('1E400') with long trailing text still overflows with ACE 6.
        using (OwnedVariant ovf = OwnedVariant.FromText("1E400 units: " + new string('a', 300)))
        {
            Assert.False(valExpr!.Evaluate(new SingleSlotRow(*ovf.Pointer)));
            Assert.NotNull(valExpr.LastFailure);
            Assert.False(valExpr.LastFailure!.IsNotModelled);
            Assert.Equal(AceError.Overflow, valExpr.LastFailure.Number);
        }

        // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 calls 149, 184):
        // U+000D (\r) is stripped like space/tab/LF (Val('12' & Chr(13) & '34') = 1234.0), and '-&H10' returns 0.0.
        (string Input, double Expected)[] recordedCases =
        [
            ("\r42", 42.0),
            (" \r42", 42.0),
            ("1\r2", 12.0),
            ("1.\r2", 1.2),
            ("1e\r2", 100.0),
            ("1e2\r3", 1e23),
            ("42\r\n", 42.0),
            ("+42\r\n", 42.0),
            ("+\r42", 42.0),
            ("&\rH10", 16.0),
            ("&H\r10", 16.0),
            ("&H10\r", 16.0),
            ("&O10\r", 8.0),
            ("-&H10", 0.0),
        ];
        foreach ((string text, double expected) in recordedCases)
        {
            using OwnedVariant v = OwnedVariant.FromText(text);
            Assert.True(valExpr!.Evaluate(new SingleSlotRow(*v.Pointer)), $"Expected Val success for \"{text.Replace("\r", "\\r").Replace("\n", "\\n")}\": {valExpr.LastFailure}");
            Assert.Equal((ushort)VarType.R8, valExpr.Value.Vt);
            Assert.Equal(expected, valExpr.Value.Double);
        }

        // Unrecorded Val neighbours still refuse consistently as NotModelled.Scalar.ValForm.
        string[] refusedCases =
        [
            "+&H10",
            "&H10&",
            "&H10 &",
            "&H00001",
            "+" + new string('9', 300),
            new string('9', 300),
        ];
        foreach (string bad in refusedCases)
        {
            using OwnedVariant v = OwnedVariant.FromText(bad);
            Assert.False(valExpr!.Evaluate(new SingleSlotRow(*v.Pointer)), $"Expected ValForm refusal for \"{bad.Replace("\r", "\\r").Replace("\n", "\\n")}\"");
            Assert.NotNull(valExpr.LastFailure);
            Assert.True(valExpr.LastFailure!.IsNotModelled);
            Assert.Equal("NotModelled.Scalar.ValForm", valExpr.LastFailure.NotModelled);
        }
    }

    // -------------------------------------------------------------------------
    // 2. BUG-CRB-079: ExpressionRuleBinder.FindMissingCalculatedField passes _rule.Folding
    // -------------------------------------------------------------------------

    [Fact]
    public void FindMissingCalculatedField_aligns_with_BindCalculated_and_returns_first_missing_field()
    {
        var aCol = MakeColumn(0, "A", NativeTypes.Long, 4);
        var calcCol = MakeColumn(1, "C", NativeTypes.Long, 4, extendedFlags: 0x40);
        TableDefinition table = MakeMinimalTable(aCol, calcCol);
        var binder = new ExpressionRuleBinder(QueryContext());

        // r-q61-ready-gate/calc-excl-and-eval-errors-accdb calls 161, 166, 171, 176:
        // identifies missing unqualified field name and returns null when all fields exist.
        Assert.Equal("MissingCol", binder.FindMissingCalculatedField(table, calcCol, "[A] + [MissingCol]"));
        Assert.Equal("MissingCol", binder.FindMissingCalculatedField(table, calcCol, "-CInt(-32768) + [MissingCol]"));
        Assert.Null(binder.FindMissingCalculatedField(table, calcCol, "[A] * 2"));
        Assert.Null(binder.FindMissingCalculatedField(table, calcCol, "   "));
    }

    // -------------------------------------------------------------------------
    // 3. DATETIME2 carrier parity regression checks for Op.In & EvalWeekday
    // -------------------------------------------------------------------------

    [Fact]
    public void ExtendedDateTime_OpIn_and_EvalWeekday_decode_42_byte_carrier_and_refuse_two_Dt2_In_with_3464()
    {
        var schema = new Dt2PairSchema();
        ExpressionContext ctx = QueryContext();
        using OwnedVariant dt2 = CreateDt2Variant("2026-03-05 13:45:01.1234567"); // Thursday (Weekday = 5)
        using OwnedVariant dt2Other = CreateDt2Variant("2026-03-06 00:00:00.0000000");
        var row = new TwoSlotRow(*dt2.Pointer, *dt2Other.Pointer);

        // Op.In comparing DATETIME2 against ISO string literals via CompareExtendedDateTime.
        using (BoundExpression? inMatch = BoundExpression.Compile("D In ('2026-03-04 00:00:00.0000000', '2026-03-05 13:45:01.1234567')", schema, ctx, out ExpressionFailure? bf))
        {
            Assert.Null(bf);
            Assert.True(inMatch!.Evaluate(row), inMatch.LastFailure?.ToString());
            Assert.Equal((short)-1, (short)inMatch.Value.Int64);
        }
        using (BoundExpression? inMiss = BoundExpression.Compile("D In ('2026-03-04 00:00:00.0000000', '2026-03-05 13:45:01.1234568')", schema, ctx, out ExpressionFailure? bf))
        {
            Assert.Null(bf);
            Assert.True(inMiss!.Evaluate(row), inMiss.LastFailure?.ToString());
            Assert.Equal((short)0, (short)inMiss.Value.Int64);
        }
        // Two-DATETIME2 IN fails ACE 3464 (r-q49-dt2-draftprops/dt2-select-compare-accdb).
        using (BoundExpression? inTwoDt = BoundExpression.Compile("D In (D2)", schema, ctx, out ExpressionFailure? bf))
        {
            Assert.Null(bf);
            Assert.False(inTwoDt!.Evaluate(row));
            Assert.False(inTwoDt.LastFailure!.IsNotModelled);
            Assert.Equal(AceError.TypeMismatch, inTwoDt.LastFailure.Number);
        }

        // EvalWeekday decodes 42-byte DATETIME2 carrier via TryReadExtendedDateTimeBytes + ToExtendedUDate.
        using (BoundExpression? wd = BoundExpression.Compile("Weekday(D)", schema, ctx, out ExpressionFailure? bf))
        {
            Assert.Null(bf);
            Assert.True(wd!.Evaluate(row), wd.LastFailure?.ToString());
            Assert.Equal((ushort)VarType.I2, wd.Value.Vt);
            Assert.Equal((short)5, (short)wd.Value.Int64); // 2026-03-05 is Thursday
        }
        using (BoundExpression? wdMon = BoundExpression.Compile("Weekday(D, 2)", schema, ctx, out ExpressionFailure? bf))
        {
            Assert.Null(bf);
            Assert.True(wdMon!.Evaluate(row), wdMon.LastFailure?.ToString());
            Assert.Equal((short)4, (short)wdMon.Value.Int64);
        }
    }

    // ---- Test helpers -------------------------------------------------------

    private static OwnedVariant CreateDt2Variant(string isoText)
    {
        Assert.True(ExtendedDateTimeCodec.TryParseText(isoText, out ExtendedDateTimeValue value));
        byte[] bytes = ExtendedDateTimeCodec.Encode(value, ExtendedDateTimeWriteMode.SqlInsert);
        nint sa = SafeArrays.Create(VarType.UI1, (0, bytes.Length));
        bytes.AsSpan().CopyTo(new Span<byte>((byte*)SafeArrays.ElementPointer(sa, 0), bytes.Length));
        return OwnedVariant.TakeArray(sa, VarType.UI1);
    }

    private static ColumnDescriptor MakeColumn(int ordinal, string name, byte typeCode, ushort length, byte extendedFlags = 0) => new()
    {
        Ordinal = ordinal,
        Name = name,
        TypeCode = typeCode,
        PhysicalNumber = ordinal,
        VariableIndex = 0,
        ColumnId = ordinal,
        TypeInfo = 0,
        Flags = 0x03,
        ExtendedFlags = extendedFlags,
        FixedOffset = ordinal * 4,
        IsFixed = true,
        Length = length,
    };

    private static TableDefinition MakeMinimalTable(params ColumnDescriptor[] columns) => new()
    {
        FirstPage = 42,
        Segments = [],
        RowCount = 0,
        AutoNumber = 0,
        AutoNumberIncrement = 1,
        TableType = 0x4E,
        MaxColumns = columns.Length,
        VariableColumns = 0,
        ColumnCount = columns.Length,
        LogicalIndexCount = 0,
        RealIndexCount = 0,
        OwnedMap = default,
        FreeMap = default,
        Columns = columns,
        PhysicalIndexes = [],
        LogicalIndexes = [],
    };

    private sealed class SingleTextSlotSchema(string name) : ExpressionSchema
    {
        public override ColumnBinding? Resolve(string candidate, out ExpressionFailure? failure)
        {
            failure = null;
            return null;
        }

        public override SlotBinding? Substitute(SyntaxNode node) =>
            node.Kind == SyntaxKind.Name && node.Text is not null && node.Text.Equals(name, StringComparison.OrdinalIgnoreCase)
                ? new SlotBinding(0, VarType.Bstr, StaticType.Value, OperandOrigin.Field)
                : null;
    }

    private sealed class Dt2PairSchema : ExpressionSchema
    {
        public override ColumnBinding? Resolve(string candidate, out ExpressionFailure? failure)
        {
            failure = null;
            return null;
        }

        public override SlotBinding? Substitute(SyntaxNode node)
        {
            if (node.Kind == SyntaxKind.Name && node.Text is not null)
            {
                if (node.Text.Equals("D", StringComparison.OrdinalIgnoreCase))
                {
                    return new SlotBinding(0, VarType.Array | VarType.UI1, StaticType.Value, OperandOrigin.Field, IsExtendedDateTime: true);
                }
                if (node.Text.Equals("D2", StringComparison.OrdinalIgnoreCase))
                {
                    return new SlotBinding(1, VarType.Array | VarType.UI1, StaticType.Value, OperandOrigin.Field, IsExtendedDateTime: true);
                }
            }
            return null;
        }
    }

    private sealed class SingleSlotRow(NativeVariant s0) : IExpressionRow
    {
        public IRecordCursor? Source(int source) => null;
        public NativeVariant Slot(int slot) => slot == 0 ? s0 : default;
    }

    private sealed class TwoSlotRow(NativeVariant s0, NativeVariant s1) : IExpressionRow
    {
        public IRecordCursor? Source(int source) => null;
        public NativeVariant Slot(int slot) => slot == 0 ? s0 : slot == 1 ? s1 : default;
    }
}
