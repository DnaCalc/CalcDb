using CalcDb.Com.Com;
using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using System.Buffers;
using System.Globalization;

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
        bool useSelectReadBatch = rs.TryGetReadBatchSelectSource(colOrdinals, out SelectRowSource? batchSelectSource);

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
                // OLE Automation 2D SAFEARRAY [0+colCount, 0+rowCount] is column-major: dimension 1 (column) varies
                // fastest, so element (c, r) sits at basePtr + (long)r * colCount + c (Perf-4, v1.3.1-master-plan.md §4.2),
                // matching SelectCursor.ReadBatch's exact row-major layout.
                NativeVariant* basePtr = colCount > 0 ? (NativeVariant*)SafeArrays.ElementPointer(psaDirect, 0, 0) : null;
                long totalCells = (long)rowCount * colCount;
                bool directPostLimitSeekFailed = false;
                if (useSelectReadBatch && basePtr is not null && totalCells <= int.MaxValue)
                {
                    if (!batchSelectSource!.TryReadBatchFrom(
                            startIndex,
                            rowCount,
                            new Span<NativeVariant>(basePtr, (int)totalCells),
                            stopAtLimit: true,
                            out int batchRead,
                            out directPostLimitSeekFailed,
                            out MappedProviderError? batchSeekProvErr,
                            out Failure? batchFail))
                    {
                        OleAut.SafeArrayDestroy(psaDirect);
                        psaDirect = 0;
                        if (batchSeekProvErr is { } seekErr)
                        {
                            rs.ReportProviderError(seekErr);
                        }
                        return CallResult.Fail(batchFail ?? (batchSeekProvErr is { } pe ? pe.ComFailure : Failure.NotImplemented("Recordset.GetRows seek failure")));
                    }
                    if (batchRead != rowCount)
                    {
                        OleAut.SafeArrayDestroy(psaDirect);
                        psaDirect = 0;
                        return CallResult.Fail(Failure.NotImplemented("Recordset.GetRows seek failure"));
                    }
                    rs.EnsureServerStaticBookmarksRange(startIndex, rowCount);
                }
                else
                {
                    for (int r = 0; r < rowCount; r++)
                    {
                        if (!rs.TrySeekView(startIndex + r, out MappedProviderError? seekProvErr, out Failure? seekFail))
                        {
                            OleAut.SafeArrayDestroy(psaDirect);
                            psaDirect = 0;
                            if (seekProvErr is { } seekErr)
                            {
                                rs.ReportProviderError(seekErr);
                            }
                            return CallResult.Fail(seekFail ?? (seekProvErr is { } pe ? pe.ComFailure : Failure.NotImplemented("Recordset.GetRows seek failure")));
                        }
                        NativeVariant* rowPtr = basePtr + (long)r * colCount;
                        for (int c = 0; c < colCount; c++)
                        {
                            CallResult val = rs.ReadCurrentRowCellResult(colOrdinals[c], out Failure? readFail);
                            if (readFail is not null)
                            {
                                OleAut.SafeArrayDestroy(psaDirect);
                                psaDirect = 0;
                                return CallResult.Fail(readFail);
                            }
                            TransferCell(val, rowPtr + c);
                        }
                    }
                }
                rs.AdvancePositionAfterBulk(startIndex + rowCount, alreadyFailedSeek: directPostLimitSeekFailed);
                rs.ClearConnectionErrors();
                OwnedVariant ownedDirect = OwnedVariant.TakeArray(psaDirect, VarType.Variant);
                psaDirect = 0;
                return CallResult.Of(ownedDirect);
            }
            catch
            {
                if (psaDirect != 0)
                {
                    OleAut.SafeArrayDestroy(psaDirect);
                }
                throw;
            }
        }

        // Unknown-count cursor (e.g. server ForwardOnly): SOH pooled NativeVariant chunks avoid both per-cell
        // OwnedVariant allocations and LOH staging, and blit directly into the 2D column-major SAFEARRAY
        // (D-STRING-1, The Plan §3.2, Perf-4 v1.3.1-master-plan.md §4.2).
        using var staged = new PooledVariantBuffer();
        int current = startIndex;
        int fetchedRows = 0;
        bool postLimitSeekFailed = false;

        if (useSelectReadBatch)
        {
            int maxChunkRows = Math.Max(1, PooledVariantBuffer.ChunkSize / colCount);
            int rentCells = maxChunkRows * colCount;
            NativeVariant[] chunkBuf = ArrayPool<NativeVariant>.Shared.Rent(rentCells);
            int activeChunkCells = 0;
            try
            {
                while (fetchedRows < limit)
                {
                    int remainingLimit = limit - fetchedRows;
                    int wantRows = Math.Min(maxChunkRows, remainingLimit);
                    bool stopAtLimit = wantRows == remainingLimit && limit != int.MaxValue;
                    int wantCells = wantRows * colCount;
                    Span<NativeVariant> chunkSpan = chunkBuf.AsSpan(0, wantCells);
                    chunkSpan.Clear();
                    activeChunkCells = wantCells;

                    if (!batchSelectSource!.TryReadBatchFrom(
                            current,
                            wantRows,
                            chunkSpan,
                            stopAtLimit,
                            out int batchRead,
                            out bool chunkPostLimitSeekFailed,
                            out MappedProviderError? seekProvErr,
                            out Failure? batchFail))
                    {
                        activeChunkCells = 0;
                        if (seekProvErr is { } seekErr)
                        {
                            rs.ReportProviderError(seekErr);
                        }
                        if (batchFail is not null || seekProvErr is not null)
                        {
                            return CallResult.Fail(batchFail ?? seekProvErr!.Value.ComFailure);
                        }
                        break;
                    }

                    if (batchRead == 0)
                    {
                        activeChunkCells = 0;
                        break;
                    }

                    // Gate 4 M-3: transfer ownership of all owned variants into staged BEFORE bookmark registration.
                    staged.AddRange(chunkSpan[..(batchRead * colCount)]);
                    activeChunkCells = 0;
                    rs.EnsureServerStaticBookmarksRange(current, batchRead);
                    fetchedRows += batchRead;
                    current += batchRead;
                    if (chunkPostLimitSeekFailed)
                    {
                        postLimitSeekFailed = true;
                        break;
                    }

                    if (batchRead < wantRows)
                    {
                        break;
                    }
                }
            }
            finally
            {
                if (activeChunkCells > 0)
                {
                    PooledVariantBuffer.ClearOwnedSpan(chunkBuf.AsSpan(0, activeChunkCells));
                    chunkBuf.AsSpan(0, activeChunkCells).Clear();
                }
                ArrayPool<NativeVariant>.Shared.Return(chunkBuf);
            }
        }
        else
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
                        return CallResult.Fail(seekFail ?? seekProvErr!.Value.ComFailure);
                    }
                    break;
                }

                for (int c = 0; c < colCount; c++)
                {
                    CallResult val = rs.ReadCurrentRowCellResult(colOrdinals[c], out Failure? readFail);
                    if (readFail is not null)
                    {
                        return CallResult.Fail(readFail);
                    }
                    staged.Add(TakeCell(val));
                }
                fetchedRows++;
                current++;
            }
        }

        if (fetchedRows == 0)
        {
            return CallResult.Fail(Failure.NotImplemented("Recordset.GetRows when 0 rows remain (not recorded)"));
        }

        nint psa = SafeArrays.Create(VarType.Variant, (0, colCount), (0, fetchedRows));
        try
        {
            if (colCount > 0)
            {
                NativeVariant* basePtr = (NativeVariant*)SafeArrays.ElementPointer(psa, 0, 0);
                staged.TransferAllTo(basePtr, (long)fetchedRows * colCount);
            }
            rs.AdvancePositionAfterBulk(current, alreadyFailedSeek: postLimitSeekFailed);
            rs.ClearConnectionErrors();
            OwnedVariant owned = OwnedVariant.TakeArray(psa, VarType.Variant);
            psa = 0;
            return CallResult.Of(owned);
        }
        catch
        {
            if (psa != 0)
            {
                OleAut.SafeArrayDestroy(psa);
            }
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
        AdoFieldDescriptor[] allCols = rs.ColumnDescriptors;
        int colCount = allCols.Length;
        bool binaryGuard = rs.HasLiveBinaryGuard || rs.IsServerForwardOnlySqlBinary;
        bool isRecordedVarBinaryGetStringCursor = !rs.IsClientCursor && rs.CurrentCursorTypeValue == 3 && rs.CurrentLockTypeValue == 1;
        bool hasGuardedBinaryCol = false;
        for (int c = 0; c < colCount; c++)
        {
            int adoType = allCols[c].AdoType;
            if (adoType == 130)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoFixedCharGetString",
                    $"Recordset.GetString over fixed-length NCHAR column '{allCols[c].Name}' (adWChar 130) is not recorded"));
            }
            if (adoType == 20)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoBigIntGetString",
                    $"Recordset.GetString over BIGINT column '{allCols[c].Name}' (adBigInt 20) is not recorded"));
            }
            if (adoType == 135)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoDateTime2GetString",
                    $"Recordset.GetString over DATETIME2 column '{allCols[c].Name}' (adDBTimeStamp 135) is not recorded"));
            }
            if (binaryGuard && adoType is 204 or 205)
            {
                hasGuardedBinaryCol = true;
            }
            else if (adoType == 205)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoLongBinaryGetString",
                    $"Recordset.GetString over OLE/LongBinary column '{allCols[c].Name}' (adLongVarBinary 205) is not recorded"));
            }
            else if (adoType == 204 && !isRecordedVarBinaryGetStringCursor)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoVarBinaryGetStringCursor",
                    $"Recordset.GetString over Binary/VarBinary column '{allCols[c].Name}' (adVarBinary 204) is recorded only on server Static ReadOnly (2, 3, 1)"));
            }
        }

        var writer = new PooledCharWriter();
        try
        {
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
                        writer.Append(colDelim);
                    }
                    if (hasGuardedBinaryCol && allCols[c].AdoType is 204 or 205)
                    {
                        return CallResult.Fail(Failure.NotModelled(
                            "NotModelled.AdoSqlBinaryCursor",
                            $"Recordset.GetString on Binary/OLE field '{allCols[c].Name}' on this SQL cursor is not recorded"));
                    }
                    CallResult val = rs.ReadCurrentRowCellResult(c, out Failure? readFail);
                    if (readFail is not null)
                    {
                        return CallResult.Fail(readFail);
                    }
                    try
                    {
                        if (!AppendFormattedCell(ref writer, in val, allCols[c].AdoType, nullExpr, out Failure? fmtFail))
                        {
                            return CallResult.Fail(fmtFail!);
                        }
                    }
                    finally
                    {
                        val.ReleaseUntaken();
                    }
                }
                writer.Append(rowDelim);
                current++;
                count++;
            }

            rs.AdvancePositionAfterBulk(current);
            rs.ClearConnectionErrors();

            nint bstr = Bstrs.FromUnits(writer.Length, writer, static (dest, src) => src.CopyTo(dest));
            return CallResult.OfOwnedBstr(bstr);
        }
        finally
        {
            writer.Dispose();
        }
    }

    /// <summary>
    /// Format one cell for <c>Recordset.GetString</c> directly from an inline <see cref="CallResult"/>
    /// (evidence/r-str-ado-act/ado-bulk, evidence/r-fix-wire-ado/ado-bulk-elements, evidence/r-str-ado-act/str-ado-read,
    /// r-q130 ado-getstring-types-accdb / ado-getstring-types-mdb):
    /// <c>VT_NULL</c>, <c>VT_EMPTY</c>, zero-length <c>VT_BSTR</c> (<c>""</c>), and <c>VT_ARRAY|VT_UI1</c> (Binary/VarBinary)
    /// emit <paramref name="nullExpr"/>; non-empty <c>VT_BSTR</c> emits exact UTF-16 code units preserving embedded NUL;
    /// <c>VT_I4</c>/<c>VT_I2</c>/<c>VT_UI1</c> format as invariant base-10 digits; <c>VT_BOOL</c> emits <c>"-1"</c>/<c>"0"</c>;
    /// <c>VT_R4</c>/<c>VT_R8</c>/<c>VT_CY</c>/<c>VT_DATE</c>/<c>VT_DECIMAL</c> format via <c>VariantChangeTypeEx</c> under
    /// <see cref="SessionLocale.Lcid"/>. Other cell types are not recorded and refuse by name.
    /// </summary>
    private static bool AppendFormattedCell(ref PooledCharWriter writer, in CallResult cell, int adoType, string nullExpr, out Failure? refusal)
    {
        refusal = null;
        NativeVariant v = cell.HasScalar
            ? cell.Scalar
            : cell.Value is { } owned
                ? *owned.Pointer
                : default;
        VarType vt = (VarType)v.Vt;
        switch (vt)
        {
            case VarType.Null when adoType == 11:
                // r-q130 ado-getstring-types-accdb & ado-getstring-types-mdb (calls 52-53):
                // LEFT JOIN NULL-extended YESNO (adBoolean=11) emits "0", not nullExpr.
                writer.Append("0");
                return true;
            case VarType.Null:
            case VarType.Empty:
            case VarType.Array | VarType.UI1:
                writer.Append(nullExpr);
                return true;
            case VarType.Bstr:
                if (v.Pointer == 0)
                {
                    writer.Append(nullExpr);
                    return true;
                }
                ReadOnlySpan<char> chars = Bstrs.Chars(v.Pointer);
                if (chars.Length == 0)
                {
                    writer.Append(nullExpr);
                }
                else
                {
                    writer.Append(chars);
                }
                return true;
            case VarType.I4:
                {
                    Span<char> digits = stackalloc char[16];
                    ((int)v.Int64).TryFormat(digits, out int written, provider: CultureInfo.InvariantCulture);
                    writer.Append(digits[..written]);
                    return true;
                }
            case VarType.I2:
                {
                    Span<char> digits = stackalloc char[16];
                    ((short)v.Int64).TryFormat(digits, out int written, provider: CultureInfo.InvariantCulture);
                    writer.Append(digits[..written]);
                    return true;
                }
            case VarType.UI1:
                {
                    Span<char> digits = stackalloc char[8];
                    ((byte)v.Int64).TryFormat(digits, out int written, provider: CultureInfo.InvariantCulture);
                    writer.Append(digits[..written]);
                    return true;
                }
            case VarType.Bool:
                writer.Append((short)v.Int64 != 0 ? "-1" : "0");
                return true;
            case VarType.R4:
            case VarType.R8:
            case VarType.Currency:
            case VarType.Date:
            case VarType.Decimal:
                {
                    NativeVariant dest = default;
                    int hr = OleAut.VariantChangeTypeEx(&dest, &v, SessionLocale.Lcid, 0, (ushort)VarType.Bstr);
                    if (hr < 0)
                    {
                        refusal = Failure.NotImplemented($"Recordset.GetString cell formatting for VarType {vt} failed VariantChangeTypeEx (0x{hr:X8})");
                        return false;
                    }
                    try
                    {
                        if (dest.Pointer != 0)
                        {
                            ReadOnlySpan<char> formatted = Bstrs.Chars(dest.Pointer);
                            if (formatted.Length > 0)
                            {
                                writer.Append(formatted);
                            }
                        }
                        return true;
                    }
                    finally
                    {
                        OleAut.VariantClear(&dest);
                    }
                }
            default:
                refusal = Failure.NotImplemented($"Recordset.GetString cell formatting for VarType {vt} (only Null, Empty, I4, I2, UI1, Bool, R4, R8, Currency, Date, Decimal, BSTR, and Byte[] are recorded)");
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

    /// <summary>
    /// SOH pooled <see cref="NativeVariant"/> staging buffer for unknown-count <c>Recordset.GetRows</c>
    /// (Perf-4, v1.3.1-master-plan.md §4.2): uses 2,048-element chunks (<c>49,152 B</c>, exact
    /// <see cref="ArrayPool{T}.Shared"/> power-of-2 bucket strictly below the 85 KB LOH threshold — whereas 3,072
    /// rounds up to 4,096 = 98 KB LOH), blits chunks straight into the column-major SAFEARRAY, and releases every
    /// un-transferred variant on error or exception.
    /// </summary>
    private struct PooledVariantBuffer : IDisposable
    {
        // 2,048 * 24 B = 49,152 B < 85 KB LOH threshold and an exact ArrayPool<NativeVariant>.Shared bucket.
        internal const int ChunkSize = 2048;

        private List<NativeVariant[]>? _completed;
        private NativeVariant[]? _current;
        private int _offset;
        private int _transferredCompletedChunks;
        private bool _transferredCurrent;

        public void Add(NativeVariant value)
        {
            if (_current is null || _offset == ChunkSize)
            {
                NativeVariant[]? next = null;
                try
                {
                    if (_current is not null)
                    {
                        (_completed ??= []).Add(_current);
                        _current = null;
                        _offset = 0;
                    }
                    next = ArrayPool<NativeVariant>.Shared.Rent(ChunkSize);
                }
                catch
                {
                    if (value.Vt != 0)
                    {
                        OleAut.VariantClear(&value);
                    }
                    if (next is not null)
                    {
                        ArrayPool<NativeVariant>.Shared.Return(next);
                    }
                    throw;
                }
                _current = next;
                _offset = 0;
            }
            _current[_offset++] = value;
        }

        public void AddRange(Span<NativeVariant> source)
        {
            int idx = 0;
            try
            {
                while (idx < source.Length)
                {
                    if (_current is null || _offset == ChunkSize)
                    {
                        NativeVariant[]? next = null;
                        try
                        {
                            // Gate 4 M-3: park completed chunk BEFORE renting so _completed.Add throw never leaks a rented array.
                            if (_current is not null)
                            {
                                (_completed ??= []).Add(_current);
                                _current = null;
                                _offset = 0;
                            }
                            next = ArrayPool<NativeVariant>.Shared.Rent(ChunkSize);
                        }
                        catch
                        {
                            if (next is not null)
                            {
                                ArrayPool<NativeVariant>.Shared.Return(next);
                            }
                            throw;
                        }
                        _current = next;
                        _offset = 0;
                    }
                    int take = Math.Min(source.Length - idx, ChunkSize - _offset);
                    source.Slice(idx, take).CopyTo(_current.AsSpan(_offset, take));
                    source.Slice(idx, take).Clear();
                    _offset += take;
                    idx += take;
                }
            }
            catch
            {
                ClearSpan(source[idx..]);
                source[idx..].Clear();
                throw;
            }
        }

        internal static void ClearOwnedSpan(ReadOnlySpan<NativeVariant> span) => ClearSpan(span);

        public void TransferAllTo(NativeVariant* dest, long expectedCount)
        {
            long stagedCount = (_completed is null ? 0L : (long)_completed.Count * ChunkSize) + _offset;
            if (stagedCount != expectedCount)
            {
                throw new InvalidOperationException($"Staged cell count {stagedCount} did not match SAFEARRAY element count {expectedCount}.");
            }
            long written = 0;
            if (_completed is not null)
            {
                for (int i = 0; i < _completed.Count; i++)
                {
                    _completed[i].AsSpan(0, ChunkSize).CopyTo(new Span<NativeVariant>(dest + written, ChunkSize));
                    written += ChunkSize;
                    _transferredCompletedChunks = i + 1;
                }
            }
            if (_current is not null && _offset > 0)
            {
                _current.AsSpan(0, _offset).CopyTo(new Span<NativeVariant>(dest + written, _offset));
                _transferredCurrent = true;
            }
        }

        public void Dispose()
        {
            if (_completed is not null)
            {
                for (int i = 0; i < _completed.Count; i++)
                {
                    NativeVariant[] chunk = _completed[i];
                    if (i >= _transferredCompletedChunks)
                    {
                        ClearSpan(chunk.AsSpan(0, ChunkSize));
                    }
                    ArrayPool<NativeVariant>.Shared.Return(chunk);
                }
                _completed.Clear();
            }
            if (_current is not null)
            {
                if (!_transferredCurrent && _offset > 0)
                {
                    ClearSpan(_current.AsSpan(0, _offset));
                }
                ArrayPool<NativeVariant>.Shared.Return(_current);
                _current = null;
            }
            _offset = 0;
            _transferredCompletedChunks = 0;
            _transferredCurrent = false;
        }

        private static void ClearSpan(ReadOnlySpan<NativeVariant> span)
        {
            for (int i = 0; i < span.Length; i++)
            {
                NativeVariant v = span[i];
                if (v.Vt != 0)
                {
                    OleAut.VariantClear(&v);
                }
            }
        }
    }

    /// <summary>
    /// SOH pooled <see cref="char"/> chunked writer for <c>Recordset.GetString</c> (Perf-4, v1.3.1-master-plan.md §4.2):
    /// uses 16,384-char chunks (<c>32 KiB</c> &lt; 85 KB LOH threshold) and copies directly into
    /// <see cref="Bstrs.FromUnits{TState}"/> with zero intermediate <see cref="string"/> or per-cell allocations.
    /// </summary>
    private struct PooledCharWriter : IDisposable
    {
        private const int ChunkSize = 16_384;

        private List<char[]>? _completed;
        private char[]? _current;
        private int _offset;
        private int _totalLength;

        public readonly int Length => _totalLength;

        public void Append(ReadOnlySpan<char> value)
        {
            if (value.IsEmpty)
            {
                return;
            }
            _totalLength = checked(_totalLength + value.Length);
            while (!value.IsEmpty)
            {
                if (_current is null)
                {
                    _current = ArrayPool<char>.Shared.Rent(ChunkSize);
                    _offset = 0;
                }
                int avail = ChunkSize - _offset;
                if (avail == 0)
                {
                    (_completed ??= []).Add(_current);
                    _current = null;
                    _offset = 0;
                    _current = ArrayPool<char>.Shared.Rent(ChunkSize);
                    avail = ChunkSize;
                }
                int take = Math.Min(avail, value.Length);
                value[..take].CopyTo(_current.AsSpan(_offset, take));
                _offset += take;
                value = value[take..];
            }
        }

        public readonly void CopyTo(Span<char> destination)
        {
            int pos = 0;
            if (_completed is not null)
            {
                for (int i = 0; i < _completed.Count; i++)
                {
                    _completed[i].AsSpan(0, ChunkSize).CopyTo(destination.Slice(pos, ChunkSize));
                    pos += ChunkSize;
                }
            }
            if (_current is not null && _offset > 0)
            {
                _current.AsSpan(0, _offset).CopyTo(destination.Slice(pos, _offset));
            }
        }

        public void Dispose()
        {
            if (_completed is not null)
            {
                for (int i = 0; i < _completed.Count; i++)
                {
                    ArrayPool<char>.Shared.Return(_completed[i]);
                }
                _completed.Clear();
            }
            if (_current is not null)
            {
                ArrayPool<char>.Shared.Return(_current);
                _current = null;
            }
            _offset = 0;
            _totalLength = 0;
        }
    }
}
