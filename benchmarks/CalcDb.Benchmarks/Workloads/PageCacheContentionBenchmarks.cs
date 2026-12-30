using BenchmarkDotNet.Attributes;
using CalcDb.Storage;

namespace CalcDb.Benchmarks.Workloads;

/// <summary>
/// <see cref="PageCache"/> hot-path and lock-contention benchmarks (v1.3.1-master-plan §4.1, Perf-3):
/// measures single-thread <see cref="PageCache.PinLease(ulong, AdmissionClass, CancellationToken)"/> throughput,
/// multi-threaded reader contention over <c>PageCache._latch</c>, and concurrent <see cref="ReadView"/> snapshot
/// retention under page publication.
/// </summary>
public class PageCacheContentionBenchmarks
{
    private const int PageSize = 4096;
    private const int WorkingSetPages = 64;
    private static readonly LockerId WriterLocker = new(1);

    private MemoryPositionedFile? _file;
    private PageCache? _cache;

    [Params(1000, 10000)]
    public int ReadsPerIteration { get; set; }

    [GlobalSetup]
    public void GlobalSetup()
    {
        _file = new MemoryPositionedFile(WorkingSetPages, PageSize);
        var source = new FilePageSource(_file, PageSize, maximumPageNumber: 4096, maximumFileExtent: 4096UL * PageSize);
        _cache = new PageCache(source, _file.Incarnation, PageSize, frameCount: 256);

        // Warm all working-set pages into the cache.
        for (ulong p = 0; p < WorkingSetPages; p++)
        {
            using PinLeaseResult res = _cache.PinLease(p);
            if (!res.Succeeded)
            {
                throw new InvalidOperationException($"Warmup PinLease failed on page {p}: {res.Failure}");
            }
        }
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        _cache?.Close();
        _cache = null;
        _file?.Dispose();
        _file = null;
    }

    [Benchmark]
    public long SingleThreadHotPinLease()
    {
        PageCache cache = _cache!;
        long sum = 0;
        for (int i = 0; i < ReadsPerIteration; i++)
        {
            ulong pg = (ulong)(i & (WorkingSetPages - 1));
            using PinLeaseResult res = cache.PinLease(pg);
            if (!res.Succeeded)
            {
                throw new InvalidOperationException($"PinLease failed on page {pg}: {res.Failure}");
            }
            sum += res.Bytes[0];
        }
        return sum;
    }

    [Benchmark]
    public long MultiThreadConcurrentReaders()
    {
        PageCache cache = _cache!;
        int threads = 4;
        int perThread = Math.Max(1, ReadsPerIteration / threads);
        long total = 0;
        Parallel.For(0, threads, t =>
        {
            long local = 0;
            int offset = t * 17;
            for (int i = 0; i < perThread; i++)
            {
                ulong pg = (ulong)((i + offset) & (WorkingSetPages - 1));
                using PinLeaseResult res = cache.PinLease(pg);
                if (!res.Succeeded)
                {
                    throw new InvalidOperationException($"PinLease failed on page {pg}: {res.Failure}");
                }
                local += res.Bytes[0];
            }
            Interlocked.Add(ref total, local);
        });
        return total;
    }

    [Benchmark]
    public long ReadViewRetentionUnderWrites()
    {
        PageCache cache = _cache!;
        MemoryPositionedFile file = _file!;
        long sum = 0;
        int cycles = Math.Max(1, ReadsPerIteration / 100);
        for (int c = 0; c < cycles; c++)
        {
            using ReadView view = cache.RegisterView().View!;
            using PrivateOverlay overlay = cache.CreateOverlay(WriterLocker);
            ulong targetPage = (ulong)(c & (WorkingSetPages - 1));
            EditResult editRes = overlay.Edit(targetPage, new BytePatch(0, [(byte)((c + 1) & 0xFF)]));
            if (!editRes.Succeeded)
            {
                throw new InvalidOperationException($"Overlay Edit failed at cycle {c}: {editRes.Failure}");
            }
            PublicationOutcome pub = cache.Publish(overlay, file);
            if (!pub.Succeeded)
            {
                throw new InvalidOperationException($"Publish failed at cycle {c}: {pub.Failure}");
            }
            using PinLeaseResult oldRes = view.PinLease(targetPage);
            if (!oldRes.Succeeded)
            {
                throw new InvalidOperationException($"ReadView PinLease failed on page {targetPage}: {oldRes.Failure}");
            }
            sum += oldRes.Bytes[0];
        }
        return sum;
    }

    private sealed class MemoryPositionedFile : IPositionedFile
    {
        private readonly byte[] _data;
        private readonly object _gate = new();
        private long _requestSeq;

        public MemoryPositionedFile(int pageCount, int pageSize)
        {
            _data = new byte[pageCount * pageSize];
            for (int p = 0; p < pageCount; p++)
            {
                _data[p * pageSize] = (byte)(p + 1);
            }
        }

        public ulong Incarnation => 1;
        public FileIdentity Identity { get; } = new("VOL-BENCH", "FILE-CACHE-CONTENTION", "Memory");

        public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default)
        {
            ulong reqId = (ulong)Interlocked.Increment(ref _requestSeq);
            ulong end = offset + (ulong)buffer.Length;
            lock (_gate)
            {
                int count = (int)Math.Min((ulong)buffer.Length, (ulong)_data.Length - Math.Min(offset, (ulong)_data.Length));
                if (count > 0)
                {
                    _data.AsSpan((int)offset, count).CopyTo(buffer.Span);
                }
                return new TransferReceipt
                {
                    FileIncarnation = Incarnation,
                    RequestId = reqId,
                    RequestGeneration = 1,
                    Attempted = new ByteRange(offset, end),
                    Status = count == buffer.Length ? TransferStatus.Complete : TransferStatus.EndOfFile,
                    BackendReportedCount = (ulong)count,
                    ProvenPrefixBytes = (ulong)count,
                };
            }
        }

        public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default)
        {
            ulong reqId = (ulong)Interlocked.Increment(ref _requestSeq);
            ulong end = offset + (ulong)buffer.Length;
            lock (_gate)
            {
                buffer.Span.CopyTo(_data.AsSpan((int)offset, buffer.Length));
                return new TransferReceipt
                {
                    FileIncarnation = Incarnation,
                    RequestId = reqId,
                    RequestGeneration = 1,
                    Attempted = new ByteRange(offset, end),
                    Status = TransferStatus.Complete,
                    BackendReportedCount = (ulong)buffer.Length,
                    ProvenPrefixBytes = (ulong)buffer.Length,
                };
            }
        }

        public FileOperationResult Flush() => new(true, null, "Flush");
        public ulong GetExtent() => (ulong)_data.Length;
        public FileOperationResult SetExtent(ulong extent) => new(true, null, "SetExtent");
        public void Dispose() { }
    }
}
