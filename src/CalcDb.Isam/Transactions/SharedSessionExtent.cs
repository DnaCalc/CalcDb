using System.Runtime.CompilerServices;

using CalcDb.Storage;

namespace CalcDb.Isam.Transactions;

/// <summary>
/// File-level in-process shared session extent keyed by <see cref="PageCache"/>
/// (<c>evidence/r-q52-ddl-make-domain/mh-twows-both-close-commit-accdb</c>).
/// <para>
/// When one <c>Workspace</c> reserves a 32-page extent on page 1 in a shared session, peer in-process
/// <c>Workspace</c>s on the same <see cref="PageCache"/> allocate from that same active session extent
/// instead of attempting a second page-1 capture while <c>firstFree</c> already reflects the owner's reserved
/// window, until the final handle's <c>PublishCloseCommit</c> frees unused bits and calls <see cref="Clear"/>.
/// </para>
/// </summary>
internal sealed class SharedSessionExtent
{
    private static readonly ConditionalWeakTable<PageCache, SharedSessionExtent> Table = new();

    private readonly object _gate = new();
    private readonly List<uint> _remaining = [];
    private readonly HashSet<uint> _consumed = [];

    /// <summary>Record or replace the active shared session extent pages for <paramref name="cache"/>.</summary>
    public static void Set(PageCache cache, IReadOnlyList<uint> pages)
    {
        SharedSessionExtent state = Table.GetOrCreateValue(cache);
        lock (state._gate)
        {
            state._remaining.Clear();
            state._remaining.AddRange(pages);
            state._consumed.Clear();
        }
    }

    /// <summary>True while <paramref name="cache"/> has unconsumed pages in its active shared session extent.</summary>
    public static bool HasActive(PageCache cache)
    {
        if (!Table.TryGetValue(cache, out SharedSessionExtent? state))
        {
            return false;
        }
        lock (state._gate)
        {
            return state._remaining.Count > 0;
        }
    }

    /// <summary>Snapshot the remaining unconsumed pages of the active shared session extent.</summary>
    public static IReadOnlyList<uint> SnapshotRemaining(PageCache cache)
    {
        if (!Table.TryGetValue(cache, out SharedSessionExtent? state))
        {
            return [];
        }
        lock (state._gate)
        {
            return state._remaining.Count > 0 ? [.. state._remaining] : [];
        }
    }

    /// <summary>
    /// Atomically verify before publication that <paramref name="consumed"/> is still available in the shared session
    /// extent for <paramref name="cache"/> (prefix order by default, or any remaining slot when
    /// <paramref name="allowNonContiguous"/> is true).
    /// </summary>
    public static bool TryValidateAvailable(
        PageCache cache,
        IReadOnlyList<uint> consumed,
        out string? failure,
        bool allowNonContiguous = false)
    {
        if (consumed.Count == 0)
        {
            failure = null;
            return true;
        }
        if (!Table.TryGetValue(cache, out SharedSessionExtent? state))
        {
            failure = "the file's shared session extent is no longer active";
            return false;
        }
        lock (state._gate)
        {
            if (consumed.Count > state._remaining.Count)
            {
                failure = "the file's shared session extent is no longer active or has fewer pages remaining";
                return false;
            }
            for (int i = 0; i < consumed.Count; i++)
            {
                if (allowNonContiguous)
                {
                    if (!state._remaining.Contains(consumed[i]))
                    {
                        failure = $"shared session extent page {consumed[i]} was already consumed by another Workspace";
                        return false;
                    }
                }
                else if (state._remaining[i] != consumed[i])
                {
                    failure = $"shared session extent page {consumed[i]} was already consumed by another Workspace (next available page is {state._remaining[i]})";
                    return false;
                }
            }
            failure = null;
            return true;
        }
    }

    /// <summary>Mark <paramref name="consumed"/> pages as allocated from the shared session extent upon publication.</summary>
    public static void Consume(PageCache cache, IReadOnlyList<uint> consumed)
    {
        if (consumed.Count == 0 || !Table.TryGetValue(cache, out SharedSessionExtent? state))
        {
            return;
        }
        lock (state._gate)
        {
            for (int i = 0; i < consumed.Count; i++)
            {
                uint page = consumed[i];
                if (state._remaining.Remove(page))
                {
                    state._consumed.Add(page);
                }
            }
        }
    }

    /// <summary>
    /// Remove rolled-back pages from <c>_remaining</c> without marking them as consumed (so subsequent reuse goes via
    /// rolled-back page tracking rather than active session extent).
    /// </summary>
    public static void Remove(PageCache cache, IReadOnlyList<uint> pages)
    {
        if (pages.Count == 0 || !Table.TryGetValue(cache, out SharedSessionExtent? state))
        {
            return;
        }
        lock (state._gate)
        {
            for (int i = 0; i < pages.Count; i++)
            {
                state._remaining.Remove(pages[i]);
            }
        }
    }

    /// <summary>
    /// Clear consumed tracking for pages explicitly released to Close via <c>ReleasedAtClose</c> (for example,
    /// <c>DeleteRelation</c> freeing an index page allocated earlier in the same session).
    /// </summary>
    public static void UnmarkConsumed(PageCache cache, IReadOnlyList<uint> pages)
    {
        if (pages.Count == 0 || !Table.TryGetValue(cache, out SharedSessionExtent? state))
        {
            return;
        }
        lock (state._gate)
        {
            for (int i = 0; i < pages.Count; i++)
            {
                state._consumed.Remove(pages[i]);
            }
        }
    }

    /// <summary>True if <paramref name="page"/> has already been consumed by any Workspace in this shared session.</summary>
    public static bool IsConsumed(PageCache cache, uint page)
    {
        if (!Table.TryGetValue(cache, out SharedSessionExtent? state))
        {
            return false;
        }
        lock (state._gate)
        {
            return state._consumed.Contains(page);
        }
    }

    /// <summary>Clear the shared session extent once the closing commit finishes on <paramref name="cache"/>.</summary>
    public static void Clear(PageCache cache)
    {
        if (!Table.TryGetValue(cache, out SharedSessionExtent? state))
        {
            return;
        }
        lock (state._gate)
        {
            state._remaining.Clear();
            state._consumed.Clear();
        }
    }
}
