using System.Numerics;

namespace CalcDb.Catalog.Repair;

/// <summary>
/// Compact flat bitset over database page numbers (<c>0..pageCount-1</c>) replacing <see cref="HashSet{T}"/>
/// page trackers during streaming damage classification and conservative repair (A-04 §6.4, <c>P6</c>, <c>T-LARGE-12</c>):
/// at the full 64 GiB ceiling (<c>16,777,216</c> pages), allocates exactly <c>262,144</c> <see cref="ulong"/> words
/// (<c>2 MiB</c>) instead of <c>&gt; 500 MiB</c> of hash-set buckets, and scans unvisited pages at 64 pages per CPU instruction.
/// </summary>
internal sealed class PageBitset
{
    /// <summary>Maximum 64-bit words required to cover the full 64 GiB (<c>16,777,216</c>-page) address space (<c>2 MiB</c>).</summary>
    public const int MaxWordsFor64GiB = 262_144;

    private readonly ulong[] _words;
    private readonly uint _capacityPages;

    public PageBitset(uint capacityPages)
    {
        _capacityPages = capacityPages;
        ulong wordCount = ((ulong)capacityPages + 63UL) / 64UL;
        _words = wordCount == 0 ? [] : new ulong[checked((int)wordCount)];
    }

    public uint CapacityPages => _capacityPages;

    public int WordCount => _words.Length;

    public bool Test(uint page)
    {
        if (page >= _capacityPages)
        {
            return false;
        }
        return (_words[page >> 6] & (1UL << (int)(page & 63))) != 0;
    }

    public void Set(uint page)
    {
        if (page >= _capacityPages)
        {
            return;
        }
        _words[page >> 6] |= 1UL << (int)(page & 63);
    }

    public bool TryAdd(uint page)
    {
        if (page >= _capacityPages)
        {
            return false;
        }
        int wordIdx = (int)(page >> 6);
        ulong mask = 1UL << (int)(page & 63);
        ulong prev = _words[wordIdx];
        if ((prev & mask) != 0)
        {
            return false;
        }
        _words[wordIdx] = prev | mask;
        return true;
    }

    public ulong GetWord(int wordIndex) => _words[wordIndex];

    public long CountSet()
    {
        long total = 0;
        ulong[] words = _words;
        for (int i = 0; i < words.Length; i++)
        {
            total += BitOperations.PopCount(words[i]);
        }
        return total;
    }

    /// <summary>
    /// Enumerate every page in <c>[startPage, capacityPages)</c> that is NOT set in this bitset and NOT set in
    /// <paramref name="excludeA"/> (and optional <paramref name="excludeB"/>), skipping 64 excluded pages per word.
    /// </summary>
    public IEnumerable<uint> EnumerateUnsetNotIn(uint startPage, PageBitset excludeA, PageBitset? excludeB = null)
    {
        if (startPage >= _capacityPages)
        {
            yield break;
        }
        int firstWord = (int)(startPage >> 6);
        int wordCount = _words.Length;
        for (int w = firstWord; w < wordCount; w++)
        {
            ulong excluded = _words[w] | excludeA._words[w];
            if (excludeB is not null)
            {
                excluded |= excludeB._words[w];
            }
            ulong candidates = ~excluded;
            if (w == firstWord)
            {
                int skipBits = (int)(startPage & 63);
                if (skipBits > 0)
                {
                    candidates &= ~((1UL << skipBits) - 1UL);
                }
            }
            if (w == wordCount - 1)
            {
                int rem = (int)(_capacityPages & 63);
                if (rem != 0)
                {
                    candidates &= (1UL << rem) - 1UL;
                }
            }
            uint wordBase = (uint)w << 6;
            while (candidates != 0)
            {
                int tz = BitOperations.TrailingZeroCount(candidates);
                yield return wordBase + (uint)tz;
                candidates &= candidates - 1UL;
            }
        }
    }
}
