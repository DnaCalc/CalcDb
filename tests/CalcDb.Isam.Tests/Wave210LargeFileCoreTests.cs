using System.Buffers.Binary;
using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Wave 210 Track 1 (<c>W-13/large-file-core</c>, Book v1.2 Addendum <c>A-04</c>, <c>Astra C1</c>/<c>C2</c>/<c>C3</c>):
/// <list type="bullet">
///   <item><c>NewDatabaseSynthesizer</c> 42-page <c>LargeCapable</c> ACCDB with exact 63-byte inline <c>CalcDbLargeFile = True</c> (<c>0xFF</c>, 15-char layout per <c>b1675b0488.a1</c>) + external <c>SingleRow</c> read/write/toggle/refusal;</item>
///   <item>Exact <c>StandardMaxPages = 524,287</c> wall (<c>DAO 3049</c> clean rollback) over virtual sparse <see cref="IPositionedFile"/> (0 disk bytes);</item>
///   <item><c>LargeActive</c> multi-block GlobalMap (&gt;17 ptrs up to 513 ptrs / 64 GiB) + <c>ulong</c> byte-offset safety past 2 GiB, 32 GiB, and 64 GiB (Block 512 tail clear);</item>
///   <item><c>D-LARGE-5</c> UsageMap relocation to dedicated <c>owner = 0</c> page with 0 <see cref="NativeImageInspector"/> Fault findings;</item>
///   <item>All phases, failure edges, quarantine, and post-seal monotonicity invariants of <see cref="LargeFileSealStateMachine"/>.</item>
/// </list>
/// </summary>
public sealed class Wave210LargeFileCoreTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly DateTime FixedTimestamp = new(2026, 12, 28, 12, 0, 0, DateTimeKind.Unspecified);

    /// <summary>
    /// In-memory sparse/virtual <see cref="IPositionedFile"/> supporting full 64 GiB (<c>16,777,216</c> pages)
    /// without allocating multi-GB RAM or touching the filesystem (storing only populated 4 KiB pages in a dictionary).
    /// </summary>
    private sealed class SparseVirtualDatabaseFile : IPositionedFile
    {
        private readonly Dictionary<ulong, byte[]> _pages = [];
        private readonly int _pageSize;
        private ulong _extent;
        private ulong _requestSeq;

        public SparseVirtualDatabaseFile(byte[][] initialPages, ulong virtualExtentPages, int pageSize = 4096)
        {
            _pageSize = pageSize;
            for (int i = 0; i < initialPages.Length; i++)
            {
                _pages[(ulong)i] = initialPages[i].ToArray();
            }
            _extent = Math.Max((ulong)initialPages.Length, virtualExtentPages) * (ulong)pageSize;
        }

        public ulong Incarnation => 1;
        public FileIdentity Identity { get; } = new("VOL-210", "FILE-SPARSE-64G", "VirtualSparse");
        public int PopulatedPageCount => _pages.Count;

        public void SetPage(ulong pageNumber, byte[] pageBytes)
        {
            _pages[pageNumber] = pageBytes.ToArray();
            ulong neededExtent = (pageNumber + 1UL) * (ulong)_pageSize;
            if (neededExtent > _extent)
            {
                _extent = neededExtent;
            }
        }

        public byte[] GetPageCopy(ulong pageNumber) =>
            _pages.TryGetValue(pageNumber, out byte[]? stored) ? stored.ToArray() : new byte[_pageSize];

        public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default)
        {
            ulong ps = (ulong)_pageSize;
            ulong end = offset + (ulong)buffer.Length;
            ulong reqId = ++_requestSeq;
            if (offset >= _extent)
            {
                return new TransferReceipt
                {
                    FileIncarnation = Incarnation,
                    RequestId = reqId,
                    RequestGeneration = 1,
                    Attempted = new ByteRange(offset, end),
                    Status = TransferStatus.EndOfFile,
                    BackendReportedCount = 0,
                    ProvenPrefixBytes = 0,
                };
            }
            ulong readable = Math.Min((ulong)buffer.Length, _extent - offset);
            int copied = 0;
            while ((ulong)copied < readable)
            {
                ulong curOff = offset + (ulong)copied;
                ulong pg = curOff / ps;
                int inPage = (int)(curOff % ps);
                int chunk = (int)Math.Min((ulong)(_pageSize - inPage), readable - (ulong)copied);
                if (_pages.TryGetValue(pg, out byte[]? data))
                {
                    data.AsSpan(inPage, chunk).CopyTo(buffer.Span.Slice(copied, chunk));
                }
                else
                {
                    buffer.Span.Slice(copied, chunk).Clear();
                }
                copied += chunk;
            }
            TransferStatus status = (ulong)copied == (ulong)buffer.Length ? TransferStatus.Complete : TransferStatus.EndOfFile;
            return new TransferReceipt
            {
                FileIncarnation = Incarnation,
                RequestId = reqId,
                RequestGeneration = 1,
                Attempted = new ByteRange(offset, end),
                Status = status,
                BackendReportedCount = (ulong)copied,
                ProvenPrefixBytes = (ulong)copied,
            };
        }

        public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default)
        {
            ulong ps = (ulong)_pageSize;
            ulong end = offset + (ulong)buffer.Length;
            ulong reqId = ++_requestSeq;
            int written = 0;
            while (written < buffer.Length)
            {
                ulong curOff = offset + (ulong)written;
                ulong pg = curOff / ps;
                int inPage = (int)(curOff % ps);
                int chunk = Math.Min(_pageSize - inPage, buffer.Length - written);
                if (!_pages.TryGetValue(pg, out byte[]? data))
                {
                    data = new byte[_pageSize];
                    _pages[pg] = data;
                }
                buffer.Span.Slice(written, chunk).CopyTo(data.AsSpan(inPage, chunk));
                written += chunk;
            }
            if (end > _extent)
            {
                _extent = end;
            }
            return new TransferReceipt
            {
                FileIncarnation = Incarnation,
                RequestId = reqId,
                RequestGeneration = 1,
                Attempted = new ByteRange(offset, end),
                Status = TransferStatus.Complete,
                BackendReportedCount = (ulong)written,
                ProvenPrefixBytes = (ulong)written,
            };
        }

        public FileOperationResult Flush() => new(true, null, "Flush");
        public ulong GetExtent() => _extent;
        public FileOperationResult SetExtent(ulong extent)
        {
            _extent = extent;
            return new FileOperationResult(true, null, "SetExtent");
        }
        public void Dispose() { }
    }

    private sealed class NoRules : IMutationRuleBinder
    {
        public static NoRules Instance { get; } = new();
        public IFieldDefault? BindDefault(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted) { notAdmitted = null; return null; }
        public IMutationRule? BindFieldRule(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted) { notAdmitted = null; return null; }
        public IMutationRule? BindTableRule(TableDefinition table, string text, out string? notAdmitted) { notAdmitted = null; return null; }
    }

    private sealed class MemorySession : IPublicationTarget, IDisposable
    {
        private readonly bool _exclusive;
        public MemoryDatabaseFile File { get; }
        public PageCache Cache { get; }
        public TransactionCoordinator Workspace { get; }
        public ulong Pages { get; private set; }

        public MemorySession(byte[] startBytes, bool exclusive = true)
        {
            _exclusive = exclusive;
            File = new MemoryDatabaseFile([.. startBytes], D.PageSize);
            Cache = new PageCache(File, File.Incarnation, D.PageSize, 256);
            Pages = File.PageCount;
            Workspace = new TransactionCoordinator(new LockerId(1))
            {
                Publisher = this,
                Clock = static () => TimeSpan.Zero,
            };
        }

        public bool IsExclusiveSession(PageCache cache) => _exclusive;

        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return File;
        }

        public void SyncExtent() => Pages = Math.Max(Pages, Math.Max(File.PageCount, Cache.KnownExtentPages));

        public SchemaWriter Writer()
        {
            SyncExtent();
            CatalogSnapshot cat = CatalogBootstrap.Open(Cache, D, Pages, out CatalogFailure? fail, readProperties: true)!;
            Assert.True(cat is not null, fail?.Detail);
            return new SchemaWriter(Cache, D, cat, Pages, NewDatabaseRequest.GeneralLegacySort);
        }

        public byte[] Snapshot() => File.Snapshot();
        public void Dispose() => File.Dispose();
    }

    private static TableDefinition DecodeSinglePageTDef(byte[] pageBytes, uint pageNumber)
    {
        ReadOnlyMemory<byte> mem = pageBytes;
        TableDefSegmentView? view = TableDefSegmentView.Open(pageNumber, p => p == pageNumber ? mem : null, D, 1, out string? openFail);
        Assert.Null(openFail);
        TableDefinition? def = TableDefDecoder.Decode(view!, pageNumber, D, out string? decFail);
        Assert.Null(decFail);
        return def!;
    }

    private static ReadOnlyMemory<byte>? PinPageCopy(PageCache cache, uint page)
    {
        using PagePin? pin = cache.Pin(page).Pin;
        return pin?.Bytes.ToArray();
    }

    private static byte[] ApplyEditsToImage(byte[] baseImage, IReadOnlyList<PageEdit> edits)
    {
        ulong maxPage = (ulong)(baseImage.Length / D.PageSize);
        foreach (PageEdit e in edits)
        {
            if (e.Page + 1UL > maxPage)
            {
                maxPage = e.Page + 1UL;
            }
        }
        byte[] result = new byte[checked((int)(maxPage * (ulong)D.PageSize))];
        baseImage.CopyTo(result, 0);
        foreach (PageEdit e in edits)
        {
            e.Delta.Apply(result.AsSpan(checked((int)(e.Page * (uint)D.PageSize)), D.PageSize));
        }
        return result;
    }

    [Fact]
    public void NewDatabaseSynthesizer_LargeFileMode_emits_42_page_LargeCapable_ACCDB_matching_b1675b0488()
    {
        NewDatabaseRequest request = NewDatabaseRequest.AccdbGeneral(FixedTimestamp) with { LargeFileMode = true };
        byte[][] pages = NewDatabaseSynthesizer.SynthesizePages(request, D);

        // Exact 42-page layout (172,032 bytes), unmodified Page 0 (0x02, NOT sealed).
        Assert.Equal(NewDatabaseSynthesizer.Accdb2007PageCount, pages.Length);
        Assert.Equal(0x02, pages[0][D.Header.Version.Offset]);
        Assert.Equal(ProfileRefusal.None, ProfileSelector.Select(pages[0], out FileProfile? profile, D));
        Assert.False(profile!.IsLargeFileSealed);

        // Standalone 63-byte MR2 blob ("CalcDbLargeFile" = True, 15 UTF-16 chars) matches the 63-byte inline MR2 framing
        // verified by sealed evidence/r-large-1/lfm-prop-accdb (b1675b0488.a1) byte-for-byte (with Book v1.3 RC-65 name)!
        byte[] expectedInlineField = Convert.FromHexString(
            "3f0000800000000000000000"
            + "4d5232002600000080001e00430061006c006300440062004c006100720067006500460069006c006500"
            + "1500000000000600000000000900000100000100ff");
        byte[] actualStandalone = LargeFileProperty.EncodeStandaloneBlob(enabled: true);
        Assert.Equal(63, actualStandalone.Length);
        Assert.Equal(expectedInlineField, LongValuePlan.EncodeInline(actualStandalone));

        // Verify the exact 75-byte inline LvProp sequence appears on Page 17!
        Assert.True(pages[17].AsSpan().IndexOf(expectedInlineField) >= 0, "Expected exact 75-byte inline CalcDbLargeFile LvProp on Page 17.");

        // Read back through CatalogBootstrap + LargeFileProperty + LargeFileAdmissionPolicy.
        byte[] image = NewDatabaseSynthesizer.SynthesizeImage(request, D);
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 128);

        Assert.True(LargeFileProperty.TryRead(cache, D, 42, out bool? enabled, out string? readFail), readFail);
        Assert.True(enabled);

        LargeFileAdmissionDecision admission = LargeFileProperty.EvaluateAdmission(cache, D, 42, out string? admFail);
        Assert.Null(admFail);
        Assert.Equal(LargeFileState.LargeCapable, admission.State);
        Assert.True(admission.AllowsSharedReadWrite);

        // NativeImageInspector passes with 0 Faults.
        NativeImageReport report = NativeImageInspector.VerifyStandalone(image, D);
        Assert.DoesNotContain(report.Findings, f => f.Severity == StructuralSeverity.Fault);

        // Jet 4 MDB refuses LargeFileMode = true.
        NewDatabaseRequest mdbReq = NewDatabaseRequest.Jet4MdbGeneral(FixedTimestamp) with { LargeFileMode = true };
        Assert.Throws<ArgumentException>(() => NewDatabaseSynthesizer.SynthesizePages(mdbReq, D));
    }

    [Fact]
    public void LargeFileProperty_TrySet_toggles_promotes_external_SingleRow_and_refuses_Jet4_BeginTrans_and_LargeActive_disable()
    {
        // Start with Standard ACCDB, append AppTitle + CalcDbLargeFile so LvProp promotes to external SingleRow (b1675b0488.a1 Case B).
        byte[] accdbImage = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        using (var sess = new MemorySession(accdbImage, exclusive: true))
        {
            Assert.True(LargeFileProperty.TryRead(sess.Cache, D, sess.Pages, out bool? initial, out _));
            Assert.Null(initial);

            CatalogSnapshot snap = CatalogBootstrap.Open(sess.Cache, D, sess.Pages, out _, readProperties: true)!;
            CatalogEntry msysDb = LargeFileProperty.FindMSysDbEntry(snap, D)!;

            // Append AppTitle (text) to push MSysDb.LvProp past 64 bytes once CalcDbLargeFile is added -> external SingleRow LVAL.
            Assert.True(TextCodec.TryEncode("MyLargeApplicationTitle", unicodeCompression: false, out byte[]? titleBytes, out _));
            SchemaOutcome r1 = sess.Writer().MutateUserProperty(
                sess.Workspace,
                msysDb.Root,
                "Database (MSysDb)",
                PropertySectionKind.ObjectValues,
                "",
                "AppTitle",
                new StoredProperty("AppTitle", 0x00, NativeTypes.Text, titleBytes!),
                isAppend: true);
            Assert.True(r1.Accepted.Accepted, r1.Refused?.NotWritten ?? r1.Accepted.Detail);
            sess.SyncExtent();

            SchemaOutcome r2 = LargeFileProperty.TrySet(sess.Writer(), sess.Workspace, sess.Cache, D, sess.Pages, enabled: true);
            Assert.True(r2.Accepted.Accepted, r2.Refused?.NotWritten ?? r2.Accepted.Detail);
            sess.SyncExtent();
            Assert.True(sess.Pages > 42, "Expected external SingleRow LVAL promotion alongside AppTitle.");

            // Read back from external SingleRow LVAL!
            Assert.True(LargeFileProperty.TryRead(sess.Cache, D, sess.Pages, out bool? promotedEnabled, out string? extFail), extFail);
            Assert.True(promotedEnabled);

            // Toggle True -> False.
            SchemaOutcome rFalse = LargeFileProperty.TrySet(sess.Writer(), sess.Workspace, sess.Cache, D, sess.Pages, enabled: false);
            Assert.True(rFalse.Accepted.Accepted, rFalse.Refused?.NotWritten ?? rFalse.Accepted.Detail);
            sess.SyncExtent();
            Assert.True(LargeFileProperty.TryRead(sess.Cache, D, sess.Pages, out bool? afterFalse, out _));
            Assert.False(afterFalse);

            // Refused inside BeginTrans (DAO 3246, A-04 §2.2).
            sess.Workspace.BeginTrans();
            SchemaOutcome rInTxn = LargeFileProperty.TrySet(sess.Writer(), sess.Workspace, sess.Cache, D, sess.Pages, enabled: true);
            Assert.True(rInTxn.Refused.HasValue);
            Assert.Equal(3246, rInTxn.Refused!.Value.Error);
            sess.Workspace.Rollback();

            // Re-enable True, then seal Page 0 -> LargeActive, and confirm disabling fails DAO 3219.
            SchemaOutcome rReEnable = LargeFileProperty.TrySet(sess.Writer(), sess.Workspace, sess.Cache, D, sess.Pages, enabled: true);
            Assert.True(rReEnable.Accepted.Accepted, rReEnable.Refused?.NotWritten ?? rReEnable.Accepted.Detail);
            sess.SyncExtent();

            byte[] currentImage = sess.Snapshot();
            Assert.True(DatabaseHeader.TrySetLargeFileSeal(currentImage.AsSpan(0, D.PageSize), D, out _));
            using var sealedSess = new MemorySession(currentImage, exclusive: true);
            {
                SchemaOutcome disableSealed = LargeFileProperty.TrySet(sealedSess.Writer(), sealedSess.Workspace, sealedSess.Cache, D, sealedSess.Pages, enabled: false);
                Assert.True(disableSealed.Refused.HasValue);
                Assert.Equal(3219, disableSealed.Refused!.Value.Error);

                SchemaOutcome removeSealed = LargeFileProperty.TrySet(sealedSess.Writer(), sealedSess.Workspace, sealedSess.Cache, D, sealedSess.Pages, enabled: null);
                Assert.True(removeSealed.Refused.HasValue);
                Assert.Equal(3219, removeSealed.Refused!.Value.Error);

                // DDL adding BIGINT column on sealed 0x82 Ace2007 upgrades Page 0 to 0x85 preserving 0x80 seal!
                ulong tsBits = SchemaWriter.DateBits(FixedTimestamp);
                SchemaOutcome ddlBigInt = sealedSess.Writer().CreateTable(
                    sealedSess.Workspace,
                    new CreateTableRequest(
                        "BigT",
                        [new NewField("ID", NewFieldType.Long), new NewField("Big", NewFieldType.BigInt)],
                        SchemaRoute.Sql),
                    tsBits,
                    tsBits);
                Assert.True(ddlBigInt.Accepted.Accepted, ddlBigInt.Refused?.NotWritten ?? ddlBigInt.Accepted.Detail);
                byte[] afterDdl = sealedSess.Snapshot();
                Assert.Equal(0x85, afterDdl[D.Header.Version.Offset]);
            }
        }

        // Jet 4 MDB refuses LargeFileProperty.TrySet with DAO 3001.
        byte[] mdbImage = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.Jet4MdbGeneral(FixedTimestamp), D);
        using (var mdbSess = new MemorySession(mdbImage, exclusive: true))
        {
            SchemaOutcome mdbSet = LargeFileProperty.TrySet(mdbSess.Writer(), mdbSess.Workspace, mdbSess.Cache, D, mdbSess.Pages, enabled: true);
            Assert.True(mdbSet.Refused.HasValue);
            Assert.Equal(3001, mdbSet.Refused!.Value.Error);
        }
    }

    [Fact]
    public void Standard_ACCDB_enforces_exact_524287_page_wall_with_DAO_3049_and_clean_rollback_over_sparse_virtual_file()
    {
        // Build a virtual sparse Standard ACCDB sitting right at page 524,286 (one page below ACE's 524,287 wall).
        byte[][] basePages = NewDatabaseSynthesizer.SynthesizePages(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        const uint Block16Base = 16u * 32_736u; // 523,776
        const uint BmpBlock16Page = 523_776u;

        // Place a Type 0x01 global map on Page 1 with 17 pointers (blocks 0..15 full, block 16 = page 523,776).
        uint[] globalPtrs = new uint[17];
        for (int b = 0; b < 16; b++)
        {
            globalPtrs[b] = (uint)(45 + b);
        }
        globalPtrs[16] = BmpBlock16Page;

        DataPages.Initialize(basePages[1], owner: 1, D);
        Assert.True(DataPages.TryAppendRow(basePages[1], MapDeclaration.EncodeReference(globalPtrs, D), D, out _, out _));
        Assert.True(DataPages.TryAppendRow(basePages[1], MapDeclaration.EncodeInline(0, [], D), D, out _, out _));

        // Add a user table T at TDEF page 42, Map page 43 (initially empty OwnedMap/FreeMap so next insert must allocate a data page).
        var tSpec = new TableDefSpec(
            TableType: 0x4E,
            RowCount: 0,
            AutoNumber: 0,
            MaxColumns: 1,
            VariableColumns: 0,
            OwnedMap: new RowLocator(43, 0),
            FreeMap: new RowLocator(43, 1),
            Columns: [new ColumnSpec("V", NativeTypes.Long, 0, 0, 0, 0, 0x01, 0, 0, 4)],
            PhysicalIndexes: [],
            LogicalIndexes: [],
            LvalColumnMaps: []);
        byte[] tdef42 = new byte[D.PageSize];
        TableDefEncoder.Encode(tdef42, tSpec, D);
        byte[] map43 = new byte[D.PageSize];
        MapPages.Initialize(map43, [[], []], D);

        using var sparse = new SparseVirtualDatabaseFile(basePages, virtualExtentPages: 524_286UL);
        sparse.SetPage(42, tdef42);
        sparse.SetPage(43, map43);

        // Full 0x05 bitmap pages for blocks 0..15 (all 0 = allocated).
        byte[] fullBmp = new byte[D.PageSize];
        fullBmp[0] = 0x05;
        fullBmp[1] = 0x01;
        for (int b = 0; b < 16; b++)
        {
            sparse.SetPage((ulong)(45 + b), fullBmp);
        }

        // Block 16 bitmap page: pages 523,776..524,285 allocated (0); page 524,286 (bit 510) AND tail bits 511..32,735 = 1
        // matching ACE 16 LFM-PAGE1 (700870f244.a1: bit 511 = 0x80 at byte 0x43).
        byte[] bmp16 = new byte[D.PageSize];
        bmp16[0] = 0x05;
        bmp16[1] = 0x01;
        bmp16.AsSpan(D.Map.BitmapPageBodyOffset).Fill(0xFF);
        for (uint p = Block16Base; p < 524_286u; p++)
        {
            int bit = (int)(p - Block16Base);
            bmp16[D.Map.BitmapPageBodyOffset + (bit / 8)] &= (byte)~(1 << (bit % 8));
        }
        sparse.SetPage(BmpBlock16Page, bmp16);

        var source = new FilePageSource(sparse, (uint)D.PageSize, LargeFileMode.LargeFileMaxPageNumber, LargeFileMode.LargeFileMaxExtentBytes);
        var cache = new PageCache(source, sparse.Incarnation, D.PageSize, 128);

        // 1. Allocating page 524,286 (the 524,287th page, exact ACE ceiling) SUCCEEDS.
        var alloc = new PageAllocator(cache, D, extentPages: 524_286UL);
        Assert.Equal(LargeFileMode.StandardMaxPages, alloc.MaxPages);
        List<PageEdit> edits = [];
        Assert.True(alloc.TryAllocate(seen: null, edits, out uint lastValidPage, out string? okFail), okFail);
        Assert.Equal(524_286u, lastValidPage);
        Assert.Equal(524_287UL, alloc.ExtentPages);
        Assert.False(alloc.HitDatabaseSizeLimit);

        // Apply that allocation (clear bit 510 in Block 16) to the sparse file so extent is now 524,287.
        byte[] bmp16After = sparse.GetPageCopy(BmpBlock16Page);
        foreach (PageEdit e in edits)
        {
            Assert.Equal(BmpBlock16Page, e.Page);
            e.Delta.Apply(bmp16After);
        }
        sparse.SetPage(BmpBlock16Page, bmp16After);
        sparse.SetPage(524_286UL, new byte[D.PageSize]);

        // Verify bit 511 (page 524,287 = 0x80 at byte 0x43) is still 1 (unallocatable in Standard mode).
        Assert.Equal(0x80, bmp16After[D.Map.BitmapPageBodyOffset + (511 / 8)]);

        // 2. Attempting to allocate page 524,287 via SameWidthWriter.CompileInsert MUST fail with DAO 3049 (0x800A0BE9) and zero mutations!
        var cacheAtWall = new PageCache(source, sparse.Incarnation, D.PageSize, 128);
        TableDefinition tDef = DecodeSinglePageTDef(tdef42, 42);
        var writer = new SameWidthWriter(new TableFootprints(cacheAtWall, D, tDef, pageCount: 524_287UL));
        using MutationSemantics semantics = MutationSemantics.Compile("T", tDef, properties: null, NoRules.Instance, D.IndexDescriptor);

        CompiledChange blocked = writer.CompileInsert(semantics, [new NativeValue(NativeKind.Long) { Integer = 42 }], autoNumberFloor: null);
        Assert.Null(blocked.Change);
        Assert.NotNull(blocked.Error);
        Assert.Equal(MutationError.DatabaseSizeLimit, blocked.Error!.Value.Number);
        Assert.Equal(unchecked((int)0x800A0BE9), blocked.Error.Value.Scode);
        Assert.Equal(524_287UL * (ulong)D.PageSize, sparse.GetExtent());
        Assert.Equal(0x80, sparse.GetPageCopy(BmpBlock16Page)[D.Map.BitmapPageBodyOffset + (511 / 8)]);
    }

    [Fact]
    public void LargeActive_ACCDB_allocates_past_2GiB_32GiB_and_64GiB_block512_with_ulong_offsets_and_block512_tail_clear()
    {
        byte[][] basePages = NewDatabaseSynthesizer.SynthesizePages(NewDatabaseRequest.AccdbGeneral(FixedTimestamp) with { LargeFileMode = true }, D);
        Assert.True(DatabaseHeader.TrySetLargeFileSeal(basePages[0], D, out _));
        Assert.Equal(0x82, basePages[0][D.Header.Version.Offset]);

        // Set up Page 1 with 17 full blocks (0..16), where Block 16 has bits 0..510 allocated and bit 511 (page 524,287) free!
        uint[] ptrs17 = new uint[17];
        for (int b = 0; b < 16; b++)
        {
            ptrs17[b] = (uint)(45 + b);
        }
        ptrs17[16] = 523_776u;

        DataPages.Initialize(basePages[1], owner: 1, D);
        Assert.True(DataPages.TryAppendRow(basePages[1], MapDeclaration.EncodeReference(ptrs17, D), D, out _, out _));
        Assert.True(DataPages.TryAppendRow(basePages[1], MapDeclaration.EncodeInline(0, [], D), D, out _, out _));

        using var sparse = new SparseVirtualDatabaseFile(basePages, virtualExtentPages: 524_287UL);
        byte[] fullBmp = new byte[D.PageSize];
        fullBmp[0] = 0x05;
        fullBmp[1] = 0x01;
        for (int b = 0; b < 16; b++)
        {
            sparse.SetPage((ulong)(45 + b), fullBmp);
        }
        byte[] bmp16 = new byte[D.PageSize];
        bmp16[0] = 0x05;
        bmp16[1] = 0x01;
        bmp16.AsSpan(D.Map.BitmapPageBodyOffset).Fill(0xFF);
        for (int bit = 0; bit <= 510; bit++)
        {
            bmp16[D.Map.BitmapPageBodyOffset + (bit / 8)] &= (byte)~(1 << (bit % 8));
        }
        sparse.SetPage(523_776UL, bmp16);

        var source = new FilePageSource(sparse, (uint)D.PageSize, LargeFileMode.LargeFileMaxPageNumber, LargeFileMode.LargeFileMaxExtentBytes);
        var cache2G = new PageCache(source, sparse.Incarnation, D.PageSize, 128);

        // 1. Sealed LargeActive lifts the 524,287 wall: allocates 524,287 and 524,288 (exact 2 GiB byte offset > int.MaxValue)!
        var alloc2G = new PageAllocator(cache2G, D, extentPages: 524_287UL);
        Assert.Equal(LargeFileMode.LargeFileMaxPages, alloc2G.MaxPages);
        Assert.Equal(513, alloc2G.MaxReferenceMapPointers);

        List<PageEdit> edits = [];
        Assert.True(alloc2G.TryAllocate(seen: null, edits, out uint p524287, out string? f1), f1);
        Assert.Equal(524_287u, p524287);
        Assert.True(alloc2G.CrossedStandardExtent);

        Assert.True(alloc2G.TryAllocate(seen: null, edits, out uint p524288, out string? f2), f2);
        Assert.Equal(524_288u, p524288);

        // Write and read back page 524,288 (byte offset 0x8000_0000 = 2,147,483,648UL) through FilePageSource + PageCache!
        byte[] marker2G = new byte[D.PageSize];
        BinaryPrimitives.WriteUInt64LittleEndian(marker2G, 0xCAFE_BABE_0008_0000UL);
        sparse.SetPage(524_288UL, marker2G);
        using (PagePin? pin2G = cache2G.Pin(524_288UL).Pin)
        {
            Assert.NotNull(pin2G);
            Assert.Equal(0xCAFE_BABE_0008_0000UL, BinaryPrimitives.ReadUInt64LittleEndian(pin2G!.Bytes));
        }

        // 2. Grow Page 1 past 17 pointers into Block 17 (18 pointers = 73 bytes)!
        sparse.SetPage(523_776UL, fullBmp); // Mark Block 16 completely full.
        sparse.SetExtent(556_512UL * (ulong)D.PageSize);
        var cacheB17 = new PageCache(source, sparse.Incarnation, D.PageSize, 128);
        var allocB17 = new PageAllocator(cacheB17, D, extentPages: 556_512UL);
        List<PageEdit> b17Edits = [];
        Assert.True(allocB17.TryAllocate(seen: null, b17Edits, out uint pB17, out string? fB17), fB17);
        Assert.Equal(556_512u, pB17);
        Assert.True(allocB17.PromotedOrExtendedGlobalMap);
        Assert.True(allocB17.CrossedStandardExtent);

        // Apply Page 1 edit and verify 18 pointers decoded cleanly.
        byte[] page1AfterB17 = sparse.GetPageCopy(1);
        foreach (PageEdit e in b17Edits.Where(e => e.Page == 1))
        {
            e.Delta.Apply(page1AfterB17);
        }
        SlotView p1Slot = DataPages.CheckedSlot(page1AfterB17, D.Map.GlobalFreeSlot, D, out _)!.Value;
        MapDeclaration p1Decl = MapDeclaration.Decode(page1AfterB17.AsSpan(p1Slot.Start, p1Slot.Length), D, out _)!;
        Assert.Equal(18, p1Decl.BitmapPages.Count);
        Assert.Equal(556_513u, p1Decl.BitmapPages[17]);

        // 3. Test 32 GiB sign-bit page (0x0080_0000 = 8,388,608) + 64 GiB Block 512 (513 pointers = 2,053 bytes) + Block 512 tail clear!
        uint[] ptrs512 = new uint[512];
        for (int b = 0; b < 512; b++)
        {
            ptrs512[b] = (uint)(100 + b);
            sparse.SetPage((ulong)(100 + b), fullBmp);
        }
        byte[] page1At512 = new byte[D.PageSize];
        DataPages.Initialize(page1At512, owner: 1, D);
        Assert.True(DataPages.TryAppendRow(page1At512, MapDeclaration.EncodeReference(ptrs512, D), D, out _, out _));
        Assert.True(DataPages.TryAppendRow(page1At512, MapDeclaration.EncodeInline(0, [], D), D, out _, out _));
        sparse.SetPage(1, page1At512);

        const uint Block512Start = 512u * 32_736u; // 16,760,832
        sparse.SetExtent((ulong)Block512Start * (ulong)D.PageSize);

        // Verify 32 GiB page round-trip through FilePageSource + PageCache.
        byte[] marker32G = new byte[D.PageSize];
        BinaryPrimitives.WriteUInt64LittleEndian(marker32G, 0x3232_3232_0080_0000UL);
        sparse.SetPage(8_388_608UL, marker32G);
        var cache64G = new PageCache(source, sparse.Incarnation, D.PageSize, 128);
        using (PagePin? pin32G = cache64G.Pin(8_388_608UL).Pin)
        {
            Assert.NotNull(pin32G);
            Assert.Equal(0x3232_3232_0080_0000UL, BinaryPrimitives.ReadUInt64LittleEndian(pin32G!.Bytes));
        }

        // Extend Page 1 to 513 pointers (Block 512) and verify tail bits 16,384..32,735 are 0 (unallocatable)!
        var allocB512 = new PageAllocator(cache64G, D, extentPages: Block512Start);
        List<PageEdit> b512Edits = [];
        Assert.True(allocB512.TryAllocate(seen: null, b512Edits, out uint pB512, out string? fB512), fB512);
        Assert.Equal(Block512Start, pB512);

        PageEdit bmp512Edit = b512Edits.Single(e => e.Page == Block512Start + 1u);
        byte[] bmp512Bytes = new byte[D.PageSize];
        bmp512Edit.Delta.Apply(bmp512Bytes);
        // Bit 16,383 (page 16,777,215 = 0x00FF_FFFF) MUST be free (1)!
        Assert.NotEqual(0, bmp512Bytes[D.Map.BitmapPageBodyOffset + (16_383 / 8)] & (1 << (16_383 % 8)));
        // Every tail bit 16,384..32,735 (pages >= 16,777,216 = 0x0100_0000) MUST be cleared (0)!
        for (int off = D.Map.BitmapPageBodyOffset + (LargeFileMode.LastBlockValidBits / 8); off < D.PageSize; off++)
        {
            Assert.Equal(0x00, bmp512Bytes[off]);
        }

        // Apply Block 512 with ONLY page 16,777,215 free -> allocating it succeeds, then 16,777,216 fails DAO 3049!
        byte[] bmp512LastFree = new byte[D.PageSize];
        bmp512LastFree[0] = 0x05;
        bmp512LastFree[1] = 0x01;
        bmp512LastFree[D.Map.BitmapPageBodyOffset + (16_383 / 8)] = (byte)(1 << (16_383 % 8));
        byte[] page1At513 = page1At512.ToArray();
        foreach (PageEdit e in b512Edits.Where(e => e.Page == 1))
        {
            e.Delta.Apply(page1At513);
        }
        sparse.SetPage(1, page1At513);
        sparse.SetPage(Block512Start + 1u, bmp512LastFree);
        sparse.SetExtent(LargeFileMode.LargeFileMaxPageNumber * (ulong)D.PageSize);

        var cacheCeiling = new PageCache(source, sparse.Incarnation, D.PageSize, 128);
        var allocCeiling = new PageAllocator(cacheCeiling, D, extentPages: LargeFileMode.LargeFileMaxPageNumber);
        List<PageEdit> lastEdits = [];
        Assert.True(allocCeiling.TryAllocate(seen: null, lastEdits, out uint pMax, out string? fMax), fMax);
        Assert.Equal(LargeFileMode.LargeFileMaxPageNumber, pMax); // 16,777,215 = 0x00FF_FFFF!

        // Next allocation MUST refuse with HitDatabaseSizeLimit (cannot allocate 16,777,216 / Block 513).
        Assert.False(allocCeiling.TryAllocate(seen: null, lastEdits, out _, out string? over64Fail));
        Assert.True(allocCeiling.HitDatabaseSizeLimit);
        Assert.Contains("3049", over64Fail!, StringComparison.Ordinal);
    }

    [Fact]
    public void D_LARGE_5_UsageMap_relocation_moves_overflowing_map_to_dedicated_owner0_page_with_zero_NativeImageInspector_faults()
    {
        // Build a valid LargeActive ACCDB with user table T via SchemaWriter.
        byte[] baseImg = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp) with { LargeFileMode = true }, D);
        Assert.True(DatabaseHeader.TrySetLargeFileSeal(baseImg.AsSpan(0, D.PageSize), D, out _));

        using var sess = new MemorySession(baseImg, exclusive: true);
        ulong tsBits = SchemaWriter.DateBits(FixedTimestamp);
        SchemaOutcome createOut = sess.Writer().CreateTable(
            sess.Workspace,
            new CreateTableRequest(
                "T",
                [new NewField("ID", NewFieldType.Long, Required: true), new NewField("V", NewFieldType.Long)],
                SchemaRoute.Sql),
            tsBits,
            tsBits);
        Assert.True(createOut.Accepted.Accepted, createOut.Refused?.NotWritten ?? createOut.Accepted.Detail);
        sess.SyncExtent();

        // Locate table T and fill its shared UsageMap page with extra valid inline map slots so expanding
        // T.OwnedMap to a 2,053-byte (513-ptr) Type 0x01 declaration cannot fit on the shared map page!
        CatalogSnapshot snap = CatalogBootstrap.Open(sess.Cache, D, sess.Pages, out _, readProperties: true)!;
        CatalogEntry tEntry = snap.LocalTables(D).Single(e => e.Name == "T");
        uint tdefPage = (uint)tEntry.Id;
        TableDefinition tDef = TableDefDecoder.Decode(
            TableDefSegmentView.Open(tdefPage, p => PinPageCopy(sess.Cache, p), D, 16, out _)!,
            tdefPage, D, out _)!;

        uint sharedMapPage = tDef.OwnedMap.Page;
        byte[] image = sess.Snapshot();
        byte[] paddedMapPage = image.AsSpan((int)(sharedMapPage * D.PageSize), D.PageSize).ToArray();
        // Append 35 valid 69-byte dummy inline maps (35 * 71 = 2,485 B) leaving ~1,450 B free (< 2,053 B needed for 513-ptr Type 0x01).
        byte[] dummyInline = MapDeclaration.EncodeInline(0, [], D);
        for (int i = 0; i < 35; i++)
        {
            Assert.True(DataPages.TryAppendRow(paddedMapPage, dummyInline, D, out _, out _));
        }
        paddedMapPage.CopyTo(image.AsSpan((int)(sharedMapPage * D.PageSize), D.PageSize));

        // Reopen with padded map page and trigger D-LARGE-5 relocation via UsageMapRelocator.
        using var relocSess = new MemorySession(image, exclusive: true);
        var alloc = new PageAllocator(relocSess.Cache, D, relocSess.Pages);
        List<PageEdit> edits = [];

        // Allocate one real 0x05 bitmap page (block 0, empty) and build a 513-pointer Type 0x01 map (2,053 bytes).
        Assert.True(alloc.TryAllocate(seen: null, edits, out uint bmp0Page, out string? bmpFail), bmpFail);
        byte[] bmp0 = new byte[D.PageSize];
        bmp0[0] = 0x05;
        bmp0[1] = 0x01;
        edits.Add(new PageEdit(bmp0Page, new WholePage(bmp0), PageRole.Map));

        uint[] ptrs513 = new uint[LargeFileMode.MaxReferenceMapPointers];
        ptrs513[0] = bmp0Page;
        byte[] bigRefDecl = MapDeclaration.EncodeReference(ptrs513, D);
        Assert.Equal(2053, bigRefDecl.Length);

        Assert.True(
            UsageMapRelocator.RelocateUsageMapIfNeeded(
                tdefPage,
                tDef.OwnedMap,
                bigRefDecl,
                relocSess.Cache,
                D,
                alloc,
                seen: null,
                edits,
                out RowLocator relocatedMap,
                out bool relocated,
                out string? relocFail,
                allowRelocation: true),
            relocFail);
        Assert.True(relocated);
        Assert.NotEqual(sharedMapPage, relocatedMap.Page);
        Assert.Equal((byte)0, relocatedMap.Row);

        // Apply compiled edits to produce the resulting on-disk image and verify every physical invariant.
        byte[] finalImage = ApplyEditsToImage(image, edits);

        // Verify dedicated map page has owner=0, slot 0 = 2,053-byte Type 0x01, ZERO 0x4000 overflow stub!
        ReadOnlySpan<byte> newMapSpan = finalImage.AsSpan((int)(relocatedMap.Page * D.PageSize), D.PageSize);
        Assert.Equal(0x01, newMapSpan[D.DataPage.Kind.Offset]);
        Assert.Equal(0u, (uint)D.DataPage.Owner.Read(newMapSpan));
        SlotView slot0 = DataPages.CheckedSlot(newMapSpan, 0, D, out _)!.Value;
        Assert.False(slot0.Overflow);
        Assert.False(slot0.Deleted);
        Assert.Equal(2053, slot0.Length);

        // Verify old slot on shared map page is marked deleted (0xC000 | end).
        ReadOnlySpan<byte> oldMapSpan = finalImage.AsSpan((int)(sharedMapPage * D.PageSize), D.PageSize);
        SlotView oldSlot = DataPages.CheckedSlot(oldMapSpan, tDef.OwnedMap.Row, D, out _)!.Value;
        Assert.True(oldSlot.Deleted);

        // Verify TableDef now points OwnedMap to (relocatedMap.Page, 0).
        TableDefinition updatedTDef = DecodeSinglePageTDef(
            finalImage.AsSpan((int)(tdefPage * D.PageSize), D.PageSize).ToArray(), tdefPage);
        Assert.Equal(relocatedMap, updatedTDef.OwnedMap);

        // Verify NativeImageInspector reports 0 Fault findings!
        NativeImageReport report = NativeImageInspector.VerifyStandalone(finalImage, D);
        Assert.DoesNotContain(report.Findings, f => f.Severity == StructuralSeverity.Fault);
    }

    private sealed class FakeSealOps : ILargeFileSealOperations
    {
        public FileIdentity BaselineIdentity { get; set; } = new("VOL-7", "FILE-100", "NtfsFileId");
        public FileIdentity ExclusiveIdentity { get; set; } = new("VOL-7", "FILE-100", "NtfsFileId");
        public byte[] DiskPage0 { get; set; }
        public ulong ExtentPages { get; set; } = LargeFileMode.StandardMaxPages;
        public bool HasLargeFileProperty { get; set; } = true;
        public bool QuiesceSucceeds { get; set; } = true;
        public ExclusiveAcquireResult AcquireResult { get; set; } = ExclusiveAcquireResult.Ok();
        public bool VerifySucceeds { get; set; } = true;
        public SealFlushResult FlushResult { get; set; } = SealFlushResult.Ok();
        public bool ReopenSharedSucceeds { get; set; } = true;
        public bool RebaseSucceeds { get; set; } = true;

        public int WriteCalls { get; private set; }
        public int ReleaseCalls { get; private set; }

        public FakeSealOps(byte[] initialPage0) => DiskPage0 = initialPage0.ToArray();

        public bool TryQuiesce(out FileIdentity baselineIdentity, out string? failure)
        {
            baselineIdentity = BaselineIdentity;
            failure = QuiesceSucceeds ? null : "quiesce blocked";
            return QuiesceSucceeds;
        }

        public ExclusiveAcquireResult AcquireExclusive() => AcquireResult;

        public bool TryVerifyExclusiveIdentityAndReadState(
            out FileIdentity exclusiveIdentity,
            out byte[] page0,
            out ulong extentPages,
            out bool hasLargeFileProperty,
            out string? failure)
        {
            exclusiveIdentity = ExclusiveIdentity;
            page0 = DiskPage0.ToArray();
            extentPages = ExtentPages;
            hasLargeFileProperty = HasLargeFileProperty;
            failure = VerifySucceeds ? null : "verify io failed";
            return VerifySucceeds;
        }

        public SealFlushResult WriteAndFlushSealedPage0(ReadOnlySpan<byte> sealedPage0)
        {
            WriteCalls++;
            if (FlushResult.Kind == SealFlushKind.Flushed)
            {
                DiskPage0 = sealedPage0.ToArray();
            }
            return FlushResult;
        }

        public bool TryReopenShared(out string? failure)
        {
            failure = ReopenSharedSucceeds ? null : "reopen shared failed";
            return ReopenSharedSucceeds;
        }

        public bool TryRebaseFreshBase(out string? failure)
        {
            failure = RebaseSucceeds ? null : "rebase fresh base failed";
            return RebaseSucceeds;
        }

        public void ReleaseExclusiveIfHeld() => ReleaseCalls++;
    }

    private static byte[] MakePlainAccdbPage0(FileFormat format = FileFormat.Ace2007)
    {
        byte[] page0 = new byte[D.PageSize];
        Span<byte> sid = stackalloc byte[2];
        DatabaseHeaderEncoder.Encode(page0, format, NewDatabaseRequest.GeneralLegacySort, 1252, BitConverter.DoubleToUInt64Bits(FixedTimestamp.ToOADate()), D, sid);
        return page0;
    }

    [Fact]
    public void LargeFileSealStateMachine_happy_path_and_post_seal_transaction_rollback_monotonicity()
    {
        byte[] page0 = MakePlainAccdbPage0(FileFormat.Ace2007);
        var ops = new FakeSealOps(page0);
        var sm = new LargeFileSealStateMachine(D);

        LargeFileSealOutcome res = sm.Execute(ops);
        Assert.True(res.Succeeded);
        Assert.Equal(LargeFileSealOutcomeKind.Sealed, res.Kind);
        Assert.Equal(LargeFileSealState.Sealed, res.FinalState);
        Assert.True(res.Page0SealDurablyFlushed);
        Assert.False(res.RequiresQuarantine);
        Assert.Equal(1, ops.WriteCalls);
        Assert.Equal(0x82, ops.DiskPage0[D.Header.Version.Offset]);
        Assert.Equal(
            [
                LargeFileSealState.Idle,
                LargeFileSealState.Quiescing,
                LargeFileSealState.AcquiringExclusive,
                LargeFileSealState.VerifyingIdentity,
                LargeFileSealState.FlushingSeal,
                LargeFileSealState.ReopeningShared,
                LargeFileSealState.RebasingFreshBase,
                LargeFileSealState.Sealed,
            ],
            res.Transitions);

        // Astra C2 monotonicity: rolling back the triggering business transaction NEVER clears bit 0x80!
        sm.NotifyTriggeringTransactionRolledBack();
        Assert.Equal(1, sm.TriggeringTransactionRollbacksAfterSeal);
        Assert.Equal(LargeFileSealState.Sealed, sm.State);
        Assert.True(sm.IsSealDurablyFlushed);
        Assert.Equal(0x82, ops.DiskPage0[D.Header.Version.Offset]);

        // Re-executing on an already-sealed state machine is an idempotent AlreadySealed no-op.
        LargeFileSealOutcome again = sm.Execute(ops);
        Assert.Equal(LargeFileSealOutcomeKind.AlreadySealed, again.Kind);
        Assert.Equal(1, ops.WriteCalls);
    }

    [Fact]
    public void LargeFileSealStateMachine_handles_all_pre_seal_and_post_seal_failure_edges_cleanly()
    {
        // 1. Live ACE peer denies FILE_SHARE_NONE -> DAO 3704, AbortedBeforeSeal, 0 writes.
        {
            var ops = new FakeSealOps(MakePlainAccdbPage0()) { AcquireResult = ExclusiveAcquireResult.PeerBusy("ERROR_SHARING_VIOLATION") };
            var sm = new LargeFileSealStateMachine(D);
            LargeFileSealOutcome res = sm.Execute(ops);
            Assert.False(res.Succeeded);
            Assert.Equal(LargeFileSealOutcomeKind.ExclusiveDenied, res.Kind);
            Assert.Equal(LargeFileSealState.AbortedBeforeSeal, res.FinalState);
            Assert.False(res.Page0SealDurablyFlushed);
            Assert.Equal(MutationError.ExclusiveAccessRequired, res.Error?.Number);
            Assert.Equal(0, ops.WriteCalls);
            Assert.Equal(0x02, ops.DiskPage0[D.Header.Version.Offset]);
        }

        // 2. Pathname/inode/FileId swap between quiesce and exclusive open -> IdentityMismatch, AbortedBeforeSeal, releases exclusive.
        {
            var ops = new FakeSealOps(MakePlainAccdbPage0())
            {
                BaselineIdentity = new FileIdentity("VOL-1", "FILE-10", "NtfsFileId"),
                ExclusiveIdentity = new FileIdentity("VOL-1", "FILE-99", "NtfsFileId"),
            };
            var sm = new LargeFileSealStateMachine(D);
            LargeFileSealOutcome res = sm.Execute(ops);
            Assert.Equal(LargeFileSealOutcomeKind.IdentityMismatch, res.Kind);
            Assert.Equal(LargeFileSealState.AbortedBeforeSeal, res.FinalState);
            Assert.False(res.Page0SealDurablyFlushed);
            Assert.Equal(0, ops.WriteCalls);
            Assert.Equal(1, ops.ReleaseCalls);
            Assert.Equal(0x02, ops.DiskPage0[D.Header.Version.Offset]);
        }

        // 3. Standard (non-opted-in) file or Jet 4 MDB -> NotEligible, AbortedBeforeSeal, 0 writes.
        {
            var stdOps = new FakeSealOps(MakePlainAccdbPage0()) { HasLargeFileProperty = false };
            LargeFileSealOutcome stdRes = new LargeFileSealStateMachine(D).Execute(stdOps);
            Assert.Equal(LargeFileSealOutcomeKind.NotEligible, stdRes.Kind);
            Assert.Equal(LargeFileSealState.AbortedBeforeSeal, stdRes.FinalState);
            Assert.Equal(0, stdOps.WriteCalls);

            byte[] mdbPage0 = new byte[D.PageSize];
            Span<byte> sid = stackalloc byte[2];
            DatabaseHeaderEncoder.Encode(mdbPage0, FileFormat.Jet4, NewDatabaseRequest.GeneralLegacySort, 1252, BitConverter.DoubleToUInt64Bits(FixedTimestamp.ToOADate()), D, sid);
            var mdbOps = new FakeSealOps(mdbPage0) { HasLargeFileProperty = true };
            LargeFileSealOutcome mdbRes = new LargeFileSealStateMachine(D).Execute(mdbOps);
            Assert.Equal(LargeFileSealOutcomeKind.NotEligible, mdbRes.Kind);
            Assert.Equal(0, mdbOps.WriteCalls);
        }

        // 4. Astra C1 UnsealedOversizedRecovery: refused by default, allowed with explicit recovery seal flag.
        {
            var ops = new FakeSealOps(MakePlainAccdbPage0()) { ExtentPages = LargeFileMode.StandardMaxPages + 10UL, HasLargeFileProperty = false };
            LargeFileSealOutcome defaultDenied = new LargeFileSealStateMachine(D).Execute(ops, allowUnsealedOversizedRecoverySeal: false);
            Assert.Equal(LargeFileSealOutcomeKind.NotEligible, defaultDenied.Kind);
            Assert.Equal(0, ops.WriteCalls);

            LargeFileSealOutcome recoveryAllowed = new LargeFileSealStateMachine(D).Execute(ops, allowUnsealedOversizedRecoverySeal: true);
            Assert.Equal(LargeFileSealOutcomeKind.Sealed, recoveryAllowed.Kind);
            Assert.True(recoveryAllowed.Page0SealDurablyFlushed);
            Assert.Equal(0x82, ops.DiskPage0[D.Header.Version.Offset]);
        }

        // 5. Write failure before submit -> AbortedBeforeSeal, bit 0x80 clear, not quarantined.
        {
            var ops = new FakeSealOps(MakePlainAccdbPage0()) { FlushResult = SealFlushResult.WriteFailed("disk write denied") };
            var sm = new LargeFileSealStateMachine(D);
            LargeFileSealOutcome res = sm.Execute(ops);
            Assert.Equal(LargeFileSealOutcomeKind.WriteFailedBeforeSeal, res.Kind);
            Assert.Equal(LargeFileSealState.AbortedBeforeSeal, res.FinalState);
            Assert.False(res.Page0SealDurablyFlushed);
            Assert.False(res.RequiresQuarantine);
            Assert.Equal(0x02, ops.DiskPage0[D.Header.Version.Offset]);
        }

        // 6. Flush uncertainty -> FailedAfterSeal + RequiresQuarantine, subsequent Execute stays quarantined.
        {
            var ops = new FakeSealOps(MakePlainAccdbPage0()) { FlushResult = SealFlushResult.Uncertain("flush I/O error") };
            var sm = new LargeFileSealStateMachine(D);
            LargeFileSealOutcome res = sm.Execute(ops);
            Assert.Equal(LargeFileSealOutcomeKind.SealFlushUncertain, res.Kind);
            Assert.Equal(LargeFileSealState.FailedAfterSeal, res.FinalState);
            Assert.True(res.RequiresQuarantine);
            Assert.True(sm.IsQuarantined);
            LargeFileSealOutcome retry = sm.Execute(ops);
            Assert.Equal(LargeFileSealOutcomeKind.SealFlushUncertain, retry.Kind);
            Assert.True(retry.RequiresQuarantine);
        }

        // 7. Shared reopen failure AFTER durable seal -> FailedAfterSeal, Page0SealDurablyFlushed == true, bit 0x80 stays set!
        {
            var ops = new FakeSealOps(MakePlainAccdbPage0()) { ReopenSharedSucceeds = false };
            var sm = new LargeFileSealStateMachine(D);
            LargeFileSealOutcome res = sm.Execute(ops);
            Assert.Equal(LargeFileSealOutcomeKind.SharedReopenFailedAfterSeal, res.Kind);
            Assert.Equal(LargeFileSealState.FailedAfterSeal, res.FinalState);
            Assert.True(res.Page0SealDurablyFlushed);
            Assert.Equal(0x82, ops.DiskPage0[D.Header.Version.Offset]);
            Assert.Equal(1, ops.ReleaseCalls);
        }

        // 8. Rebase failure AFTER durable seal -> FailedAfterSeal, Page0SealDurablyFlushed == true, bit 0x80 stays set!
        {
            var ops = new FakeSealOps(MakePlainAccdbPage0()) { RebaseSucceeds = false };
            var sm = new LargeFileSealStateMachine(D);
            LargeFileSealOutcome res = sm.Execute(ops);
            Assert.Equal(LargeFileSealOutcomeKind.RebaseFailedAfterSeal, res.Kind);
            Assert.Equal(LargeFileSealState.FailedAfterSeal, res.FinalState);
            Assert.True(res.Page0SealDurablyFlushed);
            Assert.Equal(0x82, ops.DiskPage0[D.Header.Version.Offset]);
        }

        // 9. Already sealed on disk during exclusive verify -> AlreadySealed with 0 Page 0 writes!
        {
            byte[] alreadySealed = MakePlainAccdbPage0();
            Assert.True(DatabaseHeader.TrySetLargeFileSeal(alreadySealed, D, out _));
            var ops = new FakeSealOps(alreadySealed);
            LargeFileSealOutcome res = new LargeFileSealStateMachine(D).Execute(ops);
            Assert.Equal(LargeFileSealOutcomeKind.AlreadySealed, res.Kind);
            Assert.Equal(LargeFileSealState.Sealed, res.FinalState);
            Assert.True(res.Page0SealDurablyFlushed);
            Assert.Equal(0, ops.WriteCalls);
        }

        // 10. Gate 4 F1: Sealed file physically exceeding 64 GiB (16,777,217 pages) MUST be refused as NotEligible, never AlreadySealed!
        {
            byte[] over64Sealed = MakePlainAccdbPage0();
            Assert.True(DatabaseHeader.TrySetLargeFileSeal(over64Sealed, D, out _));
            var ops = new FakeSealOps(over64Sealed) { ExtentPages = LargeFileMode.LargeFileMaxPages + 1UL };
            LargeFileSealOutcome res = new LargeFileSealStateMachine(D).Execute(ops);
            Assert.False(res.Succeeded);
            Assert.Equal(LargeFileSealOutcomeKind.NotEligible, res.Kind);
            Assert.Equal(LargeFileSealState.AbortedBeforeSeal, res.FinalState);
            Assert.False(res.Page0SealDurablyFlushed);
            Assert.Equal(0, ops.WriteCalls);
            Assert.Equal(1, ops.ReleaseCalls);
        }

        // 11. Gate 4 F9: Unexpected OS error during AcquireExclusive reports ExclusiveAcquireFailed (not QuiesceFailed).
        {
            var ops = new FakeSealOps(MakePlainAccdbPage0()) { AcquireResult = ExclusiveAcquireResult.Error("Win32 I/O failure") };
            LargeFileSealOutcome res = new LargeFileSealStateMachine(D).Execute(ops);
            Assert.False(res.Succeeded);
            Assert.Equal(LargeFileSealOutcomeKind.ExclusiveAcquireFailed, res.Kind);
            Assert.Equal(LargeFileSealState.AbortedBeforeSeal, res.FinalState);
            Assert.Null(res.Error);
        }
    }

    [Fact]
    public void Gate4_fixes_AstraC1_TrySet_guard_transactional_overlay_relocation_and_24bit_encoders()
    {
        // Gate 4 F5: LargeFileProperty.TrySet refuses mutating an unsealed oversized ACCDB (> 524,287 pages, bit 0x80 clear).
        byte[] unsealedAccdb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp) with { LargeFileMode = true }, D);
        using (var oversizedSess = new MemorySession(unsealedAccdb, exclusive: true))
        {
            ulong oversizedExtent = LargeFileMode.StandardMaxPages + 1UL;
            SchemaOutcome disableOversized = LargeFileProperty.TrySet(oversizedSess.Writer(), oversizedSess.Workspace, oversizedSess.Cache, D, oversizedExtent, enabled: false);
            Assert.True(disableOversized.Refused.HasValue);
            Assert.Equal(3219, disableOversized.Refused!.Value.Error);

            SchemaOutcome enableOversized = LargeFileProperty.TrySet(oversizedSess.Writer(), oversizedSess.Workspace, oversizedSess.Cache, D, oversizedExtent, enabled: true);
            Assert.True(enableOversized.Refused.HasValue);
            Assert.Equal(3001, enableOversized.Refused!.Value.Error);
        }

        // Gate 4 F8: 24-bit page ceiling enforced on IndexEntryInsert.EncodeEntry and TableBookmark.Encode.
        Assert.Equal(4, TableBookmark.Encode(new RowId(LargeFileMode.LargeFileMaxPageNumber, 0)).Length);
        Assert.Throws<InvalidOperationException>(() => TableBookmark.Encode(new RowId(LargeFileMode.LargeFileMaxPages, 0)));
        Assert.Equal(5, IndexEntryInsert.EncodeEntry([0x7F], new RowId(LargeFileMode.LargeFileMaxPageNumber, 0)).Length);
        Assert.Throws<InvalidOperationException>(() => IndexEntryInsert.EncodeEntry([0x7F], new RowId(LargeFileMode.LargeFileMaxPages, 0)));

        // Gate 4 F3: PrivateOverlay UsageMap relocation is observed by subsequent SameWidthWriter operations inside a transaction,
        // and rolling back the overlay restores committed TableDefinition and original shared UsageMap untouched.
        byte[] baseImg = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp) with { LargeFileMode = true }, D);
        Assert.True(DatabaseHeader.TrySetLargeFileSeal(baseImg.AsSpan(0, D.PageSize), D, out _));
        using var sess = new MemorySession(baseImg, exclusive: true);
        ulong tsBits = SchemaWriter.DateBits(FixedTimestamp);
        SchemaOutcome createOut = sess.Writer().CreateTable(
            sess.Workspace,
            new CreateTableRequest("TxnReloc", [new NewField("V", NewFieldType.Long)], SchemaRoute.Sql),
            tsBits,
            tsBits);
        Assert.True(createOut.Accepted.Accepted, createOut.Refused?.NotWritten ?? createOut.Accepted.Detail);
        sess.SyncExtent();

        CatalogSnapshot snap = CatalogBootstrap.Open(sess.Cache, D, sess.Pages, out _, readProperties: true)!;
        uint tdefPage = (uint)snap.LocalTables(D).Single(e => e.Name == "TxnReloc").Id;
        TableDefinition committedDef = TableDefDecoder.Decode(
            TableDefSegmentView.Open(tdefPage, p => PinPageCopy(sess.Cache, p), D, 16, out _)!,
            tdefPage, D, out _)!;

        // Pad the shared map page in a PrivateOverlay, relocate OwnedMap inside the overlay, and verify
        // SameWidthWriter.IsEmptyWithoutDataPages resolves the relocated map through the overlay without mutating committedDef!
        using PrivateOverlay overlay = sess.Cache.CreateOverlay(new LockerId(99));
        uint sharedMapPage = committedDef.OwnedMap.Page;
        byte[] padded = PinPageCopy(sess.Cache, sharedMapPage)!.Value.ToArray();
        byte[] dummyInline = MapDeclaration.EncodeInline(0, [], D);
        for (int i = 0; i < 35; i++)
        {
            Assert.True(DataPages.TryAppendRow(padded, dummyInline, D, out _, out _));
        }
        Assert.True(overlay.Edit(sharedMapPage, new WholePage(padded)).Succeeded);

        var alloc = new PageAllocator(sess.Cache, D, sess.Pages);
        List<PageEdit> relocEdits = [];
        Assert.True(alloc.TryAllocate(overlay, relocEdits, out uint bmp0, out _));
        byte[] emptyBmp = new byte[D.PageSize];
        emptyBmp[0] = 0x05;
        emptyBmp[1] = 0x01;
        relocEdits.Add(new PageEdit(bmp0, new WholePage(emptyBmp), PageRole.Map));
        uint[] ptrs513 = new uint[LargeFileMode.MaxReferenceMapPointers];
        ptrs513[0] = bmp0;
        byte[] bigRef = MapDeclaration.EncodeReference(ptrs513, D);

        Assert.True(UsageMapRelocator.RelocateUsageMapIfNeeded(
            tdefPage, committedDef.OwnedMap, bigRef, sess.Cache, D, alloc, overlay, relocEdits,
            out RowLocator relocatedOwned, out bool didReloc, out string? relocFail), relocFail);
        Assert.True(didReloc);
        foreach (PageEdit e in relocEdits)
        {
            Assert.True(overlay.Edit(e.Page, e.Delta).Succeeded);
        }

        // Committed TableDefinition still has the original shared locator, yet SameWidthWriter reads the relocated map through overlay!
        Assert.Equal(sharedMapPage, committedDef.OwnedMap.Page);
        Assert.NotEqual(sharedMapPage, relocatedOwned.Page);
        var writer = new SameWidthWriter(new TableFootprints(sess.Cache, D, committedDef, alloc.ExtentPages));
        Assert.True(writer.IsEmptyWithoutDataPages(overlay));

        // Rolling back overlay restores original shared OwnedMap cleanly.
        overlay.Rollback();
        Assert.Equal(committedDef.OwnedMap, UsageMapRelocator.ResolveEffectiveMapLocator(committedDef, committedDef.OwnedMap, sess.Cache, D, overlay, edits: null));
    }

    [Fact]
    public void Wave12_count_only_fast_path_detects_published_relocation_working_pages_and_invalid_index_counters()
    {
        byte[] baseImg = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp) with { LargeFileMode = true }, D);
        Assert.True(DatabaseHeader.TrySetLargeFileSeal(baseImg.AsSpan(0, D.PageSize), D, out _));
        using var sess = new MemorySession(baseImg, exclusive: true);
        ulong tsBits = SchemaWriter.DateBits(FixedTimestamp);
        SchemaOutcome createOut = sess.Writer().CreateTable(
            sess.Workspace,
            new CreateTableRequest(
                "Wave12Reloc",
                [new NewField("Id", NewFieldType.Long, Required: true), new NewField("V", NewFieldType.Long)],
                SchemaRoute.Sql,
                Indexes: [new NewIndex("PK_Wave12", ["Id"], PrimaryKey: true)]),
            tsBits,
            tsBits);
        Assert.True(createOut.Accepted.Accepted, createOut.Refused?.NotWritten ?? createOut.Accepted.Detail);
        sess.SyncExtent();

        CatalogSnapshot snap = CatalogBootstrap.Open(sess.Cache, D, sess.Pages, out _, readProperties: true)!;
        uint tdefPage = (uint)snap.LocalTables(D).Single(e => e.Name == "Wave12Reloc").Id;
        TableDefinition committedDef = TableDefDecoder.Decode(
            TableDefSegmentView.Open(tdefPage, p => PinPageCopy(sess.Cache, p), D, 16, out _)!,
            tdefPage, D, out _)!;
        RowLocator originalOwned = committedDef.OwnedMap;
        PhysicalIndex pkPhys = committedDef.PhysicalIndexes[0];
        RowLocator originalIdxOwned = pkPhys.OwnedMap;

        // M3: TableDefCountsDelta & TableDefUpdater must refuse out-of-range physical index >= RealIndexCount
        // so count-only deltas can never overwrite TableDef UsageMap locators.
        byte[] tdefSnapshot = PinPageCopy(sess.Cache, tdefPage)!.Value.ToArray();
        Assert.Equal(1u, (uint)D.TableDef.RealIndexCount.Read(tdefSnapshot));
        Assert.False(TableDefCountsDelta.CanApply(tdefSnapshot, 0, null, false, [1], [], D, out string? badIncFail));
        Assert.Contains("RealIndexCount", badIncFail, StringComparison.Ordinal);
        Assert.False(TableDefCountsDelta.TryApply(tdefSnapshot.ToArray(), 0, null, false, [6], [], D, out string? badApplyFail));
        Assert.Contains("RealIndexCount", badApplyFail, StringComparison.Ordinal);
        Assert.False(TableDefUpdater.TryUpdateCounts(tdefSnapshot.ToArray(), 0, null, [], [1], D, out string? badUpdaterFail));
        Assert.Contains("RealIndexCount", badUpdaterFail, StringComparison.Ordinal);

        // M1: Relocate OwnedMap AND publish the relocation, then open a NEW overlay that applies ONLY TableDefCountsDelta.
        // The stale committedDef must still resolve to the relocated map B (never stale A).
        var alloc = new PageAllocator(sess.Cache, D, sess.Pages);
        List<PageEdit> relocEdits = [];
        uint sharedMapPage = originalOwned.Page;
        byte[] padded = PinPageCopy(sess.Cache, sharedMapPage)!.Value.ToArray();
        byte[] dummyInline = MapDeclaration.EncodeInline(0, [], D);
        for (int i = 0; i < 35; i++)
        {
            Assert.True(DataPages.TryAppendRow(padded, dummyInline, D, out _, out _));
        }
        relocEdits.Add(new PageEdit(sharedMapPage, new WholePage(padded), PageRole.Map));
        Assert.True(alloc.TryAllocate(null, relocEdits, out uint bmp0, out _));
        byte[] emptyBmp = new byte[D.PageSize];
        emptyBmp[0] = 0x05;
        emptyBmp[1] = 0x01;
        relocEdits.Add(new PageEdit(bmp0, new WholePage(emptyBmp), PageRole.Map));
        uint[] ptrs513 = new uint[LargeFileMode.MaxReferenceMapPointers];
        ptrs513[0] = bmp0;
        byte[] bigRef = MapDeclaration.EncodeReference(ptrs513, D);

        Assert.True(UsageMapRelocator.RelocateUsageMapIfNeeded(
            tdefPage, originalOwned, bigRef, sess.Cache, D, alloc, seen: null, relocEdits,
            out RowLocator relocatedOwned, out bool didReloc, out string? relocFail), relocFail);
        Assert.True(didReloc);
        Assert.NotEqual(originalOwned, relocatedOwned);

        using (PrivateOverlay relocOverlay = sess.Cache.CreateOverlay(new LockerId(100)))
        {
            foreach (PageEdit e in relocEdits)
            {
                Assert.True(relocOverlay.Edit(e.Page, e.Delta).Succeeded);
            }
            using PublicationAttempt attempt = sess.Cache.BeginPublication(relocOverlay).Attempt!;
            Assert.True(attempt.Run(sess.File).Succeeded);
        }
        sess.SyncExtent();

        // Now start a fresh overlay with ONLY a TableDefCountsDelta (+1 row count) and resolve via the stale committedDef.
        using PrivateOverlay countOnlyOverlay = sess.Cache.CreateOverlay(new LockerId(101));
        Assert.True(countOnlyOverlay.Edit(tdefPage, new TableDefCountsDelta(+1, null, [], [], D)).Succeeded);
        Assert.False(countOnlyOverlay.HasStructuralPageChange(tdefPage));
        Assert.Equal(relocatedOwned, UsageMapRelocator.ResolveEffectiveMapLocator(committedDef, originalOwned, sess.Cache, D, countOnlyOverlay, edits: null));

        // Publishing a count-only overlay must NOT advance StructuralCommitSerial on the TableDef page.
        ulong serialBeforeCountCommit = sess.Cache.StructuralCommitSerial(tdefPage);
        using (PublicationAttempt countAttempt = sess.Cache.BeginPublication(countOnlyOverlay).Attempt!)
        {
            Assert.True(countAttempt.Run(sess.File).Succeeded);
        }
        Assert.Equal(serialBeforeCountCommit, sess.Cache.StructuralCommitSerial(tdefPage));

        // M2: ResolveEffectiveIndexOwnedMap with HasWorkingPages must read TableDef bytes from workingPages,
        // not bypass workingPages via source.Pin(p).
        byte[] workingTdef = PinPageCopy(sess.Cache, tdefPage)!.Value.ToArray();
        TableDefSegmentView? curView = TableDefSegmentView.Open(tdefPage, p => p == tdefPage ? new ReadOnlyMemory<byte>(workingTdef) : PinPageCopy(sess.Cache, p), D, 16, out string? viewFail);
        Assert.NotNull(curView);
        Assert.True(TableDefUsageMapLocator.TryFindLocatorOffset(curView!, originalIdxOwned, D, out long idxLocOff, out string? locFail), locFail);
        var syntheticRelocatedIdxOwned = new RowLocator(999, 0);
        Assert.True(TableDefUsageMapLocator.TryBuildLocatorPatches(curView!, idxLocOff, syntheticRelocatedIdxOwned, out var patches, out string? patchFail), patchFail);
        foreach ((uint patchPage, int patchOffset, byte[] patchBytes) in patches)
        {
            Assert.Equal(tdefPage, patchPage);
            patchBytes.CopyTo(workingTdef, patchOffset);
        }
        var workingSource = new PageSource(sess.Cache, new Dictionary<ulong, byte[]> { [tdefPage] = workingTdef });
        RowLocator resolvedFromWorking = UsageMapRelocator.ResolveEffectiveIndexOwnedMap(tdefPage, pkPhys.Number, originalIdxOwned, workingSource, D);
        Assert.Equal(syntheticRelocatedIdxOwned, resolvedFromWorking);

        // Wave 13 M1: UsageMaps.ContainsPage enforces the 513-pointer ceiling and 4-byte alignment matching MapDeclaration.Decode.
        byte[] mapPage514 = new byte[D.PageSize];
        DataPages.Initialize(mapPage514, owner: 0, D);
        byte[] decl514 = new byte[1 + ((LargeFileMode.MaxReferenceMapPointers + 1) * 4)];
        decl514[0] = 0x01;
        BinaryPrimitives.WriteUInt32LittleEndian(decl514.AsSpan(1, 4), bmp0);
        Assert.True(DataPages.TryAppendRow(mapPage514, decl514, D, out byte slot514, out _));
        byte[] declUnaligned = new byte[1 + 4 + 2]; // 1 pointer + 2 stray trailing bytes
        declUnaligned[0] = 0x01;
        BinaryPrimitives.WriteUInt32LittleEndian(declUnaligned.AsSpan(1, 4), bmp0);
        Assert.True(DataPages.TryAppendRow(mapPage514, declUnaligned, D, out byte slotUnaligned, out _));
        var malformedMapSource = new PageSource(sess.Cache, new Dictionary<ulong, byte[]> { [888UL] = mapPage514 });

        Assert.False(UsageMaps.ContainsPage(malformedMapSource, D, new RowLocator(888, slot514), bmp0, out _, out TraversalFailure? fail514));
        Assert.NotNull(fail514);
        Assert.Contains("513", fail514!.Predicate, StringComparison.Ordinal);

        Assert.False(UsageMaps.ContainsPage(malformedMapSource, D, new RowLocator(888, slotUnaligned), bmp0, out _, out TraversalFailure? failUnaligned));
        Assert.NotNull(failUnaligned);
        Assert.Contains("4-byte", failUnaligned!.Predicate, StringComparison.Ordinal);
    }

    [Fact]
    public void Wave19_PageAllocator_invalidates_cached_max_pages_when_evicted_page0_is_sealed_and_refreshed()
    {
        // Astra Wave 19 Finding 1:
        // 1. Warm PageAllocator on an unsealed ACCDB -> caches StandardMaxPages.
        // 2. Evict Page 0 from a tiny cache so its PageEntry is trimmed from _pages/_directory.
        // 3. Seal Page 0 durably in the backing file and call cache.RefreshFromFile(pages: null).
        // 4. Construct a new PageAllocator: StructuralCommitSerial(0) changed via _externalFullStructuralSerial,
        //    so the stale StandardMaxPages entry is invalidated and page 524,287 is now permitted.
        NewDatabaseRequest request = NewDatabaseRequest.AccdbGeneral(FixedTimestamp) with { LargeFileMode = true };
        byte[][] pages = NewDatabaseSynthesizer.SynthesizePages(request, D);
        using var virtualFile = new SparseVirtualDatabaseFile(pages, virtualExtentPages: 64);
        var source = new FilePageSource(virtualFile, (uint)D.PageSize, LargeFileMode.LargeFileMaxPageNumber, LargeFileMode.LargeFileMaxExtentBytes);
        var cache = new PageCache(source, virtualFile.Incarnation, D.PageSize, 2);

        // Step 1: Warm default-max-pages cache while Page 0 is unsealed.
        var allocatorBefore = new PageAllocator(cache, D, extentPages: 64);
        Assert.Equal(LargeFileMode.StandardMaxPages, allocatorBefore.MaxPages);

        // Step 2: Evict Page 0 by pinning 4 other pages in a 2-frame cache.
        for (ulong p = 1; p <= 4; p++)
        {
            using PagePin? pin = cache.Pin(p).Pin;
            Assert.NotNull(pin);
        }

        // Step 3: Seal Page 0 directly in the underlying file (matching auto-seal) and full-refresh the cache.
        byte[] sealedPage0 = virtualFile.GetPageCopy(0);
        sealedPage0[D.Header.Version.Offset] |= LargeFileMode.LargeSealBit;
        virtualFile.SetPage(0, sealedPage0);
        cache.RefreshFromFile(pages: null);

        // Step 4: Newly constructed PageAllocator must observe LargeFileMaxPages despite Page 0 eviction.
        var allocatorAfter = new PageAllocator(cache, D, extentPages: LargeFileMode.StandardMaxPages);
        Assert.Equal(LargeFileMode.LargeFileMaxPages, allocatorAfter.MaxPages);
    }

    [Fact]
    public void Wave21_PageAllocator_rejects_inline_uint_wraparound()
    {
        // Astra Wave 21 B1: inlineBase near uint.MaxValue with a high bit set must not wrap around onto page 1.
        NewDatabaseRequest request = NewDatabaseRequest.AccdbGeneral(FixedTimestamp);
        byte[][] pages = NewDatabaseSynthesizer.SynthesizePages(request, D);
        byte[] wrappedDecl = new byte[D.Map.InlineBitmapOffset + 4];
        D.Map.Type.Write(wrappedDecl, 0);
        D.Map.InlineBase.Write(wrappedDecl, 0xFFFF_FFF8u);
        wrappedDecl[D.Map.InlineBitmapOffset + 1] = 0x02; // bit 9 -> 0xFFFF_FFF8 + 9 = 0x1_0000_0001 (wraps to 1 in uint32!)
        byte[] page1 = pages[1].ToArray();
        Assert.True(DataPages.TryReplaceRow(page1, D.Map.GlobalFreeSlot, wrappedDecl, D, out string? replErr), replErr);
        pages[1] = page1;

        using var virtualFile = new SparseVirtualDatabaseFile(pages, virtualExtentPages: 64);
        var source = new FilePageSource(virtualFile, (uint)D.PageSize, LargeFileMode.StandardMaxPageNumber, LargeFileMode.StandardMaxExtentBytes);
        var cache = new PageCache(source, virtualFile.Incarnation, D.PageSize, 16);
        var allocator = new PageAllocator(cache, D, extentPages: 64);
        List<PageEdit> edits = [];
        Assert.False(allocator.TryAllocate(null, edits, out uint allocated, out string? fail));
        Assert.True(allocator.HitDatabaseSizeLimit);
        Assert.Equal(0u, allocated);
        Assert.NotNull(fail);
    }

    [Fact]
    public void Wave21_PageAllocator_reference_cursor_observes_bitmap_refresh_and_one_frame_cache()
    {
        // Astra Wave 21 M1 & M3:
        // 1. Reference-map allocation must succeed even in a 1-frame cache (Page 1 lease released before pinning bitmap).
        // 2. Refreshing only the 0x05 bitmap page to free a lower page (page 16) after allocating page 80 must be
        //    observed by the SAME PageAllocator instance on its next TryAllocate call.
        NewDatabaseRequest request = NewDatabaseRequest.AccdbGeneral(FixedTimestamp);
        byte[][] pages = NewDatabaseSynthesizer.SynthesizePages(request, D);
        const uint bmpPage = 42;
        byte[] bmp = new byte[D.PageSize];
        bmp[0] = 0x05;
        bmp[1] = 0x01;
        // Mark pages 80 and 81 free in Block 0.
        bmp[D.Map.BitmapPageBodyOffset + (80 / 8)] |= (byte)(1 << (80 % 8));
        bmp[D.Map.BitmapPageBodyOffset + (81 / 8)] |= (byte)(1 << (81 % 8));
        uint[] ptrs = new uint[LargeFileMode.StandardMaxReferenceMapPointers];
        ptrs[0] = bmpPage;
        byte[] refDecl = MapDeclaration.EncodeReference(ptrs, D);
        byte[] page1 = pages[1].ToArray();
        Assert.True(DataPages.TryReplaceRow(page1, D.Map.GlobalFreeSlot, refDecl, D, out string? replErr), replErr);
        pages[1] = page1;

        using var virtualFile = new SparseVirtualDatabaseFile(pages, virtualExtentPages: 128);
        virtualFile.SetPage(bmpPage, bmp);
        var source = new FilePageSource(virtualFile, (uint)D.PageSize, LargeFileMode.StandardMaxPageNumber, LargeFileMode.StandardMaxExtentBytes);
        // 1-frame cache verifies Astra M3 (Page 1 lease released before bitmap pin).
        var cache = new PageCache(source, virtualFile.Incarnation, D.PageSize, 1);
        var allocator = new PageAllocator(cache, D, extentPages: 128);
        List<PageEdit> edits = [];

        Assert.True(allocator.TryAllocate(null, edits, out uint first, out string? err1), err1);
        Assert.Equal(80u, first);

        // Now free page 16 directly in the 0x05 bitmap page (Page 1 untouched!) and refresh only bmpPage (Astra M1).
        bmp[D.Map.BitmapPageBodyOffset + (16 / 8)] |= (byte)(1 << (16 % 8));
        virtualFile.SetPage(bmpPage, bmp);
        cache.RefreshFromFile([bmpPage]);

        Assert.True(allocator.TryAllocate(null, edits, out uint second, out string? err2), err2);
        Assert.Equal(16u, second);
    }
}
