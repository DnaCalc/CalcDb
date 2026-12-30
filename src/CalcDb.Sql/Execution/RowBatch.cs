using System.Buffers;
using System.Runtime.InteropServices;

using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Sql.Planning;
using CalcDb.Values;

namespace CalcDb.Sql.Execution;

/// <summary>
/// Pooled, disposable batch container for vectorized/batched <see cref="IPhysicalOperator.PullBatch"/> execution on
/// blocking and exhaust pipeline segments (Master Plan §5.3, Book v1.3 II-11 §4, C-8).
/// <para>
/// Rents <see cref="NativeVariant"/>, optional <see cref="ColumnSemanticFlags"/>, optional <see cref="RowId"/>, and
/// <c>OrderToken</c> buffers from <see cref="ArrayPool{T}.Shared"/> with configurable capacity in
/// <c>[<see cref="MinCapacity"/>..<see cref="MaxCapacity"/>]</c> (<c>64..256</c>). Every owned BSTR, SAFEARRAY, or COM
/// object cell is deterministically freed on <see cref="Clear"/> and <see cref="Dispose"/>.
/// </para>
/// </summary>
[StructLayout(LayoutKind.Auto)]
public struct RowBatch : IDisposable
{
    public const int MinCapacity = 64;
    public const int DefaultCapacity = 128;
    public const int MaxCapacity = 256;

    private NativeVariant[]? _values;
    private ColumnSemanticFlags[]? _flags;
    private RowId[]? _rowIds;
    private long[]? _orderTokens;
    private readonly int _capacity;
    private readonly int _columnWidth;
    private int _count;
    private bool _disposed;

    public RowBatch(
        int columnWidth,
        int capacity = DefaultCapacity,
        bool includeFlags = true,
        bool includeRowIds = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(columnWidth);
        if (capacity is < MinCapacity or > MaxCapacity)
        {
            throw new ArgumentOutOfRangeException(
                nameof(capacity),
                capacity,
                $"RowBatch capacity must be between {MinCapacity} and {MaxCapacity}.");
        }

        _capacity = capacity;
        _columnWidth = columnWidth;
        _count = 0;
        _disposed = false;

        int cellCount = capacity * columnWidth;
        _values = cellCount > 0 ? ArrayPool<NativeVariant>.Shared.Rent(cellCount) : null;
        _flags = cellCount > 0 && includeFlags ? ArrayPool<ColumnSemanticFlags>.Shared.Rent(cellCount) : null;
        _rowIds = includeRowIds ? ArrayPool<RowId>.Shared.Rent(capacity) : null;
        _orderTokens = ArrayPool<long>.Shared.Rent(capacity);
    }

    public readonly int Capacity => _capacity;

    public readonly int ColumnWidth => _columnWidth;

    public readonly int Count => _count;

    public readonly bool IsFull => _count >= _capacity;

    public readonly bool HasValues => _values is not null;

    public readonly bool HasFlags => _flags is not null;

    public readonly bool HasRowIds => _rowIds is not null;

    public readonly bool IsDisposed => _disposed;

    public readonly ReadOnlySpan<NativeVariant> RowValues(int rowIndex)
    {
        ValidateRowIndex(rowIndex);
        if (_values is null || _columnWidth == 0)
        {
            return ReadOnlySpan<NativeVariant>.Empty;
        }
        return _values.AsSpan(rowIndex * _columnWidth, _columnWidth);
    }

    public readonly Span<NativeVariant> MutableRowValues(int rowIndex)
    {
        ValidateRowIndex(rowIndex);
        if (_values is null || _columnWidth == 0)
        {
            return Span<NativeVariant>.Empty;
        }
        return _values.AsSpan(rowIndex * _columnWidth, _columnWidth);
    }

    public readonly ReadOnlySpan<ColumnSemanticFlags> RowFlags(int rowIndex)
    {
        ValidateRowIndex(rowIndex);
        if (_flags is null || _columnWidth == 0)
        {
            return ReadOnlySpan<ColumnSemanticFlags>.Empty;
        }
        return _flags.AsSpan(rowIndex * _columnWidth, _columnWidth);
    }

    public readonly Span<ColumnSemanticFlags> MutableRowFlags(int rowIndex)
    {
        ValidateRowIndex(rowIndex);
        if (_flags is null || _columnWidth == 0)
        {
            return Span<ColumnSemanticFlags>.Empty;
        }
        return _flags.AsSpan(rowIndex * _columnWidth, _columnWidth);
    }

    public readonly RowId RowIdAt(int rowIndex)
    {
        ValidateRowIndex(rowIndex);
        return _rowIds is not null ? _rowIds[rowIndex] : default;
    }

    public readonly long OrderTokenAt(int rowIndex)
    {
        ValidateRowIndex(rowIndex);
        return _orderTokens is not null ? _orderTokens[rowIndex] : 0;
    }

    /// <summary>
    /// Reserves the next row slot in this batch with zeroed value/flag cells so vectorized operators can write
    /// directly into <see cref="MutableRowValues"/> and <see cref="MutableRowFlags"/> without per-row allocations.
    /// </summary>
    public int AllocateSlot(RowId rowId, long orderToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, nameof(RowBatch));
        if (_count >= _capacity)
        {
            throw new InvalidOperationException($"RowBatch is full (capacity {_capacity}).");
        }
        int idx = _count;
        if (_rowIds is not null)
        {
            _rowIds[idx] = rowId;
        }
        if (_orderTokens is not null)
        {
            _orderTokens[idx] = orderToken;
        }
        if (_values is not null && _columnWidth > 0)
        {
            _values.AsSpan(idx * _columnWidth, _columnWidth).Clear();
        }
        if (_flags is not null && _columnWidth > 0)
        {
            _flags.AsSpan(idx * _columnWidth, _columnWidth).Clear();
        }
        _count = idx + 1;
        return idx;
    }

    /// <summary>Appends a provenance-only <see cref="RowId"/> entry (used by scan/seek operators).</summary>
    public void AppendRowId(RowId rowId, long orderToken) => _ = AllocateSlot(rowId, orderToken);

    /// <summary>
    /// Appends one <see cref="PhysicalRow"/> into this batch, transferring ownership of any
    /// <see cref="PhysicalRow.MaterializedValues"/> cells so <see cref="Clear"/> / <see cref="Dispose"/> releases them
    /// without leaks or double-frees.
    /// </summary>
    public void AppendRow(ref PhysicalRow row)
    {
        int idx = AllocateSlot(row.PrimaryRowId, row.OrderToken);
        if (row.MaterializedValues is { } src)
        {
            if (_values is not null && _columnWidth > 0)
            {
                Span<NativeVariant> dst = _values.AsSpan(idx * _columnWidth, _columnWidth);
                int copy = Math.Min(_columnWidth, src.Length);
                for (int c = 0; c < copy; c++)
                {
                    dst[c] = src[c];
                    src[c] = default;
                }
                for (int c = copy; c < src.Length; c++)
                {
                    SelectValues.Clear(ref src[c]);
                }
            }
            else
            {
                for (int c = 0; c < src.Length; c++)
                {
                    SelectValues.Clear(ref src[c]);
                }
            }
        }
        if (row.MaterializedFlags is { } fsrc && _flags is not null && _columnWidth > 0)
        {
            Span<ColumnSemanticFlags> fdst = _flags.AsSpan(idx * _columnWidth, _columnWidth);
            int fcopy = Math.Min(_columnWidth, fsrc.Length);
            fsrc.AsSpan(0, fcopy).CopyTo(fdst);
        }
    }

    /// <summary>
    /// Frees all owned unmanaged payloads (BSTRs, SAFEARRAYs, COM objects) held by currently populated rows and resets
    /// <see cref="Count"/> to 0 while keeping pooled backing arrays ready for the next <c>PullBatch</c> call.
    /// </summary>
    public void Clear()
    {
        if (_values is not null && _count > 0 && _columnWidth > 0)
        {
            int total = _count * _columnWidth;
            for (int i = 0; i < total; i++)
            {
                SelectValues.Clear(ref _values[i]);
            }
        }
        _count = 0;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        Clear();
        _disposed = true;

        if (_values is { } values)
        {
            _values = null;
            ArrayPool<NativeVariant>.Shared.Return(values, clearArray: false);
        }
        if (_flags is { } flags)
        {
            _flags = null;
            ArrayPool<ColumnSemanticFlags>.Shared.Return(flags, clearArray: false);
        }
        if (_rowIds is { } rowIds)
        {
            _rowIds = null;
            ArrayPool<RowId>.Shared.Return(rowIds, clearArray: false);
        }
        if (_orderTokens is { } tokens)
        {
            _orderTokens = null;
            ArrayPool<long>.Shared.Return(tokens, clearArray: false);
        }
    }

    private readonly void ValidateRowIndex(int rowIndex)
    {
        if ((uint)rowIndex >= (uint)_count)
        {
            throw new ArgumentOutOfRangeException(nameof(rowIndex), rowIndex, $"Row index must be in [0..{_count}).");
        }
    }
}
