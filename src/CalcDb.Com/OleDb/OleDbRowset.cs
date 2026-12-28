using System.Runtime.InteropServices;
using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Storage;

namespace CalcDb.Com.OleDb;

/// <summary>
/// Unified OLE DB Rowset object (W-L5/factory-rowset &amp; W-L5/commands-updates-consumers; II-14 §§27–30;
/// R-OLEDB-1 <c>OLE-FETCH</c>, <c>OLE-ROWLIFE</c>, <c>OLE-ACCESS</c>, <c>OLE-BUFFER</c>, <c>OLE-PROP</c>,
/// <c>OLE-UPDATE</c>, <c>OLE-STREAM</c>, <c>OLE-TXN</c>; <c>T-PLAT-51..57</c>).
/// Serves base-table ISAM rowsets (<see cref="TableCursor"/>), SQL <c>SELECT</c> rowsets, and <c>IDBSchemaRowset</c>
/// metadata rowsets over one shared x64 transfer and handle-ownership engine.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "A COM object: its ISAM cursors end at the final Release (OnFinalRelease) or zombie transition.")]
internal sealed unsafe class OleDbRowsetObject : ComObject
{
    private static readonly nint RowsetVtable = BuildRowsetVtable();
    private static readonly nint RowsetInfoVtable = BuildRowsetInfoVtable();
    private static readonly nint AccessorVtable = BuildAccessorVtable();
    private static readonly nint ColumnsInfoVtable = BuildColumnsInfoVtable();
    private static readonly nint RowsetLocateVtable = BuildRowsetLocateVtable();
    private static readonly nint RowsetChangeVtable = BuildRowsetChangeVtable();
    private static readonly nint RowsetUpdateVtable = BuildRowsetUpdateVtable();
    private static readonly nint ConvertTypeVtable = BuildConvertTypeVtable();
    private static readonly nint SupportErrorInfoVtable = OleDbErrorPublisher.BuildSupportErrorInfoVtable(&InterfaceSupportsErrorInfoEntry);

    private sealed class RowSlot
    {
        public RowSlot(int index, RowId? storageRowId, RowId bookmarkId, NativeValue[]? materializedValues)
        {
            Index = index;
            StorageRowId = storageRowId;
            BookmarkId = bookmarkId;
            MaterializedValues = materializedValues;
            PendingStatus = OleDbConstants.DBPENDINGSTATUS_UNCHANGED;
        }

        public int Index { get; }
        public RowId? StorageRowId { get; set; }
        public RowId BookmarkId { get; set; }
        public NativeValue[]? MaterializedValues { get; set; }
        public NativeValue[]? OriginalValues { get; set; }
        public NativeValue[]? PendingValues { get; set; }
        public bool[]? PendingAssigned { get; set; }
        public uint PendingStatus { get; set; }
        public bool PermanentlyDeleted { get; set; }
        public bool SettledReceipt { get; set; }
    }

    private sealed class LiveRowHandle
    {
        public LiveRowHandle(nuint handle, RowSlot slot)
        {
            Handle = handle;
            Slot = slot;
            RefCount = 1;
        }

        public nuint Handle { get; }
        public RowSlot Slot { get; }
        public uint RefCount { get; set; }
    }

    private readonly OleDbSessionObject _session;
    private readonly OleDbOpenDatabase? _database;
    private readonly CatalogEntry? _tableEntry;
    private readonly TableDefinition? _table;
    private TableCursor? _fetchCursor;
    private TableCursor? _readCursor;
    private PrivateOverlay? _boundOverlay;
    private ulong _boundPageCount;
    private readonly OleDbRowsetProperties _properties;
    private readonly OleDbColumnSchema[] _columns;
    private readonly OleDbAccessorManager _accessors;
    private readonly OleDbCommandObject? _creatingCommand;
    private readonly bool _isTableBacked;

    // Ordered row slots (lazily populated from _fetchCursor for table rowsets, pre-populated for SQL/schema rowsets).
    private readonly List<RowSlot> _rows = [];
    private readonly Dictionary<RowId, int> _rowIndexByBookmark = [];
    private bool _cursorExhausted;
    private bool _cursorStarted;

    // Fetch position: 0 = before first row, _rows.Count (when exhausted) = past last row.
    private long _nextFetchIndex;

    // Process-unique monotonic HROW counter so handles from one rowset incarnation never collide with another (II-14 §29).
    private static long s_nextRowHandle;

    // Rowset-scoped HROW handle table.
    private readonly Dictionary<nuint, LiveRowHandle> _liveByHandle = [];
    private readonly Dictionary<int, LiveRowHandle> _liveBySlotIndex = [];
    private bool _isZombie;
    private bool _disposed;

    private OleDbRowsetObject(
        OleDbSessionObject session,
        OleDbOpenDatabase? database,
        CatalogEntry? tableEntry,
        TableDefinition? table,
        TableCursor? fetchCursor,
        TableCursor? readCursor,
        OleDbColumnSchema[] columns,
        List<NativeValue[]>? prePopulatedRows,
        OleDbRowsetProperties properties,
        OleDbCommandObject? creatingCommand)
        : base(
            RowsetVtable,
            RowsetInfoVtable,
            AccessorVtable,
            ColumnsInfoVtable,
            RowsetLocateVtable,
            RowsetChangeVtable,
            RowsetUpdateVtable,
            ConvertTypeVtable,
            SupportErrorInfoVtable)
    {
        bool addedSessionRef = false;
        bool addedCmdRef = false;
        try
        {
            _session = session;
            _database = database;
            _tableEntry = tableEntry;
            _table = table;
            _fetchCursor = fetchCursor;
            _readCursor = readCursor;
            _properties = properties;
            _columns = columns;
            _isTableBacked = table is not null && fetchCursor is not null && readCursor is not null;
            if (_isTableBacked && database is not null)
            {
                _boundOverlay = session.Transactions.OverlayOf(database.Cache);
                _boundPageCount = session.CurrentPageCount();
            }
            _accessors = new OleDbAccessorManager(_columns, hasBookmark: properties.Bookmarks, allowParameterAccessors: false);
            if (creatingCommand is not null)
            {
                _creatingCommand = creatingCommand;
                _creatingCommand.AddRef();
                addedCmdRef = true;
                _accessors.InheritRowAccessorsFrom(creatingCommand.Accessors);
            }

            if (prePopulatedRows is not null)
            {
                int limit = properties.MaxRows > 0 ? Math.Min(properties.MaxRows, prePopulatedRows.Count) : prePopulatedRows.Count;
                for (int i = 0; i < limit; i++)
                {
                    var syntheticBm = new RowId((uint)(i + 1), 0);
                    var slot = new RowSlot(i, storageRowId: null, bookmarkId: syntheticBm, materializedValues: prePopulatedRows[i]);
                    _rows.Add(slot);
                    _rowIndexByBookmark[syntheticBm] = i;
                }
                _cursorExhausted = true;
                _cursorStarted = true;
            }

            _session.AddRef();
            addedSessionRef = true;
            _session.RegisterRowset(this);
        }
        catch
        {
            if (addedSessionRef)
            {
                _session!.Release();
            }
            if (addedCmdRef)
            {
                _creatingCommand!.Release();
            }
            AbortConstruction();
            throw;
        }
    }

    public OleDbRowsetProperties EffectiveProperties => _properties;
    public int LiveRowHandleCount => _liveByHandle.Count;
    public int LiveAccessorCount => _accessors.LiveAccessorCount;
    public bool IsZombie => _isZombie;

    public static int Create(
        OleDbSessionObject session,
        OleDbOpenDatabase database,
        CatalogEntry tableEntry,
        TableDefinition table,
        TableCursor fetchCursor,
        TableCursor readCursor,
        OleDbRowsetProperties properties,
        nint outer,
        in Guid iid,
        nint* result,
        OleDbCommandObject? creatingCommand = null)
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

        OleDbColumnSchema[] columns = OleDbColumnSchema.Build(table, includeBookmark: properties.Bookmarks, writable: properties.IRowsetChange);
        OleDbRowsetObject rowset;
        try
        {
            rowset = new OleDbRowsetObject(session, database, tableEntry, table, fetchCursor, readCursor, columns, null, properties, creatingCommand);
        }
        catch
        {
            readCursor.Dispose();
            fetchCursor.Dispose();
            throw;
        }

        return outer != 0 ? rowset.Aggregate(outer, iid, result) : rowset.Publish(iid, result);
    }

    public static int CreateInMemory(
        OleDbSessionObject session,
        OleDbColumnSchema[] columns,
        List<NativeValue[]> rows,
        OleDbRowsetProperties properties,
        nint outer,
        in Guid iid,
        nint* result,
        OleDbCommandObject? creatingCommand = null)
    {
        if (result is null)
        {
            return HResults.E_POINTER;
        }
        *result = 0;

        if (outer != 0 && iid != ComIids.IUnknown)
        {
            return OleDbHResults.DB_E_NOAGGREGATION;
        }

        var rowset = new OleDbRowsetObject(session, null, null, null, null, null, columns, rows, properties, creatingCommand);
        return outer != 0 ? rowset.Aggregate(outer, iid, result) : rowset.Publish(iid, result);
    }

    protected override int HeadFor(in Guid iid)
    {
        if (iid == OleDbIids.IRowset) return 0;
        if (iid == OleDbIids.IRowsetInfo) return 1;
        if (iid == OleDbIids.IAccessor) return 2;
        if (iid == OleDbIids.IColumnsInfo) return 3;
        // OLE-PROP QueryInterface agreement (II-14 §27): optional interfaces exposed iff negotiated.
        if (iid == OleDbIids.IRowsetLocate) return _properties.IRowsetLocate ? 4 : -1;
        if (iid == OleDbIids.IRowsetChange) return _properties.IRowsetChange ? 5 : -1;
        if (iid == OleDbIids.IRowsetUpdate) return _properties.IRowsetUpdate ? 6 : -1;
        if (iid == OleDbIids.IConvertType) return 7;
        if (iid == OleDbIids.ISupportErrorInfo) return 8;
        return -1;
    }

    /// <summary>
    /// Transition this rowset upon session local-transaction Commit or Abort (II-14 §29; <c>T-PLAT-55/56</c>, <c>OLE-TXN</c>).
    /// Preserved rowsets stay readable with refreshed page sources; non-preserved rowsets become zombie while still
    /// answering <c>ReleaseRows</c>, <c>ReleaseAccessor</c>, <c>QueryInterface</c>, and <c>Release</c> safely.
    /// </summary>
    internal void NotifyTransactionCompleted(bool committed)
    {
        if (_disposed)
        {
            return;
        }
        bool preserve = committed ? _properties.CommitPreserve : _properties.AbortPreserve;
        if (!preserve)
        {
            _isZombie = true;
            _readCursor?.Dispose();
            _readCursor = null;
            _fetchCursor?.Dispose();
            _fetchCursor = null;
            return;
        }

        // Preserved across Commit/Abort: refresh table cursors against the session's current PageSource.
        RefreshCursorsForCurrentPageSource();
    }

    /// <summary>
    /// Rebinds table cursors if the session's active <see cref="PrivateOverlay"/> or page extent changed
    /// (for example when <see cref="CalcDb.Isam.Transactions.TransactionCoordinator"/> allocates its private
    /// overlay lazily on the first write after <c>StartTransaction</c> or a retaining <c>Commit</c>/<c>Abort</c>).
    /// </summary>
    private void EnsureCursorsCurrent()
    {
        if (_disposed || _isZombie || !_isTableBacked || _database is null)
        {
            return;
        }
        PrivateOverlay? liveOverlay = _session.Transactions.OverlayOf(_database.Cache);
        ulong livePages = _session.CurrentPageCount();
        if (!ReferenceEquals(liveOverlay, _boundOverlay) || livePages != _boundPageCount)
        {
            RefreshCursorsForCurrentPageSource();
        }
    }

    /// <summary>
    /// Rebinds table cursors to the session's active <see cref="PageSource"/> and overlay extent
    /// (called on <c>StartTransaction</c>, preserved <c>Commit</c>/<c>Abort</c>, and retaining transaction starts).
    /// Resets <see cref="_cursorStarted"/> so subsequent forward scans re-anchor cleanly on the fresh cursor.
    /// </summary>
    internal void RefreshCursorsForCurrentPageSource()
    {
        if (_disposed || _isZombie || !_isTableBacked || _database is null || _table is null || _tableEntry is null)
        {
            return;
        }
        PrivateOverlay? liveOverlay = _session.Transactions.OverlayOf(_database.Cache);
        PageSource freshSource = new(_database.Cache, liveOverlay);
        ulong pageCount = _session.CurrentPageCount();
        TableCursor? newFetch = TableCursor.Open(freshSource, _database.Format, _table, pageCount, (ulong)_tableEntry.Id, out _);
        TableCursor? newRead = newFetch?.Clone(out _);
        if (newFetch is not null && newRead is not null)
        {
            _readCursor?.Dispose();
            _fetchCursor?.Dispose();
            _fetchCursor = newFetch;
            _readCursor = newRead;
            _boundOverlay = liveOverlay;
            _boundPageCount = pageCount;
            _cursorStarted = false;
            _cursorExhausted = false;
        }
        else
        {
            newRead?.Dispose();
            newFetch?.Dispose();
        }
    }

    protected override void OnFinalRelease()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _liveByHandle.Clear();
        _liveBySlotIndex.Clear();
        _accessors.InvalidateAll();
        _readCursor?.Dispose();
        _readCursor = null;
        _fetchCursor?.Dispose();
        _fetchCursor = null;
        _creatingCommand?.Release();
        _session.Release();
    }

    private bool CheckUsable(in Guid iid)
    {
        if (!_isZombie)
        {
            return true;
        }
        OleDbErrorPublisher.PublishSingle(
            HResults.E_UNEXPECTED,
            iid,
            "Rowset is in a zombie state following transaction completion (CommitPreserve/AbortPreserve is False).",
            clsid: _session.DataSource.IdentityInfo.Clsid);
        return false;
    }

    private void EnsurePopulatedThrough(long targetIndexInclusive)
    {
        EnsureCursorsCurrent();
        if (_cursorExhausted || _fetchCursor is null)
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

            // Skip duplicates if a newly inserted row was already appended to _rows.
            if (_rowIndexByBookmark.ContainsKey(rowId))
            {
                continue;
            }

            int idx = _rows.Count;
            var slot = new RowSlot(idx, storageRowId: rowId, bookmarkId: rowId, materializedValues: null);
            _rows.Add(slot);
            _rowIndexByBookmark[rowId] = idx;
        }
    }

    private void EnsureAllPopulated() => EnsurePopulatedThrough(-1);

    private bool TryAcquireRowHandle(int slotIndex, out nuint handle)
    {
        if (_liveBySlotIndex.TryGetValue(slotIndex, out LiveRowHandle? existing))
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
        var entry = new LiveRowHandle(newHandle, _rows[slotIndex]);
        _liveByHandle[newHandle] = entry;
        _liveBySlotIndex[slotIndex] = entry;
        handle = newHandle;
        return true;
    }

    private NativeValue[]? ReadStoredValues(RowId rowId)
    {
        EnsureCursorsCurrent();
        if (_table is null || _readCursor is null)
        {
            return null;
        }
        byte[] bm = TableBookmark.Encode(rowId);
        if (_readCursor.SetBookmark(bm) is not null)
        {
            return null;
        }
        var vals = new NativeValue[_table.Columns.Count];
        for (int i = 0; i < _table.Columns.Count; i++)
        {
            FieldResult fr = _readCursor.Read(_table.Columns[i]);
            vals[i] = fr.Failure is null && fr.Value.Kind != NativeKind.Failed ? fr.Value : NativeValue.Null;
        }
        return vals;
    }

    private TableCursor? OpenMutableCursor()
    {
        if (_database is null || _table is null || _tableEntry is null)
        {
            return null;
        }
        PageSource src = _session.CurrentPageSource();
        return TableCursor.Open(src, _database.Format, _table, _session.CurrentPageCount(), (ulong)_tableEntry.Id, out _);
    }

    // --- IRowset ---

    private int GetNextRowsCore(nuint chapter, long rowsOffset, long cRows, ulong* obtainedOut, nuint** handlesOut)
    {
        if (obtainedOut is null || handlesOut is null)
        {
            return HResults.E_INVALIDARG;
        }
        *obtainedOut = 0;

        if (!CheckUsable(OleDbIids.IRowset))
        {
            return HResults.E_UNEXPECTED;
        }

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
        var indices = new List<int>(Math.Min(wanted, 64));
        bool hitRowLimit = false;
        bool hitEnd = false;
        long cursorIdx = startIndex;

        int maxOpen = _properties.MaxOpenRows;
        int projectedOpen = _liveByHandle.Count;
        HashSet<int>? pendingNewSlots = maxOpen > 0 ? [] : null;

        while (indices.Count < wanted)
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

            RowSlot slot = _rows[(int)cursorIdx];
            if (slot.PermanentlyDeleted)
            {
                cursorIdx += step;
                continue;
            }

            if (maxOpen > 0 && !_liveBySlotIndex.ContainsKey(slot.Index) && !pendingNewSlots!.Contains(slot.Index))
            {
                if (projectedOpen >= maxOpen)
                {
                    hitRowLimit = true;
                    break;
                }
                pendingNewSlots.Add(slot.Index);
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
            _nextFetchIndex = step > 0 ? indices[^1] + 1 : indices[^1];
        }

        if (hitRowLimit)
        {
            return OleDbHResults.DB_S_ROWLIMITEXCEEDED;
        }
        return hitEnd ? OleDbHResults.DB_S_ENDOFROWSET : HResults.S_OK;
    }

    private int GetDataCore(nuint hRow, nuint hAccessor, byte* pData)
    {
        if (!CheckUsable(OleDbIids.IRowset))
        {
            return HResults.E_UNEXPECTED;
        }
        if (!_liveByHandle.TryGetValue(hRow, out LiveRowHandle? entry))
        {
            return OleDbHResults.DB_E_BADROWHANDLE;
        }
        if (!_accessors.TryGet(hAccessor, out CompiledAccessor? accessor) || accessor is null || !accessor.IsRowAccessor)
        {
            return OleDbHResults.DB_E_BADACCESSORHANDLE;
        }

        RowSlot slot = entry.Slot;
        if (slot.PermanentlyDeleted || slot.PendingStatus == OleDbConstants.DBPENDINGSTATUS_DELETED)
        {
            return OleDbHResults.DB_E_DELETEDROW;
        }

        // Deferred pending changes (NEW or CHANGED) are visible through IRowset::GetData (II-14 §29).
        if (slot.PendingValues is not null)
        {
            return OleDbAccessorManager.ExecuteGetDataFromValues(accessor, slot.BookmarkId, slot.PendingValues, pData);
        }

        if (slot.MaterializedValues is not null)
        {
            return OleDbAccessorManager.ExecuteGetDataFromValues(accessor, slot.BookmarkId, slot.MaterializedValues, pData);
        }

        EnsureCursorsCurrent();
        if (_readCursor is null || slot.StorageRowId is not { } rowId)
        {
            return OleDbHResults.DB_E_DELETEDROW;
        }

        byte[] bookmark = TableBookmark.Encode(rowId);
        if (_readCursor.SetBookmark(bookmark) is not null)
        {
            return OleDbHResults.DB_E_DELETEDROW;
        }

        return OleDbAccessorManager.ExecuteGetData(accessor, rowId, _readCursor, pData);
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
        if (!CheckUsable(OleDbIids.IRowset))
        {
            return HResults.E_UNEXPECTED;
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
        // Note: ReleaseRows MUST succeed even on a zombie rowset (II-14 §29, T-PLAT-55)!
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
                    _liveBySlotIndex.Remove(entry.Slot.Index);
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
        if (!CheckUsable(OleDbIids.IRowset))
        {
            return HResults.E_UNEXPECTED;
        }
        if (chapter != OleDbConstants.DB_NULL_HCHAPTER)
        {
            return OleDbHResults.DB_E_BADCHAPTER;
        }
        if (!_properties.CanHoldRows && _liveByHandle.Count > 0)
        {
            return OleDbHResults.DB_E_ROWSNOTRELEASED;
        }
        if (_isTableBacked)
        {
            EnsureCursorsCurrent();
            _cursorStarted = false;
            _cursorExhausted = false;
        }
        _nextFetchIndex = 0;
        return HResults.S_OK;
    }

    // --- IRowsetChange (exposed iff EffectiveProperties.IRowsetChange) ---

    private int SetDataCore(nuint hRow, nuint hAccessor, byte* pData)
    {
        if (!CheckUsable(OleDbIids.IRowsetChange))
        {
            return HResults.E_UNEXPECTED;
        }
        if ((_properties.Updatability & OleDbConstants.DBPROPVAL_UP_CHANGE) == 0)
        {
            return OleDbHResults.DB_E_NOTSUPPORTED;
        }
        if (!_liveByHandle.TryGetValue(hRow, out LiveRowHandle? entry))
        {
            return OleDbHResults.DB_E_BADROWHANDLE;
        }
        if (!_accessors.TryGet(hAccessor, out CompiledAccessor? accessor) || accessor is null || !accessor.IsRowAccessor)
        {
            return OleDbHResults.DB_E_BADACCESSORHANDLE;
        }
        if (accessor.Bindings.Length > 0 && pData is null)
        {
            return HResults.E_INVALIDARG;
        }

        RowSlot slot = entry.Slot;
        if (slot.PermanentlyDeleted || slot.PendingStatus == OleDbConstants.DBPENDINGSTATUS_DELETED)
        {
            return OleDbHResults.DB_E_DELETEDROW;
        }
        if (!_isTableBacked || _table is null || _database is null || _tableEntry is null)
        {
            return OleDbHResults.DB_E_NOTSUPPORTED;
        }

        // r-oledb-1-native/oledb-accessor-rowset-and-stream-accdb: IRowsetChange::SetData with DBTYPE_IUNKNOWN
        // returns DB_E_NOTSUPPORTED (0x80040E53) without invoking the consumer's ISequentialStream::Read.
        for (int i = 0; i < accessor.Bindings.Length; i++)
        {
            if (accessor.Bindings[i].BaseTargetType == OleDbConstants.DBTYPE_IUNKNOWN)
            {
                OleDbErrorPublisher.PublishSingle(
                    OleDbHResults.DB_E_NOTSUPPORTED,
                    OleDbIids.IRowsetChange,
                    "DBTYPE_IUNKNOWN stream writes via IRowsetChange::SetData are not supported.",
                    clsid: _session.DataSource.IdentityInfo.Clsid);
                return OleDbHResults.DB_E_NOTSUPPORTED;
            }
        }

        // Phase 1 (outside engine latches): read ALL consumer inputs including any ISequentialStream values
        // without clobbering input bytes needed later in the same call (II-14 §28, T-PLAT-57).
        var staged = new OleDbStagedInput[accessor.Bindings.Length];
        OleDbAccessorManager.ExecuteReadInput(accessor, pData, setOffset: 0, staged, out bool anyReadError);

        // Validate column writability and coerce each non-ignored value to its column type.
        var coercedValues = new (int ColIndex, ColumnDescriptor Column, NativeValue Value, OleDbInputIntent Intent)[staged.Length];
        int validCount = 0;
        List<OleDbErrorRecordEntry>? errors = null;

        for (int i = 0; i < staged.Length; i++)
        {
            ref OleDbStagedInput s = ref staged[i];
            if (s.Intent == OleDbInputIntent.Error)
            {
                (errors ??= []).Add(MakeError(OleDbHResults.DB_E_ERRORSOCCURRED, OleDbIids.IRowsetChange, s.ErrorDetail ?? "Binding read error."));
                continue;
            }
            if (s.Intent == OleDbInputIntent.Ignore)
            {
                continue;
            }
            OleDbColumnSchema? colSchema = accessor.Bindings[i].Schema;
            if (colSchema is null || colSchema.IsBookmark || colSchema.SourceColumn is null)
            {
                s.Intent = OleDbInputIntent.Error;
                s.OutputStatus = OleDbConstants.DBSTATUS_E_PERMISSIONDENIED;
                anyReadError = true;
                (errors ??= []).Add(MakeError(OleDbHResults.DB_E_ERRORSOCCURRED, OleDbIids.IRowsetChange, $"Ordinal {s.Ordinal} is not writable."));
                continue;
            }
            ColumnDescriptor col = colSchema.SourceColumn;
            if (col.IsAutoNumber || col.CalculatedResultType is not null)
            {
                s.Intent = OleDbInputIntent.Error;
                s.OutputStatus = OleDbConstants.DBSTATUS_E_PERMISSIONDENIED;
                anyReadError = true;
                (errors ??= []).Add(MakeError(OleDbHResults.DB_E_ERRORSOCCURRED, OleDbIids.IRowsetChange, $"Column '{col.Name}' is read-only."));
                continue;
            }

            if (s.Intent == OleDbInputIntent.Default)
            {
                coercedValues[validCount++] = ((int)(colSchema.Ordinal - 1), col, NativeValue.Null, OleDbInputIntent.Default);
                continue;
            }

            uint coerceSt = OleDbAccessorManager.CoerceNativeValueForColumn(col, in s.Value, out NativeValue coerced, out string? detail);
            if (coerceSt != OleDbConstants.DBSTATUS_S_OK)
            {
                s.Intent = OleDbInputIntent.Error;
                s.OutputStatus = coerceSt;
                anyReadError = true;
                (errors ??= []).Add(MakeError(OleDbHResults.DB_E_ERRORSOCCURRED, OleDbIids.IRowsetChange, detail ?? $"Conversion failed for column '{col.Name}'."));
                continue;
            }

            coercedValues[validCount++] = ((int)(colSchema.Ordinal - 1), col, coerced, s.Intent);
        }

        if (anyReadError)
        {
            OleDbAccessorManager.WriteInputStatuses(accessor, pData, 0, staged);
            if (errors is not null)
            {
                OleDbErrorPublisher.Publish(CollectionsMarshal.AsSpan(errors));
            }
            return OleDbHResults.DB_E_ERRORSOCCURRED;
        }

        // Deferred update mode (IRowsetUpdate): stage locally without touching durable file (II-14 §29).
        if (_properties.IRowsetUpdate)
        {
            if (slot.OriginalValues is null && slot.StorageRowId is { } origRid)
            {
                slot.OriginalValues = ReadStoredValues(origRid);
                if (slot.OriginalValues is null)
                {
                    return OleDbHResults.DB_E_DELETEDROW;
                }
            }
            slot.PendingValues ??= slot.OriginalValues is not null
                ? (NativeValue[])slot.OriginalValues.Clone()
                : CreateDefaultRowValues(_table);

            for (int i = 0; i < validCount; i++)
            {
                var (colIdx, _, val, intent) = coercedValues[i];
                if (intent != OleDbInputIntent.Default)
                {
                    slot.PendingValues[colIdx] = val;
                    if (slot.PendingAssigned is not null && colIdx < slot.PendingAssigned.Length)
                    {
                        slot.PendingAssigned[colIdx] = true;
                    }
                }
                else if (slot.PendingAssigned is not null && colIdx < slot.PendingAssigned.Length)
                {
                    slot.PendingAssigned[colIdx] = false;
                }
            }

            if (slot.PendingStatus != OleDbConstants.DBPENDINGSTATUS_NEW)
            {
                slot.PendingStatus = OleDbConstants.DBPENDINGSTATUS_CHANGED;
            }

            OleDbAccessorManager.WriteInputStatuses(accessor, pData, 0, staged);
            return HResults.S_OK;
        }

        // Immediate update mode (IRowsetChange without IRowsetUpdate): commit directly via shared CalcDb.Isam EditFrame!
        if (slot.StorageRowId is not { } targetRowId)
        {
            return OleDbHResults.DB_E_DELETEDROW;
        }

        int applyHr = ApplyImmediateModify(targetRowId, coercedValues.AsSpan(0, validCount), out uint failStatus, out OleDbErrorRecordEntry? failErr);
        if (applyHr < 0)
        {
            if (failStatus != OleDbConstants.DBSTATUS_S_OK)
            {
                for (int i = 0; i < staged.Length; i++)
                {
                    if (staged[i].Intent is OleDbInputIntent.Value or OleDbInputIntent.Null)
                    {
                        staged[i].OutputStatus = failStatus;
                    }
                }
            }
            OleDbAccessorManager.WriteInputStatuses(accessor, pData, 0, staged);
            if (failErr is not null)
            {
                OleDbErrorPublisher.Publish([failErr]);
            }
            return applyHr;
        }

        slot.OriginalValues = ReadStoredValues(targetRowId);
        slot.SettledReceipt = true;
        OleDbAccessorManager.WriteInputStatuses(accessor, pData, 0, staged);
        return HResults.S_OK;
    }

    private int InsertRowCore(nuint chapter, nuint hAccessor, byte* pData, nuint* rowHandleOut)
    {
        if (rowHandleOut is not null)
        {
            *rowHandleOut = OleDbConstants.DB_NULL_HROW;
        }
        if (!CheckUsable(OleDbIids.IRowsetChange))
        {
            return HResults.E_UNEXPECTED;
        }
        if (chapter != OleDbConstants.DB_NULL_HCHAPTER)
        {
            return OleDbHResults.DB_E_BADCHAPTER;
        }
        if ((_properties.Updatability & OleDbConstants.DBPROPVAL_UP_INSERT) == 0)
        {
            return OleDbHResults.DB_E_NOTSUPPORTED;
        }
        if (!_isTableBacked || _table is null || _database is null || _tableEntry is null)
        {
            return OleDbHResults.DB_E_NOTSUPPORTED;
        }

        CompiledAccessor? accessor = null;
        if (hAccessor != OleDbConstants.DB_NULL_HACCESSOR)
        {
            if (!_accessors.TryGet(hAccessor, out accessor) || accessor is null || !accessor.IsRowAccessor)
            {
                return OleDbHResults.DB_E_BADACCESSORHANDLE;
            }
            if (accessor.Bindings.Length > 0 && pData is null)
            {
                return HResults.E_INVALIDARG;
            }
        }

        var staged = accessor is not null ? new OleDbStagedInput[accessor.Bindings.Length] : [];
        bool anyReadError = false;
        if (accessor is not null && staged.Length > 0)
        {
            OleDbAccessorManager.ExecuteReadInput(accessor, pData, setOffset: 0, staged, out anyReadError);
        }

        var coercedValues = new (int ColIndex, ColumnDescriptor Column, NativeValue Value, OleDbInputIntent Intent)[staged.Length];
        int validCount = 0;
        List<OleDbErrorRecordEntry>? errors = null;

        for (int i = 0; i < staged.Length; i++)
        {
            ref OleDbStagedInput s = ref staged[i];
            if (s.Intent == OleDbInputIntent.Error)
            {
                (errors ??= []).Add(MakeError(OleDbHResults.DB_E_ERRORSOCCURRED, OleDbIids.IRowsetChange, s.ErrorDetail ?? "Binding read error."));
                continue;
            }
            if (s.Intent is OleDbInputIntent.Ignore or OleDbInputIntent.Default)
            {
                continue;
            }
            OleDbColumnSchema? colSchema = accessor!.Bindings[i].Schema;
            if (colSchema is null || colSchema.IsBookmark || colSchema.SourceColumn is null)
            {
                s.Intent = OleDbInputIntent.Error;
                s.OutputStatus = OleDbConstants.DBSTATUS_E_PERMISSIONDENIED;
                anyReadError = true;
                (errors ??= []).Add(MakeError(OleDbHResults.DB_E_ERRORSOCCURRED, OleDbIids.IRowsetChange, $"Ordinal {s.Ordinal} is not writable."));
                continue;
            }
            ColumnDescriptor col = colSchema.SourceColumn;
            if (col.CalculatedResultType is not null)
            {
                s.Intent = OleDbInputIntent.Error;
                s.OutputStatus = OleDbConstants.DBSTATUS_E_PERMISSIONDENIED;
                anyReadError = true;
                continue;
            }

            uint coerceSt = OleDbAccessorManager.CoerceNativeValueForColumn(col, in s.Value, out NativeValue coerced, out string? detail);
            if (coerceSt != OleDbConstants.DBSTATUS_S_OK)
            {
                s.Intent = OleDbInputIntent.Error;
                s.OutputStatus = coerceSt;
                anyReadError = true;
                (errors ??= []).Add(MakeError(OleDbHResults.DB_E_ERRORSOCCURRED, OleDbIids.IRowsetChange, detail ?? $"Conversion failed for column '{col.Name}'."));
                continue;
            }
            coercedValues[validCount++] = ((int)(colSchema.Ordinal - 1), col, coerced, s.Intent);
        }

        if (anyReadError)
        {
            if (accessor is not null) OleDbAccessorManager.WriteInputStatuses(accessor, pData, 0, staged);
            if (errors is not null) OleDbErrorPublisher.Publish(CollectionsMarshal.AsSpan(errors));
            return OleDbHResults.DB_E_ERRORSOCCURRED;
        }

        // Deferred mode (IRowsetUpdate): stage new row locally without touching durable file (II-14 §29).
        if (_properties.IRowsetUpdate)
        {
            if (rowHandleOut is not null && _properties.MaxOpenRows > 0 && _liveByHandle.Count >= _properties.MaxOpenRows)
            {
                return OleDbHResults.DB_E_MAXPENDCHANGESEXCEEDED;
            }
            EnsureAllPopulated();
            NativeValue[] pending = CreateDefaultRowValues(_table);
            var assigned = new bool[_table.Columns.Count];
            for (int i = 0; i < validCount; i++)
            {
                int colIdx = coercedValues[i].ColIndex;
                pending[colIdx] = coercedValues[i].Value;
                assigned[colIdx] = true;
            }
            int newIdx = _rows.Count;
            var syntheticBm = new RowId(0x8000_0000u | (uint)(newIdx + 1), 0);
            var slot = new RowSlot(newIdx, storageRowId: null, bookmarkId: syntheticBm, materializedValues: null)
            {
                PendingValues = pending,
                PendingAssigned = assigned,
                PendingStatus = OleDbConstants.DBPENDINGSTATUS_NEW,
            };
            _rows.Add(slot);
            _rowIndexByBookmark[syntheticBm] = newIdx;

            if (rowHandleOut is not null)
            {
                if (!TryAcquireRowHandle(newIdx, out nuint hNew))
                {
                    _rows.RemoveAt(newIdx);
                    _rowIndexByBookmark.Remove(syntheticBm);
                    return OleDbHResults.DB_E_MAXPENDCHANGESEXCEEDED;
                }
                *rowHandleOut = hNew;
            }
            if (accessor is not null) OleDbAccessorManager.WriteInputStatuses(accessor, pData, 0, staged);
            return HResults.S_OK;
        }

        // Immediate mode: insert via shared CalcDb.Isam EditFrame!
        int insertHr = ApplyImmediateInsert(coercedValues.AsSpan(0, validCount), out RowId? insertedRowId, out OleDbErrorRecordEntry? failErr);
        if (insertHr < 0 || insertedRowId is not { } rid)
        {
            if (accessor is not null) OleDbAccessorManager.WriteInputStatuses(accessor, pData, 0, staged);
            if (failErr is not null) OleDbErrorPublisher.Publish([failErr]);
            return insertHr < 0 ? insertHr : OleDbHResults.E_FAIL;
        }

        EnsureAllPopulated();
        int idx = _rows.Count;
        var newSlot = new RowSlot(idx, storageRowId: rid, bookmarkId: rid, materializedValues: null)
        {
            OriginalValues = ReadStoredValues(rid),
            SettledReceipt = true,
        };
        _rows.Add(newSlot);
        _rowIndexByBookmark[rid] = idx;

        if (accessor is not null) OleDbAccessorManager.WriteInputStatuses(accessor, pData, 0, staged);
        if (rowHandleOut is not null)
        {
            if (!TryAcquireRowHandle(idx, out nuint hRow))
            {
                return OleDbHResults.DB_S_ROWLIMITEXCEEDED;
            }
            *rowHandleOut = hRow;
        }
        return HResults.S_OK;
    }

    private int DeleteRowsCore(nuint chapter, ulong count, nuint* handles, uint* statusesOut)
    {
        if (!CheckUsable(OleDbIids.IRowsetChange))
        {
            return HResults.E_UNEXPECTED;
        }
        if (chapter != OleDbConstants.DB_NULL_HCHAPTER)
        {
            return OleDbHResults.DB_E_BADCHAPTER;
        }
        if ((_properties.Updatability & OleDbConstants.DBPROPVAL_UP_DELETE) == 0)
        {
            return OleDbHResults.DB_E_NOTSUPPORTED;
        }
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
        List<OleDbErrorRecordEntry>? errors = null;

        for (ulong i = 0; i < count; i++)
        {
            if (!_liveByHandle.TryGetValue(handles[i], out LiveRowHandle? entry))
            {
                if (statusesOut is not null) statusesOut[i] = OleDbConstants.DBROWSTATUS_E_INVALID;
                failed++;
                continue;
            }
            RowSlot slot = entry.Slot;
            if (slot.PermanentlyDeleted || slot.PendingStatus == OleDbConstants.DBPENDINGSTATUS_DELETED)
            {
                if (statusesOut is not null) statusesOut[i] = OleDbConstants.DBROWSTATUS_E_DELETED;
                failed++;
                continue;
            }

            if (_properties.IRowsetUpdate)
            {
                if (slot.PendingStatus == OleDbConstants.DBPENDINGSTATUS_NEW)
                {
                    slot.PendingValues = null;
                    slot.PendingAssigned = null;
                    slot.PendingStatus = OleDbConstants.DBPENDINGSTATUS_UNCHANGED;
                    slot.PermanentlyDeleted = true;
                }
                else
                {
                    if (slot.OriginalValues is null && slot.StorageRowId is { } origRid)
                    {
                        slot.OriginalValues = ReadStoredValues(origRid);
                    }
                    slot.PendingStatus = OleDbConstants.DBPENDINGSTATUS_DELETED;
                }
                if (statusesOut is not null) statusesOut[i] = OleDbConstants.DBROWSTATUS_S_OK;
                ok++;
                continue;
            }

            // Immediate delete via EditFrame!
            if (slot.StorageRowId is not { } delRid)
            {
                if (statusesOut is not null) statusesOut[i] = OleDbConstants.DBROWSTATUS_E_DELETED;
                failed++;
                continue;
            }

            uint rowSt = ApplyImmediateDelete(delRid, out OleDbErrorRecordEntry? delErr);
            if (statusesOut is not null) statusesOut[i] = rowSt;
            if (rowSt == OleDbConstants.DBROWSTATUS_S_OK)
            {
                slot.PermanentlyDeleted = true;
                slot.SettledReceipt = true;
                ok++;
            }
            else
            {
                failed++;
                if (delErr is not null) (errors ??= []).Add(delErr);
            }
        }

        if (errors is not null)
        {
            OleDbErrorPublisher.Publish(CollectionsMarshal.AsSpan(errors));
        }

        if (failed == 0) return HResults.S_OK;
        return ok > 0 ? OleDbHResults.DB_S_ERRORSOCCURRED : OleDbHResults.DB_E_ERRORSOCCURRED;
    }

    // --- IRowsetUpdate (exposed iff EffectiveProperties.IRowsetUpdate) ---

    private int GetOriginalDataCore(nuint hRow, nuint hAccessor, byte* pData)
    {
        if (!CheckUsable(OleDbIids.IRowsetUpdate))
        {
            return HResults.E_UNEXPECTED;
        }
        if (!_liveByHandle.TryGetValue(hRow, out LiveRowHandle? entry))
        {
            return OleDbHResults.DB_E_BADROWHANDLE;
        }
        if (!_accessors.TryGet(hAccessor, out CompiledAccessor? accessor) || accessor is null || !accessor.IsRowAccessor)
        {
            return OleDbHResults.DB_E_BADACCESSORHANDLE;
        }

        RowSlot slot = entry.Slot;
        if (slot.PermanentlyDeleted)
        {
            return OleDbHResults.DB_E_DELETEDROW;
        }
        if (slot.PendingStatus == OleDbConstants.DBPENDINGSTATUS_NEW && _table is not null)
        {
            NativeValue[] defaults = CreateDefaultRowValues(_table);
            return OleDbAccessorManager.ExecuteGetDataFromValues(accessor, slot.BookmarkId, defaults, pData);
        }
        if (slot.OriginalValues is not null)
        {
            return OleDbAccessorManager.ExecuteGetDataFromValues(accessor, slot.BookmarkId, slot.OriginalValues, pData);
        }
        if (_readCursor is not null && slot.StorageRowId is { } rid)
        {
            if (_readCursor.SetBookmark(TableBookmark.Encode(rid)) is not null)
            {
                return OleDbHResults.DB_E_DELETEDROW;
            }
            return OleDbAccessorManager.ExecuteGetData(accessor, rid, _readCursor, pData);
        }
        return OleDbHResults.DB_E_DELETEDROW;
    }

    private int GetRowStatusCore(nuint chapter, ulong count, nuint* handles, uint* statusesOut)
    {
        if (!CheckUsable(OleDbIids.IRowsetUpdate))
        {
            return HResults.E_UNEXPECTED;
        }
        if (chapter != OleDbConstants.DB_NULL_HCHAPTER)
        {
            return OleDbHResults.DB_E_BADCHAPTER;
        }
        if (count == 0)
        {
            return HResults.S_OK;
        }
        if (handles is null || statusesOut is null)
        {
            return HResults.E_INVALIDARG;
        }

        ulong ok = 0;
        ulong invalid = 0;
        for (ulong i = 0; i < count; i++)
        {
            if (_liveByHandle.TryGetValue(handles[i], out LiveRowHandle? entry))
            {
                statusesOut[i] = entry.Slot.PermanentlyDeleted
                    ? OleDbConstants.DBPENDINGSTATUS_INVALIDROW
                    : entry.Slot.PendingStatus;
                ok++;
            }
            else
            {
                statusesOut[i] = OleDbConstants.DBPENDINGSTATUS_INVALIDROW;
                invalid++;
            }
        }
        if (invalid == 0) return HResults.S_OK;
        return ok > 0 ? OleDbHResults.DB_S_ERRORSOCCURRED : OleDbHResults.DB_E_ERRORSOCCURRED;
    }

    private int GetPendingRowsCore(nuint chapter, uint statusMask, ulong* countOut, nuint** handlesOut, uint** statusesOut)
    {
        if (countOut is not null) *countOut = 0;
        if (handlesOut is not null) *handlesOut = null;
        if (statusesOut is not null) *statusesOut = null;

        if (!CheckUsable(OleDbIids.IRowsetUpdate))
        {
            return HResults.E_UNEXPECTED;
        }
        if (chapter != OleDbConstants.DB_NULL_HCHAPTER)
        {
            return OleDbHResults.DB_E_BADCHAPTER;
        }
        if (countOut is null)
        {
            return HResults.E_INVALIDARG;
        }

        var matched = new List<RowSlot>();
        for (int i = 0; i < _rows.Count; i++)
        {
            RowSlot slot = _rows[i];
            if (!slot.PermanentlyDeleted && (slot.PendingStatus & statusMask) != 0)
            {
                matched.Add(slot);
            }
        }

        if (matched.Count == 0)
        {
            return OleDbHResults.S_FALSE;
        }

        nuint* outH = handlesOut is not null ? OleDbTaskMem.AllocZeroed<nuint>((nuint)matched.Count) : null;
        if (handlesOut is not null && outH is null)
        {
            return OleDbHResults.E_OUTOFMEMORY;
        }
        uint* outSt = statusesOut is not null ? OleDbTaskMem.AllocZeroed<uint>((nuint)matched.Count) : null;
        if (statusesOut is not null && outSt is null)
        {
            if (outH is not null) OleDbTaskMem.CoTaskMemFree(outH);
            return OleDbHResults.E_OUTOFMEMORY;
        }

        for (int i = 0; i < matched.Count; i++)
        {
            if (outH is not null)
            {
                _ = TryAcquireRowHandle(matched[i].Index, out nuint h);
                outH[i] = h;
            }
            if (outSt is not null)
            {
                outSt[i] = matched[i].PendingStatus;
            }
        }

        *countOut = (ulong)matched.Count;
        if (handlesOut is not null) *handlesOut = outH;
        if (statusesOut is not null) *statusesOut = outSt;
        return HResults.S_OK;
    }

    private int UndoCore(nuint chapter, ulong cRows, nuint* rghRows, ulong* pcRowsUndone, nuint** prgRowsUndone, uint** prgRowStatus)
    {
        if (pcRowsUndone is not null) *pcRowsUndone = 0;
        if (prgRowsUndone is not null) *prgRowsUndone = null;
        if (prgRowStatus is not null) *prgRowStatus = null;

        if (!CheckUsable(OleDbIids.IRowsetUpdate))
        {
            return HResults.E_UNEXPECTED;
        }
        if (chapter != OleDbConstants.DB_NULL_HCHAPTER)
        {
            return OleDbHResults.DB_E_BADCHAPTER;
        }
        if (cRows > 0 && rghRows is null)
        {
            return HResults.E_INVALIDARG;
        }

        var targets = new List<(nuint Handle, RowSlot? Slot)>();
        if (cRows == 0)
        {
            for (int i = 0; i < _rows.Count; i++)
            {
                RowSlot slot = _rows[i];
                if (!slot.PermanentlyDeleted && slot.PendingStatus != OleDbConstants.DBPENDINGSTATUS_UNCHANGED)
                {
                    nuint h = _liveBySlotIndex.TryGetValue(slot.Index, out LiveRowHandle? lh) ? lh.Handle : OleDbConstants.DB_NULL_HROW;
                    targets.Add((h, slot));
                }
            }
        }
        else
        {
            for (ulong i = 0; i < cRows; i++)
            {
                nuint h = rghRows[i];
                targets.Add((h, _liveByHandle.TryGetValue(h, out LiveRowHandle? lh) ? lh.Slot : null));
            }
        }

        if (targets.Count == 0)
        {
            return HResults.S_OK;
        }

        var statuses = new uint[targets.Count];
        int ok = 0;
        int failed = 0;
        for (int i = 0; i < targets.Count; i++)
        {
            RowSlot? slot = targets[i].Slot;
            if (slot is null || slot.PermanentlyDeleted)
            {
                statuses[i] = OleDbConstants.DBROWSTATUS_E_INVALID;
                failed++;
                continue;
            }
            if (slot.PendingStatus == OleDbConstants.DBPENDINGSTATUS_NEW)
            {
                slot.PendingValues = null;
                slot.PendingAssigned = null;
                slot.PendingStatus = OleDbConstants.DBPENDINGSTATUS_UNCHANGED;
                slot.PermanentlyDeleted = true;
            }
            else
            {
                slot.PendingValues = null;
                slot.PendingStatus = OleDbConstants.DBPENDINGSTATUS_UNCHANGED;
            }
            statuses[i] = OleDbConstants.DBROWSTATUS_S_OK;
            ok++;
        }

        PublishRowsetBatchResults(targets, statuses, pcRowsUndone, prgRowsUndone, prgRowStatus);
        if (failed == 0) return HResults.S_OK;
        return ok > 0 ? OleDbHResults.DB_S_ERRORSOCCURRED : OleDbHResults.DB_E_ERRORSOCCURRED;
    }

    private int UpdateCore(nuint chapter, ulong cRows, nuint* rghRows, ulong* pcRows, nuint** prgRows, uint** prgRowStatus)
    {
        if (pcRows is not null) *pcRows = 0;
        if (prgRows is not null) *prgRows = null;
        if (prgRowStatus is not null) *prgRowStatus = null;

        if (!CheckUsable(OleDbIids.IRowsetUpdate))
        {
            return HResults.E_UNEXPECTED;
        }
        if (chapter != OleDbConstants.DB_NULL_HCHAPTER)
        {
            return OleDbHResults.DB_E_BADCHAPTER;
        }
        if (cRows > 0 && rghRows is null)
        {
            return HResults.E_INVALIDARG;
        }

        var targets = new List<(nuint Handle, RowSlot? Slot)>();
        if (cRows == 0)
        {
            for (int i = 0; i < _rows.Count; i++)
            {
                RowSlot slot = _rows[i];
                if (!slot.PermanentlyDeleted && slot.PendingStatus != OleDbConstants.DBPENDINGSTATUS_UNCHANGED)
                {
                    nuint h = _liveBySlotIndex.TryGetValue(slot.Index, out LiveRowHandle? lh) ? lh.Handle : OleDbConstants.DB_NULL_HROW;
                    targets.Add((h, slot));
                }
            }
        }
        else
        {
            for (ulong i = 0; i < cRows; i++)
            {
                nuint h = rghRows[i];
                targets.Add((h, _liveByHandle.TryGetValue(h, out LiveRowHandle? lh) ? lh.Slot : null));
            }
        }

        if (targets.Count == 0)
        {
            return HResults.S_OK;
        }

        // Submit each pending row independently through shared CalcDb.Isam EditFrame!
        // T-PLAT-56 / II-14 §29: once row k is accepted by ISAM, immediately settle its receipt
        // (PendingStatus = UNCHANGED, SettledReceipt = true, updated StorageRowId/OriginalValues)
        // BEFORE processing row k+1 or allocating output status arrays/error records, so a later
        // failure or retry NEVER replays an already-settled row!
        var statuses = new uint[targets.Count];
        List<OleDbErrorRecordEntry>? errors = null;
        int ok = 0;
        int failed = 0;

        for (int i = 0; i < targets.Count; i++)
        {
            RowSlot? slot = targets[i].Slot;
            if (slot is null)
            {
                statuses[i] = OleDbConstants.DBROWSTATUS_E_INVALID;
                failed++;
                continue;
            }
            if (slot.PermanentlyDeleted)
            {
                statuses[i] = OleDbConstants.DBROWSTATUS_E_DELETED;
                failed++;
                continue;
            }

            uint st = slot.PendingStatus;
            if (st == OleDbConstants.DBPENDINGSTATUS_UNCHANGED)
            {
                // Already settled (or never changed): no-op, never replays!
                statuses[i] = OleDbConstants.DBROWSTATUS_S_OK;
                ok++;
                continue;
            }

            if (st == OleDbConstants.DBPENDINGSTATUS_NEW)
            {
                uint rowSt = CommitPendingInsert(slot, out OleDbErrorRecordEntry? err);
                statuses[i] = rowSt;
                if (rowSt == OleDbConstants.DBROWSTATUS_S_OK)
                {
                    ok++;
                }
                else
                {
                    failed++;
                    if (err is not null) (errors ??= []).Add(err);
                }
            }
            else if (st == OleDbConstants.DBPENDINGSTATUS_CHANGED)
            {
                uint rowSt = CommitPendingModify(slot, out OleDbErrorRecordEntry? err);
                statuses[i] = rowSt;
                if (rowSt == OleDbConstants.DBROWSTATUS_S_OK)
                {
                    ok++;
                }
                else
                {
                    failed++;
                    if (err is not null) (errors ??= []).Add(err);
                }
            }
            else if (st == OleDbConstants.DBPENDINGSTATUS_DELETED)
            {
                uint rowSt = CommitPendingDelete(slot, out OleDbErrorRecordEntry? err);
                statuses[i] = rowSt;
                if (rowSt == OleDbConstants.DBROWSTATUS_S_OK)
                {
                    ok++;
                }
                else
                {
                    failed++;
                    if (err is not null) (errors ??= []).Add(err);
                }
            }
        }

        // Publish optional out arrays & extended error records AFTER receipts are settled (T-PLAT-56).
        PublishRowsetBatchResults(targets, statuses, pcRows, prgRows, prgRowStatus);
        if (errors is not null)
        {
            OleDbErrorPublisher.Publish(CollectionsMarshal.AsSpan(errors));
        }

        if (failed == 0) return HResults.S_OK;
        return ok > 0 ? OleDbHResults.DB_S_ERRORSOCCURRED : OleDbHResults.DB_E_ERRORSOCCURRED;
    }

    private void PublishRowsetBatchResults(
        List<(nuint Handle, RowSlot? Slot)> targets,
        uint[] statuses,
        ulong* pcRows,
        nuint** prgRows,
        uint** prgRowStatus)
    {
        if (pcRows is not null) *pcRows = (ulong)targets.Count;
        if (prgRows is not null)
        {
            nuint* outH = OleDbTaskMem.AllocZeroed<nuint>((nuint)targets.Count);
            if (outH is not null)
            {
                for (int i = 0; i < targets.Count; i++)
                {
                    nuint h = targets[i].Handle;
                    if (h != OleDbConstants.DB_NULL_HROW && _liveByHandle.TryGetValue(h, out LiveRowHandle? lh))
                    {
                        lh.RefCount = checked(lh.RefCount + 1);
                    }
                    else if (targets[i].Slot is { } slot)
                    {
                        _ = TryAcquireRowHandle(slot.Index, out h);
                    }
                    outH[i] = h;
                }
                *prgRows = outH;
            }
        }
        if (prgRowStatus is not null)
        {
            uint* outSt = OleDbTaskMem.AllocZeroed<uint>((nuint)targets.Count);
            if (outSt is not null)
            {
                for (int i = 0; i < targets.Count; i++)
                {
                    outSt[i] = statuses[i];
                }
                *prgRowStatus = outSt;
            }
        }
    }

    // --- Shared CalcDb.Isam EditFrame mutation helpers ---

    private uint CommitPendingInsert(RowSlot slot, out OleDbErrorRecordEntry? error)
    {
        error = null;
        if (_table is null || slot.PendingValues is null)
        {
            return OleDbConstants.DBROWSTATUS_E_FAIL;
        }

        var assignments = new List<(int ColIndex, ColumnDescriptor Column, NativeValue Value, OleDbInputIntent Intent)>();
        for (int c = 0; c < _table.Columns.Count; c++)
        {
            ColumnDescriptor col = _table.Columns[c];
            if (col.CalculatedResultType is not null) continue;
            if (slot.PendingAssigned is not null && c < slot.PendingAssigned.Length && !slot.PendingAssigned[c]) continue;
            NativeValue val = slot.PendingValues[c];
            if (col.IsAutoNumber && val.Kind == NativeKind.Null) continue;
            assignments.Add((c, col, val, val.Kind == NativeKind.Null ? OleDbInputIntent.Null : OleDbInputIntent.Value));
        }

        int hr = ApplyImmediateInsert(CollectionsMarshal.AsSpan(assignments), out RowId? insertedRowId, out error);
        if (hr < 0 || insertedRowId is not { } rid)
        {
            return MapHrToRowStatus(hr);
        }

        // Settle receipt immediately!
        _rowIndexByBookmark.Remove(slot.BookmarkId);
        slot.StorageRowId = rid;
        slot.BookmarkId = rid;
        _rowIndexByBookmark[rid] = slot.Index;
        slot.OriginalValues = ReadStoredValues(rid);
        slot.PendingValues = null;
        slot.PendingAssigned = null;
        slot.PendingStatus = OleDbConstants.DBPENDINGSTATUS_UNCHANGED;
        slot.SettledReceipt = true;
        return OleDbConstants.DBROWSTATUS_S_OK;
    }

    private uint CommitPendingModify(RowSlot slot, out OleDbErrorRecordEntry? error)
    {
        error = null;
        if (_table is null || slot.StorageRowId is not { } rid || slot.PendingValues is null)
        {
            return OleDbConstants.DBROWSTATUS_E_DELETED;
        }

        // Optimistic concurrency check: verify stored row matches captured OriginalValues before updating!
        NativeValue[]? liveNow = ReadStoredValues(rid);
        if (liveNow is null)
        {
            error = MakeError(OleDbHResults.DB_E_DELETEDROW, OleDbIids.IRowsetUpdate, "Target row was deleted before deferred Update.");
            return OleDbConstants.DBROWSTATUS_E_DELETED;
        }
        if (slot.OriginalValues is not null && !RowsEqual(slot.OriginalValues, liveNow))
        {
            error = MakeError(OleDbHResults.DB_E_CONCURRENCYVIOLATION, OleDbIids.IRowsetUpdate, "Optimistic concurrency violation: row was modified since it was read.");
            return OleDbConstants.DBROWSTATUS_E_CONCURRENCYVIOLATION;
        }

        var assignments = new List<(int ColIndex, ColumnDescriptor Column, NativeValue Value, OleDbInputIntent Intent)>();
        for (int c = 0; c < _table.Columns.Count; c++)
        {
            ColumnDescriptor col = _table.Columns[c];
            if (col.IsAutoNumber || col.CalculatedResultType is not null) continue;
            NativeValue pendingVal = slot.PendingValues[c];
            if (slot.OriginalValues is null || !NativeValue.SameStored(in slot.OriginalValues[c], in pendingVal))
            {
                assignments.Add((c, col, pendingVal, pendingVal.Kind == NativeKind.Null ? OleDbInputIntent.Null : OleDbInputIntent.Value));
            }
        }

        int hr = ApplyImmediateModify(rid, CollectionsMarshal.AsSpan(assignments), out _, out error);
        if (hr < 0)
        {
            return MapHrToRowStatus(hr);
        }

        slot.OriginalValues = ReadStoredValues(rid);
        slot.PendingValues = null;
        slot.PendingStatus = OleDbConstants.DBPENDINGSTATUS_UNCHANGED;
        slot.SettledReceipt = true;
        return OleDbConstants.DBROWSTATUS_S_OK;
    }

    private uint CommitPendingDelete(RowSlot slot, out OleDbErrorRecordEntry? error)
    {
        error = null;
        if (slot.StorageRowId is not { } rid)
        {
            return OleDbConstants.DBROWSTATUS_E_DELETED;
        }

        NativeValue[]? liveNow = ReadStoredValues(rid);
        if (liveNow is null)
        {
            error = MakeError(OleDbHResults.DB_E_DELETEDROW, OleDbIids.IRowsetUpdate, "Target row was already deleted.");
            return OleDbConstants.DBROWSTATUS_E_DELETED;
        }
        if (slot.OriginalValues is not null && !RowsEqual(slot.OriginalValues, liveNow))
        {
            error = MakeError(OleDbHResults.DB_E_CONCURRENCYVIOLATION, OleDbIids.IRowsetUpdate, "Optimistic concurrency violation before deferred Delete.");
            return OleDbConstants.DBROWSTATUS_E_CONCURRENCYVIOLATION;
        }

        uint rowSt = ApplyImmediateDelete(rid, out error);
        if (rowSt == OleDbConstants.DBROWSTATUS_S_OK)
        {
            slot.PendingValues = null;
            slot.PendingStatus = OleDbConstants.DBPENDINGSTATUS_UNCHANGED;
            slot.PermanentlyDeleted = true;
            slot.SettledReceipt = true;
        }
        return rowSt;
    }

    private int ApplyImmediateInsert(
        ReadOnlySpan<(int ColIndex, ColumnDescriptor Column, NativeValue Value, OleDbInputIntent Intent)> assignments,
        out RowId? insertedRowId,
        out OleDbErrorRecordEntry? error)
    {
        insertedRowId = null;
        error = null;
        if (_database is null || _tableEntry is null || _table is null)
        {
            return OleDbHResults.DB_E_NOTSUPPORTED;
        }
        if (_database.IsReadOnly)
        {
            error = MakeError(OleDbHResults.E_FAIL, OleDbIids.IRowsetChange, "Operation must use an updateable query (database opened read-only).");
            return OleDbHResults.E_FAIL;
        }
        TableEditContext? editCtx = _database.Session.EditContext(_tableEntry, out string? ctxFail);
        if (editCtx is null)
        {
            error = MakeError(OleDbHResults.E_FAIL, OleDbIids.IRowsetChange, ctxFail ?? "Cannot open table edit context.");
            return OleDbHResults.E_FAIL;
        }
        using TableCursor? mutCursor = OpenMutableCursor();
        if (mutCursor is null)
        {
            error = MakeError(OleDbHResults.E_FAIL, OleDbIids.IRowsetChange, "Cannot open mutable table cursor.");
            return OleDbHResults.E_FAIL;
        }

        using var frame = new EditFrame(editCtx, mutCursor, _session.Transactions, updatable: true)
        {
            LockEdits = false,
            AllowExplicitTxnReedit = true,
        };
        EditOutcome addRes = frame.AddNew();
        if (!addRes.Succeeded)
        {
            return MapEditFailure(addRes.Error, addRes.Open, addRes.Detail, OleDbIids.IRowsetChange, out _, out error);
        }

        for (int i = 0; i < assignments.Length; i++)
        {
            var (_, col, val, intent) = assignments[i];
            if (intent is OleDbInputIntent.Ignore or OleDbInputIntent.Default) continue;
            EditOutcome assignRes = frame.AssignNative(col, val);
            if (!assignRes.Succeeded)
            {
                _ = frame.CancelUpdate();
                return MapEditFailure(assignRes.Error, assignRes.Open, assignRes.Detail, OleDbIids.IRowsetChange, out _, out error);
            }
        }

        UpdateOutcome updRes = frame.Update();
        if (!updRes.Succeeded)
        {
            _ = frame.CancelUpdate();
            return MapEditFailure(updRes.Error, updRes.Open, updRes.Detail, OleDbIids.IRowsetChange, out _, out error);
        }

        insertedRowId = updRes.Change?.Inserted ?? mutCursor.CurrentRow;
        return HResults.S_OK;
    }

    private int ApplyImmediateModify(
        RowId targetRowId,
        ReadOnlySpan<(int ColIndex, ColumnDescriptor Column, NativeValue Value, OleDbInputIntent Intent)> assignments,
        out uint failDbStatus,
        out OleDbErrorRecordEntry? error)
    {
        failDbStatus = OleDbConstants.DBSTATUS_S_OK;
        error = null;
        if (_database is null || _tableEntry is null || _table is null)
        {
            return OleDbHResults.DB_E_NOTSUPPORTED;
        }
        if (_database.IsReadOnly)
        {
            error = MakeError(OleDbHResults.E_FAIL, OleDbIids.IRowsetChange, "Operation must use an updateable query (database opened read-only).");
            return OleDbHResults.E_FAIL;
        }
        TableEditContext? editCtx = _database.Session.EditContext(_tableEntry, out string? ctxFail);
        if (editCtx is null)
        {
            error = MakeError(OleDbHResults.E_FAIL, OleDbIids.IRowsetChange, ctxFail ?? "Cannot open table edit context.");
            return OleDbHResults.E_FAIL;
        }
        using TableCursor? mutCursor = OpenMutableCursor();
        if (mutCursor is null || mutCursor.SetBookmark(TableBookmark.Encode(targetRowId)) is not null)
        {
            error = MakeError(OleDbHResults.DB_E_DELETEDROW, OleDbIids.IRowsetChange, "Record is deleted.");
            return OleDbHResults.DB_E_DELETEDROW;
        }

        using var frame = new EditFrame(editCtx, mutCursor, _session.Transactions, updatable: true)
        {
            LockEdits = false,
            AllowExplicitTxnReedit = true,
        };
        EditOutcome editRes = frame.Edit();
        if (!editRes.Succeeded)
        {
            return MapEditFailure(editRes.Error, editRes.Open, editRes.Detail, OleDbIids.IRowsetChange, out failDbStatus, out error);
        }

        for (int i = 0; i < assignments.Length; i++)
        {
            var (_, col, val, intent) = assignments[i];
            if (intent is OleDbInputIntent.Ignore or OleDbInputIntent.Default) continue;
            EditOutcome assignRes = frame.AssignNative(col, val);
            if (!assignRes.Succeeded)
            {
                _ = frame.CancelUpdate();
                return MapEditFailure(assignRes.Error, assignRes.Open, assignRes.Detail, OleDbIids.IRowsetChange, out failDbStatus, out error);
            }
        }

        UpdateOutcome updRes = frame.Update();
        if (!updRes.Succeeded)
        {
            _ = frame.CancelUpdate();
            return MapEditFailure(updRes.Error, updRes.Open, updRes.Detail, OleDbIids.IRowsetChange, out failDbStatus, out error);
        }

        return HResults.S_OK;
    }

    private uint ApplyImmediateDelete(RowId targetRowId, out OleDbErrorRecordEntry? error)
    {
        error = null;
        if (_database is null || _tableEntry is null || _table is null || _database.IsReadOnly)
        {
            error = MakeError(OleDbHResults.DB_E_NOTSUPPORTED, OleDbIids.IRowsetChange, "Database or rowset is read-only.");
            return OleDbConstants.DBROWSTATUS_E_PERMISSIONDENIED;
        }
        TableEditContext? editCtx = _database.Session.EditContext(_tableEntry, out string? ctxFail);
        if (editCtx is null)
        {
            error = MakeError(OleDbHResults.E_FAIL, OleDbIids.IRowsetChange, ctxFail ?? "Cannot open table edit context.");
            return OleDbConstants.DBROWSTATUS_E_FAIL;
        }
        using TableCursor? mutCursor = OpenMutableCursor();
        if (mutCursor is null || mutCursor.SetBookmark(TableBookmark.Encode(targetRowId)) is not null)
        {
            error = MakeError(OleDbHResults.DB_E_DELETEDROW, OleDbIids.IRowsetChange, "Record is deleted.");
            return OleDbConstants.DBROWSTATUS_E_DELETED;
        }

        using var frame = new EditFrame(editCtx, mutCursor, _session.Transactions, updatable: true)
        {
            LockEdits = false,
            AllowExplicitTxnReedit = true,
        };
        UpdateOutcome delRes = frame.Delete();
        if (!delRes.Succeeded)
        {
            int hr = MapEditFailure(delRes.Error, delRes.Open, delRes.Detail, OleDbIids.IRowsetChange, out _, out error);
            return MapHrToRowStatus(hr);
        }
        return OleDbConstants.DBROWSTATUS_S_OK;
    }

    private int MapEditFailure(
        MutationError? mutErr,
        MutationOpen open,
        string? detail,
        in Guid iid,
        out uint dbStatus,
        out OleDbErrorRecordEntry? record)
    {
        dbStatus = OleDbConstants.DBSTATUS_E_UNAVAILABLE;
        int hr;
        uint minor = 0;
        string msg;

        if (mutErr is { } err)
        {
            minor = (uint)err.Number;
            msg = detail ?? $"ISAM mutation error {err.Number}.";
            switch (err.Number)
            {
                case MutationError.Duplicate:
                case MutationError.NullInIndex:
                case MutationError.Required:
                case MutationError.ZeroLength:
                case MutationError.RuleWithText:
                case MutationError.RuleWithoutText:
                case MutationError.RelatedRecordsExist:
                case MutationError.RelatedRecordRequired:
                    hr = OleDbHResults.DB_E_INTEGRITYVIOLATION;
                    dbStatus = OleDbConstants.DBSTATUS_E_INTEGRITYVIOLATION;
                    break;
                case MutationError.WriteConflict:
                case MutationError.LockedBySession:
                    hr = OleDbHResults.DB_E_CONCURRENCYVIOLATION;
                    dbStatus = OleDbConstants.DBSTATUS_E_UNAVAILABLE;
                    break;
                case MutationError.RecordDeleted:
                    hr = OleDbHResults.DB_E_DELETEDROW;
                    dbStatus = OleDbConstants.DBSTATUS_E_UNAVAILABLE;
                    break;
                case MutationError.FieldTooSmall:
                    hr = OleDbHResults.DB_E_ERRORSOCCURRED;
                    dbStatus = OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
                    break;
                case MutationError.ReadOnly:
                case MutationError.ReadOnlyCalculatedField:
                    hr = OleDbHResults.DB_E_ERRORSOCCURRED;
                    dbStatus = OleDbConstants.DBSTATUS_E_PERMISSIONDENIED;
                    break;
                default:
                    hr = OleDbHResults.DB_E_ERRORSOCCURRED;
                    break;
            }
        }
        else
        {
            hr = OleDbHResults.E_FAIL;
            msg = detail ?? $"Unmodelled mutation outcome ({open}).";
        }

        record = MakeError(hr, iid, msg, minor);
        return hr;
    }

    private static uint MapHrToRowStatus(int hr) => hr switch
    {
        OleDbHResults.DB_E_INTEGRITYVIOLATION => OleDbConstants.DBROWSTATUS_E_INTEGRITYVIOLATION,
        OleDbHResults.DB_E_CONCURRENCYVIOLATION => OleDbConstants.DBROWSTATUS_E_CONCURRENCYVIOLATION,
        OleDbHResults.DB_E_DELETEDROW => OleDbConstants.DBROWSTATUS_E_DELETED,
        OleDbHResults.DB_E_NOTSUPPORTED => OleDbConstants.DBROWSTATUS_E_PERMISSIONDENIED,
        _ => OleDbConstants.DBROWSTATUS_E_FAIL,
    };

    private OleDbErrorRecordEntry MakeError(int hr, in Guid iid, string description, uint minor = 0) =>
        new(hr, minor, _session.DataSource.IdentityInfo.Clsid, iid, OleDbDataSourceObject.OwnProgId, description);

    private static NativeValue[] CreateDefaultRowValues(TableDefinition table)
    {
        var vals = new NativeValue[table.Columns.Count];
        for (int i = 0; i < table.Columns.Count; i++)
        {
            vals[i] = table.Columns[i].TypeCode == NativeTypes.Boolean
                ? new NativeValue(NativeKind.Boolean) { Boolean = false }
                : NativeValue.Null;
        }
        return vals;
    }

    private static bool RowsEqual(NativeValue[] a, NativeValue[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (!NativeValue.SameStored(in a[i], in b[i]))
            {
                return false;
            }
        }
        return true;
    }

    // --- IColumnsInfo ---

    private int GetColumnInfoCore(ulong* countOut, DbColumnInfo** infoOut, char** stringsBufferOut) =>
        BuildColumnInfo(_columns, countOut, infoOut, stringsBufferOut);

    internal static int BuildColumnInfo(OleDbColumnSchema[] columns, ulong* countOut, DbColumnInfo** infoOut, char** stringsBufferOut)
    {
        if (countOut is null || infoOut is null || stringsBufferOut is null)
        {
            return HResults.E_INVALIDARG;
        }
        *countOut = 0;
        *infoOut = null;
        *stringsBufferOut = null;

        int count = columns.Length;
        if (count == 0)
        {
            return HResults.S_OK;
        }

        int totalChars = 0;
        for (int i = 0; i < count; i++)
        {
            if (!string.IsNullOrEmpty(columns[i].Name))
            {
                totalChars += columns[i].Name.Length + 1;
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
            OleDbColumnSchema col = columns[i];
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

    private int MapColumnIdsCore(ulong idCount, DbId* columnIds, ulong* ordinalsOut) =>
        MapColumnIds(_columns, idCount, columnIds, ordinalsOut);

    internal static int MapColumnIds(OleDbColumnSchema[] columns, ulong idCount, DbId* columnIds, ulong* ordinalsOut)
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
                for (int c = 0; c < columns.Length; c++)
                {
                    if (!columns[c].IsBookmark && string.Equals(columns[c].Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        found = columns[c].Ordinal;
                        break;
                    }
                }
            }
            else if (id.Kind is OleDbConstants.DBKIND_PROPID or OleDbConstants.DBKIND_GUID_PROPID or OleDbConstants.DBKIND_PGUID_PROPID
                && id.HasValidGuidForDefaultSet())
            {
                for (int c = 0; c < columns.Length; c++)
                {
                    if (columns[c].Ordinal == id.PropId)
                    {
                        found = columns[c].Ordinal;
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
                for (int i = 0; i < _rows.Count; i++)
                {
                    if (!_rows[i].PermanentlyDeleted) { rowIndex = i; return BookmarkResolution.Row; }
                }
                return BookmarkResolution.EmptyRowsetStandard;
            }
            if (pBookmark[0] == OleDbConstants.DBBMK_LAST)
            {
                standardTag = OleDbConstants.DBBMK_LAST;
                for (int i = _rows.Count - 1; i >= 0; i--)
                {
                    if (!_rows[i].PermanentlyDeleted) { rowIndex = i; return BookmarkResolution.Row; }
                }
                return BookmarkResolution.EmptyRowsetStandard;
            }
            return BookmarkResolution.Invalid;
        }
        if (cbBookmark == 8 && OleDbBookmark.TryDecode(new ReadOnlySpan<byte>(pBookmark, 8), out RowId bmId)
            && _rowIndexByBookmark.TryGetValue(bmId, out int idx)
            && !_rows[idx].PermanentlyDeleted)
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
        if (!CheckUsable(OleDbIids.IRowsetLocate))
        {
            return HResults.E_UNEXPECTED;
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
        if (!CheckUsable(OleDbIids.IRowsetLocate))
        {
            return HResults.E_UNEXPECTED;
        }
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
        if (!CheckUsable(OleDbIids.IRowsetLocate))
        {
            return HResults.E_UNEXPECTED;
        }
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
        if (!CheckUsable(OleDbIids.IRowsetLocate))
        {
            return HResults.E_UNEXPECTED;
        }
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
                RowId bm = _rows[idx].BookmarkId;
                hashesOut[i] = ((ulong)bm.Page << 8) | bm.Row;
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

    private static nint BuildRowsetChangeVtable()
    {
        nint* table = (nint*)NativeMemory.AllocZeroed(6, (nuint)sizeof(nint));
        table[0] = DualEntries.QueryInterfaceEntry;
        table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
        table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
        table[3] = (nint)(delegate* unmanaged<nint, nuint, ulong, nuint*, uint*, int>)&DeleteRowsEntry;
        table[4] = (nint)(delegate* unmanaged<nint, nuint, nuint, byte*, int>)&SetDataEntry;
        table[5] = (nint)(delegate* unmanaged<nint, nuint, nuint, byte*, nuint*, int>)&InsertRowEntry;
        return (nint)table;
    }

    private static nint BuildRowsetUpdateVtable()
    {
        nint* table = (nint*)NativeMemory.AllocZeroed(11, (nuint)sizeof(nint));
        table[0] = DualEntries.QueryInterfaceEntry;
        table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
        table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
        table[3] = (nint)(delegate* unmanaged<nint, nuint, ulong, nuint*, uint*, int>)&DeleteRowsEntry;
        table[4] = (nint)(delegate* unmanaged<nint, nuint, nuint, byte*, int>)&SetDataEntry;
        table[5] = (nint)(delegate* unmanaged<nint, nuint, nuint, byte*, nuint*, int>)&InsertRowEntry;
        table[6] = (nint)(delegate* unmanaged<nint, nuint, nuint, byte*, int>)&GetOriginalDataEntry;
        table[7] = (nint)(delegate* unmanaged<nint, nuint, uint, ulong*, nuint**, uint**, int>)&GetPendingRowsEntry;
        table[8] = (nint)(delegate* unmanaged<nint, nuint, ulong, nuint*, uint*, int>)&GetRowStatusEntry;
        table[9] = (nint)(delegate* unmanaged<nint, nuint, ulong, nuint*, ulong*, nuint**, uint**, int>)&UndoEntry;
        table[10] = (nint)(delegate* unmanaged<nint, nuint, ulong, nuint*, ulong*, nuint**, uint**, int>)&UpdateEntry;
        return (nint)table;
    }

    private static nint BuildConvertTypeVtable()
    {
        nint* table = (nint*)NativeMemory.AllocZeroed(4, (nuint)sizeof(nint));
        table[0] = DualEntries.QueryInterfaceEntry;
        table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
        table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
        table[3] = (nint)(delegate* unmanaged<nint, ushort, ushort, uint, int>)&CanConvertEntry;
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
            bool validOrdinal = false;
            for (int i = 0; i < rs._columns.Length; i++)
            {
                if (rs._columns[i].Ordinal == ordinal) { validOrdinal = true; break; }
            }
            return validOrdinal ? OleDbHResults.DB_E_NOTAREFERENCECOLUMN : OleDbHResults.DB_E_BADORDINAL;
        }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int GetSpecificationEntry(nint self, Guid* iid, nint* specOut)
    {
        if (specOut is null || iid is null)
        {
            if (specOut is not null) *specOut = 0;
            return HResults.E_INVALIDARG;
        }
        try
        {
            OleDbRowsetObject rs = Recover<OleDbRowsetObject>(self);
            if (rs._creatingCommand is not null)
            {
                return rs._creatingCommand.QueryInterface(*iid, specOut);
            }
            return rs._session.QueryInterface(*iid, specOut);
        }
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

    [UnmanagedCallersOnly]
    private static int DeleteRowsEntry(nint self, nuint chapter, ulong count, nuint* handles, uint* statusesOut)
    {
        try { return Recover<OleDbRowsetObject>(self).DeleteRowsCore(chapter, count, handles, statusesOut); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int SetDataEntry(nint self, nuint hRow, nuint hAccessor, byte* pData)
    {
        try { return Recover<OleDbRowsetObject>(self).SetDataCore(hRow, hAccessor, pData); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int InsertRowEntry(nint self, nuint chapter, nuint hAccessor, byte* pData, nuint* rowHandleOut)
    {
        try { return Recover<OleDbRowsetObject>(self).InsertRowCore(chapter, hAccessor, pData, rowHandleOut); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int GetOriginalDataEntry(nint self, nuint hRow, nuint hAccessor, byte* pData)
    {
        try { return Recover<OleDbRowsetObject>(self).GetOriginalDataCore(hRow, hAccessor, pData); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int GetPendingRowsEntry(nint self, nuint chapter, uint statusMask, ulong* countOut, nuint** handlesOut, uint** statusesOut)
    {
        try { return Recover<OleDbRowsetObject>(self).GetPendingRowsCore(chapter, statusMask, countOut, handlesOut, statusesOut); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int GetRowStatusEntry(nint self, nuint chapter, ulong count, nuint* handles, uint* statusesOut)
    {
        try { return Recover<OleDbRowsetObject>(self).GetRowStatusCore(chapter, count, handles, statusesOut); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int UndoEntry(nint self, nuint chapter, ulong cRows, nuint* rghRows, ulong* pcRowsUndone, nuint** prgRowsUndone, uint** prgRowStatus)
    {
        try { return Recover<OleDbRowsetObject>(self).UndoCore(chapter, cRows, rghRows, pcRowsUndone, prgRowsUndone, prgRowStatus); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int UpdateEntry(nint self, nuint chapter, ulong cRows, nuint* rghRows, ulong* pcRows, nuint** prgRows, uint** prgRowStatus)
    {
        try { return Recover<OleDbRowsetObject>(self).UpdateCore(chapter, cRows, rghRows, pcRows, prgRows, prgRowStatus); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int CanConvertEntry(nint self, ushort fromType, ushort toType, uint flags)
    {
        try
        {
            _ = Recover<OleDbRowsetObject>(self);
            return OleDbAccessorManager.CanConvert(fromType, toType, flags) ? HResults.S_OK : OleDbHResults.S_FALSE;
        }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int InterfaceSupportsErrorInfoEntry(nint self, Guid* riid)
    {
        if (riid is null) return HResults.E_INVALIDARG;
        try
        {
            OleDbRowsetObject rs = Recover<OleDbRowsetObject>(self);
            return rs.HeadFor(*riid) >= 0 && *riid != OleDbIids.ISupportErrorInfo ? HResults.S_OK : OleDbHResults.S_FALSE;
        }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }
}
