using CalcDb.Foundation;

namespace CalcDb.Values.Portable;

/// <summary>
/// Portable outgoing event sink contract (W-02/portable-services; FND-EVENT, II-13 §14 F-148, T-INT-44/45, T-PLAT-01).
/// Sinks own an explicit reference count so subscription retirement and in-flight delivery frames stay independent.
/// </summary>
public interface IPortableEventSink
{
    Guid SinkIdentity { get; }
    int RefCount { get; }
    bool SupportsOutgoingInterface(Guid outgoingInterfaceId);
    int AddRef();
    int Release();
    int OnEvent(PortableConnectionPoint source, uint cookie, int dispId, IReadOnlyList<OwnedVariant> arguments);
}

/// <summary>One connection snapshot entry returned by <see cref="PortableEnumConnections"/> (<c>CONNECTDATA</c>).</summary>
public sealed class PortableConnectionData : IDisposable
{
    private int _disposed;

    internal PortableConnectionData(uint cookie, IPortableEventSink sink)
    {
        Cookie = cookie;
        Sink = sink;
    }

    public uint Cookie { get; }
    public IPortableEventSink Sink { get; }
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            Sink.Release();
        }
    }
}

/// <summary>Per-sink outcome recorded during one <see cref="PortableConnectionPoint.DeliverEvent"/> wave.</summary>
public readonly record struct PortableSinkDeliveryOutcome(uint Cookie, int HResult, bool SkippedDueToRetirement);

/// <summary>Aggregated outcome of delivering one event across all subscribed sinks on a connection point.</summary>
public sealed record PortableEventDeliveryReport(
    int DeliveredCount,
    int SkippedCount,
    IReadOnlyList<PortableSinkDeliveryOutcome> Outcomes)
{
    public bool AllSucceeded => Outcomes.All(static o => o.SkippedDueToRetirement || o.HResult >= 0);
}

/// <summary>
/// Portable <c>IConnectionPoint</c> with monotonic nonzero cookies, duplicate-Advise isolation, ordered delivery,
/// reentrant Unadvise/Advise safety outside internal latches, <c>EnumConnections</c>, and shutdown draining
/// (W-02/portable-services; FND-EVENT, II-13 §14 F-148, T-INT-44/45, T-PLAT-01).
/// </summary>
public sealed class PortableConnectionPoint
{
    private readonly Lock _gate = new();
    private readonly List<Subscription> _active = [];
    private readonly Dictionary<uint, Subscription> _byCookie = [];
    private readonly uint _maxCookie;
    private uint _nextCookie = 1;
    private bool _cookieExhausted;
    private bool _shutdown;

    public PortableConnectionPoint(
        Guid outgoingInterfaceId,
        PortableServiceProvenance provenance,
        uint maxCookie = uint.MaxValue)
    {
        if (outgoingInterfaceId == Guid.Empty)
        {
            throw new ArgumentException("Outgoing interface IID cannot be Guid.Empty.", nameof(outgoingInterfaceId));
        }
        ArgumentNullException.ThrowIfNull(provenance);
        if (maxCookie == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCookie), "Max cookie must be >= 1.");
        }

        OutgoingInterfaceId = outgoingInterfaceId;
        Provenance = provenance;
        _maxCookie = maxCookie;
    }

    public Guid OutgoingInterfaceId { get; }
    public PortableServiceProvenance Provenance { get; }

    public int ActiveSubscriptionCount
    {
        get
        {
            lock (_gate)
            {
                return _active.Count;
            }
        }
    }

    /// <summary>
    /// Subscribes <paramref name="sink"/> (<c>IConnectionPoint::Advise</c>, II-13 §14 <c>fnd-advise</c>).
    /// Verifies outgoing IID support (<c>CONNECT_E_CANNOTCONNECT</c>), issues a unique nonzero cookie (even for duplicate
    /// Advise of the same sink), refuses cookie wraparound (<c>CONNECT_E_ADVISELIMIT</c>), and performs foreign
    /// <c>AddRef</c> outside the internal table latch.
    /// </summary>
    public PortableServiceResult<uint> Advise(IPortableEventSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);

        // Query outgoing interface support and acquire subscription reference OUTSIDE internal table latch (II-13 §14).
        if (!sink.SupportsOutgoingInterface(OutgoingInterfaceId))
        {
            return PortableServiceResult.Fail<uint>(
                PortableHResults.CONNECT_E_CANNOTCONNECT,
                "ConnectionPoint.SinkInterfaceMismatch",
                $"Sink '{sink.SinkIdentity:D}' does not support outgoing interface '{OutgoingInterfaceId:D}'.");
        }

        sink.AddRef();
        bool registered = false;
        try
        {
            lock (_gate)
            {
                if (_shutdown)
                {
                    return PortableServiceResult.Fail<uint>(
                        PortableHResults.CONNECT_E_CANNOTCONNECT,
                        "ConnectionPoint.Shutdown",
                        "Connection point has been shut down and no longer accepts Advise.");
                }

                if (_cookieExhausted)
                {
                    return PortableServiceResult.Fail<uint>(
                        PortableHResults.CONNECT_E_ADVISELIMIT,
                        "ConnectionPoint.CookieLimitReached",
                        $"Connection point '{OutgoingInterfaceId:D}' reached its monotonic cookie limit ({_maxCookie}) without wrapping (II-13 §14).");
                }

                uint cookie = _nextCookie;
                if (_nextCookie == _maxCookie)
                {
                    _cookieExhausted = true;
                }
                else
                {
                    _nextCookie++;
                }

                Subscription sub = new(cookie, sink);
                _active.Add(sub);
                _byCookie.Add(cookie, sub);
                registered = true;
                return PortableServiceResult.Ok<uint>(cookie);
            }
        }
        finally
        {
            if (!registered)
            {
                SafeReleaseSink(sink);
            }
        }
    }

    /// <summary>
    /// Retires the subscription for <paramref name="cookie"/> (<c>IConnectionPoint::Unadvise</c>, II-13 §14 <c>fnd-unadvise</c>).
    /// Marks the subscription logically retired before invoking <c>sink.Release()</c> outside internal latches so
    /// reentrant callbacks never observe a retired subscription as active.
    /// </summary>
    public int Unadvise(uint cookie)
    {
        if (cookie == 0)
        {
            return PortableHResults.CONNECT_E_NOCONNECTION;
        }

        Subscription? removed;
        lock (_gate)
        {
            if (!_byCookie.Remove(cookie, out removed))
            {
                return PortableHResults.CONNECT_E_NOCONNECTION;
            }
            removed.MarkRetired();
            _active.Remove(removed);
        }

        // Foreign Release runs strictly outside the internal latch only once the last internal hold settles (II-13 §14).
        if (removed.ReleaseInternalHold())
        {
            SafeReleaseSink(removed.Sink);
        }
        return PortableHResults.S_OK;
    }

    /// <summary>
    /// Delivers an event to all currently subscribed sinks in registration order (II-13 §14 F-148, T-INT-45).
    /// Retains independent in-flight references for the selected sinks before invoking any handler so self-Unadvise
    /// or sibling-Unadvise during delivery never destroys a sink underneath its active call.
    /// </summary>
    public PortableEventDeliveryReport DeliverEvent(int dispId, IReadOnlyList<OwnedVariant> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        Subscription[] snapshot;
        lock (_gate)
        {
            if (_active.Count == 0)
            {
                return new PortableEventDeliveryReport(0, 0, []);
            }

            snapshot = [.. _active];
            foreach (Subscription sub in snapshot)
            {
                sub.AcquireInternalHold();
            }
        }

        // Internal holds keep each selected sink alive across the entire delivery wave without calling foreign AddRef
        // under the table latch (II-13 §14 F-148): self-Unadvise retires eligibility while deferring final Release
        // until this delivery wave settles.
        List<PortableSinkDeliveryOutcome> outcomes = new(snapshot.Length);
        int delivered = 0;
        int skipped = 0;

        try
        {
            for (int i = 0; i < snapshot.Length; i++)
            {
                Subscription sub = snapshot[i];
                if (sub.IsRetired)
                {
                    skipped++;
                    outcomes.Add(new PortableSinkDeliveryOutcome(sub.Cookie, PortableHResults.S_OK, SkippedDueToRetirement: true));
                    continue;
                }

                int hr;
                try
                {
                    hr = sub.Sink.OnEvent(this, sub.Cookie, dispId, arguments);
                }
                catch
                {
                    hr = PortableHResults.E_FAIL;
                }

                delivered++;
                outcomes.Add(new PortableSinkDeliveryOutcome(sub.Cookie, hr, SkippedDueToRetirement: false));
            }
        }
        finally
        {
            for (int i = snapshot.Length - 1; i >= 0; i--)
            {
                if (snapshot[i].ReleaseInternalHold())
                {
                    SafeReleaseSink(snapshot[i].Sink);
                }
            }
        }

        return new PortableEventDeliveryReport(delivered, skipped, outcomes);
    }

    /// <summary>Returns an owned <c>IEnumConnections</c>-equivalent enumerator over active subscriptions.</summary>
    public PortableEnumConnections EnumConnections()
    {
        Subscription[] subs;
        lock (_gate)
        {
            subs = [.. _active];
            for (int i = 0; i < subs.Length; i++)
            {
                subs[i].AcquireInternalHold();
            }
        }

        // Acquire independent enumerator references outside the latch while internal holds keep each sink alive.
        (uint Cookie, IPortableEventSink Sink)[] snapshot = new (uint, IPortableEventSink)[subs.Length];
        int added = 0;
        bool succeeded = false;
        try
        {
            for (int i = 0; i < subs.Length; i++)
            {
                subs[i].Sink.AddRef();
                snapshot[i] = (subs[i].Cookie, subs[i].Sink);
                added++;
            }
            succeeded = true;
        }
        finally
        {
            if (!succeeded)
            {
                for (int i = added - 1; i >= 0; i--)
                {
                    SafeReleaseSink(snapshot[i].Sink);
                }
            }

            for (int i = subs.Length - 1; i >= 0; i--)
            {
                if (subs[i].ReleaseInternalHold())
                {
                    SafeReleaseSink(subs[i].Sink);
                }
            }
        }

        return new PortableEnumConnections(snapshot, Provenance);
    }

    /// <summary>
    /// Retires all remaining subscriptions and releases their sinks outside internal latches for residual shutdown drain
    /// (II-13 §§14, 27). Returns the number of subscriptions drained.
    /// </summary>
    public int DrainForShutdown()
    {
        Subscription[] drained;
        lock (_gate)
        {
            _shutdown = true;
            drained = [.. _active];
            foreach (Subscription sub in drained)
            {
                sub.MarkRetired();
            }
            _active.Clear();
            _byCookie.Clear();
        }

        for (int i = 0; i < drained.Length; i++)
        {
            if (drained[i].ReleaseInternalHold())
            {
                SafeReleaseSink(drained[i].Sink);
            }
        }

        return drained.Length;
    }

    internal static void SafeReleaseSink(IPortableEventSink sink)
    {
        try
        {
            sink.Release();
        }
        catch
        {
            // Never allow one faulting foreign sink Release to abort remaining holds or shutdown cleanup (II-13 §14).
        }
    }

    private sealed class Subscription(uint cookie, IPortableEventSink sink)
    {
        private int _retired;
        private int _internalHolds = 1; // 1 = active table ownership; extra holds = in-flight delivery or enum snapshot.

        public uint Cookie { get; } = cookie;
        public IPortableEventSink Sink { get; } = sink;
        public bool IsRetired => Volatile.Read(ref _retired) != 0;

        public void MarkRetired() => Volatile.Write(ref _retired, 1);
        public void AcquireInternalHold() => Interlocked.Increment(ref _internalHolds);

        /// <summary>Returns <c>true</c> when the caller must perform the final <c>Sink.Release()</c> outside the lock.</summary>
        public bool ReleaseInternalHold() => Interlocked.Decrement(ref _internalHolds) == 0;
    }
}

/// <summary>Portable <c>IEnumConnections</c> (<c>Next</c>, <c>Skip</c>, <c>Reset</c>, <c>Clone</c>) with owned sink references.</summary>
public sealed class PortableEnumConnections : IDisposable
{
    private readonly SharedConnectionSnapshot _snapshot;
    private int _position;
    private int _disposed;

    internal PortableEnumConnections((uint Cookie, IPortableEventSink Sink)[] items, PortableServiceProvenance provenance)
        : this(new SharedConnectionSnapshot(items, provenance), 0)
    {
    }

    private PortableEnumConnections(SharedConnectionSnapshot snapshot, int position)
    {
        _snapshot = snapshot;
        _snapshot.AddRef();
        _position = position;
    }

    public PortableServiceProvenance Provenance => _snapshot.Provenance;
    public int Position => _position;
    public int Count => _snapshot.Items.Length;
    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public PortableServiceResult<PortableConnectionData[]> Next(int requestedCount)
    {
        if (IsDisposed)
        {
            return PortableServiceResult.Fail<PortableConnectionData[]>(
                PortableHResults.E_UNEXPECTED,
                "EnumConnections.Disposed",
                "Connection enumerator has been disposed.");
        }
        if (requestedCount < 0)
        {
            return PortableServiceResult.Fail<PortableConnectionData[]>(
                PortableHResults.E_INVALIDARG,
                "EnumConnections.NegativeCount",
                $"Requested count {requestedCount} cannot be negative.");
        }

        int remaining = Math.Max(0, _snapshot.Items.Length - _position);
        int toFetch = Math.Min(requestedCount, remaining);
        PortableConnectionData[] result = new PortableConnectionData[toFetch];
        int added = 0;
        try
        {
            for (int i = 0; i < toFetch; i++)
            {
                (uint cookie, IPortableEventSink sink) = _snapshot.Items[_position + i];
                sink.AddRef();
                result[added++] = new PortableConnectionData(cookie, sink);
            }
        }
        catch (Exception ex)
        {
            for (int i = added - 1; i >= 0; i--)
            {
                PortableConnectionPoint.SafeReleaseSink(result[i].Sink);
            }
            return PortableServiceResult.Fail<PortableConnectionData[]>(
                PortableHResults.E_FAIL,
                "EnumConnections.AddRefFailed",
                $"Sink AddRef failed during EnumConnections.Next after {added} element(s): {ex.Message}");
        }

        _position += toFetch;
        int hr = toFetch == requestedCount ? PortableHResults.S_OK : PortableHResults.S_FALSE;
        return PortableServiceResult.Ok<PortableConnectionData[]>(result, hr);
    }

    public int Skip(int count)
    {
        if (IsDisposed)
        {
            return PortableHResults.E_UNEXPECTED;
        }
        if (count < 0)
        {
            return PortableHResults.E_INVALIDARG;
        }

        int remaining = Math.Max(0, _snapshot.Items.Length - _position);
        if (count <= remaining)
        {
            _position += count;
            return PortableHResults.S_OK;
        }
        _position = _snapshot.Items.Length;
        return PortableHResults.S_FALSE;
    }

    public int Reset()
    {
        if (IsDisposed)
        {
            return PortableHResults.E_UNEXPECTED;
        }
        _position = 0;
        return PortableHResults.S_OK;
    }

    public PortableServiceResult<PortableEnumConnections> Clone()
    {
        if (IsDisposed)
        {
            return PortableServiceResult.Fail<PortableEnumConnections>(
                PortableHResults.E_UNEXPECTED,
                "EnumConnections.Disposed",
                "Cannot clone a disposed connection enumerator.");
        }
        return PortableServiceResult.Ok<PortableEnumConnections>(new PortableEnumConnections(_snapshot, _position));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _snapshot.Release();
    }

    private sealed class SharedConnectionSnapshot((uint Cookie, IPortableEventSink Sink)[] items, PortableServiceProvenance provenance)
    {
        private int _refCount;

        public (uint Cookie, IPortableEventSink Sink)[] Items { get; } = items;
        public PortableServiceProvenance Provenance { get; } = provenance;

        public void AddRef() => Interlocked.Increment(ref _refCount);

        public void Release()
        {
            if (Interlocked.Decrement(ref _refCount) == 0)
            {
                for (int i = Items.Length - 1; i >= 0; i--)
                {
                    PortableConnectionPoint.SafeReleaseSink(Items[i].Sink);
                }
            }
        }
    }
}

/// <summary>Portable <c>IEnumConnectionPoints</c> (<c>Next</c>, <c>Skip</c>, <c>Reset</c>, <c>Clone</c>).</summary>
public sealed class PortableEnumConnectionPoints : IDisposable
{
    private readonly PortableConnectionPoint[] _points;
    private int _position;
    private bool _disposed;

    internal PortableEnumConnectionPoints(PortableConnectionPoint[] points, int initialPosition = 0)
    {
        _points = points;
        _position = initialPosition;
    }

    public int Position => _position;
    public int Count => _points.Length;

    public PortableServiceResult<PortableConnectionPoint[]> Next(int requestedCount)
    {
        if (_disposed)
        {
            return PortableServiceResult.Fail<PortableConnectionPoint[]>(
                PortableHResults.E_UNEXPECTED,
                "EnumConnectionPoints.Disposed",
                "Connection-point enumerator has been disposed.");
        }
        if (requestedCount < 0)
        {
            return PortableServiceResult.Fail<PortableConnectionPoint[]>(
                PortableHResults.E_INVALIDARG,
                "EnumConnectionPoints.NegativeCount",
                $"Requested count {requestedCount} cannot be negative.");
        }

        int remaining = Math.Max(0, _points.Length - _position);
        int toFetch = Math.Min(requestedCount, remaining);
        PortableConnectionPoint[] result = new PortableConnectionPoint[toFetch];
        Array.Copy(_points, _position, result, 0, toFetch);
        _position += toFetch;
        int hr = toFetch == requestedCount ? PortableHResults.S_OK : PortableHResults.S_FALSE;
        return PortableServiceResult.Ok<PortableConnectionPoint[]>(result, hr);
    }

    public int Skip(int count)
    {
        if (_disposed)
        {
            return PortableHResults.E_UNEXPECTED;
        }
        if (count < 0)
        {
            return PortableHResults.E_INVALIDARG;
        }

        int remaining = Math.Max(0, _points.Length - _position);
        if (count <= remaining)
        {
            _position += count;
            return PortableHResults.S_OK;
        }
        _position = _points.Length;
        return PortableHResults.S_FALSE;
    }

    public int Reset()
    {
        if (_disposed)
        {
            return PortableHResults.E_UNEXPECTED;
        }
        _position = 0;
        return PortableHResults.S_OK;
    }

    public PortableServiceResult<PortableEnumConnectionPoints> Clone()
    {
        if (_disposed)
        {
            return PortableServiceResult.Fail<PortableEnumConnectionPoints>(
                PortableHResults.E_UNEXPECTED,
                "EnumConnectionPoints.Disposed",
                "Cannot clone a disposed connection-point enumerator.");
        }
        return PortableServiceResult.Ok<PortableEnumConnectionPoints>(new PortableEnumConnectionPoints(_points, _position));
    }

    public void Dispose() => _disposed = true;
}

/// <summary>
/// Portable <c>IConnectionPointContainer</c> exposing <c>FindConnectionPoint</c>, <c>EnumConnectionPoints</c>, and
/// coordinated residual shutdown drain (W-02/portable-services; FND-EVENT, II-13 §14, T-INT-45, T-PLAT-01).
/// </summary>
public sealed class PortableConnectionPointContainer
{
    private readonly Dictionary<Guid, PortableConnectionPoint> _pointsByIid;
    private readonly PortableConnectionPoint[] _orderedPoints;

    public PortableConnectionPointContainer(
        IEnumerable<Guid> outgoingInterfaceIds,
        PortableServiceProvenance provenance,
        uint maxCookiePerPoint = uint.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(outgoingInterfaceIds);
        ArgumentNullException.ThrowIfNull(provenance);

        Provenance = provenance;
        _pointsByIid = [];
        List<PortableConnectionPoint> ordered = [];
        foreach (Guid iid in outgoingInterfaceIds)
        {
            if (iid == Guid.Empty)
            {
                throw new ArgumentException("Outgoing interface IID cannot be Guid.Empty.", nameof(outgoingInterfaceIds));
            }
            if (_pointsByIid.ContainsKey(iid))
            {
                throw new ArgumentException($"Duplicate outgoing interface IID '{iid:D}'.", nameof(outgoingInterfaceIds));
            }

            PortableConnectionPoint cp = new(iid, provenance, maxCookiePerPoint);
            _pointsByIid.Add(iid, cp);
            ordered.Add(cp);
        }

        _orderedPoints = [.. ordered];
    }

    public PortableServiceProvenance Provenance { get; }
    public int ConnectionPointCount => _orderedPoints.Length;

    public PortableServiceResult<PortableConnectionPoint> FindConnectionPoint(Guid outgoingInterfaceId)
    {
        if (_pointsByIid.TryGetValue(outgoingInterfaceId, out PortableConnectionPoint? cp))
        {
            return PortableServiceResult.Ok<PortableConnectionPoint>(cp);
        }

        return PortableServiceResult.Fail<PortableConnectionPoint>(
            PortableHResults.CONNECT_E_NOCONNECTION,
            "ConnectionPointContainer.NotFound",
            $"No connection point exists for outgoing interface '{outgoingInterfaceId:D}'.");
    }

    public PortableEnumConnectionPoints EnumConnectionPoints() => new(_orderedPoints);

    public int DrainAllForShutdown()
    {
        int total = 0;
        foreach (PortableConnectionPoint cp in _orderedPoints)
        {
            total += cp.DrainForShutdown();
        }
        return total;
    }
}
