using System.Buffers.Binary;
using System.Security.Cryptography;
using CalcDb.Evidence.Effects;
using CalcDb.Format;

namespace CalcDb.Storage.Tests;

/// <summary>
/// Controlled storage effect tests executing the REAL <see cref="PageCache"/>, <see cref="NativeProgramExecutor"/>,
/// and <see cref="CrashCutExporter"/> over a <see cref="SimulatedPositionedFile"/> backed by
/// <see cref="StorageEffectModel"/> on the II-08 §12 / II-15 §20 indexed 42->43 page-17 (<c>0x11FFB</c>) fixture
/// (T-EVID-27, T-TXN-38..42).
/// </summary>
public sealed class ProductionEffectsStorageTests
{
    private const int PageSize = 4096;
    private const ulong DataPageNumber = 17;
    private const ulong IndexLeafPageNumber = 0x90; // 144
    private const int CriticalPageOffset = 0x0FFB;
    private const int CriticalFileOffset = ((int)DataPageNumber * PageSize) + CriticalPageOffset; // 0x11FFB
    private const int IndexLeafFileDiffOffset = ((int)IndexLeafPageNumber * PageSize) + 0x01E4; // 0x901E4
    private static readonly LockerId LockerA = new(1);

    private sealed class SimulatedPositionedFile : IPositionedFile, IPageSource
    {
        private readonly StorageEffectModel _model;
        private readonly int _pageSize;

        public SimulatedPositionedFile(StorageEffectModel model, int pageSize = PageSize)
        {
            _model = model;
            _pageSize = pageSize;
        }

        public StorageEffectModel Model => _model;

        public ulong Incarnation => _model.FileIncarnation;

        public FileIdentity Identity { get; } = new("sim-vol", "sim-file-01", "StorageEffectModel");

        public PageLoad Load(ImageId image, Memory<byte> frame, CancellationToken unwanted)
        {
            ulong offset = image.Page.PageNumber * (ulong)_pageSize;
            ModelTransferReceipt receipt = _model.ReadAt(offset, frame);
            return receipt.CompletedCleanly
                ? PageLoad.Complete
                : new PageLoad(false, $"Simulated read stopped (EOF={receipt.IsEndOfFile}).");
        }

        public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default)
        {
            ModelTransferReceipt r = _model.ReadAt(offset, buffer);
            return ToStorageReceipt(r);
        }

        public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default)
        {
            ModelTransferReceipt r = _model.WriteAt(offset, buffer.Span);
            return ToStorageReceipt(r);
        }

        public FileOperationResult Flush()
        {
            ModelOperationResult r = _model.Flush();
            return new FileOperationResult(r.Succeeded, r.NativeError, r.Operation);
        }

        public ulong GetExtent() => _model.Extent;

        public FileOperationResult SetExtent(ulong extent)
        {
            ModelOperationResult r = _model.SetExtent(extent);
            return new FileOperationResult(r.Succeeded, r.NativeError, r.Operation);
        }

        public void Dispose()
        {
        }

        private static TransferReceipt ToStorageReceipt(ModelTransferReceipt r)
        {
            TransferStatus status = r.IsEndOfFile
                ? TransferStatus.EndOfFile
                : r.CompletedCleanly
                    ? TransferStatus.Complete
                    : TransferStatus.Failed;
            return new TransferReceipt
            {
                FileIncarnation = r.FileIncarnation,
                RequestId = r.RequestId,
                RequestGeneration = r.RequestGeneration,
                Attempted = new ByteRange(r.Attempted.Start, r.Attempted.End),
                Status = status,
                BackendReportedCount = r.BackendReportedCount,
                ProvenPrefixBytes = r.ProvenPrefixBytes,
                PossibleEffect = r.PossibleEffect is { } pe ? new ByteRange(pe.Start, pe.End) : null,
                NativeError = r.NativeError,
            };
        }
    }

    private sealed class Indexed42To43Fixture
    {
        public Indexed42To43Fixture()
        {
            BaseImage = new byte[PageSize * 160]; // covers page 17 and page 0x90 (144)

            D17Before = BuildDataPage17(valueByte: 0x2A);
            D17Final = BuildDataPage17(valueByte: 0x2B);

            byte[] entry42 = Convert.FromHexString("7F8000002A00001100");
            byte[] entry43 = Convert.FromHexString("7F8000002B00001100");
            byte[] entry50 = Convert.FromHexString("7F8000003200001202");

            I90Before = BuildIndexLeaf(prefixLength: 4, [entry42, entry50]);
            I90Final = BuildIndexLeaf(prefixLength: 4, [entry43, entry50]);
            I90RemoveFirst = BuildIndexLeaf(prefixLength: 0, [entry50]);
            I90AddFirst = BuildIndexLeaf(prefixLength: 4, [entry42, entry43, entry50]);

            D17Before.CopyTo(BaseImage, (int)(DataPageNumber * PageSize));
            I90Before.CopyTo(BaseImage, (int)(IndexLeafPageNumber * PageSize));
        }

        public byte[] BaseImage { get; }
        public byte[] D17Before { get; }
        public byte[] D17Final { get; }
        public byte[] I90Before { get; }
        public byte[] I90Final { get; }
        public byte[] I90RemoveFirst { get; }
        public byte[] I90AddFirst { get; }

        public PreparedUnit OneFinalImageUnit() => new(PageSize,
        [
            new PreparedRevision(1, DataPageNumber, D17Final) { Role = PageRole.Data, Purpose = WritePurpose.RowPayload, Phase = 2 },
            new PreparedRevision(2, IndexLeafPageNumber, I90Final) { Role = PageRole.Index, Purpose = WritePurpose.InstallReference, Phase = 3 },
        ]);

        public PreparedUnit RemoveFirstFallbackUnit() => new(PageSize,
        [
            new PreparedRevision(1, IndexLeafPageNumber, I90RemoveFirst) { Role = PageRole.Index, Purpose = WritePurpose.RemoveReference, Phase = 1 },
            new PreparedRevision(2, DataPageNumber, D17Final) { Role = PageRole.Data, Purpose = WritePurpose.RowPayload, Phase = 2 },
            new PreparedRevision(3, IndexLeafPageNumber, I90Final) { Previous = 1, Role = PageRole.Index, Purpose = WritePurpose.InstallReference, Phase = 3 },
        ]);

        public PreparedUnit AddFirstFallbackUnit() => new(PageSize,
        [
            new PreparedRevision(1, IndexLeafPageNumber, I90AddFirst) { Role = PageRole.Index, Purpose = WritePurpose.InstallReference, Phase = 1 },
            new PreparedRevision(2, DataPageNumber, D17Final) { Role = PageRole.Data, Purpose = WritePurpose.RowPayload, Phase = 2 },
            new PreparedRevision(3, IndexLeafPageNumber, I90Final) { Previous = 1, Role = PageRole.Index, Purpose = WritePurpose.InstallReference, Phase = 3 },
        ]);

        private static byte[] BuildDataPage17(byte valueByte)
        {
            byte[] page = new byte[PageSize];
            DataPages.Initialize(page, owner: 0x20, FormatDescriptor.Jet4Family);
            FormatDescriptor.Jet4Family.DataPage.FreeCount.Write(page, 4073);
            FormatDescriptor.Jet4Family.DataPage.RowCount.Write(page, 1);
            BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(14, 2), 0x0FF9);
            byte[] row = [0x01, 0x00, valueByte, 0x00, 0x00, 0x00, 0x01];
            row.CopyTo(page, 0x0FF9);
            return page;
        }

        private static byte[] BuildIndexLeaf(int prefixLength, IReadOnlyList<byte[]> entries)
        {
            byte[] page = new byte[PageSize];
            page[0] = 0x04;
            page[1] = 0x01;
            BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(4, 4), 0x20);
            Assert.True(IndexPages.TryWriteEntries(page, entries, prefixLength, FormatDescriptor.Jet4Family, out string? failure), failure);
            return page;
        }
    }

    [Fact]
    public void Fixture_coordinates_and_T_TXN_38_CrashCutExporter_branches_match_II_08_F58_and_F199()
    {
        var fx = new Indexed42To43Fixture();
        Assert.Equal(0x11FFB.ToString("X"), CriticalFileOffset.ToString("X"));
        Assert.Equal(0x2A, fx.BaseImage[CriticalFileOffset]);
        Assert.Equal(0x2B, fx.D17Final[CriticalPageOffset]);
        Assert.Equal(0x901E4.ToString("X"), IndexLeafFileDiffOffset.ToString("X"));
        Assert.Equal(0x2A, fx.BaseImage[IndexLeafFileDiffOffset]);
        Assert.Equal(0x2B, fx.I90Final[0x01E4]);

        // Verify Format decoder accepts all four constructed leaf/data images.
        SlotView? slotBefore = DataPages.CheckedSlot(fx.D17Before, 0, FormatDescriptor.Jet4Family, out string? dataErr);
        Assert.Null(dataErr);
        Assert.Equal(0x0FF9, slotBefore!.Value.Start);
        Assert.NotNull(IndexPages.Decode(fx.I90Before, FormatDescriptor.Jet4Family, out _));
        Assert.NotNull(IndexPages.Decode(fx.I90Final, FormatDescriptor.Jet4Family, out _));
        Assert.NotNull(IndexPages.Decode(fx.I90RemoveFirst, FormatDescriptor.Jet4Family, out _));
        Assert.NotNull(IndexPages.Decode(fx.I90AddFirst, FormatDescriptor.Jet4Family, out _));

        // T-TXN-38: One-final-image CrashOrderData & CrashOrderIndex enumerate 4 distinct I0/I2 x D0/D1 pairs (8,192 transfer bytes).
        CrashCutEnumeration finalBranches = CrashCutExporter.EnumerateBranches(
            fx.BaseImage,
            fx.OneFinalImageUnit(),
            [ProgramPolicy.CrashOrderData, ProgramPolicy.CrashOrderIndex],
            fileIncarnation: 1,
            model: new CrashCutModel { EnumerateSubmissionPrefixes = true, AllowWholePageReordering = true });

        Assert.Equal(8192L, finalBranches.TotalTransferBytes);
        Assert.Contains(finalBranches.Cuts, c => c.Image[CriticalFileOffset] == 0x2A && c.Image[IndexLeafFileDiffOffset] == 0x2A); // I0/D0
        Assert.Contains(finalBranches.Cuts, c => c.Image[CriticalFileOffset] == 0x2B && c.Image[IndexLeafFileDiffOffset] == 0x2A); // I0/D1 (data-first)
        Assert.Contains(finalBranches.Cuts, c => c.Image[CriticalFileOffset] == 0x2A && c.Image[IndexLeafFileDiffOffset] == 0x2B); // I2/D0 (index-first)
        Assert.Contains(finalBranches.Cuts, c => c.Image[CriticalFileOffset] == 0x2B && c.Image[IndexLeafFileDiffOffset] == 0x2B); // I2/D1
        Assert.All(finalBranches.Cuts, c => Assert.False(c.IsObservedAceOutcome));

        // Remove-first and Add-first fallbacks transfer 12,288 bytes and add their intermediate leaf pairs.
        CrashCutEnumeration removeEnum = CrashCutExporter.EnumerateBranches(
            fx.BaseImage,
            fx.RemoveFirstFallbackUnit(),
            [ProgramPolicy.CrashOrderRepeat],
            fileIncarnation: 1);
        Assert.Equal(12288L, removeEnum.TotalTransferBytes);
        Assert.Contains(removeEnum.Cuts, c =>
            c.Image.AsSpan((int)(IndexLeafPageNumber * PageSize), PageSize).SequenceEqual(fx.I90RemoveFirst)
            && c.Image[CriticalFileOffset] == 0x2A); // I1/D0
        Assert.Contains(removeEnum.Cuts, c =>
            c.Image.AsSpan((int)(IndexLeafPageNumber * PageSize), PageSize).SequenceEqual(fx.I90RemoveFirst)
            && c.Image[CriticalFileOffset] == 0x2B); // I1/D1

        CrashCutEnumeration addEnum = CrashCutExporter.EnumerateBranches(
            fx.BaseImage,
            fx.AddFirstFallbackUnit(),
            [ProgramPolicy.CrashOrderRepeat],
            fileIncarnation: 1);
        Assert.Equal(12288L, addEnum.TotalTransferBytes);
        Assert.Contains(addEnum.Cuts, c =>
            c.Image.AsSpan((int)(IndexLeafPageNumber * PageSize), PageSize).SequenceEqual(fx.I90AddFirst)
            && c.Image[CriticalFileOffset] == 0x2A); // Iboth/D0
        Assert.Contains(addEnum.Cuts, c =>
            c.Image.AsSpan((int)(IndexLeafPageNumber * PageSize), PageSize).SequenceEqual(fx.I90AddFirst)
            && c.Image[CriticalFileOffset] == 0x2B); // Iboth/D1
    }

    [Fact]
    public void T_EVID_27_qualified_contiguous_prefix_1536_advances_authorized_suffix_and_preserves_0x11FFB_on_prefix_stop()
    {
        var fx = new Indexed42To43Fixture();

        // Part A: Qualified 1,536-byte short write followed by definite failure on the 2,560-byte suffix -> 0x11FFB retains 0x2A.
        var traceA = new EffectTraceBuffer(4096, 256);
        int p17CallsA = 0;
        var modelA = new StorageEffectModel(fx.BaseImage, fileIncarnation: 1, traceBuffer: traceA)
        {
            WriteRuleSelector = (offset, _, _) =>
            {
                if (offset == DataPageNumber * PageSize && p17CallsA++ == 0)
                {
                    return WriteTransferRule.QualifiedContiguousPrefix(1536);
                }
                if (offset == (DataPageNumber * PageSize) + 1536)
                {
                    return WriteTransferRule.DefiniteFailure(1117);
                }
                return WriteTransferRule.CompleteUnflushed;
            },
        };
        var simA = new SimulatedPositionedFile(modelA);
        var cacheA = new PageCache(simA, 1, PageSize, 8);
        cacheA.NoteExtent(160);

        PrivateOverlay overlayA = cacheA.CreateOverlay(LockerA);
        Assert.True(overlayA.Edit(DataPageNumber, new WholePage(fx.D17Final)).Succeeded);
        Assert.True(overlayA.Edit(IndexLeafPageNumber, new WholePage(fx.I90Final)).Succeeded);

        PublicationAttempt attemptA = cacheA.BeginPublication(overlayA).Attempt!;
        Assert.True(attemptA.PrepareToDetached(retainBeforeImages: true).Succeeded);
        PublicationOutcome outcomeA = attemptA.Write(simA, new PublicationOptions { RetainBeforeImages = true });

        Assert.False(outcomeA.Succeeded);
        Assert.Equal(PublicationStep.NeedsResolution, attemptA.Step);
        // Real NativeProgramExecutor DID advance to 0x11600 to attempt the remaining 2,560 bytes!
        Assert.Contains(modelA.SubmittedRequests, r => r.Kind == StorageRequestKind.Write && r.Offset == 0x11600 && r.Length == 2560);
        // Because prefix was [0x11000, 0x11600) and suffix failed definitely, 0x11FFB retains prior byte 0x2A!
        Assert.Equal(0x2A, modelA.VisibleBytes[CriticalFileOffset]);

        // Part B: Qualified 1,536-byte short write followed by successful 2,560-byte suffix -> full completion, 0x11FFB == 0x2B.
        int p17CallsB = 0;
        var modelB = new StorageEffectModel(fx.BaseImage, fileIncarnation: 1)
        {
            WriteRuleSelector = (offset, _, _) =>
            {
                if (offset == DataPageNumber * PageSize && p17CallsB++ == 0)
                {
                    return WriteTransferRule.QualifiedContiguousPrefix(1536);
                }
                return WriteTransferRule.CompleteUnflushed;
            },
        };
        var simB = new SimulatedPositionedFile(modelB);
        var cacheB = new PageCache(simB, 1, PageSize, 8);
        cacheB.NoteExtent(160);

        PrivateOverlay overlayB = cacheB.CreateOverlay(LockerA);
        Assert.True(overlayB.Edit(DataPageNumber, new WholePage(fx.D17Final)).Succeeded);
        Assert.True(overlayB.Edit(IndexLeafPageNumber, new WholePage(fx.I90Final)).Succeeded);
        Assert.True(cacheB.Publish(overlayB, simB, PublicationOptions.Default).Succeeded);

        Assert.Equal(0x2B, modelB.VisibleBytes[CriticalFileOffset]);
        Assert.Contains(modelB.SubmittedRequests, r => r.Kind == StorageRequestKind.Write && r.Offset == 0x11000 && r.ProvenPrefixBytes == 1536);
        Assert.Contains(modelB.SubmittedRequests, r => r.Kind == StorageRequestKind.Write && r.Offset == 0x11600 && r.Length == 2560 && r.ProvenPrefixBytes == 2560);

        // Clear fault and resolve live rollback before disposing overlayA.
        modelA.WriteRuleSelector = (_, _, _) => WriteTransferRule.CompleteUnflushed;
        Assert.True(cacheA.ResolveLiveRollback(attemptA, simA).Succeeded);
        overlayA.Dispose();
        overlayB.Dispose();
        Conservation.Settled(cacheA);
        Conservation.Settled(cacheB);
    }

    [Fact]
    public void T_EVID_27_unqualified_raw_count_1536_stops_executor_without_submitting_suffix_and_marks_page_uncertain()
    {
        var fx = new Indexed42To43Fixture();
        var trace = new EffectTraceBuffer(4096, 256);
        var model = new StorageEffectModel(fx.BaseImage, fileIncarnation: 1, traceBuffer: trace)
        {
            WriteRuleSelector = (offset, _, _) =>
                offset == DataPageNumber * PageSize
                    ? WriteTransferRule.UnqualifiedRawCount(1536, nativeError: 1117)
                    : WriteTransferRule.CompleteUnflushed,
        };

        var sim = new SimulatedPositionedFile(model);
        var cache = new PageCache(sim, 1, PageSize, 8);
        cache.NoteExtent(160);

        PrivateOverlay overlay = cache.CreateOverlay(LockerA);
        Assert.True(overlay.Edit(DataPageNumber, new WholePage(fx.D17Final)).Succeeded);
        Assert.True(overlay.Edit(IndexLeafPageNumber, new WholePage(fx.I90Final)).Succeeded);

        PublicationAttempt attempt = cache.BeginPublication(overlay).Attempt!;
        Assert.True(attempt.PrepareToDetached(retainBeforeImages: true).Succeeded);
        PublicationOutcome outcome = attempt.Write(sim, new PublicationOptions { RetainBeforeImages = true });

        Assert.False(outcome.Succeeded);
        Assert.Equal(PublicationStep.NeedsResolution, attempt.Step);
        Assert.Equal(NativeOutcomeKind.Uncertain, attempt.Outcome?.Kind);

        // Critical invariant (II-15 §20, F-199): MUST NOT convert raw count 1,536 to prefix and MUST NOT submit 2,560 bytes at 0x11600!
        Assert.DoesNotContain(model.SubmittedRequests, r => r.Kind == StorageRequestKind.Write && r.Offset == 0x11600);
        Assert.Equal(1, model.SubmittedRequests.Count(r => r.Kind == StorageRequestKind.Write));

        // PageCache marks page 17 Uncertain, preventing any assumption about 0x11FFB.
        Assert.Equal(PhysicalState.Uncertain, cache.StateOf(DataPageNumber));
        Assert.Contains(new ModelByteRange(0x11000, 0x12000), model.UncertainRanges);

        NativeProgram prog = attempt.Program!;
        EffectReceipt p17Receipt = prog.Progress[0];
        Assert.Equal(EffectState.Uncertain, p17Receipt.State);
        Assert.Equal(0UL, p17Receipt.ProvenBytes);
        Assert.Equal(new ByteRange(0x11000, 0x12000), p17Receipt.PossibleEffect);

        // Live rollback restores D17Before & clears NeedsResolution, then seal CDT1 trace.
        model.WriteRuleSelector = (_, _, _) => WriteTransferRule.CompleteUnflushed;
        Assert.True(cache.ResolveLiveRollback(attempt, sim).Succeeded);
        Assert.Equal(0x2A, model.VisibleBytes[CriticalFileOffset]);

        Assert.True(trace.TryWriteTerminal([], "unqualified-short-write-resolved-by-rollback", virtualTick: 99));
        EffectTraceDecodeResult decoded = EffectTraceCodec.DecodeStream(trace.ToArray());
        Assert.True(decoded.Succeeded);
        Assert.True(decoded.IsQualifiedForExactReplay);
        EffectTraceRecord faultRec = Assert.Single(decoded.Records, r => r.Prefix.EventKind == EffectTraceEventKind.Fault);
        Assert.True(EffectTraceCodec.TryDecodeCompletionReceiptPayload(faultRec.Payload.Span, out CompletionReceiptPayload? comp));
        Assert.Equal(1536UL, comp!.BackendReportedCount);
        Assert.Equal(0UL, comp.ProvenPrefixBytes);
        Assert.Equal(0x11000UL, comp.PossibleEffectStart);
        Assert.Equal(0x12000UL, comp.PossibleEffectEnd);

        overlay.Dispose();
        Conservation.Settled(cache);
    }

    [Fact]
    public void T_EVID_27_non_contiguous_sectors_affect_0x11FFB_with_1536_bytes_and_torn_index_page_exposes_mixed_bytes()
    {
        var fx = new Indexed42To43Fixture();

        // F-199 row 3: three 512-byte sectors 000..1FF, 600..7FF, E00..FFF totaling 1,536 bytes, touching 0x11FFB.
        ModelByteRange[] sectors =
        [
            new ModelByteRange(0x000, 0x200),
            new ModelByteRange(0x600, 0x800),
            new ModelByteRange(0xE00, 0x1000),
        ];
        var model = new StorageEffectModel(fx.BaseImage, fileIncarnation: 1)
        {
            WriteRuleSelector = (offset, _, _) =>
                offset == DataPageNumber * PageSize
                    ? WriteTransferRule.NonContiguousSectors(sectors, nativeError: 1117)
                    : WriteTransferRule.CompleteUnflushed,
        };
        var sim = new SimulatedPositionedFile(model);
        var cache = new PageCache(sim, 1, PageSize, 8);
        cache.NoteExtent(160);

        PrivateOverlay overlay = cache.CreateOverlay(LockerA);
        Assert.True(overlay.Edit(DataPageNumber, new WholePage(fx.D17Final)).Succeeded);

        PublicationAttempt attempt = cache.BeginPublication(overlay).Attempt!;
        Assert.True(attempt.PrepareToDetached(retainBeforeImages: true).Succeeded);
        PublicationOutcome outcome = attempt.Write(sim, new PublicationOptions { RetainBeforeImages = true });

        Assert.False(outcome.Succeeded);
        Assert.Equal(NativeOutcomeKind.Uncertain, attempt.Outcome?.Kind);
        Assert.DoesNotContain(model.SubmittedRequests, r => r.Kind == StorageRequestKind.Write && r.Offset == 0x11600);
        // Critical byte 0x11FFB WAS overwritten inside E00..FFF even though reported count was 1,536!
        Assert.Equal(0x2B, model.VisibleBytes[CriticalFileOffset]);
        Assert.Equal(1536UL, model.SubmittedRequests.Single(r => r.Kind == StorageRequestKind.Write).BackendReportedCount);
        Assert.Equal(PhysicalState.Uncertain, cache.StateOf(DataPageNumber));

        // Torn index page 1 (II-15 §20): combine I90.1 prefix=0 header [0..28) with I90.both mask/entries [28..4096).
        // Creates a third image: FreeCount=3607 disagrees with used=19 (3616-19=3597), and prefix=0 truncates
        // entries 1 and 2 to 1-byte keys (0x2B, 0x32) instead of 5-byte Long keys!
        byte[] tornMixedHeader = new byte[PageSize];
        fx.I90RemoveFirst.AsSpan(0, 28).CopyTo(tornMixedHeader);
        fx.I90AddFirst.AsSpan(28).CopyTo(tornMixedHeader.AsSpan(28));
        IndexPage? mixedDecoded = IndexPages.Decode(tornMixedHeader, FormatDescriptor.Jet4Family, out string? mixedErr);
        Assert.Null(mixedErr);
        Assert.NotNull(mixedDecoded);
        Assert.NotEqual(FormatDescriptor.Jet4Family.IndexPage.EntryAreaBytes - mixedDecoded.Entry(mixedDecoded.Count - 1).End, mixedDecoded.FreeCount);
        Assert.Equal(1, mixedDecoded.Entry(1).Key.Length); // corrupted key length (lost 4-byte prefix 7F800000)

        // Torn index page 2: combine I90.both header/mask [0..480) with I90.0 entry stream [480..4096).
        // Produces a third image where entry 2 reads trailing zeros (DataPage=0, bogus key 7F80000000).
        byte[] tornCorrupt = new byte[PageSize];
        fx.I90AddFirst.AsSpan(0, 480).CopyTo(tornCorrupt);
        fx.I90Before.AsSpan(480).CopyTo(tornCorrupt.AsSpan(480));
        IndexPage? corruptDecoded = IndexPages.Decode(tornCorrupt, FormatDescriptor.Jet4Family, out _);
        Assert.NotNull(corruptDecoded);
        Assert.Equal(3, corruptDecoded.Count);
        Assert.Equal(0u, corruptDecoded.Entry(2).DataPage);

        // Resolve attempt before disposing overlay.
        model.WriteRuleSelector = (_, _, _) => WriteTransferRule.CompleteUnflushed;
        Assert.True(cache.ResolveLiveRollback(attempt, sim).Succeeded);
        overlay.Dispose();
        Conservation.Settled(cache);
    }

    [Fact]
    public void T_EVID_27_T_TXN_40_41_42_unflushed_vs_flush_vs_power_loss_process_death_and_frozen_branch_export()
    {
        var fx = new Indexed42To43Fixture();
        var trace = new EffectTraceBuffer(4096, 256);
        var model = new StorageEffectModel(fx.BaseImage, fileIncarnation: 1, traceBuffer: trace)
        {
            WriteRuleSelector = (_, _, _) => WriteTransferRule.CompleteUnflushed,
        };
        var sim = new SimulatedPositionedFile(model);
        var cache = new PageCache(sim, 1, PageSize, 8);
        cache.NoteExtent(160);

        model.RequestLock("db-write", ownerId: 1, offset: 0x11000, length: PageSize, mode: "Write", generation: 1);
        model.GrantLock("db-write");

        PrivateOverlay overlay = cache.CreateOverlay(LockerA);
        Assert.True(overlay.Edit(DataPageNumber, new WholePage(fx.D17Final)).Succeeded);
        Assert.True(overlay.Edit(IndexLeafPageNumber, new WholePage(fx.I90Final)).Succeeded);
        Assert.True(cache.Publish(overlay, sim, PublicationOptions.Default).Succeeded);

        // CompleteUnflushed: visible byte is 0x2B, but StableBytes still holds 0x2A!
        Assert.Equal(0x2B, model.VisibleBytes[CriticalFileOffset]);
        Assert.Equal(0x2A, model.StableBytes[CriticalFileOffset]);
        Assert.NotEmpty(model.PendingCachedEffects);

        // T-TXN-41: Process death releases process locks while OS volatile cache keeps 0x2B.
        model.SimulateProcessDeath();
        Assert.Equal(ModelLockState.Released, model.NativeLocks["db-write"].State);
        Assert.Equal(0x2B, model.VisibleBytes[CriticalFileOffset]);

        // T-TXN-41: Power/OS loss drops volatile cache back to StableBytes (0x2A) and records model-only persistence event.
        model.SimulatePowerLoss();
        Assert.Equal(0x2A, model.VisibleBytes[CriticalFileOffset]);
        Assert.Empty(model.PendingCachedEffects);
        Assert.All(model.PersistenceEvents, e => Assert.False(e.IsObservedWindowsDurability));

        // Dispose first overlay before creating overlay2 for LockerA.
        overlay.Dispose();

        // Re-apply and flush: StableBytes advances to 0x2B, still explicitly marked model persistence (NOT Windows durability).
        PrivateOverlay overlay2 = cache.CreateOverlay(LockerA);
        Assert.True(overlay2.Edit(DataPageNumber, new WholePage(fx.D17Final)).Succeeded);
        Assert.True(cache.Publish(overlay2, sim, PublicationOptions.Default with
        {
            Policy = ProgramPolicy.CrashOrderData with { FinalFlush = true },
        }).Succeeded);
        Assert.Equal(0x2B, model.StableBytes[CriticalFileOffset]);
        Assert.Contains(model.PersistenceEvents, e => e.ModelRule == "ModelFlushToStable" && !e.IsObservedWindowsDurability);

        // T-TXN-40 & T-EVID-25: Verify real CDT1 trace recorded by SimulatedPositionedFile during PageCache/NativeProgramExecutor run.
        Assert.True(trace.TryWriteTerminal([], "completed", virtualTick: 500));
        EffectTraceDecodeResult decoded = EffectTraceCodec.DecodeStream(trace.ToArray());
        Assert.True(decoded.Succeeded);
        Assert.True(decoded.IsQualifiedForExactReplay);
        Assert.Contains(decoded.Records, r => r.Prefix.EventKind == EffectTraceEventKind.ModelPersistence);

        // T-TXN-42: CrashCutExporter exports immutable frozen branches preserving base image and distinct state keys.
        string baseShaBefore = Convert.ToHexStringLower(SHA256.HashData(fx.BaseImage));
        var unit = fx.OneFinalImageUnit();
        NativeProgram compiled = NativeProgram.Compile(unit, ProgramPolicy.CrashOrderData with { FinalFlush = true }, 1, (ulong)fx.BaseImage.Length).Program!;
        var ctx = new CrashCutContext
        {
            WorkspaceIncarnation = 1,
            PublicationGeneration = 2,
            ActiveLockerIds = [1UL],
            ForceFlushRequested = true,
            OperationLabel = "Indexed42To43",
        };
        CrashCutEnumeration cuts = CrashCutExporter.Enumerate(fx.BaseImage, compiled, CrashCutModel.Default, ctx);

        string exportDir = Path.Combine(Path.GetTempPath(), "calcdb-w53-cuts-" + Guid.NewGuid().ToString("N"));
        try
        {
            TestCrashCutExportResult manifest = CrashCutHostExportHelper.ExportToDirectory(cuts, exportDir);
            Assert.True(File.Exists(manifest.ManifestPath));
            Assert.Equal(cuts.DistinctArtifacts.Count, manifest.DistinctImageCount);
            // Source fixture bytes were never mutated by export.
            Assert.Equal(baseShaBefore, Convert.ToHexStringLower(SHA256.HashData(fx.BaseImage)));

            // Simulate two independent openers reading separate copies of an exported branch: neither mutates the frozen artifact.
            byte[] frozenArtifact = File.ReadAllBytes(manifest.ImageFiles[0]);
            string frozenSha = Convert.ToHexStringLower(SHA256.HashData(frozenArtifact));
            byte[] openerBranch1 = frozenArtifact.ToArray();
            openerBranch1[0] ^= 0xFF; // mutating opener branch 1
            byte[] openerBranch2 = File.ReadAllBytes(manifest.ImageFiles[0]);
            Assert.Equal(frozenSha, Convert.ToHexStringLower(SHA256.HashData(openerBranch2)));
        }
        finally
        {
            if (Directory.Exists(exportDir))
            {
                Directory.Delete(exportDir, recursive: true);
            }
            overlay2.Dispose();
            Conservation.Settled(cache);
        }
    }
}
