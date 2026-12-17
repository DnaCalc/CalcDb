namespace CalcDb.Foundation;

/// <summary>
/// The published Automation declaration of one target (W-02/target-declarations, I-FOUNDATION-1 FND-ABI; II-02 §2,
/// K-VALUE): sizes, alignments, offsets, strides and allocator ownership that every participant on the target must
/// share. CalcDb and CalcVBA use the platform's real VARIANT and BSTR (D-VALUE-1, scope §S3); this record states that
/// layout so a mismatch is rejected before a pointer crosses a boundary. It adds nothing to a VARIANT: owner,
/// generation and budget information never live inside the canonical bytes.
/// </summary>
/// <remarks>
/// A declaration is a derivation from published platform declarations until a target's verification has run against
/// the actual services (T-INT-02, FOUND-SDK). <see cref="Verification"/> names what checked it.
/// </remarks>
public sealed record TargetDeclaration
{
    /// <summary>Target name, for example <c>windows-x64</c>.</summary>
    public required string Target { get; init; }

    public required int PointerSize { get; init; }

    public required VariantLayout Variant { get; init; }

    public required DecimalLayout Decimal { get; init; }

    public required BstrLayout Bstr { get; init; }

    public required SafeArrayLayout SafeArray { get; init; }

    /// <summary>Allocator pairs: which service frees what another allocated (FND-ALLOC).</summary>
    public required IReadOnlyList<AllocatorPair> Allocators { get; init; }

    /// <summary>The calling convention of typed and dispatch interface calls on this target.</summary>
    public required string CallingConvention { get; init; }

    /// <summary>What has checked this declaration against the target's actual services, or why it is unverified.</summary>
    public required string Verification { get; init; }
}

/// <summary>VARIANT layout: tag, reserved header words, payload union and the record arm's pointer pair.</summary>
public sealed record VariantLayout(
    int Size,
    int Alignment,
    int ArrayStride,
    int TagOffset,
    int TagSize,
    IReadOnlyList<int> ReservedWordOffsets,
    int PayloadOffset,
    int RecordPointer0Offset,
    int RecordPointer1Offset);

/// <summary>
/// The DECIMAL arm, which overlays the VARIANT from offset zero (II-02 §2): its reserved word holds the VARIANT tag
/// once constructed, then scale, sign, the high 32 bits and the low 64 bits of the 96-bit magnitude.
/// </summary>
public sealed record DecimalLayout(int Size, int ScaleOffset, int SignOffset, int High32Offset, int Low64Offset, byte NegativeSign, int MaxScale);

/// <summary>
/// BSTR: a pointer to the first code unit, preceded by a 32-bit byte count, followed by a two-byte terminator that is
/// not part of the count. A null BSTR and an allocated empty BSTR are different values (T-INT-36).
/// </summary>
public sealed record BstrLayout(int LengthPrefixSize, int LengthPrefixOffset, bool LengthIsBytes, int TerminatorSize);

/// <summary>
/// SAFEARRAY descriptor: dimension count, feature flags, element size, lock count, data pointer, then one bound
/// pair per dimension. <see cref="BoundsInReverseOfApiOrder"/> records how the raw bound array maps to the public
/// dimension numbers of <c>SafeArrayGetLBound</c> (FND-ARRAY); the public bounds API stays the contract.
/// </summary>
public sealed record SafeArrayLayout(
    int DimensionCountOffset,
    int FeaturesOffset,
    int ElementSizeOffset,
    int LockCountOffset,
    int DataOffset,
    int BoundsOffset,
    int BoundSize,
    int BoundCountOffset,
    int BoundLowerOffset,
    bool BoundsInReverseOfApiOrder,
    int VariantElementSize);

/// <summary>One allocation family: what allocates and what must free it.</summary>
public sealed record AllocatorPair(string Resource, string Allocate, string Free);

/// <summary>The published declarations.</summary>
public static class TargetDeclarations
{
    /// <summary>
    /// Windows x64 (II-02 §2): a 24-byte VARIANT aligned to 8, payload at 8, the record arm's two pointers at 8 and 16,
    /// the DECIMAL overlay from offset 0. Verified against oleaut32 by <c>CalcDb.Values</c>'s
    /// declaration check (tests: WindowsX64DeclarationTests), which reads every offset through the platform's own
    /// services rather than through CalcDb's struct.
    /// </summary>
    public static readonly TargetDeclaration WindowsX64 = new()
    {
        Target = "windows-x64",
        PointerSize = 8,
        Variant = new VariantLayout(
            Size: 24,
            Alignment: 8,
            ArrayStride: 24,
            TagOffset: 0,
            TagSize: 2,
            ReservedWordOffsets: [2, 4, 6],
            PayloadOffset: 8,
            RecordPointer0Offset: 8,
            RecordPointer1Offset: 16),
        Decimal = new DecimalLayout(Size: 16, ScaleOffset: 2, SignOffset: 3, High32Offset: 4, Low64Offset: 8, NegativeSign: 0x80, MaxScale: 28),
        Bstr = new BstrLayout(LengthPrefixSize: 4, LengthPrefixOffset: -4, LengthIsBytes: true, TerminatorSize: 2),
        SafeArray = new SafeArrayLayout(
            DimensionCountOffset: 0,
            FeaturesOffset: 2,
            ElementSizeOffset: 4,
            LockCountOffset: 8,
            DataOffset: 16,
            BoundsOffset: 24,
            BoundSize: 8,
            BoundCountOffset: 0,
            BoundLowerOffset: 4,
            BoundsInReverseOfApiOrder: true,
            VariantElementSize: 24),
        Allocators =
        [
            new AllocatorPair("BSTR", "SysAllocString, SysAllocStringLen, SysAllocStringByteLen", "SysFreeString"),
            new AllocatorPair("SAFEARRAY", "SafeArrayCreate, SafeArrayCopy", "SafeArrayDestroy"),
            new AllocatorPair("VARIANT payload", "VariantCopy, VariantCopyInd, construction", "VariantClear"),
            new AllocatorPair("COM task memory", "CoTaskMemAlloc", "CoTaskMemFree"),
            new AllocatorPair("interface reference", "AddRef (QueryInterface returns one)", "Release"),
        ],
        CallingConvention = "Microsoft x64 (the one x64 convention; __stdcall is ignored)",
        Verification = "oleaut32 service checks (WindowsX64DeclarationTests): VARIANT size and stride through VariantInit on adjacent slots with canaries; DECIMAL overlay through VarDecFromStr; BSTR prefix through SysStringByteLen; SAFEARRAY offsets through SafeArrayGetDim/GetElemsize/GetLBound/Lock. No CalcVBA declaration compared yet (FND-ABI with the shared caller is open).",
    };

    /// <summary>
    /// WebAssembly Basic C ABI / ILP32 (II-14 §1, II-13 §6 F-142): 4-byte pointers, 16-byte VARIANT aligned to 8,
    /// ordinary payload at 8, record arm's two 4-byte pointers at 8 and 12, DECIMAL overlay from offset 0, and ILP32
    /// SAFEARRAY descriptor (4-byte data pointer at offset 12, bounds at 16, 16-byte VARIANT element stride).
    /// </summary>
    public static readonly TargetDeclaration Wasm32Ilp32 = new()
    {
        Target = "wasm32-ilp32",
        PointerSize = 4,
        Variant = new VariantLayout(
            Size: 16,
            Alignment: 8,
            ArrayStride: 16,
            TagOffset: 0,
            TagSize: 2,
            ReservedWordOffsets: [2, 4, 6],
            PayloadOffset: 8,
            RecordPointer0Offset: 8,
            RecordPointer1Offset: 12),
        Decimal = new DecimalLayout(Size: 16, ScaleOffset: 2, SignOffset: 3, High32Offset: 4, Low64Offset: 8, NegativeSign: 0x80, MaxScale: 28),
        Bstr = new BstrLayout(LengthPrefixSize: 4, LengthPrefixOffset: -4, LengthIsBytes: true, TerminatorSize: 2),
        SafeArray = new SafeArrayLayout(
            DimensionCountOffset: 0,
            FeaturesOffset: 2,
            ElementSizeOffset: 4,
            LockCountOffset: 8,
            DataOffset: 12,
            BoundsOffset: 16,
            BoundSize: 8,
            BoundCountOffset: 0,
            BoundLowerOffset: 4,
            BoundsInReverseOfApiOrder: true,
            VariantElementSize: 16),
        Allocators =
        [
            new AllocatorPair("BSTR", "Portable foundation BSTR allocator (SysAllocString / SysAllocStringLen / SysAllocStringByteLen contract)", "Portable foundation BSTR free (SysFreeString contract)"),
            new AllocatorPair("SAFEARRAY", "Portable foundation SAFEARRAY allocator (SafeArrayCreate / SafeArrayCopy contract)", "Portable foundation SAFEARRAY free (SafeArrayDestroy contract)"),
            new AllocatorPair("VARIANT payload", "Portable foundation VARIANT copy/construction", "Portable foundation VARIANT clear (VariantClear contract)"),
            new AllocatorPair("COM task memory", "Portable foundation task allocator (CoTaskMemAlloc contract)", "Portable foundation task free (CoTaskMemFree contract)"),
            new AllocatorPair("interface reference", "Portable foundation AddRef (QueryInterface returns one)", "Portable foundation Release"),
        ],
        CallingConvention = "WebAssembly Basic C ABI (wasm32 ILP32; indirect calls via typed funcref table)",
        Verification = "Derived from the WebAssembly Basic C ABI / ILP32 target specification and Automation layout rules (II-14 §1, II-13 §6 F-142); unverified pending live wasm32 CalcVBA probe execution (T-INT-02, T-PLAT-01, I-FOUNDATION-1 FND-ABI).",
    };

    /// <summary>
    /// Non-Windows 64-bit portable Automation layout (LP64, explicit 32-bit Automation scalars per II-13 §6 F-142):
    /// 8-byte pointers, 24-byte VARIANT aligned to 8, payload at 8, record arm's two 8-byte pointers at 8 and 16,
    /// DECIMAL overlay from offset 0, and 8-byte-pointer SAFEARRAY descriptor (24-byte VARIANT element stride).
    /// </summary>
    public static readonly TargetDeclaration PortableNativeLp64 = new()
    {
        Target = "portable-native-lp64",
        PointerSize = 8,
        Variant = new VariantLayout(
            Size: 24,
            Alignment: 8,
            ArrayStride: 24,
            TagOffset: 0,
            TagSize: 2,
            ReservedWordOffsets: [2, 4, 6],
            PayloadOffset: 8,
            RecordPointer0Offset: 8,
            RecordPointer1Offset: 16),
        Decimal = new DecimalLayout(Size: 16, ScaleOffset: 2, SignOffset: 3, High32Offset: 4, Low64Offset: 8, NegativeSign: 0x80, MaxScale: 28),
        Bstr = new BstrLayout(LengthPrefixSize: 4, LengthPrefixOffset: -4, LengthIsBytes: true, TerminatorSize: 2),
        SafeArray = new SafeArrayLayout(
            DimensionCountOffset: 0,
            FeaturesOffset: 2,
            ElementSizeOffset: 4,
            LockCountOffset: 8,
            DataOffset: 16,
            BoundsOffset: 24,
            BoundSize: 8,
            BoundCountOffset: 0,
            BoundLowerOffset: 4,
            BoundsInReverseOfApiOrder: true,
            VariantElementSize: 24),
        Allocators =
        [
            new AllocatorPair("BSTR", "Portable foundation BSTR allocator (SysAllocString / SysAllocStringLen / SysAllocStringByteLen contract)", "Portable foundation BSTR free (SysFreeString contract)"),
            new AllocatorPair("SAFEARRAY", "Portable foundation SAFEARRAY allocator (SafeArrayCreate / SafeArrayCopy contract)", "Portable foundation SAFEARRAY free (SafeArrayDestroy contract)"),
            new AllocatorPair("VARIANT payload", "Portable foundation VARIANT copy/construction", "Portable foundation VARIANT clear (VariantClear contract)"),
            new AllocatorPair("COM task memory", "Portable foundation task allocator (CoTaskMemAlloc contract)", "Portable foundation task free (CoTaskMemFree contract)"),
            new AllocatorPair("interface reference", "Portable foundation AddRef (QueryInterface returns one)", "Portable foundation Release"),
        ],
        CallingConvention = "Platform native LP64 C ABI (explicit 32-bit LONG/ULONG/HRESULT/LCID/DISPID widths)",
        Verification = "Derived from the portable LP64 Automation layout specification with explicit 32-bit Automation scalars (II-13 §6 F-142); unverified pending live non-Windows native CalcVBA probe execution (T-INT-02, T-INT-56, I-FOUNDATION-1 FND-ABI).",
    };

    /// <summary>Every published target. wasm32 and portable LP64 await live CalcVBA declaration verification (I-FOUNDATION-1).</summary>
    public static IReadOnlyList<TargetDeclaration> All { get; } = [WindowsX64, Wasm32Ilp32, PortableNativeLp64];
}

/// <summary>One field-level incompatibility detected by <see cref="TargetDeclarationValidator"/>.</summary>
public sealed record TargetDeclarationMismatch(string Field, string Expected, string Actual, string Reason);

/// <summary>Result of validating compatibility between two <see cref="TargetDeclaration"/> descriptions.</summary>
public sealed record TargetCompatibilityResult(IReadOnlyList<TargetDeclarationMismatch> Mismatches)
{
    public bool IsCompatible => Mismatches.Count == 0;
}

/// <summary>
/// Validates Automation ABI compatibility before any pointer crosses a boundary (W-02/portable-domain, II-14 §1,
/// T-PLAT-01/02, I-FOUNDATION-1 FND-ABI): checks pointer size, VARIANT size/alignment/stride/offsets, DECIMAL overlay,
/// BSTR prefix/terminator, SAFEARRAY descriptor offsets/element size/bound ordering, calling convention and allocator pairs.
/// </summary>
public static class TargetDeclarationValidator
{
    /// <summary>
    /// Validate that <paramref name="actual"/> matches <paramref name="expected"/> across all ABI layout fields,
    /// calling convention and allocator pairs, and satisfies basic structural layout invariants.
    /// </summary>
    public static TargetCompatibilityResult ValidateCompatibility(TargetDeclaration expected, TargetDeclaration actual)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(actual);

        List<TargetDeclarationMismatch> mismatches = [];

        CheckEqual(mismatches, nameof(TargetDeclaration.PointerSize), expected.PointerSize, actual.PointerSize, "Pointer width must match across participants.");
        CheckEqual(mismatches, nameof(TargetDeclaration.CallingConvention), expected.CallingConvention, actual.CallingConvention, "Calling convention must match across participants.");

        // VARIANT checks
        CheckEqual(mismatches, "Variant.Size", expected.Variant.Size, actual.Variant.Size, "VARIANT total byte size must match.");
        CheckEqual(mismatches, "Variant.Alignment", expected.Variant.Alignment, actual.Variant.Alignment, "VARIANT alignment must match.");
        CheckEqual(mismatches, "Variant.ArrayStride", expected.Variant.ArrayStride, actual.Variant.ArrayStride, "VARIANT array stride must match.");
        CheckEqual(mismatches, "Variant.TagOffset", expected.Variant.TagOffset, actual.Variant.TagOffset, "VARIANT tag offset must match.");
        CheckEqual(mismatches, "Variant.TagSize", expected.Variant.TagSize, actual.Variant.TagSize, "VARIANT tag size must match.");
        CheckReservedWords(mismatches, expected.Variant.ReservedWordOffsets, actual.Variant.ReservedWordOffsets);
        CheckEqual(mismatches, "Variant.PayloadOffset", expected.Variant.PayloadOffset, actual.Variant.PayloadOffset, "VARIANT payload offset must match.");
        CheckEqual(mismatches, "Variant.RecordPointer0Offset", expected.Variant.RecordPointer0Offset, actual.Variant.RecordPointer0Offset, "VARIANT record pointer 0 offset must match.");
        CheckEqual(mismatches, "Variant.RecordPointer1Offset", expected.Variant.RecordPointer1Offset, actual.Variant.RecordPointer1Offset, "VARIANT record pointer 1 offset must match.");

        // DECIMAL overlay checks
        CheckEqual(mismatches, "Decimal.Size", expected.Decimal.Size, actual.Decimal.Size, "DECIMAL size must match.");
        CheckEqual(mismatches, "Decimal.ScaleOffset", expected.Decimal.ScaleOffset, actual.Decimal.ScaleOffset, "DECIMAL scale offset must match.");
        CheckEqual(mismatches, "Decimal.SignOffset", expected.Decimal.SignOffset, actual.Decimal.SignOffset, "DECIMAL sign offset must match.");
        CheckEqual(mismatches, "Decimal.High32Offset", expected.Decimal.High32Offset, actual.Decimal.High32Offset, "DECIMAL high-32 offset must match.");
        CheckEqual(mismatches, "Decimal.Low64Offset", expected.Decimal.Low64Offset, actual.Decimal.Low64Offset, "DECIMAL low-64 offset must match.");
        CheckEqual(mismatches, "Decimal.NegativeSign", expected.Decimal.NegativeSign, actual.Decimal.NegativeSign, "DECIMAL negative sign flag must match.");
        CheckEqual(mismatches, "Decimal.MaxScale", expected.Decimal.MaxScale, actual.Decimal.MaxScale, "DECIMAL maximum scale must match.");

        // BSTR checks
        CheckEqual(mismatches, "Bstr.LengthPrefixSize", expected.Bstr.LengthPrefixSize, actual.Bstr.LengthPrefixSize, "BSTR length prefix size must match.");
        CheckEqual(mismatches, "Bstr.LengthPrefixOffset", expected.Bstr.LengthPrefixOffset, actual.Bstr.LengthPrefixOffset, "BSTR length prefix offset must match.");
        CheckEqual(mismatches, "Bstr.LengthIsBytes", expected.Bstr.LengthIsBytes, actual.Bstr.LengthIsBytes, "BSTR length unit (bytes vs code units) must match.");
        CheckEqual(mismatches, "Bstr.TerminatorSize", expected.Bstr.TerminatorSize, actual.Bstr.TerminatorSize, "BSTR terminator size must match.");

        // SAFEARRAY checks
        CheckEqual(mismatches, "SafeArray.DimensionCountOffset", expected.SafeArray.DimensionCountOffset, actual.SafeArray.DimensionCountOffset, "SAFEARRAY cDims offset must match.");
        CheckEqual(mismatches, "SafeArray.FeaturesOffset", expected.SafeArray.FeaturesOffset, actual.SafeArray.FeaturesOffset, "SAFEARRAY fFeatures offset must match.");
        CheckEqual(mismatches, "SafeArray.ElementSizeOffset", expected.SafeArray.ElementSizeOffset, actual.SafeArray.ElementSizeOffset, "SAFEARRAY cbElements offset must match.");
        CheckEqual(mismatches, "SafeArray.LockCountOffset", expected.SafeArray.LockCountOffset, actual.SafeArray.LockCountOffset, "SAFEARRAY cLocks offset must match.");
        CheckEqual(mismatches, "SafeArray.DataOffset", expected.SafeArray.DataOffset, actual.SafeArray.DataOffset, "SAFEARRAY pvData offset must match.");
        CheckEqual(mismatches, "SafeArray.BoundsOffset", expected.SafeArray.BoundsOffset, actual.SafeArray.BoundsOffset, "SAFEARRAY rgsabound offset must match.");
        CheckEqual(mismatches, "SafeArray.BoundSize", expected.SafeArray.BoundSize, actual.SafeArray.BoundSize, "SAFEARRAYBOUND size must match.");
        CheckEqual(mismatches, "SafeArray.BoundCountOffset", expected.SafeArray.BoundCountOffset, actual.SafeArray.BoundCountOffset, "SAFEARRAYBOUND cElements offset must match.");
        CheckEqual(mismatches, "SafeArray.BoundLowerOffset", expected.SafeArray.BoundLowerOffset, actual.SafeArray.BoundLowerOffset, "SAFEARRAYBOUND lLbound offset must match.");
        CheckEqual(mismatches, "SafeArray.BoundsInReverseOfApiOrder", expected.SafeArray.BoundsInReverseOfApiOrder, actual.SafeArray.BoundsInReverseOfApiOrder, "SAFEARRAY bound dimension ordering must match.");
        CheckEqual(mismatches, "SafeArray.VariantElementSize", expected.SafeArray.VariantElementSize, actual.SafeArray.VariantElementSize, "SAFEARRAY VT_VARIANT element size must match.");

        // Allocator pairs
        CheckAllocators(mismatches, expected.Allocators, actual.Allocators);

        // Structural invariants on actual
        CheckSelfInvariants(mismatches, actual);

        return new TargetCompatibilityResult(mismatches);
    }

    private static void CheckEqual<T>(List<TargetDeclarationMismatch> mismatches, string field, T expected, T actual, string reason)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            mismatches.Add(new TargetDeclarationMismatch(field, expected?.ToString() ?? "<null>", actual?.ToString() ?? "<null>", reason));
        }
    }

    private static void CheckReservedWords(List<TargetDeclarationMismatch> mismatches, IReadOnlyList<int> expected, IReadOnlyList<int> actual)
    {
        if (expected.Count != actual.Count || !expected.SequenceEqual(actual))
        {
            mismatches.Add(new TargetDeclarationMismatch(
                "Variant.ReservedWordOffsets",
                $"[{string.Join(", ", expected)}]",
                $"[{string.Join(", ", actual)}]",
                "VARIANT reserved header word offsets must match."));
        }
    }

    private static void CheckAllocators(List<TargetDeclarationMismatch> mismatches, IReadOnlyList<AllocatorPair> expected, IReadOnlyList<AllocatorPair> actual)
    {
        Dictionary<string, AllocatorPair> actualByResource = new(StringComparer.Ordinal);
        foreach (AllocatorPair pair in actual)
        {
            if (!actualByResource.TryAdd(pair.Resource, pair))
            {
                mismatches.Add(new TargetDeclarationMismatch(
                    $"Allocators[{pair.Resource}]",
                    "unique resource entry",
                    "duplicate resource entry",
                    "Actual declaration defines duplicate allocator entries for the same resource."));
            }
        }

        HashSet<string> expectedResources = new(StringComparer.Ordinal);
        foreach (AllocatorPair exp in expected)
        {
            expectedResources.Add(exp.Resource);
            if (!actualByResource.TryGetValue(exp.Resource, out AllocatorPair? act))
            {
                mismatches.Add(new TargetDeclarationMismatch(
                    $"Allocators[{exp.Resource}]",
                    $"{exp.Allocate} / {exp.Free}",
                    "<missing>",
                    "Required allocator pair is missing."));
                continue;
            }

            if (!string.Equals(exp.Allocate, act.Allocate, StringComparison.Ordinal) ||
                !string.Equals(exp.Free, act.Free, StringComparison.Ordinal))
            {
                mismatches.Add(new TargetDeclarationMismatch(
                    $"Allocators[{exp.Resource}]",
                    $"{exp.Allocate} / {exp.Free}",
                    $"{act.Allocate} / {act.Free}",
                    "Allocator/free pair must match before pointers cross the boundary."));
            }
        }

        foreach (AllocatorPair act in actual)
        {
            if (!expectedResources.Contains(act.Resource))
            {
                mismatches.Add(new TargetDeclarationMismatch(
                    $"Allocators[{act.Resource}]",
                    "<absent>",
                    $"{act.Allocate} / {act.Free}",
                    "Unexpected allocator resource family in actual declaration."));
            }
        }
    }

    private static void CheckSelfInvariants(List<TargetDeclarationMismatch> mismatches, TargetDeclaration actual)
    {
        if (actual.PointerSize is not (4 or 8))
        {
            mismatches.Add(new TargetDeclarationMismatch(nameof(TargetDeclaration.PointerSize), "4 or 8", actual.PointerSize.ToString(), "Target pointer size must be 4 (ILP32) or 8 (LP64/LLP64)."));
        }

        if (actual.Variant.Size <= 0)
        {
            mismatches.Add(new TargetDeclarationMismatch("Variant.Size", "> 0", actual.Variant.Size.ToString(), "VARIANT size must be positive."));
        }

        if (actual.Variant.Alignment <= 0 || (actual.Variant.Alignment & (actual.Variant.Alignment - 1)) != 0)
        {
            mismatches.Add(new TargetDeclarationMismatch("Variant.Alignment", "positive power of two", actual.Variant.Alignment.ToString(), "VARIANT alignment must be a positive power of two (II-02 §2)."));
        }

        if (actual.Variant.ArrayStride < actual.Variant.Size)
        {
            mismatches.Add(new TargetDeclarationMismatch("Variant.ArrayStride", $">= {actual.Variant.Size}", actual.Variant.ArrayStride.ToString(), "VARIANT array stride cannot be smaller than VARIANT size."));
        }

        long tagStart = actual.Variant.TagOffset;
        long tagSize = actual.Variant.TagSize;
        long tagEnd = tagStart + tagSize;
        if (tagStart < 0 || tagSize <= 0 || tagEnd > actual.Variant.Size)
        {
            mismatches.Add(new TargetDeclarationMismatch("Variant.TagOffset", $"within [0, {actual.Variant.Size}) with positive TagSize", $"[{tagStart}, {tagEnd})", "VARIANT tag must occupy a positive byte span within VARIANT (II-02 §2)."));
        }

        if (actual.Variant.PayloadOffset < 0 || actual.Variant.PayloadOffset < tagEnd || actual.Variant.PayloadOffset >= actual.Variant.Size)
        {
            mismatches.Add(new TargetDeclarationMismatch("Variant.PayloadOffset", $"[{tagEnd}, {actual.Variant.Size})", actual.Variant.PayloadOffset.ToString(), "VARIANT payload must begin at or after TagOffset + TagSize and within VARIANT (II-02 §2)."));
        }

        const long ReservedWordSize = 2;
        long payloadStart = actual.Variant.PayloadOffset;
        long payloadLength = Math.Max(0L, (long)actual.Variant.Size - payloadStart);
        for (int i = 0; i < actual.Variant.ReservedWordOffsets.Count; i++)
        {
            long wordStart = actual.Variant.ReservedWordOffsets[i];
            long wordEnd = wordStart + ReservedWordSize;
            if (wordStart < 0 || wordEnd > actual.Variant.Size)
            {
                mismatches.Add(new TargetDeclarationMismatch("Variant.ReservedWordOffsets", $"within [0, {actual.Variant.Size})", wordStart.ToString(), "VARIANT reserved header words must lie within VARIANT storage (II-02 §2)."));
                continue;
            }

            if (RangesOverlap(wordStart, ReservedWordSize, tagStart, tagSize))
            {
                mismatches.Add(new TargetDeclarationMismatch("Variant.ReservedWordOffsets", $"disjoint from Tag [{tagStart}, {tagEnd})", $"[{wordStart}, {wordEnd})", "VARIANT reserved header words cannot overlap the VARIANT tag (II-02 §2)."));
            }

            if (RangesOverlap(wordStart, ReservedWordSize, payloadStart, payloadLength))
            {
                mismatches.Add(new TargetDeclarationMismatch("Variant.ReservedWordOffsets", $"disjoint from Payload [{payloadStart}, {actual.Variant.Size})", $"[{wordStart}, {wordEnd})", "VARIANT reserved header words cannot overlap the VARIANT payload (II-02 §2)."));
            }

            for (int j = i + 1; j < actual.Variant.ReservedWordOffsets.Count; j++)
            {
                long otherStart = actual.Variant.ReservedWordOffsets[j];
                if (RangesOverlap(wordStart, ReservedWordSize, otherStart, ReservedWordSize))
                {
                    mismatches.Add(new TargetDeclarationMismatch("Variant.ReservedWordOffsets", "pairwise disjoint 2-byte reserved words", $"[{wordStart}, {wordEnd}) vs [{otherStart}, {otherStart + ReservedWordSize})", "VARIANT reserved header words cannot overlap each other (II-02 §2)."));
                }
            }
        }

        long rp0 = actual.Variant.RecordPointer0Offset;
        long rp1 = actual.Variant.RecordPointer1Offset;
        long ptrSize = actual.PointerSize;
        if (rp0 < payloadStart ||
            rp0 < tagEnd ||
            rp1 < rp0 + ptrSize ||
            rp1 + ptrSize > actual.Variant.Size)
        {
            mismatches.Add(new TargetDeclarationMismatch("Variant.RecordPointerOffsets", $"fit two {actual.PointerSize}-byte pointers within [{payloadStart}, {actual.Variant.Size})", $"({actual.Variant.RecordPointer0Offset}, {actual.Variant.RecordPointer1Offset})", "VARIANT record arm must hold two non-overlapping target pointers inside the VARIANT payload (II-02 §2)."));
        }

        if (actual.Decimal.Size <= 0 || actual.Decimal.Size > actual.Variant.Size)
        {
            mismatches.Add(new TargetDeclarationMismatch("Decimal.Size", $"(0, {actual.Variant.Size}]", actual.Decimal.Size.ToString(), "DECIMAL overlay must have positive size and fit inside VARIANT storage."));
        }

        CheckDecimalField(mismatches, "Decimal.ScaleOffset", actual.Decimal.ScaleOffset, 1, actual.Decimal.Size, tagStart, tagSize);
        CheckDecimalField(mismatches, "Decimal.SignOffset", actual.Decimal.SignOffset, 1, actual.Decimal.Size, tagStart, tagSize);
        CheckDecimalField(mismatches, "Decimal.High32Offset", actual.Decimal.High32Offset, 4, actual.Decimal.Size, tagStart, tagSize);
        CheckDecimalField(mismatches, "Decimal.Low64Offset", actual.Decimal.Low64Offset, 8, actual.Decimal.Size, tagStart, tagSize);

        (string Name, long Start, long Length)[] decimalFields =
        [
            ("Decimal.ScaleOffset", actual.Decimal.ScaleOffset, 1),
            ("Decimal.SignOffset", actual.Decimal.SignOffset, 1),
            ("Decimal.High32Offset", actual.Decimal.High32Offset, 4),
            ("Decimal.Low64Offset", actual.Decimal.Low64Offset, 8),
        ];
        for (int i = 0; i < decimalFields.Length; i++)
        {
            for (int j = i + 1; j < decimalFields.Length; j++)
            {
                if (RangesOverlap(decimalFields[i].Start, decimalFields[i].Length, decimalFields[j].Start, decimalFields[j].Length))
                {
                    mismatches.Add(new TargetDeclarationMismatch(
                        decimalFields[i].Name,
                        $"disjoint from {decimalFields[j].Name} [{decimalFields[j].Start}, {decimalFields[j].Start + decimalFields[j].Length})",
                        $"[{decimalFields[i].Start}, {decimalFields[i].Start + decimalFields[i].Length})",
                        "DECIMAL fields cannot overlap each other inside the DECIMAL overlay (II-02 §2)."));
                }
            }
        }

        if (actual.SafeArray.VariantElementSize != actual.Variant.ArrayStride)
        {
            mismatches.Add(new TargetDeclarationMismatch("SafeArray.VariantElementSize", actual.Variant.ArrayStride.ToString(), actual.SafeArray.VariantElementSize.ToString(), "SAFEARRAY VT_VARIANT element size must equal VARIANT array stride."));
        }

        if ((long)actual.SafeArray.DataOffset < 0 || (long)actual.SafeArray.DataOffset + ptrSize > actual.SafeArray.BoundsOffset)
        {
            mismatches.Add(new TargetDeclarationMismatch("SafeArray.BoundsOffset", $">= {(long)actual.SafeArray.DataOffset + ptrSize}", actual.SafeArray.BoundsOffset.ToString(), "SAFEARRAY bounds array cannot overlap pvData."));
        }
    }

    private static void CheckDecimalField(
        List<TargetDeclarationMismatch> mismatches,
        string fieldName,
        int offset,
        int length,
        int decimalSize,
        long tagStart,
        long tagSize)
    {
        long start = offset;
        long end = start + length;
        if (start < 0 || end > decimalSize)
        {
            mismatches.Add(new TargetDeclarationMismatch(fieldName, $"within [0, {decimalSize}]", $"[{start}, {end})", $"{fieldName} must fit within Decimal.Size (II-02 §2)."));
        }

        if (RangesOverlap(start, length, tagStart, tagSize))
        {
            mismatches.Add(new TargetDeclarationMismatch(fieldName, $"disjoint from Variant.Tag [{tagStart}, {tagStart + tagSize})", $"[{start}, {end})", $"{fieldName} cannot overlap Variant.TagOffset..Variant.TagOffset + Variant.TagSize (II-02 §2)."));
        }
    }

    private static bool RangesOverlap(long aStart, long aLength, long bStart, long bLength) =>
        aLength > 0 && bLength > 0 && aStart < bStart + bLength && bStart < aStart + aLength;
}