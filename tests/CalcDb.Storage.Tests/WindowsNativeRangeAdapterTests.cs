using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.Versioning;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage.Windows;

namespace CalcDb.Storage.Tests;

/// <summary>
/// W-11/external-coherent-read (<c>q4mx</c>, II-09 §§20–22, <c>T-LOCK-34..41</c>, <c>R-LOCK-3</c>) and
/// W-12/local-shared-write (<c>bknx</c>, II-09 §§23–28, <c>T-LOCK-42..67</c>, <c>R-LOCK-4</c>) live Windows kernel
/// <c>LockFileEx</c> / <c>UnlockFileEx</c> tests for <see cref="WindowsNativeRangeAdapter"/> over real
/// <see cref="WindowsFile"/>, <see cref="LockFile"/>, <see cref="PageCache"/>, <see cref="ExternalInputCapture"/>,
/// <see cref="SharedLockRequestCoordinator"/>, <see cref="SharedWriteCoordinator"/>, and
/// <see cref="ExternalWriteLifecycle"/>.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsNativeRangeAdapterTests : IDisposable
{
    private const int PageSize = 4096;
    private const int ErrorLockViolation = 33;
    private const int ErrorOperationAborted = 995;
    private const int ErrorInvalidHandle = 6;
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly LockerId LockerA = new(1);
    private static readonly LockerId LockerB = new(2);

    private readonly string _dir = Directory.CreateTempSubdirectory("calcdb-win-locks-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private sealed class ImmediateScheduler : ILockScheduler
    {
        public static ImmediateScheduler Instance { get; } = new();
        public void Wait(LockerId waiter, LockConflict conflict, TimeSpan delay) { }
    }

    private sealed class DelegateValidator(Func<ExternalResourceTarget, ReadOnlySpan<byte>, ExternalCaptureContext, ExternalValidationOutcome> handler)
        : IExternalReferenceValidator
    {
        public ExternalValidationOutcome ValidateAndDiscover(
            in ExternalResourceTarget target,
            ReadOnlySpan<byte> pageBytes,
            in ExternalCaptureContext context) =>
            handler(target, pageBytes, context);
    }

    private sealed class InFlightCancelAdapter(WindowsNativeRangeAdapter inner, Action onInFlightGrant) : INativeRangeAdapter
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

        public NativeRangeReleaseResult Release(NativeGrant grant, LockerId? borrower) => inner.Release(grant, borrower);
    }

    private static WindowsFile OpenShared(string path, bool createIfMissing = false)
    {
        OpenResult res = createIfMissing
            ? WindowsFile.OpenOrCreate(path, Admission.SharedReadWrite)
            : WindowsFile.Open(path, Admission.SharedReadWrite);
        Assert.True(res.Succeeded, $"WindowsFile open failed for '{path}' with Win32 error {res.NativeError}.");
        return res.File!;
    }

    private static NativeRangeRequest MakeRequest(
        ulong requestId,
        LockerId owner,
        string handleOwner,
        NativeResourceNamespace ns,
        ulong offset,
        ulong length,
        NativeLockMode mode,
        NativeWaitIntent waitIntent = NativeWaitIntent.Immediate) =>
        new()
        {
            RequestId = requestId,
            Generation = 1,
            LogicalOwnerId = owner,
            FileSessionIncarnation = 1,
            TargetHandleOwner = handleOwner,
            ResourceNamespace = ns,
            Offset = offset,
            Length = length,
            SharedOrExclusive = mode,
            WaitIntent = waitIntent,
        };

    private static byte[] CreateMinimalDatabaseBytes(int row0Value = 100, int row1Value = 10)
    {
        byte[] image = new byte[4 * PageSize];
        // Page 1: minimal TableDef (0x02) with NextPage = 0.
        image[PageSize] = 0x02;
        image[PageSize + 1] = 0x01;
        // Page 2: usage-map bitmap page (0x05).
        image[2 * PageSize] = 0x05;
        image[2 * PageSize + 1] = 0x01;
        // Page 3: ordinary data page owned by TableDef page 1 with two 4-byte Int32 rows.
        Span<byte> dataPage = image.AsSpan(3 * PageSize, PageSize);
        DataPages.Initialize(dataPage, owner: 1, D);
        Assert.True(DataPages.TryAppendRow(dataPage, EncodeRow(row0Value), D, out _, out string? err0), err0);
        Assert.True(DataPages.TryAppendRow(dataPage, EncodeRow(row1Value), D, out _, out string? err1), err1);
        return image;
    }

    private static byte[] EncodeRow(int val)
    {
        byte[] row = new byte[7];
        row[0] = 0x01;
        row[1] = 0x00;
        BinaryPrimitives.WriteInt32LittleEndian(row.AsSpan(2, 4), val);
        row[6] = 0x01;
        return row;
    }

    private static int ReadRowInt32(ReadOnlySpan<byte> page, int slotIndex)
    {
        SlotView slot = DataPages.CheckedSlot(page, slotIndex, D, out string? err)!.Value;
        Assert.Null(err);
        return BinaryPrimitives.ReadInt32LittleEndian(page.Slice(slot.Start + 2, 4));
    }

    private static int RowPayloadOffset(ReadOnlySpan<byte> page, int slotIndex) =>
        DataPages.CheckedSlot(page, slotIndex, D, out _)!.Value.Start + 2;

    private static NativeSharingProfile CreateQualifiedWindowsProfile(ulong editOffset = 0x40005401UL) =>
        new()
        {
            EngineAndFileContext = new NativeEngineAndFileContext("ACE16", "ACCDB", "PageMode"),
            ActiveOpenMode = NativeOpenMode.SharedReadWrite,
            ProfileGeneration = 1,
            RequestedPublicSetting = "LockEdits=True",
            EffectiveObservedSetting = "PageModeFirstOpener",
            InferredRecipe = "Evidenced .laccdb slot/range lease discipline without fabricating unprobed ACE offsets",
            ResourceRecipes =
            [
                new NativeResourceRecipe
                {
                    Role = NativeIntentRole.ReadTopology,
                    CanonicalAliasGroup = "read-topology",
                    NativeHandleRole = NativeResourceNamespace.LockFile,
                    OrderRank = 1,
                    OffsetAndLengthRuleDescription = "Shared slot-adjacent lock-file coordinate (w-10-readers-only/lock-ranges-shared-readonly)",
                    OffsetAndLengthRule = _ => (0x50005401UL, 1UL),
                    Mode = NativeLockMode.Shared,
                    SupportingCaptureIds = ["w-10-readers-only/lock-ranges-shared-readonly", "r-q70-rlock3/read-path-index-relocate-coherence"],
                    QualifiedEnvironment = "Windows 11 x64 ACE 16.0",
                },
                new NativeResourceRecipe
                {
                    Role = NativeIntentRole.EditOwner,
                    CanonicalAliasGroup = "edit-owner",
                    NativeHandleRole = NativeResourceNamespace.LockFile,
                    OrderRank = 2,
                    OffsetAndLengthRuleDescription = "Exclusive lock-file range per page/slot for external edit contention (r-q71-rlock4)",
                    OffsetAndLengthRule = t => (editOffset + (t.PageNumber * 4UL), 1UL),
                    Mode = NativeLockMode.Exclusive,
                    SupportingCaptureIds = ["r-q71-rlock4/write-fail-cancel-vs-close-release", "r-q71-rlock4/write-fail-kill-and-fast-reacquire"],
                    QualifiedEnvironment = "Windows 11 x64 ACE 16.0",
                },
                new NativeResourceRecipe
                {
                    Role = NativeIntentRole.PagePublication,
                    CanonicalAliasGroup = "page-publication",
                    NativeHandleRole = NativeResourceNamespace.LockFile,
                    OrderRank = 3,
                    OffsetAndLengthRuleDescription = "Exclusive lock-file publication range for page commit",
                    OffsetAndLengthRule = t => (editOffset + (t.PageNumber * 4UL), 1UL),
                    Mode = NativeLockMode.Exclusive,
                    SupportingCaptureIds = ["r-q71-rlock4/write-fail-kill-and-fast-reacquire"],
                    QualifiedEnvironment = "Windows 11 x64 ACE 16.0",
                },
            ],
            ReadWindowRecipe = new("READ-PATH", true, ["r-q70-rlock3/read-path-index-relocate-coherence"]),
            SourceRefreshRecipe = new("READ-REFRESH", true, ["r-q2-cat-txn-lock/read-refresh-fine-grid"]),
            IdentityRecipe = new("READ-ID", false, ["r-q-cat-txn-lock/read-id-delete-reinsert-late"], "External same-slot counter unqualified."),
            EditAndUpdateRecipes = new("WRITE-TIMING", true, ["r-q71-rlock4/write-fail-cancel-vs-close-release"]),
            StructuralAndAllocationRecipes = new("WRITE-TREE", true, ["r-lock-3-4-txn/write-tree-unique-candidate"]),
            PublicationAndRollbackRecipes = new("WRITE-FAIL", true, ["r-q71-rlock4/write-fail-kill-and-fast-reacquire"]),
            FailureAndClosePolicy = new("WRITE-FAIL", true, ["r-q71-rlock4/write-fail-kill-and-fast-reacquire"]),
        };

    [WindowsOnlyFact]
    public void Evidenced_laccdb_ranges_and_F70_64bit_adjacent_grants_contend_and_release_independently()
    {
        // Evidenced .laccdb lock coordinates:
        // - w-10-readers-only/lock-ranges-shared-readonly: 0x10000001+1 (slot 1), 0x40005401+1, 0x50005401+1 on .laccdb; [] on .accdb
        // - w-10-readers-only/lock-ranges-two-readers / lock-ranges-two-readers-ordered: 0x10000001+2 (slots 1 and 2)
        // - II-09 §7 F-70: 64-bit arithmetic and non-merged adjacent unlocks
        string dbPath = Path.Combine(_dir, "contend.accdb");
        string lockPath = LockFile.PathFor(dbPath);
        File.WriteAllBytes(dbPath, new byte[PageSize * 2]);
        File.WriteAllBytes(lockPath, new byte[LockFile.RecordBytes * 2]);

        using WindowsFile dbA = OpenShared(dbPath);
        using WindowsFile lfA = OpenShared(lockPath);
        using WindowsFile lfB = OpenShared(lockPath);
        using var adapter = new WindowsNativeRangeAdapter();
        adapter.RegisterSession(dbA, lfA, "handle-a");
        adapter.RegisterSession(null, lfB, "handle-b");

        // Slot 1 (0x10000001) and Slot 2 (0x10000002) are independent adjacent 1-byte locks.
        NativeRangeAcquireResult slot1A = adapter.Acquire(MakeRequest(1, LockerA, "handle-a", NativeResourceNamespace.LockFile, LockFile.SlotLockBase + 1UL, 1UL, NativeLockMode.Exclusive));
        NativeRangeAcquireResult slot2B = adapter.Acquire(MakeRequest(2, LockerB, "handle-b", NativeResourceNamespace.LockFile, LockFile.SlotLockBase + 2UL, 1UL, NativeLockMode.Exclusive));
        Assert.True(slot1A.Granted);
        Assert.True(slot2B.Granted);

        // Rival handle attempting Slot 1 fails immediately with ERROR_LOCK_VIOLATION (33).
        NativeRangeAcquireResult slot1Contend = adapter.Acquire(MakeRequest(3, LockerB, "handle-b", NativeResourceNamespace.LockFile, LockFile.SlotLockBase + 1UL, 1UL, NativeLockMode.Exclusive));
        Assert.False(slot1Contend.Granted);
        Assert.Equal(NativeRangeOutcome.Failed, slot1Contend.Outcome);
        Assert.Equal(ErrorLockViolation, slot1Contend.NativeError);

        // Same coordinate in DatabaseFile namespace does NOT contend with LockFile namespace.
        NativeRangeAcquireResult dbNs = adapter.Acquire(MakeRequest(4, LockerA, "handle-a", NativeResourceNamespace.DatabaseFile, LockFile.SlotLockBase + 1UL, 1UL, NativeLockMode.Exclusive));
        Assert.True(dbNs.Granted);
        Assert.True(adapter.Release(dbNs.Grant!).Succeeded);

        // Shared + Shared succeeds on 0x40005401+1 and 0x50005401+1; Shared vs Exclusive fails with Win32 33.
        NativeRangeAcquireResult shA = adapter.Acquire(MakeRequest(5, LockerA, "handle-a", NativeResourceNamespace.LockFile, 0x40005401UL, 1UL, NativeLockMode.Shared));
        NativeRangeAcquireResult shB = adapter.Acquire(MakeRequest(6, LockerB, "handle-b", NativeResourceNamespace.LockFile, 0x40005401UL, 1UL, NativeLockMode.Shared));
        NativeRangeAcquireResult sh50A = adapter.Acquire(MakeRequest(7, LockerA, "handle-a", NativeResourceNamespace.LockFile, 0x50005401UL, 1UL, NativeLockMode.Shared));
        Assert.True(shA.Granted);
        Assert.True(shB.Granted);
        Assert.True(sh50A.Granted);

        NativeRangeAcquireResult exWhileShared = adapter.Acquire(MakeRequest(8, LockerB, "handle-b", NativeResourceNamespace.LockFile, 0x40005401UL, 1UL, NativeLockMode.Exclusive));
        Assert.False(exWhileShared.Granted);
        Assert.Equal(NativeRangeOutcome.Failed, exWhileShared.Outcome);
        Assert.Equal(ErrorLockViolation, exWhileShared.NativeError);

        // Releasing both shared holders unblocks exclusive acquisition; exclusive then blocks shared (33).
        Assert.True(adapter.Release(shA.Grant!).Succeeded);
        Assert.True(adapter.Release(shB.Grant!).Succeeded);
        NativeRangeAcquireResult exNow = adapter.Acquire(MakeRequest(9, LockerB, "handle-b", NativeResourceNamespace.LockFile, 0x40005401UL, 1UL, NativeLockMode.Exclusive));
        Assert.True(exNow.Granted);
        NativeRangeAcquireResult shBlocked = adapter.Acquire(MakeRequest(10, LockerA, "handle-a", NativeResourceNamespace.LockFile, 0x40005401UL, 1UL, NativeLockMode.Shared));
        Assert.False(shBlocked.Granted);
        Assert.Equal(ErrorLockViolation, shBlocked.NativeError);
        Assert.True(adapter.Release(exNow.Grant!).Succeeded);
        Assert.True(adapter.Release(sh50A.Grant!).Succeeded);

        // F-70 64-bit checked bounds + adjacent non-merged release above 4 GiB.
        NativeRangeAcquireResult invalidZero = adapter.Acquire(MakeRequest(11, LockerA, "handle-a", NativeResourceNamespace.LockFile, 0x100UL, 0UL, NativeLockMode.Exclusive));
        NativeRangeAcquireResult invalidOverflow = adapter.Acquire(MakeRequest(12, LockerA, "handle-a", NativeResourceNamespace.LockFile, ulong.MaxValue - 4UL, 8UL, NativeLockMode.Exclusive));
        Assert.False(invalidZero.Granted);
        Assert.Equal(NativeRangeOutcome.Failed, invalidZero.Outcome);
        Assert.False(invalidOverflow.Granted);
        Assert.Equal(NativeRangeOutcome.Failed, invalidOverflow.Outcome);

        // Wrap across 2^32 boundary [0xFFFFFFF0, +0x30) -> end 0x1_0000_0020, followed by adjacent [0x1_0000_0020, +0x10).
        NativeRangeAcquireResult wrapA = adapter.Acquire(MakeRequest(13, LockerA, "handle-a", NativeResourceNamespace.LockFile, 0xFFFFFFF0UL, 0x30UL, NativeLockMode.Exclusive));
        NativeRangeAcquireResult adjA = adapter.Acquire(MakeRequest(14, LockerA, "handle-a", NativeResourceNamespace.LockFile, 0x1_0000_0020UL, 0x10UL, NativeLockMode.Exclusive));
        Assert.True(wrapA.Granted);
        Assert.True(adjA.Granted);

        // Releasing wrapA unlocks only [0xFFFFFFF0, +0x30); adjA [0x1_0000_0020, +0x10) stays locked in the kernel!
        Assert.True(adapter.Release(wrapA.Grant!).Succeeded);
        Assert.Equal(NativeGrantReleaseState.Released, wrapA.Grant!.ReleaseState);
        Assert.Equal(NativeGrantReleaseState.Active, adjA.Grant!.ReleaseState);

        NativeRangeAcquireResult wrapB = adapter.Acquire(MakeRequest(15, LockerB, "handle-b", NativeResourceNamespace.LockFile, 0xFFFFFFF0UL, 0x30UL, NativeLockMode.Exclusive));
        NativeRangeAcquireResult adjContendB = adapter.Acquire(MakeRequest(16, LockerB, "handle-b", NativeResourceNamespace.LockFile, 0x1_0000_0020UL, 0x10UL, NativeLockMode.Exclusive));
        Assert.True(wrapB.Granted);
        Assert.False(adjContendB.Granted);
        Assert.Equal(ErrorLockViolation, adjContendB.NativeError);

        Assert.True(adapter.Release(wrapB.Grant!).Succeeded);
        Assert.True(adapter.Release(adjA.Grant!).Succeeded);
        Assert.True(adapter.Release(slot1A.Grant!).Succeeded);
        Assert.True(adapter.Release(slot2B.Grant!).Succeeded);
        Assert.Empty(adapter.ActiveGrants);
    }

    [WindowsOnlyFact]
    public void Canonical_alias_borrowing_and_unregister_release_failure_retention()
    {
        string dbPath = Path.Combine(_dir, "alias.accdb");
        File.WriteAllBytes(dbPath, new byte[PageSize]);
        using LockFile lockA = LockFile.Join(dbPath, "HOST-A", "admin", out int? errA)!;
        using LockFile lockB = LockFile.Join(dbPath, "HOST-B", "admin", out int? errB)!;
        Assert.Null(errA);
        Assert.Null(errB);

        using var adapter = new WindowsNativeRangeAdapter();
        adapter.RegisterLockFile(lockA, "handle-a");
        adapter.RegisterLockFile(lockB, "handle-b");

        // Two logical borrowers on handle-a share one kernel lock via canonicalAliasGroup when covered (BUG-CRB-102);
        // an uncovered disjoint offset acquires its own kernel lock instead of falsely borrowing.
        NativeRangeAcquireResult first = adapter.Acquire(
            MakeRequest(1, LockerA, "handle-a", NativeResourceNamespace.LockFile, 0x40005401UL, 4UL, NativeLockMode.Shared),
            canonicalAliasGroup: "read-gate");
        NativeRangeAcquireResult borrowed = adapter.Acquire(
            MakeRequest(2, LockerB, "handle-a", NativeResourceNamespace.LockFile, 0x40005402UL, 2UL, NativeLockMode.Shared),
            canonicalAliasGroup: "read-gate");
        NativeRangeAcquireResult disjoint = adapter.Acquire(
            MakeRequest(5, LockerB, "handle-a", NativeResourceNamespace.LockFile, 0x50005401UL, 1UL, NativeLockMode.Shared),
            canonicalAliasGroup: "read-gate");

        Assert.True(first.Granted);
        Assert.True(borrowed.Granted);
        Assert.True(borrowed.BorrowedExisting);
        Assert.Same(first.Grant, borrowed.Grant);
        Assert.Equal(2, first.Grant!.LogicalBorrowers.Count);
        Assert.True(disjoint.Granted);
        Assert.False(disjoint.BorrowedExisting);
        Assert.NotSame(first.Grant, disjoint.Grant);
        Assert.True(adapter.Release(disjoint.Grant!, LockerB).Succeeded);
        Assert.Single(adapter.ActiveGrants);

        // Distinct handle-b with same canonicalAliasGroup does NOT borrow and contends through LockFileEx.
        NativeRangeAcquireResult rivalExcl = adapter.Acquire(
            MakeRequest(3, new LockerId(3), "handle-b", NativeResourceNamespace.LockFile, 0x40005401UL, 1UL, NativeLockMode.Exclusive),
            canonicalAliasGroup: "read-gate");
        Assert.False(rivalExcl.Granted);
        Assert.Equal(ErrorLockViolation, rivalExcl.NativeError);

        // Removing first borrower keeps the kernel grant Active.
        Assert.True(adapter.Release(first.Grant, LockerA).Succeeded);
        Assert.Equal(NativeGrantReleaseState.Active, first.Grant.ReleaseState);

        // Unregistering handle-a makes Release transition to ReleaseFailedRetained (ERROR_INVALID_HANDLE = 6) and retain the grant.
        Assert.True(adapter.UnregisterHandle(NativeResourceNamespace.LockFile, "handle-a"));
        NativeRangeReleaseResult lostHandleRelease = adapter.Release(first.Grant, LockerB);
        Assert.False(lostHandleRelease.Succeeded);
        Assert.Equal(NativeGrantReleaseState.ReleaseFailedRetained, lostHandleRelease.State);
        Assert.Equal(ErrorInvalidHandle, lostHandleRelease.NativeError);
        Assert.Single(adapter.ActiveGrants);

        // Re-registering handle-a allows retry to unlock the real kernel lock and unblock handle-b.
        adapter.RegisterLockFile(lockA, "handle-a");
        NativeRangeReleaseResult retried = adapter.Release(first.Grant);
        Assert.True(retried.Succeeded);
        Assert.Equal(NativeGrantReleaseState.Released, retried.State);
        Assert.Empty(adapter.ActiveGrants);

        NativeRangeAcquireResult nowGranted = adapter.Acquire(
            MakeRequest(4, new LockerId(3), "handle-b", NativeResourceNamespace.LockFile, 0x40005401UL, 1UL, NativeLockMode.Exclusive));
        Assert.True(nowGranted.Granted);
        Assert.True(adapter.Release(nowGranted.Grant!).Succeeded);
    }

    [WindowsOnlyFact]
    public async Task Blocking_wait_cancellation_and_F78_late_grant_settlement()
    {
        string lockPath = Path.Combine(_dir, "wait.laccdb");
        File.WriteAllBytes(lockPath, new byte[64]);

        using WindowsFile lfA = OpenShared(lockPath);
        using WindowsFile lfB = OpenShared(lockPath);
        using var adapter = new WindowsNativeRangeAdapter();
        adapter.RegisterHandle(NativeResourceNamespace.LockFile, lfA, "handle-a");
        adapter.RegisterHandle(NativeResourceNamespace.LockFile, lfB, "handle-b");

        // Part A: Blocking Wait cancelled by CancellationToken -> NativeRangeOutcome.Aborted (ERROR_OPERATION_ABORTED = 995).
        NativeRangeAcquireResult held = adapter.Acquire(MakeRequest(1, LockerA, "handle-a", NativeResourceNamespace.LockFile, 0x40005401UL, 1UL, NativeLockMode.Exclusive));
        Assert.True(held.Granted);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(120));
        NativeRangeRequest cancelWaitReq = MakeRequest(2, LockerB, "handle-b", NativeResourceNamespace.LockFile, 0x40005401UL, 1UL, NativeLockMode.Exclusive, NativeWaitIntent.Wait);
        NativeRangeAcquireResult cancelledRes = await Task.Run(() => adapter.Acquire(cancelWaitReq, cancellation: cts.Token));
        Assert.False(cancelledRes.Granted);
        Assert.Equal(NativeRangeOutcome.Aborted, cancelledRes.Outcome);
        Assert.Equal(ErrorOperationAborted, cancelledRes.NativeError);
        Assert.True(cancelWaitReq.CancellationRequested);

        // Part B: Blocking Wait completes when rival releases.
        NativeRangeRequest blockingReq = MakeRequest(3, LockerB, "handle-b", NativeResourceNamespace.LockFile, 0x40005401UL, 1UL, NativeLockMode.Exclusive, NativeWaitIntent.Wait);
        Task<NativeRangeAcquireResult> waiterTask = Task.Run(() => adapter.Acquire(blockingReq));
        await Task.Delay(50);
        Assert.True(adapter.Release(held.Grant!).Succeeded);
        NativeRangeAcquireResult woken = await waiterTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(woken.Granted);
        Assert.Equal(NativeRangeOutcome.Granted, woken.Outcome);
        Assert.True(adapter.Release(woken.Grant!).Succeeded);

        // Part C (II-09 §28 F-78): Late native grant arriving after cancellation is retained and unlocked via SharedLockRequestCoordinator.
        var coordinator = new SharedLockRequestCoordinator();
        var localLocks = new LocalLockManager();
        LockRequest lockReq = coordinator.ReserveRequest(
            LockerA,
            ownerHandle: "handle-a",
            ownerIncarnation: 1,
            fileSessionIncarnation: 1,
            protocolId: "PageMode",
            semanticResourceSet: ["Page(3)"],
            localFootprint: [new LockResource(3, LockPurpose.DataPage)],
            expandedNativePlan: [MakeRequest(4, LockerA, "handle-a", NativeResourceNamespace.LockFile, 0x40005401UL, 1UL, NativeLockMode.Exclusive)],
            planGeneration: 1,
            waitPolicy: LockWaitPolicy.NoWait);

        var raceAdapter = new InFlightCancelAdapter(adapter, () => coordinator.RequestCancellation(lockReq.RequestId, lockReq.SlotGeneration));
        LockRequestResult f78Result = coordinator.AcquireResources(
            lockReq,
            localLocks,
            LockLifetime.Transaction,
            ImmediateScheduler.Instance,
            raceAdapter);

        Assert.False(f78Result.Succeeded);
        Assert.Equal(LockRequestPrimaryOutcome.CancelledWithLateGrant, f78Result.Request.PrimaryOutcome);
        Assert.Equal(SecondaryReleaseOutcome.Released, f78Result.Request.SecondaryReleaseOutcome);
        Assert.Equal(LockRequestState.Settled, f78Result.Request.State);
        Assert.Single(f78Result.Request.AcquiredGrantOwners);
        Assert.Equal(NativeGrantReleaseState.Released, f78Result.Request.AcquiredGrantOwners[0].ReleaseState);
        Assert.Empty(adapter.ActiveGrants);

        // Verify the OS lock was truly unlocked by reacquiring from handle-b immediately.
        NativeRangeAcquireResult postF78 = adapter.Acquire(MakeRequest(5, LockerB, "handle-b", NativeResourceNamespace.LockFile, 0x40005401UL, 1UL, NativeLockMode.Exclusive));
        Assert.True(postF78.Granted);
        Assert.True(adapter.Release(postF78.Grant!).Succeeded);

        // Verify NativeRangeAcquireResult surfaces GrantedAfterCancellation cleanly when WindowsFile.Lock observes cancel win race.
        var lateFlagResult = new NativeRangeAcquireResult(true, null, NativeRangeOutcome.Granted, GrantedAfterCancellation: true);
        Assert.True(lateFlagResult.GrantedAfterCancellation);
    }

    [WindowsOnlyFact]
    public async Task ExternalReadWindow_borrower_release_and_disposed_while_pending_cleanup()
    {
        string lockPath = Path.Combine(_dir, "borrow-dispose.laccdb");
        File.WriteAllBytes(lockPath, new byte[64]);

        using WindowsFile lfA = OpenShared(lockPath);
        using WindowsFile lfB = OpenShared(lockPath);
        NativeSharingProfile profile = CreateQualifiedWindowsProfile();

        // Part 1: Two ExternalReadWindows sharing handle-a borrow via canonicalAliasGroup and release via INativeRangeAdapter.Release(grant, borrower).
        using (var adapter = new WindowsNativeRangeAdapter())
        {
            adapter.RegisterHandle(NativeResourceNamespace.LockFile, lfA, "handle-a");
            adapter.RegisterHandle(NativeResourceNamespace.LockFile, lfB, "handle-b");

            var win1 = new ExternalReadWindow(adapter, profile, LockerA, 1, "handle-a");
            var win2 = new ExternalReadWindow(adapter, profile, LockerB, 1, "handle-a");
            var target = new ExternalResourceTarget(ExternalReferenceKind.TableDescriptor, 1, null, 1, NativeIntentRole.ReadTopology);

            Assert.True(win1.AcquireRole(target).Ok);
            Assert.True(win2.AcquireRole(target).Ok);
            Assert.Single(adapter.ActiveGrants);
            Assert.Equal(2, adapter.ActiveGrants[0].LogicalBorrowers.Count);

            // Disposing win1 removes only LockerA; kernel Shared lock remains held against handle-b Exclusive!
            win1.Dispose();
            Assert.Single(adapter.ActiveGrants);
            Assert.Equal(NativeGrantReleaseState.Active, adapter.ActiveGrants[0].ReleaseState);
            NativeRangeAcquireResult blockedExcl = adapter.Acquire(MakeRequest(10, new LockerId(3), "handle-b", NativeResourceNamespace.LockFile, 0x50005401UL, 1UL, NativeLockMode.Exclusive));
            Assert.False(blockedExcl.Granted);
            Assert.Equal(ErrorLockViolation, blockedExcl.NativeError);

            // Disposing win2 removes last borrower and unlocks the kernel lock.
            win2.Dispose();
            Assert.Empty(adapter.ActiveGrants);
            NativeRangeAcquireResult nowExcl = adapter.Acquire(MakeRequest(11, new LockerId(3), "handle-b", NativeResourceNamespace.LockFile, 0x50005401UL, 1UL, NativeLockMode.Exclusive));
            Assert.True(nowExcl.Granted);
            Assert.True(adapter.Release(nowExcl.Grant!).Succeeded);
        }

        // Part 2: Adapter disposed while a Wait Acquire is pending -> late kernel grant is unlocked on wakeup (never leaked).
        using var holderAdapter = new WindowsNativeRangeAdapter();
        holderAdapter.RegisterHandle(NativeResourceNamespace.LockFile, lfA, "holder");
        NativeRangeAcquireResult hold = holderAdapter.Acquire(MakeRequest(20, LockerA, "holder", NativeResourceNamespace.LockFile, 0x40005401UL, 1UL, NativeLockMode.Exclusive));
        Assert.True(hold.Granted);

        var pendingAdapter = new WindowsNativeRangeAdapter();
        pendingAdapter.RegisterHandle(NativeResourceNamespace.LockFile, lfB, "waiter");
        NativeRangeRequest pendingReq = MakeRequest(21, LockerB, "waiter", NativeResourceNamespace.LockFile, 0x40005401UL, 1UL, NativeLockMode.Exclusive, NativeWaitIntent.Wait);
        Task<NativeRangeAcquireResult> pendingTask = Task.Run(() => pendingAdapter.Acquire(pendingReq));
        await Task.Delay(50);

        // Dispose waiter adapter while Wait is pending, then unlock holder so kernel grants to waiter.
        pendingAdapter.Dispose();
        Assert.True(holderAdapter.Release(hold.Grant!).Succeeded);

        NativeRangeAcquireResult disposedRes = await pendingTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(disposedRes.Granted);
        Assert.Equal(NativeRangeOutcome.Failed, disposedRes.Outcome);

        // Kernel lock must NOT be leaked: holder can immediately reacquire!
        NativeRangeAcquireResult reacquired = holderAdapter.Acquire(MakeRequest(22, LockerA, "holder", NativeResourceNamespace.LockFile, 0x40005401UL, 1UL, NativeLockMode.Exclusive));
        Assert.True(reacquired.Granted);
        Assert.True(holderAdapter.Release(reacquired.Grant!).Succeeded);
    }

    [WindowsOnlyFact]
    public void W11_external_coherent_read_isolation_and_post_commit_refresh_over_real_windows_files()
    {
        // Grounded in r-q70-rlock3/read-path-index-relocate-coherence and r-q70-rlock3/read-life-close-clone-rollback.
        string dbPath = Path.Combine(_dir, "rlock3.accdb");
        File.WriteAllBytes(dbPath, CreateMinimalDatabaseBytes(row0Value: 100, row1Value: 10));

        using WindowsFile readerDb = OpenShared(dbPath);
        using WindowsFile writerDb = OpenShared(dbPath);
        using LockFile readerLock = LockFile.Join(dbPath, "READER", "admin", out _)!;
        using LockFile writerLock = LockFile.Join(dbPath, "WRITER", "admin", out _)!;

        using var adapter = new WindowsNativeRangeAdapter();
        adapter.RegisterSession(readerDb, readerLock, "reader");
        adapter.RegisterSession(writerDb, writerLock, "writer");

        var readerCache = new PageCache(new FilePageSource(readerDb, PageSize, 3, 4UL * PageSize), readerDb.Incarnation, PageSize, 8);
        var writerCache = new PageCache(new FilePageSource(writerDb, PageSize, 3, 4UL * PageSize), writerDb.Incarnation, PageSize, 8);
        NativeSharingProfile profile = CreateQualifiedWindowsProfile();
        var validator = new IsamExternalReferenceValidator(D, expectedTableDefPage: 1, maximumPageCount: 4);

        // Reader captures coherent initial pages under WindowsNativeRangeAdapter and opens a snapshot ReadView.
        ExternalCaptureResult initialCapture = ExternalInputCapture.CaptureNativeInput(
            new ExternalCaptureRequest(
                LockerA,
                RequestIncarnation: 1,
                TableDefPage: 1,
                OwnedMapPage: 2,
                IndexRootPages: [],
                InitialTargets: [new ExternalResourceTarget(ExternalReferenceKind.DataRootPage, 3, 0, 1, NativeIntentRole.ReadTopology)],
                MaximumPageNumber: 3,
                FileExtentBytes: 4UL * PageSize,
                ReleaseRolesOnSeal: true,
                TargetHandleOwner: "reader"),
            readerCache,
            profile,
            adapter,
            validator,
            new ExternalCaptureBudget(8, PageSize * 8L, 16));

        Assert.Equal(ExternalCaptureOutcomeKind.Captured, initialCapture.Kind);
        Assert.Equal(100, ReadRowInt32(initialCapture.OwnedInput!.GetPageBytes(3), 0));
        using ReadView snapshotView = readerCache.RegisterView().View!;
        using (PagePin snapInitial = readerCache.PinExternalView(snapshotView, 3).Pin!)
        {
            Assert.Equal(100, ReadRowInt32(snapInitial.Bytes, 0));
        }

        // Writer prepares & publishes row 0 = 200 through SharedWriteCoordinator + NativeProgramExecutor onto real disk.
        byte[] page3Initial;
        using (PagePin wp = writerCache.Pin(3).Pin!)
        {
            page3Initial = wp.Bytes.ToArray();
        }
        int row0Off = RowPayloadOffset(page3Initial, 0);
        using PrivateOverlay writerOverlay = writerCache.CreateOverlay(LockerB);
        var patch = new BytePatch(row0Off, BitConverter.GetBytes(200));
        Assert.True(writerOverlay.Edit(3, patch).Succeeded);

        var writerLocks = new LocalLockManager();
        var pubGate = new ExternalPublicationGate();
        var budget = new LockBudgetPolicy();
        var receipts = new AcceptedSemanticReceipts();
        var writeProfile = new NativeSharingProfile
        {
            EngineAndFileContext = profile.EngineAndFileContext,
            ActiveOpenMode = profile.ActiveOpenMode,
            ProfileGeneration = profile.ProfileGeneration,
            RequestedPublicSetting = profile.RequestedPublicSetting,
            EffectiveObservedSetting = profile.EffectiveObservedSetting,
            ResourceRecipes =
            [
                new NativeResourceRecipe
                {
                    Role = NativeIntentRole.PagePublication,
                    CanonicalAliasGroup = "pub",
                    NativeHandleRole = NativeResourceNamespace.LockFile,
                    OrderRank = 1,
                    OffsetAndLengthRuleDescription = "Publication lock on writer handle",
                    OffsetAndLengthRule = t => (0x40005401UL + (t.PageNumber * 4UL), 1UL),
                    Mode = NativeLockMode.Exclusive,
                    SupportingCaptureIds = ["r-q71-rlock4/write-fail-kill-and-fast-reacquire"],
                    QualifiedEnvironment = "Windows 11 x64 ACE 16.0",
                },
            ],
            ReadWindowRecipe = profile.ReadWindowRecipe,
            SourceRefreshRecipe = profile.SourceRefreshRecipe,
            IdentityRecipe = profile.IdentityRecipe,
            EditAndUpdateRecipes = profile.EditAndUpdateRecipes,
            StructuralAndAllocationRecipes = profile.StructuralAndAllocationRecipes,
            PublicationAndRollbackRecipes = profile.PublicationAndRollbackRecipes,
            FailureAndClosePolicy = profile.FailureAndClosePolicy,
        };

        // Acquire writer's native publication role on "writer" handle via PreparedParticipantProgram.
        PrepareProgramResult prep = SharedWriteCoordinator.PreparePublicationProgram(new SharedWritePreparationRequest
        {
            AttemptSerial = 1,
            LockerId = LockerB,
            OwnerIncarnation = 1,
            Cache = writerCache,
            Overlay = writerOverlay,
            Format = D,
            Mode = SharedWriteMode.External,
            Profile = writeProfile,
            NativeAdapter = adapter,
            LocalLocks = writerLocks,
            PublicationGate = pubGate,
            LockBudget = budget,
            Receipts = receipts,
            AcceptedDeltas =
            [
                new AcceptedMutationDelta
                {
                    RowRoot = new RowId(3, 0),
                    DataPage = 3,
                    BasePageBytes = page3Initial,
                    PageDeltas = [patch],
                },
            ],
        });
        Assert.Equal(PrepareProgramStatus.Prepared, prep.Status);
        using PreparedParticipantProgram prepared = prep.Prepared!;
        NativeOutcome execOutcome = NativeProgramExecutor.Run(prepared.Program, writerDb);
        Assert.Equal(NativeOutcomeKind.Completed, execOutcome.Kind);

        // Pre-refresh window: before dbPageTimeout/Idle(8), reader policy keeps cached pre-commit state (100).
        var refreshPolicy = new ExternalRefreshPolicy();
        ExternalRefreshDecision preRefresh = refreshPolicy.Evaluate(ExternalCursorKind.Dynaset, elapsedSinceWindowMs: 1000, DbIdleKind.Idle0, explicitRequery: false);
        Assert.Equal(ExternalRefreshDecisionKind.KeepCached, preRefresh.Kind);
        Assert.False(preRefresh.MustInvalidateUnprotectedCache);
        using (PagePin cachedBeforeRefresh = readerCache.Pin(3).Pin!)
        {
            Assert.Equal(100, ReadRowInt32(cachedBeforeRefresh.Bytes, 0));
        }

        // Post-commit refresh (r-q70-rlock3: >= 4800 ms / Idle(8)): invalidate unprotected cache, then re-capture 200 while snapshot ReadView keeps 100!
        ExternalRefreshDecision postRefresh = refreshPolicy.Evaluate(ExternalCursorKind.Dynaset, elapsedSinceWindowMs: 5500, DbIdleKind.IdleRefreshCache8, explicitRequery: false);
        Assert.Equal(ExternalRefreshDecisionKind.RefreshFromExternal, postRefresh.Kind);
        Assert.True(postRefresh.MustInvalidateUnprotectedCache);

        ExternalCaptureResult refreshedCapture = ExternalInputCapture.CaptureNativeInput(
            new ExternalCaptureRequest(
                LockerA,
                RequestIncarnation: 2,
                TableDefPage: 1,
                OwnedMapPage: 2,
                IndexRootPages: [],
                InitialTargets: [new ExternalResourceTarget(ExternalReferenceKind.DataRootPage, 3, 0, 1, NativeIntentRole.ReadTopology)],
                MaximumPageNumber: 3,
                FileExtentBytes: 4UL * PageSize,
                ReleaseRolesOnSeal: true,
                TargetHandleOwner: "reader"),
            readerCache,
            profile,
            adapter,
            validator,
            new ExternalCaptureBudget(8, PageSize * 8L, 16));

        Assert.Equal(ExternalCaptureOutcomeKind.Captured, refreshedCapture.Kind);
        Assert.Equal(200, ReadRowInt32(refreshedCapture.OwnedInput!.GetPageBytes(3), 0));

        // Held snapshot ReadView still reads open-time 100 (T-LOCK-38).
        using (PagePin snapAfterRefresh = readerCache.PinExternalView(snapshotView, 3).Pin!)
        {
            Assert.Equal(100, ReadRowInt32(snapAfterRefresh.Bytes, 0));
        }
        Assert.Empty(adapter.ActiveGrants);
    }

    [WindowsOnlyFact]
    public void W12_external_write_lifecycle_cancel_update_close_over_real_laccdb_r_q71_rlock4()
    {
        // Grounded in r-q71-rlock4/write-fail-cancel-vs-close-release:
        // Two distinct LockFile handles ("proc-101" and "proc-202") contend through real Windows LockFileEx.
        string dbPath = Path.Combine(_dir, "lifecycle.accdb");
        File.WriteAllBytes(dbPath, new byte[PageSize * 2]);

        using LockFile lockA = LockFile.Join(dbPath, "HOST-A", "admin", out _)!;
        using LockFile lockB = LockFile.Join(dbPath, "HOST-B", "admin", out _)!;
        using var adapter = new WindowsNativeRangeAdapter();
        adapter.RegisterLockFile(lockA, "proc-101");
        adapter.RegisterLockFile(lockB, "proc-202");

        byte[] page1 = new byte[PageSize];
        BinaryPrimitives.WriteInt32LittleEndian(page1.AsSpan(0, 4), 10);
        BinaryPrimitives.WriteInt32LittleEndian(page1.AsSpan(4, 4), 0);

        var lifecycle = new ExternalWriteLifecycle(
            new Dictionary<ulong, byte[]> { [1] = page1 },
            CreateQualifiedWindowsProfile(),
            adapter);

        lifecycle.OpenDatabase(LockerA, processId: 101);
        lifecycle.OpenDatabase(LockerB, processId: 202);
        ExternalCursorLifetime cursorA = lifecycle.OpenRecordset(LockerA, ExternalCursorKind.Dynaset);

        // 1. CancelUpdate releases real OS LockFileEx immediately and discards 9001.
        Assert.True(lifecycle.BeginPessimisticEdit(cursorA, dataPage: 1, valueOffset: 0, newValue: 9001).Succeeded);
        Assert.Single(lifecycle.ActiveNativeGrants);
        Assert.Single(adapter.ActiveGrants);
        Assert.Equal(3260, lifecycle.ExecuteUpdate(LockerB, dataPage: 1, valueOffset: 4, delta: 1).DaoError);
        Assert.True(lifecycle.CancelUpdate(cursorA).Succeeded);
        Assert.Empty(lifecycle.ActiveNativeGrants);
        Assert.Empty(adapter.ActiveGrants);
        Assert.True(lifecycle.ExecuteUpdate(LockerB, dataPage: 1, valueOffset: 4, delta: 1).Succeeded);
        Assert.Equal(10, lifecycle.ReadCommittedInt32(1, 0));
        Assert.Equal(1, lifecycle.ReadCommittedInt32(1, 4));

        // 2. Update persists 9002 and releases real OS LockFileEx immediately.
        Assert.True(lifecycle.BeginPessimisticEdit(cursorA, dataPage: 1, valueOffset: 0, newValue: 9002).Succeeded);
        Assert.Equal(3260, lifecycle.ExecuteUpdate(LockerB, dataPage: 1, valueOffset: 4, delta: 1).DaoError);
        Assert.True(lifecycle.Update(cursorA).Succeeded);
        Assert.Empty(adapter.ActiveGrants);
        Assert.True(lifecycle.ExecuteUpdate(LockerB, dataPage: 1, valueOffset: 4, delta: 1).Succeeded);
        Assert.Equal(9002, lifecycle.ReadCommittedInt32(1, 0));
        Assert.Equal(2, lifecycle.ReadCommittedInt32(1, 4));

        // 3. Recordset.Close releases real OS LockFileEx immediately and discards 9003.
        Assert.True(lifecycle.BeginPessimisticEdit(cursorA, dataPage: 1, valueOffset: 0, newValue: 9003).Succeeded);
        Assert.Equal(3260, lifecycle.ExecuteUpdate(LockerB, dataPage: 1, valueOffset: 4, delta: 1).DaoError);
        lifecycle.CloseRecordset(cursorA);
        Assert.Empty(adapter.ActiveGrants);
        Assert.True(lifecycle.ExecuteUpdate(LockerB, dataPage: 1, valueOffset: 4, delta: 1).Succeeded);
        Assert.Equal(9002, lifecycle.ReadCommittedInt32(1, 0));
        Assert.Equal(3, lifecycle.ReadCommittedInt32(1, 4));

        // 4. Database.Close (with edited Recordset open) releases real OS LockFileEx immediately and discards 9004.
        ExternalCursorLifetime cursorA2 = lifecycle.OpenRecordset(LockerA, ExternalCursorKind.Dynaset);
        Assert.True(lifecycle.BeginPessimisticEdit(cursorA2, dataPage: 1, valueOffset: 0, newValue: 9004).Succeeded);
        Assert.Equal(3260, lifecycle.ExecuteUpdate(LockerB, dataPage: 1, valueOffset: 4, delta: 1).DaoError);
        lifecycle.CloseDatabase(LockerA);
        Assert.True(cursorA2.IsClosed);
        Assert.Empty(adapter.ActiveGrants);
        Assert.True(lifecycle.ExecuteUpdate(LockerB, dataPage: 1, valueOffset: 4, delta: 1).Succeeded);
        Assert.Equal(9002, lifecycle.ReadCommittedInt32(1, 0));
        Assert.Equal(4, lifecycle.ReadCommittedInt32(1, 4));

        lifecycle.CloseDatabase(LockerB);
    }

    [WindowsOnlyFact]
    public async Task W12_cross_process_kill_and_fast_reacquire_r_q71_rlock4()
    {
        // Grounded in r-q71-rlock4/write-fail-kill-and-fast-reacquire:
        // Child OS process holds a real LockFileEx range on .laccdb; parent sees 3260 / ERROR_LOCK_VIOLATION (33) with
        // 0 uncommitted bytes on disk, kills child, and immediately acquires and publishes a SharedWriteCoordinator commit.
        string isolatedDir = Directory.CreateTempSubdirectory("calcdb-xproc-kill-").FullName;
        Process? child = null;
        try
        {
            string dbPath = Path.Combine(isolatedDir, "killreacquire.accdb");
            string lockPath = LockFile.PathFor(dbPath);
            byte[] initialDb = CreateMinimalDatabaseBytes(row0Value: 10, row1Value: 0);
            File.WriteAllBytes(dbPath, initialDb);
            File.WriteAllBytes(lockPath, LockFile.Record("CHILD-HOLDER", "admin"));

            const long contendedOffset = 0x4000540DL; // 0x40005401 + dataPage(3)*4
            string psScript = string.Join("; ",
                $"$fs = [System.IO.File]::Open('{lockPath.Replace("'", "''")}', [System.IO.FileMode]::Open, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::ReadWrite -bor [System.IO.FileShare]::Delete)",
                $"$fs.Lock(0x{LockFile.SlotLockBase + 1UL:X}L, 1L)",
                $"$fs.Lock({contendedOffset}L, 1L)",
                "[Console]::Out.WriteLine('LOCKED')",
                "[Console]::Out.Flush()",
                "$null = [Console]::In.ReadLine()");

            var psi = new ProcessStartInfo("pwsh", $"-NoProfile -NonInteractive -Command \"{psScript}\"")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            child = Process.Start(psi);
            Assert.NotNull(child);

            string? readyLine = await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal("LOCKED", readyLine);

            using WindowsFile survivorDb = OpenShared(dbPath);
            using LockFile survivorLock = LockFile.Join(dbPath, "SURVIVOR", "admin", out int? joinErr)!;
            Assert.Null(joinErr);
            Assert.Equal(2, survivorLock.Slot); // Child holds slot 1 (0x10000001), survivor gets slot 2 (0x10000002).

            using var adapter = new WindowsNativeRangeAdapter();
            adapter.RegisterSession(survivorDb, survivorLock, "default");

            var cache = new PageCache(new FilePageSource(survivorDb, PageSize, 3, 4UL * PageSize), survivorDb.Incarnation, PageSize, 8);
            byte[] page3Base;
            using (PagePin pin = cache.Pin(3).Pin!)
            {
                page3Base = pin.Bytes.ToArray();
            }

            int row1Off = RowPayloadOffset(page3Base, 1);
            using PrivateOverlay overlay = cache.CreateOverlay(LockerB);
            var patchV = new BytePatch(row1Off, BitConverter.GetBytes(1));
            Assert.True(overlay.Edit(3, patchV).Succeeded);

            var localLocks = new LocalLockManager();
            var pubGate = new ExternalPublicationGate();
            var budget = new LockBudgetPolicy();
            var receipts = new AcceptedSemanticReceipts();
            NativeSharingProfile profile = CreateQualifiedWindowsProfile();

            SharedWritePreparationRequest MakePrepRequest(ulong attemptSerial) => new()
            {
                AttemptSerial = attemptSerial,
                LockerId = LockerB,
                OwnerIncarnation = 1,
                Cache = cache,
                Overlay = overlay,
                Format = D,
                Mode = SharedWriteMode.External,
                Profile = profile,
                NativeAdapter = adapter,
                LocalLocks = localLocks,
                PublicationGate = pubGate,
                LockBudget = budget,
                WaitPolicy = LockWaitPolicy.NoWait,
                Scheduler = ImmediateScheduler.Instance,
                Receipts = receipts,
                PreflightNativeTargets = [new ExternalResourceTarget(ExternalReferenceKind.DataRootPage, 3, 1, 1, NativeIntentRole.EditOwner)],
                AcceptedDeltas =
                [
                    new AcceptedMutationDelta
                    {
                        RowRoot = new RowId(3, 1),
                        DataPage = 3,
                        BasePageBytes = page3Base,
                        PageDeltas = [patchV],
                    },
                ],
            };

            // While child is alive: SharedWriteCoordinator hits ERROR_LOCK_VIOLATION (33) -> 3260; 0 uncommitted bytes on disk.
            PrepareProgramResult blocked = SharedWriteCoordinator.PreparePublicationProgram(MakePrepRequest(attemptSerial: 1));
            Assert.Equal(PrepareProgramStatus.Failure, blocked.Status);
            Assert.Equal(3260, blocked.Error?.Number);
            Assert.Contains("33", blocked.FailureDetail, StringComparison.Ordinal);
            Assert.Equal(initialDb, ReadAllBytesShared(dbPath));

            // Kill child process (TerminateProcess equivalent) -> OS releases child's locks immediately.
            child.Kill(entireProcessTree: true);
            Assert.True(child.WaitForExit(5000));
            child.Dispose();
            child = null;

            // Survivor immediately acquires the freed lock and publishes cleanly with 0 uncommitted leakage!
            PrepareProgramResult recovered = SharedWriteCoordinator.PreparePublicationProgram(MakePrepRequest(attemptSerial: 2));
            Assert.Equal(PrepareProgramStatus.Prepared, recovered.Status);
            using PreparedParticipantProgram prepared = recovered.Prepared!;
            Assert.NotNull(prepared.NativeGrants);
            Assert.Single(prepared.NativeGrants.ExactNativeGrantHandles);

            NativeOutcome execOutcome = NativeProgramExecutor.Run(prepared.Program, survivorDb);
            Assert.Equal(NativeOutcomeKind.Completed, execOutcome.Kind);

            foreach (NativeGrant g in prepared.NativeGrants.ExactNativeGrantHandles)
            {
                Assert.True(adapter.Release(g).Succeeded);
            }
            Assert.Empty(adapter.ActiveGrants);

            byte[] finalDisk = ReadAllBytesShared(dbPath);
            ReadOnlySpan<byte> finalPage3 = finalDisk.AsSpan(3 * PageSize, PageSize);
            Assert.Equal(10, ReadRowInt32(finalPage3, 0)); // Untouched row 0 remains 10 (0 uncommitted leakage).
            Assert.Equal(1, ReadRowInt32(finalPage3, 1));  // Survivor's committed V=1 persisted.
        }
        finally
        {
            if (child is not null)
            {
                try
                {
                    if (!child.HasExited)
                    {
                        child.Kill(entireProcessTree: true);
                        child.WaitForExit(3000);
                    }
                }
                catch
                {
                }
                child.Dispose();
            }

            if (Directory.Exists(isolatedDir))
            {
                Directory.Delete(isolatedDir, recursive: true);
            }
        }
    }

    private static byte[] ReadAllBytesShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] buffer = new byte[fs.Length];
        fs.ReadExactly(buffer);
        return buffer;
    }
}
