using CalcDb.Foundation;

namespace CalcDb.Values.Portable;

/// <summary>Sequence membership policy for <see cref="PortableEnumVariant"/> (II-13 §12 F-147, T-INT-44).</summary>
public enum PortableEnumerationPolicy
{
    /// <summary>Retains an immutable sequence image captured when enumeration began.</summary>
    Snapshot,

    /// <summary>Tracks a live collection version and fails deterministically if the underlying collection mutates.</summary>
    LiveVersioned,
}

/// <summary>Result of one <see cref="PortableEnumVariant.Next"/> batch fetch (II-13 §12 <c>EnumerationAttempt</c>).</summary>
public sealed class PortableEnumNextResult : IDisposable
{
    private readonly OwnedVariant[] _items;
    private readonly AllocationBudget? _budget;
    private readonly long _reservedBytes;
    private int _disposed;

    internal PortableEnumNextResult(
        int hresult,
        OwnedVariant[] items,
        PortableServiceFailure? failure,
        int completedPrefixBeforeFailure = 0,
        AllocationBudget? budget = null,
        long reservedBytes = 0)
    {
        HResult = hresult;
        _items = items;
        Failure = failure;
        CompletedPrefixBeforeFailure = completedPrefixBeforeFailure;
        _budget = budget;
        _reservedBytes = reservedBytes;
    }

    public int HResult { get; }
    public IReadOnlyList<OwnedVariant> Items => _items;
    public int FetchedCount => _items.Length;
    public PortableServiceFailure? Failure { get; }
    public int CompletedPrefixBeforeFailure { get; }
    public bool Succeeded => HResult >= 0 && Failure is null;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        for (int i = _items.Length - 1; i >= 0; i--)
        {
            _items[i].Dispose();
        }
        if (_budget is not null && _reservedBytes > 0)
        {
            _budget.Release(_reservedBytes);
        }
    }
}

/// <summary>
/// Portable <c>IEnumVARIANT</c> implementation (<c>Next</c>, <c>Skip</c>, <c>Reset</c>, <c>Clone</c>) producing
/// independently owned <see cref="OwnedVariant"/> copies with deterministic live-invalidation handling and full
/// partial-fetch rollback cleanup (W-02/portable-services; FND-ENUM, II-13 §12 F-147, T-INT-39/40/44).
/// </summary>
public sealed unsafe class PortableEnumVariant : IDisposable
{
    private readonly SharedBacking _backing;
    private int _position;
    private int _disposed;

    private PortableEnumVariant(SharedBacking backing, int initialPosition)
    {
        _backing = backing;
        _backing.AddRef();
        _position = initialPosition;
    }

    public PortableEnumerationPolicy Policy => _backing.Policy;
    public PortableServiceProvenance Provenance => _backing.Provenance;
    public int Position => _position;
    public int Count => _backing.Count;
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>Creates a snapshot-backed enumerator capturing owned copies of <paramref name="items"/>.</summary>
    public static PortableServiceResult<PortableEnumVariant> CreateSnapshot(
        IReadOnlyList<OwnedVariant> items,
        PortableServiceProvenance provenance,
        AllocationBudget? captureBudget = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(provenance);
        AllocationBudget budget = captureBudget ?? AllocationBudget.Unbounded();

        OwnedVariant[] captured = new OwnedVariant[items.Count];
        int built = 0;
        long reservedBefore = budget.Reserved;
        try
        {
            for (int i = 0; i < items.Count; i++)
            {
                CaptureResult res = ValueCapture.Capture(items[i].Pointer, CaptureContract.ByValue, budget);
                if (!res.Succeeded)
                {
                    DisposePrefix(captured, built);
                    ReleaseBudgetDelta(budget, reservedBefore);
                    return PortableServiceResult.Fail<PortableEnumVariant>(
                        PortableCallFrame.MapCaptureFailureHResult(res.Failure!),
                        $"Enum.SnapshotCaptureFailed.{res.Failure!.Kind}",
                        res.Failure.Detail);
                }
                captured[built++] = res.Value!;
            }
        }
        catch
        {
            DisposePrefix(captured, built);
            ReleaseBudgetDelta(budget, reservedBefore);
            throw;
        }

        long snapshotReserved = Math.Max(0, budget.Reserved - reservedBefore);
        SharedBacking backing = new(
            PortableEnumerationPolicy.Snapshot,
            provenance,
            captured,
            elementProducer: null,
            liveVersionProvider: null,
            capturedVersion: 0,
            snapshotBudget: captureBudget,
            snapshotReservedBytes: snapshotReserved);
        return PortableServiceResult.Ok<PortableEnumVariant>(new PortableEnumVariant(backing, 0));
    }

    /// <summary>
    /// Creates an enumerator over an explicit per-element producer with optional <see cref="PortableEnumerationPolicy.LiveVersioned"/>
    /// mutation checking (supports fault injection on element <c>k</c> per II-13 §29 and T-INT-44).
    /// </summary>
    public static PortableEnumVariant CreateFromProducer(
        int count,
        Func<int, AllocationBudget, PortableServiceResult<OwnedVariant>> elementProducer,
        PortableServiceProvenance provenance,
        PortableEnumerationPolicy policy = PortableEnumerationPolicy.Snapshot,
        Func<long>? liveVersionProvider = null)
    {
        ArgumentNullException.ThrowIfNull(elementProducer);
        ArgumentNullException.ThrowIfNull(provenance);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (policy == PortableEnumerationPolicy.LiveVersioned && liveVersionProvider is null)
        {
            throw new ArgumentNullException(nameof(liveVersionProvider), "LiveVersioned enumeration requires a liveVersionProvider.");
        }

        long capturedVersion = liveVersionProvider?.Invoke() ?? 0;
        SharedBacking backing = new(
            policy,
            provenance,
            snapshotItems: null,
            elementProducer: elementProducer,
            liveVersionProvider: liveVersionProvider,
            capturedVersion: capturedVersion,
            producerCount: count);
        return new PortableEnumVariant(backing, 0);
    }

    /// <summary>
    /// Fetches up to <paramref name="requestedCount"/> independently owned elements (<c>IEnumVARIANT::Next</c>).
    /// Returns <see cref="PortableHResults.S_OK"/> on full fetch and <see cref="PortableHResults.S_FALSE"/> on short fetch.
    /// On partial failure at element <c>k</c>, releases all <c>0..k-1</c> prepared copies, preserves the prior position,
    /// and never silently converts the failure into <see cref="PortableHResults.S_FALSE"/> (II-13 §12, T-INT-44).
    /// </summary>
    public PortableEnumNextResult Next(int requestedCount, AllocationBudget? budget = null)
    {
        if (IsDisposed)
        {
            return new PortableEnumNextResult(
                PortableHResults.E_UNEXPECTED,
                [],
                new PortableServiceFailure(PortableHResults.E_UNEXPECTED, "Enum.Disposed", "Enumerator has been disposed."));
        }

        if (requestedCount < 0)
        {
            return new PortableEnumNextResult(
                PortableHResults.E_INVALIDARG,
                [],
                new PortableServiceFailure(PortableHResults.E_INVALIDARG, "Enum.NegativeRequestCount", $"Next count {requestedCount} cannot be negative."));
        }

        if (_backing.IsInvalidated(out PortableServiceFailure? invalidFail))
        {
            return new PortableEnumNextResult(invalidFail!.HResult, [], invalidFail);
        }

        if (requestedCount == 0)
        {
            return new PortableEnumNextResult(PortableHResults.S_OK, [], null);
        }

        AllocationBudget effectiveBudget = budget ?? AllocationBudget.Unbounded();
        int remaining = Math.Max(0, _backing.Count - _position);
        int toFetch = Math.Min(requestedCount, remaining);
        if (toFetch == 0)
        {
            return new PortableEnumNextResult(PortableHResults.S_FALSE, [], null);
        }

        OwnedVariant[] prepared = new OwnedVariant[toFetch];
        int completed = 0;
        long reservedBefore = effectiveBudget.Reserved;
        try
        {
            for (int i = 0; i < toFetch; i++)
            {
                if (_backing.IsInvalidated(out PortableServiceFailure? midFail))
                {
                    DisposePrefix(prepared, completed);
                    ReleaseBudgetDelta(effectiveBudget, reservedBefore);
                    return new PortableEnumNextResult(midFail!.HResult, [], midFail, completedPrefixBeforeFailure: completed);
                }

                PortableServiceResult<OwnedVariant> itemResult = _backing.MaterializeElement(_position + i, effectiveBudget);
                if (!itemResult.Succeeded)
                {
                    DisposePrefix(prepared, completed);
                    ReleaseBudgetDelta(effectiveBudget, reservedBefore);
                    return new PortableEnumNextResult(
                        itemResult.HResult,
                        [],
                        itemResult.Failure,
                        completedPrefixBeforeFailure: completed);
                }

                prepared[completed++] = itemResult.Value!;
            }

            // Revalidate LiveVersioned state after final element materialization before publication (II-13 §12).
            if (_backing.IsInvalidated(out PortableServiceFailure? postFail))
            {
                DisposePrefix(prepared, completed);
                ReleaseBudgetDelta(effectiveBudget, reservedBefore);
                return new PortableEnumNextResult(postFail!.HResult, [], postFail, completedPrefixBeforeFailure: completed);
            }
        }
        catch (Exception ex)
        {
            DisposePrefix(prepared, completed);
            ReleaseBudgetDelta(effectiveBudget, reservedBefore);
            return new PortableEnumNextResult(
                PortableHResults.E_FAIL,
                [],
                new PortableServiceFailure(
                    PortableHResults.E_FAIL,
                    "Enum.ElementFetchException",
                    $"Element materialization threw {ex.GetType().Name}: {ex.Message}"),
                completedPrefixBeforeFailure: completed);
        }

        long batchReserved = Math.Max(0, effectiveBudget.Reserved - reservedBefore);
        _position += completed;
        int hr = completed == requestedCount ? PortableHResults.S_OK : PortableHResults.S_FALSE;
        return new PortableEnumNextResult(hr, prepared, null, budget: budget, reservedBytes: batchReserved);
    }

    /// <summary>Skips up to <paramref name="count"/> elements (<c>IEnumVARIANT::Skip</c>).</summary>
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
        if (_backing.IsInvalidated(out PortableServiceFailure? invalidFail))
        {
            return invalidFail!.HResult;
        }

        int remaining = Math.Max(0, _backing.Count - _position);
        if (count <= remaining)
        {
            _position += count;
            return PortableHResults.S_OK;
        }

        _position = _backing.Count;
        return PortableHResults.S_FALSE;
    }

    /// <summary>Resets position to zero without reclaiming previously returned element copies (<c>IEnumVARIANT::Reset</c>).</summary>
    public int Reset()
    {
        if (IsDisposed)
        {
            return PortableHResults.E_UNEXPECTED;
        }
        if (_backing.IsInvalidated(out PortableServiceFailure? invalidFail))
        {
            return invalidFail!.HResult;
        }

        _position = 0;
        return PortableHResults.S_OK;
    }

    /// <summary>Creates an independent <see cref="PortableEnumVariant"/> at the exact current position (<c>IEnumVARIANT::Clone</c>, F-147).</summary>
    public PortableServiceResult<PortableEnumVariant> Clone()
    {
        if (IsDisposed)
        {
            return PortableServiceResult.Fail<PortableEnumVariant>(
                PortableHResults.E_UNEXPECTED,
                "Enum.Disposed",
                "Cannot clone a disposed enumerator.");
        }
        if (_backing.IsInvalidated(out PortableServiceFailure? invalidFail))
        {
            return PortableServiceResult.Fail<PortableEnumVariant>(invalidFail!);
        }

        return PortableServiceResult.Ok<PortableEnumVariant>(new PortableEnumVariant(_backing, _position));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _backing.Release();
    }

    private static void DisposePrefix(OwnedVariant[] items, int count)
    {
        for (int i = count - 1; i >= 0; i--)
        {
            items[i]?.Dispose();
        }
    }

    private static void ReleaseBudgetDelta(AllocationBudget budget, long reservedBefore)
    {
        long delta = budget.Reserved - reservedBefore;
        if (delta > 0)
        {
            budget.Release(delta);
        }
    }

    private sealed class SharedBacking
    {
        private readonly OwnedVariant[]? _snapshotItems;
        private readonly Func<int, AllocationBudget, PortableServiceResult<OwnedVariant>>? _elementProducer;
        private readonly Func<long>? _liveVersionProvider;
        private readonly long _capturedVersion;
        private readonly AllocationBudget? _snapshotBudget;
        private readonly long _snapshotReservedBytes;
        private int _refCount;

        public SharedBacking(
            PortableEnumerationPolicy policy,
            PortableServiceProvenance provenance,
            OwnedVariant[]? snapshotItems,
            Func<int, AllocationBudget, PortableServiceResult<OwnedVariant>>? elementProducer,
            Func<long>? liveVersionProvider,
            long capturedVersion,
            int producerCount = 0,
            AllocationBudget? snapshotBudget = null,
            long snapshotReservedBytes = 0)
        {
            Policy = policy;
            Provenance = provenance;
            _snapshotItems = snapshotItems;
            _elementProducer = elementProducer;
            _liveVersionProvider = liveVersionProvider;
            _capturedVersion = capturedVersion;
            _snapshotBudget = snapshotBudget;
            _snapshotReservedBytes = snapshotReservedBytes;
            Count = snapshotItems?.Length ?? producerCount;
        }

        public PortableEnumerationPolicy Policy { get; }
        public PortableServiceProvenance Provenance { get; }
        public int Count { get; }

        public void AddRef() => Interlocked.Increment(ref _refCount);

        public void Release()
        {
            if (Interlocked.Decrement(ref _refCount) == 0)
            {
                if (_snapshotItems is not null)
                {
                    for (int i = _snapshotItems.Length - 1; i >= 0; i--)
                    {
                        _snapshotItems[i].Dispose();
                    }
                }
                if (_snapshotBudget is not null && _snapshotReservedBytes > 0)
                {
                    _snapshotBudget.Release(_snapshotReservedBytes);
                }
            }
        }

        public bool IsInvalidated(out PortableServiceFailure? failure)
        {
            if (Policy == PortableEnumerationPolicy.LiveVersioned &&
                _liveVersionProvider is not null &&
                _liveVersionProvider() != _capturedVersion)
            {
                failure = new PortableServiceFailure(
                    PortableHResults.E_UNEXPECTED,
                    "Enum.CollectionMutated",
                    "Underlying collection mutated after LiveVersioned enumerator creation.");
                return true;
            }

            failure = null;
            return false;
        }

        public PortableServiceResult<OwnedVariant> MaterializeElement(int index, AllocationBudget budget)
        {
            if (_snapshotItems is not null)
            {
                CaptureResult res = ValueCapture.Capture(_snapshotItems[index].Pointer, CaptureContract.ByValue, budget);
                if (!res.Succeeded)
                {
                    return PortableServiceResult.Fail<OwnedVariant>(
                        PortableCallFrame.MapCaptureFailureHResult(res.Failure!),
                        $"Enum.ElementCaptureFailed.{res.Failure!.Kind}",
                        res.Failure.Detail);
                }
                return PortableServiceResult.Ok<OwnedVariant>(res.Value!);
            }

            return _elementProducer!(index, budget);
        }
    }
}
