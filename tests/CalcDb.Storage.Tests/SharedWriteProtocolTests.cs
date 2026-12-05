using System.Buffers.Binary;

namespace CalcDb.Storage.Tests;

/// <summary>
/// W-12/local-shared-write (bknx, II-09 §§23–28): lock request lifecycle with late native grant settlement (F-78),
/// per-file publication gate without spanning transaction waits, shared global/owner bitmap rebase (F-76, T-LOCK-43),
/// retired LV/page quarantine (WRITE-LV 3186, T-LOCK-47), and dbMaxLocksPerFile 3035 budget / promotion retention
/// (WRITE-PROMOTE, T-LOCK-47).
/// </summary>
public sealed class SharedWriteProtocolTests
{
    private const int PageSize = 4096;
    private static readonly LockerId LockerA = new(1);
    private static readonly LockerId LockerB = new(2);

    private sealed class InFlightCancelNativeAdapter(PortableNativeRangeAdapter inner, Action onInFlightGrant) : INativeRangeAdapter
    {
        public NativeRangeAcquireResult Acquire(NativeRangeRequest request, string? canonicalAliasGroup = null, CancellationToken cancellation = default)
        {
            NativeRangeAcquireResult result = inner.Acquire(request, canonicalAliasGroup, cancellation);
            if (result.Granted)
            {
                onInFlightGrant();
            }
            return result;
        }

        public NativeRangeReleaseResult Release(NativeGrant grant) => inner.Release(grant);
    }

    private static NativeRangeRequest MakeRangeRequest(ulong requestId, LockerId owner, ulong offset, ulong length = 4UL) =>
        new()
        {
            RequestId = requestId,
            Generation = 1,
            LogicalOwnerId = owner,
            FileSessionIncarnation = 1,
            ResourceNamespace = NativeResourceNamespace.LockFile,
            Offset = offset,
            Length = length,
            SharedOrExclusive = NativeLockMode.Exclusive,
        };

    private static NativeSharingProfile CreateQualifiedWriteProfile(int? promotionThreshold = null) =>
        new()
        {
            EngineAndFileContext = new NativeEngineAndFileContext("ACE16", "ACCDB", "PageMode", promotionThreshold),
            ActiveOpenMode = NativeOpenMode.SharedReadWrite,
            ProfileGeneration = 1,
            RequestedPublicSetting = "LockEdits=True",
            EffectiveObservedSetting = "PageModeFirstOpener",
            InferredRecipe = "Observed shared lock lifecycle without unprobed kernel offsets",
            ResourceRecipes =
            [
                new NativeResourceRecipe
                {
                    Role = NativeIntentRole.ReadTopology,
                    CanonicalAliasGroup = "topology",
                    NativeHandleRole = NativeResourceNamespace.LockFile,
                    OrderRank = 1,
                    OffsetAndLengthRuleDescription = "Capture-backed topology gate",
                    OffsetAndLengthRule = t => (0x200000UL + (t.PageNumber * 4UL), 1UL),
                    Mode = NativeLockMode.Shared,
                    SupportingCaptureIds = ["r-q70-rlock3"],
                    QualifiedEnvironment = "Windows 11 x64 ACE 16.0",
                },
                new NativeResourceRecipe
                {
                    Role = NativeIntentRole.PagePublication,
                    CanonicalAliasGroup = "publication",
                    NativeHandleRole = NativeResourceNamespace.LockFile,
                    OrderRank = 2,
                    OffsetAndLengthRuleDescription = "Capture-backed publication gate",
                    OffsetAndLengthRule = t => (0x300000UL + (t.PageNumber * 4UL), 1UL),
                    Mode = NativeLockMode.Exclusive,
                    SupportingCaptureIds = ["r-q71-rlock4"],
                    QualifiedEnvironment = "Windows 11 x64 ACE 16.0",
                },
            ],
            ReadWindowRecipe = new("READ-PATH", true, ["r-q70-rlock3/read-path-index-relocate-coherence"]),
            SourceRefreshRecipe = new("READ-REFRESH", true, ["r-q2-cat-txn-lock/read-refresh-fine-grid"]),
            IdentityRecipe = new("READ-ID", false, ["r-q-cat-txn-lock/read-id-delete-reinsert-late"], "Unqualified same-slot external counter."),
            EditAndUpdateRecipes = new("WRITE-TIMING", true, ["r-q71-rlock4/write-fail-cancel-vs-close-release"]),
            StructuralAndAllocationRecipes = new("WRITE-TREE", true, ["r-lock-3-4-txn/write-tree-unique-candidate"]),
            PublicationAndRollbackRecipes = new("WRITE-FAIL", true, ["r-q71-rlock4/write-fail-kill-and-fast-reacquire"]),
            FailureAndClosePolicy = new("WRITE-FAIL", true, ["r-q71-rlock4/write-fail-kill-and-fast-reacquire"]),
        };

    [Fact]
    public void II_09_F78_late_native_grant_after_cancellation_remains_owned_until_settled_or_retried()
    {
        var localLocks = new LocalLockManager();
        var adapter = new PortableNativeRangeAdapter();
        var coordinator = new SharedLockRequestCoordinator();
        var scheduler = new RecordingScheduler();

        LockRequest request = coordinator.ReserveRequest(
            LockerA,
            ownerHandle: "Workspace-A",
            ownerIncarnation: 10,
            fileSessionIncarnation: 1,
            protocolId: "PageMode",
            semanticResourceSet: ["Row(17,0)"],
            localFootprint: [new LockResource(17, LockPurpose.DataPage)],
            expandedNativePlan: [MakeRangeRequest(1, LockerA, 0x400000UL)],
            planGeneration: 1,
            waitPolicy: LockWaitPolicy.NoWait);

        // Simulate cancellation arriving while the native range request is already in flight (F-78):
        // the native adapter returns Granted, so the late grant stays owned and is explicitly released!
        bool failUnlock = true;
        adapter.FailReleaseWhen = _ => failUnlock ? "Simulated transient native unlock failure" : null;
        var inFlightAdapter = new InFlightCancelNativeAdapter(adapter, () => coordinator.RequestCancellation(request.RequestId, request.SlotGeneration));

        LockRequestResult result = coordinator.AcquireResources(
            request,
            localLocks,
            LockLifetime.Transaction,
            scheduler,
            inFlightAdapter);

        Assert.False(result.Succeeded);
        Assert.Equal(LockRequestPrimaryOutcome.CancelledWithLateGrant, result.Request.PrimaryOutcome);
        Assert.Equal(SecondaryReleaseOutcome.ReleaseFailedRetained, result.Request.SecondaryReleaseOutcome);
        Assert.Equal(LockRequestState.RetainedReleaseObligation, result.Request.State);
        Assert.Single(result.Request.AcquiredGrantOwners);
        Assert.NotNull(result.Grants);
        Assert.Single(result.Grants.RemainingReleaseObligations);
        Assert.Single(adapter.ActiveGrants); // Native grant remained owned rather than silently dropped!
        Assert.Null(localLocks.Holding(17)); // Local claim cleaned up.

        // Qualified retry settles the retained late grant cleanly (F-78: Retained release obligation -> Settled).
        failUnlock = false;
        Assert.True(coordinator.RetryRetainedReleases(result.Request, result.Grants, adapter));
        Assert.Equal(LockRequestState.Settled, result.Request.State);
        Assert.Equal(SecondaryReleaseOutcome.Released, result.Request.SecondaryReleaseOutcome);
        Assert.Empty(result.Grants.RemainingReleaseObligations);
        Assert.Empty(adapter.ActiveGrants);
    }

    [Fact]
    public void II_09_partial_native_plan_failure_releases_earlier_adjacent_grants_without_coalescing()
    {
        var localLocks = new LocalLockManager();
        var adapter = new PortableNativeRangeAdapter();
        var coordinator = new SharedLockRequestCoordinator();
        var scheduler = new RecordingScheduler();

        // Hold [0x500020, +4) by LockerB so LockerA's second adjacent range fails after its first succeeds.
        NativeRangeAcquireResult blocker = adapter.Acquire(MakeRangeRequest(99, LockerB, 0x500020UL, 4UL));
        Assert.True(blocker.Granted);

        LockRequest request = coordinator.ReserveRequest(
            LockerA,
            ownerHandle: "Workspace-A",
            ownerIncarnation: 1,
            fileSessionIncarnation: 1,
            protocolId: "PageMode",
            semanticResourceSet: ["Row(17,0)", "Index(30)"],
            localFootprint: [new LockResource(17, LockPurpose.DataPage)],
            expandedNativePlan:
            [
                MakeRangeRequest(1, LockerA, 0x50001CUL, 4UL),
                MakeRangeRequest(2, LockerA, 0x500020UL, 4UL),
            ],
            planGeneration: 1,
            waitPolicy: LockWaitPolicy.NoWait);

        LockRequestResult result = coordinator.AcquireResources(
            request,
            localLocks,
            LockLifetime.Transaction,
            scheduler,
            adapter);

        Assert.False(result.Succeeded);
        Assert.Equal(LockRequestPrimaryOutcome.PlanFailed, result.Request.PrimaryOutcome);
        Assert.Equal(SecondaryReleaseOutcome.Released, result.Request.SecondaryReleaseOutcome);
        Assert.Equal(LockRequestState.Failed, result.Request.State);
        Assert.Single(result.Request.AcquiredGrantOwners);
        Assert.Equal(NativeGrantReleaseState.Released, result.Request.AcquiredGrantOwners[0].ReleaseState);
        Assert.Single(adapter.ActiveGrants); // Only LockerB's grant remains active.
        Assert.Equal(LockerB, adapter.ActiveGrants[0].LogicalBorrowers[0]);
        Assert.Null(localLocks.Holding(17));
    }

    [Fact]
    public void External_publication_gate_never_spans_transaction_wait_and_releases_on_replan()
    {
        var gate = new ExternalPublicationGate();
        var scheduler = new RecordingScheduler();

        Assert.True(gate.TryEnter(attemptSerial: 100, LockerA, out ExternalPublicationGateLease? leaseA, out string? errA));
        Assert.Null(errA);
        Assert.NotNull(leaseA);
        Assert.True(gate.IsHeld);

        // Same attempt cannot reacquire its own gate as though it were another transaction.
        Assert.False(gate.TryEnter(attemptSerial: 100, LockerA, out _, out string? sameAttemptErr));
        Assert.Contains("already holds", sameAttemptErr, StringComparison.Ordinal);

        // Another attempt waits only a bounded number of retries and fails finitely when gate remains held.
        Assert.False(gate.TryEnterBounded(
            attemptSerial: 200,
            LockerB,
            new LockWaitPolicy(2, TimeSpan.FromMilliseconds(5)),
            scheduler,
            new LockResource(0, LockPurpose.TableDef),
            out _,
            out string? boundedErr));
        Assert.Equal(2, scheduler.Delays.Count);
        Assert.Contains("2 finite retries", boundedErr, StringComparison.Ordinal);

        // Releasing for ReplanPhysicalPreparation clears the gate and increments ReplanReleases.
        gate.ReleaseForReplan(leaseA);
        Assert.True(leaseA.IsReleased);
        Assert.False(gate.IsHeld);
        Assert.Equal(1UL, gate.ReplanReleases);

        Assert.True(gate.TryEnter(attemptSerial: 200, LockerB, out ExternalPublicationGateLease? leaseB, out _));
        leaseB!.Dispose();
        Assert.False(gate.IsHeld);
    }

    [Fact]
    public void T_LOCK_43_shared_allocator_rebase_preserves_FF_FD_FC_and_00_02_03_and_refuses_same_page()
    {
        byte[] freshGlobal = new byte[PageSize];
        byte[] freshOwner = new byte[PageSize];
        freshGlobal[0x0FCA] = 0xFF;
        freshOwner[0x0FCA] = 0x00;

        // Locker B allocates page 81 (bit 0x02): FF -> FD, 00 -> 02.
        AllocationReservation resB81 = SharedAllocatorRebase.CreateReservation(81);
        AllocatorRebaseResult stepB = SharedAllocatorRebase.RebaseAllocations(freshGlobal, freshOwner, [resB81]);
        Assert.True(stepB.Succeeded);
        Assert.Equal(0xFD, stepB.RebasedGlobalPage![0x0FCA]);
        Assert.Equal(0x02, stepB.RebasedOwnerPage![0x0FCA]);

        // If Locker A also chose page 81 before seeing B's commit, rebase detects the conflict cleanly.
        AllocatorRebaseResult conflict = SharedAllocatorRebase.RebaseAllocations(stepB.RebasedGlobalPage!, stepB.RebasedOwnerPage!, [resB81]);
        Assert.False(conflict.Succeeded);
        Assert.NotNull(conflict.Conflict);
        Assert.True(conflict.Conflict.Value.GlobalBitAlreadyCleared);
        Assert.True(conflict.Conflict.Value.OwnerBitAlreadySet);

        // Locker A chooses page 80 (bit 0x01) and rebases onto B's committed FD / 02 -> FC / 03 (F-76).
        AllocationReservation resA80 = SharedAllocatorRebase.CreateReservation(80);
        AllocatorRebaseResult stepA = SharedAllocatorRebase.RebaseAllocations(stepB.RebasedGlobalPage!, stepB.RebasedOwnerPage!, [resA80]);
        Assert.True(stepA.Succeeded);
        Assert.Equal(0xFC, stepA.RebasedGlobalPage![0x0FCA]);
        Assert.Equal(0x03, stepA.RebasedOwnerPage![0x0FCA]);

        // Private overlay rollback preserves B's committed FD / 02 on disk.
        var file = new ControlledFile(PageSize);
        file.Set(2, stepB.RebasedGlobalPage!);
        file.Set(3, stepB.RebasedOwnerPage!);
        var cache = new PageCache(file, 1, PageSize, 8);
        using PrivateOverlay overlayA = cache.CreateOverlay(LockerA);
        Assert.True(SharedAllocatorRebase.ApplyToOverlay(overlayA, 2, 3, resA80).Succeeded);
        overlayA.Rollback();
        Assert.Equal(0xFD, file.Page(2)[0x0FCA]);
        Assert.Equal(0x02, file.Page(3)[0x0FCA]);
    }

    [Fact]
    public void T_LOCK_47_retired_page_quarantine_enforces_3186_memo_read_and_non_free_native_map_disposition()
    {
        // R-LOCK-4 WRITE-LV (q2/write-lv-replace-after-memo-read): memo reader on row 4 blocks replacement with 3186 twice,
        // while rows 1 and 3 succeed; closing reader unblocks row 4, and retired LV page stays non-free in native map
        // until active participants close under DelayUntilLastUserCloses.
        var quarantine = new RetiredPageQuarantine(
            RetiredPageReusePolicy.DelayUntilLastUserCloses,
            ["q2/write-lv-replace-after-memo-read", "evidence/r-lock-3-4-txn/write-lv-replace-reuse"]);

        quarantine.RegisterParticipant(LockerA);
        quarantine.RegisterMemoRead(LockerB, rowRootPage: 17, rowSlot: 4, lvPage: 90);

        Assert.False(quarantine.TryReplaceMemo(LockerA, rowRootPage: 17, rowSlot: 4, oldLvPage: 90, out int? err1, out _));
        Assert.Equal(3186, err1);
        Assert.False(quarantine.TryReplaceMemo(LockerA, rowRootPage: 17, rowSlot: 4, oldLvPage: 90, out int? err2, out _));
        Assert.Equal(3186, err2);

        // Rows 1 and 3 are unblocked and retire their old LV pages cleanly.
        Assert.True(quarantine.TryReplaceMemo(LockerA, rowRootPage: 17, rowSlot: 3, oldLvPage: 89, out int? err3, out _));
        Assert.Null(err3);
        Assert.True(quarantine.TryReplaceMemo(LockerA, rowRootPage: 17, rowSlot: 1, oldLvPage: 88, out int? err4, out _));
        Assert.Null(err4);

        RetiredPageRecord? rec89 = quarantine.GetRecord(89);
        Assert.NotNull(rec89);
        Assert.Equal(RetiredPageState.Quarantined, rec89.State);
        Assert.False(rec89.IsNativeMapFree); // II-09 §26: never mark free in native map while quarantined!

        // Cannot allocate retired page 89 while participants remain active.
        Assert.False(quarantine.TryAllocateRetiredPage(89, LockerA, isLaterLvAddition: true, out string? reuseRefusal));
        Assert.Contains("quarantined", reuseRefusal, StringComparison.OrdinalIgnoreCase);

        // Closing LockerB unblocks row 4 replacement.
        quarantine.UnregisterParticipant(LockerB);
        Assert.True(quarantine.TryReplaceMemo(LockerA, rowRootPage: 17, rowSlot: 4, oldLvPage: 90, out int? err5, out _));
        Assert.Null(err5);

        // Closing final participant makes retired pages eligible for native reuse.
        quarantine.UnregisterParticipant(LockerA);
        Assert.Equal(RetiredPageState.EligibleForReuse, quarantine.GetRecord(89)!.State);
        Assert.True(quarantine.TryAllocateRetiredPage(89, LockerA, isLaterLvAddition: true, out _));

        // Unqualified policy refuses retired-page reuse honestly.
        var unqualified = new RetiredPageQuarantine(RetiredPageReusePolicy.Unqualified, []);
        unqualified.RetirePage(95, LockerA);
        Assert.False(unqualified.TryAllocateRetiredPage(95, LockerA, isLaterLvAddition: true, out string? unqReason));
        Assert.StartsWith("NotModelled.UnqualifiedRetiredPagePolicy", unqReason, StringComparison.Ordinal);
    }

    [Fact]
    public void T_LOCK_47_lock_budget_3035_refuses_without_silent_commit_and_promotion_retains_individual_grants()
    {
        // R-LOCK-4 WRITE-PROMOTE (evidence/r-lock-3-4-txn/write-promote-bulk-update):
        // Exceeding dbMaxLocksPerFile raises 3035 with RecordsAffected=0 and keeps transaction usable for Rollback.
        var budget = new LockBudgetPolicy(maxLocksPerFile: 4);
        LockResource[] held =
        [
            new(17, LockPurpose.DataPage),
            new(18, LockPurpose.DataPage),
            new(19, LockPurpose.DataPage),
        ];

        LockBudgetOutcome ok = budget.TryReserve(LockerA, additionalLocks: 1, held);
        Assert.False(ok.Exceeded);

        LockBudgetOutcome exceeded = budget.TryReserve(LockerA, additionalLocks: 2, held);
        Assert.True(exceeded.Exceeded);
        Assert.Equal(3035, exceeded.DaoError);
        Assert.Equal(0, exceeded.RecordsAffected);
        Assert.True(exceeded.TransactionRemainsUsable);
        Assert.True(exceeded.RollbackAvailable);

        // Promotion retention: when no promotion threshold is observed in profile (WRITE-PROMOTE), all page grants stay intact.
        var adapter = new PortableNativeRangeAdapter();
        NativeGrant g1 = adapter.Acquire(MakeRangeRequest(1, LockerA, 0x600000UL)).Grant!;
        NativeGrant g2 = adapter.Acquire(MakeRangeRequest(2, LockerA, 0x601000UL)).Grant!;

        LockPromotionOutcome noPromo = LockBudgetPolicy.TryPromotePageLocksToTable(
            LockerA,
            [g1, g2],
            CreateQualifiedWriteProfile(promotionThreshold: null),
            adapter,
            MakeRangeRequest(3, LockerA, 0x700000UL));
        Assert.False(noPromo.Promoted);
        Assert.True(noPromo.RetainedOriginalPageGrants);
        Assert.Equal(2, noPromo.RetainedPageGrants.Count);
        Assert.Equal(2, adapter.ActiveGrants.Count);

        // When promotion is attempted and the table grant fails, individual page grants remain owned (never erased).
        adapter.FailAcquireWhen = req => req.Offset == 0x700000UL ? (true, 3260, "Table promotion contended") : (false, null, null);
        LockPromotionOutcome failedPromo = LockBudgetPolicy.TryPromotePageLocksToTable(
            LockerA,
            [g1, g2],
            CreateQualifiedWriteProfile(promotionThreshold: 2),
            adapter,
            MakeRangeRequest(4, LockerA, 0x700000UL));
        Assert.False(failedPromo.Promoted);
        Assert.True(failedPromo.RetainedOriginalPageGrants);
        Assert.Equal(2, adapter.ActiveGrants.Count);

        // When promotion succeeds, table lock is acquired first and individual page grants release cleanly.
        adapter.FailAcquireWhen = null;
        LockPromotionOutcome succeededPromo = LockBudgetPolicy.TryPromotePageLocksToTable(
            LockerA,
            [g1, g2],
            CreateQualifiedWriteProfile(promotionThreshold: 2),
            adapter,
            MakeRangeRequest(5, LockerA, 0x700000UL));
        Assert.True(succeededPromo.Promoted);
        Assert.False(succeededPromo.RetainedOriginalPageGrants);
        Assert.NotNull(succeededPromo.TableGrant);
        Assert.Single(adapter.ActiveGrants);
        Assert.Equal(succeededPromo.TableGrant.GrantId, adapter.ActiveGrants[0].GrantId);
    }
}
