using CalcDb.Foundation;

namespace CalcDb.Values.Portable;

/// <summary>
/// Host binding lifecycle states matching II-13 §27 Figure F-156 (<c>DetachHost</c>): separates new-entry admission
/// from retained executable ownership.
/// </summary>
public enum PortableHostBindingState
{
    Preparing,
    Active,
    Stopping,
    Draining,
    Residual,
    Detached,
}

/// <summary>
/// Genuine portable COM-equivalent object identity contract (W-02/portable-services; FND-FACTORY, II-13 §6, T-INT-04/17/18/48).
/// Objects retain their originating <see cref="HostBindingId"/> and <see cref="ProgramGenerationId"/> immutably.
/// </summary>
public interface IPortableObject
{
    Guid ControllingIdentity { get; }
    HostBindingId HostBinding { get; }
    ProgramGenerationId ProgramGeneration { get; }
    int RefCount { get; }
    bool SupportsInterface(Guid interfaceId);
    int AddRef();
    int Release();
}

/// <summary>
/// Base helper for portable objects that tracks balanced reference counts and notifies an optional lifetime callback
/// on final release (outside any internal registry lock).
/// </summary>
public abstract class PortableObjectBase : IPortableObject
{
    private readonly HashSet<Guid> _supportedInterfaces;
    private readonly Action? _onFinalRelease;
    private int _refCount = 1;

    protected PortableObjectBase(
        Guid controllingIdentity,
        HostBindingId hostBinding,
        ProgramGenerationId programGeneration,
        IEnumerable<Guid> supportedInterfaces,
        Action? onFinalRelease = null)
    {
        ControllingIdentity = controllingIdentity;
        HostBinding = hostBinding;
        ProgramGeneration = programGeneration;
        _supportedInterfaces = [PortableHResults.IidIUnknown, .. supportedInterfaces];
        _onFinalRelease = onFinalRelease;
    }

    public Guid ControllingIdentity { get; }
    public HostBindingId HostBinding { get; }
    public ProgramGenerationId ProgramGeneration { get; }
    public int RefCount => Volatile.Read(ref _refCount);

    public bool SupportsInterface(Guid interfaceId) => _supportedInterfaces.Contains(interfaceId);

    public int AddRef() => Interlocked.Increment(ref _refCount);

    public int Release()
    {
        int remaining = Interlocked.Decrement(ref _refCount);
        if (remaining < 0)
        {
            Interlocked.Increment(ref _refCount);
            throw new InvalidOperationException("Portable object Release called after final release.");
        }
        if (remaining == 0)
        {
            OnFinalReleaseCore();
            _onFinalRelease?.Invoke();
        }
        return remaining;
    }

    protected virtual void OnFinalReleaseCore() { }
}

/// <summary>
/// Portable <c>IClassFactory</c>-equivalent bound to one <see cref="ActiveDeploymentBinding"/> (W-02/portable-services;
/// FND-FACTORY, II-13 §§6, 27, T-INT-17/18/42/48/49/56/57). Never silently falls back to standalone when host binding
/// is absent, stopping, draining, residual, or detached.
/// </summary>
public sealed class PortableClassFactory : IDisposable
{
    private readonly PortableActivationRegistry _registry;
    private readonly Func<ActiveDeploymentBinding, IPortableObject?, Action, IPortableObject> _activator;
    private int _refCount = 1;
    private int _serverLocks;
    private int _disposed;

    internal PortableClassFactory(
        PortableActivationRegistry registry,
        ActiveDeploymentBinding binding,
        Guid clsid,
        string? progId,
        bool supportsAggregation,
        Func<ActiveDeploymentBinding, IPortableObject?, Action, IPortableObject> activator)
    {
        _registry = registry;
        Clsid = clsid;
        ProgId = progId;
        SupportsAggregation = supportsAggregation;
        _activator = activator;
        HostBinding = binding.HostBinding;
        ProgramGeneration = binding.ProgramGeneration;
    }

    public Guid Clsid { get; }
    public string? ProgId { get; }
    public bool SupportsAggregation { get; }
    public HostBindingId HostBinding { get; }
    public ProgramGenerationId ProgramGeneration { get; }
    public int RefCount => Volatile.Read(ref _refCount);
    public int ServerLockCount => Volatile.Read(ref _serverLocks);
    public PortableServiceProvenance Provenance => _registry.Provenance;

    public int AddRef()
    {
        int current = Volatile.Read(ref _refCount);
        while (current > 0)
        {
            int prev = Interlocked.CompareExchange(ref _refCount, current + 1, current);
            if (prev == current)
            {
                return current + 1;
            }
            current = prev;
        }
        throw new ObjectDisposedException(nameof(PortableClassFactory), "Cannot AddRef a released class factory.");
    }

    /// <summary>
    /// Creates an object instance (<c>IClassFactory::CreateInstance</c>, II-13 §6 <c>fnd-createinstance</c>, T-INT-18/48).
    /// Enforces aggregation rules (<c>CLASS_E_NOAGGREGATION</c> / <c>IID_IUnknown</c>), forwards <paramref name="outerUnknown"/>
    /// to aggregation-capable activators, and requires an <see cref="PortableHostBindingState.Active"/> binding (no standalone fallback).
    /// </summary>
    public PortableServiceResult<IPortableObject> CreateInstance(IPortableObject? outerUnknown, Guid requestedInterfaceId)
    {
        if (RefCount <= 0)
        {
            return PortableServiceResult.Fail<IPortableObject>(
                PortableHResults.E_UNEXPECTED,
                "Factory.Disposed",
                "Cannot call CreateInstance on a released class factory.");
        }

        if (outerUnknown is not null)
        {
            if (!SupportsAggregation)
            {
                return PortableServiceResult.Fail<IPortableObject>(
                    PortableHResults.CLASS_E_NOAGGREGATION,
                    "Factory.AggregationNotSupported",
                    $"Class '{Clsid:D}' does not support COM aggregation (II-13 §6, T-INT-18).");
            }
            if (requestedInterfaceId != PortableHResults.IidIUnknown)
            {
                return PortableServiceResult.Fail<IPortableObject>(
                    PortableHResults.E_NOINTERFACE,
                    "Factory.AggregationRequiresIUnknown",
                    $"Aggregated creation of class '{Clsid:D}' must request IID_IUnknown.");
            }
        }

        if (!_registry.TryBeginObjectCreation(out ActiveDeploymentBinding? binding, out PortableServiceFailure? stateFail))
        {
            return PortableServiceResult.Fail<IPortableObject>(stateFail!);
        }

        IPortableObject? instance;
        try
        {
            instance = _activator(binding!, outerUnknown, _registry.OnObjectFinalReleased);
        }
        catch (Exception ex)
        {
            _registry.OnObjectFinalReleased();
            return PortableServiceResult.Fail<IPortableObject>(
                PortableHResults.E_FAIL,
                "Factory.ActivatorException",
                $"Activator for class '{Clsid:D}' threw {ex.GetType().Name}: {ex.Message}");
        }

        if (instance is null)
        {
            _registry.OnObjectFinalReleased();
            return PortableServiceResult.Fail<IPortableObject>(
                PortableHResults.E_FAIL,
                "Factory.ActivatorReturnedNull",
                $"Activator for class '{Clsid:D}' returned null.");
        }

        if (!instance.SupportsInterface(requestedInterfaceId))
        {
            instance.Release();
            return PortableServiceResult.Fail<IPortableObject>(
                PortableHResults.E_NOINTERFACE,
                "Factory.InterfaceNotSupported",
                $"Created instance of '{Clsid:D}' does not support interface '{requestedInterfaceId:D}'.");
        }

        return PortableServiceResult.Ok<IPortableObject>(instance);
    }

    /// <summary>
    /// Adjusts the factory's server lock count independently from factory references and live object counts
    /// (<c>IClassFactory::LockServer</c>, II-13 §6 <c>fnd-lockserver</c>, T-INT-17).
    /// </summary>
    public int LockServer(bool @lock)
    {
        if (RefCount <= 0)
        {
            return PortableHResults.E_UNEXPECTED;
        }

        if (@lock)
        {
            Interlocked.Increment(ref _serverLocks);
            _registry.IncrementServerLock();
            return PortableHResults.S_OK;
        }

        int current = Volatile.Read(ref _serverLocks);
        while (current > 0)
        {
            int prev = Interlocked.CompareExchange(ref _serverLocks, current - 1, current);
            if (prev == current)
            {
                _registry.DecrementServerLock();
                return PortableHResults.S_OK;
            }
            current = prev;
        }

        return PortableHResults.E_UNEXPECTED;
    }

    public int Release()
    {
        int current = Volatile.Read(ref _refCount);
        while (current > 0)
        {
            int prev = Interlocked.CompareExchange(ref _refCount, current - 1, current);
            if (prev == current)
            {
                int remaining = current - 1;
                if (remaining == 0)
                {
                    _registry.OnFactoryReleased();
                }
                return remaining;
            }
            current = prev;
        }
        throw new InvalidOperationException("PortableClassFactory Release called after final release.");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        if (Volatile.Read(ref _refCount) > 0)
        {
            Release();
        }
    }
}

/// <summary>
/// Portable class-factory and host-activation registry tied to an <see cref="ActiveDeploymentBinding"/>
/// (W-02/portable-services; FND-FACTORY, II-13 §§6, 26–27 F-156, T-INT-17/18/31/48/49/53/56/57, T-PLAT-01/02).
/// Refuses activation before bootstrap, during detach, or when residual; never silently falls back to standalone.
/// </summary>
public sealed class PortableActivationRegistry
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, ClassEntry> _byClsid = [];
    private readonly Dictionary<string, Guid> _byProgId = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<PortableTypeLibrary> _boundTypeLibraries = [];
    private PortableHostBindingState _state;
    private ActiveDeploymentBinding? _activeBinding;
    private int _liveObjectCount;
    private int _activeFactoryCount;
    private int _totalServerLocks;
    private int _inFlightCalls;

    private PortableActivationRegistry(
        PortableHostBindingState initialState,
        ActiveDeploymentBinding? activeBinding,
        TargetDeclaration targetDeclaration)
    {
        _state = initialState;
        _activeBinding = activeBinding;
        TargetDeclaration = targetDeclaration;
        Provenance = PortableServiceProvenance.ConstructedModel(targetDeclaration);
    }

    public TargetDeclaration TargetDeclaration { get; }
    public PortableServiceProvenance Provenance { get; }

    public PortableHostBindingState State
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    public ActiveDeploymentBinding? ActiveBinding
    {
        get
        {
            lock (_gate)
            {
                return _activeBinding;
            }
        }
    }

    public int LiveObjectCount => Volatile.Read(ref _liveObjectCount);
    public int ActiveFactoryCount => Volatile.Read(ref _activeFactoryCount);
    public int TotalServerLocks => Volatile.Read(ref _totalServerLocks);
    public int InFlightCalls => Volatile.Read(ref _inFlightCalls);

    /// <summary>Creates a registry in <see cref="PortableHostBindingState.Preparing"/> (before host bootstrap completes).</summary>
    public static PortableActivationRegistry CreateUnbound(TargetDeclaration expectedTarget)
    {
        ArgumentNullException.ThrowIfNull(expectedTarget);
        return new PortableActivationRegistry(PortableHostBindingState.Preparing, null, expectedTarget);
    }

    /// <summary>Creates an <see cref="PortableHostBindingState.Active"/> registry bound to a published <see cref="ActiveDeploymentBinding"/>.</summary>
    public static PortableServiceResult<PortableActivationRegistry> CreateForBinding(
        ActiveDeploymentBinding binding,
        TargetDeclaration expectedTarget)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(expectedTarget);

        TargetCompatibilityResult abi = TargetDeclarationValidator.ValidateCompatibility(expectedTarget, binding.TargetDeclaration);
        if (!abi.IsCompatible)
        {
            return PortableServiceResult.Fail<PortableActivationRegistry>(
                PortableHResults.E_INVALIDARG,
                "Activation.TargetAbiMismatch",
                $"Deployment binding target '{binding.TargetDeclaration.Target}' does not match expected '{expectedTarget.Target}': {abi.Mismatches[0].Field}.");
        }

        return PortableServiceResult.Ok<PortableActivationRegistry>(
            new PortableActivationRegistry(PortableHostBindingState.Active, binding, binding.TargetDeclaration));
    }

    /// <summary>Publishes an <see cref="ActiveDeploymentBinding"/> to move a <c>Preparing</c> registry into <c>Active</c>.</summary>
    public PortableServiceResult<bool> PublishBinding(ActiveDeploymentBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        TargetCompatibilityResult abi = TargetDeclarationValidator.ValidateCompatibility(TargetDeclaration, binding.TargetDeclaration);
        if (!abi.IsCompatible)
        {
            return PortableServiceResult.Fail<bool>(
                PortableHResults.E_INVALIDARG,
                "Activation.TargetAbiMismatch",
                $"Cannot publish incompatible target '{binding.TargetDeclaration.Target}': {abi.Mismatches[0].Field}.");
        }

        lock (_gate)
        {
            if (_state != PortableHostBindingState.Preparing)
            {
                return PortableServiceResult.Fail<bool>(
                    PortableHResults.E_UNEXPECTED,
                    "Activation.InvalidStateForPublish",
                    $"Cannot publish host binding from state '{_state}'.");
            }

            _activeBinding = binding;
            _state = PortableHostBindingState.Active;
            return PortableServiceResult.Ok<bool>(true);
        }
    }

    /// <summary>
    /// Attaches a <see cref="PortableTypeLibrary"/> after validating target declaration compatibility so its active
    /// descriptor leases participate in unload eligibility.
    /// </summary>
    public PortableServiceResult<bool> AttachTypeLibrary(PortableTypeLibrary library)
    {
        ArgumentNullException.ThrowIfNull(library);
        TargetCompatibilityResult abi = TargetDeclarationValidator.ValidateCompatibility(TargetDeclaration, library.TargetDeclaration);
        if (!abi.IsCompatible)
        {
            return PortableServiceResult.Fail<bool>(
                PortableHResults.E_INVALIDARG,
                "Activation.TypeLibraryTargetMismatch",
                $"Cannot attach type library '{library.Name}' with target '{library.TargetDeclaration.Target}' to activation registry targeting '{TargetDeclaration.Target}': {abi.Mismatches[0].Field}.");
        }

        lock (_gate)
        {
            if (!_boundTypeLibraries.Contains(library))
            {
                _boundTypeLibraries.Add(library);
            }
        }
        return PortableServiceResult.Ok<bool>(true);
    }

    /// <summary>Registers a non-aggregatable class activator with optional ProgID mapping.</summary>
    public PortableServiceResult<bool> RegisterClass(
        Guid clsid,
        string? progId,
        Func<ActiveDeploymentBinding, Action, IPortableObject> activator)
    {
        ArgumentNullException.ThrowIfNull(activator);
        return RegisterClass(clsid, progId, (binding, _, onRelease) => activator(binding, onRelease), supportsAggregation: false);
    }

    /// <summary>
    /// Registers a class activator that explicitly receives <c>outerUnknown</c> when <paramref name="supportsAggregation"/>
    /// is <c>true</c> (II-13 §6, T-INT-18: <c>outerUnknown</c> is never silently ignored).
    /// </summary>
    public PortableServiceResult<bool> RegisterClass(
        Guid clsid,
        string? progId,
        Func<ActiveDeploymentBinding, IPortableObject?, Action, IPortableObject> activator,
        bool supportsAggregation)
    {
        ArgumentNullException.ThrowIfNull(activator);
        if (clsid == Guid.Empty)
        {
            return PortableServiceResult.Fail<bool>(
                PortableHResults.E_INVALIDARG,
                "Activation.EmptyClsid",
                "CLSID cannot be Guid.Empty.");
        }

        lock (_gate)
        {
            if (_state is PortableHostBindingState.Stopping or PortableHostBindingState.Draining or PortableHostBindingState.Residual or PortableHostBindingState.Detached)
            {
                return PortableServiceResult.Fail<bool>(
                    PortableHResults.E_UNEXPECTED,
                    "Activation.RegistryNotAcceptingRegistrations",
                    $"Cannot register class '{clsid:D}' while activation registry is '{_state}'.");
            }

            if (_byClsid.ContainsKey(clsid))
            {
                return PortableServiceResult.Fail<bool>(
                    PortableHResults.E_INVALIDARG,
                    "Activation.DuplicateClsid",
                    $"CLSID '{clsid:D}' is already registered.");
            }

            if (!string.IsNullOrWhiteSpace(progId) && _byProgId.ContainsKey(progId))
            {
                return PortableServiceResult.Fail<bool>(
                    PortableHResults.E_INVALIDARG,
                    "Activation.DuplicateProgId",
                    $"ProgID '{progId}' is already registered.");
            }

            _byClsid.Add(clsid, new ClassEntry(clsid, progId, supportsAggregation, activator));
            if (!string.IsNullOrWhiteSpace(progId))
            {
                _byProgId.Add(progId, clsid);
            }
            return PortableServiceResult.Ok<bool>(true);
        }
    }

    /// <summary>Resolves a registered ProgID to its CLSID only when the host binding is <see cref="PortableHostBindingState.Active"/>.</summary>
    public PortableServiceResult<Guid> ResolveProgId(string progId)
    {
        if (string.IsNullOrWhiteSpace(progId))
        {
            return PortableServiceResult.Fail<Guid>(
                PortableHResults.E_INVALIDARG,
                "Activation.EmptyProgId",
                "ProgID cannot be empty.");
        }

        lock (_gate)
        {
            if (_state != PortableHostBindingState.Active || _activeBinding is null)
            {
                return PortableServiceResult.Fail<Guid>(
                    PortableHResults.CLASS_E_CLASSNOTAVAILABLE,
                    "Activation.HostBindingNotActive",
                    $"Cannot resolve ProgID '{progId}' while host binding state is '{_state}'; standalone fallback is prohibited (T-INT-48/49).");
            }

            if (_byProgId.TryGetValue(progId, out Guid clsid))
            {
                return PortableServiceResult.Ok<Guid>(clsid);
            }

            return PortableServiceResult.Fail<Guid>(
                PortableHResults.CLASS_E_CLASSNOTAVAILABLE,
                "Activation.ProgIdNotFound",
                $"ProgID '{progId}' is not registered in this portable host binding.");
        }
    }

    /// <summary>
    /// Retrieves a retained <see cref="PortableClassFactory"/> (<c>DllGetClassObject</c> equivalent).
    /// Refuses with <see cref="PortableHResults.CLASS_E_CLASSNOTAVAILABLE"/> whenever the binding is not <c>Active</c>.
    /// </summary>
    public PortableServiceResult<PortableClassFactory> GetClassObject(Guid clsid)
    {
        ClassEntry? entry;
        ActiveDeploymentBinding? capturedBinding;
        lock (_gate)
        {
            if (_state != PortableHostBindingState.Active || _activeBinding is null)
            {
                return PortableServiceResult.Fail<PortableClassFactory>(
                    PortableHResults.CLASS_E_CLASSNOTAVAILABLE,
                    "Activation.HostBindingNotActive",
                    $"Cannot activate class '{clsid:D}' while host binding state is '{_state}'; standalone fallback is prohibited (T-INT-48/49).");
            }

            if (!_byClsid.TryGetValue(clsid, out entry))
            {
                return PortableServiceResult.Fail<PortableClassFactory>(
                    PortableHResults.CLASS_E_CLASSNOTAVAILABLE,
                    "Activation.ClassNotRegistered",
                    $"Class '{clsid:D}' is not registered in this portable host binding.");
            }

            capturedBinding = _activeBinding;
            Interlocked.Increment(ref _activeFactoryCount);
        }

        PortableClassFactory factory = new(this, capturedBinding, entry.Clsid, entry.ProgId, entry.SupportsAggregation, entry.Activator);
        return PortableServiceResult.Ok<PortableClassFactory>(factory);
    }

    /// <summary>
    /// Reports unload eligibility (<c>DllCanUnloadNow</c>, II-13 §26, T-INT-17/31): true only when no live objects,
    /// retained factories, server locks, active type-info descriptor leases, or in-flight calls remain.
    /// </summary>
    public bool CanUnloadNow()
    {
        lock (_gate)
        {
            return IsUnloadEligibleLocked();
        }
    }

    /// <summary>
    /// Initiates host detach (<c>DetachHost</c>, II-13 §27 Figure F-156): stops new class discovery and transitions
    /// <c>Active -> Stopping -> Draining -> Residual</c> (if retained owners survive) or <c>Detached</c> immediately.
    /// </summary>
    public PortableHostBindingState BeginDetach()
    {
        lock (_gate)
        {
            if (_state == PortableHostBindingState.Detached)
            {
                return _state;
            }

            _state = PortableHostBindingState.Stopping;
            _state = PortableHostBindingState.Draining;
            _state = IsUnloadEligibleLocked()
                ? PortableHostBindingState.Detached
                : PortableHostBindingState.Residual;
            return _state;
        }
    }

    /// <summary>Re-evaluates <c>Residual -> Detached</c> once external leases (e.g., type-library leases) settle.</summary>
    public PortableHostBindingState RefreshDetachState()
    {
        lock (_gate)
        {
            if (_state == PortableHostBindingState.Residual && IsUnloadEligibleLocked())
            {
                _state = PortableHostBindingState.Detached;
            }
            return _state;
        }
    }

    internal bool TryBeginObjectCreation(out ActiveDeploymentBinding? binding, out PortableServiceFailure? failure)
    {
        lock (_gate)
        {
            if (_state != PortableHostBindingState.Active || _activeBinding is null)
            {
                binding = null;
                failure = new PortableServiceFailure(
                    PortableHResults.CLASS_E_CLASSNOTAVAILABLE,
                    "Factory.HostBindingNotActive",
                    $"Cannot create object while host binding state is '{_state}'; standalone fallback is prohibited (T-INT-48/49).");
                return false;
            }

            binding = _activeBinding;
            failure = null;
            Interlocked.Increment(ref _liveObjectCount);
            return true;
        }
    }

    internal void OnObjectFinalReleased()
    {
        Interlocked.Decrement(ref _liveObjectCount);
        RefreshDetachState();
    }

    internal void OnFactoryReleased()
    {
        Interlocked.Decrement(ref _activeFactoryCount);
        RefreshDetachState();
    }

    internal void IncrementServerLock() => Interlocked.Increment(ref _totalServerLocks);

    internal void DecrementServerLock()
    {
        Interlocked.Decrement(ref _totalServerLocks);
        RefreshDetachState();
    }

    internal bool TryEnterCall(
        HostBindingId expectedHostBinding,
        ProgramGenerationId expectedGeneration,
        out PortableServiceFailure? failure)
    {
        lock (_gate)
        {
            if (_state != PortableHostBindingState.Active || _activeBinding is null)
            {
                failure = new PortableServiceFailure(
                    PortableHResults.E_UNEXPECTED,
                    "HostExtension.HostBindingNotActive",
                    $"Cannot enter host call while host binding state is '{_state}'.");
                return false;
            }

            if (_activeBinding.HostBinding != expectedHostBinding ||
                _activeBinding.ProgramGeneration != expectedGeneration)
            {
                failure = new PortableServiceFailure(
                    PortableHResults.E_UNEXPECTED,
                    "HostExtension.BindingGenerationMismatch",
                    $"Host extension binding ({expectedHostBinding.Value}, gen {expectedGeneration.Value}) does not match active binding ({_activeBinding.HostBinding.Value}, gen {_activeBinding.ProgramGeneration.Value}).");
                return false;
            }

            Interlocked.Increment(ref _inFlightCalls);
            failure = null;
            return true;
        }
    }

    internal void ExitCall()
    {
        Interlocked.Decrement(ref _inFlightCalls);
        RefreshDetachState();
    }

    private bool IsUnloadEligibleLocked()
    {
        if (Volatile.Read(ref _liveObjectCount) > 0 ||
            Volatile.Read(ref _activeFactoryCount) > 0 ||
            Volatile.Read(ref _totalServerLocks) > 0 ||
            Volatile.Read(ref _inFlightCalls) > 0)
        {
            return false;
        }

        foreach (PortableTypeLibrary lib in _boundTypeLibraries)
        {
            if (lib.TotalActiveLeases > 0)
            {
                return false;
            }
        }

        return true;
    }

    private sealed record ClassEntry(
        Guid Clsid,
        string? ProgId,
        bool SupportsAggregation,
        Func<ActiveDeploymentBinding, IPortableObject?, Action, IPortableObject> Activator);
}

/// <summary>
/// Host-extension function metadata (<c>HOST-PORT</c>, II-13 §28): declares portability and required host capabilities
/// so a native desktop provider is never silently reused in the browser merely because its function name matches.
/// </summary>
public sealed record PortableHostFunctionDescriptor
{
    public required string Name { get; init; }
    public required bool IsPortable { get; init; }
    public required TargetDeclaration TargetDeclaration { get; init; }
    public IReadOnlyList<string> RequiredCapabilities { get; init; } = [];
    public IReadOnlyList<PortableParameterDescriptor> Parameters { get; init; } = [];
    public VarType ReturnType { get; init; } = VarType.Variant;
}

/// <summary>
/// Portable host-extension function/resolver registry (<c>HOST-PORT</c>, II-13 §§27–28, T-INT-50/53/56/57):
/// validates target portability, host capabilities, owned argument/result capture lifecycle, and clean revocation
/// that blocks future entries without aborting or replaying an already-admitted in-flight invocation.
/// </summary>
public sealed unsafe class PortableHostExtensionRegistry
{
    private readonly Lock _gate = new();
    private readonly ActiveDeploymentBinding _binding;
    private readonly HashSet<string> _admittedCapabilities;
    private readonly Dictionary<string, RegisteredFunction> _byName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<ulong, RegisteredFunction> _byToken = [];
    private ulong _nextToken = 1;
    private int _inFlightInvocations;

    public PortableHostExtensionRegistry(
        ActiveDeploymentBinding binding,
        IEnumerable<string>? admittedCapabilities = null)
    {
        ArgumentNullException.ThrowIfNull(binding);
        _binding = binding;
        _admittedCapabilities = new HashSet<string>(
            admittedCapabilities ?? binding.RetainedOwners,
            StringComparer.OrdinalIgnoreCase);
        Provenance = PortableServiceProvenance.ConstructedModel(binding.TargetDeclaration);
    }

    public ActiveDeploymentBinding Binding => _binding;
    public PortableServiceProvenance Provenance { get; }
    public int InFlightInvocations => Volatile.Read(ref _inFlightInvocations);

    public int RegisteredCount
    {
        get
        {
            lock (_gate)
            {
                return _byToken.Count;
            }
        }
    }

    /// <summary>
    /// Registers a host-extension function and returns its revocation token.
    /// Rejects non-portable desktop providers on portable targets (<c>Wasm32Browser</c> / <c>PortableNativeNonWindows</c>),
    /// incompatible target declarations, or missing required capabilities (II-13 §28).
    /// </summary>
    public PortableServiceResult<ulong> RegisterFunction(
        PortableHostFunctionDescriptor descriptor,
        Func<IReadOnlyList<OwnedVariant>, AllocationBudget, PortableServiceResult<OwnedVariant>> handler)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(handler);

        if (string.IsNullOrWhiteSpace(descriptor.Name))
        {
            return PortableServiceResult.Fail<ulong>(
                PortableHResults.E_INVALIDARG,
                "HostExtension.EmptyName",
                "Host function name cannot be empty.");
        }

        if (_binding.TargetKind != DeploymentTargetKind.WindowsX64 && !descriptor.IsPortable)
        {
            return PortableServiceResult.Fail<ulong>(
                PortableHResults.E_NOTIMPL,
                "HostExtension.NotPortableToTarget",
                $"Desktop-only host function '{descriptor.Name}' cannot be registered on target '{_binding.TargetKind}' (II-13 §28).");
        }

        TargetCompatibilityResult abi = TargetDeclarationValidator.ValidateCompatibility(
            _binding.TargetDeclaration,
            descriptor.TargetDeclaration);
        if (!abi.IsCompatible)
        {
            return PortableServiceResult.Fail<ulong>(
                PortableHResults.E_INVALIDARG,
                "HostExtension.TargetAbiMismatch",
                $"Host function '{descriptor.Name}' target '{descriptor.TargetDeclaration.Target}' is incompatible with binding target '{_binding.TargetDeclaration.Target}': {abi.Mismatches[0].Field}.");
        }

        foreach (string cap in descriptor.RequiredCapabilities)
        {
            if (!_admittedCapabilities.Contains(cap))
            {
                return PortableServiceResult.Fail<ulong>(
                    PortableHResults.E_NOTIMPL,
                    "HostExtension.MissingCapability",
                    $"Host function '{descriptor.Name}' requires capability '{cap}', which is not admitted in binding {_binding.HostBinding.Value}.");
            }
        }

        lock (_gate)
        {
            if (_byName.ContainsKey(descriptor.Name))
            {
                return PortableServiceResult.Fail<ulong>(
                    PortableHResults.E_INVALIDARG,
                    "HostExtension.DuplicateName",
                    $"Host function '{descriptor.Name}' is already registered.");
            }

            ulong token = _nextToken++;
            RegisteredFunction entry = new(token, descriptor, handler);
            _byName.Add(descriptor.Name, entry);
            _byToken.Add(token, entry);
            return PortableServiceResult.Ok<ulong>(token);
        }
    }

    /// <summary>
    /// Revokes a registered host function by token: future invocations are refused immediately while any already-admitted
    /// in-flight invocation completes normally without replay (T-INT-50).
    /// </summary>
    public bool RevokeFunction(ulong token)
    {
        lock (_gate)
        {
            if (!_byToken.Remove(token, out RegisteredFunction? entry))
            {
                return false;
            }
            entry.Revoked = true;
            _byName.Remove(entry.Descriptor.Name);
            return true;
        }
    }

    /// <summary>Revokes all registered host functions (host detach / capability revocation, T-INT-53).</summary>
    public int RevokeAll()
    {
        lock (_gate)
        {
            int count = _byToken.Count;
            foreach (RegisteredFunction entry in _byToken.Values)
            {
                entry.Revoked = true;
            }
            _byToken.Clear();
            _byName.Clear();
            return count;
        }
    }

    /// <summary>
    /// Resolves and invokes a registered host function with owned argument capture via <see cref="ValueCapture.Capture"/>
    /// outside internal latches, validating argument count and cleaning up all prepared argument copies in <c>finally</c>.
    /// </summary>
    public PortableServiceResult<OwnedVariant> InvokeFunction(
        string name,
        IReadOnlyList<OwnedVariant> arguments,
        AllocationBudget budget,
        PortableActivationRegistry? activationRegistry = null)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(budget);

        if (string.IsNullOrWhiteSpace(name))
        {
            return PortableServiceResult.Fail<OwnedVariant>(
                PortableHResults.E_INVALIDARG,
                "HostExtension.EmptyName",
                "Host function name cannot be empty.");
        }

        bool enteredActivationCall = false;
        if (activationRegistry is not null)
        {
            if (!activationRegistry.TryEnterCall(_binding.HostBinding, _binding.ProgramGeneration, out PortableServiceFailure? callFail))
            {
                return PortableServiceResult.Fail<OwnedVariant>(callFail!);
            }
            enteredActivationCall = true;
        }

        List<OwnedVariant> capturedArgs = new(arguments.Count);
        long reservedBefore = budget.Reserved;
        long? argsReserved = null;
        Interlocked.Increment(ref _inFlightInvocations);
        try
        {
            RegisteredFunction? entry;
            lock (_gate)
            {
                if (!_byName.TryGetValue(name, out entry) || entry.Revoked)
                {
                    return PortableServiceResult.Fail<OwnedVariant>(
                        PortableHResults.DISP_E_UNKNOWNNAME,
                        "HostExtension.FunctionNotRegisteredOrRevoked",
                        $"Host function '{name}' is not registered or has been revoked.");
                }
            }

            int requiredArgs = 0;
            foreach (PortableParameterDescriptor p in entry.Descriptor.Parameters)
            {
                if (!p.IsOptional)
                {
                    requiredArgs++;
                }
            }
            int maxArgs = entry.Descriptor.Parameters.Count;
            if (arguments.Count < requiredArgs || arguments.Count > maxArgs)
            {
                return PortableServiceResult.Fail<OwnedVariant>(
                    PortableHResults.DISP_E_BADPARAMCOUNT,
                    "HostExtension.BadParamCount",
                    $"Host function '{name}' expects {requiredArgs}..{maxArgs} argument(s), got {arguments.Count}.");
            }

            for (int i = 0; i < arguments.Count; i++)
            {
                CaptureResult cap = ValueCapture.Capture(arguments[i].Pointer, CaptureContract.ByValue, budget);
                if (!cap.Succeeded)
                {
                    return PortableServiceResult.Fail<OwnedVariant>(
                        PortableCallFrame.MapCaptureFailureHResult(cap.Failure!),
                        $"HostExtension.ArgumentCaptureFailed.{cap.Failure!.Kind}",
                        cap.Failure.Detail,
                        argErr: i);
                }
                capturedArgs.Add(cap.Value!);
            }

            argsReserved = Math.Max(0, budget.Reserved - reservedBefore);

            // Invoke handler strictly outside internal locks (II-13 §27/28, T-INT-50).
            return entry.Handler(capturedArgs, budget);
        }
        catch (Exception ex)
        {
            return PortableServiceResult.Fail<OwnedVariant>(
                PortableHResults.DISP_E_EXCEPTION,
                "HostExtension.HandlerException",
                $"Host function '{name}' threw {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            for (int i = capturedArgs.Count - 1; i >= 0; i--)
            {
                capturedArgs[i].Dispose();
            }

            long toRelease = argsReserved ?? Math.Max(0, budget.Reserved - reservedBefore);
            if (toRelease > 0)
            {
                budget.Release(toRelease);
            }

            if (enteredActivationCall)
            {
                activationRegistry!.ExitCall();
            }
            Interlocked.Decrement(ref _inFlightInvocations);
        }
    }

    private sealed class RegisteredFunction(
        ulong token,
        PortableHostFunctionDescriptor descriptor,
        Func<IReadOnlyList<OwnedVariant>, AllocationBudget, PortableServiceResult<OwnedVariant>> handler)
    {
        public ulong Token { get; } = token;
        public PortableHostFunctionDescriptor Descriptor { get; } = descriptor;
        public Func<IReadOnlyList<OwnedVariant>, AllocationBudget, PortableServiceResult<OwnedVariant>> Handler { get; } = handler;
        public bool Revoked { get; set; }
    }
}
