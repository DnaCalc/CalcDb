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
        IBrowserReaderAdmissionPolicy? readerAdmissionPolicy)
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
        BrowserFileRouteRegistry? fileRoutes = null)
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
            readerAdmissionPolicy);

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
    public PortableServiceResult<PortableErrorSlot> GetOrCreateErrorSlot(CallDomainId callDomain) =>
        ErrorSlots.GetOrCreateSlot(callDomain);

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
        PortableErrorSlot? slot = ErrorSlots.GetOrCreateSlot(effectiveErrorDomain).Value;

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
        PortableErrorSlot? slot = ErrorSlots.GetOrCreateSlot(effectiveErrorDomain).Value;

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

        PortableServiceResult<PortableDaoObjectBase> resolved = Handles.Resolve<PortableDaoObjectBase>(
            targetHandle,
            callerDomain,
            callerTarget);
        if (!resolved.Succeeded || resolved.Value is null)
        {
            return MakeFailedDispatchResult(resolved.Failure!);
        }

        PortableMemberDescriptor? slotMember = FindMemberByVtableSlot(resolved.Value.TypeInfo, vtableSlot);
        if (slotMember is null)
        {
            return MakeFailedDispatchResult(new PortableServiceFailure(
                PortableHResults.DISP_E_MEMBERNOTFOUND,
                "WasmAbi.VtableSlotNotFound",
                $"Type '{resolved.Value.TypeInfo.Name}' has no member at vtable slot {vtableSlot}."));
        }

        string actualSignature = $"{resolved.Value.TypeInfo.Name}.{slotMember.Name}:{slotMember.InvokeKind}:{slotMember.ReturnType}";
        PortableServiceResult<bool> slotCheck = Handles.ValidateVtableCallSlot(
            callerDomain,
            vtableSlot,
            expectedSignature,
            actualSignature);
        if (!slotCheck.Succeeded)
        {
            return MakeFailedDispatchResult(slotCheck.Failure!);
        }

        CallDomainId effectiveErrorDomain = errorCallDomain is { IsValid: true } explicitDomain
            ? explicitDomain
            : callerDomain.CallDomain;
        PortableErrorSlot? slot = ErrorSlots.GetOrCreateSlot(effectiveErrorDomain).Value;

        return resolved.Value.InvokeDispatch(
            slotMember.DispId,
            slotMember.InvokeKind,
            dispParams ?? PortableDispParams.Empty,
            lcid,
            budget ?? AllocationBudget.Unbounded(),
            slot);
    }

    /// <summary>Initiates host detach (<c>F-156</c>): stops new activation and reports <c>Residual</c> vs <c>Detached</c>.</summary>
    public PortableHostBindingState BeginDetach()
    {
        HostExtensions.RevokeAll();
        return ActivationRegistry.BeginDetach();
    }

    public PortableHostBindingState RefreshDetachState() => ActivationRegistry.RefreshDetachState();

    public bool CanUnloadNow() => ActivationRegistry.CanUnloadNow();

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
        lock (_gate)
        {
            engines = [.. _liveEngines];
            _liveEngines.Clear();
        }

        foreach (PortableDaoDbEngine engine in engines)
        {
            engine.CloseAllDatabases();
        }

        Handles.RevokeAll();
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

    private PortableDispatchInvokeResult MakeFailedDispatchResult(PortableServiceFailure failure)
    {
        // Route through a zero-arg coordinator failure helper? PortableDispatchInvokeResult constructors are internal
        // to CalcDb.Values; invoke an empty dispatch on a dummy? No: construct cleanly via PortableDispatchCoordinator
        // or expose a public Fail factory on PortableDispatchInvokeResult.
        return PortableDispatchInvokeResult.Failed(failure);
    }
}
