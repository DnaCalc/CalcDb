using System.Runtime.InteropServices;
using CalcDb.Com.Com;
using CalcDb.Format;
using CalcDb.Isam;

namespace CalcDb.Com.OleDb;

/// <summary>
/// OLE DB Rowset object (W-L5/factory-rowset, <c>mzxs</c>; II-14 §§27–29; R-OLEDB-1 <c>OLE-FETCH</c>, <c>OLE-ROWLIFE</c>,
/// <c>OLE-ACCESS</c>, <c>OLE-BUFFER</c>, <c>OLE-PROP</c>; <c>T-PLAT-51..53/55</c>).
/// Implements <c>IRowset</c>, <c>IRowsetInfo</c>, <c>IAccessor</c>, <c>IColumnsInfo</c>, and (when negotiated via
/// <c>DBPROP_IRowsetLocate</c> / <c>DBPROP_BOOKMARKS</c>) <c>IRowsetLocate</c> over real <see cref="TableCursor"/>
/// instances on <c>.accdb</c> and <c>.mdb</c> files. Cleanly refuses <c>IRowsetChange</c> and <c>IRowsetUpdate</c>
/// (<c>E_NOINTERFACE</c>) as explicit seams for <c>W-L5/commands-updates-consumers</c> (<c>wqqp</c>).
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "A COM object: its ISAM cursors end at the final Release (OnFinalRelease).")]
internal sealed unsafe class OleDbRowsetObject : ComObject
{
    private static readonly nint RowsetVtable = BuildRowsetVtable();
    private static readonly nint RowsetInfoVtable = BuildRowsetInfoVtable();
    private static readonly nint AccessorVtable = BuildAccessorVtable();
    private static readonly nint ColumnsInfoVtable = BuildColumnsInfoVtable();
    private static readonly nint RowsetLocateVtable = BuildRowsetLocateVtable();

    private sealed class LiveRowHandle
    {
        public LiveRowHandle(nuint handle, int rowIndex, RowId rowId)
        {
            Handle = handle;
            RowIndex = rowIndex;
            RowId = rowId;
            RefCount = 1;
        }

        public nuint Handle { get; }
        public int RowIndex { get; }
        public RowId RowId { get; }
        public uint RefCount { get; set; }
    }

    private readonly OleDbSessionObject _session;
    private readonly OleDbOpenDatabase _database;
    private readonly TableDefinition _table;
    private readonly TableCursor _fetchCursor;
    private readonly TableCursor _readCursor;
    private readonly OleDbRowsetProperties _properties;
    private readonly OleDbColumnSchema[] _columns;
    private readonly OleDbAccessorManager _accessors;

    // Ordered row identities populated lazily from _fetchCursor (honoring DBPROP_MAXROWS).
    private readonly List<RowId> _rows = [];
    private readonly Dictionary<RowId, int> _rowIndexById = [];
    private bool _cursorExhausted;
    private bool _cursorStarted;

    // Fetch position: 0 = before first row, _rows.Count (when exhausted) = past last row.
    private long _nextFetchIndex;

    // Process-unique monotonic HROW counter so handles from one rowset incarnation never collide with another (II-14 §29).
    private static long s_nextRowHandle;

    // Rowset-scoped HROW handle table.
    private readonly Dictionary<nuint, LiveRowHandle> _liveByHandle = [];
    private readonly Dictionary<RowId, LiveRowHandle> _liveByRowId = [];
    private bool _disposed;

    private OleDbRowsetObject(
        OleDbSessionObject session,
        OleDbOpenDatabase database,
        TableDefinition table,
        TableCursor fetchCursor,
        TableCursor readCursor,
        OleDbRowsetProperties properties)
        : base(RowsetVtable, RowsetInfoVtable, AccessorVtable, ColumnsInfoVtable, RowsetLocateVtable)
    {
        try
        {
            _session = session;
            _database = database;
            _table = table;
            _fetchCursor = fetchCursor;
            _readCursor = readCursor;
            _properties = properties;
            _columns = OleDbColumnSchema.Build(table, includeBookmark: properties.Bookmarks);
            _accessors = new OleDbAccessorManager(_columns, hasBookmark: properties.Bookmarks);
            _session.AddRef();
        }
        catch
        {
            AbortConstruction();
            throw;
        }
    }

    public OleDbRowsetProperties EffectiveProperties => _properties;
    public int LiveRowHandleCount => _liveByHandle.Count;
    public int LiveAccessorCount => _accessors.LiveAccessorCount;

    public static int Create(
        OleDbSessionObject session,
        OleDbOpenDatabase database,
        TableDefinition table,
        TableCursor fetchCursor,
        TableCursor readCursor,
        OleDbRowsetProperties properties,
        nint outer,
        in Guid iid,
        nint* result)
    {
        if (result is null)
        {
            readCursor.Dispose();
            fetchCursor.Dispose();
            return HResults.E_POINTER;
        }
        *result = 0;

        if (outer != 0 && iid != ComIids.IUnknown)
        {
            readCursor.Dispose();
            fetchCursor.Dispose();
            return OleDbHResults.DB_E_NOAGGREGATION;
        }

        OleDbRowsetObject rowset;
        try
        {
            rowset = new OleDbRowsetObject(session, database, table, fetchCursor, readCursor, properties);
        }
        catch
        {
            readCursor.Dispose();
            fetchCursor.Dispose();
            throw;
        }

        if (outer != 0)
        {
            return rowset.Aggregate(outer, iid, result);
        }
        return rowset.Publish(iid, result);
    }

    protected override int HeadFor(in Guid iid)
    {
        if (iid == OleDbIids.IRowset) return 0;
        if (iid == OleDbIids.IRowsetInfo) return 1;
        if (iid == OleDbIids.IAccessor) return 2;
        if (iid == OleDbIids.IColumnsInfo) return 3;
        // OLE-PROP QueryInterface agreement: IRowsetLocate is exposed iff negotiated via DBPROP_IRowsetLocate / DBPROP_BOOKMARKS.
        if (iid == OleDbIids.IRowsetLocate) return _properties.IRowsetLocate ? 4 : -1;
        // IRowsetChange / IRowsetUpdate intentionally refused (E_NOINTERFACE) until W-L5/commands-updates-consumers (wqqp).
        return -1;
    }

    protected override void OnFinalRelease()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _liveByHandle.Clear();
        _liveByRowId.Clear();
        _accessors.InvalidateAll();
        _readCursor.Dispose();
        _fetchCursor.Dispose();
        _session.Release();
    }

    private void EnsurePopulatedThrough(long targetIndexInclusive)
    {
        if (_cursorExhausted)
        {
            return;
        }
        int maxRows = _properties.MaxRows;
        while (targetIndexInclusive < 0 || _rows.Count <= targetIndexInclusive)
        {
            if (maxRows > 0 && _rows.Count >= maxRows)
            {
                _cursorExhausted = true;
                return;
            }

            MoveOutcome outcome;
            if (!_cursorStarted)
            {
                _cursorStarted = true;
                outcome = _fetchCursor.MoveFirst();
            }
            else
            {
                outcome = _fetchCursor.MoveNext();
            }

            if (outcome != MoveOutcome.Moved || _fetchCursor.CurrentRow is not { } rowId)
            {
                _cursorExhausted = true;
                return;
            }

            int idx = _rows.Count;
            _rows.Add(rowId);
            _rowIndexById[rowId] = idx;
        }
    }

    private void EnsureAllPopulated() => EnsurePopulatedThrough(-1);

    private bool TryAcquireRowHandle(int rowIndex, out nuint handle)
    {
        RowId rowId = _rows[rowIndex];
        if (_liveByRowId.TryGetValue(rowId, out LiveRowHandle? existing))
        {
            existing.RefCount = checked(existing.RefCount + 1);
            handle = existing.Handle;
            return true;
        }

        if (_properties.MaxOpenRows > 0 && _liveByHandle.Count >= _properties.MaxOpenRows)
        {
            handle = OleDbConstants.DB_NULL_HROW;
            return false;
        }

        nuint newHandle = (nuint)(ulong)Interlocked.Increment(ref s_nextRowHandle);
        var entry = new LiveRowHandle(newHandle, rowIndex, rowId);
        _liveByHandle[newHandle] = entry;
        _liveByRowId[rowId] = entry;
        handle = newHandle;
        return true;
    }

    // --- IRowset ---

    private int GetNextRowsCore(nuint chapter, long rowsOffset, long cRows, ulong* obtainedOut, nuint** handlesOut)
    {
        if (obtainedOut is null || handlesOut is null)
        {
            return HResults.E_INVALIDARG;
        }
        *obtainedOut = 0;

        if (chapter != OleDbConstants.DB_NULL_HCHAPTER)
        {
            return OleDbHResults.DB_E_BADCHAPTER;
        }

        // OLE-ROWLIFE: when DBPROP_CANHOLDROWS is false, calling GetNextRows while rows are held returns DB_E_ROWSNOTRELEASED.
        if (!_properties.CanHoldRows && _liveByHandle.Count > 0)
        {
            return OleDbHResults.DB_E_ROWSNOTRELEASED;
        }

        if (rowsOffset < 0 && !_properties.CanScrollBackwards)
        {
            return OleDbHResults.DB_E_CANTSCROLLBACKWARDS;
        }

        if (cRows < 0 && !_properties.CanFetchBackwards)
        {
            return OleDbHResults.DB_E_CANTFETCHBACKWARDS;
        }

        if (cRows == 0)
        {
            return HResults.S_OK;
        }

        bool backward = cRows < 0;
        ulong wanted = backward ? (ulong)(-(cRows + 1)) + 1UL : (ulong)cRows;
        if (wanted > int.MaxValue)
        {
            wanted = int.MaxValue;
        }

        if (backward)
        {
            EnsureAllPopulated();
        }

        long startIndex;
        Int128 candidate = (Int128)_nextFetchIndex + rowsOffset;
        if (backward)
        {
            // When fetching backward from current fetch position, only 0 < candidate <= _rows.Count lands on a row;
            // candidate > _rows.Count is past EOF and candidate <= 0 is at/before BOF (both return DB_S_ENDOFROWSET).
            if (_rows.Count == 0 || candidate <= 0)
            {
                _nextFetchIndex = 0;
                return OleDbHResults.DB_S_ENDOFROWSET;
            }
            if (candidate > _rows.Count)
            {
                _nextFetchIndex = _rows.Count;
                return OleDbHResults.DB_S_ENDOFROWSET;
            }
            startIndex = (long)(candidate - 1);
        }
        else
        {
            if (candidate < 0)
            {
                _nextFetchIndex = 0;
                return OleDbHResults.DB_S_ENDOFROWSET;
            }
            if (candidate > int.MaxValue)
            {
                EnsureAllPopulated();
                _nextFetchIndex = _rows.Count;
                return OleDbHResults.DB_S_ENDOFROWSET;
            }
            long target = (long)candidate;
            EnsurePopulatedThrough(target);
            if (target >= _rows.Count)
            {
                _nextFetchIndex = _rows.Count;
                return OleDbHResults.DB_S_ENDOFROWSET;
            }
            startIndex = target;
        }

        return FetchRange(startIndex, backward ? -1 : 1, (int)wanted, updateFetchPosition: true, obtainedOut, handlesOut);
    }

    private int FetchRange(long startIndex, int step, int wanted, bool updateFetchPosition, ulong* obtainedOut, nuint** handlesOut)
    {
        // Collect target indices first so we know exact allocation count before allocating or mutating handles (II-14 §29).
        var indices = new List<int>(Math.Min(wanted, 64));
        bool hitRowLimit = false;
        bool hitEnd = false;
        long cursorIdx = startIndex;

        // Track distinct new rows that would be opened for DBPROP_MAXOPENROWS without mutating live table prematurely.
        int maxOpen = _properties.MaxOpenRows;
        int projectedOpen = _liveByHandle.Count;
        HashSet<RowId>? pendingNewRows = maxOpen > 0 ? [] : null;

        for (int i = 0; i < wanted; i++)
        {
            if (cursorIdx < 0)
            {
                hitEnd = true;
                break;
            }
            EnsurePopulatedThrough(cursorIdx);
            if (cursorIdx >= _rows.Count)
            {
                hitEnd = true;
                break;
            }

            RowId rowId = _rows[(int)cursorIdx];
            if (maxOpen > 0 && !_liveByRowId.ContainsKey(rowId) && !pendingNewRows!.Contains(rowId))
            {
                if (projectedOpen >= maxOpen)
                {
                    hitRowLimit = true;
                    break;
                }
                pendingNewRows.Add(rowId);
                projectedOpen++;
            }

            indices.Add((int)cursorIdx);
            cursorIdx += step;
        }

        if (indices.Count == 0)
        {
            if (updateFetchPosition && !hitRowLimit)
            {
                _nextFetchIndex = step > 0 ? _rows.Count : 0;
            }
            return hitRowLimit ? OleDbHResults.DB_S_ROWLIMITEXCEEDED : OleDbHResults.DB_S_ENDOFROWSET;
        }

        // Allocate output HROW array via CoTaskMemAlloc only if caller passed *prghRows == null (OLE-FETCH).
        bool allocatedByProvider = *handlesOut is null;
        nuint* outArray = allocatedByProvider
            ? OleDbTaskMem.AllocZeroed<nuint>((nuint)indices.Count)
            : *handlesOut;
        if (outArray is null)
        {
            return OleDbHResults.E_OUTOFMEMORY;
        }

        for (int i = 0; i < indices.Count; i++)
        {
            _ = TryAcquireRowHandle(indices[i], out nuint hRow);
            outArray[i] = hRow;
        }

        if (allocatedByProvider)
        {
            *handlesOut = outArray;
        }
        *obtainedOut = (ulong)indices.Count;

        if (updateFetchPosition)
        {
            _nextFetchIndex = step > 0
                ? indices[^1] + 1
                : indices[^1];
        }

        if (hitRowLimit)
        {
            return OleDbHResults.DB_S_ROWLIMITEXCEEDED;
        }
        return hitEnd ? OleDbHResults.DB_S_ENDOFROWSET : HResults.S_OK;
    }

    private int GetDataCore(nuint hRow, nuint hAccessor, byte* pData)
    {
        if (!_liveByHandle.TryGetValue(hRow, out LiveRowHandle? entry))
        {
            return OleDbHResults.DB_E_BADROWHANDLE;
        }
        if (!_accessors.TryGet(hAccessor, out CompiledAccessor? accessor) || accessor is null)
        {
            return OleDbHResults.DB_E_BADACCESSORHANDLE;
        }

        // Position dedicated read cursor to the handle's RowId without disturbing _fetchCursor (II-14 §29).
        byte[] bookmark = TableBookmark.Encode(entry.RowId);
        if (_readCursor.SetBookmark(bookmark) is not null)
        {
            return OleDbHResults.DB_E_DELETEDROW;
        }

        return OleDbAccessorManager.ExecuteGetData(accessor, entry.RowId, _readCursor, pData);
    }

    private int AddRefRowsCore(ulong count, nuint* handles, uint* refCountsOut, uint* statusesOut)
    {
        if (count == 0)
        {
            return HResults.S_OK;
        }
        if (handles is null)
        {
            return HResults.E_INVALIDARG;
        }

        ulong ok = 0;
        ulong failed = 0;
        for (ulong i = 0; i < count; i++)
        {
            if (_liveByHandle.TryGetValue(handles[i], out LiveRowHandle? entry))
            {
                entry.RefCount = checked(entry.RefCount + 1);
                if (refCountsOut is not null) refCountsOut[i] = entry.RefCount;
                if (statusesOut is not null) statusesOut[i] = OleDbConstants.DBROWSTATUS_S_OK;
                ok++;
            }
            else
            {
                if (refCountsOut is not null) refCountsOut[i] = 0;
                if (statusesOut is not null) statusesOut[i] = OleDbConstants.DBROWSTATUS_E_INVALID;
                failed++;
            }
        }

        if (failed == 0) return HResults.S_OK;
        return ok > 0 ? OleDbHResults.DB_S_ERRORSOCCURRED : OleDbHResults.DB_E_ERRORSOCCURRED;
    }

    private int ReleaseRowsCore(ulong count, nuint* handles, uint* rowOptions, uint* refCountsOut, uint* statusesOut)
    {
        _ = rowOptions;
        if (count == 0)
        {
            return HResults.S_OK;
        }
        if (handles is null)
        {
            return HResults.E_INVALIDARG;
        }

        ulong ok = 0;
        ulong failed = 0;
        for (ulong i = 0; i < count; i++)
        {
            nuint h = handles[i];
            if (_liveByHandle.TryGetValue(h, out LiveRowHandle? entry))
            {
                uint remaining = entry.RefCount - 1;
                entry.RefCount = remaining;
                if (remaining == 0)
                {
                    _liveByHandle.Remove(h);
                    _liveByRowId.Remove(entry.RowId);
                }
                if (refCountsOut is not null) refCountsOut[i] = remaining;
                if (statusesOut is not null) statusesOut[i] = OleDbConstants.DBROWSTATUS_S_OK;
                ok++;
            }
            else
            {
                if (refCountsOut is not null) refCountsOut[i] = 0;
                if (statusesOut is not null) statusesOut[i] = OleDbConstants.DBROWSTATUS_E_INVALID;
                failed++;
            }
        }

        if (failed == 0) return HResults.S_OK;
        return ok > 0 ? OleDbHResults.DB_S_ERRORSOCCURRED : OleDbHResults.DB_E_ERRORSOCCURRED;
    }

    private int RestartPositionCore(nuint chapter)
    {
        if (chapter != OleDbConstants.DB_NULL_HCHAPTER)
        {
            return OleDbHResults.DB_E_BADCHAPTER;
        }
        if (!_properties.CanHoldRows && _liveByHandle.Count > 0)
        {
            return OleDbHResults.DB_E_ROWSNOTRELEASED;
        }
        _nextFetchIndex = 0;
        return HResults.S_OK;
    }

    // --- IColumnsInfo ---

    private int GetColumnInfoCore(ulong* countOut, DbColumnInfo** infoOut, char** stringsBufferOut)
    {
        if (countOut is null || infoOut is null || stringsBufferOut is null)
        {
            return HResults.E_INVALIDARG;
        }
        *countOut = 0;
        *infoOut = null;
        *stringsBufferOut = null;

        int count = _columns.Length;
        if (count == 0)
        {
            return HResults.S_OK;
        }

        int totalChars = 0;
        for (int i = 0; i < count; i++)
        {
            if (!string.IsNullOrEmpty(_columns[i].Name))
            {
                totalChars += _columns[i].Name.Length + 1;
            }
        }

        DbColumnInfo* infos = OleDbTaskMem.AllocZeroed<DbColumnInfo>((nuint)count);
        if (infos is null)
        {
            return OleDbHResults.E_OUTOFMEMORY;
        }
        char* strBuf = totalChars > 0 ? OleDbTaskMem.AllocZeroed<char>((nuint)totalChars) : null;
        if (totalChars > 0 && strBuf is null)
        {
            OleDbTaskMem.CoTaskMemFree(infos);
            return OleDbHResults.E_OUTOFMEMORY;
        }

        int charPos = 0;
        for (int i = 0; i < count; i++)
        {
            OleDbColumnSchema col = _columns[i];
            char* namePtr = null;
            if (strBuf is not null && !string.IsNullOrEmpty(col.Name))
            {
                namePtr = strBuf + charPos;
                col.Name.AsSpan().CopyTo(new Span<char>(namePtr, col.Name.Length));
                namePtr[col.Name.Length] = '\0';
                charPos += col.Name.Length + 1;
            }

            infos[i].Name = namePtr;
            infos[i].TypeInfo = 0;
            infos[i].Ordinal = col.Ordinal;
            infos[i].Flags = col.Flags;
            infos[i].ColumnSize = col.ColumnSize;
            infos[i].Type = col.DbType;
            infos[i].Precision = col.Precision;
            infos[i].Scale = col.Scale;
            infos[i].ColumnId = namePtr is not null
                ? DbId.FromName(namePtr)
                : new DbId { Kind = OleDbConstants.DBKIND_PROPID, PropId = (uint)col.Ordinal };
        }

        *countOut = (ulong)count;
        *infoOut = infos;
        *stringsBufferOut = strBuf;
        return HResults.S_OK;
    }

    private int MapColumnIdsCore(ulong idCount, DbId* columnIds, ulong* ordinalsOut)
    {
        if (idCount == 0)
        {
            return HResults.S_OK;
        }
        if (columnIds is null || ordinalsOut is null)
        {
            return HResults.E_INVALIDARG;
        }

        ulong matched = 0;
        for (ulong i = 0; i < idCount; i++)
        {
            ref DbId id = ref columnIds[i];
            ulong found = OleDbConstants.DB_INVALIDCOLUMN;

            if (id.TryReadName() is { Length: > 0 } name)
            {
                for (int c = 0; c < _columns.Length; c++)
                {
                    if (!_columns[c].IsBookmark && string.Equals(_columns[c].Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        found = _columns[c].Ordinal;
                        break;
                    }
                }
            }
            else if (id.Kind is OleDbConstants.DBKIND_PROPID or OleDbConstants.DBKIND_GUID_PROPID or OleDbConstants.DBKIND_PGUID_PROPID
                && id.HasValidGuidForDefaultSet())
            {
                for (int c = 0; c < _columns.Length; c++)
                {
                    if (_columns[c].Ordinal == id.PropId)
                    {
                        found = _columns[c].Ordinal;
                        break;
                    }
                }
            }

            ordinalsOut[i] = found;
            if (found != OleDbConstants.DB_INVALIDCOLUMN)
            {
                matched++;
            }
        }

        if (matched == idCount) return HResults.S_OK;
        return matched > 0 ? OleDbHResults.DB_S_ERRORSOCCURRED : OleDbHResults.DB_E_ERRORSOCCURRED;
    }

    // --- IRowsetLocate (exposed only when EffectiveProperties.IRowsetLocate == true) ---

    private enum BookmarkResolution : byte
    {
        Invalid,
        Row,
        EmptyRowsetStandard,
    }

    private BookmarkResolution ResolveBookmark(ulong cbBookmark, byte* pBookmark, out int rowIndex, out byte standardTag)
    {
        rowIndex = -1;
        standardTag = 0;
        if (cbBookmark == 0 || pBookmark is null)
        {
            return BookmarkResolution.Invalid;
        }
        EnsureAllPopulated();
        if (cbBookmark == 1)
        {
            if (pBookmark[0] == OleDbConstants.DBBMK_FIRST)
            {
                standardTag = OleDbConstants.DBBMK_FIRST;
                if (_rows.Count == 0) return BookmarkResolution.EmptyRowsetStandard;
                rowIndex = 0;
                return BookmarkResolution.Row;
            }
            if (pBookmark[0] == OleDbConstants.DBBMK_LAST)
            {
                standardTag = OleDbConstants.DBBMK_LAST;
                if (_rows.Count == 0) return BookmarkResolution.EmptyRowsetStandard;
                rowIndex = _rows.Count - 1;
                return BookmarkResolution.Row;
            }
            return BookmarkResolution.Invalid;
        }
        if (cbBookmark == 8 && OleDbBookmark.TryDecode(new ReadOnlySpan<byte>(pBookmark, 8), out RowId rowId)
            && _rowIndexById.TryGetValue(rowId, out int idx))
        {
            rowIndex = idx;
            return BookmarkResolution.Row;
        }
        return BookmarkResolution.Invalid;
    }

    private int CompareBookmarksCore(nuint chapter, ulong cb1, byte* bm1, ulong cb2, byte* bm2, uint* comparisonOut)
    {
        if (comparisonOut is null || bm1 is null || bm2 is null)
        {
            return HResults.E_INVALIDARG;
        }
        if (chapter != OleDbConstants.DB_NULL_HCHAPTER)
        {
            return OleDbHResults.DB_E_BADCHAPTER;
        }
        BookmarkResolution r1 = ResolveBookmark(cb1, bm1, out int idx1, out byte tag1);
        BookmarkResolution r2 = ResolveBookmark(cb2, bm2, out int idx2, out byte tag2);
        if (r1 == BookmarkResolution.Invalid || r2 == BookmarkResolution.Invalid)
        {
            return OleDbHResults.DB_E_BADBOOKMARK;
        }
        if (r1 == BookmarkResolution.EmptyRowsetStandard && r2 == BookmarkResolution.EmptyRowsetStandard)
        {
            *comparisonOut = tag1 == tag2 ? OleDbConstants.DBCOMPARE_EQ
                : tag1 < tag2 ? OleDbConstants.DBCOMPARE_LT
                : OleDbConstants.DBCOMPARE_GT;
            return HResults.S_OK;
        }
        *comparisonOut = idx1 == idx2 ? OleDbConstants.DBCOMPARE_EQ
            : idx1 < idx2 ? OleDbConstants.DBCOMPARE_LT
            : OleDbConstants.DBCOMPARE_GT;
        return HResults.S_OK;
    }

    private int GetRowsAtCore(nuint watchRegion, nuint chapter, ulong cbBookmark, byte* pBookmark, long rowsOffset, long cRows, ulong* obtainedOut, nuint** handlesOut)
    {
        _ = watchRegion;
        if (obtainedOut is null || handlesOut is null)
        {
            return HResults.E_INVALIDARG;
        }
        *obtainedOut = 0;
        if (chapter != OleDbConstants.DB_NULL_HCHAPTER)
        {
            return OleDbHResults.DB_E_BADCHAPTER;
        }
        if (!_properties.CanHoldRows && _liveByHandle.Count > 0)
        {
            return OleDbHResults.DB_E_ROWSNOTRELEASED;
        }
        if (cRows < 0 && !_properties.CanFetchBackwards)
        {
            return OleDbHResults.DB_E_CANTFETCHBACKWARDS;
        }
        BookmarkResolution res = ResolveBookmark(cbBookmark, pBookmark, out int baseIndex, out _);
        if (res == BookmarkResolution.Invalid)
        {
            return OleDbHResults.DB_E_BADBOOKMARK;
        }
        if (cRows == 0)
        {
            return HResults.S_OK;
        }
        if (res == BookmarkResolution.EmptyRowsetStandard)
        {
            return OleDbHResults.DB_S_ENDOFROWSET;
        }

        Int128 startIndex128 = (Int128)baseIndex + rowsOffset;
        if (startIndex128 < 0 || startIndex128 >= _rows.Count)
        {
            return OleDbHResults.DB_S_ENDOFROWSET;
        }
        bool backward = cRows < 0;
        ulong wanted = backward ? (ulong)(-(cRows + 1)) + 1UL : (ulong)cRows;
        return FetchRange((long)startIndex128, backward ? -1 : 1, (int)Math.Min(wanted, (ulong)int.MaxValue), updateFetchPosition: false, obtainedOut, handlesOut);
    }

    private int GetRowsByBookmarkCore(nuint chapter, ulong count, ulong* cbBookmarks, byte** pBookmarks, nuint* handlesOut, uint* statusesOut)
    {
        if (chapter != OleDbConstants.DB_NULL_HCHAPTER)
        {
            return OleDbHResults.DB_E_BADCHAPTER;
        }
        if (count == 0)
        {
            return HResults.S_OK;
        }
        if (cbBookmarks is null || pBookmarks is null || handlesOut is null)
        {
            return HResults.E_INVALIDARG;
        }
        if (!_properties.CanHoldRows && _liveByHandle.Count > 0)
        {
            return OleDbHResults.DB_E_ROWSNOTRELEASED;
        }

        ulong ok = 0;
        ulong failed = 0;
        for (ulong i = 0; i < count; i++)
        {
            if (ResolveBookmark(cbBookmarks[i], pBookmarks[i], out int idx, out _) != BookmarkResolution.Row)
            {
                handlesOut[i] = OleDbConstants.DB_NULL_HROW;
                if (statusesOut is not null) statusesOut[i] = OleDbConstants.DBROWSTATUS_E_INVALID;
                failed++;
            }
            else if (TryAcquireRowHandle(idx, out nuint hRow))
            {
                handlesOut[i] = hRow;
                if (statusesOut is not null) statusesOut[i] = OleDbConstants.DBROWSTATUS_S_OK;
                ok++;
            }
            else
            {
                handlesOut[i] = OleDbConstants.DB_NULL_HROW;
                if (statusesOut is not null) statusesOut[i] = OleDbConstants.DBROWSTATUS_E_LIMITREACHED;
                failed++;
            }
        }

        if (failed == 0) return HResults.S_OK;
        return ok > 0 ? OleDbHResults.DB_S_ERRORSOCCURRED : OleDbHResults.DB_E_ERRORSOCCURRED;
    }

    private int HashBookmarksCore(nuint chapter, ulong count, ulong* cbBookmarks, byte** pBookmarks, ulong* hashesOut, uint* statusesOut)
    {
        if (chapter != OleDbConstants.DB_NULL_HCHAPTER)
        {
            return OleDbHResults.DB_E_BADCHAPTER;
        }
        if (count == 0)
        {
            return HResults.S_OK;
        }
        if (cbBookmarks is null || pBookmarks is null || hashesOut is null)
        {
            return HResults.E_INVALIDARG;
        }

        ulong ok = 0;
        ulong failed = 0;
        for (ulong i = 0; i < count; i++)
        {
            if (ResolveBookmark(cbBookmarks[i], pBookmarks[i], out int idx, out _) == BookmarkResolution.Row)
            {
                RowId rid = _rows[idx];
                hashesOut[i] = ((ulong)rid.Page << 8) | rid.Row;
                if (statusesOut is not null) statusesOut[i] = OleDbConstants.DBROWSTATUS_S_OK;
                ok++;
            }
            else
            {
                hashesOut[i] = 0;
                if (statusesOut is not null) statusesOut[i] = OleDbConstants.DBROWSTATUS_E_INVALID;
                failed++;
            }
        }

        if (failed == 0) return HResults.S_OK;
        return ok > 0 ? OleDbHResults.DB_S_ERRORSOCCURRED : OleDbHResults.DB_E_ERRORSOCCURRED;
    }

    // --- Hand-laid-out x64 COM vtables ---

    private static nint BuildRowsetVtable()
    {
        nint* table = (nint*)NativeMemory.AllocZeroed(8, (nuint)sizeof(nint));
        table[0] = DualEntries.QueryInterfaceEntry;
        table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
        table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
        table[3] = (nint)(delegate* unmanaged<nint, ulong, nuint*, uint*, uint*, int>)&AddRefRowsEntry;
        table[4] = (nint)(delegate* unmanaged<nint, nuint, nuint, byte*, int>)&GetDataEntry;
        table[5] = (nint)(delegate* unmanaged<nint, nuint, long, long, ulong*, nuint**, int>)&GetNextRowsEntry;
        table[6] = (nint)(delegate* unmanaged<nint, ulong, nuint*, uint*, uint*, uint*, int>)&ReleaseRowsEntry;
        table[7] = (nint)(delegate* unmanaged<nint, nuint, int>)&RestartPositionEntry;
        return (nint)table;
    }

    private static nint BuildRowsetInfoVtable()
    {
        nint* table = (nint*)NativeMemory.AllocZeroed(6, (nuint)sizeof(nint));
        table[0] = DualEntries.QueryInterfaceEntry;
        table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
        table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
        table[3] = (nint)(delegate* unmanaged<nint, uint, DbPropIdSet*, uint*, DbPropSet**, int>)&GetPropertiesEntry;
        table[4] = (nint)(delegate* unmanaged<nint, ulong, Guid*, nint*, int>)&GetReferencedRowsetEntry;
        table[5] = (nint)(delegate* unmanaged<nint, Guid*, nint*, int>)&GetSpecificationEntry;
        return (nint)table;
    }

    private static nint BuildAccessorVtable()
    {
        nint* table = (nint*)NativeMemory.AllocZeroed(7, (nuint)sizeof(nint));
        table[0] = DualEntries.QueryInterfaceEntry;
        table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
        table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
        table[3] = (nint)(delegate* unmanaged<nint, nuint, uint*, int>)&AddRefAccessorEntry;
        table[4] = (nint)(delegate* unmanaged<nint, uint, ulong, DbBinding*, ulong, nuint*, uint*, int>)&CreateAccessorEntry;
        table[5] = (nint)(delegate* unmanaged<nint, nuint, uint*, ulong*, DbBinding**, int>)&GetBindingsEntry;
        table[6] = (nint)(delegate* unmanaged<nint, nuint, uint*, int>)&ReleaseAccessorEntry;
        return (nint)table;
    }

    private static nint BuildColumnsInfoVtable()
    {
        nint* table = (nint*)NativeMemory.AllocZeroed(5, (nuint)sizeof(nint));
        table[0] = DualEntries.QueryInterfaceEntry;
        table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
        table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
        table[3] = (nint)(delegate* unmanaged<nint, ulong*, DbColumnInfo**, char**, int>)&GetColumnInfoEntry;
        table[4] = (nint)(delegate* unmanaged<nint, ulong, DbId*, ulong*, int>)&MapColumnIdsEntry;
        return (nint)table;
    }

    private static nint BuildRowsetLocateVtable()
    {
        nint* table = (nint*)NativeMemory.AllocZeroed(12, (nuint)sizeof(nint));
        table[0] = DualEntries.QueryInterfaceEntry;
        table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
        table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
        table[3] = (nint)(delegate* unmanaged<nint, ulong, nuint*, uint*, uint*, int>)&AddRefRowsEntry;
        table[4] = (nint)(delegate* unmanaged<nint, nuint, nuint, byte*, int>)&GetDataEntry;
        table[5] = (nint)(delegate* unmanaged<nint, nuint, long, long, ulong*, nuint**, int>)&GetNextRowsEntry;
        table[6] = (nint)(delegate* unmanaged<nint, ulong, nuint*, uint*, uint*, uint*, int>)&ReleaseRowsEntry;
        table[7] = (nint)(delegate* unmanaged<nint, nuint, int>)&RestartPositionEntry;
        table[8] = (nint)(delegate* unmanaged<nint, nuint, ulong, byte*, ulong, byte*, uint*, int>)&CompareEntry;
        table[9] = (nint)(delegate* unmanaged<nint, nuint, nuint, ulong, byte*, long, long, ulong*, nuint**, int>)&GetRowsAtEntry;
        table[10] = (nint)(delegate* unmanaged<nint, nuint, ulong, ulong*, byte**, nuint*, uint*, int>)&GetRowsByBookmarkEntry;
        table[11] = (nint)(delegate* unmanaged<nint, nuint, ulong, ulong*, byte**, ulong*, uint*, int>)&HashEntry;
        return (nint)table;
    }

    [UnmanagedCallersOnly]
    private static int AddRefRowsEntry(nint self, ulong count, nuint* handles, uint* refCountsOut, uint* statusesOut)
    {
        try { return Recover<OleDbRowsetObject>(self).AddRefRowsCore(count, handles, refCountsOut, statusesOut); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int GetDataEntry(nint self, nuint hRow, nuint hAccessor, byte* pData)
    {
        try { return Recover<OleDbRowsetObject>(self).GetDataCore(hRow, hAccessor, pData); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int GetNextRowsEntry(nint self, nuint chapter, long rowsOffset, long cRows, ulong* obtainedOut, nuint** handlesOut)
    {
        try { return Recover<OleDbRowsetObject>(self).GetNextRowsCore(chapter, rowsOffset, cRows, obtainedOut, handlesOut); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int ReleaseRowsEntry(nint self, ulong count, nuint* handles, uint* rowOptions, uint* refCountsOut, uint* statusesOut)
    {
        try { return Recover<OleDbRowsetObject>(self).ReleaseRowsCore(count, handles, rowOptions, refCountsOut, statusesOut); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int RestartPositionEntry(nint self, nuint chapter)
    {
        try { return Recover<OleDbRowsetObject>(self).RestartPositionCore(chapter); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int GetPropertiesEntry(nint self, uint idSetCount, DbPropIdSet* idSets, uint* outSetCount, DbPropSet** outSets)
    {
        try { return Recover<OleDbRowsetObject>(self)._properties.GetProperties(idSetCount, idSets, outSetCount, outSets); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int GetReferencedRowsetEntry(nint self, ulong ordinal, Guid* iid, nint* rowsetOut)
    {
        if (rowsetOut is null || iid is null)
        {
            if (rowsetOut is not null) *rowsetOut = 0;
            return HResults.E_INVALIDARG;
        }
        *rowsetOut = 0;
        try
        {
            OleDbRowsetObject rs = Recover<OleDbRowsetObject>(self);
            bool validOrdinal = (ordinal == 0 && rs._properties.Bookmarks)
                || (ordinal >= 1 && ordinal <= (ulong)rs._table.Columns.Count);
            return validOrdinal ? OleDbHResults.DB_E_NOTAREFERENCECOLUMN : OleDbHResults.DB_E_BADORDINAL;
        }
        catch (Exception)
        {
            return HResults.E_UNEXPECTED;
        }
    }

    [UnmanagedCallersOnly]
    private static int GetSpecificationEntry(nint self, Guid* iid, nint* specOut)
    {
        if (specOut is null || iid is null)
        {
            if (specOut is not null) *specOut = 0;
            return HResults.E_INVALIDARG;
        }
        try { return Recover<OleDbRowsetObject>(self)._session.QueryInterface(*iid, specOut); }
        catch (Exception) { *specOut = 0; return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int AddRefAccessorEntry(nint self, nuint hAccessor, uint* refCountOut)
    {
        try { return Recover<OleDbRowsetObject>(self)._accessors.AddRefAccessor(hAccessor, refCountOut); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int CreateAccessorEntry(nint self, uint flags, ulong count, DbBinding* bindings, ulong cbRowSize, nuint* accessorOut, uint* statusesOut)
    {
        try { return Recover<OleDbRowsetObject>(self)._accessors.CreateAccessor(flags, count, bindings, cbRowSize, accessorOut, statusesOut); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int GetBindingsEntry(nint self, nuint hAccessor, uint* flagsOut, ulong* countOut, DbBinding** bindingsOut)
    {
        try { return Recover<OleDbRowsetObject>(self)._accessors.GetBindings(hAccessor, flagsOut, countOut, bindingsOut); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int ReleaseAccessorEntry(nint self, nuint hAccessor, uint* refCountOut)
    {
        try { return Recover<OleDbRowsetObject>(self)._accessors.ReleaseAccessor(hAccessor, refCountOut); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int GetColumnInfoEntry(nint self, ulong* countOut, DbColumnInfo** infoOut, char** stringsBufferOut)
    {
        try { return Recover<OleDbRowsetObject>(self).GetColumnInfoCore(countOut, infoOut, stringsBufferOut); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int MapColumnIdsEntry(nint self, ulong idCount, DbId* columnIds, ulong* ordinalsOut)
    {
        try { return Recover<OleDbRowsetObject>(self).MapColumnIdsCore(idCount, columnIds, ordinalsOut); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int CompareEntry(nint self, nuint chapter, ulong cb1, byte* bm1, ulong cb2, byte* bm2, uint* comparisonOut)
    {
        try { return Recover<OleDbRowsetObject>(self).CompareBookmarksCore(chapter, cb1, bm1, cb2, bm2, comparisonOut); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int GetRowsAtEntry(nint self, nuint watchRegion, nuint chapter, ulong cbBookmark, byte* pBookmark, long rowsOffset, long cRows, ulong* obtainedOut, nuint** handlesOut)
    {
        try { return Recover<OleDbRowsetObject>(self).GetRowsAtCore(watchRegion, chapter, cbBookmark, pBookmark, rowsOffset, cRows, obtainedOut, handlesOut); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int GetRowsByBookmarkEntry(nint self, nuint chapter, ulong count, ulong* cbBookmarks, byte** pBookmarks, nuint* handlesOut, uint* statusesOut)
    {
        try { return Recover<OleDbRowsetObject>(self).GetRowsByBookmarkCore(chapter, count, cbBookmarks, pBookmarks, handlesOut, statusesOut); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int HashEntry(nint self, nuint chapter, ulong count, ulong* cbBookmarks, byte** pBookmarks, ulong* hashesOut, uint* statusesOut)
    {
        try { return Recover<OleDbRowsetObject>(self).HashBookmarksCore(chapter, count, cbBookmarks, pBookmarks, hashesOut, statusesOut); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }
}
