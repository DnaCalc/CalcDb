using System.Runtime.InteropServices;

namespace CalcDb.Com.Com;

/// <summary>
/// The native interface head (II-13 §3, F-140): its first word is the vtable pointer a client calls through; the second
/// recovers the managed owner. Heads live in one immovable native block per wrapper.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct InterfaceHead
{
    public nint Vtable;
    public nint Owner;
}

/// <summary>
/// The module-lifetime obligations (II-13 §4, §17): live wrappers and factories, and server locks, counted apart.
/// A NativeAOT module cannot be unloaded, so <c>DllCanUnloadNow</c> answers S_FALSE whatever the counts; they stay
/// visible for T-INT-17's accounting.
/// </summary>
public static class ModuleLifetime
{
    private static long _objects;
    private static long _locks;
    private static long _lockUnderflows;
    private static long _abortedConstructions;
    private static long _lifecycleViolations;

    public static long Objects => Interlocked.Read(ref _objects);

    public static long Locks => Interlocked.Read(ref _locks);

    /// <summary>LockServer(FALSE) calls with no lock outstanding; kept visible, never forced to zero.</summary>
    public static long LockUnderflows => Interlocked.Read(ref _lockUnderflows);

    /// <summary>Number of failed <see cref="ComObject"/> constructions cleanly rolled back via <see cref="ComObject.AbortConstruction"/>.</summary>
    public static long AbortedConstructions => Interlocked.Read(ref _abortedConstructions);

    /// <summary>Number of prevented <see cref="ComObject"/> lifecycle violations (double-Discard, Release/AddRef/Revive after Discard, or Release underflow).</summary>
    public static long LifecycleViolations => Interlocked.Read(ref _lifecycleViolations);

    public static void ObjectCreated() => Interlocked.Increment(ref _objects);

    public static void ObjectFreed() => Interlocked.Decrement(ref _objects);

    public static void ConstructionAborted() => Interlocked.Increment(ref _abortedConstructions);

    internal static void LifecycleViolation() => Interlocked.Increment(ref _lifecycleViolations);

    public static void Lock() => Interlocked.Increment(ref _locks);

    public static void Unlock()
    {
        if (Interlocked.Decrement(ref _locks) < 0)
        {
            Interlocked.Increment(ref _locks);
            Interlocked.Increment(ref _lockUnderflows);
        }
    }
}

/// <summary>
/// A COM wrapper: one controlling identity, a fixed set of interface heads and an immutable supported-interface set
/// (II-13 §4). Head 0 is the controlling IUnknown. The wrapper is kept alive by a GC handle while any reference is
/// outstanding; the final Release frees the heads and runs the owner's cleanup.
/// <para>
/// An aggregated wrapper (<see cref="Aggregate"/>, R-ACT-1 ACT-AGGREGATE) has the outer's controlling identity: every
/// head's QueryInterface, AddRef and Release delegate to the outer, held without a reference as COM requires, and a
/// separate nondelegating IUnknown head, the only pointer the outer holds, owns the wrapper's own count. Only an
/// aggregated wrapper allocates that head; a wrapper without an outer pays one field test per call.
/// </para>
/// </summary>
public abstract unsafe class ComObject
{
    private InterfaceHead* _heads;
    private readonly int _headCount;
    private readonly bool _trackModuleLifetime;
    private GCHandle _self;
    private int _references = 1;
    private int _discarded;

    /// <summary>The controlling outer of an aggregated wrapper, not referenced; 0 when not aggregated.</summary>
    private nint _outer;

    /// <summary>The nondelegating IUnknown head of an aggregated wrapper; null when not aggregated.</summary>
    private InterfaceHead* _inner;

    protected ComObject(params ReadOnlySpan<nint> vtables) : this(trackModuleLifetime: true, vtables)
    {
    }

    protected ComObject(bool trackModuleLifetime, params ReadOnlySpan<nint> vtables)
    {
        _trackModuleLifetime = trackModuleLifetime;
        _headCount = vtables.Length;
        _heads = (InterfaceHead*)NativeMemory.AllocZeroed((nuint)(sizeof(InterfaceHead) * _headCount));
        try
        {
            _self = GCHandle.Alloc(this);
        }
        catch
        {
            NativeMemory.Free(_heads);
            throw;
        }
        for (int i = 0; i < _headCount; i++)
        {
            _heads[i].Vtable = vtables[i];
            _heads[i].Owner = GCHandle.ToIntPtr(_self);
        }
        if (_trackModuleLifetime)
        {
            ModuleLifetime.ObjectCreated();
        }
    }

    /// <summary>The controlling IUnknown: the outer when aggregated, otherwise head 0 (II-13 §4, BUG-CRB-031).</summary>
    public nint Identity => _outer != 0 ? _outer : (nint)_heads;

    /// <summary>The QueryInterface entry of an aggregated wrapper's nondelegating IUnknown vtable.</summary>
    internal static nint NonDelegatingQueryInterfaceEntry => NonDelegating.QueryInterfacePointer;

    public nint Head(int index) => (nint)(_heads + index);

    /// <summary>The head that answers <paramref name="iid"/>, or -1. Never opens a resource or changes over the lifetime.</summary>
    protected abstract int HeadFor(in Guid iid);

    public static T Recover<T>(nint head) where T : ComObject =>
        (T)GCHandle.FromIntPtr(((InterfaceHead*)head)->Owner).Target!;

    /// <summary>QueryInterface of every head: the outer's answer when aggregated, otherwise this wrapper's own.</summary>
    public int QueryInterface(in Guid iid, nint* result)
    {
        if (_outer != 0)
        {
            Guid wanted = iid;
            return ((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)_outer)[0])(_outer, &wanted, result);
        }
        int index = iid == ComIids.IUnknown ? 0 : HeadFor(iid);
        if (index < 0)
        {
            *result = 0;
            return HResults.E_NOINTERFACE;
        }
        AddRef();
        *result = Head(index);
        return HResults.S_OK;
    }

    /// <summary>AddRef of every head: the outer's count when aggregated. Throws if managed code attempts to revive a zero-ref or discarded wrapper.</summary>
    public uint AddRef()
    {
        if (_outer != 0)
        {
            return ((delegate* unmanaged<nint, uint>)(*(nint**)_outer)[1])(_outer);
        }
        uint next = AddRefOwnNative();
        if (next == 0)
        {
            throw new ObjectDisposedException(GetType().Name, "Cannot AddRef a finalized or discarded ComObject.");
        }
        return next;
    }

    /// <summary>
    /// Non-throwing AddRef for <c>[UnmanagedCallersOnly]</c> COM entrypoints (<see cref="DualEntries.AddRef"/>):
    /// never throws across native boundaries and never revives a zero-ref or discarded wrapper.
    /// </summary>
    public uint AddRefNative()
    {
        if (_outer != 0)
        {
            return ((delegate* unmanaged<nint, uint>)(*(nint**)_outer)[1])(_outer);
        }
        return AddRefOwnNative();
    }

    private uint AddRefOwnNative()
    {
        while (true)
        {
            if (Volatile.Read(ref _discarded) != 0)
            {
                ModuleLifetime.LifecycleViolation();
                return 0;
            }
            int current = Volatile.Read(ref _references);
            if (current <= 0)
            {
                ModuleLifetime.LifecycleViolation();
                return 0;
            }
            if (Interlocked.CompareExchange(ref _references, current + 1, current) == current)
            {
                return (uint)(current + 1);
            }
        }
    }

    /// <summary>Release of every head: the outer's count when aggregated.</summary>
    public uint Release() =>
        _outer != 0 ? ((delegate* unmanaged<nint, uint>)(*(nint**)_outer)[2])(_outer) : ReleaseOwn();

    /// <summary>The wrapper's own count: the final release runs the cleanup once and never double-frees or throws across native Release.</summary>
    private uint ReleaseOwn()
    {
        if (Volatile.Read(ref _discarded) != 0)
        {
            ModuleLifetime.LifecycleViolation();
            return 0;
        }
        int left = Interlocked.Decrement(ref _references);
        if (left < 0)
        {
            Interlocked.CompareExchange(ref _references, 0, left);
            ModuleLifetime.LifecycleViolation();
            return 0;
        }
        if (left == 0)
        {
            OnFinalRelease();
            if (_trackModuleLifetime)
            {
                ModuleLifetime.ObjectFreed();
            }
            if (_inner is not null || !Park())
            {
                Discard();
            }
        }
        return (uint)left;
    }

    /// <summary>
    /// A creation result under a non-null outer (II-13 §4, R-ACT-1 ACT-AGGREGATE): for IID_IUnknown the nondelegating
    /// IUnknown, which takes over the construction reference; for any other IID CLASS_E_NOAGGREGATION, as ACE's ADO
    /// classes answer IDispatch, and the wrapper is released. The outer is never queried or referenced here.
    /// </summary>
    public int Aggregate(nint outer, in Guid iid, nint* result)
    {
        if (iid != ComIids.IUnknown)
        {
            Release(); // the construction reference, before any outer is set
            *result = 0;
            return HResults.CLASS_E_NOAGGREGATION;
        }
        _inner = (InterfaceHead*)NativeMemory.Alloc((nuint)sizeof(InterfaceHead));
        _inner->Vtable = NonDelegating.Vtable;
        _inner->Owner = GCHandle.ToIntPtr(_self);
        _outer = outer;
        *result = (nint)_inner;
        return HResults.S_OK;
    }

    /// <summary>
    /// The nondelegating IUnknown of an aggregated wrapper: IUnknown is this head with the wrapper's own reference; any
    /// other supported IID is the wrapper's head, referenced through the outer, which owns what it hands out.
    /// </summary>
    private int InnerQueryInterface(in Guid iid, nint* result)
    {
        if (iid == ComIids.IUnknown)
        {
            if (AddRefOwnNative() == 0)
            {
                *result = 0;
                return HResults.E_UNEXPECTED;
            }
            *result = (nint)_inner;
            return HResults.S_OK;
        }
        int index = HeadFor(iid);
        if (index < 0)
        {
            *result = 0;
            return HResults.E_NOINTERFACE;
        }
        AddRef();
        *result = Head(index);
        return HResults.S_OK;
    }

    private static class NonDelegating
    {
        public static readonly nint QueryInterfacePointer = (nint)(delegate* unmanaged<nint, Guid*, nint*, int>)&QueryInterfaceEntry;
        public static readonly nint Vtable = Build();

        private static nint Build()
        {
            nint* table = (nint*)NativeMemory.AllocZeroed(3, (nuint)sizeof(nint));
            table[0] = QueryInterfacePointer;
            table[1] = (nint)(delegate* unmanaged<nint, uint>)&AddRefEntry;
            table[2] = (nint)(delegate* unmanaged<nint, uint>)&ReleaseEntry;
            return (nint)table;
        }

        [UnmanagedCallersOnly]
        private static int QueryInterfaceEntry(nint self, Guid* iid, nint* result)
        {
            if (result is null)
            {
                return HResults.E_POINTER;
            }
            if (iid is null)
            {
                *result = 0;
                return HResults.E_POINTER;
            }
            try
            {
                return Recover<ComObject>(self).InnerQueryInterface(*iid, result);
            }
            catch (Exception)
            {
                *result = 0;
                return HResults.E_UNEXPECTED;
            }
        }

        [UnmanagedCallersOnly]
        private static uint AddRefEntry(nint self) => Recover<ComObject>(self).AddRefOwnNative();

        [UnmanagedCallersOnly]
        private static uint ReleaseEntry(nint self) => Recover<ComObject>(self).ReleaseOwn();
    }

    /// <summary>
    /// Called after the final release: true when a parent keeps this wrapper to hand out again as a new object
    /// (<see cref="Revive"/>), with its heads and handle (task hdw6). A client sees a new object at a recycled
    /// address, as ACE's own released objects can be; the comparison's held-identity rule covers it.
    /// </summary>
    protected virtual bool Park() => false;

    /// <summary>Hand a parked wrapper out again with the construction reference.</summary>
    protected void Revive()
    {
        if (Volatile.Read(ref _discarded) != 0 || !_self.IsAllocated)
        {
            ModuleLifetime.LifecycleViolation();
            throw new ObjectDisposedException(GetType().Name, "Cannot Revive a discarded ComObject.");
        }
        _references = 1;
        if (_trackModuleLifetime)
        {
            ModuleLifetime.ObjectCreated();
        }
    }

    /// <summary>Roll back base construction accounting and native allocations if a subclass constructor throws.</summary>
    protected void AbortConstruction()
    {
        if (Volatile.Read(ref _discarded) == 0 && _self.IsAllocated)
        {
            if (_trackModuleLifetime)
            {
                ModuleLifetime.ObjectFreed();
            }
            ModuleLifetime.ConstructionAborted();
            Discard();
        }
    }

    internal bool HasLiveHandle => Volatile.Read(ref _discarded) == 0 && _self.IsAllocated;

    internal bool TracksModuleLifetime => _trackModuleLifetime;

    /// <summary>Free the heads and the handle: at the final release, or when a parent drops a parked wrapper. Idempotent.</summary>
    public void Discard()
    {
        if (Interlocked.Exchange(ref _discarded, 1) != 0)
        {
            ModuleLifetime.LifecycleViolation();
            return;
        }
        if (_self.IsAllocated)
        {
            _self.Free();
        }
        if (_heads is not null)
        {
            NativeMemory.Free(_heads);
            _heads = null;
        }
        if (_inner is not null)
        {
            NativeMemory.Free(_inner);
            _inner = null;
            _outer = 0;
        }
    }

    /// <summary>Hand out the controlling identity or another head for a requested IID, as a creation result.</summary>
    public int Publish(in Guid iid, nint* result)
    {
        int hr = QueryInterface(iid, result);
        Release(); // the construction reference
        return hr;
    }

    protected virtual void OnFinalRelease()
    {
    }
}

public static class ComIids
{
    public static readonly Guid IUnknown = new("00000000-0000-0000-C000-000000000046");
    public static readonly Guid IMarshal = new("00000003-0000-0000-C000-000000000046");
    public static readonly Guid IDispatch = new("00020400-0000-0000-C000-000000000046");
    public static readonly Guid IClassFactory = new("00000001-0000-0000-C000-000000000046");
    public static readonly Guid IErrorInfo = new("1CF2B120-547D-101B-8E65-08002B2BD119");
    public static readonly Guid ISupportErrorInfo = new("DF0B3D60-548F-101B-8E65-08002B2BD119");
    public static readonly Guid IConnectionPointContainer = new("B196B284-BAB4-101A-B69C-00AA00341D07");
    public static readonly Guid IEnumConnectionPoints = new("B196B285-BAB4-101A-B69C-00AA00341D07");
    public static readonly Guid IConnectionPoint = new("B196B286-BAB4-101A-B69C-00AA00341D07");
    public static readonly Guid IEnumConnections = new("B196B287-BAB4-101A-B69C-00AA00341D07");
}

[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Win32 HRESULT constant names.")]
public static class HResults
{
    public const int S_OK = 0;
    public const int S_FALSE = 1;
    public const int E_NOTIMPL = unchecked((int)0x80004001);
    public const int E_NOINTERFACE = unchecked((int)0x80004002);
    public const int E_POINTER = unchecked((int)0x80004003);
    public const int E_UNEXPECTED = unchecked((int)0x8000FFFF);
    public const int E_INVALIDARG = unchecked((int)0x80070057);
    public const int CLASS_E_NOAGGREGATION = unchecked((int)0x80040110);
    public const int CLASS_E_CLASSNOTAVAILABLE = unchecked((int)0x80040111);
    public const int CONNECT_E_NOCONNECTION = unchecked((int)0x80040200);
    public const int CONNECT_E_ADVISELIMIT = unchecked((int)0x80040201);
    public const int CONNECT_E_CANNOTCONNECT = unchecked((int)0x80040202);
    public const int DISP_E_UNKNOWNINTERFACE = unchecked((int)0x80020001);
    public const int DISP_E_MEMBERNOTFOUND = unchecked((int)0x80020003);
    public const int DISP_E_PARAMNOTFOUND = unchecked((int)0x80020004);
    public const int DISP_E_TYPEMISMATCH = unchecked((int)0x80020005);
    public const int DISP_E_UNKNOWNNAME = unchecked((int)0x80020006);
    public const int DISP_E_EXCEPTION = unchecked((int)0x80020009);
    public const int DISP_E_OVERFLOW = unchecked((int)0x8002000A);
    public const int DISP_E_BADPARAMCOUNT = unchecked((int)0x8002000E);
    public const int DISP_E_PARAMNOTOPTIONAL = unchecked((int)0x8002000F);
    public const int TYPE_E_ELEMENTNOTFOUND = unchecked((int)0x8002802B);
}
