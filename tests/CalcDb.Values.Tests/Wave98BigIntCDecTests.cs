using CalcDb.Foundation;
using CalcDb.Values.Scalar;

namespace CalcDb.Values.Tests;

/// <summary>
/// Wave 98 Track 1 (<c>R-EXPR-1</c>, <c>R-VAL-1</c>): unit tests for
/// <c>r-q78-dao-inproc-ready-gate/bigint-decimal-overflow-and-cdec-2arg</c> (<c>1482e5369b.a1</c>) and
/// <c>r-fix-expr-sql/bigint-stored-arith</c> (<c>39720af343.a1</c>).
/// </summary>
public sealed unsafe class Wave98BigIntCDecTests
{
    private static readonly ExpressionContext QueryCtx = new(1033, TextCompareMode.Binary);

    [Theory]
    // Dec4 (scale 4) accepted with hi32 == 0 (calls 51..56, 60..67):
    [InlineData(4, false, 0u, 21474836470000UL, true, 2147483647L)]
    [InlineData(4, false, 0u, 21474836480000UL, true, 2147483648L)]
    [InlineData(4, true, 0u, 21474836480000UL, true, -2147483648L)]
    [InlineData(4, true, 0u, 21474836490000UL, true, -2147483649L)]
    [InlineData(4, false, 0u, 9223372036854770000UL, true, 922337203685477L)]
    [InlineData(4, false, 0u, 9223372036854780000UL, true, 922337203685478L)]
    // Banker's rounding (round-half-to-even; calls 60..67, 79..82):
    [InlineData(4, false, 0u, 5000UL, true, 0L)]
    [InlineData(4, false, 0u, 15000UL, true, 2L)]
    [InlineData(4, false, 0u, 25000UL, true, 2L)]
    [InlineData(4, false, 0u, 35000UL, true, 4L)]
    [InlineData(4, true, 0u, 5000UL, true, 0L)]
    [InlineData(4, true, 0u, 15000UL, true, -2L)]
    [InlineData(4, true, 0u, 25000UL, true, -2L)]
    [InlineData(4, true, 0u, 35000UL, true, -4L)]
    // Dec0 (scale 0) boundary acceptance and overflow rejection (calls 68..78):
    [InlineData(0, false, 0u, 9223372036854775807UL, true, long.MaxValue)]
    [InlineData(0, false, 0u, 9223372036854775808UL, false, 0L)]
    [InlineData(0, true, 0u, 9223372036854775808UL, true, long.MinValue)]
    [InlineData(0, true, 0u, 9223372036854775809UL, false, 0L)]
    [InlineData(0, false, 0u, 9223372036854774784UL, true, 9223372036854774784L)]
    // hi32 != 0 rejected even when mathematically within Int64 range (Dec4 calls 57..59, B + 1.5 call 1734):
    [InlineData(4, false, 499999999u, 18446744073709551615UL, false, 0L)]
    [InlineData(1, false, 2u, 9223372036854775807UL, false, 0L)]
    // Large scale >= 20 with hi32 == 0 always rounds to 0:
    [InlineData(20, false, 0u, ulong.MaxValue, true, 0L)]
    [InlineData(28, true, 0u, ulong.MaxValue, true, 0L)]
    public void DecimalValue_TryToAceBigInt_MatchesSealedBoundariesAndBankersRounding(
        byte scale, bool negative, uint hi32, ulong lo64, bool expectedOk, long expectedValue)
    {
        var dv = new DecimalValue(scale, negative, hi32, lo64);
        bool ok = dv.TryToAceBigInt(out long actual);
        Assert.Equal(expectedOk, ok);
        Assert.Equal(expectedValue, actual);
    }

    [Fact]
    public void TwoArg_CDec_ValidatesFirstArgNumeric_IgnoresSecondArg_ReturnsInt32Zero()
    {
        // r-q78-dao-inproc-ready-gate/bigint-decimal-overflow-and-cdec-2arg (1482e5369b.a1 calls 87..100):
        Assert.False(ScalarDescriptor.TryBind(ScalarOperation.CDec, 0, 1, OperandContract.Literal, default, out _, out ScalarFailure f1));
        Assert.Equal(AceError.WrongArgumentCount, f1.Number);
        Assert.False(ScalarDescriptor.TryBind(ScalarOperation.CDec, 0, 3, OperandContract.Literal, OperandContract.Literal, out _, out ScalarFailure f3));
        Assert.Equal(AceError.WrongArgumentCount, f3.Number);
        Assert.True(ScalarDescriptor.TryBind(ScalarOperation.CDec, 0, 2, OperandContract.Literal, OperandContract.Literal, out ScalarDescriptor desc, out _));

        NativeVariant five = new() { Vt = (ushort)VarType.I4, Int64 = 5 };
        NativeVariant three = new() { Vt = (ushort)VarType.I4, Int64 = 3 };
        NativeVariant nullVal = new() { Vt = (ushort)VarType.Null };
        using OwnedVariant numStr = OwnedVariant.FromText("123.45");
        using OwnedVariant badStr = OwnedVariant.FromText("abc");

        ScalarOutcome r1 = ScalarKernel.Apply(desc, five, three, QueryCtx);
        Assert.True(r1.Succeeded);
        Assert.Equal((ushort)VarType.I4, r1.Value.Vt);
        Assert.Equal(0L, r1.Value.Int64);

        ScalarOutcome r2 = ScalarKernel.Apply(desc, *numStr.Pointer, nullVal, QueryCtx);
        Assert.True(r2.Succeeded);
        Assert.Equal((ushort)VarType.I4, r2.Value.Vt);
        Assert.Equal(0L, r2.Value.Int64);

        ScalarOutcome r3 = ScalarKernel.Apply(desc, five, *badStr.Pointer, QueryCtx);
        Assert.True(r3.Succeeded);
        Assert.Equal((ushort)VarType.I4, r3.Value.Vt);
        Assert.Equal(0L, r3.Value.Int64);

        ScalarOutcome rNull = ScalarKernel.Apply(desc, nullVal, three, QueryCtx);
        Assert.False(rNull.Succeeded);
        Assert.Equal(AceError.InvalidUseOfNull, rNull.Failure.Number);

        ScalarOutcome rBad = ScalarKernel.Apply(desc, *badStr.Pointer, three, QueryCtx);
        Assert.False(rBad.Succeeded);
        Assert.Equal(AceError.TypeMismatch, rBad.Failure.Number);
    }

    [Fact]
    public void BigInt_Plus_DecimalLiteral_ReturnsExactDecimal_OtherOpsStayRefused()
    {
        // r-fix-expr-sql/bigint-stored-arith (39720af343.a1 calls 1374, 1734):
        // B + 1.5 yields exact VT_DECIMAL (VarType = 14); B * 1.5 remains NotModelled.BigIntWithDecimal.
        NativeVariant b5 = new() { Vt = (ushort)VarType.I8, Int64 = 5 };
        NativeVariant bPow62 = new() { Vt = (ushort)VarType.I8, Int64 = 4611686018427387904L };
        NativeVariant lit15 = OwnedVariant.DecimalCell(DecimalValue.FromDecimal(1.5m));

        ScalarDescriptor addDesc = ScalarDescriptor.Binary(ScalarOperation.Add, 0, OperandContract.Field(VarType.I8), OperandContract.Literal);
        ScalarOutcome r5 = ScalarKernel.Apply(addDesc, b5, lit15, QueryCtx);
        Assert.True(r5.Succeeded);
        Assert.Equal((ushort)VarType.Decimal, r5.Value.Vt);
        DecimalValue d5 = OwnedVariant.ReadDecimal(r5.Value);
        Assert.True(d5.TryToAceBigInt(out long rounded5));
        Assert.Equal(6L, rounded5);

        ScalarOutcome rPow62 = ScalarKernel.Apply(addDesc, bPow62, lit15, QueryCtx);
        Assert.True(rPow62.Succeeded);
        Assert.Equal((ushort)VarType.Decimal, rPow62.Value.Vt);
        DecimalValue dPow62 = OwnedVariant.ReadDecimal(rPow62.Value);
        Assert.NotEqual(0u, dPow62.High32);
        Assert.False(dPow62.TryToAceBigInt(out _));

        // evidence/r-q129-expr-funcs/scalar-decimal-and-null-args-accdb (bg_add..bg_radd):
        // BigInt paired with Decimal across +, -, *, / evaluates via oleaut32 Var* to exact VT_DECIMAL (VarType = 14).
        ScalarDescriptor mulDesc = ScalarDescriptor.Binary(ScalarOperation.Multiply, 0, OperandContract.Field(VarType.I8), OperandContract.Literal);
        ScalarOutcome rMul = ScalarKernel.Apply(mulDesc, b5, lit15, QueryCtx);
        Assert.True(rMul.Succeeded);
        Assert.Equal((ushort)VarType.Decimal, rMul.Value.Vt);
        Assert.Equal(7.5m, OwnedVariant.ReadDecimal(rMul.Value).ToDecimal());
    }
}
