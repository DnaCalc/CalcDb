using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using CalcDb.Foundation;

namespace CalcDb.Values.Portable;

/// <summary>
/// WebAssembly ILP32 (<c>wasm32-ilp32</c>) <c>VT_RECORD</c> payload pair: two 4-byte pointers (<c>pvRecord</c> at
/// offset 0 and <c>pRecInfo</c> at offset 4, sitting at offsets 8 and 12 inside <see cref="Wasm32Variant"/>;
/// <c>W-02/wasm-variant-abi</c>, <c>H-06</c>, <c>II-02 §2</c>, <c>II-14 §1</c>).
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 8)]
public struct Wasm32Record
{
    [FieldOffset(0)] public uint PvRecord;
    [FieldOffset(4)] public uint PRecInfo;
}

/// <summary>
/// WebAssembly ILP32 (<c>wasm32-ilp32</c>) 16-byte COM <c>DECIMAL</c> overlay matching
/// <see cref="TargetDeclarations.Wasm32Ilp32"/> (<c>Size = 16</c>, <c>Scale</c> @2, <c>Sign</c> @3, <c>Hi32</c> @4,
/// <c>Lo32</c> @8, <c>Mid32</c> @12, overlapping <c>Lo64</c> @8; <c>W-02/wasm-variant-abi</c>, <c>H-06</c>, <c>II-02 §2</c>).
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 16)]
public struct Wasm32Decimal
{
    [FieldOffset(0)] public ushort ReservedVt;
    [FieldOffset(2)] public byte Scale;
    [FieldOffset(3)] public byte Sign;
    [FieldOffset(4)] public uint Hi32;
    [FieldOffset(8)] public uint Lo32;
    [FieldOffset(12)] public uint Mid32;
    [FieldOffset(8)] public ulong Lo64;

    public readonly bool IsValid =>
        Scale <= TargetDeclarations.Wasm32Ilp32.Decimal.MaxScale &&
        (Sign == 0 || Sign == TargetDeclarations.Wasm32Ilp32.Decimal.NegativeSign);

    public readonly DecimalValue ToDecimalValue() =>
        new(Scale, Sign == TargetDeclarations.Wasm32Ilp32.Decimal.NegativeSign, Hi32, Lo64);

    public static Wasm32Decimal FromDecimalValue(DecimalValue value) => new()
    {
        ReservedVt = (ushort)VarType.Decimal,
        Scale = value.Scale,
        Sign = value.Negative ? TargetDeclarations.Wasm32Ilp32.Decimal.NegativeSign : (byte)0,
        Hi32 = value.High32,
        Lo64 = value.Low64,
    };
}

/// <summary>
/// True 16-byte WebAssembly ILP32 (<c>wasm32-ilp32</c>) Automation <c>VARIANT</c> layout
/// (<c>W-02/wasm-variant-abi</c>, <c>H-06</c>, <see cref="TargetDeclarations.Wasm32Ilp32"/>, <c>II-02 §2</c>,
/// <c>II-13 §6 F-142</c>, <c>II-14 §1</c>):
/// 8-byte header (<c>Vt</c> @0, <c>Reserved1..3</c> @2/4/6), 8-byte scalar/pointer/record union @8 (4-byte pointers,
/// 8-byte <see cref="Wasm32Record"/> @8..15), and full 16-byte <see cref="Wasm32Decimal"/> overlay starting @0.
/// <see cref="NativeVariant"/> (24-byte x64/LP64) remains unchanged for Windows x64 and Linux LP64.
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 16)]
public struct Wasm32Variant
{
    [FieldOffset(0)] public ushort Vt;
    [FieldOffset(2)] public ushort Reserved1;
    [FieldOffset(4)] public ushort Reserved2;
    [FieldOffset(6)] public ushort Reserved3;

    [FieldOffset(8)] public sbyte Int8;
    [FieldOffset(8)] public byte UInt8;
    [FieldOffset(8)] public short Int16;
    [FieldOffset(8)] public ushort UInt16;
    [FieldOffset(8)] public int Int32;
    [FieldOffset(8)] public uint UInt32;
    [FieldOffset(8)] public long Int64;
    [FieldOffset(8)] public ulong UInt64;
    [FieldOffset(8)] public float Single;
    [FieldOffset(8)] public double Double;
    [FieldOffset(8)] public long Currency;
    [FieldOffset(8)] public double Date;
    [FieldOffset(8)] public short Bool;
    [FieldOffset(8)] public int ErrorCode;
    [FieldOffset(8)] public uint Pointer32;
    [FieldOffset(8)] public Wasm32Record Record;

    [FieldOffset(0)] public Wasm32Decimal Decimal;

    public readonly VarType Type => (VarType)Vt;
}

/// <summary>
/// WebAssembly ILP32 <c>SAFEARRAYBOUND</c> (8 bytes: <c>cElements</c> @0, <c>lLbound</c> @4;
/// <see cref="TargetDeclarations.Wasm32Ilp32"/>).
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 8)]
public struct Wasm32SafeArrayBound
{
    [FieldOffset(0)] public uint Count;
    [FieldOffset(4)] public int Lower;

    public Wasm32SafeArrayBound(uint count, int lower)
    {
        Count = count;
        Lower = lower;
    }
}

/// <summary>
/// WebAssembly ILP32 <c>SAFEARRAY</c> fixed header (16 bytes: <c>cDims</c> @0, <c>fFeatures</c> @2,
/// <c>cbElements</c> @4, <c>cLocks</c> @8, 4-byte <c>pvData</c> @12; followed by <c>cDims</c>
/// <see cref="Wasm32SafeArrayBound"/> entries starting at offset 16 in reverse API dimension order).
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 16)]
public struct Wasm32SafeArrayHeader
{
    [FieldOffset(0)] public ushort Dims;
    [FieldOffset(2)] public ushort Features;
    [FieldOffset(4)] public uint ElementSize;
    [FieldOffset(8)] public uint Locks;
    [FieldOffset(12)] public uint DataPointer32;
}

/// <summary>
/// WebAssembly ILP32 <c>SAFEARRAY</c> descriptor with 1 inline <c>SAFEARRAYBOUND</c>
/// (<c>sizeof(SAFEARRAY) == 24</c> on ILP32: 16-byte header with <c>pvData</c> @12 + 8-byte <c>rgsabound[0]</c> @16;
/// matches <see cref="TargetDeclarations.Wasm32Ilp32"/> <c>SafeArray</c>).
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 24)]
public struct Wasm32SafeArray
{
    [FieldOffset(0)] public ushort Dims;
    [FieldOffset(2)] public ushort Features;
    [FieldOffset(4)] public uint ElementSize;
    [FieldOffset(8)] public uint Locks;
    [FieldOffset(12)] public uint DataPointer32;
    [FieldOffset(16)] public Wasm32SafeArrayBound FirstBound;
}

/// <summary>
/// Translates host-width Automation pointers (<c>BSTR</c>, <c>SAFEARRAY*</c>, <c>IDispatch*</c>, <c>IUnknown*</c>,
/// <c>VT_BYREF</c>, <c>VT_RECORD</c>) into 32-bit WebAssembly linear-memory addresses/handles and tracks deterministic
/// release (<c>W-02/wasm-variant-abi</c>, <c>H-06</c>).
/// </summary>
public interface IWasm32PointerTable
{
    /// <summary>Maps a host pointer to a 32-bit wasm32 address/handle; zero always maps to <c>0u</c>.</summary>
    bool TryMapToWasm32(nint hostPointer, VarType pointerKind, out uint wasm32Pointer, out int hresult);

    /// <summary>Resolves a 32-bit wasm32 address/handle back to its host pointer; <c>0u</c> always resolves to <c>0</c>.</summary>
    bool TryResolveFromWasm32(uint wasm32Pointer, VarType pointerKind, out nint hostPointer, out int hresult);

    /// <summary>Releases a previously mapped 32-bit wasm32 address/handle (idempotent for <c>0u</c>).</summary>
    bool TryReleaseWasm32(uint wasm32Pointer, VarType pointerKind, out int hresult);
}

/// <summary>
/// Deterministic 32-bit linear-memory pointer arena implementing <see cref="IWasm32PointerTable"/> with ownership
/// tracking and leak-free cleanup for <c>BSTR</c>, <c>SAFEARRAY</c>, <c>VT_BYREF</c>, COM interface, and
/// <c>VT_RECORD</c> handles (<c>W-02/wasm-variant-abi</c>, <c>H-06</c>).
/// </summary>
public sealed class Wasm32LinearPointerArena : IWasm32PointerTable, IDisposable
{
    private sealed record Entry(nint HostPointer, VarType PointerKind, Action<nint>? ReleaseAction);

    private readonly Lock _gate = new();
    private readonly Dictionary<uint, Entry> _entries = [];
    private readonly uint _stride;
    private readonly uint _maxAddress;
    private readonly Func<VarType, nint, Action<nint>?>? _defaultOwnershipFactory;
    private ulong _nextAddress;
    private int _releasedCount;
    private bool _disposed;

    /// <summary>
    /// Creates a linear-memory handle arena issuing 8-byte-aligned 32-bit addresses in
    /// <c>[baseAddress, maxAddress]</c>.
    /// </summary>
    /// <param name="baseAddress">First non-zero 32-bit address issued (must be non-zero).</param>
    /// <param name="stride">Byte stride between issued addresses (default 8).</param>
    /// <param name="maxAddress">Upper inclusive 32-bit bound (default <see cref="uint.MaxValue"/>).</param>
    /// <param name="defaultOwnershipFactory">
    /// Optional callback invoked when <see cref="TryMapToWasm32"/> registers a non-zero host pointer; return a cleanup
    /// delegate if the arena takes ownership of freeing that host resource on release/dispose, or <c>null</c> for
    /// borrowed pointers.
    /// </param>
    public Wasm32LinearPointerArena(
        uint baseAddress = 0x0001_0000u,
        uint stride = 8u,
        uint maxAddress = uint.MaxValue,
        Func<VarType, nint, Action<nint>?>? defaultOwnershipFactory = null)
    {
        if (baseAddress == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(baseAddress), "Base linear-memory address must be non-zero.");
        }
        if (stride == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(stride), "Address stride must be positive.");
        }
        if (maxAddress < baseAddress)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAddress), "Max address cannot be smaller than base address.");
        }

        _nextAddress = baseAddress;
        _stride = stride;
        _maxAddress = maxAddress;
        _defaultOwnershipFactory = defaultOwnershipFactory;
    }

    public int LiveHandleCount
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    public int ReleasedHandleCount => Volatile.Read(ref _releasedCount);

    public bool IsDisposed
    {
        get
        {
            lock (_gate)
            {
                return _disposed;
            }
        }
    }

    /// <summary>
    /// Registers a host pointer with an explicit ownership-release callback (for example <c>SysFreeString</c> or
    /// <c>SafeArrayDestroy</c>) and returns its 32-bit linear-memory handle.
    /// </summary>
    public bool TryRegister(
        nint hostPointer,
        VarType pointerKind,
        Action<nint>? releaseAction,
        out uint wasm32Pointer,
        out int hresult)
    {
        wasm32Pointer = 0;
        if (hostPointer == 0)
        {
            hresult = PortableHResults.S_OK;
            return true;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                hresult = PortableHResults.E_UNEXPECTED;
                return false;
            }

            if (_nextAddress > _maxAddress)
            {
                hresult = PortableHResults.E_OUTOFMEMORY;
                return false;
            }

            uint allocated = (uint)_nextAddress;
            _nextAddress += _stride;
            _entries.Add(allocated, new Entry(hostPointer, pointerKind, releaseAction));
            wasm32Pointer = allocated;
            hresult = PortableHResults.S_OK;
            return true;
        }
    }

    public bool TryMapToWasm32(nint hostPointer, VarType pointerKind, out uint wasm32Pointer, out int hresult)
    {
        wasm32Pointer = 0;
        if (hostPointer == 0)
        {
            hresult = PortableHResults.S_OK;
            return true;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                hresult = PortableHResults.E_UNEXPECTED;
                return false;
            }

            if (_nextAddress > _maxAddress)
            {
                hresult = PortableHResults.E_OUTOFMEMORY;
                return false;
            }

            Action<nint>? releaseAction = _defaultOwnershipFactory?.Invoke(pointerKind, hostPointer);
            uint allocated = (uint)_nextAddress;
            _nextAddress += _stride;
            _entries.Add(allocated, new Entry(hostPointer, pointerKind, releaseAction));
            wasm32Pointer = allocated;
            hresult = PortableHResults.S_OK;
            return true;
        }
    }

    public bool TryResolveFromWasm32(uint wasm32Pointer, VarType pointerKind, out nint hostPointer, out int hresult)
    {
        hostPointer = 0;
        if (wasm32Pointer == 0)
        {
            hresult = PortableHResults.S_OK;
            return true;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                hresult = PortableHResults.E_UNEXPECTED;
                return false;
            }

            if (!_entries.TryGetValue(wasm32Pointer, out Entry? entry))
            {
                hresult = PortableHResults.E_INVALIDARG;
                return false;
            }

            if (entry.PointerKind != pointerKind)
            {
                hresult = PortableHResults.DISP_E_TYPEMISMATCH;
                return false;
            }

            hostPointer = entry.HostPointer;
            hresult = PortableHResults.S_OK;
            return true;
        }
    }

    public bool TryReleaseWasm32(uint wasm32Pointer, VarType pointerKind, out int hresult)
    {
        if (wasm32Pointer == 0)
        {
            hresult = PortableHResults.S_OK;
            return true;
        }

        Entry? removed;
        lock (_gate)
        {
            if (!_entries.TryGetValue(wasm32Pointer, out Entry? existing))
            {
                hresult = PortableHResults.E_INVALIDARG;
                return false;
            }

            if (existing.PointerKind != pointerKind)
            {
                hresult = PortableHResults.DISP_E_TYPEMISMATCH;
                return false;
            }

            _entries.Remove(wasm32Pointer);
            removed = existing;
        }

        InvokeRelease(removed);
        hresult = PortableHResults.S_OK;
        return true;
    }

    /// <summary>
    /// Releases any 32-bit handle(s) carried by <paramref name="variant"/> and resets its tag to <see cref="VarType.Empty"/>.
    /// On partial failure of a two-pointer record arm, whichever pointer was released is zeroed so it cannot be double-released.
    /// </summary>
    public bool TryReleaseVariant(ref Wasm32Variant variant, out int hresult)
    {
        VarType vt = variant.Type;
        if (Wasm32Abi.CarriesRecordPair(vt))
        {
            int hr1 = PortableHResults.S_OK;
            int hr2 = PortableHResults.S_OK;
            bool ok1 = variant.Record.PvRecord == 0 || TryReleaseWasm32(variant.Record.PvRecord, VarType.Record, out hr1);
            if (ok1)
            {
                variant.Record.PvRecord = 0;
            }
            bool ok2 = variant.Record.PRecInfo == 0 || TryReleaseWasm32(variant.Record.PRecInfo, VarType.Unknown, out hr2);
            if (ok2)
            {
                variant.Record.PRecInfo = 0;
            }
            if (!ok1 || !ok2)
            {
                hresult = !ok1 ? hr1 : hr2;
                return false;
            }
            variant = default;
            hresult = PortableHResults.S_OK;
            return true;
        }

        if (Wasm32Abi.CarriesSinglePointer(vt))
        {
            if (variant.Pointer32 != 0 && !TryReleaseWasm32(variant.Pointer32, vt, out hresult))
            {
                return false;
            }
            variant = default;
            hresult = PortableHResults.S_OK;
            return true;
        }

        variant = default;
        hresult = PortableHResults.S_OK;
        return true;
    }

    public void Dispose()
    {
        List<Entry> toRelease;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            toRelease = [.. _entries.Values];
            _entries.Clear();
        }

        // Release in reverse allocation order so nested structures tear down cleanly.
        for (int i = toRelease.Count - 1; i >= 0; i--)
        {
            InvokeRelease(toRelease[i]);
        }
    }

    private void InvokeRelease(Entry entry)
    {
        Interlocked.Increment(ref _releasedCount);
        entry.ReleaseAction?.Invoke(entry.HostPointer);
    }
}

/// <summary>
/// True 16-byte WebAssembly ILP32 (<c>wasm32-ilp32</c>) Automation ABI layout validator, element-size table, and
/// bidirectional lossless <see cref="NativeVariant"/> / <see cref="Wasm32Variant"/> / <see cref="Wasm32SafeArray"/>
/// marshaling layer (<c>W-02/wasm-variant-abi</c>, <c>H-06</c>, <c>II-02 §2</c>, <c>II-13 §6 F-142</c>, <c>II-14 §1</c>).
/// </summary>
public static unsafe class Wasm32Abi
{
    public const int PointerSize = 4;
    public const int VariantSize = 16;
    public const int VariantAlignment = 8;
    public const int VariantArrayStride = 16;
    public const int SafeArrayHeaderSize = 16;
    public const int SafeArrayInlineSize = 24;
    public const int SafeArrayBoundSize = 8;

    /// <summary>
    /// Constructs a live <see cref="TargetDeclaration"/> directly from <c>Unsafe.SizeOf</c> and
    /// <c>Marshal.OffsetOf</c> on <see cref="Wasm32Variant"/>, <see cref="Wasm32Decimal"/>, <see cref="Wasm32Record"/>,
    /// <see cref="Wasm32SafeArray"/>, and <see cref="Wasm32SafeArrayBound"/> so
    /// <see cref="TargetDeclarations.Wasm32Ilp32"/> is backed by verified CLR struct layouts rather than disconnected
    /// constants.
    /// </summary>
    public static TargetDeclaration DescribeLiveLayout()
    {
        int recordBase = (int)Marshal.OffsetOf<Wasm32Variant>(nameof(Wasm32Variant.Record));
        return TargetDeclarations.Wasm32Ilp32 with
        {
            PointerSize = sizeof(uint),
            Variant = new VariantLayout(
                Size: Unsafe.SizeOf<Wasm32Variant>(),
                Alignment: VariantAlignment,
                ArrayStride: Unsafe.SizeOf<Wasm32Variant>(),
                TagOffset: (int)Marshal.OffsetOf<Wasm32Variant>(nameof(Wasm32Variant.Vt)),
                TagSize: sizeof(ushort),
                ReservedWordOffsets:
                [
                    (int)Marshal.OffsetOf<Wasm32Variant>(nameof(Wasm32Variant.Reserved1)),
                    (int)Marshal.OffsetOf<Wasm32Variant>(nameof(Wasm32Variant.Reserved2)),
                    (int)Marshal.OffsetOf<Wasm32Variant>(nameof(Wasm32Variant.Reserved3)),
                ],
                PayloadOffset: (int)Marshal.OffsetOf<Wasm32Variant>(nameof(Wasm32Variant.Int64)),
                RecordPointer0Offset: recordBase + (int)Marshal.OffsetOf<Wasm32Record>(nameof(Wasm32Record.PvRecord)),
                RecordPointer1Offset: recordBase + (int)Marshal.OffsetOf<Wasm32Record>(nameof(Wasm32Record.PRecInfo))),
            Decimal = new DecimalLayout(
                Size: Unsafe.SizeOf<Wasm32Decimal>(),
                ScaleOffset: (int)Marshal.OffsetOf<Wasm32Decimal>(nameof(Wasm32Decimal.Scale)),
                SignOffset: (int)Marshal.OffsetOf<Wasm32Decimal>(nameof(Wasm32Decimal.Sign)),
                High32Offset: (int)Marshal.OffsetOf<Wasm32Decimal>(nameof(Wasm32Decimal.Hi32)),
                Low64Offset: (int)Marshal.OffsetOf<Wasm32Decimal>(nameof(Wasm32Decimal.Lo64)),
                NegativeSign: TargetDeclarations.Wasm32Ilp32.Decimal.NegativeSign,
                MaxScale: TargetDeclarations.Wasm32Ilp32.Decimal.MaxScale),
            SafeArray = new SafeArrayLayout(
                DimensionCountOffset: (int)Marshal.OffsetOf<Wasm32SafeArray>(nameof(Wasm32SafeArray.Dims)),
                FeaturesOffset: (int)Marshal.OffsetOf<Wasm32SafeArray>(nameof(Wasm32SafeArray.Features)),
                ElementSizeOffset: (int)Marshal.OffsetOf<Wasm32SafeArray>(nameof(Wasm32SafeArray.ElementSize)),
                LockCountOffset: (int)Marshal.OffsetOf<Wasm32SafeArray>(nameof(Wasm32SafeArray.Locks)),
                DataOffset: (int)Marshal.OffsetOf<Wasm32SafeArray>(nameof(Wasm32SafeArray.DataPointer32)),
                BoundsOffset: (int)Marshal.OffsetOf<Wasm32SafeArray>(nameof(Wasm32SafeArray.FirstBound)),
                BoundSize: Unsafe.SizeOf<Wasm32SafeArrayBound>(),
                BoundCountOffset: (int)Marshal.OffsetOf<Wasm32SafeArrayBound>(nameof(Wasm32SafeArrayBound.Count)),
                BoundLowerOffset: (int)Marshal.OffsetOf<Wasm32SafeArrayBound>(nameof(Wasm32SafeArrayBound.Lower)),
                BoundsInReverseOfApiOrder: true,
                VariantElementSize: GetSafeArrayElementSize(VarType.Variant)),
        };
    }

    /// <summary>
    /// Validates that <paramref name="target"/> matches the live <c>Wasm32Ilp32</c> struct layout
    /// (<see cref="DescribeLiveLayout"/>).
    /// </summary>
    public static TargetCompatibilityResult VerifyTargetDeclaration(TargetDeclaration target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return TargetDeclarationValidator.ValidateCompatibility(DescribeLiveLayout(), target);
    }

    /// <summary>
    /// Returns the exact <c>wasm32-ilp32</c> <c>SAFEARRAY</c> element byte stride for <paramref name="vt"/>,
    /// or <c>0</c> for types that are not valid fixed-stride <c>SAFEARRAY</c> element types.
    /// </summary>
    public static int GetSafeArrayElementSize(VarType vt) => vt switch
    {
        VarType.I1 or VarType.UI1 => 1,
        VarType.I2 or VarType.UI2 or VarType.Bool => 2,
        VarType.I4 or VarType.UI4 or VarType.R4 or VarType.Error or VarType.Int or VarType.UInt => 4,
        VarType.Bstr or VarType.Dispatch or VarType.Unknown => 4,
        VarType.I8 or VarType.UI8 or VarType.R8 or VarType.Currency or VarType.Date => 8,
        VarType.Variant => 16,
        VarType.Decimal => 16,
        _ => 0,
    };

    /// <summary>
    /// Returns the total byte size of an ILP32 <c>SAFEARRAY</c> descriptor for <paramref name="dims"/> dimensions
    /// (<c>16 + 8 * dims</c>; 24 bytes for 1-D), or <c>0</c> if <paramref name="dims"/> is out of range.
    /// </summary>
    public static int GetSafeArrayDescriptorByteSize(int dims) =>
        dims is < 1 or > ushort.MaxValue ? 0 : SafeArrayHeaderSize + (dims * SafeArrayBoundSize);

    internal static bool CarriesSinglePointer(VarType vt) =>
        !CarriesRecordPair(vt) &&
        ((vt & VarType.ByRef) != 0 ||
         (vt & VarType.Array) != 0 ||
         vt is VarType.Bstr or VarType.Dispatch or VarType.Unknown);

    internal static bool IsValidVariantTypeTag(VarType vt)
    {
        if (vt == VarType.Record)
        {
            return true;
        }
        bool isByRef = (vt & VarType.ByRef) != 0;
        bool isArray = (vt & VarType.Array) != 0;
        VarType disallowedFlags = vt & ~(VarType.TypeMask | VarType.ByRef | VarType.Array);
        if (disallowedFlags != 0)
        {
            return false;
        }

        VarType baseVt = vt & VarType.TypeMask;
        if (isArray)
        {
            // VT_ARRAY | <element> admits all valid SAFEARRAY element types plus VT_RECORD (pointer-carried).
            return GetSafeArrayElementSize(baseVt) > 0 || baseVt == VarType.Record;
        }

        if (isByRef)
        {
            // VT_BYREF | VT_VARIANT, VT_BYREF | VT_RECORD, or VT_BYREF | <scalar/pointer>.
            return GetSafeArrayElementSize(baseVt) > 0 || baseVt == VarType.Record;
        }

        return baseVt is
            VarType.Empty or VarType.Null or VarType.I1 or VarType.UI1 or VarType.I2 or VarType.UI2 or
            VarType.I4 or VarType.UI4 or VarType.I8 or VarType.UI8 or VarType.R4 or VarType.R8 or
            VarType.Currency or VarType.Date or VarType.Bool or VarType.Error or VarType.Int or VarType.UInt or
            VarType.Decimal or VarType.Bstr or VarType.Dispatch or VarType.Unknown;
    }

    /// <summary>
    /// Losslessly packs a 24-byte host <see cref="NativeVariant"/> into a 16-byte <see cref="Wasm32Variant"/>.
    /// When <paramref name="pointerTable"/> is <c>null</c>, host pointers must fit in 32 bits
    /// (<c>&lt;= uint.MaxValue</c>); any 64-bit address exceeding <c>uint.MaxValue</c> is cleanly refused with
    /// <see cref="PortableHResults.DISP_E_OVERFLOW"/>.
    /// </summary>
    public static bool TryPackVariant(
        in NativeVariant source,
        out Wasm32Variant packed,
        IWasm32PointerTable? pointerTable,
        out int hresult)
    {
        packed = default;
        VarType vt = source.Type;
        if (!IsValidVariantTypeTag(vt))
        {
            hresult = PortableHResults.DISP_E_BADVARTYPE;
            return false;
        }

        if (vt == VarType.Decimal)
        {
            Wasm32Decimal dec = default;
            fixed (NativeVariant* srcPtr = &source)
            {
                Buffer.MemoryCopy(srcPtr, &dec, 16, 16);
            }
            if (!dec.IsValid)
            {
                hresult = PortableHResults.E_INVALIDARG;
                return false;
            }
            dec.ReservedVt = (ushort)VarType.Decimal;
            packed.Decimal = dec;
            hresult = PortableHResults.S_OK;
            return true;
        }

        packed.Vt = source.Vt;
        packed.Reserved1 = source.Reserved1;
        packed.Reserved2 = source.Reserved2;
        packed.Reserved3 = source.Reserved3;

        if (CarriesRecordPair(vt))
        {
            if (!TryMapPointer(source.Pointer, VarType.Record, pointerTable, out uint pvRec, out hresult))
            {
                packed = default;
                return false;
            }
            if (!TryMapPointer(source.Pointer2, VarType.Unknown, pointerTable, out uint pRecInfo, out hresult))
            {
                if (pointerTable is not null && pvRec != 0)
                {
                    _ = pointerTable.TryReleaseWasm32(pvRec, VarType.Record, out _);
                }
                packed = default;
                return false;
            }
            packed.Record = new Wasm32Record { PvRecord = pvRec, PRecInfo = pRecInfo };
            hresult = PortableHResults.S_OK;
            return true;
        }

        if (CarriesSinglePointer(vt))
        {
            if (!TryMapPointer(source.Pointer, vt, pointerTable, out uint ptr32, out hresult))
            {
                packed = default;
                return false;
            }
            packed.Pointer32 = ptr32;
            hresult = PortableHResults.S_OK;
            return true;
        }

        // Scalar value types: copy exact payload width and keep unused upper payload bytes zeroed.
        CopyScalarPayloadToWasm(in source, vt, ref packed);
        hresult = PortableHResults.S_OK;
        return true;
    }

    /// <summary>
    /// Losslessly unpacks a 16-byte <see cref="Wasm32Variant"/> into a 24-byte host <see cref="NativeVariant"/>.
    /// </summary>
    public static bool TryUnpackVariant(
        in Wasm32Variant packed,
        out NativeVariant destination,
        IWasm32PointerTable? pointerTable,
        out int hresult)
    {
        destination = default;
        VarType vt = packed.Type;
        if (!IsValidVariantTypeTag(vt))
        {
            hresult = PortableHResults.DISP_E_BADVARTYPE;
            return false;
        }

        if (vt == VarType.Decimal)
        {
            if (!packed.Decimal.IsValid)
            {
                hresult = PortableHResults.E_INVALIDARG;
                return false;
            }
            Wasm32Decimal dec = packed.Decimal;
            dec.ReservedVt = (ushort)VarType.Decimal;
            fixed (NativeVariant* dstPtr = &destination)
            {
                Buffer.MemoryCopy(&dec, dstPtr, 16, 16);
            }
            hresult = PortableHResults.S_OK;
            return true;
        }

        destination.Vt = packed.Vt;
        destination.Reserved1 = packed.Reserved1;
        destination.Reserved2 = packed.Reserved2;
        destination.Reserved3 = packed.Reserved3;

        if (CarriesRecordPair(vt))
        {
            if (!TryResolvePointer(packed.Record.PvRecord, VarType.Record, pointerTable, out nint pvRec, out hresult))
            {
                destination = default;
                return false;
            }
            if (!TryResolvePointer(packed.Record.PRecInfo, VarType.Unknown, pointerTable, out nint pRecInfo, out hresult))
            {
                destination = default;
                return false;
            }
            destination.Pointer = pvRec;
            destination.Pointer2 = pRecInfo;
            hresult = PortableHResults.S_OK;
            return true;
        }

        if (CarriesSinglePointer(vt))
        {
            if (!TryResolvePointer(packed.Pointer32, vt, pointerTable, out nint hostPtr, out hresult))
            {
                destination = default;
                return false;
            }
            destination.Pointer = hostPtr;
            destination.Pointer2 = 0;
            hresult = PortableHResults.S_OK;
            return true;
        }

        CopyScalarPayloadToHost(in packed, vt, ref destination);
        hresult = PortableHResults.S_OK;
        return true;
    }

    /// <summary>Writes one <see cref="NativeVariant"/> into 16 little-endian bytes of <paramref name="destination"/>.</summary>
    public static bool TryWriteVariant(
        in NativeVariant source,
        Span<byte> destination,
        IWasm32PointerTable? pointerTable,
        out int hresult)
    {
        if (destination.Length < VariantSize)
        {
            hresult = PortableHResults.E_INVALIDARG;
            return false;
        }

        if (!TryPackVariant(in source, out Wasm32Variant packed, pointerTable, out hresult))
        {
            return false;
        }

        MemoryMarshal.Write(destination, in packed);
        return true;
    }

    /// <summary>Convenience overload of <see cref="TryWriteVariant(in NativeVariant, Span{byte}, IWasm32PointerTable?, out int)"/>.</summary>
    public static bool TryWriteVariant(
        in NativeVariant source,
        Span<byte> destination,
        IWasm32PointerTable? pointerTable = null) =>
        TryWriteVariant(in source, destination, pointerTable, out _);

    /// <summary>Reads one 16-byte <see cref="Wasm32Variant"/> from <paramref name="source"/> into a host <see cref="NativeVariant"/>.</summary>
    public static bool TryReadVariant(
        ReadOnlySpan<byte> source,
        out NativeVariant destination,
        IWasm32PointerTable? pointerTable,
        out int hresult)
    {
        if (source.Length < VariantSize)
        {
            destination = default;
            hresult = PortableHResults.E_INVALIDARG;
            return false;
        }

        Wasm32Variant packed = MemoryMarshal.Read<Wasm32Variant>(source);
        return TryUnpackVariant(in packed, out destination, pointerTable, out hresult);
    }

    /// <summary>Convenience overload of <see cref="TryReadVariant(ReadOnlySpan{byte}, out NativeVariant, IWasm32PointerTable?, out int)"/>.</summary>
    public static bool TryReadVariant(
        ReadOnlySpan<byte> source,
        out NativeVariant destination,
        IWasm32PointerTable? pointerTable = null) =>
        TryReadVariant(source, out destination, pointerTable, out _);

    /// <summary>
    /// Packs consecutive host <see cref="NativeVariant"/> slots into contiguous 16-byte <c>wasm32-ilp32</c> slots
    /// at byte offsets <c>0, 16, 32, ...</c>. If any slot fails to pack, any previously mapped handles in
    /// <paramref name="pointerTable"/> are rolled back so partial failure never leaks.
    /// </summary>
    public static bool TryWriteVariantArray(
        ReadOnlySpan<NativeVariant> source,
        Span<byte> destination,
        IWasm32PointerTable? pointerTable,
        out int hresult)
    {
        long requiredBytes = (long)source.Length * VariantArrayStride;
        if (requiredBytes > destination.Length)
        {
            hresult = PortableHResults.E_INVALIDARG;
            return false;
        }

        for (int i = 0; i < source.Length; i++)
        {
            if (!TryWriteVariant(in source[i], destination.Slice(i * VariantArrayStride, VariantSize), pointerTable, out hresult))
            {
                RollbackPackedVariants(destination, i, pointerTable);
                return false;
            }
        }

        hresult = PortableHResults.S_OK;
        return true;
    }

    /// <summary>
    /// Unpacks <c>destination.Length</c> consecutive 16-byte <c>wasm32-ilp32</c> <see cref="Wasm32Variant"/> slots
    /// at byte offsets <c>0, 16, 32, ...</c> into <paramref name="destination"/>.
    /// </summary>
    public static bool TryReadVariantArray(
        ReadOnlySpan<byte> source,
        Span<NativeVariant> destination,
        IWasm32PointerTable? pointerTable,
        out int hresult)
    {
        long requiredBytes = (long)destination.Length * VariantArrayStride;
        if (requiredBytes > source.Length)
        {
            hresult = PortableHResults.E_INVALIDARG;
            return false;
        }

        for (int i = 0; i < destination.Length; i++)
        {
            if (!TryReadVariant(source.Slice(i * VariantArrayStride, VariantSize), out destination[i], pointerTable, out hresult))
            {
                destination[..i].Clear();
                return false;
            }
        }

        hresult = PortableHResults.S_OK;
        return true;
    }

    /// <summary>
    /// Writes a <c>wasm32-ilp32</c> <c>SAFEARRAY</c> descriptor: 16-byte <see cref="Wasm32SafeArrayHeader"/> at
    /// offset 0 (<c>pvData</c> @12) followed by <c>rgsabound[0..cDims-1]</c> starting at offset 16 in reverse API
    /// dimension order (<see cref="TargetDeclarations.Wasm32Ilp32"/> <c>BoundsInReverseOfApiOrder == true</c>).
    /// </summary>
    public static bool TryWriteSafeArrayDescriptor(
        in Wasm32SafeArrayHeader header,
        ReadOnlySpan<Wasm32SafeArrayBound> boundsInApiOrder,
        Span<byte> destination,
        out int hresult)
    {
        if (header.Dims == 0 || boundsInApiOrder.Length != header.Dims)
        {
            hresult = PortableHResults.E_INVALIDARG;
            return false;
        }

        int requiredBytes = GetSafeArrayDescriptorByteSize(header.Dims);
        if (requiredBytes == 0 || destination.Length < requiredBytes)
        {
            hresult = PortableHResults.E_INVALIDARG;
            return false;
        }

        MemoryMarshal.Write(destination, in header);
        for (int i = 0; i < header.Dims; i++)
        {
            Wasm32SafeArrayBound reversed = boundsInApiOrder[header.Dims - 1 - i];
            MemoryMarshal.Write(destination.Slice(SafeArrayHeaderSize + (i * SafeArrayBoundSize), SafeArrayBoundSize), in reversed);
        }

        hresult = PortableHResults.S_OK;
        return true;
    }

    /// <summary>
    /// Reads a <c>wasm32-ilp32</c> <c>SAFEARRAY</c> descriptor and converts its stored reverse-order bounds back into
    /// API dimension order (dimension 1 at index 0).
    /// </summary>
    public static bool TryReadSafeArrayDescriptor(
        ReadOnlySpan<byte> source,
        out Wasm32SafeArrayHeader header,
        Span<Wasm32SafeArrayBound> boundsInApiOrder,
        out int dimsRead,
        out int hresult)
    {
        header = default;
        dimsRead = 0;
        if (source.Length < SafeArrayHeaderSize)
        {
            hresult = PortableHResults.E_INVALIDARG;
            return false;
        }

        header = MemoryMarshal.Read<Wasm32SafeArrayHeader>(source);
        if (header.Dims == 0)
        {
            hresult = PortableHResults.E_INVALIDARG;
            return false;
        }

        int requiredBytes = GetSafeArrayDescriptorByteSize(header.Dims);
        if (requiredBytes == 0 || source.Length < requiredBytes || boundsInApiOrder.Length < header.Dims)
        {
            hresult = PortableHResults.E_INVALIDARG;
            return false;
        }

        for (int i = 0; i < header.Dims; i++)
        {
            Wasm32SafeArrayBound rawBound = MemoryMarshal.Read<Wasm32SafeArrayBound>(
                source.Slice(SafeArrayHeaderSize + (i * SafeArrayBoundSize), SafeArrayBoundSize));
            boundsInApiOrder[header.Dims - 1 - i] = rawBound;
        }

        dimsRead = header.Dims;
        hresult = PortableHResults.S_OK;
        return true;
    }

    /// <summary>
    /// Packs the element buffer of a live native <c>SAFEARRAY</c> into <c>wasm32-ilp32</c> element stride
    /// (for example 16-byte stride for <c>VT_VARIANT</c> and 4-byte stride for <c>VT_BSTR</c>/<c>VT_DISPATCH</c>/<c>VT_UNKNOWN</c>),
    /// rolling back any pointer-table registrations on partial failure.
    /// </summary>
    public static bool TryWriteSafeArrayElements(
        nint nativeSafeArray,
        Span<byte> destination,
        IWasm32PointerTable? pointerTable,
        out int bytesWritten,
        out int hresult)
    {
        bytesWritten = 0;
        if (nativeSafeArray == 0)
        {
            hresult = PortableHResults.E_INVALIDARG;
            return false;
        }

        int vtHr = OleAut.SafeArrayGetVartype(nativeSafeArray, out ushort rawVt);
        if (vtHr != OleAut.S_OK)
        {
            hresult = vtHr;
            return false;
        }

        VarType elemVt = (VarType)rawVt;
        int wasmStride = GetSafeArrayElementSize(elemVt);
        if (wasmStride == 0)
        {
            hresult = PortableHResults.DISP_E_BADVARTYPE;
            return false;
        }

        if (!TryComputeElementCount(nativeSafeArray, out long totalCount, out hresult))
        {
            return false;
        }

        long requiredBytes = totalCount * wasmStride;
        if (requiredBytes > destination.Length)
        {
            hresult = PortableHResults.E_INVALIDARG;
            return false;
        }

        uint nativeElemSize = OleAut.SafeArrayGetElemsize(nativeSafeArray);
        void* rawData;
        int lockHr = OleAut.SafeArrayAccessData(nativeSafeArray, &rawData);
        if (lockHr != OleAut.S_OK)
        {
            hresult = lockHr;
            return false;
        }

        try
        {
            byte* src = (byte*)rawData;
            if (elemVt == VarType.Variant)
            {
                if (nativeElemSize != (uint)sizeof(NativeVariant))
                {
                    hresult = PortableHResults.E_INVALIDARG;
                    return false;
                }
                for (long i = 0; i < totalCount; i++)
                {
                    NativeVariant elem = *(NativeVariant*)(src + (i * nativeElemSize));
                    if (!TryWriteVariant(in elem, destination.Slice((int)(i * VariantArrayStride), VariantSize), pointerTable, out hresult))
                    {
                        RollbackPackedVariants(destination, (int)i, pointerTable);
                        return false;
                    }
                }
            }
            else if (elemVt is VarType.Bstr or VarType.Dispatch or VarType.Unknown)
            {
                if (nativeElemSize != (uint)sizeof(nint))
                {
                    hresult = PortableHResults.E_INVALIDARG;
                    return false;
                }
                for (long i = 0; i < totalCount; i++)
                {
                    nint hostPtr = *(nint*)(src + (i * nativeElemSize));
                    if (!TryMapPointer(hostPtr, elemVt, pointerTable, out uint ptr32, out hresult))
                    {
                        RollbackPackedPointers(destination, (int)i, elemVt, pointerTable);
                        return false;
                    }
                    MemoryMarshal.Write(destination.Slice((int)(i * PointerSize), PointerSize), in ptr32);
                }
            }
            else
            {
                if (nativeElemSize != (uint)wasmStride)
                {
                    hresult = PortableHResults.E_INVALIDARG;
                    return false;
                }
                if (requiredBytes > 0)
                {
                    new ReadOnlySpan<byte>(src, (int)requiredBytes).CopyTo(destination);
                }
            }

            bytesWritten = (int)requiredBytes;
            hresult = PortableHResults.S_OK;
            return true;
        }
        finally
        {
            _ = OleAut.SafeArrayUnaccessData(nativeSafeArray);
        }
    }

    /// <summary>
    /// Unpacks <c>wasm32-ilp32</c> elements from <paramref name="source"/> into a live native <c>SAFEARRAY</c>
    /// (converting 16-byte <c>Wasm32Variant</c> slots to 24-byte <see cref="NativeVariant"/> slots and 4-byte
    /// <c>BSTR</c>/interface pointers back to host-width pointers).
    /// </summary>
    public static bool TryReadSafeArrayElements(
        ReadOnlySpan<byte> source,
        nint destinationSafeArray,
        IWasm32PointerTable? pointerTable,
        out int hresult)
    {
        if (destinationSafeArray == 0)
        {
            hresult = PortableHResults.E_INVALIDARG;
            return false;
        }

        int vtHr = OleAut.SafeArrayGetVartype(destinationSafeArray, out ushort rawVt);
        if (vtHr != OleAut.S_OK)
        {
            hresult = vtHr;
            return false;
        }

        VarType elemVt = (VarType)rawVt;
        int wasmStride = GetSafeArrayElementSize(elemVt);
        if (wasmStride == 0)
        {
            hresult = PortableHResults.DISP_E_BADVARTYPE;
            return false;
        }

        if (!TryComputeElementCount(destinationSafeArray, out long totalCount, out hresult))
        {
            return false;
        }

        long requiredBytes = totalCount * wasmStride;
        if (requiredBytes > source.Length)
        {
            hresult = PortableHResults.E_INVALIDARG;
            return false;
        }

        uint nativeElemSize = OleAut.SafeArrayGetElemsize(destinationSafeArray);
        void* rawData;
        int lockHr = OleAut.SafeArrayAccessData(destinationSafeArray, &rawData);
        if (lockHr != OleAut.S_OK)
        {
            hresult = lockHr;
            return false;
        }

        try
        {
            byte* dst = (byte*)rawData;
            if (elemVt == VarType.Variant)
            {
                if (nativeElemSize != (uint)sizeof(NativeVariant))
                {
                    hresult = PortableHResults.E_INVALIDARG;
                    return false;
                }
                for (long i = 0; i < totalCount; i++)
                {
                    if (!TryReadVariant(source.Slice((int)(i * VariantArrayStride), VariantSize), out NativeVariant unpacked, pointerTable, out hresult))
                    {
                        return false;
                    }
                    // Use VariantCopy into the destination SAFEARRAY slot so the array owns independent copies of any BSTR/array payloads.
                    NativeVariant* slot = (NativeVariant*)(dst + (i * nativeElemSize));
                    int copyHr = OleAut.VariantCopy(slot, &unpacked);
                    if (copyHr != OleAut.S_OK)
                    {
                        hresult = copyHr;
                        return false;
                    }
                }
            }
            else if (elemVt == VarType.Bstr)
            {
                if (nativeElemSize != (uint)sizeof(nint))
                {
                    hresult = PortableHResults.E_INVALIDARG;
                    return false;
                }
                for (long i = 0; i < totalCount; i++)
                {
                    uint ptr32 = MemoryMarshal.Read<uint>(source.Slice((int)(i * PointerSize), PointerSize));
                    if (!TryResolvePointer(ptr32, VarType.Bstr, pointerTable, out nint hostBstr, out hresult))
                    {
                        return false;
                    }
                    // Stage new BSTR copy BEFORE freeing *slot so self-aliasing (*slot == hostBstr) never triggers UAF.
                    nint dup = 0;
                    if (hostBstr != 0)
                    {
                        uint byteLen = OleAut.SysStringByteLen(hostBstr);
                        byte one = 0;
                        dup = OleAut.SysAllocStringByteLen(byteLen == 0 ? &one : (byte*)hostBstr, byteLen);
                        if (dup == 0)
                        {
                            hresult = PortableHResults.E_OUTOFMEMORY;
                            return false;
                        }
                    }
                    nint* slot = (nint*)(dst + (i * nativeElemSize));
                    nint prev = *slot;
                    *slot = dup;
                    if (prev != 0)
                    {
                        OleAut.SysFreeString(prev);
                    }
                }
            }
            else if (elemVt is VarType.Dispatch or VarType.Unknown)
            {
                if (nativeElemSize != (uint)sizeof(nint))
                {
                    hresult = PortableHResults.E_INVALIDARG;
                    return false;
                }
                for (long i = 0; i < totalCount; i++)
                {
                    uint ptr32 = MemoryMarshal.Read<uint>(source.Slice((int)(i * PointerSize), PointerSize));
                    if (!TryResolvePointer(ptr32, elemVt, pointerTable, out nint hostObj, out hresult))
                    {
                        return false;
                    }
                    // AddRef new pointer BEFORE releasing *slot so self-aliasing (*slot == hostObj) never drops refcount to zero.
                    if (hostObj != 0)
                    {
                        _ = OleAut.AddRef(hostObj);
                    }
                    nint* slot = (nint*)(dst + (i * nativeElemSize));
                    nint prev = *slot;
                    *slot = hostObj;
                    if (prev != 0)
                    {
                        _ = OleAut.Release(prev);
                    }
                }
            }
            else
            {
                if (nativeElemSize != (uint)wasmStride)
                {
                    hresult = PortableHResults.E_INVALIDARG;
                    return false;
                }
                if (requiredBytes > 0)
                {
                    source[..(int)requiredBytes].CopyTo(new Span<byte>(dst, (int)requiredBytes));
                }
            }

            hresult = PortableHResults.S_OK;
            return true;
        }
        finally
        {
            _ = OleAut.SafeArrayUnaccessData(destinationSafeArray);
        }
    }

    private static bool TryComputeElementCount(nint psa, out long totalCount, out int hresult)
    {
        totalCount = 1;
        uint dims = OleAut.SafeArrayGetDim(psa);
        if (dims == 0)
        {
            totalCount = 0;
            hresult = PortableHResults.E_INVALIDARG;
            return false;
        }

        for (uint d = 1; d <= dims; d++)
        {
            int lHr = OleAut.SafeArrayGetLBound(psa, d, out int lower);
            if (lHr != OleAut.S_OK)
            {
                totalCount = 0;
                hresult = lHr;
                return false;
            }
            int uHr = OleAut.SafeArrayGetUBound(psa, d, out int upper);
            if (uHr != OleAut.S_OK)
            {
                totalCount = 0;
                hresult = uHr;
                return false;
            }
            long count = (long)upper - lower + 1;
            if (count < 0)
            {
                totalCount = 0;
                hresult = PortableHResults.E_INVALIDARG;
                return false;
            }
            if (totalCount > int.MaxValue / Math.Max(1L, count))
            {
                totalCount = 0;
                hresult = PortableHResults.DISP_E_OVERFLOW;
                return false;
            }
            totalCount *= count;
        }

        hresult = PortableHResults.S_OK;
        return true;
    }

    private static bool TryMapPointer(
        nint hostPointer,
        VarType pointerKind,
        IWasm32PointerTable? pointerTable,
        out uint wasm32Pointer,
        out int hresult)
    {
        if (pointerTable is not null)
        {
            return pointerTable.TryMapToWasm32(hostPointer, pointerKind, out wasm32Pointer, out hresult);
        }

        ulong unsignedAddress = unchecked((ulong)(nuint)hostPointer);
        if (unsignedAddress > uint.MaxValue)
        {
            wasm32Pointer = 0;
            hresult = PortableHResults.DISP_E_OVERFLOW;
            return false;
        }

        wasm32Pointer = (uint)unsignedAddress;
        hresult = PortableHResults.S_OK;
        return true;
    }

    private static bool TryResolvePointer(
        uint wasm32Pointer,
        VarType pointerKind,
        IWasm32PointerTable? pointerTable,
        out nint hostPointer,
        out int hresult)
    {
        if (pointerTable is not null)
        {
            return pointerTable.TryResolveFromWasm32(wasm32Pointer, pointerKind, out hostPointer, out hresult);
        }

        hostPointer = unchecked((nint)(nuint)wasm32Pointer);
        hresult = PortableHResults.S_OK;
        return true;
    }

    private static void CopyScalarPayloadToWasm(in NativeVariant source, VarType vt, ref Wasm32Variant packed)
    {
        switch (vt)
        {
            case VarType.Empty or VarType.Null:
                packed.Int64 = 0;
                break;
            case VarType.I1:
                packed.Int8 = unchecked((sbyte)source.Int64);
                break;
            case VarType.UI1:
                packed.UInt8 = unchecked((byte)source.Int64);
                break;
            case VarType.I2:
                packed.Int16 = unchecked((short)source.Int64);
                break;
            case VarType.UI2:
                packed.UInt16 = unchecked((ushort)source.Int64);
                break;
            case VarType.Bool:
                packed.Bool = unchecked((short)source.Int64);
                break;
            case VarType.I4 or VarType.Int:
                packed.Int32 = unchecked((int)source.Int64);
                break;
            case VarType.UI4 or VarType.UInt:
                packed.UInt32 = unchecked((uint)source.Int64);
                break;
            case VarType.Error:
                packed.ErrorCode = unchecked((int)source.Int64);
                break;
            case VarType.R4:
                packed.UInt32 = unchecked((uint)source.Int64);
                break;
            case VarType.I8 or VarType.UI8 or VarType.R8 or VarType.Currency or VarType.Date:
                packed.Int64 = source.Int64;
                break;
        }
    }

    private static void CopyScalarPayloadToHost(in Wasm32Variant packed, VarType vt, ref NativeVariant destination)
    {
        destination.Int64 = 0;
        destination.Pointer2 = 0;
        switch (vt)
        {
            case VarType.Empty or VarType.Null:
                break;
            case VarType.I1:
                destination.Int64 = unchecked((byte)packed.Int8);
                break;
            case VarType.UI1:
                destination.Int64 = packed.UInt8;
                break;
            case VarType.I2:
                destination.Int64 = unchecked((ushort)packed.Int16);
                break;
            case VarType.UI2:
                destination.Int64 = packed.UInt16;
                break;
            case VarType.Bool:
                destination.Int64 = unchecked((ushort)packed.Bool);
                break;
            case VarType.I4 or VarType.Int:
                destination.Int64 = unchecked((uint)packed.Int32);
                break;
            case VarType.UI4 or VarType.UInt:
                destination.Int64 = packed.UInt32;
                break;
            case VarType.Error:
                destination.Int64 = unchecked((uint)packed.ErrorCode);
                break;
            case VarType.R4:
                destination.Int64 = packed.UInt32;
                break;
            case VarType.I8 or VarType.UI8 or VarType.R8 or VarType.Currency or VarType.Date:
                destination.Int64 = packed.Int64;
                break;
        }
    }

    private static void RollbackPackedVariants(Span<byte> buffer, int count, IWasm32PointerTable? pointerTable)
    {
        if (pointerTable is not null)
        {
            for (int i = count - 1; i >= 0; i--)
            {
                Wasm32Variant packed = MemoryMarshal.Read<Wasm32Variant>(buffer.Slice(i * VariantArrayStride, VariantSize));
                VarType vt = packed.Type;
                if (CarriesRecordPair(vt))
                {
                    if (packed.Record.PRecInfo != 0)
                    {
                        _ = pointerTable.TryReleaseWasm32(packed.Record.PRecInfo, VarType.Unknown, out _);
                    }
                    if (packed.Record.PvRecord != 0)
                    {
                        _ = pointerTable.TryReleaseWasm32(packed.Record.PvRecord, VarType.Record, out _);
                    }
                }
                else if (CarriesSinglePointer(vt) && packed.Pointer32 != 0)
                {
                    _ = pointerTable.TryReleaseWasm32(packed.Pointer32, vt, out _);
                }
            }
        }
        buffer[..(count * VariantArrayStride)].Clear();
    }

    private static void RollbackPackedPointers(Span<byte> buffer, int count, VarType elemVt, IWasm32PointerTable? pointerTable)
    {
        if (pointerTable is not null)
        {
            for (int i = count - 1; i >= 0; i--)
            {
                uint ptr32 = MemoryMarshal.Read<uint>(buffer.Slice(i * PointerSize, PointerSize));
                if (ptr32 != 0)
                {
                    _ = pointerTable.TryReleaseWasm32(ptr32, elemVt, out _);
                }
            }
        }
        buffer[..(count * PointerSize)].Clear();
    }

    internal static bool CarriesRecordPair(VarType vt) =>
        vt is VarType.Record or (VarType.ByRef | VarType.Record);
}
