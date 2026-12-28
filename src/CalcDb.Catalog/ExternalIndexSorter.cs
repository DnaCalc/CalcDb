using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using CalcDb.Format;
using CalcDb.Storage;

namespace CalcDb.Catalog;

/// <summary>
/// Bounded-memory external k-way merge sorter for index leaf entries during streaming compaction
/// (<see cref="DatabaseCompactor.CompactFile"/>; A-04 §6.4, <c>P1</c>, <c>P14</c>, <c>T-LARGE-09</c>, <c>T-LARGE-10</c>).
/// <para>
/// Accumulates index entries (<c>key || 4-byte RowId trailer</c>) in RAM up to a configured byte budget (default
/// <c>32 MiB</c> shared across a table's indexes), then sorts and spills runs through a caller-supplied portable
/// <see cref="IPositionedFile"/> scratch factory (delete-on-close file in the destination directory at the host layer).
/// Whenever either source or destination database is encrypted (<paramref name="encryptSpill"/> = <see langword="true"/>),
/// every spilled run block is encrypted with an ephemeral CSPRNG 256-bit AES-GCM key so plaintext index keys never touch
/// scratch storage, and the ephemeral key is securely zeroed on <see cref="Dispose"/>.
/// 100% portable (zero direct OS filesystem calls; <c>RQ-PORT-01</c>).
/// </para>
/// </summary>
internal sealed class ExternalIndexSorter : IDisposable
{
    public const int DefaultMemoryBudgetBytes = 32 * 1024 * 1024;
    private const int SpillFramePlainCapacity = 64 * 1024;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private const int FrameHeaderBytes = 4 + NonceBytes + TagBytes; // [u32LE plainLen][12B nonce][16B tag][ciphertext]
    private const int PlainFrameHeaderBytes = 4;                     // [u32LE plainLen][plaintext]

    private readonly long _memoryBudgetBytes;
    private readonly bool _encryptSpill;
    private readonly Func<IPositionedFile> _scratchFactory;

    private readonly List<byte[]> _inMemory = [];
    private long _inMemoryBytes;
    private readonly List<SpillRun> _runs = [];
    private byte[]? _ephemeralKey;
    private AesGcm? _aesGcm;
    private ulong _blockCounter;
    private bool _disposed;

    public ExternalIndexSorter(
        long memoryBudgetBytes,
        bool encryptSpill,
        Func<IPositionedFile>? scratchFactory)
    {
        _memoryBudgetBytes = Math.Max(4096L, memoryBudgetBytes);
        _encryptSpill = encryptSpill;
        _scratchFactory = scratchFactory ?? (Func<IPositionedFile>)(static () => new MemoryDatabaseFile([], 4096));
        if (_encryptSpill)
        {
            _ephemeralKey = new byte[32];
            RandomNumberGenerator.Fill(_ephemeralKey);
            _aesGcm = new AesGcm(_ephemeralKey, TagBytes);
        }
    }

    public int SpillRunCount => _runs.Count;

    public long EntryCount { get; private set; }

    public void Add(byte[] fullLeafEntry)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _inMemory.Add(fullLeafEntry);
        _inMemoryBytes += fullLeafEntry.Length + 32; // payload + object/list overhead
        EntryCount++;
        if (_inMemoryBytes >= _memoryBudgetBytes)
        {
            SpillCurrentRun();
        }
    }

    /// <summary>
    /// Stream all added entries in ascending <see cref="IndexKeys.Compare"/> order using an in-place sort when no
    /// spill occurred, or a bounded-memory k-way priority-queue merge across encrypted/plaintext spill runs.
    /// </summary>
    public IEnumerable<byte[]> ReadSorted()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_runs.Count == 0)
        {
            _inMemory.Sort(static (a, b) => IndexKeys.Compare(a, b));
            foreach (byte[] entry in _inMemory)
            {
                yield return entry;
            }
            yield break;
        }

        if (_inMemory.Count > 0)
        {
            SpillCurrentRun();
        }

        var readers = new SpillRunReader[_runs.Count];
        var pq = new PriorityQueue<(byte[] Entry, int RunIndex), byte[]>(_runs.Count, EntryComparer.Instance);
        try
        {
            for (int i = 0; i < _runs.Count; i++)
            {
                readers[i] = new SpillRunReader(_runs[i], _encryptSpill ? _aesGcm : null);
                if (readers[i].TryReadNext(out byte[]? first) && first is not null)
                {
                    pq.Enqueue((first, i), first);
                }
            }

            while (pq.Count > 0)
            {
                (byte[] entry, int runIdx) = pq.Dequeue();
                yield return entry;
                if (readers[runIdx].TryReadNext(out byte[]? next) && next is not null)
                {
                    pq.Enqueue((next, runIdx), next);
                }
            }
        }
        finally
        {
            for (int i = 0; i < readers.Length; i++)
            {
                readers[i]?.Dispose();
            }
        }
    }

    private void SpillCurrentRun()
    {
        if (_inMemory.Count == 0)
        {
            return;
        }

        _inMemory.Sort(static (a, b) => IndexKeys.Compare(a, b));

        IPositionedFile scratch = _scratchFactory();
        bool ownedByRun = false;
        byte[] plainFrame = ArrayPool<byte>.Shared.Rent(SpillFramePlainCapacity);
        byte[] outFrame = ArrayPool<byte>.Shared.Rent(FrameHeaderBytes + SpillFramePlainCapacity);
        try
        {
            ulong writeOffset = 0;
            int plainPos = 0;

            void FlushFrame()
            {
                if (plainPos == 0)
                {
                    return;
                }
                int frameBytes;
                if (_encryptSpill)
                {
                    ulong counter = ++_blockCounter;
                    Span<byte> header = outFrame.AsSpan(0, FrameHeaderBytes);
                    BinaryPrimitives.WriteInt32LittleEndian(header[0..4], plainPos);
                    Span<byte> nonce = header[4..(4 + NonceBytes)];
                    nonce.Clear();
                    BinaryPrimitives.WriteUInt64LittleEndian(nonce[4..12], counter);
                    Span<byte> tag = header[(4 + NonceBytes)..FrameHeaderBytes];
                    Span<byte> cipherText = outFrame.AsSpan(FrameHeaderBytes, plainPos);
                    _aesGcm!.Encrypt(nonce, plainFrame.AsSpan(0, plainPos), cipherText, tag);
                    frameBytes = FrameHeaderBytes + plainPos;
                }
                else
                {
                    BinaryPrimitives.WriteInt32LittleEndian(outFrame.AsSpan(0, PlainFrameHeaderBytes), plainPos);
                    plainFrame.AsSpan(0, plainPos).CopyTo(outFrame.AsSpan(PlainFrameHeaderBytes, plainPos));
                    frameBytes = PlainFrameHeaderBytes + plainPos;
                }

                TransferReceipt w = scratch.WriteAt(writeOffset, outFrame.AsMemory(0, frameBytes));
                if (w.Status != TransferStatus.Complete || w.ProvenPrefixBytes != (ulong)frameBytes)
                {
                    throw new IOException($"External index sort spill write failed at offset {writeOffset} (status={w.Status}, err={w.NativeError}).");
                }
                writeOffset += (ulong)frameBytes;
                plainPos = 0;
            }

            foreach (byte[] entry in _inMemory)
            {
                int needed = 2 + entry.Length;
                if (needed > SpillFramePlainCapacity)
                {
                    throw new InvalidOperationException($"Index leaf entry length {entry.Length} exceeds spill frame capacity.");
                }
                if (plainPos + needed > SpillFramePlainCapacity)
                {
                    FlushFrame();
                }
                BinaryPrimitives.WriteUInt16LittleEndian(plainFrame.AsSpan(plainPos, 2), checked((ushort)entry.Length));
                entry.CopyTo(plainFrame.AsSpan(plainPos + 2, entry.Length));
                plainPos += needed;
            }
            FlushFrame();

            _runs.Add(new SpillRun(scratch, writeOffset, _encryptSpill));
            ownedByRun = true;
            _inMemory.Clear();
            _inMemoryBytes = 0;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(plainFrame, clearArray: true);
            ArrayPool<byte>.Shared.Return(outFrame, clearArray: true);
            if (!ownedByRun)
            {
                scratch.Dispose();
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        foreach (SpillRun run in _runs)
        {
            run.File.Dispose();
        }
        _runs.Clear();
        _inMemory.Clear();
        _inMemoryBytes = 0;
        _aesGcm?.Dispose();
        _aesGcm = null;
        if (_ephemeralKey is not null)
        {
            CryptographicOperations.ZeroMemory(_ephemeralKey);
            _ephemeralKey = null;
        }
    }

    private sealed record SpillRun(IPositionedFile File, ulong TotalBytes, bool Encrypted);

    private sealed class EntryComparer : IComparer<byte[]>
    {
        public static readonly EntryComparer Instance = new();
        public int Compare(byte[]? x, byte[]? y) => IndexKeys.Compare(x!, y!);
    }

    private sealed class SpillRunReader : IDisposable
    {
        private readonly SpillRun _run;
        private readonly AesGcm? _aesGcm;
        private readonly byte[] _plainBuf;
        private readonly byte[] _rawBuf;
        private ulong _fileOffset;
        private int _plainPos;
        private int _plainLen;
        private bool _disposed;

        public SpillRunReader(SpillRun run, AesGcm? aesGcm)
        {
            _run = run;
            _aesGcm = aesGcm;
            _plainBuf = ArrayPool<byte>.Shared.Rent(SpillFramePlainCapacity);
            _rawBuf = ArrayPool<byte>.Shared.Rent(FrameHeaderBytes + SpillFramePlainCapacity);
        }

        public bool TryReadNext(out byte[]? entry)
        {
            entry = null;
            if (_plainPos >= _plainLen)
            {
                if (!ReadNextFrame())
                {
                    return false;
                }
            }
            if (_plainPos + 2 > _plainLen)
            {
                throw new InvalidDataException("Truncated external index sort spill entry header.");
            }
            int len = BinaryPrimitives.ReadUInt16LittleEndian(_plainBuf.AsSpan(_plainPos, 2));
            _plainPos += 2;
            if (_plainPos + len > _plainLen)
            {
                throw new InvalidDataException("Truncated external index sort spill entry body.");
            }
            entry = new byte[len];
            _plainBuf.AsSpan(_plainPos, len).CopyTo(entry);
            _plainPos += len;
            return true;
        }

        private bool ReadNextFrame()
        {
            if (_fileOffset >= _run.TotalBytes)
            {
                return false;
            }
            int headerBytes = _run.Encrypted ? FrameHeaderBytes : PlainFrameHeaderBytes;
            ReadExact(_fileOffset, _rawBuf.AsMemory(0, headerBytes));
            _fileOffset += (ulong)headerBytes;

            int plainLen = BinaryPrimitives.ReadInt32LittleEndian(_rawBuf.AsSpan(0, 4));
            if (plainLen <= 0 || plainLen > SpillFramePlainCapacity)
            {
                throw new InvalidDataException($"Corrupt external sort spill frame length {plainLen}.");
            }

            ReadExact(_fileOffset, _rawBuf.AsMemory(headerBytes, plainLen));
            _fileOffset += (ulong)plainLen;

            if (_run.Encrypted)
            {
                ReadOnlySpan<byte> nonce = _rawBuf.AsSpan(4, NonceBytes);
                ReadOnlySpan<byte> tag = _rawBuf.AsSpan(4 + NonceBytes, TagBytes);
                ReadOnlySpan<byte> cipherText = _rawBuf.AsSpan(FrameHeaderBytes, plainLen);
                _aesGcm!.Decrypt(nonce, cipherText, tag, _plainBuf.AsSpan(0, plainLen));
            }
            else
            {
                _rawBuf.AsSpan(PlainFrameHeaderBytes, plainLen).CopyTo(_plainBuf.AsSpan(0, plainLen));
            }

            _plainPos = 0;
            _plainLen = plainLen;
            return true;
        }

        private void ReadExact(ulong offset, Memory<byte> dst)
        {
            TransferReceipt r = _run.File.ReadAt(offset, dst);
            if (r.Status != TransferStatus.Complete || r.ProvenPrefixBytes < (ulong)dst.Length)
            {
                throw new IOException($"External index sort spill read failed at offset {offset} (status={r.Status}, err={r.NativeError}).");
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            ArrayPool<byte>.Shared.Return(_plainBuf, clearArray: true);
            ArrayPool<byte>.Shared.Return(_rawBuf, clearArray: true);
        }
    }
}
