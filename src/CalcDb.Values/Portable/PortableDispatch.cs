using CalcDb.Foundation;
using System.Runtime.CompilerServices;

namespace CalcDb.Values.Portable;

/// <summary>
/// Owned, domain-tagged <c>VT_BYREF</c> lvalue handle validated via <see cref="DomainPointerGuard"/> before any
/// dereference or writeback (W-02/portable-services; FND-DISPATCH, II-13 §9, II-14 §1, T-INT-37, T-PLAT-02).
/// </summary>
public sealed unsafe class PortableByRefSlot : IDisposable
{
    private readonly OwnedVariant? _ownedWrapper;
    private readonly OwnedVariant? _pinnedTarget; // Keeps caller's OwnedVariant alive against GC finalization while slot is live.
    private int _disposed;

    private PortableByRefSlot(
        VarType targetType,
        nint referentAddress,
        DomainParticipantContext ownerDomain,
        TargetDeclaration ownerTarget,
        OwnedVariant? ownedWrapper,
        OwnedVariant? pinnedTarget)
    {
        TargetType = targetType;
        ReferentAddress = referentAddress;
        OwnerDomain = ownerDomain;
        OwnerTarget = ownerTarget;
        _ownedWrapper = ownedWrapper;
        _pinnedTarget = pinnedTarget;
    }

    public VarType TargetType { get; }
    public nint ReferentAddress { get; }
    public DomainParticipantContext OwnerDomain { get; }
    public TargetDeclaration OwnerTarget { get; }
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    internal NativeVariant* WrapperPointer =>
        IsDisposed || _ownedWrapper is null ? null : _ownedWrapper.Pointer;

    /// <summary>Creates a live <c>VT_BYREF | VT_VARIANT</c> slot referencing <paramref name="targetVariant"/>.</summary>
    public static PortableByRefSlot FromVariant(
        OwnedVariant targetVariant,
        DomainParticipantContext ownerDomain,
        TargetDeclaration ownerTarget)
    {
        ArgumentNullException.ThrowIfNull(targetVariant);
        ArgumentNullException.ThrowIfNull(ownerDomain);
        ArgumentNullException.ThrowIfNull(ownerTarget);

        nint address = (nint)targetVariant.Pointer;
        OwnedVariant wrapper = ByRefVariants.CreateReference(VarType.Variant, address);
        return new PortableByRefSlot(VarType.Variant, address, ownerDomain, ownerTarget, wrapper, targetVariant);
    }

    /// <summary>
    /// Creates a domain-tagged <c>VT_BYREF</c> slot for a typed lvalue pointer (scalar, BSTR, SAFEARRAY, object, or
    /// synthetic cross-domain address witness such as <c>0x1204</c> for T-PLAT-02). The address is never dereferenced
    /// until <see cref="DomainPointerGuard.ValidateDirectPointerTransfer"/> admits it.
    /// </summary>
    public static PortableByRefSlot FromPointer(
        VarType targetType,
        nint referentAddress,
        DomainParticipantContext ownerDomain,
        TargetDeclaration ownerTarget)
    {
        ArgumentNullException.ThrowIfNull(ownerDomain);
        ArgumentNullException.ThrowIfNull(ownerTarget);

        OwnedVariant wrapper = ByRefVariants.CreateReference(targetType, referentAddress);
        return new PortableByRefSlot(targetType, referentAddress, ownerDomain, ownerTarget, wrapper, pinnedTarget: null);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _ownedWrapper?.Dispose();
            GC.KeepAlive(_pinnedTarget);
        }
    }
}

/// <summary>One caller-supplied argument to <see cref="PortableDispatchCoordinator.Invoke"/>.</summary>
public sealed class PortableDispatchArgument
{
    private PortableDispatchArgument(OwnedVariant? value, PortableByRefSlot? byRefSlot, bool isMissing)
    {
        Value = value;
        ByRefSlot = byRefSlot;
        IsMissing = isMissing;
    }

    public OwnedVariant? Value { get; }
    public PortableByRefSlot? ByRefSlot { get; }
    public bool IsMissing { get; }
    public bool IsByRef => ByRefSlot is not null;

    public static PortableDispatchArgument FromValue(OwnedVariant value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (VarTypes.IsByRef(value.Type))
        {
            throw new ArgumentException(
                "VT_BYREF values must be passed via PortableByRefSlot and PortableDispatchArgument.FromByRef so DomainPointerGuard validates them before dereferencing (T-PLAT-02).",
                nameof(value));
        }
        return new PortableDispatchArgument(value, null, false);
    }

    public static PortableDispatchArgument FromByRef(PortableByRefSlot slot)
    {
        ArgumentNullException.ThrowIfNull(slot);
        return new PortableDispatchArgument(null, slot, false);
    }

    public static PortableDispatchArgument Missing() => new(null, null, true);
}

/// <summary>
/// Portable <c>DISPPARAMS</c> representation supporting both standard COM reversed positional order and explicit
/// logical positional + named arguments (II-13 §11, T-INT-43).
/// </summary>
public sealed class PortableDispParams
{
    private PortableDispParams(
        IReadOnlyList<PortableDispatchArgument> arguments,
        IReadOnlyList<int> namedDispIds,
        bool isComReversedOrder)
    {
        Arguments = arguments;
        NamedDispIds = namedDispIds;
        IsComReversedOrder = isComReversedOrder;
    }

    public IReadOnlyList<PortableDispatchArgument> Arguments { get; }
    public IReadOnlyList<int> NamedDispIds { get; }
    public bool IsComReversedOrder { get; }

    public static PortableDispParams Empty { get; } = new([], [], true);

    /// <summary>
    /// Standard COM <c>DISPPARAMS</c> layout: <c>arguments[0..namedDispIds.Count-1]</c> match <paramref name="namedDispIds"/>,
    /// and <c>arguments[namedDispIds.Count..]</c> are positional arguments in reverse order (last element is positional 0).
    /// </summary>
    public static PortableDispParams FromComOrder(
        IReadOnlyList<PortableDispatchArgument> arguments,
        IReadOnlyList<int>? namedDispIds = null)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        return new PortableDispParams(arguments, namedDispIds ?? [], isComReversedOrder: true);
    }

    /// <summary>
    /// Logical argument layout: positional arguments in left-to-right order followed by explicit <c>(dispId, arg)</c>
    /// named arguments (converted cleanly to standard COM <c>DISPPARAMS</c> representation internally).
    /// </summary>
    public static PortableDispParams FromLogicalOrder(
        IReadOnlyList<PortableDispatchArgument>? positional = null,
        IReadOnlyList<(int DispId, PortableDispatchArgument Argument)>? named = null)
    {
        IReadOnlyList<PortableDispatchArgument> pos = positional ?? [];
        IReadOnlyList<(int DispId, PortableDispatchArgument Argument)> nam = named ?? [];

        PortableDispatchArgument[] comArgs = new PortableDispatchArgument[nam.Count + pos.Count];
        int[] comNamedIds = new int[nam.Count];

        for (int i = 0; i < nam.Count; i++)
        {
            comArgs[i] = nam[i].Argument;
            comNamedIds[i] = nam[i].DispId;
        }

        for (int i = 0; i < pos.Count; i++)
        {
            comArgs[nam.Count + (pos.Count - 1 - i)] = pos[i];
        }

        return new PortableDispParams(comArgs, comNamedIds, isComReversedOrder: true);
    }
}

/// <summary>One prepared parameter binding inside a <see cref="PortableCallFrame"/>.</summary>
public sealed class PortablePreparedArgument
{
    internal PortablePreparedArgument(
        PortableParameterDescriptor parameter,
        OwnedVariant value,
        CaptureBranch? captureBranch,
        PortableByRefSlot? byRefSlot,
        int? aliasGroupId,
        bool wasOmitted)
    {
        Parameter = parameter;
        Value = value;
        CaptureBranch = captureBranch;
        ByRefSlot = byRefSlot;
        AliasGroupId = aliasGroupId;
        WasOmitted = wasOmitted;
    }

    public PortableParameterDescriptor Parameter { get; }
    public OwnedVariant Value { get; }
    public CaptureBranch? CaptureBranch { get; }
    public PortableByRefSlot? ByRefSlot { get; }
    public int? AliasGroupId { get; }
    public bool WasOmitted { get; }
    public bool IsByRef => ByRefSlot is not null;
}

/// <summary>
/// Owned argument-preparation and ByRef-writeback frame for one portable <c>IDispatch::Invoke</c> call
/// (W-02/portable-services; FND-DISPATCH, II-13 §9, T-INT-35..38/42/43).
/// </summary>
public sealed unsafe class PortableCallFrame : IDisposable
{
    private readonly List<OwnedVariant> _ownedTemporaries;
    private readonly PortablePreparedArgument[] _arguments;
    private bool _disposed;

    internal PortableCallFrame(
        PortableMemberDescriptor member,
        PortableInvokeKind invokeKind,
        uint lcid,
        DomainParticipantContext calleeDomain,
        TargetDeclaration calleeTarget,
        AllocationBudget budget,
        PortablePreparedArgument[] arguments,
        List<OwnedVariant> ownedTemporaries)
    {
        Member = member;
        InvokeKind = invokeKind;
        Lcid = lcid;
        CalleeDomain = calleeDomain;
        CalleeTarget = calleeTarget;
        Budget = budget;
        _arguments = arguments;
        _ownedTemporaries = ownedTemporaries;
    }

    public PortableMemberDescriptor Member { get; }
    public PortableInvokeKind InvokeKind { get; }
    public uint Lcid { get; }
    public DomainParticipantContext CalleeDomain { get; }
    public TargetDeclaration CalleeTarget { get; }
    public AllocationBudget Budget { get; }
    public IReadOnlyList<PortablePreparedArgument> Arguments => _arguments;

    /// <summary>Returns <c>true</c> when two prepared ByRef arguments alias the same canonical referent address (T-INT-37).</summary>
    public bool AreAliased(int firstParamIndex, int secondParamIndex)
    {
        if (firstParamIndex < 0 || firstParamIndex >= _arguments.Length ||
            secondParamIndex < 0 || secondParamIndex >= _arguments.Length)
        {
            return false;
        }

        int? g1 = _arguments[firstParamIndex].AliasGroupId;
        int? g2 = _arguments[secondParamIndex].AliasGroupId;
        return g1.HasValue && g2.HasValue && g1.Value == g2.Value;
    }

    /// <summary>
    /// Captures a fresh by-value snapshot from a live ByRef parameter slot using <see cref="ValueCapture.Capture"/>
    /// after revalidating domain ownership and handle liveness (II-13 §9, T-INT-37/38).
    /// </summary>
    public PortableServiceResult<CaptureResult> ReadByRefSnapshot(
        int parameterIndex,
        CaptureContract? contract = null,
        AllocationBudget? snapshotBudget = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (parameterIndex < 0 || parameterIndex >= _arguments.Length)
        {
            return PortableServiceResult.Fail<CaptureResult>(
                PortableHResults.E_INVALIDARG,
                "Dispatch.ParamIndexOutOfRange",
                $"Parameter index {parameterIndex} is out of range (Count={_arguments.Length}).");
        }

        PortableByRefSlot? slot = _arguments[parameterIndex].ByRefSlot;
        if (slot is null)
        {
            return PortableServiceResult.Fail<CaptureResult>(
                PortableHResults.E_INVALIDARG,
                "Dispatch.NotByRefParameter",
                $"Parameter '{_arguments[parameterIndex].Parameter.Name}' is not bound to a ByRef slot.");
        }

        if (ValidateByRefSlot(slot, CalleeDomain, CalleeTarget) is { } guardFailure)
        {
            return PortableServiceResult.Fail<CaptureResult>(guardFailure);
        }

        CaptureContract effective = contract ?? new CaptureContract { DereferenceByRef = true };
        CaptureResult captured = ValueCapture.Capture(slot.WrapperPointer, effective, snapshotBudget ?? Budget);
        if (!captured.Succeeded)
        {
            return PortableServiceResult.Fail<CaptureResult>(
                MapCaptureFailureHResult(captured.Failure!),
                $"Dispatch.CaptureFailed.{captured.Failure!.Kind}",
                captured.Failure.Detail,
                argErr: parameterIndex);
        }

        return PortableServiceResult.Ok<CaptureResult>(captured);
    }

    /// <summary>
    /// Writes <paramref name="replacement"/> back to the caller's ByRef lvalue after revalidating handle liveness and
    /// <see cref="DomainPointerGuard"/> domain compatibility (II-13 §9, T-INT-37/39, T-PLAT-02).
    /// Delegates to <see cref="ByRefVariants.TryWriteBackMoving"/> so locked arrays or failed clears never double-free.
    /// </summary>
    public PortableServiceResult<bool> TryWriteBack(int parameterIndex, OwnedVariant replacement, bool coerce = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(replacement);

        if (VarTypes.IsByRef(replacement.Type))
        {
            return PortableServiceResult.Fail<bool>(
                PortableHResults.E_INVALIDARG,
                "Dispatch.UnguardedByRefReplacement",
                "ByRef writeback replacement cannot carry an unguarded VT_BYREF pointer (T-PLAT-02).",
                argErr: parameterIndex);
        }

        if (parameterIndex < 0 || parameterIndex >= _arguments.Length)
        {
            return PortableServiceResult.Fail<bool>(
                PortableHResults.E_INVALIDARG,
                "Dispatch.ParamIndexOutOfRange",
                $"Parameter index {parameterIndex} is out of range (Count={_arguments.Length}).");
        }

        PortableByRefSlot? slot = _arguments[parameterIndex].ByRefSlot;
        if (slot is null)
        {
            return PortableServiceResult.Fail<bool>(
                PortableHResults.E_INVALIDARG,
                "Dispatch.NotByRefParameter",
                $"Parameter '{_arguments[parameterIndex].Parameter.Name}' is not bound to a ByRef slot.");
        }

        if (ValidateByRefSlot(slot, CalleeDomain, CalleeTarget) is { } guardFailure)
        {
            return PortableServiceResult.Fail<bool>(guardFailure);
        }

        if (!ByRefVariants.TryWriteBackMoving(slot.WrapperPointer, replacement, Lcid, coerce, out int hr))
        {
            return PortableServiceResult.Fail<bool>(
                hr,
                "Dispatch.ByRefWriteBackFailed",
                $"ByRef writeback to parameter '{_arguments[parameterIndex].Parameter.Name}' failed with HRESULT 0x{hr:X8}.",
                argErr: parameterIndex);
        }

        return PortableServiceResult.Ok<bool>(true);
    }

    internal static PortableServiceFailure? ValidateByRefSlot(
        PortableByRefSlot slot,
        DomainParticipantContext calleeDomain,
        TargetDeclaration calleeTarget)
    {
        if (slot.IsDisposed || slot.WrapperPointer is null)
        {
            return new PortableServiceFailure(
                PortableHResults.E_INVALIDARG,
                "Dispatch.StaleByRefHandle",
                $"ByRef handle at 0x{(ulong)slot.ReferentAddress:X} has been disposed and cannot be dereferenced.");
        }

        DomainTransferResult transfer = DomainPointerGuard.ValidateDirectPointerTransfer(
            slot.OwnerDomain,
            calleeDomain,
            (ulong)slot.ReferentAddress,
            "VT_BYREF",
            slot.OwnerTarget,
            calleeTarget);

        if (!transfer.IsAdmitted)
        {
            return new PortableServiceFailure(
                PortableHResults.E_INVALIDARG,
                transfer.Refusal!.Code,
                transfer.Refusal.Message,
                DomainRefusal: transfer.Refusal);
        }

        return null;
    }

    internal static int MapCaptureFailureHResult(CaptureFailure failure) => failure.Kind switch
    {
        CaptureFailureKind.BudgetExhausted or CaptureFailureKind.AllocationFailed => PortableHResults.E_OUTOFMEMORY,
        CaptureFailureKind.InvalidSource => PortableHResults.E_INVALIDARG,
        CaptureFailureKind.UnsupportedCaptureForm => PortableHResults.DISP_E_BADVARTYPE,
        CaptureFailureKind.StructureChanged => PortableHResults.E_UNEXPECTED,
        CaptureFailureKind.PlatformFailure => failure.HResult ?? PortableHResults.E_FAIL,
        _ => PortableHResults.E_FAIL,
    };

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        for (int i = _ownedTemporaries.Count - 1; i >= 0; i--)
        {
            _ownedTemporaries[i].Dispose();
        }
        _ownedTemporaries.Clear();
    }

    /// <summary>
    /// Packs the prepared arguments of this call frame into contiguous 16-byte <c>wasm32-ilp32</c>
    /// <see cref="Wasm32Variant"/> slots (<c>W-02/wasm-variant-abi</c>, <c>H-06</c>). Requires a 32-bit ILP32
    /// callee target declaration. Any host pointers mapped into <paramref name="pointerTable"/> are borrowed from this
    /// <see cref="PortableCallFrame"/> and remain valid only while the frame is live (before <see cref="Dispose"/>),
    /// unless <paramref name="pointerTable"/> clones and owns them independently.
    /// </summary>
    public bool TryMarshalArgumentsToWasm32(
        Span<byte> destination,
        IWasm32PointerTable? pointerTable,
        out int bytesWritten,
        out int hresult)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        bytesWritten = 0;
        if (CalleeTarget.PointerSize != Wasm32Abi.PointerSize)
        {
            hresult = PortableHResults.E_INVALIDARG;
            return false;
        }

        int count = _arguments.Length;
        int required = count * Wasm32Abi.VariantArrayStride;
        if (destination.Length < required)
        {
            hresult = PortableHResults.E_INVALIDARG;
            return false;
        }

        NativeVariant[] raw = new NativeVariant[count];
        for (int i = 0; i < count; i++)
        {
            raw[i] = *_arguments[i].Value.Pointer;
        }

        if (!Wasm32Abi.TryWriteVariantArray(raw, destination, pointerTable, out hresult))
        {
            return false;
        }

        bytesWritten = required;
        return true;
    }
}

/// <summary>Result of a portable <c>IDispatch::Invoke</c> call, carrying owned return value and capture telemetry.</summary>
public sealed class PortableDispatchInvokeResult : IDisposable
{
    private bool _disposed;

    private PortableDispatchInvokeResult(
        int hresult,
        OwnedVariant? returnValue,
        PortableServiceFailure? failure,
        IReadOnlyList<CaptureBranch?> captureBranches,
        PortableExcepInfo? excepInfo)
    {
        HResult = hresult;
        ReturnValue = returnValue;
        Failure = failure;
        CaptureBranches = captureBranches;
        ExcepInfo = excepInfo;
    }

    public int HResult { get; }
    public OwnedVariant? ReturnValue { get; }
    public PortableServiceFailure? Failure { get; }
    public IReadOnlyList<CaptureBranch?> CaptureBranches { get; }
    public PortableExcepInfo? ExcepInfo { get; }
    public bool Succeeded => HResult >= 0 && Failure is null;

    internal static PortableDispatchInvokeResult Ok(
        OwnedVariant? returnValue,
        IReadOnlyList<CaptureBranch?> captureBranches) =>
        new(PortableHResults.S_OK, returnValue, null, captureBranches, null);

    internal static PortableDispatchInvokeResult Fail(
        PortableServiceFailure failure,
        IReadOnlyList<CaptureBranch?>? captureBranches = null,
        PortableExcepInfo? excepInfo = null) =>
        new(failure.HResult, null, failure, captureBranches ?? [], excepInfo);

    /// <summary>Creates a failed dispatch result for pre-dispatch ABI/domain/resolution refusals.</summary>
    public static PortableDispatchInvokeResult Failed(
        PortableServiceFailure failure,
        PortableExcepInfo? excepInfo = null)
    {
        ArgumentNullException.ThrowIfNull(failure);
        return new(failure.HResult, null, failure, [], excepInfo);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        ReturnValue?.Dispose();
        ExcepInfo?.Dispose();
    }
}

/// <summary>
/// Portable <c>IDispatch</c> invocation coordinator binding <see cref="PortableTypeInfo"/>, <see cref="DomainPointerGuard"/>,
/// <see cref="ByRefVariants"/>, and <see cref="ValueCapture"/> (W-02/portable-services; FND-DISPATCH, II-13 §§8–9, 11,
/// T-INT-35..38/42/43, T-PLAT-01/02). No JSON substitution is used for Automation values.
/// </summary>
public sealed unsafe class PortableDispatchCoordinator
{
    private readonly PortableTypeInfo _typeInfo;
    private readonly DomainParticipantContext _calleeDomain;
    private readonly TargetDeclaration _calleeTarget;

    public PortableDispatchCoordinator(
        PortableTypeInfo typeInfo,
        DomainParticipantContext calleeDomain,
        TargetDeclaration calleeTarget)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        ArgumentNullException.ThrowIfNull(calleeDomain);
        ArgumentNullException.ThrowIfNull(calleeTarget);

        TargetCompatibilityResult compat = TargetDeclarationValidator.ValidateCompatibility(typeInfo.TargetDeclaration, calleeTarget);
        if (!compat.IsCompatible)
        {
            throw new ArgumentException(
                $"Callee target declaration '{calleeTarget.Target}' does not match TypeInfo target '{typeInfo.TargetDeclaration.Target}': {compat.Mismatches[0].Field}.",
                nameof(calleeTarget));
        }

        if (calleeTarget.PointerSize == Wasm32Abi.PointerSize)
        {
            TargetCompatibilityResult wasmCompat = Wasm32Abi.VerifyTargetDeclaration(calleeTarget);
            if (!wasmCompat.IsCompatible)
            {
                throw new ArgumentException(
                    $"Callee target declaration '{calleeTarget.Target}' violates live Wasm32Ilp32 ABI layout ({wasmCompat.Mismatches[0].Field}: expected {wasmCompat.Mismatches[0].Expected}, got {wasmCompat.Mismatches[0].Actual}).",
                    nameof(calleeTarget));
            }
        }

        _typeInfo = typeInfo;
        _calleeDomain = calleeDomain;
        _calleeTarget = calleeTarget;
    }

    public PortableTypeInfo TypeInfo => _typeInfo;
    public DomainParticipantContext CalleeDomain => _calleeDomain;
    public TargetDeclaration CalleeTarget => _calleeTarget;
    public PortableServiceProvenance Provenance => _typeInfo.Provenance;

    /// <summary>
    /// Resolves member metadata, validates named/positional/property-put parameters, checks every ByRef pointer with
    /// <see cref="DomainPointerGuard"/>, captures owned values via <see cref="ValueCapture.Capture"/>, invokes
    /// <paramref name="handler"/>, and deterministically disposes all prepared argument temporaries on exit or failure.
    /// </summary>
    public PortableDispatchInvokeResult Invoke(
        int dispId,
        PortableInvokeKind invokeKind,
        PortableDispParams dispParams,
        uint lcid,
        AllocationBudget budget,
        Func<PortableCallFrame, PortableServiceResult<OwnedVariant?>> handler,
        PortableErrorSlot? errorSlot = null,
        CaptureContract? captureContract = null)
    {
        ArgumentNullException.ThrowIfNull(dispParams);
        ArgumentNullException.ThrowIfNull(budget);
        ArgumentNullException.ThrowIfNull(handler);

        if (dispParams.NamedDispIds.Count > dispParams.Arguments.Count)
        {
            return PortableDispatchInvokeResult.Fail(new PortableServiceFailure(
                PortableHResults.E_INVALIDARG,
                "Dispatch.NamedCountExceedsTotalArgs",
                $"Named argument count ({dispParams.NamedDispIds.Count}) exceeds total argument count ({dispParams.Arguments.Count})."));
        }

        const PortableInvokeKind putKinds = PortableInvokeKind.PropertyPut | PortableInvokeKind.PropertyPutRef;
        const PortableInvokeKind getOrMethodKinds = PortableInvokeKind.Method | PortableInvokeKind.PropertyGet;
        bool hasPutKind = (invokeKind & putKinds) != 0;
        bool hasGetOrMethodKind = (invokeKind & getOrMethodKinds) != 0;
        if (invokeKind == 0 || (hasPutKind && hasGetOrMethodKind))
        {
            return PortableDispatchInvokeResult.Fail(new PortableServiceFailure(
                PortableHResults.E_INVALIDARG,
                "Dispatch.InvalidInvokeKindCombination",
                $"InvokeKind '{invokeKind}' cannot be empty or combine PropertyPut/PropertyPutRef with Method/PropertyGet."));
        }

        if (hasPutKind)
        {
            if (dispParams.NamedDispIds.Count == 0 || dispParams.NamedDispIds[0] != PortableHResults.DISPID_PROPERTYPUT)
            {
                return PortableDispatchInvokeResult.Fail(new PortableServiceFailure(
                    PortableHResults.DISP_E_PARAMNOTFOUND,
                    "Dispatch.MissingPropertyPutNamedArg",
                    "PropertyPut/PropertyPutRef requires DISPID_PROPERTYPUT (-3) as the first named argument."));
            }
        }

        PortableServiceResult<PortableMemberDescriptor> resolved = _typeInfo.ResolveMember(
            dispId,
            invokeKind,
            dispParams.Arguments.Count);
        if (!resolved.Succeeded)
        {
            return PortableDispatchInvokeResult.Fail(resolved.Failure!);
        }

        PortableMemberDescriptor member = resolved.Value!;
        bool isPut = (member.InvokeKind & putKinds) != 0;
        if (!member.SupportsNamedArguments)
        {
            bool hasNonPropertyPutNamed = isPut
                ? dispParams.NamedDispIds.Count > 1
                : dispParams.NamedDispIds.Count > 0;
            if (hasNonPropertyPutNamed)
            {
                return PortableDispatchInvokeResult.Fail(new PortableServiceFailure(
                    PortableHResults.DISP_E_NONAMEDARGS,
                    "Dispatch.NoNamedArguments",
                    $"Member '{_typeInfo.Name}.{member.Name}' does not support named arguments."));
            }
        }

        // Bind named and positional arguments into logical parameter slots 0..Parameters.Count-1.
        int paramCount = member.Parameters.Count;
        PortableDispatchArgument?[] boundRaw = new PortableDispatchArgument?[paramCount];
        int[] sourceArgIndex = new int[paramCount];
        Array.Fill(sourceArgIndex, -1);

        int namedCount = dispParams.NamedDispIds.Count;
        for (int i = 0; i < namedCount; i++)
        {
            int namedId = dispParams.NamedDispIds[i];
            int targetOrdinal;
            if (isPut && namedId == PortableHResults.DISPID_PROPERTYPUT)
            {
                if (paramCount == 0)
                {
                    return PortableDispatchInvokeResult.Fail(new PortableServiceFailure(
                        PortableHResults.DISP_E_BADPARAMCOUNT,
                        "Dispatch.PropertyPutWithoutParameter",
                        $"Member '{_typeInfo.Name}.{member.Name}' has no value parameter for DISPID_PROPERTYPUT."));
                }
                targetOrdinal = paramCount - 1;
            }
            else
            {
                targetOrdinal = FindParameterOrdinal(member, namedId, excludeRhsPutParam: isPut);
                if (targetOrdinal < 0)
                {
                    return PortableDispatchInvokeResult.Fail(new PortableServiceFailure(
                        PortableHResults.DISP_E_PARAMNOTFOUND,
                        "Dispatch.UnknownNamedParameter",
                        $"Named parameter DISPID {namedId} was not found on '{_typeInfo.Name}.{member.Name}'.",
                        ArgErr: i));
                }
            }

            if (boundRaw[targetOrdinal] is not null)
            {
                return PortableDispatchInvokeResult.Fail(new PortableServiceFailure(
                    PortableHResults.DISP_E_PARAMNOTFOUND,
                    "Dispatch.DuplicateNamedParameter",
                    $"Parameter '{member.Parameters[targetOrdinal].Name}' was supplied more than once.",
                    ArgErr: i));
            }

            boundRaw[targetOrdinal] = dispParams.Arguments[i];
            sourceArgIndex[targetOrdinal] = i;
        }

        // Positional arguments sit at indices namedCount .. Arguments.Count - 1 (reversed in COM order).
        int positionalCount = dispParams.Arguments.Count - namedCount;
        int maxPositionalTarget = isPut ? paramCount - 1 : paramCount;
        if (positionalCount > maxPositionalTarget)
        {
            return PortableDispatchInvokeResult.Fail(new PortableServiceFailure(
                PortableHResults.DISP_E_BADPARAMCOUNT,
                "Dispatch.TooManyPositionalArguments",
                $"Too many positional arguments ({positionalCount}) for '{_typeInfo.Name}.{member.Name}'."));
        }

        for (int p = 0; p < positionalCount; p++)
        {
            int rawIndex = dispParams.IsComReversedOrder
                ? dispParams.Arguments.Count - 1 - p
                : namedCount + p;
            if (boundRaw[p] is not null)
            {
                return PortableDispatchInvokeResult.Fail(new PortableServiceFailure(
                    PortableHResults.DISP_E_PARAMNOTFOUND,
                    "Dispatch.PositionalCollidesWithNamed",
                    $"Positional argument {p} collides with a named argument for '{member.Parameters[p].Name}'.",
                    ArgErr: rawIndex));
            }
            boundRaw[p] = dispParams.Arguments[rawIndex];
            sourceArgIndex[p] = rawIndex;
        }

        // Prepare each parameter slot with strict cleanup on any failure.
        List<OwnedVariant> temporaries = [];
        PortablePreparedArgument[] prepared = new PortablePreparedArgument[paramCount];
        CaptureBranch?[] branches = new CaptureBranch?[paramCount];
        int?[] aliasGroups = ComputeAliasGroups(boundRaw);

        long budgetBefore = budget.Reserved;
        long? argsReserved = null;
        bool argsBudgetReleased = false;
        try
        {
            for (int i = 0; i < paramCount; i++)
            {
                PortableParameterDescriptor param = member.Parameters[i];
                PortableDispatchArgument? raw = boundRaw[i];
                int argErrIdx = sourceArgIndex[i] >= 0 ? sourceArgIndex[i] : i;

                if (raw is null || raw.IsMissing)
                {
                    if (!param.IsOptional)
                    {
                        return PortableDispatchInvokeResult.Fail(
                            new PortableServiceFailure(
                                PortableHResults.DISP_E_PARAMNOTOPTIONAL,
                                "Dispatch.RequiredParameterMissing",
                                $"Required parameter '{param.Name}' on '{_typeInfo.Name}.{member.Name}' was omitted.",
                                ArgErr: argErrIdx),
                            branches);
                    }

                    OwnedVariant defaultVal = param.HasDefault
                        ? param.DefaultValueFactory!()
                        : OwnedVariant.Missing();
                    temporaries.Add(defaultVal);
                    prepared[i] = new PortablePreparedArgument(param, defaultVal, CaptureBranch.NoForeignCode, null, null, wasOmitted: true);
                    branches[i] = CaptureBranch.NoForeignCode;
                    continue;
                }

                if (raw.IsByRef)
                {
                    PortableByRefSlot slot = raw.ByRefSlot!;
                    if (PortableCallFrame.ValidateByRefSlot(slot, _calleeDomain, _calleeTarget) is { } guardFail)
                    {
                        return PortableDispatchInvokeResult.Fail(guardFail with { ArgErr = argErrIdx }, branches);
                    }

                    if (param.IsByRef)
                    {
                        if (param.DeclaredType != VarType.Variant &&
                            slot.TargetType != VarType.Variant &&
                            slot.TargetType != param.DeclaredType)
                        {
                            return PortableDispatchInvokeResult.Fail(
                                new PortableServiceFailure(
                                    PortableHResults.DISP_E_TYPEMISMATCH,
                                    "Dispatch.ByRefTypeMismatch",
                                    $"ByRef parameter '{param.Name}' expects {param.DeclaredType}, got ByRef {slot.TargetType}.",
                                    ArgErr: argErrIdx),
                                branches);
                        }

                        // Alias-preserving ByRef binding: keep the validated wrapper without dereference-copying it (II-13 §9).
                        OwnedVariant aliasWrapper = ByRefVariants.CreateReference(slot.TargetType, slot.ReferentAddress);
                        temporaries.Add(aliasWrapper);
                        prepared[i] = new PortablePreparedArgument(param, aliasWrapper, null, slot, aliasGroups[i], wasOmitted: false);
                        branches[i] = null;
                        continue;
                    }

                    // By-value parameter supplied via ByRef caller lvalue: capture structurally with DereferenceByRef=true.
                    CaptureContract byRefContract = captureContract is not null
                        ? captureContract with { DereferenceByRef = true }
                        : new CaptureContract { DereferenceByRef = true };

                    CaptureResult byRefCaptured = ValueCapture.Capture(slot.WrapperPointer, byRefContract, budget);
                    if (!byRefCaptured.Succeeded)
                    {
                        return PortableDispatchInvokeResult.Fail(
                            new PortableServiceFailure(
                                PortableCallFrame.MapCaptureFailureHResult(byRefCaptured.Failure!),
                                $"Dispatch.CaptureFailed.{byRefCaptured.Failure!.Kind}",
                                byRefCaptured.Failure.Detail,
                                ArgErr: argErrIdx),
                            branches);
                    }

                    OwnedVariant capturedValue = byRefCaptured.Value!;
                    temporaries.Add(capturedValue);
                    if (!TryCoerceIfRequired(param, capturedValue, lcid, out OwnedVariant? coerced, out int coerceHr))
                    {
                        return PortableDispatchInvokeResult.Fail(
                            new PortableServiceFailure(
                                coerceHr,
                                "Dispatch.ArgumentTypeMismatch",
                                $"Cannot coerce parameter '{param.Name}' from {capturedValue.Type} to {param.DeclaredType}.",
                                ArgErr: argErrIdx),
                            branches);
                    }

                    if (coerced is not null)
                    {
                        temporaries.Add(coerced);
                        capturedValue = coerced;
                    }

                    prepared[i] = new PortablePreparedArgument(param, capturedValue, byRefCaptured.Branch, null, null, wasOmitted: false);
                    branches[i] = byRefCaptured.Branch;
                    continue;
                }

                // By-value argument: capture structurally through ValueCapture.Capture with DereferenceByRef=false (II-02 §4, T-INT-38).
                CaptureContract byValContract = captureContract is not null
                    ? captureContract with { DereferenceByRef = false }
                    : CaptureContract.ByValue;
                CaptureResult captured = ValueCapture.Capture(raw.Value!.Pointer, byValContract, budget);
                if (!captured.Succeeded)
                {
                    return PortableDispatchInvokeResult.Fail(
                        new PortableServiceFailure(
                            PortableCallFrame.MapCaptureFailureHResult(captured.Failure!),
                            $"Dispatch.CaptureFailed.{captured.Failure!.Kind}",
                            captured.Failure.Detail,
                            ArgErr: argErrIdx),
                        branches);
                }

                OwnedVariant owned = captured.Value!;
                temporaries.Add(owned);
                if (!TryCoerceIfRequired(param, owned, lcid, out OwnedVariant? coercedVal, out int hr))
                {
                    return PortableDispatchInvokeResult.Fail(
                        new PortableServiceFailure(
                            hr,
                            "Dispatch.ArgumentTypeMismatch",
                            $"Cannot coerce parameter '{param.Name}' from {owned.Type} to {param.DeclaredType}.",
                            ArgErr: argErrIdx),
                        branches);
                }

                if (coercedVal is not null)
                {
                    temporaries.Add(coercedVal);
                    owned = coercedVal;
                }

                prepared[i] = new PortablePreparedArgument(param, owned, captured.Branch, null, null, wasOmitted: false);
                branches[i] = captured.Branch;
            }

            // Snapshot argument-only capture reservations before invoking the handler so handler-owned return
            // allocations are not released prematurely on exit.
            argsReserved = Math.Max(0, budget.Reserved - budgetBefore);

            PortableServiceResult<OwnedVariant?> callOutcome;
            using (PortableCallFrame frame = new(
                member,
                invokeKind,
                lcid,
                _calleeDomain,
                _calleeTarget,
                budget,
                prepared,
                temporaries))
            {
                // Prevent the outer catch/finally from double-disposing temporaries owned by frame.
                temporaries = [];
                callOutcome = handler(frame);
            }

            // Release argument-only capture reservations before publishing error info so tight budgets aren't falsely exhausted.
            if (argsReserved is > 0)
            {
                budget.Release(argsReserved.Value);
            }
            argsBudgetReleased = true;

            if (!callOutcome.Succeeded)
            {
                PortableServiceFailure callFailure = callOutcome.Failure!;
                PortableErrorInfo errInfo = new()
                {
                    InterfaceId = _typeInfo.TypeId,
                    Source = callFailure.Source ?? _typeInfo.Name,
                    Description = callFailure.Message,
                    HelpFile = callFailure.HelpFile,
                    HelpContext = callFailure.HelpContext,
                    HResult = callFailure.HResult,
                };
                int setHr = errorSlot?.SetErrorInfo(errInfo, budget) ?? PortableHResults.S_OK;
                PortableErrorInfo effectiveErr = setHr == PortableHResults.E_OUTOFMEMORY
                    ? PortableErrorInfo.OutOfMemoryFallback
                    : errInfo;
                return PortableDispatchInvokeResult.Fail(
                    callFailure,
                    branches,
                    PortableExcepInfo.Eager(effectiveErr));
            }

            return PortableDispatchInvokeResult.Ok(callOutcome.Value, branches);
        }
        catch (Exception ex)
        {
            for (int i = temporaries.Count - 1; i >= 0; i--)
            {
                temporaries[i].Dispose();
            }
            temporaries.Clear();

            if (!argsBudgetReleased)
            {
                long toRelease = argsReserved ?? Math.Max(0, budget.Reserved - budgetBefore);
                if (toRelease > 0)
                {
                    budget.Release(toRelease);
                }
                argsBudgetReleased = true;
            }

            PortableServiceFailure exFailure = new(
                PortableHResults.DISP_E_EXCEPTION,
                "Dispatch.HandlerException",
                $"Portable dispatch handler for '{_typeInfo.Name}.{member.Name}' threw {ex.GetType().Name}: {ex.Message}");
            PortableErrorInfo errInfo = new()
            {
                InterfaceId = _typeInfo.TypeId,
                Source = _typeInfo.Name,
                Description = exFailure.Message,
                HResult = exFailure.HResult,
            };
            int setHr = errorSlot?.SetErrorInfo(errInfo, budget) ?? PortableHResults.S_OK;
            PortableErrorInfo effectiveErr = setHr == PortableHResults.E_OUTOFMEMORY
                ? PortableErrorInfo.OutOfMemoryFallback
                : errInfo;
            return PortableDispatchInvokeResult.Fail(exFailure, branches, PortableExcepInfo.Eager(effectiveErr));
        }
        finally
        {
            for (int i = temporaries.Count - 1; i >= 0; i--)
            {
                temporaries[i].Dispose();
            }

            // Release only the capture budget reserved for prepared call-frame arguments once the call settles.
            if (!argsBudgetReleased)
            {
                long toRelease = argsReserved ?? Math.Max(0, budget.Reserved - budgetBefore);
                if (toRelease > 0)
                {
                    budget.Release(toRelease);
                }
            }
        }
    }

    private static int FindParameterOrdinal(PortableMemberDescriptor member, int namedDispId, bool excludeRhsPutParam)
    {
        int limit = excludeRhsPutParam ? Math.Max(0, member.Parameters.Count - 1) : member.Parameters.Count;
        for (int i = 0; i < limit; i++)
        {
            if (member.Parameters[i].Ordinal == namedDispId)
            {
                return i;
            }
        }
        return -1;
    }

    private static int?[] ComputeAliasGroups(PortableDispatchArgument?[] bound)
    {
        int n = bound.Length;
        int[] parent = new int[n];
        for (int i = 0; i < n; i++)
        {
            parent[i] = i;
        }

        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }

        void Union(int x, int y)
        {
            int rx = Find(x);
            int ry = Find(y);
            if (rx != ry)
            {
                if (rx < ry)
                {
                    parent[ry] = rx;
                }
                else
                {
                    parent[rx] = ry;
                }
            }
        }

        for (int i = 0; i < n; i++)
        {
            PortableByRefSlot? slotA = bound[i]?.ByRefSlot;
            if (slotA is null || slotA.IsDisposed || slotA.WrapperPointer is null)
            {
                continue;
            }

            for (int j = i + 1; j < n; j++)
            {
                PortableByRefSlot? slotB = bound[j]?.ByRefSlot;
                if (slotB is null || slotB.IsDisposed || slotB.WrapperPointer is null)
                {
                    continue;
                }

                if (SlotsAliasForTarget(slotA, slotB))
                {
                    Union(i, j);
                }
            }
        }

        int?[] groups = new int?[n];
        Dictionary<int, int> rootToGroup = [];
        int nextGroup = 1;
        for (int i = 0; i < n; i++)
        {
            PortableByRefSlot? slot = bound[i]?.ByRefSlot;
            if (slot is null || slot.IsDisposed || slot.WrapperPointer is null)
            {
                continue;
            }

            int root = Find(i);
            if (!rootToGroup.TryGetValue(root, out int groupId))
            {
                groupId = nextGroup++;
                rootToGroup.Add(root, groupId);
            }
            groups[i] = groupId;
        }

        return groups;
    }

    private static bool SlotsAliasForTarget(PortableByRefSlot first, PortableByRefSlot second)
    {
        if (first.OwnerDomain != second.OwnerDomain)
        {
            return false;
        }

        ulong a = (ulong)first.ReferentAddress;
        ulong b = (ulong)second.ReferentAddress;
        if (a == 0 || b == 0)
        {
            return false;
        }
        if (a == b)
        {
            return true;
        }

        // Respect live target ABI VARIANT size (16 bytes backed by Wasm32Abi on Wasm32Ilp32 vs 24 bytes backed by
        // NativeVariant on LP64/WindowsX64) so adjacent 16-byte wasm32 VARIANTs at +0 and +16 are never falsely aliased.
        ulong firstVariantSize = (ulong)GetVariantSizeForTarget(first.OwnerTarget);
        ulong secondVariantSize = (ulong)GetVariantSizeForTarget(second.OwnerTarget);
        if (first.TargetType == VarType.Variant && b >= a && (b - a) < firstVariantSize)
        {
            return true;
        }
        if (second.TargetType == VarType.Variant && a >= b && (a - b) < secondVariantSize)
        {
            return true;
        }
        return false;
    }

    private static bool TryCoerceIfRequired(
        PortableParameterDescriptor param,
        OwnedVariant value,
        uint lcid,
        out OwnedVariant? coerced,
        out int hresult)
    {
        coerced = null;
        hresult = PortableHResults.S_OK;

        if (param.DeclaredType == VarType.Variant || value.Type == param.DeclaredType)
        {
            return true;
        }

        // Preserve exact-byte BSTRs and arrays without silent reinterpretation.
        if (VarTypes.IsArray(param.DeclaredType) || VarTypes.IsObject(param.DeclaredType))
        {
            hresult = PortableHResults.DISP_E_TYPEMISMATCH;
            return false;
        }

        OwnedVariant? converted = OwnedVariant.ChangeType(value.Pointer, param.DeclaredType, lcid, out hresult);
        if (converted is null)
        {
            if (hresult == PortableHResults.S_OK)
            {
                hresult = PortableHResults.DISP_E_TYPEMISMATCH;
            }
            return false;
        }

        coerced = converted;
        return true;
    }

    /// <summary>
    /// Returns the verified ABI <c>VARIANT</c> byte size for <paramref name="target"/>, backed by
    /// <see cref="Wasm32Abi.VariantSize"/> (16) for <c>wasm32-ilp32</c> and <see cref="NativeVariant"/> (24) for 64-bit targets.
    /// </summary>
    public static int GetVariantSizeForTarget(TargetDeclaration target)
    {
        ArgumentNullException.ThrowIfNull(target);
        int abiSize = target.PointerSize == Wasm32Abi.PointerSize
            ? Unsafe.SizeOf<Wasm32Variant>()
            : Unsafe.SizeOf<NativeVariant>();
        if (target.Variant.Size != abiSize)
        {
            throw new ArgumentException(
                $"Target declaration '{target.Target}' Variant.Size ({target.Variant.Size}) disagrees with live ABI struct size ({abiSize}).",
                nameof(target));
        }
        return abiSize;
    }

    /// <summary>
    /// Returns the verified ABI pointer byte stride for <paramref name="target"/>, backed by
    /// <see cref="Wasm32Abi.PointerSize"/> (4) for <c>wasm32-ilp32</c> and 8 for 64-bit targets.
    /// </summary>
    public static int GetPointerStrideForTarget(TargetDeclaration target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return target.PointerSize == Wasm32Abi.PointerSize ? Wasm32Abi.PointerSize : 8;
    }
}
