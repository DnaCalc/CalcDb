using System.Runtime.InteropServices;
using CalcDb.Evidence;

namespace CalcDb.Oracle.Worker;

/// <summary>
/// Raw IDispatch driver for the <c>native-idispatch/x64</c> caller surface (R-ORACLE-1 OR-WIRE/OR-OBS).
/// Calls go through vtable slots with unmanaged VARIANTs, so the capture sees exactly what the native
/// object returned: no RCW, no managed VARIANT conversion, explicit Release of every owned reference.
/// </summary>
internal sealed unsafe class Dispatch
{
    private const int DispEException = unchecked((int)0x80020009);
    internal const long MaxCapturedArrayElements = 20_000;
    private readonly Lock _identityLock = new();
    private readonly Dictionary<nint, string> _identities = [];
    private int _nextLabel;
    private readonly int _lcid;

    public Dispatch(int lcid)
    {
        _lcid = lcid;
    }

    public int GetIdsOfNames(nint dispatch, string name, out int dispId)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, Guid*, char**, uint, int, int*, int>)(*(nint**)dispatch)[5];
        Guid iidNull = Guid.Empty;
        int id = 0;
        int hr;
        fixed (char* pName = name)
        {
            char* names = pName;
            hr = fn(dispatch, &iidNull, &names, 1, _lcid, &id);
        }
        dispId = id;
        return hr;
    }

    /// <summary>
    /// One GetIDsOfNames call for a member and its named arguments (R-ERR-1 ERR-BIND): <paramref name="ids"/>[0] is the
    /// member's DISPID, the rest are the arguments' DISPIDs in the order given.
    /// </summary>
    public int GetIdsOfNames(nint dispatch, IReadOnlyList<string> names, int[] ids)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, Guid*, char**, uint, int, int*, int>)(*(nint**)dispatch)[5];
        Guid iidNull = Guid.Empty;
        var pointers = new nint[names.Count];
        try
        {
            for (int i = 0; i < names.Count; i++)
            {
                pointers[i] = Marshal.StringToHGlobalUni(names[i]);
            }
            fixed (nint* p = pointers)
            fixed (int* pIds = ids)
            {
                return fn(dispatch, &iidNull, (char**)p, (uint)names.Count, _lcid, pIds);
            }
        }
        finally
        {
            foreach (nint p in pointers)
            {
                Marshal.FreeHGlobal(p);
            }
        }
    }

    /// <summary>
    /// Capture a VARIANT that may be <c>VT_BYREF</c>: the referenced value is read through the pointer without being
    /// changed. Used for by-reference arguments and for the arguments an event source passes to the worker's sink.
    /// </summary>
    public CapturedValue CaptureMaybeByRef(Variant* v, out bool byRef)
    {
        int vt = v->Vt;
        byRef = (vt & 0x4000) != 0;
        if (!byRef)
        {
            return CaptureValue(v);
        }
        if (v->Ptr == 0)
        {
            return CapturedValue.Refused(vt, "VT_BYREF with a null pointer.");
        }
        int baseVt = vt & ~0x4000;
        if (baseVt == 12)
        {
            return CaptureValue((Variant*)v->Ptr);
        }
        Variant tmp = default;
        byte* src = (byte*)v->Ptr;
        int size = (baseVt & 0x2000) != 0 ? sizeof(nint) : baseVt switch
        {
            16 or 17 => 1,
            2 or 11 or 18 => 2,
            3 or 4 or 10 or 19 or 22 or 23 => 4,
            5 or 6 or 7 or 20 or 21 => 8,
            8 or 9 or 13 => sizeof(nint),
            14 => 16,
            _ => 0,
        };
        if (size == 0)
        {
            return CapturedValue.Refused(vt, "VT_BYREF of this type is not representable.");
        }
        if (baseVt == 14)
        {
            Buffer.MemoryCopy(src, &tmp, 16, 16);
        }
        else
        {
            Buffer.MemoryCopy(src, (byte*)&tmp + 8, 16, size);
        }
        tmp.Vt = (ushort)baseVt;
        return CaptureValue(&tmp);
    }

    /// <summary>The outcome of one Invoke and its observed error channels.</summary>
    public sealed record Outcome(
        int Hr,
        CapturedValue? Result,
        nint ResultObject,
        uint ArgErr,
        ExcepInfoObservation? ExcepInfo,
        ErrorInfoObservation? ErrorInfo,
        IReadOnlyList<string> Order);

    /// <summary>
    /// Invoke a member. <paramref name="args"/> are given in source order and passed reversed, as
    /// IDispatch requires. A returned object is AddRef'ed by the VARIANT and handed to the caller in
    /// <see cref="Outcome.ResultObject"/>; every other result is captured and cleared here.
    /// </summary>
    public Outcome Invoke(nint dispatch, int dispId, ushort flags, Variant[] args, IReadOnlyList<string> recipe) =>
        Invoke(dispatch, dispId, flags, args, recipe, [], []);

    /// <summary>
    /// Builds the COM Automation <c>DISPPARAMS</c> arrays (<c>rgvarg</c> and <c>rgdispidNamedArgs</c>) from source-order
    /// positional arguments and named arguments (OR-WIRE, R-ERR-1). For <c>DISPATCH_PROPERTYPUT</c> (4) and
    /// <c>DISPATCH_PROPERTYPUTREF</c> (8) with at least one positional argument, the property value (last source
    /// argument) is placed at <c>rgvarg[0]</c> and paired with <c>DISPID_PROPERTYPUT</c> (-3) at
    /// <c>rgdispidNamedArgs[0]</c>, followed by any caller-supplied named arguments and the remaining positional
    /// arguments reversed.
    /// </summary>
    internal static (Variant[] RgVarg, int[] RgDispIdNamedArgs) BuildDispParams(ushort flags, Variant[] args, Variant[] named, int[] namedIds)
    {
        if (named.Length != namedIds.Length)
        {
            throw new ArgumentException("Named argument values and DISPIDs must have the same length.", nameof(namedIds));
        }
        bool isPut = (flags & (4 | 8)) != 0 && args.Length > 0;
        var reversed = new Variant[named.Length + args.Length];
        if (isPut)
        {
            reversed[0] = args[^1];
            for (int i = 0; i < named.Length; i++)
            {
                reversed[1 + i] = named[i];
            }
            for (int i = 0; i < args.Length - 1; i++)
            {
                reversed[1 + named.Length + i] = args[args.Length - 2 - i];
            }
            var effectiveNamedIds = new int[1 + namedIds.Length];
            effectiveNamedIds[0] = -3; // DISPID_PROPERTYPUT
            if (namedIds.Length > 0)
            {
                Array.Copy(namedIds, 0, effectiveNamedIds, 1, namedIds.Length);
            }
            return (reversed, effectiveNamedIds);
        }
        for (int i = 0; i < named.Length; i++)
        {
            reversed[i] = named[i];
        }
        for (int i = 0; i < args.Length; i++)
        {
            reversed[named.Length + i] = args[args.Length - 1 - i];
        }
        return (reversed, namedIds);
    }

    /// <summary>
    /// Invoke with named arguments: <c>rgvarg</c> holds the named values first, in the order of
    /// <paramref name="namedIds"/> (with <c>DISPID_PROPERTYPUT</c> at index 0 for property puts), then the remaining
    /// positional ones reversed, as IDispatch requires.
    /// </summary>
    public Outcome Invoke(nint dispatch, int dispId, ushort flags, Variant[] args, IReadOnlyList<string> recipe, Variant[] named, int[] namedIds)
    {
        var order = new List<string>();
        if (recipe.Contains("clearErrorInfoBefore"))
        {
            _ = Native.SetErrorInfo(0, 0);
            order.Add("clearErrorInfoBefore");
        }

        (Variant[] reversed, int[] effectiveNamedIds) = BuildDispParams(flags, args, named, namedIds);

        Variant result = default;
        ExcepInfo excep = default;
        uint argErr = 0;
        int hr;
        var fn = (delegate* unmanaged[Stdcall]<nint, int, Guid*, int, ushort, DispParams*, Variant*, ExcepInfo*, uint*, int>)(*(nint**)dispatch)[6];
        fixed (Variant* pArgs = reversed)
        fixed (int* pNamed = effectiveNamedIds)
        {
            var dp = new DispParams
            {
                Args = reversed.Length == 0 ? null : pArgs,
                NamedArgs = effectiveNamedIds.Length == 0 ? null : pNamed,
                ArgCount = (uint)reversed.Length,
                NamedArgCount = (uint)effectiveNamedIds.Length,
            };
            Guid iidNull = Guid.Empty;
            hr = fn(dispatch, dispId, &iidNull, _lcid, flags, &dp, &result, &excep, &argErr);
        }
        order.Add("return");

        CapturedValue? captured = null;
        nint resultObject = 0;
        if (hr >= 0)
        {
            captured = CaptureValue(&result);
            int vt = result.Vt;
            if ((vt == 9 || vt == 13) && result.Ptr != 0)
            {
                resultObject = result.Ptr; // ownership moves to the caller; do not clear
            }
            else
            {
                _ = Native.VariantClear(&result);
            }
        }

        ExcepInfoObservation? excepInfo = null;
        if (hr == DispEException && recipe.Contains("excepinfo"))
        {
            excepInfo = CaptureExcepInfo(ref excep, recipe.Contains("deferredFill"));
            order.Add("excepinfo");
        }
        else
        {
            FreeExcepInfo(ref excep);
        }

        ErrorInfoObservation? errorInfo = null;
        if (hr < 0 && recipe.Contains("errorInfo"))
        {
            errorInfo = CaptureErrorInfo();
            order.Add("errorInfo");
        }

        return new Outcome(hr, captured, resultObject, argErr, excepInfo, errorInfo, order);
    }

    /// <summary>Capture the active value of a VARIANT without changing or freeing it.</summary>
    public CapturedValue CaptureValue(Variant* v)
    {
        int vt = v->Vt;
        if ((vt & 0x4000) != 0)
        {
            return CapturedValue.Refused(vt, "VT_BYREF results are not representable in calcdb.capture/1.");
        }
        if ((vt & 0x2000) != 0)
        {
            return CaptureArray(vt, v->Ptr);
        }
        return vt switch
        {
            0 or 1 => CapturedValue.Simple(vt),
            2 => CapturedValue.FromInteger(vt, v->I2),
            3 or 22 => CapturedValue.FromInteger(vt, v->I4),
            16 => CapturedValue.FromInteger(vt, v->I1),
            17 => CapturedValue.FromInteger(vt, v->UI1),
            18 => CapturedValue.FromInteger(vt, (ushort)v->I2),
            19 or 23 => CapturedValue.FromInteger(vt, (uint)v->I4),
            20 => CapturedValue.FromInteger(vt, v->I8),
            21 => CapturedValue.FromUnsigned(vt, (ulong)v->I8),
            11 => CapturedValue.FromInteger(vt, v->I2),
            10 => CapturedValue.FromInteger(vt, v->I4),
            4 => CapturedValue.FromSingle(v->R4),
            5 or 7 => CapturedValue.FromDouble(vt, v->R8),
            6 => CapturedValue.FromCurrency(v->I8),
            8 => CaptureBstr(v->Ptr),
            14 => new CapturedValue { Vt = vt, VtName = CapturedValue.NameOf(vt), Decimal = new DecimalParts(v->DecScale, v->DecSign, v->DecHi32, v->DecLo64) },
            9 or 13 => CaptureObject(vt, v->Ptr),
            _ => CapturedValue.Refused(vt, "VARTYPE not representable in calcdb.capture/1."),
        };
    }

    public static CapturedValue CaptureBstr(nint bstr)
    {
        if (bstr == 0)
        {
            return CapturedValue.FromBstrBytes([]) with { Display = "null BSTR pointer" };
        }
        uint length = Native.SysStringByteLen(bstr);
        return CapturedValue.FromBstrBytes(new ReadOnlySpan<byte>((void*)bstr, checked((int)length)));
    }

    /// <summary>
    /// Release a reference this worker owns. When the count reaches zero the object is gone and its canonical
    /// pointer may be reused by a new object, so its identity label is retired.
    /// </summary>
    public uint ReleaseOwned(nint unknown)
    {
        nint canonical = 0;
        if (Native.QueryInterface(unknown, Native.IidIUnknown, out nint c) >= 0 && c != 0)
        {
            canonical = c;
            Native.Release(c);
        }
        uint count = Native.Release(unknown);
        if (count == 0 && canonical != 0)
        {
            lock (_identityLock)
            {
                _identities.Remove(canonical);
            }
        }
        return count;
    }

    /// <summary>
    /// Canonical IUnknown identity label (II-15 §5). A label is retired when the worker sees its object
    /// destroyed, so a later object at the same address gets a new label; labels never repeat in a capture.
    /// </summary>
    public string IdentityOf(nint unknown)
    {
        if (Native.QueryInterface(unknown, Native.IidIUnknown, out nint canonical) < 0 || canonical == 0)
        {
            return "unknown-identity";
        }
        Native.Release(canonical);
        lock (_identityLock)
        {
            if (!_identities.TryGetValue(canonical, out string? label))
            {
                label = "u" + (++_nextLabel).ToString(System.Globalization.CultureInfo.InvariantCulture);
                _identities[canonical] = label;
            }
            return label;
        }
    }

    private CapturedValue CaptureObject(int vt, nint ptr)
    {
        if (ptr == 0)
        {
            return new CapturedValue { Vt = vt, VtName = CapturedValue.NameOf(vt), Display = "null interface pointer" };
        }
        string identity = IdentityOf(ptr);
        (string? name, string? iid) = vt == 9 ? TypeOf(ptr) : (null, null);
        return new CapturedValue { Vt = vt, VtName = CapturedValue.NameOf(vt), Identity = identity, TypeName = name, TypeIid = iid };
    }

    /// <summary>The object's ITypeInfo name and GUID: IDispatch::GetTypeInfo, GetTypeAttr, GetDocumentation.</summary>
    public (string? Name, string? Iid) TypeOf(nint dispatch)
    {
        var getTypeInfo = (delegate* unmanaged[Stdcall]<nint, uint, int, nint*, int>)(*(nint**)dispatch)[4];
        nint typeInfo = 0;
        if (getTypeInfo(dispatch, 0, _lcid, &typeInfo) < 0 || typeInfo == 0)
        {
            return (null, null);
        }
        try
        {
            nint* vtbl = *(nint**)typeInfo;
            string? iid = null;
            nint attr = 0;
            var getTypeAttr = (delegate* unmanaged[Stdcall]<nint, nint*, int>)vtbl[3];
            if (getTypeAttr(typeInfo, &attr) >= 0 && attr != 0)
            {
                iid = (*(Guid*)attr).ToString("B").ToUpperInvariant();
                ((delegate* unmanaged[Stdcall]<nint, nint, void>)vtbl[19])(typeInfo, attr);
            }
            nint name = 0;
            var getDoc = (delegate* unmanaged[Stdcall]<nint, int, nint*, nint*, uint*, nint*, int>)vtbl[12];
            string? text = null;
            if (getDoc(typeInfo, -1, &name, null, null, null) >= 0 && name != 0)
            {
                text = Marshal.PtrToStringBSTR(name);
                Native.SysFreeString(name);
            }
            return (text, iid);
        }
        finally
        {
            Native.Release(typeInfo);
        }
    }

    private CapturedValue CaptureArray(int vt, nint psa)
    {
        if (psa == 0)
        {
            return new CapturedValue { Vt = vt, VtName = CapturedValue.NameOf(vt), Display = "null SAFEARRAY" };
        }
        uint dims = Native.SafeArrayGetDim(psa);
        if (dims == 0)
        {
            return CapturedValue.Refused(vt, "SAFEARRAY has 0 dimensions.");
        }
        var bounds = new List<ArrayBound>((int)Math.Min(dims, 64));
        for (uint d = 1; d <= dims; d++)
        {
            int lbHr = Native.SafeArrayGetLBound(psa, d, out int lb);
            int ubHr = Native.SafeArrayGetUBound(psa, d, out int ub);
            if (lbHr < 0 || ubHr < 0)
            {
                return CapturedValue.Refused(vt, $"SAFEARRAY bounds query failed on dimension {d} (lBound={Native.Hr(lbHr)}, uBound={Native.Hr(ubHr)}).");
            }
            bounds.Add(new ArrayBound(lb, (long)ub - lb + 1));
        }
        int vtHr = Native.SafeArrayGetVartype(psa, out ushort elementVt);
        if (vtHr < 0)
        {
            elementVt = (ushort)(vt & ~(0x2000 | 0x4000));
        }
        if (elementVt == 17 && dims == 1)
        {
            long count = bounds[0].Count;
            if (count < 0 || count > int.MaxValue / 2)
            {
                return CapturedValue.Refused(vt, $"SAFEARRAY of VT_UI1 has invalid byte count {count}.") with
                {
                    Array = new ArrayValue(elementVt, bounds),
                };
            }
            if (Native.SafeArrayAccessData(psa, out nint data) >= 0)
            {
                try
                {
                    string hex = count == 0
                        ? ""
                        : Convert.ToHexStringLower(new ReadOnlySpan<byte>((void*)data, (int)count));
                    return new CapturedValue { Vt = vt, VtName = CapturedValue.NameOf(vt), Array = new ArrayValue(elementVt, bounds) { Bytes = hex } };
                }
                finally
                {
                    _ = Native.SafeArrayUnaccessData(psa);
                }
            }
        }
        return CaptureElements(vt, psa, elementVt, bounds);
    }

    private static readonly HashSet<int> ScalarElementTypes = [2, 3, 4, 5, 6, 7, 10, 11, 16, 17, 18, 19, 20, 21, 22, 23];

    /// <summary>
    /// Validates every dimension's bound (<c>Count &gt;= 0</c>) and computes the total element count without signed
    /// integer overflow (II-15 §5, OR-OBS). Refuses zero dimensions, negative counts, products overflowing
    /// <see cref="int"/>/<see cref="long"/>, or counts exceeding <paramref name="maxElements"/>.
    /// </summary>
    internal static bool TryComputeElementCount(IReadOnlyList<ArrayBound> bounds, long maxElements, out long total, out string? refusalReason)
    {
        total = 0;
        if (bounds.Count == 0)
        {
            refusalReason = "SAFEARRAY has 0 dimensions.";
            return false;
        }
        foreach (ArrayBound b in bounds)
        {
            if (b.Count < 0)
            {
                refusalReason = $"SAFEARRAY has negative bound count {b.Count} (lowerBound {b.LowerBound}).";
                return false;
            }
        }
        Int128 product = 1;
        bool exceeded = false;
        foreach (ArrayBound b in bounds)
        {
            if (b.Count == 0)
            {
                total = 0;
                refusalReason = null;
                return true;
            }
            if (!exceeded)
            {
                product *= b.Count;
                if (product > maxElements || product > int.MaxValue)
                {
                    exceeded = true;
                }
            }
        }
        if (exceeded)
        {
            total = product > long.MaxValue ? long.MaxValue : (long)product;
            refusalReason = $"SAFEARRAY element count exceeds maximum {maxElements}.";
            return false;
        }
        total = (long)product;
        refusalReason = null;
        return true;
    }

    /// <summary>
    /// Element-wise capture of a SAFEARRAY of VARIANT, BSTR, DECIMAL, COM interface (IDispatch/IUnknown), or a scalar
    /// type, in any number of dimensions, the first dimension varying fastest. SafeArrayGetElement returns a copy, which
    /// is captured and then freed. At most 20,000 elements; invalid bounds or a larger array is a named refusal that
    /// keeps its bounds.
    /// </summary>
    internal CapturedValue CaptureElements(int vt, nint psa, ushort elementVt, List<ArrayBound> bounds)
    {
        if (!TryComputeElementCount(bounds, MaxCapturedArrayElements, out long total, out string? boundError)
            || !(elementVt is 12 or 8 or 14 or 9 or 13 || ScalarElementTypes.Contains(elementVt)))
        {
            string reason = boundError is not null
                ? $"SAFEARRAY of VARTYPE {elementVt} with {bounds.Count} dimension(s) is not captured element-wise: {boundError}"
                : $"SAFEARRAY of VARTYPE {elementVt} with {bounds.Count} dimension(s) and {total} element(s) is not captured element-wise.";
            return CapturedValue.Refused(vt, reason) with
            {
                Array = new ArrayValue(elementVt, bounds),
            };
        }
        var elements = new List<CapturedValue>((int)total);
        int dims = bounds.Count;
        int[] index = bounds.Select(b => b.LowerBound).ToArray();
        byte* buffer = stackalloc byte[16];
        fixed (int* rg = index)
        {
            for (long n = 0; n < total; n++)
            {
                // Observed (GetRows smoke test): SafeArrayGetElement takes indices in the order of SafeArrayGetLBound's
                // dimension numbers, dimension 1 first.
                Variant element = default;
                int hr;
                if (elementVt == 12)
                {
                    hr = Native.SafeArrayGetElement(psa, rg, &element);
                    if (hr < 0)
                    {
                        elements.Add(CapturedValue.Refused(0, "SafeArrayGetElement " + Native.Hr(hr)));
                    }
                    else
                    {
                        try
                        {
                            elements.Add(CaptureValue(&element));
                        }
                        finally
                        {
                            _ = Native.VariantClear(&element);
                        }
                    }
                }
                else
                {
                    new Span<byte>(buffer, 16).Clear();
                    hr = Native.SafeArrayGetElement(psa, rg, buffer);
                    if (hr < 0)
                    {
                        elements.Add(CapturedValue.Refused(elementVt, "SafeArrayGetElement " + Native.Hr(hr)));
                    }
                    else if (elementVt == 14)
                    {
                        Buffer.MemoryCopy(buffer, &element, sizeof(Variant), 16);
                        element.Vt = 14;
                        elements.Add(CaptureValue(&element));
                    }
                    else if (elementVt is 9 or 13)
                    {
                        element.Vt = elementVt;
                        element.Ptr = *(nint*)buffer;
                        try
                        {
                            elements.Add(CaptureValue(&element));
                        }
                        finally
                        {
                            if (element.Ptr != 0)
                            {
                                _ = ReleaseOwned(element.Ptr);
                            }
                        }
                    }
                    else if (elementVt == 8)
                    {
                        element.Vt = 8;
                        element.Ptr = *(nint*)buffer;
                        try
                        {
                            elements.Add(CaptureValue(&element));
                        }
                        finally
                        {
                            if (element.Ptr != 0)
                            {
                                Native.SysFreeString(element.Ptr);
                            }
                        }
                    }
                    else
                    {
                        element.Vt = elementVt;
                        element.I8 = *(long*)buffer;
                        elements.Add(CaptureValue(&element));
                    }
                }
                for (int d = 0; d < dims; d++)
                {
                    long nextOffset = (long)index[d] - bounds[d].LowerBound + 1;
                    if (nextOffset < bounds[d].Count)
                    {
                        index[d] = (int)(bounds[d].LowerBound + nextOffset);
                        break;
                    }
                    index[d] = bounds[d].LowerBound;
                }
            }
        }
        return new CapturedValue { Vt = vt, VtName = CapturedValue.NameOf(vt), Array = new ArrayValue(elementVt, bounds) { Elements = elements, ElementOrder = "dim1-fastest" } };
    }

    private static ExcepInfoObservation CaptureExcepInfo(ref ExcepInfo excep, bool allowDeferredFill)
    {
        bool deferred = excep.DeferredFillIn != 0;
        string? deferredHr = null;
        if (deferred && allowDeferredFill)
        {
            fixed (ExcepInfo* p = &excep)
            {
                var fill = (delegate* unmanaged[Stdcall]<ExcepInfo*, int>)excep.DeferredFillIn;
                deferredHr = Native.Hr(fill(p));
            }
        }
        var observation = new ExcepInfoObservation
        {
            WCode = excep.WCode,
            Scode = Native.Hr(excep.Scode),
            Source = excep.BstrSource == 0 ? null : CaptureBstr(excep.BstrSource),
            Description = excep.BstrDescription == 0 ? null : CaptureBstr(excep.BstrDescription),
            HelpFile = excep.BstrHelpFile == 0 ? null : CaptureBstr(excep.BstrHelpFile),
            HelpContext = excep.HelpContext,
            DeferredFillPresent = deferred,
            DeferredFillHresult = deferredHr,
        };
        FreeExcepInfo(ref excep);
        return observation;
    }

    private static void FreeExcepInfo(ref ExcepInfo excep)
    {
        Native.SysFreeString(excep.BstrSource);
        Native.SysFreeString(excep.BstrDescription);
        Native.SysFreeString(excep.BstrHelpFile);
        excep.BstrSource = excep.BstrDescription = excep.BstrHelpFile = 0;
    }

    private static ErrorInfoObservation CaptureErrorInfo()
    {
        int hr = Native.GetErrorInfo(0, out nint info);
        if (hr != 0 || info == 0)
        {
            return new ErrorInfoObservation { GetErrorInfoHresult = Native.Hr(hr), Present = false };
        }
        try
        {
            nint* vtbl = *(nint**)info;
            var getters = new Dictionary<string, string>();
            Guid guid;
            int ghr = ((delegate* unmanaged[Stdcall]<nint, Guid*, int>)vtbl[3])(info, &guid);
            getters["GetGUID"] = Native.Hr(ghr);
            CapturedValue? Bstr(int slot, string getter)
            {
                nint b = 0;
                int r = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)vtbl[slot])(info, &b);
                getters[getter] = Native.Hr(r);
                if (r < 0 || b == 0)
                {
                    return null;
                }
                CapturedValue v = CaptureBstr(b);
                Native.SysFreeString(b);
                return v;
            }
            CapturedValue? source = Bstr(4, "GetSource");
            CapturedValue? description = Bstr(5, "GetDescription");
            CapturedValue? helpFile = Bstr(6, "GetHelpFile");
            uint context;
            int chr = ((delegate* unmanaged[Stdcall]<nint, uint*, int>)vtbl[7])(info, &context);
            getters["GetHelpContext"] = Native.Hr(chr);
            return new ErrorInfoObservation
            {
                GetErrorInfoHresult = Native.Hr(hr),
                Present = true,
                Guid = ghr >= 0 ? guid.ToString("B").ToUpperInvariant() : null,
                Source = source,
                Description = description,
                HelpFile = helpFile,
                HelpContext = chr >= 0 ? context : null,
                GetterHresults = getters,
            };
        }
        finally
        {
            Native.Release(info);
        }
    }
}
