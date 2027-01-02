using CalcDb.Com.Com;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Values;

namespace CalcDb.Com.Dao;

/// <summary>
/// Shared DAO chunked row/recordset read and <c>Recordset.Collect</c> field-read/write helpers unifying behavior
/// across <see cref="RecordsetObject"/>, <see cref="SelectRecordsetObject"/>, and <see cref="IdentityRecordsetObject"/>
/// (W-08 / W-09 / R-DAO-1 / R-CURSOR-1; sealed in <c>evidence/r-q127-dao-ado-cursor/dao-collect-get-accdb</c>,
/// <c>evidence/r-q127-dao-ado-cursor/dao-collect-get-mdb</c>,
/// <c>evidence/r-q127-dao-ado-cursor/dao-collect-put-edit-accdb</c>, and
/// <c>evidence/r-q127-dao-ado-cursor/dao-collect-put-edit-mdb</c>).
/// </summary>
internal static unsafe class DaoChunkReader
{
    /// <summary>
    /// Resolve a <c>Recordset.Collect(Item)</c> index after the closed-recordset check:
    /// <c>VT_DISPATCH</c>/<c>VT_UNKNOWN</c> fails DAO <c>3421</c> from <c>DAO.Fields</c> without <c>IErrorInfo</c>;
    /// missing/out-of-range/Null/Empty/Missing/numeric-BSTR/<c>True</c> fails DAO <c>3265</c> from <c>DAO.Fields</c>
    /// without <c>IErrorInfo</c>; numeric scalars convert via <see cref="CollectionLookup.Find"/> (banker's rounding,
    /// e.g. <c>R8(1.6) -&gt; 2</c>).
    /// </summary>
    public static bool TryResolveCollectOrdinal(
        nint item,
        CollectionNames names,
        out int ordinal,
        out CallResult error)
    {
        int? found = CollectionLookup.Find(item, names, out bool objectIndex);
        if (objectIndex)
        {
            ordinal = -1;
            error = CallResult.Fail(Failure.Dao(3421, "DAO.Fields", DaoErrors.ConversionError));
            return false;
        }
        if (found is not int index)
        {
            ordinal = -1;
            error = CallResult.Fail(Failure.Dao(3265, "DAO.Fields", DaoErrors.ItemNotFound));
            return false;
        }
        ordinal = index;
        error = default;
        return true;
    }

    /// <summary>
    /// Resolve a <c>Recordset.Collect(Item)</c> index on <see cref="IdentityRecordsetObject"/> before checking EOF
    /// (<c>evidence/r-q127-dao-ado-cursor/dao-collect-get-accdb</c> calls 347..359,
    /// <c>evidence/r-q127-dao-ado-cursor/dao-collect-get-mdb</c> calls 347..359).
    /// </summary>
    public static bool TryResolveIdentityCollectOrdinal(
        nint item,
        IdentityRecordsetObject recordset,
        out CallResult error)
    {
        int? found = recordset.FindField(item, out bool objectIndex);
        if (objectIndex)
        {
            error = CallResult.Fail(Failure.NotModelled(
                "NotModelled.IdentityCollectIndexType",
                "Collect(VT_DISPATCH) on SELECT @@IDENTITY recordset (not recorded in r-q127 calls 347..359)"));
            return false;
        }
        if (found != 0)
        {
            error = CallResult.Fail(Failure.Dao(3265, "DAO.Fields", DaoErrors.ItemNotFound));
            return false;
        }
        error = default;
        return true;
    }

    /// <summary>
    /// Unified DAO field-read failure channel: <c>Recordset.Collect</c> read failures ALWAYS report source
    /// <c>DAO.Recordset</c> without <c>IErrorInfo</c>, whereas <c>Field.Value</c> reports source <c>DAO.Field</c>
    /// with <c>IErrorInfo</c>.
    /// </summary>
    public static CallResult ReadFailure(int number, string description, bool fromCollect) =>
        fromCollect
            ? CallResult.Fail(Failure.Dao(number, "DAO.Recordset", description))
            : CallResult.Fail(Failure.Dao(number, "DAO.Field", description) with { PublishesErrorInfo = true });

    /// <summary>
    /// Publish a stored/calculated expression runtime error (<c>6</c> Overflow, <c>11</c> Division by zero,
    /// <c>13</c> Type mismatch) through the unified <c>Collect</c> vs <c>Field.Value</c> error-source policy.
    /// </summary>
    public static CallResult ReadCalculatedError(int number, bool fromCollect) => number switch
    {
        6 => ReadFailure(6, "Overflow", fromCollect),
        11 => ReadFailure(11, "Division by zero", fromCollect),
        13 => ReadFailure(13, "Type mismatch", fromCollect),
        _ => CallResult.Fail(Failure.NotModelled("NotModelled.CalculatedError", $"calculated error {number} is not recorded")),
    };

    /// <summary>
    /// Unified <c>Recordset.Collect</c> write failure channel: ALL <c>Collect</c> write failures (except Missing
    /// <c>0x80020004</c>) report source <c>DAO.Field</c> without <c>IErrorInfo</c>.
    /// </summary>
    public static CallResult CollectPutFailure(int number, string description) =>
        CallResult.Fail(Failure.Dao(number, "DAO.Field", description));

    /// <summary>
    /// Missing argument (<c>VT_ERROR DISP_E_PARAMNOTFOUND</c>) on <c>Collect</c> put or <c>Field.Value</c> put:
    /// returns <c>0x80020004</c> with empty EXCEPINFO strings, no <c>IErrorInfo</c>, and untouched <c>DBEngine.Errors</c>.
    /// </summary>
    public static CallResult MissingPutFailure() =>
        CallResult.Fail(new Failure(FailureKind.Ado, MutationError.MissingArgument, "", "", null, 0) { NullExcepStrings = true });

    /// <summary>
    /// Shared <c>Collect(Item) = value</c> assignment pipeline for table-opened (<see cref="RecordsetObject"/>) and
    /// SELECT (<see cref="SelectRecordsetObject"/>) recordsets:
    /// <list type="number">
    /// <item>Read-only recordset check: <c>dbOpenTable + dbReadOnly</c> fails <c>3020</c>; <c>dbOpenDynaset + dbReadOnly</c>,
    /// <c>dbOpenSnapshot</c>, <c>dbOpenForwardOnly</c>, and non-updatable/aggregate SELECTs fail <c>3027</c>.</item>
    /// <item>Missing value fails <c>0x80020004</c> empty EXCEPINFO.</item>
    /// <item>When no <c>Edit</c>/<c>AddNew</c> is active: base-column value coercion (<c>3421</c>) is checked
    /// <b>before</b> no-edit (<c>3020</c>).</item>
    /// <item>During <c>Edit</c>/<c>AddNew</c>: expression columns, calculated columns, and <c>AutoNumber</c> during
    /// <c>Edit</c> fail <c>3164</c>; <c>Decimal(38, 0)</c> puts are accepted; <c>ValidationRule</c> (<c>3316</c>)
    /// is deferred to <c>Update()</c> unless <c>ValidateOnSet</c> is enabled; <c>FieldTooSmall</c> (<c>3163</c>) and
    /// <c>Conversion</c> (<c>3421</c>) report <c>DAO.Field</c> without <c>IErrorInfo</c>.</item>
    /// </list>
    /// </summary>
    public static CallResult AssignCollectColumn(
        EditFrame? frame,
        ColumnDescriptor? column,
        bool isExpressionColumn,
        bool isReadOnlyRecordset,
        bool isTableType,
        nint value,
        uint lcid,
        ExtendedDateTimeWriteMode dt2Mode,
        string refusalPrefix,
        Action? onExplicitAutoNumber = null,
        Action<ColumnDescriptor, NativeVariant>? onAssigned = null)
    {
        if (isReadOnlyRecordset)
        {
            return isTableType
                ? CollectPutFailure(MutationError.NoEdit, "Update or CancelUpdate without AddNew or Edit.")
                : CollectPutFailure(MutationError.ReadOnly, "Cannot update. Database or object is read-only.");
        }
        if (value == 0)
        {
            return MissingPutFailure();
        }
        NativeVariant incoming = ByRefValues.Dereference(Args.Cell(value));
        if (TypedCall.IsMissing(&incoming))
        {
            return MissingPutFailure();
        }
        if (frame is null || frame.Mode == EditMode.None)
        {
            // evidence/r-q127-dao-ado-cursor/dao-collect-put-edit-accdb, dao-collect-put-edit-mdb
            // (calls 54, 97, 140): value coercion failure (3421) precedes no-Edit (3020) when assigning via Collect.
            if (!isExpressionColumn
                && column is not null
                && column.TypeCode != NativeTypes.Complex
                && column.CalculatedResultType is null
                && (column.ExtendedFlags & 0xC0) == 0)
            {
                ConversionResult probe;
                if (DaoLongValueChunks.TryWrapBinaryBstr(column, incoming, out OwnedVariant? probeWrapped))
                {
                    using (probeWrapped)
                    {
                        probe = AssignmentConversion.Convert(
                            *probeWrapped!.Pointer,
                            column,
                            lcid,
                            dt2Mode,
                            allowEmptyBstrBinaryNull: true,
                            allowDaoConversions: true);
                    }
                }
                else
                {
                    probe = AssignmentConversion.Convert(
                        incoming,
                        column,
                        lcid,
                        dt2Mode,
                        allowEmptyBstrBinaryNull: true,
                        allowDaoConversions: true);
                }
                if (probe.Error is { Number: MutationError.Conversion })
                {
                    return CollectPutFailure(MutationError.Conversion, DaoErrors.ConversionError);
                }
            }
            return CollectPutFailure(MutationError.NoEdit, "Update or CancelUpdate without AddNew or Edit.");
        }
        if (isExpressionColumn || column is null)
        {
            return CollectPutFailure(3164, DaoErrors.FieldCannotBeUpdated);
        }
        if (column.CalculatedResultType is not null || (column.ExtendedFlags & 0xC0) != 0)
        {
            return CollectPutFailure(3164, DaoErrors.FieldCannotBeUpdated);
        }
        if (column.TypeCode == NativeTypes.Complex)
        {
            return CallResult.Fail(Failure.NotModelled(
                refusalPrefix,
                $"Collect put on complex column {column.Name} during {frame.Mode} (not recorded)"));
        }
        if (frame.Mode == EditMode.Edit && column.IsAutoNumber)
        {
            return CollectPutFailure(3164, DaoErrors.FieldCannotBeUpdated);
        }
        EditOutcome outcome;
        if (DaoLongValueChunks.TryWrapBinaryBstr(column, incoming, out OwnedVariant? binaryWrapped))
        {
            using (binaryWrapped)
            {
                outcome = frame.Assign(column, *binaryWrapped!.Pointer, dt2Mode, allowEmptyBstrBinaryNull: true, allowDaoConversions: true);
            }
        }
        else
        {
            outcome = frame.Assign(column, incoming, dt2Mode, allowEmptyBstrBinaryNull: true, allowDaoConversions: true);
        }
        if (outcome.Succeeded)
        {
            if (frame.Mode == EditMode.AddNew && column.IsAutoNumber)
            {
                onExplicitAutoNumber?.Invoke();
            }
            onAssigned?.Invoke(column, incoming);
            return CallResult.Nothing;
        }
        if (outcome.Error is { Number: MutationError.MissingArgument })
        {
            return MissingPutFailure();
        }
        if (outcome.Error is { } err
            && err.Number is MutationError.FieldTooSmall
                or MutationError.Conversion
                or MutationError.ReadOnlyCalculatedField
                or MutationError.NoEdit
                or MutationError.ReadOnly)
        {
            return CollectPutFailure(err.Number, err.Describe());
        }
        return CallResult.Fail(Failure.NotModelled(
            refusalPrefix,
            $"Collect put failure during {frame.Mode} ({outcome.Error?.Number.ToString() ?? outcome.Detail ?? outcome.Open.ToString()}; not recorded)"));
    }

    /// <summary>
    /// Shared single-copy row-reader cell decode for <see cref="SelectRecordsetObject"/> appended/append-only rows
    /// (<c>ReadRowIdField</c>, <c>ReadAddedJoinField</c>), preserving the unified <c>fromCollect</c> error-source policy.
    /// </summary>
    public static CallResult ReadRowIdColumn(RowReader reader, ColumnDescriptor column, bool fromCollect)
    {
        if (column.TypeCode is NativeTypes.Text or NativeTypes.Memo)
        {
            TextFieldRead text = reader.ReadText(column);
            if (text.HasText)
            {
                return CallResult.OfOwnedBstr(Bstrs.FromUnits(text.Shape.Units, text, static (dest, t) => t.DecodeInto(dest)));
            }
            return DaoFieldValueCodec.Published(text.Result, column, recordset: null, fromCollect: fromCollect);
        }
        return DaoFieldValueCodec.Published(reader.Read(column), column, recordset: null, fromCollect: fromCollect);
    }

    /// <summary>
    /// Shared <c>GetRows([NumRows])</c> argument coercion across <see cref="RecordsetObject"/> and
    /// <see cref="SelectRecordsetObject"/>: omitted/Missing defaults to <c>1</c>, non-coercible fails <c>3421</c>,
    /// and <c>&lt;= 0</c> fails <c>3001</c> (both from <c>DAO.Recordset</c> without <c>IErrorInfo</c>).
    /// </summary>
    public static bool TryParseGetRowsCountArg(DaoObject caller, nint countArg, uint lcid, out int count, out CallResult error)
    {
        count = 1;
        error = default;
        if (countArg == 0)
        {
            return true;
        }
        NativeVariant countDeref = ByRefValues.Dereference(Args.Cell(countArg));
        if (TypedCall.IsMissing(&countDeref))
        {
            return true;
        }
        if (!OwnedVariant.TryChangeScalar(&countDeref, VarType.I4, lcid, out NativeVariant converted, out _))
        {
            error = caller.Fail(3421, DaoErrors.ConversionError);
            return false;
        }
        count = (int)converted.Int64;
        if (count <= 0)
        {
            error = caller.Fail(3001, DaoErrors.InvalidArgument);
            return false;
        }
        return true;
    }
}
