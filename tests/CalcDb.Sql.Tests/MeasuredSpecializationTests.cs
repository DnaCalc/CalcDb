using CalcDb.Expressions;
using CalcDb.Foundation;
using CalcDb.Isam;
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

        var opts = new SqlSpecializationOptions
        {
            WorkloadFamily = WorkloadFamily.BulkSqlResidentOrSpilled,
            EnableSortOmission = true,
            EnableWorkerPreparation = true,
            WorkerIntervalRows = 16,
            MaxOutOfOrderItems = 4,
            MaxOutOfOrderBytes = 32 * 1024,
            UnitCosts = CalibratedUnitCosts.DefaultFor(WorkloadFamily.BulkSqlResidentOrSpilled) with { SynchronizationCrossingCost = 10.0 },
            AdmissionGate = new MeasuredSpecializationGate(minNetGainRatio: 0.01),
        };
        SpecializedPlanInstallation inst99 = SqlSpecializationPlanner.Install(plan99!, db, opts);
        Assert.NotNull(inst99.SortOmission);
        Assert.True(inst99.UseWorkerPreparation);
        using SpecializedExecutionResult spec99 = SpecializedSelectExecutor.Execute(inst99, db, ResultKind.Snapshot, opts);
        Assert.Null(spec99.Failure);
        Assert.True(spec99.UsedSpecializedPath);
        Assert.Equal(99, spec99.Rows.Count);
        Assert.Contains(spec99.PostExecutionDiagnostic.OperatorCounters.Values, c => c.WorkerSubmissions > 0);

        List<NativeVariant[]> serial99 = DrainSerialExact(plan99!, db, ResultKind.Snapshot, out SqlFailure? serialErr99);
        try
        {
            Assert.Null(serialErr99);
            AssertRowsExactEqual(serial99, spec99.Rows);
        }
        finally
        {
            DisposeVariantRows(serial99);
        }

        // Case B: TOP 100 reaches id = 100 (zm = 0) -> surfaces exact same ACE error as serial SelectCursor!
        using BoundSelect? plan100 = BoundSelect.Prepare("SELECT TOP 100 id, 1 / zm AS e FROM ER ORDER BY id", db, out SqlFailure? prep100);
        Assert.Null(prep100);

        SpecializedPlanInstallation inst100 = SqlSpecializationPlanner.Install(plan100!, db, opts);
        using SpecializedExecutionResult spec100 = SpecializedSelectExecutor.Execute(inst100, db, ResultKind.Snapshot, opts);
        Assert.NotNull(spec100.Failure);

        List<NativeVariant[]> serial100 = DrainSerialExact(plan100!, db, ResultKind.Snapshot, out SqlFailure? serialErr100);
        DisposeVariantRows(serial100);
        Assert.NotNull(serialErr100);
        Assert.Equal(serialErr100!.Number, spec100.Failure!.Number);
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

        var opts = new SqlSpecializationOptions
        {
            WorkloadFamily = WorkloadFamily.BulkSqlResidentOrSpilled,
            EnableWorkerPreparation = true,
            WorkerIntervalRows = 256,
            MaxOutOfOrderItems = 4,
            AdmissionGate = new MeasuredSpecializationGate(minNetGainRatio: 0.01),
        };
        SpecializedPlanInstallation inst = SqlSpecializationPlanner.Install(sumPlan!, foldDb, opts);

        // Planner MUST refuse parallel/partitioned partial-state folding (Rule 8: UnprovedAssociativeFold)
        // while admitting pure worker decode into caller serial accumulator (Rule 9)!
        Assert.Contains(inst.RewriteDecisions, d =>
            d.RuleId == RewriteRuleId.HashOrPartitionWork
            && !d.Admitted
            && d.IneligibilityReason == RewriteIneligibilityReason.UnprovedAssociativeFold);
        Assert.True(inst.UseWorkerPreparation);
        Assert.True(inst.UsePureDecodeIntoSerialAggregate);

        using SpecializedExecutionResult spec = SpecializedSelectExecutor.Execute(inst, foldDb, ResultKind.Snapshot, opts);
        Assert.Null(spec.Failure);
        Assert.True(spec.UsedSpecializedPath);
        Assert.Single(spec.Rows);
        Assert.Equal((ushort)VarType.R8, spec.Rows[0][0].Vt);
        Assert.Equal(0L, BitConverter.DoubleToInt64Bits(spec.Rows[0][0].Double));

        List<NativeVariant[]> serial = DrainSerialExact(sumPlan!, foldDb, ResultKind.Snapshot, out SqlFailure? serialErr);
        try
        {
            Assert.Null(serialErr);
            AssertRowsExactEqual(serial, spec.Rows);
        }
        finally
        {
            DisposeVariantRows(serial);
        }

        // Verify worker submissions and consumptions were recorded in post-execution counters!
        Assert.True(spec.PostExecutionDiagnostic.HasExecuted);
        Assert.Contains(spec.PostExecutionDiagnostic.OperatorCounters.Values, c => c.WorkerSubmissions > 0 && c.WorkerConsumptions == c.WorkerSubmissions);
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
        try
        {
            Assert.Null(serialFail);

            using var store = new MemorySqlTempStore();
            var budget = new SqlExecutionBudget(ordinaryLimitBytes: 2048, cleanupReserveBytes: 8192, residentDirectoryLimitBytes: 2048);
            var opts = new SqlSpecializationOptions
            {
                WorkloadFamily = WorkloadFamily.BulkSqlResidentOrSpilled,
                EnableIndexRange = true,
                EnableSortOmission = true,
                EnableSpillableHash = true,
                EnableWorkerPreparation = true,
                WorkerIntervalRows = 32,
                AdmissionGate = new MeasuredSpecializationGate(minNetGainRatio: 0.01),
                ExecutionOptions = new SqlExecutionOptions
                {
                    Budget = budget,
                    TempStore = store,
                    MaxDirectoryEntries = 8,
                    MaxMergeFanIn = 3,
                },
            };

            SpecializedPlanInstallation inst = SqlSpecializationPlanner.Install(bound!, db, opts);
            using SpecializedExecutionResult spec = SpecializedSelectExecutor.Execute(inst, db, ResultKind.Snapshot, opts);
            Assert.Null(spec.Failure);
            AssertRowsExactEqual(serialRows, spec.Rows);
            Assert.Equal(store.CreatedCount, store.DeletedCount);
            Assert.Equal(0, budget.OrdinaryUsedBytes);
            Assert.True(spec.PostExecutionDiagnostic.HasExecuted);
            Assert.True(spec.SqlPlanCounters.IsActualExecutedPath);
        }
        finally
        {
            DisposeVariantRows(serialRows);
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

        var seekOpts = new SqlSpecializationOptions
        {
            WorkloadFamily = WorkloadFamily.BulkSqlResidentOrSpilled,
            EnableIndexRange = true,
            EnableWorkerPreparation = false,
        };
        SpecializedPlanInstallation seekInst = SqlSpecializationPlanner.Install(seekBound!, db, seekOpts);
        Assert.NotNull(seekInst.IndexRange);

        // Pre-execution snapshot: HasExecuted=false, IsActualExecutedPath=false, ExecutedIndexSeek=false, predicted != actual!
        InstalledPlanDiagnostic preOnly = seekInst.CapturePreExecutionDiagnostic();
        Assert.Equal(InstalledPlanDiagnostic.CurrentSchemaVersion, preOnly.SchemaVersion);
        Assert.False(preOnly.HasExecuted);
        Assert.False(preOnly.IsActualExecutedPath);
        Assert.False(preOnly.ExecutedIndexSeek(seekInst.ScanOperatorId));
        Assert.Equal("NotExecuted", preOnly.CompletionDisposition);
        SqlPlanCounterExport preCounters = preOnly.ExportSqlPlanCounters();
        Assert.False(preCounters.IsActualExecutedPath);
        Assert.Equal(0, preCounters.DemandedRows);

        // Real seek execution -> ExecutedIndexSeek is TRUE, distinct ExecutionId from preOnly!
        using SpecializedExecutionResult seekRun = SpecializedSelectExecutor.Execute(seekInst, db, ResultKind.Snapshot, seekOpts);
        Assert.Null(seekRun.Failure);
        Assert.Equal(16, seekRun.Rows.Count);
        Assert.NotEqual(preOnly.ExecutionId, seekRun.PostExecutionDiagnostic.ExecutionId);
        Assert.Equal(preOnly.PlanId, seekRun.PostExecutionDiagnostic.PlanId);
        Assert.True(seekRun.PostExecutionDiagnostic.HasExecuted);
        Assert.True(seekRun.PostExecutionDiagnostic.ExecutedIndexSeek(seekInst.ScanOperatorId));
        Assert.True(seekRun.SqlPlanCounters.IsActualExecutedPath);
        Assert.Equal(16, seekRun.SqlPlanCounters.DemandedRows);
        Assert.True(seekRun.SqlPlanCounters.DemandedBytes > 0);

        // Runtime seek-to-scan fallback -> records QualifiedPhysicalSegmentReplaced AND ExecutedIndexSeek MUST be FALSE!
        var fallbackOpts = new SqlSpecializationOptions
        {
            WorkloadFamily = WorkloadFamily.BulkSqlResidentOrSpilled,
            EnableIndexRange = true,
            EnableWorkerPreparation = false,
            ForceIndexSeekRuntimeFallback = true,
        };
        using SpecializedExecutionResult fallbackRun = SpecializedSelectExecutor.Execute(seekInst, db, ResultKind.Snapshot, fallbackOpts);
        Assert.Null(fallbackRun.Failure);
        AssertRowsExactEqual(seekRun.Rows, fallbackRun.Rows);
        Assert.False(fallbackRun.PostExecutionDiagnostic.ExecutedIndexSeek(seekInst.ScanOperatorId));
        Assert.Contains(fallbackRun.PostExecutionDiagnostic.ContinuationEvents, e =>
            e.Kind == PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced
            && e.OperatorId == seekInst.ScanOperatorId);

        // 2. Real ExternalMergeSort spill records RunSpilled + MergeFanInSelected + sql.plan.spill-bytes/files!
        using BoundSelect? sortBound = BoundSelect.Prepare("SELECT ID, V FROM Big WHERE ID <= 250 ORDER BY V DESC, ID ASC", db, out SqlFailure? sf);
        Assert.Null(sf);
        using (var store = new MemorySqlTempStore())
        {
            var spillOpts = new SqlSpecializationOptions
            {
                WorkloadFamily = WorkloadFamily.BulkSqlResidentOrSpilled,
                EnableIndexRange = false,
                EnableSortOmission = false,
                EnableWorkerPreparation = false,
                ExecutionOptions = new SqlExecutionOptions
                {
                    Budget = new SqlExecutionBudget(2048, 8192, 2048),
                    TempStore = store,
                    MaxDirectoryEntries = 4,
                    MaxMergeFanIn = 2,
                },
            };
            SpecializedPlanInstallation sortInst = SqlSpecializationPlanner.Install(sortBound!, db, spillOpts);
            using SpecializedExecutionResult sortRun = SpecializedSelectExecutor.Execute(sortInst, db, ResultKind.Snapshot, spillOpts);
            Assert.Null(sortRun.Failure);
            Assert.Equal(250, sortRun.Rows.Count);
            Assert.Contains(sortRun.PostExecutionDiagnostic.ContinuationEvents, e => e.Kind == PlanContinuationEventKind.RunSpilled);
            Assert.Contains(sortRun.PostExecutionDiagnostic.ContinuationEvents, e => e.Kind == PlanContinuationEventKind.MergeFanInSelected);
            Assert.True(sortRun.SqlPlanCounters.SpillBytes > 0);
            Assert.True(sortRun.SqlPlanCounters.SpillFiles > 0);
            Assert.Equal(sortRun.SqlPlanCounters.SpillBytes, sortRun.SqlPlanCounters.Counters[SqlPlanCounterExport.SpillBytesName]);
        }

        // 3. Real SpillableHashDistinct spill records HashStateTransferred!
        using BoundSelect? distBound = BoundSelect.Prepare("SELECT DISTINCT V FROM Big WHERE ID <= 250 ORDER BY 1", db, out SqlFailure? df);
        Assert.Null(df);
        using (var store = new MemorySqlTempStore())
        {
            var hashSpillOpts = new SqlSpecializationOptions
            {
                WorkloadFamily = WorkloadFamily.BulkSqlResidentOrSpilled,
                EnableIndexRange = false,
                EnableSpillableHash = true,
                EnableWorkerPreparation = false,
                ExecutionOptions = new SqlExecutionOptions
                {
                    Budget = new SqlExecutionBudget(512, 8192, 512),
                    TempStore = store,
                    MaxDirectoryEntries = 4,
                    MaxMergeFanIn = 2,
                },
            };
            SpecializedPlanInstallation distInst = SqlSpecializationPlanner.Install(distBound!, db, hashSpillOpts);
            using SpecializedExecutionResult distRun = SpecializedSelectExecutor.Execute(distInst, db, ResultKind.Snapshot, hashSpillOpts);
            Assert.Null(distRun.Failure);
            Assert.Contains(distRun.PostExecutionDiagnostic.ContinuationEvents, e => e.Kind == PlanContinuationEventKind.HashStateTransferred);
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
        var textDb = new SqlFixture(RDefCursorDaoSha);

        // Rule 1: FieldParameterComparisonToIndexRange — Admitted (integer) vs Refused (UnprovedTextRange & EffectfulDemand)
        using BoundSelect? r1Good = BoundSelect.Prepare("SELECT ID, V FROM Big WHERE ID >= 10 AND ID <= 50", bigDb, out _);
        SpecializedPlanInstallation instR1Good = SqlSpecializationPlanner.Install(r1Good!, bigDb);
        Assert.Contains(instR1Good.RewriteDecisions, d => d.RuleId == RewriteRuleId.FieldParameterComparisonToIndexRange && d.Admitted);

        using BoundSelect? r1Text = BoundSelect.Prepare("SELECT S, N FROM T WHERE S = 'a'", textDb, out _);
        SpecializedPlanInstallation instR1Text = SqlSpecializationPlanner.Install(r1Text!, textDb);
        Assert.Contains(instR1Text.RewriteDecisions, d =>
            d.RuleId == RewriteRuleId.FieldParameterComparisonToIndexRange
            && !d.Admitted
            && d.IneligibilityReason == RewriteIneligibilityReason.UnprovedTextRange);

        // Rule 2 Text ORDER BY also records UnprovedTextRange (T-SQL-16):
        using BoundSelect? r2Text = BoundSelect.Prepare("SELECT S, N FROM T ORDER BY S", textDb, out _);
        SpecializedPlanInstallation instR2Text = SqlSpecializationPlanner.Install(r2Text!, textDb);
        Assert.Contains(instR2Text.RewriteDecisions, d =>
            d.RuleId == RewriteRuleId.NativeTraversalToOrderBySatisfaction
            && !d.Admitted
            && d.IneligibilityReason == RewriteIneligibilityReason.UnprovedTextRange);

        using BoundSelect? r1Hazard = BoundSelect.Prepare("SELECT id FROM ER WHERE 1 / zm > 0", errDb, out _);
        SpecializedPlanInstallation instR1Hazard = SqlSpecializationPlanner.Install(r1Hazard!, errDb);
        Assert.Contains(instR1Hazard.RewriteDecisions, d =>
            d.RuleId == RewriteRuleId.FieldParameterComparisonToIndexRange
            && !d.Admitted
            && d.IneligibilityReason == RewriteIneligibilityReason.EffectfulDemand);

        // Rule 2: NativeTraversalToOrderBySatisfaction — Admitted (unique PK) vs Refused (non-indexed / non-unique V)
        using BoundSelect? r2Good = BoundSelect.Prepare("SELECT ID, V FROM Big ORDER BY ID DESC", bigDb, out _);
        SpecializedPlanInstallation instR2Good = SqlSpecializationPlanner.Install(r2Good!, bigDb);
        Assert.Contains(instR2Good.RewriteDecisions, d => d.RuleId == RewriteRuleId.NativeTraversalToOrderBySatisfaction && d.Admitted);

        using BoundSelect? r2Bad = BoundSelect.Prepare("SELECT ID, V FROM Big ORDER BY ID, V", bigDb, out _);
        SpecializedPlanInstallation instR2Bad = SqlSpecializationPlanner.Install(r2Bad!, bigDb);
        Assert.Contains(instR2Bad.RewriteDecisions, d =>
            d.RuleId == RewriteRuleId.NativeTraversalToOrderBySatisfaction
            && !d.Admitted
            && d.IneligibilityReason == RewriteIneligibilityReason.IncompatibleOrdering);

        // Rule 3: PushFilterBelowInnerJoin — Admitted (pure single-side) vs Refused (EffectfulDemand on 1 / v, T-EXPR-31)
        using BoundSelect? r3Good = BoundSelect.Prepare("SELECT a.id FROM GA AS a INNER JOIN GA AS b ON a.id = b.id WHERE a.id > 2", mainDb, out _);
        SpecializedPlanInstallation instR3Good = SqlSpecializationPlanner.Install(r3Good!, mainDb);
        Assert.Contains(instR3Good.RewriteDecisions, d => d.RuleId == RewriteRuleId.PushFilterBelowInnerJoin && d.Admitted);

        using BoundSelect? r3Bad = BoundSelect.Prepare("SELECT a.id FROM GA AS a INNER JOIN GA AS b ON a.id = b.id WHERE 1 / a.id > 0", mainDb, out _);
        SpecializedPlanInstallation instR3Bad = SqlSpecializationPlanner.Install(r3Bad!, mainDb);
        Assert.Contains(instR3Bad.RewriteDecisions, d =>
            d.RuleId == RewriteRuleId.PushFilterBelowInnerJoin
            && !d.Admitted
            && d.IneligibilityReason == RewriteIneligibilityReason.EffectfulDemand);

        // Rule 4: PushFilterBelowOuterJoinOrReduce — Refused by default (T-SQL-22 outer boundary) vs Admitted with explicit proof
        using BoundSelect? r4Sql = BoundSelect.Prepare("SELECT a.id, b.v FROM GA AS a LEFT JOIN GA AS b ON a.id = b.id WHERE b.id > 0", mainDb, out _);
        SpecializedPlanInstallation instR4Refused = SqlSpecializationPlanner.Install(r4Sql!, mainDb);
        Assert.Contains(instR4Refused.RewriteDecisions, d =>
            d.RuleId == RewriteRuleId.PushFilterBelowOuterJoinOrReduce
            && !d.Admitted
            && d.IneligibilityReason == RewriteIneligibilityReason.UnprovedNullOrRowCoverage);

        SpecializedPlanInstallation instR4Admitted = SqlSpecializationPlanner.Install(
            r4Sql!,
            mainDb,
            new SqlSpecializationOptions { AllowOuterJoinReductionProof = true });
        Assert.Contains(instR4Admitted.RewriteDecisions, d => d.RuleId == RewriteRuleId.PushFilterBelowOuterJoinOrReduce && d.Admitted);

        // Rule 5: PruneDisplayedExpression — Refused (EffectfulDemand & UpdateProvenanceRequired) vs Admitted (pure unused)
        using BoundSelect? r5Hazard = BoundSelect.Prepare("SELECT id, 1 / zm AS e FROM ER", errDb, out _);
        SpecializedPlanInstallation instR5Hazard = SqlSpecializationPlanner.Install(r5Hazard!, errDb);
        Assert.Contains(instR5Hazard.RewriteDecisions, d =>
            d.RuleId == RewriteRuleId.PruneDisplayedExpression
            && !d.Admitted
            && d.IneligibilityReason == RewriteIneligibilityReason.EffectfulDemand);

        SpecializedPlanInstallation instR5Prov = SqlSpecializationPlanner.Install(
            r1Good!,
            bigDb,
            new SqlSpecializationOptions { RequiresUpdateProvenance = true, AllowPruneUnusedExpressionCandidate = true });
        Assert.Contains(instR5Prov.RewriteDecisions, d =>
            d.RuleId == RewriteRuleId.PruneDisplayedExpression
            && !d.Admitted
            && d.IneligibilityReason == RewriteIneligibilityReason.UpdateProvenanceRequired);

        SpecializedPlanInstallation instR5Pure = SqlSpecializationPlanner.Install(
            r1Good!,
            bigDb,
            new SqlSpecializationOptions { AllowPruneUnusedExpressionCandidate = true });
        Assert.Contains(instR5Pure.RewriteDecisions, d => d.RuleId == RewriteRuleId.PruneDisplayedExpression && d.Admitted);

        // Rule 6: ReorderInnerJoins — Refused (IncompatibleOrdering / UpdateProvenanceRequired) vs Admitted with proof
        SpecializedPlanInstallation instR6Refused = SqlSpecializationPlanner.Install(r3Good!, mainDb);
        Assert.Contains(instR6Refused.RewriteDecisions, d =>
            d.RuleId == RewriteRuleId.ReorderInnerJoins
            && !d.Admitted
            && d.IneligibilityReason == RewriteIneligibilityReason.IncompatibleOrdering);

        SpecializedPlanInstallation instR6Prov = SqlSpecializationPlanner.Install(
            r3Good!,
            mainDb,
            new SqlSpecializationOptions { RequiresUpdateProvenance = true, AllowInnerJoinReorderProof = true });
        Assert.Contains(instR6Prov.RewriteDecisions, d =>
            d.RuleId == RewriteRuleId.ReorderInnerJoins
            && !d.Admitted
            && d.IneligibilityReason == RewriteIneligibilityReason.UpdateProvenanceRequired);

        SpecializedPlanInstallation instR6Good = SqlSpecializationPlanner.Install(
            r3Good!,
            mainDb,
            new SqlSpecializationOptions { AllowInnerJoinReorderProof = true });
        Assert.Contains(instR6Good.RewriteDecisions, d => d.RuleId == RewriteRuleId.ReorderInnerJoins && d.Admitted);

        // Rule 7: DecorrelateOrMemoizeNestedQuery — Refused (UnprovedCorrelationOrCardinality & DynamicSchemaOrReentry) vs Admitted
        using BoundSelect? r7Sub = BoundSelect.Prepare("SELECT id FROM GA WHERE EXISTS (SELECT 1 FROM GA AS x WHERE x.id = GA.id)", mainDb, out _);
        SpecializedPlanInstallation instR7Refused = SqlSpecializationPlanner.Install(r7Sub!, mainDb);
        Assert.Contains(instR7Refused.RewriteDecisions, d =>
            d.RuleId == RewriteRuleId.DecorrelateOrMemoizeNestedQuery
            && !d.Admitted
            && d.IneligibilityReason == RewriteIneligibilityReason.UnprovedCorrelationOrCardinality);

        SpecializedPlanInstallation instR7Dyn = SqlSpecializationPlanner.Install(
            r7Sub!,
            mainDb,
            new SqlSpecializationOptions { HasDynamicSchemaOrReentryRisk = true, AllowDecorrelationProof = true });
        Assert.Contains(instR7Dyn.RewriteDecisions, d =>
            d.RuleId == RewriteRuleId.DecorrelateOrMemoizeNestedQuery
            && !d.Admitted
            && d.IneligibilityReason == RewriteIneligibilityReason.DynamicSchemaOrReentry);

        SpecializedPlanInstallation instR7Good = SqlSpecializationPlanner.Install(
            r7Sub!,
            mainDb,
            new SqlSpecializationOptions { AllowDecorrelationProof = true });
        Assert.Contains(instR7Good.RewriteDecisions, d => d.RuleId == RewriteRuleId.DecorrelateOrMemoizeNestedQuery && d.Admitted);

        // Rule 8: HashOrPartitionWork — Admitted (DISTINCT) vs Refused (UncertainEqualityHashRelation & NonSpillableValue)
        using BoundSelect? r8Dist = BoundSelect.Prepare("SELECT DISTINCT V FROM Big", bigDb, out _);
        SpecializedPlanInstallation instR8Good = SqlSpecializationPlanner.Install(r8Dist!, bigDb);
        Assert.Contains(instR8Good.RewriteDecisions, d => d.RuleId == RewriteRuleId.HashOrPartitionWork && d.Admitted);

        SpecializedPlanInstallation instR8Uncertain = SqlSpecializationPlanner.Install(
            r8Dist!,
            bigDb,
            new SqlSpecializationOptions { HasUncertainEqualityHashRelation = true });
        Assert.Contains(instR8Uncertain.RewriteDecisions, d =>
            d.RuleId == RewriteRuleId.HashOrPartitionWork
            && !d.Admitted
            && d.IneligibilityReason == RewriteIneligibilityReason.UncertainEqualityHashRelation);

        SpecializedPlanInstallation instR8NonSpill = SqlSpecializationPlanner.Install(
            r8Dist!,
            bigDb,
            new SqlSpecializationOptions { HasNonSpillableValues = true });
        Assert.Contains(instR8NonSpill.RewriteDecisions, d =>
            d.RuleId == RewriteRuleId.HashOrPartitionWork
            && !d.Admitted
            && d.IneligibilityReason == RewriteIneligibilityReason.NonSpillableValue);

        // Rule 9: BatchOrWorkerSpecialization — Admitted (bulk pure) vs Refused (DirectDaoRowLoop MoveNext & ForeignCallbackOnWorkerDisallowed)
        SpecializedPlanInstallation instR9Bulk = SqlSpecializationPlanner.Install(
            r1Good!,
            bigDb,
            new SqlSpecializationOptions
            {
                WorkloadFamily = WorkloadFamily.BulkSqlResidentOrSpilled,
                AdmissionGate = new MeasuredSpecializationGate(minNetGainRatio: 0.01),
            });
        Assert.Contains(instR9Bulk.RewriteDecisions, d => d.RuleId == RewriteRuleId.BatchOrWorkerSpecialization && d.Admitted);

        SpecializedPlanInstallation instR9DaoSingle = SqlSpecializationPlanner.Install(
            r1Good!,
            bigDb,
            new SqlSpecializationOptions
            {
                WorkloadFamily = WorkloadFamily.DirectDaoRowLoop,
                IsSingleRowMoveNext = true,
            });
        Assert.Contains(instR9DaoSingle.RewriteDecisions, d =>
            d.RuleId == RewriteRuleId.BatchOrWorkerSpecialization
            && !d.Admitted
            && d.IneligibilityReason == RewriteIneligibilityReason.WorkloadFamilyDisallowed);

        SpecializedPlanInstallation instR9Foreign = SqlSpecializationPlanner.Install(
            r1Good!,
            bigDb,
            new SqlSpecializationOptions { HasEffectfulOrThrowingPredicate = true });
        Assert.Contains(instR9Foreign.RewriteDecisions, d =>
            d.RuleId == RewriteRuleId.BatchOrWorkerSpecialization
            && !d.Admitted
            && d.IneligibilityReason == RewriteIneligibilityReason.ForeignCallbackOnWorkerDisallowed);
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

        // (a) Tight 32-byte budget on worker-prepared sort-omitted path MUST fall back cleanly to serial (NOT 0 rows with null failure)!
        using BoundSelect? top15 = BoundSelect.Prepare("SELECT TOP 15 ID, V FROM Big ORDER BY ID ASC", bigDb, out _);
        var tightWorkerOpts = new SqlSpecializationOptions
        {
            WorkloadFamily = WorkloadFamily.BulkSqlResidentOrSpilled,
            EnableSortOmission = true,
            EnableWorkerPreparation = true,
            WorkerIntervalRows = 64,
            AdmissionGate = new MeasuredSpecializationGate(minNetGainRatio: 0.01),
            ExecutionOptions = new SqlExecutionOptions
            {
                Budget = new SqlExecutionBudget(ordinaryLimitBytes: 32, cleanupReserveBytes: 1024),
            },
        };
        SpecializedPlanInstallation tightInst = SqlSpecializationPlanner.Install(top15!, bigDb, tightWorkerOpts);
        Assert.True(tightInst.UseWorkerPreparation);
        using SpecializedExecutionResult tightRes = SpecializedSelectExecutor.Execute(tightInst, bigDb, ResultKind.Snapshot, tightWorkerOpts);
        Assert.Null(tightRes.Failure);
        Assert.Equal(15, tightRes.Rows.Count);
        Assert.Contains(tightRes.PostExecutionDiagnostic.ContinuationEvents, e => e.Kind == PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced);

        // (b) Non-forced runtime index-seek fallback (OpenIndex returns null) MUST record QualifiedPhysicalSegmentReplaced and ExecutedIndexSeek == false!
        var noIndexDb = new NullIndexSqlDatabase(bigDb);
        using BoundSelect? seekSql = BoundSelect.Prepare("SELECT ID, V FROM Big WHERE ID >= 10 AND ID <= 20", noIndexDb, out _);
        SpecializedPlanInstallation seekInst = SqlSpecializationPlanner.Install(seekSql!, noIndexDb, new SqlSpecializationOptions { EnableIndexRange = true, EnableWorkerPreparation = false });
        Assert.NotNull(seekInst.IndexRange);
        using SpecializedExecutionResult nonForcedFallback = SpecializedSelectExecutor.Execute(seekInst, noIndexDb, ResultKind.Snapshot);
        Assert.Null(nonForcedFallback.Failure);
        Assert.Equal(11, nonForcedFallback.Rows.Count);
        Assert.False(nonForcedFallback.PostExecutionDiagnostic.ExecutedIndexSeek(seekInst.ScanOperatorId));
        Assert.Contains(nonForcedFallback.PostExecutionDiagnostic.ContinuationEvents, e =>
            e.Kind == PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced
            && e.OperatorId == seekInst.ScanOperatorId);

        // (c) ACE rejects TOP 0 at parse/bind time (consistent with r-sql-2-3); verify TOP 1 executes cleanly on SortOmission!
        using BoundSelect? top0 = BoundSelect.Prepare("SELECT TOP 0 ID, V FROM Big ORDER BY ID ASC", bigDb, out SqlFailure? top0BindFail);
        Assert.Null(top0);
        Assert.NotNull(top0BindFail);

        using BoundSelect? top1 = BoundSelect.Prepare("SELECT TOP 1 ID, V FROM Big ORDER BY ID ASC", bigDb, out _);
        SpecializedPlanInstallation top1Inst = SqlSpecializationPlanner.Install(top1!, bigDb);
        using SpecializedExecutionResult top1Res = SpecializedSelectExecutor.Execute(top1Inst, bigDb, ResultKind.Snapshot);
        Assert.Null(top1Res.Failure);
        Assert.Single(top1Res.Rows);

        // (d) SELECT Sum(d) + 1 FROM FL WHERE g = 3 does NOT drop "+ 1" wrapper expression!
        var foldDb = new SqlFixture(RPar1Fold2Sha);
        using BoundSelect? sumPlusOne = BoundSelect.Prepare("SELECT Sum(d) + 1 AS s FROM FL WHERE g = 3", foldDb, out _);
        var sumOpts = new SqlSpecializationOptions
        {
            WorkloadFamily = WorkloadFamily.BulkSqlResidentOrSpilled,
            EnableWorkerPreparation = true,
            AdmissionGate = new MeasuredSpecializationGate(minNetGainRatio: 0.01),
        };
        SpecializedPlanInstallation sumPlusInst = SqlSpecializationPlanner.Install(sumPlusOne!, foldDb, sumOpts);
        using SpecializedExecutionResult sumPlusRes = SpecializedSelectExecutor.Execute(sumPlusInst, foldDb, ResultKind.Snapshot, sumOpts);
        Assert.Null(sumPlusRes.Failure);
        Assert.Single(sumPlusRes.Rows);
        Assert.Equal(BitConverter.DoubleToInt64Bits(1.0), BitConverter.DoubleToInt64Bits(sumPlusRes.Rows[0][0].Double));

        // (e) SpilledGroups (GROUP BY with 250 distinct groups under tight budget) records RunSpilled continuation event!
        using BoundSelect? grpBound = BoundSelect.Prepare("SELECT ID, Count(*) AS C FROM Big WHERE ID <= 250 GROUP BY ID ORDER BY ID", bigDb, out _);
        using var grpStore = new MemorySqlTempStore();
        var grpOpts = new SqlSpecializationOptions
        {
            WorkloadFamily = WorkloadFamily.BulkSqlResidentOrSpilled,
            EnableIndexRange = false,
            EnableWorkerPreparation = false,
            ExecutionOptions = new SqlExecutionOptions
            {
                Budget = new SqlExecutionBudget(512, 8192, 512),
                TempStore = grpStore,
                MaxDirectoryEntries = 4,
            },
        };
        SpecializedPlanInstallation grpInst = SqlSpecializationPlanner.Install(grpBound!, bigDb, grpOpts);
        using SpecializedExecutionResult grpRes = SpecializedSelectExecutor.Execute(grpInst, bigDb, ResultKind.Snapshot, grpOpts);
        Assert.Null(grpRes.Failure);
        Assert.NotEmpty(grpRes.Rows);
        Assert.Contains(grpRes.PostExecutionDiagnostic.ContinuationEvents, e => e.Kind == PlanContinuationEventKind.RunSpilled);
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

    private static List<NativeVariant[]> DrainSerialExact(BoundSelect bound, ISqlDatabase db, ResultKind kind, out SqlFailure? failure)
    {
        var rows = new List<NativeVariant[]>();
        using SelectCursor? cur = SelectCursor.Open(bound, db, kind, out failure);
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
                return rows;
            }
        }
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
