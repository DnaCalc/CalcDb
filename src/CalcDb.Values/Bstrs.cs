using System.Buffers;

using CalcDb.Foundation;

namespace CalcDb.Values;

/// <summary>Fills a newly allocated BSTR span directly; returning false frees the BSTR without publishing it.</summary>
public delegate bool TrySpanFill<T, TState>(Span<T> destination, TState state)
    where TState : allows ref struct;

/// <summary>BSTR construction through the Automation allocator (II-02 §4, T-INT-35/36).</summary>
public static unsafe class Bstrs
{
    /// <summary>An allocated zero-length BSTR (non-null pointer with length 0), recorded in <c>CostCounters</c>.</summary>
    public static nint Empty() => FromBytes(ReadOnlySpan<byte>.Empty);

    /// <summary>
    /// A new BSTR of <paramref name="units"/> UTF-16 units that <paramref name="fill"/> writes straight into its own
    /// buffer (D-STRING-1 direct construction, task n7mw): no intermediate managed string. The caller owns the
    /// result. A fill that throws frees the string first. Zero units give an allocated empty BSTR, not a null one.
    /// </summary>
    public static nint FromUnits<TState>(int units, TState state, SpanAction<char, TState> fill)
        where TState : allows ref struct
    {
        ArgumentOutOfRangeException.ThrowIfNegative(units);
        // A null source allocates an uninitialized string of this length; the allocator writes the terminator. Zero
        // units pass a non-null source, as OwnedVariant.FromBstrBytes does.
        byte one = 0;
        nint bstr = OleAut.SysAllocStringByteLen(units == 0 ? &one : null, checked((uint)units * 2));
        if (bstr == 0)
        {
            throw new AutomationServiceException("SysAllocStringByteLen", OleAut.E_OUTOFMEMORY);
        }
        try
        {
            fill(new Span<char>((void*)bstr, units), state);
        }
        catch
        {
            OleAut.SysFreeString(bstr);
            throw;
        }
        Foundation.Diagnostics.CostCounters counters = Foundation.Diagnostics.CostCounters.Current;
        counters.BstrAllocations++;
        counters.BstrPayloadBytes += (long)units * 2;
        return bstr;
    }

    /// <summary>
    /// Allocates a new BSTR of <paramref name="units"/> UTF-16 units and fills it via <paramref name="fill"/>.
    /// Throws <see cref="AutomationServiceException"/> on OOM; frees the BSTR and returns false when
    /// <paramref name="fill"/> returns false. Increments <c>CostCounters</c> on success.
    /// </summary>
    public static bool TryFromUnits<TState>(int units, TState state, TrySpanFill<char, TState> fill, out nint bstr)
        where TState : allows ref struct
    {
        ArgumentOutOfRangeException.ThrowIfNegative(units);
        byte one = 0;
        nint allocated = OleAut.SysAllocStringByteLen(units == 0 ? &one : null, checked((uint)units * 2));
        if (allocated == 0)
        {
            throw new AutomationServiceException("SysAllocStringByteLen", OleAut.E_OUTOFMEMORY);
        }
        bool ok;
        try
        {
            ok = fill(new Span<char>((void*)allocated, units), state);
        }
        catch
        {
            OleAut.SysFreeString(allocated);
            throw;
        }
        if (!ok)
        {
            OleAut.SysFreeString(allocated);
            bstr = 0;
            return false;
        }
        Foundation.Diagnostics.CostCounters counters = Foundation.Diagnostics.CostCounters.Current;
        counters.BstrAllocations++;
        counters.BstrPayloadBytes += (long)units * 2;
        bstr = allocated;
        return true;
    }

    /// <summary>
    /// Allocates a new BSTR of <paramref name="byteLength"/> raw bytes (including odd lengths) and fills it via
    /// <paramref name="fill"/>. Throws <see cref="AutomationServiceException"/> on OOM; frees the BSTR and returns
    /// false when <paramref name="fill"/> returns false. Increments <c>CostCounters</c> on success.
    /// </summary>
    public static bool TryFromBytes<TState>(int byteLength, TState state, TrySpanFill<byte, TState> fill, out nint bstr)
        where TState : allows ref struct
    {
        ArgumentOutOfRangeException.ThrowIfNegative(byteLength);
        byte one = 0;
        nint allocated = OleAut.SysAllocStringByteLen(byteLength == 0 ? &one : null, (uint)byteLength);
        if (allocated == 0)
        {
            throw new AutomationServiceException("SysAllocStringByteLen", OleAut.E_OUTOFMEMORY);
        }
        bool ok;
        try
        {
            ok = fill(new Span<byte>((void*)allocated, byteLength), state);
        }
        catch
        {
            OleAut.SysFreeString(allocated);
            throw;
        }
        if (!ok)
        {
            OleAut.SysFreeString(allocated);
            bstr = 0;
            return false;
        }
        Foundation.Diagnostics.CostCounters counters = Foundation.Diagnostics.CostCounters.Current;
        counters.BstrAllocations++;
        counters.BstrPayloadBytes += byteLength;
        bstr = allocated;
        return true;
    }

    /// <summary>
    /// A new BSTR holding exact raw <paramref name="payload"/> bytes (including odd byte lengths). The caller owns
    /// the result. An empty span gives an allocated empty BSTR, not a null one.
    /// </summary>
    public static nint FromBytes(ReadOnlySpan<byte> payload)
    {
        nint bstr;
        fixed (byte* p = payload)
        {
            byte one = 0;
            bstr = OleAut.SysAllocStringByteLen(payload.IsEmpty ? &one : p, (uint)payload.Length);
        }
        if (bstr == 0)
        {
            throw new AutomationServiceException("SysAllocStringByteLen", OleAut.E_OUTOFMEMORY);
        }
        Foundation.Diagnostics.CostCounters counters = Foundation.Diagnostics.CostCounters.Current;
        counters.BstrAllocations++;
        counters.BstrPayloadBytes += payload.Length;
        return bstr;
    }

    /// <summary>The UTF-16 units of a BSTR, borrowed for as long as the caller's string lives (empty for a null BSTR).</summary>
    public static ReadOnlySpan<char> Chars(nint bstr) => bstr == 0 ? default : new ReadOnlySpan<char>((void*)bstr, (int)OleAut.SysStringLen(bstr));

    /// <summary>The raw bytes of a BSTR (including odd byte lengths from StrConv(..., 128)), borrowed while the BSTR lives.</summary>
    public static ReadOnlySpan<byte> Bytes(nint bstr) => bstr == 0 ? default : new ReadOnlySpan<byte>((void*)bstr, (int)OleAut.SysStringByteLen(bstr));

    /// <summary>Frees a BSTR this caller owns (SysFreeString; a null BSTR is allowed).</summary>
    public static void Free(nint bstr) => OleAut.SysFreeString(bstr);
}
