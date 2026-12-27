using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using CalcDb.Evidence;

namespace CalcDb.Oracle.Worker;

/// <summary>
/// The worker operations beyond plain IDispatch calls: IEnumVARIANT enumeration, by-reference arguments, raw activation
/// and type-library creation, a recording event sink, and suspending another participant. Each records every COM call
/// it makes, in order, with its HRESULT; none dismisses, retries or interprets an outcome.
/// </summary>
internal sealed unsafe partial class Run
{
    private string _currentPath = "";
    private readonly Dictionary<string, List<nint>> _suspended = new(StringComparer.Ordinal);
    private readonly List<NativeObjects.Outer> _outers = [];

    /// <summary>A by-reference argument's referenced storage: a VARIANT (untyped) or a 16-byte payload (typed).</summary>
    internal readonly record struct ByRefSlot(int Index, nint Buffer, bool Typed, ushort InnerVt);

    internal Variant MakeByRef(ByRefArg b, int index, List<ByRefSlot> byRefs)
    {
        Variant inner = BuildOne(b.Inner, index, byRefs);
        nint buffer = 0;
        bool addRefd = false;
        try
        {
            if (!b.Typed)
            {
                buffer = (nint)NativeMemory.AllocZeroed((nuint)sizeof(Variant));
                if ((inner.Vt == 9 || inner.Vt == 13) && inner.Ptr != 0)
                {
                    // An [in, out] ByRefSlot owns its COM reference (released on cleanup/writeback); AddRef so it
                    // never steals the sole reference count owned by _scope.Bound.
                    _ = Native.AddRef(inner.Ptr);
                    addRefd = true;
                }
                *(Variant*)buffer = inner;
                byRefs.Add(new ByRefSlot(index, buffer, false, inner.Vt));
                return new Variant { Vt = 0x4000 | 12, Ptr = buffer };
            }
            buffer = (nint)NativeMemory.AllocZeroed(16);
            if ((inner.Vt == 9 || inner.Vt == 13) && inner.Ptr != 0)
            {
                _ = Native.AddRef(inner.Ptr);
                addRefd = true;
            }
            if (inner.Vt == 14)
            {
                Buffer.MemoryCopy(&inner, (void*)buffer, 16, 16);
            }
            else
            {
                *(long*)buffer = inner.I8;
            }
            byRefs.Add(new ByRefSlot(index, buffer, true, inner.Vt));
            return new Variant { Vt = (ushort)(0x4000 | inner.Vt), Ptr = buffer };
        }
        catch
        {
            if (buffer != 0)
            {
                NativeMemory.Free((void*)buffer);
            }
            if (addRefd)
            {
                _ = _dispatch.ReleaseOwned(inner.Ptr);
            }
            else
            {
                FreeOwnedInlineVariant(inner);
            }
            throw;
        }
    }

    private CapturedValue CaptureByRefSlot(ByRefSlot slot)
    {
        if (!slot.Typed)
        {
            return _dispatch.CaptureValue((Variant*)slot.Buffer);
        }
        var v = new Variant { Vt = (ushort)(0x4000 | slot.InnerVt), Ptr = slot.Buffer };
        return _dispatch.CaptureMaybeByRef(&v, out _);
    }

    /// <summary>Frees what the referenced storage holds after the call, including BSTR, SAFEARRAY, or COM object writebacks.</summary>
    internal void FreeByRefs(List<ByRefSlot> byRefs)
    {
        for (int i = byRefs.Count - 1; i >= 0; i--)
        {
            ByRefSlot slot = byRefs[i];
            try
            {
                if (!slot.Typed)
                {
                    Variant* v = (Variant*)slot.Buffer;
                    if ((v->Vt == 9 || v->Vt == 13) && v->Ptr != 0)
                    {
                        _ = _dispatch.ReleaseOwned(v->Ptr);
                        v->Vt = 0;
                        v->Ptr = 0;
                    }
                    else
                    {
                        _ = Native.VariantClear(v);
                    }
                }
                else if (slot.InnerVt == 8)
                {
                    nint bstr = *(nint*)slot.Buffer;
                    if (bstr != 0)
                    {
                        Native.SysFreeString(bstr);
                    }
                }
                else if ((slot.InnerVt & 0x2000) != 0)
                {
                    nint psa = *(nint*)slot.Buffer;
                    if (psa != 0)
                    {
                        _ = Native.SafeArrayDestroy(psa);
                    }
                }
                else if (slot.InnerVt is 9 or 13)
                {
                    nint ptr = *(nint*)slot.Buffer;
                    if (ptr != 0)
                    {
                        _ = _dispatch.ReleaseOwned(ptr);
                    }
                }
            }
            finally
            {
                NativeMemory.Free((void*)slot.Buffer);
            }
        }
        byRefs.Clear();
    }

    // IEnumVARIANT vtable slots: Next 3, Skip 4, Reset 5, Clone 6.
    private static int EnumNext(nint e, uint count, Variant* items, uint* fetched) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, Variant*, uint*, int>)(*(nint**)e)[3])(e, count, items, fetched);

    private static int EnumSkip(nint e, uint count) => ((delegate* unmanaged[Stdcall]<nint, uint, int>)(*(nint**)e)[4])(e, count);

    private static int EnumReset(nint e) => ((delegate* unmanaged[Stdcall]<nint, int>)(*(nint**)e)[5])(e);

    private static int EnumClone(nint e, nint* clone) => ((delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)e)[6])(e, clone);

    private void DoEnumerate(Enumerate en, string path)
    {
        if (!_scope.Bound.TryGetValue(en.Target, out nint dispatch))
        {
            RecordEvent(seq => new SkippedEvent { Seq = seq, ProgramPath = path, Reason = $"Target '{en.Target}' is not bound." });
            return;
        }
        Trace(path, $"{en.Target}._NewEnum");
        // DISPID_NEWENUM with DISPATCH_METHOD | DISPATCH_PROPERTYGET, as Automation clients call it.
        Dispatch.Outcome outcome = _dispatch.Invoke(dispatch, -4, 3, [], _question.ObservationRecipe);
        nint enumerator = 0;
        string? qiHr = null;
        if (outcome.Hr >= 0 && outcome.ResultObject != 0)
        {
            qiHr = Native.Hr(Native.QueryInterface(outcome.ResultObject, Native.IidIEnumVARIANT, out enumerator));
            _dispatch.ReleaseOwned(outcome.ResultObject);
        }
        else
        {
            _anyFailure = true;
        }
        RecordEvent(seq => new EnumEvent { Seq = seq, ProgramPath = path, Target = en.Target, NewEnumHresult = Native.Hr(outcome.Hr), NewEnumResult = outcome.Result, EnumVariantHresult = qiHr, Steps = [] });
        if (enumerator == 0)
        {
            return;
        }
        bool ended = false;
        for (int i = 0; i < en.MaxItems; i++)
        {
            string itemPath = $"{path}[{i.ToString(CultureInfo.InvariantCulture)}].";
            Variant v = default;
            uint fetched = 0;
            Trace(itemPath + "next", "IEnumVARIANT.Next");
            int hr = EnumNext(enumerator, 1, &v, &fetched);
            uint fetchedCount = fetched;
            CapturedValue? item = fetchedCount > 0 ? _dispatch.CaptureValue(&v) : null;
            RecordEvent(seq => new EnumEvent { Seq = seq, ProgramPath = itemPath + "next", Target = en.Target, NewEnumHresult = Native.Hr(outcome.Hr), Steps = [new EnumStep("Next", Native.Hr(hr)) { Fetched = fetchedCount, Item = item }] });
            if (hr != 0 || fetchedCount == 0)
            {
                _ = Native.VariantClear(&v);
                ended = true;
                break;
            }
            if ((v.Vt == 9 || v.Vt == 13) && v.Ptr != 0)
            {
                Bind(en.Bind, v.Ptr); // ownership of the item's reference moves to the binding
            }
            else
            {
                _ = Native.VariantClear(&v);
            }
            RunProgram(en.Body, itemPath);
            if (_scope.Bound.ContainsKey(en.Bind))
            {
                DoRelease(en.Bind, itemPath + "release", isImplicit: true);
            }
        }
        var probe = new List<EnumStep>();
        if (!ended)
        {
            probe.Add(new EnumStep("Next (after the declared maximum)", "not called"));
        }
        else
        {
            Variant past = default;
            uint pastFetched = 0;
            int pastHr = EnumNext(enumerator, 1, &past, &pastFetched);
            probe.Add(new EnumStep("Next past the end", Native.Hr(pastHr)) { Fetched = pastFetched, Item = pastFetched > 0 ? _dispatch.CaptureValue(&past) : null });
            _ = Native.VariantClear(&past);
        }
        probe.Add(new EnumStep("Reset", Native.Hr(EnumReset(enumerator))));
        Variant again = default;
        uint againFetched = 0;
        int againHr = EnumNext(enumerator, 1, &again, &againFetched);
        probe.Add(new EnumStep("Next after Reset", Native.Hr(againHr)) { Fetched = againFetched, Item = againFetched > 0 ? _dispatch.CaptureValue(&again) : null });
        _ = Native.VariantClear(&again);
        probe.Add(new EnumStep("Skip(1)", Native.Hr(EnumSkip(enumerator, 1))));
        nint clone = 0;
        int cloneHr = EnumClone(enumerator, &clone);
        probe.Add(new EnumStep("Clone", Native.Hr(cloneHr)));
        if (cloneHr >= 0 && clone != 0)
        {
            Native.Release(clone);
        }
        Native.Release(enumerator);
        RecordEvent(seq => new EnumEvent { Seq = seq, ProgramPath = path + ".probe", Target = en.Target, NewEnumHresult = Native.Hr(outcome.Hr), Steps = probe });
    }

    // IClassFactory: CreateInstance 3, LockServer 4.
    private static int FactoryCreate(nint f, nint outer, Guid* iid, nint* ppv) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)(*(nint**)f)[3])(f, outer, iid, ppv);

    private static int FactoryLock(nint f, int lockIt) => ((delegate* unmanaged[Stdcall]<nint, int, int>)(*(nint**)f)[4])(f, lockIt);

    private void DoActivate(Activate a, string path)
    {
        var steps = new List<string>();
        Guid clsid;
        if (a.Class.StartsWith('{'))
        {
            clsid = Guid.Parse(a.Class);
        }
        else
        {
            int hr = Native.CLSIDFromProgID(a.Class, out clsid);
            steps.Add("CLSIDFromProgID " + Native.Hr(hr));
            if (hr < 0)
            {
                _anyFailure = true;
                RecordEvent(seq => new ActivationEvent { Seq = seq, ProgramPath = path, Route = a.Route, Class = a.Class, ClsCtx = a.ClsCtx, Iid = a.Iid, Aggregate = a.Aggregate, Steps = steps });
                return;
            }
        }
        Guid iid = Guid.Parse(a.Iid);
        NativeObjects.Outer? outer = null;
        if (a.Aggregate)
        {
            outer = new NativeObjects.Outer();
            _outers.Add(outer);
        }
        nint obj = 0;
        Trace(path, $"activate {a.Route} {a.Class}");
        if (a.Route == "cocreate")
        {
            int hr = Native.CoCreateInstance(clsid, outer?.Pointer ?? 0, a.ClsCtx, iid, out obj);
            steps.Add("CoCreateInstance " + Native.Hr(hr));
        }
        else
        {
            int hr = Native.CoGetClassObject(clsid, a.ClsCtx, 0, Native.IidIClassFactory, out nint factory);
            steps.Add("CoGetClassObject(IClassFactory) " + Native.Hr(hr));
            if (hr >= 0 && factory != 0)
            {
                steps.Add("LockServer(TRUE) " + Native.Hr(FactoryLock(factory, 1)));
                nint created = 0;
                steps.Add("CreateInstance " + Native.Hr(FactoryCreate(factory, outer?.Pointer ?? 0, &iid, &created)));
                obj = created;
                steps.Add("LockServer(FALSE) " + Native.Hr(FactoryLock(factory, 0)));
                Native.Release(factory);
            }
        }
        CapturedValue? captured = null;
        string? bound = null;
        if (obj != 0)
        {
            // Bind only a non-aggregated object that answers IDispatch; an aggregated inner object is released here,
            // because its delegating interfaces call back into the worker's outer.
            int qi = Native.QueryInterface(obj, Native.IidIDispatch, out nint disp);
            steps.Add("QueryInterface(IDispatch) " + Native.Hr(qi));
            if (qi >= 0 && disp != 0 && !a.Aggregate)
            {
                Bind(a.Bind, disp);
                bound = a.Bind;
                var v = new Variant { Vt = 9, Ptr = disp };
                captured = _dispatch.CaptureValue(&v) with { Object = a.Bind };
            }
            else if (qi >= 0 && disp != 0)
            {
                Native.Release(disp);
            }
            steps.Add("Release " + Native.Release(obj).ToString(CultureInfo.InvariantCulture));
        }
        else
        {
            _anyFailure = true;
        }
        RecordEvent(seq => new ActivationEvent
        {
            Seq = seq,
            ProgramPath = path,
            Route = a.Route,
            Class = a.Class,
            Clsid = clsid.ToString("B").ToUpperInvariant(),
            ClsCtx = a.ClsCtx,
            Iid = a.Iid,
            Aggregate = a.Aggregate,
            Steps = steps,
            OuterQueries = outer?.Queries.ToList(),
            Object = captured,
            Bind = bound,
        });
    }

    private void DoTypeCreate(TypeCreate t, string path)
    {
        var steps = new List<string>();
        if (!_scope.Bound.TryGetValue(t.Target, out nint dispatch))
        {
            RecordEvent(seq => new SkippedEvent { Seq = seq, ProgramPath = path, Reason = $"Target '{t.Target}' is not bound." });
            return;
        }
        nint typeInfo = 0, typeLib = 0, coclass = 0, obj = 0;
        CapturedValue? captured = null;
        string? bound = null;
        Trace(path, $"typeCreate {t.Clsid}");
        // IDispatch::GetTypeInfo (slot 4), ITypeInfo::GetContainingTypeLib (18), ITypeLib::GetTypeInfoOfGuid (6),
        // ITypeInfo::CreateInstance (16).
        int hr = ((delegate* unmanaged[Stdcall]<nint, uint, int, nint*, int>)(*(nint**)dispatch)[4])(dispatch, 0, _question.InvokeLcid, &typeInfo);
        steps.Add("IDispatch.GetTypeInfo " + Native.Hr(hr));
        if (hr >= 0 && typeInfo != 0)
        {
            uint index = 0;
            hr = ((delegate* unmanaged[Stdcall]<nint, nint*, uint*, int>)(*(nint**)typeInfo)[18])(typeInfo, &typeLib, &index);
            steps.Add("ITypeInfo.GetContainingTypeLib " + Native.Hr(hr));
        }
        if (hr >= 0 && typeLib != 0)
        {
            Guid clsid = Guid.Parse(t.Clsid);
            hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(nint**)typeLib)[6])(typeLib, &clsid, &coclass);
            steps.Add("ITypeLib.GetTypeInfoOfGuid " + Native.Hr(hr));
        }
        if (hr >= 0 && coclass != 0)
        {
            Guid iid = Guid.Parse(t.Iid);
            hr = ((delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)(*(nint**)coclass)[16])(coclass, 0, &iid, &obj);
            steps.Add("ITypeInfo.CreateInstance " + Native.Hr(hr));
        }
        if (obj != 0)
        {
            int qi = Native.QueryInterface(obj, Native.IidIDispatch, out nint disp);
            steps.Add("QueryInterface(IDispatch) " + Native.Hr(qi));
            if (qi >= 0 && disp != 0)
            {
                Bind(t.Bind, disp);
                bound = t.Bind;
                var v = new Variant { Vt = 9, Ptr = disp };
                captured = _dispatch.CaptureValue(&v) with { Object = t.Bind };
            }
            Native.Release(obj);
        }
        else
        {
            _anyFailure = true;
        }
        foreach (nint p in new[] { coclass, typeLib, typeInfo })
        {
            if (p != 0)
            {
                Native.Release(p);
            }
        }
        RecordEvent(seq => new ActivationEvent { Seq = seq, ProgramPath = path, Route = "typecreate", Class = t.Clsid, Clsid = t.Clsid, Iid = t.Iid, Steps = steps, Object = captured, Bind = bound });
    }

    /// <summary>
    /// Hosts a recording <see cref="NativeObjects.Sink"/> on a dedicated pumping STA thread and marshals it into the
    /// caller's apartment via <c>CoMarshalInterThreadInterfaceInStream</c> so cross-apartment COM callbacks (for
    /// example <c>ADO-ASYNC</c> events) are delivered through COM proxy/stub marshaling onto the pumping STA.
    /// </summary>
    internal sealed class CrossStaSinkHost : IDisposable
    {
        private readonly ManualResetEvent _stopEvent = new(initialState: false);
        private readonly ManualResetEventSlim _ready = new(initialState: false);
        private readonly Thread _thread;
        private int _coInitHr;
        private int _marshalHr;
        private nint _stream;
        private NativeObjects.Sink? _sink;
        private int _stopped;

        public CrossStaSinkHost(Guid eventIid, Action<int, ushort, nint> onInvoke, Action<int, Exception> onError)
        {
            _thread = new Thread(() => RunLoop(eventIid, onInvoke, onError))
            {
                IsBackground = true,
                Name = "CalcDb.Oracle.CrossStaSink",
            };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            _ready.Wait();
        }

        public int CoInitHr => _coInitHr;

        public int MarshalHr => _marshalHr;

        public nint Stream => _stream;

        public NativeObjects.Sink? Sink => _sink;

        private unsafe void RunLoop(Guid eventIid, Action<int, ushort, nint> onInvoke, Action<int, Exception> onError)
        {
            _coInitHr = Native.CoInitializeEx(0, Native.CoInitApartmentThreaded);
            if (_coInitHr < 0)
            {
                _ready.Set();
                return;
            }
            try
            {
                var sink = new NativeObjects.Sink(eventIid, onInvoke, onError);
                _sink = sink;
                _marshalHr = Native.CoMarshalInterThreadInterfaceInStream(in eventIid, sink.Pointer, out nint stream);
                _stream = stream;
                _ready.Set();
                if (_marshalHr < 0)
                {
                    return;
                }

                bool addedRef = false;
                var safeHandle = _stopEvent.SafeWaitHandle;
                try
                {
                    safeHandle.DangerousAddRef(ref addedRef);
                    nint stopHandle = safeHandle.DangerousGetHandle();
                    while (true)
                    {
                        if (Sync.PumpPendingMessages())
                        {
                            break;
                        }
                        if (_stopEvent.WaitOne(0))
                        {
                            break;
                        }
                        uint wait = Native.MsgWaitForMultipleObjectsEx(1, &stopHandle, 50, Native.QsAllInput, Native.MwmoAlertable | Native.MwmoInputAvailable);
                        if (wait == 0)
                        {
                            break;
                        }
                    }
                    _ = Sync.PumpPendingMessages();
                }
                finally
                {
                    if (addedRef)
                    {
                        safeHandle.DangerousRelease();
                    }
                }
            }
            finally
            {
                Native.CoUninitialize();
            }
        }

        public void Dispose() => Stop();

        public void Stop()
        {
            if (Interlocked.Exchange(ref _stopped, 1) != 0)
            {
                return;
            }
            _stopEvent.Set();
            _ = _thread.Join(TimeSpan.FromSeconds(5));
            _ready.Dispose();
            _stopEvent.Dispose();
        }
    }

    private void DoAdvise(Advise a, string path)
    {
        var steps = new List<string>();
        if (!_scope.Bound.TryGetValue(a.Target, out nint obj))
        {
            RecordEvent(seq => new SkippedEvent { Seq = seq, ProgramPath = path, Reason = $"Target '{a.Target}' is not bound." });
            return;
        }
        Guid eventIid = Guid.Parse(a.EventIid);
        int hr = Native.QueryInterface(obj, Native.IidIConnectionPointContainer, out nint container);
        steps.Add("QueryInterface(IConnectionPointContainer) " + Native.Hr(hr));
        nint point = 0;
        uint cookie = 0;
        if (hr >= 0 && container != 0)
        {
            // IConnectionPointContainer::FindConnectionPoint (slot 4); IConnectionPoint::Advise (5).
            hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(nint**)container)[4])(container, &eventIid, &point);
            steps.Add("FindConnectionPoint " + Native.Hr(hr));
            Native.Release(container);
        }
        if (hr >= 0 && point != 0)
        {
            NativeObjects.Sink? sink = null;
            CrossStaSinkHost? host = null;
            nint advisePtr = 0;
            bool releaseAdvisePtr = false;

            if (a.CrossApartmentPumpedSta)
            {
                host = new CrossStaSinkHost(
                    eventIid,
                    (dispId, flags, parameters) => RecordSinkCall(a.Name, dispId, flags, (DispParams*)parameters),
                    (dispId, ex) => RecordCaptureError($"Sink '{a.Name}' recording failed for dispId {dispId}: {ex}"));
                steps.Add("CrossStaCoInitializeEx " + Native.Hr(host.CoInitHr));
                if (host.CoInitHr < 0)
                {
                    hr = host.CoInitHr;
                }
                else
                {
                    sink = host.Sink;
                    steps.Add("CoMarshalInterThreadInterfaceInStream " + Native.Hr(host.MarshalHr));
                    if (host.MarshalHr < 0)
                    {
                        hr = host.MarshalHr;
                    }
                    else
                    {
                        hr = Native.CoGetInterfaceAndReleaseStream(host.Stream, in eventIid, out nint proxy);
                        steps.Add("CoGetInterfaceAndReleaseStream " + Native.Hr(hr));
                        if (hr >= 0 && proxy != 0)
                        {
                            advisePtr = proxy;
                            releaseAdvisePtr = true;
                        }
                    }
                }
            }
            else
            {
                sink = new NativeObjects.Sink(
                    eventIid,
                    (dispId, flags, parameters) => RecordSinkCall(a.Name, dispId, flags, (DispParams*)parameters),
                    (dispId, ex) => RecordCaptureError($"Sink '{a.Name}' recording failed for dispId {dispId}: {ex}"));
                advisePtr = sink.Pointer;
            }

            if (hr >= 0 && advisePtr != 0 && sink is not null)
            {
                hr = ((delegate* unmanaged[Stdcall]<nint, nint, uint*, int>)(*(nint**)point)[5])(point, advisePtr, &cookie);
                steps.Add("Advise " + Native.Hr(hr));
                if (releaseAdvisePtr)
                {
                    Native.Release(advisePtr);
                }
                if (hr >= 0)
                {
                    bool hadExisting = _scope.Connections.Remove(a.Name, out var existing);
                    _scope.Connections[a.Name] = (point, cookie, sink, host);
                    if (hadExisting)
                    {
                        CleanupConnection(existing);
                    }
                }
                else
                {
                    sink.Detach();
                    host?.Stop();
                    Native.Release(point);
                }
            }
            else
            {
                if (releaseAdvisePtr && advisePtr != 0)
                {
                    Native.Release(advisePtr);
                }
                sink?.Detach();
                host?.Stop();
                Native.Release(point);
            }
        }
        if (hr < 0)
        {
            _anyFailure = true;
        }
        uint? recordedCookie = hr >= 0 ? cookie : null;
        RecordEvent(seq => new ConnectionEvent { Seq = seq, ProgramPath = path, Op = "advise", Name = a.Name, Target = a.Target, EventIid = a.EventIid, Steps = steps, Cookie = recordedCookie });
    }

    internal void RecordSinkCall(string name, int dispId, ushort flags, nint parameters) =>
        RecordSinkCall(name, dispId, flags, (DispParams*)parameters);

    internal void RecordSinkCall(string name, int dispId, ushort flags, DispParams* parameters)
    {
        var args = new List<CapturedValue>();
        var byRef = new List<bool>();
        if (parameters != null && parameters->Args != null)
        {
            for (int i = (int)parameters->ArgCount - 1; i >= 0; i--)
            {
                args.Add(_dispatch.CaptureMaybeByRef(parameters->Args + i, out bool isByRef));
                byRef.Add(isByRef);
            }
        }
        string programPath = Volatile.Read(ref _currentPath);
        int threadId = (int)Native.GetCurrentThreadId();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        RecordEvent(seq => new SinkCallEvent
        {
            Seq = seq,
            ProgramPath = programPath,
            Connection = name,
            DispId = dispId,
            Flags = flags,
            Args = args,
            ByRef = byRef,
            ThreadId = threadId,
            AtUtc = now,
        });
    }

    private void DoUnadvise(Unadvise u, string path)
    {
        if (!_scope.Connections.Remove(u.Name, out var c))
        {
            RecordEvent(seq => new SkippedEvent { Seq = seq, ProgramPath = path, Reason = $"No connection named '{u.Name}'." });
            return;
        }
        int hr;
        try
        {
            hr = ((delegate* unmanaged[Stdcall]<nint, uint, int>)(*(nint**)c.Point)[6])(c.Point, c.Cookie);
        }
        finally
        {
            Native.Release(c.Point);
            c.Host?.Stop();
            c.Sink.Detach();
        }
        RecordEvent(seq => new ConnectionEvent { Seq = seq, ProgramPath = path, Op = "unadvise", Name = u.Name, Steps = ["Unadvise " + Native.Hr(hr)], Cookie = c.Cookie, CallsRecorded = c.Sink.Calls });
    }

    private static void CleanupConnection((nint Point, uint Cookie, NativeObjects.Sink Sink, CrossStaSinkHost? Host) c)
    {
        try
        {
            _ = ((delegate* unmanaged[Stdcall]<nint, uint, int>)(*(nint**)c.Point)[6])(c.Point, c.Cookie);
        }
        finally
        {
            Native.Release(c.Point);
            c.Host?.Stop();
            c.Sink.Detach();
        }
    }

    private void UnadviseAll()
    {
        Exception? firstError = null;
        foreach (string name in _scope.Connections.Keys.ToList())
        {
            if (!_scope.Connections.Remove(name, out var c))
            {
                continue;
            }
            try
            {
                CleanupConnection(c);
            }
            catch (Exception ex)
            {
                firstError ??= ex;
            }
        }
        if (firstError is not null)
        {
            throw firstError;
        }
    }

    /// <summary>
    /// Find another participant's worker process and prove it is this attempt's own (R-ORACLE-1 OR-OWN), as
    /// <see cref="KillParticipant"/> and <see cref="SuspendParticipant"/> require.
    /// </summary>
    private Process? OwnParticipant(string name, out string why)
    {
        string receipt = Path.Combine(_attemptDir, "receipts", name == "a" ? "started.json" : $"started.{name}.json");
        try
        {
            StartedReceipt started = EvidenceJson.Read<StartedReceipt>(receipt);
            Process process = Process.GetProcessById(started.ProcessId);
            bool ours = started.AttemptId == _attempt.AttemptId
                && process.ProcessName.Equals("CalcDb.Oracle.Worker", StringComparison.OrdinalIgnoreCase)
                && process.StartTime.ToUniversalTime() >= _attempt.PreparedUtc.UtcDateTime.AddSeconds(-1);
            if (!ours)
            {
                why = $"refused: process {started.ProcessId} is not this attempt's worker";
                process.Dispose();
                return null;
            }
            why = "";
            return process;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or EvidenceFormatException)
        {
            why = "not performed: " + ex.GetType().Name + ": " + ex.Message;
            return null;
        }
    }

    /// <summary>
    /// R-ORACLE-1 OR-OWN: claim the server process behind a bound object by the window handle its member returns. The
    /// process must run the named image and have started after the attempt was prepared; only then is it written to
    /// this participant's owned-children receipt, which the runner reads while the worker runs.
    /// </summary>
    private void DoClaim(ClaimProcess c, string path)
    {
        CapturedValue? value = DoInvoke(c.Target, c.Member, DispatchKind.MethodOrGet, [], null, path);
        int? pid = null;
        string? image = null, version = null;
        DateTimeOffset? started = null;
        string outcome;
        if (value?.Integer is not { } text || !long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long hwnd) || hwnd == 0)
        {
            outcome = "refused: the member did not return a window handle";
        }
        else if (Native.GetWindowThreadProcessId((nint)hwnd, out uint owner) == 0 || owner == 0)
        {
            outcome = "refused: no process owns that window";
        }
        else
        {
            try
            {
                using Process process = Process.GetProcessById((int)owner);
                pid = process.Id;
                image = process.MainModule?.FileName;
                version = image is null ? null : FileVersionInfo.GetVersionInfo(image).FileVersion;
                started = process.StartTime.ToUniversalTime();
                if (!string.Equals(Path.GetFileName(image), c.Image, StringComparison.OrdinalIgnoreCase))
                {
                    outcome = $"refused: process {pid} runs {image}, not {c.Image}";
                }
                else if (started < _attempt.PreparedUtc.AddSeconds(-1))
                {
                    outcome = $"refused: process {pid} started before this attempt was prepared";
                }
                else
                {
                    RecordOwnedChild(new OwnedChild(_participant, process.Id, c.Image, started.Value, DateTimeOffset.UtcNow));
                    outcome = "claimed";
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
            {
                outcome = "refused: " + ex.GetType().Name + ": " + ex.Message;
            }
        }
        RecordEvent(seq => new ClaimEvent
        {
            Seq = seq,
            ProgramPath = path,
            Target = c.Target,
            Member = c.Member,
            Window = value?.Integer,
            ProcessId = pid,
            ImagePath = image,
            ImageFileVersion = version,
            StartedUtc = started,
            Outcome = outcome,
        });
    }

    private readonly List<OwnedChild> _ownedChildren = [];

    /// <summary>Rewrite the owned-children receipt whole, through a temporary file, so the runner never reads a partial list.</summary>
    private void RecordOwnedChild(OwnedChild child)
    {
        _ownedChildren.Add(child);
        string receipt = Path.Combine(_attemptDir, "receipts", _participant == "a" ? "owned-children.json" : $"owned-children.{_participant}.json");
        string temp = receipt + ".tmp";
        File.WriteAllText(temp, EvidenceJson.Serialize(_ownedChildren));
        File.Move(temp, receipt, overwrite: true);
    }

    private SyncEvent DoSuspend(SuspendParticipant s, string path)
    {
        Thread.Sleep(s.DelayMs);
        string outcome;
        using (Process? process = OwnParticipant(s.Name, out string why))
        {
            if (process is null)
            {
                outcome = why;
            }
            else if (process.HasExited)
            {
                outcome = $"process {process.Id} had already exited";
            }
            else
            {
                const uint ThreadSuspendResume = 0x0002;
                var handles = _suspended.TryGetValue(s.Name, out var list) ? list : (_suspended[s.Name] = []);
                int count = 0, failed = 0;
                foreach (ProcessThread thread in process.Threads)
                {
                    nint h = Native.OpenThread(ThreadSuspendResume, false, (uint)thread.Id);
                    if (h == 0)
                    {
                        failed++;
                        continue;
                    }
                    if (Native.SuspendThread(h) == uint.MaxValue)
                    {
                        failed++;
                        _ = Native.CloseHandle(h);
                        continue;
                    }
                    handles.Add(h);
                    count++;
                }
                outcome = $"{count} threads of process {process.Id} suspended{(failed > 0 ? $", {failed} not" : "")}";
            }
        }
        return new SyncEvent { Seq = NextSeq(), ProgramPath = path, Kind = "suspend", Name = $"{s.Name} after {s.DelayMs} ms: {outcome}", AtUtc = DateTimeOffset.UtcNow };
    }

    private SyncEvent DoResume(string name, string path)
    {
        string outcome;
        if (_suspended.Remove(name, out var handles))
        {
            int resumed = 0;
            foreach (nint h in handles)
            {
                if (Native.ResumeThread(h) != uint.MaxValue)
                {
                    resumed++;
                }
                _ = Native.CloseHandle(h);
            }
            outcome = $"{resumed} of {handles.Count} threads resumed";
        }
        else
        {
            outcome = "nothing suspended";
        }
        return new SyncEvent { Seq = NextSeq(), ProgramPath = path, Kind = "resume", Name = $"{name}: {outcome}", AtUtc = DateTimeOffset.UtcNow };
    }

    private void ResumeAllSuspended()
    {
        foreach (string name in _suspended.Keys.ToList())
        {
            RecordEvent(DoResume(name, "end"));
        }
    }
}
