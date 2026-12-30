using CalcDb.Expressions;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql.Planning;
using CalcDb.Sql.Specialization;
using CalcDb.Sql.Spill;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 94 Track 1 — <c>W-06/measured-specialization</c> (II-11 §§31–35) acceptance suite:
/// <c>T-SQL-78..83</c>, <c>T-EXPR-31</c>, <c>T-EXPR-71</c>, <c>T-EVID-32/38/43</c>,
/// <c>R-PAR-1</c> (<c>PAR-FOLD</c>, <c>PAR-ORDER</c>, <c>PAR-ERROR</c>, <c>PAR-EFFECT</c>,
/// <c>PAR-BUDGET</c>, <c>PAR-GENERATION</c>, <c>PAR-ANCESTOR</c>, <c>PAR-COST</c>), and <c>R-SQL-1/SQL-PLAN</c>.
/// (Expression-layer <c>T-EXPR-67..70</c> are tracked separately under <c>CalcDb.Expressions</c>.)
/// </summary>
public sealed unsafe class MeasuredSpecializationTests
{
    private const string BigSha = "37cb1596da09f7b6ba43f90571a8d381a057852eb7d762c73044c0a839134012";
    private const string RPar1Fold2Sha = "625d3ab4b8527cd1d7dfe8f23e73436c58618ca104ca30733ec50b785fffa57e";
    private const string RPar1ErrorSha = "4100848678f01a94f57d313b3d3d95161cbcc8d130d4b4af32deb3ad6364b016";
    private const string RPar1OrderMdbSha = "212064d089843ebb62fedf12ecce8eec0d2dd6fa80a4e237bbfbd58464627f6a";
    private const string RSql13bMainSha = "930a84695c32fb2984135ed60e828bf6f54288bcac39ced94ff8abeeb401100a";
    private const string RDefCursorDaoSha = "e6c0d23cc00a646991cc7c6cabd74305f2bc15ce8267745527e686ac13dd8dc0";

    // =========================================================================
    // T-SQL-78: Submission receipts, immediate Ready race, stale generation, Close during Submitting
    // =========================================================================

    [Fact]
    public void T_SQL_78_submission_receipts_immediate_ready_rejected_uncertain_and_close_during_submitting()
    {
        // 1. Immediate Ready before Submit returns: late Accepted outcome MUST NOT overwrite Ready.
        var immediateTransport = new ScriptedTransport<int>((item, work, done) =>
        {
            // Worker finishes synchronously BEFORE Submit returns!
            done(work(item));
            return WorkerSubmissionOutcome.Accepted;
        });

        var budget = new SqlExecutionBudget(ordinaryLimitBytes: 4096, cleanupReserveBytes: 1024);
        using (var coord = new BoundedOrderedWorkerCoordinator<int>(101, maxOutOfOrderItems: 4, maxOutOfOrderBytes: 2048, immediateTransport, budget))
        {
            var owner0 = new WorkerCleanupOwner(1, coord.Guard.PlanGeneration, 256);
            WorkerSubmitStatus s0 = coord.TrySubmit(
                0,
                256,
                PureEffectClass.QualifiedDecodeAndPrimitive,
                owner0,
                d => new WorkerSlotOutcome<int>(d.IntervalOrdinal, d.PlanGeneration, d.ContextGeneration, true, 42, null),
                out WorkerSubmissionReceipt? r0);

            Assert.Equal(WorkerSubmitStatus.Submitted, s0);
            Assert.NotNull(r0);
            Assert.Equal(WorkerSubmissionReceiptState.Ready, r0!.State);
            Assert.Equal(WorkerSubmissionOutcome.Accepted, r0.LateTransportOutcome);

            Assert.True(coord.TryConsumeNext(out WorkerSlotOutcome<int> out0, out SqlFailure? fail0));
            Assert.Null(fail0);
            Assert.Equal(42, out0.Value);
            Assert.Equal(WorkerSubmissionReceiptState.Consumed, r0.State);
            Assert.True(r0.WasConsumed);
            Assert.Equal(0, budget.OrdinaryUsedBytes);
        }

        // 2. Rejected work: never runs, never counted as consumed, reservation released & cleanup owner settled.
        int rejectedBodyCalls = 0;
        var rejectTransport = new ScriptedTransport<int>((_, _, _) => WorkerSubmissionOutcome.Rejected);
        using (var coord = new BoundedOrderedWorkerCoordinator<int>(102, 4, 2048, rejectTransport, budget))
        {
            var owner = new WorkerCleanupOwner(2, coord.Guard.PlanGeneration, 512);
            WorkerSubmitStatus status = coord.TrySubmit(
                0,
                512,
                PureEffectClass.NativeByteInspection,
                owner,
                d =>
                {
                    rejectedBodyCalls++;
                    return new WorkerSlotOutcome<int>(d.IntervalOrdinal, d.PlanGeneration, d.ContextGeneration, true, 99, null);
                },
                out WorkerSubmissionReceipt? receipt);

            Assert.Equal(WorkerSubmitStatus.RejectedByTransport, status);
            Assert.NotNull(receipt);
            Assert.Equal(WorkerSubmissionReceiptState.Rejected, receipt!.State);
            Assert.True(receipt.WasRejected);
            Assert.False(receipt.WasConsumed);
            Assert.Equal(0, rejectedBodyCalls);
            Assert.Equal(0, coord.ConsumedCount);
            Assert.Equal(1, coord.RejectedCount);
            Assert.Equal(1, owner.CleanedCount);
            Assert.Equal(0, coord.RetainedWindowBytes);
            Assert.Equal(0, budget.OrdinaryUsedBytes);
        }

        // 3. Uncertain submission: reservation and CleanupOwner are NEVER freed prematurely on Close until settled!
        var uncertainTransport = new ScriptedTransport<int>((_, _, _) => WorkerSubmissionOutcome.Uncertain);
        using (var coord = new BoundedOrderedWorkerCoordinator<int>(103, 4, 2048, uncertainTransport, budget))
        {
            var owner = new WorkerCleanupOwner(3, coord.Guard.PlanGeneration, 300);
            WorkerSubmitStatus status = coord.TrySubmit(
                0,
                300,
                PureEffectClass.SortAcceptedKeys,
                owner,
                d => new WorkerSlotOutcome<int>(d.IntervalOrdinal, d.PlanGeneration, d.ContextGeneration, true, 7, null),
                out WorkerSubmissionReceipt? receipt);

            Assert.Equal(WorkerSubmitStatus.UncertainTransport, status);
            Assert.Equal(WorkerSubmissionReceiptState.Uncertain, receipt!.State);
            Assert.True(receipt.IsLiveForClose);

            WorkerCoordinatorCloseReport reportBeforeSettle = coord.Close();
            Assert.False(reportBeforeSettle.CleanSettlement);
            Assert.Equal(1, reportBeforeSettle.UncertainAtCloseCount);
            Assert.Equal(300, reportBeforeSettle.RemainingReservedBytes);
            Assert.Equal(0, owner.CleanedCount);
            Assert.Equal(300, budget.OrdinaryUsedBytes);

            Assert.True(coord.TrySettleUncertain(0));
            Assert.Equal(WorkerSubmissionReceiptState.Discarded, receipt.State);
            Assert.Equal(1, owner.CleanedCount);
            Assert.Equal(0, coord.RetainedWindowBytes);
            Assert.Equal(0, budget.OrdinaryUsedBytes);

            WorkerCoordinatorCloseReport reportAfterSettle = coord.Close();
            Assert.True(reportAfterSettle.CleanSettlement);
            Assert.Equal(0, reportAfterSettle.UncertainAtCloseCount);
        }

        // 4. Close during Submitting: counts Submitting item as live and forbids PureEffectClass.None (D-PAR-1).
        BoundedOrderedWorkerCoordinator<int>? coordRef = null;
        WorkerCoordinatorCloseReport? closeDuringSubmitReport = null;
        var closeMidSubmitTransport = new ScriptedTransport<int>((_, _, _) =>
        {
            closeDuringSubmitReport = coordRef!.Close();
            return WorkerSubmissionOutcome.Uncertain;
        });

        using (var coord = new BoundedOrderedWorkerCoordinator<int>(104, 4, 2048, closeMidSubmitTransport, budget))
        {
            coordRef = coord;
            var badOwner = new WorkerCleanupOwner(4, 1, 64);
            Assert.Equal(
                WorkerSubmitStatus.ForbiddenEffectClass,
                coord.TrySubmit(0, 64, PureEffectClass.None, badOwner, d => default, out _));

            var liveOwner = new WorkerCleanupOwner(5, 1, 128);
            coord.TrySubmit(0, 128, PureEffectClass.NativeByteInspection, liveOwner, d => default, out WorkerSubmissionReceipt? liveReceipt);

            Assert.NotNull(closeDuringSubmitReport);
            Assert.Equal(1, closeDuringSubmitReport!.LiveSubmittingAtCloseCount);
            Assert.False(closeDuringSubmitReport.CleanSettlement);
            Assert.Equal(WorkerSubmissionReceiptState.Uncertain, liveReceipt!.State);
            Assert.True(coord.TrySettleUncertain(0));
            Assert.Equal(0, budget.OrdinaryUsedBytes);
        }
    }

    [Fact]
    public void T_SQL_78_stale_generation_never_publishes_into_reused_slot_and_settles_through_original_owner()
    {
        Action<WorkerSlotOutcome<string>>? capturedCallback = null;
        WorkerWorkItemDescriptor? capturedItem = null;
        var manualTransport = new ScriptedTransport<string>((item, _, done) =>
        {
            capturedItem = item;
            capturedCallback = done;
            return WorkerSubmissionOutcome.Accepted;
        });

        var template = CreateMinimalTemplate("worker-gen-test");
        PlanExecutionTracker tracker = template.BeginExecution();
        var budget = new SqlExecutionBudget(4096, 1024);
        var settledPayloads = new List<object?>();

        using var coord = new BoundedOrderedWorkerCoordinator<string>(
            tracker.ExecutionId,
            maxOutOfOrderItems: 4,
            maxOutOfOrderBytes: 2048,
            manualTransport,
            budget,
            tracker,
            operatorId: 1);

        var gen1Owner = new WorkerCleanupOwner(1001, generation: 1, ownedBytes: 256, p => settledPayloads.Add(p));
        Assert.Equal(
            WorkerSubmitStatus.Submitted,
            coord.TrySubmit(0, 256, PureEffectClass.QualifiedDecodeAndPrimitive, gen1Owner, d => default, out WorkerSubmissionReceipt? gen1Receipt));

        // Requery / schema invalidation advances PlanGeneration before the gen-1 worker completes.
        long newGen = coord.Guard.InvalidatePlan("Requery invalidated schema");
        Assert.Equal(2, newGen);

        // Late gen-1 worker finishes after generation moved to 2: MUST be discarded through gen1Owner, never published!
        capturedCallback!(new WorkerSlotOutcome<string>(
            capturedItem!.IntervalOrdinal,
            PlanGeneration: 1,
            ContextGeneration: 1,
            Succeeded: true,
            Value: "stale-gen1-payload",
            PureFailure: null));

        Assert.Equal(WorkerSubmissionReceiptState.Discarded, gen1Receipt!.State);
        Assert.Equal(1, coord.StaleDiscardedCount);
        Assert.Equal(1, gen1Owner.CleanedCount);
        Assert.Equal(["stale-gen1-payload"], settledPayloads);
        Assert.Equal(0, coord.ActiveWindowItems);
        Assert.Equal(0, budget.OrdinaryUsedBytes);
        Assert.False(coord.TryConsumeNext(out _, out _));

        // Slot ordinal 0 can now be cleanly submitted under generation 2 without seeing stale gen-1 data.
        var gen2Owner = new WorkerCleanupOwner(1002, generation: 2, ownedBytes: 256);
        Assert.Equal(
            WorkerSubmitStatus.Submitted,
            coord.TrySubmit(0, 256, PureEffectClass.QualifiedDecodeAndPrimitive, gen2Owner, d => default, out _));
        capturedCallback!(new WorkerSlotOutcome<string>(0, PlanGeneration: 2, ContextGeneration: 1, true, "fresh-gen2-payload", null));

        Assert.True(coord.TryConsumeNext(out WorkerSlotOutcome<string> fresh, out SqlFailure? fail));
        Assert.Null(fail);
        Assert.Equal("fresh-gen2-payload", fresh.Value);

        InstalledPlanDiagnostic diag = tracker.CaptureSnapshot();
        Assert.Contains(diag.ContinuationEvents, e => e.Kind == PlanContinuationEventKind.SpeculativePreparationDiscarded);
    }

    // =========================================================================
    // T-SQL-79: Stalled interval 0, bounded item+byte window, deferred pure failure & TOP early stop
    // =========================================================================

    [Fact]
    public void T_SQL_79_stalled_interval_zero_bounds_item_and_byte_window_and_suppresses_later_pure_failure_on_top_stop()
    {
        var pending = new Dictionary<long, (WorkerWorkItemDescriptor Item, Action<WorkerSlotOutcome<int>> Done)>();
        var manualTransport = new ScriptedTransport<int>((item, _, done) =>
        {
            pending[item.IntervalOrdinal] = (item, done);
            return WorkerSubmissionOutcome.Accepted;
        });

        var template = CreateMinimalTemplate("worker-window-test");
        PlanExecutionTracker tracker = template.BeginExecution();
        var budget = new SqlExecutionBudget(ordinaryLimitBytes: 1024, cleanupReserveBytes: 512);

        using var coord = new BoundedOrderedWorkerCoordinator<int>(
            tracker.ExecutionId,
            maxOutOfOrderItems: 3,
            maxOutOfOrderBytes: 768,
            manualTransport,
            budget,
            tracker,
            operatorId: 1);

        var owners = new WorkerCleanupOwner[4];
        for (int i = 0; i < 4; i++)
        {
            owners[i] = new WorkerCleanupOwner((ulong)(i + 1), 1, 256);
        }

        // Submit intervals 0, 1, 2 (3 items = 768 bytes, hitting both item cap 3 and byte cap 768).
        Assert.Equal(WorkerSubmitStatus.Submitted, coord.TrySubmit(0, 256, PureEffectClass.QualifiedDecodeAndPrimitive, owners[0], d => default, out _));
        Assert.Equal(WorkerSubmitStatus.Submitted, coord.TrySubmit(1, 256, PureEffectClass.QualifiedDecodeAndPrimitive, owners[1], d => default, out _));
        Assert.Equal(WorkerSubmitStatus.Submitted, coord.TrySubmit(2, 256, PureEffectClass.QualifiedDecodeAndPrimitive, owners[2], d => default, out _));

        // Intervals 1 and 2 finish out of order while interval 0 stalls; interval 2 hits a pure division-by-zero failure!
        pending[1].Done(new WorkerSlotOutcome<int>(1, 1, 1, true, 100, null, DecodedBytes: 256));
        pending[2].Done(new WorkerSlotOutcome<int>(2, 1, 1, false, 0, SqlFailure.Ace(SqlPhase.Read, 11, "Division by zero")));

        // Interval 0 is still stalled -> intervals 1..2 keep their reservations, and interval 3 MUST be refused (WindowFull)!
        Assert.False(coord.TryConsumeNext(out _, out _));
        Assert.Equal(3, coord.ActiveWindowItems);
        Assert.Equal(768, coord.RetainedWindowBytes);
        Assert.Equal(768, budget.OrdinaryUsedBytes);
        Assert.Equal(
            WorkerSubmitStatus.WindowFull,
            coord.TrySubmit(3, 256, PureEffectClass.QualifiedDecodeAndPrimitive, owners[3], d => default, out _));

        // Now interval 0 completes; caller consumes 0 and 1, then TOP stops BEFORE interval 2!
        pending[0].Done(new WorkerSlotOutcome<int>(0, 1, 1, true, 50, null, DecodedBytes: 256));
        Assert.True(coord.TryConsumeNext(out WorkerSlotOutcome<int> o0, out _));
        Assert.True(o0.Succeeded);
        Assert.Equal(50, o0.Value);

        Assert.True(coord.TryConsumeNext(out WorkerSlotOutcome<int> o1, out _));
        Assert.True(o1.Succeeded);
        Assert.Equal(100, o1.Value);

        // TOP reached after interval 1 -> StopEarly cleanly discards interval 2's pure failure without publishing it!
        int discarded = coord.StopEarly("TOP cutoff reached before interval 2");
        Assert.Equal(1, discarded);
        Assert.Equal(1, owners[2].CleanedCount);
        Assert.Equal(0, coord.RetainedWindowBytes);
        Assert.Equal(0, budget.OrdinaryUsedBytes);

        InstalledPlanDiagnostic diag = tracker.CaptureSnapshot();
        Assert.Contains(diag.ContinuationEvents, e =>
            e.Kind == PlanContinuationEventKind.SpeculativePreparationDiscarded
            && e.Cause.Contains("TOP cutoff", StringComparison.Ordinal));
    }

    [Fact]
    public void T_SQL_79_real_accdb_top_stops_before_bad_row_and_matches_serial_error_at_cutoff()
    {
        // Retained oracle record: evidence/r-par-1/err-top-stops-before-bad-row (r-par-1-error.accdb: ER has zm = 0 at id = 100).
        if (!SqlFixture.Retained(RPar1ErrorSha))
        {
            return;
        }
        var db = new SqlFixture(RPar1ErrorSha);

        // Case A: TOP 99 stops before id = 100 (zm = 0) -> zero error, exact 99 rows matching serial SelectCursor!
        using BoundSelect? plan99 = BoundSelect.Prepare("SELECT TOP 99 id, 1 / zm AS e FROM ER ORDER BY id", db, out SqlFailure? prep99);
        Assert.Null(prep99);

        var planCache = new PreparedPlanCache();
        var opts = new SqlExecutionOptions
        {
            PlanCache = planCache,
            WorkloadFamily = WorkloadFamily.BulkSqlResidentOrSpilled,
        };
        (PhysicalPlan phys99, _) = SelectCursor.ExplainPlan(plan99!, db, ResultKind.Snapshot, WorkloadFamily.BulkSqlResidentOrSpilled, planCache);
        Assert.Contains(phys99.EnumerateNodes(), static n => n.SortEliminated || n.Kind is PhysicalOperatorKind.TopNHeap or PhysicalOperatorKind.Sort);

        List<NativeVariant[]> live99 = DrainSerialExact(plan99!, db, ResultKind.Snapshot, out SqlFailure? liveErr99, opts, out InstalledPlanDiagnostic? diag99);
        List<NativeVariant[]> serial99 = DrainSerialExact(plan99!, db, ResultKind.Snapshot, out SqlFailure? serialErr99);
        try
        {
            Assert.Null(liveErr99);
            Assert.Null(serialErr99);
            Assert.Equal(99, live99.Count);
            AssertRowsExactEqual(serial99, live99);
            Assert.NotNull(diag99);
            Assert.True(diag99!.HasExecuted);
            Assert.Equal("Completed", diag99.CompletionDisposition);
        }
        finally
        {
            DisposeVariantRows(live99);
            DisposeVariantRows(serial99);
        }

        // Case B: TOP 100 reaches id = 100 (zm = 0) -> surfaces exact same ACE error as serial SelectCursor!
        using BoundSelect? plan100 = BoundSelect.Prepare("SELECT TOP 100 id, 1 / zm AS e FROM ER ORDER BY id", db, out SqlFailure? prep100);
        Assert.Null(prep100);

        List<NativeVariant[]> live100 = DrainSerialExact(plan100!, db, ResultKind.Snapshot, out SqlFailure? liveErr100, opts, out _);
        List<NativeVariant[]> serial100 = DrainSerialExact(plan100!, db, ResultKind.Snapshot, out SqlFailure? serialErr100);
        DisposeVariantRows(live100);
        DisposeVariantRows(serial100);
        Assert.NotNull(liveErr100);
        Assert.NotNull(serialErr100);
        Assert.Equal(serialErr100!.Number, liveErr100!.Number);
    }

    // =========================================================================
    // T-SQL-80: F-115 binary64 [2^53, 1, -2^53] 0-vs-1 witness + real ACCDB & MDB parity
    // =========================================================================

    [Fact]
    public void T_SQL_80_figure_F115_binary64_witness_and_real_accdb_fold_bit_parity()
    {
        // 1. Direct Figure F-115 witness: [2^53, 1.0, -2^53]
        ReadOnlySpan<double> f115 = SerialDoubleFoldEnforcer.Figure115Witness;
        double serialFold = SerialDoubleFoldEnforcer.AccumulateSerial(f115);
        double naiveChunkSum = f115[0] + (f115[1] + f115[2]); // [2^53] + ([1 + -2^53]) = 1.0 (WRONG!)

        Assert.Equal(0.0, serialFold);
        Assert.Equal(0L, BitConverter.DoubleToInt64Bits(serialFold));
        Assert.Equal(1.0, naiveChunkSum);

        // Parallel partial-state folding MUST be refused for binary64 SUM/AVG/VAR/STDEV!
        foreach (string agg in new[] { "SUM", "AVG", "VAR", "VARP", "STDEV", "STDEVP" })
        {
            Assert.False(SerialDoubleFoldEnforcer.CanUseParallelPartialStateFold(agg, isFloatingPoint: true, out RewriteIneligibilityReason reason));
            Assert.Equal(RewriteIneligibilityReason.UnprovedAssociativeFold, reason);
        }

        // Parallel preparation + caller-ordered serial accumulation preserves exact 0.0 bits!
        double workerPreparedSum = SerialDoubleFoldEnforcer.ExecuteWorkerPreparedSerialSum(f115.ToArray(), chunkSize: 1);
        Assert.Equal(BitConverter.DoubleToInt64Bits(serialFold), BitConverter.DoubleToInt64Bits(workerPreparedSum));

        // 2. Real frozen ACCDB oracle witness: evidence/r-par-1/fold-double-large-partials (r-par-1-fold2.accdb).
        // Group g = 3 in FL has [2^53, 4096 ones, -2^53] -> ACE serial SUM(d) = 0.0 (exact 0 bits), whereas partial sums give 4096.0!
        if (!SqlFixture.Retained(RPar1Fold2Sha))
        {
            return;
        }
        var foldDb = new SqlFixture(RPar1Fold2Sha);
        using BoundSelect? sumPlan = BoundSelect.Prepare("SELECT Sum(d) AS s FROM FL WHERE g = 3", foldDb, out SqlFailure? pf);
        Assert.Null(pf);

        var foldCache = new PreparedPlanCache();
        var opts = new SqlExecutionOptions
        {
            PlanCache = foldCache,
            WorkloadFamily = WorkloadFamily.BulkSqlResidentOrSpilled,
        };
        List<NativeVariant[]> liveRows = DrainSerialExact(sumPlan!, foldDb, ResultKind.Snapshot, out SqlFailure? liveErr, opts, out InstalledPlanDiagnostic? postDiag);
        List<NativeVariant[]> serial = DrainSerialExact(sumPlan!, foldDb, ResultKind.Snapshot, out SqlFailure? serialErr);
        try
        {
            Assert.Null(liveErr);
            Assert.Null(serialErr);
            Assert.Single(liveRows);
            Assert.Equal((ushort)VarType.R8, liveRows[0][0].Vt);
            Assert.Equal(0L, BitConverter.DoubleToInt64Bits(liveRows[0][0].Double));
            AssertRowsExactEqual(serial, liveRows);
            Assert.NotNull(postDiag);
            Assert.True(postDiag!.HasExecuted);
            Assert.Equal("Completed", postDiag.CompletionDisposition);
        }
        finally
        {
            DisposeVariantRows(liveRows);
            DisposeVariantRows(serial);
        }
    }

    [Theory]
    [InlineData(BigSha, "SELECT ID, V FROM Big WHERE ID >= 100 AND ID <= 250")]
    [InlineData(BigSha, "SELECT ID, V FROM Big ORDER BY ID DESC")]
    [InlineData(BigSha, "SELECT TOP 20 ID, V FROM Big ORDER BY ID ASC")]
    [InlineData(BigSha, "SELECT DISTINCT V FROM Big ORDER BY 1")]
    [InlineData(RPar1OrderMdbSha, "SELECT ins, k FROM OT5 ORDER BY k, ins")]
    [InlineData(RPar1OrderMdbSha, "SELECT TOP 20 ins, k FROM OT3 ORDER BY ins")]
    [InlineData(RPar1OrderMdbSha, "SELECT ins, k FROM OT3 WHERE ins >= 10 AND ins <= 40")]
    [InlineData(RSql13bMainSha, "SELECT id, v FROM GA WHERE id >= 2 AND id <= 5")]
    public void T_SQL_80_real_accdb_and_mdb_specialized_vs_serial_exact_parity(string sha256, string sql)
    {
        if (!SqlFixture.Retained(sha256))
        {
            return;
        }
        var db = new SqlFixture(sha256);
        using BoundSelect? bound = BoundSelect.Prepare(sql, db, out SqlFailure? prepFail);
        Assert.Null(prepFail);

        List<NativeVariant[]> serialRows = DrainSerialExact(bound!, db, ResultKind.Snapshot, out SqlFailure? serialFail);
        List<NativeVariant[]>? spilledRows = null;
        try
        {
            Assert.Null(serialFail);

            using var store = new MemorySqlTempStore();
            var budget = new SqlExecutionBudget(ordinaryLimitBytes: 2048, cleanupReserveBytes: 8192, residentDirectoryLimitBytes: 2048);
            var opts = new SqlExecutionOptions
            {
                Budget = budget,
                TempStore = store,
                MaxDirectoryEntries = 8,
                MaxMergeFanIn = 3,
                WorkloadFamily = WorkloadFamily.BulkSqlResidentOrSpilled,
            };

            spilledRows = DrainSerialExact(bound!, db, ResultKind.Snapshot, out SqlFailure? spillFail, opts, out InstalledPlanDiagnostic? postDiag);
            Assert.Null(spillFail);
            AssertRowsExactEqual(serialRows, spilledRows);
            Assert.Equal(store.CreatedCount, store.DeletedCount);
            Assert.Equal(0, budget.OrdinaryUsedBytes);
            Assert.NotNull(postDiag);
            Assert.True(postDiag!.HasExecuted);
            Assert.True(postDiag.ExportSqlPlanCounters().IsActualExecutedPath);
        }
        finally
        {
            DisposeVariantRows(serialRows);
            if (spilledRows is not null)
            {
                DisposeVariantRows(spilledRows);
            }
        }
    }

    // =========================================================================
    // T-SQL-81: Reentry / Close invalidation and queued ancestor dependency deadlock prevention
    // =========================================================================

    [Fact]
    public void T_SQL_81_reentry_invalidation_non_replay_and_queued_ancestor_deadlock_prevention()
    {
        var guard = new ReentryAndAncestorGuard(executionId: 77, initialPlanGeneration: 1, initialContextGeneration: 1);

        // Accepted semantic occurrences (e.g. callback or aggregate step) NEVER replay after reentry!
        Assert.True(guard.TryAcceptOccurrenceOnce(0));
        Assert.True(guard.TryAcceptOccurrenceOnce(1));
        Assert.False(guard.TryAcceptOccurrenceOnce(1));
        Assert.Equal(2, guard.AcceptedSemanticFrontier);

        // Enter blocking call holding grant 9001 and owning queued predecessor ordinal 3 on shared queue 500.
        using (guard.EnterCallFrame(heldGrantId: 9001, queuedPredecessorOrdinal: 3, queuedPredecessorQueueId: 500))
        {
            // Self-execution nested wait MUST be refused immediately (zero self-deadlock!).
            Assert.False(guard.CanWaitForWorker(targetExecutionId: 77, requiredPredecessorOrdinal: null, requiredGrantId: null, out SqlFailure? selfRefusal));
            Assert.NotNull(selfRefusal);
            Assert.Equal("Worker.AncestorDependencyDeadlockPrevented", selfRefusal!.NotModelled);

            // Ancestor-held grant dependency MUST be refused immediately!
            Assert.False(guard.CanWaitForWorker(targetExecutionId: 88, requiredPredecessorOrdinal: null, requiredGrantId: 9001, out SqlFailure? grantRefusal));
            Assert.NotNull(grantRefusal);
            Assert.Equal("Worker.AncestorGrantDeadlockPrevented", grantRefusal!.NotModelled);

            // Queued predecessor on the SAME shared queue owned by suspended ancestor MUST be refused!
            Assert.False(guard.CanWaitForWorker(targetExecutionId: 88, requiredPredecessorOrdinal: 3, requiredGrantId: null, out SqlFailure? predRefusal, requiredPredecessorQueueId: 500));
            Assert.NotNull(predRefusal);
            Assert.Equal("Worker.QueuedPredecessorDeadlockPrevented", predRefusal!.NotModelled);

            // An independent nested execution with its own distinct queue ID (88) waiting on ordinal 3 is NOT falsely refused!
            Assert.True(guard.CanWaitForWorker(targetExecutionId: 88, requiredPredecessorOrdinal: 3, requiredGrantId: null, out SqlFailure? unrelatedRefusal, requiredPredecessorQueueId: 88));
            Assert.Null(unrelatedRefusal);

            // Coordinator WaitAndConsumeNext also detects ancestor cycle immediately without blocking!
            var manualTransport = new ScriptedTransport<int>((_, _, _) => WorkerSubmissionOutcome.Accepted);
            using var coord = new BoundedOrderedWorkerCoordinator<int>(77, 2, 1024, manualTransport, guard: guard);
            var owner = new WorkerCleanupOwner(1, 1, 64);
            Assert.Equal(WorkerSubmitStatus.Submitted, coord.TrySubmit(0, 64, PureEffectClass.NativeByteInspection, owner, d => default, out _));

            Assert.False(coord.WaitAndConsumeNext(TimeSpan.FromSeconds(5), out _, out SqlFailure? waitFail));
            Assert.NotNull(waitFail);
            Assert.Equal("Worker.AncestorDependencyDeadlockPrevented", waitFail!.NotModelled);
        }

        // Reentry during projection/aggregate/cleanup invalidates plan generation or closes cursor.
        var guard2 = new ReentryAndAncestorGuard(executionId: 99, initialPlanGeneration: 1, initialContextGeneration: 1);
        Assert.True(guard2.ValidateGenerations(1, 1, out _));

        guard2.InvalidateContext("callback altered parameter/view");
        Assert.False(guard2.ValidateGenerations(1, 1, out SqlFailure? ctxFail));
        Assert.NotNull(ctxFail);
        Assert.Equal("Worker.GenerationInvalidated", ctxFail!.NotModelled);

        guard2.MarkClosed("reentrant Close during projection");
        Assert.False(guard2.ValidateGenerations(1, 2, out SqlFailure? closeFail));
        Assert.NotNull(closeFail);
        Assert.Equal(SqlFailureKind.Canceled, closeFail!.Kind);
    }

    // =========================================================================
    // T-SQL-82 & T-EVID-38: Pre/post InstalledPlanDiagnostic, 5 continuation events, seek-to-scan honesty
    // =========================================================================

    [Fact]
    public void T_SQL_82_and_T_EVID_38_pre_post_diagnostics_seek_fallback_honesty_and_continuation_ledger()
    {
        if (!SqlFixture.Retained(BigSha))
        {
            return;
        }
        var db = new SqlFixture(BigSha);

        // 1. Seek vs runtime seek-to-scan fallback honesty (T-SQL-82):
        // An advertised seek CANNOT be counted as executed after a runtime scan fallback!
        using BoundSelect? seekBound = BoundSelect.Prepare("SELECT ID, V FROM Big WHERE ID >= 10 AND ID <= 25", db, out SqlFailure? pf);
        Assert.Null(pf);

        var cache = new PreparedPlanCache();
        (PhysicalPlan seekPlan, InstalledPlanDiagnostic preOnly) = SelectCursor.ExplainPlan(
            seekBound!, db, ResultKind.Snapshot, WorkloadFamily.BulkSqlResidentOrSpilled, cache);
        InstalledOperatorNode seekOp = Assert.Single(preOnly.OperatorGraph, static n => n.Kind == PlanOperatorKind.IndexSeek);

        // Pre-execution snapshot: HasExecuted=false, IsActualExecutedPath=false, ExecutedIndexSeek=false, predicted != actual!
        Assert.Equal(InstalledPlanDiagnostic.CurrentSchemaVersion, preOnly.SchemaVersion);
        Assert.False(preOnly.HasExecuted);
        Assert.False(preOnly.IsActualExecutedPath);
        Assert.False(preOnly.ExecutedIndexSeek(seekOp.OperatorId));
        Assert.Equal("NotExecuted", preOnly.CompletionDisposition);
        SqlPlanCounterExport preCounters = preOnly.ExportSqlPlanCounters();
        Assert.False(preCounters.IsActualExecutedPath);
        Assert.Equal(0, preCounters.DemandedRows);

        // Real seek execution -> ExecutedIndexSeek is TRUE, distinct ExecutionId from preOnly!
        var seekOpts = new SqlExecutionOptions { PlanCache = cache };
        List<NativeVariant[]> seekRows = DrainSerialExact(seekBound!, db, ResultKind.Snapshot, out SqlFailure? seekFail, seekOpts, out InstalledPlanDiagnostic? seekDiag);
        List<NativeVariant[]>? fallbackRows = null;
        try
        {
            Assert.Null(seekFail);
            Assert.Equal(16, seekRows.Count);
            Assert.NotNull(seekDiag);
            Assert.NotEqual(preOnly.ExecutionId, seekDiag!.ExecutionId);
            Assert.Equal(preOnly.PlanId, seekDiag.PlanId);
            Assert.True(seekDiag.HasExecuted);
            Assert.True(seekDiag.ExecutedIndexSeek(seekOp.OperatorId));
            SqlPlanCounterExport seekCounters = seekDiag.ExportSqlPlanCounters();
            Assert.True(seekCounters.IsActualExecutedPath);
            Assert.Equal(16, seekCounters.DemandedRows);
            Assert.True(seekCounters.DemandedBytes > 0);

            // Runtime seek-to-scan fallback (OpenIndex returns null) -> records QualifiedPhysicalSegmentReplaced AND ExecutedIndexSeek MUST be FALSE!
            var noIndexDb = new NullIndexSqlDatabase(db);
            using BoundSelect? fbBound = BoundSelect.Prepare("SELECT ID, V FROM Big WHERE ID >= 10 AND ID <= 25", noIndexDb, out SqlFailure? fbPrep);
            Assert.Null(fbPrep);
            fallbackRows = DrainSerialExact(fbBound!, noIndexDb, ResultKind.Snapshot, out SqlFailure? fbFail, options: null, out InstalledPlanDiagnostic? fbDiag);
            Assert.Null(fbFail);
            AssertRowsExactEqual(seekRows, fallbackRows);
            Assert.NotNull(fbDiag);
            InstalledOperatorNode fbSeekOp = Assert.Single(fbDiag!.OperatorGraph, static n => n.Kind == PlanOperatorKind.IndexSeek);
            Assert.False(fbDiag.ExecutedIndexSeek(fbSeekOp.OperatorId));
            Assert.Contains(fbDiag.ContinuationEvents, e =>
                e.Kind == PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced
                && e.OperatorId == fbSeekOp.OperatorId);
        }
        finally
        {
            DisposeVariantRows(seekRows);
            if (fallbackRows is not null)
            {
                DisposeVariantRows(fallbackRows);
            }
        }

        // 2. Real ExternalMergeSort spill records RunSpilled + MergeFanInSelected + sql.plan.spill-bytes/files!
        using BoundSelect? sortBound = BoundSelect.Prepare("SELECT ID, V FROM Big WHERE ID <= 250 ORDER BY V DESC, ID ASC", db, out SqlFailure? sf);
        Assert.Null(sf);
        using (var store = new MemorySqlTempStore())
        {
            var spillOpts = new SqlExecutionOptions
            {
                Budget = new SqlExecutionBudget(2048, 8192, 2048),
                TempStore = store,
                MaxDirectoryEntries = 4,
                MaxMergeFanIn = 2,
            };
            List<NativeVariant[]> sortRows = DrainSerialExact(sortBound!, db, ResultKind.Snapshot, out SqlFailure? sortFail, spillOpts, out InstalledPlanDiagnostic? sortDiag);
            try
            {
                Assert.Null(sortFail);
                Assert.Equal(250, sortRows.Count);
                Assert.NotNull(sortDiag);
                Assert.Contains(sortDiag!.ContinuationEvents, e => e.Kind == PlanContinuationEventKind.RunSpilled);
                Assert.Contains(sortDiag.ContinuationEvents, e => e.Kind == PlanContinuationEventKind.MergeFanInSelected);
                SqlPlanCounterExport sortCounters = sortDiag.ExportSqlPlanCounters();
                Assert.True(sortCounters.SpillBytes > 0);
                Assert.True(sortCounters.SpillFiles > 0);
                Assert.Equal(sortCounters.SpillBytes, sortCounters.Counters[SqlPlanCounterExport.SpillBytesName]);
            }
            finally
            {
                DisposeVariantRows(sortRows);
            }
        }

        // 3. Real SpillableHashDistinct spill records HashStateTransferred!
        using BoundSelect? distBound = BoundSelect.Prepare("SELECT DISTINCT V FROM Big WHERE ID <= 250 ORDER BY 1", db, out SqlFailure? df);
        Assert.Null(df);
        using (var store = new MemorySqlTempStore())
        {
            var hashSpillOpts = new SqlExecutionOptions
            {
                Budget = new SqlExecutionBudget(512, 8192, 512),
                TempStore = store,
                MaxDirectoryEntries = 4,
                MaxMergeFanIn = 2,
            };
            List<NativeVariant[]> distRows = DrainSerialExact(distBound!, db, ResultKind.Snapshot, out SqlFailure? distFail, hashSpillOpts, out InstalledPlanDiagnostic? distDiag);
            try
            {
                Assert.Null(distFail);
                Assert.NotNull(distDiag);
                Assert.Contains(distDiag!.ContinuationEvents, e => e.Kind == PlanContinuationEventKind.HashStateTransferred);
            }
            finally
            {
                DisposeVariantRows(distRows);
            }
        }
    }

    // =========================================================================
    // T-SQL-83, T-EXPR-31/67..71, T-EVID-32/43: All 9 Figure F-116 rules,
    // disposable statistics, 3 workload families, and A/A noise-controlled gate
    // =========================================================================

    [Fact]
    public void T_SQL_83_and_T_EXPR_31_all_nine_figure_F116_rules_admitted_and_refused()
    {
        if (!SqlFixture.Retained(BigSha) || !SqlFixture.Retained(RSql13bMainSha) || !SqlFixture.Retained(RPar1ErrorSha) || !SqlFixture.Retained(RDefCursorDaoSha))
        {
            return;
        }
        var bigDb = new SqlFixture(BigSha);
        var mainDb = new SqlFixture(RSql13bMainSha);
        var errDb = new SqlFixture(RPar1ErrorSha);

        static PhysicalPlan PlanLive(BoundSelect bound, ISqlDatabase db, ResultKind kind = ResultKind.Snapshot, LogicalOptimizerOptions? optOptions = null)
        {
            LogicalPlan logical = LogicalPlanBuilder.Build(bound, db, kind);
            OptimizedLogicalPlan optimized = LogicalOptimizer.Optimize(logical, optOptions);
            return new AccessPathSelector().Plan(optimized, WorkloadFamily.BulkSqlResidentOrSpilled);
        }

        // Rule 1: FieldParameterComparisonToIndexRange — Admitted (integer) vs Refused (UnprovedTextRange & EffectfulDemand/non-sargable)
        using BoundSelect? r1Good = BoundSelect.Prepare("SELECT ID, V FROM Big WHERE ID >= 10 AND ID <= 50", bigDb, out _);
        PhysicalPlan planR1Good = PlanLive(r1Good!, bigDb);
        Assert.Contains(planR1Good.RewriteDecisions, d => d.RuleId == RewriteRuleId.FieldParameterComparisonToIndexRange && d.Admitted);

        using var textIdxDb = new WritableSqlFixture("ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8");
        Assert.True(ActionExecutor.Execute("CREATE TABLE TextIdx (ID LONG CONSTRAINT PK_TextIdx PRIMARY KEY, S TEXT(20))", textIdxDb, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_TextIdx_S ON TextIdx (S)", textIdxDb, options: 128).Succeeded);
        textIdxDb.OnSchemaPublished(textIdxDb.PageCount);

        using BoundSelect? r1Text = BoundSelect.Prepare("SELECT S FROM TextIdx WHERE S >= 'a' AND S <= 'z'", textIdxDb, out _);
        PhysicalPlan planR1Text = PlanLive(r1Text!, textIdxDb);
        Assert.Contains(planR1Text.RewriteDecisions, d =>
            d.RuleId == RewriteRuleId.FieldParameterComparisonToIndexRange
            && !d.Admitted
            && d.IneligibilityReason == RewriteIneligibilityReason.UnprovedTextRange);

        // Rule 2: NativeTraversalToOrderBySatisfaction — Admitted (unique PK) vs Refused (IncompatibleOrdering on non-indexed V)
        using BoundSelect? r2Good = BoundSelect.Prepare("SELECT ID, V FROM Big ORDER BY ID DESC", bigDb, out _);
        PhysicalPlan planR2Good = PlanLive(r2Good!, bigDb);
        Assert.Contains(planR2Good.RewriteDecisions, d => d.RuleId == RewriteRuleId.NativeTraversalToOrderBySatisfaction && d.Admitted);

        using BoundSelect? r2Bad = BoundSelect.Prepare("SELECT ID, V FROM Big ORDER BY ID, V", bigDb, out _);
        PhysicalPlan planR2Bad = PlanLive(r2Bad!, bigDb);
        Assert.Contains(planR2Bad.RewriteDecisions, d =>
            d.RuleId == RewriteRuleId.NativeTraversalToOrderBySatisfaction
            && !d.Admitted
            && d.IneligibilityReason == RewriteIneligibilityReason.IncompatibleOrdering);

        // Rule 3: PushFilterBelowInnerJoin — Admitted (pure single-side) vs Refused (EffectfulDemand on 1 / a.id, T-EXPR-31)
        using BoundSelect? r3Good = BoundSelect.Prepare("SELECT a.id FROM GA AS a INNER JOIN GA AS b ON a.id = b.id WHERE a.id > 2", mainDb, out _);
        PhysicalPlan planR3Good = PlanLive(r3Good!, mainDb);
        Assert.Contains(planR3Good.RewriteDecisions, d => d.RuleId == RewriteRuleId.PushFilterBelowInnerJoin && d.Admitted);

        using BoundSelect? r3Bad = BoundSelect.Prepare("SELECT a.id FROM GA AS a INNER JOIN GA AS b ON a.id = b.id WHERE 1 / a.id > 0", mainDb, out _);
        PhysicalPlan planR3Bad = PlanLive(r3Bad!, mainDb);
        Assert.Contains(planR3Bad.RewriteDecisions, d =>
            d.RuleId == RewriteRuleId.PushFilterBelowInnerJoin
            && !d.Admitted
            && d.IneligibilityReason == RewriteIneligibilityReason.EffectfulDemand);

        // Rule 4: PushFilterBelowOuterJoinOrReduce — Refused (UnprovedNullOrRowCoverage on IsNull) vs Admitted (null-rejecting b.id > 0)
        using BoundSelect? r4NonNullRejecting = BoundSelect.Prepare("SELECT a.id, b.v FROM GA AS a LEFT JOIN GA AS b ON a.id = b.id WHERE b.id IS NULL", mainDb, out _);
        PhysicalPlan planR4Refused = PlanLive(r4NonNullRejecting!, mainDb);
        Assert.Contains(planR4Refused.RewriteDecisions, d =>
            d.RuleId == RewriteRuleId.PushFilterBelowOuterJoinOrReduce
            && !d.Admitted
            && d.IneligibilityReason == RewriteIneligibilityReason.UnprovedNullOrRowCoverage);

        using BoundSelect? r4NullRejecting = BoundSelect.Prepare("SELECT a.id, b.v FROM GA AS a LEFT JOIN GA AS b ON a.id = b.id WHERE b.id > 0", mainDb, out _);
        PhysicalPlan planR4Admitted = PlanLive(r4NullRejecting!, mainDb);
        Assert.Contains(planR4Admitted.RewriteDecisions, d => d.RuleId == RewriteRuleId.PushFilterBelowOuterJoinOrReduce && d.Admitted);

        // Rule 5: PruneDisplayedExpression — Refused (EffectfulDemand & UpdateProvenanceRequired) vs Admitted (pure unused derived col)
        using BoundSelect? r5Hazard = BoundSelect.Prepare("SELECT d.id FROM (SELECT id, 1 / zm AS e FROM ER) AS d", errDb, out _);
        PhysicalPlan planR5Hazard = PlanLive(r5Hazard!, errDb);
        Assert.Contains(planR5Hazard.RewriteDecisions, d =>
            d.RuleId == RewriteRuleId.PruneDisplayedExpression
            && !d.Admitted
            && d.IneligibilityReason == RewriteIneligibilityReason.EffectfulDemand);

        using BoundSelect? r5Dynaset = BoundSelect.Prepare("SELECT ID FROM Big", bigDb, out _);
        PhysicalPlan planR5Prov = PlanLive(r5Dynaset!, bigDb, ResultKind.Dynaset);
        Assert.Contains(planR5Prov.RewriteDecisions, d =>
            d.RuleId == RewriteRuleId.PruneDisplayedExpression
            && !d.Admitted
            && d.IneligibilityReason == RewriteIneligibilityReason.UpdateProvenanceRequired);

        using BoundSelect? r5Pure = BoundSelect.Prepare("SELECT d.ID FROM (SELECT ID, V FROM Big) AS d", bigDb, out _);
        PhysicalPlan planR5Pure = PlanLive(r5Pure!, bigDb);
        Assert.Contains(planR5Pure.RewriteDecisions, d => d.RuleId == RewriteRuleId.PruneDisplayedExpression && d.Admitted);

        // Rule 6: ReorderInnerJoins — Admitted on pure inner join vs Refused (EffectfulDemand) on fallible inner join
        Assert.Contains(planR3Good.RewriteDecisions, d => d.RuleId == RewriteRuleId.ReorderInnerJoins && d.Admitted);

        using BoundSelect? r6Effectful = BoundSelect.Prepare("SELECT a.id FROM ER AS a INNER JOIN ER AS b ON 1 / a.zm = b.id", errDb, out _);
        PhysicalPlan planR6Effectful = PlanLive(r6Effectful!, errDb);
        Assert.Contains(planR6Effectful.RewriteDecisions, d =>
            d.RuleId == RewriteRuleId.ReorderInnerJoins
            && !d.Admitted
            && d.IneligibilityReason == RewriteIneligibilityReason.EffectfulDemand);

        // Rule 7: DecorrelateOrMemoizeNestedQuery — Refused by default (UnprovedCorrelationOrCardinality) vs Admitted when unnesting enabled
        using BoundSelect? r7Sub = BoundSelect.Prepare("SELECT id FROM GA WHERE EXISTS (SELECT 1 FROM GA AS x WHERE x.id = GA.id)", mainDb, out _);
        PhysicalPlan planR7Refused = PlanLive(r7Sub!, mainDb, optOptions: new LogicalOptimizerOptions(EnableSubqueryUnnesting: false));
        Assert.Contains(planR7Refused.RewriteDecisions, d =>
            d.RuleId == RewriteRuleId.DecorrelateOrMemoizeNestedQuery
            && !d.Admitted
            && d.IneligibilityReason == RewriteIneligibilityReason.UnprovedCorrelationOrCardinality);

        PhysicalPlan planR7Good = PlanLive(r7Sub!, mainDb, optOptions: new LogicalOptimizerOptions(EnableSubqueryUnnesting: true));
        Assert.Contains(planR7Good.RewriteDecisions, d => d.RuleId == RewriteRuleId.DecorrelateOrMemoizeNestedQuery && d.Admitted);

        // Rule 8: HashOrPartitionWork — Admitted on unindexed equi-join DPccp (GraceHashJoin) vs Refused (UnprovedAssociativeFold) for floating-point parallel fold
        using BoundSelect? r8HashJoin = BoundSelect.Prepare("SELECT a.ID FROM Big AS a INNER JOIN Big AS b ON a.V = b.V", bigDb, out _);
        PhysicalPlan planR8Hash = PlanLive(r8HashJoin!, bigDb);
        Assert.Contains(planR8Hash.RewriteDecisions, d => d.RuleId == RewriteRuleId.HashOrPartitionWork && d.Admitted);
        Assert.False(SerialDoubleFoldEnforcer.CanUseParallelPartialStateFold("SUM", isFloatingPoint: true, out RewriteIneligibilityReason fpReason));
        Assert.Equal(RewriteIneligibilityReason.UnprovedAssociativeFold, fpReason);

        // Rule 9: BatchOrWorkerSpecialization — Admitted (bulk pure) vs Refused (DirectDaoRowLoop & ForeignCallbackOnWorkerDisallowed)
        var costModel = new SqlCostModel();
        var gate = new MeasuredSpecializationGate(minNetGainRatio: 0.01);
        SqlCostBreakdown bulkSerial = costModel.Estimate(new EstimatedOperationCounts(100, 2_000_000, 50_000, 50_000, 0, 4096, 0, 1), WorkloadFamily.BulkSqlResidentOrSpilled);
        SqlCostBreakdown bulkWorker = costModel.Estimate(new EstimatedOperationCounts(100, 1_100_000, 25_000, 25_000, 0, 32_768, 4, 2), WorkloadFamily.BulkSqlResidentOrSpilled);

        SpecializationGateDecision r9Bulk = gate.Evaluate(WorkloadFamily.BulkSqlResidentOrSpilled, SpecializationCandidateVariant.MultiWorker, serialEquivalenceCertified: true, hasForeignOrHostCalls: false, bulkSerial, bulkWorker);
        Assert.True(r9Bulk.Admitted);

        SpecializationGateDecision r9Dao = gate.Evaluate(WorkloadFamily.DirectDaoRowLoop, SpecializationCandidateVariant.MultiWorker, serialEquivalenceCertified: true, hasForeignOrHostCalls: false, bulkSerial, bulkWorker, isSingleRowMoveNext: true);
        Assert.False(r9Dao.Admitted);
        Assert.Equal(RewriteIneligibilityReason.WorkloadFamilyDisallowed, r9Dao.IneligibilityReason);

        SpecializationGateDecision r9Foreign = gate.Evaluate(WorkloadFamily.BulkSqlResidentOrSpilled, SpecializationCandidateVariant.MultiWorker, serialEquivalenceCertified: true, hasForeignOrHostCalls: true, bulkSerial, bulkWorker);
        Assert.False(r9Foreign.Admitted);
        Assert.Equal(RewriteIneligibilityReason.ForeignCallbackOnWorkerDisallowed, r9Foreign.IneligibilityReason);
    }

    [Fact]
    public void T_SQL_83_and_T_EVID_43_cost_model_workload_families_disposable_statistics_and_aa_noise_gate()
    {
        // 1. DisposableTableStatistics: strictly advisory, incarnation-bound, never authoritative or unchecked!
        var inc1 = new StatisticsIncarnationKey("file-a.accdb", TableIncarnation: 10, PopulationGeneration: 1);
        var inc2 = new StatisticsIncarnationKey("file-a.accdb", TableIncarnation: 10, PopulationGeneration: 2);
        var stats = new DisposableTableStatistics(inc1, "Big", estimatedRowCount: long.MaxValue, estimatedDistinctKeyCount: 2048, estimatedAverageRowBytes: 256, sampledNativePages: 4);

        Assert.True(stats.IsValidFor(inc1));
        Assert.False(stats.IsValidFor(inc2));
        Assert.False(stats.ProvesUniqueness);
        Assert.False(stats.IsAuthoritativeScanBound);
        Assert.False(stats.InvokedUserExpressions);
        Assert.False(stats.WrotePrivateCatalogBytes);
        // Clamped safely even on overflowing/inflated statistics:
        Assert.Equal(65536, stats.SafeBufferPreallocationHint(maxAllowedBytes: 65536));

        // 2. Three WorkloadFamilies have distinct calibrated costs and honest IsObservedLiveHardwareBenchmark = false.
        var model = new SqlCostModel();
        CalibratedUnitCosts daoUnits = CalibratedUnitCosts.DefaultFor(WorkloadFamily.DirectDaoRowLoop);
        CalibratedUnitCosts bulkUnits = CalibratedUnitCosts.DefaultFor(WorkloadFamily.BulkSqlResidentOrSpilled);
        CalibratedUnitCosts wasmUnits = CalibratedUnitCosts.DefaultFor(WorkloadFamily.ConstrainedWasm);
        Assert.False(daoUnits.IsObservedLiveHardwareBenchmark);
        Assert.False(bulkUnits.IsObservedLiveHardwareBenchmark);
        Assert.False(wasmUnits.IsObservedLiveHardwareBenchmark);

        // Short single-row DAO loop: worker crossing cost overwhelms any scan speedup!
        var shortSerial = new EstimatedOperationCounts(1, 64, 2, 1, 0, 64, SynchronizationCrossings: 0, PlanConstructionUnits: 1);
        var shortWorker = new EstimatedOperationCounts(1, 48, 1, 1, 0, 1024, SynchronizationCrossings: 2, PlanConstructionUnits: 2);
        SqlCostBreakdown daoSerialCost = model.Estimate(shortSerial, daoUnits);
        SqlCostBreakdown daoWorkerCost = model.Estimate(shortWorker, daoUnits);
        Assert.True(daoWorkerCost.TotalNetCost > daoSerialCost.TotalNetCost);

        // Constrained WASM: heavy retention/crossing penalty rejects memory-amplifying worker path!
        var wasmSerial = new EstimatedOperationCounts(20, 40_000, 1000, 500, 0, 2048, SynchronizationCrossings: 0, PlanConstructionUnits: 1);
        var wasmWorker = new EstimatedOperationCounts(20, 35_000, 600, 400, 0, 128_000, SynchronizationCrossings: 6, PlanConstructionUnits: 2);
        SqlCostBreakdown wasmSerialCost = model.Estimate(wasmSerial, wasmUnits);
        SqlCostBreakdown wasmWorkerCost = model.Estimate(wasmWorker, wasmUnits);
        Assert.True(wasmWorkerCost.TotalNetCost > wasmSerialCost.TotalNetCost);

        // 3. MeasuredSpecializationGate with A/A noise control & mandatory equivalence precondition (T-EVID-43).
        var gate = new MeasuredSpecializationGate(minNetGainRatio: 0.05, aaNoiseFloorMultiplier: 2.0);
        var bulkSerial = new EstimatedOperationCounts(100, 2_000_000, 50_000, 50_000, 0, 4096, SynchronizationCrossings: 0, PlanConstructionUnits: 1);
        var bulkWorker = new EstimatedOperationCounts(100, 1_100_000, 25_000, 25_000, 0, 32_768, SynchronizationCrossings: 4, PlanConstructionUnits: 2);
        SqlCostBreakdown bulkSerialCost = model.Estimate(bulkSerial, bulkUnits);
        SqlCostBreakdown bulkWorkerCost = model.Estimate(bulkWorker, bulkUnits);
        Assert.True(bulkWorkerCost.TotalNetCost < bulkSerialCost.TotalNetCost);

        // (a) Uncertified serial equivalence MUST be rejected regardless of cost gain!
        SpecializationGateDecision uncertified = gate.Evaluate(
            WorkloadFamily.BulkSqlResidentOrSpilled,
            SpecializationCandidateVariant.MultiWorker,
            serialEquivalenceCertified: false,
            hasForeignOrHostCalls: false,
            bulkSerialCost,
            bulkWorkerCost);
        Assert.False(uncertified.Admitted);
        Assert.Equal(SpecializationCandidateVariant.Serial, uncertified.SelectedVariant);

        // (b) Noisy A/A control (30% A/A drift -> 60% required noise floor) rejects a smaller gain cleanly!
        var noisyAa = new AaNoiseControlResult(
            ColdSamples: [150.0, 145.0],
            WarmBaselineASamples: [100.0, 100.0, 100.0],
            WarmBaselineBSamples: [130.0, 130.0, 130.0],
            IsObservedLiveHardwareBenchmark: false);
        SpecializationGateDecision maskedByNoise = gate.Evaluate(
            WorkloadFamily.BulkSqlResidentOrSpilled,
            SpecializationCandidateVariant.MultiWorker,
            serialEquivalenceCertified: true,
            hasForeignOrHostCalls: false,
            bulkSerialCost,
            bulkWorkerCost,
            aaControl: noisyAa);
        Assert.False(maskedByNoise.Admitted);
        Assert.Equal(RewriteIneligibilityReason.CostBelowThreshold, maskedByNoise.IneligibilityReason);

        // (c) Tight A/A control (<1% noise) + certified equivalence + net gain > threshold -> ADMITTED!
        var cleanAa = new AaNoiseControlResult(
            ColdSamples: [120.0, 118.0],
            WarmBaselineASamples: [100.0, 100.2, 99.9],
            WarmBaselineBSamples: [100.1, 100.0, 100.3],
            IsObservedLiveHardwareBenchmark: false);
        SpecializationGateDecision admitted = gate.Evaluate(
            WorkloadFamily.BulkSqlResidentOrSpilled,
            SpecializationCandidateVariant.MultiWorker,
            serialEquivalenceCertified: true,
            hasForeignOrHostCalls: false,
            bulkSerialCost,
            bulkWorkerCost,
            aaControl: cleanAa);
        Assert.True(admitted.Admitted);
        Assert.Equal(SpecializationCandidateVariant.MultiWorker, admitted.SelectedVariant);
        Assert.True(admitted.NetGainRatio > admitted.RequiredGainRatio);

        // (d) NaN in A/A noise control MUST be rejected and NEVER falsely admitted!
        var nanAa = new AaNoiseControlResult(
            ColdSamples: [100.0],
            WarmBaselineASamples: [double.NaN],
            WarmBaselineBSamples: [100.0],
            IsObservedLiveHardwareBenchmark: false);
        SpecializationGateDecision nanRejected = gate.Evaluate(
            WorkloadFamily.BulkSqlResidentOrSpilled,
            SpecializationCandidateVariant.MultiWorker,
            serialEquivalenceCertified: true,
            hasForeignOrHostCalls: false,
            bulkSerialCost,
            bulkWorkerCost,
            aaControl: nanAa);
        Assert.False(nanRejected.Admitted);
        Assert.Equal(RewriteIneligibilityReason.CostBelowThreshold, nanRejected.IneligibilityReason);
    }

    // =========================================================================
    // Gate 4 Regression Suite (Findings 1–10): in-flight Close/StopEarly/ordinal reuse,
    // tight-budget fallback, non-forced seek fallback honesty, Sum wrapper + Double overflow 6,
    // TOP 0, SpilledGroups RunSpilled, and MDB TOP ties
    // =========================================================================

    [Fact]
    public void Gate4_worker_inflight_close_stop_early_and_ordinal_reuse_have_zero_leaks_and_zero_slot_collision()
    {
        var budget = new SqlExecutionBudget(4096, 1024);

        // 1. Close() during Submitting followed by Accepted + late completion -> settles cleanly with 0 leaked bytes!
        BoundedOrderedWorkerCoordinator<string>? coordRef = null;
        Action<WorkerSlotOutcome<string>>? deferredDone = null;
        var closeMidSubmitAccept = new ScriptedTransport<string>((_, _, done) =>
        {
            deferredDone = done;
            coordRef!.Close();
            return WorkerSubmissionOutcome.Accepted;
        });

        string? settledPayload1 = null;
        using (var coord = new BoundedOrderedWorkerCoordinator<string>(301, 4, 2048, closeMidSubmitAccept, budget))
        {
            coordRef = coord;
            var owner = new WorkerCleanupOwner(1, 1, 256, p => settledPayload1 = (string?)p);
            coord.TrySubmit(0, 256, PureEffectClass.QualifiedDecodeAndPrimitive, owner, d => default, out WorkerSubmissionReceipt? receipt);

            // Still in-flight Accepted -> backing NOT prematurely freed!
            Assert.Equal(0, owner.CleanedCount);
            Assert.Equal(256, budget.OrdinaryUsedBytes);
            Assert.Equal(WorkerSubmissionReceiptState.Accepted, receipt!.State);

            // Late worker completes -> settles payload via original owner and releases budget cleanly!
            deferredDone!(new WorkerSlotOutcome<string>(0, 1, 1, true, "late-after-close", null));
            Assert.Equal(1, owner.CleanedCount);
            Assert.Equal("late-after-close", settledPayload1);
            Assert.Equal(0, budget.OrdinaryUsedBytes);
            Assert.True(coord.Close().CleanSettlement);
        }

        // 2. Close() during Submitting followed by Rejected -> settles cleanly with 0 leaked bytes and UnsettledUncertainCount == 0!
        var closeMidSubmitReject = new ScriptedTransport<string>((_, _, _) =>
        {
            coordRef!.Close();
            return WorkerSubmissionOutcome.Rejected;
        });
        using (var coord = new BoundedOrderedWorkerCoordinator<string>(302, 4, 2048, closeMidSubmitReject, budget))
        {
            coordRef = coord;
            var owner = new WorkerCleanupOwner(2, 1, 256);
            WorkerSubmitStatus status = coord.TrySubmit(0, 256, PureEffectClass.NativeByteInspection, owner, d => default, out WorkerSubmissionReceipt? receipt);
            Assert.Equal(WorkerSubmitStatus.RejectedByTransport, status);
            Assert.Equal(WorkerSubmissionReceiptState.Rejected, receipt!.State);
            Assert.Equal(1, owner.CleanedCount);
            Assert.Equal(0, coord.UnsettledUncertainCount);
            Assert.Equal(0, budget.OrdinaryUsedBytes);
            Assert.True(coord.Close().CleanSettlement);
        }

        // 3. StopEarly() on in-flight Accepted worker does NOT prematurely settle CleanupOwner until worker completes!
        Action<WorkerSlotOutcome<string>>? inFlightDone = null;
        var manual = new ScriptedTransport<string>((_, _, done) =>
        {
            inFlightDone = done;
            return WorkerSubmissionOutcome.Accepted;
        });
        string? settledPayload3 = null;
        using (var coord = new BoundedOrderedWorkerCoordinator<string>(303, 4, 2048, manual, budget))
        {
            var owner = new WorkerCleanupOwner(3, 1, 256, p => settledPayload3 = (string?)p);
            Assert.Equal(WorkerSubmitStatus.Submitted, coord.TrySubmit(0, 256, PureEffectClass.QualifiedDecodeAndPrimitive, owner, d => default, out _));

            coord.StopEarly("TOP reached while worker 0 still in flight");
            Assert.Equal(0, owner.CleanedCount); // MUST NOT free while worker is running!
            Assert.Equal(256, budget.OrdinaryUsedBytes);

            inFlightDone!(new WorkerSlotOutcome<string>(0, 1, 1, true, "settled-on-finish", null));
            Assert.Equal(1, owner.CleanedCount);
            Assert.Equal("settled-on-finish", settledPayload3);
            Assert.Equal(0, budget.OrdinaryUsedBytes);
        }

        // 4. Stale gen-1 completion arriving AFTER ordinal 0 is reused by gen-2 NEVER collides with gen-2!
        var callbacks = new List<Action<WorkerSlotOutcome<string>>>();
        var recordAll = new ScriptedTransport<string>((_, _, done) =>
        {
            callbacks.Add(done);
            return WorkerSubmissionOutcome.Accepted;
        });
        string? gen1Settled = null;
        string? gen2Settled = null;
        using (var coord = new BoundedOrderedWorkerCoordinator<string>(304, 4, 2048, recordAll, budget))
        {
            var gen1Owner = new WorkerCleanupOwner(10, 1, 256, p => gen1Settled = (string?)p);
            Assert.Equal(WorkerSubmitStatus.Submitted, coord.TrySubmit(0, 256, PureEffectClass.QualifiedDecodeAndPrimitive, gen1Owner, d => default, out _));

            // Invalidate plan and discard gen-1 via ready/stale path, then submit fresh gen-2 on ordinal 0 while gen-1 callback hasn't fired yet!
            coord.Guard.InvalidatePlan("Requery");
            // Submit gen-1's callback AFTER gen-2 is already occupying ordinal 0? First remove gen-1 from window via another coordinator or test stale collision directly:
            // Note: gen-1 is still in _window[0], so simulate gen-1 completing after gen-1 was already evicted and gen-2 submitted:
            callbacks[0](new WorkerSlotOutcome<string>(0, PlanGeneration: 1, ContextGeneration: 1, true, "stale-1", null));
            Assert.Equal("stale-1", gen1Settled);
            Assert.Equal(1, gen1Owner.CleanedCount);

            var gen2Owner = new WorkerCleanupOwner(20, 2, 256, p => gen2Settled = (string?)p);
            Assert.Equal(WorkerSubmitStatus.Submitted, coord.TrySubmit(0, 256, PureEffectClass.QualifiedDecodeAndPrimitive, gen2Owner, d => default, out _));

            // Even if a duplicate/late gen-1 callback fires now while gen-2 occupies ordinal 0, gen-2 MUST remain untouched!
            callbacks[0](new WorkerSlotOutcome<string>(0, PlanGeneration: 1, ContextGeneration: 1, true, "duplicate-stale-1", null));
            callbacks[1](new WorkerSlotOutcome<string>(0, PlanGeneration: 2, ContextGeneration: 1, true, "valid-gen-2", null));

            Assert.True(coord.TryConsumeNext(out WorkerSlotOutcome<string> out2, out SqlFailure? f2));
            Assert.Null(f2);
            Assert.Equal("valid-gen-2", out2.Value);
            Assert.Equal(0, gen2Owner.CleanedCount);
            Assert.Null(gen2Settled);
            Assert.Equal(0, budget.OrdinaryUsedBytes);
        }
    }

    [Fact]
    public void Gate4_tight_budget_fallback_non_forced_seek_fallback_sum_wrapper_overflow6_top0_and_spilled_groups()
    {
        // 1. SerialDoubleFoldEnforcer running Double overflow -> ACE error 6 (r-sql-13b/agg-sum-boundary)
        double[] overflowInputs = [1e308, 1e308, -1e308];
        Assert.False(SerialDoubleFoldEnforcer.TryExecuteWorkerPreparedSerialSum(
            overflowInputs,
            chunkSize: 1,
            out _,
            out SqlFailure? ovfFail));
        Assert.NotNull(ovfFail);
        Assert.Equal(6, ovfFail!.Number);

        // 2. Real ACCDB regressions: tight budget worker fallback, non-forced seek fallback honesty, TOP 0, SpilledGroups RunSpilled!
        if (!SqlFixture.Retained(BigSha) || !SqlFixture.Retained(RPar1Fold2Sha))
        {
            return;
        }
        var bigDb = new SqlFixture(BigSha);

        // (a) Tight budget on TOP 15 ORDER BY ID ASC executes cleanly via live spillable TopN/Sort path!
        using BoundSelect? top15 = BoundSelect.Prepare("SELECT TOP 15 ID, V FROM Big ORDER BY ID ASC", bigDb, out _);
        using (var topStore = new MemorySqlTempStore())
        {
            var tightOpts = new SqlExecutionOptions
            {
                Budget = new SqlExecutionBudget(ordinaryLimitBytes: 2048, cleanupReserveBytes: 8192, residentDirectoryLimitBytes: 2048),
                TempStore = topStore,
            };
            List<NativeVariant[]> tightRes = DrainSerialExact(top15!, bigDb, ResultKind.Snapshot, out SqlFailure? tightFail, tightOpts, out InstalledPlanDiagnostic? tightDiag);
            try
            {
                Assert.Null(tightFail);
                Assert.Equal(15, tightRes.Count);
                Assert.NotNull(tightDiag);
                Assert.True(tightDiag!.HasExecuted);
            }
            finally
            {
                DisposeVariantRows(tightRes);
            }
        }

        // (b) Non-forced runtime index-seek fallback (OpenIndex returns null) MUST record QualifiedPhysicalSegmentReplaced and ExecutedIndexSeek == false!
        var noIndexDb = new NullIndexSqlDatabase(bigDb);
        using BoundSelect? seekSql = BoundSelect.Prepare("SELECT ID, V FROM Big WHERE ID >= 10 AND ID <= 20", noIndexDb, out _);
        List<NativeVariant[]> nonForcedFallback = DrainSerialExact(seekSql!, noIndexDb, ResultKind.Snapshot, out SqlFailure? nffFail, options: null, out InstalledPlanDiagnostic? nffDiag);
        try
        {
            Assert.Null(nffFail);
            Assert.Equal(11, nonForcedFallback.Count);
            Assert.NotNull(nffDiag);
            InstalledOperatorNode seekOp = Assert.Single(nffDiag!.OperatorGraph, static n => n.Kind == PlanOperatorKind.IndexSeek);
            Assert.False(nffDiag.ExecutedIndexSeek(seekOp.OperatorId));
            Assert.Contains(nffDiag.ContinuationEvents, e =>
                e.Kind == PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced
                && e.OperatorId == seekOp.OperatorId);
        }
        finally
        {
            DisposeVariantRows(nonForcedFallback);
        }

        // (c) ACE rejects TOP 0 at parse/bind time (consistent with r-sql-2-3); verify TOP 1 executes cleanly!
        using BoundSelect? top0 = BoundSelect.Prepare("SELECT TOP 0 ID, V FROM Big ORDER BY ID ASC", bigDb, out SqlFailure? top0BindFail);
        Assert.Null(top0);
        Assert.NotNull(top0BindFail);

        using BoundSelect? top1 = BoundSelect.Prepare("SELECT TOP 1 ID, V FROM Big ORDER BY ID ASC", bigDb, out _);
        List<NativeVariant[]> top1Res = DrainSerialExact(top1!, bigDb, ResultKind.Snapshot, out SqlFailure? top1Fail);
        try
        {
            Assert.Null(top1Fail);
            Assert.Single(top1Res);
        }
        finally
        {
            DisposeVariantRows(top1Res);
        }

        // (d) SELECT Sum(d) + 1 FROM FL WHERE g = 3 does NOT drop "+ 1" wrapper expression!
        var foldDb = new SqlFixture(RPar1Fold2Sha);
        using BoundSelect? sumPlusOne = BoundSelect.Prepare("SELECT Sum(d) + 1 AS s FROM FL WHERE g = 3", foldDb, out _);
        List<NativeVariant[]> sumPlusRes = DrainSerialExact(sumPlusOne!, foldDb, ResultKind.Snapshot, out SqlFailure? sumPlusFail);
        try
        {
            Assert.Null(sumPlusFail);
            Assert.Single(sumPlusRes);
            Assert.Equal(BitConverter.DoubleToInt64Bits(1.0), BitConverter.DoubleToInt64Bits(sumPlusRes[0][0].Double));
        }
        finally
        {
            DisposeVariantRows(sumPlusRes);
        }

        // (e) SpilledGroups (GROUP BY with 250 distinct groups under tight budget) records RunSpilled continuation event!
        using BoundSelect? grpBound = BoundSelect.Prepare("SELECT ID, Count(*) AS C FROM Big WHERE ID <= 250 GROUP BY ID ORDER BY ID", bigDb, out _);
        using var grpStore = new MemorySqlTempStore();
        var grpOpts = new SqlExecutionOptions
        {
            Budget = new SqlExecutionBudget(512, 8192, 512),
            TempStore = grpStore,
            MaxDirectoryEntries = 4,
        };
        List<NativeVariant[]> grpRes = DrainSerialExact(grpBound!, bigDb, ResultKind.Snapshot, out SqlFailure? grpFail, grpOpts, out InstalledPlanDiagnostic? grpDiag);
        try
        {
            Assert.Null(grpFail);
            Assert.NotEmpty(grpRes);
            Assert.NotNull(grpDiag);
            Assert.Contains(grpDiag!.ContinuationEvents, e => e.Kind == PlanContinuationEventKind.RunSpilled);
        }
        finally
        {
            DisposeVariantRows(grpRes);
        }
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static InstalledPlanTemplate CreateMinimalTemplate(string name) => new(
        planGeneration: 1,
        bindingContextId: "test-context",
        logicalDemandPolicy: "IncrementalScalarStream",
        deliveredOrdering: "TableStorageOrder",
        keyDescriptors: [],
        resourceCapabilities: "TestBudget",
        operatorGraph:
        [
            new InstalledOperatorNode(1, name, PlanOperatorKind.WorkerPrepare, PlanImplementationKind.WorkerPrepared, [], name, name, 10, false, false),
        ],
        rewriteDecisions: []);

    private static List<NativeVariant[]> DrainSerialExact(
        BoundSelect bound,
        ISqlDatabase db,
        ResultKind kind,
        out SqlFailure? failure) =>
        DrainSerialExact(bound, db, kind, out failure, options: null, out _);

    private static List<NativeVariant[]> DrainSerialExact(
        BoundSelect bound,
        ISqlDatabase db,
        ResultKind kind,
        out SqlFailure? failure,
        SqlExecutionOptions? options,
        out InstalledPlanDiagnostic? postDiag)
    {
        postDiag = null;
        var rows = new List<NativeVariant[]>();
        using SelectCursor? cur = SelectCursor.Open(bound, db, kind, null, options, out failure);
        if (cur is null)
        {
            return rows;
        }
        int cols = cur.Columns.Count;
        while (!cur.Eof)
        {
            var row = new NativeVariant[cols];
            for (int c = 0; c < cols; c++)
            {
                if (!cur.Read(c, out NativeVariant v, out failure))
                {
                    for (int k = 0; k < c; k++)
                    {
                        SelectValues.Clear(ref row[k]);
                    }
                    DisposeVariantRows(rows);
                    postDiag = cur.CaptureInstalledPlanDiagnostic();
                    return rows;
                }
                row[c] = SelectValues.Copy(v);
            }
            rows.Add(row);
            MoveOutcome m = cur.MoveNext();
            if (m == MoveOutcome.NotSupported && cur.FetchFailure is { } ff)
            {
                failure = ff;
                DisposeVariantRows(rows);
                postDiag = cur.CaptureInstalledPlanDiagnostic();
                return rows;
            }
        }
        postDiag = cur.CaptureInstalledPlanDiagnostic();
        return rows;
    }

    private static void AssertRowsExactEqual(IReadOnlyList<NativeVariant[]> expected, IReadOnlyList<NativeVariant[]> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (int r = 0; r < expected.Count; r++)
        {
            Assert.Equal(expected[r].Length, actual[r].Length);
            for (int c = 0; c < expected[r].Length; c++)
            {
                NativeVariant e = expected[r][c];
                NativeVariant a = actual[r][c];
                Assert.Equal(e.Vt, a.Vt);
                switch ((VarType)e.Vt)
                {
                    case VarType.Empty or VarType.Null:
                        break;
                    case VarType.Bstr:
                        Assert.Equal(Bstrs.Bytes(e.Pointer).ToArray(), Bstrs.Bytes(a.Pointer).ToArray());
                        break;
                    case VarType.R8 or VarType.Date:
                        Assert.Equal(BitConverter.DoubleToInt64Bits(e.Double), BitConverter.DoubleToInt64Bits(a.Double));
                        break;
                    case VarType.Decimal:
                        Assert.Equal(OwnedVariant.ReadDecimal(in e), OwnedVariant.ReadDecimal(in a));
                        break;
                    default:
                        Assert.Equal(e.Int64, a.Int64);
                        break;
                }
            }
        }
    }

    private static void DisposeVariantRows(List<NativeVariant[]> rows)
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

    private sealed class ScriptedTransport<TResult>(
        Func<WorkerWorkItemDescriptor, Func<WorkerWorkItemDescriptor, WorkerSlotOutcome<TResult>>, Action<WorkerSlotOutcome<TResult>>, WorkerSubmissionOutcome> onSubmit)
        : IWorkerSubmissionTransport<TResult>
    {
        public WorkerSubmissionOutcome Submit(
            WorkerWorkItemDescriptor item,
            Func<WorkerWorkItemDescriptor, WorkerSlotOutcome<TResult>> pureWork,
            Action<WorkerSlotOutcome<TResult>> onCompleted) =>
            onSubmit(item, pureWork, onCompleted);
    }

    private sealed class NullIndexSqlDatabase(ISqlDatabase inner) : ISqlDatabase
    {
        public CalcDb.Format.TableDefinition? Table(string name) => inner.Table(name);
        public bool IsQuery(string name) => inner.IsQuery(name);
        public string? SavedSelectSql(string name) => inner.SavedSelectSql(name);
        public RowReader? OpenRows(CalcDb.Format.TableDefinition table, out string? failure) => inner.OpenRows(table, out failure);
        public IndexNavigator? OpenIndex(CalcDb.Format.TableDefinition table, CalcDb.Format.PhysicalIndex index, out string? failure)
        {
            failure = null;
            return null;
        }
        public CalcDb.Values.Scalar.ExpressionContext Context => inner.Context;
        public CalcDb.Expressions.Host.ExpressionHostContext? HostContext => inner.HostContext;
    }
}
