using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Com.Declarations;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Com.Dao;

/// <summary>
/// Child <c>Recordset2</c> returned by <c>Field.Value</c> on an ACCDB complex column (<c>dbComplexText = 109</c>,
/// <c>dbAttachment = 101</c>; <c>evidence/r-q63-ready-gate/complex-fields-and-column-history-accdb</c>, R-COMPLEX-1 CX-READ/CX-ATT).
/// Backs both read-only traversal (filtering the backing <c>f_*</c> flat table by <c>_&lt;col&gt; == parentFkId</c>) and
/// nested <c>AddNew</c>/<c>Edit</c>/<c>Update</c>/<c>Delete</c>/<c>LoadFromFile</c>/<c>SaveToFile</c> while the parent
/// recordset is in <c>Edit</c> or <c>AddNew</c>.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "A COM object: its edit frame and cursor end at Close or at the final Release (OnFinalRelease).")]
internal sealed unsafe class ComplexChildRecordsetObject : DaoObject
{
    private static readonly InterfaceDecl Decl = DaoTypes.Recordset2;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Type", (self, args) => Live(self, r => Int16(2)))
        .Get("Name", (self, args) => Live(self, r => Text(r._info.ColumnName)))
        .Get("Updatable", (self, args) => Live(self, r => r.UpdatableResult()))
        .Get("Transactions", (self, args) => Live(self, r => r.TransactionsResult()))
        .Get("Bookmarkable", (self, args) => Live(self, _ => Bool(true)))
        .Get("RecordCount", (self, args) => Live(self, r => Int32(r._seenCount)))
        .Get("AbsolutePosition", (self, args) => Live(self, r => r.AbsolutePosition()))
        .Get("PercentPosition", (self, args) => Live(self, r => r.PercentPosition()))
        .Get("BOF", (self, args) => Live(self, r => Bool(r.Bof)))
        .Get("EOF", (self, args) => Live(self, r => Bool(r.Eof)))
        .Get("NoMatch", (self, args) => Live(self, r => Bool(false)))
        .Get("EditMode", (self, args) => Live(self, r => Int16(r._frame is { Mode: not EditMode.None } f ? (short)f.Mode : (short)0)))
        .Get("Bookmark", (self, args) => Live(self, r => r.GetBookmark()))
        .Put("Bookmark", (self, args) => { nint valueArg = args.Length > 0 ? args[^1] : 0; return Live(self, r => r.SetBookmark(valueArg)); })
        .Get("Fields", (self, args) => ((ComplexChildRecordsetObject)self).FieldsResult())
        .Get("ParentRecordset", (self, args) => ((ComplexChildRecordsetObject)self).ParentRecordsetResult())
        .Method("Clone", (self, args) => Live(self, r => r.Clone()))
        .Method("MoveFirst", (self, args) => Live(self, r => r.MoveFirst()))
        .Method("MoveLast", (self, args) => Live(self, r => r.MoveLast()))
        .Method("MoveNext", (self, args) => Live(self, r => r.MoveNext()))
        .Method("MovePrevious", (self, args) => Live(self, r => r.MovePrevious()))
        .Method("Move", (self, args) => { nint rowsArg = args.Length > 0 ? args[0] : 0; return Live(self, r => r.Move(rowsArg)); })
        .Method("AddNew", (self, args) => Live(self, r => r.AddNew()))
        .Method("Edit", (self, args) => Live(self, r => r.Edit()))
        .Method("Update", (self, args) => Live(self, r => r.Update()))
        .Method("CancelUpdate", (self, args) => Live(self, r => r.CancelUpdate()))
        .Method("Delete", (self, args) => Live(self, r => r.Delete()))
        .Method("Close", (self, args) => ((ComplexChildRecordsetObject)self).Close());

    private readonly DatabaseObject _database;
    private readonly ComDatabaseSession _targetSession;
    private readonly string _parentTableName;
    private readonly CatalogEntry _flatEntry;
    private readonly TableDefinition _flatTable;
    private readonly ComplexColumnInfo _info;
    private readonly ColumnDescriptor _fkCol;
    private readonly ColumnDescriptor[] _visibleColumns;
    private readonly CollectionNames _visibleNames;
    private readonly WeakReference<DaoObject>? _parentWeak;
    private readonly Func<bool> _isParentClosed;
    private readonly Func<bool> _isParentUpdatable;
    private readonly Func<bool> _isParentEditing;
    private readonly Action<Action?>? _onChildMutationInParentEdit;
    private readonly int _childBookmarkEpoch;
    private readonly uint _bookmarkBase;
    private sealed class RowSlot(RowId? rowId)
    {
        public RowId? RowId = rowId;
    }

    private readonly int? _parentFkId;
    private readonly List<RowSlot> _rows = [];
    private int _pos = -1;
    private int _seenCount;
    private bool _suppressAttachmentAddNewUpdate;
    private bool _directlyClosed;
    private bool _closedFromDatabase;
    private ComplexChildFieldsObject? _fields;
    private EditFrame? _frame;
    private TableCursor? _cursor;
    private int _cursorOwnedPageCount;

    private ComplexChildRecordsetObject(
        DatabaseObject database,
        ComDatabaseSession targetSession,
        string parentTableName,
        CatalogEntry flatEntry,
        TableDefinition flatTable,
        ComplexColumnInfo info,
        ColumnDescriptor fkCol,
        ColumnDescriptor[] visibleColumns,
        WeakReference<DaoObject>? parentWeak,
        Func<bool> isParentClosed,
        Func<bool> isParentUpdatable,
        Func<bool> isParentEditing,
        Action<Action?>? onChildMutationInParentEdit,
        int childBookmarkEpoch,
        int? parentFkId,
        List<RowSlot>? clonedRows = null)
        : base(Decl, Vtable, database.Engine, "DAO.Recordset")
    {
        _database = database;
        _targetSession = targetSession;
        _parentTableName = parentTableName;
        _flatEntry = flatEntry;
        _flatTable = flatTable;
        _info = info;
        _fkCol = fkCol;
        _visibleColumns = visibleColumns;
        _visibleNames = new CollectionNames([.. visibleColumns.Select(c => c.Name)]);
        _parentWeak = parentWeak;
        _isParentClosed = isParentClosed;
        _isParentUpdatable = isParentUpdatable;
        _isParentEditing = isParentEditing;
        _onChildMutationInParentEdit = onChildMutationInParentEdit;
        _childBookmarkEpoch = childBookmarkEpoch;
        _bookmarkBase = KeysetBookmark.SnapshotBaseForSlot(childBookmarkEpoch);
        _parentFkId = parentFkId;
        _database.AddRef();
        _database.RegisterComplexChild(this);
        if (clonedRows is not null)
        {
            _rows.AddRange(clonedRows);
            _pos = FirstLiveIndex();
            _seenCount = _pos >= 0 ? 1 : 0;
        }
        else
        {
            RefreshRows(preserveRow: null);
        }
    }

    public static CallResult Open(
        DatabaseObject database,
        ComDatabaseSession targetSession,
        int parentTableId,
        ColumnDescriptor parentComplexCol,
        int? parentFkId,
        Func<bool> isParentClosed,
        Func<bool> isParentUpdatable,
        Func<bool> isParentEditing,
        int childBookmarkEpoch,
        out Failure? failure,
        DaoObject? parentRecordset = null,
        Action<Action?>? onChildMutationInParentEdit = null)
    {
        failure = null;
        PrivateOverlay? overlay = database.Workspace.Transactions.OverlayOf(targetSession.Cache);
        ulong extent = PageAllocator.ExtentOf(targetSession.Cache, targetSession.PageCount, overlay);
        CatalogSnapshot catalog = ReferenceEquals(targetSession, database.Session)
            ? database.Catalog
            : (overlay is not null && database.Workspace.Transactions.HasSchemaChanges(targetSession.Cache)
                ? CatalogBootstrap.Open(targetSession.Cache, targetSession.Format, extent, out _, readProperties: true, overlay: overlay) ?? targetSession.Catalog
                : targetSession.Catalog);
        IReadOnlyList<ComplexColumnInfo>? infos = ComplexColumnsCatalog.ReadForTable(
            targetSession.Cache,
            targetSession.Format,
            catalog,
            extent,
            parentTableId,
            out string? readFail,
            overlay);
        if (infos is null)
        {
            failure = Failure.NotImplemented($"Complex field '{parentComplexCol.Name}' catalog read failed: {readFail}");
            return CallResult.Fail(failure);
        }
        ComplexColumnInfo? info = infos.FirstOrDefault(i => string.Equals(i.ColumnName, parentComplexCol.Name, StringComparison.OrdinalIgnoreCase));
        if (info is null || info.DaoComplexType is not (>= 101 and <= 109))
        {
            failure = Failure.NotModelled(
                "NotModelled.FieldType",
                $"Complex field '{parentComplexCol.Name}' (type {info?.DaoComplexType}) is not recorded");
            return CallResult.Fail(failure);
        }
        CatalogEntry? parentEntry = catalog.Entries.FirstOrDefault(e => e.Id == parentTableId);
        if (parentEntry is null)
        {
            failure = Failure.NotImplemented($"Parent table ({parentTableId}) not found in catalog");
            return CallResult.Fail(failure);
        }
        CatalogEntry? flatEntry = catalog.Entries.FirstOrDefault(e => e.Id == info.FlatTableId);
        if (flatEntry is null)
        {
            failure = Failure.NotImplemented($"Flat table {info.FlatTableName} ({info.FlatTableId}) not found in catalog");
            return CallResult.Fail(failure);
        }
        TableDefinition? flatTable = ComplexColumnsCatalog.OpenFlatTable(
            targetSession.Cache,
            targetSession.Format,
            info.FlatTableId,
            out string? flatFail,
            overlay);
        if (flatTable is null)
        {
            failure = Failure.NotImplemented($"Flat table '{info.FlatTableName}' open failed: {flatFail}");
            return CallResult.Fail(failure);
        }
        ColumnDescriptor? fkCol = flatTable.Columns.FirstOrDefault(c => (c.ExtendedFlags & 0x08) != 0);
        if (fkCol is null)
        {
            failure = Failure.NotImplemented($"Flat table '{info.FlatTableName}' has no FK column");
            return CallResult.Fail(failure);
        }
        ColumnDescriptor[] visible = [.. flatTable.Columns.Where(ComplexColumnsCatalog.IsValueColumn)];
        var rs = new ComplexChildRecordsetObject(
            database,
            targetSession,
            parentEntry.Name,
            flatEntry,
            flatTable,
            info,
            fkCol,
            visible,
            parentRecordset is not null ? new WeakReference<DaoObject>(parentRecordset) : null,
            isParentClosed,
            isParentUpdatable,
            isParentEditing,
            onChildMutationInParentEdit,
            childBookmarkEpoch,
            parentFkId);
        CallResult result = Object(rs);
        rs.Release();
        return result;
    }

    protected override OperationTable Table => Operations;

    protected override bool IsCollectionPropertyGet(MemberDecl member) => member.Name == "Fields";

    public override bool Invalid => Closed;

    public bool Closed => _directlyClosed || _closedFromDatabase || _isParentClosed();
    internal string FlatTableName => _flatEntry.Name;
    internal ComDatabaseSession TargetSession => _targetSession;
    internal bool IsParentUpdatable => _isParentUpdatable();
    internal string ParentTableName => _parentTableName;
    internal string ComplexColumnName => _info.ColumnName;
    public bool Bof => _rows.Count == 0 || _pos < 0;
    public bool Eof => _rows.Count == 0 || _pos >= _rows.Count;
    internal bool IsOnDeletedSlot => _pos >= 0 && _pos < _rows.Count && _rows[_pos].RowId is null;
    public int VisibleCount => _visibleColumns.Length;
    public CollectionNames VisibleNames => _visibleNames;
    public ColumnDescriptor VisibleColumn(int ordinal) => _visibleColumns[ordinal];
    public ComplexColumnInfo Info => _info;
    public EditFrame? Frame => _frame;

    private int LiveCount()
    {
        int count = 0;
        for (int i = 0; i < _rows.Count; i++)
        {
            if (_rows[i].RowId is not null)
            {
                count++;
            }
        }
        return count;
    }

    private int LiveCountUpTo(int index)
    {
        int count = 0;
        int limit = Math.Min(index, _rows.Count - 1);
        for (int i = 0; i <= limit; i++)
        {
            if (_rows[i].RowId is not null)
            {
                count++;
            }
        }
        return count;
    }

    private int FirstLiveIndex()
    {
        for (int i = 0; i < _rows.Count; i++)
        {
            if (_rows[i].RowId is not null)
            {
                return i;
            }
        }
        return -1;
    }

    private int LastLiveIndex()
    {
        for (int i = _rows.Count - 1; i >= 0; i--)
        {
            if (_rows[i].RowId is not null)
            {
                return i;
            }
        }
        return -1;
    }

    private bool ContainsRow(RowId rowId)
    {
        for (int i = 0; i < _rows.Count; i++)
        {
            if (_rows[i].RowId == rowId)
            {
                return true;
            }
        }
        return false;
    }

    private int IndexOfRow(RowId rowId)
    {
        for (int i = 0; i < _rows.Count; i++)
        {
            if (_rows[i].RowId == rowId)
            {
                return i;
            }
        }
        return -1;
    }

    private CallResult ParentRecordsetResult()
    {
        if (Closed)
        {
            // evidence/r-cplx-rebuild/hold-parent-requery-delete-close call 92 &
            // hold-surfaces-parent-movement calls 53, 90, 127, 164:
            // ParentRecordset on an invalidated/closed child fails 3219 (0x800A0C93, "Invalid operation.") without IErrorInfo.
            return Fail(3219, DaoErrors.InvalidOperation);
        }
        if (_parentWeak is not null && _parentWeak.TryGetTarget(out DaoObject? parent))
        {
            // evidence/r-cplx-rebuild/read-cx-mv-text calls 58-60: live ParentRecordset returns the parent Recordset2.
            return Object(parent);
        }
        return Fail(3219, DaoErrors.InvalidOperation);
    }

    private CallResult AbsolutePosition()
    {
        // II-12 / W-08 / R-COMPLEX-1: evidence/r-cplx-rebuild/read-cx-mv-text (833023e918.a1 calls 53-55):
        // 0-based row index on a live complex child row without deleted slots (MoveLast on 2-row child -> 1).
        if (Bof || Eof || IsOnDeletedSlot)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.ComplexChildAbsolutePositionNoCurrent",
                "Complex child Recordset2.AbsolutePosition at BOF/EOF/empty or on a deleted slot is not recorded"));
        }
        if (LiveCount() != _rows.Count)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.ComplexChildAbsolutePositionDeleted",
                "Complex child Recordset2.AbsolutePosition after child row deletion is not recorded"));
        }
        return Int32(_pos);
    }

    private CallResult PercentPosition()
    {
        // II-12 / W-08 / R-COMPLEX-1: evidence/r-cplx-rebuild/read-cx-mv-text (833023e918.a1 calls 53-57):
        // VT_R4 percentage on a populated live complex child row without deleted slots (MoveLast + MoveFirst -> 0.0f).
        if (Bof || Eof || IsOnDeletedSlot || _seenCount <= 0)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.ComplexChildPercentPositionNoCurrent",
                "Complex child Recordset2.PercentPosition at BOF/EOF/empty or on a deleted slot is not recorded"));
        }
        int live = LiveCount();
        if (live != _rows.Count || _seenCount != live)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.ComplexChildPercentPositionState",
                "Complex child Recordset2.PercentPosition on an unpopulated or partially-deleted child is not recorded"));
        }
        float pct = (float)(100.0 * _pos / _seenCount);
        return CallResult.OfScalar(VarType.R4, BitConverter.SingleToUInt32Bits(pct));
    }

    private CallResult Clone()
    {
        // evidence/r-cplx-rebuild/hold-surfaces-parent-movement calls 16-39:
        // Clone returns an independent child cursor over the same parent row that invalidates with the parent.
        var clone = new ComplexChildRecordsetObject(
            _database,
            _targetSession,
            _parentTableName,
            _flatEntry,
            _flatTable,
            _info,
            _fkCol,
            _visibleColumns,
            _parentWeak,
            _isParentClosed,
            _isParentUpdatable,
            _isParentEditing,
            _onChildMutationInParentEdit,
            _childBookmarkEpoch,
            _parentFkId,
            clonedRows: [.. _rows.Select(static s => new RowSlot(s.RowId))]);
        CallResult res = Object(clone);
        clone.Release();
        return res;
    }

    private CallResult FieldsResult()
    {
        if (_directlyClosed)
        {
            // BugCrb131: after direct child.Close(), child.Fields fails 3420;
            // after parent Update/CancelUpdate/Close or Database.Close without direct child.Close()
            // (hold-release-orders call 58, hold-parent-requery-delete-close calls 89/99, edit-parent-update-vs-cancel seq 36-37),
            // child.Fields returns S_OK and subsequent Fields.Count/Item fails 3420 from DAO.Recordset.
            return Fail(3420, DaoErrors.ObjectInvalid);
        }
        if (_fields is { } existing)
        {
            return Object(existing);
        }
        var created = new ComplexChildFieldsObject(this);
        _fields = created;
        CallResult res = Object(created);
        created.Release();
        return res;
    }

    internal void NotifyFieldsReleased(ComplexChildFieldsObject fields)
    {
        if (ReferenceEquals(_fields, fields))
        {
            _fields = null;
        }
    }

    private CallResult UpdatableResult() => !_isParentUpdatable()
        // evidence/r-cplx-rebuild/read-cx-mv-text (833023e918.a1 call 44): Updatable is False when parent is read-only/snapshot.
        ? Bool(false)
        : CallResult.Fail(Failure.NotModelled(
            "NotModelled.ComplexChildUpdatable",
            "Complex child Recordset2.Updatable on an updatable parent recordset is not recorded"));

    private CallResult TransactionsResult() => !_isParentUpdatable()
        // evidence/r-cplx-rebuild/read-cx-mv-text (833023e918.a1 call 45): Transactions is False when parent is read-only/snapshot.
        ? Bool(false)
        : CallResult.Fail(Failure.NotModelled(
            "NotModelled.ComplexChildTransactions",
            "Complex child Recordset2.Transactions on an updatable parent recordset is not recorded"));

    private static CallResult Live(ComObject self, Func<ComplexChildRecordsetObject, CallResult> op)
    {
        var r = (ComplexChildRecordsetObject)self;
        return r.Closed ? r.Fail(3420, DaoErrors.ObjectInvalid) : op(r);
    }

    private PageSource LiveSource() =>
        new(_targetSession.Cache, _database.Workspace.Transactions);

    private ulong LiveExtent() =>
        PageAllocator.ExtentOf(_targetSession.Cache, _targetSession.PageCount, _database.Workspace.Transactions.OverlayOf(_targetSession.Cache));

    private void RefreshRows(RowId? preserveRow, bool markAllSeen = false)
    {
        _rows.Clear();
        _pos = -1;
        if (_parentFkId is not int fkId)
        {
            _seenCount = 0;
            return;
        }
        using TableCursor? scan = TableCursor.Open(LiveSource(), _targetSession.Format, _flatTable, LiveExtent(), 0, out _);
        if (scan is null)
        {
            _seenCount = 0;
            return;
        }
        if (_flatTable.FindIndex("IdxFKPrimaryScalar") is not null)
        {
            _ = scan.SetIndex("IdxFKPrimaryScalar");
        }
        if (!scan.Eof)
        {
            do
            {
                FieldResult read = scan.Read(_fkCol);
                if (read.Succeeded && read.Value.Kind == NativeKind.Long && (int)read.Value.Integer == fkId)
                {
                    if (scan.CurrentRow is { } rowId)
                    {
                        _rows.Add(new RowSlot(rowId));
                    }
                }
            } while (scan.MoveNext() == MoveOutcome.Moved);
        }
        if (_rows.Count > 0)
        {
            if (preserveRow is { } target)
            {
                int found = IndexOfRow(target);
                _pos = found >= 0 ? found : 0;
            }
            else
            {
                _pos = 0;
            }
            _seenCount = markAllSeen ? _rows.Count : Math.Max(1, _pos + 1);
        }
        else
        {
            _seenCount = 0;
        }
    }

    private void DiscardEdit()
    {
        _suppressAttachmentAddNewUpdate = false;
        _frame?.Discard();
    }

    private bool EnsureEditFrame(out CallResult failure)
    {
        failure = default;
        ulong extent = LiveExtent();
        int ownedPages = UsageMaps.Pages(LiveSource(), _targetSession.Format, _flatTable.OwnedMap, extent, out _)?.Count ?? 0;
        if (_frame is not null && _cursor is not null)
        {
            if (_frame.Mode == EditMode.None
                && (_cursor.PositionTag == PositionTag.Empty || ownedPages > _cursorOwnedPageCount))
            {
                _frame.Dispose();
                _frame = null;
                _cursor.Dispose();
                _cursor = null;
            }
            else
            {
                return true;
            }
        }
        TableEditContext? ctx = ReferenceEquals(_targetSession, _database.Session)
            ? _database.EditContext(_flatEntry, out string? ctxFail)
            : _targetSession.EditContext(_flatEntry, out ctxFail);
        if (ctx is null)
        {
            failure = CallResult.Fail(Failure.NotImplemented($"Complex child edit context failed: {ctxFail}"));
            return false;
        }
        TableCursor? cursor = TableCursor.Open(LiveSource(), _targetSession.Format, _flatTable, extent, 0, out TraversalFailure? curFail);
        if (cursor is null)
        {
            failure = CallResult.Fail(Failure.NotImplemented($"Complex child cursor open failed: {curFail?.Predicate}"));
            return false;
        }
        _cursor = cursor;
        _cursorOwnedPageCount = ownedPages;
        _frame = new EditFrame(ctx, cursor, _database.Workspace.Transactions, updatable: true)
        {
            ConflictSource = MutationErrorSource.Recordset,
            DeferInsertTableDefCounts = false,
        };
        return true;
    }

    private CallResult MoveFirst()
    {
        DiscardEdit();
        _pos = FirstLiveIndex();
        if (_pos >= 0)
        {
            _seenCount = Math.Max(_seenCount, LiveCountUpTo(_pos));
        }
        return CallResult.Nothing;
    }

    private CallResult MoveLast()
    {
        DiscardEdit();
        _pos = LastLiveIndex();
        _seenCount = LiveCount();
        return CallResult.Nothing;
    }

    private CallResult MoveNext()
    {
        DiscardEdit();
        if (Eof)
        {
            return Fail(3021, DaoErrors.NoCurrentRecord);
        }
        int next = _pos + 1;
        while (next < _rows.Count && _rows[next].RowId is null)
        {
            next++;
        }
        _pos = next;
        if (_pos >= _rows.Count)
        {
            _seenCount = LiveCount();
        }
        else if (_pos >= 0)
        {
            _seenCount = Math.Max(_seenCount, LiveCountUpTo(_pos));
        }
        return CallResult.Nothing;
    }

    private CallResult MovePrevious()
    {
        DiscardEdit();
        if (Bof)
        {
            return Fail(3021, DaoErrors.NoCurrentRecord);
        }
        int prev = _pos - 1;
        while (prev >= 0 && _rows[prev].RowId is null)
        {
            prev--;
        }
        _pos = prev;
        if (_pos >= 0 && _pos < _rows.Count)
        {
            _seenCount = Math.Max(_seenCount, LiveCountUpTo(_pos));
        }
        return CallResult.Nothing;
    }

    protected override Failure? ArgumentConversionFailure(MemberDecl member, ArgumentConversion conversion) => conversion.Reason switch
    {
        ArgumentConversionReason.Missing => InvalidArgumentCount(),
        ArgumentConversionReason.TypeMismatch => Failure.Dao(3421, Source, DaoErrors.ConversionError) with { PublishesErrorInfo = true },
        _ => Failure.NotModelled(
            "NotModelled.RecordsetArgumentConversion",
            $"Recordset.{member.Name} parameter {conversion.Parameter} ({conversion.SourceType}) failed coercion with 0x{conversion.HResult:X8} (not recorded)"),
    };

    private CallResult Move(nint rowsArg)
    {
        if (rowsArg == 0)
        {
            return CallResult.Fail(new Failure(FailureKind.Dao, HResults.DISP_E_TYPEMISMATCH, Source, "Type mismatch."));
        }
        using OwnedVariant? coercedRows = OwnedVariant.ChangeType(Args.Cell(rowsArg), VarType.I4, SessionLocale.Lcid, out int coerceHr);
        if (coercedRows is null)
        {
            return coerceHr == HResults.DISP_E_OVERFLOW
                ? CallResult.Fail(new Failure(FailureKind.Dao, HResults.DISP_E_OVERFLOW, Source, "Overflow."))
                : CallResult.Fail(new Failure(FailureKind.Dao, HResults.DISP_E_TYPEMISMATCH, Source, "Type mismatch."));
        }
        int delta = (int)coercedRows.Pointer->Int64;
        DiscardEdit();
        if (_rows.Count == 0
            || (delta == 0 && (Bof || Eof || IsOnDeletedSlot))
            || (delta > 0 && Eof)
            || (delta < 0 && Bof))
        {
            return Fail(3021, DaoErrors.NoCurrentRecord);
        }
        if (delta > 0)
        {
            int cur = _pos;
            for (int step = 0; step < delta; step++)
            {
                cur++;
                while (cur < _rows.Count && _rows[cur].RowId is null)
                {
                    cur++;
                }
                if (cur >= _rows.Count)
                {
                    _pos = _rows.Count;
                    _seenCount = LiveCount();
                    return CallResult.Nothing;
                }
            }
            _pos = cur;
            _seenCount = Math.Max(_seenCount, LiveCountUpTo(_pos));
        }
        else if (delta < 0)
        {
            int cur = _pos;
            for (int step = 0; step < -delta; step++)
            {
                cur--;
                while (cur >= 0 && _rows[cur].RowId is null)
                {
                    cur--;
                }
                if (cur < 0)
                {
                    _pos = -1;
                    return CallResult.Nothing;
                }
            }
            _pos = cur;
            _seenCount = Math.Max(_seenCount, LiveCountUpTo(_pos));
        }
        return CallResult.Nothing;
    }

    private CallResult GetBookmark()
    {
        if (Bof || Eof)
        {
            return Fail(3021, DaoErrors.NoCurrentRecord);
        }
        return Bytes(KeysetBookmark.Encode(_bookmarkBase, _pos));
    }

    private static CallResult Bytes(byte[] bytes)
    {
        nint array = SafeArrays.Create(VarType.UI1, (0, bytes.Length));
        bytes.CopyTo(new Span<byte>(SafeArrays.ElementPointer(array, 0), bytes.Length));
        return CallResult.Of(OwnedVariant.TakeArray(array, VarType.UI1));
    }

    private CallResult SetBookmark(nint value)
    {
        if (value == 0)
        {
            return CallResult.Fail(Failure.NotImplemented("Complex child Bookmark put of a null variant pointer"));
        }
        NativeVariant deref = ByRefValues.Dereference(Args.Cell(value));
        NativeVariant* v = &deref;
        if (v->Vt != (ushort)(VarType.Array | VarType.UI1) || v->Pointer == 0 || SafeArrays.ElementType(v->Pointer) != VarType.UI1)
        {
            return CallResult.Fail(Failure.NotImplemented("Complex child Bookmark put of a value that is not a Byte array"));
        }
        (int Lower, int Count)[] shape = SafeArrays.Shape(v->Pointer);
        if (shape.Length != 1)
        {
            return CallResult.Fail(Failure.NotImplemented("Complex child Bookmark put of a multi-dimensional array"));
        }
        byte[] bytes = shape[0].Count <= 0 ? [] : new Span<byte>(SafeArrays.ElementPointer(v->Pointer, shape[0].Lower), shape[0].Count).ToArray();
        if (KeysetBookmark.Decode(bytes, _bookmarkBase) is not int target)
        {
            // r-q65-ready-gate/complex-fields-bookmark-and-appendonly-edges-accdb calls 104, 107:
            // stale/invalid bookmark on child Recordset2 fails 3159 and leaves no current record (Value -> 3021).
            _frame?.Discard();
            _pos = -1;
            return Fail(3159, "Not a valid bookmark.");
        }
        if (target < 0 || target >= _rows.Count)
        {
            return Fail(3001, DaoErrors.InvalidArgument);
        }
        _suppressAttachmentAddNewUpdate = false;
        _frame?.Discard();
        _pos = target;
        _seenCount = Math.Max(_seenCount, LiveCountUpTo(_pos));
        return CallResult.Nothing;
    }

    private static CallResult ParentNotInEditModeFailure(string source = "DAO.Recordset") =>
        CallResult.Fail(Failure.Dao(
            3852,
            source,
            "Cannot update a multivalued field if its parent recordset is not in edit mode. To place the parent recordset in edit mode use the AddNew or Edit method.")
            with
        { HelpFile = null, HelpContext = -1 });

    private CallResult AddNew()
    {
        if (!_isParentUpdatable())
        {
            return Fail(MutationError.ReadOnly, "Cannot update. Database or object is read-only.");
        }
        if (!_isParentEditing())
        {
            return ParentNotInEditModeFailure();
        }
        if (_parentFkId is not int fkId)
        {
            return Fail(3021, DaoErrors.NoCurrentRecord);
        }
        if (!EnsureEditFrame(out CallResult initFail))
        {
            return initFail;
        }
        EditOutcome outcome = _frame!.AddNew();
        if (!outcome.Succeeded)
        {
            return MapEditFailure(outcome);
        }
        EditOutcome fkAssign = _frame.AssignNative(_fkCol, new NativeValue(NativeKind.Long) { Integer = fkId, Bits = unchecked((uint)fkId) });
        if (!fkAssign.Succeeded)
        {
            _frame.Discard();
            return MapEditFailure(fkAssign);
        }
        _suppressAttachmentAddNewUpdate = false;
        return CallResult.Nothing;
    }

    private CallResult Edit()
    {
        if (!_isParentUpdatable())
        {
            return Fail(MutationError.ReadOnly, "Cannot update. Database or object is read-only.");
        }
        if (!_isParentEditing())
        {
            return ParentNotInEditModeFailure();
        }
        if (Bof || Eof || IsOnDeletedSlot)
        {
            return Fail(3021, DaoErrors.NoCurrentRecord);
        }
        if (!EnsureEditFrame(out CallResult initFail))
        {
            return initFail;
        }
        RowId current = _rows[_pos].RowId!.Value;
        if (_cursor!.SetBookmark(TableBookmark.Encode(current)) is { } bmFail)
        {
            return CallResult.Fail(Failure.NotImplemented($"Complex child bookmark failed: {bmFail}"));
        }
        EditOutcome outcome = _frame!.Edit();
        return outcome.Succeeded ? CallResult.Nothing : MapEditFailure(outcome);
    }

    private CallResult Update()
    {
        if (!_isParentUpdatable())
        {
            return Fail(MutationError.ReadOnly, "Cannot update. Database or object is read-only.");
        }
        if (_frame is null || _frame.Mode == EditMode.None)
        {
            return Fail(MutationError.NoEdit, "Update or CancelUpdate without AddNew or Edit.");
        }
        if (!_isParentEditing())
        {
            return ParentNotInEditModeFailure();
        }
        bool wasAdd = _frame.Mode == EditMode.AddNew;
        if (wasAdd && _info.DaoComplexType == 101 && _suppressAttachmentAddNewUpdate)
        {
            // evidence/r-q78-dao-inproc-ready-gate/att-nonempty-3058-pages (fce50923ad.a1 calls 14-16, 21),
            // evidence/r-cplx-rebuild/att-file-failures (call 34), and
            // evidence/r-fix-cat-txn/att-file-failures-reacquired (e2ec85ed63.a1 calls 46, 50, 54):
            // Update() on an Attachment AddNew buffer after a missing-file LoadFromFile (3024) exits edit mode
            // silently, inserts no row, and preserves Engine.Errors; unmodified AddNew without LoadFromFile
            // (fce50923ad.a1 calls 81-82) or after locked-file LoadFromFile (calls 46, 51) reaches EditFrame.Update()
            // and fails DAO 3058.
            _suppressAttachmentAddNewUpdate = false;
            _frame.Discard();
            return CallResult.Nothing;
        }
        if (_info.DaoComplexType != 101 && _visibleColumns.Length == 1)
        {
            // evidence/r-cplx-rebuild/edit-child-admission calls 46, 53, 60, 66:
            // Update() on a multi-valued scalar field whose Value is Null or unset fails DAO 3058 (0x800A0BF2).
            FieldResult valRead = _frame.Read(_visibleColumns[0]);
            if (!valRead.Succeeded || valRead.Value.Kind == NativeKind.Null)
            {
                return Fail(MutationError.NullInIndex, "Index or primary key cannot contain a Null value.");
            }
        }
        bool wasAtEof = Eof;
        bool recordUndo = _database.Workspace.Transactions.Depth == 0;
        RowSlot? editSlot = !wasAdd && _pos >= 0 && _pos < _rows.Count ? _rows[_pos] : null;
        NativeValue[]? priorValues = editSlot is { RowId: { } editRowId } && recordUndo
            ? SnapshotFlatRow(editRowId)
            : null;
        UpdateOutcome outcome = _frame.Update();
        if (!outcome.Succeeded)
        {
            return MapUpdateFailure(outcome);
        }
        _suppressAttachmentAddNewUpdate = false;
        if (wasAdd)
        {
            RowSlot? insertedSlot = null;
            if (outcome.Change?.Inserted is { } insertedRow)
            {
                int existingIdx = IndexOfRow(insertedRow);
                if (existingIdx >= 0)
                {
                    insertedSlot = _rows[existingIdx];
                }
                else
                {
                    insertedSlot = new RowSlot(insertedRow);
                    _rows.Add(insertedSlot);
                }
            }
            else
            {
                insertedSlot = AppendNewRowFromScan();
            }
            _onChildMutationInParentEdit?.Invoke(
                recordUndo && insertedSlot is not null
                    ? () => UndoDeleteInsertedFlatRow(_database, _targetSession, _flatEntry, _flatTable, insertedSlot)
                    : null);
            _seenCount = LiveCount();
            // evidence/r-cplx-rebuild/edit-parent-addnew-counter calls 22-27:
            // AddNew + Update from an empty/EOF child leaves cursor at EOF (BOF=0, EOF=-1, RecordCount=1).
            // evidence/r-cplx-rebuild/edit-parent-update-vs-cancel calls 15-20, 41-46:
            // AddNew + Update from a live row keeps the pre-AddNew row/Bookmark while exposing the updated RecordCount.
            if (wasAtEof)
            {
                _pos = _rows.Count;
            }
        }
        else
        {
            if (outcome.Change?.Inserted is { } movedRow && editSlot is not null)
            {
                // evidence/r-cplx-rebuild/edit-child-edit-delete calls 12-20:
                // Edit + Update keeps the edited row in its existing keyset slot without re-sorting.
                editSlot.RowId = movedRow;
            }
            _onChildMutationInParentEdit?.Invoke(
                priorValues is not null && editSlot is not null
                    ? () => UndoRestoreFlatRow(_database, _targetSession, _flatEntry, _flatTable, editSlot, priorValues)
                    : null);
        }
        return CallResult.Nothing;
    }

    private RowSlot? AppendNewRowFromScan()
    {
        if (_parentFkId is not int fkId)
        {
            return null;
        }
        using TableCursor? scan = TableCursor.Open(LiveSource(), _targetSession.Format, _flatTable, LiveExtent(), 0, out _);
        if (scan is null || scan.Eof)
        {
            return null;
        }
        RowSlot? added = null;
        do
        {
            FieldResult read = scan.Read(_fkCol);
            if (read.Succeeded && read.Value.Kind == NativeKind.Long && (int)read.Value.Integer == fkId
                && scan.CurrentRow is { } rowId && !ContainsRow(rowId))
            {
                added = new RowSlot(rowId);
                _rows.Add(added);
            }
        } while (scan.MoveNext() == MoveOutcome.Moved);
        return added;
    }

    private NativeValue[]? SnapshotFlatRow(RowId rowId)
    {
        using RowReader? reader = RowReader.Open(LiveSource(), _targetSession.Format, _flatTable, LiveExtent(), out _);
        if (reader is null)
        {
            return null;
        }
        reader.Position(rowId);
        IReadOnlyList<ColumnDescriptor> cols = _flatTable.Columns;
        var values = new NativeValue[cols.Count];
        for (int i = 0; i < cols.Count; i++)
        {
            FieldResult r = reader.Read(cols[i]);
            if (!r.Succeeded)
            {
                return null;
            }
            values[i] = r.Value;
        }
        return values;
    }

    private static void UndoDeleteInsertedFlatRow(
        DatabaseObject database,
        ComDatabaseSession targetSession,
        CatalogEntry flatEntry,
        TableDefinition flatTable,
        RowSlot slot)
    {
        if (database.Closed || targetSession.Closed || slot.RowId is not { } rowId)
        {
            return;
        }
        TableEditContext? ctx = ReferenceEquals(targetSession, database.Session)
            ? database.EditContext(flatEntry, out _)
            : targetSession.EditContext(flatEntry, out _);
        if (ctx is null)
        {
            return;
        }
        PrivateOverlay? overlay = database.Workspace.Transactions.OverlayOf(targetSession.Cache);
        ulong extent = PageAllocator.ExtentOf(targetSession.Cache, targetSession.PageCount, overlay);
        using TableCursor? cursor = TableCursor.Open(new PageSource(targetSession.Cache, overlay), targetSession.Format, flatTable, extent, 0, out _);
        if (cursor is null || cursor.SetBookmark(TableBookmark.Encode(rowId)) is not null)
        {
            return;
        }
        using var frame = new EditFrame(ctx, cursor, database.Workspace.Transactions, updatable: true)
        {
            ConflictSource = MutationErrorSource.Recordset,
            DeferInsertTableDefCounts = false,
        };
        if (frame.Delete().Succeeded)
        {
            slot.RowId = null;
        }
    }

    private static void UndoRestoreFlatRow(
        DatabaseObject database,
        ComDatabaseSession targetSession,
        CatalogEntry flatEntry,
        TableDefinition flatTable,
        RowSlot slot,
        NativeValue[] priorValues)
    {
        if (database.Closed || targetSession.Closed || slot.RowId is not { } rowId)
        {
            return;
        }
        TableEditContext? ctx = ReferenceEquals(targetSession, database.Session)
            ? database.EditContext(flatEntry, out _)
            : targetSession.EditContext(flatEntry, out _);
        if (ctx is null)
        {
            return;
        }
        PrivateOverlay? overlay = database.Workspace.Transactions.OverlayOf(targetSession.Cache);
        ulong extent = PageAllocator.ExtentOf(targetSession.Cache, targetSession.PageCount, overlay);
        using TableCursor? cursor = TableCursor.Open(new PageSource(targetSession.Cache, overlay), targetSession.Format, flatTable, extent, 0, out _);
        if (cursor is null || cursor.SetBookmark(TableBookmark.Encode(rowId)) is not null)
        {
            return;
        }
        using var frame = new EditFrame(ctx, cursor, database.Workspace.Transactions, updatable: true)
        {
            ConflictSource = MutationErrorSource.Recordset,
            DeferInsertTableDefCounts = false,
        };
        if (!frame.Edit().Succeeded)
        {
            return;
        }
        IReadOnlyList<ColumnDescriptor> cols = flatTable.Columns;
        for (int i = 0; i < cols.Count && i < priorValues.Length; i++)
        {
            if (!cols[i].IsAutoNumber)
            {
                _ = frame.AssignNative(cols[i], priorValues[i]);
            }
        }
        UpdateOutcome undoOutcome = frame.Update();
        if (undoOutcome.Succeeded && undoOutcome.Change?.Inserted is { } movedRow)
        {
            slot.RowId = movedRow;
        }
    }

    private static void UndoReinsertFlatRow(
        DatabaseObject database,
        ComDatabaseSession targetSession,
        CatalogEntry flatEntry,
        TableDefinition flatTable,
        RowSlot slot,
        NativeValue[] priorValues)
    {
        if (database.Closed || targetSession.Closed)
        {
            return;
        }
        TableEditContext? ctx = ReferenceEquals(targetSession, database.Session)
            ? database.EditContext(flatEntry, out _)
            : targetSession.EditContext(flatEntry, out _);
        if (ctx is null)
        {
            return;
        }
        PrivateOverlay? overlay = database.Workspace.Transactions.OverlayOf(targetSession.Cache);
        ulong extent = PageAllocator.ExtentOf(targetSession.Cache, targetSession.PageCount, overlay);
        using TableCursor? cursor = TableCursor.Open(new PageSource(targetSession.Cache, overlay), targetSession.Format, flatTable, extent, 0, out _);
        if (cursor is null)
        {
            return;
        }
        using var frame = new EditFrame(ctx, cursor, database.Workspace.Transactions, updatable: true)
        {
            ConflictSource = MutationErrorSource.Recordset,
            DeferInsertTableDefCounts = false,
        };
        if (!frame.AddNew().Succeeded)
        {
            return;
        }
        IReadOnlyList<ColumnDescriptor> cols = flatTable.Columns;
        for (int i = 0; i < cols.Count && i < priorValues.Length; i++)
        {
            if (!cols[i].IsAutoNumber)
            {
                _ = frame.AssignNative(cols[i], priorValues[i]);
            }
        }
        UpdateOutcome undoOutcome = frame.Update();
        if (undoOutcome.Succeeded && undoOutcome.Change?.Inserted is { } reinsertedRow)
        {
            slot.RowId = reinsertedRow;
        }
    }

    private CallResult CancelUpdate()
    {
        if (_frame is null || _frame.Mode == EditMode.None)
        {
            return Fail(MutationError.NoEdit, "Update or CancelUpdate without AddNew or Edit.");
        }
        _suppressAttachmentAddNewUpdate = false;
        _frame.Discard();
        return CallResult.Nothing;
    }

    private CallResult Delete()
    {
        if (!_isParentUpdatable())
        {
            return Fail(MutationError.ReadOnly, "Cannot update. Database or object is read-only.");
        }
        // evidence/r-cplx-rebuild/edit-child-edit-delete call 71: child Delete succeeds even without parent Edit.
        if (Bof || Eof || IsOnDeletedSlot)
        {
            return Fail(3021, DaoErrors.NoCurrentRecord);
        }
        DiscardEdit();
        if (!EnsureEditFrame(out CallResult initFail))
        {
            return initFail;
        }
        RowSlot slot = _rows[_pos];
        RowId current = slot.RowId!.Value;
        if (_cursor!.SetBookmark(TableBookmark.Encode(current)) is { } bmFail)
        {
            return CallResult.Fail(Failure.NotImplemented($"Complex child delete bookmark failed: {bmFail}"));
        }
        bool inParentEdit = _isParentEditing();
        NativeValue[]? priorValues = inParentEdit && _database.Workspace.Transactions.Depth == 0
            ? SnapshotFlatRow(current)
            : null;
        UpdateOutcome outcome = _frame!.Delete();
        if (!outcome.Succeeded)
        {
            return MapUpdateFailure(outcome);
        }
        // evidence/r-cplx-rebuild/edit-child-edit-delete calls 20-29 & 71-80:
        // Delete marks the current keyset slot deleted (RecordCount decremented, BOF=0, EOF=0, Bookmark preserved, Value -> 3021).
        slot.RowId = null;
        _seenCount = Math.Max(0, _seenCount - 1);
        if (inParentEdit)
        {
            _onChildMutationInParentEdit?.Invoke(
                priorValues is not null
                    ? () => UndoReinsertFlatRow(_database, _targetSession, _flatEntry, _flatTable, slot, priorValues)
                    : null);
        }
        return CallResult.Nothing;
    }

    public CallResult ReadField(ColumnDescriptor col)
    {
        if (_frame is { Mode: not EditMode.None } f)
        {
            FieldResult buffered = f.Read(col);
            return FormatComplexFieldValue(buffered, col);
        }
        if (Bof || Eof || IsOnDeletedSlot)
        {
            return CallResult.Fail(Failure.Dao(3021, "DAO.Field", DaoErrors.NoCurrentRecord) with { PublishesErrorInfo = true });
        }
        RowId rowId = _rows[_pos].RowId!.Value;
        using RowReader? reader = RowReader.Open(LiveSource(), _targetSession.Format, _flatTable, LiveExtent(), out TraversalFailure? openFail);
        if (reader is null)
        {
            return CallResult.Fail(Failure.NotImplemented($"Complex child row open failed: {openFail?.Predicate}"));
        }
        reader.Position(rowId);
        if (col.TypeCode is NativeTypes.Text or NativeTypes.Memo && !(_info.DaoComplexType == 101 && string.Equals(col.Name, "FileData", StringComparison.OrdinalIgnoreCase)))
        {
            TextFieldRead text = reader.ReadText(col);
            if (text.HasText)
            {
                return CallResult.OfOwnedBstr(Bstrs.FromUnits(text.Shape.Units, text, static (dest, t) => t.DecodeInto(dest)));
            }
            return FieldObject.Published(text.Result, col);
        }
        return FormatComplexFieldValue(reader.Read(col), col);
    }

    private CallResult FormatComplexFieldValue(FieldResult read, ColumnDescriptor col)
    {
        if (read.Succeeded
            && _info.DaoComplexType == 101
            && string.Equals(col.Name, "FileData", StringComparison.OrdinalIgnoreCase))
        {
            if (read.Value.Kind == NativeKind.Null || read.Value.Bytes is not { Length: > 0 } stored)
            {
                return CallResult.OfScalar(VarType.Null, 0);
            }
            if (!AttachmentBlobCodec.TryDecodeForDaoValue(stored, out byte[]? decoded, out string? decodeFailure))
            {
                return CallResult.Fail(AttachmentFailure(decodeFailure, "Attachment payload could not be decoded"));
            }
            return CallResult.Of(FieldObject.ByteArray(decoded!));
        }
        return FieldObject.Published(read, col);
    }

    public CallResult AssignField(ColumnDescriptor col, nint valueArg)
    {
        if (!_isParentUpdatable())
        {
            return CallResult.Fail(Failure.Dao(MutationError.ReadOnly, "DAO.Field", "Cannot update. Database or object is read-only.") with { PublishesErrorInfo = true });
        }
        if (_frame is null || _frame.Mode == EditMode.None)
        {
            return CallResult.Fail(Failure.Dao(MutationError.NoEdit, "DAO.Field", "Update or CancelUpdate without AddNew or Edit.") with { PublishesErrorInfo = true });
        }
        if (!_isParentEditing())
        {
            return ParentNotInEditModeFailure("DAO.Field");
        }
        if (_info.DaoComplexType == 101 && string.Equals(col.Name, "FileData", StringComparison.OrdinalIgnoreCase))
        {
            // r-cplx-rebuild/att-replace-remove call 29 & r-fix-cat-txn/att-replace-remove-reacquired call 28:
            // direct Value put on Attachment.FileData fails DAO 3001 ("Invalid argument.") from DAO.Field with IErrorInfo.
            return CallResult.Fail(Failure.Dao(3001, "DAO.Field", DaoErrors.InvalidArgument) with { PublishesErrorInfo = true });
        }
        NativeVariant incoming = ByRefValues.Dereference(Args.Cell(valueArg));
        if (col.TypeCode is NativeTypes.Text or NativeTypes.Memo && incoming.Type == (VarType.Array | VarType.UI1))
        {
            // evidence/r-cplx-rebuild/edit-child-admission call 59:
            // assigning a byte array into a multi-valued Text field fails DAO 3421 from DAO.Field with IErrorInfo.
            return CallResult.Fail(Failure.Dao(3421, "DAO.Field", DaoErrors.ConversionError) with { PublishesErrorInfo = true });
        }
        EditOutcome outcome = _frame.Assign(col, incoming, ExtendedDateTimeWriteMode.DaoTable, allowDaoConversions: true);
        if (!outcome.Succeeded)
        {
            return MapEditFailure(outcome, "DAO.Field", publishesErrorInfo: true);
        }
        if (_frame.Mode == EditMode.AddNew)
        {
            _suppressAttachmentAddNewUpdate = false;
        }
        if (_info.DaoComplexType == 101 && string.Equals(col.Name, "FileName", StringComparison.OrdinalIgnoreCase))
        {
            // r-cplx-rebuild/att-replace-remove calls 23, 30, 46[0] & 46[1]:
            // assigning FileName updates FileType from the filename extension (without leading dot, or "" when extensionless).
            ColumnDescriptor? typeCol = _visibleColumns.FirstOrDefault(c => string.Equals(c.Name, "FileType", StringComparison.OrdinalIgnoreCase));
            if (typeCol is not null)
            {
                FieldResult assignedName = _frame.Read(col);
                NativeValue derivedType = assignedName.Succeeded && assignedName.Value.Kind == NativeKind.Text && assignedName.Value.Text is { } nameText
                    ? new NativeValue(NativeKind.Text) { Text = Path.GetExtension(nameText).TrimStart('.') }
                    : NativeValue.Null;
                _ = _frame.AssignNative(typeCol, derivedType);
            }
        }
        return CallResult.Nothing;
    }

    public CallResult LoadFromFile(ColumnDescriptor col, string filePath)
    {
        if (_info.DaoComplexType != 101 || !string.Equals(col.Name, "FileData", StringComparison.OrdinalIgnoreCase))
        {
            return CallResult.Fail(Failure.Dao(3219, "DAO.Field", DaoErrors.InvalidOperation));
        }
        if (!_isParentUpdatable())
        {
            return CallResult.Fail(Failure.Dao(MutationError.ReadOnly, "DAO.Field", "Cannot update. Database or object is read-only."));
        }
        if (_frame is null || _frame.Mode == EditMode.None)
        {
            return CallResult.Fail(Failure.Dao(MutationError.NoEdit, "DAO.Field", "Update or CancelUpdate without AddNew or Edit."));
        }
        if (!_isParentEditing())
        {
            return ParentNotInEditModeFailure("DAO.Field");
        }
        string displayPath;
        try
        {
            displayPath = Path.GetFullPath(filePath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            displayPath = filePath;
        }
        if (!File.Exists(filePath))
        {
            // evidence/r-q78-dao-inproc-ready-gate/att-nonempty-3058-pages (fce50923ad.a1 calls 15-16),
            // evidence/r-cplx-rebuild/att-file-failures (call 30), and
            // evidence/r-fix-cat-txn/att-file-failures-reacquired (e2ec85ed63.a1 call 46):
            // missing source file fails DAO 3024 from DAO.Field without IErrorInfo and marks the Attachment AddNew
            // buffer so a subsequent Update() exits edit mode silently as a no-op.
            if (_frame.Mode == EditMode.AddNew)
            {
                _suppressAttachmentAddNewUpdate = true;
            }
            return CallResult.Fail(Failure.Dao(3024, "DAO.Field", DaoErrors.FileNotFound(displayPath)));
        }
        if (IsOpenWritableEngineDatabase(displayPath))
        {
            // evidence/r-q78-dao-inproc-ready-gate/att-nonempty-3058-pages (fce50923ad.a1 calls 46, 51) and
            // evidence/r-fix-cat-txn/att-file-failures-reacquired (e2ec85ed63.a1 calls 96, 98, 100):
            // ACE holds open writable databases with GENERIC_WRITE so LoadFromFile(open .accdb) hits a sharing
            // violation (0x800C000E / Number=-30020 from CDAO.Field) even on a shared OpenDatabase(path, false, false),
            // leaving AddNew dirty so subsequent Update() reaches EditFrame.Update() and fails DAO 3058.
            if (_frame.Mode == EditMode.AddNew)
            {
                _suppressAttachmentAddNewUpdate = false;
            }
            return AttachmentLockedFileFailure();
        }
        byte[] encoded;
        string fileName;
        string fileType;
        try
        {
            encoded = AttachmentBlobCodec.EncodeFromFile(filePath, out fileName, out fileType);
        }
        catch (IOException ex) when (ex.HResult == unchecked((int)0x80070020))
        {
            // evidence/r-q78-dao-inproc-ready-gate/att-nonempty-3058-pages (fce50923ad.a1 calls 46, 51) and
            // evidence/r-fix-cat-txn/att-file-failures-reacquired (e2ec85ed63.a1 calls 96, 98, 100):
            // locked source file fails 0x800C000E (Number=-30020) from CDAO.Field and leaves AddNew
            // dirty so subsequent Update() reaches EditFrame.Update() and fails DAO 3058.
            if (_frame.Mode == EditMode.AddNew)
            {
                _suppressAttachmentAddNewUpdate = false;
            }
            return AttachmentLockedFileFailure();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            if (_frame.Mode == EditMode.AddNew)
            {
                _suppressAttachmentAddNewUpdate = true;
            }
            return CallResult.Fail(Failure.Dao(3024, "DAO.Field", DaoErrors.FileNotFound(displayPath)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AttachmentFileIo", $"LoadFromFile('{displayPath}') failed with {ex.GetType().Name}: {ex.Message}"));
        }
        if (_frame.Mode == EditMode.AddNew)
        {
            _suppressAttachmentAddNewUpdate = false;
        }
        EditOutcome fdRes = _frame.AssignNative(col, new NativeValue(NativeKind.LongBinary) { Bytes = encoded });
        if (!fdRes.Succeeded)
        {
            return MapEditFailure(fdRes, "DAO.Field");
        }
        ColumnDescriptor? nameCol = _visibleColumns.FirstOrDefault(c => string.Equals(c.Name, "FileName", StringComparison.OrdinalIgnoreCase));
        if (nameCol is not null)
        {
            EditOutcome fnRes = _frame.AssignNative(nameCol, new NativeValue(NativeKind.Text) { Text = fileName });
            if (!fnRes.Succeeded)
            {
                return MapEditFailure(fnRes, "DAO.Field");
            }
        }
        ColumnDescriptor? typeCol = _visibleColumns.FirstOrDefault(c => string.Equals(c.Name, "FileType", StringComparison.OrdinalIgnoreCase));
        if (typeCol is not null)
        {
            EditOutcome ftRes = _frame.AssignNative(typeCol, new NativeValue(NativeKind.Text) { Text = fileType });
            if (!ftRes.Succeeded)
            {
                return MapEditFailure(ftRes, "DAO.Field");
            }
        }
        return CallResult.Nothing;
    }

    public CallResult SaveToFile(ColumnDescriptor col, string filePath)
    {
        if (_info.DaoComplexType != 101 || !string.Equals(col.Name, "FileData", StringComparison.OrdinalIgnoreCase))
        {
            return CallResult.Fail(Failure.Dao(3219, "DAO.Field", DaoErrors.InvalidOperation));
        }
        byte[]? storedBytes = null;
        if (_frame is { Mode: not EditMode.None } f)
        {
            FieldResult buffered = f.Read(col);
            if (!buffered.Succeeded)
            {
                return CallResult.Fail(Failure.Dao(3021, "DAO.Field", DaoErrors.NoCurrentRecord));
            }
            storedBytes = buffered.Value.Bytes?.ToArray();
        }
        else
        {
            if (Bof || Eof || IsOnDeletedSlot)
            {
                // r-cplx-rebuild/att-file-failures call 47 & r-fix-cat-txn/att-file-failures-reacquired call 73:
                // SaveToFile on empty/EOF attachment child fails DAO 3021 from DAO.Field without IErrorInfo.
                return CallResult.Fail(Failure.Dao(3021, "DAO.Field", DaoErrors.NoCurrentRecord));
            }
            using RowReader? reader = RowReader.Open(LiveSource(), _targetSession.Format, _flatTable, LiveExtent(), out TraversalFailure? openFail);
            if (reader is null)
            {
                return CallResult.Fail(Failure.NotImplemented($"Complex child row open failed: {openFail?.Predicate}"));
            }
            reader.Position(_rows[_pos].RowId!.Value);
            FieldResult read = reader.Read(col);
            if (!read.Succeeded)
            {
                return CallResult.Fail(Failure.Dao(3021, "DAO.Field", DaoErrors.NoCurrentRecord));
            }
            storedBytes = read.Value.Bytes?.ToArray();
        }
        if (File.Exists(filePath))
        {
            // r-cplx-rebuild/att-file-failures call 23 & r-fix-cat-txn/att-file-failures-reacquired calls 23, 123:
            // SaveToFile to an existing destination fails DAO 3839 (0x800A0EFF) from DAO.Field without overwriting.
            return CallResult.Fail(new Failure(
                FailureKind.Dao,
                unchecked((int)0x800A0EFF),
                "DAO.Field",
                "The specified file exists already.",
                HelpFile: null,
                HelpContext: -1));
        }
        if (storedBytes is not { Length: > 0 })
        {
            return CallResult.Fail(Failure.Dao(3219, "DAO.Field", DaoErrors.InvalidOperation));
        }
        if (!AttachmentBlobCodec.TryExtractRawPayload(storedBytes, out byte[]? rawPayload, out string? extractFailure))
        {
            return CallResult.Fail(AttachmentFailure(extractFailure, "Attachment payload could not be extracted"));
        }
        try
        {
            using var fs = new FileStream(filePath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            fs.Write(rawPayload!, 0, rawPayload!.Length);
        }
        catch (IOException) when (File.Exists(filePath))
        {
            return CallResult.Fail(new Failure(
                FailureKind.Dao,
                unchecked((int)0x800A0EFF),
                "DAO.Field",
                "The specified file exists already.",
                HelpFile: null,
                HelpContext: -1));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AttachmentFileIo", $"SaveToFile('{filePath}') failed with {ex.GetType().Name}: {ex.Message}"));
        }
        return CallResult.Nothing;
    }

    private static Failure AttachmentFailure(string? failure, string fallbackDetail)
    {
        if (failure is not null && failure.StartsWith("NotModelled.", StringComparison.Ordinal))
        {
            int colon = failure.IndexOf(':');
            if (colon > "NotModelled.".Length)
            {
                return Failure.NotModelled(failure[..colon], failure[(colon + 1)..].TrimStart());
            }
        }
        return Failure.NotModelled("NotModelled.AttachmentBlobCorrupt", failure ?? fallbackDetail);
    }

    private CallResult MapEditFailure(EditOutcome outcome, string? source = null, bool publishesErrorInfo = false)
    {
        if (outcome.Open != MutationOpen.None)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.Edit." + outcome.Open, outcome.Detail ?? outcome.Open.ToString()));
        }
        MutationError err = outcome.Error!.Value;
        return CallResult.Fail(Failure.Dao(err.Number, source ?? "DAO.Recordset", err.Describe()) with { PublishesErrorInfo = publishesErrorInfo });
    }

    private CallResult MapUpdateFailure(UpdateOutcome outcome)
    {
        if (outcome.Open != MutationOpen.None)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.Edit." + outcome.Open, outcome.Detail ?? outcome.Open.ToString()));
        }
        MutationError err = outcome.Error!.Value;
        if (err.Number == MutationError.Duplicate)
        {
            // r-cplx-rebuild/att-load-variants calls 90, 102, 114 & r-cplx-rebuild/create-cx-mv-text call 82:
            // duplicate value/FileName in a complex or attachment child Recordset2 fails DAO 3820 (0x800A0EEC),
            // HelpFile=null, HelpContext=-1, without IErrorInfo.
            return CallResult.Fail(new Failure(
                FailureKind.Dao,
                unchecked((int)0x800A0EEC),
                "DAO.Recordset",
                "You cannot enter that value because it duplicates an existing value in the multi-valued lookup or attachment field. Multi-valued lookup or attachment fields cannot contain duplicate values.",
                HelpFile: null,
                HelpContext: -1));
        }
        return Fail(err.Number, err.Describe());
    }

    internal void CloseFromDatabase() => Close(allowWhenParentInvalidated: true);

    private CallResult Close(bool allowWhenParentInvalidated = false)
    {
        if (allowWhenParentInvalidated)
        {
            if (!_closedFromDatabase)
            {
                _closedFromDatabase = true;
                _database.UnregisterComplexChild(this);
                _frame?.Dispose();
                _frame = null;
                _cursor?.Dispose();
                _cursor = null;
            }
            return CallResult.Nothing;
        }
        if (!_directlyClosed && (_closedFromDatabase || _isParentClosed()))
        {
            // r-cplx-rebuild/hold-release-orders call 61 & r-fix-cat-txn/att-file-failures-reacquired calls 60, 110:
            // calling Close() on a child Recordset2 invalidated by parent/Database Close or CancelUpdate/Update fails DAO 3420,
            // while still releasing underlying edit/cursor resources immediately.
            _database.UnregisterComplexChild(this);
            _frame?.Dispose();
            _frame = null;
            _cursor?.Dispose();
            _cursor = null;
            return Fail(3420, DaoErrors.ObjectInvalid);
        }
        if (!_directlyClosed)
        {
            _directlyClosed = true;
            _database.UnregisterComplexChild(this);
            _frame?.Dispose();
            _frame = null;
            _cursor?.Dispose();
            _cursor = null;
        }
        return CallResult.Nothing;
    }

    protected override void OnFinalRelease()
    {
        _fields = null;
        _database.UnregisterComplexChild(this);
        if (!_directlyClosed)
        {
            _directlyClosed = true;
            _frame?.Dispose();
            _frame = null;
            _cursor?.Dispose();
            _cursor = null;
        }
        _database.Release();
    }

    private bool IsOpenWritableEngineDatabase(string fullPath)
    {
        foreach (DatabaseObject session in _database.Engine.Sessions)
        {
            if (!session.Closed && !session.ReadOnly
                && string.Equals(session.Name, fullPath, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static CallResult AttachmentLockedFileFailure() =>
        CallResult.Fail(new Failure(
            FailureKind.Dao,
            unchecked((int)0x800C000E),
            "CDAO.Field",
            "<Unknown Error-message> HRESULT: &H800C000E",
            HelpFile: "jeterr40.chm",
            HelpContext: 4969980));
}

internal sealed unsafe class ComplexChildFieldsObject : DaoObject, IDaoEnumerableCollection
{
    private static readonly InterfaceDecl Decl = DaoTypes.Fields;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Count", (self, args) => Live(self, f => Int16(f._owner.VisibleCount)))
        .Get("Item", (self, args) => { nint idx = args[0]; return Live(self, f => f.Item(idx)); })
        .Method("_NewEnum", (self, args) => Live(self, f => NewEnumResult(f)))
        .Method("Refresh", (self, args) => Live(self, _ => CallResult.Nothing));

    private readonly ComplexChildRecordsetObject _owner;
    private readonly Dictionary<int, ComplexChildFieldObject> _held = [];

    public ComplexChildFieldsObject(ComplexChildRecordsetObject owner)
        : base(Decl, Vtable, owner.Engine, "DAO.Fields")
    {
        _owner = owner;
        _owner.AddRef();
    }

    protected override void OnFinalRelease()
    {
        _owner.NotifyFieldsReleased(this);
        _owner.Release();
    }

    public override bool Invalid => _owner.Closed;

    protected override OperationTable Table => Operations;

    private static CallResult Live(ComObject self, Func<ComplexChildFieldsObject, CallResult> op)
    {
        var f = (ComplexChildFieldsObject)self;
        return f._owner.Closed ? f._owner.Fail(3420, DaoErrors.ObjectInvalid) : op(f);
    }

    private CallResult Item(nint index)
    {
        int? ordinal = CollectionLookup.Find(index, _owner.VisibleNames, out bool objectIndex);
        if (objectIndex)
        {
            return CallResult.Fail(Failure.NotImplemented("Fields.Item with an object index"));
        }
        if (ordinal is not int i)
        {
            return Fail(3265, DaoErrors.ItemNotFound);
        }
        if (!_held.TryGetValue(i, out ComplexChildFieldObject? field))
        {
            field = new ComplexChildFieldObject(this, _owner, i);
            _held[i] = field;
            CallResult res = Object(field);
            field.Release();
            return res;
        }
        return Object(field);
    }

    public void Released(int ordinal) => _held.Remove(ordinal);

    bool IDaoEnumerableCollection.IsEnumInvalid => _owner.Closed;
    string IDaoEnumerableCollection.EnumClosedSource => "DAO.Recordset";
    int IDaoEnumerableCollection.EnumCount => _owner.VisibleCount;
    void IDaoEnumerableCollection.AddRefCollection() => AddRef();
    void IDaoEnumerableCollection.ReleaseCollection() => Release();

    nint IDaoEnumerableCollection.EnumDispatchAt(int index)
    {
        nint dispatch;
        if (_held.TryGetValue(index, out ComplexChildFieldObject? field))
        {
            field.QueryInterface(ComIids.IDispatch, &dispatch);
            return dispatch;
        }
        field = new ComplexChildFieldObject(this, _owner, index);
        _held[index] = field;
        field.QueryInterface(ComIids.IDispatch, &dispatch);
        field.Release();
        return dispatch;
    }
}

internal sealed unsafe class ComplexChildFieldObject : DaoObject
{
    private static readonly InterfaceDecl Decl = DaoTypes.Field3;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Name", (self, args) => Live(self, f => Text(f.Column.Name)))
        .Get("Type", (self, args) => Live(self, f => ColumnFacts.DaoType(f.Column) is int t ? Int16(t) : CallResult.Fail(Failure.NotImplemented($"Field.Type of {f.Column.Name}"))))
        .Get("Size", (self, args) => Live(self, f => ColumnFacts.Size(f.Column) is int s ? Int32(s) : Int32(0)))
        .Get("Attributes", (self, args) => Live(self, f => f.Attributes()))
        .Get("OrdinalPosition", (self, args) => Live(self, f => Int16(f._ordinal)))
        .Get("Required", (self, args) => Live(self, _ => Bool(false)))
        .Get("AllowZeroLength", (self, args) => Live(self, _ => Bool(false)))
        .Get("DataUpdatable", (self, args) => Live(self, f => !f._owner.IsParentUpdatable
            ? Bool(false)
            : CallResult.Fail(Failure.NotModelled("NotModelled.ComplexChildFieldUpdatable", $"Field.DataUpdatable of complex child field {f.Column.Name} on an updatable parent recordset is not recorded"))))
        .Get("SourceTable", (self, args) => Live(self, f => Text($"{f._owner.ParentTableName}.{f._owner.ComplexColumnName}")))
        .Get("SourceField", (self, args) => Live(self, f => Text(f.Column.Name)))
        .Get("CollectionIndex", (self, args) => Live(self, f => Int16(f._ordinal)))
        .Get("CollatingOrder", (self, args) => Live(self, f => Int32(ColumnFacts.CollatingOrder(f.Column))))
        .Get("ValidateOnSet", (self, args) => Live(self, f => !f._owner.IsParentUpdatable
            ? Bool(false)
            : CallResult.Fail(Failure.NotModelled("NotModelled.ComplexChildFieldValidateOnSet", $"Field.ValidateOnSet of complex child field {f.Column.Name} on an updatable parent recordset is not recorded"))))
        .Get("ForeignName", (self, args) => Live(self, f => f.Fail(3219, DaoErrors.InvalidOperation)))
        .Get("IsComplex", (self, args) => Live(self, f => Bool(false)))
        .Get("Expression", (self, args) => Live(self, _ => Text("")))
        .Get("ValidationRule", (self, args) => Live(self, _ => Text("")))
        .Get("ValidationText", (self, args) => Live(self, _ => Text("")))
        .Get("DefaultValue", (self, args) => Live(self, _ => Text("")))
        .Get("AppendOnly", (self, args) => Live(self, _ => Bool(false)))
        .Get("FieldSize", (self, args) => Live(self, f => f.FieldSize()))
        .Get("OriginalValue", (self, args) => Live(self, f => f.Fail(3251, DaoErrors.NotSupportedForType)))
        .Get("VisibleValue", (self, args) => Live(self, f => f.Fail(3251, DaoErrors.NotSupportedForType)))
        .Get("Precision", (self, args) => Live(self, f => f.PrecisionOrScale(isPrecision: true)))
        .Get("Scale", (self, args) => Live(self, f => f.PrecisionOrScale(isPrecision: false)))
        .Get("Properties", (self, args) => Live(self, f => f.PropertiesCollection()))
        .Get("Value", (self, args) => ((ComplexChildFieldObject)self).Value())
        .Put("Value", (self, args) => ((ComplexChildFieldObject)self).Assign(args[^1]))
        .Method("GetChunk", (self, args) => ((ComplexChildFieldObject)self).GetChunk(args[0], args[1]))
        .Method("LoadFromFile", (self, args) => ((ComplexChildFieldObject)self).LoadFromFile(args[0]))
        .Method("SaveToFile", (self, args) => ((ComplexChildFieldObject)self).SaveToFile(args[0]));

    private readonly ComplexChildFieldsObject _fields;
    private readonly ComplexChildRecordsetObject _owner;
    private readonly int _ordinal;
    private PropertiesObject? _properties;

    public ComplexChildFieldObject(ComplexChildFieldsObject fields, ComplexChildRecordsetObject owner, int ordinal)
        : base(Decl, Vtable, owner.Engine, "DAO.Field")
    {
        _fields = fields;
        _owner = owner;
        _ordinal = ordinal;
        _fields.AddRef();
    }

    public override bool Invalid => _owner.Closed;

    protected override OperationTable Table => Operations;

    private ColumnDescriptor Column => _owner.VisibleColumn(_ordinal);

    private static CallResult Live(ComObject self, Func<ComplexChildFieldObject, CallResult> op)
    {
        var f = (ComplexChildFieldObject)self;
        return f._owner.Closed ? f._owner.Fail(3420, DaoErrors.ObjectInvalid) : op(f);
    }

    private CallResult Value()
    {
        if (_owner.Closed)
        {
            return Fail(3420, DaoErrors.ObjectInvalid, publishesErrorInfo: true);
        }
        return _owner.ReadField(Column);
    }

    private CallResult Assign(nint valueArg)
    {
        if (_owner.Closed)
        {
            return Fail(3420, DaoErrors.ObjectInvalid, publishesErrorInfo: true);
        }
        return _owner.AssignField(Column, valueArg);
    }

    private CallResult LoadFromFile(nint fileNameArg)
    {
        if (_owner.Closed)
        {
            return Fail(3420, DaoErrors.ObjectInvalid);
        }
        string? path = Args.Text(fileNameArg);
        if (string.IsNullOrEmpty(path))
        {
            return Fail(3001, DaoErrors.InvalidArgument);
        }
        return _owner.LoadFromFile(Column, path);
    }

    private CallResult SaveToFile(nint fileNameArg)
    {
        if (_owner.Closed)
        {
            return Fail(3420, DaoErrors.ObjectInvalid);
        }
        string? path = Args.Text(fileNameArg);
        if (string.IsNullOrEmpty(path))
        {
            return Fail(3001, DaoErrors.InvalidArgument);
        }
        return _owner.SaveToFile(Column, path);
    }

    private CallResult Attributes()
    {
        if (_owner.IsParentUpdatable)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.ComplexChildFieldUpdatable",
                $"Field.Attributes of complex child field {Column.Name} on an updatable parent recordset is not recorded"));
        }
        return ColumnFacts.Attributes(Column, updatable: false) is int a
            ? Int32(a)
            : CallResult.Fail(Failure.NotModelled(
                "NotModelled.ComplexChildFieldAttributes",
                $"Field.Attributes of complex child field {Column.Name} is not recorded"));
    }

    private CallResult GetChunk(nint offsetArg, nint bytesArg)
    {
        // II-12 / W-08 / R-COMPLEX-1: evidence/r-cplx-rebuild/read-cx-attach (5350cdaed9.a1 calls 133, 153, 174, 194):
        // Attachment FileData.GetChunk(offset, numBytes) returns the exact byte slice of the decoded attachment payload.
        if (offsetArg == 0 || bytesArg == 0)
        {
            return Fail(3001, DaoErrors.InvalidArgument, publishesErrorInfo: true);
        }
        if (!DaoLongValueChunks.TryParseChunkArg(this, SessionLocale.Lcid, 0, offsetArg, out int offset, out CallResult argError)
            || !DaoLongValueChunks.TryParseChunkArg(this, SessionLocale.Lcid, 1, bytesArg, out int bytes, out argError))
        {
            return argError;
        }
        if (_owner.Closed)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.ComplexChildGetChunkClosed",
                $"Field.GetChunk on closed complex child field {Column.Name} is not recorded"));
        }
        if (ColumnFacts.DaoType(Column) is not int type)
        {
            return CallResult.Fail(Failure.NotImplemented($"Field.GetChunk of {Column.Name}"));
        }
        if (_owner.Info.DaoComplexType != 101 || type != 11 || !string.Equals(Column.Name, "FileData", StringComparison.OrdinalIgnoreCase))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.ComplexChildGetChunkType",
                $"Field.GetChunk of complex child field {Column.Name} (complex type {_owner.Info.DaoComplexType}, DAO type {type}) is not recorded"));
        }
        bool inEdit = _owner.Frame is { Mode: not EditMode.None };
        if (!inEdit && (_owner.Bof || _owner.Eof || _owner.IsOnDeletedSlot))
        {
            return offset < 0 || bytes < 0
                ? CallResult.Fail(Failure.NotModelled(
                    "NotModelled.GetChunkNegativeState",
                    "Field.GetChunk with a negative argument at BOF/EOF/empty or on a deleted complex child slot is not recorded"))
                : CallResult.Fail(Failure.NotModelled(
                    "NotModelled.ComplexChildGetChunkNoCurrent",
                    $"Field.GetChunk on complex child field {Column.Name} without a current live row is not recorded"));
        }
        if (offset < 0 || bytes < 0)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.ComplexChildGetChunkNegativeArg",
                $"Field.GetChunk with negative argument (offset={offset}, bytes={bytes}) on complex child field {Column.Name} is not recorded"));
        }
        CallResult read = _owner.ReadField(Column);
        try
        {
            if (read.Failure is { } readFail)
            {
                return CallResult.Fail(readFail);
            }
            NativeVariant val = read.HasScalar ? read.Scalar : *read.Value!.Pointer;
            return (VarType)val.Vt switch
            {
                VarType.Array | VarType.UI1 => DaoLongValueChunks.OleChunk(val.Pointer, offset, bytes),
                var other => CallResult.Fail(Failure.NotModelled(
                    "NotModelled.ComplexChildGetChunkValue",
                    $"Field.GetChunk of {other} on complex child field {Column.Name} (type {type}) is not recorded")),
            };
        }
        finally
        {
            read.ReleaseUntaken();
            read.Value?.Dispose();
        }
    }

    private CallResult FieldSize()
    {
        if (ColumnFacts.DaoType(Column) is not int type)
        {
            return CallResult.Fail(Failure.NotImplemented($"Field.FieldSize of {Column.Name}"));
        }
        if (type is not (11 or 12))
        {
            return type is 4 or 8 or 10
                ? Fail(3259, DaoErrors.InvalidFieldType)
                : CallResult.Fail(Failure.NotModelled(
                    "NotModelled.ComplexChildFieldSizeType",
                    $"Field.FieldSize of complex child field {Column.Name} (type {type}) is not recorded"));
        }
        CallResult read = _owner.ReadField(Column);
        try
        {
            if (read.Failure is { } readFail)
            {
                return readFail.Kind == FailureKind.Dao && readFail.Number == 3021
                    ? Fail(3021, DaoErrors.NoCurrentRecord)
                    : CallResult.Fail(readFail);
            }
            NativeVariant val = read.HasScalar ? read.Scalar : *read.Value!.Pointer;
            return (VarType)val.Vt switch
            {
                VarType.Null => Int32(0),
                VarType.Bstr when type == 12 => Int32(Bstrs.Chars(val.Pointer).Length * 2),
                VarType.Array | VarType.UI1 when type == 11 && val.Pointer != 0 =>
                    SafeArrays.Shape(val.Pointer) is [{ Lower: 0 } dim]
                        ? Int32(dim.Count)
                        : CallResult.Fail(Failure.NotModelled("NotModelled.ComplexChildFieldSizeOle", $"Field.FieldSize of complex OLE array shape on {Column.Name} is not recorded")),
                var other => CallResult.Fail(Failure.NotModelled(
                    "NotModelled.ComplexChildFieldSizeValue",
                    $"Field.FieldSize of {other} on complex child field {Column.Name} (type {type}) is not recorded")),
            };
        }
        finally
        {
            read.ReleaseUntaken();
            read.Value?.Dispose();
        }
    }

    private CallResult PrecisionOrScale(bool isPrecision)
    {
        if (ColumnFacts.DaoType(Column) is int type
            && _owner.Info.DaoComplexType is 101 or 109
            && type is 4 or 8 or 10 or 11 or 12)
        {
            // evidence/r-cplx-rebuild/read-cx-attach (5350cdaed9.a1 calls 43[0..5].15[22,23].2) &
            // evidence/r-cplx-rebuild/read-cx-mv-text (833023e918.a1 call 51[0].15[22,23].2):
            // Precision and Scale on child fields fail 3078 naming the complex column ('Att' / 'Tags') without IErrorInfo.
            return Fail(3078, CalcDb.Sql.SqlMessages.NoInputTable(_owner.ComplexColumnName));
        }
        return CallResult.Fail(Failure.NotModelled(
            isPrecision ? "NotModelled.ComplexChildFieldPrecision" : "NotModelled.ComplexChildFieldScale",
            $"Field.{(isPrecision ? "Precision" : "Scale")} of complex child field {Column.Name} (complex type {_owner.Info.DaoComplexType}) is not recorded"));
    }

    private CallResult PropertiesCollection()
    {
        if (ColumnFacts.DaoType(Column) is not int type)
        {
            return CallResult.Fail(Failure.NotImplemented($"Field.Properties of {Column.Name}"));
        }
        _properties ??= new PropertiesObject(this, BuiltInProperties.TableDefField((short)type));
        return Object(_properties);
    }

    protected override void OnFinalRelease()
    {
        MarkFinalReleased();
        _properties?.DetachOwner();
        _properties?.Release();
        _properties = null;
        _fields.Released(_ordinal);
        _fields.Release();
    }
}
