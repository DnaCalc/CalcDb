namespace CalcDb.Storage.Tests;

/// <summary>
/// Wave 131 Track 2 storage safety regression tests:
/// <list type="bullet">
///   <item><c>BUG-REV-002</c> (<c>II-09 §28</c>, <c>F-78</c>, <c>R-LOCK-4</c>): <see cref="SharedLockRequestCoordinator"/>
///   keeps Win32 <see cref="LockRequest.NativeError"/> / <see cref="LockRequestResult.NativeError"/> and
///   <see cref="LockRequestResult.NativeFailureOutcome"/> strictly separate from Jet/DAO
///   <see cref="LockRequest.DaoError"/> / <see cref="LockRequestResult.DaoError"/>.</item>
///   <item><c>BUG-REV-003</c> (<c>II-09 §28</c>, <c>F-78</c>): <see cref="SharedLockRequestCoordinator.AcquireResources"/>
///   rejects a non-empty <see cref="LockRequest.ExpandedNativePlan"/> when <c>nativeAdapter</c> is <see langword="null"/>
///   without silently granting or leaking local locks.</item>
/// </list>
/// </summary>
public sealed class Wave131StorageSafetyTests
{
    private static readonly LockerId LockerA = new(101);

    private sealed class ImmediateScheduler : ILockScheduler
    {
        public void Wait(LockerId waiter, LockConflict conflict, TimeSpan delay) { }
    }

    private sealed class AbortingNativeAdapter(int nativeError) : INativeRangeAdapter
    {
        public NativeRangeAcquireResult Acquire(NativeRangeRequest request, string? canonicalAliasGroup = null, CancellationToken cancellation = default)
        {
            request.Outcome = NativeRangeOutcome.Aborted;
            request.FailureError = nativeError;
            request.FailureDetail = $"Aborted in native lock wait (error={nativeError}).";
            return new NativeRangeAcquireResult(false, null, NativeRangeOutcome.Aborted, FailureDetail: request.FailureDetail, NativeError: nativeError);
        }

        public NativeRangeReleaseResult Release(NativeGrant grant) => new(true, NativeGrantReleaseState.Released);
    }

    private static NativeRangeRequest MakeRangeRequest(ulong requestId, ulong offset = 0x400000UL) =>
        new()
        {
            RequestId = requestId,
            Generation = 1,
            LogicalOwnerId = LockerA,
            FileSessionIncarnation = 1,
            ResourceNamespace = NativeResourceNamespace.LockFile,
            Offset = offset,
            Length = 1UL,
            SharedOrExclusive = NativeLockMode.Exclusive,
        };

    [Fact]
    public void BUG_REV_002_SharedLockRequestCoordinator_keeps_NativeError_and_DaoError_channels_separate()
    {
        var coordinator = new SharedLockRequestCoordinator();
        var localLocks = new LocalLockManager();
        var adapter = new PortableNativeRangeAdapter();

        // 1. Win32 ERROR_LOCK_VIOLATION (33) -> NativeError=33, NativeFailureOutcome=Failed, DaoError=null.
        adapter.FailAcquireWhen = _ => (true, 33, "Contended range (ERROR_LOCK_VIOLATION=33)");
        LockRequest reqLockViolation = coordinator.ReserveRequest(
            LockerA, "ws-A", 1, 1, "PageMode", ["Page(7)"], [], [MakeRangeRequest(1)], 1, LockWaitPolicy.NoWait);

        LockRequestResult resLockViolation = coordinator.AcquireResources(
            reqLockViolation, localLocks, LockLifetime.Transaction, new ImmediateScheduler(), adapter);

        Assert.False(resLockViolation.Succeeded);
        Assert.Null(resLockViolation.DaoError);
        Assert.Null(resLockViolation.Request.DaoError);
        Assert.Equal(33, resLockViolation.NativeError);
        Assert.Equal(33, resLockViolation.Request.NativeError);
        Assert.Equal(NativeRangeOutcome.Failed, resLockViolation.NativeFailureOutcome);
        Assert.Equal(NativeRangeOutcome.Failed, resLockViolation.Request.NativeFailureOutcome);

        // 2. Win32 ERROR_INVALID_HANDLE (6) -> NativeError=6, NativeFailureOutcome=Failed, DaoError=null.
        adapter.FailAcquireWhen = _ => (true, 6, "Invalid handle (ERROR_INVALID_HANDLE=6)");
        LockRequest reqInvalidHandle = coordinator.ReserveRequest(
            LockerA, "ws-A", 1, 1, "PageMode", ["Page(8)"], [], [MakeRangeRequest(2, 0x400004UL)], 1, LockWaitPolicy.NoWait);

        LockRequestResult resInvalidHandle = coordinator.AcquireResources(
            reqInvalidHandle, localLocks, LockLifetime.Transaction, new ImmediateScheduler(), adapter);

        Assert.False(resInvalidHandle.Succeeded);
        Assert.Null(resInvalidHandle.DaoError);
        Assert.Null(resInvalidHandle.Request.DaoError);
        Assert.Equal(6, resInvalidHandle.NativeError);
        Assert.Equal(6, resInvalidHandle.Request.NativeError);
        Assert.Equal(NativeRangeOutcome.Failed, resInvalidHandle.NativeFailureOutcome);

        // 3a. Pre-native cancellation -> CancelledBeforeGrant, NativeFailureOutcome=null, DaoError=null.
        adapter.FailAcquireWhen = null;
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        LockRequest reqCancelled = coordinator.ReserveRequest(
            LockerA, "ws-A", 1, 1, "PageMode", ["Page(9)"], [], [MakeRangeRequest(3, 0x400008UL)], 1, LockWaitPolicy.NoWait);

        LockRequestResult resCancelled = coordinator.AcquireResources(
            reqCancelled, localLocks, LockLifetime.Transaction, new ImmediateScheduler(), adapter, cancellation: cts.Token);

        Assert.False(resCancelled.Succeeded);
        Assert.Null(resCancelled.DaoError);
        Assert.Null(resCancelled.Request.DaoError);
        Assert.Null(resCancelled.NativeFailureOutcome);
        Assert.Equal(LockRequestPrimaryOutcome.CancelledBeforeGrant, resCancelled.Request.PrimaryOutcome);

        // 3b. In-flight adapter Aborted (Win32 ERROR_OPERATION_ABORTED = 995) -> NativeFailureOutcome=Aborted, NativeError=995, DaoError=null.
        var abortingAdapter = new AbortingNativeAdapter(nativeError: 995);
        LockRequest reqAborted = coordinator.ReserveRequest(
            LockerA, "ws-A", 1, 1, "PageMode", ["Page(9)"], [], [MakeRangeRequest(30, 0x400009UL)], 1, LockWaitPolicy.NoWait);

        LockRequestResult resAborted = coordinator.AcquireResources(
            reqAborted, localLocks, LockLifetime.Transaction, new ImmediateScheduler(), abortingAdapter);

        Assert.False(resAborted.Succeeded);
        Assert.Null(resAborted.DaoError);
        Assert.Null(resAborted.Request.DaoError);
        Assert.Equal(995, resAborted.NativeError);
        Assert.Equal(995, resAborted.Request.NativeError);
        Assert.Equal(NativeRangeOutcome.Aborted, resAborted.NativeFailureOutcome);
        Assert.Equal(NativeRangeOutcome.Aborted, resAborted.Request.NativeFailureOutcome);
        Assert.Equal(LockRequestPrimaryOutcome.CancelledBeforeGrant, resAborted.Request.PrimaryOutcome);

        // 4. Network supervisor GrantNotification durable-open fault keeps Win32 NativeError out of DaoError and leaves NativeFailureOutcome=null.
        var fileId = new FileIdentity("VOL-131", "FILE-131", "Test");
        var injector = new DelegateNetworkSessionFaultInjector((b, _, _, _) =>
            b == NetworkFaultBoundary.GrantNotification
                ? new NetworkFaultInjectionDecision(true, b, NetworkChannelDisposition.DurableOpenPreservedEvidenceSuspended, NativeError: 59, Detail: "SMB unexpected network error 59")
                : NetworkFaultInjectionDecision.Pass(b));
        var supervisor = new NetworkSessionSupervisor(fileId, @"\\srv\share\db.accdb", 1, faultInjector: injector);
        LockRequest reqNetFault = coordinator.ReserveRequest(
            LockerA, "ws-A", 1, 1, "SMB", ["Page(10)"], [], [MakeRangeRequest(4, 0x40000CUL)], 1, LockWaitPolicy.NoWait);

        LockRequestResult resNetFault = coordinator.AcquireResources(
            reqNetFault, localLocks, LockLifetime.Transaction, new ImmediateScheduler(), adapter, networkSupervisor: supervisor);

        Assert.False(resNetFault.Succeeded);
        Assert.Null(resNetFault.DaoError);
        Assert.Null(resNetFault.Request.DaoError);
        Assert.Equal(59, resNetFault.NativeError);
        Assert.Equal(59, resNetFault.Request.NativeError);
        Assert.Null(resNetFault.NativeFailureOutcome);
        Assert.Equal(LockRequestPrimaryOutcome.PlanUnresolved, resNetFault.Request.PrimaryOutcome);
        Assert.True(coordinator.RetryRetainedReleases(resNetFault.Request, resNetFault.Grants!, adapter));

        // 5. Budget exceeded still populates DaoError=3035 and keeps NativeError=null.
        var tightBudget = new LockBudgetPolicy(maxLocksPerFile: 1);
        LockRequest reqBudget = coordinator.ReserveRequest(
            LockerA, "ws-A", 1, 1, "PageMode", ["Page(11)", "Page(12)"], [],
            [MakeRangeRequest(5, 0x400010UL), MakeRangeRequest(6, 0x400014UL)], 1, LockWaitPolicy.NoWait);

        LockRequestResult resBudget = coordinator.AcquireResources(
            reqBudget, localLocks, LockLifetime.Transaction, new ImmediateScheduler(), adapter, budgetPolicy: tightBudget);

        Assert.False(resBudget.Succeeded);
        Assert.Equal(LockBudgetPolicy.MaxLocksPerFileDaoError, resBudget.DaoError);
        Assert.Equal(LockBudgetPolicy.MaxLocksPerFileDaoError, resBudget.Request.DaoError);
        Assert.Null(resBudget.NativeError);
        Assert.Null(resBudget.Request.NativeError);
        Assert.Null(resBudget.NativeFailureOutcome);
    }

    [Fact]
    public void BUG_REV_003_SharedLockRequestCoordinator_rejects_null_nativeAdapter_when_ExpandedNativePlan_is_non_empty()
    {
        var coordinator = new SharedLockRequestCoordinator();
        var localLocks = new LocalLockManager();

        // Non-empty ExpandedNativePlan with nativeAdapter=null MUST fail cleanly rather than silently granting.
        LockRequest reqWithPlan = coordinator.ReserveRequest(
            LockerA,
            ownerHandle: "ws-A",
            ownerIncarnation: 1,
            fileSessionIncarnation: 1,
            protocolId: "PageMode",
            semanticResourceSet: ["Page(17)"],
            localFootprint: [new LockResource(17, LockPurpose.DataPage)],
            expandedNativePlan: [MakeRangeRequest(10, 0x500000UL)],
            planGeneration: 1,
            waitPolicy: LockWaitPolicy.NoWait);

        LockRequestResult rejected = coordinator.AcquireResources(
            reqWithPlan,
            localLocks,
            LockLifetime.Transaction,
            new ImmediateScheduler(),
            nativeAdapter: null);

        Assert.False(rejected.Succeeded);
        Assert.Null(rejected.Grants);
        Assert.Equal(LockRequestState.Failed, rejected.Request.State);
        Assert.Equal(LockRequestPrimaryOutcome.PlanFailed, rejected.Request.PrimaryOutcome);
        Assert.Equal(SecondaryReleaseOutcome.NotNeeded, rejected.Request.SecondaryReleaseOutcome);
        Assert.Null(rejected.DaoError);
        Assert.Contains("INativeRangeAdapter", rejected.FailureDetail, StringComparison.Ordinal);
        Assert.Null(localLocks.Holding(17)); // No local claim leaked.
        Assert.Empty(coordinator.ActiveRequests);

        // Empty ExpandedNativePlan with nativeAdapter=null still succeeds normally.
        LockRequest reqLocalOnly = coordinator.ReserveRequest(
            LockerA,
            ownerHandle: "ws-A",
            ownerIncarnation: 1,
            fileSessionIncarnation: 1,
            protocolId: "LocalOnly",
            semanticResourceSet: ["Page(18)"],
            localFootprint: [new LockResource(18, LockPurpose.DataPage)],
            expandedNativePlan: [],
            planGeneration: 2,
            waitPolicy: LockWaitPolicy.NoWait);

        LockRequestResult granted = coordinator.AcquireResources(
            reqLocalOnly,
            localLocks,
            LockLifetime.Transaction,
            new ImmediateScheduler(),
            nativeAdapter: null);

        Assert.True(granted.Succeeded, granted.FailureDetail);
        Assert.Equal(LockRequestState.Granted, granted.Request.State);
        Assert.Equal(LockRequestPrimaryOutcome.Granted, granted.Request.PrimaryOutcome);
        Assert.NotNull(localLocks.Holding(18));
        localLocks.ReleaseAll(LockerA, LockLifetime.Transaction);
    }
}
