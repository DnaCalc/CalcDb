using CalcDb.Com.Com;

namespace CalcDb.Com.Host;

/// <summary>Where the process host anchor or preparation coordinator is (II-13 §§23, 27, Figure F-156).</summary>
public enum HostLifecycle
{
    /// <summary>No host has bootstrapped: compatibility creation is refused.</summary>
    Absent = 0,

    Active = 1,

    /// <summary>The host began shutdown: no new compatibility creation; issued objects keep their binding.</summary>
    Stopping = 2,

    /// <summary>Bootstrap preparation is in flight outside locks; no binding is published yet.</summary>
    Preparing = 3,

    /// <summary>Failed preparation or shutdown is draining/rolling back retained owners outside locks.</summary>
    Settling = 4,

    /// <summary>Cleanup failed or external owners survived shutdown; obligations remain explicitly retained.</summary>
    Residual = 5,

    /// <summary>All local and prepared obligations settled cleanly after shutdown.</summary>
    Detached = 6,
}

/// <summary>Named bootstrap outcomes (FACILITY_ITF, CalcDb's own range; I-HOST-1 HOST-ABI/HOST-BOOT/HOST-PREP).</summary>
public static class HostResults
{
    public const int HeaderTooSmall = unchecked((int)0x80040A01);
    public const int MajorMismatch = unchecked((int)0x80040A02);
    public const int TargetAbiMismatch = unchecked((int)0x80040A03);
    public const int TailMissing = unchecked((int)0x80040A04);
    public const int MissingCapability = unchecked((int)0x80040A05);
    public const int AlreadyBound = unchecked((int)0x80040A06);
    public const int HostStopping = unchecked((int)0x80040A07);
    public const int NotTheActiveBinding = unchecked((int)0x80040A08);
    public const int AlreadyPreparing = unchecked((int)0x80040A09);
    public const int HostSettling = unchecked((int)0x80040A0A);
    public const int PreparationFailed = unchecked((int)0x80040A0B);
    public const int DuplicateRegistration = unchecked((int)0x80040A0C);
}

/// <summary>
/// An immutable host binding (II-13 §23, D-HOST-1 provisional): the identity a factory captures when issued and an
/// object retains when created. Standalone is the explicit own-class mode (T-INT-49), never a fallback.
/// </summary>
public sealed record HostBinding(ulong Identity, bool Standalone, ulong HostIncarnation, ushort Major, ushort Minor, uint TargetAbi, ulong Capabilities);

/// <summary>
/// Managed specification for a host bootstrap preparation attempt (I-HOST-1 HOST-ABI/HOST-PREP), validated before
/// any activation context, class factory, or host extension is acquired.
/// </summary>
public sealed record HostBootstrapSpec(
    uint OfferSize,
    uint ResultSize,
    ushort Major,
    ushort Minor,
    uint TargetAbi,
    ulong HostIncarnation,
    ulong OfferedCapabilities = 0,
    ulong RequiredCapabilities = 0,
    ulong KnownCapabilities = 0)
{
    public const ushort ContractMajor = 1;
    public const ushort ContractMinor = 0;
    public const uint WindowsX64 = 1;
    public const int HeaderBytes = 16;
    public const int OfferBytes = 40;

    public int ValidatePrefix()
    {
        if (OfferSize < HeaderBytes || ResultSize < 8)
        {
            return HostResults.HeaderTooSmall;
        }
        if (Major != ContractMajor)
        {
            return HostResults.MajorMismatch;
        }
        if (TargetAbi != WindowsX64)
        {
            return HostResults.TargetAbiMismatch;
        }
        if (OfferSize < OfferBytes)
        {
            return HostResults.TailMissing;
        }
        if ((RequiredCapabilities & ~KnownCapabilities) != 0)
        {
            return HostResults.MissingCapability;
        }
        return HResults.S_OK;
    }
}

/// <summary>
/// Guarded ownership record for one in-flight host preparation or shutdown attempt (II-13 §27, A-02 HOST-PREP):
/// reserves cleanup slots before foreign retention/activation/registration so mid-sequence faults or reentry roll back
/// in reverse order strictly outside coordinator locks.
/// </summary>
public sealed class HostPreparationAttempt
{
    private readonly List<(string Label, Action Rollback)> _rollbacks = [];
    private readonly HashSet<Guid> _registeredClsids = [];
    private readonly List<string> _cleanupFailures = [];
    private bool _rolledBack;

    /// <summary>Reserve and record a cleanup action immediately before or upon acquiring a foreign resource.</summary>
    public void RegisterCleanup(string label, Action rollback)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        ArgumentNullException.ThrowIfNull(rollback);
        _rollbacks.Add((label, rollback));
    }

    /// <summary>
    /// Record a class factory registration (rejecting duplicates within the same attempt) together with its
    /// revocation callback so any later failure revokes all prior registrations in LIFO order.
    /// </summary>
    public int TrackClassRegistration(Guid clsid, Action revoke)
    {
        ArgumentNullException.ThrowIfNull(revoke);
        if (!_registeredClsids.Add(clsid))
        {
            return HostResults.DuplicateRegistration;
        }
        _rollbacks.Add(($"RevokeClassObject({clsid:B})", () =>
        {
            _registeredClsids.Remove(clsid);
            revoke();
        }));
        return HResults.S_OK;
    }

    public int TrackedRollbackCount => _rollbacks.Count;

    public IReadOnlyList<string> CleanupFailures => _cleanupFailures;

    /// <summary>Execute all recorded cleanups in reverse acquisition order, capturing any cleanup faults without aborting remaining steps.</summary>
    internal void RollbackReverseOrder()
    {
        if (_rolledBack)
        {
            return;
        }
        _rolledBack = true;
        for (int i = _rollbacks.Count - 1; i >= 0; i--)
        {
            (string label, Action rollback) = _rollbacks[i];
            try
            {
                rollback();
            }
            catch (Exception ex)
            {
                _cleanupFailures.Add($"{label}: {ex.GetType().Name}: {ex.Message}");
            }
        }
        _rollbacks.Clear();
    }
}

/// <summary>Outcome of a <see cref="HostBootstrapCoordinator.PrepareAndActivate"/> or <see cref="HostBootstrapCoordinator.Shutdown"/> call.</summary>
public sealed record HostPreparationOutcome(
    bool Succeeded,
    int HResult,
    HostLifecycle State,
    HostBinding? Binding,
    string? FailedStep = null,
    IReadOnlyList<string>? CleanupFailures = null,
    bool ReentryBlocked = false);

/// <summary>
/// Stateful host bootstrap coordinator implementing II-13 §27 (Figure F-156) and <c>HOST-PREP</c>:
/// <list type="bullet">
/// <item>Transitions <c>Absent -&gt; Preparing -&gt; Active</c> with zero foreign work under the coordinator lock.</item>
/// <item>Rejects duplicate/reentrant bootstrap attempts while <c>Preparing</c>, <c>Settling</c>, <c>Active</c>, or <c>Stopping</c>.</item>
/// <item>On any preparation fault (activation context, factory registration, duplicate CLSID, or HostContext attach),
/// transitions <c>Preparing -&gt; Settling</c>, leaves <see cref="Active"/> null, rolls back prepared owners in LIFO order
/// outside locks, and settles to <c>Absent</c> (or <c>Residual</c> if cleanup itself faulted).</item>
/// </list>
/// </summary>
public sealed class HostBootstrapCoordinator
{
    private readonly Lock _gate = new();
    private ulong _nextIdentity = 1;
    private HostBinding? _active;
    private HostPreparationAttempt? _activeAttempt;
    private HostLifecycle _state = HostLifecycle.Absent;
    private readonly List<string> _residualCleanupFailures = [];
    private int _blockedReentries;

    public HostLifecycle State
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    public HostBinding? Active
    {
        get
        {
            lock (_gate)
            {
                return _state == HostLifecycle.Active ? _active : null;
            }
        }
    }

    public int BlockedReentries => Volatile.Read(ref _blockedReentries);

    public IReadOnlyList<string> ResidualCleanupFailures
    {
        get
        {
            lock (_gate)
            {
                return [.. _residualCleanupFailures];
            }
        }
    }

    /// <summary>
    /// Prepare and publish a host binding through activation context, class factory registration, and optional
    /// HostContext attachment. All step delegates execute strictly outside <see cref="_gate"/>.
    /// </summary>
    public HostPreparationOutcome PrepareAndActivate(
        HostBootstrapSpec spec,
        Func<HostPreparationAttempt, int>? activateContext = null,
        Func<HostBinding, HostPreparationAttempt, int>? registerFactories = null,
        Func<HostBinding, HostPreparationAttempt, int>? attachHostExtension = null)
    {
        ArgumentNullException.ThrowIfNull(spec);
        int prefixHr = spec.ValidatePrefix();
        if (prefixHr < 0)
        {
            lock (_gate)
            {
                return new HostPreparationOutcome(false, prefixHr, _state, null, "ValidatePrefix");
            }
        }

        HostBinding candidate;
        var attempt = new HostPreparationAttempt();
        lock (_gate)
        {
            switch (_state)
            {
                case HostLifecycle.Active:
                    return new HostPreparationOutcome(false, HostResults.AlreadyBound, _state, null, "StateCheck");
                case HostLifecycle.Preparing:
                    Interlocked.Increment(ref _blockedReentries);
                    return new HostPreparationOutcome(false, HostResults.AlreadyPreparing, _state, null, "StateCheck", ReentryBlocked: true);
                case HostLifecycle.Settling:
                    Interlocked.Increment(ref _blockedReentries);
                    return new HostPreparationOutcome(false, HostResults.HostSettling, _state, null, "StateCheck", ReentryBlocked: true);
                case HostLifecycle.Stopping or HostLifecycle.Residual or HostLifecycle.Detached:
                    return new HostPreparationOutcome(false, HostResults.HostStopping, _state, null, "StateCheck");
            }

            candidate = new HostBinding(
                _nextIdentity++,
                Standalone: false,
                spec.HostIncarnation,
                spec.Major,
                Math.Min(spec.Minor, HostBootstrapSpec.ContractMinor),
                HostBootstrapSpec.WindowsX64,
                spec.OfferedCapabilities & spec.KnownCapabilities);
            _state = HostLifecycle.Preparing;
        }

        int stepHr = HResults.S_OK;
        string? failedStep = null;

        try
        {
            if (activateContext is not null)
            {
                stepHr = activateContext(attempt);
                if (stepHr < 0)
                {
                    failedStep = "ActivateContext";
                }
            }

            if (stepHr >= 0 && registerFactories is not null)
            {
                stepHr = registerFactories(candidate, attempt);
                if (stepHr < 0)
                {
                    failedStep = "RegisterFactories";
                }
            }

            if (stepHr >= 0 && attachHostExtension is not null)
            {
                stepHr = attachHostExtension(candidate, attempt);
                if (stepHr < 0)
                {
                    failedStep = "AttachHostExtension";
                }
            }
        }
        catch (Exception ex)
        {
            stepHr = ex.HResult < 0 ? ex.HResult : HostResults.PreparationFailed;
            failedStep ??= $"Exception({ex.GetType().Name}: {ex.Message})";
        }

        if (stepHr >= 0)
        {
            lock (_gate)
            {
                if (_state == HostLifecycle.Preparing)
                {
                    _active = candidate;
                    _activeAttempt = attempt;
                    _state = HostLifecycle.Active;
                    return new HostPreparationOutcome(true, HResults.S_OK, _state, candidate);
                }
                stepHr = HostResults.HostStopping;
                failedStep = "PublishAborted";
            }
        }

        // Transition Preparing -> Settling while holding _gate, then roll back all prepared owners strictly outside _gate.
        lock (_gate)
        {
            _active = null;
            _activeAttempt = null;
            _state = HostLifecycle.Settling;
        }

        attempt.RollbackReverseOrder();

        lock (_gate)
        {
            if (attempt.CleanupFailures.Count > 0)
            {
                _residualCleanupFailures.AddRange(attempt.CleanupFailures);
                _state = HostLifecycle.Residual;
            }
            else
            {
                _state = HostLifecycle.Absent;
            }
            return new HostPreparationOutcome(
                false,
                stepHr,
                _state,
                null,
                failedStep,
                [.. attempt.CleanupFailures]);
        }
    }

    /// <summary>Shut down the active binding, revoking/detaching its prepared owners outside the coordinator lock.</summary>
    public HostPreparationOutcome Shutdown(ulong bindingIdentity)
    {
        HostPreparationAttempt? attempt;
        HostBinding? binding;
        lock (_gate)
        {
            if (_state != HostLifecycle.Active || _active?.Identity != bindingIdentity)
            {
                return new HostPreparationOutcome(false, HostResults.NotTheActiveBinding, _state, null, "ShutdownCheck");
            }
            binding = _active;
            attempt = _activeAttempt;
            _activeAttempt = null;
            _state = HostLifecycle.Stopping;
        }

        lock (_gate)
        {
            _state = HostLifecycle.Settling;
        }

        attempt?.RollbackReverseOrder();

        lock (_gate)
        {
            if (attempt is not null && attempt.CleanupFailures.Count > 0)
            {
                _residualCleanupFailures.AddRange(attempt.CleanupFailures);
                _state = HostLifecycle.Residual;
                return new HostPreparationOutcome(false, HostResults.PreparationFailed, _state, binding, "ShutdownCleanup", [.. attempt.CleanupFailures]);
            }
            _state = HostLifecycle.Detached;
            return new HostPreparationOutcome(true, HResults.S_OK, _state, binding);
        }
    }
}
