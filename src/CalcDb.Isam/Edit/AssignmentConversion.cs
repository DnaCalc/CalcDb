using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Values;
using System.Buffers.Binary;

namespace CalcDb.Isam.Edit;

/// <summary>An assignment's converted candidate (II-10 §21 F-91 "Target conversion"), or why there is none.</summary>
public readonly record struct ConversionResult(NativeValue Value, MutationError? Error = null, MutationOpen Open = MutationOpen.None)
{
    public bool Succeeded => Error is null && Open == MutationOpen.None;
}

/// <summary>
/// Assignment conversion of an incoming Automation value into a column's native type (II-07 §14, II-10 §21 "Assignment
/// conversion"): into a temporary owned candidate, never into the edit cell, which only <see cref="EditFrame"/>'s
/// AcceptCell replaces. Numeric targets convert through oleaut32's VariantChangeTypeEx under the explicit session LCID
/// (<see cref="OwnedVariant.TryChangeScalar"/>, II-02, II-10 §14, qualified.md R-EXPR-1 EXPR-LOCALE, task 5zh9). Its
/// rounding is the qualified one (qualified.md R-FMT-2 Scalar boundaries: a VT_R8 put rounds half to even, Byte 0.5
/// stores 0, 2.5 stores 2; the VT_R8 Currency route rounds the binary value, 0.00005 stores 0.0001) and its overflow or
/// text mismatch is ACE's refusal 3421 at the put (r-q-fmt-sort/scalar-bounds-accdb: Byte 255.5, Integer 32767.5, a BSTR
/// "1e309" into Double; r-expr-locale: "1,5" into Double, Currency and Bit, "4.3.2020" into Date/Time). A scalar
/// converts without allocating (The Plan §3.2); a text candidate is the owned copy the cell keeps.
/// </summary>
public static unsafe class AssignmentConversion
{
    private const int DispTypeMismatch = unchecked((int)0x80020005);
    private const int DispOverflow = unchecked((int)0x8002000A);
    private const int DispParamNotFound = unchecked((int)0x80020004);

    /// <summary>Convert <paramref name="incoming"/>, borrowed from the caller, into <paramref name="column"/>'s type under <paramref name="lcid"/>.</summary>
    public static ConversionResult Convert(
        in NativeVariant incoming,
        ColumnDescriptor column,
        uint lcid,
        ExtendedDateTimeWriteMode dt2Mode = ExtendedDateTimeWriteMode.DaoTable,
        bool allowEmptyBstrBinaryNull = false,
        bool allowDaoConversions = false,
        bool allowEmptyLongBinary = false,
        bool allowSqlUpdateDraftDecimal38 = false,
        bool adoOleDbDateTime2Timestamp = false)
    {
        VarType vt = incoming.Type;
        if (vt == VarType.Null)
        {
            // evidence/r-q53-conv-abspos-subq-loc/conv-dao-scalars-accdb, conv-dao-scalars-mdb (call 378) and
            // evidence/r-q66-ready-gate/value-diff-defaults-and-dup-create-sql-accdb (69b549cbae.a1 call 75 sql-null):
            // Null on a Yes/No column (DAO or SQL) stores False (0) and reads back VT_BOOL 0.
            if (column.TypeCode == NativeTypes.Boolean)
            {
                return new ConversionResult(new NativeValue(NativeKind.Boolean) { Boolean = false });
            }
            return new ConversionResult(NativeValue.Null);
        }
        if (allowDaoConversions && vt == VarType.Empty)
        {
            // evidence/r-q53-conv-abspos-subq-loc/conv-dao-scalars-accdb, conv-dao-scalars-mdb (calls 247..361): DAO Field.Value = VT_EMPTY
            // maps to False (0) on Yes/No and Null on Byte, Integer, Long, Single, Double, Currency, DateTime, Decimal,
            // Text, Memo, and GUID.
            if (column.TypeCode == NativeTypes.Boolean)
            {
                return new ConversionResult(new NativeValue(NativeKind.Boolean) { Boolean = false });
            }
            if (column.TypeCode is NativeTypes.Byte or NativeTypes.Integer or NativeTypes.Long
                or NativeTypes.Single or NativeTypes.Double or NativeTypes.Currency
                or NativeTypes.DateTime or NativeTypes.Numeric or NativeTypes.Text
                or NativeTypes.Memo or NativeTypes.Guid or NativeTypes.Binary or NativeTypes.Ole)
            {
                return new ConversionResult(NativeValue.Null);
            }
            return Open(MutationOpen.ConversionNotRecorded);
        }
        if (allowDaoConversions && vt == VarType.Error && (int)incoming.Int64 == DispParamNotFound)
        {
            // evidence/r-q53-conv-abspos-subq-loc/conv-dao-scalars-accdb, conv-dao-scalars-mdb (calls 471, 567): Missing (VT_ERROR
            // DISP_E_PARAMNOTFOUND) fails 0x80020004 without overwriting DBEngine.Errors.
            return new ConversionResult(default, new MutationError(MutationError.MissingArgument, MutationErrorSource.Field));
        }
        if (column.TypeCode == NativeTypes.Ole)
        {
            if (vt == (VarType.Array | VarType.UI1))
            {
                return ByteArray(incoming, allowEmptyLongBinary);
            }
            if (allowEmptyBstrBinaryNull && vt == VarType.Bstr && (incoming.Pointer == 0 || Bstrs.Chars(incoming.Pointer).IsEmpty))
            {
                // evidence/r-wire/put-tags-ole (83f150819a.a1 #62 + 78[13]): DAO Field.Value = "" on LongBinary stores Null.
                return new ConversionResult(NativeValue.Null);
            }
            if (allowDaoConversions
                && vt is VarType.Bool or VarType.UI1 or VarType.I2 or VarType.I4 or VarType.R4 or VarType.R8 or VarType.Currency or VarType.Date)
            {
                // evidence/r-wire/put-tags-ole (83f150819a.a1 #22..#50): non-BSTR/non-array scalars fail 3421 from DAO.Field.
                return new ConversionResult(default, new MutationError(MutationError.Conversion, MutationErrorSource.Field));
            }
        }
        if (column.TypeCode == NativeTypes.Binary)
        {
            return Binary(incoming, column, allowEmptyBstrBinaryNull, allowDaoConversions);
        }
        if (allowDaoConversions && vt == (VarType.Array | VarType.UI1)
            && column.TypeCode is NativeTypes.Boolean or NativeTypes.Byte or NativeTypes.Integer or NativeTypes.Long
                or NativeTypes.Single or NativeTypes.Double or NativeTypes.Currency or NativeTypes.DateTime
                or NativeTypes.Numeric or NativeTypes.Text or NativeTypes.Memo or NativeTypes.Guid)
        {
            // evidence/r-wire/put-tags-boolean, put-tags-byte, put-tags-integer, put-tags-long, put-tags-single,
            // put-tags-double, put-tags-currency, put-tags-date, put-tags-decimal, put-tags-text, put-tags-memo (#66)
            // and evidence/r-q53-conv-abspos-subq-loc/conv-dao-scalars-accdb, conv-dao-scalars-mdb (#585):
            // VT_ARRAY|VT_UI1 into non-binary DAO fields fails 3421.
            return new ConversionResult(default, new MutationError(MutationError.Conversion, MutationErrorSource.Field));
        }
        if (vt is VarType.Empty or VarType.Error || ((ushort)vt & 0xF000) != 0)
        {
            // Empty, Missing (VT_ERROR) and arrays/by-reference values: the adapter dereferences by-reference arguments
            // (STR-BYREF); the rest is not recorded for a Value put.
            return Open(MutationOpen.ConversionNotRecorded);
        }
        switch (column.TypeCode)
        {
            case NativeTypes.Text or NativeTypes.Memo:
                return Text(incoming, column, lcid, allowDaoConversions);
            case NativeTypes.Guid:
                return Guid(incoming, allowDaoConversions);
            case NativeTypes.Numeric:
                return Numeric(incoming, column, lcid, allowDaoConversions, dt2Mode, allowSqlUpdateDraftDecimal38);
            case NativeTypes.Boolean:
                return Scalar(incoming, VarType.Bool, lcid, allowDaoConversions);
            case NativeTypes.Byte:
                return Scalar(incoming, VarType.UI1, lcid, allowDaoConversions);
            case NativeTypes.Integer:
                return Scalar(incoming, VarType.I2, lcid, allowDaoConversions);
            case NativeTypes.Long:
                return Scalar(incoming, VarType.I4, lcid, allowDaoConversions);
            case NativeTypes.BigInt:
                return BigInt(incoming, lcid);
            case NativeTypes.Single:
                return Scalar(incoming, VarType.R4, lcid, allowDaoConversions);
            case NativeTypes.Double:
                return Scalar(incoming, VarType.R8, lcid, allowDaoConversions);
            case NativeTypes.Currency:
                return Scalar(incoming, VarType.Currency, lcid, allowDaoConversions);
            case NativeTypes.DateTime:
                return Scalar(incoming, VarType.Date, lcid, allowDaoConversions);
            case NativeTypes.ExtendedDateTime:
                return ExtendedDateTime(incoming, dt2Mode, adoOleDbDateTime2Timestamp);
            default:
                return Open(MutationOpen.ColumnType);
        }
    }

    /// <summary>
    /// Convert the evaluated <see cref="NativeVariant"/> of a calculated column expression into the native row value for
    /// <paramref name="resultType"/> (<see cref="ColumnDescriptor.CalculatedResultType"/>).
    /// </summary>
    internal static ConversionResult ConvertCalculated(in NativeVariant incoming, byte resultType, uint lcid) =>
        ConvertCalculated(incoming, resultType, lcid, out _);

    internal static ConversionResult ConvertCalculated(in NativeVariant incoming, byte resultType, uint lcid, out int? aceRuntimeError)
    {
        aceRuntimeError = null;
        VarType vt = incoming.Type;
        if (vt == VarType.Null)
        {
            return new ConversionResult(NativeValue.Null);
        }
        if (vt is VarType.Empty or VarType.Error || ((ushort)vt & 0xF000) != 0)
        {
            return Open(MutationOpen.ConversionNotRecorded);
        }
        int hr = 0;
        ConversionResult result;
        switch (resultType)
        {
            case NativeTypes.Numeric:
                {
                    NativeVariant source = incoming;
                    if (!OwnedVariant.TryChangeScalar(&source, VarType.Decimal, lcid, out NativeVariant decVariant, out hr))
                    {
                        result = Open(MutationOpen.ConversionNotRecorded);
                        break;
                    }
                    if (!OwnedVariant.TryReadDecimal(decVariant, out DecimalValue dv, out _))
                    {
                        return Open(MutationOpen.ConversionNotRecorded);
                    }
                    UInt128 magnitude = ((UInt128)dv.High32 << 64) | dv.Low64;
                    return new ConversionResult(NativeValue.Of(new NativeDecimal(magnitude != 0 && dv.Negative, magnitude, dv.Scale)));
                }
            case NativeTypes.Text or NativeTypes.Memo:
                {
                    string text;
                    if (vt == VarType.Bstr)
                    {
                        text = incoming.Pointer == 0 ? "" : new string(Bstrs.Chars(incoming.Pointer));
                    }
                    else if (vt == VarType.Bool)
                    {
                        text = (short)incoming.Int64 != 0 ? "-1" : "0";
                    }
                    else
                    {
                        NativeVariant source = incoming;
                        using OwnedVariant? converted = OwnedVariant.ChangeType(&source, VarType.Bstr, lcid, 0, out hr);
                        if (converted is null || hr != 0)
                        {
                            result = Open(MutationOpen.ConversionNotRecorded);
                            break;
                        }
                        text = new string(Bstrs.Chars(converted.Pointer->Pointer));
                    }
                    if (resultType == NativeTypes.Text && text.Length > 243)
                    {
                        // evidence/r-q74-lab-ready-gate/calc-memo-decimal-empty-accdb (60435d744e.a1, CTFromM):
                        // calculated dbText truncates values longer than 243 chars at 243.
                        text = text[..243];
                    }
                    return new ConversionResult(new NativeValue(NativeKind.Text) { Text = text });
                }
            case NativeTypes.Boolean:
                result = Scalar(incoming, VarType.Bool, lcid, allowDaoConversions: false, out hr);
                break;
            case NativeTypes.Byte:
                result = Scalar(incoming, VarType.UI1, lcid, allowDaoConversions: false, out hr);
                break;
            case NativeTypes.Integer:
                result = Scalar(incoming, VarType.I2, lcid, allowDaoConversions: false, out hr);
                break;
            case NativeTypes.Long:
                result = Scalar(incoming, VarType.I4, lcid, allowDaoConversions: false, out hr);
                break;
            case NativeTypes.Single:
                result = Scalar(incoming, VarType.R4, lcid, allowDaoConversions: false, out hr);
                break;
            case NativeTypes.Double:
                result = Scalar(incoming, VarType.R8, lcid, allowDaoConversions: false, out hr);
                break;
            case NativeTypes.Currency:
                result = Scalar(incoming, VarType.Currency, lcid, allowDaoConversions: false, out hr);
                break;
            case NativeTypes.DateTime:
                result = Scalar(incoming, VarType.Date, lcid, allowDaoConversions: false, out hr);
                break;
            default:
                return Open(MutationOpen.ColumnType);
        }
        if (!result.Succeeded)
        {
            aceRuntimeError = hr switch
            {
                DispOverflow => 6,
                DispTypeMismatch => 13,
                _ => null,
            };
        }
        return result;
    }

    /// <summary>
    /// A one-dimensional VT_ARRAY|VT_UI1 into a Long Binary field: its bytes exactly, an empty array as Null by default
    /// (qualified.md R-FMT-2 "Binary and OLE (public side)": table-recordset puts of all 256 byte values and 4,000 patterned
    /// bytes read back exactly, empty arrays read back Null; r-wire/ado-getrows-tags #296), or as a non-null 0-byte
    /// <see cref="NativeKind.LongBinary"/> when <paramref name="allowEmptyLongBinary"/> is true (r-wire/ado-command-parameters
    /// #461/#632: ADO Command.Execute binding an empty [0+0] adLongVarBinary parameter). Other shapes are not recorded.
    /// </summary>
    private static ConversionResult ByteArray(in NativeVariant incoming, bool allowEmptyLongBinary)
    {
        if (incoming.Pointer == 0)
        {
            return Open(MutationOpen.ConversionNotRecorded);
        }
        if (!SafeArrays.TryGetShape(incoming.Pointer, out (int Lower, int Count)[] shape, out int shapeHr, out _))
        {
            // BUG-CRB-034 (II-07 §14, R-FMT-2): cElements > int.MaxValue overflowed SafeArrayGetUBound (DISP_E_OVERFLOW)
            // or signed bound arithmetic; 0-dim / malformed descriptors fail closed as ConversionNotRecorded.
            return shapeHr == DispOverflow
                ? new ConversionResult(default, new MutationError(MutationError.RecordTooLarge, MutationErrorSource.Field))
                : Open(MutationOpen.ConversionNotRecorded);
        }
        if (shape.Length != 1)
        {
            return Open(MutationOpen.ConversionNotRecorded);
        }
        uint count = unchecked((uint)shape[0].Count);
        if (count == 0)
        {
            return allowEmptyLongBinary
                ? new ConversionResult(new NativeValue(NativeKind.LongBinary) { Bytes = [] })
                : new ConversionResult(NativeValue.Null);
        }
        // BUG-CRB-034 (II-07 §14, R-FMT-2): guard uint cElements > int.MaxValue (negative signed count) before casting to int.
        if (count > (uint)int.MaxValue)
        {
            return new ConversionResult(default, new MutationError(MutationError.RecordTooLarge, MutationErrorSource.Field));
        }
        byte[] bytes = new ReadOnlySpan<byte>(SafeArrays.ElementPointer(incoming.Pointer, shape[0].Lower), (int)count).ToArray();
        return new ConversionResult(new NativeValue(NativeKind.LongBinary) { Bytes = bytes });
    }

    /// <summary>
    /// Assignment into fixed <c>BINARY(n)</c> or variable <c>VARBINARY(n)</c> (evidence/r-q51-codecs-props-compact/bin-desc-keys-accdb,
    /// bin-desc-keys-mdb): a 0-byte <c>VT_ARRAY|VT_UI1</c> (or empty <c>VT_BSTR ""</c> when <paramref name="allowEmptyBstrBinaryNull"/>
    /// is true on the DAO table-recordset route) stores Null; a non-empty 1D <c>VT_ARRAY|VT_UI1</c> up to <c>column.Length</c>
    /// bytes is right-zero-padded to <c>column.Length</c> when fixed (<c>BINARY(n)</c>) and kept at exact length when
    /// variable (<c>VARBINARY(n)</c>). Over-length or unprobed string puts stay refused by name.
    /// </summary>
    private static ConversionResult Binary(in NativeVariant incoming, ColumnDescriptor column, bool allowEmptyBstrBinaryNull, bool allowDaoConversions)
    {
        VarType vt = incoming.Type;
        if (vt == VarType.Bstr)
        {
            ReadOnlySpan<char> chars = incoming.Pointer == 0 ? default : Bstrs.Chars(incoming.Pointer);
            // DAO empty BSTR stores Null (evidence/r-q51-codecs-props-compact/bin-desc-keys-accdb, bin-desc-keys-mdb);
            // ADO immediate edit and non-empty BSTR stay ColumnType so ADO keeps 0x80040E21 (AdoImmediateEditTests).
            return allowEmptyBstrBinaryNull && chars.IsEmpty ? new ConversionResult(NativeValue.Null) : Open(MutationOpen.ColumnType);
        }
        if (allowDaoConversions && vt is VarType.Bool or VarType.UI1 or VarType.I2 or VarType.I4 or VarType.R4 or VarType.R8 or VarType.Currency or VarType.Date)
        {
            // evidence/r-wire/put-tags-binary (0ab4931df9.a1 #22..#50): non-BSTR/non-array scalars fail 3421 from DAO.Field.
            return new ConversionResult(default, new MutationError(MutationError.Conversion, MutationErrorSource.Field));
        }
        if (vt != (VarType.Array | VarType.UI1) || incoming.Pointer == 0)
        {
            return Open(MutationOpen.ConversionNotRecorded);
        }
        if (!SafeArrays.TryGetShape(incoming.Pointer, out (int Lower, int Count)[] shape, out int shapeHr, out _))
        {
            // BUG-CRB-034 (II-07 §14, R-FMT-2): cElements > int.MaxValue overflowed SafeArrayGetUBound (DISP_E_OVERFLOW)
            // or signed bound arithmetic -> 3163 FieldTooSmall; 0-dim / malformed descriptors fail closed as ConversionNotRecorded.
            return shapeHr == DispOverflow
                ? new ConversionResult(default, new MutationError(MutationError.FieldTooSmall, MutationErrorSource.Field))
                : Open(MutationOpen.ConversionNotRecorded);
        }
        if (shape.Length != 1)
        {
            return Open(MutationOpen.ConversionNotRecorded);
        }
        uint count = unchecked((uint)shape[0].Count);
        if (count == 0)
        {
            return new ConversionResult(NativeValue.Null);
        }
        if (column.Length <= 0)
        {
            return Open(MutationOpen.ConversionNotRecorded);
        }
        // evidence/r-q-fmt-sort/binary-bytes-accdb #82 and evidence/r-fix-wire-ado/ado-write-values-text-binary #948:
        // writing more bytes than BINARY(N) holds fails 3163 ("The field is too small...") from DAO/Field, matching Text.
        // BUG-CRB-034 (II-07 §14, R-FMT-2): compare unsigned count so cElements > int.MaxValue never wraps negative.
        if (count > (uint)column.Length)
        {
            return new ConversionResult(default, new MutationError(MutationError.FieldTooSmall, MutationErrorSource.Field));
        }
        ReadOnlySpan<byte> src = new(SafeArrays.ElementPointer(incoming.Pointer, shape[0].Lower), (int)count);
        byte[] bytes;
        if (column.IsFixed)
        {
            bytes = new byte[column.Length];
            src.CopyTo(bytes);
        }
        else
        {
            bytes = src.ToArray();
        }
        return new ConversionResult(new NativeValue(NativeKind.Binary) { Bytes = bytes });
    }

    /// <summary>
    /// Assignment into fixed <c>DECIMAL(p, s)</c> (native type <c>0x10</c>; evidence/r-q51-codecs-props-compact/dec-desc-keys-*,
    /// seek-args-decimal-*, evidence/r-q53-conv-abspos-subq-loc/conv-dao-scalars-accdb, conv-dao-scalars-mdb): converts through
    /// <c>VariantChangeTypeEx(..., VT_DECIMAL)</c>, rescales exact decimal values to <c>column.NumericScale</c>, and
    /// verifies the magnitude fits <c>column.NumericPrecision</c>. On DAO puts (<paramref name="allowDaoConversions"/>),
    /// bad text fails 3421, over-scale fails 3759, and over-precision fails 3761.
    /// </summary>
    private static ConversionResult Numeric(in NativeVariant incoming, ColumnDescriptor column, uint lcid, bool allowDaoConversions, ExtendedDateTimeWriteMode dt2Mode, bool allowSqlUpdateDraftDecimal38)
    {
        // Unrecorded precision/scale or non-decimal direct COM puts (BSTR/R8/Currency) on non-DAO routes stay
        // ColumnType so ADO immediate edit preserves 0x80040E21 (AdoImmediateEditTests); SQL INSERT converts literals
        // to VT_DECIMAL first. Draft DAO CreateField(dbDecimal) persists Decimal(38, 0) (evidence/r-q53-conv-abspos-subq-loc/
        // dao-draft-decimal-accdb, dao-draft-decimal-mdb): SQL INSERT truncates fractional digits toward zero
        // (dt2Mode == SqlInsert && !allowDaoConversions), while DAO puts (allowDaoConversions == true;
        // r-sort-3/create-nums-accdb, r-sort-3/create-nums-mdb #380..#416) accept whole numbers and fail 3759 on
        // non-zero fractional digits; SQL UPDATE (allowSqlUpdateDraftDecimal38 == true, _workspace.InStatement) with
        // whole-number VT_DECIMAL into Decimal(38, 0) succeeds (evidence/r-q32-dao-select-lv/create-accdb, create-mdb
        // calls 64-65: UPDATE T SET FDec = 7 / 12345); fractional SQL UPDATE, ADO puts, and DAO SELECT dynaset puts remain refused.
        bool isSqlDraftDecimal38 = dt2Mode == ExtendedDateTimeWriteMode.SqlInsert
            && !allowDaoConversions
            && column.NumericPrecision == 38
            && column.NumericScale == 0;
        bool isSqlUpdateWholeDraftDecimal38 = allowSqlUpdateDraftDecimal38
            && dt2Mode == ExtendedDateTimeWriteMode.SqlUpdateOrDynaset
            && !allowDaoConversions
            && incoming.Type == VarType.Decimal
            && column.NumericPrecision == 38
            && column.NumericScale == 0;
        bool isDaoDraftDecimal38 = allowDaoConversions
            && column.NumericPrecision == 38
            && column.NumericScale == 0;
        if ((!isSqlDraftDecimal38 && !isDaoDraftDecimal38 && !isSqlUpdateWholeDraftDecimal38 && column.NumericPrecision is 0 or > 28)
            || column.NumericScale > column.NumericPrecision
            || (!allowDaoConversions && incoming.Type is VarType.Bstr or VarType.R8 or VarType.Currency))
        {
            return Open(MutationOpen.ColumnType);
        }
        NativeVariant source = incoming;
        if (!OwnedVariant.TryChangeScalar(&source, VarType.Decimal, lcid, out NativeVariant result, out int hr))
        {
            if (allowDaoConversions && hr == DispTypeMismatch && incoming.Type == VarType.Bstr)
            {
                return new ConversionResult(default, new MutationError(MutationError.Conversion, MutationErrorSource.Field));
            }
            return Open(MutationOpen.ConversionNotRecorded);
        }
        if (!OwnedVariant.TryReadDecimal(result, out DecimalValue dv, out _))
        {
            return Open(MutationOpen.ConversionNotRecorded);
        }
        UInt128 magnitude = ((UInt128)dv.High32 << 64) | dv.Low64;
        byte scale = dv.Scale;
        if (isSqlDraftDecimal38)
        {
            // r-str-ado-act/create-ado2-accdb, r-str-ado-act/create-ado3-accdb, r-str-ado-act/create-ado4-accdb,
            // r-ado-1b/create-main, r-ado-1b/create-mdb, r-cursor-1b/create-bulk:
            // SQL INSERT into Decimal(38, 0) truncates fractional digits toward zero (3.125 -> 3, -0.0001 -> -0, 1.5 -> 1).
            while (scale > column.NumericScale)
            {
                magnitude /= 10;
                scale--;
            }
        }
        else
        {
            if (magnitude == 0)
            {
                scale = column.NumericScale;
            }
            else
            {
                while (scale > column.NumericScale && magnitude % 10 == 0)
                {
                    magnitude /= 10;
                    scale--;
                }
            }
        }
        if (scale > column.NumericScale)
        {
            return allowDaoConversions
                ? new ConversionResult(default, new MutationError(MutationError.DecimalScaleTruncation, MutationErrorSource.Field))
                : Open(MutationOpen.ConversionNotRecorded);
        }
        if (!isSqlDraftDecimal38)
        {
            UInt128 limit = UInt128.One;
            for (int i = 0; i < column.NumericPrecision; i++)
            {
                limit *= 10;
            }
            UInt128 maxBeforeScale = (limit - UInt128.One) / 10;
            while (scale < column.NumericScale)
            {
                if (magnitude > maxBeforeScale)
                {
                    return allowDaoConversions
                        ? new ConversionResult(default, new MutationError(MutationError.DecimalPrecisionTooSmall, MutationErrorSource.Field))
                        : Open(MutationOpen.ConversionNotRecorded);
                }
                magnitude *= 10;
                scale++;
            }
            if (magnitude >= limit)
            {
                return allowDaoConversions
                    ? new ConversionResult(default, new MutationError(MutationError.DecimalPrecisionTooSmall, MutationErrorSource.Field))
                    : Open(MutationOpen.ConversionNotRecorded);
            }
        }
        bool negative = isSqlDraftDecimal38 ? dv.Negative : magnitude != 0 && dv.Negative;
        return new ConversionResult(NativeValue.Of(new NativeDecimal(negative, magnitude, column.NumericScale)));
    }

    /// <summary>
    /// Assignment into <c>BIGINT</c> (native type <c>0x13</c>; evidence/r-q47-bigint-expr-edges/bi-dao-createfield-addnew-accdb,
    /// bi-ddl-insert-bounds-accdb, bi-update-bounds-accdb): converts via <c>VariantChangeTypeEx(..., VT_I8)</c>; out-of-range
    /// values (<c>"9223372036854775808"</c>, <c>"-9223372036854775809"</c>) and non-numeric strings fail 3421 from DAO.Field.
    /// </summary>
    private static ConversionResult BigInt(in NativeVariant incoming, uint lcid)
    {
        NativeVariant source = incoming;
        OwnedVariant.TryChangeScalar(&source, VarType.I8, lcid, out NativeVariant result, out int hr);
        if (hr == DispOverflow || hr == DispTypeMismatch)
        {
            return new ConversionResult(default, new MutationError(MutationError.Conversion, MutationErrorSource.Field));
        }
        if (hr != 0)
        {
            return Open(MutationOpen.ConversionNotRecorded);
        }
        return new ConversionResult(new NativeValue(NativeKind.BigInt) { Integer = result.Int64, Bits = (ulong)result.Int64 });
    }

    private static ConversionResult Scalar(in NativeVariant incoming, VarType target, uint lcid, bool allowDaoConversions) =>
        Scalar(incoming, target, lcid, allowDaoConversions, out _);

    private static ConversionResult Scalar(in NativeVariant incoming, VarType target, uint lcid, bool allowDaoConversions, out int hr)
    {
        if (allowDaoConversions && target == VarType.UI1 && incoming.Type == VarType.Bool && (short)incoming.Int64 != 0)
        {
            // evidence/r-wire/put-tags-byte (c693ce478a.a1 #22): oleaut32 VarUI1FromBool(-1) returns 255, but DAO Byte
            // Field.Value rejects VT_BOOL -1 with 3421 (Data type conversion error.).
            hr = DispOverflow;
            return new ConversionResult(default, new MutationError(MutationError.Conversion, MutationErrorSource.Field));
        }
        NativeVariant source = incoming;
        OwnedVariant.TryChangeScalar(&source, target, lcid, out NativeVariant result, out hr);
        // A text that does not convert is 3421 from DAO.Field for Double, Currency, Bit, Date/Time (r-expr-locale)
        // and on DAO puts for Byte, Integer, Long and Single (evidence/r-q53-conv-abspos-subq-loc/conv-dao-scalars-accdb, conv-dao-scalars-mdb).
        if (hr == DispOverflow || (hr == DispTypeMismatch && incoming.Type == VarType.Bstr
            && (allowDaoConversions || target is VarType.R8 or VarType.Currency or VarType.Bool or VarType.Date)))
        {
            return new ConversionResult(default, new MutationError(MutationError.Conversion, MutationErrorSource.Field));
        }
        if (hr != 0)
        {
            return Open(MutationOpen.ConversionNotRecorded);
        }
        return new ConversionResult(target switch
        {
            VarType.UI1 => new NativeValue(NativeKind.Byte) { Integer = (byte)result.Int64, Bits = (byte)result.Int64 },
            VarType.I2 => new NativeValue(NativeKind.Integer) { Integer = (short)result.Int64, Bits = (ushort)(short)result.Int64 },
            VarType.I4 => new NativeValue(NativeKind.Long) { Integer = (int)result.Int64, Bits = (uint)(int)result.Int64 },
            VarType.R4 => new NativeValue(NativeKind.Single) { Bits = (uint)(int)result.Int64 },
            VarType.R8 => new NativeValue(NativeKind.Double) { Bits = (ulong)result.Int64 },
            VarType.Currency => new NativeValue(NativeKind.Currency) { Integer = result.Int64, Bits = (ulong)result.Int64 },
            VarType.Date => new NativeValue(NativeKind.DateTime) { Bits = (ulong)result.Int64 },
            _ => new NativeValue(NativeKind.Boolean) { Boolean = (short)result.Int64 != 0 },
        });
    }

    private static ConversionResult Text(in NativeVariant incoming, ColumnDescriptor column, uint lcid, bool allowDaoConversions)
    {
        string text;
        if (incoming.Type == VarType.Bstr)
        {
            ReadOnlySpan<char> units = Bstrs.Chars(incoming.Pointer);
            // The declared Text length counts bytes, two per UTF-16 unit; 51 units into Text(50) are refused 3163
            // (qualified.md R-FMT-2 Text grammar, R-SORT-3 UTF-16 boundaries).
            if (column.TypeCode == NativeTypes.Text && units.Length > column.Length / 2)
            {
                return new ConversionResult(default, new MutationError(MutationError.FieldTooSmall, MutationErrorSource.Field));
            }
            text = new string(units);
        }
        else if (allowDaoConversions && incoming.Type == VarType.Bool)
        {
            // evidence/r-q53-conv-abspos-subq-loc/conv-dao-scalars-accdb, conv-dao-scalars-mdb (calls 171, 230): VT_BOOL -> Text/Memo
            // formats True as "-1" and False as "0".
            text = (short)incoming.Int64 != 0 ? "-1" : "0";
            if (column.TypeCode == NativeTypes.Text && text.Length > column.Length / 2)
            {
                return new ConversionResult(default, new MutationError(MutationError.FieldTooSmall, MutationErrorSource.Field));
            }
        }
        else if (allowDaoConversions && incoming.Type is VarType.UI1 or VarType.I2 or VarType.I4 or VarType.R4 or VarType.R8 or VarType.Currency or VarType.Date)
        {
            // evidence/r-q53-conv-abspos-subq-loc/conv-dao-scalars-accdb, conv-dao-scalars-mdb (calls 88, 94, 177, 224),
            // evidence/r-wire/put-tags-text (662c462ba7.a1 #26/#30/#38), put-tags-memo (dfd771dd2c.a1 #26/#30/#38):
            // numeric, Currency, and Date values format via VariantChangeTypeEx under the session LCID.
            NativeVariant source = incoming;
            using OwnedVariant? converted = OwnedVariant.ChangeType(&source, VarType.Bstr, lcid, 0, out int hr);
            if (converted is null || hr != 0)
            {
                return Open(MutationOpen.ConversionNotRecorded);
            }
            ReadOnlySpan<char> units = Bstrs.Chars(converted.Pointer->Pointer);
            if (column.TypeCode == NativeTypes.Text && units.Length > column.Length / 2)
            {
                return new ConversionResult(default, new MutationError(MutationError.FieldTooSmall, MutationErrorSource.Field));
            }
            text = new string(units);
        }
        else
        {
            // A number put into a Text field on non-DAO routes stays named until probed.
            return Open(MutationOpen.ConversionNotRecorded);
        }
        return new ConversionResult(new NativeValue(NativeKind.Text) { Text = text });
    }

    private static ConversionResult Guid(in NativeVariant incoming, bool allowDaoConversions)
    {
        // A GUID accepts only the braced text form; unbraced text, I4, and a 16-byte array are refused 3421
        // (qualified.md R-FMT-2 Dates / GUID, r-q-fmt-sort/scalar-bounds-accdb,
        // evidence/r-q53-conv-abspos-subq-loc/conv-dao-scalars-accdb, conv-dao-scalars-mdb calls 573, 579, 585).
        if (incoming.Type != VarType.Bstr)
        {
            if (allowDaoConversions && incoming.Type == VarType.I4)
            {
                return new ConversionResult(default, new MutationError(MutationError.Conversion, MutationErrorSource.Field));
            }
            return Open(MutationOpen.ConversionNotRecorded);
        }
        ReadOnlySpan<char> text = Bstrs.Chars(incoming.Pointer);
        if (text.Length >= 8 && text.StartsWith("{guid ", StringComparison.OrdinalIgnoreCase) && text[^1] == '}')
        {
            text = text[6..^1].Trim();
        }
        if (text.Length != 38 || text[0] != '{' || text[^1] != '}' || !System.Guid.TryParseExact(text, "B", out Guid parsed))
        {
            return new ConversionResult(default, new MutationError(MutationError.Conversion, MutationErrorSource.Field));
        }
        return new ConversionResult(new NativeValue(NativeKind.Guid) { Bytes = parsed.ToByteArray() });
    }

    private static ConversionResult ExtendedDateTime(in NativeVariant incoming, ExtendedDateTimeWriteMode mode, bool adoOleDbDateTime2Timestamp = false)
    {
        // evidence/r-q49-dt2-draftprops/dt2-ado-addnew-edit-accdb (312634245f.a2 steps 58/98, p46 row ID=3, p47 row ID=13):
        // ACE OLE DB writes VT_DATE puts on DATETIME2 (adDBTimeStamp=135) as a raw 16-byte DBTIMESTAMP struct
        // (year, month, day, hour, minute, second as LE uint16 + uint32 fraction=0) followed by 26 zero pad bytes (42 bytes).
        if (adoOleDbDateTime2Timestamp && incoming.Type == VarType.Date)
        {
            if (!ExtendedDateTimeCodec.TryFromOleDate(incoming.Double, out ExtendedDateTimeValue dt2))
            {
                return new ConversionResult(default, new MutationError(MutationError.ExtendedDateTimeInvalid, MutationErrorSource.Field));
            }
            dt2.ToComponents(out int year, out int month, out int day, out int hour, out int minute, out int second, out _);
            byte[] raw = new byte[ExtendedDateTimeCodec.PayloadBytes];
            BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(0, 2), (ushort)year);
            BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(2, 2), (ushort)month);
            BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(4, 2), (ushort)day);
            BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(6, 2), (ushort)hour);
            BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(8, 2), (ushort)minute);
            BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(10, 2), (ushort)second);
            return new ConversionResult(new NativeValue(NativeKind.ExtendedDateTime) { Bytes = raw });
        }

        // evidence/r-q49-dt2-draftprops/dt2-dao-createfield-addnew-accdb, dt2-update-invalid-accdb,
        // evidence/r-q-fmt-sort/dt2-ticks-accdb: accepts ISO/date/time text and OLE VT_DATE; refuses invalid text,
        // year 0, year >= 10000, empty string, and plain numbers with ExtendedDateTimeInvalid (0x800A000D).
        ExtendedDateTimeValue parsed;
        if (incoming.Type == VarType.Bstr)
        {
            if (!ExtendedDateTimeCodec.TryParseText(Bstrs.Chars(incoming.Pointer), out parsed))
            {
                return new ConversionResult(default, new MutationError(MutationError.ExtendedDateTimeInvalid, MutationErrorSource.Field));
            }
        }
        else if (incoming.Type == VarType.Date)
        {
            if (!ExtendedDateTimeCodec.TryFromOleDate(incoming.Double, out parsed))
            {
                return new ConversionResult(default, new MutationError(MutationError.ExtendedDateTimeInvalid, MutationErrorSource.Field));
            }
        }
        else
        {
            return new ConversionResult(default, new MutationError(MutationError.ExtendedDateTimeInvalid, MutationErrorSource.Field));
        }
        return new ConversionResult(new NativeValue(NativeKind.ExtendedDateTime) { Bytes = ExtendedDateTimeCodec.Encode(parsed, mode) });
    }

    private static ConversionResult Open(MutationOpen open) => new(default, null, open);
}
