using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql;

/// <summary>
/// Parameter values (II-11 §2 parameter frame; qualified.md R-SQL-3 SQL-META parameters) and the shared conversion of a
/// value to a VARIANT type through the one scalar kernel (II-10: the conversion functions CLng, CStr, …).
/// </summary>
public static unsafe class SqlParameters
{
    /// <summary>3421, a parameter value its type refuses (r-fix-expr-sql/params-values-rounding-and-length).</summary>
    public const string ConversionError = "Data type conversion error.";

    /// <summary>
    /// The value a parameter holds after <c>Parameter.Value = value</c> (qualified.md SQL-META parameters;
    /// r-sql-13b/params-value-readback, params-values-integers, params-values-other; r-fix-expr-sql/
    /// params-values-rounding-and-length; r-q47-bigint-expr-edges/bi-params-dao-querydef-accdb): Null stays Null; a
    /// number, Yes/No, Empty or numeric text converts to the declared type by the conversion functions, rounding half
    /// to even (Long "5" is 5, 2.5 is 2, True is -1, Empty is 0; Byte 2.5 is 2, True, -2.5, 255.5 and 300 fail), as
    /// VT_UI1 for Byte; text that is no number fails; a failure is 3421 and leaves the old value. Bit is VT_I2 -1 for
    /// a non-zero number. Currency, Single and Double keep a number. BigInt (DAO type 19) converts integral/numeric
    /// values and numeric text into VT_I8 and fails 3421 on overflow or non-numeric text. DateTime takes a number as a
    /// date serial and refuses "abc" and "5" (3421). Text keeps text of any length. Other inputs (Bit from text, Empty
    /// or 0; DateTime from text the conversion accepts; Text from a non-text value; binary and GUID parameters) are not
    /// recorded and named. The result is owned by the caller (<see cref="Release"/>).
    /// </summary>
    public static SqlFailure? Adapt(QueryParameter parameter, in NativeVariant value, ExpressionContext context, out NativeVariant adapted)
    {
        adapted = default;
        VarType vt = (VarType)value.Vt;
        if (vt == VarType.Null)
        {
            adapted = ScalarLiterals.Null;
            return null;
        }
        bool number = vt is VarType.I2 or VarType.I4 or VarType.I8 or VarType.UI1 or VarType.R4 or VarType.R8 or VarType.Currency or VarType.Bool or VarType.Date;
        SqlFailure refused = SqlFailure.Ace(SqlPhase.Bind, 3421, ConversionError);
        SqlFailure open = SqlFailure.Open(SqlPhase.Bind, "NotModelled.ParameterValue", $"a {vt} value for a parameter of DAO type {parameter.DaoType}");
        if (!number && vt is not (VarType.Bstr or VarType.Empty or (VarType.Array | VarType.UI1)))
        {
            return open;
        }
        switch (parameter.DaoType)
        {
            case 1:
                // evidence/r-wire/param-select-money-date-bool-decimal (d8946002a3.a1 #159..#210),
                // evidence/r-wire/create-param (deb6f0bf2e.a1 #448..#474):
                // Bit (Yes/No) parameter stores VT_I2 -1 (non-zero) or VT_I2 0 (zero) for recorded numeric tags
                // (VT_BOOL, VT_UI1, VT_I2, VT_I4, finite VT_R8), VT_EMPTY -> 0 (r-sql-13b/params-value-readback #138),
                // finite VT_DATE -> -1/0 (r-sql-13b/params-values-other #110), and non-empty boolean/numeric strings;
                // unrecorded tags (VT_CURRENCY, VT_I8, VT_R4, non-finite VT_R8/VT_DATE, empty VT_BSTR) stay open.
                if (vt == VarType.Empty)
                {
                    adapted = new NativeVariant { Vt = (ushort)VarType.I2, Int64 = 0 };
                    return null;
                }
                if (vt == VarType.Date)
                {
                    if (!double.IsFinite(value.Double))
                    {
                        return open;
                    }
                    adapted = new NativeVariant { Vt = (ushort)VarType.I2, Int64 = value.Double != 0.0 ? 0xFFFF : 0 };
                    return null;
                }
                if (vt is VarType.Bool or VarType.UI1 or VarType.I2 or VarType.I4 or VarType.R8)
                {
                    if (vt == VarType.R8 && !double.IsFinite(value.Double))
                    {
                        return open;
                    }
                    if (!Convert(value, ScalarOperation.CDbl, context, out NativeVariant d))
                    {
                        return refused;
                    }
                    adapted = new NativeVariant { Vt = (ushort)VarType.I2, Int64 = d.Double != 0.0 ? 0xFFFF : 0 };
                    return null;
                }
                if (vt == VarType.Bstr)
                {
                    if (value.Pointer == 0 || Bstrs.Bytes(value.Pointer).IsEmpty)
                    {
                        return open;
                    }
                    NativeVariant src = value;
                    if (!OwnedVariant.TryChangeScalar(&src, VarType.Bool, context.Lcid, out NativeVariant b, out _))
                    {
                        return refused;
                    }
                    adapted = new NativeVariant { Vt = (ushort)VarType.I2, Int64 = (short)b.Int64 != 0 ? 0xFFFF : 0 };
                    return null;
                }
                return open;
            case 2 or 3 or 4 or 5 or 6 or 7:
                if (vt == (VarType.Array | VarType.UI1))
                {
                    return open;
                }
                // Empty is 0 (params-value-readback: Long and Byte read 0 after Value = Empty).
                NativeVariant input = vt == VarType.Empty ? new NativeVariant { Vt = (ushort)VarType.I4 } : value;
                if (parameter.DaoType == 2)
                {
                    // Byte converts as a Long, then within 0..255 (True is -1 and fails, params-values-integers), as VT_UI1.
                    if (!Convert(input, ScalarOperation.CLng, context, out NativeVariant whole) || (int)whole.Int64 is < 0 or > 255)
                    {
                        return refused;
                    }
                    adapted = new NativeVariant { Vt = (ushort)VarType.UI1, Int64 = (byte)(int)whole.Int64 };
                    return null;
                }
                ScalarOperation op = parameter.DaoType switch
                {
                    3 => ScalarOperation.CInt,
                    4 => ScalarOperation.CLng,
                    5 => ScalarOperation.CCur,
                    6 => ScalarOperation.CSng,
                    _ => ScalarOperation.CDbl,
                };
                return Convert(input, op, context, out adapted) ? null : refused;
            case 19:
            {
                // evidence/r-q47-bigint-expr-edges/bi-params-dao-querydef-accdb: PARAMETERS p BigInt has Parameter.Type = 19,
                // accepts integers and 64-bit numeric strings as VT_I8, and refuses out-of-range/non-numeric strings with 3421.
                if (vt is VarType.Empty or (VarType.Array | VarType.UI1))
                {
                    return open;
                }
                NativeVariant src = value;
                if (!OwnedVariant.TryChangeScalar(&src, VarType.I8, context.Lcid, out adapted, out _))
                {
                    return refused;
                }
                return null;
            }
            case 20:
            {
                // evidence/r-q49-dt2-draftprops/dt2-params-dao-querydef-accdb: PARAMETERS p DateTime2 exposes Parameter.Type = 20,
                // refuses BSTR puts with 3421 (leaving the prior value), and coerces VT_DATE into VT_DECIMAL (which then
                // behaves as unbound 3061 at OpenRecordset, while VT_NULL stays bound and fails 3464 in WHERE D = p).
                if (vt == VarType.Bstr)
                {
                    return refused;
                }
                if (vt == VarType.Date)
                {
                    NativeVariant src = value;
                    if (!OwnedVariant.TryChangeScalar(&src, VarType.Decimal, context.Lcid, out adapted, out _))
                    {
                        return refused;
                    }
                    return null;
                }
                return open;
            }
            case 8:
                if (vt == VarType.Empty)
                {
                    // r-sql-13b/params-value-readback #188: DateTime parameter stores VT_DATE 0 after Value = Empty.
                    adapted = new NativeVariant { Vt = (ushort)VarType.Date, Double = 0.0 };
                    return null;
                }
                if (vt == VarType.Bstr)
                {
                    NativeVariant src = value;
                    return OwnedVariant.TryChangeScalar(&src, VarType.Date, context.Lcid, out adapted, out _) ? null : refused;
                }
                return number && Convert(value, ScalarOperation.CDate, context, out adapted) ? null : open;
            case 9 or 11:
            {
                // evidence/r-wire/param-select-binary (a1ca51f2e2.a1 #9..#99) & r-wire/create-param (deb6f0bf2e.a1 #389..#438):
                // Binary (9) and LongBinary (11) parameters accept 1D VT_ARRAY|VT_UI1 (empty [0+0] normalizes to a null SAFEARRAY
                // VT_ARRAY|VT_UI1 with pointer 0) and VT_BSTR (raw BSTR bytes including odd-byte BSTRs).
                if (vt == (VarType.Array | VarType.UI1))
                {
                    if (value.Pointer == 0)
                    {
                        return open;
                    }
                    (int Lower, int Count)[] shape = SafeArrays.Shape(value.Pointer);
                    if (shape.Length != 1)
                    {
                        return open;
                    }
                    int count = shape[0].Count;
                    if (count == 0)
                    {
                        adapted = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = 0 };
                        return null;
                    }
                    nint copy = SafeArrays.Create(VarType.UI1, (0, count));
                    new ReadOnlySpan<byte>(SafeArrays.ElementPointer(value.Pointer, shape[0].Lower), count)
                        .CopyTo(new Span<byte>(SafeArrays.ElementPointer(copy, 0), count));
                    adapted = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = copy };
                    return null;
                }
                if (vt == VarType.Bstr)
                {
                    ReadOnlySpan<byte> raw = value.Pointer == 0 ? default : Bstrs.Bytes(value.Pointer);
                    if (raw.IsEmpty)
                    {
                        return open;
                    }
                    nint copy = SafeArrays.Create(VarType.UI1, (0, raw.Length));
                    raw.CopyTo(new Span<byte>(SafeArrays.ElementPointer(copy, 0), raw.Length));
                    adapted = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = copy };
                    return null;
                }
                return open;
            }
            case 10 or 12:
                if (vt == VarType.Bstr)
                {
                    if (Bstrs.Bytes(value.Pointer).IsEmpty)
                    {
                        // r-fix-wire-ado/param-select-text-fresh #8, r-sql-13b/params-null-and-unset #106,
                        // r-expr-1/pat-06-null-and-operand-order #98/#102: empty BSTR on Text/Memo parameter stores VT_NULL.
                        adapted = ScalarLiterals.Null;
                        return null;
                    }
                    adapted = SelectValues.Copy(value);
                    return null;
                }
                if (parameter.DaoType == 10 && vt == VarType.I4)
                {
                    // evidence/r-expr-1/b-numeric-text-compare (#234, #261, #315), r-expr-1/pat-06-null-and-operand-order (#280),
                    // and evidence/r-q77-lab-ready-gate/querydef-action-params-tabledefs-append-and-ansi92-ddl (d131660665.a1 calls 75-78:
                    // QInsImp undeclared [pId]/[pB] <- VT_I4 3, 77): both declared and undeclared Text (DaoType 10) parameters convert VT_I4 via CStr.
                    return Convert(value, ScalarOperation.CStr, context, out adapted) ? null : refused;
                }
                if (vt == VarType.Empty)
                {
                    // r-q66-ready-gate/create-props-rich-and-parameter-values-accdb call 141, r-sql-13b/params-null-and-unset #90:
                    // Text parameter assigned Empty clears to Null and opens.
                    adapted = ScalarLiterals.Null;
                    return null;
                }
                return open;
            default:
                return open;
        }
    }

    private static SqlFailure Release(NativeVariant value, SqlFailure failure)
    {
        SelectValues.Clear(ref value);
        return failure;
    }

    /// <summary>Free a value <see cref="Adapt"/> made.</summary>
    public static void Release(ref NativeVariant value) => SelectValues.Clear(ref value);

    /// <summary>A value converted by a conversion function of the kernel; the result is owned (a BSTR the caller frees).</summary>
    internal static bool Convert(in NativeVariant value, ScalarOperation operation, ExpressionContext context, out NativeVariant result)
    {
        ScalarOutcome r = ScalarKernel.Apply(ScalarDescriptor.Unary(operation, 0, OperandContract.Expression), value, context);
        if (!r.Succeeded)
        {
            result = default;
            return false;
        }
        result = r.Value;
        return true;
    }
}
