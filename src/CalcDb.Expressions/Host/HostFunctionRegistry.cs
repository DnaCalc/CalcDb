using System.Diagnostics.CodeAnalysis;

using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Expressions.Host;

/// <summary>The semantic family of a resolvable function or host member (II-10 §22).</summary>
public enum FunctionSemanticFamily : byte
{
    Builtin = 0,
    Database = 1,
    AccessHost = 2,
    OptInDnaHost = 3,
}

/// <summary>Whether a host member is invoked as a function call or a property access (II-10 §23).</summary>
public enum HostMemberKind : byte
{
    Function = 0,
    PropertyGet = 1,
}

/// <summary>
/// Conservative effect metadata for optimization and safety decisions (II-10 §22).
/// Opaque callbacks default conservatively to <see cref="OpaqueCallbackDefault"/>.
/// Kept strictly separate from <see cref="SandboxPolicy"/> admission.
/// </summary>
[Flags]
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "Matches the explicit HostEffectFlags contract in W-06/host-extension.")]
public enum HostEffectFlags : uint
{
    None = 0,
    MayError = 1 << 0,
    DatabaseRead = 1 << 1,
    DatabaseWrite = 1 << 2,
    MayReenter = 1 << 3,
    ReadsClock = 1 << 4,
    UsesRandomState = 1 << 5,
    ExternalUnknown = 1 << 6,

    OpaqueCallbackDefault = MayError | MayReenter | ExternalUnknown,
}

/// <summary>Parameter passing direction (II-10 §24).</summary>
public enum ArgumentDirection : byte
{
    ByVal = 0,
    ByRef = 1,
}

/// <summary>How an argument value is coerced to its declared parameter type (II-10 §24, F-93).</summary>
public enum ArgumentCoercionRule : byte
{
    /// <summary>Preserve Variant subtype (used for <c>Variant</c> parameters).</summary>
    Variant = 0,

    /// <summary>Require exact runtime tag without coercion.</summary>
    Exact = 1,

    /// <summary>Coerce using Automation rules to <see cref="ArgumentContract.DeclaredType"/>.</summary>
    OleAutomationCoerce = 2,
}

/// <summary>How ByRef parameters handle temporaries and aliased lvalues (II-10 §24, F-93, T-EXPR-54).</summary>
public enum ArgumentAliasPolicy : byte
{
    /// <summary>Each argument receives an independently owned input snapshot.</summary>
    IndependentSnapshot = 0,

    /// <summary>A query expression or non-writable source fed to ByRef gets an owned temporary cell (no disk mutation).</summary>
    TemporaryCellOnly = 1,

    /// <summary>Multiple references to the same writable host variable share one retained alias cell.</summary>
    PreserveByRefAlias = 2,
}

/// <summary>Who owns cleanup of an argument value (II-10 §24).</summary>
public enum ArgumentCleanupOwnership : byte
{
    AttemptOwned = 0,
    CallerOwned = 1,
    CalleeClonesIfRetained = 2,
}

/// <summary>How an omitted optional parameter is materialized (II-10 §24, F-93, evidence/r-access-host/generated-module).</summary>
public enum OptionalDefaultKind : byte
{
    None = 0,

    /// <summary>Omitted Optional Variant becomes <c>VT_ERROR DISP_E_PARAMNOTFOUND</c> (<c>0x80020004</c>), never Empty or Null.</summary>
    MissingMarker = 1,

    /// <summary>Omitted typed Optional uses the signature's imported default scalar value.</summary>
    TypedDefault = 2,
}

/// <summary>
/// Lossless COM <see cref="VarType"/> and raw payload for an optional parameter default imported from
/// <c>ITypeInfo</c> (<c>PARAMDESCEX.varDefaultValue</c>) or constructed explicitly
/// (W-06/host-extension, II-02 §§3–4, II-10 §24, F-93, T-INT-35/36, BUG-CRB-067):
/// preserves <c>VT_CY</c> scaled 64-bit units, full 96-bit+scale+sign <see cref="DecimalValue"/>, exact IEEE-754
/// <c>VT_DATE</c> double bits (without <see cref="DateTime.FromOADate"/>/<see cref="DateTime.ToOADate"/> flipping
/// negative fractional dates like <c>-0.5</c> or throwing on out-of-range OA dates), raw <c>byte[]</c> for odd-byte /
/// null / empty <c>VT_BSTR</c> payloads, explicit <c>VT_ERROR</c> SCODEs, and distinct <c>VT_EMPTY</c> vs
/// <c>VT_NULL</c>.
/// </summary>
public sealed class OptionalDefaultValue : IEquatable<OptionalDefaultValue>
{
    private readonly byte[]? _bstrBytes;

    private OptionalDefaultValue(
        VarType varType,
        long rawInt64 = 0,
        DecimalValue? decimalValue = null,
        byte[]? bstrBytes = null,
        bool isNullBstr = false)
    {
        VarType = varType;
        RawInt64 = rawInt64;
        DecimalValue = decimalValue;
        _bstrBytes = bstrBytes;
        IsNullBstr = isNullBstr;
    }

    public VarType VarType { get; }

    public long RawInt64 { get; }

    public DecimalValue? DecimalValue { get; }

    public ReadOnlySpan<byte> BstrBytes => _bstrBytes;

    public bool IsNullBstr { get; }

    public static OptionalDefaultValue Empty { get; } = new(VarType.Empty);

    public static OptionalDefaultValue Null { get; } = new(VarType.Null);

    public static OptionalDefaultValue NullBstr { get; } = new(VarType.Bstr, isNullBstr: true);

    public static OptionalDefaultValue FromInt16(short value) => new(VarType.I2, rawInt64: value);

    public static OptionalDefaultValue FromInt32(int value) => new(VarType.I4, rawInt64: value);

    public static OptionalDefaultValue FromByte(byte value) => new(VarType.UI1, rawInt64: value);

    public static OptionalDefaultValue FromInt64(long value) => new(VarType.I8, rawInt64: value);

    public static OptionalDefaultValue FromSingle(float value) => new(VarType.R4, rawInt64: BitConverter.SingleToInt32Bits(value));

    public static OptionalDefaultValue FromDouble(double value) => new(VarType.R8, rawInt64: BitConverter.DoubleToInt64Bits(value));

    public static OptionalDefaultValue FromBoolean(bool value) => new(VarType.Bool, rawInt64: value ? -1 : 0);

    /// <summary>Exact <c>VT_CY</c> default from its scaled 64-bit integer (amount × 10,000).</summary>
    public static OptionalDefaultValue FromCurrency(long scaledUnits) => new(VarType.Currency, rawInt64: scaledUnits);

    /// <summary>Exact <c>VT_DECIMAL</c> default preserving 96-bit mantissa, scale (0..28), and sign (including -0).</summary>
    public static OptionalDefaultValue FromDecimal(DecimalValue value) => new(VarType.Decimal, decimalValue: value);

    /// <summary>Exact <c>VT_DATE</c> default from its raw OLE Automation IEEE-754 double value.</summary>
    public static OptionalDefaultValue FromDate(double oaDate) => new(VarType.Date, rawInt64: BitConverter.DoubleToInt64Bits(oaDate));

    /// <summary>Exact <c>VT_DATE</c> default from its raw 64-bit IEEE-754 bit pattern.</summary>
    public static OptionalDefaultValue FromDateBits(long bits) => new(VarType.Date, rawInt64: bits);

    /// <summary>Exact allocated <c>VT_BSTR</c> default from raw bytes (preserving odd byte counts, embedded NULs, lone surrogates, and empty allocated BSTR).</summary>
    public static OptionalDefaultValue FromBstrBytes(ReadOnlySpan<byte> bytes) =>
        new(VarType.Bstr, bstrBytes: bytes.IsEmpty ? [] : bytes.ToArray(), isNullBstr: false);

    /// <summary>Exact <c>VT_ERROR</c> default preserving its 32-bit SCODE.</summary>
    public static OptionalDefaultValue FromError(int scode) => new(VarType.Error, rawInt64: scode);

    public OwnedVariant ToOwnedVariant() => VarType switch
    {
        VarType.Empty => OwnedVariant.Empty(),
        VarType.Null => OwnedVariant.Null(),
        VarType.I2 => OwnedVariant.FromInt16(unchecked((short)RawInt64)),
        VarType.I4 => OwnedVariant.FromInt32(unchecked((int)RawInt64)),
        VarType.UI1 => OwnedVariant.FromByte(unchecked((byte)RawInt64)),
        VarType.I8 => OwnedVariant.FromInt64(RawInt64),
        VarType.R4 => OwnedVariant.FromSingle(BitConverter.Int32BitsToSingle(unchecked((int)RawInt64))),
        VarType.R8 => OwnedVariant.FromDouble(BitConverter.Int64BitsToDouble(RawInt64)),
        VarType.Bool => OwnedVariant.FromBoolean(RawInt64 != 0),
        VarType.Currency => OwnedVariant.FromCurrency(RawInt64),
        VarType.Decimal => OwnedVariant.FromDecimal(DecimalValue!.Value),
        VarType.Date => OwnedVariant.FromDate(BitConverter.Int64BitsToDouble(RawInt64)),
        VarType.Bstr => IsNullBstr ? OwnedVariant.NullBstr() : OwnedVariant.FromBstrBytes(_bstrBytes ?? []),
        VarType.Error => OwnedVariant.FromError(unchecked((int)RawInt64)),
        _ => throw new NotSupportedException($"Unsupported OptionalDefaultValue VarType {VarType}."),
    };

    public bool Equals(OptionalDefaultValue? other)
    {
        if (other is null || VarType != other.VarType || RawInt64 != other.RawInt64 || IsNullBstr != other.IsNullBstr)
        {
            return false;
        }
        if (DecimalValue != other.DecimalValue)
        {
            return false;
        }
        if (_bstrBytes is null || other._bstrBytes is null)
        {
            return _bstrBytes is null && other._bstrBytes is null;
        }
        return _bstrBytes.AsSpan().SequenceEqual(other._bstrBytes);
    }

    public override bool Equals(object? obj) => Equals(obj as OptionalDefaultValue);

    public override int GetHashCode()
    {
        var hc = new HashCode();
        hc.Add(VarType);
        hc.Add(RawInt64);
        hc.Add(DecimalValue);
        hc.Add(IsNullBstr);
        if (_bstrBytes is not null)
        {
            hc.AddBytes(_bstrBytes);
        }
        return hc.ToHashCode();
    }
}

/// <summary>Immutable argument contract derived from signature metadata (II-10 §24).</summary>
public sealed record ArgumentContract(
    string Name,
    int LogicalIndex,
    VarType DeclaredType = VarType.Variant,
    ArgumentDirection Direction = ArgumentDirection.ByVal,
    bool IsOptional = false,
    OptionalDefaultKind DefaultKind = OptionalDefaultKind.None,
    object? DefaultValue = null,
    ArgumentCoercionRule CoercionRule = ArgumentCoercionRule.Variant,
    ArgumentAliasPolicy AliasPolicy = ArgumentAliasPolicy.IndependentSnapshot,
    ArgumentCleanupOwnership CleanupOwnership = ArgumentCleanupOwnership.AttemptOwned)
{
    public bool HasExplicitDefault => IsOptional && DefaultKind != OptionalDefaultKind.None;

    public static ArgumentContract ByValVariant(string name, int index) =>
        new(name, index, VarType.Variant, ArgumentDirection.ByVal);

    public static ArgumentContract ByValTyped(string name, int index, VarType declaredType) =>
        new(name, index, declaredType, ArgumentDirection.ByVal, CoercionRule: ArgumentCoercionRule.OleAutomationCoerce);

    public static ArgumentContract OptionalVariant(string name, int index) =>
        new(name, index, VarType.Variant, ArgumentDirection.ByVal, IsOptional: true, DefaultKind: OptionalDefaultKind.MissingMarker);

    public static ArgumentContract OptionalTyped(string name, int index, VarType declaredType, object? defaultValue) =>
        new(name, index, declaredType, ArgumentDirection.ByVal, IsOptional: true, DefaultKind: OptionalDefaultKind.TypedDefault, DefaultValue: defaultValue, CoercionRule: ArgumentCoercionRule.OleAutomationCoerce);

    public static ArgumentContract ByRefParameter(string name, int index, VarType declaredType = VarType.Variant, ArgumentAliasPolicy aliasPolicy = ArgumentAliasPolicy.PreserveByRefAlias) =>
        new(name, index, declaredType, ArgumentDirection.ByRef, CoercionRule: declaredType == VarType.Variant ? ArgumentCoercionRule.Variant : ArgumentCoercionRule.OleAutomationCoerce, AliasPolicy: aliasPolicy);
}

/// <summary>How the caller acquires a stable value from a host invocation return (II-10 §24).</summary>
public enum ResultAcquisitionMode : byte
{
    DirectCopy = 0,
    RetainObject = 1,
    SnapshotReferent = 2,
    TransferRetainedOwner = 3,
}

/// <summary>Immutable return-value contract for a host function (II-10 §24).</summary>
public sealed record ResultContract(
    VarType DeclaredType = VarType.Variant,
    ResultAcquisitionMode AcquisitionMode = ResultAcquisitionMode.DirectCopy,
    bool AllowByRefReturn = false,
    bool NormalizeBoolToInt16InExpression = true,
    IReadOnlySet<VarType>? PermittedTags = null)
{
    public static ResultContract VariantDefault { get; } = new();

    public bool IsTagPermitted(VarType tag)
    {
        if (VarTypes.IsByRef(tag) && !AllowByRefReturn)
        {
            return false;
        }
        return PermittedTags is null || PermittedTags.Count == 0 || PermittedTags.Contains(tag);
    }
}

/// <summary>How a descriptor's public names may be qualified in expressions (II-10 §22; r-access-host/generated-module call 33).</summary>
public enum NameQualificationPolicy : byte
{
    /// <summary>Only unqualified name calls are admitted (matches Access <c>Application.Eval</c> rejecting <c>CalcDbGen.CalcDbEcho</c>).</summary>
    UnqualifiedOnly = 0,

    /// <summary>Only module/scope-qualified calls are admitted.</summary>
    QualifiedOnly = 1,

    /// <summary>Both unqualified and <c>Module.Name</c>-qualified calls are admitted.</summary>
    UnqualifiedOrModuleQualified = 2,
}

/// <summary>Records how a function descriptor was resolved (II-10 §22).</summary>
public sealed record ResolverProvenance(string ResolverKind, string SourceScope, string? ModuleOrProviderName = null);

/// <summary>COM apartment model classification for provider delivery (II-10 §25, K-THREAD, PRD-02).</summary>
public enum ApartmentKind : byte
{
    PortableManaged = 0,
    Sta = 1,
    Mta = 2,
    Free = 3,
}

/// <summary>Records the COM/host apartment context in which a provider reference is valid (II-10 §§22, 25).</summary>
public sealed record HostApartmentContext(ApartmentKind Kind, int? OwnerThreadId = null, string Description = "portable")
{
    public static HostApartmentContext Portable { get; } = new(ApartmentKind.PortableManaged, null, "portable-managed");

    public static HostApartmentContext CurrentSta(string description = "caller-sta") =>
        new(ApartmentKind.Sta, Environment.CurrentManagedThreadId, description);
}

/// <summary>Captured Automation EXCEPINFO and IErrorInfo channels kept distinct from cleanup (II-10 §26, T-EXPR-60).</summary>
public sealed record HostExceptionInfo(
    int Scode,
    string? Source = null,
    string? Description = null,
    string? HelpFile = null,
    uint HelpContext = 0,
    bool HasDeferredFill = false,
    string? IErrorInfoDescription = null,
    string? DeferredFillFailure = null);

/// <summary>Portable invocation request passed to an <see cref="IHostInvokerOwner"/> outside all engine latches.</summary>
public sealed class HostInvokeRequest
{
    public required long InvocationId { get; init; }

    public required long FunctionIdentity { get; init; }

    public required string InvokedName { get; init; }

    public required HostMemberKind MemberKind { get; init; }

    public required HostExpressionRoute Route { get; init; }

    public required uint Lcid { get; init; }

    public required IReadOnlyList<CallFrameArgument> Arguments { get; init; }

    public required InvocationAttempt Attempt { get; init; }
}

/// <summary>Portable result of one provider entry through <see cref="IHostInvokerOwner.Invoke"/>.</summary>
public sealed class HostInvokeOutcome
{
    public bool Succeeded { get; init; }

    public ExternalEntryState EntryState { get; init; } = ExternalEntryState.Entered;

    public OwnedVariant? ReturnValue { get; init; }

    public bool ReturnedByRefReferentRequiresSnapshot { get; init; }

    public int HResult { get; init; }

    public int? ErrorNumber { get; init; }

    public int? ArgumentErrorIndex { get; init; }

    public bool ArgumentIndexIsReversedDispparams { get; init; }

    public HostExceptionInfo? ExceptionInfo { get; init; }

    public ExpressionFailure? MappedFailure { get; init; }

    public static HostInvokeOutcome Success(OwnedVariant value, bool returnedByRefReferentRequiresSnapshot = false) => new()
    {
        Succeeded = true,
        EntryState = ExternalEntryState.Entered,
        ReturnValue = value,
        ReturnedByRefReferentRequiresSnapshot = returnedByRefReferentRequiresSnapshot,
        HResult = 0,
    };

    public static HostInvokeOutcome Failure(
        int hResult,
        ExternalEntryState entryState,
        int? errorNumber = null,
        HostExceptionInfo? exceptionInfo = null,
        int? argumentErrorIndex = null,
        bool argumentIndexIsReversedDispparams = false,
        ExpressionFailure? mappedFailure = null) => new()
    {
        Succeeded = false,
        EntryState = entryState,
        HResult = hResult,
        ErrorNumber = errorNumber,
        ExceptionInfo = exceptionInfo,
        ArgumentErrorIndex = argumentErrorIndex,
        ArgumentIndexIsReversedDispparams = argumentIndexIsReversedDispparams,
        MappedFailure = mappedFailure,
    };
}

/// <summary>
/// Portable owner of a provider reference and implementation (II-10 §22).
/// COM <c>IDispatch</c>/<c>ITypeInfo</c> and CalcVBA provider adapters implement this interface without pulling
/// Windows P/Invokes or COM interop into <c>CalcDb.Expressions</c>.
/// <see cref="Retain"/> and <see cref="IDisposable.Dispose"/> are always invoked outside internal registry latches.
/// </summary>
public interface IHostInvokerOwner : IDisposable
{
    string ProviderIdentity { get; }

    long ProviderIncarnation { get; }

    HostApartmentContext ApartmentContext { get; }

    object? TypeMetadata => null;

    IHostInvokerOwner Retain();

    HostInvokeOutcome Invoke(HostInvokeRequest request);
}

/// <summary>
/// Local managed reference-counted holder for an <see cref="IHostInvokerOwner"/> (II-10 §22):
/// allows <see cref="HostFunctionRegistry"/> to increment local ownership inside its short latch without ever
/// executing foreign <c>AddRef</c> or <c>Release</c> under the lock.
/// </summary>
internal sealed class RetainedInvokerHandle
{
    private readonly IHostInvokerOwner _owner;
    private int _refCount;

    public RetainedInvokerHandle(IHostInvokerOwner retainedOwner)
    {
        ArgumentNullException.ThrowIfNull(retainedOwner);
        _owner = retainedOwner;
        _refCount = 1;
    }

    public IHostInvokerOwner Owner => _owner;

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

    /// <summary>Release one local reference; disposes the foreign owner when the count hits 0 (must run outside locks).</summary>
    public void Release()
    {
        if (Interlocked.Decrement(ref _refCount) == 0)
        {
            _owner.Dispose();
        }
    }
}

/// <summary>Scoped lease on a retained <see cref="IHostInvokerOwner"/>; disposes outside locks.</summary>
public sealed class HostInvokerLease : IDisposable
{
    private RetainedInvokerHandle? _handle;

    internal HostInvokerLease(RetainedInvokerHandle handle)
    {
        _handle = handle;
    }

    public IHostInvokerOwner Owner
    {
        get
        {
            ObjectDisposedException.ThrowIf(_handle is null, this);
            return _handle.Owner;
        }
    }

    public HostInvokerLease CloneLease()
    {
        RetainedInvokerHandle? h = _handle;
        ObjectDisposedException.ThrowIf(h is null || !h.TryAcquire(), this);
        return new HostInvokerLease(h);
    }

    public void Dispose()
    {
        RetainedInvokerHandle? h = Interlocked.Exchange(ref _handle, null);
        h?.Release();
    }
}

/// <summary>
/// Immutable descriptor for a resolved host function or property (II-10 §22).
/// <see cref="FunctionIdentity"/> is stable across aliases and never reused within the registry incarnation.
/// </summary>
public sealed class FunctionDescriptor
{
    public required long FunctionIdentity { get; init; }

    public required string ProviderIdentity { get; init; }

    public required long ProviderIncarnation { get; init; }

    public required long DefinitionGeneration { get; init; }

    public required long SignatureGeneration { get; init; }

    public required FunctionSemanticFamily SemanticFamily { get; init; }

    public HostMemberKind MemberKind { get; init; } = HostMemberKind.Function;

    public required string CanonicalName { get; init; }

    public required IReadOnlyList<string> PublicNames { get; init; }

    public NameQualificationPolicy QualificationPolicy { get; init; } = NameQualificationPolicy.UnqualifiedOnly;

    public string? ModuleQualifier { get; init; }

    public required IReadOnlySet<ExpressionUse> AdmittedUses { get; init; }

    public required IReadOnlySet<HostExpressionRoute> AdmittedRoutes { get; init; }

    public required IReadOnlyList<ArgumentContract> ArgumentContracts { get; init; }

    public bool IsVariadic { get; init; }

    public int MinimumRequiredArguments
    {
        get
        {
            int required = 0;
            for (int i = 0; i < ArgumentContracts.Count; i++)
            {
                if (!ArgumentContracts[i].IsOptional)
                {
                    required = i + 1;
                }
            }
            return required;
        }
    }

    public int MaximumArguments => IsVariadic ? int.MaxValue : ArgumentContracts.Count;

    public required ResultContract ResultContract { get; init; }

    public HostEffectFlags Effects { get; init; } = HostEffectFlags.OpaqueCallbackDefault;

    public required string PolicyCapabilityIdentity { get; init; }

    public required ResolverProvenance ResolverProvenance { get; init; }

    public required PortabilityDependency PortabilityRequirement { get; init; }

    public required HostApartmentContext ProviderApartmentContext { get; init; }

    public required IHostInvokerOwner InvokerOwner { get; init; }

    public object? RetainedTypeMetadata { get; init; }

    /// <summary>Retain a fresh independent owner reference outside any registry lock.</summary>
    public IHostInvokerOwner RetainInvokerOutsideLock() => InvokerOwner.Retain();
}

/// <summary>A bound host-function occurrence retained by an <see cref="ExpressionProgram"/> (II-10 §22).</summary>
public sealed class BoundFunction : IDisposable
{
    private HostInvokerLease? _lease;

    internal BoundFunction(
        FunctionDescriptor descriptor,
        HostInvokerLease lease,
        int expressionNodeId,
        string bindingScopeIdentity,
        long bindingScopeGeneration,
        long registryIncarnation,
        long bindingGeneration,
        long admittedPolicyGeneration)
    {
        Descriptor = descriptor;
        _lease = lease;
        ExpressionNodeId = expressionNodeId;
        BindingScopeIdentity = bindingScopeIdentity;
        BindingScopeGeneration = bindingScopeGeneration;
        RegistryIncarnation = registryIncarnation;
        BindingGeneration = bindingGeneration;
        AdmittedPolicyGeneration = admittedPolicyGeneration;
        ArgumentRecipe = descriptor.ArgumentContracts;
    }

    public FunctionDescriptor Descriptor { get; }

    public int ExpressionNodeId { get; }

    public string BindingScopeIdentity { get; }

    public long BindingScopeGeneration { get; }

    public long RegistryIncarnation { get; }

    public long BindingGeneration { get; }

    public long AdmittedPolicyGeneration { get; }

    public IReadOnlyList<ArgumentContract> ArgumentRecipe { get; }

    internal HostInvokerLease Lease => _lease ?? throw new ObjectDisposedException(nameof(BoundFunction));

    public void Dispose()
    {
        HostInvokerLease? l = Interlocked.Exchange(ref _lease, null);
        l?.Dispose();
    }
}

/// <summary>Input specification for registering or replacing a function in <see cref="HostFunctionRegistry"/>.</summary>
public sealed class FunctionRegistration
{
    public required string CanonicalName { get; init; }

    public IReadOnlyList<string>? Aliases { get; init; }

    public required string ProviderIdentity { get; init; }

    public long DefinitionGeneration { get; init; } = 1;

    public long SignatureGeneration { get; init; } = 1;

    public FunctionSemanticFamily SemanticFamily { get; init; } = FunctionSemanticFamily.OptInDnaHost;

    public HostMemberKind MemberKind { get; init; } = HostMemberKind.Function;

    public NameQualificationPolicy QualificationPolicy { get; init; } = NameQualificationPolicy.UnqualifiedOnly;

    public string? ModuleQualifier { get; init; }

    public IReadOnlySet<ExpressionUse>? AdmittedUses { get; init; }

    public IReadOnlySet<HostExpressionRoute>? AdmittedRoutes { get; init; }

    public IReadOnlyList<ArgumentContract> ArgumentContracts { get; init; } = [];

    public bool IsVariadic { get; init; }

    public ResultContract ResultContract { get; init; } = ResultContract.VariantDefault;

    public HostEffectFlags Effects { get; init; } = HostEffectFlags.OpaqueCallbackDefault;

    public required string PolicyCapabilityIdentity { get; init; }

    public ResolverProvenance? ResolverProvenance { get; init; }

    public PortabilityDependency? PortabilityRequirement { get; init; }

    public required IHostInvokerOwner InvokerOwner { get; init; }
}

/// <summary>Outcome status of resolving a name in <see cref="HostFunctionRegistry"/>.</summary>
public enum HostResolutionStatus : byte
{
    Resolved = 0,
    NotFound = 1,
    Ambiguous = 2,
    InvalidQualification = 3,
    UnsupportedUse = 4,
    UnsupportedRoute = 5,
    WrongMemberKind = 6,
}

/// <summary>Result of resolving a function/property name in <see cref="HostFunctionRegistry"/>.</summary>
public readonly record struct HostResolutionResult(
    HostResolutionStatus Status,
    FunctionDescriptor? Descriptor,
    long RegistryIncarnation,
    long BindingGeneration,
    string? Detail = null);

/// <summary>
/// Thread-safe, versioned host function and property registry (II-10 §22, T-EXPR-52):
/// <list type="bullet">
/// <item><see cref="FunctionDescriptor.FunctionIdentity"/> is strictly monotonic and never reused within a registry incarnation.</item>
/// <item>Foreign <see cref="IHostInvokerOwner.Retain"/> and <see cref="IDisposable.Dispose"/> are NEVER invoked under the registry lock.</item>
/// <item>Unregistering, replacing, or reloading removes future resolution authority while active bindings/calls retain their old descriptor and invoker owner.</item>
/// </list>
/// </summary>
public sealed class HostFunctionRegistry : IDisposable
{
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

    private sealed class RegistryEntry
    {
        public required FunctionDescriptor Descriptor { get; init; }
        public required RetainedInvokerHandle Handle { get; init; }
        public required HashSet<string> AllLookupKeys { get; init; }
    }

    private readonly Lock _sync = new();
    private readonly Dictionary<string, List<RegistryEntry>> _byName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<long, RegistryEntry> _byIdentity = [];
    private readonly Dictionary<string, long> _providerIncarnations = new(StringComparer.OrdinalIgnoreCase);
    private long _nextFunctionIdentity = 1;
    private long _bindingGeneration = 1;
    private bool _disposed;

    public HostFunctionRegistry(long registryIncarnation = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(registryIncarnation);
        RegistryIncarnation = registryIncarnation;
    }

    public long RegistryIncarnation { get; }

    public long BindingGeneration
    {
        get
        {
            lock (_sync)
            {
                return _bindingGeneration;
            }
        }
    }

    /// <summary>
    /// Register a host function or property (or replace an existing conflicting registration when
    /// <paramref name="replaceExisting"/> is true). Prepares and retains the invoker owner OUTSIDE the registry lock.
    /// </summary>
    public FunctionDescriptor Register(FunctionRegistration registration, bool replaceExisting = false)
    {
        ArgumentNullException.ThrowIfNull(registration);
        ArgumentException.ThrowIfNullOrWhiteSpace(registration.CanonicalName);
        ArgumentException.ThrowIfNullOrWhiteSpace(registration.ProviderIdentity);
        ArgumentException.ThrowIfNullOrWhiteSpace(registration.PolicyCapabilityIdentity);
        ArgumentNullException.ThrowIfNull(registration.InvokerOwner);

        // Prepare foreign retention outside the registry lock (II-10 §22).
        IHostInvokerOwner retainedOwner = registration.InvokerOwner.Retain();
        var newHandle = new RetainedInvokerHandle(retainedOwner);
        List<RetainedInvokerHandle>? displacedHandles = null;

        try
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                if (!_providerIncarnations.TryGetValue(registration.ProviderIdentity, out long providerIncarnation))
                {
                    providerIncarnation = Math.Max(1, registration.InvokerOwner.ProviderIncarnation);
                    _providerIncarnations[registration.ProviderIdentity] = providerIncarnation;
                }

                (List<string> publicNames, HashSet<string> keys) = BuildLookupKeys(registration);
                IReadOnlySet<HostExpressionRoute> candidateRoutes = registration.AdmittedRoutes ?? DefaultRoutes;
                if (!replaceExisting)
                {
                    foreach (string key in keys)
                    {
                        if (_byName.TryGetValue(key, out List<RegistryEntry>? existing))
                        {
                            foreach (RegistryEntry oldEntry in existing)
                            {
                                if (RegistrationsConflict(oldEntry.Descriptor.MemberKind, oldEntry.Descriptor.AdmittedRoutes, registration.MemberKind, candidateRoutes))
                                {
                                    throw new InvalidOperationException($"Host function name '{key}' is already registered.");
                                }
                            }
                        }
                    }
                }
                else
                {
                    displacedHandles = [];
                    foreach (string key in keys)
                    {
                        if (_byName.TryGetValue(key, out List<RegistryEntry>? existing))
                        {
                            foreach (RegistryEntry oldEntry in existing.ToArray())
                            {
                                if (RegistrationsConflict(oldEntry.Descriptor.MemberKind, oldEntry.Descriptor.AdmittedRoutes, registration.MemberKind, candidateRoutes))
                                {
                                    RemoveEntryLocked(oldEntry);
                                    displacedHandles.Add(oldEntry.Handle);
                                }
                            }
                        }
                    }
                }

                long identity = _nextFunctionIdentity++;
                FunctionDescriptor descriptor = BuildDescriptor(registration, identity, providerIncarnation, publicNames, retainedOwner);
                var entry = new RegistryEntry
                {
                    Descriptor = descriptor,
                    Handle = newHandle,
                    AllLookupKeys = keys,
                };
                AddEntryLocked(entry);
                _bindingGeneration++;
                newHandle = null!; // ownership transferred to registry
                return descriptor;
            }
        }
        finally
        {
            // Release any displaced or uncommitted handles strictly outside _sync.
            newHandle?.Release();
            if (displacedHandles is not null)
            {
                foreach (RetainedInvokerHandle displaced in displacedHandles)
                {
                    displaced.Release();
                }
            }
        }
    }

    /// <summary>
    /// Atomically register a batch of host functions or properties (or replace conflicting existing registrations when
    /// <paramref name="replaceExisting"/> is true). Validates every entry and intra-batch duplicate keys, retains all
    /// foreign invoker owners strictly outside <see cref="_sync"/>, and only displaces existing entries once all checks
    /// pass under <see cref="_sync"/> so a mid-batch failure never destroys displaced registrations.
    /// </summary>
    public IReadOnlyList<FunctionDescriptor> RegisterBatch(
        IReadOnlyList<FunctionRegistration> batch,
        bool replaceExisting = false)
    {
        ArgumentNullException.ThrowIfNull(batch);

        if (batch.Count == 0)
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
            }
            return [];
        }

        // Validate registration metadata and intra-batch key conflicts before touching foreign Retain().
        var validated = new List<(FunctionRegistration Reg, List<string> PublicNames, HashSet<string> Keys)>(batch.Count);
        var batchEntriesByKey = new Dictionary<string, List<(HostMemberKind Kind, IReadOnlySet<HostExpressionRoute> Routes)>>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < batch.Count; i++)
        {
            FunctionRegistration reg = batch[i];
            ArgumentNullException.ThrowIfNull(reg);
            ArgumentException.ThrowIfNullOrWhiteSpace(reg.CanonicalName);
            ArgumentException.ThrowIfNullOrWhiteSpace(reg.ProviderIdentity);
            ArgumentException.ThrowIfNullOrWhiteSpace(reg.PolicyCapabilityIdentity);
            ArgumentNullException.ThrowIfNull(reg.InvokerOwner);

            (List<string> publicNames, HashSet<string> keys) = BuildLookupKeys(reg);
            IReadOnlySet<HostExpressionRoute> regRoutes = reg.AdmittedRoutes ?? DefaultRoutes;
            foreach (string key in keys)
            {
                if (!batchEntriesByKey.TryGetValue(key, out List<(HostMemberKind Kind, IReadOnlySet<HostExpressionRoute> Routes)>? seen))
                {
                    seen = [];
                    batchEntriesByKey[key] = seen;
                }
                else
                {
                    foreach ((HostMemberKind seenKind, IReadOnlySet<HostExpressionRoute> seenRoutes) in seen)
                    {
                        if (RegistrationsConflict(seenKind, seenRoutes, reg.MemberKind, regRoutes))
                        {
                            throw new InvalidOperationException($"Host function name '{key}' is duplicated within the registration batch.");
                        }
                    }
                }
                seen.Add((reg.MemberKind, regRoutes));
            }
            validated.Add((reg, publicNames, keys));
        }

        // Prepare foreign retention strictly outside _sync (II-10 §22).
        var prepared = new List<(FunctionRegistration Reg, IHostInvokerOwner Owner, RetainedInvokerHandle Handle, List<string> PublicNames, HashSet<string> Keys)>(validated.Count);
        List<RetainedInvokerHandle>? displacedHandles = null;

        try
        {
            for (int i = 0; i < validated.Count; i++)
            {
                (FunctionRegistration reg, List<string> publicNames, HashSet<string> keys) = validated[i];
                IHostInvokerOwner retainedOwner = reg.InvokerOwner.Retain();
                prepared.Add((reg, retainedOwner, new RetainedInvokerHandle(retainedOwner), publicNames, keys));
            }

            var result = new List<FunctionDescriptor>(prepared.Count);
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                if (!replaceExisting)
                {
                    for (int i = 0; i < prepared.Count; i++)
                    {
                        (FunctionRegistration reg, _, _, _, HashSet<string> keys) = prepared[i];
                        IReadOnlySet<HostExpressionRoute> regRoutes = reg.AdmittedRoutes ?? DefaultRoutes;
                        foreach (string key in keys)
                        {
                            if (_byName.TryGetValue(key, out List<RegistryEntry>? existing))
                            {
                                foreach (RegistryEntry oldEntry in existing)
                                {
                                    if (RegistrationsConflict(oldEntry.Descriptor.MemberKind, oldEntry.Descriptor.AdmittedRoutes, reg.MemberKind, regRoutes))
                                    {
                                        throw new InvalidOperationException($"Host function name '{key}' is already registered.");
                                    }
                                }
                            }
                        }
                    }
                }
                else
                {
                    displacedHandles = [];
                    for (int i = 0; i < prepared.Count; i++)
                    {
                        (FunctionRegistration reg, _, _, _, HashSet<string> keys) = prepared[i];
                        IReadOnlySet<HostExpressionRoute> regRoutes = reg.AdmittedRoutes ?? DefaultRoutes;
                        foreach (string key in keys)
                        {
                            if (_byName.TryGetValue(key, out List<RegistryEntry>? existing))
                            {
                                foreach (RegistryEntry oldEntry in existing.ToArray())
                                {
                                    if (RegistrationsConflict(oldEntry.Descriptor.MemberKind, oldEntry.Descriptor.AdmittedRoutes, reg.MemberKind, regRoutes))
                                    {
                                        RemoveEntryLocked(oldEntry);
                                        displacedHandles.Add(oldEntry.Handle);
                                    }
                                }
                            }
                        }
                    }
                }

                for (int i = 0; i < prepared.Count; i++)
                {
                    (FunctionRegistration reg, IHostInvokerOwner retainedOwner, RetainedInvokerHandle handle, List<string> publicNames, HashSet<string> keys) = prepared[i];
                    if (!_providerIncarnations.TryGetValue(reg.ProviderIdentity, out long providerIncarnation))
                    {
                        providerIncarnation = Math.Max(1, reg.InvokerOwner.ProviderIncarnation);
                        _providerIncarnations[reg.ProviderIdentity] = providerIncarnation;
                    }

                    long identity = _nextFunctionIdentity++;
                    FunctionDescriptor descriptor = BuildDescriptor(reg, identity, providerIncarnation, publicNames, retainedOwner);
                    var entry = new RegistryEntry
                    {
                        Descriptor = descriptor,
                        Handle = handle,
                        AllLookupKeys = keys,
                    };
                    AddEntryLocked(entry);
                    result.Add(descriptor);
                }

                _bindingGeneration++;
                prepared.Clear(); // all handles transferred to registry
                return result;
            }
        }
        finally
        {
            // Release any displaced or uncommitted handles strictly outside _sync.
            foreach ((_, _, RetainedInvokerHandle uncommitted, _, _) in prepared)
            {
                uncommitted.Release();
            }
            if (displacedHandles is not null)
            {
                foreach (RetainedInvokerHandle displaced in displacedHandles)
                {
                    displaced.Release();
                }
            }
        }
    }

    /// <summary>
    /// Replace an existing registration under its names/aliases with a new <see cref="FunctionDescriptor"/>
    /// (assigns a new non-reused <see cref="FunctionDescriptor.FunctionIdentity"/> and bumps generations).
    /// </summary>
    public FunctionDescriptor Replace(FunctionRegistration registration) => Register(registration, replaceExisting: true);

    /// <summary>Unregister all entries currently bound to <paramref name="name"/>; active callers keep their retained handles.</summary>
    public bool Unregister(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        List<RetainedInvokerHandle>? removed = null;
        lock (_sync)
        {
            if (_disposed || !_byName.TryGetValue(name, out List<RegistryEntry>? list) || list.Count == 0)
            {
                return false;
            }
            removed = new List<RetainedInvokerHandle>(list.Count);
            foreach (RegistryEntry entry in list.ToArray())
            {
                RemoveEntryLocked(entry);
                removed.Add(entry.Handle);
            }
            _bindingGeneration++;
        }

        foreach (RetainedInvokerHandle handle in removed)
        {
            handle.Release();
        }
        return true;
    }

    /// <summary>Unregister a single descriptor by its unique <see cref="FunctionDescriptor.FunctionIdentity"/>.</summary>
    public bool UnregisterByIdentity(long functionIdentity)
    {
        RetainedInvokerHandle? removed = null;
        lock (_sync)
        {
            if (_disposed || !_byIdentity.TryGetValue(functionIdentity, out RegistryEntry? entry))
            {
                return false;
            }
            RemoveEntryLocked(entry);
            removed = entry.Handle;
            _bindingGeneration++;
        }

        removed.Release();
        return true;
    }

    /// <summary>
    /// Atomically reload all registrations belonging to <paramref name="providerIdentity"/>, advancing its
    /// <see cref="FunctionDescriptor.ProviderIncarnation"/> and assigning fresh non-reused identities.
    /// Existing active calls retain their prior descriptors and invoker owners; foreign Retain/Dispose run outside the lock.
    /// </summary>
    public IReadOnlyList<FunctionDescriptor> ReloadProvider(
        string providerIdentity,
        IReadOnlyList<FunctionRegistration> replacements)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerIdentity);
        ArgumentNullException.ThrowIfNull(replacements);

        // Retain all new invoker owners outside _sync first.
        var prepared = new List<(FunctionRegistration Reg, IHostInvokerOwner Owner, RetainedInvokerHandle Handle)>(replacements.Count);
        List<RetainedInvokerHandle> oldHandles = [];
        try
        {
            foreach (FunctionRegistration reg in replacements)
            {
                if (!string.Equals(reg.ProviderIdentity, providerIdentity, StringComparison.OrdinalIgnoreCase))
                {
                    throw new ArgumentException($"Replacement '{reg.CanonicalName}' belongs to provider '{reg.ProviderIdentity}', expected '{providerIdentity}'.", nameof(replacements));
                }
                IHostInvokerOwner retained = reg.InvokerOwner.Retain();
                prepared.Add((reg, retained, new RetainedInvokerHandle(retained)));
            }

            var result = new List<FunctionDescriptor>(prepared.Count);
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                // Validate all replacement lookup keys BEFORE mutating registry state or removing old entries.
                var preparedKeys = new List<(List<string> PublicNames, HashSet<string> Keys)>(prepared.Count);
                var batchEntriesByKey = new Dictionary<string, List<(HostMemberKind Kind, IReadOnlySet<HostExpressionRoute> Routes)>>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < prepared.Count; i++)
                {
                    FunctionRegistration reg = prepared[i].Reg;
                    (List<string> publicNames, HashSet<string> keys) = BuildLookupKeys(reg);
                    IReadOnlySet<HostExpressionRoute> regRoutes = reg.AdmittedRoutes ?? DefaultRoutes;
                    foreach (string key in keys)
                    {
                        if (!batchEntriesByKey.TryGetValue(key, out List<(HostMemberKind Kind, IReadOnlySet<HostExpressionRoute> Routes)>? seen))
                        {
                            seen = [];
                            batchEntriesByKey[key] = seen;
                        }
                        else
                        {
                            foreach ((HostMemberKind seenKind, IReadOnlySet<HostExpressionRoute> seenRoutes) in seen)
                            {
                                if (RegistrationsConflict(seenKind, seenRoutes, reg.MemberKind, regRoutes))
                                {
                                    throw new InvalidOperationException($"ReloadProvider conflict: duplicate name '{key}' within replacement batch for '{providerIdentity}'.");
                                }
                            }
                        }
                        seen.Add((reg.MemberKind, regRoutes));
                        if (_byName.TryGetValue(key, out List<RegistryEntry>? conflict))
                        {
                            foreach (RegistryEntry existing in conflict)
                            {
                                if (!string.Equals(existing.Descriptor.ProviderIdentity, providerIdentity, StringComparison.OrdinalIgnoreCase)
                                    && RegistrationsConflict(existing.Descriptor.MemberKind, existing.Descriptor.AdmittedRoutes, reg.MemberKind, regRoutes))
                                {
                                    throw new InvalidOperationException($"ReloadProvider conflict: name '{key}' is already registered by another provider.");
                                }
                            }
                        }
                    }
                    preparedKeys.Add((publicNames, keys));
                }

                long nextProviderInc = _providerIncarnations.TryGetValue(providerIdentity, out long prev) ? prev + 1 : 2;
                _providerIncarnations[providerIdentity] = nextProviderInc;

                // Remove old entries for this provider.
                foreach (RegistryEntry existing in _byIdentity.Values.Where(e => string.Equals(e.Descriptor.ProviderIdentity, providerIdentity, StringComparison.OrdinalIgnoreCase)).ToArray())
                {
                    RemoveEntryLocked(existing);
                    oldHandles.Add(existing.Handle);
                }

                // Install replacements (all conflict checks already passed).
                for (int i = 0; i < prepared.Count; i++)
                {
                    (FunctionRegistration reg, IHostInvokerOwner retained, RetainedInvokerHandle handle) = prepared[i];
                    (List<string> publicNames, HashSet<string> keys) = preparedKeys[i];

                    long identity = _nextFunctionIdentity++;
                    FunctionDescriptor descriptor = BuildDescriptor(reg, identity, nextProviderInc, publicNames, retained);
                    var entry = new RegistryEntry
                    {
                        Descriptor = descriptor,
                        Handle = handle,
                        AllLookupKeys = keys,
                    };
                    AddEntryLocked(entry);
                    result.Add(descriptor);
                }

                _bindingGeneration++;
                prepared.Clear(); // all handles transferred to registry
                return result;
            }
        }
        finally
        {
            foreach ((_, _, RetainedInvokerHandle uncommitted) in prepared)
            {
                uncommitted.Release();
            }
            foreach (RetainedInvokerHandle old in oldHandles)
            {
                old.Release();
            }
        }
    }

    /// <summary>
    /// Resolve <paramref name="name"/> for <paramref name="use"/> and <paramref name="route"/>, acquiring a local
    /// <see cref="HostInvokerLease"/> under the latch without calling any foreign <c>AddRef</c>.
    /// </summary>
    public HostResolutionResult Resolve(
        string name,
        ExpressionUse use,
        HostExpressionRoute route,
        out HostInvokerLease? lease,
        HostMemberKind expectedKind = HostMemberKind.Function)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        lease = null;

        lock (_sync)
        {
            if (_disposed)
            {
                return new HostResolutionResult(HostResolutionStatus.NotFound, null, RegistryIncarnation, _bindingGeneration, "Registry is disposed.");
            }

            if (!_byName.TryGetValue(name, out List<RegistryEntry>? candidates) || candidates.Count == 0)
            {
                // Check whether an unqualified entry exists when caller passed Module.Name or Module!Name,
                // to report InvalidQualification (r-access-host/generated-module call 33: CalcDbGen.CalcDbEcho(5) -> 2517).
                int sep = name.LastIndexOfAny(['.', '!']);
                if (sep > 0 && sep + 1 < name.Length)
                {
                    string bare = name[(sep + 1)..];
                    if (_byName.TryGetValue(bare, out List<RegistryEntry>? bareEntries) && bareEntries.Count > 0)
                    {
                        RegistryEntry? matchedBare = null;
                        for (int i = 0; i < bareEntries.Count; i++)
                        {
                            if (bareEntries[i].Descriptor.MemberKind == expectedKind
                                && bareEntries[i].Descriptor.AdmittedRoutes.Contains(route))
                            {
                                matchedBare = bareEntries[i];
                                break;
                            }
                        }
                        if (matchedBare is not null)
                        {
                            return new HostResolutionResult(
                                HostResolutionStatus.InvalidQualification,
                                matchedBare.Descriptor,
                                RegistryIncarnation,
                                _bindingGeneration,
                                $"Qualified reference '{name}' is not admitted under '{matchedBare.Descriptor.QualificationPolicy}'.");
                        }
                    }
                }

                return new HostResolutionResult(HostResolutionStatus.NotFound, null, RegistryIncarnation, _bindingGeneration);
            }

            // Filter by MemberKind and AdmittedRoutes BEFORE declaring Ambiguous so distinct Function vs PropertyGet
            // or route-disjoint registrations sharing a name resolve cleanly.
            RegistryEntry? chosen = null;
            int kindMatchCount = 0;
            RegistryEntry? firstKindMatch = null;
            int routeMatchCount = 0;
            for (int i = 0; i < candidates.Count; i++)
            {
                RegistryEntry cand = candidates[i];
                if (cand.Descriptor.MemberKind != expectedKind)
                {
                    continue;
                }
                kindMatchCount++;
                firstKindMatch ??= cand;
                if (cand.Descriptor.AdmittedRoutes.Contains(route))
                {
                    routeMatchCount++;
                    chosen = cand;
                }
            }

            if (kindMatchCount == 0)
            {
                RegistryEntry? routeAdmittedWrongKind = null;
                for (int i = 0; i < candidates.Count; i++)
                {
                    if (candidates[i].Descriptor.AdmittedRoutes.Contains(route))
                    {
                        routeAdmittedWrongKind = candidates[i];
                        break;
                    }
                }
                if (routeAdmittedWrongKind is null)
                {
                    FunctionDescriptor unroutedDesc = candidates[0].Descriptor;
                    return new HostResolutionResult(
                        HostResolutionStatus.UnsupportedRoute,
                        unroutedDesc,
                        RegistryIncarnation,
                        _bindingGeneration,
                        $"Function '{unroutedDesc.CanonicalName}' is not admitted on route '{route}'.");
                }
                FunctionDescriptor wrongKindDesc = routeAdmittedWrongKind.Descriptor;
                return new HostResolutionResult(
                    HostResolutionStatus.WrongMemberKind,
                    wrongKindDesc,
                    RegistryIncarnation,
                    _bindingGeneration,
                    $"Member '{name}' is {wrongKindDesc.MemberKind}, expected {expectedKind}.");
            }

            if (routeMatchCount > 1)
            {
                return new HostResolutionResult(
                    HostResolutionStatus.Ambiguous,
                    null,
                    RegistryIncarnation,
                    _bindingGeneration,
                    $"Function name '{name}' matches {routeMatchCount} providers for {expectedKind} on route '{route}'.");
            }

            if (routeMatchCount == 0)
            {
                FunctionDescriptor descOnly = firstKindMatch!.Descriptor;
                if (kindMatchCount == 1)
                {
                    if (!IsQualificationAdmitted(descOnly, name))
                    {
                        return new HostResolutionResult(
                            HostResolutionStatus.InvalidQualification,
                            descOnly,
                            RegistryIncarnation,
                            _bindingGeneration,
                            $"Qualification form '{name}' is not admitted by '{descOnly.QualificationPolicy}'.");
                    }
                    if (!descOnly.AdmittedUses.Contains(use))
                    {
                        return new HostResolutionResult(
                            HostResolutionStatus.UnsupportedUse,
                            descOnly,
                            RegistryIncarnation,
                            _bindingGeneration,
                            $"Function '{descOnly.CanonicalName}' is not admitted in use '{use}'.");
                    }
                }
                return new HostResolutionResult(
                    HostResolutionStatus.UnsupportedRoute,
                    descOnly,
                    RegistryIncarnation,
                    _bindingGeneration,
                    $"Function '{descOnly.CanonicalName}' is not admitted on route '{route}'.");
            }

            FunctionDescriptor desc = chosen!.Descriptor;

            if (!IsQualificationAdmitted(desc, name))
            {
                return new HostResolutionResult(
                    HostResolutionStatus.InvalidQualification,
                    desc,
                    RegistryIncarnation,
                    _bindingGeneration,
                    $"Qualification form '{name}' is not admitted by '{desc.QualificationPolicy}'.");
            }

            if (!desc.AdmittedUses.Contains(use))
            {
                return new HostResolutionResult(
                    HostResolutionStatus.UnsupportedUse,
                    desc,
                    RegistryIncarnation,
                    _bindingGeneration,
                    $"Function '{desc.CanonicalName}' is not admitted in use '{use}'.");
            }

            if (!chosen.Handle.TryAcquire())
            {
                return new HostResolutionResult(HostResolutionStatus.NotFound, null, RegistryIncarnation, _bindingGeneration);
            }

            lease = new HostInvokerLease(chosen.Handle);
            return new HostResolutionResult(HostResolutionStatus.Resolved, desc, RegistryIncarnation, _bindingGeneration);
        }
    }

    public bool IsDescriptorCurrent(
        FunctionDescriptor descriptor,
        long? pinnedRegistryIncarnation,
        out long currentRegistryIncarnation,
        out long currentBindingGeneration)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        lock (_sync)
        {
            currentRegistryIncarnation = RegistryIncarnation;
            currentBindingGeneration = _bindingGeneration;
            if (_disposed)
            {
                return false;
            }
            if (pinnedRegistryIncarnation is { } expected && expected != RegistryIncarnation)
            {
                return false;
            }
            return _byIdentity.TryGetValue(descriptor.FunctionIdentity, out RegistryEntry? entry)
                && ReferenceEquals(entry.Descriptor, descriptor)
                && entry.Descriptor.DefinitionGeneration == descriptor.DefinitionGeneration
                && entry.Descriptor.SignatureGeneration == descriptor.SignatureGeneration
                && entry.Descriptor.ProviderIncarnation == descriptor.ProviderIncarnation;
        }
    }

    public IReadOnlyList<FunctionDescriptor> GetRegisteredDescriptors()
    {
        lock (_sync)
        {
            return [.. _byIdentity.Values.Select(e => e.Descriptor)];
        }
    }

    public void Dispose()
    {
        List<RetainedInvokerHandle> handles;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            handles = [.. _byIdentity.Values.Select(e => e.Handle)];
            _byIdentity.Clear();
            _byName.Clear();
            _bindingGeneration++;
        }

        foreach (RetainedInvokerHandle h in handles)
        {
            h.Release();
        }
    }

    private void AddEntryLocked(RegistryEntry entry)
    {
        _byIdentity.Add(entry.Descriptor.FunctionIdentity, entry);
        foreach (string key in entry.AllLookupKeys)
        {
            if (!_byName.TryGetValue(key, out List<RegistryEntry>? list))
            {
                list = [];
                _byName[key] = list;
            }
            list.Add(entry);
        }
    }

    private void RemoveEntryLocked(RegistryEntry entry)
    {
        _byIdentity.Remove(entry.Descriptor.FunctionIdentity);
        foreach (string key in entry.AllLookupKeys)
        {
            if (_byName.TryGetValue(key, out List<RegistryEntry>? list))
            {
                list.Remove(entry);
                if (list.Count == 0)
                {
                    _byName.Remove(key);
                }
            }
        }
    }

    private static (List<string> PublicNames, HashSet<string> LookupKeys) BuildLookupKeys(FunctionRegistration reg)
    {
        var names = new List<string> { reg.CanonicalName };
        if (reg.Aliases is not null)
        {
            foreach (string alias in reg.Aliases)
            {
                if (!string.IsNullOrWhiteSpace(alias) && !names.Contains(alias, StringComparer.OrdinalIgnoreCase))
                {
                    names.Add(alias);
                }
            }
        }

        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in names)
        {
            if (reg.QualificationPolicy != NameQualificationPolicy.QualifiedOnly)
            {
                keys.Add(name);
            }
            if (reg.QualificationPolicy is NameQualificationPolicy.QualifiedOnly or NameQualificationPolicy.UnqualifiedOrModuleQualified
                && !string.IsNullOrWhiteSpace(reg.ModuleQualifier))
            {
                keys.Add($"{reg.ModuleQualifier}.{name}");
                keys.Add($"{reg.ModuleQualifier}!{name}");
            }
        }
        return (names, keys);
    }

    private static bool RegistrationsConflict(
        HostMemberKind existingKind,
        IReadOnlySet<HostExpressionRoute> existingRoutes,
        HostMemberKind candidateKind,
        IReadOnlySet<HostExpressionRoute> candidateRoutes)
    {
        if (existingKind != candidateKind)
        {
            return false;
        }
        foreach (HostExpressionRoute r in existingRoutes)
        {
            if (candidateRoutes.Contains(r))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsQualificationAdmitted(FunctionDescriptor desc, string invokedName)
    {
        bool isQualified = invokedName.Contains('.', StringComparison.Ordinal) || invokedName.Contains('!', StringComparison.Ordinal);
        return desc.QualificationPolicy switch
        {
            NameQualificationPolicy.UnqualifiedOnly => !isQualified,
            NameQualificationPolicy.QualifiedOnly => isQualified,
            NameQualificationPolicy.UnqualifiedOrModuleQualified => true,
            _ => false,
        };
    }

    private static FunctionDescriptor BuildDescriptor(
        FunctionRegistration reg,
        long functionIdentity,
        long providerIncarnation,
        List<string> publicNames,
        IHostInvokerOwner retainedOwner)
    {
        PortabilityDependency portability = reg.PortabilityRequirement ?? reg.SemanticFamily switch
        {
            FunctionSemanticFamily.AccessHost => PortabilityDependency.AccessHost(
                reg.ProviderIdentity,
                reg.PolicyCapabilityIdentity,
                PortabilityOrigin.HostCall(reg.CanonicalName)),
            FunctionSemanticFamily.OptInDnaHost => PortabilityDependency.OptInDnaHost(
                reg.ProviderIdentity,
                reg.PolicyCapabilityIdentity,
                PortabilityOrigin.HostCall(reg.CanonicalName)),
            _ => new PortabilityDependency(
                PortabilityKind.Portable,
                null,
                reg.PolicyCapabilityIdentity,
                PortabilityOrigin.HostCall(reg.CanonicalName)),
        };

        return new FunctionDescriptor
        {
            FunctionIdentity = functionIdentity,
            ProviderIdentity = reg.ProviderIdentity,
            ProviderIncarnation = providerIncarnation,
            DefinitionGeneration = reg.DefinitionGeneration,
            SignatureGeneration = reg.SignatureGeneration,
            SemanticFamily = reg.SemanticFamily,
            MemberKind = reg.MemberKind,
            CanonicalName = reg.CanonicalName,
            PublicNames = publicNames,
            QualificationPolicy = reg.QualificationPolicy,
            ModuleQualifier = reg.ModuleQualifier,
            AdmittedUses = reg.AdmittedUses ?? DefaultUses,
            AdmittedRoutes = reg.AdmittedRoutes ?? DefaultRoutes,
            ArgumentContracts = reg.ArgumentContracts,
            IsVariadic = reg.IsVariadic,
            ResultContract = reg.ResultContract,
            Effects = reg.Effects,
            PolicyCapabilityIdentity = reg.PolicyCapabilityIdentity,
            ResolverProvenance = reg.ResolverProvenance ?? new ResolverProvenance("HostRegistry", reg.ProviderIdentity, reg.ModuleQualifier),
            PortabilityRequirement = portability,
            ProviderApartmentContext = retainedOwner.ApartmentContext,
            InvokerOwner = retainedOwner,
            RetainedTypeMetadata = retainedOwner.TypeMetadata,
        };
    }
}

/// <summary>
/// Explicit opt-in host context attached to <see cref="ExpressionProgram.Bind(ExpressionSyntax, ExpressionSchema, ExpressionContext, ExpressionHostContext?, out ExpressionFailure?)"/>
/// and <see cref="ExpressionEvaluator.Evaluate(IExpressionRow)"/> (II-10 §§22–27).
/// When null, <see cref="ExpressionProgram"/> preserves 100% standalone scalar/SQL behavior.
/// </summary>
public sealed class ExpressionHostContext
{
    public ExpressionHostContext(
        HostExpressionRoute route,
        SandboxPolicyPublisher policyPublisher,
        HostFunctionRegistry? registry = null,
        DomainDatabaseBinding? databaseBinding = null,
        HostOperationScope? operationScope = null,
        bool allowImplicitSqlParameters = true,
        bool requireEntryPermitAtEvaluate = true,
        string bindingScopeIdentity = "default-scope",
        long bindingScopeGeneration = 1)
    {
        ArgumentNullException.ThrowIfNull(policyPublisher);
        ArgumentException.ThrowIfNullOrWhiteSpace(bindingScopeIdentity);
        Route = route;
        PolicyPublisher = policyPublisher;
        Registry = registry;
        DatabaseBinding = databaseBinding;
        OperationScope = operationScope;
        AllowImplicitSqlParameters = allowImplicitSqlParameters;
        RequireEntryPermitAtEvaluate = requireEntryPermitAtEvaluate;
        BindingScopeIdentity = bindingScopeIdentity;
        BindingScopeGeneration = bindingScopeGeneration;
    }

    public HostExpressionRoute Route { get; }

    public SandboxPolicyPublisher PolicyPublisher { get; }

    public HostFunctionRegistry? Registry { get; }

    public DomainDatabaseBinding? DatabaseBinding { get; }

    public HostOperationScope? OperationScope { get; }

    /// <summary>
    /// Whether unresolved non-call names in <see cref="ExpressionSchema.Resolve"/> become implicit SQL parameters.
    /// False in <see cref="HostExpressionRoute.AccessApplicationEval"/>; host-qualified names like <c>Forms!…</c>
    /// never become silent SQL parameters in host-bound mode.
    /// </summary>
    public bool AllowImplicitSqlParameters { get; }

    public bool RequireEntryPermitAtEvaluate { get; }

    public string BindingScopeIdentity { get; }

    public long BindingScopeGeneration { get; }

    public static ExpressionHostContext StandaloneDefault(
        SandboxMode mode = SandboxMode.Mode2,
        DomainDatabaseBinding? databaseBinding = null) =>
        new(
            HostExpressionRoute.StandaloneDao,
            new SandboxPolicyPublisher(SandboxPolicy.CreateStandaloneDefault(mode)),
            registry: null,
            databaseBinding: databaseBinding,
            allowImplicitSqlParameters: true);

    public static ExpressionHostContext AccessApplicationEval(
        HostFunctionRegistry registry,
        SandboxPolicyPublisher? policyPublisher = null,
        DomainDatabaseBinding? databaseBinding = null,
        HostOperationScope? operationScope = null) =>
        new(
            HostExpressionRoute.AccessApplicationEval,
            policyPublisher ?? new SandboxPolicyPublisher(SandboxPolicy.CreateAccessHostDefault()),
            registry: registry,
            databaseBinding: databaseBinding,
            operationScope: operationScope,
            allowImplicitSqlParameters: false);

    public static ExpressionHostContext AccessHostedDao(
        HostFunctionRegistry registry,
        SandboxPolicyPublisher? policyPublisher = null,
        DomainDatabaseBinding? databaseBinding = null,
        HostOperationScope? operationScope = null) =>
        new(
            HostExpressionRoute.AccessHostedDao,
            policyPublisher ?? new SandboxPolicyPublisher(SandboxPolicy.CreateAccessHostDefault()),
            registry: registry,
            databaseBinding: databaseBinding,
            operationScope: operationScope,
            allowImplicitSqlParameters: true);

    public static ExpressionHostContext OptInDnaHost(
        HostFunctionRegistry registry,
        SandboxPolicyPublisher policyPublisher,
        DomainDatabaseBinding? databaseBinding = null,
        HostOperationScope? operationScope = null) =>
        new(
            HostExpressionRoute.OptInDnaHost,
            policyPublisher,
            registry: registry,
            databaseBinding: databaseBinding,
            operationScope: operationScope,
            allowImplicitSqlParameters: true);
}
