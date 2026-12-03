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
public sealed class EncryptedDatabaseFile : IPositionedFile, IPageSource
{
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

    public void SwapCipher(IFormatPageCipher newCipher)
    {
        ArgumentNullException.ThrowIfNull(newCipher);
        lock (_cipherLock)
        {
            _cipher = newCipher;
        }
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

    public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default) =>
        _innerFile.ReadAt(offset, buffer, cancellation);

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
        byte[]? encoded = null;
        int startOffsetInBuf = 0;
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
            encoded = ArrayPool<byte>.Shared.Rent(len);
            try
            {
                buffer.Span[..p0Bytes].CopyTo(encoded.AsSpan(0, p0Bytes));
                startOffsetInBuf = p0Bytes;
                for (int p = 0; p < totalPages; p++)
                {
                    ulong pageNum = (ulong)(1 + p);
                    ReadOnlySpan<byte> src = buffer.Span.Slice(startOffsetInBuf + p * _pageSize, _pageSize);
                    Span<byte> dst = encoded.AsSpan(startOffsetInBuf + p * _pageSize, _pageSize);
                    if (cipher.Transforms(pageNum))
                    {
                        cipher.Encode(pageNum, src, dst);
                    }
                    else
                    {
                        src.CopyTo(dst);
                    }
                }
                return _innerFile.WriteAt(offset, encoded.AsMemory(0, len), cancellation);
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

        encoded = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            for (int p = 0; p < pageCount; p++)
            {
                ulong pageNum = firstPage + (ulong)p;
                ReadOnlySpan<byte> src = buffer.Span.Slice(p * _pageSize, _pageSize);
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
            return _innerFile.WriteAt(offset, encoded.AsMemory(0, len), cancellation);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(encoded);
        }
    }

    public FileOperationResult Flush() => _innerFile.Flush();

    public ulong GetExtent() => _innerFile.GetExtent();

    public FileOperationResult SetExtent(ulong extent) => _innerFile.SetExtent(extent);

    public void Dispose() => _innerFile.Dispose();
}
