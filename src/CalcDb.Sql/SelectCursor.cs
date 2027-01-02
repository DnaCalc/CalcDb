using System.Numerics;
using System.Runtime.InteropServices;

using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Sql.Execution;
using CalcDb.Sql.Planning;
using CalcDb.Sql.Specialization;
using CalcDb.Sql.Spill;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql;

/// <summary>
/// The values a result keeps (constants, group keys, aggregate results, sort keys): the kernel's and the field reads'
/// values are scalars held inline, BSTRs, or 1D UI1 SAFEARRAYs (bare Binary/OLE projections), so an owned copy is the
/// scalar itself, a new BSTR of the same units, or a new UI1 SAFEARRAY of the same bytes.
/// </summary>
internal static unsafe class SelectValues
{
    public static NativeVariant Copy(in NativeVariant v)
    {
        if (v.Vt == (ushort)VarType.Bstr)
        {
            // II-02 §3 (T-INT-35/36): preserve null BSTR pointer (0 != allocated "") and odd-byte BSTR payloads.
            if (v.Pointer == 0)
            {
                return v;
            }
            nint copy = Bstrs.FromBytes(Bstrs.Bytes(v.Pointer));
            return new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = copy };
        }
        if ((v.Vt & (ushort)VarType.ByRef) != 0)
        {
            return CopyViaOleAut(v);
        }
        if ((v.Vt & (ushort)VarType.Array) != 0)
        {
            if (v.Pointer == 0)
            {
                return v;
            }
            if (v.Vt == (ushort)(VarType.Array | VarType.UI1) && SafeArrays.Dimensions(v.Pointer) == 1)
            {
                (int lower, int count) = SafeArrays.Shape(v.Pointer)[0];
                void* srcPtr = count > 0 ? SafeArrays.ElementPointer(v.Pointer, lower) : null;
                nint copy = SafeArrays.Create(VarType.UI1, (lower, count));
                if (count > 0)
                {
                    try
                    {
                        new ReadOnlySpan<byte>(srcPtr, count)
                            .CopyTo(new Span<byte>(SafeArrays.ElementPointer(copy, lower), count));
                    }
                    catch
                    {
                        using OwnedVariant cleanup = OwnedVariant.TakeArray(copy, VarType.UI1);
                        throw;
                    }
                }
                return new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = copy };
            }
            // II-02 §§3-4: multi-dimensional or non-UI1 SAFEARRAYs delegate to Automation VariantCopy so
            // nested BSTRs, VARIANTs, and COM interface elements are deep-copied / AddRef'd safely.
            return CopyViaOleAut(v);
        }
        if (((v.Vt == (ushort)VarType.Unknown || v.Vt == (ushort)VarType.Dispatch) && v.Pointer != 0)
            || v.Vt == (ushort)VarType.Record)
        {
            return CopyViaOleAut(v);
        }
        return v;
    }

    public static void Clear(ref NativeVariant v)
    {
        if ((v.Vt & (ushort)VarType.ByRef) != 0)
        {
            // Borrowed VT_BYREF cells never own the referent payload.
            v = default;
            return;
        }
        if (v.Vt == (ushort)VarType.Bstr)
        {
            Bstrs.Free(v.Pointer);
        }
        else if ((v.Vt & (ushort)VarType.Array) != 0 && v.Pointer != 0)
        {
            VarType elementType = VarTypes.Base((VarType)v.Vt);
            if (elementType is VarType.Empty or VarType.Null)
            {
                ClearViaOleAut(ref v);
                return;
            }
            using OwnedVariant owned = OwnedVariant.TakeArray(v.Pointer, elementType);
        }
        else if ((v.Vt == (ushort)VarType.Unknown || v.Vt == (ushort)VarType.Dispatch) && v.Pointer != 0)
        {
            using OwnedVariant owned = OwnedVariant.TakeObject(v.Pointer, (VarType)v.Vt);
        }
        else if (v.Vt == (ushort)VarType.Record)
        {
            ClearViaOleAut(ref v);
            return;
        }
        v = default;
    }

    private static NativeVariant CopyViaOleAut(in NativeVariant v)
    {
        NativeVariant src = v;
        using OwnedVariant owned = ByRefVariants.CopyIndirect(&src);
        NativeVariant copy = default;
        owned.TransferTo(&copy);
        return copy;
    }

    private static void ClearViaOleAut(ref NativeVariant v)
    {
        NativeVariant local = v;
        v = default;
        NativeVariant empty = default;
        var targetRef = new NativeVariant
        {
            Vt = (ushort)(VarType.ByRef | VarType.Variant),
            Pointer = (nint)(&local),
        };
        _ = ByRefVariants.TryWriteBack(&targetRef, &empty, lcid: 0, coerce: false, out _);
    }

    /// <summary>IUnknown::AddRef through the COM interface's own vtable (I-02 / D-VALUE-1 / K-VALUE, BUG-CRB-015).</summary>
    internal static uint AddRefUnknown(nint unknown) =>
        ((delegate* unmanaged<nint, uint>)(*(nint**)unknown)[1])(unknown);

    /// <summary>IUnknown::Release through the COM interface's own vtable (I-02 / D-VALUE-1 / K-VALUE, BUG-CRB-015).</summary>
    internal static uint ReleaseUnknown(nint unknown) =>
        ((delegate* unmanaged<nint, uint>)(*(nint**)unknown)[2])(unknown);
}

/// <summary>The DAO recordset type a result is opened as (RecordsetTypeEnum 2, 4, 8): it decides the order of tied rows.</summary>
public enum ResultKind : byte
{
    Dynaset,
    Snapshot,
    ForwardOnly,
}

/// <summary>
/// An occurrence of a SELECT's result: the source row it stands on, its joined tuple (one row or a Null extension per
/// source slot), or its group or union row, and its place in a materialized list.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct ResultRow(RowId Root, int Group, int Index, int Tuple = -1);

/// <summary>
/// One execution of a bound SELECT (II-11 §1 ExecutionInstance; §4 unified <see cref="IPhysicalOperator"/> pipeline;
/// Master Plan §§5.3–5.4, W-14B). Public cursor facade owning cursor positioning (<see cref="PositionState{T}"/>),
/// lazy/chunked occurrence population (<see cref="OccurrenceStore{T}"/>), scalar and bulk batch reads
/// (<see cref="Read"/>, <see cref="TryReadCurrentRow"/>, <see cref="ReadBatch"/>), and live <c>K-PLAN</c> diagnostics
/// (<see cref="InstalledPhysicalPlan"/>, <see cref="CaptureInstalledPlanDiagnostic"/>).
/// </summary>
public sealed unsafe class SelectCursor : IExpressionRow, IDisposable
{
    private readonly BoundSelect _plan;
    private readonly ISqlDatabase _database;
    private readonly RowReader?[] _readers;
    private readonly List<RowId?> _tuples;
    private readonly bool[] _nullExtended;
    private readonly NativeVariant[] _parameters;
    private readonly NativeVariant[] _outerValues;
    private readonly NativeVariant[]? _subqueryCells;
    private readonly bool[]? _cachedValid;
    private readonly bool _isSubquery;
    private readonly bool _skipDeletedRows;
    private readonly IOrderedSource<ResultRow> _producer;
    private readonly OccurrenceStore<ResultRow> _store;
    private readonly PositionState<int> _position;
    private readonly NativeVariant[] _constants;
    private readonly bool[] _constantIsGuid;
    private readonly NativeVariant[] _projected;
    private readonly IReadOnlyList<ResultColumn> _columns;
    private readonly NativeVariant[]? _pivotCells;
    private readonly int _rowHeadingCount;
    private readonly int _pivotWidth;
    private readonly int?[] _types;
    private readonly string?[] _typeOpen;
    private readonly SqlFailure?[] _readFailures;
    private readonly List<NativeVariant> _slots;
    private readonly int _slotWidth;
    private readonly List<NativeVariant> _derivedSlots;
    private SelectProjectionCoercer.ColumnEvaluatorSet? _columnEvaluators;
    // Reusable native BSTR-layout scratch buffers per column (owned by this cursor and freed in Dispose, matching _constants/_projected).
    private nint[]? _textScratch;
    private int[]? _textScratchUnits;
    private ExpressionEvaluator? _whereEvaluator;
    private ExpressionEvaluator? _joinOnEvaluator;

    internal ExpressionEvaluator? GetWhereEvaluator() =>
        _plan.Where is { } where ? (_whereEvaluator ??= where.CreateEvaluator()) : null;
    private readonly int _derivedWidth;
    private readonly List<NativeVariant[]>?[]? _joinedDerived;
    private readonly List<RowId?>?[]? _joinedDerivedBaseRowIds;
    private readonly long[]? _joinedDerivedRow;
    private readonly List<NativeVariant> _complexSlots;
    private readonly int _complexWidth;
    private readonly Ambiguity? _ambiguity;
    private readonly PopulationMode _populationMode;
    private readonly int _initialCandidateCount;
    private readonly string? _populationOpenName;
    private readonly string? _populationOpenDetail;
    private readonly Dictionary<int, SqlFailure>? _unionRowMoveFailures;
    private readonly Dictionary<int, UnionRowFailureDetail>? _unionRowFailureDetails;
    private readonly Dictionary<(int Row, int Col), SqlFailure>? _unionCellReadFailures;
    private int? _unionObservedPrefixCount;
    private SqlFailure? _stickyFetchFailure;
    private SqlFailure? _lastPausedWhereFailure;
    private bool _reachedEnd;
    private bool _navigatedToEof;
    private bool _disposed;
    private int _group = -1;
    private int _derivedRow = -1;

    // Live K-PLAN diagnostic state (populated directly at Open; ZERO retroactive shadow compile in CaptureInstalledPlanDiagnostic!)
    private readonly BoundSelect? _ownedPlan;
    private readonly bool _executedCoveringIndexScan;
    private readonly bool _executedFamily1Pipeline;
    private readonly bool _executedGraceHashJoin;
    private readonly bool _executedIndexedNestedLoopJoin;
    private readonly bool _executedMergeJoin;
    private readonly bool _executedNestedLoopJoin;
    private readonly long _executedInljSeekCount;
    private readonly bool _rootReportedByLiveOperator;
    private readonly List<(NativeVariant[] Values, ColumnSemanticFlags[]? Flags)>? _materializedRows;
    private readonly PhysicalPlan? _installedPhysicalPlan;
    private readonly PlanExecutionTracker? _planTracker;
    private long _reportedOutputRows;
    private long _decodedBytes;
    private long _reportedDecodedBytes;

    internal BoundSelect Plan => _plan;
    internal RowReader PrimaryReader => _readers[0]!;
    internal bool SkipDeletedRows => _skipDeletedRows;
    internal bool IsSubquery => _isSubquery;
    internal SqlFailure? CurrentUnionRowMoveFailure =>
        _unionRowMoveFailures is not null && _position.Current is int cur && _unionRowMoveFailures.TryGetValue(cur, out SqlFailure? f) ? f : null;
    internal UnionRowFailureDetail? CurrentUnionRowFailureDetail =>
        _unionRowFailureDetails is not null && _position.Current is int cur && _unionRowFailureDetails.TryGetValue(cur, out UnionRowFailureDetail? d) ? d : null;
    internal bool HasLivePlanTracker => _planTracker is not null;
    internal List<(NativeVariant[] Values, ColumnSemanticFlags[]? Flags)>? MaterializedRows => _materializedRows;

    /// <summary>Whether the open identified the row order of a join (used by joined UPDATE to guard duplicate-target ordering).</summary>
    internal bool JoinOrderIdentified { get; }

    /// <summary>Whether this cursor has an identified ambiguity run table (used by <see cref="DerivedScopeOp"/>).</summary>
    internal bool HasAmbiguity => _ambiguity is not null;

    /// <summary>Whether this cursor executed live through a Family 1 <see cref="IPhysicalOperator"/> pipeline (Wave R5).</summary>
    internal bool ExecutedFamily1Pipeline => _executedFamily1Pipeline;

    /// <summary>Whether this cursor executed live through <see cref="CoveringIndexScanOp"/> with zero base data-page reads.</summary>
    internal bool ExecutedCoveringIndexScan => _executedCoveringIndexScan;

    /// <summary>Whether a join executed live through <see cref="GraceHashJoinOperator"/> / <see cref="GraceHashJoinOp"/> during open.</summary>
    internal bool ExecutedGraceHashJoin => _executedGraceHashJoin;

    /// <summary>Whether a join executed live through <see cref="IndexedNestedLoopJoinOp"/> during open (Wave R7).</summary>
    internal bool ExecutedIndexedNestedLoopJoin => _executedIndexedNestedLoopJoin;

    /// <summary>Whether a join executed live through <see cref="MergeJoinOp"/> during open (Wave R7).</summary>
    internal bool ExecutedMergeJoin => _executedMergeJoin;

    /// <summary>Whether a join executed live through <see cref="NestedLoopJoinOp"/> during open (Wave R7).</summary>
    internal bool ExecutedNestedLoopJoin => _executedNestedLoopJoin;

    /// <summary>Exact count of live B-tree seeks executed by <see cref="IndexedNestedLoopJoinOp"/> during open (Wave R7).</summary>
    internal long ExecutedInljSeekCount => _executedInljSeekCount;

    /// <summary>For a 2-table join, the outer driver slot (0 or 1); otherwise -1.</summary>
    internal int TwoTableOuterSlot { get; }

    /// <summary>Whether <c>TOP n ... ORDER BY</c> expanded ties past the requested cutoff count.</summary>
    internal bool TopExpandedTies { get; }

    /// <summary>
    /// The unified W-14 <see cref="PhysicalPlan"/> attached directly at <see cref="Open"/> for every top-level cursor
    /// (live, non-null immediately after <see cref="Open"/> with zero retroactive shadow compilation; Wave R8).
    /// </summary>
    public PhysicalPlan? InstalledPhysicalPlan => _installedPhysicalPlan;

    /// <summary>
    /// Compiles (or retrieves from <paramref name="cache"/> / <see cref="ISqlDatabase.PlanCache"/>) the unified W-14
    /// <see cref="PhysicalPlan"/> and captures a pre-execution <c>K-PLAN</c> <see cref="InstalledPlanDiagnostic"/>
    /// (<see cref="InstalledPlanDiagnostic.HasExecuted"/> == <see langword="false"/>) without executing the query or
    /// adding proprietary SQL syntax (II-11 §32, T-SQL-82, W-14 Phase 4).
    /// </summary>
    public static (PhysicalPlan Plan, InstalledPlanDiagnostic PreExecutionDiagnostic) ExplainPlan(
        BoundSelect plan,
        ISqlDatabase database,
        ResultKind kind = ResultKind.Snapshot,
        WorkloadFamily workloadFamily = WorkloadFamily.BulkSqlResidentOrSpilled,
        PreparedPlanCache? cache = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(database);
        PreparedPlanCache? activeCache = cache ?? database.PlanCache;
        if (activeCache is not null)
        {
            CachedQueryPlan cached = activeCache.GetOrPlan(plan, database, kind, workloadFamily);
            return (cached.PhysicalPlan, cached.CapturePreExecutionDiagnostic());
        }
        LogicalPlan logical = LogicalPlanBuilder.Build(plan, database, kind);
        OptimizedLogicalPlan optimized = LogicalOptimizer.Optimize(logical);
        var selector = new AccessPathSelector();
        long planGen = Math.Max(1L, plan.BoundSchemaGeneration > 0 ? plan.BoundSchemaGeneration : database.SchemaGeneration);
        PhysicalPlan physical = selector.Plan(optimized, workloadFamily, planGeneration: planGen);
        InstalledPlanDiagnostic preDiag = physical.Template.BeginExecution().CaptureSnapshot();
        return (physical, preDiag);
    }

    /// <summary>
    /// Captures the honest live <c>K-PLAN</c> <see cref="InstalledPlanDiagnostic"/>
    /// (<see cref="InstalledPlanDiagnostic.SchemaVersion"/> == 1) directly from the live
    /// <see cref="PlanExecutionTracker"/> populated during <see cref="Open"/> and operator execution against
    /// <see cref="InstalledPhysicalPlan"/> (ZERO retroactive shadow re-compilation; II-11 §32, T-SQL-82, T-EVID-38, Wave R8).
    /// </summary>
    public InstalledPlanDiagnostic CaptureInstalledPlanDiagnostic(
        WorkloadFamily workloadFamily = WorkloadFamily.BulkSqlResidentOrSpilled,
        PreparedPlanCache? cache = null)
    {
        _ = workloadFamily;
        _ = cache;
        if (_planTracker is null)
        {
            throw new InvalidOperationException("Live PlanExecutionTracker is only initialized on top-level cursors opened via SelectCursor.Open.");
        }
        SyncLiveTrackerState(_planTracker, _installedPhysicalPlan?.Root.OperatorId);
        return _planTracker.CaptureSnapshot();
    }

    private void SyncLiveTrackerState(PlanExecutionTracker tracker, int? rootOperatorId)
    {
        long observed = _store.ObservedCount;
        if (rootOperatorId is int rootOpId
            && tracker.TryGetCounters(rootOpId, out PlanOperatorExecutionCounters? counters))
        {
            long alreadyReported = _rootReportedByLiveOperator
                ? Math.Max(_reportedOutputRows, counters!.Snapshot().OutputOccurrences)
                : _reportedOutputRows;
            long delta = observed - alreadyReported;
            if (delta > 0)
            {
                counters!.AddInputOccurrences(delta);
                counters.AddOutputOccurrences(delta);
                _reportedOutputRows = observed;
            }
            long decodedDelta = _decodedBytes - _reportedDecodedBytes;
            if (decodedDelta > 0)
            {
                counters!.AddBytesDecoded(decodedDelta);
                _reportedDecodedBytes = _decodedBytes;
            }
        }

        // Gate 4 M-3: never overwrite caller-supplied terminal dispositions ("Failed", "Cancelled", "Completed").
        if (_stickyFetchFailure is not null)
        {
            tracker.MarkCompletedIfActive("Failed");
        }
        else if (_navigatedToEof || (_position.Eof && _store.ObservedCount == 0))
        {
            tracker.MarkCompletedIfActive("Completed");
        }
        else if (_disposed)
        {
            tracker.MarkCompletedIfActive("Disposed");
        }
        else
        {
            tracker.MarkExecutionStarted(rootOperatorId);
        }
    }

    private SelectCursor(BoundSelect plan, RowReader?[] readers, Prepared prepared, ResultKind kind, bool skipDeletedRows = false, BoundSelect? ownedPlan = null)
    {
        _plan = plan;
        _ownedPlan = ownedPlan;
        _database = prepared.Database;
        _installedPhysicalPlan = prepared.InstalledPhysicalPlan;
        _planTracker = prepared.LivePlanTracker;
        _rootReportedByLiveOperator = prepared.RootReportedByLiveOperator;
        _executedCoveringIndexScan = prepared.ExecutedCoveringIndexScan;
        _executedFamily1Pipeline = prepared.ExecutedFamily1Pipeline;
        _executedGraceHashJoin = prepared.ExecutedGraceHashJoin;
        _executedIndexedNestedLoopJoin = prepared.ExecutedIndexedNestedLoopJoin;
        _executedMergeJoin = prepared.ExecutedMergeJoin;
        _executedNestedLoopJoin = prepared.ExecutedNestedLoopJoin;
        _executedInljSeekCount = prepared.ExecutedInljSeekCount;
        _materializedRows = prepared.StreamMaterializesValues ? [] : null;
        Kind = kind;
        JoinOrderIdentified = prepared.JoinOrderIdentified;
        TwoTableOuterSlot = prepared.TwoTableOuterSlot;
        TopExpandedTies = prepared.TopExpandedTies;
        _readers = readers;
        _tuples = prepared.Tuples;
        _nullExtended = new bool[readers.Length];
        _parameters = prepared.Parameters;
        _outerValues = prepared.OuterValues;
        _subqueryCells = prepared.SubqueryCells;
        _cachedValid = prepared.CachedValid;
        _isSubquery = prepared.IsSubquery;
        _skipDeletedRows = skipDeletedRows;
        _constants = prepared.Constants;
        _constantIsGuid = prepared.ConstantIsGuid;
        _columns = prepared.Columns;
        _pivotCells = prepared.PivotCells;
        _rowHeadingCount = prepared.RowHeadingCount;
        _pivotWidth = prepared.PivotWidth;
        _projected = new NativeVariant[_columns.Count];
        _types = prepared.Types;
        _typeOpen = prepared.TypeOpen;
        _readFailures = prepared.ReadFailures;
        _slots = prepared.Slots;
        _slotWidth = prepared.SlotWidth;
        _derivedSlots = prepared.DerivedSlots;
        _derivedWidth = prepared.DerivedWidth;
        _joinedDerived = prepared.JoinedDerived;
        _joinedDerivedBaseRowIds = prepared.JoinedDerivedBaseRowIds;
        _joinedDerivedRow = prepared.JoinedDerived is null ? null : new long[readers.Length];
        if (_joinedDerivedRow is not null)
        {
            Array.Fill(_joinedDerivedRow, -1L);
        }
        _complexSlots = prepared.ComplexSlots;
        _complexWidth = prepared.ComplexWidth;
        _ambiguity = prepared.Ambiguity;
        _populationMode = prepared.PopulationMode;
        _initialCandidateCount = prepared.InitialCandidateCount;
        _populationOpenName = prepared.PopulationOpenName;
        _populationOpenDetail = prepared.PopulationOpenDetail;
        _unionRowMoveFailures = prepared.UnionRowMoveFailures;
        _unionRowFailureDetails = prepared.UnionRowFailureDetails;
        _unionCellReadFailures = prepared.UnionCellReadFailures;
        Updatable = plan.TryUpdatable(kind, out string? updatableOpen);
        UpdatableOpen = updatableOpen;
        bool forwardOnly = kind == ResultKind.ForwardOnly;
        _producer = prepared.Rows is { } rows ? new ListSource(rows)
            : prepared.StreamOperator is { } streamOp ? new OperatorRowSource(this, streamOp, prepared.StreamOperatorContext!, prepared.StreamMaterializesValues)
            : prepared.StreamIndex is { } nav ? new FilteredIndexScan(this, nav)
            : new FilteredScan(this, prepared.StreamCandidates);
        bool rowByRowChunk = forwardOnly || _populationMode == PopulationMode.LazyRowByRow;
        _store = new OccurrenceStore<ResultRow>(_producer, firstMoveChunk: rowByRowChunk ? 1 : 500, isPaused: () => (_producer as IPendingWhereSource)?.HasPausedFailure ?? false);
        if (_store.ObservedCount == 0 && _producer is IPendingWhereSource initPending && initPending.TryTakeFailureForIndex(0, out SqlFailure? initFail))
        {
            RecordFetchFailure(initFail!);
        }
        if (_populationMode is PopulationMode.CompleteAtOpen or PopulationMode.NoFromScalar)
        {
            // CUR-POP: eager-full shapes (evidence/r-q117-dao-count-and-positions/plain-accdb et al.) and FROM-less scalar SELECT
            // populate whole at open.
            _store.ProduceAll();
            if (_producer is IPendingWhereSource allPending && allPending.TryTakeFailureForAny(out SqlFailure? openAllFail))
            {
                RecordFetchFailure(openAllFail!);
            }
        }
        _reachedEnd = _store.Complete && _stickyFetchFailure is null && !((_producer as IPendingWhereSource)?.HasPausedFailure ?? false);
        _position = new PositionState<int>(_store, forwardOnly);
    }

    public IReadOnlyList<ResultColumn> Columns => _columns;

    internal bool LastReadIsGuid { get; private set; }

    /// <summary>The cursor kind this result was opened as.</summary>
    public ResultKind Kind { get; }

    /// <summary>The expression context the plan was bound with.</summary>
    public ExpressionContext Context => _plan.Context;

    public bool Bof => _position.Bof;

    public bool Eof => _position.Eof;

    /// <summary>Current position tag for DAO-level named refusals.</summary>
    public PositionTag PositionTag => _position.Tag;

    /// <summary>True when the underlying occurrence store is complete AND end observation has succeeded cleanly.</summary>
    public bool IsEndObserved => _store.Complete
        && _reachedEnd
        && _stickyFetchFailure is null
        && !((_producer as IPendingWhereSource)?.HasPausedFailure ?? false);

    /// <summary>Current observed 0-based ordinal when positioned on a row, or null at BOF/EOF/empty.</summary>
    public int? CurrentOrdinal => _position.Tag == PositionTag.At ? _position.Current : null;

    /// <summary>
    /// Position directly in O(1) on an already-observed occurrence ordinal (Wave 1 perf: COM-01/COM-07/COM-08).
    /// Returns false when the ordinal is outside the observed prefix or special failure/forward-only rules apply.
    /// </summary>
    public bool TryJumpToObserved(int ordinal, bool preserveNoMatch = false)
    {
        if (_stickyFetchFailure is not null
            || _unionRowMoveFailures is { Count: > 0 }
            || _position.ForwardOnly
            || _position.Tag is PositionTag.CloneRequeried or PositionTag.Empty
            || ordinal < 0
            || ordinal >= _store.ObservedCount
            || (ordinal > 0 && !_store.FirstMoveDone && !_store.Complete))
        {
            return false;
        }
        FetchFailure = null;
        return _position.JumpTo(ordinal, preserveNoMatch);
    }

    internal bool PrepareCurrentTupleRow(int sourceIndex, out RowId? rowId)
    {
        if (_position.Current is not int ordinal)
        {
            rowId = null;
            return false;
        }
        ResultRow row = _store[ordinal];
        Stand(row);
        if ((uint)sourceIndex < (uint)_plan.Sources.Count && _plan.Sources[sourceIndex].Subquery is not null)
        {
            if (_readers.Length > 1)
            {
                long dIdx = _joinedDerivedRow is not null ? _joinedDerivedRow[sourceIndex] : -1;
                List<RowId?>? baseIds = _joinedDerivedBaseRowIds?[sourceIndex];
                rowId = dIdx >= 0 && baseIds is not null && dIdx < baseIds.Count ? baseIds[(int)dIdx] : null;
            }
            else
            {
                rowId = sourceIndex == 0 && row.Root != default ? row.Root : null;
            }
            return true;
        }
        if (row.Tuple >= 0 && _readers.Length > 1)
        {
            rowId = _tuples[(row.Tuple * _readers.Length) + sourceIndex];
        }
        else
        {
            rowId = sourceIndex == 0 ? row.Root : null;
        }
        return true;
    }

    /// <summary>
    /// Resolves the current row's base <see cref="RowId"/> for source slot <c>0</c> without decoding any column bytes
    /// or allocating managed memory (<c>W225B</c>).
    /// </summary>
    public bool TryStandCurrentRowId(out RowId rowId) => TryStandCurrentRowId(0, out rowId);

    /// <summary>
    /// Resolves the current row's base <see cref="RowId"/> for <paramref name="sourceIndex"/> directly from the
    /// cursor's positioned <see cref="ResultRow"/> / tuple table without decoding any column bytes or allocating
    /// managed memory (<c>W225B</c>). Returns <c>false</c> when disposed, at BOF/EOF/empty, <paramref name="sourceIndex"/>
    /// is out of range, the query has no base <see cref="RowId"/> at that slot (aggregate, UNION, crosstab, derived
    /// table, FROM-less scalar), or the slot is NULL-extended in an outer join.
    /// </summary>
    public bool TryStandCurrentRowId(int sourceIndex, out RowId rowId)
    {
        rowId = default;
        if (_disposed
            || _position.Tag != PositionTag.At
            || _position.Current is not int ordinal
            || _plan.IsUnion
            || _plan.IsCrosstab
            || _plan.Grouped
            || (uint)sourceIndex >= (uint)_plan.Sources.Count
            || _plan.Sources[sourceIndex].Subquery is not null)
        {
            return false;
        }
        ResultRow row = _store[ordinal];
        if (row.Group >= 0)
        {
            return false;
        }
        if (row.Tuple < 0 || (row.Root != default && _plan.Sources.Count == 1))
        {
            if (sourceIndex != 0 || row.Root == default)
            {
                return false;
            }
            rowId = row.Root;
            return true;
        }
        if (_readers.Length == 0 || (uint)sourceIndex >= (uint)_readers.Length)
        {
            return false;
        }
        int tupleSlot = (row.Tuple * _readers.Length) + sourceIndex;
        if ((uint)tupleSlot >= (uint)_tuples.Count || _tuples[tupleSlot] is not { } id || id == default)
        {
            return false;
        }
        rowId = id;
        return true;
    }

    /// <summary>The occurrences populated so far (CUR-POP).</summary>
    public long RecordCount => _unionObservedPrefixCount ?? _store.ObservedCount;

    /// <summary>True when this cursor represents a FROM-less scalar SELECT whose DAO RecordCount reports -1 at BOF/EOF.</summary>
    public bool IsNoFromScalar => _populationMode == PopulationMode.NoFromScalar;

    /// <summary>
    /// Why <see cref="RecordCount"/> is not decided by retained ACE records in the current state, or null when allowed
    /// (<see cref="TryRecordCount"/>).
    /// </summary>
    public string? RecordCountOpen => TryRecordCount(out _, out _, out string? detail) ? null : detail;

    /// <summary>
    /// Read <see cref="RecordCount"/> when the current population state is backed by a retained ACE record (CUR-POP),
    /// or return false with a <c>NotModelled.QueryRecordCount.*</c> name and reason when unrecorded.
    /// </summary>
    public bool TryRecordCount(out long count, out string? openName, out string? openDetail)
    {
        if (_unionObservedPrefixCount is int unionPrefix)
        {
            // evidence/r-q126-order-agg-union/union-all-row-failures-{accdb,mdb} (f28..f30):
            // after MoveLast stops on a failing UNION ALL row, RecordCount reports the good prefix count.
            count = unionPrefix;
            openName = null;
            openDetail = null;
            return true;
        }
        if ((_stickyFetchFailure ?? FetchFailure ?? _lastPausedWhereFailure) is { } fetch)
        {
            count = 0;
            openName = "NotModelled.QueryRecordCount.FetchFailure";
            openDetail = "RecordCount after a fetch failure during streaming is not modelled: " + fetch.Message;
            return false;
        }
        if (!_reachedEnd && (_producer as IPendingWhereSource)?.HasPausedFailure == true)
        {
            count = 0;
            openName = "NotModelled.QueryRecordCount.FetchFailure";
            openDetail = "RecordCount before EOF across a WHERE fetch failure is not modelled";
            return false;
        }
        switch (_populationMode)
        {
            case PopulationMode.CompleteAtOpen:
            case PopulationMode.LazyRowByRow:
                count = _store.ObservedCount;
                openName = null;
                openDetail = null;
                return true;
            case PopulationMode.LazyChunk500:
                if (_initialCandidateCount > 0 && !_store.FirstMoveDone && !_store.Complete && _store.ObservedCount > 0)
                {
                    if (_initialCandidateCount > 500)
                    {
                        count = 0;
                        openName = "NotModelled.QueryRecordCount.DynasetResidualLargeOpen";
                        openDetail = "RecordCount before first move on a dynaset with >500 index candidates and a residual WHERE predicate is not recorded (CUR-POP)";
                        return false;
                    }
                    count = _initialCandidateCount;
                }
                else
                {
                    count = _store.ObservedCount;
                }
                openName = null;
                openDetail = null;
                return true;
            case PopulationMode.ForwardOnlyLazy:
                count = (Bof && Eof) ? 0 : Eof ? -1 : _store.ObservedCount;
                openName = null;
                openDetail = null;
                return true;
            case PopulationMode.NoFromScalar:
                count = _store.ObservedCount;
                openName = null;
                openDetail = null;
                return true;
            default:
                count = 0;
                openName = _populationOpenName ?? "NotModelled.QueryRecordCount";
                openDetail = _populationOpenDetail ?? "RecordCount on this SELECT shape is not recorded";
                return false;
        }
    }

    /// <summary>
    /// Whether this SELECT cursor is updatable by query shape and cursor kind (CUR-PROV, SQL-DR-01..05), or null when
    /// undecided (see <see cref="UpdatableOpen"/>). Callers still apply database/open-option read-only flags.
    /// </summary>
    public bool? Updatable { get; }

    /// <summary>Named reason when <see cref="Updatable"/> is null, else null.</summary>
    public string? UpdatableOpen { get; }

    /// <summary>A failure met while the last move produced rows (a WHERE that failed on a streamed row), else null.</summary>
    public SqlFailure? FetchFailure { get; private set; }

    /// <summary>The DAO Field.Type of a column, or null with the reason it is not identified.</summary>
    public int? FieldType(int column, out string? open)
    {
        open = _typeOpen[column];
        return _types[column];
    }

    /// <summary>
    /// Whether <paramref name="column"/> is data-updatable for this cursor's <see cref="Kind"/>, or null with
    /// <paramref name="open"/> naming the unrecorded case.
    /// </summary>
    public bool? FieldDataUpdatable(int column, out string? open) => _plan.TryColumnDataUpdatable(column, Kind, out open);

    /// <summary>Open the plan over the database as <paramref name="kind"/>, with no parameter values.</summary>
    public static SelectCursor? Open(BoundSelect plan, ISqlDatabase database, ResultKind kind, out SqlFailure? failure) =>
        Open(plan, database, kind, null, out failure);

    /// <summary>
    /// Open the plan over the database as <paramref name="kind"/>: work done at open fails the open (EXPR-STAGE,
    /// SQL-DEMAND). <paramref name="parameters"/> holds a value per <see cref="BoundSelect.Parameters"/> entry, adapted by
    /// <see cref="SqlParameters.Adapt"/>, or null where none was assigned; the cursor keeps copies, so a later assignment
    /// does not reach it (qualified.md R-EXPR-1 EXPR-BIND). A parameter without a value fails 3061 (qualified.md R-SQL-1 SQL-B).
    /// </summary>
    public static SelectCursor? Open(BoundSelect plan, ISqlDatabase database, ResultKind kind, IReadOnlyList<NativeVariant?>? parameters, out SqlFailure? failure, bool derived = false, bool allowRecordedDaoBigIntParameters = false) =>
        OpenCore(plan, database, kind, parameters, observableColumns: null, out failure, derived, allowRecordedDaoBigIntParameters: allowRecordedDaoBigIntParameters);

    public static SelectCursor? Open(BoundSelect plan, ISqlDatabase database, ResultKind kind, IReadOnlyList<NativeVariant?>? parameters, CancellationToken cancellationToken, out SqlFailure? failure, bool derived = false) =>
        OpenCore(plan, database, kind, parameters, observableColumns: null, out failure, derived, queryTextRoundTrip: true, cancellationToken: cancellationToken);

    /// <summary>
    /// Open the plan with explicit execution budget and disposable temporary store options (II-11 §§17–21).
    /// When <paramref name="executionOptions"/> is null, runs the default resident execution path.
    /// </summary>
    public static SelectCursor? Open(
        BoundSelect plan,
        ISqlDatabase database,
        ResultKind kind,
        IReadOnlyList<NativeVariant?>? parameters,
        SqlExecutionOptions? executionOptions,
        out SqlFailure? failure,
        bool derived = false,
        CancellationToken cancellationToken = default) =>
        OpenCore(plan, database, kind, parameters, observableColumns: null, out failure, derived, queryTextRoundTrip: true, executionOptions: executionOptions, cancellationToken: cancellationToken);

    /// <summary>
    /// Opens a cursor directly from a cached immutable <see cref="CompiledQueryTemplate"/> (Master Plan §5.3–§5.4,
    /// Perf-7), reusing its compiled <see cref="PhysicalPlan"/> without re-running logical optimization or access-path
    /// selection.
    /// </summary>
    public static SelectCursor? Open(
        CompiledQueryTemplate template,
        ISqlDatabase database,
        IReadOnlyList<NativeVariant?>? parameters,
        out SqlFailure? failure,
        SqlExecutionOptions? executionOptions = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(database);
        BoundSelect? bound = BoundSelect.Prepare(template.SourceSql, database, out failure, ansi92Like: template.Ansi92Like);
        if (bound is null)
        {
            return null;
        }
        SelectCursor? cursor = OpenCore(
            bound,
            database,
            template.CursorKind,
            parameters,
            observableColumns: null,
            out failure,
            derived: false,
            queryTextRoundTrip: true,
            executionOptions: executionOptions,
            cancellationToken: cancellationToken,
            precompiledTemplate: template,
            ownedPlan: bound);
        if (cursor is null)
        {
            bound.Dispose();
        }
        return cursor;
    }

    /// <summary>
    /// Opens a cursor from a cached <see cref="CompiledQueryTemplate"/> paired with an already-prepared
    /// <see cref="BoundSelect"/> (zero re-parsing, zero re-planning).
    /// </summary>
    public static SelectCursor? Open(
        CompiledQueryTemplate template,
        BoundSelect plan,
        ISqlDatabase database,
        IReadOnlyList<NativeVariant?>? parameters,
        out SqlFailure? failure,
        SqlExecutionOptions? executionOptions = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(database);
        return OpenCore(
            plan,
            database,
            template.CursorKind,
            parameters,
            observableColumns: null,
            out failure,
            derived: false,
            queryTextRoundTrip: true,
            executionOptions: executionOptions,
            cancellationToken: cancellationToken,
            precompiledTemplate: template);
    }

    internal static SelectCursor? OpenCore(
        BoundSelect plan,
        ISqlDatabase database,
        ResultKind kind,
        IReadOnlyList<NativeVariant?>? parameters,
        bool[]? observableColumns,
        out SqlFailure? failure,
        bool derived = false,
        bool queryTextRoundTrip = true,
        SqlExecutionOptions? executionOptions = null,
        bool elideOrderBy = false,
        bool isDerivedTable = false,
        bool allowRecordedDaoBigIntParameters = false,
        int? derivedRowLimit = null,
        bool forInsertSelect = false,
        bool skipDeletedRows = false,
        bool trackUnordered = false,
        CompiledQueryTemplate? precompiledTemplate = null,
        BoundSelect? ownedPlan = null,
        bool isUnionArm = false,
        CancellationToken cancellationToken = default)
    {
        if (!SelectOpenValidator.CheckOwnerAccessAndParametersFailure(plan, out failure))
        {
            return null;
        }
        if (SelectOpenValidator.TryClassifyUnsupportedLang9999OrderBy(plan, out bool allAscBareLang9999))
        {
            // evidence/r-q109-ready-gate/sort-memo-indexing-and-collation-corners-accdb-mdb (88d96758fb.a1 call 14):
            // Plain single-table Snapshot SELECT ... ORDER BY S (ascending bare Text column, no WHERE/GROUP/DISTINCT/TOP/JOIN/UNION)
            // under LANGID=0x9999 fails ACE 3228 at OpenRecordset even when empty. Other cursor kinds or query shapes stay refused.
            if (allAscBareLang9999
                && !derived
                && !isDerivedTable
                && kind == ResultKind.Snapshot
                && !plan.IsUnion
                && !plan.IsCrosstab
                && !plan.Grouped
                && plan.Predicate == SelectPredicate.All
                && plan.Top is null
                && plan.Where is null
                && plan.Tree is null
                && plan.Sources.Count == 1
                && plan.Sources[0].Subquery is null)
            {
                failure = SqlFailure.Ace(SqlPhase.Open, 3228, "Selected collating sequence not supported by the operating system.");
                return null;
            }
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.SortOrder", $"SELECT {kind} ORDER BY under LANGID=0x9999 outside plain single-table Snapshot ascending bare-column ORDER BY is not recorded");
            return null;
        }
        if (!derived && database is ISqlActionDatabase actionDb && actionDb.Workspace.Depth > TransactionCoordinator.MaxWriteDepth)
        {
            // evidence/r-txn-1/nest-exhaustion (e3caea9337.a1 call 30 vs 38) & r-fix-cat-txn/nest-depth-recordset-writes-fresh-witness:
            if (kind == ResultKind.Snapshot && (plan.Order.Count > 0 || plan.Aggregates.Count > 0))
            {
                failure = SqlFailure.Ace(SqlPhase.Open, MutationError.TooManyTransactions, new MutationError(MutationError.TooManyTransactions, MutationErrorSource.Database).Describe());
                return null;
            }
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.NestedTransactionSelect", $"SELECT {kind} open at transaction depth {actionDb.Workspace.Depth} (> {TransactionCoordinator.MaxWriteDepth}) is not recorded");
            return null;
        }
        // evidence/r-q129-expr-funcs/param-markers-contexts-{accdb,mdb} (qd_sel_at..qd_in_q):
        // supplying parameter values to foreign (@/:) and non-WHERE positional (?) markers opens and projects normally.
        int missing = 0;
        for (int i = 0; i < plan.Parameters.Count; i++)
        {
            // evidence/r-q49-dt2-draftprops/dt2-params-dao-querydef-accdb, r-wire/param-select-binary, r-def-expr-sql/str-parameter-compare-and-length:
            bool absent = parameters is null || i >= parameters.Count || parameters[i] is null
                || (plan.Parameters[i].DaoType == 20 && parameters[i]!.Value.Vt == (ushort)VarType.Decimal)
                || (plan.Parameters[i].DaoType == 11 && parameters[i]!.Value.Vt == (ushort)(VarType.Array | VarType.UI1) && parameters[i]!.Value.Pointer == 0)
                || (plan.Parameters[i].DaoType == 12
                    && parameters[i]!.Value.Vt != (ushort)VarType.Null
                    && plan.Where is not null
                    && plan.Where.UsesSlotInRange(BoundSelect.ParameterSlot0 + i, BoundSelect.ParameterSlot0 + i + 1));
            missing += absent ? 1 : 0;
        }
        if (missing > 0)
        {
            failure = SqlFailure.Ace(SqlPhase.Open, 3061, SqlMessages.TooFewParameters(plan.Parameters.Count));
            return null;
        }
        if (plan.HasImplicitAggregateParameter)
        {
            failure = SqlFailure.Open(SqlPhase.Bind, "NotModelled.AggregateArgumentType", $"aggregate over implicit parameter with {plan.Parameters.Count} parameter(s) bound");
            return null;
        }
        if (plan.UnionTypeFailure is { } unionFail)
        {
            failure = unionFail;
            return null;
        }
        if (!SelectOpenValidator.TryBindRecordedBigIntParameters(plan, kind, derived, isDerivedTable, allowRecordedDaoBigIntParameters, parameters, out NativeVariant[]? bigIntValues, out bool forceEmptyRows, out failure))
        {
            return null;
        }
        NativeVariant[] values;
        if (bigIntValues is not null)
        {
            values = bigIntValues;
        }
        else
        {
            values = new NativeVariant[plan.Parameters.Count];
            for (int i = 0; i < values.Length; i++)
            {
                values[i] = SelectValues.Copy(parameters![i]!.Value);
            }
        }
        SqlExecutionOptions? effectiveOptions = executionOptions is { Budget: null } && executionOptions.TempStore is not null
            ? new SqlExecutionOptions
            {
                Budget = new SqlExecutionBudget(long.MaxValue / 4),
                TempStore = executionOptions.TempStore,
                OnDemandSpillOnly = executionOptions.OnDemandSpillOnly,
                HashSeed = executionOptions.HashSeed,
                ChunkThresholdBytes = executionOptions.ChunkThresholdBytes,
                MaxRecordFrameBytes = executionOptions.MaxRecordFrameBytes,
                MaxDirectoryEntries = executionOptions.MaxDirectoryEntries,
                MaxRunBufferBytes = executionOptions.MaxRunBufferBytes,
                MaxMergeFanIn = executionOptions.MaxMergeFanIn,
                MaxHashRepartitionDepth = executionOptions.MaxHashRepartitionDepth,
                PlanTracker = executionOptions.PlanTracker,
                SortOperatorId = executionOptions.SortOperatorId,
                HashOperatorId = executionOptions.HashOperatorId,
                PlanCache = executionOptions.PlanCache,
                WorkloadFamily = executionOptions.WorkloadFamily,
            }
            : executionOptions;

        // Wave R8 Live K-PLAN: compile or retrieve the single authoritative PhysicalPlan & live PlanExecutionTracker
        // ONCE at Open for every top-level cursor (ZERO retroactive shadow re-compilation in CaptureInstalledPlanDiagnostic!).
        PreparedPlanCache? activeCache = effectiveOptions?.PlanCache ?? database.PlanCache;
        long effectiveGen = plan.BoundSchemaGeneration > 0 ? plan.BoundSchemaGeneration : database.SchemaGeneration;
        WorkloadFamily workloadFamily = effectiveOptions?.WorkloadFamily ?? WorkloadFamily.BulkSqlResidentOrSpilled;
        PhysicalPlan? livePhysicalPlan = null;
        PlanExecutionTracker? livePlanTracker = effectiveOptions?.PlanTracker;
        bool resolveTopLevelPlan = !isDerivedTable && !isUnionArm;
        if (resolveTopLevelPlan)
        {
            if (precompiledTemplate is not null
                && precompiledTemplate.SchemaGeneration == effectiveGen
                && precompiledTemplate.CursorKind == kind
                && !precompiledTemplate.Key.HasHostContext
                && !precompiledTemplate.PhysicalPlan.HasHostBoundPrograms())
            {
                livePhysicalPlan = precompiledTemplate.PhysicalPlan;
            }
            if (livePhysicalPlan is null
                && activeCache is not null
                && plan.HostContext is null
                && !derived
                && !forInsertSelect)
            {
                CompiledQueryTemplate compiledTemplate = activeCache.GetOrCompileTemplate(
                    plan,
                    database,
                    kind,
                    workloadFamily,
                    schemaGenerationOverride: effectiveGen > 0 ? effectiveGen : null);
                if (!compiledTemplate.Key.HasHostContext && !compiledTemplate.PhysicalPlan.HasHostBoundPrograms())
                {
                    livePhysicalPlan = compiledTemplate.PhysicalPlan;
                }
            }
            if (livePhysicalPlan is null)
            {
                int cardBucket = ComputeCardinalityBucket(plan);
                bool canCacheOnBound = plan.HostContext is null && !derived && !forInsertSelect && !elideOrderBy;
                if (canCacheOnBound)
                {
                    livePhysicalPlan = plan.TryGetCachedPhysicalPlan(kind, workloadFamily, effectiveGen, cardBucket);
                }
                if (livePhysicalPlan is null)
                {
                    LogicalPlan logical = LogicalPlanBuilder.Build(plan, database, kind);
                    OptimizedLogicalPlan optimized = LogicalOptimizer.Optimize(logical);
                    var selector = new AccessPathSelector();
                    PhysicalPlan rawPlan = selector.Plan(optimized, workloadFamily, planGeneration: Math.Max(1L, effectiveGen));
                    bool isHostBound = plan.HostContext is not null || rawPlan.HasHostBoundPrograms();
                    livePhysicalPlan = isHostBound ? rawPlan : rawPlan.DetachForCache();
                    if (canCacheOnBound && !isHostBound)
                    {
                        plan.SetCachedPhysicalPlan(kind, workloadFamily, effectiveGen, cardBucket, livePhysicalPlan);
                    }
                }
            }
            livePlanTracker ??= livePhysicalPlan.Template.BeginExecution();
            livePlanTracker.MarkExecutionStarted(livePhysicalPlan.Root.OperatorId);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            Close([], values, []);
            failure = SqlFailure.Canceled(SqlPhase.Open);
            livePlanTracker?.MarkCompletedIfActive("Cancelled");
            return null;
        }

        // For eligible single-table Family 1 index-only routes (CoveringIndexScan / IndexOnlyExtrema), skip opening
        // base-table RowReaders up front so zero base data pages are ever touched (Master Plan §5.3).
        bool isFamily1Candidate = !derived
            && !isDerivedTable
            && !forInsertSelect
            && !forceEmptyRows
            && !plan.IsUnion
            && !plan.IsCrosstab
            && plan.Tree is null
            && plan.Top is null
            && plan.Subqueries.Count == 0
            && plan.Sources.Count == 1
            && plan.Sources[0].Subquery is null
            && plan.Sources[0].Table is not null;

        bool deferBaseReaderForExtrema = isFamily1Candidate
            && plan.Grouped
            && plan.Keys.Count == 0
            && plan.Having is null
            && plan.HavingPreFilter is null
            && plan.ComplexExpansionList.Count == 0
            && plan.Aggregates.Count == 1
            && plan.Parameters.Count == 0
            && livePhysicalPlan is not null
            && SelectOpenValidator.FindLeafNode(livePhysicalPlan.Root)?.Kind == PhysicalOperatorKind.IndexOnlyExtrema;

        bool useLiveCoveringScan = isFamily1Candidate
            && !skipDeletedRows
            && !elideOrderBy
            && kind is ResultKind.Snapshot or ResultKind.ForwardOnly
            && !plan.Grouped
            && plan.Predicate == SelectPredicate.All
            && plan.ComplexExpansionList.Count == 0
            && livePhysicalPlan is not null
            && SelectOpenValidator.CanExecuteLiveCoveringScan(plan, livePhysicalPlan.Root, database);

        var readers = new RowReader?[plan.Sources.Count];
        if (!deferBaseReaderForExtrema && !useLiveCoveringScan)
        {
            for (int s = 0; s < readers.Length; s++)
            {
                if (plan.Sources[s].Subquery is not null)
                {
                    continue;
                }
                RowReader? reader = database.OpenRows(plan.Sources[s].Table, out string? storage);
                if (reader is null)
                {
                    Close(readers, values, []);
                    failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", storage ?? "the table cannot be read");
                    livePlanTracker?.MarkCompletedIfActive("Failed");
                    return null;
                }
                reader.QueryTextRoundTrip = queryTextRoundTrip;
                readers[s] = reader;
            }
        }
        var preparing = new SelectCursorPreparer(
            plan,
            readers,
            kind,
            values,
            database,
            observableColumns,
            outerValues: [],
            isSubquery: false,
            derived,
            effectiveOptions,
            elideOrderBy,
            isDerivedTable,
            forceEmptyRows,
            derivedRowLimit,
            forInsertSelect,
            skipDeletedRows,
            trackUnordered,
            installedPhysicalPlan: livePhysicalPlan,
            livePlanTracker: livePlanTracker,
            useLiveCoveringScan: useLiveCoveringScan,
            queryTextRoundTrip: queryTextRoundTrip,
            cancellationToken: cancellationToken);
        Prepared? prepared = preparing.Run(out failure);
        if (prepared is null)
        {
            livePlanTracker?.MarkCompletedIfActive(failure?.Kind == SqlFailureKind.Canceled ? "Cancelled" : "Failed");
            preparing.Release();
            Close(readers, values, []);
            return null;
        }
        var cursor = new SelectCursor(plan, readers, prepared, kind, skipDeletedRows, ownedPlan);
        failure = cursor.FetchFailure;
        if (failure is not null)
        {
            livePlanTracker?.MarkCompletedIfActive(failure.Kind == SqlFailureKind.Canceled ? "Cancelled" : "Failed");
            cursor.Dispose();
            return null;
        }
        return cursor;
    }

    private static int ComputeCardinalityBucket(BoundSelect plan)
    {
        if (plan.Sources.Count == 0)
        {
            return 0;
        }
        int hash = 17;
        for (int i = 0; i < plan.Sources.Count; i++)
        {
            long rows = plan.Sources[i].Table is { } t ? t.RowCount : 0;
            int bucket = BitOperations.Log2((ulong)Math.Max(0L, rows) + 1UL) >> 1;
            hash = unchecked((hash * 31) + bucket);
        }
        return hash;
    }

    internal static SelectCursor? OpenSubquery(
        BoundSelect plan,
        ISqlDatabase database,
        NativeVariant[] parameters,
        NativeVariant[]? outerValues,
        out SqlFailure? failure,
        bool queryTextRoundTrip = true,
        SqlExecutionOptions? executionOptions = null,
        CancellationToken cancellationToken = default)
    {
        if (!SelectOpenValidator.CheckOwnerAccessAndParametersFailure(plan, out failure))
        {
            return null;
        }
        if (plan.HasImplicitAggregateParameter)
        {
            failure = SqlFailure.Open(SqlPhase.Bind, "NotModelled.AggregateArgumentType", $"aggregate over implicit parameter in subquery with {plan.Parameters.Count} parameter(s) bound");
            return null;
        }
        if (plan.UnionTypeFailure is { } unionFail)
        {
            failure = unionFail;
            return null;
        }
        // evidence/r-q129-expr-funcs/param-markers-contexts-{accdb,mdb} (qd_sub_at, qd_sub_q):
        // supplying parameter values to foreign (@/:) and positional (?) markers inside subqueries opens normally.
        if (!SelectOpenValidator.CheckBigIntParameters(plan, out failure))
        {
            return null;
        }
        var values = new NativeVariant[plan.Parameters.Count];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = SelectValues.Copy(parameters[i]);
        }
        NativeVariant[] outerCopy = outerValues is null || outerValues.Length == 0
            ? []
            : new NativeVariant[outerValues.Length];
        for (int i = 0; i < outerCopy.Length; i++)
        {
            outerCopy[i] = SelectValues.Copy(outerValues![i]);
        }
        var readers = new RowReader?[plan.Sources.Count];
        for (int s = 0; s < readers.Length; s++)
        {
            if (plan.Sources[s].Subquery is not null)
            {
                continue;
            }
            RowReader? reader = database.OpenRows(plan.Sources[s].Table, out string? storage);
            if (reader is null)
            {
                Close(readers, values, outerCopy);
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", storage ?? "the table cannot be read");
                return null;
            }
            reader.QueryTextRoundTrip = queryTextRoundTrip;
            readers[s] = reader;
        }
        var preparing = new SelectCursorPreparer(
            plan,
            readers,
            ResultKind.Snapshot,
            values,
            database,
            observableColumns: null,
            outerCopy,
            isSubquery: true,
            derived: false,
            executionOptions: executionOptions,
            cancellationToken: cancellationToken);
        Prepared? prepared = preparing.Run(out failure);
        if (prepared is null)
        {
            preparing.Release();
            Close(readers, values, outerCopy);
            return null;
        }
        var cursor = new SelectCursor(plan, readers, prepared, ResultKind.Snapshot);
        failure = cursor.FetchFailure;
        if (failure is not null)
        {
            cursor.Dispose();
            return null;
        }
        return cursor;
    }

    private static void Close(RowReader?[] readers, NativeVariant[] parameters, NativeVariant[] outerValues)
    {
        foreach (RowReader? r in readers)
        {
            r?.Dispose();
        }
        for (int i = 0; i < parameters.Length; i++)
        {
            SelectValues.Clear(ref parameters[i]);
        }
        for (int i = 0; i < outerValues.Length; i++)
        {
            SelectValues.Clear(ref outerValues[i]);
        }
    }

    internal void RecordFetchFailure(SqlFailure failure)
    {
        FetchFailure = failure;
        _stickyFetchFailure ??= failure;
    }

    public MoveOutcome MoveFirst()
    {
        if (_stickyFetchFailure is { } sticky)
        {
            FetchFailure = sticky;
            return MoveOutcome.NotSupported;
        }
        FetchFailure = null;
        _unionObservedPrefixCount = null;
        PositionTag savedTag = _position.Tag;
        int? savedCurrent = _position.Current;
        MoveOutcome outcome = _position.MoveFirst();
        return FinishMove(outcome, savedTag, savedCurrent, checkAnyFailure: false, trackEnd: false);
    }

    public MoveOutcome MoveLast()
    {
        if (_stickyFetchFailure is { } sticky)
        {
            FetchFailure = sticky;
            return MoveOutcome.NotSupported;
        }
        if (_unionRowMoveFailures is { Count: > 0 })
        {
            if (_position.ForwardOnly)
            {
                FetchFailure = null;
                return MoveOutcome.NotSupported;
            }
            // evidence/r-q126-order-agg-union/union-all-row-failures-{accdb,mdb} (f28..f30):
            // MoveLast scans forward toward the end; on hitting a failing UNION ALL row it stops on that row,
            // raises ACE 3071 (DAO.Recordset), leaves EOF = False / BOF = False, RecordCount = good prefix count, and reads Null.
            FetchFailure = null;
            _unionObservedPrefixCount = null;
            _store.ProduceAll();
            int total = _store.ObservedCount;
            int start = _position.Current is int cur ? cur + 1 : 0;
            for (int i = start; i < total; i++)
            {
                if (_unionRowMoveFailures.TryGetValue(i, out SqlFailure? rowFail))
                {
                    int goodPrefix = 0;
                    for (int g = 0; g < i; g++)
                    {
                        if (!_unionRowMoveFailures.ContainsKey(g))
                        {
                            goodPrefix++;
                        }
                    }
                    _position.JumpTo(i);
                    _unionObservedPrefixCount = goodPrefix;
                    FetchFailure = rowFail;
                    return MoveOutcome.Moved;
                }
            }
            for (int i = total - 1; i >= 0; i--)
            {
                if (!_unionRowMoveFailures.ContainsKey(i))
                {
                    _position.JumpTo(i);
                    return MoveOutcome.Moved;
                }
            }
            return MoveOutcome.NoCurrentRecord;
        }
        FetchFailure = null;
        _unionObservedPrefixCount = null;
        PositionTag savedTag = _position.Tag;
        int? savedCurrent = _position.Current;
        MoveOutcome outcome = _position.MoveLast();
        return FinishMove(outcome, savedTag, savedCurrent, checkAnyFailure: true, trackEnd: outcome == MoveOutcome.Moved);
    }

    public MoveOutcome MoveNext()
    {
        if (_stickyFetchFailure is { } sticky)
        {
            FetchFailure = sticky;
            return MoveOutcome.NotSupported;
        }
        FetchFailure = null;
        _unionObservedPrefixCount = null;
        PositionTag savedTag = _position.Tag;
        int? savedCurrent = _position.Current;
        MoveOutcome outcome = _position.MoveNext();
        if (_unionRowMoveFailures is not null
            && outcome == MoveOutcome.Moved
            && _position.Current is int cur
            && _unionRowMoveFailures.TryGetValue(cur, out SqlFailure? rowFail))
        {
            // r-sql-1/union-error-order (706a77244a.a1 calls #20[1].3, #30[4].3) & r-q126 (f05..f16, f22, f24..f25):
            // MoveNext into a failing UNION ALL row raises ACE 3071 (DAO.Recordset) while leaving the cursor on
            // that row (EOF = False, Value = Null); the next MoveNext clears FetchFailure and advances cleanly.
            FetchFailure = rowFail;
            return outcome;
        }
        return FinishMove(outcome, savedTag, savedCurrent, checkAnyFailure: false, trackEnd: _position.Eof);
    }

    public MoveOutcome MovePrevious()
    {
        if (_stickyFetchFailure is { } sticky)
        {
            FetchFailure = sticky;
            return MoveOutcome.NotSupported;
        }
        if (_unionRowMoveFailures is { Count: > 0 })
        {
            if (_position.ForwardOnly)
            {
                FetchFailure = null;
                return MoveOutcome.NotSupported;
            }
            // evidence/r-q126-order-agg-union/union-all-row-failures-{accdb,mdb} (f31, f32):
            // failing UNION ALL rows are omitted from the backward buffer; MovePrevious skips over them to the
            // nearest preceding good row (or BOF when none precedes).
            FetchFailure = null;
            _unionObservedPrefixCount = null;
            int target = _position.Current is int cur
                ? cur - 1
                : _position.Eof
                    ? _store.ObservedCount - 1
                    : -1;
            while (target >= 0 && _unionRowMoveFailures.ContainsKey(target))
            {
                target--;
            }
            if (target < 0)
            {
                _position.JumpTo(0);
                return _position.MovePrevious();
            }
            _position.JumpTo(target);
            return MoveOutcome.Moved;
        }
        FetchFailure = null;
        _unionObservedPrefixCount = null;
        return _position.MovePrevious();
    }

    public MoveOutcome Move(long rows)
    {
        if (_stickyFetchFailure is { } sticky)
        {
            FetchFailure = sticky;
            return MoveOutcome.NotSupported;
        }
        if (_unionRowMoveFailures is { Count: > 0 })
        {
            if (_position.ForwardOnly && rows < 0)
            {
                FetchFailure = null;
                return MoveOutcome.NotSupported;
            }
            // evidence/r-q126-order-agg-union/union-all-row-failures-{accdb,mdb} (f33, f34):
            // Move(+k) stops at the first failing row encountered with ACE 3071 (EOF = False, Value = Null);
            // Move(-k) steps backward skipping failing rows.
            FetchFailure = null;
            _unionObservedPrefixCount = null;
            if (rows == 0)
            {
                return MoveOutcome.Moved;
            }
            if (rows > 0)
            {
                MoveOutcome lastOutcome = MoveOutcome.Moved;
                for (long step = 0; step < rows; step++)
                {
                    lastOutcome = MoveNext();
                    if (FetchFailure is not null || _position.Eof)
                    {
                        return lastOutcome;
                    }
                }
                return lastOutcome;
            }
            MoveOutcome backOutcome = MoveOutcome.Moved;
            for (long step = 0; step < -rows; step++)
            {
                backOutcome = MovePrevious();
                if (_position.Bof)
                {
                    return backOutcome;
                }
            }
            return backOutcome;
        }
        FetchFailure = null;
        if (_position.Tag == PositionTag.At
            && _position.Current is int cur
            && rows != 0
            && !(_position.ForwardOnly && rows < 0)
            && _store.FirstMoveDone
            && rows >= -(long)cur
            && rows < (long)_store.ObservedCount - cur)
        {
            _position.JumpTo((int)(cur + rows));
            return MoveOutcome.Moved;
        }
        PositionTag savedTag = _position.Tag;
        int? savedCurrent = _position.Current;
        MoveOutcome outcome = _position.Move(rows);
        return FinishMove(outcome, savedTag, savedCurrent, checkAnyFailure: false, trackEnd: _position.Eof);
    }

    private MoveOutcome FinishMove(MoveOutcome outcome, PositionTag savedTag, int? savedCurrent, bool checkAnyFailure, bool trackEnd)
    {
        if (_producer is IPendingWhereSource pending)
        {
            SqlFailure? fail = null;
            bool hit = checkAnyFailure
                ? pending.TryTakeFailureForAny(out fail)
                : (outcome is not (MoveOutcome.Moved or MoveOutcome.ReachedBoundary) || (_position.Eof && outcome != MoveOutcome.Moved))
                  && pending.TryTakeFailureForIndex(_store.ObservedCount, out fail);
            if (hit)
            {
                if (fail!.IsNotModelled)
                {
                    RecordFetchFailure(fail);
                }
                else
                {
                    // evidence/r-q2-expr-sql/demand-ado-events-failing-row #28[1].3-#28[3]:
                    // a failing WHERE row surfaces on MoveNext into that row, holds cursor prior to EOF, and advances past it on the next MoveNext.
                    FetchFailure = fail;
                    _lastPausedWhereFailure ??= fail;
                }
                _position.Return(savedTag, savedCurrent);
                return MoveOutcome.NotSupported;
            }
        }
        if (outcome == MoveOutcome.Moved
            && _populationMode == PopulationMode.LazyChunk500
            && _position.Current is int landed
            && landed > 0
            && !_store.Complete
            && FetchFailure is null)
        {
            // evidence/r-q117-dao-count-and-positions/large-window-accdb, large-window-mdb (1 -> 501 -> 512),
            // evidence/r-q-cursor-dao/pop-frontier-dynaset-big (1 -> 501 -> 2001 -> 2048):
            // chunked 500-row fill advances in repeating 500-row frontiers (1 + k * 500) whenever a move crosses a frontier.
            int chunkTarget = 1 + ((((landed - 1) / 500) + 1) * 500);
            while (!_store.Complete
                && _store.ObservedCount < chunkTarget
                && !((_producer as IPendingWhereSource)?.HasPausedFailure ?? false))
            {
                if (_store.Next(_store.ObservedCount - 1) is null)
                {
                    break;
                }
            }
        }
        if (trackEnd && FetchFailure is null)
        {
            _reachedEnd = true;
        }
        if (_position.Eof && FetchFailure is null)
        {
            _navigatedToEof = true;
        }
        return outcome;
    }

    /// <summary>
    /// Read a column of the current row: the value is borrowed until the next read of that column, a move or Dispose. A
    /// failing projection fails this read only (EXPR-STAGE: "a failing projected scalar on one row fails only the Value
    /// read of that field").
    /// </summary>
    public bool Read(int column, out NativeVariant value, out SqlFailure? failure) => Read(column, out value, out failure, false, out _);

    /// <summary>
    /// Reads all <see cref="Columns"/> of the current positioned row into <paramref name="destination"/>
    /// (<c>destination.Length &gt;= Columns.Count</c>), transferring owned <see cref="NativeVariant"/> copies cleanly.
    /// If any column <c>k</c> fails, all already-written variants in <c>destination[..k]</c> are cleared so zero
    /// native BSTR/SAFEARRAY/COM payloads leak (Wave R8).
    /// </summary>
    public bool TryReadCurrentRow(Span<NativeVariant> destination, out SqlFailure? failure)
    {
        int colCount = _columns.Count;
        if (destination.Length < colCount)
        {
            throw new ArgumentException($"Destination span length ({destination.Length}) must be at least Columns.Count ({colCount}).", nameof(destination));
        }
        if (_position.Current is null)
        {
            failure = SqlFailure.Ace(SqlPhase.Read, 3021, "No current record.");
            return false;
        }

        int written = 0;
        try
        {
            for (int c = 0; c < colCount; c++)
            {
                if (!Read(c, out NativeVariant borrowed, out failure))
                {
                    ClearSpan(destination, written);
                    return false;
                }
                destination[c] = SelectValues.Copy(borrowed);
                written = c + 1;
            }
            failure = null;
            return true;
        }
        catch
        {
            ClearSpan(destination, written);
            throw;
        }
    }

    /// <summary>
    /// Bulk-reads up to <paramref name="maxRows"/> rows starting at the current cursor position into
    /// <paramref name="destination"/> in row-major order (<c>(row * Columns.Count) + col</c>), transferring owned
    /// <see cref="NativeVariant"/> copies and advancing the cursor consistently with <see cref="MoveNext"/> (leaving
    /// the cursor positioned on the next unread row or at <see cref="Eof"/>, matching DAO/ADO <c>GetRows</c> semantics;
    /// Wave R8). Caller-supplied <paramref name="destination"/> slots must be default/empty (<see cref="VarType.Empty"/>)
    /// before calling so no pre-existing owned variants are overwritten without clearing. On a read or fetch failure,
    /// returns <see langword="false"/> with <paramref name="rowsRead"/> equal to the exact count of complete rows
    /// written before the failure and zero leaked variants from any partial row.
    /// </summary>
    public bool ReadBatch(int maxRows, Span<NativeVariant> destination, out int rowsRead, out SqlFailure? failure)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxRows);
        int colCount = _columns.Count;
        long required = (long)maxRows * colCount;
        if (required > int.MaxValue || destination.Length < (int)required)
        {
            throw new ArgumentException($"Destination span length ({destination.Length}) must be at least maxRows * Columns.Count ({required}).", nameof(destination));
        }

        rowsRead = 0;
        failure = null;
        if (_stickyFetchFailure is { } sticky)
        {
            failure = sticky;
            return false;
        }
        if (maxRows == 0 || Eof)
        {
            return true;
        }

        while (rowsRead < maxRows && !Eof)
        {
            Span<NativeVariant> rowSlice = destination.Slice(rowsRead * colCount, colCount);
            if (!TryReadCurrentRow(rowSlice, out failure))
            {
                if (rowsRead > 0 && _unionCellReadFailures is { Count: > 0 })
                {
                    // evidence/r-q126-order-agg-union/union-all-row-failures-{accdb,mdb} (f38, f39):
                    // ForwardOnly GetRows stops before a failing UNION ALL row and returns the good prefix with EOF = False.
                    failure = null;
                    return true;
                }
                return false;
            }
            rowsRead++;
            _ = MoveNext();
            if (FetchFailure is { } fetchFail)
            {
                if (rowsRead > 0 && _unionRowMoveFailures is { Count: > 0 })
                {
                    // evidence/r-q126-order-agg-union/union-all-row-failures-{accdb,mdb} (f35..f37):
                    // Snapshot/Dynaset GetRows stops before a failing UNION ALL row and returns the good prefix with EOF = False.
                    failure = null;
                    return true;
                }
                failure = fetchFail;
                return false;
            }
        }
        return true;
    }

    private static void ClearSpan(Span<NativeVariant> span, int count)
    {
        for (int i = 0; i < count; i++)
        {
            SelectValues.Clear(ref span[i]);
        }
    }

    /// <summary>
    /// A read that, with <paramref name="anyOrder"/>, gives the value even where the row's position in its run is not
    /// identified and says so in <paramref name="unordered"/> (a union arm's rows, whose order a distinct UNION does not keep).
    /// </summary>
    internal bool Read(int column, out NativeVariant value, out SqlFailure? failure, bool anyOrder, out bool unordered)
    {
        value = default;
        failure = null;
        unordered = false;
        LastReadIsGuid = false;
        if (_position.Current is not int ordinal)
        {
            failure = SqlFailure.Ace(SqlPhase.Read, 3021, "No current record.");
            return false;
        }
        if (_unionCellReadFailures is not null && _unionCellReadFailures.TryGetValue((ordinal, column), out SqlFailure? cellFail))
        {
            // evidence/r-q126-order-agg-union/union-all-row-failures-{accdb,mdb} (f04, f08, f12, f17):
            // ForwardOnly UNION ALL surfaces the exact cell error on Field.Value read.
            failure = cellFail;
            return false;
        }
        if (_readFailures[column] is { } fails)
        {
            failure = fails;
            return false;
        }
        if (_constants[column].Vt != (ushort)VarType.Empty)
        {
            value = _constants[column];
            LastReadIsGuid = _constantIsGuid[column];
            RecordDecodedBytes(in value);
            return true;
        }
        ResultRow row = _store[ordinal];
        if (_pivotCells is not null && column >= _rowHeadingCount)
        {
            value = _pivotCells[(row.Index * _pivotWidth) + (column - _rowHeadingCount)];
            RecordDecodedBytes(in value);
            return true;
        }
        if (_materializedRows is not null && row.Index >= 0 && row.Index < _materializedRows.Count)
        {
            (NativeVariant[] vals, ColumnSemanticFlags[]? flags) = _materializedRows[row.Index];
            value = vals[column];
            LastReadIsGuid = (flags is not null && column < flags.Length && (flags[column] & ColumnSemanticFlags.Guid) != 0)
                || _types[column] == 15;
            RecordDecodedBytes(in value);
            return true;
        }
        if (_ambiguity?.Differs(row.Index, column) is not null)
        {
            // Book v1.3 RC-66 (SemanticContract): preserve `unordered = true` signaling for internal derived-table / union-arm callers.
            unordered = true;
        }
        ResultColumn col = _plan.ColumnList[column];
        if (_cachedValid is not null)
        {
            int cellIdx = (row.Index * _plan.ColumnList.Count) + column;
            if (_cachedValid[cellIdx])
            {
                value = _subqueryCells![cellIdx];
                LastReadIsGuid = _types[column] == 15;
                RecordDecodedBytes(in value);
                return true;
            }
        }
        Stand(row);
        if (Kind == ResultKind.Dynaset
            && row.Tuple >= 0
            && _plan.TwoTable is { Form: TwoTableJoinForm.InnerEquality, IsCommaJoin: false } two
            && _plan.Tree is JoinNode { On: { } joinOn })
        {
            RefreshUpdatedTwoTableJoinTuple(row, two, joinOn);
        }
        // Wave W225 fast path: direct bare base-column read bypassing ColumnEvaluatorSet / ExpressionEvaluator
        // (eliminates per-open finalizable ExpressionEvaluator allocations on qdf-param-loop-1000 and bytecode VM
        // dispatch on single-table Snapshot/Dynaset row loops while preserving exact 3167/FieldRead/Text semantics).
        if (col.Origin == ColumnOrigin.BaseColumn
            && col.ConditionalPlan is null
            && col.Program.BareField is { Column: { CalculatedResultType: null } bareCol } bareField
            && TryReadBareBaseColumnFast(column, bareField.Source, bareCol, out NativeVariant fastVal, out bool fastHandled, out SqlFailure? fastFailure))
        {
            if (fastHandled)
            {
                if (fastFailure is not null)
                {
                    failure = fastFailure;
                    return false;
                }
                LastReadIsGuid = _types[column] == 15;
                value = fastVal;
                RecordDecodedBytes(in value);
                return true;
            }
        }
        _columnEvaluators ??= new SelectProjectionCoercer.ColumnEvaluatorSet(_columns);
        if (!_columnEvaluators.TryEvaluate(column, this, _plan.Context, SqlPhase.Read, _plan.Source, out NativeVariant rawValue, out ColumnSemanticFlags rawFlags, out SqlFailure? evalFailure))
        {
            failure = evalFailure;
            return false;
        }
        bool rawIsGuid = (rawFlags & ColumnSemanticFlags.Guid) != 0;
        bool rawIsExtDt = (rawFlags & ColumnSemanticFlags.ExtendedDateTime) != 0;
        if (SelectProjectionCoercer.IsBarePrecision38DecimalRead(col, rawValue))
        {
            failure = SelectProjectionCoercer.CreateBarePrecision38DecimalFailure(col, SqlPhase.Read);
            return false;
        }
        if (col.Origin == ColumnOrigin.Expression && !(_plan.SuppressUnboundExpressionProjection && col.TypeRule != ColumnTypeRule.Bound))
        {
            if (SelectProjectionCoercer.TryProjectValue(rawValue, _types[column], _plan.Context, SqlPhase.Read, out NativeVariant projected, out SqlFailure? projFailure, rawIsExtDt, col.IsExtendedDateTimeIIf, allowDomainExtendedDateTimeText: true, valueIsGuid: rawIsGuid))
            {
                SelectValues.Clear(ref _projected[column]);
                _projected[column] = projected;
                LastReadIsGuid = _types[column] == 15;
                value = _projected[column];
                RecordDecodedBytes(in value);
                return true;
            }
            if (projFailure is not null)
            {
                failure = projFailure;
                return false;
            }
        }
        else if (col.Origin == ColumnOrigin.Parameter && SelectProjectionCoercer.TryProjectParameterValue(rawValue, _types[column], out NativeVariant paramProjected))
        {
            SelectValues.Clear(ref _projected[column]);
            _projected[column] = paramProjected;
            value = _projected[column];
            RecordDecodedBytes(in value);
            return true;
        }
        LastReadIsGuid = rawIsGuid || _types[column] == 15;
        value = rawValue;
        RecordDecodedBytes(in value);
        return true;
    }

    private bool TryReadBareBaseColumnFast(
        int columnIndex,
        int sourceIndex,
        ColumnDescriptor column,
        out NativeVariant value,
        out bool handled,
        out SqlFailure? failure)
    {
        value = default;
        handled = false;
        failure = null;

        byte tc = column.TypeCode;
        if (tc is not (NativeTypes.Boolean or NativeTypes.Byte or NativeTypes.Integer or NativeTypes.Long
            or NativeTypes.BigInt or NativeTypes.Currency or NativeTypes.Single or NativeTypes.Double
            or NativeTypes.DateTime or NativeTypes.Text))
        {
            return false;
        }

        handled = true;
        if (_nullExtended[sourceIndex] || _readers[sourceIndex] is not { } reader)
        {
            value = new NativeVariant { Vt = (ushort)VarType.Null };
            return true;
        }

        FieldResult read;
        if (tc == NativeTypes.Text)
        {
            TextFieldRead text = reader.ReadText(column);
            if (text.HasText)
            {
                int units = text.Shape.Units;
                nint ptr = EnsureTextScratch(columnIndex, units);
                text.DecodeInto(new Span<char>((void*)ptr, units));
                value = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = ptr };
                return true;
            }
            read = text.Result;
        }
        else
        {
            read = reader.Read(column);
        }

        if (!read.Succeeded)
        {
            failure = read.Failure == CursorFailure.DeletedRecord
                ? SqlFailure.Ace(SqlPhase.Read, 3167, "Record is deleted.")
                : SqlFailure.Open(SqlPhase.Read, "NotModelled.FieldRead", $"field {column.Name} cannot be read: {read.Failure} {read.Detail}");
            return true;
        }

        NativeValue nv = read.Value;
        if (nv.Kind == NativeKind.Failed)
        {
            failure = SqlFailure.Open(SqlPhase.Read, "NotModelled.FieldRead", $"field {column.Name} cannot be read: {nv.Failure}");
            return true;
        }
        if (nv.Kind == NativeKind.Null)
        {
            value = new NativeVariant { Vt = (ushort)VarType.Null };
            return true;
        }
        if (nv.Kind == NativeKind.Text)
        {
            string s = nv.Text ?? string.Empty;
            nint ptr = EnsureTextScratch(columnIndex, s.Length);
            s.AsSpan().CopyTo(new Span<char>((void*)ptr, s.Length));
            value = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = ptr };
            return true;
        }
        value = tc switch
        {
            NativeTypes.Boolean => new NativeVariant { Vt = (ushort)VarType.Bool, Int64 = nv.Boolean ? 0xFFFF : 0 },
            NativeTypes.Byte => new NativeVariant { Vt = (ushort)VarType.UI1, Int64 = (byte)nv.Integer },
            NativeTypes.Integer => new NativeVariant { Vt = (ushort)VarType.I2, Int64 = (ushort)(short)nv.Integer },
            NativeTypes.Long => new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)(int)nv.Integer },
            NativeTypes.BigInt => new NativeVariant { Vt = (ushort)VarType.I8, Int64 = nv.Integer },
            NativeTypes.Currency => new NativeVariant { Vt = (ushort)VarType.Currency, Int64 = nv.Integer },
            NativeTypes.Single => new NativeVariant { Vt = (ushort)VarType.R4, Int64 = (uint)nv.Bits },
            NativeTypes.Double => new NativeVariant { Vt = (ushort)VarType.R8, Int64 = (long)nv.Bits },
            NativeTypes.DateTime => new NativeVariant { Vt = (ushort)VarType.Date, Int64 = (long)nv.Bits },
            _ => default,
        };
        return true;
    }

    private nint EnsureTextScratch(int columnIndex, int units)
    {
        _textScratch ??= new nint[_columns.Count];
        _textScratchUnits ??= new int[_columns.Count];
        if (_textScratchUnits[columnIndex] < units || _textScratch[columnIndex] == 0)
        {
            if (_textScratch[columnIndex] != 0)
            {
                NativeMemory.Free((void*)(_textScratch[columnIndex] - 4));
            }
            int capacity = Math.Max(units, 64);
            byte* block = (byte*)NativeMemory.Alloc((nuint)(4 + (2 * capacity) + 2));
            _textScratch[columnIndex] = (nint)(block + 4);
            _textScratchUnits[columnIndex] = capacity;
        }
        byte* b = (byte*)_textScratch[columnIndex];
        *(uint*)(b - 4) = (uint)(2 * units);
        *(char*)(b + (2 * units)) = '\0';
        return _textScratch[columnIndex];
    }

    private void RecordDecodedBytes(in NativeVariant v) => _decodedBytes += EstimateVariantBytes(in v);

    private static long EstimateVariantBytes(in NativeVariant v) => (VarType)v.Vt switch
    {
        VarType.Null or VarType.Empty or VarType.UI1 => 1,
        VarType.I2 or VarType.Bool => 2,
        VarType.I4 or VarType.R4 => 4,
        VarType.I8 or VarType.R8 or VarType.Date or VarType.Currency => 8,
        VarType.Decimal => 16,
        VarType.Bstr => v.Pointer == 0 ? 2 : Math.Max(2, Bstrs.Bytes(v.Pointer).Length),
        _ => 16,
    };

    private void Stand(ResultRow row) => Stand(row, _readers, _tuples, _nullExtended, ref _group, ref _derivedRow, _joinedDerivedRow);

    /// <summary>
    /// 64-bit bit-pack for joined-derived row indices (A-04 §6.5, T-LARGE-05): avoids signed 32-bit sign-bit / -1
    /// wraparound when <c>Page &gt;= 0x0080_0000</c> (32 GiB boundary) or <c>(0x00FF_FFFF, 0xFF)</c>.
    /// </summary>
    internal static long PackJoinedDerivedRow(RowId? id) => id is { } dr ? ((long)dr.Page << 8) | dr.Row : -1L;

    /// <summary>Place the readers on a result row: its group or union row, derived-table row, joined tuple, or one source row.</summary>
    internal static void Stand(ResultRow row, RowReader?[] readers, List<RowId?> tuples, bool[] nullExtended, ref int group, ref int derivedRow, long[]? joinedDerivedRow = null)
    {
        if (row.Group >= 0)
        {
            group = row.Group;
            return;
        }
        if (readers.Length == 0)
        {
            return;
        }
        if (readers.Length == 1 && readers[0] is null)
        {
            derivedRow = row.Tuple;
            return;
        }
        if (row.Tuple < 0)
        {
            readers[0]!.Position(row.Root);
            return;
        }
        if (row.Root != default && readers.Length == 1)
        {
            readers[0]!.Position(row.Root);
            derivedRow = row.Tuple;
            return;
        }
        int width = readers.Length;
        for (int s = 0; s < width; s++)
        {
            RowId? id = tuples[(row.Tuple * width) + s];
            nullExtended[s] = id is null;
            if (readers[s] is { } rdr)
            {
                if (id is { } r)
                {
                    rdr.Position(r);
                }
            }
            else if (joinedDerivedRow is not null)
            {
                joinedDerivedRow[s] = PackJoinedDerivedRow(id);
            }
        }
        derivedRow = row.Tuple;
    }

    IRecordCursor? IExpressionRow.Source(int source) => _nullExtended[source] ? null : _readers[source];

    /// <summary>
    /// On an INNER JOIN dynaset where a child row's foreign-key edit persisted in place, re-resolve the unique parent
    /// side if the current tuple no longer satisfies <paramref name="joinOn"/> (R-CURSOR-1 CUR-PROV;
    /// <c>evidence/r-def-cursor-dao/prov-join-field-change</c> calls 15-17[0..1]).
    /// </summary>
    private void RefreshUpdatedTwoTableJoinTuple(ResultRow row, TwoTableJoin two, ExpressionProgram joinOn)
    {
        if (_readers.Length != 2 || _nullExtended[0] || _nullExtended[1])
        {
            return;
        }
        bool leftUnique = two.LeftIndex is { Flags: byte lf } && (lf & 0x01) != 0;
        bool rightUnique = two.RightIndex is { Flags: byte rf } && (rf & 0x01) != 0;
        int parentSlot = leftUnique && !rightUnique ? 0 : rightUnique && !leftUnique ? 1 : -1;
        if (parentSlot < 0)
        {
            return;
        }
        ExpressionEvaluator joinEval = _joinOnEvaluator ??= joinOn.CreateEvaluator();
        if (joinEval.Test(this) != RowTest.NoMatch)
        {
            return;
        }
        int baseIndex = row.Tuple * _readers.Length;
        RowId? previousParent = _tuples[baseIndex + parentSlot];
        RowReader parentReader = _readers[parentSlot]!;
        for (RowId? candidate = parentReader.Scan.Next(null); candidate is { } rid; candidate = parentReader.Scan.Next(rid))
        {
            parentReader.Position(rid);
            if (joinEval.Test(this) == RowTest.Match)
            {
                _tuples[baseIndex + parentSlot] = rid;
                return;
            }
        }
        parentReader.Position(previousParent);
    }

    NativeVariant IExpressionRow.Slot(int slot)
    {
        if (slot >= BoundSelect.ParameterSlot0)
        {
            return _parameters[slot - BoundSelect.ParameterSlot0];
        }
        if (slot >= BoundSelect.ComplexSlot0)
        {
            return _complexSlots[(_derivedRow * _complexWidth) + (slot - BoundSelect.ComplexSlot0)];
        }
        if (slot >= BoundSelect.DerivedSlot0)
        {
            if (_joinedDerived is not null)
            {
                (int srcIdx, int colIdx) = BoundSelect.DecodeDerivedSlot(slot);
                long rowIdx = _joinedDerivedRow![srcIdx];
                return rowIdx < 0 ? ScalarLiterals.Null : _joinedDerived[srcIdx]![checked((int)rowIdx)][colIdx];
            }
            return _derivedSlots[(_derivedRow * _derivedWidth) + (slot - BoundSelect.DerivedSlot0)];
        }
        return slot >= BoundSelect.OuterSlot0 ? _outerValues[slot - BoundSelect.OuterSlot0] : _slots[(_group * _slotWidth) + slot];
    }

    bool IExpressionRow.EvaluateSubquery(int subqueryId, in NativeVariant leftOperand, out NativeVariant result, out ExpressionFailure? failure) =>
        SubqueryApplyOp.EvaluateSubquery(_plan.Subqueries[subqueryId], this, _parameters, _database, leftOperand, out result, out failure);

    bool IExpressionRow.EvaluateDomain(DomainFunction function, ReadOnlySpan<NativeVariant> args, int site, out NativeVariant result, out ExpressionFailure? failure) =>
        DomainEvaluator.Evaluate(_database, function, args, site, out result, out failure, _plan.HostContext, _plan.Ansi92Like);

    bool IExpressionRow.EvaluateDomain(DomainFunction function, ReadOnlySpan<NativeVariant> args, int site, out NativeVariant result, out bool isExtendedDateTime, out ExpressionFailure? failure) =>
        DomainEvaluator.Evaluate(_database, function, args, site, out result, out isExtendedDateTime, out failure, _plan.HostContext, _plan.Ansi92Like);

    internal static RowTest TestWhereRaw(RowReader reader, ExpressionEvaluator where, SelectCursor owner, out ExpressionFailure? failure)
    {
        reader.QueryTextRoundTrip = false;
        try
        {
            if (owner._plan.IsDomainAggregate)
            {
                if (!where.Evaluate(owner))
                {
                    failure = where.LastFailure;
                    return RowTest.Failed;
                }
                if (!DomainEvaluator.TryIsTruthy(where.Value, owner._plan.Context, site: 0, out bool match, out failure))
                {
                    return RowTest.Failed;
                }
                return match ? RowTest.Match : RowTest.NoMatch;
            }
            RowTest verdict = where.Test(owner);
            failure = verdict == RowTest.Failed ? where.LastFailure : null;
            return verdict;
        }
        finally
        {
            reader.QueryTextRoundTrip = true;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        if (_planTracker is not null)
        {
            SyncLiveTrackerState(_planTracker, _installedPhysicalPlan?.Root.OperatorId);
        }
        for (int i = 0; i < _constants.Length; i++)
        {
            SelectValues.Clear(ref _constants[i]);
        }
        for (int i = 0; i < _projected.Length; i++)
        {
            SelectValues.Clear(ref _projected[i]);
        }
        if (_subqueryCells is not null)
        {
            for (int i = 0; i < _subqueryCells.Length; i++)
            {
                SelectValues.Clear(ref _subqueryCells[i]);
            }
        }
        if (_pivotCells is not null)
        {
            for (int i = 0; i < _pivotCells.Length; i++)
            {
                SelectValues.Clear(ref _pivotCells[i]);
            }
        }
        _columnEvaluators?.Dispose();
        _columnEvaluators = null;
        if (_textScratch is not null)
        {
            for (int i = 0; i < _textScratch.Length; i++)
            {
                if (_textScratch[i] != 0)
                {
                    NativeMemory.Free((void*)(_textScratch[i] - 4));
                    _textScratch[i] = 0;
                }
            }
            _textScratch = null;
            _textScratchUnits = null;
        }
        _whereEvaluator?.Dispose();
        _whereEvaluator = null;
        _joinOnEvaluator?.Dispose();
        _joinOnEvaluator = null;
        (_producer as IDisposable)?.Dispose();
        if (_materializedRows is not null)
        {
            for (int i = 0; i < _materializedRows.Count; i++)
            {
                CoveringIndexKeyDecoder.ClearDecoded(_materializedRows[i].Values);
            }
            _materializedRows.Clear();
        }
        ClearSlots(_slots);
        ClearSlots(_derivedSlots);
        ClearJoinedDerived(_joinedDerived);
        ClearSlots(_complexSlots);
        if (_unionRowFailureDetails is not null)
        {
            foreach (UnionRowFailureDetail detail in _unionRowFailureDetails.Values)
            {
                detail.Dispose();
            }
            _unionRowFailureDetails.Clear();
        }
        Close(_readers, _parameters, _outerValues);
        _ownedPlan?.Dispose();
    }

    internal static void ClearJoinedDerived(List<NativeVariant[]>?[]? joined)
    {
        if (joined is null)
        {
            return;
        }
        for (int s = 0; s < joined.Length; s++)
        {
            if (joined[s] is not { } rows)
            {
                continue;
            }
            foreach (NativeVariant[] row in rows)
            {
                for (int c = 0; c < row.Length; c++)
                {
                    SelectValues.Clear(ref row[c]);
                }
            }
            rows.Clear();
            joined[s] = null;
        }
    }

    internal static void ClearSlots(List<NativeVariant> slots)
    {
        Span<NativeVariant> all = CollectionsMarshal.AsSpan(slots);
        for (int i = 0; i < all.Length; i++)
        {
            SelectValues.Clear(ref all[i]);
        }
        slots.Clear();
    }

    /// <summary>
    /// A Double as Currency: the exact value times 10,000 rounded half to even, false outside the range. Exact, not a
    /// Double multiply: r-par-1/fold-currency-avg-minmax call 25 reads 307445734561825.875 for the Double
    /// 307445734561825.875, where <c>Math.Round(d * 10000)</c> gives 307445734561825.8944.
    /// </summary>
    internal static bool TryCurrencyOf(double value, out long money)
    {
        money = 0;
        if (!double.IsFinite(value))
        {
            return false;
        }
        long bits = BitConverter.DoubleToInt64Bits(value);
        bool negative = bits < 0;
        int exponent = (int)((bits >> 52) & 0x7FF);
        long mantissa = bits & 0xFFFFFFFFFFFFFL;
        if (exponent == 0)
        {
            exponent = 1;
        }
        else
        {
            mantissa |= 1L << 52;
        }
        int shift = exponent - 1075; // value = mantissa * 2^shift
        if (shift >= 0)
        {
            return false;
        }
        Int128 scaled = (Int128)mantissa * 10000;
        if (-shift >= 127)
        {
            scaled = 0;
        }
        else
        {
            Int128 whole = scaled >> -shift;
            Int128 rest = scaled - (whole << -shift);
            Int128 half = (Int128)1 << (-shift - 1);
            if (rest > half || (rest == half && (whole & 1) != 0))
            {
                whole++;
            }
            scaled = whole;
        }
        if (negative)
        {
            scaled = -scaled;
        }
        if (scaled < long.MinValue || scaled > long.MaxValue)
        {
            return false;
        }
        money = (long)scaled;
        return true;
    }

    internal static bool AreVariantsSame(in NativeVariant a, in NativeVariant b) => SelectCursorPreparer.Same(a, b);

    internal static (LogicalIndex Logical, PhysicalIndex Physical) PickBestIndex(
        List<(LogicalIndex Logical, PhysicalIndex Physical)> candidates,
        Func<(LogicalIndex Logical, PhysicalIndex Physical), long> scoreOf,
        TextCollation? databaseOrder,
        out bool collationDisagrees) =>
        SelectCursorPreparer.PickBestIndex(candidates, scoreOf, databaseOrder, out collationDisagrees);
}