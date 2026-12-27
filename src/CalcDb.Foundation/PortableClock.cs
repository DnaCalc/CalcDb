namespace CalcDb.Foundation;

/// <summary>
/// Portable wall-clock abstraction for core CalcDb assemblies (<c>RQ-PORT-01</c>, <c>H-05</c>).
/// Core portable libraries never read <c>DateTime.Now</c>, <c>DateTime.Today</c>, or <c>DateTimeOffset.Now</c>
/// directly; instead they query <see cref="PortableClock"/> or accept an explicit <see cref="IPortableClock"/>.
/// </summary>
public interface IPortableClock
{
    /// <summary>Current local wall-clock date and time.</summary>
    DateTime LocalNow { get; }

    /// <summary>Current local calendar date (midnight).</summary>
    DateTime Today => LocalNow.Date;

    /// <summary>Current UTC timestamp.</summary>
    DateTimeOffset UtcNow { get; }
}

/// <summary>
/// Deterministic fixed <see cref="IPortableClock"/> for reproducible tests, evidence replay, and pure callers.
/// </summary>
public sealed class FixedPortableClock : IPortableClock
{
    public FixedPortableClock(DateTime localNow, DateTimeOffset? utcNow = null)
    {
        LocalNow = localNow;
        UtcNow = utcNow ?? (localNow.Kind == DateTimeKind.Local
            ? new DateTimeOffset(localNow).ToUniversalTime()
            : new DateTimeOffset(DateTime.SpecifyKind(localNow, DateTimeKind.Utc)));
    }

    public DateTime LocalNow { get; }

    public DateTime Today => LocalNow.Date;

    public DateTimeOffset UtcNow { get; }
}

/// <summary>
/// <see cref="IPortableClock"/> backed by a .NET <see cref="TimeProvider"/> (defaults to <see cref="TimeProvider.System"/>).
/// </summary>
public sealed class TimeProviderPortableClock(TimeProvider? timeProvider = null) : IPortableClock
{
    private readonly TimeProvider _provider = timeProvider ?? TimeProvider.System;

    public DateTime LocalNow => _provider.GetLocalNow().DateTime;

    public DateTime Today => LocalNow.Date;

    public DateTimeOffset UtcNow => _provider.GetUtcNow();
}

/// <summary>
/// Centralized portable clock access for core CalcDb assemblies (<c>RQ-PORT-01</c>, <c>H-05</c>).
/// Supports host-wide default injection (<see cref="SetHostDefault"/>) and async-flow-scoped deterministic
/// overrides (<see cref="Push(IPortableClock)"/> / <see cref="Push(Func{DateTime})"/>).
/// </summary>
public static class PortableClock
{
    private static readonly AsyncLocal<IPortableClock?> s_scoped = new();
    private static volatile IPortableClock s_hostDefault = new TimeProviderPortableClock(TimeProvider.System);

    /// <summary>Active clock for the current async flow, falling back to the host default clock.</summary>
    public static IPortableClock Current => s_scoped.Value ?? s_hostDefault;

    /// <summary>Current local date and time from <see cref="Current"/>.</summary>
    public static DateTime LocalNow => Current.LocalNow;

    /// <summary>Current local calendar date from <see cref="Current"/>.</summary>
    public static DateTime Today => Current.Today;

    /// <summary>Current UTC timestamp from <see cref="Current"/>.</summary>
    public static DateTimeOffset UtcNow => Current.UtcNow;

    /// <summary>Replaces the host-wide default clock used when no scoped override is active.</summary>
    public static void SetHostDefault(IPortableClock clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        s_hostDefault = clock;
    }

    /// <summary>Pushes a scoped <see cref="IPortableClock"/> override for the current async flow.</summary>
    public static IDisposable Push(IPortableClock clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        IPortableClock? prior = s_scoped.Value;
        s_scoped.Value = clock;
        return new Scope(prior);
    }

    /// <summary>Pushes a scoped local-clock delegate override for the current async flow.</summary>
    public static IDisposable Push(Func<DateTime> localNow)
    {
        ArgumentNullException.ThrowIfNull(localNow);
        return Push(new DelegatePortableClock(localNow));
    }

    private sealed class DelegatePortableClock(Func<DateTime> localNow) : IPortableClock
    {
        public DateTime LocalNow => localNow();

        public DateTime Today => localNow().Date;

        public DateTimeOffset UtcNow
        {
            get
            {
                DateTime dt = localNow();
                return dt.Kind == DateTimeKind.Local
                    ? new DateTimeOffset(dt).ToUniversalTime()
                    : new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc));
            }
        }
    }

    private sealed class Scope(IPortableClock? prior) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                s_scoped.Value = prior;
            }
        }
    }
}
