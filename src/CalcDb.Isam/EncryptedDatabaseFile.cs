using System.Buffers;
using CalcDb.Format;
using CalcDb.Storage;

namespace CalcDb.Isam;

/// <summary>
/// Wraps an underlying native/memory <see cref="IPositionedFile"/> and <see cref="IPageSource"/> with transparent
/// per-page (<c>pageNumber &gt; 0</c>) decoding on <see cref="Load"/> and encoding on <see cref="WriteAt"/> while
/// keeping page 0 unencrypted (<c>II-14 §13</c>; <c>a68320f3ea.a1</c>).
/// </summary>
/// <remarks>
/// Because <see cref="PageCache"/> frames remain in plaintext when using <see cref="EncryptedDatabaseFile"/> as the
/// backing source/file, an open exclusive session's in-place <c>NewPassword</c> re-keying can re-encrypt pages 1..N
/// on the inner file and swap the active cipher without invalidating held <c>PageCache</c> cursors (<c>R-ENC-1 ENC-LIFE</c>).
/// </remarks>
public sealed class EncryptedDatabaseFile : IPositionedFile, IPageSource, IWriteBatchPositionedFile
{
    /// <summary>Maximum crypto I/O chunk size for aligned encrypted ReadAt/WriteAt (A-04 §6.3, P10, N10: 4 MiB).</summary>
    public const int MaxCryptoChunkBytes = 4 * 1024 * 1024;

    private readonly IPositionedFile _innerFile;
    private readonly IPageSource _innerSource;
    private readonly int _pageSize;
    private readonly Lock _cipherLock = new();
    private IFormatPageCipher _cipher;

    public EncryptedDatabaseFile(
        IPositionedFile innerFile,
        IPageSource innerSource,
        int pageSize,
        IFormatPageCipher? initialCipher = null)
    {
        _innerFile = innerFile ?? throw new ArgumentNullException(nameof(innerFile));
        _innerSource = innerSource ?? throw new ArgumentNullException(nameof(innerSource));
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 512);
        _pageSize = pageSize;
        _cipher = initialCipher ?? IdentityFormatPageCipher.Instance;
    }

    public ulong Incarnation => _innerFile.Incarnation;

    public FileIdentity Identity => _innerFile.Identity;

    public void BeginWriteBatch() => (_innerFile as IWriteBatchPositionedFile)?.BeginWriteBatch();

    public void EndWriteBatch() => (_innerFile as IWriteBatchPositionedFile)?.EndWriteBatch();

    public IPositionedFile InnerFile => _innerFile;

    public IFormatPageCipher ActiveCipher
    {
        get
        {
            lock (_cipherLock)
            {
                return _cipher;
            }
        }
    }

    /// <summary>Optional hook notified after <see cref="SwapCipher"/> installs a new cipher (e.g. arming ephemeral spill encryption).</summary>
    public Action<IFormatPageCipher>? OnCipherSwapped { get; set; }

    public void SwapCipher(IFormatPageCipher newCipher)
    {
        ArgumentNullException.ThrowIfNull(newCipher);
        lock (_cipherLock)
        {
            _cipher = newCipher;
        }
        OnCipherSwapped?.Invoke(newCipher);
    }

    public PageLoad Load(ImageId image, Memory<byte> frame, CancellationToken unwanted)
    {
        PageLoad loaded = _innerSource.Load(image, frame, unwanted);
        if (!loaded.Succeeded)
        {
            return loaded;
        }
        IFormatPageCipher cipher = ActiveCipher;
        if (!cipher.Transforms(image.Page.PageNumber))
        {
            return loaded;
        }
        byte[] rented = ArrayPool<byte>.Shared.Rent(_pageSize);
        try
        {
            Span<byte> stored = rented.AsSpan(0, _pageSize);
            frame.Span[.._pageSize].CopyTo(stored);
            cipher.Decode(image.Page.PageNumber, stored, frame.Span[.._pageSize]);
            return loaded;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Reads bytes from the underlying file and transparently decodes transformed pages (<c>pageNumber &gt;= 1</c>)
    /// through <see cref="ActiveCipher"/> symmetrically with <see cref="WriteAt"/> and <see cref="Load"/>
    /// (BUG-CRB-034, II-14 §13, R-ENC-1).
    /// </summary>
    public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default)
    {
        if (buffer.IsEmpty)
        {
            return _innerFile.ReadAt(offset, buffer, cancellation);
        }

        IFormatPageCipher cipher = ActiveCipher;
        ulong ps = (ulong)_pageSize;
        if (offset > ulong.MaxValue - (ulong)buffer.Length)
        {
            return _innerFile.ReadAt(offset, buffer, cancellation);
        }

        ulong endOffset = offset + (ulong)buffer.Length;
        ulong startPage = offset / ps;
        ulong endPage = (endOffset - 1UL) / ps;

        bool anyTransformed = false;
        for (ulong p = startPage; ; p++)
        {
            if (cipher.Transforms(p))
            {
                anyTransformed = true;
                break;
            }
            if (p == endPage)
            {
                break;
            }
        }
        if (!anyTransformed)
        {
            return _innerFile.ReadAt(offset, buffer, cancellation);
        }

        // Fast path: page-aligned start and page-aligned length, bounded to <= MaxCryptoChunkBytes (4 MiB; A-04 §6.3, P10).
        if ((offset % ps) == 0 && ((ulong)buffer.Length % ps) == 0)
        {
            int maxChunkBytes = Math.Max(_pageSize, (MaxCryptoChunkBytes / _pageSize) * _pageSize);
            int totalRead = 0;
            TransferReceipt? lastChunk = null;
            while (totalRead < buffer.Length)
            {
                int chunkLen = Math.Min(buffer.Length - totalRead, maxChunkBytes);
                ulong chunkOffset = offset + (ulong)totalRead;
                ulong chunkStartPage = chunkOffset / ps;
                Memory<byte> chunkMem = buffer.Slice(totalRead, chunkLen);
                TransferReceipt receipt = _innerFile.ReadAt(chunkOffset, chunkMem, cancellation);
                lastChunk = receipt;
                if (receipt.Status is TransferStatus.Failed or TransferStatus.Cancelled)
                {
                    if (receipt.ProvenPrefixBytes > 0)
                    {
                        int clearLen = (int)Math.Min(receipt.ProvenPrefixBytes, (ulong)chunkLen);
                        chunkMem.Span[..clearLen].Clear();
                    }
                    return receipt with
                    {
                        Attempted = new ByteRange(offset, endOffset),
                        BackendReportedCount = totalRead == 0 ? receipt.BackendReportedCount : null,
                        ProvenPrefixBytes = (ulong)totalRead,
                    };
                }
                if (receipt.ProvenPrefixBytes == 0)
                {
                    return receipt with
                    {
                        Attempted = new ByteRange(offset, endOffset),
                        BackendReportedCount = totalRead == 0 ? receipt.BackendReportedCount : null,
                        ProvenPrefixBytes = (ulong)totalRead,
                    };
                }

                ulong fullPages = receipt.ProvenPrefixBytes / ps;
                ulong trailingBytes = receipt.ProvenPrefixBytes % ps;
                if (trailingBytes != 0 && cipher.Transforms(chunkStartPage + fullPages))
                {
                    ulong provenChunk = checked(fullPages * ps);
                    chunkMem.Span.Slice((int)provenChunk, (int)trailingBytes).Clear();
                    DecodeAlignedPagesInPlace(chunkMem.Span[..(int)provenChunk], chunkStartPage, (int)fullPages, cipher);
                    return receipt with
                    {
                        Attempted = new ByteRange(offset, endOffset),
                        Status = TransferStatus.EndOfFile,
                        BackendReportedCount = totalRead == 0 ? receipt.BackendReportedCount : null,
                        ProvenPrefixBytes = (ulong)totalRead + provenChunk,
                    };
                }

                DecodeAlignedPagesInPlace(chunkMem.Span[..(int)(fullPages * ps)], chunkStartPage, (int)fullPages, cipher);
                totalRead += (int)receipt.ProvenPrefixBytes;
                if (receipt.ProvenPrefixBytes < (ulong)chunkLen || receipt.Status != TransferStatus.Complete)
                {
                    return receipt with
                    {
                        Attempted = new ByteRange(offset, endOffset),
                        BackendReportedCount = totalRead == (int)receipt.ProvenPrefixBytes ? receipt.BackendReportedCount : null,
                        ProvenPrefixBytes = (ulong)totalRead,
                    };
                }
            }
            return lastChunk! with
            {
                Attempted = new ByteRange(offset, endOffset),
                Status = TransferStatus.Complete,
                BackendReportedCount = buffer.Length <= maxChunkBytes ? lastChunk!.BackendReportedCount : null,
                ProvenPrefixBytes = (ulong)totalRead,
            };
        }

        // General path: stream page-by-page using a bounded 2 * _pageSize scratch rental so arbitrary partial offsets
        // and large spans cannot overflow alignedEnd or allocate oversized temporary buffers.
        byte[] storedBuf = ArrayPool<byte>.Shared.Rent(_pageSize);
        byte[] plainBuf = ArrayPool<byte>.Shared.Rent(_pageSize);
        try
        {
            int written = 0;
            int remaining = buffer.Length;
            TransferReceipt? lastReceipt = null;
            for (ulong p = startPage; remaining > 0; p++)
            {
                int sliceOffset = p == startPage ? (int)(offset % ps) : 0;
                int sliceLen = Math.Min(_pageSize - sliceOffset, remaining);
                ulong pageOffset = p * ps;

                if (!cipher.Transforms(p))
                {
                    TransferReceipt plainRead = _innerFile.ReadAt(pageOffset + (ulong)sliceOffset, buffer.Slice(written, sliceLen), cancellation);
                    lastReceipt = plainRead;
                    if (plainRead.Status is TransferStatus.Failed or TransferStatus.Cancelled)
                    {
                        if (written == 0)
                        {
                            buffer.Span[..(int)Math.Min(plainRead.ProvenPrefixBytes, (ulong)sliceLen)].Clear();
                        }
                        return plainRead with
                        {
                            Attempted = new ByteRange(offset, endOffset),
                            BackendReportedCount = null,
                            ProvenPrefixBytes = (ulong)written,
                        };
                    }
                    int got = (int)Math.Min(plainRead.ProvenPrefixBytes, (ulong)sliceLen);
                    written += got;
                    remaining -= got;
                    if (got < sliceLen || p == endPage)
                    {
                        break;
                    }
                    continue;
                }

                if (pageOffset > ulong.MaxValue - ps)
                {
                    // Full-page aligned read at the top 4 KiB of the 64-bit space would overflow pageOffset + ps.
                    if (written == 0)
                    {
                        return _innerFile.ReadAt(offset, buffer, cancellation);
                    }
                    break;
                }

                TransferReceipt pageRead = _innerFile.ReadAt(pageOffset, storedBuf.AsMemory(0, _pageSize), cancellation);
                lastReceipt = pageRead;
                if (pageRead.Status is TransferStatus.Failed or TransferStatus.Cancelled)
                {
                    return pageRead with
                    {
                        Attempted = new ByteRange(offset, endOffset),
                        BackendReportedCount = null,
                        ProvenPrefixBytes = (ulong)written,
                    };
                }
                if (pageRead.ProvenPrefixBytes < ps)
                {
                    // Missing or truncated encrypted page at EOF cannot be decoded.
                    break;
                }

                cipher.Decode(p, storedBuf.AsSpan(0, _pageSize), plainBuf.AsSpan(0, _pageSize));
                plainBuf.AsSpan(sliceOffset, sliceLen).CopyTo(buffer.Span.Slice(written, sliceLen));
                written += sliceLen;
                remaining -= sliceLen;
                if (p == endPage)
                {
                    break;
                }
            }

            TransferStatus finalStatus = written == buffer.Length ? TransferStatus.Complete : TransferStatus.EndOfFile;
            return lastReceipt! with
            {
                Attempted = new ByteRange(offset, endOffset),
                Status = finalStatus,
                BackendReportedCount = null,
                ProvenPrefixBytes = (ulong)written,
            };
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(storedBuf);
            ArrayPool<byte>.Shared.Return(plainBuf);
        }
    }

    public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default)
    {
        IFormatPageCipher cipher = ActiveCipher;
        ulong ps = (ulong)_pageSize;
        if (offset < ps)
        {
            if (offset + (ulong)buffer.Length <= ps)
            {
                return _innerFile.WriteAt(offset, buffer, cancellation);
            }
            if ((offset + (ulong)buffer.Length) % ps != 0)
            {
                throw new InvalidOperationException("Encrypted write spanning page 0 and page 1+ must be page-aligned.");
            }
        }
        else if ((offset % ps) != 0 || ((ulong)buffer.Length % ps) != 0)
        {
            if (cipher.Transforms(offset / ps))
            {
                throw new InvalidOperationException($"Encrypted write at offset {offset} length {buffer.Length} must be {_pageSize}-byte page aligned.");
            }
            return _innerFile.WriteAt(offset, buffer, cancellation);
        }

        int len = buffer.Length;
        int maxChunkPages = Math.Max(1, MaxCryptoChunkBytes / _pageSize);
        int maxChunkBytes = maxChunkPages * _pageSize;
        ulong endWriteOffset = offset + (ulong)len;

        if (offset < ps)
        {
            int p0Bytes = (int)(ps - offset);
            bool anyTransformed = false;
            int totalPages = (len - p0Bytes) / _pageSize;
            for (int p = 0; p < totalPages; p++)
            {
                if (cipher.Transforms((ulong)(1 + p)))
                {
                    anyTransformed = true;
                    break;
                }
            }
            if (!anyTransformed)
            {
                return _innerFile.WriteAt(offset, buffer, cancellation);
            }

            // A-04 §6.3 (N10, P10): bound encrypted WriteAt buffer rentals to <= MaxCryptoChunkBytes (4 MiB).
            int rentalBytes = Math.Min(len, p0Bytes + maxChunkBytes);
            byte[] encoded = ArrayPool<byte>.Shared.Rent(rentalBytes);
            try
            {
                int firstPages = Math.Min(totalPages, maxChunkPages);
                int firstChunkLen = p0Bytes + (firstPages * _pageSize);
                buffer.Span[..p0Bytes].CopyTo(encoded.AsSpan(0, p0Bytes));
                for (int p = 0; p < firstPages; p++)
                {
                    ulong pageNum = (ulong)(1 + p);
                    ReadOnlySpan<byte> src = buffer.Span.Slice(p0Bytes + (p * _pageSize), _pageSize);
                    Span<byte> dst = encoded.AsSpan(p0Bytes + (p * _pageSize), _pageSize);
                    if (cipher.Transforms(pageNum))
                    {
                        cipher.Encode(pageNum, src, dst);
                    }
                    else
                    {
                        src.CopyTo(dst);
                    }
                }
                TransferReceipt firstReceipt = _innerFile.WriteAt(offset, encoded.AsMemory(0, firstChunkLen), cancellation);
                if (firstReceipt.Status != TransferStatus.Complete || firstReceipt.ProvenPrefixBytes < (ulong)firstChunkLen || firstPages == totalPages)
                {
                    return firstPages == totalPages
                        ? firstReceipt
                        : firstReceipt with
                        {
                            Attempted = new ByteRange(offset, endWriteOffset),
                            BackendReportedCount = null,
                        };
                }

                ulong totalProven = firstReceipt.ProvenPrefixBytes;
                int pagesDone = firstPages;
                TransferReceipt lastReceipt = firstReceipt;
                while (pagesDone < totalPages)
                {
                    int batchPages = Math.Min(totalPages - pagesDone, maxChunkPages);
                    int batchBytes = batchPages * _pageSize;
                    int bufOffset = p0Bytes + (pagesDone * _pageSize);
                    for (int p = 0; p < batchPages; p++)
                    {
                        ulong pageNum = (ulong)(1 + pagesDone + p);
                        ReadOnlySpan<byte> src = buffer.Span.Slice(bufOffset + (p * _pageSize), _pageSize);
                        Span<byte> dst = encoded.AsSpan(p * _pageSize, _pageSize);
                        if (cipher.Transforms(pageNum))
                        {
                            cipher.Encode(pageNum, src, dst);
                        }
                        else
                        {
                            src.CopyTo(dst);
                        }
                    }
                    lastReceipt = _innerFile.WriteAt(offset + (ulong)bufOffset, encoded.AsMemory(0, batchBytes), cancellation);
                    totalProven += lastReceipt.ProvenPrefixBytes;
                    if (lastReceipt.Status != TransferStatus.Complete || lastReceipt.ProvenPrefixBytes < (ulong)batchBytes)
                    {
                        return lastReceipt with
                        {
                            Attempted = new ByteRange(offset, endWriteOffset),
                            BackendReportedCount = null,
                            ProvenPrefixBytes = totalProven,
                        };
                    }
                    pagesDone += batchPages;
                }
                return lastReceipt with
                {
                    Attempted = new ByteRange(offset, endWriteOffset),
                    BackendReportedCount = null,
                    ProvenPrefixBytes = totalProven,
                };
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(encoded);
            }
        }

        int pageCount = len / _pageSize;
        ulong firstPage = offset / ps;
        bool needEncode = false;
        for (int p = 0; p < pageCount; p++)
        {
            if (cipher.Transforms(firstPage + (ulong)p))
            {
                needEncode = true;
                break;
            }
        }
        if (!needEncode)
        {
            return _innerFile.WriteAt(offset, buffer, cancellation);
        }

        int chunkRental = Math.Min(len, maxChunkBytes);
        byte[] chunkBuf = ArrayPool<byte>.Shared.Rent(chunkRental);
        try
        {
            int pagesDone = 0;
            ulong totalProven = 0;
            TransferReceipt? lastReceipt = null;
            while (pagesDone < pageCount)
            {
                int batchPages = Math.Min(pageCount - pagesDone, maxChunkPages);
                int batchBytes = batchPages * _pageSize;
                int bufOffset = pagesDone * _pageSize;
                for (int p = 0; p < batchPages; p++)
                {
                    ulong pageNum = firstPage + (ulong)(pagesDone + p);
                    ReadOnlySpan<byte> src = buffer.Span.Slice(bufOffset + (p * _pageSize), _pageSize);
                    Span<byte> dst = chunkBuf.AsSpan(p * _pageSize, _pageSize);
                    if (cipher.Transforms(pageNum))
                    {
                        cipher.Encode(pageNum, src, dst);
                    }
                    else
                    {
                        src.CopyTo(dst);
                    }
                }
                TransferReceipt receipt = _innerFile.WriteAt(offset + (ulong)bufOffset, chunkBuf.AsMemory(0, batchBytes), cancellation);
                lastReceipt = receipt;
                totalProven += receipt.ProvenPrefixBytes;
                if (receipt.Status != TransferStatus.Complete || receipt.ProvenPrefixBytes < (ulong)batchBytes)
                {
                    return receipt with
                    {
                        Attempted = new ByteRange(offset, endWriteOffset),
                        BackendReportedCount = pagesDone == 0 ? receipt.BackendReportedCount : null,
                        ProvenPrefixBytes = totalProven,
                    };
                }
                pagesDone += batchPages;
            }
            return pageCount <= maxChunkPages
                ? lastReceipt!
                : lastReceipt! with
                {
                    Attempted = new ByteRange(offset, endWriteOffset),
                    BackendReportedCount = null,
                    ProvenPrefixBytes = totalProven,
                };
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunkBuf);
        }
    }

    public FileOperationResult Flush() => _innerFile.Flush();

    public ulong GetExtent() => _innerFile.GetExtent();

    public FileOperationResult SetExtent(ulong extent) => _innerFile.SetExtent(extent);

    public void Dispose() => _innerFile.Dispose();

    private void DecodeAlignedPagesInPlace(Span<byte> pages, ulong firstPage, int pageCount, IFormatPageCipher cipher)
    {
        if (pageCount <= 0)
        {
            return;
        }
        byte[] scratch = ArrayPool<byte>.Shared.Rent(_pageSize);
        try
        {
            Span<byte> stored = scratch.AsSpan(0, _pageSize);
            for (int i = 0; i < pageCount; i++)
            {
                ulong pageNum = firstPage + (ulong)i;
                if (!cipher.Transforms(pageNum))
                {
                    continue;
                }
                Span<byte> pageSpan = pages.Slice(i * _pageSize, _pageSize);
                pageSpan.CopyTo(stored);
                cipher.Decode(pageNum, stored, pageSpan);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }
}
