using System.Buffers;
using CalcDb.Format;
using CalcDb.Storage;

namespace CalcDb.Catalog;

/// <summary>
/// Bounded-memory positioned 64-bit page sink for <see cref="DatabaseCompactor.CompactFile"/>
/// (A-04 §6.4, <c>P1</c>, <c>O7</c>, <c>T-LARGE-09</c>, <c>T-LARGE-14</c>).
/// <para>
/// Replaces whole-file <c>List&lt;byte[]&gt;</c> image accumulation with a fixed-budget dirty write-back buffer
/// (default <c>16 MiB</c> = <c>4,096</c> pages) that flushes contiguous runs sequentially to an
/// <see cref="IPositionedFile"/> via 64-bit byte offsets (<c>(ulong)page * pageSize</c>), encoding pages
/// <c>1..N</c> through the target <see cref="IFormatPageCipher"/> on flush while leaving Page 0 plaintext.
/// 100% portable (zero direct OS filesystem calls; <c>RQ-PORT-01</c>).
/// </para>
/// </summary>
internal sealed class StreamingCompactSink : IDisposable
{
    public const int DefaultMaxBufferedPages = 4096; // 16 MiB at 4 KiB/page (A-04 §6.4 compaction budget)
    private const int MaxContiguousRunPages = 256;   // 1 MiB sequential WriteAt batches (O7)

    private readonly IPositionedFile _destination;
    private readonly int _pageSize;
    private readonly uint _maxPages;
    private readonly int _maxBufferedPages;
    private IFormatPageCipher? _cipher;

    private readonly Dictionary<uint, byte[]> _dirtyPages;
    private readonly Queue<uint> _insertionOrder;
    private uint _allocatedPageCount;
    private bool _disposed;

    public StreamingCompactSink(
        IPositionedFile destination,
        int pageSize,
        uint initialPageCount,
        uint maxPages,
        IFormatPageCipher? cipher = null,
        int maxBufferedPages = DefaultMaxBufferedPages)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 512);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBufferedPages, 64);

        _destination = destination;
        _pageSize = pageSize;
        _maxPages = maxPages;
        _cipher = cipher;
        _maxBufferedPages = maxBufferedPages;
        _dirtyPages = new Dictionary<uint, byte[]>(Math.Min(maxBufferedPages, 1024));
        _insertionOrder = new Queue<uint>(Math.Min(maxBufferedPages, 1024));
        _allocatedPageCount = initialPageCount;

        for (uint p = 0; p < initialPageCount; p++)
        {
            byte[] buf = new byte[pageSize];
            _dirtyPages[p] = buf;
            _insertionOrder.Enqueue(p);
            if (_dirtyPages.Count > _maxBufferedPages)
            {
                if (!TryFlushOldestBatch(Math.Max(1, _maxBufferedPages / 4), out string? evictFail))
                {
                    throw new IOException(evictFail ?? "Failed to flush initial low-band pages.");
                }
            }
        }
    }

    public uint PageCount => _allocatedPageCount;

    public int PageSize => _pageSize;

    public uint MaxPages => _maxPages;

    public void SetCipher(IFormatPageCipher? cipher)
    {
        _cipher = cipher;
    }

    /// <summary>Allocate the next sequential page number, failing cleanly if <see cref="MaxPages"/> would be exceeded.</summary>
    public bool TryAllocatePage(out uint pageNumber)
    {
        if (_allocatedPageCount >= _maxPages)
        {
            pageNumber = 0;
            return false;
        }
        pageNumber = _allocatedPageCount++;
        return true;
    }

    /// <summary>Write a full page into the bounded dirty buffer, flushing a sequential batch if full.</summary>
    public bool TryWritePage(uint pageNumber, ReadOnlySpan<byte> data, out string? failure)
    {
        failure = null;
        if (data.Length != _pageSize)
        {
            failure = $"Page write length {data.Length} does not match page size {_pageSize}.";
            return false;
        }
        if (pageNumber >= _allocatedPageCount)
        {
            failure = $"Page {pageNumber} has not been allocated (PageCount={_allocatedPageCount}).";
            return false;
        }

        if (_dirtyPages.TryGetValue(pageNumber, out byte[]? existing))
        {
            data.CopyTo(existing);
            return true;
        }

        if (_dirtyPages.Count >= _maxBufferedPages)
        {
            if (!TryFlushOldestBatch(Math.Max(64, _maxBufferedPages / 2), out failure))
            {
                return false;
            }
        }

        byte[] copy = new byte[_pageSize];
        data.CopyTo(copy);
        _dirtyPages[pageNumber] = copy;
        _insertionOrder.Enqueue(pageNumber);
        return true;
    }

    /// <summary>Read a previously allocated/written page (from the dirty buffer if resident, else from destination).</summary>
    public bool TryReadPage(uint pageNumber, Span<byte> destination, out string? failure)
    {
        failure = null;
        if (destination.Length != _pageSize)
        {
            failure = $"Page read length {destination.Length} does not match page size {_pageSize}.";
            return false;
        }
        if (pageNumber >= _allocatedPageCount)
        {
            failure = $"Page {pageNumber} is beyond allocated PageCount {_allocatedPageCount}.";
            return false;
        }
        if (_dirtyPages.TryGetValue(pageNumber, out byte[]? buffered))
        {
            buffered.CopyTo(destination);
            return true;
        }

        byte[] raw = ArrayPool<byte>.Shared.Rent(_pageSize);
        try
        {
            ulong offset = (ulong)pageNumber * (ulong)_pageSize;
            TransferReceipt r = _destination.ReadAt(offset, raw.AsMemory(0, _pageSize));
            if (r.Status != TransferStatus.Complete || r.ProvenPrefixBytes < (ulong)_pageSize)
            {
                failure = $"Reading destination page {pageNumber} failed (status={r.Status}, proven={r.ProvenPrefixBytes}/{_pageSize}, err={r.NativeError}).";
                return false;
            }
            if (pageNumber > 0 && _cipher is { } cipher && cipher.Transforms(pageNumber))
            {
                cipher.Decode(pageNumber, raw.AsSpan(0, _pageSize), destination);
            }
            else
            {
                raw.AsSpan(0, _pageSize).CopyTo(destination);
            }
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(raw, clearArray: true);
        }
    }

    /// <summary>Flush all buffered dirty pages in ascending sequential runs, set final extent, and flush OS buffers.</summary>
    public bool TryFlushAll(out string? failure)
    {
        if (!TryFlushPages([.. _dirtyPages.Keys], out failure))
        {
            return false;
        }
        _dirtyPages.Clear();
        _insertionOrder.Clear();

        ulong finalExtent = (ulong)_allocatedPageCount * (ulong)_pageSize;
        FileOperationResult extentRes = _destination.SetExtent(finalExtent);
        if (!extentRes.Succeeded)
        {
            failure = $"Setting compacted destination extent to {finalExtent} bytes failed ({extentRes.Operation}, err={extentRes.NativeError}).";
            return false;
        }
        FileOperationResult flushRes = _destination.Flush();
        if (!flushRes.Succeeded)
        {
            failure = $"Flushing compacted destination failed ({flushRes.Operation}, err={flushRes.NativeError}).";
            return false;
        }
        return true;
    }

    private bool TryFlushOldestBatch(int countToEvict, out string? failure)
    {
        var batch = new List<uint>(countToEvict);
        while (batch.Count < countToEvict && _insertionOrder.Count > 0)
        {
            uint pg = _insertionOrder.Dequeue();
            if (pg == 0)
            {
                // Keep Page 0 pinned in memory until final TryFlushAll so header sealing/encoding can finalize cleanly.
                _insertionOrder.Enqueue(0);
                if (_dirtyPages.Count <= 1)
                {
                    break;
                }
                continue;
            }
            if (_dirtyPages.ContainsKey(pg))
            {
                batch.Add(pg);
            }
        }
        if (batch.Count == 0)
        {
            failure = null;
            return true;
        }
        if (!TryFlushPages(batch, out failure))
        {
            return false;
        }
        foreach (uint pg in batch)
        {
            _dirtyPages.Remove(pg);
        }
        return true;
    }

    private bool TryFlushPages(List<uint> pagesToFlush, out string? failure)
    {
        failure = null;
        if (pagesToFlush.Count == 0)
        {
            return true;
        }
        pagesToFlush.Sort();

        byte[] runBuf = ArrayPool<byte>.Shared.Rent(MaxContiguousRunPages * _pageSize);
        try
        {
            int idx = 0;
            while (idx < pagesToFlush.Count)
            {
                uint runStart = pagesToFlush[idx];
                int runLen = 1;
                while (idx + runLen < pagesToFlush.Count
                    && runLen < MaxContiguousRunPages
                    && pagesToFlush[idx + runLen] == runStart + (uint)runLen)
                {
                    runLen++;
                }

                for (int i = 0; i < runLen; i++)
                {
                    uint pg = runStart + (uint)i;
                    byte[] plain = _dirtyPages[pg];
                    Span<byte> targetSlice = runBuf.AsSpan(i * _pageSize, _pageSize);
                    if (pg > 0 && _cipher is { } cipher && cipher.Transforms(pg))
                    {
                        cipher.Encode(pg, plain, targetSlice);
                    }
                    else
                    {
                        plain.CopyTo(targetSlice);
                    }
                }

                ulong byteOffset = (ulong)runStart * (ulong)_pageSize;
                int byteLen = runLen * _pageSize;
                TransferReceipt w = _destination.WriteAt(byteOffset, runBuf.AsMemory(0, byteLen));
                if (w.Status != TransferStatus.Complete || w.ProvenPrefixBytes != (ulong)byteLen)
                {
                    failure = $"Writing compacted pages {runStart}..{runStart + (uint)runLen - 1} failed (status={w.Status}, proven={w.ProvenPrefixBytes}/{byteLen}, err={w.NativeError}).";
                    return false;
                }
                idx += runLen;
            }
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(runBuf, clearArray: true);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        foreach (byte[] page in _dirtyPages.Values)
        {
            Array.Clear(page);
        }
        _dirtyPages.Clear();
        _insertionOrder.Clear();
    }
}
