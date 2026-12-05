namespace CalcDb.Perf;

/// <summary>A failed member call inside a measured body: the sample keeps it as its outcome.</summary>
internal sealed class MeasuredCallException(string member, int hr) : Exception($"{member} failed with {Native.Hr(hr)}")
{
    public int HResult2 { get; } = hr;
}

/// <summary>
/// The member calls a loop body makes, on one surface (II-15 §26). Implemented by structs so each body is compiled
/// once per surface with direct calls.
/// </summary>
internal unsafe interface ILane
{
    bool Eof();

    void MoveNext();

    nint Fields();

    nint Item(nint fields, Variant* index);

    void Value(nint field, Variant* result);

    /// <summary>Recordset.Seek with one key; the other twelve keys are omitted.</summary>
    void Seek(nint comparison, Variant* key);

    bool NoMatch();

    void GetRows(int numRows, Variant* result);

    void Requery();

    void Edit();

    void PutValue(nint field, Variant* value);

    void Update();
}

/// <summary>
/// The declared dual interfaces, called through their vtables as early-bound VBA and native clients call them. The
/// byte offsets are those of the captured DAO type library (Recordset 00000031: EOF 104, NoMatch 184, Fields 360,
/// MoveNext 472, Seek 488; Fields 00000053: Item 96; _Field 00000051: Value 136), the same declarations CalcDb.Com is
/// generated from. Each entry is read from the object's own vtable at the call.
/// </summary>
internal unsafe struct VtableLane(nint recordset) : ILane
{
    public static readonly Guid IidRecordset = new("00000031-0000-0010-8000-00AA006D2EA4");
    public static readonly Guid IidField = new("00000051-0000-0010-8000-00AA006D2EA4");
    public static readonly Guid IidFields = new("00000053-0000-0010-8000-00AA006D2EA4");

    private static nint Entry(nint obj, int byteOffset) => (*(nint**)obj)[byteOffset / 8];

    public bool Eof()
    {
        short eof;
        int hr = ((delegate* unmanaged<nint, short*, int>)Entry(recordset, 104))(recordset, &eof);
        return hr < 0 ? throw new MeasuredCallException("EOF", hr) : eof != 0;
    }

    public void MoveNext()
    {
        int hr = ((delegate* unmanaged<nint, int>)Entry(recordset, 472))(recordset);
        if (hr < 0)
        {
            throw new MeasuredCallException("MoveNext", hr);
        }
    }

    public nint Fields()
    {
        nint fields;
        int hr = ((delegate* unmanaged<nint, nint*, int>)Entry(recordset, 360))(recordset, &fields);
        return hr < 0 ? throw new MeasuredCallException("Fields", hr) : fields;
    }

    public nint Item(nint fields, Variant* index)
    {
        nint field;
        int hr = ((delegate* unmanaged<nint, Variant, nint*, int>)Entry(fields, 96))(fields, *index, &field);
        return hr < 0 ? throw new MeasuredCallException("Item", hr) : field;
    }

    public void Value(nint field, Variant* result)
    {
        int hr = ((delegate* unmanaged<nint, Variant*, int>)Entry(field, 136))(field, result);
        if (hr < 0)
        {
            throw new MeasuredCallException("Value", hr);
        }
    }

    public void Seek(nint comparison, Variant* key)
    {
        Variant m = Native.Missing;
        int hr = ((delegate* unmanaged<nint, nint, Variant, Variant, Variant, Variant, Variant, Variant, Variant, Variant, Variant, Variant, Variant, Variant, Variant, int>)Entry(recordset, 488))(
            recordset, comparison, *key, m, m, m, m, m, m, m, m, m, m, m, m);
        if (hr < 0)
        {
            throw new MeasuredCallException("Seek", hr);
        }
    }

    public bool NoMatch()
    {
        short noMatch;
        int hr = ((delegate* unmanaged<nint, short*, int>)Entry(recordset, 184))(recordset, &noMatch);
        return hr < 0 ? throw new MeasuredCallException("NoMatch", hr) : noMatch != 0;
    }

    public void GetRows(int numRows, Variant* result)
    {
        var count = new Variant { Vt = Native.VtI4, Int64 = numRows };
        int hr = ((delegate* unmanaged<nint, Variant, Variant*, int>)Entry(recordset, 576))(recordset, count, result);
        if (hr < 0)
        {
            throw new MeasuredCallException("GetRows", hr);
        }
    }

    public void Requery()
    {
        int hr = ((delegate* unmanaged<nint, Variant, int>)Entry(recordset, 512))(recordset, Native.Missing);
        if (hr < 0)
        {
            throw new MeasuredCallException("Requery", hr);
        }
    }

    public void Edit()
    {
        int hr = ((delegate* unmanaged<nint, int>)Entry(recordset, 416))(recordset);
        if (hr < 0)
        {
            throw new MeasuredCallException("Edit", hr);
        }
    }

    public void PutValue(nint field, Variant* value)
    {
        int hr = ((delegate* unmanaged<nint, Variant, int>)Entry(field, 144))(field, *value);
        if (hr < 0)
        {
            throw new MeasuredCallException("PutValue", hr);
        }
    }

    public void Update()
    {
        int hr = ((delegate* unmanaged<nint, int, short, int>)Entry(recordset, 712))(recordset, 1, 0);
        if (hr < 0)
        {
            throw new MeasuredCallException("Update", hr);
        }
    }
}

/// <summary>IDispatch::Invoke with the DISPIDs resolved once at setup (GetIDsOfNames is outside the loop).</summary>
internal unsafe struct DispatchLane : ILane
{
    private readonly nint _recordset;
    private readonly int _eof, _moveNext, _fields, _seek, _noMatch, _getRows, _requery, _edit, _update;

    public DispatchLane(nint recordset)
    {
        _recordset = recordset;
        Check(Native.GetId(recordset, "EOF", out _eof), "GetIDsOfNames EOF");
        Check(Native.GetId(recordset, "MoveNext", out _moveNext), "GetIDsOfNames MoveNext");
        Check(Native.GetId(recordset, "Fields", out _fields), "GetIDsOfNames Fields");
        Check(Native.GetId(recordset, "Seek", out _seek), "GetIDsOfNames Seek");
        Check(Native.GetId(recordset, "NoMatch", out _noMatch), "GetIDsOfNames NoMatch");
        Check(Native.GetId(recordset, "GetRows", out _getRows), "GetIDsOfNames GetRows");
        Check(Native.GetId(recordset, "Requery", out _requery), "GetIDsOfNames Requery");
        Check(Native.GetId(recordset, "Edit", out _edit), "GetIDsOfNames Edit");
        Check(Native.GetId(recordset, "Update", out _update), "GetIDsOfNames Update");
    }

    private static void Check(int hr, string what)
    {
        if (hr < 0)
        {
            throw new MeasuredCallException(what, hr);
        }
    }

    public bool Eof()
    {
        Variant r = default;
        Check(Native.Invoke(_recordset, _eof, Native.DispatchPropertyGet, [], &r), "EOF");
        return (short)r.Int64 != 0;
    }

    public void MoveNext()
    {
        Variant r = default;
        Check(Native.Invoke(_recordset, _moveNext, Native.DispatchMethod, [], &r), "MoveNext");
        _ = Native.VariantClear(&r);
    }

    public nint Fields()
    {
        Variant r = default;
        Check(Native.Invoke(_recordset, _fields, Native.DispatchPropertyGet, [], &r), "Fields");
        return r.Pointer;
    }

    public nint Item(nint fields, Variant* index)
    {
        Variant r = default;
        Check(Native.Invoke(fields, 0, Native.DispatchMethod | Native.DispatchPropertyGet, [*index], &r), "Item");
        return r.Pointer;
    }

    public void Value(nint field, Variant* result) => Check(Native.Invoke(field, 0, Native.DispatchPropertyGet, [], result), "Value");

    public void Seek(nint comparison, Variant* key)
    {
        Span<Variant> args = stackalloc Variant[2];
        args[0] = new Variant { Vt = Native.VtBstr, Pointer = comparison };
        args[1] = *key;
        Variant r = default;
        Check(Native.Invoke(_recordset, _seek, Native.DispatchMethod, args, &r), "Seek");
        _ = Native.VariantClear(&r);
    }

    public bool NoMatch()
    {
        Variant r = default;
        Check(Native.Invoke(_recordset, _noMatch, Native.DispatchPropertyGet, [], &r), "NoMatch");
        return (short)r.Int64 != 0;
    }

    public void GetRows(int numRows, Variant* result)
    {
        Variant count = new() { Vt = Native.VtI4, Int64 = numRows };
        Check(Native.Invoke(_recordset, _getRows, Native.DispatchMethod, [count], result), "GetRows");
    }

    public void Requery()
    {
        Variant r = default;
        Check(Native.Invoke(_recordset, _requery, Native.DispatchMethod, [], &r), "Requery");
        _ = Native.VariantClear(&r);
    }

    public void Edit()
    {
        Variant r = default;
        Check(Native.Invoke(_recordset, _edit, Native.DispatchMethod, [], &r), "Edit");
        _ = Native.VariantClear(&r);
    }

    public void PutValue(nint field, Variant* value)
    {
        Variant r = default;
        Check(Native.Invoke(field, 0, Native.DispatchPropertyPut, [*value], &r), "PutValue");
        _ = Native.VariantClear(&r);
    }

    public void Update()
    {
        Variant r = default;
        Check(Native.Invoke(_recordset, _update, Native.DispatchMethod, [], &r), "Update");
        _ = Native.VariantClear(&r);
    }
}

/// <summary>What one timed pass consumed: rows, sink, text units and the client's own exact call counts.</summary>
internal readonly record struct PassResult(long Rows, long Sink, long TextUnits, long Entries, long Releases);

/// <summary>
/// The loop bodies of II-15 §26, from one template: only the value statement differs. The reused slot <c>v</c> is
/// cleared before each get, as an assignment to a Variant variable releases its old value. The consumer is fixed per case.
/// </summary>
internal static unsafe class Bodies
{
    public static PassResult Run<TLane>(ref TLane lane, PerformanceCase c, nint cachedField, nint cachedFields, Variant* index)
        where TLane : struct, ILane
    {
        return c.Body switch
        {
            "seek" => RunSeek(ref lane, c, cachedField),
            "getrows" => RunGetRows(ref lane, c),
            "invalidation-requery" => RunInvalidationRequery(ref lane, c, cachedField),
            "edit-loop" => RunEditLoop(ref lane, c, cachedField),
            _ => RunScan(ref lane, c, cachedField, cachedFields, index),
        };
    }

    private static PassResult RunScan<TLane>(ref TLane lane, PerformanceCase c, nint cachedField, nint cachedFields, Variant* index)
        where TLane : struct, ILane
    {
        Variant v = default;
        long rows = 0, sink = 0, units = 0, entries = 0, releases = 0;
        bool clng = c.Consumer == "xor-clng";
        try
        {
            while (true)
            {
                entries++;
                if (lane.Eof() || rows >= c.MaxRows)
                {
                    break;
                }
                switch (c.Body)
                {
                    case "cached-field":
                        _ = Native.VariantClear(&v);
                        lane.Value(cachedField, &v);
                        entries++;
                        Consume(&v, clng, ref sink, ref units);
                        break;
                    case "repeated":
                        for (int k = 0; k < c.Repeat; k++)
                        {
                            _ = Native.VariantClear(&v);
                            lane.Value(cachedField, &v);
                            entries++;
                            Consume(&v, clng, ref sink, ref units);
                        }
                        break;
                    case "cached-fields":
                    {
                        nint field = lane.Item(cachedFields, index);
                        _ = Native.VariantClear(&v);
                        lane.Value(field, &v);
                        entries += 2;
                        _ = Native.Release(field);
                        releases++;
                        Consume(&v, clng, ref sink, ref units);
                        break;
                    }
                    default: // named, ordinal: rs.Fields(index).Value
                    {
                        nint fields = lane.Fields();
                        nint field = lane.Item(fields, index);
                        _ = Native.VariantClear(&v);
                        lane.Value(field, &v);
                        entries += 3;
                        _ = Native.Release(field);
                        _ = Native.Release(fields);
                        releases += 2;
                        Consume(&v, clng, ref sink, ref units);
                        break;
                    }
                }
                rows++;
                lane.MoveNext();
                entries++;
            }
        }
        finally
        {
            _ = Native.VariantClear(&v);
        }
        return new PassResult(rows, sink, units, entries, releases);
    }

    /// <summary>The stride of the seek body's key order: odd, so 1 + (k * stride mod n) visits every key 1..n once.</summary>
    public const int SeekStride = 997;

    /// <summary>
    /// The seek body (II-15 §26, resident root and leaf): for k below MaxRows, Seek "=" on the Long key
    /// 1 + (k * 997 mod MaxRows), check NoMatch, read the held Field. Every key must be found: a miss is a failed sample.
    /// The comparison BSTR is made once per pass.
    /// </summary>
    private static PassResult RunSeek<TLane>(ref TLane lane, PerformanceCase c, nint cachedField)
        where TLane : struct, ILane
    {
        Variant v = default;
        Variant key = new() { Vt = Native.VtI4 };
        long rows = 0, sink = 0, units = 0, entries = 0;
        bool clng = c.Consumer == "xor-clng";
        nint equal = Native.SysAllocString("=");
        try
        {
            for (long k = 0; k < c.MaxRows; k++)
            {
                key.Int64 = 1 + (k * SeekStride % c.MaxRows);
                lane.Seek(equal, &key);
                if (lane.NoMatch())
                {
                    throw new MeasuredCallException($"Seek = {key.Int64} found no row", unchecked((int)0x80004005));
                }
                _ = Native.VariantClear(&v);
                lane.Value(cachedField, &v);
                entries += 3;
                Consume(&v, clng, ref sink, ref units);
                rows++;
            }
        }
        finally
        {
            _ = Native.VariantClear(&v);
            Native.SysFreeString(equal);
        }
        return new PassResult(rows, sink, units, entries, 0);
    }

    /// <summary>
    /// Bulk GetRows workload (T-OBJ-75, T-INT-63): checks EOF, fetches up to <see cref="PerformanceCase.BatchSize"/>
    /// rows per call into a column-major 2D SAFEARRAY, consumes the target field column, and frees each SAFEARRAY.
    /// </summary>
    private static PassResult RunGetRows<TLane>(ref TLane lane, PerformanceCase c)
        where TLane : struct, ILane
    {
        Variant batch = default;
        long rows = 0, sink = 0, units = 0, entries = 0;
        bool clng = c.Consumer == "xor-clng";
        try
        {
            while (true)
            {
                entries++;
                if (lane.Eof() || rows >= c.MaxRows)
                {
                    break;
                }
                int want = (int)Math.Min(c.BatchSize, c.MaxRows - rows);
                _ = Native.VariantClear(&batch);
                lane.GetRows(want, &batch);
                entries++;
                if ((batch.Vt & Native.VtArray) == 0 || batch.Pointer == 0)
                {
                    break;
                }
                nint psa = batch.Pointer;
                if (Native.SafeArrayGetDim(psa) != 2)
                {
                    throw new MeasuredCallException("GetRows SAFEARRAY rank != 2", unchecked((int)0x80004005));
                }
                CheckSa(Native.SafeArrayGetLBound(psa, 1, out int colL), "SafeArrayGetLBound(dim 1)");
                CheckSa(Native.SafeArrayGetUBound(psa, 1, out int colU), "SafeArrayGetUBound(dim 1)");
                CheckSa(Native.SafeArrayGetLBound(psa, 2, out int rowL), "SafeArrayGetLBound(dim 2)");
                CheckSa(Native.SafeArrayGetUBound(psa, 2, out int rowU), "SafeArrayGetUBound(dim 2)");
                int numCols = colU - colL + 1;
                int numRows = rowU - rowL + 1;
                if (numRows <= 0 || numCols <= 0 || c.FieldOrdinal < 0 || c.FieldOrdinal >= numCols)
                {
                    break;
                }
                int hrAccess = Native.SafeArrayAccessData(psa, out nint pvData);
                if (hrAccess < 0)
                {
                    throw new MeasuredCallException("SafeArrayAccessData", hrAccess);
                }
                try
                {
                    Variant* cells = (Variant*)pvData;
                    for (int r = 0; r < numRows && rows < c.MaxRows; r++)
                    {
                        Consume(&cells[(r * numCols) + c.FieldOrdinal], clng, ref sink, ref units);
                        rows++;
                    }
                }
                finally
                {
                    _ = Native.SafeArrayUnaccessData(psa);
                }
            }
        }
        finally
        {
            _ = Native.VariantClear(&batch);
        }
        return new PassResult(rows, sink, units, entries, 0);
    }

    private static void CheckSa(int hr, string what)
    {
        if (hr < 0)
        {
            throw new MeasuredCallException(what, hr);
        }
    }

    /// <summary>
    /// Invalidation / Requery loop (T-OBJ-75, T-INT-63): calls Requery, verifies not EOF, and reads retained Field.
    /// Like <see cref="RunSeek"/>, hitting EOF before <see cref="PerformanceCase.MaxRows"/> fails the sample so
    /// <see cref="PassResult.Entries"/> always matches <c>3n</c>.
    /// </summary>
    private static PassResult RunInvalidationRequery<TLane>(ref TLane lane, PerformanceCase c, nint cachedField)
        where TLane : struct, ILane
    {
        Variant v = default;
        long rows = 0, sink = 0, units = 0, entries = 0;
        bool clng = c.Consumer == "xor-clng";
        try
        {
            for (long k = 0; k < c.MaxRows; k++)
            {
                lane.Requery();
                entries++;
                bool eof = lane.Eof();
                entries++;
                if (eof)
                {
                    throw new MeasuredCallException($"Requery hit EOF at iteration {k} before MaxRows {c.MaxRows}", unchecked((int)0x80004005));
                }
                _ = Native.VariantClear(&v);
                lane.Value(cachedField, &v);
                entries++;
                Consume(&v, clng, ref sink, ref units);
                rows++;
            }
        }
        finally
        {
            _ = Native.VariantClear(&v);
        }
        return new PassResult(rows, sink, units, entries, 0);
    }

    /// <summary>
    /// Row-by-row Edit / PutValue / Update loop (T-OBJ-75): EOF, Edit, assign Field.Value, Update, MoveNext per row.
    /// </summary>
    private static PassResult RunEditLoop<TLane>(ref TLane lane, PerformanceCase c, nint cachedField)
        where TLane : struct, ILane
    {
        Variant v = default;
        long rows = 0, sink = 0, units = 0, entries = 0;
        bool clng = c.Consumer == "xor-clng";
        try
        {
            while (true)
            {
                entries++;
                if (lane.Eof() || rows >= c.MaxRows)
                {
                    break;
                }
                lane.Edit();
                entries++;
                _ = Native.VariantClear(&v);
                v = clng
                    ? new Variant { Vt = Native.VtI4, Int64 = (int)((rows & 0x7FFF) + 1) }
                    : new Variant { Vt = Native.VtBstr, Pointer = Native.SysAllocString($"edit-{(rows & 0xFF):D3}") };
                lane.PutValue(cachedField, &v);
                entries++;
                Consume(&v, clng, ref sink, ref units);
                lane.Update();
                entries++;
                rows++;
                lane.MoveNext();
                entries++;
            }
        }
        finally
        {
            _ = Native.VariantClear(&v);
        }
        return new PassResult(rows, sink, units, entries, 0);
    }

    private static void Consume(Variant* v, bool clng, ref long sink, ref long units)
    {
        if (clng)
        {
            Variant i4 = default;
            int hr = Native.VariantChangeType(&i4, v, 0, Native.VtI4);
            if (hr < 0)
            {
                throw new MeasuredCallException("CLng", hr);
            }
            sink ^= (int)i4.Int64;
            return;
        }
        if (v->Vt != Native.VtBstr)
        {
            throw new MeasuredCallException($"xor-length of VARTYPE {v->Vt}", unchecked((int)0x80020005));
        }
        uint length = Native.SysStringLen(v->Pointer);
        sink ^= length;
        units += length;
    }
}
