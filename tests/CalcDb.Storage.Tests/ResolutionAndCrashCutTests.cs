using System.Text.Json;

namespace CalcDb.Storage.Tests;

/// <summary>
/// Wave 52 Track 2 storage tests covering compiled live rollback, resolution-mode pin admission,
/// deferred release ordering, flush survival evidence, and crash-cut enumeration/export
/// (II-08 §§16–19, §23, T-TXN-23, T-TXN-24, T-TXN-31, T-TXN-33, T-TXN-34, T-TXN-36, T-TXN-38, T-TXN-39, T-LOCK-56, T-LOCK-65).
/// </summary>
public sealed class ResolutionAndCrashCutTests
{
    private const int PageSize = 4096;
    private static readonly LockerId LockerA = new(1);
    private static readonly LockerId LockerB = new(2);

    [Fact]
    public void T_TXN_31_CompileLiveRollbackProgram_and_ResolveLiveRollback_lifts_NeedsResolution_and_preserves_other_work()
    {
        var file = new ControlledFile(PageSize);
        var cache = new PageCache(file, 1, PageSize, 16);
        cache.NoteExtent(file.Extent / PageSize);

        // Locker B commits page 20 first — this committed work must remain untouched after Locker A's live rollback.
        PrivateOverlay bCommit = cache.CreateOverlay(LockerB);
        Assert.True(bCommit.Edit(20, new WholePage(Filled(0xB2))).Succeeded);
        Assert.True(cache.Publish(bCommit, file, PublicationOptions.Default).Succeeded);
        bCommit.Dispose();

        // Locker A edits pages 17 and 18, then hits an I/O failure on page 18 mid-program.
        file.FailWrites = page => page == 18;
        PrivateOverlay a = cache.CreateOverlay(LockerA);
        Assert.True(a.Edit(17, new WholePage(Filled(0xA1))).Succeeded);
        Assert.True(a.Edit(18, new WholePage(Filled(0xA2))).Succeeded);

        PublicationAttempt attempt = cache.BeginPublication(a).Attempt!;
        var options = new PublicationOptions { RetainBeforeImages = true };
        Assert.True(attempt.PrepareToDetached(retainBeforeImages: true).Succeeded);
        PublicationOutcome writeOutcome = attempt.Write(file, options);
        Assert.False(writeOutcome.Succeeded);
        Assert.Equal(PublicationStep.NeedsResolution, attempt.Step);
        Assert.True(All(file.Page(17), 0xA1)); // page 17 already reached the file

        // Compile and verify live rollback targets only A's touched pages (17, 18), not Locker B's page 20.
        ProgramCompilation compiled = cache.CompileLiveRollbackProgram(attempt);
        Assert.True(compiled.Succeeded);
        NativeProgram rbProgram = compiled.Program!;
        ulong[] rbPages = rbProgram.Effects
            .Where(e => e.Kind == EffectKind.Transfer)
            .Select(e => e.FileRange.Start / PageSize)
            .OrderBy(p => p)
            .ToArray();
        Assert.Equal(new ulong[] { 17, 18 }, rbPages);

        // Clear fault and resolve live rollback.
        file.FailWrites = _ => false;
        PublicationOutcome rbOutcome = cache.ResolveLiveRollback(attempt, file);
        Assert.True(rbOutcome.Succeeded);
        Assert.Equal(PublicationStep.RolledBack, attempt.Step);
        Assert.NotNull(attempt.LatestRollbackProgram);
        Assert.True(attempt.LatestRollbackOutcome?.Completed);

        // Before-images are restored; Locker B's page 20 is untouched; new ReadViews & subsequent publishes work cleanly.
        Assert.True(All(file.Page(17), ControlledFile.Marker(17)));
        Assert.True(All(file.Page(18), ControlledFile.Marker(18)));
        Assert.True(All(file.Page(20), 0xB2));

        using (ReadView after = cache.RegisterView().View!)
        {
            using PagePin p17 = after.Pin(17).Pin!;
            using PagePin p18 = after.Pin(18).Pin!;
            using PagePin p20 = after.Pin(20).Pin!;
            Assert.True(All(p17.Bytes, ControlledFile.Marker(17)));
            Assert.True(All(p18.Bytes, ControlledFile.Marker(18)));
            Assert.True(All(p20.Bytes, 0xB2));
        }

        // Subsequent transaction publishes cleanly now that NeedsResolution was lifted.
        a.Dispose();
        PrivateOverlay a2 = cache.CreateOverlay(LockerA);
        Assert.True(a2.Edit(17, new WholePage(Filled(0xC3))).Succeeded);
        Assert.True(cache.Publish(a2, file, PublicationOptions.Default).Succeeded);
        Assert.True(All(file.Page(17), 0xC3));
        a2.Dispose();
        Conservation.Settled(cache);
    }

    [Fact]
    public void T_TXN_31_T_TXN_34_ResolveLiveRollback_after_Stop_HandedOff_completes_and_retains_on_failure()
    {
        var file = new ControlledFile(PageSize);
        var cache = new PageCache(file, 1, PageSize, 16);
        cache.NoteExtent(file.Extent / PageSize);
        PrivateOverlay a = cache.CreateOverlay(LockerA);
        Assert.True(a.Edit(17, new WholePage(Filled(0xAA))).Succeeded);
        Assert.True(a.Edit(18, new WholePage(Filled(0xBB))).Succeeded);

        // Stop on page 18 with CancelDecision.Stop -> HandedOff + NeedsResolution.
        using var cts = new CancellationTokenSource();
        file.BeforeOverwrite = page =>
        {
            if (page == 17)
            {
                cts.Cancel();
            }
        };
        var options = new PublicationOptions
        {
            RetainBeforeImages = true,
            Classify = _ => CancelDecision.Stop("caller cancelled at boundary"),
            Cancellation = cts.Token,
        };
        PublicationAttempt attempt = cache.BeginPublication(a).Attempt!;
        Assert.True(attempt.PrepareToDetached(retainBeforeImages: true).Succeeded);
        Assert.False(attempt.Write(file, options).Succeeded);
        Assert.Equal(PublicationStep.NeedsResolution, attempt.Step);
        Assert.Equal(NativeOutcomeKind.HandedOff, attempt.Outcome?.Kind);
        file.BeforeOverwrite = null;

        // Fail rollback itself on page 17: NeedsResolution MUST stay raised and rollback's own receipt preserved.
        file.FailWrites = page => page == 17;
        PublicationOutcome failedRb = cache.ResolveLiveRollback(attempt, file);
        Assert.False(failedRb.Succeeded);
        Assert.Equal(PublicationStep.NeedsResolution, attempt.Step);
        Assert.NotNull(attempt.LatestRollbackProgram);
        Assert.False(attempt.LatestRollbackOutcome?.Completed);
        Assert.Single(attempt.RollbackHistory);
        Assert.Equal(ViewFailureKind.Restricted, cache.RegisterView().Failure);

        // Clear fault and retry rollback — skips already-settled pages and completes page 17 cleanly.
        file.FailWrites = _ => false;
        PublicationOutcome secondRb = cache.ResolveLiveRollback(attempt, file);
        Assert.True(secondRb.Succeeded);
        Assert.Equal(PublicationStep.RolledBack, attempt.Step);
        Assert.Equal(2, attempt.RollbackHistory.Count);
        Assert.True(attempt.LatestRollbackOutcome?.Completed);
        Assert.True(All(file.Page(17), ControlledFile.Marker(17)));
        Assert.True(All(file.Page(18), ControlledFile.Marker(18)));

        using (ReadView ok = cache.RegisterView().View!)
        {
            Assert.NotNull(ok);
        }
        a.Dispose();
        Conservation.Settled(cache);
    }

    [Fact]
    public void T_TXN_31_CompileLiveRollbackProgram_truncates_appended_extent_and_preserves_MAP_AFTER_order()
    {
        var file = new ControlledFile(PageSize) { Extent = PageSize * 20UL };
        var cache = new PageCache(file, 1, PageSize, 16);
        cache.NoteExtent(20);
        PrivateOverlay a = cache.CreateOverlay(LockerA);
        Assert.True(a.Edit(1, new WholePage(Filled(0x11))).Succeeded);  // Map page
        Assert.True(a.Edit(12, new WholePage(Filled(0x22))).Succeeded); // Data page
        Assert.True(a.Edit(20, new WholePage(Filled(0x33))).Succeeded); // Appended page 20 -> extent 21 pages

        // Fail flush after transfers so all pages and extent growth ran and MAP-AFTER + TargetExtent rollback are compiled.
        file.FailFlush = true;
        ProgramPolicy forced = ProgramPolicy.CrashOrderData with { FinalFlush = true, ExistingOrder = ProgramPolicy.MapAfterOrder };
        var roles = new Dictionary<ulong, PageRole>
        {
            [1] = PageRole.Map,
            [12] = PageRole.Data,
            [20] = PageRole.Data,
        };
        var options = new PublicationOptions { Policy = forced, Roles = roles, RetainBeforeImages = true };
        PublicationAttempt attempt = cache.BeginPublication(a).Attempt!;
        Assert.True(attempt.PrepareToDetached(retainBeforeImages: true).Succeeded);
        Assert.False(attempt.Write(file, options).Succeeded);
        Assert.Equal(PublicationStep.NeedsResolution, attempt.Step);
        Assert.Equal((ulong)PageSize * 21UL, file.Extent);

        ProgramCompilation compiled = cache.CompileLiveRollbackProgram(attempt, forced, file.Extent);
        Assert.True(compiled.Succeeded);
        NativeProgram rb = compiled.Program!;

        // ResizeExtent (truncate back to 20 pages) must exist and come AFTER transfers, with Data restored before Map (MAP-AFTER).
        int dataIdx = -1;
        int mapIdx = -1;
        int truncateIdx = -1;
        int lastTransferIdx = -1;
        for (int i = 0; i < rb.Effects.Count; i++)
        {
            if (rb.Effects[i].Kind == EffectKind.ResizeExtent)
            {
                truncateIdx = i;
            }
            else if (rb.Effects[i].Kind == EffectKind.Transfer)
            {
                lastTransferIdx = i;
                ulong pg = rb.Effects[i].FileRange.Start / PageSize;
                if (pg == 12)
                {
                    dataIdx = i;
                }
                else if (pg == 1)
                {
                    mapIdx = i;
                }
            }
        }
        Assert.True(dataIdx >= 0 && mapIdx > dataIdx);
        Assert.True(truncateIdx > lastTransferIdx && lastTransferIdx >= 0);

        file.FailFlush = false;
        Assert.True(cache.ResolveLiveRollback(attempt, file, forced).Succeeded);
        Assert.Equal((ulong)PageSize * 20UL, file.Extent);
        Assert.True(All(file.Page(1), ControlledFile.Marker(1)));
        Assert.True(All(file.Page(12), ControlledFile.Marker(12)));
        a.Dispose();
        Conservation.Settled(cache);
    }

    [Fact]
    public void T_TXN_33_NativeSurvivalEvidence_preserves_written_pages_across_failed_flush()
    {
        var file = new ControlledFile(PageSize);
        var cache = new PageCache(file, 1, PageSize, 8);
        cache.NoteExtent(file.Extent / PageSize);
        PrivateOverlay a = cache.CreateOverlay(LockerA);
        Assert.True(a.Edit(17, new WholePage(Filled(0xD4))).Succeeded);

        file.FailFlush = true;
        ProgramPolicy forced = ProgramPolicy.CrashOrderData with { FinalFlush = true };
        var options = new PublicationOptions { Policy = forced, RetainBeforeImages = true };
        PublicationAttempt attempt = cache.BeginPublication(a).Attempt!;
        Assert.True(attempt.PrepareToDetached(retainBeforeImages: true).Succeeded);
        PublicationOutcome outcome = attempt.Write(file, options);
        Assert.False(outcome.Succeeded);
        Assert.Equal(PublicationStep.NeedsResolution, attempt.Step);

        NativeSurvivalEvidence survival = NativeSurvivalEvidence.FromProgram(attempt.Program!, forceRequested: true);
        Assert.True(survival.HasNativeEffects);
        Assert.True(survival.RequiredFlushRequested);
        Assert.False(survival.RequiredFlushCompleted);
        Assert.True(survival.RequiredFlushFailed);
        Assert.Contains(survival.PageOutcomes, p => p.PageNumber == 17UL && p.Disposition == PageDisposition.HoldsRevision);
        Assert.True(All(file.Page(17), 0xD4));

        // Recording a reread observation retains earlier failed-flush evidence rather than clearing it.
        NativeSurvivalEvidence withReread = survival.WithRereadObservation("reread matched written bytes");
        Assert.True(withReread.RereadObserved);
        Assert.True(withReread.RequiredFlushFailed);
        Assert.False(withReread.RequiredFlushCompleted);

        // Explicit live rollback restores page 17 cleanly.
        file.FailFlush = false;
        Assert.True(cache.ResolveLiveRollback(attempt, file).Succeeded);
        Assert.True(All(file.Page(17), ControlledFile.Marker(17)));
        a.Dispose();
        Conservation.Settled(cache);
    }

    [Fact]
    public void T_TXN_36_T_LOCK_65_DeferredReleaseQueue_drains_after_hold_gate_and_latches_release()
    {
        var file = new ControlledFile(PageSize);
        var cache = new PageCache(file, 1, PageSize, 8);
        cache.NoteExtent(file.Extent / PageSize);
        PrivateOverlay a = cache.CreateOverlay(LockerA);
        Assert.True(a.Edit(17, new WholePage(Filled(0x5A))).Succeeded);

        PublicationAttempt attempt = cache.BeginPublication(a).Attempt!;
        attempt.DeferredReleases.Reserve(4);

        bool sawHoldClearedAndFreshViewSawNewBytes = false;
        attempt.DeferredReleases.Enqueue(() =>
        {
            // During deferred release (destructor / Release variant), the hold and publication gate MUST already be
            // released, so opening a fresh ReadView succeeds without deadlock/admission wait and sees 0x5A.
            ViewResult fresh = cache.RegisterView();
            Assert.True(fresh.Succeeded);
            using ReadView freshView = fresh.View!;
            using PagePin pin = freshView.Pin(17).Pin!;
            sawHoldClearedAndFreshViewSawNewBytes = All(pin.Bytes, 0x5A);
        });

        Assert.True(attempt.PrepareToDetached(retainBeforeImages: true).Succeeded);
        Assert.True(attempt.Write(file, new PublicationOptions { RetainBeforeImages = true }).Succeeded);
        Assert.False(sawHoldClearedAndFreshViewSawNewBytes);
        Assert.True(attempt.Publish().Succeeded);
        Assert.True(sawHoldClearedAndFreshViewSawNewBytes);
        Assert.Equal(0, attempt.DeferredReleases.Count);

        a.Dispose();
        Conservation.Settled(cache);
    }

    [Fact]
    public void T_LOCK_56_CloseOrdinaryAdmission_blocks_ordinary_pins_while_admitting_PinForResolution()
    {
        var file = new ControlledFile(PageSize);
        var cache = new PageCache(file, 1, PageSize, 8);
        cache.NoteExtent(file.Extent / PageSize);

        // Warm page 17 into cache, then close ordinary admission (Close handoff while active publication owns resolution).
        using (ReadView initial = cache.RegisterView().View!)
        {
            using PagePin warm = initial.Pin(17).Pin!;
        }

        ImageId page17 = cache.CurrentImage(17);
        cache.CloseOrdinaryAdmission();
        Assert.True(cache.IsOrdinaryAdmissionClosed);
        Assert.False(cache.IsClosed);

        // Ordinary Pin and RegisterView fail with SessionClosed, while reserved PinForResolution succeeds.
        Assert.Equal(PinFailureKind.SessionClosed, cache.Pin(page17).Failure);
        Assert.Equal(ViewFailureKind.SessionClosed, cache.RegisterView().Failure);

        PinResult resolutionPin = cache.PinForResolution(page17);
        Assert.True(resolutionPin.Succeeded);
        using PagePin resPin = resolutionPin.Pin!;
        Assert.True(All(resPin.Bytes, ControlledFile.Marker(17)));
    }

    [Fact]
    public void T_TXN_23_T_TXN_24_T_TXN_38_CrashCutExporter_enumerates_whole_page_fallback_and_torn_sector_cuts()
    {
        // Build a synthetic PreparedUnit over a 44-page initial image (pages 42 & 43 carry base bytes 4/6/8 pairs)
        // plus appended page 44, verifying WholePage (4/6/8 pairs), 8192->12288-style extension, fallback branch, and TornSector.
        byte[] baseImage = new byte[PageSize * 44];
        baseImage.AsSpan(PageSize * 42, PageSize).Fill(0x42);
        baseImage.AsSpan(PageSize * 43, PageSize).Fill(0x43);

        byte[] mid42 = Filled(0x62);
        byte[] final42 = Filled(0x82);
        byte[] final43 = Filled(0x83);
        byte[] final44 = Filled(0x94);

        var rev42Mid = new PreparedRevision(0, 42, mid42) { Role = PageRole.Data, Phase = 1 };
        var rev42Final = new PreparedRevision(1, 42, final42) { Previous = 0, Role = PageRole.Data, Phase = 2 };
        var rev43Final = new PreparedRevision(2, 43, final43) { Role = PageRole.Catalog, Phase = 2 };
        var rev44Append = new PreparedRevision(3, 44, final44) { Role = PageRole.Data, Initialize = true, Phase = 2 };

        var unit = new PreparedUnit(PageSize, [rev42Mid, rev42Final, rev43Final, rev44Append]);
        ProgramPolicy primaryPolicy = ProgramPolicy.CrashOrderData with { FinalFlush = true };
        ProgramPolicy[] branches =
        [
            primaryPolicy,
            ProgramPolicy.CrashOrderIndex with { FinalFlush = true },
            ProgramPolicy.CrashOrderRepeat,
        ];

        CrashCutEnumeration wholeAndFallbacks = CrashCutExporter.EnumerateBranches(
            baseImage,
            unit,
            branches,
            fileIncarnation: 1,
            model: CrashCutModel.Default);

        // Distinct pre-extent and post-ResizeExtent cuts exist across branches, and CrashOrderRepeat keeps phase-1 image 0x62 on page 42.
        Assert.Contains(wholeAndFallbacks.Cuts, c => c.Image.Length == PageSize * 44);
        Assert.Contains(wholeAndFallbacks.Cuts, c => c.Image.Length == PageSize * 45);
        Assert.Contains(wholeAndFallbacks.Cuts, c => c.StateKey.PolicyName == (ProgramPolicy.CrashOrderIndex with { FinalFlush = true }).Name);
        Assert.Contains(wholeAndFallbacks.Cuts, c => c.StateKey.PolicyName == ProgramPolicy.CrashOrderRepeat.Name
            && All(c.Image.AsSpan(PageSize * 42, PageSize), 0x62));

        // Torn-sector enumeration explicitly carries TearingAssumption & partial byte offsets (e.g., 512, 1536).
        NativeProgram primary = NativeProgram.Compile(unit, primaryPolicy, 1, (ulong)baseImage.Length).Program!;
        var tornModel = new CrashCutModel
        {
            IncludeTornSectorCuts = true,
            SectorSize = 512,
            TearOffsets = [512, 1536],
            AllowWholePageReordering = false,
        };
        CrashCutEnumeration tornEnum = CrashCutExporter.Enumerate(baseImage, primary, tornModel);
        int step42 = primary.Effects
            .Select((e, i) => (e, i))
            .First(x => x.e.Kind == EffectKind.Transfer && x.e.PageNumber == 42UL)
            .i;
        CrashCut torn512 = tornEnum.Cuts.First(c => c.StateKey.CutKind == "PartialTorn" && c.StateKey.PartialStepBytes is { Count: > 0 } dict && dict.TryGetValue(step42, out int b) && b == 512);
        CrashCut torn1536 = tornEnum.Cuts.First(c => c.StateKey.CutKind == "PartialTorn" && c.StateKey.PartialStepBytes is { Count: > 0 } dict && dict.TryGetValue(step42, out int b) && b == 1536);
        Assert.False(torn512.IsObservedAceOutcome);
        Assert.NotEmpty(torn512.TearingAssumption);
        Assert.True(All(torn512.Image.AsSpan(PageSize * 42, 512), 0x82));
        Assert.True(All(torn512.Image.AsSpan((PageSize * 42) + 512, PageSize - 512), 0x42));
        Assert.True(All(torn1536.Image.AsSpan(PageSize * 42, 1536), 0x82));
        Assert.True(All(torn1536.Image.AsSpan((PageSize * 42) + 1536, PageSize - 1536), 0x42));

        // After ResizeExtent before appended page transfer finishes, UndefinedRanges marks [44*PageSize, 45*PageSize);
        // once page 44 transfer completes, UndefinedRanges is narrowed/cleared cleanly.
        CrashCut postGrowBeforeTransfer = tornEnum.Cuts.First(c => c.StateKey.CutKind == "SubmissionPrefix" && c.StateKey.ProgramStep == 1);
        Assert.True(postGrowBeforeTransfer.HasUndefinedExtendedBytes);
        CrashCut finalCut = tornEnum.Cuts.First(c => c.StateKey.CutKind == "SubmissionPrefix" && c.StateKey.ProgramStep == primary.Effects.Count);
        Assert.False(finalCut.HasUndefinedExtendedBytes);
        Assert.Empty(finalCut.UndefinedRanges);
    }

    [Fact]
    public void T_TXN_39_CrashCutExporter_exports_deduplicated_cuts_with_live_rollback_and_manifest()
    {
        var file = new ControlledFile(PageSize) { Extent = PageSize * 20UL };
        var cache = new PageCache(file, 1, PageSize, 16);
        cache.NoteExtent(20);
        byte[] baseImage = new byte[PageSize * 20];
        for (ulong pg = 0; pg < 20; pg++)
        {
            baseImage.AsSpan((int)(pg * PageSize), PageSize).Fill(ControlledFile.Marker(pg));
        }

        PrivateOverlay a = cache.CreateOverlay(LockerA);
        Assert.True(a.Edit(17, new WholePage(Filled(0xE1))).Succeeded);
        Assert.True(a.Edit(18, new WholePage(Filled(0xE2))).Succeeded);

        file.FailWrites = page => page == 18;
        var options = new PublicationOptions { RetainBeforeImages = true };
        PublicationAttempt attempt = cache.BeginPublication(a).Attempt!;
        Assert.True(attempt.PrepareToDetached(retainBeforeImages: true).Succeeded);
        Assert.False(attempt.Write(file, options).Succeeded);

        NativeProgram forward = attempt.Program!;
        NativeProgram rollback = cache.CompileLiveRollbackProgram(attempt).Program!;

        var ctx = new CrashCutContext
        {
            WorkspaceIncarnation = 7,
            PublicationGeneration = 3,
            ActiveLockerIds = [1UL],
            ReturnPrepared = true,
            AdapterHandoff = false,
            CallerObservedReturn = false,
            OperationLabel = "TestRollback",
        };
        CrashCutEnumeration liveCuts = CrashCutExporter.EnumerateLiveRollback(
            baseImage,
            forward,
            interruptedAfterStepCount: 1,
            rollback,
            model: new CrashCutModel { AllowWholePageReordering = false },
            context: ctx);

        Assert.NotEmpty(liveCuts.Cuts);
        Assert.All(liveCuts.Cuts, c => Assert.True(c.StateKey.IsLiveRollback));

        // Verify distinct state keys do NOT collapse even if two cuts happen to have identical image bytes.
        int totalStateKeysInArtifacts = liveCuts.DistinctArtifacts.Sum(art => art.StateKeys.Count);
        Assert.Equal(liveCuts.Cuts.Count, totalStateKeysInArtifacts);

        string tempDir = Path.Combine(Path.GetTempPath(), "calcdb-crashcuts-" + Guid.NewGuid().ToString("N"));
        try
        {
            TestCrashCutExportResult manifest = CrashCutHostExportHelper.ExportToDirectory(liveCuts, tempDir);
            Assert.Equal(liveCuts.Cuts.Count, manifest.TotalStateCount);
            Assert.Equal(liveCuts.DistinctArtifacts.Count, manifest.DistinctImageCount);
            Assert.Equal(liveCuts.DistinctArtifacts.Count, manifest.ImageFiles.Count);
            Assert.True(File.Exists(manifest.ManifestPath));
            Assert.All(manifest.ImageFiles, path => Assert.True(File.Exists(path)));

            string json = File.ReadAllText(manifest.ManifestPath);
            using JsonDocument doc = JsonDocument.Parse(json);
            Assert.Equal(liveCuts.Cuts.Count, doc.RootElement.GetProperty("totalStateCount").GetInt32());
        }
        finally
        {
            file.FailWrites = _ => false;
            cache.ResolveLiveRollback(attempt, file);
            a.Dispose();
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static byte[] Filled(byte value)
    {
        byte[] bytes = new byte[PageSize];
        bytes.AsSpan().Fill(value);
        return bytes;
    }

    private static bool All(ReadOnlySpan<byte> bytes, byte expected)
    {
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] != expected)
            {
                return false;
            }
        }
        return true;
    }
}
