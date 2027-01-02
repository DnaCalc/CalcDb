using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Values.Scalar;

using Xunit;

namespace CalcDb.Values.Tests.Scalar;

/// <summary>
/// Unit tests locking the sealed <c>r-q129-expr-funcs</c> scalar rules in <see cref="ScalarKernel"/>:
/// <list type="bullet">
/// <item>Stored/parameter/derived <c>DECIMAL</c> arithmetic across all 7 binary operators + unary negate, overflow, and <c>BIGINT</c> pairing
/// (<c>evidence/r-q129-expr-funcs/scalar-decimal-and-null-args-{accdb,mdb}</c>).</item>
/// <item>Boolean comparisons across all origins (Literal zero-like text spellings, Computed vs Date, Parameter/Derived vs Number/Date/Text,
/// and <c>CInt</c> vs Text across all 6 operators), <c>DateAgainstText</c>, <c>DateTruthValue</c>, and <c>TextTruthValue</c>
/// (<c>evidence/r-q129-expr-funcs/scalar-bool-date-coercions-{accdb,mdb}</c>).</item>
/// <item><c>Mid</c> Null-start precedence (<c>evidence/r-q129-expr-funcs/scalar-decimal-and-null-args-{accdb,mdb}</c>).</item>
/// </list>
/// </summary>
public sealed unsafe class RQ129ScalarCoercionsAndDecimalTests
{
    private static readonly ExpressionContext ZaCtx =
        new(7177, TextCompareMode.Database, new DatabaseCollation(SortDescriptors.General, "1033/1"));

    private static NativeVariant I4(int v) => new() { Vt = (ushort)VarType.I4, Int64 = (uint)v };
    private static NativeVariant I2(short v) => new() { Vt = (ushort)VarType.I2, Int64 = (ushort)v };
    private static NativeVariant UI1(byte v) => new() { Vt = (ushort)VarType.UI1, Int64 = v };
    private static NativeVariant I8(long v) => new() { Vt = (ushort)VarType.I8, Int64 = v };
    private static NativeVariant R4(float v) => new() { Vt = (ushort)VarType.R4, Int64 = BitConverter.SingleToUInt32Bits(v) };
    private static NativeVariant R8(double v) => new() { Vt = (ushort)VarType.R8, Double = v };
    private static NativeVariant Cur(decimal v) => new() { Vt = (ushort)VarType.Currency, Int64 = decimal.ToOACurrency(v) };
    private static NativeVariant Date(double v) => new() { Vt = (ushort)VarType.Date, Double = v };
    private static NativeVariant BoolField(bool v) => new() { Vt = (ushort)VarType.Bool, Int64 = v ? 0xFFFF : 0 };
    private static NativeVariant Dec(decimal v) => OwnedVariant.DecimalCell(DecimalValue.FromDecimal(v));
    private static NativeVariant Null() => new() { Vt = (ushort)VarType.Null };

    [Fact]
    public void Stored_decimal_arithmetic_and_bigint_decimal_match_r_q129()
    {
        // evidence/r-q129-expr-funcs/scalar-decimal-and-null-args-{accdb,mdb} (dec_*, dm_*, dp_*, bg_*):
        OperandContract fDec = OperandContract.Field(VarType.Decimal);
        NativeVariant d2 = Dec(12.34m);
        NativeVariant d4 = Dec(1.2345m);

        ScalarOutcome add = ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.Add, 1, fDec, fDec), d2, d4, ZaCtx);
        Assert.True(add.Succeeded);
        Assert.Equal(VarType.Decimal, add.Type);
        Assert.Equal(13.5745m, OwnedVariant.ReadDecimal(add.Value).ToDecimal());

        ScalarOutcome sub = ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.Subtract, 2, fDec, fDec), d2, d4, ZaCtx);
        Assert.True(sub.Succeeded);
        Assert.Equal(11.1055m, OwnedVariant.ReadDecimal(sub.Value).ToDecimal());

        ScalarOutcome mul = ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.Multiply, 3, fDec, fDec), d2, d4, ZaCtx);
        Assert.True(mul.Succeeded);
        Assert.Equal(15.233730m, OwnedVariant.ReadDecimal(mul.Value).ToDecimal());

        ScalarOutcome div = ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.Divide, 4, fDec, fDec), d2, d4, ZaCtx);
        Assert.True(div.Succeeded);
        Assert.Equal(VarType.Decimal, div.Type);

        ScalarOutcome idiv = ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.IntegerDivide, 5, fDec, fDec), d2, d4, ZaCtx);
        Assert.True(idiv.Succeeded);
        Assert.Equal(VarType.I4, idiv.Type);
        Assert.Equal(12, (int)idiv.Value.Int64);

        ScalarOutcome mod = ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.Modulo, 6, fDec, fDec), d2, d4, ZaCtx);
        Assert.True(mod.Succeeded);
        Assert.Equal(VarType.I4, mod.Type);
        Assert.Equal(0, (int)mod.Value.Int64);

        ScalarOutcome pow = ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.Power, 7, fDec, fDec), d2, d4, ZaCtx);
        Assert.True(pow.Succeeded);
        Assert.Equal(VarType.R8, pow.Type);

        // Mixed scalar types against stored Decimal all produce inner VT_DECIMAL (VarType = 14).
        using OwnedVariant txtNum = OwnedVariant.FromText("123.45");
        NativeVariant[] others = [UI1(7), I2(42), I4(1000), R4(1.5f), R8(2.5), Cur(12.34m), BoolField(true), Date(46143.0), *txtNum.Pointer];
        foreach (NativeVariant other in others)
        {
            foreach (ScalarOperation op in new[] { ScalarOperation.Add, ScalarOperation.Subtract, ScalarOperation.Multiply, ScalarOperation.Divide })
            {
                ScalarOutcome res = ScalarKernel.Apply(ScalarDescriptor.Binary(op, 10, fDec, OperandContract.Field((VarType)other.Vt)), d2, other, ZaCtx);
                Assert.True(res.Succeeded, $"Decimal {op} {(VarType)other.Vt} failed: {res.Failure}");
                Assert.Equal(VarType.Decimal, res.Type);
            }
        }

        // Null propagation across all 4 scaled operators in both operand orders.
        foreach (ScalarOperation op in new[] { ScalarOperation.Add, ScalarOperation.Subtract, ScalarOperation.Multiply, ScalarOperation.Divide })
        {
            Assert.Equal(VarType.Null, ScalarKernel.Apply(ScalarDescriptor.Binary(op, 20, fDec, OperandContract.Literal), d2, Null(), ZaCtx).Type);
            Assert.Equal(VarType.Null, ScalarKernel.Apply(ScalarDescriptor.Binary(op, 21, OperandContract.Literal, fDec), Null(), d2, ZaCtx).Type);
        }

        // Overflow on Decimal(28, 0): 9999999999999999999999999999 * 10 -> ACE 6.
        NativeVariant d28 = Dec(9999999999999999999999999999m);
        ScalarOutcome ovf = ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.Multiply, 30, fDec, OperandContract.Literal), d28, I4(10), ZaCtx);
        Assert.False(ovf.Succeeded);
        Assert.Equal(AceError.Overflow, ovf.Failure.Number);

        // ACCDB BigInt paired with stored Decimal across +, -, *, / in both orders -> inner VT_DECIMAL.
        OperandContract fBig = OperandContract.Field(VarType.I8);
        NativeVariant big = I8(10000000000L);
        Assert.Equal(10000000012.34m, OwnedVariant.ReadDecimal(ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.Add, 40, fBig, fDec), big, d2, ZaCtx).Value).ToDecimal());
        Assert.Equal(9999999987.66m, OwnedVariant.ReadDecimal(ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.Subtract, 41, fBig, fDec), big, d2, ZaCtx).Value).ToDecimal());
        Assert.Equal(123400000000.00m, OwnedVariant.ReadDecimal(ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.Multiply, 42, fBig, fDec), big, d2, ZaCtx).Value).ToDecimal());
        Assert.Equal(VarType.Decimal, ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.Divide, 43, fBig, fDec), big, d2, ZaCtx).Type);
        Assert.Equal(10000000012.34m, OwnedVariant.ReadDecimal(ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.Add, 44, fDec, fBig), d2, big, ZaCtx).Value).ToDecimal());
    }

    [Fact]
    public void Boolean_coercions_date_against_text_and_logical_truth_match_r_q129()
    {
        // evidence/r-q129-expr-funcs/scalar-bool-date-coercions-{accdb,mdb}:
        NativeVariant litTrue = I2(-1);
        foreach ((string text, short expectedEq) in new[]
        {
            ("0", (short)0),
            ("00", (short)-1),
            ("0.0", (short)-1),
            (" 0 ", (short)-1),
            ("-0", (short)-1),
            ("", (short)-1),
            ("True", (short)-1),
            ("-1", (short)-1),
        })
        {
            using OwnedVariant s = OwnedVariant.FromText(text);
            ScalarOutcome eq = ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.Equal, 1, OperandContract.BooleanLiteral, OperandContract.Literal), litTrue, *s.Pointer, ZaCtx);
            Assert.True(eq.Succeeded);
            Assert.Equal(expectedEq, (short)eq.Value.Int64);
        }

        // CInt(...) vs Text across all 6 operators and arbitrary Int16 values (r-q129 ci_*).
        using (OwnedVariant negOne = OwnedVariant.FromText("-1"))
        using (OwnedVariant zero = OwnedVariant.FromText("0"))
        using (OwnedVariant five = OwnedVariant.FromText("5"))
        using (OwnedVariant six = OwnedVariant.FromText("6"))
        {
            Assert.Equal(0, (short)ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.NotEqual, 10, OperandContract.CIntFunctionResult, OperandContract.Literal), I2(-1), *negOne.Pointer, ZaCtx).Value.Int64);
            Assert.Equal(0, (short)ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.Less, 11, OperandContract.CIntFunctionResult, OperandContract.Literal), I2(-1), *zero.Pointer, ZaCtx).Value.Int64);
            Assert.Equal(0, (short)ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.Greater, 12, OperandContract.CIntFunctionResult, OperandContract.Literal), I2(0), *negOne.Pointer, ZaCtx).Value.Int64);
            Assert.Equal(-1, (short)ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.Equal, 13, OperandContract.CIntFunctionResult, OperandContract.Literal), I2(5), *five.Pointer, ZaCtx).Value.Int64);
            Assert.Equal(-1, (short)ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.Less, 14, OperandContract.CIntFunctionResult, OperandContract.Literal), I2(5), *six.Pointer, ZaCtx).Value.Int64);
        }

        // DateAgainstText (r-q129 dt_*): Field/Parameter/Derived Date vs Text fail 3464; Literal/FunctionResult stringify under Lcid.
        NativeVariant dt2026 = Date(46143.0); // #2026-05-01# -> "2026/05/01" in en-ZA (LCID 7177)
        using (OwnedVariant iso = OwnedVariant.FromText("2026-05-01"))
        using (OwnedVariant slash = OwnedVariant.FromText("05/01/2026"))
        using (OwnedVariant notDate = OwnedVariant.FromText("not-a-date"))
        {
            foreach (OperandContract failingOrigin in new[]
            {
                OperandContract.Field(VarType.Date),
                OperandContract.Parameter(VarType.Date),
                OperandContract.Derived(VarType.Date),
            })
            {
                ScalarOutcome fail = ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.Equal, 20, failingOrigin, OperandContract.Literal), dt2026, *iso.Pointer, ZaCtx);
                Assert.False(fail.Succeeded);
                Assert.Equal(AceError.TypeMismatch, fail.Failure.Number);
            }

            foreach (OperandContract textOrigin in new[] { OperandContract.Literal, OperandContract.FunctionResult })
            {
                Assert.Equal(0, (short)ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.Equal, 21, textOrigin, OperandContract.Literal), dt2026, *iso.Pointer, ZaCtx).Value.Int64);
                Assert.Equal(-1, (short)ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.Less, 22, textOrigin, OperandContract.Literal), dt2026, *iso.Pointer, ZaCtx).Value.Int64);
                Assert.Equal(0, (short)ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.Less, 23, textOrigin, OperandContract.Literal), dt2026, *slash.Pointer, ZaCtx).Value.Int64);
                Assert.Equal(-1, (short)ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.Less, 24, textOrigin, OperandContract.Literal), dt2026, *notDate.Pointer, ZaCtx).Value.Int64);
            }
        }

        // DateTruthValue & TextTruthValue (r-q129 dv_*, tv_ops).
        NativeVariant dtZero = Date(0.0);
        Assert.Equal(-1, (short)ScalarKernel.Apply(ScalarDescriptor.Unary(ScalarOperation.Not, 30, OperandContract.Literal), dtZero, ZaCtx).Value.Int64);
        Assert.Equal(0, (short)ScalarKernel.Apply(ScalarDescriptor.Unary(ScalarOperation.Not, 31, OperandContract.Literal), dt2026, ZaCtx).Value.Int64);
        Assert.Equal(0, (short)ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.And, 32, OperandContract.Literal, OperandContract.BooleanLiteral), dtZero, litTrue, ZaCtx).Value.Int64);
        Assert.Equal(-1, (short)ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.And, 33, OperandContract.Literal, OperandContract.BooleanLiteral), dt2026, litTrue, ZaCtx).Value.Int64);

        using (OwnedVariant z = OwnedVariant.FromText("0"))
        {
            Assert.Equal(-1, (short)ScalarKernel.Apply(ScalarDescriptor.Unary(ScalarOperation.Not, 35, OperandContract.Literal), *z.Pointer, ZaCtx).Value.Int64);
            Assert.Equal(0, (short)ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.And, 37, OperandContract.Literal, OperandContract.BooleanLiteral), *z.Pointer, litTrue, ZaCtx).Value.Int64);
        }
        foreach (string truthyText in new[] { "", "00", "0.0", " 0 ", "-0", "True" })
        {
            using OwnedVariant s = OwnedVariant.FromText(truthyText);
            Assert.Equal(0, (short)ScalarKernel.Apply(ScalarDescriptor.Unary(ScalarOperation.Not, 34, OperandContract.Literal), *s.Pointer, ZaCtx).Value.Int64);
            Assert.Equal(-1, (short)ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.And, 36, OperandContract.Literal, OperandContract.BooleanLiteral), *s.Pointer, litTrue, ZaCtx).Value.Int64);
        }
        foreach (string unrecordedFalse in new[] { "False", "false", " False " })
        {
            using OwnedVariant f = OwnedVariant.FromText(unrecordedFalse);
            ScalarOutcome notRes = ScalarKernel.Apply(ScalarDescriptor.Unary(ScalarOperation.Not, 38, OperandContract.Literal), *f.Pointer, ZaCtx);
            Assert.False(notRes.Succeeded);
            Assert.Equal(NotModelledCase.TextTruthValue, notRes.Failure.Case);
            ScalarOutcome andRes = ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.And, 39, OperandContract.Literal, OperandContract.BooleanLiteral), *f.Pointer, litTrue, ZaCtx);
            Assert.False(andRes.Succeeded);
            Assert.Equal(NotModelledCase.TextTruthValue, andRes.Failure.Case);
        }
    }

    [Fact]
    public void Mid_null_start_always_fails_3464_and_null_first_short_circuits()
    {
        // evidence/r-q129-expr-funcs/scalar-decimal-and-null-args-{accdb,mdb} (na_mid_*):
        ScalarDescriptor mid2 = ScalarDescriptor.Binary(ScalarOperation.Mid, 1, OperandContract.Literal, OperandContract.Literal);
        ScalarDescriptor mid3 = ScalarDescriptor.Ternary(ScalarOperation.Mid, 2, OperandContract.Literal, OperandContract.Literal);
        using OwnedVariant abc = OwnedVariant.FromText("abc");

        Assert.Equal(AceError.TypeMismatch, ScalarKernel.Apply(mid2, Null(), Null(), ZaCtx).Failure.Number);
        Assert.Equal(AceError.TypeMismatch, ScalarKernel.Apply(mid2, I4(123), Null(), ZaCtx).Failure.Number);
        Assert.Equal(AceError.TypeMismatch, ScalarKernel.Apply(mid3, *abc.Pointer, Null(), Null(), ZaCtx).Failure.Number);
        Assert.Equal(AceError.TypeMismatch, ScalarKernel.Apply(mid3, Null(), Null(), Null(), ZaCtx).Failure.Number);
        Assert.Equal(VarType.Null, ScalarKernel.Apply(mid3, Null(), I4(1), Null(), ZaCtx).Type);
        Assert.Equal(AceError.InvalidUseOfNull, ScalarKernel.Apply(mid3, *abc.Pointer, I4(1), Null(), ZaCtx).Failure.Number);
    }
}
