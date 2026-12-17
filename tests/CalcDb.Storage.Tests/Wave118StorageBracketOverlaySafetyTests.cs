namespace CalcDb.Storage.Tests;

/// <summary>
/// Wave 118 Track 2 storage safety regressions for BUG-CRB-111 (R-CRASH-1, R-TXN-1, II-03 §§2.3, 5.1, 6.1–6.2,
/// II-08 §§10–17, T-LOCK-05, T-PAGER-13):
/// <list type="bullet">
/// <item><see cref="PageCache.WriteEffects"/> preserves full-page non-bracket edits on a <see cref="PageBracket"/> page
/// between opening and closing brackets, and refuses a bracket targeting a page absent from the publication attempt.</item>
/// <item><see cref="PageCache.EditOverlay"/> defers <c>ScopeBefore</c>/<c>ScopePages</c>/<c>Seal</c> commits until
/// fallible pin/reserve/<c>AcceptDelta</c>/state checks succeed, preserving the overlay and in-place lease on failure.</item>
/// <item><see cref="ExtentGrowth.WriteLastByte"/> uncertain growth reports full <c>[ExtentBefore, NewExtent)</c>
/// <c>PossibleEffect</c> and <see cref="NativeProgram.PageOutcomes"/> reflects extended pages rather than
/// <see cref="PageDisposition.Unchanged"/>.</item>
/// <item><see cref="PageReads.ReadFullPage"/> rejects mismatched <see cref="TransferReceipt.FileIncarnation"/> as
/// <see cref="PageReadOutcome.AdapterViolation"/> (<c>T-LOCK-05</c>).</item>
/// </list>
/// </summary>
public sealed class Wave118StorageBracketOverlaySafetyTests
{
    private const int PageSize = 4096;
    private static readonly LockerId LockerA = new(1);

    [Fact]
    public void PageBracket_with_non_bracket_page_edits_writes_full_page_durably_between_brackets()
    {
        var file = new ControlledFile(PageSize) { Extent = 20UL * PageSize };
        var cache = new PageCache(file, file.Incarnation, PageSize, 16);
        using PrivateOverlay overlay = cache.CreateOverlay(LockerA);

        // Edit BOTH a non-bracket region [100, 102) AND the bracket span [3586, 3588) on page 0.
        Assert.True(overlay.Edit(0, new BytePatch(100, [0xAA, 0xBB])).Succeeded);
        Assert.True(overlay.Edit(0, new BytePatch(3586, [0x42, 0x43])).Succeeded);
        Assert.True(overlay.Edit(10, new BytePatch(0, [0xDD])).Succeeded);
        Assert.True(overlay.Edit(20, new WholePage(Filled(0x20))).Succeeded);

        var options = new PublicationOptions
        {
            Policy = ProgramPolicy.CrashOrderData with { FinalFlush = true },
            Roles = new Dictionary<ulong, PageRole>
            {
                [0] = PageRole.Catalog,
                [10] = PageRole.Data,
                [20] = PageRole.Data,
            },
            Bracket = new PageBracket(0, new PageSpan(3586, 3588)),
        };

        PublicationAttempt attempt = cache.BeginPublication(overlay).Attempt!;
        using (attempt)
        {
            PublicationOutcome outcome = attempt.Run(file, options);
            Assert.True(outcome.Succeeded, outcome.Failure);

            NativeProgram program = attempt.Program!;
            // Expected transfer sequence: extent -> append 20 -> open bracket 0[3586,3588) ->
            // existing pages (10 Data, 0 full-page Catalog body) -> close bracket 0[3586,3588) -> flush.
            Assert.Equal(7, program.Effects.Count);
            Assert.Equal(EffectKind.ResizeExtent, program.Effects[0].Kind);
            Assert.Equal(20UL, program.Effects[1].PageNumber);
            Assert.Equal(0UL, program.Effects[2].PageNumber);
            Assert.Equal(new ByteRange(3586, 3588), program.Effects[2].FileRange);
            Assert.Equal(10UL, program.Effects[3].PageNumber);
            Assert.Equal(0UL, program.Effects[4].PageNumber);
            Assert.Equal(new ByteRange(0, PageSize), program.Effects[4].FileRange);
            Assert.Equal(0UL, program.Effects[5].PageNumber);
            Assert.Equal(new ByteRange(3586, 3588), program.Effects[5].FileRange);
            Assert.Equal(EffectKind.Flush, program.Effects[6].Kind);

            // Both non-bracket and bracket bytes on page 0 survived durably to disk.
            byte[] page0OnDisk = file.Page(0);
            Assert.Equal(0xAA, page0OnDisk[100]);
            Assert.Equal(0xBB, page0OnDisk[101]);
            Assert.Equal(0x42, page0OnDisk[3586]);
            Assert.Equal(0x43, page0OnDisk[3587]);
            Assert.Equal(0xDD, file.Page(10)[0]);
            Assert.Equal(0x20, file.Page(20)[0]);
        }

        // WholePage delta on bracketed page 0 also preserves all non-bracket bytes.
        byte[] wholePage0 = Filled(0x5A);
        wholePage0[3586] = 0x71;
        wholePage0[3587] = 0x72;
        Assert.True(overlay.Edit(0, new WholePage(wholePage0)).Succeeded);
        Assert.True(overlay.Edit(10, new BytePatch(1, [0xEE])).Succeeded);
        PublicationAttempt wholeAttempt = cache.BeginPublication(overlay).Attempt!;
        using (wholeAttempt)
        {
            PublicationOutcome outcome = wholeAttempt.Run(file, new PublicationOptions
            {
                Bracket = new PageBracket(0, new PageSpan(3586, 3588)),
            });
            Assert.True(outcome.Succeeded, outcome.Failure);
            Assert.Equal(wholePage0, file.Page(0));
            Assert.Contains(wholeAttempt.Program!.Effects, e => e.PageNumber == 0UL && e.FileRange == new ByteRange(0, PageSize));
        }

        overlay.Dispose();
        Conservation.Settled(cache);
    }

    [Fact]
    public void PageBracket_for_page_absent_from_attempt_refuses_cleanly_before_any_native_effect()
    {
        var file = new ControlledFile(PageSize) { Extent = 20UL * PageSize };
        var cache = new PageCache(file, file.Incarnation, PageSize, 8);
        using PrivateOverlay overlay = cache.CreateOverlay(LockerA);

        Assert.True(overlay.Edit(10, new BytePatch(0, [0xDD])).Succeeded);
        byte[] beforePage10 = file.Page(10);

        PublicationAttempt attempt = cache.BeginPublication(overlay).Attempt!;
        using (attempt)
        {
            PublicationOutcome outcome = attempt.Run(file, new PublicationOptions
            {
                Bracket = new PageBracket(0, new PageSpan(3586, 3588)),
            });
            Assert.False(outcome.Succeeded);
            Assert.Contains("Bracket", outcome.Failure, StringComparison.Ordinal);
            Assert.Equal(PublicationStep.Abandoned, attempt.Step);
            Assert.Null(attempt.Program);
            Assert.Equal(0, file.Writes);
            Assert.Equal(beforePage10, file.Page(10));
            Assert.Null(Conservation.Quiescent(cache).Restriction);
        }

        // Overlay stayed intact and can publish cleanly without the missing bracket.
        Assert.True(cache.Publish(overlay, file).Succeeded);
        Assert.Equal(0xDD, file.Page(10)[0]);

        overlay.Dispose();
        Conservation.Settled(cache);
    }

    [Fact]
    public void EditOverlay_scope_before_push_is_atomic_on_NoFrame_and_AcceptDelta_exception()
    {
        // Case 1: ReserveWithPressure fails with NoFrame while entering a nested scope on an already-edited page.
        // Cache has 2 frames: 1 frame holds page 5's unsealed MutablePrivate image; 1 frame is pinned by a reader.
        var file = new ControlledFile(PageSize) { Extent = 10UL * PageSize };
        var cache = new PageCache(file, file.Incarnation, PageSize, 2);
        using PrivateOverlay overlay = cache.CreateOverlay(LockerA);

        EditResult parentEdit = overlay.Edit(5, new BytePatch(0, [0x11]));
        Assert.True(parentEdit.Succeeded);
        ImageId parentImage = parentEdit.Image!.Value;

        // Pin page 6 to occupy the only other cache frame so a nested-scope copy has no frame to reserve.
        PagePin blocker = cache.Pin(6).Pin!;
        try
        {
            Assert.Equal(1, overlay.BeginScope());
            EditResult failed = overlay.Edit(5, new BytePatch(1, [0x22]));
            Assert.False(failed.Succeeded);
            Assert.Equal(PinFailureKind.NoFrame, failed.Failure);
            Assert.Equal(parentImage, overlay.PrivateImage(5));

            // Rolling back the empty nested scope leaves parentImage untouched and STILL unsealed (TryLease succeeds in place).
            overlay.RollbackScope();
            Assert.Equal(0, overlay.Depth);
            Assert.Equal(parentImage, overlay.PrivateImage(5));

            EditResult inPlaceAfterFailure = overlay.Edit(5, new BytePatch(2, [0x33]));
            Assert.True(inPlaceAfterFailure.Succeeded);
            Assert.Equal(parentImage, inPlaceAfterFailure.Image!.Value); // mutated in place: frame was NOT sealed by failed nested edit
        }
        finally
        {
            blocker.Dispose();
        }

        // Case 2: AcceptDelta throws while entering a nested scope on an already-edited page.
        Assert.Equal(1, overlay.BeginScope());
        Assert.Throws<InvalidOperationException>(() => overlay.Edit(5, new ThrowingDelta()));
        Assert.Equal(parentImage, overlay.PrivateImage(5));

        overlay.RollbackScope();
        Assert.Equal(0, overlay.Depth);

        // Parent frame is STILL unsealed and reusable in place after the thrown nested edit.
        EditResult inPlaceAfterThrow = overlay.Edit(5, new BytePatch(3, [0x44]));
        Assert.True(inPlaceAfterThrow.Succeeded);
        Assert.Equal(parentImage, inPlaceAfterThrow.Image!.Value);

        // Case 3: Successful nested edit commits ScopeBefore atomically and RollbackScope restores parent bytes.
        Assert.Equal(1, overlay.BeginScope());
        EditResult nestedOk = overlay.Edit(5, new BytePatch(0, [0x99]));
        Assert.True(nestedOk.Succeeded);
        Assert.NotEqual(parentImage, nestedOk.Image!.Value);

        using (PagePin nestedView = overlay.Pin(5).Pin!)
        {
            Assert.Equal(0x99, nestedView.Bytes[0]);
            Assert.Equal(0x33, nestedView.Bytes[2]);
            Assert.Equal(0x44, nestedView.Bytes[3]);
        }

        overlay.RollbackScope();
        Assert.Equal(parentImage, overlay.PrivateImage(5));
        using (PagePin restored = overlay.Pin(5).Pin!)
        {
            Assert.Equal(0x11, restored.Bytes[0]);
            Assert.Equal(0x33, restored.Bytes[2]);
            Assert.Equal(0x44, restored.Bytes[3]);
        }

        overlay.Dispose();
        Conservation.Settled(cache);
    }

    [Fact]
    public void WriteLastByte_uncertain_failure_reports_full_growth_range_and_PageOutcomes_marks_extended_pages()
    {
        ProgramPolicy policy = ProgramPolicy.CrashOrderData with
        {
            Name = "WriteLastByte",
            Growth = ExtentGrowth.WriteLastByte,
        };

        // Case 1: WriteLastByte fails uncertainly (FailAfter) -> PossibleEffect covers [ExtentBefore, NewExtent)
        // and PageOutcomes reports Uncertain (not Unchanged) for appended pages in [ExtentBefore, ExtentAfter).
        var file1 = new ControlledFile(PageSize)
        {
            Extent = 10UL * PageSize,
            Faults = call => call.Index == 0 ? new WriteFault(WriteFaultKind.FailAfter) : WriteFault.None,
        };
        PreparedUnit unit = new(PageSize,
        [
            new PreparedRevision(1, 3, Filled(0x03)) { Role = PageRole.Data },
            new PreparedRevision(2, 10, Filled(0x10)) { Role = PageRole.Data },
            new PreparedRevision(3, 12, Filled(0x12)) { Role = PageRole.Data },
        ]);
        NativeProgram progUncertain = NativeProgram.Compile(unit, policy, file1.Incarnation, file1.Extent).Program!;
        NativeOutcome outcome1 = NativeProgramExecutor.Run(progUncertain, file1);

        Assert.Equal(NativeOutcomeKind.Uncertain, outcome1.Kind);
        Assert.Equal(0, outcome1.Step);
        Assert.Equal(EffectState.Uncertain, progUncertain.Progress[0].State);
        Assert.Equal(new ByteRange(10UL * PageSize, 13UL * PageSize), progUncertain.Progress[0].PossibleEffect);
        Assert.Equal(file1.Extent, progUncertain.Progress[0].ObservedExtent);
        ProgramConservation.Settled(progUncertain);

        PageEffectOutcome[] outcomes1 = [.. progUncertain.PageOutcomes()];
        PageEffectOutcome p3 = outcomes1.Single(o => o.PageNumber == 3);
        PageEffectOutcome p10 = outcomes1.Single(o => o.PageNumber == 10);
        PageEffectOutcome p12 = outcomes1.Single(o => o.PageNumber == 12);
        Assert.Equal(PageDisposition.Unchanged, p3.Disposition);
        Assert.Equal(PageDisposition.Uncertain, p10.Disposition);
        Assert.Equal([new ByteRange(10UL * PageSize, 11UL * PageSize)], p10.PossibleEffects);
        Assert.Equal(PageDisposition.Uncertain, p12.Disposition);
        Assert.Equal([new ByteRange(12UL * PageSize, 13UL * PageSize)], p12.PossibleEffects);

        // Case 2: WriteLastByte throws from adapter -> PossibleEffect covers [ExtentBefore, NewExtent).
        var fileThrow = new ControlledFile(PageSize)
        {
            Extent = 10UL * PageSize,
            Faults = _ => new WriteFault(WriteFaultKind.Throw),
        };
        NativeProgram progThrow = NativeProgram.Compile(unit, policy, fileThrow.Incarnation, fileThrow.Extent).Program!;
        Assert.Throws<IOException>(() => NativeProgramExecutor.Run(progThrow, fileThrow));
        Assert.Equal(EffectState.Uncertain, progThrow.Progress[0].State);
        Assert.Equal(new ByteRange(10UL * PageSize, 13UL * PageSize), progThrow.Progress[0].PossibleEffect);
        Assert.Equal(10UL * PageSize, progThrow.Progress[0].ObservedExtent);
        Assert.Equal(PageDisposition.Uncertain, progThrow.PageOutcomes().Single(o => o.PageNumber == 12).Disposition);

        // Case 3: WriteLastByte completes, then transfer of appended page 10 fails definitely ->
        // physically extended pages 10 and 12 are Mixed (not Unchanged), and SettleStopped marks them Uncertain.
        var file2 = new ControlledFile(PageSize)
        {
            Extent = 10UL * PageSize,
            Faults = call => call.Index == 1 ? new WriteFault(WriteFaultKind.FailDefinite) : WriteFault.None,
        };
        var cache = new PageCache(file2, file2.Incarnation, PageSize, 12);
        PrivateOverlay overlay = cache.CreateOverlay(LockerA);
        Assert.True(overlay.Edit(3, new BytePatch(0, [0x33])).Succeeded);
        Assert.True(overlay.Edit(10, new WholePage(Filled(0x10))).Succeeded);
        Assert.True(overlay.Edit(12, new WholePage(Filled(0x12))).Succeeded);

        PublicationAttempt attempt = cache.BeginPublication(overlay).Attempt!;
        PublicationOutcome pubOutcome = attempt.Run(file2, new PublicationOptions { Policy = policy });
        Assert.False(pubOutcome.Succeeded);
        Assert.Equal(PublicationStep.NeedsResolution, attempt.Step);
        Assert.Equal(13UL * PageSize, file2.Extent);
        Assert.Equal(PageDisposition.Unchanged, attempt.PageOutcomes.Single(o => o.PageNumber == 3).Disposition);
        Assert.Equal(PageDisposition.Mixed, attempt.PageOutcomes.Single(o => o.PageNumber == 10).Disposition);
        Assert.Equal(PageDisposition.Mixed, attempt.PageOutcomes.Single(o => o.PageNumber == 12).Disposition);
        Assert.Equal(PhysicalState.Readable, cache.StateOf(3));
        Assert.Equal(PhysicalState.Uncertain, cache.StateOf(10));
        Assert.Equal(PhysicalState.Uncertain, cache.StateOf(12));

        // Case 4: Definite pre-submission failure on WriteLastByte stays KnownFailure with Unchanged pages (T-TXN-32/36).
        var fileDefinite = new ControlledFile(PageSize)
        {
            Extent = 10UL * PageSize,
            Faults = _ => new WriteFault(WriteFaultKind.FailDefinite),
        };
        NativeProgram progDef = NativeProgram.Compile(unit, policy, fileDefinite.Incarnation, fileDefinite.Extent).Program!;
        NativeOutcome outcomeDef = NativeProgramExecutor.Run(progDef, fileDefinite);
        Assert.Equal(NativeOutcomeKind.KnownFailure, outcomeDef.Kind);
        Assert.Null(progDef.Progress[0].PossibleEffect);
        Assert.All(progDef.PageOutcomes(), o => Assert.Equal(PageDisposition.Unchanged, o.Disposition));
    }

    [Fact]
    public void PageReads_ReadFullPage_rejects_mismatched_FileIncarnation_with_AdapterViolation()
    {
        var buffer = new byte[PageSize];
        var range = new ByteRange(0, PageSize);

        // First transfer returns wrong FileIncarnation -> immediate AdapterViolation (T-LOCK-05).
        var wrongFirst = new MismatchedIncarnationReadFile(fileIncarnation: 7, receiptIncarnations: [99], chunkSizes: [PageSize]);
        List<TransferReceipt> capture1 = [];
        PageReadResult res1 = PageReads.ReadFullPage(wrongFirst, range, buffer, capture1);
        Assert.Equal(PageReadOutcome.AdapterViolation, res1.Outcome);
        Assert.Equal(0UL, res1.BytesReceived);
        Assert.Equal(1, res1.Transfers);
        Assert.NotNull(res1.LastReceipt);
        Assert.Equal(99UL, res1.LastReceipt!.FileIncarnation);
        Assert.Single(capture1);

        // Short valid transfer followed by wrong FileIncarnation on continuation -> AdapterViolation with partial count.
        var wrongSecond = new MismatchedIncarnationReadFile(fileIncarnation: 7, receiptIncarnations: [7, 8], chunkSizes: [1024, PageSize - 1024]);
        PageReadResult res2 = PageReads.ReadFullPage(wrongSecond, range, buffer);
        Assert.Equal(PageReadOutcome.AdapterViolation, res2.Outcome);
        Assert.Equal(1024UL, res2.BytesReceived);
        Assert.Equal(2, res2.Transfers);
        Assert.Equal(8UL, res2.LastReceipt!.FileIncarnation);

        // Matching incarnation succeeds normally.
        var matching = new MismatchedIncarnationReadFile(fileIncarnation: 7, receiptIncarnations: [7, 7], chunkSizes: [1024, PageSize - 1024]);
        PageReadResult res3 = PageReads.ReadFullPage(matching, range, buffer);
        Assert.Equal(PageReadOutcome.FullPage, res3.Outcome);
        Assert.Equal((ulong)PageSize, res3.BytesReceived);
        Assert.Equal(2, res3.Transfers);
    }

    private sealed class ThrowingDelta : IPageDelta
    {
        public void Apply(Span<byte> decodedPage) => throw new InvalidOperationException("injected delta failure");
    }

    private sealed class MismatchedIncarnationReadFile(ulong fileIncarnation, ulong[] receiptIncarnations, int[] chunkSizes) : IPositionedFile
    {
        private int _call;

        public ulong Incarnation => fileIncarnation;

        public FileIdentity Identity => new("synthetic", "test", fileIncarnation.ToString(System.Globalization.CultureInfo.InvariantCulture));

        public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default)
        {
            int idx = _call++;
            int take = Math.Min(buffer.Length, chunkSizes[idx]);
            buffer.Span[..take].Fill(0xAB);
            return new TransferReceipt
            {
                FileIncarnation = receiptIncarnations[idx],
                RequestId = (ulong)(idx + 1),
                RequestGeneration = 1,
                Attempted = new ByteRange(offset, offset + (ulong)buffer.Length),
                Status = TransferStatus.Complete,
                ProvenPrefixBytes = (ulong)take,
            };
        }

        public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default) =>
            throw new NotSupportedException();

        public FileOperationResult Flush() => FileOperationResult.Ok("Flush");

        public ulong GetExtent() => PageSize;

        public FileOperationResult SetExtent(ulong extent) => FileOperationResult.Ok("SetExtent");

        public void Dispose()
        {
        }
    }

    private static byte[] Filled(byte value)
    {
        byte[] bytes = new byte[PageSize];
        bytes.AsSpan().Fill(value);
        return bytes;
    }
}
