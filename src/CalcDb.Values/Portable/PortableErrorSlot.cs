using CalcDb.Foundation;

namespace CalcDb.Values.Portable;

/// <summary>
/// Portable <c>IErrorInfo</c> payload (W-02/portable-services; FND-ERROR, II-13 §13, T-INT-41/46).
/// Separate from <c>DBEngine.Errors</c> and <c>Connection.Errors</c>.
/// </summary>
public sealed record PortableErrorInfo
{
    public required Guid InterfaceId { get; init; }
    public required string Source { get; init; }
    public required string Description { get; init; }
    public string? HelpFile { get; init; }
    public uint HelpContext { get; init; }
    public required int HResult { get; init; }

    /// <summary>True when produced by the pre-allocated bounded OOM fallback without dynamic string allocation.</summary>
    public bool IsOomFallback { get; init; }

    /// <summary>Estimated payload bytes accounted against an optional error-slot <see cref="AllocationBudget"/>.</summary>
    public long EstimatedPayloadBytes =>
        IsOomFallback
            ? 0
            : (Source.Length + Description.Length + (HelpFile?.Length ?? 0)) * 2L + 48L;

    /// <summary>Pre-allocated bounded OOM error object installed when error-slot allocation budget is exhausted.</summary>
    public static PortableErrorInfo OutOfMemoryFallback { get; } = new()
    {
        InterfaceId = Guid.Empty,
        Source = "CalcDb.Portable",
        Description = "Out of memory.",
        HelpFile = null,
        HelpContext = 0,
        HResult = PortableHResults.E_OUTOFMEMORY,
        IsOomFallback = true,
    };
}

/// <summary>Portable <c>ISupportErrorInfo</c> contract (II-13 §13).</summary>
public interface IPortableSupportErrorInfo
{
    bool InterfaceSupportsErrorInfo(Guid interfaceId);
}

/// <summary>
/// Portable <c>EXCEPINFO</c> container supporting eager population and guarded single-shot deferred fill-in
/// (II-13 §13, T-INT-32/46). Retains <see cref="OwnerGeneration"/> so a deferred fill-in from an expired deployment
/// generation is refused rather than invoked.
/// </summary>
public sealed class PortableExcepInfo : IDisposable
{
    private Func<PortableExcepInfo, int>? _deferredFillIn;
    private int _deferredFillInHResult = PortableHResults.S_OK;
    private bool _disposed;

    public ushort Code { get; set; }
    public int Scode { get; set; }
    public string Source { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string? HelpFile { get; set; }
    public uint HelpContext { get; set; }
    public ProgramGenerationId OwnerGeneration { get; init; }
    public bool DeferredFillInInvoked { get; private set; }
    public bool HasDeferredFillIn => _deferredFillIn is not null;

    public static PortableExcepInfo Eager(PortableErrorInfo error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new PortableExcepInfo
        {
            Code = 0,
            Scode = error.HResult,
            Source = error.Source,
            Description = error.Description,
            HelpFile = error.HelpFile,
            HelpContext = error.HelpContext,
        };
    }

    public static PortableExcepInfo WithDeferredFillIn(
        ProgramGenerationId ownerGeneration,
        Func<PortableExcepInfo, int> fillIn)
    {
        ArgumentNullException.ThrowIfNull(fillIn);
        return new PortableExcepInfo
        {
            OwnerGeneration = ownerGeneration,
            _deferredFillIn = fillIn,
        };
    }

    /// <summary>
    /// Invokes any deferred fill-in callback at most once after confirming <paramref name="isGenerationAlive"/>.
    /// Never reruns a database action; preserves partially populated strings on failure.
    /// </summary>
    public int EnsureFilled(Func<ProgramGenerationId, bool> isGenerationAlive)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(isGenerationAlive);

        Func<PortableExcepInfo, int>? callback = _deferredFillIn;
        if (callback is null)
        {
            return _deferredFillInHResult;
        }

        if (!OwnerGeneration.IsValid || !isGenerationAlive(OwnerGeneration))
        {
            return PortableHResults.E_UNEXPECTED;
        }

        _deferredFillIn = null;
        DeferredFillInInvoked = true;
        try
        {
            _deferredFillInHResult = callback(this);
        }
        catch
        {
            _deferredFillInHResult = PortableHResults.E_FAIL;
        }
        return _deferredFillInHResult;
    }

    public PortableErrorInfo ToErrorInfo(Guid interfaceId) => new()
    {
        InterfaceId = interfaceId,
        Source = Source,
        Description = Description,
        HelpFile = HelpFile,
        HelpContext = HelpContext,
        HResult = Scode != 0 ? Scode : PortableHResults.DISP_E_EXCEPTION,
    };

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _deferredFillIn = null;
        Source = string.Empty;
        Description = string.Empty;
        HelpFile = null;
    }
}

/// <summary>
/// Logical-caller error slot bound to one <see cref="CallDomainId"/> (W-02/portable-services; FND-ERROR, II-13 §13,
/// T-INT-41/46). Preserves transfer-and-clear <c>GetErrorInfo</c>, reentry-safe displaced-object release outside latches,
/// and bounded OOM fallback without leaking strings.
/// </summary>
public sealed class PortableErrorSlot
{
    private readonly Lock _gate = new();
    private PortableErrorInfo? _current;
    private AllocationBudget? _currentBudget;
    private long _currentReservedBytes;
    private bool _retired;
    private long _retiredErrorCount;

    public PortableErrorSlot(CallDomainId callDomain, PortableServiceProvenance provenance)
    {
        if (!callDomain.IsValid)
        {
            throw new ArgumentException("PortableErrorSlot requires a valid CallDomainId.", nameof(callDomain));
        }
        ArgumentNullException.ThrowIfNull(provenance);
        CallDomain = callDomain;
        Provenance = provenance;
    }

    public CallDomainId CallDomain { get; }
    public PortableServiceProvenance Provenance { get; }

    public bool IsRetired
    {
        get
        {
            lock (_gate)
            {
                return _retired;
            }
        }
    }

    public bool HasError
    {
        get
        {
            lock (_gate)
            {
                return _current is not null;
            }
        }
    }

    public long RetiredErrorCount
    {
        get
        {
            lock (_gate)
            {
                return _retiredErrorCount;
            }
        }
    }

    /// <summary>
    /// Publishes <paramref name="error"/> into this <see cref="CallDomainId"/>'s error slot (<c>SetErrorInfo</c>, II-13 §13).
    /// Displaced error release runs outside internal latches so reentry sees the published post-swap state.
    /// When <paramref name="budget"/> cannot reserve the error payload, installs <see cref="PortableErrorInfo.OutOfMemoryFallback"/>
    /// and returns <see cref="PortableHResults.E_OUTOFMEMORY"/> without leaking strings.
    /// </summary>
    public int SetErrorInfo(
        PortableErrorInfo? error,
        AllocationBudget? budget = null,
        Action<PortableErrorInfo>? onDisplacedRelease = null)
    {
        PortableErrorInfo? toInstall = error;
        long reservedBytes = 0;
        int returnHr = PortableHResults.S_OK;

        if (toInstall is not null && budget is not null)
        {
            long needed = toInstall.EstimatedPayloadBytes;
            if (needed > 0)
            {
                if (!budget.TryReserve(needed))
                {
                    // Bounded OOM fallback: no dynamic string allocation, no leaked reservation.
                    toInstall = PortableErrorInfo.OutOfMemoryFallback;
                    returnHr = PortableHResults.E_OUTOFMEMORY;
                }
                else
                {
                    reservedBytes = needed;
                }
            }
        }

        PortableErrorInfo? displaced;
        AllocationBudget? displacedBudget;
        long displacedBytes;
        bool wasRetired = false;

        lock (_gate)
        {
            if (_retired)
            {
                wasRetired = true;
                displaced = null;
                displacedBudget = null;
                displacedBytes = 0;
            }
            else
            {
                displaced = _current;
                displacedBudget = _currentBudget;
                displacedBytes = _currentReservedBytes;

                _current = toInstall;
                _currentBudget = reservedBytes > 0 ? budget : null;
                _currentReservedBytes = reservedBytes;

                if (displaced is not null)
                {
                    _retiredErrorCount++;
                }
            }
        }

        if (wasRetired)
        {
            if (budget is not null && reservedBytes > 0)
            {
                budget.Release(reservedBytes);
            }
            return PortableHResults.E_UNEXPECTED;
        }

        // Release displaced reservation and run foreign destructor callback OUTSIDE the lock (II-13 §13 reentry safety).
        if (displacedBudget is not null && displacedBytes > 0)
        {
            displacedBudget.Release(displacedBytes);
        }

        if (displaced is not null && onDisplacedRelease is not null)
        {
            onDisplacedRelease(displaced);
        }

        return returnHr;
    }

    /// <summary>
    /// Transfers the current error object to the caller and empties the slot (<c>GetErrorInfo</c>, II-13 §13).
    /// A subsequent call returns <c>null</c> unless another error was published.
    /// </summary>
    public PortableErrorInfo? GetErrorInfo()
    {
        PortableErrorInfo? taken;
        AllocationBudget? takenBudget;
        long takenBytes;

        lock (_gate)
        {
            taken = _current;
            takenBudget = _currentBudget;
            takenBytes = _currentReservedBytes;

            _current = null;
            _currentBudget = null;
            _currentReservedBytes = 0;

            if (taken is not null)
            {
                _retiredErrorCount++;
            }
        }

        if (takenBudget is not null && takenBytes > 0)
        {
            takenBudget.Release(takenBytes);
        }

        return taken;
    }

    /// <summary>Retires this error slot, draining any pending error and releasing its budget reservation outside the lock.</summary>
    public void Retire(Action<PortableErrorInfo>? onDisplacedRelease = null)
    {
        PortableErrorInfo? displaced;
        AllocationBudget? displacedBudget;
        long displacedBytes;

        lock (_gate)
        {
            if (_retired)
            {
                return;
            }
            _retired = true;
            displaced = _current;
            displacedBudget = _currentBudget;
            displacedBytes = _currentReservedBytes;

            _current = null;
            _currentBudget = null;
            _currentReservedBytes = 0;

            if (displaced is not null)
            {
                _retiredErrorCount++;
            }
        }

        if (displacedBudget is not null && displacedBytes > 0)
        {
            displacedBudget.Release(displacedBytes);
        }

        if (displaced is not null && onDisplacedRelease is not null)
        {
            onDisplacedRelease(displaced);
        }
    }
}

/// <summary>
/// Registry mapping each <see cref="CallDomainId"/> to its isolated <see cref="PortableErrorSlot"/> with bounded
/// retirement (II-13 §13: neither one-error-per-database nor a process-global last-error pointer).
/// </summary>
public sealed class PortableErrorSlotRegistry
{
    private readonly Lock _gate = new();
    private readonly Dictionary<CallDomainId, PortableErrorSlot> _slots = [];
    private readonly PortableServiceProvenance _provenance;
    private readonly int _maxActiveDomains;

    public PortableErrorSlotRegistry(PortableServiceProvenance provenance, int maxActiveDomains = 256)
    {
        ArgumentNullException.ThrowIfNull(provenance);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxActiveDomains);
        _provenance = provenance;
        _maxActiveDomains = maxActiveDomains;
    }

    public PortableServiceProvenance Provenance => _provenance;

    public int ActiveDomainCount
    {
        get
        {
            lock (_gate)
            {
                return _slots.Count;
            }
        }
    }

    public PortableServiceResult<PortableErrorSlot> GetOrCreateSlot(CallDomainId callDomain)
    {
        if (!callDomain.IsValid)
        {
            return PortableServiceResult.Fail<PortableErrorSlot>(
                PortableHResults.E_INVALIDARG,
                "ErrorSlot.InvalidCallDomain",
                "CallDomainId must be assigned before obtaining a portable error slot.");
        }

        lock (_gate)
        {
            if (_slots.TryGetValue(callDomain, out PortableErrorSlot? existing))
            {
                return PortableServiceResult.Ok<PortableErrorSlot>(existing);
            }

            if (_slots.Count >= _maxActiveDomains)
            {
                return PortableServiceResult.Fail<PortableErrorSlot>(
                    PortableHResults.E_OUTOFMEMORY,
                    "ErrorSlot.DomainLimitReached",
                    $"Bounded error-slot domain limit ({_maxActiveDomains}) reached; retire inactive call domains before creating more.");
            }

            PortableErrorSlot created = new(callDomain, _provenance);
            _slots.Add(callDomain, created);
            return PortableServiceResult.Ok<PortableErrorSlot>(created);
        }
    }

    public bool RetireDomain(CallDomainId callDomain, Action<PortableErrorInfo>? onDisplacedRelease = null)
    {
        PortableErrorSlot? slot;
        lock (_gate)
        {
            if (!_slots.Remove(callDomain, out slot))
            {
                return false;
            }
        }

        slot.Retire(onDisplacedRelease);
        return true;
    }
}
