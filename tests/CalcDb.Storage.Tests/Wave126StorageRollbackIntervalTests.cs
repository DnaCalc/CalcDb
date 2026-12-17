namespace CalcDb.Storage.Tests;

/// <summary>
/// Wave 126 Track 2 (<c>BUG-CRB-094</c>, <c>T-TXN-31</c>, <c>T-TXN-34</c>):
/// <see cref="PageCache.CompileLiveRollbackProgram"/> exact page-clamped <c>ulong</c> interval intersections for
/// <see cref="EffectReceipt.PossibleEffect"/> starting before <c>effect.ImageOffset</c>, pre-page <c>ulong</c>
/// underflow prevention, disjoint post-page / empty range rejection, and disjoint same-page proven+possible spans.
/// </summary>
public sealed class Wave126StorageRollbackIntervalTests
{
    private const int PageSize = 4096;
    private static readonly LockerId LockerA = new(1);

    private static readonly ProgramPolicy SubPagePolicy = new("TEST/SUBPAGE-ROLLBACK")
    {
        UseDeclaredSpans = true,
    };

    [Fact]
    public void BUG_CRB_094_CompileLiveRollbackProgram_restores_PossibleEffect_starting_before_effect_ImageOffset()
    {
        byte[] initial = new byte[PageSize * 4];
        initial.AsSpan(1 * PageSize, PageSize).Fill(0xA1);
        initial.AsSpan(2 * PageSize, PageSize).Fill(0xB2);

        using var mem = new MemoryDatabaseFile(initial, PageSize);
        ulong page1Base = 1UL * PageSize;

        // Sub-page edit at [512, 768) on page 1; adapter corrupts [128, 768) on disk and reports Proven=64,
        // PossibleEffect = [page1Base + 128, page1Base + 768) (starting BEFORE effect.ImageOffset = 512!).
        var faultFile = new ScriptedWriteFile(mem, (offset, buffer, _) =>
        {
            byte[] corrupt = new byte[768 - 128];
            corrupt.AsSpan().Fill(0xEE);
            mem.WriteAt(page1Base + 128, corrupt);
            return new TransferReceipt
            {
                FileIncarnation = mem.Incarnation,
                RequestId = 1,
                RequestGeneration = 1,
                Attempted = new ByteRange(offset, offset + (ulong)buffer.Length),
                Status = TransferStatus.Failed,
                BackendReportedCount = 64,
                ProvenPrefixBytes = 64,
                PossibleEffect = new ByteRange(page1Base + 128, page1Base + 768),
                NativeError = 112,
            };
        });

        var cache = new PageCache(new FilePageSource(faultFile, PageSize, 4, 4UL * PageSize), mem.Incarnation, PageSize, 8);
        using PrivateOverlay overlay = cache.CreateOverlay(LockerA);
        byte[] patch = new byte[256];
        patch.AsSpan().Fill(0x55);
        Assert.True(overlay.Edit(1, new BytePatch(512, patch)).Succeeded);

        PublicationStart start = cache.BeginPublication(overlay, retainBeforeImages: true);
        Assert.True(start.Succeeded);
        using PublicationAttempt attempt = start.Attempt!;
        PublicationOutcome run = attempt.Run(
            faultFile,
            new PublicationOptions
            {
                RetainBeforeImages = true,
                Policy = SubPagePolicy,
                Bracket = new PageBracket(1, new PageSpan(512, 768)),
            });
        Assert.False(run.Succeeded);
        Assert.Equal(PublicationStep.NeedsResolution, attempt.Step);

        ProgramCompilation rbCompile = cache.CompileLiveRollbackProgram(attempt);
        faultFile.DisableFault();
        PublicationOutcome resolved = cache.ResolveLiveRollback(attempt, faultFile);
        Assert.True(rbCompile.Succeeded, rbCompile.Failure);
        Assert.True(resolved.Succeeded, resolved.Failure);

        NativeEffect rbTransfer = Assert.Single(rbCompile.Program!.Effects, e => e.Kind == EffectKind.Transfer && e.PageNumber == 1);
        Assert.Equal(128, rbTransfer.ImageOffset);
        Assert.Equal(new ByteRange(page1Base + 128, page1Base + 768), rbTransfer.FileRange);

        // Every byte of page 1 (including [128, 512) before effect.ImageOffset) must be restored to 0xA1.
        byte[] after = new byte[PageSize];
        Assert.Equal(TransferStatus.Complete, mem.ReadAt(page1Base, after).Status);
        Assert.All(after, b => Assert.Equal(0xA1, b));
    }

    [Fact]
    public void BUG_CRB_094_CompileLiveRollbackProgram_guards_pre_page_underflow_and_disjoint_post_page_and_empty_ranges()
    {
        byte[] initial = new byte[PageSize * 4];
        initial.AsSpan(1 * PageSize, PageSize).Fill(0x11);
        initial.AsSpan(2 * PageSize, PageSize).Fill(0x22);

        // Case 1: PossibleEffect strictly BEFORE page 2 (e.g. [0, 4096) while page2Base = 8192) -> no ulong underflow,
        // no fabricated rollback span on page 2 when ProvenBytes == 0.
        RunDisjointCase(
            initial,
            targetPage: 2,
            editOffset: 512,
            editLen: 128,
            provenBytes: 0,
            possibleEffect: new ByteRange(0, PageSize),
            expectedSpans: []);

        // Case 2: PossibleEffect strictly AFTER page 1 (e.g. [12288, 16384) while page1 is [4096, 8192)) -> no
        // fabricated [ImageOffset, PageSize) span on page 1 when ProvenBytes == 0.
        RunDisjointCase(
            initial,
            targetPage: 1,
            editOffset: 512,
            editLen: 128,
            provenBytes: 0,
            possibleEffect: new ByteRange(3UL * PageSize, 4UL * PageSize),
            expectedSpans: []);

        // Case 3: Empty and inverted PossibleEffect ranges (End <= Start) -> ignored cleanly.
        RunDisjointCase(
            initial,
            targetPage: 1,
            editOffset: 512,
            editLen: 128,
            provenBytes: 0,
            possibleEffect: new ByteRange(1UL * PageSize + 600, 1UL * PageSize + 600),
            expectedSpans: []);
        RunDisjointCase(
            initial,
            targetPage: 1,
            editOffset: 512,
            editLen: 128,
            provenBytes: 0,
            possibleEffect: new ByteRange(1UL * PageSize + 700, 1UL * PageSize + 400),
            expectedSpans: []);

        // Case 4: Disjoint ProvenBytes [64, 128) + PossibleEffect [512, 640) on the SAME page -> BOTH spans restored
        // independently without overwriting the untouched gap [128, 512).
        RunDisjointCase(
            initial,
            targetPage: 1,
            editOffset: 64,
            editLen: 256,
            provenBytes: 64,
            possibleEffect: new ByteRange(1UL * PageSize + 512, 1UL * PageSize + 640),
            expectedSpans: [(64, 128), (512, 640)]);

        // Case 5: PossibleEffect straddling page start ([page2Base - 64, page2Base + 192)) clamps to [0, 192).
        RunDisjointCase(
            initial,
            targetPage: 2,
            editOffset: 512,
            editLen: 128,
            provenBytes: 0,
            possibleEffect: new ByteRange(2UL * PageSize - 64, 2UL * PageSize + 192),
            expectedSpans: [(0, 192)]);
    }

    [Fact]
    public void BUG_CRB_094_CompileLiveRollbackProgram_pre_page_PossibleEffect_above_2GiB_does_not_wrap_to_positive_int()
    {
        // On page numbers with pageBase > 2 GiB (e.g. page 600_000 -> pageBase = 2_457_600_000),
        // subtracting pageBase from a pre-page poss.End without guarding poss.End > pageBase underflows ulong
        // and casts to a large positive int that Math.Clamp turns into PageSize.
        const ulong highPage = 600_000UL;
        ulong highPageBase = highPage * PageSize;
        ulong virtualExtent = (highPage + 1) * PageSize;

        var sparseFile = new SparseSinglePageFile(highPage, fillByte: 0x3C, PageSize, virtualExtent);
        var faultFile = new ScriptedWriteFile(sparseFile, (offset, buffer, _) => new TransferReceipt
        {
            FileIncarnation = sparseFile.Incarnation,
            RequestId = 1,
            RequestGeneration = 1,
            Attempted = new ByteRange(offset, offset + (ulong)buffer.Length),
            Status = TransferStatus.Failed,
            BackendReportedCount = 0,
            ProvenPrefixBytes = 0,
            PossibleEffect = new ByteRange(0, PageSize), // strictly before highPageBase (> 2 GiB away!)
            NativeError = 112,
        });

        var cache = new PageCache(new FilePageSource(faultFile, PageSize, highPage + 1, virtualExtent), sparseFile.Incarnation, PageSize, 8);
        using PrivateOverlay overlay = cache.CreateOverlay(LockerA);
        Assert.True(overlay.Edit(highPage, new BytePatch(512, new byte[64])).Succeeded);

        PublicationStart start = cache.BeginPublication(overlay, retainBeforeImages: true);
        Assert.True(start.Succeeded);
        using PublicationAttempt attempt = start.Attempt!;
        PublicationOutcome run = attempt.Run(
            faultFile,
            new PublicationOptions
            {
                RetainBeforeImages = true,
                Policy = SubPagePolicy,
                Bracket = new PageBracket(highPage, new PageSpan(512, 576)),
            });
        Assert.False(run.Succeeded);
        Assert.Equal(PublicationStep.NeedsResolution, attempt.Step);

        ProgramCompilation rbCompile = cache.CompileLiveRollbackProgram(attempt);
        faultFile.DisableFault();
        PublicationOutcome resolved = cache.ResolveLiveRollback(attempt, faultFile);
        Assert.True(rbCompile.Succeeded, rbCompile.Failure);
        Assert.True(resolved.Succeeded, resolved.Failure);
        Assert.DoesNotContain(rbCompile.Program!.Effects, e => e.Kind == EffectKind.Transfer && e.PageNumber == highPage);
        Assert.True(highPageBase > int.MaxValue);
    }

    private static void RunDisjointCase(
        byte[] initial,
        ulong targetPage,
        int editOffset,
        int editLen,
        ulong provenBytes,
        ByteRange possibleEffect,
        (int Start, int End)[] expectedSpans)
    {
        using var mem = new MemoryDatabaseFile([.. initial], PageSize);
        var faultFile = new ScriptedWriteFile(mem, (offset, buffer, _) => new TransferReceipt
        {
            FileIncarnation = mem.Incarnation,
            RequestId = 1,
            RequestGeneration = 1,
            Attempted = new ByteRange(offset, offset + (ulong)buffer.Length),
            Status = TransferStatus.Failed,
            BackendReportedCount = provenBytes,
            ProvenPrefixBytes = provenBytes,
            PossibleEffect = possibleEffect,
            NativeError = 112,
        });

        var cache = new PageCache(new FilePageSource(faultFile, PageSize, 4, 4UL * PageSize), mem.Incarnation, PageSize, 8);
        using PrivateOverlay overlay = cache.CreateOverlay(LockerA);
        byte[] patch = new byte[editLen];
        patch.AsSpan().Fill(0x77);
        Assert.True(overlay.Edit(targetPage, new BytePatch(editOffset, patch)).Succeeded);

        PublicationStart start = cache.BeginPublication(overlay, retainBeforeImages: true);
        Assert.True(start.Succeeded);
        using PublicationAttempt attempt = start.Attempt!;
        PublicationOutcome run = attempt.Run(
            faultFile,
            new PublicationOptions
            {
                RetainBeforeImages = true,
                Policy = SubPagePolicy,
                Bracket = new PageBracket(targetPage, new PageSpan(editOffset, editOffset + editLen)),
            });
        Assert.False(run.Succeeded);
        Assert.Equal(PublicationStep.NeedsResolution, attempt.Step);

        ProgramCompilation rbCompile = cache.CompileLiveRollbackProgram(attempt);
        faultFile.DisableFault();
        PublicationOutcome resolved = cache.ResolveLiveRollback(attempt, faultFile);
        Assert.True(rbCompile.Succeeded, rbCompile.Failure);
        Assert.True(resolved.Succeeded, resolved.Failure);
        List<(int Start, int End)> actual =
        [
            .. rbCompile.Program!.Effects
                .Where(e => e.Kind == EffectKind.Transfer && e.PageNumber == targetPage)
                .Select(e => (e.ImageOffset, e.ImageOffset + (int)e.FileRange.Length)),
        ];
        Assert.Equal(expectedSpans, actual);
    }

    private sealed class ScriptedWriteFile(IPositionedFile inner, Func<ulong, ReadOnlyMemory<byte>, int, TransferReceipt> onWrite) : IPositionedFile
    {
        private int _calls;
        private bool _faultEnabled = true;

        public ulong Incarnation => inner.Incarnation;

        public FileIdentity Identity => inner.Identity;

        public void DisableFault() => _faultEnabled = false;

        public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default) =>
            inner.ReadAt(offset, buffer, cancellation);

        public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default)
        {
            int n = Interlocked.Increment(ref _calls);
            return _faultEnabled ? onWrite(offset, buffer, n) : inner.WriteAt(offset, buffer, cancellation);
        }

        public FileOperationResult Flush() => inner.Flush();

        public ulong GetExtent() => inner.GetExtent();

        public FileOperationResult SetExtent(ulong extent) => inner.SetExtent(extent);

        public void Dispose()
        {
        }
    }

    private sealed class SparseSinglePageFile(ulong pageNumber, byte fillByte, int pageSize, ulong virtualExtent) : IPositionedFile
    {
        private readonly byte[] _page = Enumerable.Repeat(fillByte, pageSize).ToArray();
        private readonly ulong _pageBase = pageNumber * (ulong)pageSize;

        public ulong Incarnation => 1;

        public FileIdentity Identity => new("vol-sparse", "99", "synthetic");

        public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default)
        {
            if (offset >= _pageBase && offset + (ulong)buffer.Length <= _pageBase + (ulong)pageSize)
            {
                _page.AsSpan((int)(offset - _pageBase), buffer.Length).CopyTo(buffer.Span);
            }
            else
            {
                buffer.Span.Clear();
            }
            return new TransferReceipt
            {
                FileIncarnation = Incarnation,
                RequestId = 1,
                RequestGeneration = 1,
                Attempted = new ByteRange(offset, offset + (ulong)buffer.Length),
                Status = TransferStatus.Complete,
                BackendReportedCount = (ulong)buffer.Length,
                ProvenPrefixBytes = (ulong)buffer.Length,
            };
        }

        public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default)
        {
            if (offset >= _pageBase && offset + (ulong)buffer.Length <= _pageBase + (ulong)pageSize)
            {
                buffer.Span.CopyTo(_page.AsSpan((int)(offset - _pageBase), buffer.Length));
            }
            return new TransferReceipt
            {
                FileIncarnation = Incarnation,
                RequestId = 1,
                RequestGeneration = 1,
                Attempted = new ByteRange(offset, offset + (ulong)buffer.Length),
                Status = TransferStatus.Complete,
                BackendReportedCount = (ulong)buffer.Length,
                ProvenPrefixBytes = (ulong)buffer.Length,
            };
        }

        public FileOperationResult Flush() => FileOperationResult.Ok("Flush");

        public ulong GetExtent() => virtualExtent;

        public FileOperationResult SetExtent(ulong extent) => FileOperationResult.Ok("SetExtent");

        public void Dispose()
        {
        }
    }
}
