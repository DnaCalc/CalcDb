namespace CalcDb.Format;

/// <summary>
/// Wrap-aware modular arithmetic and freshness comparisons for ACCDB / Jet 4 page-0 u16LE commit counters
/// (<c>0x0E00</c> exclusive, <c>0x0E02</c> shared RW, <c>0x0E04</c> shared RO-first; <c>H5</c>, <c>R-LARGE-1</c>
/// <c>LFM-COUNTER-WRAP</c>, <c>evidence/r-large-1/lfm-counter-wrap-accdb</c> <c>50a4cdfd93.a1</c>).
/// <para>
/// ACCDB commit counters advance linearly through <c>0x0000..0xFFFF</c> and then wrap <c>0xFFFF -&gt; 0x0100</c>
/// (skipping <c>0x0000..0x00FF</c>, cyclic period <c>65,280</c>). Freshness checks therefore use equality/inequality
/// (<see cref="HasChanged"/>) and modular wrap distance (<see cref="AdvanceDistance"/>) rather than raw
/// <c>&lt;</c>/<c>&gt;</c> ordering so a wrapped counter <c>0x0100</c> is never treated as older than <c>0xFFFF</c>.
/// </para>
/// </summary>
public static class CommitCounterMath
{
    /// <summary>Base epoch written when an ACCDB u16LE commit counter wraps past <see cref="ushort.MaxValue"/> (<c>0x0100</c>).</summary>
    public const ushort WrapEpoch = DatabaseHeader.CommitCounterWrapEpoch;

    /// <summary>Cyclic period of an ACCDB page-0 commit counter once it reaches <see cref="WrapEpoch"/> (<c>65,280 = 0x10000 - 0x0100</c>).</summary>
    public const int WrapPeriod = 0x10000 - WrapEpoch;

    /// <summary>Next ACCDB commit-counter value after <paramref name="current"/> (<c>0xFFFF -&gt; 0x0100</c>).</summary>
    public static ushort NextAccdb(ushort current) =>
        current == ushort.MaxValue ? WrapEpoch : (ushort)(current + 1);

    /// <summary>True when <paramref name="current"/> differs from <paramref name="previous"/> (wrap-safe freshness check).</summary>
    public static bool HasChanged(ushort previous, ushort current) =>
        previous != current;

    /// <summary>
    /// Compute the forward ACCDB step count from <paramref name="previous"/> to <paramref name="current"/>.
    /// Returns <see langword="true"/> for:
    /// <list type="bullet">
    ///   <item><c>previous == current</c> (<c>steps = 0</c>);</item>
    ///   <item>both values in the cyclic ring <c>[0x0100, 0xFFFF]</c> (modular distance modulo <see cref="WrapPeriod"/>,
    ///     so <c>0xFFFF -&gt; 0x0100</c> is <c>1</c> and <c>0xFFFE -&gt; 0x0101</c> is <c>3</c>);</item>
    ///   <item>pre-wrap ramp-up <c>previous &lt; 0x0100</c> and <c>current &gt; previous</c> (linear distance).</item>
    /// </list>
    /// Returns <see langword="false"/> if <paramref name="current"/> lies in the unreachable pre-wrap band
    /// <c>[0x0000, 0x00FF]</c> behind <paramref name="previous"/> (e.g., external file replacement or reset);
    /// callers checking freshness must still treat <see cref="HasChanged"/> as stale.
    /// </summary>
    public static bool TryAdvanceDistance(ushort previous, ushort current, out int steps)
    {
        if (previous == current)
        {
            steps = 0;
            return true;
        }
        if (previous >= WrapEpoch && current >= WrapEpoch)
        {
            steps = current > previous
                ? current - previous
                : WrapPeriod - (previous - current);
            return true;
        }
        if (previous < WrapEpoch && current > previous)
        {
            steps = current - previous;
            return true;
        }
        steps = 0;
        return false;
    }

    /// <summary>
    /// Compute the forward ACCDB step count from <paramref name="previous"/> to <paramref name="current"/> over
    /// <c>[0x0100, 0xFFFF]</c> (period <c>65,280</c>) or pre-wrap ramp-up <c>[0x0000, 0x00FF]</c>.
    /// Throws <see cref="ArgumentOutOfRangeException"/> if <paramref name="current"/> is in the unreachable pre-wrap
    /// band behind <paramref name="previous"/>.
    /// </summary>
    public static int AdvanceDistance(ushort previous, ushort current)
    {
        if (!TryAdvanceDistance(previous, current, out int steps))
        {
            throw new ArgumentOutOfRangeException(
                nameof(current),
                current,
                $"ACCDB commit counter 0x{current:X4} is unreachable by forward increments from 0x{previous:X4} (post-wrap domain is [0x{WrapEpoch:X4}, 0xFFFF], period {WrapPeriod}).");
        }
        return steps;
    }

    /// <summary>
    /// True when <paramref name="current"/> is strictly ahead of <paramref name="previous"/> within a forward modular
    /// window of at most <paramref name="maxForwardWindow"/> steps (default half the cyclic period, <c>32,640</c>).
    /// </summary>
    public static bool IsStrictlyAhead(ushort previous, ushort current, int maxForwardWindow = WrapPeriod / 2)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxForwardWindow);
        return TryAdvanceDistance(previous, current, out int steps) && steps > 0 && steps <= maxForwardWindow;
    }
}

/// <summary>
/// Snapshot of the three page-0 u16LE commit-counter slots (<c>0x0E00</c> exclusive, <c>0x0E02</c> shared RW,
/// <c>0x0E04</c> shared RO-first) used for wrap-aware peer change detection (<c>H5</c>, <c>R-LARGE-1</c>).
/// </summary>
public readonly record struct Page0CommitCounters(
    ushort Exclusive0E00,
    ushort Shared0E02,
    ushort ReadOnlyFirst0E04)
{
    /// <summary>Read all three u16LE commit-counter slots from a decoded page-0 buffer.</summary>
    public static Page0CommitCounters Read(ReadOnlySpan<byte> page0, FormatDescriptor? descriptor = null)
    {
        FormatDescriptor d = descriptor ?? FormatDescriptor.Jet4Family;
        if (page0.Length < d.PageSize)
        {
            throw new ArgumentException($"Page 0 buffer is {page0.Length} bytes, expected at least {d.PageSize}.", nameof(page0));
        }
        ushort excl = (ushort)d.Header.ExclusiveCommitCounter.Read(page0);
        ushort shared = (ushort)d.Header.CommitCounter.Read(page0);
        ushort roFirst = d.Header.ReadOnlyFirstCommitCounter is { } roRule
            ? (ushort)roRule.Read(page0)
            : (ushort)0;
        return new Page0CommitCounters(excl, shared, roFirst);
    }

    /// <summary>True if any of the three page-0 commit counter slots differs from <paramref name="other"/>.</summary>
    public bool DiffersFrom(Page0CommitCounters other) =>
        CommitCounterMath.HasChanged(other.Exclusive0E00, Exclusive0E00)
        || CommitCounterMath.HasChanged(other.Shared0E02, Shared0E02)
        || CommitCounterMath.HasChanged(other.ReadOnlyFirst0E04, ReadOnlyFirst0E04);

    /// <summary>
    /// Compute the sum of forward ACCDB commit-counter advances across all three slots from <paramref name="previous"/>
    /// to this snapshot. Returns <see langword="false"/> if any slot moved into an unreachable pre-wrap value.
    /// </summary>
    public bool TryTotalAdvanceDistanceFrom(Page0CommitCounters previous, out int totalSteps)
    {
        if (!CommitCounterMath.TryAdvanceDistance(previous.Exclusive0E00, Exclusive0E00, out int d0)
            || !CommitCounterMath.TryAdvanceDistance(previous.Shared0E02, Shared0E02, out int d1)
            || !CommitCounterMath.TryAdvanceDistance(previous.ReadOnlyFirst0E04, ReadOnlyFirst0E04, out int d2))
        {
            totalSteps = 0;
            return false;
        }
        totalSteps = d0 + d1 + d2;
        return true;
    }
}
