using System.Text;
using CalcDb.Com.Com;
using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Com.Ado;

/// <summary>
/// ADO <c>Recordset.GetRows</c> and <c>Recordset.GetString</c>
/// (evidence/r-str-ado-act/ado-bulk, evidence/r-fix-wire-ado/ado-bulk-elements,
/// evidence/r-str-ado-act/str-ado-read, evidence/r-wire/ado-getrows-tags).
/// </summary>
internal static unsafe class AdoBulk
{
    public static CallResult GetRows(RecordsetObject rs, ReadOnlySpan<nint> args)
    {
        if (!rs.IsOpen)
        {
            return rs.FailClosed();
        }
        if (rs.HasActiveChunkState)
        {
            return rs.FailChunkNavigation("GetRows");
        }
        if (rs.ConsumePendingForwardGetRowsZero() is { } pendingZeroFail)
        {
            return pendingZeroFail;
        }

        nint rowsArg = args.Length > 0 ? args[0] : 0;
        nint startArg = args.Length > 1 ? args[1] : 0;
        nint fieldsArg = args.Length > 2 ? args[2] : 0;

        int maxRows = -1;
        NativeVariant rowsDeref = rowsArg != 0 ? ByRefValues.Dereference(Args.Cell(rowsArg)) : default;
        if (rowsArg != 0 && !TypedCall.IsMissing(&rowsDeref) && (VarType)rowsDeref.Vt != VarType.Empty)
        {
            if (AdoArgs.Int32((nint)(&rowsDeref)) is not int r)
            {
                return rs.FailWrongType();
            }
            if (r == 0)
            {
                // evidence/r-oledb-odbc/fetch-batches (#27-33 ForwardOnly CacheSize=-1, #70-76 Keyset CacheSize=3),
                // evidence/r-q104-ready-gate/ado-odbc-fetch-batches-and-cursor-edges-accdb (9a5522abcf.a1 calls 42, 68, 103, 130),
                // evidence/r-q121-ado-field-props-and-binary-getrows/getrows-zero-and-edges-accdb (d04897bb98.a1),
                // getrows-zero-and-edges-mdb (95642c8ea4.a1):
                // GetRows(0) fails 0x800A0C93 (NotAllowedInContext) across ACCDB & Jet 4 MDB on live row, EOF, empty,
                // and BOF across server ForwardOnly (2,0,1 CacheSize 1; CacheSize -1 on live row only), server Keyset
                // (2,1,1 CacheSize 1, or CacheSize 3 on ACCDB; 2,1,3 CacheSize 1), server Static (2,3,1 CacheSize 1),
                // and client Static/Batch (3,3,1; 3,3,4 CacheSize 1).
                bool recordedZero = (!rs.IsClientCursor
                        && ((rs.CurrentCursorTypeValue == 0 && rs.CurrentLockTypeValue == 1
                                && (rs.CacheSizeValue == 1 || (rs.CacheSizeValue == -1 && !rs.IsAtBofOrEof)))
                            || (rs.CurrentCursorTypeValue == 1 && rs.CurrentLockTypeValue == 1
                                && (rs.CacheSizeValue == 1 || (!rs.IsMdb && rs.CacheSizeValue == 3)))
                            || (rs.CurrentCursorTypeValue == 1 && rs.CurrentLockTypeValue == 3 && rs.CacheSizeValue == 1)
                            || (rs.CurrentCursorTypeValue == 3 && rs.CurrentLockTypeValue == 1 && rs.CacheSizeValue == 1)))
                    || (rs.IsClientCursor
                        && rs.CurrentCursorTypeValue == 3
                        && rs.CurrentLockTypeValue is 1 or 4
                        && rs.CacheSizeValue == 1);
                if (!recordedZero)
                {
                    return CallResult.Fail(Failure.NotModelled(
                        "NotModelled.AdoGetRowsZero",
                        $"Recordset.GetRows(0) on isMdb={rs.IsMdb}, client={rs.IsClientCursor}, cursor=({rs.CurrentCursorTypeValue}, {rs.CurrentLockTypeValue}), CacheSize={rs.CacheSizeValue}, bofOrEof={rs.IsAtBofOrEof} is not recorded"));
                }
                rs.OnGetRowsZeroFailed();
                return rs.FailNotAllowedInContext();
            }
            if (r != -1 && r < 0)
            {
                return CallResult.Fail(Failure.NotImplemented($"Recordset.GetRows(Rows={r}) (not recorded)"));
            }
            maxRows = r;
        }

        if (!TryResolveStartIndex(rs, startArg, maxRows, out int startIndex, out CallResult? startFailure))
        {
            return startFailure!.Value;
        }

        if (!TryResolveFieldOrdinals(rs, fieldsArg, out int[]? colOrdinals, out CallResult? fieldsFailure))
        {
            return fieldsFailure!.Value;
        }

        // Base-table Binary (204) and OLE (205) GetRows across ACCDB and Jet 4 MDB
        // (evidence/r-q121-ado-field-props-and-binary-getrows/binary-getrows-alltypes-accdb 28879229d7.a1,
        // binary-getrows-alltypes-mdb 903d4e2167.a1, binary-getrows-items-routes-accdb 4f957f0be1.a1,
        // binary-getrows-items-routes-mdb bfacb77f51.a1): admitted on SQL Recordset.Open, Connection.Execute,
        // and adCmdTable over recorded server (2,0,1), (2,1,1), (2,1,3), (2,3,1) and client (3,3,1), (3,3,4) cursors.
        AdoFieldDescriptor[] allCols = rs.ColumnDescriptors;
        for (int i = 0; i < colOrdinals!.Length; i++)
        {
            AdoFieldDescriptor colDesc = allCols[colOrdinals[i]];
            if (colDesc.AdoType == 130)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoFixedCharGetRows",
                    $"Recordset.GetRows over fixed-length NCHAR column '{colDesc.Name}' (adWChar 130) is not recorded"));
            }
            if (colDesc.IsBaseTableColumn && colDesc.AdoType is 204 or 205 && !rs.IsRecordedGetRowsBinaryCursor)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoGetRowsBinaryCursor",
                    $"Recordset.GetRows over field '{colDesc.Name}' (type {colDesc.AdoType}) on this cursor/route is not recorded"));
            }
        }

        int colCount = colOrdinals.Length;
        int limit = maxRows == -1 ? int.MaxValue : maxRows;

        // Direct SAFEARRAY fill when the remaining view row count is known upfront (zero intermediate buffer allocations).
        if (rs.TryGetKnownViewCount(out int knownTotal))
        {
            int remaining = knownTotal - startIndex;
            int rowCount = remaining <= 0 ? 0 : Math.Min(remaining, limit);
            if (rowCount == 0)
            {
                return CallResult.Fail(Failure.NotImplemented("Recordset.GetRows when 0 rows remain (not recorded)"));
            }

            nint psaDirect = SafeArrays.Create(VarType.Variant, (0, colCount), (0, rowCount));
            try
            {
                for (int r = 0; r < rowCount; r++)
                {
                    if (!rs.TrySeekView(startIndex + r, out MappedProviderError? seekProvErr, out Failure? seekFail))
                    {
                        OleAut.SafeArrayDestroy(psaDirect);
                        if (seekProvErr is { } seekErr)
                        {
                            rs.ReportProviderError(seekErr);
                        }
                        return CallResult.Fail(seekFail ?? (seekProvErr is { } pe ? pe.ComFailure : Failure.NotImplemented("Recordset.GetRows seek failure")));
                    }
                    for (int c = 0; c < colCount; c++)
                    {
                        CallResult val = rs.ReadCurrentRowCellResult(colOrdinals[c], out Failure? readFail);
                        if (readFail is not null)
                        {
                            OleAut.SafeArrayDestroy(psaDirect);
                            return CallResult.Fail(readFail);
                        }
                        NativeVariant* dst = (NativeVariant*)SafeArrays.ElementPointer(psaDirect, c, r);
                        TransferCell(val, dst);
                    }
                }
                rs.AdvancePositionAfterBulk(startIndex + rowCount);
                rs.ClearConnectionErrors();
                return CallResult.Of(OwnedVariant.TakeArray(psaDirect, VarType.Variant));
            }
            catch
            {
                OleAut.SafeArrayDestroy(psaDirect);
                throw;
            }
        }

        // Unknown-count cursor (e.g. server ForwardOnly): flat NativeVariant buffer avoids per-cell OwnedVariant allocations (D-STRING-1, The Plan §3.2).
        var flatCells = new List<NativeVariant>();
        int current = startIndex;
        int fetchedRows = 0;

        try
        {
            while (fetchedRows < limit)
            {
                if (!rs.TrySeekView(current, out MappedProviderError? seekProvErr, out Failure? seekFail))
                {
                    if (seekProvErr is { } seekErr)
                    {
                        rs.ReportProviderError(seekErr);
                    }
                    if (seekFail is not null || seekProvErr is not null)
                    {
                        ClearCells(flatCells);
                        return CallResult.Fail(seekFail ?? seekProvErr!.Value.ComFailure);
                    }
                    break;
                }

                for (int c = 0; c < colCount; c++)
                {
                    CallResult val = rs.ReadCurrentRowCellResult(colOrdinals[c], out Failure? readFail);
                    if (readFail is not null)
                    {
                        ClearCells(flatCells);
                        return CallResult.Fail(readFail);
                    }
                    flatCells.Add(TakeCell(val));
                }
                fetchedRows++;
                current++;
            }

            if (fetchedRows == 0)
            {
                return CallResult.Fail(Failure.NotImplemented("Recordset.GetRows when 0 rows remain (not recorded)"));
            }

            nint psa = SafeArrays.Create(VarType.Variant, (0, colCount), (0, fetchedRows));
            try
            {
                int idx = 0;
                for (int r = 0; r < fetchedRows; r++)
                {
                    for (int c = 0; c < colCount; c++)
                    {
                        NativeVariant* dst = (NativeVariant*)SafeArrays.ElementPointer(psa, c, r);
                        *dst = flatCells[idx];
                        flatCells[idx] = default;
                        idx++;
                    }
                }
                rs.AdvancePositionAfterBulk(current);
                rs.ClearConnectionErrors();
                return CallResult.Of(OwnedVariant.TakeArray(psa, VarType.Variant));
            }
            catch
            {
                OleAut.SafeArrayDestroy(psa);
                throw;
            }
            finally
            {
                ClearCells(flatCells);
            }
        }
        catch
        {
            ClearCells(flatCells);
            throw;
        }
    }

    public static CallResult GetString(RecordsetObject rs, ReadOnlySpan<nint> args)
    {
        if (!rs.IsOpen)
        {
            return rs.FailClosed();
        }
        if (rs.HasActiveChunkState)
        {
            if (!rs.IsClientCursor && rs.TryGetConsumedChunkColumnName(out string? consumedColName))
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoGetStringAfterGetChunk",
                    $"Reading column '{consumedColName}' after non-null Field.GetChunk on server ForwardOnly is not recorded"));
            }
            return rs.FailChunkNavigation("GetString");
        }

        nint formatArg = args.Length > 0 ? args[0] : 0;
        nint numRowsArg = args.Length > 1 ? args[1] : 0;
        nint colDelimArg = args.Length > 2 ? args[2] : 0;
        nint rowDelimArg = args.Length > 3 ? args[3] : 0;
        nint nullExprArg = args.Length > 4 ? args[4] : 0;

        NativeVariant formatDeref = formatArg != 0 ? ByRefValues.Dereference(Args.Cell(formatArg)) : default;
        if (formatArg != 0 && !TypedCall.IsMissing(&formatDeref) && (VarType)formatDeref.Vt != VarType.Empty)
        {
            if (AdoArgs.Int32((nint)(&formatDeref)) is not int fmt || fmt != 2)
            {
                return CallResult.Fail(Failure.NotImplemented("Recordset.GetString with StringFormat other than adClipString (2) (not recorded)"));
            }
        }

        int numRows = -1;
        NativeVariant numRowsDeref = numRowsArg != 0 ? ByRefValues.Dereference(Args.Cell(numRowsArg)) : default;
        if (numRowsArg != 0 && !TypedCall.IsMissing(&numRowsDeref) && (VarType)numRowsDeref.Vt != VarType.Empty)
        {
            if (AdoArgs.Int32((nint)(&numRowsDeref)) is not int nr)
            {
                return rs.FailWrongType();
            }
            if (nr != -1 && nr <= 0)
            {
                return CallResult.Fail(Failure.NotImplemented($"Recordset.GetString(NumRows={nr}) (not recorded)"));
            }
            numRows = nr;
        }

        if (rs.HasGetStringNonBstrDelimiter)
        {
            return CallResult.Fail(Failure.NotImplemented("Recordset.GetString with a non-BSTR delimiter argument (not recorded)"));
        }

        if (!TryReadOptionalBstr(colDelimArg, "\t", "ColumnDelimiter", out string colDelim, out Failure? delimFail)
            || !TryReadOptionalBstr(rowDelimArg, "\r", "RowDelimiter", out string rowDelim, out delimFail)
            || !TryReadOptionalBstr(nullExprArg, "", "NullExpr", out string nullExpr, out delimFail))
        {
            return CallResult.Fail(delimFail!);
        }

        if (rs.IsAtEof)
        {
            // evidence/r-q114-engine-edges/expr-nesting-and-getstring-accdb (97bcd163cb.a1 calls 131, 136):
            // GetString at EOF after reading all rows or on an empty recordset (WHERE 1=0) fails 0x800A0BCD (NoCurrentRecord).
            return rs.FailNoCurrentRecord();
        }
        if (rs.IsAtBofOrEof)
        {
            return CallResult.Fail(Failure.NotImplemented("Recordset.GetString at BOF without EOF (not recorded)"));
        }

        int startIndex = rs.CurrentViewPosition;
        int limit = numRows == -1 ? int.MaxValue : numRows;
        int colCount = rs.ColumnDescriptors.Length;
        for (int c = 0; c < colCount; c++)
        {
            if (rs.ColumnDescriptors[c].AdoType == 130)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoFixedCharGetString",
                    $"Recordset.GetString over fixed-length NCHAR column '{rs.ColumnDescriptors[c].Name}' (adWChar 130) is not recorded"));
            }
        }
        var sb = new StringBuilder();
        int current = startIndex;
        int count = 0;

        while (count < limit)
        {
            if (!rs.TrySeekView(current, out MappedProviderError? seekProvErr, out Failure? seekFail))
            {
                if (seekProvErr is { } seekErr)
                {
                    rs.ReportProviderError(seekErr);
                }
                if (seekFail is not null || seekProvErr is not null)
                {
                    return CallResult.Fail(seekFail ?? seekProvErr!.Value.ComFailure);
                }
                break;
            }

            for (int c = 0; c < colCount; c++)
            {
                if (c > 0)
                {
                    sb.Append(colDelim);
                }
                if ((rs.HasLiveBinaryGuard || rs.IsServerForwardOnlySqlBinary) && rs.ColumnDescriptors[c].AdoType is 204 or 205)
                {
                    return CallResult.Fail(Failure.NotModelled(
                        "NotModelled.AdoSqlBinaryCursor",
                        $"Recordset.GetString on Binary/OLE field '{rs.ColumnDescriptors[c].Name}' on this SQL cursor is not recorded"));
                }
                OwnedVariant? val = rs.ReadCurrentRowCell(c, out Failure? readFail);
                if (val is null)
                {
                    return CallResult.Fail(readFail!);
                }
                using (val)
                {
                    if (!AppendFormattedCell(sb, val, nullExpr, out Failure? fmtFail))
                    {
                        return CallResult.Fail(fmtFail!);
                    }
                }
            }
            sb.Append(rowDelim);
            current++;
            count++;
        }

        rs.AdvancePositionAfterBulk(current);
        rs.ClearConnectionErrors();

        nint bstr = Bstrs.FromUnits(sb.Length, sb, static (dest, src) => src.CopyTo(0, dest, src.Length));
        return CallResult.OfOwnedBstr(bstr);
    }

    /// <summary>
    /// Format one cell for <c>Recordset.GetString</c> (evidence/r-str-ado-act/ado-bulk,
    /// evidence/r-fix-wire-ado/ado-bulk-elements, evidence/r-str-ado-act/str-ado-read):
    /// both <c>VT_NULL</c>/<c>VT_EMPTY</c> AND zero-length <c>VT_BSTR</c> (<c>""</c>) emit <paramref name="nullExpr"/>;
    /// non-empty <c>VT_BSTR</c> emits exact UTF-16 code units preserving embedded NUL (<c>\0</c>);
    /// <c>VT_I4</c> formats as invariant base-10 digits. Other cell types are not recorded and refuse by name.
    /// </summary>
    private static bool AppendFormattedCell(StringBuilder sb, OwnedVariant cell, string nullExpr, out Failure? refusal)
    {
        refusal = null;
        NativeVariant* v = cell.Pointer;
        VarType vt = (VarType)v->Vt;
        switch (vt)
        {
            case VarType.Null:
            case VarType.Empty:
                sb.Append(nullExpr);
                return true;
            case VarType.Bstr:
                if (v->Pointer == 0)
                {
                    sb.Append(nullExpr);
                    return true;
                }
                ReadOnlySpan<char> chars = Bstrs.Chars(v->Pointer);
                if (chars.Length == 0)
                {
                    sb.Append(nullExpr);
                }
                else
                {
                    sb.Append(chars);
                }
                return true;
            case VarType.I4:
                sb.Append((int)v->Int64);
                return true;
            default:
                refusal = Failure.NotImplemented($"Recordset.GetString cell formatting for VarType {vt} (only Null, I4, and BSTR are recorded)");
                return false;
        }
    }

    private static bool TryReadOptionalBstr(nint arg, string defaultValue, string paramName, out string value, out Failure? refusal)
    {
        refusal = null;
        value = defaultValue;
        if (arg == 0)
        {
            return true;
        }
        NativeVariant deref = ByRefValues.Dereference(Args.Cell(arg));
        VarType vt = (VarType)deref.Vt;
        if (vt == VarType.Empty || TypedCall.IsMissing(&deref))
        {
            return true;
        }
        if (vt == VarType.Bstr)
        {
            // Early-bound ADODB._Recordset::GetString declares defaultvalue("") for ColumnDelimeter, RowDelimeter,
            // and NullExpr (Ado.g.cs:317, from evidence/r-str-ado-act/ado-describe): empty or null BSTR selects ADO's
            // default ("\t", "\r", ""), matching both omitted arguments (evidence/r-str-ado-act/ado-bulk call 23,
            // evidence/r-fix-wire-ado/ado-bulk-elements call 44) and explicit late-bound GetString(2, -1, "", "", "")
            // (evidence/r-q114-engine-edges/expr-nesting-and-getstring-accdb 97bcd163cb.a1 call 124).
            if (deref.Pointer == 0)
            {
                return true;
            }
            ReadOnlySpan<char> chars = Bstrs.Chars(deref.Pointer);
            if (chars.Length == 0)
            {
                return true;
            }
            value = chars.ToString();
            return true;
        }
        refusal = Failure.NotImplemented($"Recordset.GetString({paramName} of VarType {vt}) (only omitted or BSTR is recorded)");
        return false;
    }

    private static bool TryResolveStartIndex(RecordsetObject rs, nint startArg, int maxRows, out int startIndex, out CallResult? failure)
    {
        startIndex = 0;
        failure = null;
        NativeVariant startDeref = startArg != 0 ? ByRefValues.Dereference(Args.Cell(startArg)) : default;
        if (startArg == 0 || TypedCall.IsMissing(&startDeref) || (VarType)startDeref.Vt == VarType.Empty)
        {
            if (rs.IsAtBofOrEof)
            {
                if (maxRows == -1 || maxRows > 0)
                {
                    // r-fix-wire-ado/ado-command-parameters-fresh #115, #125; evidence/r-oledb-odbc/fetch-batches #31, #35, #39, #43, #86:
                    // Recordset.GetRows(-1 or positive) at BOF/EOF clears Connection.Errors and fails 0x800A0BCD (NoCurrentRecord).
                    failure = rs.FailNoCurrentRecord();
                    return false;
                }
                failure = CallResult.Fail(Failure.NotImplemented("Recordset.GetRows at BOF/EOF with default Start (not recorded)"));
                return false;
            }
            startIndex = rs.CurrentViewPosition;
            return true;
        }

        // evidence/r-fix-wire-ado/ado-bulk-elements (#27), evidence/r-str-ado-act/ado-bulk (#17),
        // evidence/r-q104-ready-gate/ado-odbc-fetch-batches-and-cursor-edges-accdb (9a5522abcf.a1 calls 79-81, 114-116),
        // evidence/r-q121-ado-field-props-and-binary-getrows/binary-getrows-alltypes-accdb (28879229d7.a1 calls 104, 119, 134),
        // getrows-zero-and-edges-accdb (d04897bb98.a1 call 54):
        // Explicit BookmarkEnum Start on a non-bookmarkable cursor (e.g. ForwardOnly 2,0,1) fails 0x800A0CB3
        // (BookmarksNotSupported); on bookmarkable cursors: adBookmarkFirst (1) -> row 0; adBookmarkCurrent (0)
        // at BOF/EOF -> 0x800A0BCD; adBookmarkLast (2) -> last row; out-of-range integer -> 0x800A0BB9.
        VarType startVt = (VarType)startDeref.Vt;
        if (startVt is VarType.I2 or VarType.I4 && AdoArgs.Int32((nint)(&startDeref)) is int bmEnum)
        {
            if (bmEnum == 1)
            {
                if (!rs.HasBookmarks)
                {
                    failure = rs.FailBookmarksNotSupported();
                    return false;
                }
                startIndex = 0;
                return true;
            }
            if (!rs.IsMdb && rs.HasBookmarks)
            {
                if (bmEnum == 0
                    && rs.IsAtBofOrEof
                    && rs.IsClientCursor
                    && rs.CurrentCursorTypeValue == 3
                    && rs.CurrentLockTypeValue == 1)
                {
                    failure = rs.FailNoCurrentRecord();
                    return false;
                }
                if (bmEnum == 2 && rs.TryGetKnownViewCount(out int knownCount) && knownCount > 0)
                {
                    startIndex = knownCount - 1;
                    return true;
                }
                if (bmEnum > 2)
                {
                    failure = rs.FailWrongType();
                    return false;
                }
            }
        }

        failure = CallResult.Fail(Failure.NotImplemented("Recordset.GetRows with Start other than recorded BookmarkEnum values (not recorded)"));
        return false;
    }

    private static bool TryResolveFieldOrdinals(RecordsetObject rs, nint fieldsArg, out int[]? ordinals, out CallResult? failure)
    {
        ordinals = null;
        failure = null;
        AdoFieldDescriptor[] cols = rs.ColumnDescriptors;

        NativeVariant fieldsDeref = fieldsArg != 0 ? ByRefValues.Dereference(Args.Cell(fieldsArg)) : default;
        if (fieldsArg == 0 || TypedCall.IsMissing(&fieldsDeref) || (VarType)fieldsDeref.Vt == VarType.Empty)
        {
            ordinals = new int[cols.Length];
            for (int i = 0; i < cols.Length; i++)
            {
                ordinals[i] = i;
            }
            return true;
        }

        // evidence/r-fix-wire-ado/ado-bulk-elements, evidence/r-str-ado-act/ado-bulk,
        // evidence/r-q104-ready-gate/ado-odbc-fetch-batches-and-cursor-edges-accdb (9a5522abcf.a1 calls 80, 115),
        // evidence/r-q121-ado-field-props-and-binary-getrows/binary-getrows-alltypes-accdb (28879229d7.a1),
        // binary-getrows-alltypes-mdb (903d4e2167.a1):
        // omitted, a single BSTR column name, a single in-range integer ordinal, or a 1-D VariantArray of BSTR/ordinal field selectors.
        VarType vt = (VarType)fieldsDeref.Vt;
        if (vt == (VarType.Array | VarType.Variant))
        {
            if (fieldsDeref.Pointer == 0)
            {
                failure = CallResult.Fail(Failure.NotImplemented("Recordset.GetRows with null VariantArray Fields (not recorded)"));
                return false;
            }
            (int Lower, int Count)[] shape = SafeArrays.Shape(fieldsDeref.Pointer);
            if (shape.Length != 1 || shape[0].Count <= 0)
            {
                failure = CallResult.Fail(Failure.NotImplemented("Recordset.GetRows with empty or multi-dimensional VariantArray Fields (not recorded)"));
                return false;
            }
            int lower = shape[0].Lower;
            int count = shape[0].Count;
            var result = new int[count];
            for (int i = 0; i < count; i++)
            {
                NativeVariant elem = ByRefValues.Dereference((NativeVariant*)SafeArrays.ElementPointer(fieldsDeref.Pointer, lower + i));
                VarType elemVt = (VarType)elem.Vt;
                if (elemVt == VarType.Bstr)
                {
                    string elemName = elem.Pointer == 0 ? "" : Bstrs.Chars(elem.Pointer).ToString();
                    int elemOrd = AdoFilterExpression.FindColumnOrdinal(cols, elemName);
                    if (elemOrd < 0)
                    {
                        failure = CallResult.Fail(Failure.NotImplemented($"Recordset.GetRows with unknown VariantArray column '{elemName}' (not recorded)"));
                        return false;
                    }
                    result[i] = elemOrd;
                }
                else
                {
                    failure = CallResult.Fail(Failure.NotImplemented($"Recordset.GetRows with VariantArray element of VarType {elemVt} (only VT_BSTR column names are recorded)"));
                    return false;
                }
            }
            ordinals = result;
            return true;
        }
        if (!rs.IsMdb && vt is VarType.I2 or VarType.I4 && AdoArgs.Int32((nint)(&fieldsDeref)) is int fieldOrd)
        {
            if (fieldOrd >= 0 && fieldOrd < cols.Length)
            {
                ordinals = [fieldOrd];
                return true;
            }
            failure = CallResult.Fail(Failure.NotImplemented($"Recordset.GetRows with out-of-range integer Fields ordinal {fieldOrd} (not recorded)"));
            return false;
        }
        if (vt != VarType.Bstr)
        {
            failure = CallResult.Fail(Failure.NotImplemented($"Recordset.GetRows with Fields of VarType {vt} (only omitted, single BSTR column name, 1-D VariantArray, or in-range ACCDB integer ordinal is recorded)"));
            return false;
        }

        string name = fieldsDeref.Pointer == 0 ? "" : Bstrs.Chars(fieldsDeref.Pointer).ToString();
        int ordinal = AdoFilterExpression.FindColumnOrdinal(cols, name);
        if (ordinal < 0)
        {
            failure = rs.FailItemNotFound();
            return false;
        }
        ordinals = [ordinal];
        return true;
    }

    private static void TransferCell(CallResult cell, NativeVariant* dst)
    {
        if (cell.Value is { } owned)
        {
            owned.TransferTo(dst);
            owned.Dispose();
        }
        else
        {
            *dst = cell.Scalar;
        }
    }

    private static NativeVariant TakeCell(CallResult cell)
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

    private static void ClearCells(List<NativeVariant> cells)
    {
        for (int i = 0; i < cells.Count; i++)
        {
            NativeVariant v = cells[i];
            if (v.Vt != 0)
            {
                OleAut.VariantClear(&v);
            }
        }
        cells.Clear();
    }
}
