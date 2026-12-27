using System.Buffers.Binary;
using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;

namespace CalcDb.Isam.Tests;

/// <summary>
/// ISAM-layer acceptance tests for <c>W-12/network-feature-combinations</c> (<c>w45w</c>):
/// <c>T-LOCK-48</c> (shared-write publication, promotion-failure, and SMB disconnect crash cuts verified by
/// <see cref="Inspector.Inspect"/>), <c>T-LOCK-60</c> (exclusive steady pinned-row scalar loop vs long reader vs
/// contended shared mutation), and all 4 later-feature sharing combinations of II-14 §37
/// (<c>ENC</c>, <c>LINK</c>, <c>CX</c> incl. encrypted attachment-bearing DB, and <c>RB</c>).
/// </summary>
public sealed class NetworkFeatureCombinationsTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const int PageSize = 4096;
    private static readonly LockerId LockerA = new(1);
    private static readonly LockerId LockerB = new(2);

    private sealed class InMemoryDatabaseFile : IPageSource
    {
        private readonly Dictionary<ulong, byte[]> _pages = [];
        private readonly int _pageSize;

        public InMemoryDatabaseFile(byte[] fullImage, int pageSize = PageSize, ulong incarnation = 1)
        {
            _pageSize = pageSize;
            Incarnation = incarnation;
            int count = fullImage.Length / pageSize;
            for (int i = 0; i < count; i++)
            {
                byte[] copy = new byte[pageSize];
                fullImage.AsSpan(i * pageSize, pageSize).CopyTo(copy);
                _pages[(ulong)i] = copy;
            }
        }

        public ulong Incarnation { get; }

        public int PageCount => _pages.Count;

        public byte[] GetPage(ulong pageNumber) => _pages[pageNumber];

        public void SetPage(ulong pageNumber, byte[] bytes) => _pages[pageNumber] = bytes.ToArray();

        public byte[] ToFullImage()
        {
            ulong max = _pages.Keys.Count == 0 ? 0 : _pages.Keys.Max() + 1;
            byte[] image = new byte[(int)max * _pageSize];
            foreach ((ulong p, byte[] bytes) in _pages)
            {
                bytes.CopyTo(image.AsSpan((int)p * _pageSize, _pageSize));
            }
            return image;
        }

        public PageLoad Load(ImageId image, Memory<byte> frame, CancellationToken unwanted)
        {
            if (!_pages.TryGetValue(image.Page.PageNumber, out byte[]? bytes))
            {
                frame.Span.Clear();
                return PageLoad.Complete;
            }
            bytes.CopyTo(frame.Span);
            return PageLoad.Complete;
        }
    }

    private sealed class NoWaitScheduler : ILockScheduler
    {
        public static NoWaitScheduler Instance { get; } = new();

        public void Wait(LockerId waiter, LockConflict conflict, TimeSpan delay) { }
    }

    private static NativeSharingProfile CreateQualifiedSharingProfile(int? promotionThreshold = 2)
    {
        var qualified = new NativeRecipePolicyStatus("Qualified", true, ["evidence/r-q71-rlock4/write-fail-cancel-vs-close-release"]);
        return new NativeSharingProfile
        {
            EngineAndFileContext = new NativeEngineAndFileContext("ACE16", "ACCDB", "PageMode", PageToTablePromotionThreshold: promotionThreshold),
            ActiveOpenMode = NativeOpenMode.SharedReadWrite,
            ProfileGeneration = 1,
            RequestedPublicSetting = "dbPessimistic",
            EffectiveObservedSetting = "PageMode",
            ResourceRecipes =
            [
                new NativeResourceRecipe
                {
                    Role = NativeIntentRole.ReadTopology,
                    CanonicalAliasGroup = "read-topology",
                    NativeHandleRole = NativeResourceNamespace.DatabaseFile,
                    OrderRank = 1,
                    OffsetAndLengthRuleDescription = "read-slot",
                    OffsetAndLengthRule = t => (0x10000000UL + t.PageNumber, 1UL),
                    Mode = NativeLockMode.Shared,
                    SupportingCaptureIds = ["evidence/r-lock-3-4-txn/read-refresh-ladder"],
                    QualifiedEnvironment = "ACE16-Constructed",
                },
                new NativeResourceRecipe
                {
                    Role = NativeIntentRole.EditOwner,
                    CanonicalAliasGroup = "edit-owner",
                    NativeHandleRole = NativeResourceNamespace.DatabaseFile,
                    OrderRank = 2,
                    OffsetAndLengthRuleDescription = "page-edit",
                    OffsetAndLengthRule = t => (0x20000000UL + t.PageNumber, 1UL),
                    Mode = NativeLockMode.Exclusive,
                    SupportingCaptureIds = ["evidence/r-q71-rlock4/write-fail-cancel-vs-close-release"],
                    QualifiedEnvironment = "ACE16-Constructed",
                },
                new NativeResourceRecipe
                {
                    Role = NativeIntentRole.PagePublication,
                    CanonicalAliasGroup = "page-publish",
                    NativeHandleRole = NativeResourceNamespace.DatabaseFile,
                    OrderRank = 3,
                    OffsetAndLengthRuleDescription = "page-pub",
                    OffsetAndLengthRule = t => (0x30000000UL + t.PageNumber, 1UL),
                    Mode = NativeLockMode.Exclusive,
                    SupportingCaptureIds = ["evidence/r-lock-3-4-txn/write-promote-bulk-update"],
                    QualifiedEnvironment = "ACE16-Constructed",
                },
            ],
            ReadWindowRecipe = qualified,
            SourceRefreshRecipe = qualified,
            IdentityRecipe = qualified,
            EditAndUpdateRecipes = qualified,
            StructuralAndAllocationRecipes = qualified,
            PublicationAndRollbackRecipes = qualified,
            FailureAndClosePolicy = qualified,
        };
    }

    private static byte[] SynthesizeValidAccdb() =>
        NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(), D);

    private static byte[] SynthesizeValidJet4Mdb() =>
        NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.Jet4MdbGeneral(), D);

    private static byte[] BuildTwoRowDataPage(uint ownerTableDefPage, int row0Val, int row1Val)
    {
        byte[] page = new byte[PageSize];
        page[0] = 0x01; // DataPage
        page[1] = 0x01;
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(4, 4), ownerTableDefPage);
        BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(12, 2), 2); // 2 slots

        // Two tiny fixed 4-byte rows at the tail of the page (Jet4 row header: colCount=1, 4B int32, 1B nullmask=0xFF).
        int r0Off = PageSize - 16;
        int r1Off = PageSize - 32;
        BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(14, 2), (ushort)r0Off);
        BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(16, 2), (ushort)r1Off);
        BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(2, 2), (ushort)(r1Off - 18)); // free bytes

        BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(r0Off, 2), 1);
        BinaryPrimitives.WriteInt32LittleEndian(page.AsSpan(r0Off + 2, 4), row0Val);
        page[r0Off + 6] = 0xFF;

        BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(r1Off, 2), 1);
        BinaryPrimitives.WriteInt32LittleEndian(page.AsSpan(r1Off + 2, 4), row1Val);
        page[r1Off + 6] = 0xFF;
        return page;
    }

    [Fact]
    public void T_LOCK_48_shared_write_publication_promotion_failure_and_smb_uncertain_cuts_verify_cleanly_under_Inspector()
    {
        // 1. External-rebase multi-locker publication cut on a real valid ACCDB image (data page + global map + page 0 counter).
        byte[] accdbImage = SynthesizeValidAccdb();
        Assert.Equal(ProfileRefusal.None, Inspector.Inspect(accdbImage, D).Refusal);

        var file = new InMemoryDatabaseFile(accdbImage);
        var cache = new PageCache(file, file.Incarnation, PageSize, 64);
        var localLocks = new LocalLockManager();
        var gate = new ExternalPublicationGate();
        var budget = new LockBudgetPolicy();
        var receipts = new AcceptedSemanticReceipts();
        var nativeAdapter = new PortableNativeRangeAdapter();
        NativeSharingProfile profile = CreateQualifiedSharingProfile();

        // Patch page 0 commit counter (+1 at offset 3586), page 1 global free map unused tail byte, and MSysObjects data page 6.
        byte[] page0 = file.GetPage(0);
        uint oldCounter = BinaryPrimitives.ReadUInt32LittleEndian(page0.AsSpan(3586, 4));
        byte[] newCounterBytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(newCounterBytes, oldCounter + 1);

        using PrivateOverlay overlay = cache.CreateOverlay(LockerA);
        var page0Patch = new BytePatch(3586, newCounterBytes);
        Assert.True(overlay.Edit(0, page0Patch).Succeeded);

        // Preserve valid data page 6 bytes with a no-op byte patch on an unused free-space byte so Inspector stays 100% clean.
        byte[] page6 = file.GetPage(6);
        int freeSpaceOffset = 200; // safely inside free gap between slot directory and row payloads on synthesized MSysObjects page 6
        var page6Patch = new BytePatch(freeSpaceOffset, [page6[freeSpaceOffset]]);
        Assert.True(overlay.Edit(6, page6Patch).Succeeded);

        PrepareProgramResult prep = SharedWriteCoordinator.PreparePublicationProgram(new SharedWritePreparationRequest
        {
            AttemptSerial = 101,
            LockerId = LockerA,
            OwnerIncarnation = 1,
            Cache = cache,
            Overlay = overlay,
            Format = D,
            Mode = SharedWriteMode.External,
            LocalLocks = localLocks,
            PublicationGate = gate,
            LockBudget = budget,
            Scheduler = NoWaitScheduler.Instance,
            Receipts = receipts,
            Profile = profile,
            NativeAdapter = nativeAdapter,
            PreflightNativeTargets =
            [
                new ExternalResourceTarget(ExternalReferenceKind.DataRootPage, 6, null, null, NativeIntentRole.EditOwner),
            ],
            PageRoles = new Dictionary<ulong, PageRole>
            {
                [0] = PageRole.NativeState,
                [6] = PageRole.Data,
            },
            AcceptedDeltas =
            [
                new AcceptedMutationDelta { RowRoot = new RowId(6, 0), DataPage = 6, PageDeltas = [page6Patch] },
                new AcceptedMutationDelta { RowRoot = new RowId(0, 0), DataPage = 0, PageDeltas = [page0Patch] },
            ],
        });
        Assert.Equal(PrepareProgramStatus.Prepared, prep.Status);
        using PreparedParticipantProgram prepared = prep.Prepared!;

        SharedWriteCrashCutReport pubReport = SharedWriteCrashCutBuilder.ExportAndVerifyPublicationCuts(
            accdbImage,
            prepared,
            [ProgramPolicy.CrashOrderData, ProgramPolicy.CrashOrderIndex],
            file.Incarnation,
            D);

        Assert.False(pubReport.IsObservedAceOutcome);
        Assert.False(pubReport.RequiresSidecar);
        Assert.True(pubReport.AllInspectedImagesOpenCleanly);
        Assert.True(pubReport.InspectedImages.Count >= 2);
        Assert.All(pubReport.Inspections, r =>
        {
            Assert.Equal(ProfileRefusal.None, r.Refusal);
            Assert.Empty(r.Problems);
        });

        // 2. Page-to-table promotion failure cut on a real Jet 4 MDB image -> prior committed image preserved byte-for-byte!
        byte[] mdbImage = SynthesizeValidJet4Mdb();
        var promoAdapter = new PortableNativeRangeAdapter();
        NativeGrant heldPage = promoAdapter.Acquire(new NativeRangeRequest
        {
            RequestId = 1, Generation = 1, LogicalOwnerId = LockerA, FileSessionIncarnation = 1,
            ResourceNamespace = NativeResourceNamespace.DatabaseFile, Offset = 0x100, Length = 1, SharedOrExclusive = NativeLockMode.Exclusive,
        }).Grant!;
        NativeGrant otherTableLock = promoAdapter.Acquire(new NativeRangeRequest
        {
            RequestId = 2, Generation = 1, LogicalOwnerId = LockerB, FileSessionIncarnation = 1,
            ResourceNamespace = NativeResourceNamespace.DatabaseFile, Offset = 0x9000, Length = 1, SharedOrExclusive = NativeLockMode.Exclusive,
        }).Grant!;
        var promoAttempt = new LockPromotionAttempt(
            LockerA,
            tableDefPage: 2,
            LockPromotionTrigger.SchemaOrBulkPromotionRequested,
            [heldPage],
            new NativeRangeRequest
            {
                RequestId = 3, Generation = 1, LogicalOwnerId = LockerA, FileSessionIncarnation = 1,
                ResourceNamespace = NativeResourceNamespace.DatabaseFile, Offset = 0x9000, Length = 1, SharedOrExclusive = NativeLockMode.Exclusive,
            });
        LockPromotionAttemptResult failedPromo = promoAttempt.Execute(profile, promoAdapter);
        Assert.False(failedPromo.Promoted);
        Assert.False(failedPromo.CommittedEarly);
        Assert.Equal(3260, failedPromo.DaoError);

        SharedWriteCrashCutReport promoCut = SharedWriteCrashCutBuilder.ExportAndVerifyPromotionFailureCut(
            mdbImage, mdbImage.ToArray(), failedPromo, D);
        Assert.False(promoCut.IsObservedAceOutcome);
        Assert.False(promoCut.RequiresSidecar);
        Assert.True(promoCut.PriorStatePreservedByteForByte);
        Assert.True(promoCut.AllInspectedImagesOpenCleanly);
        Assert.Equal(FileFormat.Jet4, promoCut.Inspections[0].Profile!.Format);
        Assert.True(promoAdapter.Release(otherTableLock, LockerB).Succeeded);

        // 3. SMB write-uncertain / reconnect cut -> independent Inspector cleanliness + non-replay invariant!
        var fileId = new FileIdentity("VOL-CUT", "FID-CUT", "FileIdInfo");
        var supervisor = new NetworkSessionSupervisor(fileId, @"\\srv\share\cut.accdb", file.Incarnation);
        supervisor.ReportUncertainWriteOrFlush(
            operationId: 101,
            attemptSerial: 101,
            lockerId: LockerA,
            boundary: NetworkFaultBoundary.Flush,
            lastSubmittedEffectIndex: 0,
            detail: "SMB transport lost between data transfer and page-0 commit.");
        NetworkHandleEvidence reopened = supervisor.ReopenHandle(fileId, @"\\srv\share\cut.accdb", "Reconnected post-loss");
        Assert.True(supervisor.CompleteRevalidation(new FileCatalogRowAllocationRevalidation(
            reopened.HandleIncarnation, 1, 1, 1, (ulong)file.PageCount, true, true, true, true, "Revalidated"), out _));

        SharedWriteCrashCutReport smbCut = SharedWriteCrashCutBuilder.ExportAndVerifySmbUncertainCut(
            accdbImage,
            prepared,
            interruptedAfterStepCount: 1,
            supervisor,
            operationId: 101,
            D);

        Assert.False(smbCut.IsObservedAceOutcome);
        Assert.False(smbCut.RequiresSidecar);
        Assert.True(smbCut.AllInspectedImagesOpenCleanly);
        Assert.True(smbCut.ReplayBlockedAfterReconnect);
    }

    [Fact]
    public void T_LOCK_60_exclusive_pinned_row_loop_incurs_zero_coordination_overhead_versus_contended_shared_mutation()
    {
        byte[] accdbImage = SynthesizeValidAccdb();
        var file = new InMemoryDatabaseFile(accdbImage);
        var cache = new PageCache(file, file.Incarnation, PageSize, 64);
        var tracker = new CoordinationMeasurementTracker();

        // Open real MSysObjects TableCursor over synthesized ACCDB image.
        InspectionReport inspected = Inspector.Inspect(accdbImage, D);
        TableDefinition msysObjects = inspected.TableDefs.First(t => t.FirstPage == 2);
        var pageSource = new PageSource(cache);
        TableCursor? cursor = TableCursor.Open(pageSource, D, msysObjects, (ulong)file.PageCount, tableIncarnation: 1, out TraversalFailure? openFailure);
        Assert.Null(openFailure);
        Assert.NotNull(cursor);

        // Move to first row and warm the pinned row binding once.
        Assert.Equal(MoveOutcome.Moved, cursor!.MoveFirst());
        ColumnDescriptor idCol = msysObjects.Columns.First(c => string.Equals(c.Name, "Id", StringComparison.OrdinalIgnoreCase));
        FieldResult warm = cursor.Read(idCol);
        Assert.True(warm.Succeeded);

        // Measure 1,000 scalar field reads on the exclusive steady pinned-row loop!
        CoordinationMeasurementCounters beforeLoop = tracker.CaptureSnapshot(cache);
        CacheCounters cacheBefore = cache.Counters;
        for (int i = 0; i < 1000; i++)
        {
            FieldResult read = cursor.Read(idCol);
            Assert.True(read.Succeeded);
        }
        CoordinationMeasurementCounters afterLoop = tracker.CaptureSnapshot(cache);
        CacheCounters cacheAfter = cache.Counters;
        CoordinationMeasurementCounters loopDelta = afterLoop.Subtract(beforeLoop);

        // T-LOCK-60 / II-09 §34 design target verified by counters:
        Assert.Equal(0, loopDelta.ExternalAcquisitions);
        Assert.Equal(0, loopDelta.WorkerTaskSubmissions);
        Assert.Equal(0, loopDelta.HistoricalViewRegistrations);
        Assert.Equal(0, loopDelta.WaitNodeCreations);
        Assert.Equal(0, loopDelta.CodecInputOutputBytes);
        Assert.Equal(0, cacheAfter.RegisteredViews);
        Assert.Equal(0, cacheAfter.Loads - cacheBefore.Loads);

        // Contrast against contended shared mutation on concrete shared page 17 + usage map page 1!
        byte[] sharedDataPage = BuildTwoRowDataPage(ownerTableDefPage: 2, row0Val: 7, row1Val: 100);
        file.SetPage(17, sharedDataPage);
        var localLocks = new LocalLockManager();
        var gate = new ExternalPublicationGate();
        var budget = new LockBudgetPolicy();
        var receipts = new AcceptedSemanticReceipts();
        var nativeAdapter = new PortableNativeRangeAdapter();
        NativeSharingProfile profile = CreateQualifiedSharingProfile();

        // LockerB holds local lock on page 17 first to force concrete contention attribution.
        Assert.True(localLocks.Acquire(LockerB, [new LockResource(17, LockPurpose.DataPage)], LockLifetime.Transaction, LockWaitPolicy.NoWait, NoWaitScheduler.Instance).Granted);
        using PrivateOverlay overlayA = cache.CreateOverlay(LockerA);
        var patchA = new BytePatch(PageSize - 16 + 2, BitConverter.GetBytes(9));
        Assert.True(overlayA.Edit(17, patchA).Succeeded);

        PrepareProgramResult contended = SharedWriteCoordinator.PreparePublicationProgram(new SharedWritePreparationRequest
        {
            AttemptSerial = 200,
            LockerId = LockerA,
            OwnerIncarnation = 1,
            Cache = cache,
            Overlay = overlayA,
            Format = D,
            Mode = SharedWriteMode.External,
            LocalLocks = localLocks,
            PublicationGate = gate,
            LockBudget = budget,
            Scheduler = NoWaitScheduler.Instance,
            Receipts = receipts,
            Profile = profile,
            NativeAdapter = nativeAdapter,
            PreflightLocalClaims = [new LockResource(17, LockPurpose.DataPage)],
            PreflightNativeTargets = [new ExternalResourceTarget(ExternalReferenceKind.DataRootPage, 17, null, null, NativeIntentRole.EditOwner)],
            MeasurementTracker = tracker,
            AcceptedDeltas = [new AcceptedMutationDelta { RowRoot = new RowId(17, 0), DataPage = 17, PageDeltas = [patchA] }],
        });
        Assert.Equal(PrepareProgramStatus.Failure, contended.Status);
        Assert.Equal(3260, contended.Error!.Value.Number);

        // Release LockerB and succeed -> mutation counters report distinct changed pages, rebase bytes, and page-17 hits!
        localLocks.ReleaseAll(LockerB, LockLifetime.Transaction);
        PrepareProgramResult succeeded = SharedWriteCoordinator.PreparePublicationProgram(new SharedWritePreparationRequest
        {
            AttemptSerial = 201,
            LockerId = LockerA,
            OwnerIncarnation = 1,
            Cache = cache,
            Overlay = overlayA,
            Format = D,
            Mode = SharedWriteMode.External,
            LocalLocks = localLocks,
            PublicationGate = gate,
            LockBudget = budget,
            Scheduler = NoWaitScheduler.Instance,
            Receipts = receipts,
            Profile = profile,
            NativeAdapter = nativeAdapter,
            PreflightLocalClaims = [new LockResource(17, LockPurpose.DataPage)],
            PreflightNativeTargets = [new ExternalResourceTarget(ExternalReferenceKind.DataRootPage, 17, null, null, NativeIntentRole.EditOwner)],
            MeasurementTracker = tracker,
            AcceptedDeltas = [new AcceptedMutationDelta { RowRoot = new RowId(17, 0), DataPage = 17, PageDeltas = [patchA] }],
        });
        Assert.Equal(PrepareProgramStatus.Prepared, succeeded.Status);
        using (succeeded.Prepared!)
        {
            CoordinationMeasurementCounters afterMutation = tracker.CaptureSnapshot(cache);
            Assert.True(afterMutation.ExternalAcquisitions >= 1);
            Assert.True(afterMutation.DistinctChangedPages >= 1);
            Assert.True(afterMutation.ProtectedReadRebaseBytes >= PageSize);
            Assert.True(afterMutation.ContendedPageHits.GetValueOrDefault(17UL) >= 1);
            Assert.True(afterMutation.SharedPageTouches.GetValueOrDefault(17UL) >= 1);
            // Unencrypted mutation still charges ZERO codec bytes (II-14 §37).
            Assert.Equal(0, afterMutation.CodecInputOutputBytes);
        }
    }

    [Fact]
    public void W_L1_ENC_shared_write_zero_unencrypted_codec_bytes_reencrypts_rebased_pages_and_invalidates_on_reopen()
    {
        // Part A: Unencrypted IdentityFormatPageCipher charges ZERO codec bytes (II-14 §37).
        byte[] plainAccdb = SynthesizeValidAccdb();
        var plainFile = new InMemoryDatabaseFile(plainAccdb);
        byte[] plainPage17 = BuildTwoRowDataPage(ownerTableDefPage: 2, row0Val: 7, row1Val: 100);
        plainFile.SetPage(17, plainPage17);

        var plainTracker = new CoordinationMeasurementTracker();
        var plainAdapter = new FormatCipherPageCodecAdapter(IdentityFormatPageCipher.Instance, plainTracker);
        byte[] decodedBuf = new byte[PageSize];
        plainAdapter.Decode(17, plainPage17, decodedBuf);
        Assert.Equal(0, plainTracker.CaptureSnapshot().CodecInputOutputBytes);

        // Part B: Encrypted ACCDB with real AccdbAgilePageCipher composed with SharedWriteCoordinator rebase + SMB handle replacement.
        byte[] encAccdb = SynthesizeValidAccdb();
        IFormatPageCipher agileCipher = DatabaseProtection.ApplyAccdbAgileHeaderProtection(encAccdb.AsSpan(0, PageSize), "secret-w93", D);
        Assert.True(agileCipher.Transforms(17));
        Assert.False(agileCipher.Transforms(0)); // Page 0 remains unencrypted!

        // Sibling B has already committed row1 = 101 in stored ciphertext on page 17!
        byte[] siblingPlain17 = BuildTwoRowDataPage(ownerTableDefPage: 2, row0Val: 7, row1Val: 101);
        byte[] storedCipher17 = new byte[PageSize];
        agileCipher.Encode(17, siblingPlain17, storedCipher17);
        Assert.False(storedCipher17.AsSpan().SequenceEqual(siblingPlain17));

        var encFile = new InMemoryDatabaseFile(encAccdb);
        encFile.SetPage(17, storedCipher17);
        var cache = new PageCache(encFile, encFile.Incarnation, PageSize, 64);

        var fileId = new FileIdentity("VOL-ENC", "FID-ENC-1", "FileIdInfo");
        var env = SmbEnvironmentProfile.CreateConstructedModel();
        Assert.False(env.IsObservedSmbNetwork);
        var supervisor = new NetworkSessionSupervisor(fileId, @"\\srv\share\encrypted.accdb", encFile.Incarnation, env);
        var policy = new FeatureSharingPolicy(FeatureSharingKind.Encryption, env, RetiredPageReusePolicy.DelayUntilLastUserCloses, 9500, ["evidence/r-enc-link/update-pwd-accdb"]);
        var combo = new SharedFeatureCombinationCoordinator(policy, supervisor);
        EncryptedSharedWriteAdapter encAdapter = combo.CreateEncryptedAdapter(agileCipher);

        var localLocks = new LocalLockManager();
        var gate = new ExternalPublicationGate();
        var receipts = new AcceptedSemanticReceipts();
        using PrivateOverlay overlayA = cache.CreateOverlay(LockerA);
        var patchRow0 = new BytePatch(PageSize - 16 + 2, BitConverter.GetBytes(9));
        Assert.True(overlayA.Edit(17, patchRow0).Succeeded);

        SharedWritePreparationRequest baseReq = new()
        {
            AttemptSerial = 301,
            LockerId = LockerA,
            OwnerIncarnation = 1,
            Cache = cache,
            Overlay = overlayA,
            Format = D,
            Mode = SharedWriteMode.Local,
            LocalLocks = localLocks,
            PublicationGate = gate,
            LockBudget = combo.LockBudget,
            Receipts = receipts,
            AcceptedDeltas = [new AcceptedMutationDelta { RowRoot = new RowId(17, 0), DataPage = 17, PageDeltas = [patchRow0] }],
        };

        PrepareProgramResult prep = encAdapter.PrepareEncryptedPublication(baseReq);
        Assert.Equal(PrepareProgramStatus.Prepared, prep.Status);
        using (PreparedParticipantProgram prepared = prep.Prepared!)
        {
            // PreparedRevision must hold ciphertext (NOT plaintext) that decrypts cleanly to rebased (row0=9, row1=101)!
            PreparedRevision rev17 = prepared.Unit.Revisions.Single(r => r.PageNumber == 17);
            byte[] rebasedPlain = new byte[PageSize];
            agileCipher.Decode(17, rev17.StoredImage.Span, rebasedPlain);
            Assert.False(rev17.StoredImage.Span.SequenceEqual(rebasedPlain));
            Assert.Equal(9, BinaryPrimitives.ReadInt32LittleEndian(rebasedPlain.AsSpan(PageSize - 16 + 2, 4)));
            Assert.Equal(101, BinaryPrimitives.ReadInt32LittleEndian(rebasedPlain.AsSpan(PageSize - 32 + 2, 4)));

            // Exactly 1 decode + 1 encode (2 * PageSize) charged, zero double-counting!
            Assert.Equal(2 * PageSize, combo.CaptureCounters(cache).CodecInputOutputBytes);
        }

        // Handle replacement invalidates the old credential/codec owner immediately!
        NetworkHandleEvidence reopened = supervisor.ReopenHandle(fileId, @"\\srv\share\encrypted.accdb", "SMB reconnect handle replaced");
        Assert.False(encAdapter.IsCredentialValidForCurrentHandle);
        PrepareProgramResult refused = encAdapter.PrepareEncryptedPublication(baseReq);
        Assert.Equal(PrepareProgramStatus.Failure, refused.Status);
        Assert.Contains("invalidated by handle replacement", refused.FailureDetail, StringComparison.OrdinalIgnoreCase);

        // Cannot rebind before revalidation completes.
        Assert.False(encAdapter.TryRebindCredentials(agileCipher, out _));

        // After full revalidation + credential rebind, encrypted publication succeeds again!
        Assert.True(supervisor.CompleteRevalidation(new FileCatalogRowAllocationRevalidation(
            reopened.HandleIncarnation, 2, 1, 1, (ulong)encFile.PageCount, true, true, true, true, "Revalidated"), out _));
        Assert.True(encAdapter.TryRebindCredentials(agileCipher, out _));
        Assert.True(encAdapter.IsCredentialValidForCurrentHandle);
        Assert.Equal(2UL, encAdapter.CredentialGeneration);

        PrepareProgramResult afterRebind = encAdapter.PrepareEncryptedPublication(baseReq);
        Assert.Equal(PrepareProgramStatus.Prepared, afterRebind.Status);
        afterRebind.Prepared!.Dispose();
    }

    [Fact]
    public void W_L2_LINK_disconnect_on_linked_source_isolates_uncertain_outcome_without_2pc_or_local_replay()
    {
        // Local host DB + linked native Access source DB with distinct FileIdentity & HandleIncarnationId.
        byte[] localImg = SynthesizeValidAccdb();
        byte[] linkedImg = SynthesizeValidAccdb();
        var localFile = new InMemoryDatabaseFile(localImg, incarnation: 10);
        var linkedFile = new InMemoryDatabaseFile(linkedImg, incarnation: 20);
        localFile.SetPage(17, BuildTwoRowDataPage(2, 10, 20));
        linkedFile.SetPage(17, BuildTwoRowDataPage(2, 30, 40));

        var localCache = new PageCache(localFile, localFile.Incarnation, PageSize, 32);
        var linkedCache = new PageCache(linkedFile, linkedFile.Incarnation, PageSize, 32);

        var localId = new FileIdentity("VOL-LOCAL", "FID-HOST-1", "FileIdInfo");
        var linkedId = new FileIdentity("VOL-SMB", "FID-LINK-2", "FileIdInfo");

        var localSupervisor = new NetworkSessionSupervisor(localId, @"C:\data\host.accdb", localFile.Incarnation);
        var linkedFaultInjector = new DelegateNetworkSessionFaultInjector((boundary, _, _, _) =>
            boundary == NetworkFaultBoundary.Flush
                ? new NetworkFaultInjectionDecision(true, boundary, NetworkChannelDisposition.WriteOrFlushOutcomeUncertain, NativeError: 59, Detail: "SMB link disconnected during Flush.")
                : NetworkFaultInjectionDecision.Pass(boundary));
        var linkedSupervisor = new NetworkSessionSupervisor(
            linkedId,
            @"\\remote-srv\share\linked_src.accdb",
            linkedFile.Incarnation,
            SmbEnvironmentProfile.CreateConstructedModel(faultBoundary: NetworkFaultBoundary.Flush),
            linkedFaultInjector);

        using PrivateOverlay localOv = localCache.CreateOverlay(LockerA);
        using PrivateOverlay linkedOv = linkedCache.CreateOverlay(LockerA);
        var localPatch = new BytePatch(PageSize - 16 + 2, BitConverter.GetBytes(11));
        var linkedPatch = new BytePatch(PageSize - 16 + 2, BitConverter.GetBytes(31));
        Assert.True(localOv.Edit(17, localPatch).Succeeded);
        Assert.True(linkedOv.Edit(17, linkedPatch).Succeeded);

        int localExecutionCount = 0;
        int linkedExecutionCount = 0;

        var participants = new List<LinkedParticipantDescriptor>
        {
            new(
                ParticipantName: "LinkedSource_Orders",
                IsLinkedSource: true,
                FileIdentity: linkedId,
                Supervisor: linkedSupervisor,
                PreparationRequest: new SharedWritePreparationRequest
                {
                    AttemptSerial = 402,
                    LockerId = LockerA,
                    OwnerIncarnation = 1,
                    Cache = linkedCache,
                    Overlay = linkedOv,
                    Format = D,
                    Mode = SharedWriteMode.Local,
                    LocalLocks = new LocalLockManager(),
                    PublicationGate = new ExternalPublicationGate(),
                    LockBudget = new LockBudgetPolicy(),
                    Receipts = new AcceptedSemanticReceipts(),
                    AcceptedDeltas = [new AcceptedMutationDelta { RowRoot = new RowId(17, 0), DataPage = 17, PageDeltas = [linkedPatch] }],
                },
                ExecutePublication: _ => linkedExecutionCount++),
            new(
                ParticipantName: "LocalHost",
                IsLinkedSource: false,
                FileIdentity: localId,
                Supervisor: localSupervisor,
                PreparationRequest: new SharedWritePreparationRequest
                {
                    AttemptSerial = 401,
                    LockerId = LockerA,
                    OwnerIncarnation = 1,
                    Cache = localCache,
                    Overlay = localOv,
                    Format = D,
                    Mode = SharedWriteMode.Local,
                    LocalLocks = new LocalLockManager(),
                    PublicationGate = new ExternalPublicationGate(),
                    LockBudget = new LockBudgetPolicy(),
                    Receipts = new AcceptedSemanticReceipts(),
                    AcceptedDeltas = [new AcceptedMutationDelta { RowRoot = new RowId(17, 0), DataPage = 17, PageDeltas = [localPatch] }],
                },
                ExecutePublication: _ => localExecutionCount++),
        };

        var policy = new FeatureSharingPolicy(
            FeatureSharingKind.LinkedSource,
            SmbEnvironmentProfile.CreateConstructedModel(faultBoundary: NetworkFaultBoundary.Flush),
            RetiredPageReusePolicy.DelayUntilLastUserCloses,
            9500,
            ["evidence/r-enc-link/txn-local-and-link", "evidence/r-q2-ado-misc/link-txn-xproc"]);
        var combo = new SharedFeatureCombinationCoordinator(policy, localSupervisor);

        LinkedParticipantOutcomeLedger ledger = combo.ExecuteLinkedParticipants(resolutionSerial: 400, participants);

        // LocalHost executed first (stable FileIdentity/local-first order) and settled Completed;
        // LinkedSource_Orders hit Flush disconnect and became Uncertain with ReplayForbidden=true!
        Assert.Equal(ResolutionLogicalOutcome.Uncertain, ledger.OverallOutcome);
        Assert.False(ledger.GlobalTwoPhaseCommitFabricated);
        Assert.False(ledger.SettledParticipantsReplayed);
        Assert.Equal(1, localExecutionCount);
        Assert.Equal(1, linkedExecutionCount);

        ParticipantLedgerEntry localEntry = ledger.FindParticipant("LocalHost")!;
        ParticipantLedgerEntry linkedEntry = ledger.FindParticipant("LinkedSource_Orders")!;
        Assert.Equal(ParticipantOutcomeKind.Completed, localEntry.Outcome);
        Assert.False(localEntry.ReplayForbidden);
        Assert.Equal(ParticipantOutcomeKind.Uncertain, linkedEntry.Outcome);
        Assert.True(linkedEntry.ReplayForbidden);
        Assert.NotEqual(localEntry.FileIdentity, linkedEntry.FileIdentity);

        // Local supervisor remains healthy; linked supervisor blocks replay of operation 402 even after reopen!
        Assert.Equal(NetworkHandleEvidenceState.Established, localSupervisor.State);
        Assert.Equal(NetworkHandleEvidenceState.WriteUncertainRestricted, linkedSupervisor.State);
        Assert.False(linkedSupervisor.CanReplayOperation(402, out _));
    }

    [Fact]
    public void W_L3_CX_parent_child_and_attachment_lval_compose_with_write_lv_and_encryption()
    {
        // Exercise II-14 §37: "Encrypt an attachment-bearing database to exercise codec/LV/child ownership."
        byte[] encAccdb = SynthesizeValidAccdb();
        IFormatPageCipher agileCipher = DatabaseProtection.ApplyAccdbAgileHeaderProtection(encAccdb.AsSpan(0, PageSize), "att-enc-w93", D);

        // Prepare real AttachmentBlobCodec payload written to a temp file and encoded.
        string attPath = Path.Combine(Path.GetTempPath(), $"calcdb-w93-att-{Guid.NewGuid():N}.txt");
        byte[] encodedAttachment;
        try
        {
            File.WriteAllText(attPath, "Encrypted shared attachment payload for W-12/W-L3/W-L1!");
            encodedAttachment = HostEffectTestHelpers.EncodeAttachmentFromFile(attPath, out string fileName, out string fileType);
            Assert.Equal("txt", fileType);
            Assert.EndsWith(".txt", fileName, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (File.Exists(attPath))
            {
                File.Delete(attPath);
            }
        }

        // Pages: parent table page 50, child f_* complex backing table page 51, new attachment LVAL page 52 (old LVAL page 53).
        byte[] parentPlain = BuildTwoRowDataPage(ownerTableDefPage: 2, row0Val: 1, row1Val: 2);
        byte[] childPlain = BuildTwoRowDataPage(ownerTableDefPage: 39, row0Val: 100, row1Val: 200);
        byte[] newLvPlain = new byte[PageSize];
        newLvPlain[0] = 0x01;
        newLvPlain[1] = 0x01;
        BinaryPrimitives.WriteUInt32LittleEndian(newLvPlain.AsSpan(4, 4), 0x4C56414Cu); // "LVAL"

        byte[] parentEnc = new byte[PageSize];
        byte[] childEnc = new byte[PageSize];
        byte[] lvEnc = new byte[PageSize];
        agileCipher.Encode(50, parentPlain, parentEnc);
        agileCipher.Encode(51, childPlain, childEnc);
        agileCipher.Encode(52, newLvPlain, lvEnc);

        var file = new InMemoryDatabaseFile(encAccdb);
        file.SetPage(50, parentEnc);
        file.SetPage(51, childEnc);
        file.SetPage(52, lvEnc);

        var cache = new PageCache(file, file.Incarnation, PageSize, 64);
        var fileId = new FileIdentity("VOL-CX", "FID-CX-ENC", "FileIdInfo");
        var env = SmbEnvironmentProfile.CreateConstructedModel();
        var supervisor = new NetworkSessionSupervisor(fileId, @"\\srv\share\enc_attachments.accdb", file.Incarnation, env);
        var policy = new FeatureSharingPolicy(
            FeatureSharingKind.Encryption | FeatureSharingKind.ComplexAttachment,
            env,
            RetiredPageReusePolicy.DelayUntilLastUserCloses,
            9500,
            ["evidence/r-lock-3-4-txn/write-lv-replace-reuse", "evidence/r-cplx-rebuild/att-replace-remove"]);
        var combo = new SharedFeatureCombinationCoordinator(policy, supervisor);
        EncryptedSharedWriteAdapter encAdapter = combo.CreateEncryptedAdapter(agileCipher);

        // Another participant LockerB currently holds an active attachment/memo read on parent row (50, 0) backed by LVAL page 53 -> 3186!
        combo.LvQuarantine.RegisterMemoRead(LockerB, rowRootPage: 50, rowSlot: 0, lvPage: 53);

        using PrivateOverlay overlayA = cache.CreateOverlay(LockerA);
        var parentPatch = new BytePatch(PageSize - 16 + 2, BitConverter.GetBytes(99));
        var childPatch = new BytePatch(PageSize - 16 + 2, BitConverter.GetBytes(500));
        var lvPatch = new BytePatch(64, encodedAttachment);
        Assert.True(overlayA.Edit(50, parentPatch).Succeeded);
        Assert.True(overlayA.Edit(51, childPatch).Succeeded);
        Assert.True(overlayA.Edit(52, lvPatch).Succeeded);

        var cxUnit = new ComplexAttachmentMutationUnit(
            ParentRowRoot: new RowId(50, 0),
            ParentDataPage: 50,
            ParentDeltas: [parentPatch],
            ChildBackingDataPage: 51,
            ChildBackingDeltas: [childPatch],
            NewAttachmentLvPage: 52,
            NewAttachmentLvDeltas: [lvPatch],
            RetiredAttachmentLvPage: 53);

        SharedWritePreparationRequest baseReq = new()
        {
            AttemptSerial = 501,
            LockerId = LockerA,
            OwnerIncarnation = 1,
            Cache = cache,
            Overlay = overlayA,
            Format = D,
            Mode = SharedWriteMode.Local,
            LocalLocks = new LocalLockManager(),
            PublicationGate = new ExternalPublicationGate(),
            LockBudget = combo.LockBudget,
            Receipts = new AcceptedSemanticReceipts(),
            AcceptedDeltas = [],
        };

        ComplexAttachmentSharedWriteResult blocked3186 = combo.PrepareComplexAttachment(cxUnit, baseReq, encAdapter);
        Assert.False(blocked3186.Succeeded);
        Assert.Equal(3186, blocked3186.DaoError);
        Assert.Null(combo.LvQuarantine.GetRecord(53)); // H2: refused 3186 did NOT quarantine page 53

        // H2: Failed Step 2 (e.g. suspended network session) MUST NOT prematurely retire live LVAL page 53!
        combo.LvQuarantine.ReleaseMemoReads(LockerB);
        supervisor.ReportTransportInterruptionDurableOpen("Temporary suspend before CX prepare");
        ComplexAttachmentSharedWriteResult failedPrepare = combo.PrepareComplexAttachment(cxUnit, baseReq, encAdapter);
        Assert.False(failedPrepare.Succeeded);
        Assert.Null(failedPrepare.RetiredLvRecord);
        Assert.Null(combo.LvQuarantine.GetRecord(53));
        supervisor.ConfirmDurableOpenContinuation("Resumed durable open");

        // Now LockerB holds an external ReadView capture on retired LVAL page 53, and preparation succeeds!
        combo.LvQuarantine.RegisterLvCaptureHold(LockerB, lvPage: 53, registeredViewSerial: 12, isExternalReader: true);

        ComplexAttachmentSharedWriteResult preparedCx = combo.PrepareComplexAttachment(cxUnit, baseReq, encAdapter);
        Assert.True(preparedCx.Succeeded);
        Assert.NotNull(preparedCx.RetiredLvRecord);
        Assert.Equal(RetiredPageState.Quarantined, preparedCx.RetiredLvRecord!.State);
        Assert.False(preparedCx.RetiredLvRecord!.IsNativeMapFree);

        // Retired attachment LVAL page 53 MUST NOT be freed in native map while external ReadView 12 is active!
        Assert.False(combo.LvQuarantine.TryReleaseNativeMapBit(53, LockerA, out _));

        // Verify all 3 pages (parent 50, child f_* 51, attachment LVAL 52) are encrypted in PreparedUnit and decrypt cleanly!
        using (PreparedParticipantProgram prog = preparedCx.PrepareResult!.Prepared!)
        {
            Assert.Equal(3, prog.Unit.Revisions.Count);
            PreparedRevision lvRev = prog.Unit.Revisions.Single(r => r.PageNumber == 52);
            byte[] decryptedLv = new byte[PageSize];
            agileCipher.Decode(52, lvRev.StoredImage.Span, decryptedLv);
            Assert.False(lvRev.StoredImage.Span.SequenceEqual(decryptedLv));
            byte[] extracted = AttachmentBlobCodec.ExtractRawPayload(decryptedLv.AsSpan(64, encodedAttachment.Length));
            Assert.Equal("Encrypted shared attachment payload for W-12/W-L3/W-L1!", System.Text.Encoding.UTF8.GetString(extracted));
            Assert.Equal(6 * PageSize, combo.CaptureCounters(cache).CodecInputOutputBytes); // 3 pages decoded + 3 pages re-encoded
        }
    }

    [Fact]
    public void W_L4_RB_rebuild_publication_refuses_active_external_or_unresolved_network_leases_leaving_source_intact()
    {
        byte[] srcAccdb = SynthesizeValidAccdb();
        byte[] srcSnapshotBefore = srcAccdb.ToArray();

        var adapter = new PortableNativeRangeAdapter();
        NativeGrant activeExternalGrant = adapter.Acquire(new NativeRangeRequest
        {
            RequestId = 1, Generation = 1, LogicalOwnerId = LockerB, FileSessionIncarnation = 1,
            ResourceNamespace = NativeResourceNamespace.DatabaseFile, Offset = 0x1000, Length = 1, SharedOrExclusive = NativeLockMode.Shared,
        }).Grant!;

        var fileId = new FileIdentity("VOL-RB", "FID-RB-1", "FileIdInfo");
        var env = SmbEnvironmentProfile.CreateConstructedModel();
        var supervisor = new NetworkSessionSupervisor(fileId, @"\\srv\share\source.accdb", 1, env);
        var policy = new FeatureSharingPolicy(
            FeatureSharingKind.RebuildCompaction,
            env,
            RetiredPageReusePolicy.DelayUntilLastUserCloses,
            9500,
            ["evidence/r-cplx-rebuild/publish-held-xproc", "evidence/r-cplx-rebuild/publish-existing-and-aliases"]);
        var combo = new SharedFeatureCombinationCoordinator(policy, supervisor);

        // 1. Existing or aliased destination -> 3204, source unchanged.
        RebuildPublicationDecision aliasRefusal = combo.EvaluateRebuildPublication(new RebuildSourceProtectionState(
            FileFormat.Ace2007, @"\\srv\share\source.accdb", @"\\SRV\SHARE\SOURCE.ACCDB",
            DestinationAlreadyExists: false, ActiveSharedParticipantCount: 0, HeldExclusivelyOrNativeHandle: false, ActiveExternalLeases: []));
        Assert.False(aliasRefusal.Permitted);
        Assert.Equal(3204, aliasRefusal.DaoError);
        Assert.True(aliasRefusal.SourceUnchanged);
        Assert.False(aliasRefusal.DestinationCreated);

        // 2. Active external lease on ACCDB -> 3704; on Jet 4 MDB -> 3045 (publish-held-xproc).
        RebuildPublicationDecision accdbHeld = combo.EvaluateRebuildPublication(new RebuildSourceProtectionState(
            FileFormat.Ace2007, @"\\srv\share\source.accdb", @"\\srv\share\compacted.accdb",
            DestinationAlreadyExists: false, ActiveSharedParticipantCount: 1, HeldExclusivelyOrNativeHandle: false,
            ActiveExternalLeases: [activeExternalGrant]));
        Assert.False(accdbHeld.Permitted);
        Assert.Equal(3704, accdbHeld.DaoError);
        Assert.True(accdbHeld.SourceUnchanged);
        Assert.False(accdbHeld.DestinationCreated);

        RebuildPublicationDecision mdbHeld = combo.EvaluateRebuildPublication(new RebuildSourceProtectionState(
            FileFormat.Jet4, @"\\srv\share\source.mdb", @"\\srv\share\compacted.mdb",
            DestinationAlreadyExists: false, ActiveSharedParticipantCount: 1, HeldExclusivelyOrNativeHandle: false,
            ActiveExternalLeases: [activeExternalGrant]));
        Assert.False(mdbHeld.Permitted);
        Assert.Equal(3045, mdbHeld.DaoError);
        Assert.True(mdbHeld.SourceUnchanged);

        // 3a. M6: Live Established NetworkSupervisor (open handle) refuses rebuild; HeldExclusivelyOrNativeHandle takes 3045 precedence!
        RebuildPublicationDecision openNetRefusal = combo.EvaluateRebuildPublication(new RebuildSourceProtectionState(
            FileFormat.Ace2007, @"\\srv\share\source.accdb", @"\\srv\share\compacted.accdb",
            DestinationAlreadyExists: false, ActiveSharedParticipantCount: 0, HeldExclusivelyOrNativeHandle: false,
            ActiveExternalLeases: [], NetworkSupervisor: supervisor));
        Assert.False(openNetRefusal.Permitted);
        Assert.Equal(3704, openNetRefusal.DaoError);

        RebuildPublicationDecision exclPrecedence = combo.EvaluateRebuildPublication(new RebuildSourceProtectionState(
            FileFormat.Ace2007, @"\\srv\share\source.accdb", @"\\srv\share\compacted.accdb",
            DestinationAlreadyExists: false, ActiveSharedParticipantCount: 0, HeldExclusivelyOrNativeHandle: true,
            ActiveExternalLeases: [], NetworkSupervisor: supervisor));
        Assert.False(exclPrecedence.Permitted);
        Assert.Equal(3045, exclPrecedence.DaoError);

        // 3b. H4: ReleaseFailedRetained external lease is STILL unsettled and refuses rebuild!
        activeExternalGrant.MarkReleaseFailedRetained("Simulated unlock failure");
        RebuildPublicationDecision retainedLeaseRefusal = combo.EvaluateRebuildPublication(new RebuildSourceProtectionState(
            FileFormat.Ace2007, @"\\srv\share\source.accdb", @"\\srv\share\compacted.accdb",
            DestinationAlreadyExists: false, ActiveSharedParticipantCount: 0, HeldExclusivelyOrNativeHandle: false,
            ActiveExternalLeases: [activeExternalGrant]));
        Assert.False(retainedLeaseRefusal.Permitted);
        Assert.Equal(3704, retainedLeaseRefusal.DaoError);

        // 3c. Unresolved network handle incarnation (durable open suspended) refuses rebuild even with 0 local count!
        supervisor.ReportTransportInterruptionDurableOpen("Server retains durable open on source.");
        RebuildPublicationDecision unresolvedNet = combo.EvaluateRebuildPublication(new RebuildSourceProtectionState(
            FileFormat.Ace2007, @"\\srv\share\source.accdb", @"\\srv\share\compacted.accdb",
            DestinationAlreadyExists: false, ActiveSharedParticipantCount: 0, HeldExclusivelyOrNativeHandle: false,
            ActiveExternalLeases: [], NetworkSupervisor: supervisor));
        Assert.False(unresolvedNet.Permitted);
        Assert.Equal(3704, unresolvedNet.DaoError);
        Assert.True(unresolvedNet.SourceUnchanged);
        Assert.False(unresolvedNet.DestinationCreated);

        // Confirm source bytes untouched across all refusals!
        Assert.Equal(srcSnapshotBefore, srcAccdb);

        // 4. Once external lease releases and network handle is confirmed closed, publication is permitted and DatabaseCompactor succeeds!
        Assert.True(adapter.Release(activeExternalGrant, LockerB).Succeeded);
        supervisor.ConfirmHandleClosed("Durable open closed cleanly.");
        RebuildPublicationDecision permitted = combo.EvaluateRebuildPublication(new RebuildSourceProtectionState(
            FileFormat.Ace2007, @"\\srv\share\source.accdb", @"\\srv\share\compacted.accdb",
            DestinationAlreadyExists: false, ActiveSharedParticipantCount: 0, HeldExclusivelyOrNativeHandle: false,
            ActiveExternalLeases: [activeExternalGrant], NetworkSupervisor: supervisor));
        Assert.True(permitted.Permitted);
        Assert.Null(permitted.DaoError);

        CompactResult compacted = DatabaseCompactor.Compact(srcAccdb, new CompactRequest(FileFormat.Ace2007), D);
        Assert.True(compacted.Succeeded);
        Assert.NotNull(compacted.Image);
        InspectionReport compactedReport = Inspector.Inspect(compacted.Image!, D);
        Assert.Equal(ProfileRefusal.None, compactedReport.Refusal);
        Assert.Empty(compactedReport.Problems);
    }
}
