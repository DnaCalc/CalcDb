using System.Runtime.Versioning;
using CalcDb.Storage.Windows;

namespace CalcDb.Storage.Tests;

/// <summary>
/// Regression tests for BUG-CRB-120 (PageCache live-rollback extent clamp, NativeProgram.PageOutcomes /
/// PageCache.SettleStopped multi-revision PageBracket mixed/uncertain classification, atomic
/// SharedAllocatorRebase.ApplyToOverlay rollback on owner-map failure, and WindowsNativeRangeAdapter
/// Release/Dispose _inFlightReleases barrier under _latch).
/// </summary>
public sealed class Wave76StorageFixesTests : IDisposable
{
    private const int PageSize = 4096;
    private static readonly LockerId LockerA = new(1);

    private readonly string _dir = Directory.CreateTempSubdirectory("calcdb-w76-storage-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public void CompleteLiveRollback_clamps_KnownExtentPages_so_reallocation_does_not_preserve_past_EOF()
    {
        // Start with a 20-page file backed by FilePageSource so any PreserveRound read past EOF fails as Truncated.
        var file = new ControlledFile(PageSize) { Extent = 20UL * PageSize };
        var source = new FilePageSource(file, PageSize, maximumPageNumber: 1024, maximumFileExtent: 1024UL * PageSize);
        var cache = new PageCache(source, file.Incarnation, PageSize, 16);
        cache.NoteExtent(20);

        // Publication 1 appends page 20 (file grows to 21 pages) and fails flush after transfers -> NeedsResolution.
        PrivateOverlay first = cache.CreateOverlay(LockerA);
        Assert.True(first.Edit(12, new WholePage(Filled(0x12))).Succeeded);
        Assert.True(first.Edit(20, new WholePage(Filled(0x20))).Succeeded);

        file.FailFlush = true;
        ProgramPolicy policy = ProgramPolicy.CrashOrderData with { FinalFlush = true };
        var options = new PublicationOptions { Policy = policy, RetainBeforeImages = true };
        PublicationAttempt attempt1 = cache.BeginPublication(first).Attempt!;
        Assert.True(attempt1.PrepareToDetached(retainBeforeImages: true).Succeeded);
        Assert.False(attempt1.Write(file, options).Succeeded);
        Assert.Equal(PublicationStep.NeedsResolution, attempt1.Step);
        Assert.Equal(21UL * PageSize, file.Extent);
        cache.NoteExtent(21);
        Assert.Equal(21UL, cache.KnownExtentPages);

        // Live rollback truncates the file back to 20 pages and must clamp KnownExtentPages back to 20.
        file.FailFlush = false;
        PublicationOutcome rb = cache.ResolveLiveRollback(attempt1, file, policy);
        Assert.True(rb.Succeeded, rb.Failure);
        Assert.Equal(PublicationStep.RolledBack, attempt1.Step);
        Assert.Equal(20UL * PageSize, file.Extent);
        Assert.Equal(20UL, cache.KnownExtentPages);
        first.Dispose();

        // Subsequent publication re-allocating page 20 with RetainBeforeImages=true must NOT schedule a PreserveRound
        // read of page 20 past EOF (which fails with Truncated when KnownExtentPages stayed stale at 21).
        PrivateOverlay second = cache.CreateOverlay(LockerA);
        Assert.True(second.Edit(20, new WholePage(Filled(0x42))).Succeeded);
        PublicationOutcome pub2 = cache.Publish(second, file, new PublicationOptions { RetainBeforeImages = true });
        Assert.True(pub2.Succeeded, pub2.Failure);
        Assert.Equal(21UL * PageSize, file.Extent);
        Assert.True(file.Page(20).All(b => b == 0x42));
        second.Dispose();
        Conservation.Settled(cache);
    }

    [Fact]
    public void PageOutcomes_and_SettleStopped_report_Mixed_and_Uncertain_when_PageBracket_closes_NotStarted()
    {
        // R-CRASH-1 CRASH-ORDER (evidence/r-q8-header-counter): page 0 transfers an opening 2-byte bracket before
        // existing pages and a closing 2-byte bracket after them. If an existing page in between fails, only the
        // opening bracket completed while the closing bracket revision is Pending (NotStarted).
        var file = new ControlledFile(PageSize)
        {
            Extent = 20UL * PageSize,
            Faults = call => call.Page == 10 ? new WriteFault(WriteFaultKind.FailDefinite) : WriteFault.None,
        };
        var cache = new PageCache(file, file.Incarnation, PageSize, 16);
        PrivateOverlay overlay = cache.CreateOverlay(LockerA);
        Assert.True(overlay.Edit(0, new BytePatch(3586, [0x77, 0x88])).Succeeded);
        Assert.True(overlay.Edit(10, new BytePatch(0, [0xAA])).Succeeded);
        Assert.True(overlay.Edit(12, new BytePatch(0, [0xBB])).Succeeded);

        var options = new PublicationOptions
        {
            Roles = new Dictionary<ulong, PageRole>
            {
                [0] = PageRole.NativeState,
                [10] = PageRole.Data,
                [12] = PageRole.Data,
            },
            Bracket = new PageBracket(0, new PageSpan(3586, 3588)),
        };

        PublicationAttempt attempt = cache.BeginPublication(overlay).Attempt!;
        PublicationOutcome outcome = attempt.Run(file, options);

        Assert.False(outcome.Succeeded);
        Assert.Equal(PublicationStep.NeedsResolution, attempt.Step);

        PageEffectOutcome page0 = attempt.PageOutcomes.Single(o => o.PageNumber == 0);
        Assert.Equal(PageDisposition.Mixed, page0.Disposition);
        Assert.Equal(2UL, page0.ProvenBytes);
        Assert.Empty(page0.PossibleEffects);
        Assert.Equal(PhysicalState.Uncertain, cache.StateOf(0));
        Assert.Equal(PhysicalState.Readable, cache.StateOf(10));
        Assert.Equal(PhysicalState.Readable, cache.StateOf(12));

        // Also verify direct NativeProgram.PageOutcomes() under ProgramShape.Repeated: an earlier revision completed
        // while a later revision of the same page never started reports Mixed, and both completed report HoldsRevision.
        var file2 = new ControlledFile(PageSize)
        {
            Extent = 20UL * PageSize,
            Faults = call => call.Page == 11 ? new WriteFault(WriteFaultKind.FailDefinite) : WriteFault.None,
        };
        var unit = new PreparedUnit(PageSize,
        [
            new PreparedRevision(1, 5, Filled(0x01)) { Role = PageRole.Data, Phase = 0 },
            new PreparedRevision(2, 11, Filled(0x11)) { Role = PageRole.Data, Phase = 1 },
            new PreparedRevision(3, 5, Filled(0x02)) { Previous = 1, Role = PageRole.Data, Phase = 2 },
        ]);
        NativeProgram repeated = NativeProgram.Compile(unit, ProgramPolicy.CrashOrderRepeat, file2.Incarnation, file2.Extent).Program!;
        NativeOutcome repOutcome = NativeProgramExecutor.Run(repeated, file2);
        Assert.False(repOutcome.Completed);
        PageEffectOutcome page5 = repeated.PageOutcomes().Single(o => o.PageNumber == 5);
        Assert.Equal(PageDisposition.Mixed, page5.Disposition);

        file2.Faults = null;
        NativeProgram repeatedOk = NativeProgram.Compile(unit, ProgramPolicy.CrashOrderRepeat, file2.Incarnation, file2.Extent).Program!;
        Assert.True(NativeProgramExecutor.Run(repeatedOk, file2).Completed);
        Assert.Equal(PageDisposition.HoldsRevision, repeatedOk.PageOutcomes().Single(o => o.PageNumber == 5).Disposition);
    }

    [Fact]
    public void SharedAllocatorRebase_ApplyToOverlay_rolls_back_global_map_edit_when_owner_map_edit_fails()
    {
        var file = new ControlledFile(PageSize);
        byte[] globalBytes = new byte[PageSize];
        globalBytes[0x0FCA] = 0xFF;
        byte[] ownerBytes = new byte[PageSize];
        ownerBytes[0x0FCA] = 0x00;
        file.Set(2, globalBytes);
        file.Set(3, ownerBytes);

        // Case 1: ownerMapPage (page 3) fails to load -> ApplyToOverlay must roll back globalMapPage (page 2).
        file.FailLoads = p => p == 3;
        var cache = new PageCache(file, file.Incarnation, PageSize, 8);
        using PrivateOverlay overlay = cache.CreateOverlay(LockerA);
        AllocationReservation res80 = SharedAllocatorRebase.CreateReservation(80);

        EditResult failed = SharedAllocatorRebase.ApplyToOverlay(overlay, globalMapPage: 2, ownerMapPage: 3, res80);
        Assert.False(failed.Succeeded);
        Assert.Equal(PinFailureKind.LoadFailed, failed.Failure);
        Assert.Equal(0, overlay.Depth);
        Assert.Null(overlay.PrivateImage(2));
        Assert.Null(overlay.PrivateImage(3));
        using (PagePin pin2 = overlay.Pin(2).Pin!)
        {
            Assert.Equal(0xFF, pin2.Bytes[0x0FCA]);
        }

        // Case 2: overlay already has an accepted edit on page 2, then a second ApplyToOverlay throws on invalid
        // ownerMapPage offset -> prior edit survives, failed bit clear is rolled back, and Depth is restored.
        file.FailLoads = _ => false;
        Assert.True(SharedAllocatorRebase.ApplyToOverlay(overlay, globalMapPage: 2, ownerMapPage: 3, res80).Succeeded);
        Assert.Equal(0, overlay.Depth);
        using (PagePin after80 = overlay.Pin(2).Pin!)
        {
            Assert.Equal(0xFE, after80.Bytes[0x0FCA]);
        }

        var badOwnerOffset = new AllocationReservation(
            PageNumber: 81,
            GlobalByteOffset: 0x0FCA,
            GlobalFreeBitMask: 0x02,
            OwnerByteOffset: PageSize + 16,
            OwnerOwnedBitMask: 0x02);
        Assert.Throws<ArgumentOutOfRangeException>(() => SharedAllocatorRebase.ApplyToOverlay(overlay, 2, 3, badOwnerOffset));
        Assert.Equal(0, overlay.Depth);
        using (PagePin afterBad = overlay.Pin(2).Pin!)
        {
            Assert.Equal(0xFE, afterBad.Bytes[0x0FCA]); // bit 0x02 was NOT leaked as cleared
        }

        // Case 3: nested caller scope stays balanced on both success and failure.
        overlay.BeginScope();
        Assert.Equal(1, overlay.Depth);
        AllocationReservation res81 = SharedAllocatorRebase.CreateReservation(81);
        Assert.True(SharedAllocatorRebase.ApplyToOverlay(overlay, 2, 3, res81).Succeeded);
        Assert.Equal(1, overlay.Depth);
        overlay.RollbackScope();
        Assert.Equal(0, overlay.Depth);
        using (PagePin restored = overlay.Pin(2).Pin!)
        {
            Assert.Equal(0xFE, restored.Bytes[0x0FCA]);
        }

        overlay.Dispose();
        Conservation.Settled(cache);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task WindowsNativeRangeAdapter_Dispose_waits_for_in_flight_Release_incremented_under_latch()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string dbPath = Path.Combine(_dir, "w76-adapter-barrier.accdb");
        File.WriteAllBytes(dbPath, new byte[PageSize * 2]);
        OpenResult open = WindowsFile.Open(dbPath, Admission.SharedReadWrite);
        Assert.True(open.Succeeded, $"WindowsFile.Open failed: {open.NativeError}");
        WindowsFile file = open.File!;

        var adapter = new WindowsNativeRangeAdapter(file, lockFile: (WindowsFile?)null, disposeHandlesOnDispose: true);
        var req = new NativeRangeRequest
        {
            RequestId = 1,
            Generation = 1,
            LogicalOwnerId = LockerA,
            FileSessionIncarnation = file.Incarnation,
            TargetHandleOwner = "default",
            ResourceNamespace = NativeResourceNamespace.DatabaseFile,
            Offset = 0x1000,
            Length = 1,
            SharedOrExclusive = NativeLockMode.Exclusive,
            WaitIntent = NativeWaitIntent.Immediate,
        };
        NativeRangeAcquireResult acq = adapter.Acquire(req);
        Assert.True(acq.Granted, acq.FailureDetail);
        NativeGrant grant = acq.Grant!;

        using var enteredUnlock = new ManualResetEventSlim(false);
        using var proceedUnlock = new ManualResetEventSlim(false);
        adapter.BeforeUnlockForTest = () =>
        {
            enteredUnlock.Set();
            Assert.True(proceedUnlock.Wait(TimeSpan.FromSeconds(10)), "Timed out waiting to proceed with UnlockFileEx.");
        };

        Task<NativeRangeReleaseResult> releaseTask = Task.Run(() => adapter.Release(grant));
        Assert.True(enteredUnlock.Wait(TimeSpan.FromSeconds(5)), "Release did not reach BeforeUnlockForTest.");

        // Start Dispose() while Release() has exited _latch and is about to run UnlockFileEx.
        // Because _inFlightReleases was incremented inside _latch, Dispose() MUST wait on the barrier and MUST NOT
        // close the underlying file handle before UnlockFileEx finishes.
        Task disposeTask = Task.Run(() => adapter.Dispose());
        await Task.Delay(50);
        Assert.False(disposeTask.IsCompleted);

        proceedUnlock.Set();
        NativeRangeReleaseResult relResult = await releaseTask.WaitAsync(TimeSpan.FromSeconds(5));
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(relResult.Succeeded, relResult.FailureDetail);
        Assert.Equal(NativeGrantReleaseState.Released, relResult.State);
        Assert.Equal(NativeGrantReleaseState.Released, grant.ReleaseState);
        Assert.Empty(adapter.ActiveGrants);
        Assert.True(file.IsClosing);
        Assert.Throws<IOException>(() => file.GetExtent());
    }

    private static byte[] Filled(byte value)
    {
        byte[] bytes = new byte[PageSize];
        bytes.AsSpan().Fill(value);
        return bytes;
    }
}
