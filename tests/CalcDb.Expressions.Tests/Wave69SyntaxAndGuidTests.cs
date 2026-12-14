using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Expressions.Tests;

public sealed unsafe class Wave69SyntaxAndGuidTests
{
    private static readonly ExpressionContext Ctx =
        new(7177, TextCompareMode.Database, new DatabaseCollation(SortDescriptors.General, "1033/1"));

    private static ColumnDescriptor Col(string name, int phys, int fixedOffset) => new()
    {
        Name = name,
        TypeCode = NativeTypes.Long,
        PhysicalNumber = phys,
        VariableIndex = 0,
        ColumnId = phys,
        TypeInfo = 0,
        Flags = 1,
        ExtendedFlags = 0,
        FixedOffset = fixedOffset,
        Length = 4,
        IsFixed = true,
    };

    private static TableDefinition TableWithBracketedKeywordColumns() => new()
    {
        FirstPage = 2,
        Segments = [],
        RowCount = 0,
        TableType = 0x4E,
        MaxColumns = 3,
        VariableColumns = 0,
        ColumnCount = 3,
        LogicalIndexCount = 0,
        RealIndexCount = 0,
        OwnedMap = default,
        FreeMap = default,
        Columns =
        [
            Col("Select", 0, 0),
            Col("Exists", 1, 4),
            Col("ALike", 2, 8),
        ],
    };

    private sealed class ArrayRow(params NativeVariant[] values) : IExpressionRow
    {
        public IRecordCursor? Source(int source) => null;
        public NativeVariant Slot(int slot) => values[slot];
    }

    private sealed class TestSchema(TableDefinition table) : ExpressionSchema(table)
    {
        private readonly IReadOnlyList<ColumnDescriptor> _columns = table.Columns;

        public override SlotBinding? Substitute(SyntaxNode node)
        {
            if (node.Kind == SyntaxKind.Name && node.Text is { } name)
            {
                for (int i = 0; i < _columns.Count; i++)
                {
                    if (string.Equals(_columns[i].Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        return new SlotBinding(i, VarType.I4, StaticType.Value, OperandOrigin.Field);
                    }
                }
            }
            return null;
        }
    }

    [Theory]
    [InlineData("[Select]")]
    [InlineData("[Exists]")]
    [InlineData("[ALike]")]
    [InlineData("`Select`")]
    [InlineData("[Select] = 1")]
    [InlineData("([Select])")]
    [InlineData("1 IN ([Select])")]
    [InlineData("[Exists] > 0")]
    [InlineData("1 = [ALike]")]
    [InlineData("[Select] = [Exists]")]
    public void Bracketed_or_backticked_keyword_identifiers_parse_and_bind_as_names(string expr)
    {
        // BUG-SMP-102: bracketed/backticked [Select], [Exists], [ALike] must not be classified as subquery/ALIKE keywords.
        using ExpressionSyntax syn = ExpressionSyntax.Parse(expr);
        Assert.NotNull(syn.Root);
        var schema = new TestSchema(TableWithBracketedKeywordColumns());
        using BoundExpression? bound = BoundExpression.Bind(syn.Root!, schema, Ctx, out ExpressionFailure? failure);
        Assert.Null(failure);
        Assert.NotNull(bound);

        var row = new ArrayRow(
            new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 },
            new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 2 },
            new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 });
        Assert.True(bound!.Evaluate(row), bound.LastFailure?.ToString());
    }

    [Theory]
    [InlineData("Select", "NotModelled.Subquery")]
    [InlineData("Exists", "NotModelled.Subquery")]
    [InlineData("Exists (1)", "NotModelled.Subquery")]
    // r-expr-1/pat-01-wildcard-modes (#11, #39): ALIKE is now modelled; unrecorded NOT ALIKE stays refused.
    [InlineData("1 Not ALike 'a'", "NotModelled.NotAlike")]
    public void Unbracketed_subquery_and_alike_keywords_remain_refused(string expr, string expectedNotModelled)
    {
        using ExpressionSyntax syn = ExpressionSyntax.Parse(expr);
        Assert.NotNull(syn.Failure);
        Assert.Equal(expectedNotModelled, syn.Failure!.NotModelled);
    }

    [Fact]
    public void ValueIsGuid_tracks_runtime_guid_tag_through_conditionals_and_rejects_quoted_guid_text()
    {
        // BUG-REV-089: runtime ValueIsGuid tracks true {guid {...}} literals through IIf/Switch/Choose/CVar
        // without corrupting wrapped expressions or falsely admitting quoted '{guid {...}}' strings.
        var schema = new ExpressionSchema(TableWithBracketedKeywordColumns());
        var row = new ArrayRow();

        static (bool Ok, bool IsGuid, VarType Vt, string? Str) EvalExpr(string expr, ExpressionSchema s, IExpressionRow r)
        {
            using ExpressionSyntax syn = ExpressionSyntax.Parse(expr);
            using BoundExpression? b = BoundExpression.Bind(syn.Root!, s, Ctx, out ExpressionFailure? f);
            Assert.Null(f);
            bool ok = b!.Evaluate(r);
            string? str = ok && b.Value.Vt == (ushort)VarType.Bstr ? Bstrs.Chars(b.Value.Pointer).ToString() : null;
            return (ok, b.ValueIsGuid, (VarType)b.Value.Vt, str);
        }

        var direct = EvalExpr("{guid {11111111-2222-3333-4444-555555555555}}", schema, row);
        Assert.True(direct.Ok);
        Assert.True(direct.IsGuid);

        var iifTrue = EvalExpr("IIf(True, {guid {11111111-2222-3333-4444-555555555555}}, Null)", schema, row);
        Assert.True(iifTrue.Ok);
        Assert.True(iifTrue.IsGuid);

        var iifMixedBranch = EvalExpr("IIf(False, {guid {11111111-2222-3333-4444-555555555555}}, '{guid {11111111-2222-3333-4444-555555555555}}')", schema, row);
        Assert.True(iifMixedBranch.Ok);
        Assert.False(iifMixedBranch.IsGuid);

        var sw = EvalExpr("Switch(False, 1, True, {guid {11111111-2222-3333-4444-555555555555}})", schema, row);
        Assert.True(sw.Ok);
        Assert.True(sw.IsGuid);

        var ch = EvalExpr("Choose(2, '{guid {11111111-2222-3333-4444-555555555555}}', {guid {11111111-2222-3333-4444-555555555555}})", schema, row);
        Assert.True(ch.Ok);
        Assert.True(ch.IsGuid);

        var chText = EvalExpr("Choose(1, '{guid {11111111-2222-3333-4444-555555555555}}', {guid {11111111-2222-3333-4444-555555555555}})", schema, row);
        Assert.True(chText.Ok);
        Assert.False(chText.IsGuid);

        var cvar = EvalExpr("CVar({guid {11111111-2222-3333-4444-555555555555}})", schema, row);
        Assert.True(cvar.Ok);
        Assert.True(cvar.IsGuid);

        var quoted = EvalExpr("'{guid {11111111-2222-3333-4444-555555555555}}'", schema, row);
        Assert.True(quoted.Ok);
        Assert.False(quoted.IsGuid);
    }

    private sealed class Dt2Schema(TableDefinition table) : ExpressionSchema(table)
    {
        public override SlotBinding? Substitute(SyntaxNode node)
        {
            if (node.Kind == SyntaxKind.Name && node.Text is { } name)
            {
                if (name.Equals("D", StringComparison.OrdinalIgnoreCase))
                {
                    return new SlotBinding(0, VarType.Array | VarType.UI1, StaticType.Value, OperandOrigin.Field, IsExtendedDateTime: true);
                }
                if (name.Equals("D2", StringComparison.OrdinalIgnoreCase))
                {
                    return new SlotBinding(1, VarType.Array | VarType.UI1, StaticType.Value, OperandOrigin.Field, IsExtendedDateTime: true);
                }
            }
            return null;
        }
    }

    [Fact]
    public void ExtendedDateTime_supports_In_and_Weekday_and_fails_3464_on_D_IN_D2()
    {
        // evidence/r-q76-lab-ready-gate/union-null-param-and-insert-note-coercion (b14a7ad016.a1 calls 66-77):
        // Weekday(D) and D IN (literal_dt2, #date#) evaluate chronologically; D IN (D2) fails 3464 TypeMismatch.
        var schema = new Dt2Schema(TableWithBracketedKeywordColumns());
        static NativeVariant Dt2Array(int year, int month, int day, int hour, int minute, int second, int frac7)
        {
            long ticks = new DateTime(year, month, day).Ticks;
            long days = ticks / ExtendedDateTimeValue.TicksPerDay;
            long timeTicks = ((hour * 3600L + minute * 60L + second) * ExtendedDateTimeValue.TicksPerSecond) + frac7;
            var val = new ExtendedDateTimeValue(days, timeTicks);
            nint psa = SafeArrays.Create(VarType.UI1, (0, ExtendedDateTimeCodec.PayloadBytes));
            byte* dst = (byte*)SafeArrays.ElementPointer(psa, 0);
            var span = new Span<byte>(dst, ExtendedDateTimeCodec.PayloadBytes);
            ExtendedDateTimeCodec.Encode(val, ExtendedDateTimeWriteMode.DaoTable, span);
            return new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = psa };
        }

        NativeVariant dArr = Dt2Array(2026, 3, 5, 13, 45, 1, 1_234_567); // 2026-03-05 is Thursday (Weekday=5)
        NativeVariant d2Arr = Dt2Array(2026, 3, 5, 13, 45, 1, 1_234_567);
        using var ownedD = OwnedVariant.TakeArray(dArr.Pointer, VarType.UI1);
        using var ownedD2 = OwnedVariant.TakeArray(d2Arr.Pointer, VarType.UI1);
        var row = new ArrayRow(*ownedD.Pointer, *ownedD2.Pointer);

        using (ExpressionSyntax synWd = ExpressionSyntax.Parse("Weekday(D)"))
        using (BoundExpression? bWd = BoundExpression.Bind(synWd.Root!, schema, Ctx, out ExpressionFailure? fWd))
        {
            Assert.Null(fWd);
            Assert.True(bWd!.Evaluate(row), bWd.LastFailure?.ToString());
            Assert.Equal((ushort)VarType.I2, bWd.Value.Vt);
            Assert.Equal(5, (short)bWd.Value.Int64);
        }

        using (ExpressionSyntax synInHit = ExpressionSyntax.Parse("D IN ('2026-03-05 13:45:01.1234567', #2024-01-01#)"))
        using (BoundExpression? bInHit = BoundExpression.Bind(synInHit.Root!, schema, Ctx, out ExpressionFailure? fInHit))
        {
            Assert.Null(fInHit);
            Assert.True(bInHit!.Evaluate(row), bInHit.LastFailure?.ToString());
            Assert.Equal(-1, (short)bInHit.Value.Int64);
        }

        using (ExpressionSyntax synInMiss = ExpressionSyntax.Parse("D IN (#2024-01-01#, #1899-12-30#)"))
        using (BoundExpression? bInMiss = BoundExpression.Bind(synInMiss.Root!, schema, Ctx, out ExpressionFailure? fInMiss))
        {
            Assert.Null(fInMiss);
            Assert.True(bInMiss!.Evaluate(row), bInMiss.LastFailure?.ToString());
            Assert.Equal(0, (short)bInMiss.Value.Int64);
        }

        using (ExpressionSyntax synInTwo = ExpressionSyntax.Parse("D IN (D2)"))
        using (BoundExpression? bInTwo = BoundExpression.Bind(synInTwo.Root!, schema, Ctx, out ExpressionFailure? fInTwo))
        {
            Assert.Null(fInTwo);
            Assert.False(bInTwo!.Evaluate(row));
            Assert.Equal(3464, bInTwo.LastFailure?.Number);
        }
    }
}
