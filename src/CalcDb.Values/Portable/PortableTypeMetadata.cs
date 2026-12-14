using CalcDb.Foundation;

namespace CalcDb.Values.Portable;

/// <summary>COM/Automation invocation kind flags (<c>INVOKEKIND</c>, II-13 §11, T-INT-43).</summary>
[Flags]
public enum PortableInvokeKind
{
    Method = 1,
    PropertyGet = 2,
    PropertyPut = 4,
    PropertyPutRef = 8,
}

/// <summary>COM/Automation parameter flags (<c>PARAMFLAG_*</c>, II-13 §11).</summary>
[Flags]
public enum PortableParameterAttributes
{
    None = 0,
    In = 1,
    Out = 2,
    RetVal = 8,
    Optional = 16,
    HasDefault = 32,
}

/// <summary>Type description kind (<c>TYPEKIND</c>, II-13 §11 F-146).</summary>
public enum PortableTypeKind
{
    Interface,
    Dispatch,
    Coclass,
    Enum,
}

/// <summary>Immutable descriptor for one parameter in a <see cref="PortableMemberDescriptor"/>.</summary>
public sealed record PortableParameterDescriptor
{
    public required string Name { get; init; }
    public required int Ordinal { get; init; }
    public required VarType DeclaredType { get; init; }
    public PortableParameterAttributes Flags { get; init; } = PortableParameterAttributes.In;
    public bool IsByRef { get; init; }
    public bool IsOptional => (Flags & PortableParameterAttributes.Optional) != 0;
    public bool HasDefault => (Flags & PortableParameterAttributes.HasDefault) != 0 && DefaultValueFactory is not null;

    /// <summary>
    /// Optional factory producing a freshly owned default <see cref="OwnedVariant"/> when this optional parameter
    /// is omitted (never returns a shared mutable cell).
    /// </summary>
    public Func<OwnedVariant>? DefaultValueFactory { get; init; }
}

/// <summary>
/// Immutable descriptor for one member in a captured portable type graph (W-02/portable-services, FND-TYPE,
/// II-13 §11 F-146, T-INT-03/33/34/42/43).
/// </summary>
public sealed record PortableMemberDescriptor
{
    public required int DispId { get; init; }
    public required string Name { get; init; }
    public required PortableInvokeKind InvokeKind { get; init; }
    public required VarType ReturnType { get; init; }
    public IReadOnlyList<PortableParameterDescriptor> Parameters { get; init; } = [];

    /// <summary>
    /// Genuine vtable slot for early-bound typed calls, or <c>null</c> for dispatch-only members
    /// (T-INT-03: dispatch-only members never acquire invented vtable slots).
    /// </summary>
    public int? VtableSlot { get; init; }

    public bool SupportsNamedArguments { get; init; } = true;

    public bool IsDefaultMember => DispId == PortableHResults.DISPID_VALUE;

    /// <summary>
    /// Indexed property: <c>PropertyGet</c> with at least one index parameter, or <c>PropertyPut</c>/<c>PropertyPutRef</c>
    /// with at least one index parameter plus the final value parameter.
    /// </summary>
    public bool IsIndexedProperty => InvokeKind switch
    {
        PortableInvokeKind.PropertyGet => Parameters.Count > 0,
        PortableInvokeKind.PropertyPut or PortableInvokeKind.PropertyPutRef => Parameters.Count > 1,
        _ => false,
    };

    /// <summary>Minimum number of arguments required for this invocation.</summary>
    public int RequiredParameterCount
    {
        get
        {
            int count = 0;
            foreach (PortableParameterDescriptor p in Parameters)
            {
                if (!p.IsOptional)
                {
                    count++;
                }
            }
            return count;
        }
    }

    public int MaxParameterCount => Parameters.Count;
}

/// <summary>Immutable type node in a <see cref="PortableTypeLibrary"/> (II-13 §11 F-146).</summary>
public sealed record PortableTypeDescriptor
{
    public required Guid TypeId { get; init; }
    public required string Name { get; init; }
    public required PortableTypeKind Kind { get; init; }
    public Guid? BaseTypeId { get; init; }
    public Guid? DefaultInterfaceId { get; init; }
    public Guid? SourceInterfaceId { get; init; }
    public IReadOnlyList<PortableMemberDescriptor> Members { get; init; } = [];
    public IReadOnlyDictionary<string, int>? EnumConstants { get; init; }
}

/// <summary>
/// Borrowed descriptor lease matching <c>GetTypeAttr</c>/<c>ReleaseTypeAttr</c> and <c>GetFuncDesc</c>/<c>ReleaseFuncDesc</c>
/// ownership tracking (II-13 §11 F-146, T-INT-42). Retains the owning metadata lease count until disposed.
/// </summary>
public sealed class PortableDescriptorLease<T> : IDisposable
{
    private readonly Action _onRelease;
    private int _released;

    internal PortableDescriptorLease(T descriptor, Action onRelease)
    {
        Descriptor = descriptor;
        _onRelease = onRelease;
    }

    public T Descriptor { get; }

    public bool IsReleased => Volatile.Read(ref _released) != 0;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            _onRelease();
        }
    }
}

/// <summary>
/// Portable <c>ITypeInfo</c> projection over an immutable <see cref="PortableTypeDescriptor"/> inside a
/// <see cref="PortableTypeLibrary"/> (W-02/portable-services; FND-TYPE, II-13 §11 F-146, T-INT-33/34/42).
/// </summary>
public sealed class PortableTypeInfo
{
    private readonly PortableTypeLibrary _library;
    private readonly PortableTypeDescriptor _descriptor;
    private readonly int _libraryIndex;
    private int _activeLeases;

    internal PortableTypeInfo(PortableTypeLibrary library, PortableTypeDescriptor descriptor, int libraryIndex)
    {
        _library = library;
        _descriptor = descriptor;
        _libraryIndex = libraryIndex;
    }

    public Guid TypeId => _descriptor.TypeId;
    public string Name => _descriptor.Name;
    public PortableTypeKind Kind => _descriptor.Kind;
    public TargetDeclaration TargetDeclaration => _library.TargetDeclaration;
    public PortableServiceProvenance Provenance => _library.Provenance;
    public int MemberCount => _descriptor.Members.Count;
    public int ActiveLeaseCount => Volatile.Read(ref _activeLeases);

    /// <summary>Acquires a tracked lease over this type's <see cref="PortableTypeDescriptor"/> (<c>GetTypeAttr</c>).</summary>
    public PortableDescriptorLease<PortableTypeDescriptor> AcquireTypeAttrLease()
    {
        Interlocked.Increment(ref _activeLeases);
        _library.IncrementLease();
        return new PortableDescriptorLease<PortableTypeDescriptor>(_descriptor, ReleaseLease);
    }

    /// <summary>Acquires a tracked lease over member descriptor <paramref name="index"/> (<c>GetFuncDesc</c>).</summary>
    public PortableServiceResult<PortableDescriptorLease<PortableMemberDescriptor>> AcquireFuncDescLease(int index)
    {
        if (index < 0 || index >= _descriptor.Members.Count)
        {
            return PortableServiceResult.Fail<PortableDescriptorLease<PortableMemberDescriptor>>(
                PortableHResults.TYPE_E_ELEMENTNOTFOUND,
                "TypeInfo.FuncDescIndexOutOfRange",
                $"Member index {index} is out of range for type '{_descriptor.Name}' (Count={_descriptor.Members.Count}).");
        }

        Interlocked.Increment(ref _activeLeases);
        _library.IncrementLease();
        return PortableServiceResult.Ok<PortableDescriptorLease<PortableMemberDescriptor>>(
            new PortableDescriptorLease<PortableMemberDescriptor>(_descriptor.Members[index], ReleaseLease));
    }

    /// <summary>Returns the owning <see cref="PortableTypeLibrary"/> and zero-based type index (<c>GetContainingTypeLib</c>).</summary>
    public (PortableTypeLibrary Library, int Index) GetContainingTypeLib() => (_library, _libraryIndex);

    /// <summary>Resolves a referenced type description in the owning type library (<c>GetRefTypeInfo</c>).</summary>
    public PortableServiceResult<PortableTypeInfo> GetRefTypeInfo(Guid refTypeId)
    {
        if (_library.TryGetTypeInfo(refTypeId, out PortableTypeInfo? info) && info is not null)
        {
            return PortableServiceResult.Ok<PortableTypeInfo>(info);
        }

        return PortableServiceResult.Fail<PortableTypeInfo>(
            PortableHResults.TYPE_E_ELEMENTNOTFOUND,
            "TypeInfo.RefTypeNotFound",
            $"Referenced type '{refTypeId:D}' was not found in portable type library '{_library.Name}'.");
    }

    /// <summary>
    /// Returns freshly allocated member and parameter names for <paramref name="dispId"/> (<c>ITypeInfo::GetNames</c>,
    /// II-13 §11): for <c>PropertyPut</c>/<c>PropertyPutRef</c>, the trailing assignment-value parameter is omitted per COM rules.
    /// </summary>
    public PortableServiceResult<IReadOnlyList<string>> GetNames(int dispId)
    {
        PortableMemberDescriptor? member = FindFirstMemberByDispId(dispId);
        if (member is null)
        {
            return PortableServiceResult.Fail<IReadOnlyList<string>>(
                PortableHResults.TYPE_E_ELEMENTNOTFOUND,
                "TypeInfo.DispIdNotFound",
                $"DISPID {dispId} was not found on type '{_descriptor.Name}'.");
        }

        List<string> names = [member.Name];
        int namedParamCount = member.Parameters.Count;
        if ((member.InvokeKind & (PortableInvokeKind.PropertyPut | PortableInvokeKind.PropertyPutRef)) != 0 && namedParamCount > 0)
        {
            // II-13 §11 (fnd-getnames): the rhs assignment value parameter is unnamed for PropertyPut/PropertyPutRef.
            namedParamCount--;
        }

        for (int i = 0; i < namedParamCount; i++)
        {
            names.Add(member.Parameters[i].Name);
        }

        return PortableServiceResult.Ok<IReadOnlyList<string>>(names);
    }

    /// <summary>
    /// Case-insensitive <c>IDispatch::GetIDsOfNames</c> resolution (II-13 §11 <c>fnd-getids</c>): resolves member name
    /// (including inherited base interfaces) and optional parameter names using <see cref="StringComparer.OrdinalIgnoreCase"/>
    /// (never a database collation). Unresolved entries receive <see cref="PortableHResults.DISPID_UNKNOWN"/> and
    /// return <see cref="PortableHResults.DISP_E_UNKNOWNNAME"/>.
    /// </summary>
    public PortableServiceResult<int[]> GetIDsOfNames(IReadOnlyList<string> names, uint lcid = 0x0409)
    {
        _ = lcid; // Interface name binding is locale-independent ASCII/ordinal case-insensitive (II-13 §11).
        if (names is null || names.Count == 0 || string.IsNullOrWhiteSpace(names[0]))
        {
            return PortableServiceResult.Fail<int[]>(
                PortableHResults.E_INVALIDARG,
                "TypeInfo.EmptyNameList",
                "GetIDsOfNames requires at least one non-empty member name.");
        }

        int[] dispIds = new int[names.Count];
        Array.Fill(dispIds, PortableHResults.DISPID_UNKNOWN);

        List<PortableMemberDescriptor> matchingMembers = FindMembersByName(names[0]);
        if (matchingMembers.Count == 0)
        {
            return new PortableServiceResult<int[]>(
                PortableHResults.DISP_E_UNKNOWNNAME,
                dispIds,
                new PortableServiceFailure(
                    PortableHResults.DISP_E_UNKNOWNNAME,
                    "TypeInfo.UnknownMemberName",
                    $"Member '{names[0]}' was not found on type '{_descriptor.Name}'."));
        }

        dispIds[0] = matchingMembers[0].DispId;
        if (names.Count == 1)
        {
            return PortableServiceResult.Ok<int[]>(dispIds);
        }

        bool anyUnknown = false;
        string? firstUnknownParam = null;
        for (int i = 1; i < names.Count; i++)
        {
            string paramName = names[i];
            int foundParamId = PortableHResults.DISPID_UNKNOWN;
            foreach (PortableMemberDescriptor m in matchingMembers)
            {
                if (m.DispId != dispIds[0])
                {
                    continue;
                }

                int limit = m.Parameters.Count;
                if ((m.InvokeKind & (PortableInvokeKind.PropertyPut | PortableInvokeKind.PropertyPutRef)) != 0 && limit > 0)
                {
                    limit--;
                }

                for (int p = 0; p < limit; p++)
                {
                    if (string.Equals(m.Parameters[p].Name, paramName, StringComparison.OrdinalIgnoreCase))
                    {
                        foundParamId = m.Parameters[p].Ordinal;
                        break;
                    }
                }

                if (foundParamId != PortableHResults.DISPID_UNKNOWN)
                {
                    break;
                }
            }

            dispIds[i] = foundParamId;
            if (foundParamId == PortableHResults.DISPID_UNKNOWN)
            {
                anyUnknown = true;
                firstUnknownParam ??= paramName;
            }
        }

        if (anyUnknown)
        {
            return new PortableServiceResult<int[]>(
                PortableHResults.DISP_E_UNKNOWNNAME,
                dispIds,
                new PortableServiceFailure(
                    PortableHResults.DISP_E_UNKNOWNNAME,
                    "TypeInfo.UnknownParameterName",
                    $"Parameter '{firstUnknownParam}' was not found on member '{_descriptor.Name}.{names[0]}'."));
        }

        return PortableServiceResult.Ok<int[]>(dispIds);
    }

    /// <summary>
    /// Resolves a member by <paramref name="dispId"/> (including <see cref="PortableHResults.DISPID_VALUE"/> default member),
    /// validating <paramref name="invokeKind"/> and argument arity (<c>DISP_E_MEMBERNOTFOUND</c> vs <c>DISP_E_BADPARAMCOUNT</c>).
    /// </summary>
    public PortableServiceResult<PortableMemberDescriptor> ResolveMember(
        int dispId,
        PortableInvokeKind invokeKind,
        int argumentCount)
    {
        if (argumentCount < 0)
        {
            return PortableServiceResult.Fail<PortableMemberDescriptor>(
                PortableHResults.E_INVALIDARG,
                "TypeInfo.NegativeArgumentCount",
                $"Argument count {argumentCount} cannot be negative.");
        }

        List<PortableMemberDescriptor> candidates = FindMembersByDispId(dispId);
        if (candidates.Count == 0)
        {
            return PortableServiceResult.Fail<PortableMemberDescriptor>(
                PortableHResults.DISP_E_MEMBERNOTFOUND,
                "TypeInfo.MemberNotFound",
                $"DISPID {dispId} was not found on type '{_descriptor.Name}'.");
        }

        PortableMemberDescriptor? firstKindMatch = null;
        foreach (PortableMemberDescriptor candidate in candidates)
        {
            if ((candidate.InvokeKind & invokeKind) != 0)
            {
                firstKindMatch ??= candidate;
                if (argumentCount >= candidate.RequiredParameterCount && argumentCount <= candidate.MaxParameterCount)
                {
                    return PortableServiceResult.Ok<PortableMemberDescriptor>(candidate);
                }
            }
        }

        if (firstKindMatch is null)
        {
            return PortableServiceResult.Fail<PortableMemberDescriptor>(
                PortableHResults.DISP_E_MEMBERNOTFOUND,
                "TypeInfo.InvokeKindMismatch",
                $"Member '{candidates[0].Name}' (DISPID {dispId}) on '{_descriptor.Name}' does not support InvokeKind '{invokeKind}'.");
        }

        return PortableServiceResult.Fail<PortableMemberDescriptor>(
            PortableHResults.DISP_E_BADPARAMCOUNT,
            "TypeInfo.BadParamCount",
            $"Member '{_descriptor.Name}.{firstKindMatch.Name}' expects {firstKindMatch.RequiredParameterCount}..{firstKindMatch.MaxParameterCount} argument(s), got {argumentCount}.");
    }

    /// <summary>Resolves the default member (<see cref="PortableHResults.DISPID_VALUE"/>) for <paramref name="invokeKind"/>.</summary>
    public PortableServiceResult<PortableMemberDescriptor> ResolveDefaultMember(
        PortableInvokeKind invokeKind,
        int argumentCount) =>
        ResolveMember(PortableHResults.DISPID_VALUE, invokeKind, argumentCount);

    private PortableMemberDescriptor? FindFirstMemberByDispId(int dispId)
    {
        List<PortableMemberDescriptor> all = FindMembersByDispId(dispId);
        return all.Count > 0 ? all[0] : null;
    }

    private List<PortableMemberDescriptor> FindMembersByDispId(int dispId)
    {
        List<PortableMemberDescriptor> matches = [];
        HashSet<Guid> visited = [];
        PortableTypeInfo? cursor = this;
        while (cursor is not null && visited.Add(cursor.TypeId))
        {
            foreach (PortableMemberDescriptor m in cursor._descriptor.Members)
            {
                if (m.DispId == dispId)
                {
                    matches.Add(m);
                }
            }

            if (cursor._descriptor.BaseTypeId is { } baseId &&
                _library.TryGetTypeInfo(baseId, out PortableTypeInfo? baseInfo))
            {
                cursor = baseInfo;
            }
            else if (cursor._descriptor.Kind == PortableTypeKind.Coclass &&
                     cursor._descriptor.DefaultInterfaceId is { } defId &&
                     _library.TryGetTypeInfo(defId, out PortableTypeInfo? defInfo))
            {
                cursor = defInfo;
            }
            else
            {
                cursor = null;
            }
        }

        return matches;
    }

    private List<PortableMemberDescriptor> FindMembersByName(string name)
    {
        List<PortableMemberDescriptor> matches = [];
        HashSet<Guid> visited = [];
        PortableTypeInfo? cursor = this;
        while (cursor is not null && visited.Add(cursor.TypeId))
        {
            foreach (PortableMemberDescriptor m in cursor._descriptor.Members)
            {
                if (string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    matches.Add(m);
                }
            }

            if (cursor._descriptor.BaseTypeId is { } baseId &&
                _library.TryGetTypeInfo(baseId, out PortableTypeInfo? baseInfo))
            {
                cursor = baseInfo;
            }
            else if (cursor._descriptor.Kind == PortableTypeKind.Coclass &&
                     cursor._descriptor.DefaultInterfaceId is { } defId &&
                     _library.TryGetTypeInfo(defId, out PortableTypeInfo? defInfo))
            {
                cursor = defInfo;
            }
            else
            {
                cursor = null;
            }
        }

        return matches;
    }

    private void ReleaseLease()
    {
        Interlocked.Decrement(ref _activeLeases);
        _library.DecrementLease();
    }
}

/// <summary>
/// Immutable portable <c>ITypeLib</c> container validating target ABI compatibility via
/// <see cref="TargetDeclarationValidator"/> (W-02/portable-services; FND-TYPE, II-13 §11 F-146, T-INT-33/34/42).
/// </summary>
public sealed class PortableTypeLibrary
{
    private readonly Dictionary<Guid, PortableTypeInfo> _byId;
    private readonly Dictionary<string, PortableTypeInfo> _byName;
    private readonly PortableTypeInfo[] _indexed;
    private int _totalActiveLeases;

    private PortableTypeLibrary(
        Guid libraryId,
        string name,
        TargetDeclaration targetDeclaration,
        PortableServiceProvenance provenance,
        IReadOnlyList<PortableTypeDescriptor> types)
    {
        LibraryId = libraryId;
        Name = name;
        TargetDeclaration = targetDeclaration;
        Provenance = provenance;
        _byId = new Dictionary<Guid, PortableTypeInfo>(types.Count);
        _byName = new Dictionary<string, PortableTypeInfo>(types.Count, StringComparer.OrdinalIgnoreCase);
        _indexed = new PortableTypeInfo[types.Count];

        for (int i = 0; i < types.Count; i++)
        {
            PortableTypeInfo info = new(this, types[i], i);
            _indexed[i] = info;
            _byId.Add(types[i].TypeId, info);
            _byName.Add(types[i].Name, info);
        }
    }

    public Guid LibraryId { get; }
    public string Name { get; }
    public TargetDeclaration TargetDeclaration { get; }
    public PortableServiceProvenance Provenance { get; }
    public int TypeCount => _indexed.Length;
    public int TotalActiveLeases => Volatile.Read(ref _totalActiveLeases);

    /// <summary>
    /// Creates an immutable <see cref="PortableTypeLibrary"/> after validating <paramref name="actualTarget"/>
    /// against <paramref name="expectedTarget"/> via <see cref="TargetDeclarationValidator"/> and rejecting duplicate
    /// type IDs/names or broken graph edges.
    /// </summary>
    public static PortableServiceResult<PortableTypeLibrary> Create(
        Guid libraryId,
        string name,
        TargetDeclaration expectedTarget,
        TargetDeclaration actualTarget,
        IReadOnlyList<PortableTypeDescriptor> types)
    {
        ArgumentNullException.ThrowIfNull(expectedTarget);
        ArgumentNullException.ThrowIfNull(actualTarget);
        ArgumentNullException.ThrowIfNull(types);

        if (libraryId == Guid.Empty || string.IsNullOrWhiteSpace(name))
        {
            return PortableServiceResult.Fail<PortableTypeLibrary>(
                PortableHResults.E_INVALIDARG,
                "TypeLib.InvalidIdentity",
                "Portable type library requires a non-empty LibraryId and Name.");
        }

        TargetCompatibilityResult abi = TargetDeclarationValidator.ValidateCompatibility(expectedTarget, actualTarget);
        if (!abi.IsCompatible)
        {
            return PortableServiceResult.Fail<PortableTypeLibrary>(
                PortableHResults.E_INVALIDARG,
                "TypeLib.TargetAbiMismatch",
                $"Target declaration mismatch in portable type library '{name}': {abi.Mismatches[0].Field} ({abi.Mismatches[0].Reason}).");
        }

        HashSet<Guid> ids = [];
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        foreach (PortableTypeDescriptor t in types)
        {
            if (t.TypeId == Guid.Empty || string.IsNullOrWhiteSpace(t.Name))
            {
                return PortableServiceResult.Fail<PortableTypeLibrary>(
                    PortableHResults.E_INVALIDARG,
                    "TypeLib.InvalidTypeDescriptor",
                    "Every type descriptor requires a non-empty TypeId and Name.");
            }

            if (!ids.Add(t.TypeId))
            {
                return PortableServiceResult.Fail<PortableTypeLibrary>(
                    PortableHResults.E_INVALIDARG,
                    "TypeLib.DuplicateTypeId",
                    $"Duplicate TypeId '{t.TypeId:D}' in portable type library '{name}'.");
            }

            if (!names.Add(t.Name))
            {
                return PortableServiceResult.Fail<PortableTypeLibrary>(
                    PortableHResults.E_INVALIDARG,
                    "TypeLib.DuplicateTypeName",
                    $"Duplicate type name '{t.Name}' in portable type library '{name}'.");
            }
        }

        foreach (PortableTypeDescriptor t in types)
        {
            if (t.BaseTypeId is { } b && !ids.Contains(b))
            {
                return PortableServiceResult.Fail<PortableTypeLibrary>(
                    PortableHResults.TYPE_E_ELEMENTNOTFOUND,
                    "TypeLib.UnresolvedBaseType",
                    $"Type '{t.Name}' references missing base type '{b:D}'.");
            }

            if (t.DefaultInterfaceId is { } d && !ids.Contains(d))
            {
                return PortableServiceResult.Fail<PortableTypeLibrary>(
                    PortableHResults.TYPE_E_ELEMENTNOTFOUND,
                    "TypeLib.UnresolvedDefaultInterface",
                    $"Coclass '{t.Name}' references missing default interface '{d:D}'.");
            }

            if (t.SourceInterfaceId is { } s && !ids.Contains(s))
            {
                return PortableServiceResult.Fail<PortableTypeLibrary>(
                    PortableHResults.TYPE_E_ELEMENTNOTFOUND,
                    "TypeLib.UnresolvedSourceInterface",
                    $"Coclass '{t.Name}' references missing source interface '{s:D}'.");
            }
        }

        PortableTypeLibrary lib = new(
            libraryId,
            name,
            actualTarget,
            PortableServiceProvenance.ConstructedModel(actualTarget),
            types);
        return PortableServiceResult.Ok<PortableTypeLibrary>(lib);
    }

    public bool TryGetTypeInfo(Guid typeId, out PortableTypeInfo? info) => _byId.TryGetValue(typeId, out info);

    public bool TryGetTypeInfoByName(string name, out PortableTypeInfo? info)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            info = null;
            return false;
        }
        return _byName.TryGetValue(name, out info);
    }

    public PortableServiceResult<PortableTypeInfo> GetTypeInfo(int index)
    {
        if (index < 0 || index >= _indexed.Length)
        {
            return PortableServiceResult.Fail<PortableTypeInfo>(
                PortableHResults.TYPE_E_ELEMENTNOTFOUND,
                "TypeLib.TypeIndexOutOfRange",
                $"Type index {index} is out of range for portable type library '{Name}' (TypeCount={_indexed.Length}).");
        }
        return PortableServiceResult.Ok<PortableTypeInfo>(_indexed[index]);
    }

    internal void IncrementLease() => Interlocked.Increment(ref _totalActiveLeases);
    internal void DecrementLease() => Interlocked.Decrement(ref _totalActiveLeases);
}
