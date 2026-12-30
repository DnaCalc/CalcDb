using System.Runtime.InteropServices;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql;
using CalcDb.Values;
using static CalcDb.Com.Odbc.OdbcAbiConstants;
using CalcDb.Sql.Spill;
using CalcDb.Sql.Planning;

namespace CalcDb.Com.Odbc;

/// <summary>Prepared statement kind distinguishing read queries, DML actions, and DDL statements.</summary>
internal enum OdbcPreparedStatementKind : byte
{
    Select = 1,
    DmlAction = 2,
    Ddl = 3,
}

/// <summary>Per-parameter-set execution disposition for <c>T-PLAT-60</c> accepted-effect receipts.</summary>
internal enum OdbcParameterSetDisposition : byte
{
    Succeeded = 1,
    Failed = 2,
    Ignored = 3,
    Canceled = 4,
    Unprocessed = 5,
}

/// <summary>
/// Per-set accepted-effect receipt recorded during parameter-array execution
/// (II-14 §32; <c>W-L6/mutation-transaction-cancel</c>, <c>p2bs</c>; <c>T-PLAT-60</c>, <c>ODBC-ARRAY</c>).
/// </summary>
internal sealed record OdbcParameterSetReceipt(
    int SetIndex,
    OdbcParameterSetDisposition Disposition,
    int RecordsAffected,
    string SqlState,
    int NativeError,
    string Message);

/// <summary>
/// Prepared ODBC statement owning either a bound <see cref="BoundSelect"/>, a bound <see cref="BoundAction"/>,
/// or a parsed <see cref="DdlStatement"/> (II-14 §31; <c>W-L6/bound-query-streams</c> <c>nn75</c>,
/// <c>W-L6/mutation-transaction-cancel</c> <c>p2bs</c>).
/// </summary>
internal sealed class OdbcPreparedStatement : IDisposable
{
    private bool _disposed;

    public OdbcPreparedStatement(
        OdbcPreprocessedSql preprocessed,
        BoundSelect boundSelect,
        OdbcColumnMetadata[] columns,
        int[] positionalToBoundParamIndex)
    {
        Kind = OdbcPreparedStatementKind.Select;
        Preprocessed = preprocessed;
        BoundSelect = boundSelect;
        Columns = columns;
        PositionalToBoundParamIndex = positionalToBoundParamIndex;
    }

    public OdbcPreparedStatement(
        OdbcPreprocessedSql preprocessed,
        BoundAction boundAction,
        int[] positionalToBoundParamIndex)
    {
        Kind = OdbcPreparedStatementKind.DmlAction;
        Preprocessed = preprocessed;
        BoundAction = boundAction;
        Columns = [];
        PositionalToBoundParamIndex = positionalToBoundParamIndex;
    }

    public OdbcPreparedStatement(
        OdbcPreprocessedSql preprocessed,
        string normalizedDdlSql,
        DdlStatement parsedDdl)
    {
        Kind = OdbcPreparedStatementKind.Ddl;
        Preprocessed = preprocessed;
        NormalizedDdlSql = normalizedDdlSql;
        ParsedDdl = parsedDdl;
        Columns = [];
        PositionalToBoundParamIndex = [];
    }

    public OdbcPreparedStatementKind Kind { get; }
    public OdbcPreprocessedSql Preprocessed { get; }
    public BoundSelect? BoundSelect { get; }
    public BoundAction? BoundAction { get; }
    public string? NormalizedDdlSql { get; }
    public DdlStatement? ParsedDdl { get; }
    public OdbcColumnMetadata[] Columns { get; private set; }
    public int[] PositionalToBoundParamIndex { get; }

    public IReadOnlyList<QueryParameter> Parameters =>
        BoundSelect?.Parameters ?? BoundAction?.Parameters ?? [];

    public int ParameterCount =>
        PositionalToBoundParamIndex.Length > 0
            ? PositionalToBoundParamIndex.Length
            : Parameters.Count;

    public void RefreshColumnsFromCursor(SelectCursor cursor)
    {
        if (BoundSelect is null)
        {
            return;
        }
        bool changed = false;
        OdbcColumnMetadata[] updated = new OdbcColumnMetadata[Columns.Length];
        for (int i = 0; i < Columns.Length; i++)
        {
            int? resolvedType = cursor.FieldType(i, out _);
            if (resolvedType is not null && resolvedType != Columns[i].DaoFieldType)
            {
                updated[i] = OdbcTypeMapping.FromResultColumn(BoundSelect.Columns[i], resolvedType);
                changed = true;
            }
            else
            {
                updated[i] = Columns[i];
            }
        }
        if (changed)
        {
            Columns = updated;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        BoundSelect?.Dispose();
        BoundAction?.Dispose();
    }
}

/// <summary>
/// Owned streaming state for successive <c>SQLGetData</c> calls on a single active column (II-14 §33;
/// <c>T-PLAT-61</c>, <c>ODBC-GETDATA</c>). Completely decoupled from ISAM/LV page pins; retired on column change,
/// row advancement, cursor close, re-execution, or statement disposal.
/// </summary>
internal sealed class OdbcGetDataCursor
{
    public OdbcGetDataCursor(
        long executionIncarnation,
        long rowIndexZeroBased,
        short columnNumber,
        short resolvedCType,
        bool isNull,
        byte[] payload)
    {
        ExecutionIncarnation = executionIncarnation;
        RowIndexZeroBased = rowIndexZeroBased;
        ColumnNumber = columnNumber;
        ResolvedCType = resolvedCType;
        IsNull = isNull;
        Payload = payload;
    }

    public long ExecutionIncarnation { get; }
    public long RowIndexZeroBased { get; }
    public short ColumnNumber { get; }
    public short ResolvedCType { get; }
    public bool IsNull { get; }
    public byte[] Payload { get; }
    public int ByteOffset { get; set; }
    public bool Exhausted { get; set; }

    public bool Matches(long incarnation, long rowIndexZeroBased, short columnNumber) =>
        ExecutionIncarnation == incarnation &&
        RowIndexZeroBased == rowIndexZeroBased &&
        ColumnNumber == columnNumber;
}

/// <summary>
/// Active ODBC result cursor wrapping shared <see cref="SelectCursor"/> with explicit rowset positioning
/// for forward-only and static-scrollable cursors (II-14 §§31–33; <c>T-PLAT-59</c>, <c>ODBC-FETCH</c>).
/// </summary>
internal sealed unsafe class OdbcResultCursor : IDisposable
{
    private readonly SelectCursor? _cursor;
    private readonly ISqlTempStore? _tempStore;
    private readonly object?[][]? _inMemoryRows;
    private readonly bool _isScrollable;
    private readonly long _maxRows; // 0 = unlimited
    private bool _disposed;

    // Position of underlying SelectCursor / in-memory array: -1 if before, >= 0 on 0-based row, -2 if at EOF.
    private long _selectRowIndex;
    private bool _knownTotalRows;
    private long _totalRows;

    // Current ODBC rowset window (1-based start row; 0 = before-start).
    private long _rowsetStartOneBased;
    private long _rowsetLength;
    private long _positionedRowInRowset = 1; // 1-based position within current rowset (default row 1; updated by SQLSetPos)
    private nuint _lastRowArraySize = 1;
    private bool _afterEnd;

    // Scratch OwnedVariant for in-memory catalog rows (disposed on next read / Dispose).
    private OwnedVariant? _scratchVariant;

    // Cached rows of the current forward-only block rowset (ROW_ARRAY_SIZE > 1) so SQLGetData & SQLSetPos
    // can address any row 1..CurrentRowsetLength without seeking backwards on a forward-only SelectCursor.
    private List<(OwnedVariant? Value, SqlFailure? Failure)[]>? _forwardBlockCache;

    public OdbcResultCursor(
        SelectCursor cursor,
        OdbcColumnMetadata[] columns,
        bool isScrollable,
        nuint maxRows,
        ISqlTempStore? tempStore = null)
    {
        _cursor = cursor;
        _tempStore = tempStore;
        Columns = columns;
        _isScrollable = isScrollable;
        _maxRows = maxRows > unchecked((nuint)long.MaxValue) ? long.MaxValue : (long)maxRows;

        if (_cursor.Eof)
        {
            _selectRowIndex = -2;
            _knownTotalRows = true;
            _totalRows = 0;
        }
        else
        {
            _selectRowIndex = 0;
        }
    }

    public OdbcResultCursor(
        OdbcColumnMetadata[] columns,
        object?[][] inMemoryRows,
        bool isScrollable,
        nuint maxRows)
    {
        _inMemoryRows = inMemoryRows;
        Columns = columns;
        _isScrollable = isScrollable;
        _maxRows = maxRows > unchecked((nuint)long.MaxValue) ? long.MaxValue : (long)maxRows;

        long count = inMemoryRows.Length;
        if (_maxRows > 0 && count > _maxRows)
        {
            count = _maxRows;
        }
        _knownTotalRows = true;
        _totalRows = count;
        _selectRowIndex = count == 0 ? -2 : 0;
    }

    public OdbcColumnMetadata[] Columns { get; }
    internal LazySqlTempStore? LazyTempStore => _tempStore as LazySqlTempStore;
    public bool IsScrollable => _isScrollable;
    public long CurrentRowsetStartOneBased => _rowsetStartOneBased;
    public long CurrentRowsetLength => _rowsetLength;
    public long PositionedRowInRowset
    {
        get => _positionedRowInRowset;
        internal set => _positionedRowInRowset = value;
    }
    public nuint LastRowArraySize => _lastRowArraySize;

    /// <summary>
    /// Positions the cursor for <c>SQLFetch</c> / <c>SQLFetchScroll</c> and yields the 0-based start row index
    /// and number of available rows in the rowset (0 means <c>SQL_NO_DATA</c>).
    /// </summary>
    public bool TryPositionRowset(
        short fetchOrientation,
        nint fetchOffset,
        nuint rowArraySize,
        out long startZeroBased,
        out long rowCount,
        out SqlFailure? fetchFailure)
    {
        startZeroBased = 0;
        rowCount = 0;
        fetchFailure = null;
        _lastRowArraySize = rowArraySize;
        _positionedRowInRowset = 1;
        ClearForwardBlockCache();

        long reqSize = rowArraySize > (nuint)int.MaxValue ? int.MaxValue : (long)rowArraySize;
        if (!_isScrollable)
        {
            return TryPositionForwardOnlyNext(reqSize, out startZeroBased, out rowCount, out fetchFailure);
        }

        // Scrollable static cursor positioning (ODBC 3.8 SQLFetchScroll rules).
        long targetStartOneBased;
        switch (fetchOrientation)
        {
            case SQL_FETCH_NEXT:
                if (_afterEnd)
                {
                    _rowsetLength = 0;
                    return false;
                }
                targetStartOneBased = _rowsetStartOneBased <= 0
                    ? 1
                    : _rowsetStartOneBased + _rowsetLength;
                break;

            case SQL_FETCH_FIRST:
                targetStartOneBased = 1;
                break;

            case SQL_FETCH_LAST:
                if (!EnsureTotalRows(out fetchFailure))
                {
                    return false;
                }
                if (_totalRows == 0)
                {
                    _rowsetStartOneBased = 0;
                    _rowsetLength = 0;
                    _afterEnd = true;
                    return false;
                }
                targetStartOneBased = Math.Max(1, _totalRows - reqSize + 1);
                break;

            case SQL_FETCH_PRIOR:
                if (_rowsetStartOneBased <= 1 && !_afterEnd)
                {
                    _rowsetStartOneBased = 0;
                    _rowsetLength = 0;
                    _afterEnd = false;
                    return false;
                }
                if (_afterEnd)
                {
                    if (!EnsureTotalRows(out fetchFailure))
                    {
                        return false;
                    }
                    if (_totalRows == 0)
                    {
                        _rowsetStartOneBased = 0;
                        _rowsetLength = 0;
                        return false;
                    }
                    targetStartOneBased = Math.Max(1, _totalRows - reqSize + 1);
                }
                else
                {
                    targetStartOneBased = Math.Max(1, _rowsetStartOneBased - reqSize);
                }
                break;

            case SQL_FETCH_ABSOLUTE:
                if (fetchOffset == 0)
                {
                    _rowsetStartOneBased = 0;
                    _rowsetLength = 0;
                    _afterEnd = false;
                    return false;
                }
                if (fetchOffset > 0)
                {
                    targetStartOneBased = fetchOffset;
                }
                else
                {
                    if (!EnsureTotalRows(out fetchFailure))
                    {
                        return false;
                    }
                    long computed = _totalRows + fetchOffset + 1;
                    if (computed >= 1)
                    {
                        targetStartOneBased = computed;
                    }
                    else if (computed + reqSize - 1 >= 1)
                    {
                        reqSize = computed + reqSize - 1;
                        targetStartOneBased = 1;
                    }
                    else
                    {
                        _rowsetStartOneBased = 0;
                        _rowsetLength = 0;
                        _afterEnd = false;
                        return false;
                    }
                }
                break;

            case SQL_FETCH_RELATIVE:
                if (_rowsetStartOneBased == 0 && !_afterEnd)
                {
                    if (fetchOffset <= 0)
                    {
                        _rowsetLength = 0;
                        return false;
                    }
                    targetStartOneBased = fetchOffset;
                }
                else if (_afterEnd)
                {
                    if (fetchOffset >= 0)
                    {
                        _rowsetLength = 0;
                        return false;
                    }
                    if (!EnsureTotalRows(out fetchFailure))
                    {
                        return false;
                    }
                    long computed = _totalRows + fetchOffset + 1;
                    if (computed < 1)
                    {
                        _rowsetStartOneBased = 0;
                        _rowsetLength = 0;
                        _afterEnd = false;
                        return false;
                    }
                    targetStartOneBased = computed;
                }
                else
                {
                    long computed = _rowsetStartOneBased + fetchOffset;
                    if (computed <= 0)
                    {
                        _rowsetStartOneBased = 0;
                        _rowsetLength = 0;
                        _afterEnd = false;
                        return false;
                    }
                    targetStartOneBased = computed;
                }
                break;

            default:
                return false;
        }

        if (_maxRows > 0 && targetStartOneBased > _maxRows)
        {
            _rowsetStartOneBased = 0;
            _rowsetLength = 0;
            _afterEnd = true;
            return false;
        }

        long zeroBased = targetStartOneBased - 1;
        if (!TrySeekTo(zeroBased, out fetchFailure))
        {
            _rowsetStartOneBased = 0;
            _rowsetLength = 0;
            _afterEnd = true;
            return false;
        }

        long available = 1;
        long maxAllowed = _maxRows > 0 ? Math.Min(reqSize, _maxRows - zeroBased) : reqSize;
        while (available < maxAllowed)
        {
            if (!TryAdvanceOne(out fetchFailure))
            {
                if (fetchFailure is not null)
                {
                    return false;
                }
                break;
            }
            available++;
        }

        if (available > 1 && !TrySeekTo(zeroBased, out fetchFailure))
        {
            return false;
        }

        _rowsetStartOneBased = targetStartOneBased;
        _rowsetLength = available;
        _afterEnd = false;
        startZeroBased = zeroBased;
        rowCount = available;
        return true;
    }

    private bool TryPositionForwardOnlyNext(
        long reqSize,
        out long startZeroBased,
        out long rowCount,
        out SqlFailure? fetchFailure)
    {
        startZeroBased = 0;
        rowCount = 0;
        fetchFailure = null;

        if (_afterEnd)
        {
            _rowsetLength = 0;
            return false;
        }

        long targetZeroBased = _rowsetStartOneBased <= 0 ? 0 : (_rowsetStartOneBased - 1) + _rowsetLength;
        if (_maxRows > 0 && targetZeroBased >= _maxRows)
        {
            _rowsetStartOneBased = 0;
            _rowsetLength = 0;
            _afterEnd = true;
            return false;
        }

        if (_selectRowIndex == -2)
        {
            _rowsetStartOneBased = 0;
            _rowsetLength = 0;
            _afterEnd = true;
            return false;
        }

        while (_selectRowIndex < targetZeroBased)
        {
            if (!TryAdvanceOne(out fetchFailure))
            {
                _rowsetStartOneBased = 0;
                _rowsetLength = 0;
                _afterEnd = true;
                return false;
            }
        }

        _rowsetStartOneBased = targetZeroBased + 1;
        startZeroBased = targetZeroBased;
        rowCount = _maxRows > 0 ? Math.Min(reqSize, _maxRows - targetZeroBased) : reqSize;
        _rowsetLength = 0;
        return true;
    }

    internal void SetActualForwardOnlyFetchedCount(long fetchedCount, bool hitEnd)
    {
        _rowsetLength = fetchedCount;
        if (fetchedCount == 0 && hitEnd)
        {
            _rowsetStartOneBased = 0;
            _afterEnd = true;
        }
    }

    /// <summary>
    /// Captures all column values of row <paramref name="rowInRowsetZeroBased"/> into the forward-only block cache
    /// when <c>ROW_ARRAY_SIZE &gt; 1</c> on a non-scrollable <see cref="SelectCursor"/> so <c>SQLGetData</c> and
    /// <c>SQLSetPos(SQL_POSITION)</c> can read any column of any row in the block.
    /// </summary>
    internal void CaptureForwardBlockRow(long maxRowsetCount, long rowInRowsetZeroBased)
    {
        if (_isScrollable || _inMemoryRows is not null || _cursor is null || maxRowsetCount <= 1)
        {
            return;
        }
        if (rowInRowsetZeroBased < 0 || rowInRowsetZeroBased >= maxRowsetCount)
        {
            return;
        }
        _forwardBlockCache ??= [];
        int colCount = Columns.Length;
        (OwnedVariant? Value, SqlFailure? Failure)[] rowCopy = new (OwnedVariant?, SqlFailure?)[colCount];
        // Register rowCopy before populating so Dispose/ClearForwardBlockCache cleans up partial allocations on throw.
        while (_forwardBlockCache.Count <= rowInRowsetZeroBased)
        {
            _forwardBlockCache.Add([]);
        }
        _forwardBlockCache[(int)rowInRowsetZeroBased] = rowCopy;

        for (int c = 0; c < colCount; c++)
        {
            if (_cursor.Read(c, out NativeVariant v, out SqlFailure? fail))
            {
                rowCopy[c] = (CloneVariant(in v), null);
            }
            else
            {
                rowCopy[c] = (null, fail);
            }
        }
    }

    private void ClearForwardBlockCache()
    {
        if (_forwardBlockCache is null)
        {
            return;
        }
        for (int r = 0; r < _forwardBlockCache.Count; r++)
        {
            (OwnedVariant? Value, SqlFailure? Failure)[] row = _forwardBlockCache[r];
            for (int c = 0; c < row.Length; c++)
            {
                row[c].Value?.Dispose();
                row[c] = default;
            }
        }
        _forwardBlockCache = null;
    }

    /// <summary>Advances the underlying cursor by one row, returning <see langword="false"/> at EOF or error.</summary>
    public bool TryAdvanceOne(out SqlFailure? fetchFailure)
    {
        fetchFailure = null;
        if (_selectRowIndex == -2)
        {
            return false;
        }
        if (_maxRows > 0 && _selectRowIndex + 1 >= _maxRows)
        {
            _selectRowIndex = -2;
            _knownTotalRows = true;
            _totalRows = _maxRows;
            return false;
        }

        if (_inMemoryRows is not null)
        {
            if (_selectRowIndex + 1 >= _totalRows)
            {
                _selectRowIndex = -2;
                return false;
            }
            _selectRowIndex++;
            return true;
        }

        MoveOutcome outcome = _cursor!.MoveNext();
        if (_cursor.FetchFailure is { } fail)
        {
            fetchFailure = fail;
            return false;
        }
        if (outcome != MoveOutcome.Moved || _cursor.Eof)
        {
            _knownTotalRows = true;
            _totalRows = _selectRowIndex + 1;
            _selectRowIndex = -2;
            return false;
        }

        _selectRowIndex++;
        return true;
    }

    public bool TrySeekTo(long targetZeroBased, out SqlFailure? fetchFailure)
    {
        fetchFailure = null;
        if (targetZeroBased < 0)
        {
            return false;
        }
        if (_maxRows > 0 && targetZeroBased >= _maxRows)
        {
            return false;
        }
        if (_inMemoryRows is not null)
        {
            if (targetZeroBased >= _totalRows)
            {
                _selectRowIndex = -2;
                return false;
            }
            _selectRowIndex = targetZeroBased;
            return true;
        }
        if (_selectRowIndex == targetZeroBased)
        {
            return true;
        }

        if (_selectRowIndex < 0)
        {
            MoveOutcome first = _cursor!.MoveFirst();
            if (_cursor.FetchFailure is { } f1)
            {
                fetchFailure = f1;
                return false;
            }
            if (first != MoveOutcome.Moved || _cursor.Eof)
            {
                _selectRowIndex = -2;
                _knownTotalRows = true;
                _totalRows = 0;
                return false;
            }
            _selectRowIndex = 0;
        }

        long delta = targetZeroBased - _selectRowIndex;
        if (delta == 0)
        {
            return true;
        }

        MoveOutcome moved = _cursor!.Move(delta);
        if (_cursor.FetchFailure is { } f2)
        {
            fetchFailure = f2;
            return false;
        }
        if (moved != MoveOutcome.Moved || _cursor.Eof || _cursor.Bof)
        {
            if (_cursor.Eof)
            {
                _selectRowIndex = -2;
            }
            else if (_cursor.Bof)
            {
                _selectRowIndex = -1;
            }
            return false;
        }
        _selectRowIndex = targetZeroBased;
        return true;
    }

    private bool EnsureTotalRows(out SqlFailure? fetchFailure)
    {
        fetchFailure = null;
        if (_knownTotalRows)
        {
            return true;
        }

        MoveOutcome last = _cursor!.MoveLast();
        if (_cursor.FetchFailure is { } fail)
        {
            fetchFailure = fail;
            return false;
        }
        if (last != MoveOutcome.Moved || _cursor.Eof)
        {
            _totalRows = 0;
            _selectRowIndex = -2;
            _knownTotalRows = true;
            return true;
        }

        long count = _cursor.RecordCount;
        if (_maxRows > 0 && count > _maxRows)
        {
            count = _maxRows;
        }
        _totalRows = count;
        _selectRowIndex = _cursor.RecordCount - 1;
        _knownTotalRows = true;
        return true;
    }

    public bool ReadColumn(int zeroBasedColumn, out NativeVariant value, out SqlFailure? failure)
    {
        if (_inMemoryRows is not null)
        {
            failure = null;
            if (_selectRowIndex < 0 || _selectRowIndex >= _inMemoryRows.Length)
            {
                value = default;
                return false;
            }
            object? cell = _inMemoryRows[_selectRowIndex][zeroBasedColumn];
            value = MaterializeCellVariant(cell);
            return true;
        }
        return _cursor!.Read(zeroBasedColumn, out value, out failure);
    }

    /// <summary>
    /// Reads column <paramref name="zeroBasedColumn"/> for row <paramref name="rowInRowsetZeroBased"/>
    /// (0-based within the current rowset, supporting <c>SQLGetData</c> with or without <c>SQLSetPos</c>).
    /// </summary>
    public bool ReadRowsetColumn(long rowInRowsetZeroBased, int zeroBasedColumn, out NativeVariant value, out SqlFailure? failure)
    {
        failure = null;
        if (_forwardBlockCache is not null &&
            rowInRowsetZeroBased >= 0 &&
            rowInRowsetZeroBased < _forwardBlockCache.Count)
        {
            (OwnedVariant? Value, SqlFailure? Failure)[] cachedRow = _forwardBlockCache[(int)rowInRowsetZeroBased];
            if (zeroBasedColumn >= 0 && zeroBasedColumn < cachedRow.Length)
            {
                (OwnedVariant? cachedOv, SqlFailure? cachedFail) = cachedRow[zeroBasedColumn];
                if (cachedFail is not null)
                {
                    value = default;
                    failure = cachedFail;
                    return false;
                }
                if (cachedOv is not null)
                {
                    value = *cachedOv.Pointer;
                    return true;
                }
            }
        }

        long targetZeroBased = (_rowsetStartOneBased - 1) + rowInRowsetZeroBased;
        if (_inMemoryRows is not null)
        {
            if (targetZeroBased < 0 || targetZeroBased >= _inMemoryRows.Length)
            {
                value = default;
                return false;
            }
            value = MaterializeCellVariant(_inMemoryRows[targetZeroBased][zeroBasedColumn]);
            return true;
        }

        if (_isScrollable && _selectRowIndex != targetZeroBased)
        {
            if (!TrySeekTo(targetZeroBased, out failure))
            {
                value = default;
                return false;
            }
        }

        return _cursor!.Read(zeroBasedColumn, out value, out failure);
    }

    private NativeVariant MaterializeCellVariant(object? cell)
    {
        _scratchVariant?.Dispose();
        _scratchVariant = cell switch
        {
            null => OwnedVariant.Null(),
            string s => OwnedVariant.FromText(s),
            short s16 => OwnedVariant.FromInt16(s16),
            int i32 => OwnedVariant.FromInt32(i32),
            long i64 => OwnedVariant.FromInt64(i64),
            bool b => OwnedVariant.FromBoolean(b),
            _ => OwnedVariant.FromText(cell.ToString() ?? string.Empty),
        };
        return *_scratchVariant.Pointer;
    }

    private static OwnedVariant CloneVariant(in NativeVariant value)
    {
        VarType vt = (VarType)value.Vt;
        switch (vt)
        {
            case VarType.Empty:
            case VarType.Null:
                return OwnedVariant.Null();
            case VarType.I2:
                return OwnedVariant.FromInt16(unchecked((short)value.Int64));
            case VarType.I4:
                return OwnedVariant.FromInt32(unchecked((int)value.Int64));
            case VarType.I8:
                return OwnedVariant.FromInt64(value.Int64);
            case VarType.UI1:
                return OwnedVariant.FromByte(unchecked((byte)value.Int64));
            case VarType.R4:
                {
                    int bits = unchecked((int)value.Int64);
                    return OwnedVariant.FromSingle(BitConverter.Int32BitsToSingle(bits));
                }
            case VarType.R8:
                return OwnedVariant.FromDouble(value.Double);
            case VarType.Currency:
                return OwnedVariant.FromCurrency(value.Int64);
            case VarType.Date:
                return OwnedVariant.FromDate(value.Double);
            case VarType.Bool:
                return OwnedVariant.FromBoolean(unchecked((short)value.Int64) != 0);
            case VarType.Decimal:
                return OwnedVariant.FromDecimal(OwnedVariant.ReadDecimal(in value));
            case VarType.Bstr:
                return value.Pointer == 0
                    ? OwnedVariant.NullBstr()
                    : OwnedVariant.FromBstrBytes(Bstrs.Bytes(value.Pointer));
            case VarType.Array | VarType.UI1:
                {
                    if (value.Pointer == 0)
                    {
                        return OwnedVariant.Null();
                    }
                    (int Lower, int Count)[] shape = SafeArrays.Shape(value.Pointer);
                    int len = shape.Length == 1 ? shape[0].Count : 0;
                    nint psa = SafeArrays.Create(VarType.UI1, (0, len));
                    if (len > 0)
                    {
                        void* src = SafeArrays.ElementPointer(value.Pointer, shape[0].Lower);
                        void* dst = SafeArrays.ElementPointer(psa, 0);
                        new ReadOnlySpan<byte>(src, len).CopyTo(new Span<byte>(dst, len));
                    }
                    return OwnedVariant.TakeArray(psa, VarType.UI1);
                }
            default:
                return OwnedVariant.Null();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        ClearForwardBlockCache();
        _scratchVariant?.Dispose();
        _scratchVariant = null;
        _cursor?.Dispose();
        _tempStore?.Dispose();
    }
}

/// <summary>
/// Data-at-execution ownership phases matching II-14 §34 Figure F-180 (<c>T-PLAT-62</c>, <c>ODBC-NEEDDATA</c>).
/// </summary>
internal enum OdbcDaePhase : byte
{
    NeedData = 1,
    Receiving = 2,
    Running = 3,
    Retiring = 4,
    Settled = 5,
}

/// <summary>One pending data-at-execution parameter slot tracked across <c>SQLParamData</c>/<c>SQLPutData</c>.</summary>
internal sealed class OdbcDaeEntry
{
    public OdbcDaeEntry(
        int setIndex,
        int paramOrdinalOneBased,
        nint opaqueToken,
        short valueType,
        short sqlParamType,
        long? declaredByteLength)
    {
        SetIndex = setIndex;
        ParamOrdinalOneBased = paramOrdinalOneBased;
        OpaqueToken = opaqueToken;
        ValueType = valueType;
        SqlParamType = sqlParamType;
        DeclaredByteLength = declaredByteLength;
    }

    public int SetIndex { get; }
    public int ParamOrdinalOneBased { get; }
    /// <summary>Caller-supplied opaque token (<c>SQL_DESC_DATA_PTR</c>); NEVER dereferenced by the driver (II-14 §34).</summary>
    public nint OpaqueToken { get; }
    public short ValueType { get; }
    public short SqlParamType { get; }
    public long? DeclaredByteLength { get; }

    public bool HasReceivedAnyPutData { get; set; }
    public bool IsNull { get; set; }
    public MemoryStream? StagingBytes { get; set; }
    public long AccumulatedBytes { get; set; }
}

/// <summary>
/// Owned cross-call data-at-execution operation retained by <see cref="OdbcStatementHandle"/> across
/// <c>SQLExecute</c>/<c>SQLExecDirectW</c> -> <c>SQLParamData</c> -> <c>SQLPutData</c> -> final <c>SQLParamData</c>
/// (II-14 §34 Figure F-180; <c>T-PLAT-62</c>, <c>ODBC-NEEDDATA</c>).
/// </summary>
internal sealed class OdbcDataAtExecOperation : IDisposable
{
    private const long MaxStagedBytes = 64L * 1024 * 1024; // 64 MiB bounded staging limit

    private bool _disposed;

    public OdbcDataAtExecOperation(
        OdbcPreparedStatement prepared,
        int paramSetCount,
        int paramCount,
        bool[] setIgnored,
        string?[] setPreErrors,
        int[] setPreErrorColumns,
        OwnedVariant?[][] stagedValues,
        List<OdbcDaeEntry> entries,
        nint paramStatusPtr,
        nint paramsProcessedPtr)
    {
        Prepared = prepared;
        ParamSetCount = paramSetCount;
        ParamCount = paramCount;
        SetIgnored = setIgnored;
        SetPreErrors = setPreErrors;
        SetPreErrorColumns = setPreErrorColumns;
        StagedValues = stagedValues;
        Entries = entries;
        ParamStatusPtr = paramStatusPtr;
        ParamsProcessedPtr = paramsProcessedPtr;
        Phase = OdbcDaePhase.NeedData;
        CurrentEntryIndex = -1;
    }

    public OdbcPreparedStatement Prepared { get; }
    public int ParamSetCount { get; }
    public int ParamCount { get; }
    public bool[] SetIgnored { get; }
    public string?[] SetPreErrors { get; }
    public int[] SetPreErrorColumns { get; }
    public OwnedVariant?[][] StagedValues { get; }
    public List<OdbcDaeEntry> Entries { get; }
    public nint ParamStatusPtr { get; }
    public nint ParamsProcessedPtr { get; }

    public OdbcDaePhase Phase { get; set; }
    public int CurrentEntryIndex { get; set; }
    public OdbcDaeEntry? CurrentEntry =>
        CurrentEntryIndex >= 0 && CurrentEntryIndex < Entries.Count ? Entries[CurrentEntryIndex] : null;

    public static bool TryAppendBytes(OdbcDaeEntry entry, ReadOnlySpan<byte> chunk, out string errorMessage)
    {
        try
        {
            long nextTotal = checked(entry.AccumulatedBytes + chunk.Length);
            if (nextTotal > MaxStagedBytes)
            {
                errorMessage = $"Data-at-execution staged size {nextTotal} exceeds bounded staging limit ({MaxStagedBytes} bytes).";
                return false;
            }
            entry.StagingBytes ??= new MemoryStream(Math.Max(chunk.Length, 64));
            if (!chunk.IsEmpty)
            {
                entry.StagingBytes.Write(chunk);
            }
            entry.AccumulatedBytes = nextTotal;
            errorMessage = string.Empty;
            return true;
        }
        catch (OverflowException)
        {
            errorMessage = "Data-at-execution byte total overflow.";
            return false;
        }
    }

    public void Retire()
    {
        Phase = OdbcDaePhase.Retiring;
        Dispose();
        Phase = OdbcDaePhase.Settled;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        for (int s = 0; s < StagedValues.Length; s++)
        {
            OwnedVariant?[] row = StagedValues[s];
            for (int p = 0; p < row.Length; p++)
            {
                if (row[p] is OwnedVariant ov)
                {
                    ov.Dispose();
                    row[p] = null;
                }
            }
        }
        foreach (OdbcDaeEntry entry in Entries)
        {
            entry.StagingBytes?.Dispose();
            entry.StagingBytes = null;
        }
    }
}

/// <summary>
/// Core ODBC 3.8 statement execution engine for <c>W-L6/bound-query-streams</c> (<c>nn75</c>; II-14 §§31–34;
/// <c>T-PLAT-59..62</c>; A-02 <c>R-ODBC-1</c>: <c>ODBC-ARRAY</c>, <c>ODBC-FETCH</c>, <c>ODBC-GETDATA</c>,
/// <c>ODBC-NEEDDATA</c>, <c>ODBC-DESC</c>).
/// </summary>
internal static unsafe class OdbcStatementExecutor
{
    public static short PrepareW(OdbcStatementHandle stmt, ushort* statementText, int textLengthChars)
    {
        stmt.Diagnostics.Clear();
        stmt.LastRefusalReason = null;

        if (stmt.State == OdbcStatementState.CursorOpen)
        {
            return stmt.Diagnostics.PostError("24000", 0, "Invalid cursor state: close the open cursor before SQLPrepareW.");
        }
        if (stmt.State is OdbcStatementState.NeedData or OdbcStatementState.SuspendedUnresolved || stmt.HasActiveOperation)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: statement has an active or unresolved operation.");
        }
        if (statementText is null)
        {
            return stmt.Diagnostics.PostError("HY009", 0, "Invalid use of null StatementText pointer.");
        }
        if (!TryReadUnicodeChars(statementText, textLengthChars, out string rawSql))
        {
            return stmt.Diagnostics.PostError("HY090", 0, $"Invalid SQLPrepareW TextLength {textLengthChars}.");
        }

        // A failed SQLPrepareW drops any previously prepared plan (ODBC 3.8).
        stmt.ResetPreparedPlan();

        if (!TryCompilePreparedStatement(stmt, rawSql, out OdbcPreparedStatement? prepared) || prepared is null)
        {
            return SQL_ERROR;
        }

        stmt.SetPreparedPlan(prepared, rawSql);
        return SQL_SUCCESS;
    }

    public static short ExecDirectW(OdbcStatementHandle stmt, ushort* statementText, int textLengthChars)
    {
        stmt.Diagnostics.Clear();
        stmt.LastRefusalReason = null;

        if (stmt.State == OdbcStatementState.CursorOpen)
        {
            return stmt.Diagnostics.PostError("24000", 0, "Invalid cursor state: close the open cursor before SQLExecDirectW.");
        }
        if (stmt.State is OdbcStatementState.NeedData or OdbcStatementState.SuspendedUnresolved || stmt.HasActiveOperation)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: statement has an active or unresolved operation.");
        }
        if (statementText is null)
        {
            return stmt.Diagnostics.PostError("HY009", 0, "Invalid use of null StatementText pointer.");
        }
        if (!TryReadUnicodeChars(statementText, textLengthChars, out string rawSql))
        {
            return stmt.Diagnostics.PostError("HY090", 0, $"Invalid SQLExecDirectW TextLength {textLengthChars}.");
        }

        // SQLExecDirectW replaces any prior prepared plan.
        stmt.ResetPreparedPlan();

        if (!TryCompilePreparedStatement(stmt, rawSql, out OdbcPreparedStatement? directPlan) || directPlan is null)
        {
            return SQL_ERROR;
        }

        short rc = ExecutePlan(stmt, directPlan, isPreparedExecution: false);
        if (rc != SQL_NEED_DATA)
        {
            // Keep directPlan alive while cursors are open on it, or dispose if no cursor opened.
            if (stmt.State == OdbcStatementState.CursorOpen)
            {
                stmt.AttachTransientPlan(directPlan);
            }
            else
            {
                directPlan.Dispose();
            }
        }
        return rc;
    }

    public static short Execute(OdbcStatementHandle stmt)
    {
        stmt.Diagnostics.Clear();
        stmt.LastRefusalReason = null;

        if (stmt.State == OdbcStatementState.CursorOpen)
        {
            return stmt.Diagnostics.PostError("24000", 0, "Invalid cursor state: close the open cursor before SQLExecute.");
        }
        if (stmt.State is OdbcStatementState.NeedData or OdbcStatementState.SuspendedUnresolved || stmt.HasActiveOperation)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: statement has an active or unresolved operation.");
        }
        if (!stmt.HasPreparedPlan || stmt.PreparedStatement is null)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: statement has not been prepared.");
        }

        return ExecutePlan(stmt, stmt.PreparedStatement, isPreparedExecution: true);
    }

    public static short BindCol(
        OdbcStatementHandle stmt,
        ushort columnNumber,
        short targetType,
        void* targetValuePtr,
        nint bufferLength,
        nint* strLenOrIndPtr)
    {
        if (stmt.HasActiveOperation)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: statement has an active operation.");
        }
        stmt.Diagnostics.Clear();
        stmt.LastRefusalReason = null;

        if (stmt.State is OdbcStatementState.NeedData or OdbcStatementState.SuspendedUnresolved)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: cannot bind columns while statement operation is active.");
        }
        if (columnNumber == 0)
        {
            stmt.LastRefusalReason = "NotModelled.OdbcBookmarkBinding";
            return stmt.Diagnostics.PostError("HYC00", 0, "Binding bookmark column 0 is not implemented.");
        }
        if (columnNumber > short.MaxValue)
        {
            return stmt.Diagnostics.PostError("07009", 0, $"Invalid column number {columnNumber}.");
        }
        if (bufferLength < 0)
        {
            return stmt.Diagnostics.PostError("HY090", 0, $"Invalid BufferLength {bufferLength}.");
        }
        if (targetValuePtr is not null || strLenOrIndPtr is not null)
        {
            if (!OdbcTypeMapping.IsRecognizedCValueType(targetType) || targetType is SQL_ARD_TYPE or SQL_APD_TYPE)
            {
                return stmt.Diagnostics.PostError("HY003", 0, $"Invalid TargetType {targetType}.");
            }
        }

        stmt.ActiveArd.BindColumnInternal(
            (short)columnNumber,
            targetType,
            (nint)targetValuePtr,
            bufferLength,
            (nint)strLenOrIndPtr);
        return SQL_SUCCESS;
    }

    public static short BindParameter(
        OdbcStatementHandle stmt,
        ushort parameterNumber,
        short inputOutputType,
        short valueType,
        short parameterType,
        nuint columnSize,
        short decimalDigits,
        void* parameterValuePtr,
        nint bufferLength,
        nint* strLenOrIndPtr)
    {
        if (stmt.HasActiveOperation)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: statement has an active operation.");
        }
        stmt.Diagnostics.Clear();
        stmt.LastRefusalReason = null;

        if (stmt.State is OdbcStatementState.NeedData or OdbcStatementState.SuspendedUnresolved)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: cannot bind parameters while statement operation is active.");
        }
        if (parameterNumber < 1 || parameterNumber > short.MaxValue)
        {
            return stmt.Diagnostics.PostError("07009", 0, $"Invalid parameter number {parameterNumber}.");
        }
        if (inputOutputType == SQL_PARAM_OUTPUT)
        {
            // r-odbc-1-dm/odbc-fetch-array-getdata-needdata-accdb: ACEODBC refuses SQL_PARAM_OUTPUT with HYC00 (native 106),
            // while admitting SQL_PARAM_INPUT and SQL_PARAM_INPUT_OUTPUT.
            return stmt.Diagnostics.PostError("HYC00", 106, "Optional feature not implemented");
        }
        if (inputOutputType is not (SQL_PARAM_INPUT or SQL_PARAM_INPUT_OUTPUT))
        {
            return stmt.Diagnostics.PostError("HY105", 0, $"Invalid InputOutputType {inputOutputType}.");
        }
        if (!OdbcTypeMapping.IsRecognizedCValueType(valueType) || valueType is SQL_ARD_TYPE or SQL_APD_TYPE)
        {
            return stmt.Diagnostics.PostError("HY003", 0, $"Invalid ValueType {valueType}.");
        }
        if (!OdbcTypeMapping.IsRecognizedSqlType(parameterType))
        {
            return stmt.Diagnostics.PostError("HY004", 0, $"Invalid ParameterType {parameterType}.");
        }
        if (bufferLength < 0)
        {
            return stmt.Diagnostics.PostError("HY090", 0, $"Invalid BufferLength {bufferLength}.");
        }
        if (parameterValuePtr is null && strLenOrIndPtr is null)
        {
            return stmt.Diagnostics.PostError("HY009", 0, "Invalid use of null ParameterValuePtr and StrLen_or_IndPtr.");
        }

        // Update both APD and IPD atomically after all validations succeeded.
        stmt.ActiveApd.BindParameterApdInternal(
            (short)parameterNumber,
            valueType,
            (nint)parameterValuePtr,
            bufferLength,
            (nint)strLenOrIndPtr);
        stmt.ImplicitIpd.BindParameterIpdInternal(
            (short)parameterNumber,
            inputOutputType,
            parameterType,
            columnSize,
            decimalDigits);
        return SQL_SUCCESS;
    }

    public static short NumResultCols(OdbcStatementHandle stmt, short* columnCountPtr)
    {
        if (stmt.HasActiveOperation)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: statement has an active operation.");
        }
        stmt.Diagnostics.Clear();
        stmt.LastRefusalReason = null;

        if (stmt.State is OdbcStatementState.Allocated or OdbcStatementState.NeedData or OdbcStatementState.SuspendedUnresolved)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: statement has not been prepared or executed.");
        }
        if (columnCountPtr is null)
        {
            return stmt.Diagnostics.PostError("HY009", 0, "Invalid use of null ColumnCountPtr.");
        }

        *columnCountPtr = stmt.ImplicitIrd.Count;
        return SQL_SUCCESS;
    }

    public static short DescribeColW(
        OdbcStatementHandle stmt,
        ushort columnNumber,
        ushort* columnName,
        short bufferLengthChars,
        short* nameLengthPtrChars,
        short* dataTypePtr,
        nuint* columnSizePtr,
        short* decimalDigitsPtr,
        short* nullablePtr)
    {
        if (stmt.HasActiveOperation)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: statement has an active operation.");
        }
        stmt.Diagnostics.Clear();
        stmt.LastRefusalReason = null;

        if (stmt.State is OdbcStatementState.Allocated or OdbcStatementState.NeedData or OdbcStatementState.SuspendedUnresolved)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: statement has not been prepared or executed.");
        }
        if (bufferLengthChars < 0)
        {
            return stmt.Diagnostics.PostError("HY090", 0, $"Invalid BufferLength {bufferLengthChars}.");
        }
        if (columnNumber < 1 || columnNumber > stmt.ImplicitIrd.Count)
        {
            return stmt.Diagnostics.PostError("07009", 0, $"Invalid column number {columnNumber}.");
        }

        OdbcDescriptorRecord rec = stmt.ImplicitIrd.TryGetRecord((short)columnNumber)!;
        if (dataTypePtr is not null)
        {
            *dataTypePtr = rec.ConciseType;
        }
        if (columnSizePtr is not null)
        {
            *columnSizePtr = rec.Length;
        }
        if (decimalDigitsPtr is not null)
        {
            *decimalDigitsPtr = rec.Scale;
        }
        if (nullablePtr is not null)
        {
            *nullablePtr = rec.Nullable;
        }

        bool truncated = WriteUnicodeChars(rec.Name, columnName, bufferLengthChars, nameLengthPtrChars);
        return truncated
            ? stmt.Diagnostics.PostWarning("01004", 0, "String data, right truncated.")
            : SQL_SUCCESS;
    }

    public static short ColAttributeW(
        OdbcStatementHandle stmt,
        ushort columnNumber,
        ushort fieldIdentifier,
        void* characterAttributePtr,
        short bufferLengthBytes,
        short* stringLengthPtrBytes,
        nint* numericAttributePtr)
    {
        if (stmt.HasActiveOperation)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: statement has an active operation.");
        }
        stmt.Diagnostics.Clear();
        stmt.LastRefusalReason = null;

        if (stmt.State is OdbcStatementState.Allocated or OdbcStatementState.NeedData or OdbcStatementState.SuspendedUnresolved)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: statement has not been prepared or executed.");
        }

        // Header-level count attributes ignore columnNumber.
        if (fieldIdentifier is (ushort)SQL_DESC_COUNT or SQL_COLUMN_COUNT)
        {
            if (numericAttributePtr is not null)
            {
                *numericAttributePtr = stmt.ImplicitIrd.Count;
            }
            return SQL_SUCCESS;
        }

        if (columnNumber < 1 || columnNumber > stmt.ImplicitIrd.Count)
        {
            return stmt.Diagnostics.PostError("07009", 0, $"Invalid column number {columnNumber}.");
        }

        OdbcDescriptorRecord rec = stmt.ImplicitIrd.TryGetRecord((short)columnNumber)!;

        // Character attributes (lengths in bytes per Windows SDK sqlucode.h).
        string? charValue = fieldIdentifier switch
        {
            (ushort)SQL_DESC_NAME or SQL_COLUMN_NAME => rec.Name,
            (ushort)SQL_DESC_LABEL => rec.Label,
            (ushort)SQL_DESC_BASE_COLUMN_NAME => rec.BaseColumnName,
            (ushort)SQL_DESC_BASE_TABLE_NAME => rec.BaseTableName,
            (ushort)SQL_DESC_TABLE_NAME => rec.TableName,
            (ushort)SQL_DESC_SCHEMA_NAME => rec.SchemaName,
            (ushort)SQL_DESC_CATALOG_NAME => rec.CatalogName,
            (ushort)SQL_DESC_TYPE_NAME => rec.TypeName,
            _ => null,
        };

        if (charValue is not null)
        {
            if (bufferLengthBytes < 0)
            {
                return stmt.Diagnostics.PostError("HY090", 0, $"Invalid BufferLength {bufferLengthBytes}.");
            }
            bool truncated = WriteUnicodeBytesSmallInt(charValue, characterAttributePtr, bufferLengthBytes, stringLengthPtrBytes);
            return truncated
                ? stmt.Diagnostics.PostWarning("01004", 0, "String data, right truncated.")
                : SQL_SUCCESS;
        }

        // Numeric attributes (written as 8-byte SQLLEN on Windows x64).
        nint numValue;
        switch (fieldIdentifier)
        {
            case (ushort)SQL_DESC_TYPE:
                numValue = rec.Type;
                break;
            case (ushort)SQL_DESC_CONCISE_TYPE:
                numValue = rec.ConciseType;
                break;
            case (ushort)SQL_DESC_DATETIME_INTERVAL_CODE:
                numValue = rec.DatetimeIntervalCode;
                break;
            case (ushort)SQL_DESC_LENGTH:
            case SQL_COLUMN_LENGTH:
                numValue = unchecked((nint)rec.Length);
                break;
            case (ushort)SQL_DESC_OCTET_LENGTH:
                numValue = rec.OctetLength;
                break;
            case (ushort)SQL_DESC_PRECISION:
            case SQL_COLUMN_PRECISION:
                numValue = rec.Precision;
                break;
            case (ushort)SQL_DESC_SCALE:
            case SQL_COLUMN_SCALE:
                numValue = rec.Scale;
                break;
            case (ushort)SQL_DESC_NUM_PREC_RADIX:
                numValue = rec.NumPrecRadix;
                break;
            case (ushort)SQL_DESC_NULLABLE:
            case SQL_COLUMN_NULLABLE:
                numValue = rec.Nullable;
                break;
            case (ushort)SQL_DESC_UNSIGNED:
                numValue = rec.Unsigned;
                break;
            case (ushort)SQL_DESC_FIXED_PREC_SCALE:
                numValue = rec.FixedPrecScale;
                break;
            case (ushort)SQL_DESC_UPDATABLE:
                numValue = rec.Updatable;
                break;
            case (ushort)SQL_DESC_AUTO_UNIQUE_VALUE:
                numValue = rec.AutoUniqueValue;
                break;
            case (ushort)SQL_DESC_CASE_SENSITIVE:
                numValue = rec.CaseSensitive;
                break;
            case (ushort)SQL_DESC_SEARCHABLE:
                numValue = rec.Searchable;
                break;
            case (ushort)SQL_DESC_DISPLAY_SIZE:
                numValue = rec.DisplaySize;
                break;
            case (ushort)SQL_DESC_UNNAMED:
                numValue = rec.Unnamed;
                break;
            default:
                return stmt.Diagnostics.PostError("HY091", 0, $"Invalid descriptor field identifier {fieldIdentifier}.");
        }

        if (numericAttributePtr is not null)
        {
            *numericAttributePtr = numValue;
        }
        return SQL_SUCCESS;
    }

    public static short NumParams(OdbcStatementHandle stmt, short* parameterCountPtr)
    {
        if (stmt.HasActiveOperation)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: statement has an active operation.");
        }
        stmt.Diagnostics.Clear();
        stmt.LastRefusalReason = null;

        if (stmt.State is OdbcStatementState.Allocated or OdbcStatementState.NeedData or OdbcStatementState.SuspendedUnresolved)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: statement has not been prepared.");
        }
        if (parameterCountPtr is null)
        {
            return stmt.Diagnostics.PostError("HY009", 0, "Invalid use of null ParameterCountPtr.");
        }

        OdbcPreparedStatement? plan = stmt.PreparedStatement ?? stmt.TransientPlan;
        *parameterCountPtr = plan is null ? (short)0 : (short)plan.ParameterCount;
        return SQL_SUCCESS;
    }

    public static short DescribeParam(
        OdbcStatementHandle stmt,
        ushort parameterNumber,
        short* dataTypePtr,
        nuint* parameterSizePtr,
        short* decimalDigitsPtr,
        short* nullablePtr)
    {
        if (stmt.HasActiveOperation)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: statement has an active operation.");
        }
        stmt.Diagnostics.Clear();
        stmt.LastRefusalReason = null;

        if (stmt.State is OdbcStatementState.Allocated or OdbcStatementState.NeedData or OdbcStatementState.SuspendedUnresolved)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: statement has not been prepared.");
        }
        OdbcPreparedStatement? plan = stmt.PreparedStatement ?? stmt.TransientPlan;
        if (plan is null || parameterNumber < 1 || parameterNumber > plan.ParameterCount)
        {
            return stmt.Diagnostics.PostError("07009", 0, $"Invalid parameter number {parameterNumber}.");
        }

        int boundIndex = plan.PositionalToBoundParamIndex.Length > 0
            ? plan.PositionalToBoundParamIndex[parameterNumber - 1]
            : parameterNumber - 1;
        QueryParameter param = plan.Parameters[boundIndex];
        (short sqlType, nuint size, short scale, short nullable) = OdbcTypeMapping.DescribeQueryParameter(param);

        if (dataTypePtr is not null) *dataTypePtr = sqlType;
        if (parameterSizePtr is not null) *parameterSizePtr = size;
        if (decimalDigitsPtr is not null) *decimalDigitsPtr = scale;
        if (nullablePtr is not null) *nullablePtr = nullable;
        return SQL_SUCCESS;
    }

    public static short RowCount(OdbcStatementHandle stmt, nint* rowCountPtr)
    {
        if (stmt.HasActiveOperation)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: statement has an active operation.");
        }
        stmt.Diagnostics.Clear();
        stmt.LastRefusalReason = null;

        if (stmt.State is not (OdbcStatementState.Executed or OdbcStatementState.CursorOpen))
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: statement has not been executed.");
        }
        if (rowCountPtr is null)
        {
            return stmt.Diagnostics.PostError("HY009", 0, "Invalid use of null RowCountPtr.");
        }

        // ODBC 3.8: returns affected row count for DML (>= 0), 0 for DDL, and -1 for SELECT (matching SQL_DIAG_ROW_COUNT).
        *rowCountPtr = stmt.LastRowCount;
        return SQL_SUCCESS;
    }

    public static short Fetch(OdbcStatementHandle stmt) =>
        FetchScroll(stmt, SQL_FETCH_NEXT, 0, fromSqlFetch: true);

    public static short FetchScroll(OdbcStatementHandle stmt, short fetchOrientation, nint fetchOffset, bool fromSqlFetch = false)
    {
        if (stmt.HasActiveOperation)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: statement has an active operation.");
        }
        stmt.Diagnostics.Clear();
        stmt.LastRefusalReason = null;

        if (stmt.State is OdbcStatementState.NeedData or OdbcStatementState.SuspendedUnresolved)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: statement operation is active or unresolved.");
        }
        if (stmt.State != OdbcStatementState.CursorOpen || stmt.ActiveCursor is null)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: no cursor is open on this statement.");
        }

        if (!fromSqlFetch)
        {
            if (fetchOrientation == SQL_FETCH_BOOKMARK)
            {
                stmt.LastRefusalReason = "NotModelled.OdbcBookmarkFetch";
                return stmt.Diagnostics.PostError("HYC00", 0, "SQL_FETCH_BOOKMARK is not implemented.");
            }
            if (fetchOrientation is not (SQL_FETCH_NEXT or SQL_FETCH_FIRST or SQL_FETCH_LAST or
                SQL_FETCH_PRIOR or SQL_FETCH_ABSOLUTE or SQL_FETCH_RELATIVE))
            {
                return stmt.Diagnostics.PostError("HY106", 0, $"Fetch type {fetchOrientation} out of range.");
            }
            if (!stmt.ActiveCursor.IsScrollable && fetchOrientation != SQL_FETCH_NEXT)
            {
                return stmt.Diagnostics.PostError("HY106", 0, "Fetch type out of range: forward-only cursor supports only SQL_FETCH_NEXT.");
            }
        }

        // Retire any active SQLGetData cursor whenever cursor position changes (II-14 §33).
        stmt.ActiveGetData = null;

        // Capture immutable ARD binding plan snapshot at start of fetch (II-14 §§31–32).
        OdbcBindingPlanSnapshot ardPlan = stmt.ActiveArd.CaptureBindingPlan();
        nuint rowArraySize = ardPlan.ArraySize;
        uint rowBindType = ardPlan.BindType;
        nint rowBindOffset = ardPlan.BindOffsetPtr != 0 ? *(nint*)ardPlan.BindOffsetPtr : 0;
        ushort* rowStatusPtr = (ushort*)stmt.ImplicitIrd.ArrayStatusPtr;
        nuint* rowsFetchedPtr = (nuint*)stmt.ImplicitIrd.RowsProcessedPtr;

        OdbcResultCursor cursor = stmt.ActiveCursor;
        if (!cursor.TryPositionRowset(fetchOrientation, fetchOffset, rowArraySize, out long startZeroBased, out long maxRowsetCount, out SqlFailure? posFailure))
        {
            if (posFailure is not null)
            {
                return PostSqlFailure(stmt, posFailure);
            }
            stmt.CurrentRowNumber = 0;
            stmt.Diagnostics.SetReturnCode(SQL_NO_DATA);
            return SQL_NO_DATA;
        }

        long rowsFetched = 0;
        long errorRows = 0;
        long warningRows = 0;
        long reqSlots = rowArraySize > (nuint)int.MaxValue ? int.MaxValue : (long)rowArraySize;

        for (long r = 0; r < maxRowsetCount; r++)
        {
            if (r > 0)
            {
                if (!cursor.TryAdvanceOne(out SqlFailure? stepFailure))
                {
                    if (stepFailure is not null)
                    {
                        return PostSqlFailure(stmt, stepFailure);
                    }
                    break;
                }
            }

            rowsFetched++;
            cursor.CaptureForwardBlockRow(maxRowsetCount, r);
            bool rowHadError = false;
            bool rowHadWarning = false;

            if (stmt.RetrieveData == SQL_RD_ON)
            {
                int colCount = cursor.Columns.Length;
                for (int s = 0; s < ardPlan.Slots.Length; s++)
                {
                    OdbcBoundSlot slot = ardPlan.Slots[s];
                    if (slot.Ordinal < 1 || slot.Ordinal > colCount)
                    {
                        continue;
                    }
                    if (slot.DataPtr == 0 && slot.IndicatorPtr == 0 && slot.OctetLengthPtr == 0)
                    {
                        continue;
                    }

                    OdbcColumnMetadata colMeta = cursor.Columns[slot.Ordinal - 1];
                    short resolvedCType = slot.ConciseType == SQL_C_DEFAULT
                        ? OdbcTypeMapping.ResolveDefaultCType(colMeta.ConciseType)
                        : slot.ConciseType;

                    nuint dataStride = rowBindType == SQL_BIND_BY_COLUMN
                        ? OdbcTypeMapping.GetColumnWiseValueStride(resolvedCType, slot.OctetLength)
                        : rowBindType;
                    nuint indStride = rowBindType == SQL_BIND_BY_COLUMN
                        ? (nuint)sizeof(nint)
                        : rowBindType;

                    if (!OdbcBufferAddressing.TryComputeCellAddress(slot.DataPtr, rowBindOffset, (nuint)r, dataStride, out nint dataAddr) ||
                        !OdbcBufferAddressing.TryComputeCellAddress(slot.OctetLengthPtr, rowBindOffset, (nuint)r, indStride, out nint lenAddr) ||
                        !OdbcBufferAddressing.TryComputeCellAddress(slot.IndicatorPtr, rowBindOffset, (nuint)r, indStride, out nint indAddr))
                    {
                        stmt.Diagnostics.PostError("22003", 0, "Checked buffer address overflow during row fetch.", rowNumber: (nint)(r + 1), columnNumber: slot.Ordinal);
                        rowHadError = true;
                        continue;
                    }

                    if (!cursor.ReadColumn(slot.Ordinal - 1, out NativeVariant val, out SqlFailure? readFail))
                    {
                        PostSqlFailure(stmt, readFail!, rowNumber: (nint)(r + 1), columnNumber: slot.Ordinal);
                        rowHadError = true;
                        continue;
                    }

                    OdbcTransferOutcome outcome = OdbcDataTransfer.WriteVariantToBuffer(
                        val,
                        colMeta,
                        resolvedCType,
                        dataAddr,
                        slot.OctetLength,
                        lenAddr,
                        indAddr,
                        slot.HasExplicitPrecisionScale,
                        slot.Precision,
                        slot.Scale);

                    if (outcome.ReturnCode == SQL_ERROR)
                    {
                        stmt.Diagnostics.PostError(outcome.SqlState, 0, outcome.Message, rowNumber: (nint)(r + 1), columnNumber: slot.Ordinal);
                        rowHadError = true;
                    }
                    else if (outcome.ReturnCode == SQL_SUCCESS_WITH_INFO)
                    {
                        stmt.Diagnostics.PostWarning(outcome.SqlState, 0, outcome.Message, rowNumber: (nint)(r + 1), columnNumber: slot.Ordinal);
                        rowHadWarning = true;
                    }
                }
            }

            if (rowStatusPtr is not null)
            {
                rowStatusPtr[r] = rowHadError
                    ? SQL_ROW_ERROR
                    : rowHadWarning
                        ? SQL_ROW_SUCCESS_WITH_INFO
                        : SQL_ROW_SUCCESS;
            }
            if (rowHadError)
            {
                errorRows++;
            }
            else if (rowHadWarning)
            {
                warningRows++;
            }
        }

        if (!cursor.IsScrollable)
        {
            cursor.SetActualForwardOnlyFetchedCount(rowsFetched, hitEnd: rowsFetched < maxRowsetCount);
        }

        if (rowsFetched == 0)
        {
            stmt.CurrentRowNumber = 0;
            stmt.Diagnostics.SetReturnCode(SQL_NO_DATA);
            return SQL_NO_DATA;
        }

        // Mark trailing unpopulated slots as SQL_ROW_NOROW without touching their value/indicator buffers (II-14 §32).
        if (rowStatusPtr is not null)
        {
            for (long r = rowsFetched; r < reqSlots; r++)
            {
                rowStatusPtr[r] = SQL_ROW_NOROW;
            }
        }
        if (rowsFetchedPtr is not null)
        {
            *rowsFetchedPtr = (nuint)rowsFetched;
        }

        stmt.CurrentRowNumber = (nuint)(startZeroBased + 1);

        if (errorRows == rowsFetched)
        {
            stmt.Diagnostics.SetReturnCode(SQL_ERROR);
            return SQL_ERROR;
        }
        if (errorRows > 0 || warningRows > 0)
        {
            stmt.Diagnostics.SetReturnCode(SQL_SUCCESS_WITH_INFO);
            return SQL_SUCCESS_WITH_INFO;
        }
        return SQL_SUCCESS;
    }

    public static short SetPos(
        OdbcStatementHandle stmt,
        nuint rowNumber,
        ushort operation,
        ushort lockType)
    {
        if (stmt.HasActiveOperation)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: statement has an active operation.");
        }
        stmt.Diagnostics.Clear();
        stmt.LastRefusalReason = null;

        if (stmt.State is OdbcStatementState.NeedData or OdbcStatementState.SuspendedUnresolved)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: statement operation is active or unresolved.");
        }
        if (stmt.State != OdbcStatementState.CursorOpen || stmt.ActiveCursor is null || stmt.ActiveCursor.CurrentRowsetLength == 0)
        {
            return stmt.Diagnostics.PostError("24000", 0, "Invalid cursor state: no current rowset is positioned.");
        }

        if (lockType is not (SQL_LOCK_NO_CHANGE or SQL_LOCK_EXCLUSIVE or SQL_LOCK_UNLOCK))
        {
            return stmt.Diagnostics.PostError("HY092", 0, $"Invalid SQLSetPos LockType {lockType}.");
        }
        if (lockType != SQL_LOCK_NO_CHANGE)
        {
            stmt.LastRefusalReason = $"NotModelled.OdbcSetPosLockType({lockType})";
            return stmt.Diagnostics.PostError("HYC00", 106, $"SQLSetPos LockType {lockType} is not supported; only SQL_LOCK_NO_CHANGE is supported.");
        }

        if (operation is not (SQL_POSITION or SQL_REFRESH or SQL_UPDATE or SQL_DELETE))
        {
            return stmt.Diagnostics.PostError("HY092", 0, $"Invalid SQLSetPos Operation {operation}.");
        }
        if (operation != SQL_POSITION)
        {
            stmt.LastRefusalReason = $"NotModelled.OdbcSetPosOperation({operation})";
            return stmt.Diagnostics.PostError("HYC00", 106, $"SQLSetPos Operation {operation} is not supported; only SQL_POSITION is supported.");
        }

        OdbcResultCursor cursor = stmt.ActiveCursor;
        if (rowNumber == 0 || rowNumber > (nuint)cursor.CurrentRowsetLength)
        {
            return stmt.Diagnostics.PostError("HY107", 0, $"Row value {rowNumber} out of range for current rowset length {cursor.CurrentRowsetLength}.");
        }

        // r-odbc-1-dm/odbc-fetch-array-getdata-needdata-accdb: position within the current block rowset for SQLGetData.
        cursor.PositionedRowInRowset = (long)rowNumber;
        stmt.CurrentRowNumber = (nuint)((cursor.CurrentRowsetStartOneBased - 1) + (long)rowNumber);
        stmt.ActiveGetData = null;
        return SQL_SUCCESS;
    }

    public static short GetData(
        OdbcStatementHandle stmt,
        ushort columnNumber,
        short targetType,
        void* targetValuePtr,
        nint bufferLength,
        nint* strLenOrIndPtr)
    {
        if (stmt.HasActiveOperation)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: statement has an active operation.");
        }
        stmt.Diagnostics.Clear();
        stmt.LastRefusalReason = null;

        if (stmt.State is OdbcStatementState.NeedData or OdbcStatementState.SuspendedUnresolved)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: statement operation is active or unresolved.");
        }
        if (stmt.State != OdbcStatementState.CursorOpen || stmt.ActiveCursor is null || stmt.ActiveCursor.CurrentRowsetLength == 0)
        {
            return stmt.Diagnostics.PostError("24000", 0, "Invalid cursor state: no current row is positioned.");
        }

        OdbcResultCursor cursor = stmt.ActiveCursor;
        long rowInRowset = cursor.PositionedRowInRowset;
        if (rowInRowset < 1 || rowInRowset > cursor.CurrentRowsetLength)
        {
            return stmt.Diagnostics.PostError("24000", 0, "Invalid cursor state: positioned row is outside the current rowset.");
        }
        if (columnNumber < 1 || columnNumber > cursor.Columns.Length)
        {
            return stmt.Diagnostics.PostError("07009", 0, $"Invalid column number {columnNumber}.");
        }
        if (bufferLength < 0)
        {
            return stmt.Diagnostics.PostError("HY090", 0, $"Invalid BufferLength {bufferLength}.");
        }
        if (targetValuePtr is null)
        {
            return stmt.Diagnostics.PostError("HY009", 0, "Invalid use of null TargetValuePtr.");
        }
        if (!OdbcTypeMapping.IsRecognizedCValueType(targetType) || targetType == SQL_APD_TYPE)
        {
            return stmt.Diagnostics.PostError("HY003", 0, $"Invalid TargetType {targetType}.");
        }

        OdbcColumnMetadata colMeta = cursor.Columns[columnNumber - 1];

        // Resolve SQL_ARD_TYPE and SQL_C_DEFAULT.
        short resolvedCType = targetType;
        bool hasExplicitNum = false;
        short explicitPrec = 18;
        short explicitScale = 0;
        if (resolvedCType == SQL_ARD_TYPE)
        {
            OdbcDescriptorRecord? ardRec = stmt.ActiveArd.TryGetRecord((short)columnNumber);
            resolvedCType = ardRec is not null ? ardRec.ConciseType : SQL_C_DEFAULT;
            if (ardRec is not null && ardRec.HasExplicitPrecisionScale)
            {
                hasExplicitNum = true;
                explicitPrec = ardRec.Precision;
                explicitScale = ardRec.Scale;
            }
        }
        if (resolvedCType == SQL_C_DEFAULT)
        {
            resolvedCType = OdbcTypeMapping.ResolveDefaultCType(colMeta.ConciseType);
        }

        long currentRowZeroBased = (cursor.CurrentRowsetStartOneBased - 1) + (rowInRowset - 1);
        OdbcGetDataCursor? active = stmt.ActiveGetData;

        // If continuing on the exact same (incarnation, row, column):
        if (active is not null && active.Matches(stmt.ExecutionIncarnation, currentRowZeroBased, (short)columnNumber))
        {
            if (active.Exhausted)
            {
                stmt.Diagnostics.SetReturnCode(SQL_NO_DATA);
                return SQL_NO_DATA;
            }
            if (active.ResolvedCType != resolvedCType)
            {
                return stmt.Diagnostics.PostError(
                    "07006",
                    0,
                    $"Restricted data type attribute violation: cannot switch SQLGetData TargetType mid-stream from {active.ResolvedCType} to {resolvedCType}.",
                    rowNumber: (nint)rowInRowset,
                    columnNumber: columnNumber);
            }
        }
        else
        {
            // Switching column or starting fresh retires any previous GetData cursor (II-14 §33).
            stmt.ActiveGetData = null;

            if (!cursor.ReadRowsetColumn(rowInRowset - 1, columnNumber - 1, out NativeVariant val, out SqlFailure? readFail))
            {
                return PostSqlFailure(stmt, readFail!, rowNumber: (nint)rowInRowset, columnNumber: columnNumber);
            }

            VarType vt = (VarType)val.Vt;
            if (vt is VarType.Null or VarType.Empty)
            {
                if (strLenOrIndPtr is null)
                {
                    return stmt.Diagnostics.PostError("22002", 0, "Indicator variable required but not supplied.", rowNumber: (nint)rowInRowset, columnNumber: columnNumber);
                }
                *strLenOrIndPtr = SQL_NULL_DATA;
                stmt.ActiveGetData = new OdbcGetDataCursor(stmt.ExecutionIncarnation, currentRowZeroBased, (short)columnNumber, resolvedCType, isNull: true, [])
                {
                    Exhausted = true,
                };
                return SQL_SUCCESS;
            }

            // Fixed-size types ignore BufferLength as a truncation bound (II-14 §33).
            if (!OdbcTypeMapping.IsVariableLengthCType(resolvedCType))
            {
                OdbcTransferOutcome fixedOutcome = OdbcDataTransfer.WriteVariantToBuffer(
                    val,
                    colMeta,
                    resolvedCType,
                    (nint)targetValuePtr,
                    bufferLength,
                    (nint)strLenOrIndPtr,
                    (nint)strLenOrIndPtr,
                    hasExplicitNum,
                    explicitPrec,
                    explicitScale);
                if (fixedOutcome.ReturnCode == SQL_ERROR)
                {
                    return stmt.Diagnostics.PostError(fixedOutcome.SqlState, 0, fixedOutcome.Message, rowNumber: (nint)rowInRowset, columnNumber: columnNumber);
                }

                stmt.ActiveGetData = new OdbcGetDataCursor(stmt.ExecutionIncarnation, currentRowZeroBased, (short)columnNumber, resolvedCType, isNull: false, [])
                {
                    Exhausted = true,
                };
                return fixedOutcome.ReturnCode == SQL_SUCCESS_WITH_INFO
                    ? stmt.Diagnostics.PostWarning(fixedOutcome.SqlState, 0, fixedOutcome.Message, rowNumber: (nint)rowInRowset, columnNumber: columnNumber)
                    : SQL_SUCCESS;
            }

            // Variable-length type (SQL_C_BINARY, SQL_C_WCHAR, SQL_C_CHAR): materialize owned stream decoupled from LV pins.
            if (!OdbcDataTransfer.TryMaterializeForGetData(val, colMeta, resolvedCType, out byte[] payload, out string matState, out string matMsg))
            {
                return stmt.Diagnostics.PostError(matState, 0, matMsg, rowNumber: (nint)rowInRowset, columnNumber: columnNumber);
            }

            active = new OdbcGetDataCursor(stmt.ExecutionIncarnation, currentRowZeroBased, (short)columnNumber, resolvedCType, isNull: false, payload);
            stmt.ActiveGetData = active;
        }

        // Stream next chunk from active OdbcGetDataCursor.
        return StreamNextGetDataChunk(stmt, active, targetValuePtr, bufferLength, strLenOrIndPtr, (nint)rowInRowset, columnNumber);
    }

    private static short StreamNextGetDataChunk(
        OdbcStatementHandle stmt,
        OdbcGetDataCursor active,
        void* targetValuePtr,
        nint bufferLength,
        nint* strLenOrIndPtr,
        nint rowNumber,
        ushort columnNumber)
    {
        int totalBytes = active.Payload.Length;
        int remainingBytes = totalBytes - active.ByteOffset;

        if (active.ResolvedCType == SQL_C_BINARY)
        {
            if (strLenOrIndPtr is not null)
            {
                *strLenOrIndPtr = remainingBytes;
            }

            int capBytes = (int)Math.Min(bufferLength, int.MaxValue);
            int copyBytes = Math.Min(remainingBytes, capBytes);
            if (copyBytes > 0)
            {
                active.Payload.AsSpan(active.ByteOffset, copyBytes)
                    .CopyTo(new Span<byte>(targetValuePtr, copyBytes));
                active.ByteOffset += copyBytes;
            }

            if (active.ByteOffset < totalBytes)
            {
                return stmt.Diagnostics.PostWarning("01004", 0, "Binary data, right truncated.", rowNumber: rowNumber, columnNumber: columnNumber);
            }

            active.Exhausted = true;
            return SQL_SUCCESS;
        }

        if (active.ResolvedCType == SQL_C_WCHAR)
        {
            if (strLenOrIndPtr is not null)
            {
                *strLenOrIndPtr = remainingBytes;
            }

            // Tiny buffer (< 2 bytes): cannot even write 2-byte NUL terminator without corrupting guard bytes!
            if (bufferLength < sizeof(ushort))
            {
                return stmt.Diagnostics.PostWarning(
                    "01004",
                    0,
                    "String data, right truncated: buffer smaller than wide NUL terminator.",
                    rowNumber: rowNumber,
                    columnNumber: columnNumber);
            }

            int capBytes = (int)Math.Min(bufferLength, int.MaxValue);
            int maxPayloadBytes = ((capBytes / sizeof(ushort)) - 1) * sizeof(ushort);
            int copyBytes = Math.Min(remainingBytes, maxPayloadBytes);

            if (copyBytes > 0)
            {
                active.Payload.AsSpan(active.ByteOffset, copyBytes)
                    .CopyTo(new Span<byte>(targetValuePtr, copyBytes));
                active.ByteOffset += copyBytes;
            }

            // Always write 2-byte UTF-16 NUL terminator immediately after copied payload units.
            *(ushort*)((byte*)targetValuePtr + copyBytes) = 0;

            if (active.ByteOffset < totalBytes)
            {
                return stmt.Diagnostics.PostWarning("01004", 0, "String data, right truncated.", rowNumber: rowNumber, columnNumber: columnNumber);
            }

            active.Exhausted = true;
            return SQL_SUCCESS;
        }

        // SQL_C_CHAR (1-byte NUL terminator).
        if (strLenOrIndPtr is not null)
        {
            *strLenOrIndPtr = remainingBytes;
        }

        if (bufferLength < 1)
        {
            return stmt.Diagnostics.PostWarning(
                "01004",
                0,
                "String data, right truncated: buffer smaller than NUL terminator.",
                rowNumber: rowNumber,
                columnNumber: columnNumber);
        }

        int ansiCap = (int)Math.Min(bufferLength, int.MaxValue);
        int maxAnsiPayload = ansiCap - 1;
        int copyAnsi = Math.Min(remainingBytes, maxAnsiPayload);

        if (copyAnsi > 0)
        {
            active.Payload.AsSpan(active.ByteOffset, copyAnsi)
                .CopyTo(new Span<byte>(targetValuePtr, copyAnsi));
            active.ByteOffset += copyAnsi;
        }
        *((byte*)targetValuePtr + copyAnsi) = 0;

        if (active.ByteOffset < totalBytes)
        {
            return stmt.Diagnostics.PostWarning("01004", 0, "String data, right truncated.", rowNumber: rowNumber, columnNumber: columnNumber);
        }

        active.Exhausted = true;
        return SQL_SUCCESS;
    }

    public static short ParamData(OdbcStatementHandle stmt, nint* valuePtrPtr)
    {
        if (stmt.HasActiveOperation)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: statement has an active operation.");
        }
        stmt.Diagnostics.Clear();
        stmt.LastRefusalReason = null;

        if (stmt.State != OdbcStatementState.NeedData || stmt.ActiveDae is null)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: statement is not in SQL_NEED_DATA state.");
        }

        OdbcDataAtExecOperation dae = stmt.ActiveDae;
        if (stmt.ParentConnection.State == OdbcConnectionState.Unresolved)
        {
            RetireDaeOnFailure(stmt, dae);
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: connection has an unresolved transaction outcome.");
        }

        // If currently receiving a parameter, finalize it first (II-14 §34 F-180: Receiving -> NeedData).
        if (dae.Phase == OdbcDaePhase.Receiving && dae.CurrentEntry is { } finished)
        {
            if (!finished.HasReceivedAnyPutData)
            {
                RetireDaeOnFailure(stmt, dae);
                return stmt.Diagnostics.PostError(
                    "HY010",
                    0,
                    "Function sequence error: SQLParamData called without supplying data via SQLPutData.",
                    rowNumber: finished.SetIndex + 1,
                    columnNumber: finished.ParamOrdinalOneBased);
            }

            if (!finished.IsNull && finished.DeclaredByteLength is long declared && finished.AccumulatedBytes != declared)
            {
                RetireDaeOnFailure(stmt, dae);
                string kind = finished.AccumulatedBytes < declared ? "short" : "excess";
                return stmt.Diagnostics.PostError(
                    "22001",
                    0,
                    $"Data-at-execution byte length mismatch ({kind}): declared {declared} bytes, received {finished.AccumulatedBytes} bytes.",
                    rowNumber: finished.SetIndex + 1,
                    columnNumber: finished.ParamOrdinalOneBased);
            }

            OwnedVariant? staged;
            if (finished.IsNull)
            {
                staged = OwnedVariant.Null();
            }
            else
            {
                ReadOnlySpan<byte> payload = finished.StagingBytes is { } ms
                    ? ms.GetBuffer().AsSpan(0, (int)ms.Length)
                    : ReadOnlySpan<byte>.Empty;

                if (!OdbcDataTransfer.TryConvertBytesToOwnedVariant(
                        finished.ValueType,
                        finished.SqlParamType,
                        payload,
                        out staged,
                        out string convState,
                        out string convMsg) || staged is null)
                {
                    RetireDaeOnFailure(stmt, dae);
                    return stmt.Diagnostics.PostError(
                        convState,
                        0,
                        convMsg,
                        rowNumber: finished.SetIndex + 1,
                        columnNumber: finished.ParamOrdinalOneBased);
                }
            }

            // Release staging buffer immediately once converted into OwnedVariant.
            finished.StagingBytes?.Dispose();
            finished.StagingBytes = null;
            dae.StagedValues[finished.SetIndex][finished.ParamOrdinalOneBased - 1] = staged;
            dae.Phase = OdbcDaePhase.NeedData;
        }

        // Advance to next pending DAE entry.
        int nextIndex = dae.CurrentEntryIndex + 1;
        if (nextIndex < dae.Entries.Count)
        {
            dae.CurrentEntryIndex = nextIndex;
            dae.Phase = OdbcDaePhase.Receiving;
            OdbcDaeEntry next = dae.Entries[nextIndex];
            if (valuePtrPtr is not null)
            {
                // Return caller's opaque token without dereferencing it (II-14 §34).
                *valuePtrPtr = next.OpaqueToken;
            }
            if (dae.ParamsProcessedPtr != 0)
            {
                // Update current 1-based parameter-set ordinal so caller can distinguish array rows (II-14 §34).
                *(nuint*)dae.ParamsProcessedPtr = (nuint)(next.SetIndex + 1);
            }
            stmt.Diagnostics.SetReturnCode(SQL_NEED_DATA);
            return SQL_NEED_DATA;
        }

        // All required DAE inputs accepted: NeedData -> Running -> Settled!
        dae.Phase = OdbcDaePhase.Running;
        bool isPreparedExec = stmt.HasPreparedPlan && ReferenceEquals(stmt.PreparedStatement, dae.Prepared);
        try
        {
            short rc = ExecuteStagedParameterSets(
                stmt,
                dae.Prepared,
                dae.ParamSetCount,
                dae.SetIgnored,
                dae.SetPreErrors,
                dae.SetPreErrorColumns,
                dae.StagedValues,
                dae.ParamStatusPtr,
                dae.ParamsProcessedPtr,
                isPreparedExecution: isPreparedExec);

            if (stmt.State == OdbcStatementState.CursorOpen && !isPreparedExec)
            {
                stmt.AttachTransientPlan(dae.Prepared);
            }
            dae.Retire();
            stmt.ActiveDae = null;
            return rc;
        }
        finally
        {
            if (stmt.ActiveDae is not null)
            {
                RetireDaeOnFailure(stmt, stmt.ActiveDae);
            }
        }
    }

    public static short PutData(OdbcStatementHandle stmt, void* dataPtr, nint strLenOrInd)
    {
        if (stmt.HasActiveOperation)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: statement has an active operation.");
        }
        stmt.Diagnostics.Clear();
        stmt.LastRefusalReason = null;

        if (stmt.State != OdbcStatementState.NeedData || stmt.ActiveDae is null)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: statement is not in SQL_NEED_DATA state.");
        }

        OdbcDataAtExecOperation dae = stmt.ActiveDae;
        if (stmt.ParentConnection.State == OdbcConnectionState.Unresolved)
        {
            RetireDaeOnFailure(stmt, dae);
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: connection has an unresolved transaction outcome.");
        }
        if (dae.Phase != OdbcDaePhase.Receiving || dae.CurrentEntry is not { } entry)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: call SQLParamData before SQLPutData.");
        }

        if (strLenOrInd == SQL_NULL_DATA)
        {
            if (entry.HasReceivedAnyPutData)
            {
                RetireDaeOnFailure(stmt, dae);
                return stmt.Diagnostics.PostError(
                    "HY020",
                    0,
                    "Attempt to concatenate a null value in SQLPutData.",
                    rowNumber: entry.SetIndex + 1,
                    columnNumber: entry.ParamOrdinalOneBased);
            }
            entry.HasReceivedAnyPutData = true;
            entry.IsNull = true;
            return SQL_SUCCESS;
        }

        if (strLenOrInd == SQL_DEFAULT_PARAM)
        {
            RetireDaeOnFailure(stmt, dae);
            if (entry.HasReceivedAnyPutData)
            {
                return stmt.Diagnostics.PostError(
                    "HY020",
                    0,
                    "Attempt to concatenate SQL_DEFAULT_PARAM with prior data in SQLPutData.",
                    rowNumber: entry.SetIndex + 1,
                    columnNumber: entry.ParamOrdinalOneBased);
            }
            return stmt.Diagnostics.PostError(
                "07S01",
                0,
                "Invalid use of default parameter in SQLPutData.",
                rowNumber: entry.SetIndex + 1,
                columnNumber: entry.ParamOrdinalOneBased);
        }

        // Reject any subsequent piece if prior piece was NULL (HY020).
        if (entry.HasReceivedAnyPutData && entry.IsNull)
        {
            RetireDaeOnFailure(stmt, dae);
            return stmt.Diagnostics.PostError(
                "HY020",
                0,
                "Attempt to concatenate a null value in SQLPutData.",
                rowNumber: entry.SetIndex + 1,
                columnNumber: entry.ParamOrdinalOneBased);
        }

        short resolvedCType = entry.ValueType == SQL_C_DEFAULT
            ? OdbcTypeMapping.ResolveDefaultCType(entry.SqlParamType)
            : entry.ValueType;

        // Reject pieced input for non-character / non-binary C types (HY019; II-14 §34).
        if (entry.HasReceivedAnyPutData && !OdbcTypeMapping.IsVariableLengthCType(resolvedCType))
        {
            RetireDaeOnFailure(stmt, dae);
            return stmt.Diagnostics.PostError(
                "HY019",
                0,
                "Non-character and non-binary data sent in pieces.",
                rowNumber: entry.SetIndex + 1,
                columnNumber: entry.ParamOrdinalOneBased);
        }

        int byteCount;
        if (!OdbcTypeMapping.IsVariableLengthCType(resolvedCType))
        {
            // ODBC 3.8 SQLPutData: StrLen_or_Ind is ignored for fixed-size C types (other than SQL_NULL_DATA / SQL_DEFAULT_PARAM).
            if (dataPtr is null)
            {
                RetireDaeOnFailure(stmt, dae);
                return stmt.Diagnostics.PostError("HY009", 0, "Invalid use of null DataPtr for fixed-size C type in SQLPutData.");
            }
            int fixedSize = OdbcTypeMapping.GetFixedCTypeByteSize(resolvedCType);
            if (fixedSize <= 0)
            {
                RetireDaeOnFailure(stmt, dae);
                return stmt.Diagnostics.PostError("07006", 0, $"Unsupported parameter C data type {resolvedCType} in SQLPutData.");
            }
            byteCount = fixedSize;
        }
        else if (strLenOrInd == SQL_NTS)
        {
            if (dataPtr is null)
            {
                RetireDaeOnFailure(stmt, dae);
                return stmt.Diagnostics.PostError("HY009", 0, "Invalid use of null DataPtr with SQL_NTS.");
            }
            if (resolvedCType == SQL_C_WCHAR)
            {
                byteCount = checked(MemoryMarshal.CreateReadOnlySpanFromNullTerminated((char*)dataPtr).Length * sizeof(ushort));
            }
            else if (resolvedCType == SQL_C_CHAR)
            {
                byteCount = MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)dataPtr).Length;
            }
            else
            {
                RetireDaeOnFailure(stmt, dae);
                return stmt.Diagnostics.PostError("HY090", 0, "SQL_NTS is valid only for character data in SQLPutData.");
            }
        }
        else if (strLenOrInd < 0 || strLenOrInd > int.MaxValue)
        {
            RetireDaeOnFailure(stmt, dae);
            return stmt.Diagnostics.PostError("HY090", 0, $"Invalid StrLen_or_Ind {strLenOrInd} in SQLPutData.");
        }
        else
        {
            byteCount = (int)strLenOrInd;
            if (byteCount > 0 && dataPtr is null)
            {
                RetireDaeOnFailure(stmt, dae);
                return stmt.Diagnostics.PostError("HY009", 0, "Invalid use of null DataPtr with positive byte length.");
            }
        }

        ReadOnlySpan<byte> chunk = byteCount > 0 ? new ReadOnlySpan<byte>(dataPtr, byteCount) : ReadOnlySpan<byte>.Empty;
        if (!OdbcDataAtExecOperation.TryAppendBytes(entry, chunk, out string appendErr))
        {
            RetireDaeOnFailure(stmt, dae);
            return stmt.Diagnostics.PostError("HY001", 0, appendErr, rowNumber: entry.SetIndex + 1, columnNumber: entry.ParamOrdinalOneBased);
        }

        entry.HasReceivedAnyPutData = true;
        return SQL_SUCCESS;
    }

    public static short MoreResults(OdbcStatementHandle stmt)
    {
        if (stmt.HasActiveOperation)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: statement has an active operation.");
        }
        stmt.Diagnostics.Clear();
        stmt.LastRefusalReason = null;

        if (stmt.State is OdbcStatementState.NeedData or OdbcStatementState.SuspendedUnresolved)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: statement operation is active or unresolved.");
        }

        // Close current result cursor and pop next queued cursor from parameter-array execution if available.
        stmt.ActiveGetData = null;
        stmt.ActiveCursor?.Dispose();
        stmt.ActiveCursor = null;
        stmt.CurrentRowNumber = 0;

        if (stmt.QueuedCursors.Count > 0)
        {
            OdbcResultCursor next = stmt.QueuedCursors.Dequeue();
            stmt.ActiveCursor = next;
            stmt.ExecutionIncarnation++;
            stmt.ImplicitIrd.PopulateIrd(next.Columns);
            stmt.SetStateCursorOpen();
            return SQL_SUCCESS;
        }

        stmt.CloseToPostExecutionState();
        stmt.Diagnostics.SetReturnCode(SQL_NO_DATA);
        return SQL_NO_DATA;
    }

    private static void RetireDaeOnFailure(OdbcStatementHandle stmt, OdbcDataAtExecOperation dae)
    {
        dae.Retire();
        stmt.ActiveDae = null;
        stmt.CloseToPostExecutionState();
    }

    private static bool TryCompilePreparedStatement(
        OdbcStatementHandle stmt,
        string rawSql,
        out OdbcPreparedStatement? prepared)
    {
        prepared = null;
        OdbcConnectionHandle dbc = stmt.ParentConnection;
        OdbcOpenDatabase? db = dbc.Database;
        if (db is null || dbc.State == OdbcConnectionState.Allocated)
        {
            stmt.Diagnostics.PostError("08003", 0, "Connection not open.");
            return false;
        }
        if (dbc.State == OdbcConnectionState.Unresolved)
        {
            stmt.Diagnostics.PostError(
                "HY010",
                0,
                "Function sequence error: connection has an unresolved transaction outcome.");
            return false;
        }

        // Refresh committed disk writes from sibling ODBC connections before binding (SQL_TXN_READ_COMMITTED).
        db.RefreshExternalCommittedWrites();

        OdbcPreprocessedSql pre = OdbcSqlPreprocessor.Preprocess(rawSql);
        if (pre.Classification == OdbcStatementClassification.Empty)
        {
            stmt.Diagnostics.PostError("42000", 0, "Empty SQL statement.");
            return false;
        }

        if (pre.Classification == OdbcStatementClassification.UnsupportedVerb)
        {
            stmt.LastRefusalReason = $"NotModelled.OdbcUnsupportedStatement({pre.LeadingKeyword})";
            stmt.Diagnostics.PostError(
                "HYC00",
                0,
                $"SQL statement verb '{pre.LeadingKeyword}' is not supported by the CalcDb ODBC driver.");
            return false;
        }

        if (pre.Classification is OdbcStatementClassification.DmlAction or OdbcStatementClassification.DdlStatement)
        {
            if (db.IsReadOnly)
            {
                stmt.LastRefusalReason = "NotModelled.OdbcReadOnlyMutation";
                stmt.Diagnostics.PostError(
                    "42000",
                    3027,
                    "Cannot update. Database or object is read-only.");
                return false;
            }

            if (pre.Classification == OdbcStatementClassification.DdlStatement)
            {
                string trimmedSql = rawSql.Trim();
                DdlStatement? ddl = DdlParser.Parse(trimmedSql, out SqlFailure? parseFail, allowAdoCheck: false);
                if (ddl is null)
                {
                    PostSqlFailure(stmt, parseFail!);
                    return false;
                }
                prepared = new OdbcPreparedStatement(pre, trimmedSql, ddl);
                return true;
            }

            BoundAction? boundAction = BoundAction.Prepare(pre.TranslatedSql, db.SqlSchemaDatabase, out SqlFailure? actionFail);
            if (boundAction is null)
            {
                PostSqlFailure(stmt, actionFail!);
                return false;
            }

            if (!TryBuildPositionalParamMap(stmt, pre.PositionalParameterNames, boundAction.Parameters, out int[] actionParamMap))
            {
                boundAction.Dispose();
                return false;
            }

            prepared = new OdbcPreparedStatement(pre, boundAction, actionParamMap);
            return true;
        }

        BoundSelect? bound = BoundSelect.Prepare(pre.TranslatedSql, db.SqlDatabase, out SqlFailure? bindFailure);
        if (bound is null)
        {
            PostSqlFailure(stmt, bindFailure!);
            return false;
        }

        if (!TryBuildPositionalParamMap(stmt, pre.PositionalParameterNames, bound.Parameters, out int[] positionalMap))
        {
            bound.Dispose();
            return false;
        }

        OdbcColumnMetadata[] cols = new OdbcColumnMetadata[bound.Columns.Count];
        for (int i = 0; i < bound.Columns.Count; i++)
        {
            cols[i] = OdbcTypeMapping.FromResultColumn(bound.Columns[i]);
        }

        prepared = new OdbcPreparedStatement(pre, bound, cols, positionalMap);
        return true;
    }

    private static bool TryBuildPositionalParamMap(
        OdbcStatementHandle stmt,
        string[] positionalParameterNames,
        IReadOnlyList<QueryParameter> boundParameters,
        out int[] positionalMap)
    {
        if (positionalParameterNames.Length > 0 && positionalParameterNames.Length != boundParameters.Count)
        {
            positionalMap = [];
            stmt.LastRefusalReason = "NotModelled.OdbcMixedNamedAndPositionalParameters";
            stmt.Diagnostics.PostError(
                "HYC00",
                0,
                "Mixing positional '?' markers with named Access parameters in the same ODBC statement is not supported.");
            return false;
        }

        positionalMap = new int[positionalParameterNames.Length];
        for (int i = 0; i < positionalParameterNames.Length; i++)
        {
            string targetName = positionalParameterNames[i];
            int idx = -1;
            for (int j = 0; j < boundParameters.Count; j++)
            {
                string key = boundParameters[j].Name;
                if (key is ['[', .., ']'])
                {
                    key = key[1..^1];
                }
                if (string.Equals(key, targetName, StringComparison.OrdinalIgnoreCase))
                {
                    idx = j;
                    break;
                }
            }
            if (idx < 0)
            {
                positionalMap = [];
                stmt.Diagnostics.PostError("HY000", 0, $"Internal error: positional parameter {i + 1} was not bound.");
                return false;
            }
            positionalMap[i] = idx;
        }
        return true;
    }

    private static short ExecutePlan(
        OdbcStatementHandle stmt,
        OdbcPreparedStatement plan,
        bool isPreparedExecution)
    {
        if (stmt.ParentConnection.State == OdbcConnectionState.Unresolved)
        {
            return stmt.Diagnostics.PostError(
                "HY010",
                0,
                "Function sequence error: connection has an unresolved transaction outcome.");
        }

        if (plan.Kind == OdbcPreparedStatementKind.Ddl)
        {
            return ExecuteDdlPlan(stmt, plan, isPreparedExecution);
        }

        // Capture immutable APD & IPD snapshots at execution start (II-14 §§31–32).
        OdbcBindingPlanSnapshot apdPlan = stmt.ActiveApd.CaptureBindingPlan();
        OdbcBindingPlanSnapshot ipdPlan = stmt.ImplicitIpd.CaptureBindingPlan();
        nint paramStatusPtr = stmt.ImplicitIpd.ArrayStatusPtr;
        nint paramsProcessedPtr = stmt.ImplicitIpd.RowsProcessedPtr;

        nuint paramSetSize = apdPlan.ArraySize;
        if (paramSetSize > 1)
        {
            // r-odbc-1-dm/odbc-txn-cancel-and-dml-accdb: ACEODBC refuses parameter arrays (SQL_ATTR_PARAMSET_SIZE > 1) with HYC00 (native 106).
            return stmt.Diagnostics.PostError("HYC00", 106, "Optional feature not implemented");
        }
        int paramSetCount = 1;
        uint paramBindType = apdPlan.BindType;
        nint paramBindOffset = apdPlan.BindOffsetPtr != 0 ? *(nint*)apdPlan.BindOffsetPtr : 0;
        ushort* paramOpPtr = (ushort*)apdPlan.ArrayStatusPtr;

        int requiredParams = plan.ParameterCount;
        if (requiredParams > apdPlan.Slots.Length)
        {
            return stmt.Diagnostics.PostError("07002", 0, $"COUNT field incorrect: query requires {requiredParams} parameter(s), only {apdPlan.Slots.Length} bound.");
        }
        for (int p = 0; p < requiredParams; p++)
        {
            OdbcBoundSlot apdSlot = apdPlan.Slots[p];
            if (apdSlot.DataPtr == 0 && apdSlot.IndicatorPtr == 0 && apdSlot.OctetLengthPtr == 0)
            {
                return stmt.Diagnostics.PostError("07002", 0, $"COUNT field incorrect: parameter {p + 1} is not bound.");
            }
        }

        bool[] setIgnored = new bool[paramSetCount];
        string?[] setPreErrors = new string?[paramSetCount];
        int[] setPreErrorCols = new int[paramSetCount];
        OwnedVariant?[][] stagedValues = new OwnedVariant?[paramSetCount][];
        List<OdbcDaeEntry> daeEntries = [];

        bool transferredToDae = false;
        try
        {
            for (int s = 0; s < paramSetCount; s++)
            {
                stagedValues[s] = new OwnedVariant?[requiredParams];

                if (paramOpPtr is not null && paramOpPtr[s] == SQL_PARAM_IGNORE)
                {
                    setIgnored[s] = true;
                    continue;
                }

                for (int p = 0; p < requiredParams; p++)
                {
                    OdbcBoundSlot apdSlot = apdPlan.Slots[p];
                    short sqlParamType = p < ipdPlan.Slots.Length && ipdPlan.Slots[p].ConciseType != SQL_UNKNOWN_TYPE
                        ? ipdPlan.Slots[p].ConciseType
                        : SQL_WVARCHAR;
                    short resolvedCType = apdSlot.ConciseType == SQL_C_DEFAULT
                        ? OdbcTypeMapping.ResolveDefaultCType(sqlParamType)
                        : apdSlot.ConciseType;

                    nuint dataStride = paramBindType == SQL_PARAM_BIND_BY_COLUMN
                        ? OdbcTypeMapping.GetColumnWiseValueStride(resolvedCType, apdSlot.OctetLength)
                        : paramBindType;
                    nuint indStride = paramBindType == SQL_PARAM_BIND_BY_COLUMN
                        ? (nuint)sizeof(nint)
                        : paramBindType;

                    // Compute indicator and octet-length addresses BEFORE DataPtr so opaque high-bit DAE tokens
                    // or uninitialized DataPtr on SQL_NULL_DATA never spuriously overflow TryComputeCellAddress!
                    if (!OdbcBufferAddressing.TryComputeCellAddress(apdSlot.IndicatorPtr, paramBindOffset, (nuint)s, indStride, out nint indAddr) ||
                        !OdbcBufferAddressing.TryComputeCellAddress(apdSlot.OctetLengthPtr, paramBindOffset, (nuint)s, indStride, out nint lenAddr))
                    {
                        FailSetPreError(s, p + 1, "22003|Checked buffer address overflow reading parameter indicator/length.", setPreErrors, setPreErrorCols, stagedValues, daeEntries);
                        break;
                    }

                    // ODBC 3.8 APD rules: separate SQL_DESC_INDICATOR_PTR and SQL_DESC_OCTET_LENGTH_PTR are honored independently.
                    if (indAddr != 0 && *(nint*)indAddr == SQL_NULL_DATA)
                    {
                        stagedValues[s][p] = OwnedVariant.Null();
                        continue;
                    }

                    bool hasLen = lenAddr != 0;
                    nint lenVal = hasLen ? *(nint*)lenAddr : 0;

                    if (hasLen && lenVal == SQL_NULL_DATA && lenAddr == indAddr)
                    {
                        stagedValues[s][p] = OwnedVariant.Null();
                        continue;
                    }

                    if (hasLen && (lenVal == SQL_DATA_AT_EXEC || lenVal <= SQL_LEN_DATA_AT_EXEC_OFFSET))
                    {
                        long? declaredLen = null;
                        if (lenVal <= SQL_LEN_DATA_AT_EXEC_OFFSET)
                        {
                            if (lenVal == nint.MinValue)
                            {
                                FailSetPreError(s, p + 1, "HY090|Invalid SQL_LEN_DATA_AT_EXEC value.", setPreErrors, setPreErrorCols, stagedValues, daeEntries);
                                break;
                            }
                            declaredLen = -(long)lenVal + SQL_LEN_DATA_AT_EXEC_OFFSET;
                        }

                        // Opaque token is the bound SQL_DESC_DATA_PTR (never dereferenced or address-shifted!).
                        daeEntries.Add(new OdbcDaeEntry(
                            setIndex: s,
                            paramOrdinalOneBased: p + 1,
                            opaqueToken: apdSlot.DataPtr,
                            valueType: apdSlot.ConciseType,
                            sqlParamType: sqlParamType,
                            declaredByteLength: declaredLen));
                        continue;
                    }

                    if (hasLen && lenVal == SQL_DEFAULT_PARAM)
                    {
                        FailSetPreError(s, p + 1, "07S01|Invalid use of default parameter: Access SQL parameters have no default values.", setPreErrors, setPreErrorCols, stagedValues, daeEntries);
                        break;
                    }

                    if (!OdbcBufferAddressing.TryComputeCellAddress(apdSlot.DataPtr, paramBindOffset, (nuint)s, dataStride, out nint dataAddr))
                    {
                        FailSetPreError(s, p + 1, "22003|Checked buffer address overflow reading parameter value.", setPreErrors, setPreErrorCols, stagedValues, daeEntries);
                        break;
                    }

                    if (!OdbcDataTransfer.TryReadParameterVariant(
                            apdSlot.ConciseType,
                            sqlParamType,
                            dataAddr,
                            apdSlot.OctetLength,
                            lenVal,
                            hasLen,
                            out OwnedVariant? ownedVal,
                            out string errState,
                            out string errMsg) || ownedVal is null)
                    {
                        FailSetPreError(s, p + 1, $"{errState}|{errMsg}", setPreErrors, setPreErrorCols, stagedValues, daeEntries);
                        break;
                    }

                    stagedValues[s][p] = ownedVal;
                }
            }

            if (daeEntries.Count > 0)
            {
                // Enter SQL_NEED_DATA state with an owned cross-call operation (II-14 §34 F-180).
                if (!stmt.TryTransitionTo(OdbcStatementState.NeedData, out string transState, out string transMsg))
                {
                    return stmt.Diagnostics.PostError(transState, 0, transMsg);
                }

                // If this came from SQLExecDirectW, attach transient plan to stmt rather than double-disposing in DAE.
                if (!isPreparedExecution)
                {
                    stmt.AttachTransientPlan(plan);
                }

                stmt.ActiveDae = new OdbcDataAtExecOperation(
                    plan,
                    paramSetCount,
                    requiredParams,
                    setIgnored,
                    setPreErrors,
                    setPreErrorCols,
                    stagedValues,
                    daeEntries,
                    paramStatusPtr,
                    paramsProcessedPtr);
                transferredToDae = true;
                stmt.Diagnostics.SetReturnCode(SQL_NEED_DATA);
                return SQL_NEED_DATA;
            }

            return ExecuteStagedParameterSets(
                stmt,
                plan,
                paramSetCount,
                setIgnored,
                setPreErrors,
                setPreErrorCols,
                stagedValues,
                paramStatusPtr,
                paramsProcessedPtr,
                isPreparedExecution);
        }
        finally
        {
            if (!transferredToDae)
            {
                for (int s = 0; s < stagedValues.Length; s++)
                {
                    OwnedVariant?[] row = stagedValues[s];
                    if (row is null) continue;
                    for (int p = 0; p < row.Length; p++)
                    {
                        if (row[p] is OwnedVariant ov)
                        {
                            ov.Dispose();
                            row[p] = null;
                        }
                    }
                }
            }
        }
    }

    private static short ExecuteDdlPlan(
        OdbcStatementHandle stmt,
        OdbcPreparedStatement plan,
        bool isPreparedExecution)
    {
        OdbcConnectionHandle dbc = stmt.ParentConnection;
        OdbcOpenDatabase? db = dbc.Database;
        if (db is null || dbc.State == OdbcConnectionState.Allocated)
        {
            return stmt.Diagnostics.PostError("08003", 0, "Connection not open.");
        }
        if (dbc.State == OdbcConnectionState.Unresolved)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: connection has an unresolved transaction outcome.");
        }
        if (db.IsReadOnly)
        {
            stmt.LastRefusalReason = "NotModelled.OdbcReadOnlyMutation";
            return stmt.Diagnostics.PostError("42000", 3027, "Cannot update. Database or object is read-only.");
        }

        // In manual-transaction mode, CREATE TABLE and DROP TABLE join a depth-1 transaction so rollback works cleanly.
        if (dbc.Autocommit == SQL_AUTOCOMMIT_OFF &&
            dbc.State == OdbcConnectionState.Connected &&
            plan.ParsedDdl is CreateTableStatement or DropTableStatement)
        {
            if (!OdbcTransactionManager.EnsureManualTransactionStarted(dbc, stmt))
            {
                return SQL_ERROR;
            }
        }

        stmt.ClearActiveCursors();
        stmt.LastParameterSetReceipts = [];
        (string dynFn, int dynCode) = DescribeDynamicFunction(plan);

        using OdbcOperationCancellationOwner opOwner = new(stmt.HandleValue, SQL_HANDLE_STMT, stmt.ExecutionIncarnation + 1);
        stmt.ActiveOperation = opOwner;
        try
        {
            stmt.ExecutionHook?.Invoke(OdbcExecutionStage.BeforeExecute, opOwner);
            if (opOwner.IsCancelRequested)
            {
                stmt.LastRowCount = 0;
                return RetireCanceledOperation(stmt, opOwner, dynFn, dynCode, clearBeforePost: true);
            }

            // Gate 4 Finding #2: refresh external writes & catalog BEFORE resolving DDL target tableDefPages.
            db.RefreshBeforeWrite(allPages: false);

            if (!ExternalSqlLockGuard.TryAcquireForDdl(
                    db.Session,
                    plan.NormalizedDdlSql!,
                    plan.ParsedDdl,
                    db.Transactions.WaitPolicy,
                    out List<ulong>? ddlLocks,
                    out SqlFailure? lockFailure,
                    onCatalogReloaded: db.InvalidateSqlCache))
            {
                opOwner.SettleFailed();
                stmt.LastRowCount = 0;
                stmt.CloseToPostExecutionState();
                return PostSqlFailure(stmt, lockFailure!);
            }

            ActionOutcome outcome;
            try
            {
                outcome = ActionExecutor.Execute(
                    plan.NormalizedDdlSql!,
                    db.SqlSchemaDatabase,
                    options: 128,
                    source: ActionErrorSource.Database,
                    cancellationToken: opOwner.Token);
                if (outcome.Succeeded && db.Transactions.Depth > 0 && ddlLocks is not null)
                {
                    db.TrackTxnExternalDdlLocks(ddlLocks);
                    ddlLocks = null;
                }
            }
            finally
            {
                ExternalSqlLockGuard.ReleaseDdlLocks(db.Session, ddlLocks);
            }

            if (!outcome.Succeeded)
            {
                if (db.Transactions.UnresolvedAttempts.Count > 0)
                {
                    dbc.CloseOpenCursorsForTransactionEnd();
                    dbc.State = OdbcConnectionState.Unresolved;
                    opOwner.SettleFailed();
                    stmt.LastRowCount = 0;
                    stmt.CloseToPostExecutionState();
                    stmt.Diagnostics.SetExecutionHeader(0, dynFn, dynCode);
                    return stmt.Diagnostics.PostError("08007", 0, $"Connection failure during DDL execution: {outcome.Failure!.Message}");
                }
                opOwner.SettleFailed();
                stmt.LastRowCount = 0;
                stmt.CloseToPostExecutionState();
                return PostSqlFailure(stmt, outcome.Failure!);
            }

            stmt.ExecutionHook?.Invoke(OdbcExecutionStage.AfterCommitBeforeSettle, opOwner);
            opOwner.SettleCompleted();

            stmt.ExecutionIncarnation++;
            stmt.LastRowCount = 0;
            stmt.ImplicitIrd.SetCountInternal(0);
            stmt.Diagnostics.SetExecutionHeader(0, dynFn, dynCode);
            if (!isPreparedExecution)
            {
                stmt.CloseToPostExecutionState();
            }
            stmt.SetStateExecuted();
            return SQL_SUCCESS;
        }
        finally
        {
            stmt.ActiveOperation = null;
            if (stmt.State == OdbcStatementState.SuspendedUnresolved)
            {
                stmt.CloseToPostExecutionState();
            }
        }
    }

    private static short ExecuteStagedParameterSets(
        OdbcStatementHandle stmt,
        OdbcPreparedStatement plan,
        int paramSetCount,
        bool[] setIgnored,
        string?[] setPreErrors,
        int[] setPreErrorCols,
        OwnedVariant?[][] stagedValues,
        nint paramStatusPtr,
        nint paramsProcessedPtr,
        bool isPreparedExecution)
    {
        if (plan.Kind == OdbcPreparedStatementKind.DmlAction)
        {
            return ExecuteStagedDmlSets(
                stmt,
                plan,
                paramSetCount,
                setIgnored,
                setPreErrors,
                setPreErrorCols,
                stagedValues,
                paramStatusPtr,
                paramsProcessedPtr,
                isPreparedExecution);
        }

        return ExecuteStagedSelectSets(
            stmt,
            plan,
            paramSetCount,
            setIgnored,
            setPreErrors,
            setPreErrorCols,
            stagedValues,
            paramStatusPtr,
            paramsProcessedPtr,
            isPreparedExecution);
    }

    private static short ExecuteStagedDmlSets(
        OdbcStatementHandle stmt,
        OdbcPreparedStatement plan,
        int paramSetCount,
        bool[] setIgnored,
        string?[] setPreErrors,
        int[] setPreErrorCols,
        OwnedVariant?[][] stagedValues,
        nint paramStatusPtr,
        nint paramsProcessedPtr,
        bool isPreparedExecution)
    {
        OdbcConnectionHandle dbc = stmt.ParentConnection;
        OdbcOpenDatabase? db = dbc.Database;
        if (db is null || dbc.State == OdbcConnectionState.Allocated)
        {
            return stmt.Diagnostics.PostError("08003", 0, "Connection not open.");
        }
        if (dbc.State == OdbcConnectionState.Unresolved)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: connection has an unresolved transaction outcome.");
        }
        if (db.IsReadOnly)
        {
            stmt.LastRefusalReason = "NotModelled.OdbcReadOnlyMutation";
            return stmt.Diagnostics.PostError("42000", 3027, "Cannot update. Database or object is read-only.");
        }

        BoundAction boundAction = plan.BoundAction!;
        // Start manual transaction lazily for standard DML when SQL_AUTOCOMMIT_OFF is set (SELECT ... INTO stays outside manual txn unless already in one).
        if (dbc.Autocommit == SQL_AUTOCOMMIT_OFF &&
            dbc.State == OdbcConnectionState.Connected &&
            boundAction.Kind != ActionKind.MakeTable)
        {
            if (!OdbcTransactionManager.EnsureManualTransactionStarted(dbc, stmt))
            {
                return SQL_ERROR;
            }
        }

        ushort* statusArr = (ushort*)paramStatusPtr;
        nuint* processedPtr = (nuint*)paramsProcessedPtr;
        stmt.ClearActiveCursors();
        (string dynFn, int dynCode) = DescribeDynamicFunction(plan);

        List<OdbcParameterSetReceipt> receipts = new(paramSetCount);
        int succeededSets = 0;
        int failedSets = 0;
        int processedSets = 0;
        long totalAffected = 0;

        using OdbcOperationCancellationOwner opOwner = new(stmt.HandleValue, SQL_HANDLE_STMT, stmt.ExecutionIncarnation + 1);
        stmt.ActiveOperation = opOwner;
        try
        {
            stmt.ExecutionHook?.Invoke(OdbcExecutionStage.BeforeExecute, opOwner);
            if (opOwner.IsCancelRequested)
            {
                for (int rem = 0; rem < paramSetCount; rem++)
                {
                    if (statusArr is not null) statusArr[rem] = SQL_PARAM_UNUSED;
                    receipts.Add(new OdbcParameterSetReceipt(rem, OdbcParameterSetDisposition.Canceled, 0, "HY008", 0, "Operation canceled."));
                }
                if (processedPtr is not null) *processedPtr = 0;
                stmt.LastRowCount = 0;
                stmt.LastParameterSetReceipts = receipts;
                return RetireCanceledOperation(stmt, opOwner, dynFn, dynCode, clearBeforePost: true);
            }

            db.RefreshBeforeWrite(allPages: false);

            for (int s = 0; s < paramSetCount; s++)
            {
                if (opOwner.IsCancelRequested)
                {
                    for (int rem = s; rem < paramSetCount; rem++)
                    {
                        if (statusArr is not null) statusArr[rem] = SQL_PARAM_UNUSED;
                        receipts.Add(new OdbcParameterSetReceipt(rem, OdbcParameterSetDisposition.Canceled, 0, "HY008", 0, "Operation canceled."));
                    }
                    if (processedPtr is not null) *processedPtr = (nuint)processedSets;
                    stmt.LastRowCount = (nint)totalAffected;
                    stmt.LastParameterSetReceipts = receipts;
                    return RetireCanceledOperation(stmt, opOwner, dynFn, dynCode, clearBeforePost: failedSets == 0);
                }

                processedSets++;

                if (setIgnored[s])
                {
                    if (statusArr is not null)
                    {
                        statusArr[s] = SQL_PARAM_UNUSED;
                    }
                    receipts.Add(new OdbcParameterSetReceipt(s, OdbcParameterSetDisposition.Ignored, 0, "00000", 0, string.Empty));
                    continue;
                }

                if (setPreErrors[s] is string preErr)
                {
                    failedSets++;
                    int sep = preErr.IndexOf('|');
                    string errState = sep > 0 ? preErr[..sep] : "HY000";
                    string errMsg = sep > 0 ? preErr[(sep + 1)..] : preErr;
                    stmt.Diagnostics.PostError(errState, 0, errMsg, rowNumber: s + 1, columnNumber: setPreErrorCols[s]);
                    if (statusArr is not null)
                    {
                        statusArr[s] = SQL_PARAM_ERROR;
                    }
                    receipts.Add(new OdbcParameterSetReceipt(s, OdbcParameterSetDisposition.Failed, 0, errState, 0, errMsg));
                    continue;
                }

                NativeVariant?[]? boundParams = null;
                int boundParamCount = boundAction.Parameters.Count;
                if (boundParamCount > 0)
                {
                    boundParams = new NativeVariant?[boundParamCount];
                    for (int p = 0; p < stagedValues[s].Length; p++)
                    {
                        int targetIdx = plan.PositionalToBoundParamIndex.Length > 0
                            ? plan.PositionalToBoundParamIndex[p]
                            : p;
                        boundParams[targetIdx] = stagedValues[s][p] is { } ov ? *ov.Pointer : null;
                    }
                }

                if (!ExternalSqlLockGuard.TryAcquireForAction(
                        db.Session,
                        db.ComSql,
                        boundAction,
                        boundParams,
                        db.Transactions.OverlayOf(db.Cache),
                        db.Transactions.WaitPolicy,
                        out List<ulong>? pageLocks,
                        out SqlFailure? lockFailure))
                {
                    failedSets++;
                    string mappedLockState = PostSqlFailureAndReturnState(stmt, lockFailure!, rowNumber: s + 1, columnNumber: SQL_NO_COLUMN_NUMBER);
                    if (statusArr is not null)
                    {
                        statusArr[s] = SQL_PARAM_ERROR;
                    }
                    receipts.Add(new OdbcParameterSetReceipt(s, OdbcParameterSetDisposition.Failed, 0, mappedLockState, lockFailure!.IsNotModelled ? 0 : lockFailure.Number, lockFailure.Message));
                    continue;
                }

                // Execute through shared CalcDb.Sql ActionExecutor with dbFailOnError (128) so each parameter set
                // enforces PK/unique/FK/NOT NULL/CHECK atomically while preserving earlier succeeded sets!
                ActionOutcome outcome;
                try
                {
                    outcome = ActionExecutor.Execute(
                        boundAction,
                        db.SqlSchemaDatabase,
                        options: 128,
                        parameters: boundParams,
                        source: ActionErrorSource.Database,
                        cancellationToken: opOwner.Token);
                    if (outcome.Succeeded && db.Transactions.Depth > 0 && pageLocks is not null)
                    {
                        db.TrackTxnExternalPageLocks(pageLocks);
                        pageLocks = null;
                    }
                }
                finally
                {
                    ExternalSqlLockGuard.ReleasePageLocks(db.Session, pageLocks);
                }

                if (!outcome.Succeeded)
                {
                    SqlFailure fail = outcome.Failure!;
                    if (fail.IsNotModelled && string.Equals(fail.NotModelled, "NotModelled.Canceled", StringComparison.Ordinal))
                    {
                        for (int rem = s; rem < paramSetCount; rem++)
                        {
                            if (statusArr is not null) statusArr[rem] = SQL_PARAM_UNUSED;
                            receipts.Add(new OdbcParameterSetReceipt(rem, OdbcParameterSetDisposition.Canceled, 0, "HY008", 0, "Operation canceled."));
                        }
                        if (processedPtr is not null) *processedPtr = (nuint)(processedSets - 1);
                        stmt.LastRowCount = (nint)totalAffected;
                        stmt.LastParameterSetReceipts = receipts;
                        return RetireCanceledOperation(stmt, opOwner, dynFn, dynCode, clearBeforePost: failedSets == 0);
                    }

                    if (db.Transactions.UnresolvedAttempts.Count > 0)
                    {
                        dbc.CloseOpenCursorsForTransactionEnd();
                        dbc.State = OdbcConnectionState.Unresolved;
                        if (statusArr is not null)
                        {
                            statusArr[s] = SQL_PARAM_ERROR;
                            for (int rem = s + 1; rem < paramSetCount; rem++)
                            {
                                statusArr[rem] = SQL_PARAM_UNUSED;
                            }
                        }
                        if (processedPtr is not null) *processedPtr = (nuint)processedSets;
                        receipts.Add(new OdbcParameterSetReceipt(s, OdbcParameterSetDisposition.Failed, 0, "08007", fail.Number, fail.Message));
                        for (int rem = s + 1; rem < paramSetCount; rem++)
                        {
                            receipts.Add(new OdbcParameterSetReceipt(rem, OdbcParameterSetDisposition.Unprocessed, 0, "00000", 0, string.Empty));
                        }
                        stmt.LastParameterSetReceipts = receipts;
                        stmt.LastRowCount = (nint)totalAffected;
                        opOwner.SettleFailed();
                        stmt.CloseToPostExecutionState();
                        stmt.Diagnostics.SetExecutionHeader((nint)totalAffected, dynFn, dynCode);
                        return stmt.Diagnostics.PostError("08007", fail.Number, $"Connection failure during DML execution: {fail.Message}", rowNumber: s + 1, columnNumber: SQL_NO_COLUMN_NUMBER);
                    }

                    failedSets++;
                    string mappedState = PostSqlFailureAndReturnState(stmt, fail, rowNumber: s + 1, columnNumber: SQL_NO_COLUMN_NUMBER);
                    if (statusArr is not null)
                    {
                        statusArr[s] = SQL_PARAM_ERROR;
                    }
                    receipts.Add(new OdbcParameterSetReceipt(s, OdbcParameterSetDisposition.Failed, 0, mappedState, fail.IsNotModelled ? 0 : fail.Number, fail.Message));
                    continue;
                }

                succeededSets++;
                totalAffected += outcome.RecordsAffected;
                if (statusArr is not null)
                {
                    statusArr[s] = SQL_PARAM_SUCCESS;
                }
                receipts.Add(new OdbcParameterSetReceipt(s, OdbcParameterSetDisposition.Succeeded, outcome.RecordsAffected, "00000", 0, string.Empty));
            }

            if (processedPtr is not null)
            {
                *processedPtr = (nuint)processedSets;
            }

            // F-181 row 3 race checkpoint: native DML effects are already accepted; a concurrent SQLCancel arriving here
            // succeeds alongside our settled outcome without rolling back or replaying accepted rows.
            stmt.ExecutionHook?.Invoke(OdbcExecutionStage.AfterCommitBeforeSettle, opOwner);

            stmt.LastParameterSetReceipts = receipts;
            stmt.LastRowCount = (nint)totalAffected;
            stmt.ImplicitIrd.SetCountInternal(0);
            stmt.Diagnostics.SetExecutionHeader((nint)totalAffected, dynFn, dynCode);

            if (succeededSets > 0)
            {
                opOwner.SettleCompleted();
                stmt.ExecutionIncarnation++;
                if (!isPreparedExecution)
                {
                    stmt.CloseToPostExecutionState();
                }
                stmt.SetStateExecuted();

                if (failedSets > 0)
                {
                    stmt.Diagnostics.SetReturnCode(SQL_SUCCESS_WITH_INFO);
                    return SQL_SUCCESS_WITH_INFO;
                }
                return SQL_SUCCESS;
            }

            if (failedSets > 0)
            {
                opOwner.SettleFailed();
                stmt.CloseToPostExecutionState();
                stmt.Diagnostics.SetReturnCode(SQL_ERROR);
                return SQL_ERROR;
            }

            // All sets ignored (SQL_PARAM_IGNORE).
            opOwner.SettleCompleted();
            stmt.ExecutionIncarnation++;
            if (!isPreparedExecution)
            {
                stmt.CloseToPostExecutionState();
            }
            stmt.SetStateExecuted();
            return SQL_SUCCESS;
        }
        finally
        {
            stmt.ActiveOperation = null;
            if (stmt.State == OdbcStatementState.SuspendedUnresolved)
            {
                stmt.CloseToPostExecutionState();
            }
        }
    }

    private static short ExecuteStagedSelectSets(
        OdbcStatementHandle stmt,
        OdbcPreparedStatement plan,
        int paramSetCount,
        bool[] setIgnored,
        string?[] setPreErrors,
        int[] setPreErrorCols,
        OwnedVariant?[][] stagedValues,
        nint paramStatusPtr,
        nint paramsProcessedPtr,
        bool isPreparedExecution)
    {
        OdbcConnectionHandle dbc = stmt.ParentConnection;
        OdbcOpenDatabase? db = dbc.Database;
        if (db is null || dbc.State == OdbcConnectionState.Allocated)
        {
            return stmt.Diagnostics.PostError("08003", 0, "Connection not open.");
        }
        if (dbc.State == OdbcConnectionState.Unresolved)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: connection has an unresolved transaction outcome.");
        }

        // Refresh committed disk writes from sibling ODBC connections before reading (SQL_TXN_READ_COMMITTED).
        db.RefreshExternalCommittedWrites();

        ushort* statusArr = (ushort*)paramStatusPtr;
        nuint* processedPtr = (nuint*)paramsProcessedPtr;

        // Clear any leftover cursors from prior calls.
        stmt.ClearActiveCursors();

        ResultKind resultKind = stmt.CursorScrollable == SQL_SCROLLABLE ? ResultKind.Snapshot : ResultKind.ForwardOnly;
        bool isScrollable = stmt.CursorScrollable == SQL_SCROLLABLE;

        List<OdbcResultCursor> openedCursors = [];
        List<OdbcParameterSetReceipt> receipts = new(paramSetCount);
        int succeededSets = 0;
        int failedSets = 0;
        int processedSets = 0;

        using OdbcOperationCancellationOwner opOwner = new(stmt.HandleValue, SQL_HANDLE_STMT, stmt.ExecutionIncarnation + 1);
        stmt.ActiveOperation = opOwner;
        try
        {
            stmt.ExecutionHook?.Invoke(OdbcExecutionStage.BeforeExecute, opOwner);
            if (opOwner.IsCancelRequested)
            {
                for (int rem = 0; rem < paramSetCount; rem++)
                {
                    if (statusArr is not null) statusArr[rem] = SQL_PARAM_UNUSED;
                    receipts.Add(new OdbcParameterSetReceipt(rem, OdbcParameterSetDisposition.Canceled, 0, "HY008", 0, "Operation canceled."));
                }
                if (processedPtr is not null) *processedPtr = 0;
                stmt.LastRowCount = -1;
                stmt.LastParameterSetReceipts = receipts;
                return RetireCanceledOperation(stmt, opOwner, "SELECT CURSOR", SQL_DIAG_SELECT_CURSOR, clearBeforePost: true);
            }

            BoundSelect boundSelect = plan.BoundSelect!;
            for (int s = 0; s < paramSetCount; s++)
            {
                if (opOwner.IsCancelRequested)
                {
                    for (int rem = s; rem < paramSetCount; rem++)
                    {
                        if (statusArr is not null) statusArr[rem] = SQL_PARAM_UNUSED;
                        receipts.Add(new OdbcParameterSetReceipt(rem, OdbcParameterSetDisposition.Canceled, 0, "HY008", 0, "Operation canceled."));
                    }
                    if (processedPtr is not null) *processedPtr = (nuint)processedSets;
                    stmt.LastRowCount = -1;
                    stmt.LastParameterSetReceipts = receipts;
                    return RetireCanceledOperation(stmt, opOwner, "SELECT CURSOR", SQL_DIAG_SELECT_CURSOR, clearBeforePost: failedSets == 0);
                }

                processedSets++;

                if (setIgnored[s])
                {
                    if (statusArr is not null)
                    {
                        statusArr[s] = SQL_PARAM_UNUSED;
                    }
                    receipts.Add(new OdbcParameterSetReceipt(s, OdbcParameterSetDisposition.Ignored, 0, "00000", 0, string.Empty));
                    continue;
                }

                if (setPreErrors[s] is string preErr)
                {
                    failedSets++;
                    int sep = preErr.IndexOf('|');
                    string errState = sep > 0 ? preErr[..sep] : "HY000";
                    string errMsg = sep > 0 ? preErr[(sep + 1)..] : preErr;
                    stmt.Diagnostics.PostError(errState, 0, errMsg, rowNumber: s + 1, columnNumber: setPreErrorCols[s]);
                    if (statusArr is not null)
                    {
                        statusArr[s] = SQL_PARAM_ERROR;
                    }
                    receipts.Add(new OdbcParameterSetReceipt(s, OdbcParameterSetDisposition.Failed, 0, errState, 0, errMsg));
                    continue;
                }

                // Map ODBC positional parameters into BoundSelect.Parameters order.
                NativeVariant?[]? boundParams = null;
                int boundParamCount = boundSelect.Parameters.Count;
                if (boundParamCount > 0)
                {
                    boundParams = new NativeVariant?[boundParamCount];
                    for (int p = 0; p < stagedValues[s].Length; p++)
                    {
                        int targetIdx = plan.PositionalToBoundParamIndex.Length > 0
                            ? plan.PositionalToBoundParamIndex[p]
                            : p;
                        boundParams[targetIdx] = stagedValues[s][p] is { } ov ? *ov.Pointer : null;
                    }
                }

                ISqlDatabase selectDb = ComHostSqlExecution.ResolveSelectDatabaseAndPlanCache(
                    db.SqlDatabase,
                    boundSelect,
                    db.ActivePlanCache,
                    out PreparedPlanCache? effectivePlanCache);
                SqlExecutionOptions execOptions = ComHostSqlExecution.CreateOnDemandOptions(effectivePlanCache);
                ISqlTempStore? tempStore = execOptions.TempStore;
                SelectCursor? cursor = null;
                try
                {
                    cursor = SelectCursor.Open(
                        boundSelect,
                        selectDb,
                        resultKind,
                        boundParams,
                        execOptions,
                        out SqlFailure? openFail,
                        cancellationToken: opOwner.Token);
                    if (cursor is null)
                    {
                        tempStore?.Dispose();
                        tempStore = null;
                        if (openFail is { IsNotModelled: true }
                            && string.Equals(openFail.NotModelled, "NotModelled.Canceled", StringComparison.Ordinal))
                        {
                            for (int rem = s; rem < paramSetCount; rem++)
                            {
                                if (statusArr is not null) statusArr[rem] = SQL_PARAM_UNUSED;
                                receipts.Add(new OdbcParameterSetReceipt(rem, OdbcParameterSetDisposition.Canceled, 0, "HY008", 0, "Operation canceled."));
                            }
                            if (processedPtr is not null) *processedPtr = (nuint)(processedSets - 1);
                            stmt.LastRowCount = -1;
                            stmt.LastParameterSetReceipts = receipts;
                            return RetireCanceledOperation(stmt, opOwner, "SELECT CURSOR", SQL_DIAG_SELECT_CURSOR, clearBeforePost: failedSets == 0);
                        }
                        failedSets++;
                        string mappedState = PostSqlFailureAndReturnState(stmt, openFail!, rowNumber: s + 1, columnNumber: SQL_NO_COLUMN_NUMBER);
                        if (statusArr is not null)
                        {
                            statusArr[s] = SQL_PARAM_ERROR;
                        }
                        receipts.Add(new OdbcParameterSetReceipt(s, OdbcParameterSetDisposition.Failed, 0, mappedState, openFail!.IsNotModelled ? 0 : openFail.Number, openFail.Message));
                        continue;
                    }

                    plan.RefreshColumnsFromCursor(cursor);
                    openedCursors.Add(new OdbcResultCursor(cursor, plan.Columns, isScrollable, stmt.MaxRows, tempStore));
                    cursor = null;
                    tempStore = null;
                }
                catch
                {
                    cursor?.Dispose();
                    tempStore?.Dispose();
                    throw;
                }
                succeededSets++;
                if (statusArr is not null)
                {
                    statusArr[s] = SQL_PARAM_SUCCESS;
                }
                receipts.Add(new OdbcParameterSetReceipt(s, OdbcParameterSetDisposition.Succeeded, -1, "00000", 0, string.Empty));
            }

            if (processedPtr is not null)
            {
                *processedPtr = (nuint)processedSets;
            }

            stmt.ExecutionHook?.Invoke(OdbcExecutionStage.AfterCommitBeforeSettle, opOwner);
            stmt.LastParameterSetReceipts = receipts;
            stmt.LastRowCount = -1;
            stmt.Diagnostics.SetExecutionHeader(-1, "SELECT CURSOR", SQL_DIAG_SELECT_CURSOR);

            if (openedCursors.Count > 0)
            {
                opOwner.SettleCompleted();
                stmt.ActiveCursor = openedCursors[0];
                for (int i = 1; i < openedCursors.Count; i++)
                {
                    stmt.QueuedCursors.Enqueue(openedCursors[i]);
                }
                openedCursors.Clear(); // Ownership transferred to stmt.

                stmt.ExecutionIncarnation++;
                stmt.ImplicitIrd.PopulateIrd(stmt.ActiveCursor.Columns);
                stmt.SetStateCursorOpen();

                if (failedSets > 0)
                {
                    stmt.Diagnostics.SetReturnCode(SQL_SUCCESS_WITH_INFO);
                    return SQL_SUCCESS_WITH_INFO;
                }
                return SQL_SUCCESS;
            }

            // No cursors opened: either all sets were ignored, or all non-ignored sets failed.
            if (failedSets > 0)
            {
                opOwner.SettleFailed();
                stmt.CloseToPostExecutionState();
                stmt.Diagnostics.SetReturnCode(SQL_ERROR);
                return SQL_ERROR;
            }

            // All sets ignored (SQL_PARAM_IGNORE).
            opOwner.SettleCompleted();
            if (!isPreparedExecution)
            {
                stmt.CloseToPostExecutionState();
            }
            stmt.SetStateExecuted();
            return SQL_SUCCESS;
        }
        finally
        {
            foreach (OdbcResultCursor orphan in openedCursors)
            {
                orphan.Dispose();
            }
            stmt.ActiveOperation = null;
            if (stmt.State == OdbcStatementState.SuspendedUnresolved)
            {
                stmt.CloseToPostExecutionState();
            }
        }
    }

    private static short RetireCanceledOperation(
        OdbcStatementHandle stmt,
        OdbcOperationCancellationOwner opOwner,
        string dynFn,
        int dynCode,
        bool clearBeforePost)
    {
        opOwner.TryBeginRetiringForCancel();
        stmt.SetStateSuspendedUnresolved();
        stmt.ExecutionHook?.Invoke(OdbcExecutionStage.DuringRetiring, opOwner);
        opOwner.SettleCanceled();
        stmt.CloseToPostExecutionState();
        if (clearBeforePost)
        {
            stmt.Diagnostics.Clear();
        }
        stmt.Diagnostics.SetExecutionHeader(stmt.LastRowCount, dynFn, dynCode);
        return stmt.Diagnostics.PostError("HY008", 0, "Operation canceled.");
    }

    private static (string DynamicFunction, int DynamicFunctionCode) DescribeDynamicFunction(OdbcPreparedStatement plan)
    {
        if (plan.Kind == OdbcPreparedStatementKind.Select)
        {
            return ("SELECT CURSOR", SQL_DIAG_SELECT_CURSOR);
        }
        if (plan.Kind == OdbcPreparedStatementKind.DmlAction && plan.BoundAction is { } act)
        {
            return act.Kind switch
            {
                ActionKind.InsertValues or ActionKind.InsertSelect or ActionKind.MakeTable => ("INSERT", SQL_DIAG_INSERT),
                ActionKind.Update => ("UPDATE WHERE", SQL_DIAG_UPDATE_WHERE),
                ActionKind.Delete => ("DELETE WHERE", SQL_DIAG_DELETE_WHERE),
                _ => (string.Empty, SQL_DIAG_UNKNOWN_STATEMENT),
            };
        }
        if (plan.Kind == OdbcPreparedStatementKind.Ddl && plan.ParsedDdl is { } ddl)
        {
            return ddl.Kind switch
            {
                DdlKind.CreateTable => ("CREATE TABLE", SQL_DIAG_CREATE_TABLE),
                DdlKind.DropTable => ("DROP TABLE", SQL_DIAG_DROP_TABLE),
                DdlKind.CreateIndex => ("CREATE INDEX", SQL_DIAG_CREATE_INDEX),
                DdlKind.DropIndex => ("DROP INDEX", SQL_DIAG_DROP_INDEX),
                DdlKind.AlterTable => ("ALTER TABLE", SQL_DIAG_ALTER_TABLE),
                DdlKind.CreateView => ("CREATE VIEW", SQL_DIAG_CREATE_VIEW),
                DdlKind.DropView => ("DROP VIEW", SQL_DIAG_DROP_VIEW),
                _ => (string.Empty, SQL_DIAG_UNKNOWN_STATEMENT),
            };
        }
        return (string.Empty, SQL_DIAG_UNKNOWN_STATEMENT);
    }

    private static void FailSetPreError(
        int setIndex,
        int columnOrdinal,
        string errorPayload,
        string?[] setPreErrors,
        int[] setPreErrorCols,
        OwnedVariant?[][] stagedValues,
        List<OdbcDaeEntry> daeEntries)
    {
        setPreErrors[setIndex] = errorPayload;
        setPreErrorCols[setIndex] = columnOrdinal;
        // Drop any DAE entries and dispose already-staged variants for this failed parameter set.
        for (int i = daeEntries.Count - 1; i >= 0; i--)
        {
            if (daeEntries[i].SetIndex == setIndex)
            {
                daeEntries[i].StagingBytes?.Dispose();
                daeEntries.RemoveAt(i);
            }
        }
        OwnedVariant?[] row = stagedValues[setIndex];
        for (int i = 0; i < row.Length; i++)
        {
            if (row[i] is OwnedVariant ov)
            {
                ov.Dispose();
                row[i] = null;
            }
        }
    }

    private static short PostSqlFailure(
        OdbcStatementHandle stmt,
        SqlFailure failure,
        nint rowNumber = SQL_NO_ROW_NUMBER,
        int columnNumber = SQL_NO_COLUMN_NUMBER)
    {
        PostSqlFailureAndReturnState(stmt, failure, rowNumber, columnNumber);
        return SQL_ERROR;
    }

    private static string PostSqlFailureAndReturnState(
        OdbcStatementHandle stmt,
        SqlFailure failure,
        nint rowNumber = SQL_NO_ROW_NUMBER,
        int columnNumber = SQL_NO_COLUMN_NUMBER)
    {
        if (failure.IsNotModelled)
        {
            stmt.LastRefusalReason = failure.NotModelled;
            stmt.Diagnostics.PostError(
                "HYC00",
                0,
                failure.Message,
                rowNumber: rowNumber,
                columnNumber: columnNumber);
            return "HYC00";
        }

        string sqlState = failure.Number switch
        {
            // Integrity constraint violations (PK/unique duplicate, null key, FK parent/child, NOT NULL, CHECK/validation, relationship drop).
            3022 or 3058 or 3200 or 3201 or 3281 or 3314 or 3316 or 3317 or 3383 => "23000",
            // Schema object existence errors.
            3010 => "42S01", // Base table already exists
            3078 or 3376 => "42S02", // Base table or view not found
            3284 => "42S11", // Index already exists
            3283 or 3372 => "42S12", // Index not found
            3191 or 3380 => "42S21", // Column already exists / duplicate field
            3381 => "42S22", // Column not found
            // Syntax, permission, and read-only access errors.
            3027 or 3073 or 3075 or 3086 or 3112 or 3131 or 3141 or 3290 or 3292 => "42000",
            // Parameter / conversion / overflow / concurrency errors.
            3061 => "07002", // Too few parameters
            3464 or 3421 => "22018", // Data type mismatch
            6 or 11 or 3349 => "22003", // Overflow / division by zero
            3045 or 3186 or 3188 or 3211 or 3218 or 3260 or 3261 or 3262 => "40001", // Serialization / lock conflict
            _ => "HY000",
        };
        stmt.Diagnostics.PostError(
            sqlState,
            failure.Number,
            failure.Message,
            rowNumber: rowNumber,
            columnNumber: columnNumber);
        return sqlState;
    }
}
