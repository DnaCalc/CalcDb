using CalcDb.Com.Com;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Com.Dao;

/// <summary>
/// Shared DAO field value codec used by <see cref="RecordsetObject"/>, <see cref="SelectRecordsetObject"/>,
/// <see cref="FieldObject"/>, <see cref="SelectFieldObject"/>, and <see cref="DaoGetRowsBuffer"/> (v1.3.1 Perf-4).
/// Encapsulates single-copy BSTR decoding from encoded field bytes, inline 16-byte <c>VT_DECIMAL</c> results via
/// <see cref="CallResult.OfInlineScalar"/>, and zero-overhead scalar variant clearing.
/// </summary>
internal static unsafe class DaoFieldValueCodec
{
    /// <summary>Extracts an owned <see cref="NativeVariant"/> from a successful <see cref="CallResult"/> without allocating an <see cref="OwnedVariant"/> per cell.</summary>
    public static NativeVariant TakeCell(CallResult cell)
    {
        if (cell.Value is { } owned)
        {
            NativeVariant raw = default;
            owned.TransferTo(&raw);
            owned.Dispose();
            return raw;
        }
        return cell.Scalar;
    }

    /// <summary>
    /// Clear a staged <see cref="NativeVariant"/> and release any unmanaged payload it owns.
    /// Non-owning scalars (including inline 16-byte <c>VT_DECIMAL</c>) clear without P/Invoke.
    /// </summary>
    public static void ClearVariant(ref NativeVariant v)
    {
        VarType vt = (VarType)v.Vt;
        if (vt == VarType.Empty)
        {
            return;
        }
        if (vt is VarType.Null or VarType.Bool or VarType.UI1 or VarType.I2 or VarType.I4 or VarType.I8
            or VarType.Currency or VarType.R4 or VarType.R8 or VarType.Date or VarType.Decimal or VarType.Error)
        {
            v = default;
            return;
        }
        if (vt == VarType.Bstr)
        {
            nint bstr = v.Pointer;
            v = default;
            if (bstr != 0)
            {
                Bstrs.Free(bstr);
            }
            return;
        }
        NativeVariant copy = v;
        v = default;
        OleAut.VariantClear(&copy);
    }

    /// <summary>Single-copy BSTR decode directly from encoded page bytes for Text/Memo columns (D-STRING-1, Perf-4).</summary>
    public static CallResult ReadStoredValue(
        IRecordCursor cursor,
        ColumnDescriptor column,
        RecordsetObject? recordset = null,
        bool fromCollect = false,
        bool fromGetRows = false)
    {
        if (column.TypeCode is NativeTypes.Text or NativeTypes.Memo)
        {
            TextFieldRead text = cursor.ReadText(column);
            if (text.HasText)
            {
                return CallResult.OfOwnedBstr(Bstrs.FromUnits(text.Shape.Units, text, static (dest, t) => t.DecodeInto(dest)));
            }
            return Published(text.Result, column, recordset, fromCollect, fromGetRows);
        }
        return Published(cursor.Read(column), column, recordset, fromCollect, fromGetRows);
    }

    /// <summary>The published COM result of a native table/edit-frame field read that is not borrowed text.</summary>
    public static CallResult Published(
        FieldResult read,
        ColumnDescriptor column,
        RecordsetObject? recordset = null,
        bool fromCollect = false,
        bool fromGetRows = false)
    {
        if (read.Failure == CursorFailure.NoCurrentRecord)
        {
            // evidence/r-q109-ready-gate/sort-memo-indexing-and-collation-corners-accdb-mdb (88d96758fb.a1 calls 80, 161, 268),
            // evidence/r-q127-dao-ado-cursor/dao-collect-get-accdb, dao-collect-get-mdb:
            // Recordset.Collect read failures report "DAO.Recordset" without IErrorInfo,
            // whereas Field.Value fails from "DAO.Field" with IErrorInfo.
            return DaoChunkReader.ReadFailure(3021, DaoErrors.NoCurrentRecord, fromCollect);
        }
        if (read.Failure == CursorFailure.DeletedRecord)
        {
            // evidence/r-q127-dao-ado-cursor/dao-collect-put-edit-accdb, dao-collect-put-edit-mdb (calls 214, 245):
            // self-deleted Table (1) and sibling-deleted Table/Dynaset Collect read fails 3167 from "DAO.Recordset" without IErrorInfo.
            return DaoChunkReader.ReadFailure(3167, DaoErrors.RecordDeleted, fromCollect);
        }
        if (!read.Succeeded)
        {
            return CallResult.Fail(Failure.NotImplemented($"Field.Value when the row cannot be read: {read.Failure} {read.Detail}"));
        }
        if (read.Value.Kind == NativeKind.CalculatedError)
        {
            return DaoChunkReader.ReadCalculatedError((int)read.Value.Integer, fromCollect);
        }
        if (Scalar(read.Value) is { } scalar)
        {
            return scalar;
        }
        if (read.Value.Kind == NativeKind.Decimal)
        {
            if (DecimalRefusal(read.Value.Decimal, column, fromCollect) is { } refused)
            {
                return refused;
            }
            return CallResult.OfInlineScalar(OwnedVariant.DecimalCell(
                new DecimalValue(read.Value.Scale, read.Value.Decimal.Negative, read.Value.Decimal.High32, read.Value.Decimal.Low64)));
        }
        if (read.Value.Kind == NativeKind.ExtendedDateTime
            && read.Value.Bytes is { Length: ExtendedDateTimeCodec.PayloadBytes } dt2Bytes
            && !ExtendedDateTimeCodec.TryDecode(dt2Bytes, out _))
        {
            // evidence/r-q87-ready-gate/dao-readback-corrupt-dt2-and-indexed-ado-dt2-accdb (1f7121b281.a1 #251, #340, #355):
            // reading a non-ASCII 42-byte raw DBTIMESTAMP payload via DAO Table-type (type 1) Field.Value on ACCDB
            // returns a null-pointer VT_BSTR with zero DBEngine.Errors.
            if (!fromCollect && !fromGetRows && recordset is { RecordsetType: 1, Database.Profile.IsAce: true })
            {
                return CallResult.Of(OwnedVariant.NullBstr());
            }
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.DaoNonAsciiDateTime2Read",
                "Reading a non-ASCII 42-byte ExtendedDateTime payload via this DAO Recordset path is not recorded"));
        }
        return ProjectOwned(read.Value) is { } value
            ? value
            : CallResult.Fail(Failure.NotImplemented($"Field.Value of a {read.Value.Kind} value"));
    }

    /// <summary>
    /// Direct base-column read from a positioned <see cref="RowReader"/> with exact <see cref="SelectFieldObject.ReadValue"/>
    /// semantics (used by zero-copy <c>PageCache.ReadView</c> lazy unordered snapshots after intervening writes, and by
    /// single-copy <c>ReadText</c> decoding in <see cref="SelectRecordsetObject"/>).
    /// </summary>
    public static CallResult ReadSelectBaseColumnFromReader(
        RowReader reader,
        ColumnDescriptor column,
        ResultColumn readColumn,
        SelectRecordsetObject recordset,
        bool fromCollect,
        bool fromGetRows)
    {
        if (column.TypeCode is NativeTypes.Text or NativeTypes.Memo)
        {
            TextFieldRead text = reader.ReadText(column);
            if (text.HasText)
            {
                return CallResult.OfOwnedBstr(Bstrs.FromUnits(text.Shape.Units, text, static (dest, t) => t.DecodeInto(dest)));
            }
            return PublishSelectBaseFieldResult(text.Result, column, readColumn, recordset, fromCollect, fromGetRows);
        }
        return PublishSelectBaseFieldResult(reader.Read(column), column, readColumn, recordset, fromCollect, fromGetRows);
    }

    /// <summary>
    /// Zero-<see cref="CallResult"/> direct base-column decoder for <see cref="SelectRecordsetObject"/> bulk
    /// <c>GetRows</c> hot loops (W-08 / II-15): writes common scalar and Text/Memo cells directly into
    /// <paramref name="cell"/> without constructing <see cref="CallResult"/> / <see cref="OwnedVariant"/> wrappers,
    /// falling back to <see cref="PublishSelectBaseFieldResult"/> for rare types and every failure path.
    /// </summary>
    public static bool TryReadSelectBaseColumnDirect(
        RowReader reader,
        ColumnDescriptor column,
        ResultColumn readColumn,
        SelectRecordsetObject recordset,
        out NativeVariant cell,
        out CallResult error)
    {
        byte tc = column.TypeCode;
        if (tc is NativeTypes.Text or NativeTypes.Memo)
        {
            TextFieldRead text = reader.ReadText(column);
            if (text.HasText)
            {
                cell = new NativeVariant
                {
                    Vt = (ushort)VarType.Bstr,
                    Pointer = Bstrs.FromUnits(text.Shape.Units, text, static (dest, t) => t.DecodeInto(dest)),
                };
                error = default;
                return true;
            }
            FieldResult textRes = text.Result;
            if (textRes.Succeeded && textRes.Value.Kind == NativeKind.Null)
            {
                cell = new NativeVariant { Vt = (ushort)VarType.Null };
                error = default;
                return true;
            }
            return PublishDirectFallback(textRes, column, readColumn, recordset, out cell, out error);
        }

        FieldResult read = reader.Read(column);
        if (read.Succeeded)
        {
            NativeValue v = read.Value;
            switch (v.Kind)
            {
                case NativeKind.Null:
                    cell = new NativeVariant { Vt = (ushort)VarType.Null };
                    error = default;
                    return true;
                case NativeKind.Long:
                    cell = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)(int)v.Integer };
                    error = default;
                    return true;
                case NativeKind.Double:
                    cell = new NativeVariant { Vt = (ushort)VarType.R8, Int64 = (long)v.Bits };
                    error = default;
                    return true;
                case NativeKind.Currency:
                    cell = new NativeVariant { Vt = (ushort)VarType.Currency, Int64 = v.Integer };
                    error = default;
                    return true;
                case NativeKind.DateTime:
                    cell = new NativeVariant { Vt = (ushort)VarType.Date, Int64 = (long)v.Bits };
                    error = default;
                    return true;
                case NativeKind.Boolean:
                    cell = new NativeVariant { Vt = (ushort)VarType.Bool, Int64 = v.Boolean ? 0xFFFF : 0 };
                    error = default;
                    return true;
                case NativeKind.Integer:
                    cell = new NativeVariant { Vt = (ushort)VarType.I2, Int64 = (ushort)(short)v.Integer };
                    error = default;
                    return true;
                case NativeKind.Byte:
                    cell = new NativeVariant { Vt = (ushort)VarType.UI1, Int64 = (byte)v.Integer };
                    error = default;
                    return true;
                case NativeKind.Single:
                    cell = new NativeVariant { Vt = (ushort)VarType.R4, Int64 = (uint)v.Bits };
                    error = default;
                    return true;
                case NativeKind.BigInt:
                    cell = new NativeVariant { Vt = (ushort)VarType.I8, Int64 = v.Integer };
                    error = default;
                    return true;
            }
        }
        return PublishDirectFallback(read, column, readColumn, recordset, out cell, out error);
    }

    private static bool PublishDirectFallback(
        FieldResult read,
        ColumnDescriptor column,
        ResultColumn readColumn,
        SelectRecordsetObject recordset,
        out NativeVariant cell,
        out CallResult error)
    {
        CallResult result = PublishSelectBaseFieldResult(read, column, readColumn, recordset, fromCollect: false, fromGetRows: true);
        if (result.Failure is not null)
        {
            cell = default;
            error = result;
            return false;
        }
        cell = TakeCell(result);
        error = default;
        return true;
    }

    private static CallResult PublishSelectBaseFieldResult(
        FieldResult read,
        ColumnDescriptor column,
        ResultColumn readColumn,
        SelectRecordsetObject recordset,
        bool fromCollect,
        bool fromGetRows)
    {
        if (read.Failure == CursorFailure.NoCurrentRecord)
        {
            return DaoChunkReader.ReadFailure(3021, DaoErrors.NoCurrentRecord, fromCollect);
        }
        if (read.Failure == CursorFailure.DeletedRecord)
        {
            if (recordset.RecordsetType != 2)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.SelectDeletedRowCursorType", $"Field.Value on a deleted row of a type {recordset.RecordsetType} SELECT recordset (not recorded)"));
            }
            // evidence/r-q127-dao-ado-cursor/dao-collect-put-edit-accdb, dao-collect-put-edit-mdb (calls 233, 234):
            // sibling-deleted SELECT dynaset Collect read fails 3167 from "DAO.Recordset" without IErrorInfo.
            return DaoChunkReader.ReadFailure(3167, DaoErrors.RecordDeleted, fromCollect);
        }
        if (!read.Succeeded)
        {
            return CallResult.Fail(Failure.NotImplemented($"Field.Value when the row cannot be read: {read.Failure} {read.Detail}"));
        }
        NativeValue v = read.Value;
        if (v.Kind == NativeKind.CalculatedError)
        {
            // evidence/r-q127-dao-ado-cursor/dao-collect-put-edit-accdb (call 283):
            // ACCDB calculated 10/0 Collect read fails 11 ("Division by zero") from "DAO.Recordset" without IErrorInfo.
            return DaoChunkReader.ReadCalculatedError((int)v.Integer, fromCollect);
        }
        if (Scalar(v) is { } scalar)
        {
            return scalar;
        }
        if (v.Kind == NativeKind.Decimal)
        {
            if (column.CalculatedResultType is null && column.NumericPrecision > 28)
            {
                if (column.NumericPrecision == 38)
                {
                    if (recordset.RecordsetType is not (2 or 4 or 8))
                    {
                        return CallResult.Fail(Failure.NotModelled(
                            fromCollect ? "NotModelled.CollectDecimal38" : "NotModelled.SelectDecimal38CursorType",
                            $"{(fromCollect ? "Recordset.Collect" : "Field.Value")} of a precision-38 Decimal column on a type {recordset.RecordsetType} SELECT recordset (only dynaset 2, snapshot 4 and forward-only 8 are recorded)"));
                    }
                    return fromCollect
                        ? CallResult.Fail(Failure.Dao(3000, "DAO.Recordset", DaoErrors.DecimalPrecision38))
                        : FieldFailure(3000, DaoErrors.DecimalPrecision38);
                }
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.FieldType",
                    $"reading bare Decimal column '{column.Name}' of precision {column.NumericPrecision} > 28"));
            }
            if (!v.Decimal.FitsAutomation)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.FieldType",
                    $"field {column.Name} gives a Decimal value beyond VT_DECIMAL ({v.Decimal.Magnitude} at scale {v.Decimal.Scale})"));
            }
            return CallResult.OfInlineScalar(OwnedVariant.DecimalCell(
                new DecimalValue(v.Scale, v.Decimal.Negative, v.Decimal.High32, v.Decimal.Low64)));
        }
        if (v.Kind == NativeKind.Guid && v.Bytes is { Length: 16 } guidBytes)
        {
            return CallResult.OfOwnedBstr(AllocBstr("{guid " + new Guid(guidBytes).ToString("B").ToUpperInvariant() + "}"));
        }
        if (v.Kind == NativeKind.ExtendedDateTime)
        {
            if (v.Bytes is { Length: ExtendedDateTimeCodec.PayloadBytes } dt2Bytes)
            {
                if (ExtendedDateTimeCodec.TryDecode(dt2Bytes, out ExtendedDateTimeValue dt2))
                {
                    return CallResult.OfOwnedBstr(AllocBstr(dt2.FormatDao()));
                }
                if (!fromCollect
                    && !fromGetRows
                    && !recordset.IsMdb
                    && recordset.RecordsetType is 2 or 4
                    && readColumn.Origin == ColumnOrigin.BaseColumn)
                {
                    return CallResult.Of(OwnedVariant.NullBstr());
                }
                string route = fromCollect ? "Recordset.Collect" : fromGetRows ? "Recordset.GetRows" : "Field.Value";
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.DaoNonAsciiDateTime2Read",
                    $"{route} of a non-ASCII 42-byte ExtendedDateTime payload on {(recordset.IsMdb ? "MDB" : "ACCDB")} type {recordset.RecordsetType} SELECT recordset is not recorded"));
            }
            return CallResult.OfScalar(VarType.Null, 0);
        }
        if (v.Kind is NativeKind.Binary or NativeKind.LongBinary)
        {
            if (recordset.RecordsetType is not (2 or 4 or 8))
            {
                return CallResult.Fail(Failure.NotModelled(
                    fromCollect ? "NotModelled.CollectByteArray" : "NotModelled.SelectByteArrayCursorType",
                    $"{(fromCollect ? "Recordset.Collect" : "Field.Value")} of a Binary or OLE column ({readColumn.Name}) on a type {recordset.RecordsetType} SELECT recordset (not recorded)"));
            }
            if (v.Bytes is null)
            {
                return CallResult.OfScalar(VarType.Null, 0);
            }
            if (!recordset.IsMdb
                && recordset.RecordsetType == 4
                && column.TypeCode == NativeTypes.Ole
                && v.Bytes.Length == 0)
            {
                return CallResult.Of(OwnedVariant.TakeArray(0, VarType.UI1));
            }
            nint array = SafeArrays.Create(VarType.UI1, (0, v.Bytes.Length));
            if (v.Bytes.Length > 0)
            {
                v.Bytes.CopyTo(new Span<byte>(SafeArrays.ElementPointer(array, 0), v.Bytes.Length));
            }
            return CallResult.Of(OwnedVariant.TakeArray(array, VarType.UI1));
        }
        if (v.Kind == NativeKind.Text && v.Text is { } textValue)
        {
            return CallResult.OfOwnedBstr(AllocBstr(textValue));
        }
        return CallResult.Fail(Failure.NotImplemented($"Field.Value of a {v.Kind} value"));
    }

    /// <summary>
    /// The COM result of a SQL-evaluated <see cref="NativeVariant"/> (result cell or QueryDef parameter):
    /// scalars and 16-byte <c>VT_DECIMAL</c> go inline via <see cref="CallResult.OfScalar"/> /
    /// <see cref="CallResult.OfInlineScalar"/> (zero <see cref="OwnedVariant"/> allocation); BSTRs copy once via
    /// <see cref="CallResult.OfOwnedBstr"/>; 1D byte arrays copy cleanly.
    /// </summary>
    public static CallResult FromSqlVariant(NativeVariant value, string member) => (VarType)value.Vt switch
    {
        VarType.Bstr => CallResult.OfOwnedBstr(Bstrs.FromUnits(Bstrs.Chars(value.Pointer).Length, value.Pointer, static (dest, source) => Bstrs.Chars(source).CopyTo(dest))),
        VarType.Array | VarType.UI1 => CopyByteArray(value.Pointer, member),
        VarType.Decimal => CallResult.OfInlineScalar(value),
        VarType.Empty or VarType.Null or VarType.Bool or VarType.UI1 or VarType.I2 or VarType.I4 or VarType.I8 or VarType.Currency or VarType.R4 or VarType.R8 or VarType.Date => CallResult.OfScalar((VarType)value.Vt, value.Int64),
        var other => CallResult.Fail(Failure.NotImplemented($"{member} of a {other} value")),
    };

    private static CallResult? Scalar(NativeValue v) => v.Kind switch
    {
        NativeKind.Null => CallResult.OfScalar(VarType.Null, 0),
        NativeKind.Boolean => CallResult.OfScalar(VarType.Bool, v.Boolean ? 0xFFFF : 0),
        NativeKind.Byte => CallResult.OfScalar(VarType.UI1, (byte)v.Integer),
        NativeKind.Integer => CallResult.OfScalar(VarType.I2, (ushort)(short)v.Integer),
        NativeKind.Long => CallResult.OfScalar(VarType.I4, (uint)(int)v.Integer),
        NativeKind.BigInt => CallResult.OfScalar(VarType.I8, v.Integer),
        NativeKind.Currency => CallResult.OfScalar(VarType.Currency, v.Integer),
        NativeKind.Single => CallResult.OfScalar(VarType.R4, (uint)v.Bits),
        NativeKind.Double => CallResult.OfScalar(VarType.R8, (long)v.Bits),
        NativeKind.DateTime => CallResult.OfScalar(VarType.Date, (long)v.Bits),
        _ => null,
    };

    private static CallResult? ProjectOwned(NativeValue v) => v.Kind switch
    {
        NativeKind.Binary or NativeKind.LongBinary => v.Bytes is { Length: > 0 } bytes
            ? CallResult.Of(ByteArray(bytes))
            : CallResult.OfScalar(VarType.Null, 0),
        NativeKind.Guid => CallResult.OfOwnedBstr(AllocBstr("{guid " + new Guid(v.Bytes!).ToString("B").ToUpperInvariant() + "}")),
        NativeKind.ExtendedDateTime when v.Bytes is { Length: ExtendedDateTimeCodec.PayloadBytes } bytes && ExtendedDateTimeCodec.TryDecode(bytes, out ExtendedDateTimeValue dt2) =>
            CallResult.OfOwnedBstr(AllocBstr(dt2.FormatDao())),
        NativeKind.Text when v.Text is { } text => CallResult.OfOwnedBstr(AllocBstr(text)),
        _ => null,
    };

    private static CallResult? DecimalRefusal(NativeDecimal value, ColumnDescriptor column, bool fromCollect)
    {
        if (column.CalculatedResultType is null && column.NumericPrecision > 28)
        {
            if (column.NumericPrecision == 38)
            {
                return DaoChunkReader.ReadFailure(3000, DaoErrors.DecimalPrecision38, fromCollect);
            }
            return CallResult.Fail(Failure.NotImplemented($"Field.Value of a Decimal column of precision {column.NumericPrecision} (not observed)"));
        }
        return value.FitsAutomation ? null : CallResult.Fail(Failure.NotImplemented($"Field.Value of a Decimal beyond VT_DECIMAL ({value.Magnitude} at scale {value.Scale})"));
    }

    private static CallResult CopyByteArray(nint source, string member)
    {
        if (source == 0)
        {
            return CallResult.Of(OwnedVariant.TakeArray(0, VarType.UI1));
        }
        (int Lower, int Count)[] shape = SafeArrays.Shape(source);
        if (shape.Length != 1 || shape[0].Lower != 0 || shape[0].Count < 0)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.SqlByteArrayShape", $"{member} of a {shape.Length}D VT_ARRAY|VT_UI1 (not recorded)"));
        }
        int length = shape[0].Count;
        nint copy = SafeArrays.Create(VarType.UI1, (0, length));
        if (length > 0)
        {
            new ReadOnlySpan<byte>(SafeArrays.ElementPointer(source, 0), length)
                .CopyTo(new Span<byte>(SafeArrays.ElementPointer(copy, 0), length));
        }
        return CallResult.Of(OwnedVariant.TakeArray(copy, VarType.UI1));
    }

    internal static OwnedVariant ByteArray(byte[] bytes)
    {
        nint array = SafeArrays.Create(VarType.UI1, (0, bytes.Length));
        bytes.CopyTo(new Span<byte>(SafeArrays.ElementPointer(array, 0), bytes.Length));
        return OwnedVariant.TakeArray(array, VarType.UI1);
    }

    private static nint AllocBstr(string text) =>
        Bstrs.FromUnits(text.Length, text, static (dest, s) => s.AsSpan().CopyTo(dest));

    private static CallResult FieldFailure(int number, string description) =>
        CallResult.Fail(Failure.Dao(number, "DAO.Field", description) with { PublishesErrorInfo = true });
}
