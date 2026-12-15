using CalcDb.Foundation;
using CalcDb.Values.Portable;

namespace CalcDb.Isam.Portable;

/// <summary>
/// Domain-tagged 32-bit aligned <c>wasm32-ilp32</c> object handle (<c>WASM-ABI</c>, <c>II-14 §1</c>, <c>F-158</c>,
/// <c>T-PLAT-01/02</c>). Carries exact domain/generation provenance so equal numeric handles in different memory or
/// call domains are always refused before dereferencing.
/// </summary>
public readonly record struct PortableObjectHandle(
    uint Address,
    ulong HandleGeneration,
    ProgramGenerationId ProgramGeneration,
    MemoryDomainId MemoryDomain,
    CallDomainId CallDomain,
    Guid InterfaceId)
{
    /// <summary>Minimum non-null 8-byte aligned linear-memory handle address (reserves low 64 KiB guard page).</summary>
    public const uint MinAddress = 0x0001_0000;

    /// <summary>Maximum 8-byte aligned 32-bit wasm32 address (<c>0xFFFF_FFF8</c>).</summary>
    public const uint MaxAddress = 0xFFFF_FFF8;

    /// <summary>Required pointer/handle alignment in bytes for object slots (<c>TargetDeclarations.Wasm32Ilp32.Variant.Alignment</c>).</summary>
    public const uint HandleAlignment = 8;

    public bool IsNull => Address == 0;

    public bool IsAddressWellFormed =>
        Address >= MinAddress &&
        Address <= MaxAddress &&
        (Address & (HandleAlignment - 1)) == 0;

    /// <summary>
    /// Validates a raw 64-bit address candidate against wasm32 ILP32 32-bit bounds and alignment before narrowing.
    /// </summary>
    public static PortableServiceResult<uint> ValidateRawWasm32Address(ulong rawAddress, uint requiredAlignment = HandleAlignment)
    {
        if (rawAddress == 0)
        {
            return PortableServiceResult.Fail<uint>(
                PortableHResults.E_POINTER,
                "WasmAbi.NullHandlePointer",
                "WASM-ABI handle/pointer address cannot be null (0x00000000).");
        }

        if (rawAddress > uint.MaxValue)
        {
            return PortableServiceResult.Fail<uint>(
                PortableHResults.E_INVALIDARG,
                "WasmAbi.AddressExceeds32BitBounds",
                $"WASM-ABI pointer 0x{rawAddress:X} exceeds wasm32-ilp32 32-bit linear-memory bounds (max 0xFFFFFFFF).");
        }

        uint addr32 = (uint)rawAddress;
        if (requiredAlignment > 1 && (addr32 % requiredAlignment) != 0)
        {
            return PortableServiceResult.Fail<uint>(
                PortableHResults.E_INVALIDARG,
                "WasmAbi.MisalignedPointer",
                $"WASM-ABI pointer 0x{addr32:X8} does not satisfy {requiredAlignment}-byte alignment.");
        }

        if (addr32 < MinAddress)
        {
            return PortableServiceResult.Fail<uint>(
                PortableHResults.E_INVALIDARG,
                "WasmAbi.AddressInGuardPage",
                $"WASM-ABI handle address 0x{addr32:X8} lies inside the reserved low guard page (< 0x{MinAddress:X8}).");
        }

        if (addr32 > MaxAddress)
        {
            return PortableServiceResult.Fail<uint>(
                PortableHResults.E_INVALIDARG,
                "WasmAbi.AddressAboveMaxHandle",
                $"WASM-ABI handle address 0x{addr32:X8} exceeds maximum aligned handle address 0x{MaxAddress:X8}.");
        }

        return PortableServiceResult.Ok<uint>(addr32);
    }
}

/// <summary>
/// Domain-scoped 32-bit handle table enforcing <c>WASM-ABI</c> handle bounds, alignment, <see cref="DomainPointerGuard"/>
/// domain/generation checks, and deterministic non-aliasing revocation (<c>II-14 §1</c>, <c>T-PLAT-01/02</c>).
/// </summary>
public sealed class PortableWasmAbiHandleTable
{
    private readonly Lock _gate = new();
    private readonly DomainParticipantContext _runtimeDomain;
    private readonly TargetDeclaration _runtimeTarget;
    private readonly Dictionary<uint, HandleEntry> _byAddress = [];
    private readonly Dictionary<IPortableObject, PortableObjectHandle> _byObject = new(ReferenceEqualityComparer.Instance);
    private uint _nextAddress = PortableObjectHandle.MinAddress;
    private ulong _nextHandleGeneration = 1;
    private bool _exhausted;

    public PortableWasmAbiHandleTable(DomainParticipantContext runtimeDomain, TargetDeclaration runtimeTarget)
    {
        ArgumentNullException.ThrowIfNull(runtimeDomain);
        ArgumentNullException.ThrowIfNull(runtimeTarget);
        _runtimeDomain = runtimeDomain;
        _runtimeTarget = runtimeTarget;
    }

    public DomainParticipantContext RuntimeDomain => _runtimeDomain;
    public TargetDeclaration RuntimeTarget => _runtimeTarget;

    public int LiveHandleCount
    {
        get
        {
            lock (_gate)
            {
                return _byAddress.Count;
            }
        }
    }

    /// <summary>Registers a live <see cref="IPortableObject"/> and returns its unique 8-byte aligned 32-bit handle.</summary>
    public PortableServiceResult<PortableObjectHandle> Register(IPortableObject instance, Guid primaryInterfaceId)
    {
        ArgumentNullException.ThrowIfNull(instance);
        if (primaryInterfaceId == Guid.Empty)
        {
            return PortableServiceResult.Fail<PortableObjectHandle>(
                PortableHResults.E_INVALIDARG,
                "WasmAbi.EmptyInterfaceId",
                "Primary interface IID cannot be Guid.Empty.");
        }

        lock (_gate)
        {
            if (_byObject.TryGetValue(instance, out PortableObjectHandle existing))
            {
                return PortableServiceResult.Ok<PortableObjectHandle>(existing);
            }

            if (_exhausted)
            {
                return PortableServiceResult.Fail<PortableObjectHandle>(
                    PortableHResults.E_OUTOFMEMORY,
                    "WasmAbi.HandleSpaceExhausted",
                    "32-bit wasm32 handle address space exhausted without silent wraparound.");
            }

            uint address = _nextAddress;
            if (address >= PortableObjectHandle.MaxAddress - PortableObjectHandle.HandleAlignment)
            {
                _exhausted = true;
            }
            else
            {
                _nextAddress += PortableObjectHandle.HandleAlignment;
            }

            PortableObjectHandle handle = new(
                address,
                _nextHandleGeneration++,
                _runtimeDomain.ProgramGeneration,
                _runtimeDomain.MemoryDomain,
                _runtimeDomain.CallDomain,
                primaryInterfaceId);

            _byAddress.Add(address, new HandleEntry(handle, instance));
            _byObject.Add(instance, handle);
            return PortableServiceResult.Ok<PortableObjectHandle>(handle);
        }
    }

    /// <summary>Revokes the handle for <paramref name="instance"/> so subsequent dereferences fail deterministically.</summary>
    public bool Revoke(IPortableObject instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        lock (_gate)
        {
            if (!_byObject.Remove(instance, out PortableObjectHandle handle))
            {
                return false;
            }
            _byAddress.Remove(handle.Address);
            return true;
        }
    }

    /// <summary>Revokes all live handles during runtime shutdown so no stale handle survives runtime disposal.</summary>
    public int RevokeAll()
    {
        lock (_gate)
        {
            int count = _byAddress.Count;
            _byAddress.Clear();
            _byObject.Clear();
            return count;
        }
    }

    /// <summary>
    /// Validates caller domain compatibility via <see cref="DomainPointerGuard.ValidateDirectPointerTransfer"/>,
    /// checks 32-bit bounds and alignment, and resolves the live typed object (never dereferences cross-domain handles).
    /// </summary>
    public PortableServiceResult<T> Resolve<T>(
        PortableObjectHandle handle,
        DomainParticipantContext callerDomain,
        TargetDeclaration? callerTarget = null,
        Guid? requiredInterfaceId = null)
        where T : class, IPortableObject
    {
        ArgumentNullException.ThrowIfNull(callerDomain);

        PortableServiceResult<uint> addrCheck = PortableObjectHandle.ValidateRawWasm32Address(handle.Address);
        if (!addrCheck.Succeeded)
        {
            return PortableServiceResult.Fail<T>(addrCheck.Failure!);
        }

        // Verify caller -> runtime domain identity first via DomainPointerGuard (II-14 §1, T-PLAT-02).
        DomainTransferResult callerCheck = DomainPointerGuard.ValidateDirectPointerTransfer(
            callerDomain,
            _runtimeDomain,
            handle.Address,
            typeof(T).Name,
            callerTarget ?? _runtimeTarget,
            _runtimeTarget);
        if (!callerCheck.IsAdmitted)
        {
            return PortableServiceResult.Fail<T>(
                PortableHResults.E_INVALIDARG,
                callerCheck.Refusal!.Code,
                callerCheck.Refusal.Message,
                domainRefusal: callerCheck.Refusal);
        }

        // Also validate the handle's own captured domain identity (rejects forged/cross-domain handle structs).
        DomainParticipantContext handleDomain = new(
            handle.ProgramGeneration,
            handle.MemoryDomain,
            handle.CallDomain,
            callerDomain.Allocators,
            callerDomain.RuntimeOwner);
        DomainTransferResult handleDomainCheck = DomainPointerGuard.ValidateDirectPointerTransfer(
            handleDomain,
            _runtimeDomain,
            handle.Address,
            typeof(T).Name,
            callerTarget ?? _runtimeTarget,
            _runtimeTarget);
        if (!handleDomainCheck.IsAdmitted)
        {
            return PortableServiceResult.Fail<T>(
                PortableHResults.E_INVALIDARG,
                handleDomainCheck.Refusal!.Code,
                handleDomainCheck.Refusal.Message,
                domainRefusal: handleDomainCheck.Refusal);
        }

        return ResolveAddressLocked<T>(handle.Address, expectedGeneration: handle.HandleGeneration, requiredInterfaceId);
    }

    /// <summary>
    /// Resolves a raw 32-bit handle address (for example, returned from <c>IDispatch::Invoke</c> or
    /// <c>IEnumVARIANT::Next</c>) after enforcing <see cref="DomainPointerGuard.ValidateDirectPointerTransfer"/>.
    /// </summary>
    public PortableServiceResult<T> ResolveRawAddress<T>(
        ulong rawAddress,
        DomainParticipantContext callerDomain,
        TargetDeclaration? callerTarget = null,
        Guid? requiredInterfaceId = null)
        where T : class, IPortableObject
    {
        ArgumentNullException.ThrowIfNull(callerDomain);

        PortableServiceResult<uint> addrCheck = PortableObjectHandle.ValidateRawWasm32Address(rawAddress);
        if (!addrCheck.Succeeded)
        {
            return PortableServiceResult.Fail<T>(addrCheck.Failure!);
        }

        DomainTransferResult callerCheck = DomainPointerGuard.ValidateDirectPointerTransfer(
            callerDomain,
            _runtimeDomain,
            addrCheck.Value,
            typeof(T).Name,
            callerTarget ?? _runtimeTarget,
            _runtimeTarget);
        if (!callerCheck.IsAdmitted)
        {
            return PortableServiceResult.Fail<T>(
                PortableHResults.E_INVALIDARG,
                callerCheck.Refusal!.Code,
                callerCheck.Refusal.Message,
                domainRefusal: callerCheck.Refusal);
        }

        return ResolveAddressLocked<T>(addrCheck.Value, expectedGeneration: null, requiredInterfaceId);
    }

    /// <summary>Peeks the primary interface IID of a live handle address for pre-dispatch vtable slot validation without dereferencing the object.</summary>
    public bool TryPeekInterfaceId(uint address, out Guid primaryInterfaceId)
    {
        lock (_gate)
        {
            if (_byAddress.TryGetValue(address, out HandleEntry? entry))
            {
                primaryInterfaceId = entry.Handle.InterfaceId;
                return true;
            }
        }
        primaryInterfaceId = Guid.Empty;
        return false;
    }

    /// <summary>
    /// Validates an early-bound indirect call slot (such as vtable slot <c>19</c> from <c>II-14 §1</c>) via
    /// <see cref="DomainPointerGuard.ValidateIndirectCallSlot"/> before invoking a typed member.
    /// </summary>
    public PortableServiceResult<bool> ValidateVtableCallSlot(
        DomainParticipantContext callerDomain,
        int slotIndex,
        string expectedSignature,
        string actualSignature)
    {
        ArgumentNullException.ThrowIfNull(callerDomain);

        DomainTransferResult slotCheck = DomainPointerGuard.ValidateIndirectCallSlot(
            callerDomain,
            _runtimeDomain,
            slotIndex,
            expectedSignature,
            actualSignature);
        if (!slotCheck.IsAdmitted)
        {
            return PortableServiceResult.Fail<bool>(
                PortableHResults.E_INVALIDARG,
                slotCheck.Refusal!.Code,
                slotCheck.Refusal.Message,
                domainRefusal: slotCheck.Refusal);
        }

        return PortableServiceResult.Ok<bool>(true);
    }

    private PortableServiceResult<T> ResolveAddressLocked<T>(
        uint address,
        ulong? expectedGeneration,
        Guid? requiredInterfaceId)
        where T : class, IPortableObject
    {
        HandleEntry? entry;
        lock (_gate)
        {
            if (!_byAddress.TryGetValue(address, out entry))
            {
                return PortableServiceResult.Fail<T>(
                    PortableHResults.E_INVALIDARG,
                    "WasmAbi.UnknownOrRevokedHandle",
                    $"Handle 0x{address:X8} is not live in memory domain '{_runtimeDomain.MemoryDomain.Value}'.");
            }
        }

        if (expectedGeneration is { } gen && entry.Handle.HandleGeneration != gen)
        {
            return PortableServiceResult.Fail<T>(
                PortableHResults.E_INVALIDARG,
                "WasmAbi.HandleGenerationMismatch",
                $"Handle 0x{address:X8} generation {gen} does not match live handle generation {entry.Handle.HandleGeneration}.");
        }

        if (requiredInterfaceId is { } iid && !entry.Instance.SupportsInterface(iid))
        {
            return PortableServiceResult.Fail<T>(
                PortableHResults.E_NOINTERFACE,
                "WasmAbi.InterfaceNotSupported",
                $"Object at handle 0x{address:X8} does not support interface '{iid:D}'.");
        }

        if (entry.Instance is not T typed)
        {
            return PortableServiceResult.Fail<T>(
                PortableHResults.E_NOINTERFACE,
                "WasmAbi.HandleTypeMismatch",
                $"Object at handle 0x{address:X8} is '{entry.Instance.GetType().Name}', not '{typeof(T).Name}'.");
        }

        return PortableServiceResult.Ok<T>(typed);
    }

    private sealed record HandleEntry(PortableObjectHandle Handle, IPortableObject Instance);
}
