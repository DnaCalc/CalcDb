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
        .Get("RecordCount", (self, args) => Live(self, r => Int32(r._seenCount)))
        .Get("BOF", (self, args) => Live(self, r => Bool(r.Bof)))
        .Get("EOF", (self, args) => Live(self, r => Bool(r.Eof)))
        .Get("NoMatch", (self, args) => Live(self, r => Bool(false)))
        .Get("EditMode", (self, args) => Live(self, r => Int16(r._frame is { Mode: not EditMode.None } f ? (short)f.Mode : (short)0)))
        .Get("Bookmark", (self, args) => Live(self, r => r.GetBookmark()))
        .Put("Bookmark", (self, args) => { nint valueArg = args.Length > 0 ? args[^1] : 0; return Live(self, r => r.SetBookmark(valueArg)); })
        .Get("Fields", (self, args) => ((ComplexChildRecordsetObject)self).FieldsResult())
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
    private readonly CatalogEntry _flatEntry;
    private readonly TableDefinition _flatTable;
    private readonly ComplexColumnInfo _info;
    private readonly ColumnDescriptor _fkCol;
    private readonly ColumnDescriptor[] _visibleColumns;
    private readonly CollectionNames _visibleNames;
    private readonly Func<bool> _isParentClosed;
    private readonly Func<bool> _isParentUpdatable;
    private readonly Func<bool> _isParentEditing;
    private readonly uint _bookmarkBase;
    private readonly int? _parentFkId;
    private readonly List<RowId> _rows = [];
    private int _pos = -1;
    private int _seenCount;
    private bool _childAddNewDirty;
    private bool _closed;
    private ComplexChildFieldsObject? _fields;
    private EditFrame? _frame;
    private TableCursor? _cursor;

    private ComplexChildRecordsetObject(
        DatabaseObject database,
        ComDatabaseSession targetSession,
        CatalogEntry flatEntry,
        TableDefinition flatTable,
        ComplexColumnInfo info,
        ColumnDescriptor fkCol,
        ColumnDescriptor[] visibleColumns,
        Func<bool> isParentClosed,
        Func<bool> isParentUpdatable,
        Func<bool> isParentEditing,
        int childBookmarkEpoch,
        int? parentFkId)
        : base(Decl, Vtable, database.Engine, "DAO.Recordset")
    {
        _database = database;
        _targetSession = targetSession;
        _flatEntry = flatEntry;
        _flatTable = flatTable;
        _info = info;
        _fkCol = fkCol;
        _visibleColumns = visibleColumns;
        _visibleNames = new CollectionNames([.. visibleColumns.Select(c => c.Name)]);
        _isParentClosed = isParentClosed;
        _isParentUpdatable = isParentUpdatable;
        _isParentEditing = isParentEditing;
        _bookmarkBase = KeysetBookmark.SnapshotBaseForSlot(childBookmarkEpoch);
        _parentFkId = parentFkId;
        _database.AddRef();
        _database.RegisterComplexChild(this);
        RefreshRows(preserveRow: null);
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
        out Failure? failure)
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
            flatEntry,
            flatTable,
            info,
            fkCol,
            visible,
            isParentClosed,
            isParentUpdatable,
            isParentEditing,
            childBookmarkEpoch,
            parentFkId);
        CallResult result = Object(rs);
        rs.Release();
        return result;
    }

    protected override OperationTable Table => Operations;

    protected override bool IsCollectionPropertyGet(MemberDecl member) => member.Name == "Fields";

    public bool Closed => _closed || _isParentClosed();
    internal string FlatTableName => _flatEntry.Name;
    internal ComDatabaseSession TargetSession => _targetSession;
    public bool Bof => _rows.Count == 0 || _pos < 0;
    public bool Eof => _rows.Count == 0 || _pos >= _rows.Count;
    public int VisibleCount => _visibleColumns.Length;
    public CollectionNames VisibleNames => _visibleNames;
    public ColumnDescriptor VisibleColumn(int ordinal) => _visibleColumns[ordinal];
    public ComplexColumnInfo Info => _info;
    public EditFrame? Frame => _frame;

    private CallResult FieldsResult()
    {
        if (_closed)
        {
            // BugCrb131: after direct child.Close(), child.Fields fails 3420;
            // after parent Update/CancelUpdate without direct child.Close() (edit-parent-update-vs-cancel seq 36-37),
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

    private static CallResult Live(ComObject self, Func<ComplexChildRecordsetObject, CallResult> op)
    {
        var r = (ComplexChildRecordsetObject)self;
        return r.Closed ? r.Fail(3420, DaoErrors.ObjectInvalid) : op(r);
    }

    private PageSource LiveSource() =>
        new(_targetSession.Cache, _database.Workspace.Transactions.OverlayOf(_targetSession.Cache));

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
                        _rows.Add(rowId);
                    }
                }
            } while (scan.MoveNext() == MoveOutcome.Moved);
        }
        if (_rows.Count > 0)
        {
            if (preserveRow is { } target)
            {
                int found = _rows.IndexOf(target);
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
        _childAddNewDirty = false;
        _frame?.Discard();
    }

    private bool EnsureEditFrame(out CallResult failure)
    {
        failure = default;
        if (_frame is not null && _cursor is not null)
        {
            return true;
        }
        TableEditContext? ctx = ReferenceEquals(_targetSession, _database.Session)
            ? _database.EditContext(_flatEntry, out string? ctxFail)
            : _targetSession.EditContext(_flatEntry, out ctxFail);
        if (ctx is null)
        {
            failure = CallResult.Fail(Failure.NotImplemented($"Complex child edit context failed: {ctxFail}"));
            return false;
        }
        TableCursor? cursor = TableCursor.Open(LiveSource(), _targetSession.Format, _flatTable, LiveExtent(), 0, out TraversalFailure? curFail);
        if (cursor is null)
        {
            failure = CallResult.Fail(Failure.NotImplemented($"Complex child cursor open failed: {curFail?.Predicate}"));
            return false;
        }
        _cursor = cursor;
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
        _pos = _rows.Count > 0 ? 0 : -1;
        if (_rows.Count > 0)
        {
            _seenCount = Math.Max(_seenCount, 1);
        }
        return CallResult.Nothing;
    }

    private CallResult MoveLast()
    {
        DiscardEdit();
        _pos = _rows.Count > 0 ? _rows.Count - 1 : -1;
        _seenCount = _rows.Count;
        return CallResult.Nothing;
    }

    private CallResult MoveNext()
    {
        DiscardEdit();
        if (Eof)
        {
            return Fail(3021, DaoErrors.NoCurrentRecord);
        }
        _pos++;
        if (_pos >= _rows.Count)
        {
            _seenCount = _rows.Count;
        }
        else if (_pos >= 0)
        {
            _seenCount = Math.Max(_seenCount, _pos + 1);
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
        _pos--;
        if (_pos >= 0 && _pos < _rows.Count)
        {
            _seenCount = Math.Max(_seenCount, _pos + 1);
        }
        return CallResult.Nothing;
    }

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
            || (delta == 0 && (Bof || Eof))
            || (delta > 0 && Eof)
            || (delta < 0 && Bof))
        {
            return Fail(3021, DaoErrors.NoCurrentRecord);
        }
        long next = (long)_pos + delta;
        if (next < 0)
        {
            _pos = -1;
        }
        else if (next >= _rows.Count)
        {
            _pos = _rows.Count;
            _seenCount = _rows.Count;
        }
        else
        {
            _pos = (int)next;
            _seenCount = Math.Max(_seenCount, _pos + 1);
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
        if (target >= _rows.Count)
        {
            return Fail(3001, DaoErrors.InvalidArgument);
        }
        _childAddNewDirty = false;
        _frame?.Discard();
        _pos = target;
        _seenCount = Math.Max(_seenCount, _pos + 1);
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
        _childAddNewDirty = false;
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
        if (Bof || Eof)
        {
            return Fail(3021, DaoErrors.NoCurrentRecord);
        }
        if (!EnsureEditFrame(out CallResult initFail))
        {
            return initFail;
        }
        RowId current = _rows[_pos];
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
        if (wasAdd && !_childAddNewDirty)
        {
            // r-cplx-rebuild/att-file-failures call 34 & r-fix-cat-txn/att-file-failures-reacquired call 50:
            // Update() on an unmodified AddNew child buffer (e.g. after LoadFromFile failed 3024 before modifying any field)
            // exits edit mode silently, inserts no row, and preserves Engine.Errors.
            _frame.Discard();
            return CallResult.Nothing;
        }
        // r-cplx-rebuild/edit-parent-update-vs-cancel seq 12-25, 44-57:
        // Update() after AddNew preserves the pre-AddNew current row/Bookmark while exposing the updated RecordCount.
        RowId? before = _pos >= 0 && _pos < _rows.Count ? _rows[_pos] : null;
        UpdateOutcome outcome = _frame.Update();
        if (!outcome.Succeeded)
        {
            return MapUpdateFailure(outcome);
        }
        _childAddNewDirty = false;
        RefreshRows(before, markAllSeen: wasAdd || _seenCount >= _rows.Count);
        return CallResult.Nothing;
    }

    private CallResult CancelUpdate()
    {
        if (_frame is null || _frame.Mode == EditMode.None)
        {
            return Fail(MutationError.NoEdit, "Update or CancelUpdate without AddNew or Edit.");
        }
        _childAddNewDirty = false;
        _frame.Discard();
        return CallResult.Nothing;
    }

    private CallResult Delete()
    {
        if (!_isParentUpdatable())
        {
            return Fail(MutationError.ReadOnly, "Cannot update. Database or object is read-only.");
        }
        if (!_isParentEditing())
        {
            return ParentNotInEditModeFailure();
        }
        if (Bof || Eof)
        {
            return Fail(3021, DaoErrors.NoCurrentRecord);
        }
        if (!EnsureEditFrame(out CallResult initFail))
        {
            return initFail;
        }
        DiscardEdit();
        RowId current = _rows[_pos];
        if (_cursor!.SetBookmark(TableBookmark.Encode(current)) is { } bmFail)
        {
            return CallResult.Fail(Failure.NotImplemented($"Complex child delete bookmark failed: {bmFail}"));
        }
        UpdateOutcome outcome = _frame!.Delete();
        if (!outcome.Succeeded)
        {
            return MapUpdateFailure(outcome);
        }
        int prevPos = _pos;
        int prevSeen = _seenCount;
        RefreshRows(null);
        if (_rows.Count > 0)
        {
            _pos = Math.Min(prevPos, _rows.Count - 1);
            _seenCount = Math.Clamp(Math.Max(prevSeen - 1, _pos + 1), 1, _rows.Count);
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
        if (Bof || Eof)
        {
            return CallResult.Fail(Failure.Dao(3021, "DAO.Field", DaoErrors.NoCurrentRecord) with { PublishesErrorInfo = true });
        }
        RowId rowId = _rows[_pos];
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
            byte[] decoded = AttachmentBlobCodec.DecodeForDaoValue(stored);
            return CallResult.Of(FieldObject.ByteArray(decoded));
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
        if (_frame.Mode == EditMode.AddNew)
        {
            _childAddNewDirty = true;
        }
        NativeVariant incoming = ByRefValues.Dereference(Args.Cell(valueArg));
        EditOutcome outcome = _frame.Assign(col, incoming, ExtendedDateTimeWriteMode.DaoTable, allowDaoConversions: true);
        if (!outcome.Succeeded)
        {
            return MapEditFailure(outcome, "DAO.Field", publishesErrorInfo: true);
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
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            displayPath = filePath;
        }
        if (!File.Exists(filePath))
        {
            // r-cplx-rebuild/att-file-failures call 30 & r-fix-cat-txn/att-file-failures-reacquired call 46:
            // missing source file fails DAO 3024 from DAO.Field without IErrorInfo and leaves AddNew buffer clean.
            return CallResult.Fail(Failure.Dao(3024, "DAO.Field", DaoErrors.FileNotFound(displayPath)));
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
            // r-fix-cat-txn/att-file-failures-reacquired calls 96, 98, 100:
            // locked source file (e.g. open .accdb) fails 0x800C000E (Number=-30020) from CDAO.Field and leaves AddNew dirty (subsequent Update -> 3058).
            if (_frame.Mode == EditMode.AddNew)
            {
                _childAddNewDirty = true;
            }
            return CallResult.Fail(new Failure(
                FailureKind.Dao,
                unchecked((int)0x800C000E),
                "CDAO.Field",
                "<Unknown Error-message> HRESULT: &H800C000E",
                HelpFile: "jeterr40.chm",
                HelpContext: 4969980));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return CallResult.Fail(Failure.Dao(3024, "DAO.Field", DaoErrors.FileNotFound(displayPath)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AttachmentFileIo", $"LoadFromFile('{displayPath}') failed with {ex.GetType().Name}: {ex.Message}"));
        }
        if (_frame.Mode == EditMode.AddNew)
        {
            _childAddNewDirty = true;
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
            if (Bof || Eof)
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
            reader.Position(_rows[_pos]);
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
        byte[] rawPayload = AttachmentBlobCodec.ExtractRawPayload(storedBytes);
        try
        {
            using var fs = new FileStream(filePath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            fs.Write(rawPayload, 0, rawPayload.Length);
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AttachmentFileIo", $"SaveToFile('{filePath}') failed with {ex.GetType().Name}: {ex.Message}"));
        }
        return CallResult.Nothing;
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
        if (!allowWhenParentInvalidated && !_closed && _isParentClosed())
        {
            // r-fix-cat-txn/att-file-failures-reacquired calls 60, 110:
            // calling Close() on a child Recordset2 invalidated by parent CancelUpdate/Update fails DAO 3420,
            // while still releasing underlying edit/cursor resources immediately.
            _database.UnregisterComplexChild(this);
            _frame?.Dispose();
            _frame = null;
            _cursor?.Dispose();
            _cursor = null;
            return Fail(3420, DaoErrors.ObjectInvalid);
        }
        if (!_closed)
        {
            _closed = true;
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
        if (!_closed)
        {
            _closed = true;
            _frame?.Dispose();
            _frame = null;
            _cursor?.Dispose();
            _cursor = null;
        }
        _database.Release();
    }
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
        .Get("OrdinalPosition", (self, args) => Live(self, f => Int16(f._ordinal)))
        .Get("CollectionIndex", (self, args) => Live(self, f => Int16(f._ordinal)))
        .Get("IsComplex", (self, args) => Live(self, f => Bool(false)))
        .Get("Value", (self, args) => ((ComplexChildFieldObject)self).Value())
        .Put("Value", (self, args) => ((ComplexChildFieldObject)self).Assign(args[^1]))
        .Method("LoadFromFile", (self, args) => ((ComplexChildFieldObject)self).LoadFromFile(args[0]))
        .Method("SaveToFile", (self, args) => ((ComplexChildFieldObject)self).SaveToFile(args[0]));

    private readonly ComplexChildFieldsObject _fields;
    private readonly ComplexChildRecordsetObject _owner;
    private readonly int _ordinal;

    public ComplexChildFieldObject(ComplexChildFieldsObject fields, ComplexChildRecordsetObject owner, int ordinal)
        : base(Decl, Vtable, owner.Engine, "DAO.Field")
    {
        _fields = fields;
        _owner = owner;
        _ordinal = ordinal;
        _fields.AddRef();
    }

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

    protected override void OnFinalRelease()
    {
        _fields.Released(_ordinal);
        _fields.Release();
    }
}
