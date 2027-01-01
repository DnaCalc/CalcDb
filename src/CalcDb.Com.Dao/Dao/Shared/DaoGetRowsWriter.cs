using System.Buffers;
using CalcDb.Com.Com;
using CalcDb.Foundation;
using CalcDb.Values;
using System.Numerics;

namespace CalcDb.Com.Dao;

/// <summary>
/// Shared ACE 16 x64 <c>Recordset.GetRows</c> count-ceiling and <c>SafeArrayRedim</c> unshrunk-array rules
/// (W-08 / R-DAO-1 / R-CURSOR-1; sealed in <c>evidence/r-q124-getrows-ceiling/</c> across ACCDB &amp; Jet 4 MDB,
/// table cursors <c>1, 2, 4, 8</c> and SELECT cursors <c>2, 4, 8</c>, <c>Options = 0</c> &amp; <c>256</c>,
/// <c>1..10</c> columns).
/// </summary>
internal static class DaoGetRowsRules
{
    /// <summary>
    /// Check the exact DAO <c>3035</c> (<c>SystemResourceExceeded</c>) threshold before empty/EOF/BOF <c>3021</c>
    /// and before self-deleted row 0 (<c>evidence/r-q124-getrows-ceiling/select-3035-cursors-*</c>,
    /// <c>select-options256-and-midband-*</c>, <c>table-cursors-ceilings-*</c>, <c>empty-bof-eof-precedence-*</c>,
    /// <c>deleted-row0-unshrunk-*</c>).
    /// On x64 (<c>sizeof(VARIANT) = 24</c>), fails DAO <c>3035</c> iff <c>(long)colCount * count * 24 &gt; uint.MaxValue</c>.
    /// </summary>
    public static CallResult? CheckCountCeiling(
        int colCount,
        int count,
        DaoObject caller,
        bool isMdb,
        int recordsetType,
        int options,
        string kindLabel)
    {
        if (IntPtr.Size == 8)
        {
            if (colCount > 0 && (long)count > uint.MaxValue / ((long)colCount * 24L))
            {
                return caller.Fail(3035, DaoErrors.SystemResourceExceeded);
            }
            return null;
        }

        int ceiling = (options & 256) != 0 ? 300 : 65_536;
        if (count > ceiling)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.GetRowsCountCeiling",
                $"GetRows({count}) with {colCount} columns on {(isMdb ? "MDB" : "ACCDB")} type {recordsetType} (options {options}) {kindLabel} on non-x64 host (not recorded)"));
        }
        return null;
    }

    /// <summary>
    /// Exact ACE 16 x64 <c>SafeArrayRedim</c> unshrunk-array cliff (<c>evidence/r-q124-getrows-ceiling/select-unshrunk-cursors-*</c>,
    /// <c>select-options256-and-midband-*</c>, <c>table-cursors-ceilings-*</c>, <c>actual-rows-gt-5000-*</c>,
    /// <c>deleted-row0-unshrunk-*</c>):
    /// <c>actualRows == 0</c> never unshrinks (returns degenerate <c>[0+0, 0+colCount]</c>); for <c>actualRows &gt; 0</c>,
    /// returns unshrunk <c>[0+colCount, 0+count]</c> iff <c>(long)(count - actualRows) * colCount * 24 &gt;= 0x8000_0000L</c>.
    /// </summary>
    public static bool ShouldReturnUnshrunk(int colCount, int count, int actualRows) =>
        IntPtr.Size == 8
        && colCount > 0
        && actualRows > 0
        && actualRows < count
        && (long)(count - actualRows) * colCount * 24L >= 0x8000_0000L;
}

/// <summary>
/// Zero-LOH pooled-chunk staging buffer for DAO <c>GetRows</c> (v1.3.1 Perf-4 / H-3).
/// Uses <see cref="ArrayPool{T}.Shared"/> chunks of <see cref="ChunkCells"/> (<c>2,048 × 24 = 49,152</c> bytes,
/// strictly below the 85,000-byte LOH threshold and an exact power of two so <c>ArrayPool</c> never rounds into the LOH),
/// blitting completed rows once into the final <c>SAFEARRAY</c> and freeing any un-transferred cells cleanly on partial-row
/// rollback or exception.
/// </summary>
internal unsafe struct DaoGetRowsBuffer : IDisposable
{
    /// <summary>2,048 cells × 24 bytes = 49,152 bytes per pooled chunk (strictly SOH, zero LOH).</summary>
    public const int ChunkCells = 2_048;
    private const int DefaultChunkShift = 11;
    private const int MinHintChunkCells = 16;

    private readonly int _chunkCells;
    private readonly int _chunkShift;
    private readonly int _chunkMask;
    private NativeVariant[]? _firstChunk;
    private List<NativeVariant[]>? _extraChunks;
    private NativeVariant[]? _currentChunk;
    private int _currentChunkOffset;
    private int _count;

    /// <summary>
    /// Creates a pooled-chunk staging buffer sized to a power-of-two chunk in <c>[16, 2048]</c> cells based on
    /// <paramref name="maxCellsHint"/> so small bounded <c>GetRows(N)</c> calls (e.g. <c>GetRows(100)</c> × 3 cols)
    /// rent a compact SOH pool bucket (12 KiB) instead of 48 KiB, while large/unbounded reads use <see cref="ChunkCells"/>.
    /// </summary>
    public DaoGetRowsBuffer(int maxCellsHint)
    {
        if (maxCellsHint > 0 && maxCellsHint < ChunkCells)
        {
            int rounded = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(MinHintChunkCells, maxCellsHint));
            _chunkCells = Math.Min(rounded, ChunkCells);
            _chunkShift = BitOperations.TrailingZeroCount(_chunkCells);
            _chunkMask = _chunkCells - 1;
        }
        else
        {
            _chunkCells = ChunkCells;
            _chunkShift = DefaultChunkShift;
            _chunkMask = ChunkCells - 1;
        }
    }

    private readonly int EffectiveChunkCells => _chunkCells > 0 ? _chunkCells : ChunkCells;
    private readonly int EffectiveChunkShift => _chunkCells > 0 ? _chunkShift : DefaultChunkShift;
    private readonly int EffectiveChunkMask => _chunkCells > 0 ? _chunkMask : ChunkCells - 1;

    /// <summary>Total number of staged variant cells currently held by this buffer.</summary>
    public readonly int Count => _count;

    /// <summary>Append one owned <see cref="NativeVariant"/> cell into the chunked staging buffer.</summary>
    public void Add(NativeVariant cell)
    {
        int chunkCells = EffectiveChunkCells;
        if (_currentChunk is null || _currentChunkOffset == chunkCells)
        {
            GrowChunk();
        }
        _currentChunk![_currentChunkOffset++] = cell;
        _count++;
    }

    /// <summary>
    /// Append a contiguous slice of owned <see cref="NativeVariant"/> cells into the chunked staging buffer,
    /// transferring ownership without copying BSTR/SAFEARRAY payloads and zeroing each transferred cell in
    /// <paramref name="cells"/> so an exception partway through never leaks or double-frees (Perf-4, Gate 4 M-1).
    /// </summary>
    public void AddRange(Span<NativeVariant> cells)
    {
        int chunkCells = EffectiveChunkCells;
        int offset = 0;
        while (offset < cells.Length)
        {
            if (_currentChunk is null || _currentChunkOffset == chunkCells)
            {
                GrowChunk();
            }
            int take = Math.Min(cells.Length - offset, chunkCells - _currentChunkOffset);
            Span<NativeVariant> slice = cells.Slice(offset, take);
            slice.CopyTo(_currentChunk.AsSpan(_currentChunkOffset, take));
            slice.Clear();
            _currentChunkOffset += take;
            _count += take;
            offset += take;
        }
    }

    /// <summary>
    /// Reserves a contiguous cleared (<see cref="VarType.Empty"/>) writable span inside the current pooled chunk
    /// for up to <paramref name="maxRows"/> complete rows of width <paramref name="colCount"/> so
    /// <see cref="CalcDb.Sql.SelectCursor.ReadBatch"/> can write owned <see cref="NativeVariant"/> values straight
    /// into the staging buffer without an intermediate copy (Perf-4). Returns <see langword="false"/> only when
    /// fewer than <paramref name="colCount"/> cells remain in the current chunk (or <paramref name="colCount"/>
    /// exceeds the active chunk size). Pair a positive read with <see cref="CommitWritableSpan(int)"/>.
    /// </summary>
    public bool TryGetWritableChunkSpan(int maxRows, int colCount, out Span<NativeVariant> destination, out int maxChunkRows)
    {
        int chunkCells = EffectiveChunkCells;
        if (maxRows <= 0 || colCount <= 0 || colCount > chunkCells)
        {
            destination = default;
            maxChunkRows = 0;
            return false;
        }
        if (_currentChunk is null || _currentChunkOffset == chunkCells)
        {
            GrowChunk();
        }
        int freeCells = chunkCells - _currentChunkOffset;
        int fitRows = freeCells / colCount;
        if (fitRows <= 0)
        {
            destination = default;
            maxChunkRows = 0;
            return false;
        }
        maxChunkRows = Math.Min(maxRows, fitRows);
        destination = _currentChunk.AsSpan(_currentChunkOffset, maxChunkRows * colCount);
        destination.Clear();
        return true;
    }

    /// <summary>Commits <paramref name="writtenCells"/> cells previously written into the span returned by <see cref="TryGetWritableChunkSpan"/>.</summary>
    public void CommitWritableSpan(int writtenCells)
    {
        _currentChunkOffset += writtenCells;
        _count += writtenCells;
    }

    /// <summary>
    /// Clear and discard all cells staged at or after <paramref name="savedCount"/> (e.g. when a row fails mid-row
    /// on Decimal(38) 3000, deleted row 3167, or an expression error), releasing every owned BSTR/SAFEARRAY.
    /// </summary>
    public void RollbackTo(int savedCount)
    {
        if (savedCount >= _count)
        {
            return;
        }
        int shift = EffectiveChunkShift;
        int mask = EffectiveChunkMask;
        for (int i = savedCount; i < _count; i++)
        {
            int chunkIndex = i >> shift;
            int offset = i & mask;
            NativeVariant[] chunk = chunkIndex == 0 ? _firstChunk! : _extraChunks![chunkIndex - 1];
            DaoFieldValueCodec.ClearVariant(ref chunk[offset]);
        }
        _count = savedCount;
        if (savedCount == 0)
        {
            if (_extraChunks is { Count: > 0 })
            {
                for (int k = _extraChunks.Count - 1; k >= 0; k--)
                {
                    ArrayPool<NativeVariant>.Shared.Return(_extraChunks[k], clearArray: false);
                }
                _extraChunks.Clear();
            }
            _currentChunk = _firstChunk;
            _currentChunkOffset = 0;
            return;
        }
        int lastValidChunkIndex = (savedCount - 1) >> shift;
        int usedInLastChunk = ((savedCount - 1) & mask) + 1;
        if (_extraChunks is not null)
        {
            for (int k = _extraChunks.Count - 1; k >= lastValidChunkIndex; k--)
            {
                ArrayPool<NativeVariant>.Shared.Return(_extraChunks[k], clearArray: false);
                _extraChunks.RemoveAt(k);
            }
        }
        _currentChunk = lastValidChunkIndex == 0 ? _firstChunk : _extraChunks![lastValidChunkIndex - 1];
        _currentChunkOffset = usedInLastChunk;
    }

    /// <summary>
    /// Allocate the final <c>VT_VARIANT</c> <c>SAFEARRAY</c> once (<c>[0+0, 0+colCount]</c> when <paramref name="rows"/> is 0,
    /// else <c>[0+colCount, 0+outputRows]</c>), blit every staged chunk linearly into the array, and transfer ownership
    /// atomically so <see cref="Dispose"/> will not double-free moved cells.
    /// </summary>
    public CallResult CompleteAndTransfer(int colCount, int rows, int outputRows)
    {
        nint array = rows == 0
            ? SafeArrays.Create(VarType.Variant, (0, 0), (0, colCount))
            : SafeArrays.Create(VarType.Variant, (0, colCount), (0, outputRows));
        try
        {
            if (rows > 0 && colCount > 0 && _count > 0)
            {
                int chunkCells = EffectiveChunkCells;
                NativeVariant* dst = (NativeVariant*)SafeArrays.ElementPointer(array, 0, 0);
                int remaining = _count;
                int written = 0;
                if (_firstChunk is not null)
                {
                    int toCopy = Math.Min(remaining, chunkCells);
                    CopyChunk(_firstChunk, toCopy, dst);
                    written += toCopy;
                    remaining -= toCopy;
                }
                if (remaining > 0 && _extraChunks is not null)
                {
                    for (int k = 0; k < _extraChunks.Count && remaining > 0; k++)
                    {
                        int toCopy = Math.Min(remaining, chunkCells);
                        CopyChunk(_extraChunks[k], toCopy, dst + written);
                        written += toCopy;
                        remaining -= toCopy;
                    }
                }
                // Ownership of all staged NativeVariants moved into the SAFEARRAY.
                _count = 0;
            }
            return CallResult.Of(OwnedVariant.TakeArray(array, VarType.Variant));
        }
        catch
        {
            OleAut.SafeArrayDestroy(array);
            throw;
        }
    }

    private void GrowChunk()
    {
        NativeVariant[] next = ArrayPool<NativeVariant>.Shared.Rent(EffectiveChunkCells);
        if (_firstChunk is null)
        {
            _firstChunk = next;
        }
        else
        {
            (_extraChunks ??= []).Add(next);
        }
        _currentChunk = next;
        _currentChunkOffset = 0;
    }

    private static void CopyChunk(NativeVariant[] chunk, int count, NativeVariant* dst)
    {
        long byteCount = (long)count * sizeof(NativeVariant);
        fixed (NativeVariant* src = chunk)
        {
            Buffer.MemoryCopy(src, dst, byteCount, byteCount);
        }
    }

    /// <summary>Free any un-transferred staged variants and return all rented chunks to <see cref="ArrayPool{T}.Shared"/>.</summary>
    public void Dispose()
    {
        if (_count > 0)
        {
            int shift = EffectiveChunkShift;
            int mask = EffectiveChunkMask;
            for (int i = 0; i < _count; i++)
            {
                int chunkIndex = i >> shift;
                int offset = i & mask;
                NativeVariant[] chunk = chunkIndex == 0 ? _firstChunk! : _extraChunks![chunkIndex - 1];
                DaoFieldValueCodec.ClearVariant(ref chunk[offset]);
            }
            _count = 0;
        }
        if (_firstChunk is not null)
        {
            ArrayPool<NativeVariant>.Shared.Return(_firstChunk, clearArray: false);
            _firstChunk = null;
        }
        if (_extraChunks is not null)
        {
            for (int k = 0; k < _extraChunks.Count; k++)
            {
                ArrayPool<NativeVariant>.Shared.Return(_extraChunks[k], clearArray: false);
            }
            _extraChunks.Clear();
            _extraChunks = null;
        }
        _currentChunk = null;
        _currentChunkOffset = 0;
    }
}
