using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;

namespace CalcDb.Com.Dao;

internal readonly record struct AppendedKeysetRow(RowId? Primary, RowId? Secondary = null);

internal readonly record struct UpdatableJoinMetadata(
    ColumnDescriptor ParentKey,
    ColumnDescriptor ChildKey,
    string ParentIndexName);

/// <summary>
/// Tombstonable appended-slot keyset state and unmoved join-count cache for <see cref="SelectRecordsetObject"/>
/// (<c>REFACTOR-020</c>, <c>BUG-CRB-039</c>, <c>BUG-SMP-038</c>).
/// Appended rows occupy stable slots <c>[0 .. SlotCount - 1]</c>; <c>Delete</c> nulls a deleted slot instead of
/// shifting subsequent slots via <c>RemoveAt</c>, preserving issued <c>Bookmark</c> / <c>LastModified</c> ordinals.
/// </summary>
internal struct SelectKeysetState
{
    private readonly record struct SlotEntry(AppendedKeysetRow? Row, ExplicitFrame? AddedInFrame);

    private List<SlotEntry>? _slots;
    private int _liveCount;

    public readonly int SlotCount => _slots?.Count ?? 0;

    public readonly int LiveAddedCount => _liveCount;

    public readonly bool HasAnyAddedSlots => _slots is { Count: > 0 };

    public readonly bool HasLiveAddedRows => _liveCount > 0;

    public (ulong ParentPublishedSerial, ulong ChildPublishedSerial, int Count)? CachedUnmovedJoinCount { readonly get; set; }

    public int AppendInserted(RowId? primary, RowId? secondary = null, ExplicitFrame? addedInFrame = null)
    {
        CachedUnmovedJoinCount = null;
        _slots ??= [];
        _slots.Add(new SlotEntry(new AppendedKeysetRow(primary, secondary), addedInFrame));
        _liveCount++;
        return _slots.Count - 1;
    }

    public readonly AppendedKeysetRow? SlotAt(int slotIndex) =>
        _slots is not null && slotIndex >= 0 && slotIndex < _slots.Count
            ? _slots[slotIndex].Row
            : null;

    public readonly bool IsLiveSlot(int slotIndex) => SlotAt(slotIndex) is not null;

    public bool MarkDeletedSlot(int slotIndex, out AppendedKeysetRow removed)
    {
        if (_slots is not null && slotIndex >= 0 && slotIndex < _slots.Count && _slots[slotIndex].Row is { } existing)
        {
            CachedUnmovedJoinCount = null;
            removed = existing;
            _slots[slotIndex] = _slots[slotIndex] with { Row = null };
            _liveCount--;
            return true;
        }
        removed = default;
        return false;
    }

    /// <summary>
    /// Promote appended slots created inside <paramref name="committed"/> to its enclosing <paramref name="parent"/>
    /// frame (or <c>null</c> at outermost commit).
    /// </summary>
    public void PromoteFrame(ExplicitFrame committed, ExplicitFrame? parent)
    {
        CachedUnmovedJoinCount = null;
        if (_slots is null)
        {
            return;
        }
        for (int i = 0; i < _slots.Count; i++)
        {
            if (ReferenceEquals(_slots[i].AddedInFrame, committed))
            {
                _slots[i] = _slots[i] with { AddedInFrame = parent };
            }
        }
    }

    /// <summary>
    /// Discard trailing appended slots created inside <paramref name="rolledBack"/> when that transaction level rolls
    /// back (W-08 / R-TXN-1; <c>evidence/r-def-cat-txn/txn-close-original-recordset-while-clone-holds-level</c>
    /// <c>376ee07e15.a1</c> calls 11-14, 18-19, 31-32).
    /// </summary>
    public int RollbackFrame(ExplicitFrame rolledBack)
    {
        CachedUnmovedJoinCount = null;
        if (_slots is null || _slots.Count == 0)
        {
            return 0;
        }
        int removed = 0;
        while (_slots.Count > 0 && ReferenceEquals(_slots[^1].AddedInFrame, rolledBack))
        {
            if (_slots[^1].Row is not null)
            {
                _liveCount--;
            }
            _slots.RemoveAt(_slots.Count - 1);
            removed++;
        }
        return removed;
    }

    public readonly int? FirstLiveIndex() => NextLiveIndex(-1);

    public readonly int? LastLiveIndex() => _slots is null ? null : PrevLiveIndex(_slots.Count);

    public readonly int? NextLiveIndex(int afterExclusive)
    {
        if (_slots is null)
        {
            return null;
        }
        for (int i = Math.Max(0, afterExclusive + 1); i < _slots.Count; i++)
        {
            if (_slots[i].Row is not null)
            {
                return i;
            }
        }
        return null;
    }

    public readonly int? PrevLiveIndex(int beforeExclusive)
    {
        if (_slots is null)
        {
            return null;
        }
        for (int i = Math.Min(_slots.Count - 1, beforeExclusive - 1); i >= 0; i--)
        {
            if (_slots[i].Row is not null)
            {
                return i;
            }
        }
        return null;
    }

    public readonly int VisibleIndexBefore(int slotIndex)
    {
        if (_slots is null || slotIndex <= 0)
        {
            return 0;
        }
        int visible = 0;
        int limit = Math.Min(slotIndex, _slots.Count);
        for (int i = 0; i < limit; i++)
        {
            if (_slots[i].Row is not null)
            {
                visible++;
            }
        }
        return visible;
    }

    public readonly int? ResolveNthLiveSlot(int visibleOffset)
    {
        if (_slots is null || visibleOffset < 0 || visibleOffset >= _liveCount)
        {
            return null;
        }
        int seen = 0;
        for (int i = 0; i < _slots.Count; i++)
        {
            if (_slots[i].Row is not null)
            {
                if (seen == visibleOffset)
                {
                    return i;
                }
                seen++;
            }
        }
        return null;
    }

    public void Reset()
    {
        _slots = null;
        _liveCount = 0;
        CachedUnmovedJoinCount = null;
    }
}
