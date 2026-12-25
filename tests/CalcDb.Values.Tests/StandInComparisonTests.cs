using System.Runtime.InteropServices;
using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Temporary;

namespace CalcDb.Values.Tests;

/// <summary>A test that needs the platform's own oleaut32 (Windows); elsewhere it is reported as skipped, never as passed.</summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "Needs the platform oleaut32 (Windows).";
        }
    }
}

/// <summary>
/// oleaut32-usage.md rule 5: the same calls through the temporary stand-ins and through the real oleaut32, compared byte for
/// byte. Each buffer is freed by the allocator that made it; the two never meet. A case the stand-ins do not provide must
/// answer NotAvailableOnPlatform, and the comparison counts how many cases it actually compared.
/// </summary>
public sealed unsafe class StandInComparisonTests
{
    private static OleAutTable Real()
    {
        Assert.True(OleAutTable.TryPlatform(out OleAutTable real));
        return real;
    }

    private static readonly OleAutTable Stand = StandIns.Table;

    /// <summary>Equal images, with both printed whole on a difference (the default message cuts long strings).</summary>
    private static void Same(string real, string standIn) => Assert.True(real == standIn, $"\nreal:     {real}\nstand-in: {standIn}");

    [WindowsFact]
    public void Process_binding_is_the_platform_on_windows() => Assert.Equal(OleAutBinding.Platform, OleAut.Binding);

    [WindowsFact]
    public void Bstr_bytes_lengths_and_terminator_match()
    {
        OleAutTable real = Real();
        foreach (string text in new[] { "", "A", "A\0B", "\uD800x", "trailing " })
        {
            byte[] payload = MemoryMarshal.AsBytes(text.AsSpan()).ToArray();
            foreach (int length in new[] { payload.Length, Math.Max(0, payload.Length - 1) })
            {
                Same(BstrImage(real, payload, length), BstrImage(Stand, payload, length));
            }
        }
        Assert.Equal(0u, Stand.SysStringByteLen(0));
        Assert.Equal(real.SysStringLen(0), Stand.SysStringLen(0));
    }

    /// <summary>Prefix, payload and terminator bytes, and both length functions, of one allocation; then it is freed.</summary>
    private static string BstrImage(OleAutTable t, byte[] payload, int length)
    {
        byte one = 0;
        nint b;
        fixed (byte* p = payload)
        {
            b = t.SysAllocStringByteLen(length == 0 ? &one : p, (uint)length);
        }
        try
        {
            byte[] image = new ReadOnlySpan<byte>((byte*)b - 4, 4 + length + 2).ToArray();
            return Convert.ToHexString(image) + $" bytes={t.SysStringByteLen(b)} units={t.SysStringLen(b)}";
        }
        finally
        {
            t.SysFreeString(b);
        }
    }

    [WindowsFact]
    public void VariantInit_clear_and_copy_leave_the_same_bytes()
    {
        OleAutTable real = Real();
        Same(InitImage(real), InitImage(Stand));
        Same(ClearImage(real, VarType.I4), ClearImage(Stand, VarType.I4));
        Same(ClearImage(real, VarType.Bstr), ClearImage(Stand, VarType.Bstr));
        Same(CopyImage(real), CopyImage(Stand));
    }

    private static string InitImage(OleAutTable t)
    {
        NativeVariant v;
        new Span<byte>(&v, 24).Fill(0xCD);
        t.VariantInit(&v);
        return Convert.ToHexString(new ReadOnlySpan<byte>(&v, 24));
    }

    private static string ClearImage(OleAutTable t, VarType type)
    {
        NativeVariant v;
        new Span<byte>(&v, 24).Fill(0xCD);
        v.Vt = (ushort)type;
        if (type == VarType.Bstr)
        {
            fixed (char* p = "xy")
            {
                v.Pointer = t.SysAllocStringByteLen((byte*)p, 4);
            }
        }
        int hr = t.VariantClear(&v);
        if (type == VarType.Bstr)
        {
            v.Pointer = 0; // the freed pointer's value is the allocator's, not compared
        }
        return OleAut.Hr(hr) + " " + Convert.ToHexString(new ReadOnlySpan<byte>(&v, 24));
    }

    private static string CopyImage(OleAutTable t)
    {
        NativeVariant src = default, dst = default;
        t.VariantInit(&src);
        t.VariantInit(&dst);
        src.Vt = (ushort)VarType.Bstr;
        fixed (char* p = "copy\0me")
        {
            src.Pointer = t.SysAllocStringByteLen((byte*)p, 14);
        }
        int hr = t.VariantCopy(&dst, &src);
        string image = $"{OleAut.Hr(hr)} vt={dst.Vt} same={dst.Pointer == src.Pointer} " + Convert.ToHexString(new ReadOnlySpan<byte>((byte*)dst.Pointer - 4, 4 + 14 + 2));
        Assert.Equal(OleAut.S_OK, t.VariantClear(&src));
        Assert.Equal(OleAut.S_OK, t.VariantClear(&dst));
        return image;
    }

    public static IEnumerable<object[]> ArrayCases()
    {
        VarType[] types = [VarType.UI1, VarType.I2, VarType.I4, VarType.R4, VarType.R8, VarType.Currency, VarType.Date, VarType.Bool,
            VarType.Bstr, VarType.Variant, VarType.Unknown, VarType.Dispatch, VarType.Decimal, VarType.Error, VarType.I8];
        foreach (VarType type in types)
        {
            yield return [type, new[] { (1, 3) }];
            yield return [type, new[] { (0, 2), (5, 3) }];
            yield return [type, new[] { (-1, 2), (0, 1), (3, 4) }];
        }
    }

    [WindowsFact]
    public void Safearray_descriptor_bounds_addressing_and_locks_match()
    {
        OleAutTable real = Real();
        int compared = 0;
        foreach (object[] c in ArrayCases())
        {
            var type = (VarType)c[0];
            var dims = ((int, int)[])c[1];
            Same(ArrayImage(real, type, dims), ArrayImage(Stand, type, dims));
            compared++;
        }
        Assert.Equal(45, compared);
    }

    /// <summary>Descriptor header and bounds, the hidden VARTYPE or IID, every API answer, every element's offset, the lock rules.</summary>
    private static string ArrayImage(OleAutTable t, VarType type, (int Lower, int Count)[] dims)
    {
        var bounds = stackalloc SafeArrayBound[dims.Length];
        for (int i = 0; i < dims.Length; i++)
        {
            bounds[i] = new SafeArrayBound { Lower = dims[i].Lower, Count = (uint)dims[i].Count };
        }
        nint psa = t.SafeArrayCreate((ushort)type, (uint)dims.Length, bounds);
        Assert.NotEqual(0, psa);
        var sb = new System.Text.StringBuilder();
        byte* d = (byte*)psa;
        sb.Append("head=").Append(Convert.ToHexString(new ReadOnlySpan<byte>(d, 12)));
        sb.Append(" bounds=").Append(Convert.ToHexString(new ReadOnlySpan<byte>(d + 24, 8 * dims.Length)));
        ushort features = *(ushort*)(d + 2);
        if ((features & 0x0040) != 0)
        {
            sb.Append(" iid=").Append(Convert.ToHexString(new ReadOnlySpan<byte>(d - 16, 16)));
        }
        else if ((features & 0x0080) != 0)
        {
            sb.Append(" vt=").Append(Convert.ToHexString(new ReadOnlySpan<byte>(d - 4, 4)));
        }
        sb.Append($" dim={t.SafeArrayGetDim(psa)} size={t.SafeArrayGetElemsize(psa)}");
        for (uint dim = 0; dim <= dims.Length + 1; dim++)
        {
            int lower = 0, upper = 0;
            int hl = t.SafeArrayGetLBound(psa, dim, &lower);
            int hu = t.SafeArrayGetUBound(psa, dim, &upper);
            sb.Append($" [{dim}] {OleAut.Hr(hl)} {lower} {OleAut.Hr(hu)} {upper}");
        }
        ushort vt = 0;
        sb.Append($" vartype={OleAut.Hr(t.SafeArrayGetVartype(psa, &vt))} {vt}");
        void* data;
        Assert.Equal(OleAut.S_OK, t.SafeArrayAccessData(psa, &data));
        sb.Append($" locked-destroy={OleAut.Hr(t.SafeArrayDestroy(psa))}");
        Assert.Equal(OleAut.S_OK, t.SafeArrayUnaccessData(psa));
        sb.Append($" unlock-at-zero={OleAut.Hr(t.SafeArrayUnlock(psa))}");
        // Every index tuple, plus one past each end of each stored position, in the stored pairing of indices to bounds.
        Span<int> index = stackalloc int[dims.Length];
        AppendOffsets(t, psa, (byte*)data, dims, index, 0, sb);
        for (int i = 0; i < dims.Length; i++)
        {
            for (int k = 0; k < dims.Length; k++)
            {
                index[k] = dims[k].Lower;
            }
            index[i] = dims[i].Lower + dims[i].Count;
            void* element;
            fixed (int* p = index)
            {
                sb.Append($" past{i}={OleAut.Hr(t.SafeArrayPtrOfIndex(psa, p, &element))}");
            }
        }
        Assert.Equal(OleAut.S_OK, t.SafeArrayDestroy(psa));
        return sb.ToString();
    }

    private static void AppendOffsets(OleAutTable t, nint psa, byte* data, (int Lower, int Count)[] dims, Span<int> index, int at, System.Text.StringBuilder sb)
    {
        if (at == dims.Length)
        {
            void* element;
            int hr;
            fixed (int* p = index)
            {
                hr = t.SafeArrayPtrOfIndex(psa, p, &element);
            }
            sb.Append($" {OleAut.Hr(hr)}@{(hr == 0 ? (long)((byte*)element - data) : -1)}");
            return;
        }
        for (int i = 0; i < dims[at].Count; i++)
        {
            index[at] = dims[at].Lower + i;
            AppendOffsets(t, psa, data, dims, index, at + 1, sb);
        }
    }

    [Fact]
    public void Unimplemented_entry_points_and_unsupported_forms_return_not_available_in_the_stand_ins()
    {
        // W-02/shared-scalar-services: unsupported LCIDs/flags, GetUserDefaultLCID,
        // CreateErrorInfo, and ByRef/Record forms stay NotAvailableOnPlatform.
        NativeVariant a = V(VarType.I4, 5), b = V(VarType.I4, 3), r = default;
        NativeVariant d = D(1.5);
        Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VariantChangeTypeEx(&r, &d, 1041, 0, (ushort)VarType.Bstr));
        Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VariantChangeTypeEx(&r, &d, 1033, 0x0001, (ushort)VarType.Bstr));
        Assert.Equal(0u, Stand.GetUserDefaultLCID());
        Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VarCmp(&a, &b, 0x0409, 0x0002)); // unsupported compare flag for BSTR/general
        NativeVariant byRef = new() { Vt = (ushort)(VarType.ByRef | VarType.I4), Pointer = (nint)(&a.Int64) };
        Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VarAdd(&byRef, &b, &r));
        Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VarNeg(&byRef, &r));
        Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VarRound(&byRef, 0, &r));
        Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VarCmp(&byRef, &b, 0x0409, 0));
        byte* decBuf = stackalloc byte[16];
        fixed (char* s = "1,5")
        {
            Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VarDecFromStr(s, 1041, 0, decBuf));
            Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VarDecFromStr(s, 0x0409, 1, decBuf));
        }
        nint bstr = 0;
        Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VarBstrFromDec(decBuf, 1041, 0, &bstr));
        Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VarBstrFromDec(decBuf, 0x0409, 1, &bstr));
        NativeVariant bstrNul = MakeInTable(Stand, VarType.Bstr, 0, "\0");
        NativeVariant bstrEmpty = MakeInTable(Stand, VarType.Bstr, 0, "");
        NativeVariant bstrUmlaut = MakeInTable(Stand, VarType.Bstr, 0, "ä");
        NativeVariant bstrA = MakeInTable(Stand, VarType.Bstr, 0, "a");
        NativeVariant bstrComma = MakeInTable(Stand, VarType.Bstr, 0, "1,5");
        NativeVariant decOne = OwnedVariant.DecimalCell(DecimalValue.FromDecimal(1m));
        try
        {
            Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VarCmp(&bstrNul, &bstrEmpty, 0x0409, 0));
            Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VarCmp(&bstrEmpty, &bstrUmlaut, 1031, 0));
            Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VarCmp(&bstrUmlaut, &bstrUmlaut, 1031, 0));
            Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VarCmp(&bstrEmpty, &bstrA, 1031, 0));
            Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VarCmp(&bstrEmpty, &bstrA, 0x0000, 0));
            Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VarCmp(&bstrEmpty, &bstrA, 0x0400, 0));
            Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VarAdd(&decOne, &bstrComma, &r));
        }
        finally
        {
            _ = Stand.VariantClear(&bstrNul);
            _ = Stand.VariantClear(&bstrEmpty);
            _ = Stand.VariantClear(&bstrUmlaut);
            _ = Stand.VariantClear(&bstrA);
            _ = Stand.VariantClear(&bstrComma);
        }
        OleUDate ud = default;
        Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VarUdateFromDate(45000.0, 1, &ud));
        double dt = 0;
        Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VarDateFromUdate(&ud, 1, &dt));
        Assert.Equal(VarType.Empty, (VarType)r.Vt);
    }

    [WindowsFact]
    public void VariantChangeTypeEx_matches_where_the_stand_in_answers()
    {
        OleAutTable real = Real();
        VarType[] targets = [VarType.I2, VarType.I4, VarType.UI1, VarType.R4, VarType.R8, VarType.Currency, VarType.Bool, VarType.Bstr];
        uint[] lcids = [7177, 1033, 1031];
        int compared = 0, unavailable = 0;
        foreach (uint lcid in lcids)
        {
            foreach (NativeVariant source in Sources())
            {
                foreach (VarType target in targets)
                {
                    NativeVariant src = source;
                    NativeVariant a = default, b = default;
                    int hb = Stand.VariantChangeTypeEx(&b, &src, lcid, 0, (ushort)target);
                    if (hb == OleAut.NotAvailableOnPlatform)
                    {
                        unavailable++;
                        continue;
                    }
                    int ha = real.VariantChangeTypeEx(&a, &src, lcid, 0, (ushort)target);
                    string label = $"lcid={lcid} {(VarType)source.Vt} {Payload(&src, real)} -> {target}";
                    Assert.Equal((label, OleAut.Hr(ha), Payload(&a, real)), (label, OleAut.Hr(hb), Payload(&b, Stand)));
                    if (ha == 0)
                    {
                        _ = real.VariantClear(&a);
                    }
                    if (hb == 0)
                    {
                        _ = Stand.VariantClear(&b);
                    }
                    compared++;
                }
            }
        }
        Assert.True(compared >= 600, $"compared {compared}, not available {unavailable}");
    }

    [WindowsFact]
    public void GetUserDefaultLCID_matches_platform_and_ignores_thread_culture()
    {
        OleAutTable real = Real();
        uint lcid = OleAut.GetUserDefaultLCID();
        Assert.NotEqual(0u, lcid);
        Assert.Equal(real.GetUserDefaultLCID(), lcid);

        var previous = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("de-DE");
            Assert.Equal(lcid, OleAut.GetUserDefaultLCID());
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = previous;
        }
    }

    [WindowsFact]
    public void OwnedVariant_conversions_follow_explicit_lcid_not_thread_culture()
    {
        var previous = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("de-DE");

            using OwnedVariant dot = OwnedVariant.FromText("1.5");
            using OwnedVariant comma = OwnedVariant.FromText("1,5");

            Assert.True(OwnedVariant.TryChangeScalar(dot.Pointer, VarType.R8, 1033, out NativeVariant usDot, out _));
            Assert.Equal(1.5, usDot.Double);
            Assert.True(OwnedVariant.TryChangeScalar(comma.Pointer, VarType.R8, 1033, out NativeVariant usComma, out _));
            Assert.Equal(15.0, usComma.Double); // in 1033 (en-US), ',' is the grouping separator

            Assert.True(OwnedVariant.TryChangeScalar(comma.Pointer, VarType.R8, 1031, out NativeVariant deComma, out _));
            Assert.Equal(1.5, deComma.Double);
            Assert.True(OwnedVariant.TryChangeScalar(dot.Pointer, VarType.R8, 1031, out NativeVariant deDot, out _));
            Assert.Equal(15.0, deDot.Double); // in 1031 (de-DE), '.' is the grouping separator

            NativeVariant num = D(1.5);
            using OwnedVariant? usText = OwnedVariant.ChangeType(&num, VarType.Bstr, 1033, out _);
            using OwnedVariant? deText = OwnedVariant.ChangeType(&num, VarType.Bstr, 1031, out _);
            Assert.Equal("1.5", Marshal.PtrToStringBSTR(usText!.Pointer->Pointer));
            Assert.Equal("1,5", Marshal.PtrToStringBSTR(deText!.Pointer->Pointer));
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = previous;
        }
    }

    private static NativeVariant V(VarType t, long bits) => new() { Vt = (ushort)t, Int64 = bits };

    private static NativeVariant D(double x) => new() { Vt = (ushort)VarType.R8, Double = x };

    private static NativeVariant F(float x) => new() { Vt = (ushort)VarType.R4, Int64 = (uint)BitConverter.SingleToInt32Bits(x) };

    private static IEnumerable<NativeVariant> Sources()
    {
        yield return V(VarType.Empty, 0);
        yield return V(VarType.Null, 0);
        foreach (short s in new short[] { 0, 1, -1, 255, 256, short.MinValue, short.MaxValue })
        {
            yield return V(VarType.I2, (ushort)s);
        }
        foreach (int i in new[] { 0, 7, -7, 32767, 32768, -32769, int.MinValue, int.MaxValue })
        {
            yield return V(VarType.I4, (uint)i);
        }
        yield return V(VarType.UI1, 0);
        yield return V(VarType.UI1, 255);
        yield return V(VarType.Bool, 0);
        yield return V(VarType.Bool, 0xFFFF);
        foreach (double x in new[] { 0.0, -0.0, 0.5, 1.5, 2.5, -0.5, -1.5, -2.5, 254.5, 255.5, 32766.5, 32767.5, -32768.5, 2147483646.5, 2147483647.5, -2147483648.5, 1e300, -1e300, 3.4e38, 3.5e38, 922337203685477.5807, 922337203685478.0, 1.00005 })
        {
            yield return D(x);
        }
        foreach (float x in new[] { 0.5f, 2.5f, -2.5f, 3.4e38f })
        {
            yield return F(x);
        }
        foreach (long cy in new long[] { 0, 5000, 15000, 25000, -5000, -15000, -25000, 10001, 2147483647_5000, long.MaxValue, long.MinValue, 2555000, 327675000 })
        {
            yield return V(VarType.Currency, cy);
        }
    }

    private static string Payload(NativeVariant* v, OleAutTable t) => (VarType)v->Vt switch
    {
        VarType.I2 or VarType.Bool => $"{v->Vt}:{*(short*)&v->Int64}",
        VarType.I4 => $"{v->Vt}:{*(int*)&v->Int64}",
        VarType.I8 => $"{v->Vt}:{v->Int64}",
        VarType.UI1 => $"{v->Vt}:{*(byte*)&v->Int64}",
        VarType.R4 => $"{v->Vt}:{BitConverter.SingleToInt32Bits(*(float*)&v->Int64):X8}",
        VarType.R8 or VarType.Date => $"{v->Vt}:{v->Int64:X16}",
        VarType.Currency => $"{v->Vt}:{v->Int64}",
        VarType.Decimal => $"{v->Vt}:{Convert.ToHexString(new ReadOnlySpan<byte>(v, 16))}",
        VarType.Bstr => v->Pointer == 0 ? $"{v->Vt}:null" : $"{v->Vt}:'{new string((char*)v->Pointer, 0, (int)t.SysStringLen(v->Pointer))}'",
        _ => $"{v->Vt}",
    };

    private static string FullVariantImage(NativeVariant* v, OleAutTable t)
    {
        if ((VarType)v->Vt == VarType.Bstr)
        {
            string hex = v->Pointer == 0
                ? "null"
                : Convert.ToHexString(new ReadOnlySpan<byte>((byte*)v->Pointer - 4, 4 + (int)t.SysStringByteLen(v->Pointer) + 2));
            NativeVariant zeroPtr = *v;
            zeroPtr.Pointer = 0;
            return Convert.ToHexString(new ReadOnlySpan<byte>(&zeroPtr, 24)) + " bstr=" + hex;
        }
        return Convert.ToHexString(new ReadOnlySpan<byte>(v, 24));
    }

    private static NativeVariant MakeInTable(OleAutTable t, VarType vt, long bits, string? text = null, DecimalValue? dec = null)
    {
        if (vt == VarType.Bstr)
        {
            if (text is null)
            {
                return new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = 0 };
            }
            byte[] bytes = MemoryMarshal.AsBytes(text.AsSpan()).ToArray();
            byte one = 0;
            nint b;
            fixed (byte* p = bytes)
            {
                b = t.SysAllocStringByteLen(bytes.Length == 0 ? &one : p, (uint)bytes.Length);
            }
            return new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = b };
        }
        if (vt == VarType.Decimal)
        {
            return OwnedVariant.DecimalCell(dec!.Value);
        }
        return new NativeVariant { Vt = (ushort)vt, Int64 = bits };
    }

    private readonly record struct VariantSpec(string Name, VarType Vt, long Bits = 0, string? Text = null, DecimalValue? Dec = null)
    {
        public NativeVariant Build(OleAutTable t) => MakeInTable(t, Vt, Bits, Text, Dec);
    }

    private static VariantSpec[] MatrixOperands() =>
    [
        new("Empty", VarType.Empty),
        new("Null", VarType.Null),
        new("UI1(0)", VarType.UI1, 0),
        new("UI1(5)", VarType.UI1, 5),
        new("UI1(200)", VarType.UI1, 200),
        new("I2(0)", VarType.I2, 0),
        new("I2(-7)", VarType.I2, unchecked((ushort)-7)),
        new("I2(30000)", VarType.I2, 30000),
        new("I2(Min)", VarType.I2, unchecked((ushort)short.MinValue)),
        new("I4(0)", VarType.I4, 0),
        new("I4(-15)", VarType.I4, unchecked((uint)-15)),
        new("I4(100000)", VarType.I4, 100000),
        new("I4(Max)", VarType.I4, int.MaxValue),
        new("I4(Min)", VarType.I4, unchecked((uint)int.MinValue)),
        new("I8(0)", VarType.I8, 0),
        new("I8(-9)", VarType.I8, -9),
        new("I8(Max)", VarType.I8, long.MaxValue),
        new("I8(Min)", VarType.I8, long.MinValue),
        new("R4(0)", VarType.R4, (uint)BitConverter.SingleToInt32Bits(0f)),
        new("R4(2.5)", VarType.R4, (uint)BitConverter.SingleToInt32Bits(2.5f)),
        new("R4(-3.5)", VarType.R4, (uint)BitConverter.SingleToInt32Bits(-3.5f)),
        new("R4(3e38)", VarType.R4, (uint)BitConverter.SingleToInt32Bits(3e38f)),
        new("R8(0)", VarType.R8, BitConverter.DoubleToInt64Bits(0.0)),
        new("R8(1.5)", VarType.R8, BitConverter.DoubleToInt64Bits(1.5)),
        new("R8(-2.5)", VarType.R8, BitConverter.DoubleToInt64Bits(-2.5)),
        new("CY(0)", VarType.Currency, 0),
        new("CY(12.3456)", VarType.Currency, 123456),
        new("CY(-2.5)", VarType.Currency, -25000),
        new("Date(0)", VarType.Date, BitConverter.DoubleToInt64Bits(0.0)),
        new("Date(45000.25)", VarType.Date, BitConverter.DoubleToInt64Bits(45000.25)),
        new("Date(-1.25)", VarType.Date, BitConverter.DoubleToInt64Bits(-1.25)),
        new("Bool(F)", VarType.Bool, 0),
        new("Bool(T)", VarType.Bool, 0xFFFF),
        new("Dec(0)", VarType.Decimal, Dec: DecimalValue.FromDecimal(0m)),
        new("Dec(12.50)", VarType.Decimal, Dec: DecimalValue.FromDecimal(12.50m)),
        new("Dec(-3.25)", VarType.Decimal, Dec: DecimalValue.FromDecimal(-3.25m)),
        new("Bstr('')", VarType.Bstr, Text: ""),
        new("Bstr('12')", VarType.Bstr, Text: "12"),
        new("Bstr('-3.5')", VarType.Bstr, Text: "-3.5"),
        new("Bstr('abc')", VarType.Bstr, Text: "abc"),
        new("Bstr(null)", VarType.Bstr, Text: null),
    ];

    private static VariantSpec[] TypeRepresentativeOperands() =>
    [
        new("Empty", VarType.Empty),
        new("Null", VarType.Null),
        new("UI1(7)", VarType.UI1, 7),
        new("UI1(200)", VarType.UI1, 200),
        new("I2(-5)", VarType.I2, unchecked((ushort)-5)),
        new("I2(30000)", VarType.I2, 30000),
        new("I4(13)", VarType.I4, 13),
        new("I4(Max)", VarType.I4, int.MaxValue),
        new("I8(17)", VarType.I8, 17),
        new("I8(Max)", VarType.I8, long.MaxValue),
        new("R4(2.5)", VarType.R4, (uint)BitConverter.SingleToInt32Bits(2.5f)),
        new("R4(3e38)", VarType.R4, (uint)BitConverter.SingleToInt32Bits(3e38f)),
        new("R8(3.5)", VarType.R8, BitConverter.DoubleToInt64Bits(3.5)),
        new("R8(0)", VarType.R8, BitConverter.DoubleToInt64Bits(0.0)),
        new("CY(2.5)", VarType.Currency, 25000),
        new("Date(45000.5)", VarType.Date, BitConverter.DoubleToInt64Bits(45000.5)),
        new("Date(-1.25)", VarType.Date, BitConverter.DoubleToInt64Bits(-1.25)),
        new("Bool(T)", VarType.Bool, 0xFFFF),
        new("Bool(F)", VarType.Bool, 0),
        new("Dec(4.50)", VarType.Decimal, Dec: DecimalValue.FromDecimal(4.50m)),
        new("Bstr('6')", VarType.Bstr, Text: "6"),
        new("Bstr('abc')", VarType.Bstr, Text: "abc"),
        new("Bstr(null)", VarType.Bstr, Text: null),
    ];

    [WindowsFact]
    public void VarCmp_matches_oleaut32_across_all_types_and_flags()
    {
        OleAutTable real = Real();
        VariantSpec[] ops = MatrixOperands();
        int compared = 0, unavailable = 0;
        List<string> diffs = [];
        foreach (VariantSpec left in ops)
        {
            foreach (VariantSpec right in ops)
            {
                NativeVariant la = left.Build(real), ra = right.Build(real);
                NativeVariant lb = left.Build(Stand), rb = right.Build(Stand);
                try
                {
                    int hb = Stand.VarCmp(&lb, &rb, 0x0409, 0);
                    if (hb == OleAut.NotAvailableOnPlatform)
                    {
                        unavailable++;
                        continue;
                    }
                    int ha = real.VarCmp(&la, &ra, 0x0409, 0);
                    if (ha != hb)
                    {
                        diffs.Add($"VarCmp({left.Name}, {right.Name}, 0x0409, 0): real={OleAut.Hr(ha)} ({ha}) stand={OleAut.Hr(hb)} ({hb})");
                    }
                    compared++;
                }
                finally
                {
                    _ = real.VariantClear(&la);
                    _ = real.VariantClear(&ra);
                    _ = Stand.VariantClear(&lb);
                    _ = Stand.VariantClear(&rb);
                }
            }
        }

        // BSTR flags=0 and NORM_IGNORECASE=1
        string?[] strings = [null, "", "a", "A", "ab", "aB", "Ab", "AB", "abc", "ABC", "0", "9", "A1", "a1", "z9", "Z9", "hello", "HELLO", "hello1"];
        foreach (uint flags in new uint[] { 0, 1 })
        {
            foreach (string? sa in strings)
            {
                foreach (string? sb in strings)
                {
                    NativeVariant la = MakeInTable(real, VarType.Bstr, 0, sa), ra = MakeInTable(real, VarType.Bstr, 0, sb);
                    NativeVariant lb = MakeInTable(Stand, VarType.Bstr, 0, sa), rb = MakeInTable(Stand, VarType.Bstr, 0, sb);
                    try
                    {
                        int hb = Stand.VarCmp(&lb, &rb, 0x0409, flags);
                        if (hb == OleAut.NotAvailableOnPlatform)
                        {
                            unavailable++;
                            continue;
                        }
                        int ha = real.VarCmp(&la, &ra, 0x0409, flags);
                        if (ha != hb)
                        {
                            diffs.Add($"VarCmp(BSTR '{sa}', '{sb}', flags={flags}): real={ha} stand={hb}");
                        }
                        compared++;
                    }
                    finally
                    {
                        _ = real.VariantClear(&la);
                        _ = real.VariantClear(&ra);
                        _ = Stand.VariantClear(&lb);
                        _ = Stand.VariantClear(&rb);
                    }
                }
            }
        }

        // Precision boundaries: I8 max vs max-1, Decimal vs I8, R4 vs R8, invalid VARTYPE.
        (VariantSpec L, VariantSpec R)[] extra =
        [
            (new("I8(Max)", VarType.I8, long.MaxValue), new("I8(Max-1)", VarType.I8, long.MaxValue - 1)),
            (new("I8(Min)", VarType.I8, long.MinValue), new("I8(Min+1)", VarType.I8, long.MinValue + 1)),
            (new("Dec(I8Max)", VarType.Decimal, Dec: DecimalValue.FromDecimal(long.MaxValue)), new("I8(Max-1)", VarType.I8, long.MaxValue - 1)),
            (new("R4(0.1)", VarType.R4, (uint)BitConverter.SingleToInt32Bits(0.1f)), new("R8(0.1)", VarType.R8, BitConverter.DoubleToInt64Bits(0.1))),
            (new("R4(1.0)", VarType.R4, (uint)BitConverter.SingleToInt32Bits(1.0f)), new("R8(1e100)", VarType.R8, BitConverter.DoubleToInt64Bits(1e100))),
            (new("R8(-1e100)", VarType.R8, BitConverter.DoubleToInt64Bits(-1e100)), new("R4(1.0)", VarType.R4, (uint)BitConverter.SingleToInt32Bits(1.0f))),
            (new("R8(-0.0)", VarType.R8, BitConverter.DoubleToInt64Bits(-0.0)), new("R8(+0.0)", VarType.R8, BitConverter.DoubleToInt64Bits(0.0))),
            (new("UI1(255)", VarType.UI1, 255), new("Bool(T)", VarType.Bool, 0xFFFF)),
            (new("Bool(T)", VarType.Bool, 0xFFFF), new("UI1(255)", VarType.UI1, 255)),
            (new("BadVt", (VarType)0x00FF, 0), new("I4(1)", VarType.I4, 1)),
        ];
        foreach ((VariantSpec left, VariantSpec right) in extra)
        {
            NativeVariant la = left.Build(real), ra = right.Build(real);
            NativeVariant lb = left.Build(Stand), rb = right.Build(Stand);
            try
            {
                int hb = Stand.VarCmp(&lb, &rb, 0x0409, 0);
                if (hb == OleAut.NotAvailableOnPlatform)
                {
                    continue;
                }
                int ha = real.VarCmp(&la, &ra, 0x0409, 0);
                if (ha != hb)
                {
                    diffs.Add($"VarCmp({left.Name}, {right.Name}): real={OleAut.Hr(ha)} ({ha}) stand={OleAut.Hr(hb)} ({hb})");
                }
                compared++;
            }
            finally
            {
                _ = real.VariantClear(&la);
                _ = real.VariantClear(&ra);
                _ = Stand.VariantClear(&lb);
                _ = Stand.VariantClear(&rb);
            }
        }

        Assert.True(diffs.Count == 0, $"{diffs.Count} VarCmp diffs (first 25):\n" + string.Join("\n", diffs.Take(25)));
        Assert.True(compared >= 2000, $"compared={compared}, unavailable={unavailable}");
    }

    [WindowsFact]
    public void Binary_arithmetic_matches_oleaut32_byte_for_byte()
    {
        OleAutTable real = Real();
        VariantSpec[] ops = TypeRepresentativeOperands();
        (string Name, nint RealFn, nint StandFn)[] fns =
        [
            ("VarAdd", (nint)real.VarAdd, (nint)Stand.VarAdd),
            ("VarSub", (nint)real.VarSub, (nint)Stand.VarSub),
            ("VarMul", (nint)real.VarMul, (nint)Stand.VarMul),
            ("VarDiv", (nint)real.VarDiv, (nint)Stand.VarDiv),
            ("VarIdiv", (nint)real.VarIdiv, (nint)Stand.VarIdiv),
            ("VarMod", (nint)real.VarMod, (nint)Stand.VarMod),
            ("VarPow", (nint)real.VarPow, (nint)Stand.VarPow),
        ];

        int compared = 0, unavailable = 0;
        List<string> diffs = [];
        foreach (var (name, realPtr, standPtr) in fns)
        {
            var realFn = (delegate* unmanaged<NativeVariant*, NativeVariant*, NativeVariant*, int>)realPtr;
            var standFn = (delegate* unmanaged<NativeVariant*, NativeVariant*, NativeVariant*, int>)standPtr;
            foreach (VariantSpec left in ops)
            {
                foreach (VariantSpec right in ops)
                {
                    NativeVariant la = left.Build(real), ra = right.Build(real);
                    NativeVariant lb = left.Build(Stand), rb = right.Build(Stand);
                    NativeVariant outA = default, outB = default;
                    try
                    {
                        int hb = standFn(&lb, &rb, &outB);
                        if (hb == OleAut.NotAvailableOnPlatform)
                        {
                            unavailable++;
                            continue;
                        }
                        int ha = realFn(&la, &ra, &outA);
                        string imgA = ha == OleAut.S_OK ? FullVariantImage(&outA, real) : "-";
                        string imgB = hb == OleAut.S_OK ? FullVariantImage(&outB, Stand) : "-";
                        if (ha != hb || imgA != imgB)
                        {
                            diffs.Add($"{name}({left.Name}, {right.Name}): real={OleAut.Hr(ha)} [{Payload(&outA, real)} | {imgA}] stand={OleAut.Hr(hb)} [{Payload(&outB, Stand)} | {imgB}]");
                        }
                        compared++;
                    }
                    finally
                    {
                        _ = real.VariantClear(&la);
                        _ = real.VariantClear(&ra);
                        _ = real.VariantClear(&outA);
                        _ = Stand.VariantClear(&lb);
                        _ = Stand.VariantClear(&rb);
                        _ = Stand.VariantClear(&outB);
                    }
                }
            }
        }

        Assert.True(diffs.Count == 0, $"{diffs.Count} binary arithmetic diffs (first 80):\n" + string.Join("\n", diffs.Take(80)));
        Assert.True(compared >= 3000, $"compared={compared}, unavailable={unavailable}");
    }

    [WindowsFact]
    public void Unary_arithmetic_and_VarRound_match_oleaut32_byte_for_byte()
    {
        OleAutTable real = Real();
        VariantSpec[] ops =
        [
            .. MatrixOperands(),
            new("CY(Min)", VarType.Currency, long.MinValue),
            new("CY(Max)", VarType.Currency, long.MaxValue),
            new("CY(1.5000)", VarType.Currency, 15000),
            new("CY(2.5000)", VarType.Currency, 25000),
            new("CY(-1.5000)", VarType.Currency, -15000),
            new("CY(-2.5000)", VarType.Currency, -25000),
            new("CY(1.2345)", VarType.Currency, 12345),
            new("R8(0.5)", VarType.R8, BitConverter.DoubleToInt64Bits(0.5)),
            new("R8(2.5)", VarType.R8, BitConverter.DoubleToInt64Bits(2.5)),
            new("R8(-0.5)", VarType.R8, BitConverter.DoubleToInt64Bits(-0.5)),
            new("R8(-1.5)", VarType.R8, BitConverter.DoubleToInt64Bits(-1.5)),
            new("R8(1.2345678901234567)", VarType.R8, BitConverter.DoubleToInt64Bits(1.2345678901234567)),
            new("Date(-0.5)", VarType.Date, BitConverter.DoubleToInt64Bits(-0.5)),
            new("Date(1.5)", VarType.Date, BitConverter.DoubleToInt64Bits(1.5)),
            new("Dec(-0.00)", VarType.Decimal, Dec: new DecimalValue(2, true, 0, 0)),
            new("Dec(2.5)", VarType.Decimal, Dec: DecimalValue.FromDecimal(2.5m)),
            new("Dec(-2.5)", VarType.Decimal, Dec: DecimalValue.FromDecimal(-2.5m)),
            new("Dec(1.235)", VarType.Decimal, Dec: DecimalValue.FromDecimal(1.235m)),
            new("Dec(1.245)", VarType.Decimal, Dec: DecimalValue.FromDecimal(1.245m)),
            new("BadVt", (VarType)0x00FF, 0),
        ];

        (string Name, nint RealFn, nint StandFn)[] unary =
        [
            ("VarNeg", (nint)real.VarNeg, (nint)Stand.VarNeg),
            ("VarAbs", (nint)real.VarAbs, (nint)Stand.VarAbs),
            ("VarInt", (nint)real.VarInt, (nint)Stand.VarInt),
            ("VarFix", (nint)real.VarFix, (nint)Stand.VarFix),
        ];

        int compared = 0;
        List<string> diffs = [];
        foreach (var (name, realPtr, standPtr) in unary)
        {
            var realFn = (delegate* unmanaged<NativeVariant*, NativeVariant*, int>)realPtr;
            var standFn = (delegate* unmanaged<NativeVariant*, NativeVariant*, int>)standPtr;
            foreach (VariantSpec op in ops)
            {
                NativeVariant a = op.Build(real), b = op.Build(Stand);
                NativeVariant outA = default, outB = default;
                try
                {
                    int hb = standFn(&b, &outB);
                    if (hb == OleAut.NotAvailableOnPlatform)
                    {
                        continue;
                    }
                    int ha = realFn(&a, &outA);
                    string imgA = ha == OleAut.S_OK ? FullVariantImage(&outA, real) : "-";
                    string imgB = hb == OleAut.S_OK ? FullVariantImage(&outB, Stand) : "-";
                    if (ha != hb || imgA != imgB)
                    {
                        diffs.Add($"{name}({op.Name}): real={OleAut.Hr(ha)} [{Payload(&outA, real)} | {imgA}] stand={OleAut.Hr(hb)} [{Payload(&outB, Stand)} | {imgB}]");
                    }
                    compared++;
                }
                finally
                {
                    _ = real.VariantClear(&a);
                    _ = real.VariantClear(&outA);
                    _ = Stand.VariantClear(&b);
                    _ = Stand.VariantClear(&outB);
                }
            }
        }

        foreach (int digits in new[] { -1, 0, 1, 2, 3, 4, 15, 16, 21, 22, 23, 28 })
        {
            foreach (VariantSpec op in ops)
            {
                NativeVariant a = op.Build(real), b = op.Build(Stand);
                NativeVariant outA = default, outB = default;
                try
                {
                    int hb = Stand.VarRound(&b, digits, &outB);
                    if (hb == OleAut.NotAvailableOnPlatform)
                    {
                        continue;
                    }
                    int ha = real.VarRound(&a, digits, &outA);
                    string imgA = ha == OleAut.S_OK ? FullVariantImage(&outA, real) : "-";
                    string imgB = hb == OleAut.S_OK ? FullVariantImage(&outB, Stand) : "-";
                    if (ha != hb || imgA != imgB)
                    {
                        diffs.Add($"VarRound({op.Name}, {digits}): real={OleAut.Hr(ha)} [{Payload(&outA, real)} | {imgA}] stand={OleAut.Hr(hb)} [{Payload(&outB, Stand)} | {imgB}]");
                    }
                    compared++;
                }
                finally
                {
                    _ = real.VariantClear(&a);
                    _ = real.VariantClear(&outA);
                    _ = Stand.VariantClear(&b);
                    _ = Stand.VariantClear(&outB);
                }
            }
        }

        Assert.True(diffs.Count == 0, $"{diffs.Count} unary/round diffs (first 30):\n" + string.Join("\n", diffs.Take(30)));
        Assert.True(compared >= 600, $"compared={compared}");
    }

    [WindowsFact]
    public void VarDecFromStr_and_VarBstrFromDec_match_oleaut32_byte_for_byte()
    {
        OleAutTable real = Real();
        List<string> diffs = [];
        int compared = 0;

        string[] inputs =
        [
            "0", "-0", "+0", "0.0", "0.00", "-0.00", "1", "-1", "+42", "42-", "  123.450  ",
            ".5", "5.", "-.25", "1,234,567.89", "1e5", "1.5E-3", "-2.5e+4",
            "79228162514264337593543950335", "-79228162514264337593543950335",
            "79228162514264337593543950336", "-79228162514264337593543950336",
            "7922816251426433759354395033.5", "7922816251426433759354395033.6",
            "0.0000000000000000000000000001", "0.00000000000000000000000000005",
            "0.00000000000000000000000000015", "0.00000000000000000000000000025",
            "", "   ", "abc", "1.2.3", "1e", "+", "-", ".",
        ];

        byte* decA = stackalloc byte[16];
        byte* decB = stackalloc byte[16];
        foreach (uint lcid in new uint[] { 0x0409, 0x007F })
        {
            foreach (string s in inputs)
            {
                new Span<byte>(decA, 16).Clear();
                new Span<byte>(decB, 16).Clear();
                fixed (char* p = s)
                {
                    int ha = real.VarDecFromStr(p, lcid, 0, decA);
                    int hb = Stand.VarDecFromStr(p, lcid, 0, decB);
                    string hexA = ha == 0 ? Convert.ToHexString(new ReadOnlySpan<byte>(decA, 16)) : "-";
                    string hexB = hb == 0 ? Convert.ToHexString(new ReadOnlySpan<byte>(decB, 16)) : "-";
                    if (ha != hb || hexA != hexB)
                    {
                        diffs.Add($"VarDecFromStr('{s}', 0x{lcid:X4}): real={OleAut.Hr(ha)} {hexA} stand={OleAut.Hr(hb)} {hexB}");
                    }
                    compared++;
                }
            }
        }

        DecimalValue[] decs =
        [
            new(0, false, 0, 0),
            new(0, true, 0, 0),
            new(2, false, 0, 0),
            new(2, true, 0, 0),
            new(2, false, 0, 120),
            new(2, true, 0, 100),
            new(1, false, 0, 5),
            new(4, true, 0, 1),
            DecimalValue.FromDecimal(123456.789m),
            DecimalValue.FromDecimal(-79228162514264337593543.950335m),
            DecimalValue.FromDecimal(decimal.MaxValue),
            DecimalValue.FromDecimal(decimal.MinValue),
            new(28, false, 0, 1),
            new(29, false, 0, 1), // invalid scale
        ];

        byte* raw = stackalloc byte[16];
        foreach (uint lcid in new uint[] { 0x0409, 0x007F })
        {
            foreach (DecimalValue dv in decs)
            {
                new Span<byte>(raw, 16).Clear();
                raw[2] = dv.Scale;
                raw[3] = dv.Negative ? (byte)0x80 : (byte)0;
                *(uint*)(raw + 4) = dv.High32;
                *(ulong*)(raw + 8) = dv.Low64;
                nint ba = 0, bb = 0;
                int ha = real.VarBstrFromDec(raw, lcid, 0, &ba);
                int hb = Stand.VarBstrFromDec(raw, lcid, 0, &bb);
                try
                {
                    string sa = ha == 0 && ba != 0 ? new string((char*)ba, 0, (int)real.SysStringLen(ba)) : "-";
                    string sb = hb == 0 && bb != 0 ? new string((char*)bb, 0, (int)Stand.SysStringLen(bb)) : "-";
                    if (ha != hb || sa != sb)
                    {
                        diffs.Add($"VarBstrFromDec({dv}, 0x{lcid:X4}): real={OleAut.Hr(ha)} '{sa}' stand={OleAut.Hr(hb)} '{sb}'");
                    }
                    compared++;
                }
                finally
                {
                    if (ba != 0)
                    {
                        real.SysFreeString(ba);
                    }
                    if (bb != 0)
                    {
                        Stand.SysFreeString(bb);
                    }
                }
            }
        }

        Assert.True(diffs.Count == 0, $"{diffs.Count} VarDecFromStr/VarBstrFromDec diffs:\n" + string.Join("\n", diffs.Take(30)));
        Assert.True(compared >= 90, $"compared={compared}");
    }

    [WindowsFact]
    public void VarUdateFromDate_and_VarDateFromUdate_match_oleaut32_byte_for_byte()
    {
        OleAutTable real = Real();
        List<string> diffs = [];
        int compared = 0;

        double[] dates =
        [
            -657435.0, -657434.99999, -657434.5, -657434.0,
            -366.5, -2.75, -1.75, -1.5, -1.25, -1.0,
            -0.999994212962963, -0.75, -0.5, -0.25, -0.0, 0.0,
            0.25, 0.5, 0.75, 0.9999884259259259, 0.999994212962963, 0.999999,
            1.0, 2.0, 59.0, 60.0, 61.0, 36585.0, 45351.5,
            2958465.0, 2958465.999988426, 2958465.999994213, 2958465.999999, 2958466.0,
            double.NaN, double.PositiveInfinity, double.NegativeInfinity,
        ];

        foreach (double d in dates)
        {
            OleUDate ua = default, ub = default;
            int hb = Stand.VarUdateFromDate(d, 0, &ub);
            if (hb == OleAut.NotAvailableOnPlatform)
            {
                Assert.True(double.IsNaN(d));
                continue;
            }
            int ha = real.VarUdateFromDate(d, 0, &ua);
            string hexA = ha == 0 ? Convert.ToHexString(new ReadOnlySpan<byte>(&ua, sizeof(OleUDate))) : "-";
            string hexB = hb == 0 ? Convert.ToHexString(new ReadOnlySpan<byte>(&ub, sizeof(OleUDate))) : "-";
            if (ha != hb || hexA != hexB)
            {
                diffs.Add($"VarUdateFromDate({d:R}): real={OleAut.Hr(ha)} {ua.St.Year}-{ua.St.Month}-{ua.St.Day} {ua.St.Hour}:{ua.St.Minute}:{ua.St.Second}.{ua.St.Milliseconds} dow={ua.St.DayOfWeek} doy={ua.DayOfYear} [{hexA}] | stand={OleAut.Hr(hb)} {ub.St.Year}-{ub.St.Month}-{ub.St.Day} {ub.St.Hour}:{ub.St.Minute}:{ub.St.Second}.{ub.St.Milliseconds} dow={ub.St.DayOfWeek} doy={ub.DayOfYear} [{hexB}]");
            }
            compared++;
        }

        (ushort Y, ushort M, ushort D, ushort H, ushort Min, ushort S, ushort Ms)[] udates =
        [
            (100, 1, 1, 0, 0, 0, 0),
            (100, 1, 1, 12, 0, 0, 0),
            (1899, 12, 29, 6, 0, 0, 0),
            (1899, 12, 29, 18, 30, 45, 0),
            (1899, 12, 30, 0, 0, 0, 0),
            (1899, 12, 30, 12, 0, 0, 0),
            (1899, 12, 31, 0, 0, 0, 0),
            (1900, 2, 28, 23, 59, 59, 0),
            (1900, 3, 1, 0, 0, 0, 0),
            (2000, 2, 29, 15, 45, 30, 0),
            (2024, 2, 29, 0, 0, 0, 0),
            (9999, 12, 31, 23, 59, 59, 0),
            // Boundary/rollover cases:
            (0, 1, 1, 0, 0, 0, 0),
            (29, 1, 1, 0, 0, 0, 0),
            (30, 1, 1, 0, 0, 0, 0),
            (99, 1, 1, 0, 0, 0, 0),
            (10000, 1, 1, 0, 0, 0, 0),
            (1900, 2, 29, 0, 0, 0, 0),
            (2024, 0, 1, 0, 0, 0, 0),
            (2024, 13, 1, 0, 0, 0, 0),
            (2024, 1, 0, 0, 0, 0, 0),
            (2024, 1, 32, 0, 0, 0, 0),
            (2024, 1, 1, 24, 0, 0, 0),
            (2024, 1, 1, 0, 60, 0, 0),
            (2024, 1, 1, 0, 0, 60, 0),
            (2024, 1, 1, 12, 0, 0, 500),
        ];

        foreach (var (y, m, d, h, min, s, ms) in udates)
        {
            OleUDate ud = new() { St = new OleSystemTime { Year = y, Month = m, Day = d, Hour = h, Minute = min, Second = s, Milliseconds = ms } };
            double da = 0, db = 0;
            int hb = Stand.VarDateFromUdate(&ud, 0, &db);
            if (hb == OleAut.NotAvailableOnPlatform)
            {
                Assert.True(y < 100);
                continue;
            }
            int ha = real.VarDateFromUdate(&ud, 0, &da);
            long bitsA = BitConverter.DoubleToInt64Bits(da);
            long bitsB = BitConverter.DoubleToInt64Bits(db);
            if (ha != hb || (ha == 0 && bitsA != bitsB))
            {
                diffs.Add($"VarDateFromUdate({y}-{m}-{d} {h}:{min}:{s}.{ms}): real={OleAut.Hr(ha)} {da:R} ({bitsA:X16}) stand={OleAut.Hr(hb)} {db:R} ({bitsB:X16})");
            }
            compared++;
        }

        Assert.True(diffs.Count == 0, $"{diffs.Count} VarUdate/VarDate diffs:\n" + string.Join("\n", diffs.Take(30)));
        Assert.True(compared >= 55, $"compared={compared}");
    }

    [WindowsFact]
    public void Binary_and_unary_edge_cases_and_dirty_result_match_oleaut32()
    {
        OleAutTable real = Real();
        List<string> diffs = [];
        int compared = 0;

        // 1. All zero / Empty, Empty / zero, and zero / zero combinations in VarDiv.
        VariantSpec[] zeros =
        [
            new("Empty", VarType.Empty),
            new("UI1(0)", VarType.UI1, 0),
            new("I2(0)", VarType.I2, 0),
            new("I4(0)", VarType.I4, 0),
            new("I8(0)", VarType.I8, 0),
            new("R4(0)", VarType.R4, 0),
            new("R8(0)", VarType.R8, 0),
            new("CY(0)", VarType.Currency, 0),
            new("Date(0)", VarType.Date, 0),
            new("Bool(F)", VarType.Bool, 0),
            new("Dec(0)", VarType.Decimal, Dec: DecimalValue.FromDecimal(0m)),
            new("Bstr('0')", VarType.Bstr, Text: "0"),
        ];
        foreach (VariantSpec left in zeros)
        {
            foreach (VariantSpec right in zeros)
            {
                NativeVariant la = left.Build(real), ra = right.Build(real);
                NativeVariant lb = left.Build(Stand), rb = right.Build(Stand);
                NativeVariant outA = default, outB = default;
                try
                {
                    int ha = real.VarDiv(&la, &ra, &outA);
                    int hb = Stand.VarDiv(&lb, &rb, &outB);
                    if (ha != hb)
                    {
                        diffs.Add($"VarDiv({left.Name}, {right.Name}): real={OleAut.Hr(ha)} stand={OleAut.Hr(hb)}");
                    }
                    compared++;
                }
                finally
                {
                    _ = real.VariantClear(&la);
                    _ = real.VariantClear(&ra);
                    _ = real.VariantClear(&outA);
                    _ = Stand.VariantClear(&lb);
                    _ = Stand.VariantClear(&rb);
                    _ = Stand.VariantClear(&outB);
                }
            }
        }

        // 2. Overflow promotion & boundary cases across Add/Sub/Mul/Idiv/Mod/Pow.
        (string Op, nint RealPtr, nint StandPtr, VariantSpec L, VariantSpec R)[] cases =
        [
            ("VarAdd", (nint)real.VarAdd, (nint)Stand.VarAdd, new("UI1(255)", VarType.UI1, 255), new("UI1(1)", VarType.UI1, 1)),
            ("VarSub", (nint)real.VarSub, (nint)Stand.VarSub, new("UI1(0)", VarType.UI1, 0), new("UI1(1)", VarType.UI1, 1)),
            ("VarMul", (nint)real.VarMul, (nint)Stand.VarMul, new("UI1(20)", VarType.UI1, 20), new("UI1(20)", VarType.UI1, 20)),
            ("VarMul", (nint)real.VarMul, (nint)Stand.VarMul, new("UI1(200)", VarType.UI1, 200), new("UI1(200)", VarType.UI1, 200)),
            ("VarAdd", (nint)real.VarAdd, (nint)Stand.VarAdd, new("I2(Max)", VarType.I2, (ushort)short.MaxValue), new("I2(1)", VarType.I2, 1)),
            ("VarSub", (nint)real.VarSub, (nint)Stand.VarSub, new("I2(Min)", VarType.I2, unchecked((ushort)short.MinValue)), new("I2(1)", VarType.I2, 1)),
            ("VarMul", (nint)real.VarMul, (nint)Stand.VarMul, new("I2(Max)", VarType.I2, (ushort)short.MaxValue), new("I2(Max)", VarType.I2, (ushort)short.MaxValue)),
            ("VarAdd", (nint)real.VarAdd, (nint)Stand.VarAdd, new("I4(Max)", VarType.I4, int.MaxValue), new("I4(1)", VarType.I4, 1)),
            ("VarSub", (nint)real.VarSub, (nint)Stand.VarSub, new("I4(Min)", VarType.I4, unchecked((uint)int.MinValue)), new("I4(1)", VarType.I4, 1)),
            ("VarMul", (nint)real.VarMul, (nint)Stand.VarMul, new("I4(Max)", VarType.I4, int.MaxValue), new("I4(2)", VarType.I4, 2)),
            ("VarAdd", (nint)real.VarAdd, (nint)Stand.VarAdd, new("I8(Max)", VarType.I8, long.MaxValue), new("I8(1)", VarType.I8, 1)),
            ("VarSub", (nint)real.VarSub, (nint)Stand.VarSub, new("I8(Min)", VarType.I8, long.MinValue), new("I8(1)", VarType.I8, 1)),
            ("VarMul", (nint)real.VarMul, (nint)Stand.VarMul, new("I8(Max)", VarType.I8, long.MaxValue), new("I8(2)", VarType.I8, 2)),
            ("VarAdd", (nint)real.VarAdd, (nint)Stand.VarAdd, new("R4(Max)", VarType.R4, (uint)BitConverter.SingleToInt32Bits(float.MaxValue)), new("R4(Max)", VarType.R4, (uint)BitConverter.SingleToInt32Bits(float.MaxValue))),
            ("VarAdd", (nint)real.VarAdd, (nint)Stand.VarAdd, new("CY(Max)", VarType.Currency, long.MaxValue), new("CY(1)", VarType.Currency, 1)),
            ("VarAdd", (nint)real.VarAdd, (nint)Stand.VarAdd, new("Dec(Max)", VarType.Decimal, Dec: DecimalValue.FromDecimal(decimal.MaxValue)), new("Dec(1)", VarType.Decimal, Dec: DecimalValue.FromDecimal(1m))),
            ("VarMul", (nint)real.VarMul, (nint)Stand.VarMul, new("R8(1e308)", VarType.R8, BitConverter.DoubleToInt64Bits(1e308)), new("R8(10)", VarType.R8, BitConverter.DoubleToInt64Bits(10.0))),
            ("VarIdiv", (nint)real.VarIdiv, (nint)Stand.VarIdiv, new("R8(2.5)", VarType.R8, BitConverter.DoubleToInt64Bits(2.5)), new("I4(2)", VarType.I4, 2)),
            ("VarIdiv", (nint)real.VarIdiv, (nint)Stand.VarIdiv, new("R8(3.5)", VarType.R8, BitConverter.DoubleToInt64Bits(3.5)), new("I4(2)", VarType.I4, 2)),
            ("VarIdiv", (nint)real.VarIdiv, (nint)Stand.VarIdiv, new("R8(-2.5)", VarType.R8, BitConverter.DoubleToInt64Bits(-2.5)), new("I4(2)", VarType.I4, 2)),
            ("VarIdiv", (nint)real.VarIdiv, (nint)Stand.VarIdiv, new("R8(-3.5)", VarType.R8, BitConverter.DoubleToInt64Bits(-3.5)), new("I4(2)", VarType.I4, 2)),
            ("VarIdiv", (nint)real.VarIdiv, (nint)Stand.VarIdiv, new("I2(Min)", VarType.I2, unchecked((ushort)short.MinValue)), new("I2(-1)", VarType.I2, unchecked((ushort)-1))),
            ("VarIdiv", (nint)real.VarIdiv, (nint)Stand.VarIdiv, new("I4(Min)", VarType.I4, unchecked((uint)int.MinValue)), new("I4(-1)", VarType.I4, unchecked((uint)-1))),
            ("VarIdiv", (nint)real.VarIdiv, (nint)Stand.VarIdiv, new("I8(Min)", VarType.I8, long.MinValue), new("I8(-1)", VarType.I8, -1)),
            ("VarIdiv", (nint)real.VarIdiv, (nint)Stand.VarIdiv, new("I4(0)", VarType.I4, 0), new("I4(0)", VarType.I4, 0)),
            ("VarMod", (nint)real.VarMod, (nint)Stand.VarMod, new("R8(2.5)", VarType.R8, BitConverter.DoubleToInt64Bits(2.5)), new("I4(2)", VarType.I4, 2)),
            ("VarMod", (nint)real.VarMod, (nint)Stand.VarMod, new("R8(3.5)", VarType.R8, BitConverter.DoubleToInt64Bits(3.5)), new("I4(2)", VarType.I4, 2)),
            ("VarMod", (nint)real.VarMod, (nint)Stand.VarMod, new("I4(Min)", VarType.I4, unchecked((uint)int.MinValue)), new("I4(-1)", VarType.I4, unchecked((uint)-1))),
            ("VarMod", (nint)real.VarMod, (nint)Stand.VarMod, new("I8(Min)", VarType.I8, long.MinValue), new("I8(-1)", VarType.I8, -1)),
            ("VarMod", (nint)real.VarMod, (nint)Stand.VarMod, new("I4(0)", VarType.I4, 0), new("I4(0)", VarType.I4, 0)),
            ("VarPow", (nint)real.VarPow, (nint)Stand.VarPow, new("I4(0)", VarType.I4, 0), new("I4(0)", VarType.I4, 0)),
            ("VarPow", (nint)real.VarPow, (nint)Stand.VarPow, new("I4(0)", VarType.I4, 0), new("I4(-1)", VarType.I4, unchecked((uint)-1))),
            ("VarPow", (nint)real.VarPow, (nint)Stand.VarPow, new("I4(-2)", VarType.I4, unchecked((uint)-2)), new("R8(0.5)", VarType.R8, BitConverter.DoubleToInt64Bits(0.5))),
            ("VarPow", (nint)real.VarPow, (nint)Stand.VarPow, new("I4(-2)", VarType.I4, unchecked((uint)-2)), new("I4(3)", VarType.I4, 3)),
            ("VarPow", (nint)real.VarPow, (nint)Stand.VarPow, new("I4(2)", VarType.I4, 2), new("I4(1024)", VarType.I4, 1024)),
        ];
        foreach (var (op, realPtr, standPtr, left, right) in cases)
        {
            var realFn = (delegate* unmanaged<NativeVariant*, NativeVariant*, NativeVariant*, int>)realPtr;
            var standFn = (delegate* unmanaged<NativeVariant*, NativeVariant*, NativeVariant*, int>)standPtr;
            NativeVariant la = left.Build(real), ra = right.Build(real);
            NativeVariant lb = left.Build(Stand), rb = right.Build(Stand);
            NativeVariant outA = default, outB = default;
            try
            {
                int ha = realFn(&la, &ra, &outA);
                int hb = standFn(&lb, &rb, &outB);
                string imgA = ha == OleAut.S_OK ? FullVariantImage(&outA, real) : "-";
                string imgB = hb == OleAut.S_OK ? FullVariantImage(&outB, Stand) : "-";
                if (ha != hb || imgA != imgB)
                {
                    diffs.Add($"{op}({left.Name}, {right.Name}): real={OleAut.Hr(ha)} [{Payload(&outA, real)} | {imgA}] stand={OleAut.Hr(hb)} [{Payload(&outB, Stand)} | {imgB}]");
                }
                compared++;
            }
            finally
            {
                _ = real.VariantClear(&la);
                _ = real.VariantClear(&ra);
                _ = real.VariantClear(&outA);
                _ = Stand.VariantClear(&lb);
                _ = Stand.VariantClear(&rb);
                _ = Stand.VariantClear(&outB);
            }
        }

        // 3. Aliasing (result == left) for BSTR concat and scalar add.
        {
            NativeVariant la = MakeInTable(real, VarType.Bstr, 0, "ab"), ra = MakeInTable(real, VarType.Bstr, 0, "cd");
            NativeVariant lb = MakeInTable(Stand, VarType.Bstr, 0, "ab"), rb = MakeInTable(Stand, VarType.Bstr, 0, "cd");
            int ha = real.VarAdd(&la, &ra, &la);
            int hb = Stand.VarAdd(&lb, &rb, &lb);
            if (ha != hb || FullVariantImage(&la, real) != FullVariantImage(&lb, Stand))
            {
                diffs.Add($"VarAdd alias BSTR: real={OleAut.Hr(ha)} {FullVariantImage(&la, real)} stand={OleAut.Hr(hb)} {FullVariantImage(&lb, Stand)}");
            }
            _ = real.VariantClear(&la);
            _ = real.VariantClear(&ra);
            _ = Stand.VariantClear(&lb);
            _ = Stand.VariantClear(&rb);
            compared++;
        }

        Assert.True(diffs.Count == 0, $"{diffs.Count} edge-case diffs:\n" + string.Join("\n", diffs.Take(40)));
        Assert.True(compared >= 180, $"compared={compared}");
    }

    [WindowsFact]
    public void Adversarial_edge_cases_match_oleaut32()
    {
        OleAutTable real = Real();
        List<string> diffs = [];
        int compared = 0;

        // Trap 2: VarDecFromStr tricky strings + dirty output buffer.
        byte* decA = stackalloc byte[16];
        byte* decB = stackalloc byte[16];
        string[] trickyDecs =
        [
            "100.00", "100.000", "0.00e2", "0e5", "1e-30", "1e30", "1.5e-28", "2.5e-28",
            "123456789012345678901234567890", "1.2,3", "- 5", "(123.45)", "12345678901234567890123456789.5",
        ];
        foreach (string s in trickyDecs)
        {
            new Span<byte>(decA, 16).Fill(0xCD);
            new Span<byte>(decB, 16).Fill(0xCD);
            fixed (char* p = s)
            {
                int hb = Stand.VarDecFromStr(p, 0x0409, 0, decB);
                if (hb == OleAut.NotAvailableOnPlatform)
                {
                    continue;
                }
                int ha = real.VarDecFromStr(p, 0x0409, 0, decA);
                string hexA = ha == 0 ? Convert.ToHexString(new ReadOnlySpan<byte>(decA, 16)) : "-";
                string hexB = hb == 0 ? Convert.ToHexString(new ReadOnlySpan<byte>(decB, 16)) : "-";
                if (ha != hb || hexA != hexB)
                {
                    diffs.Add($"VarDecFromStr('{s}'): real={OleAut.Hr(ha)} {hexA} stand={OleAut.Hr(hb)} {hexB}");
                }
                compared++;
            }
        }

        // Trap 3: VarCmp with negative dates, mixed-length/case BSTR, non-dot LCID on numbers, NORM_IGNORECASE on numbers.
        (VariantSpec L, VariantSpec R, uint Lcid, uint Flags)[] cmpCases =
        [
            (new("Date(-1.25)", VarType.Date, BitConverter.DoubleToInt64Bits(-1.25)), new("Date(-1.5)", VarType.Date, BitConverter.DoubleToInt64Bits(-1.5)), 0x0409, 0),
            (new("Date(-0.25)", VarType.Date, BitConverter.DoubleToInt64Bits(-0.25)), new("Date(0.25)", VarType.Date, BitConverter.DoubleToInt64Bits(0.25)), 0x0409, 0),
            (new("Date(-0.25)", VarType.Date, BitConverter.DoubleToInt64Bits(-0.25)), new("Date(0.0)", VarType.Date, BitConverter.DoubleToInt64Bits(0.0)), 0x0409, 0),
            (new("I4(5)", VarType.I4, 5), new("I4(3)", VarType.I4, 3), 1031, 0),
            (new("I4(5)", VarType.I4, 5), new("I4(3)", VarType.I4, 3), 7177, 0),
            (new("I4(5)", VarType.I4, 5), new("I4(3)", VarType.I4, 3), 0x0409, 1),
            (new("Bstr('a')", VarType.Bstr, Text: "a"), new("Bstr('ab')", VarType.Bstr, Text: "ab"), 0x0409, 0),
            (new("Bstr('A')", VarType.Bstr, Text: "A"), new("Bstr('ab')", VarType.Bstr, Text: "ab"), 0x0409, 0),
            (new("Bstr('Ab')", VarType.Bstr, Text: "Ab"), new("Bstr('aB')", VarType.Bstr, Text: "aB"), 0x0409, 0),
            (new("Bstr('a1')", VarType.Bstr, Text: "a1"), new("Bstr('A2')", VarType.Bstr, Text: "A2"), 0x0409, 0),
            (new("Bstr('A1')", VarType.Bstr, Text: "A1"), new("Bstr('a2')", VarType.Bstr, Text: "a2"), 0x0409, 0),
            (new("Bstr('ab')", VarType.Bstr, Text: "ab"), new("Bstr('Abc')", VarType.Bstr, Text: "Abc"), 0x0409, 0),
            (new("Bstr('Ab')", VarType.Bstr, Text: "Ab"), new("Bstr('abc')", VarType.Bstr, Text: "abc"), 0x0409, 0),
        ];
        foreach (var (left, right, lcid, flags) in cmpCases)
        {
            NativeVariant la = left.Build(real), ra = right.Build(real);
            NativeVariant lb = left.Build(Stand), rb = right.Build(Stand);
            try
            {
                int hb = Stand.VarCmp(&lb, &rb, lcid, flags);
                if (hb == OleAut.NotAvailableOnPlatform)
                {
                    continue;
                }
                int ha = real.VarCmp(&la, &ra, lcid, flags);
                if (ha != hb)
                {
                    diffs.Add($"VarCmp({left.Name}, {right.Name}, 0x{lcid:X4}, {flags}): real={ha} stand={hb}");
                }
                compared++;
            }
            finally
            {
                _ = real.VariantClear(&la);
                _ = real.VariantClear(&ra);
                _ = Stand.VariantClear(&lb);
                _ = Stand.VariantClear(&rb);
            }
        }

        // Trap 4, 6, 7: Negative Date Add/Sub, R8/R4 non-dyadic & out-of-range + Decimal, CY fractional math.
        (string Op, nint RealPtr, nint StandPtr, VariantSpec L, VariantSpec R)[] arithCases =
        [
            ("VarAdd", (nint)real.VarAdd, (nint)Stand.VarAdd, new("Date(-1.25)", VarType.Date, BitConverter.DoubleToInt64Bits(-1.25)), new("I4(1)", VarType.I4, 1)),
            ("VarAdd", (nint)real.VarAdd, (nint)Stand.VarAdd, new("Date(-1.25)", VarType.Date, BitConverter.DoubleToInt64Bits(-1.25)), new("R8(0.5)", VarType.R8, BitConverter.DoubleToInt64Bits(0.5))),
            ("VarSub", (nint)real.VarSub, (nint)Stand.VarSub, new("Date(-1.25)", VarType.Date, BitConverter.DoubleToInt64Bits(-1.25)), new("Date(-1.5)", VarType.Date, BitConverter.DoubleToInt64Bits(-1.5))),
            ("VarAdd", (nint)real.VarAdd, (nint)Stand.VarAdd, new("R8(0.1)", VarType.R8, BitConverter.DoubleToInt64Bits(0.1)), new("Dec(0.2)", VarType.Decimal, Dec: DecimalValue.FromDecimal(0.2m))),
            ("VarAdd", (nint)real.VarAdd, (nint)Stand.VarAdd, new("R4(0.1)", VarType.R4, (uint)BitConverter.SingleToInt32Bits(0.1f)), new("Dec(0.2)", VarType.Decimal, Dec: DecimalValue.FromDecimal(0.2m))),
            ("VarAdd", (nint)real.VarAdd, (nint)Stand.VarAdd, new("R8(1e100)", VarType.R8, BitConverter.DoubleToInt64Bits(1e100)), new("Dec(0.2)", VarType.Decimal, Dec: DecimalValue.FromDecimal(0.2m))),
            ("VarAdd", (nint)real.VarAdd, (nint)Stand.VarAdd, new("CY(1.2345)", VarType.Currency, 12345), new("R8(0.123456)", VarType.R8, BitConverter.DoubleToInt64Bits(0.123456))),
            ("VarMul", (nint)real.VarMul, (nint)Stand.VarMul, new("CY(1.2345)", VarType.Currency, 12345), new("CY(2.3456)", VarType.Currency, 23456)),
            ("VarDiv", (nint)real.VarDiv, (nint)Stand.VarDiv, new("CY(10.0)", VarType.Currency, 100000), new("CY(3.0)", VarType.Currency, 30000)),
        ];
        foreach (var (op, realPtr, standPtr, left, right) in arithCases)
        {
            var realFn = (delegate* unmanaged<NativeVariant*, NativeVariant*, NativeVariant*, int>)realPtr;
            var standFn = (delegate* unmanaged<NativeVariant*, NativeVariant*, NativeVariant*, int>)standPtr;
            NativeVariant la = left.Build(real), ra = right.Build(real);
            NativeVariant lb = left.Build(Stand), rb = right.Build(Stand);
            NativeVariant outA = default, outB = default;
            try
            {
                int hb = standFn(&lb, &rb, &outB);
                if (hb == OleAut.NotAvailableOnPlatform)
                {
                    continue;
                }
                int ha = realFn(&la, &ra, &outA);
                string imgA = ha == OleAut.S_OK ? FullVariantImage(&outA, real) : "-";
                string imgB = hb == OleAut.S_OK ? FullVariantImage(&outB, Stand) : "-";
                if (ha != hb || imgA != imgB)
                {
                    diffs.Add($"{op}({left.Name}, {right.Name}): real={OleAut.Hr(ha)} [{Payload(&outA, real)}] stand={OleAut.Hr(hb)} [{Payload(&outB, Stand)}]");
                }
                compared++;
            }
            finally
            {
                _ = real.VariantClear(&la);
                _ = real.VariantClear(&ra);
                _ = real.VariantClear(&outA);
                _ = Stand.VariantClear(&lb);
                _ = Stand.VariantClear(&rb);
                _ = Stand.VariantClear(&outB);
            }
        }

        // Trap 5: Pre-populated valid result slot (holding a BSTR) passed to VarAdd (verify HRESULT and payload match).
        {
            NativeVariant la = V(VarType.I4, 10), ra = V(VarType.I4, 20);
            NativeVariant outA = MakeInTable(real, VarType.Bstr, 0, "old");
            NativeVariant outB = MakeInTable(Stand, VarType.Bstr, 0, "old");
            int ha = real.VarAdd(&la, &ra, &outA);
            int hb = Stand.VarAdd(&la, &ra, &outB);
            if (ha != hb || Payload(&outA, real) != Payload(&outB, Stand))
            {
                diffs.Add($"VarAdd pre-populated BSTR result: real={OleAut.Hr(ha)} {Payload(&outA, real)} stand={OleAut.Hr(hb)} {Payload(&outB, Stand)}");
            }
            _ = real.VariantClear(&outA);
            _ = Stand.VariantClear(&outB);
            compared++;
        }

        // Trap 8: VarRound at 15, 16, 17, 22 digits on tricky doubles.
        foreach (double x in new[] { 1.2345678901234567, 0.12345678901234567, 1e20, 1e-10, 1.005, 1.255 })
        {
            foreach (int dig in new[] { 0, 2, 15, 16, 17, 22 })
            {
                NativeVariant a = D(x), b = D(x), outA = default, outB = default;
                int ha = real.VarRound(&a, dig, &outA);
                int hb = Stand.VarRound(&b, dig, &outB);
                string imgA = ha == OleAut.S_OK ? FullVariantImage(&outA, real) : "-";
                string imgB = hb == OleAut.S_OK ? FullVariantImage(&outB, Stand) : "-";
                if (ha != hb || imgA != imgB)
                {
                    diffs.Add($"VarRound({x:R}, {dig}): real={OleAut.Hr(ha)} {outA.Double:R} ({outA.Int64:X16}) stand={OleAut.Hr(hb)} {outB.Double:R} ({outB.Int64:X16})");
                }
                compared++;
            }
        }

        // Trap 9: VarUdateFromDate half-second boundaries & VarDateFromUdate overflow/underflow rollovers.
        foreach (double d in new[] { 0.5 / 86400.0, 1.5 / 86400.0, 2.5 / 86400.0, -0.5 / 86400.0, -1.5 / 86400.0, -1.0 - (0.5 / 86400.0), -1.0 - (1.5 / 86400.0) })
        {
            OleUDate ua = default, ub = default;
            int ha = real.VarUdateFromDate(d, 0, &ua);
            int hb = Stand.VarUdateFromDate(d, 0, &ub);
            string hexA = ha == 0 ? Convert.ToHexString(new ReadOnlySpan<byte>(&ua, sizeof(OleUDate))) : "-";
            string hexB = hb == 0 ? Convert.ToHexString(new ReadOnlySpan<byte>(&ub, sizeof(OleUDate))) : "-";
            if (ha != hb || hexA != hexB)
            {
                diffs.Add($"VarUdateFromDate({d:R}): real={OleAut.Hr(ha)} {ua.St.Year}-{ua.St.Month}-{ua.St.Day} {ua.St.Hour}:{ua.St.Minute}:{ua.St.Second} stand={OleAut.Hr(hb)} {ub.St.Year}-{ub.St.Month}-{ub.St.Day} {ub.St.Hour}:{ub.St.Minute}:{ub.St.Second}");
            }
            compared++;
        }
        foreach (var (y, m, d, h, min, s) in new (ushort, ushort, ushort, ushort, ushort, ushort)[]
        {
            (2024, 1, 1, 25, 0, 0),
            (2024, 1, 1, 0, 125, 0),
            (2024, 1, 1, 0, 0, 3661),
            (2024, 1, 400, 0, 0, 0),
            (2024, 25, 1, 0, 0, 0),
            (9999, 12, 32, 0, 0, 0),
            (100, 1, 0, 0, 0, 0),
        })
        {
            OleUDate ud = new() { St = new OleSystemTime { Year = y, Month = m, Day = d, Hour = h, Minute = min, Second = s } };
            double da = 0, db = 0;
            int ha = real.VarDateFromUdate(&ud, 0, &da);
            int hb = Stand.VarDateFromUdate(&ud, 0, &db);
            if (ha != hb || (ha == 0 && BitConverter.DoubleToInt64Bits(da) != BitConverter.DoubleToInt64Bits(db)))
            {
                diffs.Add($"VarDateFromUdate({y}-{m}-{d} {h}:{min}:{s}): real={OleAut.Hr(ha)} {da:R} stand={OleAut.Hr(hb)} {db:R}");
            }
            compared++;
        }

        Assert.True(diffs.Count == 0, $"{diffs.Count} adversarial diffs:\n" + string.Join("\n", diffs.Take(40)));
        Assert.True(compared >= 75, $"compared={compared}");
    }

    [WindowsFact]
    public void Gate4_precision_signed_zero_nonfinite_and_boundary_cases_match_oleaut32()
    {
        OleAutTable real = Real();
        List<string> diffs = [];
        int compared = 0;

        // Finding 4: Signed-zero & Empty with R4(0), R4(-3.5), R8(-2.5), Bstr("-3.5") across all 7 binary ops.
        VariantSpec[] signedOps =
        [
            new("Empty", VarType.Empty),
            new("R4(0)", VarType.R4, 0),
            new("R4(-3.5)", VarType.R4, (uint)BitConverter.SingleToInt32Bits(-3.5f)),
            new("R8(0)", VarType.R8, 0),
            new("R8(-2.5)", VarType.R8, BitConverter.DoubleToInt64Bits(-2.5)),
            new("Bstr('-3.5')", VarType.Bstr, Text: "-3.5"),
            new("Bstr('0')", VarType.Bstr, Text: "0"),
        ];
        (string Name, nint RealPtr, nint StandPtr)[] binFns =
        [
            ("VarAdd", (nint)real.VarAdd, (nint)Stand.VarAdd),
            ("VarSub", (nint)real.VarSub, (nint)Stand.VarSub),
            ("VarMul", (nint)real.VarMul, (nint)Stand.VarMul),
            ("VarDiv", (nint)real.VarDiv, (nint)Stand.VarDiv),
            ("VarIdiv", (nint)real.VarIdiv, (nint)Stand.VarIdiv),
            ("VarMod", (nint)real.VarMod, (nint)Stand.VarMod),
            ("VarPow", (nint)real.VarPow, (nint)Stand.VarPow),
        ];
        foreach (var (name, realPtr, standPtr) in binFns)
        {
            var realFn = (delegate* unmanaged<NativeVariant*, NativeVariant*, NativeVariant*, int>)realPtr;
            var standFn = (delegate* unmanaged<NativeVariant*, NativeVariant*, NativeVariant*, int>)standPtr;
            foreach (VariantSpec left in signedOps)
            {
                foreach (VariantSpec right in signedOps)
                {
                    NativeVariant la = left.Build(real), ra = right.Build(real);
                    NativeVariant lb = left.Build(Stand), rb = right.Build(Stand);
                    NativeVariant outA = default, outB = default;
                    try
                    {
                        int hb = standFn(&lb, &rb, &outB);
                        if (hb == OleAut.NotAvailableOnPlatform)
                        {
                            continue;
                        }
                        int ha = realFn(&la, &ra, &outA);
                        string imgA = ha == OleAut.S_OK ? FullVariantImage(&outA, real) : "-";
                        string imgB = hb == OleAut.S_OK ? FullVariantImage(&outB, Stand) : "-";
                        if (ha != hb || imgA != imgB)
                        {
                            diffs.Add($"{name}({left.Name}, {right.Name}): real={OleAut.Hr(ha)} [{Payload(&outA, real)}] stand={OleAut.Hr(hb)} [{Payload(&outB, Stand)}]");
                        }
                        compared++;
                    }
                    finally
                    {
                        _ = real.VariantClear(&la);
                        _ = real.VariantClear(&ra);
                        _ = real.VariantClear(&outA);
                        _ = Stand.VariantClear(&lb);
                        _ = Stand.VariantClear(&rb);
                        _ = Stand.VariantClear(&outB);
                    }
                }
            }
        }

        // Finding 5: Mixed-precision VarCmp & high-precision Currency + Bstr.
        (VariantSpec L, VariantSpec R)[] mixedCmp =
        [
            (new("Dec(0.1)", VarType.Decimal, Dec: DecimalValue.FromDecimal(0.1m)), new("R4(0.1)", VarType.R4, (uint)BitConverter.SingleToInt32Bits(0.1f))),
            (new("Dec(0.1)", VarType.Decimal, Dec: DecimalValue.FromDecimal(0.1m)), new("R8(0.1)", VarType.R8, BitConverter.DoubleToInt64Bits(0.1))),
            (new("CY(0.1)", VarType.Currency, 1000), new("R4(0.1)", VarType.R4, (uint)BitConverter.SingleToInt32Bits(0.1f))),
            (new("CY(0.1)", VarType.Currency, 1000), new("R8(0.1)", VarType.R8, BitConverter.DoubleToInt64Bits(0.1))),
            (new("CY(0.1)", VarType.Currency, 1000), new("R8(0.10004)", VarType.R8, BitConverter.DoubleToInt64Bits(0.10004))),
            (new("CY(12345678.1234)", VarType.Currency, 123456781234L), new("R4(12345678.0)", VarType.R4, (uint)BitConverter.SingleToInt32Bits(12345678.0f))),
            (new("CY(0.1)", VarType.Currency, 1000), new("R8(1e100)", VarType.R8, BitConverter.DoubleToInt64Bits(1e100))),
            (new("CY(0.1)", VarType.Currency, 1000), new("R8(-1e100)", VarType.R8, BitConverter.DoubleToInt64Bits(-1e100))),
            (new("I8(2^53+1)", VarType.I8, 9007199254740993L), new("R8(2^53)", VarType.R8, BitConverter.DoubleToInt64Bits(9007199254740992.0))),
            (new("CY(Max)", VarType.Currency, long.MaxValue), new("R8(922337203685477.5807)", VarType.R8, BitConverter.DoubleToInt64Bits(922337203685477.5807))),
        ];
        foreach ((VariantSpec left, VariantSpec right) in mixedCmp)
        {
            NativeVariant la = left.Build(real), ra = right.Build(real);
            NativeVariant lb = left.Build(Stand), rb = right.Build(Stand);
            try
            {
                int hb = Stand.VarCmp(&lb, &rb, 0x0409, 0);
                if (hb != OleAut.NotAvailableOnPlatform)
                {
                    int ha = real.VarCmp(&la, &ra, 0x0409, 0);
                    if (ha != hb)
                    {
                        diffs.Add($"VarCmp({left.Name}, {right.Name}): real={ha} stand={hb}");
                    }
                    compared++;
                }
            }
            finally
            {
                _ = real.VariantClear(&la);
                _ = real.VariantClear(&ra);
                _ = Stand.VariantClear(&lb);
                _ = Stand.VariantClear(&rb);
            }
        }

        // Finding 5 & 7: High-precision CY+Bstr, Dec+Bstr, Date bounds, Bstr alpha/overflow/underflow.
        (string Op, nint RealPtr, nint StandPtr, VariantSpec L, VariantSpec R)[] extraBin =
        [
            ("VarAdd", (nint)real.VarAdd, (nint)Stand.VarAdd, new("CY(0)", VarType.Currency, 0), new("Bstr('123456789012345.6789')", VarType.Bstr, Text: "123456789012345.6789")),
            ("VarAdd", (nint)real.VarAdd, (nint)Stand.VarAdd, new("Dec(1)", VarType.Decimal, Dec: DecimalValue.FromDecimal(1m)), new("Bstr('-3.5')", VarType.Bstr, Text: "-3.5")),
            ("VarAdd", (nint)real.VarAdd, (nint)Stand.VarAdd, new("Date(2958465.0)", VarType.Date, BitConverter.DoubleToInt64Bits(2958465.0)), new("I4(1)", VarType.I4, 1)),
            ("VarSub", (nint)real.VarSub, (nint)Stand.VarSub, new("Date(-657434.0)", VarType.Date, BitConverter.DoubleToInt64Bits(-657434.0)), new("I4(1)", VarType.I4, 1)),
            ("VarAdd", (nint)real.VarAdd, (nint)Stand.VarAdd, new("I4(1)", VarType.I4, 1), new("Bstr('True')", VarType.Bstr, Text: "True")),
            ("VarAdd", (nint)real.VarAdd, (nint)Stand.VarAdd, new("I4(1)", VarType.I4, 1), new("Bstr('False')", VarType.Bstr, Text: "False")),
            ("VarAdd", (nint)real.VarAdd, (nint)Stand.VarAdd, new("I4(1)", VarType.I4, 1), new("Bstr('NaN')", VarType.Bstr, Text: "NaN")),
            ("VarAdd", (nint)real.VarAdd, (nint)Stand.VarAdd, new("I4(1)", VarType.I4, 1), new("Bstr('Infinity')", VarType.Bstr, Text: "Infinity")),
            ("VarAdd", (nint)real.VarAdd, (nint)Stand.VarAdd, new("I4(1)", VarType.I4, 1), new("Bstr('1e400')", VarType.Bstr, Text: "1e400")),
            ("VarAdd", (nint)real.VarAdd, (nint)Stand.VarAdd, new("I4(1)", VarType.I4, 1), new("Bstr('1e-400')", VarType.Bstr, Text: "1e-400")),
        ];
        foreach (var (op, realPtr, standPtr, left, right) in extraBin)
        {
            var realFn = (delegate* unmanaged<NativeVariant*, NativeVariant*, NativeVariant*, int>)realPtr;
            var standFn = (delegate* unmanaged<NativeVariant*, NativeVariant*, NativeVariant*, int>)standPtr;
            NativeVariant la = left.Build(real), ra = right.Build(real);
            NativeVariant lb = left.Build(Stand), rb = right.Build(Stand);
            NativeVariant outA = default, outB = default;
            try
            {
                int hb = standFn(&lb, &rb, &outB);
                if (hb != OleAut.NotAvailableOnPlatform)
                {
                    int ha = realFn(&la, &ra, &outA);
                    string imgA = ha == OleAut.S_OK ? FullVariantImage(&outA, real) : "-";
                    string imgB = hb == OleAut.S_OK ? FullVariantImage(&outB, Stand) : "-";
                    if (ha != hb || imgA != imgB)
                    {
                        diffs.Add($"{op}({left.Name}, {right.Name}): real={OleAut.Hr(ha)} [{Payload(&outA, real)}] stand={OleAut.Hr(hb)} [{Payload(&outB, Stand)}]");
                    }
                    compared++;
                }
            }
            finally
            {
                _ = real.VariantClear(&la);
                _ = real.VariantClear(&ra);
                _ = real.VariantClear(&outA);
                _ = Stand.VariantClear(&lb);
                _ = Stand.VariantClear(&rb);
                _ = Stand.VariantClear(&outB);
            }
        }

        // Finding 6: Non-finite (NaN, +Inf, -Inf) across VarCmp, binary, unary, and VarRound.
        VariantSpec[] nonFinite =
        [
            new("R4(NaN)", VarType.R4, (uint)BitConverter.SingleToInt32Bits(float.NaN)),
            new("R4(+Inf)", VarType.R4, (uint)BitConverter.SingleToInt32Bits(float.PositiveInfinity)),
            new("R4(-Inf)", VarType.R4, (uint)BitConverter.SingleToInt32Bits(float.NegativeInfinity)),
            new("R8(NaN)", VarType.R8, BitConverter.DoubleToInt64Bits(double.NaN)),
            new("R8(+Inf)", VarType.R8, BitConverter.DoubleToInt64Bits(double.PositiveInfinity)),
            new("R8(-Inf)", VarType.R8, BitConverter.DoubleToInt64Bits(double.NegativeInfinity)),
        ];
        VariantSpec one = new("I4(1)", VarType.I4, 1);
        foreach (VariantSpec nf in nonFinite)
        {
            // VarCmp vs I4(1), itself, and Bstr("a")
            foreach (VariantSpec other in new[] { one, nf, new VariantSpec("Bstr('a')", VarType.Bstr, Text: "a") })
            {
                NativeVariant la = nf.Build(real), ra = other.Build(real);
                NativeVariant lb = nf.Build(Stand), rb = other.Build(Stand);
                try
                {
                    int hb = Stand.VarCmp(&lb, &rb, 0x0409, 0);
                    if (hb != OleAut.NotAvailableOnPlatform)
                    {
                        int ha = real.VarCmp(&la, &ra, 0x0409, 0);
                        if (ha != hb)
                        {
                            diffs.Add($"VarCmp({nf.Name}, {other.Name}): real={OleAut.Hr(ha)} ({ha}) stand={OleAut.Hr(hb)} ({hb})");
                        }
                        compared++;
                    }
                }
                finally
                {
                    _ = real.VariantClear(&la);
                    _ = real.VariantClear(&ra);
                    _ = Stand.VariantClear(&lb);
                    _ = Stand.VariantClear(&rb);
                }
            }
            // Unary ops + VarRound
            foreach (var (uName, rPtr, sPtr) in new (string, nint, nint)[]
            {
                ("VarNeg", (nint)real.VarNeg, (nint)Stand.VarNeg),
                ("VarAbs", (nint)real.VarAbs, (nint)Stand.VarAbs),
                ("VarInt", (nint)real.VarInt, (nint)Stand.VarInt),
                ("VarFix", (nint)real.VarFix, (nint)Stand.VarFix),
            })
            {
                var rFn = (delegate* unmanaged<NativeVariant*, NativeVariant*, int>)rPtr;
                var sFn = (delegate* unmanaged<NativeVariant*, NativeVariant*, int>)sPtr;
                NativeVariant a = nf.Build(real), b = nf.Build(Stand), outA = default, outB = default;
                int hb = sFn(&b, &outB);
                if (hb != OleAut.NotAvailableOnPlatform)
                {
                    int ha = rFn(&a, &outA);
                    string imgA = ha == 0 ? FullVariantImage(&outA, real) : "-";
                    string imgB = hb == 0 ? FullVariantImage(&outB, Stand) : "-";
                    if (ha != hb || imgA != imgB)
                    {
                        diffs.Add($"{uName}({nf.Name}): real={OleAut.Hr(ha)} {Payload(&outA, real)} stand={OleAut.Hr(hb)} {Payload(&outB, Stand)}");
                    }
                    compared++;
                }
            }
            {
                NativeVariant a = nf.Build(real), b = nf.Build(Stand), outA = default, outB = default;
                int hb = Stand.VarRound(&b, 2, &outB);
                if (hb != OleAut.NotAvailableOnPlatform)
                {
                    int ha = real.VarRound(&a, 2, &outA);
                    string imgA = ha == 0 ? FullVariantImage(&outA, real) : "-";
                    string imgB = hb == 0 ? FullVariantImage(&outB, Stand) : "-";
                    if (ha != hb || imgA != imgB)
                    {
                        diffs.Add($"VarRound({nf.Name}, 2): real={OleAut.Hr(ha)} {Payload(&outA, real)} stand={OleAut.Hr(hb)} {Payload(&outB, Stand)}");
                    }
                    compared++;
                }
            }
        }

        // Finding 7: VarNeg(Date(Max)), VarRound(R4, 16), VarRound(1e300, 10), VarRound(..., 29).
        {
            NativeVariant dtMax = new() { Vt = (ushort)VarType.Date, Double = 2958465.0 };
            NativeVariant outA = default, outB = default;
            int ha = real.VarNeg(&dtMax, &outA);
            int hb = Stand.VarNeg(&dtMax, &outB);
            if (ha != hb || (ha == 0 && FullVariantImage(&outA, real) != FullVariantImage(&outB, Stand)))
            {
                diffs.Add($"VarNeg(Date(2958465)): real={OleAut.Hr(ha)} {Payload(&outA, real)} stand={OleAut.Hr(hb)} {Payload(&outB, Stand)}");
            }
            compared++;
        }
        foreach ((VariantSpec spec, int dig) in new (VariantSpec, int)[]
        {
            (new("R4(1.234567)", VarType.R4, (uint)BitConverter.SingleToInt32Bits(1.234567f)), 16),
            (new("R4(1e-18)", VarType.R4, (uint)BitConverter.SingleToInt32Bits(1e-18f)), 16),
            (new("R8(1e300)", VarType.R8, BitConverter.DoubleToInt64Bits(1e300)), 10),
            (new("Dec(1.5)", VarType.Decimal, Dec: DecimalValue.FromDecimal(1.5m)), 29),
            (new("CY(1.5)", VarType.Currency, 15000), 29),
            (new("I4(5)", VarType.I4, 5), 29),
            (new("I8(5)", VarType.I8, 5), 29),
        })
        {
            NativeVariant a = spec.Build(real), b = spec.Build(Stand), outA = default, outB = default;
            int hb = Stand.VarRound(&b, dig, &outB);
            if (hb != OleAut.NotAvailableOnPlatform)
            {
                int ha = real.VarRound(&a, dig, &outA);
                string imgA = ha == 0 ? FullVariantImage(&outA, real) : "-";
                string imgB = hb == 0 ? FullVariantImage(&outB, Stand) : "-";
                if (ha != hb || imgA != imgB)
                {
                    diffs.Add($"VarRound({spec.Name}, {dig}): real={OleAut.Hr(ha)} {Payload(&outA, real)} stand={OleAut.Hr(hb)} {Payload(&outB, Stand)}");
                }
                compared++;
            }
        }

        // Finding 7: VarDecFromStr carry-and-divide at max96, trailing/double commas, underflow forms.
        byte* dA = stackalloc byte[16];
        byte* dB = stackalloc byte[16];
        foreach (string s in new[]
        {
            "7922816251426433759354395033.55",
            "7922816251426433759354395033.54",
            "1,", "1,,2", "-1e-30",
            "0.000000000000000000000000000001",
            "0.00000000000000000000000000006",
            "0.000000000000000000000000000051",
        })
        {
            new Span<byte>(dA, 16).Clear();
            new Span<byte>(dB, 16).Clear();
            fixed (char* p = s)
            {
                int hb = Stand.VarDecFromStr(p, 0x0409, 0, dB);
                if (hb != OleAut.NotAvailableOnPlatform)
                {
                    int ha = real.VarDecFromStr(p, 0x0409, 0, dA);
                    string hexA = ha == 0 ? Convert.ToHexString(new ReadOnlySpan<byte>(dA, 16)) : "-";
                    string hexB = hb == 0 ? Convert.ToHexString(new ReadOnlySpan<byte>(dB, 16)) : "-";
                    if (ha != hb || hexA != hexB)
                    {
                        diffs.Add($"VarDecFromStr('{s}'): real={OleAut.Hr(ha)} {hexA} stand={OleAut.Hr(hb)} {hexB}");
                    }
                    compared++;
                }
            }
        }

        // Finding 1: Verify 0x0000 / 0x0400 on VarDecFromStr & VarBstrFromDec for locale-invariant integer decimals.
        foreach (uint lcid in new uint[] { 0x0000, 0x0400 })
        {
            new Span<byte>(dA, 16).Clear();
            new Span<byte>(dB, 16).Clear();
            fixed (char* p = "-123456")
            {
                int ha = real.VarDecFromStr(p, lcid, 0, dA);
                int hb = Stand.VarDecFromStr(p, lcid, 0, dB);
                string hexA = ha == 0 ? Convert.ToHexString(new ReadOnlySpan<byte>(dA, 16)) : "-";
                string hexB = hb == 0 ? Convert.ToHexString(new ReadOnlySpan<byte>(dB, 16)) : "-";
                if (ha != hb || hexA != hexB)
                {
                    diffs.Add($"VarDecFromStr('-123456', 0x{lcid:X4}): real={OleAut.Hr(ha)} {hexA} stand={OleAut.Hr(hb)} {hexB}");
                }
                compared++;
            }
            nint ba = 0, bb = 0;
            int hba = real.VarBstrFromDec(dA, lcid, 0, &ba);
            int hbb = Stand.VarBstrFromDec(dB, lcid, 0, &bb);
            try
            {
                string sa = hba == 0 && ba != 0 ? new string((char*)ba, 0, (int)real.SysStringLen(ba)) : "-";
                string sb = hbb == 0 && bb != 0 ? new string((char*)bb, 0, (int)Stand.SysStringLen(bb)) : "-";
                if (hba != hbb || sa != sb)
                {
                    diffs.Add($"VarBstrFromDec(-123456, 0x{lcid:X4}): real={OleAut.Hr(hba)} '{sa}' stand={OleAut.Hr(hbb)} '{sb}'");
                }
                compared++;
            }
            finally
            {
                if (ba != 0)
                {
                    real.SysFreeString(ba);
                }
                if (bb != 0)
                {
                    Stand.SysFreeString(bb);
                }
            }
        }

        Assert.True(diffs.Count == 0, $"{diffs.Count} Gate4 diffs (first 40):\n" + string.Join("\n", diffs.Take(40)));
        Assert.True(compared >= 350, $"compared={compared}");
    }

    [WindowsFact]
    public void VariantChangeTypeEx_float_decimal_conversions_and_ace_compare_match_oleaut32()
    {
        // evidence/r-q86-ready-gate/multi-dot-numeric-and-float-decimal-compare-accdb (753b8196ea.a1 calls 57..70):
        // Verify portable StandIns VariantChangeTypeEx (R4/R8 -> Decimal, Decimal -> R8, Decimal -> Decimal)
        // and the ACE float-vs-Decimal comparison algorithm produce identical outcomes to Windows oleaut32.dll.
        OleAutTable real = Real();
        List<string> diffs = [];
        int compared = 0;

        double pi = Math.Atan(1.0) * 4.0;
        double decLimit = 79228162514264337593543950336.0; // 2^96
        double[] r8Cases =
        [
            0.0, -0.0, 1.0, 1.5, 0.1, pi, 3.141592653589793, 3.14159265358979,
            1e-29, -1e-29, 4.9e-29, 5e-29, Math.BitIncrement(5e-29), 5.00000000000001e-29, 1e-28, -1e-28,
            7.92281625142643e28, Math.BitDecrement(decLimit), -Math.BitDecrement(decLimit),
            decLimit, -decLimit, (double)decimal.MaxValue, 1e30, -1e30, 1e308, -1e308,
            double.NaN, double.PositiveInfinity, double.NegativeInfinity,
        ];
        float[] r4Cases =
        [
            0f, -0f, 1.5f, 0.1f, 1.2345678f, 1e-29f, 5e-29f, 1e-28f,
            1.234567e-23f, 9.999999e-23f, MathF.BitDecrement(1e-22f), 1e-22f, MathF.BitIncrement(1e-22f),
            -MathF.BitDecrement(1e-22f), -1e-22f,
            MathF.BitDecrement((float)decLimit), (float)decLimit, -(float)decLimit,
            1e30f, -1e30f, float.MaxValue, float.NaN, float.PositiveInfinity, float.NegativeInfinity,
        ];
        decimal[] decCases =
        [
            0m, -0.0m, 0.0m, 1m, 1.0m, 1.5m, 2.0m, 0.1m, 3.141592653589793m, 3.14159265358979m,
            1.234568m, 1.2345678m, 0.0000000000000000000000000001m,
            7.9228162514264337593543950335m, -7.9228162514264337593543950335m,
            79.228162514264337593543950335m, 792.28162514264337593543950335m,
            7922.8162514264337593543950335m, 79228.162514264337593543950335m, 792281.62514264337593543950335m,
            decimal.MaxValue, decimal.MaxValue - 1m, decimal.MinValue,
        ];

        foreach (double d in r8Cases)
        {
            NativeVariant src = new() { Vt = (ushort)VarType.R8, Double = d };
            NativeVariant outReal = default, outStand = default;
            int hrReal = real.VariantChangeTypeEx(&outReal, &src, 0x0409, 0, (ushort)VarType.Decimal);
            int hrStand = Stand.VariantChangeTypeEx(&outStand, &src, 0x0409, 0, (ushort)VarType.Decimal);
            if (hrReal != hrStand || (hrReal == 0 && FullVariantImage(&outReal, real) != FullVariantImage(&outStand, Stand)))
            {
                diffs.Add($"R8({d:R}) -> Dec: real={OleAut.Hr(hrReal)} [{Payload(&outReal, real)}] stand={OleAut.Hr(hrStand)} [{Payload(&outStand, Stand)}]");
            }
            compared++;
        }

        foreach (float f in r4Cases)
        {
            NativeVariant src = default;
            src.Vt = (ushort)VarType.R4;
            *(float*)&src.Int64 = f;
            NativeVariant outReal = default, outStand = default;
            int hrReal = real.VariantChangeTypeEx(&outReal, &src, 0x0409, 0, (ushort)VarType.Decimal);
            int hrStand = Stand.VariantChangeTypeEx(&outStand, &src, 0x0409, 0, (ushort)VarType.Decimal);
            if (hrReal != hrStand || (hrReal == 0 && FullVariantImage(&outReal, real) != FullVariantImage(&outStand, Stand)))
            {
                diffs.Add($"R4({f:R}) -> Dec: real={OleAut.Hr(hrReal)} [{Payload(&outReal, real)}] stand={OleAut.Hr(hrStand)} [{Payload(&outStand, Stand)}]");
            }
            compared++;
        }

        foreach (decimal dec in decCases)
        {
            NativeVariant src = default;
            StandIns.WriteVariantDecimal(&src, DecimalValue.FromDecimal(dec));
            NativeVariant outReal = default, outStand = default;
            int hrReal = real.VariantChangeTypeEx(&outReal, &src, 0x0409, 0, (ushort)VarType.R8);
            int hrStand = Stand.VariantChangeTypeEx(&outStand, &src, 0x0409, 0, (ushort)VarType.R8);
            if (hrReal != hrStand || (hrReal == 0 && BitConverter.DoubleToInt64Bits(outReal.Double) != BitConverter.DoubleToInt64Bits(outStand.Double)))
            {
                diffs.Add($"Dec({dec}) -> R8: real={OleAut.Hr(hrReal)} {outReal.Double:R} stand={OleAut.Hr(hrStand)} {outStand.Double:R}");
            }
            compared++;
        }

        // Corrupt Decimal (scale 29) -> R8 must return E_INVALIDARG in both.
        NativeVariant corruptDec = default;
        corruptDec.Vt = (ushort)VarType.Decimal;
        ((byte*)&corruptDec)[TargetDeclarations.WindowsX64.Decimal.ScaleOffset] = 29;
        NativeVariant corruptReal = default, corruptStand = default;
        int hrCorruptReal = real.VariantChangeTypeEx(&corruptReal, &corruptDec, 0x0409, 0, (ushort)VarType.R8);
        int hrCorruptStand = Stand.VariantChangeTypeEx(&corruptStand, &corruptDec, 0x0409, 0, (ushort)VarType.R8);
        if (hrCorruptReal != hrCorruptStand)
        {
            diffs.Add($"CorruptDec -> R8: real={OleAut.Hr(hrCorruptReal)} stand={OleAut.Hr(hrCorruptStand)}");
        }
        compared++;

        // Verify the full ACE float-vs-Decimal compare algorithm matches across every finite R8/R4 x Decimal pair.
        static int AceCompare(OleAutTable t, NativeVariant a, NativeVariant b)
        {
            NativeVariant ca = default, cb = default;
            int hr = t.VariantChangeTypeEx(&ca, &a, 0x0409, 0, (ushort)VarType.Decimal);
            int cmp = hr < 0 ? hr : (hr = t.VariantChangeTypeEx(&cb, &b, 0x0409, 0, (ushort)VarType.Decimal)) < 0 ? hr : t.VarCmp(&ca, &cb, 0x0409, 0);
            if (cmp == OleAut.DISP_E_OVERFLOW)
            {
                ca = default;
                cb = default;
                hr = t.VariantChangeTypeEx(&ca, &a, 0x0409, 0, (ushort)VarType.R8);
                cmp = hr < 0 ? hr : (hr = t.VariantChangeTypeEx(&cb, &b, 0x0409, 0, (ushort)VarType.R8)) < 0 ? hr : t.VarCmp(&ca, &cb, 0x0409, 0);
            }
            return cmp;
        }

        foreach (decimal dec in decCases)
        {
            NativeVariant dv = default;
            StandIns.WriteVariantDecimal(&dv, DecimalValue.FromDecimal(dec));
            foreach (double d in r8Cases.Where(double.IsFinite))
            {
                NativeVariant rv = new() { Vt = (ushort)VarType.R8, Double = d };
                int r1 = AceCompare(real, rv, dv), s1 = AceCompare(Stand, rv, dv);
                int r2 = AceCompare(real, dv, rv), s2 = AceCompare(Stand, dv, rv);
                if (r1 != s1 || r2 != s2)
                {
                    diffs.Add($"AceCompare(R8 {d:R}, Dec {dec}): real=({r1},{r2}) stand=({s1},{s2})");
                }
                compared += 2;
            }
            foreach (float f in r4Cases.Where(float.IsFinite))
            {
                NativeVariant fv = default;
                fv.Vt = (ushort)VarType.R4;
                *(float*)&fv.Int64 = f;
                int r1 = AceCompare(real, fv, dv), s1 = AceCompare(Stand, fv, dv);
                int r2 = AceCompare(real, dv, fv), s2 = AceCompare(Stand, dv, fv);
                if (r1 != s1 || r2 != s2)
                {
                    diffs.Add($"AceCompare(R4 {f:R}, Dec {dec}): real=({r1},{r2}) stand=({s1},{s2})");
                }
                compared += 2;
            }
        }

        // Dirty dest (pre-populated BSTR) on S_OK, DISP_E_OVERFLOW, and E_INVALIDARG, plus in-place (dest == src).
        (string Label, NativeVariant Src, VarType Target)[] dirtyAndInPlace =
        [
            ("R8(3.14)->Dec", new NativeVariant { Vt = (ushort)VarType.R8, Double = 3.14 }, VarType.Decimal),
            ("R8(1e30)->Dec", new NativeVariant { Vt = (ushort)VarType.R8, Double = 1e30 }, VarType.Decimal),
            ("R4(0.1f)->Dec", MakeR4(0.1f), VarType.Decimal),
            ("R4(1e30f)->Dec", MakeR4(1e30f), VarType.Decimal),
            ("Dec(1.5)->R8", MakeDec(1.5m), VarType.R8),
            ("CorruptDec->R8", corruptDec, VarType.R8),
        ];
        static NativeVariant MakeR4(float f)
        {
            NativeVariant v = default;
            v.Vt = (ushort)VarType.R4;
            *(float*)&v.Int64 = f;
            return v;
        }
        static NativeVariant MakeDec(decimal m)
        {
            NativeVariant v = default;
            StandIns.WriteVariantDecimal(&v, DecimalValue.FromDecimal(m));
            return v;
        }
        foreach (var (label, srcVal, targetVt) in dirtyAndInPlace)
        {
            NativeVariant sA = srcVal, sB = srcVal;
            NativeVariant dirtyA = MakeInTable(real, VarType.Bstr, 0, "stale");
            NativeVariant dirtyB = MakeInTable(Stand, VarType.Bstr, 0, "stale");
            try
            {
                int hrA = real.VariantChangeTypeEx(&dirtyA, &sA, 0x0409, 0, (ushort)targetVt);
                int hrB = Stand.VariantChangeTypeEx(&dirtyB, &sB, 0x0409, 0, (ushort)targetVt);
                if (hrA != hrB || Payload(&dirtyA, real) != Payload(&dirtyB, Stand))
                {
                    diffs.Add($"DirtyDest {label}: real={OleAut.Hr(hrA)} [{Payload(&dirtyA, real)}] stand={OleAut.Hr(hrB)} [{Payload(&dirtyB, Stand)}]");
                }
                compared++;
            }
            finally
            {
                _ = real.VariantClear(&dirtyA);
                _ = Stand.VariantClear(&dirtyB);
            }

            NativeVariant inPlaceA = srcVal, inPlaceB = srcVal;
            int ipA = real.VariantChangeTypeEx(&inPlaceA, &inPlaceA, 0x0409, 0, (ushort)targetVt);
            int ipB = Stand.VariantChangeTypeEx(&inPlaceB, &inPlaceB, 0x0409, 0, (ushort)targetVt);
            if (ipA != ipB || (ipA == 0 && FullVariantImage(&inPlaceA, real) != FullVariantImage(&inPlaceB, Stand)))
            {
                diffs.Add($"InPlace {label}: real={OleAut.Hr(ipA)} [{Payload(&inPlaceA, real)}] stand={OleAut.Hr(ipB)} [{Payload(&inPlaceB, Stand)}]");
            }
            compared++;
        }

        Assert.True(diffs.Count == 0, $"{diffs.Count} float-Decimal diffs (first 30):\n" + string.Join("\n", diffs.Take(30)));
        Assert.True(compared >= 1000, $"compared={compared}");
    }

    [WindowsFact]
    public void SafeArrayRedim_matches_oleaut32_across_1d_2d_grow_shrink_and_locked()
    {
        OleAutTable real = Real();
        List<string> diffs = [];

        static string RunRedimScenario(OleAutTable t, VarType vt, (int Lower, int Count)[] initDims, SafeArrayBound redimBound, bool lockFirst)
        {
            var bounds = stackalloc SafeArrayBound[initDims.Length];
            for (int i = 0; i < initDims.Length; i++)
            {
                bounds[i] = new SafeArrayBound { Lower = initDims[i].Lower, Count = (uint)initDims[i].Count };
            }
            nint psa = t.SafeArrayCreate((ushort)vt, (uint)initDims.Length, bounds);
            Assert.NotEqual(0, psa);
            try
            {
                void* data;
                Assert.Equal(OleAut.S_OK, t.SafeArrayAccessData(psa, &data));
                long initCount = 1;
                foreach (var (_, c) in initDims) initCount *= c;
                if (vt == VarType.I4)
                {
                    for (int i = 0; i < initCount; i++) ((int*)data)[i] = 100 + i;
                }
                else if (vt == VarType.Bstr)
                {
                    for (int i = 0; i < initCount; i++)
                    {
                        string s = "el" + i;
                        fixed (char* p = s) ((nint*)data)[i] = t.SysAllocStringByteLen((byte*)p, (uint)(s.Length * 2));
                    }
                }
                Assert.Equal(OleAut.S_OK, t.SafeArrayUnaccessData(psa));

                if (lockFirst)
                {
                    Assert.Equal(OleAut.S_OK, t.SafeArrayLock(psa));
                }
                SafeArrayBound b = redimBound;
                int hr = t.SafeArrayRedim(psa, &b);
                if (lockFirst)
                {
                    Assert.Equal(OleAut.S_OK, t.SafeArrayUnlock(psa));
                }

                var sb = new System.Text.StringBuilder();
                sb.Append($"hr={OleAut.Hr(hr)}");
                for (uint dim = 1; dim <= initDims.Length; dim++)
                {
                    int lb = 0, ub = 0;
                    _ = t.SafeArrayGetLBound(psa, dim, &lb);
                    _ = t.SafeArrayGetUBound(psa, dim, &ub);
                    sb.Append($" [{dim}:{lb}..{ub}]");
                }
                Assert.Equal(OleAut.S_OK, t.SafeArrayAccessData(psa, &data));
                long total = 1;
                for (uint dim = 1; dim <= initDims.Length; dim++)
                {
                    int lb = 0, ub = 0;
                    _ = t.SafeArrayGetLBound(psa, dim, &lb);
                    _ = t.SafeArrayGetUBound(psa, dim, &ub);
                    total *= (ub - lb + 1);
                }
                if (vt == VarType.I4)
                {
                    for (int i = 0; i < total; i++) sb.Append(' ').Append(((int*)data)[i]);
                }
                else if (vt == VarType.Bstr)
                {
                    for (int i = 0; i < total; i++)
                    {
                        nint bs = ((nint*)data)[i];
                        sb.Append(' ').Append(bs == 0 ? "null" : new string((char*)bs, 0, (int)t.SysStringLen(bs)));
                    }
                }
                Assert.Equal(OleAut.S_OK, t.SafeArrayUnaccessData(psa));
                return sb.ToString();
            }
            finally
            {
                Assert.Equal(OleAut.S_OK, t.SafeArrayDestroy(psa));
            }
        }

        (string Name, VarType Vt, (int, int)[] Dims, SafeArrayBound Redim, bool Lock)[] cases =
        [
            ("1D-I4-grow", VarType.I4, [(0, 3)], new SafeArrayBound { Lower = 0, Count = 5 }, false),
            ("1D-I4-shrink", VarType.I4, [(1, 5)], new SafeArrayBound { Lower = 1, Count = 2 }, false),
            ("1D-I4-same-lower", VarType.I4, [(0, 3)], new SafeArrayBound { Lower = 5, Count = 3 }, false),
            ("1D-I4-locked", VarType.I4, [(0, 2)], new SafeArrayBound { Lower = 0, Count = 1 }, true),
            ("2D-I4-grow", VarType.I4, [(0, 2), (0, 2)], new SafeArrayBound { Lower = 0, Count = 3 }, false),
            ("2D-I4-shrink", VarType.I4, [(0, 2), (1, 3)], new SafeArrayBound { Lower = 1, Count = 1 }, false),
            ("1D-BSTR-shrink", VarType.Bstr, [(0, 4)], new SafeArrayBound { Lower = 0, Count = 2 }, false),
            ("1D-BSTR-grow", VarType.Bstr, [(0, 2)], new SafeArrayBound { Lower = 0, Count = 4 }, false),
        ];

        foreach (var (name, vt, dims, redim, lockFirst) in cases)
        {
            string rImg = RunRedimScenario(real, vt, dims, redim, lockFirst);
            string sImg = RunRedimScenario(Stand, vt, dims, redim, lockFirst);
            if (rImg != sImg)
            {
                diffs.Add($"{name}:\n  real:  {rImg}\n  stand: {sImg}");
            }
        }
        // Null args & FADF_AUTO / FADF_STATIC / FADF_EMBEDDED / FADF_FIXEDSIZE parity.
        SafeArrayBound dummy = new() { Lower = 0, Count = 1 };
        Assert.Equal(real.SafeArrayRedim(0, &dummy), Stand.SafeArrayRedim(0, &dummy));
        foreach (ushort flag in new ushort[] { 0x0001 /* FADF_AUTO */, 0x0002 /* FADF_STATIC */, 0x0004 /* FADF_EMBEDDED */, 0x0010 /* FADF_FIXEDSIZE */ })
        {
            SafeArrayBound b0 = new() { Lower = 0, Count = 2 };
            nint rPsa = real.SafeArrayCreate((ushort)VarType.I4, 1, &b0);
            nint sPsa = Stand.SafeArrayCreate((ushort)VarType.I4, 1, &b0);
            try
            {
                *(ushort*)(rPsa + 2) |= flag;
                *(ushort*)(sPsa + 2) |= flag;
                SafeArrayBound grow = new() { Lower = 0, Count = 4 };
                Assert.Equal(real.SafeArrayRedim(rPsa, &grow), Stand.SafeArrayRedim(sPsa, &grow));
            }
            finally
            {
                *(ushort*)(rPsa + 2) &= (ushort)~flag;
                *(ushort*)(sPsa + 2) &= (ushort)~flag;
                _ = real.SafeArrayDestroy(rPsa);
                _ = Stand.SafeArrayDestroy(sPsa);
            }
        }
        Assert.True(diffs.Count == 0, string.Join("\n", diffs));
    }

    [WindowsFact]
    public void VariantChangeTypeEx_extended_matrix_and_VarDateFromStr_match_oleaut32()
    {
        OleAutTable real = Real();
        List<string> diffs = [];
        int compared = 0;

        uint[] lcids = [1033, 7177, 2057, 1031, 1036, 1055, 0x007F, 0x0C0A, 0x0410, 0x0413, 0x0416, 0x0419, 0x041D];
        VarType[] targets =
        [
            VarType.UI1, VarType.I2, VarType.I4, VarType.I8, VarType.R4, VarType.R8,
            VarType.Currency, VarType.Date, VarType.Bool, VarType.Decimal, VarType.Bstr,
        ];
        VariantSpec[] extendedSources =
        [
            new("Empty", VarType.Empty),
            new("Null", VarType.Null),
            new("I4(5)", VarType.I4, 5),
            new("I4(-1)", VarType.I4, unchecked((uint)-1)),
            new("I8(9007199254740993)", VarType.I8, 9007199254740993L),
            new("I8(Max)", VarType.I8, long.MaxValue),
            new("R4(-0)", VarType.R4, (uint)BitConverter.SingleToInt32Bits(-0.0f)),
            new("R4(1.5)", VarType.R4, (uint)BitConverter.SingleToInt32Bits(1.5f)),
            new("R4(1e-4)", VarType.R4, (uint)BitConverter.SingleToInt32Bits(1e-4f)),
            new("R4(1e-7)", VarType.R4, (uint)BitConverter.SingleToInt32Bits(1e-7f)),
            new("R4(1.23e-6)", VarType.R4, (uint)BitConverter.SingleToInt32Bits(1.23e-6f)),
            new("R8(-0)", VarType.R8, BitConverter.DoubleToInt64Bits(-0.0)),
            new("R8(1/3)", VarType.R8, BitConverter.DoubleToInt64Bits(1.0 / 3.0)),
            new("R8(1e-4)", VarType.R8, BitConverter.DoubleToInt64Bits(1e-4)),
            new("R8(1e-5)", VarType.R8, BitConverter.DoubleToInt64Bits(1e-5)),
            new("R8(1e-14)", VarType.R8, BitConverter.DoubleToInt64Bits(1e-14)),
            new("R8(1e-15)", VarType.R8, BitConverter.DoubleToInt64Bits(1e-15)),
            new("R8(1.234567e-10)", VarType.R8, BitConverter.DoubleToInt64Bits(1.234567e-10)),
            new("R8(1.23456789e-10)", VarType.R8, BitConverter.DoubleToInt64Bits(1.23456789e-10)),
            new("R8(1e15)", VarType.R8, BitConverter.DoubleToInt64Bits(1e15)),
            new("R8(4.94e-324)", VarType.R8, BitConverter.DoubleToInt64Bits(double.Epsilon)),
            new("CY(0)", VarType.Currency, 0),
            new("CY(0.5)", VarType.Currency, 5000),
            new("CY(2.5)", VarType.Currency, 25000),
            new("CY(-0.5)", VarType.Currency, -5000),
            new("CY(-1.5)", VarType.Currency, -15000),
            new("CY(-2.5)", VarType.Currency, -25000),
            new("CY(12.3456)", VarType.Currency, 123456),
            new("Date(0)", VarType.Date, BitConverter.DoubleToInt64Bits(0.0)),
            new("Date(0.999999)", VarType.Date, BitConverter.DoubleToInt64Bits(0.999999)),
            new("Date(-657434)", VarType.Date, BitConverter.DoubleToInt64Bits(-657434.0)),
            new("Date(45356)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0)),
            new("Date(45356.58829861111)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)),
            new("Date(-1.25)", VarType.Date, BitConverter.DoubleToInt64Bits(-1.25)),
            new("Bool(T)", VarType.Bool, 0xFFFF),
            new("Bool(F)", VarType.Bool, 0),
            new("Dec(0)", VarType.Decimal, Dec: DecimalValue.FromDecimal(0m)),
            new("Dec(123.45)", VarType.Decimal, Dec: DecimalValue.FromDecimal(123.45m)),
            new("Dec(-79228162514264337593543.950335)", VarType.Decimal, Dec: DecimalValue.FromDecimal(-79228162514264337593543.950335m)),
            new("Dec(0.00005)", VarType.Decimal, Dec: DecimalValue.FromDecimal(0.00005m)),
            new("Dec(0.00015)", VarType.Decimal, Dec: DecimalValue.FromDecimal(0.00015m)),
            new("Bstr('')", VarType.Bstr, Text: ""),
            new("Bstr('abc')", VarType.Bstr, Text: "abc"),
            new("Bstr('123.45')", VarType.Bstr, Text: "123.45"),
            new("Bstr('123,45')", VarType.Bstr, Text: "123,45"),
            new("Bstr('$12.34')", VarType.Bstr, Text: "$12.34"),
            new("Bstr('£12.34')", VarType.Bstr, Text: "\u00A312.34"),
            new("Bstr('(12)')", VarType.Bstr, Text: "(12)"),
            new("Bstr('5-')", VarType.Bstr, Text: "5-"),
            new("Bstr('1d3')", VarType.Bstr, Text: "1d3"),
            new("Bstr('&H10')", VarType.Bstr, Text: "&H10"),
            new("Bstr('-&H10')", VarType.Bstr, Text: "-&H10"),
            new("Bstr('+&H10')", VarType.Bstr, Text: "+&H10"),
            new("Bstr('&H7FFF')", VarType.Bstr, Text: "&H7FFF"),
            new("Bstr('&H8000')", VarType.Bstr, Text: "&H8000"),
            new("Bstr('&HFFFF')", VarType.Bstr, Text: "&HFFFF"),
            new("Bstr('&H10000')", VarType.Bstr, Text: "&H10000"),
            new("Bstr('&H80000000')", VarType.Bstr, Text: "&H80000000"),
            new("Bstr('&HFFFFFFFF')", VarType.Bstr, Text: "&HFFFFFFFF"),
            new("Bstr('&O17')", VarType.Bstr, Text: "&O17"),
            new("Bstr('True')", VarType.Bstr, Text: "True"),
            new("Bstr('False')", VarType.Bstr, Text: "False"),
            new("Bstr('#TRUE#')", VarType.Bstr, Text: "#TRUE#"),
            new("Bstr('1 2')", VarType.Bstr, Text: "1 2"),
            new("Bstr('2024-03-05')", VarType.Bstr, Text: "2024-03-05"),
            new("Bstr('12\\0abc')", VarType.Bstr, Text: "12\0abc"),
            new("Bstr('12.5\\0xyz')", VarType.Bstr, Text: "12.5\0xyz"),
            new("Bstr('2024-03-05\\0garb')", VarType.Bstr, Text: "2024-03-05\0garb"),
        ];

        foreach (uint lcid in lcids)
        {
            foreach (VariantSpec srcSpec in extendedSources)
            {
                foreach (VarType target in targets)
                {
                    NativeVariant sa = srcSpec.Build(real), sb = srcSpec.Build(Stand);
                    NativeVariant oa = default, ob = default;
                    try
                    {
                        int hb = Stand.VariantChangeTypeEx(&ob, &sb, lcid, 0, (ushort)target);
                        if (hb == OleAut.NotAvailableOnPlatform) continue;
                        int ha = real.VariantChangeTypeEx(&oa, &sa, lcid, 0, (ushort)target);
                        string pa = ha == 0 ? Payload(&oa, real) : "-";
                        string pb = hb == 0 ? Payload(&ob, Stand) : "-";
                        if (ha != hb || pa != pb)
                        {
                            diffs.Add($"VCTEx lcid={lcid} {srcSpec.Name} -> {target}: real={OleAut.Hr(ha)} {pa} | stand={OleAut.Hr(hb)} {pb}");
                        }
                        compared++;
                    }
                    finally
                    {
                        _ = real.VariantClear(&sa);
                        _ = real.VariantClear(&oa);
                        _ = Stand.VariantClear(&sb);
                        _ = Stand.VariantClear(&ob);
                    }
                }
            }

            // Also verify VARIANT_ALPHABOOL (0x0002) for VT_BOOL -> VT_BSTR.
            foreach (short bv in new short[] { 0, -1 })
            {
                NativeVariant s = V(VarType.Bool, unchecked((ushort)bv));
                NativeVariant oa = default, ob = default;
                int ha = real.VariantChangeTypeEx(&oa, &s, lcid, 0x0002, (ushort)VarType.Bstr);
                int hb = Stand.VariantChangeTypeEx(&ob, &s, lcid, 0x0002, (ushort)VarType.Bstr);
                try
                {
                    if (ha != hb || Payload(&oa, real) != Payload(&ob, Stand))
                    {
                        diffs.Add($"ALPHABOOL lcid={lcid} {bv}: real={OleAut.Hr(ha)} {Payload(&oa, real)} | stand={OleAut.Hr(hb)} {Payload(&ob, Stand)}");
                    }
                    compared++;
                }
                finally
                {
                    _ = real.VariantClear(&oa);
                    _ = Stand.VariantClear(&ob);
                }
            }
        }

        // VarDateFromStr across locales and flags (including flags == 3, AM/PM binding, separator rejection, 2-token dates).
        string[] dateStrings =
        [
            "2024-03-05", "2024/03/05", "3/5/2024", "15/1/2020", "1/15/2020", "1/32/2020",
            "1/15/20", "3/5/24", "3/5/49", "3/5/50", "1/1/29", "1/1/30", "05.03.2024",
            "14:07:09", "2:07:09 PM", "12:00:00 AM", "12:00:00 PM",
            "2024-03-05 14:07:09", "3 PM 2024-03-05", "2024-03-05 3 PM",
            "2024-03-05 AM", "3:30 2024-03-05 AM", "-2024-03-05", "1///2///2024", "2024-03-05---",
            "1,5", "3/5", "2024/3", "Mar 5",
            "Mar 5, 2024", "5 Mar 2024", "45000", "", "2023-02-29", "2024-02-29",
            "2024-03-05 10:00:00.5", "2024-03-05T10:00",
        ];
        foreach (uint lcid in new uint[] { 1033, 7177, 1031, 2057 })
        {
            foreach (uint flags in new uint[] { 0, 1, 2, 3 })
            {
                foreach (string ds in dateStrings)
                {
                    double da = 0, db = 0;
                    int ha, hb;
                    fixed (char* p = ds)
                    {
                        hb = Stand.VarDateFromStr(p, lcid, flags, &db);
                        if (hb == OleAut.NotAvailableOnPlatform)
                        {
                            continue;
                        }
                        ha = real.VarDateFromStr(p, lcid, flags, &da);
                    }
                    if (ha != hb || (ha == 0 && Math.Abs(da - db) > 1e-12))
                    {
                        diffs.Add($"VarDateFromStr('{ds}', lcid={lcid}, flags={flags}): real={OleAut.Hr(ha)} {da:R} | stand={OleAut.Hr(hb)} {db:R}");
                    }
                    compared++;
                }
            }
        }
        // Non-English localized month names honestly return NotAvailableOnPlatform rather than DISP_E_TYPEMISMATCH.
        fixed (char* deMay = "5 Mai 2024")
        {
            double dt = 0;
            Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VarDateFromStr(deMay, 1031, 0, &dt));
        }
        // >32-bit hex literals honestly return NotAvailableOnPlatform rather than approximating oleaut32 quirks.
        {
            NativeVariant bigHex = MakeInTable(Stand, VarType.Bstr, 0, "&H100000000");
            NativeVariant dst = default;
            try
            {
                Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VariantChangeTypeEx(&dst, &bigHex, 1033, 0, (ushort)VarType.I8));
            }
            finally
            {
                _ = Stand.VariantClear(&bigHex);
            }
        }

        // Targeted regression parity checks: CBool(' True ') whitespace mismatch, CSng(3.4028235E38) finite max,
        // VT_EMPTY target (I4 -> Empty S_OK, Null -> Empty TYPEMISMATCH), VarAdd('2024-03-05', 1) / VarAdd('12:30', 1) TYPEMISMATCH.
        {
            NativeVariant paddedTrueA = MakeInTable(real, VarType.Bstr, 0, " True ");
            NativeVariant paddedTrueB = MakeInTable(Stand, VarType.Bstr, 0, " True ");
            NativeVariant outA = default, outB = default;
            try
            {
                Assert.Equal(real.VariantChangeTypeEx(&outA, &paddedTrueA, 1033, 0, (ushort)VarType.Bool),
                    Stand.VariantChangeTypeEx(&outB, &paddedTrueB, 1033, 0, (ushort)VarType.Bool));
            }
            finally
            {
                _ = real.VariantClear(&paddedTrueA);
                _ = Stand.VariantClear(&paddedTrueB);
            }

            NativeVariant nearFloatMax = D(3.4028235e38);
            Assert.Equal(real.VariantChangeTypeEx(&outA, &nearFloatMax, 1033, 0, (ushort)VarType.R4),
                Stand.VariantChangeTypeEx(&outB, &nearFloatMax, 1033, 0, (ushort)VarType.R4));
            Assert.Equal(Payload(&outA, real), Payload(&outB, Stand));

            NativeVariant i4Val = V(VarType.I4, 42);
            NativeVariant nullVal = V(VarType.Null, 0);
            Assert.Equal(real.VariantChangeTypeEx(&outA, &i4Val, 1033, 0, (ushort)VarType.Empty),
                Stand.VariantChangeTypeEx(&outB, &i4Val, 1033, 0, (ushort)VarType.Empty));
            Assert.Equal(real.VariantChangeTypeEx(&outA, &nullVal, 1033, 0, (ushort)VarType.Empty),
                Stand.VariantChangeTypeEx(&outB, &nullVal, 1033, 0, (ushort)VarType.Empty));

            foreach (string nonNum in new[] { "2024-03-05", "12:30" })
            {
                NativeVariant sA = MakeInTable(real, VarType.Bstr, 0, nonNum);
                NativeVariant sB = MakeInTable(Stand, VarType.Bstr, 0, nonNum);
                NativeVariant one = V(VarType.I4, 1);
                try
                {
                    Assert.Equal(real.VarAdd(&sA, &one, &outA), Stand.VarAdd(&sB, &one, &outB));
                }
                finally
                {
                    _ = real.VariantClear(&sA);
                    _ = Stand.VariantClear(&sB);
                }
            }
        }

        // Zero-allocation verification for StandIns BSTR number & date parsing on the steady path.
        {
            NativeVariant bNum = MakeInTable(Stand, VarType.Bstr, 0, "123.45");
            NativeVariant bDate = MakeInTable(Stand, VarType.Bstr, 0, "2024-03-05");
            NativeVariant dst = default;
            try
            {
                for (int w = 0; w < 3; w++)
                {
                    Assert.Equal(OleAut.S_OK, Stand.VariantChangeTypeEx(&dst, &bNum, 7177, 0, (ushort)VarType.R8));
                    Assert.Equal(OleAut.S_OK, Stand.VariantChangeTypeEx(&dst, &bDate, 1033, 0, (ushort)VarType.Date));
                }
                // Measure across attempts and take the minimum so a concurrent GC flushing this thread's TLAB cannot flake.
                long minBytes = long.MaxValue;
                for (int attempt = 0; attempt < 5; attempt++)
                {
                    long before = GC.GetAllocatedBytesForCurrentThread();
                    for (int i = 0; i < 500; i++)
                    {
                        _ = Stand.VariantChangeTypeEx(&dst, &bNum, 7177, 0, (ushort)VarType.R8);
                        _ = Stand.VariantChangeTypeEx(&dst, &bDate, 1033, 0, (ushort)VarType.Date);
                    }
                    minBytes = Math.Min(minBytes, GC.GetAllocatedBytesForCurrentThread() - before);
                    if (minBytes == 0) break;
                }
                Assert.Equal(0, minBytes);
            }
            finally
            {
                _ = Stand.VariantClear(&bNum);
                _ = Stand.VariantClear(&bDate);
            }
        }

        Assert.True(diffs.Count == 0, $"{diffs.Count} diffs (first 40):\n" + string.Join("\n", diffs.Take(40)));
        Assert.True(compared >= 3000, $"compared={compared}");
    }

    [WindowsFact]
    public void Locale_codepage_and_case_mapping_standins_match_kernel32()
    {
        OleAutTable real = Real();
        List<string> diffs = [];

        // IsValidLocale across specific, neutral, default, invariant, and invalid LCIDs and flags 0..3.
        foreach (uint lcid in new uint[] { 0, 0x0007, 0x0009, 0x001F, 0x007F, 0x0400, 0x0800, 1033, 7177, 1031, 1036, 1055, 2057, 1041, 0x0C0A, 0x0419, 99999, 0xFFFF })
        {
            foreach (uint flags in new uint[] { 0, 1, 2, 3 })
            {
                int ra = real.IsValidLocale(lcid, flags);
                int rb = Stand.IsValidLocale(lcid, flags);
                if ((ra != 0) != (rb != 0))
                {
                    diffs.Add($"IsValidLocale(0x{lcid:X4}, flags={flags}): real={ra} stand={rb}");
                }
            }
        }

        // GetLocaleInfoW for LOCALE_IDEFAULTANSICODEPAGE (0x1004), LOCALE_IFIRSTDAYOFWEEK (0x100C), LOCALE_IFIRSTWEEKOFYEAR (0x100D).
        char* bufA = stackalloc char[32];
        char* bufB = stackalloc char[32];
        foreach (uint lcid in new uint[] { 1033, 7177, 2057, 1031, 1036, 1055, 0x007F, 0x0C0A, 0x0410, 0x0413, 0x0416, 0x0419, 0x041D })
        {
            foreach (uint lctype in new uint[] { 0x1004, 0x100C, 0x100D })
            {
                int na = real.GetLocaleInfoW(lcid, lctype, bufA, 32);
                int nb = Stand.GetLocaleInfoW(lcid, lctype, bufB, 32);
                string sa = na > 1 ? new string(bufA, 0, na - 1) : $"<err:{na}>";
                string sb = nb > 1 ? new string(bufB, 0, nb - 1) : $"<err:{nb}>";
                if (na != nb || sa != sb)
                {
                    diffs.Add($"GetLocaleInfoW(0x{lcid:X4}, 0x{lctype:X4}): real=({na},'{sa}') stand=({nb},'{sb}')");
                }
            }
        }
        // Unicode-only LCIDs report ACP "0", and unprofiled LCIDs return 0 (refusal) for FirstDayOfWeek/FirstWeekOfYear.
        foreach (uint unicodeOnlyLcid in new uint[] { 0x0439 /* hi-IN */, 0x042B /* hy-AM */, 0x0437 /* ka-GE */ })
        {
            int na = real.GetLocaleInfoW(unicodeOnlyLcid, 0x1004, bufA, 32);
            int nb = Stand.GetLocaleInfoW(unicodeOnlyLcid, 0x1004, bufB, 32);
            string sa = na > 1 ? new string(bufA, 0, na - 1) : $"<err:{na}>";
            string sb = nb > 1 ? new string(bufB, 0, nb - 1) : $"<err:{nb}>";
            if (na != nb || sa != sb)
            {
                diffs.Add($"GetLocaleInfoW(0x{unicodeOnlyLcid:X4}, ACP): real=({na},'{sa}') stand=({nb},'{sb}')");
            }
        }
        Assert.Equal(0, Stand.GetLocaleInfoW(0x0415 /* pl-PL unprofiled */, 0x100C, bufB, 32));
        Assert.Equal(0, Stand.GetLocaleInfoW(0x0415 /* pl-PL unprofiled */, 0x100D, bufB, 32));

        // Exhaustive BMP sweep for WideCharToMultiByte (all 63,488 non-surrogate BMP chars) on CP-1252 and CP-1254:
        // verifies both output byte and usedDefaultChar match Windows kernel32.dll 100%.
        foreach (uint cp in new uint[] { 1252, 1254 })
        {
            for (int u = 0; u <= 0xFFFF; u++)
            {
                if (u is >= 0xD800 and <= 0xDFFF) continue;
                char ch = (char)u;
                byte ba = 0, bb = 0;
                int ua = -1, ub = -1;
                int na = real.WideCharToMultiByte(cp, 0, &ch, 1, &ba, 1, null, &ua);
                int nb = Stand.WideCharToMultiByte(cp, 0, &ch, 1, &bb, 1, null, &ub);
                if (na != nb || ba != bb || (ua != 0) != (ub != 0))
                {
                    diffs.Add($"WCTMB BMP cp={cp} U+{u:X4}: real=(n={na},b=0x{ba:X2},u={ua}) stand=(n={nb},b=0x{bb:X2},u={ub})");
                    if (diffs.Count > 25) break;
                }
            }
            // Also verify cbMultiByte == 0 with usedDefaultChar and custom defaultChar colliding with best-fit 'A'.
            char cjk = '\u4E2D';
            int ua0 = 99, ub0 = 99;
            Assert.Equal(real.WideCharToMultiByte(cp, 0, &cjk, 1, null, 0, null, &ua0),
                Stand.WideCharToMultiByte(cp, 0, &cjk, 1, null, 0, null, &ub0));
            Assert.Equal(ua0 != 0, ub0 != 0);

            char aMacron = '\u0100';
            byte defA = (byte)'A';
            byte outA = 0, outB = 0;
            int uDefA = 99, uDefB = 99;
            Assert.Equal(real.WideCharToMultiByte(cp, 0, &aMacron, 1, &outA, 1, &defA, &uDefA),
                Stand.WideCharToMultiByte(cp, 0, &aMacron, 1, &outB, 1, &defA, &uDefB));
            Assert.Equal(outA, outB);
            Assert.Equal(uDefA != 0, uDefB != 0);
        }

        // WideCharToMultiByte & MultiByteToWideChar on CP-1252 (all 256 bytes + non-ASCII + best-fit + surrogates) and CP-1254.
        byte* allBytes = stackalloc byte[256];
        for (int i = 0; i < 256; i++) allBytes[i] = (byte)i;
        char* wideA = stackalloc char[256];
        char* wideB = stackalloc char[256];
        foreach (uint cp in new uint[] { 1252, 1254 })
        {
            int wa = real.MultiByteToWideChar(cp, 0, allBytes, 256, wideA, 256);
            int wb = Stand.MultiByteToWideChar(cp, 0, allBytes, 256, wideB, 256);
            if (wa != wb || !new ReadOnlySpan<char>(wideA, wa).SequenceEqual(new ReadOnlySpan<char>(wideB, wb)))
            {
                diffs.Add($"MultiByteToWideChar(cp={cp}): realLen={wa} standLen={wb}");
            }
        }

        string[] wcSamples =
        [
            "Abc Straße €ÿ",
            "iI\u0130\u0131",
            "\u0100\u3000\uFF21\u212B\u200B\uFFFE\u30A2\u3042",
            "\uD800", "\uDC00", "\uD834\uDD1E", "\uDC00\uD800",
            "a\0b",
        ];
        byte* mbA = stackalloc byte[64];
        byte* mbB = stackalloc byte[64];
        foreach (uint cp in new uint[] { 1252, 1254 })
        {
            foreach (string s in wcSamples)
            {
                fixed (char* p = s)
                {
                    int na = real.WideCharToMultiByte(cp, 0, p, s.Length, mbA, 64, null, null);
                    int nb = Stand.WideCharToMultiByte(cp, 0, p, s.Length, mbB, 64, null, null);
                    if (na != nb || !new ReadOnlySpan<byte>(mbA, na).SequenceEqual(new ReadOnlySpan<byte>(mbB, nb)))
                    {
                        diffs.Add($"WideCharToMultiByte(cp={cp}, '{s}'): real={Convert.ToHexString(new ReadOnlySpan<byte>(mbA, na))} stand={Convert.ToHexString(new ReadOnlySpan<byte>(mbB, nb))}");
                    }
                }
            }
        }

        // LCMapStringW & LCMapStringA across r-expr-1b/str-case-folding, Ohm/Angstrom, and full 256-byte ANSI sweep.
        string[] caseSamples =
        [
            "Abc Straße äöü",
            "éÿÉǆıΣςæÆµœſﬁK\u2126\u212Bａаαẞ",
            "iI\u0130\u0131",
            "\uD801\uDC28",
            "\uD83D",
            "ABC\0DEF",
            "a\0b",
        ];
        char* cwA = stackalloc char[64];
        char* cwB = stackalloc char[64];
        foreach (uint lcid in new uint[] { 1033, 7177, 1031, 1055 })
        {
            foreach (uint flag in new uint[] { 0x0100, 0x0200 })
            {
                foreach (string s in caseSamples)
                {
                    fixed (char* p = s)
                    {
                        int na = real.LCMapStringW(lcid, flag, p, s.Length, cwA, 64);
                        int nb = Stand.LCMapStringW(lcid, flag, p, s.Length, cwB, 64);
                        if (na != nb || !new ReadOnlySpan<char>(cwA, na).SequenceEqual(new ReadOnlySpan<char>(cwB, nb)))
                        {
                            diffs.Add($"LCMapStringW(lcid={lcid}, 0x{flag:X}, '{s}'): real='{new string(cwA, 0, na)}' stand='{new string(cwB, 0, nb)}'");
                        }
                    }
                }
            }
        }
        // LCMapStringA on CP-1252 and CP-1254
        byte* caA = stackalloc byte[64];
        byte* caB = stackalloc byte[64];
        foreach (uint lcid in new uint[] { 1033, 1031, 1055 })
        {
            uint cp = lcid == 1055 ? 1254u : 1252u;
            foreach (string s in new[] { "hello world", "straße", "iI\u0130\u0131" })
            {
                fixed (char* p = s)
                {
                    int n = real.WideCharToMultiByte(cp, 0, p, s.Length, mbA, 64, null, null);
                    foreach (uint flag in new uint[] { 0x0100, 0x0200 })
                    {
                        int na = real.LCMapStringA(lcid, flag, mbA, n, caA, 64);
                        int nb = Stand.LCMapStringA(lcid, flag, mbA, n, caB, 64);
                        if (na != nb || !new ReadOnlySpan<byte>(caA, na).SequenceEqual(new ReadOnlySpan<byte>(caB, nb)))
                        {
                            diffs.Add($"LCMapStringA(lcid={lcid}, 0x{flag:X}, '{s}'): real={Convert.ToHexString(new ReadOnlySpan<byte>(caA, na))} stand={Convert.ToHexString(new ReadOnlySpan<byte>(caB, nb))}");
                        }
                    }
                }
            }
        }

        // LCMapStringA full 256-byte sweep on CP-1252 (1033) and CP-1254 (1055).
        byte* allOutA = stackalloc byte[256];
        byte* allOutB = stackalloc byte[256];
        foreach (uint lcid in new uint[] { 1033, 1055 })
        {
            foreach (uint flag in new uint[] { 0x0100, 0x0200 })
            {
                int na = real.LCMapStringA(lcid, flag, allBytes, 256, allOutA, 256);
                int nb = Stand.LCMapStringA(lcid, flag, allBytes, 256, allOutB, 256);
                if (na != nb || !new ReadOnlySpan<byte>(allOutA, na).SequenceEqual(new ReadOnlySpan<byte>(allOutB, nb)))
                {
                    diffs.Add($"LCMapStringA 256-byte sweep (lcid={lcid}, 0x{flag:X}): realLen={na} standLen={nb}");
                }
            }
        }

        Assert.True(diffs.Count == 0, $"{diffs.Count} kernel32 stand-in diffs:\n" + string.Join("\n", diffs));
    }

    [WindowsFact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void PortableTextCollation_matches_WindowsTextCollation_and_allocates_nothing()
    {
        var win = CalcDb.Values.Windows.WindowsTextCollation.For(7177);
        var portable = CalcDb.Values.Scalar.PortableTextCollation.For(7177);
        (string L, string R)[] pairs =
        [
            ("", ""),
            ("a", "A"),
            ("abc", "ABC"),
            ("a", "b"),
            ("\0", ""),
            ("", "\0"),
            ("a\0b", "a\0B"),
            ("a\0a", "a\0b"),
            ("ß", "ss"),
            ("æ", "ae"),
            ("œ", "oe"),
            ("þ", "th"),
            ("Þ", "th"),
            ("é", "e"),
            ("é", "É"),
            ("é", "f"),
            ("ä", "a"),
            ("Ａ", "a"),
            ("ア", "あ"),
            ("", "\uFFFE"),
            ("\uFFFE", ""),
            ("a\uFFFEb", "ab"),
            ("\0", "\uFFFE"),
            ("\uFFFE", "\0"),
            // r-def-expr-sql/str-stored-instr-strcomp (#1841, #5415, #7021): Tx ID=8 & ID=18 + remaining Tx edges
            ("\u00A0", " "),
            (" ", "\u00A0"),
            ("\u00A0", ""),
            ("a\u00A0b", "a b"),
            ("\uD834\uDD1E", "a"),
            ("\uD834\uDD1E", "A"),
            ("a", "\uD834\uDD1E"),
            ("\uD834\uDD1E", "\uD834\uDD1E"),
            ("\u200B", ""),
            ("\u200B", " "),
            ("\u200B", "a"),
            ("\u00A0", "\u200B"),
            ("\u00A0", "_"),
            ("\u00A0", "\u203F"),
            ("\u200B", "\u2040"),
            ("\u00AD", ""),
            ("\u00AD", "a"),
            ("\uFEFFbom", "bom"),
            ("\uD800", "a"),
            ("\uDC00", "a"),
            ("\uDC00\uD800", "a"),
            ("e\u0301", "\u00E9"),
            ("\u00C5", "\u212B"),
            ("\u0130", "i"),
            ("\u0131", "i"),
        ];
        List<string> portableDiffs = [];
        List<string> fallbackDiffs = [];
        foreach (var (l, r) in pairs)
        {
            Assert.True(win.TryCompare(l, r, out int w));
            Assert.True(portable.TryCompare(l, r, out int p));
            if (w != p) portableDiffs.Add($"portable('{Escape(l)}', '{Escape(r)}'): win={w} portable={p}");
            // Also verify the self-contained invariant-globalization fallback matches WindowsTextCollation on non-NUL pairs.
            if (!l.Contains('\0') && !r.Contains('\0'))
            {
                int f = CalcDb.Values.Scalar.PortableTextCollation.CompareInvariantFallback(l, r);
                if (w != f) fallbackDiffs.Add($"fallback('{Escape(l)}', '{Escape(r)}'): win={w} fallback={f}");
            }
        }
        Assert.True(portableDiffs.Count == 0, "Portable diffs:\n" + string.Join("\n", portableDiffs));
        Assert.True(fallbackDiffs.Count == 0, "Fallback diffs:\n" + string.Join("\n", fallbackDiffs));

        static string Escape(string s) => string.Concat(s.Select(c => c is >= ' ' and <= '~' ? c.ToString() : $"\\u{(int)c:X4}"));

        // Invalid LCID returns false from TryCompare cleanly (matching WindowsTextCollation).
        Assert.False(CalcDb.Values.Scalar.PortableTextCollation.For(0x0009_FFFFu).TryCompare("a", "a", out _));

        // Zero allocations on warm path; take the minimum across attempts so a concurrent GC flushing this thread's TLAB cannot flake.
        for (int warm = 0; warm < 3; warm++)
        {
            _ = portable.Compare("a\0b", "a\0B");
            _ = portable.Compare("ß", "ss");
            _ = portable.Compare("a\uFFFEb", "ab");
            _ = portable.Compare("\u00A0", " ");
            _ = portable.Compare("\uD834\uDD1E", "a");
        }
        long minBytes = long.MaxValue;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++)
            {
                _ = portable.Compare("a\0b", "a\0B");
                _ = portable.Compare("ß", "ss");
                _ = portable.Compare("a\uFFFEb", "ab");
                _ = portable.Compare("\u00A0", " ");
                _ = portable.Compare("\uD834\uDD1E", "a");
            }
            minBytes = Math.Min(minBytes, GC.GetAllocatedBytesForCurrentThread() - before);
            if (minBytes == 0) break;
        }
        Assert.Equal(0, minBytes);
    }

    [WindowsFact]
    public void I8_arithmetic_R8_to_I8_and_non_numeric_ascii_match_oleaut32()
    {
        OleAutTable real = Real();
        List<string> diffs = [];

        // 1. Non-numeric ASCII words (letters + hyphens/underscores, no digits, excluding True/False) return DISP_E_TYPEMISMATCH.
        string[] nonNumericWords =
        [
            "not-a-num", "foo_bar", "a-b", "a-b-c", "-abc", "abc-", "_abc", "abc_",
            "not-a-num-", "-True", "True-False", "e--",
        ];
        (string Name, nint RealFn, nint StandFn)[] binFns =
        [
            ("VarAdd", (nint)real.VarAdd, (nint)Stand.VarAdd),
            ("VarSub", (nint)real.VarSub, (nint)Stand.VarSub),
            ("VarMul", (nint)real.VarMul, (nint)Stand.VarMul),
            ("VarDiv", (nint)real.VarDiv, (nint)Stand.VarDiv),
            ("VarIdiv", (nint)real.VarIdiv, (nint)Stand.VarIdiv),
            ("VarMod", (nint)real.VarMod, (nint)Stand.VarMod),
            ("VarPow", (nint)real.VarPow, (nint)Stand.VarPow),
        ];
        foreach (string s in nonNumericWords)
        {
            foreach (var (name, realPtr, standPtr) in binFns)
            {
                var realFn = (delegate* unmanaged<NativeVariant*, NativeVariant*, NativeVariant*, int>)realPtr;
                var standFn = (delegate* unmanaged<NativeVariant*, NativeVariant*, NativeVariant*, int>)standPtr;
                NativeVariant la = MakeInTable(real, VarType.Bstr, 0, s), ra = V(VarType.I4, 2);
                NativeVariant lb = MakeInTable(Stand, VarType.Bstr, 0, s), rb = V(VarType.I4, 2);
                NativeVariant outA = default, outB = default;
                try
                {
                    int ha = realFn(&la, &ra, &outA);
                    int hb = standFn(&lb, &rb, &outB);
                    if (ha != hb || hb != OleAut.DISP_E_TYPEMISMATCH)
                    {
                        diffs.Add($"{name}('{s}', 2): real={OleAut.Hr(ha)} stand={OleAut.Hr(hb)}");
                    }
                }
                finally
                {
                    _ = real.VariantClear(&la);
                    _ = real.VariantClear(&outA);
                    _ = Stand.VariantClear(&lb);
                    _ = Stand.VariantClear(&outB);
                }
            }
            // Unary arithmetic on non-numeric ASCII words
            NativeVariant ua = MakeInTable(real, VarType.Bstr, 0, s);
            NativeVariant ub = MakeInTable(Stand, VarType.Bstr, 0, s);
            NativeVariant uOutA = default, uOutB = default;
            try
            {
                if (real.VarNeg(&ua, &uOutA) != Stand.VarNeg(&ub, &uOutB))
                {
                    diffs.Add($"VarNeg('{s}') mismatch");
                }
                if (real.VarAbs(&ua, &uOutA) != Stand.VarAbs(&ub, &uOutB))
                {
                    diffs.Add($"VarAbs('{s}') mismatch");
                }
            }
            finally
            {
                _ = real.VariantClear(&ua);
                _ = real.VariantClear(&uOutA);
                _ = Stand.VariantClear(&ub);
                _ = Stand.VariantClear(&uOutB);
            }
        }
        // Boolean keywords ("True"/"False") and locale/radix forms stay NotAvailableOnPlatform in StandIns.Arithmetic.
        foreach (string deferred in new[] { "True", "False", "42-", "&H10", "&O17", "1,5" })
        {
            NativeVariant sb = MakeInTable(Stand, VarType.Bstr, 0, deferred), rb = V(VarType.I4, 2), ob = default;
            try
            {
                Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VarMul(&sb, &rb, &ob));
            }
            finally
            {
                _ = Stand.VariantClear(&sb);
                _ = Stand.VariantClear(&ob);
            }
        }

        // 2. VT_I8 boundary arithmetic across all 7 binary ops + VarNeg/VarAbs
        // (locks down r-def-expr-sql/expr-bigint-stored-arith #364, #516, #765, #770).
        VariantSpec[] i8Lefts =
        [
            new("I8(Max)", VarType.I8, long.MaxValue),
            new("I8(Max-1)", VarType.I8, long.MaxValue - 1),
            new("I8(Min)", VarType.I8, long.MinValue),
            new("I8(Min+1)", VarType.I8, long.MinValue + 1),
            new("I8(2^62)", VarType.I8, 1L << 62),
            new("I8(2^62+1)", VarType.I8, (1L << 62) + 1),
            new("I8(2^62-1)", VarType.I8, (1L << 62) - 1),
            new("I8(2^62+512)", VarType.I8, (1L << 62) + 512),
            new("I8(2^62+513)", VarType.I8, (1L << 62) + 513),
            new("I8(-2^62)", VarType.I8, -(1L << 62)),
            new("I8(-2^62-1)", VarType.I8, -(1L << 62) - 1),
            new("I8(-2^62+1)", VarType.I8, -(1L << 62) + 1),
            new("I8(-2^62-512)", VarType.I8, -(1L << 62) - 512),
            new("I8(-2^62-513)", VarType.I8, -(1L << 62) - 513),
            new("I8(sqrt63)", VarType.I8, 3037000499L),
            new("I8(sqrt63+1)", VarType.I8, 3037000500L),
            new("I8(Max/3)", VarType.I8, long.MaxValue / 3),
            new("I8(Max/3+1)", VarType.I8, (long.MaxValue / 3) + 1),
            new("I8(Max/3+500)", VarType.I8, (long.MaxValue / 3) + 500),
        ];
        VariantSpec[] i8Rights =
        [
            new("I4(0)", VarType.I4, 0),
            new("I4(1)", VarType.I4, 1),
            new("I4(-1)", VarType.I4, unchecked((uint)-1)),
            new("I4(2)", VarType.I4, 2),
            new("I4(-2)", VarType.I4, unchecked((uint)-2)),
            new("I4(3)", VarType.I4, 3),
            new("I8(1)", VarType.I8, 1),
            new("I8(-1)", VarType.I8, -1),
            new("I8(2)", VarType.I8, 2),
            new("I8(-2)", VarType.I8, -2),
            new("I8(3)", VarType.I8, 3),
            new("I8(2^62)", VarType.I8, 1L << 62),
            new("I8(-2^62)", VarType.I8, -(1L << 62)),
            new("I8(Max)", VarType.I8, long.MaxValue),
            new("I8(Min)", VarType.I8, long.MinValue),
        ];
        foreach (var (name, realPtr, standPtr) in binFns)
        {
            var realFn = (delegate* unmanaged<NativeVariant*, NativeVariant*, NativeVariant*, int>)realPtr;
            var standFn = (delegate* unmanaged<NativeVariant*, NativeVariant*, NativeVariant*, int>)standPtr;
            foreach (VariantSpec left in i8Lefts)
            {
                foreach (VariantSpec right in i8Rights)
                {
                    NativeVariant la = left.Build(real), ra = right.Build(real);
                    NativeVariant lb = left.Build(Stand), rb = right.Build(Stand);
                    NativeVariant outA = default, outB = default;
                    int ha = realFn(&la, &ra, &outA);
                    int hb = standFn(&lb, &rb, &outB);
                    string imgA = ha == 0 ? FullVariantImage(&outA, real) : "-";
                    string imgB = hb == 0 ? FullVariantImage(&outB, Stand) : "-";
                    if (ha != hb || imgA != imgB)
                    {
                        diffs.Add($"{name}({left.Name}, {right.Name}): real={OleAut.Hr(ha)} [{Payload(&outA, real)}] stand={OleAut.Hr(hb)} [{Payload(&outB, Stand)}]");
                    }
                }
            }
        }
        foreach (VariantSpec left in i8Lefts)
        {
            NativeVariant la = left.Build(real), lb = left.Build(Stand);
            NativeVariant outA = default, outB = default;
            int ha = real.VarNeg(&la, &outA), hb = Stand.VarNeg(&lb, &outB);
            if (ha != hb || (ha == 0 && FullVariantImage(&outA, real) != FullVariantImage(&outB, Stand)))
            {
                diffs.Add($"VarNeg({left.Name}): real={OleAut.Hr(ha)} [{Payload(&outA, real)}] stand={OleAut.Hr(hb)} [{Payload(&outB, Stand)}]");
            }
            ha = real.VarAbs(&la, &outA);
            hb = Stand.VarAbs(&lb, &outB);
            if (ha != hb || (ha == 0 && FullVariantImage(&outA, real) != FullVariantImage(&outB, Stand)))
            {
                diffs.Add($"VarAbs({left.Name}): real={OleAut.Hr(ha)} [{Payload(&outA, real)}] stand={OleAut.Hr(hb)} [{Payload(&outB, Stand)}]");
            }
        }

        // 3. VariantChangeTypeEx R8/R4 -> I8 and VarIdiv/VarMod(I8, R8) boundaries around +/-2^62 and +/-2^63.
        double[] r8Boundaries =
        [
            0.0, -0.0, 0.5, 1.5, 2.5, -0.5, -1.5, -2.5,
            (double)(1L << 53), -(double)(1L << 53),
            (double)(1L << 61), -(double)(1L << 61),
            Math.BitDecrement(1L << 62), (double)(1L << 62), Math.BitIncrement(1L << 62),
            Math.BitIncrement(-(1L << 62)), -(double)(1L << 62), Math.BitDecrement(-(1L << 62)),
            9223372036854774784.0, 9223372036854775808.0,
            -9223372036854774784.0, -9223372036854775808.0,
            double.NaN, double.PositiveInfinity, double.NegativeInfinity,
        ];
        foreach (double d in r8Boundaries)
        {
            NativeVariant s = D(d);
            NativeVariant outA = default, outB = default;
            int ha = real.VariantChangeTypeEx(&outA, &s, 1033, 0, (ushort)VarType.I8);
            int hb = Stand.VariantChangeTypeEx(&outB, &s, 1033, 0, (ushort)VarType.I8);
            if (ha != hb || (ha == 0 && Payload(&outA, real) != Payload(&outB, Stand)))
            {
                diffs.Add($"R8->I8({d:R}): real={OleAut.Hr(ha)} [{Payload(&outA, real)}] stand={OleAut.Hr(hb)} [{Payload(&outB, Stand)}]");
            }

            NativeVariant two = V(VarType.I8, 2);
            int haIdiv = real.VarIdiv(&s, &two, &outA), hbIdiv = Stand.VarIdiv(&s, &two, &outB);
            if (haIdiv != hbIdiv || (haIdiv == 0 && FullVariantImage(&outA, real) != FullVariantImage(&outB, Stand)))
            {
                diffs.Add($"VarIdiv(R8({d:R}), I8(2)): real={OleAut.Hr(haIdiv)} [{Payload(&outA, real)}] stand={OleAut.Hr(hbIdiv)} [{Payload(&outB, Stand)}]");
            }
            int haMod = real.VarMod(&s, &two, &outA), hbMod = Stand.VarMod(&s, &two, &outB);
            if (haMod != hbMod || (haMod == 0 && FullVariantImage(&outA, real) != FullVariantImage(&outB, Stand)))
            {
                diffs.Add($"VarMod(R8({d:R}), I8(2)): real={OleAut.Hr(haMod)} [{Payload(&outA, real)}] stand={OleAut.Hr(hbMod)} [{Payload(&outB, Stand)}]");
            }
        }
        float[] r4Boundaries =
        [
            MathF.BitDecrement((float)(1L << 62)), (float)(1L << 62), MathF.BitIncrement((float)(1L << 62)),
            MathF.BitIncrement(-(float)(1L << 62)), -(float)(1L << 62), MathF.BitDecrement(-(float)(1L << 62)),
            (float)(1UL << 63), -(float)(1UL << 63),
        ];
        foreach (float f in r4Boundaries)
        {
            NativeVariant s = F(f);
            NativeVariant outA = default, outB = default;
            int ha = real.VariantChangeTypeEx(&outA, &s, 1033, 0, (ushort)VarType.I8);
            int hb = Stand.VariantChangeTypeEx(&outB, &s, 1033, 0, (ushort)VarType.I8);
            if (ha != hb || (ha == 0 && Payload(&outA, real) != Payload(&outB, Stand)))
            {
                diffs.Add($"R4->I8({f:R}): real={OleAut.Hr(ha)} [{Payload(&outA, real)}] stand={OleAut.Hr(hb)} [{Payload(&outB, Stand)}]");
            }
        }
        // VarIdiv / VarMod with BSTR x I8 across full 64-bit integer range (must not be clamped to [-2^62, +2^62)).
        foreach (string bs in new[]
        {
            "4611686018427387904",
            "5000000000000000000",
            "9223372036854775807",
            "-9223372036854775808",
            "9223372036854775808",
            "-9223372036854775809",
            "4611686018427387904.5",
            "-4611686018427387904.5",
            "4611686018427387905.5",
            "-4611686018427387905.5",
        })
        {
            NativeVariant sA = MakeInTable(real, VarType.Bstr, 0, bs);
            NativeVariant sB = MakeInTable(Stand, VarType.Bstr, 0, bs);
            NativeVariant two = V(VarType.I8, 2);
            NativeVariant outA = default, outB = default;
            try
            {
                int haIdiv = real.VarIdiv(&sA, &two, &outA), hbIdiv = Stand.VarIdiv(&sB, &two, &outB);
                if (haIdiv != hbIdiv || (haIdiv == 0 && FullVariantImage(&outA, real) != FullVariantImage(&outB, Stand)))
                {
                    diffs.Add($"VarIdiv(BSTR('{bs}'), I8(2)): real={OleAut.Hr(haIdiv)} [{Payload(&outA, real)}] stand={OleAut.Hr(hbIdiv)} [{Payload(&outB, Stand)}]");
                }
                int haMod = real.VarMod(&sA, &two, &outA), hbMod = Stand.VarMod(&sB, &two, &outB);
                if (haMod != hbMod || (haMod == 0 && FullVariantImage(&outA, real) != FullVariantImage(&outB, Stand)))
                {
                    diffs.Add($"VarMod(BSTR('{bs}'), I8(2)): real={OleAut.Hr(haMod)} [{Payload(&outA, real)}] stand={OleAut.Hr(hbMod)} [{Payload(&outB, Stand)}]");
                }
            }
            finally
            {
                _ = real.VariantClear(&sA);
                _ = Stand.VariantClear(&sB);
            }
        }

        Assert.True(diffs.Count == 0, $"{diffs.Count} diffs:\n" + string.Join("\n", diffs));
    }

    [WindowsFact]
    public void Format_and_date_name_standins_match_oleaut32_byte_for_byte()
    {
        OleAutTable real = Real();
        uint lcid = real.GetUserDefaultLCID();
        Assert.True(StandIns.TryGetLocaleProfile(lcid, out _), $"Host LCID {lcid} (0x{lcid:X4}) should be profiled.");

        List<string> diffs = [];
        int compared = 0;

        string ReadAndFree(OleAutTable t, nint b)
        {
            if (b == 0) return "<null>";
            try
            {
                return new string((char*)b, 0, (int)t.SysStringLen(b));
            }
            finally
            {
                t.SysFreeString(b);
            }
        }

        void CompareBstr(string label, int hrReal, nint bReal, int hrStand, nint bStand)
        {
            string sReal = hrReal == OleAut.S_OK ? ReadAndFree(real, bReal) : (bReal != 0 ? ReadAndFree(real, bReal) : "-");
            string sStand = hrStand == OleAut.S_OK ? ReadAndFree(Stand, bStand) : (bStand != 0 ? ReadAndFree(Stand, bStand) : "-");
            if (hrReal != hrStand || (hrReal == OleAut.S_OK && sReal != sStand))
            {
                diffs.Add($"{label}: real={OleAut.Hr(hrReal)} '{sReal}' | stand={OleAut.Hr(hrStand)} '{sStand}'");
            }
            compared++;
        }

        // 1. VarWeekdayName: weekdays -1..8, abbrev 0/1/-1/2, firstDay -1..8
        foreach (int wd in new[] { -1, 0, 1, 2, 3, 4, 5, 6, 7, 8 })
        {
            foreach (int abbr in new[] { 0, 1, -1 })
            {
                foreach (int fd in new[] { -1, 0, 1, 2, 7, 8 })
                {
                    nint ba = 0, bb = 0;
                    int ha = real.VarWeekdayName(wd, abbr, fd, 0, &ba);
                    int hb = StandIns.VarWeekdayNameCore(wd, abbr, fd, 0, lcid, &bb);
                    CompareBstr($"VarWeekdayName({wd}, {abbr}, {fd})", ha, ba, hb, bb);
                }
            }
        }

        // 2. VarMonthName: months -1..13, abbrev 0/1/-1
        foreach (int m in new[] { -1, 0, 1, 2, 6, 12, 13 })
        {
            foreach (int abbr in new[] { 0, 1, -1 })
            {
                nint ba = 0, bb = 0;
                int ha = real.VarMonthName(m, abbr, 0, &ba);
                int hb = StandIns.VarMonthNameCore(m, abbr, 0, lcid, &bb);
                CompareBstr($"VarMonthName({m}, {abbr})", ha, ba, hb, bb);
            }
        }

        // 3. VarFormatNumber / VarFormatCurrency / VarFormatPercent
        VariantSpec[] numInputs =
        [
            new("Empty", VarType.Empty),
            new("Null", VarType.Null),
            new("UI1(5)", VarType.UI1, 5),
            new("I2(-7)", VarType.I2, unchecked((ushort)-7)),
            new("I4(0)", VarType.I4, 0),
            new("I4(1234567)", VarType.I4, 1234567),
            new("I4(-1234567)", VarType.I4, unchecked((uint)-1234567)),
            new("I8(1234567890123)", VarType.I8, 1234567890123L),
            new("R4(0.5)", VarType.R4, (uint)BitConverter.SingleToInt32Bits(0.5f)),
            new("R8(0.5)", VarType.R8, BitConverter.DoubleToInt64Bits(0.5)),
            new("R8(1.5)", VarType.R8, BitConverter.DoubleToInt64Bits(1.5)),
            new("R8(2.5)", VarType.R8, BitConverter.DoubleToInt64Bits(2.5)),
            new("R8(-0.5)", VarType.R8, BitConverter.DoubleToInt64Bits(-0.5)),
            new("R8(-1.5)", VarType.R8, BitConverter.DoubleToInt64Bits(-1.5)),
            new("R8(-2.5)", VarType.R8, BitConverter.DoubleToInt64Bits(-2.5)),
            new("R8(-0.001)", VarType.R8, BitConverter.DoubleToInt64Bits(-0.001)),
            new("R8(1234.565)", VarType.R8, BitConverter.DoubleToInt64Bits(1234.565)),
            new("R8(1234.575)", VarType.R8, BitConverter.DoubleToInt64Bits(1234.575)),
            new("R8(0.1234)", VarType.R8, BitConverter.DoubleToInt64Bits(0.1234)),
            new("R8(-0.005)", VarType.R8, BitConverter.DoubleToInt64Bits(-0.005)),
            new("CY(1234.5678)", VarType.Currency, 12345678),
            new("CY(-1234.56)", VarType.Currency, -12345600),
            new("Dec(9.995)", VarType.Decimal, Dec: DecimalValue.FromDecimal(9.995m)),
            new("Dec(-0.5)", VarType.Decimal, Dec: DecimalValue.FromDecimal(-0.5m)),
            new("Bool(T)", VarType.Bool, 0xFFFF),
            new("Bool(F)", VarType.Bool, 0),
            new("Bstr('')", VarType.Bstr, Text: ""),
            new("Bstr('abc')", VarType.Bstr, Text: "abc"),
            new("Bstr('1234.5')", VarType.Bstr, Text: "1234.5"),
            new("Bstr('-0.5')", VarType.Bstr, Text: "-0.5"),
            new("Bstr(null)", VarType.Bstr, Text: null),
        ];

        (int NumDig, int Lead, int Parens, int Group)[] numOpts =
        [
            (-1, -2, -2, -2),
            (0, -2, -2, -2),
            (2, -1, 0, -1),
            (2, 0, -1, 0),
            (0, 0, -1, 0),
            (3, -1, -1, -1),
            (99, -2, -2, -2),
            (100, -2, -2, -2),
            (-2, -2, -2, -2), // invalid numDig
            (2, 1, -2, -2),   // invalid incLead
            (2, -2, 1, -2),   // invalid useParens
            (2, -2, -2, 1),   // invalid group
        ];

        foreach (VariantSpec spec in numInputs)
        {
            foreach (var (nd, lead, par, grp) in numOpts)
            {
                NativeVariant va = spec.Build(real), vb = spec.Build(Stand);
                try
                {
                    nint ba = 0, bb = 0;
                    CompareBstr($"VarFormatNumber({spec.Name}, {nd},{lead},{par},{grp})",
                        real.VarFormatNumber(&va, nd, lead, par, grp, 0, &ba), ba,
                        StandIns.VarFormatNumberCore(&vb, nd, lead, par, grp, 0, lcid, &bb), bb);

                    ba = 0; bb = 0;
                    CompareBstr($"VarFormatCurrency({spec.Name}, {nd},{lead},{par},{grp})",
                        real.VarFormatCurrency(&va, nd, lead, par, grp, 0, &ba), ba,
                        StandIns.VarFormatCurrencyCore(&vb, nd, lead, par, grp, 0, lcid, &bb), bb);

                    ba = 0; bb = 0;
                    CompareBstr($"VarFormatPercent({spec.Name}, {nd},{lead},{par},{grp})",
                        real.VarFormatPercent(&va, nd, lead, par, grp, 0, &ba), ba,
                        StandIns.VarFormatPercentCore(&vb, nd, lead, par, grp, 0, lcid, &bb), bb);
                }
                finally
                {
                    _ = real.VariantClear(&va);
                    _ = Stand.VariantClear(&vb);
                }
            }
        }

        // 4. VarFormatDateTime: namedFormat -1..5 across date/numeric/string/empty/null inputs
        VariantSpec[] dtInputs =
        [
            new("Empty", VarType.Empty),
            new("Null", VarType.Null),
            new("Date(0)", VarType.Date, BitConverter.DoubleToInt64Bits(0.0)),
            new("Date(0.5)", VarType.Date, BitConverter.DoubleToInt64Bits(0.5)),
            new("Date(2024-03-05)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0)),
            new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)),
            new("Date(-0.25)", VarType.Date, BitConverter.DoubleToInt64Bits(-0.25)),
            new("I4(45356)", VarType.I4, 45356),
            new("Bstr('2024-03-05')", VarType.Bstr, Text: "2024-03-05"),
            new("Bstr('2024-03-05 14:07:09')", VarType.Bstr, Text: "2024-03-05 14:07:09"),
            new("Bstr('')", VarType.Bstr, Text: ""),
            new("Bstr('not-a-date')", VarType.Bstr, Text: "not-a-date"),
            new("Bstr(null)", VarType.Bstr, Text: null),
            new("Date(1e10)", VarType.Date, BitConverter.DoubleToInt64Bits(1e10)),
        ];
        foreach (VariantSpec spec in dtInputs)
        {
            foreach (int nf in new[] { -1, 0, 1, 2, 3, 4, 5 })
            {
                NativeVariant va = spec.Build(real), vb = spec.Build(Stand);
                try
                {
                    nint ba = 0, bb = 0;
                    CompareBstr($"VarFormatDateTime({spec.Name}, {nf})",
                        real.VarFormatDateTime(&va, nf, 0, &ba), ba,
                        StandIns.VarFormatDateTimeCore(&vb, nf, 0, lcid, &bb), bb);
                }
                finally
                {
                    _ = real.VariantClear(&va);
                    _ = Stand.VariantClear(&vb);
                }
            }
        }

        // 5. VarFormat: null/empty, named numeric/date, custom numeric/date/text patterns, multi-section, week rules
        (VariantSpec Input, string? Pattern, int FirstDay, int FirstWeek)[] fmtCases =
        [
            // Null / empty format
            (new("I4(123)", VarType.I4, 123), null, 1, 1),
            (new("I4(123)", VarType.I4, 123), "", 1, 1),
            (new("Null", VarType.Null), null, 1, 1),
            (new("Null", VarType.Null), "", 1, 1),
            (new("Empty", VarType.Empty), "", 1, 1),
            (new("Bool(T)", VarType.Bool, 0xFFFF), "", 1, 1),
            (new("Bool(F)", VarType.Bool, 0), "", 1, 1),
            (new("Bstr('hello')", VarType.Bstr, Text: "hello"), "", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "", 1, 1),

            // Named numeric formats
            (new("R8(1234.567)", VarType.R8, BitConverter.DoubleToInt64Bits(1234.567)), "General Number", 1, 1),
            (new("R8(1234.567)", VarType.R8, BitConverter.DoubleToInt64Bits(1234.567)), "Currency", 1, 1),
            (new("CY(-1234.56)", VarType.Currency, -12345600), "Currency", 1, 1),
            (new("R8(1234.567)", VarType.R8, BitConverter.DoubleToInt64Bits(1234.567)), "Fixed", 1, 1),
            (new("R8(1234.567)", VarType.R8, BitConverter.DoubleToInt64Bits(1234.567)), "Standard", 1, 1),
            (new("R8(0.5678)", VarType.R8, BitConverter.DoubleToInt64Bits(0.5678)), "Percent", 1, 1),
            (new("R8(1234.567)", VarType.R8, BitConverter.DoubleToInt64Bits(1234.567)), "Scientific", 1, 1),
            (new("I4(1)", VarType.I4, 1), "Yes/No", 1, 1),
            (new("I4(0)", VarType.I4, 0), "Yes/No", 1, 1),
            (new("Bool(F)", VarType.Bool, 0), "True/False", 1, 1),
            (new("Bool(T)", VarType.Bool, 0xFFFF), "On/Off", 1, 1),
            (new("Null", VarType.Null), "Currency", 1, 1),
            (new("Null", VarType.Null), "Yes/No", 1, 1),
            (new("Empty", VarType.Empty), "Currency", 1, 1),
            (new("Empty", VarType.Empty), "Fixed", 1, 1),
            (new("Empty", VarType.Empty), "0.00", 1, 1),
            (new("Empty", VarType.Empty), "yyyy-mm-dd", 1, 1),
            (new("Bstr('1e300')", VarType.Bstr, Text: "1e300"), "General Number", 1, 1),
            (new("Bstr('1e-300')", VarType.Bstr, Text: "1e-300"), "General Number", 1, 1),
            (new("Bstr('1e20')", VarType.Bstr, Text: "1e20"), "General Number", 1, 1),
            (new("Date(1e10)", VarType.Date, BitConverter.DoubleToInt64Bits(1e10)), "", 1, 1),
            (new("Date(1e10)", VarType.Date, BitConverter.DoubleToInt64Bits(1e10)), "General Date", 1, 1),

            // Named date/time formats
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "General Date", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "Long Date", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "Medium Date", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "Short Date", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "Long Time", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "Medium Time", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "Short Time", 1, 1),

            // Custom numeric formats
            (new("I4(42)", VarType.I4, 42), "0000", 1, 1),
            (new("I4(-5)", VarType.I4, unchecked((uint)-5)), "0000", 1, 1),
            (new("I4(-5)", VarType.I4, unchecked((uint)-5)), "0;", 1, 1),
            (new("I4(0)", VarType.I4, 0), "0;(0);", 1, 1),
            (new("Null", VarType.Null), "0;(0);z;", 1, 1),
            (new("R8(1e30)", VarType.R8, BitConverter.DoubleToInt64Bits(1e30)), "0.00E+00", 1, 1),
            (new("R8(1e-20)", VarType.R8, BitConverter.DoubleToInt64Bits(1e-20)), "Scientific", 1, 1),
            (new("Bstr(null)", VarType.Bstr, Text: null), "0.00", 1, 1),
            (new("Date(100-01-01)", VarType.Date, BitConverter.DoubleToInt64Bits(-657434.0)), "yyyy-mm-dd", 1, 1),
            (new("Date(9999-12-31)", VarType.Date, BitConverter.DoubleToInt64Bits(2958465.0)), "yyyy-mm-dd", 1, 1),
            (new("Date(9999-12-31)", VarType.Date, BitConverter.DoubleToInt64Bits(2958465.0)), "ww", 2, 2),
            (new("I4(7)", VarType.I4, 7), "000", 1, 1),
            (new("I4(0)", VarType.I4, 0), "#", 1, 1),
            (new("R8(0.5)", VarType.R8, BitConverter.DoubleToInt64Bits(0.5)), "#.00", 1, 1),
            (new("R8(12.5)", VarType.R8, BitConverter.DoubleToInt64Bits(12.5)), ".00", 1, 1),
            (new("R8(0.5)", VarType.R8, BitConverter.DoubleToInt64Bits(0.5)), ".00", 1, 1),
            (new("I4(1234)", VarType.I4, 1234), "00-00", 1, 1),
            (new("I4(123456)", VarType.I4, 123456), "00-00", 1, 1),
            (new("I4(5)", VarType.I4, 5), "0##", 1, 1),
            (new("I4(5)", VarType.I4, 5), "0#0", 1, 1),
            (new("I4(12345)", VarType.I4, 12345), "(000) 000-0000", 1, 1),
            (new("I4(1234)", VarType.I4, 1234), ",0", 1, 1),
            (new("I4(1234)", VarType.I4, 1234), "0 a, b", 1, 1),
            (new("I4(10000000)", VarType.I4, 10000000), "t", 1, 1),
            (new("I4(-1)", VarType.I4, unchecked((uint)-1)), "t;neg;zero;nil", 1, 1),
            (new("R8(-1234.5)", VarType.R8, BitConverter.DoubleToInt64Bits(-1234.5)), "$0.00E+00", 1, 1),
            (new("R8(1.2)", VarType.R8, BitConverter.DoubleToInt64Bits(1.2)), "#.##E+00", 1, 1),
            (new("R8(1234.5)", VarType.R8, BitConverter.DoubleToInt64Bits(1234.5)), "0", 1, 1),
            (new("R8(-1234.5)", VarType.R8, BitConverter.DoubleToInt64Bits(-1234.5)), "0", 1, 1),
            (new("R8(2.5)", VarType.R8, BitConverter.DoubleToInt64Bits(2.5)), "0", 1, 1),
            (new("R8(-2.5)", VarType.R8, BitConverter.DoubleToInt64Bits(-2.5)), "0", 1, 1),
            (new("R8(1234.5)", VarType.R8, BitConverter.DoubleToInt64Bits(1234.5)), "#,##0.00", 1, 1),
            (new("R8(1234.5)", VarType.R8, BitConverter.DoubleToInt64Bits(1234.5)), "$#,##0.00", 1, 1),
            (new("R8(-1234.5)", VarType.R8, BitConverter.DoubleToInt64Bits(-1234.5)), "#,##0.00;(#,##0.00);0.00", 1, 1),
            (new("R8(0.0)", VarType.R8, BitConverter.DoubleToInt64Bits(0.0)), "#,##0.00;(#,##0.00);\"zero\"", 1, 1),
            (new("R8(1234.5)", VarType.R8, BitConverter.DoubleToInt64Bits(1234.5)), "#.##", 1, 1),
            (new("R8(0.5)", VarType.R8, BitConverter.DoubleToInt64Bits(0.5)), "0.00%", 1, 1),
            (new("R8(12345.678)", VarType.R8, BitConverter.DoubleToInt64Bits(12345.678)), "0.00E+00", 1, 1),
            (new("R8(0.000123)", VarType.R8, BitConverter.DoubleToInt64Bits(0.000123)), "0.00E-00", 1, 1),
            (new("R8(12345.6)", VarType.R8, BitConverter.DoubleToInt64Bits(12345.6)), "0.00e+00", 1, 1),
            (new("R8(1234567)", VarType.R8, BitConverter.DoubleToInt64Bits(1234567)), "#,##0,", 1, 1),
            (new("I4(-5)", VarType.I4, unchecked((uint)-5)), "0;(0)", 1, 1),
            (new("I4(5)", VarType.I4, 5), "\\000", 1, 1),
            (new("I4(5)", VarType.I4, 5), "\"id=\"000", 1, 1),
            (new("I4(1)", VarType.I4, 1), "pos;neg;zero;nil", 1, 1),
            (new("I4(-1)", VarType.I4, unchecked((uint)-1)), "pos;neg;zero;nil", 1, 1),
            (new("I4(0)", VarType.I4, 0), "pos;neg;zero;nil", 1, 1),
            (new("Null", VarType.Null), "pos;neg;zero;nil", 1, 1),
            (new("Null", VarType.Null), "0;(0);z;nil", 1, 1),
            (new("Null", VarType.Null), "0.00", 1, 1),
            (new("Bstr('')", VarType.Bstr, Text: ""), "0.00", 1, 1),
            (new("Bstr('abc')", VarType.Bstr, Text: "abc"), "0.00", 1, 1),
            (new("Bstr('12.3')", VarType.Bstr, Text: "12.3"), "0.00", 1, 1),

            // Custom date/time formats
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "yyyy-mm-dd hh:nn:ss", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "yyyy-mm-dd hh:mm:ss", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "yyyy\\/mm\\/dd", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "d/m/yy", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "dddd, mmmm d, yyyy", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "ddd mmm", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "ddddd", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "dddddd", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "ttttt", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "c", 1, 1),
            (new("Date(2024-03-05 00:00:00)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0)), "h:nn AM/PM", 1, 1),
            (new("Date(2024-03-05 12:00:00)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.5)), "h:nn AM/PM", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "h:nn AM/PM", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "h:nn a/p", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "hh:nn:ss ampm", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "q", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "qq", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "hhh", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "yyy", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "y", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "w", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "ww", 1, 1),
            (new("Date(2024-12-30)", VarType.Date, BitConverter.DoubleToInt64Bits(45656.0)), "ww", 2, 2),
            (new("Date(2024-12-30)", VarType.Date, BitConverter.DoubleToInt64Bits(45656.0)), "ww", 1, 1),
            (new("Date(2024-12-30)", VarType.Date, BitConverter.DoubleToInt64Bits(45656.0)), "ww", 0, 0),
            (new("R8(0.5)", VarType.R8, BitConverter.DoubleToInt64Bits(0.5)), "hh:nn", 1, 1),
            (new("R8(-0.25)", VarType.R8, BitConverter.DoubleToInt64Bits(-0.25)), "yyyy-mm-dd hh:nn", 1, 1),
            (new("I4(0)", VarType.I4, 0), "yyyy-mm-dd", 1, 1),
            (new("Null", VarType.Null), "yyyy-mm-dd hh:nn:ss", 1, 1),
            (new("I4(1)", VarType.I4, 1), "0", 8, 1),  // invalid firstDay
            (new("I4(1)", VarType.I4, 1), "0", 1, 4),  // invalid firstWeek

            // Custom text formats
            (new("Bstr('abc')", VarType.Bstr, Text: "abc"), ">", 1, 1),
            (new("Bstr('AbC')", VarType.Bstr, Text: "AbC"), "<", 1, 1),
            (new("Bstr('\u017F\u03C2')", VarType.Bstr, Text: "\u017F\u03C2"), ">", 1, 1),
            (new("Bstr('\u017F\u03C2')", VarType.Bstr, Text: "\u017F\u03C2"), "<", 1, 1),
            (new("Bstr('')", VarType.Bstr, Text: ""), ">", 1, 1),
            (new("Bstr('ab')", VarType.Bstr, Text: "ab"), "@@@@", 1, 1),
            (new("Bstr('ab')", VarType.Bstr, Text: "ab"), "!@@@@", 1, 1),
            (new("Bstr('123')", VarType.Bstr, Text: "123"), "&&&&&", 1, 1),
            (new("Bstr('1234')", VarType.Bstr, Text: "1234"), "@@-@@", 1, 1),
            (new("Bstr('123456')", VarType.Bstr, Text: "123456"), "@@-@@", 1, 1),
            (new("Bstr('123456')", VarType.Bstr, Text: "123456"), "@@-@@x", 1, 1),
            (new("Bstr('123456')", VarType.Bstr, Text: "123456"), "!@@-@@", 1, 1),
            (new("Bstr('123456')", VarType.Bstr, Text: "123456"), "!@@-@@x", 1, 1),
            (new("Bstr('')", VarType.Bstr, Text: ""), "@;empty", 1, 1),
            (new("Null", VarType.Null), "@;empty", 1, 1),

            // Wave 185 Track 2 calibration: trailing decimal point (evidence/r-expr-1b/fmt-numeric-patterns #491)
            (new("R8(1.5)", VarType.R8, BitConverter.DoubleToInt64Bits(1.5)), "0.", 1, 1),
            (new("R8(1.5)", VarType.R8, BitConverter.DoubleToInt64Bits(1.5)), "#.", 1, 1),
            (new("R8(1.5)", VarType.R8, BitConverter.DoubleToInt64Bits(1.5)), "0.#", 1, 1),
            (new("R8(1.5)", VarType.R8, BitConverter.DoubleToInt64Bits(1.5)), "#.#", 1, 1),
            (new("R8(1.5)", VarType.R8, BitConverter.DoubleToInt64Bits(1.5)), ".#", 1, 1),
            (new("R8(1.5)", VarType.R8, BitConverter.DoubleToInt64Bits(1.5)), "#,##0.", 1, 1),
            (new("R8(1.5)", VarType.R8, BitConverter.DoubleToInt64Bits(1.5)), "0.E+00", 1, 1),
            (new("R8(1.5)", VarType.R8, BitConverter.DoubleToInt64Bits(1.5)), "0.#E+00", 1, 1),
            (new("R8(1.5)", VarType.R8, BitConverter.DoubleToInt64Bits(1.5)), "0.%", 1, 1),
            (new("R8(2.0)", VarType.R8, BitConverter.DoubleToInt64Bits(2.0)), "0.", 1, 1),
            (new("R8(2.0)", VarType.R8, BitConverter.DoubleToInt64Bits(2.0)), "#.", 1, 1),
            (new("R8(2.0)", VarType.R8, BitConverter.DoubleToInt64Bits(2.0)), "0.#", 1, 1),
            (new("R8(2.0)", VarType.R8, BitConverter.DoubleToInt64Bits(2.0)), "#.#", 1, 1),
            (new("R8(2.0)", VarType.R8, BitConverter.DoubleToInt64Bits(2.0)), ".#", 1, 1),
            (new("R8(2.0)", VarType.R8, BitConverter.DoubleToInt64Bits(2.0)), "0.E+00", 1, 1),
            (new("R8(2.0)", VarType.R8, BitConverter.DoubleToInt64Bits(2.0)), "0.#E+00", 1, 1),
            (new("R8(0.0)", VarType.R8, BitConverter.DoubleToInt64Bits(0.0)), "0.", 1, 1),
            (new("R8(0.0)", VarType.R8, BitConverter.DoubleToInt64Bits(0.0)), "#.", 1, 1),
            (new("R8(0.0)", VarType.R8, BitConverter.DoubleToInt64Bits(0.0)), "0.#", 1, 1),
            (new("R8(0.0)", VarType.R8, BitConverter.DoubleToInt64Bits(0.0)), "#.#", 1, 1),
            (new("R8(0.0)", VarType.R8, BitConverter.DoubleToInt64Bits(0.0)), ".#", 1, 1),
            (new("R8(0.0)", VarType.R8, BitConverter.DoubleToInt64Bits(0.0)), "0.E+00", 1, 1),
            (new("R8(0.4)", VarType.R8, BitConverter.DoubleToInt64Bits(0.4)), "0.", 1, 1),
            (new("R8(0.4)", VarType.R8, BitConverter.DoubleToInt64Bits(0.4)), "#.", 1, 1),
            (new("R8(-1.5)", VarType.R8, BitConverter.DoubleToInt64Bits(-1.5)), "0.", 1, 1),
            (new("I4(1234)", VarType.I4, 1234), "#.##", 1, 1),
            (new("I4(1234)", VarType.I4, 1234), "0.##", 1, 1),
            (new("R8(1.5)", VarType.R8, BitConverter.DoubleToInt64Bits(1.5)), "0.x", 1, 1),
            (new("R8(2.0)", VarType.R8, BitConverter.DoubleToInt64Bits(2.0)), "0.#x", 1, 1),

            // Wave 185 Track 2 calibration: long string truncation (evidence/r-expr-1b/meta-memo-functions #198, #211)
            (new("Bstr(254)", VarType.Bstr, Text: string.Concat(Enumerable.Repeat("abcdefghij", 25)) + "abcd"), ">", 1, 1),
            (new("Bstr(255)", VarType.Bstr, Text: string.Concat(Enumerable.Repeat("abcdefghij", 25)) + "abcde"), ">", 1, 1),
            (new("Bstr(256)", VarType.Bstr, Text: string.Concat(Enumerable.Repeat("abcdefghij", 25)) + "abcdef"), ">", 1, 1),
            (new("Bstr(300)", VarType.Bstr, Text: string.Concat(Enumerable.Repeat("abcdefghij", 30))), ">", 1, 1),
            (new("Bstr(300)", VarType.Bstr, Text: string.Concat(Enumerable.Repeat("abcdefghij", 30))), "<", 1, 1),
            (new("Bstr(300)", VarType.Bstr, Text: string.Concat(Enumerable.Repeat("abcdefghij", 30))), "@@", 1, 1),
            (new("Bstr(300)", VarType.Bstr, Text: string.Concat(Enumerable.Repeat("abcdefghij", 30))), "&&", 1, 1),
            (new("Bstr(300)", VarType.Bstr, Text: string.Concat(Enumerable.Repeat("abcdefghij", 30))), "!@@", 1, 1),
            (new("Bstr(300)", VarType.Bstr, Text: string.Concat(Enumerable.Repeat("abcdefghij", 30))), "", 1, 1),
            (new("Bstr(300)", VarType.Bstr, Text: string.Concat(Enumerable.Repeat("abcdefghij", 30))), null, 1, 1),
            (new("Bstr(300)", VarType.Bstr, Text: string.Concat(Enumerable.Repeat("abcdefghij", 30))), "0.00", 1, 1),
            (new("Bstr(300)", VarType.Bstr, Text: string.Concat(Enumerable.Repeat("abcdefghij", 30))), "yyyy-mm-dd", 1, 1),
            (new("Bstr(300)", VarType.Bstr, Text: string.Concat(Enumerable.Repeat("abcdefghij", 30))), "General Number", 1, 1),
            (new("Bstr(300)", VarType.Bstr, Text: string.Concat(Enumerable.Repeat("abcdefghij", 30))), "General Date", 1, 1),
            (new("Bstr(300)", VarType.Bstr, Text: string.Concat(Enumerable.Repeat("abcdefghij", 30))), "Currency", 1, 1),
            (new("Bstr(300)", VarType.Bstr, Text: string.Concat(Enumerable.Repeat("abcdefghij", 30))), "prefix@@", 1, 1),
            (new("Bstr(300)", VarType.Bstr, Text: string.Concat(Enumerable.Repeat("abcdefghij", 30))), "!prefix@@", 1, 1),
            (new("Bstr(300)", VarType.Bstr, Text: string.Concat(Enumerable.Repeat("abcdefghij", 30))), new string('@', 250), 1, 1),
            (new("Bstr(300)", VarType.Bstr, Text: string.Concat(Enumerable.Repeat("abcdefghij", 30))), "!" + new string('@', 250), 1, 1),
            (new("Bstr(252sp+12345)", VarType.Bstr, Text: new string(' ', 252) + "12345"), "0", 1, 1),
            (new("Bstr(253z+123)", VarType.Bstr, Text: new string('0', 253) + "123"), "0", 1, 1),
            (new("Bstr(250sp+date)", VarType.Bstr, Text: new string(' ', 250) + "2024-03-05"), "yyyy", 1, 1),
            (new("Bstr(abc+nul+300x)", VarType.Bstr, Text: "abc\0" + new string('x', 300)), ">", 1, 1),

            // Wave 185 Track 2 calibration: m/mm month vs minute disambiguation (evidence/r-expr-1b/fmt-date-patterns #267)
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "mm:ss", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "m:s", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "mm:s", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "m:ss", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "hh:mm:mm", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "hh:mm:ss mm", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "hh:ss:mm", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "hh:nn:mm", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "hh \"x\" mm", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "hhmm", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "hh/mm", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "hh:mmm", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "hh:mmmm", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "mm:hh", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "mm:hh:mm", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "hh:mm:ss yyyy-mm-dd", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "yyyy-mm-dd mm:ss", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "hh:d:mm", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "hh:m:ss", 1, 1),
            (new("Date(2024-03-05 14:07:09)", VarType.Date, BitConverter.DoubleToInt64Bits(45356.0 + (14 * 3600 + 7 * 60 + 9) / 86400.0)), "nn:ss", 1, 1),
        ];

        foreach (var (spec, pat, fd, fw) in fmtCases)
        {
            NativeVariant va = spec.Build(real), vb = spec.Build(Stand);
            try
            {
                nint ba = 0, bb = 0;
                int ha, hb;
                if (pat is null)
                {
                    ha = real.VarFormat(&va, null, fd, fw, 0, &ba);
                    hb = StandIns.VarFormatCore(&vb, null, fd, fw, 0, lcid, &bb);
                }
                else
                {
                    fixed (char* p = pat)
                    {
                        ha = real.VarFormat(&va, p, fd, fw, 0, &ba);
                        hb = StandIns.VarFormatCore(&vb, p, fd, fw, 0, lcid, &bb);
                    }
                }
                CompareBstr($"VarFormat({spec.Name}, '{pat ?? "<null>"}', {fd},{fw})", ha, ba, hb, bb);
            }
            finally
            {
                _ = real.VariantClear(&va);
                _ = Stand.VariantClear(&vb);
            }
        }

        // Verify direct Stand.* table entries (deterministic en-US 0x0409) and honest NotAvailableOnPlatform refusals
        {
            nint b = 0;
            Assert.Equal(OleAut.S_OK, Stand.VarWeekdayName(1, 0, 1, 0, &b));
            Assert.Equal("Sunday", ReadAndFree(Stand, b));
            Assert.Equal(OleAut.S_OK, Stand.VarMonthName(2, 0, 0, &b));
            Assert.Equal("February", ReadAndFree(Stand, b));
            Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VarWeekdayName(1, 0, 1, 1, &b));
            Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VarMonthName(1, 0, 1, &b));
            NativeVariant vNum = D(-1234.56);
            Assert.Equal(OleAut.S_OK, Stand.VarFormatCurrency(&vNum, -1, -2, -2, -2, 0, &b));
            Assert.Equal("($1,234.56)", ReadAndFree(Stand, b));
            Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VarFormatNumber(&vNum, 2, -2, -2, -2, 1, &b));
            Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VarFormatNumber(&vNum, 256, -2, -2, -2, 0, &b));
            Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VarFormatDateTime(&vNum, 0, 1, &b));
            Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VarFormat(&vNum, null, 1, 1, 1, &b));
            Assert.Equal(OleAut.NotAvailableOnPlatform, StandIns.VarWeekdayNameCore(1, 0, 1, 0, 0x0415 /* unprofiled pl-PL */, &b));
            NativeVariant byRef = new() { Vt = (ushort)(VarType.ByRef | VarType.I4), Pointer = (nint)(&vNum.Int64) };
            Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VarFormatNumber(&byRef, 2, -2, -2, -2, 0, &b));
            Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VarFormatDateTime(&byRef, 0, 0, &b));
            Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VarFormat(&byRef, null, 1, 1, 0, &b));

            // Non-finite floats refuse honestly with NotAvailableOnPlatform (matching StandIns.ConvertToBstr).
            NativeVariant vNan = D(double.NaN);
            NativeVariant vInf = D(double.PositiveInfinity);
            Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VarFormatNumber(&vNan, 2, -2, -2, -2, 0, &b));
            Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VarFormat(&vInf, null, 1, 1, 0, &b));
            fixed (char* pFixed = "Fixed")
            {
                Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VarFormat(&vNan, pFixed, 1, 1, 0, &b));
                Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VarFormat(&vInf, pFixed, 1, 1, 0, &b));
            }

            // Odd-byte BSTR refuses honestly with NotAvailableOnPlatform.
            byte oddByte = 0x41;
            NativeVariant oddBstr = new() { Vt = (ushort)VarType.Bstr, Pointer = Stand.SysAllocStringByteLen(&oddByte, 1) };
            try
            {
                Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VarFormatNumber(&oddBstr, 2, -2, -2, -2, 0, &b));
                Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VarFormat(&oddBstr, null, 1, 1, 0, &b));
            }
            finally
            {
                _ = Stand.VariantClear(&oddBstr);
            }
        }

        Assert.True(diffs.Count == 0, $"{diffs.Count} format stand-in diffs (compared={compared}, first 60):\n" + string.Join("\n", diffs.Take(60)));
        Assert.True(compared >= 1000, $"compared={compared}");
    }

    [WindowsFact]
    public void Format_locale_tables_match_kernel32_GetLocaleInfoW_across_all_13_lcids()
    {
        OleAutTable real = Real();
        uint[] lcids = [0x0409, 0x007F, 0x1C09, 0x0809, 0x0407, 0x040C, 0x0C0A, 0x0410, 0x0413, 0x0416, 0x0419, 0x041D, 0x041F];
        char* buf = stackalloc char[128];
        List<string> diffs = [];

        string WinLocale(uint lcid, uint lctype)
        {
            int n = real.GetLocaleInfoW(lcid, lctype, buf, 128);
            return n > 1 ? new string(buf, 0, n - 1) : string.Empty;
        }

        foreach (uint lcid in lcids)
        {
            Assert.True(StandIns.TryGetFormatLocale(lcid, out StandIns.FormatLocale loc), $"Missing FormatLocale for 0x{lcid:X4}");
            void Check(string field, string winVal, string standVal)
            {
                if (winVal != standVal)
                {
                    diffs.Add($"0x{lcid:X4} {field}: win='{winVal}' (hex={Convert.ToHexString(MemoryMarshal.AsBytes(winVal.AsSpan()))}) | stand='{standVal}' (hex={Convert.ToHexString(MemoryMarshal.AsBytes(standVal.AsSpan()))})");
                }
            }

            // LOCALE_SMONDECIMALSEP=0x16, LOCALE_SMONTHOUSANDSEP=0x17, LOCALE_IDIGITS=0x11, LOCALE_ICURRDIGITS=0x19,
            // LOCALE_ILZERO=0x12, LOCALE_INEGNUMBER=0x1010, LOCALE_ICURRENCY=0x1B, LOCALE_INEGCURR=0x1C,
            // LOCALE_SDATE=0x1D, LOCALE_STIME=0x1E, LOCALE_SLONGDATE=0x20
            Check("MonDecimalSep", WinLocale(lcid, 0x0016), loc.MonDecimalSep.ToString());
            Check("MonGroupSep", WinLocale(lcid, 0x0017), loc.MonGroupSep.ToString());
            Check("NumDigits", WinLocale(lcid, 0x0011), loc.NumDigits.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Check("MonDigits", WinLocale(lcid, 0x0019), loc.MonDigits.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Check("LeadingZero", WinLocale(lcid, 0x0012), loc.LeadingZero ? "1" : "0");
            Check("NegNumberFormat", WinLocale(lcid, 0x1010), loc.NegNumberFormat.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Check("PosCurrencyFormat", WinLocale(lcid, 0x001B), loc.PosCurrencyFormat.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Check("NegCurrencyFormat", WinLocale(lcid, 0x001C), loc.NegCurrencyFormat.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Check("DateSep", WinLocale(lcid, 0x001D), loc.DateSep.ToString());
            Check("TimeSep", WinLocale(lcid, 0x001E), loc.TimeSep.ToString());
            Check("LongDatePattern", WinLocale(lcid, 0x0020), loc.LongDatePattern);

            // LOCALE_SDAYNAME1..7 (0x2A..0x30: Mon..Sun) and LOCALE_SABBREVDAYNAME1..7 (0x31..0x37: Mon..Sun)
            for (int d = 0; d < 7; d++)
            {
                uint winIdx = (uint)(d == 0 ? 6 : d - 1); // our arrays are 0=Sun..6=Sat; Windows SDAYNAME1=Mon..7=Sun
                Check($"FullWeekday[{d}]", WinLocale(lcid, 0x002A + winIdx), loc.FullWeekdays[d]);
                Check($"AbbrevWeekday[{d}]", WinLocale(lcid, 0x0031 + winIdx), loc.AbbrevWeekdays[d]);
            }
            // LOCALE_SMONTHNAME1..12 (0x38..0x43) and LOCALE_SABBREVMONTHNAME1..12 (0x44..0x4F)
            for (int m = 0; m < 12; m++)
            {
                Check($"FullMonth[{m}]", WinLocale(lcid, 0x0038 + (uint)m), loc.FullMonths[m]);
                Check($"AbbrevMonth[{m}]", WinLocale(lcid, 0x0044 + (uint)m), loc.AbbrevMonths[m]);
            }
        }

        Assert.True(diffs.Count == 0, $"{diffs.Count} FormatLocale vs Windows 11 GetLocaleInfoW diffs:\n" + string.Join("\n", diffs));
    }
}
