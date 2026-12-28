using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Portable;

namespace CalcDb.Values.Tests;

/// <summary>
/// Verification suite for <c>W-02/wasm-variant-abi</c> (<c>H-06</c>, <c>II-02 §2</c>, <c>II-13 §6 F-142</c>,
/// <c>II-14 §1</c>): proves exact 16-byte <see cref="Wasm32Variant"/> layout, 24-byte ILP32 <see cref="Wasm32SafeArray"/>
/// descriptor layout, lossless bidirectional packing/unpacking across every <see cref="VarType"/>, consecutive 16-byte
/// array strides, 4-byte pointer strides, deterministic arena ownership cleanup, and clean refusal on 64-bit address overflow.
/// </summary>
public sealed unsafe class Wasm32Ilp32AbiTests
{
    private static readonly TargetDeclaration Wasm = TargetDeclarations.Wasm32Ilp32;

    [Fact]
    public void Struct_sizes_and_offsets_match_Wasm32Ilp32_declaration_and_preserve_24_byte_NativeVariant()
    {
        // Keep 24-byte x64/LP64 NativeVariant completely intact.
        Assert.Equal(24, Unsafe.SizeOf<NativeVariant>());

        // True 16-byte wasm32-ilp32 VARIANT and 24-byte ILP32 SAFEARRAY (16-byte header + 8-byte inline bound).
        Assert.Equal(16, Unsafe.SizeOf<Wasm32Variant>());
        Assert.Equal(16, Unsafe.SizeOf<Wasm32Decimal>());
        Assert.Equal(8, Unsafe.SizeOf<Wasm32Record>());
        Assert.Equal(16, Unsafe.SizeOf<Wasm32SafeArrayHeader>());
        Assert.Equal(24, Unsafe.SizeOf<Wasm32SafeArray>());
        Assert.Equal(8, Unsafe.SizeOf<Wasm32SafeArrayBound>());

        // Exact Wasm32Variant field offsets.
        Assert.Equal(0, (int)Marshal.OffsetOf<Wasm32Variant>(nameof(Wasm32Variant.Vt)));
        Assert.Equal(2, (int)Marshal.OffsetOf<Wasm32Variant>(nameof(Wasm32Variant.Reserved1)));
        Assert.Equal(4, (int)Marshal.OffsetOf<Wasm32Variant>(nameof(Wasm32Variant.Reserved2)));
        Assert.Equal(6, (int)Marshal.OffsetOf<Wasm32Variant>(nameof(Wasm32Variant.Reserved3)));
        Assert.Equal(8, (int)Marshal.OffsetOf<Wasm32Variant>(nameof(Wasm32Variant.Int8)));
        Assert.Equal(8, (int)Marshal.OffsetOf<Wasm32Variant>(nameof(Wasm32Variant.UInt8)));
        Assert.Equal(8, (int)Marshal.OffsetOf<Wasm32Variant>(nameof(Wasm32Variant.Int16)));
        Assert.Equal(8, (int)Marshal.OffsetOf<Wasm32Variant>(nameof(Wasm32Variant.UInt16)));
        Assert.Equal(8, (int)Marshal.OffsetOf<Wasm32Variant>(nameof(Wasm32Variant.Int32)));
        Assert.Equal(8, (int)Marshal.OffsetOf<Wasm32Variant>(nameof(Wasm32Variant.UInt32)));
        Assert.Equal(8, (int)Marshal.OffsetOf<Wasm32Variant>(nameof(Wasm32Variant.Int64)));
        Assert.Equal(8, (int)Marshal.OffsetOf<Wasm32Variant>(nameof(Wasm32Variant.UInt64)));
        Assert.Equal(8, (int)Marshal.OffsetOf<Wasm32Variant>(nameof(Wasm32Variant.Single)));
        Assert.Equal(8, (int)Marshal.OffsetOf<Wasm32Variant>(nameof(Wasm32Variant.Double)));
        Assert.Equal(8, (int)Marshal.OffsetOf<Wasm32Variant>(nameof(Wasm32Variant.Currency)));
        Assert.Equal(8, (int)Marshal.OffsetOf<Wasm32Variant>(nameof(Wasm32Variant.Date)));
        Assert.Equal(8, (int)Marshal.OffsetOf<Wasm32Variant>(nameof(Wasm32Variant.Pointer32)));
        Assert.Equal(8, (int)Marshal.OffsetOf<Wasm32Variant>(nameof(Wasm32Variant.Record)));
        Assert.Equal(0, (int)Marshal.OffsetOf<Wasm32Variant>(nameof(Wasm32Variant.Decimal)));

        // Exact Wasm32Record pointer pair offsets inside Wasm32Variant (8 and 12).
        int recBase = (int)Marshal.OffsetOf<Wasm32Variant>(nameof(Wasm32Variant.Record));
        Assert.Equal(8, recBase + (int)Marshal.OffsetOf<Wasm32Record>(nameof(Wasm32Record.PvRecord)));
        Assert.Equal(12, recBase + (int)Marshal.OffsetOf<Wasm32Record>(nameof(Wasm32Record.PRecInfo)));

        // Exact Wasm32Decimal overlay offsets.
        Assert.Equal(0, (int)Marshal.OffsetOf<Wasm32Decimal>(nameof(Wasm32Decimal.ReservedVt)));
        Assert.Equal(2, (int)Marshal.OffsetOf<Wasm32Decimal>(nameof(Wasm32Decimal.Scale)));
        Assert.Equal(3, (int)Marshal.OffsetOf<Wasm32Decimal>(nameof(Wasm32Decimal.Sign)));
        Assert.Equal(4, (int)Marshal.OffsetOf<Wasm32Decimal>(nameof(Wasm32Decimal.Hi32)));
        Assert.Equal(8, (int)Marshal.OffsetOf<Wasm32Decimal>(nameof(Wasm32Decimal.Lo32)));
        Assert.Equal(12, (int)Marshal.OffsetOf<Wasm32Decimal>(nameof(Wasm32Decimal.Mid32)));
        Assert.Equal(8, (int)Marshal.OffsetOf<Wasm32Decimal>(nameof(Wasm32Decimal.Lo64)));

        // Exact Wasm32SafeArray ILP32 offsets (pvData @12, rgsabound[0] @16).
        Assert.Equal(0, (int)Marshal.OffsetOf<Wasm32SafeArray>(nameof(Wasm32SafeArray.Dims)));
        Assert.Equal(2, (int)Marshal.OffsetOf<Wasm32SafeArray>(nameof(Wasm32SafeArray.Features)));
        Assert.Equal(4, (int)Marshal.OffsetOf<Wasm32SafeArray>(nameof(Wasm32SafeArray.ElementSize)));
        Assert.Equal(8, (int)Marshal.OffsetOf<Wasm32SafeArray>(nameof(Wasm32SafeArray.Locks)));
        Assert.Equal(12, (int)Marshal.OffsetOf<Wasm32SafeArray>(nameof(Wasm32SafeArray.DataPointer32)));
        Assert.Equal(16, (int)Marshal.OffsetOf<Wasm32SafeArray>(nameof(Wasm32SafeArray.FirstBound)));
        Assert.Equal(0, (int)Marshal.OffsetOf<Wasm32SafeArrayBound>(nameof(Wasm32SafeArrayBound.Count)));
        Assert.Equal(4, (int)Marshal.OffsetOf<Wasm32SafeArrayBound>(nameof(Wasm32SafeArrayBound.Lower)));

        // Live struct layout matches TargetDeclarations.Wasm32Ilp32 and rejects 64-bit targets.
        Assert.True(Wasm32Abi.VerifyTargetDeclaration(Wasm).IsCompatible);
        Assert.False(Wasm32Abi.VerifyTargetDeclaration(TargetDeclarations.WindowsX64).IsCompatible);
        Assert.False(Wasm32Abi.VerifyTargetDeclaration(TargetDeclarations.PortableNativeLp64).IsCompatible);
    }

    [Fact]
    public void SafeArray_element_size_table_matches_ILP32_widths()
    {
        Assert.Equal(1, Wasm32Abi.GetSafeArrayElementSize(VarType.I1));
        Assert.Equal(1, Wasm32Abi.GetSafeArrayElementSize(VarType.UI1));

        Assert.Equal(2, Wasm32Abi.GetSafeArrayElementSize(VarType.I2));
        Assert.Equal(2, Wasm32Abi.GetSafeArrayElementSize(VarType.UI2));
        Assert.Equal(2, Wasm32Abi.GetSafeArrayElementSize(VarType.Bool));

        Assert.Equal(4, Wasm32Abi.GetSafeArrayElementSize(VarType.I4));
        Assert.Equal(4, Wasm32Abi.GetSafeArrayElementSize(VarType.UI4));
        Assert.Equal(4, Wasm32Abi.GetSafeArrayElementSize(VarType.R4));
        Assert.Equal(4, Wasm32Abi.GetSafeArrayElementSize(VarType.Error));
        Assert.Equal(4, Wasm32Abi.GetSafeArrayElementSize(VarType.Int));
        Assert.Equal(4, Wasm32Abi.GetSafeArrayElementSize(VarType.UInt));

        // 4-byte ILP32 pointers (not 8-byte x64 pointers!).
        Assert.Equal(4, Wasm32Abi.GetSafeArrayElementSize(VarType.Bstr));
        Assert.Equal(4, Wasm32Abi.GetSafeArrayElementSize(VarType.Dispatch));
        Assert.Equal(4, Wasm32Abi.GetSafeArrayElementSize(VarType.Unknown));

        Assert.Equal(8, Wasm32Abi.GetSafeArrayElementSize(VarType.I8));
        Assert.Equal(8, Wasm32Abi.GetSafeArrayElementSize(VarType.UI8));
        Assert.Equal(8, Wasm32Abi.GetSafeArrayElementSize(VarType.R8));
        Assert.Equal(8, Wasm32Abi.GetSafeArrayElementSize(VarType.Currency));
        Assert.Equal(8, Wasm32Abi.GetSafeArrayElementSize(VarType.Date));

        // 16-byte ILP32 VARIANT and 16-byte DECIMAL.
        Assert.Equal(16, Wasm32Abi.GetSafeArrayElementSize(VarType.Variant));
        Assert.Equal(16, Wasm32Abi.GetSafeArrayElementSize(VarType.Decimal));

        // Unsupported element types return 0.
        Assert.Equal(0, Wasm32Abi.GetSafeArrayElementSize(VarType.Empty));
        Assert.Equal(0, Wasm32Abi.GetSafeArrayElementSize(VarType.Null));
        Assert.Equal(0, Wasm32Abi.GetSafeArrayElementSize(VarType.Record));
        Assert.Equal(0, Wasm32Abi.GetSafeArrayElementSize(VarType.ByRef | VarType.I4));
        Assert.Equal(0, Wasm32Abi.GetSafeArrayElementSize(VarType.Array | VarType.I4));
    }

    [Fact]
    public void All_scalar_types_and_full_96_bit_VT_DECIMAL_round_trip_losslessly()
    {
        Span<byte> buf = stackalloc byte[16];

        NativeVariant MakeScalar(VarType vt, long payload)
        {
            NativeVariant v = default;
            v.Vt = (ushort)vt;
            v.Int64 = payload;
            return v;
        }

        NativeVariant[] scalars =
        [
            MakeScalar(VarType.Empty, 0),
            MakeScalar(VarType.Null, 0),
            MakeScalar(VarType.I1, unchecked((byte)(sbyte)-42)),
            MakeScalar(VarType.UI1, 250),
            MakeScalar(VarType.I2, unchecked((ushort)(short)-12345)),
            MakeScalar(VarType.UI2, 54321),
            MakeScalar(VarType.Bool, unchecked((ushort)(short)-1)),
            MakeScalar(VarType.I4, unchecked((uint)-987654321)),
            MakeScalar(VarType.UI4, 0xDEAD_BEEFu),
            MakeScalar(VarType.Error, unchecked((uint)PortableHResults.DISP_E_PARAMNOTFOUND)),
            MakeScalar(VarType.Int, unchecked((uint)-77)),
            MakeScalar(VarType.UInt, 0xCAFE_BABEu),
            MakeScalar(VarType.R4, BitConverter.SingleToUInt32Bits(-3.25f)),
            MakeScalar(VarType.I8, long.MinValue + 12345),
            MakeScalar(VarType.UI8, unchecked((long)ulong.MaxValue - 77)),
            MakeScalar(VarType.R8, BitConverter.DoubleToInt64Bits(Math.PI)),
            MakeScalar(VarType.Currency, -922337203685477_5800L),
            MakeScalar(VarType.Date, BitConverter.DoubleToInt64Bits(45678.75)),
        ];

        foreach (NativeVariant expected in scalars)
        {
            buf.Fill(0xAA);
            Assert.True(Wasm32Abi.TryWriteVariant(in expected, buf, null, out int writeHr), $"Write failed for {expected.Type}: 0x{writeHr:X8}");
            Assert.Equal(PortableHResults.S_OK, writeHr);
            Assert.Equal(expected.Vt, BitConverter.ToUInt16(buf[..2]));

            Assert.True(Wasm32Abi.TryReadVariant(buf, out NativeVariant actual, null, out int readHr), $"Read failed for {expected.Type}: 0x{readHr:X8}");
            Assert.Equal(PortableHResults.S_OK, readHr);
            Assert.Equal(expected.Vt, actual.Vt);
            Assert.Equal(expected.Int64, actual.Int64);
            Assert.Equal(0, actual.Pointer2);
        }

        // Full 96-bit VT_DECIMAL with nonzero Hi32, Mid32, Lo32, negative sign 0x80, scale 6 and scale 28.
        DecimalValue[] decimals =
        [
            DecimalValue.FromDecimal(-79228162514264337593543.950335m),
            new DecimalValue(Scale: 28, Negative: true, High32: 0xFFFF_FFFFu, Low64: 0xFFFF_FFFF_FFFF_FFFFUL),
            new DecimalValue(Scale: 0, Negative: false, High32: 0x1234_5678u, Low64: 0x9ABC_DEF0_1122_3344UL),
        ];

        foreach (DecimalValue dv in decimals)
        {
            NativeVariant srcDec = OwnedVariant.DecimalCell(dv);
            buf.Fill(0x55);
            Assert.True(Wasm32Abi.TryWriteVariant(in srcDec, buf, null, out int wHr));
            Assert.Equal(PortableHResults.S_OK, wHr);

            // Inspect raw bytes at declared DECIMAL overlay offsets.
            Assert.Equal((ushort)VarType.Decimal, BitConverter.ToUInt16(buf[..2]));
            Assert.Equal(dv.Scale, buf[2]);
            Assert.Equal(dv.Negative ? (byte)0x80 : (byte)0, buf[3]);
            Assert.Equal(dv.High32, BitConverter.ToUInt32(buf.Slice(4, 4)));
            Assert.Equal((uint)dv.Low64, BitConverter.ToUInt32(buf.Slice(8, 4)));
            Assert.Equal((uint)(dv.Low64 >> 32), BitConverter.ToUInt32(buf.Slice(12, 4)));

            Assert.True(Wasm32Abi.TryReadVariant(buf, out NativeVariant rtDec, null, out int rHr));
            Assert.Equal(PortableHResults.S_OK, rHr);
            Assert.Equal(VarType.Decimal, rtDec.Type);
            Wasm32Variant repacked = MemoryMarshal.Read<Wasm32Variant>(buf);
            Assert.Equal(dv, repacked.Decimal.ToDecimalValue());
            Assert.Equal(new ReadOnlySpan<byte>(&srcDec, 16).ToArray(), new ReadOnlySpan<byte>(&rtDec, 16).ToArray());
        }

        // Invalid DECIMAL (scale > 28 or bad sign byte) is cleanly refused with E_INVALIDARG.
        NativeVariant badScale = default;
        byte* badPtr = (byte*)&badScale;
        badScale.Vt = (ushort)VarType.Decimal;
        badPtr[2] = 29;
        Assert.False(Wasm32Abi.TryWriteVariant(in badScale, buf, null, out int badScaleHr));
        Assert.Equal(PortableHResults.E_INVALIDARG, badScaleHr);

        badPtr[2] = 2;
        badPtr[3] = 0x01;
        Assert.False(Wasm32Abi.TryWriteVariant(in badScale, buf, null, out int badSignHr));
        Assert.Equal(PortableHResults.E_INVALIDARG, badSignHr);
    }

    [Fact]
    public void Consecutive_16_byte_variant_array_packing_and_partial_failure_rollback()
    {
        using Wasm32LinearPointerArena arena = new();
        using OwnedVariant bstr = OwnedVariant.FromText("wasm-stride");
        NativeVariant[] source =
        [
            new() { Vt = (ushort)VarType.I4, Int64 = 101 },
            *bstr.Pointer,
            OwnedVariant.DecimalCell(DecimalValue.FromDecimal(-12345678901234567890.123456m)),
            new() { Vt = (ushort)VarType.R8, Double = 42.5 },
        ];

        byte[] packedBytes = new byte[source.Length * 16];
        Assert.True(Wasm32Abi.TryWriteVariantArray(source, packedBytes, arena, out int writeHr));
        Assert.Equal(PortableHResults.S_OK, writeHr);
        Assert.Equal(1, arena.LiveHandleCount);

        // Verify exact 16-byte stride at 0, 16, 32, 48.
        Assert.Equal((ushort)VarType.I4, BitConverter.ToUInt16(packedBytes, 0));
        Assert.Equal(101, BitConverter.ToInt32(packedBytes, 8));
        Assert.Equal((ushort)VarType.Bstr, BitConverter.ToUInt16(packedBytes, 16));
        uint bstrPtr32 = BitConverter.ToUInt32(packedBytes, 24);
        Assert.NotEqual(0u, bstrPtr32);
        Assert.Equal((ushort)VarType.Decimal, BitConverter.ToUInt16(packedBytes, 32));
        Assert.Equal((ushort)VarType.R8, BitConverter.ToUInt16(packedBytes, 48));
        Assert.Equal(42.5, BitConverter.ToDouble(packedBytes, 56));

        NativeVariant[] unpacked = new NativeVariant[source.Length];
        Assert.True(Wasm32Abi.TryReadVariantArray(packedBytes, unpacked, arena, out int readHr));
        Assert.Equal(PortableHResults.S_OK, readHr);
        Assert.Equal(101, unchecked((int)unpacked[0].Int64));
        Assert.Equal(bstr.Pointer->Pointer, unpacked[1].Pointer);
        Assert.Equal(42.5, unpacked[3].Double);

        // Partial-failure rollback: element 0 maps a BSTR, element 1 has invalid VarType -> element 0 handle MUST roll back.
        using Wasm32LinearPointerArena rollbackArena = new();
        NativeVariant[] failingBatch =
        [
            *bstr.Pointer,
            new() { Vt = 0x00FF },
        ];
        byte[] failBuf = new byte[32];
        Assert.False(Wasm32Abi.TryWriteVariantArray(failingBatch, failBuf, rollbackArena, out int failHr));
        Assert.Equal(PortableHResults.DISP_E_BADVARTYPE, failHr);
        Assert.Equal(0, rollbackArena.LiveHandleCount);
        Assert.Equal(1, rollbackArena.ReleasedHandleCount);
    }

    [Fact]
    public void SafeArray_descriptor_VT_ARRAY_VT_VARIANT_16B_and_VT_ARRAY_VT_BSTR_4B_round_trip()
    {
        // 1. Multi-dimensional descriptor write/read at exact ILP32 offsets (pvData @12, reversed rgsabound @16).
        Wasm32SafeArrayHeader hdr = new()
        {
            Dims = 2,
            Features = 0x0880, // FADF_HAVEVARTYPE | FADF_VARIANT
            ElementSize = (uint)Wasm32Abi.GetSafeArrayElementSize(VarType.Variant),
            Locks = 1,
            DataPointer32 = 0x0020_4000u,
        };
        Wasm32SafeArrayBound[] apiBounds = [new(2, -1), new(3, 4)];
        byte[] descBytes = new byte[Wasm32Abi.GetSafeArrayDescriptorByteSize(2)];
        Assert.Equal(32, descBytes.Length);
        Assert.True(Wasm32Abi.TryWriteSafeArrayDescriptor(in hdr, apiBounds, descBytes, out int dWriteHr));
        Assert.Equal(PortableHResults.S_OK, dWriteHr);

        // Verify raw ILP32 descriptor byte offsets directly.
        Assert.Equal((ushort)2, BitConverter.ToUInt16(descBytes, 0));
        Assert.Equal((ushort)0x0880, BitConverter.ToUInt16(descBytes, 2));
        Assert.Equal(16u, BitConverter.ToUInt32(descBytes, 4));
        Assert.Equal(1u, BitConverter.ToUInt32(descBytes, 8));
        Assert.Equal(0x0020_4000u, BitConverter.ToUInt32(descBytes, 12));
        // Reversed bounds: rightmost API dim (3, 4) at offset 16, leftmost API dim (2, -1) at offset 24.
        Assert.Equal(3u, BitConverter.ToUInt32(descBytes, 16));
        Assert.Equal(4, BitConverter.ToInt32(descBytes, 20));
        Assert.Equal(2u, BitConverter.ToUInt32(descBytes, 24));
        Assert.Equal(-1, BitConverter.ToInt32(descBytes, 28));

        Wasm32SafeArrayBound[] readBounds = new Wasm32SafeArrayBound[2];
        Assert.True(Wasm32Abi.TryReadSafeArrayDescriptor(descBytes, out Wasm32SafeArrayHeader readHdr, readBounds, out int dimsRead, out int dReadHr));
        Assert.Equal(PortableHResults.S_OK, dReadHr);
        Assert.Equal(2, dimsRead);
        Assert.Equal(hdr, readHdr);
        Assert.Equal(apiBounds, readBounds);

        // 2. VT_ARRAY | VT_VARIANT packs at 16-byte stride (not 24-byte x64 stride!) and unpacks losslessly.
        nint srcVarArr = SafeArrays.Create(VarType.Variant, (0, 3));
        nint dstVarArr = SafeArrays.Create(VarType.Variant, (0, 3));
        using Wasm32LinearPointerArena arena = new();
        try
        {
            using OwnedVariant s1 = OwnedVariant.FromText("alpha");
            NativeVariant* p0 = (NativeVariant*)SafeArrays.ElementPointer(srcVarArr, 0);
            p0->Vt = (ushort)VarType.I4;
            *(int*)&p0->Int64 = 777;
            NativeVariant* p1 = (NativeVariant*)SafeArrays.ElementPointer(srcVarArr, 1);
            Assert.Equal(OleAut.S_OK, OleAut.VariantCopy(p1, s1.Pointer));
            NativeVariant* p2 = (NativeVariant*)SafeArrays.ElementPointer(srcVarArr, 2);
            *p2 = OwnedVariant.DecimalCell(DecimalValue.FromDecimal(9876543210.5m));

            byte[] wasmElemBuf = new byte[3 * 16];
            Assert.True(Wasm32Abi.TryWriteSafeArrayElements(srcVarArr, wasmElemBuf, arena, out int written, out int hr));
            Assert.Equal(PortableHResults.S_OK, hr);
            Assert.Equal(48, written); // 3 * 16 bytes!

            Assert.True(Wasm32Abi.TryReadSafeArrayElements(wasmElemBuf, dstVarArr, arena, out int rHr));
            Assert.Equal(PortableHResults.S_OK, rHr);

            NativeVariant* d0 = (NativeVariant*)SafeArrays.ElementPointer(dstVarArr, 0);
            NativeVariant* d1 = (NativeVariant*)SafeArrays.ElementPointer(dstVarArr, 1);
            NativeVariant* d2 = (NativeVariant*)SafeArrays.ElementPointer(dstVarArr, 2);
            Assert.Equal(VarType.I4, d0->Type);
            Assert.Equal(777, *(int*)&d0->Int64);
            Assert.Equal(VarType.Bstr, d1->Type);
            Assert.Equal("alpha", Bstrs.Chars(d1->Pointer).ToString());
            Assert.Equal(VarType.Decimal, d2->Type);
            Assert.Equal(9876543210.5m, OwnedVariant.ReadDecimal(in *d2).ToDecimal());
        }
        finally
        {
            _ = OleAut.SafeArrayDestroy(srcVarArr);
            _ = OleAut.SafeArrayDestroy(dstVarArr);
        }

        // 3. VT_ARRAY | VT_BSTR packs at 4-byte stride (not 8-byte x64 stride!) and unpacks losslessly.
        nint srcBstrArr = SafeArrays.Create(VarType.Bstr, (1, 2));
        nint dstBstrArr = SafeArrays.Create(VarType.Bstr, (1, 2));
        try
        {
            *(nint*)SafeArrays.ElementPointer(srcBstrArr, 1) = Bstrs.FromUnits(5, "first", static (dst, s) => s.AsSpan().CopyTo(dst));
            *(nint*)SafeArrays.ElementPointer(srcBstrArr, 2) = Bstrs.FromUnits(6, "second", static (dst, s) => s.AsSpan().CopyTo(dst));

            byte[] wasmBstrBuf = new byte[2 * 4];
            Assert.True(Wasm32Abi.TryWriteSafeArrayElements(srcBstrArr, wasmBstrBuf, arena, out int bWritten, out int bwHr));
            Assert.Equal(PortableHResults.S_OK, bwHr);
            Assert.Equal(8, bWritten); // 2 * 4 bytes!

            Assert.True(Wasm32Abi.TryReadSafeArrayElements(wasmBstrBuf, dstBstrArr, arena, out int brHr));
            Assert.Equal(PortableHResults.S_OK, brHr);
            Assert.Equal("first", Bstrs.Chars(*(nint*)SafeArrays.ElementPointer(dstBstrArr, 1)).ToString());
            Assert.Equal("second", Bstrs.Chars(*(nint*)SafeArrays.ElementPointer(dstBstrArr, 2)).ToString());
        }
        finally
        {
            _ = OleAut.SafeArrayDestroy(srcBstrArr);
            _ = OleAut.SafeArrayDestroy(dstBstrArr);
        }
    }

    [Fact]
    public void ByRef_4_byte_indirection_Record_and_arena_ownership_cleanup_leave_zero_leaks()
    {
        int freedBstrs = 0;
        int freedRecords = 0;
        Wasm32LinearPointerArena arena = new(
            defaultOwnershipFactory: (kind, ptr) => kind switch
            {
                VarType.Bstr => p => { Interlocked.Increment(ref freedBstrs); OleAut.SysFreeString(p); }
                ,
                VarType.Record => _ => Interlocked.Increment(ref freedRecords),
                _ => null,
            });

        // 1. Owned BSTR tracked and deterministically freed by TryReleaseVariant.
        nint rawBstr = Bstrs.FromUnits(14, "owned-in-arena", static (dst, s) => s.AsSpan().CopyTo(dst));
        NativeVariant bstrVar = new() { Vt = (ushort)VarType.Bstr, Pointer = rawBstr };
        Assert.True(Wasm32Abi.TryPackVariant(in bstrVar, out Wasm32Variant packedBstr, arena, out int hr));
        Assert.Equal(PortableHResults.S_OK, hr);
        Assert.Equal(1, arena.LiveHandleCount);
        Assert.True(Wasm32Abi.TryUnpackVariant(in packedBstr, out NativeVariant resolvedBstr, arena, out _));
        Assert.Equal("owned-in-arena", Bstrs.Chars(resolvedBstr.Pointer).ToString());

        // Mismatched VarType lookup is refused with DISP_E_TYPEMISMATCH.
        Assert.False(arena.TryResolveFromWasm32(packedBstr.Pointer32, VarType.Dispatch, out _, out int mismatchHr));
        Assert.Equal(PortableHResults.DISP_E_TYPEMISMATCH, mismatchHr);

        Assert.True(arena.TryReleaseVariant(ref packedBstr, out int relHr));
        Assert.Equal(PortableHResults.S_OK, relHr);
        Assert.Equal(VarType.Empty, packedBstr.Type);
        Assert.Equal(0, arena.LiveHandleCount);
        Assert.Equal(1, freedBstrs);

        // 2. VT_BYREF | VT_I4 4-byte pointer indirection.
        int targetCell = 1234;
        NativeVariant byRefVar = new()
        {
            Vt = (ushort)(VarType.ByRef | VarType.I4),
            Pointer = (nint)(&targetCell),
        };
        Span<byte> byRefBuf = stackalloc byte[16];
        Assert.True(Wasm32Abi.TryWriteVariant(in byRefVar, byRefBuf, arena, out int brwHr));
        Assert.Equal(PortableHResults.S_OK, brwHr);
        Assert.True(Wasm32Abi.TryReadVariant(byRefBuf, out NativeVariant resolvedByRef, arena, out int brrHr));
        Assert.Equal(PortableHResults.S_OK, brrHr);
        Assert.Equal(VarType.ByRef | VarType.I4, resolvedByRef.Type);
        Assert.Equal(1234, *(int*)resolvedByRef.Pointer);
        *(int*)resolvedByRef.Pointer = 5678;
        Assert.Equal(5678, targetCell);

        // 3. VT_RECORD with PvRecord @8 and PRecInfo @12.
        NativeVariant recVar = new()
        {
            Vt = (ushort)VarType.Record,
            Pointer = unchecked((nint)0x0000_0002_0000_1111L),
            Pointer2 = unchecked((nint)0x0000_0003_0000_2222L),
        };
        Span<byte> recBuf = stackalloc byte[16];
        Assert.True(Wasm32Abi.TryWriteVariant(in recVar, recBuf, arena, out int rwHr));
        Assert.Equal(PortableHResults.S_OK, rwHr);
        Assert.True(Wasm32Abi.TryReadVariant(recBuf, out NativeVariant unpackedRec, arena, out int rrHr));
        Assert.Equal(PortableHResults.S_OK, rrHr);
        Assert.Equal(recVar.Pointer, unpackedRec.Pointer);
        Assert.Equal(recVar.Pointer2, unpackedRec.Pointer2);

        // Dispose releases remaining live handles deterministically with zero leaks.
        arena.Dispose();
        Assert.Equal(0, arena.LiveHandleCount);
        Assert.Equal(1, freedRecords);
        Assert.True(arena.IsDisposed);
    }

    [Fact]
    public void Refuses_64_bit_addresses_exceeding_uint_MaxValue_without_pointer_table()
    {
        Span<byte> buf = stackalloc byte[16];
        nint high64 = unchecked((nint)0x0000_0001_0000_0000L);

        NativeVariant[] overflowCases =
        [
            new() { Vt = (ushort)VarType.Bstr, Pointer = high64 },
            new() { Vt = (ushort)VarType.Dispatch, Pointer = high64 },
            new() { Vt = (ushort)VarType.Unknown, Pointer = high64 },
            new() { Vt = (ushort)(VarType.ByRef | VarType.I4), Pointer = high64 },
            new() { Vt = (ushort)(VarType.Array | VarType.I4), Pointer = high64 },
            new() { Vt = (ushort)VarType.Record, Pointer = high64, Pointer2 = 0x1000 },
            new() { Vt = (ushort)VarType.Record, Pointer = 0x1000, Pointer2 = high64 },
        ];

        foreach (NativeVariant overflowVar in overflowCases)
        {
            Assert.False(Wasm32Abi.TryWriteVariant(in overflowVar, buf, pointerTable: null, out int hr));
            Assert.Equal(PortableHResults.DISP_E_OVERFLOW, hr);
        }

        // Direct 32-bit address (<= uint.MaxValue) is admitted when pointerTable is null.
        NativeVariant low32 = new() { Vt = (ushort)(VarType.ByRef | VarType.I4), Pointer = unchecked((nint)0xFFFF_FFF0u) };
        Assert.True(Wasm32Abi.TryWriteVariant(in low32, buf, pointerTable: null, out int okHr));
        Assert.Equal(PortableHResults.S_OK, okHr);
        Assert.Equal(0xFFFF_FFF0u, BitConverter.ToUInt32(buf.Slice(8, 4)));

        // Short buffer and bad VarType are cleanly refused.
        Assert.False(Wasm32Abi.TryWriteVariant(in low32, buf[..15], null, out int shortHr));
        Assert.Equal(PortableHResults.E_INVALIDARG, shortHr);
        NativeVariant badVt = new() { Vt = 0x00FF };
        Assert.False(Wasm32Abi.TryWriteVariant(in badVt, buf, null, out int badHr));
        Assert.Equal(PortableHResults.DISP_E_BADVARTYPE, badHr);
    }

    [Fact]
    public void PortableDispatch_wires_Wasm32Ilp32_sizes_strides_and_call_frame_marshaling()
    {
        Assert.Equal(16, PortableDispatchCoordinator.GetVariantSizeForTarget(Wasm));
        Assert.Equal(4, PortableDispatchCoordinator.GetPointerStrideForTarget(Wasm));
        Assert.Equal(24, PortableDispatchCoordinator.GetVariantSizeForTarget(TargetDeclarations.WindowsX64));
        Assert.Equal(8, PortableDispatchCoordinator.GetPointerStrideForTarget(TargetDeclarations.WindowsX64));

        // Build a Wasm32Ilp32 PortableTypeLibrary and verify PortableDispatchCoordinator validates live ABI layout
        // and marshals call-frame arguments into 16-byte Wasm32Variant slots.
        Guid libId = Guid.NewGuid();
        Guid ifaceId = Guid.NewGuid();
        PortableServiceResult<PortableTypeLibrary> libRes = PortableTypeLibrary.Create(
            libId,
            "WasmAbiTestLib",
            Wasm,
            Wasm,
            [
                new PortableTypeDescriptor
                {
                    TypeId = ifaceId,
                    Name = "IWasmTarget",
                    Kind = PortableTypeKind.Dispatch,
                    Members =
                    [
                        new PortableMemberDescriptor
                        {
                            DispId = 1,
                            Name = "Pair",
                            InvokeKind = PortableInvokeKind.Method,
                            ReturnType = VarType.I4,
                            Parameters =
                            [
                                new PortableParameterDescriptor { Name = "a", Ordinal = 0, DeclaredType = VarType.I4 },
                                new PortableParameterDescriptor { Name = "b", Ordinal = 1, DeclaredType = VarType.Bstr },
                            ],
                        },
                    ],
                },
            ]);
        Assert.True(libRes.Succeeded, libRes.Failure?.Message);
        PortableTypeLibrary lib = libRes.Value!;
        Assert.True(lib.TryGetTypeInfo(ifaceId, out PortableTypeInfo? typeInfo) && typeInfo is not null);
        DomainParticipantContext domain = new(
            new ProgramGenerationId(1),
            new MemoryDomainId("wasm-mem"),
            new CallDomainId("wasm-call"),
            new AllocatorDomainDescriptor("wasm-bstr", "wasm-sa", "wasm-task", "wasm-int"));

        PortableDispatchCoordinator coordinator = new(typeInfo!, domain, Wasm);
        using OwnedVariant arg0 = OwnedVariant.FromInt32(42);
        using OwnedVariant arg1 = OwnedVariant.FromText("hello-wasm");
        using Wasm32LinearPointerArena arena = new();
        byte[] marshaled = new byte[32];

        using PortableDispatchInvokeResult res = coordinator.Invoke(
            dispId: 1,
            PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([
                PortableDispatchArgument.FromValue(arg0),
                PortableDispatchArgument.FromValue(arg1),
            ]),
            lcid: 1033,
            budget: new AllocationBudget(1024 * 64),
            handler: frame =>
            {
                Assert.True(frame.TryMarshalArgumentsToWasm32(marshaled, arena, out int bytesWritten, out int mHr));
                Assert.Equal(PortableHResults.S_OK, mHr);
                Assert.Equal(32, bytesWritten);

                // Unpack and verify while frame is live (mapped pointers are borrowed from frame's temporaries).
                NativeVariant[] unpacked = new NativeVariant[2];
                Assert.True(Wasm32Abi.TryReadVariantArray(marshaled, unpacked, arena, out int uHr));
                Assert.Equal(PortableHResults.S_OK, uHr);
                Assert.Equal(42, unchecked((int)unpacked[0].Int64));
                Assert.Equal("hello-wasm", Bstrs.Chars(unpacked[1].Pointer).ToString());
                return PortableServiceResult.Ok<OwnedVariant?>(OwnedVariant.FromInt32(bytesWritten));
            });

        Assert.True(res.Succeeded, res.Failure?.Message);
        Assert.Equal(32, res.ReturnValue!.AsInt32());
    }

    [Fact]
    public void ByRef_Record_preserves_both_pointers_and_self_aliased_SafeArray_read_avoids_UAF()
    {
        // 1. VT_BYREF | VT_RECORD preserves both PvRecord @8 and PRecInfo @12 across pack, unpack, and release.
        using Wasm32LinearPointerArena arena = new();
        NativeVariant byRefRec = new()
        {
            Vt = (ushort)(VarType.ByRef | VarType.Record),
            Pointer = unchecked((nint)0x0000_0004_0000_AAAA),
            Pointer2 = unchecked((nint)0x0000_0005_0000_BBBB),
        };
        Span<byte> buf = stackalloc byte[16];
        Assert.True(Wasm32Abi.TryWriteVariant(in byRefRec, buf, arena, out int wHr));
        Assert.Equal(PortableHResults.S_OK, wHr);
        Assert.Equal(2, arena.LiveHandleCount);

        Assert.True(Wasm32Abi.TryReadVariant(buf, out NativeVariant unpacked, arena, out int rHr));
        Assert.Equal(PortableHResults.S_OK, rHr);
        Assert.Equal(VarType.ByRef | VarType.Record, unpacked.Type);
        Assert.Equal(byRefRec.Pointer, unpacked.Pointer);
        Assert.Equal(byRefRec.Pointer2, unpacked.Pointer2);

        Wasm32Variant packed = MemoryMarshal.Read<Wasm32Variant>(buf);
        Assert.True(arena.TryReleaseVariant(ref packed, out int relHr));
        Assert.Equal(PortableHResults.S_OK, relHr);
        Assert.Equal(0, arena.LiveHandleCount);

        // 2. Self-aliased TryReadSafeArrayElements on VT_BSTR stages new copy BEFORE freeing existing slot (zero UAF).
        nint psa = SafeArrays.Create(VarType.Bstr, (0, 2));
        try
        {
            *(nint*)SafeArrays.ElementPointer(psa, 0) = Bstrs.FromUnits(5, "hello", static (dst, s) => s.AsSpan().CopyTo(dst));
            *(nint*)SafeArrays.ElementPointer(psa, 1) = Bstrs.FromUnits(5, "world", static (dst, s) => s.AsSpan().CopyTo(dst));

            byte[] wasmBstrBytes = new byte[2 * 4];
            Assert.True(Wasm32Abi.TryWriteSafeArrayElements(psa, wasmBstrBytes, arena, out int written, out int bwHr));
            Assert.Equal(PortableHResults.S_OK, bwHr);
            Assert.Equal(8, written);

            // Read straight back into the SAME SAFEARRAY while arena holds borrowed pointers into psa's slots!
            Assert.True(Wasm32Abi.TryReadSafeArrayElements(wasmBstrBytes, psa, arena, out int brHr));
            Assert.Equal(PortableHResults.S_OK, brHr);
            Assert.Equal("hello", Bstrs.Chars(*(nint*)SafeArrays.ElementPointer(psa, 0)).ToString());
            Assert.Equal("world", Bstrs.Chars(*(nint*)SafeArrays.ElementPointer(psa, 1)).ToString());
        }
        finally
        {
            _ = OleAut.SafeArrayDestroy(psa);
        }

        // 3. Arena address-space exhaustion (E_OUTOFMEMORY) and post-dispose refusal (E_UNEXPECTED).
        Wasm32LinearPointerArena tinyArena = new(baseAddress: uint.MaxValue - 7u, stride: 8u, maxAddress: uint.MaxValue);
        Assert.True(tinyArena.TryMapToWasm32(0x100, VarType.Bstr, out uint p1, out int okHr));
        Assert.Equal(PortableHResults.S_OK, okHr);
        Assert.Equal(uint.MaxValue - 7u, p1);
        Assert.False(tinyArena.TryMapToWasm32(0x200, VarType.Bstr, out _, out int oomHr));
        Assert.Equal(PortableHResults.E_OUTOFMEMORY, oomHr);

        tinyArena.Dispose();
        Assert.False(tinyArena.TryMapToWasm32(0x300, VarType.Bstr, out _, out int dispMapHr));
        Assert.Equal(PortableHResults.E_UNEXPECTED, dispMapHr);
        Assert.False(tinyArena.TryResolveFromWasm32(p1, VarType.Bstr, out _, out int dispResHr));
        Assert.Equal(PortableHResults.E_UNEXPECTED, dispResHr);
    }

    [Fact]
    public void PortableDispatch_rejects_tampered_32bit_target_and_uses_16_byte_aliasing_stride_on_Wasm32Ilp32()
    {
        // Tampered 4-byte target claiming 24-byte VARIANT is rejected against live Wasm32Abi struct layout.
        TargetDeclaration tampered = Wasm with
        {
            Variant = Wasm.Variant with { Size = 24, ArrayStride = 24 },
            SafeArray = Wasm.SafeArray with { VariantElementSize = 24 },
        };
        Assert.False(Wasm32Abi.VerifyTargetDeclaration(tampered).IsCompatible);
        Assert.Throws<ArgumentException>(() => PortableDispatchCoordinator.GetVariantSizeForTarget(tampered));

        // Adjacent 16-byte Wasm32Ilp32 VT_BYREF|VT_VARIANT slots at +0 and +16 are NOT aliased; +0 and +8 ARE aliased.
        Guid libId = Guid.NewGuid();
        Guid ifaceId = Guid.NewGuid();
        PortableTypeLibrary lib = PortableTypeLibrary.Create(
            libId,
            "WasmAliasLib",
            Wasm,
            Wasm,
            [
                new PortableTypeDescriptor
                {
                    TypeId = ifaceId,
                    Name = "IAliasCheck",
                    Kind = PortableTypeKind.Dispatch,
                    Members =
                    [
                        new PortableMemberDescriptor
                        {
                            DispId = 1,
                            Name = "Check",
                            InvokeKind = PortableInvokeKind.Method,
                            ReturnType = VarType.Empty,
                            Parameters =
                            [
                                new PortableParameterDescriptor { Name = "p0", Ordinal = 0, DeclaredType = VarType.Variant, IsByRef = true },
                                new PortableParameterDescriptor { Name = "p1", Ordinal = 1, DeclaredType = VarType.Variant, IsByRef = true },
                            ],
                        },
                    ],
                },
            ]).Value!;
        Assert.True(lib.TryGetTypeInfo(ifaceId, out PortableTypeInfo? typeInfo) && typeInfo is not null);
        DomainParticipantContext domain = new(
            new ProgramGenerationId(1),
            new MemoryDomainId("wasm-mem"),
            new CallDomainId("wasm-call"),
            new AllocatorDomainDescriptor("wasm-bstr", "wasm-sa", "wasm-task", "wasm-int"));

        PortableDispatchCoordinator coordinator = new(typeInfo!, domain, Wasm);
        using PortableByRefSlot slot0 = PortableByRefSlot.FromPointer(VarType.Variant, 0x2000, domain, Wasm);
        using PortableByRefSlot slot16 = PortableByRefSlot.FromPointer(VarType.Variant, 0x2010, domain, Wasm);
        using PortableByRefSlot slot8 = PortableByRefSlot.FromPointer(VarType.Variant, 0x2008, domain, Wasm);

        // Adjacent 16-byte slots (+0 and +16) do not overlap on Wasm32Ilp32.
        bool aliased0And16 = true;
        using (PortableDispatchInvokeResult res1 = coordinator.Invoke(
            dispId: 1,
            PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([
                PortableDispatchArgument.FromByRef(slot0),
                PortableDispatchArgument.FromByRef(slot16),
            ]),
            lcid: 1033,
            budget: new AllocationBudget(1024 * 64),
            handler: frame =>
            {
                aliased0And16 = frame.AreAliased(0, 1);
                return PortableServiceResult.Ok<OwnedVariant?>(null);
            }))
        {
            Assert.True(res1.Succeeded, res1.Failure?.Message);
        }

        // Overlapping slots (+0 and +8) DO alias within the 16-byte Wasm32Variant footprint.
        bool aliased0And8 = false;
        using (PortableDispatchInvokeResult res2 = coordinator.Invoke(
            dispId: 1,
            PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([
                PortableDispatchArgument.FromByRef(slot0),
                PortableDispatchArgument.FromByRef(slot8),
            ]),
            lcid: 1033,
            budget: new AllocationBudget(1024 * 64),
            handler: frame =>
            {
                aliased0And8 = frame.AreAliased(0, 1);
                return PortableServiceResult.Ok<OwnedVariant?>(null);
            }))
        {
            Assert.True(res2.Succeeded, res2.Failure?.Message);
        }

        Assert.False(aliased0And16);
        Assert.True(aliased0And8);
    }
}
