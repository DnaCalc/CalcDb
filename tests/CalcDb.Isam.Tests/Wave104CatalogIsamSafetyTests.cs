using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

using CalcDb.Catalog;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Wave 104 Track 1 regression tests (<c>I-06</c>, <c>I-08</c>, <c>II-06 §§1,8</c>, <c>II-09</c>, <c>II-11 §28</c>,
/// <c>II-14</c>, <c>W-07</c>, <c>R-CAT-1</c>, <c>R-TXN-1</c>, <c>R-COMPLEX-1</c>, <c>R-MALFORMED-1</c>,
/// <c>R-PRESERVE-1</c>):
/// <list type="bullet">
/// <item><c>BUG-CRB-033</c>: overlay-aware <see cref="QueryCatalog.Read"/>, overlay-aware
/// <see cref="CheckConstraintCatalog.Read"/> / <see cref="SchemaWriter"/> CHECK readers, and strict bounded/fault-safe
/// <see cref="AttachmentBlobCodec"/> decoding.</item>
/// <item><c>BUG-CRB-037</c>: deferred <see cref="WholePage"/> <c>TableDef</c> close-edit clobber guards across DML
/// and DDL, typed refusal from <see cref="TransactionCoordinator.BeginTrans(out MutationOpen, out string?)"/> without
/// uncaught <see cref="InvalidOperationException"/>, and <c>TablesContainer</c> <c>QueryDef</c> vs table separation in
/// <see cref="SchemaWriter"/>.</item>
/// </list>
/// </summary>
public sealed class Wave104CatalogIsamSafetyTests
{
    private const int PageSize = 4096;
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly TextSortOrder Sort = NewDatabaseRequest.GeneralLegacySort;

    private sealed class TogglePublisher(IPositionedFile file, bool exclusive = false) : IPublicationTarget
    {
        public bool FailWritable { get; set; }

        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            if (FailWritable)
            {
                failure = "simulated read-only / unavailable handle";
                return null;
            }
            failure = null;
            return file;
        }

        public bool IsExclusiveSession(PageCache cache) => exclusive;
    }

    private sealed class ImmediateScheduler : ILockScheduler
    {
        public void Wait(LockerId waiter, LockConflict conflict, TimeSpan delay) { }
    }

    private sealed class TestSession : IDisposable
    {
        public MemoryDatabaseFile File { get; }
        public PageCache Cache { get; }
        public TogglePublisher Publisher { get; }
        public TransactionCoordinator Workspace { get; }
        public ulong Pages { get; private set; }

        public TestSession(byte[] image, bool exclusive = false)
        {
            File = new MemoryDatabaseFile(image, PageSize);
            Pages = File.PageCount;
            Cache = new PageCache(File, File.Incarnation, PageSize, 256);
            Publisher = new TogglePublisher(File, exclusive);
            Workspace = new TransactionCoordinator(new LockerId(1))
            {
                Publisher = Publisher,
                Scheduler = new ImmediateScheduler(),
            };
        }

        public ulong EffectivePages => PageAllocator.ExtentOf(Cache, Math.Max(Pages, File.PageCount), Workspace.OverlayOf(Cache));

        public CatalogSnapshot OpenCatalog(bool useOverlay = true)
        {
            PrivateOverlay? ov = useOverlay ? Workspace.OverlayOf(Cache) : null;
            ulong extent = PageAllocator.ExtentOf(Cache, Math.Max(Pages, File.PageCount), ov);
            return CatalogBootstrap.Open(Cache, D, extent, out CatalogFailure? fail, readProperties: true, overlay: ov)
                ?? throw new InvalidOperationException($"Catalog open failed: {fail}");
        }

        public SchemaWriter OpenWriter(bool passOverlay = true)
        {
            PrivateOverlay? ov = passOverlay ? Workspace.OverlayOf(Cache) : null;
            ulong extent = EffectivePages;
            return new SchemaWriter(Cache, D, OpenCatalog(useOverlay: passOverlay), extent, Sort, ov);
        }

        public void SyncPages()
        {
            if (Workspace.OverlayOf(Cache) is null)
            {
                Pages = Math.Max(Pages, File.PageCount);
            }
        }

        public void Dispose()
        {
            Workspace.Dispose();
            File.Dispose();
        }
    }

    private static ExpressionRuleBinder NewRuleBinder() =>
        new(new ExpressionContext(1033, TextCompareMode.Database, DatabaseCollation.For(Sort), ExpressionUse.Query));

    private static byte[] SynthesizeAccdb()
    {
        ulong createdBits = SchemaWriter.DateBits(new DateTime(2026, 12, 16, 12, 0, 0));
        return NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Ace2007, Sort, 1252, createdBits),
            D);
    }

    private static QueryRow[] SimpleSelectRows(string tableName) =>
    [
        new(default, 0, QueryAttributes.Start, null, null, null, null, null, null),
        new(default, 0, QueryAttributes.End, null, null, null, null, null, null),
        new(default, 0, QueryAttributes.Type, null, 0, null, null, null, null),
        new(default, 0, QueryAttributes.Source, null, 0, null, tableName, null, null),
        new(default, 0, QueryAttributes.Output, $"{tableName}.*", 0, null, null, null, null),
    ];

    private static ReadOnlyMemory<byte>? PinCopy(PageSource source, uint page)
    {
        using PagePin? pin = source.Pin(page).Pin;
        return pin is null ? null : pin.Bytes.ToArray();
    }

    private static TableDefinition OpenTable(TestSession s, string name, bool useOverlay = true)
    {
        PrivateOverlay? ov = useOverlay ? s.Workspace.OverlayOf(s.Cache) : null;
        CatalogSnapshot cat = s.OpenCatalog(useOverlay);
        CatalogEntry entry = cat.LocalTables(D).Single(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
        var source = new PageSource(s.Cache, ov);
        TableDefSegmentView? seg = TableDefSegmentView.Open((uint)entry.Id, p => PinCopy(source, p), D, 16, out string? fail);
        Assert.NotNull(seg);
        return TableDefDecoder.Decode(seg!, (uint)entry.Id, D, out fail)
            ?? throw new InvalidOperationException(fail);
    }

    private static byte[] BuildCompressedBlob(uint declaredLength, byte[] rawToCompress)
    {
        using var ms = new MemoryStream();
        Span<byte> header = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(header[..4], 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..8], declaredLength);
        ms.Write(header);
        using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(rawToCompress);
        }
        return ms.ToArray();
    }

    // -------------------------------------------------------------------------
    // Item 1 (BUG-CRB-033): Overlay-aware QueryCatalog.Read
    // -------------------------------------------------------------------------

    [Fact]
    public void QueryCatalog_Read_observes_overlay_querydef_deletion_and_rollback()
    {
        using var s = new TestSession(SynthesizeAccdb());
        ulong ts = SchemaWriter.DateBits(new DateTime(2026, 12, 16, 12, 0, 1));

        SchemaOutcome tblOut = s.OpenWriter().CreateTable(
            s.Workspace,
            new CreateTableRequest("T1", [new NewField("ID", NewFieldType.Long)], SchemaRoute.Sql),
            ts,
            ts);
        Assert.True(tblOut.Succeeded, $"{tblOut.Refused} {tblOut.Accepted}");
        s.SyncPages();

        SchemaOutcome qOut = s.OpenWriter().CreateQueryDef(
            s.Workspace,
            new CreateQueryDefRequest("Q1", QueryFamily.Select, SimpleSelectRows("T1")),
            ts,
            ts,
            out _);
        Assert.True(qOut.Succeeded, $"{qOut.Refused} {qOut.Accepted}");
        s.SyncPages();

        // Flush pending QueryDef deferred commit before entering BeginTrans (r-q60-ready-gate).
        (MutationOpen flushOpen, string? flushDetail) = s.Workspace.FlushDeferredCatalogCommit(s.Cache);
        Assert.Equal(MutationOpen.None, flushOpen);
        Assert.Null(flushDetail);

        Assert.Null(s.Workspace.BeginTrans(out MutationOpen beginOpen, out string? beginDetail));
        Assert.Equal(MutationOpen.None, beginOpen);
        Assert.Null(beginDetail);

        // Delete Q1 inside depth-1 BeginTrans: changes live only in the private overlay.
        SchemaOutcome delOut = s.OpenWriter().DeleteQueryDef(s.Workspace, "Q1", out int deletedId);
        Assert.True(delOut.Succeeded, $"{delOut.Refused} {delOut.Accepted}");
        Assert.True(deletedId < 0);

        PrivateOverlay? ov = s.Workspace.OverlayOf(s.Cache);
        Assert.NotNull(ov);

        CatalogSnapshot overlayCat = s.OpenCatalog(useOverlay: true);
        ulong extent = s.EffectivePages;

        // With overlay: Q1 is gone and its MSysQueries rows are also deleted (zero orphans).
        QueryCatalog? overlayQueries = QueryCatalog.Read(s.Cache, D, overlayCat, extent, out string? ovFail, ov);
        Assert.NotNull(overlayQueries);
        Assert.Null(ovFail);
        Assert.DoesNotContain(overlayQueries!.Queries, q => q.Name == "Q1");
        Assert.Empty(overlayQueries.Orphans);

        // Without overlay: stale disk MSysQueries rows appear as orphans against the overlay CatalogSnapshot.
        QueryCatalog? diskQueriesAgainstOverlayCat = QueryCatalog.Read(s.Cache, D, overlayCat, extent, out string? diskFail);
        Assert.NotNull(diskQueriesAgainstOverlayCat);
        Assert.Null(diskFail);
        Assert.NotEmpty(diskQueriesAgainstOverlayCat!.Orphans);

        // Rollback restores Q1 cleanly on both disk and overlay.
        Assert.True(s.Workspace.Rollback().Succeeded);
        CatalogSnapshot afterRbCat = s.OpenCatalog(useOverlay: false);
        QueryCatalog? afterRb = QueryCatalog.Read(s.Cache, D, afterRbCat, s.EffectivePages, out string? rbFail);
        Assert.NotNull(afterRb);
        Assert.Null(rbFail);
        Assert.Contains(afterRb!.Queries, q => q.Name == "Q1");
        Assert.Empty(afterRb.Orphans);
    }

    // -------------------------------------------------------------------------
    // Item 2 (BUG-CRB-033): Overlay-aware CheckConstraintCatalog.Read & SchemaWriter CHECK readers
    // -------------------------------------------------------------------------

    [Fact]
    public void CheckConstraintCatalog_and_SchemaWriter_CHECK_readers_observe_active_overlay()
    {
        using var s = new TestSession(SynthesizeAccdb());
        ulong ts = SchemaWriter.DateBits(new DateTime(2026, 12, 16, 12, 0, 1));

        SchemaOutcome tblOut = s.OpenWriter().CreateTable(
            s.Workspace,
            new CreateTableRequest("T1", [new NewField("ID", NewFieldType.Long), new NewField("V", NewFieldType.Long)], SchemaRoute.Ado),
            ts,
            ts);
        Assert.True(tblOut.Succeeded, $"{tblOut.Refused} {tblOut.Accepted}");
        s.SyncPages();

        SchemaOutcome ckOut = s.OpenWriter().AddCheckConstraint(
            s.Workspace,
            new AddCheckConstraintRequest("T1", "CK_V", "V", "V > 0", SchemaRoute.Ado),
            ts,
            ts);
        Assert.True(ckOut.Succeeded, $"{ckOut.Refused} {ckOut.Accepted}");
        s.SyncPages();

        CatalogSnapshot committedCat = s.OpenCatalog(useOverlay: false);
        IReadOnlyList<CheckConstraintCatalogEntry>? committedChecks =
            CheckConstraintCatalog.Read(s.Cache, D, committedCat, s.EffectivePages, out string? ccFail);
        Assert.NotNull(committedChecks);
        Assert.Null(ccFail);
        CheckConstraintCatalogEntry ckEntry = Assert.Single(committedChecks!, c => c.Name == "CK_V");

        // Start a transaction and delete the Type 9 CHECK row only inside the overlay.
        Assert.Null(s.Workspace.BeginTrans(out MutationOpen beginOpen, out _));
        Assert.Equal(MutationOpen.None, beginOpen);

        using MutationSemantics objSemantics = MutationSemantics.Compile("MSysObjects", committedCat.ObjectTable, null, NewRuleBinder(), D.IndexDescriptor);
        AcceptOutcome delCk = s.Workspace.AcceptSchemaChange(
            s.Cache,
            objSemantics,
            p =>
            {
                var source = new PageSource(s.Cache, p.Overlay);
                using RowView? row = RowResolver.Resolve(source, D, ckEntry.Root, out TraversalFailure? rf);
                if (row is null)
                {
                    return new CompiledChange(null, $"resolve failed: {rf?.Predicate}");
                }
                var delta = new DataPageDeleteDelta(ckEntry.Root.Row, D);
                EditResult edited = p.Edit(ckEntry.Root.Page, delta);
                if (!edited.Succeeded)
                {
                    return new CompiledChange(null, $"delete failed: {edited.Failure}");
                }
                return new CompiledChange(
                    new PhysicalChange(
                        s.Cache,
                        [new PageEdit(ckEntry.Root.Page, delta, PageRole.Data)],
                        [new LockResource(ckEntry.Root.Page, LockPurpose.DataPage)]),
                    null);
            });
        Assert.True(delCk.Accepted, $"{delCk.Error} {delCk.Detail}");

        PrivateOverlay? ov = s.Workspace.OverlayOf(s.Cache);
        Assert.NotNull(ov);

        // Overlay read sees CK_V deleted; non-overlay read still sees CK_V on disk.
        IReadOnlyList<CheckConstraintCatalogEntry>? ovChecks =
            CheckConstraintCatalog.Read(s.Cache, D, s.OpenCatalog(useOverlay: true), s.EffectivePages, out string? ovFail, ov);
        Assert.NotNull(ovChecks);
        Assert.Null(ovFail);
        Assert.DoesNotContain(ovChecks!, c => c.Name == "CK_V");

        IReadOnlyList<CheckConstraintCatalogEntry>? diskChecks =
            CheckConstraintCatalog.Read(s.Cache, D, committedCat, s.Pages, out string? diskFail, overlay: null);
        Assert.NotNull(diskChecks);
        Assert.Null(diskFail);
        Assert.Contains(diskChecks!, c => c.Name == "CK_V");

        // SchemaWriter constructed with overlay sees CK_V absent via TryHasCheckConstraint.
        SchemaWriter ovWriter = s.OpenWriter(passOverlay: true);
        Assert.True(ovWriter.TryHasCheckConstraint("T1", "CK_V", out bool existsInOverlay, out string? hasFail), hasFail);
        Assert.False(existsInOverlay);

        // Even a SchemaWriter constructed with overlay: null sees CK_V absent when explicit overlay is passed (M2).
        SchemaWriter diskWriter = s.OpenWriter(passOverlay: false);
        Assert.True(diskWriter.TryHasCheckConstraint("T1", "CK_V", out bool existsWithOverride, out string? overrideFail, ov), overrideFail);
        Assert.False(existsWithOverride);

        Assert.True(s.Workspace.Rollback().Succeeded);

        // After rollback, CK_V is visible again.
        Assert.True(s.OpenWriter(passOverlay: false).TryHasCheckConstraint("T1", "CK_V", out bool existsAfterRb, out string? rbFail), rbFail);
        Assert.True(existsAfterRb);
    }

    // -------------------------------------------------------------------------
    // Item 3 (BUG-CRB-033): Bounded, fault-safe AttachmentBlobCodec
    // -------------------------------------------------------------------------

    [Fact]
    public void AttachmentBlobCodec_roundtrips_valid_and_uncompressed_payloads()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"calcdb-w104-att-{Guid.NewGuid():N}.txt");
        byte[] raw = Encoding.UTF8.GetBytes("Hello Wave 104 attachment payload!");
        try
        {
            File.WriteAllBytes(tempFile, raw);
            byte[] encoded = HostEffectTestHelpers.EncodeAttachmentFromFile(tempFile, out string fileName, out string fileType);
            Assert.Equal(Path.GetFileName(tempFile), fileName);
            Assert.Equal("txt", fileType);

            Assert.True(AttachmentBlobCodec.TryDecodeForDaoValue(encoded, out byte[]? daoBytes, out string? fail));
            Assert.Null(fail);
            Assert.NotNull(daoBytes);
            Assert.Equal(daoBytes, AttachmentBlobCodec.DecodeForDaoValue(encoded));

            Assert.True(AttachmentBlobCodec.TryExtractRawPayload(encoded, out byte[]? extracted, out string? rawFail));
            Assert.Null(rawFail);
            Assert.Equal(raw, extracted);
            Assert.Equal(raw, AttachmentBlobCodec.ExtractRawPayload(encoded));
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }

        // Uncompressed wrapper (compressedFlag == 0) uses [u32 0][u32 uncompressedLen][payload]
        // (evidence/r-q103-ready-gate/attachment-blob-edge-and-complex-history-accdb e8f4a78f50.a1 page 60 0e6b..0ea9, raw.zip).
        byte[] uncompressed = [0, 0, 0, 0, 4, 0, 0, 0, 0xAA, 0xBB, 0xCC, 0xDD];
        Assert.True(AttachmentBlobCodec.TryDecodeForDaoValue(uncompressed, out byte[]? uncompData, out string? uncompFail));
        Assert.Null(uncompFail);
        Assert.Equal([0xAA, 0xBB, 0xCC, 0xDD], uncompData);

        byte[] shortUncompressed = [0, 0, 0, 0, 2, 0, 0, 0, 0x55, 0x66];
        Assert.True(AttachmentBlobCodec.TryDecodeForDaoValue(shortUncompressed, out byte[]? shortUncompData, out _));
        Assert.Equal([0x55, 0x66], shortUncompData);

        // Truncated or length-mismatched flag-0 blobs are rejected as corrupt.
        byte[] truncatedFlag0 = [0, 0, 0, 0, 0x55, 0x66];
        Assert.False(AttachmentBlobCodec.TryDecodeForDaoValue(truncatedFlag0, out _, out string? truncFlag0Fail));
        Assert.Contains("NotModelled.AttachmentBlobCorrupt", truncFlag0Fail);

        // Short (< 4 bytes) and unknown flag (!= 0 && != 1) pass through unchanged.
        byte[] shortBlob = [1, 2, 3];
        Assert.True(AttachmentBlobCodec.TryDecodeForDaoValue(shortBlob, out byte[]? shortData, out _));
        Assert.Equal(shortBlob, shortData);

        // headerLen < 12 in TryExtractRawPayload falls back to returning uncompressed wrapper intact (m1).
        byte[] smallHeaderUncompressed = [0, 0, 0, 0, 10, 0, 0, 0, 4, 0, 0, 0, 1, 0, 0, 0, 0xDE, 0xAD];
        Assert.True(AttachmentBlobCodec.TryExtractRawPayload(smallHeaderUncompressed, out byte[]? fallbackPayload, out _));
        Assert.Equal([4, 0, 0, 0, 1, 0, 0, 0, 0xDE, 0xAD], fallbackPayload);
    }

    [Fact]
    public void AttachmentBlobCodec_rejects_oversized_overlong_truncated_and_corrupt_zlib_streams()
    {
        // 1. Declared length exceeds MaxDecompressedBytes (64 MiB) -> rejected immediately before ZLibStream/OOM.
        byte[] oversizedHeader = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(oversizedHeader.AsSpan(0, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(oversizedHeader.AsSpan(4, 4), (uint)AttachmentBlobCodec.MaxDecompressedBytes + 1u);
        Assert.False(AttachmentBlobCodec.TryDecodeForDaoValue(oversizedHeader, out byte[]? overData, out string? overFail));
        Assert.Null(overData);
        Assert.Contains("NotModelled.AttachmentBlobTooLarge", overFail);
        Assert.Throws<AttachmentBlobCorruptionException>(() => AttachmentBlobCodec.DecodeForDaoValue(oversizedHeader));
        Assert.Throws<AttachmentBlobCorruptionException>(() => AttachmentBlobCodec.ExtractRawPayload(oversizedHeader));

        // 2. Overlong zip-bomb stream (compresses 64 KiB of zeros, header lies with expectedLength = 16).
        byte[] bombPayload = new byte[64 * 1024];
        byte[] overlongBlob = BuildCompressedBlob(declaredLength: 16u, bombPayload);
        Assert.False(AttachmentBlobCodec.TryDecodeForDaoValue(overlongBlob, out byte[]? bombData, out string? bombFail));
        Assert.Null(bombData);
        Assert.Contains("NotModelled.AttachmentBlobCorrupt", bombFail);
        Assert.Contains("exceeds declared uncompressed length", bombFail);
        Assert.Throws<AttachmentBlobCorruptionException>(() => AttachmentBlobCodec.DecodeForDaoValue(overlongBlob));

        // 3. Truncated stream (compresses 10 bytes, header declares 100 bytes).
        byte[] truncatedBlob = BuildCompressedBlob(declaredLength: 100u, new byte[10]);
        Assert.False(AttachmentBlobCodec.TryDecodeForDaoValue(truncatedBlob, out byte[]? truncData, out string? truncFail));
        Assert.Null(truncData);
        Assert.Contains("NotModelled.AttachmentBlobCorrupt", truncFail);
        Assert.Contains("truncated", truncFail);
        Assert.Throws<AttachmentBlobCorruptionException>(() => AttachmentBlobCodec.DecodeForDaoValue(truncatedBlob));

        // 4. Corrupt ZLib bytes -> typed failure (no unhandled InvalidDataException).
        byte[] corruptBlob = [1, 0, 0, 0, 16, 0, 0, 0, 0xDE, 0xAD, 0xBE, 0xEF, 0x00, 0x11];
        Assert.False(AttachmentBlobCodec.TryDecodeForDaoValue(corruptBlob, out byte[]? badData, out string? badFail));
        Assert.Null(badData);
        Assert.Contains("NotModelled.AttachmentBlobCorrupt", badFail);
        Assert.Throws<AttachmentBlobCorruptionException>(() => AttachmentBlobCodec.DecodeForDaoValue(corruptBlob));
        Assert.False(AttachmentBlobCodec.TryExtractRawPayload(corruptBlob, out _, out string? rawBadFail));
        Assert.Contains("NotModelled.AttachmentBlobCorrupt", rawBadFail);

        // 5. Empty 0-byte ZLib stream with compressedFlag == 1 and expectedLength == 0 -> rejected as corrupt (m1).
        byte[] emptyZlib = [1, 0, 0, 0, 0, 0, 0, 0];
        Assert.False(AttachmentBlobCodec.TryDecodeForDaoValue(emptyZlib, out byte[]? emptyData, out string? emptyFail));
        Assert.Null(emptyData);
        Assert.Contains("NotModelled.AttachmentBlobCorrupt", emptyFail);
        Assert.Throws<AttachmentBlobCorruptionException>(() => AttachmentBlobCodec.DecodeForDaoValue(emptyZlib));
    }

    [Fact]
    public void AttachmentBlobCodec_EncodeFromFile_enforces_MaxDecompressedBytes_symmetrically_before_reading()
    {
        // W-L3 / R-COMPLEX-1 / BUG-ATTACHMENT-ROUNDTRIP:
        // EncodeFromFile must refuse any file whose (wrapper header + raw bytes) exceeds MaxDecompressedBytes (64 MiB)
        // BEFORE reading/allocating the file, and must admit + round-trip an exact-ceiling payload.
        string dir = Path.Combine(Path.GetTempPath(), $"calcdb-w206-att-limit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            // For ".txt" (3 chars + NUL = 4 UTF-16 chars = 8 bytes): headerLen = 12 + 8 = 20 bytes.
            const int txtHeaderLen = 20;
            int maxRawForTxt = AttachmentBlobCodec.MaxDecompressedBytes - txtHeaderLen;

            // 1. Raw file size = MaxDecompressedBytes - headerLen + 1 (still < 64 MiB raw, but header + raw == 64 MiB + 1):
            //    must be rejected before allocating/reading.
            string overByOneTxt = Path.Combine(dir, "over_by_one.txt");
            using (var fs = new FileStream(overByOneTxt, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.SetLength(maxRawForTxt + 1L);
            }
            AttachmentBlobCorruptionException exTxt = Assert.Throws<AttachmentBlobCorruptionException>(
                () => HostEffectTestHelpers.EncodeAttachmentFromFile(overByOneTxt, out _, out _));
            Assert.Contains("NotModelled.AttachmentBlobTooLarge", exTxt.Message);

            // 2. Uncompressed ".zip" attachment exceeding ceiling by 1 byte must also be refused before reading.
            string overByOneZip = Path.Combine(dir, "over_by_one.zip");
            using (var fs = new FileStream(overByOneZip, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.SetLength(maxRawForTxt + 1L);
            }
            AttachmentBlobCorruptionException exZip = Assert.Throws<AttachmentBlobCorruptionException>(
                () => HostEffectTestHelpers.EncodeAttachmentFromFile(overByOneZip, out _, out _));
            Assert.Contains("NotModelled.AttachmentBlobTooLarge", exZip.Message);

            // 3. Exact ceiling (header + raw == MaxDecompressedBytes) succeeds and round-trips cleanly through TryDecodeForDaoValue!
            string exactMaxTxt = Path.Combine(dir, "exact_max.txt");
            using (var fs = new FileStream(exactMaxTxt, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.SetLength(maxRawForTxt);
            }
            byte[] encoded = HostEffectTestHelpers.EncodeAttachmentFromFile(exactMaxTxt, out string encName, out string encType);
            Assert.Equal("exact_max.txt", encName);
            Assert.Equal("txt", encType);
            Assert.Equal((uint)AttachmentBlobCodec.MaxDecompressedBytes, BinaryPrimitives.ReadUInt32LittleEndian(encoded.AsSpan(4, 4)));
            Assert.True(AttachmentBlobCodec.TryDecodeForDaoValue(encoded, out byte[]? decoded, out string? decodeFail), decodeFail);
            Assert.Equal(AttachmentBlobCodec.MaxDecompressedBytes, decoded!.Length);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // Item 4 (BUG-CRB-037): Deferred WholePage TableDef close-edit clobber guards
    // -------------------------------------------------------------------------

    [Fact]
    public void Deferred_WholePage_TableDef_close_edit_blocks_subsequent_DML_and_DDL_until_flushed()
    {
        using var s = new TestSession(SynthesizeAccdb());
        ulong ts = SchemaWriter.DateBits(new DateTime(2026, 12, 16, 12, 0, 1));

        SchemaOutcome createOut = s.OpenWriter().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                "T1",
                [new NewField("ID", NewFieldType.Counter), new NewField("V", NewFieldType.Long)],
                SchemaRoute.Sql,
                Indexes: [new NewIndex("PK_T1", ["ID"], PrimaryKey: true)]),
            ts,
            ts);
        Assert.True(createOut.Succeeded, $"{createOut.Refused} {createOut.Accepted}");
        s.SyncPages();

        SchemaOutcome ixOut = s.OpenWriter().CreateIndex(
            s.Workspace,
            new CreateIndexRequest("T1", new NewIndex("IxV", ["V"], PrimaryKey: false), SchemaRoute.Sql),
            ts);
        Assert.True(ixOut.Succeeded, $"{ixOut.Refused} {ixOut.Accepted}");
        s.SyncPages();

        // Insert 1 row at depth 0 so RowCount == 1, AutoNumber == 2.
        TableDefinition t1Before = OpenTable(s, "T1", useOverlay: false);
        using (MutationSemantics sem = MutationSemantics.Compile("T1", t1Before, null, NewRuleBinder(), D.IndexDescriptor))
        {
            var ctx = new TableEditContext(
                sem,
                new StoredUniqueProbe(s.Cache, D, t1Before, s.EffectivePages),
                1033,
                hasRelationships: false,
                footprints: new TableFootprints(s.Cache, D, t1Before, s.EffectivePages));
            using TableCursor cursor = TableCursor.Open(new PageSource(s.Cache, (PrivateOverlay?)null), D, t1Before, s.EffectivePages, 0, out _)!;
            using var frame = new EditFrame(ctx, cursor, s.Workspace);
            Assert.True(frame.AddNew().Succeeded);
            Assert.True(frame.Assign(t1Before.Columns[1], new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 42 }).Succeeded);
            UpdateOutcome ins = frame.Update();
            Assert.True(ins.Succeeded, $"{ins.Error} {ins.Open} {ins.Detail}");
        }
        s.SyncPages();

        // Queue a deferred WholePage TableDef close-edit via SetFieldOrdinalPosition.
        SchemaOutcome ordOut = s.OpenWriter().SetFieldOrdinalPosition(s.Workspace, "T1", "ID", 2, ts);
        Assert.True(ordOut.Succeeded, $"{ordOut.Refused} {ordOut.Accepted}");
        Assert.False(ordOut.PublishedAny);
        Assert.True(s.Workspace.HasPendingDeferredWholePageEdit(s.Cache));

        // Depth-0 DML (AddNew AutoNumber advance, Delete, DeleteEveryRow) MUST be refused cleanly.
        TableDefinition t1Pending = OpenTable(s, "T1", useOverlay: false);
        using (MutationSemantics sem = MutationSemantics.Compile("T1", t1Pending, null, NewRuleBinder(), D.IndexDescriptor))
        {
            var ctx = new TableEditContext(
                sem,
                new StoredUniqueProbe(s.Cache, D, t1Pending, s.EffectivePages),
                1033,
                hasRelationships: false,
                footprints: new TableFootprints(s.Cache, D, t1Pending, s.EffectivePages));
            using TableCursor cursor = TableCursor.Open(new PageSource(s.Cache, (PrivateOverlay?)null), D, t1Pending, s.EffectivePages, 0, out _)!;
            using var frame = new EditFrame(ctx, cursor, s.Workspace);

            // AddNew tries to publish AutoNumber advance via PublishNonTransactional -> refused cleanly.
            EditOutcome addBlocked = frame.AddNew();
            Assert.False(addBlocked.Succeeded);
            Assert.Equal(MutationOpen.Publication, addBlocked.Open);
            Assert.Contains("NotModelled.PendingDeferredTableDefCloseEdit", addBlocked.Detail);

            // Delete existing row -> refused in AcceptBatch cleanly.
            Assert.Equal(MoveOutcome.Moved, cursor.MoveFirst());
            UpdateOutcome delBlocked = frame.Delete();
            Assert.False(delBlocked.Succeeded);
            Assert.Equal(MutationOpen.Publication, delBlocked.Open);
            Assert.Contains("NotModelled.PendingDeferredTableDefCloseEdit", delBlocked.Detail);

            // DeleteEveryRow -> refused before statement BeginTrans without flushing WholePage!
            UpdateOutcome delAllBlocked = frame.DeleteEveryRow(out int deletedRows);
            Assert.False(delAllBlocked.Succeeded);
            Assert.Equal(0, deletedRows);
            Assert.Equal(MutationOpen.Publication, delAllBlocked.Open);
            Assert.Contains("NotModelled.PendingDeferredTableDefCloseEdit", delAllBlocked.Detail);
            Assert.True(s.Workspace.HasPendingDeferredWholePageEdit(s.Cache));
        }

        // Subsequent DDL mutations MUST be refused cleanly while the WholePage close-edit is pending.
        SchemaWriter w = s.OpenWriter();
        Assert.Equal(MutationOpen.Publication, w.DropIndex(s.Workspace, new DropIndexRequest("T1", "IxV", SchemaRoute.Sql), ts).Accepted.Open);
        Assert.Equal(MutationOpen.Publication, w.DropTable(s.Workspace, new DropTableRequest("T1", SchemaRoute.Sql)).Accepted.Open);
        Assert.Equal(MutationOpen.Publication, w.AddField(s.Workspace, new AddFieldRequest("T1", new NewField("W", NewFieldType.Long), SchemaRoute.Dao), ts).Accepted.Open);
        Assert.Equal(MutationOpen.Publication, w.AddCheckConstraint(s.Workspace, new AddCheckConstraintRequest("T1", "CK1", "V", "V > 0", SchemaRoute.Ado), ts, ts).Accepted.Open);
        Assert.Equal(MutationOpen.Publication, w.CreateIndex(s.Workspace, new CreateIndexRequest("T1", new NewIndex("IxV2", ["V"], false), SchemaRoute.Sql), ts).Accepted.Open);
        Assert.Equal(MutationOpen.Publication, w.AlterAddColumn(s.Workspace, new AlterAddColumnRequest("T1", new NewField("W", NewFieldType.Long), SchemaRoute.Sql), ts).Accepted.Open);
        Assert.Equal(MutationOpen.Publication, w.CreateQueryDef(s.Workspace, new CreateQueryDefRequest("Q1", QueryFamily.Select, SimpleSelectRows("T1")), ts, ts, out _).Accepted.Open);
        Assert.Equal(MutationOpen.Publication, w.SetTableValidationProperty(s.Workspace, "T1", FieldValidationProperty.ValidationRule, "[V] > 0", ts).Accepted.Open);

        // Close flushes the deferred WholePage TableDef cleanly and preserves RowCount == 1 + reordered columns.
        (MutationOpen closeOpen, string? closeDetail) = s.Workspace.PublishCloseCommit(s.Cache);
        Assert.Equal(MutationOpen.None, closeOpen);
        Assert.Null(closeDetail);
        Assert.False(s.Workspace.HasPendingDeferredWholePageEdit(s.Cache));

        TableDefinition t1After = OpenTable(s, "T1", useOverlay: false);
        Assert.Equal(1u, t1After.RowCount);
        Assert.Equal(["V", "ID"], t1After.Columns.Select(c => c.Name).ToArray());
        Assert.Empty(Inspector.Inspect(s.File.Snapshot(), D).Problems);
    }

    // -------------------------------------------------------------------------
    // Item 5 (BUG-CRB-037): BeginTrans typed refusal instead of uncaught InvalidOperationException
    // -------------------------------------------------------------------------

    [Fact]
    public void BeginTrans_surfaces_typed_refusal_when_deferred_close_flush_fails()
    {
        using var s = new TestSession(SynthesizeAccdb());
        ulong ts = SchemaWriter.DateBits(new DateTime(2026, 12, 16, 12, 0, 1));

        SchemaOutcome createOut = s.OpenWriter().CreateTable(
            s.Workspace,
            new CreateTableRequest("T1", [new NewField("ID", NewFieldType.Long), new NewField("V", NewFieldType.Long)], SchemaRoute.Sql),
            ts,
            ts);
        Assert.True(createOut.Succeeded, $"{createOut.Refused} {createOut.Accepted}");
        s.SyncPages();

        SchemaOutcome ordOut = s.OpenWriter().SetFieldOrdinalPosition(s.Workspace, "T1", "ID", 2, ts);
        Assert.True(ordOut.Succeeded, $"{ordOut.Refused} {ordOut.Accepted}");
        Assert.True(s.Workspace.HasPendingDeferredWholePageEdit(s.Cache));

        // Simulate publication failure when BeginTrans attempts to flush deferred close catalog edits.
        s.Publisher.FailWritable = true;

        // 1. Typed overload returns null MutationError with MutationOpen.Publication, no exception, depth remains 0.
        MutationError? err = s.Workspace.BeginTrans(out MutationOpen open, out string? detail);
        Assert.Null(err);
        Assert.Equal(MutationOpen.Publication, open);
        Assert.NotNull(detail);
        Assert.Equal(0, s.Workspace.Depth);
        Assert.True(s.Workspace.HasPendingDeferredWholePageEdit(s.Cache));

        // 2. Legacy 0-arg overload throws typed BeginTransRefusalException (NOT InvalidOperationException), depth remains 0.
        BeginTransRefusalException ex = Assert.Throws<BeginTransRefusalException>(() => s.Workspace.BeginTrans());
        Assert.Equal(MutationOpen.Publication, ex.Open);
        Assert.False(string.IsNullOrEmpty(ex.Detail));
        Assert.Equal(0, s.Workspace.Depth);
        Assert.True(s.Workspace.HasPendingDeferredWholePageEdit(s.Cache));

        // 3. Once writable again, BeginTrans flushes the preserved deferred close edit and enters depth 1 cleanly.
        s.Publisher.FailWritable = false;
        MutationError? okErr = s.Workspace.BeginTrans(out MutationOpen okOpen, out string? okDetail);
        Assert.Null(okErr);
        Assert.Equal(MutationOpen.None, okOpen);
        Assert.Null(okDetail);
        Assert.Equal(1, s.Workspace.Depth);
        Assert.False(s.Workspace.HasPendingDeferredWholePageEdit(s.Cache));
        Assert.True(s.Workspace.CommitTrans().Succeeded);

        TableDefinition t1After = OpenTable(s, "T1", useOverlay: false);
        Assert.Equal(["V", "ID"], t1After.Columns.Select(c => c.Name).ToArray());
    }

    [Fact]
    public void BeginTrans_refuses_multi_file_deferred_close_flush_and_statement_level_object_row_close_edits()
    {
        using var s1 = new TestSession(SynthesizeAccdb());
        using var s2 = new TestSession(SynthesizeAccdb());
        ulong ts = SchemaWriter.DateBits(new DateTime(2026, 12, 16, 12, 0, 1));

        // Create T1 in both files using separate coordinators first so each file is initialized.
        Assert.True(s1.OpenWriter().CreateTable(s1.Workspace, new CreateTableRequest("T1", [new NewField("ID", NewFieldType.Long), new NewField("V", NewFieldType.Long)], SchemaRoute.Sql), ts, ts).Succeeded);
        Assert.True(s2.OpenWriter().CreateTable(s2.Workspace, new CreateTableRequest("T1", [new NewField("ID", NewFieldType.Long), new NewField("V", NewFieldType.Long)], SchemaRoute.Sql), ts, ts).Succeeded);
        s1.SyncPages();
        s2.SyncPages();

        // Queue a SetTableAttributes DataPageReplaceRowDelta on s1 and verify BeginStatement + BeginTrans refuses it cleanly (M4/m3).
        SchemaOutcome attrOut = s1.OpenWriter().SetTableAttributes(s1.Workspace, new SetTableAttributesRequest("T1", 1, SchemaRoute.Dao), ts);
        Assert.True(attrOut.Succeeded, $"{attrOut.Refused} {attrOut.Accepted}");
        using (StatementScope stmt = s1.Workspace.BeginStatement())
        {
            MutationError? stmtErr = s1.Workspace.BeginTrans(out MutationOpen stmtOpen, out string? stmtDetail);
            Assert.Null(stmtErr);
            Assert.Equal(MutationOpen.Publication, stmtOpen);
            Assert.Contains("NotModelled.PendingDeferredTableDefCloseEdit", stmtDetail);
            Assert.Equal(0, s1.Workspace.Depth);
            Assert.NotEmpty(s1.Workspace.PeekDeferredCloseEdits(s1.Cache));
        }

        // Queue deferred close catalog edits on TWO caches in the same workspace -> explicit BeginTrans refuses atomically before flushing either (M4).
        byte[] snap1Before = s1.File.Snapshot();
        byte[] snap2Before = s2.File.Snapshot();
        s1.Workspace.AppendDeferredCloseEdits(s2.Cache, s1.Workspace.PeekDeferredCloseEdits(s1.Cache));
        MutationError? multiErr = s1.Workspace.BeginTrans(out MutationOpen multiOpen, out string? multiDetail);
        Assert.Null(multiErr);
        Assert.Equal(MutationOpen.Publication, multiOpen);
        Assert.Contains("NotModelled.MultiFileDeferredCloseFlush", multiDetail);
        Assert.Equal(0, s1.Workspace.Depth);
        Assert.Equal(snap1Before, s1.File.Snapshot());
        Assert.Equal(snap2Before, s2.File.Snapshot());
    }

    // -------------------------------------------------------------------------
    // Item 6 (BUG-CRB-037): SchemaWriter distinguishes QueryDef (Type == 5, Id < 0) from tables
    // -------------------------------------------------------------------------

    [Fact]
    public void SchemaWriter_distinguishes_QueryDef_from_tables_and_enforces_3010_collision()
    {
        using var s = new TestSession(SynthesizeAccdb());
        ulong ts = SchemaWriter.DateBits(new DateTime(2026, 12, 16, 12, 0, 1));

        SchemaOutcome createOut = s.OpenWriter().CreateTable(
            s.Workspace,
            new CreateTableRequest("T1", [new NewField("ID", NewFieldType.Long)], SchemaRoute.Sql),
            ts,
            ts);
        Assert.True(createOut.Succeeded, $"{createOut.Refused} {createOut.Accepted}");
        s.SyncPages();

        SchemaOutcome qOut = s.OpenWriter().CreateQueryDef(
            s.Workspace,
            new CreateQueryDefRequest("Q1", QueryFamily.Select, SimpleSelectRows("T1")),
            ts,
            ts,
            out int qId);
        Assert.True(qOut.Succeeded, $"{qOut.Refused} {qOut.Accepted}");
        Assert.True(qId < 0);
        s.SyncPages();
        Assert.Equal(MutationOpen.None, s.Workspace.FlushDeferredCatalogCommit(s.Cache).Open);

        SchemaWriter w = s.OpenWriter();

        // Duplicate-name checks across TablesContainer MUST still reject colliding QueryDef names with 3010.
        SchemaOutcome dupCreate = w.CreateTable(
            s.Workspace,
            new CreateTableRequest("q1", [new NewField("ID", NewFieldType.Long)], SchemaRoute.Sql),
            ts,
            ts,
            acceptsError: _ => false);
        Assert.False(dupCreate.Succeeded);
        Assert.Equal(3010, dupCreate.Refused?.Error);

        SchemaOutcome dupLink = w.CreateLinkedTable(
            s.Workspace,
            new CreateLinkedTableRequest("Q1", "Src", @"C:\temp\other.accdb"),
            ts,
            ts);
        Assert.False(dupLink.Succeeded);
        Assert.Equal(3010, dupLink.Refused?.Error);

        SchemaOutcome dupRename = w.RenameTable(s.Workspace, new RenameTableRequest("T1", "q1", SchemaRoute.Dao), ts);
        Assert.False(dupRename.Succeeded);
        Assert.NotNull(dupRename.Refused?.NotWritten);

        // Table-only lookups MUST treat Q1 as missing/not-a-table — never casting negative QueryDef.Id to page 2,147,483,648!
        SchemaOutcome dropQ = w.DropTable(s.Workspace, new DropTableRequest("Q1", SchemaRoute.Sql));
        Assert.False(dropQ.Succeeded);
        Assert.Contains("does not list", dropQ.Refused?.NotWritten);

        SchemaOutcome ixQ = w.CreateIndex(s.Workspace, new CreateIndexRequest("Q1", new NewIndex("Ix1", ["ID"], false), SchemaRoute.Sql), ts);
        Assert.False(ixQ.Succeeded);
        Assert.Contains("does not list", ixQ.Refused?.NotWritten);

        SchemaOutcome addColQ = w.AlterAddColumn(s.Workspace, new AlterAddColumnRequest("Q1", new NewField("X", NewFieldType.Long), SchemaRoute.Sql), ts);
        Assert.False(addColQ.Succeeded);
        Assert.Contains("does not list", addColQ.Refused?.NotWritten);

        SchemaOutcome addFieldQ = w.AddField(s.Workspace, new AddFieldRequest("Q1", new NewField("X", NewFieldType.Long), SchemaRoute.Dao), ts);
        Assert.False(addFieldQ.Succeeded);
        Assert.Contains("does not list", addFieldQ.Refused?.NotWritten);

        SchemaOutcome dropIxQ = w.DropIndex(s.Workspace, new DropIndexRequest("Q1", "Ix1", SchemaRoute.Sql), ts);
        Assert.False(dropIxQ.Succeeded);
        Assert.Contains("does not list", dropIxQ.Refused?.NotWritten);

        SchemaOutcome addCkQ = w.AddCheckConstraint(s.Workspace, new AddCheckConstraintRequest("Q1", "CK1", "ID", "ID > 0", SchemaRoute.Ado), ts, ts);
        Assert.False(addCkQ.Succeeded);
        Assert.Contains("does not list", addCkQ.Refused?.NotWritten);

        Assert.False(w.TryHasCheckConstraint("Q1", "CK1", out bool hasCk, out string? hasCkFail));
        Assert.False(hasCk);
        Assert.Contains("was not found", hasCkFail);

        SchemaOutcome ordQ = w.SetFieldOrdinalPosition(s.Workspace, "Q1", "ID", 0, ts);
        Assert.False(ordQ.Succeeded);
        Assert.Contains("missing, system, or linked", ordQ.Refused?.NotWritten);

        SchemaOutcome renIxQ = w.RenameIndex(s.Workspace, new RenameIndexRequest("Q1", "Ix1", "Ix2", SchemaRoute.Dao), ts);
        Assert.False(renIxQ.Succeeded);
        Assert.Contains("missing, system, or linked", renIxQ.Refused?.NotWritten);

        SchemaOutcome refreshQ = w.RefreshLink(s.Workspace, new RefreshLinkedTableRequest("Q1", @"C:\temp\other.accdb"), ts, ts);
        Assert.False(refreshQ.Succeeded);
        Assert.Equal(3265, refreshQ.Refused?.Error);

        // Trailing space collision ("Q1 ") matches "Q1" in TablesContainer (M5), and lone surrogate never throws ArgumentException (M5).
        SchemaOutcome trailingSpaceDup = w.CreateTable(
            s.Workspace,
            new CreateTableRequest("Q1 ", [new NewField("ID", NewFieldType.Long)], SchemaRoute.Sql),
            ts,
            ts,
            acceptsError: _ => false);
        Assert.False(trailingSpaceDup.Succeeded);
        Assert.Equal(3010, trailingSpaceDup.Refused?.Error);

        Assert.Equal("Bad\uD800Name", SchemaWriter.SafeNormalizeFormC("Bad\uD800Name"));
        Assert.False(SchemaWriter.TablesContainerNamesEqual("Bad\uD800Name", "Q1"));
    }
}
