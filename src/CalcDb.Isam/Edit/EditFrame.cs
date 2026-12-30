using System.Runtime.InteropServices;

using CalcDb.Format;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using System.Buffers;
using CalcDb.Foundation.Diagnostics;
using System.Text;

namespace CalcDb.Isam.Edit;

/// <summary>DAO's EditMode values: dbEditNone 0, dbEditInProgress 1, dbEditAdd 2 (R-CURSOR-1 CUR-EDIT).</summary>
public enum EditMode : short
{
    None = 0,
    Edit = 1,
    AddNew = 2,
}

/// <summary>
/// An edit cell (II-07 §13 <c>RowEdit.cells</c>): the stored value of an Edit, an accepted value, or Unset in a new row.
/// Unset is distinct from an accepted Null: an omitted column and an explicit Null after a default are different inputs
/// (II-07 §14, T-ISAM-25).
/// </summary>
public enum CellState : byte
{
    Unchanged,
    Accepted,
    Unset,
}

[StructLayout(LayoutKind.Auto)]
internal struct EditCell
{
    public CellState State;
    public NativeValue Value;

    /// <summary>Whether the caller assigned the column (II-07 §13 <c>assigned_columns</c>), not a default or the counter.</summary>
    public bool Assigned;
}

/// <summary>An edit call's outcome: success, ACE's error, or a named case no record decides (the edit is then unchanged).</summary>
public readonly record struct EditOutcome(MutationError? Error = null, MutationOpen Open = MutationOpen.None, string? Detail = null)
{
    public bool Succeeded => Error is null && Open == MutationOpen.None;

    public static EditOutcome Ok => default;

    public static EditOutcome Fail(int number, MutationErrorSource source, string? argument = null, string? owner = null) => new(new MutationError(number, source, argument, owner));

    public static EditOutcome NotModelled(MutationOpen open, string? detail = null) => new(null, open, detail);
}

/// <summary>Whether a row change is an insert, a modification, or a deletion of a stored row.</summary>
public enum RowChangeKind : byte
{
    Insert,
    Modify,
    Delete,
}

/// <summary>
/// An accepted row change (II-08 §3 OperationFrame's accepted-input receipt): the complete candidate after Update's checks,
/// with its generated ticket and its physical form (W-05/same-width-mutation), whose deltas are in the Workspace's
/// private overlay from the change's operation frame on. A change of a table with a file that its writer cannot compile
/// is refused at Update or Delete and never accepted (task sjws); only a table without a file (a constructed table, which
/// no publication reaches) accepts a change without a physical form, whose publication is named (<see cref="NotWritten"/>).
/// </summary>
public sealed class AcceptedRowChange
{
    internal AcceptedRowChange(MutationSemantics table, RowChangeKind kind, RowId? original, NativeValue[] values, bool[] assigned, GeneratedTicket? ticket, CompiledChange physical = default)
    {
        Table = table;
        Kind = kind;
        Original = original;
        Values = values;
        Assigned = assigned;
        Ticket = ticket;
        Physical = physical.Change;
        NotWritten = physical.Change is null ? physical.NotWritten ?? "no physical compiler for this table" : null;
    }

    /// <summary>The change's page deltas and lock closure, or null when this slice does not write it.</summary>
    public PhysicalChange? Physical { get; }

    /// <summary>The landing root of a compiled insert, or null for a modification, delete, or unwritten insert.</summary>
    public RowId? Inserted => Physical?.InsertedRow;

    /// <summary>Why the change has no physical form (null when it has one).</summary>
    public string? NotWritten { get; }

    public MutationSemantics Table { get; }

    public RowChangeKind Kind { get; }

    /// <summary>The stored row an Edit changed or a Delete removed; null for an insert.</summary>
    public RowId? Original { get; }

    /// <summary>The accepted value of every column, in <see cref="TableDefinition.Columns"/> order.</summary>
    public IReadOnlyList<NativeValue> Values { get; }

    /// <summary>The columns the caller assigned.</summary>
    public IReadOnlyList<bool> Assigned { get; }

    public GeneratedTicket? Ticket { get; }
}

/// <summary>An Update's or Delete's outcome: its error or open case, or the accepted change and whether it awaits publication.</summary>
public readonly record struct UpdateOutcome(MutationError? Error = null, MutationOpen Open = MutationOpen.None, string? Detail = null, AcceptedRowChange? Change = null, int? InsertedOrdinal = null)
{
    public bool Succeeded => Error is null && Open == MutationOpen.None;
}

/// <summary>Whether an index already holds a candidate's key (II-05 §7.3 Seek over the stored tree).</summary>
public enum UniqueAnswer : byte
{
    Free,
    Taken,
    NotModelled,
}

/// <summary>
/// Answers a unique index's question for a candidate key: is it held by a row other than <c>self</c>, as
/// <c>workspace</c> sees the tree (its own unpublished changes included: task rf2n)?
/// </summary>
public interface IUniqueProbe
{
    UniqueAnswer Probe(IndexCheck index, ReadOnlySpan<NativeValue> key, RowId? self, TransactionCoordinator workspace);
}

/// <summary>
/// The shared edit state of one table of one open file (II-07 §14): its compiled <see cref="MutationSemantics"/>, its
/// AutoNumber counter and the unique probe over its stored trees. One per table, shared by every recordset over it.
/// </summary>
public sealed class TableEditContext(
    MutationSemantics semantics,
    IUniqueProbe? probe,
    uint lcid,
    bool hasRelationships = false,
    TableFootprints? footprints = null,
    IRelationshipProbe? relationships = null)
{
    public MutationSemantics Semantics { get; } = semantics;

    /// <summary>The session LCID for assignment text conversions (R-EXPR-1 EXPR-LOCALE, task 5zh9; II-10 §14).</summary>
    public uint Lcid { get; } = lcid;

    /// <summary>
    /// The lock footprints over the table's file (W-05/local-lockers-rebase). Without them (a constructed table with no
    /// file) edits take no locks: no second locker can reach such a table.
    /// </summary>
    public TableFootprints? Footprints { get; } = footprints;

    /// <summary>The physical compiler of the table's row changes (W-05/same-width-mutation); none without a file.</summary>
    public SameWidthWriter? Writer { get; } = footprints is null ? null : new SameWidthWriter(footprints);

    /// <summary>The table's counter, when it has an AutoNumber column.</summary>
    public AutoNumberCounter? Counter { get; } = semantics.AutoNumber is null ? null : new AutoNumberCounter(semantics.Table.AutoNumber, semantics.Table.AutoNumberIncrement);

    public IUniqueProbe? Probe { get; } = probe;

    /// <summary>Whether a relationship names the table; when true without <see cref="Relationships"/>, mutations are refused by name.</summary>
    public bool HasRelationships { get; } = hasRelationships;

    /// <summary>The referential integrity probe for this table, or null when unwired or unrelated.</summary>
    public IRelationshipProbe? Relationships { get; } = relationships;

    /// <summary>Whether this table is the parent side of at least one enforced relationship.</summary>
    public bool HasEnforcedParentRelations => Relationships?.HasEnforcedParentRelations ?? false;

    /// <summary>Optional catalog-supplied companion hook (e.g., AppendOnly VersionHistory insert) invoked inside the parent's atomic AcceptBatch before Clear/cursor notifications (BUG-CRB-038; II-08).</summary>
    public Func<TransactionCoordinator, RowChangeKind, IReadOnlyList<NativeValue>, IReadOnlyList<NativeValue>?, UpdateOutcome?>? AfterRowMutation { get; set; }
}

/// <summary>
/// The edit buffer and its frame for one recordset (W-05/edit-frames; II-07 §§13–15, II-10 §21 F-91; R-CURSOR-1
/// CUR-EDIT, R-EXPR-1 EXPR-MUTATION and EXPR-STAGE). It owns its cells independently of the cursor's row view: Edit
/// captures the stored row as owned originals, AddNew issues the AutoNumber ticket and samples the defaults once, an
/// assignment converts into a temporary owned candidate and only AcceptCell installs it, Update builds the candidate row
/// and runs ACE's checks in their qualified order, and the accepted change joins the Workspace's current frame. A failed
/// assignment or Update leaves EditMode and the buffer as they were. CancelUpdate never calls Rollback. The frame never
/// moves the cursor: the object layer discards a pending edit (<see cref="Discard"/>) before Move, Requery, FindFirst,
/// GetRows, a Bookmark assignment or Close (CUR-EDIT), and keeps it across Clone, Filter, Sort and RecordCount.
/// </summary>
public sealed class EditFrame : IDisposable
{
    private sealed class ActiveCompanionBatch(
        TransactionCoordinator workspace,
        PageCache? file,
        Func<AcceptedRowChange, AcceptOutcome> apply,
        List<LockResource> footprint,
        LockLifetime held)
    {
        public TransactionCoordinator Workspace { get; } = workspace;

        public PageCache? File { get; } = file;

        public Func<AcceptedRowChange, AcceptOutcome> Apply { get; } = apply;

        public List<LockResource> Footprint { get; } = footprint;

        public LockLifetime Held { get; } = held;

        public List<Action> PostCommitActions { get; } = [];
    }

    [ThreadStatic]
    private static ActiveCompanionBatch? t_activeCompanionBatch;

    private static bool HasComplexColumns(MutationSemantics semantics) =>
        semantics.Table.Columns.Any(static c => c.TypeCode == NativeTypes.Complex);

    private static bool HasComplexOrAppendOnlyBacking(MutationSemantics semantics) =>
        semantics.HasAppendOnlyColumns || HasComplexColumns(semantics);

    private sealed class EmptyRuleBinder : IMutationRuleBinder
    {
        public static readonly EmptyRuleBinder Instance = new();

        public IFieldDefault? BindDefault(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted)
        {
            notAdmitted = null;
            return null;
        }

        public IMutationRule? BindFieldRule(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted)
        {
            notAdmitted = null;
            return null;
        }

        public IMutationRule? BindTableRule(TableDefinition table, string text, out string? notAdmitted)
        {
            notAdmitted = null;
            return null;
        }
    }

    private sealed record ComplexBackingDeleteTarget(
        MutationSemantics Semantics,
        SameWidthWriter Writer,
        List<RowId> Rows);

    private static bool HasCalculatedColumns(MutationSemantics semantics) =>
        semantics.HasCalculatedColumns
        || semantics.Table.Columns.Any(static c => ScalarCodecs.IsCalculated(c, FormatDescriptor.Jet4Family.Payload));
    private readonly TableEditContext _table;
    private readonly IRecordCursor _cursor;
    private readonly TransactionCoordinator _workspace;
    private readonly EditCell[] _cells;
    private SegmentedCharBuffer?[]? _stagedMemoChunks;
    private SegmentedByteBuffer?[]? _stagedBinaryChunks;
    private NativeValue[] _indexCheckKeyScratch = [];
    private readonly bool[] _validateOnSet;
    private readonly CandidateRow _candidate;
    private RowId? _original;
    private NativeValue[]? _originals;
    private NativeValue[]? _computedCalculated;
    private LockResource? _editLock;
    private bool _conflictReported;
    private GeneratedTicket? _ticket;
    private long? _counterBeforeAddNew;
    private bool _wrappedAutoNumber;
    private bool _autoNumberPersisted;
    private bool _deferredNonEmptyAttachmentAutoNumber;
    private bool _addedInExplicitTransaction;
    private bool _hadNotModelledRefusal;
    private int _deferredRowCount;
    private readonly List<int> _deferredDecrements = [];

    /// <param name="updatable">False for a snapshot or forward-only recordset (CUR-EDIT: Edit, AddNew, Update and CancelUpdate 3251, a put 3027).</param>
    public EditFrame(TableEditContext table, IRecordCursor cursor, TransactionCoordinator workspace, bool updatable = true)
    {
        _table = table;
        _cursor = cursor;
        _workspace = workspace;
        Updatable = updatable;
        int n = table.Semantics.Table.Columns.Count;
        _cells = new EditCell[n];
        _validateOnSet = new bool[n];
        _candidate = new CandidateRow(this);
        workspace.Register(this);
    }

    public bool Updatable { get; }

    /// <summary>Whether this frame holds deferred Delete TableDef counts awaiting <see cref="Dispose"/> (<c>rs.Close</c>).</summary>
    internal bool HasDeferredCounts => _deferredRowCount != 0;

    /// <summary>The <see cref="PageCache"/> whose TableDef will receive this frame's deferred Delete counts at <c>rs.Close</c>.</summary>
    internal PageCache? DeferredCountsFile => _table.Writer?.File;

    /// <summary>
    /// DAO LockEdits: True (pessimistic, the default) locks the row's page at Edit; False (optimistic) locks at Update and
    /// refuses 3197 when the stored row changed since Edit read it (qualified.md R-CURSOR-1 CUR-EDIT conflicts).
    /// </summary>
    public bool LockEdits { get; set; } = true;

    /// <summary>The object a lock conflict is reported from: DAO.Recordset, or DAO.Database for an action query's row (TXN-LOCAL).</summary>
    public MutationErrorSource ConflictSource { get; init; } = MutationErrorSource.Recordset;

    /// <summary>
    /// When true, <see cref="Assign"/> encodes <c>VT_DATE</c> puts into <see cref="NativeTypes.ExtendedDateTime"/> using
    /// ACE OLE DB's 42-byte raw <c>DBTIMESTAMP</c> layout (16-byte struct + 26 zero bytes) instead of ASCII
    /// (<c>evidence/r-q49-dt2-draftprops/dt2-ado-addnew-edit-accdb</c> 312634245f.a2 p46/p47).
    /// </summary>
    public bool UseAdoOleDbDateTime2Timestamp { get; init; }

    /// <summary>
    /// True on SELECT dynasets where an open explicit transaction allows Edit/Update on a row already changed earlier
    /// inside that explicit transaction (r-q50/dao-edit-buf-nested-partial).
    /// </summary>
    public bool AllowExplicitTxnReedit { get; init; }

    /// <summary>
    /// True on SQL UPDATE action frames so a row changed earlier in the same explicit transaction (<c>Depth &gt; 0</c>)
    /// can be updated again across statements despite <see cref="TransactionCoordinator.InStatement"/>
    /// (<c>r-str-ado-act/ado-txn</c>, <c>r-q2-cat-txn-lock/engine-instances-in-process-admission</c>).
    /// </summary>
    public bool AllowInStatementExplicitTxnReedit { get; init; }

    /// <summary>
    /// True on depth-0 dynaset/append-only AddNew where TableDef RowCount/UniqueEntryCount (+1) are held back until
    /// Database.Close (r-q50/dao-edit-buf-commit-rb).
    /// </summary>
    public bool DeferInsertTableDefCounts { get; init; }

    /// <summary>
    /// Whether an ad-hoc ADO <c>Connection.Execute</c> or DAO <c>Database.Execute</c> single-row
    /// <c>INSERT ... VALUES</c> may evaluate SQL <c>CHECK</c> constraints on a Jet 4 MDB
    /// (<c>evidence/r-q30-sql-check/mdb-*</c>, <c>evidence/r-q31-sql-check-2/mdb-*</c>). MDB multi-row statements,
    /// <c>INSERT ... SELECT</c>, and AutoNumber+CHECK stay refused.
    /// </summary>
    public bool AllowMdbCheckInsert { get; init; }

    /// <summary>
    /// Whether a single-row autocommit DAO <c>Database.Execute</c> <c>UPDATE</c> may evaluate SQL <c>CHECK</c>
    /// constraints on a Jet 4 MDB (<c>evidence/r-q106-ready-gate/ddl-check-constraints-and-syntax-accdb-mdb</c>
    /// <c>09167f3967.a1</c> call 234: violating <c>UPDATE</c> fails 3317; satisfying MDB <c>UPDATE</c> stays refused).
    /// </summary>
    public bool AllowMdbCheckUpdate { get; init; }

    /// <summary>
    /// Whether an ad-hoc single-row autocommit ADO <c>Connection.Execute</c> <c>UPDATE</c> may assign <c>NULL</c> to a
    /// checked unindexed fixed <c>Long</c> column (<c>evidence/r-q30-sql-check/null-upd-ado-exec</c>,
    /// <c>evidence/r-q31-sql-check-2/null-upd-text-table-ado</c>). DAO, multi-row, and recordset updates setting a
    /// checked column to <c>NULL</c> stay refused.
    /// </summary>
    public bool AllowAdoCheckNullUpdate { get; init; }

    /// <summary>
    /// Whether a DAO <c>Database.Execute</c> single-row <c>INSERT ... VALUES</c> with <c>dbFailOnError</c> may supply
    /// an explicit AutoNumber value that violates a SQL <c>CHECK</c> constraint on ACCDB
    /// (<c>evidence/r-q31-sql-check-2/autonum-explicit-viol-dao</c>, <c>autonum-explicit-below-viol-dao</c>): fails
    /// 3317 and advances TableDef offset 20 by +1 (the drawn ticket, never the explicit value). ADO and satisfying
    /// explicit AutoNumber writes stay refused.
    /// </summary>
    public bool AllowDaoExplicitAutoNumberCheckViolation { get; init; }

    /// <summary>
    /// Whether a DAO <c>Database.Execute</c> single-row autocommit <c>INSERT ... VALUES</c> with <c>dbFailOnError</c>
    /// into a populated ACCDB generated unit-increment AutoNumber table with primary key at physical 0 and one child
    /// foreign key at physical 1 (two indexes in all, no CHECK constraints) persists the refused row's AutoNumber
    /// advance (TableDef offset 20) and primary-key <c>UniqueEntryCount</c> increment (offset 67) on a 3201 child FK
    /// violation (<c>evidence/r-q81-ready-gate/alter-table-add-fk-text-column-accdb</c> <c>032a4b69bb.a1</c> call 55,
    /// <c>FxRates</c> TDEF p45).
    /// </summary>
    public bool AllowSingleRowDaoFkAutoNumberBurn { get; init; }

    /// <summary>
    /// Whether a shared-session autocommit DAO <c>Database.Execute(..., dbFailOnError)</c> single-row
    /// <c>INSERT ... VALUES</c> into a non-empty regular ACCDB generated unit-increment AutoNumber table with a single
    /// index at physical 0 (no CHECK constraints, no Complex columns) and an active session reservation pool persists
    /// only the AutoNumber advance (TableDef offset 20, +1 on page 0 +3586, 0 pages allocated) on a 3058 Null-in-index
    /// refusal (<c>evidence/r-q67-ready-gate/sort3-np-and-delete-burst-accdb</c> <c>ed7353154e.a1</c>
    /// <c>after-dx-ddl-close</c> -&gt; <c>after-dx-close</c>, <c>evidence/r-fix-fmt-sort/sort3b-dao-index-flags</c>
    /// <c>db95f1620a.a1</c> <c>DX4</c>/<c>DX6</c>/<c>DX7</c>).
    /// </summary>
    public bool AllowSingleRowDaoNullInIndexAutoNumberBurn { get; init; }

    /// <summary>
    /// Whether a shared-session autocommit DAO <c>Database.Execute(..., dbFailOnError)</c> single-row
    /// <c>INSERT ... VALUES</c> into an unindexed, CHECK-less ACCDB table may supply an explicit AutoNumber value under
    /// a non-1 non-zero increment (<c>evidence/r-q86-ready-gate/ddl-counter-seed-inc-and-overflow-accdb</c>
    /// <c>fa4b19c855.a1</c> <c>p2 CInc</c>/<c>p3 CNeg</c>, <c>evidence/r-def-expr-sql/ddl-counter-seed-increment</c>
    /// <c>Cs1</c>/<c>Cs5</c>/<c>Cs6</c>).
    /// </summary>
    public bool AllowNonUnitExplicitAutoNumber { get; init; }

    /// <summary>
    /// Whether a shared-session autocommit DAO <c>Database.Execute(..., dbFailOnError)</c> single-row
    /// <c>INSERT ... VALUES</c> into an unindexed, CHECK-less ACCDB table with unit-increment AutoNumber may wrap
    /// unchecked across <see cref="int.MaxValue"/> to <see cref="int.MinValue"/>
    /// (<c>evidence/r-q86-ready-gate/ddl-counter-seed-inc-and-overflow-accdb</c> <c>fa4b19c855.a1</c> <c>p4 COvf</c>,
    /// <c>evidence/r-def-expr-sql/ddl-counter-seed-increment</c> <c>Cs7</c>).
    /// </summary>
    public bool AllowPositiveUnitAutoNumberWrap { get; init; }

    /// <summary>
    /// Whether the most recent <see cref="Update"/> persisted a CHECK-refused (3317) AutoNumber advance via
    /// <see cref="TransactionCoordinator.RecordStatementSideEffect"/> (used by <c>ActionExecutor</c> to expose
    /// <c>LastIdentity</c> only when CheckStage actually consumed and persisted the ticket under <c>options: 0</c>).
    /// </summary>
    public bool LastUpdatePersistedCheckAutoNumber { get; private set; }

    /// <summary>
    /// Whether this frame holds a pending <see cref="EditMode.AddNew"/> whose CHECK-refused AutoNumber inside
    /// <c>BeginTrans</c> was recorded and awaits <see cref="CancelUpdate"/> before <c>Rollback</c>
    /// (<c>evidence/r-q31-sql-check-2/autonum-rs-viol-txn-rollback</c>).
    /// </summary>
    internal bool HasPendingCheckAutoNumberInTxn =>
        Mode == EditMode.AddNew
        && _addedInExplicitTransaction
        && _autoNumberPersisted
        && _table.Semantics.HasCheckConstraints
        && _table.Semantics.AutoNumber is not null;

    public EditMode Mode { get; private set; }

    public TableEditContext Table => _table;

    /// <summary>A Field's ValidateOnSet (EXPR-STAGE: with True an invalid put fails at the put; with False at Update).</summary>
    public void SetValidateOnSet(ColumnDescriptor column, bool value) => _validateOnSet[ResolveColumnOrdinal(column)] = value;

    public bool ValidateOnSet(ColumnDescriptor column) => _validateOnSet[ResolveColumnOrdinal(column)];

    /// <summary>
    /// Edit (II-07 §13): an Existing buffer over the current row. During AddNew it replaces the new buffer, whose ticket is
    /// consumed; during Edit it reverts the buffer to the stored values (editmode-unusual-transitions, edit-buffer-lifecycle).
    /// </summary>
    public EditOutcome Edit()
    {
        if (!Updatable)
        {
            return EditOutcome.Fail(MutationError.NotSupported, MutationErrorSource.Recordset);
        }
        if (_cursor is not IRowPositioned positioned || positioned.CurrentRow is not { } row)
        {
            if (_table.Semantics.Table.Columns.Count > 0 && _cursor.Read(_table.Semantics.Table.Columns[0]).Failure == CursorFailure.DeletedRecord)
            {
                return EditOutcome.Fail(MutationError.RecordDeleted, MutationErrorSource.Recordset);
            }
            return EditOutcome.Fail(MutationError.NoCurrentRecord, MutationErrorSource.Recordset);
        }
        if (_workspace.HasAcceptedChange(_table.Semantics, row)
            && !(AllowExplicitTxnReedit && _workspace.Depth > 0 && (!_workspace.InStatement || AllowInStatementExplicitTxnReedit)))
        {
            return EditOutcome.NotModelled(MutationOpen.PrivateRow, $"row {row} was changed by this Workspace and is not published");
        }
        // A pessimistic Edit locks the row's page before it reads the originals (CUR-EDIT conflicts: another Workspace's
        // Edit of the row or of another row of the page fails 3188 from DAO.Recordset and leaves EditMode 0).
        LockResource? editLock = null;
        if (LockEdits && _table.Footprints is { } footprints)
        {
            LockResource page = TableFootprints.Row(row);
            if (_editLock != page)
            {
                footprints.File.LastConflictHolder = null;
                LockAcquisition got = _workspace.Lock(footprints.File, [page], LockLifetime.PendingEdit);
                if (got.Conflict is { } conflict)
                {
                    footprints.File.LastConflictHolder = conflict.Holder;
                    return conflict.HolderLifetime == LockLifetime.UntilPublished
                        ? EditOutcome.NotModelled(MutationOpen.UnpublishedChange, $"page {conflict.Resource.Page} holds locker {conflict.Holder.Value}'s committed change, not yet published")
                        : EditOutcome.Fail(MutationError.LockedBySession, ConflictSource);
                }
                editLock = page;
            }
        }
        IReadOnlyList<ColumnDescriptor> columns = _table.Semantics.Table.Columns;
        var originals = new NativeValue[columns.Count];
        for (int i = 0; i < originals.Length; i++)
        {
            FieldResult read = _cursor.Read(columns[i]);
            if (read.Failure == CursorFailure.NoCurrentRecord || !read.Succeeded)
            {
                if (editLock is { } taken)
                {
                    _workspace.Unlock(_table.Footprints!.File, [taken], LockLifetime.PendingEdit);
                }
                return read.Failure switch
                {
                    CursorFailure.NoCurrentRecord => EditOutcome.Fail(MutationError.NoCurrentRecord, MutationErrorSource.Recordset),
                    CursorFailure.DeletedRecord => EditOutcome.Fail(MutationError.RecordDeleted, MutationErrorSource.Recordset),
                    _ => EditOutcome.NotModelled(MutationOpen.ColumnType, $"field {columns[i].Name} cannot be read: {read.Detail}"),
                };
            }
            originals[i] = read.Value;
        }
        if (editLock is not null)
        {
            ReleaseEditLock();
            _editLock = editLock;
        }
        else if (!LockEdits)
        {
            ReleaseEditLock();
        }
        _conflictReported = false;
        _originals = originals;
        RestoreCounterAfterNotModelled();
        _hadNotModelledRefusal = false;
        LastUpdatePersistedCheckAutoNumber = false;
        ReleaseTicket();
        ClearAllStagedChunks();
        for (int i = 0; i < _cells.Length; i++)
        {
            _cells[i] = new EditCell { State = CellState.Unchanged, Value = originals[i] };
        }
        _original = row;
        Mode = EditMode.Edit;
        if (_workspace.Depth == 0 && _cursor is PopulationCursor pop && !pop.IsMdbFile && pop.Table.RowCount <= 500)
        {
            pop.EnsurePopulatedOnPendingEdit();
        }
        return EditOutcome.Ok;
    }

    private static unsafe bool TryConvertClockDefaultToDecimal18Scale4(in NativeVariant sampled, uint lcid, out NativeDecimal value)
    {
        value = default;
        NativeVariant src = sampled;
        if (!OwnedVariant.TryChangeScalar(&src, CalcDb.Foundation.VarType.Decimal, lcid, out NativeVariant decVar, out _)
            || !OwnedVariant.TryReadDecimal(decVar, out DecimalValue dv, out _))
        {
            return false;
        }
        decimal rounded = Math.Round(dv.ToDecimal(), 4, MidpointRounding.ToEven);
        DecimalValue rdv = DecimalValue.FromDecimal(rounded);
        UInt128 magnitude = ((UInt128)rdv.High32 << 64) | rdv.Low64;
        byte scale = rdv.Scale;
        const ulong Limit18 = 1_000_000_000_000_000_000UL;
        while (scale < 4)
        {
            if (magnitude > (UInt128)(Limit18 - 1UL) / 10)
            {
                return false;
            }
            magnitude *= 10;
            scale++;
        }
        if (magnitude >= Limit18)
        {
            return false;
        }
        value = new NativeDecimal(magnitude != 0 && rdv.Negative, magnitude, 4);
        return true;
    }

    /// <summary>
    /// AddNew (II-07 §§13–14): a New buffer whose AutoNumber holds a freshly issued ticket (CUR-EDIT: read at AddNew),
    /// whose defaults are sampled once and accepted (EXPR-STAGE: DefaultValue 2+3 reads VT_I4 5; Now() and Rnd() are
    /// sampled at AddNew and held), and whose other cells are Unset (they read Null). During Edit it replaces the buffer.
    /// </summary>
    public EditOutcome AddNew()
    {
        if (!Updatable)
        {
            return EditOutcome.Fail(MutationError.NotSupported, MutationErrorSource.Recordset);
        }
        MutationSemantics s = _table.Semantics;
        if (Mode == EditMode.AddNew && (s.AutoNumber is not null || s.Columns.Any(c => c.DefaultText is not null)))
        {
            return EditOutcome.NotModelled(MutationOpen.RepeatedAddNew, "AddNew during AddNew: whether the first ticket is consumed and the defaults sampled again is not recorded");
        }
        if (s.AutoNumber is { } autoWithCheck && s.HasCheckConstraints)
        {
            if (CheckAutoNumberWithCheckNotAdmitted(s, autoWithCheck, isAddNew: true) is { } autoCheckReason)
            {
                return EditOutcome.NotModelled(MutationOpen.Rule, autoCheckReason);
            }
        }
        var defaults = new NativeValue?[_cells.Length];
        for (int i = 0; i < _cells.Length; i++)
        {
            ColumnSemantics c = s.Columns[i];
            if (c.Column.IsAutoNumber || c.DefaultText is null)
            {
                continue;
            }
            if (c.Default is null)
            {
                return EditOutcome.NotModelled(MutationOpen.Default, $"the default '{c.DefaultText}' of {c.QualifiedName}: {c.DefaultNotAdmitted}");
            }
            if (!c.Default.Sample(out NativeVariant sampled, out string? failure))
            {
                // A default that fails is refused when the property is set (EXPR-STAGE: 1/0 at the property set), so no
                // record shows AddNew meeting one.
                return EditOutcome.NotModelled(MutationOpen.Default, $"the default of {c.QualifiedName} failed: {failure}");
            }
            // evidence/r-q65-ready-gate/percent-position-small-and-outer-rollback-accdb (6f38ad30ea.a1 calls 359-384 MDef):
            // DefaultValue coercion uses DAO conversion rules (Date()/Now()/Time()/Rnd() -> Memo/Text).
            ConversionResult converted = AssignmentConversion.Convert(sampled, c.Column, _table.Lcid, allowDaoConversions: true);
            if (!converted.Succeeded)
            {
                // evidence/r-q66-ready-gate/value-diff-defaults-and-dup-create-sql-accdb (69b549cbae.a1 calls 74, 79[13], 84, p45):
                // Draft Decimal(38, 0) with fractional DefaultValue ("12.34") evaluates at AddNew/INSERT to 17 zero bytes (non-null)
                // while storing no scale-truncated fraction; DAO Field.Value() refuses it on read with 0x800A0BB8.
                if (converted.Error?.Number == MutationError.DecimalScaleTruncation
                    && c.Column.TypeCode == NativeTypes.Numeric
                    && c.Column.NumericPrecision == 38
                    && c.Column.NumericScale == 0)
                {
                    defaults[i] = NativeValue.Of(new NativeDecimal(false, 0, 0));
                    continue;
                }
                // evidence/r-q99-ready-gate/expr-clock-default-and-find-accdb (c68b9d07f5.a1 calls 391-399 Tm_Dec,
                // 440-449 Dt_Dec, 480-489 Nw_Dec, 530-539 Ti_Dec): ACCDB DECIMAL(18, 4) host-clock defaults
                // (=Timer(), =Date(), =Now(), =Time()) scale-round (half-to-even) to 4 fractional digits at AddNew.
                if (converted.Error?.Number == MutationError.DecimalScaleTruncation
                    && c.Column.TypeCode == NativeTypes.Numeric
                    && c.Column.NumericPrecision == 18
                    && c.Column.NumericScale == 4
                    && MutationSemantics.ContainsHostClockFunctionCall(c.DefaultText)
                    && (_table.Writer is not { } decClockWriter || decClockWriter.IsAccdb(_workspace.OverlayOf(decClockWriter.File)))
                    && TryConvertClockDefaultToDecimal18Scale4(sampled, _table.Lcid, out NativeDecimal truncatedClockDec))
                {
                    defaults[i] = NativeValue.Of(truncatedClockDec);
                    continue;
                }
                return EditOutcome.NotModelled(MutationOpen.Default, $"the default of {c.QualifiedName} does not convert to the field ({converted.Error?.Number}, {converted.Open})");
            }
            defaults[i] = converted.Value;
        }
        GeneratedTicket? newTicket = null;
        long? counterBeforeAddNew = null;
        bool wrappedAutoNumberForNew = false;
        bool deferredNonEmptyAttForNew = false;
        if (s.AutoNumber is not null && _table.Counter is { } counter)
        {
            if (counter.Increment != 1 && _table.Writer is { } formatWriter && !formatWriter.IsAccdb(_workspace.OverlayOf(formatWriter.File)))
            {
                return EditOutcome.NotModelled(
                    MutationOpen.AutoNumberIncrement,
                    $"AutoNumber insert with non-1 increment ({counter.Increment}) in an MDB file is not modelled (qualified.md R-CAT-1 CAT-X / R-FMT-2 Open)");
            }
            counterBeforeAddNew = counter.Last;
            if (_workspace.InStatement)
            {
                _workspace.SaveStatementCounterBefore(counter, counterBeforeAddNew.Value);
            }
            bool allowPositiveUnitWrap = AllowPositiveUnitAutoNumberWrap
                && _workspace.InStatement
                && _workspace.Depth == 0
                && counter.Increment == 1
                && s.Table.LogicalIndexes.Count == 0
                && !s.HasCheckConstraints
                && _table.Writer is { } wrapWriter
                && wrapWriter.IsAccdb(_workspace.OverlayOf(wrapWriter.File))
                && !_workspace.IsExclusiveSession(wrapWriter.File);
            if (!counter.TryIssue(out newTicket, out MutationOpen counterOpen, out string? counterDetail, allowPositiveUnitWrap))
            {
                return EditOutcome.NotModelled(counterOpen, counterDetail);
            }
            wrappedAutoNumberForNew = allowPositiveUnitWrap
                && counterBeforeAddNew == int.MaxValue
                && newTicket!.Value == int.MinValue;
            // Under unit increment outside a SQL action statement and outside an explicit transaction, DAO AddNew
            // persists 0x14..0x17 eagerly so CancelUpdate leaves it on disk (r-q10-commit-counter-edits/addnew-cancel-once).
            // On a table with a CHECK constraint, defer writing 0x14..0x17 until Update confirms the CHECK stage won
            // (evidence/r-q30-sql-check/autonum-viol-dao-rs), so an explicit AutoNumber assignment or BeginTrans before
            // Update can refuse cleanly with zero disk writes.
            // Inside an explicit transaction (Depth > 0), disk write-back waits for CommitTrans or Rollback
            // (evidence/r-q27-autonumber-txn/rs-addnew-txn-rb-existing, rs-addnew-txn-rb-newpage). Inside a SQL action
            // statement (InStatement), Update/EndStatement publishes 0x14..0x17 and bumps page 0 +3586 once
            // (evidence/r-q23-counter-step/sql-100-1-ins1). Under a non-1 increment, CancelUpdate is Open
            // (qualified.md R-CAT-1 CAT-X / R-FMT-2 Open), so disk write-back happens at Update (evidence/r-q23-counter-step/).
            bool deferNonEmptyAttachmentAutoNumber = false;
            if (counter.Increment == 1
                && !s.HasCheckConstraints
                && !_workspace.InStatement
                && _workspace.Depth == 0
                && _table.Writer is { } attCheckWriter
                && !_workspace.IsExclusiveSession(attCheckWriter.File)
                && _workspace.SessionReservedPages(attCheckWriter.File).Count == 0
                && _workspace.PeekDeferredCloseEdits(attCheckWriter.File).Count == 0
                && s.Table.Columns.Any(c => (c.ExtendedFlags & 0x08) != 0)
                && s.Table.Columns.Any(c => string.Equals(c.Name, "FileName", StringComparison.OrdinalIgnoreCase))
                && s.Table.LogicalIndexes.Any(l => l.PhysicalNumber == 2
                    && string.Equals(l.Name, "IdxFKPrimaryScalar", StringComparison.Ordinal)))
            {
                PrivateOverlay? attOverlay = _workspace.OverlayOf(attCheckWriter.File);
                if (attCheckWriter.IsAccdb(attOverlay))
                {
                    using PinLeaseResult attTdefPin = attOverlay is not null
                        ? new PageSource(attCheckWriter.File, attOverlay).PinLease(s.Table.FirstPage)
                        : attCheckWriter.File.PinLease(s.Table.FirstPage);
                    ulong attLiveRows = attTdefPin.Succeeded
                        ? FormatDescriptor.Jet4Family.TableDef.RowCount.Read(attTdefPin.Bytes)
                        : (ulong)s.Table.RowCount;
                    // R-COMPLEX-1 / R-FMT-2 (evidence/r-q78-dao-inproc-ready-gate/att-nonempty-3058-pages fce50923ad.a1):
                    // AddNew on a non-empty shared ACCDB f_*_Att writes 0 bytes while open (before-s2-3058-open == after-s1-close);
                    // Update flushes next_autonumber on success, or defers +0x14/+0x43 to Close on 3058.
                    deferNonEmptyAttachmentAutoNumber = attLiveRows > 0;
                    deferredNonEmptyAttForNew = deferNonEmptyAttachmentAutoNumber;
                }
            }
            bool inCompanionBatch = t_activeCompanionBatch is { } activeAddBatch
                && ReferenceEquals(activeAddBatch.Workspace, _workspace);
            // Under unit increment outside a SQL action statement:
            // - at Depth == 0, DAO AddNew persists 0x14..0x17 eagerly so CancelUpdate leaves it on disk (r-q10-commit-counter-edits/addnew-cancel-once);
            // - at Depth == 1 on non-exclusive ACCDB before the transaction has staged any participant pages for the file,
            //   DAO AddNew also persists 0x14..0x17 eagerly so concurrent processes see the consumed AutoNumber immediately
            //   (evidence/r-lock-3-4-txn/write-alloc-counter-rollback e2ab27fc67.a1 calls a:12-13, b:10-11 -> 4, b:25-26 -> 5, a:33-34 -> 6)
            //   while keeping r-q27-autonumber-txn/rs-addnew-txn-rb-existing (+1) and rs-addnew-txn-rb-newpage (+2 via Close commit) exact.
            bool eagerPersistInDepth1Accdb = _workspace.Depth == 1
                && _table.Writer is { } depth1Writer
                && depth1Writer.IsAccdb(_workspace.OverlayOf(depth1Writer.File))
                && !_workspace.IsExclusiveSession(depth1Writer.File)
                && !_workspace.HasParticipant(depth1Writer.File);
            if (!inCompanionBatch && !deferNonEmptyAttachmentAutoNumber && counter.Increment == 1 && !s.HasCheckConstraints && !_workspace.InStatement && (_workspace.Depth == 0 || eagerPersistInDepth1Accdb) && _table.Writer is { } writer && _workspace.Publisher is not null && newTicket!.Value is >= int.MinValue and <= int.MaxValue)
            {
                CompiledChange advance = writer.CompileAutoNumberAdvance(unchecked((uint)(int)newTicket.Value), _workspace.OverlayOf(writer.File));
                if (advance.Change is not { } compiled)
                {
                    counter.Reseed(counterBeforeAddNew!.Value);
                    newTicket.Disposition = TicketDisposition.ConsumedWithoutRow;
                    return EditOutcome.NotModelled(MutationOpen.Publication, advance.NotWritten);
                }
                (MutationOpen open, string? detail) = _workspace.PublishNonTransactional(
                    writer.File,
                    compiled.Edits,
                    compiled.Footprint,
                    CommitMode.LazyBurst,
                    ConflictSource,
                    out MutationError? pubError);
                if (pubError is not null)
                {
                    counter.Reseed(counterBeforeAddNew!.Value);
                    newTicket.Disposition = TicketDisposition.ConsumedWithoutRow;
                    return new EditOutcome(pubError);
                }
                if (open != MutationOpen.None)
                {
                    counter.Reseed(counterBeforeAddNew!.Value);
                    newTicket.Disposition = TicketDisposition.ConsumedWithoutRow;
                    return EditOutcome.NotModelled(open, detail);
                }
            }
            // A recordset AddNew's ticket inside a level: recorded for unit increment on ACCDB
            // (evidence/r-q27-autonumber-txn/rs-addnew-txn-rb-existing, rs-addnew-txn-rb-newpage); non-1 increment on
            // recordset AddNew remains unrecorded and refused on Rollback (MutationOpen.AutoNumberIncrement).
            // On a CHECK table, defer recording until Update confirms CheckStage won with 3317
            // (evidence/r-q31-sql-check-2/autonum-rs-viol-txn-rollback) so unrecorded cases leave no side effect.
            if (!inCompanionBatch && _workspace.Depth > 0 && !_workspace.InStatement && !s.HasCheckConstraints && _table.Writer is { } txnWriter && newTicket!.Value is >= int.MinValue and <= int.MaxValue)
            {
                string? unrecorded = counter.Increment == 1 ? null : $"increment {counter.Increment} on recordset AddNew";
                _workspace.RecordConsumedAutoNumber(txnWriter.File, s.Table.FirstPage, unchecked((uint)(int)newTicket.Value), counter.Increment, reseed: false, unrecorded);
            }
        }
        ReleaseTicket();
        _counterBeforeAddNew = counterBeforeAddNew;
        _wrappedAutoNumber = wrappedAutoNumberForNew;
        _autoNumberPersisted = false;
        _deferredNonEmptyAttachmentAutoNumber = deferredNonEmptyAttForNew;
        _addedInExplicitTransaction = _workspace.InExplicitTransaction;
        _hadNotModelledRefusal = false;
        LastUpdatePersistedCheckAutoNumber = false;
        // A new row's landing page is chosen by its physical compiler (W-05/growth-structural-closure), so AddNew locks nothing here.
        ReleaseEditLock();
        _originals = null;
        _conflictReported = false;
        ClearAllStagedChunks();
        for (int i = 0; i < _cells.Length; i++)
        {
            _cells[i] = defaults[i] is { } d ? new EditCell { State = CellState.Accepted, Value = d } : new EditCell { State = CellState.Unset, Value = NativeValue.Null };
        }
        if (s.AutoNumber is { } auto && newTicket is not null)
        {
            _ticket = newTicket;
            _cells[auto.Ordinal] = new EditCell { State = CellState.Accepted, Value = new NativeValue(NativeKind.Long) { Integer = _ticket.Value, Bits = (uint)(int)_ticket.Value } };
        }
        // R-COMPLEX-1 (evidence/r-q79-ready-gate/complex-child-delete-and-attachment-put f910b433a2.a1 page 42/60;
        // evidence/r-q79-ready-gate/compact-complex-autonumber-discriminator c152f0be3f.a1 TMulti):
        // ACE 16 allocates one shared row-level complex FK ID per parent row across all complex columns of that row,
        // advancing TDEF+28 (ComplexAutoNumber) once per row rather than once per complex column.
        int sharedComplexId = 0;
        foreach (ColumnSemantics colSem in s.Columns)
        {
            ColumnDescriptor col = colSem.Column;
            if (col.TypeCode == NativeTypes.Complex && _cells[col.Ordinal].State != CellState.Unset && _cells[col.Ordinal].Value.Kind == NativeKind.Long && _cells[col.Ordinal].Value.Integer > 0)
            {
                sharedComplexId = (int)_cells[col.Ordinal].Value.Integer;
                break;
            }
        }
        foreach (ColumnSemantics colSem in s.Columns)
        {
            ColumnDescriptor col = colSem.Column;
            if (col.TypeCode == NativeTypes.Complex && _cells[col.Ordinal].State == CellState.Unset)
            {
                if (sharedComplexId == 0)
                {
                    PrivateOverlay? seen = _table.Writer is { } w ? _workspace.OverlayOf(w.File) : null;
                    int floor = ReadLiveComplexAutoNumberFloor(seen);
                    int maxExisting = 0;
                    foreach (ColumnSemantics existingColSem in s.Columns)
                    {
                        if (existingColSem.Column.TypeCode == NativeTypes.Complex)
                        {
                            int colMax = _table.Writer?.MaxInt32ColumnValue(existingColSem.Column, seen) ?? 0;
                            if (colMax > maxExisting)
                            {
                                maxExisting = colMax;
                            }
                        }
                    }
                    sharedComplexId = Math.Max(floor, maxExisting) + 1;
                }
                _cells[col.Ordinal] = new EditCell
                {
                    State = CellState.Accepted,
                    Value = new NativeValue(NativeKind.Long) { Integer = sharedComplexId, Bits = unchecked((uint)sharedComplexId) },
                };
            }
        }
        _original = null;
        Mode = EditMode.AddNew;
        if (_workspace.Depth == 0 && _cursor is PopulationCursor pop && !pop.IsMdbFile && pop.Table.RowCount <= 500)
        {
            pop.EnsurePopulatedOnPendingEdit();
        }
        return EditOutcome.Ok;
    }

    /// <summary>A field's value as the recordset shows it: the buffer's cell during an edit (Unset reads Null), else the cursor's row.</summary>
    public FieldResult Read(ColumnDescriptor column)
    {
        if (Mode == EditMode.None)
        {
            return _cursor.Read(column);
        }
        ColumnSemantics cs = _table.Semantics.Columns[column.Ordinal];
        if ((cs.CalculatedExpressionText is not null || column.CalculatedResultType is not null)
            && cs.CalculatedStatus == CalculatedBindStatus.Admitted
            && cs.Calculated is not null
            && column.CalculatedResultType is byte resultType)
        {
            FlushAllStagedChunks();
            // r-cplx-rebuild/calc-source-data-change call 29 and evidence/r-q81-ready-gate/chained-calc-column-and-zero-len-ole-accdb
            // (0ed0144840.a1): reading a calculated column during Edit/AddNew evaluates its expression (and any upstream
            // chained calculated columns in topological order) live against the uncommitted candidate buffer before rs.Update().
            if (_computedCalculated is null
                && _table.Semantics.CalculatedEvaluationOrder.Count > 1
                && ReferencesCalculatedColumn(_table.Semantics, cs))
            {
                if (TryEvaluateLiveChainedCalculated(_table.Semantics, column.Ordinal, out NativeValue liveChained))
                {
                    return new FieldResult(liveChained, null);
                }
            }
            else if (TryEvaluateSingleCalculated(cs, resultType, out NativeValue liveValue))
            {
                return new FieldResult(liveValue, null);
            }
        }
        int readOrdinal = ResolveColumnOrdinal(column);
        FlushStagedChunk(readOrdinal);
        ref EditCell cell = ref _cells[readOrdinal];
        return new FieldResult(cell.State == CellState.Unset ? NativeValue.Null : cell.Value, null);
    }

    private static bool ReferencesCalculatedColumn(MutationSemantics semantics, ColumnSemantics cs)
    {
        if (cs.Calculated is null)
        {
            return false;
        }
        IReadOnlyList<int> refs = cs.Calculated.ReferencedColumnOrdinals;
        for (int i = 0; i < refs.Count; i++)
        {
            int ord = refs[i];
            if ((uint)ord < (uint)semantics.Columns.Count)
            {
                ColumnSemantics dep = semantics.Columns[ord];
                if (dep.CalculatedExpressionText is not null || dep.Column.CalculatedResultType is not null)
                {
                    return true;
                }
            }
        }
        return false;
    }

    private bool TryEvaluateSingleCalculated(ColumnSemantics cs, byte resultType, out NativeValue value)
    {
        bool allowsInlineError = resultType is not (NativeTypes.Memo or NativeTypes.Ole);
        if (!cs.Calculated!.TryEvaluate(_candidate, out NativeVariant evalValue, out int? aceError, out _))
        {
            int? inlineError = aceError switch
            {
                6 or 11 or 13 => aceError,
                3464 => 13,
                _ => null,
            };
            if (allowsInlineError && inlineError is { } errCode)
            {
                value = NativeValue.OfCalculatedError(errCode);
                return true;
            }
            value = default;
            return false;
        }
        ConversionResult converted = AssignmentConversion.ConvertCalculated(evalValue, resultType, _table.Lcid, out int? convError);
        if (converted.Succeeded)
        {
            value = converted.Value;
            return true;
        }
        if (allowsInlineError && convError is 6 or 11 or 13)
        {
            value = NativeValue.OfCalculatedError(convError.Value);
            return true;
        }
        value = default;
        return false;
    }

    private bool TryEvaluateLiveChainedCalculated(MutationSemantics semantics, int targetOrdinal, out NativeValue value)
    {
        NativeValue[] temp = new NativeValue[_cells.Length];
        bool[] evaluated = new bool[_cells.Length];
        _computedCalculated = temp;
        try
        {
            IReadOnlyList<int> order = semantics.CalculatedEvaluationOrder;
            for (int k = 0; k < order.Count; k++)
            {
                int ord = order[k];
                ColumnSemantics step = semantics.Columns[ord];
                bool depsReady = step.CalculatedStatus == CalculatedBindStatus.Admitted
                    && step.Calculated is not null
                    && step.Column.CalculatedResultType is not null;
                if (depsReady)
                {
                    IReadOnlyList<int> refs = step.Calculated!.ReferencedColumnOrdinals;
                    for (int r = 0; r < refs.Count; r++)
                    {
                        int depOrd = refs[r];
                        if ((uint)depOrd < (uint)semantics.Columns.Count)
                        {
                            ColumnSemantics dep = semantics.Columns[depOrd];
                            if ((dep.CalculatedExpressionText is not null || dep.Column.CalculatedResultType is not null)
                                && !evaluated[depOrd])
                            {
                                depsReady = false;
                                break;
                            }
                        }
                    }
                }
                if (depsReady
                    && step.Column.CalculatedResultType is byte stepResultType
                    && TryEvaluateSingleCalculated(step, stepResultType, out NativeValue stepValue))
                {
                    temp[ord] = stepValue;
                    evaluated[ord] = true;
                    if (ord == targetOrdinal)
                    {
                        value = stepValue;
                        return true;
                    }
                }
                else if (ord == targetOrdinal)
                {
                    value = default;
                    return false;
                }
            }
            value = default;
            return false;
        }
        finally
        {
            _computedCalculated = null;
        }
    }

    /// <summary>
    /// A Value put (II-10 §21 F-91): conversion into a temporary owned candidate; with ValidateOnSet the field's rule runs on
    /// the candidate row with this candidate in place (EXPR-STAGE: 3316 from DAO.Field, the field keeps its value, EditMode
    /// stays); AcceptCell installs it only on success. Without an edit 3020, on a read-only recordset 3027, both from
    /// DAO.Field (r-def-cursor-dao/assign-without-edit-by-type). A scalar put allocates nothing (The Plan §3.2).
    /// </summary>
    public EditOutcome Assign(
        ColumnDescriptor column,
        in NativeVariant value,
        ExtendedDateTimeWriteMode dt2Mode = ExtendedDateTimeWriteMode.DaoTable,
        bool allowEmptyBstrBinaryNull = false,
        bool allowDaoConversions = false,
        bool allowEmptyLongBinary = false)
    {
        if (!Updatable)
        {
            return EditOutcome.Fail(MutationError.ReadOnly, MutationErrorSource.Field);
        }
        if (Mode == EditMode.None)
        {
            return EditOutcome.Fail(MutationError.NoEdit, MutationErrorSource.Field);
        }
        int targetOrdinal = ResolveColumnOrdinal(column);
        ColumnDescriptor targetColumn = _table.Semantics.Table.Columns[targetOrdinal];
        if (targetColumn.CalculatedResultType is not null
            || _table.Semantics.Columns[targetOrdinal].CalculatedStatus != CalculatedBindStatus.None
            || (targetColumn.ExtendedFlags & 0xC0) != 0)
        {
            return EditOutcome.Fail(MutationError.ReadOnlyCalculatedField, MutationErrorSource.Field);
        }
        if (targetColumn.TypeCode == NativeTypes.Complex)
        {
            return EditOutcome.NotModelled(MutationOpen.ColumnType, $"NotModelled.ComplexColumnAssign: direct scalar assignment to complex column '{targetColumn.Name}' is not modelled");
        }
        if (targetColumn.IsAutoNumber && Mode == EditMode.Edit)
        {
            return EditOutcome.NotModelled(MutationOpen.ConversionNotRecorded, "a put into an AutoNumber field during Edit is not recorded");
        }
        if (targetColumn.IsAutoNumber
            && Mode == EditMode.AddNew
            && _table.Semantics.HasCheckConstraints
            && !(AllowDaoExplicitAutoNumberCheckViolation && _workspace.InStatement && _workspace.Depth == 0))
        {
            _hadNotModelledRefusal = true;
            return EditOutcome.NotModelled(
                MutationOpen.Rule,
                $"CHECK constraint {DescribeCheckConstraints(_table.Semantics)} on {_table.Semantics.TableName}: explicit assignment to AutoNumber column '{targetColumn.Name}' on a CHECK table is not recorded");
        }
        if (targetColumn.IsAutoNumber && Mode == EditMode.AddNew && _table.Counter is { Increment: not 1 } c)
        {
            bool allowNonUnitSqlAutocommitAccdb = AllowNonUnitExplicitAutoNumber
                && _workspace.InStatement
                && _workspace.Depth == 0
                && c.Increment != 0
                && _table.Semantics.Table.LogicalIndexes.Count == 0
                && !_table.Semantics.HasCheckConstraints
                && _table.Writer is { } expWriter
                && expWriter.IsAccdb(_workspace.OverlayOf(expWriter.File))
                && !_workspace.IsExclusiveSession(expWriter.File);
            if (!allowNonUnitSqlAutocommitAccdb)
            {
                _hadNotModelledRefusal = true;
                return EditOutcome.NotModelled(
                    MutationOpen.AutoNumberIncrement,
                    $"an explicit AutoNumber value under non-1 increment ({c.Increment}) is not modelled (qualified.md R-CAT-1 CAT-X / R-FMT-2 Open)");
            }
        }
        ConversionResult converted = AssignmentConversion.Convert(
            value,
            targetColumn,
            _table.Lcid,
            dt2Mode,
            allowEmptyBstrBinaryNull,
            allowDaoConversions,
            allowEmptyLongBinary,
            allowSqlUpdateDraftDecimal38: _workspace.InStatement,
            adoOleDbDateTime2Timestamp: UseAdoOleDbDateTime2Timestamp);
        if (converted.Error is { } error)
        {
            return new EditOutcome(error);
        }
        if (converted.Open != MutationOpen.None)
        {
            _hadNotModelledRefusal = true;
            return EditOutcome.NotModelled(converted.Open, $"{value.Type} into {_table.Semantics.Columns[targetOrdinal].QualifiedName}");
        }
        if (_validateOnSet[targetOrdinal] && _table.Semantics.Columns[targetOrdinal].Rule is { } rule)
        {
            _candidate.Provisional(targetOrdinal, converted.Value);
            EditOutcome checkedRule = Check(rule, _table.Semantics.Columns[targetOrdinal].QualifiedName, MutationErrorSource.Field);
            _candidate.Provisional(-1, default);
            if (!checkedRule.Succeeded)
            {
                if (checkedRule.Open != MutationOpen.None)
                {
                    _hadNotModelledRefusal = true;
                }
                return checkedRule;
            }
        }
        // AcceptCell (II-10 §21): only now does the candidate replace the cell.
        ClearStagedChunk(targetOrdinal);
        ref EditCell cell = ref _cells[targetOrdinal];
        cell.State = CellState.Accepted;
        cell.Value = converted.Value;
        cell.Assigned = true;
        return EditOutcome.Ok;
    }

    /// <summary>
    /// Amortized O(chunk) Memo <c>AppendChunk</c> staging (Wave 6: FMT-05/COM-14; Wave 21A: pooled segments):
    /// accumulates chunks in a per-column <see cref="SegmentedCharBuffer"/> backed by <see cref="ArrayPool{T}"/>
    /// without <see cref="StringBuilder"/> heap chunk retention, materializing lazily on <see cref="Read"/>,
    /// <see cref="CandidateValue"/>, or <see cref="Update"/> while preserving ValidateOnSet rules and
    /// Discard/CancelUpdate semantics.
    /// </summary>
    public EditOutcome AppendMemoChunk(ColumnDescriptor column, ReadOnlySpan<char> chars, bool chunkStarted)
    {
        if (!Updatable)
        {
            return EditOutcome.Fail(MutationError.ReadOnly, MutationErrorSource.Field);
        }
        if (Mode == EditMode.None)
        {
            return EditOutcome.Fail(MutationError.NoEdit, MutationErrorSource.Field);
        }
        int targetOrdinal = ResolveColumnOrdinal(column);
        ColumnDescriptor targetColumn = _table.Semantics.Table.Columns[targetOrdinal];
        if (targetColumn.CalculatedResultType is not null
            || _table.Semantics.Columns[targetOrdinal].CalculatedStatus != CalculatedBindStatus.None
            || (targetColumn.ExtendedFlags & 0xC0) != 0)
        {
            return EditOutcome.Fail(MutationError.ReadOnlyCalculatedField, MutationErrorSource.Field);
        }
        if (targetColumn.TypeCode != NativeTypes.Memo)
        {
            return EditOutcome.NotModelled(MutationOpen.ColumnType, $"AppendMemoChunk on non-Memo column '{targetColumn.Name}'");
        }
        const int MaxMemoUnits = 0x1FFF_FFFF; // 30-bit LVAL byte length limit (0x3FFF_FFFF / 2 UTF-16 units)
        long existingUnits = 0;
        if (chunkStarted)
        {
            if (_stagedMemoChunks?[targetOrdinal] is { } existingSb)
            {
                existingUnits = existingSb.Length;
            }
            else if (_cells[targetOrdinal].State != CellState.Unset
                && _cells[targetOrdinal].Value is { Kind: NativeKind.Text, Text: { } existingText })
            {
                existingUnits = existingText.Length;
            }
        }
        if (existingUnits + chars.Length > MaxMemoUnits)
        {
            _hadNotModelledRefusal = true;
            return EditOutcome.NotModelled(MutationOpen.ConversionNotRecorded, $"Memo AppendChunk cumulative length {existingUnits + chars.Length} exceeds 30-bit LVAL limit ({MaxMemoUnits} UTF-16 units)");
        }
        if (_validateOnSet[targetOrdinal] && _table.Semantics.Columns[targetOrdinal].Rule is { } rule)
        {
            FlushStagedChunk(targetOrdinal);
            string combined = chunkStarted
                && _cells[targetOrdinal].State != CellState.Unset
                && _cells[targetOrdinal].Value is { Kind: NativeKind.Text, Text: { } prev }
                ? string.Concat(prev, chars)
                : new string(chars);
            NativeValue proposed = new(NativeKind.Text) { Text = combined };
            _candidate.Provisional(targetOrdinal, proposed);
            EditOutcome checkedRule = Check(rule, _table.Semantics.Columns[targetOrdinal].QualifiedName, MutationErrorSource.Field);
            _candidate.Provisional(-1, default);
            if (!checkedRule.Succeeded)
            {
                if (checkedRule.Open != MutationOpen.None)
                {
                    _hadNotModelledRefusal = true;
                }
                return checkedRule;
            }
            ref EditCell validatedCell = ref _cells[targetOrdinal];
            validatedCell.State = CellState.Accepted;
            validatedCell.Value = proposed;
            validatedCell.Assigned = true;
            return EditOutcome.Ok;
        }
        _stagedMemoChunks ??= new SegmentedCharBuffer?[_cells.Length];
        if (!chunkStarted)
        {
            var replacement = new SegmentedCharBuffer();
            try
            {
                replacement.Append(chars);
            }
            catch
            {
                replacement.Release();
                throw;
            }
            SegmentedCharBuffer? previous = _stagedMemoChunks[targetOrdinal];
            _stagedMemoChunks[targetOrdinal] = replacement;
            previous?.Release();
        }
        else if (_stagedMemoChunks[targetOrdinal] is { } existing)
        {
            existing.Append(chars);
        }
        else if (_cells[targetOrdinal].State != CellState.Unset
            && _cells[targetOrdinal].Value is { Kind: NativeKind.Text, Text: { } prev })
        {
            var buf = new SegmentedCharBuffer();
            try
            {
                buf.Append(prev.AsSpan());
                buf.Append(chars);
            }
            catch
            {
                buf.Release();
                throw;
            }
            _stagedMemoChunks[targetOrdinal] = buf;
        }
        else
        {
            var buf = new SegmentedCharBuffer();
            try
            {
                buf.Append(chars);
            }
            catch
            {
                buf.Release();
                throw;
            }
            _stagedMemoChunks[targetOrdinal] = buf;
        }
        ref EditCell cell = ref _cells[targetOrdinal];
        cell.State = CellState.Accepted;
        cell.Value = new NativeValue(NativeKind.Text) { Text = string.Empty };
        cell.Assigned = true;
        return EditOutcome.Ok;
    }

    /// <summary>
    /// Amortized O(chunk) OLE <c>AppendChunk</c> staging (Wave 6: FMT-05/COM-14; Wave 17D: pooled segments):
    /// accumulates chunks in a per-column <see cref="SegmentedByteBuffer"/> backed by <see cref="ArrayPool{T}"/>
    /// without geometric doubling copies, materializing lazily on <see cref="Read"/>, <see cref="CandidateValue"/>, or
    /// <see cref="Update"/> while preserving ValidateOnSet rules and Discard/CancelUpdate semantics.
    /// </summary>
    public EditOutcome AppendBinaryChunk(ColumnDescriptor column, ReadOnlySpan<byte> bytes, bool chunkStarted)
    {
        if (!Updatable)
        {
            return EditOutcome.Fail(MutationError.ReadOnly, MutationErrorSource.Field);
        }
        if (Mode == EditMode.None)
        {
            return EditOutcome.Fail(MutationError.NoEdit, MutationErrorSource.Field);
        }
        int targetOrdinal = ResolveColumnOrdinal(column);
        ColumnDescriptor targetColumn = _table.Semantics.Table.Columns[targetOrdinal];
        if (targetColumn.CalculatedResultType is not null
            || _table.Semantics.Columns[targetOrdinal].CalculatedStatus != CalculatedBindStatus.None
            || (targetColumn.ExtendedFlags & 0xC0) != 0)
        {
            return EditOutcome.Fail(MutationError.ReadOnlyCalculatedField, MutationErrorSource.Field);
        }
        if (targetColumn.TypeCode != NativeTypes.Ole)
        {
            return EditOutcome.NotModelled(MutationOpen.ColumnType, $"AppendBinaryChunk on non-OLE column '{targetColumn.Name}'");
        }
        if (bytes.IsEmpty)
        {
            if (chunkStarted)
            {
                return EditOutcome.Ok;
            }
            ClearStagedChunk(targetOrdinal);
            ref EditCell nullCell = ref _cells[targetOrdinal];
            nullCell.State = CellState.Accepted;
            nullCell.Value = NativeValue.Null;
            nullCell.Assigned = true;
            return EditOutcome.Ok;
        }
        const int MaxBinaryBytes = 0x3FFF_FFFF; // 30-bit LVAL byte length limit
        long existingBytes = 0;
        if (chunkStarted)
        {
            if (_stagedBinaryChunks?[targetOrdinal] is { } existingMs)
            {
                existingBytes = existingMs.Length;
            }
            else if (_cells[targetOrdinal].State != CellState.Unset
                && _cells[targetOrdinal].Value is { Kind: NativeKind.LongBinary, Bytes: { Length: > 0 } existingArr })
            {
                existingBytes = existingArr.Length;
            }
        }
        if (existingBytes + bytes.Length > MaxBinaryBytes)
        {
            _hadNotModelledRefusal = true;
            return EditOutcome.NotModelled(MutationOpen.ConversionNotRecorded, $"OLE AppendChunk cumulative length {existingBytes + bytes.Length} exceeds 30-bit LVAL limit ({MaxBinaryBytes} bytes)");
        }
        if (_validateOnSet[targetOrdinal] && _table.Semantics.Columns[targetOrdinal].Rule is { } rule)
        {
            FlushStagedChunk(targetOrdinal);
            byte[] combined;
            if (chunkStarted
                && _cells[targetOrdinal].State != CellState.Unset
                && _cells[targetOrdinal].Value is { Kind: NativeKind.LongBinary, Bytes: { Length: > 0 } prev })
            {
                combined = new byte[prev.Length + bytes.Length];
                prev.CopyTo(combined, 0);
                bytes.CopyTo(combined.AsSpan(prev.Length));
            }
            else
            {
                combined = bytes.ToArray();
            }
            NativeValue proposed = new(NativeKind.LongBinary) { Bytes = combined };
            _candidate.Provisional(targetOrdinal, proposed);
            EditOutcome checkedRule = Check(rule, _table.Semantics.Columns[targetOrdinal].QualifiedName, MutationErrorSource.Field);
            _candidate.Provisional(-1, default);
            if (!checkedRule.Succeeded)
            {
                if (checkedRule.Open != MutationOpen.None)
                {
                    _hadNotModelledRefusal = true;
                }
                return checkedRule;
            }
            ref EditCell validatedCell = ref _cells[targetOrdinal];
            validatedCell.State = CellState.Accepted;
            validatedCell.Value = proposed;
            validatedCell.Assigned = true;
            return EditOutcome.Ok;
        }
        _stagedBinaryChunks ??= new SegmentedByteBuffer?[_cells.Length];
        if (!chunkStarted)
        {
            var replacement = new SegmentedByteBuffer();
            try
            {
                replacement.Append(bytes);
            }
            catch
            {
                replacement.Release();
                throw;
            }
            SegmentedByteBuffer? previous = _stagedBinaryChunks[targetOrdinal];
            _stagedBinaryChunks[targetOrdinal] = replacement;
            previous?.Release();
        }
        else if (_stagedBinaryChunks[targetOrdinal] is { } existing)
        {
            existing.Append(bytes);
        }
        else if (_cells[targetOrdinal].State != CellState.Unset
            && _cells[targetOrdinal].Value is { Kind: NativeKind.LongBinary, Bytes: { Length: > 0 } prev })
        {
            var buf = new SegmentedByteBuffer();
            try
            {
                buf.Append(prev);
                buf.Append(bytes);
            }
            catch
            {
                buf.Release();
                throw;
            }
            _stagedBinaryChunks[targetOrdinal] = buf;
        }
        else
        {
            var buf = new SegmentedByteBuffer();
            try
            {
                buf.Append(bytes);
            }
            catch
            {
                buf.Release();
                throw;
            }
            _stagedBinaryChunks[targetOrdinal] = buf;
        }
        ref EditCell cell = ref _cells[targetOrdinal];
        cell.State = CellState.Accepted;
        cell.Value = new NativeValue(NativeKind.LongBinary) { Bytes = [] };
        cell.Assigned = true;
        return EditOutcome.Ok;
    }

    private void ClearAllStagedChunks()
    {
        if (_stagedMemoChunks is not null)
        {
            for (int i = 0; i < _stagedMemoChunks.Length; i++)
            {
                if (_stagedMemoChunks[i] is { } buf)
                {
                    buf.Release();
                    _stagedMemoChunks[i] = null;
                }
            }
        }
        if (_stagedBinaryChunks is not null)
        {
            for (int i = 0; i < _stagedBinaryChunks.Length; i++)
            {
                if (_stagedBinaryChunks[i] is { } buf)
                {
                    buf.Release();
                    _stagedBinaryChunks[i] = null;
                }
            }
        }
    }

    private void ClearStagedChunk(int ordinal)
    {
        if (_stagedMemoChunks is not null && _stagedMemoChunks[ordinal] is { } memoBuf)
        {
            memoBuf.Release();
            _stagedMemoChunks[ordinal] = null;
        }
        if (_stagedBinaryChunks is not null && _stagedBinaryChunks[ordinal] is { } buf)
        {
            buf.Release();
            _stagedBinaryChunks[ordinal] = null;
        }
    }

    private void FlushStagedChunk(int ordinal)
    {
        if (_stagedMemoChunks is not null && _stagedMemoChunks[ordinal] is { } memoBuf)
        {
            string text = memoBuf.ToStringAndRelease();
            _stagedMemoChunks[ordinal] = null;
            _cells[ordinal].Value = new NativeValue(NativeKind.Text) { Text = text };
        }
        if (_stagedBinaryChunks is not null && _stagedBinaryChunks[ordinal] is { } buf)
        {
            byte[] bytes = buf.ToArrayAndRelease();
            _stagedBinaryChunks[ordinal] = null;
            _cells[ordinal].Value = new NativeValue(NativeKind.LongBinary) { Bytes = bytes };
        }
    }

    private void FlushAllStagedChunks()
    {
        if (_stagedMemoChunks is not null)
        {
            for (int i = 0; i < _stagedMemoChunks.Length; i++)
            {
                if (_stagedMemoChunks[i] is { } memoBuf)
                {
                    _cells[i].Value = new NativeValue(NativeKind.Text) { Text = memoBuf.ToStringAndRelease() };
                    _stagedMemoChunks[i] = null;
                }
            }
        }
        if (_stagedBinaryChunks is not null)
        {
            for (int i = 0; i < _stagedBinaryChunks.Length; i++)
            {
                if (_stagedBinaryChunks[i] is { } buf)
                {
                    _cells[i].Value = new NativeValue(NativeKind.LongBinary) { Bytes = buf.ToArrayAndRelease() };
                    _stagedBinaryChunks[i] = null;
                }
            }
        }
    }

    /// <summary>
    /// Chunked UTF-16 character accumulator backed by <see cref="ArrayPool{T}"/> segments (Wave 21A): mirrors
    /// <see cref="SegmentedByteBuffer"/> so repeated Memo <c>AppendChunk</c> calls avoid <see cref="StringBuilder"/>
    /// heap chunk retention (~256 KiB per 256 KiB Memo) while returning every rented segment on
    /// <see cref="ToStringAndRelease"/> or <see cref="Release"/>, including on exception.
    /// </summary>
    private sealed class SegmentedCharBuffer
    {
        private const int MinAdditionalSegmentChars = 2_048;
        private const int MaxPooledSegmentChars = 32_768;

        private readonly List<(char[] Buffer, int Length)> _segments = [];
        private int _totalLength;

        public int Length => _totalLength;

        public void Append(ReadOnlySpan<char> chars)
        {
            if (chars.IsEmpty)
            {
                return;
            }
            int firstTake = 0;
            int lastIndex = _segments.Count - 1;
            if (lastIndex >= 0)
            {
                (char[] tailBuf, int tailUsed) = _segments[lastIndex];
                int space = tailBuf.Length - tailUsed;
                if (space >= chars.Length)
                {
                    chars.CopyTo(tailBuf.AsSpan(tailUsed, chars.Length));
                    _segments[lastIndex] = (tailBuf, tailUsed + chars.Length);
                    _totalLength += chars.Length;
                    return;
                }
                firstTake = space;
            }
            int remaining = chars.Length - firstTake;
            int desired;
            if (_segments.Count == 0)
            {
                desired = Math.Max(256, remaining);
            }
            else
            {
                int prevClamped = Math.Min(MaxPooledSegmentChars, _segments[lastIndex].Buffer.Length);
                int nextBucket = Math.Min(MaxPooledSegmentChars, Math.Max(MinAdditionalSegmentChars, prevClamped * 2));
                desired = Math.Max(remaining, nextBucket);
            }
            _segments.EnsureCapacity(_segments.Count + 1);
            char[] rented = ArrayPool<char>.Shared.Rent(desired);
            try
            {
                chars[firstTake..].CopyTo(rented.AsSpan(0, remaining));
                _segments.Add((rented, remaining));
                if (firstTake > 0)
                {
                    (char[] tailBuf, int tailUsed) = _segments[lastIndex];
                    chars[..firstTake].CopyTo(tailBuf.AsSpan(tailUsed, firstTake));
                    _segments[lastIndex] = (tailBuf, tailUsed + firstTake);
                }
                _totalLength += chars.Length;
            }
            catch
            {
                ArrayPool<char>.Shared.Return(rented);
                throw;
            }
        }

        public string ToStringAndRelease()
        {
            string result = _totalLength == 0
                ? string.Empty
                : string.Create(_totalLength, _segments, static (dest, segments) =>
                {
                    int offset = 0;
                    for (int i = 0; i < segments.Count; i++)
                    {
                        (char[] buf, int used) = segments[i];
                        if (used > 0)
                        {
                            buf.AsSpan(0, used).CopyTo(dest.Slice(offset, used));
                            offset += used;
                        }
                    }
                });
            // Release only after successful materialization so a failed string.Create (e.g. OOM) preserves the
            // accepted staged Memo content for retry, CancelUpdate, or disposal (Astra Wave 21 M4).
            Release();
            return result;
        }

        public void Release()
        {
            for (int i = 0; i < _segments.Count; i++)
            {
                ArrayPool<char>.Shared.Return(_segments[i].Buffer);
            }
            _segments.Clear();
            _totalLength = 0;
        }
    }

    /// <summary>
    /// Chunked byte accumulator backed by <see cref="ArrayPool{T}"/> segments (Wave 17D): eliminates
    /// <see cref="MemoryStream"/> geometric doubling copies during repeated <c>AppendChunk</c> calls on large OLE
    /// payloads while returning every rented segment on <see cref="ToArrayAndRelease"/> or <see cref="Release"/>.
    /// </summary>
    private sealed class SegmentedByteBuffer
    {
        private const int MinAdditionalSegmentBytes = 4_096;
        private const int MaxPooledSegmentBytes = 65_536;

        private readonly List<(byte[] Buffer, int Length)> _segments = [];
        private int _totalLength;

        public int Length => _totalLength;

        public void Append(ReadOnlySpan<byte> bytes)
        {
            if (bytes.IsEmpty)
            {
                return;
            }
            int firstTake = 0;
            int lastIndex = _segments.Count - 1;
            if (lastIndex >= 0)
            {
                (byte[] tailBuf, int tailUsed) = _segments[lastIndex];
                int space = tailBuf.Length - tailUsed;
                if (space >= bytes.Length)
                {
                    bytes.CopyTo(tailBuf.AsSpan(tailUsed, bytes.Length));
                    _segments[lastIndex] = (tailBuf, tailUsed + bytes.Length);
                    _totalLength += bytes.Length;
                    return;
                }
                firstTake = space;
            }
            int remaining = bytes.Length - firstTake;
            int desired;
            if (_segments.Count == 0)
            {
                desired = Math.Max(256, remaining);
            }
            else
            {
                int prevClamped = Math.Min(MaxPooledSegmentBytes, _segments[lastIndex].Buffer.Length);
                int nextBucket = Math.Min(MaxPooledSegmentBytes, Math.Max(MinAdditionalSegmentBytes, prevClamped * 2));
                desired = Math.Max(remaining, nextBucket);
            }
            _segments.EnsureCapacity(_segments.Count + 1);
            byte[] rented = ArrayPool<byte>.Shared.Rent(desired);
            try
            {
                bytes[firstTake..].CopyTo(rented.AsSpan(0, remaining));
                _segments.Add((rented, remaining));
                if (firstTake > 0)
                {
                    (byte[] tailBuf, int tailUsed) = _segments[lastIndex];
                    bytes[..firstTake].CopyTo(tailBuf.AsSpan(tailUsed, firstTake));
                    _segments[lastIndex] = (tailBuf, tailUsed + firstTake);
                }
                _totalLength += bytes.Length;
            }
            catch
            {
                ArrayPool<byte>.Shared.Return(rented);
                throw;
            }
        }

        public byte[] ToArrayAndRelease()
        {
            byte[] result = _totalLength == 0 ? [] : new byte[_totalLength];
            int offset = 0;
            for (int i = 0; i < _segments.Count; i++)
            {
                (byte[] buf, int used) = _segments[i];
                if (used > 0)
                {
                    Buffer.BlockCopy(buf, 0, result, offset, used);
                    offset += used;
                }
                ArrayPool<byte>.Shared.Return(buf);
            }
            _segments.Clear();
            _totalLength = 0;
            return result;
        }

        public void Release()
        {
            for (int i = 0; i < _segments.Count; i++)
            {
                ArrayPool<byte>.Shared.Return(_segments[i].Buffer);
            }
            _segments.Clear();
            _totalLength = 0;
        }
    }

    /// <summary>
    /// Map <paramref name="column"/> to its slot in <see cref="_table"/>'s compiled semantics, falling back to
    /// <see cref="ColumnDescriptor.PhysicalNumber"/> when a deferred <c>Field.OrdinalPosition</c> reorder changed display
    /// ordinals between SQL binding and cached edit-context metadata (evidence/r-fmt-1/create-accdb-ordinal,
    /// evidence/r-fmt-1/create-mdb-ordinal).
    /// </summary>
    private int ResolveColumnOrdinal(ColumnDescriptor column)
    {
        IReadOnlyList<ColumnDescriptor> cols = _table.Semantics.Table.Columns;
        if ((uint)column.Ordinal < (uint)cols.Count && cols[column.Ordinal].PhysicalNumber == column.PhysicalNumber)
        {
            return column.Ordinal;
        }
        for (int i = 0; i < cols.Count; i++)
        {
            if (cols[i].PhysicalNumber == column.PhysicalNumber)
            {
                return i;
            }
        }
        return column.Ordinal;
    }

    /// <summary>Directly stages an already-validated native value (used by catalog-level flat-table helpers such as VersionHistory and Attachment).</summary>
    public EditOutcome AssignNative(ColumnDescriptor column, NativeValue value)
    {
        if (!Updatable)
        {
            return EditOutcome.Fail(MutationError.ReadOnly, MutationErrorSource.Field);
        }
        if (Mode == EditMode.None)
        {
            return EditOutcome.Fail(MutationError.NoEdit, MutationErrorSource.Field);
        }
        int nativeOrd = ResolveColumnOrdinal(column);
        ClearStagedChunk(nativeOrd);
        ref EditCell cell = ref _cells[nativeOrd];
        cell.State = CellState.Accepted;
        cell.Value = value;
        cell.Assigned = true;
        return EditOutcome.Ok;
    }

    /// <summary>Returns the current 1-based Int32 FK ID for a complex column in AddNew/Edit, reusing any row-level sibling complex FK ID or allocating one sequentially if all complex columns on the row are Unset or Null.</summary>
    public int? EnsureComplexColumnId(ColumnDescriptor column)
    {
        if (Mode == EditMode.None || column.TypeCode != NativeTypes.Complex)
        {
            return null;
        }
        ref EditCell cell = ref _cells[ResolveColumnOrdinal(column)];
        if (cell.State != CellState.Unset && cell.Value.Kind == NativeKind.Long && cell.Value.Integer > 0)
        {
            return (int)cell.Value.Integer;
        }
        // R-COMPLEX-1 (evidence/r-q79-ready-gate/complex-child-delete-and-attachment-put f910b433a2.a1;
        // evidence/r-q79-ready-gate/compact-complex-autonumber-discriminator c152f0be3f.a1 TMulti):
        // ACE 16 shares one row-level complex FK ID across all complex columns of the same parent row.
        foreach (ColumnSemantics colSem in _table.Semantics.Columns)
        {
            if (colSem.Column.TypeCode == NativeTypes.Complex)
            {
                EditCell sibling = _cells[colSem.Column.Ordinal];
                if (sibling.State != CellState.Unset && sibling.Value.Kind == NativeKind.Long && sibling.Value.Integer > 0)
                {
                    int sharedId = (int)sibling.Value.Integer;
                    cell.State = CellState.Accepted;
                    cell.Value = new NativeValue(NativeKind.Long) { Integer = sharedId, Bits = unchecked((uint)sharedId) };
                    cell.Assigned = true;
                    return sharedId;
                }
            }
        }
        PrivateOverlay? seen = _table.Writer is { } w ? _workspace.OverlayOf(w.File) : null;
        int floor = ReadLiveComplexAutoNumberFloor(seen);
        int maxExisting = 0;
        foreach (ColumnSemantics colSem in _table.Semantics.Columns)
        {
            if (colSem.Column.TypeCode == NativeTypes.Complex)
            {
                int colMax = _table.Writer?.MaxInt32ColumnValue(colSem.Column, seen) ?? 0;
                if (colMax > maxExisting)
                {
                    maxExisting = colMax;
                }
            }
        }
        int nextId = Math.Max(floor, maxExisting) + 1;
        cell.State = CellState.Accepted;
        cell.Value = new NativeValue(NativeKind.Long) { Integer = nextId, Bits = unchecked((uint)nextId) };
        cell.Assigned = true;
        return nextId;
    }

    private int ReadLiveComplexAutoNumberFloor(PrivateOverlay? seen)
    {
        int floor = _table.Writer is { } cw
            ? unchecked((int)cw.ReadLiveComplexAutoNumber(seen))
            : unchecked((int)_table.Semantics.Table.ComplexAutoNumber);
        if (_table.Writer is { } w)
        {
            uint tdefPage = _table.Semantics.Table.FirstPage;
            IReadOnlyList<PageEdit> deferred = _workspace.PeekDeferredCloseEdits(w.File);
            for (int i = 0; i < deferred.Count; i++)
            {
                if (deferred[i].Page == tdefPage
                    && deferred[i].Delta is TableDefCountsDelta { ComplexAutoNumberFloor: uint df })
                {
                    int deferredFloor = unchecked((int)df);
                    if (deferredFloor > floor)
                    {
                        floor = deferredFloor;
                    }
                }
            }
        }
        return floor;
    }

    /// <summary>
    /// Update (II-07 §§13, 15–16; II-10 §21 F-91 "Update candidate row"): the checks in ACE's order (CUR-EDIT, edit-validation-order:
    /// Required 3314 before the field rule 3316 before the unique index 3022; assignment order does not change it; with two
    /// failing rules the field declared first reports, mut-declaration-order), then the operation frame (3003 at depth 6
    /// and 7, nest-depth-recordset-writes) and the accepted change. A failure keeps EditMode and the buffer.
    /// <paramref name="type"/> must be dbUpdateRegular (1) and <paramref name="force"/> False, else 3001 (update-arguments).
    /// </summary>
    public UpdateOutcome Update(int type = 1, bool force = false)
    {
        LastUpdatePersistedCheckAutoNumber = false;
        UpdateOutcome outcome = UpdateCore(type, force);
        if (outcome.Open != MutationOpen.None)
        {
            _hadNotModelledRefusal = true;
        }
        return outcome;
    }

    private UpdateOutcome UpdateCore(int type, bool force)
    {
        if (!Updatable)
        {
            return Fail(MutationError.NotSupported);
        }
        if (Mode == EditMode.None)
        {
            return type == 1 && !force ? Fail(MutationError.NoEdit) : new UpdateOutcome(null, MutationOpen.CheckOrder, "Update with an invalid argument and no edit: which error ACE gives first is not recorded");
        }
        if (type != 1 || force)
        {
            return Fail(MutationError.InvalidArgument);
        }
        FlushAllStagedChunks();
        MutationSemantics s = _table.Semantics;
        if (_table.HasRelationships && _table.Relationships is null)
        {
            return new UpdateOutcome(null, MutationOpen.Relationship, $"{s.TableName} takes part in a relationship (W-05/fk-cascades)");
        }
        if (Mode == EditMode.AddNew && _cursor is PopulationCursor pop)
        {
            if (pop.IsPartiallyPopulated)
            {
                return new UpdateOutcome(null, MutationOpen.DynasetKeysetPopulation, $"AddNew+Update on a partially populated dynaset (RecordCount {pop.RecordCount}, incomplete) is not recorded (R-CURSOR-1 CUR-POP Open)");
            }
            if (_table.Writer is { } formatWriter)
            {
                PrivateOverlay? overlay = _workspace.OverlayOf(formatWriter.File);
                if (formatWriter.IsJet4Mdb(overlay) && (formatWriter.LiveRowCount(overlay) > 500 || pop.RecordCount > 500))
                {
                    return new UpdateOutcome(null, MutationOpen.DynasetKeysetPopulation, "AddNew+Update on an MDB dynaset over 500 rows is not recorded (R-CURSOR-1 CUR-POP Open)");
                }
            }
        }

        if (s.HasCalculatedColumns)
        {
            if (ComputeCalculatedColumns(s, out NativeValue[]? calculated) is { } calcFailure)
            {
                return calcFailure;
            }
            _computedCalculated = calculated;
        }
        try
        {
            return UpdateCoreWithCalculated(s);
        }
        finally
        {
            _computedCalculated = null;
        }
    }

    private UpdateOutcome? ComputeCalculatedColumns(MutationSemantics s, out NativeValue[]? calculated)
    {
        calculated = new NativeValue[_cells.Length];
        NativeValue[]? previous = _computedCalculated;
        _computedCalculated = calculated;
        try
        {
            // Evaluate in topological dependency order (evidence/r-q81-ready-gate/chained-calc-column-and-zero-len-ole-accdb
            // 0ed0144840.a1) while _computedCalculated is bound so downstream chained calculated columns read freshly
            // computed upstream values through _candidate.
            IReadOnlyList<int> order = s.CalculatedEvaluationOrder;
            for (int k = 0; k < order.Count; k++)
            {
                int i = order[k];
                ColumnSemantics cs = s.Columns[i];
                if (cs.CalculatedExpressionText is null && cs.Column.CalculatedResultType is null)
                {
                    continue;
                }
                if (cs.CalculatedStatus == CalculatedBindStatus.InvalidExpression)
                {
                    if ((cs.Column.ExtendedFlags & 0x80) == 0)
                    {
                        // evidence/r-q88-ready-gate/calc-append-after-drop-and-broken-insert-accdb (862886c39b.a1
                        // call 80 & p4 page 46) and evidence/r-cplx-rebuild/calc-schema-change (c1a2d8eff3.a1 call 120):
                        // once a schema change clears bit 0x80 on a broken calculated column (ExtendedFlags 0xC0 -> 0x40),
                        // INSERT (AddNew) skips evaluating it and stores raw NULL (0 bytes, null-bitmap bit 0) while
                        // SELECT referencing the broken column still raises 3883.
                        if (Mode == EditMode.AddNew && cs.Column.CalculatedResultType != NativeTypes.Memo)
                        {
                            calculated[i] = NativeValue.Null;
                            continue;
                        }
                        calculated = null;
                        return new UpdateOutcome(
                            null,
                            MutationOpen.ColumnType,
                            $"NotModelled.UpdateInvalidatedCalculatedColumn: {(Mode == EditMode.AddNew ? "INSERT of invalidated Memo" : "UPDATE on")} calculated column '{cs.Column.Name}' (ExtendedFlags=0x{cs.Column.ExtendedFlags:X2}) is not recorded");
                    }
                    calculated = null;
                    return Fail(MutationError.InvalidCalculatedExpression);
                }
                if (cs.CalculatedStatus != CalculatedBindStatus.Admitted || cs.Calculated is null)
                {
                    calculated = null;
                    return new UpdateOutcome(null, MutationOpen.ColumnType, cs.CalculatedStatusDetail ?? $"calculated column '{cs.Column.Name}' cannot be evaluated");
                }
                if ((cs.Column.ExtendedFlags & 0x80) == 0)
                {
                    calculated = null;
                    return new UpdateOutcome(
                        null,
                        MutationOpen.ColumnType,
                        $"NotModelled.RevalidatedCalculatedColumn: writing to calculated column '{cs.Column.Name}' with cleared validity flag (ExtendedFlags=0x{cs.Column.ExtendedFlags:X2}) after dependency restoration is not recorded");
                }
                if (cs.Column.CalculatedResultType is not byte resultType)
                {
                    calculated = null;
                    return new UpdateOutcome(null, MutationOpen.ColumnType, $"NotModelled.CalculatedResultType: calculated column '{cs.Column.Name}' has no bound ResultType");
                }
                bool allowsInlineError = resultType is not (NativeTypes.Memo or NativeTypes.Ole);
                if (!cs.Calculated.TryEvaluate(_candidate, out NativeVariant evalValue, out int? aceError, out string? notModelled))
                {
                    int? inlineError = aceError switch
                    {
                        6 or 11 or 13 => aceError,
                        3464 => 13,
                        _ => null,
                    };
                    if (allowsInlineError && inlineError is { } errCode)
                    {
                        calculated[i] = NativeValue.OfCalculatedError(errCode);
                        continue;
                    }
                    calculated = null;
                    return new UpdateOutcome(
                        null,
                        MutationOpen.ColumnType,
                        notModelled ?? $"NotModelled.CalculatedEvaluationError: calculated column '{cs.Column.Name}' failed with ACE runtime error {aceError}");
                }
                ConversionResult converted = AssignmentConversion.ConvertCalculated(evalValue, resultType, _table.Lcid, out int? convError);
                if (!converted.Succeeded)
                {
                    if (allowsInlineError && convError is 6 or 11 or 13)
                    {
                        calculated[i] = NativeValue.OfCalculatedError(convError.Value);
                        continue;
                    }
                    calculated = null;
                    return new UpdateOutcome(
                        null,
                        MutationOpen.ColumnType,
                        $"NotModelled.CalculatedEvaluationError: converting {evalValue.Type} to ResultType {resultType} for '{cs.Column.Name}'");
                }
                calculated[i] = converted.Value;
            }
            return null;
        }
        finally
        {
            _computedCalculated = previous;
        }
    }

    private UpdateOutcome UpdateCoreWithCalculated(MutationSemantics s)
    {
        // The checks of the candidate row (II-10 §21 F-91 "Scheduled field and row checks"), each class reporting its
        // first failure in declaration order. ACE's order is qualified along Required (3314), field rule
        // (3316/3317, 3802), unique index (3022) (CUR-EDIT, edit-validation-order), and on a parent-key UPDATE whose
        // new key collides with the PK while children still reference the old key, parent RI (3200) beats PK (3022)
        // (evidence/r-dao-1-err-1/err-partial-constraint call 45, `UPDATE T SET ID = ID + 1` with dbFailOnError).
        // Zero-length text (3315), the table rule, SQL CHECK constraints (3317 / ADO 3316), a Null in a Null-refusing
        // index (3058), and child RI (3201) are each recorded alone. So the earliest failing class of the Recorded
        // chain decides when every other failing class comes after it in the chain, and parent 3200 decides over 3022;
        // any other combination is named, as is a failing check at depth 6 or 7, where the order of 3003 against the
        // checks is not recorded.
        Span<UpdateOutcome> stages = [RequiredCheck(), ZeroLengthCheck(out int zeroLengthColumn), FieldRuleChecks(out int fieldRuleColumn), TableRuleCheck(), CheckConstraintCheck(), default, default, default];
        (stages[5], int? nullRefusingPhysical, stages[6], int? refusingPhysical, bool refusingIsPrimary) = IndexChecks();
        IReadOnlyList<CascadeStep>? cascades = null;
        stages[7] = RelationshipUpdateCheck(out cascades);
        bool sameZeroLengthAndFieldRuleColumn = zeroLengthColumn >= 0 && zeroLengthColumn == fieldRuleColumn;
        UpdateOutcome? decided = Decide(stages, Mode == EditMode.Edit && refusingIsPrimary, sameZeroLengthAndFieldRuleColumn, out int winningStage);
        if (decided is { } failure)
        {
            if (!failure.Succeeded && _workspace.Depth > TransactionCoordinator.MaxWriteDepth)
            {
                return new UpdateOutcome(null, MutationOpen.CheckOrder, $"a check fails ({failure.Error?.Number}) at depth {_workspace.Depth}, where an Update also meets 3003");
            }
            if (Mode == EditMode.AddNew
                && s.HasCheckConstraints
                && s.AutoNumber is { } expAutoCheck
                && _cells[expAutoCheck.Ordinal].Assigned
                && failure.Error is { } expFailError
                && winningStage != CheckStage)
            {
                return new UpdateOutcome(
                    null,
                    MutationOpen.Rule,
                    $"CHECK constraint {DescribeCheckConstraints(s)} on {s.TableName}: explicit assignment to AutoNumber column '{expAutoCheck.Name}' failing a non-CHECK stage ({expFailError.Number}) is not recorded");
            }
            if (Mode == EditMode.AddNew
                && _workspace.InAutocommitFailOnErrorStatementLevel
                && winningStage == CheckStage
                && failure.Error?.Number == MutationError.RuleWithoutText
                && !_workspace.HasStatementAcceptedChanges)
            {
                return new UpdateOutcome(
                    null,
                    MutationOpen.Rule,
                    $"CHECK constraint {DescribeCheckConstraints(s)} on {s.TableName}: first-row CHECK refusal in multi-row INSERT ... SELECT is not recorded");
            }
            // R-FMT-2 II-05, R-TXN-1 TXN-STMT, R-CRASH-1 CRASH-ORDER (evidence/r-q-fmt-sort/dc-rules-accdb,
            // evidence/r-q10-commit-counter-edits, evidence/r-q18-statements/ins-dup-plain, ins-dup-plain-txn,
            // ins-dup-fail, ins-dup-fail-txn, evidence/r-q27-autonumber-txn/exp-pk-dup-10, exp-pk-dup-5,
            // exp-uk-dup-40, exp-uk-dup-5): a refused 3022 unique insert on AddNew persists UniqueEntryCount
            // increments of physical indexes strictly before the refusing index and the AutoNumber floor, and outside a
            // SQL statement commits immediately (+1 on ACCDB page 0 offset 3586); inside a SQL statement it folds
            // non-empty TableDef edits into the statement's or transaction's single write group, and writes nothing when
            // no TableDef word changes (evidence/r-err-1b/con-pk-duplicate-insert,
            // evidence/r-fix-cursor-dao/con-pk-duplicate-insert-failonerror). An explicit AutoNumber under unit increment
            // refused as a duplicate of the AutoNumber's own primary key reseeds the counter to it, also downward or when
            // equal (writing +1 on page 0 even when the word stays equal, exp-pk-dup-10; evidence/r-q-expr-sql/act-ins-autonumber
            // seq 349 and 441, evidence/r-q-fmt-sort/auto-cancel-fail-accdb seq 257 and 283, evidence/r-sql-2-3/act-ins-defaults
            // seq 81 and 91, exp-pk-dup-5); a single-row autocommit ACCDB SQL INSERT with an explicit AutoNumber refused
            // by a secondary unique index writes two groups (+2 on page 0): the AutoNumber reseed first, then prior-index
            // UniqueEntryCount increments (exp-uk-dup-40, exp-uk-dup-5). Non-unit increments and unrecorded non-PK
            // shapes stay refused with MutationOpen.AutoNumberReseed.
            if (failure.Error?.Number == MutationError.Duplicate
                && Mode == EditMode.AddNew
                && refusingPhysical is int refPhys
                && _table.Writer is { } refuseWriter
                && _workspace.Publisher is not null)
            {
                var candidateValues = new NativeValue[_cells.Length];
                for (int i = 0; i < candidateValues.Length; i++)
                {
                    candidateValues[i] = CandidateValue(i);
                }
                bool reseedRefuseAuto = false;
                bool twoGroupNonPkReseed = false;
                uint? autoFloor = null;
                if (s.AutoNumber is { } autoCol && candidateValues[autoCol.Ordinal].Kind == NativeKind.Long)
                {
                    if (_cells[autoCol.Ordinal].Assigned)
                    {
                        bool allowNonPkSingleRowAccdb = _workspace.InStatement
                            && _workspace.Depth == 0
                            && _workspace.OverlayOf(refuseWriter.File) is null
                            && refuseWriter.IsAccdb(null)
                            && refPhys > 0;
                        bool allowNonPkStatement = (_workspace.InAutocommitFailOnErrorStatementLevel
                                && (refuseWriter.IsAccdb(_workspace.OverlayOf(refuseWriter.File))
                                    || refuseWriter.IsJet4Mdb(_workspace.OverlayOf(refuseWriter.File)))
                                && refPhys > 0)
                            || (_workspace.InExplicitTxnFailOnErrorStatementLevel
                                && refuseWriter.IsAccdb(_workspace.OverlayOf(refuseWriter.File))
                                && refPhys > 0
                                && !_workspace.HasStatementGlobalMapAllocation(refuseWriter.File));
                        if (CheckExplicitAutoNumberReseed(
                                s.TableName,
                                candidateValues[autoCol.Ordinal].Integer,
                                _table.Counter,
                                refusingIsPrimary,
                                IsKeyOf(refPhys, autoCol),
                                allowNonPkSingleRowAccdb || allowNonPkStatement) is { } reseedOpen)
                        {
                            return reseedOpen;
                        }
                        reseedRefuseAuto = true;
                        twoGroupNonPkReseed = allowNonPkSingleRowAccdb && (!refusingIsPrimary || !IsKeyOf(refPhys, autoCol));
                    }
                    autoFloor = AutoNumberFloor(candidateValues[autoCol.Ordinal].Integer, reseedRefuseAuto);
                }
                if (twoGroupNonPkReseed && autoFloor is { } reseedFloor)
                {
                    // Group 1 (exp-uk-dup-40, exp-uk-dup-5, exp-sel-eq-uk-dup1-existing): commit the explicit AutoNumber reseed immediately (+1 on page 0).
                    CompiledChange reseedChange = refuseWriter.CompileAutoNumberAdvance(reseedFloor, _workspace.OverlayOf(refuseWriter.File), reseedAutoNumber: true);
                    if (reseedChange.Change is not { } reseedCompiled)
                    {
                        return new UpdateOutcome(null, MutationOpen.Publication, reseedChange.NotWritten);
                    }
                    (MutationOpen open1, string? detail1) = _workspace.PublishNonTransactional(
                        refuseWriter.File,
                        reseedCompiled.Edits,
                        reseedCompiled.Footprint,
                        CommitMode.Immediate,
                        ConflictSource,
                        out MutationError? pubError1);
                    if (pubError1 is not null)
                    {
                        return new UpdateOutcome(pubError1);
                    }
                    if (open1 != MutationOpen.None)
                    {
                        return new UpdateOutcome(null, open1, detail1);
                    }
                    // Group 2 (exp-uk-dup-40, exp-uk-dup-5, exp-sel-eq-uk-dup1-existing): stage prior-index UniqueEntryCount
                    // increments (e.g. PK +1) for EndStatement (+2 total on page 0).
                    CompiledChange priorChange = refuseWriter.CompileRefusedUniqueInsert(s, candidateValues, refPhys, autoNumberFloor: null, _workspace.OverlayOf(refuseWriter.File), reseedAutoNumber: false);
                    if (priorChange.Change is not { } priorCompiled)
                    {
                        return new UpdateOutcome(null, MutationOpen.Publication, priorChange.NotWritten);
                    }
                    (MutationOpen open2, string? detail2) = _workspace.RecordStatementSideEffect(
                        refuseWriter.File,
                        priorCompiled.Edits,
                        priorCompiled.Footprint,
                        ConflictSource,
                        out MutationError? pubError2,
                        targetHasAutoNumber: true);
                    if (pubError2 is not null)
                    {
                        return new UpdateOutcome(pubError2);
                    }
                    if (open2 != MutationOpen.None)
                    {
                        return new UpdateOutcome(null, open2, detail2);
                    }
                }
                else
                {
                    bool check3022SplitRollback = !_workspace.InStatement
                        && _workspace.Depth == 0
                        && s.AutoNumber is null
                        && refuseWriter.IsAccdb(_workspace.OverlayOf(refuseWriter.File));
                    IReadOnlyList<uint>? splitReserved = check3022SplitRollback
                        ? _workspace.SessionReservedPages(refuseWriter.File)
                        : null;
                    CompiledChange sideEffect = refuseWriter.CompileRefusedUniqueInsert(
                        s,
                        candidateValues,
                        refPhys,
                        autoFloor,
                        _workspace.OverlayOf(refuseWriter.File),
                        reseedRefuseAuto,
                        sessionReservedPages: splitReserved,
                        checkSplitRollback: check3022SplitRollback);
                    if (sideEffect.Change is not { } sideCompiled)
                    {
                        return new UpdateOutcome(null, MutationOpen.Publication, sideEffect.NotWritten);
                    }
                    MutationOpen open;
                    string? detail;
                    MutationError? pubError;
                    if (_workspace.InStatement)
                    {
                        // Jet 4 MDB statement Rollback 3022 side effects are recorded without an AutoNumber column on
                        // existing or new pages (noan-dup-row2-mdb-existing, noan-dup-row2-mdb-newpage), with an
                        // explicit unit-increment AutoNumber on existing or new pages (cxb6: rb-exp-an-existing-mdb,
                        // rb-exp-an-newpage-mdb), with a generated unit-increment AutoNumber taking a new page
                        // (ins-dup-fail-mdb), and for a single-row autocommit dbFailOnError statement whose generated
                        // unit-increment AutoNumber consumes its ticket on an existing page (r-q65-ready-gate/
                        // edit-publication-counter-and-rules-accdb-mdb q65-counter-idx.mdb calls 105-138).
                        // evidence/r-q75-lab-ready-gate/mdb-readonly-rollback-large-dynaset-and-lval-accdb (1ca78a405e.a1 calls 52-64):
                        // inside a depth-1 BeginTrans in a Jet 4 MDB, a single-row VALUES insert hitting 3022 after earlier
                        // accepted work on existing pages stages TableDef counter updates into the transaction overlay (0 bytes on disk before Rollback).
                        // evidence/r-txn-1/stmt-unique-middle-fail-d1-mdb (3ae613fae3.a1 #12) and
                        // evidence/r-txn-1b/implicit-unique-middle-nofail-mdb (bdb2b87848.a1 #7), backed by kept-page
                        // counters in r-q29-stmt-rollback-counters/noan-dup-row2-mdb-existing:
                        // Jet 4 MDB non-AutoNumber INSERT...SELECT hitting 3022 on an existing page stages TableDef
                        // counter side effects both inside depth-1 dbFailOnError and in depth-0 plain no-fail execution.
                        bool allowJet4MdbSideEffect = (_workspace.InAutocommitFailOnErrorStatementLevel
                                && (s.AutoNumber is null
                                    || (reseedRefuseAuto && _table.Counter is { Increment: 1 })
                                    || (_table.Counter is { Increment: 1 }
                                        && (_workspace.HasStatementGlobalMapAllocation(refuseWriter.File)
                                            || (!_workspace.HasStatementAcceptedChanges && !_workspace.HasStatementConsumedAutoNumbers)))))
                            || (_workspace.InExplicitTxnFailOnErrorStatementLevel
                                && s.AutoNumber is null
                                && _workspace.HasStatementAcceptedChanges
                                && !_workspace.HasStatementGlobalMapAllocation(refuseWriter.File))
                            || (_workspace.InStatement
                                && _workspace.Depth == 0
                                && !_workspace.InAutocommitFailOnErrorStatementLevel
                                && s.AutoNumber is null
                                && _workspace.HasParticipant(refuseWriter.File)
                                && !_workspace.HasStatementGlobalMapAllocation(refuseWriter.File))
                            || (_workspace.InExplicitTxnPlainStatement
                                && !reseedRefuseAuto
                                && _table.Counter is { Increment: 1 }
                                && !_workspace.HasStatementGlobalMapAllocation(refuseWriter.File));
                        (open, detail) = _workspace.RecordStatementSideEffect(
                            refuseWriter.File,
                            sideCompiled.Edits,
                            sideCompiled.Footprint,
                            ConflictSource,
                            out pubError,
                            allowJet4Mdb: allowJet4MdbSideEffect,
                            targetHasAutoNumber: s.AutoNumber is not null);
                    }
                    else
                    {
                        // evidence/r-q113-ready-gate/unique-3022-split-rollback-holes-and-rover-accdb (r-q113-unique-3022-holes-rover-v3.a1.json
                        // LB 0x010A, LC 0x010B) & evidence/r-q112-ready-gate/len-series-sharp-s-owned-map-and-order-accdb
                        // (full-after-close 0x010B, lcld-after-close 0x0107): non-AutoNumber depth-0 ACCDB Recordset AddNew
                        // 3022 side effects coalesce into the active LazyBurst (while AutoNumber tables and Jet 4 MDB keep
                        // Immediate per r-q10).
                        CommitMode refuseMode = check3022SplitRollback
                            ? CommitMode.LazyBurst
                            : CommitMode.Immediate;
                        (open, detail) = _workspace.PublishNonTransactional(
                            refuseWriter.File,
                            sideCompiled.Edits,
                            sideCompiled.Footprint,
                            refuseMode,
                            ConflictSource,
                            out pubError,
                            isInsert: true);
                    }
                    if (pubError is not null)
                    {
                        return new UpdateOutcome(pubError);
                    }
                    if (open != MutationOpen.None)
                    {
                        return new UpdateOutcome(null, open, detail);
                    }
                    if (!_workspace.InStatement && sideCompiled.ConsumedReservedPages.Count > 0)
                    {
                        _workspace.Record3022SplitRollbackHoles(refuseWriter.File, sideCompiled.ConsumedReservedPages);
                    }
                }
                if (s.AutoNumber is { } autoCol2 && _table.Counter is { } refuseCounter && candidateValues[autoCol2.Ordinal].Kind == NativeKind.Long)
                {
                    if (_workspace.InStatement)
                    {
                        _workspace.SaveStatementCounterBefore(refuseCounter, _counterBeforeAddNew);
                    }
                    long val = candidateValues[autoCol2.Ordinal].Integer;
                    if (reseedRefuseAuto)
                    {
                        if (_workspace.Depth > 0)
                        {
                            // Defer the in-memory Reseed until RollbackStatementFrame -> PlanStatementCounters or
                            // CommitTrans admits the case so an Open-list refusal or unrecorded Rollback never mutates _table.Counter.
                            _workspace.RecordPendingCounterReseed(refuseCounter, val, _counterBeforeAddNew);
                        }
                        else
                        {
                            refuseCounter.Reseed(val);
                        }
                    }
                    else
                    {
                        refuseCounter.Observe(val);
                    }
                    if (autoFloor is { } floorVal && _workspace.Depth > 0)
                    {
                        // Generated AutoNumber on a refused row inside an explicit ACCDB transaction's plain SQL INSERT is
                        // persisted by Rollback (evidence/r-q27-autonumber-txn/ins-dup-plain-txn-rb); explicit unit-increment
                        // AutoNumber refused 3022 on an existing ACCDB page inside depth-1 BeginTrans is also persisted by
                        // outer Rollback (cxb6: evidence/r-q45-querydef-stream-rollback/rb-exp-an-begintrans-rollback-accdb).
                        bool recordedExplicitTxnRefusal = reseedRefuseAuto
                            && _workspace.InExplicitTxnFailOnErrorStatementLevel
                            && refuseCounter.Increment == 1
                            && refuseWriter.IsAccdb(_workspace.OverlayOf(refuseWriter.File))
                            && !_workspace.HasStatementGlobalMapAllocation(refuseWriter.File);
                        bool recordedMdbPlainTxnRefusal = !reseedRefuseAuto
                            && _workspace.InExplicitTxnPlainStatement
                            && refuseCounter.Increment == 1
                            && refuseWriter.IsJet4Mdb(_workspace.OverlayOf(refuseWriter.File))
                            && !_workspace.HasStatementGlobalMapAllocation(refuseWriter.File);
                        string? unrecorded = ((!reseedRefuseAuto
                                && _workspace.InStatement
                                && refuseCounter.Increment == 1
                                && refuseWriter.IsAccdb(_workspace.OverlayOf(refuseWriter.File)))
                            || recordedExplicitTxnRefusal
                            || recordedMdbPlainTxnRefusal)
                            ? null
                            : "a refused row";
                        _workspace.RecordConsumedAutoNumber(
                            refuseWriter.File,
                            s.Table.FirstPage,
                            floorVal,
                            refuseCounter.Increment,
                            reseedRefuseAuto,
                            unrecorded,
                            isExplicit: reseedRefuseAuto,
                            isPlainInsertDuplicateRefusal: recordedMdbPlainTxnRefusal);
                    }
                }
            }
            else if (failure.Error?.Number == MutationError.NullInIndex
                && Mode == EditMode.AddNew
                && nullRefusingPhysical is int nullPhys
                && _table.Writer is { } nullWriter
                && _workspace.Publisher is not null)
            {
                if (s.AutoNumber is { } nullAuto)
                {
                    bool recordedComplexFlatNullIndex = nullPhys == 2
                        && s.Table.Columns.Any(c => (c.ExtendedFlags & 0x08) != 0)
                        && s.Table.LogicalIndexes.Any(l => l.PhysicalNumber == 2
                            && string.Equals(l.Name, "IdxFKPrimaryScalar", StringComparison.Ordinal));
                    PrivateOverlay? liveOverlay = _workspace.OverlayOf(nullWriter.File);
                    using PinLeaseResult liveTdefPin = liveOverlay is not null
                        ? new PageSource(nullWriter.File, liveOverlay).PinLease(s.Table.FirstPage)
                        : nullWriter.File.PinLease(s.Table.FirstPage);
                    ulong liveRowCount = liveTdefPin.Succeeded
                        ? FormatDescriptor.Jet4Family.TableDef.RowCount.Read(liveTdefPin.Bytes)
                        : (ulong)s.Table.RowCount;
                    bool recordedNonEmptyAttachment3058 = liveRowCount > 0
                        && recordedComplexFlatNullIndex
                        && s.Table.Columns.Any(c => string.Equals(c.Name, "FileName", StringComparison.OrdinalIgnoreCase))
                        && !_workspace.IsExclusiveSession(nullWriter.File)
                        && !_workspace.InStatement
                        && _workspace.Depth == 0
                        && !_cells[nullAuto.Ordinal].Assigned
                        && _table.Counter is { Increment: 1 }
                        && nullWriter.IsAccdb(liveOverlay)
                        && _workspace.SessionReservedPages(nullWriter.File).Count == 0
                        && _workspace.PeekDeferredCloseEdits(nullWriter.File).Count == 0;
                    bool recordedNonEmptyRegular3058 = liveRowCount > 0
                        && AllowSingleRowDaoNullInIndexAutoNumberBurn
                        && s.Table.TableType == 0x4E
                        && nullPhys == 0
                        && s.Table.PhysicalIndexes.Count == 1
                        && s.Table.LogicalIndexes.Count == 1
                        && !s.HasCheckConstraints
                        && !s.Table.Columns.Any(c => c.TypeCode == NativeTypes.Complex)
                        && !_workspace.IsExclusiveSession(nullWriter.File)
                        && _workspace.InStatement
                        && !_workspace.InInsertSelect
                        && !_workspace.HasParticipant(nullWriter.File)
                        && _workspace.Depth == 0
                        && !_cells[nullAuto.Ordinal].Assigned
                        && _table.Counter is { Increment: 1 }
                        && nullWriter.IsAccdb(liveOverlay)
                        && _workspace.PeekDeferredCloseEdits(nullWriter.File).Count == 0;
                    if (_workspace.Depth > 0
                        || (nullPhys != 0 && !recordedComplexFlatNullIndex)
                        || _cells[nullAuto.Ordinal].Assigned
                        || _table.Counter is not { Increment: 1 } nullCounter
                        || !nullWriter.IsAccdb(liveOverlay)
                        || (liveRowCount != 0 && !recordedNonEmptyAttachment3058 && !recordedNonEmptyRegular3058))
                    {
                        return new UpdateOutcome(null, MutationOpen.CounterWrite, $"a 3058 Null-in-index refusal on AutoNumber table {s.TableName} is not recorded (r-fix-fmt-sort/sort3b-nulls-refusals, r-q72-q5)");
                    }
                    if (recordedNonEmptyAttachment3058)
                    {
                        // R-COMPLEX-1 / R-FMT-2 (evidence/r-q78-dao-inproc-ready-gate/att-nonempty-3058-pages fce50923ad.a1
                        // s2/s3; evidence/r-fix-cat-txn/att-file-failures-reacquired e2ec85ed63.a1 call 100):
                        // failed child Update (3058 Null FileName) on non-empty shared ACCDB f_*_Att writes 0 bytes while open
                        // and flushes on Close only page 0 +3586 (+2) and f_*_Att TDEF +0x14 (next_autonumber +1) and +0x43
                        // (T_Att PK entryCount +1), leaving row_count, _Att, _Att,FileName, and data/index pages unchanged.
                        var attValues = new NativeValue[_cells.Length];
                        for (int i = 0; i < attValues.Length; i++)
                        {
                            attValues[i] = CandidateValue(i);
                        }
                        if (attValues[nullAuto.Ordinal].Kind != NativeKind.Long)
                        {
                            return new UpdateOutcome(null, MutationOpen.CounterWrite, $"a 3058 Null-in-index refusal on non-Long AutoNumber table {s.TableName} is not recorded (r-q78-dao-inproc-ready-gate/att-nonempty-3058-pages)");
                        }
                        uint? attAutoFloor = AutoNumberFloor(attValues[nullAuto.Ordinal].Integer, reseed: false);
                        CompiledChange attSide = nullWriter.CompileRefusedUniqueInsert(
                            s,
                            attValues,
                            nullPhys,
                            attAutoFloor,
                            _workspace.OverlayOf(nullWriter.File),
                            reseedAutoNumber: false);
                        if (attSide.Change is not { } attCompiled)
                        {
                            return new UpdateOutcome(null, MutationOpen.Publication, attSide.NotWritten);
                        }
                        if (attCompiled.Edits.Count != 1
                            || attCompiled.Edits[0].Delta is not TableDefCountsDelta attDelta
                            || attDelta.IncrementUniqueEntryCounts.Count != 1
                            || attDelta.IncrementUniqueEntryCounts[0] != 0)
                        {
                            return new UpdateOutcome(null, MutationOpen.CounterWrite, $"a 3058 Null-in-index refusal on non-empty attachment table {s.TableName} whose parent FK key is not yet indexed is not recorded (r-q78-dao-inproc-ready-gate/att-nonempty-3058-pages)");
                        }
                        _workspace.AppendDeferredCloseEdits(nullWriter.File, attCompiled.Edits);
                        _workspace.MarkCloseCommitRequired(nullWriter.File);
                        nullCounter.Observe(attValues[nullAuto.Ordinal].Integer);
                        _autoNumberPersisted = true;
                        return new UpdateOutcome(failure.Error);
                    }
                    IReadOnlyList<uint> reservedPool = _workspace.SessionReservedPages(nullWriter.File);
                    bool exclusiveComplexFlatZeroPage = reservedPool.Count == 0
                        && recordedComplexFlatNullIndex
                        && _workspace.IsExclusiveSession(nullWriter.File)
                        && !_workspace.InStatement;
                    if (reservedPool.Count == 0 && !exclusiveComplexFlatZeroPage)
                    {
                        return new UpdateOutcome(null, MutationOpen.CounterWrite, $"a 3058 Null-in-index refusal on AutoNumber table {s.TableName} without an active session extent reservation is not recorded (r-q72-q5)");
                    }
                    // R-FMT-2 / R-EDIT-1 / R-TXN-1 (evidence/r-q72-polish-ready-gate/excl-mdb-index-append-appendonly-and-calc-spill/r-q72-q5.a1.json DX1;
                    // evidence/r-q67-ready-gate/sort3-np-and-delete-burst-accdb ed7353154e.a1 after-dx-ddl-close -> after-dx-close DX1/DX2/DX4/DX6/DX7;
                    // evidence/r-fix-fmt-sort/sort3b-dao-index-flags db95f1620a.a1 DX4/DX6/DX7;
                    // evidence/r-fix-cat-txn/create-cx-types-accdb 4bc0cb15ada7 Page 112 MDecimal f_*_V, Pages 119-120):
                    // shared ACCDB depth-0 generated unit-increment AutoNumber 3058 persists AutoNumber floor (and prior-index
                    // UniqueEntryCount increments, none when nullPhys == 0) on TableDef; an empty table also consumes 1 reserved
                    // page into PendingRolledBackPages, whereas a non-empty regular table allocates 0 pages (+1 on page 0 +3586);
                    // exclusive ACCDB CreateDatabase on empty complex flat table allocates 1 zeroed rolled-back page on Page 1.
                    var autoCandidateValues = new NativeValue[_cells.Length];
                    for (int i = 0; i < autoCandidateValues.Length; i++)
                    {
                        autoCandidateValues[i] = CandidateValue(i);
                    }
                    if (autoCandidateValues[nullAuto.Ordinal].Kind != NativeKind.Long)
                    {
                        return new UpdateOutcome(null, MutationOpen.CounterWrite, $"a 3058 Null-in-index refusal on non-Long AutoNumber table {s.TableName} is not recorded (r-q72-q5)");
                    }
                    uint? autoFloor = AutoNumberFloor(autoCandidateValues[nullAuto.Ordinal].Integer, reseed: false);
                    CompiledChange autoSideEffect = nullWriter.CompileRefusedUniqueInsert(
                        s,
                        autoCandidateValues,
                        nullPhys,
                        autoFloor,
                        _workspace.OverlayOf(nullWriter.File),
                        reseedAutoNumber: false);
                    if (autoSideEffect.Change is not { } autoCompiled)
                    {
                        return new UpdateOutcome(null, MutationOpen.Publication, autoSideEffect.NotWritten);
                    }
                    IReadOnlyList<PageEdit> publishEdits = autoCompiled.Edits;
                    IReadOnlyList<LockResource> publishFootprint = autoCompiled.Footprint;
                    uint allocatedZeroPage = 0;
                    if (exclusiveComplexFlatZeroPage)
                    {
                        FormatDescriptor fd = FormatDescriptor.Jet4Family;
                        PrivateOverlay? seen = _workspace.OverlayOf(nullWriter.File);
                        ulong extent = PageAllocator.ExtentOf(nullWriter.File, nullWriter.File.KnownExtentPages, seen);
                        var alloc = new PageAllocator(nullWriter.File, fd, extent, []);
                        List<PageEdit> extraEdits = [.. autoCompiled.Edits];
                        if (!alloc.TryAllocate(seen, extraEdits, out allocatedZeroPage, out string? allocFail))
                        {
                            return new UpdateOutcome(null, MutationOpen.Publication, allocFail);
                        }
                        extraEdits.Add(new PageEdit(allocatedZeroPage, new WholePage(new byte[fd.PageSize]), PageRole.Data));
                        List<LockResource> extraFootprint = [.. autoCompiled.Footprint, new LockResource(fd.Map.GlobalMapPage, LockPurpose.Map), new LockResource(allocatedZeroPage, LockPurpose.DataPage)];
                        publishEdits = extraEdits;
                        publishFootprint = extraFootprint;
                    }
                    (MutationOpen autoOpen, string? autoDetail) = _workspace.InStatement
                        ? _workspace.RecordStatementSideEffect(
                            nullWriter.File,
                            publishEdits,
                            publishFootprint,
                            ConflictSource,
                            out MutationError? autoPubError,
                            allowJet4Mdb: false,
                            targetHasAutoNumber: true)
                        : _workspace.PublishNonTransactional(
                            nullWriter.File,
                            publishEdits,
                            publishFootprint,
                            CommitMode.Immediate,
                            ConflictSource,
                            out autoPubError);
                    if (autoPubError is not null)
                    {
                        return new UpdateOutcome(autoPubError);
                    }
                    if (autoOpen != MutationOpen.None)
                    {
                        return new UpdateOutcome(null, autoOpen, autoDetail);
                    }
                    if (exclusiveComplexFlatZeroPage)
                    {
                        nullWriter.File.NoteExtent((ulong)allocatedZeroPage + 1);
                    }
                    if (_workspace.InStatement)
                    {
                        _workspace.SaveStatementCounterBefore(nullCounter, _counterBeforeAddNew);
                    }
                    nullCounter.Observe(autoCandidateValues[nullAuto.Ordinal].Integer);
                    if (!recordedNonEmptyRegular3058 && reservedPool.Count > 0)
                    {
                        _workspace.RecordReservedPageRollback(nullWriter.File, [reservedPool[0]], []);
                    }
                }
                else if (nullPhys > 0)
                {
                    if (_workspace.Depth > 0)
                    {
                        return new UpdateOutcome(null, MutationOpen.CounterWrite, $"a 3058 Null-in-index refusal on secondary index inside BeginTrans on {s.TableName} is not recorded");
                    }
                    // R-FMT-2 II-05 (evidence/r-fix-fmt-sort/sort3b-nulls-refusals #98, NI8/NU2):
                    // a 3058 Null-in-index refusal on AddNew persists UniqueEntryCount increments of physical indexes
                    // strictly before the refusing index (e.g. PK_NI8 / PK_NU2 at physical 0 before IX at physical 1).
                    var candidateValues = new NativeValue[_cells.Length];
                    for (int i = 0; i < candidateValues.Length; i++)
                    {
                        candidateValues[i] = CandidateValue(i);
                    }
                    CompiledChange sideEffect = nullWriter.CompileRefusedUniqueInsert(s, candidateValues, nullPhys, autoNumberFloor: null, _workspace.OverlayOf(nullWriter.File), reseedAutoNumber: false);
                    if (sideEffect.Change is not { } sideCompiled)
                    {
                        return new UpdateOutcome(null, MutationOpen.Publication, sideEffect.NotWritten);
                    }
                    (MutationOpen open, string? detail) = _workspace.InStatement
                        ? _workspace.RecordStatementSideEffect(nullWriter.File, sideCompiled.Edits, sideCompiled.Footprint, ConflictSource, out MutationError? pubError, allowJet4Mdb: _workspace.InAutocommitFailOnErrorStatementLevel, targetHasAutoNumber: false)
                        : _workspace.PublishNonTransactional(nullWriter.File, sideCompiled.Edits, sideCompiled.Footprint, CommitMode.Immediate, ConflictSource, out pubError);
                    if (pubError is not null)
                    {
                        return new UpdateOutcome(pubError);
                    }
                    if (open != MutationOpen.None)
                    {
                        return new UpdateOutcome(null, open, detail);
                    }
                }
            }
            else if (failure.Error?.Number == MutationError.RelatedRecordRequired
                && Mode == EditMode.AddNew
                && _workspace.InAutocommitFailOnErrorStatementLevel
                && _table.Writer is { } fkWriter
                && _workspace.Publisher is not null)
            {
                if (!fkWriter.IsAccdb(_workspace.OverlayOf(fkWriter.File)) && s.AutoNumber is not null)
                {
                    return new UpdateOutcome(null, MutationOpen.CounterWrite, $"a 3201 FK refusal on AutoNumber table {s.TableName} in an MDB file is not recorded (qualified.md R-TXN-1 TXN-STMT Open)");
                }
                if (!_workspace.HasStatementAcceptedChanges)
                {
                    return new UpdateOutcome(null, MutationOpen.CounterWrite, $"first-row 3201 FK refusal on {s.TableName} is not recorded (qualified.md R-TXN-1 TXN-STMT Open)");
                }
                if (s.AutoNumber is { } fkAutoCheck)
                {
                    if (_cells[fkAutoCheck.Ordinal].Assigned)
                    {
                        return new UpdateOutcome(null, MutationOpen.CounterWrite, $"a 3201 FK refusal with an explicit AutoNumber on {s.TableName} is not recorded (qualified.md R-TXN-1 TXN-STMT Open)");
                    }
                    if (_table.Counter is not { Increment: 1 })
                    {
                        return new UpdateOutcome(null, MutationOpen.AutoNumberIncrement, $"a 3201 FK refusal on {s.TableName} under non-1 increment ({_table.Counter?.Increment}) is not recorded");
                    }
                }
                // R-TXN-1 TXN-STMT (evidence/r-q27-autonumber-txn/ins-fk-3201-fail;
                // evidence/r-q29-stmt-rollback-counters/noan-fk-3201-existing, noan-fk-3201-newpage): a 3201 FK refusal
                // on AddNew inside an autocommit dbFailOnError statement transaction on ACCDB after earlier accepted
                // row(s) persists UniqueEntryCount increments of physical index 0 (PK +1) and, on an AutoNumber table,
                // the refused row's generated AutoNumber floor into the statement's overlay. Every other index layout
                // (not PK at physical 0 + single child FK at physical 1 with two indexes in all) and first-row 3201
                // have no record and are refused by name.
                byte pkType = FormatDescriptor.Jet4Family.IndexDescriptor.PrimaryKeyType;
                byte fkType = FormatDescriptor.Jet4Family.IndexDescriptor.ForeignKeyType;
                List<LogicalIndex> childFks = [.. s.Table.LogicalIndexes.Where(l => l.IndexType == fkType && l.RelatedTableType != 1)];
                bool hasPkAt0 = s.Table.LogicalIndexes.Any(l => l.PhysicalNumber == 0 && l.IndexType == pkType);
                if (childFks.Count != 1
                    || s.Table.PhysicalIndexes.Count != 2
                    || s.Table.LogicalIndexes.Count != 2
                    || childFks[0].PhysicalNumber != 1
                    || !hasPkAt0)
                {
                    return new UpdateOutcome(
                        null,
                        MutationOpen.CounterWrite,
                        $"a 3201 FK refusal on {s.TableName} is recorded only when the table has two indexes with the primary key at physical 0 and one child foreign-key index at physical 1 (evidence/r-q27-autonumber-txn/ins-fk-3201-fail; evidence/r-q29-stmt-rollback-counters/noan-fk-3201-*)");
                }
                var candidateValues = new NativeValue[_cells.Length];
                for (int i = 0; i < candidateValues.Length; i++)
                {
                    candidateValues[i] = CandidateValue(i);
                }
                uint? autoFloor = null;
                if (s.AutoNumber is { } fkAutoCol && !_cells[fkAutoCol.Ordinal].Assigned && candidateValues[fkAutoCol.Ordinal].Kind == NativeKind.Long)
                {
                    autoFloor = AutoNumberFloor(candidateValues[fkAutoCol.Ordinal].Integer, reseed: false);
                }
                CompiledChange fkSide = fkWriter.CompileRefusedUniqueInsert(s, candidateValues, childFks[0].PhysicalNumber, autoFloor, _workspace.OverlayOf(fkWriter.File), reseedAutoNumber: false);
                if (fkSide.Change is not { } fkCompiled)
                {
                    return new UpdateOutcome(null, MutationOpen.Publication, fkSide.NotWritten);
                }
                (MutationOpen fkOpen, string? fkDetail) = _workspace.RecordStatementSideEffect(
                    fkWriter.File,
                    fkCompiled.Edits,
                    fkCompiled.Footprint,
                    ConflictSource,
                    out MutationError? fkPubError,
                    allowJet4Mdb: !fkWriter.IsAccdb(_workspace.OverlayOf(fkWriter.File)),
                    targetHasAutoNumber: s.AutoNumber is not null);
                if (fkPubError is not null)
                {
                    return new UpdateOutcome(fkPubError);
                }
                if (fkOpen != MutationOpen.None)
                {
                    return new UpdateOutcome(null, fkOpen, fkDetail);
                }
            }
            else if (failure.Error?.Number == MutationError.RelatedRecordRequired
                && Mode == EditMode.AddNew
                && AllowSingleRowDaoFkAutoNumberBurn
                && _workspace.InStatement
                && !_workspace.InInsertSelect
                && _workspace.Depth == 0
                && s.AutoNumber is { } fkSingleAuto
                && !s.HasCheckConstraints
                && !_cells[fkSingleAuto.Ordinal].Assigned
                && _table.Counter is { Increment: 1 } fkSingleCounter
                && _table.Writer is { } fkSingleWriter
                && _workspace.Publisher is not null
                && _workspace.OverlayOf(fkSingleWriter.File) is null
                && fkSingleWriter.IsVerifiedAccdb(null))
            {
                // R-TXN-1 TXN-STMT, R-DDL-1 (evidence/r-q81-ready-gate/alter-table-add-fk-text-column-accdb
                // 032a4b69bb.a1 call 55, FxRates TDEF p45): a 3201 FK refusal on a single-row autocommit
                // dbFailOnError DAO SQL INSERT ... VALUES into a populated ACCDB generated unit-increment
                // AutoNumber table with PK at physical 0 and one child FK at physical 1 (two indexes in all,
                // no CHECK constraints) persists AutoNumber (TDEF+20) and PK UniqueEntryCount (TDEF+67) into the
                // statement's overlay while leaving RowCount (TDEF+16) and FK UniqueEntryCount (TDEF+79) unchanged.
                byte pkType = FormatDescriptor.Jet4Family.IndexDescriptor.PrimaryKeyType;
                byte fkType = FormatDescriptor.Jet4Family.IndexDescriptor.ForeignKeyType;
                List<LogicalIndex> childFks = [.. s.Table.LogicalIndexes.Where(l => l.IndexType == fkType && l.RelatedTableType != 1)];
                bool hasPkAt0 = s.Table.LogicalIndexes.Any(l => l.PhysicalNumber == 0 && l.IndexType == pkType);
                ulong liveRowCount;
                using (PinLeaseResult tdefPin = fkSingleWriter.File.PinLease(s.Table.FirstPage))
                {
                    liveRowCount = tdefPin.Succeeded
                        ? FormatDescriptor.Jet4Family.TableDef.RowCount.Read(tdefPin.Bytes)
                        : (ulong)s.Table.RowCount;
                }
                if (liveRowCount > 0
                    && childFks.Count == 1
                    && s.Table.PhysicalIndexes.Count == 2
                    && s.Table.LogicalIndexes.Count == 2
                    && childFks[0].PhysicalNumber == 1
                    && hasPkAt0)
                {
                    var candidateValues = new NativeValue[_cells.Length];
                    for (int i = 0; i < candidateValues.Length; i++)
                    {
                        candidateValues[i] = CandidateValue(i);
                    }
                    if (candidateValues[fkSingleAuto.Ordinal].Kind == NativeKind.Long
                        && AutoNumberFloor(candidateValues[fkSingleAuto.Ordinal].Integer, reseed: false) is { } fkSingleFloor)
                    {
                        CompiledChange fkSingleSide = fkSingleWriter.CompileRefusedUniqueInsert(
                            s,
                            candidateValues,
                            childFks[0].PhysicalNumber,
                            fkSingleFloor,
                            seen: null,
                            reseedAutoNumber: false);
                        if (fkSingleSide.Change is not { } fkSingleCompiled)
                        {
                            return new UpdateOutcome(null, MutationOpen.Publication, fkSingleSide.NotWritten);
                        }
                        (MutationOpen fkSingleOpen, string? fkSingleDetail) = _workspace.RecordStatementSideEffect(
                            fkSingleWriter.File,
                            fkSingleCompiled.Edits,
                            fkSingleCompiled.Footprint,
                            ConflictSource,
                            out MutationError? fkSinglePubError,
                            targetHasAutoNumber: true);
                        if (fkSinglePubError is not null)
                        {
                            return new UpdateOutcome(fkSinglePubError);
                        }
                        if (fkSingleOpen != MutationOpen.None)
                        {
                            return new UpdateOutcome(null, fkSingleOpen, fkSingleDetail);
                        }
                        _workspace.SaveStatementCounterBefore(fkSingleCounter, _counterBeforeAddNew);
                    }
                }
            }
            else if (Mode == EditMode.AddNew
                && _workspace.InAutocommitFailOnErrorStatementLevel
                && failure.Error?.Number is (MutationError.Required or MutationError.RuleWithText) and int reqErrNum
                && _table.Writer is { } reqWriter
                && _workspace.Publisher is not null)
            {
                // R-TXN-1 TXN-STMT (evidence/r-q27-autonumber-txn/ins-req-3314-fail, ins-val-3316-fail;
                // evidence/r-q29-stmt-rollback-counters/noan-req-3314-existing, noan-req-3314-newpage,
                // noan-val-3316-existing, noan-val-3316-newpage): 3314/3316 inside an autocommit dbFailOnError ACCDB
                // statement after earlier accepted row(s) counts no index entry for the refused row (advancing only
                // TableDef offset 20 when the table has a generated unit-increment AutoNumber). MDB 3314/3316,
                // first-row 3314/3316 (whatever the table's row count), explicit AutoNumbers, and non-1 increments
                // remain Open.
                bool isMdbReq = !reqWriter.IsAccdb(_workspace.OverlayOf(reqWriter.File));
                if (isMdbReq && s.AutoNumber is not null)
                {
                    return new UpdateOutcome(null, MutationOpen.CounterWrite, $"refusal {reqErrNum} on AutoNumber table {s.TableName} in an MDB file is not recorded (qualified.md R-TXN-1 TXN-STMT Open)");
                }
                if (!_workspace.HasStatementAcceptedChanges)
                {
                    if (!isMdbReq && s.AutoNumber is null)
                    {
                        // R-TXN-1 TXN-STMT (cxb6; evidence/r-q45-querydef-stream-rollback/rb-row1-3314-empty-accdb,
                        // rb-row1-3314-existing-accdb, rb-row1-3316-empty-accdb, rb-row1-3316-existing-accdb):
                        // row-1 3314/3316 on an ACCDB non-AutoNumber table (empty or populated) writes 0 bytes
                        // across Execute, pause, and Close.
                    }
                    else
                    {
                        return new UpdateOutcome(null, MutationOpen.CounterWrite, $"first-row refusal {reqErrNum} on {s.TableName} is not recorded (qualified.md R-TXN-1 TXN-STMT Open)");
                    }
                }
                else if (s.AutoNumber is { } reqAuto)
                {
                    if (_cells[reqAuto.Ordinal].Assigned)
                    {
                        return new UpdateOutcome(null, MutationOpen.CounterWrite, $"refusal {reqErrNum} with an explicit AutoNumber on {s.TableName} is not recorded (qualified.md R-TXN-1 TXN-STMT Open)");
                    }
                    if (_table.Counter is not { Increment: 1 })
                    {
                        return new UpdateOutcome(null, MutationOpen.AutoNumberIncrement, $"refusal {reqErrNum} on {s.TableName} under non-1 increment ({_table.Counter?.Increment}) is not recorded");
                    }
                    if (CandidateValue(reqAuto.Ordinal) is { Kind: NativeKind.Long } reqAutoVal
                        && AutoNumberFloor(reqAutoVal.Integer, reseed: false) is { } reqFloor)
                    {
                        CompiledChange adv = reqWriter.CompileAutoNumberAdvance(reqFloor, _workspace.OverlayOf(reqWriter.File));
                        if (adv.Change is not { } advCompiled)
                        {
                            return new UpdateOutcome(null, MutationOpen.Publication, adv.NotWritten);
                        }
                        (MutationOpen advOpen, string? advDetail) = _workspace.RecordStatementSideEffect(
                            reqWriter.File,
                            advCompiled.Edits,
                            advCompiled.Footprint,
                            ConflictSource,
                            out MutationError? advPubError,
                            targetHasAutoNumber: true);
                        if (advPubError is not null)
                        {
                            return new UpdateOutcome(advPubError);
                        }
                        if (advOpen != MutationOpen.None)
                        {
                            return new UpdateOutcome(null, advOpen, advDetail);
                        }
                    }
                }
            }
            else if (Mode == EditMode.AddNew
                && _workspace.InStatement
                && s.AutoNumber is { } refusedAuto
                && _table.Counter is { Increment: 1 }
                && _table.Writer is { } refusedWriter
                && _workspace.Publisher is not null
                && _workspace.Depth == 0
                && _workspace.OverlayOf(refusedWriter.File) is null
                && ((failure.Error?.Number == MutationError.ZeroLength
                        && !_cells[refusedAuto.Ordinal].Assigned
                        && refusedWriter.IsAccdb(null)
                        && s.Columns.Any(c => c.Column.TypeCode == NativeTypes.Memo
                            && string.Equals(c.QualifiedName, failure.Error?.Argument, StringComparison.OrdinalIgnoreCase)))
                    || (failure.Error?.Number == MutationError.Required
                        && !s.HasCheckConstraints
                        && !_workspace.InInsertSelect
                        && !_cells[refusedAuto.Ordinal].Assigned
                        && refusedWriter.IsVerifiedAccdb(null))
                    || (winningStage == CheckStage
                        && failure.Error?.Number == MutationError.RuleWithoutText
                        && (!_cells[refusedAuto.Ordinal].Assigned || AllowDaoExplicitAutoNumberCheckViolation)
                        && refusedWriter.IsVerifiedAccdb(null))))
            {
                // R-TXN-1 TXN-STMT, R-FMT-2 Generated values (memo-zerolength-false-fail, memo-zerolength-unset-fail;
                // evidence/r-q66-ready-gate/create-props-rich-and-parameter-values-accdb 412ece7940.a1 Typed TDEF p42+20
                // advancing 1->2 on single-row INSERT VALUES 3314 Required;
                // evidence/r-q30-sql-check/autonum-viol-ado-exec, autonum-viol-dao-exec;
                // evidence/r-q31-sql-check-2/autonum-viol-dao-nofail, autonum-viol-dao-nofail-identity,
                // autonum-explicit-viol-dao, autonum-explicit-below-viol-dao):
                // - 3315 on a Memo column in a single-row autocommit ACCDB SQL INSERT,
                // - 3314 (Required) on a non-CHECK ACCDB table with a generated unit-increment AutoNumber in a
                //   single-row autocommit SQL INSERT, or
                // - 3317 won by CheckStage in a single-row autocommit ACCDB SQL INSERT (generated AutoNumber, or
                //   explicit AutoNumber through DAO dbFailOnError, where ACE advances offset 20 by the drawn +1 ticket
                //   and never reseeds to the explicit value)
                // persists the refused row's drawn AutoNumber advance (offset 20) into the statement's overlay without
                // incrementing RowCount or index counters.
                long? refusedValue = winningStage == CheckStage
                    ? _ticket?.Value
                    : CandidateValue(refusedAuto.Ordinal) is { Kind: NativeKind.Long } memoAutoVal ? memoAutoVal.Integer : null;
                if (refusedValue is { } val && AutoNumberFloor(val, reseed: false) is { } refusedFloor)
                {
                    CompiledChange adv = refusedWriter.CompileAutoNumberAdvance(refusedFloor, _workspace.OverlayOf(refusedWriter.File));
                    if (adv.Change is not { } advCompiled)
                    {
                        return new UpdateOutcome(null, MutationOpen.Publication, adv.NotWritten);
                    }
                    (MutationOpen advOpen, string? advDetail) = _workspace.RecordStatementSideEffect(
                        refusedWriter.File,
                        advCompiled.Edits,
                        advCompiled.Footprint,
                        ConflictSource,
                        out MutationError? advPubError,
                        targetHasAutoNumber: true);
                    if (advPubError is not null)
                    {
                        return new UpdateOutcome(advPubError);
                    }
                    if (advOpen != MutationOpen.None)
                    {
                        return new UpdateOutcome(null, advOpen, advDetail);
                    }
                    if (winningStage == CheckStage)
                    {
                        LastUpdatePersistedCheckAutoNumber = true;
                    }
                }
            }
            else if (Mode == EditMode.AddNew
                && !_workspace.InStatement
                && winningStage == CheckStage
                && failure.Error?.Number == MutationError.RuleWithoutText
                && !_autoNumberPersisted
                && s.AutoNumber is { } rsRefusedAuto
                && !_cells[rsRefusedAuto.Ordinal].Assigned
                && _table.Counter is { Increment: 1 }
                && _table.Writer is { } rsRefusedWriter
                && _workspace.Publisher is not null
                && _workspace.Depth == 0
                && CandidateValue(rsRefusedAuto.Ordinal) is { Kind: NativeKind.Long } rsRefusedVal
                && rsRefusedWriter.IsVerifiedAccdb(_workspace.OverlayOf(rsRefusedWriter.File)))
            {
                // evidence/r-q30-sql-check/autonum-viol-dao-rs: a DAO recordset AddNew on an AutoNumber + CHECK table
                // defers writing TableDef offset 20 until Update confirms CheckStage won (avoiding disk mutation if
                // the caller assigns AutoNumber or opens BeginTrans before Update), then persists the consumed counter
                // advance and +1 on ACCDB page 0 offset 3586 while leaving EditMode = AddNew.
                if (AutoNumberFloor(rsRefusedVal.Integer, reseed: false) is { } rsFloor)
                {
                    CompiledChange adv = rsRefusedWriter.CompileAutoNumberAdvance(rsFloor, _workspace.OverlayOf(rsRefusedWriter.File));
                    if (adv.Change is not { } advCompiled)
                    {
                        return new UpdateOutcome(null, MutationOpen.Publication, adv.NotWritten);
                    }
                    (MutationOpen advOpen, string? advDetail) = _workspace.PublishNonTransactional(
                        rsRefusedWriter.File,
                        advCompiled.Edits,
                        advCompiled.Footprint,
                        CommitMode.LazyBurst,
                        ConflictSource,
                        out MutationError? advPubError);
                    if (advPubError is not null)
                    {
                        return new UpdateOutcome(advPubError);
                    }
                    if (advOpen != MutationOpen.None)
                    {
                        return new UpdateOutcome(null, advOpen, advDetail);
                    }
                    _autoNumberPersisted = true;
                }
            }
            else if (Mode == EditMode.AddNew
                && !_workspace.InStatement
                && ConflictSource == MutationErrorSource.Recordset
                && _cursor is PopulationCursor { ForwardOnly: false }
                && _addedInExplicitTransaction
                && _workspace.InExplicitTransaction
                && _workspace.Depth == 1
                && _workspace.Frames[0].Changes.Count == 0
                && _workspace.Frames[0].StatementCount == 0
                && _workspace.Frames[0].ConsumedAutoNumbers is not { Count: > 0 }
                && winningStage == CheckStage
                && failure.Error?.Number == MutationError.RuleWithoutText
                && !_autoNumberPersisted
                && s.AutoNumber is { } txnRsAuto
                && !_cells[txnRsAuto.Ordinal].Assigned
                && _table.Counter is { Increment: 1 }
                && _table.Writer is { } txnRsWriter
                && _workspace.OverlayOf(txnRsWriter.File) is null
                && _workspace.Publisher is not null
                && _ticket is { Value: >= int.MinValue and <= int.MaxValue } txnTicket
                && txnRsWriter.IsVerifiedAccdb(null))
            {
                // evidence/r-q31-sql-check-2/autonum-rs-viol-txn-rollback: a DAO dynaset AddNew refused 3317 inside
                // BeginTrans records the consumed unit-increment AutoNumber so CancelUpdate + Rollback persists
                // TableDef offset 20 (+1) and ACCDB page 0 offset 3586 (+1). CommitTrans and Rollback without
                // CancelUpdate stay refused by name (qualified.md R-CAT-1 II-07 Open).
                _workspace.RecordConsumedAutoNumber(
                    txnRsWriter.File,
                    s.Table.FirstPage,
                    unchecked((uint)(int)txnTicket.Value),
                    1,
                    reseed: false,
                    unrecorded: null,
                    checkConstraintRollbackOnly: true);
                _autoNumberPersisted = true;
            }
            // The refusal the statement's Rollback decides by, and the refused row's ticket consumed in the level
            // (3022 already recorded its AutoNumber mark above).
            if (failure.Error is { } refusal)
            {
                _workspace.NoteStatementRefusal(refusal.Number, isCheckConstraint: winningStage == CheckStage, isFieldRule: winningStage == FieldRuleStage);
                if (refusal.Number != MutationError.Duplicate && _workspace.InStatement && _workspace.Depth > 0 && _ticket is { Value: >= int.MinValue and <= int.MaxValue } refusedTicket && _table.Counter is { } ticketCounter && _table.Writer is { } ticketWriter)
                {
                    bool explicitRefused = s.AutoNumber is { } refusedAutoCol && _cells[refusedAutoCol.Ordinal].Assigned;
                    _workspace.RecordConsumedAutoNumber(ticketWriter.File, s.Table.FirstPage, unchecked((uint)(int)refusedTicket.Value), ticketCounter.Increment, reseed: false, "a refused row", isExplicit: explicitRefused);
                }
            }
            if (Mode == EditMode.AddNew
                && _deferredNonEmptyAttachmentAutoNumber
                && !_autoNumberPersisted
                && failure.Error is { } deferredAttErr)
            {
                _hadNotModelledRefusal = true;
                return new UpdateOutcome(
                    null,
                    MutationOpen.CounterWrite,
                    $"refusal {deferredAttErr.Number} on non-empty attachment table {s.TableName} after deferred AddNew AutoNumber is not recorded (r-q78-dao-inproc-ready-gate/att-nonempty-3058-pages)");
            }
            return failure;
        }

        // R-FMT-2 Generated values (evidence/r-q27-autonumber-txn/exp-gap-5, exp-gap-10;
        // evidence/r-q29-stmt-rollback-counters/exp-sel-below-dup2-existing, exp-sel-below-pk-dup2-existing;
        // cxb6: evidence/r-q45-querydef-stream-rollback/rb-exp-an-begintrans-commit-accdb,
        // rb-exp-an-begintrans-rollback-accdb, rb-exp-an-existing-mdb): downward explicit AutoNumber reseed on an
        // accepted insert is recorded for single-row autocommit ACCDB SQL INSERT, existing-page autocommit statement
        // INSERT (ACCDB and Jet 4 MDB), and existing-page depth-1 BeginTrans statement INSERT (ACCDB); recordset
        // AddNew, new-page downward reseeds, nested depth >= 2, and BeginTrans MDB stay refused by name.
        bool checkDownwardReseed = Mode == EditMode.AddNew
            && (s.AutoNumber is not null || _workspace.HasStatementDownwardReseed);
        bool allowDownwardReseedSingleRow = checkDownwardReseed
            && _workspace.InStatement
            && _workspace.Depth == 0
            && _table.Writer is { } reseedCheckWriter
            && _workspace.OverlayOf(reseedCheckWriter.File) is null
            && reseedCheckWriter.IsAccdb(null);
        bool allowDownwardReseedStmtLevel = checkDownwardReseed
            && ((_workspace.InAutocommitFailOnErrorStatementLevel
                    && _table.Writer is { } stmtReseedWriter
                    && (stmtReseedWriter.IsAccdb(_workspace.OverlayOf(stmtReseedWriter.File))
                        || stmtReseedWriter.IsJet4Mdb(_workspace.OverlayOf(stmtReseedWriter.File)))
                    && !_workspace.HasStatementGlobalMapAllocation(stmtReseedWriter.File))
                || (_workspace.InExplicitTxnFailOnErrorStatementLevel
                    && _table.Writer is { } txnReseedWriter
                    && txnReseedWriter.IsAccdb(_workspace.OverlayOf(txnReseedWriter.File))
                    && !_workspace.HasStatementGlobalMapAllocation(txnReseedWriter.File)));
        bool allowDownwardReseed = allowDownwardReseedSingleRow || allowDownwardReseedStmtLevel;
        if (Mode == EditMode.AddNew
            && s.AutoNumber is { } explicitAuto
            && _cells[explicitAuto.Ordinal].Assigned
            && _table.Counter is { Increment: 1 } explicitCounter
            && CandidateValue(explicitAuto.Ordinal) is { Kind: NativeKind.Long } explicitValue
            && explicitValue.Integer < explicitCounter.Last
            && !allowDownwardReseed)
        {
            if (_workspace.InStatementOwnLevel)
            {
                _workspace.SaveExplicitCounterBefore(explicitCounter, _counterBeforeAddNew);
            }
            return new UpdateOutcome(
                null,
                MutationOpen.AutoNumberReseed,
                $"explicit AutoNumber value {explicitValue.Integer} below counter {explicitCounter.Last} on {s.TableName} is recorded only for single-row autocommit ACCDB SQL INSERT or existing-page autocommit statement INSERT (evidence/r-q27-autonumber-txn/exp-gap-5, exp-gap-10; evidence/r-q29-stmt-rollback-counters/exp-sel-below-*)");
        }

        // 4. The lock footprint and, for an optimistic edit, the stored image (W-05/local-lockers-rebase).
        if (Mode == EditMode.Edit && _original is { } edited && _workspace.HasAcceptedChange(s, edited)
            && !(AllowExplicitTxnReedit && _workspace.Depth > 0 && (!_workspace.InStatement || AllowInStatementExplicitTxnReedit)))
        {
            return new UpdateOutcome(null, MutationOpen.PrivateRow, $"row {edited} was changed by this Workspace after Edit read it and is not published");
        }
        UpdateOutcome? locked = LockForUpdate(out LockResource[] footprint);
        if (locked is { } refusedLock)
        {
            return refusedLock;
        }

        // 5. The candidate row and its generated ticket.
        var values = new NativeValue[_cells.Length];
        var assigned = new bool[_cells.Length];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = CandidateValue(i);
            assigned[i] = _cells[i].Assigned;
        }
        // An explicit AutoNumber value replaces the issued one: the ticket is then consumed with no row (R-FMT-2 Generated values).
        GeneratedTicket? used = _ticket is not null && s.AutoNumber is { } numbered && values[numbered.Ordinal] is { Kind: NativeKind.Long } issued && issued.Integer == _ticket.Value ? _ticket : null;
        ActiveCompanionBatch? activeBatch = t_activeCompanionBatch is { } currentBatch
            && ReferenceEquals(currentBatch.Workspace, _workspace)
            ? currentBatch
            : null;
        LockLifetime held = activeBatch?.Held ?? _workspace.ChangeLifetime;

        // 6. The physical form (W-05/same-width-mutation, W-05/growth-structural-closure) over the pages as this
        // Workspace sees them, its closure locked with the footprint's lifetime; then the operation frame of the
        // Workspace and the accepted change (II-08 §3).
        EditMode mode = Mode;
        uint? acceptedAutoFloor = null;
        bool reseedAcceptedAuto = false;
        uint? complexAutoFloor = null;
        foreach (ColumnSemantics colSem in s.Columns)
        {
            ColumnDescriptor col = colSem.Column;
            if (col.TypeCode == NativeTypes.Complex
                && values[col.Ordinal].Kind == NativeKind.Long
                && values[col.Ordinal].Integer > 0)
            {
                uint cid = unchecked((uint)(int)values[col.Ordinal].Integer);
                if (mode == EditMode.AddNew
                    || _originals is null
                    || _originals[col.Ordinal].Kind != NativeKind.Long
                    || _originals[col.Ordinal].Integer != values[col.Ordinal].Integer)
                {
                    complexAutoFloor = complexAutoFloor is { } prev ? Math.Max(prev, cid) : cid;
                }
            }
        }
        CompiledChange physical;
        if (mode == EditMode.Edit && _original is { } stored && _table.Writer is { } editWriter)
        {
            physical = editWriter.Compile(
                s,
                stored,
                values,
                _workspace.OverlayOf(editWriter.File),
                inStatement: _workspace.InStatement,
                inExplicitTransaction: _workspace.Depth > 0,
                hasPriorGlobalMapActivity: _workspace.HasGlobalMapActivity(editWriter.File),
                hasUnpublishedGlobalMapActivity: _workspace.HasUnpublishedGlobalMapActivity(editWriter.File),
                sessionReservedPages: _workspace.SessionReservedPages(editWriter.File, includeSharedRollbackExtent: _workspace.InStatement),
                reusableExtentSession: _workspace.HasReusableExtentSession(editWriter.File),
                allowNonContiguousReserved: _workspace.InStatement && _workspace.AllowNonContiguousReserved(editWriter.File),
                allowInteriorReserved: _workspace.InStatement,
                allowPastExtentGap: !_workspace.IsExclusiveSession(editWriter.File),
                complexAutoNumberFloor: complexAutoFloor);
        }
        else if (mode == EditMode.AddNew && _table.Writer is { } insertWriter)
        {
            // R-FMT-2 Generated values (evidence/r-q27-autonumber-txn/exp-gap-5, exp-gap-10;
            // evidence/r-q29-stmt-rollback-counters/exp-sel-below-dup2-existing, exp-sel-below-pk-dup2-existing):
            // an explicit AutoNumber below the counter under unit increment reseeds TableDef offset 20 to the explicit
            // value; upward values advance via Observe.
            if (s.AutoNumber is { } autoCol && values[autoCol.Ordinal].Kind == NativeKind.Long)
            {
                long autoVal = values[autoCol.Ordinal].Integer;
                bool nonUnitExplicitReseed = AllowNonUnitExplicitAutoNumber
                    && allowDownwardReseedSingleRow
                    && assigned[autoCol.Ordinal]
                    && s.Table.LogicalIndexes.Count == 0
                    && !s.HasCheckConstraints
                    && !_workspace.IsExclusiveSession(insertWriter.File)
                    && _table.Counter is { Increment: not 1 and not 0 };
                reseedAcceptedAuto = _wrappedAutoNumber
                    || nonUnitExplicitReseed
                    || (allowDownwardReseed
                        && assigned[autoCol.Ordinal]
                        && _table.Counter is { Increment: 1 } ac
                        && autoVal < ac.Last);
                acceptedAutoFloor = AutoNumberFloor(autoVal, reseed: reseedAcceptedAuto);
            }
            bool deferInsertCounts = DeferInsertTableDefCounts && !_workspace.InStatement && _workspace.Depth == 0;
            IReadOnlyList<uint>? pending3022Holes = !_workspace.InStatement
                && _workspace.Depth == 0
                && s.AutoNumber is null
                && !s.Table.Columns.Any(static c => c.UsesLongValueStorage)
                && insertWriter.IsAccdb(_workspace.OverlayOf(insertWriter.File))
                ? _workspace.Pending3022SplitHoles(insertWriter.File)
                : null;
            bool allow3022Gap = pending3022Holes is { Count: > 0 };
            physical = insertWriter.CompileInsert(
                s,
                values,
                acceptedAutoFloor,
                _workspace.OverlayOf(insertWriter.File),
                reseedAutoNumber: reseedAcceptedAuto,
                deferTableDefCountUpdate: deferInsertCounts,
                sessionReservedPages: _workspace.SessionReservedPages(insertWriter.File, includeSharedRollbackExtent: _workspace.InStatement),
                reusableExtentSession: _workspace.HasReusableExtentSession(insertWriter.File),
                allowNonContiguousReserved: (_workspace.InStatement && _workspace.AllowNonContiguousReserved(insertWriter.File)) || allow3022Gap,
                allowInteriorReserved: _workspace.InStatement || allow3022Gap,
                allowPastExtentGap: !_workspace.IsExclusiveSession(insertWriter.File),
                complexAutoNumberFloor: complexAutoFloor,
                precomputedExtent: _workspace.OverlayExtentOf(insertWriter.File, insertWriter.BasePageCount),
                allowedInteriorFreePages: allow3022Gap ? pending3022Holes : null);
        }
        else
        {
            physical = new CompiledChange(null, "no physical compiler for this table");
        }
        if (physical.Change is null && _table.Writer is not null)
        {
            // A change the writer cannot compile is refused by name and withdrawn (task sjws): nothing joins the change
            // set, EditMode and the buffer stay, and the ticket stays with the buffer, as after any failed Update.
            UnlockFootprint(footprint, held);
            if (physical.Error is { } compileError)
            {
                return new UpdateOutcome(compileError with { Source = ConflictSource });
            }
            return new UpdateOutcome(null, MutationOpen.Publication, physical.NotWritten);
        }
        if (allowDownwardReseedStmtLevel
            && (reseedAcceptedAuto || _workspace.HasStatementDownwardReseed)
            && physical.Change is { AllocatedGlobalMapPages.Count: > 0 } or { ConsumedReservedPages.Count: > 0 })
        {
            if (_workspace.InStatementOwnLevel && s.AutoNumber is { } autoNewPage && assigned[autoNewPage.Ordinal] && _table.Counter is { } cNewPage)
            {
                _workspace.SaveExplicitCounterBefore(cNewPage, _counterBeforeAddNew);
            }
            UnlockFootprint(footprint, held);
            return new UpdateOutcome(
                null,
                MutationOpen.AutoNumberReseed,
                $"explicit AutoNumber value below counter taking a new data page on {s.TableName} is not recorded (qualified.md R-TXN-1 TXN-STMT Open)");
        }
        if (physical.Change is { } compiled && LockClosure(compiled, ref footprint, held, activeBatch: activeBatch) is { } refusedClosure)
        {
            return refusedClosure;
        }
        RowChangeKind changeKind = mode == EditMode.AddNew ? RowChangeKind.Insert : RowChangeKind.Modify;
        NativeValue[]? priorOriginals = mode == EditMode.Edit ? _originals : null;
        AcceptedRowChange change;
        AcceptOutcome accepted;
        if (activeBatch is not null)
        {
            if (cascades is { Count: > 0 })
            {
                return new UpdateOutcome(null, MutationOpen.Relationship, "cascading update inside a companion mutation batch is not recorded");
            }
            if (_table.AfterRowMutation is not null)
            {
                return new UpdateOutcome(null, MutationOpen.Publication, "nested companion row mutation inside an active companion batch is not recorded");
            }
            if (mode == EditMode.AddNew && DeferInsertTableDefCounts && !_workspace.InStatement && _workspace.Depth == 0)
            {
                return new UpdateOutcome(null, MutationOpen.Publication, "deferred insert TableDef counts inside a companion mutation batch is not recorded");
            }
            change = new AcceptedRowChange(s, changeKind, _original, values, assigned, used, physical);
            accepted = activeBatch.Apply(change);
            if (!accepted.Accepted)
            {
                return new UpdateOutcome(accepted.Error, accepted.Open, accepted.Detail);
            }
        }
        else if (cascades is { Count: > 0 })
        {
            UpdateOutcome cascadeOutcome = AcceptWithCascades(
                s,
                changeKind,
                _original,
                values,
                assigned,
                used,
                physical,
                cascades,
                ref footprint,
                held,
                out accepted,
                afterRowMutation: _table.AfterRowMutation,
                priorOriginals: priorOriginals);
            if (!accepted.Accepted)
            {
                return cascadeOutcome;
            }
            change = cascadeOutcome.Change!;
        }
        else if (_table.AfterRowMutation is { } companionHook)
        {
            UpdateOutcome companionOutcome = AcceptWithCompanionHook(
                s,
                changeKind,
                _original,
                values,
                assigned,
                used,
                physical,
                companionHook,
                priorOriginals,
                ref footprint,
                held,
                out accepted);
            if (!accepted.Accepted)
            {
                return companionOutcome;
            }
            change = companionOutcome.Change!;
        }
        else
        {
            change = new AcceptedRowChange(s, changeKind, _original, values, assigned, used, physical);
            accepted = _workspace.Accept(change);
            if (!accepted.Accepted)
            {
                UnlockFootprint(footprint, held);
                return new UpdateOutcome(accepted.Error, accepted.Open, accepted.Detail);
            }
        }
        if (s.AutoNumber is { } auto && _table.Counter is { } counter && mode == EditMode.AddNew && values[auto.Ordinal].Kind == NativeKind.Long)
        {
            long acceptedAutoVal = values[auto.Ordinal].Integer;
            bool assignedAuto = assigned[auto.Ordinal];
            long? savedCounterBefore = _counterBeforeAddNew;
            uint? capturedFloor = acceptedAutoFloor;
            bool capturedReseed = reseedAcceptedAuto;
            SameWidthWriter? acceptWriter = _table.Writer;
            uint tdefPage = s.Table.FirstPage;
            void CommitAutoNumberState()
            {
                if (_workspace.InStatement)
                {
                    _workspace.SaveStatementCounterBefore(counter, savedCounterBefore);
                }
                if (_workspace.Depth > 0 && assignedAuto)
                {
                    _workspace.SaveExplicitCounterBefore(counter, savedCounterBefore);
                }
                if (capturedReseed)
                {
                    counter.Reseed(acceptedAutoVal, allowNonUnit: counter.Increment != 1);
                }
                else
                {
                    counter.Observe(acceptedAutoVal);
                }
                if (capturedFloor is { } floorVal && _workspace.Depth > 0 && acceptWriter is not null)
                {
                    // Explicit AutoNumbers inside a transaction remain unrecorded on Rollback; non-1 increment recordset
                    // AddNew stays refused on Rollback (MutationOpen.AutoNumberIncrement); unit-increment recordset AddNew
                    // (rs-addnew-txn-rb-existing, rs-addnew-txn-rb-newpage) and positive non-1 increment ACCDB SQL INSERT
                    // taking a new page (ins-txn-rb-counter-100-5) are decided by PlanRolledBackAutoNumbers.
                    bool recordedExplicitTxnAccept = assignedAuto
                        && _workspace.InExplicitTxnFailOnErrorStatementLevel
                        && counter.Increment == 1
                        && acceptWriter.IsAccdb(_workspace.OverlayOf(acceptWriter.File))
                        && !_workspace.HasStatementGlobalMapAllocation(acceptWriter.File);
                    string? unrecorded = assignedAuto && !recordedExplicitTxnAccept ? "an explicit AutoNumber"
                        : !_workspace.InStatement && counter.Increment != 1 ? $"increment {counter.Increment} on recordset AddNew"
                        : null;
                    _workspace.RecordConsumedAutoNumber(acceptWriter.File, tdefPage, floorVal, counter.Increment, reseed: capturedReseed, unrecorded, isExplicit: assignedAuto);
                }
            }

            if (activeBatch is not null)
            {
                activeBatch.PostCommitActions.Add(CommitAutoNumberState);
            }
            else
            {
                CommitAutoNumberState();
            }
        }
        if (_ticket is not null)
        {
            _ticket.Disposition = used is null ? TicketDisposition.ConsumedWithoutRow : TicketDisposition.Accepted;
            _ticket = null;
        }
        if (mode == EditMode.AddNew
            && accepted.Open == MutationOpen.None
            && physical.Change?.DeferredEntryIncrements is { } deferredIncrements
            && _workspace.Depth == 0
            && !_workspace.InStatement
            && _table.Writer is { } deferWriter)
        {
            CompiledChange countsCommit = deferWriter.CompileTableDefCounts(+1, deferredIncrements, [], complexAutoNumberFloor: complexAutoFloor);
            if (countsCommit.Change is null)
            {
                return new UpdateOutcome(null, MutationOpen.Publication, countsCommit.NotWritten);
            }
            _workspace.AppendDeferredCloseEdits(deferWriter.File, countsCommit.Change.Edits);
        }
        Clear();
        if (mode == EditMode.Edit && _cursor is IMutableCursor updatedCursor)
        {
            updatedCursor.OnRowUpdated();
        }
        int? insertedOrdinal = null;
        if (mode == EditMode.AddNew
            && (_workspace.Depth <= 1 || (_workspace.Depth == 2 && _table.Semantics.AutoNumber is null && _cursor is not PopulationCursor { IsMdbFile: true }))
            && accepted.Open == MutationOpen.None
            && change.Inserted is { } insertedRow
            && _cursor is IMutableCursor mutable)
        {
            insertedOrdinal = mutable.OnRowInserted(insertedRow);
        }
        // An automatic operation that could not be published is accepted and named (the change set keeps it).
        return new UpdateOutcome(null, accepted.Open, accepted.Detail, change, insertedOrdinal);
    }

    /// <summary>
    /// Record a SQL <c>INSERT ... SELECT</c> conversion failure (3464) on a row after earlier rows
    /// (<c>evidence/r-q27-autonumber-txn/ins-conv-3464-fail</c>): issues the row's generated AutoNumber ticket, folds
    /// its offset-20 advance into the statement's overlay (RowCount and index counts unchanged), notes the refusal for
    /// statement Rollback, and discards the pending buffer so the ticket stays consumed.
    /// </summary>
    public UpdateOutcome RecordStatementConversionFailure(int aceErrorNumber)
    {
        MutationSemantics s = _table.Semantics;
        if (s.AutoNumber is null && _table.Writer is not null && _workspace.Publisher is not null)
        {
            return new UpdateOutcome(null, MutationOpen.CounterWrite, $"conversion failure {aceErrorNumber} on {s.TableName} without an AutoNumber column is not recorded (qualified.md R-TXN-1 TXN-STMT Open)");
        }
        if (s.AutoNumber is not null && _table.Counter is { } preCounter && _table.Writer is { } preWriter && _workspace.Publisher is not null)
        {
            if (preCounter.Increment != 1)
            {
                return new UpdateOutcome(null, MutationOpen.AutoNumberIncrement, $"conversion failure {aceErrorNumber} on {s.TableName} under non-1 increment ({preCounter.Increment}) is not recorded");
            }
            if (!preWriter.IsAccdb(_workspace.OverlayOf(preWriter.File)))
            {
                return new UpdateOutcome(null, MutationOpen.CounterWrite, $"conversion failure {aceErrorNumber} on {s.TableName} in an MDB file is not recorded");
            }
        }
        EditOutcome add = AddNew();
        if (!add.Succeeded)
        {
            return new UpdateOutcome(add.Error, add.Open, add.Detail);
        }
        try
        {
            if (s.AutoNumber is not null
                && _ticket is { Value: >= int.MinValue and <= int.MaxValue } ticket
                && _table.Counter is { } counter
                && _table.Writer is { } writer
                && _workspace.Publisher is not null)
            {
                uint floor = unchecked((uint)(int)ticket.Value);
                CompiledChange adv = writer.CompileAutoNumberAdvance(floor, _workspace.OverlayOf(writer.File));
                if (adv.Change is not { } advCompiled)
                {
                    return new UpdateOutcome(null, MutationOpen.Publication, adv.NotWritten);
                }
                (MutationOpen open, string? detail) = _workspace.RecordStatementSideEffect(
                    writer.File,
                    advCompiled.Edits,
                    advCompiled.Footprint,
                    ConflictSource,
                    out MutationError? pubError,
                    targetHasAutoNumber: true);
                if (pubError is not null)
                {
                    return new UpdateOutcome(pubError);
                }
                if (open != MutationOpen.None)
                {
                    return new UpdateOutcome(null, open, detail);
                }
                if (_workspace.Depth > 0)
                {
                    _workspace.RecordConsumedAutoNumber(writer.File, s.Table.FirstPage, floor, counter.Increment, reseed: false, "a refused row");
                }
            }
            _workspace.NoteStatementRefusal(aceErrorNumber);
            return default;
        }
        finally
        {
            Discard();
        }
    }

    /// <summary>
    /// Delete the current row (W-05/growth-structural-closure; II-07 §16, CUR-EDIT, CUR-POS): discards any pending Edit
    /// or AddNew, checks referential integrity (3200 or recorded delete cascade), locks the row's data page (pessimistic
    /// lock conflict fails 3188 from <see cref="ConflictSource"/>, evidence/r-err-1b/lock-pessimistic-delete), compiles
    /// the in-page slot delete, index removals and TableDef RowCount decrement, locks the closure, accepts and publishes
    /// through the Workspace, and moves the cursor into its deleted current state (BOF=False, EOF=False, no current row).
    /// </summary>
    public UpdateOutcome Delete()
    {
        if (!Updatable)
        {
            return Fail(MutationError.NotSupported);
        }
        // CUR-EDIT (editmode-unusual-transitions): Delete during Edit or AddNew discards the pending edit first.
        Discard();
        MutationSemantics s = _table.Semantics;
        if (_cursor is not IRowPositioned positioned || positioned.CurrentRow is not { } row)
        {
            if (s.Table.Columns.Count > 0 && _cursor.Read(s.Table.Columns[0]).Failure == CursorFailure.DeletedRecord)
            {
                return Fail(MutationError.RecordDeleted);
            }
            return Fail(MutationError.NoCurrentRecord);
        }
        if (_table.HasRelationships && _table.Relationships is null)
        {
            return new UpdateOutcome(null, MutationOpen.Relationship, $"{s.TableName} takes part in a relationship (W-05/fk-cascades)");
        }
        if (s.HasCheckConstraints)
        {
            return new UpdateOutcome(null, MutationOpen.Rule, $"CHECK constraint {DescribeCheckConstraints(s)} on {s.TableName}: DELETE on a table with a CHECK constraint is not recorded");
        }
        bool hasComplexColumns = HasComplexColumns(s);
        if (s.HasAppendOnlyColumns && !hasComplexColumns)
        {
            return new UpdateOutcome(
                null,
                MutationOpen.ColumnType,
                $"NotModelled.Edit.ComplexRowDelete: deleting a row from table '{s.TableName}' with AppendOnly VersionHistory without a complex backing column is not recorded; refusing before mutation to prevent orphaned backing rows/LVAL chains (BUG-CRB-038; qualified.md R-COMPLEX-1 CX-HISTORY Open)");
        }
        if (hasComplexColumns)
        {
            // R-COMPLEX-1, R-SQL-2 (evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr
            // 354891b4ce.a1 call 93; evidence/r-q80-ready-gate/complex-row-sql-delete-pages-accdb c83dc94e25.a1;
            // evidence/r-q101-ready-gate/edit-complex-row-delete-accdb c0d0f99ec8.a1 calls 341-394):
            // recorded on ACCDB complex/AppendOnly tables without relationships for:
            //   - autocommit filtered SQL DELETE (InStatement, Depth == 0 or InAutocommitFailOnErrorStatementLevel),
            //   - DAO dynaset Delete (PopulationCursor, Depth == 0 or depth-1 BeginTrans Rollback/CommitTrans),
            //   - autocommit DAO table-type Delete (TableCursor, Depth == 0).
            // Relationships, explicit-transaction SQL DELETE, transactional table-type Delete, and nested Depth > 1 stay refused by name.
            if (_table.HasRelationships || _table.Relationships is not null)
            {
                return new UpdateOutcome(
                    null,
                    MutationOpen.ColumnType,
                    $"NotModelled.Edit.ComplexRowDelete: deleting a row from complex table '{s.TableName}' participating in a relationship is not recorded (BUG-CRB-038)");
            }
            if (_workspace.Depth > 1)
            {
                return new UpdateOutcome(
                    null,
                    MutationOpen.ColumnType,
                    $"NotModelled.Edit.ComplexRowDelete: deleting a row from complex table '{s.TableName}' inside nested transaction depth {_workspace.Depth} is not recorded (BUG-CRB-038)");
            }
            if (_workspace.InStatement)
            {
                if (_workspace.InExplicitTransaction
                    || (s.HasAppendOnlyColumns && _workspace.Depth > 0)
                    || (_workspace.Depth > 0 && !_workspace.InAutocommitFailOnErrorStatementLevel))
                {
                    return new UpdateOutcome(
                        null,
                        MutationOpen.ColumnType,
                        $"NotModelled.Edit.ComplexRowDelete: SQL DELETE on complex table '{s.TableName}' inside a transaction (depth {_workspace.Depth}, appendOnly={s.HasAppendOnlyColumns}) is not recorded (BUG-CRB-038)");
                }
            }
            else if (_cursor is TableCursor)
            {
                if (_workspace.Depth > 0)
                {
                    return new UpdateOutcome(
                        null,
                        MutationOpen.ColumnType,
                        $"NotModelled.Edit.ComplexRowDelete: table-type recordset Delete on complex table '{s.TableName}' inside a transaction (depth {_workspace.Depth}) is not recorded (BUG-CRB-038)");
                }
            }
            else if (_cursor is not PopulationCursor)
            {
                return new UpdateOutcome(
                    null,
                    MutationOpen.ColumnType,
                    $"NotModelled.Edit.ComplexRowDelete: recordset Delete via {_cursor.GetType().Name} on complex table '{s.TableName}' is not recorded (BUG-CRB-038)");
            }
        }
        if (_workspace.HasAcceptedChange(s, row)
            && !(AllowExplicitTxnReedit && _workspace.Depth > 0 && !_workspace.InStatement && !_table.HasRelationships && _table.Relationships is null))
        {
            return new UpdateOutcome(null, MutationOpen.PrivateRow, $"row {row} was changed by this Workspace and is not published");
        }
        IReadOnlyList<CascadeStep>? cascades = null;
        if (_table.Relationships is { } relProbe)
        {
            IReadOnlyList<ColumnDescriptor> columns = s.Table.Columns;
            var originals = new NativeValue[columns.Count];
            for (int i = 0; i < originals.Length; i++)
            {
                FieldResult read = _cursor.Read(columns[i]);
                if (!read.Succeeded)
                {
                    return read.Failure switch
                    {
                        CursorFailure.NoCurrentRecord => Fail(MutationError.NoCurrentRecord),
                        CursorFailure.DeletedRecord => Fail(MutationError.RecordDeleted),
                        _ => new UpdateOutcome(null, MutationOpen.ColumnType, $"field {columns[i].Name} cannot be read: {read.Detail}"),
                    };
                }
                originals[i] = read.Value;
            }
            RelationshipOutcome rel = relProbe.CheckDelete(originals, row, _workspace);
            if (rel.Verdict != RelationshipVerdict.Admit)
            {
                UpdateOutcome mapped = MapRelationshipFailure(rel);
                if (_workspace.Depth > TransactionCoordinator.MaxWriteDepth)
                {
                    return new UpdateOutcome(null, MutationOpen.CheckOrder, $"a relationship check fails ({mapped.Error?.Number}) at depth {_workspace.Depth}, where a Delete also meets 3003");
                }
                return mapped;
            }
            cascades = rel.Cascades;
        }
        if (_workspace.Depth > TransactionCoordinator.MaxWriteDepth)
        {
            return Fail(MutationError.TooManyTransactions);
        }
        LockLifetime held = _workspace.ChangeLifetime;
        LockResource[] footprint = [];
        List<ComplexBackingDeleteTarget>? complexTargets = null;
        try
        {
            if (_table.Footprints is { } fp)
            {
                LockResource parentPage = TableFootprints.Row(row);
                LockAcquisition got = _workspace.Lock(fp.File, [parentPage], held);
                if (got.Conflict is { } conflict)
                {
                    return ConflictOutcome(conflict, reportLockedBySession: true);
                }
                footprint = [parentPage];
            }
            if (s.Table.Columns.Count > 0 && _cursor.Read(s.Table.Columns[0]).Failure == CursorFailure.DeletedRecord)
            {
                UnlockFootprint(footprint, held);
                footprint = [];
                return Fail(MutationError.RecordDeleted);
            }
            if (hasComplexColumns)
            {
                UpdateOutcome? planFail = TryPlanComplexBackingDeletes(s, out complexTargets);
                if (planFail is not null)
                {
                    UnlockFootprint(footprint, held);
                    footprint = [];
                    return planFail.Value;
                }
                if (_table.Footprints is { } cfp && complexTargets is { Count: > 0 })
                {
                    List<LockResource> childLocks = [];
                    foreach (ComplexBackingDeleteTarget target in complexTargets)
                    {
                        foreach (RowId childRow in target.Rows)
                        {
                            LockResource childLock = TableFootprints.Row(childRow);
                            if (!footprint.Contains(childLock) && !childLocks.Contains(childLock))
                            {
                                childLocks.Add(childLock);
                            }
                        }
                    }
                    if (childLocks.Count > 0)
                    {
                        LockResource[] childArr = [.. childLocks];
                        LockAcquisition gotChild = _workspace.Lock(cfp.File, childArr, held);
                        if (gotChild.Conflict is { } childConflict)
                        {
                            UnlockFootprint(footprint, held);
                            footprint = [];
                            return ConflictOutcome(childConflict, reportLockedBySession: true);
                        }
                        footprint = [.. footprint, .. childArr];
                    }
                }
            }
            // A dynaset's own Delete, outside every level and statement, leaves the TableDef's counts to the recordset's Close
            // (evidence/r-q17-growth/retire-rs-delete-au1; evidence/r-q20-delete-pages/dynaset-empty-all-asc, -desc); a SQL
            // statement's delete writes them with the row. A table-type recordset (TableCursor) writes them at once, and
            // emptying a data page of a multi-page table via a table-type recordset Delete is open and refused by name.
            // On ACCDB tables with complex columns (R-COMPLEX-1, R-SQL-2; evidence/r-q80-ready-gate/complex-row-sql-delete-pages-accdb
            // c83dc94e25.a1, which captured after-dao-delete post-Close), parent and f_* backing deletes publish atomically
            // with updated TDEF RowCounts.
            bool deferCounts = !hasComplexColumns && _cursor is PopulationCursor && _workspace.Depth == 0 && !_workspace.InStatement && _workspace.Publisher is not null;
            bool tableCursorDelete = _cursor is TableCursor && !_workspace.InStatement;
            CompiledChange physical = _table.Writer is { } writer
                ? writer.CompileDelete(
                    s,
                    row,
                    _workspace.OverlayOf(writer.File),
                    deferCounts,
                    tableCursorDelete,
                    allowComplexParentDelete: hasComplexColumns,
                    allowAppendOnlyParentDelete: s.HasAppendOnlyColumns && hasComplexColumns,
                    allowEmptyMemoSingleLvalReleaseAtClose: _workspace.InStatement && _workspace.IsExclusiveSession(writer.File) && !_workspace.InExplicitTransaction && _workspace.InAutocommitFailOnErrorStatementLevel,
                    allowMdbEmptiedDataPageRelease: _workspace.InStatement
                        && ((_workspace.Depth == 0 && _workspace.IsExclusiveSession(writer.File))
                            || _workspace.InAutocommitFailOnErrorStatementLevel),
                    allowMdbSinglePageEmpty: _workspace.InStatement && (_workspace.Depth == 0 || _workspace.InAutocommitFailOnErrorStatementLevel))
                : new CompiledChange(null, "no physical compiler for this table");
            if (physical.Change is null && _table.Writer is not null)
            {
                // Refused by name and withdrawn (task sjws): the row stays, and the cursor stays on it.
                UnlockFootprint(footprint, held);
                footprint = [];
                if (physical.Error is { } compileError)
                {
                    return new UpdateOutcome(compileError with { Source = ConflictSource });
                }
                return new UpdateOutcome(null, MutationOpen.Publication, physical.NotWritten);
            }
            if (physical.Change is { } compiled && LockClosure(compiled, ref footprint, held, reportLockedBySession: true) is { } refusedClosure)
            {
                return refusedClosure;
            }
            AcceptedRowChange change;
            AcceptOutcome accepted;
            if (cascades is { Count: > 0 })
            {
                UpdateOutcome cascadeOutcome = AcceptWithCascades(
                    s,
                    RowChangeKind.Delete,
                    row,
                    [],
                    [],
                    null,
                    physical,
                    cascades,
                    ref footprint,
                    held,
                    out accepted);
                if (!accepted.Accepted)
                {
                    return cascadeOutcome;
                }
                change = cascadeOutcome.Change!;
            }
            else if (complexTargets is { Count: > 0 })
            {
                UpdateOutcome complexOutcome = AcceptWithComplexBackingDeletes(
                    s,
                    row,
                    physical,
                    complexTargets,
                    ref footprint,
                    held,
                    out accepted);
                if (!accepted.Accepted)
                {
                    return complexOutcome;
                }
                change = complexOutcome.Change!;
            }
            else
            {
                change = new AcceptedRowChange(s, RowChangeKind.Delete, row, [], [], null, physical);
                accepted = _workspace.Accept(change);
                if (!accepted.Accepted)
                {
                    UnlockFootprint(footprint, held);
                    footprint = [];
                    return new UpdateOutcome(accepted.Error, accepted.Open, accepted.Detail);
                }
            }
            if (physical.Change?.DeferredEntryDecrements is { } decrements)
            {
                _deferredRowCount--;
                _deferredDecrements.AddRange(decrements);
            }
            if (physical.Change is not null && _cursor is IMutableCursor mutable)
            {
                mutable.OnRowDeleted();
            }
            return new UpdateOutcome(null, accepted.Open, accepted.Detail, change);
        }
        catch
        {
            UnlockFootprint(footprint, held);
            footprint = [];
            throw;
        }
        finally
        {
            DisposeComplexTargets(complexTargets);
        }
    }

    /// <summary>
    /// <c>DELETE FROM T</c> without WHERE (W-05/growth-structural-closure; R-FMT-2 "only DELETE without WHERE releases a
    /// table's data page"): for tables without enforced parent relationships, every row goes as one change that releases
    /// its data page (<see cref="SameWidthWriter.CompileRelease"/>) instead of one delete per row; <paramref name="rows"/>
    /// is the count removed (RecordsAffected). When the table is the parent side of an enforced relationship, deletes
    /// row by row through <see cref="Delete"/> (the same path as <c>ActionExecutor</c>: checks 3200 and executes
    /// recorded delete cascades, per <c>r-sql-2-3/act-cascade</c> call 31 and
    /// <c>r-q-cursor-dao/errpart-delete-ri-position-*</c>).
    /// </summary>
    public UpdateOutcome DeleteEveryRow(out int rows)
    {
        rows = 0;
        if (!Updatable)
        {
            return Fail(MutationError.NotSupported);
        }
        Discard();
        MutationSemantics s = _table.Semantics;
        if (_table.HasRelationships && _table.Relationships is null)
        {
            return new UpdateOutcome(null, MutationOpen.Relationship, $"{s.TableName} takes part in a relationship (W-05/fk-cascades)");
        }
        if (s.HasCheckConstraints)
        {
            return new UpdateOutcome(null, MutationOpen.Rule, $"CHECK constraint {DescribeCheckConstraints(s)} on {s.TableName}: DELETE on a table with a CHECK constraint is not recorded");
        }
        bool hasComplexColumns = HasComplexColumns(s);
        if (s.HasAppendOnlyColumns && !hasComplexColumns)
        {
            return new UpdateOutcome(
                null,
                MutationOpen.ColumnType,
                $"NotModelled.Edit.ComplexRowDelete: deleting rows from table '{s.TableName}' with AppendOnly VersionHistory without a complex backing column is not recorded; refusing before mutation to prevent orphaned backing rows/LVAL chains (BUG-CRB-038; qualified.md R-COMPLEX-1 CX-HISTORY Open)");
        }
        if (hasComplexColumns)
        {
            // R-COMPLEX-1, R-SQL-2 (evidence/r-q80-ready-gate/compact-complex-all-deleted-rows-accdb d1d4396056.a1 call 79;
            // evidence/r-q101-ready-gate/edit-complex-row-delete-accdb c0d0f99ec8.a1 calls 391-394):
            // unfiltered autocommit SQL DELETE FROM T on an ACCDB table whose complex columns are recorded types
            // (ShortText MVF 37, Long MVF 27, Attachment 39, AppendOnly VersionHistory MSysComplexTypeVH_*) without
            // relationships runs ACE's page-release fast-path (CompileRelease) on the parent table and leaves backing
            // rows untouched (preserved across CompactDatabase). Relationships, transactions, non-statement calls,
            // and unprobed MVF scalar types stay refused by name.
            if (!_workspace.InStatement || _workspace.Depth > 0)
            {
                return new UpdateOutcome(
                    null,
                    MutationOpen.ColumnType,
                    $"NotModelled.Edit.ComplexRowDelete: unfiltered DeleteEveryRow on complex table '{s.TableName}' outside an autocommit SQL statement (inStatement={_workspace.InStatement}, depth={_workspace.Depth}) is not recorded (BUG-CRB-038)");
            }
            if (_table.HasRelationships || _table.Relationships is not null)
            {
                return new UpdateOutcome(
                    null,
                    MutationOpen.ColumnType,
                    $"NotModelled.Edit.ComplexRowDelete: unfiltered DeleteEveryRow on complex table '{s.TableName}' participating in a relationship is not recorded (BUG-CRB-038)");
            }
            if (TryValidateComplexDeleteEveryRow(s) is { } complexRefusal)
            {
                return complexRefusal;
            }
        }
        if (_workspace.HasAcceptedChanges(s))
        {
            return new UpdateOutcome(null, MutationOpen.PrivateRow, $"{s.TableName} has rows this Workspace changed and did not publish");
        }
        if (_table.Relationships is { } relProbe && relProbe.CheckDeleteAttributes() is { } attrDetail)
        {
            if (_workspace.Depth > TransactionCoordinator.MaxWriteDepth)
            {
                return new UpdateOutcome(null, MutationOpen.CheckOrder, $"a relationship check fails at depth {_workspace.Depth}, where a Delete also meets 3003");
            }
            return new UpdateOutcome(null, MutationOpen.Relationship, attrDetail);
        }
        if (_workspace.Depth > TransactionCoordinator.MaxWriteDepth)
        {
            return Fail(MutationError.TooManyTransactions);
        }
        if (_table.HasEnforcedParentRelations)
        {
            return DeleteEveryRowByRow(out rows);
        }
        if (_table.Writer is not { } writer)
        {
            return new UpdateOutcome(null, MutationOpen.Publication, "no physical compiler for this table");
        }
        CompiledChange physical = writer.CompileRelease(
            s,
            out rows,
            _workspace.OverlayOf(writer.File),
            allowComplexParentRelease: hasComplexColumns,
            allowAppendOnlyParentRelease: s.HasAppendOnlyColumns && hasComplexColumns);
        if (physical.Change is not { } compiled)
        {
            rows = 0;
            return new UpdateOutcome(null, MutationOpen.Publication, physical.NotWritten);
        }
        LockLifetime held = _workspace.ChangeLifetime;
        LockResource[] footprint = [];
        if (LockClosure(compiled, ref footprint, held, reportLockedBySession: true) is { } refusedClosure)
        {
            rows = 0;
            return refusedClosure;
        }
        var change = new AcceptedRowChange(s, RowChangeKind.Delete, null, [], [], null, physical);
        AcceptOutcome accepted = _workspace.Accept(change);
        if (!accepted.Accepted)
        {
            UnlockFootprint(footprint, held);
            rows = 0;
            return new UpdateOutcome(accepted.Error, accepted.Open, accepted.Detail);
        }
        return new UpdateOutcome(null, accepted.Open, accepted.Detail, change);
    }

    private UpdateOutcome DeleteEveryRowByRow(out int rows)
    {
        rows = 0;
        MoveOutcome first = _cursor.MoveFirst();
        if (first is not MoveOutcome.Moved and not MoveOutcome.ReachedBoundary)
        {
            return new UpdateOutcome(null, MutationOpen.Publication, $"table scan failed during row-by-row DELETE without WHERE ({first})");
        }
        if (first == MoveOutcome.ReachedBoundary || _cursor.Eof)
        {
            return new UpdateOutcome(null, MutationOpen.None, null);
        }

        StatementScope? ownStatement = _workspace.InStatement ? null : _workspace.BeginStatement();
        bool startedTxn = false;
        int deleted = 0;
        UpdateOutcome lastOk = default;
        try
        {
            if (_workspace.Depth == 0)
            {
                if (_workspace.BeginTrans(out MutationOpen beginOpen, out string? beginDetail) is { } beginErr)
                {
                    return new UpdateOutcome(beginErr);
                }
                if (beginOpen != MutationOpen.None)
                {
                    return new UpdateOutcome(null, beginOpen, beginDetail);
                }
                startedTxn = true;
            }
            for (; !_cursor.Eof;)
            {
                UpdateOutcome outcome = Delete();
                if (!outcome.Succeeded)
                {
                    if (startedTxn)
                    {
                        _workspace.Rollback();
                        startedTxn = false;
                    }
                    rows = 0;
                    return outcome;
                }
                lastOk = outcome;
                deleted++;
                MoveOutcome next = _cursor.MoveNext();
                if (next is not MoveOutcome.Moved and not MoveOutcome.ReachedBoundary)
                {
                    if (startedTxn)
                    {
                        _workspace.Rollback();
                        startedTxn = false;
                    }
                    rows = 0;
                    return new UpdateOutcome(null, MutationOpen.Publication, $"table scan failed during row-by-row DELETE without WHERE ({next})");
                }
            }
            if (startedTxn)
            {
                ResolutionOutcome committed = _workspace.CommitTrans();
                startedTxn = false;
                if (!committed.Succeeded)
                {
                    rows = 0;
                    return new UpdateOutcome(committed.Error, committed.Open, committed.Detail);
                }
            }
            if (ownStatement is not null)
            {
                ResolutionOutcome resolved = ownStatement.Complete();
                ownStatement = null;
                if (!resolved.Succeeded)
                {
                    rows = 0;
                    return new UpdateOutcome(resolved.Error, resolved.Open, resolved.Detail);
                }
            }
            rows = deleted;
            return lastOk;
        }
        finally
        {
            if (startedTxn)
            {
                _workspace.Rollback();
            }
            if (ownStatement is not null)
            {
                ownStatement.Abort();
                ownStatement.Dispose();
                ownStatement = null;
            }
        }
    }

    /// <summary>
    /// The TableDef counts of this recordset's Deletes, written at its Close as one more commit
    /// (evidence/r-q17-growth/retire-rs-delete-au1: page 107 byte 16 changes only at rs.Close, counter <c>0a</c> &gt; <c>0b</c>).
    /// </summary>
    private void PublishDeferredCounts()
    {
        if (_deferredRowCount == 0 || _table.Writer is not { } writer)
        {
            return;
        }
        CompiledChange counts = writer.CompileTableDefCounts(_deferredRowCount, [.. _deferredDecrements], _workspace.OverlayOf(writer.File));
        _deferredRowCount = 0;
        _deferredDecrements.Clear();
        if (counts.Change is { } compiled)
        {
            // Close has no error channel for this write: a refusal leaves the count as the Deletes found it (named in
            // the change's NotWritten for a caller that inspects it; the rows themselves are published).
            _workspace.PublishNonTransactional(writer.File, compiled.Edits, compiled.Footprint, CommitMode.LazyBurst, ConflictSource, out _);
        }
    }

    /// <summary>Lock the pages of the physical closure the footprint does not hold yet (II-09 §24); null when granted.</summary>
    private UpdateOutcome? LockClosure(PhysicalChange compiled, ref LockResource[] footprint, LockLifetime lifetime, bool reportLockedBySession = false, ActiveCompanionBatch? activeBatch = null)
    {
        if (_table.Footprints is not { } fp)
        {
            return null;
        }
        if (activeBatch is not null && (activeBatch.File is null || !ReferenceEquals(fp.File, activeBatch.File)))
        {
            return new UpdateOutcome(null, MutationOpen.Publication, "cross-file companion row mutation inside an active companion batch is not recorded");
        }
        LockResource[] held = footprint;
        LockResource[] extra;
        if (activeBatch is null && held.Length == 0)
        {
            if (compiled.Footprint.Count == 0)
            {
                return null;
            }
            extra = compiled.Footprint is LockResource[] arr ? arr : [.. compiled.Footprint];
        }
        else
        {
            extra = activeBatch is not null
                ? [.. compiled.Footprint.Where(r => !held.Contains(r) && !activeBatch.Footprint.Contains(r))]
                : [.. compiled.Footprint.Where(r => !held.Contains(r))];
            if (extra.Length == 0)
            {
                return null;
            }
        }
        LockLifetime effectiveLifetime = activeBatch?.Held ?? lifetime;
        LockAcquisition got = _workspace.Lock(fp.File, extra, effectiveLifetime);
        if (got.Conflict is { } conflict)
        {
            if (activeBatch is null)
            {
                UnlockFootprint(footprint, lifetime);
                footprint = [];
            }
            return ConflictOutcome(conflict, reportLockedBySession);
        }
        if (activeBatch is not null)
        {
            activeBatch.Footprint.AddRange(extra);
        }
        else
        {
            footprint = [.. footprint, .. extra];
        }
        return null;
    }

    /// <summary>The outcome of a lock conflict at Update or Delete (TXN-LOCAL: 3188 from DAO.Database for Execute, DAO.Recordset for Delete).</summary>
    private UpdateOutcome ConflictOutcome(LockConflict conflict, bool reportLockedBySession = false)
    {
        if (_table.Footprints is { } fp)
        {
            fp.File.LastConflictHolder = conflict.Holder;
        }
        if (conflict.HolderLifetime == LockLifetime.UntilPublished)
        {
            return new UpdateOutcome(null, MutationOpen.UnpublishedChange, $"page {conflict.Resource.Page} ({conflict.Resource.Purpose}) holds locker {conflict.Holder.Value}'s committed change, not yet published");
        }
        return reportLockedBySession || ConflictSource == MutationErrorSource.Database
            ? new UpdateOutcome(new MutationError(MutationError.LockedBySession, ConflictSource))
            : new UpdateOutcome(null, MutationOpen.Conflict, $"a recordset Update meets locker {conflict.Holder.Value} on page {conflict.Resource.Page} ({conflict.Resource.Purpose}): recorded for Execute only");
    }

    /// <summary>CancelUpdate (II-07 §13): drops the pending edit without moving and without Rollback; an AddNew's ticket is consumed. 3020 without an edit.</summary>
    public EditOutcome CancelUpdate()
    {
        if (!Updatable)
        {
            return EditOutcome.Fail(MutationError.NotSupported, MutationErrorSource.Recordset);
        }
        if (Mode == EditMode.None)
        {
            return EditOutcome.Fail(MutationError.NoEdit, MutationErrorSource.Recordset);
        }
        if (Mode == EditMode.AddNew && _table.Counter is { Increment: not 1 } c)
        {
            return EditOutcome.NotModelled(
                MutationOpen.AutoNumberIncrement,
                $"CancelUpdate on AddNew under non-1 increment ({c.Increment}) is not modelled (qualified.md R-CAT-1 CAT-X / R-FMT-2 Open)");
        }
        if (Mode == EditMode.AddNew
            && !_workspace.InStatement
            && (_workspace.Depth == 0 || (_workspace.InExplicitTransaction && _workspace.Depth == 1))
            && _table.Semantics.HasCheckConstraints
            && _table.Semantics.AutoNumber is { } autoCol
            && !_autoNumberPersisted
            && _ticket is not null
            && _table.Writer is not null)
        {
            _hadNotModelledRefusal = true;
            return EditOutcome.NotModelled(
                MutationOpen.Rule,
                $"CHECK constraint {DescribeCheckConstraints(_table.Semantics)} on {_table.Semantics.TableName}: CancelUpdate after AddNew without a CHECK-failing Update on AutoNumber column '{autoCol.Name}' is not recorded");
        }
        if (Mode == EditMode.AddNew
            && _deferredNonEmptyAttachmentAutoNumber
            && !_autoNumberPersisted
            && _ticket is not null
            && _table.Writer is not null)
        {
            _hadNotModelledRefusal = true;
            return EditOutcome.NotModelled(
                MutationOpen.CounterWrite,
                $"CancelUpdate after AddNew without a recorded 3058 Update on non-empty attachment table {_table.Semantics.TableName} is not recorded (r-q78-dao-inproc-ready-gate/att-nonempty-3058-pages)");
        }
        RestoreCounterAfterNotModelled();
        ReleaseTicket();
        Clear();
        return EditOutcome.Ok;
    }

    /// <summary>
    /// Abandon a pending edit as a movement, Requery, FindFirst, GetRows, Bookmark assignment, Delete or Close does
    /// (CUR-EDIT, edit-pending-ops, editmode-unusual-transitions: Delete during Edit or AddNew leaves EditMode 0).
    /// </summary>
    public void Discard()
    {
        if (Mode != EditMode.None)
        {
            RestoreCounterAfterNotModelled();
            ReleaseTicket();
            Clear();
        }
    }

    /// <summary>A Rollback of the Workspace drops the pending edit (TXN-CLOSE: EditMode 0, then Update 3020).</summary>
    internal void DropForRollback() => Discard();

    /// <summary>The recordset's Close: a pending edit is discarded, and the TableDef counts its Deletes left are written.</summary>
    public void Dispose()
    {
        Discard();
        PublishDeferredCounts();
        _workspace.Unregister(this);
    }

    private UpdateOutcome Fail(int number, string? argument = null) => new(new MutationError(number, MutationErrorSource.Recordset, argument));

    /// <summary>
    /// Acquire the Update's footprint with the lifetime its change will hold (II-09 §24; TXN-LOCAL): the edited row's data
    /// page and the leaf of each index whose key the change replaces. An optimistic edit then compares the stored row with
    /// the originals Edit read: a difference is 3197 with EditMode and the buffer kept, and the next Update overwrites
    /// (CUR-EDIT conflicts; R-LOCK-4 WRITE-ORIGINAL). Null when granted; the outcome otherwise, holding nothing new.
    /// </summary>
    private UpdateOutcome? LockForUpdate(out LockResource[] footprint)
    {
        footprint = [];
        if (Mode != EditMode.Edit || _original is not { } row || _table.Footprints is not { } fp)
        {
            return null;
        }
        List<LockResource> pages = [TableFootprints.Row(row)];
        foreach (IndexCheck index in _table.Semantics.Indexes)
        {
            if (!KeyChanged(index))
            {
                continue;
            }
            if (index.Physical.IgnoreNulls(fp.Format.IndexDescriptor)
                && _originals is not null
                && index.Columns.Count > 0
                && index.Columns.All(c => _originals[c.Ordinal].Kind == NativeKind.Null))
            {
                continue;
            }
            byte[]? oldKey = _originals is not null
                ? IndexEntryInsert.EncodeKey(index.Columns, index.Physical.Columns, _originals, out _, valuesByColumnOrdinal: true)
                : null;
            if (fp.KeyLeaf(index, row, _workspace.OverlayOf(fp.File), oldKey) is not { } leaf)
            {
                return new UpdateOutcome(null, MutationOpen.Conflict, $"the leaf holding row {row} in {index.Logical.Name} was not found");
            }
            if (!pages.Contains(leaf))
            {
                pages.Add(leaf);
            }
        }
        footprint = [.. pages];
        ActiveCompanionBatch? activeBatch = t_activeCompanionBatch is { } currentBatch
            && ReferenceEquals(currentBatch.Workspace, _workspace)
            ? currentBatch
            : null;
        if (activeBatch is not null && (activeBatch.File is null || !ReferenceEquals(fp.File, activeBatch.File)))
        {
            footprint = [];
            return new UpdateOutcome(null, MutationOpen.Publication, "cross-file companion row mutation inside an active companion batch is not recorded");
        }
        LockResource[] toLock = activeBatch is not null
            ? [.. pages.Where(r => !activeBatch.Footprint.Contains(r))]
            : footprint;
        LockLifetime lifetime = activeBatch?.Held ?? _workspace.ChangeLifetime;
        fp.File.LastConflictHolder = null;
        if (toLock.Length > 0)
        {
            LockAcquisition got = _workspace.Lock(fp.File, toLock, lifetime);
            if (got.Conflict is { } conflict)
            {
                footprint = [];
                return ConflictOutcome(conflict);
            }
            fp.File.OnWriteLockAcquired?.Invoke(fp.File, toLock);
        }
        if (!LockEdits && !StoredRowUnchanged(out string? unread, out bool deleted))
        {
            if (deleted)
            {
                UnlockFootprint(toLock, lifetime);
                footprint = [];
                return new UpdateOutcome(new MutationError(MutationError.RecordDeleted, MutationErrorSource.Recordset));
            }
            if (!_conflictReported)
            {
                UnlockFootprint(toLock, lifetime);
                footprint = [];
                if (unread is not null)
                {
                    return new UpdateOutcome(null, MutationOpen.ColumnType, unread);
                }
                _conflictReported = true;
                return new UpdateOutcome(new MutationError(MutationError.WriteConflict, MutationErrorSource.Recordset));
            }
        }
        if (activeBatch is not null)
        {
            if (toLock.Length > 0)
            {
                activeBatch.Footprint.AddRange(toLock);
            }
            footprint = [];
        }
        return null;
    }

    /// <summary>Whether the stored row still equals the originals Edit read: the row image, not a counter (CUR-EDIT: a restored value is no conflict).</summary>
    private bool StoredRowUnchanged(out string? unread, out bool deleted)
    {
        unread = null;
        deleted = false;
        IReadOnlyList<ColumnDescriptor> columns = _table.Semantics.Table.Columns;
        for (int i = 0; i < columns.Count; i++)
        {
            FieldResult now = _cursor.Read(columns[i]);
            if (!now.Succeeded)
            {
                if (now.Failure == CursorFailure.DeletedRecord)
                {
                    deleted = true;
                    return false;
                }
                unread = $"field {columns[i].Name} cannot be read again: {now.Detail}";
                return false;
            }
            if (!NativeValue.SameStored(now.Value, _originals![i]))
            {
                return false;
            }
        }
        return true;
    }

    private void UnlockFootprint(LockResource[] footprint, LockLifetime lifetime)
    {
        if (footprint.Length > 0)
        {
            _workspace.Unlock(_table.Footprints!.File, footprint, lifetime);
        }
    }

    private void ReleaseEditLock()
    {
        if (_editLock is { } page)
        {
            _workspace.Unlock(_table.Footprints!.File, [page], LockLifetime.PendingEdit);
            _editLock = null;
        }
    }

    private NativeValue CandidateValue(int ordinal)
    {
        if (_computedCalculated is { } calc
            && (_table.Semantics.Columns[ordinal].CalculatedExpressionText is not null
                || _table.Semantics.Columns[ordinal].Column.CalculatedResultType is not null))
        {
            return calc[ordinal];
        }
        FlushStagedChunk(ordinal);
        NativeValue value = _cells[ordinal].State == CellState.Unset ? NativeValue.Null : _cells[ordinal].Value;
        // R-FMT-2 Ordinary Boolean (evidence/r-fmt-2-pres-1/bool-ladder, evidence/r-expr-locale/invoke-1031,
        // evidence/r-ado-1b/edit-update-args): an ordinary Yes/No column cannot store Null; an unset or Null
        // candidate materializes as False (mask bit 0).
        return value.Kind == NativeKind.Null && _table.Semantics.Table.Columns[ordinal].IsMaskBoolean
            ? new NativeValue(NativeKind.Boolean) { Boolean = false }
            : value;
    }

    private EditOutcome Check(BoundRule rule, string owner, MutationErrorSource source)
    {
        if (rule.MissingField is { } missingField)
        {
            return EditOutcome.Fail(MutationError.MissingField, source, missingField);
        }
        if (rule.Rule is null)
        {
            return EditOutcome.NotModelled(MutationOpen.Rule, $"the rule '{rule.Quoted}' of {owner}: {rule.NotAdmitted}");
        }
        RuleResult result = rule.Rule.Evaluate(_candidate);
        return result.Verdict switch
        {
            RuleVerdict.Admit => EditOutcome.Ok,
            RuleVerdict.Reject => rule.ValidationText is { } text
                ? EditOutcome.Fail(MutationError.RuleWithText, source, text)
                : EditOutcome.Fail(MutationError.RuleWithoutText, source, rule.Quoted, owner),
            RuleVerdict.Failed => EditOutcome.Fail(MutationError.RuleEvaluation, source),
            _ => EditOutcome.NotModelled(MutationOpen.Rule, $"the rule '{rule.Quoted}' of {owner}: {result.Detail}"),
        };
    }

    /// <summary>Stage indexes: Required, zero-length, field rule, table rule, SQL CHECK constraint, Null in index, unique, relationship.</summary>
    private const int RequiredStage = 0, ZeroLengthStage = 1, FieldRuleStage = 2, CheckStage = 4, NullInIndexStage = 5, UniqueStage = 6, RelationshipStage = 7;

    /// <summary>The outcome the stages decide (see <see cref="Update"/>), or null when every check passed.</summary>
    private static UpdateOutcome? Decide(ReadOnlySpan<UpdateOutcome> stages, bool parentKeyPkCollision, bool sameZeroLengthAndFieldRuleColumn, out int winningStage)
    {
        winningStage = -1;
        int failing = 0, first = -1;
        for (int i = 0; i < stages.Length; i++)
        {
            if (!stages[i].Succeeded)
            {
                failing++;
                first = first < 0 ? i : first;
            }
        }
        if (failing == 0)
        {
            return null;
        }
        if (failing == 1)
        {
            winningStage = first;
            return stages[first];
        }
        // evidence/r-dao-1-err-1/err-partial-constraint call 45 (`UPDATE T SET ID = ID + 1` with dbFailOnError):
        // updating a parent key whose new key collides with the PK (3022) while children still reference the old key
        // fails with 3200 naming the child table.
        if (failing == 2
            && parentKeyPkCollision
            && first == UniqueStage
            && stages[UniqueStage].Error?.Number == MutationError.Duplicate
            && stages[RelationshipStage].Error?.Number == MutationError.RelatedRecordsExist)
        {
            winningStage = RelationshipStage;
            return stages[RelationshipStage];
        }
        // evidence/r-def-cursor-dao/prov-inconsistent-referential-integrity (call 29):
        // inserting Null into a nullable FK column that also has an IgnoreNulls = False (Disallow Null) index
        // while Null has no matching parent fails with 3058 (Null in index) rather than 3201 (RelatedRecordRequired).
        if (failing == 2
            && first == NullInIndexStage
            && stages[NullInIndexStage].Error?.Number == MutationError.NullInIndex
            && stages[RelationshipStage].Error?.Number == MutationError.RelatedRecordRequired)
        {
            winningStage = NullInIndexStage;
            return stages[NullInIndexStage];
        }
        // evidence/r-q42-field-rule-and/azl-explicit-false-accdb and azl-explicit-false-mdb (rows 23, 34, 52):
        // explicit AllowZeroLength = False (3315) beats Field.ValidationRule with ValidationText (3316) when '' on the
        // same column violates both. Cross-column ordering stays MutationOpen.CheckOrder.
        if (failing == 2
            && first == ZeroLengthStage
            && sameZeroLengthAndFieldRuleColumn
            && stages[ZeroLengthStage].Error?.Number == MutationError.ZeroLength
            && stages[FieldRuleStage].Error?.Number == MutationError.RuleWithText)
        {
            winningStage = ZeroLengthStage;
            return stages[ZeroLengthStage];
        }
        // Recorded order: Required (0) -> FieldRule (2, 3316 with ValidationText) -> CheckConstraint (4)
        // (r-q30-sql-check/ord-req-before-check, ord-check-before-req, ord-req-before-check-dao,
        // ord-valrule-same-col-*, ord-valrule-after-check-dao), and Required (0) -> FieldRule (2) -> Unique (6)
        // (edit-validation-order). CheckConstraint (4) vs Unique (6), TableRule (3) vs CheckConstraint (4),
        // textless FieldRule (3317) or rule evaluation error (3802) vs CheckConstraint (4), and any Open stage
        // alongside another failing stage stay refused with MutationOpen.CheckOrder.
        bool checkFailed = !stages[CheckStage].Succeeded;
        bool chainOnly = true;
        for (int i = first + 1; i < stages.Length; i++)
        {
            chainOnly &= stages[i].Succeeded
                || (i is FieldRuleStage or UniqueStage && stages[i].Error is not null)
                || (i == CheckStage && stages[i].Error is not null);
        }
        bool fieldRuleAllowsCheck = !checkFailed
            || first != FieldRuleStage
            || stages[FieldRuleStage].Error?.Number == MutationError.RuleWithText;
        if (first is RequiredStage or FieldRuleStage
            && chainOnly
            && stages[first].Error is not null
            && fieldRuleAllowsCheck)
        {
            winningStage = first;
            return stages[first];
        }
        return new UpdateOutcome(null, MutationOpen.CheckOrder, "two check classes fail whose order is not recorded: " +
            string.Join(", ", stages.ToArray().Select((o, i) => (o, i)).Where(x => !x.o.Succeeded).Select(x => $"stage {x.i} {(x.o.Error is { } e ? e.Number : x.o.Open)}")));
    }

    private UpdateOutcome RequiredCheck()
    {
        MutationSemantics s = _table.Semantics;
        for (int i = 0; i < _cells.Length; i++)
        {
            if (s.Columns[i].Required && CandidateValue(i).Kind == NativeKind.Null)
            {
                return Fail(MutationError.Required, s.Columns[i].QualifiedName);
            }
        }
        return default;
    }

    // R-CAT-1, R-SQL-2, R-CURSOR-1 CUR-EDIT: ACE refuses "" in a Text or Memo column with 3315 when LvProp stores
    // AllowZeroLength = False (evidence/r-cat-1b/field-zerolength-effect: TP.ZlOff refused at seq 9, 3315 at seq 13, and
    // TP.Req refused at seq 18, while TP.ZlOn, stored True, is accepted at seq 5 with no error at seq 7;
    // evidence/r-fix-cursor-dao/con-zero-length-required-failonerror, P.Req;
    // evidence/r-q27-autonumber-txn/memo-zerolength-false-fail, memo-zerolength-unset-fail, while memo-zerolength-true-fail
    // stores True and admits "" as a 12-byte inline LV header). Columns storing no AllowZeroLength (SQL DDL columns)
    // admit "" for Required False and True, Text and Memo (evidence/r-sql-2-3/act-ins-defaults seq 11-12 [R.Z] and 31-32
    // [R.Req]; evidence/r-q-cursor-dao/edit-required-memo-addnew seq 56-67 [Rm.Mm];
    // evidence/r-def-expr-sql/str-unique-index-acceptance [U.K]; evidence/r-fix-fmt-sort/fmt2-var-null-empty-ladder [T.N]).
    private UpdateOutcome ZeroLengthCheck(out int failingColumn)
    {
        failingColumn = -1;
        MutationSemantics s = _table.Semantics;
        for (int i = 0; i < _cells.Length; i++)
        {
            ColumnSemantics c = s.Columns[i];
            if (c.CalculatedExpressionText is null
                && c.Column.CalculatedResultType is null
                && c.AllowZeroLength == false
                && c.Column.TypeCode is NativeTypes.Text or NativeTypes.Memo
                && CandidateValue(i) is { Kind: NativeKind.Text, Text.Length: 0 })
            {
                failingColumn = i;
                return Fail(MutationError.ZeroLength, c.QualifiedName);
            }
        }
        return default;
    }

    /// <summary>
    /// The AutoNumber word an insert's TableDef counts carry for <paramref name="candidate"/> (R-FMT-2 Generated values): the
    /// counter's last value or the candidate, whichever lies further in the increment's direction, or the candidate itself
    /// for the reseed of an explicit AutoNumber under unit increment. Null outside the signed 32-bit range.
    /// </summary>
    private uint? AutoNumberFloor(long candidate, bool reseed)
    {
        long floor = reseed || _table.Counter is not { } c
            ? candidate
            : c.Increment < 0 ? Math.Min(c.Last, candidate) : Math.Max(c.Last, candidate);
        return floor is >= int.MinValue and <= int.MaxValue ? unchecked((uint)(int)floor) : null;
    }

    /// <summary>Whether physical index <paramref name="physical"/> is the index of <paramref name="column"/> alone.</summary>
    private bool IsKeyOf(int physical, ColumnDescriptor column) =>
        _table.Semantics.Indexes.Any(x => x.Physical.Number == physical && x.Columns.Count == 1 && x.Columns[0].Ordinal == column.Ordinal);

    /// <summary>
    /// Decide whether an explicit AutoNumber refused 3022 may reseed the counter (R-FMT-2 Generated values): under unit
    /// increment when the refusing index is the AutoNumber's own primary key
    /// (<c>evidence/r-q-expr-sql/act-ins-autonumber</c>, <c>evidence/r-q-fmt-sort/auto-cancel-fail-accdb</c>,
    /// <c>evidence/r-sql-2-3/act-ins-defaults</c>, <c>evidence/r-q27-autonumber-txn/exp-pk-dup-10</c>,
    /// <c>exp-pk-dup-5</c>), or for a single-row autocommit ACCDB SQL INSERT refused by a secondary unique index
    /// (<paramref name="allowNonPkSingleRowAccdb"/>: <c>evidence/r-q27-autonumber-txn/exp-uk-dup-40</c>,
    /// <c>exp-uk-dup-5</c>). Under a non-unit increment (where TableDef 0x14 and <see cref="AutoNumberCounter.Reseed"/>
    /// would disagree and no record covers it) or any other non-PK shape (recordset AddNew, in-transaction, multi-row
    /// after earlier rows, MDB), refuses with <see cref="MutationOpen.AutoNumberReseed"/>.
    /// </summary>
    internal static UpdateOutcome? CheckExplicitAutoNumberReseed(
        string tableName,
        long explicitValue,
        AutoNumberCounter? counter,
        bool refusingIsPrimary,
        bool refusingIndexCoversAuto,
        bool allowNonPkSingleRowAccdb = false)
    {
        if (counter is not { Increment: 1 })
        {
            return new UpdateOutcome(
                null,
                MutationOpen.AutoNumberReseed,
                $"an explicit AutoNumber {explicitValue} refused 3022 on {tableName} under non-1 increment ({counter?.Increment}): reseed under non-1 increment is not recorded");
        }
        if ((!refusingIsPrimary || !refusingIndexCoversAuto) && !allowNonPkSingleRowAccdb)
        {
            return new UpdateOutcome(
                null,
                MutationOpen.AutoNumberReseed,
                $"an explicit AutoNumber {explicitValue} refused 3022 by an index other than {tableName}'s AutoNumber primary key: its effect on the counter is not recorded");
        }
        return null;
    }

    private UpdateOutcome FieldRuleChecks(out int failingColumn)
    {
        failingColumn = -1;
        MutationSemantics s = _table.Semantics;
        for (int i = 0; i < _cells.Length; i++)
        {
            if (s.Columns[i].Rule is { } rule)
            {
                EditOutcome r = Check(rule, s.Columns[i].QualifiedName, MutationErrorSource.Recordset);
                if (!r.Succeeded)
                {
                    failingColumn = i;
                    return new UpdateOutcome(r.Error, r.Open, r.Detail);
                }
            }
        }
        return default;
    }

    private UpdateOutcome TableRuleCheck()
    {
        if (_table.Semantics.TableRule is not { } rule)
        {
            return default;
        }
        EditOutcome r = Check(rule, _table.Semantics.TableName, MutationErrorSource.Recordset);
        return new UpdateOutcome(r.Error, r.Open, r.Detail);
    }

    private string? CheckAutoNumberWithCheckNotAdmitted(MutationSemantics s, ColumnDescriptor autoCol, bool isAddNew, bool requireAddedInTxn = false)
    {
        if (s.CheckConstraintsNotAdmitted is { } blobReason)
        {
            return blobReason;
        }
        foreach (BoundCheckConstraint c in s.CheckConstraints)
        {
            if (c.Rule is null || c.Column is null)
            {
                return $"CHECK constraint '{c.Name}' on {s.TableName} ({c.Expression}): {c.NotAdmitted}";
            }
        }
        string names = DescribeCheckConstraints(s);
        if (!isAddNew)
        {
            return $"CHECK constraint {names} on {s.TableName}: UPDATE on a table with AutoNumber column '{autoCol.Name}' and a CHECK constraint is not recorded";
        }
        if (ConflictSource == MutationErrorSource.Database && !_workspace.InStatement)
        {
            return $"CHECK constraint {names} on {s.TableName}: ADO recordset AddNew on a table with AutoNumber column '{autoCol.Name}' and a CHECK constraint is not recorded";
        }
        // evidence/r-q31-sql-check-2/autonum-rs-viol-txn-rollback: DAO dynaset AddNew inside a clean outer BeginTrans
        // is recorded when Update violates CHECK (3317), followed by CancelUpdate and Rollback.
        bool allowedTxnRs = !_workspace.InStatement
            && ConflictSource == MutationErrorSource.Recordset
            && _cursor is PopulationCursor { ForwardOnly: false }
            && _workspace.InExplicitTransaction
            && _workspace.Depth == 1
            && _workspace.Frames[0].Changes.Count == 0
            && _workspace.Frames[0].StatementCount == 0
            && _workspace.Frames[0].ConsumedAutoNumbers is not { Count: > 0 }
            && _table.Writer is { } txnCheckWriter
            && _workspace.OverlayOf(txnCheckWriter.File) is null
            && (!requireAddedInTxn || _addedInExplicitTransaction);
        if (_workspace.InExplicitTransaction && !allowedTxnRs)
        {
            return $"CHECK constraint {names} on {s.TableName}: write inside an explicit transaction (BeginTrans) on a table with AutoNumber column '{autoCol.Name}' and a CHECK constraint is not recorded";
        }
        if (_workspace.Depth > 0 && !allowedTxnRs)
        {
            return $"CHECK constraint {names} on {s.TableName}: multi-row statement transaction on a table with AutoNumber column '{autoCol.Name}' and a CHECK constraint is not recorded";
        }
        if (_table.Counter is not { Increment: 1 })
        {
            return $"CHECK constraint {names} on {s.TableName}: AutoNumber column '{autoCol.Name}' with non-unit increment ({_table.Counter?.Increment}) and a CHECK constraint is not recorded";
        }
        if (_table.Writer is not { } autoWriter || !autoWriter.IsVerifiedAccdb(_workspace.OverlayOf(autoWriter.File)))
        {
            return $"CHECK constraint {names} on {s.TableName}: AutoNumber column '{autoCol.Name}' with a CHECK constraint is recorded only on ACCDB (r-q30-sql-check/autonum-viol-*, r-q31-sql-check-2/autonum-*)";
        }
        if (_workspace.InStatement && _workspace.OverlayOf(autoWriter.File) is not null)
        {
            return $"CHECK constraint {names} on {s.TableName}: multi-row SQL INSERT on a table with AutoNumber column '{autoCol.Name}' and a CHECK constraint is not recorded";
        }
        return null;
    }

    private UpdateOutcome CheckConstraintCheck()
    {
        MutationSemantics s = _table.Semantics;
        if (!s.HasCheckConstraints)
        {
            return default;
        }
        if (s.CheckConstraintsNotAdmitted is { } blobReason)
        {
            return new UpdateOutcome(null, MutationOpen.Rule, blobReason);
        }
        foreach (BoundCheckConstraint c in s.CheckConstraints)
        {
            if (c.Rule is null || c.Column is null)
            {
                return new UpdateOutcome(null, MutationOpen.Rule, $"CHECK constraint '{c.Name}' on {s.TableName} ({c.Expression}): {c.NotAdmitted}");
            }
        }
        string names = DescribeCheckConstraints(s);
        bool allowTxnRsAutoCheckViol = _workspace.InExplicitTransaction
            && _addedInExplicitTransaction
            && _workspace.Depth == 1
            && _workspace.Frames[0].Changes.Count == 0
            && _workspace.Frames[0].StatementCount == 0
            && _workspace.Frames[0].ConsumedAutoNumbers is not { Count: > 0 }
            && !_workspace.InStatement
            && ConflictSource == MutationErrorSource.Recordset
            && _cursor is PopulationCursor { ForwardOnly: false }
            && Mode == EditMode.AddNew
            && s.AutoNumber is not null;
        if (_workspace.InExplicitTransaction && !allowTxnRsAutoCheckViol)
        {
            return new UpdateOutcome(
                null,
                MutationOpen.Rule,
                $"CHECK constraint {names} on {s.TableName}: write inside an explicit transaction (BeginTrans) is not recorded");
        }
        if (s.AutoNumber is { } autoCol)
        {
            if (CheckAutoNumberWithCheckNotAdmitted(s, autoCol, isAddNew: Mode == EditMode.AddNew, requireAddedInTxn: true) is { } autoReason)
            {
                return new UpdateOutcome(null, MutationOpen.Rule, autoReason);
            }
            if (_cells[autoCol.Ordinal].Assigned
                && !(AllowDaoExplicitAutoNumberCheckViolation && Mode == EditMode.AddNew && _workspace.InStatement && _workspace.Depth == 0))
            {
                return new UpdateOutcome(
                    null,
                    MutationOpen.Rule,
                    $"CHECK constraint {names} on {s.TableName}: explicit assignment to AutoNumber column '{autoCol.Name}' on a CHECK table is not recorded");
            }
        }
        if (_table.Writer is null)
        {
            return new UpdateOutcome(
                null,
                MutationOpen.Rule,
                $"CHECK constraint {names} on {s.TableName}: file format cannot be verified without a physical writer");
        }
        PrivateOverlay? overlay = _workspace.OverlayOf(_table.Writer.File);
        bool isMdbCheckUpdate = false;
        if (!_table.Writer.IsVerifiedAccdb(overlay))
        {
            // r-q30-sql-check/mdb-sat-ado-exec, mdb-viol-ado-exec; r-q31-sql-check-2/mdb-* (11 questions);
            // evidence/r-q106-ready-gate/ddl-check-constraints-and-syntax-accdb-mdb (09167f3967.a1 call 234):
            // Jet 4 MDB CHECK enforcement is recorded for single-row autocommit INSERT ... VALUES (ADO & DAO,
            // with/without dbFailOnError, Null, Text <>, two CHECKs, Required 3314 and field ValidationRule 3316),
            // DAO dynaset AddNew without a TableDef validation rule, and violating single-row autocommit DAO SQL
            // UPDATE (3317). Satisfying MDB UPDATE, MDB multi-row statements, MDB table-type recordsets,
            // MDB AutoNumber + CHECK, and MDB ADO recordsets remain Open.
            bool allowedMdbInsert = Mode == EditMode.AddNew
                && _workspace.Depth == 0
                && _table.Writer.IsJet4Mdb(overlay)
                && s.TableRule is null
                && ((_workspace.InStatement && AllowMdbCheckInsert)
                    || (!_workspace.InStatement && ConflictSource == MutationErrorSource.Recordset && _cursor is PopulationCursor { ForwardOnly: false }));
            isMdbCheckUpdate = Mode == EditMode.Edit
                && _workspace.Depth == 0
                && _table.Writer.IsJet4Mdb(overlay)
                && s.TableRule is null
                && _workspace.InStatement
                && AllowMdbCheckUpdate;
            if (!allowedMdbInsert && !isMdbCheckUpdate)
            {
                return new UpdateOutcome(
                    null,
                    MutationOpen.Rule,
                    $"CHECK constraint {names} on {s.TableName}: Jet 4 MDB write enforcement is recorded only for single-row autocommit INSERT ... VALUES (ADO/DAO), DAO recordset AddNew without a TableDef validation rule, and violating single-row autocommit DAO SQL UPDATE (r-q30-sql-check/mdb-*, r-q31-sql-check-2/mdb-*, evidence/r-q106-ready-gate/ddl-check-constraints-and-syntax-accdb-mdb)");
            }
        }
        if (Mode == EditMode.Edit && _originals is not null)
        {
            // r-q30-sql-check leaves open updating a row whose stored values already violate a later-added CHECK.
            foreach (BoundCheckConstraint c in s.CheckConstraints)
            {
                RuleResult origResult = _candidate.EvaluateOriginals(c.Rule!);
                if (origResult.Verdict == RuleVerdict.Reject)
                {
                    return new UpdateOutcome(
                        null,
                        MutationOpen.Rule,
                        $"CHECK constraint '{c.Name}' on {s.TableName}: updating a row whose stored values already violate the CHECK constraint is not recorded");
                }
                if (origResult.Verdict != RuleVerdict.Admit)
                {
                    return new UpdateOutcome(
                        null,
                        MutationOpen.Rule,
                        $"CHECK constraint '{c.Name}' on {s.TableName}: evaluating original row failed ({origResult.Detail ?? origResult.Verdict.ToString()})");
                }
            }
        }

        List<BoundCheckConstraint>? rejected = null;
        List<(BoundCheckConstraint Constraint, string Detail)>? evalFailures = null;
        foreach (BoundCheckConstraint c in s.CheckConstraints)
        {
            if (c.Column!.TypeCode == NativeTypes.Text && CandidateValue(c.Column.Ordinal) is { Kind: NativeKind.Text, Text: { Length: > 0 } candidateText })
            {
                if (candidateText[0] == ' ' && candidateText.AsSpan().TrimStart(' ').Length > 0)
                {
                    return new UpdateOutcome(
                        null,
                        MutationOpen.Rule,
                        $"CHECK constraint '{c.Name}' on {s.TableName}: leading space in Text CHECK value is not recorded (qualified.md R-CAT-1 II-07 Open)");
                }
                foreach (char ch in candidateText)
                {
                    if (ch != ' ' && char.IsWhiteSpace(ch))
                    {
                        return new UpdateOutcome(
                            null,
                            MutationOpen.Rule,
                            $"CHECK constraint '{c.Name}' on {s.TableName}: non-ASCII or non-space whitespace U+{(int)ch:X4} in Text CHECK value is not recorded (qualified.md R-CAT-1 II-07 Open)");
                    }
                }
            }
            RuleResult result = c.Rule!.Evaluate(_candidate);
            switch (result.Verdict)
            {
                case RuleVerdict.Admit:
                    break;
                case RuleVerdict.Reject:
                    (rejected ??= []).Add(c);
                    break;
                case RuleVerdict.Failed:
                    (evalFailures ??= []).Add((c, result.Detail ?? "evaluation failed (not recorded for SQL CHECK)"));
                    break;
                default:
                    (evalFailures ??= []).Add((c, result.Detail ?? result.Verdict.ToString()));
                    break;
            }
        }
        if (evalFailures is { Count: > 0 })
        {
            string failedDesc = string.Join("; ", evalFailures.Select(f => $"'{f.Constraint.Name}': {f.Detail}"));
            string afterRejected = rejected is { Count: > 0 }
                ? $" (alongside rejected {string.Join(", ", rejected.Select(c => $"'{c.Name}'"))})"
                : "";
            return new UpdateOutcome(
                null,
                MutationOpen.Rule,
                $"CHECK constraint evaluation failed on {s.TableName} ({failedDesc}){afterRejected}: SQL CHECK evaluation failure is not recorded");
        }
        if (rejected is { Count: > 1 } && s.CheckConstraintsOrderDisagrees)
        {
            string failedNames = string.Join(", ", rejected.Select(c => $"'{c.Name}'"));
            return new UpdateOutcome(
                null,
                MutationOpen.CheckOrder,
                $"multiple CHECK constraints failed on {s.TableName} ({failedNames}): LvProp CheckConstraints order disagrees with MSysObjects Type 9 Id order, and no record separates the two");
        }
        if (rejected is { Count: > 0 })
        {
            // r-q30-sql-check/ord-two-checks-ab, ord-two-checks-za, ord-two-checks-rev; r-q31-sql-check-2/mdb-two-checks-za:
            // when multiple CHECKs fail and LvProp list order agrees with MSysObjects Id ascending order, the first-added
            // CHECK is reported. r-q30-sql-check/viol-dao-rs, upd-viol-dao-rs, viol-dao-exec-fail, upd-viol-dao-exec-fail,
            // upd-viol-ado-rs; r-q-cat-txn-lock/ii11-ado-check-constraint #64-72; r-oledb-odbc/update-errors #208-228.
            return new UpdateOutcome(new MutationError(MutationError.RuleWithoutText, MutationErrorSource.Recordset, rejected[0].Name, s.TableName));
        }
        if (isMdbCheckUpdate)
        {
            return new UpdateOutcome(
                null,
                MutationOpen.Rule,
                $"CHECK constraint {names} on {s.TableName}: Jet 4 MDB satisfying SQL UPDATE on a CHECK table is not recorded (evidence/r-q106-ready-gate/ddl-check-constraints-and-syntax-accdb-mdb 09167f3967.a1 call 234 records violating UPDATE -> 3317 only)");
        }
        if (allowTxnRsAutoCheckViol)
        {
            return new UpdateOutcome(
                null,
                MutationOpen.Rule,
                $"CHECK constraint {names} on {s.TableName}: satisfying write inside an explicit transaction (BeginTrans) is not recorded");
        }
        if (s.AutoNumber is { } explicitSatAuto && _cells[explicitSatAuto.Ordinal].Assigned)
        {
            return new UpdateOutcome(
                null,
                MutationOpen.Rule,
                $"CHECK constraint {names} on {s.TableName}: explicit assignment to AutoNumber column '{explicitSatAuto.Name}' satisfying CHECK is not recorded");
        }
        if (Mode == EditMode.Edit)
        {
            // r-q30-sql-check/upd-other-col-*, null-upd-ado-exec; r-q31-sql-check-2/multi-upd-*, rs-edit-*,
            // null-upd-text-table-ado: ACCDB SQL UPDATE and DAO/ADO recordset Edit are recorded when modifying another
            // column or setting a checked Long column to a non-null satisfying value; setting a checked Long column to
            // NULL is recorded only for ADO Connection.Execute UPDATE.
            bool anyCheckedAssigned = false;
            bool anyCheckedNull = false;
            bool allAssignedLong = true;
            foreach (BoundCheckConstraint c in s.CheckConstraints)
            {
                ColumnDescriptor?[] checkedCols = c.SecondColumn is not null ? [c.Column, c.SecondColumn] : [c.Column];
                foreach (ColumnDescriptor? checkedCol in checkedCols)
                {
                    if (checkedCol is null)
                    {
                        continue;
                    }
                    int ord = checkedCol.Ordinal;
                    if (_cells[ord].Assigned)
                    {
                        anyCheckedAssigned = true;
                        if (CandidateValue(ord).Kind == NativeKind.Null)
                        {
                            anyCheckedNull = true;
                        }
                        if (checkedCol.TypeCode != NativeTypes.Long)
                        {
                            allAssignedLong = false;
                        }
                    }
                }
            }
            if (anyCheckedAssigned && !allAssignedLong)
            {
                return new UpdateOutcome(
                    null,
                    MutationOpen.Rule,
                    $"CHECK constraint {names} on {s.TableName}: modifying a checked non-Long column to a satisfying value is not recorded");
            }
            if (anyCheckedNull && (!_workspace.InStatement || !AllowAdoCheckNullUpdate))
            {
                return new UpdateOutcome(
                    null,
                    MutationOpen.Rule,
                    $"CHECK constraint {names} on {s.TableName}: setting a checked column to NULL is recorded only for ADO Connection.Execute UPDATE (r-q30-sql-check/null-upd-ado-exec, r-q31-sql-check-2/null-upd-text-table-ado)");
            }
        }
        return default;
    }

    private static string DescribeCheckConstraints(MutationSemantics s) =>
        s.CheckConstraints.Count > 0
            ? string.Join(", ", s.CheckConstraints.Select(c => $"'{c.Name}'"))
            : s.CheckConstraintsNotAdmitted ?? "'CheckConstraints'";

    /// <summary>The Null-in-index check (3058) and the unique check (3022), each its first failure in index order.</summary>
    private (UpdateOutcome NullIndex, int? NullRefusingPhysical, UpdateOutcome Unique, int? RefusingPhysical, bool RefusingIsPrimary) IndexChecks()
    {
        UpdateOutcome nullIndex = default;
        int? nullRefusingPhysical = null;
        IReadOnlyList<IndexCheck> orderedIndexes = _table.Semantics.IndexesByPhysical;
        for (int idx = 0; idx < orderedIndexes.Count; idx++)
        {
            IndexCheck index = orderedIndexes[idx];
            bool anyNull = false;
            IReadOnlyList<ColumnDescriptor> cols = index.Columns;
            for (int ci = 0; ci < cols.Count; ci++)
            {
                anyNull |= CandidateValue(cols[ci].Ordinal).Kind == NativeKind.Null;
            }
            if (anyNull && index.RefusesNull)
            {
                nullIndex = Fail(MutationError.NullInIndex);
                nullRefusingPhysical = index.Physical.Number;
                break;
            }
        }
        for (int idx = 0; idx < orderedIndexes.Count; idx++)
        {
            IndexCheck index = orderedIndexes[idx];
            if (!index.Unique)
            {
                continue;
            }
            int keyCount = index.Columns.Count;
            if (_indexCheckKeyScratch.Length < keyCount)
            {
                _indexCheckKeyScratch = new NativeValue[keyCount];
            }
            Span<NativeValue> key = _indexCheckKeyScratch.AsSpan(0, keyCount);
            bool anyNull = false;
            for (int k = 0; k < keyCount; k++)
            {
                key[k] = CandidateValue(index.Columns[k].Ordinal);
                anyNull |= key[k].Kind == NativeKind.Null;
            }
            if (anyNull)
            {
                // A Null never collides (qualified.md R-SORT-3 Null policy).
                continue;
            }
            if (Mode == EditMode.Edit && !KeyChanged(index))
            {
                continue;
            }
            // The probe reads the tree through this Workspace's overlay (task rf2n). A table without a file has no overlay:
            // the keys of the changes it accepted are nowhere to be read.
            if (_table.Writer is null && _workspace.HasAcceptedChanges(_table.Semantics))
            {
                return (nullIndex, nullRefusingPhysical, new UpdateOutcome(null, MutationOpen.PrivateRowKeys, $"{index.Logical.Name}: rows this Workspace accepted in {_table.Semantics.TableName} have no physical form"), null, false);
            }
            UniqueAnswer answer = _table.Probe?.Probe(index, key, _original, _workspace) ?? UniqueAnswer.NotModelled;
            if (answer == UniqueAnswer.Taken)
            {
                byte pkType = FormatDescriptor.Jet4Family.IndexDescriptor.PrimaryKeyType;
                bool isPrimary = _table.Semantics.Table.LogicalIndexes.Any(l => l.PhysicalNumber == index.Physical.Number && l.IndexType == pkType);
                return (nullIndex, nullRefusingPhysical, Fail(MutationError.Duplicate), index.Physical.Number, isPrimary);
            }
            if (answer == UniqueAnswer.NotModelled)
            {
                return (nullIndex, nullRefusingPhysical, new UpdateOutcome(null, MutationOpen.UniqueIndex, index.Logical.Name), null, false);
            }
        }
        return (nullIndex, nullRefusingPhysical, default, null, false);
    }

    private UpdateOutcome RelationshipUpdateCheck(out IReadOnlyList<CascadeStep>? cascades)
    {
        cascades = null;
        if (_table.Relationships is not { } probe)
        {
            return default;
        }
        var candidate = new NativeValue[_cells.Length];
        for (int i = 0; i < candidate.Length; i++)
        {
            candidate[i] = CandidateValue(i);
        }
        RelationshipOutcome result = probe.CheckUpdate(
            candidate,
            _originals is { } orig ? orig : ReadOnlySpan<NativeValue>.Empty,
            Mode == EditMode.Edit,
            _original,
            _workspace);
        if (result.Verdict == RelationshipVerdict.Admit)
        {
            cascades = result.Cascades;
            return default;
        }
        return MapRelationshipFailure(result);
    }

    private UpdateOutcome MapRelationshipFailure(RelationshipOutcome result) => result.Verdict switch
    {
        RelationshipVerdict.MissingParent => Fail(MutationError.RelatedRecordRequired, result.TableName),
        RelationshipVerdict.HasChildren => Fail(MutationError.RelatedRecordsExist, result.TableName),
        RelationshipVerdict.CheckOrder => new UpdateOutcome(null, MutationOpen.CheckOrder, result.Detail),
        _ => new UpdateOutcome(null, MutationOpen.Relationship, result.Detail ?? $"{_table.Semantics.TableName} relationship check is not modelled"),
    };

    /// <summary>
    /// Execute a parent change together with its catalog-supplied companion hook (e.g., <c>AppendOnly</c>
    /// VersionHistory insert) atomically inside one <see cref="TransactionCoordinator.AcceptBatch"/> so any companion
    /// failure rolls back the parent change with zero bytes written and leaves <see cref="Mode"/>, buffer, counters,
    /// and cursors untouched (BUG-CRB-038; II-08).
    /// </summary>
    private UpdateOutcome AcceptWithCompanionHook(
        MutationSemantics parentSemantics,
        RowChangeKind parentKind,
        RowId? parentOriginal,
        NativeValue[] parentValues,
        bool[] parentAssigned,
        GeneratedTicket? parentTicket,
        CompiledChange parentCompiled,
        Func<TransactionCoordinator, RowChangeKind, IReadOnlyList<NativeValue>, IReadOnlyList<NativeValue>?, UpdateOutcome?> companionHook,
        NativeValue[]? priorOriginals,
        ref LockResource[] footprint,
        LockLifetime held,
        out AcceptOutcome accepted)
    {
        var parentChange = new AcceptedRowChange(parentSemantics, parentKind, parentOriginal, parentValues, parentAssigned, parentTicket, parentCompiled);
        PageCache? batchFile = parentCompiled.Change?.File ?? _table.Footprints?.File;
        List<LockResource> batchFootprint = [.. footprint];
        List<Action>? postCommitActions = null;
        UpdateOutcome? companionFailure = null;
        try
        {
            accepted = _workspace.AcceptBatch(apply =>
            {
                AcceptOutcome parentResult = apply(parentChange);
                if (!parentResult.Accepted)
                {
                    return parentResult;
                }
                ActiveCompanionBatch? previous = t_activeCompanionBatch;
                var batch = new ActiveCompanionBatch(_workspace, batchFile, apply, batchFootprint, held);
                postCommitActions = batch.PostCommitActions;
                t_activeCompanionBatch = batch;
                try
                {
                    UpdateOutcome? afterOutcome = companionHook(_workspace, parentKind, parentValues, priorOriginals);
                    if (afterOutcome is { Succeeded: false } failedAfter)
                    {
                        companionFailure = failedAfter;
                        return new AcceptOutcome(false, failedAfter.Error, failedAfter.Open, failedAfter.Detail);
                    }
                    return new AcceptOutcome(true);
                }
                finally
                {
                    t_activeCompanionBatch = previous;
                }
            });
        }
        catch
        {
            footprint = [.. batchFootprint];
            UnlockFootprint(footprint, held);
            footprint = [];
            throw;
        }

        footprint = [.. batchFootprint];
        if (!accepted.Accepted)
        {
            UnlockFootprint(footprint, held);
            footprint = [];
            return companionFailure ?? new UpdateOutcome(accepted.Error, accepted.Open, accepted.Detail);
        }
        if (postCommitActions is not null)
        {
            for (int i = 0; i < postCommitActions.Count; i++)
            {
                postCommitActions[i]();
            }
        }
        return new UpdateOutcome(null, accepted.Open, accepted.Detail, parentChange);
    }

    /// <summary>
    /// Execute a parent change together with its recorded child-row cascades through
    /// <see cref="TransactionCoordinator.AcceptBatch"/> so every unresolved-file, extent-reservation, overlay-edit,
    /// statement-count, and per-row <see cref="AcceptedRowChange"/> invariant applies to both the parent and every
    /// cascaded child row atomically (and rolls back or commits together inside an explicit BeginTrans:
    /// <c>r-def-cat-txn/txn-cascade-delete-rollback-and-commit</c>).
    /// </summary>
    /// <summary>
    /// Validates that unfiltered SQL <c>DELETE FROM T</c> (<see cref="DeleteEveryRow"/>) targets only an ACCDB table
    /// whose complex columns all resolve in <c>MSysComplexColumns</c> (page 18) to recorded complex types
    /// (<c>ComplexTypeObjectID</c> 37 <c>MSysComplexType_ShortText</c>, 27 <c>MSysComplexType_Long</c>,
    /// 39 <c>MSysComplexType_Attachment</c>, or <c>AppendOnly</c> <c>VersionHistory</c> <c>MSysComplexTypeVH_*</c>),
    /// matching ACE 16's recorded unfiltered page-release fast-path in
    /// <c>evidence/r-q80-ready-gate/compact-complex-all-deleted-rows-accdb</c> (<c>d1d4396056.a1</c> call 79) and
    /// <c>evidence/r-q101-ready-gate/edit-complex-row-delete-accdb</c> (<c>c0d0f99ec8.a1</c> calls 391-394).
    /// Unprobed MVF scalar types remain refused by name.
    /// </summary>
    private UpdateOutcome? TryValidateComplexDeleteEveryRow(MutationSemantics s)
    {
        if (_table.Footprints is not { } fp
            || _table.Writer is not { } writer
            || !writer.IsVerifiedAccdb(_workspace.OverlayOf(writer.File)))
        {
            return new UpdateOutcome(
                null,
                MutationOpen.ColumnType,
                $"NotModelled.Edit.ComplexRowDelete: unfiltered DeleteEveryRow on complex table '{s.TableName}' requires an ACCDB file with a physical compiler (BUG-CRB-038)");
        }

        PrivateOverlay? overlay = _workspace.OverlayOf(fp.File);
        var source = new PageSource(fp.File, overlay);
        FormatDescriptor d = fp.Format;
        ulong extent = PageAllocator.ExtentOf(fp.File, fp.PageCount, overlay);

        ReadOnlyMemory<byte>? ReadPage(uint page)
        {
            using PinLeaseResult pin = source.PinLease(page);
            return pin.Succeeded ? pin.Bytes.ToArray() : null;
        }

        TableDefSegmentView? ccView = TableDefSegmentView.Open(18u, ReadPage, d, 64, out string? ccViewFail);
        TableDefinition? ccDef = ccView is null ? null : TableDefDecoder.Decode(ccView, 18u, d, out ccViewFail);
        if (ccDef is null)
        {
            return new UpdateOutcome(
                null,
                MutationOpen.ColumnType,
                $"NotModelled.Edit.ComplexRowDelete: MSysComplexColumns (page 18) could not be read for '{s.TableName}': {ccViewFail} (BUG-CRB-038)");
        }
        ColumnDescriptor? conceptualCol = ccDef.Columns.FirstOrDefault(static c => string.Equals(c.Name, "ConceptualTableID", StringComparison.OrdinalIgnoreCase));
        ColumnDescriptor? colNameCol = ccDef.Columns.FirstOrDefault(static c => string.Equals(c.Name, "ColumnName", StringComparison.OrdinalIgnoreCase));
        ColumnDescriptor? flatIdCol = ccDef.Columns.FirstOrDefault(static c => string.Equals(c.Name, "FlatTableID", StringComparison.OrdinalIgnoreCase));
        ColumnDescriptor? typeObjCol = ccDef.Columns.FirstOrDefault(static c => string.Equals(c.Name, "ComplexTypeObjectID", StringComparison.OrdinalIgnoreCase));
        if (conceptualCol is null || colNameCol is null || flatIdCol is null || typeObjCol is null)
        {
            return new UpdateOutcome(
                null,
                MutationOpen.ColumnType,
                $"NotModelled.Edit.ComplexRowDelete: MSysComplexColumns (page 18) is missing required column metadata for '{s.TableName}' (BUG-CRB-038)");
        }

        var validatedColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (TableCursor? ccCursor = TableCursor.Open(source, d, ccDef, extent, 0, out TraversalFailure? ccOpenFail))
        {
            if (ccCursor is null)
            {
                return new UpdateOutcome(
                    null,
                    MutationOpen.ColumnType,
                    $"NotModelled.Edit.ComplexRowDelete: MSysComplexColumns scan failed for '{s.TableName}': {ccOpenFail?.Predicate} (BUG-CRB-038)");
            }
            for (MoveOutcome move = ccCursor.MoveFirst(); move == MoveOutcome.Moved; move = ccCursor.MoveNext())
            {
                FieldResult concRead = ccCursor.Read(conceptualCol);
                if (!concRead.Succeeded || concRead.Value.Kind != NativeKind.Long || (int)concRead.Value.Integer != (int)s.Table.FirstPage)
                {
                    continue;
                }
                FieldResult typeRead = ccCursor.Read(typeObjCol);
                int typeObjId = typeRead.Succeeded && typeRead.Value.Kind == NativeKind.Long ? (int)typeRead.Value.Integer : 0;
                bool admittedReleaseType = typeObjId is (27 or 37 or 39)
                    || (s.HasAppendOnlyColumns
                        && typeObjId > 0
                        && IsVersionHistoryComplexTypeObject(source, d, extent, ReadPage, typeObjId));
                if (!admittedReleaseType)
                {
                    return new UpdateOutcome(
                        null,
                        MutationOpen.ColumnType,
                        $"NotModelled.Edit.ComplexRowDelete: unfiltered DeleteEveryRow on table '{s.TableName}' with complex backing type {typeObjId} is not recorded (only Long MVF 27, ShortText MVF 37, Attachment 39, and AppendOnly VersionHistory are recorded in evidence/r-q80-ready-gate/compact-complex-all-deleted-rows-accdb and evidence/r-q101-ready-gate/edit-complex-row-delete-accdb; BUG-CRB-038)");
                }
                FieldResult nameRead = ccCursor.Read(colNameCol);
                FieldResult flatRead = ccCursor.Read(flatIdCol);
                if (!nameRead.Succeeded || nameRead.Value.Kind != NativeKind.Text || string.IsNullOrEmpty(nameRead.Value.Text)
                    || !flatRead.Succeeded || flatRead.Value.Kind != NativeKind.Long || flatRead.Value.Integer <= 0)
                {
                    return new UpdateOutcome(
                        null,
                        MutationOpen.ColumnType,
                        $"NotModelled.Edit.ComplexRowDelete: malformed MSysComplexColumns entry for '{s.TableName}' (BUG-CRB-038)");
                }
                if (!validatedColumns.Add(nameRead.Value.Text))
                {
                    return new UpdateOutcome(
                        null,
                        MutationOpen.ColumnType,
                        $"NotModelled.Edit.ComplexRowDelete: duplicate MSysComplexColumns entry for '{s.TableName}.{nameRead.Value.Text}' (BUG-CRB-038)");
                }
            }
        }

        foreach (ColumnDescriptor col in s.Table.Columns)
        {
            if (col.TypeCode == NativeTypes.Complex && !validatedColumns.Contains(col.Name))
            {
                return new UpdateOutcome(
                    null,
                    MutationOpen.ColumnType,
                    $"NotModelled.Edit.ComplexRowDelete: complex column '{s.TableName}.{col.Name}' has no MSysComplexColumns backing table entry (BUG-CRB-038)");
            }
        }
        return null;
    }

    private UpdateOutcome? TryPlanComplexBackingDeletes(
        MutationSemantics s,
        out List<ComplexBackingDeleteTarget>? targets)
    {
        targets = null;
        if (_table.Footprints is not { } fp
            || _table.Writer is not { } writer
            || !writer.IsVerifiedAccdb(_workspace.OverlayOf(writer.File)))
        {
            return new UpdateOutcome(
                null,
                MutationOpen.ColumnType,
                $"NotModelled.Edit.ComplexRowDelete: deleting a row from complex table '{s.TableName}' requires an ACCDB file with a physical compiler (BUG-CRB-038)");
        }

        // 1. Read every NativeTypes.Complex column value from the current parent row.
        List<(ColumnDescriptor Column, int? ComplexId)> complexCols = [];
        foreach (ColumnDescriptor col in s.Table.Columns)
        {
            if (col.TypeCode != NativeTypes.Complex)
            {
                continue;
            }
            FieldResult read = _cursor.Read(col);
            if (!read.Succeeded)
            {
                return read.Failure switch
                {
                    CursorFailure.NoCurrentRecord => Fail(MutationError.NoCurrentRecord),
                    CursorFailure.DeletedRecord => Fail(MutationError.RecordDeleted),
                    _ => new UpdateOutcome(null, MutationOpen.ColumnType, $"field {col.Name} cannot be read: {read.Detail}"),
                };
            }
            int? cid = read.Value.Kind == NativeKind.Long && read.Value.Integer > 0
                ? (int)read.Value.Integer
                : null;
            complexCols.Add((col, cid));
        }

        // 2. Read MSysComplexColumns (fixed ACCDB page 18) for ConceptualTableID == s.Table.FirstPage.
        PrivateOverlay? overlay = _workspace.OverlayOf(fp.File);
        var source = new PageSource(fp.File, overlay);
        FormatDescriptor d = fp.Format;
        ulong extent = PageAllocator.ExtentOf(fp.File, fp.PageCount, overlay);

        ReadOnlyMemory<byte>? ReadPage(uint page)
        {
            using PinLeaseResult pin = source.PinLease(page);
            return pin.Succeeded ? pin.Bytes.ToArray() : null;
        }

        TableDefSegmentView? ccView = TableDefSegmentView.Open(18u, ReadPage, d, 64, out string? ccViewFail);
        TableDefinition? ccDef = ccView is null ? null : TableDefDecoder.Decode(ccView, 18u, d, out ccViewFail);
        if (ccDef is null)
        {
            return new UpdateOutcome(
                null,
                MutationOpen.ColumnType,
                $"NotModelled.Edit.ComplexRowDelete: MSysComplexColumns (page 18) could not be read for '{s.TableName}': {ccViewFail} (BUG-CRB-038)");
        }
        ColumnDescriptor? conceptualCol = ccDef.Columns.FirstOrDefault(static c => string.Equals(c.Name, "ConceptualTableID", StringComparison.OrdinalIgnoreCase));
        ColumnDescriptor? colNameCol = ccDef.Columns.FirstOrDefault(static c => string.Equals(c.Name, "ColumnName", StringComparison.OrdinalIgnoreCase));
        ColumnDescriptor? flatIdCol = ccDef.Columns.FirstOrDefault(static c => string.Equals(c.Name, "FlatTableID", StringComparison.OrdinalIgnoreCase));
        ColumnDescriptor? typeObjCol = ccDef.Columns.FirstOrDefault(static c => string.Equals(c.Name, "ComplexTypeObjectID", StringComparison.OrdinalIgnoreCase));
        if (conceptualCol is null || colNameCol is null || flatIdCol is null || typeObjCol is null)
        {
            return new UpdateOutcome(
                null,
                MutationOpen.ColumnType,
                $"NotModelled.Edit.ComplexRowDelete: MSysComplexColumns (page 18) is missing required column metadata for '{s.TableName}' (BUG-CRB-038)");
        }

        var flatByColumn = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        using (TableCursor? ccCursor = TableCursor.Open(source, d, ccDef, extent, 0, out TraversalFailure? ccOpenFail))
        {
            if (ccCursor is null)
            {
                return new UpdateOutcome(
                    null,
                    MutationOpen.ColumnType,
                    $"NotModelled.Edit.ComplexRowDelete: MSysComplexColumns scan failed for '{s.TableName}': {ccOpenFail?.Predicate} (BUG-CRB-038)");
            }
            for (MoveOutcome move = ccCursor.MoveFirst(); move == MoveOutcome.Moved; move = ccCursor.MoveNext())
            {
                FieldResult concRead = ccCursor.Read(conceptualCol);
                if (!concRead.Succeeded || concRead.Value.Kind != NativeKind.Long || (int)concRead.Value.Integer != (int)s.Table.FirstPage)
                {
                    continue;
                }
                FieldResult typeRead = ccCursor.Read(typeObjCol);
                int typeObjId = typeRead.Succeeded && typeRead.Value.Kind == NativeKind.Long ? (int)typeRead.Value.Integer : 0;
                // Recorded built-in scalar/text (23..37), Attachment (39), and—for filtered autocommit SQL DELETE on
                // AppendOnly tables (evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr
                // 354891b4ce.a1 call 93, after-cx-src-close pages 42, 61, 63, 64, 66, 67)—dynamic VersionHistory
                // MSysComplexTypeVH_* entries are admitted; unknown complex types stay refused by name.
                bool admittedType = typeObjId is (23 or 25 or 27 or 29 or 31 or 33 or 35 or 37 or 39)
                    || (s.HasAppendOnlyColumns
                        && typeObjId > 0
                        && IsVersionHistoryComplexTypeObject(source, d, extent, ReadPage, typeObjId));
                if (!admittedType)
                {
                    return new UpdateOutcome(
                        null,
                        MutationOpen.ColumnType,
                        $"NotModelled.Edit.ComplexRowDelete: deleting a row from table '{s.TableName}' with AppendOnly VersionHistory or unknown complex backing type {typeObjId} is not recorded (BUG-CRB-038)");
                }
                FieldResult nameRead = ccCursor.Read(colNameCol);
                FieldResult flatRead = ccCursor.Read(flatIdCol);
                if (!nameRead.Succeeded || nameRead.Value.Kind != NativeKind.Text || string.IsNullOrEmpty(nameRead.Value.Text)
                    || !flatRead.Succeeded || flatRead.Value.Kind != NativeKind.Long || flatRead.Value.Integer <= 0)
                {
                    return new UpdateOutcome(
                        null,
                        MutationOpen.ColumnType,
                        $"NotModelled.Edit.ComplexRowDelete: malformed MSysComplexColumns entry for '{s.TableName}' (BUG-CRB-038)");
                }
                if (!flatByColumn.TryAdd(nameRead.Value.Text, (int)flatRead.Value.Integer))
                {
                    return new UpdateOutcome(
                        null,
                        MutationOpen.ColumnType,
                        $"NotModelled.Edit.ComplexRowDelete: duplicate MSysComplexColumns entry for '{s.TableName}.{nameRead.Value.Text}' (BUG-CRB-038)");
                }
            }
        }

        // 3. Validate each complex column's backing table and collect matching backing RowIds for non-empty ComplexIDs.
        var planned = new List<ComplexBackingDeleteTarget>();
        try
        {
            foreach ((ColumnDescriptor col, int? cid) in complexCols)
            {
                if (!flatByColumn.TryGetValue(col.Name, out int flatTableId))
                {
                    DisposeComplexTargets(planned);
                    return new UpdateOutcome(
                        null,
                        MutationOpen.ColumnType,
                        $"NotModelled.Edit.ComplexRowDelete: complex column '{s.TableName}.{col.Name}' has no MSysComplexColumns backing table entry (BUG-CRB-038)");
                }
                if (cid is not { } complexId)
                {
                    continue;
                }
                TableDefSegmentView? flatView = TableDefSegmentView.Open((uint)flatTableId, ReadPage, d, 64, out string? flatFail);
                TableDefinition? flatDef = flatView is null ? null : TableDefDecoder.Decode(flatView, (uint)flatTableId, d, out flatFail);
                if (flatDef is null)
                {
                    DisposeComplexTargets(planned);
                    return new UpdateOutcome(
                        null,
                        MutationOpen.ColumnType,
                        $"NotModelled.Edit.ComplexRowDelete: complex backing table {flatTableId} for '{s.TableName}.{col.Name}' could not be decoded: {flatFail} (BUG-CRB-038)");
                }
                if (flatDef.Columns.Any(static c => c.TypeCode == NativeTypes.Complex))
                {
                    DisposeComplexTargets(planned);
                    return new UpdateOutcome(
                        null,
                        MutationOpen.ColumnType,
                        $"NotModelled.Edit.ComplexRowDelete: nested complex column in backing table {flatTableId} is not recorded (BUG-CRB-038)");
                }
                ColumnDescriptor[] fkCols = [.. flatDef.Columns.Where(static c => c.TypeCode == NativeTypes.Long && (c.ExtendedFlags & 0x08) != 0)];
                if (fkCols.Length != 1)
                {
                    DisposeComplexTargets(planned);
                    return new UpdateOutcome(
                        null,
                        MutationOpen.ColumnType,
                        $"NotModelled.Edit.ComplexRowDelete: complex backing table {flatTableId} for '{s.TableName}.{col.Name}' lacks a unique complex FK column (BUG-CRB-038)");
                }
                ColumnDescriptor fkCol = fkCols[0];
                List<RowId> matchingRows = [];
                using (TableCursor? flatCursor = TableCursor.Open(source, d, flatDef, extent, 0, out TraversalFailure? flatOpenFail))
                {
                    if (flatCursor is null)
                    {
                        DisposeComplexTargets(planned);
                        return new UpdateOutcome(
                            null,
                            MutationOpen.ColumnType,
                            $"NotModelled.Edit.ComplexRowDelete: complex backing table {flatTableId} scan failed: {flatOpenFail?.Predicate} (BUG-CRB-038)");
                    }
                    for (MoveOutcome move = flatCursor.MoveFirst(); move == MoveOutcome.Moved; move = flatCursor.MoveNext())
                    {
                        FieldResult fkRead = flatCursor.Read(fkCol);
                        if (!fkRead.Succeeded)
                        {
                            DisposeComplexTargets(planned);
                            return new UpdateOutcome(
                                null,
                                MutationOpen.ColumnType,
                                $"NotModelled.Edit.ComplexRowDelete: complex backing table {flatTableId} read failed: {fkRead.Detail} (BUG-CRB-038)");
                        }
                        if (fkRead.Value.Kind == NativeKind.Long && (int)fkRead.Value.Integer == complexId && flatCursor.CurrentRow is { } childRow)
                        {
                            matchingRows.Add(childRow);
                        }
                    }
                }
                if (matchingRows.Count > 0)
                {
                    MutationSemantics flatSem = MutationSemantics.Compile($"f_{flatTableId}_{col.Name}", flatDef, null, EmptyRuleBinder.Instance, d.IndexDescriptor);
                    var flatFp = new TableFootprints(fp.File, d, flatDef, extent) { LongValueTicks = fp.LongValueTicks };
                    var flatWriter = new SameWidthWriter(flatFp);
                    planned.Add(new ComplexBackingDeleteTarget(flatSem, flatWriter, matchingRows));
                }
            }
            targets = planned;
            return null;
        }
        catch
        {
            DisposeComplexTargets(planned);
            throw;
        }
    }

    private static bool IsVersionHistoryComplexTypeObject(
        PageSource source,
        FormatDescriptor d,
        ulong extent,
        Func<uint, ReadOnlyMemory<byte>?> readPage,
        int typeObjId)
    {
        TableDefSegmentView? objView = TableDefSegmentView.Open(2u, readPage, d, 64, out _);
        TableDefinition? objDef = objView is null ? null : TableDefDecoder.Decode(objView, 2u, d, out _);
        if (objDef is null)
        {
            return false;
        }
        ColumnDescriptor? idCol = objDef.Columns.FirstOrDefault(static c => string.Equals(c.Name, "Id", StringComparison.OrdinalIgnoreCase));
        ColumnDescriptor? nameCol = objDef.Columns.FirstOrDefault(static c => string.Equals(c.Name, "Name", StringComparison.OrdinalIgnoreCase));
        ColumnDescriptor? typeCol = objDef.Columns.FirstOrDefault(static c => string.Equals(c.Name, "Type", StringComparison.OrdinalIgnoreCase));
        ColumnDescriptor? flagsCol = objDef.Columns.FirstOrDefault(static c => string.Equals(c.Name, "Flags", StringComparison.OrdinalIgnoreCase));
        if (idCol is null || nameCol is null || typeCol is null || flagsCol is null)
        {
            return false;
        }
        using TableCursor? objCursor = TableCursor.Open(source, d, objDef, extent, 0, out _);
        if (objCursor is null)
        {
            return false;
        }
        for (MoveOutcome move = objCursor.MoveFirst(); move == MoveOutcome.Moved; move = objCursor.MoveNext())
        {
            FieldResult idRead = objCursor.Read(idCol);
            if (!idRead.Succeeded || idRead.Value.Kind != NativeKind.Long || (int)idRead.Value.Integer != typeObjId)
            {
                continue;
            }
            FieldResult typeRead = objCursor.Read(typeCol);
            FieldResult nameRead = objCursor.Read(nameCol);
            FieldResult flagsRead = objCursor.Read(flagsCol);
            return typeRead.Succeeded
                && typeRead.Value.Kind == NativeKind.Integer
                && typeRead.Value.Integer == 1
                && flagsRead.Succeeded
                && flagsRead.Value.Kind == NativeKind.Long
                && ((int)flagsRead.Value.Integer & unchecked((int)0x80000000)) != 0
                && nameRead.Succeeded
                && nameRead.Value.Kind == NativeKind.Text
                && nameRead.Value.Text is { } objName
                && objName.StartsWith("MSysComplexTypeVH_", StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    private static void DisposeComplexTargets(List<ComplexBackingDeleteTarget>? targets)
    {
        if (targets is null)
        {
            return;
        }
        for (int i = 0; i < targets.Count; i++)
        {
            targets[i].Semantics.Dispose();
        }
    }

    /// <summary>
    /// Atomically delete a parent ACCDB complex row together with all matching rows across every <c>f_*</c> complex
    /// backing table (and any single-row attachment LVAL slots, retiring emptied LVAL pages <c>0x01 -&gt; 0x09</c>
    /// and queueing them for <c>Close</c>; R-COMPLEX-1, R-SQL-2, BUG-CRB-038;
    /// <c>evidence/r-q80-ready-gate/complex-row-sql-delete-pages-accdb</c> <c>c83dc94e25.a1</c>).
    /// </summary>
    private UpdateOutcome AcceptWithComplexBackingDeletes(
        MutationSemantics parentSemantics,
        RowId parentRow,
        CompiledChange parentCompiled,
        IReadOnlyList<ComplexBackingDeleteTarget> targets,
        ref LockResource[] footprint,
        LockLifetime held,
        out AcceptOutcome accepted)
    {
        accepted = default;
        if (parentCompiled.Change is not { } parentPhysical)
        {
            UnlockFootprint(footprint, held);
            footprint = [];
            return new UpdateOutcome(null, MutationOpen.Publication, parentCompiled.NotWritten ?? "complex row delete requires a physical compiler");
        }
        PageCache file = parentPhysical.File;
        var parentChange = new AcceptedRowChange(parentSemantics, RowChangeKind.Delete, parentRow, [], [], null, parentCompiled);
        List<LockResource> batchFootprint = [.. footprint];
        UpdateOutcome? failureOutcome = null;

        try
        {
            accepted = _workspace.AcceptBatch(apply =>
            {
                AcceptOutcome parentResult = apply(parentChange);
                if (!parentResult.Accepted)
                {
                    return parentResult;
                }
                for (int ti = 0; ti < targets.Count; ti++)
                {
                    ComplexBackingDeleteTarget target = targets[ti];
                    for (int ri = 0; ri < target.Rows.Count; ri++)
                    {
                        RowId childRow = target.Rows[ri];
                        CompiledChange childCompiled = target.Writer.CompileDelete(
                            target.Semantics,
                            childRow,
                            _workspace.OverlayOf(file),
                            deferTableDefCounts: false,
                            tableCursorDelete: false,
                            allowEmptySingleLvalReleaseAtClose: true);
                        if (childCompiled.Change is not { } childPhysical)
                        {
                            return new AcceptOutcome(false, null, MutationOpen.Publication, childCompiled.NotWritten);
                        }
                        LockResource[] extra = [.. childPhysical.Footprint.Where(r => !batchFootprint.Contains(r))];
                        if (extra.Length > 0)
                        {
                            LockAcquisition got = _workspace.Lock(file, extra, held);
                            if (got.Conflict is { } conflict)
                            {
                                failureOutcome = ConflictOutcome(conflict, reportLockedBySession: true);
                                return new AcceptOutcome(false, failureOutcome.Value.Error, failureOutcome.Value.Open, failureOutcome.Value.Detail);
                            }
                            batchFootprint.AddRange(extra);
                        }
                        var childChange = new AcceptedRowChange(target.Semantics, RowChangeKind.Delete, childRow, [], [], null, childCompiled);
                        AcceptOutcome childResult = apply(childChange);
                        if (!childResult.Accepted)
                        {
                            return childResult;
                        }
                    }
                }
                return new AcceptOutcome(true);
            });
        }
        catch
        {
            footprint = [.. batchFootprint];
            UnlockFootprint(footprint, held);
            footprint = [];
            throw;
        }

        footprint = [.. batchFootprint];
        if (!accepted.Accepted)
        {
            UnlockFootprint(footprint, held);
            footprint = [];
            return failureOutcome ?? new UpdateOutcome(accepted.Error, accepted.Open, accepted.Detail);
        }
        return new UpdateOutcome(null, accepted.Open, accepted.Detail, parentChange);
    }

    private UpdateOutcome AcceptWithCascades(
        MutationSemantics parentSemantics,
        RowChangeKind parentKind,
        RowId? parentOriginal,
        NativeValue[] parentValues,
        bool[] parentAssigned,
        GeneratedTicket? parentTicket,
        CompiledChange parentCompiled,
        IReadOnlyList<CascadeStep> cascades,
        ref LockResource[] footprint,
        LockLifetime held,
        out AcceptOutcome accepted,
        Func<TransactionCoordinator, RowChangeKind, IReadOnlyList<NativeValue>, IReadOnlyList<NativeValue>?, UpdateOutcome?>? afterRowMutation = null,
        NativeValue[]? priorOriginals = null)
    {
        accepted = default;
        if (!_workspace.InStatement)
        {
            UnlockFootprint(footprint, held);
            footprint = [];
            return new UpdateOutcome(null, MutationOpen.Relationship, "cascading update or delete outside a SQL action statement (recordset cascade) is not recorded");
        }
        if (parentCompiled.Change is not { } parentPhysical)
        {
            UnlockFootprint(footprint, held);
            footprint = [];
            return new UpdateOutcome(null, MutationOpen.Relationship, "cascading update or delete requires a physical compiler");
        }
        PageCache file = parentPhysical.File;
        for (int i = 0; i < cascades.Count; i++)
        {
            TableEditContext targetCtx = cascades[i].TargetContext;
            if (targetCtx.Footprints is not { } targetFp || !ReferenceEquals(targetFp.File, file))
            {
                UnlockFootprint(footprint, held);
                footprint = [];
                return new UpdateOutcome(null, MutationOpen.Relationship, "cross-file cascade is not recorded");
            }
            if (targetCtx.Writer is null)
            {
                UnlockFootprint(footprint, held);
                footprint = [];
                return new UpdateOutcome(null, MutationOpen.Publication, $"cascade target table '{targetCtx.Semantics.TableName}' has no physical compiler");
            }
            if (targetCtx.Semantics.HasCheckConstraints)
            {
                // R-CAT-1, W-07/ddl-full-coverage (evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-accdb,
                // evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-mdb calls 123 & 129):
                // autocommit (Depth == 0) SQL UPDATE/DELETE cascade onto a child table with a CHECK constraint is admitted
                // for Delete and for Modify when every CHECK constraint is bound and admits the cascaded row;
                // transactions (Depth > 0) and cascade-triggered CHECK violations stay refused by name.
                string? cascadeCheckRefusal = _workspace.Depth > 0
                    ? $"CHECK constraint {DescribeCheckConstraints(targetCtx.Semantics)} on {targetCtx.Semantics.TableName}: cascading write onto a table with a CHECK constraint inside a transaction (depth {_workspace.Depth}) is not recorded"
                    : ValidateCascadeCheckConstraints(cascades[i], targetCtx.Semantics);
                if (cascadeCheckRefusal is not null)
                {
                    UnlockFootprint(footprint, held);
                    footprint = [];
                    return new UpdateOutcome(null, MutationOpen.Rule, cascadeCheckRefusal);
                }
            }
            if (cascades[i].Kind == RowChangeKind.Modify && HasCalculatedColumns(targetCtx.Semantics))
            {
                UnlockFootprint(footprint, held);
                footprint = [];
                return new UpdateOutcome(
                    null,
                    MutationOpen.Relationship,
                    $"update cascade into child table '{targetCtx.Semantics.TableName}' with calculated column(s) is not recorded (BUG-CRB-038)");
            }
            if (cascades[i].Kind == RowChangeKind.Delete && HasComplexOrAppendOnlyBacking(targetCtx.Semantics))
            {
                UnlockFootprint(footprint, held);
                footprint = [];
                return new UpdateOutcome(
                    null,
                    MutationOpen.Relationship,
                    $"delete cascade into child table '{targetCtx.Semantics.TableName}' with complex, Attachment, or AppendOnly VersionHistory backing table(s) is not recorded; refusing before mutation to prevent orphaned backing rows/LVAL chains (BUG-CRB-038)");
            }
        }
        // Acquire initial row locks on every cascade target before opening the OperationFrame.
        // In-process lock conflict on a cascade child row is not recorded (only cross-process is:
        // r-fix-cat-txn/txn-xproc-cascade-delete-vs-pending-child-edit-final), so refuse by name rather than emitting 3188.
        var batchFootprintSet = new HashSet<LockResource>(footprint.Length + cascades.Count);
        for (int fi = 0; fi < footprint.Length; fi++)
        {
            batchFootprintSet.Add(footprint[fi]);
        }
        List<LockResource> childRowLocks = [];
        foreach (CascadeStep step in cascades)
        {
            LockResource rowLock = TableFootprints.Row(step.TargetRow);
            if (batchFootprintSet.Add(rowLock))
            {
                childRowLocks.Add(rowLock);
            }
        }
        if (childRowLocks.Count > 0)
        {
            LockAcquisition got = _workspace.Lock(file, childRowLocks.ToArray(), held);
            if (got.Conflict is { } conflict)
            {
                UnlockFootprint(footprint, held);
                footprint = [];
                return new UpdateOutcome(null, MutationOpen.Conflict, $"in-process lock conflict on cascade child page {conflict.Resource.Page} ({conflict.Resource.Purpose}) held by locker {conflict.Holder.Value} is not recorded");
            }
            footprint = [.. footprint, .. childRowLocks];
        }

        var parentChange = new AcceptedRowChange(parentSemantics, parentKind, parentOriginal, parentValues, parentAssigned, parentTicket, parentCompiled);
        List<LockResource> batchFootprint = [.. footprint];
        List<LockResource> extraScratch = [];
        List<Action>? postCommitActions = null;
        UpdateOutcome? companionFailure = null;
        try
        {
            accepted = _workspace.AcceptBatch(apply =>
            {
                AcceptOutcome parentResult = apply(parentChange);
                if (!parentResult.Accepted)
                {
                    return parentResult;
                }
                foreach (CascadeStep step in cascades)
                {
                    TableEditContext childCtx = step.TargetContext;
                    SameWidthWriter childWriter = childCtx.Writer!;
                    CompiledChange childCompiled = step.Kind == RowChangeKind.Delete
                        ? childWriter.CompileDelete(childCtx.Semantics, step.TargetRow, _workspace.OverlayOf(file), deferTableDefCounts: false, tableCursorDelete: false, allowMdbSinglePageEmpty: _workspace.InStatement && _workspace.Depth == 0)
                        : childWriter.Compile(
                            childCtx.Semantics,
                            step.TargetRow,
                            step.NewValues!,
                            _workspace.OverlayOf(file),
                            inStatement: _workspace.InStatement,
                            inExplicitTransaction: _workspace.Depth > 0,
                            hasPriorGlobalMapActivity: _workspace.HasGlobalMapActivity(file),
                            hasUnpublishedGlobalMapActivity: _workspace.HasUnpublishedGlobalMapActivity(file),
                            sessionReservedPages: _workspace.SessionReservedPages(file, includeSharedRollbackExtent: _workspace.InStatement),
                            reusableExtentSession: _workspace.HasReusableExtentSession(file),
                            allowNonContiguousReserved: _workspace.InStatement && _workspace.AllowNonContiguousReserved(file),
                            allowInteriorReserved: _workspace.InStatement,
                            allowPastExtentGap: !_workspace.IsExclusiveSession(file));
                    if (childCompiled.Change is not { } childPhysical)
                    {
                        return new AcceptOutcome(false, null, MutationOpen.Publication, $"cascade {step.Kind} on {childCtx.Semantics.TableName} row {step.TargetRow}: {childCompiled.NotWritten}");
                    }
                    extraScratch.Clear();
                    IReadOnlyList<LockResource> childFp = childPhysical.Footprint;
                    for (int ci = 0; ci < childFp.Count; ci++)
                    {
                        LockResource res = childFp[ci];
                        if (!batchFootprintSet.Contains(res) && !extraScratch.Contains(res))
                        {
                            extraScratch.Add(res);
                        }
                    }
                    if (extraScratch.Count > 0)
                    {
                        LockResource[] extra = [.. extraScratch];
                        LockAcquisition got = _workspace.Lock(file, extra, held);
                        if (got.Conflict is { } conflict)
                        {
                            return new AcceptOutcome(false, null, MutationOpen.Conflict, $"in-process lock conflict on cascade child page {conflict.Resource.Page} ({conflict.Resource.Purpose}) held by locker {conflict.Holder.Value} is not recorded");
                        }
                        for (int ei = 0; ei < extra.Length; ei++)
                        {
                            batchFootprintSet.Add(extra[ei]);
                            batchFootprint.Add(extra[ei]);
                        }
                    }
                    NativeValue[] childValues = step.NewValues ?? [];
                    var childChange = new AcceptedRowChange(
                        childCtx.Semantics,
                        step.Kind,
                        step.TargetRow,
                        childValues,
                        new bool[childValues.Length],
                        null,
                        childCompiled);
                    AcceptOutcome childResult = apply(childChange);
                    if (!childResult.Accepted)
                    {
                        return childResult;
                    }
                }
                if (afterRowMutation is not null)
                {
                    ActiveCompanionBatch? previous = t_activeCompanionBatch;
                    var batch = new ActiveCompanionBatch(_workspace, file, apply, batchFootprint, held);
                    postCommitActions = batch.PostCommitActions;
                    t_activeCompanionBatch = batch;
                    try
                    {
                        UpdateOutcome? afterOutcome = afterRowMutation(_workspace, parentKind, parentValues, priorOriginals);
                        if (afterOutcome is { Succeeded: false } failedAfter)
                        {
                            companionFailure = failedAfter;
                            return new AcceptOutcome(false, failedAfter.Error, failedAfter.Open, failedAfter.Detail);
                        }
                    }
                    finally
                    {
                        t_activeCompanionBatch = previous;
                    }
                }
                return new AcceptOutcome(true);
            });
        }
        catch
        {
            footprint = [.. batchFootprint];
            UnlockFootprint(footprint, held);
            footprint = [];
            throw;
        }

        footprint = [.. batchFootprint];
        if (!accepted.Accepted)
        {
            UnlockFootprint(footprint, held);
            footprint = [];
            return companionFailure ?? new UpdateOutcome(accepted.Error, accepted.Open, accepted.Detail);
        }
        if (postCommitActions is not null)
        {
            for (int i = 0; i < postCommitActions.Count; i++)
            {
                postCommitActions[i]();
            }
        }
        return new UpdateOutcome(null, accepted.Open, accepted.Detail, parentChange);
    }

    private bool KeyChanged(IndexCheck index)
    {
        foreach (ColumnDescriptor c in index.Columns)
        {
            if (_cells[c.Ordinal].State != CellState.Unchanged)
            {
                return true;
            }
        }
        return false;
    }

    private void RestoreCounterAfterNotModelled()
    {
        if (_hadNotModelledRefusal
            && !_autoNumberPersisted
            && _counterBeforeAddNew is long savedBefore
            && _ticket is not null
            && _table.Counter is { Increment: not 0 } ctr
            && ctr.Last == _ticket.Value
            && (_table.Semantics.HasCheckConstraints || _deferredNonEmptyAttachmentAutoNumber || ctr.Increment != 1))
        {
            ctr.Reseed(savedBefore, allowNonUnit: ctr.Increment != 1);
        }
    }

    private void ReleaseTicket()
    {
        if (_ticket is not null)
        {
            _ticket.Disposition = TicketDisposition.ConsumedWithoutRow;
            _ticket = null;
        }
    }

    /// <summary>End the edit: its pending-edit lock ends with it (WRITE-TIMING: Update, CancelUpdate, a move, Close).</summary>
    private void Clear()
    {
        Array.Clear(_cells);
        ClearAllStagedChunks();
        _original = null;
        _originals = null;
        _conflictReported = false;
        _counterBeforeAddNew = null;
        _wrappedAutoNumber = false;
        _autoNumberPersisted = false;
        _deferredNonEmptyAttachmentAutoNumber = false;
        _addedInExplicitTransaction = false;
        _hadNotModelledRefusal = false;
        ReleaseEditLock();
        Mode = EditMode.None;
    }

    /// <summary>
    /// The candidate row a rule reads (II-10 §21: "Cross-field rules see the qualified proposed-row version"): the buffer's
    /// cells, with at most one provisional candidate in place during a ValidateOnSet check. It never moves.
    /// </summary>
    private static string? ValidateCascadeCheckConstraints(CascadeStep step, MutationSemantics sem)
    {
        if (sem.CheckConstraintsNotAdmitted is { } blobReason)
        {
            return blobReason;
        }
        if (step.Kind == RowChangeKind.Delete)
        {
            return null;
        }
        if (step.Kind != RowChangeKind.Modify || step.NewValues is null)
        {
            return $"CHECK constraint {DescribeCheckConstraints(sem)} on {sem.TableName}: cascading {step.Kind} onto a table with a CHECK constraint is not recorded";
        }
        using var targetRow = new CascadeTargetRow(sem.Table, step.NewValues);
        foreach (BoundCheckConstraint c in sem.CheckConstraints)
        {
            if (c.Rule is null || c.Column is null)
            {
                return $"CHECK constraint '{c.Name}' on {sem.TableName} ({c.Expression}): {c.NotAdmitted}";
            }
            RuleResult res = c.Rule.Evaluate(targetRow);
            if (res.Verdict != RuleVerdict.Admit)
            {
                return $"CHECK constraint '{c.Name}' on {sem.TableName}: cascading UPDATE that violates or fails a CHECK constraint ({res.Verdict}) is not recorded";
            }
        }
        return null;
    }

    private sealed class CascadeTargetRow(TableDefinition table, NativeValue[] values) : IRecordCursor
    {
        public TableDefinition Table => table;
        public bool Bof => false;
        public bool Eof => false;
        public bool NoMatch => false;
        public long RecordCount => 1;
        public MoveOutcome MoveFirst() => MoveOutcome.NotSupported;
        public MoveOutcome MoveLast() => MoveOutcome.NotSupported;
        public MoveOutcome MoveNext() => MoveOutcome.NotSupported;
        public MoveOutcome MovePrevious() => MoveOutcome.NotSupported;
        public MoveOutcome Move(long rows) => MoveOutcome.NotSupported;
        public byte[]? GetBookmark(out CursorFailure? failure)
        {
            failure = CursorFailure.NotObserved;
            return null;
        }
        public CursorFailure? SetBookmark(ReadOnlySpan<byte> bookmark) => CursorFailure.NotObserved;
        public FieldResult Read(ColumnDescriptor column) => new(values[column.Ordinal], null);
        public TextFieldRead ReadText(ColumnDescriptor column)
        {
            NativeValue v = values[column.Ordinal];
            if (v.Kind != NativeKind.Text || v.Text is not { } text)
            {
                return new TextFieldRead(new FieldResult(v, null));
            }
            return new TextFieldRead(MemoryMarshal.AsBytes(text.AsSpan()), new TextShape(text.Length, false, null));
        }
        public void Dispose()
        {
        }
    }

    private sealed class CandidateRow(EditFrame frame) : IRecordCursor
    {
        private int _provisional = -1;
        private NativeValue _provisionalValue;
        private bool _useOriginals;

        public void Provisional(int ordinal, NativeValue value)
        {
            _provisional = ordinal;
            _provisionalValue = value;
        }

        public RuleResult EvaluateOriginals(IMutationRule rule)
        {
            _useOriginals = true;
            try
            {
                return rule.Evaluate(this);
            }
            finally
            {
                _useOriginals = false;
            }
        }

        public TableDefinition Table => frame._table.Semantics.Table;

        public bool Bof => false;

        public bool Eof => false;

        public bool NoMatch => false;

        public long RecordCount => 1;

        public MoveOutcome MoveFirst() => MoveOutcome.NotSupported;

        public MoveOutcome MoveLast() => MoveOutcome.NotSupported;

        public MoveOutcome MoveNext() => MoveOutcome.NotSupported;

        public MoveOutcome MovePrevious() => MoveOutcome.NotSupported;

        public MoveOutcome Move(long rows) => MoveOutcome.NotSupported;

        public byte[]? GetBookmark(out CursorFailure? failure)
        {
            failure = CursorFailure.NotObserved;
            return null;
        }

        public CursorFailure? SetBookmark(ReadOnlySpan<byte> bookmark) => CursorFailure.NotObserved;

        public FieldResult Read(ColumnDescriptor column) => new(Value(column), null);

        public TextFieldRead ReadText(ColumnDescriptor column)
        {
            NativeValue v = Value(column);
            if (v.Kind != NativeKind.Text || v.Text is not { } text)
            {
                return new TextFieldRead(new FieldResult(v, null));
            }
            // The cell's units, borrowed as uncompressed UTF-16LE (Shape.Compressed = false keeps leading U+FEFF verbatim): no copy (The Plan §3.2).
            return new TextFieldRead(MemoryMarshal.AsBytes(text.AsSpan()), new TextShape(text.Length, false, null));
        }

        public void Dispose()
        {
        }

        private NativeValue Value(ColumnDescriptor column) =>
            _useOriginals ? frame._originals![column.Ordinal]
            : column.Ordinal == _provisional ? _provisionalValue
            : frame.CandidateValue(column.Ordinal);
    }
}

/// <summary>
/// The unique probe over a table's stored trees (II-05 §7.3): a table cursor on the index, Seek `=` with the candidate's
/// key, and a hit on a row other than the edited one is a duplicate. The table cursor is the one ISAM Seek; this adds no
/// second key path. It reads the trees through the Workspace's overlay (task rf2n), so the keys of the rows the
/// Workspace changed and has not published count, as they did when each row of a statement was published before the
/// next: a multi-row UPDATE or INSERT ... SELECT, or a level's second Update, checks each row against the ones before
/// it. (No record has two rows of one statement or level colliding with each other; the records' 3022s meet stored rows.)
/// </summary>
public sealed class StoredUniqueProbe : IUniqueProbe
{
    private const int StackSeekKeyBytes = 512;

    private readonly PageCache _cache;
    private readonly FormatDescriptor _d;
    private readonly TableDefinition _table;
    private readonly Dictionary<string, CachedIndexPlan> _plans;

    public StoredUniqueProbe(PageCache cache, FormatDescriptor d, TableDefinition table, ulong pageCount)
    {
        _ = pageCount;
        _cache = cache;
        _d = d;
        _table = table;
        _plans = BuildPlans(table);
    }

    private sealed class CachedIndexPlan(
        PhysicalIndex physical,
        ColumnDescriptor?[] keyColumns,
        FieldKeyCodec?[] codecs,
        KeyCodecRefusal[] refusals)
    {
        public PhysicalIndex Physical { get; } = physical;
        public ColumnDescriptor?[] KeyColumns { get; } = keyColumns;
        public FieldKeyCodec?[] Codecs { get; } = codecs;
        public KeyCodecRefusal[] Refusals { get; } = refusals;
    }

    private static Dictionary<string, CachedIndexPlan> BuildPlans(TableDefinition table)
    {
        var plans = new Dictionary<string, CachedIndexPlan>(table.LogicalIndexes.Count, StringComparer.OrdinalIgnoreCase);
        for (int li = 0; li < table.LogicalIndexes.Count; li++)
        {
            LogicalIndex logical = table.LogicalIndexes[li];
            if (string.IsNullOrEmpty(logical.Name)
                || plans.ContainsKey(logical.Name)
                || table.PhysicalOf(logical) is not { } physical)
            {
                continue;
            }
            var keyColumns = new ColumnDescriptor?[physical.Columns.Count];
            var codecs = new FieldKeyCodec?[physical.Columns.Count];
            var refusals = new KeyCodecRefusal[physical.Columns.Count];
            for (int i = 0; i < physical.Columns.Count; i++)
            {
                int physCol = physical.Columns[i].PhysicalNumber;
                ColumnDescriptor? col = null;
                for (int c = 0; c < table.Columns.Count; c++)
                {
                    if (table.Columns[c].PhysicalNumber == physCol)
                    {
                        col = table.Columns[c];
                        break;
                    }
                }
                keyColumns[i] = col;
                KeyCodecRefusal refusal = KeyCodecRefusal.TypeNotEncoded;
                codecs[i] = col is not null ? IndexKeys.CodecFor(col, out refusal, physical.Columns[i].Ascending) : null;
                refusals[i] = refusal;
            }
            plans[logical.Name] = new CachedIndexPlan(physical, keyColumns, codecs, refusals);
        }
        return plans;
    }

    public UniqueAnswer Probe(IndexCheck index, ReadOnlySpan<NativeValue> key, RowId? self, TransactionCoordinator workspace)
    {
        string indexName = index.Logical.Name;
        if (string.IsNullOrEmpty(indexName)
            || !_plans.TryGetValue(indexName, out CachedIndexPlan? plan)
            || key.Length > plan.Physical.Columns.Count)
        {
            return UniqueAnswer.NotModelled;
        }
        int needed = 0;
        KeyValue[]? rentedValues = null;
        KeyValue v0 = default;
        if (key.Length > 1)
        {
            rentedValues = ArrayPool<KeyValue>.Shared.Rent(key.Length);
        }
        try
        {
            for (int i = 0; i < key.Length; i++)
            {
                if (KeyOf(key[i], index.Columns[i]) is not { } k)
                {
                    return UniqueAnswer.NotModelled;
                }
                if (key.Length == 1)
                {
                    v0 = k;
                }
                else
                {
                    rentedValues![i] = k;
                }
                if (plan.Codecs[i] is { } codec)
                {
                    needed += k.Kind switch
                    {
                        KeyValueKind.Text => codec.MaxFieldBytesFor(Math.Min(k.Text.Length, 255)),
                        KeyValueKind.Bytes => IndexKeys.ChunkedFieldBytes(Math.Max(k.Bytes.Length, 1)),
                        _ => codec.MaxFieldBytes,
                    };
                }
                else if (plan.Refusals[i] == KeyCodecRefusal.SortOrderNotModelled
                    && plan.KeyColumns[i]?.TextSort is { } textSort
                    && !LocaleTextKeys.IsCatalogOnlyUnsupportedSentinel(textSort)
                    && LocaleTextKeys.IsSupported(textSort))
                {
                    needed += k.Kind == KeyValueKind.Text
                        ? LocaleTextKeys.MaxFieldBytesFor(Math.Min(k.Text.Length, 255))
                        : 1;
                }
                else if (plan.Refusals[i] == KeyCodecRefusal.SortOrderNotModelled)
                {
                    CostCounters.Current.SortOrderTextSeekRefusals++;
                    return UniqueAnswer.NotModelled;
                }
                else
                {
                    return UniqueAnswer.NotModelled;
                }
            }
            int bufLen = Math.Max(needed, IndexKeys.MaxUnshortenedKey + 2);
            byte[]? rentedBuf = bufLen > StackSeekKeyBytes ? ArrayPool<byte>.Shared.Rent(bufLen) : null;
            Span<byte> buffer = rentedBuf is null ? stackalloc byte[bufLen] : rentedBuf.AsSpan(0, bufLen);
            try
            {
                int length = 0;
                for (int i = 0; i < key.Length; i++)
                {
                    KeyValue kv = key.Length == 1 ? v0 : rentedValues![i];
                    int written;
                    // Uniqueness is enforced on the stored B-tree key (TextKeyExtent.IndexedPrefix: 255-char prefix for Memo,
                    // matching RowWriter and ACE 3022 in evidence/r-q109-ready-gate/sort-memo-indexing-and-collation-corners-accdb-mdb).
                    if (plan.Codecs[i] is { } codec)
                    {
                        if (!IndexKeys.TryWriteField(buffer[length..], codec, plan.Physical.Columns[i].Ascending, kv, out written, TextKeyExtent.IndexedPrefix))
                        {
                            return UniqueAnswer.NotModelled;
                        }
                    }
                    else
                    {
                        TextSortOrder textSort = plan.KeyColumns[i]!.TextSort!.Value;
                        if (kv.Kind is not (KeyValueKind.Null or KeyValueKind.Text))
                        {
                            return UniqueAnswer.NotModelled;
                        }
                        if (!LocaleTextKeys.TryEncodeField(textSort, kv, plan.Physical.Columns[i].Ascending, buffer[length..], out written, TextKeyExtent.IndexedPrefix))
                        {
                            CostCounters.Current.SortOrderTextSeekRefusals++;
                            return UniqueAnswer.NotModelled;
                        }
                    }
                    length += written;
                }
                length = IndexKeys.FinishComposite(buffer, length);
                ReadOnlySpan<byte> q = buffer[..length];
                PrivateOverlay? overlay = workspace.OverlayOf(_cache);
                var source = new PageSource(_cache, overlay);
                if (!IndexEntryInsert.TryFindEqualKey(source, _d, plan.Physical, _table.FirstPage, q, out bool found, out RowId matchedRow))
                {
                    return UniqueAnswer.NotModelled;
                }
                if (!found)
                {
                    return UniqueAnswer.Free;
                }
                return matchedRow != self ? UniqueAnswer.Taken : UniqueAnswer.Free;
            }
            finally
            {
                if (rentedBuf is not null)
                {
                    ArrayPool<byte>.Shared.Return(rentedBuf);
                }
            }
        }
        finally
        {
            if (rentedValues is not null)
            {
                ArrayPool<KeyValue>.Shared.Return(rentedValues, clearArray: true);
            }
        }
    }

    /// <summary>
    /// A Seek key of the candidate's value: Text up to the 255 units an entry keeps; Null is skipped by the caller.
    /// Memo values longer than 255 UTF-16 units compare on their 255-unit indexed prefix across ASCII, non-ASCII,
    /// descending, and compound keys (<c>evidence/r-q-fmt-sort/memo-prefix-accdb</c> calls 89–206;
    /// <c>evidence/r-sort-3b/memo-index-ddl</c> calls 65–69, 149–217; <c>evidence/r-sort-3b/create-memo</c> and
    /// <c>memo-text255-key</c>); unmodelled sort orders and unencoded locale characters remain refused by
    /// <see cref="TableCursor.Seek"/> (<see cref="IndexRefusal.SortOrderNotModelled"/> /
    /// <see cref="IndexRefusal.KeyNotEncodable"/> -> <see cref="UniqueAnswer.NotModelled"/>).
    /// </summary>
    private static KeyValue? KeyOf(in NativeValue v, ColumnDescriptor column) => v.Kind switch
    {
        NativeKind.Null => null,
        NativeKind.Text when v.Text is { Length: > 255 } =>
            column.TypeCode == NativeTypes.Memo || column.CalculatedResultType == NativeTypes.Memo
                ? KeyValue.OfText(v.Text.AsMemory(0, 255))
                : null,
        _ => EntryKeys.ValueOf(v),
    };
}
