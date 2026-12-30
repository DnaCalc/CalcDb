using BenchmarkDotNet.Attributes;
using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;

namespace CalcDb.Benchmarks.Workloads;

/// <summary>
/// Large-File Mode storage &amp; allocator benchmarks (v1.3.1-master-plan §4.1): exercises CalcDb's 64-bit
/// <see cref="FilePageSource"/>, <see cref="PageCache"/>, and <see cref="PageAllocator"/> past the 2 GiB
/// (<c>524,287</c>-page) ACE ceiling using a sparse virtual <see cref="IPositionedFile"/> (zero 2 GiB disk footprint).
/// </summary>
public class LargeFileModeBenchmarks
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly DateTime FixedTimestamp = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private const ulong HighPageBase = 1_048_576UL; // 4 GiB offset (well past int.MaxValue)

    private SparseVirtualFile? _sparseReadFile;
    private PageCache? _readCache;
    private byte[][]? _basePages;

    [Params(64, 256)]
    public int PageBatch { get; set; }

    [GlobalSetup]
    public void GlobalSetup()
    {
        _basePages = NewDatabaseSynthesizer.SynthesizePages(
            NewDatabaseRequest.AccdbGeneral(FixedTimestamp) with { LargeFileMode = true }, D);
        if (!DatabaseHeader.TrySetLargeFileSeal(_basePages[0], D, out _))
        {
            throw new InvalidOperationException("Failed to seal LargeFileMode test header.");
        }

        // Set up Page 1 with 17 full blocks (0..16) where Block 16 has bits 0..510 allocated and bit 511 free.
        uint[] ptrs17 = new uint[17];
        for (int b = 0; b < 16; b++)
        {
            ptrs17[b] = (uint)(45 + b);
        }
        ptrs17[16] = 523_776u;

        DataPages.Initialize(_basePages[1], owner: 1, D);
        _ = DataPages.TryAppendRow(_basePages[1], MapDeclaration.EncodeReference(ptrs17, D), D, out _, out _);
        _ = DataPages.TryAppendRow(_basePages[1], MapDeclaration.EncodeInline(0, [], D), D, out _, out _);

        _sparseReadFile = new SparseVirtualFile(_basePages, virtualExtentPages: HighPageBase + 1024UL, D.PageSize);
        for (ulong p = 0; p < 512; p++)
        {
            byte[] page = new byte[D.PageSize];
            page[0] = (byte)(p & 0xFF);
            page[4095] = (byte)((p * 17) & 0xFF);
            _sparseReadFile.SetPage(HighPageBase + p, page);
        }

        var source = new FilePageSource(
            _sparseReadFile,
            (uint)D.PageSize,
            LargeFileMode.LargeFileMaxPageNumber,
            LargeFileMode.LargeFileMaxExtentBytes);
        _readCache = new PageCache(source, _sparseReadFile.Incarnation, D.PageSize, 512);
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        _readCache?.Close();
        _readCache = null;
        _sparseReadFile?.Dispose();
        _sparseReadFile = null;
    }

    [Benchmark]
    public long AllocatePagesPast2GiB()
    {
        using var sparse = new SparseVirtualFile(_basePages!, virtualExtentPages: 524_287UL, D.PageSize);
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
        var cache = new PageCache(source, sparse.Incarnation, D.PageSize, 256);
        try
        {
            var alloc = new PageAllocator(cache, D, extentPages: 524_287UL);
            var edits = new List<PageEdit>();
            long sum = 0;
            for (int i = 0; i < PageBatch; i++)
            {
                edits.Clear();
                if (!alloc.TryAllocate(seen: null, edits, out uint page, out string? fail))
                {
                    throw new InvalidOperationException($"LargeFileMode allocation failed at step {i}: {fail}");
                }
                sum += page;
            }
            return sum;
        }
        finally
        {
            cache.Close();
        }
    }

    [Benchmark]
    public long SequentialScanHighPages64BitOffset()
    {
        PageCache cache = _readCache!;
        long sum = 0;
        for (int i = 0; i < PageBatch; i++)
        {
            ulong pg = HighPageBase + (ulong)(i % 512);
            using PinLeaseResult res = cache.PinLease(pg);
            if (!res.Succeeded)
            {
                throw new InvalidOperationException($"PinLease failed on high page {pg}: {res.Failure}");
            }
            ReadOnlySpan<byte> bytes = res.Bytes;
            sum += bytes[0] + bytes[4095];
        }
        return sum;
    }

    private sealed class SparseVirtualFile : IPositionedFile
    {
        private readonly Dictionary<ulong, byte[]> _pages = [];
        private readonly int _pageSize;
        private ulong _extent;
        private ulong _requestSeq;

        public SparseVirtualFile(byte[][] initialPages, ulong virtualExtentPages, int pageSize)
        {
            _pageSize = pageSize;
            for (int i = 0; i < initialPages.Length; i++)
            {
                _pages[(ulong)i] = initialPages[i].ToArray();
            }
            _extent = Math.Max((ulong)initialPages.Length, virtualExtentPages) * (ulong)pageSize;
        }

        public ulong Incarnation => 1;
        public FileIdentity Identity { get; } = new("VOL-BENCH", "FILE-SPARSE-LFM", "VirtualSparse");

        public void SetPage(ulong pageNumber, byte[] bytes)
        {
            _pages[pageNumber] = bytes.ToArray();
            ulong needed = (pageNumber + 1UL) * (ulong)_pageSize;
            if (needed > _extent) _extent = needed;
        }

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
            return new TransferReceipt
            {
                FileIncarnation = Incarnation,
                RequestId = reqId,
                RequestGeneration = 1,
                Attempted = new ByteRange(offset, end),
                Status = (ulong)copied == (ulong)buffer.Length ? TransferStatus.Complete : TransferStatus.EndOfFile,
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
            if (end > _extent) _extent = end;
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
}
