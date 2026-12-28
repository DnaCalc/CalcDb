using System.Security.Cryptography;
using CalcDb.Storage;

namespace CalcDb.Catalog.Repair;

/// <summary>
/// Internal page-oriented read-only source abstraction shared by <see cref="DamageClassifier"/> and
/// <see cref="ConservativeRepairer"/> so both in-memory snapshots (<see cref="ReadOnlyMemory{T}"/>) and bounded
/// streaming <see cref="IPositionedFile"/> salvage read pages on demand without whole-file buffer pre-allocation
/// (W-L4/bounded-repair, M-03, II-14 §25, T-PLAT-50).
/// </summary>
internal interface IRepairPageSource : IPageSource
{
    long SourceLength { get; }

    string SourceSha256 { get; }

    IPositionedFile AsPositionedFile { get; }

    ReadOnlyMemory<byte> GetPage(uint pageNumber);
}

/// <summary>
/// Internal transport exception thrown by <see cref="BoundedPositionedRepairPageSource"/> when a mid-audit or
/// mid-compact positioned read encounters a non-corruption access, replacement, cancellation, or transport failure.
/// Caught by <see cref="ConservativeRepairer.SalvageFile"/> and mapped to <see cref="RepairStatus.AccessOrTransportFailure"/>.
/// </summary>
internal sealed class RepairTransportException(AccessFailureKind kind, string message) : Exception(message)
{
    public AccessFailureKind Kind { get; } = kind;
}

/// <summary>
/// Zero-copy <see cref="IRepairPageSource"/> over an immutable <see cref="ReadOnlyMemory{T}"/> image.
/// </summary>
internal sealed class MemoryRepairPageSource : IRepairPageSource, IPositionedFile
{
    private readonly ReadOnlyMemory<byte> _image;
    private readonly int _pageSize;
    private string? _sha256;

    public MemoryRepairPageSource(ReadOnlyMemory<byte> image, int pageSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 512);
        _image = image;
        _pageSize = pageSize;
    }

    public long SourceLength => _image.Length;

    public string SourceSha256 => _sha256 ??= Convert.ToHexStringLower(SHA256.HashData(_image.Span));

    public IPositionedFile AsPositionedFile => this;

    public ulong Incarnation => 1;

    public FileIdentity Identity { get; } = new("memory", "repair-snapshot", "memory");

    public ReadOnlyMemory<byte> GetPage(uint pageNumber) =>
        _image.Slice(checked((int)((long)pageNumber * _pageSize)), _pageSize);

    public PageLoad Load(ImageId image, Memory<byte> frame, CancellationToken unwanted)
    {
        if (unwanted.IsCancellationRequested)
        {
            return new PageLoad(false, "Cancelled.");
        }
        ulong extentPages = (ulong)_image.Length / (ulong)_pageSize;
        if (frame.Length != _pageSize || image.Page.PageNumber >= extentPages)
        {
            return new PageLoad(false, $"Page {image.Page.PageNumber} out of bounds for length {_image.Length}.");
        }
        int offset = checked((int)(image.Page.PageNumber * (ulong)_pageSize));
        _image.Slice(offset, _pageSize).CopyTo(frame);
        return new PageLoad(true, null);
    }

    public bool TryGetExtentPages(out ulong pageCount)
    {
        pageCount = (ulong)_image.Length / (ulong)_pageSize;
        return true;
    }

    public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default)
    {
        ByteRange attempted = new(offset, checked(offset + (ulong)buffer.Length));
        if (cancellation.IsCancellationRequested)
        {
            return new TransferReceipt
            {
                FileIncarnation = Incarnation,
                RequestId = 1,
                RequestGeneration = 1,
                Attempted = attempted,
                Status = TransferStatus.Cancelled,
                ProvenPrefixBytes = 0,
            };
        }
        int avail = offset >= (ulong)_image.Length
            ? 0
            : (int)Math.Min((ulong)buffer.Length, (ulong)_image.Length - offset);
        if (avail > 0)
        {
            _image.Slice(checked((int)offset), avail).CopyTo(buffer[..avail]);
        }
        return new TransferReceipt
        {
            FileIncarnation = Incarnation,
            RequestId = 1,
            RequestGeneration = 1,
            Attempted = attempted,
            Status = avail == buffer.Length ? TransferStatus.Complete : TransferStatus.EndOfFile,
            BackendReportedCount = (ulong)avail,
            ProvenPrefixBytes = (ulong)avail,
        };
    }

    public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default) =>
        throw new NotSupportedException("Repair source is strictly read-only.");

    public FileOperationResult Flush() => throw new NotSupportedException("Repair source is strictly read-only.");

    public ulong GetExtent() => (ulong)_image.Length;

    public FileOperationResult SetExtent(ulong extent) => throw new NotSupportedException("Repair source is strictly read-only.");

    public void Dispose()
    {
    }
}

/// <summary>
/// Bounded LRU page-reading <see cref="IRepairPageSource"/> over an <see cref="IPositionedFile"/> (W-L4/bounded-repair,
/// M-03, T-PLAT-50). Never allocates a whole-file <c>byte[]</c> buffer: computes SHA-256 via a single 64 KiB streaming
/// buffer and serves pages on demand through a fixed-capacity LRU cache of immutable page arrays while enforcing
/// incarnation, identity, extent, short-read, cancellation, and native-error verification on every read.
/// </summary>
internal sealed class BoundedPositionedRepairPageSource : IRepairPageSource
{
    private const int ReadChunkBytes = 64 * 1024;

    private readonly IPositionedFile _file;
    private readonly int _pageSize;
    private readonly int _maxCachedPages;
    private readonly FileIdentity _initialIdentity;
    private readonly ulong _initialIncarnation;
    private readonly ulong _initialExtent;
    private readonly Func<int?, AccessFailureKind> _mapNativeError;
    private readonly Func<IOException, AccessFailureKind> _mapIoException;

    // Bounded LRU of immutable byte[] pages: evicted arrays are dropped from the dictionary without overwriting in
    // place, so any ReadOnlyMemory<byte>/ReadOnlySpan<byte> returned earlier remains memory-safe while resident cache
    // occupancy never exceeds _maxCachedPages.
    private readonly Dictionary<uint, LinkedListNode<(uint Page, byte[] Data)>> _cache;
    private readonly LinkedList<(uint Page, byte[] Data)> _lru = new();

    private BoundedPositionedRepairPageSource(
        IPositionedFile file,
        int pageSize,
        int maxCachedPages,
        FileIdentity initialIdentity,
        ulong initialIncarnation,
        ulong initialExtent,
        string sourceSha256,
        Func<int?, AccessFailureKind> mapNativeError,
        Func<IOException, AccessFailureKind> mapIoException)
    {
        _file = file;
        _pageSize = pageSize;
        _maxCachedPages = maxCachedPages;
        _initialIdentity = initialIdentity;
        _initialIncarnation = initialIncarnation;
        _initialExtent = initialExtent;
        SourceSha256 = sourceSha256;
        _mapNativeError = mapNativeError;
        _mapIoException = mapIoException;
        _cache = new Dictionary<uint, LinkedListNode<(uint Page, byte[] Data)>>(Math.Min(maxCachedPages, 256));
    }

    public long SourceLength => checked((long)_initialExtent);

    public string SourceSha256 { get; }

    public IPositionedFile AsPositionedFile => _file;

    public FileIdentity Identity => _initialIdentity;

    public static BoundedPositionedRepairPageSource OpenAndVerifyHash(
        IPositionedFile file,
        int pageSize,
        int maxCachedPages,
        FileIdentity initialIdentity,
        ulong initialIncarnation,
        ulong initialExtent,
        Func<int?, AccessFailureKind> mapNativeError,
        Func<IOException, AccessFailureKind> mapIoException,
        bool computeSha256 = true)
    {
        string sha256 = string.Empty;
        if (computeSha256)
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            if (initialExtent > 0)
            {
                int scratchSize = (int)Math.Min((ulong)ReadChunkBytes, initialExtent);
                byte[] scratch = new byte[scratchSize];
                ulong offset = 0;
                while (offset < initialExtent)
                {
                    int toRead = (int)Math.Min((ulong)scratch.Length, initialExtent - offset);
                    ReadExactVerified(
                        file,
                        offset,
                        scratch.AsMemory(0, toRead),
                        initialIdentity,
                        initialIncarnation,
                        initialExtent,
                        mapNativeError,
                        mapIoException);
                    hasher.AppendData(scratch, 0, toRead);
                    offset += (ulong)toRead;
                }
            }
            sha256 = Convert.ToHexStringLower(hasher.GetHashAndReset());
        }

        // Verify identity, incarnation, and extent immediately after the streaming hash pass (or initial open).
        VerifyUnchanged(file, initialIdentity, initialIncarnation, initialExtent);

        return new BoundedPositionedRepairPageSource(
            file,
            pageSize,
            maxCachedPages,
            initialIdentity,
            initialIncarnation,
            initialExtent,
            sha256,
            mapNativeError,
            mapIoException);
    }

    public void VerifyFinalConsistency() =>
        VerifyUnchanged(_file, _initialIdentity, _initialIncarnation, _initialExtent);

    public ReadOnlyMemory<byte> GetPage(uint pageNumber)
    {
        if (_cache.TryGetValue(pageNumber, out LinkedListNode<(uint Page, byte[] Data)>? existing))
        {
            _lru.Remove(existing);
            _lru.AddFirst(existing);
            return existing.Value.Data;
        }

        ulong offset = (ulong)pageNumber * (ulong)_pageSize;
        if (offset + (ulong)_pageSize > _initialExtent)
        {
            throw new RepairTransportException(
                AccessFailureKind.IoFailure,
                $"Page {pageNumber} (offset 0x{offset:X}) exceeds verified extent {_initialExtent}.");
        }

        byte[] pageBytes = new byte[_pageSize];
        ReadExactVerified(
            _file,
            offset,
            pageBytes,
            _initialIdentity,
            _initialIncarnation,
            _initialExtent,
            _mapNativeError,
            _mapIoException);

        if (_cache.Count >= _maxCachedPages && _lru.Last is { } tail)
        {
            _lru.RemoveLast();
            _cache.Remove(tail.Value.Page);
        }

        var node = new LinkedListNode<(uint Page, byte[] Data)>((pageNumber, pageBytes));
        _lru.AddFirst(node);
        _cache[pageNumber] = node;
        return pageBytes;
    }

    public PageLoad Load(ImageId image, Memory<byte> frame, CancellationToken unwanted)
    {
        if (unwanted.IsCancellationRequested)
        {
            throw new RepairTransportException(AccessFailureKind.InterruptedRead, "Read cancelled during salvage destination build.");
        }
        if (image.Page.FileIncarnation != _initialIncarnation)
        {
            throw new RepairTransportException(
                AccessFailureKind.ExternalReplacement,
                $"Requested incarnation {image.Page.FileIncarnation} does not match initial incarnation {_initialIncarnation}.");
        }
        ulong extentPages = _initialExtent / (ulong)_pageSize;
        if (frame.Length != _pageSize || image.Page.PageNumber >= extentPages || image.Page.PageNumber > uint.MaxValue)
        {
            return new PageLoad(false, $"Page {image.Page.PageNumber} out of bounds for extent {_initialExtent}.");
        }
        ReadOnlyMemory<byte> page = GetPage((uint)image.Page.PageNumber);
        page.CopyTo(frame);
        return new PageLoad(true, null);
    }

    public bool TryGetExtentPages(out ulong pageCount)
    {
        pageCount = _initialExtent / (ulong)_pageSize;
        return true;
    }

    private static void VerifyUnchanged(
        IPositionedFile file,
        FileIdentity initialIdentity,
        ulong initialIncarnation,
        ulong initialExtent)
    {
        FileIdentity afterIdentity = file.Identity;
        ulong afterIncarnation = file.Incarnation;
        ulong afterExtent = file.GetExtent();
        if (!Equals(afterIdentity, initialIdentity) || afterIncarnation != initialIncarnation || afterExtent != initialExtent)
        {
            throw new RepairTransportException(
                AccessFailureKind.ExternalReplacement,
                $"Source identity or extent changed during read (extent {initialExtent} -> {afterExtent}, incarnation {initialIncarnation} -> {afterIncarnation}).");
        }
    }

    private static void ReadExactVerified(
        IPositionedFile file,
        ulong offset,
        Memory<byte> destination,
        FileIdentity initialIdentity,
        ulong initialIncarnation,
        ulong initialExtent,
        Func<int?, AccessFailureKind> mapNativeError,
        Func<IOException, AccessFailureKind> mapIoException)
    {
        TransferReceipt receipt;
        try
        {
            receipt = file.ReadAt(offset, destination);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new RepairTransportException(AccessFailureKind.AccessDenied, ex.Message);
        }
        catch (OperationCanceledException ex)
        {
            throw new RepairTransportException(AccessFailureKind.InterruptedRead, ex.Message);
        }
        catch (IOException ex)
        {
            throw new RepairTransportException(mapIoException(ex), ex.Message);
        }

        if (receipt.FileIncarnation != initialIncarnation)
        {
            throw new RepairTransportException(
                AccessFailureKind.ExternalReplacement,
                $"File incarnation changed mid-read from {initialIncarnation} to {receipt.FileIncarnation}.");
        }

        switch (receipt.Status)
        {
            case TransferStatus.Complete:
                if (receipt.ProvenPrefixBytes < (ulong)destination.Length)
                {
                    throw new RepairTransportException(
                        AccessFailureKind.InterruptedRead,
                        $"Interrupted short read at offset 0x{offset:X}: proven {receipt.ProvenPrefixBytes} of {destination.Length} bytes.");
                }
                return;

            case TransferStatus.Cancelled:
                throw new RepairTransportException(
                    AccessFailureKind.InterruptedRead,
                    $"Read cancelled at offset 0x{offset:X}.");

            case TransferStatus.EndOfFile:
                {
                    ulong currentExtent = file.GetExtent();
                    FileIdentity currentIdentity = file.Identity;
                    if (currentExtent != initialExtent || !Equals(currentIdentity, initialIdentity))
                    {
                        throw new RepairTransportException(
                            AccessFailureKind.ExternalReplacement,
                            $"Source replaced or truncated mid-read (extent {initialExtent} -> {currentExtent}).");
                    }
                    throw new RepairTransportException(
                        AccessFailureKind.InterruptedRead,
                        $"Unexpected EndOfFile at offset 0x{offset:X} before declared extent {initialExtent} (proven {receipt.ProvenPrefixBytes} bytes).");
                }

            case TransferStatus.Failed:
            default:
                AccessFailureKind mapped = mapNativeError(receipt.NativeError);
                throw new RepairTransportException(
                    mapped,
                    $"Positioned read failed at offset 0x{offset:X} (status={receipt.Status}, nativeError={receipt.NativeError?.ToString() ?? "none"}).");
        }
    }
}
