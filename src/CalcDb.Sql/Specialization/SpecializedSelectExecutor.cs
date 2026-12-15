using System.Runtime.CompilerServices;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql.Spill;
using CalcDb.Values;

namespace CalcDb.Sql.Specialization;

/// <summary>
/// Owned result of executing a <see cref="SpecializedPlanInstallation"/> via <see cref="SpecializedSelectExecutor"/>
/// (II-11 §§31–34, T-SQL-78..83, T-EVID-32/38). Owns all materialized <see cref="NativeVariant"/> values and frees
/// them deterministically on <see cref="Dispose"/>.
/// </summary>
public sealed class SpecializedExecutionResult : IDisposable
{
    private readonly List<NativeVariant[]> _rows;
    private bool _disposed;

    internal SpecializedExecutionResult(
        List<NativeVariant[]> rows,
        SqlFailure? failure,
        InstalledPlanDiagnostic preExecutionDiagnostic,
        InstalledPlanDiagnostic postExecutionDiagnostic,
        bool usedSpecializedPath)
    {
        _rows = rows;
        Failure = failure;
        PreExecutionDiagnostic = preExecutionDiagnostic;
        PostExecutionDiagnostic = postExecutionDiagnostic;
        UsedSpecializedPath = usedSpecializedPath;
    }

    public IReadOnlyList<NativeVariant[]> Rows => _rows;
    public SqlFailure? Failure { get; }
    public InstalledPlanDiagnostic PreExecutionDiagnostic { get; }
    public InstalledPlanDiagnostic PostExecutionDiagnostic { get; }
    public SqlPlanCounterExport SqlPlanCounters => PostExecutionDiagnostic.ExportSqlPlanCounters();
    public bool UsedSpecializedPath { get; }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        for (int r = 0; r < _rows.Count; r++)
        {
            NativeVariant[] row = _rows[r];
            for (int c = 0; c < row.Length; c++)
            {
                SelectValues.Clear(ref row[c]);
            }
        }
        _rows.Clear();
    }
}

/// <summary>
/// Executes an installed <see cref="SpecializedPlanInstallation"/> over a real <see cref="ISqlDatabase"/>
/// (ACCDB or Jet 4 MDB), preserving exact serial values, IEEE-754 Double bits, row order, and error phases while
/// populating live <see cref="InstalledPlanDiagnostic"/> counters and <see cref="PlanContinuationEvent"/> records
/// (II-11 §§31–34, T-SQL-78..83, T-EVID-32/38).
/// </summary>
public static unsafe class SpecializedSelectExecutor
{
    private static readonly byte[] NonNullAscendingPrefix = [0x7F];

    public static SpecializedExecutionResult Execute(
        SpecializedPlanInstallation installation,
        ISqlDatabase database,
        ResultKind kind = ResultKind.Snapshot,
        SqlSpecializationOptions? options = null,
        IReadOnlyList<NativeVariant?>? parameters = null,
        IWorkerSubmissionTransport<RowId[]>? workerTransport = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(installation);
        ArgumentNullException.ThrowIfNull(database);
        options ??= new SqlSpecializationOptions();

        PlanExecutionTracker tracker = installation.Template.BeginExecution();
        InstalledPlanDiagnostic preDiag = tracker.CaptureSnapshot();
        BoundSelect plan = installation.Bound;

        bool commonSafe = plan.Sources.Count == 1
            && plan.Sources[0].Subquery is null
            && plan.Subqueries.Count == 0
            && plan.ComplexExpansionList.Count == 0
            && !plan.WithOwnerAccess
            && plan.ParametersFailure is null;

        // Runtime seek-to-scan fallback witness (T-SQL-82): record QualifiedPhysicalSegmentReplaced so
        // ExecutedIndexSeek(scanOpId) MUST return false!
        if (installation.IndexRange is { } forcedRange && options.ForceIndexSeekRuntimeFallback)
        {
            string tableName = plan.Sources[0].TableName;
            tracker.RecordContinuation(
                PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced,
                installation.ScanOperatorId,
                oldSegmentId: $"idx-seek:{tableName}#{forcedRange.PhysicalIndex.Number}",
                newSegmentId: $"table-scan:{tableName}",
                cause: "runtime index-seek fallback to full storage scan",
                acceptedSemanticFrontier: 0,
                retainedInputReceipt: $"table={tableName}");
            return ExecuteSerialWithTracker(installation, database, kind, options, parameters, tracker, preDiag, usedSpecializedPath: false, cancellationToken);
        }

        // Specialized Path 1: Worker-prepared pure decode feeding caller-ordered serial Double SUM (F-115, T-SQL-80).
        if (installation.UseWorkerPreparation
            && installation.UsePureDecodeIntoSerialAggregate
            && commonSafe
            && TryExecuteWorkerPreparedDoubleSum(installation, database, options, parameters, tracker, preDiag, cancellationToken, out SpecializedExecutionResult? sumResult))
        {
            return sumResult!;
        }

        // Specialized Path 2: Qualified single-table unique index sort omission (Rule 2, T-SQL-82/83).
        if (installation.SortOmission is { } sortSpec
            && installation.IndexRange is null
            && commonSafe
            && !plan.Grouped
            && !plan.IsUnion
            && plan.Predicate != SelectPredicate.Distinct
            && plan.Parameters.Count == 0
            && plan.Top is not { Percent: true }
            && TryExecuteSortOmittedIndexScan(installation, sortSpec, database, options, workerTransport, tracker, preDiag, cancellationToken, out SpecializedExecutionResult? sortOmittedResult))
        {
            return sortOmittedResult!;
        }

        // Specialized Path 3: Qualified integer index range seek + residual filter (Rule 1, T-SQL-82/83).
        if (installation.IndexRange is { } indexRange
            && commonSafe
            && !plan.Grouped
            && !plan.IsUnion
            && plan.Order.Count == 0
            && plan.Predicate != SelectPredicate.Distinct
            && plan.Top is null
            && plan.Parameters.Count == 0
            && TryExecuteIndexRange(installation, indexRange, database, kind, tracker, preDiag, cancellationToken, out SpecializedExecutionResult? rangeResult))
        {
            return rangeResult!;
        }

        // T-SQL-82 / T-EVID-38 honesty: whenever an installed IndexSeek, SortOmission, or WorkerPrepare
        // cannot execute directly and falls back to the serial path, ALWAYS record QualifiedPhysicalSegmentReplaced
        // so ExecutedIndexSeek and post-execution diagnostics never misreport an unexecuted specialization!
        RecordFallbackReplacementsIfNeeded(installation, tracker);

        // Authoritative serial execution (including spillable ExternalMergeSort / SpillableHashDistinct / SpillableAggregateStore
        // when ExecutionOptions provides Budget/TempStore) with live PlanExecutionTracker counters & continuation events.
        return ExecuteSerialWithTracker(installation, database, kind, options, parameters, tracker, preDiag, usedSpecializedPath: installation.UseSpillableHash, cancellationToken);
    }

    private static void RecordFallbackReplacementsIfNeeded(SpecializedPlanInstallation installation, PlanExecutionTracker tracker)
    {
        string sourceName = installation.Bound.Sources.Count > 0 ? installation.Bound.Sources[0].TableName : "<query>";
        if (installation.IndexRange is { } range)
        {
            tracker.RecordContinuation(
                PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced,
                installation.ScanOperatorId,
                oldSegmentId: $"idx-seek:{sourceName}#{range.PhysicalIndex.Number}",
                newSegmentId: $"table-scan:{sourceName}",
                cause: "index-seek path unavailable or ineligible at runtime; fell back to authoritative serial scan",
                acceptedSemanticFrontier: 0,
                retainedInputReceipt: $"table={sourceName}");
        }
        if (installation.SortOmission is { } sortSpec && installation.SortOperatorId is int sortOpId)
        {
            tracker.RecordContinuation(
                PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced,
                sortOpId,
                oldSegmentId: $"sort-omitted-by-index:{sortSpec.PhysicalIndex.Number}",
                newSegmentId: "serial-sort-fallback",
                cause: "sort-omission path unavailable at runtime; fell back to authoritative serial sort",
                acceptedSemanticFrontier: 0,
                retainedInputReceipt: $"table={sourceName}");
        }
        if (installation.UseWorkerPreparation && installation.WorkerOperatorId is int workerOpId)
        {
            tracker.RecordContinuation(
                PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced,
                workerOpId,
                oldSegmentId: "worker-prepare",
                newSegmentId: "serial-caller-fallback",
                cause: "worker-preparation path not applicable to runtime shape; fell back to authoritative serial caller",
                acceptedSemanticFrontier: 0,
                retainedInputReceipt: $"table={sourceName}");
        }
    }

    private static bool TryExecuteIndexRange(
        SpecializedPlanInstallation installation,
        IndexRangeSpec range,
        ISqlDatabase database,
        ResultKind kind,
        PlanExecutionTracker tracker,
        InstalledPlanDiagnostic preDiag,
        CancellationToken cancellationToken,
        out SpecializedExecutionResult? result)
    {
        result = null;
        BoundSelect plan = installation.Bound;
        TableDefinition table = plan.Sources[0].Table;

        if (IndexKeys.CodecFor(range.Column, out _, ascending: true) is not { } codec)
        {
            return false;
        }

        byte[]? startKey = null;
        if (range.LowerBound is long lo)
        {
            byte[] buf = new byte[codec.MaxFieldBytes];
            if (!IndexKeys.TryWriteField(buf, codec, ascending: true, new KeyValue(KeyValueKind.Integer, Integer: lo), out int w, TextKeyExtent.WholeSeekArgument))
            {
                return false;
            }
            startKey = buf[..w];
        }

        byte[]? endKey = null;
        if (range.UpperBound is long hi)
        {
            byte[] buf = new byte[codec.MaxFieldBytes];
            if (!IndexKeys.TryWriteField(buf, codec, ascending: true, new KeyValue(KeyValueKind.Integer, Integer: hi), out int w, TextKeyExtent.WholeSeekArgument))
            {
                return false;
            }
            endKey = buf[..w];
        }

        IndexNavigator? nav = database.OpenIndex(table, range.PhysicalIndex, out string? indexFail);
        if (nav is null || indexFail is not null)
        {
            return false;
        }

        using RowReader? reader = database.OpenRows(table, out string? rowFail);
        if (reader is null || rowFail is not null)
        {
            return false;
        }

        tracker.MarkExecutionStarted(installation.ScanOperatorId);
        PlanOperatorExecutionCounters scanCounters = tracker.CountersFor(installation.ScanOperatorId);
        PlanOperatorExecutionCounters projCounters = tracker.CountersFor(installation.ProjectOperatorId);

        var candidateRows = new List<RowId>();
        IndexPosition? pos = startKey is not null
            ? nav.LowerBound(range.LowerExclusive ? KeyBound.After(startKey) : KeyBound.Low(startKey))
            : nav.LowerBound(KeyBound.Low(NonNullAscendingPrefix));
        for (; pos is { } at; pos = nav.Next(at))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (endKey is not null
                && nav.CompareKey(at, endKey) is int cmp
                && (cmp > 0 || (range.UpperExclusive && cmp == 0)))
            {
                break;
            }
            candidateRows.Add(at.Row);
        }

        if (nav.LastFailure is { } navErr)
        {
            tracker.MarkCompleted("Failed");
            result = new SpecializedExecutionResult(
                [],
                SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", navErr.Predicate),
                preDiag,
                tracker.CaptureSnapshot(),
                usedSpecializedPath: true);
            return true;
        }

        scanCounters.AddNativePageAcquisitions(Math.Max(1, nav.PageDecodes));
        scanCounters.AddInputOccurrences(candidateRows.Count);
        scanCounters.AddResidualCandidates(candidateRows.Count);

        // Preserve storage order for unordered Snapshot and ForwardOnly cursors (matching SelectCursor).
        if (kind is ResultKind.Snapshot or ResultKind.ForwardOnly)
        {
            candidateRows.Sort(static (a, b) => a.Page != b.Page ? a.Page.CompareTo(b.Page) : a.Row.CompareTo(b.Row));
        }

        var output = new List<NativeVariant[]>(candidateRows.Count);
        var evalRow = new SingleTableExpressionRow(reader);
        try
        {
            foreach (RowId rowId in candidateRows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                reader.Position(rowId);

                if (plan.Where is not null)
                {
                    scanCounters.AddScalarVisits(1);
                    RowTest test = plan.Where.Test(evalRow);
                    if (test == RowTest.Failed)
                    {
                        SqlFailure fail = SqlFailure.Of(plan.Where.LastFailure!, SqlPhase.Fetch, plan.Source, plan.Syntax.Where!.Start, plan.Syntax.Where.End);
                        DisposeRows(output);
                        tracker.MarkCompleted("Failed");
                        result = new SpecializedExecutionResult([], fail, preDiag, tracker.CaptureSnapshot(), usedSpecializedPath: true);
                        return true;
                    }
                    if (test == RowTest.NoMatch)
                    {
                        continue;
                    }
                }

                scanCounters.AddOutputOccurrences(1);
                if (!ProjectCurrentRow(plan, evalRow, projCounters, out NativeVariant[] projected, out SqlFailure? projFail))
                {
                    DisposeRows(output);
                    tracker.MarkCompleted("Failed");
                    result = new SpecializedExecutionResult([], projFail, preDiag, tracker.CaptureSnapshot(), usedSpecializedPath: true);
                    return true;
                }
                output.Add(projected);
            }
        }
        catch
        {
            DisposeRows(output);
            throw;
        }

        tracker.MarkOperatorExecuted(installation.ProjectOperatorId);
        tracker.MarkCompleted("Completed");
        result = new SpecializedExecutionResult(output, null, preDiag, tracker.CaptureSnapshot(), usedSpecializedPath: true);
        return true;
    }

    private static bool TryExecuteSortOmittedIndexScan(
        SpecializedPlanInstallation installation,
        SortOmissionSpec sortSpec,
        ISqlDatabase database,
        SqlSpecializationOptions options,
        IWorkerSubmissionTransport<RowId[]>? workerTransport,
        PlanExecutionTracker tracker,
        InstalledPlanDiagnostic preDiag,
        CancellationToken cancellationToken,
        out SpecializedExecutionResult? result)
    {
        result = null;
        BoundSelect plan = installation.Bound;
        TableDefinition table = plan.Sources[0].Table;

        long? topLimit = plan.Top is { Percent: false } t ? (long)t.Count : null;

        // TOP 0 returns empty immediately without scanning or projecting any row (matching ACE TOP 0).
        if (topLimit is <= 0)
        {
            tracker.MarkExecutionStarted(installation.ScanOperatorId);
            if (installation.SortOperatorId is int sId0)
            {
                tracker.MarkOperatorExecuted(sId0);
            }
            if (installation.TopOperatorId is int topId0)
            {
                tracker.MarkOperatorExecuted(topId0);
            }
            tracker.MarkOperatorExecuted(installation.ProjectOperatorId);
            tracker.MarkCompleted("StoppedEarly");
            result = new SpecializedExecutionResult([], null, preDiag, tracker.CaptureSnapshot(), usedSpecializedPath: true);
            return true;
        }

        IndexNavigator? nav = database.OpenIndex(table, sortSpec.PhysicalIndex, out string? indexFail);
        if (nav is null || indexFail is not null)
        {
            return false;
        }
        using RowReader? reader = database.OpenRows(table, out string? rowFail);
        if (reader is null || rowFail is not null)
        {
            return false;
        }

        tracker.MarkExecutionStarted(installation.ScanOperatorId);
        PlanOperatorExecutionCounters scanCounters = tracker.CountersFor(installation.ScanOperatorId);
        PlanOperatorExecutionCounters projCounters = tracker.CountersFor(installation.ProjectOperatorId);
        if (installation.SortOperatorId is int sortOpId)
        {
            tracker.MarkOperatorExecuted(sortOpId);
        }

        // Collect ordered RowIds directly from the unique physical index (omitting sort!).
        var orderedRowIds = new List<RowId>();
        IndexPosition? pos = sortSpec.ReverseTraversal ? nav.Last() : nav.First();
        for (; pos is { } at; pos = sortSpec.ReverseTraversal ? nav.Previous(at) : nav.Next(at))
        {
            cancellationToken.ThrowIfCancellationRequested();
            orderedRowIds.Add(at.Row);
            if (plan.Where is null && topLimit is long cap && orderedRowIds.Count >= cap)
            {
                // When there is no WHERE and index is unique, TOP N stops index traversal immediately!
                break;
            }
        }

        if (nav.LastFailure is { } navErr)
        {
            tracker.MarkCompleted("Failed");
            result = new SpecializedExecutionResult(
                [],
                SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", navErr.Predicate),
                preDiag,
                tracker.CaptureSnapshot(),
                usedSpecializedPath: true);
            return true;
        }

        scanCounters.AddNativePageAcquisitions(Math.Max(1, nav.PageDecodes));
        scanCounters.AddInputOccurrences(orderedRowIds.Count);

        // If worker preparation is also admitted, feed RowId intervals through BoundedOrderedWorkerCoordinator
        // so early TOP stops cleanly discard remaining intervals (T-SQL-79) while blocking caller evaluates projections!
        if (installation.UseWorkerPreparation && installation.WorkerOperatorId is int workerOpId && orderedRowIds.Count > 0)
        {
            return ExecuteOrderedRowIdsWithWorkerIntervals(
                installation,
                plan,
                reader,
                orderedRowIds,
                topLimit,
                options,
                workerTransport,
                tracker,
                preDiag,
                workerOpId,
                cancellationToken,
                out result);
        }

        return ExecuteOrderedRowIdsSerial(
            installation,
            plan,
            reader,
            orderedRowIds,
            startIndex: 0,
            output: new List<NativeVariant[]>(topLimit is long l ? (int)Math.Min(l, orderedRowIds.Count) : orderedRowIds.Count),
            topLimit,
            tracker,
            preDiag,
            cancellationToken,
            out result);
    }

    private static bool ExecuteOrderedRowIdsSerial(
        SpecializedPlanInstallation installation,
        BoundSelect plan,
        RowReader reader,
        List<RowId> orderedRowIds,
        int startIndex,
        List<NativeVariant[]> output,
        long? topLimit,
        PlanExecutionTracker tracker,
        InstalledPlanDiagnostic preDiag,
        CancellationToken cancellationToken,
        out SpecializedExecutionResult? result)
    {
        PlanOperatorExecutionCounters scanCounters = tracker.CountersFor(installation.ScanOperatorId);
        PlanOperatorExecutionCounters projCounters = tracker.CountersFor(installation.ProjectOperatorId);
        var evalRow = new SingleTableExpressionRow(reader);
        bool stoppedEarly = false;

        try
        {
            for (int idx = startIndex; idx < orderedRowIds.Count; idx++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                reader.Position(orderedRowIds[idx]);

                if (plan.Where is not null)
                {
                    scanCounters.AddScalarVisits(1);
                    RowTest test = plan.Where.Test(evalRow);
                    if (test == RowTest.Failed)
                    {
                        SqlFailure fail = SqlFailure.Of(plan.Where.LastFailure!, SqlPhase.Open, plan.Source, plan.Syntax.Where!.Start, plan.Syntax.Where.End);
                        DisposeRows(output);
                        tracker.MarkCompleted("Failed");
                        result = new SpecializedExecutionResult([], fail, preDiag, tracker.CaptureSnapshot(), usedSpecializedPath: true);
                        return true;
                    }
                    if (test == RowTest.NoMatch)
                    {
                        continue;
                    }
                }

                scanCounters.AddOutputOccurrences(1);
                if (!ProjectCurrentRow(plan, evalRow, projCounters, out NativeVariant[] projected, out SqlFailure? projFail))
                {
                    DisposeRows(output);
                    tracker.MarkCompleted("Failed");
                    result = new SpecializedExecutionResult([], projFail, preDiag, tracker.CaptureSnapshot(), usedSpecializedPath: true);
                    return true;
                }
                output.Add(projected);
                if (topLimit is long cap && output.Count >= cap)
                {
                    if (installation.TopOperatorId is int topOpId)
                    {
                        tracker.MarkOperatorExecuted(topOpId);
                        tracker.CountersFor(topOpId).AddOutputOccurrences(output.Count);
                    }
                    stoppedEarly = true;
                    break;
                }
            }
        }
        catch
        {
            DisposeRows(output);
            throw;
        }

        tracker.MarkOperatorExecuted(installation.ProjectOperatorId);
        tracker.MarkCompleted(stoppedEarly ? "StoppedEarly" : "Completed");
        result = new SpecializedExecutionResult(output, null, preDiag, tracker.CaptureSnapshot(), usedSpecializedPath: true);
        return true;
    }

    private static bool ExecuteOrderedRowIdsWithWorkerIntervals(
        SpecializedPlanInstallation installation,
        BoundSelect plan,
        RowReader reader,
        List<RowId> orderedRowIds,
        long? topLimit,
        SqlSpecializationOptions options,
        IWorkerSubmissionTransport<RowId[]>? workerTransport,
        PlanExecutionTracker tracker,
        InstalledPlanDiagnostic preDiag,
        int workerOpId,
        CancellationToken cancellationToken,
        out SpecializedExecutionResult? result)
    {
        PlanOperatorExecutionCounters scanCounters = tracker.CountersFor(installation.ScanOperatorId);
        PlanOperatorExecutionCounters projCounters = tracker.CountersFor(installation.ProjectOperatorId);

        int intervalRows = Math.Max(1, options.WorkerIntervalRows);
        int totalIntervals = (orderedRowIds.Count + intervalRows - 1) / intervalRows;

        using var coordinator = new BoundedOrderedWorkerCoordinator<RowId[]>(
            executionId: tracker.ExecutionId,
            maxOutOfOrderItems: Math.Max(1, options.MaxOutOfOrderItems),
            maxOutOfOrderBytes: Math.Max(1024, options.MaxOutOfOrderBytes),
            transport: workerTransport,
            budget: options.ExecutionOptions?.Budget,
            tracker: tracker,
            operatorId: workerOpId,
            segmentId: "worker-row-intervals");

        var output = new List<NativeVariant[]>();
        var evalRow = new SingleTableExpressionRow(reader);
        int nextToSubmit = 0;
        int consumed = 0;
        bool stoppedEarly = false;

        try
        {
            while (consumed < totalIntervals && !stoppedEarly)
            {
                cancellationToken.ThrowIfCancellationRequested();

                while (nextToSubmit < totalIntervals)
                {
                    int start = nextToSubmit * intervalRows;
                    int count = Math.Min(intervalRows, orderedRowIds.Count - start);
                    RowId[] sliceInput = orderedRowIds.GetRange(start, count).ToArray();
                    long reservation = Math.Max(64, count * (long)Unsafe.SizeOf<RowId>());
                    var cleanupOwner = new WorkerCleanupOwner((ulong)(nextToSubmit + 1), coordinator.Guard.PlanGeneration, reservation);

                    WorkerSubmitStatus status = coordinator.TrySubmit(
                        intervalOrdinal: nextToSubmit,
                        byteReservation: reservation,
                        pureEffectClass: PureEffectClass.NativeByteInspection,
                        cleanupOwner: cleanupOwner,
                        pureWork: desc => new WorkerSlotOutcome<RowId[]>(
                            IntervalOrdinal: desc.IntervalOrdinal,
                            PlanGeneration: desc.PlanGeneration,
                            ContextGeneration: desc.ContextGeneration,
                            Succeeded: true,
                            Value: sliceInput,
                            PureFailure: null,
                            DecodedBytes: reservation,
                            WorkerThreadId: Environment.CurrentManagedThreadId),
                        out _);

                    if (status is WorkerSubmitStatus.WindowFull or WorkerSubmitStatus.BudgetExhausted)
                    {
                        if (nextToSubmit == consumed)
                        {
                            // Single interval does not fit the active budget/window: fall back cleanly to serial
                            // on the remaining ordered RowIds instead of waiting on an empty window (T-SQL-79/82)!
                            tracker.RecordContinuation(
                                PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced,
                                workerOpId,
                                oldSegmentId: "worker-row-intervals",
                                newSegmentId: "serial-row-intervals-fallback",
                                cause: $"interval reservation {reservation} exceeded worker window or budget ({status})",
                                acceptedSemanticFrontier: output.Count,
                                retainedInputReceipt: $"remainingRows={orderedRowIds.Count - start}");
                            return ExecuteOrderedRowIdsSerial(
                                installation,
                                plan,
                                reader,
                                orderedRowIds,
                                startIndex: start,
                                output,
                                topLimit,
                                tracker,
                                preDiag,
                                cancellationToken,
                                out result);
                        }
                        break;
                    }
                    if (status != WorkerSubmitStatus.Submitted)
                    {
                        DisposeRows(output);
                        tracker.MarkCompleted("Failed");
                        result = new SpecializedExecutionResult(
                            [],
                            SqlFailure.TempWork(SqlPhase.Fetch, "Worker.SubmissionFailed", $"worker submission returned {status}"),
                            preDiag,
                            tracker.CaptureSnapshot(),
                            usedSpecializedPath: true);
                        return true;
                    }
                    tracker.MarkOperatorExecuted(workerOpId);
                    nextToSubmit++;
                }

                if (!coordinator.WaitAndConsumeNext(TimeSpan.FromSeconds(10), out WorkerSlotOutcome<RowId[]> ready, out SqlFailure? waitFail))
                {
                    DisposeRows(output);
                    tracker.MarkCompleted("Failed");
                    result = new SpecializedExecutionResult(
                        [],
                        waitFail ?? SqlFailure.TempWork(SqlPhase.Fetch, "Worker.ConsumeFailed", "failed to consume next worker interval"),
                        preDiag,
                        tracker.CaptureSnapshot(),
                        usedSpecializedPath: true);
                    return true;
                }
                if (!ready.Succeeded || ready.Value is null)
                {
                    DisposeRows(output);
                    tracker.MarkCompleted("Failed");
                    result = new SpecializedExecutionResult(
                        [],
                        ready.PureFailure ?? SqlFailure.TempWork(SqlPhase.Fetch, "Worker.PreparationFailed", "worker preparation failed"),
                        preDiag,
                        tracker.CaptureSnapshot(),
                        usedSpecializedPath: true);
                    return true;
                }

                consumed++;
                RowId[] batch = ready.Value;
                for (int i = 0; i < batch.Length; i++)
                {
                    reader.Position(batch[i]);
                    if (plan.Where is not null)
                    {
                        scanCounters.AddScalarVisits(1);
                        RowTest test = plan.Where.Test(evalRow);
                        if (test == RowTest.Failed)
                        {
                            coordinator.StopEarly("WHERE evaluation error");
                            SqlFailure fail = SqlFailure.Of(plan.Where.LastFailure!, SqlPhase.Open, plan.Source, plan.Syntax.Where!.Start, plan.Syntax.Where.End);
                            DisposeRows(output);
                            tracker.MarkCompleted("Failed");
                            result = new SpecializedExecutionResult([], fail, preDiag, tracker.CaptureSnapshot(), usedSpecializedPath: true);
                            return true;
                        }
                        if (test == RowTest.NoMatch)
                        {
                            continue;
                        }
                    }

                    scanCounters.AddOutputOccurrences(1);
                    if (!ProjectCurrentRow(plan, evalRow, projCounters, out NativeVariant[] projected, out SqlFailure? projFail))
                    {
                        coordinator.StopEarly("projection error");
                        DisposeRows(output);
                        tracker.MarkCompleted("Failed");
                        result = new SpecializedExecutionResult([], projFail, preDiag, tracker.CaptureSnapshot(), usedSpecializedPath: true);
                        return true;
                    }
                    output.Add(projected);
                    if (topLimit is long cap && output.Count >= cap)
                    {
                        coordinator.StopEarly("TOP cutoff reached");
                        if (installation.TopOperatorId is int topOpId)
                        {
                            tracker.MarkOperatorExecuted(topOpId);
                            tracker.CountersFor(topOpId).AddOutputOccurrences(output.Count);
                        }
                        stoppedEarly = true;
                        break;
                    }
                }
            }
        }
        catch
        {
            DisposeRows(output);
            throw;
        }

        tracker.MarkOperatorExecuted(installation.ProjectOperatorId);
        tracker.MarkCompleted(stoppedEarly ? "StoppedEarly" : "Completed");
        result = new SpecializedExecutionResult(output, null, preDiag, tracker.CaptureSnapshot(), usedSpecializedPath: true);
        return true;
    }

    private static bool TryExecuteWorkerPreparedDoubleSum(
        SpecializedPlanInstallation installation,
        ISqlDatabase database,
        SqlSpecializationOptions options,
        IReadOnlyList<NativeVariant?>? parameters,
        PlanExecutionTracker tracker,
        InstalledPlanDiagnostic preDiag,
        CancellationToken cancellationToken,
        out SpecializedExecutionResult? result)
    {
        result = null;
        BoundSelect plan = installation.Bound;
        if (plan.Sources.Count != 1
            || plan.Sources[0].Subquery is not null
            || plan.Keys.Count != 0
            || plan.Having is not null
            || plan.Top is not null
            || plan.Aggregates.Count != 1
            || plan.Columns.Count != 1
            || plan.Parameters.Count != 0
            || parameters is { Count: > 0 })
        {
            return false;
        }

        // Verify SELECT column 0 is a bare projection of Sum(col) — not e.g. Sum(d) + 1 or CStr(Sum(d))!
        ResultColumn outCol = plan.ColumnList[0];
        if (outCol.Origin != ColumnOrigin.Aggregate
            || outCol.Aggregate != ResultAggregateKind.Sum
            || outCol.AggregateColumn is null)
        {
            return false;
        }

        AggregateSpec agg = plan.Aggregates[0];
        if (agg.Kind != AggregateKind.Sum || !agg.FloatingInput || agg.Argument?.BareField is not { Source: 0 } bare)
        {
            return false;
        }

        TableDefinition table = plan.Sources[0].Table;
        using RowReader? reader = database.OpenRows(table, out string? rowFail);
        if (reader is null || rowFail is not null)
        {
            return false;
        }

        // Scan storage order and capture qualifying raw IEEE-754 Double values in exact serial order before marking
        // WorkerPrepare executed so any fallback leaves WorkerPrepare honestly marked unexecuted!
        var qualifyingDoubles = new List<double>();
        var evalRow = new SingleTableExpressionRow(reader);
        long scannedRows = 0;
        RowId? cur = null;

        while ((cur = reader.Scan.Next(cur)) is { } rowId)
        {
            cancellationToken.ThrowIfCancellationRequested();
            scannedRows++;
            reader.Position(rowId);

            if (plan.Where is not null)
            {
                RowTest test = plan.Where.Test(evalRow);
                if (test == RowTest.Failed)
                {
                    tracker.MarkExecutionStarted(installation.ScanOperatorId);
                    SqlFailure fail = SqlFailure.Of(plan.Where.LastFailure!, SqlPhase.Open, plan.Source, plan.Syntax.Where!.Start, plan.Syntax.Where.End);
                    tracker.MarkCompleted("Failed");
                    result = new SpecializedExecutionResult([], fail, preDiag, tracker.CaptureSnapshot(), usedSpecializedPath: true);
                    return true;
                }
                if (test == RowTest.NoMatch)
                {
                    continue;
                }
            }

            FieldResult fr = reader.Read(bare.Column);
            if (!fr.Succeeded)
            {
                return false;
            }
            if (fr.Value.Kind == NativeKind.Null)
            {
                continue;
            }
            double val = fr.Value.Kind switch
            {
                NativeKind.Double => BitConverter.Int64BitsToDouble((long)fr.Value.Bits),
                NativeKind.Single => BitConverter.Int32BitsToSingle((int)fr.Value.Bits),
                NativeKind.Byte or NativeKind.Integer or NativeKind.Long => fr.Value.Integer,
                _ => double.NaN,
            };
            if (double.IsNaN(val))
            {
                return false;
            }
            qualifyingDoubles.Add(val);
        }

        if (reader.Scan.LastFailure is { } scanFail)
        {
            tracker.MarkExecutionStarted(installation.ScanOperatorId);
            tracker.MarkCompleted("Failed");
            result = new SpecializedExecutionResult(
                [],
                SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", scanFail.Predicate),
                preDiag,
                tracker.CaptureSnapshot(),
                usedSpecializedPath: true);
            return true;
        }

        tracker.MarkExecutionStarted(installation.ScanOperatorId);
        if (installation.WorkerOperatorId is int wId)
        {
            tracker.MarkOperatorExecuted(wId);
        }
        if (installation.DistinctOrAggregateOperatorId is int aggId)
        {
            tracker.MarkOperatorExecuted(aggId);
        }
        tracker.MarkOperatorExecuted(installation.ProjectOperatorId);

        PlanOperatorExecutionCounters scanCounters = tracker.CountersFor(installation.ScanOperatorId);
        PlanOperatorExecutionCounters aggCounters = tracker.CountersFor(installation.DistinctOrAggregateOperatorId!.Value);
        PlanOperatorExecutionCounters projCounters = tracker.CountersFor(installation.ProjectOperatorId);

        scanCounters.AddInputOccurrences(scannedRows);
        scanCounters.AddOutputOccurrences(qualifyingDoubles.Count);
        scanCounters.AddBytesDecoded(qualifyingDoubles.Count * sizeof(double));
        aggCounters.AddInputOccurrences(qualifyingDoubles.Count);

        NativeVariant finalValue;
        if (qualifyingDoubles.Count == 0)
        {
            finalValue = new NativeVariant { Vt = (ushort)VarType.Null };
        }
        else
        {
            double[] arr = qualifyingDoubles.ToArray();
            if (!SerialDoubleFoldEnforcer.TryExecuteWorkerPreparedSerialSum(
                    arr,
                    chunkSize: Math.Max(1, options.WorkerIntervalRows),
                    out double sum,
                    out SqlFailure? sumFail,
                    maxOutOfOrderItems: Math.Max(1, options.MaxOutOfOrderItems),
                    maxOutOfOrderBytes: Math.Max(1024, options.MaxOutOfOrderBytes),
                    budget: options.ExecutionOptions?.Budget,
                    tracker: tracker,
                    operatorId: installation.WorkerOperatorId ?? installation.DistinctOrAggregateOperatorId!.Value))
            {
                tracker.MarkCompleted("Failed");
                result = new SpecializedExecutionResult([], sumFail, preDiag, tracker.CaptureSnapshot(), usedSpecializedPath: true);
                return true;
            }
            finalValue = new NativeVariant { Vt = (ushort)VarType.R8, Double = sum };
        }

        aggCounters.AddOutputOccurrences(1);
        projCounters.AddOutputOccurrences(1);
        projCounters.AddBytesDecoded(sizeof(double));

        var rows = new List<NativeVariant[]>(1) { new[] { finalValue } };
        tracker.MarkCompleted("Completed");
        result = new SpecializedExecutionResult(rows, null, preDiag, tracker.CaptureSnapshot(), usedSpecializedPath: true);
        return true;
    }

    private static SpecializedExecutionResult ExecuteSerialWithTracker(
        SpecializedPlanInstallation installation,
        ISqlDatabase database,
        ResultKind kind,
        SqlSpecializationOptions options,
        IReadOnlyList<NativeVariant?>? parameters,
        PlanExecutionTracker tracker,
        InstalledPlanDiagnostic preDiag,
        bool usedSpecializedPath,
        CancellationToken cancellationToken)
    {
        tracker.MarkExecutionStarted(installation.ScanOperatorId);
        SqlExecutionOptions? baseOpts = options.ExecutionOptions;
        var execOpts = new SqlExecutionOptions
        {
            Budget = baseOpts?.Budget,
            TempStore = baseOpts?.TempStore,
            HashSeed = baseOpts?.HashSeed ?? 0x9E3779B97F4A7C15UL,
            ChunkThresholdBytes = baseOpts?.ChunkThresholdBytes ?? 4096,
            MaxRecordFrameBytes = baseOpts?.MaxRecordFrameBytes ?? (16 * 1024 * 1024),
            MaxDirectoryEntries = baseOpts?.MaxDirectoryEntries ?? 64,
            MaxRunBufferBytes = baseOpts?.MaxRunBufferBytes ?? (64 * 1024),
            MaxMergeFanIn = baseOpts?.MaxMergeFanIn ?? 16,
            MaxHashRepartitionDepth = baseOpts?.MaxHashRepartitionDepth ?? 4,
            PlanTracker = tracker,
            SortOperatorId = installation.SortOperatorId ?? installation.ScanOperatorId,
            HashOperatorId = installation.DistinctOrAggregateOperatorId ?? installation.ScanOperatorId,
        };

        // Capture baseline TempStore counters so we attribute exact per-execution deltas rather than cumulative store totals.
        long spillBytesBefore = execOpts.TempStore is MemorySqlTempStore ms0 ? ms0.TotalBytesWritten : 0;
        int spillFilesBefore = execOpts.TempStore is MemorySqlTempStore ms1 ? ms1.CreatedCount : 0;

        using SelectCursor? cursor = SelectCursor.Open(
            installation.Bound,
            database,
            kind,
            parameters,
            execOpts,
            out SqlFailure? openFail,
            cancellationToken: cancellationToken);

        if (cursor is null)
        {
            tracker.MarkCompleted("Failed");
            return new SpecializedExecutionResult([], openFail, preDiag, tracker.CaptureSnapshot(), usedSpecializedPath);
        }

        var rows = new List<NativeVariant[]>();
        PlanOperatorExecutionCounters scanCounters = tracker.CountersFor(installation.ScanOperatorId);
        PlanOperatorExecutionCounters projCounters = tracker.CountersFor(installation.ProjectOperatorId);
        int colCount = cursor.Columns.Count;

        try
        {
            while (!cursor.Eof)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var row = new NativeVariant[colCount];
                for (int c = 0; c < colCount; c++)
                {
                    if (!cursor.Read(c, out NativeVariant v, out SqlFailure? readFail))
                    {
                        for (int k = 0; k < c; k++)
                        {
                            SelectValues.Clear(ref row[k]);
                        }
                        DisposeRows(rows);
                        tracker.MarkCompleted("Failed");
                        return new SpecializedExecutionResult([], readFail, preDiag, tracker.CaptureSnapshot(), usedSpecializedPath);
                    }
                    row[c] = SelectValues.Copy(v);
                    projCounters.AddBytesDecoded(EstimateVariantBytes(v));
                }
                rows.Add(row);
                scanCounters.AddInputOccurrences(1);
                scanCounters.AddOutputOccurrences(1);
                projCounters.AddOutputOccurrences(1);

                MoveOutcome moved = cursor.MoveNext();
                if (moved == MoveOutcome.NotSupported && cursor.FetchFailure is { } fetchFail)
                {
                    DisposeRows(rows);
                    tracker.MarkCompleted("Failed");
                    return new SpecializedExecutionResult([], fetchFail, preDiag, tracker.CaptureSnapshot(), usedSpecializedPath);
                }
            }
        }
        catch
        {
            DisposeRows(rows);
            throw;
        }

        if (execOpts.TempStore is MemorySqlTempStore memStore)
        {
            long deltaBytes = memStore.TotalBytesWritten - spillBytesBefore;
            int deltaFiles = memStore.CreatedCount - spillFilesBefore;
            if (deltaBytes > 0 || deltaFiles > 0)
            {
                int targetOp = installation.SortOperatorId ?? installation.DistinctOrAggregateOperatorId ?? installation.ScanOperatorId;
                if (deltaBytes > 0)
                {
                    tracker.CountersFor(targetOp).AddTempWriteBytes(deltaBytes);
                }
                if (deltaFiles > 0)
                {
                    tracker.CountersFor(targetOp).AddRunPartitionCount(deltaFiles);
                }
            }
        }

        tracker.MarkOperatorExecuted(installation.ProjectOperatorId);
        tracker.MarkCompleted("Completed");
        return new SpecializedExecutionResult(rows, null, preDiag, tracker.CaptureSnapshot(), usedSpecializedPath);
    }

    private static bool ProjectCurrentRow(
        BoundSelect plan,
        SingleTableExpressionRow evalRow,
        PlanOperatorExecutionCounters projCounters,
        out NativeVariant[] projected,
        out SqlFailure? failure)
    {
        int n = plan.ColumnList.Count;
        projected = new NativeVariant[n];
        failure = null;

        for (int i = 0; i < n; i++)
        {
            ResultColumn col = plan.ColumnList[i];
            projCounters.AddScalarVisits(1);
            if (!col.Program.Evaluate(evalRow))
            {
                for (int k = 0; k < i; k++)
                {
                    SelectValues.Clear(ref projected[k]);
                }
                int start = col.Root?.Offset ?? 0;
                int end = col.Root is { CloseOffset: > 0 } r ? r.CloseOffset : plan.Source.Length;
                failure = SqlFailure.Of(col.Program.LastFailure!, SqlPhase.Read, plan.Source, start, end);
                return false;
            }
            projected[i] = SelectValues.Copy(col.Program.Value);
            projCounters.AddBytesDecoded(EstimateVariantBytes(projected[i]));
        }

        projCounters.AddOutputOccurrences(1);
        return true;
    }

    private static long EstimateVariantBytes(in NativeVariant v) => (VarType)v.Vt switch
    {
        VarType.Bstr when v.Pointer != 0 => Bstrs.Bytes(v.Pointer).Length,
        VarType.Decimal => 16,
        VarType.R8 or VarType.Date or VarType.Currency or VarType.I8 => 8,
        VarType.I4 or VarType.R4 => 4,
        VarType.I2 or VarType.Bool => 2,
        VarType.UI1 => 1,
        _ => 0,
    };

    private static void DisposeRows(List<NativeVariant[]> rows)
    {
        for (int r = 0; r < rows.Count; r++)
        {
            for (int c = 0; c < rows[r].Length; c++)
            {
                SelectValues.Clear(ref rows[r][c]);
            }
        }
        rows.Clear();
    }

    private sealed class SingleTableExpressionRow(RowReader reader) : IExpressionRow
    {
        public IRecordCursor? Source(int source) => source == 0 ? reader : null;

        public NativeVariant Slot(int slot) => default;
    }
}
