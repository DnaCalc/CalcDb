using CalcDb.Format;
using CalcDb.Storage;

namespace CalcDb.Isam;

/// <summary>An entry position in a physical index: its leaf page, the entry's ordinal on that leaf, and the row it names.</summary>
public readonly record struct IndexPosition(uint Leaf, int Ordinal, RowId Row);

/// <summary>
/// A typed internal bound (II-05 §7.1) over user keys: <see cref="Low"/> is before every entry whose key, cut to the
/// bound's length, is at or after <see cref="Key"/>; <see cref="High"/> is before every entry whose cut key is after
/// it. With a full key these are KeyLow/KeyHigh; with the key of the first fields they are FieldPrefixLow/High, which
/// is a byte prefix because field contributions are self-delimiting (II-05 §4): scalars by width, General-family Text
/// by its final 00, since no record payload of the pinned tables contains 00 (a secondary modifier sum that wraps to 00
/// is the unproved case). A key cut by the long-key finish is compared as the bytes it is, as ACE does (CUR-SEEK): as a
/// prefix it matches no entry, and its digest orders it among the entries sharing its first 508 bytes. The empty Low is BeforeAll and
/// the empty High is AfterAll. No fictitious locator is serialized. The key is borrowed for the call (task v4n6).
/// </summary>
public readonly ref struct KeyBound(ReadOnlySpan<byte> key, bool high)
{
    public ReadOnlySpan<byte> Key { get; } = key;

    public bool High { get; } = high;

    public static KeyBound Low(ReadOnlySpan<byte> key) => new(key, false);

    public static KeyBound After(ReadOnlySpan<byte> key) => new(key, true);

    /// <summary>Whether an entry key lies at or after this bound: the predicate is monotone in full-entry order.</summary>
    public bool Admits(IndexKeyView entryKey)
    {
        int cut = Math.Min(entryKey.Length, Key.Length);
        int c = entryKey.ComparePrefix(Key, cut);
        if (c == 0 && entryKey.Length < Key.Length)
        {
            c = -1;
        }
        return High ? c > 0 : c >= 0;
    }

    /// <summary>Whether the entry key starts with this bound's key (an equal group of the given fields).</summary>
    public bool Matches(IndexKeyView entryKey) => entryKey.StartsWith(Key);
}

/// <summary>
/// Bounded traversal of one physical index (II-05 §§3.1, 7.2): descent by high fences (the first stored high key at
/// or after the bound, else the tail child, else the last stored child), leaf order by peer links, both directions.
/// Every page is checked as an index page owned by the table, every descent keeps a visited set and a page budget, and
/// a malformed page is a typed failure, never a NoMatch. Decoded pages are kept per navigator until the cache publishes
/// again; a leaf and ordinal are a position a holder revalidates after a publication (<see cref="Revalidate"/>). The visited sets
/// are on the stack: the descent's is bounded by its budget, a peer walk's by a first stretch, past which it moves to
/// the heap (task x8d9).
/// </summary>
public sealed class IndexNavigator
{
    private const int DescentBudget = 64;
    private const int DecodedPageLimit = 256;

    private readonly PageSource _source;
    private readonly FormatDescriptor _d;
    private readonly uint _owner;
    private readonly Dictionary<uint, (ImageId Image, IndexPage Page)> _decoded = [];
    private readonly Dictionary<uint, (bool Owned, uint BitmapPage, ImageId? BitmapImage)> _ownedCache = [];
    private ValidatedMapDeclaration? _validatedOwnedMap;
    private RowLocator _ownedMapLocator;
    private ImageId? _ownedMapImage;
    private ulong _serial;
    private PrivateOverlay? _overlay;

    /// <param name="source">The pages the tree is read from: the committed images, or a Workspace's overlay (rf2n, hm8k).</param>
    public IndexNavigator(PageSource source, FormatDescriptor d, PhysicalIndex index, uint tableDefPage)
    {
        _source = source;
        _d = d;
        Index = index;
        _owner = tableDefPage;
    }

    public PhysicalIndex Index { get; }

    public TraversalFailure? LastFailure { get; private set; }

    /// <summary>Index pages decoded (each page once per navigator while kept).</summary>
    public long PageDecodes { get; private set; }

    /// <summary>The first entry at or after the bound, or null at the end of the index.</summary>
    public IndexPosition? LowerBound(KeyBound bound)
    {
        LastFailure = null;
        uint page = Index.RootPage;
        var seen = new VisitedSet<uint>(stackalloc uint[DescentBudget]);
        while (true)
        {
            if (!seen.Add(page))
            {
                return Fail($"index {Index.Number}: descent revisits page {page} or exceeds {DescentBudget} pages", page);
            }
            if (Page(page) is not { } p)
            {
                return null;
            }
            int first = FirstAdmitted(p, bound);
            if (p.IsLeaf)
            {
                return first < p.Count ? At(page, first, p) : NextFrom(page, p);
            }
            uint? child = first < p.Count ? p.Entry(first).ChildPage : null;
            child ??= p.TailChild != 0 ? p.TailChild : p.Count > 0 ? p.Entry(p.Count - 1).ChildPage : null;
            if (child is not uint next || next == 0)
            {
                return Fail($"index {Index.Number}: interior page {page} has no child to descend to", page);
            }
            page = next;
        }
    }

    /// <summary>
    /// The first entry of a page the bound admits, or the entry count when it admits none: a binary search, since the
    /// bound is monotone in entry order (task x8d9: the linear scan over entry views made Seek slower than before).
    /// </summary>
    private static int FirstAdmitted(IndexPage p, KeyBound bound)
    {
        int low = 0, high = p.Count;
        while (low < high)
        {
            int mid = low + ((high - low) / 2);
            if (bound.Admits(p.Entry(mid).Key))
            {
                high = mid;
            }
            else
            {
                low = mid + 1;
            }
        }
        return low;
    }

    public IndexPosition? First() => LowerBound(KeyBound.Low(default));

    /// <summary>The last entry of the index: the rightmost descent (tail child, else the last stored child).</summary>
    public IndexPosition? Last()
    {
        LastFailure = null;
        uint page = Index.RootPage;
        var seen = new VisitedSet<uint>(stackalloc uint[DescentBudget]);
        while (true)
        {
            if (!seen.Add(page))
            {
                return Fail($"index {Index.Number}: descent revisits page {page}", page);
            }
            if (Page(page) is not { } p)
            {
                return null;
            }
            if (p.IsLeaf)
            {
                return p.Count > 0 ? At(page, p.Count - 1, p) : PreviousFrom(page, p);
            }
            uint next = p.TailChild != 0 ? p.TailChild : p.Count > 0 ? p.Entry(p.Count - 1).ChildPage ?? 0 : 0;
            if (next == 0)
            {
                return Fail($"index {Index.Number}: interior page {page} has no child", page);
            }
            page = next;
        }
    }

    public IndexPosition? Next(IndexPosition at)
    {
        LastFailure = null;
        if (Leaf(at.Leaf) is not { } p)
        {
            return null;
        }
        return at.Ordinal >= -1 && at.Ordinal < p.Count - 1 ? At(at.Leaf, at.Ordinal + 1, p) : NextFrom(at.Leaf, p);
    }

    /// <summary>The entry that now sits at <paramref name="deleted"/>'s ordinal (or on the next leaf) after that entry was removed.</summary>
    public IndexPosition? AtOrAfter(IndexPosition deleted)
    {
        LastFailure = null;
        if (Leaf(deleted.Leaf) is not { } p)
        {
            return null;
        }
        return deleted.Ordinal >= 0 && deleted.Ordinal < p.Count ? At(deleted.Leaf, deleted.Ordinal, p) : NextFrom(deleted.Leaf, p);
    }

    /// <summary>The entry before <paramref name="deleted"/>'s ordinal (clamped to the leaf's current count) after that entry was removed.</summary>
    public IndexPosition? BeforeDeleted(IndexPosition deleted)
    {
        LastFailure = null;
        if (Leaf(deleted.Leaf) is not { } p)
        {
            return null;
        }
        int ordinal = Math.Min(deleted.Ordinal, p.Count);
        return ordinal > 0 ? At(deleted.Leaf, ordinal - 1, p) : PreviousFrom(deleted.Leaf, p);
    }

    public IndexPosition? Previous(IndexPosition at)
    {
        LastFailure = null;
        if (Leaf(at.Leaf) is not { } p)
        {
            return null;
        }
        int ordinal = Math.Min(at.Ordinal, p.Count);
        return ordinal > 0 ? At(at.Leaf, ordinal - 1, p) : PreviousFrom(at.Leaf, p);
    }

    /// <summary>The entry before a lower-bound result (the last entry when the bound is past the end), or null.</summary>
    public IndexPosition? Before(IndexPosition? lowerBound) => lowerBound is { } p ? Previous(p) : Last();

    /// <summary>Whether the key of the entry at a position starts with the bound's key (an equal group), without copying it.</summary>
    public bool KeyMatches(IndexPosition at, KeyBound bound)
    {
        LastFailure = null;
        return Leaf(at.Leaf) is { } p && at.Ordinal >= 0 && at.Ordinal < p.Count && bound.Matches(p.Entry(at.Ordinal).Key);
    }

    /// <summary>Whether the entry key at <paramref name="at"/> satisfies <paramref name="bound"/> (prefix-aware, zero allocation).</summary>
    public bool IsAtOrAfter(IndexPosition at, KeyBound bound)
    {
        LastFailure = null;
        return Leaf(at.Leaf) is { } p && at.Ordinal >= 0 && at.Ordinal < p.Count && bound.Admits(p.Entry(at.Ordinal).Key);
    }

    /// <summary>Compare the full user-key bytes at <paramref name="at"/> against <paramref name="key"/>, or null if invalid.</summary>
    public int? CompareKey(IndexPosition at, ReadOnlySpan<byte> key)
    {
        LastFailure = null;
        if (Leaf(at.Leaf) is not { } p || at.Ordinal < 0 || at.Ordinal >= p.Count)
        {
            return null;
        }
        IndexKeyView entryKey = p.Entry(at.Ordinal).Key;
        int cut = Math.Min(entryKey.Length, key.Length);
        int c = entryKey.ComparePrefix(key, cut);
        return c != 0 ? c : entryKey.Length.CompareTo(key.Length);
    }

    /// <summary>The stored user-key bytes of the entry at a position, copied (for checks against the encoder: R-SORT-3), or null.</summary>
    public byte[]? KeyBytes(IndexPosition at)
    {
        LastFailure = null;
        return Leaf(at.Leaf) is { } p && at.Ordinal >= 0 && at.Ordinal < p.Count
            ? p.Entry(at.Ordinal).Key.ToArray()
            : null;
    }

    /// <summary>Copy the stored user-key bytes at <paramref name="at"/> into a reusable buffer without steady-state allocation.</summary>
    public bool TryCopyKeyBytes(IndexPosition at, ref byte[] buffer, out int length)
    {
        LastFailure = null;
        if (Leaf(at.Leaf) is not { } p || at.Ordinal < 0 || at.Ordinal >= p.Count)
        {
            length = 0;
            return false;
        }
        IndexKeyView key = p.Entry(at.Ordinal).Key;
        length = key.Length;
        if (buffer.Length < length)
        {
            buffer = new byte[length];
        }
        key.CopyTo(buffer);
        return true;
    }

    /// <summary>Whether the entry at <paramref name="at"/> still carries exact key bytes <paramref name="key"/>.</summary>
    public bool KeyEquals(IndexPosition at, ReadOnlySpan<byte> key)
    {
        LastFailure = null;
        return Leaf(at.Leaf) is { } p && at.Ordinal >= 0 && at.Ordinal < p.Count && p.Entry(at.Ordinal).Key.SequenceEqual(key);
    }

    /// <summary>
    /// First entry after a position whose row was deleted or whose key changed (r-def-cursor-dao/delete-by-other-cursor-current-row,
    /// r-cursor-1/id-key-change): keeps duplicate-key ordinal order when a duplicate of <paramref name="oldKey"/> shifted into
    /// <paramref name="oldPos"/>, otherwise seeks strictly past <paramref name="oldKey"/>. Falls back cleanly from
    /// <see cref="PhysicalIndex.RootPage"/> when <paramref name="oldPos"/>'s leaf was promoted to interior or removed from
    /// <see cref="PhysicalIndex.OwnedMap"/> (BUG-CRB-089).
    /// </summary>
    public IndexPosition? NextAfterMovedOrDeleted(IndexPosition oldPos, ReadOnlySpan<byte> oldKey)
    {
        LastFailure = null;
        if (TryStaleSafeLeaf(oldPos.Leaf, out bool staleLeaf) is { } p)
        {
            IndexPosition? shifted = oldPos.Ordinal >= 0 && oldPos.Ordinal < p.Count
                ? At(oldPos.Leaf, oldPos.Ordinal, p)
                : NextFrom(oldPos.Leaf, p);
            if (shifted is { } s && KeyEquals(s, oldKey))
            {
                return s;
            }
            if (LastFailure is not null)
            {
                return null;
            }
        }
        else if (!staleLeaf && LastFailure is not null)
        {
            return null;
        }
        return LowerBound(KeyBound.After(oldKey));
    }

    /// <summary>
    /// Last entry before a position whose row was deleted or whose key changed (r-def-cursor-dao/delete-by-other-cursor-current-row,
    /// r-cursor-1/id-key-change): keeps duplicate-key ordinal order when a duplicate of <paramref name="oldKey"/> precedes
    /// <paramref name="oldPos"/>, otherwise seeks strictly before <paramref name="oldKey"/>. Falls back cleanly from
    /// <see cref="PhysicalIndex.RootPage"/> when <paramref name="oldPos"/>'s leaf was promoted to interior or removed from
    /// <see cref="PhysicalIndex.OwnedMap"/> (BUG-CRB-089).
    /// </summary>
    public IndexPosition? PreviousBeforeMovedOrDeleted(IndexPosition oldPos, ReadOnlySpan<byte> oldKey)
    {
        LastFailure = null;
        if (TryStaleSafeLeaf(oldPos.Leaf, out bool staleLeaf) is { } p)
        {
            int ordinal = Math.Min(oldPos.Ordinal, p.Count);
            IndexPosition? shifted = ordinal > 0
                ? At(oldPos.Leaf, ordinal - 1, p)
                : PreviousFrom(oldPos.Leaf, p);
            if (shifted is { } s && KeyEquals(s, oldKey))
            {
                return s;
            }
            if (LastFailure is not null)
            {
                return null;
            }
        }
        else if (!staleLeaf && LastFailure is not null)
        {
            return null;
        }
        return Before(LowerBound(KeyBound.Low(oldKey)));
    }

    /// <summary>
    /// O(1) check whether <paramref name="at"/> still names its row on a live owned leaf, without falling back to a full
    /// linear scan (Wave 5: ISAM-01/FMT-03).
    /// </summary>
    public IndexPosition? TryRevalidateInPlace(IndexPosition at)
    {
        LastFailure = null;
        if (TryStaleSafeLeaf(at.Leaf, out _) is { } p && at.Ordinal >= 0 && at.Ordinal < p.Count)
        {
            IndexEntryView e = p.Entry(at.Ordinal);
            if (e.DataPage == at.Row.Page && e.RowSlot == at.Row.Row)
            {
                return at;
            }
        }
        return null;
    }

    /// <summary>
    /// Exact O(log N) B-tree lookup for the entry carrying user key <paramref name="key"/> and row locator
    /// <paramref name="row"/>, descending interior and leaf pages by serialized <c>(Key || DataPage || RowSlot)</c>
    /// order (Wave 5: ISAM-01/ISAM-10/ISAM-12/SQL-12). Validates physical ownership of the target leaf and falls back
    /// to a cycle-bounded scan of the <paramref name="key"/> equal range if duplicate entries are not strictly ordered
    /// by row locator.
    /// </summary>
    public IndexPosition? FindEntry(ReadOnlySpan<byte> key, RowId row)
    {
        LastFailure = null;
        uint page = Index.RootPage;
        var seen = new VisitedSet<uint>(stackalloc uint[DescentBudget]);
        while (true)
        {
            if (!seen.Add(page))
            {
                return Fail($"index {Index.Number}: descent revisits page {page} or exceeds {DescentBudget} pages", page);
            }
            if (Page(page) is not { } p)
            {
                return null;
            }
            int first = FirstEntryAtOrAfter(p, key, row);
            if (p.IsLeaf)
            {
                if (first < p.Count)
                {
                    IndexEntryView e = p.Entry(first);
                    if (e.DataPage == row.Page && e.RowSlot == row.Row && e.Key.SequenceEqual(key))
                    {
                        // Validate physical index ownership via Leaf() before accepting the direct hit.
                        if (Leaf(page) is not { } ownedLeaf)
                        {
                            return null;
                        }
                        return At(page, first, ownedLeaf);
                    }
                }
                break;
            }
            uint? child = first < p.Count ? p.Entry(first).ChildPage : null;
            child ??= p.TailChild != 0 ? p.TailChild : p.Count > 0 ? p.Entry(p.Count - 1).ChildPage : null;
            if (child is not uint next || next == 0)
            {
                return Fail($"index {Index.Number}: interior page {page} has no child to descend to", page);
            }
            page = next;
        }
        // Fallback: bounded scan of the equal-key range from LowerBound(Low(key)) in case an interior fence or leaf
        // did not order duplicate keys strictly by serialized entry bytes.
        KeyBound low = KeyBound.Low(key);
        IndexPosition? at = LowerBound(low);
        if (at is not { } firstPos)
        {
            return null;
        }
        var cycle = new BrentCycleDetector(firstPos.Leaf, PeerWalkBudget);
        for (IndexPosition? cur = firstPos; cur is { } p && KeyMatches(p, low); cur = Next(p, ref cycle))
        {
            if (p.Row == row && KeyEquals(p, key))
            {
                return p;
            }
        }
        return null;
    }

    /// <summary>
    /// Collect every entry whose key matches <paramref name="prefix"/> (either exact full-key equality when
    /// <paramref name="exactKey"/> is true, or prefix range <c>[Low(prefix), After(prefix))</c> when false),
    /// enforcing O(1)-memory Brent cycle detection and <see cref="PeerWalkBudget"/> across EVERY physical leaf
    /// transition (including empty leaves) so cyclic peer links fail with a typed <see cref="LastFailure"/>
    /// instead of looping indefinitely (T-IDX-24, A-04 §6.3; W-01/perf Wave 8).
    /// </summary>
    public bool TryCollectPrefix(
        ReadOnlySpan<byte> prefix,
        List<RowId> results,
        bool exactKey,
        RowId? excludeSelf,
        bool stopAfterFirst,
        out bool hitSelf) =>
        TryCollectPrefix(prefix, results, exactKey, excludeSelf, stopAfterFirst, int.MaxValue, out hitSelf, out _);

    /// <summary>
    /// Bounded overload of <see cref="TryCollectPrefix(ReadOnlySpan{byte}, List{RowId}, bool, RowId?, bool, out bool)"/>
    /// that stops cleanly and sets <paramref name="exceededLimit"/> when matching entries exceed <paramref name="maxResults"/>
    /// so bulk callers can fall back to chunked scans without unbounded contiguous allocations (A-04 §6.5, M4).
    /// </summary>
    public bool TryCollectPrefix(
        ReadOnlySpan<byte> prefix,
        List<RowId> results,
        bool exactKey,
        RowId? excludeSelf,
        bool stopAfterFirst,
        int maxResults,
        out bool hitSelf,
        out bool exceededLimit)
    {
        hitSelf = false;
        exceededLimit = false;
        LastFailure = null;
        KeyBound stopBound = exactKey ? default : KeyBound.After(prefix);
        IndexPosition? pos = LowerBound(KeyBound.Low(prefix));
        if (LastFailure is not null)
        {
            return false;
        }
        if (pos is not { } firstPos)
        {
            return true;
        }
        var cycle = new BrentCycleDetector(firstPos.Leaf, PeerWalkBudget);
        while (pos is { } at)
        {
            if (exactKey)
            {
                int? cmp = CompareKey(at, prefix);
                if (cmp is null)
                {
                    return LastFailure is null;
                }
                if (cmp.Value != 0)
                {
                    break;
                }
            }
            else if (IsAtOrAfter(at, stopBound) || LastFailure is not null)
            {
                return LastFailure is null;
            }

            if (excludeSelf is { } selfRow && at.Row == selfRow)
            {
                hitSelf = true;
            }
            else
            {
                if (results.Count >= maxResults)
                {
                    exceededLimit = true;
                    return true;
                }
                results.Add(at.Row);
                if (stopAfterFirst)
                {
                    break;
                }
            }
            pos = Next(at, ref cycle);
            if (LastFailure is not null)
            {
                return false;
            }
        }
        return true;
    }

    private static int FirstEntryAtOrAfter(IndexPage p, ReadOnlySpan<byte> key, RowId row)
    {
        int low = 0, high = p.Count;
        while (low < high)
        {
            int mid = low + ((high - low) / 2);
            if (CompareEntryTarget(p.Entry(mid), key, row, p.IsLeaf) >= 0)
            {
                high = mid;
            }
            else
            {
                low = mid + 1;
            }
        }
        return low;
    }

    private static int CompareEntryTarget(IndexEntryView e, ReadOnlySpan<byte> key, RowId row, bool isLeaf)
    {
        // On interior pages of unique indexes, high-fence entries may carry a zero row trailer (0, 0);
        // treat an exact-key zero-trailer fence as >= target so binary search descends into that child.
        if (!isLeaf && e.DataPage == 0 && e.RowSlot == 0 && e.Key.SequenceEqual(key))
        {
            return 0;
        }
        // Compare serialized full entry bytes [Key || DataPage_BE3 || RowSlot] to match physical leaf/interior ordering
        // even for prefix-ambiguous Binary encodings (e.g. empty Binary vs Binary [00]).
        int eKeyLen = e.Key.Length;
        int tKeyLen = key.Length;
        int eTotal = eKeyLen + 4;
        int tTotal = tKeyLen + 4;
        int common = Math.Min(eTotal, tTotal);
        int keyCommon = Math.Min(eKeyLen, tKeyLen);
        int c = e.Key.ComparePrefix(key, keyCommon);
        if (c != 0)
        {
            return c;
        }
        for (int i = keyCommon; i < common; i++)
        {
            byte eb = GetEntryByte(e, eKeyLen, i);
            byte tb = GetTargetByte(key, tKeyLen, row, i);
            if (eb != tb)
            {
                return eb.CompareTo(tb);
            }
        }
        return eTotal.CompareTo(tTotal);
    }

    private static byte GetEntryByte(IndexEntryView e, int keyLen, int index)
    {
        if (index < keyLen)
        {
            IndexKeyView k = e.Key;
            return index < k.Head.Length ? k.Head[index] : k.Tail[index - k.Head.Length];
        }
        return (index - keyLen) switch
        {
            0 => (byte)(e.DataPage >> 16),
            1 => (byte)(e.DataPage >> 8),
            2 => (byte)e.DataPage,
            _ => e.RowSlot,
        };
    }

    private static byte GetTargetByte(ReadOnlySpan<byte> key, int keyLen, RowId row, int index)
    {
        if (index < keyLen)
        {
            return key[index];
        }
        return (index - keyLen) switch
        {
            0 => (byte)(row.Page >> 16),
            1 => (byte)(row.Page >> 8),
            2 => (byte)row.Page,
            _ => row.Row,
        };
    }

    /// <summary>
    /// The entry naming this row, by walking the leaves in order (used when the current row moves to another index or a
    /// bookmark is assigned). Linear in the index size: a key-directed find needs every column's encoder, Text included.
    /// </summary>
    public IndexPosition? Find(RowId row)
    {
        for (IndexPosition? at = First(); at is { } p; at = Next(p))
        {
            if (p.Row == row)
            {
                return p;
            }
        }
        return null;
    }

    /// <summary>
    /// Locate a row's leaf ordinal (0-based in peer order), entry ordinal within that leaf,
    /// entry count on that leaf, and total leaf page count (<c>N_leaves</c>).
    /// </summary>
    public bool TryGetLeafPosition(RowId row, IndexPosition? hint, out int leafOrdinal, out int entryOrdinal, out int leafEntryCount, out int leafCount)
    {
        leafOrdinal = 0;
        entryOrdinal = 0;
        leafEntryCount = 0;
        leafCount = 0;
        LastFailure = null;
        IndexPosition? target = hint is { } h ? Revalidate(h) : Find(row);
        if (target is not { } pos)
        {
            return false;
        }
        uint? first = LeftmostLeaf();
        if (first is not uint leaf)
        {
            return false;
        }
        var cycle = new BrentCycleDetector(leaf, PeerWalkBudget);
        while (leaf != 0)
        {
            if (Leaf(leaf) is not { } p)
            {
                return false;
            }
            if (leaf == pos.Leaf)
            {
                leafOrdinal = leafCount;
                entryOrdinal = pos.Ordinal;
                leafEntryCount = p.Count;
            }
            leafCount++;
            uint next = p.NextPeer;
            if (next != 0 && !cycle.Advance(next))
            {
                Fail($"index {Index.Number}: leaf peer cycle at page {next}", next);
                return false;
            }
            leaf = next;
        }
        return leafEntryCount > 0;
    }

    /// <summary>Count the leaf pages in peer order from the leftmost leaf.</summary>
    public bool TryGetLeafCount(out int leafCount)
    {
        leafCount = 0;
        LastFailure = null;
        uint? first = LeftmostLeaf();
        if (first is not uint leaf)
        {
            return false;
        }
        var cycle = new BrentCycleDetector(leaf, PeerWalkBudget);
        while (leaf != 0)
        {
            if (Leaf(leaf) is not { } p)
            {
                return false;
            }
            leafCount++;
            uint next = p.NextPeer;
            if (next != 0 && !cycle.Advance(next))
            {
                Fail($"index {Index.Number}: leaf peer cycle at page {next}", next);
                return false;
            }
            leaf = next;
        }
        return leafCount > 0;
    }

    /// <summary>
    /// Land on a 24-bit fixed-point leaf position (<paramref name="leafOrdinal"/>, <paramref name="rem24"/>)
    /// (R-CURSOR-1 CUR-POP, <c>evidence/r-q90-ready-gate/percent-position-multileaf-index-accdb</c> <c>a9f9988558.a1</c>
    /// and <c>evidence/r-q55-cat-pct/pct-sparse-and-indexed</c> <c>DL.IX_K</c>):
    /// leaf <c>k = leafOrdinal</c>, ordinal <c>min((rem24 * (2 * l + 1)) &gt;&gt; 25, l - 1)</c> on leaf <c>k</c>,
    /// skipping empty leaves if any.
    /// </summary>
    public IndexPosition? AtLeafPosition24(int leafOrdinal, long rem24)
    {
        LastFailure = null;
        int k = Math.Max(leafOrdinal, 0);
        long rem = Math.Clamp(rem24, 0L, 0xFFFFFFL);
        uint? first = LeftmostLeaf();
        if (first is not uint leaf)
        {
            return null;
        }
        var cycle = new BrentCycleDetector(leaf, PeerWalkBudget);
        int idx = 0;
        IndexPage? lastNonEmptyPage = null;
        uint lastNonEmptyLeaf = 0;
        while (leaf != 0)
        {
            if (Leaf(leaf) is not { } p)
            {
                return null;
            }
            if (p.Count > 0)
            {
                lastNonEmptyPage = p;
                lastNonEmptyLeaf = leaf;
            }
            if (idx == k)
            {
                if (p.Count > 0)
                {
                    int ord = Math.Clamp((int)((rem * ((2L * p.Count) + 1L)) >> 25), 0, p.Count - 1);
                    return At(leaf, ord, p);
                }
                return NextFrom(leaf, p) ?? (lastNonEmptyPage is not null ? At(lastNonEmptyLeaf, lastNonEmptyPage.Count - 1, lastNonEmptyPage) : null);
            }
            idx++;
            uint next = p.NextPeer;
            if (next != 0 && !cycle.Advance(next))
            {
                return Fail($"index {Index.Number}: leaf peer cycle at page {next}", next);
            }
            leaf = next;
        }
        return lastNonEmptyPage is not null ? At(lastNonEmptyLeaf, lastNonEmptyPage.Count - 1, lastNonEmptyPage) : null;
    }

    private uint? LeftmostLeaf()
    {
        uint page = Index.RootPage;
        var seen = new VisitedSet<uint>(stackalloc uint[DescentBudget]);
        while (true)
        {
            if (!seen.Add(page))
            {
                Fail($"index {Index.Number}: descent revisits page {page} or exceeds {DescentBudget} pages", page);
                return null;
            }
            if (Page(page) is not { } p)
            {
                return null;
            }
            if (p.IsLeaf)
            {
                return page;
            }
            uint? child = p.Count > 0 ? p.Entry(0).ChildPage : null;
            child ??= p.TailChild != 0 ? p.TailChild : null;
            if (child is not uint next || next == 0)
            {
                Fail($"index {Index.Number}: interior page {page} has no child to descend to", page);
                return null;
            }
            page = next;
        }
    }

    private IndexPosition? Next(IndexPosition at, ref BrentCycleDetector cycle)
    {
        LastFailure = null;
        if (Leaf(at.Leaf) is not { } p)
        {
            return null;
        }
        return at.Ordinal >= -1 && at.Ordinal < p.Count - 1 ? At(at.Leaf, at.Ordinal + 1, p) : NextFrom(p, ref cycle);
    }

    private IndexPosition? NextFrom(uint leaf, IndexPage p)
    {
        var cycle = new BrentCycleDetector(leaf, PeerWalkBudget);
        return NextFrom(p, ref cycle);
    }

    private IndexPosition? NextFrom(IndexPage p, ref BrentCycleDetector cycle)
    {
        for (uint next = p.NextPeer; next != 0; next = p.NextPeer)
        {
            if (!cycle.Advance(next))
            {
                return Fail($"index {Index.Number}: leaf peer cycle at page {next}", next);
            }
            if (Leaf(next) is not { } q)
            {
                return null;
            }
            if (q.Count > 0)
            {
                return At(next, 0, q);
            }
            p = q;
        }
        return null;
    }

    private IndexPosition? PreviousFrom(uint leaf, IndexPage p)
    {
        var cycle = new BrentCycleDetector(leaf, PeerWalkBudget);
        for (uint previous = p.PreviousPeer; previous != 0; previous = p.PreviousPeer)
        {
            if (!cycle.Advance(previous))
            {
                return Fail($"index {Index.Number}: leaf peer cycle at page {previous}", previous);
            }
            if (Leaf(previous) is not { } q)
            {
                return null;
            }
            if (q.Count > 0)
            {
                return At(previous, q.Count - 1, q);
            }
            p = q;
        }
        return null;
    }

    // A-04 §§4.1, 6.3 (P4, T-LARGE-13): scale peer-walk budget to the full 64 GiB (16,777,216-page) address space
    // using O(1)-memory Brent cycle detection so multi-million-leaf walks never spill a 64 MiB VisitedSet.
    private const int PeerWalkBudget = (int)LargeFileMode.LargeFileMaxPages;

    private struct BrentCycleDetector(uint start, int budget)
    {
        private uint _tortoise = start;
        private int _power = 1;
        private int _stepInPower;
        private int _steps = 1;
        private readonly int _budget = budget;

        public bool Advance(uint next)
        {
            if (next == _tortoise || ++_steps > _budget)
            {
                return false;
            }
            if (++_stepInPower == _power)
            {
                _tortoise = next;
                _power <<= 1;
                _stepInPower = 0;
            }
            return true;
        }
    }

    private static IndexPosition At(uint leaf, int ordinal, IndexPage p)
    {
        IndexEntryView e = p.Entry(ordinal);
        return new(leaf, ordinal, new RowId(e.DataPage, e.RowSlot));
    }

    /// <summary>
    /// <paramref name="at"/> if its entry still names its row on a live owned leaf, else the row's entry found again
    /// from <see cref="PhysicalIndex.RootPage"/> (a publication moved it within its leaf, promoted the leaf to an
    /// interior root via SplitRoot, or unlinked/collapsed the leaf out of <see cref="PhysicalIndex.OwnedMap"/>:
    /// W-05/same-width-mutation, BUG-CRB-089), or null when the index no longer holds the row.
    /// </summary>
    public IndexPosition? Revalidate(IndexPosition at)
    {
        LastFailure = null;
        if (TryStaleSafeLeaf(at.Leaf, out bool staleLeaf) is { } p && at.Ordinal >= 0 && at.Ordinal < p.Count)
        {
            IndexEntryView e = p.Entry(at.Ordinal);
            if (e.DataPage == at.Row.Page && e.RowSlot == at.Row.Row)
            {
                return at;
            }
        }
        else if (!staleLeaf && LastFailure is not null)
        {
            return null;
        }
        return Find(at.Row);
    }

    private void SyncCacheGeneration(out PrivateOverlay? overlay)
    {
        ulong serial = _source.Cache.PublishedSerial;
        overlay = _source.Overlay;
        if (serial != _serial || !ReferenceEquals(overlay, _overlay))
        {
            _decoded.Clear();
            _ownedCache.Clear();
            _validatedOwnedMap = null;
            _ownedMapLocator = default;
            _ownedMapImage = null;
            _serial = serial;
            _overlay = overlay;
        }
    }

    private bool TryCheckOwned(uint page, out TraversalFailure? failure)
    {
        failure = null;
        if (page == Index.RootPage || Index.OwnedMap.Page == 0)
        {
            return true;
        }
        RowLocator effectiveOwned = Transactions.UsageMapRelocator.ResolveEffectiveIndexOwnedMap(_owner, Index.Number, Index.OwnedMap, _source, _d);
        if (_source.HasWorkingPages)
        {
            return UsageMaps.ContainsPage(_source, _d, effectiveOwned, page, out _, out failure);
        }
        SyncCacheGeneration(out PrivateOverlay? overlay);
        if (effectiveOwned != _ownedMapLocator)
        {
            _ownedCache.Clear();
            _validatedOwnedMap = null;
            _ownedMapLocator = effectiveOwned;
            _ownedMapImage = null;
        }
        if (overlay is not null)
        {
            ImageId? currentMapImage = _source.CurrentImage(overlay, effectiveOwned.Page);
            if (currentMapImage is null || currentMapImage != _ownedMapImage)
            {
                _ownedCache.Clear();
                _validatedOwnedMap = null;
                _ownedMapImage = currentMapImage;
            }
        }
        if (_ownedCache.TryGetValue(page, out (bool Owned, uint BitmapPage, ImageId? BitmapImage) cached)
            && (overlay is null
                || cached.BitmapPage == 0
                || (_source.CurrentImage(overlay, cached.BitmapPage) is { } curBmp && curBmp == cached.BitmapImage)))
        {
            return cached.Owned;
        }
        if (_validatedOwnedMap is null)
        {
            _validatedOwnedMap = UsageMaps.ReadValidated(_source, _d, effectiveOwned, pageCount: null, out failure);
            if (_validatedOwnedMap is null)
            {
                return false;
            }
        }
        bool owned = _validatedOwnedMap.ContainsPage(_source, _d, page, out uint bitmapPage, out failure);
        if (failure is not null)
        {
            return false;
        }
        if (_ownedCache.Count >= DecodedPageLimit)
        {
            _ownedCache.Clear();
        }
        ImageId? bmpImg = overlay is not null && bitmapPage != 0 ? _source.CurrentImage(overlay, bitmapPage) : null;
        _ownedCache[page] = (owned, bitmapPage, bmpImg);
        return owned;
    }

    private IndexPage? TryStaleSafeLeaf(uint page, out bool staleLeaf)
    {
        staleLeaf = false;
        if (!TryCheckOwned(page, out TraversalFailure? ownerFailure))
        {
            if (ownerFailure is not null)
            {
                LastFailure = ownerFailure;
                return null;
            }
            staleLeaf = true;
            return null;
        }
        if (Page(page) is not { } p)
        {
            return null;
        }
        if (!p.IsLeaf)
        {
            staleLeaf = true;
            return null;
        }
        return p;
    }

    private IndexPage? Leaf(uint page)
    {
        if (!TryCheckOwned(page, out TraversalFailure? ownerFailure))
        {
            if (ownerFailure is not null)
            {
                LastFailure = ownerFailure;
            }
            else
            {
                Fail($"index {Index.Number}: page {page} is not in index owned map", page);
            }
            return null;
        }
        if (Page(page) is not { } p)
        {
            return null;
        }
        if (!p.IsLeaf)
        {
            Fail($"index {Index.Number}: page {page} is an interior page, expected leaf", page);
            return null;
        }
        return p;
    }

    private IndexPage? Page(uint page)
    {
        if (_source.TryGetWorkingPage(page, out byte[]? workingBytes))
        {
            IndexPage? workingDecoded = IndexPages.Decode(workingBytes!, _d, out string? workingFailure);
            if (workingDecoded is null)
            {
                Fail($"index page {page}: {workingFailure}", page);
                return null;
            }
            if (workingDecoded.Owner != _owner)
            {
                Fail($"index page {page} is owned by TableDef {workingDecoded.Owner}, not {_owner}", page);
                return null;
            }
            PageDecodes++;
            return workingDecoded;
        }
        // A publication or overlay transition may have changed any page this navigator decoded (W-05/same-width-mutation,
        // task hm8k); through an overlay a private revision may too, so a kept page is used only while it is the page's
        // image in the source.
        SyncCacheGeneration(out PrivateOverlay? overlay);
        if (_decoded.TryGetValue(page, out (ImageId Image, IndexPage Page) kept)
            && (overlay is null || _source.CurrentImage(overlay, page) == kept.Image))
        {
            return kept.Page;
        }
        using PinLeaseResult pin = overlay is not null ? overlay.PinLease(page) : _source.Cache.PinLease(page);
        if (!pin.Succeeded)
        {
            Fail($"index page {page} could not be pinned", page);
            return null;
        }
        IndexPage? decoded = IndexPages.Decode(pin.Bytes, _d, out string? failure);
        if (decoded is null)
        {
            Fail($"index page {page}: {failure}", page);
            return null;
        }
        if (decoded.Owner != _owner)
        {
            Fail($"index page {page} is owned by TableDef {decoded.Owner}, not {_owner}", page);
            return null;
        }
        PageDecodes++;
        if (_decoded.Count >= DecodedPageLimit)
        {
            _decoded.Clear();
        }
        _decoded[page] = (pin.Image, decoded);
        return decoded;
    }

    private IndexPosition? Fail(string predicate, uint page)
    {
        LastFailure = new TraversalFailure(predicate, new RowId(page, 0));
        return null;
    }
}