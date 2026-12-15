using System.Runtime.InteropServices;
using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Com.Host;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Storage;

namespace CalcDb.Com.OleDb;

/// <summary>
/// Owned open database handle held by an initialized <see cref="OleDbDataSourceObject"/> over shared
/// <c>CalcDb.Storage</c> / <c>CalcDb.Format</c> / <c>CalcDb.Catalog</c> / <c>CalcDb.Isam</c> (II-14 §27;
/// never forwarding through DAO or ADO).
/// </summary>
internal sealed class OleDbOpenDatabase : IDisposable
{
    private readonly SessionFile _file;
    private readonly EncryptedDatabaseFile _encryptedFile;
    private bool _disposed;

    public OleDbOpenDatabase(
        string fullPath,
        SessionFile file,
        EncryptedDatabaseFile encryptedFile,
        PageCache cache,
        FileProfile profile,
        DatabaseHeader header,
        ulong pageCount,
        CatalogSnapshot catalog)
    {
        FullPath = fullPath;
        _file = file;
        _encryptedFile = encryptedFile;
        Cache = cache;
        Profile = profile;
        Header = header;
        PageCount = pageCount;
        Catalog = catalog;
        Source = new PageSource(cache);
    }

    public string FullPath { get; }
    public PageCache Cache { get; }
    public FileProfile Profile { get; }
    public FormatDescriptor Format => Profile.Descriptor;
    public DatabaseHeader Header { get; }
    public ulong PageCount { get; }
    public CatalogSnapshot Catalog { get; }
    public PageSource Source { get; }

    public bool TryResolveTable(string tableName, out CatalogEntry? entry, out TableDefinition? definition, out string? failure)
    {
        entry = Catalog.LocalTables(Format).FirstOrDefault(e =>
            string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase));
        if (entry is null)
        {
            definition = null;
            failure = $"Table '{tableName}' not found.";
            return false;
        }
        TableDefSegmentView? view = TableDefSegmentView.Open((uint)entry.Id, PinCopy, Format, 64, out failure);
        TableDefinition? raw = view is null ? null : TableDefDecoder.Decode(view, (uint)entry.Id, Format, out failure);
        if (raw is null)
        {
            definition = null;
            return false;
        }
        if (raw.Columns.Any(c => ScalarCodecs.IsCalculated(c, Format.Payload)))
        {
            PropertyBlob? blob = ReadPropertyBlob(entry);
            definition = blob is null ? raw : ScalarCodecs.BindCalculatedResults(raw, blob, Format.Payload);
        }
        else
        {
            definition = raw;
        }
        failure = null;
        return true;
    }

    private ReadOnlyMemory<byte>? PinCopy(uint page)
    {
        using PagePin? pin = Cache.Pin(page).Pin;
        return pin is null ? null : pin.Bytes.ToArray();
    }

    private static PropertyBlob? ReadPropertyBlob(CatalogEntry entry)
    {
        if (entry.Properties is not { Length: > 0 } cached)
        {
            return null;
        }
        return PropertyBlob.Read(cached, out _);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _encryptedFile.Dispose();
        _file.Dispose();
    }
}

/// <summary>
/// OLE DB Data Source object (W-L5/factory-rowset, <c>mzxs</c>; II-14 §27; R-OLEDB-1 <c>OLE-ACT</c>, <c>OLE-PROP</c>).
/// Implements <c>IDBInitialize</c>, <c>IDBProperties</c>, <c>IDBCreateSession</c>, and <c>IPersist</c> directly over
/// shared CalcDb storage/catalog/ISAM services. Never answers <c>IDispatch</c> (<c>E_NOINTERFACE</c>, matching
/// <c>r-q2-ado-misc/ole-act-datasource-routes</c>) and returns <c>DB_E_NOAGGREGATION</c> (0x80040E22) when aggregated
/// with a non-<c>IUnknown</c> requested IID (<c>r-q2-ado-misc/ole-act-datasource-routes</c> steps 7 &amp; 9).
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "A COM object: its open database ends at Uninitialize or at the final Release (OnFinalRelease).")]
internal sealed unsafe class OleDbDataSourceObject : ComObject
{
    public static readonly Guid OwnClsid = new("E8C7F4D1-7A2B-4E93-9C41-6B8D2A15F012");
    public const string OwnProgId = "CalcDb.OLEDB.12.0";

    /// <summary>Compatibility CLSID of <c>Microsoft.ACE.OLEDB.12.0</c> (<c>r-q2-ado-misc/ole-act-datasource-routes</c>).</summary>
    public static readonly Guid CompatibilityClsid = new("3BE786A0-0366-4F5C-9434-25CF162E475E");
    public const string CompatibilityProgId = "Microsoft.ACE.OLEDB.12.0";

    private const int DefaultCachePages = 256;

    private static readonly nint DbInitializeVtable = BuildDbInitializeVtable();
    private static readonly nint DbPropertiesVtable = BuildDbPropertiesVtable();
    private static readonly nint DbCreateSessionVtable = BuildDbCreateSessionVtable();
    private static readonly nint PersistVtable = BuildPersistVtable();

    private readonly OleDbDataSourceProperties _properties = new();
    private OleDbOpenDatabase? _database;
    private int _activeSessions;

    private OleDbDataSourceObject(HostBinding binding, Guid clsid, string progId)
        : base(DbInitializeVtable, DbPropertiesVtable, DbCreateSessionVtable, PersistVtable)
    {
        try
        {
            Binding = binding;
            IdentityInfo = new OleDbProviderIdentity(
                Clsid: clsid,
                ProgId: progId,
                ProviderName: OwnProgId,
                OleDbVersion: "02.10",
                DbmsName: "CalcDb Jet/ACE",
                DbmsVersion: "04.00.0000",
                VerificationLane: OleDbVerificationLane.DirectVtableConstructedModel);
        }
        catch
        {
            AbortConstruction();
            throw;
        }
    }

    public HostBinding Binding { get; }
    public OleDbProviderIdentity IdentityInfo { get; }
    public bool IsInitialized => _database is not null;
    public OleDbOpenDatabase? Database => _database;
    public string? LastRefusalReason { get; private set; }

    public static int CreateOwn(HostBinding binding, nint outer, in Guid iid, nint* result) =>
        CreateCore(binding, OwnClsid, OwnProgId, outer, iid, result);

    public static int CreateCompatibility(HostBinding binding, nint outer, in Guid iid, nint* result) =>
        CreateCore(binding, CompatibilityClsid, CompatibilityProgId, outer, iid, result);

    private static int CreateCore(HostBinding binding, Guid clsid, string progId, nint outer, in Guid iid, nint* result)
    {
        if (result is null)
        {
            return HResults.E_POINTER;
        }
        *result = 0;
        if (outer != 0)
        {
            // r-q2-ado-misc/ole-act-datasource-routes steps 6–9: outer + IUnknown succeeds (S_OK);
            // outer + non-IUnknown (IDBInitialize / IDispatch) returns DB_E_NOAGGREGATION (0x80040E22).
            if (iid != ComIids.IUnknown)
            {
                return OleDbHResults.DB_E_NOAGGREGATION;
            }
            return new OleDbDataSourceObject(binding, clsid, progId).Aggregate(outer, iid, result);
        }
        return new OleDbDataSourceObject(binding, clsid, progId).Publish(iid, result);
    }

    protected override int HeadFor(in Guid iid)
    {
        if (iid == OleDbIids.IDBInitialize) return 0;
        if (iid == OleDbIids.IDBProperties) return 1;
        if (iid == OleDbIids.IDBCreateSession) return 2;
        if (iid == OleDbIids.IPersist) return 3;
        return -1;
    }

    internal void RegisterSession() => Interlocked.Increment(ref _activeSessions);

    internal void UnregisterSession() => Interlocked.Decrement(ref _activeSessions);

    private int InitializeCore()
    {
        LastRefusalReason = null;
        if (_database is not null)
        {
            return OleDbHResults.DB_E_ALREADYINITIALIZED;
        }

        // r-oledb-odbc/error-open-failures (fb, fc): missing or empty Data Source -> DB_SEC_E_AUTH_FAILED (0x80040E4D).
        if (string.IsNullOrWhiteSpace(_properties.DataSourcePath))
        {
            return OleDbHResults.DB_SEC_E_AUTH_FAILED;
        }

        // MDB user-level security is excluded (README; r-oledb-odbc/error-open-failures ff): only blank or "Admin" admitted.
        if (!string.IsNullOrEmpty(_properties.UserId) && !string.Equals(_properties.UserId, "Admin", StringComparison.OrdinalIgnoreCase))
        {
            LastRefusalReason = "NotModelled.OleDbWorkgroupSecurity";
            return OleDbHResults.DB_SEC_E_AUTH_FAILED;
        }

        // r-oledb-odbc/error-open-failures (fd, fe): external ISAM Extended Properties (Excel/Text) are not Access files -> E_FAIL.
        if (!string.IsNullOrWhiteSpace(_properties.ProviderString))
        {
            LastRefusalReason = "NotModelled.OleDbExtendedProperties";
            return OleDbHResults.E_FAIL;
        }

        // r-oledb-odbc/prop-modes: modes 2, 5, 11, 15 fail Open with DB_E_ERRORSOCCURRED (0x80040E21).
        if (!OleDbDataSourceProperties.IsSupportedOpenMode(_properties.Mode))
        {
            return OleDbHResults.DB_E_ERRORSOCCURRED;
        }

        // r-oledb-odbc/error-open-failures (ff): non-empty User Password for default Admin against unsecured database -> 0x80040E4D.
        if (!string.IsNullOrEmpty(_properties.Password))
        {
            return OleDbHResults.DB_SEC_E_AUTH_FAILED;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(_properties.DataSourcePath);
        }
        catch (Exception)
        {
            return OleDbHResults.E_FAIL;
        }

        if (!File.Exists(fullPath))
        {
            // r-oledb-odbc/error-open-failures (fa): absent file -> E_FAIL (0x80004005).
            return OleDbHResults.E_FAIL;
        }

        if (SessionFile.OpenReader(fullPath, out _) is not { } file)
        {
            return OleDbHResults.E_FAIL;
        }

        bool kept = false;
        EncryptedDatabaseFile? encryptedFile = null;
        try
        {
            byte[] headerBytes = new byte[4096];
            if (file.GetExtent() < (ulong)headerBytes.Length || file.ReadAt(0, headerBytes).Status != TransferStatus.Complete)
            {
                return OleDbHResults.E_FAIL;
            }

            ProfileRefusal refusal = ProfileSelector.Select(headerBytes, out FileProfile? profile);
            if (profile is null)
            {
                LastRefusalReason = $"NotModelled.OleDbFileProfile({refusal})";
                return OleDbHResults.E_FAIL;
            }

            FormatDescriptor format = profile.Descriptor;
            string dbPwd = _properties.DatabasePassword;
            if (!DatabaseProtection.TryAuthenticate(headerBytes, dbPwd, out DatabaseProtectionInfo? protInfo, out IFormatPageCipher cipher, out _, format))
            {
                if (protInfo?.Kind == DatabaseProtectionKind.UnsupportedProvider)
                {
                    LastRefusalReason = "NotModelled.UnsupportedCryptoProvider";
                    return OleDbHResults.E_FAIL;
                }
                return OleDbHResults.DB_SEC_E_AUTH_FAILED;
            }

            DatabaseHeader header = DatabaseHeader.Decode(headerBytes, format);
            ulong pageCount = file.GetExtent() / (ulong)format.PageSize;
            PageCache cache = file.CreateCache(format.PageSize, DefaultCachePages, locks: null, cipher, out encryptedFile);
            CatalogSnapshot? catalog = CatalogBootstrap.Open(cache, format, pageCount, out _, readProperties: true);
            if (catalog is null)
            {
                return OleDbHResults.E_FAIL;
            }

            // r-oledb-odbc/prop-jet-options: Engine Type reads back 6 for ACCDB, 5 for Jet 4 MDB regardless of requested Engine Type.
            _properties.EffectiveEngineType = profile.Format == FileFormat.Jet4 ? 5 : 6;
            _database = new OleDbOpenDatabase(fullPath, file, encryptedFile, cache, profile, header, pageCount, catalog);
            kept = true;
            return HResults.S_OK;
        }
        finally
        {
            if (!kept)
            {
                encryptedFile?.Dispose();
                file.Dispose();
            }
        }
    }

    private int UninitializeCore()
    {
        if (_database is null)
        {
            return HResults.S_OK;
        }
        if (Volatile.Read(ref _activeSessions) > 0)
        {
            return OleDbHResults.DB_E_OBJECTOPEN;
        }
        _database.Dispose();
        _database = null;
        _properties.EffectiveEngineType = 0;
        return HResults.S_OK;
    }

    private int CreateSessionCore(nint outer, in Guid iid, nint* sessionOut)
    {
        if (sessionOut is null)
        {
            return HResults.E_INVALIDARG;
        }
        *sessionOut = 0;
        if (_database is null)
        {
            return HResults.E_UNEXPECTED;
        }
        return OleDbSessionObject.Create(this, outer, iid, sessionOut);
    }

    protected override void OnFinalRelease()
    {
        _database?.Dispose();
        _database = null;
    }

    // --- Hand-laid-out x64 COM vtables (AOT-clean) ---

    private static nint BuildDbInitializeVtable()
    {
        nint* table = (nint*)NativeMemory.AllocZeroed(5, (nuint)sizeof(nint));
        table[0] = DualEntries.QueryInterfaceEntry;
        table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
        table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
        table[3] = (nint)(delegate* unmanaged<nint, int>)&InitializeEntry;
        table[4] = (nint)(delegate* unmanaged<nint, int>)&UninitializeEntry;
        return (nint)table;
    }

    private static nint BuildDbPropertiesVtable()
    {
        nint* table = (nint*)NativeMemory.AllocZeroed(6, (nuint)sizeof(nint));
        table[0] = DualEntries.QueryInterfaceEntry;
        table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
        table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
        table[3] = (nint)(delegate* unmanaged<nint, uint, DbPropIdSet*, uint*, DbPropSet**, int>)&GetPropertiesEntry;
        table[4] = (nint)(delegate* unmanaged<nint, uint, DbPropIdSet*, uint*, DbPropInfoSet**, char**, int>)&GetPropertyInfoEntry;
        table[5] = (nint)(delegate* unmanaged<nint, uint, DbPropSet*, int>)&SetPropertiesEntry;
        return (nint)table;
    }

    private static nint BuildDbCreateSessionVtable()
    {
        nint* table = (nint*)NativeMemory.AllocZeroed(4, (nuint)sizeof(nint));
        table[0] = DualEntries.QueryInterfaceEntry;
        table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
        table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
        table[3] = (nint)(delegate* unmanaged<nint, nint, Guid*, nint*, int>)&CreateSessionEntry;
        return (nint)table;
    }

    private static nint BuildPersistVtable()
    {
        nint* table = (nint*)NativeMemory.AllocZeroed(4, (nuint)sizeof(nint));
        table[0] = DualEntries.QueryInterfaceEntry;
        table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
        table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
        table[3] = (nint)(delegate* unmanaged<nint, Guid*, int>)&GetClassIdEntry;
        return (nint)table;
    }

    [UnmanagedCallersOnly]
    private static int InitializeEntry(nint self)
    {
        try
        {
            return Recover<OleDbDataSourceObject>(self).InitializeCore();
        }
        catch (Exception)
        {
            return HResults.E_UNEXPECTED;
        }
    }

    [UnmanagedCallersOnly]
    private static int UninitializeEntry(nint self)
    {
        try
        {
            return Recover<OleDbDataSourceObject>(self).UninitializeCore();
        }
        catch (Exception)
        {
            return HResults.E_UNEXPECTED;
        }
    }

    [UnmanagedCallersOnly]
    private static int GetPropertiesEntry(nint self, uint idSetCount, DbPropIdSet* idSets, uint* outSetCount, DbPropSet** outSets)
    {
        try
        {
            OleDbDataSourceObject dso = Recover<OleDbDataSourceObject>(self);
            return dso._properties.GetProperties(idSetCount, idSets, outSetCount, outSets, dso.IsInitialized, dso.IdentityInfo);
        }
        catch (Exception)
        {
            return HResults.E_UNEXPECTED;
        }
    }

    [UnmanagedCallersOnly]
    private static int GetPropertyInfoEntry(nint self, uint idSetCount, DbPropIdSet* idSets, uint* outInfoSetCount, DbPropInfoSet** outInfoSets, char** outDescBuffer)
    {
        try
        {
            _ = Recover<OleDbDataSourceObject>(self);
            return OleDbDataSourceProperties.GetPropertyInfo(idSetCount, idSets, outInfoSetCount, outInfoSets, outDescBuffer);
        }
        catch (Exception)
        {
            return HResults.E_UNEXPECTED;
        }
    }

    [UnmanagedCallersOnly]
    private static int SetPropertiesEntry(nint self, uint setCount, DbPropSet* sets)
    {
        try
        {
            OleDbDataSourceObject dso = Recover<OleDbDataSourceObject>(self);
            return dso._properties.SetProperties(setCount, sets, dso.IsInitialized);
        }
        catch (Exception)
        {
            return HResults.E_UNEXPECTED;
        }
    }

    [UnmanagedCallersOnly]
    private static int CreateSessionEntry(nint self, nint outer, Guid* iid, nint* sessionOut)
    {
        if (iid is null || sessionOut is null)
        {
            if (sessionOut is not null) *sessionOut = 0;
            return HResults.E_INVALIDARG;
        }
        try
        {
            return Recover<OleDbDataSourceObject>(self).CreateSessionCore(outer, *iid, sessionOut);
        }
        catch (Exception)
        {
            *sessionOut = 0;
            return HResults.E_UNEXPECTED;
        }
    }

    [UnmanagedCallersOnly]
    private static int GetClassIdEntry(nint self, Guid* clsidOut)
    {
        if (clsidOut is null)
        {
            return HResults.E_POINTER;
        }
        try
        {
            *clsidOut = Recover<OleDbDataSourceObject>(self).IdentityInfo.Clsid;
            return HResults.S_OK;
        }
        catch (Exception)
        {
            return HResults.E_UNEXPECTED;
        }
    }
}
