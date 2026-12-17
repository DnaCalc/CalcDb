using System.Runtime.InteropServices;

namespace CalcDb.Oracle.Worker;

/// <summary>
/// Native COM objects the worker itself implements, as plain vtables over <c>UnmanagedCallersOnly</c> functions, so
/// the object under test sees an ordinary native caller object with no runtime-callable wrapper in between
/// (R-ACT-1 ACT-AGGREGATE, R-ADO-1 ADO-EVENT, II-15 §5). Each instance is a 16-byte block: the vtable pointer, then a
/// GCHandle of its managed state. The blocks and handles live until the worker process ends, because a COM object may
/// keep a reference after the worker is done with it; <see cref="Sink.Detach"/> clears the recording callback on cleanup
/// so long-lived <c>--serve</c> workers (OR-REUSE) never retain completed <see cref="Run"/> graphs.
/// </summary>
internal static unsafe class NativeObjects
{
    private const int ENoInterface = unchecked((int)0x80004002);
    private const int ENotImpl = unchecked((int)0x80004001);
    private const int EPointer = unchecked((int)0x80004003);

    private static readonly nint OuterVtbl = BuildOuterVtbl();
    private static readonly nint SinkVtbl = BuildSinkVtbl();

    /// <summary>State of a controlled outer IUnknown: it answers IUnknown only and records every IID it is asked for.</summary>
    internal sealed class Outer
    {
        private readonly Lock _queriesLock = new();
        private readonly List<string> _queries = [];
        internal int _references = 1;

        public IReadOnlyList<string> Queries
        {
            get
            {
                lock (_queriesLock)
                {
                    return [.. _queries];
                }
            }
        }

        public int References => Volatile.Read(ref _references);

        public nint Pointer { get; }

        public Outer()
        {
            Pointer = Allocate(OuterVtbl, this);
        }

        internal void AddQuery(string iid)
        {
            lock (_queriesLock)
            {
                _queries.Add(iid);
            }
        }
    }

    /// <summary>State of a recording sink: it answers IUnknown, IDispatch and its event IID, and reports each Invoke.</summary>
    internal sealed class Sink
    {
        private readonly Lock _errorsLock = new();
        private readonly List<string> _errors = [];
        internal Action<int, ushort, nint>? _onInvoke;
        private Action<int, Exception>? _onError;
        internal int _calls;
        internal int _references = 1;

        public Sink(Guid eventIid, Action<int, ushort, nint> onInvoke, Action<int, Exception>? onError = null)
        {
            EventIid = eventIid;
            _onInvoke = onInvoke;
            _onError = onError;
            Pointer = Allocate(SinkVtbl, this);
        }

        public Guid EventIid { get; }

        public int Calls => Volatile.Read(ref _calls);

        public int References => Volatile.Read(ref _references);

        public IReadOnlyList<string> Errors
        {
            get
            {
                lock (_errorsLock)
                {
                    return [.. _errors];
                }
            }
        }

        public nint Pointer { get; }

        /// <summary>
        /// Detach the recording and error delegates once the sink is unadvised or cleaned up so a lingering COM
        /// reference on a <c>--serve</c> worker cannot pin the completed <see cref="Run"/> object graph.
        /// </summary>
        public void Detach()
        {
            Interlocked.Exchange(ref _onInvoke, null);
            Interlocked.Exchange(ref _onError, null);
        }

        internal void RecordError(int dispId, Exception ex)
        {
            lock (_errorsLock)
            {
                _errors.Add($"dispId={dispId}: {ex}");
            }
            Action<int, Exception>? onError = Volatile.Read(ref _onError);
            if (onError is null)
            {
                return;
            }
            try
            {
                onError(dispId, ex);
            }
            catch (Exception nested)
            {
                lock (_errorsLock)
                {
                    _errors.Add($"dispId={dispId} (error handler): {nested}");
                }
            }
        }
    }

    private static nint Allocate(nint vtbl, object state)
    {
        nint block = (nint)NativeMemory.AllocZeroed(16);
        ((nint*)block)[0] = vtbl;
        ((nint*)block)[1] = GCHandle.ToIntPtr(GCHandle.Alloc(state));
        return block;
    }

    private static T State<T>(nint self) where T : class => (T)GCHandle.FromIntPtr(((nint*)self)[1]).Target!;

    private static nint BuildOuterVtbl()
    {
        var v = (nint*)NativeMemory.Alloc(3, (nuint)sizeof(nint));
        v[0] = (nint)(delegate* unmanaged<nint, Guid*, nint*, int>)&OuterQueryInterface;
        v[1] = (nint)(delegate* unmanaged<nint, uint>)&OuterAddRef;
        v[2] = (nint)(delegate* unmanaged<nint, uint>)&OuterRelease;
        return (nint)v;
    }

    private static nint BuildSinkVtbl()
    {
        var v = (nint*)NativeMemory.Alloc(7, (nuint)sizeof(nint));
        v[0] = (nint)(delegate* unmanaged<nint, Guid*, nint*, int>)&SinkQueryInterface;
        v[1] = (nint)(delegate* unmanaged<nint, uint>)&SinkAddRef;
        v[2] = (nint)(delegate* unmanaged<nint, uint>)&SinkRelease;
        v[3] = (nint)(delegate* unmanaged<nint, uint*, int>)&SinkGetTypeInfoCount;
        v[4] = (nint)(delegate* unmanaged<nint, uint, int, nint*, int>)&SinkGetTypeInfo;
        v[5] = (nint)(delegate* unmanaged<nint, Guid*, nint, uint, int, int*, int>)&SinkGetIdsOfNames;
        v[6] = (nint)(delegate* unmanaged<nint, int, Guid*, int, ushort, DispParams*, Variant*, ExcepInfo*, uint*, int>)&SinkInvoke;
        return (nint)v;
    }

    [UnmanagedCallersOnly]
    private static int OuterQueryInterface(nint self, Guid* iid, nint* ppv)
    {
        if (ppv == null)
        {
            return EPointer;
        }
        *ppv = 0;
        if (iid == null)
        {
            return EPointer;
        }
        Outer o = State<Outer>(self);
        o.AddQuery(iid->ToString("B").ToUpperInvariant());
        if (*iid == Native.IidIUnknown)
        {
            *ppv = self;
            Interlocked.Increment(ref o._references);
            return 0;
        }
        return ENoInterface;
    }

    [UnmanagedCallersOnly]
    private static uint OuterAddRef(nint self) => (uint)Interlocked.Increment(ref State<Outer>(self)._references);

    [UnmanagedCallersOnly]
    private static uint OuterRelease(nint self) => (uint)Interlocked.Decrement(ref State<Outer>(self)._references);

    [UnmanagedCallersOnly]
    private static int SinkQueryInterface(nint self, Guid* iid, nint* ppv)
    {
        if (ppv == null)
        {
            return EPointer;
        }
        *ppv = 0;
        if (iid == null)
        {
            return EPointer;
        }
        Sink s = State<Sink>(self);
        if (*iid == Native.IidIUnknown || *iid == Native.IidIDispatch || *iid == s.EventIid)
        {
            *ppv = self;
            Interlocked.Increment(ref s._references);
            return 0;
        }
        return ENoInterface;
    }

    [UnmanagedCallersOnly]
    private static uint SinkAddRef(nint self) => (uint)Interlocked.Increment(ref State<Sink>(self)._references);

    [UnmanagedCallersOnly]
    private static uint SinkRelease(nint self) => (uint)Interlocked.Decrement(ref State<Sink>(self)._references);

    [UnmanagedCallersOnly]
    private static int SinkGetTypeInfoCount(nint self, uint* count)
    {
        if (count == null)
        {
            return EPointer;
        }
        *count = 0;
        return 0;
    }

    [UnmanagedCallersOnly]
    private static int SinkGetTypeInfo(nint self, uint index, int lcid, nint* info)
    {
        if (info == null)
        {
            return EPointer;
        }
        *info = 0;
        return ENotImpl;
    }

    [UnmanagedCallersOnly]
    private static int SinkGetIdsOfNames(nint self, Guid* iid, nint names, uint count, int lcid, int* ids) => ENotImpl;

    /// <summary>Records the call and answers S_OK, changing no argument and returning VT_EMPTY.</summary>
    [UnmanagedCallersOnly]
    private static int SinkInvoke(nint self, int dispId, Guid* iid, int lcid, ushort flags, DispParams* parameters, Variant* result, ExcepInfo* excep, uint* argErr)
    {
        if (result != null)
        {
            *result = default;
        }
        if (excep != null)
        {
            *excep = default;
        }
        if (argErr != null)
        {
            *argErr = 0;
        }
        Sink s = State<Sink>(self);
        Interlocked.Increment(ref s._calls);
        try
        {
            Volatile.Read(ref s._onInvoke)?.Invoke(dispId, flags, (nint)parameters);
        }
        catch (Exception ex)
        {
            // Managed exceptions must never cross an UnmanagedCallersOnly COM boundary; record every failure explicitly
            // on the sink and into capture errors instead of swallowing it silently.
            s.RecordError(dispId, ex);
        }
        return 0;
    }
}
