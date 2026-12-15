using CalcDb.Foundation;
using CalcDb.Isam.Portable;
using CalcDb.Values;
using CalcDb.Values.Portable;

namespace CalcDb.Catalog.Browser;

/// <summary>
/// Browser target runtime for <c>W-08/portable-caller</c> (<c>69q3</c>, <c>II-16 §24</c> p.545 &amp; p.757–758,
/// <c>II-14 §§1–5</c>, <c>II-13 §§6–14, 26–32</c>): composes <c>W-02/portable-domain</c>, <c>W-02/portable-services</c>
/// (<see cref="PortableActivationRegistry"/>, <see cref="PortableClassFactory"/>, <see cref="PortableTypeLibrary"/>,
/// <see cref="PortableDispatchCoordinator"/>, <see cref="PortableEnumVariant"/>, <see cref="PortableErrorSlotRegistry"/>,
/// <see cref="PortableHostExtensionRegistry"/>, <see cref="PortableConnectionPointContainer"/>), and
/// <c>W-04/browser-reader-cursor</c> behind an honest constructed-model provenance
/// (<c>IsObservedBrowserRuntime = false</c>, <c>IsObservedPortableRuntime = false</c>).
/// </summary>
public sealed class BrowserPortableCallerRuntime : IDisposable
{
    private readonly Lock _gate = new();
    private readonly List<PortableDaoDbEngine> _liveEngines = [];
    private readonly HashSet<CallDomainId> _allocatedErrorDomains = [];
    private readonly Dictionary<string, (StorageRouteKind RouteKind, int ActiveReaders)> _cooperatingRoutes = new(StringComparer.Ordinal);
    private int _disposed;

    private BrowserPortableCallerRuntime(
        ActiveDeploymentBinding activeBinding,
        PortableCallerProvenance provenance,
        PortableTypeLibrary typeLibrary,
        PortableActivationRegistry activationRegistry,
        PortableErrorSlotRegistry errorSlots,
        PortableHostExtensionRegistry hostExtensions,
        PortableConnectionPointContainer connectionPoints,
        PortableWasmAbiHandleTable handles,
        BrowserFileRouteRegistry fileRoutes,
        IBrowserDatabaseRouteProvider routeProvider,
        IBrowserReaderAdmissionPolicy? readerAdmissionPolicy,
        IBrowserQueryWriteSeam? queryWriteSeam)
    {
        ActiveBinding = activeBinding;
        RuntimeDomain = DomainParticipantContext.FromBinding(activeBinding);
        Provenance = provenance;
        TypeLibrary = typeLibrary;
        ActivationRegistry = activationRegistry;
        ErrorSlots = errorSlots;
        HostExtensions = hostExtensions;
        ConnectionPoints = connectionPoints;
        Handles = handles;
        FileRoutes = fileRoutes;
        RouteProvider = routeProvider;
        ReaderAdmissionPolicy = readerAdmissionPolicy;
        QueryWriteSeam = queryWriteSeam;
    }

    public ActiveDeploymentBinding ActiveBinding { get; }
    public DomainParticipantContext RuntimeDomain { get; }
    public PortableCallerProvenance Provenance { get; }
    public PortableTypeLibrary TypeLibrary { get; }
    public PortableActivationRegistry ActivationRegistry { get; }
    public PortableErrorSlotRegistry ErrorSlots { get; }
    public PortableHostExtensionRegistry HostExtensions { get; }
    public PortableConnectionPointContainer ConnectionPoints { get; }
    public PortableWasmAbiHandleTable Handles { get; }
    public BrowserFileRouteRegistry FileRoutes { get; }
    public IBrowserDatabaseRouteProvider RouteProvider { get; }
    public IBrowserReaderAdmissionPolicy? ReaderAdmissionPolicy { get; }
    public IBrowserQueryWriteSeam? QueryWriteSeam { get; }

    /// <summary>Honest provenance marker: always <c>false</c> for constructed-model browser runs (<c>R-WASM-1</c>).</summary>
    public bool IsObservedBrowserRuntime => Provenance.IsObservedBrowserRuntime;

    /// <summary>Honest provenance marker: always <c>false</c> for constructed-model portable-service runs (<c>I-FOUNDATION-1</c>).</summary>
    public bool IsObservedPortableRuntime => Provenance.IsObservedPortableRuntime;

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>
    /// Instantiates the browser target of <c>W-08/portable-caller</c> over a validated <see cref="ActiveDeploymentBinding"/>.
    /// Explicitly refuses <see cref="DeploymentTargetKind.PortableNativeNonWindows"/> (<c>NotModelled.PortableNativeNonWindowsTarget</c>,
    /// <c>II-16 §24</c> p.545 &amp; p.758) and <see cref="DeploymentTargetKind.WindowsX64"/> (<c>NotModelled.WindowsTargetRequiresNativeComLane</c>).
    /// </summary>
    public static PortableServiceResult<BrowserPortableCallerRuntime> TryCreateForBrowser(
        ActiveDeploymentBinding activeBinding,
        IBrowserDatabaseRouteProvider routeProvider,
        IBrowserReaderAdmissionPolicy? readerAdmissionPolicy = null,
        IEnumerable<string>? admittedHostCapabilities = null,
        BrowserFileRouteRegistry? fileRoutes = null,
        IBrowserQueryWriteSeam? queryWriteSeam = null)
    {
        ArgumentNullException.ThrowIfNull(activeBinding);
        ArgumentNullException.ThrowIfNull(routeProvider);

        PortableTargetQualificationResult targetCheck = PortableTargetSelector.ValidateBrowserBinding(activeBinding);
        if (!targetCheck.IsAdmitted || targetCheck.Provenance is null)
        {
            string code = targetCheck.RefusalCode ?? "PortableTarget.ValidationFailed";
            int hr = code.StartsWith("NotModelled.", StringComparison.Ordinal)
                ? PortableHResults.E_NOTIMPL
                : PortableHResults.E_INVALIDARG;
            return PortableServiceResult.Fail<BrowserPortableCallerRuntime>(hr, code, targetCheck.Detail);
        }

        PortableServiceResult<PortableTypeLibrary> libResult = PortableDaoTypeCatalog.CreateLibrary(activeBinding.TargetDeclaration);
        if (!libResult.Succeeded || libResult.Value is null)
        {
            return PortableServiceResult.Fail<BrowserPortableCallerRuntime>(libResult.Failure!);
        }

        PortableTypeLibrary typeLibrary = libResult.Value;
        PortableServiceResult<PortableActivationRegistry> regResult = PortableActivationRegistry.CreateForBinding(
            activeBinding,
            TargetDeclarations.Wasm32Ilp32);
        if (!regResult.Succeeded || regResult.Value is null)
        {
            return PortableServiceResult.Fail<BrowserPortableCallerRuntime>(regResult.Failure!);
        }

        PortableActivationRegistry activation = regResult.Value;
        PortableServiceResult<bool> attachLib = activation.AttachTypeLibrary(typeLibrary);
        if (!attachLib.Succeeded)
        {
            return PortableServiceResult.Fail<BrowserPortableCallerRuntime>(attachLib.Failure!);
        }

        PortableErrorSlotRegistry errorSlots = new(typeLibrary.Provenance);
        PortableHostExtensionRegistry hostExtensions = new(activeBinding, admittedHostCapabilities);
        PortableConnectionPointContainer connectionPoints = new(
            [PortableDaoTypeCatalog.IidPortableRuntimeEvents],
            typeLibrary.Provenance);
        DomainParticipantContext runtimeDomain = DomainParticipantContext.FromBinding(activeBinding);
        PortableWasmAbiHandleTable handles = new(runtimeDomain, activeBinding.TargetDeclaration);
        BrowserFileRouteRegistry effectiveRoutes = fileRoutes ?? new BrowserFileRouteRegistry();

        BrowserPortableCallerRuntime runtime = new(
            activeBinding,
            targetCheck.Provenance,
            typeLibrary,
            activation,
            errorSlots,
            hostExtensions,
            connectionPoints,
            handles,
            effectiveRoutes,
            routeProvider,
            readerAdmissionPolicy,
            queryWriteSeam);

        // Register both DAO compatibility identity (DAO.DBEngine.120) and CalcDb own identity (CalcDb.DBEngine.120).
        PortableServiceResult<bool> regCompat = activation.RegisterClass(
            PortableDaoTypeCatalog.ClsidDbEngine,
            PortableDaoTypeCatalog.DaoCompatProgId,
            (binding, onFinalRelease) => runtime.CreateDbEngineInstance(binding, onFinalRelease));
        if (!regCompat.Succeeded)
        {
            return PortableServiceResult.Fail<BrowserPortableCallerRuntime>(regCompat.Failure!);
        }

        PortableServiceResult<bool> regOwn = activation.RegisterClass(
            PortableDaoTypeCatalog.ClsidCalcDbEngine,
            PortableDaoTypeCatalog.CalcDbOwnProgId,
            (binding, onFinalRelease) => runtime.CreateDbEngineInstance(binding, onFinalRelease));
        if (!regOwn.Succeeded)
        {
            return PortableServiceResult.Fail<BrowserPortableCallerRuntime>(regOwn.Failure!);
        }

        return PortableServiceResult.Ok<BrowserPortableCallerRuntime>(runtime);
    }

    /// <summary>
    /// Activates a <see cref="PortableDaoDbEngine"/> through <see cref="PortableActivationRegistry.ResolveProgId"/>,
    /// <see cref="PortableActivationRegistry.GetClassObject"/>, and <see cref="PortableClassFactory.CreateInstance"/>,
    /// validating caller domain compatibility via <see cref="DomainPointerGuard"/> (<c>FND-FACTORY</c>, <c>T-PLAT-01/02</c>).
    /// </summary>
    public PortableServiceResult<PortableObjectHandle> ActivateDbEngine(
        DomainParticipantContext callerDomain,
        string progId = PortableDaoTypeCatalog.DaoCompatProgId,
        TargetDeclaration? callerTarget = null)
    {
        ArgumentNullException.ThrowIfNull(callerDomain);

        if (IsDisposed)
        {
            return PortableServiceResult.Fail<PortableObjectHandle>(
                PortableHResults.CLASS_E_CLASSNOTAVAILABLE,
                "Activation.RuntimeDisposed",
                "Cannot activate DBEngine on a disposed BrowserPortableCallerRuntime.");
        }

        DomainTransferResult domainCheck = DomainPointerGuard.ValidateDirectPointerTransfer(
            callerDomain,
            RuntimeDomain,
            PortableObjectHandle.MinAddress,
            "DBEngineActivation",
            callerTarget ?? ActiveBinding.TargetDeclaration,
            ActiveBinding.TargetDeclaration);
        if (!domainCheck.IsAdmitted)
        {
            return PortableServiceResult.Fail<PortableObjectHandle>(
                PortableHResults.E_INVALIDARG,
                domainCheck.Refusal!.Code,
                domainCheck.Refusal.Message,
                domainRefusal: domainCheck.Refusal);
        }

        PortableServiceResult<Guid> clsidRes = ActivationRegistry.ResolveProgId(progId);
        if (!clsidRes.Succeeded)
        {
            return PortableServiceResult.Fail<PortableObjectHandle>(clsidRes.Failure!);
        }

        PortableServiceResult<PortableClassFactory> factoryRes = ActivationRegistry.GetClassObject(clsidRes.Value);
        if (!factoryRes.Succeeded || factoryRes.Value is null)
        {
            return PortableServiceResult.Fail<PortableObjectHandle>(factoryRes.Failure!);
        }

        using PortableClassFactory factory = factoryRes.Value;
        PortableServiceResult<IPortableObject> createRes = factory.CreateInstance(
            outerUnknown: null,
            requestedInterfaceId: PortableDaoTypeCatalog.IidDbEngine);
        if (!createRes.Succeeded || createRes.Value is null)
        {
            return PortableServiceResult.Fail<PortableObjectHandle>(createRes.Failure!);
        }

        PortableDaoDbEngine engine = (PortableDaoDbEngine)createRes.Value;
        return PortableServiceResult.Ok<PortableObjectHandle>(engine.Handle);
    }

    /// <summary>Gets or creates the isolated <see cref="PortableErrorSlot"/> for <paramref name="callDomain"/> (no Win32 TLS).</summary>
    public PortableServiceResult<PortableErrorSlot> GetOrCreateErrorSlot(CallDomainId callDomain)
    {
        PortableServiceResult<PortableErrorSlot> result = ErrorSlots.GetOrCreateSlot(callDomain);
        if (result.Succeeded)
        {
            lock (_gate)
            {
                _allocatedErrorDomains.Add(callDomain);
            }
        }
        return result;
    }

    /// <summary>Resolves a typed live portable DAO object handle after enforcing <see cref="DomainPointerGuard"/>.</summary>
    public PortableServiceResult<T> ResolveHandle<T>(
        PortableObjectHandle handle,
        DomainParticipantContext callerDomain,
        TargetDeclaration? callerTarget = null,
        Guid? requiredInterfaceId = null)
        where T : class, IPortableObject =>
        Handles.Resolve<T>(handle, callerDomain, callerTarget, requiredInterfaceId);

    /// <summary>Resolves a 32-bit object handle carried inside a returned <see cref="OwnedVariant"/>.</summary>
    public PortableServiceResult<T> ResolveHandleFromVariant<T>(
        OwnedVariant handleVariant,
        DomainParticipantContext callerDomain,
        TargetDeclaration? callerTarget = null,
        Guid? requiredInterfaceId = null)
        where T : class, IPortableObject
    {
        ArgumentNullException.ThrowIfNull(handleVariant);
        if (!PortableNativeValueCodec.TryReadHandleAddress(handleVariant, out uint addr))
        {
            return PortableServiceResult.Fail<T>(
                PortableHResults.DISP_E_TYPEMISMATCH,
                "WasmAbi.ExpectedHandleVariant",
                $"Expected 32-bit portable handle token (VT_I4), got {handleVariant.Type}.");
        }
        return Handles.ResolveRawAddress<T>(addr, callerDomain, callerTarget, requiredInterfaceId);
    }

    /// <summary>Resolves a raw 32-bit address into a typed <see cref="PortableObjectHandle"/>.</summary>
    public PortableServiceResult<PortableObjectHandle> TryGetHandleFromVariant(
        OwnedVariant handleVariant,
        DomainParticipantContext callerDomain,
        TargetDeclaration? callerTarget = null)
    {
        PortableServiceResult<PortableDaoObjectBase> resolved = ResolveHandleFromVariant<PortableDaoObjectBase>(
            handleVariant,
            callerDomain,
            callerTarget);
        if (!resolved.Succeeded || resolved.Value is null)
        {
            return PortableServiceResult.Fail<PortableObjectHandle>(resolved.Failure!);
        }
        return PortableServiceResult.Ok<PortableObjectHandle>(resolved.Value.Handle);
    }

    /// <summary>Releases one caller reference on a live <see cref="IPortableObject"/> handle after validating <see cref="DomainPointerGuard"/>.</summary>
    public PortableServiceResult<int> ReleaseHandle(
        PortableObjectHandle handle,
        DomainParticipantContext callerDomain,
        TargetDeclaration? callerTarget = null)
    {
        PortableServiceResult<IPortableObject> resolved = Handles.Resolve<IPortableObject>(handle, callerDomain, callerTarget);
        if (!resolved.Succeeded || resolved.Value is null)
        {
            return PortableServiceResult.Fail<int>(resolved.Failure!);
        }
        return PortableServiceResult.Ok<int>(resolved.Value.Release());
    }

    /// <summary>
    /// Late-bound <c>IDispatch::Invoke</c> entry point over a validated 32-bit <see cref="PortableObjectHandle"/>
    /// (<c>FND-DISPATCH</c>, <c>WASM-ABI</c>, <c>T-INT-43</c>, <c>T-PLAT-01/02</c>).
    /// </summary>
    public PortableDispatchInvokeResult InvokeDispatch(
        PortableObjectHandle targetHandle,
        DomainParticipantContext callerDomain,
        int dispId,
        PortableInvokeKind invokeKind,
        PortableDispParams? dispParams = null,
        uint lcid = 0x0409,
        AllocationBudget? budget = null,
        CallDomainId? errorCallDomain = null,
        TargetDeclaration? callerTarget = null)
    {
        ArgumentNullException.ThrowIfNull(callerDomain);

        PortableServiceResult<PortableDaoObjectBase> resolved = Handles.Resolve<PortableDaoObjectBase>(
            targetHandle,
            callerDomain,
            callerTarget);
        if (!resolved.Succeeded || resolved.Value is null)
        {
            return MakeFailedDispatchResult(resolved.Failure!);
        }

        CallDomainId effectiveErrorDomain = errorCallDomain is { IsValid: true } explicitDomain
            ? explicitDomain
            : callerDomain.CallDomain;
        PortableErrorSlot? slot = GetOrCreateErrorSlot(effectiveErrorDomain).Value;

        return resolved.Value.InvokeDispatch(
            dispId,
            invokeKind,
            dispParams ?? PortableDispParams.Empty,
            lcid,
            budget ?? AllocationBudget.Unbounded(),
            slot);
    }

    /// <summary>
    /// Late-bound <c>GetIDsOfNames</c> + <c>Invoke</c> convenience path using the target object's <see cref="PortableTypeInfo"/>.
    /// </summary>
    public PortableDispatchInvokeResult InvokeDispatchByName(
        PortableObjectHandle targetHandle,
        DomainParticipantContext callerDomain,
        string memberName,
        PortableInvokeKind invokeKind,
        PortableDispParams? dispParams = null,
        uint lcid = 0x0409,
        AllocationBudget? budget = null,
        CallDomainId? errorCallDomain = null,
        TargetDeclaration? callerTarget = null)
    {
        ArgumentNullException.ThrowIfNull(callerDomain);

        PortableServiceResult<PortableDaoObjectBase> resolved = Handles.Resolve<PortableDaoObjectBase>(
            targetHandle,
            callerDomain,
            callerTarget);
        if (!resolved.Succeeded || resolved.Value is null)
        {
            return MakeFailedDispatchResult(resolved.Failure!);
        }

        PortableServiceResult<int[]> ids = resolved.Value.TypeInfo.GetIDsOfNames([memberName], lcid);
        if (!ids.Succeeded || ids.Value is null || ids.Value.Length == 0)
        {
            return MakeFailedDispatchResult(ids.Failure!);
        }

        CallDomainId effectiveErrorDomain = errorCallDomain is { IsValid: true } explicitDomain
            ? explicitDomain
            : callerDomain.CallDomain;
        PortableErrorSlot? slot = GetOrCreateErrorSlot(effectiveErrorDomain).Value;

        return resolved.Value.InvokeDispatch(
            ids.Value[0],
            invokeKind,
            dispParams ?? PortableDispParams.Empty,
            lcid,
            budget ?? AllocationBudget.Unbounded(),
            slot);
    }

    /// <summary>
    /// Early-bound vtable / indirect-call slot entry point enforcing <see cref="DomainPointerGuard.ValidateIndirectCallSlot"/>
    /// (including the <c>II-14 §1</c> slot <c>19</c> cross-call-domain witness; <c>T-PLAT-01/02</c>).
    /// </summary>
    public PortableDispatchInvokeResult InvokeTypedVtableSlot(
        PortableObjectHandle targetHandle,
        DomainParticipantContext callerDomain,
        int vtableSlot,
        string expectedSignature,
        PortableDispParams? dispParams = null,
        uint lcid = 0x0409,
        AllocationBudget? budget = null,
        CallDomainId? errorCallDomain = null,
        TargetDeclaration? callerTarget = null)
    {
        ArgumentNullException.ThrowIfNull(callerDomain);

        // Validate indirect call slot via DomainPointerGuard.ValidateIndirectCallSlot BEFORE object dereference
        // so cross-call-domain invocations genuinely exercise CallDomainMismatch on the indirect call table (T-PLAT-02).
        PortableServiceResult<uint> addrCheck = PortableObjectHandle.ValidateRawWasm32Address(targetHandle.Address);
        if (!addrCheck.Succeeded)
        {
            return MakeFailedDispatchResult(addrCheck.Failure!);
        }

        if (!Handles.TryPeekInterfaceId(addrCheck.Value, out Guid primaryIid) ||
            !TypeLibrary.TryGetTypeInfo(primaryIid, out PortableTypeInfo? peekTypeInfo) ||
            peekTypeInfo is null)
        {
            return MakeFailedDispatchResult(new PortableServiceFailure(
                PortableHResults.E_INVALIDARG,
                "WasmAbi.UnknownOrRevokedHandle",
                $"Handle 0x{addrCheck.Value:X8} is not live in memory domain '{RuntimeDomain.MemoryDomain.Value}'."));
        }

        PortableMemberDescriptor? slotMember = FindMemberByVtableSlot(peekTypeInfo, vtableSlot);
        if (slotMember is null)
        {
            return MakeFailedDispatchResult(new PortableServiceFailure(
                PortableHResults.DISP_E_MEMBERNOTFOUND,
                "WasmAbi.VtableSlotNotFound",
                $"Type '{peekTypeInfo.Name}' has no member at vtable slot {vtableSlot}."));
        }

        string actualSignature = $"{peekTypeInfo.Name}.{slotMember.Name}:{slotMember.InvokeKind}:{slotMember.ReturnType}";
        PortableServiceResult<bool> slotCheck = Handles.ValidateVtableCallSlot(
            callerDomain,
            vtableSlot,
            expectedSignature,
            actualSignature);
        if (!slotCheck.Succeeded)
        {
            return MakeFailedDispatchResult(slotCheck.Failure!);
        }

        PortableServiceResult<PortableDaoObjectBase> resolved = Handles.Resolve<PortableDaoObjectBase>(
            targetHandle,
            callerDomain,
            callerTarget);
        if (!resolved.Succeeded || resolved.Value is null)
        {
            return MakeFailedDispatchResult(resolved.Failure!);
        }

        CallDomainId effectiveErrorDomain = errorCallDomain is { IsValid: true } explicitDomain
            ? explicitDomain
            : callerDomain.CallDomain;
        PortableErrorSlot? slot = GetOrCreateErrorSlot(effectiveErrorDomain).Value;

        return resolved.Value.InvokeDispatch(
            slotMember.DispId,
            slotMember.InvokeKind,
            dispParams ?? PortableDispParams.Empty,
            lcid,
            budget ?? AllocationBudget.Unbounded(),
            slot);
    }

    /// <summary>Initiates host detach (<c>F-156</c>): stops new activation and reports <c>Residual</c> whenever engines, handles, or leases remain.</summary>
    public PortableHostBindingState BeginDetach()
    {
        HostExtensions.RevokeAll();
        PortableHostBindingState regState = ActivationRegistry.BeginDetach();
        return regState == PortableHostBindingState.Detached && Handles.LiveHandleCount > 0
            ? PortableHostBindingState.Residual
            : regState;
    }

    public PortableHostBindingState RefreshDetachState()
    {
        PortableHostBindingState regState = ActivationRegistry.RefreshDetachState();
        return regState == PortableHostBindingState.Detached && Handles.LiveHandleCount > 0
            ? PortableHostBindingState.Residual
            : regState;
    }

    public bool CanUnloadNow() => ActivationRegistry.CanUnloadNow() && Handles.LiveHandleCount == 0;

    /// <summary>Delivers a lifecycle event to subscribed <see cref="IPortableEventSink"/> listeners (<c>T-INT-45</c>).</summary>
    public PortableEventDeliveryReport DeliverLifecycleEvent(int dispId, IReadOnlyList<OwnedVariant> arguments)
    {
        PortableServiceResult<PortableConnectionPoint> cp = ConnectionPoints.FindConnectionPoint(
            PortableDaoTypeCatalog.IidPortableRuntimeEvents);
        return cp.Succeeded && cp.Value is not null
            ? cp.Value.DeliverEvent(dispId, arguments)
            : new PortableEventDeliveryReport(0, 0, []);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        HostExtensions.RevokeAll();
        ConnectionPoints.DrainAllForShutdown();

        PortableDaoDbEngine[] engines;
        CallDomainId[] errorDomains;
        lock (_gate)
        {
            engines = [.. _liveEngines];
            _liveEngines.Clear();
            errorDomains = [.. _allocatedErrorDomains];
            _allocatedErrorDomains.Clear();
            _cooperatingRoutes.Clear();
        }

        foreach (PortableDaoDbEngine engine in engines)
        {
            engine.CloseAllDatabases();
        }

        Handles.RevokeAll();
        foreach (CallDomainId domain in errorDomains)
        {
            ErrorSlots.RetireDomain(domain);
        }
        ErrorSlots.RetireDomain(RuntimeDomain.CallDomain);
        ActivationRegistry.BeginDetach();
    }

    internal PortableTypeInfo RequireTypeInfo(Guid interfaceId)
    {
        if (!TypeLibrary.TryGetTypeInfo(interfaceId, out PortableTypeInfo? info) || info is null)
        {
            throw new InvalidOperationException($"Portable type library is missing required DAO interface '{interfaceId:D}'.");
        }
        return info;
    }

    /// <summary>
    /// Enforces <c>II-14 §4</c> single-route-kind agreement per canonical file key across cooperating multi-reader opens
    /// AND unifies cooperating readers with <see cref="FileRoutes"/> on the <c>0 -&gt; 1</c> transition so exclusive
    /// (<c>Exclusive=true</c>) and cooperating (<c>Exclusive=false</c>) opens mutually exclude each other on the same
    /// canonical file key without mixing <see cref="StorageRouteKind"/>.
    /// </summary>
    internal ExecutionPolicyValidationResult TryAcquireCooperatingRouteKind(FileSessionRouteBinding routeBinding)
    {
        lock (_gate)
        {
            if (_cooperatingRoutes.TryGetValue(routeBinding.CanonicalFileKey, out (StorageRouteKind RouteKind, int ActiveReaders) existing))
            {
                if (existing.RouteKind != routeBinding.RouteKind)
                {
                    return new ExecutionPolicyValidationResult(
                        false,
                        "FileRoute.CompetingRouteKindMismatch",
                        $"File '{routeBinding.CanonicalFileKey}' already has cooperating reader(s) on route {existing.RouteKind}; mixing {routeBinding.RouteKind} is prohibited (II-14 §4).");
                }
                _cooperatingRoutes[routeBinding.CanonicalFileKey] = (existing.RouteKind, existing.ActiveReaders + 1);
                return new ExecutionPolicyValidationResult(true, null, "Cooperating reader route kind matched.");
            }

            // 0 -> 1 transition acquires the single FileRoutes entry so exclusive opens and cooperating opens
            // share one authoritative route registry (II-14 §4).
            ExecutionPolicyValidationResult routeRes = FileRoutes.TryAcquireRoute(routeBinding);
            if (!routeRes.IsAdmitted)
            {
                return routeRes;
            }

            _cooperatingRoutes.Add(routeBinding.CanonicalFileKey, (routeBinding.RouteKind, 1));
            return new ExecutionPolicyValidationResult(true, null, "Acquired cooperating reader route kind.");
        }
    }

    internal void ReleaseCooperatingRouteKind(string canonicalFileKey, StorageRouteKind routeKind)
    {
        lock (_gate)
        {
            if (_cooperatingRoutes.TryGetValue(canonicalFileKey, out (StorageRouteKind RouteKind, int ActiveReaders) existing) &&
                existing.RouteKind == routeKind)
            {
                if (existing.ActiveReaders <= 1)
                {
                    _cooperatingRoutes.Remove(canonicalFileKey);
                    FileRoutes.ReleaseRoute(
                        canonicalFileKey,
                        routeKind,
                        ActiveBinding.HostBinding,
                        ActiveBinding.ProgramGeneration);
                }
                else
                {
                    _cooperatingRoutes[canonicalFileKey] = (existing.RouteKind, existing.ActiveReaders - 1);
                }
            }
        }
    }

    internal void UntrackEngine(PortableDaoDbEngine engine)
    {
        lock (_gate)
        {
            _liveEngines.Remove(engine);
        }
    }

    private PortableDaoDbEngine CreateDbEngineInstance(ActiveDeploymentBinding binding, Action onFinalRelease)
    {
        PortableDaoDbEngine engine = new(this, binding, onFinalRelease);
        lock (_gate)
        {
            _liveEngines.Add(engine);
        }
        return engine;
    }

    private PortableMemberDescriptor? FindMemberByVtableSlot(PortableTypeInfo typeInfo, int vtableSlot)
    {
        HashSet<Guid> visited = [];
        PortableTypeInfo? cursor = typeInfo;
        while (cursor is not null && visited.Add(cursor.TypeId))
        {
            using PortableDescriptorLease<PortableTypeDescriptor> lease = cursor.AcquireTypeAttrLease();
            foreach (PortableMemberDescriptor m in lease.Descriptor.Members)
            {
                if (m.VtableSlot == vtableSlot)
                {
                    return m;
                }
            }

            if (lease.Descriptor.BaseTypeId is { } baseId &&
                TypeLibrary.TryGetTypeInfo(baseId, out PortableTypeInfo? baseInfo))
            {
                cursor = baseInfo;
            }
            else
            {
                cursor = null;
            }
        }
        return null;
    }

    private PortableDispatchInvokeResult MakeFailedDispatchResult(PortableServiceFailure failure) =>
        PortableDispatchInvokeResult.Failed(failure);
}
