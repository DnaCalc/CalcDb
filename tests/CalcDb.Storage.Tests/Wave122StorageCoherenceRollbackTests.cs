using System.Buffers.Binary;
using System.Runtime.Versioning;
using CalcDb.Storage.Windows;

namespace CalcDb.Storage.Tests;

/// <summary>
/// Wave 122 Track 2 (BUG-CRB-102 items 2–4 &amp; <see cref="PageCache.Prepare"/> spill edge):
/// <see cref="ExternalReadWindow.AcquireRole"/> &amp; <see cref="INativeRangeAdapter.Acquire"/> range coverage,
/// <see cref="ExternalAddressCodec.Decode"/> 4-way switch, <see cref="PageCache"/> <c>RetainBeforeImages</c> with
/// <c>KnownExtentPages == 0</c>, spilled-rollback <c>ImageSource.Native</c> restoration, and tight-frame spill-backed
/// <see cref="PageCache.Prepare"/> with <c>NeedsBase</c>.
/// </summary>
public sealed class Wave122StorageCoherenceRollbackTests : IDisposable
{
    private const int PageSize = 4096;
    private static readonly LockerId LockerA = new(1);
    private static readonly LockerId LockerB = new(2);
    private readonly string _dir;

    public Wave122StorageCoherenceRollbackTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "calcdb-w122-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // -------------------------------------------------------------------------
    // 1. ExternalReadWindow.AcquireRole & INativeRangeAdapter range coverage
    // -------------------------------------------------------------------------

    [Fact]
    public void ExternalReadWindow_and_PortableNativeRangeAdapter_require_range_coverage_before_borrowing()
    {
        var adapter = new PortableNativeRangeAdapter();
        var profile = new NativeSharingProfile
        {
            EngineAndFileContext = new("ACE16", "ACCDB", "PageMode"),
            ActiveOpenMode = NativeOpenMode.SharedReadWrite,
            ProfileGeneration = 1,
            RequestedPublicSetting = "Default",
            EffectiveObservedSetting = "PageMode",
            ResourceRecipes =
            [
                new NativeResourceRecipe
                {
                    Role = NativeIntentRole.ReadTopology,
                    CanonicalAliasGroup = "read-topology",
                    NativeHandleRole = NativeResourceNamespace.LockFile,
                    OrderRank = 1,
                    OffsetAndLengthRuleDescription = "Per-page 4B read slot",
                    OffsetAndLengthRule = t => (0x200000UL + (t.PageNumber * 4UL), 4UL),
                    Mode = NativeLockMode.Shared,
                    SupportingCaptureIds = ["r-q70-rlock3/read-path-index-relocate-coherence"],
                    QualifiedEnvironment = "Windows 11 x64 ACE 16.0",
                },
                new NativeResourceRecipe
                {
                    Role = NativeIntentRole.IndexStructure,
                    CanonicalAliasGroup = "read-topology",
                    NativeHandleRole = NativeResourceNamespace.LockFile,
                    OrderRank = 1,
                    OffsetAndLengthRuleDescription = "Sub-range inside page 1 slot",
                    OffsetAndLengthRule = t => (0x200000UL + (t.PageNumber * 4UL) + 1UL, 2UL),
                    Mode = NativeLockMode.Shared,
                    SupportingCaptureIds = ["r-q70-rlock3/read-path-index-relocate-coherence"],
                    QualifiedEnvironment = "Windows 11 x64 ACE 16.0",
                },
            ],
            CanonicalAliases = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["mapped-alias"] = "custom-group",
            },
            ReadWindowRecipe = new("READ-PATH", true, ["r-q70-rlock3/read-path-index-relocate-coherence"]),
            SourceRefreshRecipe = new("READ-REFRESH", true, ["r-q2-cat-txn-lock/read-refresh-fine-grid"]),
            IdentityRecipe = new("READ-ID", true, ["r-q-cat-txn-lock/read-id-delete-reinsert-late"]),
            EditAndUpdateRecipes = new("READ-ROLE", true, ["r-lock-3-4-txn/read-role-edit-existing-readers"]),
            StructuralAndAllocationRecipes = new("READ-PATH", true, ["r-q70-rlock3/read-path-index-relocate-coherence"]),
            PublicationAndRollbackRecipes = new("READ-LIFE", true, ["r-q70-rlock3/read-life-close-clone-rollback"]),
            FailureAndClosePolicy = new("READ-LIFE", true, ["r-q70-rlock3/read-life-close-clone-rollback"]),
        };

        using var window = new ExternalReadWindow(adapter, profile, LockerA, 1);

        // Acquire page 1 [0x200004, +4).
        var page1 = new ExternalResourceTarget(ExternalReferenceKind.TableDescriptor, 1, null, 1, NativeIntentRole.ReadTopology);
        Assert.True(window.AcquireRole(page1).Ok);
        Assert.Single(window.Grants);

        // Page 2 [0x200008, +4) shares CanonicalAliasGroup "read-topology" but is NOT covered -> must acquire a second grant!
        var page2 = new ExternalResourceTarget(ExternalReferenceKind.DataRootPage, 2, 0, 1, NativeIntentRole.ReadTopology);
        Assert.True(window.AcquireRole(page2).Ok);
        Assert.Equal(2, window.Grants.Count);
        Assert.Equal(2, adapter.ActiveGrants.Count);
        Assert.Equal(0x200008UL, window.Grants[1].ExactOffset);

        // Sub-range [0x200005, +2) inside page 1's [0x200004, +4) IS covered -> borrows without adding a grant!
        var subPage1 = new ExternalResourceTarget(ExternalReferenceKind.IndexPage, 1, null, 1, NativeIntentRole.IndexStructure);
        Assert.True(window.AcquireRole(subPage1).Ok);
        Assert.Equal(2, window.Grants.Count);
        Assert.Equal(2, adapter.ActiveGrants.Count);

        // Target with LogicalAlias mapped in CanonicalAliases uses the mapped canonical group ("custom-group"), not "read-topology".
        var mappedTarget = new ExternalResourceTarget(ExternalReferenceKind.DataRootPage, 1, 0, 1, NativeIntentRole.ReadTopology, LogicalAlias: "mapped-alias");
        Assert.True(window.AcquireRole(mappedTarget).Ok);
        Assert.Equal(3, window.Grants.Count);
        Assert.Equal("custom-group", window.Grants[2].CanonicalAliasGroup);

        // Partial overhang [0x200006, +4) is NOT fully covered by [0x200004, +4) -> must NOT borrow.
        NativeRangeAcquireResult overhang = adapter.Acquire(new NativeRangeRequest
        {
            RequestId = 99,
            Generation = 1,
            LogicalOwnerId = LockerB,
            FileSessionIncarnation = 1,
            ResourceNamespace = NativeResourceNamespace.LockFile,
            Offset = 0x200006UL,
            Length = 4UL,
            SharedOrExclusive = NativeLockMode.Shared,
        }, canonicalAliasGroup: "read-topology");
        Assert.True(overhang.Granted);
        Assert.False(overhang.BorrowedExisting);
        Assert.True(adapter.Release(overhang.Grant!, LockerB).Succeeded);

        Assert.True(window.SettleAll());
        Assert.Empty(adapter.ActiveGrants);
    }

    [WindowsOnlyFact]
    [SupportedOSPlatform("windows")]
    public void WindowsNativeRangeAdapter_borrows_only_when_covered_and_locks_disjoint_ranges_in_kernel()
    {
        string lockPath = Path.Combine(_dir, "coverage.laccdb");
        File.WriteAllBytes(lockPath, new byte[64]);

        using WindowsFile lfA = WindowsFile.Open(lockPath, Admission.SharedReadWrite).File!;
        using WindowsFile lfB = WindowsFile.Open(lockPath, Admission.SharedReadWrite).File!;
        using var adapter = new WindowsNativeRangeAdapter();
        adapter.RegisterHandle(NativeResourceNamespace.LockFile, lfA, "handle-a");
        adapter.RegisterHandle(NativeResourceNamespace.LockFile, lfB, "handle-b");

        static NativeRangeRequest Req(ulong id, LockerId owner, string handle, ulong off, ulong len, NativeLockMode mode) => new()
        {
            RequestId = id,
            Generation = 1,
            LogicalOwnerId = owner,
            FileSessionIncarnation = 1,
            TargetHandleOwner = handle,
            ResourceNamespace = NativeResourceNamespace.LockFile,
            Offset = off,
            Length = len,
            SharedOrExclusive = mode,
        };

        // Acquire Shared [0x40005400, +4) under alias group "read-gate".
        NativeRangeAcquireResult wide = adapter.Acquire(Req(1, LockerA, "handle-a", 0x40005400UL, 4UL, NativeLockMode.Shared), "read-gate");
        Assert.True(wide.Granted);
        Assert.False(wide.BorrowedExisting);

        // Covered sub-range [0x40005401, +2) borrows cleanly.
        NativeRangeAcquireResult covered = adapter.Acquire(Req(2, LockerB, "handle-a", 0x40005401UL, 2UL, NativeLockMode.Shared), "read-gate");
        Assert.True(covered.Granted);
        Assert.True(covered.BorrowedExisting);
        Assert.Same(wide.Grant, covered.Grant);

        // Uncovered disjoint range [0x40005410, +1) MUST acquire a real Windows kernel lock instead of borrowing.
        NativeRangeAcquireResult disjoint = adapter.Acquire(Req(3, LockerB, "handle-a", 0x40005410UL, 1UL, NativeLockMode.Shared), "read-gate");
        Assert.True(disjoint.Granted);
        Assert.False(disjoint.BorrowedExisting);
        Assert.NotSame(wide.Grant, disjoint.Grant);
        Assert.Equal(2, adapter.ActiveGrants.Count);

        // Prove the disjoint range is genuinely kernel-locked: handle-b Exclusive on 0x40005410 fails ERROR_LOCK_VIOLATION (33).
        NativeRangeAcquireResult rival = adapter.Acquire(Req(4, new LockerId(3), "handle-b", 0x40005410UL, 1UL, NativeLockMode.Exclusive));
        Assert.False(rival.Granted);
        Assert.Equal(33, rival.NativeError);

        Assert.True(adapter.Release(disjoint.Grant!, LockerB).Succeeded);
        Assert.True(adapter.Release(wide.Grant!, LockerB).Succeeded);
        Assert.True(adapter.Release(wide.Grant!, LockerA).Succeeded);
        Assert.Empty(adapter.ActiveGrants);
    }

    // -------------------------------------------------------------------------
    // 2. ExternalAddressCodec.Decode exhaustive 4-way switch
    // -------------------------------------------------------------------------

    [Fact]
    public void ExternalAddressCodec_Decode_handles_all_four_encodings_and_rejects_unknown_or_wrong_length()
    {
        byte[] four = [0x01, 0x02, 0x03, 0x04];

        Assert.Equal((0x00010203u, (byte)0x04), ExternalAddressCodec.Decode(four, ExternalAddressEncoding.IndexEntrySuffixPageThenSlot));
        Assert.Equal((0x00040302u, (byte)0x01), ExternalAddressCodec.Decode(four, ExternalAddressEncoding.OverflowOrLvRowLocatorSlotThenPage));
        Assert.Equal((BinaryPrimitives.ReadUInt32LittleEndian(four), (byte)0), ExternalAddressCodec.Decode(four, ExternalAddressEncoding.LittleEndianPageNumber32));
        Assert.Equal((BinaryPrimitives.ReadUInt32BigEndian(four), (byte)0), ExternalAddressCodec.Decode(four, ExternalAddressEncoding.BigEndianIndexChildPage32));

        Assert.Throws<ArgumentOutOfRangeException>(() => ExternalAddressCodec.Decode(four, (ExternalAddressEncoding)99));
        Assert.Throws<ArgumentException>(() => ExternalAddressCodec.Decode([0x01, 0x02, 0x03], ExternalAddressEncoding.LittleEndianPageNumber32));
        Assert.Throws<ArgumentException>(() => ExternalAddressCodec.Decode([0x01, 0x02, 0x03, 0x04, 0x05], ExternalAddressEncoding.BigEndianIndexChildPage32));
    }

    // -------------------------------------------------------------------------
    // 3. PageCache: RetainBeforeImages WholePage with KnownExtentPages == 0,
    //    spilled-rollback ImageSource.Native, and spill-backed Prepare NeedsBase
    // -------------------------------------------------------------------------

    [Fact]
    public void PageCache_RetainBeforeImages_WholePage_preserves_existing_page_when_KnownExtentPages_is_zero()
    {
        byte[] initial = new byte[PageSize * 4];
        initial.AsSpan(1 * PageSize, PageSize).Fill(0xA1);
        initial.AsSpan(2 * PageSize, PageSize).Fill(0xB2);

        using var mem = new MemoryDatabaseFile(initial, PageSize);
        var faultFile = new FailOnNthWriteFile(mem, failOnWrite: 2);
        var cache = new PageCache(new FilePageSource(faultFile, PageSize, 16, 16UL * PageSize), mem.Incarnation, PageSize, 8);
        Assert.Equal(0UL, cache.KnownExtentPages); // fresh cache: no allocations noted yet!

        using PrivateOverlay overlay = cache.CreateOverlay(LockerA);
        byte[] replacement1 = new byte[PageSize];
        replacement1.AsSpan().Fill(0x11);
        byte[] replacement2 = new byte[PageSize];
        replacement2.AsSpan().Fill(0x22);
        Assert.True(overlay.Edit(1, new WholePage(replacement1)).Succeeded);
        Assert.True(overlay.Edit(2, new WholePage(replacement2)).Succeeded);

        PublicationStart start = cache.BeginPublication(overlay, retainBeforeImages: true);
        Assert.True(start.Succeeded);
        using PublicationAttempt attempt = start.Attempt!;
        PublicationOutcome run = attempt.Run(faultFile, new PublicationOptions { RetainBeforeImages = true });
        Assert.False(run.Succeeded);
        Assert.Equal(PublicationStep.NeedsResolution, attempt.Step);

        // CompileLiveRollbackProgram MUST find the preserved before-image (never NoSource) and restore exact bytes.
        ProgramCompilation rbCompile = cache.CompileLiveRollbackProgram(attempt);
        Assert.True(rbCompile.Succeeded, rbCompile.Failure);

        faultFile.DisableFault();
        PublicationOutcome resolved = cache.ResolveLiveRollback(attempt, faultFile);
        Assert.True(resolved.Succeeded, resolved.Failure);
        Assert.Equal(PublicationStep.RolledBack, attempt.Step);

        byte[] after = mem.Snapshot();
        Assert.Equal((byte)0xA1, after[1 * PageSize]);
        Assert.Equal((byte)0xB2, after[2 * PageSize]);
        Assert.Empty(cache.CheckConservation().Violations);

        // Appending a brand-new WholePage beyond file extent with RetainBeforeImages must not fail Preserve.
        using PrivateOverlay appendOverlay = cache.CreateOverlay(LockerB);
        byte[] newPage = new byte[PageSize];
        newPage.AsSpan().Fill(0xCC);
        Assert.True(appendOverlay.Edit(4, new WholePage(newPage)).Succeeded);
        PublicationOutcome appendOk = cache.Publish(appendOverlay, mem, new PublicationOptions { RetainBeforeImages = true });
        Assert.True(appendOk.Succeeded, appendOk.Failure);
        Assert.Equal(5UL * PageSize, mem.GetExtent());
        Assert.Equal((byte)0xCC, mem.Snapshot()[4 * PageSize]);
        Assert.Empty(cache.CheckConservation().Violations);
    }

    [Fact]
    public void PageCache_spilled_rollback_restores_ImageSource_Native_and_releases_spill_on_Complete_Partial_and_SettleStopped()
    {
        byte[] initial = new byte[PageSize * 5];
        for (int p = 1; p <= 4; p++)
        {
            initial.AsSpan(p * PageSize, PageSize).Fill((byte)(0x40 + p));
        }

        using var mem = new MemoryDatabaseFile(initial, PageSize);
        using var spill = new PositionedSpillStore(new MemoryFile(), PageSize);
        // Fail write #2 (page 2) so page 1 is written, page 2 is Uncertain, and page 3 is Unchanged (SettleStopped restores page 3).
        var faultFile = new FailOnNthWriteFile(mem, failOnWrite: 2);
        var cache = new PageCache(new FilePageSource(faultFile, PageSize, 16, 16UL * PageSize), mem.Incarnation, PageSize, frameCount: 3, spill: spill);

        // Case 1: SettleStopped on untouched page 3 + CompleteLiveRollback on spilled pages 1 & 2.
        {
            using PrivateOverlay overlay = cache.CreateOverlay(LockerA);
            Assert.True(overlay.Edit(1, new BytePatch(0, [0x91])).Succeeded);
            Assert.True(overlay.Edit(2, new BytePatch(0, [0x92])).Succeeded);
            Assert.True(overlay.Edit(3, new BytePatch(0, [0x93])).Succeeded);

            PublicationStart start = cache.BeginPublication(overlay, retainBeforeImages: true);
            Assert.True(start.Succeeded);
            using PublicationAttempt attempt = start.Attempt!;
            Assert.True(attempt.PrepareToDetached(retainBeforeImages: true).Succeeded);

            ImageId old1 = cache.CurrentImage(1);
            ImageId old2 = cache.CurrentImage(2);
            ImageId old3 = cache.CurrentImage(3);
            if (!cache.IsSpilled(old1))
            {
                _ = cache.Spill(old1);
            }
            if (!cache.IsSpilled(old3))
            {
                _ = cache.Spill(old3);
            }
            Assert.True(cache.IsSpilled(old1));
            Assert.True(cache.IsSpilled(old3));

            // Write stops on page 2 -> page 1 written, page 2 Uncertain, page 3 Unchanged (SettleStopped restores page 3).
            PublicationOutcome writeFail = attempt.Write(faultFile, new PublicationOptions { RetainBeforeImages = true });
            Assert.False(writeFail.Succeeded);
            Assert.Equal(PublicationStep.NeedsResolution, attempt.Step);

            // Untouched page 3 must have its spill released and ImageSource.Native restored by SettleStopped.
            Assert.False(cache.IsSpilled(old3));

            // Complete live rollback reloads spilled old1/old2 into RAM and restores disk -> ImageSource.Native + spill released.
            faultFile.DisableFault();
            PublicationOutcome rb = cache.ResolveLiveRollback(attempt, faultFile);
            Assert.True(rb.Succeeded, rb.Failure);
            Assert.False(cache.IsSpilled(old1));
            Assert.False(cache.IsSpilled(old2));
            Assert.Equal(0, spill.LiveRecords);
            Assert.Equal(0, cache.CaptureRetentionAccounting().OwnedResidentFrames);
            // Pinning pages 1..3 fills all 3 frames with the restored images; RetainedFrames == 0 proves none were stranded ResidentOnly.
            using (cache.Pin(1).Pin!)
            using (cache.Pin(2).Pin!)
            using (cache.Pin(3).Pin!)
            {
                Assert.Equal(0, cache.Counters.RetainedFrames);
            }
            Assert.Empty(cache.CheckConservation().Violations);
        }

        // Case 2: RecordPartialRollbackFailure restores page 1's spilled before-image to ImageSource.Native while page 2 stays NeedsResolution.
        faultFile.ResetFailOnWrite(3); // allow pages 1 & 2 to write, fail on page 3 -> pages 1, 2, 3 need rollback
        {
            using PrivateOverlay overlay = cache.CreateOverlay(LockerA);
            Assert.True(overlay.Edit(1, new BytePatch(0, [0xA1])).Succeeded);
            Assert.True(overlay.Edit(2, new BytePatch(0, [0xA2])).Succeeded);
            Assert.True(overlay.Edit(3, new BytePatch(0, [0xA3])).Succeeded);

            PublicationStart start = cache.BeginPublication(overlay, retainBeforeImages: true);
            Assert.True(start.Succeeded);
            using PublicationAttempt attempt = start.Attempt!;
            Assert.True(attempt.PrepareToDetached(retainBeforeImages: true).Succeeded);

            ImageId old1 = cache.CurrentImage(1);
            ImageId old2 = cache.CurrentImage(2);
            if (!cache.IsSpilled(old1))
            {
                _ = cache.Spill(old1);
            }
            if (!cache.IsSpilled(old2))
            {
                _ = cache.Spill(old2);
            }

            PublicationOutcome writeFail = attempt.Write(faultFile, new PublicationOptions { RetainBeforeImages = true });
            Assert.False(writeFail.Succeeded);
            Assert.Equal(PublicationStep.NeedsResolution, attempt.Step);

            // Fail on the 2nd rollback write so page 1 rolls back cleanly while page 2 fails mid-rollback.
            faultFile.ResetFailOnWrite(2);
            PublicationOutcome partialRb = cache.ResolveLiveRollback(attempt, faultFile);
            Assert.False(partialRb.Succeeded);
            Assert.Equal(PublicationStep.NeedsResolution, attempt.Step);
            Assert.False(cache.IsSpilled(old1)); // page 1 restored to Native with spill released!
            Assert.Empty(cache.CheckConservation().Violations);

            // Finish rollback on retry.
            faultFile.DisableFault();
            PublicationOutcome finalRb = cache.ResolveLiveRollback(attempt, faultFile);
            Assert.True(finalRb.Succeeded, finalRb.Failure);
            Assert.False(cache.IsSpilled(old2));
            Assert.Equal(0, spill.LiveRecords);
            Assert.Equal(0, cache.CaptureRetentionAccounting().OwnedResidentFrames);
            using (cache.Pin(1).Pin!)
            using (cache.Pin(2).Pin!)
            using (cache.Pin(3).Pin!)
            {
                Assert.Equal(0, cache.Counters.RetainedFrames);
            }
            Assert.Empty(cache.CheckConservation().Violations);
        }
    }

    [Fact]
    public void PageCache_spill_backed_Prepare_NeedsBase_succeeds_under_single_free_frame_and_never_leaks_pins_on_failure()
    {
        byte[] initial = new byte[PageSize * 5];
        for (int p = 1; p <= 4; p++)
        {
            initial.AsSpan(p * PageSize, PageSize).Fill((byte)(0x70 + p));
        }

        // Part A: Only 1 free/reclaimable frame available during Publish (frameCount: 2 with an external reader pinning
        // frame 0 on page 4), spill store present, NeedsBase BytePatch on 2 pages, and RetainBeforeImages == true.
        // Previously Prepare held page.Input pinned across ReserveWithPressure and failed spuriously with NoFrame!
        using (var mem = new MemoryDatabaseFile(initial.ToArray(), PageSize))
        using (var spill = new PositionedSpillStore(new MemoryFile(), PageSize))
        {
            var cache = new PageCache(new FilePageSource(mem, PageSize, 8, 8UL * PageSize), mem.Incarnation, PageSize, frameCount: 2, spill: spill);

            using PrivateOverlay overlay = cache.CreateOverlay(LockerA);
            Assert.True(overlay.Edit(1, new BytePatch(16, [0xDE, 0xAD])).Succeeded);
            Assert.True(overlay.Edit(2, new BytePatch(32, [0xBE, 0xEF])).Succeeded);

            // Pin page 4 externally so only 1 working frame remains for the entire publication!
            using (PagePin readerHold = cache.Pin(4).Pin!)
            {
                PublicationOutcome ok = cache.Publish(overlay, mem, new PublicationOptions { RetainBeforeImages = true });
                Assert.True(ok.Succeeded, ok.Failure);
                Assert.Equal(1, cache.Counters.TotalPins); // only readerHold
            }

            byte[] snap = mem.Snapshot();
            // Untouched bytes MUST survive (no silent final.Clear() wipe!) and patched bytes MUST be written.
            Assert.Equal((byte)0x71, snap[1 * PageSize]);
            Assert.Equal((byte)0xDE, snap[1 * PageSize + 16]);
            Assert.Equal((byte)0xAD, snap[1 * PageSize + 17]);
            Assert.Equal((byte)0x71, snap[1 * PageSize + PageSize - 1]);
            Assert.Equal((byte)0x72, snap[2 * PageSize]);
            Assert.Equal((byte)0xBE, snap[2 * PageSize + 32]);
            Assert.Equal((byte)0xEF, snap[2 * PageSize + 33]);
            Assert.Equal(0, cache.Counters.TotalPins);
            Assert.Equal(0, spill.LiveRecords);
            Assert.Empty(cache.CheckConservation().Violations);
        }

        // Part B: FrameCount == 4 with 3 NeedsBase pages (needsBaseCount > FrameCount / 2, needed <= FrameCount).
        // Previously BeginPublication deferred Input pins and SelectAndReserve allocated FinalSlots, causing Prepare to
        // skip pinning page.Old and silently wipe untouched bytes with final.Clear()!
        using (var mem = new MemoryDatabaseFile(initial.ToArray(), PageSize))
        using (var spill = new PositionedSpillStore(new MemoryFile(), PageSize))
        {
            var cache = new PageCache(new FilePageSource(mem, PageSize, 8, 8UL * PageSize), mem.Incarnation, PageSize, frameCount: 4, spill: spill);

            using PrivateOverlay overlay = cache.CreateOverlay(LockerA);
            Assert.True(overlay.Edit(1, new BytePatch(0, [0x11])).Succeeded);
            Assert.True(overlay.Edit(2, new BytePatch(0, [0x22])).Succeeded);
            Assert.True(overlay.Edit(3, new BytePatch(0, [0x33])).Succeeded);

            PublicationOutcome ok = cache.Publish(overlay, mem);
            Assert.True(ok.Succeeded, ok.Failure);

            byte[] snap = mem.Snapshot();
            Assert.Equal((byte)0x11, snap[1 * PageSize]);
            Assert.Equal((byte)0x71, snap[1 * PageSize + 1]); // untouched byte preserved!
            Assert.Equal((byte)0x22, snap[2 * PageSize]);
            Assert.Equal((byte)0x72, snap[2 * PageSize + 1]);
            Assert.Equal((byte)0x33, snap[3 * PageSize]);
            Assert.Equal((byte)0x73, snap[3 * PageSize + 1]);
            Assert.Equal(0, cache.Counters.TotalPins);
            Assert.Empty(cache.CheckConservation().Violations);
        }

        // Part C: ReserveWithPressure failure during spill-backed Prepare leaves zero leaked pins and clean conservation.
        var spillDisk = new MemoryFile();
        using (var mem = new MemoryDatabaseFile(initial.ToArray(), PageSize))
        using (var spill = new PositionedSpillStore(spillDisk, PageSize))
        {
            var cache = new PageCache(new FilePageSource(mem, PageSize, 8, 8UL * PageSize), mem.Incarnation, PageSize, frameCount: 2, spill: spill);

            using PrivateOverlay overlay = cache.CreateOverlay(LockerA);
            Assert.True(overlay.Edit(1, new BytePatch(0, [0xAA])).Succeeded);
            Assert.True(overlay.Edit(2, new BytePatch(0, [0xBB])).Succeeded);

            using (PagePin readerHold = cache.Pin(4).Pin!)
            {
                PublicationStart start = cache.BeginPublication(overlay, retainBeforeImages: true);
                Assert.True(start.Succeeded);
                using PublicationAttempt attempt = start.Attempt!;
                Assert.True(attempt.ClaimAdmission().Succeeded);
                Assert.True(attempt.SelectAndReserve().Succeeded);

                // Fail spill writes right before Prepare so ReserveWithPressure fails after page 1's base is read & owned.
                spillDisk.Capacity = 0;
                PublicationOutcome prep = attempt.Prepare();
                Assert.False(prep.Succeeded);
                Assert.Equal(PublicationStep.Abandoned, attempt.Step);
                Assert.Equal(1, cache.Counters.TotalPins); // only readerHold remains pinned
            }
            Assert.Equal(0, cache.Counters.TotalPins);
            Assert.Empty(cache.CheckConservation().Violations);
        }
    }

    private sealed class FailOnNthWriteFile(MemoryDatabaseFile inner, int failOnWrite) : IPositionedFile
    {
        private int _writes;
        private int _failOnWrite = failOnWrite;

        public ulong Incarnation => inner.Incarnation;

        public FileIdentity Identity => inner.Identity;

        public void DisableFault() => _failOnWrite = int.MaxValue;

        public void ResetFailOnWrite(int n)
        {
            _writes = 0;
            _failOnWrite = n;
        }

        public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default) =>
            inner.ReadAt(offset, buffer, cancellation);

        public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default)
        {
            int n = Interlocked.Increment(ref _writes);
            if (n == _failOnWrite)
            {
                return new TransferReceipt
                {
                    FileIncarnation = Incarnation,
                    RequestId = (ulong)n,
                    RequestGeneration = 1,
                    Attempted = new ByteRange(offset, offset + (ulong)buffer.Length),
                    Status = TransferStatus.Failed,
                    BackendReportedCount = 0,
                    ProvenPrefixBytes = 0,
                    PossibleEffect = new ByteRange(offset, offset + (ulong)buffer.Length),
                    NativeError = 112,
                };
            }
            return inner.WriteAt(offset, buffer, cancellation);
        }

        public FileOperationResult Flush() => inner.Flush();

        public ulong GetExtent() => inner.GetExtent();

        public FileOperationResult SetExtent(ulong extent) => inner.SetExtent(extent);

        public void Dispose()
        {
        }
    }
}
