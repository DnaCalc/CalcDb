using System.Runtime.InteropServices;
using CalcDb.Com.Com;
using CalcDb.Com.Declarations;
using CalcDb.Expressions;
using CalcDb.Expressions.Host;
using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Com.Host;

/// <summary>
/// Immutable COM dispatch metadata retained alongside a <see cref="FunctionDescriptor"/> imported from
/// <c>ITypeInfo</c> (II-10 §24, <c>I-HOST-1</c>).
/// </summary>
public sealed record ComDispatchMemberMetadata(
    int DispId,
    InvokeKind InvokeKind,
    string MemberName,
    Guid TypeInfoGuid,
    int OptionalCount,
    bool IsVariadic,
    VarType ReturnVarType,
    IReadOnlyList<string> ParameterNames);

/// <summary>
/// Options controlling how <see cref="ComDispatchTypeInfoImporter"/> translates COM <c>ITypeInfo</c> members
/// into <see cref="FunctionRegistration"/> / <see cref="FunctionDescriptor"/> entries.
/// </summary>
public sealed record ComDispatchImportOptions
{
    public required string ProviderIdentity { get; init; }

    public long ProviderIncarnation { get; init; } = 1;

    public long DefinitionGeneration { get; init; } = 1;

    public long SignatureGeneration { get; init; } = 1;

    public FunctionSemanticFamily SemanticFamily { get; init; } = FunctionSemanticFamily.OptInDnaHost;

    public NameQualificationPolicy QualificationPolicy { get; init; } = NameQualificationPolicy.UnqualifiedOnly;

    public string? ModuleQualifier { get; init; }

    public IReadOnlySet<ExpressionUse>? AdmittedUses { get; init; }

    public IReadOnlySet<HostExpressionRoute>? AdmittedRoutes { get; init; }

    public Func<string, string>? CapabilityIdentityFactory { get; init; }

    public HostApartmentContext? ApartmentContext { get; init; }

    public HostEffectFlags Effects { get; init; } = HostEffectFlags.OpaqueCallbackDefault;

    public bool NormalizeBoolToInt16InExpression { get; init; } = true;

    public uint TypeInfoLcid { get; init; } = 1033;

    public bool SkipDispatchBaseMembers { get; init; } = true;

    public bool IncludeMethods { get; init; } = true;

    public bool IncludePropertyGetters { get; init; } = true;

    public bool IncludePropertyPutters { get; init; }
}

/// <summary>
/// One COM dispatch member imported from <c>ITypeInfo</c> before or after registration in
/// <see cref="HostFunctionRegistry"/>.
/// </summary>
public sealed record ImportedComDispatchMember(
    ComDispatchMemberMetadata Metadata,
    HostMemberKind MemberKind,
    ArgumentContract[] ArgumentContracts,
    ResultContract ResultContract,
    bool IsVariadic,
    string ProviderIdentity,
    FunctionSemanticFamily SemanticFamily,
    NameQualificationPolicy QualificationPolicy,
    string? ModuleQualifier,
    IReadOnlySet<ExpressionUse>? AdmittedUses,
    IReadOnlySet<HostExpressionRoute>? AdmittedRoutes,
    HostEffectFlags Effects,
    string PolicyCapabilityIdentity,
    long DefinitionGeneration,
    long SignatureGeneration,
    string? RegistrationName = null)
{
    public string CanonicalName => RegistrationName ?? Metadata.MemberName;

    public FunctionRegistration CreateRegistration(IHostInvokerOwner invokerOwner)
    {
        ArgumentNullException.ThrowIfNull(invokerOwner);
        return new FunctionRegistration
        {
            CanonicalName = CanonicalName,
            ProviderIdentity = ProviderIdentity,
            DefinitionGeneration = DefinitionGeneration,
            SignatureGeneration = SignatureGeneration,
            SemanticFamily = SemanticFamily,
            MemberKind = MemberKind,
            QualificationPolicy = QualificationPolicy,
            ModuleQualifier = ModuleQualifier,
            AdmittedUses = AdmittedUses,
            AdmittedRoutes = AdmittedRoutes,
            ArgumentContracts = ArgumentContracts,
            IsVariadic = IsVariadic,
            ResultContract = ResultContract,
            Effects = Effects,
            PolicyCapabilityIdentity = PolicyCapabilityIdentity,
            ResolverProvenance = new ResolverProvenance("ComTypeInfo", ProviderIdentity, ModuleQualifier),
            InvokerOwner = invokerOwner,
        };
    }

    public FunctionDescriptor CreateDescriptor(
        IHostInvokerOwner invokerOwner,
        long functionIdentity = 1,
        long providerIncarnation = 1)
    {
        ArgumentNullException.ThrowIfNull(invokerOwner);
        PortabilityDependency portability = SemanticFamily switch
        {
            FunctionSemanticFamily.AccessHost => PortabilityDependency.AccessHost(
                ProviderIdentity,
                PolicyCapabilityIdentity,
                PortabilityOrigin.HostCall(CanonicalName)),
            FunctionSemanticFamily.OptInDnaHost => PortabilityDependency.OptInDnaHost(
                ProviderIdentity,
                PolicyCapabilityIdentity,
                PortabilityOrigin.HostCall(CanonicalName)),
            _ => new PortabilityDependency(
                PortabilityKind.Portable,
                null,
                PolicyCapabilityIdentity,
                PortabilityOrigin.HostCall(CanonicalName)),
        };

        return new FunctionDescriptor
        {
            FunctionIdentity = functionIdentity,
            ProviderIdentity = ProviderIdentity,
            ProviderIncarnation = Math.Max(1, providerIncarnation),
            DefinitionGeneration = DefinitionGeneration,
            SignatureGeneration = SignatureGeneration,
            SemanticFamily = SemanticFamily,
            MemberKind = MemberKind,
            CanonicalName = CanonicalName,
            PublicNames = [CanonicalName],
            QualificationPolicy = QualificationPolicy,
            ModuleQualifier = ModuleQualifier,
            AdmittedUses = AdmittedUses ?? DefaultUses,
            AdmittedRoutes = AdmittedRoutes ?? DefaultRoutes,
            ArgumentContracts = ArgumentContracts,
            IsVariadic = IsVariadic,
            ResultContract = ResultContract,
            Effects = Effects,
            PolicyCapabilityIdentity = PolicyCapabilityIdentity,
            ResolverProvenance = new ResolverProvenance("ComTypeInfo", ProviderIdentity, ModuleQualifier),
            PortabilityRequirement = portability,
            ProviderApartmentContext = invokerOwner.ApartmentContext,
            InvokerOwner = invokerOwner,
            RetainedTypeMetadata = Metadata,
        };
    }

    private static readonly IReadOnlySet<ExpressionUse> DefaultUses = new HashSet<ExpressionUse>
    {
        ExpressionUse.Query,
        ExpressionUse.Find,
        ExpressionUse.DefaultValue,
        ExpressionUse.ValidationRule,
    };

    private static readonly IReadOnlySet<HostExpressionRoute> DefaultRoutes = new HashSet<HostExpressionRoute>
    {
        HostExpressionRoute.AccessApplicationEval,
        HostExpressionRoute.AccessHostedDao,
        HostExpressionRoute.OptInDnaHost,
    };
}

/// <summary>
/// Retains one COM <c>IDispatch</c> pointer and invokes one imported member strictly outside internal engine latches
/// (II-10 §§24–26, <c>I-HOST-1</c>, <c>T-EXPR-53</c>, <c>T-EXPR-54</c>, <c>T-EXPR-60</c>, <c>T-EXPR-66</c>).
/// <see cref="Retain"/> and <see cref="Dispose"/> execute <c>IUnknown::AddRef</c> and <c>IUnknown::Release</c>
/// outside all registry locks.
/// </summary>
public sealed unsafe partial class ComDispatchInvokerOwner : IHostInvokerOwner
{
    private const int DispidPropertyPut = -3;
    private const int StackAllocArgLimit = 32;

    private readonly DispatchLease _lease;
    private int _disposed;

    private sealed class DispatchLease
    {
        private nint _dispatch;
        private int _refCount;

        public DispatchLease(nint dispatch, bool addRef)
        {
            if (addRef)
            {
                // Foreign IUnknown::AddRef runs strictly outside any registry latch.
                _ = OleAut.AddRef(dispatch);
            }
            _dispatch = dispatch;
            _refCount = 1;
        }

        public nint Dispatch => Volatile.Read(ref _dispatch);

        public bool TryAcquire()
        {
            while (true)
            {
                int current = Volatile.Read(ref _refCount);
                if (current <= 0)
                {
                    return false;
                }
                if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
                {
                    return true;
                }
            }
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref _refCount) == 0)
            {
                nint dispatch = Interlocked.Exchange(ref _dispatch, 0);
                if (dispatch != 0)
                {
                    // Foreign IUnknown::Release runs strictly outside any registry latch.
                    _ = OleAut.Release(dispatch);
                }
            }
        }
    }

    public ComDispatchInvokerOwner(
        nint dispatch,
        ComDispatchMemberMetadata metadata,
        string providerIdentity,
        long providerIncarnation = 1,
        HostApartmentContext? apartmentContext = null,
        bool addRef = true)
    {
        if (dispatch == 0)
        {
            throw new ArgumentException("IDispatch pointer cannot be null.", nameof(dispatch));
        }
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerIdentity);

        HostApartmentContext resolvedApartment = apartmentContext ?? CurrentApartmentContext();
        _lease = new DispatchLease(dispatch, addRef);
        Metadata = metadata;
        ProviderIdentity = providerIdentity;
        ProviderIncarnation = Math.Max(1, providerIncarnation);
        ApartmentContext = resolvedApartment;
    }

    private ComDispatchInvokerOwner(
        DispatchLease lease,
        ComDispatchMemberMetadata metadata,
        string providerIdentity,
        long providerIncarnation,
        HostApartmentContext apartmentContext)
    {
        _lease = lease;
        Metadata = metadata;
        ProviderIdentity = providerIdentity;
        ProviderIncarnation = providerIncarnation;
        ApartmentContext = apartmentContext;
    }

    public ComDispatchMemberMetadata Metadata { get; }

    public string ProviderIdentity { get; }

    public long ProviderIncarnation { get; }

    public HostApartmentContext ApartmentContext { get; }

    public object? TypeMetadata => Metadata;

    public IHostInvokerOwner Retain()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ObjectDisposedException.ThrowIf(!_lease.TryAcquire(), this);

        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return new ComDispatchInvokerOwner(
                _lease,
                Metadata,
                ProviderIdentity,
                ProviderIncarnation,
                ApartmentContext);
        }
        catch
        {
            _lease.Release();
            throw;
        }
    }

    public HostInvokeOutcome Invoke(HostInvokeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        request.Attempt.OperationScope.AssertNoInternalLatchHeld("ComDispatchInvoke");

        ObjectDisposedException.ThrowIf(!_lease.TryAcquire(), this);

        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            nint dispatch = _lease.Dispatch;
            ObjectDisposedException.ThrowIf(dispatch == 0, this);

            return InvokeCore(dispatch, request);
        }
        finally
        {
            _lease.Release();
        }
    }

    private HostInvokeOutcome InvokeCore(nint dispatch, HostInvokeRequest request)
    {

        int argCount = request.Arguments.Count;
        NativeVariant* heapRgvarg = null;
        Span<NativeVariant> stackRgvarg = argCount > 0 && argCount <= StackAllocArgLimit
            ? stackalloc NativeVariant[argCount]
            : default;
        if (argCount > StackAllocArgLimit)
        {
            heapRgvarg = (NativeVariant*)NativeMemory.AllocZeroed((nuint)argCount, (nuint)sizeof(NativeVariant));
        }
        fixed (NativeVariant* stackPtr = stackRgvarg)
        {
            NativeVariant* rgvarg = argCount == 0 ? null : (heapRgvarg != null ? heapRgvarg : stackPtr);

            NativeVariant* byRefBlock = null;
            int* heapNamedDispIds = null;
            Span<int> stackNamedDispIds = argCount > 0 && argCount <= StackAllocArgLimit
                ? stackalloc int[argCount]
                : default;
            var byRefCells = new List<(int CellIndex, CallFrameArgument Arg, ByRefAliasCell? AliasCell, bool IsByRefDecimal)>();
            var aliasMap = new Dictionary<ByRefAliasCell, (int CellIndex, VarType ByRefVarType)>(ReferenceEqualityComparer.Instance);
            int byRefCount = 0;

            NativeVariant result = default;
            OleAut.VariantInit(&result);

            fixed (int* stackNamedPtr = stackNamedDispIds)
            {
                try
                {
                    bool anyByRef = false;
                    int namedArgCount = 0;
                    bool allFullReversedPositional = true;
                    for (int i = 0; i < argCount; i++)
                    {
                        CallFrameArgument a = request.Arguments[i];
                        if (a.IsByRef)
                        {
                            anyByRef = true;
                        }
                        if (a.IsNamed)
                        {
                            namedArgCount++;
                        }
                        if (a.DispparamsIndex != argCount - 1 - a.LogicalIndex
                            || (a.IsNamed && a.NamedDispid != a.LogicalIndex))
                        {
                            allFullReversedPositional = false;
                        }
                    }

                    if (anyByRef)
                    {
                        byRefBlock = (NativeVariant*)NativeMemory.AllocZeroed((nuint)argCount, (nuint)sizeof(NativeVariant));
                        for (int i = 0; i < argCount; i++)
                        {
                            OleAut.VariantInit(byRefBlock + i);
                        }
                    }

                    bool isPropertyPut = Metadata.InvokeKind is InvokeKind.PropertyPut or InvokeKind.PropertyPutRef;
                    bool useExplicitNamedDispIds = namedArgCount > 0 && (!allFullReversedPositional || isPropertyPut);
                    int* rgdispidNamedArgs = null;
                    uint dispParamsNamedCount = 0;

                    if (useExplicitNamedDispIds)
                    {
                        if (isPropertyPut)
                        {
                            return HostInvokeOutcome.Failure(
                                HResults.E_INVALIDARG,
                                ExternalEntryState.NotEntered,
                                mappedFailure: ExpressionFailure.Open(
                                    ExpressionPhase.Evaluate,
                                    "NotModelled.NamedHostArguments",
                                    $"Property-put invocation '{Metadata.MemberName}' with additional named arguments is not modelled."));
                        }

                        if (namedArgCount > StackAllocArgLimit)
                        {
                            heapNamedDispIds = (int*)NativeMemory.AllocZeroed((nuint)namedArgCount, (nuint)sizeof(int));
                        }
                        rgdispidNamedArgs = heapNamedDispIds != null ? heapNamedDispIds : stackNamedPtr;
                        dispParamsNamedCount = (uint)namedArgCount;
                    }

                    bool[]? seenSlots = argCount > 0 ? new bool[argCount] : null;

                    for (int i = 0; i < argCount; i++)
                    {
                        CallFrameArgument arg = request.Arguments[i];
                        int slot = arg.DispparamsIndex;
                        if ((uint)slot >= (uint)argCount || seenSlots![slot])
                        {
                            return HostInvokeOutcome.Failure(
                                HResults.E_INVALIDARG,
                                ExternalEntryState.NotEntered,
                                mappedFailure: ExpressionFailure.Open(
                                    ExpressionPhase.Evaluate,
                                    "NotModelled.InvalidDispparamsSlot",
                                    $"DispparamsIndex {slot} is invalid or duplicated for argCount {argCount}."));
                        }
                        seenSlots[slot] = true;

                        if (useExplicitNamedDispIds && arg.IsNamed)
                        {
                            if (arg.NamedDispid is not { } dispid || slot >= namedArgCount)
                            {
                                return HostInvokeOutcome.Failure(
                                    HResults.E_INVALIDARG,
                                    ExternalEntryState.NotEntered,
                                    mappedFailure: ExpressionFailure.Open(
                                        ExpressionPhase.Evaluate,
                                        "NotModelled.NamedHostArguments",
                                        $"Named argument '{arg.ParameterName}' (slot {slot}, dispid {arg.NamedDispid}) must occupy a leading DISPPARAMS slot [0, {namedArgCount}) with an explicit DISPID."));
                            }
                            rgdispidNamedArgs[slot] = dispid;
                        }

                        if (arg.IsByRef)
                        {
                            VarType declared = arg.Contract.DeclaredType;
                            int cellIndex;
                            VarType byRefKind;
                            if (arg.AliasCell is { } aliasCell && aliasMap.TryGetValue(aliasCell, out (int ExistingIndex, VarType ExistingByRefType) existing))
                            {
                                cellIndex = existing.ExistingIndex;
                                NativeVariant* existingCell = byRefBlock + cellIndex;
                                if (declared == VarType.Variant)
                                {
                                    byRefKind = VarType.Variant;
                                }
                                else if (aliasCell.DeclaredType != declared || (VarType)existingCell->Vt != declared)
                                {
                                    return HostInvokeOutcome.Failure(
                                        HResults.DISP_E_TYPEMISMATCH,
                                        ExternalEntryState.NotEntered,
                                        mappedFailure: ExpressionFailure.Open(
                                            ExpressionPhase.Evaluate,
                                            "NotModelled.IncompatibleByRefAlias",
                                            $"ByRef alias cell '{aliasCell.VariableIdentity}' (declared {aliasCell.DeclaredType}, cell {(VarType)existingCell->Vt}) cannot alias parameter '{arg.ParameterName}' (declared {declared})."));
                                }
                                else
                                {
                                    byRefKind = declared;
                                }

                                if (existing.ExistingByRefType != byRefKind)
                                {
                                    return HostInvokeOutcome.Failure(
                                        HResults.DISP_E_TYPEMISMATCH,
                                        ExternalEntryState.NotEntered,
                                        mappedFailure: ExpressionFailure.Open(
                                            ExpressionPhase.Evaluate,
                                            "NotModelled.IncompatibleByRefAlias",
                                            $"ByRef alias cell '{aliasCell.VariableIdentity}' cannot mix VT_BYREF representations ({existing.ExistingByRefType} vs {byRefKind}) on the same VARIANT cell."));
                                }
                            }
                            else
                            {
                                if (arg.AliasCell is { } checkAlias
                                    && (checkAlias.DeclaredType != declared
                                        || (declared != VarType.Variant && checkAlias.CurrentValue.Type != declared)))
                                {
                                    return HostInvokeOutcome.Failure(
                                        HResults.DISP_E_TYPEMISMATCH,
                                        ExternalEntryState.NotEntered,
                                        mappedFailure: ExpressionFailure.Open(
                                            ExpressionPhase.Evaluate,
                                            "NotModelled.IncompatibleByRefAlias",
                                            $"ByRef alias cell '{checkAlias.VariableIdentity}' (declared {checkAlias.DeclaredType}, runtime {checkAlias.CurrentValue.Type}) is incompatible with parameter '{arg.ParameterName}' (declared {declared})."));
                                }

                                cellIndex = byRefCount++;
                                NativeVariant* cell = byRefBlock + cellIndex;
                                NativeVariant borrowed = arg.ReadBorrowedVariant();
                                int copyHr = OleAut.VariantCopy(cell, &borrowed);
                                if (copyHr < 0)
                                {
                                    return HostInvokeOutcome.Failure(
                                        copyHr,
                                        ExternalEntryState.NotEntered,
                                        mappedFailure: ExpressionFailure.Open(
                                            ExpressionPhase.Evaluate,
                                            "NotModelled.ByRefCellCopy",
                                            $"VariantCopy for ByRef argument '{arg.ParameterName}' failed with {OleAut.Hr(copyHr)}."));
                                }

                                if (declared == VarType.Variant || (arg.AliasCell is null && (VarType)cell->Vt != declared))
                                {
                                    byRefKind = VarType.Variant;
                                }
                                else if ((VarType)cell->Vt != declared)
                                {
                                    return HostInvokeOutcome.Failure(
                                        HResults.DISP_E_TYPEMISMATCH,
                                        ExternalEntryState.NotEntered,
                                        mappedFailure: ExpressionFailure.Open(
                                            ExpressionPhase.Evaluate,
                                            "NotModelled.IncompatibleByRefAlias",
                                            $"ByRef cell for '{arg.ParameterName}' holds {(VarType)cell->Vt} instead of declared {declared}."));
                                }
                                else
                                {
                                    byRefKind = declared;
                                }

                                if (arg.AliasCell is { } ac)
                                {
                                    aliasMap[ac] = (cellIndex, byRefKind);
                                }
                                byRefCells.Add((cellIndex, arg, arg.AliasCell, byRefKind == VarType.Decimal));
                            }

                            NativeVariant* targetCell = byRefBlock + cellIndex;
                            if (byRefKind == VarType.Variant)
                            {
                                rgvarg[slot].Vt = (ushort)(VarType.Variant | VarType.ByRef);
                                rgvarg[slot].Pointer = (nint)targetCell;
                            }
                            else if (byRefKind == VarType.Decimal)
                            {
                                rgvarg[slot].Vt = (ushort)(VarType.Decimal | VarType.ByRef);
                                rgvarg[slot].Pointer = (nint)targetCell;
                            }
                            else
                            {
                                rgvarg[slot].Vt = (ushort)(byRefKind | VarType.ByRef);
                                rgvarg[slot].Pointer = (nint)(&targetCell->Int64);
                            }
                        }
                        else
                        {
                            rgvarg[slot] = arg.ReadBorrowedVariant();
                        }
                    }

                    int namedPropertyPutDispid = DispidPropertyPut;
                    var dispParams = new DispParams
                    {
                        Args = (nint)rgvarg,
                        ArgCount = (uint)argCount,
                        NamedArgs = useExplicitNamedDispIds ? (nint)rgdispidNamedArgs : 0,
                        NamedArgCount = dispParamsNamedCount,
                    };

                    if (isPropertyPut && argCount > 0)
                    {
                        dispParams.NamedArgs = (nint)(&namedPropertyPutDispid);
                        dispParams.NamedArgCount = 1;
                    }

                    ushort invokeFlags = Metadata.InvokeKind switch
                    {
                        InvokeKind.Method => 1,
                        InvokeKind.PropertyGet => 2,
                        InvokeKind.PropertyPut => 4,
                        InvokeKind.PropertyPutRef => 8,
                        _ => 1,
                    };

                    // Clear stale TLS IErrorInfo before calling IDispatch::Invoke so GetErrorInfo captures only this call.
                    ClearThreadErrorInfo();

                    Guid riidNull = Guid.Empty;
                    ExcepInfo excepInfo = default;
                    uint puArgErr = uint.MaxValue;

                    int hr = ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)dispatch)[6])(
                        dispatch,
                        Metadata.DispId,
                        &riidNull,
                        request.Lcid,
                        invokeFlags,
                        &dispParams,
                        &result,
                        &excepInfo,
                        &puArgErr);

                    if (hr < 0)
                    {
                        // Capture TLS IErrorInfo and deferred EXCEPINFO immediately before any cleanup COM calls (T-EXPR-60).
                        string? errorInfoDescription = CaptureErrorInfoDescription();
                        HostExceptionInfo? capturedExcep = CaptureAndFreeExcepInfo(
                            ref excepInfo,
                            hr,
                            errorInfoDescription,
                            request.Attempt.OperationScope);

                        int? argErrIndex = null;
                        bool argErrIsDispparams = false;
                        if ((uint)puArgErr < (uint)argCount
                            && hr is HResults.DISP_E_TYPEMISMATCH
                                or HResults.DISP_E_PARAMNOTFOUND
                                or HResults.DISP_E_OVERFLOW
                                or unchecked((int)0x80020008) // DISP_E_BADVARTYPE
                                or HResults.DISP_E_EXCEPTION)
                        {
                            argErrIndex = (int)puArgErr;
                            argErrIsDispparams = true;
                        }

                        ExternalEntryState entryState = ClassifyFailureEntryState(hr);
                        int? errorNumber = hr switch
                        {
                            HResults.DISP_E_TYPEMISMATCH => request.Route == HostExpressionRoute.AccessApplicationEval ? 13 : AceError.TypeMismatch,
                            HResults.DISP_E_OVERFLOW => AceError.Overflow,
                            _ => null,
                        };

                        return HostInvokeOutcome.Failure(
                            hResult: hr,
                            entryState: entryState,
                            errorNumber: errorNumber,
                            exceptionInfo: capturedExcep,
                            argumentErrorIndex: argErrIndex,
                            argumentIndexIsReversedDispparams: argErrIsDispparams);
                    }

                    // Snapshot return value (and indirect VT_BYREF referents) before clearing ByRef scratch cells.
                    OwnedVariant ownedResult;
                    if (result.Vt == (ushort)VarType.Empty)
                    {
                        ownedResult = OwnedVariant.Empty();
                    }
                    else if (VarTypes.IsByRef((VarType)result.Vt))
                    {
                        NativeVariant indirect = default;
                        OleAut.VariantInit(&indirect);
                        int copyIndHr = OleAut.VariantCopyInd(&indirect, &result);
                        if (copyIndHr < 0)
                        {
                            return HostInvokeOutcome.Failure(
                                copyIndHr,
                                ExternalEntryState.Entered,
                                mappedFailure: ExpressionFailure.Open(
                                    ExpressionPhase.Evaluate,
                                    "NotModelled.ByRefReturnSnapshot",
                                    $"VariantCopyInd failed with {OleAut.Hr(copyIndHr)}."));
                        }
                        ownedResult = OwnedVariant.Adopt(indirect);
                    }
                    else
                    {
                        ownedResult = OwnedVariant.Adopt(result);
                        result = default; // ownership transferred to ownedResult
                    }

                    // Write back mutated ByRef cells (temporary and deduplicated shared alias groups) in order.
                    for (int i = 0; i < byRefCells.Count; i++)
                    {
                        (int cellIndex, CallFrameArgument arg, _, bool isByRefDecimal) = byRefCells[i];
                        if (request.Attempt.OperationScope.RevalidateContinuation(request.Attempt.ContinuationDependencySnapshot) == ContinuationValidity.SemanticOwnerInvalid)
                        {
                            break;
                        }

                        NativeVariant* cell = byRefBlock + cellIndex;
                        if (isByRefDecimal)
                        {
                            // COM callees write a standard DECIMAL with wReserved = 0 at offset 0 (overlaying VARIANT.vt).
                            cell->Vt = (ushort)VarType.Decimal;
                        }
                        CaptureResult captured = ValueCapture.Capture(cell, new CaptureContract { DereferenceByRef = false }, AllocationBudget.Unbounded());
                        if (!captured.Succeeded || captured.Value is null)
                        {
                            ownedResult.Dispose();
                            return HostInvokeOutcome.Failure(
                                HResults.E_UNEXPECTED,
                                ExternalEntryState.Entered,
                                mappedFailure: ExpressionFailure.Open(
                                    ExpressionPhase.Evaluate,
                                    "NotModelled.ByRefWritebackCapture",
                                    captured.Failure?.Detail ?? $"Failed to capture ByRef writeback for '{arg.ParameterName}'."));
                        }

                        arg.WriteBack(captured.Value);
                    }

                    return HostInvokeOutcome.Success(ownedResult, returnedByRefReferentRequiresSnapshot: false);
                }
                finally
                {
                    if (result.Vt != 0)
                    {
                        _ = OleAut.VariantClear(&result);
                    }

                    if (byRefBlock is not null)
                    {
                        for (int i = 0; i < byRefCells.Count; i++)
                        {
                            if (byRefCells[i].IsByRefDecimal)
                            {
                                // Restore VT_DECIMAL before VariantClear even on Invoke/early-exit failures so arbitrary
                                // callee bits in DECIMAL.wReserved (offset 0) can never be misinterpreted as a pointer VARTYPE.
                                (byRefBlock + byRefCells[i].CellIndex)->Vt = (ushort)VarType.Decimal;
                            }
                        }
                        for (int i = 0; i < byRefCount; i++)
                        {
                            _ = OleAut.VariantClear(byRefBlock + i);
                        }
                        NativeMemory.Free(byRefBlock);
                    }

                    if (heapNamedDispIds is not null)
                    {
                        NativeMemory.Free(heapNamedDispIds);
                    }

                    if (heapRgvarg is not null)
                    {
                        NativeMemory.Free(heapRgvarg);
                    }
                }
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _lease.Release();
        }
    }

    private static HostApartmentContext CurrentApartmentContext() =>
        Thread.CurrentThread.GetApartmentState() == ApartmentState.STA
            ? HostApartmentContext.CurrentSta("com-dispatch-sta")
            : new HostApartmentContext(ApartmentKind.Mta, Environment.CurrentManagedThreadId, "com-dispatch-mta");

    private static ExternalEntryState ClassifyFailureEntryState(int hr) => hr switch
    {
        HResults.DISP_E_EXCEPTION => ExternalEntryState.Entered,
        HResults.DISP_E_MEMBERNOTFOUND
            or HResults.DISP_E_UNKNOWNINTERFACE
            or HResults.DISP_E_BADPARAMCOUNT
            or HResults.DISP_E_PARAMNOTOPTIONAL => ExternalEntryState.NotEntered,
        _ => ExternalEntryState.Uncertain,
    };

    private static void ClearThreadErrorInfo()
    {
        if (GetErrorInfo(0, out nint stale) == 0 && stale != 0)
        {
            _ = OleAut.Release(stale);
        }
    }

    private static string? CaptureErrorInfoDescription()
    {
        int hr = GetErrorInfo(0, out nint info);
        if (hr != 0 || info == 0)
        {
            return null;
        }
        try
        {
            nint* vtbl = *(nint**)info;
            nint bstr = 0;
            // IErrorInfo::GetDescription is slot 5 (after QI, AddRef, Release, GetGUID, GetSource).
            int descHr = ((delegate* unmanaged<nint, nint*, int>)vtbl[5])(info, &bstr);
            if (descHr < 0 || bstr == 0)
            {
                return null;
            }
            try
            {
                return Marshal.PtrToStringBSTR(bstr);
            }
            finally
            {
                OleAut.SysFreeString(bstr);
            }
        }
        finally
        {
            _ = OleAut.Release(info);
        }
    }

    private static HostExceptionInfo? CaptureAndFreeExcepInfo(
        ref ExcepInfo excep,
        int invokeHr,
        string? errorInfoDescription,
        HostOperationScope operationScope)
    {
        bool hasDeferredFill = excep.DeferredFillIn != 0;
        string? deferredFillFailure = null;
        try
        {
            if (hasDeferredFill)
            {
                operationScope.AssertNoInternalLatchHeld("ExcepInfoDeferredFillIn");
                fixed (ExcepInfo* p = &excep)
                {
                    var fill = (delegate* unmanaged[Stdcall]<ExcepInfo*, int>)excep.DeferredFillIn;
                    int fillHr = fill(p);
                    if (fillHr < 0)
                    {
                        deferredFillFailure = OleAut.Hr(fillHr);
                    }
                }
            }

            bool hasPayload = invokeHr == HResults.DISP_E_EXCEPTION
                || excep.Scode != 0
                || excep.Code != 0
                || excep.Source != 0
                || excep.Description != 0
                || excep.HelpFile != 0
                || hasDeferredFill
                || errorInfoDescription is not null;

            if (!hasPayload)
            {
                return null;
            }

            int scode = excep.Scode != 0
                ? excep.Scode
                : (excep.Code != 0 ? (unchecked((int)0x800A0000) | excep.Code) : invokeHr);

            return new HostExceptionInfo(
                Scode: scode,
                Source: ReadBstr(excep.Source),
                Description: ReadBstr(excep.Description),
                HelpFile: ReadBstr(excep.HelpFile),
                HelpContext: excep.HelpContext,
                HasDeferredFill: hasDeferredFill,
                IErrorInfoDescription: errorInfoDescription,
                DeferredFillFailure: deferredFillFailure);
        }
        finally
        {
            if (excep.Source != 0)
            {
                OleAut.SysFreeString(excep.Source);
                excep.Source = 0;
            }
            if (excep.Description != 0)
            {
                OleAut.SysFreeString(excep.Description);
                excep.Description = 0;
            }
            if (excep.HelpFile != 0)
            {
                OleAut.SysFreeString(excep.HelpFile);
                excep.HelpFile = 0;
            }
        }
    }

    private static string? ReadBstr(nint bstr) => bstr == 0 ? null : Marshal.PtrToStringBSTR(bstr);

    [LibraryImport("oleaut32.dll")]
    private static partial int GetErrorInfo(uint reserved, out nint errorInfo);
}

/// <summary>
/// Imports Windows COM <c>IDispatch</c> + <c>ITypeInfo</c> member signatures into immutable
/// <see cref="ImportedComDispatchMember"/> definitions, <see cref="ArgumentContract"/> arrays, and
/// <see cref="HostFunctionRegistry"/> registrations (II-10 §24, <c>I-HOST-1</c>).
/// Always releases <c>TYPEATTR</c>, <c>FUNCDESC</c>, and <c>ITypeInfo</c> pointers in <c>finally</c>.
/// </summary>
public static unsafe class ComDispatchTypeInfoImporter
{
    private const ushort ParamFlagFOut = 0x02;
    private const ushort ParamFlagFLcid = 0x04;
    private const ushort ParamFlagFRetval = 0x08;
    private const ushort ParamFlagFOpt = 0x10;
    private const ushort ParamFlagFHasDefault = 0x20;

    private const int TkindEnum = 0;
    private const int TkindDispatch = 4;
    private const int TkindCoclass = 5;
    private const int TkindAlias = 6;
    private const int TkindInterface = 3;

    public static IReadOnlyList<ImportedComDispatchMember> ImportFromDispatch(
        nint dispatch,
        ComDispatchImportOptions options)
    {
        if (dispatch == 0)
        {
            throw new ArgumentException("IDispatch pointer cannot be null.", nameof(dispatch));
        }
        ArgumentNullException.ThrowIfNull(options);

        uint typeInfoCount = 0;
        int countHr = ((delegate* unmanaged<nint, uint*, int>)(*(nint**)dispatch)[3])(dispatch, &typeInfoCount);
        if (countHr < 0)
        {
            throw new AutomationServiceException("IDispatch::GetTypeInfoCount", countHr);
        }
        if (typeInfoCount == 0)
        {
            throw new InvalidOperationException("COM object exposes no ITypeInfo (GetTypeInfoCount == 0).");
        }

        nint typeInfo = 0;
        int tiHr = ((delegate* unmanaged<nint, uint, uint, nint*, int>)(*(nint**)dispatch)[4])(dispatch, 0, options.TypeInfoLcid, &typeInfo);
        if (tiHr < 0 || typeInfo == 0)
        {
            throw new AutomationServiceException("IDispatch::GetTypeInfo", tiHr);
        }
        try
        {
            return ImportFromTypeInfo(typeInfo, options);
        }
        finally
        {
            _ = OleAut.Release(typeInfo);
        }
    }

    public static IReadOnlyList<ImportedComDispatchMember> ImportFromTypeInfo(
        nint typeInfo,
        ComDispatchImportOptions options)
    {
        if (typeInfo == 0)
        {
            throw new ArgumentException("ITypeInfo pointer cannot be null.", nameof(typeInfo));
        }
        ArgumentNullException.ThrowIfNull(options);

        nint attr = 0;
        int attrHr = ((delegate* unmanaged<nint, nint*, int>)(*(nint**)typeInfo)[3])(typeInfo, &attr);
        if (attrHr < 0 || attr == 0)
        {
            throw new AutomationServiceException("ITypeInfo::GetTypeAttr", attrHr);
        }

        Guid typeGuid;
        ushort cFuncs;
        try
        {
            typeGuid = *(Guid*)attr;
            cFuncs = *(ushort*)(attr + 48);
        }
        finally
        {
            ((delegate* unmanaged<nint, nint, void>)(*(nint**)typeInfo)[19])(typeInfo, attr); // ReleaseTypeAttr
        }

        var imported = new List<ImportedComDispatchMember>(cFuncs);
        for (uint i = 0; i < cFuncs; i++)
        {
            nint fd = 0;
            int fdHr = ((delegate* unmanaged<nint, uint, nint*, int>)(*(nint**)typeInfo)[5])(typeInfo, i, &fd);
            if (fdHr < 0 || fd == 0)
            {
                throw new AutomationServiceException($"ITypeInfo::GetFuncDesc({i})", fdHr);
            }
            try
            {
                ImportedComDispatchMember? member = ImportFuncDesc(typeInfo, typeGuid, fd, options);
                if (member is not null)
                {
                    imported.Add(member);
                }
            }
            finally
            {
                ((delegate* unmanaged<nint, nint, void>)(*(nint**)typeInfo)[20])(typeInfo, fd); // ReleaseFuncDesc
            }
        }

        return DisambiguateMemberNames(imported);
    }

    private static List<ImportedComDispatchMember> DisambiguateMemberNames(List<ImportedComDispatchMember> members)
    {
        if (members.Count <= 1)
        {
            return members;
        }

        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Reserve non-putter names first so methods and PropertyGet keep exact COM names.
        for (int i = 0; i < members.Count; i++)
        {
            InvokeKind kind = members[i].Metadata.InvokeKind;
            if (kind is InvokeKind.PropertyPut or InvokeKind.PropertyPutRef)
            {
                continue;
            }

            string candidate = members[i].Metadata.MemberName;
            if (!reserved.Add(candidate))
            {
                candidate = MakeUniqueMemberName(candidate, kind, members[i].Metadata.DispId, reserved);
                members[i] = members[i] with { RegistrationName = candidate };
            }
        }

        for (int i = 0; i < members.Count; i++)
        {
            InvokeKind kind = members[i].Metadata.InvokeKind;
            if (kind is not (InvokeKind.PropertyPut or InvokeKind.PropertyPutRef))
            {
                continue;
            }

            string candidate = members[i].Metadata.MemberName;
            if (!reserved.Add(candidate))
            {
                candidate = MakeUniqueMemberName(candidate, kind, members[i].Metadata.DispId, reserved);
                members[i] = members[i] with { RegistrationName = candidate };
            }
        }

        return members;
    }

    private static string MakeUniqueMemberName(string baseName, InvokeKind kind, int dispId, HashSet<string> reserved)
    {
        string suffix = kind switch
        {
            InvokeKind.PropertyPut => "_Put",
            InvokeKind.PropertyPutRef => "_PutRef",
            InvokeKind.PropertyGet => "_Get",
            _ => $"_{dispId}",
        };
        string candidate = baseName + suffix;
        if (reserved.Add(candidate))
        {
            return candidate;
        }

        int ordinal = 2;
        while (true)
        {
            string numbered = $"{candidate}_{ordinal}";
            if (reserved.Add(numbered))
            {
                return numbered;
            }
            ordinal++;
        }
    }

    public static IReadOnlyList<FunctionDescriptor> ImportAndRegister(
        HostFunctionRegistry registry,
        nint dispatch,
        ComDispatchImportOptions options,
        bool replaceExisting = false)
    {
        ArgumentNullException.ThrowIfNull(registry);
        IReadOnlyList<ImportedComDispatchMember> members = ImportFromDispatch(dispatch, options);
        return RegisterImportedMembers(registry, dispatch, members, options, replaceExisting);
    }

    public static IReadOnlyList<FunctionDescriptor> ImportAndRegisterFromTypeInfo(
        HostFunctionRegistry registry,
        nint dispatch,
        nint typeInfo,
        ComDispatchImportOptions options,
        bool replaceExisting = false)
    {
        ArgumentNullException.ThrowIfNull(registry);
        if (dispatch == 0)
        {
            throw new ArgumentException("IDispatch pointer cannot be null.", nameof(dispatch));
        }
        IReadOnlyList<ImportedComDispatchMember> members = ImportFromTypeInfo(typeInfo, options);
        return RegisterImportedMembers(registry, dispatch, members, options, replaceExisting);
    }

    private static IReadOnlyList<FunctionDescriptor> RegisterImportedMembers(
        HostFunctionRegistry registry,
        nint dispatch,
        IReadOnlyList<ImportedComDispatchMember> members,
        ComDispatchImportOptions options,
        bool replaceExisting)
    {
        if (members.Count == 0)
        {
            return registry.RegisterBatch([], replaceExisting);
        }

        HostApartmentContext apt = options.ApartmentContext ?? CurrentApartmentContext();
        var tempOwners = new List<ComDispatchInvokerOwner>(members.Count);
        var registrations = new List<FunctionRegistration>(members.Count);
        try
        {
            for (int i = 0; i < members.Count; i++)
            {
                ImportedComDispatchMember member = members[i];
                var tempOwner = new ComDispatchInvokerOwner(
                    dispatch,
                    member.Metadata,
                    options.ProviderIdentity,
                    options.ProviderIncarnation,
                    apt,
                    addRef: true);
                tempOwners.Add(tempOwner);
                registrations.Add(member.CreateRegistration(tempOwner));
            }

            return registry.RegisterBatch(registrations, replaceExisting);
        }
        finally
        {
            for (int i = tempOwners.Count - 1; i >= 0; i--)
            {
                tempOwners[i].Dispose();
            }
        }
    }

    private static ImportedComDispatchMember? ImportFuncDesc(
        nint typeInfo,
        Guid typeGuid,
        nint fd,
        ComDispatchImportOptions options)
    {
        int memid = *(int*)fd;
        nint paramsPtr = *(nint*)(fd + 16);
        int invkind = *(int*)(fd + 28);
        short cParams = *(short*)(fd + 36);
        short cParamsOpt = *(short*)(fd + 38);

        var invokeKind = (InvokeKind)invkind;
        bool include = invokeKind switch
        {
            InvokeKind.Method => options.IncludeMethods,
            InvokeKind.PropertyGet => options.IncludePropertyGetters,
            InvokeKind.PropertyPut or InvokeKind.PropertyPutRef => options.IncludePropertyPutters,
            _ => false,
        };
        if (!include)
        {
            return null;
        }

        string[] names = GetMemberNames(typeInfo, memid, Math.Max(1, cParams + 1));
        string memberName = names.Length > 0 && !string.IsNullOrWhiteSpace(names[0])
            ? names[0]
            : $"DispId_{memid}";

        if (options.SkipDispatchBaseMembers && IsStandardUnknownOrDispatchMember(memid, memberName))
        {
            return null;
        }

        HostMemberKind memberKind = invokeKind == InvokeKind.PropertyGet
            ? HostMemberKind.PropertyGet
            : HostMemberKind.Function;

        // Inspect parameters, ignoring [lcid] and extracting [retval] if present on a vtable FUNCDESC.
        VarType returnType = ResolveVarType(typeInfo, fd + 48, out _);
        int effectiveCount = 0;
        int lcidCount = 0;
        for (int p = 0; p < cParams; p++)
        {
            nint elem = paramsPtr + (32 * p);
            ushort pflags = *(ushort*)(elem + 24);
            if ((pflags & ParamFlagFRetval) != 0)
            {
                returnType = ResolveVarType(typeInfo, elem, out _);
                continue;
            }
            if ((pflags & ParamFlagFLcid) != 0)
            {
                lcidCount++;
                continue;
            }
            effectiveCount++;
        }

        // Some ITypeInfo implementations (and dual-interface GetNames) omit [lcid] from rgszNames while
        // CreateTypeLib2/MSFT dispinterfaces retain the [lcid] slot in rgszNames; detect from returned name count.
        int putOmitted = invokeKind is InvokeKind.PropertyPut or InvokeKind.PropertyPutRef ? 1 : 0;
        bool namesOmitLcid = lcidCount > 0 && names.Length == Math.Max(1, 1 + effectiveCount - putOmitted);

        bool isVariadic = cParamsOpt == -1;
        var contracts = new List<ArgumentContract>(effectiveCount);
        var paramNames = new List<string>(effectiveCount);
        int logicalIndex = 0;
        int nonRetvalIndex = 0;

        for (int p = 0; p < cParams; p++)
        {
            nint elem = paramsPtr + (32 * p);
            ushort pflags = *(ushort*)(elem + 24);
            if ((pflags & ParamFlagFRetval) != 0)
            {
                continue;
            }
            if ((pflags & ParamFlagFLcid) != 0)
            {
                nonRetvalIndex++;
                continue;
            }

            int nameSlot = (namesOmitLcid ? logicalIndex : nonRetvalIndex) + 1;
            nonRetvalIndex++;
            string paramName = nameSlot < names.Length && !string.IsNullOrWhiteSpace(names[nameSlot])
                ? names[nameSlot]
                : $"arg{logicalIndex}";

            VarType declaredType = ResolveVarType(typeInfo, elem, out int pointerDepth);
            bool isOut = (pflags & ParamFlagFOut) != 0;
            bool isObjectInterface = declaredType is VarType.Dispatch or VarType.Unknown;
            ArgumentDirection direction = isObjectInterface
                ? (pointerDepth >= 2 ? ArgumentDirection.ByRef : ArgumentDirection.ByVal)
                : ((pointerDepth >= 1 || isOut) ? ArgumentDirection.ByRef : ArgumentDirection.ByVal);

            bool isOptional = (pflags & ParamFlagFOpt) != 0
                || (cParamsOpt > 0 && logicalIndex >= effectiveCount - cParamsOpt)
                || (isVariadic && logicalIndex == effectiveCount - 1);

            OptionalDefaultKind defaultKind = OptionalDefaultKind.None;
            object? defaultValue = null;

            if (isOptional)
            {
                nint pdex = *(nint*)(elem + 16);
                if ((pflags & ParamFlagFHasDefault) != 0 && pdex != 0)
                {
                    NativeVariant* defVar = (NativeVariant*)(pdex + 8);
                    (defaultKind, defaultValue) = ConvertDefaultVariant(defVar, declaredType);
                }
                else
                {
                    defaultKind = OptionalDefaultKind.MissingMarker;
                }
            }

            ArgumentCoercionRule coercionRule = declaredType == VarType.Variant
                ? ArgumentCoercionRule.Variant
                : ArgumentCoercionRule.OleAutomationCoerce;

            ArgumentAliasPolicy aliasPolicy = direction == ArgumentDirection.ByRef
                ? ArgumentAliasPolicy.PreserveByRefAlias
                : ArgumentAliasPolicy.IndependentSnapshot;

            contracts.Add(new ArgumentContract(
                Name: paramName,
                LogicalIndex: logicalIndex,
                DeclaredType: declaredType,
                Direction: direction,
                IsOptional: isOptional,
                DefaultKind: defaultKind,
                DefaultValue: defaultValue,
                CoercionRule: coercionRule,
                AliasPolicy: aliasPolicy));

            paramNames.Add(paramName);
            logicalIndex++;
        }

        if (returnType == VarType.Empty)
        {
            returnType = VarType.Variant;
        }

        string capabilityId = options.CapabilityIdentityFactory?.Invoke(memberName)
            ?? (options.SemanticFamily == FunctionSemanticFamily.AccessHost
                ? HostCapabilityIds.AccessHost(memberName)
                : HostCapabilityIds.OptInDnaHost(options.ProviderIdentity, memberName));

        var metadata = new ComDispatchMemberMetadata(
            DispId: memid,
            InvokeKind: invokeKind,
            MemberName: memberName,
            TypeInfoGuid: typeGuid,
            OptionalCount: cParamsOpt,
            IsVariadic: isVariadic,
            ReturnVarType: returnType,
            ParameterNames: paramNames);

        var resultContract = new ResultContract(
            DeclaredType: returnType,
            AcquisitionMode: ResultAcquisitionMode.SnapshotReferent,
            AllowByRefReturn: true,
            NormalizeBoolToInt16InExpression: options.NormalizeBoolToInt16InExpression);

        return new ImportedComDispatchMember(
            Metadata: metadata,
            MemberKind: memberKind,
            ArgumentContracts: [.. contracts],
            ResultContract: resultContract,
            IsVariadic: isVariadic,
            ProviderIdentity: options.ProviderIdentity,
            SemanticFamily: options.SemanticFamily,
            QualificationPolicy: options.QualificationPolicy,
            ModuleQualifier: options.ModuleQualifier,
            AdmittedUses: options.AdmittedUses,
            AdmittedRoutes: options.AdmittedRoutes,
            Effects: options.Effects,
            PolicyCapabilityIdentity: capabilityId,
            DefinitionGeneration: options.DefinitionGeneration,
            SignatureGeneration: options.SignatureGeneration);
    }

    private static (OptionalDefaultKind Kind, object? Value) ConvertDefaultVariant(NativeVariant* defVar, VarType declaredType)
    {
        VarType vt = (VarType)defVar->Vt;
        if (vt == VarType.Error && unchecked((int)defVar->Int64) == HostInvocation.DispEParamNotFound)
        {
            return (OptionalDefaultKind.MissingMarker, null);
        }

        return vt switch
        {
            VarType.Empty => (OptionalDefaultKind.TypedDefault, OptionalDefaultValue.Empty),
            VarType.Null => (OptionalDefaultKind.TypedDefault, OptionalDefaultValue.Null),
            VarType.Error => (OptionalDefaultKind.TypedDefault, OptionalDefaultValue.FromError(unchecked((int)defVar->Int64))),
            VarType.I2 => (OptionalDefaultKind.TypedDefault, unchecked((short)defVar->Int64)),
            VarType.I4 => (OptionalDefaultKind.TypedDefault, unchecked((int)defVar->Int64)),
            VarType.UI1 => (OptionalDefaultKind.TypedDefault, unchecked((byte)defVar->Int64)),
            VarType.I8 => (OptionalDefaultKind.TypedDefault, defVar->Int64),
            VarType.R4 => (OptionalDefaultKind.TypedDefault, *(float*)&defVar->Int64),
            VarType.R8 => (OptionalDefaultKind.TypedDefault, defVar->Double),
            VarType.Bool => (OptionalDefaultKind.TypedDefault, unchecked((short)defVar->Int64) != 0),
            VarType.Decimal => (OptionalDefaultKind.TypedDefault, OptionalDefaultValue.FromDecimal(OwnedVariant.ReadDecimal(*defVar))),
            VarType.Currency => (OptionalDefaultKind.TypedDefault, OptionalDefaultValue.FromCurrency(defVar->Int64)),
            VarType.Bstr => (OptionalDefaultKind.TypedDefault, defVar->Pointer == 0
                ? OptionalDefaultValue.NullBstr
                : OptionalDefaultValue.FromBstrBytes(Bstrs.Bytes(defVar->Pointer))),
            VarType.Date => (OptionalDefaultKind.TypedDefault, OptionalDefaultValue.FromDateBits(defVar->Int64)),
            _ => declaredType == VarType.Variant
                ? (OptionalDefaultKind.MissingMarker, null)
                : throw new NotSupportedException($"Unsupported COM optional parameter default VarType {vt}."),
        };
    }

    private static VarType ResolveVarType(nint typeInfo, nint typeDesc, out int pointerDepth)
    {
        pointerDepth = 0;
        ushort vt = *(ushort*)(typeDesc + 8);
        nint inner = *(nint*)typeDesc;

        if (vt == 26) // VT_PTR
        {
            if (inner == 0)
            {
                pointerDepth = 1;
                return VarType.Variant;
            }
            VarType target = ResolveVarType(typeInfo, inner, out int innerDepth);
            pointerDepth = innerDepth + 1;
            return target;
        }
        if (vt == 27) // VT_SAFEARRAY
        {
            VarType elem = inner == 0 ? VarType.Variant : ResolveVarType(typeInfo, inner, out _);
            return VarType.Array | elem;
        }
        if (vt == 29) // VT_USERDEFINED
        {
            return ResolveUserDefinedType(typeInfo, (uint)(ulong)inner, out pointerDepth);
        }
        if (vt == (ushort)VarType.Dispatch)
        {
            // VT_DISPATCH implicitly represents IDispatch* (single indirection); VT_PTR -> VT_DISPATCH yields pointerDepth == 2 (IDispatch**).
            pointerDepth = 1;
            return VarType.Dispatch;
        }
        if (vt == (ushort)VarType.Unknown)
        {
            // VT_UNKNOWN implicitly represents IUnknown* (single indirection); VT_PTR -> VT_UNKNOWN yields pointerDepth == 2 (IUnknown**).
            pointerDepth = 1;
            return VarType.Unknown;
        }
        return vt switch
        {
            22 => VarType.I4,      // VT_INT -> Automation Long
            23 => VarType.UI4,     // VT_UINT
            24 => VarType.Empty,   // VT_VOID
            25 => VarType.Error,   // VT_HRESULT
            _ => (VarType)vt,
        };
    }

    private static VarType ResolveUserDefinedType(nint typeInfo, uint hRefType, out int pointerDepth)
    {
        pointerDepth = 0;
        nint refTi = 0;
        if (((delegate* unmanaged<nint, uint, nint*, int>)(*(nint**)typeInfo)[14])(typeInfo, hRefType, &refTi) < 0 || refTi == 0)
        {
            return VarType.Variant;
        }
        try
        {
            nint attr = 0;
            if (((delegate* unmanaged<nint, nint*, int>)(*(nint**)refTi)[3])(refTi, &attr) < 0 || attr == 0)
            {
                return VarType.Variant;
            }
            try
            {
                int tkind = *(int*)(attr + 44);
                return tkind switch
                {
                    TkindEnum => VarType.I4,
                    TkindDispatch or TkindCoclass => VarType.Dispatch,
                    TkindInterface => VarType.Unknown,
                    TkindAlias => ResolveVarType(refTi, attr + 64, out pointerDepth), // TYPEATTR.tdescAlias at x64 offset 64
                    _ => VarType.Variant,
                };
            }
            finally
            {
                ((delegate* unmanaged<nint, nint, void>)(*(nint**)refTi)[19])(refTi, attr);
            }
        }
        finally
        {
            _ = OleAut.Release(refTi);
        }
    }

    private static string[] GetMemberNames(nint typeInfo, int memid, int maxNames)
    {
        int cap = Math.Max(1, maxNames);
        nint* heapNames = null;
        Span<nint> stackNames = cap <= 64 ? stackalloc nint[cap] : default;
        if (cap > 64)
        {
            heapNames = (nint*)NativeMemory.AllocZeroed((nuint)cap, (nuint)sizeof(nint));
        }
        fixed (nint* stackPtr = stackNames)
        {
            nint* names = heapNames != null ? heapNames : stackPtr;
            uint got = 0;
            try
            {
                int hr = ((delegate* unmanaged<nint, int, nint*, uint, uint*, int>)(*(nint**)typeInfo)[7])(typeInfo, memid, names, (uint)cap, &got);
                if (hr < 0 || got == 0)
                {
                    return [];
                }
                var result = new string[got];
                for (int i = 0; i < got; i++)
                {
                    result[i] = names[i] == 0 ? "" : Marshal.PtrToStringBSTR(names[i]);
                    if (names[i] != 0)
                    {
                        OleAut.SysFreeString(names[i]);
                        names[i] = 0;
                    }
                }
                return result;
            }
            finally
            {
                for (int i = 0; i < (int)got; i++)
                {
                    if (names[i] != 0)
                    {
                        OleAut.SysFreeString(names[i]);
                        names[i] = 0;
                    }
                }
                if (heapNames is not null)
                {
                    NativeMemory.Free(heapNames);
                }
            }
        }
    }

    private static bool IsStandardUnknownOrDispatchMember(int memid, string name) =>
        name is "QueryInterface" or "AddRef" or "Release"
            or "GetTypeInfoCount" or "GetTypeInfo" or "GetIDsOfNames" or "Invoke";

    private static HostApartmentContext CurrentApartmentContext() =>
        Thread.CurrentThread.GetApartmentState() == ApartmentState.STA
            ? HostApartmentContext.CurrentSta("com-dispatch-sta")
            : new HostApartmentContext(ApartmentKind.Mta, Environment.CurrentManagedThreadId, "com-dispatch-mta");
}

/// <summary>
/// Opt-in COM/CalcVBA host-extension session bridging <see cref="ComDispatchTypeInfoImporter"/>,
/// <see cref="HostFunctionRegistry"/>, <see cref="SandboxPolicyPublisher"/>, and <see cref="ExpressionHostContext"/>
/// (II-10 §§22–26, <c>W-06/host-extension</c>, <c>I-HOST-1</c>).
/// Disposing the session closes its <see cref="HostOperationScope"/> and releases every retained COM <c>IDispatch</c>
/// pointer cleanly outside registry locks.
/// </summary>
public sealed class ComHostExtensionSession : IDisposable
{
    private int _disposed;

    public ComHostExtensionSession(
        HostExpressionRoute route = HostExpressionRoute.OptInDnaHost,
        SandboxPolicy? initialPolicy = null,
        DomainDatabaseBinding? databaseBinding = null)
    {
        Route = route;
        Registry = new HostFunctionRegistry();
        OperationScope = new HostOperationScope();
        SandboxPolicy seedPolicy = initialPolicy ?? (route == HostExpressionRoute.OptInDnaHost
            ? SandboxPolicy.CreateOptInDnaHost([])
            : SandboxPolicy.CreateAccessHostDefault());
        PolicyPublisher = new SandboxPolicyPublisher(seedPolicy);
        Context = new ExpressionHostContext(
            route,
            PolicyPublisher,
            Registry,
            databaseBinding,
            OperationScope,
            allowImplicitSqlParameters: route != HostExpressionRoute.AccessApplicationEval);
    }

    public HostExpressionRoute Route { get; }

    public HostFunctionRegistry Registry { get; }

    public SandboxPolicyPublisher PolicyPublisher { get; }

    public HostOperationScope OperationScope { get; }

    public ExpressionHostContext Context { get; }

    public IReadOnlyList<FunctionDescriptor> RegisterDispatch(
        nint dispatch,
        ComDispatchImportOptions options,
        bool replaceExisting = false)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(options);

        // RegisterBatch validates all PolicyCapabilityIdentity strings and installs descriptors atomically
        // without displacing prior entries on failure.
        IReadOnlyList<FunctionDescriptor> registered = ComDispatchTypeInfoImporter.ImportAndRegister(
            Registry,
            dispatch,
            options,
            replaceExisting);

        // If Dispose() raced concurrently, it already owns tearing down Registry; avoid clobbering policy or
        // destroying displaced registrations.
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        List<string>? optInCapabilities = null;
        for (int i = 0; i < registered.Count; i++)
        {
            FunctionDescriptor desc = registered[i];
            if (desc.SemanticFamily == FunctionSemanticFamily.OptInDnaHost)
            {
                optInCapabilities ??= new List<string>(registered.Count);
                optInCapabilities.Add(desc.PolicyCapabilityIdentity);
            }
        }
        if (optInCapabilities is not null)
        {
            _ = PolicyPublisher.GrantCapabilities(optInCapabilities);
        }
        return registered;
    }

    public IReadOnlyList<FunctionDescriptor> RegisterDispatch(
        nint dispatch,
        string providerIdentity,
        string? moduleQualifier = null,
        NameQualificationPolicy qualificationPolicy = NameQualificationPolicy.UnqualifiedOnly,
        bool includePropertyPutters = false,
        bool replaceExisting = false)
    {
        FunctionSemanticFamily family = Route == HostExpressionRoute.OptInDnaHost
            ? FunctionSemanticFamily.OptInDnaHost
            : FunctionSemanticFamily.AccessHost;

        return RegisterDispatch(
            dispatch,
            new ComDispatchImportOptions
            {
                ProviderIdentity = providerIdentity,
                SemanticFamily = family,
                ModuleQualifier = moduleQualifier,
                QualificationPolicy = qualificationPolicy,
                IncludePropertyPutters = includePropertyPutters,
            },
            replaceExisting);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try
            {
                _ = OperationScope.RequestClose();
            }
            finally
            {
                try
                {
                    OperationScope.Dispose();
                }
                finally
                {
                    Registry.Dispose();
                }
            }
        }
    }
}
