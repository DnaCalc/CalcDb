namespace CalcDb.Storage.Tests;

/// <summary>
/// Wave 109 Track 1 storage regression tests (<c>II-09 §§24–28</c>, <c>F-77</c>, <c>F-78</c>, <c>T-LOCK-47</c>,
/// <c>R-LOCK-4</c>):
/// <list type="bullet">
///   <item><see cref="SharedLockRequestCoordinator.AcquireResources"/> deduplicates local and native lock budget units
///   against <c>existingHeldLocalLocks</c> without <c>2x</c> double-counting.</item>
///   <item><see cref="ExternalPublicationGate.Release"/> and <see cref="ExternalPublicationGate.ReleaseForReplan"/>
///   serialize lease release atomically inside the gate latch.</item>
///   <item><see cref="RetiredPageQuarantine"/> separates side-effect-free <see cref="RetiredPageQuarantine.CanReplaceMemo"/>
///   from commit-time <see cref="RetiredPageQuarantine.CommitMemoReplacement"/> +
///   <see cref="RetiredPageQuarantine.TryRollbackRetiredPage"/>, and prevents single-user self-block under
///   <see cref="RetiredPageReusePolicy.DelayUntilLastUserCloses"/>.</item>
/// </list>
/// </summary>
public sealed class Wave109SharedWriteProtocolTests
{
    private static readonly LockerId LockerA = new(1);
    private static readonly LockerId LockerB = new(2);
    private static readonly LockerId LockerC = new(3);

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

    [Fact]
    public void SharedLockRequestCoordinator_does_not_double_count_local_and_native_budget_and_deduplicates_held_locks()
    {
        var localLocks = new LocalLockManager();
        var adapter = new PortableNativeRangeAdapter();
        var coordinator = new SharedLockRequestCoordinator();
        var scheduler = new RecordingScheduler();
        var budget = new LockBudgetPolicy(maxLocksPerFile: 2);

        // 1. Two new logical pages with matching 2 native ranges must count as 2 lock units (NOT 2 + 2 = 4!).
        LockRequest reqTwo = coordinator.ReserveRequest(
            LockerA,
            "Workspace-A",
            ownerIncarnation: 1,
            fileSessionIncarnation: 1,
            protocolId: "PageMode",
            semanticResourceSet: ["Page(17)", "Page(18)"],
            localFootprint: [new LockResource(17, LockPurpose.DataPage), new LockResource(18, LockPurpose.DataPage)],
            expandedNativePlan: [MakeRangeRequest(1, LockerA, 0x400010UL), MakeRangeRequest(2, LockerA, 0x400020UL)],
            planGeneration: 1,
            waitPolicy: LockWaitPolicy.NoWait);

        LockRequestResult resTwo = coordinator.AcquireResources(
            reqTwo,
            localLocks,
            LockLifetime.Transaction,
            scheduler,
            adapter,
            budgetPolicy: budget,
            existingHeldLocalLocks: []);
        Assert.True(resTwo.Succeeded, resTwo.FailureDetail);
        Assert.Equal(LockRequestPrimaryOutcome.Granted, resTwo.Request.PrimaryOutcome);

        // 2. Re-requesting an already-held lock (page 17) with its native range counts as 0 additional units -> succeeds at budget 2/2.
        // Release the prior native grant on 0x400010 before re-submitting on the portable adapter while keeping page 17 in existingHeldLocalLocks.
        Assert.True(adapter.Release(resTwo.Grants!.ExactNativeGrantHandles[0], LockerA).Succeeded);
        LockResource[] held = [new LockResource(17, LockPurpose.DataPage), new LockResource(18, LockPurpose.DataPage)];
        LockRequest reqReacquire = coordinator.ReserveRequest(
            LockerA,
            "Workspace-A",
            ownerIncarnation: 1,
            fileSessionIncarnation: 1,
            protocolId: "PageMode",
            semanticResourceSet: ["Page(17)"],
            localFootprint: [new LockResource(17, LockPurpose.DataPage)],
            expandedNativePlan: [MakeRangeRequest(3, LockerA, 0x400010UL)],
            planGeneration: 2,
            waitPolicy: LockWaitPolicy.NoWait);

        LockRequestResult resReacquire = coordinator.AcquireResources(
            reqReacquire,
            localLocks,
            LockLifetime.Transaction,
            scheduler,
            adapter,
            budgetPolicy: budget,
            existingHeldLocalLocks: held);
        Assert.True(resReacquire.Succeeded, resReacquire.FailureDetail);

        // 3. Adding a genuinely new 3rd page (page 19) exceeds maxLocksPerFile=2 -> refuses with DAO 3035.
        LockRequest reqThird = coordinator.ReserveRequest(
            LockerA,
            "Workspace-A",
            ownerIncarnation: 1,
            fileSessionIncarnation: 1,
            protocolId: "PageMode",
            semanticResourceSet: ["Page(19)"],
            localFootprint: [new LockResource(19, LockPurpose.DataPage)],
            expandedNativePlan: [MakeRangeRequest(4, LockerA, 0x400030UL)],
            planGeneration: 3,
            waitPolicy: LockWaitPolicy.NoWait);

        LockRequestResult resThird = coordinator.AcquireResources(
            reqThird,
            localLocks,
            LockLifetime.Transaction,
            scheduler,
            adapter,
            budgetPolicy: budget,
            existingHeldLocalLocks: held);
        Assert.False(resThird.Succeeded);
        Assert.Equal(LockRequestPrimaryOutcome.BudgetExceeded, resThird.Request.PrimaryOutcome);
        Assert.Equal(LockBudgetPolicy.MaxLocksPerFileDaoError, resThird.DaoError);

        // 4. Extra distinct native ranges beyond the local footprint count toward the budget cleanly.
        LockRequest reqExtraNative = coordinator.ReserveRequest(
            LockerB,
            "Workspace-B",
            ownerIncarnation: 1,
            fileSessionIncarnation: 1,
            protocolId: "PageMode",
            semanticResourceSet: ["Page(25)"],
            localFootprint: [new LockResource(25, LockPurpose.DataPage)],
            expandedNativePlan:
            [
                MakeRangeRequest(5, LockerB, 0x500010UL),
                MakeRangeRequest(6, LockerB, 0x500020UL),
                MakeRangeRequest(7, LockerB, 0x500030UL),
            ],
            planGeneration: 1,
            waitPolicy: LockWaitPolicy.NoWait);

        LockRequestResult resExtraNative = coordinator.AcquireResources(
            reqExtraNative,
            localLocks,
            LockLifetime.Transaction,
            scheduler,
            adapter,
            budgetPolicy: budget,
            existingHeldLocalLocks: []);
        Assert.False(resExtraNative.Succeeded);
        Assert.Equal(LockRequestPrimaryOutcome.BudgetExceeded, resExtraNative.Request.PrimaryOutcome);
        Assert.Equal(3035, resExtraNative.DaoError);
    }

    [Fact]
    public async Task ExternalPublicationGate_concurrent_Dispose_and_ReleaseForReplan_are_atomic_and_never_race_next_lease()
    {
        var gate = new ExternalPublicationGate();

        // Sequential order checks: Dispose before ReleaseForReplan -> ReplanReleases stays 0.
        Assert.True(gate.TryEnter(1, LockerA, out ExternalPublicationGateLease? seq1, out _));
        seq1!.Dispose();
        seq1.ReleaseForReplan();
        Assert.Equal(0UL, gate.ReplanReleases);
        Assert.False(gate.IsHeld);

        // ReleaseForReplan before Dispose -> ReplanReleases increments exactly once.
        Assert.True(gate.TryEnter(2, LockerA, out ExternalPublicationGateLease? seq2, out _));
        seq2!.ReleaseForReplan();
        seq2.ReleaseForReplan();
        seq2.Dispose();
        Assert.Equal(1UL, gate.ReplanReleases);
        Assert.False(gate.IsHeld);

        // Concurrent race: 200 barrier-synchronized iterations of Dispose vs ReleaseForReplan on the same lease.
        ulong previousReplanCount = gate.ReplanReleases;
        for (int i = 0; i < 200; i++)
        {
            Assert.True(gate.TryEnter((ulong)(100 + i), LockerA, out ExternalPublicationGateLease? lease, out _));
            using var start = new ManualResetEventSlim(false);
            Task tDispose = Task.Run(() =>
            {
                start.Wait();
                lease!.Dispose();
            });
            Task tReplan = Task.Run(() =>
            {
                start.Wait();
                lease!.ReleaseForReplan();
            });
            start.Set();
            await Task.WhenAll(tDispose, tReplan);

            Assert.True(lease!.IsReleased);
            Assert.False(gate.IsHeld);
            ulong nowCount = gate.ReplanReleases;
            Assert.True(nowCount == previousReplanCount || nowCount == previousReplanCount + 1,
                $"ReplanReleases jumped unexpectedly from {previousReplanCount} to {nowCount}.");
            previousReplanCount = nowCount;

            // A subsequent lease must never be affected by late duplicate calls on the old lease.
            Assert.True(gate.TryEnter((ulong)(1000 + i), LockerB, out ExternalPublicationGateLease? nextLease, out _));
            lease.Dispose();
            lease.ReleaseForReplan();
            Assert.True(gate.IsHeld);
            Assert.Equal((ulong)(1000 + i), gate.OwnerAttemptSerial);
            Assert.Equal(previousReplanCount, gate.ReplanReleases);
            nextLease!.Dispose();
        }

        // Passing a lease from gateA to an unrelated gateB must NOT flip leaseA.IsReleased or wedge gateA.
        var gateB = new ExternalPublicationGate();
        Assert.True(gate.TryEnter(9001, LockerA, out ExternalPublicationGateLease? foreignLease, out _));
        gateB.Release(foreignLease!);
        gateB.ReleaseForReplan(foreignLease!);
        Assert.False(foreignLease!.IsReleased);
        Assert.True(gate.IsHeld);
        foreignLease.Dispose();
        Assert.True(foreignLease.IsReleased);
        Assert.False(gate.IsHeld);
    }

    [Fact]
    public void RetiredPageQuarantine_separates_preflight_validation_from_commit_retirement_and_supports_rollback()
    {
        var quarantine = new RetiredPageQuarantine(
            RetiredPageReusePolicy.DelayUntilLastUserCloses,
            ["evidence/r-lock-3-4-txn/write-lv-replace-reuse"]);
        quarantine.RegisterParticipant(LockerA);

        // 1. CanReplaceMemo validates read holds with zero quarantine side effects.
        Assert.True(quarantine.CanReplaceMemo(LockerA, rowRootPage: 17, rowSlot: 0, out int? err, out _));
        Assert.Null(err);
        Assert.Null(quarantine.GetRecord(88));

        // 2. CommitMemoReplacement atomically checks holds and retires page 88 on commit.
        Assert.True(quarantine.CommitMemoReplacement(LockerA, rowRootPage: 17, rowSlot: 0, oldLvPage: 88, out err, out _, out RetiredPageRecord? rec));
        Assert.Null(err);
        Assert.NotNull(rec);
        Assert.Equal(88u, rec!.PageNumber);
        Assert.NotNull(quarantine.GetRecord(88));

        // 3. TryRollbackRetiredPage refuses a foreign locker, succeeds for the retiring owner before native-map free.
        Assert.False(quarantine.TryRollbackRetiredPage(88, LockerB));
        Assert.NotNull(quarantine.GetRecord(88));
        Assert.True(quarantine.TryRollbackRetiredPage(88, LockerA));
        Assert.Null(quarantine.GetRecord(88));

        // 4. Once native map bit has been marked free, TryRollbackRetiredPage refuses so freed pages are not unretired.
        Assert.True(quarantine.CommitMemoReplacement(LockerA, rowRootPage: 17, rowSlot: 1, oldLvPage: 89, out _, out _, out _));
        Assert.True(quarantine.TryReleaseNativeMapBit(89, LockerA, out _));
        Assert.False(quarantine.TryRollbackRetiredPage(89, LockerA));
    }

    [Fact]
    public void RetiredPageQuarantine_DelayUntilLastUserCloses_allows_single_user_reuse_while_guarding_concurrent_readers()
    {
        var quarantine = new RetiredPageQuarantine(
            RetiredPageReusePolicy.DelayUntilLastUserCloses,
            ["evidence/r-lock-3-4-txn/write-lv-replace-reuse"]);

        // 1. Single-user session: LockerA retires page 80 and can free/reuse it without closing its own session.
        quarantine.RegisterParticipant(LockerA);
        RetiredPageRecord singleRec = quarantine.RetirePage(80, LockerA);
        Assert.Equal(RetiredPageState.Quarantined, singleRec.State);
        Assert.False(singleRec.IsNativeMapFree);
        Assert.False(quarantine.TryAllocateRetiredPage(80, LockerB, isLaterLvAddition: true, out _)); // foreign allocator refused
        Assert.True(quarantine.TryReleaseNativeMapBit(80, LockerA, out _));
        Assert.True(quarantine.TryAllocateRetiredPage(80, LockerA, isLaterLvAddition: true, out _));

        // 2. Single-user with an active LV capture STILL blocks until capture releases.
        ActiveLvCaptureHold selfCapture = quarantine.RegisterLvCaptureHold(LockerA, lvPage: 81);
        quarantine.RetirePage(81, LockerA);
        Assert.False(quarantine.TryAllocateRetiredPage(81, LockerA, isLaterLvAddition: true, out _));
        Assert.True(quarantine.ReleaseLvCaptureHold(selfCapture.CaptureId));
        Assert.True(quarantine.TryAllocateRetiredPage(81, LockerA, isLaterLvAddition: true, out _));

        // 3. Multi-user session: LockerB concurrent at retirement blocks LockerA until LockerB closes,
        //    then LockerA (sole remaining retiring owner) can reuse without closing itself!
        quarantine.RegisterParticipant(LockerB);
        quarantine.RetirePage(82, LockerA);
        Assert.False(quarantine.TryAllocateRetiredPage(82, LockerA, isLaterLvAddition: true, out _));
        quarantine.UnregisterParticipant(LockerB);
        Assert.Equal(RetiredPageState.EligibleForReuse, quarantine.GetRecord(82)!.State);
        Assert.True(quarantine.TryAllocateRetiredPage(82, LockerA, isLaterLvAddition: true, out _));

        // 4. Reverse close order: LockerC was active at retirement; LockerA closes FIRST -> LockerC STILL cannot reuse
        //    until LockerC closes!
        quarantine.RegisterParticipant(LockerC);
        quarantine.RetirePage(83, LockerA);
        quarantine.UnregisterParticipant(LockerA);
        Assert.Equal(RetiredPageState.Quarantined, quarantine.GetRecord(83)!.State);
        Assert.False(quarantine.TryAllocateRetiredPage(83, LockerC, isLaterLvAddition: true, out _));
        quarantine.UnregisterParticipant(LockerC);
        Assert.Equal(RetiredPageState.EligibleForReuse, quarantine.GetRecord(83)!.State);
        Assert.True(quarantine.TryAllocateRetiredPage(83, LockerC, isLaterLvAddition: true, out _));

        // 5. Gate 4 regression: {A, B} -> B closes (A is sole retiring owner -> EligibleForReuse) -> C joins BEFORE
        //    native map free -> entry MUST revert to Quarantined and refuse BOTH TryReleaseNativeMapBit and
        //    TryAllocateRetiredPage while {A, C} are active AND after A closes leaving only non-owner C (no all-users-closed
        //    barrier yet) until C closes!
        quarantine.RegisterParticipant(LockerA);
        quarantine.RegisterParticipant(LockerB);
        quarantine.RetirePage(84, LockerA);
        quarantine.UnregisterParticipant(LockerB);
        Assert.Equal(RetiredPageState.EligibleForReuse, quarantine.GetRecord(84)!.State);

        quarantine.RegisterParticipant(LockerC);
        Assert.Equal(RetiredPageState.Quarantined, quarantine.GetRecord(84)!.State);
        Assert.False(quarantine.TryReleaseNativeMapBit(84, LockerA, out _));
        Assert.False(quarantine.TryReleaseNativeMapBit(84, LockerC, out _));
        Assert.False(quarantine.TryAllocateRetiredPage(84, LockerA, isLaterLvAddition: true, out _));

        quarantine.UnregisterParticipant(LockerA);
        Assert.Equal(RetiredPageState.Quarantined, quarantine.GetRecord(84)!.State);
        Assert.False(quarantine.TryReleaseNativeMapBit(84, LockerC, out _));
        Assert.False(quarantine.TryAllocateRetiredPage(84, LockerC, isLaterLvAddition: true, out _));

        quarantine.UnregisterParticipant(LockerC);
        Assert.Equal(RetiredPageState.EligibleForReuse, quarantine.GetRecord(84)!.State);
        Assert.True(quarantine.TryReleaseNativeMapBit(84, LockerC, out _));
        Assert.True(quarantine.TryAllocateRetiredPage(84, LockerC, isLaterLvAddition: true, out _));
    }
}
