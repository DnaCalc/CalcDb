using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using CalcDb.Evidence.Effects;

namespace CalcDb.Evidence.Tests;

/// <summary>
/// Platform-neutral tests for W-01/production-effects (II-15 §§17–20; T-EVID-25, T-EVID-26, T-EVID-28, T-EVID-29, T-EVID-32, T-EVID-33).
/// </summary>
public sealed class ProductionEffectsTests
{
    private static readonly EffectTraceManifest BaseManifest = new(
        EngineBuild: "build-w53-001",
        DependencyHashes: "deps-abc",
        TargetAbi: "portable-net11",
        FormatRevision: "jet4-ace14",
        EffectModelRevision: "storage-model-v1",
        CaseId: "case-42-43",
        InitialImageDigests: ["sha256-initial"],
        ScheduleAlgorithm: "canonical-bfs",
        Seed: 42,
        EnabledInjectionSites: ["write-p17"]);

    [Fact]
    public void T_EVID_25_CDT1_80_byte_prefix_roundtrip_and_structured_payloads()
    {
        var trace = new EffectTraceBuffer(totalCapacityBytes: 2048, reservedTerminalBytes: 256);

        byte[] submitPayload = EffectTraceCodec.EncodeWriteSubmissionPayload(
            new WriteSubmissionPayload(
                FileIdentityToken: 0x101,
                StoredImageId: 0x202,
                Offset: 0x11000,
                RequestedLength: 4096,
                NativePhase: 1,
                LeaseGeneration: 7,
                RetainedSourceToken: 0x303,
                ArgumentDigest: "arg-p17-write"));

        Assert.True(trace.TryWrite(
            EffectTraceEventKind.Submit,
            EffectTraceOptions.RequiredReplayCheck,
            operationId: 11,
            ownerId: 22,
            resourceId: 17,
            generation: 7,
            causalEventId: 0,
            virtualTick: 100,
            EffectPayloadKind.WriteSubmission,
            submitPayload));

        // Inspect exact F-197 wire offsets of the first 80-byte prefix.
        ReadOnlySpan<byte> raw = trace.WrittenSpan;
        Assert.Equal("CDT1"u8.ToArray(), raw[..4].ToArray());
        Assert.Equal(EffectTraceCodec.CurrentCodecVersion, BinaryPrimitives.ReadUInt16LittleEndian(raw[0x04..0x06]));
        Assert.Equal((ushort)EffectTraceEventKind.Submit, BinaryPrimitives.ReadUInt16LittleEndian(raw[0x06..0x08]));
        uint recordBytes = BinaryPrimitives.ReadUInt32LittleEndian(raw[0x08..0x0C]);
        Assert.Equal(0u, recordBytes % 8u);
        Assert.Equal((uint)EffectTraceCodec.AlignedRecordLength(submitPayload.Length), recordBytes);
        Assert.Equal((uint)EffectTraceOptions.RequiredReplayCheck, BinaryPrimitives.ReadUInt32LittleEndian(raw[0x0C..0x10]));
        Assert.Equal(0UL, BinaryPrimitives.ReadUInt64LittleEndian(raw[0x10..0x18])); // StreamSequence
        Assert.Equal(11UL, BinaryPrimitives.ReadUInt64LittleEndian(raw[0x18..0x20])); // OperationId
        Assert.Equal(22UL, BinaryPrimitives.ReadUInt64LittleEndian(raw[0x20..0x28])); // OwnerId
        Assert.Equal(17UL, BinaryPrimitives.ReadUInt64LittleEndian(raw[0x28..0x30])); // ResourceId
        Assert.Equal(7UL, BinaryPrimitives.ReadUInt64LittleEndian(raw[0x30..0x38])); // Generation
        Assert.Equal(0UL, BinaryPrimitives.ReadUInt64LittleEndian(raw[0x38..0x40])); // CausalEventId
        Assert.Equal(100UL, BinaryPrimitives.ReadUInt64LittleEndian(raw[0x40..0x48])); // VirtualTick
        Assert.Equal((uint)submitPayload.Length, BinaryPrimitives.ReadUInt32LittleEndian(raw[0x48..0x4C]));
        Assert.Equal((uint)EffectPayloadKind.WriteSubmission, BinaryPrimitives.ReadUInt32LittleEndian(raw[0x4C..0x50]));

        // Verify zero padding bytes.
        for (int i = EffectTraceCodec.PrefixSize + submitPayload.Length; i < recordBytes; i++)
        {
            Assert.Equal(0, raw[i]);
        }

        byte[] completePayload = EffectTraceCodec.EncodeCompletionReceiptPayload(
            new CompletionReceiptPayload(
                EffectId: 11,
                BackendStatus: 0,
                BackendReportedCount: 1536,
                ProvenPrefixBytes: 1536,
                PossibleEffectStart: null,
                PossibleEffectEnd: null,
                ResolutionStatus: "QualifiedPrefix",
                ArgumentDigest: "arg-p17-complete"));

        Assert.True(trace.TryWrite(
            EffectTraceEventKind.Complete,
            EffectTraceOptions.None,
            operationId: 11,
            ownerId: 22,
            resourceId: 17,
            generation: 7,
            causalEventId: 0,
            virtualTick: 101,
            EffectPayloadKind.CompletionReceipt,
            completePayload));

        byte[] persistPayload = EffectTraceCodec.EncodeModelPersistencePayload(
            new ModelPersistencePayload("BufferedFlush", [(0x11000UL, 0x12000UL)], IsObservedWindowsDurability: false));

        Assert.True(trace.TryWrite(
            EffectTraceEventKind.ModelPersistence,
            EffectTraceOptions.ModelPersistenceClaim,
            operationId: 12,
            ownerId: 22,
            resourceId: 17,
            generation: 7,
            causalEventId: 1,
            virtualTick: 102,
            EffectPayloadKind.ModelPersistence,
            persistPayload));

        Assert.True(trace.TryWriteTerminal([], "completed", virtualTick: 103));

        EffectTraceDecodeResult decoded = EffectTraceCodec.DecodeStream(trace.ToArray());
        Assert.True(decoded.Succeeded);
        Assert.True(decoded.IsQualifiedForExactReplay);
        Assert.False(decoded.Overflow);
        Assert.Equal(0UL, decoded.DroppedEvents);
        Assert.Equal(4, decoded.Records.Count);

        Assert.True(EffectTraceCodec.TryDecodeWriteSubmissionPayload(decoded.Records[0].Payload.Span, out WriteSubmissionPayload? w));
        Assert.Equal(0x11000UL, w!.Offset);
        Assert.Equal("arg-p17-write", w.ArgumentDigest);

        Assert.True(EffectTraceCodec.TryDecodeCompletionReceiptPayload(decoded.Records[1].Payload.Span, out CompletionReceiptPayload? c));
        Assert.Equal(1536UL, c!.BackendReportedCount);
        Assert.Equal(1536UL, c.ProvenPrefixBytes);

        Assert.True(EffectTraceCodec.TryDecodeModelPersistencePayload(decoded.Records[2].Payload.Span, out ModelPersistencePayload? m));
        Assert.False(m!.IsObservedWindowsDurability);
        Assert.Equal("BufferedFlush", m.ModelRule);
    }

    [Fact]
    public void T_EVID_25_overflow_uses_reserved_terminal_space_and_invalidates_exact_replay_qualification()
    {
        // Ordinary budget: 384 - 160 = 224 bytes -> fits two 88-byte records (176 bytes), third overflows.
        var trace = new EffectTraceBuffer(totalCapacityBytes: 384, reservedTerminalBytes: 160, diagnosticBudgetBytes: 64);

        byte[] p = EffectTraceCodec.EncodeDecisionWitnessPayload(new DecisionWitnessPayload("Step", "d"));
        Assert.True(trace.TryWrite(EffectTraceEventKind.Acquire, EffectTraceOptions.None, 1, 1, 1, 1, 0, 1, EffectPayloadKind.DecisionWitness, p));
        Assert.True(trace.TryWrite(EffectTraceEventKind.Release, EffectTraceOptions.None, 2, 1, 1, 1, 0, 2, EffectPayloadKind.DecisionWitness, p));

        // Third ordinary write MUST be refused with Overflow = true (no silent sampling or overwriting).
        Assert.False(trace.TryWrite(EffectTraceEventKind.Submit, EffectTraceOptions.None, 3, 1, 1, 1, 0, 3, EffectPayloadKind.DecisionWitness, p));
        Assert.True(trace.Overflow);
        Assert.Equal(1UL, trace.DroppedEvents);

        // Diagnostic capture budget failure is explicit and does not erase engine prefix.
        Assert.True(trace.TryReserveDiagnosticBytes(48, out _));
        Assert.False(trace.TryReserveDiagnosticBytes(32, out string? diagErr));
        Assert.True(trace.DiagnosticBudgetExhausted);
        Assert.Contains("budget", diagErr, StringComparison.OrdinalIgnoreCase);

        // Reserved terminal space STILL allows writing the terminal record with Overflow & DroppedEvents intact.
        Assert.True(trace.TryWriteTerminal([99UL], "stopped-with-overflow", virtualTick: 4));

        EffectTraceDecodeResult decoded = EffectTraceCodec.DecodeStream(trace.ToArray());
        Assert.True(decoded.Succeeded);
        Assert.True(decoded.HasTerminalRecord);
        Assert.True(decoded.Overflow);
        Assert.Equal(1UL, decoded.DroppedEvents);
        Assert.Equal([99UL], decoded.Terminal!.UnresolvedOwnerIds);
        Assert.False(decoded.IsQualifiedForExactReplay);
    }

    [Fact]
    public void T_EVID_25_ReplayDiverged_checks_exact_logical_id_kind_generation_and_argument_digest()
    {
        var trace = new EffectTraceBuffer(1024, 160);
        byte[] p1 = EffectTraceCodec.EncodeDecisionWitnessPayload(new DecisionWitnessPayload("Acquire", "row-42"));
        byte[] p2 = EffectTraceCodec.EncodeDecisionWitnessPayload(new DecisionWitnessPayload("Publish", "page-17"));

        Assert.True(trace.TryWrite(EffectTraceEventKind.Acquire, EffectTraceOptions.None, 10, 1, 5, 2, 0, 1, EffectPayloadKind.DecisionWitness, p1));
        Assert.True(trace.TryWrite(EffectTraceEventKind.Publish, EffectTraceOptions.None, 20, 1, 17, 2, 1, 2, EffectPayloadKind.DecisionWitness, p2));
        Assert.True(trace.TryWriteTerminal([], "ok", virtualTick: 3));
        byte[] bytes = trace.ToArray();

        // Exact matching world succeeds.
        ReplayOutcome ok = EffectTraceReplayer.VerifyAndReplay(
            BaseManifest,
            BaseManifest,
            bytes,
            () => new List<int> { 0 },
            step => step[0] == 0
                ? [new ReadyDecision(10, EffectTraceEventKind.Acquire, 1, 5, 2, "row-42")]
                : [new ReadyDecision(20, EffectTraceEventKind.Publish, 1, 17, 2, "page-17")],
            (step, _, _) => { step[0]++; return true; });
        Assert.True(ok.Succeeded);
        Assert.Null(ok.Divergence);

        // Generation mismatch at step 1 -> explicit ReplayDiverged without searching ahead.
        ReplayOutcome genMismatch = EffectTraceReplayer.VerifyAndReplay(
            BaseManifest,
            BaseManifest,
            bytes,
            () => new List<int> { 0 },
            step => step[0] == 0
                ? [new ReadyDecision(10, EffectTraceEventKind.Acquire, 1, 5, 2, "row-42")]
                : [new ReadyDecision(20, EffectTraceEventKind.Publish, 1, 17, 999, "page-17")],
            (step, _, _) => { step[0]++; return true; });
        Assert.False(genMismatch.Succeeded);
        Assert.True(genMismatch.IsDivergent);
        Assert.Equal(1, genMismatch.Divergence!.StepIndex);
        Assert.Equal(1, genMismatch.Divergence.RetainedPrefixCount);

        // Incompatible build/model manifest -> explicit ReplayDiverged before replaying transitions.
        EffectTraceManifest otherBuild = BaseManifest with { EngineBuild = "build-other" };
        ReplayOutcome buildMismatch = EffectTraceReplayer.VerifyAndReplay(
            BaseManifest,
            otherBuild,
            bytes,
            () => 0,
            _ => [],
            (_, _, _) => true);
        Assert.False(buildMismatch.Succeeded);
        Assert.True(buildMismatch.IsDivergent);
    }

    [Fact]
    public void T_EVID_25_ScheduleExplorer_ABC_ACB_witness_and_distinct_dispositions()
    {
        var a = new ScheduleChoiceIdentity(1, "StepA", 1, "a");
        var b = new ScheduleChoiceIdentity(2, "StepB", 1, "b");
        var c = new ScheduleChoiceIdentity(3, "StepC", 1, "c");

        var scope = new ScheduleCampaignScope("case-abc", "model-1", "build-1", "healthy");
        ScheduleExplorationResult res = ScheduleExplorer.ExploreSchedules(
            scope,
            new ScheduleExplorationLimits(MaxTrials: 16, MaxDepth: 8, MaxPreemptions: 4),
            requested =>
            {
                // Trial 1 (Empty): default executes A, B, C; branch after A had enabled set [B, C].
                if (requested.Count == 0)
                {
                    return new ScheduleTrialResult
                    {
                        ExecutedChoices = [a, b, c],
                        RecordedEnabledChoices =
                        [
                            new EnabledBranchPoint(ParentExecutedCount: 1, Chosen: b, EnabledSet: [b, c]),
                        ],
                        OutcomeSummary = "ABC",
                    };
                }
                // Trial 2 (forced A, C): executes A, C, B; branch after A offers B, which MUST already be seen!
                if (requested.Equals(SchedulePrefix.From([a, c])))
                {
                    return new ScheduleTrialResult
                    {
                        ExecutedChoices = [a, c, b],
                        RecordedEnabledChoices =
                        [
                            new EnabledBranchPoint(ParentExecutedCount: 1, Chosen: c, EnabledSet: [b, c]),
                        ],
                        OutcomeSummary = "ACB",
                    };
                }
                throw new InvalidOperationException($"Unexpected duplicate or unrequested trial: {requested}");
            });

        Assert.Equal(2, res.Trials.Count);
        Assert.True(res.ModelFrontierCompleted);
        Assert.False(res.IsExhaustiveOverNativeInterleavings);

        SchedulePrefix pA = SchedulePrefix.From([a]);
        SchedulePrefix pAB = SchedulePrefix.From([a, b]);
        SchedulePrefix pABC = SchedulePrefix.From([a, b, c]);
        SchedulePrefix pAC = SchedulePrefix.From([a, c]);
        SchedulePrefix pACB = SchedulePrefix.From([a, c, b]);

        // Every executed prefix from Trial 1 (including default continuation A,B,C) is marked Executed & Admitted.
        Assert.True(res.Receipts[SchedulePrefix.Empty].Executed);
        Assert.True(res.Receipts[pA].Executed);
        Assert.True(res.Receipts[pAB].Executed);
        Assert.True(res.Receipts[pABC].Executed);
        // Crucial witness assertion: A,B was executed in Trial 1, so Trial 2 did NOT enqueue A,B!
        Assert.False(res.Receipts[pAB].Queued);

        // A,C was Admitted + Queued in Trial 1, then Executed in Trial 2 alongside A,C,B.
        Assert.True(res.Receipts[pAC].Admitted);
        Assert.True(res.Receipts[pAC].Queued);
        Assert.True(res.Receipts[pAC].Executed);
        Assert.True(res.Receipts[pACB].Executed);

        // Divergent trial: forced suffix that was never reached MUST NOT receive Executed = true.
        var x = new ScheduleChoiceIdentity(9, "UnreachedX", 1, "x");
        ScheduleExplorationResult divRes = ScheduleExplorer.ExploreSchedules(
            scope with { CaseId = "case-diverge" },
            new ScheduleExplorationLimits(MaxTrials: 4, MaxDepth: 1, MaxPreemptions: 1),
            requested =>
            {
                if (requested.Count == 0)
                {
                    return new ScheduleTrialResult
                    {
                        ExecutedChoices = [a],
                        RecordedEnabledChoices =
                        [
                            new EnabledBranchPoint(0, a, [a, x]),
                        ],
                    };
                }
                // Forced to [x], diverges immediately before executing x.
                return new ScheduleTrialResult
                {
                    ExecutedChoices = [],
                    RecordedEnabledChoices = [],
                    Diverged = true,
                    DivergedAtStep = 0,
                    DivergenceReason = "x absent",
                };
            });

        SchedulePrefix pX = SchedulePrefix.From([x]);
        Assert.True(divRes.Receipts[pX].Admitted);
        Assert.True(divRes.Receipts[pX].Queued);
        Assert.True(divRes.Receipts[pX].Divergent);
        Assert.False(divRes.Receipts[pX].Executed);
        Assert.Single(divRes.DivergentTrials);
    }

    [Fact]
    public void T_EVID_26_FaultCampaign_reaches_cleanup_only_site_with_prerequisite_and_scopes_schedule_prefixes()
    {
        var primaryWrite = new FaultSite("write-p17", FaultResourceClass.StorageIo, FaultActionKind.ShortProgress, "PublishPage", 1, "p17-4096");
        var cleanupRollback = new FaultSite("rollback-retain", FaultResourceClass.TempIo, FaultActionKind.ReserveDenial, "RetainRollbackSource", 1, "rb-p17");

        FaultCampaignReport report = FaultCampaign.SweepFaults(
            new FaultCampaignLimits(MaxTrials: 16, MaxFaultDepth: 2, EnableOnceMode: true, EnableContinuingMode: false),
            plan =>
            {
                if (plan.IsHealthyBaseline)
                {
                    return new FaultTrialResult
                    {
                        Status = FaultTrialStatus.ReachedAndExecuted,
                        DiscoveredSites = [primaryWrite],
                        Conservation = new ConservationSnapshot { IsUnresolvedOutcome = false },
                    };
                }

                // Cleanup-only site is ONLY reachable when primaryWrite is present as a prerequisite!
                if (plan.PrerequisiteFaults.Count == 0 && plan.NextTarget?.Site.SiteId == "write-p17")
                {
                    return new FaultTrialResult
                    {
                        Status = FaultTrialStatus.ReachedAndExecuted,
                        DiscoveredSites = [cleanupRollback],
                        Conservation = new ConservationSnapshot
                        {
                            IsUnresolvedOutcome = true,
                            ResidualOwners =
                            [
                                new ResidualOwner("Attempt1", "PendingPage17Write", 4096, ["ResolveLiveRollback", "Close"], IsIntentionalResidual: true),
                            ],
                        },
                    };
                }

                if (plan.PrerequisiteFaults.Count == 1
                    && plan.PrerequisiteFaults[0].Site.SiteId == "write-p17"
                    && plan.NextTarget?.Site.SiteId == "rollback-retain")
                {
                    return new FaultTrialResult
                    {
                        Status = FaultTrialStatus.ReachedAndExecuted,
                        DiscoveredSites = [],
                        PublicError = "Primary failure preserved; intentional residual owner retained.",
                        Conservation = new ConservationSnapshot
                        {
                            IsUnresolvedOutcome = true,
                            ResidualOwners =
                            [
                                new ResidualOwner("Attempt1", "PendingPage17Write", 4096, ["Close"], IsIntentionalResidual: true),
                            ],
                        },
                    };
                }

                return new FaultTrialResult
                {
                    Status = FaultTrialStatus.TargetUnreachableInReplay,
                    DiscoveredSites = [],
                };
            });

        Assert.True(report.IsExhaustive);
        Assert.Empty(report.UnreachableInReplay);
        // Cleanup-only site was tested with primaryWrite prerequisite and NEVER tested without it.
        FaultPlanExecution cleanupExec = Assert.Single(report.VisitedPlans, v => v.Plan.NextTarget?.Site.SiteId == "rollback-retain");
        Assert.Equal("write-p17", Assert.Single(cleanupExec.Plan.PrerequisiteFaults).Site.SiteId);
        Assert.True(cleanupExec.ConservationVerdict!.Passed);

        // Discovered inventory distinguishes healthy-reachable vs failure-only sites.
        InventorySiteEntry primaryEntry = Assert.Single(report.DiscoveredInventory, s => s.Site.SiteId == "write-p17");
        InventorySiteEntry cleanupEntry = Assert.Single(report.DiscoveredInventory, s => s.Site.SiteId == "rollback-retain");
        Assert.True(primaryEntry.ReachableFromHealthy);
        Assert.False(cleanupEntry.ReachableFromHealthy);

        // Clean shutdown with an unexplained residual owner fails conservation.
        ConservationVerdict cleanLeak = new ConservationSnapshot
        {
            IsUnresolvedOutcome = false,
            ResidualOwners = [new ResidualOwner("Leaked", "Pin", 4096, ["Release"], IsIntentionalResidual: true)],
        }.Check();
        Assert.False(cleanLeak.Passed);

        // T-EVID-26: Identical choice sequence under Once vs Continuing fault plans must NOT suppress each other.
        var c1 = new ScheduleChoiceIdentity(1, "Write", 1, "p17");
        var c2 = new ScheduleChoiceIdentity(2, "Flush", 1, "f");

        FaultPlan oncePlan = FaultPlan.CreateSingleton(primaryWrite, FaultMode.Once);
        FaultPlan contPlan = FaultPlan.CreateSingleton(primaryWrite, FaultMode.Continuing);
        Assert.NotEqual(oncePlan.ContextKey, contPlan.ContextKey);

        ScheduleExplorationResult rOnce = ScheduleExplorer.ExploreSchedules(
            new ScheduleCampaignScope("case-p17", "m1", "b1", oncePlan.ContextKey),
            new ScheduleExplorationLimits(MaxTrials: 4),
            _ => new ScheduleTrialResult { ExecutedChoices = [c1, c2], RecordedEnabledChoices = [] });

        ScheduleExplorationResult rCont = ScheduleExplorer.ExploreSchedules(
            new ScheduleCampaignScope("case-p17", "m1", "b1", contPlan.ContextKey),
            new ScheduleExplorationLimits(MaxTrials: 4),
            _ => new ScheduleTrialResult { ExecutedChoices = [c1, c2], RecordedEnabledChoices = [] });

        Assert.Single(rOnce.Trials);
        Assert.Single(rCont.Trials);
        Assert.True(rCont.Receipts[SchedulePrefix.From([c1, c2])].Executed);
    }

    [Fact]
    public void T_EVID_28_observed_vs_controllable_cut_separation_and_model_persistence_labeling()
    {
        var coverage = new CutCoverageSummary(
            ObservedOperations:
            [
                new ObservedOperationRecord("DatabaseFile", ObservedStorageClass.CachedIo, "WriteAt", PayloadCaptured: true, EventLost: false, CanPauseSafely: true),
                new ObservedOperationRecord("DatabaseFile", ObservedStorageClass.PagingIo, "LazyWriterFlush", PayloadCaptured: true, EventLost: false, CanPauseSafely: false),
            ],
            ControllableCuts:
            [
                new ControllableCutRecord("PreWritePage17", Supported: true),
                new ControllableCutRecord("PagingIoLazyWriter", Supported: false, LimitationReason: "Paging I/O cannot safely be pended in minifilter without deadlock risk."),
            ]);

        Assert.False(coverage.IsObservedAceOutcome);
        Assert.False(coverage.HasAnyPayloadOrEventLoss);
        ObservedOperationRecord uncontrollable = Assert.Single(coverage.ObservedButUncontrollable);
        Assert.Equal(ObservedStorageClass.PagingIo, uncontrollable.IoClass);

        // Event/payload loss invalidates completeness.
        var lossCoverage = new CutCoverageSummary(
            [new ObservedOperationRecord("TempFile", ObservedStorageClass.CachedIo, "Spill", PayloadCaptured: false, EventLost: true, CanPauseSafely: false)],
            []);
        Assert.True(lossCoverage.HasAnyPayloadOrEventLoss);

        // StorageEffectModel model persistence events NEVER claim observed Windows disk durability.
        var trace = new EffectTraceBuffer(1024, 160);
        var model = new StorageEffectModel(new byte[4096], traceBuffer: trace)
        {
            WriteRuleSelector = (_, _, _) => WriteTransferRule.CompleteDurable("ModelRuleDurable"),
        };
        model.WriteAt(0, new byte[4096]);
        ModelPersistenceEvent evt = Assert.Single(model.PersistenceEvents);
        Assert.False(evt.IsObservedWindowsDurability);
        Assert.Equal("false", model.MetadataState["modelPersistenceIsWindowsDurability"]);
    }

    [Fact]
    public void T_EVID_29_survivor_evidence_rejects_lost_commit_or_repair_loss_despite_clean_opener_flag()
    {
        var lostCommitCleanOpen = new CommitSurvivalEvidence
        {
            ProposedRelationVersion = "crash-rel/v1",
            RequiredSurvivors = ["commit-A-row-42"],
            AllowedSurvivors = ["commit-B-row-43"],
            ForbiddenSurvivors = ["uncommitted-C"],
            ObservedAfterOrdinaryOpen = [], // commit-A lost!
            ObservedAfterRepair = ["commit-A-row-42"],
            OrdinaryOpenClaimedClean = true, // generic health says "Clean open!"
            RepairClaimedClean = true,
            HasUnknownCorrespondence = false,
        };

        CommitSurvivalVerdict v1 = lostCommitCleanOpen.Evaluate();
        Assert.False(v1.Passes);
        Assert.True(v1.OrdinaryOpenClaimedClean);
        Assert.Equal(["commit-A-row-42"], v1.MissingRequiredInOrdinaryOpen);

        var repairLostContent = lostCommitCleanOpen with
        {
            ObservedAfterOrdinaryOpen = ["commit-A-row-42"],
            ObservedAfterRepair = [], // Compact & Repair dropped the required commit!
        };
        CommitSurvivalVerdict v2 = repairLostContent.Evaluate();
        Assert.False(v2.Passes);
        Assert.Equal(["commit-A-row-42"], v2.MissingRequiredInRepair);

        var unknownCorrespondence = lostCommitCleanOpen with
        {
            ObservedAfterOrdinaryOpen = ["commit-A-row-42"],
            ObservedAfterRepair = ["commit-A-row-42"],
            HasUnknownCorrespondence = true,
            CorrespondenceLimitationNote = "ETW write burst has no page role mapping.",
        };
        Assert.False(unknownCorrespondence.Evaluate().Passes);
    }

    [Fact]
    public void T_EVID_32_alternative_schedule_and_spill_execution_preserve_scalar_bits_bytes_and_ownership()
    {
        // Double -0.0 (0x8000_0000_0000_0000) vs +0.0 (0x0000_0000_0000_0000) exact scalar bits must match across schedules.
        static byte[] RunPipeline(bool workerSpillSchedule, out string executedPlan, out StorageEffectModel model)
        {
            model = new StorageEffectModel(new byte[4096]);
            model.RequestLock("tbl-lock", ownerId: 1, offset: 0, length: 4096, mode: "Exclusive", generation: 1);
            model.GrantLock("tbl-lock");

            byte[] page = new byte[4096];
            BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(0, 8), BitConverter.DoubleToInt64Bits(-0.0));
            BinaryPrimitives.WriteInt32LittleEndian(page.AsSpan(8, 4), 43);

            if (workerSpillSchedule)
            {
                executedPlan = "WorkerBatchSpill";
                // Write in two batches via StorageEffectModel
                model.WriteAt(0, page.AsSpan(0, 2048));
                model.WriteAt(2048, page.AsSpan(2048, 2048));
            }
            else
            {
                executedPlan = "SerialSingleWrite";
                model.WriteAt(0, page);
            }

            model.Flush();
            model.ReleaseLock("tbl-lock");
            return model.SnapshotStableBytes();
        }

        byte[] serialBytes = RunPipeline(workerSpillSchedule: false, out string serialPlan, out StorageEffectModel serialModel);
        byte[] workerBytes = RunPipeline(workerSpillSchedule: true, out string workerPlan, out StorageEffectModel workerModel);

        Assert.NotEqual(serialPlan, workerPlan); // actual-plan check stays distinct
        Assert.Equal(serialBytes, workerBytes);
        Assert.Equal(unchecked((long)0x8000_0000_0000_0000), BinaryPrimitives.ReadInt64LittleEndian(workerBytes.AsSpan(0, 8)));
        Assert.Equal(ModelLockState.Released, serialModel.NativeLocks["tbl-lock"].State);
        Assert.Equal(ModelLockState.Released, workerModel.NativeLocks["tbl-lock"].State);
        Assert.Empty(serialModel.PendingCachedEffects);
        Assert.Empty(workerModel.PendingCachedEffects);
    }

    [Fact]
    public void T_EVID_33_corrupted_CDT1_framing_rejects_with_exact_decode_status_and_retains_valid_prefix()
    {
        byte[] valid = BuildTwoRecordStream();

        // 1. Corrupt magic on second record -> first record retained, InvalidMagic at record 1.
        byte[] badMagic = valid.ToArray();
        badMagic[80] = (byte)'X';
        EffectTraceDecodeResult rMagic = EffectTraceCodec.DecodeStream(badMagic);
        Assert.False(rMagic.Succeeded);
        Assert.Equal(TraceDecodeStatus.InvalidMagic, rMagic.Error!.Status);
        Assert.Single(rMagic.Records);
        Assert.Equal(1, rMagic.Error.RecordIndex);

        // 2. Unsupported codec version.
        byte[] badVer = valid.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(badVer.AsSpan(0x04, 2), 99);
        Assert.Equal(TraceDecodeStatus.UnsupportedCodecVersion, EffectTraceCodec.DecodeStream(badVer).Error!.Status);

        // 3. Unknown event kind.
        byte[] badKind = valid.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(badKind.AsSpan(0x06, 2), 999);
        Assert.Equal(TraceDecodeStatus.UnknownEventKind, EffectTraceCodec.DecodeStream(badKind).Error!.Status);

        // 4. Unknown required flag bit (bit 30 in high 16 required mask).
        byte[] badFlags = valid.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(badFlags.AsSpan(0x0C, 4), 1u << 30);
        Assert.Equal(TraceDecodeStatus.UnknownRequiredFlags, EffectTraceCodec.DecodeStream(badFlags).Error!.Status);

        // 5. Unaligned RecordBytes.
        byte[] unaligned = valid.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(unaligned.AsSpan(0x08, 4), 83);
        Assert.Equal(TraceDecodeStatus.InvalidRecordAlignment, EffectTraceCodec.DecodeStream(unaligned).Error!.Status);

        // 6. Non-zero padding byte on record with 3-byte payload (aligned to 88, padding at offsets 83..87).
        var buf = new EffectTraceBuffer(512, 160);
        buf.TryWrite(EffectTraceEventKind.Acquire, EffectTraceOptions.None, 1, 1, 1, 1, 0, 1, EffectPayloadKind.Empty, new byte[] { 1, 2, 3 });
        buf.TryWriteTerminal([], "ok", 2);
        byte[] nonZeroPad = buf.ToArray();
        nonZeroPad[85] = 0xAA;
        Assert.Equal(TraceDecodeStatus.NonZeroPadding, EffectTraceCodec.DecodeStream(nonZeroPad).Error!.Status);

        // 7. Non-monotonic StreamSequence on second record.
        byte[] nonMono = valid.ToArray();
        BinaryPrimitives.WriteUInt64LittleEndian(nonMono.AsSpan(80 + 0x10, 8), 0); // duplicate sequence 0
        Assert.Equal(TraceDecodeStatus.NonMonotonicSequence, EffectTraceCodec.DecodeStream(nonMono).Error!.Status);

        // 8. Truncated prefix & truncated record & missing terminal record.
        Assert.Equal(TraceDecodeStatus.TruncatedPrefix, EffectTraceCodec.DecodeStream(valid.AsSpan(0, 10)).Error!.Status);
        Assert.Equal(TraceDecodeStatus.TruncatedRecord, EffectTraceCodec.DecodeStream(valid.AsSpan(0, valid.Length - 4)).Error!.Status);
        Assert.Equal(TraceDecodeStatus.MissingTerminalRecord, EffectTraceCodec.DecodeStream(valid.AsSpan(0, 80)).Error!.Status);

        // 9. PayloadTooLarge checked before copying/allocating.
        Assert.Equal(TraceDecodeStatus.PayloadTooLarge, EffectTraceCodec.DecodeStream(valid, maxPayloadBytes: 4).Error!.Status);

        // 10. Integer-overflow length attacks in payload decoders are rejected cleanly before allocation (Finding 1).
        byte[] maliciousTerminalPayload = new byte[25];
        BinaryPrimitives.WriteInt32LittleEndian(maliciousTerminalPayload.AsSpan(17, 4), 0x2000_0000); // 0x20000000 * 8 overflows int32 to 0
        Assert.False(EffectTraceCodec.TryDecodeTerminalPayload(maliciousTerminalPayload, out _));

        byte[] maliciousPersistPayload = new byte[9];
        BinaryPrimitives.WriteInt32LittleEndian(maliciousPersistPayload.AsSpan(5, 4), 0x1000_0000); // 0x10000000 * 16 overflows int32 to 0
        Assert.False(EffectTraceCodec.TryDecodeModelPersistencePayload(maliciousPersistPayload, out _));

        // 11. Trailing record after Terminal record and corrupt structured payload are rejected (Finding 3).
        byte[] trailingAfterTerminal =
        [
            .. valid,
            .. EffectTraceCodec.EncodeRecordBytes(EffectTraceEventKind.Acquire, EffectTraceOptions.None, 99, 1, 1, 1, 1, 0, 99, EffectPayloadKind.Empty, []),
        ];
        Assert.Equal(TraceDecodeStatus.InvalidPayloadFormat, EffectTraceCodec.DecodeStream(trailingAfterTerminal).Error!.Status);

        byte[] corruptStructured =
        [
            .. EffectTraceCodec.EncodeRecordBytes(EffectTraceEventKind.Submit, EffectTraceOptions.None, 0, 1, 1, 1, 1, 0, 1, EffectPayloadKind.WriteSubmission, new byte[] { 1, 2, 3, 4 }),
            .. EffectTraceCodec.EncodeRecordBytes(EffectTraceEventKind.Terminal, EffectTraceOptions.None, 1, 0, 0, 0, 0, 0, 2, EffectPayloadKind.TerminalSummary, EffectTraceCodec.EncodeTerminalPayload(new TerminalTraceSummary(2, 0, false, [], "ok"))),
        ];
        Assert.Equal(TraceDecodeStatus.InvalidPayloadFormat, EffectTraceCodec.DecodeStream(corruptStructured).Error!.Status);

        // 12. Reserved terminal space minimum guarantees "truncated-terminal" fallback fits (Finding 2).
        Assert.Throws<ArgumentOutOfRangeException>(() => new EffectTraceBuffer(256, reservedTerminalBytes: 120));
        var minReserveBuf = new EffectTraceBuffer(128, reservedTerminalBytes: 128);
        Assert.False(minReserveBuf.TryWrite(EffectTraceEventKind.Acquire, EffectTraceOptions.None, 1, 1, 1, 1, 0, 1, EffectPayloadKind.Empty, []));
        Assert.True(minReserveBuf.TryWriteTerminal([1, 2, 3], "long-status-fallback-test", virtualTick: 1));
    }

    private static byte[] BuildTwoRecordStream()
    {
        var buf = new EffectTraceBuffer(512, 160);
        Assert.True(buf.TryWrite(EffectTraceEventKind.Acquire, EffectTraceOptions.None, 1, 1, 1, 1, 0, 1, EffectPayloadKind.Empty, []));
        Assert.True(buf.TryWriteTerminal([], "ok", 2));
        return buf.ToArray();
    }
}
