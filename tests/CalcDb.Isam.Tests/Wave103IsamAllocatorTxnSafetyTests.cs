using System.Buffers.Binary;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Regression tests for Wave 103 Track 1:
/// <list type="bullet">
/// <item><c>BUG-CRB-018</c> (<c>II-03 §3</c>, <c>II-09 §§21, 23–24</c>, <c>T-LOCK-35</c>, <c>T-LOCK-42..45</c>):
/// <see cref="PageAllocator"/> Page-1 rebase-checked promotion/expansion,
/// <see cref="SharedWriteCoordinator"/> new overlay page + auxiliary delta preservation + typed failure returns, and
/// <see cref="ExternalInputCapture"/> / <see cref="IsamExternalReferenceValidator"/> multi-hop TableDef &amp; Index B-tree cycle rejection.</item>
/// <item><c>BUG-CRB-034</c> (<c>II-07 §14</c>, <c>II-09 §25</c>, <c>II-14 §13</c>, <c>W-05</c>, <c>W-L1</c>, <c>R-TXN-1</c>, <c>R-FMT-2</c>, <c>R-ENC-1</c>):
/// <see cref="TransactionCoordinator"/> depth-0 baseline rollback metadata preservation,
/// <see cref="MutationError.Scode"/> / <see cref="MutationError.Describe"/>,
/// <see cref="AssignmentConversion"/> SAFEARRAY <c>cElements &gt; int.MaxValue</c> guard, and
/// <see cref="EncryptedDatabaseFile.ReadAt"/> symmetric page/partial-offset decoding.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave103IsamAllocatorTxnSafetyTests
{
    private const int PageSize = 4096;
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly LockerId LockerA = new(101);
    private static readonly LockerId LockerB = new(102);

    private sealed class ImmediateScheduler : ILockScheduler
    {
        public void Wait(LockerId waiter, LockConflict conflict, TimeSpan delay) { }
    }

    private sealed class DirectPublisher(IPositionedFile file, bool exclusive = true) : IPublicationTarget
    {
        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return file;
        }

        public bool IsExclusiveSession(PageCache cache) => exclusive;
    }

    // -------------------------------------------------------------------------
    // Item 1: PageAllocator Page-1 rebase-checked promotion & bitmap-block expansion (BUG-CRB-018)
    // -------------------------------------------------------------------------

    [Fact]
    public void PageAllocator_inline_promotion_emits_rebase_checked_page1_delta_and_conflicts_on_concurrent_commit()
    {
        // Build a 16-page database where Page 1 has an inline global-free map covering pages 0..15 with only 1 free bit
        // (page 15) remaining — Locker A skips/exhausts it via promotion, while Locker B commits a BitDelta on Page 1.
        byte[] image = BuildBaseDatabaseImage(pageCount: 16);
        byte[] inlineDecl = new byte[D.Map.InlineBitmapOffset + 2]; // 16 bits covering pages 0..15
        D.Map.Type.Write(inlineDecl, 0);
        D.Map.InlineBase.Write(inlineDecl, 0);
        // Mark pages 0..15 all allocated (0x00) except leave one spare byte in page 1 or mark bit 15 = 0 so Locker A promotes,
        // and let Locker B toggle an inline bit on page 1 concurrently before Locker A publishes.
        inlineDecl[D.Map.InlineBitmapOffset] = 0x00;
        inlineDecl[D.Map.InlineBitmapOffset + 1] = 0x00; // all 16 inline pages allocated -> next TryAllocate promotes!
        WriteMinimalDataPage(image.AsSpan(1 * PageSize, PageSize), owner: 0, inlineDecl);

        using var file = new MemoryDatabaseFile(image, PageSize);
        var cache = new PageCache(new FilePageSource(file, PageSize, 16, (ulong)image.Length), file.Incarnation, PageSize, 32);

        // Locker A plans inline->reference promotion over committed Page 1.
        using PrivateOverlay overlayA = cache.CreateOverlay(LockerA);
        var allocatorA = new PageAllocator(cache, D, extentPages: 16);
        var editsA = new List<PageEdit>();
        Assert.True(allocatorA.TryAllocate(overlayA, editsA, out uint promotedPage, out string? allocErr), allocErr);
        Assert.True(allocatorA.PromotedOrExtendedGlobalMap);
        Assert.Equal(16u, promotedPage);

        PageEdit page1Edit = Assert.Single(editsA, e => e.Page == D.Map.GlobalMapPage);
        Assert.False(page1Edit.Delta.ReplacesPage);
        Assert.False(page1Edit.Delta.Footprint.IsNone);

        foreach (PageEdit e in editsA)
        {
            Assert.True(overlayA.Edit(e.Page, e.Delta).Succeeded);
        }

        // Concurrently, Locker B commits a BitDelta on Page 1 (e.g. freeing page 14 in the inline map).
        Assert.True(MapPages.TryInlineBit(image.AsSpan(1 * PageSize, PageSize), D.Map.GlobalFreeSlot, 14, D, out int bit14Off, out byte bit14Mask, out string? bitErr), bitErr);
        using (PrivateOverlay overlayB = cache.CreateOverlay(LockerB))
        {
            Assert.True(overlayB.Edit(D.Map.GlobalMapPage, new BitDelta(bit14Off, Set: bit14Mask, Clear: 0)).Succeeded);
            PublicationOutcome bOutcome = cache.Publish(overlayB, file);
            Assert.True(bOutcome.Succeeded, bOutcome.Failure);
        }

        // Locker A's promotion publish MUST fail with RebaseConflict on Page 1 rather than overwriting Locker B's committed bit!
        PublicationOutcome aOutcome = cache.Publish(overlayA, file);
        Assert.False(aOutcome.Succeeded);
        Assert.NotNull(aOutcome.Conflict);
        Assert.Equal(D.Map.GlobalMapPage, aOutcome.Conflict!.Value.Page);

        // Locker B's freed bit on Page 1 remains intact on disk.
        byte[] page1After = file.Snapshot().AsSpan(1 * PageSize, PageSize).ToArray();
        Assert.Equal(bit14Mask, (byte)(page1After[bit14Off] & bit14Mask));

        // Replanning cleanly over fresh committed Page 1 (with no concurrent commit) succeeds.
        using PrivateOverlay overlayClean = cache.CreateOverlay(new LockerId(103));
        var allocatorClean = new PageAllocator(cache, D, extentPages: 16);
        var cleanEdits = new List<PageEdit>();
        // Allocate page 14 (the bit B just freed), then promote on the next allocation.
        Assert.True(allocatorClean.TryAllocate(overlayClean, cleanEdits, out uint p14, out string? e1), e1);
        Assert.Equal(14u, p14);
        foreach (PageEdit e in cleanEdits)
        {
            Assert.True(overlayClean.Edit(e.Page, e.Delta).Succeeded);
        }
        cleanEdits.Clear();
        Assert.True(allocatorClean.TryAllocate(overlayClean, cleanEdits, out uint p16, out string? e2), e2);
        Assert.Equal(16u, p16);
        foreach (PageEdit e in cleanEdits)
        {
            Assert.True(overlayClean.Edit(e.Page, e.Delta).Succeeded);
        }
        PublicationOutcome cleanPub = cache.Publish(overlayClean, file);
        Assert.True(cleanPub.Succeeded, cleanPub.Failure);
    }

    [Fact]
    public void PageAllocator_new_bitmap_block_emits_rebase_checked_page1_delta_and_conflicts_on_concurrent_commit()
    {
        // Build a reference-form Page 1 whose single block-0 bitmap page (page 2) is completely full (all 0x00),
        // so TryAllocate must extend Page 1 with a new bitmap block via TryAllocateNewBitmapBlock.
        MapRules m = D.Map;
        int perBitmap = (PageSize - m.BitmapPageBodyOffset) * 8;
        int initialPages = perBitmap; // exactly block 0 full
        byte[] image = BuildBaseDatabaseImage(pageCount: 4);

        // Page 2: 0x05 bitmap page with all bits 0 (allocated).
        image[2 * PageSize] = 0x05;
        image[2 * PageSize + 1] = 0x01;

        // Page 1: reference declaration pointing block 0 -> page 2, block 1 -> 0.
        byte[] refDecl = new byte[m.ReferencePointersOffset + (17 * m.ReferencePointerBytes)];
        m.Type.Write(refDecl, 1);
        BinaryPrimitives.WriteUInt32LittleEndian(refDecl.AsSpan(m.ReferencePointersOffset, 4), 2u);
        WriteMinimalDataPage(image.AsSpan(1 * PageSize, PageSize), owner: 0, refDecl);

        using var file = new MemoryDatabaseFile(image, PageSize);
        var cache = new PageCache(new FilePageSource(file, PageSize, 4, (ulong)image.Length), file.Incarnation, PageSize, 32);

        using PrivateOverlay overlayA = cache.CreateOverlay(LockerA);
        var allocatorA = new PageAllocator(cache, D, extentPages: (ulong)initialPages);
        var editsA = new List<PageEdit>();
        Assert.True(allocatorA.TryAllocate(overlayA, editsA, out uint allocatedPage, out string? err), err);
        Assert.True(allocatorA.PromotedOrExtendedGlobalMap);
        Assert.Equal((uint)perBitmap, allocatedPage);

        PageEdit page1Edit = Assert.Single(editsA, e => e.Page == m.GlobalMapPage);
        Assert.False(page1Edit.Delta.ReplacesPage);
        Assert.False(page1Edit.Delta.Footprint.IsNone);

        foreach (PageEdit e in editsA)
        {
            Assert.True(overlayA.Edit(e.Page, e.Delta).Succeeded);
        }

        // Concurrently, Locker B commits a change on Page 1 (e.g., updating a slot/pointer byte on Page 1).
        using (PrivateOverlay overlayB = cache.CreateOverlay(LockerB))
        {
            Assert.True(overlayB.Edit(m.GlobalMapPage, new BytePatch(32, [0x5A])).Succeeded);
            Assert.True(cache.Publish(overlayB, file).Succeeded);
        }

        // Locker A's bitmap-block expansion MUST hit RebaseConflict on Page 1 instead of silently overwriting Locker B's commit!
        PublicationOutcome aOutcome = cache.Publish(overlayA, file);
        Assert.False(aOutcome.Succeeded);
        Assert.NotNull(aOutcome.Conflict);
        Assert.Equal(m.GlobalMapPage, aOutcome.Conflict!.Value.Page);
        Assert.Equal((byte)0x5A, file.Snapshot()[1 * PageSize + 32]);
    }

    // -------------------------------------------------------------------------
    // Item 2: SharedWriteCoordinator new overlay page, auxiliary delta preservation & typed failures (BUG-CRB-018)
    // -------------------------------------------------------------------------

    [Fact]
    public void SharedWriteCoordinator_handles_newly_allocated_overlay_page_and_auxiliary_deltas_without_throwing()
    {
        byte[] image = BuildBaseDatabaseImage(pageCount: 4);
        // Existing pages 1, 2, 3 are valid committed pages; page 4 does NOT exist on disk yet.
        image.AsSpan(1 * PageSize, PageSize).Fill(0x11);
        image.AsSpan(2 * PageSize, PageSize).Fill(0x22);
        image.AsSpan(3 * PageSize, PageSize).Fill(0x33);

        using var file = new MemoryDatabaseFile(image, PageSize);
        var cache = new PageCache(new FilePageSource(file, PageSize, 4, (ulong)image.Length), file.Incarnation, PageSize, 16);
        cache.NoteExtent(4);

        var localLocks = new LocalLockManager();
        var gate = new ExternalPublicationGate();
        var budget = new LockBudgetPolicy();
        var receipts = new AcceptedSemanticReceipts();

        using PrivateOverlay overlayA = cache.CreateOverlay(LockerA);
        // 1. Primary data page 1 (covered by AcceptedDeltas).
        var patchPage1 = new BytePatch(64, [0xA1, 0xA2, 0xA3, 0xA4]);
        Assert.True(overlayA.Edit(1, patchPage1).Succeeded);

        // 2. Existing auxiliary page 2 (in overlay ONLY — no duplicate AcceptedMutationDelta!).
        var patchAuxPage2 = new BytePatch(100, [0xB1, 0xB2]);
        Assert.True(overlayA.Edit(2, patchAuxPage2).Succeeded);

        // 3. Brand-new overlay page 4 past committed EOF (4 >= KnownExtentPages == 4).
        byte[] newPage4 = new byte[PageSize];
        newPage4.AsSpan().Fill(0x44);
        newPage4[0] = 0x05;
        Assert.True(overlayA.Edit(4, new WholePage(newPage4)).Succeeded);
        Assert.True(overlayA.Edit(4, new BytePatch(16, [0xDE, 0xAD])).Succeeded);

        // Sibling Locker B commits a disjoint change on auxiliary page 2 at offset 200 BEFORE Locker A prepares!
        using (PrivateOverlay overlayB = cache.CreateOverlay(LockerB))
        {
            Assert.True(overlayB.Edit(2, new BytePatch(200, [0xC1, 0xC2])).Succeeded);
            Assert.True(cache.Publish(overlayB, file).Succeeded);
        }

        PrepareProgramResult prep = SharedWriteCoordinator.PreparePublicationProgram(new SharedWritePreparationRequest
        {
            AttemptSerial = 1001,
            LockerId = LockerA,
            OwnerIncarnation = 1,
            Cache = cache,
            Overlay = overlayA,
            Format = D,
            Mode = SharedWriteMode.Local,
            LocalLocks = localLocks,
            PublicationGate = gate,
            LockBudget = budget,
            Scheduler = new ImmediateScheduler(),
            Receipts = receipts,
            AcceptedDeltas =
            [
                new AcceptedMutationDelta
                {
                    RowRoot = new RowId(1, 0),
                    DataPage = 1,
                    PageDeltas = [patchPage1],
                },
            ],
        });

        Assert.Equal(PrepareProgramStatus.Prepared, prep.Status);
        using (PreparedParticipantProgram prepared = prep.Prepared!)
        {
            // Page 1 has primary delta.
            Assert.Equal([0xA1, 0xA2, 0xA3, 0xA4], prepared.RebasedPageImages[1].AsSpan(64, 4).ToArray());

            // Auxiliary page 2 preserves BOTH Locker A's overlay delta at 100 AND Locker B's committed bytes at 200!
            Assert.Equal([0xB1, 0xB2], prepared.RebasedPageImages[2].AsSpan(100, 2).ToArray());
            Assert.Equal([0xC1, 0xC2], prepared.RebasedPageImages[2].AsSpan(200, 2).ToArray());

            // Newly allocated page 4 was materialized from overlay deltas without pinning past EOF!
            Assert.Equal((byte)0x05, prepared.RebasedPageImages[4][0]);
            Assert.Equal([0xDE, 0xAD], prepared.RebasedPageImages[4].AsSpan(16, 2).ToArray());
            Assert.Equal((byte)0x44, prepared.RebasedPageImages[4][100]);
            Assert.Equal(5UL * PageSize, prepared.FileExtent);
        }
        Assert.False(gate.IsHeld);

        // Now sibling Locker B commits OVERLAPPING bytes at offset 100 on auxiliary page 2 -> typed WriteConflict (3197)!
        using (PrivateOverlay overlayB2 = cache.CreateOverlay(LockerB))
        {
            Assert.True(overlayB2.Edit(2, new BytePatch(100, [0xEE, 0xFF])).Succeeded);
            Assert.True(cache.Publish(overlayB2, file).Succeeded);
        }

        PrepareProgramResult conflictPrep = SharedWriteCoordinator.PreparePublicationProgram(new SharedWritePreparationRequest
        {
            AttemptSerial = 1002,
            LockerId = LockerA,
            OwnerIncarnation = 1,
            Cache = cache,
            Overlay = overlayA,
            Format = D,
            Mode = SharedWriteMode.Local,
            LocalLocks = localLocks,
            PublicationGate = gate,
            LockBudget = budget,
            Scheduler = new ImmediateScheduler(),
            Receipts = receipts,
            AcceptedDeltas =
            [
                new AcceptedMutationDelta
                {
                    RowRoot = new RowId(1, 0),
                    DataPage = 1,
                    PageDeltas = [patchPage1],
                },
            ],
        });
        Assert.Equal(PrepareProgramStatus.Failure, conflictPrep.Status);
        Assert.Equal(MutationError.WriteConflict, conflictPrep.Error?.Number);
        Assert.False(gate.IsHeld);

        // Missing committed page (page 99 past EOF and NOT in overlay) returns typed Failure instead of throwing!
        using PrivateOverlay emptyOverlay = cache.CreateOverlay(new LockerId(104));
        PrepareProgramResult missingPrep = SharedWriteCoordinator.PreparePublicationProgram(new SharedWritePreparationRequest
        {
            AttemptSerial = 1003,
            LockerId = new LockerId(104),
            OwnerIncarnation = 1,
            Cache = cache,
            Overlay = emptyOverlay,
            Format = D,
            Mode = SharedWriteMode.Local,
            LocalLocks = localLocks,
            PublicationGate = gate,
            LockBudget = budget,
            Scheduler = new ImmediateScheduler(),
            Receipts = receipts,
            AcceptedDeltas =
            [
                new AcceptedMutationDelta
                {
                    RowRoot = new RowId(99, 0),
                    DataPage = 99,
                    PageDeltas = [new BytePatch(16, [1, 2])],
                },
            ],
        });
        Assert.Equal(PrepareProgramStatus.Failure, missingPrep.Status);
        Assert.Equal(MutationOpen.Publication, missingPrep.OpenReason);
        Assert.Contains("99", missingPrep.FailureDetail, StringComparison.Ordinal);
        Assert.False(gate.IsHeld);
    }

    // -------------------------------------------------------------------------
    // Item 3: ExternalInputCapture & IsamExternalReferenceValidator multi-hop cycle rejection (BUG-CRB-018)
    // -------------------------------------------------------------------------

    [Fact]
    public void ExternalInputCapture_rejects_multi_hop_tabledef_continuation_cycles()
    {
        // TableDef chain: page 1 -> page 2 -> page 3 -> page 1 (3-hop cycle).
        const int pageCount = 5;
        byte[] image = BuildBaseDatabaseImage(pageCount);
        WriteTableDefPage(image.AsSpan(1 * PageSize, PageSize), nextPage: 2);
        WriteTableDefPage(image.AsSpan(2 * PageSize, PageSize), nextPage: 3);
        WriteTableDefPage(image.AsSpan(3 * PageSize, PageSize), nextPage: 1);

        using var file = new MemoryDatabaseFile(image, PageSize);
        var cache = new PageCache(new FilePageSource(file, PageSize, pageCount, (ulong)image.Length), file.Incarnation, PageSize, 16);
        var adapter = new PortableNativeRangeAdapter();
        NativeSharingProfile profile = QualifiedExternalReadProfile();
        var validator = new IsamExternalReferenceValidator(D, expectedTableDefPage: 1, maximumPageCount: pageCount);

        ExternalCaptureResult res = ExternalInputCapture.CaptureNativeInput(
            new ExternalCaptureRequest(
                LockerA,
                1,
                TableDefPage: 1,
                OwnedMapPage: 4,
                IndexRootPages: [],
                InitialTargets: [new(ExternalReferenceKind.TableDescriptor, 1, null, 1, NativeIntentRole.ReadTopology)],
                MaximumPageNumber: pageCount - 1,
                FileExtentBytes: (ulong)image.Length),
            cache,
            profile,
            adapter,
            validator,
            new ExternalCaptureBudget(16, 16L * PageSize, 64));

        Assert.Equal(ExternalCaptureOutcomeKind.FailedBeforeEffect, res.Kind);
        Assert.Null(res.OwnedInput);
        Assert.Contains("cycle", res.FailureReason, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(adapter.ActiveGrants);
    }

    [Fact]
    public void ExternalInputCapture_rejects_index_self_cycle_multihop_cycle_and_diamond_while_admitting_valid_btree()
    {
        const uint tdefPage = 1;
        const uint rootIdx = 2;
        const uint childA = 3;
        const uint childB = 4;
        const uint sharedLeaf = 5;
        const uint dataPage = 6;
        const int pageCount = 7;

        byte[] baseImage = BuildBaseDatabaseImage(pageCount);
        WriteTableDefPage(baseImage.AsSpan((int)tdefPage * PageSize, PageSize), nextPage: 0);
        // Data page 6 holds two live rows (slot 0 and slot 1) owned by tdefPage.
        WriteMinimalDataPage(
            baseImage.AsSpan((int)dataPage * PageSize, PageSize),
            tdefPage,
            [0x01, 0x00, 10, 0, 0, 0],
            [0x01, 0x00, 20, 0, 0, 0]);

        // Case 1: Valid 2-level B-tree: interior root 2 -> leaf 3 (row 6:0) & tail leaf 4 (row 6:1) both referencing data page 6.
        {
            byte[] validImg = baseImage.ToArray();
            WriteInteriorIndexPage(validImg.AsSpan((int)rootIdx * PageSize, PageSize), tdefPage, [(10, childA)], tailChild: childB);
            WriteLeafIndexPage(validImg.AsSpan((int)childA * PageSize, PageSize), tdefPage, [(10, dataPage, 0)]);
            WriteLeafIndexPage(validImg.AsSpan((int)childB * PageSize, PageSize), tdefPage, [(20, dataPage, 1)]);

            ExternalCaptureResult ok = RunIndexCapture(validImg, tdefPage, rootIdx, pageCount);
            Assert.Equal(ExternalCaptureOutcomeKind.Captured, ok.Kind);
            Assert.NotNull(ok.OwnedInput);
            Assert.True(ok.OwnedInput!.OwnedPages.ContainsKey(rootIdx));
            Assert.True(ok.OwnedInput.OwnedPages.ContainsKey(childA));
            Assert.True(ok.OwnedInput.OwnedPages.ContainsKey(childB));
            Assert.True(ok.OwnedInput.OwnedPages.ContainsKey(dataPage));
        }

        // Case 2: 1-hop self-cycle on interior index page (root 2 -> child 2).
        {
            byte[] selfCycleImg = baseImage.ToArray();
            WriteInteriorIndexPage(selfCycleImg.AsSpan((int)rootIdx * PageSize, PageSize), tdefPage, [(10, rootIdx)], tailChild: childB);
            WriteLeafIndexPage(selfCycleImg.AsSpan((int)childB * PageSize, PageSize), tdefPage, [(20, dataPage, 1)]);

            ExternalCaptureResult res = RunIndexCapture(selfCycleImg, tdefPage, rootIdx, pageCount);
            Assert.Equal(ExternalCaptureOutcomeKind.FailedBeforeEffect, res.Kind);
            Assert.Null(res.OwnedInput);
            Assert.Contains("cycle", res.FailureReason, StringComparison.OrdinalIgnoreCase);
        }

        // Case 3: Multi-hop cycle in B-tree (root 2 -> interior 3 -> root 2).
        {
            byte[] multiCycleImg = baseImage.ToArray();
            WriteInteriorIndexPage(multiCycleImg.AsSpan((int)rootIdx * PageSize, PageSize), tdefPage, [(10, childA)], tailChild: childB);
            WriteInteriorIndexPage(multiCycleImg.AsSpan((int)childA * PageSize, PageSize), tdefPage, [(5, rootIdx)], tailChild: sharedLeaf);
            WriteLeafIndexPage(multiCycleImg.AsSpan((int)childB * PageSize, PageSize), tdefPage, [(20, dataPage, 1)]);
            WriteLeafIndexPage(multiCycleImg.AsSpan((int)sharedLeaf * PageSize, PageSize), tdefPage, [(10, dataPage, 0)]);

            ExternalCaptureResult res = RunIndexCapture(multiCycleImg, tdefPage, rootIdx, pageCount);
            Assert.Equal(ExternalCaptureOutcomeKind.FailedBeforeEffect, res.Kind);
            Assert.Null(res.OwnedInput);
            Assert.Contains("cycle", res.FailureReason, StringComparison.OrdinalIgnoreCase);
        }

        // Case 4: Diamond / shared child in B-tree (root 2 -> 3 & 4; both 3 and 4 point to leaf 5).
        {
            byte[] diamondImg = baseImage.ToArray();
            WriteInteriorIndexPage(diamondImg.AsSpan((int)rootIdx * PageSize, PageSize), tdefPage, [(10, childA)], tailChild: childB);
            WriteInteriorIndexPage(diamondImg.AsSpan((int)childA * PageSize, PageSize), tdefPage, [], tailChild: sharedLeaf);
            WriteInteriorIndexPage(diamondImg.AsSpan((int)childB * PageSize, PageSize), tdefPage, [], tailChild: sharedLeaf);
            WriteLeafIndexPage(diamondImg.AsSpan((int)sharedLeaf * PageSize, PageSize), tdefPage, [(10, dataPage, 0)]);

            ExternalCaptureResult res = RunIndexCapture(diamondImg, tdefPage, rootIdx, pageCount);
            Assert.Equal(ExternalCaptureOutcomeKind.FailedBeforeEffect, res.Kind);
            Assert.Null(res.OwnedInput);
            Assert.Contains("cycle", res.FailureReason, StringComparison.OrdinalIgnoreCase);
        }
    }

    // -------------------------------------------------------------------------
    // Item 4: TransactionCoordinator baseline rollback metadata preservation (BUG-CRB-034)
    // -------------------------------------------------------------------------

    [Fact]
    public void TransactionCoordinator_baseline_rollback_preserves_depth0_roles_and_lazy_bursts()
    {
        byte[] image = BuildAccdbHeaderImage(pageCount: 6);
        WriteTableDefPage(image.AsSpan(2 * PageSize, PageSize), nextPage: 0);
        // Set initial AutoNumber counter on TableDef page 2 to 5.
        D.TableDef.AutoNumber.Write(image.AsSpan(2 * PageSize, PageSize), 5);
        image.AsSpan(3 * PageSize, PageSize).Fill(0x33);

        using var file = new MemoryDatabaseFile(image, PageSize);
        var cache = new PageCache(new FilePageSource(file, PageSize, 6, (ulong)image.Length), file.Incarnation, PageSize, 16);
        TimeSpan now = TimeSpan.FromSeconds(10);
        var publishedAutoNumbers = new List<(uint Page, uint Value)>();
        using var ws = new TransactionCoordinator(LockerA)
        {
            Publisher = new DirectPublisher(file, exclusive: true),
            Clock = () => now,
            AutoNumberPublished = (_, pg, val) => publishedAutoNumbers.Add((pg, val)),
        };

        // 1. Establish a depth-0 lazy burst at t = 10.0s (increments page-0 commit counter once: 0 -> 1).
        (MutationOpen lazyOpen1, string? lazyErr1) = ws.PublishNonTransactional(
            cache,
            [new PageEdit(3, new BytePatch(16, [0x11]), PageRole.Data)],
            [new LockResource(3, LockPurpose.DataPage)],
            CommitMode.LazyBurst,
            MutationErrorSource.Recordset,
            out MutationError? lazyMut1);
        Assert.Equal(MutationOpen.None, lazyOpen1);
        Assert.Null(lazyErr1);
        Assert.Null(lazyMut1);
        ulong counterAfterFirstLazy = ReadExclusiveCommitCounter(cache);
        Assert.Equal(1UL, counterAfterFirstLazy);

        // 2. Open a depth-0 statement and record a depth-0 Catalog side-effect on TableDef page 2 (AutoNumber -> 6).
        using (StatementScope stmt = ws.BeginStatement())
        {
            (MutationOpen seOpen, string? seErr) = ws.RecordStatementSideEffect(
                cache,
                [new PageEdit(2, new TableDefCountsDelta(0, autoNumberFloor: 6, [], D), PageRole.Catalog)],
                [new LockResource(2, LockPurpose.TableDef)],
                MutationErrorSource.Database,
                out MutationError? seMut,
                targetHasAutoNumber: true);
            Assert.Equal(MutationOpen.None, seOpen);
            Assert.Null(seErr);
            Assert.Null(seMut);

            // 3. BeginTrans (0 -> 1) over the surviving depth-0 participant, add an inner side-effect role on page 3, then Rollback (1 -> 0).
            Assert.Null(ws.BeginTrans());
            (MutationOpen innerOpen, string? innerErr) = ws.RecordStatementSideEffect(
                cache,
                [new PageEdit(3, new BytePatch(20, [0x99]), PageRole.Map)],
                [new LockResource(3, LockPurpose.Map)],
                MutationErrorSource.Database,
                out MutationError? innerMut);
            Assert.Equal(MutationOpen.None, innerOpen);
            Assert.Null(innerErr);
            Assert.Null(innerMut);

            ResolutionOutcome rb = ws.Rollback();
            Assert.True(rb.Succeeded, rb.Detail);
            Assert.Equal(0, ws.Depth);

            // 4. Advance clock by 100ms (still inside the 500ms same-burst window!) and issue a non-transactional lazy write.
            // Because depth-0 _lazyBursts was restored on 1 -> 0 Rollback, page-0 commit counter MUST NOT increment again!
            now += TimeSpan.FromMilliseconds(100);
            (MutationOpen lazyOpen2, string? lazyErr2) = ws.PublishNonTransactional(
                cache,
                [new PageEdit(4, new BytePatch(16, [0x22]), PageRole.Data)],
                [new LockResource(4, LockPurpose.DataPage)],
                CommitMode.LazyBurst,
                MutationErrorSource.Recordset,
                out MutationError? lazyMut2,
                allowBesideParticipants: true,
                useTransientOverlay: true);
            Assert.Equal(MutationOpen.None, lazyOpen2);
            Assert.Null(lazyErr2);
            Assert.Null(lazyMut2);
            Assert.Equal(counterAfterFirstLazy, ReadExclusiveCommitCounter(cache));

            // 5. Complete the depth-0 statement: the surviving depth-0 Catalog side-effect on TableDef page 2 must publish
            // with PageRole.Catalog intact (triggering AutoNumberPublished callback for page 2, value 6) and without page 3!
            ResolutionOutcome endOutcome = stmt.Complete();
            Assert.True(endOutcome.Succeeded, endOutcome.Detail);
        }

        Assert.Contains(publishedAutoNumbers, x => x.Page == 2u && x.Value == 6u);
        // Verify page 3's rolled-back inner byte (0x99 at offset 20) did NOT leak onto disk.
        Assert.Equal((byte)0x33, file.Snapshot()[3 * PageSize + 20]);
    }

    [Fact]
    public void TransactionCoordinator_non_statement_rollback_and_discard_refused_frame_preserve_depth0_metadata()
    {
        byte[] image = BuildAccdbHeaderImage(pageCount: 6);
        WriteTableDefPage(image.AsSpan(2 * PageSize, PageSize), nextPage: 0);
        D.TableDef.AutoNumber.Write(image.AsSpan(2 * PageSize, PageSize), 10);
        image.AsSpan(3 * PageSize, PageSize).Fill(0x33);

        using var file = new MemoryDatabaseFile(image, PageSize);
        var cache = new PageCache(new FilePageSource(file, PageSize, 6, (ulong)image.Length), file.Incarnation, PageSize, 16);
        TimeSpan now = TimeSpan.FromSeconds(20);
        var publishedAutoNumbers = new List<(uint Page, uint Value)>();
        using var ws = new TransactionCoordinator(LockerA)
        {
            Publisher = new DirectPublisher(file, exclusive: true),
            Clock = () => now,
            AutoNumberPublished = (_, pg, val) => publishedAutoNumbers.Add((pg, val)),
        };

        // 1. Establish a depth-0 lazy burst (commit counter 0 -> 1).
        Assert.Equal(MutationOpen.None, ws.PublishNonTransactional(
            cache,
            [new PageEdit(3, new BytePatch(16, [0x11]), PageRole.Data)],
            [new LockResource(3, LockPurpose.DataPage)],
            CommitMode.LazyBurst,
            MutationErrorSource.Recordset,
            out _).Open);
        ulong counterAfterLazy1 = ReadExclusiveCommitCounter(cache);
        Assert.Equal(1UL, counterAfterLazy1);

        // 2. Stage a depth-0 Catalog side-effect outside a statement (keeps _participants[cache] + _sideEffectRoles[(cache, 2)] = Catalog).
        Assert.Equal(MutationOpen.None, ws.RecordStatementSideEffect(
            cache,
            [new PageEdit(2, new TableDefCountsDelta(0, autoNumberFloor: 11, [], D), PageRole.Catalog)],
            [new LockResource(2, LockPurpose.TableDef)],
            MutationErrorSource.Database,
            out _).Open);

        // 3. Non-statement BeginTrans (0 -> 1) -> inner role -> Rollback (1 -> 0): hits Rollback() directly (NOT RollbackStatementFrame).
        Assert.Null(ws.BeginTrans());
        Assert.Equal(MutationOpen.None, ws.RecordStatementSideEffect(
            cache,
            [new PageEdit(3, new BytePatch(24, [0x77]), PageRole.Map)],
            [new LockResource(3, LockPurpose.Map)],
            MutationErrorSource.Database,
            out _).Open);
        ResolutionOutcome nonStmtRb = ws.Rollback();
        Assert.True(nonStmtRb.Succeeded, nonStmtRb.Detail);
        Assert.Equal(0, ws.Depth);

        // Depth-0 lazy burst must survive non-statement 1 -> 0 Rollback when baseline participants survive.
        now += TimeSpan.FromMilliseconds(100);
        Assert.Equal(MutationOpen.None, ws.PublishNonTransactional(
            cache,
            [new PageEdit(4, new BytePatch(16, [0x22]), PageRole.Data)],
            [new LockResource(4, LockPurpose.DataPage)],
            CommitMode.LazyBurst,
            MutationErrorSource.Recordset,
            out _,
            allowBesideParticipants: true,
            useTransientOverlay: true).Open);
        Assert.Equal(counterAfterLazy1, ReadExclusiveCommitCounter(cache));

        // 4. DiscardRefusedFrame (1 -> 0) inside a statement over the surviving depth-0 participant must also preserve depth-0 roles.
        using (StatementScope stmt = ws.BeginStatement(isInsertSelect: true))
        {
            Assert.Null(ws.BeginTrans());
            ws.RecordConsumedAutoNumber(cache, tableDefPage: 2, value: 9, increment: 1, reseed: true, unrecorded: null, isExplicit: true);
            ResolutionOutcome refused = ws.CommitTrans();
            Assert.False(refused.Succeeded);
            Assert.Equal(MutationOpen.AutoNumberReseed, refused.Open);
            Assert.Equal(0, ws.Depth);

            // EndStatement publishes the surviving depth-0 Catalog edit on page 2 with PageRole.Catalog intact!
            ResolutionOutcome endOutcome = stmt.Complete();
            Assert.True(endOutcome.Succeeded, endOutcome.Detail);
        }

        // Now begin & commit an explicit depth-1 transaction over the surviving depth-0 participant (if still pending)
        // or verify EndStatement already published page 2 with PageRole.Catalog.
        if (publishedAutoNumbers.Count == 0)
        {
            Assert.Null(ws.BeginTrans());
            ResolutionOutcome commit = ws.CommitTrans();
            Assert.True(commit.Succeeded, commit.Detail);
        }

        Assert.Contains(publishedAutoNumbers, x => x.Page == 2u && x.Value == 11u);
        Assert.Equal((byte)0x33, file.Snapshot()[3 * PageSize + 24]);
    }

    // -------------------------------------------------------------------------
    // Item 5: MutationError.Scode & Describe() (BUG-CRB-034)
    // -------------------------------------------------------------------------

    [Fact]
    public void MutationError_scode_preserves_negative_hresult_and_describe_formats_extended_datetime_invalid()
    {
        var missing = new MutationError(MutationError.MissingArgument, MutationErrorSource.Field);
        Assert.Equal(unchecked((int)0x80020004), missing.Number);
        Assert.Equal(unchecked((int)0x80020004), missing.Scode);

        var dt2Invalid = new MutationError(MutationError.ExtendedDateTimeInvalid, MutationErrorSource.Field);
        Assert.Equal(13, dt2Invalid.Number);
        Assert.Equal(unchecked((int)0x800A000D), dt2Invalid.Scode);
        Assert.Equal("Type mismatch", dt2Invalid.Describe());

        var conversion = new MutationError(MutationError.Conversion, MutationErrorSource.Field);
        Assert.Equal(unchecked((int)0x800A0D5D), conversion.Scode);
        Assert.Equal("Data type conversion error.", conversion.Describe());
    }

    // -------------------------------------------------------------------------
    // Item 6: AssignmentConversion SAFEARRAY cElements > int.MaxValue guard (BUG-CRB-034)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(0, 0x8000_0000u)]          // SafeArrayGetUBound DISP_E_OVERFLOW on Windows x64
    [InlineData(0, 0x8000_0001u)]          // SafeArrayGetUBound DISP_E_OVERFLOW / negative Count wrap
    [InlineData(0, 0xFFFF_FFFFu)]          // uint.MaxValue elements
    [InlineData(int.MinValue, 0x8000_0001u)] // SafeArrayGetUBound returns 0 -> SafeArrays.Shape OverflowException
    public void AssignmentConversion_guards_safearray_cElements_above_int_max_for_binary_and_ole(int lowerBound, uint oversizedElements)
    {
        ColumnDescriptor binaryCol = new()
        {
            Name = "B",
            TypeCode = NativeTypes.Binary,
            PhysicalNumber = 0,
            VariableIndex = 0,
            ColumnId = 0,
            TypeInfo = 0,
            Flags = 0x01,
            ExtendedFlags = 0,
            FixedOffset = 0,
            Length = 16,
            IsFixed = true,
        };
        ColumnDescriptor oleCol = new()
        {
            Name = "O",
            TypeCode = NativeTypes.Ole,
            PhysicalNumber = 1,
            VariableIndex = 0,
            ColumnId = 1,
            TypeInfo = 0,
            Flags = 0x00,
            ExtendedFlags = 0,
            FixedOffset = 0,
            Length = 0,
            IsFixed = false,
        };

        nint psa = SafeArrays.Create(VarType.UI1, (lowerBound, 1));
        SafeArrayLayout layout = TargetDeclarations.WindowsX64.SafeArray;
        uint* pCount = (uint*)((byte*)psa + layout.BoundsOffset + layout.BoundCountOffset);
        uint originalCount = *pCount;
        Assert.Equal(1u, originalCount);
        try
        {
            *pCount = oversizedElements;
            var incoming = new NativeVariant
            {
                Vt = (ushort)(VarType.Array | VarType.UI1),
                Pointer = psa,
            };

            ConversionResult binRes = AssignmentConversion.Convert(incoming, binaryCol, lcid: 1033, allowDaoConversions: true);
            Assert.False(binRes.Succeeded);
            Assert.Equal(MutationError.FieldTooSmall, binRes.Error?.Number);
            Assert.Equal(MutationErrorSource.Field, binRes.Error?.Source);

            ConversionResult oleRes = AssignmentConversion.Convert(incoming, oleCol, lcid: 1033, allowDaoConversions: true);
            Assert.False(oleRes.Succeeded);
            Assert.Equal(MutationError.RecordTooLarge, oleRes.Error?.Number);
            Assert.Equal(MutationErrorSource.Field, oleRes.Error?.Source);
        }
        finally
        {
            *pCount = originalCount;
            using var owned = OwnedVariant.TakeArray(psa, VarType.UI1);
        }
    }

    // -------------------------------------------------------------------------
    // Item 7: EncryptedDatabaseFile.ReadAt symmetry with WriteAt & Load (BUG-CRB-034)
    // -------------------------------------------------------------------------

    [Fact]
    public void EncryptedDatabaseFile_ReadAt_decodes_aligned_multipage_and_partial_offset_reads_symmetrically()
    {
        byte[] rawImage = BuildAccdbHeaderImage(pageCount: 3);
        IFormatPageCipher cipher = DatabaseProtection.ApplyAccdbAgileHeaderProtection(rawImage.AsSpan(0, PageSize), "wave103-secret", D);
        Assert.False(cipher.Transforms(0));
        Assert.True(cipher.Transforms(1));
        Assert.True(cipher.Transforms(2));

        using var inner = new MemoryDatabaseFile(rawImage, PageSize);
        var encFile = new EncryptedDatabaseFile(inner, inner, PageSize, cipher);

        byte[] plainPage0 = rawImage.AsSpan(0, PageSize).ToArray();
        byte[] plainPage1 = new byte[PageSize];
        byte[] plainPage2 = new byte[PageSize];
        for (int i = 0; i < PageSize; i++)
        {
            plainPage1[i] = (byte)((i * 7 + 13) & 0xFF);
            plainPage2[i] = (byte)((i * 11 + 29) & 0xFF);
        }

        // Write plaintext pages 1 and 2 via EncryptedDatabaseFile.WriteAt (encrypts to inner file).
        TransferReceipt w1 = encFile.WriteAt(1UL * PageSize, plainPage1);
        TransferReceipt w2 = encFile.WriteAt(2UL * PageSize, plainPage2);
        Assert.Equal(TransferStatus.Complete, w1.Status);
        Assert.Equal(TransferStatus.Complete, w2.Status);

        // Confirm inner file holds ciphertext (NOT plaintext) on pages 1 and 2.
        byte[] rawPage1 = new byte[PageSize];
        Assert.Equal(TransferStatus.Complete, inner.ReadAt(1UL * PageSize, rawPage1).Status);
        Assert.False(rawPage1.AsSpan().SequenceEqual(plainPage1));

        // 1. Single-page aligned ReadAt on page 1 and page 2 returns exact plaintext (matching Load).
        byte[] readPage1 = new byte[PageSize];
        TransferReceipt r1 = encFile.ReadAt(1UL * PageSize, readPage1);
        Assert.Equal(TransferStatus.Complete, r1.Status);
        Assert.Equal((ulong)PageSize, r1.ProvenPrefixBytes);
        Assert.Equal(plainPage1, readPage1);

        byte[] loadedPage1 = new byte[PageSize];
        PageLoad load1 = encFile.Load(new ImageId(new PageObject(encFile.Incarnation, 1, 0), 1), loadedPage1, CancellationToken.None);
        Assert.True(load1.Succeeded);
        Assert.Equal(plainPage1, loadedPage1);

        // 2. Multi-page aligned ReadAt spanning page 0..2 returns exact plaintext across all 3 pages.
        byte[] allPages = new byte[3 * PageSize];
        TransferReceipt rAll = encFile.ReadAt(0, allPages);
        Assert.Equal(TransferStatus.Complete, rAll.Status);
        Assert.Equal((ulong)(3 * PageSize), rAll.ProvenPrefixBytes);
        Assert.Equal(plainPage0, allPages.AsSpan(0, PageSize).ToArray());
        Assert.Equal(plainPage1, allPages.AsSpan(PageSize, PageSize).ToArray());
        Assert.Equal(plainPage2, allPages.AsSpan(2 * PageSize, PageSize).ToArray());

        // 3. Partial-offset ReadAt strictly inside encrypted page 1.
        byte[] innerSlice = new byte[250];
        TransferReceipt rInner = encFile.ReadAt(1UL * PageSize + 137, innerSlice);
        Assert.Equal(TransferStatus.Complete, rInner.Status);
        Assert.Equal(250UL, rInner.ProvenPrefixBytes);
        Assert.Equal(plainPage1.AsSpan(137, 250).ToArray(), innerSlice);

        // 4. Partial-offset ReadAt straddling unencrypted page 0 and encrypted page 1.
        byte[] straddle01 = new byte[96];
        TransferReceipt r01 = encFile.ReadAt(PageSize - 32, straddle01);
        Assert.Equal(TransferStatus.Complete, r01.Status);
        Assert.Equal(96UL, r01.ProvenPrefixBytes);
        Assert.Equal(plainPage0.AsSpan(PageSize - 32, 32).ToArray(), straddle01.AsSpan(0, 32).ToArray());
        Assert.Equal(plainPage1.AsSpan(0, 64).ToArray(), straddle01.AsSpan(32, 64).ToArray());

        // 5. Partial-offset ReadAt straddling encrypted page 1 and encrypted page 2.
        byte[] straddle12 = new byte[128];
        TransferReceipt r12 = encFile.ReadAt(2UL * PageSize - 40, straddle12);
        Assert.Equal(TransferStatus.Complete, r12.Status);
        Assert.Equal(128UL, r12.ProvenPrefixBytes);
        Assert.Equal(plainPage1.AsSpan(PageSize - 40, 40).ToArray(), straddle12.AsSpan(0, 40).ToArray());
        Assert.Equal(plainPage2.AsSpan(0, 88).ToArray(), straddle12.AsSpan(40, 88).ToArray());

        // 6. Partial-offset ReadAt straddling EOF returns EndOfFile and exact decoded tail prefix.
        byte[] eofSlice = new byte[100];
        TransferReceipt rEof = encFile.ReadAt(3UL * PageSize - 30, eofSlice);
        Assert.Equal(TransferStatus.EndOfFile, rEof.Status);
        Assert.Equal(30UL, rEof.ProvenPrefixBytes);
        Assert.Equal(plainPage2.AsSpan(PageSize - 30, 30).ToArray(), eofSlice.AsSpan(0, 30).ToArray());
        Assert.Null(rEof.BackendReportedCount);

        // 7. Unaligned read near ulong.MaxValue does not throw OverflowException.
        var highOffsetInner = new HighOffsetEofReadFile(inner);
        var highOffsetEnc = new EncryptedDatabaseFile(highOffsetInner, highOffsetInner, PageSize, cipher);
        byte[] nearMax = new byte[10];
        TransferReceipt rMax = highOffsetEnc.ReadAt(ulong.MaxValue - 10UL, nearMax);
        Assert.Equal(TransferStatus.EndOfFile, rMax.Status);
        Assert.Equal(0UL, rMax.ProvenPrefixBytes);

        // 8. Aligned Failed read with partial ProvenPrefixBytes > 0 zeroes buffer and returns ProvenPrefixBytes == 0 (never raw ciphertext).
        var failingInner = new PartialFailureReadFile(inner);
        var failingEnc = new EncryptedDatabaseFile(failingInner, failingInner, PageSize, cipher);
        byte[] failBuf = new byte[2 * PageSize];
        failBuf.AsSpan().Fill(0xAA);
        TransferReceipt rFail = failingEnc.ReadAt(1UL * PageSize, failBuf);
        Assert.Equal(TransferStatus.Failed, rFail.Status);
        Assert.Equal(0UL, rFail.ProvenPrefixBytes);
        Assert.All(failBuf.AsSpan(0, PageSize).ToArray(), b => Assert.Equal((byte)0, b));
    }

    [Fact]
    public void SharedWriteCoordinator_encrypted_auxiliary_page_refuses_concurrent_commit_and_traverse_from_root_does_not_double_apply()
    {
        // Part A (Gate 4 Finding 1): hybrid raw-ciphertext cache + PageCodec encrypted auxiliary page must refuse
        // concurrent sibling commit with WriteConflict (3197) instead of silently overwriting it.
        byte[] encImage = BuildAccdbHeaderImage(pageCount: 4);
        IFormatPageCipher agileCipher = DatabaseProtection.ApplyAccdbAgileHeaderProtection(encImage.AsSpan(0, PageSize), "g4-secret", D);
        byte[] plain1 = new byte[PageSize];
        byte[] plain2 = new byte[PageSize];
        plain1.AsSpan().Fill(0x11);
        plain2.AsSpan().Fill(0x22);
        agileCipher.Encode(1, plain1, encImage.AsSpan(1 * PageSize, PageSize));
        agileCipher.Encode(2, plain2, encImage.AsSpan(2 * PageSize, PageSize));

        using var encFile = new MemoryDatabaseFile(encImage, PageSize);
        var encCache = new PageCache(new FilePageSource(encFile, PageSize, 4, (ulong)encImage.Length), encFile.Incarnation, PageSize, 16);
        encCache.NoteExtent(4);

        using PrivateOverlay encOverlayA = encCache.CreateOverlay(LockerA);
        Assert.True(encOverlayA.Edit(2, new BytePatch(64, [0xAA, 0xBB])).Succeeded);

        // Sibling commits updated ciphertext on page 2.
        byte[] siblingPlain2 = plain2.ToArray();
        siblingPlain2[200] = 0xCC;
        byte[] siblingCipher2 = new byte[PageSize];
        agileCipher.Encode(2, siblingPlain2, siblingCipher2);
        using (PrivateOverlay encOverlayB = encCache.CreateOverlay(LockerB))
        {
            Assert.True(encOverlayB.Edit(2, new WholePage(siblingCipher2)).Succeeded);
            Assert.True(encCache.Publish(encOverlayB, encFile).Succeeded);
        }

        PrepareProgramResult encConflict = SharedWriteCoordinator.PreparePublicationProgram(new SharedWritePreparationRequest
        {
            AttemptSerial = 2001,
            LockerId = LockerA,
            OwnerIncarnation = 1,
            Cache = encCache,
            Overlay = encOverlayA,
            Format = D,
            Mode = SharedWriteMode.Local,
            LocalLocks = new LocalLockManager(),
            PublicationGate = new ExternalPublicationGate(),
            LockBudget = new LockBudgetPolicy(),
            Scheduler = new ImmediateScheduler(),
            Receipts = new AcceptedSemanticReceipts(),
            PageCodec = new FormatCipherPageCodecAdapter(agileCipher),
            AcceptedDeltas = [],
        });
        Assert.Equal(PrepareProgramStatus.Failure, encConflict.Status);
        Assert.Equal(MutationError.WriteConflict, encConflict.Error?.Number);

        // Part B (Gate 4 Finding 2): IndexClosureDelta with TraverseFromRoot=true and TargetLeafPage!=0
        // already present in Overlay must NOT double-apply onto the unique index leaf (which would falsely fail 3022).
        const uint tdefPage = 1;
        const uint leafPage = 2;
        const uint dataPage = 3;
        byte[] idxImage = BuildBaseDatabaseImage(pageCount: 4);
        WriteTableDefPage(idxImage.AsSpan((int)tdefPage * PageSize, PageSize), nextPage: 0);
        WriteLeafIndexPage(idxImage.AsSpan((int)leafPage * PageSize, PageSize), tdefPage, [(10, dataPage, 0)]);
        WriteMinimalDataPage(idxImage.AsSpan((int)dataPage * PageSize, PageSize), tdefPage, [0x01, 0x00, 10, 0, 0, 0]);

        using var idxFile = new MemoryDatabaseFile(idxImage, PageSize);
        var idxCache = new PageCache(new FilePageSource(idxFile, PageSize, 4, (ulong)idxImage.Length), idxFile.Incarnation, PageSize, 16);
        idxCache.NoteExtent(4);

        byte[] newEntry = EncodeInt32LeafEntry(20, dataPage, 1);
        byte[] newKey = newEntry[..5];
        using PrivateOverlay idxOverlay = idxCache.CreateOverlay(LockerA);
        Assert.True(idxOverlay.Edit(leafPage, new IndexEntryInsert(newEntry, D)).Succeeded);

        var physIdx = new PhysicalIndex(0, [new IndexColumn(0, Ascending: true, Flags: 0)], new RowLocator(1, 0), leafPage, Flags: 0x01, UniqueEntryCount: 1);
        PrepareProgramResult idxPrep = SharedWriteCoordinator.PreparePublicationProgram(new SharedWritePreparationRequest
        {
            AttemptSerial = 2002,
            LockerId = LockerA,
            OwnerIncarnation = 1,
            Cache = idxCache,
            Overlay = idxOverlay,
            Format = D,
            Mode = SharedWriteMode.Local,
            LocalLocks = new LocalLockManager(),
            PublicationGate = new ExternalPublicationGate(),
            LockBudget = new LockBudgetPolicy(),
            Scheduler = new ImmediateScheduler(),
            Receipts = new AcceptedSemanticReceipts(),
            AcceptedDeltas =
            [
                new AcceptedMutationDelta
                {
                    RowRoot = new RowId(dataPage, 1),
                    DataPage = dataPage,
                    IndexDeltas =
                    [
                        new IndexClosureDelta
                        {
                            PhysicalIndex = physIdx,
                            TableDefPage = tdefPage,
                            TargetLeafPage = leafPage,
                            TraverseFromRoot = true,
                            IsUnique = true,
                            NewKeyBytes = newKey,
                            NewEntry = newEntry,
                        },
                    ],
                },
            ],
        });
        Assert.Equal(PrepareProgramStatus.Prepared, idxPrep.Status);
        idxPrep.Prepared!.Dispose();
    }

    [Fact]
    public void TransactionCoordinator_baseline_rollback_does_not_rewind_real_disk_burst_ended_during_txn()
    {
        // Gate 4 Finding 3: if a real Immediate non-transactional disk write ends an active lazy burst while
        // depth 1 is open over a baseline participant, rolling back 1 -> 0 must NOT resurrect the ended burst!
        byte[] image = BuildAccdbHeaderImage(pageCount: 6);
        WriteTableDefPage(image.AsSpan(2 * PageSize, PageSize), nextPage: 0);
        image.AsSpan(3 * PageSize, PageSize).Fill(0x33);

        using var file = new MemoryDatabaseFile(image, PageSize);
        var cache = new PageCache(new FilePageSource(file, PageSize, 6, (ulong)image.Length), file.Incarnation, PageSize, 16);
        TimeSpan now = TimeSpan.FromSeconds(30);
        using var ws = new TransactionCoordinator(LockerA)
        {
            Publisher = new DirectPublisher(file, exclusive: true),
            Clock = () => now,
        };

        // 1. Lazy write starts a burst at t = 30.0s (counter 0 -> 1).
        Assert.Equal(MutationOpen.None, ws.PublishNonTransactional(
            cache,
            [new PageEdit(3, new BytePatch(16, [0x11]), PageRole.Data)],
            [new LockResource(3, LockPurpose.DataPage)],
            CommitMode.LazyBurst,
            MutationErrorSource.Recordset,
            out _).Open);
        Assert.Equal(1UL, ReadExclusiveCommitCounter(cache));

        // 2. Stage depth-0 participant and open depth 1.
        Assert.Equal(MutationOpen.None, ws.RecordStatementSideEffect(
            cache,
            [new PageEdit(2, new TableDefCountsDelta(0, autoNumberFloor: 2, [], D), PageRole.Catalog)],
            [new LockResource(2, LockPurpose.TableDef)],
            MutationErrorSource.Database,
            out _).Open);
        Assert.Null(ws.BeginTrans());

        // 3. Real Immediate non-transactional disk write ends the lazy burst (counter 1 -> 2).
        now += TimeSpan.FromMilliseconds(50);
        Assert.Equal(MutationOpen.None, ws.PublishNonTransactional(
            cache,
            [new PageEdit(4, new BytePatch(16, [0x22]), PageRole.Data)],
            [new LockResource(4, LockPurpose.DataPage)],
            CommitMode.Immediate,
            MutationErrorSource.Recordset,
            out _,
            allowBesideParticipants: true,
            useTransientOverlay: true).Open);
        Assert.Equal(2UL, ReadExclusiveCommitCounter(cache));

        // 4. Rollback 1 -> 0 over the surviving depth-0 participant MUST NOT resurrect the ended burst!
        Assert.True(ws.Rollback().Succeeded);

        // 5. Subsequent lazy write at t + 100ms MUST start a new burst (counter 2 -> 3), proving _lazyBursts was not rewound.
        now += TimeSpan.FromMilliseconds(50);
        Assert.Equal(MutationOpen.None, ws.PublishNonTransactional(
            cache,
            [new PageEdit(5, new BytePatch(16, [0x33]), PageRole.Data)],
            [new LockResource(5, LockPurpose.DataPage)],
            CommitMode.LazyBurst,
            MutationErrorSource.Recordset,
            out _,
            allowBesideParticipants: true,
            useTransientOverlay: true).Open);
        Assert.Equal(3UL, ReadExclusiveCommitCounter(cache));
    }

    private sealed class HighOffsetEofReadFile(MemoryDatabaseFile inner) : IPositionedFile, IPageSource
    {
        public ulong Incarnation => inner.Incarnation;
        public FileIdentity Identity => inner.Identity;
        public PageLoad Load(ImageId image, Memory<byte> frame, CancellationToken unwanted) => inner.Load(image, frame, unwanted);
        public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default) => inner.WriteAt(offset, buffer, cancellation);
        public FileOperationResult Flush() => inner.Flush();
        public ulong GetExtent() => inner.GetExtent();
        public FileOperationResult SetExtent(ulong extent) => inner.SetExtent(extent);
        public void Dispose() { }

        public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default)
        {
            if (offset >= inner.GetExtent())
            {
                return new TransferReceipt
                {
                    FileIncarnation = Incarnation,
                    RequestId = 1,
                    RequestGeneration = 1,
                    Attempted = new ByteRange(offset, offset + (ulong)buffer.Length),
                    Status = TransferStatus.EndOfFile,
                    BackendReportedCount = 0,
                    ProvenPrefixBytes = 0,
                };
            }
            return inner.ReadAt(offset, buffer, cancellation);
        }
    }

    private sealed class PartialFailureReadFile(MemoryDatabaseFile inner) : IPositionedFile, IPageSource
    {
        public ulong Incarnation => inner.Incarnation;
        public FileIdentity Identity => inner.Identity;
        public PageLoad Load(ImageId image, Memory<byte> frame, CancellationToken unwanted) => inner.Load(image, frame, unwanted);
        public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default) => inner.WriteAt(offset, buffer, cancellation);
        public FileOperationResult Flush() => inner.Flush();
        public ulong GetExtent() => inner.GetExtent();
        public FileOperationResult SetExtent(ulong extent) => inner.SetExtent(extent);
        public void Dispose() { }

        public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default)
        {
            TransferReceipt ok = inner.ReadAt(offset, buffer, cancellation);
            return ok with
            {
                Status = TransferStatus.Failed,
                ProvenPrefixBytes = Math.Min((ulong)PageSize, ok.ProvenPrefixBytes),
            };
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static byte[] BuildBaseDatabaseImage(int pageCount)
    {
        var image = new byte[pageCount * PageSize];
        image[0] = 0x00;
        image[1] = 0x01;
        return image;
    }

    private static byte[] BuildAccdbHeaderImage(int pageCount)
    {
        byte[] image = BuildBaseDatabaseImage(pageCount);
        "Standard ACE DB\0"u8.CopyTo(image.AsSpan(4, 16));
        BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(0x14, 4), 2); // Ace2007/2010
        return image;
    }

    private static ulong ReadExclusiveCommitCounter(PageCache cache)
    {
        using PagePin pin = cache.Pin(0).Pin!;
        return D.Header.CommitCounterFor(exclusive: true, false).Read(pin.Bytes);
    }

    private static void WriteTableDefPage(Span<byte> page, uint nextPage)
    {
        page.Clear();
        page[0] = 0x02;
        page[1] = 0x01;
        D.TableDef.NextPage.Write(page, nextPage);
    }

    private static void WriteMinimalDataPage(Span<byte> page, uint owner, params byte[][] rows)
    {
        DataPages.Initialize(page, owner, D);
        foreach (byte[] row in rows)
        {
            Assert.True(DataPages.TryAppendRow(page, row, D, out _, out string? err), err);
        }
    }

    private static byte[] EncodeInt32LeafEntry(int value, uint dataPage, byte rowSlot)
    {
        byte[] entry = new byte[9];
        entry[0] = 0x7F;
        BinaryPrimitives.WriteUInt32BigEndian(entry.AsSpan(1, 4), unchecked((uint)value) ^ 0x80000000u);
        entry[5] = (byte)(dataPage >> 16);
        entry[6] = (byte)(dataPage >> 8);
        entry[7] = (byte)dataPage;
        entry[8] = rowSlot;
        return entry;
    }

    private static byte[] EncodeInt32InteriorEntry(int value, uint childPage)
    {
        byte[] entry = new byte[9];
        entry[0] = 0x7F;
        BinaryPrimitives.WriteUInt32BigEndian(entry.AsSpan(1, 4), unchecked((uint)value) ^ 0x80000000u);
        BinaryPrimitives.WriteUInt32BigEndian(entry.AsSpan(5, 4), childPage);
        return entry;
    }

    private static void WriteLeafIndexPage(Span<byte> page, uint owner, (int Key, uint DataPage, byte Slot)[] entries)
    {
        IndexPages.InitializeLeaf(page, owner, D);
        byte[][] encoded = [.. entries.Select(e => EncodeInt32LeafEntry(e.Key, e.DataPage, e.Slot))];
        Assert.True(IndexPages.TryWriteEntries(page, encoded, 0, D, out string? err), err);
    }

    private static void WriteInteriorIndexPage(Span<byte> page, uint owner, (int Key, uint ChildPage)[] entries, uint tailChild)
    {
        IndexPages.InitializeLeaf(page, owner, D);
        byte[][] encoded = [.. entries.Select(e => EncodeInt32InteriorEntry(e.Key, e.ChildPage))];
        Assert.True(IndexPages.TryMakeInterior(page, encoded, tailChild, level: 1, D, out string? err), err);
    }

    private static ExternalCaptureResult RunIndexCapture(byte[] image, uint tdefPage, uint rootIdx, int pageCount)
    {
        using var file = new MemoryDatabaseFile(image, PageSize);
        var cache = new PageCache(new FilePageSource(file, PageSize, (ulong)pageCount, (ulong)image.Length), file.Incarnation, PageSize, 16);
        var adapter = new PortableNativeRangeAdapter();
        NativeSharingProfile profile = QualifiedExternalReadProfile();
        var validator = new IsamExternalReferenceValidator(D, expectedTableDefPage: tdefPage, maximumPageCount: (ulong)pageCount);

        ExternalCaptureResult res = ExternalInputCapture.CaptureNativeInput(
            new ExternalCaptureRequest(
                LockerA,
                1,
                TableDefPage: tdefPage,
                OwnedMapPage: 0,
                IndexRootPages: [rootIdx],
                InitialTargets:
                [
                    new(ExternalReferenceKind.TableDescriptor, tdefPage, null, tdefPage, NativeIntentRole.ReadTopology),
                    new(ExternalReferenceKind.IndexPage, rootIdx, null, tdefPage, NativeIntentRole.IndexStructure),
                ],
                MaximumPageNumber: (ulong)(pageCount - 1),
                FileExtentBytes: (ulong)image.Length),
            cache,
            profile,
            adapter,
            validator,
            new ExternalCaptureBudget(32, 32L * PageSize, 128));
        Assert.Empty(adapter.ActiveGrants);
        return res;
    }

    private static NativeSharingProfile QualifiedExternalReadProfile() =>
        new()
        {
            EngineAndFileContext = new("ACE16", "ACCDB", "PageMode"),
            ActiveOpenMode = NativeOpenMode.SharedReadOnly,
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
                    OffsetAndLengthRuleDescription = "Read topology",
                    OffsetAndLengthRule = _ => (0x100000UL, 1UL),
                    Mode = NativeLockMode.Shared,
                    SupportingCaptureIds = ["r-q70-rlock3/read-path-index-relocate-coherence"],
                    QualifiedEnvironment = "Windows 11 x64 ACE 16.0",
                },
                new NativeResourceRecipe
                {
                    Role = NativeIntentRole.IndexStructure,
                    CanonicalAliasGroup = "index-structure",
                    NativeHandleRole = NativeResourceNamespace.LockFile,
                    OrderRank = 2,
                    OffsetAndLengthRuleDescription = "Index structure",
                    OffsetAndLengthRule = _ => (0x200000UL, 1UL),
                    Mode = NativeLockMode.Shared,
                    SupportingCaptureIds = ["r-q70-rlock3/read-path-index-relocate-coherence"],
                    QualifiedEnvironment = "Windows 11 x64 ACE 16.0",
                },
            ],
            ReadWindowRecipe = new("READ-PATH", true, ["r-q70-rlock3/read-path-index-relocate-coherence"]),
            SourceRefreshRecipe = new("READ-REFRESH", true, ["r-q2-cat-txn-lock/read-refresh-fine-grid"]),
            IdentityRecipe = new("READ-ID", true, ["r-q-cat-txn-lock/read-id-delete-reinsert-late"]),
            EditAndUpdateRecipes = new("WRITE-TIMING", false, []),
            StructuralAndAllocationRecipes = new("WRITE-TREE", false, []),
            PublicationAndRollbackRecipes = new("WRITE-FAIL", false, []),
            FailureAndClosePolicy = new("WRITE-FAIL", false, []),
        };
}
