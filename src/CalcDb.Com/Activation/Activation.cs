using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Host;
using CalcDb.Com.OleDb;

namespace CalcDb.Com.Activation;

/// <summary>Whether a class identity is CalcDb's own or an original identity an unchanged client consumes (II-13 §2).</summary>
internal enum ActivationRole
{
    Own,
    Compatibility,
}

internal unsafe delegate int CreateInstance(HostBinding binding, nint outer, in Guid iid, nint* result);

/// <summary>A captured class descriptor (II-13 F-138 ClassDecl/ActivationBinding).</summary>
internal sealed record ClassDescriptor(Guid Clsid, string ProgId, string Description, ActivationRole Role, CreateInstance Create);

/// <summary>
/// The activation profile (II-13 §2, §15; docs/work/libid-architecture.md): which class identities map to which CalcDb
/// factories. CalcDb's own classes (<c>CalcDb.DBEngine</c>, <c>CalcDb.Connection</c>, <c>.Recordset</c>, <c>.Command</c>,
/// <c>.Stream</c>, <c>.Record</c>, <c>CalcDb.OLEDB.12.0</c>) are served standalone at any time (T-INT-49). Compatibility
/// identities are served under an Active host binding and otherwise refused (<c>CLASS_E_CLASSNOTAVAILABLE</c>, T-INT-48,
/// ACT-ADO-SCOPE), except that the 6 DAO/ADODB compatibility identities in <see cref="PerUserRegistration.CompatSwitchClasses"/>
/// also resolve to <see cref="HostAnchor.Standalone"/> when the host anchor is Absent and explicit per-user HKCU
/// <c>CompatMode = 1</c> registration is active for this exact loaded <c>CalcDb.dll</c> path.
/// </summary>
internal static unsafe class ActivationProfile
{
    /// <summary>CalcDb's own DBEngine class, CalcDb.DBEngine.</summary>
    public static readonly ClassDescriptor OwnDBEngine = new(TypeLibrary.OwnDBEngineClsid, "CalcDb.DBEngine", "CalcDb 1.4 DAO DBEngine", ActivationRole.Own, DBEngineObject.Create);

    /// <summary>DAO.DBEngine.120 as R-ACT-1 ACT-NAME captured it on the reference build.</summary>
    public static readonly ClassDescriptor CompatibilityDBEngine = new(new Guid("CD7791B9-43FD-42C5-AE42-8DD2811F0419"), "DAO.DBEngine.120", "CalcDb 1.4 DBEngine (DAO compatibility)", ActivationRole.Compatibility, DBEngineObject.Create);

    /// <summary>CalcDb's own ADO classes (W-09/construction-policy).</summary>
    public static readonly ClassDescriptor OwnConnection = new(TypeLibrary.OwnConnectionClsid, "CalcDb.Connection", "CalcDb 1.4 ADO Connection", ActivationRole.Own, ConnectionObject.Create);

    public static readonly ClassDescriptor OwnRecordset = new(TypeLibrary.OwnRecordsetClsid, "CalcDb.Recordset", "CalcDb 1.4 ADO Recordset", ActivationRole.Own, Ado.RecordsetObject.Create);

    public static readonly ClassDescriptor OwnCommand = new(TypeLibrary.OwnCommandClsid, "CalcDb.Command", "CalcDb 1.4 ADO Command", ActivationRole.Own, CommandObject.Create);

    public static readonly ClassDescriptor OwnStream = new(TypeLibrary.OwnStreamClsid, "CalcDb.Stream", "CalcDb 1.4 ADO Stream", ActivationRole.Own, StreamObject.Create);

    public static readonly ClassDescriptor OwnRecord = new(TypeLibrary.OwnRecordClsid, "CalcDb.Record", "CalcDb 1.4 ADO Record", ActivationRole.Own, RecordObject.Create);

    /// <summary>The ADODB classes as R-ACT-1 ACT-NAME captured them on the reference build (msado15.dll's CLSIDs).</summary>
    public static readonly ClassDescriptor CompatibilityConnection = new(new Guid("00000514-0000-0010-8000-00AA006D2EA4"), "ADODB.Connection", "CalcDb 1.4 Connection (ADO compatibility)", ActivationRole.Compatibility, ConnectionObject.Create);

    public static readonly ClassDescriptor CompatibilityRecordset = new(new Guid("00000535-0000-0010-8000-00AA006D2EA4"), "ADODB.Recordset", "CalcDb 1.4 Recordset (ADO compatibility)", ActivationRole.Compatibility, Ado.RecordsetObject.Create);

    public static readonly ClassDescriptor CompatibilityCommand = new(new Guid("00000507-0000-0010-8000-00AA006D2EA4"), "ADODB.Command", "CalcDb 1.4 Command (ADO compatibility)", ActivationRole.Compatibility, CommandObject.Create);

    public static readonly ClassDescriptor CompatibilityStream = new(new Guid("00000566-0000-0010-8000-00AA006D2EA4"), "ADODB.Stream", "CalcDb 1.4 Stream (ADO compatibility)", ActivationRole.Compatibility, StreamObject.Create);

    public static readonly ClassDescriptor CompatibilityRecord = new(new Guid("00000560-0000-0010-8000-00AA006D2EA4"), "ADODB.Record", "CalcDb 1.4 Record (ADO compatibility)", ActivationRole.Compatibility, RecordObject.Create);

    public static readonly ClassDescriptor CompatibilityCatalog = new(new Guid("00000602-0000-0010-8000-00AA006D2EA4"), "ADOX.Catalog", "CalcDb 1.4 Catalog (ADOX compatibility)", ActivationRole.Compatibility, AdoxCatalogObject.Create);

    public static readonly ClassDescriptor CompatibilityTable = new(new Guid("00000609-0000-0010-8000-00AA006D2EA4"), "ADOX.Table", "CalcDb 1.4 Table (ADOX compatibility)", ActivationRole.Compatibility, AdoxTableObject.Create);

    public static readonly ClassDescriptor CompatibilityColumn = new(new Guid("0000061B-0000-0010-8000-00AA006D2EA4"), "ADOX.Column", "CalcDb 1.4 Column (ADOX compatibility)", ActivationRole.Compatibility, AdoxColumnObject.Create);

    public static readonly ClassDescriptor CompatibilityIndex = new(new Guid("0000061E-0000-0010-8000-00AA006D2EA4"), "ADOX.Index", "CalcDb 1.4 Index (ADOX compatibility)", ActivationRole.Compatibility, AdoxIndexObject.Create);

    public static readonly ClassDescriptor CompatibilityKey = new(new Guid("00000621-0000-0010-8000-00AA006D2EA4"), "ADOX.Key", "CalcDb 1.4 Key (ADOX compatibility)", ActivationRole.Compatibility, AdoxKeyObject.Create);

    /// <summary>CalcDb's own OLE DB provider data-source class (W-L5/factory-rowset, <c>mzxs</c>; II-14 §27, §30).</summary>
    public static readonly ClassDescriptor OwnOleDbProvider = new(OleDbDataSourceObject.OwnClsid, OleDbDataSourceObject.OwnProgId, "CalcDb 1.4 OLE DB Provider", ActivationRole.Own, OleDbDataSourceObject.CreateOwn);

    /// <summary>Compatibility OLE DB provider identity <c>Microsoft.ACE.OLEDB.12.0</c> (<c>r-q2-ado-misc/ole-act-datasource-routes</c>; active host binding only).</summary>
    public static readonly ClassDescriptor CompatibilityOleDbProvider = new(OleDbDataSourceObject.CompatibilityClsid, OleDbDataSourceObject.CompatibilityProgId, "CalcDb 1.4 OLE DB Provider (ACE compatibility)", ActivationRole.Compatibility, OleDbDataSourceObject.CreateCompatibility);

    public static IReadOnlyList<ClassDescriptor> Classes { get; } =
    [
        OwnDBEngine, CompatibilityDBEngine,
        OwnConnection, OwnRecordset, OwnCommand, OwnStream, OwnRecord,
        CompatibilityConnection, CompatibilityRecordset, CompatibilityCommand, CompatibilityStream, CompatibilityRecord,
        CompatibilityCatalog, CompatibilityTable, CompatibilityColumn, CompatibilityIndex, CompatibilityKey,
        OwnOleDbProvider, CompatibilityOleDbProvider,
    ];

    private static readonly AsyncLocal<Func<bool>?> StandaloneCompatOptInOverrideSlot = new();

    /// <summary>
    /// Internal async-local test hook overriding the per-user HKCU <c>CompatMode</c> opt-in check so parallel unit
    /// tests stay isolated and never touch real HKCU. Null in production (checks
    /// <see cref="PerUserRegistration.IsCompatModeActiveForLoadedModule"/>).
    /// </summary>
    internal static Func<bool>? StandaloneCompatOptInOverride
    {
        get => StandaloneCompatOptInOverrideSlot.Value;
        set => StandaloneCompatOptInOverrideSlot.Value = value;
    }

    private static bool IsStandaloneCompatOptInActive() =>
        StandaloneCompatOptInOverride is { } testOverride
            ? testOverride()
            : PerUserRegistration.IsCompatModeActiveForLoadedModule();

    /// <summary>
    /// The descriptor and the binding a factory for <paramref name="clsid"/> captures now, or the refusal.
    /// Compatibility classes stay refused (<c>CLASS_E_CLASSNOTAVAILABLE</c>, T-INT-48) unless either an Active host
    /// binding exists OR the host anchor is Absent and explicit per-user <c>CompatMode = 1</c> registration is active
    /// for this exact loaded <c>CalcDb.dll</c> path (docs/work/libid-architecture.md).
    /// </summary>
    public static int Resolve(in Guid clsid, out ClassDescriptor? descriptor, out HostBinding? binding)
    {
        Guid wanted = clsid;
        descriptor = Classes.FirstOrDefault(c => c.Clsid == wanted);
        binding = descriptor?.Role switch
        {
            ActivationRole.Own => HostAnchor.Standalone,
            ActivationRole.Compatibility => HostAnchor.Active
                ?? (HostAnchor.State == HostLifecycle.Absent
                    && PerUserRegistration.IsCompatSwitchClass(descriptor)
                    && IsStandaloneCompatOptInActive()
                    ? HostAnchor.Standalone
                    : null),
            _ => null,
        };
        return binding is null ? HResults.CLASS_E_CLASSNOTAVAILABLE : HResults.S_OK;
    }

    /// <summary>DllGetClassObject's body: a factory that retains its class and the binding it was issued under.</summary>
    public static int GetClassObject(in Guid clsid, in Guid iid, nint* result)
    {
        *result = 0;
        int hr = Resolve(clsid, out ClassDescriptor? descriptor, out HostBinding? binding);
        if (hr < 0)
        {
            return hr;
        }
        return new ClassFactory(descriptor!, binding!).Publish(iid, result);
    }
}

/// <summary>
/// IClassFactory (II-13 §17): an immutable class descriptor and the binding captured when the factory was issued, so a
/// retained factory never picks up whichever host is current later (T-INT-09). LockServer is a count (T-INT-17).
/// </summary>
internal sealed unsafe class ClassFactory(ClassDescriptor descriptor, HostBinding binding) : ComObject(Vtable)
{
    private static readonly nint Vtable = BuildVtable();

    public ClassDescriptor Descriptor { get; } = descriptor;

    public HostBinding Binding { get; } = binding;

    protected override int HeadFor(in Guid iid) => iid == ComIids.IClassFactory ? 0 : -1;

    private static nint BuildVtable()
    {
        nint* table = (nint*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(5, (nuint)sizeof(nint));
        table[0] = (nint)(delegate* unmanaged<nint, Guid*, nint*, int>)&DualEntries.QueryInterface;
        table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
        table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
        table[3] = (nint)(delegate* unmanaged<nint, nint, Guid*, nint*, int>)&CreateInstanceEntry;
        table[4] = (nint)(delegate* unmanaged<nint, int, int>)&LockServerEntry;
        return (nint)table;
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly]
    private static int CreateInstanceEntry(nint self, nint outer, Guid* iid, nint* result)
    {
        if (result is null || iid is null)
        {
            if (result is not null) *result = 0;
            return HResults.E_POINTER;
        }
        *result = 0;
        try
        {
            ClassFactory factory = Recover<ClassFactory>(self);
            return factory.Descriptor.Create(factory.Binding, outer, *iid, result);
        }
        catch (Exception)
        {
            *result = 0;
            return HResults.E_UNEXPECTED;
        }
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly]
    private static int LockServerEntry(nint self, int lockServer)
    {
        if (lockServer != 0)
        {
            ModuleLifetime.Lock();
        }
        else
        {
            ModuleLifetime.Unlock();
        }
        return HResults.S_OK;
    }
}
