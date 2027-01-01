using System.Collections.ObjectModel;

namespace CalcDb.Sql.Specialization;

/// <summary>Logical/physical operator role in an installed SQL execution graph (II-11 §32, RQ-PLAN-01, K-PLAN).</summary>
public enum PlanOperatorKind : byte
{
    TableScan = 0,
    IndexSeek = 1,
    IndexScan = 2,
    Filter = 3,
    Join = 4,
    Project = 5,
    Sort = 6,
    HashDistinct = 7,
    HashAggregate = 8,
    Top = 9,
    Union = 10,
    Crosstab = 11,
    WorkerPrepare = 12,
    BatchedScan = 13,
    Subquery = 14,
}

/// <summary>Selected execution implementation for an installed operator (II-11 §§31–34).</summary>
public enum PlanImplementationKind : byte
{
    Serial = 0,
    IndexRange = 1,
    SortOmitted = 2,
    FilterPushed = 3,
    HashSpillable = 4,
    Batched = 5,
    WorkerPrepared = 6,
}

/// <summary>
/// The nine candidate optimizer transformation rules defined in Figure F-116 (II-11 §34, RQ-PLAN-01).
/// </summary>
public enum RewriteRuleId : byte
{
    /// <summary>Rule 1: Field/parameter comparison -> index range (typed comparison-to-key inclusion, row coverage, demand compatibility).</summary>
    FieldParameterComparisonToIndexRange = 1,

    /// <summary>Rule 2: Native traversal -> ORDER BY satisfaction (full semantic order, directions, Nulls, and ties proof).</summary>
    NativeTraversalToOrderBySatisfaction = 2,

    /// <summary>Rule 3: Push filter below inner join (scope, multiplicity, evaluation/error behavior).</summary>
    PushFilterBelowInnerJoin = 3,

    /// <summary>Rule 4: Push filter below outer join / reduce to inner (null-extension + rejection + demand/effect proofs).</summary>
    PushFilterBelowOuterJoinOrReduce = 4,

    /// <summary>Rule 5: Prune a displayed expression (no required effect, failure, metadata, or update provenance disappears).</summary>
    PruneDisplayedExpression = 5,

    /// <summary>Rule 6: Reorder inner joins (equivalent duplicates, scalar conversions, order/population, and effects).</summary>
    ReorderInnerJoins = 6,

    /// <summary>Rule 7: Decorrelate/memoize nested query (correlation/visibility, cardinality/Null, occurrence equivalence).</summary>
    DecorrelateOrMemoizeNestedQuery = 7,

    /// <summary>Rule 8: Hash or partition work (semantic equality/hash congruence, collision check, preserved step frontier).</summary>
    HashOrPartitionWork = 8,

    /// <summary>Rule 9: Batch or worker specialization (exact serial equivalence, pure effect class, bounded ownership, measured gain).</summary>
    BatchOrWorkerSpecialization = 9,
}

/// <summary>
/// Named reasons why a transformation rule in Figure F-116 was withheld or ineligible (II-11 §§32, 34; T-SQL-82, T-SQL-83).
/// </summary>
public enum RewriteIneligibilityReason : byte
{
    None = 0,
    UnprovedTextRange = 1,
    IncompatibleOrdering = 2,
    EffectfulDemand = 3,
    UncertainEqualityHashRelation = 4,
    NonSpillableValue = 5,
    UpdateProvenanceRequired = 6,
    DynamicSchemaOrReentry = 7,
    UnprovedAssociativeFold = 8,
    CostBelowThreshold = 9,
    WorkloadFamilyDisallowed = 10,
    UnprovedNullOrRowCoverage = 11,
    UnprovedCorrelationOrCardinality = 12,
    ForeignCallbackOnWorkerDisallowed = 13,
    NoMatchingPhysicalIndex = 14,
}

/// <summary>Recorded admission or refusal decision for one Figure F-116 rewrite candidate (II-11 §§32, 34).</summary>
public sealed record RewriteDecision(
    RewriteRuleId RuleId,
    int TargetOperatorId,
    bool Admitted,
    RewriteIneligibilityReason IneligibilityReason,
    string PremiseSummary,
    string? ProofEvidence = null);

/// <summary>Named runtime continuation transition kinds recorded during execution (II-11 §32, T-SQL-82).</summary>
public enum PlanContinuationEventKind : byte
{
    RunSpilled = 1,
    MergeFanInSelected = 2,
    HashStateTransferred = 3,
    SpeculativePreparationDiscarded = 4,
    QualifiedPhysicalSegmentReplaced = 5,
}

/// <summary>
/// One recorded runtime continuation event linking old/new segment IDs, cause, accepted semantic frontier,
/// and retained-input receipt (II-11 §32, T-SQL-82, R-SQL-1/SQL-PLAN).
/// </summary>
public sealed record PlanContinuationEvent(
    long SequenceNumber,
    PlanContinuationEventKind Kind,
    int OperatorId,
    string OldSegmentId,
    string NewSegmentId,
    string Cause,
    long AcceptedSemanticFrontier,
    string RetainedInputReceipt);

/// <summary>
/// Immutable per-operator execution counter snapshot keeping predicted cardinality strictly separate from actual
/// measured counters (II-11 §32, T-SQL-82, T-EVID-38).
/// </summary>
public sealed record PlanOperatorExecutionCountersSnapshot(
    int OperatorId,
    double? PredictedCardinality,
    bool IsActualMeasured,
    long InputOccurrences,
    long OutputOccurrences,
    long NativePageAcquisitions,
    long BytesDecoded,
    long ScalarVisits,
    long ComparisonHashProbes,
    long ResidualCandidates,
    long RetainedBytes,
    long PeakOwnerBytes,
    long TempReadBytes,
    long TempWriteBytes,
    long RunPartitionCount,
    long WorkerSubmissions,
    long WorkerConsumptions,
    long AcceptedHostCalls);

/// <summary>
/// Live mutable per-operator counters owned by one <see cref="PlanExecutionTracker"/> execution instance.
/// Thread-safe via atomic updates so worker preparation and caller consumption counters remain exact.
/// </summary>
public sealed class PlanOperatorExecutionCounters
{
    private long _inputOccurrences;
    private long _outputOccurrences;
    private long _nativePageAcquisitions;
    private long _bytesDecoded;
    private long _scalarVisits;
    private long _comparisonHashProbes;
    private long _residualCandidates;
    private long _retainedBytes;
    private long _peakOwnerBytes;
    private long _tempReadBytes;
    private long _tempWriteBytes;
    private long _runPartitionCount;
    private long _workerSubmissions;
    private long _workerConsumptions;
    private long _acceptedHostCalls;
    private int _isActualMeasured;

    public PlanOperatorExecutionCounters(int operatorId, double? predictedCardinality)
    {
        OperatorId = operatorId;
        PredictedCardinality = predictedCardinality;
    }

    public int OperatorId { get; }

    /// <summary>Advisory pre-execution cardinality estimate; never reported as an actual executed count (T-EVID-38).</summary>
    public double? PredictedCardinality { get; }

    public bool IsActualMeasured => Volatile.Read(ref _isActualMeasured) != 0;

    public void MarkExecuted()
    {
        if (_isActualMeasured == 0)
        {
            Volatile.Write(ref _isActualMeasured, 1);
        }
    }

    internal void AddScanRow(bool emitted)
    {
        MarkExecuted();
        Interlocked.Increment(ref _inputOccurrences);
        Interlocked.Increment(ref _nativePageAcquisitions);
        if (emitted)
        {
            Interlocked.Increment(ref _outputOccurrences);
        }
    }

    public void AddInputOccurrences(long delta)
    {
        MarkExecuted();
        Interlocked.Add(ref _inputOccurrences, delta);
    }

    public void AddOutputOccurrences(long delta)
    {
        MarkExecuted();
        Interlocked.Add(ref _outputOccurrences, delta);
    }

    public void AddNativePageAcquisitions(long delta)
    {
        MarkExecuted();
        Interlocked.Add(ref _nativePageAcquisitions, delta);
    }

    public void AddBytesDecoded(long delta)
    {
        MarkExecuted();
        Interlocked.Add(ref _bytesDecoded, delta);
    }

    public void AddScalarVisits(long delta)
    {
        MarkExecuted();
        Interlocked.Add(ref _scalarVisits, delta);
    }

    public void AddComparisonHashProbes(long delta)
    {
        MarkExecuted();
        Interlocked.Add(ref _comparisonHashProbes, delta);
    }

    public void AddResidualCandidates(long delta)
    {
        MarkExecuted();
        Interlocked.Add(ref _residualCandidates, delta);
    }

    public void SetRetainedBytes(long currentBytes)
    {
        MarkExecuted();
        long clamped = currentBytes < 0 ? 0 : currentBytes;
        Interlocked.Exchange(ref _retainedBytes, clamped);
        UpdatePeak(clamped);
    }

    public void RecordPeakOwnerBytes(long peakBytes)
    {
        MarkExecuted();
        if (peakBytes > 0)
        {
            UpdatePeak(peakBytes);
        }
    }

    public void AddTempReadBytes(long delta)
    {
        MarkExecuted();
        Interlocked.Add(ref _tempReadBytes, delta);
    }

    public void AddTempWriteBytes(long delta)
    {
        MarkExecuted();
        Interlocked.Add(ref _tempWriteBytes, delta);
    }

    public void AddRunPartitionCount(long delta)
    {
        MarkExecuted();
        Interlocked.Add(ref _runPartitionCount, delta);
    }

    public void AddWorkerSubmissions(long delta)
    {
        MarkExecuted();
        Interlocked.Add(ref _workerSubmissions, delta);
    }

    public void AddWorkerConsumptions(long delta)
    {
        MarkExecuted();
        Interlocked.Add(ref _workerConsumptions, delta);
    }

    public void AddAcceptedHostCalls(long delta)
    {
        MarkExecuted();
        Interlocked.Add(ref _acceptedHostCalls, delta);
    }

    private void UpdatePeak(long candidate)
    {
        long observed;
        while (candidate > (observed = Volatile.Read(ref _peakOwnerBytes)))
        {
            if (Interlocked.CompareExchange(ref _peakOwnerBytes, candidate, observed) == observed)
            {
                break;
            }
        }
    }

    public PlanOperatorExecutionCountersSnapshot Snapshot() => new(
        OperatorId: OperatorId,
        PredictedCardinality: PredictedCardinality,
        IsActualMeasured: IsActualMeasured,
        InputOccurrences: Volatile.Read(ref _inputOccurrences),
        OutputOccurrences: Volatile.Read(ref _outputOccurrences),
        NativePageAcquisitions: Volatile.Read(ref _nativePageAcquisitions),
        BytesDecoded: Volatile.Read(ref _bytesDecoded),
        ScalarVisits: Volatile.Read(ref _scalarVisits),
        ComparisonHashProbes: Volatile.Read(ref _comparisonHashProbes),
        ResidualCandidates: Volatile.Read(ref _residualCandidates),
        RetainedBytes: Volatile.Read(ref _retainedBytes),
        PeakOwnerBytes: Volatile.Read(ref _peakOwnerBytes),
        TempReadBytes: Volatile.Read(ref _tempReadBytes),
        TempWriteBytes: Volatile.Read(ref _tempWriteBytes),
        RunPartitionCount: Volatile.Read(ref _runPartitionCount),
        WorkerSubmissions: Volatile.Read(ref _workerSubmissions),
        WorkerConsumptions: Volatile.Read(ref _workerConsumptions),
        AcceptedHostCalls: Volatile.Read(ref _acceptedHostCalls));
}

/// <summary>One installed operator node in the immutable installed operator graph (II-11 §32, T-SQL-82).</summary>
public sealed record InstalledOperatorNode(
    int OperatorId,
    string SegmentId,
    PlanOperatorKind Kind,
    PlanImplementationKind ChosenImplementation,
    IReadOnlyList<int> ChildOperatorIds,
    string SourceName,
    string Detail,
    double? PredictedCardinality,
    bool WasExecuted,
    bool WasReplacedByFallback,
    string? ActiveSegmentId = null);

/// <summary>
/// Portable projection of <see cref="InstalledPlanDiagnostic"/> compatible with <c>sql.plan.*</c> counters
/// (<c>calcdb.cost-counters/1</c>, II-15 §32 T-EVID-38).
/// </summary>
public sealed record SqlPlanCounterExport(
    string Graph,
    bool IsActualExecutedPath,
    long DemandedRows,
    long DemandedBytes,
    long SpillBytes,
    long SpillFiles,
    string Completion,
    IReadOnlyDictionary<string, long> Counters)
{
    public const string DemandedRowsName = "sql.plan.demanded-rows";
    public const string DemandedBytesName = "sql.plan.demanded-bytes";
    public const string SpillBytesName = "sql.plan.spill-bytes";
    public const string SpillFilesName = "sql.plan.spill-files";
}

/// <summary>
/// Versioned diagnostic snapshot of an installed SQL plan and (after execution) its actual runtime counters and
/// continuation ledger (II-11 §32, RQ-PLAN-01, K-PLAN, T-SQL-82, T-EVID-38). Exposed strictly through this
/// diagnostic API with no private Access SQL <c>EXPLAIN</c> syntax.
/// </summary>
public sealed record InstalledPlanDiagnostic(
    int SchemaVersion,
    ulong PlanId,
    ulong ExecutionId,
    long PlanGeneration,
    string BindingContextId,
    string LogicalDemandPolicy,
    string DeliveredOrdering,
    IReadOnlyList<string> KeyDescriptors,
    string ResourceCapabilities,
    IReadOnlyList<InstalledOperatorNode> OperatorGraph,
    IReadOnlyDictionary<int, PlanImplementationKind> ChosenImplementations,
    IReadOnlyList<RewriteDecision> RewriteDecisions,
    bool HasExecuted,
    IReadOnlyDictionary<int, PlanOperatorExecutionCountersSnapshot> OperatorCounters,
    IReadOnlyList<PlanContinuationEvent> ContinuationEvents,
    string CompletionDisposition)
{
    public const int CurrentSchemaVersion = 1;

    /// <summary>
    /// True only when this snapshot comes from an actual execution (never true for a pre-execution estimate, T-EVID-38).
    /// </summary>
    public bool IsActualExecutedPath => HasExecuted;

    /// <summary>
    /// Returns true ONLY when operator <paramref name="operatorId"/> was installed as an <see cref="PlanOperatorKind.IndexSeek"/>,
    /// actually executed, and was NOT replaced by a runtime scan fallback (II-11 §32, T-SQL-82).
    /// </summary>
    public bool ExecutedIndexSeek(int operatorId)
    {
        if (!HasExecuted)
        {
            return false;
        }
        InstalledOperatorNode? node = null;
        for (int i = 0; i < OperatorGraph.Count; i++)
        {
            if (OperatorGraph[i].OperatorId == operatorId)
            {
                node = OperatorGraph[i];
                break;
            }
        }
        if (node is null
            || node.Kind != PlanOperatorKind.IndexSeek
            || !node.WasExecuted
            || node.WasReplacedByFallback)
        {
            return false;
        }
        return !WasOperatorReplaced(operatorId);
    }

    /// <summary>
    /// Projects actual execution counters into <c>sql.plan.*</c> names compatible with <c>CalcDb.Perf</c>
    /// (<see cref="SqlPlanCounterExport"/>, T-EVID-38). Pre-execution snapshots keep <see cref="SqlPlanCounterExport.IsActualExecutedPath"/>
    /// false and zero measured totals so prior estimates never stand in for measured execution counts.
    /// </summary>
    public SqlPlanCounterExport ExportSqlPlanCounters()
    {
        long demandedRows = 0;
        long demandedBytes = 0;
        long spillBytes = 0;
        long spillFiles = 0;

        if (HasExecuted)
        {
            long maxInputOccurrences = 0;
            foreach (PlanOperatorExecutionCountersSnapshot c in OperatorCounters.Values)
            {
                if (!c.IsActualMeasured)
                {
                    continue;
                }
                if (c.InputOccurrences > maxInputOccurrences)
                {
                    maxInputOccurrences = c.InputOccurrences;
                }
                demandedBytes += c.BytesDecoded;
                spillBytes += c.TempWriteBytes + c.TempReadBytes;
                spillFiles += c.RunPartitionCount;
            }

            long rootDemanded = 0;
            if (OperatorGraph.Count > 0)
            {
                HashSet<int>? childIds = null;
                for (int i = 0; i < OperatorGraph.Count; i++)
                {
                    IReadOnlyList<int> inputs = OperatorGraph[i].ChildOperatorIds;
                    for (int j = 0; j < inputs.Count; j++)
                    {
                        (childIds ??= []).Add(inputs[j]);
                    }
                }
                for (int i = 0; i < OperatorGraph.Count; i++)
                {
                    int opId = OperatorGraph[i].OperatorId;
                    if (childIds is not null && childIds.Contains(opId))
                    {
                        continue;
                    }
                    if (OperatorCounters.TryGetValue(opId, out PlanOperatorExecutionCountersSnapshot? rootC) && rootC.IsActualMeasured)
                    {
                        long candidate = Math.Max(rootC.InputOccurrences, rootC.OutputOccurrences);
                        if (candidate > rootDemanded)
                        {
                            rootDemanded = candidate;
                        }
                    }
                }
            }
            demandedRows = rootDemanded > 0 ? rootDemanded : maxInputOccurrences;
        }

        string graph = string.Join(" -> ", OperatorGraph.Select(static n =>
            n.WasReplacedByFallback && n.ActiveSegmentId is not null
                ? $"{n.Kind}({n.SourceName})[fallback:{n.ActiveSegmentId}]"
                : $"{n.Kind}[{n.ChosenImplementation}]({n.SourceName})"));

        var map = new Dictionary<string, long>(4, StringComparer.Ordinal)
        {
            [SqlPlanCounterExport.DemandedRowsName] = demandedRows,
            [SqlPlanCounterExport.DemandedBytesName] = demandedBytes,
            [SqlPlanCounterExport.SpillBytesName] = spillBytes,
            [SqlPlanCounterExport.SpillFilesName] = spillFiles,
        };

        return new SqlPlanCounterExport(
            Graph: graph,
            IsActualExecutedPath: HasExecuted,
            DemandedRows: demandedRows,
            DemandedBytes: demandedBytes,
            SpillBytes: spillBytes,
            SpillFiles: spillFiles,
            Completion: CompletionDisposition,
            Counters: new ReadOnlyDictionary<string, long>(map));
    }

    /// <summary>
    /// Returns true ONLY when at least one join operator either was installed as <see cref="PlanImplementationKind.HashSpillable"/>
    /// (<c>GraceHashJoin</c>), actually executed, and was NOT replaced by a non-hash fallback, OR was replaced at runtime
    /// by an executed <c>grace-hj:</c> segment (II-11 §32, T-SQL-82).
    /// </summary>
    public bool ExecutedGraceHashJoin()
    {
        if (!HasExecuted)
        {
            return false;
        }
        for (int i = 0; i < OperatorGraph.Count; i++)
        {
            InstalledOperatorNode node = OperatorGraph[i];
            if (node.Kind != PlanOperatorKind.Join)
            {
                continue;
            }
            if (node.ChosenImplementation == PlanImplementationKind.HashSpillable
                && node.WasExecuted
                && !node.WasReplacedByFallback
                && !WasOperatorReplaced(node.OperatorId))
            {
                return true;
            }
            if (node.WasExecuted
                && node.WasReplacedByFallback
                && node.ActiveSegmentId is { } activeSeg
                && activeSeg.StartsWith("grace-hj:", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Returns true ONLY when at least one join operator executed live as an <c>IndexedNestedLoopJoin</c> (<c>inlj:</c>)
    /// without being replaced by a fallback segment (II-11 §32, T-SQL-82, Wave R7).
    /// </summary>
    public bool ExecutedIndexedNestedLoopJoin()
    {
        if (!HasExecuted)
        {
            return false;
        }
        for (int i = 0; i < OperatorGraph.Count; i++)
        {
            InstalledOperatorNode node = OperatorGraph[i];
            if (node.Kind != PlanOperatorKind.Join || !node.WasExecuted)
            {
                continue;
            }
            if (!node.WasReplacedByFallback
                && !WasOperatorReplaced(node.OperatorId)
                && node.SegmentId.StartsWith("inlj:", StringComparison.Ordinal))
            {
                return true;
            }
            if (node.WasReplacedByFallback
                && node.ActiveSegmentId is { } activeSeg
                && activeSeg.StartsWith("inlj:", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Returns true ONLY when at least one join operator executed live as a <c>MergeJoin</c> (<c>merge-join:</c>)
    /// without being replaced by a fallback segment (II-11 §32, T-SQL-82, Wave R7).
    /// </summary>
    public bool ExecutedMergeJoin()
    {
        if (!HasExecuted)
        {
            return false;
        }
        for (int i = 0; i < OperatorGraph.Count; i++)
        {
            InstalledOperatorNode node = OperatorGraph[i];
            if (node.Kind != PlanOperatorKind.Join || !node.WasExecuted)
            {
                continue;
            }
            if (!node.WasReplacedByFallback
                && !WasOperatorReplaced(node.OperatorId)
                && node.SegmentId.StartsWith("merge-join:", StringComparison.Ordinal))
            {
                return true;
            }
            if (node.WasReplacedByFallback
                && node.ActiveSegmentId is { } activeSeg
                && activeSeg.StartsWith("merge-join:", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private bool WasOperatorReplaced(int operatorId)
    {
        for (int i = 0; i < ContinuationEvents.Count; i++)
        {
            PlanContinuationEvent ev = ContinuationEvents[i];
            if (ev.OperatorId == operatorId
                && ev.Kind == PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced)
            {
                return true;
            }
        }
        return false;
    }
}

/// <summary>
/// Shared immutable description of an installed plan graph; each execution creates its own
/// <see cref="PlanExecutionTracker"/> with a distinct <see cref="PlanExecutionTracker.ExecutionId"/> and live counters
/// (II-11 §32: "A topology shared as an immutable description still has distinct execution IDs and state").
/// </summary>
public sealed class InstalledPlanTemplate
{
    private static long _nextPlanId;

    public InstalledPlanTemplate(
        long planGeneration,
        string bindingContextId,
        string logicalDemandPolicy,
        string deliveredOrdering,
        IReadOnlyList<string> keyDescriptors,
        string resourceCapabilities,
        IReadOnlyList<InstalledOperatorNode> operatorGraph,
        IReadOnlyList<RewriteDecision> rewriteDecisions,
        ulong? explicitPlanId = null)
    {
        PlanId = explicitPlanId ?? unchecked((ulong)Interlocked.Increment(ref _nextPlanId));
        PlanGeneration = planGeneration;
        BindingContextId = bindingContextId;
        LogicalDemandPolicy = logicalDemandPolicy;
        DeliveredOrdering = deliveredOrdering;
        KeyDescriptors = keyDescriptors;
        ResourceCapabilities = resourceCapabilities;
        OperatorGraph = operatorGraph;
        RewriteDecisions = rewriteDecisions;

        int maxOpId = -1;
        bool denseOk = operatorGraph.Count > 0;
        for (int i = 0; i < operatorGraph.Count; i++)
        {
            int id = operatorGraph[i].OperatorId;
            if ((uint)id >= 64u)
            {
                denseOk = false;
                break;
            }
            if (id > maxOpId)
            {
                maxOpId = id;
            }
        }
        if (denseOk && maxOpId >= 0)
        {
            var present = new bool[maxOpId + 1];
            var predicted = new double?[maxOpId + 1];
            for (int i = 0; i < operatorGraph.Count; i++)
            {
                InstalledOperatorNode n = operatorGraph[i];
                present[n.OperatorId] = true;
                predicted[n.OperatorId] = n.PredictedCardinality;
            }
            DensePresent = present;
            DensePredicted = predicted;
        }
    }

    internal bool[]? DensePresent { get; }
    internal double?[]? DensePredicted { get; }

    public ulong PlanId { get; }
    public long PlanGeneration { get; }
    public string BindingContextId { get; }
    public string LogicalDemandPolicy { get; }
    public string DeliveredOrdering { get; }
    public IReadOnlyList<string> KeyDescriptors { get; }
    public string ResourceCapabilities { get; }
    public IReadOnlyList<InstalledOperatorNode> OperatorGraph { get; }
    public IReadOnlyList<RewriteDecision> RewriteDecisions { get; }

    public PlanExecutionTracker BeginExecution() => new(this);
}

/// <summary>
/// Per-execution diagnostic state for one execution of an <see cref="InstalledPlanTemplate"/> (II-11 §32, T-SQL-82).
/// Captures pre-execution and post-execution snapshots directly from the installed graph without re-parsing SQL text.
/// </summary>
public sealed class PlanExecutionTracker
{
    private static long _nextExecutionId;
    private readonly Lock _lock = new();
    private readonly InstalledPlanTemplate _template;
    private readonly PlanOperatorExecutionCounters?[]? _denseCounters;
    private readonly Dictionary<int, PlanOperatorExecutionCounters>? _sparseCounters;
    private readonly Dictionary<int, bool>? _sparseExecuted;
    private ulong _denseExecutedMask;
    private Dictionary<int, string>? _replacedSegments;
    private List<PlanContinuationEvent>? _events;
    private long _nextEventSequence;
    private bool _hasExecuted;
    private string _completionDisposition = "NotExecuted";

    public PlanExecutionTracker(InstalledPlanTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);
        _template = template;
        ExecutionId = unchecked((ulong)Interlocked.Increment(ref _nextExecutionId));
        if (template.DensePresent is { } present)
        {
            _denseCounters = new PlanOperatorExecutionCounters?[present.Length];
        }
        else
        {
            _sparseCounters = new Dictionary<int, PlanOperatorExecutionCounters>(template.OperatorGraph.Count);
            _sparseExecuted = new Dictionary<int, bool>(template.OperatorGraph.Count);
            foreach (InstalledOperatorNode node in template.OperatorGraph)
            {
                _sparseCounters[node.OperatorId] = new PlanOperatorExecutionCounters(node.OperatorId, node.PredictedCardinality);
                _sparseExecuted[node.OperatorId] = false;
            }
        }
    }

    public ulong PlanId => _template.PlanId;
    public ulong ExecutionId { get; }
    public long PlanGeneration => _template.PlanGeneration;

    private PlanOperatorExecutionCounters? GetOrCreateDenseCounter(int operatorId)
    {
        PlanOperatorExecutionCounters?[] dense = _denseCounters!;
        if ((uint)operatorId >= (uint)dense.Length || !_template.DensePresent![operatorId])
        {
            return null;
        }
        PlanOperatorExecutionCounters? existing = Volatile.Read(ref dense[operatorId]);
        if (existing is not null)
        {
            return existing;
        }
        var created = new PlanOperatorExecutionCounters(operatorId, _template.DensePredicted![operatorId]);
        PlanOperatorExecutionCounters? prior = Interlocked.CompareExchange(ref dense[operatorId], created, null);
        return prior ?? created;
    }

    public PlanOperatorExecutionCounters CountersFor(int operatorId)
    {
        if (TryGetCounters(operatorId, out PlanOperatorExecutionCounters? c) && c is not null)
        {
            return c;
        }
        throw new ArgumentOutOfRangeException(nameof(operatorId), operatorId, "Unknown installed operator ID.");
    }

    public bool TryGetCounters(int operatorId, out PlanOperatorExecutionCounters? counters)
    {
        if (_denseCounters is not null)
        {
            counters = GetOrCreateDenseCounter(operatorId);
            return counters is not null;
        }
        return _sparseCounters!.TryGetValue(operatorId, out counters);
    }

    public void MarkExecutionStarted(int? primaryOperatorId = null)
    {
        lock (_lock)
        {
            _hasExecuted = true;
            if (_completionDisposition == "NotExecuted")
            {
                _completionDisposition = "Running";
            }
            if (primaryOperatorId is int opId)
            {
                MarkOperatorExecutedLocked(opId);
            }
        }
    }

    public void MarkOperatorExecuted(int operatorId)
    {
        lock (_lock)
        {
            _hasExecuted = true;
            MarkOperatorExecutedLocked(operatorId);
        }
    }

    private void MarkOperatorExecutedLocked(int operatorId)
    {
        if (_denseCounters is not null)
        {
            if ((uint)operatorId < (uint)_denseCounters.Length && _template.DensePresent![operatorId])
            {
                _denseExecutedMask |= 1UL << operatorId;
                Volatile.Read(ref _denseCounters[operatorId])?.MarkExecuted();
            }
        }
        else if (_sparseExecuted!.ContainsKey(operatorId))
        {
            _sparseExecuted[operatorId] = true;
            _sparseCounters![operatorId].MarkExecuted();
        }
    }

    public void MarkCompleted(string disposition = "Completed")
    {
        lock (_lock)
        {
            _hasExecuted = true;
            _completionDisposition = disposition;
        }
    }

    /// <summary>
    /// Sets the completion disposition only if the execution is still active (<c>NotExecuted</c> or <c>Running</c>),
    /// preserving terminal outcomes such as <c>Failed</c>, <c>Cancelled</c>, or <c>Completed</c> (Gate 4 M-3).
    /// </summary>
    public void MarkCompletedIfActive(string disposition)
    {
        lock (_lock)
        {
            _hasExecuted = true;
            if (_completionDisposition is "NotExecuted" or "Running")
            {
                _completionDisposition = disposition;
            }
        }
    }

    internal bool HasContinuation(PlanContinuationEventKind kind, int operatorId)
    {
        lock (_lock)
        {
            if (_events is null)
            {
                return false;
            }
            for (int i = 0; i < _events.Count; i++)
            {
                if (_events[i].Kind == kind && _events[i].OperatorId == operatorId)
                {
                    return true;
                }
            }
            return false;
        }
    }

    public PlanContinuationEvent RecordContinuation(
        PlanContinuationEventKind kind,
        int operatorId,
        string oldSegmentId,
        string newSegmentId,
        string cause,
        long acceptedSemanticFrontier,
        string retainedInputReceipt)
    {
        lock (_lock)
        {
            _hasExecuted = true;
            long seq = ++_nextEventSequence;
            var ev = new PlanContinuationEvent(
                SequenceNumber: seq,
                Kind: kind,
                OperatorId: operatorId,
                OldSegmentId: oldSegmentId,
                NewSegmentId: newSegmentId,
                Cause: cause,
                AcceptedSemanticFrontier: acceptedSemanticFrontier,
                RetainedInputReceipt: retainedInputReceipt);
            (_events ??= []).Add(ev);
            if (kind == PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced)
            {
                bool known = _denseCounters is not null
                    ? (uint)operatorId < (uint)_denseCounters.Length && _template.DensePresent![operatorId]
                    : _sparseExecuted!.ContainsKey(operatorId);
                if (known)
                {
                    (_replacedSegments ??= [])[operatorId] = newSegmentId;
                    MarkOperatorExecutedLocked(operatorId);
                }
            }
            return ev;
        }
    }

    public InstalledPlanDiagnostic CaptureSnapshot()
    {
        lock (_lock)
        {
            int graphCount = _template.OperatorGraph.Count;
            var nodes = new InstalledOperatorNode[graphCount];
            var impls = new Dictionary<int, PlanImplementationKind>(graphCount);
            var counters = new Dictionary<int, PlanOperatorExecutionCountersSnapshot>(graphCount);

            for (int i = 0; i < graphCount; i++)
            {
                InstalledOperatorNode src = _template.OperatorGraph[i];
                bool wasExecuted = _denseCounters is not null
                    ? ((uint)src.OperatorId < 64u && (_denseExecutedMask & (1UL << src.OperatorId)) != 0)
                    : (_sparseExecuted!.TryGetValue(src.OperatorId, out bool ex) && ex);
                string? replacement = null;
                bool wasReplaced = _replacedSegments is not null
                    && _replacedSegments.TryGetValue(src.OperatorId, out replacement);
                nodes[i] = src with
                {
                    WasExecuted = wasExecuted,
                    WasReplacedByFallback = wasReplaced,
                    ActiveSegmentId = wasReplaced ? replacement : src.SegmentId,
                };
                impls[src.OperatorId] = src.ChosenImplementation;

                if (_denseCounters is not null)
                {
                    PlanOperatorExecutionCounters? c = Volatile.Read(ref _denseCounters[src.OperatorId]);
                    if (c is not null)
                    {
                        if (wasExecuted && !c.IsActualMeasured)
                        {
                            c.MarkExecuted();
                        }
                        counters[src.OperatorId] = c.Snapshot();
                    }
                    else
                    {
                        counters[src.OperatorId] = new PlanOperatorExecutionCountersSnapshot(
                            OperatorId: src.OperatorId,
                            PredictedCardinality: src.PredictedCardinality,
                            IsActualMeasured: wasExecuted,
                            InputOccurrences: 0,
                            OutputOccurrences: 0,
                            NativePageAcquisitions: 0,
                            BytesDecoded: 0,
                            ScalarVisits: 0,
                            ComparisonHashProbes: 0,
                            ResidualCandidates: 0,
                            RetainedBytes: 0,
                            PeakOwnerBytes: 0,
                            TempReadBytes: 0,
                            TempWriteBytes: 0,
                            RunPartitionCount: 0,
                            WorkerSubmissions: 0,
                            WorkerConsumptions: 0,
                            AcceptedHostCalls: 0);
                    }
                }
            }

            if (_sparseCounters is not null)
            {
                foreach ((int opId, PlanOperatorExecutionCounters c) in _sparseCounters)
                {
                    counters[opId] = c.Snapshot();
                }
            }

            return new InstalledPlanDiagnostic(
                SchemaVersion: InstalledPlanDiagnostic.CurrentSchemaVersion,
                PlanId: _template.PlanId,
                ExecutionId: ExecutionId,
                PlanGeneration: _template.PlanGeneration,
                BindingContextId: _template.BindingContextId,
                LogicalDemandPolicy: _template.LogicalDemandPolicy,
                DeliveredOrdering: _template.DeliveredOrdering,
                KeyDescriptors: _template.KeyDescriptors,
                ResourceCapabilities: _template.ResourceCapabilities,
                OperatorGraph: nodes,
                ChosenImplementations: new ReadOnlyDictionary<int, PlanImplementationKind>(impls),
                RewriteDecisions: _template.RewriteDecisions,
                HasExecuted: _hasExecuted,
                OperatorCounters: new ReadOnlyDictionary<int, PlanOperatorExecutionCountersSnapshot>(counters),
                ContinuationEvents: _events is null ? [] : _events.ToArray(),
                CompletionDisposition: _completionDisposition);
        }
    }
}
