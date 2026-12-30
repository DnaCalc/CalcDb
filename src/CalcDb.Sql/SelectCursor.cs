using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;

using CalcDb.Catalog;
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
/// One execution of a bound SELECT (II-11 §1 ExecutionInstance; §4 one operator interface for incremental calls): the
/// simple scan executor of W-06/parser-binder-scan. The plan shown is the plan run (I-11 "the executor starts simple"):
/// <list type="bullet">
/// <item>A SELECT with no grouping, DISTINCT, ORDER BY or TOP streams the table's storage scan through its WHERE, as the
/// rows are reached (R-PAR-1 PAR-ORDER: an unordered scan returns insertion order; R-CURSOR-1 CUR-POP: a snapshot over an
/// unordered SELECT observes 1 at open and 500 more at the first move, through the one occurrence store).</item>
/// <item>Any other SELECT reads all qualifying rows at open: groups ascending by key (PAR-ORDER), DISTINCT rows
/// likewise, ORDER BY by its keys with ties in the order the recordset type gives (qualified.md R-SORT-3 tie order,
/// r-q3-sql/ties-*), TOP keeping the rows tied at the cutoff (SQL-TOP).</item>
/// <item>A join (II-11 §8) reads at open by nested loops over one reader per source occurrence: an ON match is recorded
/// before WHERE tests the pair, and an outer row with no match gets exactly one Null-extended partner. A union (§15) reads
/// its arms in order, converts their values to the output types, and removes duplicates where an operator says UNION.</item>
/// </list>
/// What the records leave open is named instead of answered. Where only the order of some rows is not identified (the
/// row order of a join, qualified.md PAR-ORDER and r-sql-13b/join-cross-forms; the snapshot tie permutation beyond 9
/// rows, ties among groups, DISTINCT rows, joined or union rows, ties inside TOP's kept rows), the rows of each such run
/// read normally in every column on which they agree, and a read of a column on which they differ is the named
/// <c>NotModelled.RowOrder</c>: the position of a row in the run is the unknown. Also named: the row order of an unordered
/// dynaset and the spelling a group of differently spelled equal texts shows (SQL-EQ).
/// A constant column that contains a function call is evaluated once at open, so its failure fails the open; operators
/// over literals alone are evaluated at the read (qualified.md R-EXPR-1 EXPR-STAGE). A projected column is evaluated when
/// it is read, so its failure fails that read only. Movement follows the one position rule set (CUR-POS).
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
    private readonly int _derivedWidth;
    private readonly List<NativeVariant[]>?[]? _joinedDerived;
    private readonly long[]? _joinedDerivedRow;
    private readonly List<NativeVariant> _complexSlots;
    private readonly int _complexWidth;
    private readonly Ambiguity? _ambiguity;
    private readonly PopulationMode _populationMode;
    private readonly int _initialCandidateCount;
    private readonly string? _populationOpenName;
    private readonly string? _populationOpenDetail;
    private readonly Dictionary<int, SqlFailure>? _unionRowMoveFailures;
    private SqlFailure? _stickyFetchFailure;
    private SqlFailure? _lastPausedWhereFailure;
    private bool _reachedEnd;
    private bool _navigatedToEof;
    private bool _disposed;
    private int _group = -1;
    private int _derivedRow = -1;

    // Live K-PLAN diagnostic state (II-11 §32, T-SQL-82, W-14 Phase 4)
    private readonly BoundSelect? _ownedPlan;
    private readonly SqlExecutionOptions? _executionOptions;
    private readonly long _openSchemaGeneration;
    private readonly bool _executedIndexSeek;
    private readonly string? _executedIndexSeekTable;
    private readonly bool _executedCoveringIndexScan;
    private readonly bool _executedIndexOnlyExtrema;
    private readonly bool _executedFamily1Pipeline;
    private readonly bool _executedGraceHashJoin;
    private readonly bool _executedSpill;
    private readonly PlanOperatorKind? _spilledOperatorKind;
    private readonly long _spillTempWriteBytes;
    private readonly long _spillTempReadBytes;
    private readonly long _spillRunPartitionCount;
    private readonly long _spillPeakOwnerBytes;
    private readonly List<(NativeVariant[] Values, ColumnSemanticFlags[]? Flags)>? _materializedRows;
    private PhysicalPlan? _installedPhysicalPlan;
    private PlanExecutionTracker? _lazyPlanTracker;
    private long _reportedOutputRows;

    /// <summary>Whether the open identified the row order of a join (used by joined UPDATE to guard duplicate-target ordering).</summary>
    internal bool JoinOrderIdentified { get; }

    /// <summary>Whether this cursor executed live through a Family 1 <see cref="IPhysicalOperator"/> pipeline (Wave R5).</summary>
    internal bool ExecutedFamily1Pipeline => _executedFamily1Pipeline;

    /// <summary>Whether this cursor executed live through <see cref="CoveringIndexScanOp"/> with zero base data-page reads.</summary>
    internal bool ExecutedCoveringIndexScan => _executedCoveringIndexScan;

    /// <summary>Whether a join executed through <see cref="GraceHashJoinOp"/> during open.</summary>
    internal bool ExecutedGraceHashJoin => _executedGraceHashJoin;

    /// <summary>For a 2-table join executed via <c>ProduceTwoTable</c>, the outer driver slot (0 or 1); otherwise -1.</summary>
    internal int TwoTableOuterSlot { get; }

    /// <summary>Whether <c>TOP n ... ORDER BY</c> expanded ties past the requested cutoff count.</summary>
    internal bool TopExpandedTies { get; }

    /// <summary>
    /// The unified W-14 <see cref="PhysicalPlan"/> attached to this cursor after <see cref="CaptureInstalledPlanDiagnostic"/>
    /// has been called (null until lazily requested to keep hot-loop open overhead at zero).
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
    /// Captures a live <c>K-PLAN</c> <see cref="InstalledPlanDiagnostic"/> (<see cref="InstalledPlanDiagnostic.SchemaVersion"/> == 1)
    /// describing the installed physical operators, logical/physical rewrite decisions, observed output rows, spill bytes/runs,
    /// and honest runtime continuation events for this cursor execution (II-11 §32, T-SQL-82, T-EVID-38, W-14 Phase 4).
    /// Never reports <see cref="InstalledPlanDiagnostic.ExecutedIndexSeek"/> as true when the cursor fell back to a table scan
    /// or full B-tree index scan. On cursors without an external <see cref="SqlExecutionOptions.PlanTracker"/>,
    /// <paramref name="workloadFamily"/> and <paramref name="cache"/> apply when the lazy tracker is first initialized;
    /// subsequent calls on the same cursor return updated snapshots from that tracker.
    /// </summary>
    public InstalledPlanDiagnostic CaptureInstalledPlanDiagnostic(
        WorkloadFamily workloadFamily = WorkloadFamily.BulkSqlResidentOrSpilled,
        PreparedPlanCache? cache = null)
    {
        if (_executionOptions?.PlanTracker is { } externalTracker)
        {
            SyncLiveTrackerState(externalTracker, rootOperatorId: null);
            return externalTracker.CaptureSnapshot();
        }

        if (_lazyPlanTracker is null)
        {
            PreparedPlanCache? activeCache = cache ?? _executionOptions?.PlanCache ?? _database.PlanCache;
            long effectiveGen = _openSchemaGeneration > 0
                ? _openSchemaGeneration
                : (_plan.BoundSchemaGeneration > 0 ? _plan.BoundSchemaGeneration : _database.SchemaGeneration);
            PhysicalPlan physical;
            if (_installedPhysicalPlan is { } preinstalled)
            {
                physical = preinstalled;
            }
            else if (activeCache is not null)
            {
                // Gate 4 B-1: pass open-time SchemaGeneration so a pre-DDL cursor NEVER admits a stale plan under a post-DDL generation.
                physical = activeCache.GetOrPlan(
                    _plan,
                    _database,
                    Kind,
                    workloadFamily,
                    schemaGenerationOverride: effectiveGen > 0 ? effectiveGen : null).PhysicalPlan;
            }
            else
            {
                LogicalPlan logical = LogicalPlanBuilder.Build(_plan, _database, Kind);
                OptimizedLogicalPlan optimized = LogicalOptimizer.Optimize(logical);
                var selector = new AccessPathSelector();
                physical = selector.Plan(optimized, workloadFamily, planGeneration: Math.Max(1L, effectiveGen));
            }
            _installedPhysicalPlan = physical;
            PlanExecutionTracker tracker = physical.Template.BeginExecution();
            tracker.MarkExecutionStarted(physical.Root.OperatorId);

            // Gate 4 B-2: verify each physical operator node individually against what SelectCursor actually executed.
            bool matchedExecutedSeekNode = false;
            int spillOpId = physical.Root.OperatorId;
            bool matchedExactSpillKind = false;
            foreach (PhysicalPlanNode node in physical.EnumerateNodes())
            {
                PlanOperatorKind mappedKind = node.ToInstalledOperatorNode().Kind;
                if (_spilledOperatorKind is { } targetSpillKind && mappedKind == targetSpillKind)
                {
                    spillOpId = node.OperatorId;
                    matchedExactSpillKind = true;
                }
                else if (!matchedExactSpillKind
                    && mappedKind is PlanOperatorKind.Join or PlanOperatorKind.Sort or PlanOperatorKind.HashAggregate or PlanOperatorKind.HashDistinct or PlanOperatorKind.Top)
                {
                    spillOpId = node.OperatorId;
                }

                switch (node.Kind)
                {
                    case PhysicalOperatorKind.IndexSeek:
                    case PhysicalOperatorKind.MultiIndexSeek:
                        if (!matchedExecutedSeekNode
                            && !_isSubquery
                            && _executedIndexSeek
                            && _executedIndexSeekTable is not null
                            && string.Equals(node.SourceName, _executedIndexSeekTable, StringComparison.OrdinalIgnoreCase))
                        {
                            matchedExecutedSeekNode = true;
                            tracker.MarkOperatorExecuted(node.OperatorId);
                        }
                        else
                        {
                            // T-SQL-82 honesty: never claim ExecutedIndexSeek == true when this scan fell back to a table scan or full index scan!
                            tracker.RecordContinuation(
                                PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced,
                                node.OperatorId,
                                oldSegmentId: node.SegmentId,
                                newSegmentId: $"table-scan:{node.SourceName}",
                                cause: "SelectCursor executed table scan or full index scan instead of planned index seek",
                                acceptedSemanticFrontier: 0,
                                retainedInputReceipt: $"kind={Kind},graceHash={_executedGraceHashJoin},spilled={_executedSpill}");
                        }
                        break;

                    case PhysicalOperatorKind.IndexOnlyExtrema:
                        if (_executedIndexOnlyExtrema)
                        {
                            tracker.MarkOperatorExecuted(node.OperatorId);
                        }
                        else
                        {
                            tracker.RecordContinuation(
                                PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced,
                                node.OperatorId,
                                oldSegmentId: node.SegmentId,
                                newSegmentId: $"table-scan-aggregate:{node.SourceName}",
                                cause: "SelectCursor executed table scan aggregation instead of index-only extrema",
                                acceptedSemanticFrontier: 0,
                                retainedInputReceipt: $"kind={Kind}");
                        }
                        break;

                    case PhysicalOperatorKind.CoveringIndexScan:
                        if (_executedCoveringIndexScan)
                        {
                            tracker.MarkOperatorExecuted(node.OperatorId);
                        }
                        else
                        {
                            // Gate 4 B-2: SelectCursor read base rows via RowReader rather than covering-only index decoding.
                            tracker.RecordContinuation(
                                PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced,
                                node.OperatorId,
                                oldSegmentId: node.SegmentId,
                                newSegmentId: $"table-scan:{node.SourceName}",
                                cause: "SelectCursor reads base table rows instead of covering-only index scan",
                                acceptedSemanticFrontier: 0,
                                retainedInputReceipt: $"kind={Kind}");
                        }
                        break;

                    case PhysicalOperatorKind.GraceHashJoin:
                        if (_executedGraceHashJoin)
                        {
                            tracker.MarkOperatorExecuted(node.OperatorId);
                        }
                        else
                        {
                            tracker.RecordContinuation(
                                PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced,
                                node.OperatorId,
                                oldSegmentId: node.SegmentId,
                                newSegmentId: $"join-fallback:{node.SourceName}",
                                cause: "SelectCursor executed nested-loop or specialized in-memory join instead of GraceHashJoinOp",
                                acceptedSemanticFrontier: 0,
                                retainedInputReceipt: $"kind={Kind},graceHash={_executedGraceHashJoin},spilled={_executedSpill}");
                        }
                        break;

                    case PhysicalOperatorKind.IndexedNestedLoopJoin:
                        if (_executedGraceHashJoin)
                        {
                            // T-SQL-82 honesty: C-2 planner selected INLJ on derived/indexed key, while SelectCursor
                            // executed GraceHashJoinOp at runtime — record the exact runtime replacement segment.
                            tracker.RecordContinuation(
                                PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced,
                                node.OperatorId,
                                oldSegmentId: node.SegmentId,
                                newSegmentId: $"grace-hj:{node.OperatorId}",
                                cause: "SelectCursor executed GraceHashJoinOp instead of planned IndexedNestedLoopJoin",
                                acceptedSemanticFrontier: 0,
                                retainedInputReceipt: $"kind={Kind},graceHash={_executedGraceHashJoin},spilled={_executedSpill}");
                        }
                        else
                        {
                            tracker.MarkOperatorExecuted(node.OperatorId);
                        }
                        break;

                    default:
                        tracker.MarkOperatorExecuted(node.OperatorId);
                        break;
                }
            }

            if (_executedSpill)
            {
                // Gate 4 M-4 & m-4: populate measured spill counters on the exact operator that spilled.
                PlanOperatorExecutionCounters spillCounters = tracker.CountersFor(spillOpId);
                if (_spillTempWriteBytes > 0)
                {
                    spillCounters.AddTempWriteBytes(_spillTempWriteBytes);
                }
                if (_spillTempReadBytes > 0)
                {
                    spillCounters.AddTempReadBytes(_spillTempReadBytes);
                }
                if (_spillRunPartitionCount > 0)
                {
                    spillCounters.AddRunPartitionCount(_spillRunPartitionCount);
                }
                if (_spillPeakOwnerBytes > 0)
                {
                    spillCounters.RecordPeakOwnerBytes(_spillPeakOwnerBytes);
                }
                tracker.RecordContinuation(
                    PlanContinuationEventKind.RunSpilled,
                    spillOpId,
                    oldSegmentId: "resident",
                    newSegmentId: "spilled-continuation",
                    cause: "operator exceeded ordinary memory budget and spilled to temporary storage",
                    acceptedSemanticFrontier: _store.ObservedCount,
                    retainedInputReceipt: $"kind={Kind},graceHash={_executedGraceHashJoin},writeBytes={_spillTempWriteBytes},readBytes={_spillTempReadBytes},runs={_spillRunPartitionCount}");
            }
            _lazyPlanTracker = tracker;
        }

        SyncLiveTrackerState(_lazyPlanTracker, _installedPhysicalPlan?.Root.OperatorId);
        return _lazyPlanTracker.CaptureSnapshot();
    }

    private void SyncLiveTrackerState(PlanExecutionTracker tracker, int? rootOperatorId)
    {
        long observed = _store.ObservedCount;
        long delta = observed - _reportedOutputRows;
        if (delta > 0 && rootOperatorId is int rootOpId)
        {
            PlanOperatorExecutionCounters counters = tracker.CountersFor(rootOpId);
            counters.AddInputOccurrences(delta);
            counters.AddOutputOccurrences(delta);
            _reportedOutputRows = observed;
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
        _executionOptions = prepared.ExecutionOptions;
        _openSchemaGeneration = prepared.OpenSchemaGeneration;
        _installedPhysicalPlan = prepared.InstalledPhysicalPlan;
        _executedIndexSeek = prepared.ExecutedIndexSeek;
        _executedIndexSeekTable = prepared.ExecutedIndexSeekTable;
        _executedCoveringIndexScan = prepared.ExecutedCoveringIndexScan;
        _executedIndexOnlyExtrema = prepared.ExecutedIndexOnlyExtrema;
        _executedFamily1Pipeline = prepared.ExecutedFamily1Pipeline;
        _executedGraceHashJoin = prepared.ExecutedGraceHashJoin;
        _executedSpill = prepared.ExecutedSpill;
        _spilledOperatorKind = prepared.SpilledOperatorKind;
        _spillTempWriteBytes = prepared.SpillTempWriteBytes;
        _spillTempReadBytes = prepared.SpillTempReadBytes;
        _spillRunPartitionCount = prepared.SpillRunPartitionCount;
        _spillPeakOwnerBytes = prepared.SpillPeakOwnerBytes;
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

    /// <summary>The occurrences populated so far (CUR-POP).</summary>
    public long RecordCount => _store.ObservedCount;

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
                // evidence/r-q117-dao-count-and-positions/plain-accdb, plain-mdb, summary-accdb, summary-mdb,
                // join-union-pivot-accdb, join-union-pivot-mdb, large-window-accdb, large-window-mdb, empty-table-accdb, empty-table-mdb:
                // Eager full (Mode 1) and row-by-row streaming (Mode 3) report ObservedCount across all positions (0 when empty).
                count = _store.ObservedCount;
                openName = null;
                openDetail = null;
                return true;
            case PopulationMode.LazyChunk500:
                // Mode 2: chunked 500-row fill (1 -> min(N, 501) -> ... -> N; 0 when empty).
                // Dynaset indexed range + unindexed residual WHERE (plain-accdb/plain-mdb residual2, positions-get residual2):
                // before the first forward move, ACE reports the index candidate count (<= 500); on MoveNext/MoveLast the
                // residual filter evicts non-matching candidates and RecordCount drops to ObservedCount.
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
                // Mode 4a (plain-accdb/plain-mdb calls 673..912, large-window-accdb/large-window-mdb call 57):
                // ForwardOnly (8) reports 0 when empty, streams 1..N per forward step, and returns -1 at EOF.
                count = (Bof && Eof) ? 0 : Eof ? -1 : _store.ObservedCount;
                openName = null;
                openDetail = null;
                return true;
            case PopulationMode.NoFromScalar:
                // Mode 4b (evidence/r-q117-dao-count-and-positions/plain-accdb, plain-mdb calls 273 & 607):
                // keep TryRecordCount non-negative (0/1) for shared SQL/ADO callers; DAO SelectRecordsetObject.RecordCount
                // maps BOF/EOF on non-empty FROM-less scalar cursors to -1 via IsNoFromScalar.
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
    /// does not reach it (qualified.md R-EXPR-1 EXPR-BIND: a recordset opened earlier keeps its own values). A parameter
    /// without a value fails 3061 (qualified.md R-SQL-1 SQL-B).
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

    private static bool CheckOwnerAccessAndParametersFailure(BoundSelect plan, out SqlFailure? failure)
    {
        if (plan.WithOwnerAccess && !plan.IsCrosstab)
        {
            // evidence/r-q-expr-sql/act-owneraccess-routes (#13..#63 ACCDB, #153..#203 MDB), r-sql-2-3/act-owneraccess,
            // and evidence/r-q103-ready-gate/sql-syntax-roworder-and-ddl-fieldname-pair-accdb-mdb (d0faa914be.a1 calls 116-117, 122-123):
            // plain single-table (or FROM-less) SELECT ... [ORDER BY ...] WITH OWNERACCESS OPTION is recorded.
            bool plainOwnerAccess = !plan.IsUnion
                && plan.Sources.Count <= 1
                && plan.Sources.All(static s => s.Subquery is null)
                && plan.Predicate == SelectPredicate.All
                && plan.Top is null
                && plan.Parameters.Count == 0
                && plan.Where is null
                && plan.Keys.Count == 0
                && plan.Aggregates.Count == 0
                && plan.Having is null;
            if (!plainOwnerAccess)
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.WithOwnerAccessOption", "WITH OWNERACCESS OPTION on a query with clauses beyond plain single-table SELECT [ORDER BY]");
                return false;
            }
        }
        if (plan.ParametersFailure is not null)
        {
            if (plan.ParametersFailure.Number == 3060)
            {
                // r-sql-1/b-parameters call 51: opening a query that declares one parameter with two types fails 3060.
                failure = plan.ParametersFailure with { Phase = SqlPhase.Open };
                return false;
            }
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.ParameterDeclarations", $"an open of a statement with deferred parameter failure {plan.ParametersFailure.Number}");
            return false;
        }
        failure = null;
        return true;
    }

    private static bool CheckBigIntParameters(BoundSelect plan, out SqlFailure? failure)
    {
        for (int i = 0; i < plan.Parameters.Count; i++)
        {
            if (plan.Parameters[i].DaoType == 19)
            {
                // evidence/r-q47-bigint-expr-edges/bi-params-dao-querydef-accdb, bi-params-ado-cmd-accdb:
                // ACE 16.0.20625.20044 evaluates non-Null BigInt parameters as 0 during query execution; refuse unrecorded shapes explicitly.
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.BigIntParameterExecution", $"executing a SELECT with bound BigInt parameter '{plan.Parameters[i].Name}' (ACE 16.0.20625.20044 evaluates non-Null BigInt parameters as 0)");
                return false;
            }
        }
        failure = null;
        return true;
    }

    /// <summary>
    /// Admits the three sealed ACE 16 saved-DAO snapshot SELECT shapes with declared <c>BigInt</c> (<c>DaoType == 19</c>)
    /// parameters and refuses every unrecorded neighbouring route, cursor type, predicate, projection, or parameter value
    /// by name (<c>NotModelled.BigIntParameterExecution</c>):
    /// <list type="bullet">
    ///   <item>Projection-only single BigInt param (<c>QBiProj</c>, <c>evidence/r-q79-ready-gate/querydef-bigint-dt2-sql-readback</c> <c>121853796c.a1</c> #62): non-Null <c>VT_I8</c> evaluates as <c>VT_I8 0</c>.</item>
    ///   <item>Single-table <c>WHERE &lt;BigIntCol&gt; = p</c> (<c>QBi</c> <c>121853796c.a1</c> #45/#51, <c>QBiSel</c> <c>evidence/r-q47-bigint-expr-edges/bi-params-dao-querydef-accdb</c> <c>20a9cbf2ff.a2</c> #49..#137): non-Null <c>VT_I8</c> evaluates as <c>VT_I8 0</c> (preserving <c>VarType(p) = 20</c>, <c>TypeName(p) = "LongLong"</c>), <c>VT_NULL</c> stays <c>VT_NULL</c> (0 rows).</item>
    ///   <item>Single-table <c>WHERE &lt;BigIntCol&gt; BETWEEN pLo AND pHi</c> (<c>QBiRange</c> <c>20a9cbf2ff.a2</c> #169): recorded bounds <c>(2147483647, 9223372036854775807)</c> open empty (<c>EOF = -1</c>) with bound column metadata.</item>
    /// </list>
    /// </summary>
    private static bool TryBindRecordedBigIntParameters(
        BoundSelect plan,
        ResultKind kind,
        bool derived,
        bool isDerivedTable,
        bool allowRecordedDaoBigIntParameters,
        IReadOnlyList<NativeVariant?>? parameters,
        out NativeVariant[]? overriddenValues,
        out bool forceEmptyRows,
        out SqlFailure? failure)
    {
        overriddenValues = null;
        forceEmptyRows = false;
        failure = null;
        int firstBigInt = -1;
        for (int i = 0; i < plan.Parameters.Count; i++)
        {
            if (plan.Parameters[i].DaoType == 19)
            {
                firstBigInt = i;
                break;
            }
        }
        if (firstBigInt < 0)
        {
            return true;
        }
        SqlFailure Refuse(string detail) =>
            SqlFailure.Open(SqlPhase.Open, "NotModelled.BigIntParameterExecution", $"executing a SELECT with bound BigInt parameter '{plan.Parameters[firstBigInt].Name}': {detail}");

        if (!allowRecordedDaoBigIntParameters || kind != ResultKind.Snapshot || derived || isDerivedTable)
        {
            failure = Refuse("only saved ACCDB DAO QueryDef.OpenRecordset(dbOpenSnapshot, 0) is recorded (r-q79-ready-gate/querydef-bigint-dt2-sql-readback, r-q47-bigint-expr-edges/bi-params-dao-querydef-accdb)");
            return false;
        }
        if (plan.IsUnion
            || plan.IsCrosstab
            || plan.Sources.Count != 1
            || plan.Sources[0].Subquery is not null
            || plan.Sources[0].Table is null
            || plan.Predicate != SelectPredicate.All
            || plan.Top is not null
            || plan.Grouped
            || plan.Keys.Count > 0
            || plan.Aggregates.Count > 0
            || plan.Having is not null
            || plan.Subqueries.Count > 0
            || plan.ComplexExpansions.Count > 0
            || plan.WithOwnerAccess)
        {
            failure = Refuse("only plain single-table SELECT is recorded");
            return false;
        }
        for (int i = 0; i < plan.Parameters.Count; i++)
        {
            if (!plan.Parameters[i].Declared || plan.Parameters[i].DaoType != 19)
            {
                failure = Refuse("mixed BigInt and non-BigInt or undeclared parameters on SELECT are not recorded");
                return false;
            }
        }
        int paramEnd = BoundSelect.ParameterSlot0 + plan.Parameters.Count;
        for (int i = 0; i < plan.Order.Count; i++)
        {
            if (plan.Order[i].Program.UsesSlotInRange(BoundSelect.ParameterSlot0, paramEnd))
            {
                failure = Refuse("ORDER BY referencing a BigInt parameter is not recorded");
                return false;
            }
        }

        SourceSlot source = plan.Sources[0];
        if (plan.Parameters.Count == 1)
        {
            QueryParameter p0 = plan.Parameters[0];
            NativeVariant raw0 = parameters![0]!.Value;
            if (plan.Where is null)
            {
                // QBiProj (121853796c.a1 #62): non-Null VT_I8, base columns + bare parameter projection.
                if (raw0.Vt != (ushort)VarType.I8)
                {
                    failure = Refuse($"WHERE-less BigInt parameter with variant type {(VarType)raw0.Vt} is not recorded");
                    return false;
                }
                bool projectsParam = false;
                for (int i = 0; i < plan.Columns.Count; i++)
                {
                    ResultColumn col = plan.Columns[i];
                    if (col.Origin == ColumnOrigin.Parameter && col.Program.BareSlot == BoundSelect.ParameterSlot0)
                    {
                        projectsParam = true;
                        continue;
                    }
                    if (col.Origin != ColumnOrigin.BaseColumn)
                    {
                        failure = Refuse($"projection column '{col.Name}' on WHERE-less BigInt SELECT is not recorded");
                        return false;
                    }
                }
                if (!projectsParam)
                {
                    failure = Refuse("WHERE-less BigInt SELECT that does not project the BigInt parameter is not recorded");
                    return false;
                }
                overriddenValues = [new NativeVariant { Vt = (ushort)VarType.I8, Int64 = 0 }];
                return true;
            }

            // QBi (121853796c.a1 #45/#51) & QBiSel (20a9cbf2ff.a2 #49..#137):
            // WHERE <BigIntCol> = p; base columns + bare p + VarType(p) + TypeName(p); VT_I8 -> 0, VT_NULL -> Null.
            if (plan.Syntax.Where?.Syntax.Root is not { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Equal, Left: { } eqLeft, Right: { } eqRight }
                || !IsBigIntSourceColumn(source, eqLeft)
                || !IsParameterName(eqRight, p0))
            {
                failure = Refuse("only simple single-predicate WHERE <BigIntCol> = <param> is recorded for a single BigInt parameter");
                return false;
            }
            for (int i = 0; i < plan.Columns.Count; i++)
            {
                ResultColumn col = plan.Columns[i];
                bool ok = col.Origin == ColumnOrigin.BaseColumn
                    || (col.Origin == ColumnOrigin.Parameter && col.Program.BareSlot == BoundSelect.ParameterSlot0)
                    || (col.Origin == ColumnOrigin.Expression && IsVarTypeOrTypeNameOfParam(col.Root, p0));
                if (!ok)
                {
                    failure = Refuse($"projection column '{col.Name}' on BigInt equality SELECT is not recorded");
                    return false;
                }
            }
            if (raw0.Vt == (ushort)VarType.I8)
            {
                overriddenValues = [new NativeVariant { Vt = (ushort)VarType.I8, Int64 = 0 }];
                return true;
            }
            if (raw0.Vt == (ushort)VarType.Null)
            {
                overriddenValues = [ScalarLiterals.Null];
                return true;
            }
            failure = Refuse($"BigInt parameter with variant type {(VarType)raw0.Vt} is not recorded");
            return false;
        }

        if (plan.Parameters.Count == 2 && plan.Where is not null)
        {
            // QBiRange (20a9cbf2ff.a2 #169): WHERE <BigIntCol> BETWEEN pLo AND pHi with 0 < pLo <= pHi -> empty snapshot.
            QueryParameter pLo = plan.Parameters[0];
            QueryParameter pHi = plan.Parameters[1];
            if (plan.Syntax.Where?.Syntax.Root is not { Kind: SyntaxKind.Between, Negated: false, Left: { } bwLeft, Items.Count: 2 } bw
                || !IsBigIntSourceColumn(source, bwLeft)
                || !IsParameterName(bw.Items[0], pLo)
                || !IsParameterName(bw.Items[1], pHi))
            {
                failure = Refuse("only WHERE <BigIntCol> BETWEEN <pLo> AND <pHi> is recorded for two BigInt parameters");
                return false;
            }
            for (int i = 0; i < plan.Columns.Count; i++)
            {
                if (plan.Columns[i].Origin != ColumnOrigin.BaseColumn)
                {
                    failure = Refuse($"non-base projection column '{plan.Columns[i].Name}' on BigInt BETWEEN SELECT is not recorded");
                    return false;
                }
            }
            NativeVariant rawLo = parameters![0]!.Value;
            NativeVariant rawHi = parameters![1]!.Value;
            if (rawLo.Vt != (ushort)VarType.I8 || rawHi.Vt != (ushort)VarType.I8 || rawLo.Int64 != int.MaxValue || rawHi.Int64 != long.MaxValue)
            {
                failure = Refuse($"BigInt BETWEEN parameter bounds ({(VarType)rawLo.Vt}:{rawLo.Int64}, {(VarType)rawHi.Vt}:{rawHi.Int64}) outside recorded (2147483647, 9223372036854775807) are not recorded");
                return false;
            }
            overriddenValues =
            [
                new NativeVariant { Vt = (ushort)VarType.I8, Int64 = 0 },
                new NativeVariant { Vt = (ushort)VarType.I8, Int64 = 0 },
            ];
            forceEmptyRows = true;
            return true;
        }

        failure = Refuse($"SELECT with {plan.Parameters.Count} BigInt parameters is not recorded");
        return false;
    }

    private static bool IsBigIntSourceColumn(SourceSlot source, SyntaxNode node)
    {
        if (node.Kind != SyntaxKind.Name || node.Text is not { Length: > 0 } text)
        {
            return false;
        }
        string colName = text;
        int dot = text.LastIndexOf('.');
        if (dot >= 0)
        {
            string qualifier = text[..dot];
            if (!string.Equals(qualifier, source.TableName, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(qualifier, source.ScopeName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            colName = text[(dot + 1)..];
        }
        return source.Column(colName) is { TypeCode: NativeTypes.BigInt };
    }

    private static bool IsParameterName(SyntaxNode node, QueryParameter parameter) =>
        node.Kind == SyntaxKind.Name && node.Text is { Length: > 0 } text && parameter.Is(text);

    private static bool IsVarTypeOrTypeNameOfParam(SyntaxNode? root, QueryParameter parameter) =>
        root is { Kind: SyntaxKind.Call, Bracketed: false, RawText: null, Text: { Length: > 0 } fn, Items.Count: 1 }
        && (fn.Equals("VarType", StringComparison.OrdinalIgnoreCase) || fn.Equals("TypeName", StringComparison.OrdinalIgnoreCase))
        && IsParameterName(root.Items[0], parameter);

    private static bool TryClassifyUnsupportedLang9999OrderBy(BoundSelect plan, out bool allAscendingBare)
    {
        bool found = false;
        allAscendingBare = true;
        for (int i = 0; i < plan.Order.Count; i++)
        {
            OrderKey ord = plan.Order[i];
            if (ord.Program.BareField?.Column is { TypeCode: NativeTypes.Text, TextSort: { Identifier: LocaleTextKeys.UnsupportedLang9999Id, Reserved: 0, Version: 0 } })
            {
                found = true;
                if (ord.Descending)
                {
                    allAscendingBare = false;
                }
            }
        }
        return found;
    }

    internal static SelectCursor? OpenCore(BoundSelect plan, ISqlDatabase database, ResultKind kind, IReadOnlyList<NativeVariant?>? parameters, bool[]? observableColumns, out SqlFailure? failure, bool derived = false, bool queryTextRoundTrip = true, SqlExecutionOptions? executionOptions = null, bool elideOrderBy = false, bool isDerivedTable = false, bool allowRecordedDaoBigIntParameters = false, int? derivedRowLimit = null, bool forInsertSelect = false, bool skipDeletedRows = false, bool trackUnordered = false, CompiledQueryTemplate? precompiledTemplate = null, BoundSelect? ownedPlan = null, bool isUnionArm = false, CancellationToken cancellationToken = default)
    {
        if (!CheckOwnerAccessAndParametersFailure(plan, out failure))
        {
            return null;
        }
        if (TryClassifyUnsupportedLang9999OrderBy(plan, out bool allAscBareLang9999))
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
            // evidence/r-txn-1/nest-exhaustion (e3caea9337.a1 call 30 vs 38): db.OpenRecordset(SELECT ... ORDER BY ID, 4)
            // fails 3003 ("Could not start transaction; too many transactions already nested.") above MaxWriteDepth (5)
            // and succeeds once rolled back to depth 5.
            // evidence/r-fix-cat-txn/nest-depth-recordset-writes-fresh-witness (d2af9cf041.a1 calls 128, 148, 168, 176):
            // db.OpenRecordset(SELECT SUM(V)..., 4) also fails 3003 above MaxWriteDepth (5) and succeeds at depth 5.
            if (kind == ResultKind.Snapshot && (plan.Order.Count > 0 || plan.Aggregates.Count > 0))
            {
                failure = SqlFailure.Ace(SqlPhase.Open, MutationError.TooManyTransactions, new MutationError(MutationError.TooManyTransactions, MutationErrorSource.Database).Describe());
                return null;
            }
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.NestedTransactionSelect", $"SELECT {kind} open at transaction depth {actionDb.Workspace.Depth} (> {TransactionCoordinator.MaxWriteDepth}) is not recorded");
            return null;
        }
        if ((plan.HasForeignParameterMarker || plan.HasNonWhereQuestionParameterMarker) && parameters is not null)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.ParameterMarker", "supplying parameter values to a foreign parameter marker (@/:) or non-WHERE positional marker (?) is not recorded (evidence/r-def-expr-sql/sql-foreign-identifier-quoting, evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb)");
            return null;
        }
        int missing = 0;
        for (int i = 0; i < plan.Parameters.Count; i++)
        {
            // evidence/r-q49-dt2-draftprops/dt2-params-dao-querydef-accdb: a DateTime2 parameter (DaoType 20) set via
            // VT_DATE coerces to VT_DECIMAL and still counts as missing (3061) at OpenRecordset.
            // evidence/r-wire/param-select-binary (a1ca51f2e2.a1 #66-#68): a LongBinary parameter (DaoType 11) set via
            // empty VT_ARRAY|VT_UI1 [0+0] stores a null SAFEARRAY and counts as missing (3061) at OpenRecordset.
            // evidence/r-def-expr-sql/str-parameter-compare-and-length (4eef9022d1.a1 #79..#144): a LongText parameter
            // (DaoType 12) referenced in WHERE fails 3061 for every non-Null value (succeeding with 0 rows only on Null).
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
            // r-oledb-odbc/param-order-binding, r-q49-dt2-draftprops/dt2-params-dao-querydef-accdb:
            // ACE reports the total declared/expected parameter count (e.g. 1 of 2 set -> "Expected 2.").
            failure = SqlFailure.Ace(SqlPhase.Open, 3061, SqlMessages.TooFewParameters(plan.Parameters.Count));
            return null;
        }
        if (plan.HasImplicitAggregateParameter)
        {
            // r-cat-1/drop-column #35: Sum(implicit_param) fails 3061 when missing > 0; executing with a supplied
            // parameter value has no deciding record.
            failure = SqlFailure.Open(SqlPhase.Bind, "NotModelled.AggregateArgumentType", $"aggregate over implicit parameter with {plan.Parameters.Count} parameter(s) bound");
            return null;
        }
        if (plan.UnionTypeFailure is { } unionFail)
        {
            failure = unionFail;
            return null;
        }
        if (!TryBindRecordedBigIntParameters(plan, kind, derived, isDerivedTable, allowRecordedDaoBigIntParameters, parameters, out NativeVariant[]? bigIntValues, out bool forceEmptyRows, out failure))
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
            }
            : executionOptions;

        // Wave R5 (Perf-7, H-4, Gate 4 B-2/M-2): consult PreparedPlanCache for immutable CompiledQueryTemplate reuse!
        // Validate supplied precompiledTemplate against effectiveGen, CursorKind, and host-bound safety (M-2).
        // Skip cache lookup for UNION arms, derived tables, subqueries, and host-context plans.
        PreparedPlanCache? activeCache = effectiveOptions?.PlanCache ?? database.PlanCache;
        long effectiveGen = plan.BoundSchemaGeneration > 0 ? plan.BoundSchemaGeneration : database.SchemaGeneration;
        PhysicalPlan? cachedPhysicalPlan = null;
        if (precompiledTemplate is not null
            && precompiledTemplate.SchemaGeneration == effectiveGen
            && precompiledTemplate.CursorKind == kind
            && !precompiledTemplate.Key.HasHostContext
            && !precompiledTemplate.PhysicalPlan.HasHostBoundPrograms())
        {
            cachedPhysicalPlan = precompiledTemplate.PhysicalPlan;
        }
        if (cachedPhysicalPlan is null
            && activeCache is not null
            && plan.HostContext is null
            && !derived
            && !isDerivedTable
            && !forInsertSelect
            && !isUnionArm)
        {
            CompiledQueryTemplate compiledTemplate = activeCache.GetOrCompileTemplate(
                plan,
                database,
                kind,
                WorkloadFamily.BulkSqlResidentOrSpilled,
                schemaGenerationOverride: effectiveGen > 0 ? effectiveGen : null);
            if (!compiledTemplate.Key.HasHostContext && !compiledTemplate.PhysicalPlan.HasHostBoundPrograms())
            {
                cachedPhysicalPlan = compiledTemplate.PhysicalPlan;
            }
        }

        // For eligible single-table Family 1 index-only routes (CoveringIndexScan / IndexOnlyExtrema), skip opening
        // base-table RowReaders up front so zero base data pages are ever touched (Master Plan §5.3).
        PhysicalPlan? liveFamily1Plan = cachedPhysicalPlan;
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
        if (liveFamily1Plan is null && isFamily1Candidate && !elideOrderBy)
        {
            int cardBucket = BitOperations.Log2((ulong)plan.Sources[0].Table.RowCount + 1UL) >> 1;
            liveFamily1Plan = plan.HostContext is null ? plan.TryGetCachedFamily1Plan(kind, effectiveGen, cardBucket) : null;
            if (liveFamily1Plan is null)
            {
                LogicalPlan logical = LogicalPlanBuilder.Build(plan, database, kind);
                OptimizedLogicalPlan optimized = LogicalOptimizer.Optimize(logical);
                var selector = new AccessPathSelector();
                PhysicalPlan rawPlan = selector.Plan(optimized, WorkloadFamily.BulkSqlResidentOrSpilled, planGeneration: Math.Max(1L, effectiveGen));
                bool isHostBound = plan.HostContext is not null || rawPlan.HasHostBoundPrograms();
                liveFamily1Plan = isHostBound ? rawPlan : rawPlan.DetachForCache();
                if (!isHostBound)
                {
                    plan.SetCachedFamily1Plan(kind, effectiveGen, cardBucket, liveFamily1Plan);
                }
            }
        }

        bool deferBaseReaderForExtrema = isFamily1Candidate
            && plan.Grouped
            && plan.Keys.Count == 0
            && plan.Having is null
            && plan.ComplexExpansionList.Count == 0
            && plan.Aggregates.Count == 1
            && plan.Parameters.Count == 0
            && liveFamily1Plan is not null
            && FindLeafNode(liveFamily1Plan.Root)?.Kind == PhysicalOperatorKind.IndexOnlyExtrema;

        bool useLiveCoveringScan = isFamily1Candidate
            && !skipDeletedRows
            && !elideOrderBy
            && kind is ResultKind.Snapshot or ResultKind.ForwardOnly
            && !plan.Grouped
            && plan.Predicate == SelectPredicate.All
            && plan.ComplexExpansionList.Count == 0
            && liveFamily1Plan is not null
            && CanExecuteLiveCoveringScan(plan, liveFamily1Plan.Root, database);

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
                    return null;
                }
                reader.QueryTextRoundTrip = queryTextRoundTrip;
                readers[s] = reader;
            }
        }
        var preparing = new Preparer(plan, readers, kind, values, database, observableColumns, outerValues: [], isSubquery: false, derived, effectiveOptions, elideOrderBy, isDerivedTable, forceEmptyRows, derivedRowLimit, forInsertSelect, skipDeletedRows, trackUnordered, cachedPhysicalPlan: cachedPhysicalPlan, liveFamily1Plan: liveFamily1Plan, useLiveCoveringScan: useLiveCoveringScan, queryTextRoundTrip: queryTextRoundTrip, cancellationToken: cancellationToken);
        Prepared? prepared = preparing.Run(out failure);
        if (prepared is null)
        {
            preparing.Release();
            Close(readers, values, []);
            return null;
        }
        var cursor = new SelectCursor(plan, readers, prepared, kind, skipDeletedRows, ownedPlan);
        failure = cursor.FetchFailure;
        if (failure is not null)
        {
            cursor.Dispose();
            return null;
        }
        return cursor;
    }

    private static PhysicalPlanNode? FindLeafNode(PhysicalPlanNode node)
    {
        PhysicalPlanNode current = node;
        while (!current.Children.IsDefaultOrEmpty)
        {
            if (current.Children.Length != 1)
            {
                return null;
            }
            current = current.Children[0];
        }
        return current;
    }

    private static bool CanExecuteLiveCoveringScan(BoundSelect plan, PhysicalPlanNode root, ISqlDatabase database)
    {
        if (!PhysicalPlanBuilder.IsFamily1PlanTree(root))
        {
            return false;
        }
        PhysicalPlanNode? leaf = FindLeafNode(root);
        if (leaf is not { Kind: PhysicalOperatorKind.CoveringIndexScan, PhysicalIndexNumber: int idxNum }
            || leaf.Contract.Provenance.RequiresBaseRowIds)
        {
            return false;
        }
        TableDefinition table = plan.Sources[0].Table;
        if (idxNum < 0 || idxNum >= table.PhysicalIndexes.Count)
        {
            return false;
        }
        PhysicalIndex pi = table.PhysicalIndexes[idxNum];
        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
        if (pi.IgnoreNulls(idxRules) || !CatalogStatisticsProvider.IsLosslessCoveringIndex(table, pi))
        {
            return false;
        }

        // If ORDER BY is present, require sort elimination AND guarantee zero tie-order ambiguity
        // (either unique index, or every projected column is part of the ORDER BY key prefix).
        if (plan.Order.Count > 0)
        {
            if (!root.SortEliminated && !leaf.SortEliminated)
            {
                return false;
            }
            if (!pi.Unique(idxRules))
            {
                var orderPhys = new HashSet<int>();
                for (int i = 0; i < plan.Order.Count; i++)
                {
                    if (plan.Order[i].Program.BareField is { Source: 0, Column: var oc })
                    {
                        orderPhys.Add(oc.PhysicalNumber);
                    }
                }
                for (int i = 0; i < plan.ColumnList.Count; i++)
                {
                    ResultColumn rc = plan.ColumnList[i];
                    if (rc.Program.IsConstant)
                    {
                        continue;
                    }
                    if (rc.Origin != ColumnOrigin.BaseColumn
                        || rc.SourceColumn is not { Column: var col }
                        || !orderPhys.Contains(col.PhysicalNumber))
                    {
                        return false;
                    }
                }
            }
        }

        // Every projected column must be either a pure constant or a bare lossless column present in `pi`.
        var indexCols = new HashSet<int>(pi.Columns.Count);
        for (int i = 0; i < pi.Columns.Count; i++)
        {
            indexCols.Add(pi.Columns[i].PhysicalNumber);
        }
        for (int i = 0; i < plan.ColumnList.Count; i++)
        {
            ResultColumn rc = plan.ColumnList[i];
            if (rc.ConditionalPlan is not null || rc.Program.UsesSubqueries || rc.Program.UsesDomainFunctions || rc.Program.HasVolatileOrHostCall)
            {
                return false;
            }
            if (rc.Program.IsConstant)
            {
                // Gate 4 M-1: only admit statically PureTotal constants into covering scans so fallible constant
                // expressions (e.g. `SELECT OrderId, 1 / 0 FROM Orders`) preserve ACE EXPR-STAGE read-time errors!
                if (rc.Root is not null
                    && (rc.Root.Kind == SyntaxKind.Literal
                        || SemanticContractClassifier.ClassifySyntax(rc.Root, plan.Sources, parameters: plan.Parameters) == EffectClass.PureTotal))
                {
                    continue;
                }
                return false;
            }
            if (rc.Origin != ColumnOrigin.BaseColumn
                || rc.SourceColumn is not { Column: var col }
                || !indexCols.Contains(col.PhysicalNumber)
                || !CatalogStatisticsProvider.IsLosslessCoveringColumn(col))
            {
                return false;
            }
        }

        // If WHERE is present, every conjunct must be completely satisfied by `leaf.SeekBounds` with no residual!
        if (plan.Where is not null)
        {
            if (leaf.SeekBounds.IsDefaultOrEmpty
                || leaf.Contract.Effect != EffectClass.PureTotal
                || plan.Syntax.Where?.Syntax.Root is not { } whereRoot)
            {
                return false;
            }
            var conjuncts = new List<SyntaxNode>(4);
            LogicalPlanBuilder.FlattenAnd(whereRoot, conjuncts);
            if (conjuncts.Count == 0)
            {
                return false;
            }
            int expectedBounds = 0;
            for (int i = 0; i < conjuncts.Count; i++)
            {
                SyntaxNode c = conjuncts[i];
                if (c.Kind == SyntaxKind.Between && !c.Negated)
                {
                    expectedBounds += 2;
                }
                else if (c.Kind == SyntaxKind.Binary
                    && c.Operation is ScalarOperation.Equal or ScalarOperation.Less or ScalarOperation.LessOrEqual or ScalarOperation.Greater or ScalarOperation.GreaterOrEqual)
                {
                    expectedBounds += 1;
                }
                else
                {
                    return false;
                }
            }
            if (leaf.SeekBounds.Length != expectedBounds)
            {
                return false;
            }
            // Exclude float columns in covering WHERE (float -0.0/+0.0 & NaN require exact residual check).
            for (int i = 0; i < leaf.SeekBounds.Length; i++)
            {
                ColumnDescriptor? bCol = CatalogStatisticsProvider.FindColumnByPhysicalNumber(table, leaf.SeekBounds[i].ColumnPhysicalNumber);
                if (bCol is null || bCol.TypeCode is NativeTypes.Single or NativeTypes.Double or NativeTypes.Text or NativeTypes.Guid)
                {
                    return false;
                }
            }
        }

        _ = database;
        return true;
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
        if (!CheckOwnerAccessAndParametersFailure(plan, out failure))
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
        if (plan.HasForeignParameterMarker && parameters.Length > 0)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.ParameterMarker", "supplying parameter values to a foreign parameter marker (@/:/?) in a subquery is not recorded");
            return null;
        }
        if (!CheckBigIntParameters(plan, out failure))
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
        var preparing = new Preparer(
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

    private void RecordFetchFailure(SqlFailure failure)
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
            FetchFailure = SqlFailure.Open(SqlPhase.Fetch, "NotModelled.UnionAllRowFailure", "MoveLast on a UNION ALL containing a failing row is not recorded (r-sql-1/union-error-order records MoveNext only)");
            return MoveOutcome.NotSupported;
        }
        FetchFailure = null;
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
        PositionTag savedTag = _position.Tag;
        int? savedCurrent = _position.Current;
        MoveOutcome outcome = _position.MoveNext();
        if (_unionRowMoveFailures is not null
            && outcome == MoveOutcome.Moved
            && _position.Current is int cur
            && _unionRowMoveFailures.TryGetValue(cur, out SqlFailure? rowFail))
        {
            // r-sql-1/union-error-order (706a77244a.a1 calls #20[1].3, #30[4].3):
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
            FetchFailure = SqlFailure.Open(SqlPhase.Fetch, "NotModelled.UnionAllRowFailure", "MovePrevious on a UNION ALL containing a failing row is not recorded (r-sql-1/union-error-order records MoveNext only)");
            return MoveOutcome.NotSupported;
        }
        FetchFailure = null;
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
            FetchFailure = SqlFailure.Open(SqlPhase.Fetch, "NotModelled.UnionAllRowFailure", "Move on a UNION ALL containing a failing row is not recorded (r-sql-1/union-error-order records MoveNext only)");
            return MoveOutcome.NotSupported;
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

    private static bool IsBarePrecision38DecimalRead(ResultColumn col, in NativeVariant value) =>
        SelectProjectionCoercer.IsBarePrecision38DecimalRead(col, value);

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
        if (_readFailures[column] is { } fails)
        {
            failure = fails;
            return false;
        }
        if (_constants[column].Vt != (ushort)VarType.Empty)
        {
            value = _constants[column];
            LastReadIsGuid = _constantIsGuid[column];
            return true;
        }
        ResultRow row = _store[ordinal];
        if (_pivotCells is not null && column >= _rowHeadingCount)
        {
            value = _pivotCells[(row.Index * _pivotWidth) + (column - _rowHeadingCount)];
            return true;
        }
        if (_materializedRows is not null && row.Index >= 0 && row.Index < _materializedRows.Count)
        {
            (NativeVariant[] vals, ColumnSemanticFlags[]? flags) = _materializedRows[row.Index];
            value = vals[column];
            LastReadIsGuid = (flags is not null && column < flags.Length && (flags[column] & ColumnSemanticFlags.Guid) != 0)
                || _types[column] == 15;
            return true;
        }
        if (_ambiguity?.Differs(row.Index, column) is not null)
        {
            // Book v1.3 RC-66 (SemanticContract): SQL ORDER BY guarantees exact key ordering and
            // unordered queries guarantee row-multiset completeness, not ACE's unrecorded internal
            // tie-break / join-scan permutation. Preserve `unordered = true` signaling for internal
            // derived-table / union-arm callers without refusing with NotModelled.RowOrder.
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
        if (!TryEvaluateColumn(col, this, _plan.Context, SqlPhase.Read, _plan.Source, out NativeVariant rawValue, out bool rawIsGuid, out bool rawIsExtDt, out SqlFailure? evalFailure))
        {
            failure = evalFailure;
            return false;
        }
        if (IsBarePrecision38DecimalRead(col, rawValue))
        {
            // r-dec-read/accdb-daofield-sql-literal #73/#74/#116 & r-ado-1b/param-decimal-scale #29:
            // Precision-38 Decimal values evaluate in SQL expressions (WHERE N = ?, CStr(N), CDbl(N)) and ADO
            // reads, while non-Null bare DAO Field.Value / Collect reads fail 3000 via SelectRecordset.cs:5699.
            failure = SqlFailure.Open(
                SqlPhase.Read,
                "NotModelled.FieldType",
                $"reading bare Decimal column '{col.SourceColumn!.Column.Name}' of precision {col.SourceColumn.Column.NumericPrecision} > 28");
            return false;
        }
        if (col.Origin == ColumnOrigin.Expression && !(_plan.SuppressUnboundExpressionProjection && col.TypeRule != ColumnTypeRule.Bound))
        {
            if (TryProjectValue(rawValue, _types[column], _plan.Context, SqlPhase.Read, out NativeVariant projected, out SqlFailure? projFailure, rawIsExtDt, col.IsExtendedDateTimeIIf, allowDomainExtendedDateTimeText: col.IsDomainFunctionCall))
            {
                SelectValues.Clear(ref _projected[column]);
                _projected[column] = projected;
                LastReadIsGuid = _types[column] == 15;
                value = _projected[column];
                return true;
            }
            if (projFailure is not null)
            {
                failure = projFailure;
                return false;
            }
        }
        else if (col.Origin == ColumnOrigin.Parameter && TryProjectParameterValue(rawValue, _types[column], out NativeVariant paramProjected))
        {
            SelectValues.Clear(ref _projected[column]);
            _projected[column] = paramProjected;
            value = _projected[column];
            return true;
        }
        LastReadIsGuid = rawIsGuid || _types[column] == 15;
        value = rawValue;
        return true;
    }

    private static bool TryEvaluateColumn(
        ResultColumn col,
        IExpressionRow source,
        ExpressionContext context,
        SqlPhase phase,
        string sqlSource,
        out NativeVariant value,
        out bool valueIsGuid,
        out bool valueIsExtendedDateTime,
        out SqlFailure? failure)
    {
        bool ok = SelectProjectionCoercer.TryEvaluateColumn(col, source, context, phase, sqlSource, out value, out ColumnSemanticFlags flags, out failure);
        valueIsGuid = (flags & ColumnSemanticFlags.Guid) != 0;
        valueIsExtendedDateTime = (flags & ColumnSemanticFlags.ExtendedDateTime) != 0;
        return ok;
    }

    private static bool TryProjectParameterValue(in NativeVariant source, int? fieldType, out NativeVariant converted) =>
        SelectProjectionCoercer.TryProjectParameterValue(source, fieldType, out converted);

    private static bool TryProjectValue(in NativeVariant source, int? fieldType, ExpressionContext context, SqlPhase phase, out NativeVariant converted, out SqlFailure? failure, bool valueIsExtendedDateTime = false, bool isExtendedDateTimeIIf = false, bool allowDomainExtendedDateTimeText = false) =>
        SelectProjectionCoercer.TryProjectValue(source, fieldType, context, phase, out converted, out failure, valueIsExtendedDateTime, isExtendedDateTimeIIf, allowDomainExtendedDateTimeText);

    private void Stand(ResultRow row) => Stand(row, _readers, _tuples, _nullExtended, ref _group, ref _derivedRow, _joinedDerivedRow);

    /// <summary>
    /// 64-bit bit-pack for joined-derived row indices (A-04 §6.5, T-LARGE-05): avoids signed 32-bit sign-bit / -1
    /// wraparound when <c>Page &gt;= 0x0080_0000</c> (32 GiB boundary) or <c>(0x00FF_FFFF, 0xFF)</c>.
    /// </summary>
    internal static long PackJoinedDerivedRow(RowId? id) => id is { } dr ? ((long)dr.Page << 8) | dr.Row : -1L;

    /// <summary>Place the readers on a result row: its group or union row, derived-table row, joined tuple, or one source row.</summary>
    private static void Stand(ResultRow row, RowReader?[] readers, List<RowId?> tuples, bool[] nullExtended, ref int group, ref int derivedRow, long[]? joinedDerivedRow = null)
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
    private void RefreshUpdatedTwoTableJoinTuple(ResultRow row, TwoTableJoin two, BoundExpression joinOn)
    {
        if (_readers.Length != 2 || _nullExtended[0] || _nullExtended[1])
        {
            return;
        }
        bool leftUnique = two.LeftIndex is { Flags: byte lf } && (lf & 0x01) != 0;
        bool rightUnique = two.RightIndex is { Flags: byte rf } && (rf & 0x01) != 0;
        int parentSlot = leftUnique && !rightUnique ? 0 : rightUnique && !leftUnique ? 1 : -1;
        if (parentSlot < 0 || joinOn.Test(this) != RowTest.NoMatch)
        {
            return;
        }
        int baseIndex = row.Tuple * _readers.Length;
        RowId? previousParent = _tuples[baseIndex + parentSlot];
        RowReader parentReader = _readers[parentSlot]!;
        for (RowId? candidate = parentReader.Scan.Next(null); candidate is { } rid; candidate = parentReader.Scan.Next(rid))
        {
            parentReader.Position(rid);
            if (joinOn.Test(this) == RowTest.Match)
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
        EvaluateSubquery(_plan.Subqueries[subqueryId], this, _parameters, _database, leftOperand, out result, out failure);

    bool IExpressionRow.EvaluateDomain(DomainFunction function, ReadOnlySpan<NativeVariant> args, int site, out NativeVariant result, out ExpressionFailure? failure) =>
        DomainEvaluator.Evaluate(_database, function, args, site, out result, out failure, _plan.HostContext, _plan.Ansi92Like);

    bool IExpressionRow.EvaluateDomain(DomainFunction function, ReadOnlySpan<NativeVariant> args, int site, out NativeVariant result, out bool isExtendedDateTime, out ExpressionFailure? failure) =>
        DomainEvaluator.Evaluate(_database, function, args, site, out result, out isExtendedDateTime, out failure, _plan.HostContext, _plan.Ansi92Like);

    internal static bool EvaluateSubquery(
        BoundSubquery sub,
        IExpressionRow outerRow,
        NativeVariant[] parameters,
        ISqlDatabase database,
        in NativeVariant leftOperand,
        out NativeVariant result,
        out ExpressionFailure? failure,
        SubqueryExecutionCache? cache = null)
    {
        result = default;
        failure = null;
        NativeVariant[]? outerValues = sub.OuterBindings.Count == 0 ? null : new NativeVariant[sub.OuterBindings.Count];
        try
        {
            if (outerValues is not null)
            {
                for (int i = 0; i < sub.OuterBindings.Count; i++)
                {
                    BoundExpression expr = sub.OuterBindings[i].Expression;
                    if (!expr.Evaluate(outerRow))
                    {
                        failure = expr.LastFailure!;
                        return false;
                    }
                    outerValues[i] = SelectValues.Copy(expr.Value);
                }
            }
            return sub.Kind switch
            {
                SubqueryKind.Exists => EvaluateExists(sub, parameters, outerValues, database, out result, out failure, cache),
                SubqueryKind.Scalar => EvaluateScalar(sub, parameters, outerValues, database, out result, out failure, cache),
                SubqueryKind.In or SubqueryKind.NotIn or SubqueryKind.Any or SubqueryKind.All =>
                    EvaluateSetOrQuantified(sub, parameters, outerValues, database, leftOperand, out result, out failure, cache),
                _ => FailUnmodelled(sub, out result, out failure),
            };
        }
        finally
        {
            if (outerValues is not null)
            {
                for (int i = 0; i < outerValues.Length; i++)
                {
                    SelectValues.Clear(ref outerValues[i]);
                }
            }
        }

        static bool FailUnmodelled(BoundSubquery s, out NativeVariant r, out ExpressionFailure? f)
        {
            r = default;
            f = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.Subquery", $"subquery kind {s.Kind}");
            return false;
        }
    }

    internal sealed class SubqueryExecutionCache : IDisposable
    {
        public SqlExecutionOptions? ExecutionOptions;
        public CancellationToken CancellationToken;
        public SqlFailure? StructuredFailure;
        public Dictionary<BoundSubquery, NativeVariant[]>? DecorrelatedExists;
        public Dictionary<BoundSubquery, NativeVariant>? UncorrelatedScalars;
        public Dictionary<BoundSubquery, bool>? UncorrelatedExists;
        public Dictionary<BoundSubquery, CachedSetSubquery>? UncorrelatedSets;
        public HashSet<BoundSubquery>? OversizedSets;
        public Dictionary<BoundSubquery, CachedExistsProbe>? CorrelatedExistsProbes;

        public void Dispose()
        {
            if (DecorrelatedExists is not null)
            {
                foreach (NativeVariant[] keys in DecorrelatedExists.Values)
                {
                    for (int i = 0; i < keys.Length; i++)
                    {
                        SelectValues.Clear(ref keys[i]);
                    }
                }
                DecorrelatedExists.Clear();
            }
            if (UncorrelatedScalars is not null)
            {
                foreach (NativeVariant val in UncorrelatedScalars.Values)
                {
                    NativeVariant copy = val;
                    SelectValues.Clear(ref copy);
                }
                UncorrelatedScalars.Clear();
            }
            UncorrelatedExists?.Clear();
            if (UncorrelatedSets is not null)
            {
                foreach (CachedSetSubquery set in UncorrelatedSets.Values)
                {
                    set.Dispose();
                }
                UncorrelatedSets.Clear();
            }
            if (CorrelatedExistsProbes is not null)
            {
                foreach (CachedExistsProbe probe in CorrelatedExistsProbes.Values)
                {
                    probe.Dispose();
                }
                CorrelatedExistsProbes.Clear();
            }
        }
    }

    internal sealed class CachedSetSubquery : IDisposable
    {
        public static readonly CachedSetSubquery Empty = new(isEmpty: true, hasNull: false, values: [], int32Ordered: null, int32Set: null, deferredFailure: null);

        private NativeVariant[]? _values;
        private readonly int[]? _int32Ordered;

        public CachedSetSubquery(
            bool isEmpty,
            bool hasNull,
            NativeVariant[]? values,
            int[]? int32Ordered,
            HashSet<int>? int32Set,
            ExpressionFailure? deferredFailure)
        {
            IsEmpty = isEmpty;
            HasNull = hasNull;
            _values = values;
            _int32Ordered = int32Ordered;
            Int32Set = int32Set;
            DeferredFailure = deferredFailure;
        }

        public bool IsEmpty { get; }

        public bool HasNull { get; }

        /// <summary>
        /// Variant elements in scan order; materialized lazily from <see cref="_int32Ordered"/> only when a non-I4
        /// left operand falls back from <see cref="Int32Set"/> (Wave 22C).
        /// </summary>
        public NativeVariant[] Values
        {
            get
            {
                if (_values is { } existing)
                {
                    return existing;
                }
                if (_int32Ordered is not { Length: > 0 } ints)
                {
                    return _values = [];
                }
                var materialized = new NativeVariant[ints.Length];
                for (int i = 0; i < ints.Length; i++)
                {
                    materialized[i] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = ints[i] };
                }
                _values = materialized;
                return materialized;
            }
        }

        public HashSet<int>? Int32Set { get; }

        public ExpressionFailure? DeferredFailure { get; }

        public void Dispose()
        {
            if (_values is { } values)
            {
                for (int i = 0; i < values.Length; i++)
                {
                    SelectValues.Clear(ref values[i]);
                }
            }
        }
    }

    internal sealed class CachedExistsProbe(
        RowReader reader,
        IndexNavigator? indexNav,
        bool indexAscending,
        int outerIndex,
        bool slotDeclaredIntegral) : IDisposable
    {
        public RowReader Reader { get; } = reader;

        public IndexNavigator? IndexNav { get; } = indexNav;

        public FieldKeyCodec LongCodec { get; } = new(NativeTypes.Long, Sort: null);

        public bool IndexAscending { get; } = indexAscending;

        public int OuterIndex { get; } = outerIndex;

        public bool SlotDeclaredIntegral { get; } = slotDeclaredIntegral;

        public void Dispose() => Reader.Dispose();
    }

    private static bool IsUncorrelatedSubqueryCacheable(BoundSubquery sub) =>
        sub.OuterBindings.Count == 0 && IsPlanDeterministic(sub.Plan);

    private static bool IsExpressionDeterministic(BoundExpression? expr) =>
        expr is null || (!expr.HasVolatileOrHostCall && !expr.UsesDomainFunctions);

    private static bool IsSourceNodeDeterministic(SourceNode? node)
    {
        switch (node)
        {
            case null or TableNode:
                return true;
            case CrossNode c:
                for (int i = 0; i < c.Items.Count; i++)
                {
                    if (!IsSourceNodeDeterministic(c.Items[i]))
                    {
                        return false;
                    }
                }
                return true;
            case JoinNode j:
                return IsExpressionDeterministic(j.On)
                    && IsExpressionDeterministic(j.CrossSideOn)
                    && IsExpressionDeterministic(j.PreservedOnFilter)
                    && IsSourceNodeDeterministic(j.Left)
                    && IsSourceNodeDeterministic(j.Right);
            default:
                return false;
        }
    }

    private static bool IsPlanDeterministic(BoundSelect plan)
    {
        if (plan.HostContext is not null || plan.IsCrosstab)
        {
            return false;
        }
        if (plan.Arms is { } arms)
        {
            for (int i = 0; i < arms.Count; i++)
            {
                if (!IsPlanDeterministic(arms[i]))
                {
                    return false;
                }
            }
            return true;
        }
        if (!IsExpressionDeterministic(plan.Where)
            || !IsExpressionDeterministic(plan.Having)
            || !IsSourceNodeDeterministic(plan.Tree))
        {
            return false;
        }
        for (int i = 0; i < plan.ColumnList.Count; i++)
        {
            ResultColumn rc = plan.ColumnList[i];
            if (!IsExpressionDeterministic(rc.Program))
            {
                return false;
            }
            if (rc.ConditionalPlan is { } cp
                && (!IsExpressionDeterministic(cp.Condition)
                    || !IsExpressionDeterministic(cp.IsNullTarget)
                    || !IsExpressionDeterministic(cp.TrueBranch)
                    || !IsExpressionDeterministic(cp.FalseBranch)))
            {
                return false;
            }
        }
        for (int i = 0; i < plan.Keys.Count; i++)
        {
            if (!IsExpressionDeterministic(plan.Keys[i]))
            {
                return false;
            }
        }
        for (int i = 0; i < plan.Order.Count; i++)
        {
            if (!IsExpressionDeterministic(plan.Order[i].Program))
            {
                return false;
            }
        }
        for (int i = 0; i < plan.Aggregates.Count; i++)
        {
            if (!IsExpressionDeterministic(plan.Aggregates[i].Argument))
            {
                return false;
            }
        }
        for (int i = 0; i < plan.Sources.Count; i++)
        {
            if (plan.Sources[i].Subquery is { } derived && !IsPlanDeterministic(derived))
            {
                return false;
            }
        }
        for (int i = 0; i < plan.Subqueries.Count; i++)
        {
            BoundSubquery inner = plan.Subqueries[i];
            if (!IsPlanDeterministic(inner.Plan))
            {
                return false;
            }
            for (int b = 0; b < inner.OuterBindings.Count; b++)
            {
                if (!IsExpressionDeterministic(inner.OuterBindings[b].Expression))
                {
                    return false;
                }
            }
        }
        return true;
    }

    private static bool IsPlainInt32SetContract(BoundSubquery sub) =>
        sub.Kind is SubqueryKind.In or SubqueryKind.NotIn
        && sub.Comparison == ScalarOperation.Equal
        && sub.LeftContract.Declared is VarType.Empty or VarType.I4 or VarType.I2 or VarType.UI1
        && sub.RightContract.Declared is VarType.Empty or VarType.I4 or VarType.I2 or VarType.UI1;

    private static bool EvaluateExists(
        BoundSubquery sub,
        NativeVariant[] parameters,
        NativeVariant[]? outerValues,
        ISqlDatabase database,
        out NativeVariant result,
        out ExpressionFailure? failure,
        SubqueryExecutionCache? cache = null)
    {
        result = default;
        failure = null;
        if (sub.DecorrelatedTop is { } decorr)
        {
            Dictionary<BoundSubquery, NativeVariant[]>? decCache = cache is not null
                ? (cache.DecorrelatedExists ??= new Dictionary<BoundSubquery, NativeVariant[]>(ReferenceEqualityComparer.Instance))
                : null;
            return EvaluateDecorrelatedExistsTop(sub, decorr, parameters, outerValues!, database, decCache, cache, out result, out failure);
        }
        bool cacheUncorrelated = cache is not null && IsUncorrelatedSubqueryCacheable(sub);
        if (cacheUncorrelated
            && cache!.UncorrelatedExists is { } existsCache
            && existsCache.TryGetValue(sub, out bool cachedExists))
        {
            result = ScalarLiterals.Boolean(cachedExists);
            return true;
        }
        BoundSelect plan = sub.Plan;
        // r-sql-1/sub-exists-demand, r-q-expr-sql/sub-corr-shapes: plain single-table EXISTS never evaluates SELECT
        // projections (e.g. SELECT CLng(t), SELECT 1 / x.Denominator) and stops at the first matching row.
        if (!plan.IsUnion && !plan.Grouped && plan.Predicate == SelectPredicate.All && plan.Top is null
            && plan.Tree is null && plan.Sources.Count == 1 && plan.Sources[0].Subquery is null
            && plan.ComplexExpansionList.Count == 0)
        {
            CachedExistsProbe? cachedProbe = null;
            RowReader? ownedReader = null;
            try
            {
                RowReader reader;
                bool canReuseProbe = cache is not null && !cacheUncorrelated && IsPlanDeterministic(plan);
                if (canReuseProbe)
                {
                    cache!.CorrelatedExistsProbes ??= new Dictionary<BoundSubquery, CachedExistsProbe>(ReferenceEqualityComparer.Instance);
                    if (!cache.CorrelatedExistsProbes.TryGetValue(sub, out cachedProbe))
                    {
                        RowReader? opened = database.OpenRows(plan.Sources[0].Table, out string? storage);
                        if (opened is null)
                        {
                            failure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.Storage", storage ?? "the table cannot be read");
                            return false;
                        }
                        try
                        {
                            // r-q2-wire/feff-compare-copy #22: WHERE reads raw stored Text without QueryTextRoundTrip.
                            opened.QueryTextRoundTrip = false;
                            IndexNavigator? nav = null;
                            bool asc = true;
                            int outerIdx = -1;
                            bool slotDeclaredIntegral = false;
                            if (plan.Where is not null
                                && sub.OuterBindings.Count > 0
                                && plan.Where.TryGetSimpleFieldOuterEquality(
                                    BoundSelect.OuterSlot0,
                                    BoundSelect.OuterSlot0 + sub.OuterBindings.Count,
                                    out ColumnBinding eqField,
                                    out int oIdx,
                                    out bool slotInt)
                                && eqField.Source == 0
                                && eqField.Column is { TypeCode: NativeTypes.Long, CalculatedResultType: null })
                            {
                                TableDefinition tbl = plan.Sources[0].Table;
                                IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
                                PhysicalIndex? bestPi = null;
                                foreach (PhysicalIndex pi in tbl.PhysicalIndexes)
                                {
                                    if (pi.Columns.Count > 0
                                        && pi.Columns[0].PhysicalNumber == eqField.Column.PhysicalNumber
                                        && !pi.IgnoreNulls(idxRules))
                                    {
                                        if (bestPi is null || pi.Columns.Count < bestPi.Columns.Count)
                                        {
                                            bestPi = pi;
                                        }
                                    }
                                }
                                if (bestPi is not null)
                                {
                                    IndexNavigator? openedNav = database.OpenIndex(tbl, bestPi, out string? idxFailure);
                                    if (idxFailure is null && openedNav is not null)
                                    {
                                        nav = openedNav;
                                        asc = bestPi.Columns[0].Ascending;
                                        outerIdx = oIdx;
                                        slotDeclaredIntegral = slotInt;
                                    }
                                }
                            }
                            cachedProbe = new CachedExistsProbe(opened, nav, asc, outerIdx, slotDeclaredIntegral);
                            cache.CorrelatedExistsProbes[sub] = cachedProbe;
                        }
                        catch
                        {
                            opened.Dispose();
                            throw;
                        }
                    }
                    reader = cachedProbe.Reader;
                }
                else
                {
                    ownedReader = database.OpenRows(plan.Sources[0].Table, out string? storage);
                    if (ownedReader is null)
                    {
                        failure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.Storage", storage ?? "the table cannot be read");
                        return false;
                    }
                    // r-q2-wire/feff-compare-copy #22: WHERE reads raw stored Text without QueryTextRoundTrip.
                    ownedReader.QueryTextRoundTrip = false;
                    reader = ownedReader;
                }

                var row = new ExistsRow(reader, parameters, outerValues ?? [], plan, database, cache);
                if (cachedProbe?.IndexNav is { } indexNav && outerValues is not null)
                {
                    NativeVariant outerVal = outerValues[cachedProbe.OuterIndex];
                    if (outerVal.Vt == (ushort)VarType.Null && cachedProbe.SlotDeclaredIntegral)
                    {
                        result = ScalarLiterals.Boolean(false);
                        return true;
                    }
                    if (outerVal.Vt == (ushort)VarType.I4
                        || (cachedProbe.SlotDeclaredIntegral && outerVal.Vt is (ushort)VarType.I2 or (ushort)VarType.UI1))
                    {
                        int keyVal = outerVal.Vt == (ushort)VarType.I4
                            ? (int)outerVal.Int64
                            : outerVal.Vt == (ushort)VarType.I2
                                ? (short)outerVal.Int64
                                : (byte)outerVal.Int64;
                        Span<byte> keyBuf = stackalloc byte[16];
                        if (IndexKeys.TryWriteField(keyBuf, cachedProbe.LongCodec, cachedProbe.IndexAscending, new KeyValue(KeyValueKind.Integer, Integer: keyVal), out int keyLen))
                        {
                            ReadOnlySpan<byte> prefix = keyBuf[..keyLen];
                            KeyBound stopBound = KeyBound.After(prefix);
                            for (IndexPosition? p = indexNav.LowerBound(KeyBound.Low(prefix)); p is { } at; p = indexNav.Next(at))
                            {
                                if (indexNav.IsAtOrAfter(at, stopBound) || indexNav.LastFailure is not null)
                                {
                                    break;
                                }
                                reader.Position(at.Row);
                                RowTest test = plan.Where!.Test(row);
                                if (test == RowTest.Failed)
                                {
                                    failure = plan.Where.LastFailure!;
                                    return false;
                                }
                                if (test == RowTest.Match)
                                {
                                    result = ScalarLiterals.Boolean(true);
                                    return true;
                                }
                            }
                            if (indexNav.LastFailure is { } nf)
                            {
                                failure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.Storage", nf.Predicate);
                                return false;
                            }
                            result = ScalarLiterals.Boolean(false);
                            return true;
                        }
                    }
                }

                for (RowId? rid = reader.Scan.Next(null); rid is { } r; rid = reader.Scan.Next(r))
                {
                    reader.Position(r);
                    if (plan.Where is null)
                    {
                        if (cacheUncorrelated)
                        {
                            (cache!.UncorrelatedExists ??= new Dictionary<BoundSubquery, bool>(ReferenceEqualityComparer.Instance))[sub] = true;
                        }
                        result = ScalarLiterals.Boolean(true);
                        return true;
                    }
                    RowTest test = plan.Where.Test(row);
                    if (test == RowTest.Failed)
                    {
                        failure = plan.Where.LastFailure!;
                        return false;
                    }
                    if (test == RowTest.Match)
                    {
                        if (cacheUncorrelated)
                        {
                            (cache!.UncorrelatedExists ??= new Dictionary<BoundSubquery, bool>(ReferenceEqualityComparer.Instance))[sub] = true;
                        }
                        result = ScalarLiterals.Boolean(true);
                        return true;
                    }
                }
                if (reader.Scan.LastFailure is { } st)
                {
                    failure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.Storage", st.Predicate);
                    return false;
                }
                if (cacheUncorrelated)
                {
                    (cache!.UncorrelatedExists ??= new Dictionary<BoundSubquery, bool>(ReferenceEqualityComparer.Instance))[sub] = false;
                }
                result = ScalarLiterals.Boolean(false);
                return true;
            }
            finally
            {
                ownedReader?.Dispose();
            }
        }

        SelectCursor? child = OpenSubquery(plan, database, parameters, outerValues, out SqlFailure? sf, executionOptions: cache?.ExecutionOptions, cancellationToken: cache?.CancellationToken ?? default);
        if (child is null)
        {
            failure = ToExpressionFailure(sf!, sub.Site, cache);
            return false;
        }
        using (child)
        {
            bool exists = !child.Eof;
            if (cacheUncorrelated)
            {
                (cache!.UncorrelatedExists ??= new Dictionary<BoundSubquery, bool>(ReferenceEqualityComparer.Instance))[sub] = exists;
            }
            result = ScalarLiterals.Boolean(exists);
            return true;
        }
    }

    private static bool EvaluateDecorrelatedExistsTop(
        BoundSubquery sub,
        DecorrelatedExistsTop decorr,
        NativeVariant[] parameters,
        NativeVariant[] outerValues,
        ISqlDatabase database,
        Dictionary<BoundSubquery, NativeVariant[]>? cache,
        SubqueryExecutionCache? execCache,
        out NativeVariant result,
        out ExpressionFailure? failure)
    {
        result = default;
        failure = null;
        NativeVariant[]? ownedKeys = null;
        try
        {
            NativeVariant[] keys;
            if (cache is not null && cache.TryGetValue(sub, out NativeVariant[]? cachedKeys))
            {
                keys = cachedKeys;
            }
            else
            {
                SelectCursor? child = OpenSubquery(decorr.TopPlan, database, parameters, outerValues: null, out SqlFailure? sf, queryTextRoundTrip: false, executionOptions: execCache?.ExecutionOptions, cancellationToken: execCache?.CancellationToken ?? default);
                if (child is null)
                {
                    failure = ToExpressionFailure(sf!, sub.Site, execCache);
                    return false;
                }
                var list = new List<NativeVariant>();
                try
                {
                    using (child)
                    {
                        if (child.TopExpandedTies)
                        {
                            failure = ExpressionFailure.Open(
                                ExpressionPhase.Evaluate,
                                "NotModelled.CorrelatedExistsTop",
                                "correlated EXISTS with TOP and ORDER BY ties at cutoff (not recorded in r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb)") with
                            {
                                Site = sub.Site,
                            };
                            return false;
                        }
                        while (!child.Eof)
                        {
                            if (!child.Read(0, out NativeVariant elem, out SqlFailure? rf, anyOrder: true, out _))
                            {
                                failure = ToExpressionFailure(rf!, sub.Site);
                                return false;
                            }
                            list.Add(SelectValues.Copy(elem));
                            child.MoveNext();
                            if (child.FetchFailure is { } ff)
                            {
                                failure = ToExpressionFailure(ff, sub.Site);
                                return false;
                            }
                        }
                    }
                    keys = [.. list];
                    list.Clear();
                }
                finally
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        NativeVariant v = list[i];
                        SelectValues.Clear(ref v);
                    }
                }
                if (cache is not null)
                {
                    cache[sub] = keys;
                }
                else
                {
                    ownedKeys = keys;
                }
            }

            NativeVariant outerVal = outerValues[decorr.OuterBindingIndex];
            if (outerVal.Vt == (ushort)VarType.Null || keys.Length == 0)
            {
                result = ScalarLiterals.Boolean(false);
                return true;
            }

            ScalarDescriptor desc = decorr.OuterOnLeft
                ? ScalarDescriptor.Binary(ScalarOperation.Equal, sub.Site, decorr.OuterContract, decorr.InnerContract)
                : ScalarDescriptor.Binary(ScalarOperation.Equal, sub.Site, decorr.InnerContract, decorr.OuterContract);
            for (int i = 0; i < keys.Length; i++)
            {
                if (keys[i].Vt == (ushort)VarType.Null)
                {
                    continue;
                }
                ScalarOutcome cmp = decorr.OuterOnLeft
                    ? ScalarKernel.Apply(desc, outerVal, keys[i], decorr.TopPlan.Context)
                    : ScalarKernel.Apply(desc, keys[i], outerVal, decorr.TopPlan.Context);
                if (!cmp.Succeeded)
                {
                    ScalarFailure f = cmp.Failure;
                    failure = f.Kind == ScalarFailureKind.NotModelled
                        ? ExpressionFailure.Open(ExpressionPhase.Evaluate, $"NotModelled.{f.Case}", f.Describe()) with { Site = sub.Site }
                        : ExpressionFailure.Ace(ExpressionPhase.Evaluate, f.Number, AceError.Describe(f.Number)) with { Site = sub.Site };
                    return false;
                }
                if (cmp.Value.Vt != (ushort)VarType.Null && (short)cmp.Value.Int64 != 0)
                {
                    result = ScalarLiterals.Boolean(true);
                    return true;
                }
            }
            result = ScalarLiterals.Boolean(false);
            return true;
        }
        finally
        {
            if (ownedKeys is not null)
            {
                for (int i = 0; i < ownedKeys.Length; i++)
                {
                    SelectValues.Clear(ref ownedKeys[i]);
                }
            }
        }
    }

    private static bool EvaluateScalar(
        BoundSubquery sub,
        NativeVariant[] parameters,
        NativeVariant[]? outerValues,
        ISqlDatabase database,
        out NativeVariant result,
        out ExpressionFailure? failure,
        SubqueryExecutionCache? cache = null)
    {
        result = default;
        failure = null;
        bool cacheable = cache is not null && IsUncorrelatedSubqueryCacheable(sub);
        if (cacheable
            && cache!.UncorrelatedScalars is { } scalarCache
            && scalarCache.TryGetValue(sub, out NativeVariant cachedValue))
        {
            result = SelectValues.Copy(cachedValue);
            return true;
        }
        SelectCursor? child = OpenSubquery(sub.Plan, database, parameters, outerValues, out SqlFailure? sf, executionOptions: cache?.ExecutionOptions, cancellationToken: cache?.CancellationToken ?? default);
        if (child is null)
        {
            failure = ToExpressionFailure(sf!, sub.Site, cache);
            return false;
        }
        using (child)
        {
            if (child.Eof)
            {
                // r-q53-conv-abspos-subq-loc/subq-scalar-corr-dao-*, r-sql-1/sub-scalar: 0-row scalar subquery -> Null.
                if (cacheable)
                {
                    (cache!.UncorrelatedScalars ??= new Dictionary<BoundSubquery, NativeVariant>(ReferenceEqualityComparer.Instance))[sub] = ScalarLiterals.Null;
                }
                result = ScalarLiterals.Null;
                return true;
            }
            if (!child.Read(0, out NativeVariant v, out SqlFailure? rf, anyOrder: true, out _))
            {
                failure = ToExpressionFailure(rf!, sub.Site);
                return false;
            }
            NativeVariant copy = SelectValues.Copy(v);
            child.MoveNext();
            if (child.FetchFailure is { } ff)
            {
                SelectValues.Clear(ref copy);
                failure = ToExpressionFailure(ff, sub.Site);
                return false;
            }
            if (!child.Eof)
            {
                SelectValues.Clear(ref copy);
                // r-q53-conv-abspos-subq-loc/subq-scalar-corr-dao-*, subq-grp-decagg-ado-*, r-sql-1/sub-scalar:
                // >1 row returned by a scalar subquery fails 3354.
                failure = ExpressionFailure.Ace(ExpressionPhase.Evaluate, 3354, SqlMessages.SubqueryMultipleRows) with { Site = sub.Site };
                return false;
            }
            if (cacheable)
            {
                NativeVariant cacheCopy = SelectValues.Copy(copy);
                try
                {
                    (cache!.UncorrelatedScalars ??= new Dictionary<BoundSubquery, NativeVariant>(ReferenceEqualityComparer.Instance))[sub] = cacheCopy;
                }
                catch
                {
                    SelectValues.Clear(ref cacheCopy);
                    SelectValues.Clear(ref copy);
                    throw;
                }
            }
            result = copy;
            return true;
        }
    }

    private static bool EvaluateSetOrQuantified(
        BoundSubquery sub,
        NativeVariant[] parameters,
        NativeVariant[]? outerValues,
        ISqlDatabase database,
        in NativeVariant leftOperand,
        out NativeVariant result,
        out ExpressionFailure? failure,
        SubqueryExecutionCache? cache = null)
    {
        result = default;
        failure = null;
        if (cache is not null && IsUncorrelatedSubqueryCacheable(sub) && (cache.OversizedSets is null || !cache.OversizedSets.Contains(sub)))
        {
            const int MaxCachedSetRows = 65_536;
            cache.UncorrelatedSets ??= new Dictionary<BoundSubquery, CachedSetSubquery>(ReferenceEqualityComparer.Instance);
            bool cacheAvailable = cache.UncorrelatedSets.TryGetValue(sub, out CachedSetSubquery? cached);
            if (!cacheAvailable)
            {
                SelectCursor? child = OpenSubquery(sub.Plan, database, parameters, outerValues: null, out SqlFailure? sf, executionOptions: cache.ExecutionOptions, cancellationToken: cache.CancellationToken);
                if (child is null)
                {
                    failure = ToExpressionFailure(sf!, sub.Site, cache);
                    return false;
                }
                bool exceededLimit = false;
                using (child)
                {
                    if (child.Eof)
                    {
                        cached = CachedSetSubquery.Empty;
                    }
                    else
                    {
                        List<NativeVariant>? values = null;
                        bool hasNull = false;
                        bool allInt32 = IsPlainInt32SetContract(sub);
                        HashSet<int>? int32Set = allInt32 ? new HashSet<int>() : null;
                        List<int>? int32Ordered = allInt32 ? new List<int>() : null;
                        if (!allInt32)
                        {
                            values = new List<NativeVariant>();
                        }
                        ExpressionFailure? deferredFailure = null;
                        int rowCount = 0;
                        try
                        {
                            while (!child.Eof)
                            {
                                if (++rowCount > MaxCachedSetRows)
                                {
                                    exceededLimit = true;
                                    break;
                                }
                                if (!child.Read(0, out NativeVariant elem, out SqlFailure? rf, anyOrder: true, out _))
                                {
                                    deferredFailure = ToExpressionFailure(rf!, sub.Site);
                                    break;
                                }
                                if (elem.Vt == (ushort)VarType.Null)
                                {
                                    hasNull = true;
                                }
                                else if (allInt32 && elem.Vt == (ushort)VarType.I4)
                                {
                                    int iv = (int)elem.Int64;
                                    int32Set!.Add(iv);
                                    int32Ordered!.Add(iv);
                                }
                                else
                                {
                                    if (allInt32)
                                    {
                                        allInt32 = false;
                                        int32Set = null;
                                        values = new List<NativeVariant>(int32Ordered!.Count + 4);
                                        for (int p = 0; p < int32Ordered.Count; p++)
                                        {
                                            values.Add(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = int32Ordered[p] });
                                        }
                                        int32Ordered = null;
                                    }
                                    NativeVariant copied = SelectValues.Copy(elem);
                                    try
                                    {
                                        values!.Add(copied);
                                    }
                                    catch
                                    {
                                        SelectValues.Clear(ref copied);
                                        throw;
                                    }
                                }
                                child.MoveNext();
                                if (child.FetchFailure is { } ff)
                                {
                                    deferredFailure = ToExpressionFailure(ff, sub.Site);
                                    break;
                                }
                            }
                            if (!exceededLimit)
                            {
                                if (deferredFailure is not null)
                                {
                                    int32Set = null;
                                }
                                cached = allInt32
                                    ? new CachedSetSubquery(isEmpty: false, hasNull, values: null, int32Ordered: [.. int32Ordered!], int32Set, deferredFailure)
                                    : new CachedSetSubquery(isEmpty: false, hasNull, values: [.. values!], int32Ordered: null, int32Set: null, deferredFailure);
                                values?.Clear();
                            }
                        }
                        finally
                        {
                            if (values is not null)
                            {
                                for (int i = 0; i < values.Count; i++)
                                {
                                    NativeVariant v = values[i];
                                    SelectValues.Clear(ref v);
                                }
                            }
                        }
                    }
                }
                if (exceededLimit)
                {
                    (cache.OversizedSets ??= new HashSet<BoundSubquery>(ReferenceEqualityComparer.Instance)).Add(sub);
                }
                else if (cached is not null)
                {
                    try
                    {
                        cache.UncorrelatedSets[sub] = cached;
                        cacheAvailable = true;
                    }
                    catch
                    {
                        cached.Dispose();
                        throw;
                    }
                }
            }
            if (cacheAvailable && cached is not null)
            {
                return EvaluateCachedSetOrQuantified(sub, cached, leftOperand, out result, out failure);
            }
        }

        SelectCursor? uncachedChild = OpenSubquery(sub.Plan, database, parameters, outerValues, out SqlFailure? usf, executionOptions: cache?.ExecutionOptions, cancellationToken: cache?.CancellationToken ?? default);
        if (uncachedChild is null)
        {
            failure = ToExpressionFailure(usf!, sub.Site, cache);
            return false;
        }
        using (uncachedChild)
        {
            // r-sql-1/sub-in-quantified: empty subquery yields False for IN/ANY and True for NOT IN/ALL even when left is Null.
            if (uncachedChild.Eof)
            {
                result = ScalarLiterals.Boolean(sub.Kind is SubqueryKind.NotIn or SubqueryKind.All);
                return true;
            }
            if (leftOperand.Vt == (ushort)VarType.Null)
            {
                result = ScalarLiterals.Null;
                return true;
            }
            if (leftOperand.Vt == (ushort)(VarType.Array | VarType.UI1))
            {
                // evidence/r-q108-ready-gate/sql-aggregates-mixed-order-and-subquery-types-accdb-mdb (3ea204a5af.a1 call 1416 ACCDB):
                // WHERE DT2 IN (SELECT DT2 FROM TSub2) compares 42-byte ExtendedDateTime payloads chronologically.
                if (sub.Kind == SubqueryKind.In
                    && sub.Plan.Columns[0].FieldType == 26
                    && RelationalOrder.TryReadExtendedDateTimePayload(leftOperand, out ExtendedDateTimeValue leftDt2))
                {
                    bool sawDt2Null = false;
                    while (!uncachedChild.Eof)
                    {
                        if (!uncachedChild.Read(0, out NativeVariant elem, out SqlFailure? rf, anyOrder: true, out _))
                        {
                            failure = ToExpressionFailure(rf!, sub.Site);
                            return false;
                        }
                        if (elem.Vt == (ushort)VarType.Null)
                        {
                            sawDt2Null = true;
                        }
                        else if (RelationalOrder.TryReadExtendedDateTimePayload(elem, out ExtendedDateTimeValue elemDt2))
                        {
                            if (leftDt2.CompareTo(elemDt2) == 0)
                            {
                                result = ScalarLiterals.Boolean(true);
                                return true;
                            }
                        }
                        else
                        {
                            failure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.FieldType", $"non-DATETIME2 value in {sub.Kind} subquery") with { Site = sub.Site };
                            return false;
                        }
                        uncachedChild.MoveNext();
                        if (uncachedChild.FetchFailure is { } ff)
                        {
                            failure = ToExpressionFailure(ff, sub.Site);
                            return false;
                        }
                    }
                    result = sawDt2Null ? ScalarLiterals.Null : ScalarLiterals.Boolean(false);
                    return true;
                }
                failure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.FieldType", $"byte-array or DATETIME2 left operand in {sub.Kind} subquery") with { Site = sub.Site };
                return false;
            }
            ScalarDescriptor desc = ScalarDescriptor.Binary(sub.Comparison, sub.Site, sub.LeftContract, sub.RightContract);
            bool sawNull = false;
            while (!uncachedChild.Eof)
            {
                if (!uncachedChild.Read(0, out NativeVariant elem, out SqlFailure? rf, anyOrder: true, out _))
                {
                    failure = ToExpressionFailure(rf!, sub.Site);
                    return false;
                }
                if (elem.Vt == (ushort)VarType.Null)
                {
                    sawNull = true;
                }
                else if (elem.Vt == (ushort)(VarType.Array | VarType.UI1))
                {
                    failure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.FieldType", $"byte-array or DATETIME2 value in {sub.Kind} subquery") with { Site = sub.Site };
                    return false;
                }
                else
                {
                    ScalarOutcome cmp = ScalarKernel.Apply(desc, leftOperand, elem, sub.Plan.Context);
                    if (!cmp.Succeeded)
                    {
                        ScalarFailure f = cmp.Failure;
                        failure = f.Kind == ScalarFailureKind.NotModelled
                            ? ExpressionFailure.Open(ExpressionPhase.Evaluate, $"NotModelled.{f.Case}", f.Describe()) with { Site = sub.Site }
                            : ExpressionFailure.Ace(ExpressionPhase.Evaluate, f.Number, AceError.Describe(f.Number)) with { Site = sub.Site };
                        return false;
                    }
                    if (cmp.Value.Vt == (ushort)VarType.Null)
                    {
                        sawNull = true;
                    }
                    else
                    {
                        bool matched = (short)cmp.Value.Int64 != 0;
                        switch (sub.Kind)
                        {
                            case SubqueryKind.In or SubqueryKind.Any when matched:
                                result = ScalarLiterals.Boolean(true);
                                return true;
                            case SubqueryKind.NotIn when matched:
                                result = ScalarLiterals.Boolean(false);
                                return true;
                            case SubqueryKind.All when !matched:
                                result = ScalarLiterals.Boolean(false);
                                return true;
                        }
                    }
                }
                uncachedChild.MoveNext();
                if (uncachedChild.FetchFailure is { } ff)
                {
                    failure = ToExpressionFailure(ff, sub.Site);
                    return false;
                }
            }
            result = sawNull ? ScalarLiterals.Null : ScalarLiterals.Boolean(sub.Kind is SubqueryKind.NotIn or SubqueryKind.All);
            return true;
        }
    }

    private static bool EvaluateCachedSetOrQuantified(
        BoundSubquery sub,
        CachedSetSubquery cached,
        in NativeVariant leftOperand,
        out NativeVariant result,
        out ExpressionFailure? failure)
    {
        result = default;
        failure = null;
        if (cached.IsEmpty)
        {
            result = ScalarLiterals.Boolean(sub.Kind is SubqueryKind.NotIn or SubqueryKind.All);
            return true;
        }
        if (leftOperand.Vt == (ushort)VarType.Null)
        {
            result = ScalarLiterals.Null;
            return true;
        }
        if (leftOperand.Vt == (ushort)(VarType.Array | VarType.UI1))
        {
            if (sub.Kind == SubqueryKind.In
                && sub.Plan.Columns[0].FieldType == 26
                && RelationalOrder.TryReadExtendedDateTimePayload(leftOperand, out ExtendedDateTimeValue leftDt2))
            {
                for (int i = 0; i < cached.Values.Length; i++)
                {
                    if (RelationalOrder.TryReadExtendedDateTimePayload(cached.Values[i], out ExtendedDateTimeValue elemDt2))
                    {
                        if (leftDt2.CompareTo(elemDt2) == 0)
                        {
                            result = ScalarLiterals.Boolean(true);
                            return true;
                        }
                    }
                    else
                    {
                        failure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.FieldType", $"non-DATETIME2 value in {sub.Kind} subquery") with { Site = sub.Site };
                        return false;
                    }
                }
                if (cached.DeferredFailure is { } dt2Fail)
                {
                    failure = dt2Fail;
                    return false;
                }
                result = cached.HasNull ? ScalarLiterals.Null : ScalarLiterals.Boolean(false);
                return true;
            }
            failure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.FieldType", $"byte-array or DATETIME2 left operand in {sub.Kind} subquery") with { Site = sub.Site };
            return false;
        }
        if (cached.Int32Set is { } intSet && leftOperand.Vt == (ushort)VarType.I4)
        {
            bool found = intSet.Contains((int)leftOperand.Int64);
            result = sub.Kind == SubqueryKind.In
                ? (found ? ScalarLiterals.Boolean(true) : (cached.HasNull ? ScalarLiterals.Null : ScalarLiterals.Boolean(false)))
                : (found ? ScalarLiterals.Boolean(false) : (cached.HasNull ? ScalarLiterals.Null : ScalarLiterals.Boolean(true)));
            return true;
        }
        ScalarDescriptor desc = ScalarDescriptor.Binary(sub.Comparison, sub.Site, sub.LeftContract, sub.RightContract);
        bool sawNull = cached.HasNull;
        for (int i = 0; i < cached.Values.Length; i++)
        {
            NativeVariant elem = cached.Values[i];
            if (elem.Vt == (ushort)(VarType.Array | VarType.UI1))
            {
                failure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.FieldType", $"byte-array or DATETIME2 value in {sub.Kind} subquery") with { Site = sub.Site };
                return false;
            }
            ScalarOutcome cmp = ScalarKernel.Apply(desc, leftOperand, elem, sub.Plan.Context);
            if (!cmp.Succeeded)
            {
                ScalarFailure f = cmp.Failure;
                failure = f.Kind == ScalarFailureKind.NotModelled
                    ? ExpressionFailure.Open(ExpressionPhase.Evaluate, $"NotModelled.{f.Case}", f.Describe()) with { Site = sub.Site }
                    : ExpressionFailure.Ace(ExpressionPhase.Evaluate, f.Number, AceError.Describe(f.Number)) with { Site = sub.Site };
                return false;
            }
            if (cmp.Value.Vt == (ushort)VarType.Null)
            {
                sawNull = true;
            }
            else
            {
                bool matched = (short)cmp.Value.Int64 != 0;
                switch (sub.Kind)
                {
                    case SubqueryKind.In or SubqueryKind.Any when matched:
                        result = ScalarLiterals.Boolean(true);
                        return true;
                    case SubqueryKind.NotIn when matched:
                        result = ScalarLiterals.Boolean(false);
                        return true;
                    case SubqueryKind.All when !matched:
                        result = ScalarLiterals.Boolean(false);
                        return true;
                }
            }
        }
        if (cached.DeferredFailure is { } df)
        {
            failure = df;
            return false;
        }
        result = sawNull ? ScalarLiterals.Null : ScalarLiterals.Boolean(sub.Kind is SubqueryKind.NotIn or SubqueryKind.All);
        return true;
    }

    private static ExpressionFailure ToExpressionFailure(SqlFailure sf, int site, SubqueryExecutionCache? cache = null)
    {
        if (cache is not null && sf.Kind is SqlFailureKind.Canceled or SqlFailureKind.TempWorkFailure or SqlFailureKind.ResourceLimit)
        {
            cache.StructuredFailure ??= sf;
        }
        return sf.IsNotModelled
            ? ExpressionFailure.Open(ExpressionPhase.Evaluate, sf.NotModelled!, sf.Message) with { Site = site, FromDomainFunction = sf.FromDomainFunction }
            : ExpressionFailure.Ace(ExpressionPhase.Evaluate, sf.Number, sf.Message) with { Site = site, FromDomainFunction = sf.FromDomainFunction };
    }

    private sealed class ExistsRow(RowReader reader, NativeVariant[] parameters, NativeVariant[] outerValues, BoundSelect plan, ISqlDatabase database, SubqueryExecutionCache? subqueryCache = null) : IExpressionRow
    {
        public IRecordCursor? Source(int source) => source == 0 ? reader : null;

        public NativeVariant Slot(int slot) =>
            slot >= BoundSelect.ParameterSlot0 ? parameters[slot - BoundSelect.ParameterSlot0]
            : slot >= BoundSelect.OuterSlot0 ? outerValues[slot - BoundSelect.OuterSlot0]
            : ScalarLiterals.Null;

        public bool EvaluateSubquery(int subqueryId, in NativeVariant leftOperand, out NativeVariant result, out ExpressionFailure? failure) =>
            SelectCursor.EvaluateSubquery(plan.Subqueries[subqueryId], this, parameters, database, leftOperand, out result, out failure, subqueryCache);

        public bool EvaluateDomain(DomainFunction function, ReadOnlySpan<NativeVariant> args, int site, out NativeVariant result, out ExpressionFailure? failure) =>
            DomainEvaluator.Evaluate(database, function, args, site, out result, out failure, plan.HostContext, plan.Ansi92Like);

        public bool EvaluateDomain(DomainFunction function, ReadOnlySpan<NativeVariant> args, int site, out NativeVariant result, out bool isExtendedDateTime, out ExpressionFailure? failure) =>
            DomainEvaluator.Evaluate(database, function, args, site, out result, out isExtendedDateTime, out failure, plan.HostContext, plan.Ansi92Like);
    }

    public void Dispose()
    {
        _disposed = true;
        if (_executionOptions?.PlanTracker is { } externalTracker)
        {
            SyncLiveTrackerState(externalTracker, rootOperatorId: null);
        }
        else if (_lazyPlanTracker is not null)
        {
            SyncLiveTrackerState(_lazyPlanTracker, _installedPhysicalPlan?.Root.OperatorId);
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
        Close(_readers, _parameters, _outerValues);
        _ownedPlan?.Dispose();
    }

    private static void ClearJoinedDerived(List<NativeVariant[]>?[]? joined)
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

    private static void ClearSlots(List<NativeVariant> slots)
    {
        Span<NativeVariant> all = CollectionsMarshal.AsSpan(slots);
        for (int i = 0; i < all.Length; i++)
        {
            SelectValues.Clear(ref all[i]);
        }
        slots.Clear();
    }

    /// <summary>
    /// How <see cref="TryRecordCount"/> models ACE 16's four general SELECT population modes (CUR-POP;
    /// <c>evidence/r-q117-dao-count-and-positions/plain-accdb</c> et al., identical across ACCDB and Jet 4 MDB).
    /// </summary>
    private enum PopulationMode : byte
    {
        /// <summary>Mode 1 — Eager full: populated whole at open (0 when empty).</summary>
        CompleteAtOpen,

        /// <summary>Mode 2 — Chunked 500-row fill: 1 at open (0 when empty), +500 per frontier crossed (1, 501, 1001, ...), full at MoveLast/EOF.</summary>
        LazyChunk500,

        /// <summary>Mode 3 — Row-by-row streaming: 1 at open (0 when empty), +1 per forward row discovered, full at MoveLast/EOF.</summary>
        LazyRowByRow,

        /// <summary>Mode 4a — ForwardOnly (8): 0 when empty, streams 1..N per forward step, -1 at EOF.</summary>
        ForwardOnlyLazy,

        /// <summary>Mode 4b — FROM-less scalar SELECT on Dynaset/Snapshot: 0 when empty, 1 on row 0, -1 at BOF or EOF.</summary>
        NoFromScalar,

        /// <summary>Unsupported cursor kind; refused by name.</summary>
        Unrecorded,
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
            // At least 2^52 (the mantissa carries its leading bit here): beyond the Currency range.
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

    /// <summary>What an open computed: constant values and types, and the materialized rows with their group slots.</summary>
    private sealed class Prepared
    {
        public required ISqlDatabase Database { get; init; }

        public required IReadOnlyList<ResultColumn> Columns { get; init; }

        public NativeVariant[]? PivotCells { get; init; }

        public int RowHeadingCount { get; init; }

        public int PivotWidth { get; init; }

        public required NativeVariant[] Constants { get; init; }

        public required bool[] ConstantIsGuid { get; init; }

        public required int?[] Types { get; init; }

        public required string?[] TypeOpen { get; init; }

        /// <summary>The failure every read of a column gives (a folded constant that does not fit its static type), or null.</summary>
        public required SqlFailure?[] ReadFailures { get; init; }

        public List<ResultRow>? Rows { get; init; }

        public required List<NativeVariant> Slots { get; init; }

        public int SlotWidth { get; init; }

        public required List<NativeVariant> DerivedSlots { get; init; }

        public int DerivedWidth { get; init; }

        public List<NativeVariant[]>?[]? JoinedDerived { get; init; }

        public required List<NativeVariant> ComplexSlots { get; init; }

        public int ComplexWidth { get; init; }

        /// <summary>The joined tuples, a row id or a Null extension per source slot (empty for one source).</summary>
        public required List<RowId?> Tuples { get; init; }

        public required NativeVariant[] Parameters { get; init; }

        public required NativeVariant[] OuterValues { get; init; }

        public NativeVariant[]? SubqueryCells { get; init; }

        public bool[]? CachedValid { get; init; }

        public bool IsSubquery { get; init; }

        public bool JoinOrderIdentified { get; init; }

        public int TwoTableOuterSlot { get; init; } = -1;

        public bool TopExpandedTies { get; init; }

        public Ambiguity? Ambiguity { get; init; }

        public PopulationMode PopulationMode { get; init; }

        public int InitialCandidateCount { get; init; }

        public string? PopulationOpenName { get; init; }

        public string? PopulationOpenDetail { get; init; }

        /// <summary>An opened live Family 1 <see cref="IPhysicalOperator"/> feeding <see cref="OccurrenceStore{T}"/> incrementally via scalar <c>PullNext</c> (Wave R5).</summary>
        public IPhysicalOperator? StreamOperator { get; init; }

        public PhysicalExecutionContext? StreamOperatorContext { get; init; }

        public bool StreamMaterializesValues { get; init; }

        public PhysicalPlan? InstalledPhysicalPlan { get; init; }

        /// <summary>An opened index navigator for a streamed single-table unordered dynaset (CUR-POP / PAR-ORDER).</summary>
        public IndexNavigator? StreamIndex { get; init; }

        /// <summary>Storage-ordered candidate <see cref="RowId"/>s narrowed by an indexed AND-conjunct range.</summary>
        public RowId[]? StreamCandidates { get; init; }

        /// <summary>Per-row <c>MoveNext</c> failures (ACE 3071) recorded for pure <c>UNION ALL</c> failing rows (<c>r-sql-1/union-error-order</c>).</summary>
        public Dictionary<int, SqlFailure>? UnionRowMoveFailures { get; init; }

        public SqlExecutionOptions? ExecutionOptions { get; init; }

        public long OpenSchemaGeneration { get; init; }

        public bool ExecutedIndexSeek { get; init; }

        public string? ExecutedIndexSeekTable { get; init; }

        public bool ExecutedCoveringIndexScan { get; init; }

        public bool ExecutedIndexOnlyExtrema { get; init; }

        public bool ExecutedFamily1Pipeline { get; init; }

        public bool ExecutedGraceHashJoin { get; init; }

        public bool ExecutedSpill { get; init; }

        public PlanOperatorKind? SpilledOperatorKind { get; init; }

        public long SpillTempWriteBytes { get; init; }

        public long SpillTempReadBytes { get; init; }

        public long SpillRunPartitionCount { get; init; }

        public long SpillPeakOwnerBytes { get; init; }
    }

    /// <summary>
    /// The runs of a materialized result whose order inside the run is not identified, with, per run, the columns on which
    /// its rows differ (a read of such a column at such a row is not decided by the records).
    /// </summary>
    private sealed class Ambiguity(int[] run, List<bool[]> differs, List<string> reasons)
    {
        public string? Differs(int row, int column) =>
            row >= 0 && row < run.Length && run[row] is int r and >= 0 && differs[r][column] ? reasons[r] : null;
    }

    private interface IPendingWhereSource
    {
        bool HasPausedFailure { get; }
        bool TryTakeFailureForIndex(int targetIndex, out SqlFailure? failure);
        bool TryTakeFailureForAny(out SqlFailure? failure);
    }

    /// <summary>
    /// Incremental scalar <see cref="IOrderedSource{T}"/> adapter over a live <see cref="IPhysicalOperator"/> pipeline
    /// (Book II-11 §4, <c>T-SQL-19</c>, Master Plan §5.3). Strictly calls scalar <see cref="IPhysicalOperator.PullNext"/>
    /// so <see cref="OccurrenceStore{T}"/> lazy-chunk population and row-2 WHERE error timing match ACE bit-for-bit.
    /// </summary>
    private sealed class OperatorRowSource(
        SelectCursor owner,
        IPhysicalOperator op,
        PhysicalExecutionContext ctx,
        bool materializesValues) : IOrderedSource<ResultRow>, IPendingWhereSource, IDisposable
    {
        private int _emittedCount;
        private int _pendingIndex = -1;
        private SqlFailure? _pendingFailure;
        private bool _disposed;

        public bool HasPausedFailure => _pendingFailure is not null;

        public bool TryTakeFailureForIndex(int targetIndex, out SqlFailure? failure)
        {
            if (_pendingFailure is { } f && targetIndex >= _pendingIndex)
            {
                failure = f;
                _pendingFailure = null;
                _pendingIndex = -1;
                return true;
            }
            failure = null;
            return false;
        }

        public bool TryTakeFailureForAny(out SqlFailure? failure)
        {
            if (_pendingFailure is { } f)
            {
                failure = f;
                _pendingFailure = null;
                _pendingIndex = -1;
                return true;
            }
            failure = null;
            return false;
        }

        public ResultRow? Next(ResultRow? after)
        {
            if (_pendingFailure is not null || _disposed)
            {
                return null;
            }
            PullStatus status = op.PullNext(ctx, out PhysicalRow row, out SqlFailure? fail);
            switch (status)
            {
                case PullStatus.Row:
                    _emittedCount++;
                    if (materializesValues && row.MaterializedValues is { } vals && owner._materializedRows is not null)
                    {
                        int matIdx = owner._materializedRows.Count;
                        owner._materializedRows.Add((vals, row.MaterializedFlags));
                        return new ResultRow(row.PrimaryRowId, -1, matIdx);
                    }
                    if (row.MaterializedValues is not null)
                    {
                        CoveringIndexKeyDecoder.ClearDecoded(row.MaterializedValues);
                    }
                    return new ResultRow(row.PrimaryRowId, -1, -1);

                case PullStatus.Failure:
                    _pendingFailure = fail!;
                    _pendingIndex = _emittedCount;
                    return null;

                default:
                    return null;
            }
        }

        public ResultRow? Previous(ResultRow? before) => null;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            op.Dispose();
        }
    }

    private static RowTest TestWhereRaw(RowReader reader, BoundExpression where, SelectCursor owner, out ExpressionFailure? failure)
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

    /// <summary>The streamed rows: the storage scan (or narrowed storage-ordered candidate rows) through the WHERE.</summary>
    private sealed class FilteredScan(SelectCursor owner, RowId[]? candidates = null) : IOrderedSource<ResultRow>, IPendingWhereSource
    {
        private RowId? _lastScanned;
        private int _candidatePos;
        private int _emittedCount;
        private int _pendingIndex = -1;
        private SqlFailure? _pendingFailure;

        public bool HasPausedFailure => _pendingFailure is not null;

        public bool TryTakeFailureForIndex(int targetIndex, out SqlFailure? failure)
        {
            if (_pendingFailure is { } f && targetIndex >= _pendingIndex)
            {
                failure = f;
                _pendingFailure = null;
                _pendingIndex = -1;
                return true;
            }
            failure = null;
            return false;
        }

        public bool TryTakeFailureForAny(out SqlFailure? failure)
        {
            if (_pendingFailure is { } f)
            {
                failure = f;
                _pendingFailure = null;
                _pendingIndex = -1;
                return true;
            }
            failure = null;
            return false;
        }

        public ResultRow? Next(ResultRow? after)
        {
            if (_pendingFailure is not null)
            {
                return null;
            }
            RowReader reader = owner._readers[0]!;
            BoundExpression? where = owner._plan.Where;
            if (candidates is not null)
            {
                while (_candidatePos < candidates.Length)
                {
                    RowId r = candidates[_candidatePos++];
                    reader.Position(r);
                    if (where is null)
                    {
                        _emittedCount++;
                        return new ResultRow(r, -1, -1);
                    }
                    switch (TestWhereRaw(reader, where, owner, out ExpressionFailure? candFail))
                    {
                        case RowTest.Match:
                            _emittedCount++;
                            return new ResultRow(r, -1, -1);
                        case RowTest.Failed:
                            if (owner._skipDeletedRows && !candFail!.IsNotModelled && candFail.Number == 3167)
                            {
                                continue;
                            }
                            SqlFailure fail = owner._isSubquery || owner._plan.IsDomainAggregate || where.LastFailureWasSubqueryOrDomain
                                ? SqlFailure.Of(candFail!, SqlPhase.Open, owner._plan.Source, 0, owner._plan.Source.Length)
                                : SqlFailure.Of(candFail!, SqlPhase.Fetch, owner._plan.Source, 0, owner._plan.Source.Length);
                            _pendingFailure = fail;
                            _pendingIndex = _emittedCount;
                            return null;
                    }
                }
                return null;
            }
            RowId? cursor = _lastScanned ?? after?.Root;
            for (RowId? root = reader.Scan.Next(cursor); root is { } r; root = reader.Scan.Next(r))
            {
                _lastScanned = r;
                reader.Position(r);
                if (where is null)
                {
                    _emittedCount++;
                    return new ResultRow(r, -1, -1);
                }
                switch (TestWhereRaw(reader, where, owner, out ExpressionFailure? scanFail))
                {
                    case RowTest.Match:
                        _emittedCount++;
                        return new ResultRow(r, -1, -1);
                    case RowTest.Failed:
                        if (owner._skipDeletedRows && !scanFail!.IsNotModelled && scanFail.Number == 3167)
                        {
                            continue;
                        }
                        SqlFailure fail = owner._isSubquery || owner._plan.IsDomainAggregate || where.LastFailureWasSubqueryOrDomain
                            ? SqlFailure.Of(scanFail!, SqlPhase.Open, owner._plan.Source, 0, owner._plan.Source.Length)
                            : SqlFailure.Of(scanFail!, SqlPhase.Fetch, owner._plan.Source, 0, owner._plan.Source.Length);
                        _pendingFailure = fail;
                        _pendingIndex = _emittedCount;
                        return null;
                }
            }
            if (reader.Scan.LastFailure is { } storage)
            {
                owner.RecordFetchFailure(SqlFailure.Open(SqlPhase.Fetch, "NotModelled.Storage", storage.Predicate));
            }
            return null;
        }

        public ResultRow? Previous(ResultRow? before) => null;
    }

    /// <summary>The streamed rows of an unordered single-table dynaset walked through an index (with optional WHERE).</summary>
    private sealed class FilteredIndexScan(SelectCursor owner, IndexNavigator navigator) : IOrderedSource<ResultRow>, IPendingWhereSource
    {
        private IndexPosition? _last;
        private int _emittedCount;
        private int _pendingIndex = -1;
        private SqlFailure? _pendingFailure;

        public bool HasPausedFailure => _pendingFailure is not null;

        public bool TryTakeFailureForIndex(int targetIndex, out SqlFailure? failure)
        {
            if (_pendingFailure is { } f && targetIndex >= _pendingIndex)
            {
                failure = f;
                _pendingFailure = null;
                _pendingIndex = -1;
                return true;
            }
            failure = null;
            return false;
        }

        public bool TryTakeFailureForAny(out SqlFailure? failure)
        {
            if (_pendingFailure is { } f)
            {
                failure = f;
                _pendingFailure = null;
                _pendingIndex = -1;
                return true;
            }
            failure = null;
            return false;
        }

        public ResultRow? Next(ResultRow? after)
        {
            if (_pendingFailure is not null)
            {
                return null;
            }
            RowReader reader = owner._readers[0]!;
            BoundExpression? where = owner._plan.Where;
            IndexPosition? pos = _last is { } prev ? navigator.Next(prev) : navigator.First();
            for (; pos is { } p; pos = navigator.Next(p))
            {
                _last = p;
                reader.Position(p.Row);
                if (where is null)
                {
                    _emittedCount++;
                    return new ResultRow(p.Row, -1, -1);
                }
                switch (TestWhereRaw(reader, where, owner, out ExpressionFailure? ixFail))
                {
                    case RowTest.Match:
                        _emittedCount++;
                        return new ResultRow(p.Row, -1, -1);
                    case RowTest.Failed:
                        if (owner._skipDeletedRows && !ixFail!.IsNotModelled && ixFail.Number == 3167)
                        {
                            continue;
                        }
                        SqlFailure fail = owner._isSubquery || owner._plan.IsDomainAggregate || where.LastFailureWasSubqueryOrDomain
                            ? SqlFailure.Of(ixFail!, SqlPhase.Open, owner._plan.Source, 0, owner._plan.Source.Length)
                            : SqlFailure.Of(ixFail!, SqlPhase.Fetch, owner._plan.Source, 0, owner._plan.Source.Length);
                        _pendingFailure = fail;
                        _pendingIndex = _emittedCount;
                        return null;
                }
            }
            if (navigator.LastFailure is { } storage)
            {
                owner.RecordFetchFailure(SqlFailure.Open(SqlPhase.Fetch, "NotModelled.Storage", storage.Predicate));
            }
            return null;
        }

        public ResultRow? Previous(ResultRow? before) => null;
    }

    /// <summary>A result computed at open, in its order.</summary>
    private sealed class ListSource(List<ResultRow> rows) : IOrderedSource<ResultRow>
    {
        public ResultRow? Next(ResultRow? after)
        {
            int next = after is { } a ? a.Index + 1 : 0;
            return next < rows.Count ? rows[next] : null;
        }

        public ResultRow? Previous(ResultRow? before)
        {
            int previous = before is { } b ? b.Index - 1 : rows.Count - 1;
            return previous >= 0 && previous < rows.Count ? rows[previous] : null;
        }
    }

    internal static bool AreVariantsSame(in NativeVariant a, in NativeVariant b) => Preparer.Same(a, b);

    /// <summary>The work of an open (II-11 §§11–14), as a small object whose failures release what it copied.</summary>
    private sealed class Preparer(
        BoundSelect plan,
        RowReader?[] readers,
        ResultKind kind,
        NativeVariant[] parameters,
        ISqlDatabase database,
        bool[]? observableColumns,
        NativeVariant[] outerValues,
        bool isSubquery,
        bool derived,
        SqlExecutionOptions? executionOptions = null,
        bool elideOrderBy = false,
        bool isDerivedTable = false,
        bool forceEmptyRows = false,
        int? derivedRowLimit = null,
        bool forInsertSelect = false,
        bool skipDeletedRows = false,
        bool trackUnordered = false,
        PhysicalPlan? cachedPhysicalPlan = null,
        PhysicalPlan? liveFamily1Plan = null,
        bool useLiveCoveringScan = false,
        bool queryTextRoundTrip = true,
        CancellationToken cancellationToken = default) : IExpressionRow
    {
        // C-4: When OnDemandSpillOnly is true, small resident queries stay on the ACE-exact resident paths
        // (preserving ExactAceQuicksortIfResident / RecordedAceQuicksortRepresentative) and only enter spill
        // operators when estimated operator state actually exceeds Budget.OrdinaryLimitBytes.
        private bool UseSpill => executionOptions is not null
            && !executionOptions.OnDemandSpillOnly
            && (executionOptions.Budget is not null || executionOptions.TempStore is not null);

        private bool ShouldSpillForEstimatedBytes(long estimatedBytes) =>
            UseSpill
            || (executionOptions is { OnDemandSpillOnly: true, Budget: { } budget } && estimatedBytes > budget.OrdinaryLimitBytes);

        private SqlExecutionBudget GetSpillBudget() => executionOptions?.Budget ?? new SqlExecutionBudget(long.MaxValue / 4);
        private bool _spilledTopAlreadyCut;
        private bool _topExpandedTies;
        private bool _spilledAllOrderKeysEqual;
        private Dictionary<int, SqlFailure>? _unionRowMoveFailures;
        private readonly List<NativeVariant> _slots = [];
        private readonly List<NativeVariant> _derivedSlots = [];
        private readonly List<NativeVariant[]>?[]? _joinedDerived = plan.Sources.Count > 1 && plan.Sources.Any(static s => s.Subquery is not null) ? new List<NativeVariant[]>[plan.Sources.Count] : null;
        private readonly bool[]? _joinedDerivedOrdered = plan.Sources.Count > 1 && plan.Sources.Any(static s => s.Subquery is not null) ? new bool[plan.Sources.Count] : null;
        private readonly long[]? _joinedDerivedRow = plan.Sources.Count > 1 && plan.Sources.Any(static s => s.Subquery is not null) ? CreateNegOneArray(plan.Sources.Count) : null;
        private readonly List<NativeVariant> _complexSlots = [];
        private readonly List<NativeVariant> _keys = [];
        private readonly List<RowId?> _tuples = [];
        private readonly bool[] _nullExtended = new bool[readers.Length];
        private readonly List<(int Start, int Count, string Reason)> _runs = [];
        private NativeVariant[] _constants = [];
        private bool[] _constantIsGuid = [];
        private NativeVariant[]? _subqueryCells;
        private bool[]? _cachedValid;
        private Dictionary<int, NativeVariant[]>? _sortedCachedColumns;
        private Dictionary<int, bool[]>? _sortedCachedValid;
        private IReadOnlyList<ResultColumn> _columns = plan.ColumnList;
        private NativeVariant[]? _pivotCells;
        private int _rowHeadingCount;
        private int _pivotWidth;
        private int?[] _types = [];
        private string?[] _open = [];
        private SqlFailure?[] _reads = [];
        private int _slotWidth;
        private int _derivedWidth;
        private bool _derivedTableUnordered;
        private int _complexWidth = plan.ComplexExpansionList.Count;
        private NativeVariant[]? _probeComplex;
        private int _group = -1;
        private int _derivedRow = -1;
        private bool _joinOrderIdentified;
        private bool _isRecordedSelfTextLtJoin;
        private int _twoTableOuterSlot = -1;
        private bool _recordedOrderedTwoTableInnerLongJoin;
        private bool _recordedOrderedTwoTableInnerJoin;
        private int _distinctRowSource = -1;
        private bool _executedIndexSeek;
        private string? _executedIndexSeekTable;
        private bool _executedCoveringIndexScan;
        private bool _executedIndexOnlyExtrema;
        private bool _executedFamily1Pipeline;
        private bool _executedGraceHashJoin;
        private bool _executedSpill;
        private PlanOperatorKind? _spilledOperatorKind;
        private long _spillTempWriteBytes;
        private long _spillTempReadBytes;
        private long _spillRunPartitionCount;
        private long _spillPeakOwnerBytes;
        private TextCollation? Collation => plan.Context.DatabaseOrder;

        IRecordCursor? IExpressionRow.Source(int source) => _nullExtended[source] ? null : readers[source];

        private static long[] CreateNegOneArray(int length)
        {
            long[] arr = new long[length];
            Array.Fill(arr, -1L);
            return arr;
        }

        NativeVariant IExpressionRow.Slot(int slot)
        {
            if (slot >= BoundSelect.ParameterSlot0)
            {
                return parameters[slot - BoundSelect.ParameterSlot0];
            }
            if (slot >= BoundSelect.ComplexSlot0)
            {
                int complexIdx = slot - BoundSelect.ComplexSlot0;
                return _probeComplex is not null ? _probeComplex[complexIdx] : _complexSlots[(_derivedRow * _complexWidth) + complexIdx];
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
            return slot >= BoundSelect.OuterSlot0 ? outerValues[slot - BoundSelect.OuterSlot0] : _slots[(_group * _slotWidth) + slot];
        }

        private SubqueryExecutionCache? _subqueryCache;

        private void ClearSubqueryCache()
        {
            _subqueryCache?.Dispose();
            _subqueryCache = null;
        }

        private static SubqueryExecutionCache CreateSubqueryCache(SqlExecutionOptions? parentOptions, CancellationToken ct) =>
            new()
            {
                ExecutionOptions = parentOptions is null
                    ? null
                    : new SqlExecutionOptions
                    {
                        Budget = parentOptions.Budget,
                        TempStore = parentOptions.TempStore,
                        OnDemandSpillOnly = parentOptions.OnDemandSpillOnly,
                        HashSeed = parentOptions.HashSeed,
                        ChunkThresholdBytes = parentOptions.ChunkThresholdBytes,
                        MaxRecordFrameBytes = parentOptions.MaxRecordFrameBytes,
                        MaxDirectoryEntries = parentOptions.MaxDirectoryEntries,
                        MaxRunBufferBytes = parentOptions.MaxRunBufferBytes,
                        MaxMergeFanIn = parentOptions.MaxMergeFanIn,
                        MaxHashRepartitionDepth = parentOptions.MaxHashRepartitionDepth,
                        PlanTracker = null,
                        PlanCache = parentOptions.PlanCache,
                    },
                CancellationToken = ct,
            };

        bool IExpressionRow.EvaluateSubquery(int subqueryId, in NativeVariant leftOperand, out NativeVariant result, out ExpressionFailure? failure)
        {
            BoundSubquery sub = plan.Subqueries[subqueryId];
            _subqueryCache ??= CreateSubqueryCache(executionOptions, cancellationToken);
            return SelectCursor.EvaluateSubquery(sub, this, parameters, database, leftOperand, out result, out failure, _subqueryCache);
        }

        bool IExpressionRow.EvaluateDomain(DomainFunction function, ReadOnlySpan<NativeVariant> args, int site, out NativeVariant result, out ExpressionFailure? failure) =>
            DomainEvaluator.Evaluate(database, function, args, site, out result, out failure, plan.HostContext, plan.Ansi92Like);

        bool IExpressionRow.EvaluateDomain(DomainFunction function, ReadOnlySpan<NativeVariant> args, int site, out NativeVariant result, out bool isExtendedDateTime, out ExpressionFailure? failure) =>
            DomainEvaluator.Evaluate(database, function, args, site, out result, out isExtendedDateTime, out failure, plan.HostContext, plan.Ansi92Like);

        public void Release()
        {
            ClearSlots(_slots);
            ClearSlots(_derivedSlots);
            ClearJoinedDerived(_joinedDerived);
            ClearSlots(_complexSlots);
            ClearSlots(_keys);
            for (int i = 0; i < _constants.Length; i++)
            {
                SelectValues.Clear(ref _constants[i]);
            }
            if (_subqueryCells is not null)
            {
                for (int i = 0; i < _subqueryCells.Length; i++)
                {
                    SelectValues.Clear(ref _subqueryCells[i]);
                }
            }
            ClearSortedColumnCache();
            ClearSubqueryCache();
            if (_pivotCells is not null)
            {
                for (int i = 0; i < _pivotCells.Length; i++)
                {
                    SelectValues.Clear(ref _pivotCells[i]);
                }
            }
        }

        private SqlFailure At(ExpressionFailure f)
        {
            if (_subqueryCache?.StructuredFailure is { } structured)
            {
                _subqueryCache.StructuredFailure = null;
                return structured;
            }
            return SqlFailure.Of(f, SqlPhase.Open, plan.Source, 0, plan.Source.Length);
        }

        private static NativeVariant Copy(in NativeVariant v) => SelectValues.Copy(v);

        private static bool IsVolatileOrExternalColumn(ResultColumn col) =>
            col.Program.UsesSubqueries
            || col.Program.BoundHostFunctions.Count > 0
            || col.Program.UsesDomainFunctions
            || (col.Root is not null && CallsVolatileFunction(col.Root));

        private static bool CallsVolatileFunction(SyntaxNode root) =>
            BoundSelect.Walk(root).Any(static n =>
                n.Kind == SyntaxKind.Call
                && n.Text is not null
                && n.Text.Equals("Rnd", StringComparison.OrdinalIgnoreCase));

        private void ClearSortedColumnCache()
        {
            if (_sortedCachedColumns is not null)
            {
                foreach (NativeVariant[] vals in _sortedCachedColumns.Values)
                {
                    for (int i = 0; i < vals.Length; i++)
                    {
                        SelectValues.Clear(ref vals[i]);
                    }
                }
                _sortedCachedColumns = null;
                _sortedCachedValid = null;
            }
        }

        private bool TryProjectSortedColumnValue(ResultColumn col, int column, in NativeVariant raw, bool valueIsExtendedDateTime, out NativeVariant owned)
        {
            owned = default;
            if (IsBarePrecision38DecimalRead(col, raw))
            {
                return false;
            }
            if (col.Origin == ColumnOrigin.Expression)
            {
                if (TryProjectValue(raw, _types[column], plan.Context, SqlPhase.Read, out NativeVariant projected, out SqlFailure? projFailure, valueIsExtendedDateTime, col.IsExtendedDateTimeIIf, allowDomainExtendedDateTimeText: col.IsDomainFunctionCall))
                {
                    owned = projected;
                    return true;
                }
                if (projFailure is not null)
                {
                    return false;
                }
            }
            else if (col.Origin == ColumnOrigin.Parameter && TryProjectParameterValue(raw, _types[column], out NativeVariant paramProjected))
            {
                owned = paramProjected;
                return true;
            }
            owned = Copy(raw);
            return true;
        }

        private static void ClearSortCaches(
            Dictionary<int, NativeVariant[]>? rawCache,
            Dictionary<int, NativeVariant[]>? projectedCache)
        {
            if (rawCache is not null)
            {
                foreach (NativeVariant[] vals in rawCache.Values)
                {
                    for (int i = 0; i < vals.Length; i++)
                    {
                        SelectValues.Clear(ref vals[i]);
                    }
                }
            }
            if (projectedCache is not null)
            {
                foreach (NativeVariant[] vals in projectedCache.Values)
                {
                    for (int i = 0; i < vals.Length; i++)
                    {
                        SelectValues.Clear(ref vals[i]);
                    }
                }
            }
        }

        private void SaveSortedColumnCache(
            int[] order,
            Dictionary<int, NativeVariant[]>? rawCache,
            Dictionary<int, NativeVariant[]>? projectedCache,
            Dictionary<int, bool[]>? projectedValid)
        {
            if (rawCache is not null)
            {
                foreach (NativeVariant[] vals in rawCache.Values)
                {
                    for (int i = 0; i < vals.Length; i++)
                    {
                        SelectValues.Clear(ref vals[i]);
                    }
                }
            }
            ClearSortedColumnCache();
            if (projectedCache is null || projectedValid is null)
            {
                return;
            }
            _sortedCachedColumns = new Dictionary<int, NativeVariant[]>(projectedCache.Count);
            _sortedCachedValid = new Dictionary<int, bool[]>(projectedCache.Count);
            foreach ((int oc, NativeVariant[] srcVals) in projectedCache)
            {
                bool[] srcValid = projectedValid[oc];
                var orderedVals = new NativeVariant[order.Length];
                var orderedValid = new bool[order.Length];
                for (int i = 0; i < order.Length; i++)
                {
                    int orig = order[i];
                    if (srcValid[orig])
                    {
                        orderedVals[i] = srcVals[orig];
                        srcVals[orig] = default;
                        orderedValid[i] = true;
                    }
                }
                for (int i = 0; i < srcVals.Length; i++)
                {
                    SelectValues.Clear(ref srcVals[i]);
                }
                _sortedCachedColumns[oc] = orderedVals;
                _sortedCachedValid[oc] = orderedValid;
            }
        }

        /// <summary>
        /// Evaluates a row-dependent column and applies the same static DAO Field.Type projection as <see cref="Read"/>,
        /// returning an owned <see cref="NativeVariant"/> that the caller must release via <see cref="SelectValues.Clear"/>.
        /// </summary>
        private bool EvaluateProjected(int column, SqlPhase phase, out NativeVariant owned, out SqlFailure? failure)
        {
            owned = default;
            failure = null;
            ResultColumn col = plan.ColumnList[column];
            if (!TryEvaluateColumn(col, this, plan.Context, phase, plan.Source, out NativeVariant rawValue, out _, out bool rawIsExtDt, out failure))
            {
                return false;
            }
            if (IsBarePrecision38DecimalRead(col, rawValue))
            {
                // Keep non-Null bare Precision-38 reads at NotModelled.FieldType across DISTINCT/GROUP BY/subqueries/Ambiguous too.
                failure = SqlFailure.Open(
                    phase,
                    "NotModelled.FieldType",
                    $"reading bare Decimal column '{col.SourceColumn!.Column.Name}' of precision {col.SourceColumn.Column.NumericPrecision} > 28");
                return false;
            }
            if (col.Origin == ColumnOrigin.Expression)
            {
                if (TryProjectValue(rawValue, _types[column], plan.Context, phase, out NativeVariant projected, out failure, rawIsExtDt, col.IsExtendedDateTimeIIf))
                {
                    owned = projected;
                    return true;
                }
                if (failure is not null)
                {
                    return false;
                }
            }
            else if (col.Origin == ColumnOrigin.Parameter && TryProjectParameterValue(rawValue, _types[column], out NativeVariant paramProjected))
            {
                owned = paramProjected;
                return true;
            }
            owned = Copy(rawValue);
            return true;
        }

        public Prepared? Run(out SqlFailure? failure)
        {
            try
            {
                return RunCore(out failure);
            }
            finally
            {
                ClearSubqueryCache();
            }
        }

        private Prepared? RunCore(out SqlFailure? failure)
        {
            if (kind != ResultKind.Snapshot
                && plan.Subqueries.Any(static s => s.Kind == SubqueryKind.Exists && s.OuterBindings.Count > 0 && s.Plan.Top is not null))
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.CorrelatedExistsTop", $"correlated EXISTS with TOP on cursor kind {kind} (only Snapshot is recorded in r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb)");
                return null;
            }
            if (plan.Predicate == SelectPredicate.DistinctRow && !IsDistinctRowSupported(out _distinctRowSource))
            {
                // qualified.md R-SQL-3 SQL-DR-01..05: single-table, single saved/derived query (ungrouped or grouped,
                // evidence/r-q79-ready-gate/derived-table-aggregates-truth-table 64115f5026.a1 calls 25, 29), and
                // ungrouped base-table joins with 0, 1, or all contributing base sources are modelled (r-sql-2-3/dr-*);
                // grouped base-table or joined DISTINCTROW, joined derived tables, and multi-source proper subsets stay
                // refused at cursor open.
                failure = SqlFailure.Open(SqlPhase.Bind, "NotModelled.DistinctRow", "DISTINCTROW over grouped base-table or joined queries, joined derived tables, or multi-source proper subsets (R-SQL-3 SQL-DR)");
                return null;
            }
            int n = plan.ColumnList.Count;
            _constants = new NativeVariant[n];
            _constantIsGuid = new bool[n];
            _types = new int?[n];
            _open = new string?[n];
            _reads = new SqlFailure?[n];
            bool hasSubquery = plan.Sources.Count == 1 && plan.Sources[0].Subquery is not null;
            for (int i = 0; i < n; i++)
            {
                ResultColumn c = plan.ColumnList[i];
                _types[i] = c.FieldType;
                _open[i] = c.TypeOpen;
                // r-expr-1/b-numeric-text-compare (pn = pt fails 3464 at open), r-expr-1/b-fixed-point-fidelity (pc +
                // CCur(0.0001) overflows at open): a column over parameters and no field is computed once at open. In a
                // plain SELECT over base tables the only slots are the parameters.
                if (c.ConditionalPlan is not null)
                {
                    continue;
                }
                bool parametersOnly = !c.Program.IsConstant
                    && c.Program.Fields.Count == 0
                    && !c.Program.UsesSubqueries
                    && outerValues.Length == 0
                    && !plan.Grouped
                    && !plan.IsUnion
                    && !hasSubquery
                    && !c.Program.UsesSlotInRange(0, BoundSelect.ParameterSlot0);
                if (!c.Program.IsConstant && !parametersOnly)
                {
                    continue;
                }
                if (!c.Program.Evaluate(this))
                {
                    ExpressionFailure f = c.Program.LastFailure!;
                    if (f.IsNotModelled)
                    {
                        failure = At(f);
                        return null;
                    }
                    if (!c.FoldsAtOpen && !parametersOnly)
                    {
                        // EXPR-STAGE: operators over literals alone are evaluated at the read (1/0, 1\0, 0/0, 'q'+7), so
                        // the failure is the read's; the read evaluates the column again.
                        continue;
                    }
                    if (Fold(c, out _reads[i]) is { } folded)
                    {
                        failure = folded;
                        return null;
                    }
                    if (_reads[i] is not null)
                    {
                        continue;
                    }
                }
                if (c.Origin == ColumnOrigin.Expression && !(plan.SuppressUnboundExpressionProjection && c.TypeRule != ColumnTypeRule.Bound))
                {
                    if (TryProjectValue(c.Program.Value, _types[i], plan.Context, SqlPhase.Read, out NativeVariant projected, out SqlFailure? projFailure, c.Program.ValueIsExtendedDateTime, allowDomainExtendedDateTimeText: c.IsDomainFunctionCall && plan.Predicate != SelectPredicate.Distinct && !plan.IsUnion))
                    {
                        _constants[i] = projected;
                    }
                    else if (projFailure is not null)
                    {
                        _reads[i] = projFailure;
                        continue;
                    }
                    else
                    {
                        _constants[i] = Copy(c.Program.Value);
                        _constantIsGuid[i] = c.Program.ValueIsGuid;
                    }
                }
                else if (c.Origin == ColumnOrigin.Parameter && TryProjectParameterValue(c.Program.Value, _types[i], out NativeVariant paramProjected))
                {
                    _constants[i] = paramProjected;
                }
                else
                {
                    _constants[i] = Copy(c.Program.Value);
                    _constantIsGuid[i] = c.Program.ValueIsGuid;
                }
                if (c.TypeRule == ColumnTypeRule.NullAtOpen && (_constants[i].Vt == (ushort)VarType.Null || c.NonNullType is not null))
                {
                    // qualified.md "the DAO Field.Type of a projected column": a Null-literal operator whose value is Null is
                    // 9; otherwise its operator's type where recorded (1 <> Null and False And Null are 3, 7 & Null is 10).
                    _types[i] = _constants[i].Vt == (ushort)VarType.Null ? 9 : c.NonNullType;
                    _open[i] = null;
                }
                else if (c.TypeRule == ColumnTypeRule.DoubleAtOpen && _constants[i].Vt == (ushort)VarType.R8)
                {
                    // evidence/r-expr-1/c-date-payloads (bd3dea3b00.a1 #180[0].1[2].1): [ua] - [ub] evaluated to VT_R8 is 7 (Double).
                    _types[i] = 7;
                    _open[i] = null;
                }
                else if (c.Origin == ColumnOrigin.Parameter
                    && _types[i] is null
                    && c.Program.BareSlot is int paramSlot
                    && paramSlot >= BoundSelect.ParameterSlot0
                    && !plan.Parameters[paramSlot - BoundSelect.ParameterSlot0].Declared)
                {
                    // evidence/r-expr-1/a-parameter-inputs (d375f6c653.a1 #160..#256): an undeclared bare parameter
                    // projected at open has Field.Type = 0 when Null (VT_NULL / VT_EMPTY / Missing / "") and 10 when VT_BSTR.
                    // Declared Value parameters keep FieldType = null / NotModelled.ParameterFieldType.
                    if (_constants[i].Vt == (ushort)VarType.Null)
                    {
                        _types[i] = 0;
                        _open[i] = null;
                    }
                    else if (_constants[i].Vt == (ushort)VarType.Bstr)
                    {
                        _types[i] = 10;
                        _open[i] = null;
                    }
                }
            }
            if (plan.ShadowedAlias is { } shadowedAlias)
            {
                failure = SqlFailure.Open(SqlPhase.Bind, "NotModelled.AliasShadowsColumn", $"alias '{shadowedAlias}' is also a field name and is referenced in the statement");
                return null;
            }
            failure = null;
            bool hasSelectSubquery = false;
            for (int i = 0; i < n; i++)
            {
                if (plan.ColumnList[i].Program.UsesSubqueries && _constants[i].Vt == (ushort)VarType.Empty)
                {
                    hasSelectSubquery = true;
                    break;
                }
            }
            bool hasOrder = !elideOrderBy && plan.Order.Count > 0;
            bool streams = !forceEmptyRows
                && !plan.IsUnion
                && !hasSubquery
                && plan.Sources.Count > 0
                && plan.Subqueries.Count == 0
                && !hasSelectSubquery
                && plan.Tree is null
                && !plan.Grouped
                && !hasOrder
                && plan.Predicate != SelectPredicate.Distinct
                && plan.Top is null
                && plan.ComplexExpansionList.Count == 0;
            List<ResultRow>? rows = null;
            IndexNavigator? streamIndex = null;
            RowId[]? streamCandidates = null;
            IPhysicalOperator? streamOperator = null;
            PhysicalExecutionContext? streamOperatorContext = null;
            bool streamMaterializesValues = false;
            Ambiguity? ambiguity = null;

            // Wave R5 Route 1B: Live zero-OpenRows CoveringIndexScanOp (+ ProjectOp) for eligible single-table Snapshot/ForwardOnly queries!
            bool handledByLiveCovering = false;
            if (useLiveCoveringScan && liveFamily1Plan is not null)
            {
                if (TryOpenLiveFamily1Operator(
                    liveFamily1Plan,
                    includeProjectOp: true,
                    out IPhysicalOperator? covOp,
                    out PhysicalExecutionContext? covCtx,
                    out Family1PipelineInfo covInfo,
                    out failure))
                {
                    streamOperator = covOp;
                    streamOperatorContext = covCtx;
                    streamMaterializesValues = covInfo.MaterializesOutputRows;
                    _executedCoveringIndexScan = covInfo.UsesCoveringIndexScan;
                    _executedFamily1Pipeline = true;
                    if (covInfo.UsesIndexSeek)
                    {
                        _executedIndexSeek = true;
                        _executedIndexSeekTable = covInfo.SourceTableName;
                    }
                    handledByLiveCovering = true;
                }
                else if (failure is not null)
                {
                    return null;
                }
                else
                {
                    // Fallback: lazily open base RowReader if covering scan couldn't bind at Open.
                    if (!EnsureBaseReaderOpen(0, out failure))
                    {
                        return null;
                    }
                }
            }

            if (handledByLiveCovering)
            {
                // Incremental OperatorRowSource pulls scalar PullNext into OccurrenceStore;
                // CompleteAtOpen (e.g. Snapshot with ORDER BY) will drain via _store.ProduceAll().
            }
            else if (!streams)
            {
                rows = forceEmptyRows ? [] : plan.IsUnion ? Union(out failure) : plan.IsCrosstab ? CrosstabMaterialize(out failure) : Materialize(out failure);
                if (rows is null)
                {
                    return null;
                }
                for (int i = 0; i < rows.Count; i++)
                {
                    rows[i] = rows[i] with { Index = i };
                }
                if (_sortedCachedColumns is not null)
                {
                    if (rows.Count > 0)
                    {
                        _subqueryCells ??= new NativeVariant[rows.Count * n];
                        _cachedValid ??= new bool[rows.Count * n];
                        foreach ((int oc, NativeVariant[] vals) in _sortedCachedColumns)
                        {
                            bool[] validArr = _sortedCachedValid![oc];
                            int take = Math.Min(rows.Count, vals.Length);
                            for (int r = 0; r < take; r++)
                            {
                                if (validArr[r])
                                {
                                    int cellIdx = (r * n) + oc;
                                    _subqueryCells[cellIdx] = vals[r];
                                    vals[r] = default;
                                    _cachedValid[cellIdx] = true;
                                }
                            }
                            for (int r = take; r < vals.Length; r++)
                            {
                                SelectValues.Clear(ref vals[r]);
                            }
                        }
                    }
                    else
                    {
                        ClearSortedColumnCache();
                    }
                    _sortedCachedColumns = null;
                    _sortedCachedValid = null;
                }
                // r-q53-conv-abspos-subq-loc/subq-scalar-corr-dao-*, r-sql-1/sub-scalar:
                // evaluate SELECT-list subqueries at Open so multi-row scalar 3354 fails OpenRecordset.
                if (hasSelectSubquery && rows.Count > 0)
                {
                    _subqueryCells ??= new NativeVariant[rows.Count * n];
                    _cachedValid ??= new bool[rows.Count * n];
                    for (int r = 0; r < rows.Count; r++)
                    {
                        Stand(rows[r]);
                        for (int c = 0; c < n; c++)
                        {
                            if (!plan.ColumnList[c].Program.UsesSubqueries || _constants[c].Vt != (ushort)VarType.Empty)
                            {
                                continue;
                            }
                            int cellIdx = (r * n) + c;
                            if (_cachedValid[cellIdx])
                            {
                                continue;
                            }
                            if (!EvaluateProjected(c, SqlPhase.Open, out NativeVariant cell, out failure))
                            {
                                return null;
                            }
                            _subqueryCells[cellIdx] = cell;
                            _cachedValid[cellIdx] = true;
                        }
                    }
                }
                // Book v1.3 RC-66 (SemanticContract): top-level cursors never refuse NotModelled.RowOrder, so only
                // compute Ambiguous when an internal derived-table or UNION-arm caller explicitly tracks `unordered`
                // (avoids eager O(R*C) Open-time evaluation and double volatile/UDF calls on top-level queries).
                if (trackUnordered)
                {
                    ambiguity = Ambiguous(rows, out failure);
                    if (failure is not null)
                    {
                        return null;
                    }
                }
            }
            else if (kind == ResultKind.Dynaset)
            {
                if (!SelectSingleDynaset(out streamIndex, out streamCandidates, out rows, out failure))
                {
                    return null;
                }
            }
            else if (kind is ResultKind.Snapshot or ResultKind.ForwardOnly && !derived)
            {
                bool handledByFloatOrLegacySeek = false;
                if (plan.Where is not null && TryFloatIndexRangeRows(out List<ResultRow>? floatRows, out failure))
                {
                    _executedIndexSeek = true;
                    _executedIndexSeekTable = plan.Sources[0].TableName;
                    if (floatRows is not null && !hasOrder)
                    {
                        floatRows.Sort(static (a, b) => a.Root.Page != b.Root.Page ? a.Root.Page.CompareTo(b.Root.Page) : a.Root.Row.CompareTo(b.Root.Row));
                        for (int i = 0; i < floatRows.Count; i++)
                        {
                            floatRows[i] = floatRows[i] with { Index = i };
                        }
                    }
                    rows = floatRows;
                    handledByFloatOrLegacySeek = true;
                }
                else if (failure is not null)
                {
                    return null;
                }

                // Wave R5 Route 1C: Live Family 1 IPhysicalOperator pipeline (IndexSeekOp / MultiIndexSeekOp / TableScanOp + FilterOp)!
                // Keep lazy per-column projection on Read() to preserve ACE EXPR-STAGE error timing.
                if (!handledByFloatOrLegacySeek
                    && liveFamily1Plan is not null
                    && CanRunLiveStreamingFamily1(liveFamily1Plan.Root, allowTableScan: false)
                    && TryOpenLiveFamily1Operator(
                        liveFamily1Plan,
                        includeProjectOp: false,
                        out IPhysicalOperator? f1Op,
                        out PhysicalExecutionContext? f1Ctx,
                        out Family1PipelineInfo f1Info,
                        out failure))
                {
                    streamOperator = f1Op;
                    streamOperatorContext = f1Ctx;
                    streamMaterializesValues = false;
                    _executedFamily1Pipeline = true;
                    if (f1Info.UsesIndexSeek)
                    {
                        _executedIndexSeek = true;
                        _executedIndexSeekTable = f1Info.SourceTableName;
                    }
                }
                else if (failure is not null)
                {
                    return null;
                }
                else if (!handledByFloatOrLegacySeek)
                {
                    if (plan.Where is not null)
                    {
                        if (CompositeIndexSeek.TryCollectCandidates(plan, database, parameters, requiredIndex: null, preserveIndexOrderIfPurePk: false, out streamCandidates, out _, out failure))
                        {
                            if (failure is not null)
                            {
                                return null;
                            }
                        }
                        else if (failure is not null)
                        {
                            return null;
                        }
                        else if (MultiIndexSeekOp.TryCollectMultiSeekCandidates(plan, database, parameters, out streamCandidates, out failure))
                        {
                            if (failure is not null)
                            {
                                return null;
                            }
                        }
                        else if (failure is not null)
                        {
                            return null;
                        }
                    }

                    // If no index seek matched, run live TableScanOp (+ FilterOp) via IPhysicalOperator!
                    if (streamCandidates is null
                        && liveFamily1Plan is not null
                        && CanRunLiveStreamingFamily1(liveFamily1Plan.Root, allowTableScan: true)
                        && TryOpenLiveFamily1Operator(
                            liveFamily1Plan,
                            includeProjectOp: false,
                            out IPhysicalOperator? scanOp,
                            out PhysicalExecutionContext? scanCtx,
                            out _,
                            out failure))
                    {
                        streamOperator = scanOp;
                        streamOperatorContext = scanCtx;
                        streamMaterializesValues = false;
                        _executedFamily1Pipeline = true;
                    }
                    else if (failure is not null)
                    {
                        return null;
                    }
                }
            }
            // Gate 4 B-2: ONLY streamCandidates (CompositeIndexSeek / MultiIndexSeekOp) is an actual index seek;
            // streamIndex alone is a full B-tree index scan and must NEVER be reported as ExecutedIndexSeek!
            if (streamCandidates is not null && plan.Sources.Count == 1 && plan.Sources[0].Subquery is null)
            {
                _executedIndexSeek = true;
                _executedIndexSeekTable = plan.Sources[0].TableName;
            }
            ClearSlots(_keys);
            ClearSubqueryCache();
            bool singleDynasetUsesIndex = kind == ResultKind.Dynaset && (streamIndex is not null || streamCandidates is not null);
            int initialCandidateCount = kind == ResultKind.Dynaset
                && !derived
                && plan.Where is not null
                && plan.Order.Count == 0
                && !plan.IsUnion
                && !plan.IsCrosstab
                && !plan.Grouped
                && plan.Top is null
                && plan.Tree is null
                && !hasSubquery
                && plan.Sources.Count == 1
                && plan.Predicate is SelectPredicate.All or SelectPredicate.DistinctRow
                && streamCandidates is { Length: > 0 }
                && HasUncoveredWhereConjunct(plan)
                ? streamCandidates.Length
                : 0;
            (PopulationMode popMode, string? popOpenName, string? popOpenDetail) = ClassifyPopulation(plan, kind, hasSubquery, singleDynasetUsesIndex);
            long openSchemaGeneration = plan.BoundSchemaGeneration > 0
                ? plan.BoundSchemaGeneration
                : database.SchemaGeneration;
            return new Prepared
            {
                Database = database,
                Columns = _columns,
                PivotCells = _pivotCells,
                RowHeadingCount = _rowHeadingCount,
                PivotWidth = _pivotWidth,
                Constants = _constants,
                ConstantIsGuid = _constantIsGuid,
                Types = _types,
                TypeOpen = _open,
                ReadFailures = _reads,
                Rows = rows,
                Slots = _slots,
                SlotWidth = _slotWidth,
                DerivedSlots = _derivedSlots,
                DerivedWidth = _derivedWidth,
                JoinedDerived = _joinedDerived,
                ComplexSlots = _complexSlots,
                ComplexWidth = _complexWidth,
                Tuples = _tuples,
                Parameters = parameters,
                OuterValues = outerValues,
                SubqueryCells = _subqueryCells,
                CachedValid = _cachedValid,
                IsSubquery = isSubquery,
                JoinOrderIdentified = _joinOrderIdentified,
                TwoTableOuterSlot = _twoTableOuterSlot,
                TopExpandedTies = _topExpandedTies,
                Ambiguity = ambiguity,
                PopulationMode = popMode,
                InitialCandidateCount = initialCandidateCount,
                PopulationOpenName = popOpenName,
                PopulationOpenDetail = popOpenDetail,
                StreamOperator = streamOperator,
                StreamOperatorContext = streamOperatorContext,
                StreamMaterializesValues = streamMaterializesValues,
                InstalledPhysicalPlan = cachedPhysicalPlan,
                StreamIndex = streamIndex,
                StreamCandidates = streamCandidates,
                UnionRowMoveFailures = _unionRowMoveFailures,
                ExecutionOptions = executionOptions,
                OpenSchemaGeneration = openSchemaGeneration,
                ExecutedIndexSeek = _executedIndexSeek,
                ExecutedIndexSeekTable = _executedIndexSeekTable,
                ExecutedCoveringIndexScan = _executedCoveringIndexScan,
                ExecutedIndexOnlyExtrema = _executedIndexOnlyExtrema,
                ExecutedFamily1Pipeline = _executedFamily1Pipeline,
                ExecutedGraceHashJoin = _executedGraceHashJoin,
                ExecutedSpill = _executedSpill,
                SpilledOperatorKind = _spilledOperatorKind,
                SpillTempWriteBytes = _spillTempWriteBytes,
                SpillTempReadBytes = _spillTempReadBytes,
                SpillRunPartitionCount = _spillRunPartitionCount,
                SpillPeakOwnerBytes = _spillPeakOwnerBytes,
            };
        }

        private bool EnsureBaseReaderOpen(int sourceIndex, out SqlFailure? failure)
        {
            failure = null;
            if (readers[sourceIndex] is not null)
            {
                return true;
            }
            RowReader? opened = database.OpenRows(plan.Sources[sourceIndex].Table, out string? storage);
            if (opened is null)
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", storage ?? "the table cannot be read");
                return false;
            }
            opened.QueryTextRoundTrip = queryTextRoundTrip;
            readers[sourceIndex] = opened;
            return true;
        }

        private bool CanRunLiveStreamingFamily1(PhysicalPlanNode root, bool allowTableScan)
        {
            if (!PhysicalPlanBuilder.IsFamily1PlanTree(root))
            {
                return false;
            }
            PhysicalPlanNode? leaf = FindLeafNode(root);
            if (leaf is null)
            {
                return false;
            }
            if (leaf.Kind is PhysicalOperatorKind.CoveringIndexScan or PhysicalOperatorKind.IndexOnlyExtrema)
            {
                return false;
            }
            TableDefinition table = plan.Sources[0].Table;
            if (leaf.Kind == PhysicalOperatorKind.IndexSeek)
            {
                if (leaf.PhysicalIndexNumber is not int idxNum
                    || idxNum < 0
                    || idxNum >= table.PhysicalIndexes.Count
                    || leaf.SeekBounds.IsDefaultOrEmpty)
                {
                    return false;
                }
                PhysicalIndex pi = table.PhysicalIndexes[idxNum];
                var probeCtx = new PhysicalExecutionContext(
                    database,
                    plan,
                    kind,
                    parameters,
                    executionOptions,
                    cancellationToken: cancellationToken)
                {
                    QueryTextRoundTrip = queryTextRoundTrip,
                    SkipDeletedRows = skipDeletedRows,
                    IsSubquery = isSubquery,
                    OuterValues = outerValues,
                };
                SargableBoundResolver.ResolvedSeekRange resolved = SargableBoundResolver.TryResolveRange(table, pi, leaf.SeekBounds, probeCtx);
                if (!resolved.Resolved)
                {
                    return false;
                }
                // Never short-circuit an AlwaysEmpty bound if WHERE contains a non-PureTotal conjunct (r-par-1)!
                if (resolved.AlwaysEmpty && leaf.Contract.Effect != EffectClass.PureTotal)
                {
                    return false;
                }
                return true;
            }
            if (leaf.Kind == PhysicalOperatorKind.MultiIndexSeek)
            {
                if (leaf.PhysicalIndexNumber is not int idxNum
                    || idxNum < 0
                    || idxNum >= table.PhysicalIndexes.Count
                    || leaf.SeekBounds.IsDefaultOrEmpty)
                {
                    return false;
                }
                PhysicalIndex pi = table.PhysicalIndexes[idxNum];
                var probeCtx = new PhysicalExecutionContext(
                    database,
                    plan,
                    kind,
                    parameters,
                    executionOptions,
                    cancellationToken: cancellationToken)
                {
                    QueryTextRoundTrip = queryTextRoundTrip,
                    SkipDeletedRows = skipDeletedRows,
                    IsSubquery = isSubquery,
                    OuterValues = outerValues,
                };
                return SargableBoundResolver.TryResolveMultiSeekKeys(table, pi, leaf.SeekBounds, probeCtx, out _);
            }
            if (leaf.Kind == PhysicalOperatorKind.TableScan)
            {
                return allowTableScan;
            }
            return false;
        }

        private bool TryOpenLiveFamily1Operator(
            PhysicalPlan physicalPlan,
            bool includeProjectOp,
            out IPhysicalOperator? op,
            out PhysicalExecutionContext? ctx,
            out Family1PipelineInfo info,
            out SqlFailure? failure)
        {
            op = null;
            ctx = null;
            info = default;
            failure = null;

            RowReader? shared = readers.Length > 0 ? readers[0] : null;
            if (!PhysicalPlanBuilder.TryBuildFamily1(
                physicalPlan.Root,
                plan,
                database,
                out IPhysicalOperator? built,
                out info,
                sharedReader: shared,
                effectiveFieldTypes: _types,
                includeProjectOp: includeProjectOp)
                || built is null)
            {
                return false;
            }

            ctx = new PhysicalExecutionContext(
                database,
                plan,
                kind,
                parameters,
                executionOptions,
                tracker: executionOptions?.PlanTracker,
                cancellationToken: cancellationToken)
            {
                QueryTextRoundTrip = queryTextRoundTrip,
                SkipDeletedRows = skipDeletedRows,
                IsSubquery = isSubquery,
                OuterValues = outerValues,
            };

            if (!built.Open(ctx, out failure))
            {
                built.Dispose();
                ctx = null;
                // When an index is unavailable (OpenIndex returned null without a storage failure) or a covering scan
                // cannot enforce all seek bounds cleanly (Gate 4 B-1), allow clean fallback to base-table scan + FilterOp
                // so honest QualifiedPhysicalSegmentReplaced is recorded (T-SQL-82) and unfiltered rows are never returned!
                if (failure is { IsNotModelled: true, Message: { } msg }
                    && (msg.Contains("unavailable", StringComparison.Ordinal)
                        || msg.Contains("CoveringIndexIneligible", StringComparison.Ordinal)
                        || msg.Contains("seek bounds could not be fully enforced", StringComparison.Ordinal)))
                {
                    failure = null;
                }
                return false;
            }

            op = built;
            return true;
        }

        /// <summary>
        /// Classify DAO SELECT population behavior into ACE 16's four general modes (CUR-POP;
        /// <c>evidence/r-q117-dao-count-and-positions/plain-accdb</c>, <c>summary-accdb</c>, <c>join-union-pivot-accdb</c>,
        /// <c>large-window-accdb</c>, <c>empty-table-accdb</c>, and their Jet 4 MDB counterparts):
        /// Mode 1 (Eager Full), Mode 2 (Chunked 500-Row Fill), Mode 3 (Row-by-Row Streaming),
        /// and Mode 4 (ForwardOnly / FROM-less scalar).
        /// </summary>
        private static (PopulationMode Mode, string? OpenName, string? OpenDetail) ClassifyPopulation(
            BoundSelect plan,
            ResultKind kind,
            bool hasDerivedTable,
            bool singleDynasetUsesIndex)
        {
            if (kind == ResultKind.ForwardOnly)
            {
                return (PopulationMode.ForwardOnlyLazy, null, null);
            }
            if (kind is not (ResultKind.Dynaset or ResultKind.Snapshot))
            {
                return (PopulationMode.Unrecorded, "NotModelled.QueryRecordCount.ResultKind", $"SELECT RecordCount on cursor kind {kind} is not recorded");
            }
            if (plan.IsCrosstab)
            {
                return (PopulationMode.LazyRowByRow, null, null);
            }
            if (plan.IsUnion)
            {
                // Top-level unordered UNION ALL streams row-by-row (incl. A UNION B UNION ALL C);
                // top-level deduplicating UNION (incl. A UNION ALL B UNION C) and any UNION [ALL] ... ORDER BY are eager full.
                bool topLevelUnionAll = plan.ArmAll.Count > 0 && plan.ArmAll[^1];
                return (topLevelUnionAll && plan.Order.Count == 0)
                    ? (PopulationMode.LazyRowByRow, null, null)
                    : (PopulationMode.CompleteAtOpen, null, null);
            }
            if (plan.Sources.Count == 0)
            {
                return (PopulationMode.NoFromScalar, null, null);
            }
            if (plan.Top is not null)
            {
                // All TOP / TOP PERCENT / DISTINCT TOP shapes (plain, ordered, grouped, joined, heap, tied) stream row-by-row.
                return (PopulationMode.LazyRowByRow, null, null);
            }
            if (plan.Grouped)
            {
                // Ungrouped aggregates (Keys.Count == 0) always produce <= 1 row (CompleteAtOpen);
                // GROUP BY without HAVING is eager full; GROUP BY ... HAVING streams row-by-row.
                return plan.Keys.Count > 0 && plan.Having is not null
                    ? (PopulationMode.LazyRowByRow, null, null)
                    : (PopulationMode.CompleteAtOpen, null, null);
            }
            if (plan.Tree is not null)
            {
                // Joins without TOP/GROUP BY: DISTINCT over join or any join with ORDER BY is eager full;
                // unordered join (INNER/LEFT/RIGHT/comma) streams row-by-row.
                return (plan.Predicate == SelectPredicate.Distinct || plan.Order.Count > 0)
                    ? (PopulationMode.CompleteAtOpen, null, null)
                    : (PopulationMode.LazyRowByRow, null, null);
            }
            if (hasDerivedTable && plan.Sources.Count == 1 && plan.Sources[0].Subquery is { } sub)
            {
                return ClassifyDerivedTablePopulation(plan, sub, kind);
            }
            if (plan.Predicate == SelectPredicate.Distinct)
            {
                return ClassifySingleTableDistinctPopulation(plan);
            }
            // Plain single-table SELECT and single-table SELECT DISTINCTROW (SelectPredicate.All or DistinctRow):
            if (kind == ResultKind.Snapshot)
            {
                if (plan.Order.Count > 0)
                {
                    return (PopulationMode.CompleteAtOpen, null, null);
                }
                return plan.Where is not null
                    ? (PopulationMode.LazyRowByRow, null, null)
                    : (PopulationMode.LazyChunk500, null, null);
            }
            // Dynaset (2):
            if (plan.Order.Count > 0)
            {
                return HasMatchingOrderIndex(plan.Order, plan.Sources[0].Table)
                    ? (PopulationMode.LazyChunk500, null, null)
                    : (PopulationMode.CompleteAtOpen, null, null);
            }
            if (plan.Where is not null)
            {
                return singleDynasetUsesIndex
                    ? (PopulationMode.LazyChunk500, null, null)
                    : (PopulationMode.LazyRowByRow, null, null);
            }
            return (PopulationMode.LazyChunk500, null, null);
        }

        private static (PopulationMode Mode, string? OpenName, string? OpenDetail) ClassifyDerivedTablePopulation(
            BoundSelect plan,
            BoundSelect sub,
            ResultKind kind)
        {
            if (plan.Predicate == SelectPredicate.Distinct)
            {
                return (PopulationMode.CompleteAtOpen, null, null);
            }
            bool simpleSub = sub.Sources.Count == 1
                && sub.Sources[0].Subquery is null
                && sub.Tree is null
                && !sub.IsUnion
                && !sub.IsCrosstab
                && !sub.Grouped
                && sub.Top is null
                && sub.Predicate is SelectPredicate.All or SelectPredicate.DistinctRow;
            if (!simpleSub)
            {
                return plan.Order.Count > 0
                    ? (PopulationMode.CompleteAtOpen, null, null)
                    : ClassifyPopulation(sub, kind, hasDerivedTable: sub.Sources.Any(static s => s.Subquery is not null), singleDynasetUsesIndex: false);
            }
            TableDefinition baseTable = sub.Sources[0].Table;
            bool hasWhere = plan.Where is not null || sub.Where is not null;
            bool hasOrder = plan.Order.Count > 0 || sub.Order.Count > 0;
            if (kind == ResultKind.Snapshot)
            {
                if (hasOrder)
                {
                    return (PopulationMode.CompleteAtOpen, null, null);
                }
                return hasWhere
                    ? (PopulationMode.LazyRowByRow, null, null)
                    : (PopulationMode.LazyChunk500, null, null);
            }
            if (hasOrder)
            {
                bool orderIndexed = plan.Order.Count > 0
                    ? HasMatchingDerivedOrderIndex(plan, sub, baseTable)
                    : HasMatchingOrderIndex(sub.Order, baseTable);
                return orderIndexed
                    ? (PopulationMode.LazyChunk500, null, null)
                    : (PopulationMode.CompleteAtOpen, null, null);
            }
            if (hasWhere)
            {
                bool whereIndexed = plan.Where is null
                    && sub.Where is not null
                    && HasIndexedWhereCandidate(sub, baseTable);
                return whereIndexed
                    ? (PopulationMode.LazyChunk500, null, null)
                    : (PopulationMode.LazyRowByRow, null, null);
            }
            return (PopulationMode.LazyChunk500, null, null);
        }

        private static (PopulationMode Mode, string? OpenName, string? OpenDetail) ClassifySingleTableDistinctPopulation(BoundSelect plan)
        {
            TableDefinition table = plan.Sources[0].Table;
            IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
            if (plan.Columns.Count == 1
                && plan.Columns[0].Origin == ColumnOrigin.BaseColumn
                && plan.Columns[0].SourceColumn is { Column: var col }
                && (plan.Order.Count == 0
                    || (plan.Order.Count == 1
                        && plan.Order[0].Program.BareField is { Column: var ordCol }
                        && ordCol.PhysicalNumber == col.PhysicalNumber)))
            {
                bool hasUniqueSingleColIndex = false;
                bool hasAnyLeadingIndex = false;
                foreach (LogicalIndex li in table.LogicalIndexes)
                {
                    if (li.PhysicalNumber < 0 || li.PhysicalNumber >= table.PhysicalIndexes.Count)
                    {
                        continue;
                    }
                    PhysicalIndex pi = table.PhysicalIndexes[li.PhysicalNumber];
                    if (pi.Columns.Count == 0 || pi.IgnoreNulls(idxRules) || pi.Columns[0].PhysicalNumber != col.PhysicalNumber)
                    {
                        continue;
                    }
                    hasAnyLeadingIndex = true;
                    if (pi.Columns.Count == 1 && pi.Unique(idxRules))
                    {
                        hasUniqueSingleColIndex = true;
                    }
                }
                if (hasUniqueSingleColIndex)
                {
                    return (PopulationMode.LazyChunk500, null, null);
                }
                if (hasAnyLeadingIndex)
                {
                    return (PopulationMode.LazyRowByRow, null, null);
                }
            }
            return (PopulationMode.CompleteAtOpen, null, null);
        }

        private static bool HasMatchingOrderIndex(IReadOnlyList<OrderKey> order, TableDefinition table)
        {
            if (order.Count == 0)
            {
                return false;
            }
            var cols = new ColumnDescriptor[order.Count];
            for (int i = 0; i < order.Count; i++)
            {
                if (order[i].Program.BareField is not { Column: var col })
                {
                    return false;
                }
                cols[i] = col;
            }
            return HasMatchingIndexColumns(cols, order, table);
        }

        private static bool HasMatchingDerivedOrderIndex(BoundSelect plan, BoundSelect sub, TableDefinition baseTable)
        {
            IReadOnlyList<OrderKey> outerOrder = plan.Order;
            if (plan.Syntax.OrderBy.Count != outerOrder.Count)
            {
                return false;
            }
            var cols = new ColumnDescriptor[outerOrder.Count];
            for (int i = 0; i < outerOrder.Count; i++)
            {
                SyntaxNode? root = plan.Syntax.OrderBy[i].Expression.Syntax.Root;
                if (root is not { Kind: SyntaxKind.Name, Text: { Length: > 0 } rawName })
                {
                    return false;
                }
                int dot = rawName.LastIndexOf('.');
                string colName = dot >= 0 ? rawName[(dot + 1)..] : rawName;
                ColumnDescriptor? baseCol = null;
                for (int j = 0; j < sub.Columns.Count; j++)
                {
                    if (string.Equals(sub.Columns[j].Name, colName, StringComparison.OrdinalIgnoreCase))
                    {
                        if (sub.Columns[j].Origin == ColumnOrigin.BaseColumn
                            && sub.Columns[j].SourceColumn is { Column: var found })
                        {
                            baseCol = found;
                        }
                        break;
                    }
                }
                if (baseCol is null)
                {
                    return false;
                }
                cols[i] = baseCol;
            }
            return HasMatchingIndexColumns(cols, outerOrder, baseTable);
        }

        private static bool HasMatchingIndexColumns(ColumnDescriptor[] cols, IReadOnlyList<OrderKey> order, TableDefinition table)
        {
            IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
            foreach (LogicalIndex li in table.LogicalIndexes)
            {
                if (li.PhysicalNumber < 0 || li.PhysicalNumber >= table.PhysicalIndexes.Count)
                {
                    continue;
                }
                PhysicalIndex pi = table.PhysicalIndexes[li.PhysicalNumber];
                if (pi.Columns.Count < cols.Length || pi.IgnoreNulls(idxRules))
                {
                    continue;
                }
                bool forwardMatch = true;
                bool reverseMatch = true;
                for (int j = 0; j < cols.Length; j++)
                {
                    if (pi.Columns[j].PhysicalNumber != cols[j].PhysicalNumber)
                    {
                        forwardMatch = false;
                        reverseMatch = false;
                        break;
                    }
                    bool wantAsc = !order[j].Descending;
                    if (pi.Columns[j].Ascending != wantAsc)
                    {
                        forwardMatch = false;
                    }
                    if (pi.Columns[j].Ascending == wantAsc)
                    {
                        reverseMatch = false;
                    }
                }
                if (forwardMatch || reverseMatch)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool HasIndexedWhereCandidate(BoundSelect sub, TableDefinition table)
        {
            IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
            if (sub.SingleWhereOrder is { Kind: SingleTableWhereKind.ColumnRange, Column: { } col })
            {
                return table.PhysicalIndexes.Any(pi =>
                    pi.Columns.Count > 0
                    && !pi.IgnoreNulls(idxRules)
                    && pi.Columns[0].PhysicalNumber == col.PhysicalNumber);
            }
            return false;
        }

        private static bool HasUncoveredWhereConjunct(BoundSelect plan)
        {
            if (plan.Syntax.Where?.Syntax.Root is not { } root)
            {
                return false;
            }
            TableDefinition table = plan.Sources[0].Table;
            IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
            var conjuncts = new List<SyntaxNode>(4);
            FlattenWhereAndConjuncts(root, conjuncts);
            if (conjuncts.Count <= 1)
            {
                return false;
            }
            var referencedCols = new HashSet<int>();
            foreach (SyntaxNode c in conjuncts)
            {
                if (!TryExtractSimpleComparisonColumn(c, table, out int colPhys))
                {
                    return true;
                }
                referencedCols.Add(colPhys);
            }
            foreach (PhysicalIndex pi in table.PhysicalIndexes)
            {
                if (pi.Columns.Count == 0 || pi.IgnoreNulls(idxRules))
                {
                    continue;
                }
                bool coversAll = true;
                foreach (int colPhys in referencedCols)
                {
                    bool inIndex = false;
                    for (int j = 0; j < pi.Columns.Count; j++)
                    {
                        if (pi.Columns[j].PhysicalNumber == colPhys)
                        {
                            inIndex = true;
                            break;
                        }
                    }
                    if (!inIndex)
                    {
                        coversAll = false;
                        break;
                    }
                }
                if (coversAll)
                {
                    return false;
                }
            }
            return true;
        }

        private static void FlattenWhereAndConjuncts(SyntaxNode node, List<SyntaxNode> dest)
        {
            if (node is { Kind: SyntaxKind.Binary, Operation: ScalarOperation.And })
            {
                FlattenWhereAndConjuncts(node.Left!, dest);
                FlattenWhereAndConjuncts(node.Right!, dest);
                return;
            }
            dest.Add(node);
        }

        private static bool TryExtractSimpleComparisonColumn(SyntaxNode node, TableDefinition table, out int colPhys)
        {
            colPhys = -1;
            if (node.Kind == SyntaxKind.Binary
                && node.Operation is ScalarOperation.Equal or ScalarOperation.Less or ScalarOperation.LessOrEqual or ScalarOperation.Greater or ScalarOperation.GreaterOrEqual)
            {
                return TryResolveSimpleTableColumn(node.Left!, table, out colPhys)
                    || TryResolveSimpleTableColumn(node.Right!, table, out colPhys);
            }
            if (node is { Kind: SyntaxKind.Between, Negated: false })
            {
                return TryResolveSimpleTableColumn(node.Left!, table, out colPhys);
            }
            return false;
        }

        private static bool TryResolveSimpleTableColumn(SyntaxNode node, TableDefinition table, out int colPhys)
        {
            colPhys = -1;
            if (node.Kind != SyntaxKind.Name || node.Text is not { Length: > 0 } rawName)
            {
                return false;
            }
            int dot = rawName.LastIndexOf('.');
            string colName = dot >= 0 ? rawName[(dot + 1)..] : rawName;
            foreach (ColumnDescriptor c in table.Columns)
            {
                if (string.Equals(c.Name, colName, StringComparison.OrdinalIgnoreCase))
                {
                    colPhys = c.PhysicalNumber;
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Single-table unordered dynaset order (qualified.md R-CURSOR-1 CUR-POP, R-SQL-1 SQL-J, PAR-ORDER;
        /// evidence/r-q14-dynaset-order/*; Book v1.3 RC-66 SemanticContract):
        /// - No WHERE: non-IgnoreNulls PK, else unique index (unless a non-unique index has more distinct keys),
        ///   else non-IgnoreNulls single-column index with most true distinct keys (ties by last name, OrdinalIgnoreCase);
        ///   IgnoreNulls/unavailable/compound-only/unindexed tables fall back deterministically to storage (Page, Row) order.
        /// - WHERE = single range on one bare column with a recorded ascending non-IgnoreNulls index: that index's order.
        /// - Any other WHERE (including previously refused compound/IgnoreNulls/parameter/LIKE/OR shapes): deterministic
        ///   storage (Page, Row) order (narrowed via B-tree where eligible) without refusing NotModelled.DynasetOrder.
        /// </summary>
        private bool SelectSingleDynaset(out IndexNavigator? streamIndex, out RowId[]? streamCandidates, out List<ResultRow>? probedRows, out SqlFailure? failure)
        {
            streamIndex = null;
            streamCandidates = null;
            probedRows = null;
            failure = null;
            TableDefinition table = plan.Sources[0].Table;
            IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
            // r-cursor-1b/filter-expression-forms (#24 S Like 'a*', #33 D > #1/1/2020#):
            // a derived Filter dynaset preserves its base cursor's index/PK order rather than switching to a range index on the filtered column.
            SingleTableWhereOrder whereOrder = derived
                ? new SingleTableWhereOrder(SingleTableWhereKind.None, null)
                : plan.SingleWhereOrder ?? new SingleTableWhereOrder(SingleTableWhereKind.None, null);

            switch (whereOrder.Kind)
            {
                case SingleTableWhereKind.None:
                    {
                        if (table.PhysicalIndexes.Count == 0 || table.LogicalIndexes.Count == 0)
                        {
                            return true;
                        }
                        if (!ProbeAtMostOneRow(applyWhere: false, out bool hasAtLeastTwo, out List<ResultRow>? small, out failure))
                        {
                            return false;
                        }
                        if (!hasAtLeastTwo)
                        {
                            probedRows = small;
                            return true;
                        }
                        // Primary key wins unconditionally over any other index (XC3).
                        LogicalIndex? pkLogical = null;
                        foreach (LogicalIndex li in table.LogicalIndexes)
                        {
                            if (li.IndexType == idxRules.PrimaryKeyType && li.PhysicalNumber >= 0 && li.PhysicalNumber < table.PhysicalIndexes.Count)
                            {
                                pkLogical = li;
                                break;
                            }
                        }
                        if (pkLogical is not null)
                        {
                            PhysicalIndex pkPhys = table.PhysicalIndexes[pkLogical.PhysicalNumber];
                            // Book v1.3 RC-66 (SemanticContract): never walk an IgnoreNulls index (omits NULL-key rows);
                            // fall back deterministically to storage (Page, Row) order.
                            if (pkPhys.IgnoreNulls(idxRules))
                            {
                                return true;
                            }
                            return TryOpenDynasetIndex(table, pkPhys, out streamIndex, out failure);
                        }
                        var candidates = new List<(LogicalIndex Logical, PhysicalIndex Physical)>();
                        foreach (LogicalIndex li in table.LogicalIndexes)
                        {
                            if (li.PhysicalNumber < 0 || li.PhysicalNumber >= table.PhysicalIndexes.Count)
                            {
                                continue;
                            }
                            PhysicalIndex pi = table.PhysicalIndexes[li.PhysicalNumber];
                            // Book v1.3 RC-66 (SemanticContract): skip IgnoreNulls indexes (omits NULL-key rows)
                            // and unrecorded compound indexes; fall back deterministically to storage (Page, Row)
                            // order if no eligible single-column index remains.
                            if (pi.Columns.Count > 1 || pi.IgnoreNulls(idxRules))
                            {
                                continue;
                            }
                            candidates.Add((li, pi));
                        }
                        if (candidates.Count == 0)
                        {
                            return true;
                        }
                        if (candidates.Count == 1)
                        {
                            return TryOpenDynasetIndex(table, candidates[0].Physical, out streamIndex, out failure);
                        }
                        // Multiple candidates: compute distinct keys for all usable candidates before preferring unique indexes,
                        // preserving every recorded ACE rule without refusing unavailable indexes, stale counters, or collation tie-breaks.
                        var usable = new List<(LogicalIndex Logical, PhysicalIndex Physical)>(candidates.Count);
                        var navByPhys = new Dictionary<int, IndexNavigator>();
                        var trueDistinctByPhys = new Dictionary<int, long>();
                        foreach ((LogicalIndex li, PhysicalIndex pi) in candidates)
                        {
                            if (!navByPhys.TryGetValue(pi.Number, out IndexNavigator? nav))
                            {
                                if (!TryOpenDynasetIndex(table, pi, out nav, out failure))
                                {
                                    return false;
                                }
                                if (nav is null)
                                {
                                    continue;
                                }
                                if (!CountDistinctKeys(nav, out long trueDistinct, out failure))
                                {
                                    return false;
                                }
                                navByPhys[pi.Number] = nav;
                                trueDistinctByPhys[pi.Number] = trueDistinct;
                            }
                            usable.Add((li, pi));
                        }
                        candidates = usable;
                        if (candidates.Count == 0)
                        {
                            return true;
                        }
                        if (candidates.Count == 1)
                        {
                            streamIndex = navByPhys[candidates[0].Physical.Number];
                            return true;
                        }
                        var unique = candidates.Where(c => c.Physical.Unique(idxRules)).ToList();
                        if (unique.Count > 0 && unique.Count < candidates.Count)
                        {
                            long bestUniqueTrue = unique.Max(c => trueDistinctByPhys[c.Physical.Number]);
                            long bestUniqueCounter = unique.Max(c => c.Physical.UniqueEntryCount);
                            bool nonUniqueHasHigherDistinct = candidates.Any(c =>
                                !c.Physical.Unique(idxRules)
                                && (trueDistinctByPhys[c.Physical.Number] > bestUniqueTrue || c.Physical.UniqueEntryCount > bestUniqueCounter));
                            if (!nonUniqueHasHigherDistinct)
                            {
                                // evidence/r-q109-ready-gate/vba-dao-ado-idioms-and-recordcount-matrix-accdb-mdb (765275189b.a1 calls 274..275 ACCDB, 692..693 MDB):
                                // a single unique index (UX) wins over an equally distinct non-unique index (IX) even when rows were inserted after CREATE INDEX.
                                candidates = unique;
                            }
                        }
                        if (candidates.Count == 1)
                        {
                            streamIndex = navByPhys[candidates[0].Physical.Number];
                            return true;
                        }
                        // Multiple equally qualified candidates: most true distinct keys wins, ties broken deterministically
                        // by last index name (OrdinalIgnoreCase), matching every recorded ACE case.
                        (LogicalIndex Logical, PhysicalIndex Physical) byTrue = PickBestIndex(candidates, c => trueDistinctByPhys[c.Physical.Number], database.Context.DatabaseOrder, out _);
                        streamIndex = navByPhys[byTrue.Physical.Number];
                        return true;
                    }
                case SingleTableWhereKind.ColumnRange:
                    {
                        int colNum = whereOrder.Column!.PhysicalNumber;
                        int pkPhysNum = -1;
                        foreach (LogicalIndex li in table.LogicalIndexes)
                        {
                            if (li.IndexType == idxRules.PrimaryKeyType && li.PhysicalNumber >= 0 && li.PhysicalNumber < table.PhysicalIndexes.Count)
                            {
                                pkPhysNum = li.PhysicalNumber;
                                break;
                            }
                        }
                        PhysicalIndex? chosen = null;
                        bool hasAllAscendingCompoundPk = false;
                        int ascendingMatchCount = 0;
                        bool unrecordedIndexShape = false;
                        foreach (PhysicalIndex pi in table.PhysicalIndexes)
                        {
                            if (pi.Columns.Count == 0 || pi.Columns[0].PhysicalNumber != colNum || !pi.Columns[0].Ascending)
                            {
                                continue;
                            }
                            ascendingMatchCount++;
                            if (pi.Columns.Count > 1)
                            {
                                // evidence/r-q109-ready-gate/vba-dao-ado-idioms-and-recordcount-matrix-accdb-mdb (765275189b.a1
                                // calls 255..256 ACCDB, 673..674 MDB): leading-column range on a sole all-ascending compound PK (TCPK WHERE A >= 2)
                                // yields PK order; non-PK, descending, or competing compound indexes fall back to storage order under Book v1.3 RC-66.
                                bool isAllAscendingCompoundPk = pi.Number == pkPhysNum
                                    && !pi.IgnoreNulls(idxRules)
                                    && pi.Columns.All(static c => c.Ascending);
                                if (isAllAscendingCompoundPk)
                                {
                                    hasAllAscendingCompoundPk = true;
                                }
                                else
                                {
                                    unrecordedIndexShape = true;
                                }
                            }
                            else if (pi.IgnoreNulls(idxRules))
                            {
                                unrecordedIndexShape = true;
                            }
                            chosen ??= pi;
                        }
                        if (hasAllAscendingCompoundPk && ascendingMatchCount > 1)
                        {
                            unrecordedIndexShape = true;
                        }
                        if (chosen is null || unrecordedIndexShape)
                        {
                            // Book v1.3 RC-66 (SemanticContract): no recorded ascending single-col/sole-compound-PK range index
                            // applies; narrow via B-tree into deterministic storage (Page, Row) order or fall back to storage scan.
                            if (!CompositeIndexSeek.TryCollectCandidates(plan, database, parameters, requiredIndex: null, preserveIndexOrderIfPurePk: false, out streamCandidates, out _, out failure)
                                && failure is not null)
                            {
                                return false;
                            }
                            return true;
                        }
                        if (whereOrder.Column.TypeCode is NativeTypes.Double or NativeTypes.Single
                            && TryFloatIndexRangeRows(out List<ResultRow>? floatRows, out failure))
                        {
                            if (failure is not null)
                            {
                                return false;
                            }
                            if (floatRows is not null)
                            {
                                _executedIndexSeek = true;
                                _executedIndexSeekTable = plan.Sources[0].TableName;
                                probedRows = floatRows;
                                return true;
                            }
                        }
                        if (CompositeIndexSeek.TryCollectCandidates(plan, database, parameters, requiredIndex: chosen, preserveIndexOrderIfPurePk: true, out streamCandidates, out _, out failure))
                        {
                            return true;
                        }
                        if (failure is not null)
                        {
                            return false;
                        }
                        IndexNavigator? nav = database.OpenIndex(table, chosen, out string? indexFailure);
                        if (indexFailure is not null)
                        {
                            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", indexFailure);
                            return false;
                        }
                        // If the index is unavailable (nav is null), fall back deterministically to storage (Page, Row) scan.
                        streamIndex = nav;
                        return true;
                    }
                case SingleTableWhereKind.ParameterRange:
                case SingleTableWhereKind.UnrecordedRangeShape:
                case SingleTableWhereKind.LeadingWildcardLike:
                case SingleTableWhereKind.NonTextLike:
                case SingleTableWhereKind.OrEqualities:
                    {
                        // Book v1.3 RC-66 (SemanticContract): unrecorded single-table dynaset WHERE shapes execute
                        // deterministically in storage (Page, Row) order (narrowed via B-tree where eligible) without refusing.
                        if (CompositeIndexSeek.TryCollectCandidates(plan, database, parameters, requiredIndex: null, preserveIndexOrderIfPurePk: false, out streamCandidates, out _, out failure))
                        {
                            return true;
                        }
                        if (failure is not null)
                        {
                            return false;
                        }
                        if (!MultiIndexSeekOp.TryCollectMultiSeekCandidates(plan, database, parameters, out streamCandidates, out failure)
                            && failure is not null)
                        {
                            return false;
                        }
                        return true;
                    }
                default:
                    // evidence/r-q105-ready-gate/sql-composite-index-seek-range-and-roworder-accdb-mdb (0e3ee585a8.a1):
                    // pure PK equality/prefix/range predicates yield PK order; secondary-index predicates and
                    // predicates with a residual non-indexed conjunct yield storage order (still narrowed via B-tree).
                    if (!derived
                        && plan.Where is not null
                        && !CompositeIndexSeek.TryCollectCandidates(plan, database, parameters, requiredIndex: null, preserveIndexOrderIfPurePk: true, out streamCandidates, out _, out failure)
                        && failure is not null)
                    {
                        return false;
                    }
                    return true;
            }
        }

        private bool TryOpenDynasetIndex(TableDefinition table, PhysicalIndex index, out IndexNavigator? nav, out SqlFailure? failure)
        {
            failure = null;
            nav = database.OpenIndex(table, index, out string? indexFailure);
            if (indexFailure is not null)
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", indexFailure);
                return false;
            }
            // Book v1.3 RC-66 (SemanticContract): if the index is unavailable (nav is null), callers fall back
            // deterministically to storage (Page, Row) scan without refusing NotModelled.DynasetOrder.
            return true;
        }

        private bool ProbeAtMostOneRow(bool applyWhere, out bool hasAtLeastTwo, out List<ResultRow>? rows, out SqlFailure? failure)
        {
            hasAtLeastTwo = false;
            rows = null;
            failure = null;
            var probe = new List<ResultRow>(2);
            RowReader reader = readers[0]!;
            for (RowId? root = reader.Scan.Next(null); root is { } r; root = reader.Scan.Next(r))
            {
                var row = new ResultRow(r, -1, probe.Count);
                if (applyWhere)
                {
                    if (Where(row, out failure) is not bool keep)
                    {
                        return false;
                    }
                    if (!keep)
                    {
                        continue;
                    }
                }
                if (probe.Count >= 1)
                {
                    hasAtLeastTwo = true;
                    return true;
                }
                probe.Add(row);
            }
            if (reader.Scan.LastFailure is { } storage)
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", storage.Predicate);
                return false;
            }
            rows = probe;
            return true;
        }

        private static (LogicalIndex Logical, PhysicalIndex Physical) PickBestIndex(
            List<(LogicalIndex Logical, PhysicalIndex Physical)> candidates,
            Func<(LogicalIndex Logical, PhysicalIndex Physical), long> scoreOf,
            TextCollation? databaseOrder,
            out bool collationDisagrees)
        {
            collationDisagrees = false;
            long bestScore = candidates.Max(scoreOf);
            var tied = new List<(LogicalIndex Logical, PhysicalIndex Physical)>();
            foreach ((LogicalIndex Logical, PhysicalIndex Physical) c in candidates)
            {
                if (scoreOf(c) == bestScore)
                {
                    tied.Add(c);
                }
            }
            (LogicalIndex Logical, PhysicalIndex Physical) best = tied[0];
            for (int i = 1; i < tied.Count; i++)
            {
                if (string.Compare(tied[i].Logical.Name, best.Logical.Name, StringComparison.OrdinalIgnoreCase) > 0)
                {
                    best = tied[i];
                }
            }
            if (tied.Count > 1 && databaseOrder is not null)
            {
                for (int i = 0; i < tied.Count; i++)
                {
                    for (int j = i + 1; j < tied.Count; j++)
                    {
                        int ord = Math.Sign(string.Compare(tied[i].Logical.Name, tied[j].Logical.Name, StringComparison.OrdinalIgnoreCase));
                        if (!databaseOrder.TryCompare(tied[i].Logical.Name, tied[j].Logical.Name, out int cmp))
                        {
                            collationDisagrees = true;
                            return best;
                        }
                        int gen = Math.Sign(cmp);
                        if (ord != gen)
                        {
                            collationDisagrees = true;
                            return best;
                        }
                    }
                }
            }
            return best;
        }

        private static bool CountDistinctKeys(IndexNavigator nav, out long count, out SqlFailure? failure)
        {
            count = 0;
            failure = null;
            byte[]? previous = null;
            for (IndexPosition? at = nav.First(); at is { } p; at = nav.Next(p))
            {
                byte[]? key = nav.KeyBytes(p);
                if (key is null)
                {
                    break;
                }
                if (previous is null || !previous.AsSpan().SequenceEqual(key))
                {
                    count++;
                    previous = key;
                }
            }
            if (nav.LastFailure is { } navFailure)
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", navFailure.Predicate);
                return false;
            }
            return true;
        }

        /// <summary>
        /// The runs whose order is not identified, with the columns on which their rows differ: each row of a run is read
        /// in every column; a constant column agrees everywhere.
        /// </summary>
        private Ambiguity? Ambiguous(List<ResultRow> rows, out SqlFailure? failure)
        {
            failure = null;
            if (_runs.Count == 0 || plan.IsCrosstab)
            {
                return null;
            }
            int[] run = new int[rows.Count];
            Array.Fill(run, -1);
            var differs = new List<bool[]>();
            var reasons = new List<string>();
            int n = plan.ColumnList.Count;
            var first = new NativeVariant[n];
            var firstOk = new bool[n];
            var firstOwned = new bool[n];
            foreach ((int start, int count, string reason) in _runs)
            {
                var columns = new bool[n];
                for (int c = 0; c < n; c++)
                {
                    if (_constants[c].Vt != (ushort)VarType.Empty || _reads[c] is not null)
                    {
                        continue;
                    }
                    ResultColumn col = plan.ColumnList[c];
                    bool cacheVolatile = IsVolatileOrExternalColumn(col);
                    firstOwned[c] = false;
                    for (int i = start; i < start + count && !columns[c]; i++)
                    {
                        int cellIdx = (rows[i].Index * n) + c;
                        bool ok;
                        NativeVariant v;
                        bool owned;
                        if (_cachedValid is not null && _cachedValid[cellIdx])
                        {
                            ok = true;
                            v = _subqueryCells![cellIdx];
                            owned = false;
                        }
                        else
                        {
                            Stand(rows[i]);
                            ok = EvaluateProjected(c, SqlPhase.Read, out v, out _);
                            if (ok && cacheVolatile)
                            {
                                _subqueryCells ??= new NativeVariant[rows.Count * n];
                                _cachedValid ??= new bool[rows.Count * n];
                                _subqueryCells[cellIdx] = v;
                                _cachedValid[cellIdx] = true;
                                owned = false;
                            }
                            else
                            {
                                owned = ok;
                            }
                        }
                        if (i == start)
                        {
                            firstOk[c] = ok;
                            first[c] = v;
                            firstOwned[c] = owned;
                            continue;
                        }
                        // A row whose read fails, beside one whose read succeeds, differs from it.
                        columns[c] = ok != firstOk[c] || (ok && !Same(first[c], v));
                        if (owned)
                        {
                            SelectValues.Clear(ref v);
                        }
                    }
                    if (firstOwned[c])
                    {
                        SelectValues.Clear(ref first[c]);
                    }
                    first[c] = default;
                    firstOwned[c] = false;
                }
                if (!columns.Any(d => d))
                {
                    continue;
                }
                differs.Add(columns);
                reasons.Add(reason);
                for (int i = start; i < start + count; i++)
                {
                    run[i] = differs.Count - 1;
                }
            }
            return differs.Count == 0 ? null : new Ambiguity(run, differs, reasons);
        }

        /// <summary>
        /// A constant with a function call whose evaluation failed (qualified.md R-EXPR-1 EXPR-STAGE, r-q3-sql/constant-phase
        /// and constant-phase-2): ACE evaluates it once at open with oleaut32's operator rules. A failure there is the open's
        /// (<c>CDbl(1)/0</c>, <c>CByte(300)</c>, <c>CLng(CLng(2147483647)+CLng(1))</c>). Where only the kernel's rule (1)
        /// failed it (a Long overflow with a typed operand, which oleaut32 widens to Double), the fold succeeds: under a
        /// function the widened value is the column's (<c>Abs(CLng(2147483647)+CLng(1))</c> reads 2147483648); at the root,
        /// between calls and literals, the widened value does not fit the column's static type and every read fails 6
        /// (<c>CLng(2147483647)+1</c>, <c>CLng(2147483647)*CLng(2)</c>). A widening under another operator is not recorded.
        /// Returns the open's failure, or null with the program's value or <paramref name="read"/> set.
        /// </summary>
        private SqlFailure? Fold(ResultColumn c, out SqlFailure? read)
        {
            read = null;
            ExpressionFailure first = c.Program.LastFailure!;
            if (first.Number != AceError.Overflow || c.Program.BoundHostFunctions.Count > 0)
            {
                return At(first);
            }
            SyntaxNode root = c.Root!;
            if (root is { Kind: SyntaxKind.Call, Text: { } callName }
                && callName.Equals("DateDiff", StringComparison.OrdinalIgnoreCase)
                && first.Site == root.Offset)
            {
                // r-expr-1b/date-datediff-boundaries (#335/#342, #349/#356): DateDiff's own result overflow
                // (DateDiff('s', #1900-01-01#, #2024-03-05#)) opens with Field.Type = 4 (Long) and fails 6 at Field.Value read;
                // argument overflows keep the normal open-time failure.
                read = SqlFailure.Ace(SqlPhase.Read, AceError.Overflow, AceError.Describe(AceError.Overflow));
                return null;
            }
            if (!c.Program.Evaluate(this, plan.Context.Folding))
            {
                return At(c.Program.LastFailure!);
            }
            if (root.Kind == SyntaxKind.Call)
            {
                return null;
            }
            if (root is { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Add or ScalarOperation.Subtract or ScalarOperation.Multiply }
                && root.Left!.Kind is SyntaxKind.Call or SyntaxKind.Literal && root.Right!.Kind is SyntaxKind.Call or SyntaxKind.Literal)
            {
                read = SqlFailure.Ace(SqlPhase.Read, AceError.Overflow, AceError.Describe(AceError.Overflow));
                return null;
            }
            if (root is { Kind: SyntaxKind.Unary, Operation: ScalarOperation.Negate, Left: { Kind: SyntaxKind.Call, Text: { } callee } }
                && (callee.Equals("CInt", StringComparison.OrdinalIgnoreCase) || callee.Equals("CLng", StringComparison.OrdinalIgnoreCase)))
            {
                // r-expr-1b/arith-overflow-promotion (#176/#183 -CInt(-32768), #200/#207 -CLng(-2147483648)):
                // unary minus over CInt/CLng that widens under Folding does not fit its static Integer/Long column and fails 6 at read.
                read = SqlFailure.Ace(SqlPhase.Read, AceError.Overflow, AceError.Describe(AceError.Overflow));
                return null;
            }
            return SqlFailure.Open(SqlPhase.Open, "NotModelled.FoldWidening", $"a folded Long overflow widened to Double under an operator ({c.Name}): its static type is not recorded");
        }

        /// <summary>
        /// The qualifying input rows: the one source's rows in scan order, or the join tree's tuples (<see cref="Produce"/>),
        /// each through the WHERE.
        /// </summary>
        private List<ResultRow>? Qualifying(out SqlFailure? failure)
        {
            failure = null;
            var roots = new List<ResultRow>();
            if (plan.Sources.Count == 0)
            {
                // r-q52-ddl-make-domain/domain-all-scalar-dao-*: FROM-less SELECT produces one synthetic row.
                var synthetic = new ResultRow(default, -1, 0);
                if (Where(synthetic, out failure) is not bool keep)
                {
                    return null;
                }
                if (keep)
                {
                    roots.Add(synthetic);
                }
                return roots;
            }
            if (plan.Sources.Count == 1 && plan.Sources[0].Subquery is { } sub)
            {
                bool[] referenced = plan.Sources[0].ReferencedColumns!;
                bool anyReferenced = referenced.Any(r => r);
                _derivedWidth = anyReferenced ? referenced.Length : 0;
                bool elideInnerOrder = CanElideDerivedOrderForAggregate(plan, kind);
                // evidence/r-par-1/err-union-bad-late-arm (f656b5c036.a1 call 93):
                // outer Snapshot non-percent TOP N (no ORDER BY, WHERE, GROUP BY, or DISTINCT) over a pure
                // UNION ALL derived subquery (no ORDER BY) stops pulling once N rows are collected, so an
                // unreached late failing arm is never evaluated.
                int? subRowLimit = kind == ResultKind.Snapshot
                    && plan.Top is { Percent: false, Count: >= 1 and <= int.MaxValue } topLimit
                    && plan.Order.Count == 0
                    && plan.Where is null
                    && !plan.Grouped
                    && plan.Predicate == SelectPredicate.All
                    && sub.IsUnion
                    && sub.Order.Count == 0
                    && sub.ArmAll.All(static all => all)
                        ? (int)Math.Floor(topLimit.Count)
                        : null;
                SelectCursor? child = OpenCore(sub, database, ResultKind.Snapshot, CopyNullableParameters(), referenced, out failure, executionOptions: executionOptions, elideOrderBy: elideInnerOrder, isDerivedTable: true, derivedRowLimit: subRowLimit, skipDeletedRows: skipDeletedRows, trackUnordered: true, cancellationToken: cancellationToken);
                if (child is null)
                {
                    return null;
                }
                bool derivedUnordered = false;
                using (child)
                {
                    child.MoveFirst();
                    while (!child.Eof)
                    {
                        if (child.FetchFailure is { } fetch)
                        {
                            failure = fetch;
                            return null;
                        }
                        int derivedIdx = anyReferenced ? _derivedSlots.Count / _derivedWidth : 0;
                        bool thisRowUnordered = false;
                        bool rowDeleted = false;
                        int slotsBefore = _derivedSlots.Count;
                        if (anyReferenced)
                        {
                            for (int c = 0; c < referenced.Length; c++)
                            {
                                if (!referenced[c])
                                {
                                    _derivedSlots.Add(default);
                                    continue;
                                }
                                if (!child.Read(c, out NativeVariant v, out SqlFailure? read, anyOrder: true, out bool rowUnordered))
                                {
                                    if (skipDeletedRows && read is { IsNotModelled: false, Number: 3167 })
                                    {
                                        rowDeleted = true;
                                        break;
                                    }
                                    failure = read! with { Phase = SqlPhase.Open };
                                    return null;
                                }
                                thisRowUnordered |= rowUnordered;
                                _derivedSlots.Add(Copy(v));
                            }
                        }
                        else if (child._ambiguity is not null)
                        {
                            thisRowUnordered = true;
                        }
                        if (rowDeleted)
                        {
                            while (_derivedSlots.Count > slotsBefore)
                            {
                                int at = _derivedSlots.Count - 1;
                                NativeVariant tmp = _derivedSlots[at];
                                SelectValues.Clear(ref tmp);
                                _derivedSlots.RemoveAt(at);
                            }
                            child.MoveNext();
                            continue;
                        }
                        var row = new ResultRow(default, -1, roots.Count, derivedIdx);
                        if (Where(row, out failure) is not bool keep)
                        {
                            return null;
                        }
                        if (keep)
                        {
                            derivedUnordered |= thisRowUnordered;
                            roots.Add(row);
                        }
                        else if (anyReferenced)
                        {
                            for (int c = 0; c < _derivedWidth; c++)
                            {
                                int at = _derivedSlots.Count - 1;
                                NativeVariant tmp = _derivedSlots[at];
                                SelectValues.Clear(ref tmp);
                                _derivedSlots.RemoveAt(at);
                            }
                        }
                        child.MoveNext();
                    }
                    if (child.FetchFailure is { } last)
                    {
                        failure = last;
                        return null;
                    }
                }
                _derivedTableUnordered = derivedUnordered && roots.Count > 1;
                return roots;
            }
            if (plan.Tree is { } tree)
            {
                if (plan.ComplexExpansionList.Count > 0)
                {
                    return QualifyingJoinedComplex(tree, out failure);
                }
                _whereConsumedByTwoTableHash = false;
                List<RowId?[]>? tuples = plan.TwoTable is { } two
                    ? ProduceTwoTable(two, out failure)
                    : Produce(tree, out failure);
                if (tuples is null)
                {
                    return null;
                }
                if (_whereConsumedByTwoTableHash)
                {
                    roots.EnsureCapacity(roots.Count + tuples.Count);
                    _tuples.EnsureCapacity(_tuples.Count + (tuples.Count * readers.Length));
                    foreach (RowId?[] t in tuples)
                    {
                        var row = new ResultRow(default, -1, roots.Count, _tuples.Count / readers.Length);
                        _tuples.AddRange(t);
                        roots.Add(row);
                    }
                }
                else
                {
                    foreach (RowId?[] t in tuples)
                    {
                        var row = new ResultRow(default, -1, roots.Count, _tuples.Count / readers.Length);
                        _tuples.AddRange(t);
                        if (Where(row, out failure) is not bool keep)
                        {
                            return null;
                        }
                        if (keep)
                        {
                            roots.Add(row);
                        }
                        else
                        {
                            _tuples.RemoveRange(_tuples.Count - readers.Length, readers.Length);
                        }
                    }
                }
                if (!_joinOrderIdentified
                    && _isRecordedSelfTextLtJoin
                    && roots.Count > 1)
                {
                    // evidence/r-q112-ready-gate/len-series-sharp-s-owned-map-and-order-accdb (r-q112-len-series-sharp-s-v2.a1.json
                    // seq 510-511/525-526 on full-after-close with non-monotonic OwnedMap {65, 66, 71} and seq 799-800/814-815 on
                    // lcld-after-close with OwnedMap {57, 60, 61}),
                    // evidence/r-q111-ready-gate/sort-multipage-len-series-and-memo-alter-keep-pages-accdb-mdb (63802b5fea.a1
                    // seq 61/70/302/306), evidence/r-q-fmt-sort/len-series-a-accdb, evidence/r-q-fmt-sort/len-series-a-mdb-mdb,
                    // evidence/r-q-fmt-sort/len-series-e-acute-accdb, evidence/r-q-fmt-sort/len-series-sharp-s-accdb,
                    // evidence/r-q-fmt-sort/len-series-han-accdb, evidence/r-q2-fmt-sort/collide-bracket-sharp-s-accdb,
                    // evidence/r-q2-fmt-sort/collide-expansion-ae-ligature, evidence/r-q2-fmt-sort/collide-expansion-decomposed-e,
                    // evidence/r-q2-fmt-sort/collide-expansion-ffi-ligature, evidence/r-q2-fmt-sort/collide-expansion-sharp-s,
                    // and evidence/r-q2-fmt-sort/collide-expansion-sharp-s-mdb:
                    // Snapshot self-INNER JOIN ON A.K < B.K WHERE A.<pk> + 1 = B.<pk> (<= 24 rows/side, <= 3 pages)
                    // emits ascending physical OwnedMap scan order (outer = A forward, inner = B forward) with at most
                    // one matching inner row per outer row.
                    var seenOuter = new HashSet<RowId>(roots.Count);
                    bool atMostOnePerOuter = true;
                    for (int i = 0; i < roots.Count; i++)
                    {
                        int baseIdx = roots[i].Tuple * readers.Length;
                        if (_tuples[baseIdx] is not { } outerId || !seenOuter.Add(outerId))
                        {
                            atMostOnePerOuter = false;
                            break;
                        }
                    }
                    if (atMostOnePerOuter)
                    {
                        _joinOrderIdentified = true;
                    }
                }
                return roots;
            }
            if (TryFloatIndexRangeRows(out List<ResultRow>? floatIndexRows, out failure))
            {
                _executedIndexSeek = true;
                _executedIndexSeekTable = plan.Sources[0].TableName;
                if (floatIndexRows is not null)
                {
                    floatIndexRows.Sort(static (a, b) => a.Root.Page != b.Root.Page ? a.Root.Page.CompareTo(b.Root.Page) : a.Root.Row.CompareTo(b.Root.Row));
                    for (int i = 0; i < floatIndexRows.Count; i++)
                    {
                        floatIndexRows[i] = floatIndexRows[i] with { Index = i };
                    }
                }
                return floatIndexRows;
            }
            if (failure is not null)
            {
                return null;
            }
            if (!derived
                && (CompositeIndexSeek.TryCollectCandidates(plan, database, parameters, requiredIndex: null, preserveIndexOrderIfPurePk: false, out RowId[]? intCandidates, out _, out failure)
                    || (failure is null && MultiIndexSeekOp.TryCollectMultiSeekCandidates(plan, database, parameters, out intCandidates, out failure))))
            {
                _executedIndexSeek = true;
                _executedIndexSeekTable = plan.Sources[0].TableName;
                foreach (RowId r in intCandidates!)
                {
                    var row = new ResultRow(r, -1, roots.Count);
                    if (Where(row, out failure) is not bool keep)
                    {
                        return null;
                    }
                    if (keep)
                    {
                        roots.Add(row);
                    }
                }
                return roots;
            }
            if (failure is not null)
            {
                return null;
            }
            RowReader reader = readers[0]!;
            if (TryHandleIndexedScalarSubqueryTextOverflow(reader, out List<ResultRow>? overflowSubqRows, out failure))
            {
                return overflowSubqRows;
            }
            bool hasComplex = plan.ComplexExpansionList.Count > 0;
            // Wave R5 Route 1D: Live ComplexUnnestOp (+ FilterOp) for plain single-table MVF/Attachment queries!
            if (hasComplex
                && plan.Sources.Count == 1
                && plan.Sources[0].Subquery is null
                && !plan.IsUnion
                && !plan.IsCrosstab
                && !plan.Grouped
                && plan.Tree is null
                && plan.Top is null
                && plan.Order.Count == 0
                && plan.Predicate == SelectPredicate.All
                && plan.Subqueries.Count == 0)
            {
                var table = plan.Sources[0].Table;
                SemanticContract contract = SemanticContractClassifier.ClassifySelect(plan, kind);
                var zeroCounts = new EstimatedOperationCounts(0, 0, 0, 0, 0, 0, 0, 0);
                SqlCostBreakdown zeroCost = new SqlCostModel().Estimate(zeroCounts, WorkloadFamily.BulkSqlResidentOrSpilled);
                var scanMeta = new PhysicalPlanNode(
                    OperatorId: 1,
                    Kind: PhysicalOperatorKind.TableScan,
                    SegmentId: $"table-scan:{plan.Sources[0].TableName}",
                    SourceName: plan.Sources[0].TableName,
                    Detail: "complex-parent-scan",
                    Contract: contract,
                    DeliveredOrder: PhysicalOrderProperty.Storage,
                    EstimatedRows: table.RowCount,
                    EstimatedCounts: zeroCounts,
                    Cost: zeroCost,
                    Children: []);
                var unnestMeta = scanMeta with { OperatorId = 2, Kind = PhysicalOperatorKind.ComplexUnnest, SegmentId = $"complex-unnest:{plan.Sources[0].TableName}" };
                IPhysicalOperator pipe = new ComplexUnnestOp(unnestMeta, new TableScanOp(scanMeta, table, sharedReader: reader), table, plan.ComplexExpansionList, sharedParentReader: reader);
                if (plan.Where is not null)
                {
                    var filterMeta = unnestMeta with { OperatorId = 3, Kind = PhysicalOperatorKind.Filter, SegmentId = $"filter:{plan.Sources[0].TableName}" };
                    pipe = new FilterOp(filterMeta, pipe, plan.Where.Program, table, sharedReader: reader, childCarriesComplexSlots: true);
                }
                using (pipe)
                {
                    var ctx = new PhysicalExecutionContext(
                        database,
                        plan,
                        kind,
                        parameters,
                        executionOptions,
                        tracker: executionOptions?.PlanTracker,
                        cancellationToken: cancellationToken)
                    {
                        QueryTextRoundTrip = queryTextRoundTrip,
                        SkipDeletedRows = skipDeletedRows,
                        IsSubquery = isSubquery,
                        OuterValues = outerValues,
                    };
                    if (!pipe.Open(ctx, out failure))
                    {
                        return null;
                    }
                    int width = plan.ComplexExpansionList.Count;
                    while (true)
                    {
                        PullStatus st = pipe.PullNext(ctx, out PhysicalRow physRow, out failure);
                        if (st == PullStatus.Failure)
                        {
                            // Preserve Open-phase error semantics for materialized complex queries.
                            if (failure is { Phase: SqlPhase.Fetch })
                            {
                                failure = failure with { Phase = SqlPhase.Open };
                            }
                            return null;
                        }
                        if (st == PullStatus.End)
                        {
                            break;
                        }
                        int complexRowIdx = _complexSlots.Count / width;
                        NativeVariant[]? vals = physRow.MaterializedValues;
                        for (int i = 0; i < width; i++)
                        {
                            _complexSlots.Add(vals is not null && i < vals.Length ? vals[i] : new NativeVariant { Vt = (ushort)VarType.Null });
                        }
                        roots.Add(new ResultRow(physRow.PrimaryRowId, -1, roots.Count, complexRowIdx));
                    }
                }
                _executedFamily1Pipeline = true;
                return roots;
            }
            for (RowId? root = reader.Scan.Next(null); root is { } r; root = reader.Scan.Next(r))
            {
                if (!hasComplex)
                {
                    var row = new ResultRow(r, -1, roots.Count);
                    if (Where(row, out failure) is not bool keep)
                    {
                        return null;
                    }
                    if (keep)
                    {
                        roots.Add(row);
                    }
                    continue;
                }
                if (!ExpandComplexRow(r, reader, roots, out failure))
                {
                    return null;
                }
            }
            if (reader.Scan.LastFailure is { } storage)
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", storage.Predicate);
                return null;
            }
            return roots;
        }

        private sealed class SingleReaderRow(RowReader reader) : IExpressionRow
        {
            public IRecordCursor? Source(int source) => source == 0 ? reader : null;
            public NativeVariant Slot(int slot) => default;
            public bool EvaluateSubquery(int subqueryId, in NativeVariant leftOperand, out NativeVariant result, out ExpressionFailure? failure)
            {
                result = default;
                failure = null;
                return false;
            }
            public bool EvaluateDomain(DomainFunction function, ReadOnlySpan<NativeVariant> args, int site, out NativeVariant result, out ExpressionFailure? failure)
            {
                result = default;
                failure = null;
                return false;
            }
        }

        private bool ExpandComplexRow(RowId parentRow, RowReader parentReader, List<ResultRow> roots, out SqlFailure? failure)
        {
            failure = null;
            parentReader.Position(parentRow);
            int width = plan.ComplexExpansionList.Count;
            // Group expansions sharing the same (SourceIndex, ComplexColumn.Ordinal) so multiple child
            // projections of one complex column (e.g. Att.FileName, Att.FileType, Att.FileData) iterate
            // its flat table in lockstep per child row rather than forming a cross product.
            var groups = new List<(ComplexValueExpansion First, List<int> Indices)>();
            var groupByCol = new Dictionary<(int SourceIndex, int ColumnOrdinal), int>();
            for (int i = 0; i < width; i++)
            {
                ComplexValueExpansion exp = plan.ComplexExpansionList[i];
                var key = (exp.SourceIndex, exp.ComplexColumn.Ordinal);
                if (!groupByCol.TryGetValue(key, out int gIdx))
                {
                    gIdx = groups.Count;
                    groupByCol[key] = gIdx;
                    groups.Add((exp, [i]));
                }
                else
                {
                    groups[gIdx].Indices.Add(i);
                }
            }

            var perGroup = new List<NativeVariant[]>[groups.Count];
            for (int g = 0; g < groups.Count; g++)
            {
                ComplexValueExpansion leader = groups[g].First;
                List<int> indices = groups[g].Indices;
                var tuples = new List<NativeVariant[]>();
                FieldResult fkRead = parentReader.Read(leader.ComplexColumn);
                if (fkRead.Succeeded && fkRead.Value.Kind == NativeKind.Long)
                {
                    int fkId = (int)fkRead.Value.Integer;
                    RowReader? flatReader = database.OpenRows(leader.FlatTable, out string? flatFail);
                    if (flatReader is null)
                    {
                        for (int k = 0; k < g; k++)
                        {
                            foreach (NativeVariant[] tuple in perGroup[k])
                            {
                                ClearTuple(tuple);
                            }
                        }
                        failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", flatFail ?? "cannot read complex flat table");
                        return false;
                    }
                    flatReader.QueryTextRoundTrip = parentReader.QueryTextRoundTrip;
                    using (flatReader)
                    {
                        var evalRow = new SingleReaderRow(flatReader);
                        for (RowId? cr = flatReader.Scan.Next(null); cr is { } childRow; cr = flatReader.Scan.Next(childRow))
                        {
                            flatReader.Position(childRow);
                            FieldResult childFk = flatReader.Read(leader.FkColumn);
                            if (!childFk.Succeeded || childFk.Value.Kind != NativeKind.Long || (int)childFk.Value.Integer != fkId)
                            {
                                continue;
                            }
                            var tuple = new NativeVariant[indices.Count];
                            for (int m = 0; m < indices.Count; m++)
                            {
                                if (!TryEvaluateExpansionValue(plan.ComplexExpansionList[indices[m]], evalRow, out tuple[m], out failure))
                                {
                                    for (int u = 0; u < m; u++)
                                    {
                                        SelectValues.Clear(ref tuple[u]);
                                    }
                                    foreach (NativeVariant[] priorTuple in tuples)
                                    {
                                        ClearTuple(priorTuple);
                                    }
                                    for (int k = 0; k < g; k++)
                                    {
                                        foreach (NativeVariant[] priorTuple in perGroup[k])
                                        {
                                            ClearTuple(priorTuple);
                                        }
                                    }
                                    return false;
                                }
                            }
                            tuples.Add(tuple);
                        }
                        if (flatReader.Scan.LastFailure is { } scanFail)
                        {
                            foreach (NativeVariant[] tuple in tuples)
                            {
                                ClearTuple(tuple);
                            }
                            for (int k = 0; k < g; k++)
                            {
                                foreach (NativeVariant[] tuple in perGroup[k])
                                {
                                    ClearTuple(tuple);
                                }
                            }
                            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", scanFail.Predicate);
                            return false;
                        }
                    }
                }
                if (tuples.Count == 0)
                {
                    var nullTuple = new NativeVariant[indices.Count];
                    for (int m = 0; m < indices.Count; m++)
                    {
                        nullTuple[m] = new NativeVariant { Vt = (ushort)VarType.Null };
                    }
                    tuples.Add(nullTuple);
                }
                perGroup[g] = tuples;
            }

            bool EmitTuple(int groupDepth, NativeVariant[] chosen, out SqlFailure? innerFail)
            {
                innerFail = null;
                if (groupDepth < groups.Count)
                {
                    List<int> indices = groups[groupDepth].Indices;
                    foreach (NativeVariant[] tuple in perGroup[groupDepth])
                    {
                        for (int m = 0; m < indices.Count; m++)
                        {
                            chosen[indices[m]] = tuple[m];
                        }
                        if (!EmitTuple(groupDepth + 1, chosen, out innerFail))
                        {
                            return false;
                        }
                    }
                    return true;
                }
                int complexRowIdx = _complexSlots.Count / width;
                for (int i = 0; i < width; i++)
                {
                    _complexSlots.Add(Copy(chosen[i]));
                }
                var row = new ResultRow(parentRow, -1, roots.Count, complexRowIdx);
                if (Where(row, out innerFail) is not bool keep)
                {
                    for (int i = 0; i < width; i++)
                    {
                        int at = _complexSlots.Count - 1;
                        NativeVariant tmp = _complexSlots[at];
                        SelectValues.Clear(ref tmp);
                        _complexSlots.RemoveAt(at);
                    }
                    return false;
                }
                if (keep)
                {
                    roots.Add(row);
                }
                else
                {
                    for (int i = 0; i < width; i++)
                    {
                        int at = _complexSlots.Count - 1;
                        NativeVariant tmp = _complexSlots[at];
                        SelectValues.Clear(ref tmp);
                        _complexSlots.RemoveAt(at);
                    }
                }
                return true;
            }

            var current = new NativeVariant[width];
            bool ok = EmitTuple(0, current, out failure);
            for (int g = 0; g < groups.Count; g++)
            {
                foreach (NativeVariant[] tuple in perGroup[g])
                {
                    ClearTuple(tuple);
                }
            }
            return ok;
        }

        private List<ResultRow>? QualifyingJoinedComplex(SourceNode tree, out SqlFailure? failure)
        {
            List<(RowId?[] Rows, NativeVariant[] Complex)>? joined = ProduceWithComplex(tree, out failure);
            if (joined is null)
            {
                return null;
            }
            var roots = new List<ResultRow>(joined.Count);
            int transferred = 0;
            try
            {
                for (int idx = 0; idx < joined.Count; idx++)
                {
                    (RowId?[] t, NativeVariant[] c) = joined[idx];
                    int tupleIdx = _tuples.Count / readers.Length;
                    var row = new ResultRow(default, -1, roots.Count, tupleIdx);
                    _tuples.AddRange(t);
                    _complexSlots.AddRange(c);
                    transferred = idx + 1;
                    if (Where(row, out failure) is not bool keep)
                    {
                        return null;
                    }
                    if (keep)
                    {
                        roots.Add(row);
                    }
                    else
                    {
                        _tuples.RemoveRange(_tuples.Count - readers.Length, readers.Length);
                        for (int k = 0; k < _complexWidth; k++)
                        {
                            int at = _complexSlots.Count - 1;
                            NativeVariant tmp = _complexSlots[at];
                            SelectValues.Clear(ref tmp);
                            _complexSlots.RemoveAt(at);
                        }
                    }
                }
                return roots;
            }
            finally
            {
                for (int idx = transferred; idx < joined.Count; idx++)
                {
                    ClearTuple(joined[idx].Complex);
                }
            }
        }

        private List<(RowId?[] Rows, NativeVariant[] Complex)>? ProduceWithComplex(SourceNode node, out SqlFailure? failure)
        {
            failure = null;
            int width = readers.Length;
            switch (node)
            {
                case TableNode table:
                    {
                        int s = table.Slots[0];
                        if (plan.Sources[s].Subquery is not null)
                        {
                            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.MvfJoinSubquery", "MVF .Value JOIN involving a derived subquery source is not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb");
                            return null;
                        }
                        RowReader reader = readers[s]!;
                        var sourceExpansions = new List<int>();
                        for (int i = 0; i < _complexWidth; i++)
                        {
                            if (plan.ComplexExpansionList[i].SourceIndex == s)
                            {
                                sourceExpansions.Add(i);
                            }
                        }
                        var list = new List<(RowId?[] Rows, NativeVariant[] Complex)>();
                        for (RowId? root = reader.Scan.Next(null); root is { } r; root = reader.Scan.Next(r))
                        {
                            if (sourceExpansions.Count == 0)
                            {
                                var t = new RowId?[width];
                                t[s] = r;
                                list.Add((t, NullComplexTuple(_complexWidth)));
                                continue;
                            }
                            if (!ExpandSourceComplexRows(s, r, reader, sourceExpansions, width, list, out failure))
                            {
                                ClearComplexRowList(list);
                                return null;
                            }
                        }
                        if (reader.Scan.LastFailure is { } storage)
                        {
                            ClearComplexRowList(list);
                            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", storage.Predicate);
                            return null;
                        }
                        return list;
                    }
                case JoinNode join:
                    {
                        if (join.Kind == JoinKind.Right)
                        {
                            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.MvfRightJoin", "RIGHT JOIN combined with an MVF .Value JOIN is not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb");
                            return null;
                        }
                        List<(RowId?[] Rows, NativeVariant[] Complex)>? left = ProduceWithComplex(join.Left, out failure);
                        List<(RowId?[] Rows, NativeVariant[] Complex)>? right = left is null ? null : ProduceWithComplex(join.Right, out failure);
                        if (left is null || right is null)
                        {
                            if (left is not null)
                            {
                                ClearComplexRowList(left);
                            }
                            return null;
                        }
                        if ((long)left.Count * right.Count > PairBudget)
                        {
                            ClearComplexRowList(left);
                            ClearComplexRowList(right);
                            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.JoinSize", $"{left.Count} x {right.Count} candidate pairs: the nested loop is bounded at {PairBudget}");
                            return null;
                        }
                        var list = new List<(RowId?[] Rows, NativeVariant[] Complex)>();
                        bool[] complexInLeft = new bool[_complexWidth];
                        for (int c = 0; c < _complexWidth; c++)
                        {
                            complexInLeft[c] = join.Left.Slots.Contains(plan.ComplexExpansionList[c].SourceIndex);
                        }
                        var probeRows = new RowId?[width];
                        var probeComplex = new NativeVariant[_complexWidth];
                        try
                        {
                            foreach ((RowId?[] oRows, NativeVariant[] oComplex) in left)
                            {
                                int matches = 0;
                                foreach ((RowId?[] iRows, NativeVariant[] iComplex) in right)
                                {
                                    for (int s = 0; s < width; s++)
                                    {
                                        probeRows[s] = oRows[s] ?? iRows[s];
                                    }
                                    for (int c = 0; c < _complexWidth; c++)
                                    {
                                        probeComplex[c] = complexInLeft[c] ? oComplex[c] : iComplex[c];
                                    }
                                    StandOn(probeRows);
                                    _probeComplex = probeComplex;
                                    RowTest test = join.On!.Test(this);
                                    if (test == RowTest.Failed)
                                    {
                                        ClearComplexRowList(list);
                                        failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.OnFailure", join.On.LastFailure!.ToString());
                                        return null;
                                    }
                                    if (test == RowTest.Match)
                                    {
                                        matches++;
                                        list.Add(((RowId?[])probeRows.Clone(), CloneTuple(probeComplex)));
                                    }
                                }
                                if (matches == 0 && join.Kind != JoinKind.Inner)
                                {
                                    list.Add(((RowId?[])oRows.Clone(), CloneTuple(oComplex)));
                                }
                            }
                            return list;
                        }
                        finally
                        {
                            _probeComplex = null;
                            ClearComplexRowList(left);
                            ClearComplexRowList(right);
                        }
                    }
                default:
                    failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.MvfCrossJoin", "CROSS JOIN combined with an MVF .Value JOIN is not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb");
                    return null;
            }
        }

        private bool ExpandSourceComplexRows(
            int sourceSlot,
            RowId parentRow,
            RowReader parentReader,
            List<int> sourceExpansions,
            int totalSources,
            List<(RowId?[] Rows, NativeVariant[] Complex)> target,
            out SqlFailure? failure)
        {
            failure = null;
            parentReader.Position(parentRow);
            var groups = new List<(ComplexValueExpansion First, List<int> Indices)>();
            var groupByCol = new Dictionary<int, int>();
            for (int i = 0; i < sourceExpansions.Count; i++)
            {
                int expIdx = sourceExpansions[i];
                ComplexValueExpansion exp = plan.ComplexExpansionList[expIdx];
                if (!groupByCol.TryGetValue(exp.ComplexColumn.Ordinal, out int gIdx))
                {
                    gIdx = groups.Count;
                    groupByCol[exp.ComplexColumn.Ordinal] = gIdx;
                    groups.Add((exp, [expIdx]));
                }
                else
                {
                    groups[gIdx].Indices.Add(expIdx);
                }
            }

            var perGroup = new List<NativeVariant[]>[groups.Count];
            for (int g = 0; g < groups.Count; g++)
            {
                ComplexValueExpansion leader = groups[g].First;
                List<int> indices = groups[g].Indices;
                var tuples = new List<NativeVariant[]>();
                FieldResult fkRead = parentReader.Read(leader.ComplexColumn);
                if (fkRead.Succeeded && fkRead.Value.Kind == NativeKind.Long)
                {
                    int fkId = (int)fkRead.Value.Integer;
                    RowReader? flatReader = database.OpenRows(leader.FlatTable, out string? flatFail);
                    if (flatReader is null)
                    {
                        for (int k = 0; k < g; k++)
                        {
                            foreach (NativeVariant[] prior in perGroup[k])
                            {
                                ClearTuple(prior);
                            }
                        }
                        failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", flatFail ?? "cannot read complex flat table");
                        return false;
                    }
                    flatReader.QueryTextRoundTrip = parentReader.QueryTextRoundTrip;
                    using (flatReader)
                    {
                        var evalRow = new SingleReaderRow(flatReader);
                        for (RowId? cr = flatReader.Scan.Next(null); cr is { } childRow; cr = flatReader.Scan.Next(childRow))
                        {
                            flatReader.Position(childRow);
                            FieldResult childFk = flatReader.Read(leader.FkColumn);
                            if (!childFk.Succeeded || childFk.Value.Kind != NativeKind.Long || (int)childFk.Value.Integer != fkId)
                            {
                                continue;
                            }
                            var tuple = new NativeVariant[indices.Count];
                            for (int m = 0; m < indices.Count; m++)
                            {
                                if (!TryEvaluateExpansionValue(plan.ComplexExpansionList[indices[m]], evalRow, out tuple[m], out failure))
                                {
                                    for (int u = 0; u < m; u++)
                                    {
                                        SelectValues.Clear(ref tuple[u]);
                                    }
                                    foreach (NativeVariant[] prior in tuples)
                                    {
                                        ClearTuple(prior);
                                    }
                                    for (int k = 0; k < g; k++)
                                    {
                                        foreach (NativeVariant[] prior in perGroup[k])
                                        {
                                            ClearTuple(prior);
                                        }
                                    }
                                    return false;
                                }
                            }
                            tuples.Add(tuple);
                        }
                        if (flatReader.Scan.LastFailure is { } scanFail)
                        {
                            foreach (NativeVariant[] prior in tuples)
                            {
                                ClearTuple(prior);
                            }
                            for (int k = 0; k < g; k++)
                            {
                                foreach (NativeVariant[] prior in perGroup[k])
                                {
                                    ClearTuple(prior);
                                }
                            }
                            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", scanFail.Predicate);
                            return false;
                        }
                    }
                }
                if (tuples.Count == 0)
                {
                    tuples.Add(NullComplexTuple(indices.Count));
                }
                perGroup[g] = tuples;
            }

            void Emit(int depth, NativeVariant[] chosen)
            {
                if (depth < groups.Count)
                {
                    List<int> indices = groups[depth].Indices;
                    foreach (NativeVariant[] tuple in perGroup[depth])
                    {
                        for (int m = 0; m < indices.Count; m++)
                        {
                            chosen[indices[m]] = tuple[m];
                        }
                        Emit(depth + 1, chosen);
                    }
                    return;
                }
                var rows = new RowId?[totalSources];
                rows[sourceSlot] = parentRow;
                target.Add((rows, CloneTuple(chosen)));
            }

            Emit(0, NullComplexTuple(_complexWidth));
            for (int g = 0; g < groups.Count; g++)
            {
                foreach (NativeVariant[] tuple in perGroup[g])
                {
                    ClearTuple(tuple);
                }
            }
            return true;
        }

        private static NativeVariant[] NullComplexTuple(int width)
        {
            var tuple = new NativeVariant[width];
            for (int i = 0; i < width; i++)
            {
                tuple[i] = new NativeVariant { Vt = (ushort)VarType.Null };
            }
            return tuple;
        }

        private static NativeVariant[] CloneTuple(NativeVariant[] source)
        {
            var clone = new NativeVariant[source.Length];
            for (int i = 0; i < source.Length; i++)
            {
                clone[i] = Copy(source[i]);
            }
            return clone;
        }

        private static void ClearComplexRowList(List<(RowId?[] Rows, NativeVariant[] Complex)> list)
        {
            foreach ((_, NativeVariant[] complex) in list)
            {
                ClearTuple(complex);
            }
            list.Clear();
        }

        private static void ClearTuple(NativeVariant[] tuple)
        {
            for (int i = 0; i < tuple.Length; i++)
            {
                SelectValues.Clear(ref tuple[i]);
            }
        }

        private static bool TryEvaluateExpansionValue(
            ComplexValueExpansion exp,
            SingleReaderRow evalRow,
            out NativeVariant value,
            out SqlFailure? failure)
        {
            failure = null;
            if (!exp.ValueReader.Evaluate(evalRow))
            {
                value = new NativeVariant { Vt = (ushort)VarType.Null };
                return true;
            }
            NativeVariant evalVal = exp.ValueReader.Value;
            if (exp.Info.ComplexTypeObjectId == ComplexColumnsCatalog.ComplexTypeAttachmentObjectId
                && exp.ValueColumn.TypeCode == NativeTypes.Ole
                && string.Equals(exp.ValueColumn.Name, "FileData", StringComparison.OrdinalIgnoreCase)
                && evalVal.Vt == (ushort)(VarType.Array | VarType.UI1)
                && evalVal.Pointer != 0)
            {
                // evidence/r-cplx-rebuild/read-cx-ado a4 (f6ba571307.a1), read-cx-sql-surface a2 (ef2074a655.a1):
                // SQL projections of Att.FileData return the decoded 20B wrapper + raw payload (AttachmentBlobCodec.TryDecodeForDaoValue, BUG-CRB-033).
                (int lower, int count) = SafeArrays.Shape(evalVal.Pointer)[0];
                if (count > 0)
                {
                    if (!AttachmentBlobCodec.TryDecodeForDaoValue(
                            new ReadOnlySpan<byte>(SafeArrays.ElementPointer(evalVal.Pointer, lower), count),
                            out byte[]? decoded,
                            out string? blobFailure))
                    {
                        value = default;
                        string detail = blobFailure ?? "NotModelled.AttachmentBlobCorrupt: attachment payload could not be decoded";
                        string name = detail.StartsWith("NotModelled.", StringComparison.Ordinal)
                            ? detail.Split(':')[0].Trim()
                            : "NotModelled.AttachmentBlobCorrupt";
                        failure = SqlFailure.Open(SqlPhase.Open, name, detail);
                        return false;
                    }
                    if (decoded is { Length: > 0 })
                    {
                        nint arr = SafeArrays.Create(VarType.UI1, (0, decoded.Length));
                        decoded.CopyTo(new Span<byte>(SafeArrays.ElementPointer(arr, 0), decoded.Length));
                        value = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = arr };
                        return true;
                    }
                }
                value = new NativeVariant { Vt = (ushort)VarType.Null };
                return true;
            }
            value = Copy(evalVal);
            return true;
        }

        private static readonly byte[] NonNullAscendingPrefix = [0x7F];

        /// <summary>
        /// When a single-table SELECT filters by a floating-point (<c>Double</c>/<c>Single</c>) column range against a numeric
        /// literal and the table has an ascending single-column non-IgnoreNulls index on that column, seek the index
        /// (evidence/r-q-fmt-sort/neg-zero-accdb calls 77, 81, 85: index key order places <c>-0.0</c> before <c>+0.0</c>).
        /// </summary>
        private bool TryFloatIndexRangeRows(out List<ResultRow>? rows, out SqlFailure? failure)
        {
            rows = null;
            failure = null;
            if (plan.Where is null || plan.Sources.Count != 1 || plan.Sources[0].Subquery is not null || plan.ComplexExpansionList.Count > 0)
            {
                return false;
            }
            if (plan.Syntax.Where?.Syntax.Root is not { Kind: SyntaxKind.Binary } root)
            {
                return false;
            }
            ScalarOperation op = root.Operation;
            if (op is not (ScalarOperation.Equal or ScalarOperation.Less or ScalarOperation.LessOrEqual or ScalarOperation.Greater or ScalarOperation.GreaterOrEqual))
            {
                return false;
            }
            TableDefinition table = plan.Sources[0].Table;
            ColumnDescriptor? col = null;
            SyntaxNode? litNode = null;
            if (TryMatchBareColumn(table, root.Left!, out ColumnDescriptor? leftCol))
            {
                col = leftCol;
                litNode = root.Right!;
            }
            else if (TryMatchBareColumn(table, root.Right!, out ColumnDescriptor? rightCol))
            {
                col = rightCol;
                litNode = root.Left!;
                op = op switch
                {
                    ScalarOperation.Less => ScalarOperation.Greater,
                    ScalarOperation.LessOrEqual => ScalarOperation.GreaterOrEqual,
                    ScalarOperation.Greater => ScalarOperation.Less,
                    ScalarOperation.GreaterOrEqual => ScalarOperation.LessOrEqual,
                    _ => op,
                };
            }
            if (col is null || col.TypeCode is not (NativeTypes.Double or NativeTypes.Single) || !TryGetFloatLiteral(litNode!, out double litVal))
            {
                return false;
            }
            IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
            PhysicalIndex? floatIndex = null;
            foreach (PhysicalIndex pi in table.PhysicalIndexes)
            {
                if (pi.Columns.Count == 1 && pi.Columns[0].Ascending && pi.Columns[0].PhysicalNumber == col.PhysicalNumber && !pi.IgnoreNulls(idxRules))
                {
                    floatIndex = pi;
                    break;
                }
            }
            if (floatIndex is null)
            {
                return false;
            }
            IndexNavigator? nav = database.OpenIndex(table, floatIndex, out string? indexFailure);
            if (indexFailure is not null)
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", indexFailure);
                return false;
            }
            if (nav is null || IndexKeys.CodecFor(col, out _, ascending: true) is not { } codec)
            {
                return false;
            }
            if (litVal == 0.0)
            {
                litVal = 0.0;
            }
            KeyValue kv;
            if (col.TypeCode == NativeTypes.Single)
            {
                // BUG-CRB-101 / BUG-REV-043: Access compares Single columns against Double literals by widening
                // Single -> Double. Narrowing litVal to float is only exact when finite and lossless ((double)f == litVal).
                float f = (float)litVal;
                if (!float.IsFinite(f) || (double)f != litVal)
                {
                    return false;
                }
                kv = new KeyValue(KeyValueKind.FloatBits, Bits: unchecked((uint)BitConverter.SingleToInt32Bits(f)));
            }
            else
            {
                kv = new KeyValue(KeyValueKind.FloatBits, Bits: unchecked((ulong)BitConverter.DoubleToInt64Bits(litVal)));
            }
            byte[] buf = new byte[codec.MaxFieldBytes];
            if (!IndexKeys.TryWriteField(buf, codec, ascending: true, kv, out int written, TextKeyExtent.WholeSeekArgument))
            {
                return false;
            }
            ReadOnlySpan<byte> q = buf.AsSpan(0, written);
            var matched = new List<ResultRow>();
            switch (op)
            {
                case ScalarOperation.Equal:
                    for (IndexPosition? p = nav.LowerBound(KeyBound.Low(q)); p is { } at && nav.CompareKey(at, q) == 0; p = nav.Next(at))
                    {
                        matched.Add(new ResultRow(at.Row, -1, matched.Count));
                    }
                    break;
                case ScalarOperation.Greater:
                    for (IndexPosition? p = nav.LowerBound(KeyBound.After(q)); p is { } at; p = nav.Next(at))
                    {
                        matched.Add(new ResultRow(at.Row, -1, matched.Count));
                    }
                    break;
                case ScalarOperation.GreaterOrEqual:
                    for (IndexPosition? p = nav.LowerBound(KeyBound.Low(q)); p is { } at; p = nav.Next(at))
                    {
                        matched.Add(new ResultRow(at.Row, -1, matched.Count));
                    }
                    break;
                case ScalarOperation.Less:
                    for (IndexPosition? p = nav.LowerBound(KeyBound.Low(NonNullAscendingPrefix)); p is { } at && nav.CompareKey(at, q) < 0; p = nav.Next(at))
                    {
                        matched.Add(new ResultRow(at.Row, -1, matched.Count));
                    }
                    break;
                case ScalarOperation.LessOrEqual:
                    for (IndexPosition? p = nav.LowerBound(KeyBound.Low(NonNullAscendingPrefix)); p is { } at && nav.CompareKey(at, q) <= 0; p = nav.Next(at))
                    {
                        matched.Add(new ResultRow(at.Row, -1, matched.Count));
                    }
                    break;
            }
            if (nav.LastFailure is { } navFailure)
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", navFailure.Predicate);
                return false;
            }
            rows = matched;
            return true;
        }

        private static bool TryMatchBareColumn(TableDefinition table, SyntaxNode node, out ColumnDescriptor? col)
        {
            col = null;
            if (node.Kind != SyntaxKind.Name || node.Text is not { } name || name.Contains('.', StringComparison.Ordinal))
            {
                return false;
            }
            string bare = name.Length >= 2 && name[0] == '[' && name[^1] == ']' ? name[1..^1] : name;
            foreach (ColumnDescriptor c in table.Columns)
            {
                if (string.Equals(c.Name, bare, StringComparison.OrdinalIgnoreCase))
                {
                    col = c;
                    return true;
                }
            }
            return false;
        }

        private static bool TryGetFloatLiteral(SyntaxNode node, out double value)
        {
            bool neg = false;
            if (node is { Kind: SyntaxKind.Unary, Operation: ScalarOperation.Negate, Left: { } inner })
            {
                neg = true;
                node = inner;
            }
            if (node is not { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number })
            {
                value = 0;
                return false;
            }
            NativeVariant v = node.Value;
            value = (VarType)v.Vt switch
            {
                VarType.UI1 or VarType.I2 or VarType.I4 or VarType.I8 => v.Int64,
                VarType.R4 or VarType.R8 => v.Double,
                VarType.Currency => v.Int64 / 10000.0,
                VarType.Decimal when node.Text is { } text
                    && double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsed) => parsed,
                _ => double.NaN,
            };
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                return false;
            }
            if (neg)
            {
                value = -value;
            }
            return true;
        }

        private bool _hasWhereMatch;

        /// <summary>Whether a row passes the WHERE; null with the failure when the WHERE fails on it.</summary>
        private bool? Where(ResultRow row, out SqlFailure? failure)
        {
            if (plan.Where is null)
            {
                failure = null;
                return true;
            }
            Stand(row);
            return WhereCurrent(out failure);
        }

        private bool? WhereCurrent(out SqlFailure? failure)
        {
            failure = null;
            if (plan.Where is not { } where)
            {
                return true;
            }
            // r-q2-wire/feff-compare-copy #22: WHERE reads raw stored Text without QueryTextRoundTrip.
            // Preserve each reader's prior round-trip state so callers already in raw mode (e.g. comma text hash joins)
            // do not have QueryTextRoundTrip unexpectedly flipped back to true after the first match (Astra B1).
            ulong prevRtMask = 0;
            bool[]? prevRtWide = readers.Length > 64 ? new bool[readers.Length] : null;
            for (int ri = 0; ri < readers.Length; ri++)
            {
                if (readers[ri] is { } r)
                {
                    if (prevRtWide is not null)
                    {
                        prevRtWide[ri] = r.QueryTextRoundTrip;
                    }
                    else if (r.QueryTextRoundTrip)
                    {
                        prevRtMask |= 1UL << ri;
                    }
                    r.QueryTextRoundTrip = false;
                }
            }
            RowTest t;
            ExpressionFailure? domainWhereFailure = null;
            try
            {
                if (plan.IsDomainAggregate)
                {
                    if (!where.Evaluate(this))
                    {
                        domainWhereFailure = where.LastFailure;
                        t = RowTest.Failed;
                    }
                    else if (!DomainEvaluator.TryIsTruthy(where.Value, plan.Context, site: 0, out bool match, out domainWhereFailure))
                    {
                        t = RowTest.Failed;
                    }
                    else
                    {
                        t = match ? RowTest.Match : RowTest.NoMatch;
                    }
                }
                else
                {
                    t = where.Test(this);
                }
            }
            finally
            {
                for (int ri = 0; ri < readers.Length; ri++)
                {
                    if (readers[ri] is { } r)
                    {
                        r.QueryTextRoundTrip = prevRtWide is not null
                            ? prevRtWide[ri]
                            : ((prevRtMask & (1UL << ri)) != 0);
                    }
                }
            }
            if (t == RowTest.Failed)
            {
                ExpressionFailure wf = domainWhereFailure ?? where.LastFailure!;
                if (skipDeletedRows && !wf.IsNotModelled && wf.Number == 3167)
                {
                    // evidence/r-q106-ready-gate/action-deleted-record-and-multiuser-lock-edges-accdb-mdb (c25c5afc7d.a1
                    // calls 52-61, 95-104 ACCDB; 247-256, 282-291 MDB): action scans skip peer-deleted rows cleanly.
                    return false;
                }
                if (wf.IsNotModelled || isSubquery || plan.IsDomainAggregate || where.LastFailureWasSubqueryOrDomain)
                {
                    failure = At(wf);
                    return null;
                }
                if (plan.Tree is null
                    && plan.Sources.Count == 1
                    && plan.Sources[0].Subquery is null
                    && !plan.Grouped
                    && ((wf.Number == AceError.TypeMismatch
                            && (((where.LastFailureWasStoredBooleanComparison
                                    || where.LastFailureWasStoredTypedComparison
                                    || where.LastFailureWasBetweenTypeMismatch
                                    || where.Fields.Count > 0) && plan.Order.Count > 0)
                                || where.LastFailureWasExtendedDateTimeComparison))
                        || (wf.Number == AceError.DivisionByZero && plan.Order.Count > 0 && where.Fields.Count > 0)
                        || (wf.Number is AceError.InvalidPatternString or AceError.InvalidUseOfNull && plan.Order.Count > 0)))
                {
                    // r-q43-schema-lval-index/bool-cmp-origin-accdb (stored YESNO vs text on ordered SELECT),
                    // r-expr-1b/cmp-stored-lanes calls 131..143 (stored Text/Long/Double mismatch on ordered SELECT),
                    // r-def-expr-sql/expr-bigint-stored-compare-convert call 91 (stored BigInt vs text on ordered SELECT),
                    // r-sql-13b/between-null-mixed-types calls 65, 75, 85, 105 (mixed-type BETWEEN on ordered SELECT),
                    // r-q49-dt2-draftprops/dt2-select-compare-accdb, dt2-params-dao-querydef-accdb (DATETIME2 WHERE 3464),
                    // r-sql-13b/like-bracket-classes #75, like-malformed-patterns, like-collation-ranges #165,
                    // like-null-pattern-edges #65/#75 (93 Invalid pattern string at open),
                    // r-sql-13b/like-operand-types #65 (CStr(dt) LIKE: 94 Invalid use of Null at open), and
                    // evidence/r-q104-ready-gate/dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb (db321fee93.a1
                    // calls 162, 171, 177, 183, 191, 195, 334: ordered WHERE 1/(ID-2) <> 0 -> 11, WHERE CInt(S) > 0 -> 3464
                    // across Dynaset/Snapshot/ForwardOnly on ACCDB & Jet 4 MDB; fieldless constant WHERE stays NotModelled.WhereFailureAtOpen):
                    // single-table non-grouped SELECT fails OpenRecordset with ACE's error.
                    failure = At(wf);
                    return null;
                }
                if (kind == ResultKind.Snapshot
                    && plan.Tree is JoinNode { Kind: JoinKind.Left, Left: TableNode, Right: TableNode }
                    && !plan.Grouped
                    && wf.Number == AceError.TypeMismatch
                    && (plan.Order.Count > 0 || !_hasWhereMatch))
                {
                    // r-sql-1/j-on-variants (df5ed6b170.a1 call 46: SELECT L.id, R.rid FROM L LEFT JOIN R ON L.id = R.lid WHERE CLng(L.name) > 0):
                    // a TypeMismatch (3464) in the WHERE of a 2-table non-grouped LEFT JOIN Snapshot (ordered or before any matching row) fails OpenRecordset with ACE 3464.
                    failure = At(wf);
                    return null;
                }
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.WhereFailureAtOpen", wf.ToString());
                return null;
            }
            if (t == RowTest.Match)
            {
                _hasWhereMatch = true;
            }
            return t == RowTest.Match;
        }

        /// <summary>The bound on candidate pairs a join evaluates at open; beyond it the join is named, not run.</summary>
        private const long PairBudget = 4_000_000;
        private bool _whereConsumedByTwoTableHash;

        /// <summary>
        /// Two-table join order (qualified.md R-SQL-1 SQL-J, PAR-ORDER; evidence/r-q5-join-order/* and
        /// evidence/r-sql-13b/join-cross-forms):
        /// - Cross join: more rows outer (tie: second-listed outer); outer and inner in forward storage order.
        /// - Equality join (INNER or comma list with WHERE a = b): single-indexed -> unindexed outer, indexed inner;
        ///   both or neither indexed -> fewer rows outer (tie: second-listed outer).
        /// - Outer join (LEFT or RIGHT): preserved side is always outer.
        /// - Outer is read in forward storage order; for equality/outer joins, inner matches come in index order
        ///   through an index, or in reverse storage order without one.
        /// Order is marked identified only within the note's Conditions (Snapshot, each table on at most one data page,
        /// at most 6 rows per table, LONG keys for equality/outer joins, unindexed tables for cross joins, no extra
        /// multi-table or indexed WHERE filter, and an opened index when inner is indexed).
        /// </summary>
        private List<RowId?[]>? ProduceTwoTable(TwoTableJoin two, out SqlFailure? failure)
        {
            failure = null;
            bool singlePage = readers[0]!.Scan.Navigator.PageCount <= 1 && readers[1]!.Scan.Navigator.PageCount <= 1;
            bool isDynasetBothIndexed = kind == ResultKind.Dynaset
                && two.Form != TwoTableJoinForm.Cross
                && two.LeftIndex is not null
                && two.RightIndex is not null
                && !two.HasExtraWhere;
            bool canPushSlotWhere = !singlePage
                && !isDynasetBothIndexed
                && plan.Tree is JoinNode
                && two.Form is TwoTableJoinForm.InnerEquality or TwoTableJoinForm.LeftEquality or TwoTableJoinForm.RightEquality
                && plan.Where is { UsesSubqueries: false, UsesDomainFunctions: false, HasVolatileOrHostCall: false }
                && !plan.IsDomainAggregate;
            int singleWhereSlot = canPushSlotWhere ? ClassifySingleSlotWhere() : -1;

            List<RowId>? AcquireSlotRows(
                int slot,
                out int totalCount,
                out bool seekNarrowed,
                out bool streamFiltered,
                out bool streamAnyWhereFailed,
                out SqlFailure? slotFail)
            {
                totalCount = 0;
                seekNarrowed = false;
                streamFiltered = false;
                streamAnyWhereFailed = false;
                slotFail = null;
                bool nonNullable = two.Form == TwoTableJoinForm.InnerEquality
                    || (two.Form == TwoTableJoinForm.LeftEquality && slot == 0)
                    || (two.Form == TwoTableJoinForm.RightEquality && slot == 1);
                if (canPushSlotWhere && nonNullable && readers[slot]!.Scan.Navigator.PageCount > 1)
                {
                    if (CompositeIndexSeek.TryCollectSlotCandidates(plan, slot, database, parameters, out List<RowId>? seekRows, out slotFail))
                    {
                        seekNarrowed = true;
                        totalCount = seekRows!.Count;
                        return seekRows;
                    }
                    if (slotFail is not null)
                    {
                        return null;
                    }
                    if (singleWhereSlot == slot)
                    {
                        List<RowId>? filtered = ScanAllFiltered(slot, out totalCount, out streamAnyWhereFailed, out slotFail);
                        streamFiltered = filtered is not null;
                        return filtered;
                    }
                }
                List<RowId>? all = ScanAll(slot, out slotFail);
                totalCount = all?.Count ?? 0;
                return all;
            }

            bool TryFastIndexedInnerProbe(
                int candidateOuterSlot,
                List<RowId> candidateOuterRows,
                bool candidateOuterSeekNarrowed,
                bool candidateOuterStreamFiltered,
                bool candidateOuterStreamAnyWhereFailed,
                out List<RowId?[]>? probedList,
                out SqlFailure? probeFail)
            {
                probedList = null;
                probeFail = null;
                if (singlePage
                    || isDynasetBothIndexed
                    || plan.Tree is not JoinNode joinNode
                    || two.Form is not (TwoTableJoinForm.InnerEquality or TwoTableJoinForm.LeftEquality or TwoTableJoinForm.RightEquality)
                    || (plan.Where is not null && !canPushSlotWhere))
                {
                    return false;
                }
                int candidateInnerSlot = 1 - candidateOuterSlot;
                if (readers[candidateInnerSlot]!.Scan.Navigator.PageCount <= 1)
                {
                    return false;
                }
                PhysicalIndex? candidateInnerIdx = candidateInnerSlot == 0 ? two.LeftIndex : two.RightIndex;
                bool candidateInnerAmbig = candidateInnerSlot == 0 ? two.AmbiguousLeftIndex : two.AmbiguousRightIndex;
                IndexDescriptorRules probeIdxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
                if (candidateInnerAmbig
                    || candidateInnerIdx is not { Columns: [{ Ascending: true }] } singleAscIdx
                    || singleAscIdx.IgnoreNulls(probeIdxRules))
                {
                    return false;
                }
                uint innerEstRows = plan.Sources[candidateInnerSlot].Table.RowCount;
                if (candidateOuterRows.Count > 16_384 || (long)candidateOuterRows.Count * 16L >= innerEstRows)
                {
                    return false;
                }
                if (!TryProduceTwoTableIndexedInnerJoin(
                    two,
                    joinNode,
                    candidateOuterSlot,
                    candidateInnerSlot,
                    candidateOuterRows,
                    candidateOuterStreamFiltered,
                    candidateOuterStreamAnyWhereFailed,
                    candidateInnerIdx,
                    out probedList,
                    out bool consumedWhere,
                    out probeFail))
                {
                    return false;
                }

                _twoTableOuterSlot = candidateOuterSlot;
                PhysicalIndex? candidateOuterIdx = candidateOuterSlot == 0 ? two.LeftIndex : two.RightIndex;
                bool isNonCalcTextEq = two.LeftKey!.TypeCode == Format.NativeTypes.Text
                    && two.RightKey!.TypeCode == Format.NativeTypes.Text
                    && two.LeftKey!.CalculatedResultType is null
                    && two.RightKey!.CalculatedResultType is null;
                bool isNonCalcLongEq = two.LeftKey!.TypeCode == Format.NativeTypes.Long
                    && two.RightKey!.TypeCode == Format.NativeTypes.Long
                    && two.LeftKey!.CalculatedResultType is null
                    && two.RightKey!.CalculatedResultType is null;
                bool outerOnly = plan.Where is null || plan.Where.Fields.All(f => f.Source == candidateOuterSlot);
                _recordedOrderedTwoTableInnerJoin = kind is ResultKind.Snapshot or ResultKind.Dynaset
                    && !derived
                    && !plan.Grouped
                    && plan.Predicate == SelectPredicate.All
                    && plan.Order.Count > 0
                    && !plan.Order.Any(static o => o.MemoPrefix)
                    && plan.Top is null
                    && joinNode.Kind == JoinKind.Inner
                    && two.Form == TwoTableJoinForm.InnerEquality
                    && outerOnly
                    && (isNonCalcTextEq || isNonCalcLongEq)
                    && candidateOuterIdx is null;
                _joinOrderIdentified = false;
                _whereConsumedByTwoTableHash = consumedWhere;
                _ = candidateOuterSeekNarrowed;
                return true;
            }

            List<RowId>? rows0 = null;
            List<RowId>? rows1 = null;
            int count0 = 0, count1 = 0;
            bool slot0SeekNarrowed = false, slot1SeekNarrowed = false;
            bool slot0StreamFiltered = false, slot1StreamFiltered = false;
            bool slot0StreamAnyWhereFailed = false, slot1StreamAnyWhereFailed = false;

            int preKnownOuterSlot = two.Form switch
            {
                TwoTableJoinForm.LeftEquality => 0,
                TwoTableJoinForm.RightEquality => 1,
                TwoTableJoinForm.InnerEquality when two.LeftIndex is null && two.RightIndex is not null => 0,
                TwoTableJoinForm.InnerEquality when two.LeftIndex is not null && two.RightIndex is null => 1,
                _ => -1,
            };

            if (preKnownOuterSlot == 0)
            {
                rows0 = AcquireSlotRows(0, out count0, out slot0SeekNarrowed, out slot0StreamFiltered, out slot0StreamAnyWhereFailed, out failure);
                if (rows0 is null)
                {
                    return null;
                }
                if (rows0.Count == 0 && (slot0SeekNarrowed || (slot0StreamFiltered && !slot0StreamAnyWhereFailed) || two.Form == TwoTableJoinForm.InnerEquality))
                {
                    _twoTableOuterSlot = 0;
                    return [];
                }
                if (TryFastIndexedInnerProbe(0, rows0, slot0SeekNarrowed, slot0StreamFiltered, slot0StreamAnyWhereFailed, out List<RowId?[]>? fastList, out failure))
                {
                    return fastList;
                }
                if (failure is not null)
                {
                    return null;
                }
                rows1 = AcquireSlotRows(1, out count1, out slot1SeekNarrowed, out slot1StreamFiltered, out slot1StreamAnyWhereFailed, out failure);
                if (rows1 is null)
                {
                    return null;
                }
                if (rows1.Count == 0 && two.Form == TwoTableJoinForm.InnerEquality && (slot1SeekNarrowed || (slot1StreamFiltered && !slot1StreamAnyWhereFailed)))
                {
                    _twoTableOuterSlot = 0;
                    return [];
                }
            }
            else if (preKnownOuterSlot == 1)
            {
                rows1 = AcquireSlotRows(1, out count1, out slot1SeekNarrowed, out slot1StreamFiltered, out slot1StreamAnyWhereFailed, out failure);
                if (rows1 is null)
                {
                    return null;
                }
                if (rows1.Count == 0 && (slot1SeekNarrowed || (slot1StreamFiltered && !slot1StreamAnyWhereFailed) || two.Form == TwoTableJoinForm.InnerEquality))
                {
                    _twoTableOuterSlot = 1;
                    return [];
                }
                if (TryFastIndexedInnerProbe(1, rows1, slot1SeekNarrowed, slot1StreamFiltered, slot1StreamAnyWhereFailed, out List<RowId?[]>? fastList, out failure))
                {
                    return fastList;
                }
                if (failure is not null)
                {
                    return null;
                }
                rows0 = AcquireSlotRows(0, out count0, out slot0SeekNarrowed, out slot0StreamFiltered, out slot0StreamAnyWhereFailed, out failure);
                if (rows0 is null)
                {
                    return null;
                }
                if (rows0.Count == 0 && two.Form == TwoTableJoinForm.InnerEquality && (slot0SeekNarrowed || (slot0StreamFiltered && !slot0StreamAnyWhereFailed)))
                {
                    _twoTableOuterSlot = 1;
                    return [];
                }
            }
            else
            {
                // Both or neither side has a join-key index. If both sides are join-indexed on a multi-page INNER JOIN
                // and CompositeIndexSeek narrows one side via WHERE, probe the other side's join index directly.
                if (canPushSlotWhere
                    && two.Form == TwoTableJoinForm.InnerEquality
                    && two.LeftIndex is not null
                    && two.RightIndex is not null)
                {
                    if (readers[0]!.Scan.Navigator.PageCount > 1
                        && CompositeIndexSeek.TryCollectSlotCandidates(plan, 0, database, parameters, out List<RowId>? seek0, out failure))
                    {
                        rows0 = seek0!;
                        count0 = rows0.Count;
                        slot0SeekNarrowed = true;
                        if (rows0.Count == 0)
                        {
                            _twoTableOuterSlot = 0;
                            return [];
                        }
                        if (TryFastIndexedInnerProbe(0, rows0, candidateOuterSeekNarrowed: true, candidateOuterStreamFiltered: false, candidateOuterStreamAnyWhereFailed: false, out List<RowId?[]>? fast0, out failure))
                        {
                            return fast0;
                        }
                        if (failure is not null)
                        {
                            return null;
                        }
                    }
                    else if (failure is not null)
                    {
                        return null;
                    }

                    if (rows0 is null
                        && readers[1]!.Scan.Navigator.PageCount > 1
                        && CompositeIndexSeek.TryCollectSlotCandidates(plan, 1, database, parameters, out List<RowId>? seek1, out failure))
                    {
                        rows1 = seek1!;
                        count1 = rows1.Count;
                        slot1SeekNarrowed = true;
                        if (rows1.Count == 0)
                        {
                            _twoTableOuterSlot = 1;
                            return [];
                        }
                        if (TryFastIndexedInnerProbe(1, rows1, candidateOuterSeekNarrowed: true, candidateOuterStreamFiltered: false, candidateOuterStreamAnyWhereFailed: false, out List<RowId?[]>? fast1, out failure))
                        {
                            return fast1;
                        }
                        if (failure is not null)
                        {
                            return null;
                        }
                    }
                    else if (failure is not null)
                    {
                        return null;
                    }
                }

                if (rows0 is null)
                {
                    rows0 = AcquireSlotRows(0, out count0, out slot0SeekNarrowed, out slot0StreamFiltered, out slot0StreamAnyWhereFailed, out failure);
                    if (rows0 is null)
                    {
                        return null;
                    }
                    if (rows0.Count == 0 && two.Form == TwoTableJoinForm.InnerEquality && (slot0SeekNarrowed || (slot0StreamFiltered && !slot0StreamAnyWhereFailed)))
                    {
                        return [];
                    }
                }
                if (rows1 is null)
                {
                    rows1 = AcquireSlotRows(1, out count1, out slot1SeekNarrowed, out slot1StreamFiltered, out slot1StreamAnyWhereFailed, out failure);
                    if (rows1 is null)
                    {
                        return null;
                    }
                    if (rows1.Count == 0 && two.Form == TwoTableJoinForm.InnerEquality && (slot1SeekNarrowed || (slot1StreamFiltered && !slot1StreamAnyWhereFailed)))
                    {
                        return [];
                    }
                }
            }

            if (isDynasetBothIndexed)
            {
                if ((long)count0 * count1 > PairBudget)
                {
                    failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.JoinSize", $"{count0} x {count1} candidate pairs: the nested loop is bounded at {PairBudget}");
                    return null;
                }
                return ProduceTwoTableDynasetBothIndexed(two, rows0, rows1, out failure);
            }
            int outerSlot = two.Form switch
            {
                TwoTableJoinForm.Cross => count0 > count1 ? 0 : 1,
                TwoTableJoinForm.LeftEquality => 0,
                TwoTableJoinForm.RightEquality => 1,
                _ => (two.LeftIndex is not null, two.RightIndex is not null) switch
                {
                    (true, false) => 1,
                    (false, true) => 0,
                    _ => count0 < count1 ? 0 : 1,
                },
            };
            int innerSlot = 1 - outerSlot;
            _twoTableOuterSlot = outerSlot;
            List<RowId> outerRows = outerSlot == 0 ? rows0 : rows1;
            List<RowId> innerStorage = innerSlot == 0 ? rows0 : rows1;
            if (two.Form == TwoTableJoinForm.Cross)
            {
                if ((long)count0 * count1 > PairBudget)
                {
                    failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.JoinSize", $"{count0} x {count1} candidate pairs: the cross product is bounded at {PairBudget}");
                    return null;
                }
                // evidence/r-def-expr-sql/sql-join-syntax-forms (0de19f645c.a1 call 7: SELECT Dm.ID FROM Dm, One):
                // a 2-table single-page Snapshot cross join with no WHERE where one side has <= 1 row (and the other <= 8)
                // is join-order-invariant when every physical index on the multi-row side agrees with its physical RowId order.
                bool invariantSingleSide = kind == ResultKind.Snapshot
                    && singlePage
                    && plan.Where is null
                    && count0 <= 8 && count1 <= 8
                    && (count0 <= 1 || count1 <= 1);
                if (invariantSingleSide)
                {
                    if ((count0 > 1 && !AllIndexesMatchPhysicalOrder(0, rows0, out failure))
                        || (count1 > 1 && !AllIndexesMatchPhysicalOrder(1, rows1, out failure)))
                    {
                        if (failure is not null)
                        {
                            return null;
                        }
                        invariantSingleSide = false;
                    }
                }
                bool isRecordedInsertSelfCross = false;
                if (forInsertSelect
                    && kind == ResultKind.Snapshot
                    && !derived
                    && !plan.Grouped
                    && plan.Predicate == SelectPredicate.All
                    && plan.Top is null
                    && plan.Order.Count == 0
                    && plan.Subqueries.Count == 0
                    && plan.ComplexExpansionList.Count == 0
                    && singlePage
                    && plan.Sources[0].Subquery is null
                    && plan.Sources[1].Subquery is null
                    && plan.Sources[0].Table.FirstPage == plan.Sources[1].Table.FirstPage
                    && string.Equals(plan.Sources[0].TableName, plan.Sources[1].TableName, StringComparison.OrdinalIgnoreCase))
                {
                    TableDefinition selfTable = plan.Sources[0].Table;
                    IndexDescriptorRules crossIdxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
                    bool singleAscLongPk = selfTable.TableType == 0x4E
                        && selfTable.PhysicalIndexes.Count == 1
                        && selfTable.LogicalIndexes.Count == 1
                        && selfTable.LogicalIndexes[0].IndexType == crossIdxRules.PrimaryKeyType
                        && selfTable.PhysicalOf(selfTable.LogicalIndexes[0]) is { Columns: [{ Ascending: true } pkCol] } pkPhys
                        && !pkPhys.IgnoreNulls(crossIdxRules)
                        && selfTable.Columns.FirstOrDefault(c => c.PhysicalNumber == pkCol.PhysicalNumber) is { TypeCode: Format.NativeTypes.Long, CalculatedResultType: null };
                    // evidence/r-q105-ready-gate/dao-getrows-large-blocks-and-ceilings-accdb-mdb (745e81e868.a1 call 39):
                    // ACCDB WHERE-less 2-way self-cross INSERT INTO T400 ... FROM H20 AS a, H20 AS b (<= 20 rows, single page).
                    bool admittedWhereLessAccdb = plan.Where is null
                        && count0 <= 20
                        && database is ISqlSchemaDatabase crossSchemaDb
                        && crossSchemaDb.OpenSchemaWriter(out _) is { IsVerifiedAccdb: true };
                    // evidence/r-q102-ready-gate/pwd-newpassword-and-compact-fragmented-accdb-mdb (7874121c9e.a1 calls 179-182 ACCDB,
                    // 240-243 MDB; accdb-frag-before-compact pages 56/77/98/119/140 & mdb-frag-before-compact pages 33/54):
                    // ACCDB & MDB 2-way self-cross INSERT INTO FragA/FragB ... FROM Seed AS s1, Seed AS s2 WHERE s1.N < 5 / >= 5
                    // (<= 10 rows, single page; outerSlot = 1 = s2 outer, s1 inner).
                    bool admittedSlot0PkRange = plan.Where is not null
                        && plan.IsTwoWaySelfCrossSlot0PkRangeWhere
                        && count0 <= 10;
                    if (singleAscLongPk && (admittedWhereLessAccdb || admittedSlot0PkRange))
                    {
                        if (!AllIndexesMatchPhysicalOrder(0, rows0, out failure))
                        {
                            if (failure is not null)
                            {
                                return null;
                            }
                        }
                        else
                        {
                            isRecordedInsertSelfCross = true;
                        }
                    }
                }
                _joinOrderIdentified = (kind == ResultKind.Snapshot
                        && singlePage
                        && count0 <= 6 && count1 <= 6
                        && plan.Sources[0].Table.PhysicalIndexes.Count == 0
                        && plan.Sources[1].Table.PhysicalIndexes.Count == 0
                        && !two.WhereTouchesBothOrIndexed)
                    || invariantSingleSide
                    || isRecordedInsertSelfCross;
                var crossList = new List<RowId?[]>(outerRows.Count * innerStorage.Count);
                foreach (RowId o in outerRows)
                {
                    foreach (RowId i in innerStorage)
                    {
                        var t = new RowId?[2];
                        t[outerSlot] = o;
                        t[innerSlot] = i;
                        crossList.Add(t);
                    }
                }
                return crossList;
            }

            Format.PhysicalIndex? innerIndex = innerSlot == 0 ? two.LeftIndex : two.RightIndex;
            Format.PhysicalIndex? outerIndex = outerSlot == 0 ? two.LeftIndex : two.RightIndex;
            bool innerAmbiguous = innerSlot == 0 ? two.AmbiguousLeftIndex : two.AmbiguousRightIndex;
            bool outerAmbiguous = outerSlot == 0 ? two.AmbiguousLeftIndex : two.AmbiguousRightIndex;
            IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
            bool isLongEquality = two.LeftKey!.TypeCode == Format.NativeTypes.Long
                && two.RightKey!.TypeCode == Format.NativeTypes.Long;
            bool isNonCalcLongEquality = isLongEquality
                && two.LeftKey!.CalculatedResultType is null
                && two.RightKey!.CalculatedResultType is null;
            bool innerIndexValidAsc = !innerAmbiguous
                && innerIndex is { Columns: [{ Ascending: true }] } innerSingleCheck
                && !innerSingleCheck.IgnoreNulls(idxRules);
            bool outerIndexValidAsc = outerIndex is null
                || (!outerAmbiguous
                    && outerIndex is { Columns: [{ Ascending: true }] } outerSingleCheck
                    && !outerSingleCheck.IgnoreNulls(idxRules));
            bool isRecordedOrderedTwoTableInnerLongJoin = kind == ResultKind.Snapshot
                && !derived
                && !plan.Grouped
                && plan.Predicate == SelectPredicate.All
                && plan.Where is null
                && plan.Order.Count > 0
                && !plan.Order.Any(static o => o.MemoPrefix)
                && plan.Top is not { Percent: true }
                && plan.Tree is JoinNode { Kind: JoinKind.Inner }
                && two.Form == TwoTableJoinForm.InnerEquality
                && !two.HasExtraWhere
                && isNonCalcLongEquality
                && singlePage
                && count0 < count1
                && ((two.LeftIndex is null && two.RightIndex is null && innerStorage.Count >= 16)
                    || (two.LeftIndex is { Columns: [{ Ascending: true }] } leftSingle
                        && !leftSingle.IgnoreNulls(idxRules)
                        && two.RightIndex is { Columns: [{ Ascending: true }] } rightSingle
                        && !rightSingle.IgnoreNulls(idxRules)
                        && innerIndexValidAsc));
            // evidence/r-par-1/order-join-duplicate-matches (eb3683de21.a1 calls j1..j20):
            // unordered single-page Snapshot two-table LONG equality joins (INNER, reversed INNER, LEFT, RIGHT, and comma WHERE)
            // with no extra WHERE, no TOP/DISTINCTROW/GROUP BY/ORDER BY/subqueries, and distinct row counts when both sides
            // share index presence: indexed inner uses its ascending non-IgnoreNulls index; unindexed >= 16-row non-Null inner
            // builds ACE 16's ApplyAceQuicksort temp index.
            bool isRecordedSinglePageTwoTableLongJoin = kind == ResultKind.Snapshot
                && !derived
                && !plan.Grouped
                && plan.Predicate == SelectPredicate.All
                && plan.Top is null
                && plan.Order.Count == 0
                && plan.Subqueries.Count == 0
                && singlePage
                && isNonCalcLongEquality
                && !two.HasExtraWhere
                && !two.WhereTouchesBothOrIndexed
                && outerIndexValidAsc
                && (two.Form != TwoTableJoinForm.InnerEquality
                    || (two.LeftIndex is not null) != (two.RightIndex is not null)
                    || count0 != count1);
            // evidence/r-par-1/err-join-excludes-bad-row (f95939f5c0.a1 calls j1..j4):
            // unordered Snapshot two-table LONG INNER/LEFT equality JoinNode (no TOP/DISTINCTROW/GROUP BY/ORDER BY/subqueries)
            // where both sides have single-column ascending non-IgnoreNulls PRIMARY KEY indexes on the join key,
            // INNER has single-page outer (smaller row count) with multi-page inner (optional single-table unindexed WHERE),
            // and LEFT has multi-page outer whose PK order matches physical storage order with single-page inner and no extra WHERE.
            bool outerSinglePage = readers[outerSlot]!.Scan.Navigator.PageCount <= 1;
            bool innerSinglePage = readers[innerSlot]!.Scan.Navigator.PageCount <= 1;
            bool isRecordedMultiPagePkTwoTableLongJoin = kind == ResultKind.Snapshot
                && !derived
                && !plan.Grouped
                && plan.Predicate == SelectPredicate.All
                && plan.Top is null
                && plan.Order.Count == 0
                && plan.Subqueries.Count == 0
                && !singlePage
                && plan.Tree is JoinNode
                && isNonCalcLongEquality
                && !two.WhereTouchesBothOrIndexed
                && two.LeftIndex is { Columns: [{ Ascending: true }] } leftPk
                && !two.AmbiguousLeftIndex
                && !leftPk.IgnoreNulls(idxRules)
                && IsPrimaryKeyIndex(plan.Sources[0].Table, leftPk, idxRules)
                && two.RightIndex is { Columns: [{ Ascending: true }] } rightPk
                && !two.AmbiguousRightIndex
                && !rightPk.IgnoreNulls(idxRules)
                && IsPrimaryKeyIndex(plan.Sources[1].Table, rightPk, idxRules)
                && ((two.Form == TwoTableJoinForm.InnerEquality && count0 != count1 && outerSinglePage && !innerSinglePage)
                    || (two.Form == TwoTableJoinForm.LeftEquality && !two.HasExtraWhere && !outerSinglePage && innerSinglePage));
            if (isRecordedMultiPagePkTwoTableLongJoin && two.Form == TwoTableJoinForm.LeftEquality)
            {
                if (!IndexMatchesPhysicalOrder(outerSlot, two.LeftIndex!, outerRows, out failure))
                {
                    if (failure is not null)
                    {
                        return null;
                    }
                    isRecordedMultiPagePkTwoTableLongJoin = false;
                }
            }
            bool isNonCalcTextEquality = two.LeftKey!.TypeCode == Format.NativeTypes.Text
                && two.RightKey!.TypeCode == Format.NativeTypes.Text
                && two.LeftKey!.CalculatedResultType is null
                && two.RightKey!.CalculatedResultType is null;
            bool isRecordedOrderedTwoTableInnerUnindexedTextSinglePage = kind is ResultKind.Snapshot or ResultKind.Dynaset
                && !derived
                && !plan.Grouped
                && plan.Predicate == SelectPredicate.All
                && plan.Order.Count > 0
                && !plan.Order.Any(static o => o.MemoPrefix)
                && plan.Top is null
                && plan.Tree is JoinNode { Kind: JoinKind.Inner }
                && two.Form == TwoTableJoinForm.InnerEquality
                && !two.WhereTouchesBothOrIndexed
                && isNonCalcTextEquality
                && count0 != count1
                && singlePage
                && two.LeftIndex is null
                && two.RightIndex is null;
            List<RowId> innerRows;
            bool innerOrderKnown;
            bool unindexedInnerTempSorted = false;
            bool innerSeekNarrowed = innerSlot == 0 ? slot0SeekNarrowed : slot1SeekNarrowed;
            bool innerStreamFiltered = innerSlot == 0 ? slot0StreamFiltered : slot1StreamFiltered;
            if (innerIndex is not null)
            {
                if (innerSeekNarrowed || (innerStreamFiltered && !isRecordedMultiPagePkTwoTableLongJoin))
                {
                    innerRows = innerStorage;
                    innerOrderKnown = false;
                }
                else if (innerStorage.Count <= 1)
                {
                    innerRows = innerStorage;
                    innerOrderKnown = true;
                }
                else if (!innerAmbiguous && innerIndex.Columns[0].Ascending)
                {
                    IndexNavigator? nav = database.OpenIndex(plan.Sources[innerSlot].Table, innerIndex, out string? indexFailure);
                    if (indexFailure is not null)
                    {
                        failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", indexFailure);
                        return null;
                    }
                    if (nav is not null)
                    {
                        var indexed = new List<RowId>(innerStorage.Count);
                        for (IndexPosition? at = nav.First(); at is { } p; at = nav.Next(p))
                        {
                            indexed.Add(p.Row);
                        }
                        if (nav.LastFailure is { } navFailure)
                        {
                            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", navFailure.Predicate);
                            return null;
                        }
                        innerRows = indexed;
                        innerOrderKnown = true;
                    }
                    else
                    {
                        innerRows = innerStorage;
                        innerOrderKnown = false;
                    }
                }
                else
                {
                    innerRows = innerStorage;
                    innerOrderKnown = false;
                }
            }
            else if ((isRecordedOrderedTwoTableInnerLongJoin || (isRecordedSinglePageTwoTableLongJoin && outerRows.Count >= 16))
                && innerStorage.Count >= 16)
            {
                // evidence/r-par-1/order-join-ties-top-and-group-ties (061eb7d967.a1 calls g1..g5: JL INNER JOIN JR)
                // and evidence/r-par-1/order-join-duplicate-matches (eb3683de21.a1 calls j1..j5, j8, j14):
                // for an unindexed >= 16-row inner side of a LONG equality join (with >= 16-row outer side),
                // ACE 16 sorts the inner table on its join key with ApplyAceQuicksort (temp index build) before probing.
                ColumnDescriptor innerKeyCol = innerSlot == 0 ? two.LeftKey! : two.RightKey!;
                RowReader innerReader = readers[innerSlot]!;
                var innerKeys = new long[innerStorage.Count];
                bool allNonNullLong = true;
                for (int r = 0; r < innerStorage.Count; r++)
                {
                    innerReader.Position(innerStorage[r]);
                    FieldResult kr = innerReader.Read(innerKeyCol);
                    if (!kr.Succeeded || kr.Value.Kind != NativeKind.Long)
                    {
                        allNonNullLong = false;
                        break;
                    }
                    innerKeys[r] = kr.Value.Integer;
                }
                if (allNonNullLong)
                {
                    int[] innerOrder = new int[innerStorage.Count];
                    for (int r = 0; r < innerOrder.Length; r++)
                    {
                        innerOrder[r] = r;
                    }
                    bool unusedRefused = false;
                    ApplyAceQuicksort(innerOrder, (int x, int y, ref bool _) => innerKeys[x].CompareTo(innerKeys[y]), ref unusedRefused);
                    innerRows = new List<RowId>(innerStorage.Count);
                    for (int r = 0; r < innerOrder.Length; r++)
                    {
                        innerRows.Add(innerStorage[innerOrder[r]]);
                    }
                    innerOrderKnown = true;
                    unindexedInnerTempSorted = true;
                }
                else
                {
                    isRecordedOrderedTwoTableInnerLongJoin = false;
                    innerStorage.Reverse();
                    innerRows = innerStorage;
                    innerOrderKnown = true;
                }
            }
            else if (isRecordedOrderedTwoTableInnerUnindexedTextSinglePage
                && innerStorage.Count >= 16
                && Collation is { } textCollation)
            {
                // evidence/r-q115-tbo-recordcount-roworder/tbo-recordcount-and-roworder-accdb-mdb (r-q115-tbo-recordcount-roworder-v3.a1
                // calls a_pln_nopk_d/s ACCDB & m_pln_nopk_d/s MDB: Holdings (56 rows) INNER JOIN ShareholdersNoPk (20 rows)):
                // for an unindexed >= 16-row inner side of a Text equality join, ACE 16 builds its temp index on the
                // inner join key with ApplyAceQuicksort before probing.
                ColumnDescriptor innerKeyCol = innerSlot == 0 ? two.LeftKey! : two.RightKey!;
                RowReader innerReader = readers[innerSlot]!;
                var innerKeys = new string[innerStorage.Count];
                bool allNonNullText = true;
                for (int r = 0; r < innerStorage.Count; r++)
                {
                    innerReader.Position(innerStorage[r]);
                    FieldResult kr = innerReader.Read(innerKeyCol);
                    if (!kr.Succeeded || kr.Value.Kind != NativeKind.Text)
                    {
                        allNonNullText = false;
                        break;
                    }
                    innerKeys[r] = kr.Value.Text ?? "";
                }
                if (allNonNullText)
                {
                    int[] innerOrder = new int[innerStorage.Count];
                    for (int r = 0; r < innerOrder.Length; r++)
                    {
                        innerOrder[r] = r;
                    }
                    bool cmpFailed = false;
                    ApplyAceQuicksort(innerOrder, (int x, int y, ref bool r) =>
                    {
                        if (!textCollation.TryCompare(innerKeys[x], innerKeys[y], out int c))
                        {
                            r = true;
                            return 0;
                        }
                        return c;
                    }, ref cmpFailed);
                    if (!cmpFailed)
                    {
                        innerRows = new List<RowId>(innerStorage.Count);
                        for (int r = 0; r < innerOrder.Length; r++)
                        {
                            innerRows.Add(innerStorage[innerOrder[r]]);
                        }
                        innerOrderKnown = true;
                        unindexedInnerTempSorted = true;
                    }
                    else
                    {
                        isRecordedOrderedTwoTableInnerUnindexedTextSinglePage = false;
                        innerStorage.Reverse();
                        innerRows = innerStorage;
                        innerOrderKnown = true;
                    }
                }
                else
                {
                    isRecordedOrderedTwoTableInnerUnindexedTextSinglePage = false;
                    innerStorage.Reverse();
                    innerRows = innerStorage;
                    innerOrderKnown = true;
                }
            }
            else
            {
                if (innerStorage.Count <= 15)
                {
                    innerStorage.Reverse();
                }
                innerRows = innerStorage;
                innerOrderKnown = innerStorage.Count <= 15;
            }
            _recordedOrderedTwoTableInnerLongJoin = isRecordedOrderedTwoTableInnerLongJoin && innerOrderKnown;
            // evidence/r-q115-tbo-recordcount-roworder/tbo-recordcount-and-roworder-accdb-mdb (r-q115-tbo-recordcount-roworder-v3.a1
            // calls a_apr_*/a_may_*/a_idx_*/a_pln_pk_*/a_pln_nopk_* ACCDB & m_apr_*/m_may_*/m_idx_*/m_pln_pk_*/m_pln_nopk_* MDB):
            // two-table INNER equality join with ORDER BY (Dynaset 2 and Snapshot 4, ACCDB and Jet 4 MDB) where either
            // (a) inner has an ascending non-IgnoreNulls single-column index (e.g. PK on Shareholders.Code) and outer is
            //     unindexed on the join key (with or without outer-only WHERE, single-page or multi-page), or
            // (b) both sides are unindexed single-page with non-calc Text equality keys and distinct table sizes:
            // reverses ties (-1) for <= 15 rows and uses ACE 16's ApplyAceQuicksort for >= 16 rows.
            bool outerOnlyWhere = plan.Where is null || plan.Where.Fields.All(f => f.Source == outerSlot);
            bool isRecordedOrderedTwoTableInnerTextOrLongPkJoin = kind is ResultKind.Snapshot or ResultKind.Dynaset
                && !derived
                && !plan.Grouped
                && plan.Predicate == SelectPredicate.All
                && plan.Order.Count > 0
                && !plan.Order.Any(static o => o.MemoPrefix)
                && plan.Top is null
                && plan.Tree is JoinNode { Kind: JoinKind.Inner }
                && two.Form == TwoTableJoinForm.InnerEquality
                && outerOnlyWhere
                && (isNonCalcTextEquality || isNonCalcLongEquality)
                && outerIndex is null
                && innerIndexValidAsc
                && innerOrderKnown;
            bool isRecordedOrderedTwoTableInnerUnindexedSinglePage = isRecordedOrderedTwoTableInnerUnindexedTextSinglePage
                && innerOrderKnown;
            _recordedOrderedTwoTableInnerJoin = isRecordedOrderedTwoTableInnerTextOrLongPkJoin
                || isRecordedOrderedTwoTableInnerUnindexedSinglePage;

            bool textUnindexedSnapshot = kind == ResultKind.Snapshot
                && two.Form is TwoTableJoinForm.InnerEquality or TwoTableJoinForm.LeftEquality
                && two.LeftKey!.TypeCode == Format.NativeTypes.Text
                && two.RightKey!.TypeCode == Format.NativeTypes.Text
                && two.LeftIndex is null
                && two.RightIndex is null;
            // r-fix-expr-sql/eq-decimal-bigint-groups (#29/#33: N.c = ND.x),
            // r-sql-1/b-join-bound-types (#26: N.s = N.d, #36: N.c = N.d):
            // equal-size (<= 6 x <= 6) single-page Snapshot unindexed INNER JOIN ... ON with no extra WHERE on
            // the recorded cross-numeric pairs uses the same outer-second / inner-reversed storage order.
            bool numericCrossTypeUnindexedSnapshot = kind == ResultKind.Snapshot
                && plan.Tree is JoinNode
                && two.Form == TwoTableJoinForm.InnerEquality
                && count0 == count1
                && two.LeftIndex is null
                && two.RightIndex is null
                && !two.HasExtraWhere
                && IsRecordedCrossNumericJoinPair(two.LeftKey!, two.RightKey!);
            bool identifiedSmallSinglePage = singlePage
                && count0 <= 6 && count1 <= 6
                && ((kind is ResultKind.Snapshot or ResultKind.Dynaset && isLongEquality)
                    || textUnindexedSnapshot
                    || numericCrossTypeUnindexedSnapshot)
                && !two.WhereTouchesBothOrIndexed
                && innerOrderKnown;
            bool identifiedRecordedSinglePageLong = isRecordedSinglePageTwoTableLongJoin
                && innerOrderKnown
                && (innerIndex is not null ? innerIndexValidAsc : unindexedInnerTempSorted);
            bool identifiedRecordedMultiPagePk = isRecordedMultiPagePkTwoTableLongJoin && innerOrderKnown;
            _joinOrderIdentified = identifiedSmallSinglePage
                || identifiedRecordedSinglePageLong
                || identifiedRecordedMultiPagePk;

            if (plan.Tree is CrossNode)
            {
                if (two.Form == TwoTableJoinForm.InnerEquality && !two.HasExtraWhere)
                {
                    if (TryProduceTwoTableLongHashJoin(two, join: null, outerSlot, innerSlot, outerRows, innerRows, out List<RowId?[]>? hashPairs, out bool _, out failure))
                    {
                        if (failure is { FailureCode: "HashJoinMemoryLimit" } && executionOptions?.TempStore is not null)
                        {
                            failure = null;
                        }
                        else
                        {
                            _whereConsumedByTwoTableHash = two.IsCommaJoin;
                            return hashPairs;
                        }
                    }
                    else if (failure is not null)
                    {
                        if (failure.FailureCode == "HashJoinMemoryLimit" && executionOptions?.TempStore is not null)
                        {
                            failure = null;
                        }
                        else
                        {
                            return null;
                        }
                    }
                    if (TryProduceTwoTableTextHashJoin(two, join: null, outerSlot, innerSlot, outerRows, innerRows, out List<RowId?[]>? textHashPairs, out bool _, out failure))
                    {
                        if (failure is { FailureCode: "HashJoinMemoryLimit" } && executionOptions?.TempStore is not null)
                        {
                            failure = null;
                        }
                        else
                        {
                            _whereConsumedByTwoTableHash = two.IsCommaJoin;
                            return textHashPairs;
                        }
                    }
                    else if (failure is not null)
                    {
                        if (failure.FailureCode == "HashJoinMemoryLimit" && executionOptions?.TempStore is not null)
                        {
                            failure = null;
                        }
                        else
                        {
                            return null;
                        }
                    }
                }
                if (TryProduceTwoTableGraceHashJoin(two, join: null, outerSlot, innerSlot, outerRows, innerRows, out List<RowId?[]>? graceCommaPairs, out bool graceCommaConsumedWhere, out failure))
                {
                    _whereConsumedByTwoTableHash = graceCommaConsumedWhere;
                    return graceCommaPairs;
                }
                if (failure is not null)
                {
                    return null;
                }
                if ((long)outerRows.Count * innerRows.Count > PairBudget)
                {
                    failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.JoinSize", $"{outerRows.Count} x {innerRows.Count} candidate pairs: the nested loop is bounded at {PairBudget}");
                    return null;
                }
                // Comma equality join (FROM A, B WHERE A.k = B.k): emit pairs in (outer, inner) order; Qualifying applies WHERE.
                var pairs = new List<RowId?[]>(outerRows.Count * innerRows.Count);
                foreach (RowId o in outerRows)
                {
                    foreach (RowId i in innerRows)
                    {
                        var t = new RowId?[2];
                        t[outerSlot] = o;
                        t[innerSlot] = i;
                        pairs.Add(t);
                    }
                }
                return pairs;
            }

            var join = (JoinNode)plan.Tree!;
            if (two.Form is TwoTableJoinForm.InnerEquality or TwoTableJoinForm.LeftEquality or TwoTableJoinForm.RightEquality)
            {
                if (TryProduceTwoTableLongHashJoin(two, join, outerSlot, innerSlot, outerRows, innerRows, out List<RowId?[]>? hashList, out bool longConsumedWhere, out failure))
                {
                    if (failure is { FailureCode: "HashJoinMemoryLimit" } && executionOptions?.TempStore is not null)
                    {
                        failure = null;
                    }
                    else
                    {
                        _whereConsumedByTwoTableHash = longConsumedWhere;
                        return hashList;
                    }
                }
                else if (failure is not null)
                {
                    if (failure.FailureCode == "HashJoinMemoryLimit" && executionOptions?.TempStore is not null)
                    {
                        failure = null;
                    }
                    else
                    {
                        return null;
                    }
                }
                if (TryProduceTwoTableTextHashJoin(two, join, outerSlot, innerSlot, outerRows, innerRows, out List<RowId?[]>? textHashList, out bool textConsumedWhere, out failure))
                {
                    if (failure is { FailureCode: "HashJoinMemoryLimit" } && executionOptions?.TempStore is not null)
                    {
                        failure = null;
                    }
                    else
                    {
                        _whereConsumedByTwoTableHash = textConsumedWhere;
                        return textHashList;
                    }
                }
                else if (failure is not null)
                {
                    if (failure.FailureCode == "HashJoinMemoryLimit" && executionOptions?.TempStore is not null)
                    {
                        failure = null;
                    }
                    else
                    {
                        return null;
                    }
                }
            }
            if (TryProduceTwoTableGraceHashJoin(two, join, outerSlot, innerSlot, outerRows, innerRows, out List<RowId?[]>? graceList, out bool graceConsumedWhere, out failure))
            {
                _whereConsumedByTwoTableHash = graceConsumedWhere;
                return graceList;
            }
            if (failure is not null)
            {
                return null;
            }
            if ((long)outerRows.Count * innerRows.Count > PairBudget)
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.JoinSize", $"{outerRows.Count} x {innerRows.Count} candidate pairs: the nested loop is bounded at {PairBudget}");
                return null;
            }
            var list = new List<RowId?[]>();
            var probeTuple = new RowId?[2];
            foreach (RowId o in outerRows)
            {
                bool matched = false;
                foreach (RowId i in innerRows)
                {
                    probeTuple[outerSlot] = o;
                    probeTuple[innerSlot] = i;
                    StandOn(probeTuple);
                    RowTest test = TestTwoTableJoinCondition(join, two, out SqlFailure? condFail);
                    if (condFail is not null)
                    {
                        failure = condFail;
                        return null;
                    }
                    if (test == RowTest.Match)
                    {
                        matched = true;
                        list.Add([probeTuple[0], probeTuple[1]]);
                    }
                }
                if (!matched && join.Kind != JoinKind.Inner)
                {
                    var t = new RowId?[2];
                    t[outerSlot] = o;
                    list.Add(t);
                }
            }
            return list;
        }

        private List<RowId>? ScanAllFiltered(int slot, out int totalScanned, out bool anyWhereFailed, out SqlFailure? failure)
        {
            totalScanned = 0;
            anyWhereFailed = false;
            failure = null;
            var list = new List<RowId>();
            RowReader reader = readers[slot]!;
            int steps = 0;
            for (RowId? root = reader.Scan.Next(null); root is { } r; root = reader.Scan.Next(r))
            {
                if ((++steps & 4095) == 0 && cancellationToken.IsCancellationRequested)
                {
                    failure = SqlFailure.Canceled(SqlPhase.Open);
                    return null;
                }
                totalScanned++;
                RowTest wt = TestSingleSlotWhere(slot, r);
                if (wt == RowTest.NoMatch)
                {
                    continue;
                }
                if (wt == RowTest.Failed)
                {
                    anyWhereFailed = true;
                }
                list.Add(r);
            }
            if (reader.Scan.LastFailure is { } f)
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", f.Predicate);
                return null;
            }
            return list;
        }

        /// <summary>
        /// O(K log M + J) indexed nested-loop B-tree lookup for two-table homogeneous LONG/TEXT equality joins when
        /// the outer row set is small relative to a multi-page inner table with a single-column ascending non-IgnoreNulls
        /// join-key index. Visits inner matches in exact ascending <paramref name="innerIndex"/> order without scanning
        /// or hashing the inner table, evaluating pure <c>WHERE</c> predicates inline.
        /// </summary>
        private bool TryProduceTwoTableIndexedInnerJoin(
            TwoTableJoin two,
            JoinNode join,
            int outerSlot,
            int innerSlot,
            List<RowId> outerRows,
            bool outerStreamFiltered,
            bool outerStreamAnyWhereFailed,
            PhysicalIndex innerIndex,
            out List<RowId?[]>? result,
            out bool consumedWhere,
            out SqlFailure? failure)
        {
            result = null;
            consumedWhere = false;
            failure = null;

            ColumnDescriptor? outerKey = outerSlot == 0 ? two.LeftKey : two.RightKey;
            ColumnDescriptor? innerKey = innerSlot == 0 ? two.LeftKey : two.RightKey;
            if (outerKey is null
                || innerKey is null
                || outerKey.CalculatedResultType is not null
                || innerKey.CalculatedResultType is not null
                || !HasExactTwoTableEqualityPredicate(join.On, two.LeftKey!, two.RightKey!)
                || readers[outerSlot] is not { } outerReader
                || readers[innerSlot] is null)
            {
                return false;
            }

            bool isLong;
            FieldKeyCodec codec;
            if (outerKey.TypeCode == NativeTypes.Long && innerKey.TypeCode == NativeTypes.Long)
            {
                isLong = true;
                if (IndexKeys.CodecFor(innerKey, out _, ascending: true) is not { } longCodec)
                {
                    return false;
                }
                codec = longCodec;
            }
            else if (outerKey.TypeCode == NativeTypes.Text && innerKey.TypeCode == NativeTypes.Text)
            {
                isLong = false;
                if (plan.Context.Compare != TextCompareMode.Database
                    || Collation is not DatabaseCollation dbCol
                    || dbCol.Sort is not { } sort
                    || innerKey.TextSort is not { } colSort
                    || colSort != dbCol.Order)
                {
                    return false;
                }
                codec = new FieldKeyCodec(NativeTypes.Text, sort);
            }
            else
            {
                return false;
            }

            IndexNavigator? nav = database.OpenIndex(plan.Sources[innerSlot].Table, innerIndex, out string? indexFailure);
            if (indexFailure is not null)
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", indexFailure);
                return false;
            }
            if (nav is null)
            {
                return false;
            }

            bool isOuterJoin = join.Kind != JoinKind.Inner;
            bool inlineWhere = plan.Where is { UsesSubqueries: false, UsesDomainFunctions: false, HasVolatileOrHostCall: false }
                && !plan.IsDomainAggregate;
            int singleWhereSlot = inlineWhere ? ClassifySingleSlotWhere() : -1;
            bool preFilterOuter = inlineWhere && singleWhereSlot == outerSlot;
            bool outerAlreadyPassed = preFilterOuter && outerStreamFiltered && !outerStreamAnyWhereFailed;
            bool savedHasWhereMatch = _hasWhereMatch;
            bool succeeded = false;

            char[]? charScratch = isLong ? null : ArrayPool<char>.Shared.Rent(256);
            byte[]? keyScratch = isLong ? null : ArrayPool<byte>.Shared.Rent(1024);
            Span<byte> longKeyBuf = stackalloc byte[16];
            try
            {
                var list = new List<RowId?[]>(Math.Min(256, outerRows.Count));
                var probeTuple = new RowId?[2];
                for (int oi = 0; oi < outerRows.Count; oi++)
                {
                    if ((oi & 4095) == 0 && cancellationToken.IsCancellationRequested)
                    {
                        failure = SqlFailure.Canceled(SqlPhase.Open);
                        return false;
                    }
                    RowId o = outerRows[oi];
                    bool outerWhereFailed = false;
                    if (preFilterOuter && !outerAlreadyPassed)
                    {
                        RowTest owt = TestSingleSlotWhere(outerSlot, o);
                        if (owt == RowTest.NoMatch)
                        {
                            continue;
                        }
                        if (owt == RowTest.Failed)
                        {
                            outerWhereFailed = true;
                        }
                    }
                    else
                    {
                        outerReader.Position(o);
                    }

                    scoped ReadOnlySpan<byte> encodedKey = default;
                    bool isNull;
                    if (isLong)
                    {
                        FieldResult fr = outerReader.Read(outerKey);
                        if (!fr.Succeeded)
                        {
                            return false;
                        }
                        if (fr.Value.Kind != NativeKind.Long)
                        {
                            isNull = true;
                        }
                        else
                        {
                            isNull = false;
                            if (!IndexKeys.TryWriteField(longKeyBuf, codec, ascending: true, new KeyValue(KeyValueKind.Integer, Integer: (int)fr.Value.Integer), out int written))
                            {
                                return false;
                            }
                            encodedKey = longKeyBuf[..written];
                        }
                    }
                    else
                    {
                        if (!TryEncodeTextColumnKey(outerReader, outerKey, codec, ref charScratch!, ref keyScratch!, out int keyLen, out isNull))
                        {
                            return false;
                        }
                        if (!isNull)
                        {
                            if (keyLen > IndexKeys.RetainedPrefix)
                            {
                                return false;
                            }
                            encodedKey = keyScratch.AsSpan(0, keyLen);
                        }
                    }

                    bool matched = false;
                    if (!isNull)
                    {
                        int dupSteps = 0;
                        for (IndexPosition? p = nav.LowerBound(KeyBound.Low(encodedKey)); p is { } at; p = nav.Next(at))
                        {
                            if ((++dupSteps & 4095) == 0 && cancellationToken.IsCancellationRequested)
                            {
                                failure = SqlFailure.Canceled(SqlPhase.Open);
                                return false;
                            }
                            if (nav.LastFailure is { } nf)
                            {
                                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", nf.Predicate);
                                return false;
                            }
                            int? cmp = nav.CompareKey(at, encodedKey);
                            if (nav.LastFailure is { } nfCmp)
                            {
                                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", nfCmp.Predicate);
                                return false;
                            }
                            if (cmp != 0)
                            {
                                break;
                            }
                            probeTuple[outerSlot] = o;
                            probeTuple[innerSlot] = at.Row;
                            if (!isLong)
                            {
                                StandOn(probeTuple);
                                RowTest test = TestTwoTableJoinCondition(join, two, out SqlFailure? condFail);
                                if (condFail is not null)
                                {
                                    failure = condFail;
                                    return false;
                                }
                                if (test != RowTest.Match)
                                {
                                    continue;
                                }
                            }
                            matched = true;
                            if (inlineWhere)
                            {
                                if (preFilterOuter && !outerWhereFailed)
                                {
                                    _hasWhereMatch = true;
                                }
                                else
                                {
                                    if (isLong)
                                    {
                                        StandOn(probeTuple);
                                    }
                                    if (WhereCurrent(out SqlFailure? whereFail) is not bool keep)
                                    {
                                        failure = whereFail;
                                        return false;
                                    }
                                    if (!keep)
                                    {
                                        continue;
                                    }
                                }
                            }
                            if (list.Count >= PairBudget)
                            {
                                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.JoinSize", $"hash join exceeded {PairBudget} materialized pairs");
                                return false;
                            }
                            list.Add([probeTuple[0], probeTuple[1]]);
                        }
                        if (nav.LastFailure is { } nfEnd)
                        {
                            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", nfEnd.Predicate);
                            return false;
                        }
                    }

                    if (!matched && isOuterJoin)
                    {
                        probeTuple[outerSlot] = o;
                        probeTuple[innerSlot] = null;
                        if (inlineWhere)
                        {
                            if (preFilterOuter && !outerWhereFailed)
                            {
                                _hasWhereMatch = true;
                            }
                            else
                            {
                                StandOn(probeTuple);
                                if (WhereCurrent(out SqlFailure? whereFail) is not bool keep)
                                {
                                    failure = whereFail;
                                    return false;
                                }
                                if (!keep)
                                {
                                    continue;
                                }
                            }
                        }
                        if (list.Count >= PairBudget)
                        {
                            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.JoinSize", $"hash join exceeded {PairBudget} materialized pairs");
                            return false;
                        }
                        list.Add([probeTuple[0], probeTuple[1]]);
                    }
                }

                result = list;
                consumedWhere = inlineWhere;
                succeeded = true;
                return true;
            }
            finally
            {
                if (!succeeded && failure is null)
                {
                    _hasWhereMatch = savedHasWhereMatch;
                }
                if (charScratch is not null)
                {
                    ArrayPool<char>.Shared.Return(charScratch);
                }
                if (keyScratch is not null)
                {
                    ArrayPool<byte>.Shared.Return(keyScratch);
                }
            }
        }

        private RowTest TestSingleSlotWhere(int slot, RowId rowId)
        {
            _nullExtended[slot] = false;
            RowReader reader = readers[slot]!;
            reader.Position(rowId);
            bool prevRt = reader.QueryTextRoundTrip;
            reader.QueryTextRoundTrip = false;
            try
            {
                return plan.Where!.Test(this);
            }
            finally
            {
                reader.QueryTextRoundTrip = prevRt;
            }
        }

        private int ClassifySingleSlotWhere()
        {
            if (plan.Where is not { Fields.Count: > 0 } where)
            {
                return -1;
            }
            int slot = where.Fields[0].Source;
            for (int i = 1; i < where.Fields.Count; i++)
            {
                if (where.Fields[i].Source != slot)
                {
                    return -1;
                }
            }
            return slot;
        }

        /// <summary>
        /// O(N + M + J) hash-join fast path for homogeneous non-calculated LONG two-table equality joins (Wave 3: SQL-01/SQL-02),
        /// preserving exact (outerRows, innerRows) emission order, Null non-matching, and outer-join null extension.
        /// Evaluates pure <c>WHERE</c> predicates inline (pre-filtering single-side predicates before probing/building while
        /// deferring row failures until a join match) so non-matching rows never materialize into <see cref="PairBudget"/>.
        /// Returns false (with failure == null) when inputs are ineligible or a read fails, falling back to nested loop.
        /// </summary>
        private bool TryProduceTwoTableLongHashJoin(
            TwoTableJoin two,
            JoinNode? join,
            int outerSlot,
            int innerSlot,
            List<RowId> outerRows,
            List<RowId> innerRows,
            out List<RowId?[]>? result,
            out bool consumedWhere,
            out SqlFailure? failure)
        {
            result = null;
            consumedWhere = false;
            failure = null;
            ColumnDescriptor? outerKey = outerSlot == 0 ? two.LeftKey : two.RightKey;
            ColumnDescriptor? innerKey = innerSlot == 0 ? two.LeftKey : two.RightKey;
            if (outerKey is not { TypeCode: NativeTypes.Long, CalculatedResultType: null }
                || innerKey is not { TypeCode: NativeTypes.Long, CalculatedResultType: null }
                || !HasExactTwoTableEqualityPredicate(join is not null ? join.On : plan.Where, two.LeftKey!, two.RightKey!)
                || readers[outerSlot] is not { } outerReader
                || readers[innerSlot] is not { } innerReader)
            {
                return false;
            }

            bool isOuterJoin = join is not null && join.Kind != JoinKind.Inner;
            bool inlineWhere = join is not null
                && plan.Where is { UsesSubqueries: false, UsesDomainFunctions: false, HasVolatileOrHostCall: false }
                && !plan.IsDomainAggregate;
            int singleWhereSlot = inlineWhere ? ClassifySingleSlotWhere() : -1;
            bool preFilterOuter = inlineWhere && singleWhereSlot == outerSlot;
            bool preFilterInner = inlineWhere && singleWhereSlot == innerSlot && !isOuterJoin;
            bool savedHasWhereMatch = _hasWhereMatch;
            bool succeeded = false;

            SqlExecutionBudget? budget = executionOptions?.Budget;
            BudgetLease hashLease = default;
            if (budget is not null && innerRows.Count > 0)
            {
                long estimatedBytes = checked((long)innerRows.Count * 28L);
                if (!budget.TryReserve(BudgetAccount.OperatorState, estimatedBytes, out hashLease))
                {
                    failure = SqlFailure.ResourceExceeded(SqlPhase.Open, "HashJoinMemoryLimit", $"hash join build ({estimatedBytes} bytes) exceeded execution budget");
                    return false;
                }
            }
            try
            {
                var buckets = new Dictionary<int, (int Head, int Tail)>(preFilterInner ? Math.Min(innerRows.Count, 256) : innerRows.Count);
                int[] nextIdx = innerRows.Count > 0 ? new int[innerRows.Count] : [];
                bool anyInnerWhereFailed = false;
                int indexedInnerCount = 0;
                for (int idx = 0; idx < innerRows.Count; idx++)
                {
                    if ((idx & 4095) == 0 && cancellationToken.IsCancellationRequested)
                    {
                        failure = SqlFailure.Canceled(SqlPhase.Open);
                        return false;
                    }
                    RowId innerRow = innerRows[idx];
                    if (preFilterInner)
                    {
                        RowTest iwt = TestSingleSlotWhere(innerSlot, innerRow);
                        if (iwt == RowTest.NoMatch)
                        {
                            continue;
                        }
                        if (iwt == RowTest.Failed)
                        {
                            anyInnerWhereFailed = true;
                        }
                    }
                    else
                    {
                        innerReader.Position(innerRow);
                    }
                    FieldResult fr = innerReader.Read(innerKey);
                    if (!fr.Succeeded)
                    {
                        return false;
                    }
                    if (fr.Value.Kind != NativeKind.Long)
                    {
                        continue;
                    }
                    int key = (int)fr.Value.Integer;
                    nextIdx[idx] = -1;
                    if (buckets.TryGetValue(key, out (int Head, int Tail) chain))
                    {
                        nextIdx[chain.Tail] = idx;
                        buckets[key] = (chain.Head, idx);
                    }
                    else
                    {
                        buckets[key] = (idx, idx);
                    }
                    indexedInnerCount++;
                }

                if (indexedInnerCount == 0 && !isOuterJoin)
                {
                    result = [];
                    consumedWhere = inlineWhere;
                    succeeded = true;
                    return true;
                }

                var list = new List<RowId?[]>(inlineWhere ? Math.Min(256, outerRows.Count) : Math.Min(outerRows.Count, Math.Max(16, innerRows.Count)));
                var probeTuple = new RowId?[2];
                for (int oi = 0; oi < outerRows.Count; oi++)
                {
                    if ((oi & 4095) == 0 && cancellationToken.IsCancellationRequested)
                    {
                        failure = SqlFailure.Canceled(SqlPhase.Open);
                        return false;
                    }
                    RowId o = outerRows[oi];
                    bool outerWhereFailed = false;
                    if (preFilterOuter)
                    {
                        RowTest owt = TestSingleSlotWhere(outerSlot, o);
                        if (owt == RowTest.NoMatch)
                        {
                            continue;
                        }
                        if (owt == RowTest.Failed)
                        {
                            outerWhereFailed = true;
                        }
                    }
                    else
                    {
                        outerReader.Position(o);
                    }
                    FieldResult fr = outerReader.Read(outerKey);
                    if (!fr.Succeeded)
                    {
                        return false;
                    }
                    bool matched = false;
                    if (fr.Value.Kind == NativeKind.Long && buckets.TryGetValue((int)fr.Value.Integer, out (int Head, int Tail) chain))
                    {
                        for (int idx = chain.Head; idx != -1; idx = nextIdx[idx])
                        {
                            matched = true;
                            probeTuple[outerSlot] = o;
                            probeTuple[innerSlot] = innerRows[idx];
                            if (inlineWhere)
                            {
                                if ((preFilterOuter && !outerWhereFailed) || (preFilterInner && !anyInnerWhereFailed))
                                {
                                    _hasWhereMatch = true;
                                }
                                else
                                {
                                    StandOn(probeTuple);
                                    if (WhereCurrent(out SqlFailure? whereFail) is not bool keep)
                                    {
                                        failure = whereFail;
                                        return false;
                                    }
                                    if (!keep)
                                    {
                                        continue;
                                    }
                                }
                            }
                            if (list.Count >= PairBudget)
                            {
                                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.JoinSize", $"hash join exceeded {PairBudget} materialized pairs");
                                return false;
                            }
                            list.Add([probeTuple[0], probeTuple[1]]);
                        }
                    }
                    if (!matched && isOuterJoin)
                    {
                        probeTuple[outerSlot] = o;
                        probeTuple[innerSlot] = null;
                        if (inlineWhere)
                        {
                            if (preFilterOuter && !outerWhereFailed)
                            {
                                _hasWhereMatch = true;
                            }
                            else
                            {
                                StandOn(probeTuple);
                                if (WhereCurrent(out SqlFailure? whereFail) is not bool keep)
                                {
                                    failure = whereFail;
                                    return false;
                                }
                                if (!keep)
                                {
                                    continue;
                                }
                            }
                        }
                        if (list.Count >= PairBudget)
                        {
                            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.JoinSize", $"hash join exceeded {PairBudget} materialized pairs");
                            return false;
                        }
                        list.Add([probeTuple[0], probeTuple[1]]);
                    }
                }
                result = list;
                consumedWhere = inlineWhere;
                succeeded = true;
                return true;
            }
            finally
            {
                if (!succeeded && failure is null)
                {
                    _hasWhereMatch = savedHasWhereMatch;
                }
                budget?.Release(ref hashLease);
            }
        }

        /// <summary>
        /// O((N + M)*L + J) hash-join fast path for homogeneous non-calculated TEXT two-table equality joins (Wave 3: SQL-08),
        /// indexing inner rows by canonical TextKeys.Encode(WholeSeekArgument) bytes and verifying candidate matches through
        /// TestTwoTableJoinCondition. Evaluates pure <c>WHERE</c> predicates inline (pre-filtering single-side predicates
        /// before probing/building while deferring row failures until a join match) so non-matching rows never materialize
        /// into <see cref="PairBudget"/>. Falls back to nested loop if any row exceeds the R-SORT-3 shortened-key threshold (508 B).
        /// </summary>
        private bool TryProduceTwoTableTextHashJoin(
            TwoTableJoin two,
            JoinNode? join,
            int outerSlot,
            int innerSlot,
            List<RowId> outerRows,
            List<RowId> innerRows,
            out List<RowId?[]>? result,
            out bool consumedWhere,
            out SqlFailure? failure)
        {
            result = null;
            consumedWhere = false;
            failure = null;
            ColumnDescriptor? outerKey = outerSlot == 0 ? two.LeftKey : two.RightKey;
            ColumnDescriptor? innerKey = innerSlot == 0 ? two.LeftKey : two.RightKey;
            if (outerKey is not { TypeCode: NativeTypes.Text, CalculatedResultType: null }
                || innerKey is not { TypeCode: NativeTypes.Text, CalculatedResultType: null }
                || !HasExactTwoTableEqualityPredicate(join is not null ? join.On : plan.Where, two.LeftKey!, two.RightKey!)
                || readers[outerSlot] is not { } outerReader
                || readers[innerSlot] is not { } innerReader
                || Collation is not DatabaseCollation dbCol
                || dbCol.Sort is not { } sort)
            {
                return false;
            }

            bool isOuterJoin = join is not null && join.Kind != JoinKind.Inner;
            bool inlineWhere = join is not null
                && plan.Where is { UsesSubqueries: false, UsesDomainFunctions: false, HasVolatileOrHostCall: false }
                && !plan.IsDomainAggregate;
            int singleWhereSlot = inlineWhere ? ClassifySingleSlotWhere() : -1;
            bool preFilterOuter = inlineWhere && singleWhereSlot == outerSlot;
            bool preFilterInner = inlineWhere && singleWhereSlot == innerSlot && !isOuterJoin;
            bool savedHasWhereMatch = _hasWhereMatch;
            bool succeeded = false;

            // R-SORT-3 shortened-key collisions occur only when unshortened encoded index keys exceed MaxUnshortenedKey (510 B)
            // or decoded text exceeds TextKeys.MaxIndexedUnits (255). For comma joins, match WhereCurrent's QueryTextRoundTrip = false.
            var codec = new FieldKeyCodec(NativeTypes.Text, sort);
            using var index = new TextKeyHashIndex(innerRows.Count, executionOptions?.Budget);
            char[] charScratch = ArrayPool<char>.Shared.Rent(256);
            byte[] keyScratch = ArrayPool<byte>.Shared.Rent(1024);
            bool disableRoundTrip = join is null;
            bool prevOuterRt = outerReader.QueryTextRoundTrip;
            bool prevInnerRt = innerReader.QueryTextRoundTrip;
            try
            {
                if (disableRoundTrip)
                {
                    outerReader.QueryTextRoundTrip = false;
                    innerReader.QueryTextRoundTrip = false;
                }
                bool anyInnerWhereFailed = false;
                int indexedInnerCount = 0;
                for (int idx = 0; idx < innerRows.Count; idx++)
                {
                    if ((idx & 4095) == 0 && cancellationToken.IsCancellationRequested)
                    {
                        failure = SqlFailure.Canceled(SqlPhase.Open);
                        return false;
                    }
                    RowId innerRow = innerRows[idx];
                    if (preFilterInner)
                    {
                        RowTest iwt = TestSingleSlotWhere(innerSlot, innerRow);
                        if (iwt == RowTest.NoMatch)
                        {
                            continue;
                        }
                        if (iwt == RowTest.Failed)
                        {
                            anyInnerWhereFailed = true;
                        }
                    }
                    else
                    {
                        innerReader.Position(innerRow);
                    }
                    if (!TryEncodeTextColumnKey(innerReader, innerKey, codec, ref charScratch, ref keyScratch, out int keyLen, out bool isNull))
                    {
                        return false;
                    }
                    if (isNull)
                    {
                        continue;
                    }
                    if (keyLen > IndexKeys.MaxUnshortenedKey)
                    {
                        return false;
                    }
                    if (!index.TryAdd(keyScratch.AsSpan(0, keyLen), idx, out failure))
                    {
                        return false;
                    }
                    indexedInnerCount++;
                }

                if (indexedInnerCount == 0 && !isOuterJoin)
                {
                    result = [];
                    consumedWhere = inlineWhere;
                    succeeded = true;
                    return true;
                }

                var list = new List<RowId?[]>();
                var probeTuple = new RowId?[2];
                for (int oi = 0; oi < outerRows.Count; oi++)
                {
                    if ((oi & 4095) == 0 && cancellationToken.IsCancellationRequested)
                    {
                        failure = SqlFailure.Canceled(SqlPhase.Open);
                        return false;
                    }
                    RowId o = outerRows[oi];
                    bool outerWhereFailed = false;
                    if (preFilterOuter)
                    {
                        RowTest owt = TestSingleSlotWhere(outerSlot, o);
                        if (owt == RowTest.NoMatch)
                        {
                            continue;
                        }
                        if (owt == RowTest.Failed)
                        {
                            outerWhereFailed = true;
                        }
                    }
                    else
                    {
                        outerReader.Position(o);
                    }
                    if (!TryEncodeTextColumnKey(outerReader, outerKey, codec, ref charScratch, ref keyScratch, out int keyLen, out bool isNull))
                    {
                        return false;
                    }
                    if (!isNull && keyLen > IndexKeys.MaxUnshortenedKey)
                    {
                        return false;
                    }
                    bool matched = false;
                    if (!isNull && index.TryGetHead(keyScratch.AsSpan(0, keyLen), out int idx))
                    {
                        int dupSteps = 0;
                        for (; idx != -1; idx = index.NextRow(idx))
                        {
                            if ((++dupSteps & 4095) == 0 && cancellationToken.IsCancellationRequested)
                            {
                                failure = SqlFailure.Canceled(SqlPhase.Open);
                                return false;
                            }
                            probeTuple[outerSlot] = o;
                            probeTuple[innerSlot] = innerRows[idx];
                            if (join is not null)
                            {
                                StandOn(probeTuple);
                                RowTest test = TestTwoTableJoinCondition(join, two, out SqlFailure? condFail);
                                if (condFail is not null)
                                {
                                    failure = condFail;
                                    return false;
                                }
                                if (test != RowTest.Match)
                                {
                                    continue;
                                }
                                matched = true;
                                if (inlineWhere)
                                {
                                    if ((preFilterOuter && !outerWhereFailed) || (preFilterInner && !anyInnerWhereFailed))
                                    {
                                        _hasWhereMatch = true;
                                    }
                                    else
                                    {
                                        if (WhereCurrent(out SqlFailure? whereFail) is not bool keep)
                                        {
                                            failure = whereFail;
                                            return false;
                                        }
                                        if (!keep)
                                        {
                                            continue;
                                        }
                                    }
                                }
                            }
                            else
                            {
                                StandOn(probeTuple);
                                if (WhereCurrent(out SqlFailure? whereFail) is not bool keep)
                                {
                                    failure = whereFail;
                                    return false;
                                }
                                if (!keep)
                                {
                                    continue;
                                }
                                matched = true;
                            }
                            if (list.Count >= PairBudget)
                            {
                                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.JoinSize", $"hash join exceeded {PairBudget} materialized pairs");
                                return false;
                            }
                            list.Add([probeTuple[0], probeTuple[1]]);
                        }
                    }
                    if (!matched && isOuterJoin)
                    {
                        probeTuple[outerSlot] = o;
                        probeTuple[innerSlot] = null;
                        if (inlineWhere)
                        {
                            if (preFilterOuter && !outerWhereFailed)
                            {
                                _hasWhereMatch = true;
                            }
                            else
                            {
                                StandOn(probeTuple);
                                if (WhereCurrent(out SqlFailure? whereFail) is not bool keep)
                                {
                                    failure = whereFail;
                                    return false;
                                }
                                if (!keep)
                                {
                                    continue;
                                }
                            }
                        }
                        if (list.Count >= PairBudget)
                        {
                            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.JoinSize", $"hash join exceeded {PairBudget} materialized pairs");
                            return false;
                        }
                        list.Add([probeTuple[0], probeTuple[1]]);
                    }
                }
                result = list;
                consumedWhere = inlineWhere;
                succeeded = true;
                return true;
            }
            finally
            {
                if (!succeeded && failure is null)
                {
                    _hasWhereMatch = savedHasWhereMatch;
                }
                if (disableRoundTrip)
                {
                    outerReader.QueryTextRoundTrip = prevOuterRt;
                    innerReader.QueryTextRoundTrip = prevInnerRt;
                }
                ArrayPool<char>.Shared.Return(charScratch);
                ArrayPool<byte>.Shared.Return(keyScratch);
            }
        }

        private static bool HasExactTwoTableEqualityPredicate(BoundExpression? expr, ColumnDescriptor leftCol, ColumnDescriptor rightCol)
        {
            if (expr is not { UsesSlots: false, UsesSubqueries: false, UsesDomainFunctions: false, Fields.Count: 2 })
            {
                return false;
            }
            ColumnBinding f0 = expr.Fields[0];
            ColumnBinding f1 = expr.Fields[1];
            return (f0.Source == 0 && f0.Column.Ordinal == leftCol.Ordinal && f1.Source == 1 && f1.Column.Ordinal == rightCol.Ordinal)
                || (f0.Source == 1 && f0.Column.Ordinal == rightCol.Ordinal && f1.Source == 0 && f1.Column.Ordinal == leftCol.Ordinal);
        }

        private static bool TryEncodeTextColumnKey(
            RowReader reader,
            ColumnDescriptor col,
            FieldKeyCodec codec,
            ref char[] charScratch,
            ref byte[] keyScratch,
            out int encodedLength,
            out bool isNull)
        {
            const int MaxIndexedTextUnits = 255;
            encodedLength = 0;
            isNull = false;
            TextFieldRead tr = reader.ReadText(col);
            ReadOnlyMemory<char> chars;
            if (tr.HasText)
            {
                int units = tr.Shape.Units;
                if (units > MaxIndexedTextUnits)
                {
                    return false;
                }
                if (units > charScratch.Length)
                {
                    ArrayPool<char>.Shared.Return(charScratch);
                    charScratch = ArrayPool<char>.Shared.Rent(units);
                }
                tr.DecodeInto(charScratch.AsSpan(0, units));
                chars = charScratch.AsMemory(0, units);
            }
            else if (tr.Result.Succeeded)
            {
                if (tr.Result.Value.Kind == NativeKind.Null)
                {
                    isNull = true;
                    return true;
                }
                if (tr.Result.Value.Kind == NativeKind.Text && tr.Result.Value.Text is { } text)
                {
                    if (text.Length > MaxIndexedTextUnits)
                    {
                        return false;
                    }
                    chars = text.AsMemory();
                }
                else
                {
                    return false;
                }
            }
            else
            {
                return false;
            }

            int maxBytes = Math.Max(IndexKeys.MaxUnshortenedKey + 16, codec.MaxFieldBytesFor(chars.Length));
            if (maxBytes > keyScratch.Length)
            {
                ArrayPool<byte>.Shared.Return(keyScratch);
                keyScratch = ArrayPool<byte>.Shared.Rent(maxBytes);
            }
            KeyValue textKey = KeyValue.OfText(chars);
            // When chars.Length <= MaxIndexedTextUnits (255), TextKeys.KeyUnits selects identical units for
            // IndexedPrefix and WholeSeekArgument (TextKeys.cs:834-843), so one encode validates and produces the key (Wave 16A).
            return IndexKeys.TryWriteField(keyScratch.AsSpan(0, maxBytes), codec, ascending: true, textKey, out encodedLength, TextKeyExtent.WholeSeekArgument)
                && encodedLength <= IndexKeys.MaxUnshortenedKey;
        }

        private struct TextKeyHashIndex : IDisposable
        {
            private const int MaxUnbudgetedSlabBytes = 256 * 1024 * 1024;
            private byte[]? _slab;
            private int _slabLen;
            private int[]? _offsets;
            private int[]? _hashes;
            private int[]? _buckets;
            private int[]? _bucketNext;
            private int[]? _rowHead;
            private int[]? _rowTail;
            private int[] _rowNext;
            private readonly int _expectedKeys;
            private readonly SqlExecutionBudget? _budget;
            private BudgetLease _lease;
            private int _keyCount;

            public TextKeyHashIndex(int innerCount, SqlExecutionBudget? budget = null)
            {
                _rowNext = budget is null && innerCount > 0 ? new int[innerCount] : [];
                _expectedKeys = innerCount;
                _budget = budget;
                _lease = default;
            }

            public void Dispose() => _budget?.Release(ref _lease);

            public int NextRow(int rowIdx) => _rowNext[rowIdx];

            private bool TryReserveBytes(long totalBytes, out SqlFailure? failure)
            {
                failure = null;
                if (_budget is null)
                {
                    return true;
                }
                if (!_lease.IsActive)
                {
                    if (!_budget.TryReserve(BudgetAccount.OperatorState, totalBytes, out _lease))
                    {
                        failure = SqlFailure.ResourceExceeded(SqlPhase.Open, "HashJoinMemoryLimit", $"text hash join ({totalBytes} bytes) exceeded execution budget");
                        return false;
                    }
                    return true;
                }
                if (!_budget.TryResize(ref _lease, totalBytes))
                {
                    failure = SqlFailure.ResourceExceeded(SqlPhase.Open, "HashJoinMemoryLimit", $"text hash join ({totalBytes} bytes) exceeded execution budget");
                    return false;
                }
                return true;
            }

            private long ComputeAllocatedBytes(int rowNextLen, int bucketLen, int metaLen, int slabLen) =>
                ((long)rowNextLen * sizeof(int))
                + ((long)bucketLen * sizeof(int))
                + (((long)metaLen * 5L) * sizeof(int))
                + slabLen;

            private long ComputeAllocatedBytes(int bucketLen, int metaLen, int slabLen) =>
                ComputeAllocatedBytes(_rowNext.Length, bucketLen, metaLen, slabLen);

            private bool EnsureRowNextCapacity(int rowIdx, out SqlFailure? failure)
            {
                failure = null;
                if (rowIdx < _rowNext.Length)
                {
                    return true;
                }
                long nextLen = Math.Max(Math.Max(16L, (long)_rowNext.Length * 2L), (long)rowIdx + 1L);
                if (nextLen > int.MaxValue / 4)
                {
                    failure = SqlFailure.ResourceExceeded(SqlPhase.Open, "HashJoinMemoryLimit", "text hash join row-link capacity exceeded limit");
                    return false;
                }
                int targetLen = (int)nextLen;
                int bucketLen = _buckets?.Length ?? 0;
                int metaLen = _offsets?.Length ?? 0;
                int slabLen = _slab?.Length ?? 0;
                if (!TryReserveBytes(ComputeAllocatedBytes(targetLen, bucketLen, metaLen, slabLen), out failure))
                {
                    return false;
                }
                Array.Resize(ref _rowNext, targetLen);
                return true;
            }

            public bool TryAdd(ReadOnlySpan<byte> key, int rowIdx, out SqlFailure? failure)
            {
                failure = null;
                if (!EnsureRowNextCapacity(rowIdx, out failure))
                {
                    return false;
                }
                int hash = HashBytes(key);
                if (_buckets is not null)
                {
                    int b = hash & (_buckets.Length - 1);
                    for (int k = _buckets[b]; k != -1; k = _bucketNext![k])
                    {
                        if (_hashes![k] == hash && KeySpan(k).SequenceEqual(key))
                        {
                            _rowNext[rowIdx] = -1;
                            _rowNext[_rowTail![k]] = rowIdx;
                            _rowTail[k] = rowIdx;
                            return true;
                        }
                    }
                }
                else
                {
                    int keyCap = Math.Clamp(_expectedKeys, 16, 65536);
                    int bucketCap = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(16L, ((long)keyCap * 4 / 3) + 1));
                    int initialSlab = (int)Math.Min(4 * 1024 * 1024L, Math.Max(256L, (long)Math.Min(keyCap, 4096) * Math.Max(16, key.Length)));
                    int slabCap = Math.Max(initialSlab, key.Length);
                    if (!TryReserveBytes(ComputeAllocatedBytes(bucketCap, keyCap + 1, slabCap), out failure))
                    {
                        return false;
                    }
                    _buckets = new int[bucketCap];
                    Array.Fill(_buckets, -1);
                    _slab = new byte[slabCap];
                    _offsets = new int[keyCap + 1];
                    _hashes = new int[keyCap];
                    _bucketNext = new int[keyCap];
                    _rowHead = new int[keyCap];
                    _rowTail = new int[keyCap];
                }

                if (_keyCount + 1 >= _offsets!.Length)
                {
                    long nextMetaLong = (long)_offsets.Length * 2L;
                    if (nextMetaLong > int.MaxValue / 4)
                    {
                        failure = SqlFailure.ResourceExceeded(SqlPhase.Open, "HashJoinMemoryLimit", "text hash join metadata exceeded capacity limit");
                        return false;
                    }
                    int newCap = (int)nextMetaLong;
                    if (!TryReserveBytes(ComputeAllocatedBytes(_buckets.Length, newCap, _slab!.Length), out failure))
                    {
                        return false;
                    }
                    Array.Resize(ref _offsets, newCap);
                    Array.Resize(ref _hashes, newCap);
                    Array.Resize(ref _bucketNext, newCap);
                    Array.Resize(ref _rowHead, newCap);
                    Array.Resize(ref _rowTail, newCap);
                }
                long neededSlab = (long)_slabLen + key.Length;
                if (neededSlab > _slab!.Length)
                {
                    long grownSlab = Math.Max((long)_slab.Length * 2L, neededSlab);
                    if (grownSlab > MaxUnbudgetedSlabBytes || grownSlab > int.MaxValue)
                    {
                        if (_budget is not null)
                        {
                            failure = SqlFailure.ResourceExceeded(SqlPhase.Open, "HashJoinMemoryLimit", $"text hash join slab ({grownSlab} bytes) exceeded limit");
                        }
                        return false;
                    }
                    int nextSlabCap = (int)grownSlab;
                    if (!TryReserveBytes(ComputeAllocatedBytes(_buckets.Length, _offsets.Length, nextSlabCap), out failure))
                    {
                        return false;
                    }
                    Array.Resize(ref _slab, nextSlabCap);
                }

                int keyId = _keyCount++;
                key.CopyTo(_slab.AsSpan(_slabLen));
                _slabLen += key.Length;
                _offsets[keyId + 1] = _slabLen;
                _hashes![keyId] = hash;
                _rowHead![keyId] = rowIdx;
                _rowTail![keyId] = rowIdx;
                _rowNext[rowIdx] = -1;

                if ((long)_keyCount * 4L > (long)_buckets.Length * 3L)
                {
                    if (!TryRehash(out failure))
                    {
                        return false;
                    }
                }
                else
                {
                    int b = hash & (_buckets.Length - 1);
                    _bucketNext![keyId] = _buckets[b];
                    _buckets[b] = keyId;
                }
                return true;
            }

            public bool TryGetHead(ReadOnlySpan<byte> key, out int head)
            {
                if (_buckets is null)
                {
                    head = -1;
                    return false;
                }
                int hash = HashBytes(key);
                int b = hash & (_buckets.Length - 1);
                for (int k = _buckets[b]; k != -1; k = _bucketNext![k])
                {
                    if (_hashes![k] == hash && KeySpan(k).SequenceEqual(key))
                    {
                        head = _rowHead![k];
                        return true;
                    }
                }
                head = -1;
                return false;
            }

            private readonly ReadOnlySpan<byte> KeySpan(int keyId)
            {
                int start = _offsets![keyId];
                return _slab.AsSpan(start, _offsets[keyId + 1] - start);
            }

            private bool TryRehash(out SqlFailure? failure)
            {
                long newLenLong = (long)_buckets!.Length * 2L;
                if (newLenLong > int.MaxValue / 4)
                {
                    failure = SqlFailure.ResourceExceeded(SqlPhase.Open, "HashJoinMemoryLimit", "text hash join bucket table exceeded capacity limit");
                    return false;
                }
                int newLen = (int)newLenLong;
                if (!TryReserveBytes(ComputeAllocatedBytes(newLen, _offsets!.Length, _slab!.Length), out failure))
                {
                    return false;
                }
                int[] nextBuckets = new int[newLen];
                Array.Fill(nextBuckets, -1);
                int mask = newLen - 1;
                for (int k = 0; k < _keyCount; k++)
                {
                    int b = _hashes![k] & mask;
                    _bucketNext![k] = nextBuckets[b];
                    nextBuckets[b] = k;
                }
                _buckets = nextBuckets;
                return true;
            }

            internal static int HashBytes(ReadOnlySpan<byte> bytes)
            {
                uint h = 2166136261u;
                for (int i = 0; i < bytes.Length; i++)
                {
                    h = (h ^ bytes[i]) * 16777619u;
                }
                return unchecked((int)h);
            }
        }

        private static bool IsSmallExactIntegralJoinType(byte typeCode) => typeCode is
            NativeTypes.Boolean or NativeTypes.Byte or NativeTypes.Integer or NativeTypes.Long;

        private static bool IsSupportedJoinNativeType(byte typeCode) =>
            IsSmallExactIntegralJoinType(typeCode)
            || typeCode is NativeTypes.BigInt or NativeTypes.Currency or NativeTypes.Single
                or NativeTypes.Double or NativeTypes.Numeric or NativeTypes.DateTime or NativeTypes.Text;

        private static bool TryMapDaoFieldTypeToJoinNativeType(int daoFieldType, out byte nativeType)
        {
            // Gate 4 B-1: derived Boolean columns (DAO FieldType 1) are intentionally excluded so
            // ScalarKernel's NotModelled.BooleanComparison refusal for BooleanOrigin.Derived stays intact.
            switch (daoFieldType)
            {
                case 2: nativeType = NativeTypes.Byte; return true;
                case 3: nativeType = NativeTypes.Integer; return true;
                case 4: nativeType = NativeTypes.Long; return true;
                case 5: nativeType = NativeTypes.Currency; return true;
                case 6: nativeType = NativeTypes.Single; return true;
                case 7: nativeType = NativeTypes.Double; return true;
                case 8: nativeType = NativeTypes.DateTime; return true;
                case 10: nativeType = NativeTypes.Text; return true;
                case 16: nativeType = NativeTypes.BigInt; return true;
                case 20: nativeType = NativeTypes.Numeric; return true;
                default: nativeType = 0; return false;
            }
        }

        private static bool AreJoinNativeTypesCompatibleForHash(byte ta, byte tb)
        {
            if (ta == tb)
            {
                return IsSupportedJoinNativeType(ta);
            }
            // Exact congruence with OLE Automation VarCmp (StandIns.Compare.cs §§125-208):
            // - Small exact integers (Boolean/Byte/Integer/Long) compare losslessly against each other and against
            //   BigInt (exact Int64), Currency (exact Int128 * 10000), Single (exact double), and Double (exact double).
            // - Single vs Double narrows Double->Single; Currency vs Float rounds Float->Currency; BigInt vs Currency can
            //   overflow; Decimal vs non-Decimal rounds/coerces to Decimal — all stay on BoundExpression scalar '='.
            bool aSmall = IsSmallExactIntegralJoinType(ta);
            bool bSmall = IsSmallExactIntegralJoinType(tb);
            if (aSmall && bSmall)
            {
                return true;
            }
            if (aSmall && tb is NativeTypes.BigInt or NativeTypes.Currency or NativeTypes.Single or NativeTypes.Double)
            {
                return true;
            }
            if (bSmall && ta is NativeTypes.BigInt or NativeTypes.Currency or NativeTypes.Single or NativeTypes.Double)
            {
                return true;
            }
            return false;
        }

        private static bool AreJoinColumnTypesCompatibleForHash(ColumnDescriptor a, ColumnDescriptor b)
        {
            if (a.CalculatedResultType is not null || b.CalculatedResultType is not null)
            {
                return false;
            }
            return AreJoinNativeTypesCompatibleForHash(a.TypeCode, b.TypeCode);
        }

        private static bool IsCompatibleWithTypeMask(byte actualNt, uint mask)
        {
            uint others = mask & ~(1u << actualNt);
            while (others != 0)
            {
                int bit = System.Numerics.BitOperations.TrailingZeroCount(others);
                if (!AreJoinNativeTypesCompatibleForHash(actualNt, (byte)bit))
                {
                    return false;
                }
                others &= others - 1;
            }
            return true;
        }

        private readonly record struct PureEquiJoinKeyEndpoint(
            int Slot,
            ColumnDescriptor? BaseColumn,
            int DerivedColumnIndex,
            byte? KnownNativeType)
        {
            public bool IsDerived => BaseColumn is null;
        }

        private readonly record struct PureEquiJoinKeyPair(
            PureEquiJoinKeyEndpoint Outer,
            PureEquiJoinKeyEndpoint Inner);

        private bool TryResolveJoinKeyEndpoint(string name, out PureEquiJoinKeyEndpoint endpoint)
        {
            endpoint = default;
            if (!NullSafety.TryResolveColumn(name, plan.Sources, out int slot, out ColumnDescriptor? baseCol, out int derivedColIdx))
            {
                return false;
            }
            if (baseCol is not null)
            {
                if (baseCol.CalculatedResultType is not null || !IsSupportedJoinNativeType(baseCol.TypeCode))
                {
                    return false;
                }
                endpoint = new PureEquiJoinKeyEndpoint(slot, baseCol, -1, baseCol.TypeCode);
                return true;
            }
            if (derivedColIdx < 0 || plan.Sources[slot].Subquery is not { } sub || (uint)derivedColIdx >= (uint)sub.Columns.Count)
            {
                return false;
            }
            if (plan.Sources[slot].ReferencedColumns is { } refs && !refs[derivedColIdx])
            {
                return false;
            }
            ResultColumn rc = sub.Columns[derivedColIdx];
            // Gate 4 B-1: ScalarKernel classifies derived StaticType.Boolean columns as BooleanOrigin.Derived
            // and refuses comparisons with NotModelled.BooleanComparison; keep them on BoundExpression.
            if (rc.Program.Type == StaticType.Boolean)
            {
                return false;
            }
            byte? knownNt;
            if (rc.FieldType is int ft)
            {
                if (!TryMapDaoFieldTypeToJoinNativeType(ft, out byte nt))
                {
                    return false;
                }
                knownNt = nt;
            }
            else if (rc.NonNullType is int nnt)
            {
                if (!TryMapDaoFieldTypeToJoinNativeType(nnt, out byte nt))
                {
                    return false;
                }
                knownNt = nt;
            }
            else if (rc.SourceColumn?.Column is { } srcCol)
            {
                // Gate 4 M-2: use BoundSelect.EffectiveType(srcCol) (not raw TypeCode) and exclude BooleanOrigin.Derived.
                byte effType = BoundSelect.EffectiveType(srcCol);
                if (effType == NativeTypes.Boolean || !IsSupportedJoinNativeType(effType))
                {
                    return false;
                }
                knownNt = effType;
            }
            else
            {
                knownNt = null;
            }
            endpoint = new PureEquiJoinKeyEndpoint(slot, null, derivedColIdx, knownNt);
            return true;
        }

        private static bool TryReadDerivedVariantForJoin(
            in NativeVariant src,
            byte? otherKnownNativeType,
            ref uint seenTypeMask,
            out NativeVariant value)
        {
            value = default;
            if (src.Vt == (ushort)VarType.Null)
            {
                value = new NativeVariant { Vt = (ushort)VarType.Null };
                return true;
            }
            byte actualNt;
            switch ((VarType)src.Vt)
            {
                // Gate 4 B-1: runtime VarType.Bool in a derived column is BooleanOrigin.Derived -> fall back to BoundExpression.
                case VarType.UI1:
                    actualNt = NativeTypes.Byte;
                    value = new NativeVariant { Vt = (ushort)VarType.UI1, Int64 = (byte)src.Int64 };
                    break;
                case VarType.I2:
                    actualNt = NativeTypes.Integer;
                    value = new NativeVariant { Vt = (ushort)VarType.I2, Int64 = (short)src.Int64 };
                    break;
                case VarType.I4:
                    actualNt = NativeTypes.Long;
                    value = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (int)src.Int64 };
                    break;
                case VarType.I8:
                    actualNt = NativeTypes.BigInt;
                    value = new NativeVariant { Vt = (ushort)VarType.I8, Int64 = src.Int64 };
                    break;
                case VarType.Currency:
                    actualNt = NativeTypes.Currency;
                    value = new NativeVariant { Vt = (ushort)VarType.Currency, Int64 = src.Int64 };
                    break;
                case VarType.R4:
                    {
                        float f = BitConverter.Int32BitsToSingle((int)(uint)src.Int64);
                        if (float.IsNaN(f))
                        {
                            return false;
                        }
                        actualNt = NativeTypes.Single;
                        uint normBits = f == 0f ? 0u : (uint)src.Int64;
                        value = new NativeVariant { Vt = (ushort)VarType.R4, Int64 = normBits };
                        break;
                    }
                case VarType.R8:
                    {
                        double d = BitConverter.UInt64BitsToDouble((ulong)src.Int64);
                        if (double.IsNaN(d))
                        {
                            return false;
                        }
                        actualNt = NativeTypes.Double;
                        long normBits = d == 0.0 ? 0L : src.Int64;
                        value = new NativeVariant { Vt = (ushort)VarType.R8, Int64 = normBits };
                        break;
                    }
                case VarType.Date:
                    {
                        double d = BitConverter.UInt64BitsToDouble((ulong)src.Int64);
                        if (double.IsNaN(d))
                        {
                            return false;
                        }
                        actualNt = NativeTypes.DateTime;
                        long normBits = d == 0.0 ? 0L : src.Int64;
                        value = new NativeVariant { Vt = (ushort)VarType.Date, Int64 = normBits };
                        break;
                    }
                case VarType.Decimal:
                    actualNt = NativeTypes.Numeric;
                    value = src;
                    break;
                case VarType.Bstr:
                    // Borrow read-only BSTR pointer owned by _joinedDerived; ClearOwnedKeyBuf leaves owned=false untouched.
                    actualNt = NativeTypes.Text;
                    value = src;
                    break;
                default:
                    return false;
            }
            if (otherKnownNativeType is byte otherNt && !AreJoinNativeTypesCompatibleForHash(actualNt, otherNt))
            {
                value = default;
                return false;
            }
            if (!IsCompatibleWithTypeMask(actualNt, seenTypeMask))
            {
                value = default;
                return false;
            }
            seenTypeMask |= 1u << actualNt;
            return true;
        }

        private bool TryReadJoinEndpointVariant(
            RowId?[] tup,
            PureEquiJoinKeyEndpoint endpoint,
            byte? otherKnownNativeType,
            ref uint seenTypeMask,
            out NativeVariant value,
            out bool owned)
        {
            value = default;
            owned = false;
            if (tup[endpoint.Slot] is not { } rid)
            {
                value = new NativeVariant { Vt = (ushort)VarType.Null };
                return true;
            }
            if (!endpoint.IsDerived)
            {
                RowReader rr = readers[endpoint.Slot]!;
                rr.Position(rid);
                if (!TryReadColumnVariantForJoin(rr, endpoint.BaseColumn!, out value))
                {
                    return false;
                }
                owned = true;
                if (value.Vt != (ushort)VarType.Null)
                {
                    byte actualNt = endpoint.BaseColumn!.TypeCode;
                    if (!IsCompatibleWithTypeMask(actualNt, seenTypeMask))
                    {
                        SelectValues.Clear(ref value);
                        owned = false;
                        return false;
                    }
                    seenTypeMask |= 1u << actualNt;
                }
                return true;
            }

            int rowIdx = checked((int)SelectCursor.PackJoinedDerivedRow(rid));
            NativeVariant src = _joinedDerived![endpoint.Slot]![rowIdx][endpoint.DerivedColumnIndex];
            return TryReadDerivedVariantForJoin(src, otherKnownNativeType, ref seenTypeMask, out value);
        }

        private static void ClearOwnedKeyBuf(NativeVariant[] buf, bool[] owned, int count)
        {
            for (int k = 0; k < count; k++)
            {
                if (owned[k])
                {
                    SelectValues.Clear(ref buf[k]);
                    owned[k] = false;
                }
                else
                {
                    buf[k] = default;
                }
            }
        }

        private static bool TryReadColumnVariantForJoin(RowReader reader, ColumnDescriptor col, out NativeVariant value)
        {
            value = default;
            FieldResult fr = reader.Read(col);
            if (!fr.Succeeded)
            {
                return false;
            }
            NativeValue v = fr.Value;
            switch (v.Kind)
            {
                case NativeKind.Null:
                    value = new NativeVariant { Vt = (ushort)VarType.Null };
                    return true;
                case NativeKind.Boolean:
                    value = new NativeVariant { Vt = (ushort)VarType.I2, Int64 = v.Boolean ? -1 : 0 };
                    return true;
                case NativeKind.Byte:
                    value = new NativeVariant { Vt = (ushort)VarType.UI1, Int64 = (byte)v.Integer };
                    return true;
                case NativeKind.Integer:
                    value = new NativeVariant { Vt = (ushort)VarType.I2, Int64 = (short)v.Integer };
                    return true;
                case NativeKind.Long:
                    value = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (int)v.Integer };
                    return true;
                case NativeKind.BigInt:
                    value = new NativeVariant { Vt = (ushort)VarType.I8, Int64 = v.Integer };
                    return true;
                case NativeKind.Currency:
                    value = new NativeVariant { Vt = (ushort)VarType.Currency, Int64 = v.Integer };
                    return true;
                case NativeKind.Single:
                    {
                        float f = BitConverter.Int32BitsToSingle((int)(uint)v.Bits);
                        // Gate 4 B-6: SQL scalar '=' returns FALSE for NaN = NaN (fall back to BoundExpression) and
                        // treats -0.0 = +0.0 as TRUE (normalize -0.0f -> +0.0f before RelationalHash/RelationalOrder).
                        if (float.IsNaN(f))
                        {
                            return false;
                        }
                        uint normBits = f == 0f ? 0u : (uint)v.Bits;
                        value = new NativeVariant { Vt = (ushort)VarType.R4, Int64 = normBits };
                        return true;
                    }
                case NativeKind.Double:
                    {
                        double d = BitConverter.UInt64BitsToDouble(v.Bits);
                        if (double.IsNaN(d))
                        {
                            return false;
                        }
                        long normBits = d == 0.0 ? 0L : (long)v.Bits;
                        value = new NativeVariant { Vt = (ushort)VarType.R8, Int64 = normBits };
                        return true;
                    }
                case NativeKind.DateTime:
                    {
                        double d = BitConverter.UInt64BitsToDouble(v.Bits);
                        if (double.IsNaN(d))
                        {
                            return false;
                        }
                        long normBits = d == 0.0 ? 0L : (long)v.Bits;
                        value = new NativeVariant { Vt = (ushort)VarType.Date, Int64 = normBits };
                        return true;
                    }
                case NativeKind.Decimal:
                    if (!v.Decimal.FitsAutomation) return false;
                    // Gate 4 B-5: match BoundExpression.Decimal word-projection for DAO DECIMAL(38, 0)
                    // (r-dec-read/accdb-daofield-sql-literal #74/#77/#85/#116, r-ado-1b/param-decimal-scale #70).
                    if (col is { CalculatedResultType: null, NumericPrecision: 38, NumericScale: 0 })
                    {
                        value = OwnedVariant.DecimalCell(new DecimalValue(
                            0,
                            v.Decimal.Negative,
                            v.Decimal.High32,
                            (v.Decimal.Low64 & 0xFFFF_FFFFUL) << 32));
                        return true;
                    }
                    value = OwnedVariant.DecimalCell(new DecimalValue(v.Decimal.Scale, v.Decimal.Negative, v.Decimal.High32, v.Decimal.Low64));
                    return true;
                case NativeKind.Text:
                    value = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = Bstrs.FromBytes(MemoryMarshal.AsBytes(v.Text.AsSpan())) };
                    return true;
                default:
                    return false;
            }
        }

        private bool TryExtractPureEquiJoinKeyPairs(
            SyntaxNode? root,
            IReadOnlyList<int> outerSlots,
            IReadOnlyList<int> innerSlots,
            out List<PureEquiJoinKeyPair> pairs)
        {
            pairs = [];
            if (root is null)
            {
                return false;
            }
            var conjuncts = new List<SyntaxNode>(4);
            LogicalPlanBuilder.FlattenAnd(root, conjuncts);
            if (conjuncts.Count == 0)
            {
                return false;
            }
            for (int i = 0; i < conjuncts.Count; i++)
            {
                SyntaxNode c = conjuncts[i];
                if (c.Kind != SyntaxKind.Binary
                    || c.Operation != ScalarOperation.Equal
                    || c.Left is not { Kind: SyntaxKind.Name, IsParameterMarker: false, Text: { Length: > 0 } lt }
                    || c.Right is not { Kind: SyntaxKind.Name, IsParameterMarker: false, Text: { Length: > 0 } rt })
                {
                    return false;
                }
                if (!TryResolveJoinKeyEndpoint(lt, out PureEquiJoinKeyEndpoint leftEp)
                    || !TryResolveJoinKeyEndpoint(rt, out PureEquiJoinKeyEndpoint rightEp))
                {
                    return false;
                }
                if (leftEp.KnownNativeType is byte ta
                    && rightEp.KnownNativeType is byte tb
                    && !AreJoinNativeTypesCompatibleForHash(ta, tb))
                {
                    return false;
                }
                if (outerSlots.Contains(leftEp.Slot) && innerSlots.Contains(rightEp.Slot))
                {
                    pairs.Add(new PureEquiJoinKeyPair(leftEp, rightEp));
                }
                else if (outerSlots.Contains(rightEp.Slot) && innerSlots.Contains(leftEp.Slot))
                {
                    pairs.Add(new PureEquiJoinKeyPair(rightEp, leftEp));
                }
                else
                {
                    return false;
                }
            }
            return pairs.Count > 0;
        }

        /// <summary>
        /// General compound-key, multi-type, spillable two-table Grace-Hash Join seam (W-14 Phase 3):
        /// handles compound equi-joins, non-Long/non-Text scalar equi-joins, mixed numeric equi-joins, and
        /// budgeted spill fallback whenever in-memory Long/Text hash joins exceed budget with an <see cref="ISqlTempStore"/>.
        /// </summary>
        private bool TryProduceTwoTableGraceHashJoin(
            TwoTableJoin two,
            JoinNode? join,
            int outerSlot,
            int innerSlot,
            List<RowId> outerRows,
            List<RowId> innerRows,
            out List<RowId?[]>? pairs,
            out bool consumedWhere,
            out SqlFailure? failure)
        {
            pairs = null;
            consumedWhere = false;
            failure = null;

            bool isComma = join is null;
            if (isComma && two.HasExtraWhere)
            {
                return false;
            }
            if (join is not null && (join.CrossSideOn is not null || join.PreservedOnFilter is not null
                || join.On is not { UsesSlots: false, UsesSubqueries: false, UsesDomainFunctions: false }))
            {
                return false;
            }
            if (readers[outerSlot] is null || readers[innerSlot] is null)
            {
                return false;
            }

            // Preserve R-SORT-3 shortened-key CRC16 collision semantics (TestTwoTableJoinCondition) whenever both sides
            // hold ascending single-column Text indexes and the pair count fits within PairBudget.
            if (two is
                {
                    Form: TwoTableJoinForm.InnerEquality,
                    IsCommaJoin: false,
                    LeftIndex: { Columns: [{ Ascending: true }] },
                    RightIndex: { Columns: [{ Ascending: true }] },
                    LeftKey: { TypeCode: NativeTypes.Text },
                    RightKey: { TypeCode: NativeTypes.Text },
                }
                && (long)outerRows.Count * innerRows.Count <= PairBudget)
            {
                return false;
            }

            SyntaxNode? predRoot = isComma ? plan.Syntax.Where?.Syntax.Root : join!.OnSyntax?.Syntax.Root;
            if (!TryExtractPureEquiJoinKeyPairs(predRoot, [outerSlot], [innerSlot], out var keyPairs))
            {
                return false;
            }

            // Preserve recorded exact order for tiny nested-loop cases unless spill/TempStore is active or pairs > 256.
            if (_joinOrderIdentified && executionOptions?.TempStore is null && (long)outerRows.Count * innerRows.Count <= 256 && keyPairs.Count == 1)
            {
                return false;
            }

            bool hasTextKey = false;
            var keySpecs = new SqlKeyColumnSpec[keyPairs.Count];
            for (int k = 0; k < keyPairs.Count; k++)
            {
                if (keyPairs[k].Outer.IsDerived || keyPairs[k].Inner.IsDerived)
                {
                    return false;
                }
                byte tc = keyPairs[k].Outer.BaseColumn!.TypeCode;
                byte ic = keyPairs[k].Inner.BaseColumn!.TypeCode;
                if (tc == NativeTypes.Text || ic == NativeTypes.Text)
                {
                    hasTextKey = true;
                }
                keySpecs[k] = new SqlKeyColumnSpec(Descending: false, MemoPrefix: false, IsGuid: false, BareNativeType: tc == ic ? tc : null, UseIndexedPrefix: false);
            }
            if (hasTextKey && (plan.Context.Compare != TextCompareMode.Database || Collation is not DatabaseCollation { Sort: not null }))
            {
                return false;
            }

            LogicalJoinKind graceKind = join is null || join.Kind == JoinKind.Inner
                ? LogicalJoinKind.Inner
                : LogicalJoinKind.Left; // SelectTwoTable already oriented outerSlot to the preserved side for LEFT & RIGHT!

            var comparer = new SqlKeyComparer(Collation, keySpecs, useCompositeIndexKeys: false);
            SqlExecutionBudget budget = executionOptions?.Budget is not null
                ? GetSpillBudget()
                : new SqlExecutionBudget(64L * 1024 * 1024, 64 * 1024);

            using var grace = new GraceHashJoinOp(
                graceKind,
                comparer,
                keyCount: keyPairs.Count,
                buildPayloadCount: 2, // (inner.Page, inner.Row)
                probePayloadCount: 2, // (outer.Page, outer.Row)
                budget,
                tempStore: executionOptions?.TempStore,
                options: executionOptions,
                tracker: executionOptions?.PlanTracker,
                operatorId: executionOptions?.HashOperatorId ?? 1,
                cancellation: cancellationToken);

            RowReader innerReader = readers[innerSlot]!;
            RowReader outerReader = readers[outerSlot]!;
            var keyBuf = new NativeVariant[keyPairs.Count];
            var payloadBuf = new NativeVariant[2];
            var resultList = new List<RowId?[]>();

            try
            {
                // Build phase over innerRows
                for (int i = 0; i < innerRows.Count; i++)
                {
                    RowId r = innerRows[i];
                    innerReader.Position(r);
                    for (int k = 0; k < keyPairs.Count; k++)
                    {
                        if (!TryReadColumnVariantForJoin(innerReader, keyPairs[k].Inner.BaseColumn!, out keyBuf[k]))
                        {
                            ClearProbe(keyBuf, k);
                            return false;
                        }
                    }
                    payloadBuf[0] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = r.Page };
                    payloadBuf[1] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = r.Row };
                    bool ok = grace.TryAddBuildRow(keyBuf, payloadBuf, orderToken: i, provenanceHandle: (uint)i, out failure);
                    ClearProbe(keyBuf, keyPairs.Count);
                    if (!ok)
                    {
                        return true;
                    }
                }
                if (!grace.TryFinishBuild(out failure))
                {
                    return true;
                }

                SqlFailure? EmitMatch(GraceJoinMatch m)
                {
                    if (resultList.Count >= PairBudget)
                    {
                        return SqlFailure.Open(SqlPhase.Open, "NotModelled.JoinSize", $"hash join exceeded {PairBudget} materialized pairs");
                    }
                    var t = new RowId?[2];
                    if (m.HasLeft)
                    {
                        t[outerSlot] = new RowId((uint)(int)m.LeftPayload[0].Int64, (byte)(int)m.LeftPayload[1].Int64);
                    }
                    if (m.HasRight)
                    {
                        t[innerSlot] = new RowId((uint)(int)m.RightPayload[0].Int64, (byte)(int)m.RightPayload[1].Int64);
                    }
                    resultList.Add(t);
                    return null;
                }

                // Probe phase over outerRows
                for (int i = 0; i < outerRows.Count; i++)
                {
                    RowId o = outerRows[i];
                    outerReader.Position(o);
                    for (int k = 0; k < keyPairs.Count; k++)
                    {
                        if (!TryReadColumnVariantForJoin(outerReader, keyPairs[k].Outer.BaseColumn!, out keyBuf[k]))
                        {
                            ClearProbe(keyBuf, k);
                            return false;
                        }
                    }
                    payloadBuf[0] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = o.Page };
                    payloadBuf[1] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = o.Row };
                    bool ok = grace.TryProbeRow(keyBuf, payloadBuf, orderToken: i, provenanceHandle: (uint)i, EmitMatch, out failure);
                    ClearProbe(keyBuf, keyPairs.Count);
                    if (!ok)
                    {
                        return true;
                    }
                }
                if (!grace.TryFinishProbe(EmitMatch, out failure))
                {
                    return true;
                }

                if (!grace.UsedSortMergeFallback)
                {
                    _executedGraceHashJoin = true;
                }
                // Gate 4 M-5: partition spill emits rows in partition order rather than recorded storage/index order.
                if (grace.DidSpill)
                {
                    _executedSpill = true;
                    _spilledOperatorKind = PlanOperatorKind.Join;
                    _spillTempWriteBytes += grace.SpillTempWriteBytes;
                    _spillTempReadBytes += grace.SpillTempReadBytes;
                    _spillRunPartitionCount += Math.Max(1, grace.SpillPartitionCount);
                    _spillPeakOwnerBytes = Math.Max(_spillPeakOwnerBytes, budget.PeakOrdinaryUsedBytes);
                    _joinOrderIdentified = false;
                    _recordedOrderedTwoTableInnerJoin = false;
                }

                pairs = resultList;
                consumedWhere = isComma && two.IsCommaJoin;
                return true;
            }
            finally
            {
                ClearProbe(keyBuf, keyPairs.Count);
            }
        }

        /// <summary>
        /// General compound-key, multi-type, spillable multi-table Grace-Hash Join seam (W-14 Phase 3):
        /// handles multi-table and derived-table joins on bare or compound equality keys without quadratic
        /// <see cref="PairBudget"/> blowup, building on the smaller side to minimize memory footprint.
        /// </summary>
        private bool TryExecuteMultiTableGraceHashJoin(
            JoinNode join,
            bool rightPreserved,
            List<RowId?[]> outer,
            List<RowId?[]> inner,
            int width,
            List<RowId?[]> list,
            ref int maxMatchesPerOuter,
            ref List<(int Start, int Count)>? multiMatchRuns,
            out bool didSpill,
            out SqlFailure? failure)
        {
            didSpill = false;
            failure = null;
            if (join.CrossSideOn is not null
                || join.PreservedOnFilter is not null
                || join.On is not { UsesSubqueries: false, UsesDomainFunctions: false })
            {
                return false;
            }

            SourceNode outerNode = rightPreserved ? join.Right : join.Left;
            SourceNode innerNode = rightPreserved ? join.Left : join.Right;
            if (!TryExtractPureEquiJoinKeyPairs(join.OnSyntax?.Syntax.Root, outerNode.Slots, innerNode.Slots, out List<PureEquiJoinKeyPair> keyPairs))
            {
                return false;
            }

            for (int k = 0; k < keyPairs.Count; k++)
            {
                PureEquiJoinKeyEndpoint oep = keyPairs[k].Outer;
                PureEquiJoinKeyEndpoint iep = keyPairs[k].Inner;
                if (oep.IsDerived)
                {
                    if (_joinedDerived?[oep.Slot] is null)
                    {
                        return false;
                    }
                }
                else if (readers[oep.Slot] is null)
                {
                    return false;
                }
                if (iep.IsDerived)
                {
                    if (_joinedDerived?[iep.Slot] is null)
                    {
                        return false;
                    }
                }
                else if (readers[iep.Slot] is null)
                {
                    return false;
                }
            }

            // Keep tiny single-page recorded joins on nested loop unless TempStore is configured or compound/large!
            if (executionOptions?.TempStore is null && (long)outer.Count * inner.Count <= 256 && keyPairs.Count == 1)
            {
                return false;
            }

            bool mayHaveTextKey = false;
            var keySpecs = new SqlKeyColumnSpec[keyPairs.Count];
            for (int k = 0; k < keyPairs.Count; k++)
            {
                byte? ot = keyPairs[k].Outer.KnownNativeType;
                byte? it = keyPairs[k].Inner.KnownNativeType;
                if (ot is null or NativeTypes.Text || it is null or NativeTypes.Text)
                {
                    mayHaveTextKey = true;
                }
                byte? bareNative = ot is byte ob && it is byte ib && ob == ib ? ob : null;
                keySpecs[k] = new SqlKeyColumnSpec(Descending: false, MemoPrefix: false, IsGuid: false, BareNativeType: bareNative, UseIndexedPrefix: false);
            }
            if (mayHaveTextKey && (plan.Context.Compare != TextCompareMode.Database || Collation is not DatabaseCollation { Sort: not null }))
            {
                return false;
            }

            // Empty preserved/inner short-circuit: matches nested-loop semantics (join.On is never evaluated).
            if (outer.Count == 0 || (inner.Count == 0 && join.Kind == JoinKind.Inner))
            {
                _executedGraceHashJoin = true;
                return true;
            }

            // Build the hash table on the smaller side:
            // - INNER: build on smaller side with LogicalJoinKind.Inner.
            // - LEFT/RIGHT (outer already oriented to preserved side by rightPreserved):
            //   if outer is smaller than inner, build on outer with LogicalJoinKind.Right (preserves unmatched + NULL-key build rows!);
            //   otherwise build on inner with LogicalJoinKind.Left (preserves unmatched + NULL-key probe rows!).
            bool buildOuter = outer.Count < inner.Count;
            LogicalJoinKind graceKind = join.Kind == JoinKind.Inner
                ? LogicalJoinKind.Inner
                : buildOuter
                    ? LogicalJoinKind.Right
                    : LogicalJoinKind.Left;

            var comparer = new SqlKeyComparer(Collation, keySpecs, useCompositeIndexKeys: false);
            SqlExecutionBudget budget = executionOptions?.Budget is not null
                ? GetSpillBudget()
                : new SqlExecutionBudget(64L * 1024 * 1024, 64 * 1024);

            using var grace = new GraceHashJoinOp(
                graceKind,
                comparer,
                keyCount: keyPairs.Count,
                buildPayloadCount: 1, // build-side index (outer index when buildOuter, else inner index)
                probePayloadCount: 1, // probe-side index (inner index when buildOuter, else outer index)
                budget,
                tempStore: executionOptions?.TempStore,
                options: executionOptions,
                tracker: executionOptions?.PlanTracker,
                operatorId: executionOptions?.HashOperatorId ?? 1,
                cancellation: cancellationToken);

            var keyBuf = new NativeVariant[keyPairs.Count];
            var keyOwned = new bool[keyPairs.Count];
            var seenTypeMasks = new uint[keyPairs.Count];
            var payloadBuf = new NativeVariant[1];
            var matchCountsByOuter = new int[outer.Count];
            int localMax = maxMatchesPerOuter;
            List<(int Start, int Count)>? localRuns = multiMatchRuns;
            List<(int OuterIdx, int InnerIdx, RowId?[] Tuple)>? builtMatches = buildOuter ? [] : null;
            List<RowId?[]> buildSide = buildOuter ? outer : inner;
            List<RowId?[]> probeSide = buildOuter ? inner : outer;

            try
            {
                // Build phase over smaller side
                for (int i = 0; i < buildSide.Count; i++)
                {
                    RowId?[] tup = buildSide[i];
                    for (int k = 0; k < keyPairs.Count; k++)
                    {
                        PureEquiJoinKeyEndpoint ep = buildOuter ? keyPairs[k].Outer : keyPairs[k].Inner;
                        byte? otherKnown = buildOuter ? keyPairs[k].Inner.KnownNativeType : keyPairs[k].Outer.KnownNativeType;
                        if (!TryReadJoinEndpointVariant(tup, ep, otherKnown, ref seenTypeMasks[k], out keyBuf[k], out keyOwned[k]))
                        {
                            ClearOwnedKeyBuf(keyBuf, keyOwned, k);
                            return false;
                        }
                    }
                    payloadBuf[0] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = i };
                    bool ok = grace.TryAddBuildRow(keyBuf, payloadBuf, orderToken: i, provenanceHandle: (uint)i, out failure);
                    ClearOwnedKeyBuf(keyBuf, keyOwned, keyPairs.Count);
                    if (!ok)
                    {
                        return true;
                    }
                }
                if (!grace.TryFinishBuild(out failure))
                {
                    return true;
                }

                SqlFailure? EmitMultiMatch(GraceJoinMatch m)
                {
                    int emittedCount = buildOuter ? builtMatches!.Count : list.Count;
                    if (emittedCount >= PairBudget)
                    {
                        return SqlFailure.Open(SqlPhase.Open, "NotModelled.JoinSize", $"hash join exceeded {PairBudget} materialized pairs");
                    }
                    if (buildOuter)
                    {
                        int oi = (int)m.RightPayload[0].Int64;
                        RowId?[] o = outer[oi];
                        if (m.HasLeft)
                        {
                            int ii = (int)m.LeftPayload[0].Int64;
                            RowId?[] inn = inner[ii];
                            var emitted = new RowId?[width];
                            for (int s = 0; s < width; s++)
                            {
                                emitted[s] = o[s] ?? inn[s];
                            }
                            builtMatches!.Add((oi, ii, emitted));
                            int cnt = ++matchCountsByOuter[oi];
                            if (cnt > localMax) localMax = cnt;
                        }
                        else
                        {
                            builtMatches!.Add((oi, -1, (RowId?[])o.Clone()));
                        }
                    }
                    else
                    {
                        int oi = (int)m.LeftPayload[0].Int64;
                        RowId?[] o = outer[oi];
                        if (m.HasRight)
                        {
                            int ii = (int)m.RightPayload[0].Int64;
                            RowId?[] inn = inner[ii];
                            var emitted = new RowId?[width];
                            for (int s = 0; s < width; s++)
                            {
                                emitted[s] = o[s] ?? inn[s];
                            }
                            list.Add(emitted);
                            int cnt = ++matchCountsByOuter[oi];
                            if (cnt > localMax) localMax = cnt;
                        }
                        else
                        {
                            list.Add((RowId?[])o.Clone());
                        }
                    }
                    return null;
                }

                // Probe phase over larger side
                for (int i = 0; i < probeSide.Count; i++)
                {
                    int startIdx = list.Count;
                    RowId?[] tup = probeSide[i];
                    for (int k = 0; k < keyPairs.Count; k++)
                    {
                        PureEquiJoinKeyEndpoint ep = buildOuter ? keyPairs[k].Inner : keyPairs[k].Outer;
                        byte? otherKnown = buildOuter ? keyPairs[k].Outer.KnownNativeType : keyPairs[k].Inner.KnownNativeType;
                        if (!TryReadJoinEndpointVariant(tup, ep, otherKnown, ref seenTypeMasks[k], out keyBuf[k], out keyOwned[k]))
                        {
                            ClearOwnedKeyBuf(keyBuf, keyOwned, k);
                            list.Clear();
                            return false;
                        }
                    }
                    payloadBuf[0] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = i };
                    bool ok = grace.TryProbeRow(keyBuf, payloadBuf, orderToken: i, provenanceHandle: (uint)i, EmitMultiMatch, out failure);
                    ClearOwnedKeyBuf(keyBuf, keyOwned, keyPairs.Count);
                    if (!ok)
                    {
                        return true;
                    }
                    if (!buildOuter && !grace.DidSpill && list.Count - startIdx > 1)
                    {
                        (localRuns ??= []).Add((startIdx, list.Count - startIdx));
                    }
                }
                if (!grace.TryFinishProbe(EmitMultiMatch, out failure))
                {
                    return true;
                }

                didSpill = grace.DidSpill;
                if (buildOuter)
                {
                    if (!didSpill && builtMatches!.Count > 1)
                    {
                        builtMatches.Sort(static (a, b) =>
                        {
                            int c = a.OuterIdx.CompareTo(b.OuterIdx);
                            return c != 0 ? c : a.InnerIdx.CompareTo(b.InnerIdx);
                        });
                    }
                    int baseIdx = list.Count;
                    list.EnsureCapacity(baseIdx + builtMatches!.Count);
                    for (int idx = 0; idx < builtMatches.Count; idx++)
                    {
                        list.Add(builtMatches[idx].Tuple);
                    }
                    if (!didSpill && join.Kind != JoinKind.Inner && builtMatches.Count > 1)
                    {
                        int runStart = 0;
                        while (runStart < builtMatches.Count)
                        {
                            int runOuter = builtMatches[runStart].OuterIdx;
                            int runEnd = runStart + 1;
                            while (runEnd < builtMatches.Count && builtMatches[runEnd].OuterIdx == runOuter)
                            {
                                runEnd++;
                            }
                            if (runEnd - runStart > 1)
                            {
                                (localRuns ??= []).Add((baseIdx + runStart, runEnd - runStart));
                            }
                            runStart = runEnd;
                        }
                    }
                }

                if (!grace.UsedSortMergeFallback)
                {
                    _executedGraceHashJoin = true;
                }
                if (didSpill)
                {
                    _executedSpill = true;
                    _spilledOperatorKind = PlanOperatorKind.Join;
                    _spillTempWriteBytes += grace.SpillTempWriteBytes;
                    _spillTempReadBytes += grace.SpillTempReadBytes;
                    _spillRunPartitionCount += Math.Max(1, grace.SpillPartitionCount);
                    _spillPeakOwnerBytes = Math.Max(_spillPeakOwnerBytes, budget.PeakOrdinaryUsedBytes);
                }
                maxMatchesPerOuter = localMax;
                multiMatchRuns = didSpill ? null : localRuns;
                return true;
            }
            finally
            {
                ClearOwnedKeyBuf(keyBuf, keyOwned, keyPairs.Count);
            }
        }

        /// <summary>
        /// Two-table equality/outer join dynaset with an index on the join key on BOTH sides and no extra WHERE
        /// (qualified.md R-CURSOR-1 CUR-POP, R-SQL-1 SQL-J, PAR-ORDER; evidence/r-q14-dynaset-order/join-*):
        /// join-key order through both indexes, ties in storage order. Driver is the preserved side of an outer join
        /// or the second-listed table of an INNER join regardless of sizes.
        /// </summary>
        private List<RowId?[]>? ProduceTwoTableDynasetBothIndexed(TwoTableJoin two, List<RowId> rows0, List<RowId> rows1, out SqlFailure? failure)
        {
            failure = null;
            int outerSlot = two.Form switch
            {
                TwoTableJoinForm.LeftEquality => 0,
                TwoTableJoinForm.RightEquality => 1,
                _ => 1,
            };
            int innerSlot = 1 - outerSlot;
            PhysicalIndex driverIndex = outerSlot == 0 ? two.LeftIndex! : two.RightIndex!;
            PhysicalIndex innerIndex = innerSlot == 0 ? two.LeftIndex! : two.RightIndex!;
            bool driverAmbiguous = outerSlot == 0 ? two.AmbiguousLeftIndex : two.AmbiguousRightIndex;
            bool innerAmbiguous = innerSlot == 0 ? two.AmbiguousLeftIndex : two.AmbiguousRightIndex;
            IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;

            bool bothMultiPage = readers[0]!.Scan.Navigator.PageCount > 1 && readers[1]!.Scan.Navigator.PageCount > 1;
            bool compound = driverIndex.Columns.Count > 1 || innerIndex.Columns.Count > 1;
            bool descending = !driverIndex.Columns[0].Ascending || !innerIndex.Columns[0].Ascending;
            bool ambiguous = driverAmbiguous || innerAmbiguous;
            bool outerIgnoreNulls = two.Form != TwoTableJoinForm.InnerEquality && driverIndex.IgnoreNulls(idxRules);

            List<RowId> outerStorage = outerSlot == 0 ? rows0 : rows1;
            List<RowId> innerStorage = innerSlot == 0 ? rows0 : rows1;
            List<RowId> outerRows = outerStorage;
            List<RowId> innerRows = innerStorage;
            bool driverWalked = false;
            bool innerWalked = false;

            if (!outerIgnoreNulls && !compound && !descending && !driverAmbiguous)
            {
                if (!WalkIndexRows(outerSlot, driverIndex, outerStorage.Count, out List<RowId>? walked, out failure))
                {
                    return null;
                }
                if (walked is not null)
                {
                    outerRows = walked;
                    driverWalked = true;
                }
            }
            if (!compound && !descending && !innerAmbiguous)
            {
                if (!WalkIndexRows(innerSlot, innerIndex, innerStorage.Count, out List<RowId>? walked, out failure))
                {
                    return null;
                }
                if (walked is not null)
                {
                    innerRows = walked;
                    innerWalked = true;
                }
            }

            bool commaBothDups = false;
            List<RowId?[]> result;
            if (plan.Tree is CrossNode)
            {
                var outerMatches = new int[outerRows.Count];
                var innerMatches = new int[innerRows.Count];
                var matched = new List<(int O, int I, RowId?[] Tuple)>();
                for (int oi = 0; oi < outerRows.Count; oi++)
                {
                    for (int ii = 0; ii < innerRows.Count; ii++)
                    {
                        var t = new RowId?[2];
                        t[outerSlot] = outerRows[oi];
                        t[innerSlot] = innerRows[ii];
                        StandOn(t);
                        RowTest test = plan.Where!.Test(this);
                        if (test == RowTest.Failed)
                        {
                            ExpressionFailure wf = plan.Where.LastFailure!;
                            failure = wf.IsNotModelled
                                ? At(wf)
                                : SqlFailure.Open(SqlPhase.Open, "NotModelled.WhereFailureAtOpen", wf.ToString());
                            return null;
                        }
                        if (test == RowTest.Match)
                        {
                            outerMatches[oi]++;
                            innerMatches[ii]++;
                            matched.Add((oi, ii, t));
                        }
                    }
                }
                commaBothDups = matched.Any(m => outerMatches[m.O] > 1 && innerMatches[m.I] > 1);
                result = new List<RowId?[]>(matched.Count);
                foreach ((int _, int _, RowId?[] tuple) in matched)
                {
                    result.Add(tuple);
                }
            }
            else
            {
                var join = (JoinNode)plan.Tree!;
                result = [];
                foreach (RowId o in outerRows)
                {
                    bool matched = false;
                    foreach (RowId i in innerRows)
                    {
                        var t = new RowId?[2];
                        t[outerSlot] = o;
                        t[innerSlot] = i;
                        StandOn(t);
                        RowTest test = TestTwoTableJoinCondition(join, two, out SqlFailure? condFail);
                        if (condFail is not null)
                        {
                            failure = condFail;
                            return null;
                        }
                        if (test == RowTest.Match)
                        {
                            matched = true;
                            result.Add(t);
                        }
                    }
                    if (!matched && join.Kind != JoinKind.Inner)
                    {
                        var t = new RowId?[2];
                        t[outerSlot] = o;
                        result.Add(t);
                    }
                }
            }

            // Book v1.3 RC-66 (SemanticContract): preserve _joinOrderIdentified strictly for ACE-recorded cases
            // (consumed by ActionExecutor UPDATE-join rules), while allowing unrecorded join dynasets to execute
            // deterministically without NotModelled.DynasetOrder / NotModelled.RowOrder refusals.
            _joinOrderIdentified = !bothMultiPage
                && !compound
                && !descending
                && !outerIgnoreNulls
                && !commaBothDups
                && !ambiguous
                && driverWalked
                && innerWalked;
            return result;
        }

        private bool AllIndexesMatchPhysicalOrder(int slot, IReadOnlyList<RowId> physicalRows, out SqlFailure? failure)
        {
            failure = null;
            IReadOnlyList<PhysicalIndex> indexes = plan.Sources[slot].Table.PhysicalIndexes;
            if (indexes.Count == 0 || physicalRows.Count <= 1)
            {
                return true;
            }
            foreach (PhysicalIndex pi in indexes)
            {
                if (!WalkIndexRows(slot, pi, physicalRows.Count, out List<RowId>? indexRows, out failure))
                {
                    return false;
                }
                if (indexRows is null || indexRows.Count != physicalRows.Count)
                {
                    return false;
                }
                for (int i = 0; i < physicalRows.Count; i++)
                {
                    if (indexRows[i] != physicalRows[i])
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        private bool WalkIndexRows(int slot, PhysicalIndex index, int capacity, out List<RowId>? rows, out SqlFailure? failure)
        {
            rows = null;
            failure = null;
            IndexNavigator? nav = database.OpenIndex(plan.Sources[slot].Table, index, out string? indexFailure);
            if (indexFailure is not null)
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", indexFailure);
                return false;
            }
            if (nav is null)
            {
                return true;
            }
            var list = new List<RowId>(capacity);
            for (IndexPosition? at = nav.First(); at is { } p; at = nav.Next(p))
            {
                list.Add(p.Row);
            }
            if (nav.LastFailure is { } navFailure)
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", navFailure.Predicate);
                return false;
            }
            rows = list;
            return true;
        }

        private static bool IsRecordedCrossNumericJoinPair(ColumnDescriptor leftKey, ColumnDescriptor rightKey)
        {
            if (leftKey.CalculatedResultType is not null || rightKey.CalculatedResultType is not null)
            {
                return false;
            }
            byte ta = BoundSelect.EffectiveType(leftKey), tb = BoundSelect.EffectiveType(rightKey);
            // Recorded left -> right pairs only (r-fix-expr-sql/eq-decimal-bigint-groups #29/#33 Currency = DECIMAL(p<=28);
            // r-sql-1/b-join-bound-types #26 Single = Double, #36 Currency = Double).
            return (ta == NativeTypes.Currency && tb == NativeTypes.Numeric && rightKey.NumericPrecision <= 28)
                || (ta == NativeTypes.Single && tb == NativeTypes.Double)
                || (ta == NativeTypes.Currency && tb == NativeTypes.Double);
        }

        private List<RowId>? ScanAll(int slot, out SqlFailure? failure)
        {
            failure = null;
            var list = new List<RowId>();
            RowReader reader = readers[slot]!;
            int count = 0;
            for (RowId? root = reader.Scan.Next(null); root is { } r; root = reader.Scan.Next(r))
            {
                if ((++count & 4095) == 0 && cancellationToken.IsCancellationRequested)
                {
                    failure = SqlFailure.Canceled(SqlPhase.Open);
                    return null;
                }
                list.Add(r);
            }
            if (reader.Scan.LastFailure is { } storage)
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", storage.Predicate);
                return null;
            }
            return list;
        }

        /// <summary>
        /// The tuples of a FROM subtree (II-11 §8, F-101): a table's rows in scan order; for a join, each preserved-side
        /// tuple against each tuple of the other side, an ON match recorded before any WHERE, and exactly one Null-extended
        /// tuple for an outer row with no match; for a comma list, the cross product. A failing ON fails the open.
        /// </summary>
        private List<RowId?[]>? Produce(SourceNode node, out SqlFailure? failure)
        {
            failure = null;
            int width = readers.Length;
            switch (node)
            {
                case TableNode table:
                    {
                        int s = table.Slots[0];
                        if (plan.Sources[s].Subquery is { } sub)
                        {
                            List<NativeVariant[]>? subRows = MaterializeJoinedDerived(s, sub, out failure);
                            if (subRows is null)
                            {
                                return null;
                            }
                            var derivedList = new List<RowId?[]>(subRows.Count);
                            for (int rIdx = 0; rIdx < subRows.Count; rIdx++)
                            {
                                var t = new RowId?[width];
                                t[s] = new RowId((uint)(rIdx >> 8), (byte)(rIdx & 0xFF));
                                derivedList.Add(t);
                            }
                            return derivedList;
                        }
                        RowReader reader = readers[s]!;
                        var list = new List<RowId?[]>();
                        for (RowId? root = reader.Scan.Next(null); root is { } r; root = reader.Scan.Next(r))
                        {
                            var t = new RowId?[width];
                            t[s] = r;
                            list.Add(t);
                        }
                        if (reader.Scan.LastFailure is { } storage)
                        {
                            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", storage.Predicate);
                            return null;
                        }
                        return list;
                    }
                case JoinNode join:
                    {
                        if (ReferenceEquals(join, plan.Tree)
                            && plan.TwoTable is null
                            && kind == ResultKind.Snapshot
                            && plan.Where is null
                            && IsRecordedNestedLongEqualityJoin(join, out int nestedMaxRows, out bool nestedSingleMatch))
                        {
                            if (TryProduceNestedLongEqualityJoin(join, nestedMaxRows, nestedSingleMatch, out List<RowId?[]>? nestedRows, out failure))
                            {
                                _joinOrderIdentified = true;
                                return nestedRows;
                            }
                            if (failure is not null)
                            {
                                return null;
                            }
                        }
                        List<RowId?[]>? left = Produce(join.Left, out failure);
                        List<RowId?[]>? right = left is null ? null : Produce(join.Right, out failure);
                        if (left is null || right is null)
                        {
                            return null;
                        }
                        bool isTopBaseTwoTableSnapshotNoWhere = ReferenceEquals(join, plan.Tree)
                            && kind == ResultKind.Snapshot
                            && plan.Where is null
                            && join.Left is TableNode topLeftTable
                            && join.Right is TableNode topRightTable
                            && plan.Sources[topLeftTable.Slots[0]].Subquery is null
                            && plan.Sources[topRightTable.Slots[0]].Subquery is null;
                        bool isEqualityOn = join.OnSyntax.Syntax.Root is { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Equal };
                        bool isRecordedInnerSmallNonEqCandidate = isTopBaseTwoTableSnapshotNoWhere
                            && join.Kind == JoinKind.Inner
                            && !isEqualityOn
                            && readers[join.Left.Slots[0]]!.Scan.Navigator.PageCount <= 1
                            && readers[join.Right.Slots[0]]!.Scan.Navigator.PageCount <= 1
                            && left.Count <= 6 && right.Count <= 6 && left.Count == right.Count
                            && plan.Sources[join.Left.Slots[0]].Table.PhysicalIndexes.Count == 0
                            && plan.Sources[join.Right.Slots[0]].Table.PhysicalIndexes.Count == 0;
                        if (!isRecordedInnerSmallNonEqCandidate
                            && isTopBaseTwoTableSnapshotNoWhere
                            && join.Kind == JoinKind.Inner
                            && !isEqualityOn
                            && left.Count <= 8 && right.Count <= 1
                            && readers[join.Left.Slots[0]]!.Scan.Navigator.PageCount <= 1
                            && readers[join.Right.Slots[0]]!.Scan.Navigator.PageCount <= 1)
                        {
                            // evidence/r-def-expr-sql/sql-join-syntax-forms (0de19f645c.a1 calls 133, 140, 161):
                            // admit single-page Snapshot non-eq INNER JOIN (<= 8 x <= 1) only when every physical index
                            // on the multi-row left table agrees with its physical RowId order (preventing index range-scan drift).
                            int leftSlot = join.Left.Slots[0];
                            List<RowId> leftPhysical = new(left.Count);
                            foreach (RowId?[] row in left)
                            {
                                leftPhysical.Add(row[leftSlot]!.Value);
                            }
                            if (AllIndexesMatchPhysicalOrder(leftSlot, leftPhysical, out failure))
                            {
                                isRecordedInnerSmallNonEqCandidate = true;
                            }
                            else if (failure is not null)
                            {
                                return null;
                            }
                        }
                        // evidence/r-q112-ready-gate/len-series-sharp-s-owned-map-and-order-accdb (r-q112-len-series-sharp-s-v2.a1.json
                        // full-after-close with non-monotonic OwnedMap {65, 66, 71} and lcld-after-close with OwnedMap {57, 60, 61}),
                        // evidence/r-q111-ready-gate/sort-multipage-len-series-and-memo-alter-keep-pages-accdb-mdb (63802b5fea.a1
                        // LD and LD_A on ACCDB and Jet 4 MDB), evidence/r-q-fmt-sort/len-series-a-accdb,
                        // evidence/r-q-fmt-sort/len-series-a-mdb-mdb, evidence/r-q-fmt-sort/len-series-e-acute-accdb,
                        // evidence/r-q-fmt-sort/len-series-sharp-s-accdb, evidence/r-q-fmt-sort/len-series-han-accdb,
                        // evidence/r-q2-fmt-sort/collide-bracket-sharp-s-accdb,
                        // evidence/r-q2-fmt-sort/collide-expansion-ae-ligature,
                        // evidence/r-q2-fmt-sort/collide-expansion-decomposed-e,
                        // evidence/r-q2-fmt-sort/collide-expansion-ffi-ligature,
                        // evidence/r-q2-fmt-sort/collide-expansion-sharp-s, and
                        // evidence/r-q2-fmt-sort/collide-expansion-sharp-s-mdb:
                        // Snapshot self-INNER JOIN ON A.K < B.K (Text < Text) WHERE A.<pk> + 1 = B.<pk> on a base table
                        // with a single-column ascending Long PRIMARY KEY (<= 24 rows/side, <= 3 pages) emits rows in
                        // ascending physical OwnedMap scan order (outer = A forward, inner = B forward) on both ACCDB
                        // and Jet 4 MDB, even when OwnedMap physical order diverges from PK order.
                        bool isRecordedSelfTextLtCandidate = ReferenceEquals(join, plan.Tree)
                            && kind == ResultKind.Snapshot
                            && !derived
                            && !isDerivedTable
                            && !isSubquery
                            && !forInsertSelect
                            && plan.Where is not null
                            && plan.IsSelfJoinPkPlusOneWhere
                            && !plan.Grouped
                            && plan.Predicate == SelectPredicate.All
                            && plan.Order.Count == 0
                            && plan.Top is null
                            && plan.Subqueries.Count == 0
                            && plan.ComplexExpansionList.Count == 0
                            && join.Kind == JoinKind.Inner
                            && join.Left is TableNode { Slots: [0] }
                            && join.Right is TableNode { Slots: [1] }
                            && plan.Sources[0].Subquery is null
                            && plan.Sources[1].Subquery is null
                            && plan.Sources[0].Table.FirstPage == plan.Sources[1].Table.FirstPage
                            && string.Equals(plan.Sources[0].TableName, plan.Sources[1].TableName, StringComparison.OrdinalIgnoreCase)
                            && left.Count <= 24 && right.Count <= 24 && left.Count == right.Count
                            && readers[0]!.Scan.Navigator.PageCount <= 3
                            && readers[1]!.Scan.Navigator.PageCount <= 3
                            && IsSelfTextLessThanOn(join);
                        if (isRecordedSelfTextLtCandidate)
                        {
                            if (!SingleLongPrimaryKeyMatchesWithinEachPage(0, left, join.On!.Fields[0].Column.PhysicalNumber, out bool pkWithinPagesOk, out failure))
                            {
                                return null;
                            }
                            if (pkWithinPagesOk)
                            {
                                _isRecordedSelfTextLtJoin = true;
                            }
                        }
                        // r-sql-1/b-join-bound-types (#16/#20: S AS a INNER JOIN S AS b ON Left(a.m, 255) = b.t):
                        // Snapshot self INNER JOIN on non-bare-expr(slot 0) = bare-unindexed-col(slot 1) (<= 16 rows/side, 1 page)
                        // runs outer=right forward, inner=left forward. Indexed bare columns and reversed operands stay refused.
                        bool isRecordedInnerSelfExprEq = isTopBaseTwoTableSnapshotNoWhere
                            && join.Kind == JoinKind.Inner
                            && left.Count <= 16 && right.Count <= 16 && left.Count == right.Count
                            && string.Equals(plan.Sources[join.Left.Slots[0]].TableName, plan.Sources[join.Right.Slots[0]].TableName, StringComparison.OrdinalIgnoreCase)
                            && readers[join.Left.Slots[0]]!.Scan.Navigator.PageCount <= 1
                            && readers[join.Right.Slots[0]]!.Scan.Navigator.PageCount <= 1
                            && IsRecordedSelfExprEqualsUnindexedCol(join);
                        bool rightPreserved = join.Kind == JoinKind.Right || isRecordedInnerSelfExprEq;
                        if (join.PreservedOnFilter is not null && kind != ResultKind.Snapshot)
                        {
                            failure = SqlFailure.Open(
                                SqlPhase.Open,
                                "NotModelled.OuterJoinPreservedSideOnPredicate",
                                "non-snapshot LEFT JOIN with a preserved-side ON predicate is not recorded");
                            return null;
                        }
                        (List<RowId?[]> outer, List<RowId?[]> inner) = rightPreserved ? (right, left) : (left, right);
                        var list = new List<RowId?[]>();
                        var probeTuple = new RowId?[width];
                        int maxMatchesPerOuter = 0;
                        List<(int Start, int Count)>? multiMatchRuns = null;
                        bool multiGraceSpilled = false;
                        if (TryExecuteMultiTableGraceHashJoin(join, rightPreserved, outer, inner, width, list, ref maxMatchesPerOuter, ref multiMatchRuns, out multiGraceSpilled, out failure))
                        {
                            if (failure is not null)
                            {
                                return null;
                            }
                            goto MultiTableJoinDone;
                        }
                        if ((long)outer.Count * inner.Count > PairBudget)
                        {
                            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.JoinSize", $"{outer.Count} x {inner.Count} candidate pairs: the nested loop is bounded at {PairBudget}");
                            return null;
                        }
                        foreach (RowId?[] o in outer)
                        {
                            if (join.PreservedOnFilter is { } preservedFilter)
                            {
                                StandOn(o);
                                RowTest preservedTest = preservedFilter.Test(this);
                                if (preservedTest == RowTest.Failed)
                                {
                                    failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.OnFailure", preservedFilter.LastFailure!.ToString());
                                    return null;
                                }
                                if (preservedTest == RowTest.NoMatch)
                                {
                                    continue;
                                }
                            }
                            int outerStart = list.Count;
                            int matches = 0;
                            foreach (RowId?[] i in inner)
                            {
                                for (int s = 0; s < width; s++)
                                {
                                    probeTuple[s] = o[s] ?? i[s];
                                }
                                StandOn(probeTuple);
                                BoundExpression innerOn = join.CrossSideOn ?? join.On!;
                                RowTest test = innerOn.Test(this);
                                if (test == RowTest.Failed)
                                {
                                    failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.OnFailure", innerOn.LastFailure!.ToString());
                                    return null;
                                }
                                if (test == RowTest.Match)
                                {
                                    matches++;
                                    list.Add((RowId?[])probeTuple.Clone());
                                }
                            }
                            if (matches > 1)
                            {
                                (multiMatchRuns ??= []).Add((outerStart, matches));
                            }
                            if (matches > maxMatchesPerOuter)
                            {
                                maxMatchesPerOuter = matches;
                            }
                            if (matches == 0 && join.Kind != JoinKind.Inner)
                            {
                                if (join.PreservedOnFilter is not null)
                                {
                                    // evidence/r-q76-lab-ready-gate/having-without-groupby-and-join-on-conjuncts (60c3603df0.a1 calls 47-48):
                                    // no unmatched preserved-side row passed c.City = 'Paris' in the fixture, so pre-filter vs inner-join demotion is undecided.
                                    failure = SqlFailure.Open(
                                        SqlPhase.Open,
                                        "NotModelled.OuterJoinPreservedSideOnPredicate",
                                        "a preserved-side row passing a LEFT JOIN preserved-side ON predicate with zero inner matches is not recorded (pre-filter vs inner-join demotion is undecided)");
                                    return null;
                                }
                                list.Add((RowId?[])o.Clone());
                            }
                        }
                    MultiTableJoinDone:
                        if (!multiGraceSpilled && isRecordedInnerSelfExprEq)
                        {
                            // r-sql-1/b-join-bound-types (#16/#20 Left(a.m, 255) = b.t): outer=right forward, inner=left forward.
                            _joinOrderIdentified = true;
                        }
                        else if (!multiGraceSpilled && isRecordedInnerSmallNonEqCandidate && IsInnerJoinOrderInvariant(left, right, list))
                        {
                            // r-sql-13b/join-on-predicate-forms (#5 <, #45 OR, #55 OR/IS NULL): admit only when
                            // outer=left/inner=right forward and outer=right/inner=left forward produce the exact same
                            // row-id sequence; discriminating non-= INNER JOINs (e.g. JA.a <> JB.b) stay NotModelled.RowOrder.
                            _joinOrderIdentified = true;
                        }
                        else if (!multiGraceSpilled && isTopBaseTwoTableSnapshotNoWhere
                            && join.Kind == JoinKind.Left
                            && join.PreservedOnFilter is null
                            && !isEqualityOn
                            && left.Count <= 6 && right.Count <= 6
                            && plan.Sources[join.Left.Slots[0]].Table.PhysicalIndexes.Count == 0
                            && plan.Sources[join.Right.Slots[0]].Table.PhysicalIndexes.Count == 0
                            && readers[join.Left.Slots[0]]!.Scan.Navigator.PageCount <= 1
                            && readers[join.Right.Slots[0]]!.Scan.Navigator.PageCount <= 1)
                        {
                            // r-sql-13b/join-on-predicate-forms (#15 <, #25 <>, #35 OR, #135 IN):
                            // small single-page unindexed base-table Snapshot LEFT JOIN on non-equality ON runs
                            // outer=left forward, inner=right forward (multi-matches proven forward by #25 <> and #135 IN).
                            _joinOrderIdentified = true;
                        }
                        else if (!multiGraceSpilled && ReferenceEquals(join, plan.Tree)
                            && kind == ResultKind.Snapshot
                            && plan.Where is null
                            && join.Kind is JoinKind.Inner or JoinKind.Left
                            && isEqualityOn
                            && join.Left is TableNode leftTable
                            && join.Right is TableNode rightTable
                            && left.Count <= 6 && right.Count <= 6)
                        {
                            if (plan.Sources[leftTable.Slots[0]].Subquery is not null
                                && plan.Sources[rightTable.Slots[0]].Subquery is not null
                                && _joinedDerivedOrdered![leftTable.Slots[0]]
                                && _joinedDerivedOrdered[rightTable.Slots[0]]
                                && (join.Kind == JoinKind.Left || maxMatchesPerOuter <= 1))
                            {
                                // r-sql-1/b-saved-nesting #26 (QL AS a INNER JOIN QL2 AS b) and r-sql-13b/sub-derived-table-forms #75
                                // ((SELECT a FROM JA) AS d LEFT JOIN (SELECT b FROM JB) AS e): two-way Snapshot equality INNER/LEFT
                                // join over small ordered derived/saved sources (without ambiguous INNER multi-matches) preserves
                                // left-outer, right-inner row order.
                                _joinOrderIdentified = true;
                            }
                            else if (join.Kind == JoinKind.Left
                                && plan.Sources[leftTable.Slots[0]].Subquery is null
                                && plan.Sources[rightTable.Slots[0]].Subquery is null
                                && plan.Sources[leftTable.Slots[0]].Table.PhysicalIndexes.Count == 0
                                && plan.Sources[rightTable.Slots[0]].Table.PhysicalIndexes.Count == 0
                                && readers[leftTable.Slots[0]]!.Scan.Navigator.PageCount <= 1
                                && readers[rightTable.Slots[0]]!.Scan.Navigator.PageCount <= 1)
                            {
                                // r-fix-expr-sql/nz-free-forms (calls 30, 34): small single-page unindexed base-table Snapshot
                                // LEFT JOIN on an equality expression (IIf(IsNull(JA.a), 0, JA.a) = IIf(IsNull(JB.b), 0, JB.b))
                                // preserves left-outer storage order; inner multi-match order for a single outer row was not
                                // distinguished in the record (JB.b = 1 on both matches), so mark multi-match runs ambiguous
                                // when a distinguishing inner column is projected.
                                _joinOrderIdentified = true;
                                if (multiMatchRuns is not null)
                                {
                                    foreach ((int start, int matchCount) in multiMatchRuns)
                                    {
                                        _runs.Add((start, matchCount, "the order of unindexed inner matches on a non-column equality ON expression is not recorded"));
                                    }
                                }
                            }
                        }
                        if (!multiGraceSpilled && ReferenceEquals(join, plan.Tree)
                            && kind is ResultKind.Snapshot or ResultKind.Dynaset
                            && !derived
                            && !plan.Grouped
                            && plan.Predicate == SelectPredicate.All
                            && plan.Where is null
                            && plan.Order.Count > 0
                            && !plan.Order.Any(static o => o.MemoPrefix)
                            && plan.Top is null
                            && join.Kind == JoinKind.Inner
                            && isEqualityOn
                            && join.PreservedOnFilter is null
                            && join.Left is TableNode leftOrdTable
                            && join.Right is TableNode rightOrdTable
                            && plan.Sources[leftOrdTable.Slots[0]].Subquery is { Grouped: true, Keys.Count: > 0, Sources: [{ Subquery: null }], Tree: null, IsUnion: false, IsCrosstab: false }
                            && _joinedDerivedOrdered is not null
                            && _joinedDerivedOrdered[leftOrdTable.Slots[0]]
                            && plan.Sources[rightOrdTable.Slots[0]].Subquery is null
                            && maxMatchesPerOuter <= 1)
                        {
                            // evidence/r-q115-tbo-recordcount-roworder/tbo-recordcount-and-roworder-accdb-mdb (r-q115-tbo-recordcount-roworder-v3.a1
                            // calls a_lrg6_d/s, a_lrg18_d/s ACCDB & m_lrg6_d/s, m_lrg18_d/s MDB):
                            // grouped single-table derived subquery INNER JOIN base table (<= 1 match per outer row) ... ORDER BY
                            // emits rows in ascending GROUP BY key order, reversing ties (-1) for <= 15 rows and running ApplyAceQuicksort for >= 16 rows.
                            _recordedOrderedTwoTableInnerJoin = true;
                        }
                        return list;
                    }
                case CrossNode cross:
                    {
                        // r-sql-13b/memo-compare-scope (#15/#25: FROM MMP AS a, MMP AS b WHERE a.m =|< b.m AND a.id < b.id):
                        // Snapshot 2-table comma self-join (<= 15 rows/side, <= 2 pages) with a cross-alias Memo =|< WHERE
                        // predicate (and no cross-alias equality on indexed columns) runs outer=b forward, inner=a forward.
                        if (ReferenceEquals(cross, plan.Tree)
                            && kind == ResultKind.Snapshot
                            && plan.IsMemoSelfJoinWhere
                            && cross.Items is [TableNode { Slots: [0] }, TableNode { Slots: [1] }]
                            && plan.Sources[0].Subquery is null
                            && plan.Sources[1].Subquery is null)
                        {
                            List<RowId>? rows0 = ScanAll(0, out failure);
                            List<RowId>? rows1 = rows0 is null ? null : ScanAll(1, out failure);
                            if (rows0 is null || rows1 is null)
                            {
                                return null;
                            }
                            if ((long)rows0.Count * rows1.Count > PairBudget)
                            {
                                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.JoinSize", $"{rows0.Count} x {rows1.Count} candidate pairs: the cross product is bounded at {PairBudget}");
                                return null;
                            }
                            if (rows0.Count <= 15 && rows1.Count <= 15
                                && readers[0]!.Scan.Navigator.PageCount <= 2
                                && readers[1]!.Scan.Navigator.PageCount <= 2)
                            {
                                _joinOrderIdentified = true;
                            }
                            var memoPairs = new List<RowId?[]>(rows0.Count * rows1.Count);
                            foreach (RowId bRow in rows1)
                            {
                                foreach (RowId aRow in rows0)
                                {
                                    var t = new RowId?[width];
                                    t[0] = aRow;
                                    t[1] = bRow;
                                    memoPairs.Add(t);
                                }
                            }
                            return memoPairs;
                        }
                        // evidence/r-q95-ready-gate/btree-split-inner-and-interior-free-allocator-accdb (9e5d6c7653.a1 calls 108, 111;
                        // p1b-after-insert-allocnew page 49 AllocNew Id = 1,11,2,12,...,10,20 and pages 53..57 AllocNew2 Id = 1,11,21,2,12,22,...):
                        // INSERT INTO ... SELECT ... FROM T AS a, T AS b WHERE arith(+, *, a.N, b.N) < K
                        // over a single-page (<= 10 rows) base table with a single ascending non-IgnoreNulls Long PK whose index order matches
                        // physical RowId order iterates right-to-left: b (slot 1) outer, a (slot 0) inner.
                        if (forInsertSelect
                            && ReferenceEquals(cross, plan.Tree)
                            && kind == ResultKind.Snapshot
                            && !derived
                            && !plan.Grouped
                            && plan.Predicate == SelectPredicate.All
                            && plan.Top is null
                            && plan.Order.Count == 0
                            && plan.Subqueries.Count == 0
                            && plan.ComplexExpansionList.Count == 0
                            && plan.IsTwoWaySelfCrossWhere
                            && cross.Items is [TableNode { Slots: [0] }, TableNode { Slots: [1] }]
                            && plan.Sources[0].Subquery is null
                            && plan.Sources[1].Subquery is null
                            && database is ISqlSchemaDatabase twoWaySchemaDb
                            && twoWaySchemaDb.OpenSchemaWriter(out _) is { IsVerifiedAccdb: true })
                        {
                            TableDefinition selfTable = plan.Sources[0].Table;
                            IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
                            if (selfTable.TableType == 0x4E
                                && selfTable.PhysicalIndexes.Count == 1
                                && selfTable.LogicalIndexes.Count == 1
                                && selfTable.LogicalIndexes[0].IndexType == idxRules.PrimaryKeyType
                                && selfTable.PhysicalOf(selfTable.LogicalIndexes[0]) is { Columns: [{ Ascending: true }] } pkPhys
                                && !pkPhys.IgnoreNulls(idxRules)
                                && readers[0]!.Scan.Navigator.PageCount <= 1)
                            {
                                List<RowId>? selfRows = ScanAll(0, out failure);
                                if (selfRows is null)
                                {
                                    return null;
                                }
                                if (selfRows.Count <= 10)
                                {
                                    bool indexesAgree = AllIndexesMatchPhysicalOrder(0, selfRows, out failure);
                                    if (failure is not null)
                                    {
                                        return null;
                                    }
                                    if (indexesAgree)
                                    {
                                        _joinOrderIdentified = true;
                                        var pairs = new List<RowId?[]>(selfRows.Count * selfRows.Count);
                                        foreach (RowId bRow in selfRows)
                                        {
                                            foreach (RowId aRow in selfRows)
                                            {
                                                var t = new RowId?[width];
                                                t[0] = aRow;
                                                t[1] = bRow;
                                                pairs.Add(t);
                                            }
                                        }
                                        return pairs;
                                    }
                                }
                            }
                        }
                        // evidence/r-q96-ready-gate/r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages (c313cd5030.a1 calls 17, 41, 66, 90;
                        // bulk-accdb-before-fresh-ix, bulk-mdb-before-fresh-ix, bulk-accdb-after-incr-ix, bulk-mdb-after-incr-ix),
                        // evidence/r-q95-ready-gate/btree-split-inner-and-interior-free-allocator-accdb (9e5d6c7653.a1 calls 18, 27, 36, 45; p1a-before-splits),
                        // evidence/r-q94-ready-gate/maxlocksperfile-and-copyfromrecordset-shape-accdb (53113f13f1.a1 calls 18, 20),
                        // evidence/r-txn-1/create-a-accdb (5e9fb1e569.a1 call 44) and evidence/r-txn-1/create-a-mdb (3cf7c395f4.a1 call 44):
                        // INSERT INTO ... SELECT ... FROM T AS a, T AS b, T AS c [WHERE <a.N < K | arith(a.N, b.N, c.N) < K>]
                        // over a single-page (<= 10 rows) base table with a single ascending non-IgnoreNulls Long PK whose index order matches
                        // physical RowId order iterates right-to-left: c (slot 2) outermost, b (slot 1) middle, a (slot 0) innermost.
                        if (forInsertSelect
                            && ReferenceEquals(cross, plan.Tree)
                            && kind == ResultKind.Snapshot
                            && !derived
                            && !plan.Grouped
                            && plan.Predicate == SelectPredicate.All
                            && plan.Top is null
                            && plan.Order.Count == 0
                            && plan.Subqueries.Count == 0
                            && plan.ComplexExpansionList.Count == 0
                            && plan.IsThreeWaySelfCrossWhere
                            && cross.Items is [TableNode { Slots: [0] }, TableNode { Slots: [1] }, TableNode { Slots: [2] }]
                            && plan.Sources[0].Subquery is null
                            && plan.Sources[1].Subquery is null
                            && plan.Sources[2].Subquery is null)
                        {
                            TableDefinition selfTable = plan.Sources[0].Table;
                            IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
                            if (selfTable.TableType == 0x4E
                                && selfTable.PhysicalIndexes.Count == 1
                                && selfTable.LogicalIndexes.Count == 1
                                && selfTable.LogicalIndexes[0].IndexType == idxRules.PrimaryKeyType
                                && selfTable.PhysicalOf(selfTable.LogicalIndexes[0]) is { Columns: [{ Ascending: true }] } pkPhys
                                && !pkPhys.IgnoreNulls(idxRules)
                                && readers[0]!.Scan.Navigator.PageCount <= 1)
                            {
                                List<RowId>? selfRows = ScanAll(0, out failure);
                                if (selfRows is null)
                                {
                                    return null;
                                }
                                if (selfRows.Count <= 10)
                                {
                                    bool indexesAgree = AllIndexesMatchPhysicalOrder(0, selfRows, out failure);
                                    if (failure is not null)
                                    {
                                        return null;
                                    }
                                    if (indexesAgree)
                                    {
                                        _joinOrderIdentified = true;
                                        var triples = new List<RowId?[]>(selfRows.Count * selfRows.Count * selfRows.Count);
                                        foreach (RowId cRow in selfRows)
                                        {
                                            foreach (RowId bRow in selfRows)
                                            {
                                                foreach (RowId aRow in selfRows)
                                                {
                                                    var t = new RowId?[width];
                                                    t[0] = aRow;
                                                    t[1] = bRow;
                                                    t[2] = cRow;
                                                    triples.Add(t);
                                                }
                                            }
                                        }
                                        return triples;
                                    }
                                }
                            }
                        }
                        List<RowId?[]> list = [new RowId?[width]];
                        foreach (SourceNode item in cross.Items)
                        {
                            List<RowId?[]>? rows = Produce(item, out failure);
                            if (rows is null)
                            {
                                return null;
                            }
                            if ((long)list.Count * rows.Count > PairBudget)
                            {
                                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.JoinSize", $"{list.Count} x {rows.Count} candidate pairs: the cross product is bounded at {PairBudget}");
                                return null;
                            }
                            var next = new List<RowId?[]>(list.Count * rows.Count);
                            foreach (RowId?[] a in list)
                            {
                                foreach (RowId?[] b in rows)
                                {
                                    var t = new RowId?[width];
                                    for (int s = 0; s < width; s++)
                                    {
                                        t[s] = a[s] ?? b[s];
                                    }
                                    next.Add(t);
                                }
                            }
                            list = next;
                        }
                        return list;
                    }
                default:
                    failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Source", node.GetType().Name);
                    return null;
            }
        }

        /// <summary>
        /// Checks <c>r-sql-1/b-join-bound-types</c> (#16/#20: <c>Left(a.m, 255) = b.t</c>): non-bare expression on
        /// slot 0 equal to a bare unindexed column on slot 1.
        /// </summary>
        private bool IsRecordedSelfExprEqualsUnindexedCol(JoinNode join)
        {
            if (join.OnSyntax.Syntax.Root is not { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Equal, Left.Kind: not SyntaxKind.Name, Right: { Kind: SyntaxKind.Name } }
                || join.On is null
                || join.On.Fields.Count < 2)
            {
                return false;
            }
            // In BoundExpression.Fields, operands are bound left-to-right, so the final field is Right (bare column).
            ColumnBinding rightField = join.On.Fields[^1];
            if (rightField.Source != 1 || plan.Sources[1].IndexLeaders.Contains(rightField.Column.PhysicalNumber))
            {
                return false;
            }
            for (int i = 0; i < join.On.Fields.Count - 1; i++)
            {
                if (join.On.Fields[i].Source != 0)
                {
                    return false;
                }
            }
            return true;
        }

        private bool SingleLongPrimaryKeyMatchesWithinEachPage(
            int slot,
            List<RowId?[]> physicalRows,
            int joinColPhysicalNumber,
            out bool matches,
            out SqlFailure? failure)
        {
            matches = false;
            failure = null;
            TableDefinition table = plan.Sources[slot].Table;
            IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
            LogicalIndex? pkLogical = null;
            foreach (LogicalIndex li in table.LogicalIndexes)
            {
                if (li.IndexType == idxRules.PrimaryKeyType)
                {
                    pkLogical = li;
                    break;
                }
            }
            if (pkLogical is null
                || table.PhysicalOf(pkLogical) is not { Columns: [{ Ascending: true } pkCol] } pkPhys
                || pkPhys.IgnoreNulls(idxRules)
                || table.Columns.FirstOrDefault(c => c.PhysicalNumber == pkCol.PhysicalNumber) is not { TypeCode: Format.NativeTypes.Long, CalculatedResultType: null })
            {
                return true;
            }
            if (physicalRows.Count <= 1)
            {
                matches = true;
                return true;
            }
            if (!WalkIndexRows(slot, pkPhys, physicalRows.Count, out List<RowId>? indexRows, out failure))
            {
                return failure is null;
            }
            if (indexRows is null || indexRows.Count != physicalRows.Count)
            {
                return true;
            }
            var pkRank = new Dictionary<RowId, int>(indexRows.Count);
            for (int i = 0; i < indexRows.Count; i++)
            {
                pkRank[indexRows[i]] = i;
            }
            uint? currentPage = null;
            int prevPageRank = -1;
            int prevGlobalRank = -1;
            bool globalAscending = true;
            foreach (RowId?[] row in physicalRows)
            {
                if (row[slot] is not { } id || !pkRank.TryGetValue(id, out int rank))
                {
                    return true;
                }
                if (currentPage != id.Page)
                {
                    currentPage = id.Page;
                    prevPageRank = rank;
                }
                else if (rank <= prevPageRank)
                {
                    return true;
                }
                else
                {
                    prevPageRank = rank;
                }
                if (rank <= prevGlobalRank)
                {
                    globalAscending = false;
                }
                prevGlobalRank = rank;
            }
            if (!globalAscending)
            {
                bool hasLeadingJoinColIndex = false;
                foreach (PhysicalIndex pi in table.PhysicalIndexes)
                {
                    if (pi.Columns.Count > 0 && pi.Columns[0].PhysicalNumber == joinColPhysicalNumber)
                    {
                        hasLeadingJoinColIndex = true;
                        break;
                    }
                }
                if (!hasLeadingJoinColIndex)
                {
                    return true;
                }
            }
            matches = true;
            return true;
        }

        private static bool IsSelfTextLessThanOn(JoinNode join)
        {
            if (join.OnSyntax.Syntax.Root is not { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Less, Left.Kind: SyntaxKind.Name, Right.Kind: SyntaxKind.Name }
                || join.On is null
                || join.On.Fields.Count != 2)
            {
                return false;
            }
            ColumnBinding leftField = join.On.Fields[0];
            ColumnBinding rightField = join.On.Fields[1];
            return leftField.Source == 0
                && rightField.Source == 1
                && leftField.Column.PhysicalNumber == rightField.Column.PhysicalNumber
                && leftField.Column is { TypeCode: Format.NativeTypes.Text, CalculatedResultType: null };
        }

        /// <summary>
        /// Checks whether a small non-equality INNER JOIN's matched (slot 0, slot 1) RowId sequence from
        /// <c>(outer=left, inner=right)</c> forward is identical to <c>(outer=right, inner=left)</c> forward
        /// (<c>r-sql-13b/join-on-predicate-forms</c> #5, #45, #55).
        /// </summary>
        private static bool IsInnerJoinOrderInvariant(List<RowId?[]> left, List<RowId?[]> right, List<RowId?[]> leftOuterMatches)
        {
            if (leftOuterMatches.Count <= 1)
            {
                return true;
            }
            var leftIndex = new Dictionary<RowId, int>(left.Count);
            for (int i = 0; i < left.Count; i++)
            {
                if (left[i][0] is { } id)
                {
                    leftIndex[id] = i;
                }
            }
            var rightIndex = new Dictionary<RowId, int>(right.Count);
            for (int j = 0; j < right.Count; j++)
            {
                if (right[j][1] is { } id)
                {
                    rightIndex[id] = j;
                }
            }
            // Matches are already ordered by (leftIdx, rightIdx) ascending. They are identical under (rightIdx, leftIdx)
            // ascending iff rightIdx is non-decreasing across the sequence (and whenever rightIdx ties, leftIdx increases).
            int prevR = -1, prevL = -1;
            foreach (RowId?[] m in leftOuterMatches)
            {
                if (m[0] is not { } lid || m[1] is not { } rid
                    || !leftIndex.TryGetValue(lid, out int lPos)
                    || !rightIndex.TryGetValue(rid, out int rPos))
                {
                    return false;
                }
                if (rPos < prevR || (rPos == prevR && lPos < prevL))
                {
                    return false;
                }
                prevR = rPos;
                prevL = lPos;
            }
            return true;
        }

        /// <summary>
        /// Multi-table nested Snapshot bare-column LONG equality joins over small (&lt;= 6 rows/table and &lt;= 6 intermediate
        /// rows) single-page base tables with no WHERE:
        /// <list type="bullet">
        ///   <item>Left-deep unindexed <c>LEFT</c>/<c>INNER</c> chains (<c>r-sql-13b/join-nesting-four-tables</c> #5, #105),</item>
        ///   <item>Right-nested unindexed <c>T1 LEFT (T2 LEFT T3)</c> (<c>r-sql-13b/join-nesting-four-tables</c> #15),</item>
        ///   <item>Right-nested unindexed <c>T1 INNER (T2 RIGHT T3)</c> (<c>r-sql-13b/join-nesting-four-tables</c> #65),</item>
        ///   <item>Balanced 2x2 unindexed <c>(T1 INNER T2) INNER (T3 INNER T4)</c> (<c>r-sql-13b/join-nesting-four-tables</c> #85),</item>
        ///   <item>Left-deep <c>LEFT</c> chains where each inner join key is unindexed or matches at most 1 row per outer row (<c>r-sql-1/b-join-nesting</c> #26).</item>
        /// </list>
        /// Indexed nested <c>INNER</c> joins, multi-match indexed inner keys, unprobed nesting shapes, and
        /// intermediate counts &gt; 6 stay refused as <c>NotModelled.RowOrder</c>.
        /// </summary>
        private bool IsRecordedNestedLongEqualityJoin(JoinNode root, out int maxRows, out bool requireSingleMatchPerOuter)
        {
            maxRows = 6;
            requireSingleMatchPerOuter = false;
            if (IsLeftDeepNestedChain(root, requireAllUnindexed: true))
            {
                return true;
            }
            if (IsLeftDeepAllLeftChain(root))
            {
                return true;
            }
            // evidence/r-def-expr-sql/sql-join-syntax-forms (0de19f645c.a1 call 105: (Dm LEFT JOIN One ON Dm.ID = One.ID) INNER JOIN Dm AS d2 ON d2.ID = Dm.ID):
            // 3-table single-page base-table Snapshot (T1 LEFT JOIN T2) INNER JOIN T1 AS alias on LONG equality where the outer INNER
            // self-joins preserved T1 to T3 on the same column (<= 8 rows/table, <= 1 match per outer row, and every physical index on
            // T1/T3 agrees with physical RowId order; T2 has <= 1 row when indexed).
            if (root is { Kind: JoinKind.Inner, Left: JoinNode { Kind: JoinKind.Left, Left: TableNode lt1, Right: TableNode lt2 } lLeft, Right: TableNode lt3 }
                && TryNestedLongEqualityKeys(lLeft, out _, out _)
                && TryNestedLongEqualityKeys(root, out ColumnBinding outerLeftKey, out ColumnBinding outerRightKey)
                && outerLeftKey.Source == lt1.Slots[0]
                && string.Equals(plan.Sources[lt1.Slots[0]].TableName, plan.Sources[lt3.Slots[0]].TableName, StringComparison.OrdinalIgnoreCase)
                && outerLeftKey.Column.PhysicalNumber == outerRightKey.Column.PhysicalNumber
                && IsRecordedNestedLeaf(lt1, requireUnindexed: false)
                && IsRecordedNestedLeaf(lt2, requireUnindexed: false)
                && IsRecordedNestedLeaf(lt3, requireUnindexed: false))
            {
                maxRows = 8;
                requireSingleMatchPerOuter = true;
                return true;
            }
            // Right-nested unindexed T1 LEFT (T2 LEFT T3) (join-nesting-four-tables #15)
            // or T1 INNER (T2 RIGHT T3) (join-nesting-four-tables #65).
            if (root is { Left: TableNode rt1, Right: JoinNode { Left: TableNode rt2, Right: TableNode rt3 } rInner }
                && ((root.Kind == JoinKind.Left && rInner.Kind == JoinKind.Left)
                    || (root.Kind == JoinKind.Inner && rInner.Kind == JoinKind.Right))
                && TryNestedLongEqualityKeys(root, out _, out _)
                && TryNestedLongEqualityKeys(rInner, out _, out _)
                && IsRecordedNestedLeaf(rt1, requireUnindexed: true)
                && IsRecordedNestedLeaf(rt2, requireUnindexed: true)
                && IsRecordedNestedLeaf(rt3, requireUnindexed: true))
            {
                return true;
            }
            // Balanced 2x2 unindexed all-INNER: (T1 INNER JOIN T2) INNER JOIN (T3 INNER JOIN T4) (join-nesting-four-tables #85).
            if (root is { Kind: JoinKind.Inner, Left: JoinNode { Kind: JoinKind.Inner, Left: TableNode t1, Right: TableNode t2 } jl, Right: JoinNode { Kind: JoinKind.Inner, Left: TableNode t3, Right: TableNode t4 } jr }
                && TryNestedLongEqualityKeys(root, out _, out _)
                && TryNestedLongEqualityKeys(jl, out _, out _)
                && TryNestedLongEqualityKeys(jr, out _, out _)
                && IsRecordedNestedLeaf(t1, requireUnindexed: true)
                && IsRecordedNestedLeaf(t2, requireUnindexed: true)
                && IsRecordedNestedLeaf(t3, requireUnindexed: true)
                && IsRecordedNestedLeaf(t4, requireUnindexed: true))
            {
                return true;
            }
            return false;
        }

        private bool IsRecordedNestedLeaf(TableNode t, bool requireUnindexed)
        {
            int slot = t.Slots[0];
            return plan.Sources[slot].Subquery is null
                && readers[slot]!.Scan.Navigator.PageCount <= 1
                && (!requireUnindexed || plan.Sources[slot].Table.PhysicalIndexes.Count == 0);
        }

        private bool IsLeftDeepNestedChain(SourceNode node, bool requireAllUnindexed)
        {
            if (node is TableNode leaf)
            {
                return IsRecordedNestedLeaf(leaf, requireAllUnindexed);
            }
            if (node is not JoinNode j || j.Right is not TableNode rightLeaf || j.Kind is not (JoinKind.Inner or JoinKind.Left))
            {
                return false;
            }
            return TryNestedLongEqualityKeys(j, out _, out _)
                && IsRecordedNestedLeaf(rightLeaf, requireAllUnindexed)
                && IsLeftDeepNestedChain(j.Left, requireAllUnindexed);
        }

        private bool IsLeftDeepAllLeftChain(SourceNode node)
        {
            if (node is TableNode leaf)
            {
                return IsRecordedNestedLeaf(leaf, requireUnindexed: false);
            }
            if (node is not JoinNode j || j.Kind != JoinKind.Left || j.Right is not TableNode rightLeaf)
            {
                return false;
            }
            return TryNestedLongEqualityKeys(j, out _, out _)
                && IsRecordedNestedLeaf(rightLeaf, requireUnindexed: false)
                && IsLeftDeepAllLeftChain(j.Left);
        }

        private static bool TryNestedLongEqualityKeys(JoinNode join, out ColumnBinding leftKey, out ColumnBinding rightKey)
        {
            leftKey = default!;
            rightKey = default!;
            if (join.OnSyntax.Syntax.Root is not { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Equal, Left: { Kind: SyntaxKind.Name }, Right: { Kind: SyntaxKind.Name } }
                || join.On is null
                || join.On.Fields.Count != 2)
            {
                return false;
            }
            ColumnBinding f0 = join.On.Fields[0];
            ColumnBinding f1 = join.On.Fields[1];
            if (BoundSelect.EffectiveType(f0.Column) != NativeTypes.Long
                || BoundSelect.EffectiveType(f1.Column) != NativeTypes.Long)
            {
                return false;
            }
            bool f0Left = join.Left.Slots.Contains(f0.Source) && join.Right.Slots.Contains(f1.Source);
            bool f1Left = join.Left.Slots.Contains(f1.Source) && join.Right.Slots.Contains(f0.Source);
            if (!f0Left && !f1Left)
            {
                return false;
            }
            leftKey = f0Left ? f0 : f1;
            rightKey = f0Left ? f1 : f0;
            return true;
        }

        private bool TryProduceNestedLongEqualityJoin(SourceNode node, int maxRows, bool requireSingleMatchPerOuter, out List<RowId?[]>? rows, out SqlFailure? failure)
        {
            rows = null;
            failure = null;
            int width = readers.Length;
            if (node is TableNode tableNode)
            {
                int s = tableNode.Slots[0];
                List<RowId>? scanned = ScanAll(s, out failure);
                if (scanned is null)
                {
                    return false;
                }
                if (scanned.Count > maxRows)
                {
                    return false;
                }
                if (requireSingleMatchPerOuter && !AllIndexesMatchPhysicalOrder(s, scanned, out failure))
                {
                    return false;
                }
                rows = new List<RowId?[]>(scanned.Count);
                foreach (RowId r in scanned)
                {
                    var t = new RowId?[width];
                    t[s] = r;
                    rows.Add(t);
                }
                return true;
            }
            if (node is not JoinNode join || !TryNestedLongEqualityKeys(join, out ColumnBinding leftKey, out ColumnBinding rightKey))
            {
                return false;
            }
            if (!TryProduceNestedLongEqualityJoin(join.Left, maxRows, requireSingleMatchPerOuter, out List<RowId?[]>? left, out failure)
                || !TryProduceNestedLongEqualityJoin(join.Right, maxRows, requireSingleMatchPerOuter, out List<RowId?[]>? right, out failure))
            {
                return false;
            }
            if (left!.Count > maxRows || right!.Count > maxRows)
            {
                return false;
            }
            if (requireSingleMatchPerOuter
                && join.Kind == JoinKind.Left
                && join.Right is TableNode rightLeafCheck
                && plan.Sources[rightLeafCheck.Slots[0]].Table.PhysicalIndexes.Count > 0
                && right.Count > 1)
            {
                return false;
            }
            if ((long)left.Count * right.Count > PairBudget)
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.JoinSize", $"{left.Count} x {right.Count} candidate pairs: the nested loop is bounded at {PairBudget}");
                return false;
            }
            bool rightOuter = join.Kind switch
            {
                JoinKind.Left => false,
                JoinKind.Right => true,
                _ => right.Count <= left.Count,
            };
            SourceNode innerNode = rightOuter ? join.Left : join.Right;
            ColumnBinding innerKey = rightOuter ? leftKey : rightKey;
            bool innerKeyIndexed = innerNode is TableNode innerLeaf
                && plan.Sources[innerLeaf.Slots[0]].IndexLeaders.Contains(innerKey.Column.PhysicalNumber);
            List<RowId?[]> outer = rightOuter ? right : left;
            List<RowId?[]> inner = rightOuter ? left : right;
            inner.Reverse();

            var result = new List<RowId?[]>();
            foreach (RowId?[] o in outer)
            {
                int matchCount = 0;
                foreach (RowId?[] i in inner)
                {
                    var t = new RowId?[width];
                    for (int s = 0; s < width; s++)
                    {
                        t[s] = o[s] ?? i[s];
                    }
                    StandOn(t);
                    RowTest test = join.On!.Test(this);
                    if (test == RowTest.Failed)
                    {
                        failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.OnFailure", join.On.LastFailure!.ToString());
                        return false;
                    }
                    if (test == RowTest.Match)
                    {
                        matchCount++;
                        if ((innerKeyIndexed || requireSingleMatchPerOuter) && matchCount > 1)
                        {
                            // Indexed inner join key or single-match-recorded shape with >1 matches per outer row is unprobed; fall back to NotModelled.RowOrder.
                            return false;
                        }
                        result.Add(t);
                    }
                }
                if (matchCount == 0 && join.Kind != JoinKind.Inner)
                {
                    result.Add((RowId?[])o.Clone());
                }
            }
            rows = result;
            return true;
        }

        /// <summary>Place the readers on a tuple under construction: its rows, and Null for the slots it does not have yet.</summary>
        private List<NativeVariant[]>? MaterializeJoinedDerived(int sourceIndex, BoundSelect sub, out SqlFailure? failure)
        {
            if (_joinedDerived![sourceIndex] is { } cached)
            {
                failure = null;
                return cached;
            }
            bool[] referenced = plan.Sources[sourceIndex].ReferencedColumns!;
            SelectCursor? child = OpenCore(sub, database, ResultKind.Snapshot, CopyNullableParameters(), referenced, out failure, executionOptions: executionOptions, isDerivedTable: true, skipDeletedRows: skipDeletedRows, trackUnordered: true, cancellationToken: cancellationToken);
            if (child is null)
            {
                return null;
            }
            var subRows = new List<NativeVariant[]>();
            bool childUnordered = false;
            try
            {
                child.MoveFirst();
                while (!child.Eof)
                {
                    if (child.FetchFailure is { } fetch)
                    {
                        failure = fetch;
                        return null;
                    }
                    var row = new NativeVariant[referenced.Length];
                    bool rowDeleted = false;
                    for (int c = 0; c < referenced.Length; c++)
                    {
                        if (!referenced[c])
                        {
                            continue;
                        }
                        if (!child.Read(c, out NativeVariant v, out SqlFailure? read, anyOrder: true, out bool rowUnordered))
                        {
                            for (int clean = 0; clean < c; clean++)
                            {
                                SelectValues.Clear(ref row[clean]);
                            }
                            if (skipDeletedRows && read is { IsNotModelled: false, Number: 3167 })
                            {
                                rowDeleted = true;
                                break;
                            }
                            failure = read! with { Phase = SqlPhase.Open };
                            return null;
                        }
                        childUnordered |= rowUnordered;
                        row[c] = Copy(v);
                    }
                    if (rowDeleted)
                    {
                        child.MoveNext();
                        continue;
                    }
                    subRows.Add(row);
                    child.MoveNext();
                }
                if (child.FetchFailure is { } last)
                {
                    failure = last;
                    return null;
                }
                _joinedDerived[sourceIndex] = subRows;
                _joinedDerivedOrdered![sourceIndex] = !childUnordered;
                subRows = null!;
                return _joinedDerived[sourceIndex];
            }
            finally
            {
                child.Dispose();
                if (subRows is not null)
                {
                    foreach (NativeVariant[] row in subRows)
                    {
                        for (int c = 0; c < row.Length; c++)
                        {
                            SelectValues.Clear(ref row[c]);
                        }
                    }
                }
            }
        }

        private void StandOn(RowId?[] tuple)
        {
            for (int s = 0; s < tuple.Length; s++)
            {
                _nullExtended[s] = tuple[s] is null;
                if (readers[s] is { } rdr)
                {
                    if (tuple[s] is { } r)
                    {
                        rdr.Position(r);
                    }
                }
                else if (_joinedDerivedRow is not null)
                {
                    _joinedDerivedRow[s] = SelectCursor.PackJoinedDerivedRow(tuple[s]);
                }
            }
        }

        private List<ResultRow>? Materialize(out SqlFailure? failure)
        {
            failure = null;
            List<ResultRow>? rows;
            if (plan.Grouped && plan.Keys.Count == 0 && plan.Tree is { } crossTree && plan.TwoTable is null && IsPureCrossTree(crossTree))
            {
                rows = StreamingCrossGroups(crossTree, out failure);
            }
            else if (plan.Grouped
                && plan.Keys.Count == 0
                && plan.Having is null
                && plan.ComplexExpansionList.Count == 0
                && plan.TwoTable is { } twoCount
                && twoCount.Form != TwoTableJoinForm.Cross
                && plan.Aggregates.Count == 1
                && plan.Aggregates[0] is { Kind: AggregateKind.CountRows }
                && (plan.Where is null || (plan.Tree is CrossNode && twoCount.IsCommaJoin && twoCount.Form == TwoTableJoinForm.InnerEquality && !twoCount.HasExtraWhere))
                && TryStreamingTwoTableCountStar(twoCount, out List<ResultRow>? streamedCountRows, out failure))
            {
                rows = streamedCountRows;
            }
            else if (failure is null
                && plan.Grouped
                && plan.Keys.Count == 0
                && plan.Having is null
                && plan.Where is null
                && plan.ComplexExpansionList.Count == 0
                && plan.TwoTable is null
                && plan.Aggregates.Count == 1
                && plan.Aggregates[0] is { Kind: AggregateKind.CountRows }
                && plan.Tree is JoinNode threeTree
                && TryStreamingThreeTableCountStar(threeTree, out List<ResultRow>? streamedThreeRows, out failure))
            {
                rows = streamedThreeRows;
            }
            else if (failure is null
                && plan.Grouped
                && plan.Keys.Count == 0
                && plan.Having is null
                && plan.Tree is null
                && !plan.IsUnion
                && !plan.IsCrosstab
                && plan.Sources.Count == 1
                && plan.Sources[0].Subquery is null
                && plan.ComplexExpansionList.Count == 0
                && plan.Aggregates.Count == 1
                && plan.Subqueries.Count == 0
                && plan.Parameters.Count == 0
                && IndexOnlyExtremaOp.TryExecuteSingleTableExtrema(plan, database, parameters, executionOptions?.PlanTracker, out NativeVariant extremaVal, out failure))
            {
                _executedIndexOnlyExtrema = true;
                _slotWidth = 1;
                _slots.Add(extremaVal);
                rows = [new ResultRow(default, 0, 0)];
            }
            else if (failure is not null)
            {
                return null;
            }
            else
            {
                if (readers.Length > 0 && plan.Sources.Count > 0 && plan.Sources[0].Subquery is null && readers[0] is null)
                {
                    if (!EnsureBaseReaderOpen(0, out failure))
                    {
                        return null;
                    }
                }
                List<ResultRow>? roots = Qualifying(out failure);
                if (roots is null)
                {
                    return null;
                }
                rows = plan.Grouped ? Groups(roots, out failure) : roots;
            }
            if (rows is null)
            {
                return null;
            }
            if (plan.Predicate == SelectPredicate.Distinct)
            {
                rows = Distinct(rows, out failure);
                if (rows is null)
                {
                    return null;
                }
            }
            else if (plan.Predicate == SelectPredicate.DistinctRow && _distinctRowSource >= 0)
            {
                rows = DistinctRow(rows, _distinctRowSource);
            }
            if (plan.Tree is not null && !_joinOrderIdentified && !plan.Grouped && plan.Predicate != SelectPredicate.Distinct && plan.Order.Count == 0 && rows.Count > 1)
            {
                // qualified.md R-SQL-1 SQL-J, PAR-ORDER, r-par-1/order-join-duplicate-matches, r-sql-13b/join-cross-forms:
                // outside the identified two-table join cases, the row order of a join is not identified.
                _runs.Add((0, rows.Count, "the row order of a join is not identified (PAR-ORDER)"));
            }
            if (!elideOrderBy && plan.Order.Count > 0)
            {
                rows = Sorted(rows, out failure);
                if (rows is null)
                {
                    return null;
                }
            }
            if (plan.Top is { } top)
            {
                rows = Cut(rows, top, out failure);
            }
            return rows;
        }

        private void Stand(ResultRow row) => SelectCursor.Stand(row, readers, _tuples, _nullExtended, ref _group, ref _derivedRow, _joinedDerivedRow);

        private NativeVariant?[] CopyNullableParameters()
        {
            if (parameters.Length == 0)
            {
                return [];
            }
            var values = new NativeVariant?[parameters.Length];
            for (int i = 0; i < values.Length; i++)
            {
                values[i] = parameters[i];
            }
            return values;
        }

        /// <summary>
        /// A union (II-11 §15; qualified.md SQL-UNION-01..04, PAR-ORDER, SQL-EQ representative): each arm is opened as a
        /// snapshot with the statement's parameter values and read in its own order, each value converted to its output
        /// column's type into a union row. The operators apply left to right: UNION ALL appends the arm's rows, UNION then
        /// keeps one of each set of rows equal under the relational order in every column, the first in that order, and
        /// lists them ascending (r-sql-1/union-mixed-tokens: A UNION B UNION ALL C keeps C's duplicate). A value an arm
        /// fails to read fails the open of a statement whose operators are all UNION (r-sql-1/union-error-order, 3464); with
        /// UNION ALL the row raises at MoveNext and then reads Null, which is named here. The order of an arm whose own
        /// order is not identified reaches the output only through UNION ALL, as a run.
        /// </summary>
        private List<ResultRow>? Union(out SqlFailure? failure)
        {
            failure = null;
            if (plan.Order.Count > 0 && plan.ColumnList.Any(static c => c.Union.RawBytesSource != VarType.Empty))
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.UnionType", "ORDER BY on a Null-first distinct UNION over a non-text type is not recorded");
                return null;
            }
            List<BoundSelect> arms = plan.Arms!;
            int width = plan.ColumnList.Count;
            _slotWidth = width;
            // evidence/r-q83-ready-gate/sql-union-dup-name-null-text-and-yesno-null-accdb (7fd8c95899.a1 calls 38-42):
            // single-column ordered (ASC) distinct UNION over Yes/No + Null keeps Null distinct from False through
            // dedup and ORDER BY (Null < True (-1) < False (0)), then projects surviving Null cells as VT_BOOL 0 (False).
            // Unrecorded ordered Yes/No + Null shapes (multi-column, DESC, expression ORDER BY, TOP) stay refused;
            // unordered distinct UNION (r-q-expr-sql/union-null-first rs17 calls 262-270) keeps eager Null->False.
            bool hasNullToFalse = plan.ColumnList.Any(static c => c.Union.NullToFalse);
            bool deferNullToFalse = false;
            if (hasNullToFalse && plan.Order.Count > 0)
            {
                bool recordedOrderedShape = width == 1
                    && plan.Order.Count == 1
                    && !plan.Order[0].Descending
                    && plan.Order[0].Program.BareSlot == 0
                    && plan.Top is null;
                if (!recordedOrderedShape)
                {
                    failure = SqlFailure.Open(
                        SqlPhase.Open,
                        "NotModelled.UnionType",
                        "ordered distinct UNION over Yes/No + Null other than single-column ascending ORDER BY is not recorded (only single-column ORDER BY 1 ASC is recorded in evidence/r-q83-ready-gate/sql-union-dup-name-null-text-and-yesno-null-accdb)");
                    return null;
                }
                deferNullToFalse = true;
            }
            NativeVariant?[] values = CopyNullableParameters();
            var current = new List<int>();
            var unordered = new List<(int Start, int Count)>();
            for (int a = 0; a < arms.Count; a++)
            {
                if (derivedRowLimit is int armLimit && current.Count >= armLimit)
                {
                    break;
                }
                SelectCursor? cursor = OpenCore(arms[a], database, ResultKind.Snapshot, values, observableColumns: null, out failure, executionOptions: executionOptions, isDerivedTable: isDerivedTable, skipDeletedRows: skipDeletedRows, trackUnordered: true, isUnionArm: true, cancellationToken: cancellationToken);
                if (cursor is null)
                {
                    return null;
                }
                int start = current.Count;
                bool armUnordered = false;
                using (cursor)
                {
                    cursor.MoveFirst();
                    while (!cursor.Eof)
                    {
                        if (derivedRowLimit is int rowLimit && current.Count >= rowLimit)
                        {
                            break;
                        }
                        if (cursor.FetchFailure is { } fetch)
                        {
                            failure = fetch;
                            return null;
                        }
                        int row = _slots.Count / width;
                        int slotsBefore = _slots.Count;
                        bool rowDeleted = false;
                        for (int c = 0; c < width; c++)
                        {
                            if (!cursor.Read(c, out NativeVariant value, out SqlFailure? read, anyOrder: true, out bool rowUnordered))
                            {
                                if (skipDeletedRows && read is { IsNotModelled: false, Number: 3167 })
                                {
                                    rowDeleted = true;
                                    break;
                                }
                                if (!read!.IsNotModelled
                                    && read.Number == AceError.TypeMismatch
                                    && kind == ResultKind.Snapshot
                                    && observableColumns is null
                                    && !isDerivedTable
                                    && !isSubquery
                                    && plan.ArmAll.All(static all => all)
                                    && plan.Order.Count == 0
                                    && width == 1
                                    && current.Count > 0)
                                {
                                    // r-sql-1/union-error-order (706a77244a.a1 ue2 #16..#24, ue3 #26..#34):
                                    // a top-level pure UNION ALL (no ORDER BY) opens when a non-first row fails evaluation;
                                    // MoveNext into that row raises ACE 3071 (DAO.Recordset), then Value reads Null.
                                    // Derived-table / subquery UNION ALL keeps NotModelled.UnionAllRowFailure when a failing
                                    // row is actually reached (outer non-percent TOP N stops before unreached late arms via derivedRowLimit).
                                    _unionRowMoveFailures ??= [];
                                    _unionRowMoveFailures[current.Count] = SqlFailure.Ace(SqlPhase.Fetch, AceError.ExpressionTooComplex, AceError.Describe(AceError.ExpressionTooComplex));
                                    _slots.Add(new NativeVariant { Vt = (ushort)VarType.Null });
                                    continue;
                                }
                                if (!read.IsNotModelled
                                    && read.Number == AceError.TypeMismatch
                                    && kind == ResultKind.Snapshot
                                    && observableColumns is null
                                    && !isDerivedTable
                                    && !isSubquery
                                    && plan.ArmAll.All(static all => all)
                                    && plan.Order.Count > 0
                                    && width == 1)
                                {
                                    // r-par-1/err-union-bad-late-arm (#71): top-level UNION ALL with ORDER BY materializes
                                    // all arms eagerly at OpenRecordset and surfaces ACE 3464 ("Data type mismatch in criteria expression.").
                                    failure = read with { Phase = SqlPhase.Open };
                                    return null;
                                }
                                // Mixed UNION / UNION ALL failing arms have no retained oracle record (evidence/r-sql-1/union-error-order
                                // and evidence/r-par-1/err-union-bad-late-arm cover pure UNION and pure UNION ALL only), so any
                                // statement containing UNION ALL outside those recorded shapes stays refused as NotModelled.UnionAllRowFailure.
                                failure = read.IsNotModelled ? read with { Phase = SqlPhase.Open }
                                    : plan.ArmAll.Any(all => all) ? SqlFailure.Open(SqlPhase.Open, "NotModelled.UnionAllRowFailure", $"a failing value in a UNION ALL arm ({read}): ACE raises 3071 at MoveNext and reads Null")
                                    : read with { Phase = SqlPhase.Open };
                                return null;
                            }
                            armUnordered |= rowUnordered;
                            if (ToUnion(value, plan.ColumnList[c].Union, out NativeVariant converted, deferNullToFalse) is { } conversion)
                            {
                                failure = conversion;
                                return null;
                            }
                            _slots.Add(converted);
                        }
                        if (rowDeleted)
                        {
                            while (_slots.Count > slotsBefore)
                            {
                                int at = _slots.Count - 1;
                                NativeVariant tmp = _slots[at];
                                SelectValues.Clear(ref tmp);
                                _slots.RemoveAt(at);
                            }
                            cursor.MoveNext();
                            continue;
                        }
                        current.Add(row);
                        if (derivedRowLimit is int postLimit && current.Count >= postLimit)
                        {
                            break;
                        }
                        cursor.MoveNext();
                    }
                    if (cursor.FetchFailure is { } last)
                    {
                        failure = last;
                        return null;
                    }
                }
                if (armUnordered && current.Count - start > 1)
                {
                    unordered.Add((start, current.Count - start));
                }
                if (a > 0 && !plan.ArmAll[a - 1])
                {
                    for (int c = 0; c < width; c++)
                    {
                        if (plan.ColumnList[c].Union.DaoType == 12)
                        {
                            // r-sql-1/union-types & union-types-mdb (319d8d2279.a1 & 63df53cfcd.a1 ut6 #56-60, row 11 = 255 'p's):
                            // distinct UNION over a Memo column truncates values to their first 255 UTF-16 code units before deduplicating.
                            TruncateUnionMemoColumn(current, width, c);
                        }
                    }
                    current = Distinct(current, width, out failure);
                    if (failure is not null)
                    {
                        return null;
                    }
                    unordered.Clear();
                }
            }
            for (int c = 0; c < width; c++)
            {
                VarType rawSrc = plan.ColumnList[c].Union.RawBytesSource;
                if (rawSrc != VarType.Empty)
                {
                    if (ConvertUnionColumnToRawBytesText(current, width, c, rawSrc) is { } rawFail)
                    {
                        failure = rawFail;
                        return null;
                    }
                }
            }
            foreach ((int start, int count) in unordered)
            {
                _runs.Add((start, count, "the row order of a union arm is not identified"));
            }
            List<ResultRow> rows = [.. current.Select((g, i) => new ResultRow(default, g, i))];
            if (plan.Order.Count > 0)
            {
                _runs.Clear();
                List<ResultRow>? sorted = Sorted(rows, out failure);
                if (sorted is null)
                {
                    return null;
                }
                CoerceDeferredUnionNullToFalse(sorted, width);
                return sorted;
            }
            return rows;
        }

        private void TruncateUnionMemoColumn(List<int> rows, int width, int column)
        {
            for (int i = 0; i < rows.Count; i++)
            {
                int slotIdx = (rows[i] * width) + column;
                NativeVariant v = _slots[slotIdx];
                if (v.Vt == (ushort)VarType.Bstr && Bstrs.Chars(v.Pointer).Length > 255)
                {
                    nint truncated = Bstrs.FromUnits(255, v.Pointer, static (dest, src) => Bstrs.Chars(src)[..255].CopyTo(dest));
                    SelectValues.Clear(ref v);
                    _slots[slotIdx] = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = truncated };
                }
            }
        }

        private SqlFailure? ConvertUnionColumnToRawBytesText(List<int> rows, int width, int column, VarType rawSource)
        {
            int nonNullCount = 0;
            bool hasNegative = false;
            for (int i = 0; i < rows.Count; i++)
            {
                NativeVariant v = _slots[(rows[i] * width) + column];
                if (v.Vt == (ushort)VarType.Null)
                {
                    continue;
                }
                nonNullCount++;
                if ((rawSource == VarType.I4 && (int)v.Int64 < 0)
                    || (rawSource == VarType.Currency && v.Int64 < 0))
                {
                    hasNegative = true;
                }
            }
            if (nonNullCount >= 2 && (hasNegative || rawSource is VarType.R8 or VarType.Date || (rawSource == VarType.Bool && width > 1)))
            {
                return SqlFailure.Open(
                    SqlPhase.Open,
                    "NotModelled.UnionType",
                    $"a Null first arm of a distinct UNION over {rawSource} with multiple {(hasNegative ? "including negative " : "")}values: order is not recorded");
            }
            for (int i = 0; i < rows.Count; i++)
            {
                int slotIdx = (rows[i] * width) + column;
                NativeVariant v = _slots[slotIdx];
                if (v.Vt == (ushort)VarType.Null)
                {
                    continue;
                }
                nint bstr = rawSource switch
                {
                    VarType.Bool => Bstrs.FromUnits(0, 0, static (_, _) => { }),
                    VarType.I4 => Bstrs.FromUnits(2, (uint)(int)v.Int64, static (dest, bits) =>
                    {
                        dest[0] = (char)(bits & 0xFFFF);
                        dest[1] = (char)((bits >> 16) & 0xFFFF);
                    }),
                    VarType.Currency or VarType.R8 or VarType.Date => Bstrs.FromUnits(4, (ulong)v.Int64, static (dest, bits) =>
                    {
                        dest[0] = (char)(bits & 0xFFFF);
                        dest[1] = (char)((bits >> 16) & 0xFFFF);
                        dest[2] = (char)((bits >> 32) & 0xFFFF);
                        dest[3] = (char)((bits >> 48) & 0xFFFF);
                    }),
                    _ => 0,
                };
                SelectValues.Clear(ref v);
                _slots[slotIdx] = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstr };
            }
            return null;
        }

        /// <summary>
        /// Union rows without duplicates, ascending, using ACE 16's in-memory quicksort (keeping the last row of each
        /// equal-key run in ascending order, which equals first-seen for &lt;= 15 input rows and ACE 16's exact quicksort
        /// representative for &gt;= 16 input rows; SQL-EQ,
        /// <c>evidence/r-q78-dao-inproc-ready-gate/distinct-ae-spelling-threshold</c>,
        /// <c>evidence/r-def-expr-sql/str-group-distinct-order-union</c>, <c>evidence/r-sql-1/union-types</c>).
        /// </summary>
        private List<int> Distinct(List<int> rows, int width, out SqlFailure? failure)
        {
            failure = null;
            if (width > 0 && ShouldSpillForEstimatedBytes((long)rows.Count * width * 32L))
            {
                return SpilledUnionDistinct(rows, width, out failure);
            }
            if (rows.Count == 0)
            {
                return rows;
            }
            int[] order = new int[rows.Count];
            for (int i = 0; i < order.Length; i++)
            {
                order[i] = i;
            }
            bool refused = false;
            ApplyAceQuicksort(
                order,
                (int x, int y, ref bool r) =>
                {
                    int c = CompareTuple(_slots, rows[x] * width, rows[y] * width, width, out bool cr);
                    r |= cr;
                    return c;
                },
                ref refused);
            if (refused)
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.MixedOrderTypes", "UNION over values the relational order does not rank");
                return rows;
            }
            var kept = new List<int>();
            for (int start = 0; start < order.Length;)
            {
                int end = start + 1;
                int firstRow = rows[order[start]];
                while (end < order.Length && CompareTuple(_slots, firstRow * width, rows[order[end]] * width, width, out _) == 0)
                {
                    end++;
                }
                kept.Add(rows[order[end - 1]]);
                start = end;
            }
            return kept;
        }

        private List<int> SpilledUnionDistinct(List<int> rows, int width, out SqlFailure? failure)
        {
            failure = null;
            var comparer = new SqlKeyComparer(Collation, BuildResultColumnKeySpecs(width));
            using var distinct = new SpillableHashDistinct(
                comparer,
                keyCount: width,
                payloadCount: 1,
                GetSpillBudget(),
                executionOptions!.TempStore,
                executionOptions,
                cancellation: cancellationToken);

            var keyRow = new NativeVariant[width];
            var payload = new NativeVariant[1];
            for (int i = 0; i < rows.Count; i++)
            {
                int rowIndex = rows[i];
                int slotBase = rowIndex * width;
                for (int c = 0; c < width; c++)
                {
                    keyRow[c] = _slots[slotBase + c];
                }
                payload[0] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)rowIndex };
                if (!distinct.TryInsert(keyRow, payload, orderToken: i, provenanceHandle: (uint)rowIndex, out _, out failure))
                {
                    return rows;
                }
            }

            if (!distinct.TryDrainAscending(out HashDrainCursor? cursor, out failure))
            {
                return rows;
            }
            using (cursor!)
            {
                var kept = new List<int>();
                while (cursor.TryNext(out SortSpillRecord rec, out failure))
                {
                    kept.Add((int)rec.PayloadCells[0].Int64);
                    rec.Dispose();
                }
                if (failure is not null)
                {
                    return rows;
                }
                return kept;
            }
        }

        /// <summary>
        /// An arm's value converted to its union column's type (UnionTypes): Null stays Null; a value of the type is
        /// copied; Yes/No widens through Integer.
        /// </summary>
        private void CoerceDeferredUnionNullToFalse(List<ResultRow> rows, int width)
        {
            for (int c = 0; c < width; c++)
            {
                if (!plan.ColumnList[c].Union.NullToFalse)
                {
                    continue;
                }
                for (int i = 0; i < rows.Count; i++)
                {
                    int slotIdx = (rows[i].Group * width) + c;
                    if (_slots[slotIdx].Vt == (ushort)VarType.Null)
                    {
                        _slots[slotIdx] = new NativeVariant { Vt = (ushort)VarType.Bool, Int64 = 0 };
                    }
                }
            }
        }

        private SqlFailure? ToUnion(in NativeVariant value, UnionConversion to, out NativeVariant result, bool deferNullToFalse = false)
        {
            result = default;
            VarType vt = (VarType)value.Vt;
            if (vt == VarType.Null)
            {
                result = to.NullToFalse && !deferNullToFalse
                    ? new NativeVariant { Vt = (ushort)VarType.Bool, Int64 = 0 }
                    : Copy(value);
                return null;
            }
            if (to.Target == VarType.Decimal)
            {
                // r-fix-expr-sql/union-types-decimal (#25, #61) & r-fix-expr-sql/eq-decimal-bigint-groups (#94):
                // DECIMAL(18,4) first + Currency converts Currency to VT_DECIMAL and rescales to scale 4 (distinct UNION
                // or derived UNION ALL) or scale 10 (top-level pure UNION ALL).
                DecimalValue dv;
                if (vt == VarType.Decimal)
                {
                    dv = OwnedVariant.ReadDecimal(value);
                }
                else if (vt == VarType.Currency)
                {
                    long rawCy = value.Int64;
                    bool neg = rawCy < 0;
                    ulong absCy = neg ? unchecked((ulong)(-rawCy)) : (ulong)rawCy;
                    dv = new DecimalValue(Scale: 4, Negative: neg, High32: 0, Low64: absCy);
                }
                else
                {
                    return SqlFailure.Open(SqlPhase.Open, "NotModelled.UnionConversion", $"a {vt} value to the union column's Decimal");
                }
                byte? targetScale = !derived && !isDerivedTable && !isSubquery && plan.ArmAll.All(static all => all)
                    ? to.TopLevelUnionAllDecimalScale ?? to.DecimalScale
                    : to.DecimalScale;
                if (targetScale is byte ts && dv.Scale != ts)
                {
                    if (!TryRescaleDecimalExact(dv, ts, out dv))
                    {
                        return SqlFailure.Open(SqlPhase.Open, "NotModelled.UnionConversion", $"rescaling Decimal(scale={dv.Scale}) to scale {ts} in UNION");
                    }
                }
                result = OwnedVariant.DecimalCell(dv);
                return null;
            }
            if (vt == to.Target)
            {
                result = Copy(value);
                return null;
            }
            if (vt == VarType.I8 && to.Target == VarType.R8)
            {
                // r-fix-expr-sql/eq-decimal-bigint-groups (#112, #130): BigInt UNION ALL Double converts VT_I8 to VT_R8.
                result = new NativeVariant { Vt = (ushort)VarType.R8, Double = (double)value.Int64 };
                return null;
            }
            NativeVariant source = value;
            NativeVariant widened = default;
            if (vt == VarType.Bool && to.Target != VarType.Bool)
            {
                if (!SqlParameters.Convert(value, ScalarOperation.CInt, plan.Context, out widened))
                {
                    return SqlFailure.Open(SqlPhase.Open, "NotModelled.UnionConversion", "a Yes/No value to Integer");
                }
                source = widened;
            }
            ScalarOperation op = to.Target switch
            {
                VarType.UI1 => ScalarOperation.CByte,
                VarType.I2 => ScalarOperation.CInt,
                VarType.I4 => ScalarOperation.CLng,
                VarType.Currency => ScalarOperation.CCur,
                VarType.R4 => ScalarOperation.CSng,
                VarType.R8 => ScalarOperation.CDbl,
                VarType.Date => ScalarOperation.CDate,
                _ => ScalarOperation.CStr,
            };
            bool ok = (VarType)source.Vt == to.Target ? (result = Copy(source)).Vt != 0 : SqlParameters.Convert(source, op, plan.Context, out result);
            SelectValues.Clear(ref widened);
            return ok ? null : SqlFailure.Open(SqlPhase.Open, "NotModelled.UnionConversion", $"a {vt} value to the union column's {to.Target}");
        }

        private static bool TryRescaleDecimalExact(DecimalValue dv, byte targetScale, out DecimalValue rescaled)
        {
            rescaled = dv;
            UInt128 mag = ((UInt128)dv.High32 << 64) | dv.Low64;
            UInt128 max96 = ((UInt128)uint.MaxValue << 64) | ulong.MaxValue;
            if (dv.Scale < targetScale)
            {
                for (int s = dv.Scale; s < targetScale; s++)
                {
                    if (mag > max96 / 10)
                    {
                        return false;
                    }
                    mag *= 10;
                }
            }
            else if (dv.Scale > targetScale)
            {
                for (int s = dv.Scale; s > targetScale; s--)
                {
                    if (mag % 10 != 0)
                    {
                        return false;
                    }
                    mag /= 10;
                }
            }
            rescaled = new DecimalValue(targetScale, dv.Negative, (uint)(mag >> 64), (ulong)mag);
            return true;
        }

        /// <summary>
        /// Evaluate the ORDER BY keys of every row, then sort by the keys and their directions. Rows of equal keys (case
        /// variants and Nulls included) follow qualified.md R-SORT-3 / PAR-ORDER tie order: indexed dynasets follow
        /// <see cref="DynasetTieSign"/>; non-derived Snapshot, ForwardOnly, and TOP+Dynaset sorts reverse ties for
        /// &lt;= 15 rows and use ACE 16's in-memory Hoare quicksort + final insertion-sort pass
        /// (<see cref="ApplyAceQuicksort"/>) for &gt;= 16 rows. Where no rule decides (Memo distinct-key ties, grouped
        /// &gt;= 16 distinct-key ties, joined/union/unordered-derived ties, spilled external merge sort distinct-key ties,
        /// derived &gt; 9 dynasets, or non-TOP unindexed &gt;= 16 distinct-key dynasets), tied rows that differ in a
        /// projected value are named; tied rows identical in every column cannot show their order.
        /// </summary>
        private List<ResultRow>? Sorted(List<ResultRow> rows, out SqlFailure? failure)
        {
            failure = null;
            _spilledTopAlreadyCut = false;
            _spilledAllOrderKeysEqual = false;
            if (ShouldSpillForEstimatedBytes((long)rows.Count * Math.Max(1, plan.Order.Count) * 48L))
            {
                return SpilledSorted(rows, out failure);
            }
            int k = plan.Order.Count;
            ClearSlots(_keys);
            Dictionary<int, NativeVariant[]>? sortRawKeyCache = null;
            Dictionary<int, bool[]>? sortRawKeyIsDt2 = null;
            Dictionary<int, bool[]>? sortRowPopulated = null;
            Dictionary<int, NativeVariant[]>? sortProjectedCache = null;
            Dictionary<int, bool[]>? sortProjectedValid = null;
            for (int j = 0; j < k; j++)
            {
                int oc = plan.Order[j].OutputColumnIndex;
                if (oc >= 0
                    && oc < plan.ColumnList.Count
                    && _constants[oc].Vt == (ushort)VarType.Empty
                    && _reads[oc] is null
                    && IsVolatileOrExternalColumn(plan.ColumnList[oc]))
                {
                    sortRawKeyCache ??= [];
                    sortRawKeyIsDt2 ??= [];
                    sortRowPopulated ??= [];
                    sortProjectedCache ??= [];
                    sortProjectedValid ??= [];
                    if (!sortRawKeyCache.ContainsKey(oc))
                    {
                        sortRawKeyCache[oc] = new NativeVariant[rows.Count];
                        sortRawKeyIsDt2[oc] = new bool[rows.Count];
                        sortRowPopulated[oc] = new bool[rows.Count];
                        sortProjectedCache[oc] = new NativeVariant[rows.Count];
                        sortProjectedValid[oc] = new bool[rows.Count];
                    }
                }
            }
            for (int r = 0; r < rows.Count; r++)
            {
                ResultRow row = rows[r];
                Stand(row);
                for (int j = 0; j < k; j++)
                {
                    OrderKey key = plan.Order[j];
                    int oc = key.OutputColumnIndex;
                    NativeVariant kv;
                    bool kvIsDt2 = false;
                    if (oc >= 0 && oc < _constants.Length && _constants[oc].Vt != (ushort)VarType.Empty)
                    {
                        kv = _constants[oc];
                    }
                    else if (oc >= 0 && sortRawKeyCache is not null && sortRawKeyCache.TryGetValue(oc, out NativeVariant[]? rawArr))
                    {
                        bool[] popArr = sortRowPopulated![oc];
                        bool[] dt2Arr = sortRawKeyIsDt2![oc];
                        if (!popArr[r])
                        {
                            ResultColumn col = plan.ColumnList[oc];
                            if (!TryEvaluateColumn(col, this, plan.Context, SqlPhase.Open, plan.Source, out NativeVariant rawColVal, out _, out bool rawColDt2, out failure))
                            {
                                ClearSortCaches(sortRawKeyCache, sortProjectedCache);
                                return null;
                            }
                            rawArr[r] = Copy(rawColVal);
                            dt2Arr[r] = rawColDt2;
                            popArr[r] = true;
                            if (TryProjectSortedColumnValue(col, oc, rawColVal, rawColDt2, out NativeVariant projected))
                            {
                                sortProjectedCache![oc][r] = projected;
                                sortProjectedValid![oc][r] = true;
                            }
                        }
                        kv = rawArr[r];
                        kvIsDt2 = dt2Arr[r];
                    }
                    else
                    {
                        if (!key.Program.Evaluate(this))
                        {
                            ClearSortCaches(sortRawKeyCache, sortProjectedCache);
                            failure = At(key.Program.LastFailure!);
                            return null;
                        }
                        kv = key.Program.Value;
                        kvIsDt2 = key.Program.ValueIsExtendedDateTime;
                    }
                    if (kvIsDt2 && !key.CoerceToText
                        && ((oc >= 0 && oc < plan.ColumnList.Count && plan.ColumnList[oc].IsDomainFunctionCall)
                            || key.Program.UsesDomainFunctions))
                    {
                        ClearSortCaches(sortRawKeyCache, sortProjectedCache);
                        failure = SqlFailure.Open(
                            SqlPhase.Open,
                            "NotModelled.ExtendedDateTimeProjection",
                            "ORDER BY over a DATETIME2 domain-function expression is not recorded");
                        return null;
                    }
                    if (key.CoerceToText && kv.Vt is not (ushort)VarType.Null and not (ushort)VarType.Empty && (kvIsDt2 || kv.Vt != (ushort)VarType.Bstr))
                    {
                        if (!TryProjectValue(kv, 10, plan.Context, SqlPhase.Open, out NativeVariant asText, out failure, kvIsDt2))
                        {
                            ClearSortCaches(sortRawKeyCache, sortProjectedCache);
                            failure ??= SqlFailure.Open(SqlPhase.Open, "NotModelled.MixedOrderTypes", "ORDER BY text coercion failed");
                            return null;
                        }
                        _keys.Add(asText);
                    }
                    else
                    {
                        _keys.Add(Copy(kv));
                    }
                }
            }
            int rowCount = rows.Count;
            if (k == 1 && plan.Top is null && sortRawKeyCache is null && rowCount > 0)
            {
                OrderKey ord0 = plan.Order[0];
                if (!ord0.IsGuid && ord0.Program.BareField?.Column.TypeCode != NativeTypes.Guid && !ord0.MemoPrefix)
                {
                    bool strictlyOrderedInt32 = _keys[0].Vt == (ushort)VarType.I4;
                    if (strictlyOrderedInt32)
                    {
                        int prev = (int)_keys[0].Int64;
                        bool desc = ord0.Descending;
                        for (int r = 1; r < rowCount; r++)
                        {
                            NativeVariant kv = _keys[r];
                            if (kv.Vt != (ushort)VarType.I4)
                            {
                                strictlyOrderedInt32 = false;
                                break;
                            }
                            int cur = (int)kv.Int64;
                            if (desc ? cur >= prev : cur <= prev)
                            {
                                strictlyOrderedInt32 = false;
                                break;
                            }
                            prev = cur;
                        }
                    }
                    if (strictlyOrderedInt32)
                    {
                        if (rows.Capacity > Math.Max(64, rowCount * 2))
                        {
                            rows.TrimExcess();
                        }
                        ClearSortedColumnCache();
                        _ordered = null;
                        return rows;
                    }
                }
            }
            int[] order = new int[rowCount];
            for (int i = 0; i < rowCount; i++)
            {
                order[i] = i;
            }
            bool refused = false;
            TryBuildCompositeOrderKeys(rowCount, k);
            (int ties, TieDisposition disposition, string? tieOpen) = TieRule(rowCount);
            if (disposition != TieDisposition.StorageOrder)
            {
                if (disposition == TieDisposition.AceQuicksortOrRefuse && tieOpen is null)
                {
                    ApplyAceQuicksort(order, (int x, int y, ref bool r) => CompareKeys(x, y, k, ref r), ref refused);
                    if (refused)
                    {
                        ClearSortCaches(sortRawKeyCache, sortProjectedCache);
                        _compositeSlab = null;
                        _compositeOffsets = null;
                        failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.MixedOrderTypes", "ORDER BY over values of types the relational order does not rank against each other (text and number, Decimal)");
                        return null;
                    }
                    SaveSortedColumnCache(order, sortRawKeyCache, sortProjectedCache, sortProjectedValid);
                    _ordered = order;
                    return ReorderRows(rows, order);
                }
                bool allEqual = AreAllOrderKeysEqual(rowCount, k, ref refused);
                if (refused)
                {
                    ClearSortCaches(sortRawKeyCache, sortProjectedCache);
                    _compositeSlab = null;
                    _compositeOffsets = null;
                    failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.MixedOrderTypes", "ORDER BY over values of types the relational order does not rank against each other (text and number, Decimal)");
                    return null;
                }
                if (disposition == TieDisposition.MemoPreserveAllEqualOrRefuse)
                {
                    if (allEqual)
                    {
                        // evidence/r-q64-ready-gate/roworder-multikey-ties-and-derived-accdb (0a884ddbeb.a1):
                        // TMemo18 (18 rows sharing a 255-char prefix) preserves insertion/PK order (+1) for ASC and DESC.
                        SaveSortedColumnCache(order, sortRawKeyCache, sortProjectedCache, sortProjectedValid);
                        _ordered = order;
                        return ReorderRows(rows, order);
                    }
                    tieOpen = "the order of tied rows under a Memo ORDER BY key is not recorded";
                }
                else if (disposition == TieDisposition.AceQuicksortOrRefuse)
                {
                    if (allEqual)
                    {
                        ApplyAceQuicksort(order, static (int _, int _, ref bool _) => 0, ref refused);
                        SaveSortedColumnCache(order, sortRawKeyCache, sortProjectedCache, sortProjectedValid);
                        _ordered = order;
                        return ReorderRows(rows, order);
                    }
                }
            }
            Array.Sort(order, (x, y) =>
            {
                int c = CompareKeys(x, y, k, ref refused);
                return c != 0 ? c : ties * x.CompareTo(y);
            });
            if (refused)
            {
                ClearSortCaches(sortRawKeyCache, sortProjectedCache);
                _compositeSlab = null;
                _compositeOffsets = null;
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.MixedOrderTypes", "ORDER BY over values of types the relational order does not rank against each other (text and number, Decimal)");
                return null;
            }
            SaveSortedColumnCache(order, sortRawKeyCache, sortProjectedCache, sortProjectedValid);
            _ordered = order;
            List<ResultRow> sorted = ReorderRows(rows, order);
            if (tieOpen is not null)
            {
                Runs(order, k, $"{tieOpen} (qualified.md R-SORT-3 tie order)");
            }
            return sorted;
        }

        private static List<ResultRow> ReorderRows(List<ResultRow> rows, int[] order)
        {
            var sorted = new List<ResultRow>(order.Length);
            for (int i = 0; i < order.Length; i++)
            {
                sorted.Add(rows[order[i]]);
            }
            return sorted;
        }

        private List<ResultRow>? SpilledSorted(List<ResultRow> rows, out SqlFailure? failure)
        {
            failure = null;
            if (rows.Count == 0)
            {
                return rows;
            }

            int k = plan.Order.Count;
            var keySpecs = new SqlKeyColumnSpec[k];
            for (int j = 0; j < k; j++)
            {
                OrderKey ord = plan.Order[j];
                byte? bareType = ord.Program.BareField?.Column is { } bc ? BoundSelect.EffectiveType(bc) : null;
                bool isGuid = ord.IsGuid || bareType == NativeTypes.Guid;
                bool useIndexedPrefix = ord.MemoPrefix || bareType is NativeTypes.Text or NativeTypes.Memo;
                keySpecs[j] = new SqlKeyColumnSpec(ord.Descending, ord.MemoPrefix, isGuid, bareType, useIndexedPrefix);
            }

            var comparer = new SqlKeyComparer(Collation, keySpecs, useCompositeIndexKeys: Collation is DatabaseCollation);
            bool compositeActive = comparer.UseCompositeIndexKeys;
            VarType[] seenTypes = new VarType[k];
            (int ties, TieDisposition disposition, string? tieOpen) = TieRule(rows.Count);
            int sortTieSign = disposition == TieDisposition.StorageOrder ? ties : 1;

            if (plan.Top is { Percent: false } topClause
                && Count(topClause, rows.Count) is long topK
                && topK > 0
                && topK <= int.MaxValue
                && topK * 2L < rows.Count
                && disposition != TieDisposition.MemoPreserveAllEqualOrRefuse
                && !MayNeedCompositeLength510Key(keySpecs)
                && !HasVolatileOrderKey())
            {
                return SpilledTopNHeap(rows, (int)topK, keySpecs, sortTieSign, disposition, tieOpen, out failure);
            }

            ExternalMergeSort sorter = new(
                comparer,
                keyCount: k,
                payloadCount: 4,
                GetSpillBudget(),
                executionOptions!.TempStore,
                executionOptions,
                tieSign: sortTieSign,
                cancellation: cancellationToken);

            var keyRow = new NativeVariant[k];
            var payloadRow = new NativeVariant[4];
            NativeVariant[]? firstKeyRow = null;
            bool allEqualToFirst = true;
            int preFallbackSpilledRuns = 0;
            int preFallbackMergePasses = 0;
            Dictionary<int, NativeVariant[]>? sortRawKeyCache = null;
            Dictionary<int, bool[]>? sortRawKeyIsDt2 = null;
            Dictionary<int, bool[]>? sortRowPopulated = null;
            Dictionary<int, NativeVariant[]>? sortProjectedCache = null;
            Dictionary<int, bool[]>? sortProjectedValid = null;
            for (int j = 0; j < k; j++)
            {
                int oc = plan.Order[j].OutputColumnIndex;
                if (oc >= 0
                    && oc < plan.ColumnList.Count
                    && _constants[oc].Vt == (ushort)VarType.Empty
                    && _reads[oc] is null
                    && IsVolatileOrExternalColumn(plan.ColumnList[oc]))
                {
                    sortRawKeyCache ??= [];
                    sortRawKeyIsDt2 ??= [];
                    sortRowPopulated ??= [];
                    sortProjectedCache ??= [];
                    sortProjectedValid ??= [];
                    if (!sortRawKeyCache.ContainsKey(oc))
                    {
                        sortRawKeyCache[oc] = new NativeVariant[rows.Count];
                        sortRawKeyIsDt2[oc] = new bool[rows.Count];
                        sortRowPopulated[oc] = new bool[rows.Count];
                        sortProjectedCache[oc] = new NativeVariant[rows.Count];
                        sortProjectedValid[oc] = new bool[rows.Count];
                    }
                }
            }

            try
            {
                for (int i = 0; i < rows.Count; i++)
                {
                    ResultRow row = rows[i];
                    Stand(row);
                    for (int j = 0; j < k; j++)
                    {
                        OrderKey key = plan.Order[j];
                        int oc = key.OutputColumnIndex;
                        int reusedPrior = -1;
                        if (oc >= 0)
                        {
                            for (int prev = 0; prev < j; prev++)
                            {
                                if (plan.Order[prev].OutputColumnIndex == oc && plan.Order[prev].CoerceToText == key.CoerceToText)
                                {
                                    reusedPrior = prev;
                                    break;
                                }
                            }
                        }
                        if (reusedPrior >= 0)
                        {
                            keyRow[j] = Copy(keyRow[reusedPrior]);
                            continue;
                        }
                        NativeVariant kv;
                        bool kvIsDt2 = false;
                        if (oc >= 0 && oc < _constants.Length && _constants[oc].Vt != (ushort)VarType.Empty)
                        {
                            kv = _constants[oc];
                        }
                        else if (oc >= 0 && sortRawKeyCache is not null && sortRawKeyCache.TryGetValue(oc, out NativeVariant[]? rawArr))
                        {
                            bool[] popArr = sortRowPopulated![oc];
                            bool[] dt2Arr = sortRawKeyIsDt2![oc];
                            if (!popArr[i])
                            {
                                ResultColumn col = plan.ColumnList[oc];
                                if (!TryEvaluateColumn(col, this, plan.Context, SqlPhase.Open, plan.Source, out NativeVariant rawColVal, out _, out bool rawColDt2, out failure))
                                {
                                    ClearProbe(keyRow, j);
                                    return null;
                                }
                                rawArr[i] = Copy(rawColVal);
                                dt2Arr[i] = rawColDt2;
                                popArr[i] = true;
                                if (TryProjectSortedColumnValue(col, oc, rawColVal, rawColDt2, out NativeVariant projected))
                                {
                                    sortProjectedCache![oc][i] = projected;
                                    sortProjectedValid![oc][i] = true;
                                }
                            }
                            kv = rawArr[i];
                            kvIsDt2 = dt2Arr[i];
                        }
                        else
                        {
                            if (!key.Program.Evaluate(this))
                            {
                                ClearProbe(keyRow, j);
                                failure = At(key.Program.LastFailure!);
                                return null;
                            }
                            kv = key.Program.Value;
                            kvIsDt2 = key.Program.ValueIsExtendedDateTime;
                        }
                        if (kvIsDt2 && !key.CoerceToText
                            && ((oc >= 0 && oc < plan.ColumnList.Count && plan.ColumnList[oc].IsDomainFunctionCall)
                                || key.Program.UsesDomainFunctions))
                        {
                            ClearProbe(keyRow, j);
                            failure = SqlFailure.Open(
                                SqlPhase.Open,
                                "NotModelled.ExtendedDateTimeProjection",
                                "ORDER BY over a DATETIME2 domain-function expression is not recorded");
                            return null;
                        }
                        if (key.CoerceToText && kv.Vt is not (ushort)VarType.Null and not (ushort)VarType.Empty && (kvIsDt2 || kv.Vt != (ushort)VarType.Bstr))
                        {
                            if (!TryProjectValue(kv, 10, plan.Context, SqlPhase.Open, out NativeVariant asText, out failure, kvIsDt2))
                            {
                                ClearProbe(keyRow, j);
                                failure ??= SqlFailure.Open(SqlPhase.Open, "NotModelled.MixedOrderTypes", "ORDER BY text coercion failed");
                                return null;
                            }
                            keyRow[j] = asText;
                        }
                        else
                        {
                            keyRow[j] = Copy(kv);
                        }
                    }

                    if (compositeActive && !CompositeSqlKeys.TryCheckUniformRowCompatibility(keyRow, keySpecs, Collation as DatabaseCollation, seenTypes))
                    {
                        compositeActive = false;
                        if (sorter.SpilledRunCount > 0)
                        {
                            preFallbackSpilledRuns += sorter.SpilledRunCount;
                            preFallbackMergePasses += sorter.MergePassCount;
                            long oldFrameHeadroom = sorter.MaxObservedFrameBytes;
                            SqlExecutionBudget spillBudget = GetSpillBudget();
                            var relationalComparer = new SqlKeyComparer(Collation, keySpecs, useCompositeIndexKeys: false);
                            ExternalMergeSort relationalSorter = new(
                                relationalComparer,
                                keyCount: k,
                                payloadCount: 4,
                                spillBudget,
                                executionOptions!.TempStore,
                                executionOptions,
                                tieSign: sortTieSign,
                                cancellation: cancellationToken);
                            if (!sorter.TryFinish(out SortMergeCursor? oldCursor, out failure))
                            {
                                relationalSorter.Dispose();
                                ClearProbe(keyRow, k);
                                return null;
                            }
                            using (SortMergeCursor oldActive = oldCursor!)
                            {
                                while (oldActive.TryNext(out SortSpillRecord rec, out failure))
                                {
                                    using (rec)
                                    {
                                        if (disposition != TieDisposition.StorageOrder && allEqualToFirst && firstKeyRow is not null)
                                        {
                                            if (!relationalComparer.TryAreSqlKeysEqual(firstKeyRow, rec.KeyCells, out bool eqOld, out failure))
                                            {
                                                relationalSorter.Dispose();
                                                ClearProbe(keyRow, k);
                                                return null;
                                            }
                                            if (!eqOld)
                                            {
                                                allEqualToFirst = false;
                                            }
                                        }
                                        if (!relationalSorter.TryAdd(rec.KeyCells, rec.PayloadCells, rec.OrderToken, rec.ProvenanceHandle, out failure))
                                        {
                                            relationalSorter.Dispose();
                                            ClearProbe(keyRow, k);
                                            return null;
                                        }
                                        // Release resident buffer back to shared budget if needed so oldActive.TryNext
                                        // retains headroom to resize its RunCursor frame buffer (Gate 4 M-2).
                                        if (relationalSorter.ResidentCount > 0 && spillBudget.OrdinaryRemainingBytes < oldFrameHeadroom)
                                        {
                                            if (!relationalSorter.TryFlushResidentRun(out failure))
                                            {
                                                relationalSorter.Dispose();
                                                ClearProbe(keyRow, k);
                                                return null;
                                            }
                                        }
                                    }
                                }
                                if (failure is not null)
                                {
                                    relationalSorter.Dispose();
                                    ClearProbe(keyRow, k);
                                    return null;
                                }
                            }
                            sorter.Dispose();
                            sorter = relationalSorter;
                            comparer = relationalComparer;
                        }
                        else
                        {
                            comparer.UseCompositeIndexKeys = false;
                            if (disposition != TieDisposition.StorageOrder && allEqualToFirst && firstKeyRow is not null && comparer.SawCompositeOverflow)
                            {
                                if (!sorter.TryAreAllResidentKeysEqual(firstKeyRow, out allEqualToFirst, out failure))
                                {
                                    ClearProbe(keyRow, k);
                                    return null;
                                }
                            }
                        }
                    }

                    if (disposition != TieDisposition.StorageOrder && allEqualToFirst)
                    {
                        if (firstKeyRow is null)
                        {
                            firstKeyRow = new NativeVariant[k];
                            for (int j = 0; j < k; j++)
                            {
                                firstKeyRow[j] = Copy(keyRow[j]);
                            }
                        }
                        else if (!comparer.TryAreSqlKeysEqual(firstKeyRow, keyRow, out bool eq, out failure))
                        {
                            ClearProbe(keyRow, k);
                            return null;
                        }
                        else if (!eq)
                        {
                            allEqualToFirst = false;
                        }
                    }

                    PackResultRow(row, payloadRow);
                    if (!sorter.TryAdd(keyRow, payloadRow, orderToken: i, provenanceHandle: (uint)i, out failure))
                    {
                        ClearProbe(keyRow, k);
                        return null;
                    }
                    ClearProbe(keyRow, k);
                }

                if (disposition == TieDisposition.MemoPreserveAllEqualOrRefuse)
                {
                    if (allEqualToFirst)
                    {
                        _spilledAllOrderKeysEqual = true;
                        SaveSortedColumnCache([.. Enumerable.Range(0, rows.Count)], sortRawKeyCache, sortProjectedCache, sortProjectedValid);
                        sortRawKeyCache = null;
                        sortProjectedCache = null;
                        return [.. rows];
                    }
                    tieOpen = "the order of tied rows under a Memo ORDER BY key is not recorded";
                }
                else if (disposition == TieDisposition.AceQuicksortOrRefuse)
                {
                    if (allEqualToFirst)
                    {
                        _spilledAllOrderKeysEqual = true;
                        int[] order = new int[rows.Count];
                        for (int i = 0; i < order.Length; i++)
                        {
                            order[i] = i;
                        }
                        bool unusedRefused = false;
                        ApplyAceQuicksort(order, static (int _, int _, ref bool _) => 0, ref unusedRefused);
                        SaveSortedColumnCache(order, sortRawKeyCache, sortProjectedCache, sortProjectedValid);
                        sortRawKeyCache = null;
                        sortProjectedCache = null;
                        return [.. order.Select(i => rows[i])];
                    }
                    tieOpen ??= "a spilled external merge sort of >= 16 rows with distinct ORDER BY keys uses an unrecorded tie permutation";
                }

                int spilledRunsBeforeFinish = sorter.SpilledRunCount;
                if (!sorter.TryFinish(out SortMergeCursor? cursor, out failure))
                {
                    return null;
                }

                int observedRuns = preFallbackSpilledRuns + Math.Max(spilledRunsBeforeFinish, sorter.SpilledRunCount);
                int observedMergePasses = preFallbackMergePasses + sorter.MergePassCount;
                if (observedRuns > 0 || observedMergePasses > 0)
                {
                    _executedSpill = true;
                    _spilledOperatorKind = PlanOperatorKind.Sort;
                    _spillRunPartitionCount += Math.Max(1, observedRuns);
                    _spillPeakOwnerBytes = Math.Max(_spillPeakOwnerBytes, GetSpillBudget().PeakOrdinaryUsedBytes);
                }

                if (executionOptions?.PlanTracker is { } sortTracker)
                {
                    int sortOp = executionOptions.SortOperatorId;
                    sortTracker.MarkOperatorExecuted(sortOp);
                    sortTracker.CountersFor(sortOp).RecordPeakOwnerBytes(GetSpillBudget().PeakOrdinaryUsedBytes);
                    if (observedRuns > 0 || observedMergePasses > 0)
                    {
                        sortTracker.RecordContinuation(
                            CalcDb.Sql.Specialization.PlanContinuationEventKind.RunSpilled,
                            sortOp,
                            oldSegmentId: "sort-resident",
                            newSegmentId: $"sort-spilled-runs:{Math.Max(observedRuns, 1)}",
                            cause: "ordinary memory budget triggered external merge-sort run spill",
                            acceptedSemanticFrontier: rows.Count,
                            retainedInputReceipt: $"runs={Math.Max(observedRuns, 1)},rows={rows.Count}");
                    }
                    if (observedMergePasses > 0)
                    {
                        sortTracker.RecordContinuation(
                            CalcDb.Sql.Specialization.PlanContinuationEventKind.MergeFanInSelected,
                            sortOp,
                            oldSegmentId: $"sort-spilled-runs:{Math.Max(observedRuns, 1)}",
                            newSegmentId: $"sort-merge-fanin:{executionOptions.MaxMergeFanIn}",
                            cause: $"selected bounded merge fan-in across {observedMergePasses} pass(es)",
                            acceptedSemanticFrontier: rows.Count,
                            retainedInputReceipt: $"passes={observedMergePasses},maxFanIn={executionOptions.MaxMergeFanIn}");
                    }
                }

                using SortMergeCursor activeCursor = cursor!;
                List<SortSpillRecord> drained;
                if (plan.Top is { } top && Count(top, rows.Count) is long topCount && topCount < rows.Count)
                {
                    if (!activeCursor.TryDrainTopWithTies(topCount, out drained, out failure))
                    {
                        return null;
                    }
                    _spilledTopAlreadyCut = true;
                }
                else
                {
                    drained = new List<SortSpillRecord>(rows.Count);
                    while (activeCursor.TryNext(out SortSpillRecord rec, out failure))
                    {
                        drained.Add(rec);
                    }
                    if (failure is not null)
                    {
                        for (int i = 0; i < drained.Count; i++)
                        {
                            SortSpillRecord d = drained[i];
                            d.Dispose();
                        }
                        return null;
                    }
                }

                var sorted = new List<ResultRow>(drained.Count);
                int[]? drainedOrder = sortProjectedCache is not null ? new int[drained.Count] : null;
                NativeVariant[]? prevKeys = null;
                int runStart = 0;
                int runLen = 0;
                string? runReason = tieOpen is not null ? $"{tieOpen} (qualified.md R-SORT-3 tie order)" : null;

                try
                {
                    for (int i = 0; i < drained.Count; i++)
                    {
                        SortSpillRecord rec = drained[i];
                        if (drainedOrder is not null)
                        {
                            drainedOrder[i] = (int)rec.OrderToken;
                        }
                        sorted.Add(UnpackResultRow(rec.PayloadCells, i));
                        if (runReason is not null)
                        {
                            if (prevKeys is null)
                            {
                                prevKeys = new NativeVariant[k];
                                for (int j = 0; j < k; j++)
                                {
                                    prevKeys[j] = Copy(rec.KeyCells[j]);
                                }
                                runStart = 0;
                                runLen = 1;
                            }
                            else
                            {
                                if (!comparer.TryAreSqlKeysEqual(prevKeys, rec.KeyCells, out bool sameKey, out failure))
                                {
                                    return null;
                                }
                                if (sameKey)
                                {
                                    runLen++;
                                }
                                else
                                {
                                    if (runLen > 1)
                                    {
                                        _runs.Add((runStart, runLen, runReason));
                                    }
                                    ClearProbe(prevKeys, k);
                                    for (int j = 0; j < k; j++)
                                    {
                                        prevKeys[j] = Copy(rec.KeyCells[j]);
                                    }
                                    runStart = i;
                                    runLen = 1;
                                }
                            }
                        }
                        rec.Dispose();
                        drained[i] = default;
                    }
                    if (runReason is not null && runLen > 1)
                    {
                        _runs.Add((runStart, runLen, runReason));
                    }
                }
                finally
                {
                    if (prevKeys is not null)
                    {
                        ClearProbe(prevKeys, k);
                    }
                    for (int i = 0; i < drained.Count; i++)
                    {
                        SortSpillRecord rem = drained[i];
                        rem.Dispose();
                    }
                }
                if (drainedOrder is not null)
                {
                    SaveSortedColumnCache(drainedOrder, sortRawKeyCache, sortProjectedCache, sortProjectedValid);
                    sortRawKeyCache = null;
                    sortProjectedCache = null;
                }
                return sorted;
            }
            finally
            {
                ClearSortCaches(sortRawKeyCache, sortProjectedCache);
                sorter.Dispose();
                if (firstKeyRow is not null)
                {
                    ClearProbe(firstKeyRow, k);
                }
            }
        }

        /// <summary>
        /// Multi-column sorts containing variable-length keys (Text/Memo/Binary/ExtendedDateTime) can exceed 510 bytes
        /// and trigger R-SORT-3 <c>Length510</c> CRC16 composite-key ordering; keep those on <see cref="ExternalMergeSort"/>
        /// with <c>useCompositeIndexKeys: true</c> (Gate 4 B-5).
        /// </summary>
        private static bool MayNeedCompositeLength510Key(SqlKeyColumnSpec[] keySpecs)
        {
            if (keySpecs.Length <= 1)
            {
                return false;
            }
            for (int i = 0; i < keySpecs.Length; i++)
            {
                SqlKeyColumnSpec s = keySpecs[i];
                if (s.UseIndexedPrefix
                    || s.BareNativeType is null or NativeTypes.Text or NativeTypes.Memo or NativeTypes.Binary or NativeTypes.ExtendedDateTime)
                {
                    return true;
                }
            }
            return false;
        }

        private bool HasVolatileOrderKey()
        {
            for (int j = 0; j < plan.Order.Count; j++)
            {
                int oc = plan.Order[j].OutputColumnIndex;
                if (oc >= 0
                    && oc < plan.ColumnList.Count
                    && _constants[oc].Vt == (ushort)VarType.Empty
                    && _reads[oc] is null
                    && IsVolatileOrExternalColumn(plan.ColumnList[oc]))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Executes bounded <c>TOP k ORDER BY</c> via <see cref="TopNHeapOp"/> in <c>O(N log k)</c> time and
        /// <c>O(k + cutoff_ties)</c> memory while preserving exact Access <c>WITH TIES</c> semantics and
        /// transparently spilling to <see cref="ExternalMergeSort"/> when the tie group exceeds the memory budget
        /// (Book v1.3 II-11 §§12, 18, 33, T-SQL-35, W-14 Phase 2).
        /// </summary>
        private List<ResultRow>? SpilledTopNHeap(
            List<ResultRow> rows,
            int topK,
            SqlKeyColumnSpec[] keySpecs,
            int sortTieSign,
            TieDisposition disposition,
            string? tieOpen,
            out SqlFailure? failure)
        {
            failure = null;
            int k = plan.Order.Count;
            var comparer = new SqlKeyComparer(Collation, keySpecs, useCompositeIndexKeys: false);
            SqlExecutionBudget budget = GetSpillBudget();
            using var heap = new TopNHeapOp(
                comparer,
                topK,
                budget,
                executionOptions!.TempStore,
                executionOptions,
                tieSign: sortTieSign,
                tracker: executionOptions.PlanTracker,
                operatorId: executionOptions.SortOperatorId,
                cancellation: cancellationToken);

            var keyRow = new NativeVariant[k];
            var payloadRow = new NativeVariant[4];
            NativeVariant[]? firstKeyRow = null;
            bool allEqualToFirst = true;

            try
            {
                for (int i = 0; i < rows.Count; i++)
                {
                    ResultRow row = rows[i];
                    Stand(row);
                    for (int j = 0; j < k; j++)
                    {
                        OrderKey key = plan.Order[j];
                        int oc = key.OutputColumnIndex;
                        int reusedPrior = -1;
                        if (oc >= 0)
                        {
                            for (int prev = 0; prev < j; prev++)
                            {
                                if (plan.Order[prev].OutputColumnIndex == oc && plan.Order[prev].CoerceToText == key.CoerceToText)
                                {
                                    reusedPrior = prev;
                                    break;
                                }
                            }
                        }
                        if (reusedPrior >= 0)
                        {
                            keyRow[j] = Copy(keyRow[reusedPrior]);
                            continue;
                        }
                        NativeVariant kv;
                        bool kvIsDt2 = false;
                        if (oc >= 0 && oc < _constants.Length && _constants[oc].Vt != (ushort)VarType.Empty)
                        {
                            kv = _constants[oc];
                        }
                        else
                        {
                            if (!key.Program.Evaluate(this))
                            {
                                ClearProbe(keyRow, j);
                                failure = At(key.Program.LastFailure!);
                                return null;
                            }
                            kv = key.Program.Value;
                            kvIsDt2 = key.Program.ValueIsExtendedDateTime;
                        }
                        if (kvIsDt2 && !key.CoerceToText
                            && ((oc >= 0 && oc < plan.ColumnList.Count && plan.ColumnList[oc].IsDomainFunctionCall)
                                || key.Program.UsesDomainFunctions))
                        {
                            ClearProbe(keyRow, j);
                            failure = SqlFailure.Open(
                                SqlPhase.Open,
                                "NotModelled.ExtendedDateTimeProjection",
                                "ORDER BY over a DATETIME2 domain-function expression is not recorded");
                            return null;
                        }
                        if (key.CoerceToText && kv.Vt is not (ushort)VarType.Null and not (ushort)VarType.Empty && (kvIsDt2 || kv.Vt != (ushort)VarType.Bstr))
                        {
                            if (!TryProjectValue(kv, 10, plan.Context, SqlPhase.Open, out NativeVariant asText, out failure, kvIsDt2))
                            {
                                ClearProbe(keyRow, j);
                                failure ??= SqlFailure.Open(SqlPhase.Open, "NotModelled.MixedOrderTypes", "ORDER BY text coercion failed");
                                return null;
                            }
                            keyRow[j] = asText;
                        }
                        else
                        {
                            keyRow[j] = Copy(kv);
                        }
                    }

                    if (disposition != TieDisposition.StorageOrder && allEqualToFirst)
                    {
                        if (firstKeyRow is null)
                        {
                            firstKeyRow = new NativeVariant[k];
                            for (int j = 0; j < k; j++)
                            {
                                firstKeyRow[j] = Copy(keyRow[j]);
                            }
                        }
                        else
                        {
                            if (!comparer.TryAreSqlKeysEqual(firstKeyRow, keyRow, out bool eq, out failure))
                            {
                                ClearProbe(keyRow, k);
                                return null;
                            }
                            if (!eq)
                            {
                                allEqualToFirst = false;
                            }
                        }
                    }

                    PackResultRow(row, payloadRow);
                    if (!heap.TryAdd(keyRow, payloadRow, orderToken: i, provenanceHandle: (uint)i, out failure))
                    {
                        ClearProbe(keyRow, k);
                        return null;
                    }
                    ClearProbe(keyRow, k);
                }

                if (disposition == TieDisposition.AceQuicksortOrRefuse)
                {
                    if (allEqualToFirst)
                    {
                        _spilledAllOrderKeysEqual = true;
                        int[] order = new int[rows.Count];
                        for (int i = 0; i < order.Length; i++)
                        {
                            order[i] = i;
                        }
                        bool unusedRefused = false;
                        ApplyAceQuicksort(order, static (int _, int _, ref bool _) => 0, ref unusedRefused);
                        return [.. order.Select(i => rows[i])];
                    }
                    tieOpen ??= "a spilled external merge sort of >= 16 rows with distinct ORDER BY keys uses an unrecorded tie permutation";
                }

                var sorted = new List<ResultRow>(Math.Min(rows.Count, topK + 8));
                NativeVariant[]? prevKeys = null;
                int runStart = 0;
                int runLen = 0;
                string? runReason = tieOpen is not null ? $"{tieOpen} (qualified.md R-SORT-3 tie order)" : null;

                try
                {
                    bool drainedOk = heap.TryDrain(rec =>
                    {
                        int outIdx = sorted.Count;
                        sorted.Add(UnpackResultRow(rec.PayloadCells, outIdx));
                        if (runReason is not null)
                        {
                            if (prevKeys is null)
                            {
                                prevKeys = new NativeVariant[k];
                                for (int j = 0; j < k; j++)
                                {
                                    prevKeys[j] = Copy(rec.KeyCells[j]);
                                }
                                runStart = 0;
                                runLen = 1;
                            }
                            else
                            {
                                if (!comparer.TryAreSqlKeysEqual(prevKeys, rec.KeyCells, out bool sameKey, out SqlFailure? eqFail))
                                {
                                    return eqFail;
                                }
                                if (sameKey)
                                {
                                    runLen++;
                                }
                                else
                                {
                                    if (runLen > 1)
                                    {
                                        _runs.Add((runStart, runLen, runReason));
                                    }
                                    ClearProbe(prevKeys, k);
                                    for (int j = 0; j < k; j++)
                                    {
                                        prevKeys[j] = Copy(rec.KeyCells[j]);
                                    }
                                    runStart = outIdx;
                                    runLen = 1;
                                }
                            }
                        }
                        return null;
                    }, out failure);

                    if (!drainedOk)
                    {
                        return null;
                    }
                    if (runReason is not null && runLen > 1)
                    {
                        _runs.Add((runStart, runLen, runReason));
                    }
                }
                finally
                {
                    if (prevKeys is not null)
                    {
                        ClearProbe(prevKeys, k);
                    }
                }

                if (heap.DidSpill)
                {
                    _executedSpill = true;
                    _spilledOperatorKind = PlanOperatorKind.Sort;
                    _spillRunPartitionCount += 1;
                    _spillPeakOwnerBytes = Math.Max(_spillPeakOwnerBytes, budget.PeakOrdinaryUsedBytes);
                }

                if (executionOptions.PlanTracker is { } sortTracker)
                {
                    int sortOp = executionOptions.SortOperatorId;
                    sortTracker.MarkOperatorExecuted(sortOp);
                    sortTracker.CountersFor(sortOp).RecordPeakOwnerBytes(budget.PeakOrdinaryUsedBytes);
                }

                _spilledTopAlreadyCut = true;
                return sorted;
            }
            finally
            {
                if (firstKeyRow is not null)
                {
                    ClearProbe(firstKeyRow, k);
                }
            }
        }

        private static void PackResultRow(ResultRow row, NativeVariant[] dest)
        {
            dest[0] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = row.Root.Page };
            dest[1] = new NativeVariant { Vt = (ushort)VarType.UI1, Int64 = row.Root.Row };
            dest[2] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = unchecked((uint)row.Group) };
            dest[3] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = unchecked((uint)row.Tuple) };
        }

        private static ResultRow UnpackResultRow(NativeVariant[] payload, int index) =>
            new(
                new RowId((uint)(int)payload[0].Int64, (byte)payload[1].Int64),
                (int)payload[2].Int64,
                index,
                (int)payload[3].Int64);

        private byte[]? _compositeSlab;
        private int[]? _compositeOffsets;

        /// <summary>
        /// Build ACE's 510-byte composite sort key (<see cref="IndexKeys"/> + <see cref="IndexKeys.FinishComposite"/>)
        /// for every row when each ORDER BY key has a uniform <see cref="IndexKeys"/> type, so multi-key and long-text
        /// ORDER BYs share ACE's exact digest order (<c>evidence/r-sort-3/keys-order-sql-accdb</c>,
        /// <c>evidence/r-q2-fmt-sort/collide-*</c>). Falls back to per-key <see cref="RelationalOrder"/> otherwise.
        /// </summary>
        private unsafe void TryBuildCompositeOrderKeys(int rowCount, int k)
        {
            _compositeSlab = null;
            _compositeOffsets = null;
            if (rowCount <= 1)
            {
                return;
            }
            DatabaseCollation? collation = Collation as DatabaseCollation;
            var codecs = new (byte NativeType, TextKeyExtent Extent, int MaxBytes)[k];
            int maxRowBytes = 0;
            for (int j = 0; j < k; j++)
            {
                VarType common = VarType.Empty;
                int maxUnits = 0;
                bool isGuidCol = plan.Order[j].IsGuid || plan.Order[j].Program.BareField?.Column.TypeCode == NativeTypes.Guid;
                byte? bareType = plan.Order[j].Program.BareField?.Column is { } bc ? BoundSelect.EffectiveType(bc) : null;
                TextKeyExtent textExtent = (plan.Order[j].MemoPrefix || bareType is NativeTypes.Text or NativeTypes.Memo)
                    ? TextKeyExtent.IndexedPrefix
                    : TextKeyExtent.WholeSeekArgument;

                for (int r = 0; r < rowCount; r++)
                {
                    NativeVariant kv = _keys[(r * k) + j];
                    var vt = (VarType)kv.Vt;
                    if (vt == VarType.Null)
                    {
                        continue;
                    }
                    if (common == VarType.Empty)
                    {
                        common = vt;
                    }
                    else if (common != vt)
                    {
                        return;
                    }
                    if (vt == VarType.Bstr)
                    {
                        ReadOnlySpan<char> chars = Bstrs.Chars(kv.Pointer);
                        if (isGuidCol)
                        {
                            if (chars.Length < 8 || !chars.StartsWith("{guid ", StringComparison.OrdinalIgnoreCase) || !chars.EndsWith("}") || !Guid.TryParse(chars[6..^1], out _))
                            {
                                return;
                            }
                        }
                        else
                        {
                            int u = textExtent == TextKeyExtent.IndexedPrefix ? Math.Min(chars.Length, 255) : chars.Length;
                            if (u > maxUnits)
                            {
                                maxUnits = u;
                            }
                        }
                    }
                    else if (vt == (VarType.Array | VarType.UI1))
                    {
                        if (kv.Pointer == 0 || bareType is not (NativeTypes.Binary or NativeTypes.ExtendedDateTime))
                        {
                            return;
                        }
                        (int Lower, int Count)[] shape = SafeArrays.Shape(kv.Pointer);
                        if (shape.Length != 1
                            || (bareType == NativeTypes.Binary && shape[0].Count == 0)
                            || (bareType == NativeTypes.ExtendedDateTime && shape[0].Count != 42))
                        {
                            return;
                        }
                        if (shape[0].Count > maxUnits)
                        {
                            maxUnits = shape[0].Count;
                        }
                    }
                }

                if (!TryResolveCompositeFieldCodec(common, isGuidCol, bareType, collation, maxUnits, out byte nativeType, out int fieldMaxBytes))
                {
                    return;
                }
                codecs[j] = (nativeType, textExtent, fieldMaxBytes);
                maxRowBytes += fieldMaxBytes;
            }

            byte[] scratch = ArrayPool<byte>.Shared.Rent(Math.Max(IndexKeys.MaxUnshortenedKey, maxRowBytes));
            char[]? textScratch = null;
            int initCap = (int)Math.Max(256L, Math.Min((long)rowCount * 64L, (long)rowCount * IndexKeys.MaxUnshortenedKey));
            byte[] slab = new byte[initCap];
            int[] offsets = new int[rowCount + 1];
            int slabPos = 0;
            byte[]? guidBuf = null;
            try
            {
                for (int r = 0; r < rowCount; r++)
                {
                    int pos = 0;
                    for (int j = 0; j < k; j++)
                    {
                        bool asc = !plan.Order[j].Descending;
                        NativeVariant kv = _keys[(r * k) + j];
                        (byte nt, TextKeyExtent ext, int mb) = codecs[j];
                        if (!TryWriteCompositeKeyField(scratch.AsSpan(pos), kv, nt, ext, mb, collation, asc, ref guidBuf, ref textScratch, out int written))
                        {
                            return;
                        }
                        pos += written;
                    }
                    int finalLen = IndexKeys.FinishComposite(scratch, pos);
                    if (slabPos + finalLen > slab.Length)
                    {
                        Array.Resize(ref slab, Math.Max(slab.Length * 2, slabPos + finalLen));
                    }
                    scratch.AsSpan(0, finalLen).CopyTo(slab.AsSpan(slabPos));
                    slabPos += finalLen;
                    offsets[r + 1] = slabPos;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(scratch);
                if (textScratch is not null)
                {
                    ArrayPool<char>.Shared.Return(textScratch);
                }
            }
            _compositeSlab = slab;
            _compositeOffsets = offsets;
        }

        private enum IndexedJoinCollisionKind
        {
            None,
            Match,
            UnrecordedUpperLength,
        }

        private const int RecordedJoinCollisionMatchMaxEncodedBytes = 604; // <= 200 x U+FB03 + 'x'/'y' (collide-expansion-ffi-ligature IDs 3, 4; ffi-cutoff IDs 1, 2)
        private const int RecordedJoinCollisionCeaseMaxEncodedBytes = 610; // >= 202 x U+FB03 + 'x'/'y' (ffi-join-collision-cutoff-accdb IDs 5..18; L254 766 B)
        private const int RecordedScalarSubqueryMatchMaxEncodedBytes = 512; // <= 254 x 'ß'/'æ' + 'x' (collide-expansion-sharp-s[-mdb], collide-expansion-ae-ligature, collide-expansion-decomposed-e q106)
        private const int RecordedScalarSubqueryEmptyMinEncodedBytes = 766; // >= 254 x U+FB03 + 'x' (collide-expansion-ffi-ligature q106-107)

        private RowTest TestTwoTableJoinCondition(JoinNode join, TwoTableJoin two, out SqlFailure? failure)
        {
            failure = null;
            RowTest test = join.On!.Test(this);
            if (test == RowTest.Failed)
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.OnFailure", join.On.LastFailure!.ToString());
                return RowTest.Failed;
            }
            if (test == RowTest.NoMatch)
            {
                switch (ClassifyIndexedTextPrefixJoinCollision(two))
                {
                    case IndexedJoinCollisionKind.Match:
                        return RowTest.Match;
                    case IndexedJoinCollisionKind.UnrecordedUpperLength:
                        failure = SqlFailure.Open(
                            SqlPhase.Open,
                            "NotModelled.IndexedJoinCollisionUpperLength",
                            "indexed Text join equality over colliding 605..609-byte encoded keys has no decided rule (qualified.md R-SORT-3 r-q55-cat-pct Open: (1,3) without CRC inversion vs inverted (1,4)/(2,3)/(2,4))");
                        return RowTest.Failed;
                }
            }
            return test;
        }

        /// <summary>
        /// R-SORT-3 Shortened-key collisions (qualified.md; <c>evidence/r-q2-fmt-sort/collide-*</c>,
        /// <c>evidence/r-q55-cat-pct/ffi-join-collision-cutoff-accdb</c>): on an indexed <c>INNER JOIN</c> equality
        /// <c>A.K = B.K</c> where both sides hold single-column ascending Text indexes over the same database collation,
        /// pairs whose unshortened index keys both exceed 510 bytes and share identical 508-byte
        /// <see cref="IndexKeys.RetainedPrefix"/> weights cease colliding once <c>max &gt;= 610</c>
        /// (<c>202..250 x U+FB03</c> IDs 5..18 in <c>ffi-join-collision-cutoff-accdb</c> call 101 and <c>254 x U+FB03</c>
        /// at 766 B in <c>r-q2-fmt-sort/collide-expansion-ffi-ligature</c> q98), false-match up to 604 bytes when the
        /// CRC16 trailer ties or inverts value order (<c>200 x U+FB03</c>, <c>254 x 'æ'/'ß'</c>), and keep the
        /// 605..609-byte band (<c>201 x U+FB03</c>, where call 101 matched <c>(1,3)</c> without CRC inversion while
        /// omitting inverted <c>(1,4)/(2,3)/(2,4)</c>) refused as <c>NotModelled.IndexedJoinCollisionUpperLength</c>.
        /// </summary>
        private IndexedJoinCollisionKind ClassifyIndexedTextPrefixJoinCollision(TwoTableJoin two)
        {
            if (two is not
                {
                    Form: TwoTableJoinForm.InnerEquality,
                    IsCommaJoin: false,
                    LeftIndex: { Columns: [{ Ascending: true }] },
                    RightIndex: { Columns: [{ Ascending: true }] },
                    LeftKey: { TypeCode: NativeTypes.Text } leftCol,
                    RightKey: { TypeCode: NativeTypes.Text } rightCol,
                }
                || Collation is not DatabaseCollation dbCol
                || dbCol.Sort is null)
            {
                return IndexedJoinCollisionKind.None;
            }

            // D-STRING-1 / RQ-PERF-01 (perf-text-borrowed-consumers): borrow encoded Text bytes via ReadText and decode
            // into a pooled char buffer rather than allocating two managed strings per join pair.
            TextFieldRead leftRead = readers[0]!.ReadText(leftCol);
            int leftUnits;
            string? leftFallback = null;
            if (leftRead.HasText)
            {
                leftUnits = leftRead.Shape.Units;
            }
            else if (leftRead.Result.Succeeded && leftRead.Result.Value.Kind == NativeKind.Text && leftRead.Result.Value.Text is { } lf)
            {
                leftFallback = lf;
                leftUnits = lf.Length;
            }
            else
            {
                return IndexedJoinCollisionKind.None;
            }

            char[] leftCharsBuf = ArrayPool<char>.Shared.Rent(Math.Max(1, leftUnits));
            try
            {
                if (leftFallback is not null)
                {
                    leftFallback.AsSpan().CopyTo(leftCharsBuf);
                }
                else
                {
                    leftRead.DecodeInto(leftCharsBuf.AsSpan(0, leftUnits));
                }

                TextFieldRead rightRead = readers[1]!.ReadText(rightCol);
                int rightUnits;
                string? rightFallback = null;
                if (rightRead.HasText)
                {
                    rightUnits = rightRead.Shape.Units;
                }
                else if (rightRead.Result.Succeeded && rightRead.Result.Value.Kind == NativeKind.Text && rightRead.Result.Value.Text is { } rf)
                {
                    rightFallback = rf;
                    rightUnits = rf.Length;
                }
                else
                {
                    return IndexedJoinCollisionKind.None;
                }

                char[] rightCharsBuf = ArrayPool<char>.Shared.Rent(Math.Max(1, rightUnits));
                try
                {
                    if (rightFallback is not null)
                    {
                        rightFallback.AsSpan().CopyTo(rightCharsBuf);
                    }
                    else
                    {
                        rightRead.DecodeInto(rightCharsBuf.AsSpan(0, rightUnits));
                    }

                    var codec = new FieldKeyCodec(NativeTypes.Text, dbCol.Sort);
                    int maxLeft = Math.Max(IndexKeys.MaxUnshortenedKey + 16, codec.MaxFieldBytesFor(leftUnits));
                    int maxRight = Math.Max(IndexKeys.MaxUnshortenedKey + 16, codec.MaxFieldBytesFor(rightUnits));
                    byte[] buf = ArrayPool<byte>.Shared.Rent(maxLeft + maxRight);
                    try
                    {
                        Span<byte> leftBuf = buf.AsSpan(0, maxLeft);
                        Span<byte> rightBuf = buf.AsSpan(maxLeft, maxRight);
                        if (!IndexKeys.TryWriteField(leftBuf, codec, ascending: true, KeyValue.OfText(leftCharsBuf.AsMemory(0, leftUnits)), out int leftLen, TextKeyExtent.IndexedPrefix)
                            || !IndexKeys.TryWriteField(rightBuf, codec, ascending: true, KeyValue.OfText(rightCharsBuf.AsMemory(0, rightUnits)), out int rightLen, TextKeyExtent.IndexedPrefix))
                        {
                            return IndexedJoinCollisionKind.None;
                        }
                        if (leftLen > IndexKeys.MaxUnshortenedKey
                            && rightLen > IndexKeys.MaxUnshortenedKey
                            && leftBuf[..IndexKeys.RetainedPrefix].SequenceEqual(rightBuf[..IndexKeys.RetainedPrefix]))
                        {
                            // Shortened (>510-byte) keys carry a 2-byte CRC16 trailer at [508..510].
                            // The indexed join false-matches only when that trailer ties or inverts the value order
                            // (e.g. 254*'ß'+x/y CRC 3BFA/31FA in r-q2-fmt-sort/collide-bracket-sharp-s-accdb,
                            // 254*'æ'+x/y CRC 3B66/3166 in collide-expansion-ae-ligature, 200*'ﬃ'+x/y in collide-expansion-ffi-ligature),
                            // not when the trailer preserves the value order (254*'漢'+x/y CRC 344E < 3E4E in r-q-fmt-sort/len-series-han-accdb q747 EOF=-1).
                            int maxLen = Math.Max(leftLen, rightLen);
                            if (maxLen >= RecordedJoinCollisionCeaseMaxEncodedBytes)
                            {
                                return IndexedJoinCollisionKind.None;
                            }
                            if (maxLen > RecordedJoinCollisionMatchMaxEncodedBytes)
                            {
                                return IndexedJoinCollisionKind.UnrecordedUpperLength;
                            }
                            int finishedLeftLen = IndexKeys.FinishComposite(leftBuf, leftLen);
                            int finishedRightLen = IndexKeys.FinishComposite(rightBuf, rightLen);
                            int keyOrder = Math.Sign(IndexKeys.Compare(leftBuf[..finishedLeftLen], rightBuf[..finishedRightLen]));
                            int valueOrder = Math.Sign(dbCol.Compare(leftCharsBuf.AsSpan(0, leftUnits), rightCharsBuf.AsSpan(0, rightUnits)));
                            if (keyOrder != 0 && keyOrder == valueOrder)
                            {
                                return IndexedJoinCollisionKind.None;
                            }
                            return IndexedJoinCollisionKind.Match;
                        }
                        return IndexedJoinCollisionKind.None;
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(buf);
                    }
                }
                finally
                {
                    ArrayPool<char>.Shared.Return(rightCharsBuf);
                }
            }
            finally
            {
                ArrayPool<char>.Shared.Return(leftCharsBuf);
            }
        }

        /// <summary>
        /// R-SORT-3 (<c>evidence/r-q2-fmt-sort/collide-expansion-ffi-ligature</c> calls 106-107 vs 126-127;
        /// <c>evidence/r-q2-fmt-sort/collide-expansion-ae-ligature</c>,
        /// <c>evidence/r-q2-fmt-sort/collide-expansion-decomposed-e</c>,
        /// <c>evidence/r-q2-fmt-sort/collide-expansion-sharp-s</c>,
        /// <c>evidence/r-q2-fmt-sort/collide-expansion-sharp-s-mdb</c> calls 106-107):
        /// on a non-empty plain single-table Snapshot <c>WHERE K = (SELECT ...)</c> where <c>K</c> holds a single-column
        /// ascending Text index under a General-family <see cref="DatabaseCollation"/> and the uncorrelated scalar subquery
        /// yields a non-Null <c>VT_BSTR</c>, ACE 16's SQL index lookup returns 0 rows (<c>EOF = -1</c>) at
        /// <see cref="RecordedScalarSubqueryEmptyMinEncodedBytes"/> (766 B; <c>254 x U+FB03 + 'x'</c> in
        /// <c>collide-expansion-ffi-ligature</c> q106), matches normally up to
        /// <see cref="RecordedScalarSubqueryMatchMaxEncodedBytes"/> (512 B across the 4 sibling records), and
        /// keeps the unprobed 513..765 B band refused as <c>NotModelled.IndexedScalarSubqueryCollisionUpperLength</c>.
        /// </summary>
        private bool TryHandleIndexedScalarSubqueryTextOverflow(RowReader reader, out List<ResultRow>? emptyRows, out SqlFailure? failure)
        {
            emptyRows = null;
            failure = null;
            if (kind != ResultKind.Snapshot
                || derived
                || isDerivedTable
                || isSubquery
                || plan.Grouped
                || plan.IsCrosstab
                || plan.Predicate != SelectPredicate.All
                || plan.Top is not null
                || plan.Sources.Count != 1
                || plan.Sources[0].Subquery is not null
                || plan.Sources[0].Table is not { } table
                || plan.Tree is not null
                || plan.ComplexExpansionList.Count > 0
                || plan.Subqueries.Count != 1
                || Collation is not DatabaseCollation { Sort: { } sort })
            {
                return false;
            }
            if (reader.Scan.Next(null) is null)
            {
                return false;
            }
            BoundSubquery sub = plan.Subqueries[0];
            if (sub.Kind != SubqueryKind.Scalar || sub.OuterBindings.Count != 0)
            {
                return false;
            }
            if (plan.Syntax.Where?.Syntax.Root is not { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Equal, Left: { } eqLeft, Right: { } eqRight })
            {
                return false;
            }
            SyntaxNode? colNode;
            if (eqLeft.Kind == SyntaxKind.Name && eqRight.Kind == SyntaxKind.Subquery)
            {
                colNode = eqLeft;
            }
            else if (eqRight.Kind == SyntaxKind.Name && eqLeft.Kind == SyntaxKind.Subquery)
            {
                colNode = eqRight;
            }
            else
            {
                return false;
            }
            string rawColName = colNode.Text ?? "";
            int dot = rawColName.LastIndexOf('.');
            string colName = dot >= 0 ? rawColName[(dot + 1)..] : rawColName;
            if (dot >= 0)
            {
                string qualifier = rawColName[..dot];
                if (!string.Equals(qualifier, plan.Sources[0].TableName, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(qualifier, plan.Sources[0].ScopeName, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
            ColumnDescriptor? col = plan.Sources[0].Column(colName);
            if (col is not { TypeCode: NativeTypes.Text, CalculatedResultType: null })
            {
                return false;
            }
            bool hasSingleAscIndex = false;
            for (int i = 0; i < table.PhysicalIndexes.Count; i++)
            {
                PhysicalIndex pi = table.PhysicalIndexes[i];
                if (pi.Columns.Count == 1 && pi.Columns[0].Ascending && pi.Columns[0].PhysicalNumber == col.PhysicalNumber)
                {
                    hasSingleAscIndex = true;
                    break;
                }
            }
            if (!hasSingleAscIndex)
            {
                return false;
            }

            if (!SelectCursor.EvaluateSubquery(sub, this, parameters, database, leftOperand: default, out NativeVariant subVal, out ExpressionFailure? subFail))
            {
                failure = At(subFail!);
                return true;
            }
            try
            {
                if (subVal.Vt != (ushort)VarType.Bstr)
                {
                    return false;
                }
                ReadOnlySpan<char> chars = Bstrs.Chars(subVal.Pointer);
                var codec = new FieldKeyCodec(NativeTypes.Text, sort);
                int maxBytes = Math.Max(IndexKeys.MaxUnshortenedKey + 16, codec.MaxFieldBytesFor(chars.Length));
                byte[] buf = ArrayPool<byte>.Shared.Rent(maxBytes);
                try
                {
                    if (!IndexKeys.TryWriteField(buf.AsSpan(0, maxBytes), codec, ascending: true, KeyValue.OfText(chars.ToArray()), out int encodedLen, TextKeyExtent.IndexedPrefix))
                    {
                        return false;
                    }
                    if (encodedLen >= RecordedScalarSubqueryEmptyMinEncodedBytes)
                    {
                        emptyRows = [];
                        return true;
                    }
                    if (encodedLen > RecordedScalarSubqueryMatchMaxEncodedBytes)
                    {
                        failure = SqlFailure.Open(
                            SqlPhase.Open,
                            "NotModelled.IndexedScalarSubqueryCollisionUpperLength",
                            "indexed Text scalar-subquery equality over colliding 513..765-byte encoded keys has no decided rule");
                        return true;
                    }
                    return false;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buf);
                }
            }
            finally
            {
                SelectValues.Clear(ref subVal);
            }
        }

        private static bool TryResolveCompositeFieldCodec(
            VarType common,
            bool isGuidCol,
            byte? bareType,
            DatabaseCollation? collation,
            int maxUnits,
            out byte nativeType,
            out int maxFieldBytes) =>
            CompositeSqlKeys.TryResolveFieldCodec(common, isGuidCol, bareType, collation, maxUnits, out nativeType, out maxFieldBytes);

        private static unsafe bool TryWriteCompositeKeyField(
            Span<byte> dest,
            NativeVariant kv,
            byte nt,
            TextKeyExtent ext,
            int maxBytes,
            DatabaseCollation? collation,
            bool ascending,
            ref byte[]? guidBuf,
            ref char[]? textScratch,
            out int written) =>
            CompositeSqlKeys.TryWriteField(dest, kv, nt, ext, maxBytes, collation, ascending, ref guidBuf, ref textScratch, out written);

        /// <summary>Record each run of two or more rows with equal ORDER BY keys as a run whose order is not identified.</summary>
        private void Runs(int[] order, int k, string reason)
        {
            bool refused = false;
            for (int start = 0; start < order.Length;)
            {
                int end = start + 1;
                while (end < order.Length && CompareKeys(order[start], order[end], k, ref refused) == 0)
                {
                    end++;
                }
                if (end - start > 1)
                {
                    _runs.Add((start, end - start, reason));
                }
                start = end;
            }
        }

        private enum TieDisposition
        {
            StorageOrder,
            AceQuicksortOrRefuse,
            MemoPreserveAllEqualOrRefuse,
            OpenRefusal,
        }

        /// <summary>
        /// The order of tied rows over <paramref name="count"/> rows in storage order: 1 storage order, -1 its reverse, with
        /// null; or the reason no rule decides it (the sort then keeps storage order and records the tied runs).
        /// </summary>
        private (int Ties, TieDisposition Disposition, string? Open) TieRule(int count)
        {
            if (plan.IsUnion)
            {
                return (1, TieDisposition.OpenRefusal, "the order of tied joined or union rows is not recorded");
            }
            if (plan.Tree is not null)
            {
                if (_recordedOrderedTwoTableInnerLongJoin && count >= 16)
                {
                    // evidence/r-par-1/order-join-ties-top-and-group-ties (061eb7d967.a1 calls g1..g10):
                    // single-page Snapshot two-table LONG INNER equality join (count0 < count1, both unindexed via
                    // ApplyAceQuicksort temp index or both indexed via ascending index) feeds ApplyAceQuicksort for ORDER BY / TOP.
                    return (1, TieDisposition.AceQuicksortOrRefuse, null);
                }
                if (_recordedOrderedTwoTableInnerJoin)
                {
                    // evidence/r-q115-tbo-recordcount-roworder/tbo-recordcount-and-roworder-accdb-mdb (r-q115-tbo-recordcount-roworder-v3.a1):
                    // two-table INNER equality join (indexed inner or unindexed single-page, or grouped single-table derived
                    // table INNER JOIN base table) ... ORDER BY on Dynaset (2) and Snapshot (4) across ACCDB and Jet 4 MDB
                    // reverses ties (-1) for <= 15 rows and uses ACE 16's ApplyAceQuicksort for >= 16 rows.
                    return count <= 15
                        ? (-1, TieDisposition.StorageOrder, null)
                        : (1, TieDisposition.AceQuicksortOrRefuse, null);
                }
                return (1, TieDisposition.OpenRefusal, "the order of tied joined or union rows is not recorded");
            }
            if (_derivedTableUnordered)
            {
                return (1, TieDisposition.OpenRefusal, "the order of tied rows from an unordered derived table is not recorded");
            }
            if (plan.Predicate != SelectPredicate.All)
            {
                // evidence/r-q94-ready-gate/distinct-memo-and-w163-com-edges-accdb-mdb (8c2c193330.a1 calls 36, 125):
                // SELECT DISTINCT M FROM (SELECT M FROM TDist) AS sub ORDER BY M on Snapshot preserves storage order (+1) for ties.
                if (plan.IsRecordedDerivedMemoDistinct
                    && kind == ResultKind.Snapshot
                    && plan.Order.Count == 1
                    && !plan.Order[0].Descending)
                {
                    return (1, TieDisposition.StorageOrder, null);
                }
                // evidence/r-q76-lab-ready-gate/calc-decimal00-avg-currency-and-joined-delete (6e2891041b.a1 calls 151-156):
                // SELECT DISTINCT */T.* ... ORDER BY V on Snapshot preserves ascending DISTINCT output order (+1).
                if (plan.Predicate == SelectPredicate.Distinct
                    && !plan.Grouped
                    && !derived
                    && kind == ResultKind.Snapshot
                    && plan.Top is null
                    && !plan.Order.Any(o => o.MemoPrefix)
                    && count <= 15)
                {
                    return (1, TieDisposition.StorageOrder, null);
                }
                return (1, TieDisposition.OpenRefusal, "the order of tied DISTINCT rows is not recorded");
            }
            if (plan.Order.Any(o => o.MemoPrefix))
            {
                // r-sql-13b/memo-order-scope (ddb04d905d.a1 qs5 #45: 15 rows ASC),
                // r-sort-3b/memo-order-sql (b21d54e6b3.a1 #10/#14: 17 rows distinct-key ties, ASC & DESC),
                // r-q64-ready-gate/roworder-multikey-ties-and-derived-accdb (0a884ddbeb.a1 #61-#62: 18 rows, Snapshot ASC & ForwardOnly DESC),
                // r-q93-ready-gate/memo-index-and-order-by-memo-accdb-mdb (75e53236cb.a1 #59/#154: indexed Memo ASC, ACCDB & MDB):
                // single-key Snapshot ORDER BY over a plain base-table Memo column (non-derived, non-grouped, no TOP, no complex
                // expansion) preserves storage order (+1) for ties in both ASC and DESC directions.
                if (!plan.Grouped
                    && !derived
                    && !isDerivedTable
                    && !isSubquery
                    && plan.Top is null
                    && kind == ResultKind.Snapshot
                    && plan.Sources.Count == 1
                    && plan.Sources[0].Subquery is null
                    && plan.ComplexExpansionList.Count == 0
                    && plan.Order.Count == 1
                    && plan.Order[0].Program.BareField is { Column: { } memoCol }
                    && memoCol.TypeCode == NativeTypes.Memo
                    && memoCol.CalculatedResultType is null)
                {
                    return (1, TieDisposition.StorageOrder, null);
                }
                // r-q64-ready-gate/roworder-multikey-ties-and-derived-accdb (0a884ddbeb.a1) TMemo18:
                // all-equal Memo prefix ties preserve insertion/PK order (+1) on Snapshot and ForwardOnly.
                if (!plan.Grouped && kind is ResultKind.Snapshot or ResultKind.ForwardOnly)
                {
                    return (1, TieDisposition.MemoPreserveAllEqualOrRefuse, null);
                }
                return (1, TieDisposition.OpenRefusal, "the order of tied rows under a Memo ORDER BY key is not recorded");
            }
            bool descending = plan.Order[0].Descending;
            bool mixed = plan.Order.Any(o => o.Descending != descending);
            if (plan.Grouped)
            {
                // r-sql-13b/memo-distinct-scope (0fdf906886.a1 qs3 #25..#29: SELECT p, Count(*) AS n FROM MMP GROUP BY p, m ORDER BY p):
                // an ascending Snapshot ORDER BY (no TOP/HAVING) that is a prefix of the GROUP BY keys preserves the GROUP BY ascending key order (+1).
                if (kind == ResultKind.Snapshot && plan.Top is null && plan.Having is null && IsAscendingGroupKeyPrefix())
                {
                    return (1, TieDisposition.StorageOrder, null);
                }
                // evidence/r-par-1/order-join-ties-top-and-group-ties (061eb7d967.a1) calls g11..g14 (TOP + GROUP BY <= 15)
                // and evidence/r-q64-ready-gate/roworder-multikey-ties-and-derived-accdb (0a884ddbeb.a1) TGrp (18 tied groups):
                // TOP-sliced <= 15 groups reverse (-1); >= 16 all-equal Snapshot/ForwardOnly groups use ACE 16 quicksort.
                if (plan.Top is not null && !mixed && count <= 15)
                {
                    return (-1, TieDisposition.StorageOrder, null);
                }
                // r-sql-13b/group-aggregate-placement (call 115: GROUP BY g ORDER BY Sum(v)) and
                // r-fix-expr-sql/agg-occur-convertible (calls 7, 25, 61: GROUP BY t HAVING Sum(CLng(t)) > 0 ORDER BY Sum(CLng(t)) [DESC]):
                // non-derived Snapshot single-key GROUP BY of <= 15 groups (with or without HAVING) ordered by a single bare
                // aggregate lists tied groups in reverse group-key order (-1) for both ASC and DESC.
                if (kind == ResultKind.Snapshot
                    && !derived
                    && plan.Top is null
                    && plan.Keys.Count == 1
                    && count <= 15
                    && plan.Order.Count == 1
                    && plan.Order[0].Program.BareSlot is int aggSlot
                    && aggSlot >= plan.Keys.Count
                    && aggSlot < plan.Keys.Count + plan.Aggregates.Count)
                {
                    return (-1, TieDisposition.StorageOrder, null);
                }
                if (count >= 16 && (kind == ResultKind.Snapshot || (kind == ResultKind.ForwardOnly && !mixed)))
                {
                    return (1, TieDisposition.AceQuicksortOrRefuse, "the order of tied groups is not recorded");
                }
                return (1, TieDisposition.OpenRefusal, "the order of tied groups is not recorded");
            }
            // evidence/r-q62-ready-gate/roworder-snapshot-ties-and-top-accdb (3366f553c4.a1),
            // evidence/r-q66-ready-gate/roworder-distinct-qsort-discriminator-accdb (14192f9d6a.a1),
            // evidence/r-q68-ready-gate/roworder-n16-qsort-pivot-discriminator-accdb (d120e1943d.a1),
            // and evidence/r-par-1/order-recordset-types (e232632274.a1):
            // non-derived Snapshot, ForwardOnly, and TOP+Dynaset sorts reverse ties for <= 15 rows and use
            // ACE 16's in-memory Hoare quicksort + final insertion sort for >= 16 rows.
            if (!derived && (kind == ResultKind.Snapshot || kind == ResultKind.ForwardOnly || (plan.Top is not null && kind == ResultKind.Dynaset)))
            {
                return count <= 15
                    ? (-1, TieDisposition.StorageOrder, null)
                    : (1, TieDisposition.AceQuicksortOrRefuse, null);
            }
            if (!derived && kind == ResultKind.Dynaset && IsUnindexedSingleColumnOrder())
            {
                // evidence/r-q62-ready-gate/roworder-snapshot-ties-and-top-accdb (3366f553c4.a1 T16U)
                // and evidence/r-q115-tbo-recordcount-roworder/tbo-recordcount-and-roworder-accdb-mdb (r-q115-tbo-recordcount-roworder-v3.a1
                // calls 153..262 ACCDB & 654..763 MDB: NicePK 20, NiceHeap 20, Nice16 ASC & DESC):
                // non-TOP unindexed single-column Dynaset <= 15 reverses ties (-1) and >= 16 (both all-equal and distinct keys,
                // PK-on-other-column and heap, ACCDB and Jet 4 MDB) uses ACE 16's in-memory Hoare quicksort + final insertion sort.
                return count <= 15
                    ? (-1, TieDisposition.StorageOrder, null)
                    : (1, TieDisposition.AceQuicksortOrRefuse, null);
            }
            if (derived && kind is ResultKind.Snapshot or ResultKind.ForwardOnly)
            {
                return count <= 15
                    ? (-1, TieDisposition.StorageOrder, null)
                    : (1, TieDisposition.AceQuicksortOrRefuse, "a derived snapshot or forward-only sort of >= 16 rows with distinct ORDER BY keys is not recorded");
            }
            return kind switch
            {
                // evidence/r-cursor-1b/sort-expression-forms calls 24, 50, 180 and filter-expression-forms call 219:
                // a derived Filter/Sort dynaset of <= 9 rows lists ORDER BY ties in reverse storage order (-1) for ASC, DESC, and mixed directions.
                ResultKind.Dynaset when derived && count <= 9 => (-1, TieDisposition.StorageOrder, null),
                ResultKind.Dynaset when derived => (1, TieDisposition.OpenRefusal, "a derived dynaset of more than 9 rows' tie order is not recorded"),
                ResultKind.Dynaset when mixed => HasExactCompoundDynasetOrderIndex()
                    ? (1, TieDisposition.StorageOrder, null)
                    : (1, TieDisposition.OpenRefusal, "a dynaset's tie order under keys of mixed directions is not recorded"),
                ResultKind.Dynaset => (DynasetTieSign(descending), TieDisposition.StorageOrder, null),
                _ => (1, TieDisposition.OpenRefusal, "a forward-only result's tie order is not recorded"),
            };
        }

        private bool AreAllOrderKeysEqual(int rowCount, int k, ref bool refused)
        {
            for (int i = 1; i < rowCount; i++)
            {
                if (CompareKeys(0, i, k, ref refused) != 0 || refused)
                {
                    return false;
                }
            }
            return !refused;
        }

        /// <summary>
        /// Multi-key Dynaset tie preservation (0a884ddbeb.a1 TMix16: <c>SELECT ID FROM TMix16 ORDER BY K1 ASC, K2 DESC</c>
        /// with <c>IX_TM16 (K1, K2 DESC)</c>): an unfiltered single-table non-derived Dynaset walking a matching non-unique
        /// compound index in forward order preserves storage/PK tie order (+1).
        /// </summary>
        private bool HasExactCompoundDynasetOrderIndex()
        {
            if (derived || plan.Order.Count <= 1 || plan.Sources.Count != 1 || plan.Sources[0].Subquery is not null || plan.Where is not null)
            {
                return false;
            }
            TableDefinition table = plan.Sources[0].Table;
            IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
            var cols = new List<ColumnDescriptor>(plan.Order.Count);
            foreach (OrderKey ord in plan.Order)
            {
                if (ord.Program.BareField is not { Column: var orderCol })
                {
                    return false;
                }
                cols.Add(orderCol);
            }
            foreach (LogicalIndex li in table.LogicalIndexes)
            {
                if (li.PhysicalNumber < 0 || li.PhysicalNumber >= table.PhysicalIndexes.Count)
                {
                    continue;
                }
                PhysicalIndex pi = table.PhysicalIndexes[li.PhysicalNumber];
                if (pi.Columns.Count != cols.Count || pi.Unique(idxRules) || pi.IgnoreNulls(idxRules))
                {
                    continue;
                }
                bool matches = true;
                for (int j = 0; j < cols.Count; j++)
                {
                    if (pi.Columns[j].PhysicalNumber != cols[j].PhysicalNumber
                        || pi.Columns[j].Ascending == plan.Order[j].Descending)
                    {
                        matches = false;
                        break;
                    }
                }
                if (matches)
                {
                    return true;
                }
            }
            return false;
        }

        private bool IsUnindexedSingleColumnOrder() => IsUnindexedSingleColumnOrder(plan);

        private static bool IsUnindexedSingleColumnOrder(BoundSelect plan)
        {
            if (plan.Order.Count != 1
                || plan.Sources.Count != 1
                || plan.Sources[0].Subquery is not null
                || plan.Where is not null
                || plan.Order[0].Program.BareField is not { Column: var orderCol })
            {
                return false;
            }
            TableDefinition table = plan.Sources[0].Table;
            IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
            foreach (LogicalIndex li in table.LogicalIndexes)
            {
                if (li.PhysicalNumber < 0 || li.PhysicalNumber >= table.PhysicalIndexes.Count)
                {
                    continue;
                }
                PhysicalIndex pi = table.PhysicalIndexes[li.PhysicalNumber];
                if (pi.Columns.Count == 1
                    && pi.Columns[0].PhysicalNumber == orderCol.PhysicalNumber
                    && !pi.IgnoreNulls(idxRules))
                {
                    return false;
                }
            }
            return true;
        }

        private delegate int AceSortCompare(int x, int y, ref bool refused);

        /// <summary>
        /// ACE 16 in-memory sort algorithm for Snapshot/ForwardOnly ORDER BY and DISTINCT/UNION deduplication:
        /// recursively partitions ranges of length &gt;= 16 in descending key order (sorting <c>(mid - 1, mid, mid + 1)</c>
        /// with a 3-compare bubble step, parking sentinels at <c>lo</c> and <c>hi</c>, Hoare-partitioning around
        /// <c>order[mid]</c>, and recursing on <c>[lo..j]</c> and <c>[j + 1..hi]</c> with tail-call elimination on the
        /// larger half), followed by one final stable insertion-sort pass in descending key order and reversing the
        /// result to ascending order.
        /// Verified verbatim across <c>evidence/r-q62-ready-gate/roworder-snapshot-ties-and-top-accdb</c>,
        /// <c>evidence/r-q64-ready-gate/roworder-multikey-ties-and-derived-accdb</c>,
        /// <c>evidence/r-q66-ready-gate/roworder-distinct-qsort-discriminator-accdb</c>,
        /// <c>evidence/r-q68-ready-gate/roworder-n16-qsort-pivot-discriminator-accdb</c>,
        /// <c>evidence/r-par-1/order-ties-order-by-k</c>, <c>evidence/r-par-1/order-top-n-ties-asc</c>,
        /// <c>evidence/r-par-1/order-union-ties-and-top</c>,
        /// <c>evidence/r-q78-dao-inproc-ready-gate/distinct-ae-spelling-threshold</c>, and
        /// <c>evidence/r-def-expr-sql/str-group-distinct-order-union</c>.
        /// </summary>
        private static void ApplyAceQuicksort(int[] order, AceSortCompare ascCompare, ref bool refused)
        {
            int n = order.Length;
            if (n <= 1)
            {
                return;
            }

            static int DescCompare(AceSortCompare cmp, int x, int y, ref bool r)
            {
                int c = cmp(x, y, ref r);
                return c > 0 ? -1 : c < 0 ? 1 : 0;
            }

            void SortRange(int lo, int hi, ref bool r)
            {
                while (hi - lo + 1 > 15 && !r)
                {
                    int mid = lo + ((hi - lo) / 2);
                    if (DescCompare(ascCompare, order[mid - 1], order[mid], ref r) > 0)
                    {
                        (order[mid - 1], order[mid]) = (order[mid], order[mid - 1]);
                    }
                    if (DescCompare(ascCompare, order[mid], order[mid + 1], ref r) > 0)
                    {
                        (order[mid], order[mid + 1]) = (order[mid + 1], order[mid]);
                    }
                    if (DescCompare(ascCompare, order[mid - 1], order[mid], ref r) > 0)
                    {
                        (order[mid - 1], order[mid]) = (order[mid], order[mid - 1]);
                    }
                    if (r)
                    {
                        return;
                    }
                    (order[lo], order[mid - 1]) = (order[mid - 1], order[lo]);
                    (order[mid + 1], order[hi]) = (order[hi], order[mid + 1]);

                    int pivot = order[mid];
                    int i = lo;
                    int j = hi;
                    for (; ; )
                    {
                        do
                        {
                            i++;
                        }
                        while (i < hi && !r && DescCompare(ascCompare, order[i], pivot, ref r) < 0);

                        do
                        {
                            j--;
                        }
                        while (j > lo && !r && DescCompare(ascCompare, order[j], pivot, ref r) > 0);

                        if (r || i >= j)
                        {
                            break;
                        }
                        (order[i], order[j]) = (order[j], order[i]);
                    }

                    if (r)
                    {
                        return;
                    }

                    int leftLen = j - lo + 1;
                    int rightLen = hi - j;
                    if (leftLen <= rightLen)
                    {
                        if (leftLen > 15)
                        {
                            SortRange(lo, j, ref r);
                        }
                        lo = j + 1;
                    }
                    else
                    {
                        if (rightLen > 15)
                        {
                            SortRange(j + 1, hi, ref r);
                        }
                        hi = j;
                    }
                }
            }

            SortRange(0, n - 1, ref refused);
            if (refused)
            {
                return;
            }

            for (int i = 1; i < n; i++)
            {
                int x = order[i];
                int j = i - 1;
                while (j >= 0 && !refused && DescCompare(ascCompare, order[j], x, ref refused) > 0)
                {
                    order[j + 1] = order[j];
                    j--;
                }
                if (refused)
                {
                    return;
                }
                order[j + 1] = x;
            }

            Array.Reverse(order);
        }

        /// <summary>
        /// Tie direction for a single-table non-derived, non-mixed SQL <see cref="ResultKind.Dynaset"/> ORDER BY:
        /// follows the walk direction of the chosen index on the ordered column (forward = +1 storage order,
        /// backward = -1 reverse storage order). An unfiltered bare-column sort picks among non-unique single-column
        /// indexes on that column by last name (PAR-ORDER; <c>IX_TND</c> DESC beats <c>IX_TN</c> ASC in
        /// <c>r-def-cursor-dao/addnew-landing-by-index-and-type</c> #145/#175), whereas a <see cref="SingleTableWhereKind.ColumnRange"/>
        /// filter uses an ascending index on that column (<c>r-cursor-1b/filter-sort-query-source</c>).
        /// </summary>
        private int DynasetTieSign(bool descending)
        {
            if (plan.Order.Count != 1
                || plan.Sources.Count != 1
                || plan.Sources[0].Subquery is not null
                || plan.Order[0].Program.BareField is not { Column: var orderCol })
            {
                return descending ? -1 : 1;
            }
            if (plan.Where is not null)
            {
                // evidence/r-q105-ready-gate/sql-composite-index-seek-range-and-roworder-accdb-mdb (0e3ee585a8.a1 calls 260, 530):
                // WHERE Tag = 'alpha' AND ObsDay >= #2025-01-02# ORDER BY ObsDay ASC over IX_Tag_Day (Tag ASC, ObsDay DESC)
                // (no single-column ascending index on ObsDay) reverses ties (-1) on Dynaset as well as Snapshot/ForwardOnly.
                if (!descending)
                {
                    TableDefinition whereTable = plan.Sources[0].Table;
                    IndexDescriptorRules whereIdxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
                    bool hasSingleAsc = false;
                    bool hasCompoundDescOnOrderCol = false;
                    foreach (LogicalIndex li in whereTable.LogicalIndexes)
                    {
                        if (li.PhysicalNumber < 0 || li.PhysicalNumber >= whereTable.PhysicalIndexes.Count)
                        {
                            continue;
                        }
                        PhysicalIndex pi = whereTable.PhysicalIndexes[li.PhysicalNumber];
                        if (pi.IgnoreNulls(whereIdxRules))
                        {
                            continue;
                        }
                        if (pi.Columns.Count == 1
                            && pi.Columns[0].PhysicalNumber == orderCol.PhysicalNumber
                            && pi.Columns[0].Ascending)
                        {
                            hasSingleAsc = true;
                            break;
                        }
                        if (pi.Columns.Count >= 2
                            && !pi.Unique(whereIdxRules)
                            && pi.Columns[^1].PhysicalNumber == orderCol.PhysicalNumber
                            && !pi.Columns[^1].Ascending
                            && CompositeIndexSeek.MatchesCompoundPrefixForOrderColumn(plan, database, parameters, pi))
                        {
                            hasCompoundDescOnOrderCol = true;
                        }
                    }
                    if (!hasSingleAsc && hasCompoundDescOnOrderCol)
                    {
                        return -1;
                    }
                }
                // ColumnRange uses an ascending index (or storage scan); any other WHERE uses storage order.
                return descending ? -1 : 1;
            }
            TableDefinition table = plan.Sources[0].Table;
            IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
            var candidates = new List<(LogicalIndex Logical, PhysicalIndex Physical)>();
            foreach (LogicalIndex li in table.LogicalIndexes)
            {
                if (li.PhysicalNumber < 0 || li.PhysicalNumber >= table.PhysicalIndexes.Count)
                {
                    continue;
                }
                PhysicalIndex pi = table.PhysicalIndexes[li.PhysicalNumber];
                if (pi.Columns.Count == 1
                    && pi.Columns[0].PhysicalNumber == orderCol.PhysicalNumber
                    && !pi.IgnoreNulls(idxRules))
                {
                    candidates.Add((li, pi));
                }
            }
            if (candidates.Count == 0)
            {
                return descending ? -1 : 1;
            }
            var unique = candidates.Where(c => c.Physical.Unique(idxRules)).ToList();
            if (unique.Count > 0)
            {
                return descending ? -1 : 1;
            }
            (LogicalIndex _, PhysicalIndex chosen) = PickBestIndex(candidates, static _ => 1L, database.Context.DatabaseOrder, out bool collationDisagrees);
            if (collationDisagrees)
            {
                return descending ? -1 : 1;
            }
            bool indexAscending = chosen.Columns[0].Ascending;
            bool walkForward = indexAscending != descending;
            return walkForward ? 1 : -1;
        }

        private static long Count(TopClause top, int rows) => top.Percent ? (long)Math.Ceiling(rows * top.Count / 100.0) : (long)Math.Floor(top.Count);

        internal static bool Same(in NativeVariant a, in NativeVariant b)
        {
            if (a.Vt != b.Vt)
            {
                return false;
            }
            switch ((VarType)a.Vt)
            {
                case VarType.Empty or VarType.Null:
                    return true;
                case VarType.I1 or VarType.UI1:
                    return (byte)a.Int64 == (byte)b.Int64;
                case VarType.I2 or VarType.UI2 or VarType.Bool:
                    return (short)a.Int64 == (short)b.Int64;
                case VarType.I4 or VarType.UI4 or VarType.Error or VarType.Int or VarType.UInt or VarType.R4:
                    return (int)a.Int64 == (int)b.Int64;
                case VarType.I8 or VarType.UI8 or VarType.Currency or VarType.R8 or VarType.Date:
                    return a.Int64 == b.Int64;
                case VarType.Decimal:
                    if (OwnedVariant.TryReadDecimal(a, out DecimalValue da, out _)
                        && OwnedVariant.TryReadDecimal(b, out DecimalValue db, out _))
                    {
                        return da.Scale == db.Scale
                            && da.Negative == db.Negative
                            && da.High32 == db.High32
                            && da.Low64 == db.Low64;
                    }
                    NativeVariant dx = a, dy = b;
                    return new ReadOnlySpan<byte>((byte*)&dx + 2, 14).SequenceEqual(new ReadOnlySpan<byte>((byte*)&dy + 2, 14));
                case VarType.Bstr:
                    return Bstrs.Bytes(a.Pointer).SequenceEqual(Bstrs.Bytes(b.Pointer));
                case VarType.Array | VarType.UI1:
                    {
                        if (a.Pointer == b.Pointer)
                        {
                            return true;
                        }
                        if (a.Pointer == 0 || b.Pointer == 0)
                        {
                            return false;
                        }
                        (int Lower, int Count)[] shapeA = SafeArrays.Shape(a.Pointer);
                        (int Lower, int Count)[] shapeB = SafeArrays.Shape(b.Pointer);
                        if (shapeA.Length != 1 || shapeB.Length != 1)
                        {
                            return false;
                        }
                        (int lowerA, int countA) = shapeA[0];
                        (int lowerB, int countB) = shapeB[0];
                        if (lowerA != lowerB || countA != countB)
                        {
                            return false;
                        }
                        return countA == 0 || new ReadOnlySpan<byte>(SafeArrays.ElementPointer(a.Pointer, lowerA), countA)
                            .SequenceEqual(new ReadOnlySpan<byte>(SafeArrays.ElementPointer(b.Pointer, lowerB), countB));
                    }
                case VarType.Unknown or VarType.Dispatch:
                    return a.Pointer == b.Pointer;
                default:
                    return a.Int64 == b.Int64 && a.Pointer2 == b.Pointer2;
            }
        }

        private int[]? _ordered;

        private int CompareKeys(int x, int y, int k, ref bool refused)
        {
            if (_compositeSlab is not null && _compositeOffsets is not null)
            {
                ReadOnlySpan<byte> kx = _compositeSlab.AsSpan(_compositeOffsets[x], _compositeOffsets[x + 1] - _compositeOffsets[x]);
                ReadOnlySpan<byte> ky = _compositeSlab.AsSpan(_compositeOffsets[y], _compositeOffsets[y + 1] - _compositeOffsets[y]);
                return kx.SequenceCompareTo(ky);
            }
            for (int j = 0; j < k; j++)
            {
                OrderKey ord = plan.Order[j];
                bool isGuid = ord.IsGuid || ord.Program.BareField?.Column.TypeCode == NativeTypes.Guid;
                bool ok = isGuid
                    ? RelationalOrder.TryCompareGuid(_keys[(x * k) + j], _keys[(y * k) + j], out int c)
                    : ord.MemoPrefix
                        ? RelationalOrder.TryComparePrefix(_keys[(x * k) + j], _keys[(y * k) + j], Collation, 255, out c)
                        : RelationalOrder.TryCompare(_keys[(x * k) + j], _keys[(y * k) + j], Collation, out c);
                if (!ok)
                {
                    refused = true;
                    return 0;
                }
                if (c != 0)
                {
                    return ord.Descending ? -c : c;
                }
            }
            return 0;
        }

        /// <summary>
        /// TOP n or n PERCENT (qualified.md R-SQL-3 SQL-TOP): n is the whole part (TOP 2.5 is 2), a percentage the ceiling
        /// of n% of the rows; without ORDER BY the first rows in scan order, with ORDER BY every row tied at the cutoff is
        /// kept. The order of ties inside the kept rows is unexplained there, so a cut with ties is named.
        /// </summary>
        private List<ResultRow>? Cut(List<ResultRow> rows, TopClause top, out SqlFailure? failure)
        {
            failure = null;
            long count = Count(top, rows.Count);
            if (count >= rows.Count)
            {
                return rows;
            }
            if (plan.Order.Count == 0)
            {
                int limit = (int)Math.Max(0, count);
                for (int i = _runs.Count - 1; i >= 0; i--)
                {
                    (int start, int runCount, string reason) = _runs[i];
                    if (start >= limit)
                    {
                        _runs.RemoveAt(i);
                    }
                    else if (start + runCount > limit)
                    {
                        int clamped = limit - start;
                        if (clamped <= 1)
                        {
                            _runs.RemoveAt(i);
                        }
                        else
                        {
                            _runs[i] = (start, clamped, reason);
                        }
                    }
                }
                return limit == 0 ? [] : rows.GetRange(0, limit);
            }
            if (_spilledTopAlreadyCut)
            {
                if (rows.Count > (int)count)
                {
                    _topExpandedTies = true;
                }
                _runs.RemoveAll(r => r.Start >= rows.Count);
                return rows;
            }
            if (count <= 0)
            {
                _runs.Clear();
                return [];
            }
            if (_spilledAllOrderKeysEqual)
            {
                if (rows.Count > (int)count)
                {
                    _topExpandedTies = true;
                }
                return rows;
            }
            int k = plan.Order.Count;
            bool refused = false;
            int end = (int)count;
            while (end < rows.Count && CompareKeys(_ordered![end - 1], _ordered[end], k, ref refused) == 0)
            {
                end++;
            }
            if (end > (int)count)
            {
                _topExpandedTies = true;
            }
            // SQL-TOP: evidence/r-q62-ready-gate/roworder-snapshot-ties-and-top-accdb (3366f553c4.a1) and
            // r-def-cursor-dao/pos-query-top show TOP N WITH TIES uses Snapshot tie order (<= 15 reverse;
            // >= 16 all-equal quicksort permutation), even for Dynaset; any remaining undecided runs from
            // Sorted (joins, unions, DISTINCT, > 15 multi-key) stay recorded on 0..end only.
            _runs.RemoveAll(r => r.Start >= end);
            return rows.GetRange(0, end);
        }

        /// <summary>
        /// DISTINCT (qualified.md SQL-EQ, PAR-ORDER): every projected value is read at open; rows equal under the relational
        /// order are one row, shown by the first in scan order; the rows come out ascending.
        /// </summary>
        private bool IsDistinctRowSupported(out int singleSource)
        {
            singleSource = -1;
            if (plan.Sources.Count == 0)
            {
                return false;
            }
            if (plan.Grouped)
            {
                // evidence/r-q79-ready-gate/derived-table-aggregates-truth-table (64115f5026.a1 calls 25, 29):
                // grouped DISTINCTROW over a single derived table or saved query does not deduplicate across
                // the subquery boundary; grouped DISTINCTROW over base tables or joins stays NotModelled.DistinctRow.
                return plan.Sources.Count == 1 && plan.Sources[0].Subquery is not null;
            }
            if (plan.Sources.Count == 1)
            {
                // r-sql-2-3/dr-participation #17, dr-long-values #9, r-def-cursor-dao/prov-distinct-distinctrow-plain:
                // single base table never merges rows. r-sql-2-3/dr-calc-saved-outer #17 (SELECT DISTINCTROW QAB.Label FROM QAB):
                // single saved/derived query does not deduplicate across the saved-query boundary.
                return true;
            }
            // All retained joined DISTINCTROW records (r-sql-2-3/dr-whole-row, dr-participation, dr-long-values,
            // dr-calc-saved-outer, dr-updatable) are two-table INNER/LEFT base-table joins without ORDER BY.
            if (plan.Sources.Count != 2
                || plan.Tree is not JoinNode { Kind: JoinKind.Inner or JoinKind.Left, PreservedOnFilter: null }
                || plan.Sources.Any(static s => s.Subquery is not null)
                || plan.ColumnList.Any(static c => c.Program.UsesSubqueries))
            {
                return false;
            }
            uint mask = 0;
            int count = 0;
            int sole = -1;
            foreach (ResultColumn c in plan.ColumnList)
            {
                foreach (ColumnBinding f in c.Program.Fields)
                {
                    uint bit = 1u << f.Source;
                    if ((mask & bit) == 0)
                    {
                        mask |= bit;
                        count++;
                        sole = f.Source;
                    }
                }
            }
            if (count == 0 || count == plan.Sources.Count)
            {
                // r-sql-2-3/dr-calc-saved-outer #5, #13, #21; r-sql-2-3/dr-participation #9:
                // 0 contributing base sources or all base sources contributing keep every join row without dedup.
                return true;
            }
            if (count == 1)
            {
                if (plan.Order.Count > 0)
                {
                    // evidence/r-q103-ready-gate/sql-syntax-roworder-and-ddl-fieldname-pair-accdb-mdb (d0faa914be.a1 calls 16-22 ACCDB,
                    // 289-290 MDB): 2-table INNER JOIN DISTINCTROW with ORDER BY over the sole contributing source is admitted;
                    // LEFT JOIN with ORDER BY or ORDER BY referencing the non-contributing source stays refused.
                    if (plan.Top is not null
                        || plan.Tree is not JoinNode { Kind: JoinKind.Inner }
                        || !plan.Order.All(o =>
                            !o.Program.UsesSubqueries
                            && !o.Program.UsesDomainFunctions
                            && o.Program.Fields.All(f => f.Source == sole)))
                    {
                        return false;
                    }
                }
                // r-sql-2-3/dr-whole-row #5, #17; dr-participation #5, #21, #25, #29; dr-long-values #5;
                // dr-calc-saved-outer #9, #25; dr-updatable #5: single contributing base source deduplicates by RowId.
                singleSource = sole;
                return true;
            }
            return false;
        }

        private List<ResultRow> DistinctRow(List<ResultRow> roots, int sourceSlot)
        {
            int width = readers.Length;
            var seen = new HashSet<RowId?>();
            var kept = new List<ResultRow>(roots.Count);
            uint? singlePage = null;
            bool allSamePage = true;
            foreach (ResultRow r in roots)
            {
                RowId? id = _tuples[(r.Tuple * width) + sourceSlot];
                if (seen.Add(id))
                {
                    kept.Add(r);
                    if (id is { } nonNull)
                    {
                        if (singlePage is null)
                        {
                            singlePage = nonNull.Page;
                        }
                        else if (singlePage.Value != nonNull.Page)
                        {
                            allSamePage = false;
                        }
                    }
                }
            }
            kept.Sort((x, y) => CompareNullableRowId(_tuples[(x.Tuple * width) + sourceSlot], _tuples[(y.Tuple * width) + sourceSlot]));
            // RowId-ascending order is established on single-page small (<= 6 rows) contributing sources
            // (Snapshot or unindexed Dynaset, matching r-sql-2-3/dr-*). Larger/multi-page/indexed Dynasets stay unnamed.
            _joinOrderIdentified = allSamePage
                && kept.Count <= 6
                && (kind == ResultKind.Snapshot
                    || (kind == ResultKind.Dynaset && plan.Sources[sourceSlot].Table.PhysicalIndexes.Count == 0));
            return kept;
        }

        private static int CompareNullableRowId(RowId? a, RowId? b)
        {
            if (a is null)
            {
                return b is null ? 0 : -1;
            }
            if (b is null)
            {
                return 1;
            }
            int page = a.Value.Page.CompareTo(b.Value.Page);
            return page != 0 ? page : a.Value.Row.CompareTo(b.Value.Row);
        }

        private List<ResultRow>? Distinct(List<ResultRow> roots, out SqlFailure? failure)
        {
            failure = null;
            if (plan.IsRecordedDerivedMemoDistinct)
            {
                return DistinctDerivedMemo(roots, out failure);
            }
            bool isGeneralSingleTableSubqueryDistinct = isSubquery
                && !derived
                && plan.Tree is null
                && plan.Sources.Count == 1
                && plan.Sources[0].Subquery is null
                && !plan.Grouped
                && plan.ComplexExpansionList.Count == 0
                && IsGeneralCollation()
                && roots.Count <= 4096;
            if (plan.ColumnList.Count > 0
                && !isGeneralSingleTableSubqueryDistinct
                && ShouldSpillForEstimatedBytes((long)roots.Count * plan.ColumnList.Count * 48L))
            {
                return SpilledDistinct(roots, out failure);
            }
            if (roots.Count == 0)
            {
                return [];
            }
            int n = plan.ColumnList.Count;
            if (n == 0)
            {
                return [roots[0] with { Index = 0 }];
            }
            var values = new List<NativeVariant>(roots.Count * n);
            var probe = new NativeVariant[n];
            var kept = new List<int>();
            try
            {
                for (int r = 0; r < roots.Count; r++)
                {
                    Stand(roots[r]);
                    for (int c = 0; c < n; c++)
                    {
                        if (_constants[c].Vt != (ushort)VarType.Empty)
                        {
                            probe[c] = Copy(_constants[c]);
                            continue;
                        }
                        if (!EvaluateProjected(c, SqlPhase.Open, out NativeVariant v, out failure))
                        {
                            ClearProbe(probe, c);
                            return null;
                        }
                        if (plan.ColumnList[c].Program.BareField is { Column: { } distinctCol }
                            && BoundSelect.EffectiveType(distinctCol) == NativeTypes.Memo
                            && v.Vt == (ushort)VarType.Bstr
                            && Bstrs.Chars(v.Pointer).Length > 255)
                        {
                            int memoLen = Bstrs.Chars(v.Pointer).Length;
                            SelectValues.Clear(ref v);
                            ClearProbe(probe, c);
                            failure = DirectDistinctMemoOverflowFailure(memoLen);
                            return null;
                        }
                        probe[c] = v;
                    }
                    for (int c = 0; c < n; c++)
                    {
                        values.Add(probe[c]);
                        probe[c] = default;
                    }
                }

                int[] order = new int[roots.Count];
                for (int i = 0; i < order.Length; i++)
                {
                    order[i] = i;
                }
                bool refused = false;
                ApplyAceQuicksort(
                    order,
                    (int x, int y, ref bool r) =>
                    {
                        int c = CompareTuple(values, x * n, y * n, n, out bool cr);
                        r |= cr;
                        return c;
                    },
                    ref refused);
                if (refused)
                {
                    failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.MixedOrderTypes", "DISTINCT over values the relational order does not rank");
                    return null;
                }

                for (int start = 0; start < order.Length;)
                {
                    int end = start + 1;
                    int firstIdx = order[start];
                    while (end < order.Length && CompareTuple(values, firstIdx * n, order[end] * n, n, out _) == 0)
                    {
                        end++;
                    }
                    kept.Add(order[end - 1]);
                    start = end;
                }
            }
            finally
            {
                ClearProbe(probe, n);
                ClearSlots(values);
            }
            var distinctRows = new List<ResultRow>(kept.Count);
            for (int i = 0; i < kept.Count; i++)
            {
                distinctRows.Add(roots[kept[i]] with { Index = i });
            }
            return distinctRows;
        }

        private List<ResultRow>? SpilledDistinct(List<ResultRow> roots, out SqlFailure? failure)
        {
            failure = null;
            int n = plan.ColumnList.Count;
            // Match resident Distinct() row-major error precedence: evaluate columns 0..n-1 per row so expression
            // errors (e.g. 1/0) and direct Memo > 255 overflow (3163 / 3049 / NotModelled.DistinctMemoOverflowThreshold)
            // fire in identical row-major, column-major order before hash insertion.
            bool hasDirectMemoColumn = false;
            for (int c = 0; c < n; c++)
            {
                if (plan.ColumnList[c].Program.BareField is { Column: { } preMemoCol }
                    && BoundSelect.EffectiveType(preMemoCol) == NativeTypes.Memo)
                {
                    hasDirectMemoColumn = true;
                    break;
                }
            }
            if (hasDirectMemoColumn)
            {
                for (int r = 0; r < roots.Count; r++)
                {
                    Stand(roots[r]);
                    for (int c = 0; c < n; c++)
                    {
                        if (_constants[c].Vt != (ushort)VarType.Empty)
                        {
                            continue;
                        }
                        if (!EvaluateProjected(c, SqlPhase.Open, out NativeVariant mv, out failure))
                        {
                            return null;
                        }
                        bool overflow = plan.ColumnList[c].Program.BareField is { Column: { } preCol }
                            && BoundSelect.EffectiveType(preCol) == NativeTypes.Memo
                            && mv.Vt == (ushort)VarType.Bstr
                            && Bstrs.Chars(mv.Pointer).Length > 255;
                        int memoLen = overflow ? Bstrs.Chars(mv.Pointer).Length : 0;
                        SelectValues.Clear(ref mv);
                        if (overflow)
                        {
                            failure = DirectDistinctMemoOverflowFailure(memoLen);
                            return null;
                        }
                    }
                }
            }
            var comparer = new SqlKeyComparer(Collation, BuildResultColumnKeySpecs(n));
            using var distinct = new SpillableHashDistinct(
                comparer,
                keyCount: n,
                payloadCount: 4,
                GetSpillBudget(),
                executionOptions!.TempStore,
                executionOptions,
                cancellation: cancellationToken);

            var tuple = new NativeVariant[n];
            var payload = new NativeVariant[4];
            for (int r = 0; r < roots.Count; r++)
            {
                Stand(roots[r]);
                for (int c = 0; c < n; c++)
                {
                    if (_constants[c].Vt != (ushort)VarType.Empty)
                    {
                        tuple[c] = Copy(_constants[c]);
                        continue;
                    }
                    if (!EvaluateProjected(c, SqlPhase.Open, out NativeVariant v, out failure))
                    {
                        ClearProbe(tuple, c);
                        return null;
                    }
                    tuple[c] = v;
                }
                PackResultRow(roots[r], payload);
                if (!distinct.TryInsert(tuple, payload, orderToken: r, provenanceHandle: (uint)r, out _, out failure))
                {
                    ClearProbe(tuple, n);
                    return null;
                }
                ClearProbe(tuple, n);
            }

            if (!distinct.TryDrainAscending(out HashDrainCursor? cursor, out failure))
            {
                return null;
            }
            if (distinct.SpilledToContinuation)
            {
                _executedSpill = true;
                _spilledOperatorKind = PlanOperatorKind.HashDistinct;
                _spillRunPartitionCount += 1;
                _spillPeakOwnerBytes = Math.Max(_spillPeakOwnerBytes, GetSpillBudget().PeakOrdinaryUsedBytes);
            }
            if (executionOptions?.PlanTracker is { } hashTracker)
            {
                int hashOp = executionOptions.HashOperatorId;
                hashTracker.MarkOperatorExecuted(hashOp);
                hashTracker.CountersFor(hashOp).AddComparisonHashProbes(roots.Count + distinct.HashCollisionCount);
                hashTracker.CountersFor(hashOp).RecordPeakOwnerBytes(GetSpillBudget().PeakOrdinaryUsedBytes);
                if (distinct.SpilledToContinuation)
                {
                    hashTracker.RecordContinuation(
                        CalcDb.Sql.Specialization.PlanContinuationEventKind.HashStateTransferred,
                        hashOp,
                        oldSegmentId: "hash-distinct-resident",
                        newSegmentId: "hash-distinct-ordered-spill",
                        cause: "hash table exceeded ordinary budget or directory cap and transferred to ordered spill continuation",
                        acceptedSemanticFrontier: roots.Count,
                        retainedInputReceipt: $"collisions={distinct.HashCollisionCount},rehashes={distinct.RehashCount}");
                }
            }
            using (cursor!)
            {
                var result = new List<ResultRow>();
                int i = 0;
                while (cursor.TryNext(out SortSpillRecord rec, out failure))
                {
                    result.Add(UnpackResultRow(rec.PayloadCells, i++));
                    rec.Dispose();
                }
                if (failure is not null)
                {
                    return null;
                }
                return result;
            }
        }

        private bool IsGeneralCollation() => Collation is DatabaseCollation { Order: { Reserved: 0, Identifier: 1033 } };

        /// <summary>
        /// Non-Memo BSTR spelling equivalence for <c>Min</c>/<c>Max</c> first-row preservation
        /// (r-sql-13b/agg-min-max-text #5/#15/#25/#35 ASCII case; r-q-expr-sql/eq-repr-order #29/#84/#139 æ/ae ligature
        /// on General collation): admits ASCII case and (under General collation) <c>æ</c>/<c>ae</c> (<c>Æ</c>/<c>AE</c>)
        /// without trailing-space trimming.
        /// </summary>
        private static bool EqualsMinMaxFirstRowSpelling(ReadOnlySpan<char> a, ReadOnlySpan<char> b, bool allowAeLigature)
        {
            int ia = 0, ib = 0;
            while (ia < a.Length && ib < b.Length)
            {
                char ca = a[ia], cb = b[ib];
                if (allowAeLigature && ca is '\u00E6' or '\u00C6')
                {
                    if (cb is '\u00E6' or '\u00C6')
                    {
                        ia++;
                        ib++;
                        continue;
                    }
                    if (ib + 1 < b.Length && ToAsciiLower(cb) == 'a' && ToAsciiLower(b[ib + 1]) == 'e')
                    {
                        ia++;
                        ib += 2;
                        continue;
                    }
                    return false;
                }
                if (allowAeLigature && cb is '\u00E6' or '\u00C6')
                {
                    if (ia + 1 < a.Length && ToAsciiLower(ca) == 'a' && ToAsciiLower(a[ia + 1]) == 'e')
                    {
                        ia += 2;
                        ib++;
                        continue;
                    }
                    return false;
                }
                if (ca != cb && ToAsciiLower(ca) != ToAsciiLower(cb))
                {
                    return false;
                }
                ia++;
                ib++;
            }
            return ia == a.Length && ib == b.Length;
        }

        private static char ToAsciiLower(char c) => (uint)(c - 'A') <= ('Z' - 'A') ? (char)(c | 0x20) : c;

        private static bool IsKana(char c) => (c >= '\u3041' && c <= '\u3096') || (c >= '\u30A1' && c <= '\u30F6');

        private bool IsGuidResultColumn(int columnIndex)
        {
            ResultColumn col = plan.ColumnList[columnIndex];
            return col.FieldType == 15
                || col.Union.DaoType == 15
                || col.SourceColumn?.Column.TypeCode == NativeTypes.Guid
                || col.Program.BareField?.Column.TypeCode == NativeTypes.Guid;
        }

        private bool IsGuidGroupKey(int keyIndex)
        {
            BoundExpression key = plan.Keys[keyIndex];
            if (key.BareField?.Column.TypeCode == NativeTypes.Guid)
            {
                return true;
            }
            if (key.BareSlot is int ds
                && ds >= BoundSelect.DerivedSlot0
                && ds < BoundSelect.ComplexSlot0
                && BoundSelect.DecodeDerivedSlot(ds) is (int src, int col)
                && src < plan.Sources.Count
                && plan.Sources[src].Subquery is { } sub
                && col < sub.Columns.Count)
            {
                ResultColumn inner = sub.Columns[col];
                return inner.FieldType == 15
                    || inner.Union.DaoType == 15
                    || inner.SourceColumn?.Column.TypeCode == NativeTypes.Guid
                    || inner.Program.BareField?.Column.TypeCode == NativeTypes.Guid;
            }
            return false;
        }

        private SqlKeyColumnSpec[] BuildResultColumnKeySpecs(int width)
        {
            var specs = new SqlKeyColumnSpec[width];
            for (int c = 0; c < width; c++)
            {
                ResultColumn col = plan.ColumnList[c];
                byte? bareType = col.Program.BareField?.Column is { } bc ? BoundSelect.EffectiveType(bc) : null;
                bool isGuid = IsGuidResultColumn(c);
                // Resident CompareTuple applies full RelationalOrder.TryCompare (and TryCompareGuid for GUID columns);
                // UNION Memo columns are already pre-truncated to 255 units by TruncateUnionMemoColumn before Distinct,
                // and SELECT DISTINCT Memo > 255 already fails ACE 3163 before insertion (Gate 4 m-1).
                specs[c] = new SqlKeyColumnSpec(Descending: false, MemoPrefix: false, IsGuid: isGuid, BareNativeType: bareType, UseIndexedPrefix: false);
            }
            return specs;
        }

        private int CompareTuple(List<NativeVariant> values, int a, int b, int n, out bool refused)
        {
            refused = false;
            for (int j = 0; j < n; j++)
            {
                bool ok = IsGuidResultColumn(j)
                    ? RelationalOrder.TryCompareGuid(values[a + j], values[b + j], out int c)
                    : RelationalOrder.TryCompare(values[a + j], values[b + j], Collation, out c);
                if (!ok)
                {
                    refused = true;
                    return 0;
                }
                if (c != 0)
                {
                    return c;
                }
            }
            return 0;
        }

        private int CompareTuple(ReadOnlySpan<NativeVariant> a, List<NativeVariant> values, int b, int n, out bool refused)
        {
            refused = false;
            for (int j = 0; j < n; j++)
            {
                bool ok = IsGuidResultColumn(j)
                    ? RelationalOrder.TryCompareGuid(a[j], values[b + j], out int c)
                    : RelationalOrder.TryCompare(a[j], values[b + j], Collation, out c);
                if (!ok)
                {
                    refused = true;
                    return 0;
                }
                if (c != 0)
                {
                    return c;
                }
            }
            return 0;
        }

        /// <summary>
        /// GROUP BY and ungrouped aggregates (qualified.md SQL-AGG, SQL-EQ, PAR-FOLD, PAR-ORDER): each qualifying row in scan
        /// order joins the group of its keys (equal under the relational order; the first row's values shown); aggregates
        /// fold in that feed order; the groups come out ascending by key; with no GROUP BY there is one group even over no
        /// rows. A failing key or argument fails the open. HAVING filters the groups.
        /// </summary>
        private List<ResultRow>? Groups(List<ResultRow> roots, out SqlFailure? failure)
        {
            failure = null;
            int keys = plan.Keys.Count;
            List<AggregateSpec> aggregates = plan.Aggregates;
            _slotWidth = keys + aggregates.Count;
            var states = new List<AggregateState>();
            using var statesScope = new AggregateListScope(states);
            var sorted = new List<int>(); // group indexes ascending by key
            if (keys == 0)
            {
                NewGroup(states);
                sorted.Add(0);
            }
            bool hasDerivedSource = plan.Sources.Count == 1 && plan.Sources[0].Subquery is not null;
            // evidence/r-q47-bigint-expr-edges/bi-select-aggregates-dao-ado-accdb,
            // evidence/r-q48-ado-batch-edits/bi-agg-g5-isolate-accdb, bi-agg-null-extremes-accdb:
            // When SUM(B) co-occurs with MIN(B) or MAX(B) over a BIGINT column, ACE overflows (6) at OpenRecordset
            // on 64-bit extreme rows (long.MinValue, long.MinValue + 1, long.MaxValue), succeeds for |v| <= 2147483648,
            // and leaves intermediate magnitudes (2^31, 2^63-1) unprobed.
            HashSet<ColumnDescriptor>? mixedBigIntSumColumns = FindMixedBigIntSumColumns(aggregates);
            if (keys > 0 && ShouldSpillForEstimatedBytes((long)roots.Count * Math.Max(1, keys + aggregates.Count) * 64L))
            {
                return SpilledGroups(roots, keys, aggregates, mixedBigIntSumColumns, out failure);
            }
            DatabaseCollation? groupCollation = Collation as DatabaseCollation;
            bool useGroupComposite = keys > 0 && groupCollation is not null;
            var groupCommons = new VarType[keys];
            var groupGuid = new bool[keys];
            var groupBareType = new byte?[keys];
            var groupExtent = new TextKeyExtent[keys];
            for (int k = 0; k < keys; k++)
            {
                byte? bareType = plan.Keys[k].BareField?.Column is { } bc ? BoundSelect.EffectiveType(bc) : null;
                groupGuid[k] = IsGuidGroupKey(k);
                groupBareType[k] = bareType;
                groupExtent[k] = (plan.KeyMemoPrefix[k] || bareType is NativeTypes.Text or NativeTypes.Memo)
                    ? TextKeyExtent.IndexedPrefix
                    : TextKeyExtent.WholeSeekArgument;
            }
            bool isGeneral = IsGeneralCollation();
            bool allowGroupByAllLengths = isGeneral
                && kind == ResultKind.Snapshot
                && !derived
                && !hasDerivedSource
                && plan.Tree is null
                && plan.Sources.Count == 1
                && plan.ComplexExpansionList.Count == 0;
            // evidence/r-q100-ready-gate/sql-mixed-order-subquery-and-distinct-memo-accdb (d1cd977115.a1 call 201 dm10):
            // SELECT M, Count(*) AS C FROM (SELECT M FROM DM) AS Sub GROUP BY M truncates Memo keys to 255 chars on
            // General-collation Snapshot just like single-table GROUP BY Memo.
            bool allowDerivedBaseMemoGroupBy = isGeneral
                && kind == ResultKind.Snapshot
                && !derived
                && !isDerivedTable
                && !isSubquery
                && plan.Tree is null
                && plan.Sources.Count == 1
                && plan.Sources[0].Subquery is { } derivedMemoSrc
                && plan.Sources[0].SavedQueryName is null
                && plan.ComplexExpansionList.Count == 0
                && derivedMemoSrc.Sources.Count == 1
                && derivedMemoSrc.Sources[0].Subquery is null
                && derivedMemoSrc.Predicate == SelectPredicate.All
                && derivedMemoSrc.Top is null
                && !derivedMemoSrc.Grouped
                && !derivedMemoSrc.IsUnion
                && !derivedMemoSrc.IsCrosstab;
            var groupCompositeKeys = new GroupCompositeKeyStore();
            NativeVariant[] probe = new NativeVariant[Math.Max(keys, 1)];
            SqlFailure? unprobedMixedBigInt = null;
            try
            {
                foreach (ResultRow root in roots)
                {
                    Stand(root);
                    for (int k = 0; k < keys; k++)
                    {
                        BoundExpression key = plan.Keys[k];
                        if (!key.Evaluate(this))
                        {
                            ClearProbe(probe, k);
                            failure = At(key.LastFailure!);
                            return null;
                        }
                        if (key.ValueIsExtendedDateTime && key.UsesDomainFunctions)
                        {
                            ClearProbe(probe, k);
                            failure = SqlFailure.Open(
                                SqlPhase.Open,
                                "NotModelled.ExtendedDateTimeProjection",
                                "GROUP BY over a DATETIME2 domain-function expression is not recorded");
                            return null;
                        }
                        if (plan.KeyCoerceToText[k] && key.Value.Vt is not (ushort)VarType.Null and not (ushort)VarType.Empty && (key.ValueIsExtendedDateTime || key.Value.Vt != (ushort)VarType.Bstr))
                        {
                            if (!TryProjectValue(key.Value, 10, plan.Context, SqlPhase.Open, out NativeVariant asText, out failure, key.ValueIsExtendedDateTime))
                            {
                                ClearProbe(probe, k);
                                failure ??= SqlFailure.Open(SqlPhase.Open, "NotModelled.MixedOrderTypes", "GROUP BY text coercion failed");
                                return null;
                            }
                            probe[k] = asText;
                            continue;
                        }
                        if (plan.KeyMemoPrefix[k] && key.Value.Vt == (ushort)VarType.Bstr && Bstrs.Chars(key.Value.Pointer).Length > 255)
                        {
                            bool isCalculatedMemo = key.BareField?.Column is { } memoCol && memoCol.CalculatedResultType == NativeTypes.Memo;
                            if (plan.KeyReferenced[k])
                            {
                                if (isCalculatedMemo || (!allowGroupByAllLengths && !allowDerivedBaseMemoGroupBy) || isDerivedTable || isSubquery)
                                {
                                    ClearProbe(probe, k);
                                    failure = SqlFailure.Open(
                                        SqlPhase.Open,
                                        "NotModelled.GroupByLongValue",
                                        isCalculatedMemo
                                            ? "projected GROUP BY calculated Memo longer than 255 units (qualified.md R-SORT-3 Length510)"
                                            : "projected GROUP BY plain Memo longer than 255 units outside single-table General-collation Snapshot is not recorded (r-q93 records Snapshot GeneralLegacy single-table only)");
                                    return null;
                                }
                                // evidence/r-q93-ready-gate/memo-index-and-order-by-memo-accdb-mdb (75e53236cb.a1 calls 71, 166 ACCDB & MDB):
                                // GROUP BY over a plain Memo column on single-table General-collation Snapshot groups on the 255-character prefix and returns 255-character truncated BSTRs.
                                probe[k] = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = AllocBstrPrefix(key.Value.Pointer, 255) };
                                continue;
                            }
                        }
                        probe[k] = Copy(key.Value);
                    }
                    int group;
                    if (keys == 0)
                    {
                        group = 0;
                    }
                    else
                    {
                        int probeKeyLen = 0;
                        if (useGroupComposite
                            && !TryEncodeGroupCompositeKey(probe, keys, groupCollation, groupCommons, groupGuid, groupBareType, groupExtent, ref groupCompositeKeys, out probeKeyLen))
                        {
                            useGroupComposite = false;
                            if (sorted.Count > 1)
                            {
                                groupCompositeKeys.SortGroupIds(sorted);
                                if (!TryResortGroupsRelational(sorted, keys, out failure))
                                {
                                    ClearProbe(probe, keys);
                                    return null;
                                }
                            }
                        }

                        ReadOnlySpan<byte> probeKeySpan = useGroupComposite ? groupCompositeKeys.ProbeSpan(probeKeyLen) : default;
                        int lo = 0, hi = sorted.Count;
                        group = -1;
                        if (useGroupComposite)
                        {
                            int found = groupCompositeKeys.FindGroup(probeKeySpan);
                            if (found >= 0)
                            {
                                group = found;
                            }
                        }
                        else
                        {
                            while (lo < hi)
                            {
                                int mid = (lo + hi) / 2;
                                int cmp = 0;
                                for (int k = 0; k < keys && cmp == 0; k++)
                                {
                                    bool ok = groupGuid[k]
                                        ? RelationalOrder.TryCompareGuid(probe[k], _slots[(sorted[mid] * _slotWidth) + k], out cmp)
                                        : plan.KeyMemoPrefix[k]
                                            ? RelationalOrder.TryComparePrefix(probe[k], _slots[(sorted[mid] * _slotWidth) + k], Collation, 255, out cmp)
                                            : RelationalOrder.TryCompare(probe[k], _slots[(sorted[mid] * _slotWidth) + k], Collation, out cmp);
                                    if (!ok)
                                    {
                                        ClearProbe(probe, keys);
                                        failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.MixedOrderTypes", "GROUP BY over values the relational order does not rank");
                                        return null;
                                    }
                                }
                                if (cmp == 0)
                                {
                                    group = sorted[mid];
                                    break;
                                }
                                if (cmp < 0)
                                {
                                    hi = mid;
                                }
                                else
                                {
                                    lo = mid + 1;
                                }
                            }
                        }
                        if (group < 0)
                        {
                            group = NewGroup(states);
                            for (int k = 0; k < keys; k++)
                            {
                                _slots[(group * _slotWidth) + k] = probe[k];
                                probe[k] = default;
                            }
                            if (useGroupComposite)
                            {
                                groupCompositeKeys.AddKey(probeKeySpan);
                                sorted.Add(group);
                            }
                            else
                            {
                                sorted.Insert(lo, group);
                            }
                        }
                        ClearProbe(probe, keys);
                    }
                    for (int a = 0; a < aggregates.Count; a++)
                    {
                        if (Step(aggregates[a], ref CollectionsMarshal.AsSpan(states)[(group * aggregates.Count) + a], mixedBigIntSumColumns, ref unprobedMixedBigInt, out failure) is false)
                        {
                            return null;
                        }
                    }
                }
                if (useGroupComposite && keys > 0 && sorted.Count > 1)
                {
                    groupCompositeKeys.SortGroupIds(sorted);
                }
            }
            finally
            {
                ClearProbe(probe, keys);
                groupCompositeKeys.Dispose();
            }
            if (unprobedMixedBigInt is not null)
            {
                failure = unprobedMixedBigInt;
                return null;
            }
            int groupCount = _slots.Count / _slotWidth;
            for (int g = 0; g < groupCount; g++)
            {
                for (int a = 0; a < aggregates.Count; a++)
                {
                    _slots[(g * _slotWidth) + keys + a] = Finish(aggregates[a], ref CollectionsMarshal.AsSpan(states)[(g * aggregates.Count) + a], out failure);
                    if (failure is not null)
                    {
                        return null;
                    }
                }
            }
            var rows = new List<ResultRow>();
            foreach (int g in sorted)
            {
                if (plan.Having is { } having)
                {
                    _group = g;
                    RowTest t = having.Test(this);
                    if (t == RowTest.Failed)
                    {
                        failure = At(having.LastFailure!);
                        return null;
                    }
                    if (t == RowTest.NoMatch)
                    {
                        continue;
                    }
                }
                rows.Add(new ResultRow(default, g, rows.Count));
            }
            return rows;

            int NewGroup(List<AggregateState> s)
            {
                int index = _slots.Count / Math.Max(1, _slotWidth);
                for (int i = 0; i < _slotWidth; i++)
                {
                    _slots.Add(default);
                }
                for (int a = 0; a < aggregates.Count; a++)
                {
                    s.Add(default);
                }
                return _slotWidth == 0 ? 0 : index;
            }
        }

        private List<ResultRow>? SpilledGroups(
            List<ResultRow> roots,
            int keys,
            List<AggregateSpec> aggregates,
            HashSet<ColumnDescriptor>? mixedBigIntSumColumns,
            out SqlFailure? failure)
        {
            failure = null;
            var keySpecs = new SqlKeyColumnSpec[keys];
            for (int k = 0; k < keys; k++)
            {
                byte? bareType = plan.Keys[k].BareField?.Column is { } bc ? BoundSelect.EffectiveType(bc) : null;
                bool isGuid = IsGuidGroupKey(k);
                bool memoPrefix = plan.KeyMemoPrefix[k];
                bool useIndexedPrefix = memoPrefix || bareType is NativeTypes.Text or NativeTypes.Memo;
                keySpecs[k] = new SqlKeyColumnSpec(Descending: false, MemoPrefix: memoPrefix, IsGuid: isGuid, BareNativeType: bareType, UseIndexedPrefix: useIndexedPrefix);
            }

            var comparer = new SqlKeyComparer(Collation, keySpecs, useCompositeIndexKeys: Collation is DatabaseCollation);
            bool compositeActive = comparer.UseCompositeIndexKeys;
            VarType[] seenTypes = new VarType[keys];
            SpillableAggregateStore store = new(
                comparer,
                keys,
                aggregates.Count,
                GetSpillBudget(),
                executionOptions!.TempStore,
                executionOptions,
                descriptorVersion: 1,
                keyDescriptorId: 1,
                cancellation: cancellationToken);

            bool allowGroupByAllLengths = IsGeneralCollation()
                && kind == ResultKind.Snapshot
                && !derived
                && !(plan.Sources.Count == 1 && plan.Sources[0].Subquery is not null)
                && plan.Tree is null
                && plan.Sources.Count == 1
                && plan.ComplexExpansionList.Count == 0;
            bool allowDerivedBaseMemoGroupBy = IsGeneralCollation()
                && kind == ResultKind.Snapshot
                && !derived
                && !isDerivedTable
                && !isSubquery
                && plan.Tree is null
                && plan.Sources.Count == 1
                && plan.Sources[0].Subquery is { } spillDerivedMemoSrc
                && plan.Sources[0].SavedQueryName is null
                && plan.ComplexExpansionList.Count == 0
                && spillDerivedMemoSrc.Sources.Count == 1
                && spillDerivedMemoSrc.Sources[0].Subquery is null
                && spillDerivedMemoSrc.Predicate == SelectPredicate.All
                && spillDerivedMemoSrc.Top is null
                && !spillDerivedMemoSrc.Grouped
                && !spillDerivedMemoSrc.IsUnion
                && !spillDerivedMemoSrc.IsCrosstab;
            NativeVariant[] probe = new NativeVariant[keys];
            SqlFailure? unprobedMixedBigInt = null;
            int preFallbackSpilledRuns = 0;
            int preFallbackEvictions = 0;
            int preFallbackReloads = 0;

            try
            {
                foreach (ResultRow root in roots)
                {
                    Stand(root);
                    for (int k = 0; k < keys; k++)
                    {
                        BoundExpression key = plan.Keys[k];
                        if (!key.Evaluate(this))
                        {
                            ClearProbe(probe, k);
                            failure = At(key.LastFailure!);
                            return null;
                        }
                        if (key.ValueIsExtendedDateTime && key.UsesDomainFunctions)
                        {
                            ClearProbe(probe, k);
                            failure = SqlFailure.Open(
                                SqlPhase.Open,
                                "NotModelled.ExtendedDateTimeProjection",
                                "GROUP BY over a DATETIME2 domain-function expression is not recorded");
                            return null;
                        }
                        if (plan.KeyCoerceToText[k] && key.Value.Vt is not (ushort)VarType.Null and not (ushort)VarType.Empty && (key.ValueIsExtendedDateTime || key.Value.Vt != (ushort)VarType.Bstr))
                        {
                            if (!TryProjectValue(key.Value, 10, plan.Context, SqlPhase.Open, out NativeVariant asText, out failure, key.ValueIsExtendedDateTime))
                            {
                                ClearProbe(probe, k);
                                failure ??= SqlFailure.Open(SqlPhase.Open, "NotModelled.MixedOrderTypes", "GROUP BY text coercion failed");
                                return null;
                            }
                            probe[k] = asText;
                            continue;
                        }
                        if (plan.KeyMemoPrefix[k] && key.Value.Vt == (ushort)VarType.Bstr && Bstrs.Chars(key.Value.Pointer).Length > 255)
                        {
                            bool isCalculatedMemo = key.BareField?.Column is { } memoCol && memoCol.CalculatedResultType == NativeTypes.Memo;
                            if (plan.KeyReferenced[k])
                            {
                                if (isCalculatedMemo || (!allowGroupByAllLengths && !allowDerivedBaseMemoGroupBy) || isDerivedTable || isSubquery)
                                {
                                    ClearProbe(probe, k);
                                    failure = SqlFailure.Open(
                                        SqlPhase.Open,
                                        "NotModelled.GroupByLongValue",
                                        isCalculatedMemo
                                            ? "projected GROUP BY calculated Memo longer than 255 units (qualified.md R-SORT-3 Length510)"
                                            : "projected GROUP BY plain Memo longer than 255 units outside single-table General-collation Snapshot is not recorded (r-q93 records Snapshot GeneralLegacy single-table only)");
                                    return null;
                                }
                                // evidence/r-q93-ready-gate/memo-index-and-order-by-memo-accdb-mdb (75e53236cb.a1 calls 71, 166 ACCDB & MDB):
                                // GROUP BY over a plain Memo column on single-table General-collation Snapshot groups on the 255-character prefix and returns 255-character truncated BSTRs.
                                probe[k] = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = AllocBstrPrefix(key.Value.Pointer, 255) };
                                continue;
                            }
                        }
                        probe[k] = Copy(key.Value);
                    }

                    if (compositeActive && !CompositeSqlKeys.TryCheckUniformRowCompatibility(probe, keySpecs, Collation as DatabaseCollation, seenTypes))
                    {
                        compositeActive = false;
                        if (store.SpilledRunCount == 0)
                        {
                            comparer.UseCompositeIndexKeys = false;
                            if (!store.TryResortResidentAfterComparerFallback(out failure))
                            {
                                ClearProbe(probe, keys);
                                return null;
                            }
                        }
                        else
                        {
                            preFallbackSpilledRuns += store.SpilledRunCount;
                            preFallbackEvictions += store.EvictionCount;
                            preFallbackReloads += store.ReloadCount;
                            long oldFrameHeadroom = store.MaxObservedFrameBytes;
                            SqlExecutionBudget spillBudget = GetSpillBudget();
                            var relationalComparer = new SqlKeyComparer(Collation, keySpecs, useCompositeIndexKeys: false);
                            SpillableAggregateStore relationalStore = new(
                                relationalComparer,
                                keys,
                                aggregates.Count,
                                spillBudget,
                                executionOptions!.TempStore,
                                executionOptions,
                                descriptorVersion: 1,
                                keyDescriptorId: 1,
                                cancellation: cancellationToken);
                            if (!store.TryDrainInKeyOrder(
                                    g =>
                                    {
                                        if (!relationalStore.TryImportGroupState(g, out SqlFailure? impFail))
                                        {
                                            return impFail;
                                        }
                                        // Evict resident state if needed so StateRunReader.TryAdvance retains headroom
                                        // on the shared budget during the transfer loop (Gate 4 M-2).
                                        if (relationalStore.ResidentGroupCount > 0 && spillBudget.OrdinaryRemainingBytes < oldFrameHeadroom)
                                        {
                                            if (!relationalStore.EvictAllResident(out SqlFailure? evFail))
                                            {
                                                return evFail;
                                            }
                                        }
                                        return null;
                                    },
                                    out failure))
                            {
                                relationalStore.Dispose();
                                ClearProbe(probe, keys);
                                return null;
                            }
                            store.Dispose();
                            store = relationalStore;
                            comparer = relationalComparer;
                        }
                    }

                    if (!store.TryGetOrCreateGroup(probe, out AggregateGroupState? group, out _, out failure))
                    {
                        ClearProbe(probe, keys);
                        return null;
                    }

                    ClearProbe(probe, keys);

                    for (int a = 0; a < aggregates.Count; a++)
                    {
                        AggregateState st = ToAggregateState(group!.Accumulators[a]);
                        // Transfer ownership of retained Value into local st for Step, then commit back without double-freeing.
                        group.Accumulators[a].Value = default;
                        if (!Step(aggregates[a], ref st, mixedBigIntSumColumns, ref unprobedMixedBigInt, out failure))
                        {
                            SelectValues.Clear(ref st.Value);
                            return null;
                        }
                        if (!store.TryCommitCellStep(group, a, ToAccumulator(st), out failure))
                        {
                            SelectValues.Clear(ref st.Value);
                            return null;
                        }
                    }
                }

                if (unprobedMixedBigInt is not null)
                {
                    failure = unprobedMixedBigInt;
                    return null;
                }

                var rows = new List<ResultRow>();
                if (!store.TryDrainInKeyOrder(
                    group =>
                    {
                        int g = _slots.Count / Math.Max(1, _slotWidth);
                        for (int i = 0; i < _slotWidth; i++)
                        {
                            _slots.Add(default);
                        }
                        for (int k = 0; k < keys; k++)
                        {
                            _slots[(g * _slotWidth) + k] = Copy(group.Keys[k]);
                        }
                        for (int a = 0; a < aggregates.Count; a++)
                        {
                            AggregateState st = ToAggregateState(group.Accumulators[a]);
                            group.Accumulators[a].Value = default;
                            _slots[(g * _slotWidth) + keys + a] = Finish(aggregates[a], ref st, out SqlFailure? finFail);
                            if (finFail is not null)
                            {
                                SelectValues.Clear(ref st.Value);
                                return finFail;
                            }
                        }
                        if (plan.Having is { } having)
                        {
                            _group = g;
                            RowTest t = having.Test(this);
                            if (t == RowTest.Failed)
                            {
                                return At(having.LastFailure!);
                            }
                            if (t == RowTest.NoMatch)
                            {
                                return null;
                            }
                        }
                        rows.Add(new ResultRow(default, g, rows.Count));
                        return null;
                    },
                    out failure))
                {
                    return null;
                }
                int totalRuns = preFallbackSpilledRuns + store.SpilledRunCount;
                int totalEvictions = preFallbackEvictions + store.EvictionCount;
                int totalReloads = preFallbackReloads + store.ReloadCount;
                if (totalRuns > 0 || totalEvictions > 0)
                {
                    _executedSpill = true;
                    _spilledOperatorKind = PlanOperatorKind.HashAggregate;
                    _spillRunPartitionCount += Math.Max(1, Math.Max(totalRuns, totalEvictions));
                    _spillPeakOwnerBytes = Math.Max(_spillPeakOwnerBytes, GetSpillBudget().PeakOrdinaryUsedBytes);
                }
                if (executionOptions?.PlanTracker is { } aggTracker)
                {
                    int aggOp = executionOptions.HashOperatorId;
                    aggTracker.MarkOperatorExecuted(aggOp);
                    aggTracker.CountersFor(aggOp).RecordPeakOwnerBytes(GetSpillBudget().PeakOrdinaryUsedBytes);
                    if (totalRuns > 0 || totalEvictions > 0)
                    {
                        aggTracker.RecordContinuation(
                            CalcDb.Sql.Specialization.PlanContinuationEventKind.RunSpilled,
                            aggOp,
                            oldSegmentId: "aggregate-resident",
                            newSegmentId: $"aggregate-spilled-runs:{totalRuns}",
                            cause: $"aggregate store evicted {totalEvictions} batch(es) to temporary runs",
                            acceptedSemanticFrontier: roots.Count,
                            retainedInputReceipt: $"runs={totalRuns},evictions={totalEvictions},reloads={totalReloads}");
                    }
                }
                return rows;
            }
            finally
            {
                store.Dispose();
            }
        }

        private static AggregateState ToAggregateState(in SqlAggregateAccumulator acc) => new()
        {
            Count = acc.Count,
            Sum = acc.Sum,
            SumSquares = acc.SumSquares,
            Money = acc.Money,
            MoneySquares = acc.MoneySquares,
            DecimalSum = acc.DecimalSum,
            DecimalSumSquares = acc.DecimalSumSquares,
            Value = acc.Value,
            Seen = acc.Seen,
            SpellingAmbiguous = acc.SpellingAmbiguous,
        };

        private static SqlAggregateAccumulator ToAccumulator(in AggregateState st) => new()
        {
            Count = st.Count,
            Sum = st.Sum,
            SumSquares = st.SumSquares,
            Money = st.Money,
            MoneySquares = st.MoneySquares,
            DecimalSum = st.DecimalSum,
            DecimalSumSquares = st.DecimalSumSquares,
            Value = st.Value,
            Seen = st.Seen,
            SpellingAmbiguous = st.SpellingAmbiguous,
        };

        private static bool IsPureCrossTree(SourceNode node) =>
            node is TableNode || (node is CrossNode cross && cross.Items.All(IsPureCrossTree));

        private static void CollectCrossSlots(SourceNode node, List<int> slots)
        {
            if (node is TableNode t)
            {
                slots.Add(t.Slots[0]);
            }
            else if (node is CrossNode cross)
            {
                foreach (SourceNode item in cross.Items)
                {
                    CollectCrossSlots(item, slots);
                }
            }
        }

        private static HashSet<ColumnDescriptor>? FindMixedBigIntSumColumns(List<AggregateSpec> aggregates)
        {
            HashSet<ColumnDescriptor>? mixedBigIntSumColumns = null;
            foreach (AggregateSpec a in aggregates)
            {
                if (a.Kind == AggregateKind.Sum && a.SourceColumn is { TypeCode: NativeTypes.BigInt } col)
                {
                    foreach (AggregateSpec other in aggregates)
                    {
                        if (other.Kind is AggregateKind.Min or AggregateKind.Max && ReferenceEquals(other.SourceColumn, col))
                        {
                            mixedBigIntSumColumns ??= [];
                            mixedBigIntSumColumns.Add(col);
                            break;
                        }
                    }
                }
            }
            return mixedBigIntSumColumns;
        }

        /// <summary>
        /// Streams ungrouped scalar <c>Count(*)</c> directly from an eligible two-table LONG or TEXT equality hash join
        /// without materializing <c>RowId?[2]</c> pair arrays, <see cref="_tuples"/>, or <see cref="ResultRow"/> lists
        /// (W-01/perf Wave 16C). Returns <see langword="false"/> with <paramref name="failure"/> null to fall back cleanly.
        /// </summary>
        private bool TryStreamingTwoTableCountStar(TwoTableJoin two, out List<ResultRow>? rows, out SqlFailure? failure)
        {
            rows = null;
            failure = null;
            JoinNode? join = plan.Tree as JoinNode;
            BoundExpression? pred = join is not null ? join.On : plan.Where;
            if (two.LeftKey is null || two.RightKey is null || !HasExactTwoTableEqualityPredicate(pred, two.LeftKey, two.RightKey))
            {
                return false;
            }
            bool isLong = two.LeftKey is { TypeCode: NativeTypes.Long, CalculatedResultType: null }
                && two.RightKey is { TypeCode: NativeTypes.Long, CalculatedResultType: null };
            bool isText = !isLong
                && two.LeftKey is { TypeCode: NativeTypes.Text, CalculatedResultType: null }
                && two.RightKey is { TypeCode: NativeTypes.Text, CalculatedResultType: null }
                && Collation is DatabaseCollation { Sort: not null };
            if (!isLong && !isText)
            {
                return false;
            }
            if (readers[0] is null || readers[1] is null)
            {
                return false;
            }
            if (cancellationToken.IsCancellationRequested)
            {
                failure = SqlFailure.Canceled(SqlPhase.Open);
                return true;
            }

            bool isOuterJoin = two.Form is TwoTableJoinForm.LeftEquality or TwoTableJoinForm.RightEquality;
            int outerSlot = two.Form switch
            {
                TwoTableJoinForm.LeftEquality => 0,
                TwoTableJoinForm.RightEquality => 1,
                // Wave 22B: pick build side from validated TableDef row counts to avoid scanning both tables into List<RowId>.
                _ => readers[0]!.Table.RowCount >= readers[1]!.Table.RowCount ? 0 : 1,
            };
            int innerSlot = 1 - outerSlot;
            ColumnDescriptor outerKey = outerSlot == 0 ? two.LeftKey : two.RightKey;
            ColumnDescriptor innerKey = innerSlot == 0 ? two.LeftKey : two.RightKey;
            RowReader outerReader = readers[outerSlot]!;
            RowReader innerReader = readers[innerSlot]!;

            long totalCount = 0;
            if (isLong)
            {
                // Wave 22B: fuse Scan + key consumption for LONG equality Count(*) (zero List<RowId> allocations).
                // When budgeted, start at 0 retained capacity and grow one BudgetLease via TryResize (Astra M1/M2).
                SqlExecutionBudget? budget = executionOptions?.Budget;
                BudgetLease hashLease = default;
                int initialCap = budget is null ? (int)Math.Clamp(innerReader.Table.RowCount, 0, 65_536) : 0;
                try
                {
                    var counts = new Dictionary<int, int>(initialCap);
                    long innerScanned = 0;
                    long reservedRows = 0;
                    for (RowId? root = innerReader.Scan.Next(null); root is { } r; root = innerReader.Scan.Next(r))
                    {
                        if ((++innerScanned & 4095) == 0 && cancellationToken.IsCancellationRequested)
                        {
                            failure = SqlFailure.Canceled(SqlPhase.Open);
                            return true;
                        }
                        if (budget is not null && innerScanned > reservedRows)
                        {
                            long nextReserved = reservedRows == 0 ? 1L : reservedRows * 2L;
                            long targetBytes = checked(nextReserved * 24L);
                            bool ok = hashLease.IsActive
                                ? budget.TryResize(ref hashLease, targetBytes)
                                : budget.TryReserve(BudgetAccount.OperatorState, targetBytes, out hashLease);
                            if (!ok)
                            {
                                failure = SqlFailure.ResourceExceeded(SqlPhase.Open, "HashJoinMemoryLimit", $"hash join count build ({targetBytes} bytes) exceeded execution budget");
                                return true;
                            }
                            reservedRows = nextReserved;
                        }
                        innerReader.Position(r);
                        FieldResult fr = innerReader.Read(innerKey);
                        if (!fr.Succeeded)
                        {
                            return false;
                        }
                        if (fr.Value.Kind != NativeKind.Long)
                        {
                            continue;
                        }
                        int k = (int)fr.Value.Integer;
                        ref int c = ref CollectionsMarshal.GetValueRefOrAddDefault(counts, k, out _);
                        c++;
                    }
                    if (innerReader.Scan.LastFailure is { } innerStorage)
                    {
                        failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", innerStorage.Predicate);
                        return true;
                    }
                    if (cancellationToken.IsCancellationRequested)
                    {
                        failure = SqlFailure.Canceled(SqlPhase.Open);
                        return true;
                    }

                    long outerScanned = 0;
                    bool hasInnerRows = innerScanned > 0;
                    for (RowId? root = outerReader.Scan.Next(null); root is { } r; root = outerReader.Scan.Next(r))
                    {
                        if ((++outerScanned & 4095) == 0 && cancellationToken.IsCancellationRequested)
                        {
                            failure = SqlFailure.Canceled(SqlPhase.Open);
                            return true;
                        }
                        if (!hasInnerRows)
                        {
                            if (isOuterJoin)
                            {
                                totalCount++;
                            }
                            continue;
                        }
                        outerReader.Position(r);
                        FieldResult fr = outerReader.Read(outerKey);
                        if (!fr.Succeeded)
                        {
                            return false;
                        }
                        if (fr.Value.Kind == NativeKind.Long && counts.TryGetValue((int)fr.Value.Integer, out int matchCount))
                        {
                            totalCount += matchCount;
                        }
                        else if (isOuterJoin)
                        {
                            totalCount++;
                        }
                    }
                    if (outerReader.Scan.LastFailure is { } outerStorage)
                    {
                        failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", outerStorage.Predicate);
                        return true;
                    }
                }
                finally
                {
                    budget?.Release(ref hashLease);
                }
            }
            else
            {
                // Wave 22B: fuse Scan + text key encoding/probing; keep only innerRows for hash-hit recheck.
                SortDescriptor sort = ((DatabaseCollation)Collation!).Sort!;
                var codec = new FieldKeyCodec(NativeTypes.Text, sort);
                SqlExecutionBudget? budget = executionOptions?.Budget;
                int innerCap = (int)Math.Clamp(innerReader.Table.RowCount, 0, 65_536);
                var innerRows = budget is null ? new List<RowId>(innerCap) : new List<RowId>();
                BudgetLease innerRowsLease = default;
                using var index = new TextKeyHashIndex(innerCap, budget);
                char[] charScratch = ArrayPool<char>.Shared.Rent(256);
                byte[] keyScratch = ArrayPool<byte>.Shared.Rent(1024);
                bool disableRoundTrip = join is null;
                bool prevOuterRt = outerReader.QueryTextRoundTrip;
                bool prevInnerRt = innerReader.QueryTextRoundTrip;
                try
                {
                    if (disableRoundTrip)
                    {
                        outerReader.QueryTextRoundTrip = false;
                        innerReader.QueryTextRoundTrip = false;
                    }
                    int idx = 0;
                    for (RowId? root = innerReader.Scan.Next(null); root is { } r; root = innerReader.Scan.Next(r))
                    {
                        if ((idx & 4095) == 0 && cancellationToken.IsCancellationRequested)
                        {
                            failure = SqlFailure.Canceled(SqlPhase.Open);
                            return true;
                        }
                        if (budget is not null && innerRows.Count == innerRows.Capacity)
                        {
                            long nextCap = innerRows.Capacity == 0 ? 4L : (long)innerRows.Capacity * 2L;
                            long targetBytes = checked(nextCap * 8L);
                            bool ok = innerRowsLease.IsActive
                                ? budget.TryResize(ref innerRowsLease, targetBytes)
                                : budget.TryReserve(BudgetAccount.OperatorState, targetBytes, out innerRowsLease);
                            if (!ok)
                            {
                                failure = SqlFailure.ResourceExceeded(SqlPhase.Open, "HashJoinMemoryLimit", $"text hash join row list ({targetBytes} bytes) exceeded execution budget");
                                return true;
                            }
                        }
                        innerRows.Add(r);
                        innerReader.Position(r);
                        if (!TryEncodeTextColumnKey(innerReader, innerKey, codec, ref charScratch, ref keyScratch, out int keyLen, out bool isNull))
                        {
                            return false;
                        }
                        if (!isNull && !index.TryAdd(keyScratch.AsSpan(0, keyLen), idx, out failure))
                        {
                            return failure is not null;
                        }
                        idx++;
                    }
                    if (innerReader.Scan.LastFailure is { } innerStorage)
                    {
                        failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", innerStorage.Predicate);
                        return true;
                    }
                    if (cancellationToken.IsCancellationRequested)
                    {
                        failure = SqlFailure.Canceled(SqlPhase.Open);
                        return true;
                    }

                    RowId?[]? probeTuple = null;
                    int oi = 0;
                    for (RowId? root = outerReader.Scan.Next(null); root is { } o; root = outerReader.Scan.Next(o))
                    {
                        if ((oi++ & 4095) == 0 && cancellationToken.IsCancellationRequested)
                        {
                            failure = SqlFailure.Canceled(SqlPhase.Open);
                            return true;
                        }
                        outerReader.Position(o);
                        if (!TryEncodeTextColumnKey(outerReader, outerKey, codec, ref charScratch, ref keyScratch, out int keyLen, out bool isNull))
                        {
                            return false;
                        }
                        bool matched = false;
                        if (!isNull && index.TryGetHead(keyScratch.AsSpan(0, keyLen), out int hitIdx))
                        {
                            probeTuple ??= new RowId?[2];
                            int dupSteps = 0;
                            for (; hitIdx != -1; hitIdx = index.NextRow(hitIdx))
                            {
                                if ((++dupSteps & 4095) == 0 && cancellationToken.IsCancellationRequested)
                                {
                                    failure = SqlFailure.Canceled(SqlPhase.Open);
                                    return true;
                                }
                                probeTuple[outerSlot] = o;
                                probeTuple[innerSlot] = innerRows[hitIdx];
                                StandOn(probeTuple);
                                if (join is not null)
                                {
                                    RowTest test = TestTwoTableJoinCondition(join, two, out SqlFailure? condFail);
                                    if (condFail is not null)
                                    {
                                        failure = condFail;
                                        return true;
                                    }
                                    if (test != RowTest.Match)
                                    {
                                        continue;
                                    }
                                }
                                else
                                {
                                    if (WhereCurrent(out SqlFailure? whereFail) is not bool keep)
                                    {
                                        failure = whereFail;
                                        return true;
                                    }
                                    if (!keep)
                                    {
                                        continue;
                                    }
                                }
                                matched = true;
                                totalCount++;
                            }
                        }
                        if (!matched && isOuterJoin)
                        {
                            totalCount++;
                        }
                    }
                    if (outerReader.Scan.LastFailure is { } outerStorage)
                    {
                        failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", outerStorage.Predicate);
                        return true;
                    }
                }
                finally
                {
                    budget?.Release(ref innerRowsLease);
                    if (disableRoundTrip)
                    {
                        outerReader.QueryTextRoundTrip = prevOuterRt;
                        innerReader.QueryTextRoundTrip = prevInnerRt;
                    }
                    ArrayPool<char>.Shared.Return(charScratch);
                    ArrayPool<byte>.Shared.Return(keyScratch);
                }
            }

            if (cancellationToken.IsCancellationRequested)
            {
                failure = SqlFailure.Canceled(SqlPhase.Open);
                return true;
            }
            _slotWidth = 1;
            var state = new AggregateState { Count = totalCount };
            NativeVariant result = Finish(plan.Aggregates[0], ref state, out failure);
            if (failure is not null)
            {
                SelectValues.Clear(ref result);
                return true;
            }
            _slots.Add(result);
            rows = [new ResultRow(default, 0, 0)];
            return true;
        }

        /// <summary>
        /// Streams ungrouped scalar <c>Count(*)</c> over an admitted 3-table inner LONG equality join
        /// (<c>(A INNER JOIN B ON A.x = B.y) INNER JOIN C ON B.z = C.w</c> or mirror) without materializing
        /// intermediate or final <c>RowId?[3]</c> tuples (W-01/perf Wave 22A).
        /// </summary>
        private bool TryStreamingThreeTableCountStar(JoinNode outerJoin, out List<ResultRow>? rows, out SqlFailure? failure)
        {
            rows = null;
            failure = null;
            if (readers.Length != 3
                || readers[0] is null || readers[1] is null || readers[2] is null
                || plan.Sources[0].Subquery is not null || plan.Sources[1].Subquery is not null || plan.Sources[2].Subquery is not null
                || outerJoin.Kind != JoinKind.Inner
                || outerJoin.PreservedOnFilter is not null)
            {
                return false;
            }
            JoinNode innerJoin;
            TableNode outerLeaf;
            if (outerJoin.Left is JoinNode lj && outerJoin.Right is TableNode rt)
            {
                innerJoin = lj;
                outerLeaf = rt;
            }
            else if (outerJoin.Left is TableNode lt && outerJoin.Right is JoinNode rj)
            {
                innerJoin = rj;
                outerLeaf = lt;
            }
            else
            {
                return false;
            }
            if (innerJoin.Kind != JoinKind.Inner
                || innerJoin.PreservedOnFilter is not null
                || innerJoin.Left is not TableNode innerLeft
                || innerJoin.Right is not TableNode innerRight)
            {
                return false;
            }
            if (!TryExtractPureLongEqualityPair(innerJoin, out int inS1, out ColumnDescriptor? inC1, out int inS2, out ColumnDescriptor? inC2)
                || !TryExtractPureLongEqualityPair(outerJoin, out int outS1, out ColumnDescriptor? outC1, out int outS2, out ColumnDescriptor? outC2))
            {
                return false;
            }
            int sLeft = innerLeft.Slots[0];
            int sRight = innerRight.Slots[0];
            int sOuter = outerLeaf.Slots[0];
            if (sLeft == sRight || sLeft == sOuter || sRight == sOuter)
            {
                return false;
            }
            // Inner ON must connect sLeft and sRight.
            if (!((inS1 == sLeft && inS2 == sRight) || (inS1 == sRight && inS2 == sLeft)))
            {
                return false;
            }
            // Outer ON must connect sOuter with one of {sLeft, sRight} (the bridge table).
            int bridgeSlot;
            ColumnDescriptor bridgeOuterCol;
            ColumnDescriptor outerLeafCol;
            if (outS1 == sOuter && (outS2 == sLeft || outS2 == sRight))
            {
                outerLeafCol = outC1!;
                bridgeSlot = outS2;
                bridgeOuterCol = outC2!;
            }
            else if (outS2 == sOuter && (outS1 == sLeft || outS1 == sRight))
            {
                outerLeafCol = outC2!;
                bridgeSlot = outS1;
                bridgeOuterCol = outC1!;
            }
            else
            {
                return false;
            }
            int innerLeafSlot = bridgeSlot == sLeft ? sRight : sLeft;
            ColumnDescriptor innerLeafCol = inS1 == innerLeafSlot ? inC1! : inC2!;
            ColumnDescriptor bridgeInnerCol = inS1 == bridgeSlot ? inC1! : inC2!;

            if (cancellationToken.IsCancellationRequested)
            {
                failure = SqlFailure.Canceled(SqlPhase.Open);
                return true;
            }

            RowReader leafAReader = readers[innerLeafSlot]!;
            RowReader leafBReader = readers[sOuter]!;
            RowReader bridgeReader = readers[bridgeSlot]!;
            SqlExecutionBudget? budget = executionOptions?.Budget;
            BudgetLease leaseA = default;
            BudgetLease leaseB = default;
            try
            {
                if (!TryBuildStreamingLongMultiplicityMap(leafAReader, innerLeafCol, budget, ref leaseA, out Dictionary<int, int>? countsA, out long scannedA, out failure))
                {
                    return failure is not null;
                }
                if (cancellationToken.IsCancellationRequested)
                {
                    failure = SqlFailure.Canceled(SqlPhase.Open);
                    return true;
                }
                if (!TryBuildStreamingLongMultiplicityMap(leafBReader, outerLeafCol, budget, ref leaseB, out Dictionary<int, int>? countsB, out long scannedB, out failure))
                {
                    return failure is not null;
                }
                if (cancellationToken.IsCancellationRequested)
                {
                    failure = SqlFailure.Canceled(SqlPhase.Open);
                    return true;
                }

                // Preserve first-join field-read failure semantics independently of whether the second leaf is empty
                // (Astra Wave 22 M3); saturate past int.MaxValue so Finish reports overflow cleanly without
                // falling back to materialization (Astra Wave 22 M4).
                const long OverflowSentinel = (long)int.MaxValue + 1L;
                bool hasFirstRows = scannedA > 0;
                bool hasSecondRows = scannedB > 0;
                long totalCount = 0;
                long bridgeScanned = 0;
                for (RowId? root = bridgeReader.Scan.Next(null); root is { } r; root = bridgeReader.Scan.Next(r))
                {
                    if ((++bridgeScanned & 4095) == 0 && cancellationToken.IsCancellationRequested)
                    {
                        failure = SqlFailure.Canceled(SqlPhase.Open);
                        return true;
                    }
                    if (!hasFirstRows)
                    {
                        continue;
                    }
                    bridgeReader.Position(r);
                    FieldResult frA = bridgeReader.Read(bridgeInnerCol);
                    if (!frA.Succeeded)
                    {
                        return false;
                    }
                    if (frA.Value.Kind != NativeKind.Long || !countsA!.TryGetValue((int)frA.Value.Integer, out int cA))
                    {
                        continue;
                    }
                    if (!hasSecondRows)
                    {
                        continue;
                    }
                    FieldResult frB = ReferenceEquals(bridgeOuterCol, bridgeInnerCol) ? frA : bridgeReader.Read(bridgeOuterCol);
                    if (!frB.Succeeded)
                    {
                        return false;
                    }
                    if (frB.Value.Kind != NativeKind.Long || !countsB!.TryGetValue((int)frB.Value.Integer, out int cB))
                    {
                        continue;
                    }
                    long product = (long)cA * cB;
                    if (totalCount < OverflowSentinel)
                    {
                        totalCount = product >= OverflowSentinel - totalCount ? OverflowSentinel : totalCount + product;
                    }
                }
                if (bridgeReader.Scan.LastFailure is { } bridgeStorage)
                {
                    failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", bridgeStorage.Predicate);
                    return true;
                }
                if (cancellationToken.IsCancellationRequested)
                {
                    failure = SqlFailure.Canceled(SqlPhase.Open);
                    return true;
                }

                _slotWidth = 1;
                var state = new AggregateState { Count = totalCount };
                NativeVariant result = Finish(plan.Aggregates[0], ref state, out failure);
                if (failure is not null)
                {
                    SelectValues.Clear(ref result);
                    return true;
                }
                _slots.Add(result);
                rows = [new ResultRow(default, 0, 0)];
                return true;
            }
            finally
            {
                budget?.Release(ref leaseB);
                budget?.Release(ref leaseA);
            }
        }

        private bool TryBuildStreamingLongMultiplicityMap(
            RowReader reader,
            ColumnDescriptor keyCol,
            SqlExecutionBudget? budget,
            ref BudgetLease lease,
            out Dictionary<int, int>? counts,
            out long scanned,
            out SqlFailure? failure)
        {
            counts = null;
            scanned = 0;
            failure = null;
            int cap = budget is null ? (int)Math.Clamp(reader.Table.RowCount, 0, 65_536) : 0;
            var map = new Dictionary<int, int>(cap);
            long reservedRows = 0;
            for (RowId? root = reader.Scan.Next(null); root is { } r; root = reader.Scan.Next(r))
            {
                if ((++scanned & 4095) == 0 && cancellationToken.IsCancellationRequested)
                {
                    failure = SqlFailure.Canceled(SqlPhase.Open);
                    return false;
                }
                if (budget is not null && scanned > reservedRows)
                {
                    long nextReserved = reservedRows == 0 ? 1L : reservedRows * 2L;
                    long targetBytes = checked(nextReserved * 24L);
                    bool ok = lease.IsActive
                        ? budget.TryResize(ref lease, targetBytes)
                        : budget.TryReserve(BudgetAccount.OperatorState, targetBytes, out lease);
                    if (!ok)
                    {
                        failure = SqlFailure.ResourceExceeded(SqlPhase.Open, "HashJoinMemoryLimit", $"hash join count build ({targetBytes} bytes) exceeded execution budget");
                        return false;
                    }
                    reservedRows = nextReserved;
                }
                reader.Position(r);
                FieldResult fr = reader.Read(keyCol);
                if (!fr.Succeeded)
                {
                    return false;
                }
                if (fr.Value.Kind != NativeKind.Long)
                {
                    continue;
                }
                int k = (int)fr.Value.Integer;
                ref int c = ref CollectionsMarshal.GetValueRefOrAddDefault(map, k, out _);
                c++;
            }
            if (reader.Scan.LastFailure is { } storage)
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", storage.Predicate);
                return false;
            }
            counts = map;
            return true;
        }

        private static bool TryExtractPureLongEqualityPair(
            JoinNode join,
            out int slot1,
            out ColumnDescriptor? col1,
            out int slot2,
            out ColumnDescriptor? col2)
        {
            slot1 = -1;
            slot2 = -1;
            col1 = null;
            col2 = null;
            if (join.CrossSideOn is not null
                || join.OnSyntax?.Syntax.Root is not { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Equal, Left.Kind: SyntaxKind.Name, Right.Kind: SyntaxKind.Name }
                || join.On is not { UsesSlots: false, UsesSubqueries: false, UsesDomainFunctions: false, Fields.Count: 2 })
            {
                return false;
            }
            ColumnBinding f1 = join.On.Fields[0];
            ColumnBinding f2 = join.On.Fields[1];
            if (f1.Source == f2.Source
                || f1.Column is not { TypeCode: NativeTypes.Long, CalculatedResultType: null }
                || f2.Column is not { TypeCode: NativeTypes.Long, CalculatedResultType: null })
            {
                return false;
            }
            slot1 = f1.Source;
            col1 = f1.Column;
            slot2 = f2.Source;
            col2 = f2.Column;
            return true;
        }

        /// <summary>
        /// Evaluates ungrouped aggregates (<c>GROUP BY</c>-less) over a pure cross-product <see cref="CrossNode"/> without
        /// materializing <c>PairBudget</c>-limited <see cref="RowId"/> tuple lists (b4f49df021.a1 call 124).
        /// </summary>
        private List<ResultRow>? StreamingCrossGroups(SourceNode tree, out SqlFailure? failure)
        {
            var slots = new List<int>(readers.Length);
            CollectCrossSlots(tree, slots);
            var tableRows = new List<RowId>[slots.Count];
            for (int i = 0; i < slots.Count; i++)
            {
                if (ScanAll(slots[i], out failure) is not { } scanned)
                {
                    return null;
                }
                if (scanned.Count == 0)
                {
                    return Groups([], out failure);
                }
                tableRows[i] = scanned;
            }
            List<AggregateSpec> aggregates = plan.Aggregates;
            _slotWidth = aggregates.Count;
            for (int a = 0; a < _slotWidth; a++)
            {
                _slots.Add(default);
            }
            var states = new AggregateState[aggregates.Count];
            HashSet<ColumnDescriptor>? mixedBigIntSumColumns = FindMixedBigIntSumColumns(aggregates);
            SqlFailure? unprobedMixedBigInt = null;

            for (int i = 0; i < slots.Count; i++)
            {
                int slot = slots[i];
                _nullExtended[slot] = false;
                readers[slot]!.Position(tableRows[i][0]);
            }
            int[] idx = new int[slots.Count];
            int steps = 0;
            try
            {
                while (true)
                {
                    if ((++steps & 4095) == 0 && cancellationToken.IsCancellationRequested)
                    {
                        failure = SqlFailure.Open(SqlPhase.Open, "OperationCanceled", "query execution was canceled");
                        return null;
                    }
                    if (WhereCurrent(out failure) is not bool keep)
                    {
                        return null;
                    }
                    if (keep)
                    {
                        for (int a = 0; a < aggregates.Count; a++)
                        {
                            if (!Step(aggregates[a], ref states[a], mixedBigIntSumColumns, ref unprobedMixedBigInt, out failure))
                            {
                                return null;
                            }
                        }
                    }
                    int p = slots.Count - 1;
                    while (p >= 0)
                    {
                        if (++idx[p] < tableRows[p].Count)
                        {
                            readers[slots[p]]!.Position(tableRows[p][idx[p]]);
                            break;
                        }
                        idx[p] = 0;
                        readers[slots[p]]!.Position(tableRows[p][0]);
                        p--;
                    }
                    if (p < 0)
                    {
                        break;
                    }
                }
                if (unprobedMixedBigInt is not null)
                {
                    failure = unprobedMixedBigInt;
                    return null;
                }
                for (int a = 0; a < aggregates.Count; a++)
                {
                    _slots[a] = Finish(aggregates[a], ref states[a], out failure);
                    if (failure is not null)
                    {
                        return null;
                    }
                }
                var rows = new List<ResultRow>(1);
                if (plan.Having is { } having)
                {
                    _group = 0;
                    RowTest t = having.Test(this);
                    if (t == RowTest.Failed)
                    {
                        failure = At(having.LastFailure!);
                        return null;
                    }
                    if (t == RowTest.NoMatch)
                    {
                        return rows;
                    }
                }
                rows.Add(new ResultRow(default, 0, 0));
                return rows;
            }
            finally
            {
                for (int a = 0; a < states.Length; a++)
                {
                    SelectValues.Clear(ref states[a].Value);
                }
            }
        }

        private List<ResultRow>? CrosstabMaterialize(out SqlFailure? failure)
        {
            List<ResultRow>? roots = Qualifying(out failure);
            if (roots is null)
            {
                return null;
            }
            BoundCrosstab xtab = plan.Crosstab!;
            int keys = plan.Keys.Count;
            List<AggregateSpec> aggregates = plan.Aggregates;
            int rowAggCount = xtab.RowAggregateCount;
            int xtabAggCount = aggregates.Count - rowAggCount;
            _slotWidth = keys + aggregates.Count;

            HashSet<ColumnDescriptor>? mixedBigIntSumColumns = FindMixedBigIntSumColumns(aggregates);

            DatabaseCollation? groupCollation = Collation as DatabaseCollation;
            bool useGroupComposite = keys > 0 && groupCollation is not null;
            var groupCommons = new VarType[keys];
            var groupGuid = new bool[keys];
            var groupBareType = new byte?[keys];
            var groupExtent = new TextKeyExtent[keys];
            for (int k = 0; k < keys; k++)
            {
                byte? bareType = plan.Keys[k].BareField?.Column is { } bc ? BoundSelect.EffectiveType(bc) : null;
                groupGuid[k] = IsGuidGroupKey(k);
                groupBareType[k] = bareType;
                groupExtent[k] = (plan.KeyMemoPrefix[k] || bareType is NativeTypes.Text or NativeTypes.Memo)
                    ? TextKeyExtent.IndexedPrefix
                    : TextKeyExtent.WholeSeekArgument;
            }
            var groupCompositeKeys = new GroupCompositeKeyStore();
            NativeVariant[] probe = new NativeVariant[Math.Max(keys, 1)];

            var sortedGroups = new List<int>();
            var rowStates = new List<AggregateState>();
            var cellStates = new Dictionary<(int Group, int Bucket), AggregateState[]>();
            var dynBuckets = new List<(NativeVariant Key, string Heading, int BucketIndex)>();
            bool dynHeadingTextMode = false;
            NativeVariant[]? fixedTextVariants = null;
            if (xtab.PivotIn is { } fixedIn)
            {
                fixedTextVariants = new NativeVariant[fixedIn.Count];
                for (int i = 0; i < fixedIn.Count; i++)
                {
                    if (fixedIn[i].Kind is PivotInMatchKind.Text or PivotInMatchKind.NumberOrText && fixedIn[i].TextValue is { } txt)
                    {
                        nint bstr = Bstrs.FromUnits(txt.Length, txt, static (dest, s) => s.AsSpan().CopyTo(dest));
                        fixedTextVariants[i] = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstr };
                    }
                }
            }

            SqlFailure? unprobedMixedBigInt = null;
            try
            {
                foreach (ResultRow root in roots)
                {
                    Stand(root);
                    for (int k = 0; k < keys; k++)
                    {
                        BoundExpression key = plan.Keys[k];
                        if (!key.Evaluate(this))
                        {
                            ClearProbe(probe, k);
                            failure = At(key.LastFailure!);
                            return null;
                        }
                        if (key.ValueIsExtendedDateTime && key.UsesDomainFunctions)
                        {
                            ClearProbe(probe, k);
                            failure = SqlFailure.Open(
                                SqlPhase.Open,
                                "NotModelled.ExtendedDateTimeProjection",
                                "GROUP BY over a DATETIME2 domain-function expression is not recorded");
                            return null;
                        }
                        if (plan.KeyCoerceToText[k] && key.Value.Vt is not (ushort)VarType.Null and not (ushort)VarType.Empty && (key.ValueIsExtendedDateTime || key.Value.Vt != (ushort)VarType.Bstr))
                        {
                            if (!TryProjectValue(key.Value, 10, plan.Context, SqlPhase.Open, out NativeVariant asText, out failure, key.ValueIsExtendedDateTime))
                            {
                                ClearProbe(probe, k);
                                failure ??= SqlFailure.Open(SqlPhase.Open, "NotModelled.MixedOrderTypes", "GROUP BY text coercion failed");
                                return null;
                            }
                            probe[k] = asText;
                            continue;
                        }
                        if (plan.KeyMemoPrefix[k] && plan.KeyReferenced[k] && key.Value.Vt == (ushort)VarType.Bstr && Bstrs.Chars(key.Value.Pointer).Length > 255)
                        {
                            ClearProbe(probe, k);
                            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.GroupByLongValue", "projected GROUP BY Memo longer than 255 units (qualified.md R-SORT-3 Length510)");
                            return null;
                        }
                        probe[k] = Copy(key.Value);
                    }

                    int probeKeyLen = 0;
                    if (useGroupComposite
                        && !TryEncodeGroupCompositeKey(probe, keys, groupCollation, groupCommons, groupGuid, groupBareType, groupExtent, ref groupCompositeKeys, out probeKeyLen))
                    {
                        useGroupComposite = false;
                        if (sortedGroups.Count > 1 && !TryResortGroupsRelational(sortedGroups, keys, out failure))
                        {
                            ClearProbe(probe, keys);
                            return null;
                        }
                    }

                    ReadOnlySpan<byte> probeKeySpan = useGroupComposite ? groupCompositeKeys.ProbeSpan(probeKeyLen) : default;
                    int lo = 0, hi = sortedGroups.Count;
                    int group = -1;
                    while (lo < hi)
                    {
                        int mid = (lo + hi) / 2;
                        int cmp = 0;
                        if (useGroupComposite)
                        {
                            cmp = IndexKeys.Compare(probeKeySpan, groupCompositeKeys.KeyOf(sortedGroups[mid]));
                        }
                        else
                        {
                            for (int k = 0; k < keys && cmp == 0; k++)
                            {
                                bool ok = groupGuid[k]
                                    ? RelationalOrder.TryCompareGuid(probe[k], _slots[(sortedGroups[mid] * _slotWidth) + k], out cmp)
                                    : plan.KeyMemoPrefix[k]
                                        ? RelationalOrder.TryComparePrefix(probe[k], _slots[(sortedGroups[mid] * _slotWidth) + k], Collation, 255, out cmp)
                                        : RelationalOrder.TryCompare(probe[k], _slots[(sortedGroups[mid] * _slotWidth) + k], Collation, out cmp);
                                if (!ok)
                                {
                                    ClearProbe(probe, keys);
                                    failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.MixedOrderTypes", "GROUP BY over values the relational order does not rank");
                                    return null;
                                }
                            }
                        }
                        if (cmp == 0)
                        {
                            group = sortedGroups[mid];
                            break;
                        }
                        if (cmp < 0)
                        {
                            hi = mid;
                        }
                        else
                        {
                            lo = mid + 1;
                        }
                    }
                    if (group < 0)
                    {
                        group = _slots.Count / Math.Max(1, _slotWidth);
                        for (int i = 0; i < _slotWidth; i++)
                        {
                            _slots.Add(default);
                        }
                        for (int a = 0; a < rowAggCount; a++)
                        {
                            rowStates.Add(default);
                        }
                        for (int k = 0; k < keys; k++)
                        {
                            _slots[(group * _slotWidth) + k] = probe[k];
                            probe[k] = default;
                        }
                        if (useGroupComposite)
                        {
                            groupCompositeKeys.AddKey(probeKeySpan);
                        }
                        sortedGroups.Insert(lo, group);
                    }
                    ClearProbe(probe, keys);

                    if (!xtab.Pivot.Evaluate(this))
                    {
                        failure = At(xtab.Pivot.LastFailure!);
                        return null;
                    }
                    NativeVariant pivotVal = xtab.Pivot.Value;
                    int bucketIndex;
                    if (xtab.PivotIn is { } fixedEntries)
                    {
                        bool isDt2Pivot = xtab.PivotDaoType == 26 || xtab.Pivot.ValueIsExtendedDateTime;
                        bucketIndex = MatchFixedPivotBucket(pivotVal, fixedEntries, fixedTextVariants!, Collation, isDt2Pivot, out failure);
                        if (failure is not null)
                        {
                            return null;
                        }
                    }
                    else
                    {
                        bool isGuidPivot = xtab.PivotDaoType == 15 || xtab.Pivot.BareField?.Column.TypeCode == NativeTypes.Guid;
                        if (!FindOrInsertDynamicPivotBucket(pivotVal, dynBuckets, ref dynHeadingTextMode, isGuidPivot, out bucketIndex, out failure))
                        {
                            return null;
                        }
                    }

                    for (int a = 0; a < rowAggCount; a++)
                    {
                        if (!Step(aggregates[a], ref CollectionsMarshal.AsSpan(rowStates)[(group * rowAggCount) + a], mixedBigIntSumColumns, ref unprobedMixedBigInt, out failure))
                        {
                            return null;
                        }
                    }

                    if (bucketIndex >= 0)
                    {
                        if (!cellStates.TryGetValue((group, bucketIndex), out AggregateState[]? cell))
                        {
                            cell = new AggregateState[xtabAggCount];
                            cellStates[(group, bucketIndex)] = cell;
                        }
                        for (int a = 0; a < xtabAggCount; a++)
                        {
                            if (!Step(aggregates[rowAggCount + a], ref cell[a], mixedBigIntSumColumns, ref unprobedMixedBigInt, out failure))
                            {
                                return null;
                            }
                        }
                    }
                }

                if (unprobedMixedBigInt is not null)
                {
                    failure = unprobedMixedBigInt;
                    return null;
                }

                List<(NativeVariant Key, string Heading, int BucketIndex)> uniqueDynBuckets = dynBuckets;
                if (xtab.PivotIn is null && dynBuckets.Count > 1)
                {
                    // r-q-expr-sql/pivot-typed-collisions (rs0 seq 19-74, qualified.md:2643):
                    // Distinct keys whose sanitized headings collide (e.g. ' 1' and '1') keep separate
                    // aggregate buckets and collapse to the first sorted bucket rather than summing.
                    uniqueDynBuckets = new List<(NativeVariant Key, string Heading, int BucketIndex)>(dynBuckets.Count);
                    var seenHeadings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach ((NativeVariant Key, string Heading, int BucketIndex) entry in dynBuckets)
                    {
                        if (seenHeadings.Add(entry.Heading))
                        {
                            uniqueDynBuckets.Add(entry);
                        }
                    }
                }

                int pivotCount = xtab.PivotIn?.Count ?? uniqueDynBuckets.Count;
                int totalCols = xtab.RowHeadingCount + pivotCount;
                if (totalCols > 255)
                {
                    failure = SqlFailure.Ace(SqlPhase.Open, 3205, $"Too many crosstab column headers ({totalCols}).");
                    return null;
                }

                bool emptyFixedCollision = xtab.PivotIn is { Count: > 1 } fixedPivotList && HasDuplicateNumericFixedPivot(fixedPivotList, xtab.PivotDaoType);
                List<ResultRow> rows;
                if (emptyFixedCollision)
                {
                    // r-sql-13b/pivot-in-list-forms (qs14 seq 1117-1138):
                    // Distinct fixed IN headings whose coerced numeric values collide (e.g. IN (1.0, 1)) emit headers with 0 rows.
                    rows = [];
                }
                else
                {
                    int groupCount = _slots.Count / Math.Max(1, _slotWidth);
                    for (int g = 0; g < groupCount; g++)
                    {
                        for (int a = 0; a < rowAggCount; a++)
                        {
                            _slots[(g * _slotWidth) + keys + a] = Finish(aggregates[a], ref CollectionsMarshal.AsSpan(rowStates)[(g * rowAggCount) + a], out failure);
                            if (failure is not null)
                            {
                                return null;
                            }
                        }
                    }

                    rows = new List<ResultRow>(sortedGroups.Count);
                    foreach (int g in sortedGroups)
                    {
                        rows.Add(new ResultRow(default, g, rows.Count));
                    }
                    if (plan.Order.Count > 0)
                    {
                        rows = Sorted(rows, out failure)!;
                        if (rows is null)
                        {
                            return null;
                        }
                    }
                }

                _rowHeadingCount = xtab.RowHeadingCount;
                _pivotWidth = pivotCount;
                var runtimeCols = new ResultColumn[totalCols];
                HashSet<string>? pivotInHeadings = null;
                if (xtab.PivotIn is { } pivotInList)
                {
                    pivotInHeadings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var entry in pivotInList)
                    {
                        pivotInHeadings.Add(entry.Heading);
                    }
                }
                for (int i = 0; i < _rowHeadingCount; i++)
                {
                    ResultColumn col = plan.ColumnList[i];
                    if (pivotInHeadings is not null
                        && !col.HasExplicitAlias
                        && col.SourceColumn is { SourceIndex: int src }
                        && !string.IsNullOrEmpty(col.SourceTable)
                        && string.Equals(plan.Sources[src].ScopeName, plan.Sources[src].TableName, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(col.Name, col.SourceField, StringComparison.OrdinalIgnoreCase)
                        && pivotInHeadings.Contains(col.Name))
                    {
                        // r-sql-13b/pivot-in-list-forms (calls 65, 67[0].0): an unaliased row-heading column from an
                        // unaliased table whose name collides case-insensitively with a PIVOT IN(...) heading is
                        // qualified as "Table.Column".
                        col = col.WithName($"{col.SourceTable}.{col.Name}");
                    }
                    runtimeCols[i] = col;
                }
                for (int p = 0; p < pivotCount; p++)
                {
                    string heading = xtab.PivotIn is { } f ? f[p].Heading : uniqueDynBuckets[p].Heading;
                    runtimeCols[_rowHeadingCount + p] = xtab.TransformTemplate.WithName(heading);
                }
                _columns = runtimeCols;

                var oldConstants = _constants;
                var oldConstantIsGuid = _constantIsGuid;
                var oldTypes = _types;
                var oldOpen = _open;
                var oldReads = _reads;
                _constants = new NativeVariant[totalCols];
                _constantIsGuid = new bool[totalCols];
                _types = new int?[totalCols];
                _open = new string?[totalCols];
                _reads = new SqlFailure?[totalCols];
                Array.Copy(oldConstants, _constants, _rowHeadingCount);
                Array.Copy(oldConstantIsGuid, _constantIsGuid, _rowHeadingCount);
                Array.Copy(oldTypes, _types, _rowHeadingCount);
                Array.Copy(oldOpen, _open, _rowHeadingCount);
                Array.Copy(oldReads, _reads, _rowHeadingCount);
                for (int p = 0; p < pivotCount; p++)
                {
                    _types[_rowHeadingCount + p] = xtab.TransformTemplate.FieldType;
                    _open[_rowHeadingCount + p] = xtab.TransformTemplate.TypeOpen;
                }

                _pivotCells = new NativeVariant[rows.Count * pivotCount];
                Array.Fill(_pivotCells, new NativeVariant { Vt = (ushort)VarType.Null });

                for (int r = 0; r < rows.Count; r++)
                {
                    int g = rows[r].Group;
                    _group = g;
                    for (int p = 0; p < pivotCount; p++)
                    {
                        int bucketIdx = xtab.PivotIn is not null ? p : uniqueDynBuckets[p].BucketIndex;
                        if (!cellStates.TryGetValue((g, bucketIdx), out AggregateState[]? cell))
                        {
                            continue;
                        }
                        for (int a = 0; a < xtabAggCount; a++)
                        {
                            _slots[(g * _slotWidth) + keys + rowAggCount + a] = Finish(aggregates[rowAggCount + a], ref cell[a], out failure);
                            if (failure is not null)
                            {
                                return null;
                            }
                        }
                        if (!xtab.Transform.Evaluate(this))
                        {
                            failure = At(xtab.Transform.LastFailure!);
                            return null;
                        }
                        NativeVariant cellVal;
                        SqlFailure? projFailure = null;
                        if (xtab.TransformTemplate.Origin == ColumnOrigin.Expression
                            && TryProjectValue(xtab.Transform.Value, xtab.TransformTemplate.FieldType, plan.Context, SqlPhase.Open, out NativeVariant projected, out projFailure, xtab.Transform.ValueIsExtendedDateTime))
                        {
                            cellVal = projected;
                        }
                        else if (projFailure is not null)
                        {
                            failure = projFailure;
                            return null;
                        }
                        else
                        {
                            cellVal = Copy(xtab.Transform.Value);
                        }
                        _pivotCells[(r * pivotCount) + p] = cellVal;
                        for (int a = 0; a < xtabAggCount; a++)
                        {
                            SelectValues.Clear(ref CollectionsMarshal.AsSpan(_slots)[(g * _slotWidth) + keys + rowAggCount + a]);
                        }
                    }
                }
                return rows;
            }
            finally
            {
                ClearProbe(probe, keys);
                groupCompositeKeys.Dispose();
                if (fixedTextVariants is not null)
                {
                    for (int i = 0; i < fixedTextVariants.Length; i++)
                    {
                        SelectValues.Clear(ref fixedTextVariants[i]);
                    }
                }
                for (int i = 0; i < dynBuckets.Count; i++)
                {
                    NativeVariant k = dynBuckets[i].Key;
                    SelectValues.Clear(ref k);
                }
                for (int i = 0; i < rowStates.Count; i++)
                {
                    SelectValues.Clear(ref CollectionsMarshal.AsSpan(rowStates)[i].Value);
                }
                foreach (AggregateState[] cell in cellStates.Values)
                {
                    for (int a = 0; a < cell.Length; a++)
                    {
                        SelectValues.Clear(ref cell[a].Value);
                    }
                }
            }
        }

        private static bool HasDuplicateNumericFixedPivot(IReadOnlyList<BoundPivotInEntry> entries, int? pivotDaoType)
        {
            bool useFloatEquality = pivotDaoType is 6 or 7;
            var seenDec = new HashSet<decimal>();
            var seenDouble = new HashSet<double>();
            foreach (BoundPivotInEntry entry in entries)
            {
                if (entry.Kind is PivotInMatchKind.Number or PivotInMatchKind.NumberOrText)
                {
                    if (!useFloatEquality && entry.DecimalValue is decimal dv)
                    {
                        if (!seenDec.Add(dv))
                        {
                            return true;
                        }
                    }
                    else if (!seenDouble.Add(entry.NumValue))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static nint AllocBstr(string text) =>
            Bstrs.FromUnits(text.Length, text, static (dest, s) => s.AsSpan().CopyTo(dest));

        private bool FindOrInsertDynamicPivotBucket(
            in NativeVariant pivotVal,
            List<(NativeVariant Key, string Heading, int BucketIndex)> dynBuckets,
            ref bool headingTextMode,
            bool isGuidPivot,
            out int bucketIndex,
            out SqlFailure? failure)
        {
            failure = null;
            NativeVariant probe = pivotVal;
            NativeVariant ownedText = default;
            static bool IsDynamicPivotNumericMixVarType(ushort vt) => vt == (ushort)VarType.I4;
            try
            {
                if (headingTextMode && pivotVal.Vt is not ((ushort)VarType.Null or (ushort)VarType.Empty or (ushort)VarType.Bstr))
                {
                    if (!IsDynamicPivotNumericMixVarType(pivotVal.Vt))
                    {
                        bucketIndex = -1;
                        failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.MixedOrderTypes", "PIVOT over mixed heading types beyond Long and Text");
                        return false;
                    }
                    string h = CrosstabHeading.FormatRuntimeValue(pivotVal, plan.Context, out _);
                    ownedText = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = AllocBstr(h) };
                    probe = ownedText;
                }
                int lo = 0, hi = dynBuckets.Count;
                while (lo < hi)
                {
                    int mid = (lo + hi) / 2;
                    bool compared = isGuidPivot
                        ? RelationalOrder.TryCompareGuid(probe, dynBuckets[mid].Key, out int cmp)
                        : RelationalOrder.TryCompare(probe, dynBuckets[mid].Key, Collation, out cmp);
                    if (!compared)
                    {
                        // r-fix-expr-sql/pivot-headings-clean call 61: PIVOT IIf(ID Mod 2 = 0, PN, CStr(PN)) mixes Long (VT_I4)
                        // and BSTR values; promote dynamic pivot keys to heading text and merge/order by heading text.
                        bool mixedLongAndText = !isGuidPivot
                            && !headingTextMode
                            && ((pivotVal.Vt == (ushort)VarType.Bstr && IsDynamicPivotNumericMixVarType(dynBuckets[mid].Key.Vt))
                                || (dynBuckets[mid].Key.Vt == (ushort)VarType.Bstr && IsDynamicPivotNumericMixVarType(pivotVal.Vt)))
                            && dynBuckets.All(static b => b.Key.Vt is (ushort)VarType.Null or (ushort)VarType.Empty or (ushort)VarType.Bstr || IsDynamicPivotNumericMixVarType(b.Key.Vt));
                        if (mixedLongAndText)
                        {
                            headingTextMode = true;
                            for (int i = 0; i < dynBuckets.Count; i++)
                            {
                                (NativeVariant oldKey, string oldHeading, int oldIdx) = dynBuckets[i];
                                if (oldKey.Vt is not ((ushort)VarType.Null or (ushort)VarType.Empty or (ushort)VarType.Bstr))
                                {
                                    SelectValues.Clear(ref oldKey);
                                    NativeVariant textKey = new() { Vt = (ushort)VarType.Bstr, Pointer = AllocBstr(oldHeading) };
                                    dynBuckets[i] = (textKey, oldHeading, oldIdx);
                                }
                            }
                            dynBuckets.Sort((a, b) => RelationalOrder.TryCompare(a.Key, b.Key, Collation, out int c) ? c : 0);
                            return FindOrInsertDynamicPivotBucket(pivotVal, dynBuckets, ref headingTextMode, isGuidPivot, out bucketIndex, out failure);
                        }
                        bucketIndex = -1;
                        failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.MixedOrderTypes", "PIVOT over values the relational order does not rank");
                        return false;
                    }
                    if (cmp == 0)
                    {
                        bucketIndex = dynBuckets[mid].BucketIndex;
                        return true;
                    }
                    if (cmp < 0)
                    {
                        hi = mid;
                    }
                    else
                    {
                        lo = mid + 1;
                    }
                }
                string heading = CrosstabHeading.FormatRuntimeValue(pivotVal, plan.Context, out _);
                bucketIndex = dynBuckets.Count;
                dynBuckets.Insert(lo, (Copy(probe), heading, bucketIndex));
                return true;
            }
            finally
            {
                SelectValues.Clear(ref ownedText);
            }
        }

        private static unsafe int MatchFixedPivotBucket(
            in NativeVariant pivotVal,
            IReadOnlyList<BoundPivotInEntry> entries,
            NativeVariant[] textVariants,
            TextCollation? collation,
            bool isExtendedDateTimePivot,
            out SqlFailure? failure)
        {
            failure = null;
            bool isNull = pivotVal.Vt is (ushort)VarType.Null or (ushort)VarType.Empty;
            bool hasDecodedDt2 = false;
            ExtendedDateTimeValue decodedDt2 = default;
            if (!isNull && isExtendedDateTimePivot && pivotVal.Vt == (ushort)(VarType.Array | VarType.UI1) && pivotVal.Pointer != 0)
            {
                (int Lower, int Count)[] shape = SafeArrays.Shape(pivotVal.Pointer);
                if (shape.Length == 1 && shape[0].Count == ExtendedDateTimeCodec.PayloadBytes)
                {
                    byte* ptr = (byte*)SafeArrays.ElementPointer(pivotVal.Pointer, shape[0].Lower);
                    hasDecodedDt2 = ExtendedDateTimeCodec.TryDecode(new ReadOnlySpan<byte>(ptr, ExtendedDateTimeCodec.PayloadBytes), out decodedDt2);
                }
            }
            for (int i = 0; i < entries.Count; i++)
            {
                BoundPivotInEntry e = entries[i];
                switch (e.Kind)
                {
                    case PivotInMatchKind.Null:
                        if (isNull)
                        {
                            return i;
                        }
                        break;
                    case PivotInMatchKind.Boolean when !isNull:
                        if (pivotVal.Vt == (ushort)VarType.Bool)
                        {
                            if (((short)pivotVal.Int64 != 0) == e.BoolValue)
                            {
                                return i;
                            }
                        }
                        else if (pivotVal.Vt == (ushort)VarType.Decimal)
                        {
                            if ((OwnedVariant.ReadDecimal(pivotVal).ToDecimal() != 0m) == e.BoolValue)
                            {
                                return i;
                            }
                        }
                        else if (RelationalOrder.Number(pivotVal, out double bd) && (bd != 0) == e.BoolValue)
                        {
                            return i;
                        }
                        break;
                    case PivotInMatchKind.Date when !isNull:
                        if (pivotVal.Vt == (ushort)VarType.Date && pivotVal.Double == e.DateOaValue)
                        {
                            return i;
                        }
                        if (hasDecodedDt2
                            && ExtendedDateTimeCodec.TryFromOleDate(e.DateOaValue, out ExtendedDateTimeValue targetDt)
                            && decodedDt2.CompareTo(targetDt) == 0)
                        {
                            return i;
                        }
                        break;
                    case PivotInMatchKind.Number when !isNull:
                        if (MatchesFixedNumericPivot(pivotVal, e))
                        {
                            return i;
                        }
                        break;
                    case PivotInMatchKind.Text when !isNull:
                        if (pivotVal.Vt == (ushort)VarType.Bstr
                            && RelationalOrder.TryCompare(pivotVal, textVariants[i], collation, out int tc)
                            && tc == 0)
                        {
                            return i;
                        }
                        break;
                    case PivotInMatchKind.NumberOrText when !isNull:
                        if (pivotVal.Vt == (ushort)VarType.Bstr)
                        {
                            if (RelationalOrder.TryCompare(pivotVal, textVariants[i], collation, out int ntc) && ntc == 0)
                            {
                                return i;
                            }
                        }
                        else if (MatchesFixedNumericPivot(pivotVal, e))
                        {
                            return i;
                        }
                        break;
                }
            }
            return -1;
        }

        private static bool MatchesFixedNumericPivot(in NativeVariant pivotVal, BoundPivotInEntry entry)
        {
            if (pivotVal.Vt == (ushort)VarType.Decimal)
            {
                decimal pv = OwnedVariant.ReadDecimal(pivotVal).ToDecimal();
                return entry.DecimalValue is decimal dv ? pv == dv : (double)pv == entry.NumValue;
            }
            if (pivotVal.Vt == (ushort)VarType.I8 && entry.DecimalValue is decimal dvI8)
            {
                return (decimal)pivotVal.Int64 == dvI8;
            }
            return RelationalOrder.Number(pivotVal, out double nd) && nd == entry.NumValue;
        }

        /// <summary>
        /// Reusable probe and flat-slab key buffer for GROUP BY / TRANSFORM composite keys
        /// (D-STRING-1, RQ-PERF-01, The Plan §3.2, perf-text-borrowed-consumers): eliminates per-row
        /// string, byte[16], and encoded key byte[] allocations on duplicate-key hits.
        /// </summary>
        private struct GroupCompositeKeyStore : IDisposable
        {
            private byte[]? _probeBuf;
            internal byte[]? GuidBuf;
            internal char[]? TextScratch;
            private byte[]? _slab;
            private int _slabLen;
            private int[]? _offsets;
            private int[]? _hashes;
            private int[]? _buckets;
            private int[]? _bucketNext;
            private int _groupCount;

            public Span<byte> EnsureProbe(int minBytes)
            {
                int need = Math.Max(IndexKeys.MaxUnshortenedKey, minBytes);
                if (_probeBuf is null || _probeBuf.Length < need)
                {
                    if (_probeBuf is not null)
                    {
                        ArrayPool<byte>.Shared.Return(_probeBuf);
                        _probeBuf = null;
                    }
                    _probeBuf = ArrayPool<byte>.Shared.Rent(need);
                }
                return _probeBuf;
            }

            public ReadOnlySpan<byte> ProbeSpan(int len) => _probeBuf.AsSpan(0, len);

            public ReadOnlySpan<byte> KeyOf(int group)
            {
                int start = _offsets![group];
                int end = _offsets[group + 1];
                return _slab.AsSpan(start, end - start);
            }

            public int FindGroup(ReadOnlySpan<byte> key)
            {
                if (_buckets is null)
                {
                    return -1;
                }
                int hash = TextKeyHashIndex.HashBytes(key);
                int b = hash & (_buckets.Length - 1);
                for (int g = _buckets[b]; g != -1; g = _bucketNext![g])
                {
                    if (_hashes![g] == hash && KeyOf(g).SequenceEqual(key))
                    {
                        return g;
                    }
                }
                return -1;
            }

            public void AddKey(ReadOnlySpan<byte> key)
            {
                if (_buckets is null)
                {
                    _buckets = new int[16];
                    Array.Fill(_buckets, -1);
                    _slab = new byte[Math.Max(256, key.Length)];
                    _offsets = new int[16];
                    _hashes = new int[16];
                    _bucketNext = new int[16];
                }
                if (_slabLen + key.Length > _slab!.Length)
                {
                    Array.Resize(ref _slab, Math.Max(_slab.Length * 2, _slabLen + key.Length));
                }
                if (_groupCount + 1 >= _offsets!.Length)
                {
                    int newCap = _offsets.Length * 2;
                    Array.Resize(ref _offsets, newCap);
                    Array.Resize(ref _hashes, newCap);
                    Array.Resize(ref _bucketNext, newCap);
                }
                int groupId = _groupCount++;
                key.CopyTo(_slab.AsSpan(_slabLen));
                _slabLen += key.Length;
                _offsets[_groupCount] = _slabLen;
                int hash = TextKeyHashIndex.HashBytes(key);
                _hashes![groupId] = hash;
                if (_groupCount * 4 > _buckets.Length * 3)
                {
                    int newLen = _buckets.Length * 2;
                    int[] nextBuckets = new int[newLen];
                    Array.Fill(nextBuckets, -1);
                    int mask = newLen - 1;
                    for (int g = 0; g < _groupCount; g++)
                    {
                        int b = _hashes[g] & mask;
                        _bucketNext![g] = nextBuckets[b];
                        nextBuckets[b] = g;
                    }
                    _buckets = nextBuckets;
                }
                else
                {
                    int b = hash & (_buckets.Length - 1);
                    _bucketNext![groupId] = _buckets[b];
                    _buckets[b] = groupId;
                }
            }

            public readonly void SortGroupIds(List<int> sorted)
            {
                byte[]? slab = _slab;
                int[]? offsets = _offsets;
                if (slab is null || offsets is null)
                {
                    return;
                }
                CollectionsMarshal.AsSpan(sorted).Sort((a, b) =>
                {
                    int aStart = offsets[a];
                    int bStart = offsets[b];
                    return IndexKeys.Compare(
                        slab.AsSpan(aStart, offsets[a + 1] - aStart),
                        slab.AsSpan(bStart, offsets[b + 1] - bStart));
                });
            }

            public void Dispose()
            {
                if (_probeBuf is not null)
                {
                    ArrayPool<byte>.Shared.Return(_probeBuf);
                    _probeBuf = null;
                }
                if (TextScratch is not null)
                {
                    ArrayPool<char>.Shared.Return(TextScratch);
                    TextScratch = null;
                }
            }
        }

        private unsafe bool TryEncodeGroupCompositeKey(
            NativeVariant[] probe,
            int keys,
            DatabaseCollation? collation,
            VarType[] commonTypes,
            bool[] isGuidCols,
            byte?[] bareTypes,
            TextKeyExtent[] extents,
            ref GroupCompositeKeyStore keyStore,
            out int encodedLength)
        {
            encodedLength = 0;
            Span<(byte NativeType, TextKeyExtent Extent, int MaxBytes)> codecs = keys <= 16
                ? stackalloc (byte, TextKeyExtent, int)[keys]
                : new (byte, TextKeyExtent, int)[keys];
            int totalMaxBytes = 0;
            for (int k = 0; k < keys; k++)
            {
                NativeVariant kv = probe[k];
                var vt = (VarType)kv.Vt;
                VarType effective;
                if (vt == VarType.Null)
                {
                    effective = commonTypes[k];
                }
                else if (commonTypes[k] == VarType.Empty)
                {
                    commonTypes[k] = vt;
                    effective = vt;
                }
                else if (commonTypes[k] != vt)
                {
                    return false;
                }
                else
                {
                    effective = vt;
                }

                int units = 0;
                if (vt == VarType.Bstr)
                {
                    ReadOnlySpan<char> chars = Bstrs.Chars(kv.Pointer);
                    if (isGuidCols[k])
                    {
                        if (chars.Length < 8 || !chars.StartsWith("{guid ", StringComparison.OrdinalIgnoreCase) || !chars.EndsWith("}") || !Guid.TryParse(chars[6..^1], out _))
                        {
                            return false;
                        }
                    }
                    else
                    {
                        units = extents[k] == TextKeyExtent.IndexedPrefix ? Math.Min(chars.Length, 255) : chars.Length;
                    }
                }
                else if (vt == (VarType.Array | VarType.UI1))
                {
                    if (kv.Pointer == 0 || bareTypes[k] is not (NativeTypes.Binary or NativeTypes.ExtendedDateTime))
                    {
                        return false;
                    }
                    (int Lower, int Count)[] shape = SafeArrays.Shape(kv.Pointer);
                    if (shape.Length != 1
                        || (bareTypes[k] == NativeTypes.Binary && shape[0].Count == 0)
                        || (bareTypes[k] == NativeTypes.ExtendedDateTime && shape[0].Count != 42))
                    {
                        return false;
                    }
                    units = shape[0].Count;
                }

                if (!TryResolveCompositeFieldCodec(effective, isGuidCols[k], bareTypes[k], collation, units, out byte nt, out int mb))
                {
                    return false;
                }
                codecs[k] = (nt, extents[k], mb);
                totalMaxBytes += mb;
            }

            Span<byte> scratch = keyStore.EnsureProbe(totalMaxBytes);
            int pos = 0;
            for (int k = 0; k < keys; k++)
            {
                (byte nt, TextKeyExtent ext, int mb) = codecs[k];
                if (!TryWriteCompositeKeyField(scratch[pos..], probe[k], nt, ext, mb, collation, ascending: true, ref keyStore.GuidBuf, ref keyStore.TextScratch, out int written))
                {
                    return false;
                }
                pos += written;
            }
            encodedLength = IndexKeys.FinishComposite(scratch, pos);
            return true;
        }

        private bool TryResortGroupsRelational(List<int> sorted, int keys, out SqlFailure? failure)
        {
            failure = null;
            for (int i = 1; i < sorted.Count; i++)
            {
                int g = sorted[i];
                int j = i - 1;
                while (j >= 0)
                {
                    int cmp = 0;
                    for (int k = 0; k < keys && cmp == 0; k++)
                    {
                        bool ok = IsGuidGroupKey(k)
                            ? RelationalOrder.TryCompareGuid(_slots[(g * _slotWidth) + k], _slots[(sorted[j] * _slotWidth) + k], out cmp)
                            : plan.KeyMemoPrefix[k]
                                ? RelationalOrder.TryComparePrefix(_slots[(g * _slotWidth) + k], _slots[(sorted[j] * _slotWidth) + k], Collation, 255, out cmp)
                                : RelationalOrder.TryCompare(_slots[(g * _slotWidth) + k], _slots[(sorted[j] * _slotWidth) + k], Collation, out cmp);
                        if (!ok)
                        {
                            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.MixedOrderTypes", "GROUP BY over values the relational order does not rank");
                            return false;
                        }
                    }
                    if (cmp >= 0)
                    {
                        break;
                    }
                    sorted[j + 1] = sorted[j];
                    j--;
                }
                sorted[j + 1] = g;
            }
            return true;
        }

        private bool IsAscendingGroupKeyPrefix()
        {
            if (plan.Order.Count == 0 || plan.Order.Count > plan.Keys.Count)
            {
                return false;
            }
            for (int i = 0; i < plan.Order.Count; i++)
            {
                OrderKey o = plan.Order[i];
                if (o.Descending || o.Program.BareSlot != i)
                {
                    return false;
                }
            }
            return true;
        }

        private static bool CanElideDerivedOrderForAggregate(BoundSelect plan, ResultKind kind) =>
            plan.Grouped
            && !plan.IsCrosstab
            && plan.Where is null
            && plan.Aggregates.Count > 0
            && plan.Tree is null
            && plan.Sources.Count == 1
            && plan.Sources[0].Subquery is { Order.Count: > 0, Top: null, Grouped: false, Predicate: SelectPredicate.All, Arms: null, Tree: null, Sources.Count: 1 } inner
            && inner.Sources[0].Subquery is null
            && inner.Order.All(static o => o.Program.BareField is not null)
            && (plan.Keys.Count == 0
                || (kind == ResultKind.Snapshot
                    && plan.Having is null
                    && plan.Top is null
                    && inner.Where is null
                    && !plan.Aggregates.Any(static a => a.Kind is AggregateKind.First or AggregateKind.Last)));

        private static void ClearProbe(NativeVariant[] probe, int count)
        {
            for (int k = 0; k < count; k++)
            {
                SelectValues.Clear(ref probe[k]);
            }
        }

        private readonly ref struct AggregateListScope(List<AggregateState> states)
        {
            public void Dispose()
            {
                Span<AggregateState> span = CollectionsMarshal.AsSpan(states);
                for (int i = 0; i < span.Length; i++)
                {
                    SelectValues.Clear(ref span[i].Value);
                }
            }
        }

        [StructLayout(LayoutKind.Auto)]
        private struct AggregateState
        {
            public long Count;
            public double Sum;
            public double SumSquares;
            public long Money;
            public long MoneySquares;
            public decimal DecimalSum;
            public decimal DecimalSumSquares;
            public NativeVariant Value;
            public bool Seen;
            public bool SpellingAmbiguous;
        }

        private bool Step(AggregateSpec a, ref AggregateState s, HashSet<ColumnDescriptor>? mixedBigIntSumColumns, ref SqlFailure? unprobedMixedBigInt, out SqlFailure? failure)
        {
            failure = null;
            if (a.Kind == AggregateKind.CountRows)
            {
                s.Count++;
                return true;
            }
            BoundExpression argument = a.Argument!;
            if (!argument.Evaluate(this))
            {
                failure = At(argument.LastFailure!);
                return false;
            }
            NativeVariant v = argument.Value;
            bool isNull = v.Vt == (ushort)VarType.Null;
            if (a.SourceColumn is { TypeCode: NativeTypes.Numeric, CalculatedResultType: null, NumericPrecision: 38, NumericScale: 0 }
                && a.Kind is AggregateKind.Sum or AggregateKind.Min or AggregateKind.Max)
            {
                // r-dec-read/{accdb,mdb}-daofield-{dao-put,sql-literal} (calls 186, 97): SELECT SUM(N), MAX(N), MIN(N)
                // over non-null rows of a DAO CreateField(20) Precision-38 Scale-0 Decimal column fails 3464 at open;
                // r-dec-read/{accdb,mdb}-daofield-ado-put (call 181): 0 matching rows succeed with (Null, Null, Null).
                // Isolated MIN/MAX over non-null rows or rows with Null N have no deciding record and stay refused.
                if (isNull)
                {
                    failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.AggregateArgumentType", $"{a.Kind} over Precision-38 Scale-0 Decimal with Null row: no recorded rule");
                    return false;
                }
                if (a.Kind == AggregateKind.Sum)
                {
                    failure = SqlFailure.Ace(SqlPhase.Open, 3464, SqlMessages.DataTypeMismatch);
                    return false;
                }
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.AggregateArgumentType", $"{a.Kind} over non-null Precision-38 Scale-0 Decimal without preceding SUM: no recorded rule");
                return false;
            }
            switch (a.Kind)
            {
                case AggregateKind.Count:
                    s.Count += isNull ? 0 : 1;
                    break;
                case AggregateKind.Sum or AggregateKind.Avg when !isNull:
                    if (a.Kind == AggregateKind.Sum && mixedBigIntSumColumns is not null && a.SourceColumn is { } col
                        && mixedBigIntSumColumns.Contains(col) && v.Vt == (ushort)VarType.I8)
                    {
                        long raw = v.Int64;
                        // evidence/r-q48-ado-batch-edits/bi-agg-g5-isolate-accdb: G1 {0,1,2^31-1,Null} and G2 {2^31-1,2^31}
                        // succeed; G5 {MinValue,MaxValue}, G6 {MinValue}, and G9 {MinValue+1,MaxValue} fail 6 (Overflow).
                        // evidence/r-q100-ready-gate/expr-agg-types-and-indexed-like-accdb (c4f1f292cf.a1 calls 86-88):
                        // {-50, 100, 3000000000, Null} succeeds with Sum/Avg/Min/Max/First/Last/StDev/Var.
                        // Values outside [-50, 3000000000] (other than MinValue/MinValue+1) were not probed in mixed
                        // SUM+MIN/MAX; defer that refusal until after scanning so any recorded MinValue/MinValue+1 row
                        // in the same query still raises 6 regardless of scan order.
                        if (raw is long.MinValue or (long.MinValue + 1))
                        {
                            failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                            return false;
                        }
                        if (raw is < -50L or > 3000000000L)
                        {
                            unprobedMixedBigInt ??= SqlFailure.Open(
                                SqlPhase.Open,
                                "NotModelled.BigIntMixedAggregateThreshold",
                                $"SUM({col.Name}) co-occurring with MIN/MAX({col.Name}) over BIGINT value {raw} outside recorded passing range [-50, 3000000000] (r-q48-ado-batch-edits/bi-agg-g5-isolate-accdb, r-q100-ready-gate/expr-agg-types-and-indexed-like-accdb)");
                        }
                    }
                    s.Seen = true;
                    s.Count++;
                    if (a.Result == VarType.Currency)
                    {
                        long moneyValue;
                        if (v.Vt == (ushort)VarType.Currency)
                        {
                            moneyValue = v.Int64;
                        }
                        else if (v.Vt is (ushort)VarType.I4 or (ushort)VarType.I2 or (ushort)VarType.UI1 or (ushort)VarType.Bool
                            && SqlParameters.Convert(v, ScalarOperation.CCur, plan.Context, out NativeVariant converted)
                            && converted.Vt == (ushort)VarType.Currency)
                        {
                            // evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr (354891b4ce.a1 calls 182, 189):
                            // Sum(IIf(Flag = 1, C_Cur, 0)) evaluates false rows as VT_I4 0 and coerces to Currency.
                            moneyValue = converted.Int64;
                        }
                        else
                        {
                            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.AggregateArgumentType", "a Currency Sum or Avg over a value that is not VT_CY");
                            return false;
                        }
                        long next;
                        try
                        {
                            next = checked(s.Money + moneyValue);
                        }
                        catch (OverflowException)
                        {
                            // SQL-AGG: Sum(Currency) overflows at open (error 6) when a group exceeds the range; PAR-FOLD: so
                            // does Avg(Currency), whenever the running total leaves the range (r-par-1/fold-currency-avg-minmax
                            // g 1, 2, 4, 5, 6, 11, 12).
                            failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                            return false;
                        }
                        s.Money = next;
                    }
                    else if (a.Result == VarType.Decimal || a.DecimalSumToDouble)
                    {
                        if (v.Vt != (ushort)VarType.Decimal)
                        {
                            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.AggregateArgumentType", "a Decimal Sum or Avg over a value that is not VT_DECIMAL");
                            return false;
                        }
                        decimal d = OwnedVariant.ReadDecimal(v).ToDecimal();
                        decimal next;
                        try
                        {
                            next = s.Count == 1 ? d : checked(s.DecimalSum + d);
                        }
                        catch (OverflowException)
                        {
                            if (a.DecimalSumToDouble)
                            {
                                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.DecimalSumOverflow", "overflow of DECIMAL(28,20) Sum(x * 1) or Avg(x) is not recorded");
                                return false;
                            }
                            // r-q53-conv-abspos-subq-loc/groupby-expr-decagg-dao-*, subq-grp-decagg-ado-*:
                            // Decimal Sum/Avg exceeding 96-bit Decimal range overflows (6 DAO / 0x80040E57 ADO) at open.
                            failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                            return false;
                        }
                        s.DecimalSum = next;
                    }
                    else
                    {
                        double d;
                        if (v.Vt == (ushort)VarType.Bstr)
                        {
                            if (a.SourceColumn?.TypeCode == NativeTypes.Text)
                            {
                                // evidence/r-q100-ready-gate/expr-agg-types-and-indexed-like-accdb (c4f1f292cf.a1 calls 98-99):
                                // Sum(S)/Avg(S) over a bare Text column containing non-numeric text fails 3464;
                                // whether numeric-only bare Text columns parse or still fail 3464 is unrecorded.
                                if (!SqlParameters.Convert(v, ScalarOperation.CDbl, plan.Context, out _))
                                {
                                    failure = SqlFailure.Ace(SqlPhase.Open, 3464, SqlMessages.DataTypeMismatch);
                                    return false;
                                }
                                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.AggregateArgumentType", $"{a.Kind} over numeric text in bare Text column '{a.SourceColumn.Name}' is not recorded");
                                return false;
                            }
                            // r-sql-1/agg-arg-kinds call 6: Sum('3') parses numeric text as Double.
                            if (!SqlParameters.Convert(v, ScalarOperation.CDbl, plan.Context, out NativeVariant converted))
                            {
                                failure = SqlFailure.Ace(SqlPhase.Open, 3464, SqlMessages.DataTypeMismatch);
                                return false;
                            }
                            d = converted.Double;
                        }
                        else if (v.Vt == (ushort)VarType.Decimal && a.FloatingInput)
                        {
                            // evidence/r-q75-lab-ready-gate/maketable-computed-join-aggs-and-derived-join-accdb (f3a72f48de.a1 call 53):
                            // SUM(C.Val * 1.5) yields VT_DECIMAL per row and accumulates into Double.
                            d = (double)OwnedVariant.ReadDecimal(v).ToDecimal();
                        }
                        else if (!RelationalOrder.Number(v, out d))
                        {
                            // An expression whose static type is Long or Double evaluating to another type (a Decimal) is not recorded.
                            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.AggregateArgumentType", $"a Double Sum or Avg over a VARIANT type {v.Vt} value");
                            return false;
                        }
                        s.Sum += d; // PAR-FOLD: a strictly sequential sum in feed order
                        if (double.IsInfinity(s.Sum))
                        {
                            // r-sql-13b/agg-sum-boundary: a Double Sum or Avg beyond the range is error 6 at open (SQL-AGG: none below 1E308).
                            failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                            return false;
                        }
                    }
                    break;
                case AggregateKind.Var or AggregateKind.VarP or AggregateKind.StDev or AggregateKind.StDevP when !isNull:
                    s.Seen = true;
                    s.Count++;
                    if ((a.SourceColumn?.CalculatedResultType ?? a.SourceColumn?.TypeCode) == NativeTypes.Currency)
                    {
                        if (v.Vt != (ushort)VarType.Currency)
                        {
                            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.AggregateArgumentType", "a Currency statistical aggregate over a value that is not VT_CY");
                            return false;
                        }
                        // r-par-1/fold-currency-var-stdev, r-fix-expr-sql/agg-stat-argument-types-renamed:
                        // Currency variance squares and sums in VT_CY (underflowing 0.0001^2 to 0, overflowing |x| > ~3.037e7 with error 6).
                        ScalarOutcome mul = ScalarKernel.Apply(
                            ScalarDescriptor.Binary(ScalarOperation.Multiply, 0, OperandContract.Expression, OperandContract.Expression),
                            v,
                            v,
                            plan.Context);
                        if (!mul.Succeeded || mul.Value.Vt != (ushort)VarType.Currency)
                        {
                            failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                            return false;
                        }
                        try
                        {
                            s.Money = checked(s.Money + v.Int64);
                            s.MoneySquares = checked(s.MoneySquares + mul.Value.Int64);
                        }
                        catch (OverflowException)
                        {
                            failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                            return false;
                        }
                    }
                    else if (a.SourceColumn?.TypeCode == NativeTypes.Numeric)
                    {
                        if (v.Vt != (ushort)VarType.Decimal)
                        {
                            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.AggregateArgumentType", "a Decimal statistical aggregate over a value that is not VT_DECIMAL");
                            return false;
                        }
                        // r-par-1/fold-decimal-avg-var-forms, r-fix-expr-sql/fold-decimal-avg-var-forms:
                        // Decimal variance squares and sums in 96-bit Decimal (overflowing error 6 when x^2 or running sum leaves range).
                        decimal d = OwnedVariant.ReadDecimal(v).ToDecimal();
                        try
                        {
                            decimal sq = checked(d * d);
                            s.DecimalSum = s.Count == 1 ? d : checked(s.DecimalSum + d);
                            s.DecimalSumSquares = s.Count == 1 ? sq : checked(s.DecimalSumSquares + sq);
                        }
                        catch (OverflowException)
                        {
                            failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                            return false;
                        }
                    }
                    else
                    {
                        double dx;
                        double sq;
                        if (v.Vt == (ushort)VarType.R4)
                        {
                            // r-par-1/fold-single-groups calls 65..115: Single squares in VT_R4 (underflowing 1e-45^2 to 0,
                            // rounding 0.1f^2 in float32), widening to VT_R8 when Single overflows (3.4e38^2), then sums in Double.
                            float fx = BitConverter.Int32BitsToSingle((int)v.Int64);
                            dx = fx;
                            float sqf = fx * fx;
                            sq = float.IsInfinity(sqf) ? dx * dx : sqf;
                        }
                        else if (v.Vt == (ushort)VarType.Bstr)
                        {
                            // r-sql-13b/agg-stat-argument-types calls 105, 115: numeric text converts to Double; non-numeric fails 3464.
                            if (!SqlParameters.Convert(v, ScalarOperation.CDbl, plan.Context, out NativeVariant converted))
                            {
                                failure = SqlFailure.Ace(SqlPhase.Open, 3464, SqlMessages.DataTypeMismatch);
                                return false;
                            }
                            dx = converted.Double;
                            sq = dx * dx;
                        }
                        else if (RelationalOrder.Number(v, out dx))
                        {
                            sq = dx * dx;
                        }
                        else
                        {
                            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.AggregateArgumentType", $"a statistical aggregate over a VARIANT type {v.Vt} value");
                            return false;
                        }
                        s.Sum += dx;
                        s.SumSquares += sq;
                        if (double.IsInfinity(s.Sum) || double.IsInfinity(s.SumSquares))
                        {
                            // r-q-expr-sql/agg-var-recurrence g7 (1e154): squares leaving Double range fail Overflow (6) at open.
                            failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                            return false;
                        }
                    }
                    break;
                case AggregateKind.Min or AggregateKind.Max when !isNull:
                    if (!s.Seen)
                    {
                        s.Value = Copy(v);
                        s.Seen = true;
                        break;
                    }
                    bool compared = (a.FieldType == 15 || a.SourceColumn?.TypeCode == NativeTypes.Guid)
                        ? RelationalOrder.TryCompareGuid(v, s.Value, out int c)
                        : RelationalOrder.TryCompare(v, s.Value, Collation, out c);
                    if (!compared)
                    {
                        failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.MixedOrderTypes", "Min or Max over values the relational order does not rank");
                        return false;
                    }
                    if (a.Kind == AggregateKind.Min ? c < 0 : c > 0)
                    {
                        Replace(ref s.Value, v);
                        s.SpellingAmbiguous = false;
                    }
                    else if (c == 0 && !Same(v, s.Value))
                    {
                        if (a.FieldType != 12 && v.Vt == (ushort)VarType.Bstr && s.Value.Vt == (ushort)VarType.Bstr)
                        {
                            ReadOnlySpan<char> sv = Bstrs.Chars(s.Value.Pointer);
                            ReadOnlySpan<char> vv = Bstrs.Chars(v.Pointer);
                            if (a.Kind == AggregateKind.Min && sv.Length == 0 && vv.Length == 1 && vv[0] == ' ')
                            {
                                // r-sql-13b/agg-min-max-text (#5, #25, #35): Min over "" followed by " " returns " ".
                                Replace(ref s.Value, v);
                                s.SpellingAmbiguous = false;
                                break;
                            }
                            if (EqualsMinMaxFirstRowSpelling(sv, vv, allowAeLigature: IsGeneralCollation()))
                            {
                                // r-sql-13b/agg-min-max-text (#5/#15/#25/#35: 'a'/'A', 'b'/'B') and
                                // r-q-expr-sql/eq-repr-order (#29/#84/#139: 'ae'/'æ'/'AE'):
                                // Min and Max on non-Memo Text keep the first-seen spelling for ASCII case and æ/ae ligature.
                                break;
                            }
                            if (IsGeneralCollation() && Collation is not null)
                            {
                                // r-def-expr-sql/str-group-distinct-order-union call 56 (SELECT Min(T) AS a, Max(T) AS b FROM Tx):
                                // Min keeps first-seen "\u0000" across equal empty-weight spellings;
                                // Max keeps first-seen Kana character ("\u30A2") against equal Hiragana ("\u3042").
                                if (a.Kind == AggregateKind.Min
                                    && sv.Length == 1
                                    && sv[0] == '\0'
                                    && Collation.TryCompare(sv, ReadOnlySpan<char>.Empty, out int svEmptyCmp)
                                    && svEmptyCmp == 0)
                                {
                                    break;
                                }
                                if (a.Kind == AggregateKind.Max && sv.Length == 1 && vv.Length == 1 && IsKana(sv[0]) && IsKana(vv[0]))
                                {
                                    break;
                                }
                            }
                        }
                        // Mark an unrecorded equal-collation tie on the running extremum; if no strictly better value
                        // later replaces it, Finish refuses with NotModelled.MinMaxSpelling (so transient ties like
                        // "ß"/"ss" before "ア" in r-def-expr-sql/str-group-distinct-order-union call 56 do not force
                        // premature refusal while unrecorded final extrema stay refused).
                        s.SpellingAmbiguous = true;
                    }
                    break;
                case AggregateKind.First when !s.Seen:
                    s.Value = Copy(v);
                    s.Seen = true;
                    break;
                case AggregateKind.Last:
                    Replace(ref s.Value, v);
                    s.Seen = true;
                    break;
            }
            return true;
        }

        private static void Replace(ref NativeVariant slot, in NativeVariant value)
        {
            SelectValues.Clear(ref slot);
            slot = Copy(value);
        }

        private static bool Exceeds28Digits(decimal value)
        {
            Span<int> bits = stackalloc int[4];
            decimal.GetBits(value, bits);
            uint hi = (uint)bits[2];
            uint mid = (uint)bits[1];
            uint lo = (uint)bits[0];
            // 10^28 = 0x204FCE5E_3E250261_10000000: 29 decimal digits in 96-bit Decimal exceeds ACE's 28-digit ceiling (3761).
            return hi > 0x204FCE5Eu
                || (hi == 0x204FCE5Eu && (mid > 0x3E250261u || (mid == 0x3E250261u && lo >= 0x10000000u)));
        }

        private NativeVariant Finish(AggregateSpec a, ref AggregateState s, out SqlFailure? failure)
        {
            failure = null;
            switch (a.Kind)
            {
                case AggregateKind.CountRows or AggregateKind.Count:
                    // A-04 §§3.2, 6.5 (D-LARGE-6, N11): checked 64-bit count bounded to signed 32-bit int.MaxValue.
                    if (s.Count > int.MaxValue)
                    {
                        failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                        return ScalarLiterals.Null;
                    }
                    return new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)(int)s.Count };
                case AggregateKind.Sum when s.Seen && a.Result == VarType.Decimal:
                    if (Exceeds28Digits(s.DecimalSum))
                    {
                        // r-fix-expr-sql/fold-decimal-28-digits: 29-digit sum within 96 bits fails 3761 at open.
                        failure = SqlFailure.Ace(SqlPhase.Open, 3761, SqlMessages.DecimalPrecisionTooSmall);
                        return ScalarLiterals.Null;
                    }
                    return OwnedVariant.DecimalCell(DecimalValue.FromDecimal(s.DecimalSum));
                case AggregateKind.Sum when s.Seen && a.DecimalSumToDouble:
                    return new NativeVariant { Vt = (ushort)VarType.R8, Double = (double)s.DecimalSum };
                case AggregateKind.Sum when s.Seen:
                    return a.Result == VarType.Currency ? new NativeVariant { Vt = (ushort)VarType.Currency, Int64 = s.Money } : new NativeVariant { Vt = (ushort)VarType.R8, Double = s.Sum };
                case AggregateKind.Avg when s.Seen && a.DecimalSumToDouble:
                    // r-fix-expr-sql/fold-decimal-avg-var-forms (04deca2ebd.a1 calls 306, 396, 486):
                    // Avg(x) over DECIMAL(28, 20) computes the exact Decimal quotient and publishes VT_R8 (1, 0.2, 0.5).
                    if (Exceeds28Digits(s.DecimalSum))
                    {
                        failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.DecimalSumOverflow", "overflow of DECIMAL(28,20) Avg(x) beyond 28 digits is not recorded");
                        return ScalarLiterals.Null;
                    }
                    return new NativeVariant { Vt = (ushort)VarType.R8, Double = (double)(s.DecimalSum / s.Count) };
                case AggregateKind.Avg when s.Seen && a.Result == VarType.Decimal:
                    {
                        if (Exceeds28Digits(s.DecimalSum))
                        {
                            // r-fix-expr-sql/fold-decimal-avg-var-forms call 97: AVG fails 3761 when the running sum before
                            // division exceeds 28 decimal digits (10^28), even though the value fits in 96 bits.
                            failure = SqlFailure.Ace(SqlPhase.Open, 3761, SqlMessages.DecimalPrecisionTooSmall);
                            return ScalarLiterals.Null;
                        }
                        // r-q53-conv-abspos-subq-loc/groupby-expr-decagg-dao-*, subq-grp-decagg-ado-*, r-fix-expr-sql/fold-decimal-avg-var-forms:
                        // full 96-bit oleaut32 VarDiv quotient with trailing-zero stripping (up to 29 significant digits, e.g.
                        // 1.5 scale 1, 25.571442857142857142857142857 scale 27, 1.3333333333333333333333333333 scale 28).
                        NativeVariant sumVar = OwnedVariant.DecimalCell(DecimalValue.FromDecimal(s.DecimalSum));
                        NativeVariant countVar = OwnedVariant.DecimalCell(DecimalValue.FromDecimal(s.Count));
                        ScalarOutcome div = ScalarKernel.Apply(
                            ScalarDescriptor.Binary(ScalarOperation.Divide, 0, OperandContract.Expression, OperandContract.Expression),
                            sumVar,
                            countVar,
                            plan.Context);
                        if (!div.Succeeded)
                        {
                            ScalarFailure df = div.Failure;
                            failure = df.Kind == ScalarFailureKind.NotModelled
                                ? SqlFailure.Open(SqlPhase.Open, $"NotModelled.{df.Case}", df.Describe())
                                : SqlFailure.Ace(SqlPhase.Open, df.Number, AceError.Describe(df.Number));
                            return ScalarLiterals.Null;
                        }
                        return div.Value;
                    }
                case AggregateKind.Avg when s.Seen && a.Result == VarType.Currency:
                    // PAR-FOLD (r-par-1/fold-currency-avg-minmax): the exact Currency total as a Double, divided by the count
                    // in Double and rounded back to Currency. g 3 [-1, 1, 922337203685477.5807] gives 307445734561825.875
                    // (the total's Double 922337203685477.625 / 3, call 25), not the exact 307445734561825.8602; g 9
                    // [0.0001, 0.0002] gives 0.0001 (0.0003 / 2 in Double lies below the half, call 85), not the decimal
                    // half-even 0.0002; g 7, 8, 10 give 0.0002, 0.3333, 100000000.0002 (calls 65, 75, 95).
                    if (!TryCurrencyOf((s.Money / 10000.0) / s.Count, out long money))
                    {
                        // A quotient beyond the Currency range (possible only within a unit of the limits) is not recorded.
                        failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.AvgCurrencyRange", "Avg(Currency) whose Double quotient rounds outside the Currency range");
                        return ScalarLiterals.Null;
                    }
                    return new NativeVariant { Vt = (ushort)VarType.Currency, Int64 = money };
                case AggregateKind.Avg when s.Seen:
                    return new NativeVariant { Vt = (ushort)VarType.R8, Double = s.Sum / s.Count };
                case AggregateKind.Var or AggregateKind.VarP or AggregateKind.StDev or AggregateKind.StDevP when s.Seen:
                    {
                        if (s.Count == 1)
                        {
                            // qualified.md SQL-AGG, r-sql-1/agg-single, r-sql-13b/agg-stat-argument-types call 5:
                            // for n = 1, Var and StDev are Null; VarP and StDevP are 0.
                            return a.Kind is AggregateKind.Var or AggregateKind.StDev
                                ? ScalarLiterals.Null
                                : new NativeVariant { Vt = (ushort)VarType.R8, Double = 0.0 };
                        }
                        bool sample = a.Kind is AggregateKind.Var or AggregateKind.StDev;
                        double variance;
                        if ((a.SourceColumn?.CalculatedResultType ?? a.SourceColumn?.TypeCode) == NativeTypes.Currency)
                        {
                            // r-par-1/fold-currency-var-stdev, r-fix-expr-sql/agg-stat-argument-types-renamed
                            NativeVariant cySum = new() { Vt = (ushort)VarType.Currency, Int64 = s.Money };
                            ScalarOutcome sqSum = ScalarKernel.Apply(
                                ScalarDescriptor.Binary(ScalarOperation.Multiply, 0, OperandContract.Expression, OperandContract.Expression),
                                cySum,
                                cySum,
                                plan.Context);
                            if (!sqSum.Succeeded || sqSum.Value.Vt != (ushort)VarType.Currency)
                            {
                                failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                                return ScalarLiterals.Null;
                            }
                            long diff;
                            try
                            {
                                diff = checked(checked(s.Count * s.MoneySquares) - sqSum.Value.Int64);
                            }
                            catch (OverflowException)
                            {
                                failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                                return ScalarLiterals.Null;
                            }
                            double n = s.Count;
                            double num = Math.Abs(diff / 10000.0);
                            variance = sample ? num / (n * (n - 1.0)) : num / (n * n);
                        }
                        else if (a.SourceColumn?.TypeCode == NativeTypes.Numeric)
                        {
                            // r-par-1/fold-decimal-avg-var-forms (FD scale 4), r-fix-expr-sql/fold-decimal-avg-var-forms (FD0 scale 0, FD20 scale 20):
                            // Decimal variance squares and sums in 96-bit Decimal. For FD/FD0 (scale <= 14), sum stays exact Decimal;
                            // for FD20 (scale 20, where Avg also drops to VT_R8), sum rounds through Double/VarDecFromR8 (FD20 g1 -> 2E-20, g2 -> 0.01).
                            try
                            {
                                decimal n = s.Count;
                                decimal sumForSquare = s.DecimalSum;
                                if (a.SourceColumn.NumericScale == 20)
                                {
                                    NativeVariant r8 = new() { Vt = (ushort)VarType.R8, Double = (double)s.DecimalSum };
                                    if (!OwnedVariant.TryChangeScalar(&r8, VarType.Decimal, plan.Context.Lcid, out NativeVariant decFromR8, out _))
                                    {
                                        failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                                        return ScalarLiterals.Null;
                                    }
                                    sumForSquare = OwnedVariant.ReadDecimal(decFromR8).ToDecimal();
                                }
                                decimal num = Math.Abs(checked(checked(n * s.DecimalSumSquares) - checked(sumForSquare * sumForSquare)));
                                // evidence/r-q100-ready-gate/expr-agg-types-and-indexed-like-accdb (c4f1f292cf.a1 calls 82[6].3, 82[7].3),
                                // r-par-1/fold-decimal-avg-var-forms (FD), r-fix-expr-sql/fold-decimal-avg-var-forms (FD0, FD20):
                                // Decimal Var/StDev divides in 96-bit Decimal via OLEAUT32 VarDiv (which strips trailing zeros,
                                // e.g. FD20 g=1 -> 2E-20 scale 20 rather than scale 28) and converts to Double via VarR8FromDec
                                // (VariantChangeTypeEx VT_DECIMAL -> VT_R8), matching FD g=1..3 [9c59ed9e9b923b45], FD20 g=1 [2E-20],
                                // and r-q100 [aaaaaaaaaae06540 / 712120c986752a40] bit-for-bit.
                                decimal denom = sample ? checked(n * (n - 1m)) : checked(n * n);
                                NativeVariant numVar = OwnedVariant.DecimalCell(DecimalValue.FromDecimal(num));
                                NativeVariant denomVar = OwnedVariant.DecimalCell(DecimalValue.FromDecimal(denom));
                                ScalarOutcome div = ScalarKernel.Apply(
                                    ScalarDescriptor.Binary(ScalarOperation.Divide, 0, OperandContract.Expression, OperandContract.Expression),
                                    numVar,
                                    denomVar,
                                    plan.Context);
                                if (!div.Succeeded)
                                {
                                    failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                                    return ScalarLiterals.Null;
                                }
                                NativeVariant decQuotient = div.Value;
                                if (!OwnedVariant.TryChangeScalar(&decQuotient, VarType.R8, plan.Context.Lcid, out NativeVariant r8Var, out _))
                                {
                                    failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                                    return ScalarLiterals.Null;
                                }
                                variance = r8Var.Double;
                            }
                            catch (OverflowException)
                            {
                                failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                                return ScalarLiterals.Null;
                            }
                        }
                        else
                        {
                            // qualified.md SQL-AGG-NUMERIC (r-q-expr-sql/agg-var-recurrence, r-fix-expr-sql/agg-numeric-per-group,
                            // r-par-1/fold-double-large-var, fold-double-routes-var-minmax, fold-single-groups):
                            // single-pass IEEE Double recurrence |n*sum(x^2) - (sum(x))^2| / (n*(n-1)) or / n^2.
                            double n = s.Count;
                            double raw = (n * s.SumSquares) - (s.Sum * s.Sum);
                            if (double.IsInfinity(raw) || double.IsNaN(raw))
                            {
                                failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                                return ScalarLiterals.Null;
                            }
                            double num = Math.Abs(raw);
                            variance = sample ? num / (n * (n - 1.0)) : num / (n * n);
                        }
                        if (double.IsInfinity(variance) || double.IsNaN(variance))
                        {
                            failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                            return ScalarLiterals.Null;
                        }
                        double result = a.Kind is AggregateKind.StDev or AggregateKind.StDevP ? Math.Sqrt(variance) : variance;
                        return new NativeVariant { Vt = (ushort)VarType.R8, Double = result };
                    }
                case AggregateKind.Min or AggregateKind.Max or AggregateKind.First or AggregateKind.Last when s.Seen:
                    if (s.SpellingAmbiguous)
                    {
                        SelectValues.Clear(ref s.Value);
                        failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.MinMaxSpelling", "Min or Max over values equal in the sort order but spelled differently");
                        return ScalarLiterals.Null;
                    }
                    NativeVariant v = s.Value;
                    s.Value = default;
                    if (a.Kind == AggregateKind.Min
                        && a.FieldType == 10
                        && v.Vt == (ushort)VarType.Bstr
                        && Bstrs.Chars(v.Pointer).IsEmpty)
                    {
                        // evidence/r-ado-1b/fields-meta-expressions (r-ado-1b.fields-meta-expressions.79b112b382.a1.json
                        // seq 586 programPath "55[0].1[3].0" x1s, seq 716 programPath "72[0].1[3].0" x1c):
                        // ungrouped Min(S) over a bare non-calculated Text column whose minimum non-Null value is
                        // zero-length "" returns VT_NULL (consistent with r-sql-13b/agg-min-max-text where "" is
                        // replaced by " " in Min). Neighbours (GROUP BY, TRANSFORM, Text expressions, derived/calculated
                        // Text) have no record where "" wins Min and stay refused by name.
                        SelectValues.Clear(ref v);
                        if (plan.Keys.Count == 0
                            && plan.Crosstab is null
                            && a.SourceColumn is { TypeCode: NativeTypes.Text, CalculatedResultType: null })
                        {
                            return ScalarLiterals.Null;
                        }
                        failure = SqlFailure.Open(
                            SqlPhase.Open,
                            "NotModelled.MinEmptyText",
                            "Min() returning empty string outside an ungrouped bare Text column is not recorded (evidence/r-ado-1b/fields-meta-expressions)");
                        return ScalarLiterals.Null;
                    }
                    if (a.Result == VarType.I4 && v.Vt == (ushort)VarType.UI1)
                    {
                        v = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (byte)v.Int64 };
                    }
                    else if (a.Result == VarType.I2 && v.Vt == (ushort)VarType.Bool)
                    {
                        // r-sql-13b/agg-yesno-memo-guid, r-def-cursor-dao/query-field-metadata-aggregates:
                        // Min/Max/First/Last of Yes/No return VT_I2 (-1 for True, 0 for False).
                        v = new NativeVariant { Vt = (ushort)VarType.I2, Int64 = (ushort)(short)v.Int64 };
                    }
                    return v;
                default:
                    if (!s.Seen && a.Kind is AggregateKind.Sum or AggregateKind.Avg && a.SourceColumn?.TypeCode == NativeTypes.Text)
                    {
                        // evidence/r-q100-ready-gate/expr-agg-types-and-indexed-like-accdb (calls 98-99) only records non-numeric text -> 3464;
                        // empty / all-Null bare Text column Sum/Avg has no deciding record.
                        failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.AggregateArgumentType", $"{a.Kind} over an empty or all-Null bare Text column '{a.SourceColumn.Name}' is not recorded");
                    }
                    return ScalarLiterals.Null;
            }
        }

        private static bool IsPrimaryKeyIndex(TableDefinition table, PhysicalIndex index, IndexDescriptorRules idxRules)
        {
            foreach (LogicalIndex li in table.LogicalIndexes)
            {
                if (li.IndexType == idxRules.PrimaryKeyType && li.PhysicalNumber == index.Number)
                {
                    return true;
                }
            }
            return false;
        }

        private bool IndexMatchesPhysicalOrder(int slot, PhysicalIndex index, IReadOnlyList<RowId> physicalRows, out SqlFailure? failure)
        {
            failure = null;
            if (physicalRows.Count <= 1)
            {
                return true;
            }
            if (!WalkIndexRows(slot, index, physicalRows.Count, out List<RowId>? indexRows, out failure))
            {
                return false;
            }
            if (indexRows is null || indexRows.Count != physicalRows.Count)
            {
                return false;
            }
            for (int i = 0; i < physicalRows.Count; i++)
            {
                if (indexRows[i] != physicalRows[i])
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Direct base-table <c>SELECT DISTINCT</c> Memo overflow error selection:
        /// 256..1000 UTF-16 code units fail ACE 3163 (<c>r-q94</c> 260 chars, <c>r-sql-13b/memo-distinct-scope</c> 256..1000 chars,
        /// <c>r-sql-2-3/dr-long-values</c>); &gt;= 4000 UTF-16 code units (multi-page chain LVAL) fail ACE 3049
        /// (<c>r-q93</c> calls 67, 92 ACCDB &amp; 162 MDB, 4006 chars); the unprobed 1001..3999 transition range refuses honestly.
        /// </summary>
        private SqlFailure DirectDistinctMemoOverflowFailure(int memoLength)
        {
            if (memoLength <= 1000)
            {
                return SqlFailure.Ace(SqlPhase.Open, 3163, "The field is too small to accept the amount of data you attempted to add. Try inserting or pasting less data.");
            }
            if (memoLength >= 4002 && !derived && !isDerivedTable && !isSubquery)
            {
                return SqlFailure.Ace(SqlPhase.Open, 3049, $"Cannot open database '{plan.Source}'. It may not be a database that your application recognizes, or the file may be corrupt.");
            }
            return SqlFailure.Open(
                SqlPhase.Open,
                "NotModelled.DistinctMemoOverflowThreshold",
                $"SELECT DISTINCT Memo length {memoLength} lies outside the recorded overflow domains (ACE 3163 for <= 1000 chars: r-q94, r-sql-13b/memo-distinct-scope; ACE 3049 for top-level >= 4002 chars: r-q93)");
        }

        /// <summary>
        /// Sealed derived-table <c>SELECT DISTINCT M FROM (SELECT M FROM T [WHERE ...]) AS sub [ORDER BY M]</c> behaviour
        /// (<c>r-q76</c> call 172; <c>r-q94</c> calls 20, 24, 28, 36 ACCDB &amp; 109, 113, 117, 125 Jet 4 MDB):
        /// <list type="bullet">
        /// <item>With outer <c>ORDER BY M</c> (and no inner <c>WHERE</c>): preserves all rows including duplicates and full &gt;255-char values for downstream <c>Sorted</c>.</item>
        /// <item>Without inner <c>WHERE</c> and without outer <c>ORDER BY</c>: collapses to the first row (<c>roots[0]</c>) when non-empty.</item>
        /// <item>With inner <c>WHERE</c> and without outer <c>ORDER BY</c>: preserves all pairwise-distinct full Memo rows in inner scan order (including full &gt;255-char values sharing a 255-char prefix); duplicate full Memo rows stay refused as <c>NotModelled.DistinctMemo</c>.</item>
        /// </list>
        /// </summary>
        private List<ResultRow>? DistinctDerivedMemo(List<ResultRow> roots, out SqlFailure? failure)
        {
            failure = null;
            if (kind != ResultKind.Snapshot)
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.DistinctMemo", $"derived-table SELECT DISTINCT Memo on cursor kind {kind} is not recorded (r-q76/r-q94 record Snapshot only)");
                return null;
            }
            if (!IsGeneralCollation())
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.DistinctMemo", "derived-table SELECT DISTINCT Memo on non-General collation is not recorded (r-q76/r-q94 record GeneralLegacy only)");
                return null;
            }
            if (roots.Count == 0)
            {
                return [];
            }
            BoundSelect inner = plan.Sources[0].Subquery!;
            if (plan.Order.Count > 0)
            {
                var all = new List<ResultRow>(roots.Count);
                for (int i = 0; i < roots.Count; i++)
                {
                    all.Add(roots[i] with { Index = i });
                }
                return all;
            }
            if (inner.Where is null)
            {
                return [roots[0] with { Index = 0 }];
            }
            // Inner WHERE without outer ORDER BY:
            // - <= 255-char Memo values (including collation-equal case variants like 'short'/'SHORT' and Null) are
            //   preserved in scan order without deduplication (evidence/r-q100-ready-gate/sql-mixed-order-subquery-and-distinct-memo-accdb
            //   d1cd977115.a1 calls 189-192).
            // - Pairwise-distinct > 255-char Memo values are preserved in scan order (r-q94 #24/#28 ACCDB & #113/#117 MDB).
            // - Duplicate > 255-char Memo values stay unrecorded and refuse NotModelled.DistinctMemo (resident and spill).
            if (ShouldSpillForEstimatedBytes((long)roots.Count * 512L))
            {
                var fullMemoComparer = new SqlKeyComparer(
                    Collation,
                    [new SqlKeyColumnSpec(Descending: false, MemoPrefix: false, IsGuid: false, BareNativeType: null, UseIndexedPrefix: false)],
                    useCompositeIndexKeys: false);
                using var spillCheck = new SpillableHashDistinct(
                    fullMemoComparer,
                    keyCount: 1,
                    payloadCount: 0,
                    GetSpillBudget(),
                    executionOptions!.TempStore,
                    executionOptions,
                    duplicateValidator: static (_, _) => SqlFailure.Open(
                        SqlPhase.Open,
                        "NotModelled.DistinctMemo",
                        "derived-table SELECT DISTINCT Memo with inner WHERE and duplicate >255-char Memo values is not recorded (r-q94 #24/#28/#113/#117 have pairwise-distinct >255-char Memo values)"),
                    cancellation: cancellationToken);
                var singleKey = new NativeVariant[1];
                for (int r = 0; r < roots.Count; r++)
                {
                    Stand(roots[r]);
                    if (!EvaluateProjected(0, SqlPhase.Open, out NativeVariant v, out failure))
                    {
                        return null;
                    }
                    if (v.Vt != (ushort)VarType.Bstr || Bstrs.Chars(v.Pointer).Length <= 255)
                    {
                        SelectValues.Clear(ref v);
                        continue;
                    }
                    singleKey[0] = v;
                    bool ok = spillCheck.TryInsert(singleKey, ReadOnlySpan<NativeVariant>.Empty, orderToken: r, provenanceHandle: (uint)r, out _, out failure);
                    SelectValues.Clear(ref singleKey[0]);
                    if (!ok)
                    {
                        return null;
                    }
                }
                if (!spillCheck.TryDrainAscending(out HashDrainCursor? checkCursor, out failure))
                {
                    return null;
                }
                using (checkCursor!)
                {
                    while (checkCursor.TryNext(out SortSpillRecord rec, out failure))
                    {
                        rec.Dispose();
                    }
                    if (failure is not null)
                    {
                        return null;
                    }
                }
            }
            else
            {
                var seenLong = new List<NativeVariant>();
                try
                {
                    for (int r = 0; r < roots.Count; r++)
                    {
                        Stand(roots[r]);
                        if (!EvaluateProjected(0, SqlPhase.Open, out NativeVariant v, out failure))
                        {
                            return null;
                        }
                        if (v.Vt != (ushort)VarType.Bstr || Bstrs.Chars(v.Pointer).Length <= 255)
                        {
                            SelectValues.Clear(ref v);
                            continue;
                        }
                        for (int prev = 0; prev < seenLong.Count; prev++)
                        {
                            if (RelationalOrder.TryCompare(v, seenLong[prev], Collation, out int cmp) && cmp == 0)
                            {
                                SelectValues.Clear(ref v);
                                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.DistinctMemo", "derived-table SELECT DISTINCT Memo with inner WHERE and duplicate >255-char Memo values is not recorded (r-q94 #24/#28/#113/#117 have pairwise-distinct >255-char Memo values)");
                                return null;
                            }
                        }
                        seenLong.Add(v);
                    }
                }
                finally
                {
                    ClearSlots(seenLong);
                }
            }
            var preserved = new List<ResultRow>(roots.Count);
            for (int i = 0; i < roots.Count; i++)
            {
                preserved.Add(roots[i] with { Index = i });
            }
            return preserved;
        }

        private static nint AllocBstrPrefix(nint sourceBstr, int length) =>
            Bstrs.FromUnits(length, sourceBstr, static (dest, src) => Bstrs.Chars(src)[..dest.Length].CopyTo(dest));
    }
}