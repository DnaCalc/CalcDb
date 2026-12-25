using System.Runtime.InteropServices;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Values.Windows;

namespace CalcDb.Expressions.Tests;

/// <summary>
/// Wave 190 Track 1 (<c>W-05/W-06/R-EXPR-1</c>): verifies <c>Long</c> column vs undeclared parameter comparisons
/// (<c>=</c>, <c>&lt;&gt;</c>, <c>&lt;</c>, <c>&lt;=</c>, <c>&gt;</c>, <c>&gt;=</c> in both operand orders)
/// grounded in <c>evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb</c> (<c>3ecc609562.a1</c>
/// calls 222, 246) and <c>evidence/r-sql-1/b-parameters</c> (<c>f46d9b1572.a1</c> calls 44, 47).
/// </summary>
public sealed class Wave190LongUndeclaredParamCompareTests
{
    private static readonly ExpressionContext QueryContext = new(
        1033,
        TextCompareMode.Database,
        DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0)),
        ExpressionUse.Query,
        OperatingSystem.IsWindows() ? WindowsTextCollation.For(1033) : PortableTextCollation.For(1033));

    private static readonly ColumnDescriptor AmtCol = new()
    {
        Name = "Amt",
        Ordinal = 0,
        TypeCode = NativeTypes.Long,
        PhysicalNumber = 0,
        VariableIndex = 0,
        ColumnId = 0,
        TypeInfo = 0,
        Flags = 0x01,
        ExtendedFlags = 0,
        FixedOffset = 0,
        Length = 4,
        IsFixed = true,
    };

    private sealed class WhereLongParamSchema : ExpressionSchema
    {
        public override bool IsWhereContext => true;

        public override ColumnBinding? Resolve(string name, out ExpressionFailure? failure)
        {
            failure = null;
            if (string.Equals(name, "Amt", StringComparison.OrdinalIgnoreCase))
            {
                return new ColumnBinding(0, AmtCol);
            }
            return null;
        }

        public override SlotBinding? Substitute(SyntaxNode node)
        {
            if (node.Kind == SyntaxKind.Name
                && (string.Equals(node.Text, "p", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(node.Text, "[p]", StringComparison.OrdinalIgnoreCase)))
            {
                return new SlotBinding(10, VarType.Bstr, StaticType.Value, OperandOrigin.Parameter, IsDeclaredParameter: false);
            }
            return null;
        }
    }

    private sealed class SingleLongCursor(int? amt) : IRecordCursor
    {
        public TableDefinition Table => null!;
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
        public FieldResult Read(ColumnDescriptor c) =>
            amt is null
                ? FieldResult.Of(NativeValue.Null)
                : FieldResult.Of(new NativeValue(NativeKind.Long) { Integer = amt.Value });
        public TextFieldRead ReadText(ColumnDescriptor c) => new(Read(c));
        public void Dispose() { }
    }

    private sealed class RowWithParam(int? amt, NativeVariant paramValue) : IExpressionRow, IDisposable
    {
        private readonly SingleLongCursor _cursor = new(amt);
        public IRecordCursor? Source(int source) => source == 0 ? _cursor : null;
        public NativeVariant Slot(int slot) => slot == 10 ? paramValue : default;
        public void Dispose() => _cursor.Dispose();
    }

    [Theory]
    [InlineData("Amt >= [p]", 20, "15", -1)]
    [InlineData("Amt >= [p]", 15, "15", -1)]
    [InlineData("Amt >= [p]", 10, "15", 0)]
    [InlineData("Amt > [p]", 15, "15", 0)]
    [InlineData("Amt > [p]", 16, "15", -1)]
    [InlineData("Amt <= [p]", 10, "15", -1)]
    [InlineData("Amt <= [p]", 20, "15", 0)]
    [InlineData("Amt < [p]", 15, "15", 0)]
    [InlineData("Amt < [p]", 14, "15", -1)]
    [InlineData("Amt = [p]", 15, "15", -1)]
    [InlineData("Amt = [p]", 16, "15", 0)]
    [InlineData("Amt <> [p]", 15, "15", 0)]
    [InlineData("Amt <> [p]", 16, "15", -1)]
    [InlineData("[p] <= Amt", 20, "15", -1)]
    [InlineData("[p] <= Amt", 10, "15", 0)]
    [InlineData("[p] > Amt", 10, "15", -1)]
    [InlineData("[p] > Amt", 20, "15", 0)]
    public void Long_column_vs_undeclared_text_parameter_evaluates_numerically(string expr, int amt, string paramText, int expectedBool)
    {
        var schema = new WhereLongParamSchema();
        using BoundExpression? bound = BoundExpression.Compile(expr, schema, QueryContext, out ExpressionFailure? compileFail);
        Assert.Null(compileFail);
        Assert.NotNull(bound);

        nint bstr = Bstrs.FromBytes(MemoryMarshal.AsBytes(paramText.AsSpan()));
        try
        {
            using var row = new RowWithParam(amt, new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstr });
            Assert.True(bound!.Evaluate(row), bound.LastFailure?.ToString());
            Assert.Equal((ushort)VarType.I2, bound.Value.Vt);
            Assert.Equal(expectedBool, (short)bound.Value.Int64);
        }
        finally
        {
            Bstrs.Free(bstr);
        }
    }

    [Fact]
    public void Long_column_vs_undeclared_parameter_handles_int32_and_null_and_refuses_non_numeric()
    {
        var schema = new WhereLongParamSchema();
        using BoundExpression? bound = BoundExpression.Compile("Amt >= [p]", schema, QueryContext, out ExpressionFailure? compileFail);
        Assert.Null(compileFail);
        Assert.NotNull(bound);

        // VT_I4 15 (ADO path)
        using (var rowInt = new RowWithParam(20, new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 15 }))
        {
            Assert.True(bound!.Evaluate(rowInt), bound.LastFailure?.ToString());
            Assert.Equal((ushort)VarType.I2, bound.Value.Vt);
            Assert.Equal(-1, (short)bound.Value.Int64);
        }

        // VT_NULL propagates Null
        using (var rowNull = new RowWithParam(20, new NativeVariant { Vt = (ushort)VarType.Null }))
        {
            Assert.True(bound.Evaluate(rowNull), bound.LastFailure?.ToString());
            Assert.Equal((ushort)VarType.Null, bound.Value.Vt);
        }

        // Unrecorded non-numeric undeclared parameter text stays refused as NotModelled.ParameterComparison.
        nint bad = Bstrs.FromBytes(MemoryMarshal.AsBytes("not-a-number".AsSpan()));
        try
        {
            using var rowBad = new RowWithParam(20, new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bad });
            Assert.False(bound.Evaluate(rowBad));
            Assert.NotNull(bound.LastFailure);
            Assert.Equal("NotModelled.ParameterComparison", bound.LastFailure!.NotModelled);
        }
        finally
        {
            Bstrs.Free(bad);
        }
    }
}
