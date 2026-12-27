using System.Text;
using CalcDb.Catalog;
using CalcDb.Catalog.Repair;
using CalcDb.Format;
using CalcDb.Storage;

namespace CalcDb.Isam.Tests.Catalog;

/// <summary>
/// Targeted tests for <c>W-L4/bounded-repair</c> (<c>M-03</c>) and portable <see cref="AttachmentBlobCodec"/>
/// stream/byte admission (<c>RQ-PORT-01</c>, <c>H-05</c>).
/// </summary>
public sealed class Wave207BoundedRepairAndAttachmentTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly DateTime FixedTimestamp = new(2026, 11, 27, 12, 0, 0);

    private sealed class SyntheticOversizedPositionedFile(ulong declaredExtent) : IPositionedFile
    {
        public int ReadCalls { get; private set; }

        public ulong Incarnation => 1;

        public FileIdentity Identity { get; } = new("vol-big", "oversized.accdb", "synthetic");

        public ulong GetExtent() => declaredExtent;

        public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default)
        {
            ReadCalls++;
            throw new InvalidOperationException("Oversized file must be rejected before issuing any ReadAt call.");
        }

        public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default) =>
            throw new NotSupportedException();

        public FileOperationResult Flush() => throw new NotSupportedException();

        public FileOperationResult SetExtent(ulong extent) => throw new NotSupportedException();

        public void Dispose()
        {
        }
    }

    private sealed class RecordingPositionedFile(byte[] image, int? faultAfterReadCount = null, MidReadFaultKind faultKind = MidReadFaultKind.None)
        : IPositionedFile
    {
        private ulong _incarnation = 1;
        private FileIdentity _identity = new("vol-rec", "rec.accdb", "recording");
        private ulong _extent = (ulong)image.Length;

        public List<(ulong Offset, int Length)> Reads { get; } = [];

        public int MaxSingleReadBytes => Reads.Count == 0 ? 0 : Reads.Max(static r => r.Length);

        public ulong Incarnation => _incarnation;

        public FileIdentity Identity => _identity;

        public ulong GetExtent() => _extent;

        public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default)
        {
            Reads.Add((offset, buffer.Length));
            int callIndex = Reads.Count;

            if (faultAfterReadCount is int trigger && callIndex == trigger)
            {
                switch (faultKind)
                {
                    case MidReadFaultKind.ExternalReplacementIdentity:
                        _identity = new FileIdentity("vol-rec", "rec-replaced.accdb", "recording");
                        break;
                    case MidReadFaultKind.ExternalReplacementIncarnation:
                        return new TransferReceipt
                        {
                            FileIncarnation = _incarnation + 1,
                            RequestId = (ulong)callIndex,
                            RequestGeneration = 1,
                            Attempted = new ByteRange(offset, offset + (ulong)buffer.Length),
                            Status = TransferStatus.Complete,
                            ProvenPrefixBytes = (ulong)buffer.Length,
                        };
                    case MidReadFaultKind.ShortRead:
                        {
                            int half = Math.Max(1, buffer.Length / 2);
                            image.AsSpan((int)offset, half).CopyTo(buffer.Span);
                            return new TransferReceipt
                            {
                                FileIncarnation = _incarnation,
                                RequestId = (ulong)callIndex,
                                RequestGeneration = 1,
                                Attempted = new ByteRange(offset, offset + (ulong)buffer.Length),
                                Status = TransferStatus.Complete,
                                BackendReportedCount = (ulong)half,
                                ProvenPrefixBytes = (ulong)half,
                            };
                        }
                    case MidReadFaultKind.Cancelled:
                        return new TransferReceipt
                        {
                            FileIncarnation = _incarnation,
                            RequestId = (ulong)callIndex,
                            RequestGeneration = 1,
                            Attempted = new ByteRange(offset, offset + (ulong)buffer.Length),
                            Status = TransferStatus.Cancelled,
                            ProvenPrefixBytes = 0,
                        };
                }
            }

            int avail = offset >= (ulong)image.Length
                ? 0
                : (int)Math.Min((ulong)buffer.Length, (ulong)image.Length - offset);
            if (avail > 0)
            {
                image.AsSpan((int)offset, avail).CopyTo(buffer.Span);
            }
            return new TransferReceipt
            {
                FileIncarnation = _incarnation,
                RequestId = (ulong)callIndex,
                RequestGeneration = 1,
                Attempted = new ByteRange(offset, offset + (ulong)buffer.Length),
                Status = avail == buffer.Length ? TransferStatus.Complete : TransferStatus.EndOfFile,
                BackendReportedCount = (ulong)avail,
                ProvenPrefixBytes = (ulong)avail,
            };
        }

        public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default) =>
            throw new NotSupportedException();

        public FileOperationResult Flush() => throw new NotSupportedException();

        public FileOperationResult SetExtent(ulong extent) => throw new NotSupportedException();

        public void Dispose()
        {
        }
    }

    public enum MidReadFaultKind
    {
        None,
        ExternalReplacementIdentity,
        ExternalReplacementIncarnation,
        ShortRead,
        Cancelled,
    }

    [Fact]
    public void SalvageFile_exceeding_3GiB_extent_returns_CapacityExceeded_without_allocating_or_reading()
    {
        const ulong ThreeGiB = 3UL * 1024UL * 1024UL * 1024UL;
        using var oversized = new SyntheticOversizedPositionedFile(ThreeGiB);

        ConservativeRepairResult result = ConservativeRepairer.SalvageFile(oversized, RepairPolicy.Default, D);

        Assert.Equal(RepairStatus.AccessOrTransportFailure, result.Manifest.Status);
        Assert.Equal(AccessFailureKind.CapacityExceeded, result.Manifest.AccessFailureKind);
        Assert.NotEqual(AccessFailureKind.IoFailure, result.Manifest.AccessFailureKind);
        Assert.Null(result.DestinationImage);
        Assert.Empty(result.Manifest.Entries);
        Assert.Equal(0, oversized.ReadCalls);
        Assert.Equal((long)ThreeGiB, result.Manifest.SourceLength);
    }

    [Fact]
    public void SalvageFile_respects_custom_policy_MaxSourceBytes_as_CapacityExceeded()
    {
        byte[] accdb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        using var file = new RecordingPositionedFile(accdb);

        var tightPolicy = RepairPolicy.Default with { MaxSourceBytes = 8192 };
        ConservativeRepairResult result = ConservativeRepairer.SalvageFile(file, tightPolicy, D);

        Assert.Equal(RepairStatus.AccessOrTransportFailure, result.Manifest.Status);
        Assert.Equal(AccessFailureKind.CapacityExceeded, result.Manifest.AccessFailureKind);
        Assert.Null(result.DestinationImage);
        Assert.Empty(file.Reads);
    }

    [Fact]
    public void SalvageFile_uses_bounded_chunk_and_page_reads_matching_in_memory_Salvage_parity()
    {
        byte[] accdb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        Assert.True(accdb.Length > 64 * 1024, "Expected ACCDB empty image > 64 KiB to prove bounded reads.");

        // Use a small bounded page cache (8 pages = 32 KiB < 42-page ACCDB) to exercise LRU eviction cleanly.
        var boundedPolicy = RepairPolicy.Default with { MaxCachedPages = 8 };
        using var recFile = new RecordingPositionedFile(accdb);

        ConservativeRepairResult fromFile = ConservativeRepairer.SalvageFile(recFile, boundedPolicy, D);
        ConservativeRepairResult fromMem = ConservativeRepairer.Salvage(accdb, boundedPolicy, D);

        Assert.Equal(RepairStatus.CleanNoRepairNeeded, fromFile.Manifest.Status);
        Assert.True(fromFile.Manifest.IsLossless);
        Assert.Equal(AccessFailureKind.None, fromFile.Manifest.AccessFailureKind);
        Assert.NotNull(fromFile.DestinationImage);
        Assert.Equal(fromMem.DestinationImage, fromFile.DestinationImage);
        Assert.Equal(fromMem.Manifest.SourceSha256, fromFile.Manifest.SourceSha256);

        // Every ReadAt call was bounded (<= 64 KiB streaming hash chunks or 4 KiB individual page reads).
        Assert.True(recFile.Reads.Count > 3);
        Assert.True(recFile.MaxSingleReadBytes <= 64 * 1024, $"Expected bounded reads <= 64 KiB, saw {recFile.MaxSingleReadBytes}.");
        Assert.Contains(recFile.Reads, r => r.Length == D.PageSize);
    }

    [Theory]
    [InlineData(MidReadFaultKind.ExternalReplacementIdentity, AccessFailureKind.ExternalReplacement)]
    [InlineData(MidReadFaultKind.ExternalReplacementIncarnation, AccessFailureKind.ExternalReplacement)]
    [InlineData(MidReadFaultKind.ShortRead, AccessFailureKind.InterruptedRead)]
    [InlineData(MidReadFaultKind.Cancelled, AccessFailureKind.InterruptedRead)]
    public void SalvageFile_detects_fault_occurring_during_page_on_demand_phase_after_streaming_hash_pass(
        MidReadFaultKind faultKind,
        AccessFailureKind expectedFailure)
    {
        byte[] accdb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        // 172,032 bytes = 3 streaming 64 KiB hash chunks (65536 + 65536 + 40960); read #5 happens during page-on-demand audit.
        using var recFile = new RecordingPositionedFile(accdb, faultAfterReadCount: 5, faultKind: faultKind);

        ConservativeRepairResult result = ConservativeRepairer.SalvageFile(recFile, RepairPolicy.Default with { MaxCachedPages = 8 }, D);

        Assert.Equal(RepairStatus.AccessOrTransportFailure, result.Manifest.Status);
        Assert.Equal(expectedFailure, result.Manifest.AccessFailureKind);
        Assert.Null(result.DestinationImage);
        Assert.Empty(result.Manifest.Entries);
    }

    [Fact]
    public void SalvageFile_exceeding_32bit_page_ceiling_even_with_huge_policy_MaxSourceBytes_returns_CapacityExceeded()
    {
        // (uint.MaxValue + 1) * 4096 = 16 TiB + 4 KiB would silently wrap uint pageCount if unchecked (Gate 4 finding #2).
        const ulong Over32BitPages = ((ulong)uint.MaxValue + 2UL) * 4096UL;
        using var huge = new SyntheticOversizedPositionedFile(Over32BitPages);
        var hugePolicy = RepairPolicy.Default with { MaxSourceBytes = long.MaxValue };

        ConservativeRepairResult result = ConservativeRepairer.SalvageFile(huge, hugePolicy, D);

        Assert.Equal(RepairStatus.AccessOrTransportFailure, result.Manifest.Status);
        Assert.Equal(AccessFailureKind.CapacityExceeded, result.Manifest.AccessFailureKind);
        Assert.Null(result.DestinationImage);
        Assert.Equal(0, huge.ReadCalls);
    }

    [Fact]
    public void Salvage_in_memory_enforces_MaxSourceBytes_policy_parity_with_SalvageFile()
    {
        byte[] accdb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        var tightPolicy = RepairPolicy.Default with { MaxSourceBytes = 8192 };

        ConservativeRepairResult result = ConservativeRepairer.Salvage(accdb, tightPolicy, D);

        Assert.Equal(RepairStatus.AccessOrTransportFailure, result.Manifest.Status);
        Assert.Equal(AccessFailureKind.CapacityExceeded, result.Manifest.AccessFailureKind);
        Assert.Null(result.DestinationImage);
        Assert.Empty(result.Manifest.Entries);
    }

    [Fact]
    public void SalvageFile_propagates_fault_occurring_during_post_audit_CompactFromSource_phase()
    {
        byte[] accdb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        var boundedPolicy = RepairPolicy.Default with { MaxCachedPages = 8 };

        // First measure total reads on a clean bounded run so we can inject a fault on the final read
        // (guaranteed to occur inside DatabaseCompactor.CompactFromSource -> PageCache -> BoundedPositionedRepairPageSource.Load).
        using var baseline = new RecordingPositionedFile(accdb);
        ConservativeRepairResult ok = ConservativeRepairer.SalvageFile(baseline, boundedPolicy, D);
        Assert.Equal(RepairStatus.CleanNoRepairNeeded, ok.Manifest.Status);
        int compactPhaseRead = baseline.Reads.Count;
        Assert.True(compactPhaseRead > 10);

        using var faultingInCompact = new RecordingPositionedFile(
            accdb,
            faultAfterReadCount: compactPhaseRead,
            faultKind: MidReadFaultKind.ShortRead);

        ConservativeRepairResult failed = ConservativeRepairer.SalvageFile(faultingInCompact, boundedPolicy, D);

        Assert.Equal(RepairStatus.AccessOrTransportFailure, failed.Manifest.Status);
        Assert.Equal(AccessFailureKind.InterruptedRead, failed.Manifest.AccessFailureKind);
        Assert.Null(failed.DestinationImage);
        Assert.Empty(failed.Manifest.Entries);
    }

    [Fact]
    public void AttachmentBlobCodec_EncodeBytes_and_EncodeFromStream_roundtrip_and_enforce_64MiB_cap_on_non_seekable_streams()
    {
        byte[] payload = Encoding.UTF8.GetBytes("Portable attachment roundtrip payload.");

        byte[] fromBytes = AttachmentBlobCodec.EncodeBytes(payload, "note.txt", "txt");
        using var seekable = new MemoryStream(payload);
        byte[] fromSeekable = AttachmentBlobCodec.EncodeFromStream(seekable, "note.txt", "txt");
        using var nonSeekable = new NonSeekableMemoryStream(payload);
        byte[] fromNonSeekable = AttachmentBlobCodec.EncodeFromStream(nonSeekable, "note.txt", "txt");

        Assert.Equal(fromBytes, fromSeekable);
        Assert.Equal(fromBytes, fromNonSeekable);
        Assert.True(AttachmentBlobCodec.TryExtractRawPayload(fromBytes, out byte[]? extracted, out string? fail), fail);
        Assert.Equal(payload, extracted);

        // Non-seekable stream exceeding MaxDecompressedBytes (64 MiB) fails closed with NotModelled.AttachmentBlobTooLarge.
        int headerLen = 12 + (("txt".Length + 1) * 2);
        int overByOne = (AttachmentBlobCodec.MaxDecompressedBytes - headerLen) + 1;
        using var oversizedStream = new ZeroGeneratingNonSeekableStream(overByOne);
        AttachmentBlobCorruptionException ex = Assert.Throws<AttachmentBlobCorruptionException>(
            () => AttachmentBlobCodec.EncodeFromStream(oversizedStream, "huge.txt", "txt"));
        Assert.Contains("NotModelled.AttachmentBlobTooLarge", ex.Message);
    }

    private sealed class NonSeekableMemoryStream(byte[] data) : Stream
    {
        private int _pos;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = Math.Min(count, data.Length - _pos);
            if (n > 0)
            {
                Array.Copy(data, _pos, buffer, offset, n);
                _pos += n;
            }
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ZeroGeneratingNonSeekableStream(long totalBytes) : Stream
    {
        private long _remaining = totalBytes;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_remaining <= 0) return 0;
            int n = (int)Math.Min(count, _remaining);
            Array.Clear(buffer, offset, n);
            _remaining -= n;
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
