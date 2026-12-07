using CalcDb.Format;
using CalcDb.Isam;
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
internal sealed class SelectKeysetState
{
    private List<AppendedKeysetRow?>? _slots;
    private int _liveCount;

    public int SlotCount => _slots?.Count ?? 0;

    public int LiveAddedCount => _liveCount;

    public bool HasAnyAddedSlots => _slots is { Count: > 0 };

    public bool HasLiveAddedRows => _liveCount > 0;

    public (ulong PublishedSerial, PrivateOverlay? Overlay, int Count)? CachedUnmovedJoinCount { get; set; }

    public int AppendInserted(RowId? primary, RowId? secondary = null)
    {
        _slots ??= [];
        _slots.Add(new AppendedKeysetRow(primary, secondary));
        _liveCount++;
        return _slots.Count - 1;
    }

    public AppendedKeysetRow? SlotAt(int slotIndex) =>
        _slots is not null && slotIndex >= 0 && slotIndex < _slots.Count
            ? _slots[slotIndex]
            : null;

    public bool IsLiveSlot(int slotIndex) => SlotAt(slotIndex) is not null;

    public bool MarkDeletedSlot(int slotIndex, out AppendedKeysetRow removed)
    {
        if (_slots is not null && slotIndex >= 0 && slotIndex < _slots.Count && _slots[slotIndex] is { } existing)
        {
            removed = existing;
            _slots[slotIndex] = null;
            _liveCount--;
            return true;
        }
        removed = default;
        return false;
    }

    public int? FirstLiveIndex() => NextLiveIndex(-1);

    public int? LastLiveIndex() => _slots is null ? null : PrevLiveIndex(_slots.Count);

    public int? NextLiveIndex(int afterExclusive)
    {
        if (_slots is null)
        {
            return null;
        }
        for (int i = Math.Max(0, afterExclusive + 1); i < _slots.Count; i++)
        {
            if (_slots[i] is not null)
            {
                return i;
            }
        }
        return null;
    }

    public int? PrevLiveIndex(int beforeExclusive)
    {
        if (_slots is null)
        {
            return null;
        }
        for (int i = Math.Min(_slots.Count - 1, beforeExclusive - 1); i >= 0; i--)
        {
            if (_slots[i] is not null)
            {
                return i;
            }
        }
        return null;
    }

    public int VisibleIndexBefore(int slotIndex)
    {
        if (_slots is null || slotIndex <= 0)
        {
            return 0;
        }
        int visible = 0;
        int limit = Math.Min(slotIndex, _slots.Count);
        for (int i = 0; i < limit; i++)
        {
            if (_slots[i] is not null)
            {
                visible++;
            }
        }
        return visible;
    }

    public int? ResolveNthLiveSlot(int visibleOffset)
    {
        if (_slots is null || visibleOffset < 0 || visibleOffset >= _liveCount)
        {
            return null;
        }
        int seen = 0;
        for (int i = 0; i < _slots.Count; i++)
        {
            if (_slots[i] is not null)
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
