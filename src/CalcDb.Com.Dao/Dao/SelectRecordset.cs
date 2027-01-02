using System.Collections.Immutable;
using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Com.Declarations;
using CalcDb.Expressions;
using CalcDb.Expressions.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Sql;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using System.Buffers;
using CalcDb.Sql.Spill;
using System.Runtime.InteropServices;

namespace CalcDb.Com.Dao;

internal readonly record struct JoinKeys(JoinKind Kind, string LeftColumn, string RightColumn);

internal sealed record DerivedSourceSpec(string TableName, string SelectList, string? BaseWhere, string? BaseOrderBy, string? ParentSql = null, IReadOnlySet<string>? ProjectedColumns = null, string? PkAscOrderColumn = null);

/// <summary>
/// A Recordset (Recordset2) over a SELECT's result (W-06/parser-binder-scan; II-11 §1 ExecutionInstance, II-12 §10): the
/// SQL executor's <see cref="SelectCursor"/>, opened by Database.OpenRecordset with SELECT text or a saved select query,
/// or by QueryDef.OpenRecordset. Its rows, movement (CUR-POS, CUR-POP), values and updatability (CUR-PROV) are the
/// cursor's; a value read that fails is ACE's error from DAO.Field with an IErrorInfo (r-q3-sql/constant-phase). Single-
/// table updatable dynasets at transaction depth 0 support <c>Edit</c>, base-column <c>Field.Value</c> put during
/// <c>Edit</c>, <c>Update</c>, <c>CancelUpdate</c> during <c>Edit</c>, and <c>EditMode</c> through the one shared
/// <see cref="EditFrame"/> (<c>evidence/r-q42-field-rule-and/rule-and2-ne-accdb</c> rows 395-401, 415-422, 436-443;
/// <c>evidence/r-q42-field-rule-and/rule-and2-ne-mdb</c> rows 395-401, 415-422, 436-443;
/// <c>evidence/r-err-1b/asg-update-without-edit</c> rows 5, 10, 32). Other edit shapes and members remain named gaps.
/// After Close every member fails 3420 (R-ACT-1 ACT-RETAIN).
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "A COM object: its edit frame and cursor end at Close or at the final Release (CloseCursor), not through IDisposable.")]
internal sealed unsafe class SelectRecordsetObject : DaoObject, IDatabaseRecordset
{
    private static readonly InterfaceDecl Decl = DaoTypes.Recordset2;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Name", (self, args) => Live(self, r => r._name.Length > 0
            ? Text(r._name)
            : CallResult.Fail(Failure.NotModelled("NotModelled.SelectRecordsetName", "Recordset.Name on a derived SELECT recordset or ad-hoc SQL longer than 256 characters (not recorded)"))))
        .Get("Type", (self, args) => Live(self, r => Int16(r.RecordsetType)))
        .Get("Updatable", (self, args) => Live(self, r => r.Updatable()))
        .Get("Bookmarkable", (self, args) => Live(self, r => r.Bookmarkable()))
        .Get("Transactions", (self, args) => Live(self, r => r.Transactions()))
        .Get("RecordCount", (self, args) => Live(self, r => r.RecordCount()))
        .Get("EditMode", (self, args) => Live(self, r => r.EditModeValue()))
        .Get("LockEdits", (self, args) => Live(self, r => r.LockEditsValue()))
        .Put("LockEdits", (self, args) => { nint value = args[^1]; return Live(self, r => r.SetLockEdits(value)); })
        .Get("Bookmark", (self, args) => Live(self, r => r.GetBookmark()))
        .Put("Bookmark", (self, args) => { nint value = args[^1]; return Live(self, r => r.SetBookmark(value)); })
        .Get("LastModified", (self, args) => Live(self, r => r.LastModified()))
        .Get("EOF", (self, args) => Live(self, r => Bool(r.IsAtEof || r._findRetainedEof)))
        .Get("BOF", (self, args) => Live(self, r => r.WhereFailureGuard("BOF") ?? Bool(r.IsAtBof || r._findRetainedBof)))
        .Get("NoMatch", (self, args) => Live(self, r => Bool(r._noMatch)))
        .Get("AbsolutePosition", (self, args) => Live(self, r => r.AbsolutePosition()))
        .Put("AbsolutePosition", (self, args) => { nint value = args[^1]; return Live(self, r => r.SetAbsolutePosition(value)); })
        .Get("PercentPosition", (self, args) => Live(self, r => r.PercentPosition()))
        .Put("PercentPosition", (self, args) => { nint value = args[^1]; return Live(self, r => r.SetPercentPosition(value)); })
        .Get("Filter", (self, args) => Live(self, r => Text(r._filter)))
        .Put("Filter", (self, args) => { nint value = args[^1]; return Live(self, r => r.SetText(ref r._filter, value)); })
        .Get("Sort", (self, args) => Live(self, r => Text(r._sort)))
        .Put("Sort", (self, args) => { nint value = args[^1]; return Live(self, r => r.SetText(ref r._sort, value)); })
        // r-def-cursor-dao/recordset-closed-member-inventory (call 28): Recordset.Fields still returns its Fields
        // collection object after Close; subsequent Fields.Count/Item fail 3420 from DAO.Recordset.
        .Get("Fields", (self, args) => ((SelectRecordsetObject)self).FieldsCollectionResult())
        .Method("MoveFirst", (self, args) => Live(self, r => r.DiscardPendingEdit() ?? r.MoveFirst()))
        .Method("MoveLast", (self, args) => RecordsetObject.HasNonZeroMoveLastOptions(args)
            ? Live(self, r => r.RecordsetType is 2 or 4
                && (r._options & 256) == 0
                && !(r.IsAtBof && r.IsAtEof)
                && !r.HasPendingEditMode
                ? r.Fail(3001, DaoErrors.InvalidArgument)
                : CallResult.Fail(Failure.NotImplemented("MoveLast with Options")))
            : Live(self, r => r.DiscardPendingEdit() ?? r.MoveLast()))
        .Method("MoveNext", (self, args) => Live(self, r => r.DiscardPendingEdit() ?? r.MoveNext()))
        .Method("MovePrevious", (self, args) => Live(self, r => r.DiscardPendingEdit() ?? r.MovePrevious()))
        .Method("Move", (self, args) => { nint rows = args[0], start = args.Length > 1 ? args[1] : 0; return Live(self, r => r.DiscardPendingEdit() ?? r.Move(rows, start)); })
        .Method("FindFirst", (self, args) => { nint criteria = args[0]; return Live(self, r => r.FindRow(FindDirection.First, criteria)); })
        .Method("FindLast", (self, args) => { nint criteria = args[0]; return Live(self, r => r.FindRow(FindDirection.Last, criteria)); })
        .Method("FindNext", (self, args) => { nint criteria = args[0]; return Live(self, r => r.FindRow(FindDirection.Next, criteria)); })
        .Method("FindPrevious", (self, args) => { nint criteria = args[0]; return Live(self, r => r.FindRow(FindDirection.Previous, criteria)); })
        .Method("OpenRecordset", (self, args) => { nint type = args.Length > 0 ? args[0] : 0, options = args.Length > 1 ? args[1] : 0; return Live(self, r => r.OpenDerivedRecordset(type, options)); })
        .Method("Edit", (self, args) => Live(self, r => r.Edit()))
        .Method("AddNew", (self, args) => Live(self, r => r.AddNew()))
        .Method("Delete", (self, args) => Live(self, r => r.Delete()))
        .Method("Update", (self, args) => { nint type = args.Length > 0 ? args[0] : 0, force = args.Length > 1 ? args[1] : 0; return Live(self, r => r.Update(type, force)); })
        .Method("CancelUpdate", (self, args) => { nint type = args.Length > 0 ? args[0] : 0; return Live(self, r => r.CancelUpdate(type)); })
        .Method("GetRows", (self, args) => { nint count = args.Length > 0 ? args[0] : 0; return ((SelectRecordsetObject)self).GetRows(count); })
        .Method("Clone", (self, args) => Live(self, r => r.Clone()))
        .Method("Requery", (self, args) => { nint queryDef = args.Length > 0 ? args[0] : 0; return Live(self, r => r.Requery(queryDef)); })
        .Method("Close", (self, args) => Live(self, r => r.Close()))
        .Get("Collect", (self, args) => { nint item = args[0]; return Live(self, r => r.Collect(item)); })
        .Put("Collect", (self, args) => { nint item = args[0], value = args[^1]; return Live(self, r => r.SetCollect(item, value)); })
        // r-dao-1b/recordset-members-query-snapshot: saved UNION query snapshot (type 4) member inventory.
        .Get("CacheSize", (self, args) => Live(self, r => r.IsUnionSnapshot ? Int32(0) : CallResult.Fail(Failure.NotModelled("NotModelled.QueryRecordsetCacheSize", $"Recordset.CacheSize on type {r.RecordsetType} SELECT (not recorded)"))))
        .Get("CacheStart", (self, args) => Live(self, r => r.IsUnionSnapshot ? NullArray : CallResult.Fail(Failure.NotModelled("NotModelled.QueryRecordsetCacheStart", $"Recordset.CacheStart on type {r.RecordsetType} SELECT (not recorded)"))))
        .Get("Restartable", (self, args) => Live(self, r => Bool(r.RecordsetType != 1)))
        .Get("ValidationRule", (self, args) => Live(self, r => r.IsUnionSnapshot ? Text("") : CallResult.Fail(Failure.NotModelled("NotModelled.QueryRecordsetValidationRule", $"Recordset.ValidationRule on type {r.RecordsetType} SELECT (not recorded)"))))
        .Get("ValidationText", (self, args) => Live(self, r => r.IsUnionSnapshot ? Text("") : CallResult.Fail(Failure.NotModelled("NotModelled.QueryRecordsetValidationText", $"Recordset.ValidationText on type {r.RecordsetType} SELECT (not recorded)"))))
        .Get("Properties", (self, args) => Live(self, r => r.PropertiesCollection()))
        .Get("BatchCollisionCount", (self, args) => Live(self, r => r.UnionSnapshotNotSupported("BatchCollisionCount")))
        .Get("BatchCollisions", (self, args) => Live(self, r => r.UnionSnapshotNotSupported("BatchCollisions")))
        .Get("BatchSize", (self, args) => Live(self, r => r.UnionSnapshotNotSupported("BatchSize")))
        .Get("Connection", (self, args) => Live(self, r => r.UnionSnapshotNotSupported("Connection")))
        .Get("DateCreated", (self, args) => Live(self, r => r.UnionSnapshotNotSupported("DateCreated")))
        .Get("hStmt", (self, args) => Live(self, r => r.UnionSnapshotNotSupported("hStmt")))
        .Get("Index", (self, args) => Live(self, r => r.UnionSnapshotNotSupported("Index")))
        .Get("LastUpdated", (self, args) => Live(self, r => r.UnionSnapshotNotSupported("LastUpdated")))
        .Get("RecordStatus", (self, args) => Live(self, r => r.UnionSnapshotNotSupported("RecordStatus")))
        .Get("StillExecuting", (self, args) => Live(self, r => r.UnionSnapshotNotSupported("StillExecuting")))
        .Get("UpdateOptions", (self, args) => Live(self, r => r.UnionSnapshotNotSupported("UpdateOptions")));

    /// <summary>
    /// Collect(Item): the value of the column the index names, as Field.Value reads it; an index naming no column (3, -1,
    /// "T.N", Null, Empty) is 3265 from DAO.Fields without an IErrorInfo, names compare case-insensitively
    /// (r-def-cursor-dao/recordset-collect-member).
    /// </summary>
    private CallResult Collect(nint item) =>
        DaoChunkReader.TryResolveCollectOrdinal(item, FieldNames, out int i, out CallResult error)
            ? SelectFieldObject.ReadValue(this, i, fromCollect: true)
            : error;

    /// <summary>
    /// Collect(Item) = value (<c>r-def-cursor-dao/recordset-collect-member</c> calls 16, 21, 22, 35;
    /// <c>evidence/r-q92-ready-gate/dao-collect-put-table-and-select-accdb-mdb</c> 89b44ef035.a1):
    /// resolves the field first (missing name/ordinal fails 3265 from <c>DAO.Fields</c> without <c>IErrorInfo</c>);
    /// snapshot (4) fails 3027 from <c>DAO.Field</c> without <c>IErrorInfo</c>;
    /// when no edit is pending on an updatable dynaset (2), fails 3020 from <c>DAO.Field</c> without <c>IErrorInfo</c>;
    /// during a pending <c>Edit</c> or <c>AddNew</c> on a single-table SELECT dynaset, assigns the base column's edit
    /// buffer cell (over-length fails 3163 from <c>DAO.Field</c> without <c>IErrorInfo</c>).
    /// </summary>
    private CallResult SetCollect(nint item, nint value)
    {
        if (!DaoChunkReader.TryResolveCollectOrdinal(item, FieldNames, out int i, out CallResult indexError))
        {
            return indexError;
        }
        bool isReadOnly = RecordsetType is 4 or 8
            || DaoPositionController.IsForwardOnly(RecordsetType, _options)
            || IsKnownNonUpdatable;
        if (isReadOnly)
        {
            return DaoChunkReader.CollectPutFailure(MutationError.ReadOnly, "Cannot update. Database or object is read-only.");
        }
        if (RecordsetType != 2 || Database.ReadOnly || (_options & 4) != 0 || (_appendOnly && !HasPendingEdit))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetEdit",
                $"Collect put on a type {RecordsetType} query recordset (ReadOnly={Database.ReadOnly}, Options={_options}, AppendOnly={_appendOnly}; not recorded)"));
        }
        if (!HasPendingEdit && !_isSingleTableRowSelect)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetEdit",
                "Collect put without Edit on a non-single-table SELECT dynaset (not recorded)"));
        }
        ResultColumn rc = Cursor.Columns[i];
        bool isExpr = rc.Origin != ColumnOrigin.BaseColumn;
        ColumnDescriptor? col = null;
        EditFrame? frame = null;
        int sourceIndex = -1;
        if (!isExpr && rc.SourceColumn is { } sc)
        {
            EditFrame? sourceFrame = FrameForSourceIfEditing(sc.SourceIndex);
            bool allowedSource = _isSingleTableRowSelect
                ? sc.SourceIndex == 0
                : IsUpdatableInnerJoin && sc.SourceIndex is 0 or 1 && sourceFrame is { Mode: EditMode.Edit };
            if (allowedSource)
            {
                col = sc.Column;
                sourceIndex = sc.SourceIndex;
                frame = sourceFrame;
            }
            else if (HasPendingEdit)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.QueryRecordsetEditCollectPut",
                    $"Collect put on column {rc.Name} from source {sc.SourceIndex} while an edit is pending on a SELECT recordset (not recorded)"));
            }
        }
        else if (isExpr && HasPendingEdit)
        {
            if (_isSingleTableRowSelect && _frame is { Mode: EditMode.Edit })
            {
                frame = _frame;
            }
            else
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.QueryRecordsetEditCollectPut",
                    $"Collect put on expression column {rc.Name} outside single-table Edit on a SELECT recordset (not recorded)"));
            }
        }
        if (frame is null && !HasPendingEdit && Cursor.Updatable is null)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetEdit",
                "Collect put on this SELECT dynaset shape or state (not recorded)"));
        }
        return DaoChunkReader.AssignCollectColumn(
            frame,
            col,
            isExpressionColumn: isExpr,
            isReadOnlyRecordset: false,
            isTableType: false,
            value: value,
            lcid: SessionLocale.Lcid,
            dt2Mode: ExtendedDateTimeWriteMode.SqlUpdateOrDynaset,
            refusalPrefix: "NotModelled.QueryRecordsetEditCollectPutFailure",
            onExplicitAutoNumber: MarkExplicitAutoNumberInAddNew,
            onAssigned: (assignedCol, incoming) =>
            {
                if (sourceIndex >= 0)
                {
                    NoteJoinAssignment(sourceIndex, assignedCol, incoming);
                }
            });
    }

    private SelectFieldsObject? _fields;
    private PropertiesObject? _properties;
    private readonly CatalogEntry? _queryEntry;
    private RecordsetObject.RecordsetFamily? _parentFamily;
    private bool _parentRequeried;
    private CollectionNames? _fieldNames;
    private readonly PreboundSelectMetadata? _preboundMetadata;
    private Dictionary<string, (PropertyBlob? Blob, string? Failure)>? _tableBlobs;
    private readonly ExplicitFrame[] _openLevels;
    private PrivateOverlay? _openOverlay;
    private ImmutableArray<(ulong Page, ImageId Image)> _openOverlaySnapshot;
    private ulong _verifiedOverlayGeneration;
    private ReadView? _snapshotView;
    private bool _ownsSnapshotView;
    private PrivateOverlay? _snapshotOverlay;
    private IDisposable? _linkedSnapshotScope;
    private ulong _openPublishedSerial;
    private readonly bool _isSingleTableRowSelect;
    private readonly bool _hasOrderBy;
    private readonly bool _hasWhere;
    private readonly bool _dynamicOverlay;
    private sealed class LazySnapshotEpoch : IDisposable
    {
        public int StartOrdinal;
        public int EndOrdinal; // exclusive
        public ulong PublishedSerial;
        public ulong ExtentPages;
        public ReadView? View;
        public PrivateOverlay? ViewOverlay;
        public RowReader? Reader;

        public void Dispose()
        {
            Reader?.Dispose();
            Reader = null;
            ViewOverlay?.Dispose();
            ViewOverlay = null;
            View?.Dispose();
            View = null;
        }
    }

    private readonly bool _isMaterializedSnapshot;
    private readonly bool _isLazyUnorderedSnapshot;
    private readonly bool _canUseZeroCopyEpochSnapshot;
    private bool _isZeroCopyEpochSnapshot;
    private bool _isDeferredViewSnapshot;
    private ulong _deferredSnapshotExtentPages;
    private RowReader? _deferredSnapshotReader;
    private readonly int _fastScalarStandCol;
    private ComDatabaseSession _primarySession;
    private PageCache _primaryCache;
    private readonly bool _hasComplexColumn;
    private bool _canUseDirectBaseRead;
    private RowReader? _directBaseReader;
    private readonly ColumnDescriptor[]? _directBaseColumns;
    private int _directReaderOrdinal = -1;
    private List<LazySnapshotEpoch>? _snapshotEpochs;
    private int _snapshotCapturedCount;
    private int _lastIsolatedSnapshotOrdinal = -1;
    private RowId? _lastIsolatedSnapshotRowId;
    private List<(NativeVariant Value, SqlFailure? Failure)[]>? _snapshotRows;
    private string? _resolvedOverlayAfterCommit;
    private string? _committedOpenLevel;
    private string? _forwardOnlyResolved;
    private SelectAfterRollback _afterRollback;
    private bool _rolledBackBof;
    private bool _rolledBackEof;
    private bool _readsNullAfterAddNewRollback;
    private bool _pendingEditSurvivedCommit;
    private ulong? _externalEditLockPage;
    private int _externalEditLockRowSlot = -1;
    private bool _externalEditLockIsRowLevel;
    private int _pendingTxnEditLocks;

    internal IEnumerable<ulong> LocalSourceTableDefPages()
    {
        HashSet<ulong>? seen = null;
        foreach (SourceSlot src in Plan.Sources)
        {
            if (src.Table is { FirstPage: > 0 } table && !Database.Sql.IsLinkedTargetTable(table))
            {
                ulong page = table.FirstPage;
                if ((seen ??= []).Add(page))
                {
                    yield return page;
                }
            }
        }
    }

    private void ReleaseExternalEditLock(bool transferToTransaction = false)
    {
        if (_externalEditLockPage is ulong lockedPage)
        {
            int lockedRowSlot = _externalEditLockRowSlot;
            bool isRowLevel = _externalEditLockIsRowLevel;
            _externalEditLockPage = null;
            _externalEditLockRowSlot = -1;
            _externalEditLockIsRowLevel = false;
            if (transferToTransaction && Database.Workspace.Transactions.Depth > 0)
            {
                if (isRowLevel)
                {
                    Database.Workspace.TrackTxnExternalRowLock(Database.Session, lockedPage, lockedRowSlot);
                }
                else
                {
                    Database.Workspace.TrackTxnExternalPageLock(Database.Session, lockedPage);
                }
            }
            else if (isRowLevel)
            {
                Database.Session.ReleaseExternalRowLock(lockedPage, lockedRowSlot);
            }
            else
            {
                Database.Session.ReleaseExternalPageLock(lockedPage);
            }
        }
        if (_pendingTxnEditLocks > 0)
        {
            int count = _pendingTxnEditLocks;
            _pendingTxnEditLocks = 0;
            if (!transferToTransaction)
            {
                Database.Workspace.ReleaseTxnEditLocks(count);
            }
        }
    }

    private bool _lockEditsChangedDuringEdit;

    private void DiscardEditFrame()
    {
        _lockEditsChangedDuringEdit = false;
        _frame?.Discard();
        ReleaseExternalEditLock(transferToTransaction: false);
    }
    private ExplicitFrame? _editedInFrame;

    internal enum SelectAfterRollback
    {
        None,
        Invalid,
        LostCurrentAfterRollback,
    }

    internal SelectAfterRollback AfterRollbackState => _afterRollback;

    internal bool ReadsNullAfterAddNewRollback => _readsNullAfterAddNewRollback;

    internal void CollectPendingAddNewForRollback(List<SelectRecordsetObject> target)
    {
        if (!Closed
            && !_appendOnly
            && !IsAtBof
            && !IsAtEof
            && _isSingleTableRowSelect
            && RecordsetType == 2
            && _openLevels.Length == 0
            && _frame is { Mode: EditMode.AddNew })
        {
            target.Add(this);
        }
    }

    internal void MarkReadsNullAfterAddNewRollback()
    {
        if (!Closed && _afterRollback == SelectAfterRollback.None && NotRecordedAfterRollback is null)
        {
            _readsNullAfterAddNewRollback = true;
        }
    }
    private int _childRowToken;
    private int _childBookmarkEpoch;
    private ComplexChildEditStage? _complexChildStage;
    internal int ChildRowToken => _childRowToken;
    internal int ChildBookmarkEpoch => _childBookmarkEpoch;

    internal ComplexChildEditStage? CurrentComplexChildStage => _complexChildStage;

    internal ComplexChildEditStage GetOrCreateComplexChildStage() => _complexChildStage ??= new ComplexChildEditStage();

    private CallResult CommitComplexChildStageOnParentUpdate(out bool abortedTransactions)
    {
        abortedTransactions = false;
        if (_complexChildStage is { HasMutations: true } stage)
        {
            _complexChildStage = null;
            if (_openLevels.Length == 0 && Database.Workspace.Transactions.Depth > 0)
            {
                stage.Discard();
                Database.Workspace.AbortTransactionsForComplexParentUpdate(_selectFamily?.Root ?? this);
                abortedTransactions = true;
                return CallResult.Nothing;
            }
            return stage.FlushToStorage();
        }
        _complexChildStage?.Discard();
        _complexChildStage = null;
        return CallResult.Nothing;
    }

    private void DiscardComplexChildStage()
    {
        _complexChildStage?.Discard();
        _complexChildStage = null;
    }
    private readonly int _options;
    private readonly JoinKeys? _joinKeys;
    private readonly bool _isUpdatableJoin;
    private readonly int _distinctRowEditSource = -1;
    private readonly int _joinChildSource = -1;
    private bool _lostCurrentAfterWhereFailure;
    private bool _joinCurrentChildAbsent;
    private bool _joinAddNew;
    private bool _joinAddParentDirty;
    private bool _joinAddChildDirty;
    private HashSet<RowId>? _deletedJoinChildRows;
    private NativeVariant?[]? _initialParameterValues;
    private bool _pessimistic = true;
    private byte[]? _lastModifiedRow;
    private readonly bool _appendOnly;
    private readonly List<RowId>? _appendOnlyRows;
    private int _appendOnlyIndex = -1;
    private bool _appendOnlyBof = true;
    private bool _appendOnlyEof = true;
    private RowReader? _appendOnlyReader;
    private RowReader?[]? _joinAddReaders;
    private SelectKeysetState _keyset;
    private readonly UpdatableJoinMetadata? _joinMetadata;
    private bool _movedSinceOpen;
    private RowReader? _editReader;
    private RowReader? _seeChangesReader;
    private EditFrame? _frame;
    private HashSet<int>? _chunkAppendOrdinals;
    private EditFrame?[]? _joinFrames;
    private RowReader?[]? _joinReaders;
    private int _dirtyJoinSource = -1;
    private RowId? _seeChangesRow;
    private NativeValue[]? _seeChangesValues;
    private ulong _seeChangesSerial;
    private readonly DerivedSourceSpec? _derivedSpec;
    private readonly bool _isDerived;
    private readonly string _name;
    private string _filter = "";
    private string _sort = "";
    private bool _noMatch;
    private bool _findRetainedBof;
    private bool _findRetainedEof;
    private int _selectOrdinalValue;
    private int _maxVisitedOrdinal = -1;
    private int _selectOrdinal
    {
        get => _selectOrdinalValue;
        set
        {
            _selectOrdinalValue = value;
            _directReaderOrdinal = -1;
            if (value > _maxVisitedOrdinal && !IsOnAddedRow)
            {
                _maxVisitedOrdinal = value;
            }
        }
    }

    internal int CurrentSelectOrdinal => _selectOrdinal;
    private int _addedRowIndex = -1;
    private bool _addedRowEof;
    private bool _addedRowBof;
    private HashSet<RowId>? _deletedRows;
    private HashSet<int>? _deletedOrdinals;
    private int _deletedBaseCount;
    private bool _deletedCurrent;
    private int _deletedCursorOrdinal = -1;
    private int _deletedAddedRowIndex = -1;
    private bool _emptyAllDeleted;
    private bool _selectBeforeAndAfter;
    private List<(ColumnDescriptor Column, NativeVariant Value)>? _joinAddParentValues;
    private ExpressionEvaluator? _criteriaEvaluator;
    private bool _criteriaOwnsProgramHostFunctions;
    private string? _criteriaText;
    private ExpressionHostContext? _criteriaHostContext;
    private ExpressionSchema? _schema;
    private ExpressionContext? _context;
    private SelectCloneFamily? _selectFamily;
    private PlanRef? _planRef;
    private ISqlTempStore? _tempStore;
    private bool _familyPopulatedHere;
    private bool _rowZeroBookmarked;
    private bool _visitedIntermediateRow;
    private bool _lastRowViaDirectMoveLast;

    private sealed class SelectCloneFamily
    {
        public readonly SelectRecordsetObject Root;
        public readonly List<SelectRecordsetObject> Live = [];
        public bool FullyPopulated;
        public bool RowZeroBookmarked;

        public SelectCloneFamily(SelectRecordsetObject root)
        {
            Root = root;
            Live.Add(root);
        }
    }

    internal sealed class PlanRef
    {
        private int _count = 1;

        public void AddRef() => Interlocked.Increment(ref _count);

        public bool Release() => Interlocked.Decrement(ref _count) == 0;
    }

    /// <param name="plan">The bound statement, owned by this recordset with its cursor.</param>
    public SelectRecordsetObject(
        DatabaseObject database,
        BoundSelect plan,
        SelectCursor cursor,
        int recordsetType,
        bool singleTableRowSelect,
        bool hasOrderBy,
        ReadView? snapshotView = null,
        PrivateOverlay? snapshotOverlay = null,
        int options = 0,
        ulong openSequence = 0,
        JoinKeys? joinKeys = null,
        bool hasGroupBy = false,
        DerivedSourceSpec? derivedSpec = null,
        bool isDerived = false,
        string? name = null,
        bool pessimistic = true,
        CatalogEntry? queryEntry = null,
        object? selectFamily = null,
        object? planRef = null,
        IReadOnlyList<NativeVariant?>? initialParameterValues = null,
        bool fromTempQueryDef = false,
        bool hasFixedCrosstabPivotIn = false,
        IDisposable? linkedSnapshotScope = null,
        bool hasWhere = false,
        bool isRecordedMdbR109RecordCountShape = false,
        ISqlTempStore? tempStore = null,
        ColumnDescriptor[]? simpleBaseColumns = null,
        bool ownsSnapshotView = true,
        PreboundSelectMetadata? preboundMetadata = null) : base(Decl, Vtable, database.Engine, "DAO.Recordset", ConnectionPointHub.Empty)
    {
        Database = database;
        Plan = plan;
        Cursor = cursor;
        RecordsetType = recordsetType;
        _pessimistic = pessimistic;
        _queryEntry = queryEntry;
        _preboundMetadata = preboundMetadata;
        if (initialParameterValues is { Count: > 0 })
        {
            _initialParameterValues = new NativeVariant?[initialParameterValues.Count];
            for (int i = 0; i < initialParameterValues.Count; i++)
            {
                if (initialParameterValues[i] is { } pv)
                {
                    _initialParameterValues[i] = CopySnapshotVariant(pv);
                }
            }
        }
        _tempStore = tempStore;
        _options = options;
        _joinKeys = joinKeys;
        OpenSequence = openSequence;
        HasGroupBy = hasGroupBy;
        _derivedSpec = derivedSpec;
        _isDerived = isDerived;
        _name = name ?? "";
        _openLevels = database.Workspace.Transactions.Depth == 0 ? [] : [.. database.Workspace.Transactions.Frames];
        ComDatabaseSession primarySession = ResolvePrimarySessionDirect();
        _primarySession = primarySession;
        _primaryCache = primarySession.Cache;
        _openOverlay = database.Workspace.Transactions.OverlayOf(_primaryCache);
        _snapshotView = snapshotView;
        _ownsSnapshotView = ownsSnapshotView;
        _snapshotOverlay = snapshotOverlay;
        _linkedSnapshotScope = linkedSnapshotScope;
        _openPublishedSerial = !ownsSnapshotView && snapshotView is not null
            ? snapshotView.Serial
            : _primaryCache.PublishedSerial;
        _isSingleTableRowSelect = singleTableRowSelect;
        _hasOrderBy = hasOrderBy;
        _hasWhere = hasWhere;
        _ = isRecordedMdbR109RecordCountShape;
        _isMaterializedSnapshot = recordsetType == 4 && IsMaterializedPlan(plan);
        bool isSingleTableUnorderedExprSnapshot = !singleTableRowSelect
            && plan.Sources.Count == 1
            && plan.Sources[0].Table is not null
            && !plan.IsUnion
            && !plan.IsCrosstab
            && !hasGroupBy
            && !plan.Columns.Any(static c => c.Origin is ColumnOrigin.GroupKey or ColumnOrigin.Aggregate || c.IsScalarSubquery)
            && !plan.ChildSelects().Any()
            && plan.Predicate is SelectPredicate.All or SelectPredicate.DistinctRow
            && plan.Top is null;
        // r-q-expr-sql/bind-param-fresh-open call 41: a single-table unordered ACCDB snapshot projecting only
        // expressions (e.g. PARAMETERS pl Long; SELECT pl + 1 AS v FROM One) keeps its open-time row values across
        // subsequent catalog writes (QueryDef.SQL put) so MoveFirst succeeds.
        _isLazyUnorderedSnapshot = recordsetType == 4
            && (singleTableRowSelect || isSingleTableUnorderedExprSnapshot)
            && !hasOrderBy
            && !isDerived
            && !IsMdb
            && _openLevels.Length == 0
            && _openOverlay is null
            && !SelectRoute.ProjectsMemoOrOle(plan);
        FromTempQueryDef = fromTempQueryDef;
        HasFixedCrosstabPivotIn = hasFixedCrosstabPivotIn;
        bool allSimpleBase = simpleBaseColumns is not null
            ? simpleBaseColumns.Length == cursor.Columns.Count && simpleBaseColumns.Length > 0
            : AllSimpleBaseColumns(cursor.Columns, database.Format.Payload);
        _hasComplexColumn = !allSimpleBase && HasAnyComplexColumn(cursor.Columns);
        _directBaseColumns = simpleBaseColumns;
        _directBaseReader = singleTableRowSelect ? ((IExpressionRow)cursor).Source(0) as RowReader : null;
        _canUseDirectBaseRead = singleTableRowSelect
            && allSimpleBase
            && _directBaseReader is not null
            && !database.Sql.HasLinkedTargetSessions;
        _isDeferredViewSnapshot = snapshotView is not null
            && snapshotOverlay is null
            && _canUseDirectBaseRead;
        _deferredSnapshotExtentPages = _isDeferredViewSnapshot
            ? Math.Max(primarySession.PageCount, _primaryCache.KnownExtentPages)
            : 0;
        _canUseZeroCopyEpochSnapshot = _isLazyUnorderedSnapshot
            && singleTableRowSelect
            && plan.Sources.Count == 1
            && plan.Sources[0].Table is not null
            && allSimpleBase;
        _isZeroCopyEpochSnapshot = _canUseZeroCopyEpochSnapshot;
        _fastScalarStandCol = preboundMetadata is not null && cursor.Columns.Count == plan.Columns.Count
            ? preboundMetadata.FastScalarStandCol
            : FindZeroAllocStandColumn(cursor.Columns);
        _snapshotEpochs = _isZeroCopyEpochSnapshot ? [] : null;
        _snapshotRows = _isLazyUnorderedSnapshot && !_isZeroCopyEpochSnapshot ? [] : null;
        bool candidateJoin = !singleTableRowSelect
            && recordsetType == 2
            && joinKeys is not null
            && plan.Sources.Count == 2
            && plan.Sources[0].Table is not null
            && plan.Sources[1].Table is not null
            && cursor.Updatable == true;
        if (candidateJoin && joinKeys is { } jk)
        {
            TableDefinition t0 = plan.Sources[0].Table!;
            TableDefinition t1 = plan.Sources[1].Table!;
            ColumnDescriptor? c0 = t0.Columns.FirstOrDefault(c => string.Equals(c.Name, jk.LeftColumn, StringComparison.OrdinalIgnoreCase));
            ColumnDescriptor? c1 = t1.Columns.FirstOrDefault(c => string.Equals(c.Name, jk.RightColumn, StringComparison.OrdinalIgnoreCase));
            string? parentUniqueIndexName = c0 is null ? null : FindSingleColumnUniqueIndexName(t0, c0);
            bool leftUnique = parentUniqueIndexName is not null;
            bool rightUnique = c1 is not null && HasSingleColumnUniqueIndex(t1, c1);
            // evidence/r-q54-excl-ddl-ix-cmd/join-dynaset-edit-accdb, -mdb: only 1-to-many
            // (left unique parent -> right non-unique child) is recorded for plain joins;
            // evidence/r-sql-2-3/dr-updatable (#5-#16): keyless single-source-contributing INNER JOIN DISTINCTROW
            // edits/deletes its sole contributing base source.
            if (plan.Predicate == SelectPredicate.All && leftUnique && !rightUnique)
            {
                _isUpdatableJoin = true;
                _joinChildSource = 1;
                _joinMetadata = new UpdatableJoinMetadata(c0!, c1!, parentUniqueIndexName!);
            }
            else if (plan.Predicate == SelectPredicate.DistinctRow
                && jk.Kind == JoinKind.Inner
                && !leftUnique
                && !rightUnique
                && !IsMdb
                && options == 0
                && !database.InheritedWritable
                && _openLevels.Length == 0
                && database.Workspace.Transactions.Depth == 0
                && TrySingleContributingBaseSource(cursor.Columns, out int soleSource))
            {
                _distinctRowEditSource = soleSource;
            }
        }
        _dynamicOverlay = recordsetType == 2 && singleTableRowSelect;
        _appendOnly = recordsetType == 2 && RecordsetOptions.IsAppendOnly(options);
        _appendOnlyRows = _appendOnly ? [] : null;
        _selectOrdinal = cursor.Bof || cursor.Eof ? -1 : 0;
        if (recordsetType == 4 && _openOverlay is { } openOverlay)
        {
            (_verifiedOverlayGeneration, _openOverlaySnapshot) = openOverlay.SnapshotPageImages();
        }
        database.AddRef(); // a recordset keeps its Database object alive
        CaptureNewlyPopulatedSnapshotRows(_selectOrdinal);
        CaptureSeeChangesRow(invalidateChild: false);
        // Gate 4 m-1: attach clone-family & shared PlanRef ownership only once construction has succeeded.
        if (selectFamily is SelectCloneFamily family)
        {
            _selectFamily = family;
            family.Live.Add(this);
        }
        if (planRef is PlanRef sharedPlan)
        {
            _planRef = sharedPlan;
            sharedPlan.AddRef();
        }
    }

    public ulong OpenSequence { get; }

    public string RecordsetName => _name;

    internal bool HasGroupBy { get; }

    internal bool FromTempQueryDef { get; }

    internal bool HasFixedCrosstabPivotIn { get; }

    internal bool IsInvalidatedByRollback => !Closed && _afterRollback == SelectAfterRollback.Invalid;

    internal bool IsAppendOnly => _appendOnly;

    internal bool IsOnAddedRow => _addedRowIndex >= 0 && _keyset.IsLiveSlot(_addedRowIndex);

    internal bool IsOnDeletedRow => _deletedCurrent;

    internal CallResult ReadAppendOnlyField(int ordinal, bool fromCollect) =>
        ReadRowIdField(_appendOnlyRows is not null && _appendOnlyIndex >= 0 && _appendOnlyIndex < _appendOnlyRows.Count ? _appendOnlyRows[_appendOnlyIndex] : null, ordinal, fromCollect);

    internal CallResult ReadAddedRowField(int ordinal, bool fromCollect)
    {
        if (_isUpdatableJoin)
        {
            return ReadAddedJoinField(ordinal, fromCollect);
        }
        return ReadRowIdField(_keyset.SlotAt(_addedRowIndex)?.Primary, ordinal, fromCollect);
    }

    private CallResult ReadAddedJoinField(int ordinal, bool fromCollect)
    {
        if (fromCollect)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.QueryRecordsetAppendOnlyCollect", "Recordset.Collect on an appended SELECT recordset row (not recorded)"));
        }
        if (Cursor.Columns[ordinal] is not { Origin: ColumnOrigin.BaseColumn, SourceColumn: { SourceIndex: 0 or 1 } sc }
            || Plan.Sources[sc.SourceIndex].Table is not { } table
            || _keyset.SlotAt(_addedRowIndex) is not { } slot)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.QueryRecordsetAppendOnlyRead", $"Field.Value of column {Cursor.Columns[ordinal].Name} on an appended joined SELECT recordset row (not recorded)"));
        }
        RowId? rowId = sc.SourceIndex == 0 ? slot.Primary : slot.Secondary;
        if (rowId is not { } row)
        {
            return CallResult.Of(OwnedVariant.Null());
        }
        ComDatabaseSession srcSession = SessionOfSource(sc.SourceIndex, out _);
        ulong extent = PageAllocator.ExtentOf(srcSession.Cache, srcSession.PageCount, Database.Workspace.Transactions.OverlayOf(srcSession.Cache));
        _joinAddReaders ??= new RowReader?[2];
        _joinAddReaders[sc.SourceIndex] ??= RowReader.Open(new PageSource(srcSession.Cache, Database.Workspace.Transactions), srcSession.Format, table, extent, out _);
        if (_joinAddReaders[sc.SourceIndex] is not { } reader)
        {
            return CallResult.Fail(Failure.NotImplemented("Field.Value on an appended joined SELECT recordset row when the table reader could not be opened"));
        }
        reader.Position(row);
        return DaoChunkReader.ReadRowIdColumn(reader, sc.Column, fromCollect);
    }

    private CallResult ReadRowIdField(RowId? rowId, int ordinal, bool fromCollect)
    {
        if (!_isSingleTableRowSelect || Plan.Sources[0].Table is not { } table)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.QueryRecordsetAppendOnlyRead", "Field.Value on a non-single-table appended SELECT recordset row (not recorded)"));
        }
        if (Cursor.Columns[ordinal] is not { Origin: ColumnOrigin.BaseColumn, SourceColumn: { SourceIndex: 0 } sc })
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.QueryRecordsetAppendOnlyNonBaseColumn", $"Field.Value of non-base column {Cursor.Columns[ordinal].Name} on an appended SELECT recordset row (not recorded)"));
        }
        if (rowId is not { } row)
        {
            return DaoChunkReader.ReadFailure(3021, DaoErrors.NoCurrentRecord, fromCollect);
        }
        ComDatabaseSession primarySession = PrimarySession;
        ulong extent = PageAllocator.ExtentOf(primarySession.Cache, primarySession.PageCount, Database.Workspace.Transactions.OverlayOf(primarySession.Cache));
        _appendOnlyReader ??= RowReader.Open(new PageSource(primarySession.Cache, Database.Workspace.Transactions), primarySession.Format, table, extent, out _);
        if (_appendOnlyReader is not { } reader)
        {
            return CallResult.Fail(Failure.NotImplemented("Field.Value on an appended SELECT recordset row when the table reader could not be opened"));
        }
        reader.Position(row);
        return DaoChunkReader.ReadRowIdColumn(reader, sc.Column, fromCollect);
    }

    internal bool IsSingleTableRowSelect => _isSingleTableRowSelect;

    internal bool IsUpdatableJoin => _isUpdatableJoin;

    internal int DistinctRowEditSource => _distinctRowEditSource;

    internal bool LostCurrentAfterWhereFailure => _lostCurrentAfterWhereFailure;

    private static bool TrySingleContributingBaseSource(IReadOnlyList<ResultColumn> columns, out int sourceIndex)
    {
        sourceIndex = -1;
        if (columns.Count == 0)
        {
            return false;
        }
        for (int i = 0; i < columns.Count; i++)
        {
            if (columns[i] is not { Origin: ColumnOrigin.BaseColumn, SourceColumn: { SourceIndex: 0 or 1 } sc })
            {
                return false;
            }
            if (sourceIndex < 0)
            {
                sourceIndex = sc.SourceIndex;
            }
            else if (sourceIndex != sc.SourceIndex)
            {
                return false;
            }
        }
        return sourceIndex >= 0;
    }

    internal int Options => _options;

    /// <summary>Set when opening a writable dynaset against a peer session's <c>dbDenyWrite</c> lock downgrades it to read-only (<c>Edit</c> fails <c>3027</c>; <c>evidence/r-q100-ready-gate/lock-xproc-pessimistic-page-vs-row-and-timeout-accdb-mdb</c> b:75-76, b:212-213).</summary>
    internal bool ReadOnlyByExternalDenyWrite { get; set; }

    internal bool IsKnownNonUpdatable =>
        Database.ReadOnly
        || ReadOnlyByExternalDenyWrite
        || !RecordsetOptions.Updatable(RecordsetType, _options, readOnlyDatabase: false)
        || Cursor.Updatable == false
        || string.Equals(Cursor.UpdatableOpen, "NotModelled.QueryUpdatable.UngroupedAggregate", StringComparison.Ordinal);

    internal bool HasPendingEditMode =>
        _frame is { Mode: EditMode.Edit }
        || (_joinFrames is { } jf && ((jf[0]?.Mode ?? EditMode.None) == EditMode.Edit || (jf[1]?.Mode ?? EditMode.None) == EditMode.Edit));

    internal bool IsAtEof => _appendOnly ? _appendOnlyEof
        : _deletedCurrent ? false
        : _emptyAllDeleted || _selectBeforeAndAfter ? true
        : _addedRowBof ? false
        : _keyset.HasLiveAddedRows ? (IsOnAddedRow ? false : (_addedRowEof || (Cursor.Eof && _addedRowIndex < 0)))
        : (_addedRowEof || Cursor.Eof);

    internal bool IsAtBof => _appendOnly ? _appendOnlyBof
        : _deletedCurrent ? false
        : _emptyAllDeleted || _selectBeforeAndAfter ? true
        : IsOnAddedRow ? false
        : _addedRowEof ? false
        : (_addedRowBof || Cursor.Bof);

    internal bool AllowsOtherWorkspaceRollback(ulong frameBeginSeq) =>
        !Closed
        && _isSingleTableRowSelect
        && RecordsetType is 2 or 4
        && _openLevels.Length == 0
        && OpenSequence < frameBeginSeq
        && !HasPendingEdit;

    public bool DeniesWrite(string table) => !Closed && (_options & 1) != 0 && ReferencesTable(table);

    public bool DeniesRead(string table) => !Closed && RecordsetType == 1 && (_options & 2) != 0 && ReferencesTable(table);

    private bool ReferencesTable(string table)
    {
        foreach (SourceSlot source in Plan.Sources)
        {
            if (string.Equals(source.TableName, table, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Set when a Rollback ended a level this recordset was opened inside: no record shows a query recordset there
    /// (TXN-CLOSE records table-type and dynaset recordsets of a table), so every member but Close is named. A Rollback of
    /// a level begun after the open is recorded for single-table SELECT dynasets and snapshots
    /// (r-txn-1b/rs-position-after-rollback, r-txn-1b/rs-types-after-rollback): both stay valid and read committed pages.
    /// </summary>
    public string? NotRecordedAfterRollback { get; private set; }

    /// <summary>
    /// A SELECT dynaset or snapshot locks the tables it reads against DDL (r-def-cat-txn/cat-drop-table-held-recordset,
    /// r-def-cursor-dao/err-drop-missing-index-column: 3211); a forward-only one is not recorded (<see cref="TableHold"/>).
    /// </summary>
    public TableHold Holds(string table) => !Plan.Sources.Any(s => string.Equals(s.TableName, table, StringComparison.OrdinalIgnoreCase)) ? TableHold.None
        : RecordsetType is 2 or 4 ? TableHold.Locked
        : TableHold.ForwardOnly;

    public bool HoldsLinkedTarget(ComDatabaseSession targetSession, string sourceTableName) =>
        !Closed
        && RecordsetType == 2
        && Database.AnyLinkedSourceTargets(Plan.Sources.Select(static s => s.TableName), targetSession, sourceTableName);

    public void RolledBack(ExplicitFrame level, bool outermost)
    {
        if (Closed)
        {
            return;
        }
        _dirtyJoinSource = -1;
        _editReader?.Position(null);
        DiscardJoinReaders();
        if (outermost)
        {
            DiscardEditFrame();
            _pendingEditSurvivedCommit = false;
            DiscardComplexChildStage();
        }
        // W-08 / R-TXN-1 (evidence/r-def-cat-txn/txn-close-original-recordset-while-clone-holds-level 376ee07e15.a1
        // calls 11-14, 18-19, 31-32): discard appended keyset slots inserted inside the rolled-back level so a
        // surviving clone/dynaset does not count or point to rows from the discarded transaction overlay.
        int rolledBackAddedSlots = _keyset.RollbackFrame(level);
        if (rolledBackAddedSlots > 0)
        {
            if (_addedRowIndex >= _keyset.SlotCount)
            {
                _addedRowIndex = -1;
            }
            if (!_keyset.HasLiveAddedRows)
            {
                _addedRowEof = false;
                _addedRowBof = false;
                SyncEmptyAllDeleted();
            }
            if (_lastModifiedRow is not null
                && KeysetBookmark.Decode(_lastModifiedRow, KeysetBookmark.FirstBase) is int lmOrdinal
                && lmOrdinal >= Cursor.RecordCount + _keyset.SlotCount)
            {
                _lastModifiedRow = null;
            }
        }
        bool hadEditedInFrame = ReferenceEquals(_editedInFrame, level);
        if (outermost || hadEditedInFrame)
        {
            _editedInFrame = null;
        }
        if (Array.IndexOf(_openLevels, level) >= 0)
        {
            if (outermost
                && _openLevels.Length == 1
                && NotRecordedAfterRollback is null
                && !IsMdb
                && _isSingleTableRowSelect
                && RecordsetType is 2 or 4)
            {
                // r-txn-1/pending-edit-across-rollback (#21-#34), r-txn-1b/rs-types-after-rollback (ks, kd #110-#259),
                // r-txn-1b/temp-querydef-recordset-rollback (rq #18-#25): single-table ACCDB SELECT dynaset or
                // snapshot opened inside a rolled-back depth-1 level becomes Invalid (EditMode 0, preserved BOF/EOF,
                // Fields Count/Item succeed with Field.Value 3420 + IErrorInfo, Update 3020 on dynaset,
                // RecordCount/AbsolutePosition/Bookmark/Move(0)/MoveFirst/Requery 3420, Close succeeds).
                _afterRollback = SelectAfterRollback.Invalid;
                _rolledBackBof = IsAtBof;
                _rolledBackEof = IsAtEof;
                _lastModifiedRow = null;
            }
            else
            {
                _afterRollback = SelectAfterRollback.None;
                NotRecordedAfterRollback ??= $"a query recordset opened inside a level ({level.Level}) that was rolled back, not recorded (TXN-CLOSE)";
            }
        }
        else if (outermost
            && !IsMdb
            && _isSingleTableRowSelect
            && RecordsetType == 2
            && _openLevels.Length == 0
            && hadEditedInFrame
            && rolledBackAddedSlots > 0)
        {
            // r-txn-1b/rs-lastmodified-across-rollback (#51-#73): pre-transaction single-table ACCDB SELECT dynaset
            // after in-transaction Edit+Update and AddNew+Update followed by Rollback clears LastModified to a null
            // SAFEARRAY and loses its current record (BOF/EOF False, RecordCount 1, AbsolutePosition -1,
            // Bookmark/Move(0) 3021 without IErrorInfo, Fields Count/Item succeed with Field.Value 3021 + IErrorInfo).
            _afterRollback = SelectAfterRollback.LostCurrentAfterRollback;
            _lastModifiedRow = null;
        }
        else if (RecordsetType == 8)
        {
            _forwardOnlyResolved ??= $"a forward-only SELECT recordset across a rolled-back level ({level.Level}) (not recorded)";
        }
    }

    public void Committed(ExplicitFrame level, bool outermost, bool hadOverlay)
    {
        if (Closed)
        {
            return;
        }
        if (outermost)
        {
            _editedInFrame = null;
        }
        ExplicitFrame? parentFrame = outermost || Database.Workspace.Transactions.Depth == 0
            ? null
            : Database.Workspace.Transactions.Frames[^1];
        _keyset.PromoteFrame(level, parentFrame);
        if (Array.IndexOf(_openLevels, level) >= 0)
        {
            if (_openOverlay is not null || hadOverlay)
            {
                _resolvedOverlayAfterCommit ??= $"a SELECT recordset opened inside a level ({level.Level}) whose overlay was committed (not recorded)";
            }
            else if (outermost
                && _openLevels.Length == 1
                && _committedOpenLevel is null
                && _resolvedOverlayAfterCommit is null
                && !IsMdb
                && _isSingleTableRowSelect
                && RecordsetType == 2
                && _frame is { Mode: EditMode.Edit })
            {
                // r-txn-1b/rs-pending-edit-across-commit (#21-#34): a single-table ACCDB SELECT dynaset opened inside
                // a depth-1 transaction with a pending Edit keeps EditMode = 1 across CommitTrans, succeeds on Update
                // at depth 0, and stays valid for subsequent reads.
                _pendingEditSurvivedCommit = true;
            }
            else
            {
                _committedOpenLevel ??= $"a SELECT recordset opened inside a level ({level.Level}) that was committed (not recorded)";
            }
        }
        else if (RecordsetType == 8 && hadOverlay)
        {
            _forwardOnlyResolved ??= $"a forward-only SELECT recordset across a committed level ({level.Level}) with an overlay (not recorded)";
        }
    }

    protected override Operation? Find(MemberDecl member)
    {
        if (!Closed && _afterRollback == SelectAfterRollback.Invalid)
        {
            return InvalidAfterRollbackOperations.Find(member) ?? AfterRollbackNamedOperation(member);
        }
        if (!Closed && _afterRollback == SelectAfterRollback.LostCurrentAfterRollback)
        {
            return LostCurrentAfterRollbackOperations.Find(member) ?? AfterRollbackNamedOperation(member);
        }
        return !Closed && member.Name != "Close" && TransactionRefusal(member.Name, prefix: "Recordset.") is { } refused
            ? ConstantResult(refused)
            : base.Find(member);
    }

    private static Operation ConstantResult(CallResult refused) => (_, _) => refused;

    private Operation AfterRollbackNamedOperation(MemberDecl member) =>
        (self, args) => ((SelectRecordsetObject)self).AfterRollbackNamed($"Recordset.{member.Name}");

    internal CallResult AfterRollbackNamed(string member) => CallResult.Fail(Failure.NotModelled(
        "NotModelled.Txn.RecordsetAfterRollback",
        $"{member} on a SELECT recordset after Rollback ({_afterRollback}) is not recorded (TXN-CLOSE)"));

    /// <summary>
    /// Single-table ACCDB SELECT dynaset or snapshot opened inside a rolled-back depth-1 level
    /// (r-txn-1/pending-edit-across-rollback, r-txn-1b/rs-types-after-rollback ks/kd,
    /// r-txn-1b/temp-querydef-recordset-rollback rq).
    /// </summary>
    private static readonly OperationTable InvalidAfterRollbackOperations = new OperationTable(Decl)
        .Get("EditMode", (self, args) => Int16(0))
        .Get("BOF", (self, args) => Bool(((SelectRecordsetObject)self)._rolledBackBof))
        .Get("EOF", (self, args) => Bool(((SelectRecordsetObject)self)._rolledBackEof))
        .Get("RecordCount", (self, args) => ((SelectRecordsetObject)self).Fail(3420, DaoErrors.ObjectInvalid))
        .Get("AbsolutePosition", (self, args) => ((SelectRecordsetObject)self).Fail(3420, DaoErrors.ObjectInvalid))
        .Get("Bookmark", (self, args) => ((SelectRecordsetObject)self).Fail(3420, DaoErrors.ObjectInvalid))
        .Get("Fields", (self, args) => Live(self, r => r.FieldsCollectionResult()))
        .Method("MoveFirst", (self, args) => ((SelectRecordsetObject)self) is { RecordsetType: 2 } r
            ? r.Fail(3420, DaoErrors.ObjectInvalid)
            : ((SelectRecordsetObject)self).AfterRollbackNamed("Recordset.MoveFirst"))
        .Method("Move", (self, args) => Args.Int32(args[0], omitted: null) == 0 && (args.Length < 2 || args[1] == 0 || TypedCall.IsMissing(Args.Cell(args[1])))
            ? ((SelectRecordsetObject)self).Fail(3420, DaoErrors.ObjectInvalid)
            : ((SelectRecordsetObject)self).AfterRollbackNamed("Recordset.Move"))
        .Method("Requery", (self, args) => args.Length == 0 || args[0] == 0 || TypedCall.IsMissing(Args.Cell(args[0]))
            ? ((SelectRecordsetObject)self).Fail(3420, DaoErrors.ObjectInvalid)
            : ((SelectRecordsetObject)self).AfterRollbackNamed("Recordset.Requery"))
        .Method("Update", (self, args) => ((SelectRecordsetObject)self) is { RecordsetType: 2 } r
            ? r.Fail(3020, "Update or CancelUpdate without AddNew or Edit.")
            : ((SelectRecordsetObject)self).AfterRollbackNamed("Recordset.Update"))
        .Method("Close", (self, args) => Live(self, r => r.Close()));

    /// <summary>
    /// Pre-transaction single-table ACCDB SELECT dynaset after in-transaction Edit+Update and AddNew+Update
    /// rolled back at depth 1 (r-txn-1b/rs-lastmodified-across-rollback #51-#73).
    /// </summary>
    private static readonly OperationTable LostCurrentAfterRollbackOperations = new OperationTable(Decl)
        .Get("LastModified", (self, args) => NullArray)
        .Get("EditMode", (self, args) => Int16(0))
        .Get("BOF", (self, args) => Bool(false))
        .Get("EOF", (self, args) => Bool(false))
        .Get("RecordCount", (self, args) => Int32(1))
        .Get("AbsolutePosition", (self, args) => Int32(-1))
        .Get("Bookmark", (self, args) => ((SelectRecordsetObject)self).Fail(3021, DaoErrors.NoCurrentRecord))
        .Get("Fields", (self, args) => Live(self, r => r.FieldsCollectionResult()))
        .Method("Move", (self, args) => Args.Int32(args[0], omitted: null) == 0 && (args.Length < 2 || args[1] == 0 || TypedCall.IsMissing(Args.Cell(args[1])))
            ? ((SelectRecordsetObject)self).Fail(3021, DaoErrors.NoCurrentRecord)
            : ((SelectRecordsetObject)self).AfterRollbackNamed("Recordset.Move"))
        .Method("Close", (self, args) => Live(self, r => r.Close()));

    /// <summary>
    /// Named refusal for any transaction or overlay state not backed by a retained record (tasks dqtr, zdh5).
    /// <list type="bullet">
    /// <item>Allowed — single-table SELECT dynaset (type 2) opened at depth 0: reads own Workspace's overlay during a
    /// depth-1 level (r-txn-1b/rs-position-after-rollback, r-txn-1b/rs-types-after-rollback, r-def-cursor-dao/edit-under-commit)
    /// and committed pages after Rollback (r-txn-1b/rs-position-after-rollback, r-txn-1b/rs-types-after-rollback) or
    /// CommitTrans (r-def-cursor-dao/edit-under-commit, r-fix-cursor-dao/edit-under-commit-second-workspace,
    /// r-txn-1/local-visibility, r-txn-1b/ws2-reader-own-level-before-other-commit).</item>
    /// <item>Allowed — single-table SELECT dynaset (type 2) opened inside a depth-1 level while that level stays active:
    /// reads an overlay created after open (r-txn-1b/temp-querydef-recordset-rollback) or already present at open
    /// (r-txn-1b/rs-types-after-rollback kd, r-def-cursor-dao/edit-under-commit ro,
    /// r-fix-cursor-dao/edit-under-commit-second-workspace ro).</item>
    /// <item>Allowed — single-table ORDER BY ACCDB SELECT snapshot (type 4) opened at depth 0 with no Memo or OLE
    /// projected columns: keeps a registered <see cref="ReadView"/> of open-time committed pages across later publishes
    /// as well as own Workspace's uncommitted overlay and Rollback (docs/work/qualified.md R-CURSOR-1 CUR-POP;
    /// r-q-cursor-dao/pop-snapshot-change-after-open, -after-movelast, -after-first-move,
    /// r-q2-cursor-dao/pop-snapshot-orderby-small, r-txn-1b/rs-types-after-rollback bs,
    /// r-def-cursor-dao/delete-by-other-cursor-current-row rs, r-txn-1b/ws2-reader-after-other-rollback rss).</item>
    /// <item>Allowed — SELECT snapshot (type 4) opened inside a depth-1 level over an existing overlay: reads that
    /// overlay while unchanged (r-txn-1b/rs-types-after-rollback ks).</item>
    /// <item>Refused by name — opened inside a rolled-back level (<c>NotModelled.Txn.RecordsetAfterRollback</c>); opened
    /// inside a committed level (<c>NotModelled.Edit.ResolvedOverlay</c> / <c>NotModelled.Txn.SelectAfterCommit</c>);
    /// forward-only across any overlay or transaction resolution (<c>NotModelled.Edit.ForwardOnlySelectOverlay</c> /
    /// <c>NotModelled.Edit.ResolvedOverlay</c>); dynaset reading an overlay at nested depth &gt;= 2
    /// (<c>NotModelled.Edit.NestedSelectOverlay</c>); non-single-table dynaset across an overlay
    /// (<c>NotModelled.Edit.ComplexSelectOverlay</c>); snapshot over a mutated overlay
    /// (<c>NotModelled.Edit.SnapshotOverlayMutated</c>); unordered, MDB, Memo/OLE-projecting or non-single-table
    /// row-backed snapshot after a committed write to the Database (<c>NotModelled.Edit.SnapshotAfterPublish</c>;
    /// r-q2-cursor-dao/pop-snapshot-select-noorder-big); unpublished changes outside this Database's PageCache
    /// (<c>NotModelled.Edit.UnpublishedRows</c>).</item>
    /// </list>
    /// </summary>
    internal CallResult? TransactionRefusal(string member, string? prefix = null)
    {
        if (_afterRollback != SelectAfterRollback.None)
        {
            return AfterRollbackNamed(FormatMemberName(prefix, member));
        }
        if (NotRecordedAfterRollback is { } rollbackWhy)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.Txn.RecordsetAfterRollback", $"{FormatMemberName(prefix, member)}: {rollbackWhy}"));
        }
        bool allowUpdateAfterCommit = (prefix is null ? member == "Recordset.Update" : prefix == "Recordset." && member == "Update")
            && HasPendingEditMode
            && !IsMdb
            && _isSingleTableRowSelect
            && RecordsetType == 2
            && Database.Workspace.Transactions.Depth == 0;
        if (_resolvedOverlayAfterCommit is { } commitOverlayWhy && !allowUpdateAfterCommit)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.Edit.ResolvedOverlay", $"{FormatMemberName(prefix, member)}: {commitOverlayWhy}"));
        }
        if (_committedOpenLevel is { } commitLevelWhy && !allowUpdateAfterCommit)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.Txn.SelectAfterCommit", $"{FormatMemberName(prefix, member)}: {commitLevelWhy}"));
        }
        ComDatabaseSession primarySession = PrimarySession;
        PrivateOverlay? currentOverlay = Database.Workspace.Transactions.OverlayOf(primarySession.Cache);
        if (RecordsetType == 8)
        {
            if (_openOverlay is not null && !ReferenceEquals(_openOverlay, currentOverlay))
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.Edit.ResolvedOverlay", $"{FormatMemberName(prefix, member)}: a forward-only SELECT recordset opened over its Workspace's overlay of a level that has ended (not recorded)"));
            }
            if (_forwardOnlyResolved is { } foWhy)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.Edit.ForwardOnlySelectOverlay", $"{FormatMemberName(prefix, member)}: {foWhy}"));
            }
            if (currentOverlay is not null && !ReferenceEquals(_openOverlay, currentOverlay))
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.Edit.ForwardOnlySelectOverlay", $"{FormatMemberName(prefix, member)}: a forward-only SELECT recordset while its Workspace has an active overlay (not recorded)"));
            }
            // evidence/r-fix-cat-txn/txn-view-readers-late (e1bba430ef.a1 calls b:91-95, b:109, b:161-165, b:215-219, b:233):
            // after an external committed write advances PublishedSerial, a depth-0 writable ACCDB single-table ORDER BY
            // ForwardOnly SELECT with a frozen ReadView answers Move(0), Fields/Field.Value (pre-commit view),
            // Transactions (False), and Requery (refreshes cursor and _openPublishedSerial).
            bool allowForwardOnlyPostPublish = IsRecordedForwardOnlyTxnReader
                && _snapshotView is not null
                && (prefix is null
                    ? member is "Recordset.Requery" or "Recordset.Transactions" or "Fields" or "Field" or "Field.Value"
                    : prefix == "Recordset." && member is "Requery" or "Transactions" or "Move" or "Fields");
            if (primarySession.Cache.PublishedSerial != _openPublishedSerial && !allowForwardOnlyPostPublish)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.Edit.ForwardOnlySelectOverlay", $"{FormatMemberName(prefix, member)}: a forward-only SELECT recordset after a committed write to its Database (not recorded)"));
            }
        }
        if (!_dynamicOverlay && _openOverlay is not null && !ReferenceEquals(_openOverlay, currentOverlay))
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.Edit.ResolvedOverlay", $"{FormatMemberName(prefix, member)}: the query recordset was opened over its Workspace's overlay of a level that has ended"));
        }
        if (_dynamicOverlay && currentOverlay is not null && (Database.Workspace.Transactions.Depth > 2 || _openLevels.Length >= 2))
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.Edit.NestedSelectOverlay", $"{FormatMemberName(prefix, member)}: a SELECT dynaset reading an overlay at nested transaction depth {Database.Workspace.Transactions.Depth} (not recorded)"));
        }
        if (RecordsetType == 2
            && !_dynamicOverlay
            && !(_isUpdatableJoin && _openLevels.Length == 1 && Database.Workspace.Transactions.Depth == 1)
            && currentOverlay is not null
            && !ReferenceEquals(_openOverlay, currentOverlay))
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.Edit.ComplexSelectOverlay", $"{FormatMemberName(prefix, member)}: a multi-table, grouped, distinct, top, derived or union SELECT dynaset while its Workspace has an overlay created after open (not recorded)"));
        }
        if (RecordsetType == 4)
        {
            if (_openOverlay is not null && OverlayMutatedSinceOpen())
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.Edit.SnapshotOverlayMutated", $"{FormatMemberName(prefix, member)}: a SELECT snapshot opened over an overlay that was modified after open (not recorded)"));
            }
            if (_isLazyUnorderedSnapshot && currentOverlay is not null)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.Edit.SnapshotAfterPublish", $"{FormatMemberName(prefix, member)}: an unordered SELECT snapshot while its Workspace has an active overlay (not recorded)"));
            }
            if (!_isMaterializedSnapshot && _snapshotView is null && !_isLazyUnorderedSnapshot && primarySession.Cache.PublishedSerial != _openPublishedSerial)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.Edit.SnapshotAfterPublish", $"{FormatMemberName(prefix, member)}: a row-backed SELECT snapshot after a write was published to its Database (not recorded)"));
            }
        }
        if (Plan.Sources.Count > 0 && Database.Engine.Changes.HasAnyPotentialUnpublished(Database.Workspace.Transactions))
        {
            SourceCacheEntry[] cache = EnsureSourceCache();
            for (int i = 0; i < cache.Length; i++)
            {
                ref readonly SourceCacheEntry src = ref cache[i];
                if (src.SourceTableName.Length > 0
                    && Database.Engine.Changes.Visible(Database.Workspace.Transactions, src.DbName, src.TableName, own: null, readsOverlayOf: src.Session.Cache))
                {
                    return EditPublication.Unpublished(src.SourceTableName, FormatMemberName(prefix, member));
                }
            }
        }
        return null;
    }

    private static string FormatMemberName(string? prefix, string member) =>
        prefix is null ? member : prefix + member;

    private bool OverlayMutatedSinceOpen()
    {
        if (_openOverlay is not { } overlay || _openOverlaySnapshot.IsDefault)
        {
            return false;
        }
        ulong currentGen = overlay.MutationGeneration;
        if (currentGen == _verifiedOverlayGeneration)
        {
            return false;
        }
        ImmutableArray<(ulong Page, ImageId Image)> snapshot = _openOverlaySnapshot;
        if (overlay.ChangedPageCount != snapshot.Length)
        {
            return true;
        }
        for (int i = 0; i < snapshot.Length; i++)
        {
            if (overlay.PrivateImage(snapshot[i].Page) != snapshot[i].Image)
            {
                return true;
            }
        }
        _verifiedOverlayGeneration = currentGen;
        return false;
    }

    /// <summary>
    /// True when <see cref="SelectCursor"/> materialized all column values into slots at open (UNION, CROSSTAB,
    /// DISTINCT, GROUP BY or aggregate), so subsequent reads do not touch base-table pages.
    /// </summary>
    private static bool IsMaterializedPlan(BoundSelect plan) =>
        plan.IsUnion
        || plan.IsCrosstab
        || plan.Predicate == SelectPredicate.Distinct
        || plan.Columns.Any(static c => c.Origin is ColumnOrigin.GroupKey or ColumnOrigin.Aggregate)
        || (plan.Sources.Count == 1
            && plan.Sources[0].Table is not null
            && plan.TryUpdatable(ResultKind.Dynaset, out string? open) is false or null
            && open != "NotModelled.QueryUpdatable.NoBaseColumn");

    /// <summary>
    /// Updatable (R-CURSOR-1 CUR-PROV, R-SQL-3 SQL-DR-01..05): False on a read-only database
    /// (r-cursor-1b/open-argument-shapes, r-def-cursor-dao/pos-query-*, prov-alias-fields-metadata); on a writable
    /// open, the SQL cursor's <see cref="SelectCursor.Updatable"/> by query shape and cursor kind, or named via
    /// <see cref="SelectCursor.UpdatableOpen"/> when no retained record decides the shape.
    /// </summary>
    private CallResult Updatable() => Database.InheritedWritable ? DatabaseObject.InheritedWriteRefusal("Recordset.Updatable")
        : Database.ReadOnly ? Bool(false)
        : Cursor.Updatable is bool updatable ? Bool(updatable && RecordsetOptions.Updatable(RecordsetType, _options, readOnlyDatabase: false))
        : Cursor.UpdatableOpen == "NotModelled.QueryUpdatable.UngroupedAggregate" ? Bool(false)
        : CallResult.Fail(Failure.NotModelled(Cursor.UpdatableOpen ?? "NotModelled.QueryUpdatable", $"Recordset.Updatable: {Cursor.UpdatableOpen ?? "unrecorded query shape"}"));

    /// <summary>
    /// Bookmarkable (R-CURSOR-1 CUR-ID): True for dynaset (2) and snapshot (4) unless opened with dbForwardOnly (256),
    /// across read-only and writable opens and all query shapes (r-cursor-1b/open-argument-shapes,
    /// r-fix-cursor-dao/open-argument-shapes-rw, r-def-cursor-dao/pos-query-distinct-groupby, pos-query-left-join,
    /// pos-query-top, pos-query-union, r-fix-cursor-dao/pos-query-sources-rw, r-dao-1b/recordset-members-query-snapshot,
    /// r-def-cursor-dao/open-dynamic-and-option-matrix calls #34, #47, #136); False for forward-only (8).
    /// </summary>
    private CallResult Bookmarkable() => RecordsetType switch
    {
        2 or 4 => Bool(RecordsetOptions.Bookmarkable(RecordsetType, _options)),
        8 => Bool(false),
        _ => CallResult.Fail(Failure.NotModelled("NotModelled.QueryBookmarkable", $"Recordset.Bookmarkable on a type {RecordsetType} query recordset (not recorded)")),
    };

    private bool IsUnionSnapshot => RecordsetType == 4 && Plan.IsUnion && _queryEntry is not null && !IsMdb && _options == 0;

    private static CallResult NullArray => CallResult.OfScalar(VarType.Array | VarType.UI1, 0);

    internal bool ParentRequeried => _parentRequeried;

    internal void SetParentFamily(RecordsetObject.RecordsetFamily family) => _parentFamily = family;

    internal void MarkParentRequeried() => _parentRequeried = true;

    private CallResult UnionSnapshotNotSupported(string member) => IsUnionSnapshot
        ? Fail(3251, DaoErrors.NotSupportedForType)
        : CallResult.Fail(Failure.NotModelled($"NotModelled.QueryRecordset{member}", $"Recordset.{member} on type {RecordsetType} SELECT (not recorded)"));

    private CallResult PropertiesCollection()
    {
        if (IsUnionSnapshot && _queryEntry is not null)
        {
            PropertyMap? stored = Database.StoredProperties(_queryEntry, out string? failure);
            if (failure is not null)
            {
                return CallResult.Fail(Failure.NotImplemented("Recordset.Properties when the query's property blob cannot be read: " + failure));
            }
            return PropertiesObject.CachedResult(
                ref _properties,
                () => new PropertiesObject(this, BuiltInProperties.With(BuiltInProperties.Recordset, stored), holdsOwner: true, onOwnerReleased: ClearPropertiesCache));
        }
        if (!IsMdb && !_isDerived && _queryEntry is null && _isSingleTableRowSelect && RecordsetType == 4 && _options == 0 && Database.ReadOnly)
        {
            // r-wire/ident-properties calls 28-29, r-wire/ident-clone-sharing calls 10-11:
            // ad-hoc single-table SELECT snapshot (type 4) on read-only ACCDB exposes the 32 built-in Recordset properties.
            return PropertiesObject.CachedResult(
                ref _properties,
                () => new PropertiesObject(this, BuiltInProperties.Recordset, holdsOwner: true, onOwnerReleased: ClearPropertiesCache));
        }
        return CallResult.Fail(Failure.NotModelled("NotModelled.QueryRecordsetProperties", $"Recordset.Properties on type {RecordsetType} SELECT (not recorded)"));
    }

    private void ClearPropertiesCache(PropertiesObject properties)
    {
        if (ReferenceEquals(_properties, properties))
        {
            _properties = null;
        }
    }

    private CallResult Transactions() => RecordsetType == 2
        ? Bool(true)
        : IsUnionSnapshot
            ? Bool(false)
            // evidence/r-fix-cat-txn/txn-view-readers-late (e1bba430ef.a1 calls b:31, b:41, b:85, b:95, b:155, b:165, b:209, b:219):
            // depth-0 writable ACCDB local single-table Snapshot (type 4) and ForwardOnly (type 8) SELECT recordsets report Transactions = False.
            : IsRecordedNonDynasetTransactions
                ? Bool(false)
                : CallResult.Fail(Failure.NotModelled("NotModelled.QueryRecordsetTransactions", $"Recordset.Transactions on a type {RecordsetType} query recordset (only dynaset, saved UNION snapshot, and depth-0 writable ACCDB local single-table snapshot/forward-only are recorded)"));

    /// <summary>
    /// The catalog MR2 property blob (CAT-P) of a local source table by name, read once per table on this recordset.
    /// Returns false with <paramref name="failure"/> when the table's blob cannot be framed.
    /// </summary>
    public bool TryTableBlob(string tableName, out PropertyBlob? blob, out string? failure)
    {
        _tableBlobs ??= new Dictionary<string, (PropertyBlob?, string?)>(StringComparer.OrdinalIgnoreCase);
        if (!_tableBlobs.TryGetValue(tableName, out (PropertyBlob? Blob, string? Failure) cached))
        {
            ComDatabaseSession srcSession = SessionOfTableName(tableName, out CatalogEntry? entry);
            string? err = null;
            PropertyBlob? read = entry is null
                ? null
                : (!ReferenceEquals(srcSession, Database.Session) ? srcSession.Blob(entry, out err) : Database.Blob(entry, out err));
            cached = (read, err);
            _tableBlobs[tableName] = cached;
        }
        blob = cached.Blob;
        failure = cached.Failure;
        return failure is null;
    }

    /// <summary>
    /// RecordCount: the rows populated so far (CUR-POP), or named where no retained ACE record decides the shape,
    /// cursor kind, format, or partial-move state (<see cref="SelectCursor.TryRecordCount"/>; Jet 4 MDB admits
    /// single-table row/distinct shapes from <c>r-q53</c>/<c>r-q92</c>/<c>r-q104</c> and the exact Part A matrix in
    /// <c>evidence/r-q109-ready-gate/vba-dao-ado-idioms-and-recordcount-matrix-accdb-mdb</c> <c>765275189b.a1</c>
    /// calls 471..664, refusing unrecorded MDB shapes as <c>NotModelled.QueryRecordCount.Mdb</c>).
    /// </summary>
    private CallResult RecordCount()
    {
        if (_parentRequeried)
        {
            // r-cursor-1b/requery-family call 34: after parent.Requery(), a non-empty derived recordset reports RecordCount 1.
            return !Cursor.Bof || !Cursor.Eof
                ? Int32(1)
                : CallResult.Fail(Failure.NotModelled("NotModelled.DerivedRecordCountAfterParentRequeryEmpty", "RecordCount on an empty derived recordset after parent.Requery() (not recorded)"));
        }
        if (_appendOnly)
        {
            // evidence/r-q127-dao-ado-cursor/dao-position-dynaset-select-edges-accdb, dao-position-dynaset-select-edges-mdb
            // (calls 132, 143): dbAppendOnly SELECT dynaset reports _appendOnlyRows.Count both before and after MoveLast.
            return Int32(_appendOnlyRows!.Count);
        }
        // Pre-existing unmoved updatable-join shortcut (recorded on both ACCDB & Jet 4 MDB:
        // evidence/r-q50-jk44-ddl-vis/dao-opt-join-seechanges-accdb, evidence/r-q50-jk44-ddl-vis/dao-opt-join-seechanges-mdb).
        if (_isUpdatableJoin && _hasOrderBy && (_options & 256) == 0 && !_movedSinceOpen && !_keyset.HasAnyAddedSlots && Plan.Parameters.Count == 0)
        {
            ComDatabaseSession parentSession = PrimarySession;
            ComDatabaseSession childSession = SessionOfSource(_joinChildSource, out _);
            PrivateOverlay? parentOverlay = Database.Workspace.Transactions.OverlayOf(parentSession.Cache);
            PrivateOverlay? childOverlay = ReferenceEquals(childSession, parentSession)
                ? parentOverlay
                : Database.Workspace.Transactions.OverlayOf(childSession.Cache);
            bool hasActiveOverlay = parentOverlay is not null || childOverlay is not null;
            ulong parentSerial = parentSession.Cache.PublishedSerial;
            ulong childSerial = childSession.Cache.PublishedSerial;
            if (hasActiveOverlay)
            {
                // Uncommitted overlay mutations (including in-transaction deletes via this cursor, sibling
                // recordsets, or db.Execute) retain the same PrivateOverlay reference and PublishedSerial;
                // bypass the cache while any participating overlay is active.
                _keyset.CachedUnmovedJoinCount = null;
            }
            else if (_keyset.CachedUnmovedJoinCount is { } cached
                && cached.ParentPublishedSerial == parentSerial
                && cached.ChildPublishedSerial == childSerial)
            {
                return Int32(cached.Count);
            }
            SelectCursor? tmp = SelectRoute.OpenCursor(
                Database, Plan, RecordsetType, _isSingleTableRowSelect, _hasOrderBy,
                values: null,
                out ReadView? tmpView, out bool tmpOwnsView, out PrivateOverlay? tmpOverlay, out IDisposable? tmpLinkedScope,
                out ISqlTempStore? tmpTempStore,
                out SqlFailure? tmpFailure, out CallResult? tmpViewRefusal);
            if (tmp is null)
            {
                if (tmpViewRefusal is { } refused)
                {
                    return refused;
                }
                return CallResult.Fail(Failure.NotModelled(tmpFailure?.NotModelled ?? "NotModelled.QueryRecordCount", "RecordCount: " + tmpFailure?.Message));
            }
            try
            {
                MoveOutcome lastOutcome = tmp.MoveLast();
                if (tmp.FetchFailure is { } fetch)
                {
                    return CallResult.Fail(fetch.IsNotModelled
                        ? Failure.NotModelled(fetch.NotModelled!, fetch.Message)
                        : Failure.Dao(fetch.Number, Source, fetch.Message));
                }
                if (lastOutcome is not (MoveOutcome.Moved or MoveOutcome.ReachedBoundary)
                    && !(lastOutcome == MoveOutcome.NoCurrentRecord && tmp.Bof && tmp.Eof))
                {
                    return CallResult.Fail(Failure.NotModelled(
                        "NotModelled.QueryRecordCount",
                        $"RecordCount on join cursor MoveLast returned {lastOutcome}"));
                }
                int joinCount = (int)tmp.RecordCount;
                if (!hasActiveOverlay)
                {
                    _keyset.CachedUnmovedJoinCount = (parentSerial, childSerial, joinCount);
                }
                return Int32(joinCount);
            }
            finally
            {
                tmp.Dispose();
                tmpTempStore?.Dispose();
                tmpLinkedScope?.Dispose();
                tmpOverlay?.Dispose();
                if (tmpOwnsView)
                {
                    tmpView?.Dispose();
                }
            }
        }
        if (_isDerived && RecordsetType == 8 && Cursor.Eof)
        {
            // r-cursor-1b/filter-derived-types (calls 76, 151): forward-only derived recordset reports RecordCount = -1 at EOF.
            return Int32(-1);
        }
        if ((_options & 256) != 0)
        {
            // r-def-cursor-dao/open-dynamic-and-option-matrix calls #36, #49, #62:
            // Recordsets opened with dbForwardOnly (256) fetch the first row on open (RecordCount = 1 when non-empty).
            // Post-move RecordCount under the dbForwardOnly (256) option flag is not recorded and stays refused by name.
            return !_movedSinceOpen
                ? Int32(Cursor.Bof && Cursor.Eof ? 0 : 1)
                : CallResult.Fail(Failure.NotModelled(
                    "NotModelled.QueryRecordCount.ForwardOnlyOption",
                    "RecordCount: RecordCount after moving a dbForwardOnly (256) SELECT recordset is not recorded (CUR-POP)"));
        }
        EnsureFamilyPopulation();
        if (!Cursor.TryRecordCount(out long count, out string? openName, out string? openDetail))
        {
            // Derived Filter/Sort OpenRecordset walked to EOF, or ACCDB saved single-table Snapshot with a mid-scan
            // WHERE fetch failure walked to EOF/MoveLast cleanly
            // (evidence/r-q53-conv-abspos-subq-loc/filter-sort-openrs-read-accdb,
            // evidence/r-q53-conv-abspos-subq-loc/filter-sort-openrs-read-mdb call 23,
            // evidence/r-q-expr-sql/demand-saved-querydefs calls 31-41):
            // RecordCount is the full populated count.
            if ((_isDerived && _isSingleTableRowSelect && RecordsetType is 2 or 4 && Cursor.Eof)
                || (!IsMdb
                    && !_isDerived
                    && _queryEntry is not null
                    && RecordsetType == 4
                    && _isSingleTableRowSelect
                    && _familyPopulatedHere
                    && Cursor.FetchFailure is null
                    && !_lostCurrentAfterWhereFailure
                    && string.Equals(openName, "NotModelled.QueryRecordCount.FetchFailure", StringComparison.Ordinal)))
            {
                count = Cursor.RecordCount;
            }
            else
            {
                return CallResult.Fail(Failure.NotModelled(openName!, "RecordCount: " + openDetail));
            }
        }
        if (Cursor.IsNoFromScalar && (Cursor.Bof || Cursor.Eof) && !(Cursor.Bof && Cursor.Eof))
        {
            // Mode 4b (evidence/r-q117-dao-count-and-positions/plain-accdb, plain-mdb calls 273 & 607):
            // FROM-less scalar SELECT on Dynaset/Snapshot reports -1 at BOF or EOF.
            return Int32(-1);
        }
        if (count < 0)
        {
            // ForwardOnly (8) at EOF returns -1 (evidence/r-q117-dao-count-and-positions/plain-accdb, plain-mdb).
            return Int32((int)count);
        }
        long adjusted = count + _keyset.LiveAddedCount - _deletedBaseCount;
        return Int32((int)Math.Max(0, adjusted));
    }

    public DatabaseObject Database { get; }

    public BoundSelect Plan { get; }

    public SelectCursor Cursor { get; private set; }

    /// <summary>RecordsetTypeEnum: 2 dynaset, 4 snapshot, 8 forward-only.</summary>
    public int RecordsetType { get; }

    public bool IsMdb => Database.Profile.Format == FileFormat.Jet4;

    public bool IsMaterializedSnapshot => _isMaterializedSnapshot;

    public bool Closed { get; private set; }

    public override bool Invalid => Closed;

    /// <summary>The column names for Fields lookups, prepared once (the result's columns do not change).</summary>
    public CollectionNames FieldNames => _fieldNames ??= (_preboundMetadata is not null && !Plan.IsCrosstab && Cursor.Columns.Count == Plan.Columns.Count
        ? _preboundMetadata.GetOrCreateFieldNames(Cursor.Columns)
        : new CollectionNames([.. Cursor.Columns.Select(c => c.Name)]));

    protected override OperationTable Table => Operations;

    protected override bool IsCollectionPropertyGet(MemberDecl member) => member.Name == "Fields";

    protected override bool IsCollectionPropertyPut(MemberDecl member) => member.Name == "Fields";

    protected override CallResult? CollectionPropertyPutSingleArgFailure(DispatchObject collection) =>
        Closed
            ? CallResult.Fail(Failure.NotModelled("NotModelled.ClosedFieldsPropertyPut", "1-arg Fields PropertyPut on a closed SELECT Recordset (not recorded)"))
            : TransactionRefusal("Fields PropertyPut")
                ?? CallResult.Fail(Failure.NotModelled("NotModelled.FieldsPropertyPutSingleArg", "1-arg Fields PropertyPut on a SELECT Recordset (only table-type 1 is recorded)"));

    protected override Failure? ArgumentCountFailure(MemberDecl member) => InvalidArgumentCount();

    /// <summary>
    /// Unknown named parameter on an open Recordset member records DAO 3265 from DAO.Fields in DBEngine.Errors
    /// (r-q2-cursor-dao/named-dao-refusals #50/#52).
    /// </summary>
    protected override void OnUnknownParameterName(MemberDecl member, ReadOnlySpan<char> parameterName)
    {
        if (!Closed)
        {
            Engine.Record(Failure.Dao(3265, "DAO.Fields", DaoErrors.ItemNotFound));
        }
    }

    /// <summary>
    /// By-reference scalar arguments (typed VT_BYREF|T and VT_BYREF|VT_VARIANT) behave as by-value on ACCDB for
    /// Move(Rows), FindFirst/FindLast/FindNext/FindPrevious(Criteria), and PercentPosition put
    /// (r-q2-cursor-dao/byref-dao-move-seek calls 9, 26; r-q35-byref-args/dao-rs-percentposition, dao-rs-findlast),
    /// and on both ACCDB and Jet 4 MDB for MoveLast(Options) (I4, Empty, BSTR) and Jet 4 MDB Move(Rows) (I4)
    /// (evidence/r-q94-ready-gate/distinct-memo-and-w163-com-edges-accdb-mdb 8c2c193330.a1 calls 42-63, 131-166).
    /// Other MDB ByRef forms are not recorded and stay refused by name.
    /// </summary>
    protected override bool AdmitsByRefScalarArgument(MemberDecl member, int parameter, ReadOnlySpan<nint> args) =>
        DaoPositionController.AdmitsByRefScalarArgument(member, parameter, args, IsMdb, isSelectRecordset: true);

    protected override Failure? ScalarArgumentRefusal(MemberDecl member, int parameter, VarType sourceType, bool fromByRef) =>
        DaoPositionController.ScalarArgumentRefusal(member, parameter, sourceType, fromByRef, isSelectRecordset: true);

    /// <summary>
    /// Refuse unrecorded MoveLast(Options), Move(Rows), AbsolutePosition put, PercentPosition put, and Find* source
    /// VarTypes before IDispatch coercion, matching Dao.RecordsetObject (r-cursor-1b/move-argument-forms,
    /// r-q53-conv-abspos-subq-loc/abspos-get-put-read-accdb, abspos-get-put-read-mdb, r-wire/opt-find-criteria,
    /// r-q94-ready-gate/distinct-memo-and-w163-com-edges-accdb-mdb).
    /// </summary>
    protected override Failure? ScalarArgumentRefusal(MemberDecl member, int parameter, VarType sourceType) =>
        DaoPositionController.ScalarArgumentRefusal(member, parameter, sourceType, fromByRef: false, isSelectRecordset: true);

    /// <summary>Find* criteria coerces VT_BOOL as "True"/"False" (VARIANT_ALPHABOOL; R-CURSOR-1 CUR-FIND, evidence/r-q119-dao-find-seek-recovery/find-empty-args-seek-accdb, find-empty-args-seek-mdb).</summary>
    protected override ushort CoercionFlags(MemberDecl member, int parameter) =>
        parameter == 0 && member.Name is "FindFirst" or "FindLast" or "FindNext" or "FindPrevious" ? VariantAlphaBool : (ushort)0;

    private const ushort VariantAlphaBool = 0x2;

    protected override Failure? ArgumentConversionFailure(MemberDecl member, ArgumentConversion conversion) =>
        DaoPositionController.ArgumentConversionFailure(this, member, conversion);

    private CallResult SetText(ref string kept, nint value)
    {
        kept = Args.Text(value) ?? "";
        return CallResult.Nothing;
    }

    /// <summary>
    /// Shape-independent <c>PercentPosition</c> getter across all DAO SELECT dynaset (2) and snapshot (4) shapes
    /// (<c>evidence/r-q117-dao-count-and-positions/positions-get-accdb</c>, <c>positions-get-mdb</c>):
    /// <c>(float)(100.0 * ordinal / popCount)</c> without triggering additional population; 3021 at BOF/EOF/empty;
    /// ForwardOnly refuses 3219; append-only and mutated states stay refused by name.
    /// </summary>
    private CallResult PercentPosition()
    {
        if (DaoPositionController.IsForwardOnly(RecordsetType, _options))
        {
            return Fail(3219, DaoErrors.InvalidOperation);
        }
        if (RecordsetType is not (2 or 4))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetPercentPosition",
                "Recordset.PercentPosition on this SELECT recordset shape or state (not recorded)"));
        }
        if (_appendOnly)
        {
            // evidence/r-q127-dao-ado-cursor/dao-position-dynaset-select-edges-accdb, -mdb (calls 134, 145):
            // dbAppendOnly PercentPosition fails 3021 when empty/BOF/EOF and computes 100 * index / count when positioned.
            int aoCount = _appendOnlyRows!.Count;
            if (_appendOnlyIndex < 0 || _appendOnlyBof || _appendOnlyEof || aoCount <= 0)
            {
                return Fail(3021, DaoErrors.NoCurrentRecord);
            }
            float aoPct = (float)(100.0 * _appendOnlyIndex / aoCount);
            return CallResult.OfScalar(VarType.R4, BitConverter.SingleToUInt32Bits(aoPct));
        }
        bool hasMutations = _deletedRows is { Count: > 0 }
            || _deletedJoinChildRows is { Count: > 0 }
            || _deletedOrdinals is { Count: > 0 }
            || _keyset.HasAnyAddedSlots;
        bool allowMutatedJoin = IsUpdatableInnerJoin && !_keyset.HasAnyAddedSlots;
        if (hasMutations && !_isSingleTableRowSelect && !allowMutatedJoin)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetPercentPosition",
                "Recordset.PercentPosition on this SELECT recordset shape or state (not recorded)"));
        }
        EnsureFamilyPopulation();
        if (!TryComputeLivePositionCounts("PercentPosition", out _, out long liveBaseCount, out long totalCount, out CallResult countErr))
        {
            return countErr;
        }
        if (_deletedCurrent || IsAtBof || IsAtEof || totalCount <= 0)
        {
            return Fail(3021, DaoErrors.NoCurrentRecord);
        }
        int visibleOrdinal = IsOnAddedRow
            ? (int)liveBaseCount + _keyset.VisibleIndexBefore(_addedRowIndex)
            : VisibleCursorOrdinal(_selectOrdinal);
        if (visibleOrdinal < 0)
        {
            return Fail(3021, DaoErrors.NoCurrentRecord);
        }
        float pct = (float)(100.0 * visibleOrdinal / totalCount);
        return CallResult.OfScalar(VarType.R4, BitConverter.SingleToUInt32Bits(pct));
    }

    /// <summary>
    /// Shape-independent <c>PercentPosition</c> setter across all DAO SELECT dynaset (2) and snapshot (4) shapes
    /// (<c>evidence/r-q117-dao-count-and-positions/positions-put-shapes-accdb</c>, <c>positions-put-shapes-mdb</c>,
    /// <c>positions-put-args-edges-accdb</c>, <c>positions-put-args-edges-mdb</c>):
    /// computes ACE 16's Single target ordinal over current <c>RecordCount</c> without populating forward, recovers
    /// from BOF/EOF, fails 3021 on empty, clamps <c>target == count</c> to <c>count - 1</c>, and fails 3001 out of range.
    /// </summary>
    private CallResult SetPercentPosition(nint value)
    {
        if (DaoPositionController.IsForwardOnly(RecordsetType, _options))
        {
            return Fail(3219, DaoErrors.InvalidOperation);
        }
        if (RecordsetType is not (2 or 4))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetPercentPosition",
                "Recordset.PercentPosition put on this SELECT recordset cursor type or mutated state (not recorded)"));
        }
        if (!DaoPositionController.TryParsePercentPositionArg(this, value, SessionLocale.Lcid, out float percent, out CallResult argError))
        {
            return argError;
        }
        if (_appendOnly)
        {
            int aoCount = _appendOnlyRows!.Count;
            if (aoCount <= 0)
            {
                return Fail(3021, DaoErrors.NoCurrentRecord);
            }
            if (!DaoPositionController.TryComputePercentPositionTarget(percent, aoCount, out int aoTarget))
            {
                return Fail(3001, DaoErrors.InvalidArgument);
            }
            DiscardEditFrame();
            DiscardComplexChildStage();
            _appendOnlyIndex = Math.Min(aoTarget, aoCount - 1);
            _appendOnlyBof = false;
            _appendOnlyEof = false;
            _noMatch = false;
            _findRetainedBof = false;
            _findRetainedEof = false;
            _movedSinceOpen = true;
            CaptureSeeChangesRow();
            return CallResult.Nothing;
        }
        bool hasMutations = _deletedRows is { Count: > 0 }
            || _deletedJoinChildRows is { Count: > 0 }
            || _deletedOrdinals is { Count: > 0 }
            || _keyset.HasAnyAddedSlots;
        bool allowMutatedJoin = IsUpdatableInnerJoin && !_keyset.HasAnyAddedSlots;
        if (hasMutations && !_isSingleTableRowSelect && !allowMutatedJoin)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetPercentPosition",
                "Recordset.PercentPosition put on this SELECT recordset cursor type or mutated state (not recorded)"));
        }
        if (Cursor.IsNoFromScalar && RecordsetType == 4)
        {
            // evidence/r-q127-dao-ado-cursor/dao-position-dynaset-select-edges-accdb, -mdb (call 301):
            // FROM-less scalar SELECT snapshot refuses PercentPosition put with 3219.
            return Fail(3219, DaoErrors.InvalidOperation);
        }
        EnsureFamilyPopulation();
        if (!TryComputeLivePositionCounts("PercentPosition put", out long cursorCount, out long liveBaseCount, out long totalCount, out CallResult countErr))
        {
            return countErr;
        }
        if (cursorCount < 0 || (Cursor.IsNoFromScalar && (Cursor.Bof || Cursor.Eof)))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetPercentPosition",
                "Recordset.PercentPosition put at BOF/EOF on a FROM-less scalar SELECT recordset (not recorded)"));
        }
        if (cursorCount > Cursor.RecordCount)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetPercentPosition",
                "Recordset.PercentPosition put before first move on a dynaset with a residual WHERE candidate window (not recorded)"));
        }
        if (totalCount <= 0)
        {
            return Fail(3021, DaoErrors.NoCurrentRecord);
        }
        if (!DaoPositionController.TryComputePercentPositionTarget(percent, totalCount, out int target))
        {
            return Fail(3001, DaoErrors.InvalidArgument);
        }
        return RepositionToVisibleOrdinal((int)Math.Min(target, totalCount - 1), liveBaseCount);
    }

    private CallResult AbsolutePosition()
    {
        if (WhereFailureGuard("AbsolutePosition") is { } wf)
        {
            return wf;
        }
        if (DaoPositionController.IsForwardOnly(RecordsetType, _options))
        {
            return Fail(3219, DaoErrors.InvalidOperation);
        }
        if (RecordsetType is not (2 or 4))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetAbsolutePosition",
                "Recordset.AbsolutePosition on an unsupported-type SELECT recordset (not recorded)"));
        }
        if (_appendOnly)
        {
            // evidence/r-q127-dao-ado-cursor/dao-position-dynaset-select-edges-accdb, -mdb (calls 133, 144):
            return _appendOnlyIndex < 0 || _appendOnlyBof || _appendOnlyEof
                ? Int32(-1)
                : Int32(_appendOnlyIndex);
        }
        EnsureFamilyPopulation();
        bool hasMutations = _deletedRows is { Count: > 0 }
            || _deletedJoinChildRows is { Count: > 0 }
            || _deletedOrdinals is { Count: > 0 }
            || _keyset.HasAnyAddedSlots;
        bool allowMutatedJoin = IsUpdatableInnerJoin && !_keyset.HasAnyAddedSlots;
        if (!_isSingleTableRowSelect)
        {
            if (hasMutations && !allowMutatedJoin)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.QueryRecordsetAbsolutePosition",
                    "Recordset.AbsolutePosition on a non-single-table SELECT recordset with pending/added/deleted rows (not recorded)"));
            }
            if (!Cursor.TryRecordCount(out _, out string? openName, out string? openDetail))
            {
                return CallResult.Fail(Failure.NotModelled(openName!, "AbsolutePosition: " + openDetail));
            }
        }
        if (_deletedCurrent || IsAtBof || IsAtEof)
        {
            return Int32(-1);
        }
        if ((_isSingleTableRowSelect || allowMutatedJoin) && hasMutations)
        {
            if (IsOnAddedRow)
            {
                return Int32(Math.Max(0, (int)Cursor.RecordCount - _deletedBaseCount) + _keyset.VisibleIndexBefore(_addedRowIndex));
            }
            return Int32(VisibleCursorOrdinal(_selectOrdinal));
        }
        return Int32(_selectOrdinal);
    }

    private CallResult SetAbsolutePosition(nint value)
    {
        if (DaoPositionController.IsForwardOnly(RecordsetType, _options))
        {
            return Fail(3219, DaoErrors.InvalidOperation);
        }
        if (RecordsetType is not (2 or 4))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetAbsolutePosition",
                "Recordset.AbsolutePosition put on an unsupported-type SELECT recordset (not recorded)"));
        }
        if (!DaoPositionController.TryParseAbsolutePositionArg(this, value, SessionLocale.Lcid, out int target, out CallResult argError))
        {
            return argError;
        }
        if (_appendOnly)
        {
            if (target < 0)
            {
                return Fail(3001, DaoErrors.InvalidArgument);
            }
            int aoCount = _appendOnlyRows!.Count;
            if (aoCount == 0)
            {
                return target == 0 ? Fail(3021, DaoErrors.NoCurrentRecord) : Fail(3001, DaoErrors.InvalidArgument);
            }
            if (target > aoCount)
            {
                return Fail(3001, DaoErrors.InvalidArgument);
            }
            DiscardEditFrame();
            DiscardComplexChildStage();
            _appendOnlyIndex = Math.Min(target, aoCount - 1);
            _appendOnlyBof = false;
            _appendOnlyEof = false;
            _noMatch = false;
            _findRetainedBof = false;
            _findRetainedEof = false;
            _movedSinceOpen = true;
            CaptureSeeChangesRow();
            return CallResult.Nothing;
        }
        bool hasMutations = _deletedRows is { Count: > 0 }
            || _deletedJoinChildRows is { Count: > 0 }
            || _deletedOrdinals is { Count: > 0 }
            || _keyset.HasAnyAddedSlots;
        bool allowMutatedJoin = IsUpdatableInnerJoin && !_keyset.HasAnyAddedSlots;
        if (hasMutations && !_isSingleTableRowSelect && !allowMutatedJoin)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetAbsolutePosition",
                "Recordset.AbsolutePosition put on a non-single-table SELECT recordset with added/deleted rows (not recorded)"));
        }
        if (Cursor.IsNoFromScalar && RecordsetType == 4)
        {
            // evidence/r-q127-dao-ado-cursor/dao-position-dynaset-select-edges-accdb, -mdb (call 296):
            // FROM-less scalar SELECT snapshot refuses AbsolutePosition put with 3219.
            return Fail(3219, DaoErrors.InvalidOperation);
        }
        if (target < 0)
        {
            return Fail(3001, DaoErrors.InvalidArgument);
        }
        // BUG-CRB-066 (R-CURSOR-1 CUR-POP/CUR-POS): sync sibling clone population before range-checking and positioning.
        EnsureFamilyPopulation();
        if (!TryComputeLivePositionCounts("AbsolutePosition put", out long cursorCount, out long liveBaseCount, out long totalCount, out CallResult countErr))
        {
            return countErr;
        }
        if (cursorCount < 0 || (Cursor.IsNoFromScalar && (Cursor.Bof || Cursor.Eof)))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetAbsolutePosition",
                "Recordset.AbsolutePosition put at BOF/EOF on a FROM-less scalar SELECT recordset (not recorded)"));
        }
        if (cursorCount > Cursor.RecordCount)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetAbsolutePosition",
                "Recordset.AbsolutePosition put before first move on a dynaset with a residual WHERE candidate window (not recorded)"));
        }
        if (totalCount == 0)
        {
            return target == 0 ? Fail(3021, DaoErrors.NoCurrentRecord) : Fail(3001, DaoErrors.InvalidArgument);
        }
        if (target > totalCount)
        {
            return Fail(3001, DaoErrors.InvalidArgument);
        }
        return RepositionToVisibleOrdinal((int)Math.Min(target, totalCount - 1), liveBaseCount);
    }

    private CallResult OpenDerivedRecordset(nint typeArg, nint optionsArg)
    {
        if (WhereFailureGuard("OpenRecordset") is { } wf)
        {
            return wf;
        }
        if (RecordsetType == 8 || (_options & 256) != 0)
        {
            return Fail(3219, DaoErrors.InvalidOperation);
        }
        if (EditPending("OpenRecordset") is { } pending)
        {
            return pending;
        }
        if (Args.Int32(typeArg, omitted: null) == 16)
        {
            // r-def-cursor-dao/open-dynamic-and-option-matrix calls #152, #165:
            // Recordset.OpenRecordset(dbOpenDynamic=16) fails 3001 from DAO.Recordset.
            return Fail(3001, DaoErrors.InvalidArgument);
        }
        if (_options != 0)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.DerivedOpenRecordsetParentOptions",
                $"Recordset.OpenRecordset from a parent SELECT recordset opened with Options {_options} (only Options 0 is recorded)"));
        }
        if (_derivedSpec is not { } spec)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.DerivedOpenRecordsetShape",
                "Recordset.OpenRecordset on a non-single-table or complex SELECT recordset (not recorded)"));
        }
        return SelectRoute.OpenDerived(Database, this, spec, RecordsetType, _filter, _sort, typeArg, optionsArg);
    }

    private int VisibleCursorOrdinal(int rawOrdinal)
    {
        if (rawOrdinal <= 0 || _deletedOrdinals is null || _deletedOrdinals.Count == 0)
        {
            return rawOrdinal;
        }
        int deletedBefore = 0;
        foreach (int ord in _deletedOrdinals)
        {
            if (ord < rawOrdinal)
            {
                deletedBefore++;
            }
        }
        return rawOrdinal - deletedBefore;
    }

    private CallResult? BeforeAndAfterOrAllDeletedMoveGuard()
    {
        if (_selectBeforeAndAfter)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.BeforeAndAfterMove", "Move from BeforeAndAfter (BOF and EOF both true after negative Move from EOF) state (not recorded)"));
        }
        if (_emptyAllDeleted && !_keyset.HasLiveAddedRows)
        {
            return Fail(3021, DaoErrors.NoCurrentRecord);
        }
        return null;
    }

    private void SyncEmptyAllDeleted()
    {
        if (!_deletedCurrent
            && (_isSingleTableRowSelect || _isUpdatableJoin)
            && !_keyset.HasLiveAddedRows
            && Cursor.RecordCount > 0
            && ((_deletedOrdinals is { Count: > 0 } && _deletedOrdinals.Count >= Cursor.RecordCount)
                || _deletedBaseCount >= Cursor.RecordCount)
            && (Cursor.Eof || Cursor.Bof))
        {
            _emptyAllDeleted = true;
        }
    }

    private CallResult MoveFirst()
    {
        if (WhereFailureGuard("MoveFirst") is { } wf)
        {
            return wf;
        }
        if (RecordsetType == 8 || (_options & 256) != 0)
        {
            return Fail(3219, DaoErrors.InvalidOperation);
        }
        if (_appendOnly)
        {
            return MoveAppendOnly(AppendOnlyMove.First);
        }
        if (!_isUpdatableJoin && _deletedJoinChildRows is { Count: > 0 })
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.QueryRecordsetMoveAfterDelete", "Recordset.MoveFirst on a SELECT recordset after Delete (not recorded)"));
        }
        if (BeforeAndAfterOrAllDeletedMoveGuard() is { } guard)
        {
            return guard;
        }
        MoveOutcome outcome = StepCursorFirstNonDeleted(out int rawOrd);
        if ((outcome == MoveOutcome.NoCurrentRecord || Cursor.Eof) && Cursor.FetchFailure is null && _keyset.FirstLiveIndex() is int firstAdded)
        {
            _emptyAllDeleted = false;
            _deletedCurrent = false;
            _deletedCursorOrdinal = -1;
            _deletedAddedRowIndex = -1;
            _addedRowIndex = firstAdded;
            _addedRowBof = false;
            _addedRowEof = false;
            _findRetainedBof = false;
            _findRetainedEof = false;
            _noMatch = false;
            _selectOrdinal = (int)Math.Max(0, Cursor.RecordCount) + firstAdded;
            _movedSinceOpen = true;
            CaptureSeeChangesRow();
            return CallResult.Nothing;
        }
        if (Cursor.Eof && Cursor.FetchFailure is null && !_keyset.HasLiveAddedRows && (_deletedRows is { Count: > 0 } || _deletedJoinChildRows is { Count: > 0 } || _keyset.HasAnyAddedSlots))
        {
            _emptyAllDeleted = true;
            _deletedCurrent = false;
            _deletedCursorOrdinal = -1;
            _deletedAddedRowIndex = -1;
            _addedRowIndex = -1;
            _addedRowBof = false;
            _addedRowEof = false;
            _findRetainedBof = false;
            _findRetainedEof = false;
            _noMatch = false;
            _selectOrdinal = -1;
            return Fail(3021, DaoErrors.NoCurrentRecord);
        }
        CallResult result = Moved(outcome);
        if (result.Failure is null)
        {
            _deletedCurrent = false;
            _deletedCursorOrdinal = -1;
            _deletedAddedRowIndex = -1;
            _addedRowIndex = -1;
            _addedRowBof = false;
            _addedRowEof = false;
            _findRetainedBof = false;
            _findRetainedEof = false;
            _noMatch = false;
            _selectOrdinal = Cursor.Bof || Cursor.Eof ? -1 : rawOrd;
            _lastRowViaDirectMoveLast = false;
            CaptureNewlyPopulatedSnapshotRows(_selectOrdinal);
        }
        return result;
    }

    private CallResult MoveLast()
    {
        if (WhereFailureGuard("MoveLast") is { } wf)
        {
            return wf;
        }
        if ((_options & 256) != 0)
        {
            return Fail(3219, DaoErrors.InvalidOperation);
        }
        if (_appendOnly)
        {
            return MoveAppendOnly(AppendOnlyMove.Last);
        }
        if (!_isUpdatableJoin && _deletedJoinChildRows is { Count: > 0 })
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.QueryRecordsetMoveAfterDelete", "Recordset.MoveLast on a SELECT recordset after Delete (not recorded)"));
        }
        if (BeforeAndAfterOrAllDeletedMoveGuard() is { } guard)
        {
            return guard;
        }
        if (_keyset.LastLiveIndex() is int lastAdded)
        {
            Database.Sql.ClearLastLinkedError();
            MoveOutcome lastCursor = Cursor.MoveLast();
            if (Cursor.FetchFailure is { } fetch)
            {
                if (SelectRoute.TryLinkedTargetFailure(Database, fetch, this) is { } linkedFetch)
                {
                    return linkedFetch;
                }
                return CallResult.Fail(fetch.IsNotModelled ? Failure.NotModelled(fetch.NotModelled!, fetch.Message) : Failure.Dao(fetch.Number, Source, fetch.Message));
            }
            if (lastCursor == MoveOutcome.NotSupported && RecordsetType == 8)
            {
                return Fail(3219, DaoErrors.InvalidOperation);
            }
            _familyPopulatedHere = true;
            if (_selectFamily is not null)
            {
                _selectFamily.FullyPopulated = true;
            }
            _emptyAllDeleted = false;
            _deletedCurrent = false;
            _deletedCursorOrdinal = -1;
            _deletedAddedRowIndex = -1;
            _noMatch = false;
            _findRetainedBof = false;
            _findRetainedEof = false;
            _addedRowIndex = lastAdded;
            _addedRowBof = false;
            _addedRowEof = false;
            _selectOrdinal = (int)Math.Max(0, Cursor.RecordCount) + lastAdded;
            _movedSinceOpen = true;
            CaptureSeeChangesRow();
            return CallResult.Nothing;
        }
        int prevOrdinalBeforeLast = _selectOrdinal;
        MoveOutcome lastOutcome = StepCursorLastNonDeleted(out int rawOrd);
        if (Cursor.Bof && Cursor.FetchFailure is null && (_deletedRows is { Count: > 0 } || _deletedJoinChildRows is { Count: > 0 } || _keyset.HasAnyAddedSlots))
        {
            _familyPopulatedHere = true;
            if (_selectFamily is not null)
            {
                _selectFamily.FullyPopulated = true;
            }
            _emptyAllDeleted = true;
            _deletedCurrent = false;
            _deletedCursorOrdinal = -1;
            _deletedAddedRowIndex = -1;
            _addedRowIndex = -1;
            _addedRowBof = false;
            _addedRowEof = false;
            _findRetainedBof = false;
            _findRetainedEof = false;
            _noMatch = false;
            _selectOrdinal = -1;
            return Fail(3021, DaoErrors.NoCurrentRecord);
        }
        CallResult result = Moved(lastOutcome);
        if (result.Failure is null)
        {
            _deletedCurrent = false;
            _deletedCursorOrdinal = -1;
            _deletedAddedRowIndex = -1;
            _noMatch = false;
            _addedRowIndex = -1;
            _addedRowBof = false;
            _addedRowEof = false;
            _selectOrdinal = Cursor.Bof || Cursor.Eof ? -1 : rawOrd;
            _lastRowViaDirectMoveLast = !_visitedIntermediateRow && prevOrdinalBeforeLast == 0 && _selectOrdinal > 0;
            _familyPopulatedHere = true;
            if (_selectFamily is not null)
            {
                _selectFamily.FullyPopulated = true;
            }
            CaptureNewlyPopulatedSnapshotRows(_selectOrdinal);
        }
        return result;
    }

    private CallResult MoveNext()
    {
        if (_appendOnly)
        {
            return MoveAppendOnly(AppendOnlyMove.Next);
        }
        if (!_isUpdatableJoin && _deletedJoinChildRows is { Count: > 0 })
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.QueryRecordsetMoveAfterDelete", "Recordset.MoveNext on a SELECT recordset after Delete (not recorded)"));
        }
        if (BeforeAndAfterOrAllDeletedMoveGuard() is { } guard)
        {
            return guard;
        }
        if (_deletedCurrent && _deletedAddedRowIndex >= 0)
        {
            int deletedSlot = _deletedAddedRowIndex;
            _deletedCurrent = false;
            _deletedCursorOrdinal = -1;
            _deletedAddedRowIndex = -1;
            _noMatch = false;
            if (_keyset.NextLiveIndex(deletedSlot) is int nextIdx)
            {
                _addedRowIndex = nextIdx;
                _addedRowBof = false;
                _addedRowEof = false;
                _selectOrdinal = (int)Math.Max(0, Cursor.RecordCount) + nextIdx;
            }
            else
            {
                _addedRowIndex = -1;
                _addedRowBof = false;
                _addedRowEof = true;
                _selectOrdinal = -1;
                SyncEmptyAllDeleted();
            }
            _movedSinceOpen = true;
            CaptureSeeChangesRow();
            return CallResult.Nothing;
        }
        if (_keyset.HasLiveAddedRows && (_addedRowBof || _addedRowEof || _addedRowIndex >= 0))
        {
            if (_addedRowEof)
            {
                return Fail(3021, DaoErrors.NoCurrentRecord);
            }
            if (_addedRowBof)
            {
                // BUG-CRB-066 (R-CURSOR-1 CUR-POS): stepping forward from _addedRowBof lands on the first live added row.
                _noMatch = false;
                _addedRowBof = false;
                _addedRowEof = false;
                int firstLive = _keyset.FirstLiveIndex()!.Value;
                _addedRowIndex = firstLive;
                _selectOrdinal = (int)Math.Max(0, Cursor.RecordCount) + firstLive;
                _movedSinceOpen = true;
                CaptureSeeChangesRow();
                return CallResult.Nothing;
            }
            if (_addedRowIndex >= 0)
            {
                _noMatch = false;
                if (_keyset.NextLiveIndex(_addedRowIndex) is int nextIdx)
                {
                    _addedRowIndex = nextIdx;
                    _selectOrdinal = (int)Math.Max(0, Cursor.RecordCount) + nextIdx;
                }
                else
                {
                    _addedRowIndex = -1;
                    _addedRowEof = true;
                    _selectOrdinal = -1;
                }
                _movedSinceOpen = true;
                CaptureSeeChangesRow();
                return CallResult.Nothing;
            }
        }
        int prevOrdinal = _deletedCurrent ? _deletedCursorOrdinal : _selectOrdinal;
        bool wasBof = Cursor.Bof;
        bool hadRetainedBof = _findRetainedBof;
        bool hadRetainedEof = _findRetainedEof;
        bool hadNoMatch = _noMatch;
        int nextOrdinal = wasBof ? 0 : prevOrdinal + 1;
        MoveOutcome outcome = StepCursorNextNonDeleted(ref nextOrdinal);
        if (outcome == MoveOutcome.ReachedBoundary && Cursor.Eof && _keyset.FirstLiveIndex() is int firstIdx)
        {
            _deletedCurrent = false;
            _deletedCursorOrdinal = -1;
            _deletedAddedRowIndex = -1;
            _noMatch = false;
            _findRetainedBof = false;
            _findRetainedEof = false;
            _addedRowIndex = firstIdx;
            _addedRowBof = false;
            _addedRowEof = false;
            _selectOrdinal = (int)Math.Max(0, Cursor.RecordCount) + firstIdx;
            _movedSinceOpen = true;
            CaptureSeeChangesRow();
            return CallResult.Nothing;
        }
        CallResult result = Moved(outcome, fromMoveNext: true);
        if (result.Failure is null)
        {
            _deletedCurrent = false;
            _deletedCursorOrdinal = -1;
            _deletedAddedRowIndex = -1;
            _addedRowBof = false;
            if (outcome == MoveOutcome.ReachedBoundary && Cursor.Eof && (hadRetainedBof || hadRetainedEof))
            {
                // evidence/r-q119-dao-find-seek-recovery/find-miss-recovery-accdb, find-miss-recovery-mdb (calls 1802, 2382):
                // stepping past EOF from a FindLast miss started at BOF retains BOF=True alongside EOF=True and keeps NoMatch=True.
                _findRetainedBof = hadRetainedBof;
                _findRetainedEof = false;
                _noMatch = hadNoMatch;
            }
            else
            {
                _findRetainedBof = false;
                _findRetainedEof = false;
                _noMatch = false;
            }
            _selectOrdinal = Cursor.Bof || Cursor.Eof ? -1 : nextOrdinal;
            _lastRowViaDirectMoveLast = false;
            if (_selectOrdinal > 0)
            {
                _visitedIntermediateRow = true;
            }
            if (Cursor.Eof)
            {
                _familyPopulatedHere = true;
                if (_selectFamily is not null)
                {
                    _selectFamily.FullyPopulated = true;
                }
                SyncEmptyAllDeleted();
            }
            CaptureNewlyPopulatedSnapshotRows(_selectOrdinal);
        }
        else if (!_isDerived
            && outcome == MoveOutcome.Moved
            && !Cursor.Bof
            && !Cursor.Eof
            && Cursor.FetchFailure is { IsNotModelled: false, Phase: SqlPhase.Fetch, Number: AceError.ExpressionTooComplex })
        {
            // r-sql-1/union-error-order (706a77244a.a1 ue2 #20[1].3, ue3 #30[4].3):
            // MoveNext into a failing UNION ALL row raises DAO 3071 while advancing the cursor onto that row;
            // keep _selectOrdinal aligned with the cursor so AbsolutePosition/PercentPosition do not drift afterward.
            _deletedCurrent = false;
            _deletedCursorOrdinal = -1;
            _deletedAddedRowIndex = -1;
            _noMatch = false;
            _selectOrdinal = nextOrdinal;
            _lastRowViaDirectMoveLast = false;
            if (_selectOrdinal > 0)
            {
                _visitedIntermediateRow = true;
            }
            CaptureNewlyPopulatedSnapshotRows(_selectOrdinal);
        }
        return result;
    }

    private CallResult MovePrevious()
    {
        if (WhereFailureGuard("MovePrevious") is { } wf)
        {
            return wf;
        }
        if ((_options & 256) != 0)
        {
            return Fail(3219, DaoErrors.InvalidOperation);
        }
        if (_appendOnly)
        {
            return MoveAppendOnly(AppendOnlyMove.Previous);
        }
        if (!_isUpdatableJoin && _deletedJoinChildRows is { Count: > 0 })
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.QueryRecordsetMoveAfterDelete", "Recordset.MovePrevious on a SELECT recordset after Delete (not recorded)"));
        }
        if (BeforeAndAfterOrAllDeletedMoveGuard() is { } guard)
        {
            return guard;
        }
        if (_deletedCurrent && _deletedAddedRowIndex >= 0)
        {
            int deletedSlot = _deletedAddedRowIndex;
            _deletedCurrent = false;
            _deletedCursorOrdinal = -1;
            _deletedAddedRowIndex = -1;
            _noMatch = false;
            if (_keyset.PrevLiveIndex(deletedSlot) is int prevIdx)
            {
                _addedRowIndex = prevIdx;
                _addedRowBof = false;
                _addedRowEof = false;
                _selectOrdinal = (int)Math.Max(0, Cursor.RecordCount) + prevIdx;
                _movedSinceOpen = true;
                CaptureSeeChangesRow();
                return CallResult.Nothing;
            }
            MoveOutcome toCursorLastOutcome = StepCursorLastNonDeleted(out int lastOrd);
            if (Cursor.FetchFailure is null
                && toCursorLastOutcome is MoveOutcome.NoCurrentRecord or MoveOutcome.ReachedBoundary
                && (Cursor.Bof || Cursor.Eof))
            {
                _addedRowIndex = -1;
                _addedRowEof = false;
                _selectOrdinal = -1;
                if (_keyset.HasLiveAddedRows)
                {
                    _addedRowBof = true;
                }
                else
                {
                    _addedRowBof = false;
                    _emptyAllDeleted = true;
                }
                _movedSinceOpen = true;
                CaptureSeeChangesRow();
                return CallResult.Nothing;
            }
            CallResult toCursorLast = Moved(toCursorLastOutcome);
            if (toCursorLast.Failure is null)
            {
                _addedRowIndex = -1;
                _addedRowBof = false;
                _addedRowEof = false;
                _selectOrdinal = Cursor.Bof || Cursor.Eof ? -1 : lastOrd;
                SyncEmptyAllDeleted();
            }
            return toCursorLast;
        }
        if (_addedRowBof)
        {
            return RecordsetType == 8 ? Fail(3219, DaoErrors.InvalidOperation) : Fail(3021, DaoErrors.NoCurrentRecord);
        }
        bool atAddedOrCursorEof = _addedRowEof || (_addedRowIndex < 0 && Cursor.Eof && !Cursor.Bof);
        if (_keyset.HasLiveAddedRows && (_addedRowIndex >= 0 || atAddedOrCursorEof))
        {
            if (RecordsetType == 8)
            {
                return Fail(3219, DaoErrors.InvalidOperation);
            }
            if (atAddedOrCursorEof && _keyset.LastLiveIndex() is int lastIdx)
            {
                _noMatch = false;
                _addedRowBof = false;
                _addedRowEof = false;
                _addedRowIndex = lastIdx;
                _selectOrdinal = (int)Math.Max(0, Cursor.RecordCount) + lastIdx;
                _movedSinceOpen = true;
                CaptureSeeChangesRow();
                return CallResult.Nothing;
            }
            if (_addedRowIndex >= 0 && _keyset.PrevLiveIndex(_addedRowIndex) is int prevIdx)
            {
                _noMatch = false;
                _addedRowBof = false;
                _addedRowIndex = prevIdx;
                _selectOrdinal = (int)Math.Max(0, Cursor.RecordCount) + prevIdx;
                _movedSinceOpen = true;
                CaptureSeeChangesRow();
                return CallResult.Nothing;
            }
            MoveOutcome toLast = StepCursorLastNonDeleted(out int rawLast);
            if (Cursor.FetchFailure is null
                && toLast is MoveOutcome.NoCurrentRecord or MoveOutcome.ReachedBoundary
                && (Cursor.Bof || Cursor.Eof))
            {
                // BUG-CRB-066 (R-CURSOR-1 CUR-POS): stepping backward from the first added row when 0 surviving base
                // rows exist succeeds (S_OK) and enters BOF = True, EOF = False via _addedRowBof.
                _noMatch = false;
                _addedRowIndex = -1;
                _addedRowEof = false;
                _addedRowBof = true;
                _selectOrdinal = -1;
                _movedSinceOpen = true;
                CaptureSeeChangesRow();
                return CallResult.Nothing;
            }
            CallResult lastRes = Moved(toLast);
            if (lastRes.Failure is null)
            {
                _noMatch = false;
                _addedRowIndex = -1;
                _addedRowBof = false;
                _addedRowEof = false;
                _selectOrdinal = Cursor.Bof || Cursor.Eof ? -1 : rawLast;
                SyncEmptyAllDeleted();
            }
            return lastRes;
        }
        int prevOrdinal = _deletedCurrent ? _deletedCursorOrdinal : _selectOrdinal;
        bool wasEof = Cursor.Eof;
        bool hadRetainedBof = _findRetainedBof;
        bool hadRetainedEof = _findRetainedEof;
        bool hadNoMatch = _noMatch;
        int prevOrd = wasEof ? (int)Math.Max(0, Cursor.RecordCount) - 1 : prevOrdinal - 1;
        MoveOutcome prevOutcome = StepCursorPreviousNonDeleted(ref prevOrd);
        CallResult result = Moved(prevOutcome);
        if (result.Failure is null)
        {
            _deletedCurrent = false;
            _deletedCursorOrdinal = -1;
            _deletedAddedRowIndex = -1;
            _addedRowBof = false;
            if (prevOutcome == MoveOutcome.ReachedBoundary && Cursor.Bof && (hadRetainedBof || hadRetainedEof))
            {
                // evidence/r-q119-dao-find-seek-recovery/find-miss-recovery-accdb, find-miss-recovery-mdb (calls 1875, 2455):
                // stepping before BOF from a FindFirst miss started at EOF retains EOF=True alongside BOF=True and keeps NoMatch=True.
                _findRetainedEof = hadRetainedEof;
                _findRetainedBof = false;
                _noMatch = hadNoMatch;
            }
            else
            {
                _findRetainedBof = false;
                _findRetainedEof = false;
                _noMatch = false;
            }
            _selectOrdinal = Cursor.Bof || Cursor.Eof ? -1 : prevOrd;
            _lastRowViaDirectMoveLast = false;
            if (_selectOrdinal > 0)
            {
                _visitedIntermediateRow = true;
            }
            SyncEmptyAllDeleted();
        }
        return result;
    }

    private bool IsDeletedCursorRow(int rawOrdinal)
    {
        if (_isSingleTableRowSelect)
        {
            return (_deletedOrdinals is { Count: > 0 } && _deletedOrdinals.Contains(rawOrdinal))
                || (_deletedRows is { Count: > 0 } && CurrentCursorSingleTableRowId() is { } rid && _deletedRows.Contains(rid));
        }
        if (_isUpdatableJoin && (_deletedOrdinals is { Count: > 0 } || _deletedJoinChildRows is { Count: > 0 }))
        {
            if (_deletedOrdinals is { Count: > 0 } && _deletedOrdinals.Contains(rawOrdinal))
            {
                return true;
            }
            if (_deletedJoinChildRows is { Count: > 0 })
            {
                PositionJoinCursorSources();
                return (((IExpressionRow)Cursor).Source(_joinChildSource) as RowReader)?.Current is { } childRid
                    && _deletedJoinChildRows.Contains(childRid);
            }
        }
        return false;
    }

    private MoveOutcome StepCursorFirstNonDeleted(out int rawOrdinal)
    {
        _directReaderOrdinal = -1;
        Database.Sql.ClearLastLinkedError();
        rawOrdinal = 0;
        MoveOutcome outcome = Cursor.MoveFirst();
        while (outcome is MoveOutcome.Moved or MoveOutcome.ReachedBoundary
            && !Cursor.Bof && !Cursor.Eof
            && IsDeletedCursorRow(rawOrdinal))
        {
            Database.Sql.ClearLastLinkedError();
            outcome = Cursor.MoveNext();
            rawOrdinal++;
        }
        return outcome;
    }

    private MoveOutcome StepCursorLastNonDeleted(out int rawOrdinal)
    {
        _directReaderOrdinal = -1;
        Database.Sql.ClearLastLinkedError();
        MoveOutcome outcome = Cursor.MoveLast();
        rawOrdinal = (int)Math.Max(0, Cursor.RecordCount - 1);
        while (outcome is MoveOutcome.Moved or MoveOutcome.ReachedBoundary
            && !Cursor.Bof && !Cursor.Eof
            && IsDeletedCursorRow(rawOrdinal))
        {
            Database.Sql.ClearLastLinkedError();
            outcome = Cursor.MovePrevious();
            rawOrdinal--;
        }
        return outcome;
    }

    private MoveOutcome StepCursorNextNonDeleted(ref int rawOrdinal)
    {
        _directReaderOrdinal = -1;
        Database.Sql.ClearLastLinkedError();
        MoveOutcome outcome = Cursor.MoveNext();
        while (outcome is MoveOutcome.Moved or MoveOutcome.ReachedBoundary
            && !Cursor.Bof && !Cursor.Eof
            && IsDeletedCursorRow(rawOrdinal))
        {
            Database.Sql.ClearLastLinkedError();
            outcome = Cursor.MoveNext();
            rawOrdinal++;
        }
        return outcome;
    }

    private MoveOutcome StepCursorPreviousNonDeleted(ref int rawOrdinal)
    {
        _directReaderOrdinal = -1;
        Database.Sql.ClearLastLinkedError();
        MoveOutcome outcome = Cursor.MovePrevious();
        while (outcome is MoveOutcome.Moved or MoveOutcome.ReachedBoundary
            && !Cursor.Bof && !Cursor.Eof
            && IsDeletedCursorRow(rawOrdinal))
        {
            Database.Sql.ClearLastLinkedError();
            outcome = Cursor.MovePrevious();
            rawOrdinal--;
        }
        return outcome;
    }

    private CallResult LockEditsValue() => RecordsetType == 2
        ? Bool(_pessimistic)
        : Fail(3251, DaoErrors.NotSupportedForType);

    private CallResult SetLockEdits(nint value)
    {
        if (RecordsetType != 2)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.Edit.LockEditsType", $"LockEdits put on a type {RecordsetType} SELECT recordset (not recorded)"));
        }
        if (HasPendingEdit && (_joinFrames is not null || _distinctRowEditSource >= 0 || _isUpdatableJoin))
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.Edit.LockEditsDuringEdit", "LockEdits put with an edit pending on a multi-table SELECT recordset (not recorded)"));
        }
        if (Args.TypeOf(value) != VarType.Bool || Args.Bool(value, omitted: false) is not bool pessimistic)
        {
            return CallResult.Fail(Failure.NotImplemented("LockEdits put of a value that is not Boolean"));
        }
        // evidence/r-q114-engine-edges/dao-getrows-unshrunk-and-lockedits-accdb (f7d888ee03.a1 calls 38..60):
        // Single-table SELECT dynaset (type 2) accepts Boolean LockEdits puts during active Edit and AddNew,
        // preserving EditMode (1 or 2) and allowing AddNew + LockEdits change + Update to succeed.
        if (_frame is { Mode: EditMode.Edit } && pessimistic != _pessimistic)
        {
            _lockEditsChangedDuringEdit = true;
        }
        _pessimistic = pessimistic;
        if (_frame is { } frame)
        {
            frame.LockEdits = pessimistic;
        }
        if (_joinFrames is { } jf)
        {
            if (jf[0] is { } jf0)
            {
                jf0.LockEdits = pessimistic;
            }
            if (jf[1] is { } jf1)
            {
                jf1.LockEdits = pessimistic;
            }
        }
        return CallResult.Nothing;
    }

    private CallResult GetBookmark()
    {
        if (WhereFailureGuard("Bookmark") is { } wf)
        {
            return wf;
        }
        if (RecordsetType == 8 || !RecordsetOptions.Bookmarkable(RecordsetType, _options))
        {
            return Fail(3219, DaoErrors.InvalidOperation);
        }
        if (IsUnionSnapshot)
        {
            // r-dao-1b/recordset-members-query-snapshot call 12: saved UNION snapshot Bookmark at row 0 is 01000000.
            if (_selectOrdinal == 0 && !_deletedCurrent && !IsAtBof && !IsAtEof)
            {
                return Bytes(BitConverter.GetBytes(1));
            }
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetBookmark",
                "Recordset.Bookmark on a saved UNION snapshot after movement or without a current row (not recorded)"));
        }
        if ((Database.Profile.IsAce || Database.Profile.Format == FileFormat.Jet4) && !_isDerived && _isSingleTableRowSelect && _hasOrderBy && RecordsetType == 4 && _options == 0 && !_appendOnly && Plan.Parameters.Count == 0)
        {
            if (_deletedCurrent || IsAtBof || IsAtEof || _selectOrdinal < 0)
            {
                return Fail(3021, DaoErrors.NoCurrentRecord);
            }
            if (_selectOrdinal == 0)
            {
                // r-q24-bookmarks/q4-dyn-beside-select-snapshot, r2-q1-snap-w-beside-queries,
                // r-txn-1b/rs-types-after-rollback, r-wire/ident-clone-sharing calls 12, 13, 21,
                // evidence/r-q94-ready-gate/maxlocksperfile-and-copyfromrecordset-shape-accdb (53113f13f1.a1 calls 198 ACCDB, 352 MDB):
                // ordered single-table ACCDB/Jet 4 MDB SELECT snapshot Bookmark at row 0 is 01000000.
                _rowZeroBookmarked = true;
                if (_selectFamily is not null)
                {
                    _selectFamily.RowZeroBookmarked = true;
                }
                return Bytes(BitConverter.GetBytes(1));
            }
            bool rowZeroSeen = _rowZeroBookmarked || _selectFamily is { RowZeroBookmarked: true };
            if (!IsMdb && rowZeroSeen && _lastRowViaDirectMoveLast && _selectOrdinal > 0 && _selectOrdinal == (int)Cursor.RecordCount - 1)
            {
                // r-wire/ident-clone-sharing call 20: after row 0's bookmark (01000000) was read and MoveLast
                // positioned directly from row 0 onto the last row, Bookmark returns 02000000.
                return Bytes(BitConverter.GetBytes(2));
            }
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetBookmark",
                "Recordset.Bookmark on an ordered SELECT snapshot at an intermediate row, after walking intermediate rows, or before row 0 was bookmarked (not recorded)"));
        }
        if (!IsMdb && !_isDerived && _isSingleTableRowSelect && !_hasOrderBy && !_hasWhere && !HasGroupBy
            && Plan.Predicate == SelectPredicate.All && Plan.Parameters.Count == 0
            && RecordsetType == 4 && _options == 0 && !_appendOnly
            && _queryEntry is null && !FromTempQueryDef && _selectFamily is null
            && ReferenceEquals(PrimarySession, Database.Session)
            && Plan.Sources.Count == 1 && Plan.Sources[0].Table is { } snapTable
            && DatabaseObject.IsRecordedSnapshotSchema(snapTable)
            && !DatabaseObject.IsLong1Or2Snapshot(snapTable)
            && Plan.Columns.Count > 0 && Plan.Columns.All(static c => c.Origin == ColumnOrigin.BaseColumn)
            && !(Plan.Columns.Count is 1 or 2 && Plan.Columns.All(static c => c.SourceColumn?.Column.TypeCode == NativeTypes.Long))
            && !Database.Engine.HasOpenTempAllocations
            && !Database.Engine.HasOtherOpenSelectRecordsets(this))
        {
            if (_deletedCurrent || IsAtBof || IsAtEof || _selectOrdinal < 0)
            {
                return Fail(3021, DaoErrors.NoCurrentRecord);
            }
            if (_selectOrdinal == 0)
            {
                // r-q24-bookmarks/r2-q1-snap-w-beside-queries call 16: unordered single-table ACCDB SELECT snapshot
                // over a 0x0300-class table (W) with no open table-opened temp-page neighbours returns 00070000 at row 0.
                return Bytes(BitConverter.GetBytes(0x00000700u));
            }
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetBookmark",
                "Recordset.Bookmark on an unordered SELECT snapshot past row 0 (not recorded)"));
        }
        if (!_isSingleTableRowSelect || _appendOnly || RecordsetType != 2)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetBookmark",
                $"Recordset.Bookmark on a type {RecordsetType} non-single-table SELECT recordset (not recorded)"));
        }
        if (_deletedCurrent || IsAtBof || IsAtEof || _selectOrdinal < 0)
        {
            return Fail(3021, DaoErrors.NoCurrentRecord);
        }
        if (IsDeletedCursorRow(_selectOrdinal))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetBookmarkDeleted",
                "Recordset.Bookmark get when the current row was deleted by a sibling clone (not recorded)"));
        }
        return Bytes(KeysetBookmark.Encode(KeysetBookmark.FirstBase, _selectOrdinal));
    }

    private CallResult SetBookmark(nint value)
    {
        if (RecordsetType == 8 || !RecordsetOptions.Bookmarkable(RecordsetType, _options))
        {
            return Fail(3219, DaoErrors.InvalidOperation);
        }
        bool recordedOrderedSnapshot = (Database.Profile.IsAce || Database.Profile.Format == FileFormat.Jet4)
            && !_isDerived
            && _isSingleTableRowSelect
            && _hasOrderBy
            && RecordsetType == 4
            && _options == 0
            && !_appendOnly
            && Plan.Parameters.Count == 0;
        if (recordedOrderedSnapshot)
        {
            // evidence/r-q94-ready-gate/maxlocksperfile-and-copyfromrecordset-shape-accdb (53113f13f1.a1 calls 198-204 ACCDB, 352-358 MDB):
            // restoring the row-0 bookmark (01000000) on an ordered single-table ACCDB or Jet 4 MDB SELECT snapshot
            // repositions from EOF or another row back to row 0.
            NativeVariant snapDeref = ByRefValues.Dereference(Args.Cell(value));
            NativeVariant* snapCell = &snapDeref;
            if ((VarType)snapCell->Vt != (VarType.Array | VarType.UI1) || snapCell->Pointer == 0)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.QueryRecordsetBookmarkArg",
                    $"Recordset.Bookmark put with {(VarType)snapCell->Vt} argument on an ordered SELECT snapshot (not recorded)"));
            }
            (int Lower, int Count)[] snapShape = SafeArrays.Shape(snapCell->Pointer);
            if (snapShape.Length != 1 || snapShape[0].Lower != 0 || snapShape[0].Count != 4)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.QueryRecordsetBookmarkShape",
                    "Recordset.Bookmark put with non-4-byte array on an ordered SELECT snapshot (not recorded)"));
            }
            ReadOnlySpan<byte> snapBytes = new((byte*)SafeArrays.ElementPointer(snapCell->Pointer, 0), 4);
            bool rowZeroSeen = _rowZeroBookmarked || _selectFamily is { RowZeroBookmarked: true };
            if (BitConverter.ToInt32(snapBytes) != 1 || !rowZeroSeen)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.QueryRecordsetBookmarkValue",
                    "Recordset.Bookmark put on an ordered SELECT snapshot with a bookmark other than the read row-0 bookmark (not recorded)"));
            }
            CallResult snapMove = MoveCursorToOrdinal(0);
            if (snapMove.Failure is not null)
            {
                return snapMove;
            }
            if (Cursor.Eof)
            {
                return Fail(3021, DaoErrors.NoCurrentRecord);
            }
            _deletedCurrent = false;
            _addedRowIndex = -1;
            _addedRowBof = false;
            _addedRowEof = false;
            _noMatch = false;
            _lastRowViaDirectMoveLast = false;
            _selectOrdinal = 0;
            _movedSinceOpen = true;
            return CallResult.Nothing;
        }
        if (!_isSingleTableRowSelect || _appendOnly || RecordsetType != 2)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetBookmark",
                $"Recordset.Bookmark put on a type {RecordsetType} non-single-table SELECT recordset (not recorded)"));
        }
        NativeVariant deref = ByRefValues.Dereference(Args.Cell(value));
        NativeVariant* cell = &deref;
        if ((VarType)cell->Vt != (VarType.Array | VarType.UI1) || cell->Pointer == 0)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetBookmarkArg",
                $"Recordset.Bookmark put with {(VarType)cell->Vt} argument on a SELECT dynaset (not recorded)"));
        }
        (int Lower, int Count)[] shape = SafeArrays.Shape(cell->Pointer);
        if (shape.Length != 1 || shape[0].Lower != 0 || shape[0].Count != 4)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetBookmarkShape",
                "Recordset.Bookmark put with non-4-byte array on a SELECT dynaset (not recorded)"));
        }
        ReadOnlySpan<byte> bytes = new((byte*)SafeArrays.ElementPointer(cell->Pointer, 0), 4);
        if (KeysetBookmark.Decode(bytes, KeysetBookmark.FirstBase) is not int target)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetBookmarkValue",
                "Recordset.Bookmark put with invalid bookmark bytes on a SELECT dynaset (not recorded)"));
        }
        if (_deletedOrdinals is { Count: > 0 } && _deletedOrdinals.Contains(target))
        {
            // r-q74-lab-ready-gate/com-stream-dao-readonly-find-olechunk-accdb 09ce34c140.a1 calls 244-257:
            // Bookmark put targeting a row deleted by a sibling Clone fails DAO 3167 and leaves no current record (3021),
            // including when the Clone has not moved/populated its own cursor before the sibling deleted the row.
            DiscardEditFrame();
            DiscardComplexChildStage();
            _deletedCurrent = true;
            _deletedCursorOrdinal = target;
            _deletedAddedRowIndex = -1;
            _addedRowIndex = -1;
            _addedRowBof = false;
            _addedRowEof = false;
            _noMatch = false;
            return Fail(3167, DaoErrors.RecordDeleted);
        }
        // Populate via family when eligible, and if target is at or beyond the rows materialized locally
        // on this cursor (such as a partially populated clone with added slots), walk through target or EOF
        // before deciding whether target is a base row or an added slot (II-32; r-q74-lab-ready-gate).
        EnsureFamilyPopulation();
        int prevOrdinal = _selectOrdinal;
        bool prevMoved = _movedSinceOpen;
        bool prevOnAddedRow = IsOnAddedRow;
        bool prevBof = Cursor.Bof;
        void RestoreCursorPosition()
        {
            if (prevOnAddedRow)
            {
                if (Cursor.RecordCount > 0 && Cursor.MoveLast() is MoveOutcome.Moved or MoveOutcome.ReachedBoundary)
                {
                    _ = Cursor.MoveNext();
                }
            }
            else if (prevMoved && prevOrdinal >= 0 && prevOrdinal < Cursor.RecordCount)
            {
                _ = MoveCursorToOrdinal(prevOrdinal);
            }
            else if ((prevBof || !prevMoved) && Cursor.RecordCount > 0 && Cursor.MoveFirst() == MoveOutcome.Moved)
            {
                _ = Cursor.MovePrevious();
            }
        }

        CallResult moveRes = MoveCursorToOrdinal(target);
        if (moveRes.Failure is not null)
        {
            RestoreCursorPosition();
            return moveRes;
        }
        if (!Cursor.Eof)
        {
            if (_deletedRows is not null && CurrentCursorSingleTableRowId() is RowId targetRowId && _deletedRows.Contains(targetRowId))
            {
                // r-q74-lab-ready-gate/com-stream-dao-readonly-find-olechunk-accdb 09ce34c140.a1 calls 244-257:
                // Bookmark put targeting a row deleted by a sibling Clone fails DAO 3167 and leaves no current record (3021).
                DiscardEditFrame();
                DiscardComplexChildStage();
                _deletedCurrent = true;
                _deletedCursorOrdinal = target;
                _deletedAddedRowIndex = -1;
                _addedRowIndex = -1;
                _addedRowBof = false;
                _addedRowEof = false;
                _noMatch = false;
                return Fail(3167, DaoErrors.RecordDeleted);
            }
            DiscardEditFrame();
            DiscardComplexChildStage();
            _deletedCurrent = false;
            _addedRowIndex = -1;
            _addedRowBof = false;
            _addedRowEof = false;
            _findRetainedBof = false;
            _findRetainedEof = false;
            _noMatch = false;
            _selectOrdinal = target;
            _movedSinceOpen = true;
            CaptureSeeChangesRow();
            return CallResult.Nothing;
        }
        long cursorCount = Cursor.RecordCount;
        int addedIdx = (int)(target - cursorCount);
        if (addedIdx >= 0 && addedIdx < _keyset.SlotCount)
        {
            if (_keyset.SlotAt(addedIdx) is null)
            {
                // r-q74-lab-ready-gate/com-stream-dao-readonly-find-olechunk-accdb 09ce34c140.a1 calls 244-257:
                // Deleted added-row bookmark also leaves no current record (3021) and clears pending edit state.
                DiscardEditFrame();
                DiscardComplexChildStage();
                _deletedCurrent = true;
                _deletedCursorOrdinal = -1;
                _deletedAddedRowIndex = addedIdx;
                _addedRowIndex = -1;
                _addedRowBof = false;
                _addedRowEof = false;
                _noMatch = false;
                return Fail(3167, DaoErrors.RecordDeleted);
            }
            DiscardEditFrame();
            DiscardComplexChildStage();
            _deletedCurrent = false;
            _addedRowIndex = addedIdx;
            _addedRowBof = false;
            _addedRowEof = false;
            _findRetainedBof = false;
            _findRetainedEof = false;
            _noMatch = false;
            _selectOrdinal = target;
            _movedSinceOpen = true;
            CaptureSeeChangesRow();
            return CallResult.Nothing;
        }
        RestoreCursorPosition();
        return CallResult.Fail(Failure.NotModelled(
            "NotModelled.QueryRecordsetBookmarkRange",
            "Recordset.Bookmark put with out-of-range bookmark on a SELECT dynaset (not recorded)"));
    }

    private CallResult MoveCursorToOrdinal(int target)
    {
        _directReaderOrdinal = -1;
        Database.Sql.ClearLastLinkedError();
        if (Cursor.TryJumpToObserved(target))
        {
            return CallResult.Nothing;
        }
        MoveOutcome m = Cursor.MoveFirst();
        if (Cursor.FetchFailure is { } fetch1)
        {
            if (SelectRoute.TryLinkedTargetFailure(Database, fetch1, this) is { } linked1)
            {
                return linked1;
            }
            return CallResult.Fail(fetch1.IsNotModelled ? Failure.NotModelled(fetch1.NotModelled!, fetch1.Message) : Failure.Dao(fetch1.Number, Source, fetch1.Message));
        }
        if (m is not (MoveOutcome.Moved or MoveOutcome.ReachedBoundary))
        {
            return Moved(m);
        }
        if (target > 0)
        {
            Database.Sql.ClearLastLinkedError();
            m = Cursor.Move(target);
            if (Cursor.FetchFailure is { } fetch2)
            {
                if (SelectRoute.TryLinkedTargetFailure(Database, fetch2, this) is { } linked2)
                {
                    return linked2;
                }
                return CallResult.Fail(fetch2.IsNotModelled ? Failure.NotModelled(fetch2.NotModelled!, fetch2.Message) : Failure.Dao(fetch2.Number, Source, fetch2.Message));
            }
            if (m is not (MoveOutcome.Moved or MoveOutcome.ReachedBoundary))
            {
                return Moved(m);
            }
        }
        return CallResult.Nothing;
    }

    private CallResult LastModified() => _lastModifiedRow is { } bytes
        ? Bytes(bytes)
        : IsUnionSnapshot
            ? Fail(3251, DaoErrors.NotSupportedForType)
            : CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetLastModified",
                $"Recordset.LastModified before an edit or on a type {RecordsetType} SELECT recordset (not recorded)"));

    private static CallResult Bytes(byte[] bytes)
    {
        nint array = SafeArrays.Create(VarType.UI1, (0, bytes.Length));
        bytes.CopyTo(new Span<byte>(SafeArrays.ElementPointer(array, 0), bytes.Length));
        return CallResult.Of(OwnedVariant.TakeArray(array, VarType.UI1));
    }

    private CallResult FindRow(FindDirection direction, nint argument)
    {
        if (WhereFailureGuard($"Find{direction}") is { } wf)
        {
            return wf;
        }
        if (Plan.IsCrosstab || (RecordsetType is not (2 or 4 or 8) && (_options & 256) == 0))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetFind",
                $"Recordset.Find{direction} on a crosstab or unsupported-type ({RecordsetType}) SELECT recordset is not recorded"));
        }
        ReadOnlySpan<char> text = argument != 0 && Args.TypeOf(argument) == VarType.Bstr
            ? Bstrs.Chars(Args.Cell(argument)->Pointer)
            : (Args.Text(argument) ?? "").AsSpan();
        if (RecordsetType == 8 || (_options & 256) != 0)
        {
            // evidence/r-q119-dao-find-seek-recovery/find-miss-recovery-accdb, find-miss-recovery-mdb:
            // ForwardOnly (8) raises 3219 before parse on FindFirst/FindLast, and parses/binds first (3070/3077)
            // on FindNext/FindPrevious before raising 3219.
            if (direction is FindDirection.Next or FindDirection.Previous)
            {
                ExpressionEvaluator? foCriteria = BindSelectCriteria(text, out ExpressionFailure? foFail);
                if (foFail is { IsNotModelled: true })
                {
                    return CallResult.Fail(Failure.NotModelled(foFail.NotModelled!, foFail.Message));
                }
                if (foCriteria is null && foFail is { Phase: not ExpressionPhase.Admit })
                {
                    return Fail(foFail.Number, foFail.Message);
                }
            }
            return Fail(3219, DaoErrors.InvalidOperation);
        }

        bool isEffectivelyEmpty = !_keyset.HasLiveAddedRows && (_emptyAllDeleted || _selectBeforeAndAfter || (IsAtBof && IsAtEof));
        if (isEffectivelyEmpty && direction is FindDirection.First or FindDirection.Last)
        {
            // evidence/r-q119-dao-find-seek-recovery/find-empty-args-seek-accdb, find-empty-args-seek-mdb (empS2/empS4):
            // FindFirst and FindLast short-circuit on an empty SELECT recordset before criteria parse/bind, setting NoMatch=True.
            DiscardPendingFindEdits();
            _noMatch = true;
            _findRetainedBof = false;
            _findRetainedEof = false;
            return CallResult.Nothing;
        }

        bool savedAtBof = IsAtBof;
        bool savedAtEof = IsAtEof;
        bool savedRetainedBof = _findRetainedBof;
        bool savedRetainedEof = _findRetainedEof;
        int savedOrdinal = _selectOrdinal;
        bool savedDeletedCurrent = _deletedCurrent;
        int savedDeletedCursorOrd = _deletedCursorOrdinal;
        int savedDeletedAddedIdx = _deletedAddedRowIndex;
        bool savedAtAddedRow = IsOnAddedRow;
        int savedAddedIndex = _addedRowIndex;
        bool savedAddedBof = _addedRowBof;
        bool savedAddedEof = _addedRowEof;
        bool savedEmptyAllDeleted = _emptyAllDeleted;

        ExpressionEvaluator? criteria = BindSelectCriteria(text, out ExpressionFailure? exprFailure);
        if (criteria is null)
        {
            if (exprFailure!.IsNotModelled)
            {
                return CallResult.Fail(Failure.NotModelled(exprFailure.NotModelled!, exprFailure.Message));
            }
            DiscardPendingFindEdits();
            bool isAdmitOnly = exprFailure is { IsNotModelled: false, Phase: ExpressionPhase.Admit, Number: 3001 };
            if (isAdmitOnly && !HasSelectFindCandidates(direction, savedAtBof, savedAtEof, savedOrdinal, savedDeletedCurrent, savedDeletedCursorOrd, savedDeletedAddedIdx, savedAtAddedRow, savedAddedIndex, isEffectivelyEmpty))
            {
                // evidence/r-q119-dao-find-seek-recovery/find-empty-args-seek-accdb, find-empty-args-seek-mdb (fargS2/fargS4):
                // non-boolean value criteria (3001) succeed with NoMatch=True when FindNext/FindPrevious has 0 candidate rows.
                _noMatch = true;
                return CallResult.Nothing;
            }
            RepositionAfterFindError(
                direction,
                savedAtBof,
                savedAtEof,
                savedRetainedBof,
                savedRetainedEof,
                savedOrdinal,
                savedDeletedCurrent,
                savedDeletedCursorOrd,
                savedDeletedAddedIdx,
                savedAtAddedRow,
                savedAddedIndex,
                savedAddedBof,
                savedAddedEof,
                savedEmptyAllDeleted);
            return Fail(exprFailure.Number, exprFailure.Message);
        }

        DiscardPendingFindEdits();
        _directReaderOrdinal = -1;
        if (isEffectivelyEmpty)
        {
            _noMatch = true;
            _findRetainedBof = false;
            _findRetainedEof = false;
            return CallResult.Nothing;
        }

        if (direction is FindDirection.First or FindDirection.Next)
        {
            if (direction == FindDirection.Next && (savedAtBof || savedAtEof))
            {
                _noMatch = true;
                return CallResult.Nothing;
            }
            bool scanFromAddedRow = savedAtAddedRow;
            int scanAddedIndex = savedAddedIndex;
            if (direction == FindDirection.Next && savedDeletedCurrent && savedDeletedAddedIdx >= 0)
            {
                scanFromAddedRow = true;
                scanAddedIndex = savedDeletedAddedIdx;
            }
            int curOrdForNext = savedDeletedCurrent ? savedDeletedCursorOrd : savedOrdinal;
            int startOrd = direction == FindDirection.Next
                ? curOrdForNext + 1
                : 0;
            MoveOutcome startOutcome;
            int ord;
            if (direction == FindDirection.Next && scanFromAddedRow)
            {
                startOutcome = MoveOutcome.NoCurrentRecord;
                ord = startOrd;
            }
            else if (startOrd == 0)
            {
                startOutcome = Cursor.MoveFirst();
                ord = 0;
            }
            else
            {
                if (savedDeletedCurrent)
                {
                    if (!MoveCursorToFindStart(startOrd, out startOutcome, out CallResult? moveFailure))
                    {
                        RepositionAfterFindError(
                            direction,
                            savedAtBof,
                            savedAtEof,
                            savedRetainedBof,
                            savedRetainedEof,
                            savedOrdinal,
                            savedDeletedCurrent,
                            savedDeletedCursorOrd,
                            savedDeletedAddedIdx,
                            savedAtAddedRow,
                            savedAddedIndex,
                            savedAddedBof,
                            savedAddedEof,
                            savedEmptyAllDeleted);
                        return moveFailure!.Value;
                    }
                }
                else
                {
                    startOutcome = Cursor.MoveNext();
                }
                ord = startOrd;
            }
            if (Cursor.FetchFailure is { } fetchFirst)
            {
                return CallResult.Fail(fetchFirst.IsNotModelled ? Failure.NotModelled(fetchFirst.NotModelled!, fetchFirst.Message) : Failure.Dao(fetchFirst.Number, Source, fetchFirst.Message));
            }
            if (startOutcome is MoveOutcome.Moved or MoveOutcome.ReachedBoundary)
            {
                while (!Cursor.Eof)
                {
                    if (TestCurrentFindCursorRow(criteria, ord, out bool matched, out CallResult? rowFailure))
                    {
                        if (rowFailure is { } failRes)
                        {
                            RepositionAfterFindError(
                                direction,
                                savedAtBof,
                                savedAtEof,
                                savedRetainedBof,
                                savedRetainedEof,
                                savedOrdinal,
                                savedDeletedCurrent,
                                savedDeletedCursorOrd,
                                savedDeletedAddedIdx,
                                savedAtAddedRow,
                                savedAddedIndex,
                                savedAddedBof,
                                savedAddedEof,
                                savedEmptyAllDeleted);
                            return failRes;
                        }
                        if (matched)
                        {
                            return CallResult.Nothing;
                        }
                    }
                    MoveOutcome nextOutcome = Cursor.MoveNext();
                    if (Cursor.FetchFailure is { } fetchNext)
                    {
                        return CallResult.Fail(fetchNext.IsNotModelled ? Failure.NotModelled(fetchNext.NotModelled!, fetchNext.Message) : Failure.Dao(fetchNext.Number, Source, fetchNext.Message));
                    }
                    if (nextOutcome is not (MoveOutcome.Moved or MoveOutcome.ReachedBoundary))
                    {
                        break;
                    }
                    ord++;
                }
                if (Cursor.Eof && Cursor.FetchFailure is null)
                {
                    _familyPopulatedHere = true;
                    if (_selectFamily is not null)
                    {
                        _selectFamily.FullyPopulated = true;
                    }
                }
            }
            if ((_isSingleTableRowSelect || _isUpdatableJoin) && _keyset.HasLiveAddedRows)
            {
                int addedStart = direction == FindDirection.Next && scanFromAddedRow ? scanAddedIndex + 1 : 0;
                if (TryFindInAddedRows(criteria, addedStart, step: 1, out CallResult? addFailure))
                {
                    if (addFailure is { } failAdd)
                    {
                        RepositionAfterFindError(
                            direction,
                            savedAtBof,
                            savedAtEof,
                            savedRetainedBof,
                            savedRetainedEof,
                            savedOrdinal,
                            savedDeletedCurrent,
                            savedDeletedCursorOrd,
                            savedDeletedAddedIdx,
                            savedAtAddedRow,
                            savedAddedIndex,
                            savedAddedBof,
                            savedAddedEof,
                            savedEmptyAllDeleted);
                        return failAdd;
                    }
                    return CallResult.Nothing;
                }
            }
        }
        else
        {
            if (direction == FindDirection.Previous && (savedAtBof || savedAtEof))
            {
                _noMatch = true;
                return CallResult.Nothing;
            }

            if ((_isSingleTableRowSelect || _isUpdatableJoin) && _keyset.HasLiveAddedRows)
            {
                int? addedStart = direction == FindDirection.Last
                    ? _keyset.SlotCount - 1
                    : savedAtAddedRow
                        ? savedAddedIndex - 1
                        : (savedDeletedCurrent && savedDeletedAddedIdx >= 0 ? savedDeletedAddedIdx - 1 : null);
                if (addedStart is int startAdded && TryFindInAddedRows(criteria, startAdded, step: -1, out CallResult? addFailure))
                {
                    if (addFailure is { } failAdd)
                    {
                        RepositionAfterFindError(
                            direction,
                            savedAtBof,
                            savedAtEof,
                            savedRetainedBof,
                            savedRetainedEof,
                            savedOrdinal,
                            savedDeletedCurrent,
                            savedDeletedCursorOrd,
                            savedDeletedAddedIdx,
                            savedAtAddedRow,
                            savedAddedIndex,
                            savedAddedBof,
                            savedAddedEof,
                            savedEmptyAllDeleted);
                        return failAdd;
                    }
                    return CallResult.Nothing;
                }
            }

            MoveOutcome backOutcome;
            int backOrd;
            if (direction == FindDirection.Last || savedAtAddedRow || (savedDeletedCurrent && savedDeletedAddedIdx >= 0))
            {
                backOutcome = Cursor.MoveLast();
                if (Cursor.FetchFailure is null)
                {
                    _familyPopulatedHere = true;
                    if (_selectFamily is not null)
                    {
                        _selectFamily.FullyPopulated = true;
                    }
                }
                backOrd = (int)Math.Max(0, Cursor.RecordCount - 1);
            }
            else
            {
                int curOrdForPrev = savedDeletedCurrent ? savedDeletedCursorOrd : savedOrdinal;
                if (curOrdForPrev <= 0)
                {
                    backOutcome = MoveOutcome.NoCurrentRecord;
                    backOrd = -1;
                }
                else if (savedDeletedCurrent)
                {
                    backOrd = curOrdForPrev - 1;
                    if (!MoveCursorToFindStart(backOrd, out backOutcome, out CallResult? moveBackFailure))
                    {
                        RepositionAfterFindError(
                            direction,
                            savedAtBof,
                            savedAtEof,
                            savedRetainedBof,
                            savedRetainedEof,
                            savedOrdinal,
                            savedDeletedCurrent,
                            savedDeletedCursorOrd,
                            savedDeletedAddedIdx,
                            savedAtAddedRow,
                            savedAddedIndex,
                            savedAddedBof,
                            savedAddedEof,
                            savedEmptyAllDeleted);
                        return moveBackFailure!.Value;
                    }
                    if (Cursor.Eof && Cursor.RecordCount > 0)
                    {
                        backOutcome = Cursor.MoveLast();
                        backOrd = (int)Math.Max(0, Cursor.RecordCount - 1);
                    }
                }
                else
                {
                    backOutcome = Cursor.MovePrevious();
                    backOrd = curOrdForPrev - 1;
                }
            }
            if (Cursor.FetchFailure is { } fetchBackStart)
            {
                return CallResult.Fail(fetchBackStart.IsNotModelled ? Failure.NotModelled(fetchBackStart.NotModelled!, fetchBackStart.Message) : Failure.Dao(fetchBackStart.Number, Source, fetchBackStart.Message));
            }
            if (backOutcome is MoveOutcome.Moved or MoveOutcome.ReachedBoundary)
            {
                while (!Cursor.Bof && !Cursor.Eof)
                {
                    if (TestCurrentFindCursorRow(criteria, backOrd, out bool matched, out CallResult? rowFailure))
                    {
                        if (rowFailure is { } failRes)
                        {
                            RepositionAfterFindError(
                                direction,
                                savedAtBof,
                                savedAtEof,
                                savedRetainedBof,
                                savedRetainedEof,
                                savedOrdinal,
                                savedDeletedCurrent,
                                savedDeletedCursorOrd,
                                savedDeletedAddedIdx,
                                savedAtAddedRow,
                                savedAddedIndex,
                                savedAddedBof,
                                savedAddedEof,
                                savedEmptyAllDeleted);
                            return failRes;
                        }
                        if (matched)
                        {
                            return CallResult.Nothing;
                        }
                    }
                    backOutcome = Cursor.MovePrevious();
                    if (Cursor.FetchFailure is { } fetchBackNext)
                    {
                        return CallResult.Fail(fetchBackNext.IsNotModelled ? Failure.NotModelled(fetchBackNext.NotModelled!, fetchBackNext.Message) : Failure.Dao(fetchBackNext.Number, Source, fetchBackNext.Message));
                    }
                    if (backOutcome is not (MoveOutcome.Moved or MoveOutcome.ReachedBoundary))
                    {
                        break;
                    }
                    backOrd--;
                }
            }
        }

        // evidence/r-q119-dao-find-seek-recovery/find-miss-recovery-accdb, find-miss-recovery-mdb:
        // NoMatch positions at row 0 for FindFirst, last row for FindLast (retaining prior BOF/EOF),
        // and restores prior position for FindNext/FindPrevious.
        RestoreNoMatchPosition(
            direction,
            savedAtBof,
            savedAtEof,
            savedRetainedBof,
            savedRetainedEof,
            savedOrdinal,
            savedDeletedCurrent,
            savedDeletedCursorOrd,
            savedDeletedAddedIdx,
            savedAtAddedRow,
            savedAddedIndex,
            savedAddedBof,
            savedAddedEof,
            savedEmptyAllDeleted);
        return CallResult.Nothing;
    }

    private bool MoveCursorToFindStart(int target, out MoveOutcome outcome, out CallResult? failure)
    {
        failure = null;
        outcome = Cursor.MoveFirst();
        if (Cursor.FetchFailure is { } fetch1)
        {
            failure = CallResult.Fail(fetch1.IsNotModelled ? Failure.NotModelled(fetch1.NotModelled!, fetch1.Message) : Failure.Dao(fetch1.Number, Source, fetch1.Message));
            return false;
        }
        if (outcome is not (MoveOutcome.Moved or MoveOutcome.ReachedBoundary) || target <= 0)
        {
            return true;
        }
        outcome = Cursor.Move(target);
        if (Cursor.FetchFailure is { } fetch2)
        {
            failure = CallResult.Fail(fetch2.IsNotModelled ? Failure.NotModelled(fetch2.NotModelled!, fetch2.Message) : Failure.Dao(fetch2.Number, Source, fetch2.Message));
            return false;
        }
        return true;
    }

    private bool TestCurrentFindCursorRow(ExpressionEvaluator criteria, int ord, out bool matched, out CallResult? failureResult)
    {
        matched = false;
        failureResult = null;
        RowReader? isolatedFindReader = null;
        if (_isSingleTableRowSelect)
        {
            if (_isDeferredViewSnapshot && _primaryCache.PublishedSerial != _openPublishedSerial)
            {
                if (!TryResolveDeferredViewReaderForCurrentCursorPosition(out isolatedFindReader) || isolatedFindReader is null)
                {
                    return false;
                }
            }
            else
            {
                // Position SelectCursor's underlying RowReader onto the current ordinal unconditionally before criteria.Test
                // (CurrentCursorSingleTableRowId calls Cursor.Read -> Stand(row)); short-circuiting when _deletedRows is null
                // would leave _readers[0] positioned at whatever row was last read or scanned.
                RowId? currentRowId = CurrentCursorSingleTableRowId(out bool externallyDeleted);
                if (externallyDeleted)
                {
                    // evidence/r-q119-dao-find-seek-recovery/find-sql-and-deleted-accdb, find-sql-and-deleted-mdb (rsSql):
                    // A row deleted externally before a lazy dynaset keyset ever populated past row 0 is absent from the
                    // populated keyset (decreasing RecordCount and shifting later AbsolutePositions).
                    if (!_familyPopulatedHere && RecordsetType == 2 && ord > 0 && (_deletedOrdinals ??= []).Add(ord))
                    {
                        _deletedBaseCount++;
                    }
                    return false;
                }
                if ((_deletedOrdinals is { Count: > 0 } && _deletedOrdinals.Contains(ord))
                    || (currentRowId is { } rid && _deletedRows is { Count: > 0 } && _deletedRows.Contains(rid)))
                {
                    return false;
                }
            }
        }
        else
        {
            if (_deletedOrdinals is { Count: > 0 } && _deletedOrdinals.Contains(ord))
            {
                return false;
            }
            if (_isUpdatableJoin)
            {
                if (!PositionJoinCursorSources(out bool externallyDeleted) || externallyDeleted)
                {
                    return false;
                }
                if (_deletedJoinChildRows is not null
                    && (((IExpressionRow)Cursor).Source(_joinChildSource) as RowReader)?.Current is { } childRid
                    && _deletedJoinChildRows.Contains(childRid))
                {
                    return false;
                }
            }
        }
        var projectedRow = new SelectProjectedRow(Cursor, isolatedFindReader);
        RowTest tested = criteria.Test(projectedRow);
        if (projectedRow.SawDeletedRow)
        {
            return false;
        }
        if (projectedRow.ReadFailure is { } readFail)
        {
            failureResult = readFail.IsNotModelled
                ? CallResult.Fail(Failure.NotModelled(readFail.NotModelled!, readFail.Message))
                : Fail(readFail.Number, readFail.Message);
            return true;
        }
        if (tested == RowTest.Match)
        {
            _emptyAllDeleted = false;
            _deletedCurrent = false;
            _deletedCursorOrdinal = -1;
            _deletedAddedRowIndex = -1;
            _addedRowIndex = -1;
            _addedRowBof = false;
            _addedRowEof = false;
            _findRetainedBof = false;
            _findRetainedEof = false;
            _noMatch = false;
            _selectOrdinal = ord;
            _movedSinceOpen = true;
            CaptureSeeChangesRow();
            CaptureNewlyPopulatedSnapshotRows(ord);
            matched = true;
            return true;
        }
        if (tested == RowTest.Failed && criteria.LastFailure is { } evalFailure)
        {
            if (!evalFailure.IsNotModelled && evalFailure.Number == 3167)
            {
                return false;
            }
            failureResult = evalFailure.IsNotModelled
                ? CallResult.Fail(Failure.NotModelled(evalFailure.NotModelled!, evalFailure.Message))
                : Fail(evalFailure.Number, evalFailure.Message);
            return true;
        }
        return false;
    }

    private sealed class AddedJoinExpressionRow(RowReader parentReader, RowReader childReader) : IExpressionRow
    {
        private bool _hasParent;
        private bool _hasChild;

        public void Position(RowId? parent, RowId? child)
        {
            _hasParent = parent is not null;
            if (_hasParent)
            {
                parentReader.Position(parent);
            }
            _hasChild = child is not null;
            if (_hasChild)
            {
                childReader.Position(child);
            }
        }

        public IRecordCursor? Source(int source) => source switch
        {
            0 => _hasParent ? parentReader : null,
            1 => _hasChild ? childReader : null,
            _ => null,
        };

        public NativeVariant Slot(int slot) => default;
    }

    private bool TryFindInAddedRows(ExpressionEvaluator criteria, int startIndex, int step, out CallResult? failureResult)
    {
        if (_isUpdatableJoin)
        {
            return TryFindInAddedJoinRows(criteria, startIndex, step, out failureResult);
        }
        failureResult = null;
        if (startIndex < 0 || startIndex >= _keyset.SlotCount || Plan.Sources[0].Table is not { } table)
        {
            return false;
        }
        if (criteria.Program.UsesSlotInRange(0, int.MaxValue))
        {
            failureResult = CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetAddedRowExpressionFind",
                "Find on a projected expression alias over an added SELECT recordset row (not recorded)"));
            return true;
        }
        ComDatabaseSession primarySession = PrimarySession;
        ulong extent = PageAllocator.ExtentOf(primarySession.Cache, primarySession.PageCount, Database.Workspace.Transactions.OverlayOf(primarySession.Cache));
        if (RowReader.Open(new PageSource(primarySession.Cache, Database.Workspace.Transactions), primarySession.Format, table, extent, out TraversalFailure? openFailure) is not { } reader)
        {
            failureResult = CallResult.Fail(Failure.NotImplemented("Find when the table reader cannot be opened: " + openFailure?.Predicate));
            return true;
        }
        try
        {
            for (int i = startIndex; i >= 0 && i < _keyset.SlotCount; i += step)
            {
                if (_keyset.SlotAt(i) is not { Primary: { } slotRow })
                {
                    continue;
                }
                reader.Position(slotRow);
                RowTest tested = criteria.Test(reader);
                if (tested == RowTest.Match)
                {
                    PositionOnMatchedAddedRow(i);
                    return true;
                }
                if (tested == RowTest.Failed && criteria.LastFailure is { } evalFailure)
                {
                    failureResult = evalFailure.IsNotModelled
                        ? CallResult.Fail(Failure.NotModelled(evalFailure.NotModelled!, evalFailure.Message))
                        : Fail(evalFailure.Number, evalFailure.Message);
                    return true;
                }
            }
            return false;
        }
        finally
        {
            reader.Dispose();
        }
    }

    private bool TryFindInAddedJoinRows(ExpressionEvaluator criteria, int startIndex, int step, out CallResult? failureResult)
    {
        failureResult = null;
        if (startIndex < 0 || startIndex >= _keyset.SlotCount
            || Plan.Sources[0].Table is not { } parentTable
            || Plan.Sources[_joinChildSource].Table is not { } childTable)
        {
            return false;
        }
        if (criteria.Program.UsesSlotInRange(0, int.MaxValue))
        {
            failureResult = CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetAddedRowExpressionFind",
                "Find on a projected expression alias over an added joined SELECT recordset row (not recorded)"));
            return true;
        }
        ComDatabaseSession parentSession = SessionOfSource(0, out _);
        ulong parentExtent = PageAllocator.ExtentOf(parentSession.Cache, parentSession.PageCount, Database.Workspace.Transactions.OverlayOf(parentSession.Cache));
        if (RowReader.Open(new PageSource(parentSession.Cache, Database.Workspace.Transactions), parentSession.Format, parentTable, parentExtent, out TraversalFailure? parentFail) is not { } parentReader)
        {
            failureResult = CallResult.Fail(Failure.NotImplemented("Find when the parent join table reader cannot be opened: " + parentFail?.Predicate));
            return true;
        }
        ComDatabaseSession childSession = SessionOfSource(_joinChildSource, out _);
        ulong childExtent = PageAllocator.ExtentOf(childSession.Cache, childSession.PageCount, Database.Workspace.Transactions.OverlayOf(childSession.Cache));
        RowReader? childReader = RowReader.Open(new PageSource(childSession.Cache, Database.Workspace.Transactions), childSession.Format, childTable, childExtent, out TraversalFailure? childFail);
        if (childReader is null)
        {
            parentReader.Dispose();
            failureResult = CallResult.Fail(Failure.NotImplemented("Find when the child join table reader cannot be opened: " + childFail?.Predicate));
            return true;
        }
        try
        {
            var joinRow = new AddedJoinExpressionRow(parentReader, childReader);
            for (int i = startIndex; i >= 0 && i < _keyset.SlotCount; i += step)
            {
                if (_keyset.SlotAt(i) is not { } slot || (slot.Primary is null && slot.Secondary is null))
                {
                    continue;
                }
                joinRow.Position(slot.Primary, slot.Secondary);
                RowTest tested = criteria.Test(joinRow);
                if (tested == RowTest.Match)
                {
                    PositionOnMatchedAddedRow(i);
                    return true;
                }
                if (tested == RowTest.Failed && criteria.LastFailure is { } evalFailure)
                {
                    failureResult = evalFailure.IsNotModelled
                        ? CallResult.Fail(Failure.NotModelled(evalFailure.NotModelled!, evalFailure.Message))
                        : Fail(evalFailure.Number, evalFailure.Message);
                    return true;
                }
            }
            return false;
        }
        finally
        {
            childReader.Dispose();
            parentReader.Dispose();
        }
    }

    private void PositionOnMatchedAddedRow(int slotIndex)
    {
        if (!Cursor.Eof)
        {
            _ = Cursor.MoveLast();
            _ = Cursor.MoveNext();
        }
        if (Cursor.FetchFailure is null)
        {
            _familyPopulatedHere = true;
            if (_selectFamily is not null)
            {
                _selectFamily.FullyPopulated = true;
            }
        }
        _emptyAllDeleted = false;
        _deletedCurrent = false;
        _deletedCursorOrdinal = -1;
        _deletedAddedRowIndex = -1;
        _addedRowIndex = slotIndex;
        _addedRowBof = false;
        _addedRowEof = false;
        _findRetainedBof = false;
        _findRetainedEof = false;
        _noMatch = false;
        _selectOrdinal = (int)Math.Max(0, Cursor.RecordCount) + slotIndex;
        _movedSinceOpen = true;
        CaptureSeeChangesRow();
    }

    private void RestoreNoMatchPosition(
        FindDirection direction,
        bool savedAtBof,
        bool savedAtEof,
        bool savedRetainedBof,
        bool savedRetainedEof,
        int savedOrdinal,
        bool savedDeletedCurrent,
        int savedDeletedCursorOrd,
        int savedDeletedAddedIdx,
        bool savedAtAddedRow,
        int savedAddedIndex,
        bool savedAddedBof,
        bool savedAddedEof,
        bool savedEmptyAllDeleted)
    {
        bool retainBof = savedAtBof || savedRetainedBof;
        bool retainEof = savedAtEof || savedRetainedEof;

        if (direction == FindDirection.First)
        {
            MoveOutcome firstOutcome = StepCursorFirstNonDeleted(out int firstOrd);
            if (firstOutcome is MoveOutcome.Moved or MoveOutcome.ReachedBoundary && !Cursor.Bof && !Cursor.Eof)
            {
                _emptyAllDeleted = false;
                _deletedCurrent = false;
                _deletedCursorOrdinal = -1;
                _deletedAddedRowIndex = -1;
                _addedRowIndex = -1;
                _addedRowBof = false;
                _addedRowEof = false;
                _findRetainedBof = retainBof;
                _findRetainedEof = retainEof;
                _selectOrdinal = firstOrd;
                _movedSinceOpen = true;
                _noMatch = true;
                CaptureSeeChangesRow();
                CaptureNewlyPopulatedSnapshotRows(firstOrd);
                return;
            }
            if ((firstOutcome == MoveOutcome.NoCurrentRecord || Cursor.Eof) && Cursor.FetchFailure is null && _keyset.FirstLiveIndex() is int firstAdded)
            {
                _emptyAllDeleted = false;
                _deletedCurrent = false;
                _deletedCursorOrdinal = -1;
                _deletedAddedRowIndex = -1;
                _addedRowIndex = firstAdded;
                _addedRowBof = false;
                _addedRowEof = false;
                _findRetainedBof = retainBof;
                _findRetainedEof = retainEof;
                _selectOrdinal = (int)Math.Max(0, Cursor.RecordCount) + firstAdded;
                _movedSinceOpen = true;
                _noMatch = true;
                CaptureSeeChangesRow();
                return;
            }
            _deletedCurrent = false;
            _deletedCursorOrdinal = -1;
            _deletedAddedRowIndex = -1;
            _addedRowIndex = -1;
            _addedRowBof = false;
            _addedRowEof = false;
            _findRetainedBof = false;
            _findRetainedEof = false;
            _selectOrdinal = -1;
            if (Cursor.FetchFailure is null && !_keyset.HasLiveAddedRows && (_deletedRows is { Count: > 0 } || _deletedJoinChildRows is { Count: > 0 } || _deletedOrdinals is { Count: > 0 } || _keyset.HasAnyAddedSlots))
            {
                _emptyAllDeleted = true;
            }
            _noMatch = true;
            return;
        }

        if (direction == FindDirection.Last)
        {
            if (_keyset.LastLiveIndex() is int lastAdded)
            {
                _ = Cursor.MoveLast();
                _ = Cursor.MoveNext();
                if (Cursor.FetchFailure is null)
                {
                    _familyPopulatedHere = true;
                    if (_selectFamily is not null)
                    {
                        _selectFamily.FullyPopulated = true;
                    }
                }
                _emptyAllDeleted = false;
                _deletedCurrent = false;
                _deletedCursorOrdinal = -1;
                _deletedAddedRowIndex = -1;
                _addedRowIndex = lastAdded;
                _addedRowBof = false;
                _addedRowEof = false;
                _findRetainedBof = retainBof;
                _findRetainedEof = retainEof;
                _selectOrdinal = (int)Math.Max(0, Cursor.RecordCount) + lastAdded;
                _movedSinceOpen = true;
                _noMatch = true;
                CaptureSeeChangesRow();
                return;
            }
            MoveOutcome lastOutcome = StepCursorLastNonDeleted(out int lastOrd);
            if (Cursor.FetchFailure is null)
            {
                _familyPopulatedHere = true;
                if (_selectFamily is not null)
                {
                    _selectFamily.FullyPopulated = true;
                }
            }
            if (lastOutcome is MoveOutcome.Moved or MoveOutcome.ReachedBoundary && !Cursor.Bof && !Cursor.Eof)
            {
                _emptyAllDeleted = false;
                _deletedCurrent = false;
                _deletedCursorOrdinal = -1;
                _deletedAddedRowIndex = -1;
                _addedRowIndex = -1;
                _addedRowBof = false;
                _addedRowEof = false;
                _findRetainedBof = retainBof;
                _findRetainedEof = retainEof;
                _selectOrdinal = lastOrd;
                _movedSinceOpen = true;
                _noMatch = true;
                CaptureSeeChangesRow();
                CaptureNewlyPopulatedSnapshotRows(lastOrd);
                return;
            }
            _deletedCurrent = false;
            _deletedCursorOrdinal = -1;
            _deletedAddedRowIndex = -1;
            _addedRowIndex = -1;
            _addedRowBof = false;
            _addedRowEof = false;
            _findRetainedBof = false;
            _findRetainedEof = false;
            _selectOrdinal = -1;
            if (Cursor.FetchFailure is null && !_keyset.HasLiveAddedRows && (_deletedRows is { Count: > 0 } || _deletedJoinChildRows is { Count: > 0 } || _deletedOrdinals is { Count: > 0 } || _keyset.HasAnyAddedSlots))
            {
                _emptyAllDeleted = true;
            }
            _noMatch = true;
            return;
        }

        _noMatch = true;
        _findRetainedBof = savedRetainedBof;
        _findRetainedEof = savedRetainedEof;
        RestoreSavedPosition(
            savedAtBof,
            savedAtEof,
            savedOrdinal,
            savedDeletedCurrent,
            savedDeletedCursorOrd,
            savedDeletedAddedIdx,
            savedAtAddedRow,
            savedAddedIndex,
            savedAddedBof,
            savedAddedEof,
            savedEmptyAllDeleted);
    }

    private void RepositionAfterFindError(
        FindDirection direction,
        bool savedAtBof,
        bool savedAtEof,
        bool savedRetainedBof,
        bool savedRetainedEof,
        int savedOrdinal,
        bool savedDeletedCurrent,
        int savedDeletedCursorOrd,
        int savedDeletedAddedIdx,
        bool savedAtAddedRow,
        int savedAddedIndex,
        bool savedAddedBof,
        bool savedAddedEof,
        bool savedEmptyAllDeleted)
    {
        if (Cursor.FetchFailure is not null)
        {
            return;
        }
        bool keepNoMatch = _noMatch;
        RestoreNoMatchPosition(
            direction,
            savedAtBof,
            savedAtEof,
            savedRetainedBof,
            savedRetainedEof,
            savedOrdinal,
            savedDeletedCurrent,
            savedDeletedCursorOrd,
            savedDeletedAddedIdx,
            savedAtAddedRow,
            savedAddedIndex,
            savedAddedBof,
            savedAddedEof,
            savedEmptyAllDeleted);
        _noMatch = keepNoMatch;
    }

    private void RestoreSavedPosition(
        bool savedAtBof,
        bool savedAtEof,
        int savedOrdinal,
        bool savedDeletedCurrent,
        int savedDeletedCursorOrd,
        int savedDeletedAddedIdx,
        bool savedAtAddedRow,
        int savedAddedIndex,
        bool savedAddedBof,
        bool savedAddedEof,
        bool savedEmptyAllDeleted)
    {
        if (savedAtAddedRow && savedAddedIndex >= 0)
        {
            _ = Cursor.MoveLast();
            _ = Cursor.MoveNext();
            _emptyAllDeleted = false;
            _deletedCurrent = false;
            _deletedCursorOrdinal = -1;
            _deletedAddedRowIndex = -1;
            _addedRowIndex = savedAddedIndex;
            _addedRowBof = false;
            _addedRowEof = false;
            _selectOrdinal = savedOrdinal;
            CaptureSeeChangesRow();
            return;
        }
        if (savedDeletedCurrent)
        {
            if (savedDeletedAddedIdx >= 0)
            {
                _ = Cursor.MoveLast();
                _ = Cursor.MoveNext();
            }
            else if (savedDeletedCursorOrd >= 0)
            {
                _ = MoveCursorToOrdinal(savedDeletedCursorOrd);
            }
            _emptyAllDeleted = false;
            _deletedCurrent = true;
            _deletedCursorOrdinal = savedDeletedCursorOrd;
            _deletedAddedRowIndex = savedDeletedAddedIdx;
            _addedRowIndex = -1;
            _addedRowBof = false;
            _addedRowEof = savedAddedEof;
            _selectOrdinal = savedOrdinal;
            return;
        }
        if (savedEmptyAllDeleted)
        {
            _emptyAllDeleted = true;
            _deletedCurrent = false;
            _deletedCursorOrdinal = -1;
            _deletedAddedRowIndex = -1;
            _addedRowIndex = -1;
            _addedRowBof = false;
            _addedRowEof = false;
            _selectOrdinal = -1;
            return;
        }
        if (savedAtBof)
        {
            _ = Cursor.MoveFirst();
            _ = Cursor.MovePrevious();
            _deletedCurrent = false;
            _addedRowIndex = -1;
            _addedRowBof = savedAddedBof;
            _addedRowEof = false;
            _selectOrdinal = -1;
            return;
        }
        if (savedAtEof)
        {
            _ = Cursor.MoveLast();
            _ = Cursor.MoveNext();
            _deletedCurrent = false;
            _addedRowIndex = -1;
            _addedRowBof = false;
            _addedRowEof = savedAddedEof || _keyset.HasLiveAddedRows;
            _selectOrdinal = savedOrdinal;
            return;
        }
        if (savedOrdinal >= 0)
        {
            _ = MoveCursorToOrdinal(savedOrdinal);
            _deletedCurrent = false;
            _deletedCursorOrdinal = -1;
            _deletedAddedRowIndex = -1;
            _addedRowIndex = -1;
            _addedRowBof = false;
            _addedRowEof = false;
            _selectOrdinal = savedOrdinal;
            CaptureSeeChangesRow();
        }
    }

    private void DisposeCriteria()
    {
        ExpressionEvaluator? eval = _criteriaEvaluator;
        bool ownsHost = _criteriaOwnsProgramHostFunctions;
        _criteriaEvaluator = null;
        _criteriaOwnsProgramHostFunctions = false;
        _criteriaText = null;
        _criteriaHostContext = null;
        if (eval is null)
        {
            return;
        }
        Exception? firstEx = null;
        try
        {
            eval.Dispose();
        }
        catch (Exception ex)
        {
            firstEx = ex;
        }
        if (ownsHost)
        {
            Exception? hostEx = eval.Program.ReleaseHostFunctions();
            firstEx ??= hostEx;
        }
        if (firstEx is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(firstEx);
        }
    }

    private ExpressionEvaluator? BindSelectCriteria(ReadOnlySpan<char> text, out ExpressionFailure? failure)
    {
        failure = null;
        ExpressionHostContext? hostContext = Database.EffectiveHostContext;
        if (!ReferenceEquals(_criteriaHostContext, hostContext))
        {
            DisposeCriteria();
        }
        if (_criteriaEvaluator is { } kept && _criteriaText is { } keptText && text.SequenceEqual(keptText))
        {
            return kept;
        }
        _schema ??= new SelectFindSchema(Plan, Cursor.Columns, isSnapshotFind: RecordsetType == 4, useBaseBindings: _isSingleTableRowSelect || _isUpdatableJoin);
        _context ??= Database.CreateExpressionContext(ExpressionUse.Find);
        string textStr = text.ToString();
        ExpressionProgram? program = ExpressionProgram.Compile(textStr, _schema, _context, hostContext, out failure);
        if (program is null)
        {
            return null;
        }
        switch (program.Type)
        {
            case StaticType.Boolean or StaticType.Null:
                ExpressionEvaluator eval;
                try
                {
                    eval = program.CreateEvaluator();
                }
                catch
                {
                    _ = program.ReleaseHostFunctions();
                    throw;
                }
                try
                {
                    DisposeCriteria();
                }
                catch
                {
                    eval.Dispose();
                    _ = program.ReleaseHostFunctions();
                    throw;
                }
                _criteriaEvaluator = eval;
                _criteriaOwnsProgramHostFunctions = true;
                _criteriaText = textStr;
                _criteriaHostContext = hostContext;
                return eval;
            case StaticType.Value:
                failure = ExpressionFailure.Ace(ExpressionPhase.Admit, 3001, ExpressionMessages.InvalidArgument);
                break;
            default:
                failure = ExpressionFailure.Open(ExpressionPhase.Admit, "NotModelled.CriteriaType", "a criteria whose type depends on its operands (CVar): whether Find admits it is not recorded");
                break;
        }
        if (program.ReleaseHostFunctions() is { } releaseEx)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(releaseEx);
        }
        return null;
    }

    private sealed class SelectFindSchema : ExpressionSchema
    {
        private readonly Dictionary<string, ColumnBinding> _bindings = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, SlotBinding> _slotBindings = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _ambiguous = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<(int SourceIndex, int PhysicalNumber)> _indexedFirst = [];
        private readonly bool _isSnapshotFind;

        public SelectFindSchema(BoundSelect plan, IReadOnlyList<ResultColumn> columns, bool isSnapshotFind, bool useBaseBindings)
        {
            _isSnapshotFind = isSnapshotFind;
            var leafCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < columns.Count; i++)
            {
                ResultColumn col = columns[i];
                if (col.Name.Length == 0)
                {
                    continue;
                }
                int dot = col.Name.LastIndexOf('.');
                string leaf = dot >= 0 ? col.Name[(dot + 1)..] : col.Name;
                if (leaf.Length > 0)
                {
                    leafCounts[leaf] = leafCounts.GetValueOrDefault(leaf) + 1;
                }
            }
            foreach ((string leaf, int count) in leafCounts)
            {
                if (count > 1)
                {
                    _ambiguous.Add(leaf);
                }
            }

            for (int i = 0; i < columns.Count; i++)
            {
                ResultColumn col = columns[i];
                if (col.Name.Length == 0)
                {
                    continue;
                }
                bool bindAsBase = useBaseBindings
                    && col.Origin == ColumnOrigin.BaseColumn
                    && col.SourceColumn is { } sc;
                if (bindAsBase)
                {
                    ColumnSource baseCol = col.SourceColumn!;
                    ColumnBinding binding = new(baseCol.SourceIndex, baseCol.Column);
                    RegisterBaseBinding(col.Name, binding);
                    if (baseCol.SourceIndex < plan.Sources.Count)
                    {
                        SourceSlot src = plan.Sources[baseCol.SourceIndex];
                        if (!string.IsNullOrEmpty(src.ScopeName)
                            && !col.Name.Contains('.')
                            && string.Equals(col.Name, baseCol.Column.Name, StringComparison.OrdinalIgnoreCase))
                        {
                            RegisterBaseBinding($"{src.ScopeName}.{col.Name}", binding);
                        }
                    }
                }
                else
                {
                    VarType declared = col.FieldType switch
                    {
                        1 => VarType.Bool,
                        2 => VarType.UI1,
                        3 => VarType.I2,
                        4 => VarType.I4,
                        5 => VarType.Currency,
                        6 => VarType.R4,
                        7 => VarType.R8,
                        8 => VarType.Date,
                        10 or 12 or 26 => VarType.Bstr,
                        20 => VarType.Decimal,
                        _ => VarType.Variant,
                    };
                    SlotBinding slot = new(
                        Slot: i,
                        Declared: declared,
                        Type: col.FieldType == 1 ? StaticType.Boolean : StaticType.Value,
                        Origin: OperandOrigin.Field,
                        IsExtendedDateTime: col.FieldType == 26,
                        IsGuid: col.FieldType == 15);
                    RegisterSlotBinding(col.Name, slot);
                    if (col.Origin == ColumnOrigin.BaseColumn && col.SourceColumn is { } bsc && bsc.SourceIndex < plan.Sources.Count)
                    {
                        SourceSlot src = plan.Sources[bsc.SourceIndex];
                        if (!string.IsNullOrEmpty(src.ScopeName)
                            && !col.Name.Contains('.')
                            && string.Equals(col.Name, bsc.Column.Name, StringComparison.OrdinalIgnoreCase))
                        {
                            RegisterSlotBinding($"{src.ScopeName}.{col.Name}", slot);
                        }
                    }
                }
            }

            if (useBaseBindings && !_isSnapshotFind)
            {
                for (int s = 0; s < plan.Sources.Count; s++)
                {
                    if (plan.Sources[s].Table is { } table)
                    {
                        foreach (int phys in IndexLeaders(table))
                        {
                            _indexedFirst.Add((s, phys));
                        }
                    }
                }
            }
        }

        private void RegisterBaseBinding(string name, ColumnBinding binding)
        {
            if (_bindings.TryGetValue(name, out ColumnBinding existing))
            {
                if (existing.Source != binding.Source || existing.Column.PhysicalNumber != binding.Column.PhysicalNumber)
                {
                    _ambiguous.Add(name);
                }
            }
            else if (_slotBindings.ContainsKey(name))
            {
                _ambiguous.Add(name);
            }
            else
            {
                _bindings[name] = binding;
            }
        }

        private void RegisterSlotBinding(string name, SlotBinding slot)
        {
            if (_slotBindings.TryGetValue(name, out SlotBinding existing))
            {
                if (existing.Slot != slot.Slot)
                {
                    _ambiguous.Add(name);
                }
            }
            else if (_bindings.ContainsKey(name))
            {
                _ambiguous.Add(name);
            }
            else
            {
                _slotBindings[name] = slot;
            }
        }

        private static bool IsSingleBracketedDottedName(SyntaxNode node) =>
            node.Bracketed
            && node.Text is { } text
            && text.Contains('.')
            && node.RawText is { } raw
            && raw.Length >= 2
            && raw[0] == '['
            && raw[^1] == ']'
            && !raw.Contains("].[", StringComparison.Ordinal);

        public override bool IsSnapshotFind => _isSnapshotFind;

        public override SlotBinding? Substitute(SyntaxNode node)
        {
            if (node.Kind != SyntaxKind.Name || node.Text is not { } name)
            {
                return null;
            }
            if (IsSingleBracketedDottedName(node) || _ambiguous.Contains(name))
            {
                return null;
            }
            return _slotBindings.TryGetValue(name, out SlotBinding slot) ? slot : null;
        }

        public override ColumnBinding? Resolve(SyntaxNode node, out ExpressionFailure? failure)
        {
            if (IsSingleBracketedDottedName(node))
            {
                // evidence/r-q119-dao-find-seek-recovery/find-sql-and-deleted-accdb, find-sql-and-deleted-mdb (ambig2/ambig4):
                // single-bracketed dotted reference '[PA.ID]' raises DAO 3345.
                failure = ExpressionFailure.Ace(ExpressionPhase.Bind, 3345, $"Unknown or invalid field reference '{node.RawText}'.") with { Subject = node.RawText };
                return null;
            }
            return Resolve(node.Text!, out failure);
        }

        public override ColumnBinding? Resolve(string name, out ExpressionFailure? failure)
        {
            if (_ambiguous.Contains(name))
            {
                // evidence/r-q119-dao-find-seek-recovery/find-sql-and-deleted-accdb, find-sql-and-deleted-mdb (ambig2/ambig4):
                // bare ambiguous projected column name across joined tables raises DAO 3079.
                failure = ExpressionFailure.Ace(ExpressionPhase.Bind, 3079, $"The specified field '{name}' could refer to more than one table listed in the FROM clause of your SQL statement.") with { Subject = name };
                return null;
            }
            if (_bindings.TryGetValue(name, out ColumnBinding binding))
            {
                failure = null;
                return binding;
            }
            failure = ExpressionFailure.Ace(ExpressionPhase.Bind, 3070, ExpressionMessages.UnknownName(name)) with { Subject = name };
            return null;
        }

        public override bool LeadsIndex(ColumnBinding field) => _indexedFirst.Contains((field.Source, field.Column.PhysicalNumber));
    }

    private sealed class SelectProjectedRow(SelectCursor cursor, RowReader? source0Override = null) : IExpressionRow
    {
        public bool SawDeletedRow { get; private set; }
        public SqlFailure? ReadFailure { get; private set; }

        public IRecordCursor? Source(int source) =>
            source == 0 && source0Override is not null ? source0Override : ((IExpressionRow)cursor).Source(source);

        public NativeVariant Slot(int slot)
        {
            if (!cursor.Read(slot, out NativeVariant value, out SqlFailure? fail))
            {
                if (fail is { IsNotModelled: false, Number: 3167 })
                {
                    SawDeletedRow = true;
                }
                else if (fail is not null)
                {
                    ReadFailure ??= fail;
                }
                return new NativeVariant { Vt = (ushort)VarType.Null };
            }
            return value;
        }
    }

    private void DiscardPendingFindEdits()
    {
        DiscardEditFrame();
        DiscardComplexChildStage();
        if (_joinFrames is not null)
        {
            _joinFrames[0]?.Discard();
            _joinFrames[1]?.Discard();
            _dirtyJoinSource = -1;
            _joinCurrentChildAbsent = false;
            _joinAddNew = false;
        }
    }

    private bool HasSelectFindCandidates(
        FindDirection direction,
        bool savedAtBof,
        bool savedAtEof,
        int savedOrdinal,
        bool savedDeletedCurrent,
        int savedDeletedCursorOrd,
        int savedDeletedAddedIdx,
        bool savedAtAddedRow,
        int savedAddedIndex,
        bool isEffectivelyEmpty)
    {
        if (isEffectivelyEmpty)
        {
            return false;
        }
        if (direction is FindDirection.First or FindDirection.Last)
        {
            return true;
        }
        if (savedAtBof || savedAtEof)
        {
            return false;
        }
        if (direction == FindDirection.Previous)
        {
            if (savedAtAddedRow)
            {
                return true;
            }
            int ord = savedDeletedCurrent ? (savedDeletedAddedIdx >= 0 ? (int)Cursor.RecordCount : savedDeletedCursorOrd) : savedOrdinal;
            return ord > 0;
        }
        if (savedAtAddedRow)
        {
            for (int i = savedAddedIndex + 1; i < _keyset.SlotCount; i++)
            {
                if (_keyset.SlotAt(i) is { Primary: not null } or { Secondary: not null })
                {
                    return true;
                }
            }
            return false;
        }
        if (_keyset.HasLiveAddedRows)
        {
            return true;
        }
        int curOrd = savedDeletedCurrent ? savedDeletedCursorOrd : savedOrdinal;
        if (Cursor.TryRecordCount(out long totalCount, out _, out _) && totalCount >= 0)
        {
            return curOrd + 1 < totalCount;
        }
        return true;
    }

    private RowId? CurrentCursorSingleTableRowId() => CurrentCursorSingleTableRowId(out _);

    private RowId? CurrentCursorSingleTableRowId(out bool externallyDeleted)
    {
        externallyDeleted = false;
        if (!_isSingleTableRowSelect || Cursor.Bof || Cursor.Eof)
        {
            return null;
        }
        int baseOrdinal = -1;
        for (int i = 0; i < Cursor.Columns.Count; i++)
        {
            if (Cursor.Columns[i] is { Origin: ColumnOrigin.BaseColumn, SourceColumn.SourceIndex: 0 })
            {
                baseOrdinal = i;
                break;
            }
        }
        if (baseOrdinal < 0)
        {
            return null;
        }
        if (!Cursor.Read(baseOrdinal, out _, out SqlFailure? readFail))
        {
            if (readFail is { IsNotModelled: false, Number: 3167 })
            {
                externallyDeleted = true;
            }
            return null;
        }
        return (((IExpressionRow)Cursor).Source(0) as RowReader)?.Current;
    }

    private bool PositionJoinCursorSources(out bool externallyDeleted)
    {
        externallyDeleted = false;
        bool p0 = false, p1 = false;
        for (int i = 0; i < Cursor.Columns.Count && !(p0 && p1); i++)
        {
            if (Cursor.Columns[i] is { Origin: ColumnOrigin.BaseColumn, SourceColumn: { } sc })
            {
                if (sc.SourceIndex == 0 && !p0)
                {
                    if (!Cursor.Read(i, out _, out SqlFailure? fail0) && fail0 is { IsNotModelled: false, Number: 3167 })
                    {
                        externallyDeleted = true;
                        return false;
                    }
                    p0 = true;
                }
                else if (sc.SourceIndex == 1 && !p1)
                {
                    if (!Cursor.Read(i, out _, out SqlFailure? fail1) && fail1 is { IsNotModelled: false, Number: 3167 })
                    {
                        externallyDeleted = true;
                        return false;
                    }
                    p1 = true;
                }
            }
        }
        return true;
    }

    private void PositionJoinCursorSources()
    {
        bool p0 = false, p1 = false;
        for (int i = 0; i < Cursor.Columns.Count && !(p0 && p1); i++)
        {
            if (Cursor.Columns[i] is { Origin: ColumnOrigin.BaseColumn, SourceColumn: { } sc })
            {
                if (sc.SourceIndex == 0 && !p0)
                {
                    Cursor.Read(i, out _, out _);
                    p0 = true;
                }
                else if (sc.SourceIndex == 1 && !p1)
                {
                    Cursor.Read(i, out _, out _);
                    p1 = true;
                }
            }
        }
    }

    private RowId? CurrentSingleTableRowId() =>
        TryGetCurrentSingleTableRowId(out RowId? rowId, out _) ? rowId : null;

    private bool TryGetCurrentSingleTableRowId(out RowId? rowId, out SqlFailure? readFailure)
    {
        readFailure = null;
        if (IsOnAddedRow)
        {
            rowId = _keyset.SlotAt(_addedRowIndex)?.Primary;
            return rowId is not null;
        }
        if (_appendOnly)
        {
            rowId = _appendOnlyIndex >= 0 && _appendOnlyIndex < _appendOnlyRows!.Count ? _appendOnlyRows[_appendOnlyIndex] : null;
            return rowId is not null;
        }
        if (!_isSingleTableRowSelect || Cursor.Bof || Cursor.Eof)
        {
            rowId = null;
            return false;
        }
        int baseOrdinal = -1;
        for (int i = 0; i < Cursor.Columns.Count; i++)
        {
            if (Cursor.Columns[i] is { Origin: ColumnOrigin.BaseColumn, SourceColumn.SourceIndex: 0 })
            {
                baseOrdinal = i;
                break;
            }
        }
        if (baseOrdinal < 0 || !Cursor.Read(baseOrdinal, out _, out readFailure))
        {
            rowId = null;
            return false;
        }
        rowId = (((IExpressionRow)Cursor).Source(0) as RowReader)?.Current;
        return rowId is not null;
    }

    private CallResult FieldsCollectionResult()
    {
        if (_fields is { } existing)
        {
            return Object(existing);
        }
        var created = new SelectFieldsObject(this);
        _fields = created;
        CallResult result = Object(created);
        created.Release();
        return result;
    }

    internal void FieldsReleased(SelectFieldsObject fields)
    {
        if (ReferenceEquals(_fields, fields))
        {
            _fields = null;
        }
    }

    private static CallResult Live(ComObject self, Func<SelectRecordsetObject, CallResult> op)
    {
        var r = (SelectRecordsetObject)self;
        return r.Closed ? r.Fail(3420, DaoErrors.ObjectInvalid) : op(r);
    }

    /// <summary>
    /// A move as DAO publishes it: NoCurrentRecord is 3021, a backward move of forward-only 3219 (CUR-POS). A failure met
    /// while the move produced rows (a WHERE failing on a streamed row) is named (EXPR-STAGE: where the cursor then stands
    /// is not identified).
    /// </summary>
    private CallResult? WhereFailureGuard(string member) =>
        _lostCurrentAfterWhereFailure
            ? CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetAfterWhereFailure",
                $"Recordset.{member} while in temporary no-current-record state after a mid-scan WHERE failure is not recorded"))
            : null;

    private CallResult Moved(MoveOutcome outcome, bool fromMoveNext = false)
    {
        _directReaderOrdinal = -1;
        _readsNullAfterAddNewRollback = false;
        if (Cursor.FetchFailure is { } fetch)
        {
            if (SelectRoute.TryLinkedTargetFailure(Database, fetch, this) is { } linkedFetch)
            {
                return linkedFetch;
            }
            if (_isDerived && !fetch.IsNotModelled && fetch.Phase == SqlPhase.Fetch && fetch.Number is 13 or 94 or 3464)
            {
                // r-expr-1b/route-recordset-filter-sort #47[0].3, #47[1].3, #47[2].3:
                // per-row conversion/null error inside a derived Filter (CInt(T) = 7 on "abc", "", Null,
                // emitted by CalcDb.Expressions in WHERE as SqlPhase.Fetch 3464/13/94) surfaces DAO 3071
                // from DAO.Recordset while keeping the cursor on the prior matching row.
                return Fail(3071, DaoErrors.ExpressionTooComplex);
            }
            if (fromMoveNext && !_isDerived && RecordsetType == 4 && !fetch.IsNotModelled && fetch.Phase == SqlPhase.Fetch && fetch.Number is 3464 or 11)
            {
                // r-sql-1/demand-conversion #54[1].3-#54[3], r-sql-13b/sub-in-list-null-forms #49[0].3-#49[3],
                // r-q-expr-sql/demand-saved-querydefs #35[1].3: mid-scan WHERE conversion/comparison/division-by-zero
                // failure (SqlPhase.Fetch 3464 or 11) on an ad-hoc or saved Snapshot MoveNext surfaces DAO 3071 from
                // DAO.Recordset without IErrorInfo and enters a temporary "No current record." (3021) state on
                // Field.Value (with EOF still False) until the next MoveNext() advances past the bad row.
                _lostCurrentAfterWhereFailure = true;
                return Fail(3071, DaoErrors.ExpressionTooComplex);
            }
            return CallResult.Fail(fetch.IsNotModelled ? Failure.NotModelled(fetch.NotModelled!, fetch.Message) : Failure.Dao(fetch.Number, Source, fetch.Message));
        }
        _lostCurrentAfterWhereFailure = false;
        if (outcome is MoveOutcome.Moved or MoveOutcome.ReachedBoundary)
        {
            if (outcome == MoveOutcome.Moved)
            {
                _findRetainedBof = false;
                _findRetainedEof = false;
            }
            _movedSinceOpen = true;
            CaptureSeeChangesRow();
        }
        return outcome switch
        {
            MoveOutcome.Moved or MoveOutcome.ReachedBoundary => CallResult.Nothing,
            MoveOutcome.NoCurrentRecord => Fail(3021, DaoErrors.NoCurrentRecord),
            MoveOutcome.NotSupported when DaoPositionController.IsForwardOnly(RecordsetType, _options) => Fail(3219, DaoErrors.InvalidOperation),
            MoveOutcome.NotModelled => Cursor.PositionTag switch
            {
                PositionTag.BeforeAndAfter => CallResult.Fail(Failure.NotModelled("NotModelled.BeforeAndAfterMove", "Move from BeforeAndAfter (BOF and EOF both true after negative Move from EOF) state (not recorded)")),
                _ => CallResult.Fail(Failure.NotModelled("NotModelled.QueryRecordsetMoveNotModelled", $"Recordset movement from {Cursor.PositionTag} state (not recorded)")),
            },
            _ => CallResult.Fail(Failure.NotImplemented($"Recordset movement outcome {outcome}")),
        };
    }

    private enum AppendOnlyMove : byte { First, Last, Next, Previous, Relative }

    private CallResult MoveAppendOnly(AppendOnlyMove kind, int relativeRows = 0)
    {
        _movedSinceOpen = true;
        DiscardEditFrame();
        DiscardComplexChildStage();
        int count = _appendOnlyRows!.Count;
        if (count == 0)
        {
            if (kind is AppendOnlyMove.First or AppendOnlyMove.Last)
            {
                _appendOnlyIndex = -1;
                _appendOnlyBof = true;
                _appendOnlyEof = true;
            }
            return Fail(3021, DaoErrors.NoCurrentRecord);
        }
        switch (kind)
        {
            case AppendOnlyMove.First:
                _appendOnlyIndex = 0;
                _appendOnlyBof = false;
                _appendOnlyEof = false;
                break;
            case AppendOnlyMove.Last:
                _appendOnlyIndex = count - 1;
                _appendOnlyBof = false;
                _appendOnlyEof = false;
                break;
            case AppendOnlyMove.Next:
                if (_appendOnlyEof)
                {
                    return Fail(3021, DaoErrors.NoCurrentRecord);
                }
                int next = _appendOnlyBof ? 0 : _appendOnlyIndex + 1;
                if (next >= count)
                {
                    _appendOnlyIndex = -1;
                    _appendOnlyBof = false;
                    _appendOnlyEof = true;
                }
                else
                {
                    _appendOnlyIndex = next;
                    _appendOnlyBof = false;
                    _appendOnlyEof = false;
                }
                break;
            case AppendOnlyMove.Previous:
                if (_appendOnlyBof)
                {
                    return Fail(3021, DaoErrors.NoCurrentRecord);
                }
                int prev = _appendOnlyEof ? count - 1 : _appendOnlyIndex - 1;
                if (prev < 0)
                {
                    _appendOnlyIndex = -1;
                    _appendOnlyBof = true;
                    _appendOnlyEof = false;
                }
                else
                {
                    _appendOnlyIndex = prev;
                    _appendOnlyBof = false;
                    _appendOnlyEof = false;
                }
                break;
            case AppendOnlyMove.Relative:
                if (relativeRows == 0)
                {
                    if (_appendOnlyBof || _appendOnlyEof || _appendOnlyIndex < 0)
                    {
                        return Fail(3021, DaoErrors.NoCurrentRecord);
                    }
                    break;
                }
                int start = _appendOnlyIndex >= 0 ? _appendOnlyIndex : (_appendOnlyEof ? count : -1);
                long target = (long)start + relativeRows;
                if (target < -1 || target > count)
                {
                    _appendOnlyIndex = -1;
                    _appendOnlyBof = target < 0;
                    _appendOnlyEof = target > 0;
                    CaptureSeeChangesRow();
                    return Fail(3021, DaoErrors.NoCurrentRecord);
                }
                if (target == -1)
                {
                    _appendOnlyIndex = -1;
                    _appendOnlyBof = true;
                    _appendOnlyEof = false;
                }
                else if (target == count)
                {
                    _appendOnlyIndex = -1;
                    _appendOnlyBof = false;
                    _appendOnlyEof = true;
                }
                else
                {
                    _appendOnlyIndex = (int)target;
                    _appendOnlyBof = false;
                    _appendOnlyEof = false;
                }
                break;
        }
        CaptureSeeChangesRow();
        return CallResult.Nothing;
    }

    private CallResult Move(nint rowsArg, nint startBookmark)
    {
        if (WhereFailureGuard("Move") is { } wf)
        {
            return wf;
        }
        int? rows = Args.Int32(rowsArg, omitted: null);
        if (rows is null)
        {
            return CallResult.Fail(Failure.NotImplemented("Move with a Rows argument that is not a number"));
        }
        DaoStartBookmarkKind sbKind = DaoPositionController.ClassifyStartBookmark(
            startBookmark,
            RecordsetType,
            _options,
            isSelectRecordset: true,
            out CallResult sbRefusal);
        switch (sbKind)
        {
            case DaoStartBookmarkKind.InvalidBookmark3159:
                return Fail(3159, "Not a valid bookmark.");
            case DaoStartBookmarkKind.Refused:
                return sbRefusal;
            case DaoStartBookmarkKind.ByteArray:
                if (!_isSingleTableRowSelect || _appendOnly)
                {
                    return CallResult.Fail(Failure.NotModelled(
                        "NotModelled.QueryRecordsetMoveStartBookmark",
                        "Move with a Byte array StartBookmark on a non-single-table or append-only SELECT recordset (not recorded)"));
                }
                // evidence/r-q127-dao-ado-cursor/dao-position-dynaset-select-edges-accdb, -mdb (call 419):
                // invalid Byte array StartBookmark on single-table SELECT dynaset fails 3159 (even when Rows == Int32.MaxValue).
                if (!IsValidSelectDynasetBookmark(startBookmark))
                {
                    return Fail(3159, "Not a valid bookmark.");
                }
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.QueryRecordsetMoveStartBookmark",
                    "Move with a valid non-empty Byte array StartBookmark on a SELECT recordset (not recorded)"));
        }
        if (RecordsetType == 8 && PrimarySession.Cache.PublishedSerial != _openPublishedSerial && rows.Value != 0)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.Edit.ForwardOnlySelectOverlay",
                "Recordset.Move: a forward-only SELECT recordset after a committed write to its Database (only Move(0) is recorded in evidence/r-fix-cat-txn/txn-view-readers-late)"));
        }
        if (DaoPositionController.IsForwardOnly(RecordsetType, _options) && (rows.Value < 0 || rows.Value == int.MaxValue))
        {
            // evidence/r-q127-dao-ado-cursor/dao-position-table-fwd-accdb, -mdb (calls 238, 246, 247, 262, 270, 271):
            // dbOpenForwardOnly (8) and Options=dbForwardOnly (256) fail 3219 on backward or extreme moves.
            return Fail(3219, DaoErrors.InvalidOperation);
        }
        if (_appendOnly)
        {
            return MoveAppendOnly(AppendOnlyMove.Relative, rows.Value);
        }
        if (!_isUpdatableJoin && _deletedJoinChildRows is { Count: > 0 })
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.QueryRecordsetMoveAfterDelete", "Recordset.Move on a SELECT recordset after Delete (not recorded)"));
        }
        if (_selectBeforeAndAfter || Cursor.PositionTag == PositionTag.BeforeAndAfter)
        {
            if (rows.Value == 0)
            {
                // evidence/r-q127-dao-ado-cursor/dao-position-dynaset-select-edges-accdb, -mdb (calls 220, 249):
                // Move(0) from BeforeAndAfter fails 3021 leaving BOF=-1, EOF=-1.
                return Fail(3021, DaoErrors.NoCurrentRecord);
            }
            if (rows.Value == 1)
            {
                // evidence/r-q127-dao-ado-cursor/dao-position-dynaset-select-edges-accdb, -mdb (calls 223, 252):
                // Move(1) from BeforeAndAfter recovers onto row 0 (BOF=0, EOF=0).
                _selectBeforeAndAfter = false;
                return MoveFirst();
            }
        }
        if (BeforeAndAfterOrAllDeletedMoveGuard() is { } moveGuard)
        {
            return moveGuard;
        }
        if (rows.Value == 0
            && RecordsetType == 2
            && !Database.ReadOnly
            && Database.Workspace.Transactions.Depth == 0
            && !HasPendingEdit
            && !_deletedCurrent
            && !IsAtBof
            && !IsAtEof
            && !IsOnAddedRow
            && !Cursor.Bof
            && !Cursor.Eof
            && ReferenceEquals(PrimarySession, Database.Session))
        {
            // evidence/r-fix-cat-txn/txn-view-readers-late (e1bba430ef.a1 calls b:80-90),
            // evidence/r-q-cat-txn-lock/txn-view-refresh-boundary (02e7d081f1.a1 calls b:75-83),
            // evidence/r-q106-ready-gate/action-deleted-record-and-multiuser-lock-edges-accdb-mdb (c25c5afc7d.a1 calls b:68-73, b:161-166):
            // On ACCDB and Jet 4 MDB, Dynaset Move(0) after dbPageTimeout (5000 ms) refreshes externally committed disk pages before
            // re-reading the current row, while Snapshot and ForwardOnly keep their frozen ReadView.
            Database.RefreshIfPageTimeoutExpired();
        }
        if (_deletedRows is { Count: > 0 } || _deletedJoinChildRows is { Count: > 0 } || _deletedCurrent || _keyset.HasAnyAddedSlots)
        {
            if (rows.Value == 0)
            {
                if (_deletedCurrent || IsAtBof || IsAtEof)
                {
                    return Fail(3021, DaoErrors.NoCurrentRecord);
                }
                if (IsOnAddedRow)
                {
                    _findRetainedBof = false;
                    _findRetainedEof = false;
                    _noMatch = false;
                    _movedSinceOpen = true;
                    CaptureSeeChangesRow();
                    return CallResult.Nothing;
                }
                Database.Sql.ClearLastLinkedError();
                return Moved(Cursor.Move(0));
            }
            if (rows.Value > 0)
            {
                for (int step = 0; step < rows.Value; step++)
                {
                    CallResult stepRes = MoveNext();
                    if (stepRes.Failure is not null || IsAtEof)
                    {
                        return stepRes;
                    }
                }
                return CallResult.Nothing;
            }
            if (RecordsetType == 8)
            {
                return Fail(3219, DaoErrors.InvalidOperation);
            }
            bool startedAfter = IsAtEof;
            ulong backCount = (ulong)(-(rows.Value + 1)) + 1;
            for (ulong step = 0; step < backCount; step++)
            {
                CallResult stepRes = MovePrevious();
                if (stepRes.Failure is not null)
                {
                    return stepRes;
                }
                if (IsAtBof)
                {
                    if (startedAfter)
                    {
                        _selectBeforeAndAfter = true;
                    }
                    return CallResult.Nothing;
                }
            }
            return CallResult.Nothing;
        }
        int prevOrdinal = _selectOrdinal;
        bool wasBof = Cursor.Bof;
        bool wasEof = Cursor.Eof;
        Database.Sql.ClearLastLinkedError();
        CallResult result = Moved(Cursor.Move(rows.Value));
        if (result.Failure is null)
        {
            _deletedCurrent = false;
            _addedRowIndex = -1;
            _addedRowBof = false;
            _addedRowEof = false;
            _noMatch = false;
            if (Cursor.Bof || Cursor.Eof)
            {
                _selectOrdinal = -1;
            }
            else if (wasBof)
            {
                _selectOrdinal = Math.Max(0, rows.Value - 1);
            }
            else if (wasEof)
            {
                _selectOrdinal = Math.Max(0, (int)Cursor.RecordCount + rows.Value);
            }
            else
            {
                _selectOrdinal = Math.Max(0, prevOrdinal + rows.Value);
            }
            _lastRowViaDirectMoveLast = false;
            if (_selectOrdinal > 0)
            {
                _visitedIntermediateRow = true;
            }
            if (Cursor.Eof)
            {
                _familyPopulatedHere = true;
                if (_selectFamily is not null)
                {
                    _selectFamily.FullyPopulated = true;
                }
            }
            CaptureNewlyPopulatedSnapshotRows(_selectOrdinal);
        }
        return result;
    }

    /// <summary>
    /// GetRows(NumRows) (qualified.md R-CURSOR-1 CUR-BULK, R-STRING-1 STR-LV, R-ORACLE-1 OR-WIRE, EXPR-STAGE): a
    /// VT_ARRAY|VT_VARIANT [0+fields, 0+rows] (dimension 1 the field) of up to NumRows rows from the current row across
    /// ACCDB and MDB dynaset (2), snapshot (4) and forward-only (8) SELECT recordsets (r-wire/getrows-*;
    /// r-def-cursor-dao/bulk-getrows-memo-binary; r-q-cursor-dao/bulk-getrows-large-count; r-par-1/err-getrows-chunks,
    /// order-groupby-output-order-mdb; r-q32-dao-select-lv/q4-getrows-*, q5-route-*).
    /// <list type="bullet">
    /// <item>Closed: 3420 from DAO.Recordset without IErrorInfo (q4-getrows-states-accdb, q4-getrows-states-mdb, q5-route-*).</item>
    /// <item>NumRows: omitted or Missing is 1; scalar conversion uses SessionLocale.Lcid (Null and non-numeric BSTR fail
    /// 3421; &lt;= 0, Empty, 0.5, True and Int32.MinValue fail 3001; all from DAO.Recordset without IErrorInfo:
    /// r-wire/getrows-numrows-args, q4-getrows-numrows-accdb, q4-getrows-numrows-mdb).</item>
    /// <item>3035 ("System resource exceeded.", no IErrorInfo): on x64 for 2 projected columns across ACCDB and MDB
    /// cursors 2, 4, 8 (q4-getrows-ceiling-accdb, q4-getrows-ceiling-mdb) and for 1, 3, or 4 projected columns on
    /// ACCDB snapshot (4) (q4-getrows-ceiling-cols-accdb), fails before BOF/EOF 3021 and leaves the cursor unchanged
    /// when <c>cols * NumRows * 24 &gt; uint.MaxValue</c>: pairs (1, 178956971), (2, 89478486), (3, 59652324),
    /// (4, 44739243). Across other column counts / cursors 2, 4, 8 without <c>dbForwardOnly</c> option 256 on ACCDB
    /// and MDB (evidence/r-q105-ready-gate/dao-getrows-large-blocks-and-ceilings-accdb-mdb, 745e81e868.a1), counts up
    /// to 65,536 are admitted and positioned <c>GetRows(int.MaxValue)</c> fails 3035 leaving EOF False; intermediate
    /// unrecorded counts and <c>Options &amp; 256</c> above 300 stay refused by name.</item>
    /// <item>BOF, EOF and empty recordsets: 3021 from DAO.Recordset without IErrorInfo (q4-getrows-states-*, q5-route-*).</item>
    /// <item>Row errors: non-Null Decimal(38) 3000 across ACCDB and MDB (2, 4, 8), ACCDB projected-expression errors
    /// (2, 4, 8), and externally deleted base-column row 0 on dynaset at transaction depth 0 (3167) return S_OK
    /// stopping before the failing row with [0+0, 0+cols] on row 0 and Errors untouched; a deleted base-column later
    /// row on dynaset at transaction depth 0 is skipped (q4-getrows-dec38-*, q4-getrows-deleted-*, q5-route-*,
    /// r-par-1/err-getrows-chunks). Deleted dynaset rows inside a transaction are refused by name.</item>
    /// <item>Unshrunk array (<c>evidence/r-q124-getrows-ceiling/</c>): across ACCDB and MDB, cursors 2/4/8, Options 0/256,
    /// and all column counts on x64, <c>rows == 0</c> always returns degenerate <c>[0+0, 0+cols]</c>; for <c>rows &gt; 0</c>,
    /// returns unshrunk <c>[0+cols, 0+NumRows]</c> iff <c>(NumRows - rows) * cols * 24 &gt;= 2^31</c>, else shrunk <c>[0+cols, 0+rows]</c>.</item>
    /// </list>
    /// </summary>
    private CallResult GetRows(nint countArg)
    {
        if (Closed)
        {
            return RecordsetType is 2 or 4 or 8
                ? Fail(3420, DaoErrors.ObjectInvalid)
                : CallResult.Fail(Failure.NotModelled(
                    "NotModelled.GetRowsClosedCursorType",
                    $"GetRows after Close on a {(IsMdb ? "MDB" : "ACCDB")} type {RecordsetType} SELECT recordset (not recorded)"));
        }
        if (TransactionRefusal("GetRows") is { } refused)
        {
            return refused;
        }
        if (EditPending("GetRows") is { } pending)
        {
            return pending;
        }
        if (_parentRequeried)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetGetRowsAfterParentRequery",
                "Recordset.GetRows on a derived recordset after parent.Requery() (not recorded)"));
        }
        if (RecordsetType is not (2 or 4 or 8))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.GetRowsCursorType",
                $"GetRows on a type {RecordsetType} SELECT recordset (not recorded)"));
        }
        if (!DaoChunkReader.TryParseGetRowsCountArg(this, countArg, SessionLocale.Lcid, out int count, out CallResult countError))
        {
            return countError;
        }
        int colCount = Cursor.Columns.Count;
        // r-q124-getrows-ceiling (select-3035-cursors-*, select-options256-and-midband-*, empty-bof-eof-precedence-*, deleted-row0-unshrunk-*):
        // x64 3035 threshold precedes empty/EOF/BOF 3021 and self-deleted row 0 across SELECT cursors 2, 4, 8 and Options 0/256.
        if (DaoGetRowsRules.CheckCountCeiling(colCount, count, this, IsMdb, RecordsetType, _options, "SELECT") is { } ceilingFail)
        {
            return ceilingFail;
        }
        if (IsAtEof || IsAtBof)
        {
            return Fail(3021, DaoErrors.NoCurrentRecord);
        }
        if (_appendOnly)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetGetRowsAppendOnly",
                "GetRows on a populated dbAppendOnly SELECT dynaset (not recorded)"));
        }
        if (_deletedCurrent)
        {
            // q4-getrows-deleted-accdb, q4-getrows-deleted-mdb (rd1 calls 5-10),
            // q4-getrows-states-accdb, q4-getrows-states-mdb (rd calls 13-16),
            // r-q124-getrows-ceiling/deleted-row0-unshrunk-accdb, -mdb:
            // GetRows positioned on a self-deleted row of a base-column SELECT dynaset at depth 0 returns
            // S_OK with the degenerate [0+0, 0+colCount] array up through N_max(cols) without unshrinking,
            // leaving BOF/EOF False and DBEngine.Errors unchanged.
            if (RecordsetType != 2)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.GetRowsDeletedRow", $"GetRows on a deleted row of a type {RecordsetType} SELECT recordset (only dynaset is recorded)"));
            }
            if (Database.Workspace.Transactions.Depth > 0)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.GetRowsDeletedRowInTransaction",
                    $"GetRows on a deleted dynaset row inside a transaction (depth {Database.Workspace.Transactions.Depth}; only depth 0 is recorded)"));
            }
            for (int k = 0; k < colCount; k++)
            {
                if (Cursor.Columns[k].Origin != ColumnOrigin.BaseColumn)
                {
                    return CallResult.Fail(Failure.NotModelled(
                        "NotModelled.GetRowsDeletedRowExpression",
                        $"GetRows on a deleted dynaset row with non-base column {Cursor.Columns[k].Name} ({Cursor.Columns[k].Origin}) (only base-column dynaset deleted rows are recorded)"));
                }
            }
            return CallResult.Of(OwnedVariant.TakeArray(SafeArrays.Create(VarType.Variant, (0, 0), (0, colCount)), VarType.Variant));
        }
        if (Cursor.FetchFailure is { } openOrPrevFetch
            && !(IsUnionAllRowFetchFailure(openOrPrevFetch) && !IsAtEof && !IsAtBof))
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.GetRowsFetchFailure", "GetRows after a WHERE fetch failure (not recorded)"));
        }
        _directReaderOrdinal = -1;
        // Hoist dbPageTimeout check once per GetRows call (v1.3.1 Perf-1) rather than per cell.
        if (CanRefreshPageTimeout)
        {
            Database.RefreshIfPageTimeoutExpired();
        }
        // Hoist invariant recordset guards out of the (row, col) loop (v1.3.1 Perf-4):
        // when reading a pure base-column single-table local SELECT with no rollback/edit/added-row/fallback-rows state,
        // stand RowReader once per row and decode Text/Memo/Decimal/scalars directly via DaoFieldValueCodec.
        // Gate 4 Finding 1 & 2: require _snapshotRows is null (respecting RegisterView fallback isolation) and disable
        // for 1-column non-scalar SELECTs (Text/Memo/Binary/OLE/Guid/DT2) so column 0 is never double-decoded.
        int fastStandCol = _fastScalarStandCol;
        IReadOnlyList<ResultColumn> resultColumns = Cursor.Columns;
        bool canUseFastBaseRowPath = _canUseDirectBaseRead
            && _snapshotRows is null
            && !Database.Sql.HasLinkedTargetSessions
            && AfterRollbackState == SelectAfterRollback.None
            && !LostCurrentAfterWhereFailure
            && !ParentRequeried
            && !HasPendingEdit
            && !_deletedCurrent
            && !ReadsNullAfterAddNewRollback
            && !IsAppendOnly
            && !_keyset.HasLiveAddedRows
            && (fastStandCol >= 0 || colCount > 1)
            && TransactionRefusal("Field.Value") is null;
        ColumnDescriptor[]? fastColumns = _directBaseColumns;
        bool hasAccdbSnapshotOleColumn = false;
        bool canUseCursorBulkPath = !canUseFastBaseRowPath
            && Plan.HostContext is null
            && !_isLazyUnorderedSnapshot
            && !(_isDeferredViewSnapshot && _primaryCache.PublishedSerial != _openPublishedSerial)
            && _snapshotRows is null
            && !Database.Sql.HasLinkedTargetSessions
            && AfterRollbackState == SelectAfterRollback.None
            && !LostCurrentAfterWhereFailure
            && !ParentRequeried
            && !HasPendingEdit
            && !_deletedCurrent
            && !ReadsNullAfterAddNewRollback
            && !IsAppendOnly
            && !IsOnAddedRow
            && !_keyset.HasLiveAddedRows
            && _deletedOrdinals is not { Count: > 0 }
            && _deletedRows is not { Count: > 0 }
            && _deletedJoinChildRows is not { Count: > 0 }
            && !(Plan.IsUnion && !_hasOrderBy && RecordsetType is 2 or 4 or 8)
            && TransactionRefusal("Field.Value") is null
            && IsBulkCursorReadable(resultColumns, IsMdb, RecordsetType, out hasAccdbSnapshotOleColumn);
        long requestedCells = (long)count * colCount;
        int bufferHint = requestedCells > 0 && requestedCells < DaoGetRowsBuffer.ChunkCells ? (int)requestedCells : 0;
        if (canUseFastBaseRowPath
            && !IsOnAddedRow
            && fastColumns is not null
            && fastStandCol >= 0
            && _directBaseReader is not null
            && _selectOrdinal >= 0
            && !Cursor.Bof
            && !Cursor.Eof
            && !Plan.IsUnion
            && _deletedOrdinals is not { Count: > 0 }
            && _deletedRows is not { Count: > 0 }
            && _deletedJoinChildRows is not { Count: > 0 }
            && !(_isDeferredViewSnapshot && _primaryCache.PublishedSerial != _openPublishedSerial)
            && !(_isZeroCopyEpochSnapshot && !IsUncontestedSingleEpoch())
            && !(_isSingleTableRowSelect && RecordsetType == 2 && RecordsetOptions.HasSeeChanges(_options)))
        {
            return ExecuteDirectBaseGetRows(count, colCount, fastStandCol, fastColumns, resultColumns, bufferHint);
        }
        using var buffer = new DaoGetRowsBuffer(bufferHint);
        int rows = 0;
        if (canUseCursorBulkPath)
        {
            bool cursorMoved = false;
            bool bulkHitFallbackRowError = false;
            NativeVariant[]? boundaryRowBuf = null;
            try
            {
                while (rows < count && !Cursor.Eof)
                {
                    int remaining = count - rows;
                    int startOrdinal = _selectOrdinal < 0 ? 0 : _selectOrdinal;
                    if (buffer.TryGetWritableChunkSpan(remaining, colCount, out Span<NativeVariant> chunkSpan, out int maxChunkRows))
                    {
                        int batchRead = 0;
                        bool batchOk;
                        try
                        {
                            batchOk = Cursor.ReadBatch(maxChunkRows, chunkSpan, out batchRead, out _);
                        }
                        catch
                        {
                            // Gate 4 M-1: commit any complete rows already written into chunkSpan so buffer.Dispose() frees them.
                            if (batchRead > 0)
                            {
                                buffer.CommitWritableSpan(batchRead * colCount);
                            }
                            throw;
                        }
                        if (batchRead > 0)
                        {
                            buffer.CommitWritableSpan(batchRead * colCount);
                            if (hasAccdbSnapshotOleColumn)
                            {
                                NormalizeAccdbSnapshotEmptyOleArrays(chunkSpan, batchRead, resultColumns);
                            }
                            rows += batchRead;
                            cursorMoved = true;
                            _movedSinceOpen = true;
                        }
                        if (!batchOk && Cursor.FetchFailure is { } fetch)
                        {
                            // Gate 4 M-3: match AdvanceOneRowForGetRows — handle FetchFailure before mutating _selectOrdinal or calling CaptureSeeChangesRow.
                            if (!IsMdb
                                && !_isDerived
                                && _queryEntry is null
                                && _isSingleTableRowSelect
                                && !Plan.IsUnion
                                && RecordsetType == 4
                                && rows > 0
                                && !fetch.IsNotModelled
                                && fetch.Phase == SqlPhase.Fetch
                                && fetch.Number == 11)
                            {
                                _lostCurrentAfterWhereFailure = true;
                                Engine.Record(Failure.Dao(3071, Source, DaoErrors.ExpressionTooComplex));
                                break;
                            }
                            return CallResult.Fail(Failure.NotModelled("NotModelled.GetRowsFetchFailure", "GetRows met a WHERE fetch failure while advancing (not recorded)"));
                        }
                        if (batchRead > 0)
                        {
                            _deletedCurrent = false;
                            _deletedCursorOrdinal = -1;
                            _deletedAddedRowIndex = -1;
                            _noMatch = false;
                            if (Cursor.Bof || Cursor.Eof)
                            {
                                if (startOrdinal + batchRead - 1 > _maxVisitedOrdinal)
                                {
                                    _maxVisitedOrdinal = startOrdinal + batchRead - 1;
                                }
                                _selectOrdinal = -1;
                                if (Cursor.Eof)
                                {
                                    _familyPopulatedHere = true;
                                    if (_selectFamily is not null)
                                    {
                                        _selectFamily.FullyPopulated = true;
                                    }
                                    SyncEmptyAllDeleted();
                                }
                            }
                            else
                            {
                                _selectOrdinal = startOrdinal + batchRead;
                            }
                        }
                        if (!batchOk)
                        {
                            // TryReadCurrentRow failed on the current row (already cleared partial row, cursor still positioned here).
                            // Hand off seamlessly to the single-row error-mapping loop below.
                            bulkHitFallbackRowError = true;
                            break;
                        }
                    }
                    else
                    {
                        boundaryRowBuf ??= ArrayPool<NativeVariant>.Shared.Rent(colCount);
                        Span<NativeVariant> rowSpan = boundaryRowBuf.AsSpan(0, colCount);
                        rowSpan.Clear();
                        if (!Cursor.TryReadCurrentRow(rowSpan, out _))
                        {
                            bulkHitFallbackRowError = true;
                            break;
                        }
                        // Gate 4 M-1: clear any untransferred cells in rowSpan if normalization or AddRange throws.
                        bool transferred = false;
                        try
                        {
                            if (hasAccdbSnapshotOleColumn)
                            {
                                NormalizeAccdbSnapshotEmptyOleArrays(rowSpan, 1, resultColumns);
                            }
                            buffer.AddRange(rowSpan);
                            transferred = true;
                        }
                        finally
                        {
                            if (!transferred)
                            {
                                for (int k = 0; k < colCount; k++)
                                {
                                    DaoFieldValueCodec.ClearVariant(ref rowSpan[k]);
                                }
                            }
                        }
                        rows++;
                        cursorMoved = true;
                        if (!AdvanceOneRowForGetRows(rows, out bool reachedEnd, out Failure? advanceFailure))
                        {
                            return CallResult.Fail(advanceFailure!);
                        }
                        if (reachedEnd)
                        {
                            break;
                        }
                    }
                }
            }
            finally
            {
                if (boundaryRowBuf is not null)
                {
                    ArrayPool<NativeVariant>.Shared.Return(boundaryRowBuf, clearArray: false);
                }
            }
            // Gate 4 M-3: refresh dbSeeChanges/_childRowToken even when stopping on bulkHitFallbackRowError,
            // while skipping CaptureSeeChangesRow after _lostCurrentAfterWhereFailure (matching AdvanceOneRowForGetRows).
            if (cursorMoved && !_lostCurrentAfterWhereFailure)
            {
                CaptureSeeChangesRow();
            }
            if (!bulkHitFallbackRowError)
            {
                int bulkOutputRows = DaoGetRowsRules.ShouldReturnUnshrunk(colCount, count, rows) ? count : rows;
                return buffer.CompleteAndTransfer(colCount, rows, bulkOutputRows);
            }
        }
        while (rows < count && !IsAtEof)
        {
            int rowStart = buffer.Count;
            bool rowFailed = false;
            bool skipDeletedRow = false;
            RowReader? fastRowReader = null;
            bool hasStandScalar = false;
            NativeVariant standScalarValue = default;
            bool useFastForThisRow = canUseFastBaseRowPath && !IsOnAddedRow;
            if (useFastForThisRow)
            {
                if (TryResolveIsolatedSnapshotReaderForCurrentRow(out RowReader? isolatedReader))
                {
                    fastRowReader = isolatedReader;
                }
                else
                {
                    int standIndex = fastStandCol >= 0 ? fastStandCol : 0;
                    if (Cursor.Read(standIndex, out NativeVariant stoodValue, out _))
                    {
                        fastRowReader = _directBaseReader;
                        // W225B: reuse the fixed-width scalar already decoded while standing RowReader so
                        // fastStandCol is never decoded twice per row (11 -> 10 isam.field.decodes on 10-col Wide100k).
                        if (fastStandCol >= 0)
                        {
                            hasStandScalar = true;
                            standScalarValue = stoodValue;
                        }
                    }
                    else
                    {
                        fastRowReader = null;
                    }
                }
            }
            for (int c = 0; c < colCount; c++)
            {
                if (hasStandScalar && c == fastStandCol)
                {
                    buffer.Add(standScalarValue);
                    continue;
                }
                CallResult cell = useFastForThisRow && fastRowReader is not null
                    ? DaoFieldValueCodec.ReadSelectBaseColumnFromReader(
                        fastRowReader,
                        fastColumns is not null ? fastColumns[c] : resultColumns[c].SourceColumn!.Column,
                        resultColumns[c],
                        this,
                        fromCollect: false,
                        fromGetRows: true)
                    : SelectFieldObject.ReadValue(this, c, fromGetRows: true);
                if (cell.Failure is { } failure)
                {
                    if (failure.Kind == FailureKind.NotModelled)
                    {
                        return cell;
                    }
                    if (failure.Kind != FailureKind.Dao)
                    {
                        return CallResult.Fail(Failure.NotModelled("NotModelled.GetRowsCell", "GetRows of a cell Field.Value refuses: " + failure.Description));
                    }
                    if (failure.Number == 3167)
                    {
                        if (RecordsetType != 2)
                        {
                            return CallResult.Fail(Failure.NotModelled("NotModelled.GetRowsDeletedRow", $"GetRows on a deleted row of a type {RecordsetType} SELECT recordset (only dynaset is recorded)"));
                        }
                        if (Database.Workspace.Transactions.Depth > 0)
                        {
                            return CallResult.Fail(Failure.NotModelled(
                                "NotModelled.GetRowsDeletedRowInTransaction",
                                $"GetRows on a deleted dynaset row inside a transaction (depth {Database.Workspace.Transactions.Depth}; only depth 0 is recorded)"));
                        }
                        for (int k = 0; k < colCount; k++)
                        {
                            if (resultColumns[k].Origin != ColumnOrigin.BaseColumn)
                            {
                                return CallResult.Fail(Failure.NotModelled(
                                    "NotModelled.GetRowsDeletedRowExpression",
                                    $"GetRows on a deleted dynaset row with non-base column {resultColumns[k].Name} ({resultColumns[k].Origin}) (only base-column dynaset deleted rows are recorded)"));
                            }
                        }
                        buffer.RollbackTo(rowStart);
                        if (rows == 0)
                        {
                            // q4-getrows-deleted-accdb, q4-getrows-deleted-mdb (rd2): externally deleted row 0 returns
                            // [0+0, 0+colCount], leaving BOF/EOF False and Errors untouched.
                            rowFailed = true;
                        }
                        else
                        {
                            // q4-getrows-deleted-accdb, q4-getrows-deleted-mdb (rd3): a deleted later row is skipped.
                            skipDeletedRow = true;
                        }
                        break;
                    }
                    ResultColumn column = resultColumns[c];
                    bool isDecimal38 = column.Origin == ColumnOrigin.BaseColumn
                        && column.SourceColumn?.Column is { TypeCode: NativeTypes.Numeric, CalculatedResultType: null, NumericPrecision: 38 }
                        && failure.Number == 3000;
                    // evidence/r-q126-order-agg-union/union-all-row-failures-accdb, union-all-row-failures-mdb (f38, f39):
                    // ForwardOnly UNION ALL GetRows stops before a failing row (3464/11) after reading >= 1 good row,
                    // returning the good prefix with EOF = False and leaving DBEngine.Errors untouched.
                    bool isForwardOnlyUnionCellStop = Plan.IsUnion
                        && !_hasOrderBy
                        && RecordsetType == 8
                        && column.Origin == ColumnOrigin.Union
                        && rows > 0
                        && failure.Number is 3464 or AceError.DivisionByZero;
                    if (!isDecimal38 && !isForwardOnlyUnionCellStop)
                    {
                        if (IsMdb)
                        {
                            return CallResult.Fail(Failure.NotModelled("NotModelled.GetRowsMdbCellError", $"GetRows cell DAO error {failure.Number} on an MDB SELECT recordset (not recorded)"));
                        }
                        if (column.Origin != ColumnOrigin.Expression)
                        {
                            return CallResult.Fail(Failure.NotModelled(
                                "NotModelled.GetRowsDaoCellError",
                                $"GetRows cell DAO error {failure.Number} on {column.Origin} column {column.Name} (only ACCDB projected expression errors, Decimal(38) 3000, ForwardOnly UNION ALL good-prefix stops, and dynaset deleted rows are recorded)"));
                        }
                    }
                    buffer.RollbackTo(rowStart);
                    rowFailed = true;
                    break;
                }
                buffer.Add(DaoFieldValueCodec.TakeCell(cell));
            }
            if (rowFailed)
            {
                break;
            }
            if (!skipDeletedRow)
            {
                rows++;
            }
            if (!AdvanceOneRowForGetRows(rows, out bool reachedEnd, out Failure? advanceFailure))
            {
                return CallResult.Fail(advanceFailure!);
            }
            if (reachedEnd)
            {
                break;
            }
        }
        // Row-0 failure (Decimal(38) 3000, externally deleted dynaset row 0, or ACCDB projected-expression failure)
        // returns the degenerate [0+0, 0+colCount] shape (dim 1 is 0, dim 2 is colCount).
        // r-q124-getrows-ceiling: rows > 0 returns unshrunk [0+colCount, 0+count] iff unused tail bytes >= 2^31.
        int outputRows = DaoGetRowsRules.ShouldReturnUnshrunk(colCount, count, rows) ? count : rows;
        return buffer.CompleteAndTransfer(colCount, rows, outputRows);
    }

    private bool IsUncontestedSingleEpoch() =>
        _snapshotEpochs is null or { Count: 0 }
        || (_snapshotEpochs.Count == 1 && _snapshotEpochs[0].PublishedSerial == _primaryCache.PublishedSerial);

    /// <summary>
    /// Ultra-fast direct base-column <c>GetRows</c> path for uncontested local single-table Dynaset and Snapshot
    /// cursors (W-08 / II-15 / W226): writes decoded <see cref="NativeVariant"/> cells straight into a pre-allocated
    /// 2D <c>SAFEARRAY</c> when remaining rows are already observed (zero <c>ArrayPool</c> chunking and zero 24 MB
    /// blit on 100k × 10), or directly into pooled chunk spans via <see cref="DaoGetRowsBuffer.TryGetWritableChunkSpan"/>,
    /// using zero-<see cref="CallResult"/> <see cref="DaoFieldValueCodec.TryReadSelectBaseColumnDirect"/> and batching
    /// cursor state bookkeeping once on exit while preserving 100% exact <c>3167</c>, <c>Decimal(38)</c>,
    /// <c>r-q124</c>, WHERE fetch-failure, and <c>CUR-POP</c> semantics.
    /// </summary>
    private CallResult ExecuteDirectBaseGetRows(
        int count,
        int colCount,
        int fastStandCol,
        ColumnDescriptor[] fastColumns,
        IReadOnlyList<ResultColumn> resultColumns,
        int bufferHint)
    {
        RowReader fastRowReader = _directBaseReader!;
        int currentOrdinal = _selectOrdinal;
        int committedOrdinal = currentOrdinal;
        int lastVisitedOrdinal = currentOrdinal;
        bool movedAny = false;
        int rows = 0;

        long remainingObservedLong = Cursor.RecordCount - currentOrdinal;
        int remainingObserved = remainingObservedLong <= 0 ? 0 : (int)Math.Min(int.MaxValue, remainingObservedLong);
        bool canDirectSafeArray = remainingObserved > 0
            && (count <= remainingObserved || _familyPopulatedHere || Cursor.IsEndObserved)
            && !DaoGetRowsRules.ShouldReturnUnshrunk(colCount, count, 1);

        if (canDirectSafeArray)
        {
            int preallocRows = Math.Min(count, remainingObserved);
            nint directArray = SafeArrays.Create(VarType.Variant, (0, colCount), (0, preallocRows));
            try
            {
                NativeVariant* directDst = (NativeVariant*)SafeArrays.ElementPointer(directArray, 0, 0);
                while (rows < preallocRows && !Cursor.Eof)
                {
                    NativeVariant* rowDst = directDst + ((long)rows * colCount);
                    if (!ReadFastBaseRowInto(
                        rowDst,
                        fastRowReader,
                        fastColumns,
                        resultColumns,
                        colCount,
                        fastStandCol,
                        rows,
                        out bool rowFailed,
                        out bool skipDeletedRow,
                        out CallResult? hardError))
                    {
                        CommitFastBaseGetRowsCursorState(movedAny, committedOrdinal, lastVisitedOrdinal, reachedBoundary: false);
                        return hardError!.Value;
                    }
                    if (rowFailed)
                    {
                        break;
                    }
                    if (!skipDeletedRow)
                    {
                        rows++;
                    }
                    if (!AdvanceDirectBaseGetRowsStep(rows, ref movedAny, ref currentOrdinal, ref committedOrdinal, ref lastVisitedOrdinal, out bool reachedEnd, out Failure? advanceFailure))
                    {
                        CommitFastBaseGetRowsCursorState(movedAny, committedOrdinal, lastVisitedOrdinal, reachedBoundary: false);
                        return CallResult.Fail(advanceFailure!);
                    }
                    if (reachedEnd)
                    {
                        break;
                    }
                }

                CommitFastBaseGetRowsCursorState(movedAny, committedOrdinal, lastVisitedOrdinal, reachedBoundary: Cursor.Bof || Cursor.Eof);

                if (rows == preallocRows)
                {
                    nint completed = directArray;
                    directArray = 0;
                    return CallResult.Of(OwnedVariant.TakeArray(completed, VarType.Variant));
                }
                if (rows == 0)
                {
                    return CallResult.Of(OwnedVariant.TakeArray(SafeArrays.Create(VarType.Variant, (0, 0), (0, colCount)), VarType.Variant));
                }
                int shrunkOutputRows = DaoGetRowsRules.ShouldReturnUnshrunk(colCount, count, rows) ? count : rows;
                nint resized = SafeArrays.Create(VarType.Variant, (0, colCount), (0, shrunkOutputRows));
                try
                {
                    long copyBytes = (long)rows * colCount * sizeof(NativeVariant);
                    NativeVariant* resizedDst = (NativeVariant*)SafeArrays.ElementPointer(resized, 0, 0);
                    Buffer.MemoryCopy(directDst, resizedDst, copyBytes, copyBytes);
                    // Ownership of the first rows * colCount cells transferred into resized; zero them in directArray
                    // so finally's SafeArrayDestroy(directArray) never double-frees transferred BSTR/SAFEARRAY cells.
                    NativeMemory.Clear(directDst, (nuint)copyBytes);
                    return CallResult.Of(OwnedVariant.TakeArray(resized, VarType.Variant));
                }
                catch
                {
                    OleAut.SafeArrayDestroy(resized);
                    throw;
                }
            }
            finally
            {
                if (directArray != 0)
                {
                    OleAut.SafeArrayDestroy(directArray);
                }
            }
        }

        using var buffer = new DaoGetRowsBuffer(bufferHint);
        NativeVariant[]? fallbackRowBuf = null;
        try
        {
            while (rows < count && !Cursor.Eof)
            {
                int remaining = count - rows;
                if (buffer.TryGetWritableChunkSpan(remaining, colCount, out Span<NativeVariant> chunkSpan, out int maxChunkRows))
                {
                    int chunkRowsWritten = 0;
                    bool stopLoop = false;
                    CallResult? hardError = null;
                    Failure? advanceFailure = null;
                    fixed (NativeVariant* chunkBase = chunkSpan)
                    {
                        try
                        {
                            while (chunkRowsWritten < maxChunkRows && !Cursor.Eof)
                            {
                                NativeVariant* rowDst = chunkBase + ((long)chunkRowsWritten * colCount);
                                if (!ReadFastBaseRowInto(
                                    rowDst,
                                    fastRowReader,
                                    fastColumns,
                                    resultColumns,
                                    colCount,
                                    fastStandCol,
                                    rows,
                                    out bool rowFailed,
                                    out bool skipDeletedRow,
                                    out hardError))
                                {
                                    stopLoop = true;
                                    break;
                                }
                                if (rowFailed)
                                {
                                    stopLoop = true;
                                    break;
                                }
                                if (!skipDeletedRow)
                                {
                                    chunkRowsWritten++;
                                    rows++;
                                }
                                if (!AdvanceDirectBaseGetRowsStep(rows, ref movedAny, ref currentOrdinal, ref committedOrdinal, ref lastVisitedOrdinal, out bool reachedEnd, out advanceFailure))
                                {
                                    stopLoop = true;
                                    break;
                                }
                                if (reachedEnd)
                                {
                                    stopLoop = true;
                                    break;
                                }
                            }
                        }
                        finally
                        {
                            if (chunkRowsWritten > 0)
                            {
                                buffer.CommitWritableSpan(chunkRowsWritten * colCount);
                            }
                        }
                    }
                    if (hardError is { } err)
                    {
                        CommitFastBaseGetRowsCursorState(movedAny, committedOrdinal, lastVisitedOrdinal, reachedBoundary: false);
                        return err;
                    }
                    if (advanceFailure is { } advErr)
                    {
                        CommitFastBaseGetRowsCursorState(movedAny, committedOrdinal, lastVisitedOrdinal, reachedBoundary: false);
                        return CallResult.Fail(advErr);
                    }
                    if (stopLoop)
                    {
                        break;
                    }
                }
                else
                {
                    fallbackRowBuf ??= ArrayPool<NativeVariant>.Shared.Rent(colCount);
                    Span<NativeVariant> rowSpan = fallbackRowBuf.AsSpan(0, colCount);
                    rowSpan.Clear();
                    bool rowFailed;
                    bool skipDeletedRow;
                    CallResult? hardError;
                    bool ok;
                    fixed (NativeVariant* rowDst = rowSpan)
                    {
                        ok = ReadFastBaseRowInto(
                            rowDst,
                            fastRowReader,
                            fastColumns,
                            resultColumns,
                            colCount,
                            fastStandCol,
                            rows,
                            out rowFailed,
                            out skipDeletedRow,
                            out hardError);
                    }
                    if (!ok)
                    {
                        CommitFastBaseGetRowsCursorState(movedAny, committedOrdinal, lastVisitedOrdinal, reachedBoundary: false);
                        return hardError!.Value;
                    }
                    if (rowFailed)
                    {
                        break;
                    }
                    if (!skipDeletedRow)
                    {
                        bool transferred = false;
                        try
                        {
                            buffer.AddRange(rowSpan);
                            transferred = true;
                        }
                        finally
                        {
                            if (!transferred)
                            {
                                for (int k = 0; k < colCount; k++)
                                {
                                    DaoFieldValueCodec.ClearVariant(ref rowSpan[k]);
                                }
                            }
                        }
                        rows++;
                    }
                    if (!AdvanceDirectBaseGetRowsStep(rows, ref movedAny, ref currentOrdinal, ref committedOrdinal, ref lastVisitedOrdinal, out bool reachedEnd, out Failure? advanceFailure))
                    {
                        CommitFastBaseGetRowsCursorState(movedAny, committedOrdinal, lastVisitedOrdinal, reachedBoundary: false);
                        return CallResult.Fail(advanceFailure!);
                    }
                    if (reachedEnd)
                    {
                        break;
                    }
                }
            }
        }
        finally
        {
            if (fallbackRowBuf is not null)
            {
                ArrayPool<NativeVariant>.Shared.Return(fallbackRowBuf, clearArray: false);
            }
        }

        CommitFastBaseGetRowsCursorState(movedAny, committedOrdinal, lastVisitedOrdinal, reachedBoundary: Cursor.Bof || Cursor.Eof);
        int outputRows = DaoGetRowsRules.ShouldReturnUnshrunk(colCount, count, rows) ? count : rows;
        return buffer.CompleteAndTransfer(colCount, rows, outputRows);
    }

    private bool ReadFastBaseRowInto(
        NativeVariant* rowDst,
        RowReader fastRowReader,
        ColumnDescriptor[] fastColumns,
        IReadOnlyList<ResultColumn> resultColumns,
        int colCount,
        int fastStandCol,
        int rowsSoFar,
        out bool rowFailed,
        out bool skipDeletedRow,
        out CallResult? hardError)
    {
        rowFailed = false;
        skipDeletedRow = false;
        hardError = null;
        try
        {
            if (Cursor.Read(fastStandCol, out NativeVariant stoodValue, out _))
            {
                rowDst[fastStandCol] = stoodValue;
                for (int c = 0; c < colCount; c++)
                {
                    if (c == fastStandCol)
                    {
                        continue;
                    }
                    if (!DaoFieldValueCodec.TryReadSelectBaseColumnDirect(fastRowReader, fastColumns[c], resultColumns[c], this, out rowDst[c], out CallResult cellError))
                    {
                        for (int k = 0; k < colCount; k++)
                        {
                            DaoFieldValueCodec.ClearVariant(ref rowDst[k]);
                        }
                        return ClassifyDirectBaseGetRowsCellFailure(cellError, resultColumns, c, rowsSoFar, out rowFailed, out skipDeletedRow, out hardError);
                    }
                }
                return true;
            }

            for (int c = 0; c < colCount; c++)
            {
                CallResult cell = SelectFieldObject.ReadValue(this, c, fromGetRows: true);
                if (cell.Failure is not null)
                {
                    for (int k = 0; k < c; k++)
                    {
                        DaoFieldValueCodec.ClearVariant(ref rowDst[k]);
                    }
                    return ClassifyDirectBaseGetRowsCellFailure(cell, resultColumns, c, rowsSoFar, out rowFailed, out skipDeletedRow, out hardError);
                }
                rowDst[c] = DaoFieldValueCodec.TakeCell(cell);
            }
            return true;
        }
        catch
        {
            for (int k = 0; k < colCount; k++)
            {
                DaoFieldValueCodec.ClearVariant(ref rowDst[k]);
            }
            throw;
        }
    }

    private bool ClassifyDirectBaseGetRowsCellFailure(
        CallResult cell,
        IReadOnlyList<ResultColumn> resultColumns,
        int failingCol,
        int rowsSoFar,
        out bool rowFailed,
        out bool skipDeletedRow,
        out CallResult? hardError)
    {
        rowFailed = false;
        skipDeletedRow = false;
        hardError = null;
        Failure failure = cell.Failure!;
        if (failure.Kind == FailureKind.NotModelled)
        {
            hardError = cell;
            return false;
        }
        if (failure.Kind != FailureKind.Dao)
        {
            hardError = CallResult.Fail(Failure.NotModelled("NotModelled.GetRowsCell", "GetRows of a cell Field.Value refuses: " + failure.Description));
            return false;
        }
        if (failure.Number == 3167)
        {
            if (RecordsetType != 2)
            {
                hardError = CallResult.Fail(Failure.NotModelled("NotModelled.GetRowsDeletedRow", $"GetRows on a deleted row of a type {RecordsetType} SELECT recordset (only dynaset is recorded)"));
                return false;
            }
            if (Database.Workspace.Transactions.Depth > 0)
            {
                hardError = CallResult.Fail(Failure.NotModelled(
                    "NotModelled.GetRowsDeletedRowInTransaction",
                    $"GetRows on a deleted dynaset row inside a transaction (depth {Database.Workspace.Transactions.Depth}; only depth 0 is recorded)"));
                return false;
            }
            for (int k = 0; k < resultColumns.Count; k++)
            {
                if (resultColumns[k].Origin != ColumnOrigin.BaseColumn)
                {
                    hardError = CallResult.Fail(Failure.NotModelled(
                        "NotModelled.GetRowsDeletedRowExpression",
                        $"GetRows on a deleted dynaset row with non-base column {resultColumns[k].Name} ({resultColumns[k].Origin}) (only base-column dynaset deleted rows are recorded)"));
                    return false;
                }
            }
            if (rowsSoFar == 0)
            {
                rowFailed = true;
            }
            else
            {
                skipDeletedRow = true;
            }
            return true;
        }
        ResultColumn column = resultColumns[failingCol];
        bool isDecimal38 = column.Origin == ColumnOrigin.BaseColumn
            && column.SourceColumn?.Column is { TypeCode: NativeTypes.Numeric, CalculatedResultType: null, NumericPrecision: 38 }
            && failure.Number == 3000;
        if (!isDecimal38)
        {
            if (IsMdb)
            {
                hardError = CallResult.Fail(Failure.NotModelled("NotModelled.GetRowsMdbCellError", $"GetRows cell DAO error {failure.Number} on an MDB SELECT recordset (not recorded)"));
                return false;
            }
            if (column.Origin != ColumnOrigin.Expression)
            {
                hardError = CallResult.Fail(Failure.NotModelled(
                    "NotModelled.GetRowsDaoCellError",
                    $"GetRows cell DAO error {failure.Number} on {column.Origin} column {column.Name} (only ACCDB projected expression errors, Decimal(38) 3000, and dynaset deleted rows are recorded)"));
                return false;
            }
        }
        rowFailed = true;
        return true;
    }

    private bool AdvanceDirectBaseGetRowsStep(
        int rowsRead,
        ref bool movedAny,
        ref int currentOrdinal,
        ref int committedOrdinal,
        ref int lastVisitedOrdinal,
        out bool reachedEnd,
        out Failure? failure)
    {
        failure = null;
        MoveOutcome move = Cursor.MoveNext();
        if (Cursor.FetchFailure is { } fetch)
        {
            if (!IsMdb
                && !_isDerived
                && _queryEntry is null
                && _isSingleTableRowSelect
                && !Plan.IsUnion
                && RecordsetType == 4
                && rowsRead > 0
                && !fetch.IsNotModelled
                && fetch.Phase == SqlPhase.Fetch
                && fetch.Number == 11)
            {
                _lostCurrentAfterWhereFailure = true;
                Engine.Record(Failure.Dao(3071, Source, DaoErrors.ExpressionTooComplex));
                reachedEnd = true;
                return true;
            }
            failure = Failure.NotModelled("NotModelled.GetRowsFetchFailure", "GetRows met a WHERE fetch failure while advancing (not recorded)");
            reachedEnd = true;
            return false;
        }
        movedAny = true;
        if (Cursor.Bof || Cursor.Eof)
        {
            if (currentOrdinal > lastVisitedOrdinal)
            {
                lastVisitedOrdinal = currentOrdinal;
            }
        }
        else
        {
            currentOrdinal++;
            committedOrdinal = currentOrdinal;
            if (currentOrdinal > lastVisitedOrdinal)
            {
                lastVisitedOrdinal = currentOrdinal;
            }
        }
        reachedEnd = move is not (MoveOutcome.Moved or MoveOutcome.ReachedBoundary);
        return true;
    }

    private void CommitFastBaseGetRowsCursorState(bool movedAny, int committedOrdinal, int lastVisitedOrdinal, bool reachedBoundary)
    {
        if (!movedAny)
        {
            return;
        }
        _deletedCurrent = false;
        _deletedCursorOrdinal = -1;
        _deletedAddedRowIndex = -1;
        _noMatch = false;
        _movedSinceOpen = true;
        _directReaderOrdinal = -1;
        DiscardComplexChildStage();
        _childRowToken++;
        _readsNullAfterAddNewRollback = false;
        _pendingEditSurvivedCommit = false;
        if (_lostCurrentAfterWhereFailure)
        {
            if (lastVisitedOrdinal > _maxVisitedOrdinal)
            {
                _maxVisitedOrdinal = lastVisitedOrdinal;
            }
            _selectOrdinal = committedOrdinal;
            CaptureNewlyPopulatedSnapshotRows(_selectOrdinal);
            return;
        }
        if (reachedBoundary && (Cursor.Bof || Cursor.Eof))
        {
            if (lastVisitedOrdinal > _maxVisitedOrdinal)
            {
                _maxVisitedOrdinal = lastVisitedOrdinal;
            }
            _selectOrdinal = -1;
            if (Cursor.Eof)
            {
                _familyPopulatedHere = true;
                if (_selectFamily is not null)
                {
                    _selectFamily.FullyPopulated = true;
                }
                SyncEmptyAllDeleted();
            }
        }
        else
        {
            if (lastVisitedOrdinal > _maxVisitedOrdinal)
            {
                _maxVisitedOrdinal = lastVisitedOrdinal;
            }
            _selectOrdinal = committedOrdinal;
        }
        CaptureNewlyPopulatedSnapshotRows(_selectOrdinal);
    }

    private bool IsUnionAllRowFetchFailure(SqlFailure fetch) =>
        !_isDerived
        && _queryEntry is null
        && Plan.IsUnion
        && !_hasOrderBy
        && RecordsetType is 2 or 4
        && !fetch.IsNotModelled
        && fetch.Phase == SqlPhase.Fetch
        && fetch.Number == AceError.ExpressionTooComplex;

    private bool AdvanceOneRowForGetRows(int rowsRead, out bool reachedEnd, out Failure? failure)
    {
        failure = null;
        if (IsOnAddedRow)
        {
            if (_keyset.NextLiveIndex(_addedRowIndex) is int nextAdded)
            {
                _addedRowIndex = nextAdded;
                _addedRowBof = false;
                _addedRowEof = false;
                _selectOrdinal = (int)Math.Max(0, Cursor.RecordCount) + nextAdded;
                _movedSinceOpen = true;
                CaptureSeeChangesRow();
                reachedEnd = false;
                return true;
            }
            _addedRowIndex = -1;
            _addedRowBof = false;
            _addedRowEof = true;
            _selectOrdinal = -1;
            _movedSinceOpen = true;
            SyncEmptyAllDeleted();
            CaptureSeeChangesRow();
            reachedEnd = true;
            return true;
        }
        int nextOrdinal = _selectOrdinal < 0 ? 0 : _selectOrdinal + 1;
        MoveOutcome move = _deletedOrdinals is { Count: > 0 } || _deletedRows is { Count: > 0 } || _deletedJoinChildRows is { Count: > 0 }
            ? StepCursorNextNonDeleted(ref nextOrdinal)
            : Cursor.MoveNext();
        if (Cursor.FetchFailure is { } fetch)
        {
            if (IsUnionAllRowFetchFailure(fetch) && rowsRead > 0 && move == MoveOutcome.Moved && !Cursor.Eof && !Cursor.Bof)
            {
                // evidence/r-par-1/err-union-bad-late-arm (calls 12-15, 25, 52-55, 69) &
                // evidence/r-q126-order-agg-union/union-all-row-failures-accdb, union-all-row-failures-mdb (f35..f39):
                // on a pure UNION ALL (no ORDER BY) Snapshot/Dynaset/ForwardOnly cursor, hitting a failing row (3071)
                // during GetRows stops returning S_OK with the good prefix read so far and leaves EOF=False positioned
                // on the failing row. Single-column ACCDB snapshots record DAO 3021 (r-par-1); multi-column/Dynaset/MDB
                // UNION ALL keeps DAO 3071 (r-q126 f35..f39).
                _deletedCurrent = false;
                _deletedCursorOrdinal = -1;
                _deletedAddedRowIndex = -1;
                _noMatch = false;
                _selectOrdinal = nextOrdinal;
                _movedSinceOpen = true;
                CaptureNewlyPopulatedSnapshotRows(_selectOrdinal);
                Engine.Record(!IsMdb && Cursor.Columns.Count == 1 && RecordsetType == 4
                    ? Failure.Dao(3021, Source, DaoErrors.NoCurrentRecord)
                    : Failure.Dao(3071, Source, DaoErrors.ExpressionTooComplex));
                reachedEnd = true;
                return true;
            }
            if (!IsMdb
                && !_isDerived
                && _queryEntry is null
                && _isSingleTableRowSelect
                && !Plan.IsUnion
                && RecordsetType == 4
                && rowsRead > 0
                && !fetch.IsNotModelled
                && fetch.Phase == SqlPhase.Fetch
                && fetch.Number == 11)
            {
                // evidence/r-fix-expr-sql/err-where-order-attributed (calls 12-16, 51-55, 90-94):
                // on an ACCDB ad-hoc single-table SELECT snapshot, a mid-scan WHERE division-by-zero fetch failure
                // after reading earlier rows stops GetRows returning S_OK with those rows, leaves EOF=False, enters
                // _lostCurrentAfterWhereFailure for unrecorded follow-up ops, and populates DBEngine.Errors with
                // DAO 3071 ("This expression is typed incorrectly, or it is too complex to be evaluated...") from DAO.Recordset.
                _lostCurrentAfterWhereFailure = true;
                Engine.Record(Failure.Dao(3071, Source, DaoErrors.ExpressionTooComplex));
                reachedEnd = true;
                return true;
            }
            failure = Failure.NotModelled("NotModelled.GetRowsFetchFailure", "GetRows met a WHERE fetch failure while advancing (not recorded)");
            reachedEnd = true;
            return false;
        }
        if (move == MoveOutcome.ReachedBoundary && Cursor.Eof && _keyset.FirstLiveIndex() is int firstAdded)
        {
            _deletedCurrent = false;
            _deletedCursorOrdinal = -1;
            _deletedAddedRowIndex = -1;
            _noMatch = false;
            _addedRowIndex = firstAdded;
            _addedRowBof = false;
            _addedRowEof = false;
            _selectOrdinal = (int)Math.Max(0, Cursor.RecordCount) + firstAdded;
            _movedSinceOpen = true;
            _familyPopulatedHere = true;
            if (_selectFamily is not null)
            {
                _selectFamily.FullyPopulated = true;
            }
            CaptureSeeChangesRow();
            reachedEnd = false;
            return true;
        }
        _deletedCurrent = false;
        _deletedCursorOrdinal = -1;
        _deletedAddedRowIndex = -1;
        _noMatch = false;
        _selectOrdinal = Cursor.Bof || Cursor.Eof ? -1 : nextOrdinal;
        _movedSinceOpen = true;
        if (Cursor.Eof)
        {
            _familyPopulatedHere = true;
            if (_selectFamily is not null)
            {
                _selectFamily.FullyPopulated = true;
            }
            SyncEmptyAllDeleted();
        }
        CaptureNewlyPopulatedSnapshotRows(_selectOrdinal);
        CaptureSeeChangesRow();
        reachedEnd = move is not (MoveOutcome.Moved or MoveOutcome.ReachedBoundary);
        return true;
    }

    private CallResult Clone()
    {
        if (WhereFailureGuard("Clone") is { } wf)
        {
            return wf;
        }
        if (_isDerived
            && RecordsetType == 2
            && _options == 0
            && Database.ReadOnly
            && _isSingleTableRowSelect
            && Plan.Parameters.Count == 0
            && !_appendOnly
            && Database.Workspace.Transactions.Depth == 0
            && _derivedSpec is { } spec)
        {
            // r-q53-conv-abspos-subq-loc/filter-sort-openrs-read-accdb, filter-sort-openrs-read-mdb calls 55-84:
            // Clone of a derived read-only-database dynaset (Options 0) opens an independent cursor at row 0
            // with Filter = "", Sort = "", surviving parent Close().
            return SelectRoute.OpenDerived(Database, this, spec, RecordsetType, filter: "", sort: "", typeArg: 0, optionsArg: 0);
        }
        // r-dao-1-err-1/life-recordset-querydef-release call 6; r-q-cursor-dao/life-clone-population-order calls 11, 19, 30;
        // r-def-cursor-dao/delete-by-other-cursor-current-row calls 122-161 (ACCDB depth 1);
        // evidence/r-q94-ready-gate/realworld-vba-dao-ado-idioms-accdb-mdb 19c4f19c1c.a1 calls 266-272 (Jet 4 MDB depth 0).
        bool allowWritableDynasetClone = !_isDerived
            && !Database.ReadOnly
            && RecordsetType == 2
            && _options == 0
            && _isSingleTableRowSelect
            && Plan.Parameters.Count == 0
            && !_appendOnly
            && Database.Workspace.Transactions.Depth == _openLevels.Length
            && (!IsMdb ? _openLevels.Length <= 1 : _openLevels.Length == 0)
            && _deletedRows is not { Count: > 0 }
            && !_keyset.HasAnyAddedSlots
            && PrimarySession.Cache.PublishedSerial == _openPublishedSerial;
        // r-wire/ident-across-movement call 28, r-wire/ident-clone-sharing call 5:
        // Clone of a non-derived read-only-database ACCDB single-table ORDER BY snapshot (type 4, Options 0)
        // opens an independent cursor at row 0 sharing Plan lifetime and bookmark state, surviving parent Close().
        bool allowReadOnlySnapshotClone = !_isDerived
            && !IsMdb
            && Database.ReadOnly
            && RecordsetType == 4
            && _options == 0
            && _isSingleTableRowSelect
            && _hasOrderBy
            && Plan.Parameters.Count == 0
            && !_appendOnly
            && Database.Workspace.Transactions.Depth == 0
            && _openLevels.Length == 0;
        if (allowWritableDynasetClone || allowReadOnlySnapshotClone)
        {
            // r-dao-1-err-1/life-recordset-querydef-release call 6; r-q-cursor-dao/life-clone-population-order calls 11, 19, 30;
            // r-def-cursor-dao/delete-by-other-cursor-current-row calls 122-161 (ACCDB depth 1);
            // evidence/r-q94-ready-gate/realworld-vba-dao-ado-idioms-accdb-mdb 19c4f19c1c.a1 calls 266-272 (Jet 4 MDB depth 0):
            // non-derived writable single-table SELECT dynaset Clone (ACCDB depth <= 1, Jet 4 MDB depth 0) shares full-population state and Plan lifetime across the family.
            SelectCursor? cloneCursor = SelectRoute.OpenCursor(
                Database,
                Plan,
                RecordsetType,
                _isSingleTableRowSelect,
                _hasOrderBy,
                values: null,
                out ReadView? cloneView,
                out bool cloneOwnsView,
                out PrivateOverlay? cloneOverlay,
                out IDisposable? cloneLinkedScope,
                out ISqlTempStore? cloneTempStore,
                out SqlFailure? failure,
                out CallResult? viewRefusal);
            if (cloneCursor is null)
            {
                return viewRefusal ?? CallResult.Fail(Failure.NotModelled(failure?.NotModelled ?? "NotModelled.QueryRecordsetClone", failure?.Message ?? "SELECT Clone cursor could not open"));
            }
            SelectRecordsetObject? clone = null;
            bool adoptedClone = false;
            try
            {
                if (_selectFamily is null)
                {
                    _selectFamily = new SelectCloneFamily(this) { RowZeroBookmarked = _rowZeroBookmarked };
                }
                else if (_rowZeroBookmarked)
                {
                    _selectFamily.RowZeroBookmarked = true;
                }
                _planRef ??= new PlanRef();
                if (_familyPopulatedHere || Cursor.Eof)
                {
                    _familyPopulatedHere = true;
                    _selectFamily.FullyPopulated = true;
                }
                clone = new SelectRecordsetObject(
                    Database,
                    Plan,
                    cloneCursor,
                    RecordsetType,
                    _isSingleTableRowSelect,
                    _hasOrderBy,
                    cloneView,
                    cloneOverlay,
                    _options,
                    Database.Engine.NextSequence(),
                    _joinKeys,
                    HasGroupBy,
                    _derivedSpec,
                    isDerived: false,
                    _name,
                    _pessimistic,
                    _queryEntry,
                    _selectFamily,
                    _planRef,
                    linkedSnapshotScope: cloneLinkedScope,
                    hasWhere: _hasWhere,
                    tempStore: cloneTempStore,
                    simpleBaseColumns: _directBaseColumns,
                    ownsSnapshotView: cloneOwnsView,
                    preboundMetadata: _preboundMetadata);
                if (RecordsetType == 2 && _selectFamily.FullyPopulated)
                {
                    clone.EnsureFamilyPopulation();
                }
                adoptedClone = true;
                return Database.Adopt(clone);
            }
            finally
            {
                if (!adoptedClone)
                {
                    if (clone is not null)
                    {
                        clone.CloseCursor();
                    }
                    else
                    {
                        cloneCursor.Dispose();
                        cloneTempStore?.Dispose();
                        cloneLinkedScope?.Dispose();
                        cloneOverlay?.Dispose();
                        if (cloneOwnsView)
                        {
                            cloneView?.Dispose();
                        }
                    }
                }
            }
        }
        return CallResult.Fail(Failure.NotModelled("NotModelled.QueryRecordsetClone", "Clone on this SELECT query recordset shape, cursor type, options, database writability, or transaction depth (not recorded)"));
    }

    private void EnsureFamilyPopulation()
    {
        if (_selectFamily is not { FullyPopulated: true }
            || _familyPopulatedHere
            || Closed
            || _deletedCurrent
            || IsOnAddedRow
            || _deletedRows is { Count: > 0 }
            || _keyset.HasAnyAddedSlots)
        {
            return;
        }
        _familyPopulatedHere = true;
        if (Cursor.Eof)
        {
            return;
        }
        bool wasBof = Cursor.Bof;
        int savedOrdinal = _selectOrdinal;
        Cursor.MoveLast();
        if (wasBof)
        {
            Cursor.MoveFirst();
            Cursor.MovePrevious();
        }
        else if (savedOrdinal >= 0)
        {
            MoveCursorToOrdinal(savedOrdinal);
        }
    }

    /// <summary>
    /// Requery(NewQueryDef) on a SELECT recordset (docs/work/qualified.md R-CURSOR-1 CUR-POP): reopens the bound
    /// single-table ORDER BY ACCDB dynaset or snapshot at its original transaction depth (0 or 1) with no parameters
    /// and no NewQueryDef argument, returning a dynaset to row 1 / RecordCount 1 and an ORDER BY snapshot to row 1 /
    /// full count (r-txn-1b/rs-position-after-rollback, r-txn-1b/rs-types-after-rollback,
    /// r-def-cursor-dao/delete-by-other-cursor-current-row, r-def-cursor-dao/edit-under-commit,
    /// r-fix-cursor-dao/edit-under-commit-second-workspace). All other shapes, formats, cursor types, arguments and
    /// depths are refused by name.
    /// </summary>
    private CallResult Requery(nint newQueryDefArg)
    {
        if (newQueryDefArg != 0
            && !TypedCall.IsMissing(Args.Cell(newQueryDefArg))
            && (Args.TypeOf(newQueryDefArg) & ~VarType.ByRef) != VarType.Empty)
        {
            if (Args.ObjectOf<QueryDefObject>(newQueryDefArg) is null)
            {
                // evidence/r-q68-ready-gate/cursor-percent-partial-and-requery-accdb (0e40d843b2.a1 calls 130-132, 154):
                // Null, integer, or string NewQueryDef raises 3421 (Data type conversion error, IErrorInfo absent) without mutating cursor position.
                return Fail(3421, DaoErrors.ConversionError);
            }
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetRequeryArg",
                "Recordset.Requery with a NewQueryDef argument on a SELECT recordset (not recorded)"));
        }
        // r-def-cursor-dao/field-value-trio-other-writer (call 34), edit-conflict-restore-value (calls 32, 67), and
        // r-dao-1-err-1/err-partial-lock (call 41): Requery on a writable single-table ACCDB SELECT dynaset without
        // ORDER BY at depth 0..1 refreshes the cursor; if a 3197 Edit frame is still pending, Requery discards it.
        // r-fix-cursor-dao/prov-outer-join-cancel-after-failed-update (call 60) and
        // r-def-cursor-dao/prov-outer-join-absent-side (call 44): Requery on a writable updatable-join ACCDB SELECT
        // dynaset at depth 0..1 discards pending join edit/AddNew buffers and refreshes the cursor.
        if (Plan.IsCrosstab)
        {
            return Fail(3251, DaoErrors.NotSupportedForType);
        }
        // r-txn-1b/nest-depth-recordset-writes & nest-depth-recordset-writes-mdb (#144..#208):
        // Requery on an ungrouped single-table aggregate SELECT snapshot opened at depth 0 fails 3246
        // ("Operation not supported in transactions.") from DAO.Recordset while Transactions.Depth > 0,
        // and succeeds at Depth == 0 across both ACCDB and Jet 4 MDB.
        bool isUngroupedAggregateSnapshot = RecordsetType == 4
            && _openLevels.Length == 0
            && _isMaterializedSnapshot
            && !Plan.IsUnion
            && !Plan.IsCrosstab
            && !HasGroupBy
            && Plan.Predicate == SelectPredicate.All
            && Plan.Top is null
            && Plan.Sources.Count == 1
            && Plan.Sources[0].Table is not null
            && Plan.Columns.Count > 0
            && Plan.Columns.All(static c => c.Origin == ColumnOrigin.Aggregate)
            && Plan.Parameters.Count == 0
            && _options == 0;
        if (isUngroupedAggregateSnapshot && Database.Workspace.Transactions.Depth > 0)
        {
            return Fail(3246, DaoErrors.NotSupportedInTransactions);
        }
        // evidence/r-q99-ready-gate/lock-xproc-slot-reuse-and-refresh-ladder-accdb-mdb (4445970ffd.a1 calls b:87, b:92, b:196, b:201):
        // single-table no-ORDER-BY dynaset Requery() at depth 0 succeeds on both ACCDB and Jet 4 MDB (depth 1 recorded on ACCDB).
        bool allowSingleTableNoOrderDynaset = !Database.ReadOnly
            && RecordsetType == 2
            && _isSingleTableRowSelect
            && !_hasOrderBy
            && (!IsMdb ? _openLevels.Length <= 1 : _openLevels.Length == 0);
        bool allowKnownNonUpdatableNoOrderDynaset = !IsMdb && !Database.ReadOnly && RecordsetType == 2 && IsKnownNonUpdatable && !_hasOrderBy && !_appendOnly && Plan.Parameters.Count == 0 && _openLevels.Length <= 1 && Database.Workspace.Transactions.Depth == _openLevels.Length;
        bool allowUpdatableJoinDynaset = !IsMdb && !Database.ReadOnly && RecordsetType == 2 && _isUpdatableJoin && !_isDerived && Plan.Parameters.Count == 0 && Database.Workspace.Transactions.Depth == _openLevels.Length && _openLevels.Length <= 1;
        bool allowNoOrderByDynasetAfterEdit = !IsMdb && allowSingleTableNoOrderDynaset && _frame is { Mode: EditMode.Edit };
        // evidence/r-q68-ready-gate/cursor-percent-partial-and-requery-accdb (0e40d843b2.a1 calls 114-129, 141-153):
        // Parameterized single-table ACCDB dynasets/snapshots opened on a ReadOnly or read-write database (with or without ORDER BY)
        // support Requery() / Requery(Missing), reusing open-time bound parameter values.
        bool allowParameterizedSingleTable = !IsMdb
            && _isSingleTableRowSelect
            && _initialParameterValues is not null
            && (_options & 64) == 0
            && (_hasOrderBy || RecordsetType == 2);
        // evidence/r-fix-cat-txn/txn-view-readers-late (e1bba430ef.a1 calls b:109, b:233):
        // Requery on a depth-0 writable ACCDB local single-table ORDER BY ForwardOnly (type 8) SELECT recordset refreshes the cursor.
        bool allowSingleTableForwardOnlyRequery = IsRecordedForwardOnlyTxnReader;
        if (_appendOnly
            || (_options & 64) != 0
            || (IsMdb && !isUngroupedAggregateSnapshot && !(RecordsetType is 2 or 4 && _openLevels.Length == 0))
            || (RecordsetType is not (2 or 4) && !allowSingleTableForwardOnlyRequery)
            || (!_isSingleTableRowSelect && !allowUpdatableJoinDynaset && !allowKnownNonUpdatableNoOrderDynaset && !isUngroupedAggregateSnapshot)
            || (_isSingleTableRowSelect && !_hasOrderBy && !allowSingleTableNoOrderDynaset && !allowKnownNonUpdatableNoOrderDynaset && !(Plan.Parameters.Count > 0 && allowParameterizedSingleTable))
            || (Plan.Parameters.Count > 0 && !allowParameterizedSingleTable)
            || Database.Workspace.Transactions.Depth != _openLevels.Length
            || _openLevels.Length > 1)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetRequery",
                "Requery on this SELECT recordset shape, cursor type, format or transaction depth is not recorded (CUR-POP)"));
        }
        if (HasPendingEdit && !allowNoOrderByDynasetAfterEdit && !allowUpdatableJoinDynaset)
        {
            return EditPending("Requery")!.Value;
        }
        if (!IsMdb
            && !Database.ReadOnly
            && Database.Workspace.Transactions.Depth == 0
            && ReferenceEquals(PrimarySession, Database.Session))
        {
            // evidence/r-fix-cat-txn/txn-view-readers-late (e1bba430ef.a1 calls b:101-111, b:225-235):
            // Requery after dbPageTimeout refreshes externally committed disk pages before reopening the cursor.
            Database.RefreshIfPageTimeoutExpired();
        }
        SelectCursor? next = SelectRoute.OpenCursor(
            Database, Plan, RecordsetType, _isSingleTableRowSelect, _hasOrderBy,
            values: _initialParameterValues,
            out ReadView? nextSnapshotView, out bool nextOwnsSnapshotView, out PrivateOverlay? nextSnapshotOverlay, out IDisposable? nextLinkedScope,
            out ISqlTempStore? nextTempStore,
            out SqlFailure? failure, out CallResult? viewRefusal,
            useReadOnlyFirstView: false,
            dynamicJoinOverlay: _isUpdatableJoin,
            derived: _isDerived);
        if (next is null)
        {
            if (viewRefusal is { } refused)
            {
                return refused;
            }
            if (failure!.IsNotModelled)
            {
                return CallResult.Fail(Failure.NotModelled(failure.NotModelled!, failure.Message));
            }
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetRequeryFailure",
                $"Recordset.Requery failed with ACE {failure.Number} ({failure.Message}); error Source and post-failure cursor state are not recorded"));
        }
        if (allowNoOrderByDynasetAfterEdit)
        {
            DiscardEditFrame();
            DiscardComplexChildStage();
            _editReader?.Position(null);
            ClearChunkAppends();
        }
        if (allowUpdatableJoinDynaset)
        {
            DisposeJoinFrames();
            DiscardComplexChildStage();
        }
        SelectCursor previousCursor = Cursor;
        ISqlTempStore? previousTempStore = _tempStore;
        RowReader? previousDeferredSnapshotReader = _deferredSnapshotReader;
        PrivateOverlay? previousSnapshotOverlay = _snapshotOverlay;
        ReadView? previousSnapshotView = _snapshotView;
        bool previousOwnsSnapshotView = _ownsSnapshotView;
        IDisposable? previousLinkedScope = _linkedSnapshotScope;
        ComDatabaseSession primarySession = ResolvePrimarySessionDirect();
        _primarySession = primarySession;
        _primaryCache = primarySession.Cache;
        Cursor = next;
        _directBaseReader = _isSingleTableRowSelect ? ((IExpressionRow)next).Source(0) as RowReader : null;
        _canUseDirectBaseRead = _isSingleTableRowSelect
            && _directBaseReader is not null
            && !Database.Sql.HasLinkedTargetSessions
            && (_directBaseColumns is not null || AllSimpleBaseColumns(next.Columns, Database.Format.Payload));
        _directReaderOrdinal = -1;
        _deferredSnapshotReader = null;
        _isDeferredViewSnapshot = nextSnapshotView is not null
            && nextSnapshotOverlay is null
            && _canUseDirectBaseRead;
        _deferredSnapshotExtentPages = _isDeferredViewSnapshot
            ? Math.Max(primarySession.PageCount, _primaryCache.KnownExtentPages)
            : 0;
        _tempStore = nextTempStore;
        _snapshotView = nextSnapshotView;
        _ownsSnapshotView = nextOwnsSnapshotView;
        _snapshotOverlay = nextSnapshotOverlay;
        _linkedSnapshotScope = nextLinkedScope;
        _openOverlay = Database.Workspace.Transactions.OverlayOf(primarySession.Cache);
        if (RecordsetType == 4 && _openOverlay is { } overlay)
        {
            (_verifiedOverlayGeneration, _openOverlaySnapshot) = overlay.SnapshotPageImages();
        }
        else
        {
            _openOverlaySnapshot = default;
        }
        _openPublishedSerial = primarySession.Cache.PublishedSerial;
        _rowZeroBookmarked = false;
        _visitedIntermediateRow = false;
        _lastRowViaDirectMoveLast = false;
        if (_selectFamily is { } fam)
        {
            fam.Live.Remove(this);
            _selectFamily = null;
        }
        _familyPopulatedHere = false;
        _movedSinceOpen = false;
        _parentRequeried = false;
        _lostCurrentAfterWhereFailure = false;
        _readsNullAfterAddNewRollback = false;
        _pendingEditSurvivedCommit = false;
        _deletedCurrent = false;
        _deletedCursorOrdinal = -1;
        _deletedAddedRowIndex = -1;
        _emptyAllDeleted = false;
        _findRetainedBof = false;
        _findRetainedEof = false;
        _selectBeforeAndAfter = false;
        _deletedRows = null;
        _deletedOrdinals = null;
        _deletedBaseCount = 0;
        _deletedJoinChildRows = null;
        _lastModifiedRow = null;
        _keyset.Reset();
        _addedRowIndex = -1;
        _addedRowBof = false;
        _addedRowEof = false;
        _noMatch = false;
        _maxVisitedOrdinal = -1;
        _selectOrdinal = next.Bof || next.Eof ? -1 : 0;
        ClearSnapshotRows();
        CaptureNewlyPopulatedSnapshotRows(_selectOrdinal);
        previousDeferredSnapshotReader?.Dispose();
        previousCursor.Dispose();
        previousTempStore?.Dispose();
        previousLinkedScope?.Dispose();
        previousSnapshotOverlay?.Dispose();
        if (previousOwnsSnapshotView)
        {
            previousSnapshotView?.Dispose();
        }
        if (RecordsetType == 4)
        {
            Database.Workspace.Transactions.EndLazyBurst(primarySession.Cache);
        }
        _childBookmarkEpoch++;
        CaptureSeeChangesRow();
        return CallResult.Nothing;
    }

    internal EditFrame? FrameIfMade => _frame;

    internal bool HasPendingEdit =>
        _frame is { Mode: not EditMode.None }
        || (_joinFrames is { } jf && ((jf[0]?.Mode ?? EditMode.None) != EditMode.None || (jf[1]?.Mode ?? EditMode.None) != EditMode.None));

    private CallResult? EditPending(string member) => HasPendingEdit
        ? CallResult.Fail(Failure.NotModelled(
            "NotModelled.QueryRecordsetEditPending",
            $"{member} with an edit pending on a SELECT recordset (not recorded)"))
        : null;

    /// <summary>MoveFirst/MoveLast/MoveNext/MovePrevious/Move discard any pending Edit or AddNew (CUR-EDIT, option-join-addnew-delete #33).</summary>
    private CallResult? DiscardPendingEdit()
    {
        _directReaderOrdinal = -1;
        _lockEditsChangedDuringEdit = false;
        if (_frame is { } frame)
        {
            frame.Discard();
        }
        ReleaseExternalEditLock(transferToTransaction: false);
        if (_joinFrames is not null)
        {
            _joinFrames[0]?.Discard();
            _joinFrames[1]?.Discard();
            _dirtyJoinSource = -1;
            _joinAddNew = false;
            _joinAddParentDirty = false;
            _joinAddChildDirty = false;
            _joinCurrentChildAbsent = false;
            ClearJoinAddParentValues();
            DiscardJoinReaders();
        }
        DiscardComplexChildStage();
        _pendingEditSurvivedCommit = false;
        ClearChunkAppends();
        return null;
    }

    private void ClearJoinAddParentValues()
    {
        if (_joinAddParentValues is null)
        {
            return;
        }
        for (int i = 0; i < _joinAddParentValues.Count; i++)
        {
            NativeVariant v = _joinAddParentValues[i].Value;
            SqlParameters.Release(ref v);
        }
        _joinAddParentValues.Clear();
    }

    private void RestoreJoinAddParentFrame(EditFrame jf0)
    {
        if (jf0.Mode != EditMode.None)
        {
            return;
        }
        EditOutcome reopened = jf0.AddNew();
        if (!reopened.Succeeded || _joinAddParentValues is null)
        {
            return;
        }
        foreach ((ColumnDescriptor col, NativeVariant val) in _joinAddParentValues)
        {
            if (DaoLongValueChunks.TryWrapBinaryBstr(col, val, out OwnedVariant? binaryWrapped))
            {
                using (binaryWrapped)
                {
                    _ = jf0.Assign(col, *binaryWrapped!.Pointer, ExtendedDateTimeWriteMode.SqlUpdateOrDynaset, allowEmptyBstrBinaryNull: true, allowDaoConversions: true);
                }
            }
            else
            {
                _ = jf0.Assign(col, val, ExtendedDateTimeWriteMode.SqlUpdateOrDynaset, allowEmptyBstrBinaryNull: true, allowDaoConversions: true);
            }
        }
    }

    internal EditFrame? FrameIfMadeForSource(int sourceIndex) =>
        sourceIndex == 0 && _isSingleTableRowSelect ? _frame : null;

    internal EditFrame? FrameForSourceIfEditing(int sourceIndex) => sourceIndex switch
    {
        0 when _isSingleTableRowSelect => _frame is { Mode: not EditMode.None } f ? f : null,
        0 or 1 when _isUpdatableJoin || sourceIndex == _distinctRowEditSource => _joinFrames?[sourceIndex] is { Mode: not EditMode.None } jf ? jf : null,
        _ => null,
    };

    private void DiscardJoinReaders()
    {
        if (_joinReaders is not null)
        {
            _joinReaders[0]?.Position(null);
            _joinReaders[1]?.Position(null);
        }
        if (_joinAddReaders is not null)
        {
            _joinAddReaders[0]?.Dispose();
            _joinAddReaders[1]?.Dispose();
            _joinAddReaders = null;
        }
    }

    private void DisposeJoinFrames()
    {
        _dirtyJoinSource = -1;
        _joinCurrentChildAbsent = false;
        _joinAddNew = false;
        _joinAddParentDirty = false;
        _joinAddChildDirty = false;
        ClearJoinAddParentValues();
        if (_joinFrames is not null)
        {
            _joinFrames[0]?.Dispose();
            _joinFrames[1]?.Dispose();
            _joinFrames = null;
        }
        if (_joinReaders is not null)
        {
            _joinReaders[0]?.Dispose();
            _joinReaders[1]?.Dispose();
            _joinReaders = null;
        }
        if (_joinAddReaders is not null)
        {
            _joinAddReaders[0]?.Dispose();
            _joinAddReaders[1]?.Dispose();
            _joinAddReaders = null;
        }
    }

    private static bool HasSingleColumnUniqueIndex(TableDefinition table, ColumnDescriptor column) =>
        FindSingleColumnUniqueIndexName(table, column) is not null;

    private static string? FindSingleColumnUniqueIndexName(TableDefinition table, ColumnDescriptor column)
    {
        const byte UniqueFlag = 0x01;
        const byte IgnoreNullsFlag = 0x02;
        foreach (PhysicalIndex pi in table.PhysicalIndexes)
        {
            if (pi.Columns.Count == 1
                && pi.Columns[0].PhysicalNumber == column.PhysicalNumber
                && (pi.Flags & UniqueFlag) != 0
                && (pi.Flags & IgnoreNullsFlag) == 0)
            {
                foreach (LogicalIndex ix in table.LogicalIndexes)
                {
                    if (ix.PhysicalNumber == pi.Number)
                    {
                        return ix.Name;
                    }
                }
            }
        }
        return null;
    }

    internal bool IsConsistentBlockedJoinKey(ColumnSource sc)
    {
        if (!_isUpdatableJoin || _joinKeys is not { } jk || (_options & 16) != 0)
        {
            return false;
        }
        if (_joinAddNew)
        {
            // r-cursor-1b/option-join-addnew-delete #12..#28, r-fix-cursor-dao/option-join-addnew-delete-consistent and option-join-addnew-delete-omitted #19..#28,
            // join-dynaset-edit-accdb, -mdb: under dbConsistent (0 or 32) AddNew allows parent fields (including parent PK),
            // and allows child fields only when the child join key column is projected in the SELECT.
            if (sc.SourceIndex == 0)
            {
                return false;
            }
            for (int i = 0; i < Cursor.Columns.Count; i++)
            {
                if (Cursor.Columns[i] is { Origin: ColumnOrigin.BaseColumn, SourceColumn: { } col }
                    && col.SourceIndex == _joinChildSource
                    && string.Equals(col.Column.Name, jk.RightColumn, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
            return true;
        }
        return (sc.SourceIndex == 0
                && string.Equals(sc.Column.Name, jk.LeftColumn, StringComparison.OrdinalIgnoreCase)
                && HasSingleColumnUniqueIndex(Plan.Sources[0].Table!, sc.Column))
            || (sc.SourceIndex == 1
                && string.Equals(sc.Column.Name, jk.RightColumn, StringComparison.OrdinalIgnoreCase)
                && HasSingleColumnUniqueIndex(Plan.Sources[1].Table!, sc.Column));
    }

    internal CallResult? JoinMultiSideRefusal(int sourceIndex) =>
        !_joinAddNew && _isUpdatableJoin && _dirtyJoinSource >= 0 && _dirtyJoinSource != sourceIndex
            ? CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetJoinMultiSideEdit",
                "editing columns from both sides of a join in a single Edit/Update (not recorded)"))
            : null;

    internal void NoteJoinAssignment(int sourceIndex, ColumnDescriptor? column = null, in NativeVariant value = default)
    {
        if (_isUpdatableJoin)
        {
            _dirtyJoinSource = sourceIndex;
            if (_joinAddNew)
            {
                if (sourceIndex == 0)
                {
                    _joinAddParentDirty = true;
                    if (column is not null)
                    {
                        _joinAddParentValues ??= [];
                        NativeVariant copy = CopySnapshotVariant(value);
                        for (int i = 0; i < _joinAddParentValues.Count; i++)
                        {
                            if (_joinAddParentValues[i].Column.PhysicalNumber == column.PhysicalNumber)
                            {
                                NativeVariant old = _joinAddParentValues[i].Value;
                                SqlParameters.Release(ref old);
                                _joinAddParentValues[i] = (column, copy);
                                return;
                            }
                        }
                        _joinAddParentValues.Add((column, copy));
                    }
                }
                else if (sourceIndex == _joinChildSource)
                {
                    _joinAddChildDirty = true;
                }
            }
        }
    }

    private void CaptureSeeChangesRow(bool invalidateChild = true)
    {
        if (invalidateChild)
        {
            _directReaderOrdinal = -1;
            DiscardComplexChildStage();
            _childRowToken++;
            _readsNullAfterAddNewRollback = false;
            _pendingEditSurvivedCommit = false;
        }
        if (!_isSingleTableRowSelect || RecordsetType != 2 || !RecordsetOptions.HasSeeChanges(_options))
        {
            return;
        }
        _seeChangesRow = null;
        _seeChangesValues = null;
        if (Closed || IsAtBof || IsAtEof)
        {
            return;
        }
        TableDefinition? table = Plan.Sources[0].Table;
        if (table is null)
        {
            return;
        }
        RowId? rowId;
        if (_appendOnly)
        {
            rowId = _appendOnlyIndex >= 0 && _appendOnlyIndex < _appendOnlyRows!.Count ? _appendOnlyRows[_appendOnlyIndex] : null;
        }
        else if (IsOnAddedRow)
        {
            rowId = CurrentSingleTableRowId();
        }
        else
        {
            int baseOrdinal = -1;
            for (int i = 0; i < Cursor.Columns.Count; i++)
            {
                if (Cursor.Columns[i] is { Origin: ColumnOrigin.BaseColumn, SourceColumn.SourceIndex: 0 })
                {
                    baseOrdinal = i;
                    break;
                }
            }
            if (baseOrdinal < 0 || !Cursor.Read(baseOrdinal, out _, out _))
            {
                return;
            }
            rowId = (((IExpressionRow)Cursor).Source(0) as RowReader)?.Current;
        }
        if (rowId is not { } row)
        {
            return;
        }
        ComDatabaseSession primarySession = PrimarySession;
        _seeChangesReader ??= RowReader.Open(new PageSource(primarySession.Cache), primarySession.Format, table, Math.Max(primarySession.PageCount, primarySession.Cache.KnownExtentPages), out _);
        if (_seeChangesReader is not { } reader)
        {
            return;
        }
        reader.Position(row);
        IReadOnlyList<ColumnDescriptor> columns = table.Columns;
        var values = new NativeValue[columns.Count];
        for (int i = 0; i < columns.Count; i++)
        {
            FieldResult read = reader.Read(columns[i]);
            if (!read.Succeeded)
            {
                return;
            }
            values[i] = read.Value;
        }
        _seeChangesRow = row;
        _seeChangesValues = values;
        _seeChangesSerial = primarySession.Cache.PublishedSerial;
    }

    private bool HasSeeChangesConflict(TableDefinition table)
    {
        ComDatabaseSession primarySession = PrimarySession;
        if (!RecordsetOptions.HasSeeChanges(_options)
            || _seeChangesRow is not { } row
            || _seeChangesValues is not { } snapshot
            || primarySession.Cache.PublishedSerial == _seeChangesSerial)
        {
            return false;
        }
        _seeChangesReader?.Dispose();
        _seeChangesReader = RowReader.Open(new PageSource(primarySession.Cache), primarySession.Format, table, Math.Max(primarySession.PageCount, primarySession.Cache.KnownExtentPages), out _);
        if (_seeChangesReader is not { } reader)
        {
            return false;
        }
        reader.Position(row);
        IReadOnlyList<ColumnDescriptor> columns = table.Columns;
        var refreshed = new NativeValue[columns.Count];
        bool changed = false;
        bool allRead = true;
        for (int i = 0; i < columns.Count; i++)
        {
            FieldResult current = reader.Read(columns[i]);
            if (!current.Succeeded)
            {
                allRead = false;
                changed = true;
                break;
            }
            refreshed[i] = current.Value;
            if (!NativeValue.SameStored(current.Value, snapshot[i]))
            {
                changed = true;
            }
        }
        if (!changed)
        {
            _seeChangesSerial = primarySession.Cache.PublishedSerial;
            return false;
        }
        if (allRead)
        {
            _seeChangesValues = refreshed;
            _seeChangesSerial = primarySession.Cache.PublishedSerial;
        }
        else
        {
            _seeChangesRow = null;
            _seeChangesValues = null;
        }
        return true;
    }

    private readonly record struct SourceCacheEntry(
        ComDatabaseSession Session,
        CatalogEntry? Entry,
        string SourceTableName,
        string DbName,
        string TableName);

    private SourceCacheEntry[]? _sourceCache;
    private ulong _sourceCacheSerial;
    private int _sourceCacheSqlGen;
    private int _sourceCacheCatalogEpoch;
    private PrivateOverlay? _sourceCacheOverlay;
    private BoundSelect? _sourceCachePlan;

    private SourceCacheEntry[] EnsureSourceCache()
    {
        ulong serial = Database.Session.Cache.PublishedSerial;
        int sqlGen = Database.SqlSchemaGeneration;
        int catalogEpoch = Database.ExternalCatalogEpoch;
        PrivateOverlay? overlay = Database.Workspace.Transactions.OverlayOf(Database.Session.Cache);
        if (_sourceCache is { } cached
            && _sourceCacheSerial == serial
            && _sourceCacheSqlGen == sqlGen
            && _sourceCacheCatalogEpoch == catalogEpoch
            && ReferenceEquals(_sourceCacheOverlay, overlay)
            && ReferenceEquals(_sourceCachePlan, Plan))
        {
            return cached;
        }
        int count = Plan.Sources.Count;
        var entries = new SourceCacheEntry[count];
        for (int i = 0; i < count; i++)
        {
            ComDatabaseSession session = ResolveSessionOfSource(i, out CatalogEntry? entry);
            string dbName = SourceDatabaseName(i, session, entry, out string tableName);
            entries[i] = new SourceCacheEntry(session, entry, Plan.Sources[i].TableName, dbName, tableName);
        }
        _sourceCache = entries;
        _sourceCacheSerial = serial;
        _sourceCacheSqlGen = sqlGen;
        _sourceCacheCatalogEpoch = catalogEpoch;
        _sourceCacheOverlay = overlay;
        _sourceCachePlan = Plan;
        return entries;
    }

    internal ComDatabaseSession SessionOfSource(int sourceIndex, out CatalogEntry? entry)
    {
        if ((uint)sourceIndex < (uint)Plan.Sources.Count)
        {
            SourceCacheEntry[] cache = EnsureSourceCache();
            ref readonly SourceCacheEntry src = ref cache[sourceIndex];
            entry = src.Entry;
            return src.Session;
        }
        entry = null;
        return Database.Session;
    }

    private ComDatabaseSession ResolveSessionOfSource(int sourceIndex, out CatalogEntry? entry)
    {
        if ((uint)sourceIndex < (uint)Plan.Sources.Count
            && Plan.Sources[sourceIndex].Table is { } table
            && Database.Sql.TryGetLinkedTarget(table, out ComDatabaseSession? linkedSession, out CatalogEntry? linkedEntry)
            && linkedSession is not null)
        {
            entry = linkedEntry;
            return linkedSession;
        }
        string tableName = (uint)sourceIndex < (uint)Plan.Sources.Count ? Plan.Sources[sourceIndex].TableName : string.Empty;
        entry = tableName.Length > 0
            ? Database.Catalog.LocalTables(Database.Format).FirstOrDefault(e => string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase))
            : null;
        return Database.Session;
    }

    private ComDatabaseSession SessionOfTableName(string tableName, out CatalogEntry? entry)
    {
        for (int i = 0; i < Plan.Sources.Count; i++)
        {
            if (string.Equals(Plan.Sources[i].TableName, tableName, StringComparison.OrdinalIgnoreCase))
            {
                return SessionOfSource(i, out entry);
            }
        }
        entry = Database.Catalog.LocalTables(Database.Format)
            .FirstOrDefault(e => string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase));
        return Database.Session;
    }

    private ComDatabaseSession ResolvePrimarySessionDirect()
    {
        if (Database.Sql.HasLinkedTargetSessions
            && Plan.Sources.Count > 0
            && Plan.Sources[0].Table is { } table
            && Database.Sql.TryGetLinkedTarget(table, out ComDatabaseSession? linkedSession, out _)
            && linkedSession is not null)
        {
            return linkedSession;
        }
        return Database.Session;
    }

    internal ComDatabaseSession PrimarySession => !Database.Sql.HasLinkedTargetSessions
        ? Database.Session
        : (Plan.Sources.Count > 0 ? SessionOfSource(0, out _) : Database.Session);

    internal bool HasComplexColumn => _hasComplexColumn;

    private static bool HasAnyComplexColumn(IReadOnlyList<ResultColumn> columns)
    {
        for (int i = 0; i < columns.Count; i++)
        {
            if (columns[i] is { Origin: ColumnOrigin.BaseColumn, SourceColumn.Column.TypeCode: NativeTypes.Complex })
            {
                return true;
            }
        }
        return false;
    }

    internal bool TryReadDirectBaseColumn(int ordinal, bool fromCollect, bool fromGetRows, out CallResult result)
    {
        if (_canUseDirectBaseRead
            && _snapshotRows is null
            && _directReaderOrdinal == _selectOrdinal
            && _selectOrdinal >= 0
            && _directBaseReader is { Current: not null } reader)
        {
            ResultColumn readColumn = Cursor.Columns[ordinal];
            ColumnDescriptor col = _directBaseColumns is not null
                ? _directBaseColumns[ordinal]
                : readColumn.SourceColumn!.Column;
            result = DaoFieldValueCodec.ReadSelectBaseColumnFromReader(
                reader,
                col,
                readColumn,
                this,
                fromCollect,
                fromGetRows);
            return true;
        }
        result = default;
        return false;
    }

    internal void NoteDirectBaseReaderPositioned()
    {
        if (_canUseDirectBaseRead
            && _snapshotRows is null
            && _selectOrdinal >= 0
            && _directBaseReader is { Current: not null })
        {
            _directReaderOrdinal = _selectOrdinal;
        }
    }

    private string SourceDatabaseName(int sourceIndex, ComDatabaseSession session, CatalogEntry? entry, out string tableName)
    {
        if (entry is not null)
        {
            tableName = entry.Name;
            return session.FilePath ?? Database.Name;
        }
        tableName = Plan.Sources[sourceIndex].TableName;
        return Database.Name;
    }

    private bool IsCounterAhead(int sourceIndex, AutoNumberCounter counter)
    {
        ComDatabaseSession srcSession = SessionOfSource(sourceIndex, out CatalogEntry? srcEntry);
        string srcDb = SourceDatabaseName(sourceIndex, srcSession, srcEntry, out string srcTable);
        return Database.Engine.Changes.CounterAhead(srcDb, srcTable, counter);
    }

    /// <summary>
    /// Shared <see cref="EditFrame"/> for single-table updatable SELECT dynasets across depths 0..2
    /// (<c>r-q42-field-rule-and</c>, <c>r-q50/dao-edit-buf-commit-rb-*</c>, <c>dao-edit-buf-nested-partial-*</c>,
    /// <c>r-q52/mh-rofirst-dynaset-edit-*</c>) and 2-table keyed <c>INNER JOIN</c> dynasets (<c>r-q50/dao-opt-join-seechanges-*</c>).
    /// </summary>
    internal EditFrame? EditFrameForSource(string member, int sourceIndex, out CallResult refused)
    {
        refused = default;
        if (RecordsetType != 2)
        {
            if (RecordsetType == 4 && member is "Edit" or "AddNew" or "Delete" or "Update" or "CancelUpdate")
            {
                // r-fix-cursor-dao/assign-without-edit-own-transaction (calls 129, 131, 136),
                // r-def-cursor-dao/delete-by-other-cursor-current-row (calls 105, 109), assign-without-edit-by-type:
                // Edit, AddNew, Delete, Update and CancelUpdate on any SELECT snapshot (4) fail 3251 without IErrorInfo.
                refused = Fail(3251, DaoErrors.NotSupportedForType);
                return null;
            }
            refused = CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetEditType",
                $"{member} on a type {RecordsetType} SELECT recordset (only single-table and keyed join dynasets, and snapshot 3251, are recorded)"));
            return null;
        }
        if (IsKnownNonUpdatable)
        {
            if (member is "Edit" or "AddNew" or "Delete")
            {
                refused = Fail(MutationError.ReadOnly, "Cannot update. Database or object is read-only.");
                return null;
            }
            if (member == "Field.Value put")
            {
                refused = CallResult.Fail(Failure.Dao(MutationError.ReadOnly, "DAO.Field", "Cannot update. Database or object is read-only.") with { PublishesErrorInfo = true });
                return null;
            }
            if (member is "Update" or "CancelUpdate")
            {
                refused = Fail(MutationError.NoEdit, "Update or CancelUpdate without AddNew or Edit.");
                return null;
            }
            refused = CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetEditReadOnly",
                $"{member} on a non-updatable SELECT dynaset (not recorded)"));
            return null;
        }
        if (Cursor.Updatable is null)
        {
            refused = CallResult.Fail(Failure.NotModelled(
                Cursor.UpdatableOpen ?? "NotModelled.QueryRecordsetEditShape",
                $"{member} on an unrecorded SELECT dynaset shape (not recorded)"));
            return null;
        }
        bool allowedJoinEdit = (_isUpdatableJoin && member is "Edit" or "AddNew" or "Delete" or "Update" or "CancelUpdate" or "Field.Value put")
            || (_distinctRowEditSource >= 0 && sourceIndex == _distinctRowEditSource && member is "Edit" or "Delete" or "Update" or "Field.Value put");
        if (!_isSingleTableRowSelect && !allowedJoinEdit)
        {
            string code = _joinKeys is not null && Plan.Sources.Count == 2
                ? "NotModelled.QueryRecordsetJoinCardinality"
                : "NotModelled.QueryRecordsetEditShape";
            refused = CallResult.Fail(Failure.NotModelled(
                code,
                $"{member} on a non-single-table SELECT recordset (not recorded)"));
            return null;
        }
        if (sourceIndex < 0 || sourceIndex >= Plan.Sources.Count || Plan.Sources[sourceIndex].Table is not { } table)
        {
            refused = CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetEditShape",
                $"{member} on SELECT source {sourceIndex} (not recorded)"));
            return null;
        }
        if (Database.InheritedWritable && (Database.Exclusive || member is not ("Edit" or "Update" or "Field.Value put")))
        {
            refused = DatabaseObject.InheritedWriteRefusal($"SELECT Recordset.{member}");
            return null;
        }
        if (_distinctRowEditSource >= 0 && (_openLevels.Length > 0 || Database.Workspace.Transactions.Depth > 0 || Database.InheritedWritable || IsMdb || _options != 0))
        {
            refused = CallResult.Fail(Failure.NotModelled(
                "NotModelled.DistinctRowJoinEdit",
                $"{member} on a DISTINCTROW joined SELECT dynaset outside ACCDB depth-0 options-0 read-write context is not recorded"));
            return null;
        }
        if (_openLevels.Length >= 2 || Database.Workspace.Transactions.Depth > 2)
        {
            refused = CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetEditTransaction",
                $"{member} on a SELECT dynaset at open depth {_openLevels.Length} / current depth {Database.Workspace.Transactions.Depth} (not recorded)"));
            return null;
        }
        if (_isSingleTableRowSelect)
        {
            if (_frame is { } existing)
            {
                if (member == "AddNew" && existing.Mode == EditMode.None && !_frameMayHaveDeferredCounts)
                {
                    ComDatabaseSession existingSession = SessionOfSource(sourceIndex, out CatalogEntry? existingEntry);
                    if (existingEntry is not null && !existingSession.IsCurrentEditContext(existingEntry.Id, existing.Table))
                    {
                        existing.Dispose();
                        _frame = null;
                        _editReader?.Dispose();
                        _editReader = null;
                    }
                    else
                    {
                        return existing;
                    }
                }
                else
                {
                    return existing;
                }
            }
        }
        else if (_joinFrames?[sourceIndex] is { } existingJoin)
        {
            return existingJoin;
        }
        SourceSlot source = Plan.Sources[sourceIndex];
        ComDatabaseSession session = SessionOfSource(sourceIndex, out CatalogEntry? entry);
        if (entry is null)
        {
            refused = CallResult.Fail(Failure.NotImplemented($"{member} on SELECT source '{source.TableName}', which the catalog does not list"));
            return null;
        }
        TableEditContext? context = ReferenceEquals(session, Database.Session)
            ? Database.EditContext(entry, out string? contextFailure)
            : session.EditContext(entry, out contextFailure);
        if (context is null)
        {
            refused = CallResult.Fail(Failure.NotImplemented($"{member} when table '{source.TableName}' edit semantics cannot be compiled: {contextFailure}"));
            return null;
        }
        ulong editExtent = PageAllocator.ExtentOf(session.Cache, session.PageCount, Database.Workspace.Transactions.OverlayOf(session.Cache));
        if (RowReader.Open(new PageSource(session.Cache, Database.Workspace.Transactions), session.Format, context.Semantics.Table, editExtent, out TraversalFailure? openFailure) is not { } reader)
        {
            refused = CallResult.Fail(Failure.NotImplemented($"{member} when table '{source.TableName}' cannot be opened for edit: {openFailure?.Predicate}"));
            return null;
        }
        var frame = new EditFrame(context, reader, Database.Workspace.Transactions, updatable: true)
        {
            LockEdits = _pessimistic,
            AllowExplicitTxnReedit = true,
            DeferInsertTableDefCounts = _isSingleTableRowSelect && context.Semantics.AutoNumber is null,
        };
        if (_isSingleTableRowSelect)
        {
            _editReader = reader;
            _frame = frame;
        }
        else
        {
            _joinReaders ??= new RowReader?[Plan.Sources.Count];
            _joinFrames ??= new EditFrame?[Plan.Sources.Count];
            _joinReaders[sourceIndex] = reader;
            _joinFrames[sourceIndex] = frame;
        }
        return frame;
    }

    private CallResult EditModeValue()
    {
        if (RecordsetType == 4)
        {
            // r-fix-cursor-dao/assign-without-edit-own-transaction (call 133): EditMode on a SELECT snapshot is 0.
            return Int16(0);
        }
        if (RecordsetType == 2
            && IsKnownNonUpdatable
            && !Database.InheritedWritable
            && _openLevels.Length < 2
            && Database.Workspace.Transactions.Depth <= 2)
        {
            // r-def-cursor-dao/prov-aggregate-groupby (#17, #41), prov-distinct-distinctrow-plain (#17, #41, #65),
            // prov-union-crosstab (#17), r-fix-cursor-dao/prov-sources-errors-per-call (#27, #57, #87, #117, #147, #177):
            // non-updatable type-2 SELECT dynasets report EditMode 0 at transaction depth 0..2.
            return Int16(0);
        }
        if (RecordsetType != 2
            || (!_isSingleTableRowSelect && !_isUpdatableJoin)
            || Cursor.Updatable != true
            || Database.InheritedWritable
            || _openLevels.Length >= 2
            || Database.Workspace.Transactions.Depth > 2)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetEditMode",
                $"EditMode on a type {RecordsetType} SELECT recordset in this state (not recorded)"));
        }
        if (Database.ReadOnly || !RecordsetOptions.Updatable(RecordsetType, _options, readOnlyDatabase: false))
        {
            return Int16(0);
        }
        if (_isUpdatableJoin)
        {
            // r-fix-cursor-dao/prov-outer-join-cancel-after-failed-update call 25:
            // Edit on an unmatched LEFT JOIN row prepares parent Edit (1) + child AddNew (2); EditMode reads 1 even after child assignment/failed Update.
            EditMode mode = _joinAddNew
                ? (_joinFrames?[_joinChildSource]?.Mode is { } cm && cm != EditMode.None ? cm : (_joinFrames?[0]?.Mode ?? EditMode.None))
                : _joinCurrentChildAbsent
                    ? (_joinFrames?[0]?.Mode ?? EditMode.None)
                    : (_dirtyJoinSource >= 0 ? (_joinFrames?[_dirtyJoinSource]?.Mode ?? EditMode.None) : (_joinFrames?[0]?.Mode ?? EditMode.None));
            return Int16((short)mode);
        }
        return Int16((short)(_frame?.Mode ?? EditMode.None));
    }

    private CallResult Edit()
    {
        if (_isUpdatableJoin
            && _joinCurrentChildAbsent
            && (_joinFrames?[0]?.Mode ?? EditMode.None) == EditMode.Edit)
        {
            // r-def-cursor-dao/prov-outer-join-absent-side call 29: calling Edit() again after a failed child Update
            // discards the pending parent/child edit buffers and restarts a fresh Edit on the current unmatched row.
            _joinFrames![0]?.Discard();
            _joinFrames[1]?.Discard();
            _dirtyJoinSource = -1;
            _joinCurrentChildAbsent = false;
        }
        else if (EditPending("Edit") is { } pending)
        {
            return pending;
        }
        if (_distinctRowEditSource >= 0)
        {
            if (EditFrameForSource("Edit", _distinctRowEditSource, out CallResult drRefused) is not { } drFrame)
            {
                return drRefused;
            }
            if (RecordsetOptions.HasSeeChanges(_options))
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.QueryRecordsetJoinSeeChangesEdit",
                    "Edit on a joined SELECT dynaset with dbSeeChanges is not recorded"));
            }
            if (IsAtBof || IsAtEof || _deletedCurrent)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.QueryRecordsetEditNoCurrentRecord",
                    "Edit at BOF/EOF or on a deleted row on a SELECT dynaset (not recorded)"));
            }
            PositionJoinCursorSources();
            if ((((IExpressionRow)Cursor).Source(_distinctRowEditSource) as RowReader)?.Current is not { } drRow)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.QueryRecordsetEditPosition",
                    "Edit on a DISTINCTROW joined SELECT dynaset whose contributing source cursor has no current row (not recorded)"));
            }
            _joinReaders![_distinctRowEditSource]!.Position(drRow);
            CallResult drEdit = EditPublication.Of(drFrame.Edit(), Database);
            if (drEdit.Failure is null)
            {
                _dirtyJoinSource = _distinctRowEditSource;
            }
            return drEdit;
        }
        if (EditFrameForSource("Edit", 0, out CallResult refused) is not { } frame)
        {
            return refused;
        }
        EditFrame? frame1 = null;
        if (_isUpdatableJoin)
        {
            frame1 = EditFrameForSource("Edit", 1, out CallResult refused1);
            if (frame1 is null)
            {
                return refused1;
            }
        }
        if (_isUpdatableJoin && RecordsetOptions.HasSeeChanges(_options))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetJoinSeeChangesEdit",
                "Edit on a joined SELECT dynaset with dbSeeChanges is not recorded"));
        }
        if (IsAtBof || IsAtEof)
        {
            return _appendOnly
                ? Fail(3021, DaoErrors.NoCurrentRecord)
                : CallResult.Fail(Failure.NotModelled(
                    "NotModelled.QueryRecordsetEditNoCurrentRecord",
                    "Edit at BOF/EOF on a SELECT dynaset (not recorded)"));
        }
        if (_isSingleTableRowSelect && _appendOnly)
        {
            if (_appendOnlyIndex < 0 || _appendOnlyIndex >= _appendOnlyRows!.Count)
            {
                return Fail(3021, DaoErrors.NoCurrentRecord);
            }
            return BeginSingleTableEdit(frame, _appendOnlyRows[_appendOnlyIndex]);
        }
        if (_isSingleTableRowSelect && IsOnAddedRow)
        {
            if (CurrentSingleTableRowId() is not { } addedRow)
            {
                return Fail(3021, DaoErrors.NoCurrentRecord);
            }
            return BeginSingleTableEdit(frame, addedRow);
        }
        if (_isSingleTableRowSelect)
        {
            int baseOrdinal = -1;
            for (int i = 0; i < Cursor.Columns.Count; i++)
            {
                if (Cursor.Columns[i] is { Origin: ColumnOrigin.BaseColumn, SourceColumn.SourceIndex: 0 })
                {
                    baseOrdinal = i;
                    break;
                }
            }
            if (baseOrdinal < 0)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.QueryRecordsetEditNoBaseColumn",
                    "Edit on a SELECT dynaset with no projected base column (not recorded)"));
            }
            if (!Cursor.Read(baseOrdinal, out _, out SqlFailure? readFailure))
            {
                if (readFailure!.IsNotModelled)
                {
                    return CallResult.Fail(Failure.NotModelled(readFailure.NotModelled!, readFailure.Message));
                }
                if (readFailure.Number == 3167 && RecordsetType == 2 && !_deletedCurrent)
                {
                    // evidence/r-q106-ready-gate/action-deleted-record-and-multiuser-lock-edges-accdb-mdb
                    // (c25c5afc7d.a1 calls a:46 ACCDB, a:241 MDB):
                    // Edit() on a single-table SELECT dynaset positioned on a peer-deleted row (_deletedCurrent == false)
                    // fails DAO 3167 ("Record is deleted.", source "DAO.Recordset", IErrorInfo absent).
                    return Fail(3167, DaoErrors.RecordDeleted);
                }
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.QueryRecordsetEditReadFailure",
                    $"Edit on a SELECT dynaset when reading current row failed with ACE {readFailure.Number} ({readFailure.Message}; not recorded)"));
            }
            if (((IExpressionRow)Cursor).Source(0) is not RowReader sourceReader || sourceReader.Current is not { } currentRow)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.QueryRecordsetEditPosition",
                    "Edit on a SELECT dynaset whose source cursor has no current row (not recorded)"));
            }
            return BeginSingleTableEdit(frame, currentRow);
        }
        RowId? row0;
        RowId? row1;
        if (IsOnAddedRow && _keyset.SlotAt(_addedRowIndex) is { } addedJoinSlot)
        {
            row0 = addedJoinSlot.Primary;
            row1 = addedJoinSlot.Secondary;
        }
        else
        {
            PositionJoinCursorSources();
            row0 = (((IExpressionRow)Cursor).Source(0) as RowReader)?.Current;
            row1 = (((IExpressionRow)Cursor).Source(1) as RowReader)?.Current;
        }
        if (row0 is not { } r0)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetEditPosition",
                "Edit on a joined SELECT dynaset whose left source cursor has no current row (not recorded)"));
        }
        _dirtyJoinSource = -1;
        _joinAddNew = false;
        if (row1 is { } r1)
        {
            _joinCurrentChildAbsent = false;
            _joinReaders![0]!.Position(r0);
            _joinReaders[1]!.Position(r1);
            CallResult edit0 = EditPublication.Of(frame.Edit(), Database);
            if (edit0.Failure is not null)
            {
                return edit0;
            }
            CallResult edit1 = EditPublication.Of(frame1!.Edit(), Database);
            if (edit1.Failure is not null)
            {
                frame.Discard();
                return edit1;
            }
            return CallResult.Nothing;
        }
        if (_joinKeys is { Kind: JoinKind.Left } jk)
        {
            // evidence/r-q54-excl-ddl-ix-cmd/join-dynaset-edit-accdb, -mdb (calls 194-220):
            // unmatched LEFT JOIN row edits the parent (source 0) and prepares an AddNew on the absent child (source 1)
            // with the child join key populated from the parent join key, so assigning a child column and calling Update
            // attempts an insert (failing 3058 when child PK is Null).
            _joinCurrentChildAbsent = true;
            _joinReaders![0]!.Position(r0);
            CallResult edit0 = EditPublication.Of(frame.Edit(), Database);
            if (edit0.Failure is not null)
            {
                _joinCurrentChildAbsent = false;
                return edit0;
            }
            CallResult add1 = EditPublication.Of(frame1!.AddNew(), Database);
            if (add1.Failure is not null)
            {
                frame.Discard();
                _joinCurrentChildAbsent = false;
                return add1;
            }
            ColumnDescriptor? parentKeyCol = Plan.Sources[0].Table!.Columns
                .FirstOrDefault(c => string.Equals(c.Name, jk.LeftColumn, StringComparison.OrdinalIgnoreCase));
            ColumnDescriptor? childKeyCol = Plan.Sources[1].Table!.Columns
                .FirstOrDefault(c => string.Equals(c.Name, jk.RightColumn, StringComparison.OrdinalIgnoreCase));
            if (parentKeyCol is null || childKeyCol is null)
            {
                frame.Discard();
                frame1.Discard();
                _joinCurrentChildAbsent = false;
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.QueryRecordsetLeftJoinKeyType",
                    "Edit on an unmatched LEFT JOIN row whose join key columns could not be resolved (not recorded)"));
            }
            FieldResult parentKeyVal = _joinReaders[0]!.Read(parentKeyCol);
            if (!parentKeyVal.Succeeded || parentKeyVal.Value.Kind != NativeKind.Long)
            {
                frame.Discard();
                frame1.Discard();
                _joinCurrentChildAbsent = false;
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.QueryRecordsetLeftJoinKeyType",
                    $"Edit on an unmatched LEFT JOIN row with non-Long join key ({parentKeyVal.Value.Kind}: not recorded)"));
            }
            var keyVar = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (int)parentKeyVal.Value.Integer };
            frame1.Assign(childKeyCol, keyVar, ExtendedDateTimeWriteMode.SqlUpdateOrDynaset);
            return CallResult.Nothing;
        }
        return CallResult.Fail(Failure.NotModelled(
            "NotModelled.QueryRecordsetEditPosition",
            "Edit on a joined SELECT dynaset whose right source cursor has no current row (not recorded)"));
    }

    private CallResult BeginSingleTableEdit(EditFrame frame, RowId targetRow)
    {
        if (HasSeeChangesConflict(Plan.Sources[0].Table!))
        {
            return Fail(MutationError.WriteConflict, "The Microsoft Access database engine stopped the process because you and another user are attempting to change the same data at the same time.");
        }
        int editLockDelta = 0;
        if (frame.Updatable && Database.Workspace.Transactions.Depth > 0)
        {
            int editLockCost = 1 + frame.Table.Semantics.Table.PhysicalIndexes.Count;
            editLockDelta = Math.Max(0, editLockCost - _pendingTxnEditLocks);
            if (editLockDelta > 0 && !Database.Workspace.TryReserveTxnEditLocks(editLockDelta))
            {
                return Fail(3052, DaoErrors.MaxLocksExceeded);
            }
        }
        ulong? acquiredExternalPage = null;
        int acquiredExternalRowSlot = -1;
        bool acquiredExternalIsRowLevel = false;
        TableDefinition targetTable = Plan.Sources[0].Table!;
        bool alreadyHoldingTargetLock = _externalEditLockPage == targetRow.Page
            && (!_externalEditLockIsRowLevel || _externalEditLockRowSlot == targetRow.Row);
        if (frame.Updatable
            && frame.LockEdits
            && !Database.Sql.IsLinkedTargetTable(targetTable)
            && Database.Session.HasExternalLockFile
            && !alreadyHoldingTargetLock
            && !Database.Session.IsExternalPageLockHeldInProcessByOther(targetRow.Page, EngineKind.Ado))
        {
            // evidence/r-q103-ready-gate/lock-xproc-3proc-slots-and-ado-dao-interop-accdb-mdb (312b016bb8.a1
            // calls b:53..58, b:226..231): when a peer ADO row-level opener (Jet OLEDB:Database Locking Mode = 1)
            // established row-level locking on the database, DAO dbPessimistic Edit participates in row-level locking
            // (failing 3218 on the locked row and succeeding on sibling rows of the same 4 KB page).
            bool useRowLevel = Database.Session.IsDatabaseRowLockModeActive();
            bool lockGranted = useRowLevel
                ? Database.Session.TryAcquireExternalRowLock(targetRow.Page, targetRow.Row, Database.Engine.LockWait, out string holderUser, out string holderMachine, out ExternalPageLockConflict lockConflict)
                : Database.Session.TryAcquireExternalPageLock(targetRow.Page, Database.Engine.LockWait, out holderUser, out holderMachine, out lockConflict);
            if (!lockGranted && !useRowLevel && lockConflict == ExternalPageLockConflict.RowLocked)
            {
                useRowLevel = true;
                lockGranted = Database.Session.TryAcquireExternalRowLock(
                    targetRow.Page,
                    targetRow.Row,
                    Database.Engine.LockWait with { Retries = 0 },
                    out holderUser,
                    out holderMachine,
                    out lockConflict);
            }
            if (!lockGranted)
            {
                if (!Database.Session.IsExternalPageLockHeldInProcessByOther(targetRow.Page, EngineKind.Ado))
                {
                    if (editLockDelta > 0)
                    {
                        Database.Workspace.ReleaseTxnEditLocks(editLockDelta);
                    }
                    return lockConflict == ExternalPageLockConflict.RowLocked
                        ? Fail(3218, DaoErrors.RecordLocked)
                        : Fail(3260, DaoErrors.RecordLockedByUser(holderUser, holderMachine));
                }
            }
            else
            {
                acquiredExternalPage = targetRow.Page;
                acquiredExternalRowSlot = useRowLevel ? targetRow.Row : -1;
                acquiredExternalIsRowLevel = useRowLevel;
                Database.Session.RefreshExternallyModifiedPages(filterPages: [0UL, targetRow.Page]);
            }
        }
        else if (frame.Updatable
            && !frame.LockEdits
            && !RecordsetOptions.HasSeeChanges(_options)
            && !Database.Sql.IsLinkedTargetTable(targetTable)
            && Database.Session.HasExternalLockFile)
        {
            // evidence/r-q103-ready-gate/lock-xproc-3proc-slots-and-ado-dao-interop-accdb-mdb (312b016bb8.a1
            // calls b:144..146, b:317..319): a fresh dbOptimistic Edit (options=0) after a peer commits snapshots the
            // current committed row from disk so the subsequent Update succeeds, whereas dbSeeChanges (options=512;
            // evidence/r-q106-ready-gate/action-deleted-record-and-multiuser-lock-edges-accdb-mdb c25c5afc7d.a1
            // calls a:156..165, a:339..348) keeps the cached pre-image at Edit() so Update() fails DAO 3197.
            Database.Session.RefreshExternallyModifiedPages(filterPages: [0UL, targetRow.Page]);
        }
        _editReader!.Position(targetRow);
        CallResult editRes = EditPublication.Of(frame.Edit(), Database);
        if (editRes.Failure is null)
        {
            _lockEditsChangedDuringEdit = false;
            if (acquiredExternalPage is ulong newlyLocked)
            {
                ReleaseExternalEditLock(transferToTransaction: false);
                _externalEditLockPage = newlyLocked;
                _externalEditLockRowSlot = acquiredExternalRowSlot;
                _externalEditLockIsRowLevel = acquiredExternalIsRowLevel;
            }
            else if (!frame.LockEdits)
            {
                ReleaseExternalEditLock(transferToTransaction: false);
            }
            _pendingTxnEditLocks += editLockDelta;
            _readsNullAfterAddNewRollback = false;
            _pendingEditSurvivedCommit = false;
            DiscardComplexChildStage();
            ClearChunkAppends();
        }
        else
        {
            if (acquiredExternalPage is ulong failedPage)
            {
                if (acquiredExternalIsRowLevel)
                {
                    Database.Session.ReleaseExternalRowLock(failedPage, acquiredExternalRowSlot);
                }
                else
                {
                    Database.Session.ReleaseExternalPageLock(failedPage);
                }
            }
            if (editLockDelta > 0)
            {
                Database.Workspace.ReleaseTxnEditLocks(editLockDelta);
            }
        }
        return editRes;
    }

    private CallResult AddNew()
    {
        if (_isUpdatableJoin && HasPendingEdit)
        {
            // r-cursor-1b/option-join-addnew-delete call 83: AddNew on an updatable join dynaset after a failed Update
            // discards the pending join edit buffer and begins a fresh AddNew.
            DiscardPendingEdit();
        }
        else if (EditPending("AddNew") is { } pending)
        {
            return pending;
        }
        if (_isUpdatableJoin)
        {
            if (EditFrameForSource("AddNew", 0, out CallResult parentRefused) is not { } parentFrame)
            {
                return parentRefused;
            }
            if (EditFrameForSource("AddNew", _joinChildSource, out CallResult joinRefused) is not { } childFrame)
            {
                return joinRefused;
            }
            if (parentFrame.Updatable && parentFrame.Table.Counter is { } parentCounter
                && IsCounterAhead(0, parentCounter))
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.Edit.UnpublishedCounter",
                    $"another Database of this engine issued AutoNumber values of '{Plan.Sources[0].TableName}' that the file's counter does not hold yet"));
            }
            if (childFrame.Updatable && childFrame.Table.Counter is { } joinCounter
                && IsCounterAhead(_joinChildSource, joinCounter))
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.Edit.UnpublishedCounter",
                    $"another Database of this engine issued AutoNumber values of '{Plan.Sources[_joinChildSource].TableName}' that the file's counter does not hold yet"));
            }
            CallResult addParent = EditPublication.Of(parentFrame.AddNew());
            if (addParent.Failure is not null)
            {
                return addParent;
            }
            CallResult addRes = EditPublication.Of(childFrame.AddNew());
            if (addRes.Failure is null)
            {
                _joinAddNew = true;
                _joinCurrentChildAbsent = false;
                _joinAddParentDirty = false;
                _joinAddChildDirty = false;
                ClearJoinAddParentValues();
                _dirtyJoinSource = -1;
            }
            else
            {
                parentFrame.Discard();
            }
            return addRes;
        }
        if (_appendOnly && Database.Workspace.Transactions.Depth > 0)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetAppendOnlyTransaction",
                "AddNew on a dbAppendOnly SELECT dynaset inside an active transaction (not recorded)"));
        }
        if (RecordsetType == 2 && !IsKnownNonUpdatable && !Database.InheritedWritable && _isSingleTableRowSelect && Plan.Sources.Count > 0)
        {
            // Refresh page 0/1 and the target TableDef segment chain BEFORE binding EditFrame/TableEditContext so an
            // already-open Dynaset sees peer committed AutoNumber advances without Rollback (evidence/r-q108-ready-gate/
            // expr-functions-contexts-and-complex-edges-accdb-mdb 1e75b79cd3.a1 calls a:1020-1035, b:10-12) and Update's
            // RefreshTablePagesBeforeWrite sees the pending external write epoch (evidence/r-lock-3-4-txn/
            // write-alloc-counter-rollback e2ab27fc67.a1).
            Database.RefreshTargetTableDefBeforeAddNew(Plan.Sources[0].TableName);
        }
        if (EditFrameForSource("AddNew", 0, out CallResult refused) is not { } frame)
        {
            return refused;
        }
        if (frame.Updatable && frame.Table.Counter is { } counter
            && IsCounterAhead(0, counter))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.Edit.UnpublishedCounter",
                $"another Database of this engine issued AutoNumber values of '{Plan.Sources[0].TableName}' that the file's counter does not hold yet"));
        }
        CallResult addResult = EditPublication.Of(frame.AddNew());
        if (addResult.Failure is null)
        {
            ReleaseExternalEditLock(transferToTransaction: false);
            _readsNullAfterAddNewRollback = false;
            _pendingEditSurvivedCommit = false;
            DiscardComplexChildStage();
            ClearChunkAppends();
        }
        return addResult;
    }

    internal bool HasChunkAppend(int ordinal) => _chunkAppendOrdinals is not null && _chunkAppendOrdinals.Contains(ordinal);

    internal void MarkChunkAppend(int ordinal) => (_chunkAppendOrdinals ??= []).Add(ordinal);

    private bool _explicitAutoNumberInAddNew;
    private bool _frameMayHaveDeferredCounts;

    internal void MarkExplicitAutoNumberInAddNew() => _explicitAutoNumberInAddNew = true;

    internal void ClearChunkAppends()
    {
        _chunkAppendOrdinals?.Clear();
        _explicitAutoNumberInAddNew = false;
    }

    private CallResult Delete()
    {
        if (EditPending("Delete") is { } pending)
        {
            return pending;
        }
        if (_distinctRowEditSource >= 0)
        {
            if (EditFrameForSource("Delete", _distinctRowEditSource, out CallResult drDelRefused) is not { } drDelFrame)
            {
                return drDelRefused;
            }
            if (RecordsetOptions.HasSeeChanges(_options))
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.QueryRecordsetJoinSeeChangesEdit",
                    "Delete on a joined SELECT dynaset with dbSeeChanges is not recorded"));
            }
            if (IsAtBof || IsAtEof || _deletedCurrent)
            {
                return Fail(3021, DaoErrors.NoCurrentRecord);
            }
            PositionJoinCursorSources();
            if ((((IExpressionRow)Cursor).Source(_distinctRowEditSource) as RowReader)?.Current is not { } drDelRow)
            {
                return Fail(3021, DaoErrors.NoCurrentRecord);
            }
            _joinReaders![_distinctRowEditSource]!.Position(drDelRow);
            UpdateOutcome drDelOutcome = Database.Workspace.Transactions.RetryUpdateWithAutoSeal(drDelFrame.Table.Writer?.File, drDelFrame.Delete(), drDelFrame.Delete);
            CallResult drDelRes = EditPublication.Of(drDelOutcome, Database);
            if (drDelRes.Failure is null)
            {
                if (drDelOutcome.Change is { } drChange && Database.Workspace.Transactions.Depth == 0)
                {
                    Database.Engine.Changes.MarkPublished([drChange]);
                }
                _keyset.CachedUnmovedJoinCount = null;
                _deletedAddedRowIndex = -1;
                _deletedJoinChildRows ??= [];
                _deletedJoinChildRows.Add(drDelRow);
                _deletedCurrent = true;
                _deletedCursorOrdinal = _selectOrdinal;
                _selectOrdinal = -1;
                DiscardJoinReaders();
                if (((IExpressionRow)Cursor).Source(_distinctRowEditSource) is RowReader drSrcReader)
                {
                    drSrcReader.Position(null);
                }
            }
            return drDelRes;
        }
        if (_isUpdatableJoin)
        {
            if (EditFrameForSource("Delete", 0, out CallResult parentRefused) is not { } parentFrame)
            {
                return parentRefused;
            }
            if (EditFrameForSource("Delete", _joinChildSource, out CallResult joinRefused) is not { } childFrame)
            {
                return joinRefused;
            }
            if (IsAtBof || IsAtEof || _deletedCurrent)
            {
                return Fail(3021, DaoErrors.NoCurrentRecord);
            }
            RowId? parentRow;
            RowId? childRow;
            bool deletingAddedJoin = IsOnAddedRow;
            if (deletingAddedJoin && _keyset.SlotAt(_addedRowIndex) is { } addedJoinEntry)
            {
                parentRow = addedJoinEntry.Primary;
                childRow = addedJoinEntry.Secondary;
            }
            else
            {
                PositionJoinCursorSources();
                parentRow = (((IExpressionRow)Cursor).Source(0) as RowReader)?.Current;
                childRow = (((IExpressionRow)Cursor).Source(_joinChildSource) as RowReader)?.Current;
            }
            if (childRow is not { } childRid)
            {
                // evidence/r-q54-excl-ddl-ix-cmd/join-dynaset-edit-accdb, -mdb (call 224):
                // Delete on an unmatched LEFT JOIN row is a no-op (parent row is preserved).
                if (_joinKeys is { Kind: JoinKind.Left })
                {
                    return CallResult.Nothing;
                }
                return Fail(3021, DaoErrors.NoCurrentRecord);
            }
            CallResult joinDelRes;
            if ((_options & 16) != 0 && parentRow is { } parentRid)
            {
                // r-fix-cursor-dao/option-join-addnew-delete-inconsistent (#66), r-cursor-1b/option-join-addnew-delete:
                // dbInconsistent (16) Delete removes child and parent atomically (statement rollback on FK 3200).
                using StatementScope stmt = Database.Workspace.Transactions.BeginStatement();
                _joinReaders![_joinChildSource]!.Position(childRid);
                UpdateOutcome childDel = Database.Workspace.Transactions.RetryUpdateWithAutoSeal(childFrame.Table.Writer?.File, childFrame.Delete(), childFrame.Delete);
                joinDelRes = EditPublication.Of(childDel, Database);
                if (joinDelRes.Failure is not null)
                {
                    stmt.Abort();
                    return joinDelRes;
                }
                _joinReaders[0]!.Position(parentRid);
                UpdateOutcome parentDel = Database.Workspace.Transactions.RetryUpdateWithAutoSeal(parentFrame.Table.Writer?.File, parentFrame.Delete(), parentFrame.Delete);
                joinDelRes = EditPublication.Of(parentDel, Database);
                if (joinDelRes.Failure is not null)
                {
                    stmt.Abort();
                    return joinDelRes;
                }
                ResolutionOutcome resolved = stmt.Complete();
                joinDelRes = EditPublication.Of(resolved);
                if (joinDelRes.Failure is null && Database.Workspace.Transactions.Depth == 0)
                {
                    if (childDel.Change is { } childChange)
                    {
                        Database.Engine.Changes.MarkPublished([childChange]);
                    }
                    if (parentDel.Change is { } parentChange)
                    {
                        Database.Engine.Changes.MarkPublished([parentChange]);
                    }
                }
            }
            else
            {
                _joinReaders![_joinChildSource]!.Position(childRid);
                UpdateOutcome joinDel = Database.Workspace.Transactions.RetryUpdateWithAutoSeal(childFrame.Table.Writer?.File, childFrame.Delete(), childFrame.Delete);
                joinDelRes = EditPublication.Of(joinDel, Database);
                if (joinDelRes.Failure is null && joinDel.Change is { } change && Database.Workspace.Transactions.Depth == 0)
                {
                    Database.Engine.Changes.MarkPublished([change]);
                }
            }
            if (joinDelRes.Failure is null)
            {
                _keyset.CachedUnmovedJoinCount = null;
                if (deletingAddedJoin)
                {
                    _deletedAddedRowIndex = _addedRowIndex;
                    _keyset.MarkDeletedSlot(_addedRowIndex, out _);
                    _addedRowIndex = -1;
                }
                else
                {
                    _deletedAddedRowIndex = -1;
                    _deletedJoinChildRows ??= [];
                    bool addedChild = _deletedJoinChildRows.Add(childRid);
                    if (_selectOrdinal >= 0)
                    {
                        _deletedOrdinals ??= [];
                        if (_deletedOrdinals.Add(_selectOrdinal))
                        {
                            _deletedBaseCount++;
                        }
                    }
                    else if (addedChild)
                    {
                        _deletedBaseCount++;
                    }
                }
                _deletedCurrent = true;
                _deletedCursorOrdinal = deletingAddedJoin ? -1 : _selectOrdinal;
                _selectOrdinal = -1;
                DiscardJoinReaders();
                for (int s = 0; s < 2; s++)
                {
                    if (((IExpressionRow)Cursor).Source(s) is RowReader srcReader)
                    {
                        srcReader.Position(null);
                    }
                }
            }
            return joinDelRes;
        }
        if (EditFrameForSource("Delete", 0, out CallResult refused) is not { } frame)
        {
            return refused;
        }
        if (IsAtBof || IsAtEof || _deletedCurrent)
        {
            return Fail(3021, DaoErrors.NoCurrentRecord);
        }
        if (!TryGetCurrentSingleTableRowId(out RowId? currentRow, out SqlFailure? delReadFailure) || currentRow is not { } rowId)
        {
            if (delReadFailure is { IsNotModelled: false, Number: 3167 }
                && RecordsetType == 2
                && !frame.Table.Semantics.Table.Columns.Any(static c => c.TypeCode == NativeTypes.Complex))
            {
                // evidence/r-q106-ready-gate/action-deleted-record-and-multiuser-lock-edges-accdb-mdb
                // (c25c5afc7d.a1 calls a:47 ACCDB, a:242 MDB):
                // Delete() on a materialized single-table non-complex SELECT dynaset positioned on a peer-deleted row
                // succeeds silently (hr=0) without failing 3021 or 3167.
                _readsNullAfterAddNewRollback = false;
                _pendingEditSurvivedCommit = false;
                _deletedCurrent = true;
                _deletedCursorOrdinal = _selectOrdinal;
                _selectOrdinal = -1;
                if (((IExpressionRow)Cursor).Source(0) is RowReader deletedSourceReader)
                {
                    deletedSourceReader.Position(null);
                }
                return CallResult.Nothing;
            }
            return Fail(3021, DaoErrors.NoCurrentRecord);
        }
        UpdateOutcome outcome;
        if (frame.Table.Semantics.Table.Columns.Any(static c => c.TypeCode == NativeTypes.Complex))
        {
            // R-COMPLEX-1 (evidence/r-q101-ready-gate/edit-complex-row-delete-accdb c0d0f99ec8.a1 steps 339-366):
            // EditFrame.Delete admits PopulationCursor (not raw RowReader) for single-table SELECT dynaset complex row
            // deletion (both depth-0 autocommit and depth-1 BeginTrans Rollback/CommitTrans over the Wave 188 complex
            // backing delete path). Verify the row is not already deleted, then position a PopulationCursor on rowId.
            _editReader!.Position(rowId);
            if (frame.Table.Semantics.Table.Columns.Count > 0
                && _editReader.Read(frame.Table.Semantics.Table.Columns[0]).Failure == CursorFailure.DeletedRecord)
            {
                return Fail(MutationError.RecordDeleted, DaoErrors.RecordDeleted);
            }
            if (Database.Sql.IsLinkedTargetTable(frame.Table.Semantics.Table))
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.Edit.ComplexRowDelete",
                    $"Delete on linked complex table '{frame.Table.Semantics.TableName}' is not recorded"));
            }
            ComDatabaseSession targetSession = SessionOfSource(0, out _);
            ulong deleteExtent = PageAllocator.ExtentOf(
                targetSession.Cache,
                targetSession.PageCount,
                Database.Workspace.Transactions.OverlayOf(targetSession.Cache));
            var pageSource = new PageSource(targetSession.Cache, Database.Workspace.Transactions);
            using PopulationCursor? popCursor = PopulationCursor.Open(
                pageSource,
                targetSession.Format,
                frame.Table.Semantics.Table,
                deleteExtent,
                forwardOnly: false,
                out TraversalFailure? popFail,
                bookmarkBase: null);
            if (popCursor is null)
            {
                return CallResult.Fail(Failure.NotImplemented($"Delete when complex table '{frame.Table.Semantics.TableName}' cursor cannot be opened: {popFail?.Predicate}"));
            }
            bool positioned = false;
            for (MoveOutcome move = popCursor.MoveFirst(); move == MoveOutcome.Moved; move = popCursor.MoveNext())
            {
                if (popCursor.CurrentRow == rowId)
                {
                    positioned = true;
                    break;
                }
            }
            if (!positioned)
            {
                return Fail(MutationError.RecordDeleted, DaoErrors.RecordDeleted);
            }
            using var popFrame = new EditFrame(frame.Table, popCursor, Database.Workspace.Transactions, updatable: true)
            {
                LockEdits = _pessimistic,
                AllowExplicitTxnReedit = true,
            };
            outcome = Database.Workspace.Transactions.RetryUpdateWithAutoSeal(popFrame.Table.Writer?.File, popFrame.Delete(), popFrame.Delete);
        }
        else
        {
            _editReader!.Position(rowId);
            outcome = Database.Workspace.Transactions.RetryUpdateWithAutoSeal(frame.Table.Writer?.File, frame.Delete(), frame.Delete);
        }
        CallResult result = EditPublication.Of(outcome, Database);
        if (result.Failure is null)
        {
            if (ReferenceEquals(frame, _frame))
            {
                _frameMayHaveDeferredCounts = true;
            }
            DiscardComplexChildStage();
            if (Database.Workspace.Transactions.Depth > 0
                && Plan.Sources.Count > 0
                && Plan.Sources[0].Table is { FirstPage: > 0 } delTable
                && !Database.Sql.IsLinkedTargetTable(delTable))
            {
                Database.Workspace.TrackTxnDmlTableHold(Database.Session, delTable.FirstPage);
            }
            if (outcome.Change is { } change && Database.Workspace.Transactions.Depth == 0)
            {
                Database.Engine.Changes.MarkPublished([change]);
            }
            if (IsOnAddedRow)
            {
                _deletedAddedRowIndex = _addedRowIndex;
                _deletedCursorOrdinal = -1;
                _keyset.MarkDeletedSlot(_addedRowIndex, out _);
                _addedRowIndex = -1;
            }
            else
            {
                _deletedAddedRowIndex = -1;
                _deletedCursorOrdinal = _selectOrdinal;
                _deletedRows ??= [];
                if (_deletedRows.Add(rowId))
                {
                    _deletedBaseCount++;
                }
                if (_deletedCursorOrdinal >= 0)
                {
                    _deletedOrdinals ??= [];
                    _deletedOrdinals.Add(_deletedCursorOrdinal);
                }
                if (_selectFamily is { } family)
                {
                    // r-def-cursor-dao/delete-by-other-cursor-current-row (#134-#144): sibling clones share
                    // deleted-row tracking for RecordCount and MovePrevious/MoveNext without losing their own
                    // current ordinal until moved.
                    foreach (SelectRecordsetObject sibling in family.Live)
                    {
                        if (!ReferenceEquals(sibling, this) && !sibling.Closed)
                        {
                            sibling._deletedRows ??= [];
                            if (sibling._deletedRows.Add(rowId))
                            {
                                sibling._deletedBaseCount++;
                            }
                            if (_deletedCursorOrdinal >= 0)
                            {
                                sibling._deletedOrdinals ??= [];
                                sibling._deletedOrdinals.Add(_deletedCursorOrdinal);
                            }
                        }
                    }
                }
            }
            _readsNullAfterAddNewRollback = false;
            _pendingEditSurvivedCommit = false;
            _deletedCurrent = true;
            _selectOrdinal = -1;
            _editReader.Position(null);
            if (((IExpressionRow)Cursor).Source(0) is RowReader sourceReader)
            {
                sourceReader.Position(null);
            }
        }
        return result;
    }

    /// <summary>
    /// Update on a SELECT dynaset: commits pending edits or raises validation/FK/3020 errors
    /// (<c>r-q42-field-rule-and/rule-and2-ne-*</c>, <c>r-err-1b/asg-update-without-edit</c>,
    /// <c>r-q50/dao-edit-buf-*</c>, <c>r-q50/dao-opt-join-seechanges-*</c>,
    /// <c>r-q54-excl-ddl-ix-cmd/select-dynaset-edit-*</c>, <c>join-dynaset-edit-*</c>). Non-default <c>Type</c>/<c>Force</c>
    /// arguments stay refused by name.
    /// </summary>
    private CallResult JoinMissingParentError()
    {
        JoinKeys jk = _joinKeys!.Value;
        string parentTable = Plan.Sources[0].TableName;
        string childKeyName = Plan.Sources[_joinChildSource].Table?.Columns
            .FirstOrDefault(c => string.Equals(c.Name, jk.RightColumn, StringComparison.OrdinalIgnoreCase))?.Name
            ?? jk.RightColumn;
        return Fail(3101, $"The Microsoft Access database engine cannot find a record in the table '{parentTable}' with key matching field(s) '{childKeyName}'.");
    }

    private bool HasMatchingJoinParentRow(EditFrame childFrame)
    {
        if (_joinMetadata is not { } meta || Plan.Sources.Count < 2 || Plan.Sources[0].Table is not { } parentTable)
        {
            return true;
        }
        FieldResult keyRead = childFrame.Read(meta.ChildKey);
        if (!keyRead.Succeeded || keyRead.Value.Kind == NativeKind.Null)
        {
            return false;
        }
        if (EntryKeys.ValueOf(keyRead.Value) is not { } keyVal)
        {
            return true;
        }
        ComDatabaseSession parentSession = SessionOfSource(0, out _);
        PrivateOverlay? overlay = Database.Workspace.Transactions.OverlayOf(parentSession.Cache);
        var source = new PageSource(parentSession.Cache, overlay);
        ulong extent = PageAllocator.ExtentOf(parentSession.Cache, parentSession.PageCount, overlay);
        using TableCursor? cursor = TableCursor.Open(source, parentSession.Format, parentTable, extent, 0, out TraversalFailure? _);
        if (cursor is null || cursor.SetIndex(meta.ParentIndexName) != IndexRefusal.None)
        {
            return true;
        }
        return cursor.Seek(SeekOperator.Equal, [new SeekKey(keyVal)], out bool found) != IndexRefusal.None || found;
    }

    private RowId? FindMatchingJoinParentRowId(RowId childRow)
    {
        if (_joinMetadata is not { } meta
            || Plan.Sources.Count < 2
            || Plan.Sources[0].Table is not { } parentTable
            || Plan.Sources[_joinChildSource].Table is not { } childTable)
        {
            return null;
        }
        ComDatabaseSession childSession = SessionOfSource(_joinChildSource, out _);
        PrivateOverlay? childOverlay = Database.Workspace.Transactions.OverlayOf(childSession.Cache);
        ulong childExtent = PageAllocator.ExtentOf(childSession.Cache, childSession.PageCount, childOverlay);
        using RowReader? childReader = RowReader.Open(new PageSource(childSession.Cache, childOverlay), childSession.Format, childTable, childExtent, out _);
        if (childReader is null)
        {
            return null;
        }
        childReader.Position(childRow);
        FieldResult keyRead = childReader.Read(meta.ChildKey);
        if (!keyRead.Succeeded || keyRead.Value.Kind == NativeKind.Null || EntryKeys.ValueOf(keyRead.Value) is not { } keyVal)
        {
            return null;
        }
        ComDatabaseSession parentSession = SessionOfSource(0, out _);
        PrivateOverlay? parentOverlay = Database.Workspace.Transactions.OverlayOf(parentSession.Cache);
        ulong parentExtent = PageAllocator.ExtentOf(parentSession.Cache, parentSession.PageCount, parentOverlay);
        using TableCursor? cursor = TableCursor.Open(new PageSource(parentSession.Cache, parentOverlay), parentSession.Format, parentTable, parentExtent, 0, out _);
        if (cursor is null || cursor.SetIndex(meta.ParentIndexName) != IndexRefusal.None)
        {
            return null;
        }
        return cursor.Seek(SeekOperator.Equal, [new SeekKey(keyVal)], out bool found) == IndexRefusal.None && found
            ? cursor.Current?.Root
            : null;
    }

    private CallResult Update(nint typeArg, nint forceArg)
    {
        if (Args.Int32(typeArg, omitted: 1) is not 1 || Args.Bool(forceArg, omitted: false) is not false)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetUpdateArgs",
                "Update with non-default UpdateType or Force arguments on a SELECT dynaset (not recorded)"));
        }
        if (_distinctRowEditSource >= 0)
        {
            if (EditFrameForSource("Update", _distinctRowEditSource, out CallResult drUpdRefused) is not { } drUpdFrame)
            {
                return drUpdRefused;
            }
            UpdateOutcome drUpdOutcome = Database.Workspace.Transactions.RetryUpdateWithAutoSeal(drUpdFrame.Table.Writer?.File, drUpdFrame.Update(type: 1, force: false), () => drUpdFrame.Update(type: 1, force: false));
            CallResult drUpdRes = EditPublication.Of(drUpdOutcome, Database);
            if (drUpdRes.Failure is null && drUpdFrame.Mode == EditMode.None)
            {
                if (drUpdOutcome.Change is { } drChange && Database.Workspace.Transactions.Depth == 0)
                {
                    Database.Engine.Changes.MarkPublished([drChange]);
                }
                _dirtyJoinSource = -1;
                DiscardJoinReaders();
                if (((IExpressionRow)Cursor).Source(_distinctRowEditSource) is RowReader drSrcReader)
                {
                    drSrcReader.Position(null);
                }
            }
            return drUpdRes;
        }
        if (_isUpdatableJoin)
        {
            if (EditFrameForSource("Update", 0, out CallResult joinRefused) is not { } jf0)
            {
                return joinRefused;
            }
            if (_joinAddNew && _joinKeys is { Kind: JoinKind.Left } leftJoin)
            {
                // r-fix-cursor-dao/prov-outer-join-cancel-after-failed-update calls 48-59:
                // AddNew on a LEFT JOIN dynaset with Null child join key fails 3101 before PK checks and keeps EditMode = 2 (AddNew);
                // non-Null child join key falls through to the unified join AddNew path (r-q75 f3a72f48de.a1 calls 81-90).
                EditFrame leftChildFrame = _joinFrames?[_joinChildSource] ?? jf0;
                ColumnDescriptor? childKeyCol = Plan.Sources[_joinChildSource].Table!.Columns
                    .FirstOrDefault(c => string.Equals(c.Name, leftJoin.RightColumn, StringComparison.OrdinalIgnoreCase));
                if (childKeyCol is null)
                {
                    return CallResult.Fail(Failure.NotModelled("NotModelled.QueryRecordsetLeftJoinAddNew", "LEFT JOIN AddNew Update without resolved child join key (not recorded)"));
                }
                FieldResult keyRead = leftChildFrame.Read(childKeyCol);
                if (!keyRead.Succeeded || keyRead.Value.Kind == NativeKind.Null)
                {
                    return JoinMissingParentError();
                }
            }
            if (_joinAddNew)
            {
                EditFrame jf1 = _joinFrames?[_joinChildSource] ?? jf0;
                CallResult addUpdateRes;
                RowId? insertedJoinParent = null;
                RowId? insertedJoinChild = null;
                if (!_joinAddParentDirty && !_joinAddChildDirty)
                {
                    jf0.Discard();
                    jf1.Discard();
                    addUpdateRes = CallResult.Nothing;
                }
                else if (_joinAddParentDirty && _joinAddChildDirty && !ReferenceEquals(jf0, jf1))
                {
                    using StatementScope stmt = Database.Workspace.Transactions.BeginStatement();
                    UpdateOutcome parentOutcome = jf0.Update(type: 1, force: false);
                    addUpdateRes = EditPublication.Of(parentOutcome, Database);
                    if (addUpdateRes.Failure is not null || jf0.Mode != EditMode.None)
                    {
                        stmt.Abort();
                        return addUpdateRes;
                    }
                    UpdateOutcome childOutcome = jf1.Update(type: 1, force: false);
                    addUpdateRes = EditPublication.Of(childOutcome, Database);
                    if (addUpdateRes.Failure is not null || jf1.Mode != EditMode.None)
                    {
                        stmt.Abort();
                        RestoreJoinAddParentFrame(jf0);
                        if ((_options & 16) == 0
                            && (childOutcome.Error is { Number: MutationError.RelatedRecordRequired }
                                || (childOutcome.Error is { Number: MutationError.NullInIndex } && !HasMatchingJoinParentRow(jf1))))
                        {
                            return JoinMissingParentError();
                        }
                        return addUpdateRes;
                    }
                    ResolutionOutcome resolved = stmt.Complete();
                    addUpdateRes = EditPublication.Of(resolved);
                    if (addUpdateRes.Failure is not null)
                    {
                        RestoreJoinAddParentFrame(jf0);
                    }
                    if (addUpdateRes.Failure is null && Database.Workspace.Transactions.Depth == 0)
                    {
                        if (parentOutcome.Change is { } pc)
                        {
                            Database.Engine.Changes.MarkPublished([pc]);
                        }
                        if (childOutcome.Change is { } cc)
                        {
                            Database.Engine.Changes.MarkPublished([cc]);
                        }
                    }
                    if (addUpdateRes.Failure is null)
                    {
                        insertedJoinParent = parentOutcome.Change?.Inserted;
                        insertedJoinChild = childOutcome.Change?.Inserted;
                        Database.RecordInsertedIdentity(jf0, parentOutcome, _explicitAutoNumberInAddNew);
                        Database.RecordInsertedIdentity(jf1, childOutcome, _explicitAutoNumberInAddNew);
                    }
                }
                else
                {
                    EditFrame activeAdd = _joinAddParentDirty ? jf0 : jf1;
                    EditFrame idleAdd = _joinAddParentDirty ? jf1 : jf0;
                    UpdateOutcome singleOutcome = activeAdd.Update(type: 1, force: false);
                    addUpdateRes = EditPublication.Of(singleOutcome, Database);
                    if (addUpdateRes.Failure is null && activeAdd.Mode == EditMode.None)
                    {
                        if (singleOutcome.Change is { } sc && Database.Workspace.Transactions.Depth == 0)
                        {
                            Database.Engine.Changes.MarkPublished([sc]);
                        }
                        if (!ReferenceEquals(idleAdd, activeAdd))
                        {
                            idleAdd.Discard();
                        }
                        Database.RecordInsertedIdentity(activeAdd, singleOutcome, _explicitAutoNumberInAddNew);
                        if (_joinAddParentDirty)
                        {
                            insertedJoinParent = singleOutcome.Change?.Inserted;
                        }
                        else if (singleOutcome.Change?.Inserted is { } childRow)
                        {
                            insertedJoinChild = childRow;
                            insertedJoinParent = FindMatchingJoinParentRowId(childRow);
                        }
                    }
                    else
                    {
                        if ((_options & 16) == 0
                            && (singleOutcome.Error is { Number: MutationError.RelatedRecordRequired }
                                || (singleOutcome.Error is { Number: MutationError.NullInIndex } && !_joinAddParentDirty && _joinAddChildDirty && !HasMatchingJoinParentRow(activeAdd))))
                        {
                            return JoinMissingParentError();
                        }
                        return addUpdateRes;
                    }
                }
                if (addUpdateRes.Failure is null)
                {
                    _keyset.CachedUnmovedJoinCount = null;
                    if (insertedJoinParent is not null || insertedJoinChild is not null)
                    {
                        if (PopulateCursorCountPreservingPosition() is { } popFail)
                        {
                            return popFail;
                        }
                        ExplicitFrame? joinAddedFrame = Database.Workspace.Transactions.Depth > 0 ? Database.Workspace.Transactions.Frames[^1] : null;
                        int slotIndex = _keyset.AppendInserted(insertedJoinParent, insertedJoinChild, joinAddedFrame);
                        _emptyAllDeleted = false;
                        _selectBeforeAndAfter = false;
                        int appendedOrdinal = (int)Cursor.RecordCount + slotIndex;
                        _lastModifiedRow = KeysetBookmark.Encode(KeysetBookmark.FirstBase, appendedOrdinal);
                    }
                    _dirtyJoinSource = -1;
                    _joinAddNew = false;
                    _joinAddParentDirty = false;
                    _joinAddChildDirty = false;
                    _joinCurrentChildAbsent = false;
                    ClearJoinAddParentValues();
                    DiscardJoinReaders();
                    for (int s = 0; s < 2; s++)
                    {
                        if (((IExpressionRow)Cursor).Source(s) is RowReader srcReader)
                        {
                            srcReader.Position(null);
                        }
                    }
                    _explicitAutoNumberInAddNew = false;
                }
                return addUpdateRes;
            }
            int active = _dirtyJoinSource >= 0 ? _dirtyJoinSource : 0;
            EditFrame targetFrame = _joinFrames?[active] ?? jf0;
            UpdateOutcome joinOutcome = Database.Workspace.Transactions.RetryUpdateWithAutoSeal(targetFrame.Table.Writer?.File, targetFrame.Update(type: 1, force: false), () => targetFrame.Update(type: 1, force: false));
            if ((_options & 16) == 0 && joinOutcome.Error is { Number: MutationError.RelatedRecordRequired })
            {
                // r-def-cursor-dao/prov-join-field-change #24, prov-inconsistent-referential-integrity #57:
                // consistent join Update with an unmatched child FK fails 3101 (whereas dbInconsistent 16 keeps 3201).
                return JoinMissingParentError();
            }
            CallResult joinResult = EditPublication.Of(joinOutcome, Database);
            if (joinResult.Failure is null && targetFrame.Mode == EditMode.None)
            {
                _keyset.CachedUnmovedJoinCount = null;
                CallResult joinChildFlush = CommitComplexChildStageOnParentUpdate(out bool joinAbortedTransactions);
                if (!joinAbortedTransactions)
                {
                    if (IsOnAddedRow)
                    {
                        int lmOrdinal = (int)Math.Max(0, Cursor.RecordCount) + _addedRowIndex;
                        _lastModifiedRow = KeysetBookmark.Encode(KeysetBookmark.FirstBase, lmOrdinal);
                    }
                    else if (_selectOrdinal >= 0)
                    {
                        _lastModifiedRow = KeysetBookmark.Encode(KeysetBookmark.FirstBase, _selectOrdinal);
                    }
                    if (joinOutcome.Change is { } jChange && Database.Workspace.Transactions.Depth == 0)
                    {
                        Database.Engine.Changes.MarkPublished([jChange]);
                    }
                }
                _joinFrames?[1 - active]?.Discard();
                _dirtyJoinSource = -1;
                _joinAddNew = false;
                _joinAddParentDirty = false;
                _joinAddChildDirty = false;
                _joinCurrentChildAbsent = false;
                DiscardJoinReaders();
                for (int s = 0; s < 2; s++)
                {
                    if (((IExpressionRow)Cursor).Source(s) is RowReader srcReader)
                    {
                        srcReader.Position(null);
                    }
                }
                _childRowToken++;
                if (joinChildFlush.Failure is not null)
                {
                    return joinChildFlush;
                }
            }
            return joinResult;
        }
        if (EditFrameForSource("Update", 0, out CallResult refused) is not { } frame)
        {
            return refused;
        }
        EditMode mode = frame.Mode;
        if (mode == EditMode.Edit && _lockEditsChangedDuringEdit)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.Edit.UpdateAfterLockEditsChange",
                "Update after changing LockEdits during a pending Edit on a SELECT dynaset (not recorded; r-q114-engine-edges/dao-getrows-unshrunk-and-lockedits-accdb ends Edit with CancelUpdate)"));
        }
        if (_appendOnly && mode == EditMode.AddNew && Database.Workspace.Transactions.Depth > 0)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetAppendOnlyTransaction",
                "Update of AddNew on a dbAppendOnly SELECT dynaset inside an active transaction (not recorded)"));
        }
        TableDefinition? singleTargetTable = Plan.Sources.Count > 0 ? Plan.Sources[0].Table : null;
        string? singleTargetName = Plan.Sources.Count > 0 ? Plan.Sources[0].TableName : null;
        bool singleTargetIsLinked = singleTargetTable is not null && Database.Sql.IsLinkedTargetTable(singleTargetTable);
        ulong? acquiredOptimisticExternalPage = null;
        ulong? acquiredAddNewExternalPage = null;
        int acquiredOptimisticExternalRowSlot = -1;
        bool acquiredOptimisticExternalIsRowLevel = false;
        if (frame.Updatable && mode != EditMode.None)
        {
            if (mode == EditMode.Edit && _editReader?.Current is { } optRow)
            {
                if (!frame.LockEdits
                    && !singleTargetIsLinked
                    && Database.Session.HasExternalLockFile
                    && !Database.Session.IsExternalPageLockHeldInProcessByOther(optRow.Page, EngineKind.Ado))
                {
                    // evidence/r-q103-ready-gate/lock-xproc-3proc-slots-and-ado-dao-interop-accdb-mdb (312b016bb8.a1
                    // calls b:67..75, b:240..248): when row-level locking is active on the database, DAO dbOptimistic
                    // Update participates in row-level locking (failing 3218 on the locked row and succeeding on
                    // sibling rows of the same 4 KB page).
                    bool useRowLevel = Database.Session.IsDatabaseRowLockModeActive();
                    bool optLockGranted = useRowLevel
                        ? Database.Session.TryAcquireExternalRowLock(optRow.Page, optRow.Row, Database.Engine.LockWait, out string holderUser, out string holderMachine, out ExternalPageLockConflict optLockConflict)
                        : Database.Session.TryAcquireExternalPageLock(optRow.Page, Database.Engine.LockWait, out holderUser, out holderMachine, out optLockConflict);
                    if (!optLockGranted && !useRowLevel && optLockConflict == ExternalPageLockConflict.RowLocked)
                    {
                        useRowLevel = true;
                        optLockGranted = Database.Session.TryAcquireExternalRowLock(
                            optRow.Page,
                            optRow.Row,
                            Database.Engine.LockWait with { Retries = 0 },
                            out holderUser,
                            out holderMachine,
                            out optLockConflict);
                    }
                    if (!optLockGranted)
                    {
                        if (!Database.Session.IsExternalPageLockHeldInProcessByOther(optRow.Page, EngineKind.Ado))
                        {
                            return optLockConflict == ExternalPageLockConflict.RowLocked
                                ? Fail(3218, DaoErrors.RecordLocked)
                                : Fail(3260, DaoErrors.RecordLockedByUser(holderUser, holderMachine));
                        }
                    }
                    else
                    {
                        acquiredOptimisticExternalPage = optRow.Page;
                        acquiredOptimisticExternalRowSlot = useRowLevel ? optRow.Row : -1;
                        acquiredOptimisticExternalIsRowLevel = useRowLevel;
                    }
                }
                try
                {
                    Database.RefreshTablePagesBeforeWrite(singleTargetName, targetDataPages: [optRow.Page], refreshExternalDataPages: false, retireEditContext: false);
                }
                catch
                {
                    if (acquiredOptimisticExternalPage is ulong failedOptPage)
                    {
                        if (acquiredOptimisticExternalIsRowLevel)
                        {
                            Database.Session.ReleaseExternalRowLock(failedOptPage, acquiredOptimisticExternalRowSlot);
                        }
                        else
                        {
                            Database.Session.ReleaseExternalPageLock(failedOptPage);
                        }
                    }
                    throw;
                }
            }
            else if (mode == EditMode.AddNew && !string.IsNullOrWhiteSpace(singleTargetName))
            {
                // R-LOCK-4 WRITE-ALLOC (evidence/r-lock-3-4-txn/write-alloc-counter-rollback e2ab27fc67.a1 calls a:15, b:13,
                // a:23, b:28, a:36, a:42-43): refresh the target table's data, index, LVAL, and usage-map pages before inserting
                // a new row (without retiring the active EditFrame's TableEditContext), and acquire an external page lock on
                // the candidate FreeMap append page so concurrent AddNew+Update collides with DAO 3260 while a peer holds
                // an uncommitted BeginTrans insert on the same page.
                Database.RefreshTablePagesBeforeWrite(singleTargetName, targetDataPages: null, refreshExternalDataPages: true, retireEditContext: false);
                if (!singleTargetIsLinked
                    && singleTargetTable is not null
                    && Database.Session.HasExternalLockFile
                    && !Database.Session.IsDatabaseRowLockModeActive()
                    && Database.Session.TryFindFirstFreeDataPage(singleTargetTable, Database.Workspace.Transactions.OverlayOf(Database.Cache), out ulong appendPage)
                    && !Database.Session.IsExternalPageLockHeldInProcessByOther(appendPage, EngineKind.Ado))
                {
                    if (!Database.Session.TryAcquireExternalPageLock(appendPage, Database.Engine.LockWait, out string holderUser, out string holderMachine, out ExternalPageLockConflict addLockConflict))
                    {
                        if (addLockConflict == ExternalPageLockConflict.PageLocked
                            && !Database.Session.IsExternalPageLockHeldInProcessByOther(appendPage, EngineKind.Ado))
                        {
                            return Fail(3260, DaoErrors.RecordLockedByUser(holderUser, holderMachine));
                        }
                    }
                    else
                    {
                        acquiredAddNewExternalPage = appendPage;
                        try
                        {
                            Database.RefreshTablePagesBeforeWrite(singleTargetName, targetDataPages: null, refreshExternalDataPages: true, retireEditContext: false);
                        }
                        catch
                        {
                            Database.Session.ReleaseExternalPageLock(appendPage);
                            throw;
                        }
                    }
                }
            }
            else
            {
                Database.RefreshBeforeWrite(allPages: false);
            }
        }
        UpdateOutcome outcome = default;
        CallResult result;
        bool updateSucceeded = false;
        try
        {
            outcome = Database.Workspace.Transactions.RetryUpdateWithAutoSeal(frame.Table.Writer?.File, frame.Update(type: 1, force: false), () => frame.Update(type: 1, force: false));
            result = EditPublication.Of(outcome, Database);
            updateSucceeded = result.Failure is null && frame.Mode == EditMode.None;
            if (updateSucceeded && mode == EditMode.AddNew && frame.DeferInsertTableDefCounts && ReferenceEquals(frame, _frame))
            {
                _frameMayHaveDeferredCounts = true;
            }
        }
        finally
        {
            if (acquiredOptimisticExternalPage is ulong optLockedPage)
            {
                if (updateSucceeded && Database.Workspace.Transactions.Depth > 0)
                {
                    if (acquiredOptimisticExternalIsRowLevel)
                    {
                        Database.Workspace.TrackTxnExternalRowLock(Database.Session, optLockedPage, acquiredOptimisticExternalRowSlot);
                    }
                    else
                    {
                        Database.Workspace.TrackTxnExternalPageLock(Database.Session, optLockedPage);
                    }
                }
                else if (acquiredOptimisticExternalIsRowLevel)
                {
                    Database.Session.ReleaseExternalRowLock(optLockedPage, acquiredOptimisticExternalRowSlot);
                }
                else
                {
                    Database.Session.ReleaseExternalPageLock(optLockedPage);
                }
            }
            if (acquiredAddNewExternalPage is ulong addLockedPage)
            {
                if (updateSucceeded && Database.Workspace.Transactions.Depth > 0)
                {
                    if (outcome.Change?.Inserted is { Page: > 0 } insRow && insRow.Page != addLockedPage)
                    {
                        Database.Session.ReleaseExternalPageLock(addLockedPage);
                        if (Database.Session.TryAcquireExternalPageLock(insRow.Page, new LockWaitPolicy(0, TimeSpan.Zero), out _, out _, out _))
                        {
                            Database.Workspace.TrackTxnExternalPageLock(Database.Session, insRow.Page);
                        }
                    }
                    else
                    {
                        Database.Workspace.TrackTxnExternalPageLock(Database.Session, addLockedPage);
                    }
                }
                else
                {
                    Database.Session.ReleaseExternalPageLock(addLockedPage);
                }
            }
            else if (updateSucceeded
                && mode == EditMode.AddNew
                && Database.Workspace.Transactions.Depth > 0
                && !singleTargetIsLinked
                && Database.Session.HasExternalLockFile
                && !Database.Session.IsDatabaseRowLockModeActive()
                && outcome.Change?.Inserted is { Page: > 0 } allocatedRow
                && !Database.Session.IsExternalPageLockHeldInProcessByOther(allocatedRow.Page, EngineKind.Ado))
            {
                if (Database.Session.TryAcquireExternalPageLock(allocatedRow.Page, new LockWaitPolicy(0, TimeSpan.Zero), out _, out _, out _))
                {
                    Database.Workspace.TrackTxnExternalPageLock(Database.Session, allocatedRow.Page);
                }
            }
        }
        if (updateSucceeded)
        {
            ReleaseExternalEditLock(transferToTransaction: Database.Workspace.Transactions.Depth > 0);
            if (Database.Workspace.Transactions.Depth > 0
                && !singleTargetIsLinked
                && singleTargetTable is { FirstPage: > 0 })
            {
                Database.Workspace.TrackTxnDmlTableHold(Database.Session, singleTargetTable.FirstPage);
            }
            CallResult childFlush = CommitComplexChildStageOnParentUpdate(out bool abortedTransactions);
            if (!abortedTransactions)
            {
                if (mode == EditMode.AddNew && _appendOnly)
                {
                    if (outcome.Change?.Inserted is { } insertedRow)
                    {
                        _appendOnlyRows!.Add(insertedRow);
                    }
                    if (_appendOnlyIndex < 0)
                    {
                        _appendOnlyBof = false;
                        _appendOnlyEof = true;
                    }
                }
                else if (mode == EditMode.AddNew && _isSingleTableRowSelect && outcome.Change?.Inserted is { } addedRow)
                {
                    // Populate full cursor count so LastModified bookmark matches ACE's appended keyset ordinal
                    // (select-dynaset-edit-accdb, -mdb call 96: 03020000), while keeping the current position unchanged.
                    if (PopulateCursorCountPreservingPosition() is { } popFail)
                    {
                        return childFlush.Failure is not null ? childFlush : popFail;
                    }
                    ExplicitFrame? addedFrame = Database.Workspace.Transactions.Depth > 0 ? Database.Workspace.Transactions.Frames[^1] : null;
                    int slotIndex = _keyset.AppendInserted(addedRow, addedInFrame: addedFrame);
                    _emptyAllDeleted = false;
                    _selectBeforeAndAfter = false;
                    int appendedOrdinal = (int)Cursor.RecordCount + slotIndex;
                    _lastModifiedRow = KeysetBookmark.Encode(KeysetBookmark.FirstBase, appendedOrdinal);
                }
                else if (mode == EditMode.Edit && _isSingleTableRowSelect && _selectOrdinal >= 0)
                {
                    _lastModifiedRow = KeysetBookmark.Encode(KeysetBookmark.FirstBase, _selectOrdinal);
                    if (Database.Workspace.Transactions.Depth == 1)
                    {
                        _editedInFrame = Database.Workspace.Transactions.Frames[0];
                    }
                    if (_pendingEditSurvivedCommit && Database.Workspace.Transactions.Depth == 0)
                    {
                        // r-txn-1b/rs-pending-edit-across-commit (#22, #30): Update after a pending Edit survived
                        // CommitTrans publishes at depth 0 and leaves the keyset fully populated (RecordCount = 8).
                        _pendingEditSurvivedCommit = false;
                        if (PopulateCursorCountPreservingPosition() is { } popFail)
                        {
                            return childFlush.Failure is not null ? childFlush : popFail;
                        }
                    }
                }
                if (outcome.Change is { } change && Database.Workspace.Transactions.Depth == 0)
                {
                    Database.Engine.Changes.MarkPublished([change]);
                }
                if (mode == EditMode.AddNew)
                {
                    Database.RecordInsertedIdentity(frame, outcome, _explicitAutoNumberInAddNew);
                }
            }
            _editReader?.Position(null);
            if (((IExpressionRow)Cursor).Source(0) is RowReader sourceReader)
            {
                sourceReader.Position(null);
            }
            CaptureSeeChangesRow(invalidateChild: true);
            ClearChunkAppends();
            if (childFlush.Failure is not null)
            {
                return childFlush;
            }
        }
        return result;
    }

    private CallResult? PopulateCursorCountPreservingPosition()
    {
        if (Cursor.Eof)
        {
            return null;
        }
        if (Cursor.IsEndObserved && Cursor.FetchFailure is null)
        {
            _familyPopulatedHere = true;
            if (_selectFamily is not null)
            {
                _selectFamily.FullyPopulated = true;
            }
            return null;
        }
        bool wasAtBof = Cursor.Bof;
        bool wasDeletedCurrent = _deletedCurrent;
        int savedOrdinal = _selectOrdinal;
        int deletedOrdinal = _deletedCursorOrdinal;
        bool hadCursorPos = !IsOnAddedRow && !wasAtBof && !wasDeletedCurrent && savedOrdinal >= 0;

        MoveOutcome last = Cursor.MoveLast();
        if (Cursor.FetchFailure is { } fetch)
        {
            return CallResult.Fail(fetch.IsNotModelled
                ? Failure.NotModelled(fetch.NotModelled!, fetch.Message)
                : Failure.Dao(fetch.Number, Source, fetch.Message));
        }
        _familyPopulatedHere = true;
        if (_selectFamily is not null)
        {
            _selectFamily.FullyPopulated = true;
        }
        if (wasAtBof)
        {
            if (last == MoveOutcome.Moved && Cursor.MoveFirst() == MoveOutcome.Moved)
            {
                _ = Cursor.MovePrevious();
            }
        }
        else if (wasDeletedCurrent)
        {
            if (deletedOrdinal >= 0)
            {
                _ = MoveCursorToOrdinal(deletedOrdinal);
            }
        }
        else if (hadCursorPos)
        {
            _ = MoveCursorToOrdinal(savedOrdinal);
        }
        return null;
    }

    /// <summary>
    /// CancelUpdate on a SELECT dynaset: discards a pending edit and returns <c>EditMode</c> to 0; without a pending Edit,
    /// join dynasets (<c>r-q50/dao-opt-join-seechanges-*</c>, <c>r-q54-excl-ddl-ix-cmd/join-dynaset-edit-*</c>) and
    /// depth-0 ACCDB single-table dynasets (<c>r-str-ado-act/str-edit-requery</c> call 32) fail 3020 without IErrorInfo,
    /// while MDB or depth &gt; 0 single-table dynasets keep <c>NotModelled.QueryRecordsetCancelUpdateNoEdit</c>.
    /// </summary>
    private CallResult CancelUpdate(nint typeArg)
    {
        if (Args.Int32(typeArg, omitted: 1) is not 1)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.Edit.CancelUpdateType", "CancelUpdate with an UpdateType other than dbUpdateRegular (batch updates are not recorded)"));
        }
        if (_isUpdatableJoin)
        {
            if (EditFrameForSource("CancelUpdate", 0, out CallResult joinRefused) is not { } jf0)
            {
                return joinRefused;
            }
            int active = _joinAddNew ? _joinChildSource : (_joinCurrentChildAbsent && _dirtyJoinSource == 1 ? 1 : 0);
            EditFrame target = _joinFrames?[active] ?? jf0;
            CallResult res = EditPublication.Of(target.CancelUpdate());
            _joinFrames?[1 - active]?.Discard();
            _dirtyJoinSource = -1;
            _joinAddNew = false;
            _joinAddParentDirty = false;
            _joinAddChildDirty = false;
            _joinCurrentChildAbsent = false;
            ClearJoinAddParentValues();
            DiscardJoinReaders();
            DiscardComplexChildStage();
            if (res.Failure is null)
            {
                _childRowToken++;
            }
            return res;
        }
        if (EditFrameForSource("CancelUpdate", 0, out CallResult refused) is not { } frame)
        {
            return refused;
        }
        if (frame.Mode == EditMode.None)
        {
            // r-str-ado-act/str-edit-requery call 32 (ACCDB), r-q75 1ca78a405e.a1 call 49 (Jet 4 MDB):
            // CancelUpdate without a pending Edit on a SELECT dynaset fails 3020 from DAO.Recordset without IErrorInfo.
            return Fail(MutationError.NoEdit, "Update or CancelUpdate without AddNew or Edit.");
        }
        CallResult result = EditPublication.Of(frame.CancelUpdate());
        if (result.Failure is null)
        {
            _lockEditsChangedDuringEdit = false;
            ReleaseExternalEditLock(transferToTransaction: false);
            DiscardComplexChildStage();
            _pendingEditSurvivedCommit = false;
            _editReader?.Position(null);
            _childRowToken++;
            ClearChunkAppends();
        }
        return result;
    }

    internal bool CanRefreshPageTimeout =>
        !IsMdb
        && RecordsetType == 2
        && !HasPendingEdit
        && !Database.ReadOnly
        && Database.Workspace.Transactions.Depth == 0
        && ReferenceEquals(PrimarySession, Database.Session);

    private static bool AllSimpleBaseColumns(IReadOnlyList<ResultColumn> columns, ScalarPayloadRules payload)
    {
        for (int i = 0; i < columns.Count; i++)
        {
            ResultColumn c = columns[i];
            if (c.Origin != ColumnOrigin.BaseColumn
                || c.SourceColumn is not { SourceIndex: 0, Column: { CalculatedResultType: null, TypeCode: not NativeTypes.Complex } col }
                || ScalarCodecs.IsCalculated(col, payload))
            {
                return false;
            }
        }
        return columns.Count > 0;
    }

    /// <summary>
    /// Whether <paramref name="columns"/> can be read directly through <see cref="SelectCursor.ReadBatch"/> /
    /// <see cref="SelectCursor.TryReadCurrentRow"/> without per-cell DAO COM translation (Perf-4). Excludes
    /// <c>Complex</c> child-recordset columns, <c>ExtendedDateTime</c> 42-byte formatting/non-ASCII guards, and
    /// unrecorded non-Binary/non-OLE byte-array cursor types.
    /// </summary>
    private static bool IsBulkCursorReadable(
        IReadOnlyList<ResultColumn> columns,
        bool isMdb,
        int recordsetType,
        out bool hasAccdbSnapshotOleColumn)
    {
        hasAccdbSnapshotOleColumn = false;
        if (columns.Count == 0)
        {
            return false;
        }
        bool guardNonBinaryByteArray = recordsetType == 8 || (isMdb && recordsetType != 4);
        for (int i = 0; i < columns.Count; i++)
        {
            ResultColumn c = columns[i];
            ColumnDescriptor? baseCol = c.Origin == ColumnOrigin.BaseColumn ? c.SourceColumn?.Column : null;
            if (baseCol is { TypeCode: NativeTypes.Complex })
            {
                return false;
            }
            if (c.FieldType == 26 || baseCol is { TypeCode: NativeTypes.ExtendedDateTime })
            {
                return false;
            }
            if (!isMdb && recordsetType == 4 && baseCol is { TypeCode: NativeTypes.Ole })
            {
                hasAccdbSnapshotOleColumn = true;
            }
            if (guardNonBinaryByteArray)
            {
                // Gate 4 B-3: under MDB non-Snapshot or ACCDB ForwardOnly, reject ANY non-Binary/non-OLE non-base
                // column (Expression/Aggregate/Union) or Guid base column so a runtime VT_ARRAY|VT_UI1 can never
                // bypass SelectFieldObject.ReadValue's NotModelled.SelectOleMdbCursorType / SelectByteArrayCursorType gates.
                bool isBinaryOrOleBase = baseCol is { TypeCode: NativeTypes.Binary or NativeTypes.Ole };
                if (!isBinaryOrOleBase && (c.Origin != ColumnOrigin.BaseColumn || baseCol is { TypeCode: NativeTypes.Guid }))
                {
                    return false;
                }
            }
        }
        return true;
    }

    /// <summary>
    /// Normalizes 0-byte stored LONGBINARY (<c>Ole</c>) values on ACCDB snapshots to null SAFEARRAY pointers
    /// (<c>evidence/r-q74-lab-ready-gate/empty-binary-ado-write-and-orderby-accdb</c>,
    /// <c>evidence/r-q101-ready-gate/ado-appendchunk-and-binary-cursor-accdb</c>), matching <see cref="SelectFieldObject.ReadValue"/>.
    /// </summary>
    private static void NormalizeAccdbSnapshotEmptyOleArrays(Span<NativeVariant> batchCells, int rowCount, IReadOnlyList<ResultColumn> columns)
    {
        int colCount = columns.Count;
        for (int c = 0; c < colCount; c++)
        {
            if (columns[c].Origin != ColumnOrigin.BaseColumn || columns[c].SourceColumn?.Column.TypeCode != NativeTypes.Ole)
            {
                continue;
            }
            for (int r = 0; r < rowCount; r++)
            {
                ref NativeVariant cell = ref batchCells[(r * colCount) + c];
                if (cell.Vt == (ushort)(VarType.Array | VarType.UI1)
                    && cell.Pointer != 0
                    && SafeArrays.Shape(cell.Pointer) is [{ Lower: 0, Count: 0 }])
                {
                    using OwnedVariant cleanup = OwnedVariant.TakeArray(cell.Pointer, VarType.UI1);
                    cell = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = 0 };
                }
            }
        }
    }

    /// <summary>
    /// Pick the first zero-allocation fixed-width scalar base column (Byte, Integer, Long, BigInt, Currency, Single,
    /// Double, DateTime, Boolean) for standing <see cref="RowReader"/> without allocating a BSTR or SAFEARRAY
    /// (Gate 4 Finding 2). Returns -1 if no such column is projected.
    /// </summary>
    internal static int FindZeroAllocStandColumn(IReadOnlyList<ResultColumn> columns)
    {
        for (int i = 0; i < columns.Count; i++)
        {
            if (columns[i] is { Origin: ColumnOrigin.BaseColumn, SourceColumn: { SourceIndex: 0, Column: { CalculatedResultType: null } col } }
                && col.TypeCode is NativeTypes.Boolean or NativeTypes.Byte or NativeTypes.Integer or NativeTypes.Long
                    or NativeTypes.BigInt or NativeTypes.Currency or NativeTypes.Single or NativeTypes.Double or NativeTypes.DateTime)
            {
                return i;
            }
        }
        return -1;
    }

    /// <summary>
    /// Retain newly populated rows of an unordered ACCDB single-table SELECT snapshot (docs/work/qualified.md R-CURSOR-1
    /// CUR-POP; evidence/r-q2-cursor-dao/pop-snapshot-select-noorder-big):
    /// <list type="bullet">
    /// <item>For simple base-column single-table snapshots (v1.3.1 Perf-2 / C-7): zero-copy <see cref="ReadView"/>-per-
    /// <see cref="PageCache.PublishedSerial"/> epoch retention. Extending an epoch at the same serial performs 0 row reads,
    /// 0 cell decodes, 0 BSTR copies, and 0 per-row arrays; an intervening committed write registers a fresh COW
    /// <see cref="ReadView"/> for the next chunk while earlier epochs keep their exact pre-write page images.</item>
    /// <item>For expression/calculated/complex unordered snapshots: falls back to eager cell materialization.</item>
    /// </list>
    /// </summary>
    private void CaptureNewlyPopulatedSnapshotRows(int currentOrdinal)
    {
        if (!_isLazyUnorderedSnapshot)
        {
            return;
        }
        if (_isZeroCopyEpochSnapshot && _snapshotEpochs is not null)
        {
            int populated = (int)Cursor.RecordCount;
            if (populated <= _snapshotCapturedCount)
            {
                return;
            }
            ComDatabaseSession primarySession = PrimarySession;
            ulong currentSerial = primarySession.Cache.PublishedSerial;
            if (_snapshotEpochs.Count > 0)
            {
                LazySnapshotEpoch last = _snapshotEpochs[^1];
                if (last.PublishedSerial == currentSerial && last.EndOrdinal == _snapshotCapturedCount)
                {
                    last.EndOrdinal = populated;
                    _snapshotCapturedCount = populated;
                    return;
                }
            }
            ViewResult registered = primarySession.Cache.RegisterView();
            if (registered.Succeeded && registered.View is { } view)
            {
                _snapshotEpochs.Add(new LazySnapshotEpoch
                {
                    StartOrdinal = _snapshotCapturedCount,
                    EndOrdinal = populated,
                    PublishedSerial = view.Serial,
                    ExtentPages = Math.Max(primarySession.PageCount, primarySession.Cache.KnownExtentPages),
                    View = view,
                });
                _snapshotCapturedCount = populated;
                return;
            }
            // Gate 4 Finding 1: if RegisterView() fails even after earlier epochs existed, materialize all existing
            // epoch rows [0, _snapshotCapturedCount) from their retained ReadViews into _snapshotRows, dispose all
            // epochs, disable zero-copy epoch mode, and fall through to materialize the new tail cleanly without gaps.
            MaterializeExistingEpochsToFallbackRows(currentOrdinal);
        }
        if (_snapshotRows is null)
        {
            return;
        }
        int fallbackPopulated = (int)Cursor.RecordCount;
        int start = _snapshotRows.Count;
        if (fallbackPopulated <= start)
        {
            return;
        }
        bool wasBof = Cursor.Bof;
        bool wasEof = Cursor.Eof;
        int colCount = Cursor.Columns.Count;
        bool alreadyAtStart = !wasBof && !wasEof && Cursor.CurrentOrdinal == start;
        if (!alreadyAtStart && !Cursor.TryJumpToObserved(start, preserveNoMatch: true))
        {
            if (Cursor.MoveFirst() is not (MoveOutcome.Moved or MoveOutcome.ReachedBoundary))
            {
                return;
            }
            if (start > 0 && Cursor.Move(start) != MoveOutcome.Moved)
            {
                return;
            }
        }
        for (int i = start; i < fallbackPopulated; i++)
        {
            if (i > start && Cursor.MoveNext() != MoveOutcome.Moved)
            {
                break;
            }
            var cells = new (NativeVariant Value, SqlFailure? Failure)[colCount];
            for (int c = 0; c < colCount; c++)
            {
                if (Cursor.Read(c, out NativeVariant v, out SqlFailure? f))
                {
                    cells[c] = (CopySnapshotVariant(v), null);
                }
                else
                {
                    cells[c] = (default, f);
                }
            }
            _snapshotRows.Add(cells);
        }
        if (wasEof)
        {
            Cursor.MoveLast();
            Cursor.MoveNext();
        }
        else if (wasBof)
        {
            Cursor.MoveFirst();
            Cursor.MovePrevious();
        }
        else if (currentOrdinal >= 0 && currentOrdinal < _snapshotRows.Count && Cursor.CurrentOrdinal != currentOrdinal)
        {
            if (!Cursor.TryJumpToObserved(currentOrdinal, preserveNoMatch: true))
            {
                if (Cursor.Bof || Cursor.Eof)
                {
                    if (Cursor.MoveFirst() == MoveOutcome.Moved && currentOrdinal > 0)
                    {
                        Cursor.Move(currentOrdinal);
                    }
                }
                else
                {
                    int delta = currentOrdinal - (_snapshotRows.Count - 1);
                    if (delta != 0)
                    {
                        Cursor.Move(delta);
                    }
                }
            }
        }
    }

    private LazySnapshotEpoch? FindSnapshotEpoch(int rowOrdinal)
    {
        List<LazySnapshotEpoch>? epochs = _snapshotEpochs;
        if (epochs is null || epochs.Count == 0)
        {
            return null;
        }
        if (epochs.Count == 1)
        {
            LazySnapshotEpoch single = epochs[0];
            return rowOrdinal >= single.StartOrdinal && rowOrdinal < single.EndOrdinal ? single : null;
        }
        if (epochs.Count <= 4)
        {
            for (int i = 0; i < epochs.Count; i++)
            {
                LazySnapshotEpoch e = epochs[i];
                if (rowOrdinal >= e.StartOrdinal && rowOrdinal < e.EndOrdinal)
                {
                    return e;
                }
            }
            return null;
        }
        int lo = 0;
        int hi = epochs.Count - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            LazySnapshotEpoch e = epochs[mid];
            if (rowOrdinal < e.StartOrdinal)
            {
                hi = mid - 1;
            }
            else if (rowOrdinal >= e.EndOrdinal)
            {
                lo = mid + 1;
            }
            else
            {
                return e;
            }
        }
        return null;
    }

    private void MaterializeExistingEpochsToFallbackRows(int currentOrdinal)
    {
        _snapshotRows ??= [];
        int existingCount = _snapshotCapturedCount;
        if (existingCount > 0 && _snapshotEpochs is { Count: > 0 })
        {
            bool wasBof = Cursor.Bof;
            bool wasEof = Cursor.Eof;
            int colCount = Cursor.Columns.Count;
            int savedSelectOrdinal = _selectOrdinal;
            bool positioned = (!wasBof && !wasEof && Cursor.CurrentOrdinal == 0)
                || Cursor.TryJumpToObserved(0, preserveNoMatch: true)
                || Cursor.MoveFirst() is MoveOutcome.Moved or MoveOutcome.ReachedBoundary;
            if (positioned)
            {
                for (int i = 0; i < existingCount; i++)
                {
                    if (i > 0 && Cursor.MoveNext() != MoveOutcome.Moved)
                    {
                        break;
                    }
                    _selectOrdinal = i;
                    var cells = new (NativeVariant Value, SqlFailure? Failure)[colCount];
                    if (TryResolveIsolatedSnapshotReaderForCurrentRow(out RowReader? isoReader) && isoReader is not null)
                    {
                        for (int c = 0; c < colCount; c++)
                        {
                            ResultColumn rc = Cursor.Columns[c];
                            CallResult cr = DaoFieldValueCodec.ReadSelectBaseColumnFromReader(isoReader, rc.SourceColumn!.Column, rc, this, fromCollect: false, fromGetRows: false);
                            if (cr.Failure is { } fail)
                            {
                                SqlFailure sf;
                                if (fail.Kind == FailureKind.NotModelled)
                                {
                                    int sep = fail.Description.IndexOf(':');
                                    string tag = sep > 0 ? fail.Description[..sep] : "NotModelled.FieldType";
                                    sf = SqlFailure.Open(SqlPhase.Read, tag, fail.Description);
                                }
                                else
                                {
                                    sf = SqlFailure.Ace(SqlPhase.Read, fail.Number, fail.Description);
                                }
                                cells[c] = (default, sf);
                            }
                            else
                            {
                                cells[c] = (DaoFieldValueCodec.TakeCell(cr), null);
                            }
                        }
                    }
                    else
                    {
                        for (int c = 0; c < colCount; c++)
                        {
                            if (Cursor.Read(c, out NativeVariant v, out SqlFailure? f))
                            {
                                cells[c] = (CopySnapshotVariant(v), null);
                            }
                            else
                            {
                                cells[c] = (default, f);
                            }
                        }
                    }
                    _snapshotRows.Add(cells);
                }
            }
            _selectOrdinal = savedSelectOrdinal;
            if (wasEof)
            {
                Cursor.MoveLast();
                Cursor.MoveNext();
            }
            else if (wasBof)
            {
                Cursor.MoveFirst();
                Cursor.MovePrevious();
            }
            else if (currentOrdinal >= 0 && Cursor.CurrentOrdinal != currentOrdinal)
            {
                if (!Cursor.TryJumpToObserved(currentOrdinal, preserveNoMatch: true))
                {
                    if (Cursor.MoveFirst() == MoveOutcome.Moved && currentOrdinal > 0)
                    {
                        Cursor.Move(currentOrdinal);
                    }
                }
            }
        }
        if (_snapshotEpochs is { Count: > 0 })
        {
            for (int i = _snapshotEpochs.Count - 1; i >= 0; i--)
            {
                _snapshotEpochs[i].Dispose();
            }
            _snapshotEpochs.Clear();
        }
        _snapshotCapturedCount = 0;
        _lastIsolatedSnapshotOrdinal = -1;
        _lastIsolatedSnapshotRowId = null;
        _isZeroCopyEpochSnapshot = false;
    }

    private RowId? ResolveIsolatedSnapshotRowId()
    {
        if (_lastIsolatedSnapshotOrdinal == _selectOrdinal && _lastIsolatedSnapshotRowId is { } cached)
        {
            return cached;
        }
        // W225B Gate 4 Minor #3: obtain the current row's base RowId directly from SelectCursor without
        // decoding any base column or touching post-write live-cache pages.
        RowId? rid = Cursor.TryStandCurrentRowId(out RowId stood)
            ? stood
            : null;
        if (rid is null)
        {
            int standIndex = _fastScalarStandCol >= 0 ? _fastScalarStandCol : 0;
            _ = Cursor.Read(standIndex, out _, out _);
            rid = (((IExpressionRow)Cursor).Source(0) as RowReader)?.Current;
        }
        if (rid is not null)
        {
            _lastIsolatedSnapshotOrdinal = _selectOrdinal;
            _lastIsolatedSnapshotRowId = rid;
        }
        return rid;
    }

    private bool TryResolveDeferredViewReaderForCurrentCursorPosition(out RowReader? reader)
    {
        reader = null;
        if (!_isDeferredViewSnapshot || _snapshotView is null || _primaryCache.PublishedSerial == _openPublishedSerial)
        {
            return false;
        }
        RowId? rid = Cursor.TryStandCurrentRowId(out RowId stood)
            ? stood
            : null;
        if (rid is null)
        {
            int standIndex = _fastScalarStandCol >= 0 ? _fastScalarStandCol : 0;
            _ = Cursor.Read(standIndex, out _, out _);
            rid = _directBaseReader?.Current;
        }
        if (rid is not { } resolvedRid)
        {
            return false;
        }
        return TryOpenAndPositionDeferredViewReader(resolvedRid, out reader);
    }

    private bool TryOpenAndPositionDeferredViewReader(RowId rid, out RowReader? reader)
    {
        reader = null;
        if (_snapshotView is null)
        {
            return false;
        }
        _snapshotOverlay ??= _primaryCache.CreateOverlay(EngineState.NextLocker(), _snapshotView);
        if (_deferredSnapshotReader is null)
        {
            TableDefinition table = Plan.Sources[0].Table!;
            _deferredSnapshotReader = RowReader.Open(
                new PageSource(_primaryCache, _snapshotOverlay),
                _primarySession.Format,
                table,
                _deferredSnapshotExtentPages,
                out _);
            if (_deferredSnapshotReader is null)
            {
                return false;
            }
            _deferredSnapshotReader.QueryTextRoundTrip = true;
        }
        _deferredSnapshotReader.Position(rid);
        reader = _deferredSnapshotReader;
        return true;
    }

    private bool TryResolveIsolatedSnapshotReaderForCurrentRow(out RowReader? reader)
    {
        reader = null;
        if (_isDeferredViewSnapshot)
        {
            if (_primaryCache.PublishedSerial == _openPublishedSerial
                || IsAtBof
                || IsAtEof
                || _selectOrdinal < 0)
            {
                return false;
            }
            if (ResolveIsolatedSnapshotRowId() is not { } deferredRid)
            {
                return false;
            }
            return TryOpenAndPositionDeferredViewReader(deferredRid, out reader);
        }
        if (!_isZeroCopyEpochSnapshot
            || _snapshotEpochs is not { Count: > 0 } epochs
            || IsAtBof
            || IsAtEof
            || _selectOrdinal < 0
            || _selectOrdinal >= _snapshotCapturedCount)
        {
            return false;
        }
        // W225B fast path: uncontested single-epoch lazy snapshot whose serial still matches the live cache never
        // needs FindSnapshotEpoch / EnsureSourceCache / isolated ReadView positioning.
        if (epochs.Count == 1
            && !Database.Sql.HasLinkedTargetSessions
            && epochs[0].PublishedSerial == _primaryCache.PublishedSerial)
        {
            return false;
        }
        LazySnapshotEpoch? epoch = FindSnapshotEpoch(_selectOrdinal);
        if (epoch is null)
        {
            return false;
        }
        ComDatabaseSession primarySession = PrimarySession;
        if (epoch.PublishedSerial == primarySession.Cache.PublishedSerial)
        {
            return false;
        }
        if (ResolveIsolatedSnapshotRowId() is not { } rid)
        {
            return false;
        }
        epoch.ViewOverlay ??= primarySession.Cache.CreateOverlay(EngineState.NextLocker(), epoch.View);
        if (epoch.Reader is null)
        {
            TableDefinition table = Plan.Sources[0].Table!;
            epoch.Reader = RowReader.Open(
                new PageSource(primarySession.Cache, epoch.ViewOverlay),
                primarySession.Format,
                table,
                epoch.ExtentPages,
                out _);
            if (epoch.Reader is null)
            {
                return false;
            }
            epoch.Reader.QueryTextRoundTrip = true;
        }
        epoch.Reader.Position(rid);
        reader = epoch.Reader;
        return true;
    }

    internal bool TryReadIsolatedLazySnapshotCell(int ordinal, bool fromCollect, bool fromGetRows, out CallResult result)
    {
        if (!_isZeroCopyEpochSnapshot && !_isDeferredViewSnapshot)
        {
            result = default;
            return false;
        }
        if (_isDeferredViewSnapshot && _primaryCache.PublishedSerial == _openPublishedSerial)
        {
            result = default;
            return false;
        }
        if (_isZeroCopyEpochSnapshot
            && _snapshotEpochs is { Count: 1 } epochs
            && !Database.Sql.HasLinkedTargetSessions
            && epochs[0].PublishedSerial == _primaryCache.PublishedSerial)
        {
            result = default;
            return false;
        }
        if (TryResolveIsolatedSnapshotReaderForCurrentRow(out RowReader? reader) && reader is not null)
        {
            ResultColumn readColumn = Cursor.Columns[ordinal];
            result = DaoFieldValueCodec.ReadSelectBaseColumnFromReader(
                reader,
                readColumn.SourceColumn!.Column,
                readColumn,
                this,
                fromCollect,
                fromGetRows);
            return true;
        }
        result = default;
        return false;
    }

    internal bool TryReadLazySnapshotCell(int ordinal, out NativeVariant value, out SqlFailure? failure)
    {
        if (_isLazyUnorderedSnapshot
            && _snapshotRows is not null
            && !IsAtBof
            && !IsAtEof
            && _selectOrdinal >= 0
            && _selectOrdinal < _snapshotRows.Count)
        {
            (NativeVariant v, SqlFailure? f) = _snapshotRows[_selectOrdinal][ordinal];
            value = v;
            failure = f;
            return true;
        }
        value = default;
        failure = null;
        return false;
    }

    private static NativeVariant CopySnapshotVariant(in NativeVariant v)
    {
        if (v.Vt == (ushort)VarType.Bstr)
        {
            ReadOnlySpan<char> units = Bstrs.Chars(v.Pointer);
            nint copy = Bstrs.FromUnits(units.Length, v.Pointer, static (dest, source) => Bstrs.Chars(source).CopyTo(dest));
            return new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = copy };
        }
        if (v.Vt == (ushort)(VarType.Array | VarType.UI1) && v.Pointer != 0)
        {
            (int lower, int count) = SafeArrays.Shape(v.Pointer)[0];
            nint copy = SafeArrays.Create(VarType.UI1, (lower, count));
            if (count > 0)
            {
                new ReadOnlySpan<byte>(SafeArrays.ElementPointer(v.Pointer, lower), count)
                    .CopyTo(new Span<byte>(SafeArrays.ElementPointer(copy, lower), count));
            }
            return new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = copy };
        }
        return v;
    }

    private void ClearSnapshotRows()
    {
        if (_snapshotEpochs is { Count: > 0 })
        {
            for (int i = _snapshotEpochs.Count - 1; i >= 0; i--)
            {
                _snapshotEpochs[i].Dispose();
            }
            _snapshotEpochs.Clear();
        }
        _snapshotCapturedCount = 0;
        _lastIsolatedSnapshotOrdinal = -1;
        _lastIsolatedSnapshotRowId = null;
        _isZeroCopyEpochSnapshot = _canUseZeroCopyEpochSnapshot;
        if (_isZeroCopyEpochSnapshot)
        {
            _snapshotEpochs ??= [];
        }
        if (_snapshotRows is null || _snapshotRows.Count == 0)
        {
            if (_isZeroCopyEpochSnapshot)
            {
                _snapshotRows = null;
            }
            return;
        }
        foreach ((NativeVariant Value, SqlFailure? Failure)[] row in _snapshotRows)
        {
            for (int c = 0; c < row.Length; c++)
            {
                NativeVariant v = row[c].Value;
                if (v.Vt == (ushort)VarType.Bstr && v.Pointer != 0)
                {
                    Bstrs.Free(v.Pointer);
                }
                else if (v.Vt == (ushort)(VarType.Array | VarType.UI1) && v.Pointer != 0)
                {
                    using OwnedVariant _ = OwnedVariant.TakeArray(v.Pointer, VarType.UI1);
                }
            }
        }
        _snapshotRows.Clear();
        if (_isZeroCopyEpochSnapshot)
        {
            _snapshotRows = null;
        }
    }

    private CallResult Close()
    {
        int depth = Database.Workspace.Transactions.Depth, openDepth = _openLevels.Length;
        if (depth > openDepth)
        {
            if (_selectFamily is { Live.Count: > 1 })
            {
                return RecordsetType == 2 && openDepth == 0
                    ? Fail(3246, DaoErrors.NotSupportedInTransactions)
                    : CallResult.Fail(Failure.NotModelled("NotModelled.Txn.CloseCloneOpenedOutsideLevel", $"Close of a type {RecordsetType} clone-family SELECT recordset opened at depth {openDepth} and closed at depth {depth} (not recorded)"));
            }
            if (RecordsetType != 1)
            {
                return RecordsetType == 2 && openDepth == 0 && depth == 1
                    ? Fail(3246, DaoErrors.NotSupportedInTransactions)
                    : CallResult.Fail(Failure.NotModelled("NotModelled.Txn.CloseRecordsetOpenedOutsideLevel", $"Close of a type {RecordsetType} SELECT recordset opened at depth {openDepth} and closed at depth {depth} (TXN-CLOSE records a dynaset from depth 0 to 1)"));
            }
        }
        CloseCursor();
        Database.Forget(this);
        return CallResult.Nothing;
    }

    public void CloseCursor()
    {
        if (!Closed)
        {
            DiscardComplexChildStage();
            ReleaseExternalEditLock(transferToTransaction: false);
            _frame?.Dispose();
            _frame = null;
            ClearChunkAppends();
            _editReader?.Dispose();
            _editReader = null;
            _appendOnlyReader?.Dispose();
            _appendOnlyReader = null;
            if (_joinAddReaders is not null)
            {
                _joinAddReaders[0]?.Dispose();
                _joinAddReaders[1]?.Dispose();
                _joinAddReaders = null;
            }
            _seeChangesReader?.Dispose();
            _seeChangesReader = null;
            DisposeJoinFrames();
            _lostCurrentAfterWhereFailure = false;
            _seeChangesRow = null;
            _seeChangesValues = null;
            _deferredSnapshotReader?.Dispose();
            _deferredSnapshotReader = null;
            _isDeferredViewSnapshot = false;
            _directBaseReader = null;
            _directReaderOrdinal = -1;
            ClearSnapshotRows();
            Cursor.Dispose();
            _tempStore?.Dispose();
            _tempStore = null;
            DisposeCriteria();
            if (_selectFamily is { } fam)
            {
                fam.Live.Remove(this);
                _selectFamily = null;
            }
            if (_planRef is null || _planRef.Release())
            {
                Plan.Dispose();
            }
            _planRef = null;
            if (_initialParameterValues is not null)
            {
                for (int i = 0; i < _initialParameterValues.Length; i++)
                {
                    if (_initialParameterValues[i] is { } pv)
                    {
                        SqlParameters.Release(ref pv);
                        _initialParameterValues[i] = null;
                    }
                }
                _initialParameterValues = null;
            }
            _linkedSnapshotScope?.Dispose();
            _linkedSnapshotScope = null;
            _snapshotOverlay?.Dispose();
            if (_ownsSnapshotView)
            {
                _snapshotView?.Dispose();
            }
            _snapshotView = null;
            _ownsSnapshotView = false;
            _parentFamily?.Derived?.Remove(this);
            _parentFamily = null;
            Closed = true;
        }
    }

    protected override void OnFinalRelease()
    {
        if (!Closed)
        {
            if (_selectFamily is { Live.Count: > 1 } fam && RecordsetType == 2 && _openLevels.Length == 0 && Database.Workspace.Transactions.Depth > 0)
            {
                foreach (SelectRecordsetObject member in fam.Live)
                {
                    member.DiscardEditFrame();
                    member.DiscardComplexChildStage();
                }
                Database.Workspace.AbortTransactionsForCloneClose(fam.Root);
            }
            CloseCursor();
            Database.Forget(this);
        }
        MarkFinalReleased();
        _properties = null;
        _fields = null;
        Database.Release();
    }

    internal bool TryReadCurrentRowIdComplexFk(ColumnSource complexSc, bool fromCollect, out int? fkId, out CallResult error)
    {
        fkId = null;
        error = default;
        RowId? rowId = null;
        if (IsOnAddedRow)
        {
            if (_keyset.SlotAt(_addedRowIndex) is { } slot)
            {
                rowId = _isUpdatableJoin
                    ? (complexSc.SourceIndex == 0 ? slot.Primary : slot.Secondary)
                    : slot.Primary;
            }
        }
        else if (IsAppendOnly)
        {
            if (_appendOnlyRows is not null && _appendOnlyIndex >= 0 && _appendOnlyIndex < _appendOnlyRows.Count)
            {
                rowId = _appendOnlyRows[_appendOnlyIndex];
            }
        }
        if (rowId is not { } row)
        {
            return true;
        }
        ComDatabaseSession srcSession = SessionOfSource(complexSc.SourceIndex, out _);
        ulong extent = PageAllocator.ExtentOf(srcSession.Cache, srcSession.PageCount, Database.Workspace.Transactions.OverlayOf(srcSession.Cache));
        using RowReader? reader = RowReader.Open(new PageSource(srcSession.Cache, Database.Workspace.Transactions), srcSession.Format, complexSc.Table, extent, out TraversalFailure? openFail);
        if (reader is null)
        {
            error = CallResult.Fail(Failure.NotImplemented($"Complex field FK reader open failed on appended row: {openFail?.Predicate}"));
            return false;
        }
        reader.Position(row);
        FieldResult read = reader.Read(complexSc.Column);
        if (read.Failure == CursorFailure.DeletedRecord)
        {
            error = fromCollect
                ? CallResult.Fail(Failure.Dao(3167, "DAO.Recordset", DaoErrors.RecordDeleted))
                : CallResult.Fail(Failure.Dao(3167, "DAO.Field", DaoErrors.RecordDeleted) with { PublishesErrorInfo = true });
            return false;
        }
        if (read.Failure == CursorFailure.NoCurrentRecord)
        {
            error = fromCollect
                ? CallResult.Fail(Failure.Dao(3021, "DAO.Recordset", DaoErrors.NoCurrentRecord))
                : CallResult.Fail(Failure.Dao(3021, "DAO.Field", DaoErrors.NoCurrentRecord) with { PublishesErrorInfo = true });
            return false;
        }
        if (!read.Succeeded)
        {
            error = CallResult.Fail(Failure.NotImplemented($"Complex field FK read failed on appended row: {read.Failure} {read.Detail}"));
            return false;
        }
        fkId = read.Value.Kind == NativeKind.Long ? (int)read.Value.Integer : null;
        return true;
    }

    private bool IsRecordedNonDynasetTransactions =>
        !IsMdb
        && !Database.ReadOnly
        && RecordsetType is 4 or 8
        && _isSingleTableRowSelect
        && !_isDerived
        && Plan.Parameters.Count == 0
        && Plan.Predicate == SelectPredicate.All
        && Plan.Sources.Count == 1
        && Plan.Sources[0].Table is { } table
        && !Database.Sql.IsLinkedTargetTable(table)
        && _options == 0
        && _openLevels.Length == 0
        && Database.Workspace.Transactions.Depth == 0;

    private bool IsRecordedForwardOnlyTxnReader =>
        IsRecordedNonDynasetTransactions
        && RecordsetType == 8
        && _hasOrderBy
        && !_appendOnly;

    private bool TryComputeLivePositionCounts(
        string member,
        out long cursorCount,
        out long liveBaseCount,
        out long totalLiveCount,
        out CallResult error)
    {
        if (!Cursor.TryRecordCount(out cursorCount, out string? openName, out string? openDetail))
        {
            if (_isDerived && _isSingleTableRowSelect && RecordsetType is 2 or 4 && Cursor.Eof)
            {
                cursorCount = Cursor.RecordCount;
            }
            else
            {
                liveBaseCount = 0;
                totalLiveCount = 0;
                error = CallResult.Fail(Failure.NotModelled(openName!, $"{member}: {openDetail}"));
                return false;
            }
        }
        liveBaseCount = Math.Max(0, cursorCount - _deletedBaseCount);
        totalLiveCount = liveBaseCount + ((_isSingleTableRowSelect || _isUpdatableJoin) ? _keyset.LiveAddedCount : 0);
        error = default;
        return true;
    }

    private int RawCursorOrdinalForVisible(int visibleTarget)
    {
        if (_deletedOrdinals is null || _deletedOrdinals.Count == 0)
        {
            return visibleTarget;
        }
        int raw = 0;
        int seen = 0;
        long limit = Cursor.RecordCount;
        while (raw < limit)
        {
            if (!_deletedOrdinals.Contains(raw))
            {
                if (seen == visibleTarget)
                {
                    return raw;
                }
                seen++;
            }
            raw++;
        }
        return visibleTarget;
    }

    private CallResult RepositionToVisibleOrdinal(int clampedVisible, long liveBaseCount)
    {
        if (clampedVisible < liveBaseCount)
        {
            int rawTarget = RawCursorOrdinalForVisible(clampedVisible);
            if (rawTarget != _selectOrdinal
                || Cursor.Bof
                || Cursor.Eof
                || IsAtBof
                || IsAtEof
                || _selectOrdinal < 0
                || _addedRowIndex >= 0
                || _addedRowBof
                || _addedRowEof
                || _deletedCurrent
                || _selectBeforeAndAfter)
            {
                CallResult moveRes = MoveCursorToOrdinal(rawTarget);
                if (moveRes.Failure is not null)
                {
                    return moveRes;
                }
                if (Cursor.Bof || Cursor.Eof)
                {
                    return Fail(3021, DaoErrors.NoCurrentRecord);
                }
            }
            DiscardEditFrame();
            DiscardComplexChildStage();
            _deletedCurrent = false;
            _deletedCursorOrdinal = -1;
            _deletedAddedRowIndex = -1;
            _selectBeforeAndAfter = false;
            _addedRowIndex = -1;
            _addedRowBof = false;
            _addedRowEof = false;
            _noMatch = false;
            _selectOrdinal = rawTarget;
        }
        else
        {
            DiscardEditFrame();
            DiscardComplexChildStage();
            _deletedCurrent = false;
            _deletedCursorOrdinal = -1;
            _deletedAddedRowIndex = -1;
            _selectBeforeAndAfter = false;
            _addedRowBof = false;
            _addedRowEof = false;
            _noMatch = false;
            int addedSlot = _keyset.ResolveNthLiveSlot((int)(clampedVisible - liveBaseCount)) ?? -1;
            _addedRowIndex = addedSlot;
            _selectOrdinal = addedSlot >= 0 ? (int)Cursor.RecordCount + addedSlot : -1;
        }
        _findRetainedBof = false;
        _findRetainedEof = false;
        _movedSinceOpen = true;
        CaptureNewlyPopulatedSnapshotRows(_selectOrdinal);
        CaptureSeeChangesRow();
        return CallResult.Nothing;
    }

    private bool IsValidSelectDynasetBookmark(nint startBookmark)
    {
        if (!_isSingleTableRowSelect || _appendOnly || RecordsetType != 2)
        {
            return false;
        }
        NativeVariant deref = ByRefValues.Dereference(Args.Cell(startBookmark));
        if (deref.Vt != (ushort)(VarType.Array | VarType.UI1) || deref.Pointer == 0)
        {
            return false;
        }
        (int Lower, int Count)[] shape = SafeArrays.Shape(deref.Pointer);
        if (shape.Length != 1 || shape[0].Count != 4)
        {
            return false;
        }
        ReadOnlySpan<byte> bytes = new((byte*)SafeArrays.ElementPointer(deref.Pointer, shape[0].Lower), 4);
        return KeysetBookmark.Decode(bytes, KeysetBookmark.FirstBase) is int target
            && target >= 0
            && target < Cursor.RecordCount + _keyset.SlotCount;
    }

    internal bool IsUpdatableInnerJoin => _isUpdatableJoin && _joinKeys is { Kind: JoinKind.Inner };
}

/// <summary>The VARIANT result of a value the SQL layer made: a result cell, or a QueryDef's parameter value.</summary>
internal static unsafe class SqlResults
{
    /// <summary>
    /// A BSTR or 0-based 1D VT_ARRAY|VT_UI1 byte array is copied; 16-byte <c>VT_DECIMAL</c> and other scalars go
    /// inline via <see cref="DaoFieldValueCodec.FromSqlVariant"/> (v1.3.1 Perf-4).
    /// </summary>
    public static CallResult Of(NativeVariant value, string member) => DaoFieldValueCodec.FromSqlVariant(value, member);
}

/// <summary>
/// Fields of a SELECT recordset: one collection object per recordset, its columns in select-list order. A Field wrapper
/// is shared while a client holds it (R-DAO-1 DAO-ID); lookup follows DAO-COLL.
/// </summary>
internal sealed unsafe class SelectFieldsObject : DaoObject, IDaoEnumerableCollection
{
    private static readonly InterfaceDecl Decl = DaoTypes.Fields;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Count", (self, args) => LiveRead(self, f => Int16(f.Recordset.Cursor.Columns.Count)))
        .Get("Item", static (self, args) => (SelectFieldsObject)self is { Recordset.Closed: true } closed ? closed.Recordset.Fail(3420, DaoErrors.ObjectInvalid) : ((SelectFieldsObject)self).Item(args[0]))
        .Method("_NewEnum", (self, args) => Live(self, f => NewEnumResult(f)))
        .Method("Append", (self, args) => Live(self, f => f.Fail(3273, DaoErrors.MethodNotApplicable)))
        .Method("Delete", (self, args) => Live(self, f => f.Fail(3273, DaoErrors.MethodNotApplicable)))
        .Method("Refresh", (self, args) => Live(self, f => CallResult.Nothing));

    private readonly Dictionary<int, SelectFieldObject> _held = [];

    public SelectFieldsObject(SelectRecordsetObject recordset) : base(Decl, Vtable, recordset.Engine, "DAO.Fields")
    {
        Recordset = recordset;
        recordset.AddRef();
    }

    public SelectRecordsetObject Recordset { get; }

    public override bool Invalid => Recordset.Closed;

    protected override OperationTable Table => Operations;

    private static CallResult Live(ComObject self, Func<SelectFieldsObject, CallResult> op)
    {
        var f = (SelectFieldsObject)self;
        return f.Recordset.Closed ? f.Recordset.Fail(3420, DaoErrors.ObjectInvalid)
            : f.Recordset.TransactionRefusal("Fields") ?? op(f);
    }

    private static CallResult LiveRead(ComObject self, Func<SelectFieldsObject, CallResult> op)
    {
        var f = (SelectFieldsObject)self;
        if (f.Recordset.Closed)
        {
            return f.Recordset.Fail(3420, DaoErrors.ObjectInvalid);
        }
        if (f.Recordset.AfterRollbackState is SelectRecordsetObject.SelectAfterRollback.Invalid or SelectRecordsetObject.SelectAfterRollback.LostCurrentAfterRollback)
        {
            return op(f);
        }
        return f.Recordset.TransactionRefusal("Fields") ?? op(f);
    }

    private CallResult Item(nint index)
    {
        int? ordinal = CollectionLookup.FindWithBracketFallback(index, Recordset.FieldNames, out bool objectIndex);
        if (objectIndex)
        {
            return CallResult.Fail(Failure.NotImplemented("Fields.Item with an object index (ACE: 3001 and 3421)"));
        }
        if (ordinal is not int i)
        {
            return Fail(3265, DaoErrors.ItemNotFound);
        }
        if (_held.TryGetValue(i, out SelectFieldObject? held))
        {
            return Object(held);
        }
        var field = new SelectFieldObject(this, i);
        _held[i] = field;
        CallResult result = Object(field);
        field.Release();
        return result;
    }

    public void Released(int ordinal) => _held.Remove(ordinal);

    protected override void OnFinalRelease()
    {
        Recordset.FieldsReleased(this);
        Recordset.Release();
    }

    bool IDaoEnumerableCollection.IsEnumInvalid => Recordset.Closed;
    string IDaoEnumerableCollection.EnumClosedSource => Recordset.Source;
    int IDaoEnumerableCollection.EnumCount => Recordset.Cursor.Columns.Count;
    void IDaoEnumerableCollection.AddRefCollection() => AddRef();
    void IDaoEnumerableCollection.ReleaseCollection() => Release();

    nint IDaoEnumerableCollection.EnumDispatchAt(int index)
    {
        nint dispatch;
        if (_held.TryGetValue(index, out SelectFieldObject? held))
        {
            held.QueryInterface(ComIids.IDispatch, &dispatch);
            return dispatch;
        }
        var field = new SelectFieldObject(this, index);
        _held[index] = field;
        field.QueryInterface(ComIids.IDispatch, &dispatch);
        field.Release();
        return dispatch;
    }
}

/// <summary>
/// A result column of a SELECT recordset (Field3): Name, Type, Size, Attributes, Required, Properties, SourceTable,
/// SourceField and DataUpdatable from the binding and catalog (qualified.md "the DAO Field.Type of a projected column",
/// R-CURSOR-1 CUR-PROV, R-DAO-1 DAO-PROP; anything not decided by a retained record is refused by name), and Value read
/// from the current row on each get (a held Field follows the current row, R-DAO-1 DAO-ID). A computed column whose
/// static type is not identified gives the evaluator's inner value. Value failures publish an IErrorInfo from DAO.Field
/// (R-ERR-1 ERR-EXCEP; r-q3-sql/constant-phase).
/// </summary>
internal sealed unsafe class SelectFieldObject : DaoObject
{
    private static readonly InterfaceDecl Decl = DaoTypes.Field3;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Name", (self, args) => Live(self, f => Text(f.Column.Name)))
        .Get("Type", (self, args) => Live(self, f => f.FieldType()))
        .Get("Size", (self, args) => Live(self, f => f.Size()))
        .Get("Attributes", (self, args) => Live(self, f => f.Attributes()))
        .Get("SourceTable", (self, args) => Live(self, f => f.SourceTable()))
        .Get("SourceField", (self, args) => Live(self, f => Origin(f.Column.DaoSourceField, "SourceField", f.Column.Name)))
        .Get("DataUpdatable", (self, args) => Live(self, f => f.DataUpdatable()))
        .Get("Required", (self, args) => Live(self, f => f.Required()))
        .Get("OrdinalPosition", (self, args) => Live(self, f => Int16(f._ordinal)))
        .Get("CollatingOrder", (self, args) => Live(self, f => f.DirectCollatingOrder()))
        .Get("AllowZeroLength", (self, args) => Live(self, f => f.DirectColumnProperty("AllowZeroLength", Bool(false))))
        .Get("ValidationRule", (self, args) => Live(self, f => f.DirectColumnProperty("ValidationRule", Text(""), allowStored: false)))
        .Get("ValidationText", (self, args) => Live(self, f => f.DirectColumnProperty("ValidationText", Text(""), allowStored: false)))
        .Get("DefaultValue", (self, args) => Live(self, f => f.DirectColumnProperty("DefaultValue", Text(""))))
        .Get("CollectionIndex", (self, args) => Live(self, f => Int16(f._ordinal)))
        .Get("ComplexType", (self, args) => Live(self, f => f.Fail(3219, DaoErrors.InvalidOperation)))
        .Get("ForeignName", (self, args) => Live(self, f => f.Fail(3219, DaoErrors.InvalidOperation)))
        .Get("Expression", (self, args) => Live(self, f => f.DirectColumnProperty("Expression", Text(""))))
        .Get("AppendOnly", (self, args) => Live(self, f => f.AppendOnly()))
        .Get("ValidateOnSet", (self, args) => Live(self, f => f.GetValidateOnSet()))
        .Put("ValidateOnSet", (self, args) => { nint value = args[^1]; return Live(self, f => f.SetValidateOnSet(value)); })
        .Get("Precision", (self, args) => Live(self, f => f.DirectPrecision()))
        .Get("Scale", (self, args) => Live(self, f => f.DirectScale()))
        .Get("IsComplex", (self, args) => Live(self, f => Bool(f.Column.SourceColumn?.Column.TypeCode == NativeTypes.Complex)))
        // r-def-cursor-dao/field-value-trio-during-edit, field-value-trio-other-writer:
        // OriginalValue and VisibleValue fail 3251 from DAO.Field without an IErrorInfo in every state (before/during Edit, AddNew, after Update/CancelUpdate/3197/Requery).
        .Get("OriginalValue", (self, args) => Live(self, f => f.Fail(3251, DaoErrors.NotSupportedForType)))
        .Get("VisibleValue", (self, args) => Live(self, f => f.Fail(3251, DaoErrors.NotSupportedForType)))
        .Get("Value", (self, args) => ((SelectFieldObject)self).Value())
        .Put("Value", (self, args) => ((SelectFieldObject)self).Assign(args[^1]))
        .Get("FieldSize", (self, args) => ((SelectFieldObject)self).FieldSize())
        .Method("GetChunk", (self, args) =>
        {
            if (args.Length != 2)
            {
                return ((SelectFieldObject)self).Fail(3001, DaoErrors.InvalidArgument, publishesErrorInfo: true);
            }
            nint offset = args[0], bytes = args[1];
            return ((SelectFieldObject)self).GetChunk(offset, bytes);
        })
        .Method("AppendChunk", (self, args) => ((SelectFieldObject)self).AppendChunk(args.Length > 0 ? args[0] : 0))
        .Get("Properties", (self, args) => Live(self, f => f.PropertiesCollection()));

    /// <summary>
    /// FieldSize (qualified.md R-STRING-1 STR-LV, round 63z8):
    /// <list type="bullet">
    /// <item>Closed recordset (cursors 2, 4, 8 across ACCDB and MDB): 3267 from DAO.Field without an IErrorInfo on every
    /// field type, winning over non-LV 3259 (r-q32-dao-select-lv/q3-lv-states-accdb, q3-lv-states-mdb).</item>
    /// <item>Non-LV types {Long 4, Double 7, Binary 9, Text 10, Decimal 20} across ACCDB and MDB cursors 2, 4, 8: 3259
    /// from DAO.Field without an IErrorInfo, winning over BOF/EOF/empty 3021 and deleted-row 3167
    /// (r-q32-dao-select-lv/q3-lv-nonlv-accdb, q3-lv-nonlv-mdb, q3-lv-states-accdb, q3-lv-states-mdb,
    /// q3-lv-deleted-accdb, q3-lv-deleted-mdb; r-def-cursor-dao/chunk-read-offsets).</item>
    /// <item>BOF/EOF/empty on Memo (12) or OLE (11): 3021 from DAO.Field without an IErrorInfo
    /// (r-q32-dao-select-lv/q3-lv-states-accdb, q3-lv-states-mdb).</item>
    /// <item>Deleted row on dynaset (2) Memo (12) or OLE (11) at transaction depth 0: 3167 from DAO.Field without an
    /// IErrorInfo (r-q32-dao-select-lv/q3-lv-deleted-accdb, q3-lv-deleted-mdb). Deleted dynaset rows inside a
    /// transaction are refused by name.</item>
    /// <item>Memo (12) and OLE (11) across ACCDB and MDB cursors 2, 4, 8: 0 when Null, twice the BSTR UTF-16 code-unit
    /// length for Memo, and byte length for OLE (r-q32-dao-select-lv/q3-lv-cursors-accdb, q3-lv-cursors-mdb,
    /// q5-route-saved-accdb, q5-route-saved-mdb, q5-route-querydef-accdb, q5-route-querydef-mdb;
    /// r-q-wire/str-memo-fieldsize-by-recordset-type; r-def-cursor-dao/chunk-read-offsets,
    /// chunk-binary-roundtrip).</item>
    /// </list>
    /// Unrecorded cursor types, unrecorded column origins (only base columns, plus ACCDB dynaset Long expression 3259
    /// per r-def-cursor-dao/recordset-field-properties and r-fix-cursor-dao/field-metadata-rw), unrecorded non-LV field
    /// types outside {4, 7, 9, 10, 20}, non-dynaset or in-transaction deleted rows, and unrecorded Cursor.Read failures
    /// remain refused by name.
    /// </summary>
    private CallResult FieldSize()
    {
        if (Recordset.Closed)
        {
            return Recordset.RecordsetType is 2 or 4 or 8
                ? Fail(3267, DaoErrors.RecordsetFieldOnly)
                : CallResult.Fail(Failure.NotModelled("NotModelled.FieldSizeClosed", $"Field.FieldSize after Close on type {Recordset.RecordsetType} SELECT (not recorded)"));
        }
        if (Recordset.TransactionRefusal("Field.FieldSize") is { } refused)
        {
            return refused;
        }
        if (Recordset.RecordsetType is not (2 or 4 or 8))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.FieldSizeCursorType",
                $"Field.FieldSize on a type {Recordset.RecordsetType} SELECT recordset (only dynaset 2, snapshot 4 and forward-only 8 are recorded)"));
        }
        if (Recordset.Cursor.FieldType(_ordinal, out _) is not int type)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.FieldSizeType", $"Field.FieldSize of the column {Column.Name}, whose type is not identified"));
        }
        bool isLvType = type is 12 or 11;
        bool allowedOrigin = isLvType
            ? Column.Origin == ColumnOrigin.BaseColumn
            : Column.Origin is ColumnOrigin.BaseColumn or ColumnOrigin.GroupKey or ColumnOrigin.Expression
                or ColumnOrigin.Aggregate or ColumnOrigin.Union;
        if (!allowedOrigin)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.FieldSizeColumnOrigin",
                $"Field.FieldSize of {Column.Origin} column {Column.Name} (type {type}) on {(Recordset.IsMdb ? "MDB" : "ACCDB")} type {Recordset.RecordsetType} SELECT (not recorded)"));
        }
        if (type is not (12 or 11))
        {
            if (type is 4 or 7 or 9 or 10 or 20)
            {
                return Fail(3259, DaoErrors.InvalidFieldType);
            }
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.FieldSizeNonLvType",
                $"Field.FieldSize of non-LV type {type} ({Column.Name}) on {(Recordset.IsMdb ? "MDB" : "ACCDB")} type {Recordset.RecordsetType} SELECT (not recorded)"));
        }
        if (Column.Origin == ColumnOrigin.BaseColumn
            && Column.SourceColumn is { } editSc
            && Recordset.FrameForSourceIfEditing(editSc.SourceIndex) is { } editFrame)
        {
            FieldResult buffered = editFrame.Read(editSc.Column);
            if (!buffered.Succeeded)
            {
                return CallResult.Fail(Failure.NotImplemented($"Field.FieldSize when edit buffer cannot be read: {buffered.Failure} {buffered.Detail}"));
            }
            return DaoLongValueChunks.FieldSizeFromBuffered(type, buffered.Value, Column.Name);
        }
        if (Recordset.IsAtEof || Recordset.IsAtBof)
        {
            return Fail(3021, DaoErrors.NoCurrentRecord);
        }
        if (Recordset.IsOnDeletedRow)
        {
            // q3-lv-deleted-accdb, q3-lv-deleted-mdb (calls 10-15): self-deleted dynaset row at depth 0 fails 3021
            // from DAO.Field without an IErrorInfo (whereas externally deleted fails 3167 via Cursor.Read below).
            if (Recordset.RecordsetType != 2)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.FieldSizeDeletedRow", $"Field.FieldSize of {Column.Name} on a deleted row of a type {Recordset.RecordsetType} SELECT (only dynaset is recorded)"));
            }
            if (Recordset.Database.Workspace.Transactions.Depth > 0)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.FieldSizeDeletedRowInTransaction",
                    $"Field.FieldSize of {Column.Name} on a deleted dynaset row inside a transaction (depth {Recordset.Database.Workspace.Transactions.Depth}; only depth 0 is recorded)"));
            }
            return Fail(3021, DaoErrors.NoCurrentRecord);
        }
        if (Recordset.IsOnAddedRow)
        {
            CallResult added = Recordset.ReadAddedRowField(_ordinal, fromCollect: false);
            try
            {
                if (added.Failure is { } addedFail)
                {
                    return CallResult.Fail(addedFail);
                }
                NativeVariant addedVal = added.HasScalar ? added.Scalar : *added.Value!.Pointer;
                return FieldSizeFromVariant(type, in addedVal);
            }
            finally
            {
                added.ReleaseUntaken();
                added.Value?.Dispose();
            }
        }
        if (Recordset.IsAppendOnly)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.QueryRecordsetAppendOnlyFieldSize", $"Field.FieldSize of {Column.Name} on a dbAppendOnly SELECT recordset (not recorded)"));
        }
        if (!Recordset.Cursor.Read(_ordinal, out NativeVariant value, out SqlFailure? failure))
        {
            if (failure!.IsNotModelled)
            {
                return CallResult.Fail(Failure.NotModelled(failure.NotModelled!, failure.Message));
            }
            if (failure.Number == 3167)
            {
                if (Recordset.RecordsetType != 2)
                {
                    return CallResult.Fail(Failure.NotModelled("NotModelled.FieldSizeDeletedRow", $"Field.FieldSize of {Column.Name} on a deleted row of a type {Recordset.RecordsetType} SELECT (only dynaset is recorded)"));
                }
                if (Recordset.Database.Workspace.Transactions.Depth > 0)
                {
                    return CallResult.Fail(Failure.NotModelled(
                        "NotModelled.FieldSizeDeletedRowInTransaction",
                        $"Field.FieldSize of {Column.Name} on a deleted dynaset row inside a transaction (depth {Recordset.Database.Workspace.Transactions.Depth}; only depth 0 is recorded)"));
                }
                return Fail(3167, DaoErrors.RecordDeleted);
            }
            if (failure.Number == 3021)
            {
                return Fail(3021, DaoErrors.NoCurrentRecord);
            }
            return CallResult.Fail(Failure.NotModelled("NotModelled.FieldSizeReadFailure", $"Field.FieldSize of {Column.Name} met Cursor.Read failure {failure.Number} (not recorded)"));
        }
        return FieldSizeFromVariant(type, in value);
    }

    private CallResult FieldSizeFromVariant(int type, in NativeVariant value) => (VarType)value.Vt switch
    {
        VarType.Null => Int32(0),
        VarType.Bstr when type == 12 => Int32(Bstrs.Chars(value.Pointer).Length * 2),
        VarType.Array | VarType.UI1 when type == 11 => OleFieldSize(value.Pointer),
        var other => CallResult.Fail(Failure.NotModelled("NotModelled.FieldSizeValue", $"Field.FieldSize of a {other} value of type {type} (not recorded)")),
    };

    private static CallResult OleFieldSize(nint array)
    {
        if (array == 0)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.FieldSizeValue", "Field.FieldSize of a null SAFEARRAY OLE value (not recorded)"));
        }
        (int Lower, int Count)[] shape = SafeArrays.Shape(array);
        return shape.Length == 1 && shape[0].Lower == 0
            ? Int32(shape[0].Count)
            : CallResult.Fail(Failure.NotModelled("NotModelled.FieldSizeValue", $"Field.FieldSize of a {shape.Length}D OLE SAFEARRAY (not recorded)"));
    }

    /// <summary>
    /// GetChunk(Offset, Bytes) (qualified.md R-STRING-1 STR-LV, round 63z8):
    /// <list type="bullet">
    /// <item>Argument count / Missing (0, 1, 3 args or DISP_E_PARAMNOTFOUND) fails 3001 from DAO.Field with an
    /// IErrorInfo ahead of Closed (3267) and non-LV (3259); non-coercible BSTR / Null fails 3421 from DAO.Field with an
    /// IErrorInfo ahead of Closed and non-LV; numeric R8/BSTR/I2/UI1/Bool/Empty coerce to I4 under SessionLocale.Lcid
    /// (R8 overflow failing 3001 with an IErrorInfo on direct dispatch) (r-q32-dao-select-lv/q3-lv-getchunk-args-accdb,
    /// q3-lv-getchunk-args-mdb).</item>
    /// <item>Closed recordset (cursors 2, 4, 8 across ACCDB and MDB): 3267 from DAO.Field without an IErrorInfo on every
    /// field type, winning over non-LV 3259 (r-q32-dao-select-lv/q3-lv-states-accdb, q3-lv-states-mdb).</item>
    /// <item>Non-LV base-column types {Long 4, Double 7, Binary 9, Text 10, Decimal 20} across ACCDB and MDB cursors
    /// 2, 4, 8: 3259 from DAO.Field without an IErrorInfo, winning over BOF/EOF/empty 3021 and deleted-row 3167
    /// (r-q32-dao-select-lv/q3-lv-nonlv-accdb, q3-lv-nonlv-mdb, q3-lv-states-accdb, q3-lv-states-mdb,
    /// q3-lv-deleted-accdb, q3-lv-deleted-mdb).</item>
    /// <item>BOF/EOF/empty on base-column Memo (12) or OLE (11) with non-negative arguments: 3021 from DAO.Field without
    /// an IErrorInfo (q3-lv-states-accdb, q3-lv-states-mdb). Deleted row on dynaset (2) at transaction depth 0 with
    /// non-negative arguments: 3167 from DAO.Field without an IErrorInfo (q3-lv-deleted-accdb, q3-lv-deleted-mdb).
    /// Deleted dynaset rows inside a transaction and negative arguments on BOF/EOF/empty/deleted rows are refused by
    /// name (<c>NotModelled.GetChunkDeletedRowInTransaction</c>, <c>NotModelled.GetChunkNegativeState</c>).</item>
    /// <item>Negative Offset or Bytes on a live current row of base-column Memo (12) or OLE (11) (including Null rows
    /// and coerced negatives like -1.5 or True): 3001 from DAO.Field without an IErrorInfo
    /// (r-q32-dao-select-lv/q3-lv-cursors-accdb, q3-lv-cursors-mdb, q3-lv-getchunk-args-accdb,
    /// q3-lv-getchunk-args-mdb).</item>
    /// <item>Memo (12) and OLE (11) across ACCDB and MDB cursors 2, 4, 8: VT_NULL when Null; Memo returns UTF-16
    /// code-unit slice ("" when Bytes == 0 or Offset &gt;= length); OLE returns 0-based VT_ARRAY|VT_UI1 slice, or a null
    /// SAFEARRAY VT_ARRAY|VT_UI1 when Bytes == 0 or Offset &gt;= length (r-q32-dao-select-lv/q3-lv-cursors-accdb,
    /// q3-lv-cursors-mdb, q5-route-saved-accdb, q5-route-saved-mdb, q5-route-querydef-accdb, q5-route-querydef-mdb).</item>
    /// </list>
    /// Unrecorded cursor types, non-base column origins, unrecorded argument VarTypes, unrecorded non-LV types outside
    /// {4, 7, 9, 10, 20}, negative args on BOF/EOF/empty/deleted states, non-dynaset or in-transaction deleted rows,
    /// and unrecorded Cursor.Read failures remain refused by name.
    /// </summary>
    private CallResult GetChunk(nint offsetArg, nint bytesArg)
    {
        if (offsetArg == 0 || bytesArg == 0)
        {
            return Fail(3001, DaoErrors.InvalidArgument, publishesErrorInfo: true);
        }
        if (!DaoLongValueChunks.TryParseChunkArg(this, SessionLocale.Lcid, 0, offsetArg, out int offset, out CallResult argError)
            || !DaoLongValueChunks.TryParseChunkArg(this, SessionLocale.Lcid, 1, bytesArg, out int bytes, out argError))
        {
            return argError;
        }
        if (Recordset.Closed)
        {
            return Recordset.RecordsetType is 2 or 4 or 8
                ? Fail(3267, DaoErrors.RecordsetFieldOnly)
                : CallResult.Fail(Failure.NotModelled("NotModelled.GetChunkClosed", $"Field.GetChunk after Close on type {Recordset.RecordsetType} SELECT (not recorded)"));
        }
        if (Recordset.TransactionRefusal("Field.GetChunk") is { } refused)
        {
            return refused;
        }
        if (Recordset.RecordsetType is not (2 or 4 or 8))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.GetChunkCursorType",
                $"Field.GetChunk on a type {Recordset.RecordsetType} SELECT recordset (only dynaset 2, snapshot 4 and forward-only 8 are recorded)"));
        }
        if (Recordset.Cursor.FieldType(_ordinal, out _) is not int type)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.GetChunkType", $"Field.GetChunk of the column {Column.Name}, whose type is not identified"));
        }
        if (Column.Origin != ColumnOrigin.BaseColumn)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.GetChunkColumnOrigin",
                $"Field.GetChunk of {Column.Origin} column {Column.Name} (only base columns are recorded)"));
        }
        if (type is not (12 or 11))
        {
            if (type is 4 or 7 or 9 or 10 or 20)
            {
                return Fail(3259, DaoErrors.InvalidFieldType);
            }
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.GetChunkNonLvType",
                $"Field.GetChunk of non-LV type {type} ({Column.Name}) on {(Recordset.IsMdb ? "MDB" : "ACCDB")} type {Recordset.RecordsetType} SELECT (not recorded)"));
        }
        if (Column.Origin == ColumnOrigin.BaseColumn
            && Column.SourceColumn is { } editSc
            && Recordset.FrameForSourceIfEditing(editSc.SourceIndex) is { } editFrame)
        {
            FieldResult buffered = editFrame.Read(editSc.Column);
            if (!buffered.Succeeded)
            {
                return CallResult.Fail(Failure.NotImplemented($"Field.GetChunk when edit buffer cannot be read: {buffered.Failure} {buffered.Detail}"));
            }
            return DaoLongValueChunks.GetChunkFromBuffered(type, buffered.Value, offset, bytes, Column.Name);
        }
        if (Recordset.IsAtEof || Recordset.IsAtBof)
        {
            if (offset < 0 || bytes < 0)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.GetChunkNegativeState",
                    "Field.GetChunk with a negative argument at BOF/EOF or on an empty recordset (precedence between 3001 and 3021 is not recorded)"));
            }
            return Fail(3021, DaoErrors.NoCurrentRecord);
        }
        if (Recordset.IsOnDeletedRow)
        {
            // q3-lv-deleted-accdb, q3-lv-deleted-mdb (calls 18-22): self-deleted dynaset row at depth 0 fails 3021
            // from DAO.Field without an IErrorInfo (whereas externally deleted fails 3167 via Cursor.Read below).
            if (Recordset.RecordsetType != 2)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.GetChunkDeletedRow", $"Field.GetChunk of {Column.Name} on a deleted row of a type {Recordset.RecordsetType} SELECT (only dynaset is recorded)"));
            }
            if (Recordset.Database.Workspace.Transactions.Depth > 0)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.GetChunkDeletedRowInTransaction",
                    $"Field.GetChunk of {Column.Name} on a deleted dynaset row inside a transaction (depth {Recordset.Database.Workspace.Transactions.Depth}; only depth 0 is recorded)"));
            }
            if (offset < 0 || bytes < 0)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.GetChunkNegativeState",
                    "Field.GetChunk with a negative argument on a self-deleted row (precedence between 3001 and 3021 is not recorded)"));
            }
            return Fail(3021, DaoErrors.NoCurrentRecord);
        }
        if (Recordset.IsOnAddedRow)
        {
            if (offset < 0 || bytes < 0)
            {
                return Fail(3001, DaoErrors.InvalidArgument);
            }
            CallResult added = Recordset.ReadAddedRowField(_ordinal, fromCollect: false);
            try
            {
                if (added.Failure is { } addedFail)
                {
                    return CallResult.Fail(addedFail);
                }
                NativeVariant addedVal = added.HasScalar ? added.Scalar : *added.Value!.Pointer;
                return GetChunkFromVariant(type, in addedVal, offset, bytes);
            }
            finally
            {
                added.ReleaseUntaken();
                added.Value?.Dispose();
            }
        }
        if (Recordset.IsAppendOnly)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.QueryRecordsetAppendOnlyGetChunk", $"Field.GetChunk of {Column.Name} on a dbAppendOnly SELECT recordset (not recorded)"));
        }
        if (!Recordset.Cursor.Read(_ordinal, out NativeVariant value, out SqlFailure? failure))
        {
            if (failure!.IsNotModelled)
            {
                return CallResult.Fail(Failure.NotModelled(failure.NotModelled!, failure.Message));
            }
            if (offset < 0 || bytes < 0)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.GetChunkNegativeState",
                    $"Field.GetChunk with a negative argument when Cursor.Read failed with {failure.Number} (precedence between 3001 and {failure.Number} is not recorded)"));
            }
            if (failure.Number == 3167)
            {
                if (Recordset.RecordsetType != 2)
                {
                    return CallResult.Fail(Failure.NotModelled("NotModelled.GetChunkDeletedRow", $"Field.GetChunk of {Column.Name} on a deleted row of a type {Recordset.RecordsetType} SELECT (only dynaset is recorded)"));
                }
                if (Recordset.Database.Workspace.Transactions.Depth > 0)
                {
                    return CallResult.Fail(Failure.NotModelled(
                        "NotModelled.GetChunkDeletedRowInTransaction",
                        $"Field.GetChunk of {Column.Name} on a deleted dynaset row inside a transaction (depth {Recordset.Database.Workspace.Transactions.Depth}; only depth 0 is recorded)"));
                }
                return Fail(3167, DaoErrors.RecordDeleted);
            }
            if (failure.Number == 3021)
            {
                return Fail(3021, DaoErrors.NoCurrentRecord);
            }
            return CallResult.Fail(Failure.NotModelled("NotModelled.GetChunkReadFailure", $"Field.GetChunk of {Column.Name} met Cursor.Read failure {failure.Number} (not recorded)"));
        }
        if (offset < 0 || bytes < 0)
        {
            return Fail(3001, DaoErrors.InvalidArgument);
        }
        return GetChunkFromVariant(type, in value, offset, bytes);
    }

    private CallResult GetChunkFromVariant(int type, in NativeVariant value, int offset, int bytes) => (VarType)value.Vt switch
    {
        VarType.Null => CallResult.OfScalar(VarType.Null, 0),
        VarType.Bstr when type == 12 => DaoLongValueChunks.MemoChunk(value.Pointer, offset, bytes),
        VarType.Array | VarType.UI1 when type == 11 => DaoLongValueChunks.OleChunk(value.Pointer, offset, bytes),
        var other => CallResult.Fail(Failure.NotModelled("NotModelled.GetChunkValue", $"Field.GetChunk of a {other} value of type {type} (not recorded)")),
    };

    private readonly SelectFieldsObject _fields;
    private readonly int _ordinal;
    private PropertiesObject? _properties;

    public SelectFieldObject(SelectFieldsObject fields, int ordinal) : base(Decl, Vtable, fields.Engine, "DAO.Field")
    {
        _fields = fields;
        _ordinal = ordinal;
        fields.AddRef();
    }

    private SelectRecordsetObject Recordset => _fields.Recordset;

    private ResultColumn Column => Recordset.Cursor.Columns[_ordinal];

    public override bool Invalid => Recordset.Closed;

    protected override OperationTable Table => Operations;

    protected override Failure? ArgumentCountFailure(MemberDecl member) =>
        member.Name == "GetChunk" ? InvalidArgumentCount() : null;

    /// <summary>
    /// By-reference scalar arguments (typed VT_BYREF|T and VT_BYREF|VT_VARIANT) behave as by-value for SELECT
    /// Field.GetChunk Offset (p0) and Bytes (p1) across ACCDB and MDB (r-q35-byref-args/dao-select-getchunk-accdb,
    /// dao-select-getchunk-mdb).
    /// </summary>
    protected override bool AdmitsByRefScalarArgument(MemberDecl member, int parameter, ReadOnlySpan<nint> args) =>
        member.Name == "GetChunk" && parameter is 0 or 1;

    /// <summary>
    /// Refuse unrecorded per-parameter source VarTypes on GetChunk before IDispatch coerces them to VT_I4
    /// (r-q32-dao-select-lv/q3-lv-getchunk-args-accdb, q3-lv-getchunk-args-mdb; ByRef:
    /// r-q35-byref-args/dao-select-getchunk-accdb, dao-select-getchunk-mdb).
    /// </summary>
    protected override Failure? ScalarArgumentRefusal(MemberDecl member, int parameter, VarType sourceType) =>
        member.Name == "GetChunk" && !DaoLongValueChunks.IsRecordedGetChunkArgType(parameter, sourceType)
            ? DaoLongValueChunks.UnrecordedGetChunkArgType(parameter, sourceType)
            : null;

    /// <summary>
    /// GetChunk's scalar parameters coerce to I4 under SessionLocale.Lcid ahead of Closed (3267) and non-LV (3259):
    /// Missing and Bytes (p1) DISP_E_OVERFLOW (4294967296.0, q3-lv-getchunk-args-accdb seq 29, -mdb seq 21) fail 3001
    /// from DAO.Field with an IErrorInfo and write *puArgErr; DISP_E_TYPEMISMATCH (Null, non-numeric BSTR, "") fails
    /// 3421 from DAO.Field with an IErrorInfo and writes *puArgErr (r-q32-dao-select-lv/q3-lv-getchunk-args-accdb,
    /// q3-lv-getchunk-args-mdb). Unrecorded Offset (p0) overflow and other HRESULTs are refused by name.
    /// </summary>
    protected override Failure? ArgumentConversionFailure(MemberDecl member, ArgumentConversion conversion) =>
        member.Name == "GetChunk"
            ? DaoLongValueChunks.GetChunkArgumentConversionFailure(this, conversion)
            : null;

    private static CallResult Live(ComObject self, Func<SelectFieldObject, CallResult> op)
    {
        var f = (SelectFieldObject)self;
        return f.Recordset.Closed ? f.Fail(3420, DaoErrors.ObjectInvalid)
            : f.Recordset.TransactionRefusal("Field") ?? op(f);
    }

    private bool IsStandaloneAllNullIIf =>
        Column.IsAllNullIIf
        && Recordset.Plan.Columns.Count == 1
        && Recordset.RecordsetType is 2 or 4 or 8;

    private bool IsMultiColDynasetAllNullIIf =>
        Column.IsAllNullIIf
        && Recordset.Plan.Columns.Count > 1
        && _ordinal > 0
        && Recordset.RecordsetType == 2;

    private CallResult FieldType()
    {
        if (IsStandaloneAllNullIIf)
        {
            // evidence/r-q120-dao-field-info-and-querydef-fields/field-info-expr-agg-join-{accdb,mdb}:
            // standalone constant-condition all-Null IIf(True, Null, Null) reports Type = 0, Size = 0, Attributes = 1 across 2/4/8.
            return Int16(0);
        }
        if (IsMultiColDynasetAllNullIIf)
        {
            // evidence/r-q120-dao-field-info-and-querydef-fields/field-info-expr-agg-join-{accdb,mdb}:
            // multi-column Dynaset constant-condition all-Null IIf reports Field.Type = 9 (Size = 0, Attributes = 1).
            return Int16(9);
        }
        return Recordset.Cursor.FieldType(_ordinal, out string? open) is int type
            ? Int16(type)
            : CallResult.Fail(Failure.NotModelled(open ?? "NotModelled.ExpressionFieldType", $"Field.Type of the column {Column.Name}"));
    }

    /// <summary>
    /// Size: reads <see cref="ResultColumn.Size"/> when Sql provides it (base columns, GROUP BY keys, aggregates,
    /// union columns, derived columns). For a precision-38 Numeric base column where Sql leaves Size null, serves 20
    /// across ACCDB and MDB dynaset (2), snapshot (4) and forward-only (8) (r-q32-dao-select-lv/q2-dec38-accdb-dynaset,
    /// q2-dec38-accdb-forward, q2-dec38-mdb-dynaset, q2-dec38-mdb-snapshot, q2-dec38-mdb-forward, q5-route-saved-accdb,
    /// q5-route-saved-mdb, q5-route-querydef-accdb, q5-route-querydef-mdb; r-wire/read-dao, r-wire/read-param,
    /// r-wire/read-sql call 90[1].2) and refuses unrecorded cursor
    /// types by name. For an <see cref="ColumnOrigin.Expression"/> column where Sql leaves Size null, serves the exact
    /// size recorded for each expression DAO type across r-def-cursor-dao/prov-alias-fields-metadata,
    /// query-field-metadata-expressions, recordset-field-properties, r-fix-cursor-dao/field-metadata-rw,
    /// r-expr-1b/meta-conversion-field-types, meta-memo-functions, meta-text-function-field-types, and
    /// r-def-expr-sql/str-memo-versus-text-expressions (3->2, 4->4, 5->8, 7->8, 8->8, 9->0, 10->0, 20->16).
    /// Any other origin or unrecorded type is refused by name.
    /// </summary>
    private CallResult Size()
    {
        if (IsStandaloneAllNullIIf || IsMultiColDynasetAllNullIIf)
        {
            return Int32(0);
        }
        if (Column.Size is int s)
        {
            return Int32(s);
        }
        if (Column.Origin == ColumnOrigin.BaseColumn
            && Column.SourceColumn?.Column is { TypeCode: NativeTypes.Numeric, CalculatedResultType: null } decCol
            && ColumnFacts.Size(decCol) is int decSize)
        {
            return Recordset.RecordsetType is 2 or 4 or 8
                ? Int32(decSize)
                : CallResult.Fail(Failure.NotModelled(
                    decCol.NumericPrecision == 38 ? "NotModelled.FieldSize.Decimal38CursorType" : "NotModelled.FieldSize.DecimalCursorType",
                    $"Field.Size of Decimal({decCol.NumericPrecision}) base column {Column.Name} on cursor type {Recordset.RecordsetType} (only dynaset 2, snapshot 4 and forward-only 8 are recorded)"));
        }
        if (Column.Origin == ColumnOrigin.BaseColumn
            && Column.SourceColumn?.Column is { TypeCode: NativeTypes.Complex, CalculatedResultType: null } complexCol
            && ColumnFacts.Size(complexCol) is int complexSize)
        {
            // BUG-HRV-092 (R-COMPLEX-1): complex / MVF / Attachment base columns (101 through 109) store a 4-byte 0x12 complex FK
            // matching TableDef / table-cursor ColumnFacts.Size (evidence/r-cplx-rebuild/read-cx-attach 5350cdaed9.a1 #18[2].2: 101->4;
            // evidence/r-cplx-rebuild/read-cx-types 2adde0682f.a1 #18[2].2: 102->4;
            // evidence/r-cplx-rebuild/read-cx-mv-text 833023e918.a1 #18[8].2: 109->4;
            // evidence/r-q63-ready-gate/complex-fields-and-column-history-accdb r-q63-ready-gate.complex-fields-and-column-history-accdb.a1 #53[2].2, #53[3].2: 4;
            // evidence/r-fix-cat-txn/create-cx-types-accdb d4240bae17.a1 #8, #46, #84, #122, #160, #198, #236, #274: 102 through 109 share 0x12 4-byte FK).
            if (Recordset.RecordsetType is not (2 or 4 or 8))
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.FieldSize.ComplexCursorType",
                    $"Field.Size of complex column {Column.Name} on cursor type {Recordset.RecordsetType} (only dynaset 2, snapshot 4 and forward-only 8 are recorded)"));
            }
            if (Recordset.Cursor.FieldType(_ordinal, out string? open) is not int complexType)
            {
                return CallResult.Fail(Failure.NotModelled(open ?? "NotModelled.FieldSize", $"Field.Size of complex column {Column.Name}, whose complex type is not identified"));
            }
            if (complexType is >= 101 and <= 109)
            {
                return Int32(complexSize);
            }
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.FieldSize.ComplexType",
                $"Field.Size of complex column {Column.Name} with unrecorded DAO type {complexType}"));
        }
        if (Column.Origin == ColumnOrigin.GroupKey
            && !Column.IsGroupExpressionKey
            && Column.SourceColumn?.Column is { TypeCode: NativeTypes.Numeric, CalculatedResultType: null, NumericPrecision: >= 1 and <= 28 } grpCol
            && ColumnFacts.Size(grpCol) is int grpDecSize)
        {
            // r-fix-expr-sql/eq-decimal-bigint-groups calls 40-54:
            // non-expression GROUP BY key over stored Decimal (1..28 -> 16) on ACCDB Snapshot (4).
            return !Recordset.IsMdb && Recordset.RecordsetType == 4
                ? Int32(grpDecSize)
                : CallResult.Fail(Failure.NotModelled(
                    "NotModelled.FieldSize.DecimalCursorType",
                    $"Field.Size of Decimal({grpCol.NumericPrecision}) GROUP BY column {Column.Name} on {(Recordset.IsMdb ? "MDB" : "ACCDB")} cursor type {Recordset.RecordsetType} (only ACCDB snapshot 4 is recorded)"));
        }
        if (Column.Origin == ColumnOrigin.Expression || (Column.Origin == ColumnOrigin.GroupKey && Column.IsGroupExpressionKey))
        {
            if (Recordset.Cursor.FieldType(_ordinal, out string? open) is not int type)
            {
                return CallResult.Fail(Failure.NotModelled(open ?? "NotModelled.FieldSize", $"Field.Size of the expression column {Column.Name}, whose type is not identified"));
            }
            return type switch
            {
                0 => Int32(0),
                3 => Int32(2),
                4 => Int32(4),
                5 or 7 or 8 or 16 => Int32(8),
                9 or 10 => Int32(0),
                15 or 20 => Int32(16),
                26 => Int32(42),
                _ => CallResult.Fail(Failure.NotModelled("NotModelled.FieldSize.ExpressionType", $"Field.Size of an expression column of DAO type {type} ({Column.Name}: not recorded)")),
            };
        }
        if (Column.Origin == ColumnOrigin.Union)
        {
            if (Recordset.Cursor.FieldType(_ordinal, out string? open) is not int unionType)
            {
                return CallResult.Fail(Failure.NotModelled(open ?? "NotModelled.FieldSize", $"Field.Size of the union column {Column.Name}, whose type is not identified"));
            }
            return unionType switch
            {
                1 or 2 => Int32(1),
                3 => Int32(2),
                4 or 6 => Int32(4),
                5 or 7 or 8 => Int32(8),
                // r-q74-lab-ready-gate BUG-HRV-017, r-q120-dao-field-info-and-querydef-fields/field-info-base-{accdb,mdb}:
                // UNION dbText (10) columns report Size = 255.
                10 => Int32(255),
                _ => CallResult.Fail(Failure.NotModelled("NotModelled.FieldSize", $"Field.Size of union column {Column.Name} of DAO type {unionType}")),
            };
        }
        return CallResult.Fail(Failure.NotModelled("NotModelled.FieldSize", $"Field.Size of the computed column {Column.Name}"));
    }

    private static CallResult Origin(string? value, string member, string column) => value is null
        ? CallResult.Fail(Failure.NotModelled("NotModelled.FieldSource", $"Field.{member} of the column {column} (r-sql-1/b-output-names)"))
        : Text(value);

    /// <summary>
    /// Resolves whether this column is data-updatable (shared by <see cref="DataUpdatable"/> and <see cref="Attributes"/>
    /// so dbUpdatableField cannot drift from DataUpdatable). Returns null on success with <paramref name="updatable"/>
    /// set, or the named refusal when no retained record decides it.
    /// </summary>
    private CallResult? TryDataUpdatable(out bool updatable)
    {
        updatable = false;
        if (Recordset.Database.InheritedWritable)
        {
            return DatabaseObject.InheritedWriteRefusal("SELECT Field.DataUpdatable");
        }
        if (Recordset.Database.ReadOnly
            || (Recordset.Options & 4) != 0
            || Recordset.Cursor.Kind is ResultKind.Snapshot or ResultKind.ForwardOnly)
        {
            updatable = false;
            return null;
        }
        if (Recordset.Cursor.FieldDataUpdatable(_ordinal, out string? open) is not bool result)
        {
            return CallResult.Fail(Failure.NotModelled(open ?? "NotModelled.FieldDataUpdatable", $"Field.DataUpdatable of the column {Column.Name}"));
        }
        updatable = result;
        return null;
    }

    /// <summary>
    /// DataUpdatable (R-CURSOR-1 CUR-PROV): False on a read-only database, Snapshot (4), or ForwardOnly (8); on a
    /// writable Dynaset, the SQL cursor's <see cref="SelectCursor.FieldDataUpdatable"/> (including AutoNumber and ACCDB
    /// calculated columns per <c>evidence/r-q120-dao-field-info-and-querydef-fields/*</c>), or named when unrecorded.
    /// </summary>
    private CallResult DataUpdatable() => TryDataUpdatable(out bool updatable) ?? Bool(updatable);

    /// <summary>
    /// Attributes (FieldAttributeEnum; R-CURSOR-1 CUR-PROV, <c>evidence/r-q120-dao-field-info-and-querydef-fields/*</c>):
    /// <list type="bullet">
    /// <item>BaseColumn, GroupKey, and DerivedColumn over a base column: <see cref="ColumnFacts.Attributes"/> (or
    /// calculated-column result-type fixed/variable bits) ORed with <c>dbUpdatableField</c> (32) when updatable.</item>
    /// <item>Expression, Aggregate, Union, and non-base DerivedColumn: <c>dbFixedField</c> (1) for fixed types
    /// {0, 1, 2, 3, 4, 5, 6, 7, 8, 20} and <c>NullAtOpen</c> Binary (9); <c>dbVariableField</c> (2) for bound Binary (9)
    /// and variable types {10, 11, 12, 15, 16, 26}.</item>
    /// </list>
    /// </summary>
    private CallResult Attributes()
    {
        switch (Column.Origin)
        {
            case ColumnOrigin.BaseColumn or ColumnOrigin.GroupKey or ColumnOrigin.DerivedColumn when Column.UnderlyingSourceColumn() is { } sc:
                {
                    if (TryDataUpdatable(out bool updatable) is { } refused)
                    {
                        return refused;
                    }
                    if (sc.Column.CalculatedResultType is byte calcType)
                    {
                        return Int32(QueryFieldObject.CalculatedFieldAttributes(calcType, updatable));
                    }
                    return ColumnFacts.Attributes(sc.Column, updatable) is int attributes
                        ? Int32(attributes)
                        : CallResult.Fail(Failure.NotModelled("NotModelled.FieldAttributes", $"Field.Attributes of the column {Column.Name} (auto-GUID or hyperlink: not recorded)"));
                }
            case ColumnOrigin.DerivedColumn:
                {
                    if (Recordset.Cursor.FieldType(_ordinal, out string? open) is not int type)
                    {
                        return CallResult.Fail(Failure.NotModelled(open ?? "NotModelled.FieldAttributes.FieldType", $"Field.Attributes of the derived column {Column.Name}, whose type is not identified"));
                    }
                    return type == 4
                        ? Int32(1)
                        : CallResult.Fail(Failure.NotModelled("NotModelled.FieldAttributes.ColumnOrigin", $"Field.Attributes of a derived column of DAO type {type} ({Column.Name}: not recorded)"));
                }
            case ColumnOrigin.Expression:
            case ColumnOrigin.GroupKey when Column.IsGroupExpressionKey:
                {
                    if (IsStandaloneAllNullIIf || IsMultiColDynasetAllNullIIf)
                    {
                        return Int32(1);
                    }
                    if (Recordset.Cursor.FieldType(_ordinal, out string? open) is not int type)
                    {
                        return CallResult.Fail(Failure.NotModelled(open ?? "NotModelled.FieldAttributes.FieldType", $"Field.Attributes of the expression column {Column.Name}, whose type is not identified"));
                    }
                    return type switch
                    {
                        0 or 3 or 4 or 5 or 7 or 8 or 20 => Int32(1),
                        // r-def-cursor-dao/query-field-metadata-expressions (7a9ed77bec.a1 call 173),
                        // r-q120-dao-field-info-and-querydef-fields/field-info-expr-agg-join-{accdb,mdb}:
                        // Null-literal/operator expression (TypeRule == NullAtOpen, Field.Type 9) has Attributes = 1 (dbFixedField).
                        9 when Column.TypeRule == ColumnTypeRule.NullAtOpen => Int32(1),
                        // r-q104-ready-gate/dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb,
                        // r-q120-dao-field-info-and-querydef-fields/field-info-base-{accdb,mdb}, field-info-expr-agg-join-{accdb,mdb}:
                        // bound Binary (0xFF literal or IIf over Binary/OLE) and GUID/Text/BigInt/DateTime2 report Attributes = 2.
                        9 when Column.TypeRule == ColumnTypeRule.Bound => Int32(2),
                        10 or 15 or 16 or 26 => Int32(2),
                        _ => CallResult.Fail(Failure.NotModelled("NotModelled.FieldAttributes.ExpressionType", $"Field.Attributes of an expression column of DAO type {type} ({Column.Name}: not recorded)")),
                    };
                }
            case ColumnOrigin.Aggregate:
                {
                    if (Recordset.Cursor.FieldType(_ordinal, out string? open) is not int type)
                    {
                        return CallResult.Fail(Failure.NotModelled(open ?? "NotModelled.FieldAttributes.FieldType", $"Field.Attributes of the aggregate column {Column.Name}, whose type is not identified"));
                    }
                    return type switch
                    {
                        3 or 4 or 5 or 6 or 7 or 8 or 20 => Int32(1),
                        10 or 16 or 26 => Int32(2),
                        _ => CallResult.Fail(Failure.NotModelled("NotModelled.FieldAttributes.AggregateType", $"Field.Attributes of an aggregate column of DAO type {type} ({Column.Name}: not recorded)")),
                    };
                }
            case ColumnOrigin.Union:
                {
                    if (Recordset.Cursor.FieldType(_ordinal, out string? open) is not int type)
                    {
                        return CallResult.Fail(Failure.NotModelled(open ?? "NotModelled.FieldAttributes.FieldType", $"Field.Attributes of the union column {Column.Name}, whose type is not identified"));
                    }
                    return type switch
                    {
                        1 or 2 or 3 or 4 or 5 or 6 or 7 or 8 or 20 => Int32(1),
                        10 => Int32(2),
                        _ => CallResult.Fail(Failure.NotModelled("NotModelled.FieldAttributes.UnionType", $"Field.Attributes of a union column of DAO type {type} ({Column.Name}: not recorded)")),
                    };
                }
            case ColumnOrigin.Parameter when Recordset.Cursor.FieldType(_ordinal, out _) == 16 && Recordset.RecordsetType == 4:
                // evidence/r-q47-bigint-expr-edges/bi-params-dao-querydef-accdb (20a9cbf2ff.a2 calls 55[2].3, 71[2].3,
                // 87[2].3, 103[2].3, 119[2].3, 135[2].3): projected BigInt parameter (Field.Type=16) on Snapshot has Attributes = 2.
                return Int32(2);
            default:
                return CallResult.Fail(Failure.NotModelled("NotModelled.FieldAttributes.ColumnOrigin", $"Field.Attributes of a {Column.Origin} column ({Column.Name}: not recorded)"));
        }
    }

    /// <summary>
    /// Required (R-CURSOR-1 CUR-PROV; <c>evidence/r-q120-dao-field-info-and-querydef-fields/*</c>):
    /// False for expressions, aggregates, union columns, and non-base derived columns; for a BaseColumn, GroupKey, or
    /// base-backed DerivedColumn, reads the base column's stored Required property through the catalog's property blob.
    /// </summary>
    private CallResult Required()
    {
        if (Column.UnderlyingSourceColumn() is { } sc)
        {
            if (!Recordset.TryTableBlob(sc.TableName, out PropertyBlob? blob, out string? blobFailure))
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.FieldRequired.PropertyBlob", $"Field.Required of {Column.Name} when table {sc.TableName}'s property blob cannot be read: {blobFailure}"));
            }
            return ColumnFacts.Stored(blob, sc.Column, "Required", Bool(false));
        }
        return Column.Origin is ColumnOrigin.Expression or ColumnOrigin.Aggregate or ColumnOrigin.Union or ColumnOrigin.DerivedColumn
            ? Bool(false)
            : CallResult.Fail(Failure.NotModelled("NotModelled.FieldRequired.ColumnOrigin", $"Field.Required of a {Column.Origin} column ({Column.Name}: not recorded)"));
    }

    /// <summary>
    /// Properties (R-DAO-1 DAO-PROP; r-def-cursor-dao/recordset-field-properties, r-fix-cursor-dao/field-metadata-rw,
    /// r-q120-dao-field-info-and-querydef-fields/field-properties-{accdb,mdb}, field-info-calculated-accdb):
    /// the 24 built-in properties in ACE's TableDef/Recordset field order (plus stored properties such as
    /// <c>ResultType</c> on ACCDB calculated columns) across Dynaset (2), Snapshot (4), and ForwardOnly (8), ACCDB and
    /// Jet 4 MDB, writable and read-only.
    /// </summary>
    private CallResult PropertiesCollection()
    {
        if (Recordset.RecordsetType is not (2 or 4 or 8))
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.FieldProperties.CursorType", $"Field.Properties on a type {Recordset.RecordsetType} query recordset (only dynaset, snapshot and forward-only are recorded)"));
        }
        bool isRecordedOrigin = Column.Origin is ColumnOrigin.BaseColumn or ColumnOrigin.GroupKey
            or ColumnOrigin.Expression or ColumnOrigin.Aggregate or ColumnOrigin.Union
            // r-sql-1/eq-cross-type call 48: Snapshot SELECT DISTINCT over derived UNION (SourceTable/SourceField = "").
            || (Recordset.RecordsetType == 4 && Column.Origin == ColumnOrigin.DerivedColumn
                && Column.SourceTable == "" && Column.SourceField == "");
        if (!isRecordedOrigin)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.FieldProperties.ColumnOrigin", $"Field.Properties of a {Column.Origin} column ({Column.Name}: not recorded)"));
        }
        if (Recordset.Cursor.FieldType(_ordinal, out string? typeOpen) is not int fieldType)
        {
            return CallResult.Fail(Failure.NotModelled(typeOpen ?? "NotModelled.FieldProperties.FieldType", $"Field.Properties of the column {Column.Name}, whose type is not identified"));
        }
        PropertyMap? calculatedStoredMap = null;
        if (Column.UnderlyingSourceColumn() is { } sc)
        {
            if (sc.Column.CalculatedResultType is not null)
            {
                // evidence/r-q120-dao-field-info-and-querydef-fields/field-info-calculated-accdb call 124:
                // ACCDB writable Dynaset calculated Text column (C_text) exposes 25 properties (24 built-ins + ResultType).
                if (Recordset.IsMdb || Recordset.RecordsetType != 2 || Recordset.Database.ReadOnly || fieldType != 10)
                {
                    return CallResult.Fail(Failure.NotModelled(
                        "NotModelled.FieldProperties.CalculatedColumn",
                        $"Field.Properties of calculated column {Column.Name} (type {fieldType}) on {(Recordset.IsMdb ? "MDB" : "ACCDB")} type {Recordset.RecordsetType} (not recorded)"));
                }
                if (!Recordset.TryTableBlob(sc.TableName, out PropertyBlob? calcBlob, out string? calcBlobFailure))
                {
                    return CallResult.Fail(Failure.NotModelled("NotModelled.FieldProperties.PropertyBlob", $"Field.Properties of {Column.Name} when table {sc.TableName}'s property blob cannot be read: {calcBlobFailure}"));
                }
                calculatedStoredMap = calcBlob?.Map(PropertySectionKind.ColumnValues, sc.Column.Name);
            }
            else
            {
                bool allowDefaultRequiredFalse = Recordset.RecordsetType == 4 && Column.Origin == ColumnOrigin.BaseColumn;
                if (HasStoredColumnProperties(sc.TableName, sc.Column.Name, allowDefaultRequiredFalse) is { } refused)
                {
                    return refused;
                }
            }
        }
        else if (Column.Origin == ColumnOrigin.Expression
            && Column.SourceTable is { Length: > 0 } st
            && Column.SourceField is { Length: > 0 } sf
            && HasStoredColumnProperties(st, sf) is { } refused)
        {
            return refused;
        }
        PropertySpec[] builtIns = BuildPropertySpecs((short)fieldType);
        PropertySpec[] specs = BuiltInProperties.With(builtIns, calculatedStoredMap);
        if (calculatedStoredMap is not null
            && specs.Skip(builtIns.Length).Any(static s => !string.Equals(s.Name, "ResultType", StringComparison.OrdinalIgnoreCase)))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.FieldProperties.CalculatedColumn",
                $"Field.Properties of calculated column {Column.Name} with extra stored column properties (not recorded)"));
        }
        return PropertiesObject.CachedResult(
            ref _properties,
            () => new PropertiesObject(this, specs, holdsOwner: true, onOwnerReleased: ClearPropertiesCache));
    }

    private void ClearPropertiesCache(PropertiesObject properties)
    {
        if (ReferenceEquals(_properties, properties))
        {
            _properties = null;
        }
    }

    private CallResult? HasStoredColumnProperties(string tableName, string columnName, bool allowDefaultRequiredFalse = false)
    {
        if (!Recordset.TryTableBlob(tableName, out PropertyBlob? blob, out string? blobFailure))
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.FieldProperties.PropertyBlob", $"Field.Properties of {Column.Name} when table {tableName}'s property blob cannot be read: {blobFailure}"));
        }
        if (blob?.Map(PropertySectionKind.ColumnValues, columnName) is { Properties.Count: > 0 } map)
        {
            // evidence/r-par-1/create-fold 5441f0887c.a1 calls 612-614, 825[2]:
            // TableDef.Fields.Append writes default built-in Required=False into LvProp ColumnValues;
            // on an ACCDB snapshot base column with no other stored column properties, Field.Properties
            // exposes only the built-in property set (Precision/Scale, DecimalPlaces -> 3270).
            // Direct Field.* getters (DirectUnsetColumnProperty) pass allowDefaultRequiredFalse: false and stay refused.
            bool onlyDefaultRequiredFalse = allowDefaultRequiredFalse
                && map.Properties.All(static p =>
                    string.Equals(p.Name, "Required", StringComparison.OrdinalIgnoreCase)
                    && p.NativeType == NativeTypes.Boolean
                    && p.Payload.Length == 1
                    && p.Payload[0] == 0x00);
            if (!onlyDefaultRequiredFalse)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.FieldProperties.StoredColumnProperties", $"Field.Properties of query column {Column.Name} whose source column {tableName}.{columnName} has stored column properties (not recorded)"));
            }
        }
        return null;
    }

    private int? PropertyCollatingOrder(short fieldType)
    {
        if (fieldType == 20)
        {
            return null;
        }
        if (Column.SourceColumn is { } sc)
        {
            return ColumnFacts.TryCollatingOrder(sc.Column, out int co) ? co : null;
        }
        TextSortOrder dbSort = Recordset.Database.Header.SortOrder;
        return dbSort.Reserved == 0 && dbSort != NewDatabaseRequest.UnsupportedLang9999Sort
            ? dbSort.Identifier
            : null;
    }

    private static PropertySpec[] BuildPropertySpecs(short fieldType)
    {
        const short Boolean = 1, Integer = 3, Long = 4, Memo = 12;
        return
        [
            PropertySpec.BuiltIn("Value", fieldType),
            PropertySpec.BuiltIn("Attributes", Long),
            PropertySpec.BuiltIn("CollatingOrder", Integer, owner => Live(owner, f => f.PropertyCollatingOrder(fieldType) is int co
                ? Int32(co)
                : CallResult.Fail(Failure.NotModelled("NotModelled.FieldProperties.CollatingOrder", $"Field.Properties(\"CollatingOrder\") of {f.Column.Name} (DAO type {fieldType}: not recorded)")))),
            PropertySpec.BuiltIn("Type", Integer),
            PropertySpec.BuiltIn("Name", Memo),
            PropertySpec.BuiltIn("OrdinalPosition", Integer),
            PropertySpec.BuiltIn("Size", Long),
            PropertySpec.BuiltIn("SourceField", Memo),
            PropertySpec.BuiltIn("SourceTable", Memo),
            PropertySpec.BuiltIn("ValidateOnSet", Boolean, owner => Live(owner, f => f.GetValidateOnSet())),
            PropertySpec.BuiltIn("DataUpdatable", Boolean),
            PropertySpec.BuiltIn("ForeignName", Memo, owner => Live(owner, f => f.Fail(3219, DaoErrors.InvalidOperation))),
            PropertySpec.BuiltIn("DefaultValue", Memo, owner => Live(owner, f => f.DirectColumnProperty("DefaultValue", Text("")))),
            PropertySpec.BuiltIn("ValidationRule", Memo, owner => Live(owner, f => f.DirectColumnProperty("ValidationRule", Text(""), allowStored: false))),
            PropertySpec.BuiltIn("ValidationText", Memo, owner => Live(owner, f => f.DirectColumnProperty("ValidationText", Text(""), allowStored: false))),
            PropertySpec.BuiltIn("Required", Boolean),
            PropertySpec.BuiltIn("AllowZeroLength", Boolean, owner => Live(owner, f => f.DirectColumnProperty("AllowZeroLength", Bool(false)))),
            PropertySpec.BuiltIn("AppendOnly", Boolean, owner => Live(owner, f => f.PropertyAppendOnly(fieldType))),
            PropertySpec.BuiltIn("Expression", Memo, owner => Live(owner, f => f.DirectColumnProperty("Expression", Text("")))),
            PropertySpec.BuiltIn("FieldSize", Long),
            PropertySpec.BuiltIn("OriginalValue", Long, owner => Live(owner, f => f.Fail(3251, DaoErrors.NotSupportedForType))),
            PropertySpec.BuiltIn("VisibleValue", Long, owner => Live(owner, f => f.Fail(3251, DaoErrors.NotSupportedForType))),
            PropertySpec.BuiltIn("Precision", fieldType, owner => Live(owner, f => f.PropertyPrecision(fieldType))),
            PropertySpec.BuiltIn("Scale", fieldType, owner => Live(owner, f => f.PropertyScale(fieldType))),
        ];
    }

    /// <summary>
    /// Built-in <c>Precision</c> property on a SELECT query field:
    /// <list type="bullet">
    /// <item>Ungrouped aggregate snapshot (<c>!HasGroupBy</c>, <see cref="ColumnOrigin.Aggregate"/>): fails 3021
    /// (<c>"No current record."</c>, source <c>DAO.Field</c>, no IErrorInfo) across ACCDB and Jet 4 MDB
    /// (<c>evidence/r-q53-conv-abspos-subq-loc/groupby-expr-decagg-dao-accdb</c> and
    /// <c>evidence/r-q53-conv-abspos-subq-loc/groupby-expr-decagg-dao-mdb</c> calls 94, 136, 150).</item>
    /// <item>Grouped Decimal aggregate snapshot (<c>HasGroupBy</c>, <c>Type == 20</c>, <c>DECIMAL(18,4)</c> source):
    /// <c>SUM</c>/<c>AVG</c> return <c>VT_I2 28</c>, <c>MIN</c>/<c>MAX</c> return <c>VT_I2 18</c>
    /// (<c>groupby-expr-decagg-dao-accdb</c>, <c>groupby-expr-decagg-dao-mdb</c> calls 108, 122).</item>
    /// <item>Long (4) and Text (10) with collating order 1033 (base, group key, single-column expression, scalar subquery):
    /// <c>VT_I2 1033</c> (<c>r-sql-1/sub-scalar</c> calls 8, 18, 48; <c>groupby-expr-decagg-dao-accdb</c>,
    /// <c>groupby-expr-decagg-dao-mdb</c> calls 108[0], 122[0]; <c>r-def-cursor-dao/recordset-field-properties</c>).</item>
    /// </list>
    /// </summary>
    private CallResult AppendOnly()
    {
        if (Column.SourceColumn is { } sc && sc.Column.CalculatedResultType is not null)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.FieldProperties.CalculatedColumn",
                $"Field.AppendOnly of the calculated column {Column.Name} (not recorded)"));
        }
        if (Recordset.Cursor.FieldType(_ordinal, out string? typeOpen) is not int fieldType)
        {
            return CallResult.Fail(Failure.NotModelled(
                typeOpen ?? "NotModelled.FieldProperties.FieldType",
                $"Field.AppendOnly of the column {Column.Name}, whose type is not identified"));
        }
        if (fieldType == 12)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.FieldProperties.AppendOnly",
                $"Field.AppendOnly of Memo column {Column.Name} (not recorded)"));
        }
        return DirectColumnProperty("AppendOnly", Bool(false));
    }

    private CallResult GetValidateOnSet()
    {
        if (Column.Origin == ColumnOrigin.BaseColumn && Column.SourceColumn is { } sc
            && Recordset.FrameIfMadeForSource(sc.SourceIndex) is { } frame)
        {
            return Bool(frame.ValidateOnSet(sc.Column));
        }
        return Bool(false);
    }

    private CallResult SetValidateOnSet(nint value)
    {
        if (Column.Origin != ColumnOrigin.BaseColumn || Column.SourceColumn is not { } sc
            || !(Recordset.IsSingleTableRowSelect && sc.SourceIndex == 0))
        {
            return (Recordset.Options & 4) != 0 || Recordset.Database.ReadOnly
                ? CallResult.Fail(Failure.NotModelled("NotModelled.Edit.ReadOnlyValidateOnSet", "ValidateOnSet put on a read-only SELECT recordset (not recorded)"))
                : CallResult.Fail(Failure.NotModelled("NotModelled.QueryFieldValidateOnSetColumnOrigin", $"Field.ValidateOnSet put on {Column.Origin} column {Column.Name} of a SELECT recordset (not recorded)"));
        }
        if (Recordset.EditFrameForSource("Field.ValidateOnSet", sc.SourceIndex, out CallResult refused) is not { } frame)
        {
            return (Recordset.Options & 4) != 0 || Recordset.Database.ReadOnly
                ? CallResult.Fail(Failure.NotModelled("NotModelled.Edit.ReadOnlyValidateOnSet", "ValidateOnSet put on a dbReadOnly SELECT recordset (not recorded)"))
                : refused;
        }
        frame.SetValidateOnSet(sc.Column, Args.Bool(value, omitted: false) ?? false);
        return CallResult.Nothing;
    }

    private CallResult PropertyAppendOnly(short fieldType)
    {
        if (fieldType != 12)
        {
            return Bool(false);
        }
        // evidence/r-q120-dao-field-info-and-querydef-fields/field-properties-{accdb,mdb}:
        // non-AppendOnly Memo base column Field.Properties("AppendOnly") returns False across cursors 2, 4, 8.
        if (Column.UnderlyingSourceColumn() is { } sc
            && Recordset.TryTableBlob(sc.TableName, out PropertyBlob? blob, out _)
            && !ColumnFacts.IsAppendOnly(blob, sc.Column))
        {
            return Bool(false);
        }
        return CallResult.Fail(Failure.NotModelled(
            "NotModelled.FieldProperties.AppendOnly",
            $"Field.Properties(\"AppendOnly\") of Memo query column {Column.Name} (not recorded)"));
    }

    private CallResult DirectColumnProperty(string member, CallResult unset, bool allowStored = true)
    {
        if (Column.UnderlyingSourceColumn() is { } sc)
        {
            if (!Recordset.TryTableBlob(sc.TableName, out PropertyBlob? blob, out string? blobFailure))
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.FieldProperties.PropertyBlob",
                    $"Field.{member} of {Column.Name} when table {sc.TableName}'s property blob cannot be read: {blobFailure}"));
            }
            if (!allowStored
                && blob?.Map(PropertySectionKind.ColumnValues, sc.Column.Name)?.Properties
                    .Any(p => string.Equals(p.Name, member, StringComparison.OrdinalIgnoreCase)) == true)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.FieldProperties.StoredColumnProperties",
                    $"Field.{member} of query column {Column.Name} whose source column {sc.TableName}.{sc.Column.Name} stores {member} (not recorded)"));
            }
            return ColumnFacts.Stored(blob, sc.Column, member, unset);
        }
        return unset;
    }

    private CallResult DirectCollatingOrder()
    {
        if (Recordset.Cursor.FieldType(_ordinal, out _) == 20)
        {
            // r-fix-cursor-dao/field-metadata-rw (calls 24[1].9 A2 = N * 1.5, 24[12].9 A13 = 7.5):
            // Decimal (DAO type 20) expression columns return CollatingOrder = 28.
            if (Column.Origin == ColumnOrigin.Expression)
            {
                return Int32(28);
            }
            if (Column.Origin == ColumnOrigin.BaseColumn && Column.SourceColumn is { } decSc && decSc.Column.CalculatedResultType is null)
            {
                return Int32(ColumnFacts.CollatingOrder(decSc.Column));
            }
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.FieldProperties.CollatingOrder",
                $"Field.CollatingOrder of Decimal {Column.Origin} column {Column.Name} (not recorded)"));
        }
        if (Column.SourceColumn is { } sc)
        {
            return ColumnFacts.TryCollatingOrder(sc.Column, out int co)
                ? Int32(co)
                : CallResult.Fail(Failure.NotModelled(
                    "NotModelled.FieldCollatingOrder",
                    $"Field.CollatingOrder of column '{sc.Column.Name}' with sort TypeInfo 0x{sc.Column.TypeInfo:X8} (sort order is not recorded)"));
        }
        TextSortOrder dbSort = Recordset.Database.Header.SortOrder;
        if (dbSort.Reserved == 0 && dbSort != NewDatabaseRequest.UnsupportedLang9999Sort)
        {
            return Int32(dbSort.Identifier);
        }
        return CallResult.Fail(Failure.NotModelled(
            "NotModelled.FieldCollatingOrder",
            $"Field.CollatingOrder of {Column.Name} with sort order {dbSort} (not recorded)"));
    }

    private CallResult DirectPrecision()
    {
        if (Column.SourceColumn?.Column.CalculatedResultType is not null)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.FieldProperties.CalculatedColumn", $"Field.Precision of calculated column {Column.Name} (not recorded)"));
        }
        return Recordset.Cursor.FieldType(_ordinal, out string? open) is int type
            ? PropertyPrecision((short)type)
            : CallResult.Fail(Failure.NotModelled(open ?? "NotModelled.FieldProperties.Precision", $"Field.Precision of {Column.Name} (type not identified)"));
    }

    private CallResult DirectScale()
    {
        if (Column.SourceColumn?.Column.CalculatedResultType is not null)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.FieldProperties.CalculatedColumn", $"Field.Scale of calculated column {Column.Name} (not recorded)"));
        }
        return Recordset.Cursor.FieldType(_ordinal, out string? open) is int type
            ? PropertyScale((short)type)
            : CallResult.Fail(Failure.NotModelled(open ?? "NotModelled.FieldProperties.Scale", $"Field.Scale of {Column.Name} (type not identified)"));
    }

    private CallResult PropertyPrecision(short fieldType)
    {
        if (Recordset.FromTempQueryDef)
        {
            // evidence/r-sql-1/agg-arg-kinds call 63 (akqrs, ungrouped aggregate) and
            // evidence/r-sql-1/b-routes call 22 (rtrs, grouped LEFT JOIN GroupKey + Aggregate):
            // on a non-crosstab ACCDB snapshot opened from a temporary QueryDef, Field.Properties("Precision").Value
            // fails DAO 3078 naming '#Temporary QueryDef#' from DAO.Field without IErrorInfo.
            if (!Recordset.IsMdb
                && Recordset.RecordsetType == 4
                && !Recordset.Plan.IsCrosstab
                && (Recordset.HasGroupBy || Column.Origin == ColumnOrigin.Aggregate))
            {
                return Fail(3078, SqlMessages.NoInputTable("#Temporary QueryDef#"));
            }
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.FieldProperties.TempQueryDefPrecisionScale",
                $"Field.Properties(\"Precision\") on a temporary QueryDef {(Recordset.IsMdb ? "MDB" : "ACCDB")} type {Recordset.RecordsetType} column {Column.Name} (not recorded)"));
        }
        if (Column.IsCrosstabPivot && Recordset.RecordsetType == 4)
        {
            if (!Recordset.HasFixedCrosstabPivotIn)
            {
                // r-sql-1/b-in-contexts call 38 (in4): dynamic PIVOT columns (no fixed IN list) fail DAO 3018
                // ("Could not find field.") from DAO.Field without IErrorInfo on Precision.Value.
                return Fail(3018, "Could not find field.");
            }
            // r-sql-1/b-in-contexts call 28 (in3): fixed PIVOT IN(...) columns report Precision=1033 (non-Decimal).
            if (fieldType != 20 && PropertyCollatingOrder(fieldType) == 1033)
            {
                return Int16(1033);
            }
        }
        if (Column.SourceColumn is { Column.CalculatedResultType: not null } calcSc
            && !Recordset.IsMdb
            && Recordset.RecordsetType == 2
            && !Recordset.Database.ReadOnly
            && fieldType == 10
            && (ushort)calcSc.Column.TypeInfo == 0)
        {
            // evidence/r-q120-dao-field-info-and-querydef-fields/field-info-calculated-accdb call 124[22]:
            // ACCDB writable Dynaset calculated Text column with neutral TypeInfo (0) reports Precision = VT_I2 0.
            return Int16(0);
        }
        if (!Recordset.HasGroupBy && Column.Origin == ColumnOrigin.Aggregate && !Recordset.Plan.IsSoleUnfilteredSingleTableCount)
        {
            if (Recordset.RecordsetType is 2 or 4 or 8)
            {
                return Fail(3021, DaoErrors.NoCurrentRecord);
            }
            return CallResult.Fail(Failure.NotModelled("NotModelled.FieldProperties.Precision", $"Field.Properties(\"Precision\") of ungrouped aggregate {Column.Name} on type {Recordset.RecordsetType} SELECT (not recorded)"));
        }
        if (fieldType == 20
            && Recordset.RecordsetType == 4
            && Recordset.HasGroupBy
            && Column.Origin == ColumnOrigin.Aggregate
            && Column.AggregateColumn is { TypeCode: NativeTypes.Numeric, CalculatedResultType: null } decCol)
        {
            return Column.Aggregate switch
            {
                ResultAggregateKind.Sum or ResultAggregateKind.Avg => Int16(28),
                ResultAggregateKind.Min or ResultAggregateKind.Max => Int16(decCol.NumericPrecision),
                _ => CallResult.Fail(Failure.NotModelled("NotModelled.FieldProperties.Precision", $"Field.Properties(\"Precision\") of grouped {Column.Aggregate} Decimal column {Column.Name} (not recorded)")),
            };
        }
        if (fieldType == 20
            && Recordset.RecordsetType == 4
            && (Column.Origin == ColumnOrigin.Union || (Column.Origin == ColumnOrigin.GroupKey && !Column.IsGroupExpressionKey))
            && Column.DecimalPrecision is byte decPrec)
        {
            // r-fix-expr-sql/union-types-decimal calls 34, 49, 64, 79 & r-fix-expr-sql/eq-decimal-bigint-groups call 103:
            // Decimal UNION and GROUP BY over derived Decimal UNION report Precision (22).
            return Int16(decPrec);
        }
        if (fieldType == 20
            && (Column.Origin == ColumnOrigin.BaseColumn || (Column.Origin == ColumnOrigin.GroupKey && Recordset.RecordsetType == 4))
            && Column.SourceColumn?.Column is { TypeCode: NativeTypes.Numeric, CalculatedResultType: null } baseDecCol)
        {
            // r-fix-expr-sql/eq-decimal-bigint-groups call 49: snapshot GroupKey over stored Decimal(18,4) reports Precision=18.
            return Int16(baseDecCol.NumericPrecision);
        }
        // evidence/r-q54-excl-ddl-ix-cmd/field-meta-and-lockwait-accdb, -mdb:
        // Precision is VT_I2 1033 on every non-Decimal type with General (1033) collating order.
        if (fieldType != 20 && PropertyCollatingOrder(fieldType) == 1033)
        {
            return Int16(1033);
        }
        return CallResult.Fail(Failure.NotModelled("NotModelled.FieldProperties.Precision", $"Field.Properties(\"Precision\") of {Column.Name} (DAO type {fieldType}: not recorded)"));
    }

    private CallResult PropertyScale(short fieldType)
    {
        if (Recordset.FromTempQueryDef)
        {
            // evidence/r-sql-1/agg-arg-kinds call 63 (akqrs, ungrouped aggregate) and
            // evidence/r-sql-1/b-routes call 22 (rtrs, grouped LEFT JOIN GroupKey + Aggregate):
            // on a non-crosstab ACCDB snapshot opened from a temporary QueryDef, Field.Properties("Scale").Value
            // fails DAO 3078 naming '#Temporary QueryDef#' from DAO.Field without IErrorInfo.
            if (!Recordset.IsMdb
                && Recordset.RecordsetType == 4
                && !Recordset.Plan.IsCrosstab
                && (Recordset.HasGroupBy || Column.Origin == ColumnOrigin.Aggregate))
            {
                return Fail(3078, SqlMessages.NoInputTable("#Temporary QueryDef#"));
            }
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.FieldProperties.TempQueryDefPrecisionScale",
                $"Field.Properties(\"Scale\") on a temporary QueryDef {(Recordset.IsMdb ? "MDB" : "ACCDB")} type {Recordset.RecordsetType} column {Column.Name} (not recorded)"));
        }
        if (Column.IsCrosstabPivot && Recordset.RecordsetType == 4)
        {
            if (!Recordset.HasFixedCrosstabPivotIn)
            {
                // r-sql-1/b-in-contexts call 38 (in4): dynamic PIVOT columns (no fixed IN list) fail DAO 3018
                // ("Could not find field.") from DAO.Field without IErrorInfo on Scale.Value.
                return Fail(3018, "Could not find field.");
            }
            if (fieldType != 20)
            {
                return Int16(0);
            }
        }
        if (!Recordset.HasGroupBy && Column.Origin == ColumnOrigin.Aggregate && !Recordset.Plan.IsSoleUnfilteredSingleTableCount)
        {
            if (Recordset.RecordsetType is 2 or 4 or 8)
            {
                return Fail(3021, DaoErrors.NoCurrentRecord);
            }
            return CallResult.Fail(Failure.NotModelled("NotModelled.FieldProperties.Scale", $"Field.Properties(\"Scale\") of ungrouped aggregate {Column.Name} on type {Recordset.RecordsetType} SELECT (not recorded)"));
        }
        if (fieldType == 20
            && Recordset.RecordsetType == 4
            && Recordset.HasGroupBy
            && Column.Origin == ColumnOrigin.Aggregate
            && Column.AggregateColumn is { TypeCode: NativeTypes.Numeric, CalculatedResultType: null } decCol
            && Column.Aggregate is ResultAggregateKind.Sum or ResultAggregateKind.Avg or ResultAggregateKind.Min or ResultAggregateKind.Max)
        {
            return Int16(decCol.NumericScale);
        }
        if (fieldType == 20
            && Recordset.RecordsetType == 4
            && (Column.Origin == ColumnOrigin.Union || (Column.Origin == ColumnOrigin.GroupKey && !Column.IsGroupExpressionKey))
            && Column.DecimalScale is byte decScale)
        {
            // r-fix-expr-sql/union-types-decimal calls 34, 49, 64, 79 & r-fix-expr-sql/eq-decimal-bigint-groups call 103:
            // Decimal UNION and GROUP BY over derived Decimal UNION report Scale (4).
            return Int16(decScale);
        }
        if (fieldType == 20
            && (Column.Origin == ColumnOrigin.BaseColumn || (Column.Origin == ColumnOrigin.GroupKey && Recordset.RecordsetType == 4))
            && Column.SourceColumn?.Column is { TypeCode: NativeTypes.Numeric, CalculatedResultType: null } baseDecCol)
        {
            // r-fix-expr-sql/eq-decimal-bigint-groups call 49: snapshot GroupKey over stored Decimal(18,4) reports Scale=4.
            return Int16(baseDecCol.NumericScale);
        }
        return fieldType != 20
            ? Int16(0)
            : CallResult.Fail(Failure.NotModelled("NotModelled.FieldProperties.Scale", $"Field.Properties(\"Scale\") of Decimal query column {Column.Name} (not recorded)"));
    }

    private CallResult SourceTable()
    {
        if (Column.DaoSourceTable is { } table)
        {
            return Text(table);
        }
        // evidence/r-sql-1/eq-numeric-domains (en1 #8[0].3, en3, en5): when a GROUP BY query projects a
        // select-list alias whose name differs only in case from the base table name (e.g.
        // "SELECT d, Count(*) AS n FROM N GROUP BY d"), ACE reports the alias's casing as SourceTable.
        if (Column.Origin == ColumnOrigin.GroupKey && Column.SourceColumn is { } sc)
        {
            string? colliding = null;
            foreach (ResultColumn other in Recordset.Plan.Columns)
            {
                if (string.Equals(other.Name, sc.TableName, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(other.Name, sc.TableName, StringComparison.Ordinal))
                {
                    if (colliding is not null && !string.Equals(colliding, other.Name, StringComparison.Ordinal))
                    {
                        colliding = null;
                        break;
                    }
                    colliding = other.Name;
                }
            }
            if (colliding is not null)
            {
                return Text(colliding);
            }
        }
        return Origin(Column.SourceTable, "SourceTable", Column.Name);
    }

    private CallResult Value() => Recordset.Closed ? Fail(3420, DaoErrors.ObjectInvalid, publishesErrorInfo: true) : ReadValue(Recordset, _ordinal);

    /// <summary>
    /// Base-column <c>Field.Value</c> put on a single-table updatable SELECT dynaset while an edit is pending
    /// (<c>evidence/r-q42-field-rule-and/rule-and2-ne-accdb</c> rows 399, 419, 440;
    /// <c>evidence/r-q42-field-rule-and/rule-and2-ne-mdb</c> rows 399, 419, 440):
    /// delegates through the recordset's shared <see cref="EditFrame"/>; puts without <c>Edit</c>, non-base columns, and unrecorded cursor shapes refuse by name.
    /// </summary>
    private CallResult Assign(nint value)
    {
        if (Recordset.Closed)
        {
            return Fail(3420, DaoErrors.ObjectInvalid, publishesErrorInfo: true);
        }
        if (Recordset.TransactionRefusal("Field.Value put") is { } txRefused)
        {
            return txRefused;
        }
        if ((Recordset.RecordsetType == 2 && Recordset.IsKnownNonUpdatable)
            || Recordset.RecordsetType == 4)
        {
            // option-join-updatability calls 153, 173, 409, 429; r-fix-cursor-dao/assign-without-edit-own-transaction call 123;
            // r-def-cursor-dao/assign-without-edit-by-type (#52..#107):
            // Field.Value put on a non-updatable SELECT dynaset or any SELECT snapshot (4) fails 3027 from DAO.Field with IErrorInfo.
            return Fail(MutationError.ReadOnly, "Cannot update. Database or object is read-only.", publishesErrorInfo: true);
        }
        if (Column.Origin == ColumnOrigin.Expression && Recordset.HasPendingEditMode)
        {
            // evidence/r-q54-excl-ddl-ix-cmd/select-dynaset-edit-accdb, -mdb (call 256):
            // computed column assignment during Edit fails 3164 ("Field cannot be updated.") from DAO.Field with IErrorInfo.
            return Fail(3164, DaoErrors.FieldCannotBeUpdated, publishesErrorInfo: true);
        }
        if (Column.Origin != ColumnOrigin.BaseColumn || Column.SourceColumn is not { } sc
            || !(Recordset.IsSingleTableRowSelect
                ? sc.SourceIndex == 0
                : (Recordset.IsUpdatableJoin && sc.SourceIndex is 0 or 1) || sc.SourceIndex == Recordset.DistinctRowEditSource))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryFieldValuePutColumnOrigin",
                $"Field.Value put on {Column.Origin} column {Column.Name} of a SELECT recordset (only base columns of single-table and keyed join dynasets are recorded)"));
        }
        if (Recordset.EditFrameForSource("Field.Value put", sc.SourceIndex, out CallResult refused) is not { } frame)
        {
            return refused;
        }
        if (frame.Mode == EditMode.None)
        {
            return Recordset.IsAppendOnly || Recordset.IsSingleTableRowSelect
                ? Fail(MutationError.NoEdit, "Update or CancelUpdate without AddNew or Edit.", publishesErrorInfo: true)
                : CallResult.Fail(Failure.NotModelled(
                    "NotModelled.QueryFieldValuePutWithoutEdit",
                    "Field.Value put without Edit on a SELECT dynaset (not recorded)"));
        }
        if (Recordset.IsConsistentBlockedJoinKey(sc))
        {
            return Fail(3164, DaoErrors.FieldCannotBeUpdated, publishesErrorInfo: true);
        }
        if (Recordset.JoinMultiSideRefusal(sc.SourceIndex) is { } multiSideRefused)
        {
            return multiSideRefused;
        }
        if (sc.Column.TypeCode == NativeTypes.Complex)
        {
            // r-q65-ready-gate/complex-fields-bookmark-and-appendonly-edges-accdb calls 113-114:
            // direct scalar put on a complex field fails 0x800AFAE0 with null EXCEPINFO strings, no IErrorInfo.
            return CallResult.Fail(new Failure(FailureKind.Ado, unchecked((int)0x800AFAE0), "", "", null, 0) { NullExcepStrings = true });
        }
        if (value == 0)
        {
            // evidence/r-q53-conv-abspos-subq-loc/conv-dao-scalars-accdb, conv-dao-scalars-mdb (#471, #567):
            // IDispatch::Invoke and dual vtables translate VT_ERROR DISP_E_PARAMNOTFOUND (Missing) to args[k] = 0;
            // return 0x80020004 with null EXCEPINFO strings, no IErrorInfo, and untouched DBEngine.Errors.
            return CallResult.Fail(new Failure(FailureKind.Ado, MutationError.MissingArgument, "", "", null, 0) { NullExcepStrings = true });
        }
        NativeVariant incoming = ByRefValues.Dereference(Args.Cell(value));
        if (sc.Column is { TypeCode: NativeTypes.Numeric, CalculatedResultType: null, NumericPrecision: 38, NumericScale: 0 }
            && incoming.Type != VarType.Null)
        {
            // AssignmentConversion.cs:376-382: DAO Decimal(38, 0) puts are recorded only on table-type recordsets
            // (r-sort-3/create-nums-accdb, r-sort-3/create-nums-mdb #380-#416); DAO SELECT dynaset puts stay refused.
            return EditPublication.Open(MutationOpen.ColumnType, "Field.Value put on Decimal(38, 0) in a SQL SELECT dynaset is not recorded");
        }
        EditOutcome outcome;
        if (DaoLongValueChunks.TryWrapBinaryBstr(sc.Column, incoming, out OwnedVariant? binaryWrapped))
        {
            using (binaryWrapped)
            {
                outcome = frame.Assign(sc.Column, *binaryWrapped!.Pointer, ExtendedDateTimeWriteMode.SqlUpdateOrDynaset, allowEmptyBstrBinaryNull: true, allowDaoConversions: true);
            }
        }
        else
        {
            // BUG-SMP-049 (R-FMT-2, R-DAO-1): SQL SELECT DAO dynaset Field.Value puts apply the same DAO assignment
            // conversions as table-opened FieldObject.AssignValue (evidence/r-q53-conv-abspos-subq-loc/conv-dao-scalars-accdb
            // 542d439fda.a1 #88, #171, #230, #247-#361, #471, #567; evidence/r-wire/put-tags-text 662c462ba7.a1
            // #10, #22, #26, #30, #34, #66; evidence/r-err-1b/asg-integer-from-text #11, #20).
            outcome = frame.Assign(sc.Column, incoming, ExtendedDateTimeWriteMode.SqlUpdateOrDynaset, allowEmptyBstrBinaryNull: true, allowDaoConversions: true);
        }
        if (outcome.Error is { Number: MutationError.ExtendedDateTimeInvalid })
        {
            return FieldObject.PublishExtendedDateTimeInvalid(Engine);
        }
        if (outcome.Error is { Number: MutationError.MissingArgument })
        {
            // evidence/r-q53-conv-abspos-subq-loc/conv-dao-scalars-accdb, conv-dao-scalars-mdb (#471, #567):
            // Missing (VT_ERROR DISP_E_PARAMNOTFOUND) returns 0x80020004 with null EXCEPINFO strings, no IErrorInfo,
            // and leaves DBEngine.Errors untouched.
            return CallResult.Fail(new Failure(FailureKind.Ado, MutationError.MissingArgument, "", "", null, 0) { NullExcepStrings = true });
        }
        if (outcome.Succeeded)
        {
            if (frame.Mode == EditMode.AddNew && sc.Column.IsAutoNumber)
            {
                Recordset.MarkExplicitAutoNumberInAddNew();
            }
            Recordset.NoteJoinAssignment(sc.SourceIndex, sc.Column, incoming);
        }
        return EditPublication.Of(outcome);
    }

    private CallResult AppendChunk(nint value)
    {
        if (Recordset.Closed)
        {
            return Fail(3420, DaoErrors.ObjectInvalid);
        }
        if (Recordset.TransactionRefusal("Field.AppendChunk") is { } txRefused)
        {
            return txRefused;
        }
        if (Recordset.RecordsetType != 2 || Recordset.IsKnownNonUpdatable)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryFieldAppendChunkReadOnly",
                $"Field.AppendChunk on a non-updatable type {Recordset.RecordsetType} SELECT recordset (not recorded)"));
        }
        if (Column.Origin != ColumnOrigin.BaseColumn || Column.SourceColumn is not { } sc || !Recordset.IsSingleTableRowSelect || sc.SourceIndex != 0)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryFieldAppendChunkColumnOrigin",
                $"Field.AppendChunk on {Column.Origin} column {Column.Name} of this SELECT recordset shape (not recorded)"));
        }
        if (Recordset.EditFrameForSource("Field.AppendChunk", sc.SourceIndex, out CallResult refused) is not { } frame)
        {
            return refused;
        }
        int daoType = Recordset.Cursor.FieldType(_ordinal, out _) ?? ColumnFacts.DaoType(sc.Column) ?? 0;
        return DaoLongValueChunks.AppendChunk(
            frame,
            sc.Column,
            daoType,
            Recordset.HasChunkAppend(_ordinal),
            () => Recordset.MarkChunkAppend(_ordinal),
            value,
            (code, msg) => Fail(code, msg),
            ExtendedDateTimeWriteMode.SqlUpdateOrDynaset);
    }

    /// <summary>The current row's value of column <paramref name="ordinal"/> of an open query recordset (Field.Value, Recordset.Collect, Recordset.GetRows).</summary>
    public static CallResult ReadValue(SelectRecordsetObject recordset, int ordinal, bool fromCollect = false, bool fromGetRows = false)
    {
        if (recordset.AfterRollbackState == SelectRecordsetObject.SelectAfterRollback.Invalid)
        {
            return fromCollect
                ? recordset.AfterRollbackNamed("Recordset.Collect")
                : CallResult.Fail(Failure.Dao(3420, "DAO.Field", DaoErrors.ObjectInvalid) with { PublishesErrorInfo = true });
        }
        if (recordset.AfterRollbackState == SelectRecordsetObject.SelectAfterRollback.LostCurrentAfterRollback)
        {
            return fromCollect
                ? recordset.AfterRollbackNamed("Recordset.Collect")
                : CallResult.Fail(Failure.Dao(3021, "DAO.Field", DaoErrors.NoCurrentRecord) with { PublishesErrorInfo = true });
        }
        if (recordset.TransactionRefusal("Field.Value") is { } refused)
        {
            return refused;
        }
        if (recordset.LostCurrentAfterWhereFailure)
        {
            // r-sql-1/demand-conversion #54[2].1[0].0, r-sql-13b/sub-in-list-null-forms #49[1].1[0].0, #49[2].1[0].0,
            // evidence/r-q127-dao-ado-cursor/dao-collect-get-accdb, dao-collect-get-mdb (call 333):
            // after a mid-scan Snapshot WHERE 3071 failure, Field.Value fails 3021 from DAO.Field with IErrorInfo
            // and Recordset.Collect fails 3021 from DAO.Recordset without IErrorInfo.
            return DaoChunkReader.ReadFailure(3021, DaoErrors.NoCurrentRecord, fromCollect);
        }
        if (recordset.ParentRequeried)
        {
            // r-cursor-1b/requery-family calls 33, 37 and
            // evidence/r-q127-dao-ado-cursor/dao-collect-get-accdb, dao-collect-get-mdb (call 341):
            // after parent.Requery(), Field.Value fails 3021 from DAO.Field with IErrorInfo and
            // Recordset.Collect fails 3021 from DAO.Recordset without IErrorInfo.
            return DaoChunkReader.ReadFailure(3021, DaoErrors.NoCurrentRecord, fromCollect);
        }
        if (recordset.HasComplexColumn
            && recordset.Cursor.Columns[ordinal] is { Origin: ColumnOrigin.BaseColumn, SourceColumn: { } complexSc }
            && complexSc.Column.TypeCode == NativeTypes.Complex)
        {
            int? initialFkId;
            if (recordset.FrameForSourceIfEditing(complexSc.SourceIndex) is { Mode: not EditMode.None } complexEditFrame)
            {
                FieldResult editRead = complexEditFrame.Read(complexSc.Column);
                initialFkId = editRead.Succeeded && editRead.Value.Kind == NativeKind.Long ? (int)editRead.Value.Integer : null;
            }
            else
            {
                if (recordset.IsOnDeletedRow || recordset.IsAtBof || recordset.IsAtEof)
                {
                    return fromCollect
                        ? CallResult.Fail(Failure.Dao(3021, "DAO.Recordset", DaoErrors.NoCurrentRecord))
                        : CallResult.Fail(Failure.Dao(3021, "DAO.Field", DaoErrors.NoCurrentRecord) with { PublishesErrorInfo = true });
                }
                // BUG-CRB-096: check IsOnAddedRow / IsAppendOnly BEFORE Cursor.Read so reading a complex column
                // on an AddNew+Update row resolves that appended row's own complex FK instead of the base cursor's row or EOF.
                if (recordset.IsOnAddedRow || recordset.IsAppendOnly)
                {
                    if (!recordset.TryReadCurrentRowIdComplexFk(complexSc, fromCollect, out initialFkId, out CallResult addedFkErr))
                    {
                        return addedFkErr;
                    }
                }
                else
                {
                    if (!recordset.Cursor.Read(ordinal, out NativeVariant fkVar, out SqlFailure? readFail))
                    {
                        return CallResult.Fail(Failure.NotImplemented($"Complex field FK read failed: {readFail?.Message}"));
                    }
                    initialFkId = fkVar.Vt == (ushort)VarType.I4 ? (int)fkVar.Int64 : null;
                }
            }
            int openToken = recordset.ChildRowToken;
            return ComplexChildRecordsetObject.Open(
                recordset.Database,
                recordset.SessionOfSource(complexSc.SourceIndex, out _),
                (int)complexSc.Table.FirstPage,
                complexSc.Column,
                () => recordset.Closed || recordset.ChildRowToken != openToken,
                () => !recordset.Closed
                    && !(recordset.RecordsetType == 2 && recordset.IsKnownNonUpdatable)
                    && recordset.RecordsetType != 4,
                () => !recordset.Closed
                    && recordset.FrameForSourceIfEditing(complexSc.SourceIndex) is { Mode: not EditMode.None }
                    && !(recordset.RecordsetType == 2 && recordset.IsKnownNonUpdatable)
                    && recordset.RecordsetType != 4,
                recordset.ChildBookmarkEpoch,
                out _,
                parentRecordset: recordset,
                resolveParentFkId: allocate =>
                {
                    if (recordset.FrameForSourceIfEditing(complexSc.SourceIndex) is { Mode: not EditMode.None } ef)
                    {
                        if (allocate)
                        {
                            return ef.EnsureComplexColumnId(complexSc.Column);
                        }
                        FieldResult r = ef.Read(complexSc.Column);
                        return r.Succeeded && r.Value.Kind == NativeKind.Long ? (int)r.Value.Integer : null;
                    }
                    return initialFkId;
                },
                getParentStage: () => recordset.CurrentComplexChildStage,
                getOrCreateParentStage: recordset.GetOrCreateComplexChildStage);
        }
        if (recordset.HasPendingEdit)
        {
            if (recordset.Cursor.Columns[ordinal] is { Origin: ColumnOrigin.BaseColumn, SourceColumn: { } sc }
                && recordset.FrameForSourceIfEditing(sc.SourceIndex) is { } frame)
            {
                if (fromCollect)
                {
                    // evidence/r-q93-ready-gate/expr-financial-math-bitexact-and-notmodelled-accdb (calls 234..254),
                    // evidence/r-q127-dao-ado-cursor/dao-collect-put-edit-accdb, dao-collect-put-edit-mdb
                    // (calls 143..146, 153, 162..170, 190..192):
                    // Collect GET during Edit on single-table or updatable-join dynasets, and during AddNew on
                    // single-table non-append-only dynasets (ACCDB & Jet 4 MDB), reads the edit buffer cell with
                    // Collect error-source policy (e.g. DDec38 -> 3000 DAO.Recordset without IErrorInfo).
                    bool recordedCollectEdit =
                        (frame.Mode == EditMode.Edit
                            && ((recordset.IsSingleTableRowSelect && sc.SourceIndex == 0)
                                || (recordset.IsUpdatableInnerJoin && sc.SourceIndex is 0 or 1)))
                        || (frame.Mode == EditMode.AddNew
                            && recordset.IsSingleTableRowSelect
                            && sc.SourceIndex == 0
                            && recordset.RecordsetType == 2
                            && !recordset.IsAppendOnly);
                    if (!recordedCollectEdit)
                    {
                        return CallResult.Fail(Failure.NotModelled("NotModelled.CollectDuringEdit", "Recordset.Collect while an edit is pending outside single-table Edit/AddNew or joined Edit on a SELECT recordset (not recorded)"));
                    }
                    FieldResult buffered = frame.Read(sc.Column);
                    if (!buffered.Succeeded)
                    {
                        return CallResult.Fail(Failure.NotModelled("NotModelled.CollectDuringEditFailure", $"Recordset.Collect read failure during {frame.Mode} on column {sc.Column.Name} (not recorded)"));
                    }
                    return DaoFieldValueCodec.Published(buffered, sc.Column, recordset: null, fromCollect: true);
                }
                return FieldObject.Published(frame.Read(sc.Column), sc.Column);
            }
            if (fromCollect)
            {
                // evidence/r-q127-dao-ado-cursor/dao-collect-put-edit-accdb, dao-collect-put-edit-mdb (call 183):
                // Collect GET of an expression column during Edit reads the current row's evaluated expression;
                // AddNew expression Collect GET remains refused by name.
                bool allowExprDuringEdit = recordset.Cursor.Columns[ordinal].Origin == ColumnOrigin.Expression
                    && recordset.IsSingleTableRowSelect
                    && recordset.FrameForSourceIfEditing(0) is { Mode: EditMode.Edit };
                if (!allowExprDuringEdit)
                {
                    return CallResult.Fail(Failure.NotModelled("NotModelled.CollectDuringEdit", "Recordset.Collect while an edit is pending on a SELECT recordset (not recorded)"));
                }
            }
            else
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.QueryFieldValueReadDuringEdit",
                    $"Field.Value read of non-base column {recordset.Cursor.Columns[ordinal].Name} while an edit is pending on a SELECT recordset (not recorded)"));
            }
        }
        if (recordset.IsOnDeletedRow)
        {
            return DaoChunkReader.ReadFailure(3021, DaoErrors.NoCurrentRecord, fromCollect);
        }
        if (recordset.ReadsNullAfterAddNewRollback && !recordset.IsAtBof && !recordset.IsAtEof)
        {
            // r-txn-1b/rs-addnew-pending-across-rollback (#43[0..2].0),
            // evidence/r-q127-dao-ado-cursor/dao-collect-put-edit-accdb, dao-collect-put-edit-mdb (call 262):
            // after Rollback discards a pending AddNew on a single-table SELECT dynaset (ACCDB & MDB),
            // both Field.Value and Recordset.Collect read VT_NULL until moved/edited.
            return CallResult.Of(OwnedVariant.Null());
        }
        if (recordset.IsOnAddedRow)
        {
            return recordset.ReadAddedRowField(ordinal, fromCollect);
        }
        if ((recordset.IsAtBof || recordset.IsAtEof)
            && (recordset.IsAppendOnly || (!recordset.Cursor.Bof && !recordset.Cursor.Eof)))
        {
            return fromCollect
                ? CallResult.Fail(Failure.Dao(3021, "DAO.Recordset", DaoErrors.NoCurrentRecord))
                : CallResult.Fail(Failure.Dao(3021, "DAO.Field", DaoErrors.NoCurrentRecord) with { PublishesErrorInfo = true });
        }
        if (recordset.IsAppendOnly)
        {
            return recordset.ReadAppendOnlyField(ordinal, fromCollect);
        }
        if (!fromGetRows && recordset.CanRefreshPageTimeout)
        {
            // evidence/r-lock-3-4-txn/read-refresh-elapsed (98d338940d.a1 call 34):
            // on ACCDB, dynaset Field.Value / Collect refreshes externally committed disk pages once dbPageTimeout
            // elapses even without Move(0) or DBEngine.Idle(8), while Snapshot keeps its materialized view.
            // GetRows hoists this check once per call (v1.3.1 Perf-1).
            recordset.Database.RefreshIfPageTimeoutExpired();
        }
        if (recordset.TryReadIsolatedLazySnapshotCell(ordinal, fromCollect, fromGetRows, out CallResult isolatedResult))
        {
            return isolatedResult;
        }
        if (recordset.TryReadDirectBaseColumn(ordinal, fromCollect, fromGetRows, out CallResult directResult))
        {
            return directResult;
        }
        NativeVariant value;
        SqlFailure? failure;
        if (recordset.Database.Sql.HasLinkedTargetSessions)
        {
            recordset.Database.Sql.ClearLastLinkedError();
        }
        bool usedLazySnapshotRows = recordset.TryReadLazySnapshotCell(ordinal, out value, out failure);
        bool readOk = usedLazySnapshotRows
            ? failure is null
            : recordset.Cursor.Read(ordinal, out value, out failure);
        if (readOk && !usedLazySnapshotRows)
        {
            recordset.NoteDirectBaseReaderPositioned();
        }
        if (!readOk)
        {
            if (SelectRoute.TryLinkedTargetFailure(
                recordset.Database,
                failure!,
                caller: fromCollect ? recordset : null,
                sourceOverride: fromCollect ? null : "DAO.Field",
                publishesErrorInfo: !fromCollect) is { } linkedReadFail)
            {
                return linkedReadFail;
            }
            if (failure!.IsNotModelled)
            {
                if (failure.NotModelled == "NotModelled.FieldType"
                    && recordset.Cursor.Columns[ordinal] is { Origin: ColumnOrigin.BaseColumn, SourceColumn.Column: { TypeCode: NativeTypes.Numeric, CalculatedResultType: null, NumericPrecision: 38 } })
                {
                    // A precision-38 Decimal base column (which DAO CreateField(name, 20) makes) fails every non-Null
                    // read with 3000 "Reserved error (-1038)" across ACCDB and MDB dynaset (2), snapshot (4) and
                    // forward-only (8): Field.Value from DAO.Field with an IErrorInfo (r-q32-dao-select-lv/q2-dec38-*,
                    // q5-route-*; r-wire/read-dao, r-wire/read-sql, r-dec-read/*-daofield-*), and Recordset.Collect from
                    // DAO.Recordset without an IErrorInfo (r-q32-dao-select-lv/q1-collect-accdb, q1-collect-mdb).
                    if (recordset.RecordsetType is not (2 or 4 or 8))
                    {
                        return CallResult.Fail(Failure.NotModelled(
                            fromCollect ? "NotModelled.CollectDecimal38" : "NotModelled.SelectDecimal38CursorType",
                            $"{(fromCollect ? "Recordset.Collect" : "Field.Value")} of a precision-38 Decimal column on a type {recordset.RecordsetType} SELECT recordset (only dynaset 2, snapshot 4 and forward-only 8 are recorded)"));
                    }
                    return fromCollect
                        ? CallResult.Fail(Failure.Dao(3000, "DAO.Recordset", DaoErrors.DecimalPrecision38))
                        : CallResult.Fail(Failure.Dao(3000, "DAO.Field", DaoErrors.DecimalPrecision38) with { PublishesErrorInfo = true });
                }
                return CallResult.Fail(Failure.NotModelled(failure.NotModelled!, failure.Message));
            }
            if (failure.Number == 3167)
            {
                // r-txn-1b/rs-types-after-rollback (calls 41[0..2]), r-def-cursor-dao/delete-by-other-cursor-current-row
                // (calls 56, 63), and evidence/r-q127-dao-ado-cursor/dao-collect-put-edit-accdb, -mdb (calls 233, 234):
                // Field.Value fails 3167 (DAO.Field with IErrorInfo) on base columns of a deleted SELECT dynaset row;
                // Recordset.Collect fails 3167 (DAO.Recordset without IErrorInfo) on both base and expression columns.
                if (recordset.RecordsetType != 2)
                {
                    return CallResult.Fail(Failure.NotModelled("NotModelled.SelectDeletedRowCursorType", $"Field.Value on a deleted row of a type {recordset.RecordsetType} SELECT recordset (not recorded)"));
                }
                ResultColumn column = recordset.Cursor.Columns[ordinal];
                if (!fromCollect && column.Origin != ColumnOrigin.BaseColumn)
                {
                    return CallResult.Fail(Failure.NotModelled("NotModelled.SelectDeletedRowExpression", $"Field.Value of {column.Origin} column {column.Name} on a deleted row (not recorded)"));
                }
            }
            // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 calls 51, 55, 59, 74, 82, 97..102, 110..115, 119..124),
            // evidence/r-q127-dao-ado-cursor/dao-collect-get-accdb, -mdb (calls 304, 305, 318, 319),
            // evidence/r-q127-dao-ado-cursor/dao-collect-put-edit-accdb (call 283):
            // Recordset.Collect read failures report source "DAO.Recordset" without IErrorInfo,
            // whereas Field.Value reports source "DAO.Field" with IErrorInfo.
            return DaoChunkReader.ReadFailure(failure.Number, failure.Message, fromCollect);
        }
        ResultColumn readColumn = recordset.Cursor.Columns[ordinal];
        bool isByteArray = (VarType)value.Vt == (VarType.Array | VarType.UI1);
        bool isExtendedDateTimeColumn = readColumn.FieldType == 26
            || (readColumn.Origin == ColumnOrigin.BaseColumn && readColumn.SourceColumn?.Column is { TypeCode: NativeTypes.ExtendedDateTime });
        if (isExtendedDateTimeColumn && isByteArray && value.Pointer != 0)
        {
            (int Lower, int Count)[] shape = SafeArrays.Shape(value.Pointer);
            if (shape.Length == 1 && shape[0].Count == ExtendedDateTimeCodec.PayloadBytes)
            {
                ReadOnlySpan<byte> dt2Bytes = new(SafeArrays.ElementPointer(value.Pointer, shape[0].Lower), ExtendedDateTimeCodec.PayloadBytes);
                if (ExtendedDateTimeCodec.TryDecode(dt2Bytes, out ExtendedDateTimeValue dt2))
                {
                    return Text(dt2.FormatDao());
                }
                // evidence/r-q49-dt2-draftprops/dt2-ado-addnew-edit-accdb (312634245f.a2 steps 177, 185[2].1[1].1, 185[6].1[1].1)
                // and evidence/r-q87-ready-gate/dao-readback-corrupt-dt2-and-indexed-ado-dt2-accdb (1f7121b281.a1 #283, #315):
                // reading a non-ASCII 42-byte ExtendedDateTime payload (stored by ADO VT_DATE as a raw OLE DB DBTIMESTAMP)
                // via DAO Dynaset (type 2) or Snapshot (type 4) Field.Value on ACCDB returns a null-pointer VT_BSTR
                // (display "null BSTR pointer") with zero Errors. Unrecorded neighbours (Collect, GetRows, MDB, ForwardOnly) stay refused by name.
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
        }
        bool isBinaryOrOleBaseColumn = readColumn.Origin == ColumnOrigin.BaseColumn
            && readColumn.SourceColumn?.Column is { TypeCode: NativeTypes.Binary or NativeTypes.Ole };
        if (isBinaryOrOleBaseColumn)
        {
            // Binary (9) and OLE (11) base columns (including Null rows) are recorded across ACCDB and MDB dynaset (2),
            // snapshot (4) and forward-only (8) on Field.Value and Recordset.Collect (r-q32-dao-select-lv/q1-val-bin-*,
            // q1-val-ole-*, q1-collect-*, q5-route-*). Unrecorded cursor types stay refused by name.
            if (recordset.RecordsetType is not (2 or 4 or 8))
            {
                return CallResult.Fail(Failure.NotModelled(
                    fromCollect ? "NotModelled.CollectByteArray" : "NotModelled.SelectByteArrayCursorType",
                    $"{(fromCollect ? "Recordset.Collect" : "Field.Value")} of a Binary or OLE column ({readColumn.Name}) on a type {recordset.RecordsetType} SELECT recordset (not recorded)"));
            }
            // evidence/r-q74-lab-ready-gate/empty-binary-ado-write-and-orderby-accdb (39636e482a.a1 call 221) and
            // evidence/r-q101-ready-gate/ado-appendchunk-and-binary-cursor-accdb (ac0e9be10d.a1 call 611):
            // a non-Null 0-byte stored LONGBINARY (Ole) value surfaces through ACCDB DAO snapshot SELECT as VT_ARRAY|VT_UI1 null SAFEARRAY.
            if (!recordset.IsMdb
                && recordset.RecordsetType == 4
                && isByteArray
                && value.Pointer != 0
                && readColumn.SourceColumn!.Column.TypeCode == NativeTypes.Ole
                && SafeArrays.Shape(value.Pointer) is [{ Lower: 0, Count: 0 }])
            {
                return CallResult.Of(OwnedVariant.TakeArray(0, VarType.UI1));
            }
        }
        else if (isByteArray)
        {
            // evidence/r-q100-ready-gate/sql-mixed-order-subquery-and-distinct-memo-accdb (d1cd977115.a1 calls
            // 95[1..4].1, 104[1..4].1): Recordset.Collect of a non-base dbBinary (Field.Type = 9) expression column
            // (e.g. Switch non-text mixed arms returning raw VARIANT payload bytes) on an ACCDB Snapshot returns
            // VT_ARRAY|VT_UI1. Non-Binary/non-OLE byte arrays (GUID base columns, MDB, non-Snapshot) retain their
            // narrower recorded gates.
            bool recordedBinaryExprCollect = fromCollect
                && !recordset.IsMdb
                && recordset.RecordsetType == 4
                && readColumn.FieldType == 9;
            if (fromCollect && !recordedBinaryExprCollect)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.CollectByteArray", $"Recordset.Collect of a byte array ({readColumn.Name}: not recorded)"));
            }
            if (recordset.IsMdb && recordset.RecordsetType != 4)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.SelectOleMdbCursorType",
                    $"Field.Value of a byte array on an MDB type {recordset.RecordsetType} SELECT recordset (only snapshot 4 is recorded)"));
            }
            if (recordset.RecordsetType is not (2 or 4))
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.SelectByteArrayCursorType",
                    $"Field.Value of a byte array ({readColumn.Name}) on a type {recordset.RecordsetType} SELECT recordset (not recorded)"));
            }
        }
        return SqlResults.Of(value, "Field.Value");
    }

    protected override void OnFinalRelease()
    {
        MarkFinalReleased();
        _properties = null;
        _fields.Released(_ordinal);
        _fields.Release();
    }
}