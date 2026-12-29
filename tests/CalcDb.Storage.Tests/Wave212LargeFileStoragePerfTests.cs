using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using CalcDb.Storage;
using CalcDb.Storage.Windows;

namespace CalcDb.Storage.Tests;

/// <summary>
/// Wave 212 Track 2 storage scaling &amp; security tests (<c>A-04 §6.2</c>, <c>P5</c>, <c>P18</c>, <c>O1</c>,
/// <c>N10</c>, <c>T-LARGE-14</c>, <c>T-LARGE-18</c>).
/// </summary>
public sealed class Wave212LargeFileStoragePerfTests : IDisposable
{
    private const int PageSize = 4096;
    private readonly string _dir;

    public Wave212LargeFileStoragePerfTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"calcdb-w212-storage-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dir))
            {
                Directory.Delete(_dir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void PageCache_pressure_spill_10000_frames_completes_fast_without_quadratic_cliff_T_LARGE_14()
    {
        // A-04 §6.2 (P5, T-LARGE-14): rotating _spillHand + O(1) direct reclaim of just-spilled slot in
        // ReserveWithPressure eliminates the O(N^2) pressure-spill cliff.
        const int frameCap = 4096;
        const int spillEdits = 10_000;
        var source = new FastPatternPageSource(PageSize);
        var spill = new FastMemorySpillStore(PageSize);
        var cache = new PageCache(source, 1, PageSize, frameCap, spill: spill);
        using PrivateOverlay overlay = cache.CreateOverlay(new LockerId(1));

        // Warm all 4,096 frames with retained unpinned private revisions.
        byte[] patch = [0x5A];
        for (int i = 0; i < frameCap; i++)
        {
            Assert.True(overlay.Edit((ulong)(i + 1), new BytePatch(0, patch)).Succeeded);
        }

        // Measure 10,000 consecutive pressure-spilling revisions.
        long spillsBefore = cache.Counters.SpillWrites;
        long probesBefore = cache.Counters.Probes;
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < spillEdits; i++)
        {
            Assert.True(overlay.Edit((ulong)(frameCap + i + 1), new BytePatch(0, patch)).Succeeded);
        }
        sw.Stop();

        long spillsDone = cache.Counters.SpillWrites - spillsBefore;
        long probesDone = cache.Counters.Probes - probesBefore;
        Assert.Equal(spillEdits, spillsDone);
        // Deterministic O(N) algorithmic bound: O(1) direct reclaim of the just-spilled slot + rotating _spillHand
        // keeps CLOCK probes O(spillEdits) (vs ~40M+ probes under an O(N^2) frame-scan regression).
        Assert.True(
            probesDone <= spillEdits * 4L,
            $"Spilling {spillEdits} frames under pressure performed {probesDone} CLOCK probes (expected O(N) <= {spillEdits * 4L}, no O(N^2) scan).");
        // Conservative parallel-contention wall-clock guard (passes in ~250 ms isolated and ~3 s under heavy
        // 10-project parallel CPU contention; the old O(N^2) cliff took ~21.6 s).
        Assert.True(
            sw.ElapsedMilliseconds < 8000,
            $"Spilling {spillEdits} frames under pressure took {sw.ElapsedMilliseconds} ms (expected O(N) fast path, no O(N^2) cliff).");
    }

    [Fact]
    public void PageCache_RefreshCleanFramesMatching_scans_only_resident_frames_O1()
    {
        // A-04 §6.2 (O1, P16): RefreshCleanFramesMatching invokes predicate in O(ResidentFrames) instead of
        // materializing multi-million-page HashSets.
        var source = new FastPatternPageSource(PageSize);
        var cache = new PageCache(source, 1, PageSize, 256);

        ulong[] residentPages = [1UL, 5UL, 42UL, 524_288UL, 8_388_608UL, 16_777_215UL];
        foreach (ulong p in residentPages)
        {
            using PagePin pin = cache.Pin(p).Pin!;
            Assert.Equal((byte)(p & 0xFF), pin.Bytes[0]);
        }

        int predicateCalls = 0;
        ExternalInvalidationReceipt receipt = cache.RefreshCleanFramesMatching(page =>
        {
            predicateCalls++;
            return page >= 524_288u;
        });

        Assert.False(receipt.SessionClosed);
        Assert.Equal(residentPages.Length, predicateCalls);
        Assert.Equal(3, receipt.InvalidatedPages.Count);
        Assert.Contains(524_288UL, receipt.InvalidatedPages);
        Assert.Contains(8_388_608UL, receipt.InvalidatedPages);
        Assert.Contains(16_777_215UL, receipt.InvalidatedPages);

        // Non-matching low pages remain resident; matched high pages were evicted/invalidated.
        Assert.True(cache.IsPageResident(1UL));
        Assert.True(cache.IsPageResident(5UL));
        Assert.True(cache.IsPageResident(42UL));
        Assert.False(cache.IsPageResident(524_288UL));
        Assert.False(cache.IsPageResident(8_388_608UL));
        Assert.False(cache.IsPageResident(16_777_215UL));
    }

    [Fact]
    public void PageCache_structural_pages_survive_sequential_scan_eviction_P5()
    {
        // A-04 §6.2 (P5): Header (page 0), Page 1, 0x05 bitmap, 0x02 TableDef, 0x03 B-tree interior, and
        // 0x01 owner=0 UsageMap pages remain protected against sequential scan eviction.
        var source = new StructuralPageSource(PageSize);
        var cache = new PageCache(source, 1, PageSize, frameCount: 16, scanAllowance: 4);

        ulong[] structuralPages = [0UL, 1UL, 2UL, 3UL, 4UL, 5UL];
        foreach (ulong p in structuralPages)
        {
            using PagePin pin = cache.Pin(p, AdmissionClass.ReuseCandidate).Pin!;
        }

        // Flood with 200 sequential data pages (owner = 42, non-structural) admitted as Scan.
        for (ulong p = 100; p < 300; p++)
        {
            using PagePin pin = cache.Pin(p, AdmissionClass.Scan).Pin!;
        }

        foreach (ulong p in structuralPages)
        {
            Assert.True(cache.IsPageResident(p), $"Structural page {p} was unexpectedly evicted by sequential scan.");
        }
        Assert.True(cache.Counters.ScanEvictions > 0);
    }

    [Fact]
    public void EncryptedSpillStore_writes_zero_plaintext_bytes_and_detects_tampering_T_LARGE_18()
    {
        // A-04 §6.2 (N10, P18, T-LARGE-18): ephemeral per-session AES-256-GCM spill store writes zero plaintext bytes
        // to the backing file, round-trips cleanly, rejects tampered ciphertext as Damaged, and rejects identity swap.
        var backing = new MemoryDatabaseFile(new byte[PageSize * 8], PageSize, incarnation: 1);
        var raw = new PositionedSpillStore(backing, PageSize + EncryptedSpillStore.OverheadBytes);
        using var encrypted = new EncryptedSpillStore(raw, PageSize, disposeInner: true);

        byte[] sensitivePage = new byte[PageSize];
        byte[] marker = Encoding.ASCII.GetBytes("CALCDB_TOP_SECRET_PLAIN_MARKER_2026_DO_NOT_LEAK_TO_TEMP_DISK!!");
        for (int off = 0; off + marker.Length <= sensitivePage.Length; off += marker.Length)
        {
            marker.CopyTo(sensitivePage, off);
        }

        var id = new SpillRecordIdentity(7, new ImageId(new PageObject(1, 8_388_608UL, 0), 42), SpillRecordIdentity.StoredPage);
        SpillWriteResult w = encrypted.Write(id, sensitivePage);
        Assert.True(w.Succeeded, w.Failure);
        SpillLocator loc = w.Locator!.Value;

        // Inspect raw backing file bytes: must contain ZERO copies of any 16-byte slice of the plaintext marker.
        byte[] rawDisk = backing.Snapshot();
        ReadOnlySpan<byte> needle = marker.AsSpan(0, 16);
        Assert.Equal(-1, rawDisk.AsSpan().IndexOf(needle));

        // Round-trip decrypt returns exact original page.
        byte[] readBack = new byte[PageSize];
        SpillReadResult ok = encrypted.Read(loc, id, readBack);
        Assert.Equal(SpillReadStatus.Valid, ok.Status);
        Assert.Equal(sensitivePage, readBack);

        // Wrong identity fails IdentityMismatch.
        var wrongId = new SpillRecordIdentity(7, new ImageId(new PageObject(1, 8_388_609UL, 0), 42), SpillRecordIdentity.StoredPage);
        Assert.Equal(SpillReadStatus.IdentityMismatch, encrypted.Read(loc, wrongId, readBack).Status);

        // Flip 1 byte in ciphertext area of the raw backing file -> Damaged (CRC32C + AES-GCM auth).
        int payloadOffset = SpillRecordFormat.HeaderSize + EncryptedSpillStore.OverheadBytes + 17;
        byte[] flipped = [ (byte)(rawDisk[payloadOffset] ^ 0xFF) ];
        backing.WriteAt((ulong)payloadOffset, flipped);
        SpillReadResult tampered = encrypted.Read(loc, id, readBack);
        Assert.Equal(SpillReadStatus.Damaged, tampered.Status);
    }

    [WindowsOnlyFact]
    [SupportedOSPlatform("windows")]
    public void TemporarySpillFile_encrypted_and_DeleteOnClose_auto_deletes_without_explicit_File_Delete_T_LARGE_18()
    {
        // Part 1: TemporarySpillFile with encrypt: true round-trips and vanishes on Dispose.
        using (TemporarySpillFile spill = TemporarySpillFile.Create(PageSize, _dir, encrypt: true))
        {
            Assert.True(spill.IsEncrypted);
            Assert.True(File.Exists(spill.Path));
            byte[] page = new byte[PageSize];
            Encoding.ASCII.GetBytes("ENCRYPTED_TEMP_SPILL_PAYLOAD_SECRET").CopyTo(page, 0);
            var id = new SpillRecordIdentity(1, new ImageId(new PageObject(1, 524_288UL, 0), 1), SpillRecordIdentity.StoredPage);

            SpillWriteResult w = spill.Write(id, page);
            Assert.True(w.Succeeded, w.Failure);

            byte[] dst = new byte[PageSize];
            SpillReadResult r = spill.Read(w.Locator!.Value, id, dst);
            Assert.Equal(SpillReadStatus.Valid, r.Status);
            Assert.Equal(page, dst);

            string p = spill.Path;
            spill.Dispose();
            Assert.False(File.Exists(p), "Encrypted TemporarySpillFile must be deleted immediately on Dispose.");
        }

        // Part 2: Raw WindowsFile.CreateTemporary(deleteOnClose: true) auto-deletes on handle close alone
        // (proving kernel FILE_FLAG_DELETE_ON_CLOSE removes the spill file even on crash without File.Delete).
        string rawTempPath = Path.Combine(_dir, $"calcdb-delonclose-{Guid.NewGuid():N}.tmp");
        OpenResult opened = WindowsFile.CreateTemporary(rawTempPath, Admission.Exclusive, deleteOnClose: true);
        Assert.True(opened.Succeeded);
        using (WindowsFile wf = opened.File!)
        {
            Assert.True(File.Exists(rawTempPath));
            Assert.Equal(TransferStatus.Complete, wf.WriteAt(0, new byte[PageSize]).Status);
        }
        Assert.False(File.Exists(rawTempPath), "FILE_FLAG_DELETE_ON_CLOSE must remove temp file automatically when OS handle closes.");
    }

    private sealed class FastPatternPageSource(int pageSize) : IPageSource
    {
        public PageLoad Load(ImageId image, Memory<byte> frame, CancellationToken unwanted)
        {
            frame.Span[..pageSize].Clear();
            frame.Span[0] = (byte)(image.Page.PageNumber & 0xFF);
            return PageLoad.Complete;
        }
    }

    private sealed class StructuralPageSource(int pageSize) : IPageSource
    {
        public PageLoad Load(ImageId image, Memory<byte> frame, CancellationToken unwanted)
        {
            Span<byte> s = frame.Span[..pageSize];
            s.Clear();
            switch (image.Page.PageNumber)
            {
                case 0: // Header
                    s[0] = 0x00;
                    s[1] = 0x01;
                    break;
                case 1: // Page 1 Global UsageMap (owner = 0)
                    s[0] = 0x01;
                    s[1] = 0x01;
                    break;
                case 2: // TableDef (0x02)
                    s[0] = 0x02;
                    s[1] = 0x01;
                    break;
                case 3: // 0x05 UsageMap bitmap
                    s[0] = 0x05;
                    s[1] = 0x01;
                    break;
                case 4: // 0x03 B-tree interior (Level >= 1)
                    s[0] = 0x03;
                    s[1] = 0x01;
                    break;
                case 5: // Dedicated UsageMap page (0x01, owner = 0)
                    s[0] = 0x01;
                    s[1] = 0x01;
                    break;
                default: // Ordinary user data page (0x01, owner = 42)
                    s[0] = 0x01;
                    s[1] = 0x01;
                    BinaryPrimitives.WriteUInt32LittleEndian(s[4..], 42u);
                    break;
            }
            return PageLoad.Complete;
        }
    }

    private sealed class FastMemorySpillStore(int payloadSize) : ISpillStore
    {
        private readonly Dictionary<long, byte[]> _records = [];
        private long _nextSlot;

        public int PayloadSize { get; } = payloadSize;

        public int LiveRecords => _records.Count;

        public SpillWriteResult Write(in SpillRecordIdentity identity, ReadOnlyMemory<byte> payload)
        {
            long slot = _nextSlot++;
            _records[slot] = payload.ToArray();
            return new SpillWriteResult(new SpillLocator(slot, (ulong)(slot + 1)), null);
        }

        public SpillReadResult Read(SpillLocator locator, in SpillRecordIdentity expected, Memory<byte> payload)
        {
            if (!_records.TryGetValue(locator.Slot, out byte[]? data))
            {
                return new SpillReadResult(SpillReadStatus.UnknownLocator);
            }
            data.CopyTo(payload);
            return new SpillReadResult(SpillReadStatus.Valid);
        }

        public void Release(SpillLocator locator) => _records.Remove(locator.Slot);
    }
}
