using System.Runtime.InteropServices;
using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Values;

namespace CalcDb.Com.OleDb;

/// <summary>
/// OLE DB Session object (W-L5/factory-rowset, <c>mzxs</c>; II-14 §27; R-OLEDB-1 <c>OLE-ACT</c>, <c>OLE-PROP</c>).
/// Implements <c>IOpenRowset</c>, <c>ISessionProperties</c>, and <c>IGetDataSource</c>.
/// Cleanly refuses <c>IDBCreateCommand</c> and <c>ITransactionLocal</c> (<c>E_NOINTERFACE</c>) as explicit seams
/// reserved for <c>W-L5/commands-updates-consumers</c> (<c>wqqp</c>).
/// </summary>
internal sealed unsafe class OleDbSessionObject : ComObject
{
    private static readonly nint OpenRowsetVtable = BuildOpenRowsetVtable();
    private static readonly nint SessionPropertiesVtable = BuildSessionPropertiesVtable();
    private static readonly nint GetDataSourceVtable = BuildGetDataSourceVtable();

    private readonly OleDbDataSourceObject _dataSource;
    private int _autoCommitIsolationLevel = OleDbConstants.ISOLATIONLEVEL_READCOMMITTED;

    private OleDbSessionObject(OleDbDataSourceObject dataSource)
        : base(OpenRowsetVtable, SessionPropertiesVtable, GetDataSourceVtable)
    {
        bool addedRef = false;
        try
        {
            _dataSource = dataSource;
            _dataSource.AddRef();
            addedRef = true;
            _dataSource.RegisterSession();
        }
        catch
        {
            if (addedRef)
            {
                _dataSource!.Release();
            }
            AbortConstruction();
            throw;
        }
    }

    public OleDbDataSourceObject DataSource => _dataSource;

    public static int Create(OleDbDataSourceObject dataSource, nint outer, in Guid iid, nint* result)
    {
        if (result is null)
        {
            return HResults.E_POINTER;
        }
        *result = 0;
        if (outer != 0)
        {
            if (iid != ComIids.IUnknown)
            {
                return OleDbHResults.DB_E_NOAGGREGATION;
            }
            return new OleDbSessionObject(dataSource).Aggregate(outer, iid, result);
        }
        return new OleDbSessionObject(dataSource).Publish(iid, result);
    }

    protected override int HeadFor(in Guid iid)
    {
        if (iid == OleDbIids.IOpenRowset) return 0;
        if (iid == OleDbIids.ISessionProperties) return 1;
        if (iid == OleDbIids.IGetDataSource) return 2;
        // IDBCreateCommand and ITransactionLocal intentionally return -1 (E_NOINTERFACE) until W-L5/commands-updates-consumers (wqqp).
        return -1;
    }

    protected override void OnFinalRelease()
    {
        _dataSource.UnregisterSession();
        _dataSource.Release();
    }

    private int OpenRowsetCore(
        nint outer,
        DbId* tableId,
        DbId* indexId,
        in Guid iid,
        uint propSetCount,
        DbPropSet* propSets,
        nint* rowsetOut)
    {
        if (rowsetOut is not null)
        {
            *rowsetOut = 0;
        }

        if (tableId is null)
        {
            return HResults.E_INVALIDARG;
        }

        // Index-only rowsets (pIndexID != null) are not modelled in W-L5/factory-rowset; refuse cleanly.
        if (indexId is not null)
        {
            return OleDbHResults.DB_E_NOTSUPPORTED;
        }

        if (outer != 0 && iid != ComIids.IUnknown)
        {
            return OleDbHResults.DB_E_NOAGGREGATION;
        }

        // Check requested interface support before negotiating/opening when clearly unsupported (II-14 §27).
        bool isSupportedRowsetIid =
            iid == ComIids.IUnknown
            || iid == OleDbIids.IRowset
            || iid == OleDbIids.IRowsetInfo
            || iid == OleDbIids.IAccessor
            || iid == OleDbIids.IColumnsInfo
            || iid == OleDbIids.IRowsetLocate;

        if (!isSupportedRowsetIid)
        {
            return HResults.E_NOINTERFACE;
        }

        string? tableName = tableId->TryReadName();
        if (string.IsNullOrWhiteSpace(tableName))
        {
            return OleDbHResults.DB_E_NOTABLE;
        }

        OleDbOpenDatabase? db = _dataSource.Database;
        if (db is null)
        {
            return HResults.E_UNEXPECTED;
        }

        if (!db.TryResolveTable(tableName, out CatalogEntry? entry, out TableDefinition? definition, out _) || entry is null || definition is null)
        {
            return OleDbHResults.DB_E_NOTABLE;
        }

        int propHr = OleDbRowsetProperties.Negotiate(iid, propSetCount, propSets, out OleDbRowsetProperties effectiveProps);
        if (propHr < 0)
        {
            return propHr;
        }

        // Double-check QueryInterface agreement (OLE-PROP): if IRowsetLocate was requested and could not be enabled.
        if (iid == OleDbIids.IRowsetLocate && !effectiveProps.IRowsetLocate)
        {
            return HResults.E_NOINTERFACE;
        }

        // Open real CalcDb.Isam TableCursor over shared storage/catalog (never DAO or ADO).
        TableCursor? fetchCursor = TableCursor.Open(db.Source, db.Format, definition, db.PageCount, (ulong)entry.Id, out _);
        if (fetchCursor is null)
        {
            return OleDbHResults.E_FAIL;
        }

        TableCursor? readCursor = fetchCursor.Clone(out _);
        if (readCursor is null)
        {
            fetchCursor.Dispose();
            return OleDbHResults.E_FAIL;
        }

        // Caller may pass ppRowset == null to validate table + properties without retaining an object (OLE DB spec).
        if (rowsetOut is null)
        {
            readCursor.Dispose();
            fetchCursor.Dispose();
            return propHr;
        }

        int createHr = OleDbRowsetObject.Create(this, db, definition, fetchCursor, readCursor, effectiveProps, outer, iid, rowsetOut);
        if (createHr < 0)
        {
            return createHr;
        }

        return propHr; // S_OK or DB_S_ERRORSOCCURRED (optional property warnings preserved)
    }

    private int GetSessionPropertiesCore(uint idSetCount, DbPropIdSet* idSets, uint* outSetCount, DbPropSet** outSets)
    {
        if (outSetCount is null || outSets is null)
        {
            return HResults.E_INVALIDARG;
        }
        *outSetCount = 0;
        *outSets = null;
        if (idSetCount > 0 && idSets is null)
        {
            return HResults.E_INVALIDARG;
        }

        var requests = new List<(Guid SetGuid, uint[] Ids)>();
        if (idSetCount == 0)
        {
            requests.Add((OleDbPropSetGuids.Session, [OleDbPropIds.SessAutoCommitIsoLevels]));
        }
        else
        {
            for (uint i = 0; i < idSetCount; i++)
            {
                ref DbPropIdSet req = ref idSets[i];
                if (req.PropertyIdCount > 0 && req.PropertyIds is null)
                {
                    return HResults.E_INVALIDARG;
                }
                if (req.PropertySetGuid == OleDbPropSetGuids.SessionAll || (req.PropertySetGuid == OleDbPropSetGuids.Session && req.PropertyIdCount == 0))
                {
                    requests.Add((OleDbPropSetGuids.Session, [OleDbPropIds.SessAutoCommitIsoLevels]));
                }
                else
                {
                    uint[] ids = new uint[req.PropertyIdCount];
                    for (uint j = 0; j < req.PropertyIdCount; j++)
                    {
                        ids[j] = req.PropertyIds[j];
                    }
                    requests.Add((req.PropertySetGuid, ids));
                }
            }
        }

        DbPropSet* resultSets = OleDbTaskMem.AllocZeroed<DbPropSet>((nuint)requests.Count);
        if (requests.Count > 0 && resultSets is null)
        {
            return OleDbHResults.E_OUTOFMEMORY;
        }

        int total = 0;
        int succeeded = 0;
        bool anyUnknownSet = false;
        try
        {
            for (int s = 0; s < requests.Count; s++)
            {
                (Guid setGuid, uint[] ids) = requests[s];
                resultSets[s].PropertySetGuid = setGuid;
                resultSets[s].PropertyCount = (uint)ids.Length;
                if (ids.Length == 0)
                {
                    if (setGuid != OleDbPropSetGuids.Session)
                    {
                        anyUnknownSet = true;
                    }
                    continue;
                }
                DbProp* props = OleDbTaskMem.AllocZeroed<DbProp>((nuint)ids.Length);
                if (props is null)
                {
                    OleDbTaskMem.FreePropSets((uint)requests.Count, resultSets);
                    return OleDbHResults.E_OUTOFMEMORY;
                }
                resultSets[s].Properties = props;

                for (int p = 0; p < ids.Length; p++)
                {
                    total++;
                    props[p].PropertyId = ids[p];
                    props[p].Options = OleDbConstants.DBPROPOPTIONS_REQUIRED;
                    if (setGuid == OleDbPropSetGuids.Session && ids[p] == OleDbPropIds.SessAutoCommitIsoLevels)
                    {
                        props[p].Value = OleDbVariantHelper.FromI4(_autoCommitIsolationLevel);
                        props[p].Status = OleDbConstants.DBPROPSTATUS_OK;
                        succeeded++;
                    }
                    else
                    {
                        props[p].Status = OleDbConstants.DBPROPSTATUS_NOTSUPPORTED;
                    }
                }
            }
        }
        catch
        {
            OleDbTaskMem.FreePropSets((uint)requests.Count, resultSets);
            throw;
        }

        *outSetCount = (uint)requests.Count;
        *outSets = resultSets;
        if (!anyUnknownSet && (total == 0 || succeeded == total))
        {
            return HResults.S_OK;
        }
        return succeeded > 0 ? OleDbHResults.DB_S_ERRORSOCCURRED : OleDbHResults.DB_E_ERRORSOCCURRED;
    }

    private int SetSessionPropertiesCore(uint setCount, DbPropSet* sets)
    {
        if (setCount == 0)
        {
            return HResults.S_OK;
        }
        if (sets is null)
        {
            return HResults.E_INVALIDARG;
        }

        int total = 0;
        int succeeded = 0;
        int requiredFailures = 0;
        int optionalFailures = 0;

        for (uint s = 0; s < setCount; s++)
        {
            ref DbPropSet set = ref sets[s];
            if (set.PropertyCount > 0 && set.Properties is null)
            {
                return HResults.E_INVALIDARG;
            }
            for (uint p = 0; p < set.PropertyCount; p++)
            {
                total++;
                ref DbProp prop = ref set.Properties[p];
                if (prop.Options is not (OleDbConstants.DBPROPOPTIONS_REQUIRED or OleDbConstants.DBPROPOPTIONS_OPTIONAL))
                {
                    prop.Status = OleDbConstants.DBPROPSTATUS_BADOPTION;
                    requiredFailures++;
                    continue;
                }

                uint status;
                if (set.PropertySetGuid == OleDbPropSetGuids.Session && prop.PropertyId == OleDbPropIds.SessAutoCommitIsoLevels)
                {
                    if (!OleDbVariantHelper.TryGetI4(prop.Value, out int iso))
                    {
                        status = OleDbConstants.DBPROPSTATUS_BADVALUE;
                    }
                    else if (iso == OleDbConstants.ISOLATIONLEVEL_READCOMMITTED)
                    {
                        _autoCommitIsolationLevel = iso;
                        status = OleDbConstants.DBPROPSTATUS_OK;
                    }
                    else
                    {
                        status = OleDbConstants.DBPROPSTATUS_BADVALUE;
                    }
                }
                else
                {
                    status = OleDbConstants.DBPROPSTATUS_NOTSUPPORTED;
                }

                prop.Status = status;
                if (status == OleDbConstants.DBPROPSTATUS_OK)
                {
                    succeeded++;
                }
                else if (prop.Options == OleDbConstants.DBPROPOPTIONS_REQUIRED)
                {
                    requiredFailures++;
                }
                else
                {
                    optionalFailures++;
                }
            }
        }

        if (total == 0 || (requiredFailures == 0 && optionalFailures == 0))
        {
            return HResults.S_OK;
        }
        if (requiredFailures > 0 || succeeded == 0)
        {
            return OleDbHResults.DB_E_ERRORSOCCURRED;
        }
        return OleDbHResults.DB_S_ERRORSOCCURRED;
    }

    // --- Hand-laid-out x64 COM vtables ---

    private static nint BuildOpenRowsetVtable()
    {
        nint* table = (nint*)NativeMemory.AllocZeroed(4, (nuint)sizeof(nint));
        table[0] = DualEntries.QueryInterfaceEntry;
        table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
        table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
        table[3] = (nint)(delegate* unmanaged<nint, nint, DbId*, DbId*, Guid*, uint, DbPropSet*, nint*, int>)&OpenRowsetEntry;
        return (nint)table;
    }

    private static nint BuildSessionPropertiesVtable()
    {
        nint* table = (nint*)NativeMemory.AllocZeroed(5, (nuint)sizeof(nint));
        table[0] = DualEntries.QueryInterfaceEntry;
        table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
        table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
        table[3] = (nint)(delegate* unmanaged<nint, uint, DbPropIdSet*, uint*, DbPropSet**, int>)&GetPropertiesEntry;
        table[4] = (nint)(delegate* unmanaged<nint, uint, DbPropSet*, int>)&SetPropertiesEntry;
        return (nint)table;
    }

    private static nint BuildGetDataSourceVtable()
    {
        nint* table = (nint*)NativeMemory.AllocZeroed(4, (nuint)sizeof(nint));
        table[0] = DualEntries.QueryInterfaceEntry;
        table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
        table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
        table[3] = (nint)(delegate* unmanaged<nint, Guid*, nint*, int>)&GetDataSourceEntry;
        return (nint)table;
    }

    [UnmanagedCallersOnly]
    private static int OpenRowsetEntry(
        nint self,
        nint outer,
        DbId* tableId,
        DbId* indexId,
        Guid* iid,
        uint propSetCount,
        DbPropSet* propSets,
        nint* rowsetOut)
    {
        if (iid is null)
        {
            if (rowsetOut is not null) *rowsetOut = 0;
            return HResults.E_INVALIDARG;
        }
        try
        {
            return Recover<OleDbSessionObject>(self).OpenRowsetCore(outer, tableId, indexId, *iid, propSetCount, propSets, rowsetOut);
        }
        catch (Exception)
        {
            if (rowsetOut is not null) *rowsetOut = 0;
            return HResults.E_UNEXPECTED;
        }
    }

    [UnmanagedCallersOnly]
    private static int GetPropertiesEntry(nint self, uint idSetCount, DbPropIdSet* idSets, uint* outSetCount, DbPropSet** outSets)
    {
        try
        {
            return Recover<OleDbSessionObject>(self).GetSessionPropertiesCore(idSetCount, idSets, outSetCount, outSets);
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
            return Recover<OleDbSessionObject>(self).SetSessionPropertiesCore(setCount, sets);
        }
        catch (Exception)
        {
            return HResults.E_UNEXPECTED;
        }
    }

    [UnmanagedCallersOnly]
    private static int GetDataSourceEntry(nint self, Guid* iid, nint* dataSourceOut)
    {
        if (iid is null || dataSourceOut is null)
        {
            if (dataSourceOut is not null) *dataSourceOut = 0;
            return HResults.E_INVALIDARG;
        }
        try
        {
            return Recover<OleDbSessionObject>(self)._dataSource.QueryInterface(*iid, dataSourceOut);
        }
        catch (Exception)
        {
            *dataSourceOut = 0;
            return HResults.E_UNEXPECTED;
        }
    }
}
