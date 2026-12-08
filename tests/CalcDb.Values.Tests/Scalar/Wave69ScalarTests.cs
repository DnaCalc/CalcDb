using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Values.Scalar;

namespace CalcDb.Values.Tests.Scalar;

public sealed unsafe class Wave69ScalarTests
{
    private static readonly ExpressionContext GeneralCtx =
        new(7177, TextCompareMode.Database, new DatabaseCollation(SortDescriptors.General, "1033/1"));

    [Fact]
    public void Sign_guards_ieee754_nan_as_not_modelled_instead_of_throwing_arithmetic_exception()
    {
        // BUG-REV-091: double.NaN / float.NaN passed to Sgn must return NotModelledCase.FloatingPointNaN rather than crashing.
        var nanDouble = new NativeVariant { Vt = (ushort)VarType.R8, Double = double.NaN };
        ScalarOutcome r8 = ScalarKernel.Apply(
            ScalarDescriptor.Unary(ScalarOperation.Sgn, 1, OperandContract.Expression),
            nanDouble,
            GeneralCtx);
        Assert.False(r8.Succeeded);
        Assert.Equal(ScalarFailureKind.NotModelled, r8.Failure.Kind);
        Assert.Equal(NotModelledCase.FloatingPointNaN, r8.Failure.Case);

        var nanSingle = new NativeVariant { Vt = (ushort)VarType.R4, Int64 = BitConverter.SingleToInt32Bits(float.NaN) };
        ScalarOutcome r4 = ScalarKernel.Apply(
            ScalarDescriptor.Unary(ScalarOperation.Sgn, 1, OperandContract.Expression),
            nanSingle,
            GeneralCtx);
        Assert.False(r4.Succeeded);
        Assert.Equal(ScalarFailureKind.NotModelled, r4.Failure.Kind);
        Assert.Equal(NotModelledCase.FloatingPointNaN, r4.Failure.Case);

        // Ordinary finite values keep ACE Sign semantics (-1, 0, 1).
        var negZero = new NativeVariant { Vt = (ushort)VarType.R8, Double = -0.0 };
        ScalarOutcome okZero = ScalarKernel.Apply(
            ScalarDescriptor.Unary(ScalarOperation.Sgn, 1, OperandContract.Expression),
            negZero,
            GeneralCtx);
        Assert.True(okZero.Succeeded);
        Assert.Equal(0, (short)okZero.Value.Int64);
    }
}
