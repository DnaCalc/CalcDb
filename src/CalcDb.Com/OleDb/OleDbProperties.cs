using System.Runtime.InteropServices;
using CalcDb.Com.Com;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.OleDb;

/// <summary>
/// Helpers for reading/writing <see cref="NativeVariant"/> cells inside OLE DB <see cref="DbProp"/> structures
/// without reflection or dynamic COM wrappers (AOT-clean; W-L5/factory-rowset, <c>OLE-PROP</c>).
/// </summary>
internal static unsafe class OleDbVariantHelper
{
    public static NativeVariant FromBool(bool value)
    {
        NativeVariant v = default;
        v.Vt = (ushort)VarType.Bool;
        *(short*)&v.Int64 = value ? (short)-1 : (short)0;
        return v;
    }

    public static NativeVariant FromI4(int value)
    {
        NativeVariant v = default;
        v.Vt = (ushort)VarType.I4;
        *(int*)&v.Int64 = value;
        return v;
    }

    public static NativeVariant FromI2(short value)
    {
        NativeVariant v = default;
        v.Vt = (ushort)VarType.I2;
        *(short*)&v.Int64 = value;
        return v;
    }

    public static NativeVariant FromBstr(string text)
    {
        NativeVariant v = default;
        v.Vt = (ushort)VarType.Bstr;
        v.Pointer = Bstrs.FromUnits(text.Length, text, static (dst, src) => src.AsSpan().CopyTo(dst));
        return v;
    }

    public static bool TryGetBool(in NativeVariant v, out bool value)
    {
        if (v.Vt == (ushort)VarType.Bool)
        {
            long raw = v.Int64;
            value = unchecked((short)raw) != 0;
            return true;
        }
        value = false;
        return false;
    }

    public static bool TryGetI4(in NativeVariant v, out int value)
    {
        switch ((VarType)v.Vt)
        {
            case VarType.I4:
                value = unchecked((int)v.Int64);
                return true;
            case VarType.I2:
                value = unchecked((short)v.Int64);
                return true;
            case VarType.UI1:
                value = unchecked((byte)v.Int64);
                return true;
            default:
                value = 0;
                return false;
        }
    }

    public static bool TryGetI2(in NativeVariant v, out short value)
    {
        switch ((VarType)v.Vt)
        {
            case VarType.I2:
                value = unchecked((short)v.Int64);
                return true;
            case VarType.I4 when unchecked((int)v.Int64) is >= short.MinValue and <= short.MaxValue:
                value = (short)unchecked((int)v.Int64);
                return true;
            default:
                value = 0;
                return false;
        }
    }

    public static bool TryGetBstr(in NativeVariant v, out string value)
    {
        if (v.Vt == (ushort)VarType.Bstr)
        {
            value = v.Pointer == 0 ? string.Empty : new string(Bstrs.Chars(v.Pointer));
            return true;
        }
        if (v.Vt == (ushort)VarType.Empty)
        {
            value = string.Empty;
            return true;
        }
        value = string.Empty;
        return false;
    }
}

/// <summary>
/// Data-source property store and negotiation (<c>DBPROPSET_DBINIT</c>, <c>DBPROPSET_JETOLEDB_DBINIT</c>,
/// <c>DBPROPSET_DATASOURCEINFO</c>; W-L5/factory-rowset, <c>OLE-PROP</c>, II-14 §27).
/// Records: <c>r-oledb-odbc/prop-connection-inventory</c>, <c>r-oledb-odbc/prop-modes</c>,
/// <c>r-oledb-odbc/prop-jet-options</c>, <c>r-oledb-odbc/error-open-failures</c>,
/// <c>r-oledb-odbc/act-provider-identity</c>.
/// </summary>
internal sealed unsafe class OleDbDataSourceProperties
{
    public string DataSourcePath { get; private set; } = string.Empty;
    public int Mode { get; private set; }
    public short Prompt { get; private set; } = 4; // DBPROMPT_NOPROMPT
    public string UserId { get; private set; } = "Admin";
    public string Password { get; private set; } = string.Empty;
    public string DatabasePassword { get; private set; } = string.Empty;
    public string ProviderString { get; private set; } = string.Empty;
    public bool PersistSensitiveAuthInfo { get; private set; }

    /// <summary>Effective engine type after Initialize: 6 for ACCDB, 5 for MDB (r-oledb-odbc/prop-jet-options), 0 before Initialize.</summary>
    public int EffectiveEngineType { get; set; }

    /// <summary>Requested Jet Engine Type before Initialize (e.g. 5 on an ACCDB is overridden to 6 after Initialize per r-oledb-odbc/prop-jet-options).</summary>
    public int RequestedEngineType { get; private set; }

    /// <summary>
    /// Validates <c>DBPROP_INIT_MODE</c> against the ACE mode matrix (<c>r-oledb-odbc/prop-modes</c>,
    /// <c>r-q41-create-session-counter/excl-open-ado-*</c>): Modes 0, 1, 3, 12, 13, 16, 17, 19 are admitted
    /// (Modes 12/13 open with exclusive lock semantics via <c>ComDatabaseSession</c> in <c>W-L5/commands-updates-consumers</c>);
    /// Modes 2, 5, 11, 15 fail Open with <c>DB_E_ERRORSOCCURRED</c> (0x80040E21).
    /// </summary>
    public static bool IsSupportedOpenMode(int mode) => mode is
        0
        or OleDbConstants.DB_MODE_READ // 1
        or OleDbConstants.DB_MODE_READWRITE // 3
        or OleDbConstants.DB_MODE_SHARE_EXCLUSIVE // 12
        or (OleDbConstants.DB_MODE_READ | OleDbConstants.DB_MODE_SHARE_EXCLUSIVE) // 13
        or OleDbConstants.DB_MODE_SHARE_DENY_NONE // 16
        or (OleDbConstants.DB_MODE_READ | OleDbConstants.DB_MODE_SHARE_DENY_NONE) // 17
        or (OleDbConstants.DB_MODE_READWRITE | OleDbConstants.DB_MODE_SHARE_DENY_NONE); // 19

    public int SetProperties(uint setCount, DbPropSet* sets, bool isInitialized)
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

                uint status = ApplySingleProperty(set.PropertySetGuid, in prop, isInitialized);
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

    private uint ApplySingleProperty(in Guid setGuid, in DbProp prop, bool isInitialized)
    {
        if (setGuid == OleDbPropSetGuids.DataSourceInfo)
        {
            return prop.PropertyId is OleDbPropIds.ProviderName or OleDbPropIds.ProviderOleDbVer or OleDbPropIds.DbmsName or OleDbPropIds.DbmsVer
                ? OleDbConstants.DBPROPSTATUS_NOTSETTABLE
                : OleDbConstants.DBPROPSTATUS_NOTSUPPORTED;
        }

        if (setGuid == OleDbPropSetGuids.DbInit)
        {
            bool known = prop.PropertyId is OleDbPropIds.InitDataSource or OleDbPropIds.InitMode or OleDbPropIds.InitPrompt
                or OleDbPropIds.InitProviderString or OleDbPropIds.AuthUserId or OleDbPropIds.AuthPassword
                or OleDbPropIds.AuthPersistSensitiveAuthInfo;
            if (!known)
            {
                return OleDbConstants.DBPROPSTATUS_NOTSUPPORTED;
            }
            if (isInitialized)
            {
                return OleDbConstants.DBPROPSTATUS_NOTSETTABLE;
            }
            switch (prop.PropertyId)
            {
                case OleDbPropIds.InitDataSource:
                    if (!OleDbVariantHelper.TryGetBstr(prop.Value, out string path))
                    {
                        return OleDbConstants.DBPROPSTATUS_BADVALUE;
                    }
                    DataSourcePath = path;
                    return OleDbConstants.DBPROPSTATUS_OK;

                case OleDbPropIds.InitMode:
                    if (!OleDbVariantHelper.TryGetI4(prop.Value, out int mode))
                    {
                        return OleDbConstants.DBPROPSTATUS_BADVALUE;
                    }
                    // Reject bit patterns outside the standard OLE DB DB_MODE_* mask (0x00..0x1F, oledb.h);
                    // keep valid DB_MODE_* bit combinations (including 2, 5, 11, 15) so Initialize can surface 0x80040E21.
                    if (mode < 0 || (mode & ~0x1F) != 0)
                    {
                        return OleDbConstants.DBPROPSTATUS_BADVALUE;
                    }
                    Mode = mode;
                    return OleDbConstants.DBPROPSTATUS_OK;

                case OleDbPropIds.InitPrompt:
                    if (!OleDbVariantHelper.TryGetI2(prop.Value, out short prompt) || prompt is < 1 or > 4)
                    {
                        return OleDbConstants.DBPROPSTATUS_BADVALUE;
                    }
                    Prompt = prompt;
                    return OleDbConstants.DBPROPSTATUS_OK;

                case OleDbPropIds.InitProviderString:
                    if (!OleDbVariantHelper.TryGetBstr(prop.Value, out string providerString))
                    {
                        return OleDbConstants.DBPROPSTATUS_BADVALUE;
                    }
                    ProviderString = providerString;
                    return OleDbConstants.DBPROPSTATUS_OK;

                case OleDbPropIds.AuthUserId:
                    if (!OleDbVariantHelper.TryGetBstr(prop.Value, out string userId))
                    {
                        return OleDbConstants.DBPROPSTATUS_BADVALUE;
                    }
                    UserId = userId;
                    return OleDbConstants.DBPROPSTATUS_OK;

                case OleDbPropIds.AuthPassword:
                    if (!OleDbVariantHelper.TryGetBstr(prop.Value, out string password))
                    {
                        return OleDbConstants.DBPROPSTATUS_BADVALUE;
                    }
                    Password = password;
                    return OleDbConstants.DBPROPSTATUS_OK;

                case OleDbPropIds.AuthPersistSensitiveAuthInfo:
                    if (!OleDbVariantHelper.TryGetBool(prop.Value, out bool persist))
                    {
                        return OleDbConstants.DBPROPSTATUS_BADVALUE;
                    }
                    PersistSensitiveAuthInfo = persist;
                    return OleDbConstants.DBPROPSTATUS_OK;
            }
        }

        if (setGuid == OleDbPropSetGuids.JetOleDbInit)
        {
            if (prop.PropertyId == OleDbPropIds.JetDatabasePassword)
            {
                if (isInitialized)
                {
                    return OleDbConstants.DBPROPSTATUS_NOTSETTABLE;
                }
                if (!OleDbVariantHelper.TryGetBstr(prop.Value, out string dbPwd))
                {
                    return OleDbConstants.DBPROPSTATUS_BADVALUE;
                }
                DatabasePassword = dbPwd;
                return OleDbConstants.DBPROPSTATUS_OK;
            }
            if (prop.PropertyId == OleDbPropIds.JetEngineType)
            {
                if (isInitialized)
                {
                    return OleDbConstants.DBPROPSTATUS_NOTSETTABLE;
                }
                if (!OleDbVariantHelper.TryGetI4(prop.Value, out int engineType) || engineType < 0)
                {
                    return OleDbConstants.DBPROPSTATUS_BADVALUE;
                }
                RequestedEngineType = engineType;
                return OleDbConstants.DBPROPSTATUS_OK;
            }
            return OleDbConstants.DBPROPSTATUS_NOTSUPPORTED;
        }

        return OleDbConstants.DBPROPSTATUS_NOTSUPPORTED;
    }

    public int GetProperties(
        uint idSetCount,
        DbPropIdSet* idSets,
        uint* outSetCount,
        DbPropSet** outSets,
        bool isInitialized,
        OleDbProviderIdentity identity)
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

        // Build requested property-set list (when idSetCount == 0, return all supported sets).
        var requests = new List<(Guid SetGuid, uint[]? PropIds)>();
        if (idSetCount == 0)
        {
            requests.Add((OleDbPropSetGuids.DbInit, null));
            requests.Add((OleDbPropSetGuids.JetOleDbInit, null));
            if (isInitialized)
            {
                requests.Add((OleDbPropSetGuids.DataSourceInfo, null));
            }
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
                if (req.PropertySetGuid == OleDbPropSetGuids.DbInitAll)
                {
                    requests.Add((OleDbPropSetGuids.DbInit, null));
                    requests.Add((OleDbPropSetGuids.JetOleDbInit, null));
                }
                else if (req.PropertySetGuid == OleDbPropSetGuids.DataSourceInfoAll)
                {
                    if (isInitialized)
                    {
                        requests.Add((OleDbPropSetGuids.DataSourceInfo, null));
                    }
                }
                else
                {
                    uint[]? ids = null;
                    if (req.PropertyIdCount > 0)
                    {
                        ids = new uint[req.PropertyIdCount];
                        for (uint j = 0; j < req.PropertyIdCount; j++)
                        {
                            ids[j] = req.PropertyIds[j];
                        }
                    }
                    requests.Add((req.PropertySetGuid, ids));
                }
            }
        }

        if (requests.Count == 0)
        {
            return HResults.S_OK;
        }

        DbPropSet* resultSets = OleDbTaskMem.AllocZeroed<DbPropSet>((nuint)requests.Count);
        if (resultSets is null)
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
                (Guid setGuid, uint[]? requestedIds) = requests[s];
                uint[] ids = requestedIds ?? DefaultIdsFor(setGuid, isInitialized);
                resultSets[s].PropertySetGuid = setGuid;
                resultSets[s].PropertyCount = (uint)ids.Length;
                if (ids.Length == 0)
                {
                    if (requestedIds is null && setGuid != OleDbPropSetGuids.DataSourceInfo)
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
                    if (TryReadProperty(setGuid, ids[p], isInitialized, identity, out NativeVariant val, out uint status))
                    {
                        props[p].Value = val;
                        props[p].Status = status;
                        if (status == OleDbConstants.DBPROPSTATUS_OK)
                        {
                            succeeded++;
                        }
                    }
                    else
                    {
                        props[p].Status = status;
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

    public static int GetPropertyInfo(
        uint idSetCount,
        DbPropIdSet* idSets,
        uint* outInfoSetCount,
        DbPropInfoSet** outInfoSets,
        char** outDescBuffer)
    {
        if (outInfoSetCount is null || outInfoSets is null)
        {
            return HResults.E_INVALIDARG;
        }
        *outInfoSetCount = 0;
        *outInfoSets = null;
        if (outDescBuffer is not null)
        {
            *outDescBuffer = null;
        }
        if (idSetCount > 0 && idSets is null)
        {
            return HResults.E_INVALIDARG;
        }

        ReadOnlySpan<(uint Id, uint Flags, ushort Vt, string Desc)> dbInitDefs =
        [
            (OleDbPropIds.InitDataSource, OleDbConstants.DBPROPFLAGS_DBINIT | OleDbConstants.DBPROPFLAGS_READ | OleDbConstants.DBPROPFLAGS_WRITE | OleDbConstants.DBPROPFLAGS_REQUIRED, (ushort)VarType.Bstr, "Data Source"),
            (OleDbPropIds.InitMode, OleDbConstants.DBPROPFLAGS_DBINIT | OleDbConstants.DBPROPFLAGS_READ | OleDbConstants.DBPROPFLAGS_WRITE, (ushort)VarType.I4, "Mode"),
            (OleDbPropIds.InitPrompt, OleDbConstants.DBPROPFLAGS_DBINIT | OleDbConstants.DBPROPFLAGS_READ | OleDbConstants.DBPROPFLAGS_WRITE, (ushort)VarType.I2, "Prompt"),
            (OleDbPropIds.InitProviderString, OleDbConstants.DBPROPFLAGS_DBINIT | OleDbConstants.DBPROPFLAGS_READ | OleDbConstants.DBPROPFLAGS_WRITE, (ushort)VarType.Bstr, "Extended Properties"),
            (OleDbPropIds.AuthUserId, OleDbConstants.DBPROPFLAGS_DBINIT | OleDbConstants.DBPROPFLAGS_READ | OleDbConstants.DBPROPFLAGS_WRITE, (ushort)VarType.Bstr, "User ID"),
            (OleDbPropIds.AuthPassword, OleDbConstants.DBPROPFLAGS_DBINIT | OleDbConstants.DBPROPFLAGS_READ | OleDbConstants.DBPROPFLAGS_WRITE, (ushort)VarType.Bstr, "Password"),
            (OleDbPropIds.AuthPersistSensitiveAuthInfo, OleDbConstants.DBPROPFLAGS_DBINIT | OleDbConstants.DBPROPFLAGS_READ | OleDbConstants.DBPROPFLAGS_WRITE, (ushort)VarType.Bool, "Persist Security Info"),
        ];

        ReadOnlySpan<(uint Id, uint Flags, ushort Vt, string Desc)> jetInitDefs =
        [
            (OleDbPropIds.JetDatabasePassword, OleDbConstants.DBPROPFLAGS_DBINIT | OleDbConstants.DBPROPFLAGS_READ | OleDbConstants.DBPROPFLAGS_WRITE, (ushort)VarType.Bstr, "Jet OLEDB:Database Password"),
            (OleDbPropIds.JetEngineType, OleDbConstants.DBPROPFLAGS_DBINIT | OleDbConstants.DBPROPFLAGS_READ | OleDbConstants.DBPROPFLAGS_WRITE, (ushort)VarType.I4, "Jet OLEDB:Engine Type"),
        ];

        ReadOnlySpan<(uint Id, uint Flags, ushort Vt, string Desc)> dsInfoDefs =
        [
            (OleDbPropIds.ProviderName, OleDbConstants.DBPROPFLAGS_DATASOURCEINFO | OleDbConstants.DBPROPFLAGS_READ, (ushort)VarType.Bstr, "Provider Name"),
            (OleDbPropIds.ProviderOleDbVer, OleDbConstants.DBPROPFLAGS_DATASOURCEINFO | OleDbConstants.DBPROPFLAGS_READ, (ushort)VarType.Bstr, "OLE DB Version"),
            (OleDbPropIds.DbmsName, OleDbConstants.DBPROPFLAGS_DATASOURCEINFO | OleDbConstants.DBPROPFLAGS_READ, (ushort)VarType.Bstr, "DBMS Name"),
            (OleDbPropIds.DbmsVer, OleDbConstants.DBPROPFLAGS_DATASOURCEINFO | OleDbConstants.DBPROPFLAGS_READ, (ushort)VarType.Bstr, "DBMS Version"),
        ];

        var selectedSets = new List<(Guid SetGuid, (uint Id, uint Flags, ushort Vt, string Desc)[] Items)>();
        bool anyMissing = false;
        int totalMatched = 0;

        if (idSetCount == 0)
        {
            selectedSets.Add((OleDbPropSetGuids.DbInit, dbInitDefs.ToArray()));
            selectedSets.Add((OleDbPropSetGuids.JetOleDbInit, jetInitDefs.ToArray()));
            selectedSets.Add((OleDbPropSetGuids.DataSourceInfo, dsInfoDefs.ToArray()));
            totalMatched = dbInitDefs.Length + jetInitDefs.Length + dsInfoDefs.Length;
        }
        else
        {
            for (uint i = 0; i < idSetCount; i++)
            {
                Guid g = idSets[i].PropertySetGuid;
                if (g == OleDbPropSetGuids.DbInitAll)
                {
                    selectedSets.Add((OleDbPropSetGuids.DbInit, dbInitDefs.ToArray()));
                    selectedSets.Add((OleDbPropSetGuids.JetOleDbInit, jetInitDefs.ToArray()));
                    totalMatched += dbInitDefs.Length + jetInitDefs.Length;
                    continue;
                }
                if (g == OleDbPropSetGuids.DataSourceInfoAll)
                {
                    selectedSets.Add((OleDbPropSetGuids.DataSourceInfo, dsInfoDefs.ToArray()));
                    totalMatched += dsInfoDefs.Length;
                    continue;
                }

                ReadOnlySpan<(uint Id, uint Flags, ushort Vt, string Desc)> pool =
                    g == OleDbPropSetGuids.DbInit ? dbInitDefs
                    : g == OleDbPropSetGuids.JetOleDbInit ? jetInitDefs
                    : g == OleDbPropSetGuids.DataSourceInfo ? dsInfoDefs
                    : default;

                if (idSets[i].PropertyIdCount == 0)
                {
                    if (pool.IsEmpty)
                    {
                        anyMissing = true;
                        selectedSets.Add((g, []));
                    }
                    else
                    {
                        selectedSets.Add((g, pool.ToArray()));
                        totalMatched += pool.Length;
                    }
                }
                else
                {
                    if (idSets[i].PropertyIds is null)
                    {
                        return HResults.E_INVALIDARG;
                    }
                    var items = new (uint Id, uint Flags, ushort Vt, string Desc)[idSets[i].PropertyIdCount];
                    for (uint j = 0; j < idSets[i].PropertyIdCount; j++)
                    {
                        uint wanted = idSets[i].PropertyIds[j];
                        bool found = false;
                        for (int k = 0; k < pool.Length; k++)
                        {
                            if (pool[k].Id == wanted)
                            {
                                items[j] = pool[k];
                                found = true;
                                totalMatched++;
                                break;
                            }
                        }
                        if (!found)
                        {
                            anyMissing = true;
                            items[j] = (wanted, OleDbConstants.DBPROPFLAGS_NOTSUPPORTED, 0, string.Empty);
                        }
                    }
                    selectedSets.Add((g, items));
                }
            }
        }

        // Pack all descriptions into a single CoTaskMemAlloc buffer when caller asked for ppDescBuffer.
        int totalChars = 0;
        if (outDescBuffer is not null)
        {
            foreach ((_, var items) in selectedSets)
            {
                foreach (var item in items)
                {
                    if (!string.IsNullOrEmpty(item.Desc))
                    {
                        totalChars += item.Desc.Length + 1;
                    }
                }
            }
        }

        char* descBuf = totalChars > 0 ? OleDbTaskMem.AllocZeroed<char>((nuint)totalChars) : null;
        if (totalChars > 0 && descBuf is null)
        {
            return OleDbHResults.E_OUTOFMEMORY;
        }

        DbPropInfoSet* result = OleDbTaskMem.AllocZeroed<DbPropInfoSet>((nuint)selectedSets.Count);
        if (selectedSets.Count > 0 && result is null)
        {
            OleDbTaskMem.CoTaskMemFree(descBuf);
            return OleDbHResults.E_OUTOFMEMORY;
        }

        int charCursor = 0;
        for (int s = 0; s < selectedSets.Count; s++)
        {
            result[s].PropertySetGuid = selectedSets[s].SetGuid;
            var items = selectedSets[s].Items;
            result[s].PropertyInfoCount = (uint)items.Length;
            if (items.Length == 0)
            {
                continue;
            }
            DbPropInfo* infos = OleDbTaskMem.AllocZeroed<DbPropInfo>((nuint)items.Length);
            if (infos is null)
            {
                OleDbTaskMem.FreePropInfoSets((uint)selectedSets.Count, result, descBuf);
                return OleDbHResults.E_OUTOFMEMORY;
            }
            result[s].PropertyInfos = infos;
            for (int p = 0; p < items.Length; p++)
            {
                infos[p].PropertyId = items[p].Id;
                infos[p].Flags = items[p].Flags;
                infos[p].VarType = items[p].Vt;
                if (descBuf is not null && !string.IsNullOrEmpty(items[p].Desc))
                {
                    infos[p].Description = descBuf + charCursor;
                    items[p].Desc.AsSpan().CopyTo(new Span<char>(descBuf + charCursor, items[p].Desc.Length));
                    descBuf[charCursor + items[p].Desc.Length] = '\0';
                    charCursor += items[p].Desc.Length + 1;
                }
            }
        }

        *outInfoSetCount = (uint)selectedSets.Count;
        *outInfoSets = result;
        if (outDescBuffer is not null)
        {
            *outDescBuffer = descBuf;
        }

        if (!anyMissing)
        {
            return HResults.S_OK;
        }
        return totalMatched > 0 ? OleDbHResults.DB_S_ERRORSOCCURRED : OleDbHResults.DB_E_ERRORSOCCURRED;
    }

    private static uint[] DefaultIdsFor(in Guid setGuid, bool isInitialized)
    {
        if (setGuid == OleDbPropSetGuids.DbInit)
        {
            return
            [
                OleDbPropIds.InitDataSource,
                OleDbPropIds.InitMode,
                OleDbPropIds.InitPrompt,
                OleDbPropIds.InitProviderString,
                OleDbPropIds.AuthUserId,
                OleDbPropIds.AuthPassword,
                OleDbPropIds.AuthPersistSensitiveAuthInfo,
            ];
        }
        if (setGuid == OleDbPropSetGuids.JetOleDbInit)
        {
            return [OleDbPropIds.JetDatabasePassword, OleDbPropIds.JetEngineType];
        }
        if (setGuid == OleDbPropSetGuids.DataSourceInfo && isInitialized)
        {
            return [OleDbPropIds.ProviderName, OleDbPropIds.ProviderOleDbVer, OleDbPropIds.DbmsName, OleDbPropIds.DbmsVer];
        }
        return [];
    }

    private bool TryReadProperty(
        in Guid setGuid,
        uint propId,
        bool isInitialized,
        OleDbProviderIdentity identity,
        out NativeVariant value,
        out uint status)
    {
        value = default;
        if (setGuid == OleDbPropSetGuids.DbInit)
        {
            switch (propId)
            {
                case OleDbPropIds.InitDataSource:
                    value = OleDbVariantHelper.FromBstr(DataSourcePath);
                    status = OleDbConstants.DBPROPSTATUS_OK;
                    return true;
                case OleDbPropIds.InitMode:
                    value = OleDbVariantHelper.FromI4(Mode);
                    status = OleDbConstants.DBPROPSTATUS_OK;
                    return true;
                case OleDbPropIds.InitPrompt:
                    value = OleDbVariantHelper.FromI2(Prompt);
                    status = OleDbConstants.DBPROPSTATUS_OK;
                    return true;
                case OleDbPropIds.InitProviderString:
                    value = OleDbVariantHelper.FromBstr(ProviderString);
                    status = OleDbConstants.DBPROPSTATUS_OK;
                    return true;
                case OleDbPropIds.AuthUserId:
                    value = OleDbVariantHelper.FromBstr(UserId);
                    status = OleDbConstants.DBPROPSTATUS_OK;
                    return true;
                case OleDbPropIds.AuthPassword:
                    value = OleDbVariantHelper.FromBstr(isInitialized && !PersistSensitiveAuthInfo ? string.Empty : Password);
                    status = OleDbConstants.DBPROPSTATUS_OK;
                    return true;
                case OleDbPropIds.AuthPersistSensitiveAuthInfo:
                    value = OleDbVariantHelper.FromBool(PersistSensitiveAuthInfo);
                    status = OleDbConstants.DBPROPSTATUS_OK;
                    return true;
            }
        }
        else if (setGuid == OleDbPropSetGuids.JetOleDbInit)
        {
            if (propId == OleDbPropIds.JetDatabasePassword)
            {
                value = OleDbVariantHelper.FromBstr(isInitialized && !PersistSensitiveAuthInfo ? string.Empty : DatabasePassword);
                status = OleDbConstants.DBPROPSTATUS_OK;
                return true;
            }
            if (propId == OleDbPropIds.JetEngineType)
            {
                value = OleDbVariantHelper.FromI4(isInitialized ? EffectiveEngineType : RequestedEngineType);
                status = OleDbConstants.DBPROPSTATUS_OK;
                return true;
            }
        }
        else if (setGuid == OleDbPropSetGuids.DataSourceInfo)
        {
            if (!isInitialized)
            {
                status = OleDbConstants.DBPROPSTATUS_NOTAVAILABLE;
                return false;
            }
            switch (propId)
            {
                case OleDbPropIds.ProviderName:
                    value = OleDbVariantHelper.FromBstr(identity.ProviderName);
                    status = OleDbConstants.DBPROPSTATUS_OK;
                    return true;
                case OleDbPropIds.ProviderOleDbVer:
                    value = OleDbVariantHelper.FromBstr(identity.OleDbVersion);
                    status = OleDbConstants.DBPROPSTATUS_OK;
                    return true;
                case OleDbPropIds.DbmsName:
                    value = OleDbVariantHelper.FromBstr(identity.DbmsName);
                    status = OleDbConstants.DBPROPSTATUS_OK;
                    return true;
                case OleDbPropIds.DbmsVer:
                    value = OleDbVariantHelper.FromBstr(identity.DbmsVersion);
                    status = OleDbConstants.DBPROPSTATUS_OK;
                    return true;
            }
        }

        status = OleDbConstants.DBPROPSTATUS_NOTSUPPORTED;
        return false;
    }
}

/// <summary>
/// Immutable negotiated rowset property policy (<c>DBPROPSET_ROWSET</c>; W-L5/factory-rowset &amp;
/// W-L5/commands-updates-consumers, <c>OLE-PROP</c>, II-14 §27).
/// Effective properties and <c>QueryInterface</c> support are guaranteed to agree: <c>IRowsetLocate</c>,
/// <c>IRowsetChange</c>, and <c>IRowsetUpdate</c> are exposed if and only if their effective properties are true.
/// Each rowset stores its accepted property <see cref="Generation"/> snapshot so subsequent command-property
/// edits never mutate an existing rowset.
/// </summary>
internal sealed unsafe class OleDbRowsetProperties
{
    public bool Bookmarks { get; init; }
    public bool IRowsetLocate { get; init; }
    public bool IRowsetChange { get; init; }
    public bool IRowsetUpdate { get; init; }
    public int Updatability { get; init; }
    public bool OwnInsert { get; init; }
    public bool OwnUpdateDelete { get; init; }
    public bool CommitPreserve { get; init; }
    public bool AbortPreserve { get; init; }
    public bool CanHoldRows { get; init; }
    public bool CanFetchBackwards { get; init; }
    public bool CanScrollBackwards { get; init; }
    public int MaxOpenRows { get; init; }
    public int MaxRows { get; init; }
    public long Generation { get; init; }
    /// <summary>True when <c>DBPROP_IRowsetLocate</c> or <c>DBPROP_BOOKMARKS</c> was explicitly set to <c>false</c> via <c>SetProperties</c>.</summary>
    public bool ExplicitLocateDisabled { get; init; }

    public static OleDbRowsetProperties Default { get; } = new();

    /// <summary>
    /// Negotiate requested <c>DBPROPSET_ROWSET</c> sets before creating a rowset (II-14 §27).
    /// When <paramref name="baseline"/> is supplied (e.g. incremental <c>ICommandProperties::SetProperties</c>),
    /// properties omitted from <paramref name="sets"/> inherit their current values from <paramref name="baseline"/>.
    /// Returns <see cref="HResults.S_OK"/>, <see cref="OleDbHResults.DB_S_ERRORSOCCURRED"/> (rowset still created;
    /// optional failures only), or <see cref="OleDbHResults.DB_E_ERRORSOCCURRED"/> (required failure; rowset refused).
    /// </summary>
    public static int Negotiate(
        in Guid requestedIid,
        uint setCount,
        DbPropSet* sets,
        out OleDbRowsetProperties effective,
        bool allowUpdates = true,
        long generation = 0,
        OleDbRowsetProperties? baseline = null)
    {
        effective = baseline ?? Default;
        if (setCount > 0 && sets is null)
        {
            return HResults.E_INVALIDARG;
        }

        bool? reqBookmarks = null;
        bool bookmarksRequired = false;
        bool? reqLocate = null;
        bool locateRequired = false;
        bool? reqChange = null;
        bool changeRequired = false;
        bool? reqUpdate = null;
        bool updateRequired = false;
        int? reqUpdatability = null;
        bool updatabilityRequired = false;
        bool? reqOwnInsert = null;
        bool? reqOwnUpdateDelete = null;
        bool? reqCommitPreserve = null;
        bool? reqAbortPreserve = null;
        bool? reqCanHoldRows = null;
        bool? reqCanFetchBackwards = null;
        bool fetchBackRequired = false;
        bool? reqCanScrollBackwards = null;
        bool scrollBackRequired = false;
        int maxOpenRows = baseline?.MaxOpenRows ?? 0;
        int maxRows = baseline?.MaxRows ?? 0;

        int requiredFailures = 0;
        int optionalFailures = 0;

        // Track all occurrences of interdependent properties so duplicate entries and conflicts update accurately.
        List<(uint Set, uint Prop)>? locatePropRefs = null;
        List<(uint Set, uint Prop)>? bookmarkPropRefs = null;
        List<(uint Set, uint Prop)>? changePropRefs = null;
        List<(uint Set, uint Prop)>? updatePropRefs = null;
        List<(uint Set, uint Prop)>? updatabilityPropRefs = null;
        List<(uint Set, uint Prop)>? fetchBackPropRefs = null;
        List<(uint Set, uint Prop)>? scrollBackPropRefs = null;

        for (uint s = 0; s < setCount; s++)
        {
            ref DbPropSet set = ref sets[s];
            if (set.PropertyCount > 0 && set.Properties is null)
            {
                return HResults.E_INVALIDARG;
            }
            for (uint p = 0; p < set.PropertyCount; p++)
            {
                ref DbProp prop = ref set.Properties[p];
                if (prop.Options is not (OleDbConstants.DBPROPOPTIONS_REQUIRED or OleDbConstants.DBPROPOPTIONS_OPTIONAL))
                {
                    prop.Status = OleDbConstants.DBPROPSTATUS_BADOPTION;
                    requiredFailures++;
                    continue;
                }
                bool isRequired = prop.Options == OleDbConstants.DBPROPOPTIONS_REQUIRED;

                if (set.PropertySetGuid != OleDbPropSetGuids.Rowset)
                {
                    prop.Status = OleDbConstants.DBPROPSTATUS_NOTSUPPORTED;
                    if (isRequired) requiredFailures++; else optionalFailures++;
                    continue;
                }

                uint status = EvaluateSingle(
                    prop.PropertyId,
                    in prop.Value,
                    isRequired,
                    allowUpdates,
                    s,
                    p,
                    ref reqBookmarks,
                    ref bookmarksRequired,
                    ref bookmarkPropRefs,
                    ref reqLocate,
                    ref locateRequired,
                    ref locatePropRefs,
                    ref reqChange,
                    ref changeRequired,
                    ref changePropRefs,
                    ref reqUpdate,
                    ref updateRequired,
                    ref updatePropRefs,
                    ref reqUpdatability,
                    ref updatabilityRequired,
                    ref updatabilityPropRefs,
                    ref reqOwnInsert,
                    ref reqOwnUpdateDelete,
                    ref reqCommitPreserve,
                    ref reqAbortPreserve,
                    ref reqCanHoldRows,
                    ref reqCanFetchBackwards,
                    ref fetchBackRequired,
                    ref fetchBackPropRefs,
                    ref reqCanScrollBackwards,
                    ref scrollBackRequired,
                    ref scrollBackPropRefs,
                    ref maxOpenRows,
                    ref maxRows);

                prop.Status = status;
                if (status != OleDbConstants.DBPROPSTATUS_OK)
                {
                    if (isRequired) requiredFailures++; else optionalFailures++;
                }
            }
        }

        // Resolve cross-property dependencies & conflicts (OLE-PROP):
        // 1. Requested interface IRowsetLocate implies DBPROP_IRowsetLocate = true unless explicitly forbidden.
        if (requestedIid == OleDbIids.IRowsetLocate)
        {
            if (reqLocate == false)
            {
                MarkConflicting(sets, locatePropRefs);
                if (locateRequired)
                {
                    requiredFailures++;
                }
                else
                {
                    optionalFailures++;
                    reqLocate = true;
                }
            }
            else
            {
                reqLocate = true;
                locateRequired = true;
            }
        }

        // 1b. Requested interface IRowsetChange / IRowsetUpdate implies corresponding DBPROP (if updates allowed).
        if (requestedIid == OleDbIids.IRowsetChange || requestedIid == OleDbIids.IRowsetUpdate)
        {
            if (!allowUpdates)
            {
                requiredFailures++;
            }
            else
            {
                if (reqChange == false)
                {
                    MarkConflicting(sets, changePropRefs);
                    if (changeRequired) requiredFailures++; else { optionalFailures++; reqChange = true; }
                }
                else
                {
                    reqChange = true;
                    changeRequired = true;
                }

                if (requestedIid == OleDbIids.IRowsetUpdate)
                {
                    if (reqUpdate == false)
                    {
                        MarkConflicting(sets, updatePropRefs);
                        if (updateRequired) requiredFailures++; else { optionalFailures++; reqUpdate = true; }
                    }
                    else
                    {
                        reqUpdate = true;
                        updateRequired = true;
                    }
                }
            }
        }

        // 2. IRowsetLocate = true requires Bookmarks = true (conflict if Bookmarks = false was also requested).
        bool finalLocate = reqLocate ?? (baseline?.IRowsetLocate ?? false);
        bool finalBookmarks = reqBookmarks ?? (baseline?.Bookmarks ?? false);
        if (finalLocate && reqBookmarks == false)
        {
            if (reqLocate is null)
            {
                // IRowsetLocate came only from baseline; turning off Bookmarks disables inherited IRowsetLocate cleanly.
                finalLocate = false;
            }
            else if (bookmarksRequired)
            {
                MarkConflicting(sets, locatePropRefs);
                if (locateRequired)
                {
                    MarkConflicting(sets, bookmarkPropRefs);
                    requiredFailures++;
                }
                else
                {
                    optionalFailures++;
                    finalLocate = false;
                }
            }
            else
            {
                MarkConflicting(sets, bookmarkPropRefs);
                optionalFailures++;
                finalBookmarks = true;
            }
        }
        else if (finalLocate)
        {
            finalBookmarks = true;
        }
        else if (finalBookmarks && reqLocate is null)
        {
            finalLocate = true;
        }

        // 3. IRowsetUpdate = true requires IRowsetChange = true, and Updatability != 0 implies IRowsetChange = true.
        bool finalUpdate = reqUpdate ?? (baseline?.IRowsetUpdate ?? false);
        bool finalChange = reqChange ?? (baseline?.IRowsetChange ?? false);
        if (finalUpdate && reqChange == false)
        {
            if (reqUpdate is null)
            {
                finalUpdate = false;
            }
            else if (changeRequired)
            {
                MarkConflicting(sets, updatePropRefs);
                if (updateRequired)
                {
                    MarkConflicting(sets, changePropRefs);
                    requiredFailures++;
                }
                else
                {
                    optionalFailures++;
                    finalUpdate = false;
                }
            }
            else
            {
                MarkConflicting(sets, changePropRefs);
                optionalFailures++;
                finalChange = true;
            }
        }
        else if (finalUpdate)
        {
            finalChange = true;
        }

        int inheritedUpdatability = baseline is not null && baseline.Updatability != 0
            ? baseline.Updatability
            : OleDbConstants.DBPROPVAL_UP_ALL;
        int finalUpdatability = reqUpdatability ?? (finalChange ? inheritedUpdatability : 0);
        if (reqUpdatability is > 0 && reqChange == false)
        {
            if (changeRequired)
            {
                MarkConflicting(sets, updatabilityPropRefs);
                if (updatabilityRequired)
                {
                    MarkConflicting(sets, changePropRefs);
                    requiredFailures++;
                }
                else
                {
                    optionalFailures++;
                    finalUpdatability = 0;
                }
            }
            else
            {
                MarkConflicting(sets, changePropRefs);
                optionalFailures++;
                finalChange = true;
            }
        }
        else if (reqUpdatability is > 0)
        {
            finalChange = true;
        }
        else if (finalChange && reqUpdatability == 0)
        {
            if (reqChange is null && reqUpdate is null)
            {
                finalChange = false;
                finalUpdate = false;
            }
            else if (updatabilityRequired)
            {
                MarkConflicting(sets, changePropRefs);
                MarkConflicting(sets, updatePropRefs);
                if (changeRequired || updateRequired)
                {
                    MarkConflicting(sets, updatabilityPropRefs);
                    requiredFailures++;
                }
                else
                {
                    optionalFailures++;
                    finalChange = false;
                    finalUpdate = false;
                }
            }
            else
            {
                MarkConflicting(sets, updatabilityPropRefs);
                optionalFailures++;
                finalUpdatability = OleDbConstants.DBPROPVAL_UP_ALL;
            }
        }

        // 4. CanFetchBackwards = true requires CanScrollBackwards = true (conflict if CanScrollBackwards = false was requested).
        bool finalFetchBack = reqCanFetchBackwards ?? (baseline?.CanFetchBackwards ?? false);
        bool finalScrollBack = reqCanScrollBackwards ?? (baseline?.CanScrollBackwards ?? false);
        if (finalFetchBack && reqCanScrollBackwards == false)
        {
            if (reqCanFetchBackwards is null)
            {
                finalFetchBack = false;
            }
            else if (scrollBackRequired)
            {
                MarkConflicting(sets, fetchBackPropRefs);
                if (fetchBackRequired)
                {
                    MarkConflicting(sets, scrollBackPropRefs);
                    requiredFailures++;
                }
                else
                {
                    optionalFailures++;
                    finalFetchBack = false;
                }
            }
            else
            {
                MarkConflicting(sets, scrollBackPropRefs);
                optionalFailures++;
                finalScrollBack = true;
            }
        }
        else if (finalFetchBack)
        {
            finalScrollBack = true;
        }

        if (requiredFailures > 0)
        {
            return OleDbHResults.DB_E_ERRORSOCCURRED;
        }

        bool explicitLocateDisabled = reqLocate == false || reqBookmarks == false
            ? !finalLocate
            : (reqLocate == true || reqBookmarks == true ? false : (baseline?.ExplicitLocateDisabled ?? false));

        effective = new OleDbRowsetProperties
        {
            Bookmarks = finalBookmarks,
            IRowsetLocate = finalLocate,
            IRowsetChange = finalChange,
            IRowsetUpdate = finalUpdate,
            Updatability = finalChange ? finalUpdatability : 0,
            OwnInsert = reqOwnInsert ?? (baseline is not null && baseline.IRowsetChange == finalChange ? baseline.OwnInsert : finalChange),
            OwnUpdateDelete = reqOwnUpdateDelete ?? (baseline is not null && baseline.IRowsetChange == finalChange ? baseline.OwnUpdateDelete : finalChange),
            CommitPreserve = reqCommitPreserve ?? (baseline?.CommitPreserve ?? false),
            AbortPreserve = reqAbortPreserve ?? (baseline?.AbortPreserve ?? false),
            CanHoldRows = reqCanHoldRows ?? (baseline?.CanHoldRows ?? false),
            CanFetchBackwards = finalFetchBack,
            CanScrollBackwards = finalScrollBack,
            MaxOpenRows = maxOpenRows,
            MaxRows = maxRows,
            Generation = generation,
            ExplicitLocateDisabled = explicitLocateDisabled,
        };

        return optionalFailures > 0 ? OleDbHResults.DB_S_ERRORSOCCURRED : HResults.S_OK;
    }

    public OleDbRowsetProperties WithReadOnlyOverride(long generation) => new()
    {
        Bookmarks = Bookmarks,
        IRowsetLocate = IRowsetLocate,
        IRowsetChange = false,
        IRowsetUpdate = false,
        Updatability = 0,
        OwnInsert = false,
        OwnUpdateDelete = false,
        CommitPreserve = CommitPreserve,
        AbortPreserve = AbortPreserve,
        CanHoldRows = CanHoldRows,
        CanFetchBackwards = CanFetchBackwards,
        CanScrollBackwards = CanScrollBackwards,
        MaxOpenRows = MaxOpenRows,
        MaxRows = MaxRows,
        Generation = generation,
        ExplicitLocateDisabled = ExplicitLocateDisabled,
    };

    public OleDbRowsetProperties WithLocateEnabled(long generation) => new()
    {
        Bookmarks = true,
        IRowsetLocate = true,
        IRowsetChange = IRowsetChange,
        IRowsetUpdate = IRowsetUpdate,
        Updatability = Updatability,
        OwnInsert = OwnInsert,
        OwnUpdateDelete = OwnUpdateDelete,
        CommitPreserve = CommitPreserve,
        AbortPreserve = AbortPreserve,
        CanHoldRows = CanHoldRows,
        CanFetchBackwards = CanFetchBackwards,
        CanScrollBackwards = CanScrollBackwards,
        MaxOpenRows = MaxOpenRows,
        MaxRows = MaxRows,
        Generation = generation,
        ExplicitLocateDisabled = false,
    };

    public OleDbRowsetProperties WithGeneration(long generation) => new()
    {
        Bookmarks = Bookmarks,
        IRowsetLocate = IRowsetLocate,
        IRowsetChange = IRowsetChange,
        IRowsetUpdate = IRowsetUpdate,
        Updatability = Updatability,
        OwnInsert = OwnInsert,
        OwnUpdateDelete = OwnUpdateDelete,
        CommitPreserve = CommitPreserve,
        AbortPreserve = AbortPreserve,
        CanHoldRows = CanHoldRows,
        CanFetchBackwards = CanFetchBackwards,
        CanScrollBackwards = CanScrollBackwards,
        MaxOpenRows = MaxOpenRows,
        MaxRows = MaxRows,
        Generation = generation,
        ExplicitLocateDisabled = ExplicitLocateDisabled,
    };

    private static void MarkConflicting(DbPropSet* sets, List<(uint Set, uint Prop)>? refs)
    {
        if (refs is null)
        {
            return;
        }
        foreach ((uint s, uint p) in refs)
        {
            sets[s].Properties[p].Status = OleDbConstants.DBPROPSTATUS_CONFLICTING;
        }
    }

    private static uint EvaluateSingle(
        uint propId,
        in NativeVariant val,
        bool isRequired,
        bool allowUpdates,
        uint setIndex,
        uint propIndex,
        ref bool? reqBookmarks,
        ref bool bookmarksRequired,
        ref List<(uint Set, uint Prop)>? bookmarkPropRefs,
        ref bool? reqLocate,
        ref bool locateRequired,
        ref List<(uint Set, uint Prop)>? locatePropRefs,
        ref bool? reqChange,
        ref bool changeRequired,
        ref List<(uint Set, uint Prop)>? changePropRefs,
        ref bool? reqUpdate,
        ref bool updateRequired,
        ref List<(uint Set, uint Prop)>? updatePropRefs,
        ref int? reqUpdatability,
        ref bool updatabilityRequired,
        ref List<(uint Set, uint Prop)>? updatabilityPropRefs,
        ref bool? reqOwnInsert,
        ref bool? reqOwnUpdateDelete,
        ref bool? reqCommitPreserve,
        ref bool? reqAbortPreserve,
        ref bool? reqCanHoldRows,
        ref bool? reqCanFetchBackwards,
        ref bool fetchBackRequired,
        ref List<(uint Set, uint Prop)>? fetchBackPropRefs,
        ref bool? reqCanScrollBackwards,
        ref bool scrollBackRequired,
        ref List<(uint Set, uint Prop)>? scrollBackPropRefs,
        ref int maxOpenRows,
        ref int maxRows)
    {
        switch (propId)
        {
            case OleDbPropIds.IRowset:
            case OleDbPropIds.IRowsetInfo:
            case OleDbPropIds.IAccessor:
            case OleDbPropIds.IColumnsInfo:
                if (!OleDbVariantHelper.TryGetBool(val, out bool mandatoryIface))
                {
                    return OleDbConstants.DBPROPSTATUS_BADVALUE;
                }
                return mandatoryIface ? OleDbConstants.DBPROPSTATUS_OK : OleDbConstants.DBPROPSTATUS_NOTSETTABLE;

            case OleDbPropIds.StrongIdentity:
                if (!OleDbVariantHelper.TryGetBool(val, out bool strongId))
                {
                    return OleDbConstants.DBPROPSTATUS_BADVALUE;
                }
                return strongId ? OleDbConstants.DBPROPSTATUS_OK : OleDbConstants.DBPROPSTATUS_NOTSETTABLE;

            case OleDbPropIds.Bookmarks:
                if (!OleDbVariantHelper.TryGetBool(val, out bool bm))
                {
                    return OleDbConstants.DBPROPSTATUS_BADVALUE;
                }
                reqBookmarks = bm;
                bookmarksRequired |= isRequired;
                (bookmarkPropRefs ??= []).Add((setIndex, propIndex));
                return OleDbConstants.DBPROPSTATUS_OK;

            case OleDbPropIds.IRowsetLocate:
                if (!OleDbVariantHelper.TryGetBool(val, out bool loc))
                {
                    return OleDbConstants.DBPROPSTATUS_BADVALUE;
                }
                reqLocate = loc;
                locateRequired |= isRequired;
                (locatePropRefs ??= []).Add((setIndex, propIndex));
                return OleDbConstants.DBPROPSTATUS_OK;

            case OleDbPropIds.IRowsetChange:
                if (!OleDbVariantHelper.TryGetBool(val, out bool chg))
                {
                    return OleDbConstants.DBPROPSTATUS_BADVALUE;
                }
                if (chg && !allowUpdates)
                {
                    return OleDbConstants.DBPROPSTATUS_NOTSUPPORTED;
                }
                reqChange = chg;
                changeRequired |= isRequired;
                (changePropRefs ??= []).Add((setIndex, propIndex));
                return OleDbConstants.DBPROPSTATUS_OK;

            case OleDbPropIds.IRowsetUpdate:
                if (!OleDbVariantHelper.TryGetBool(val, out bool upd))
                {
                    return OleDbConstants.DBPROPSTATUS_BADVALUE;
                }
                if (upd && !allowUpdates)
                {
                    return OleDbConstants.DBPROPSTATUS_NOTSUPPORTED;
                }
                reqUpdate = upd;
                updateRequired |= isRequired;
                (updatePropRefs ??= []).Add((setIndex, propIndex));
                return OleDbConstants.DBPROPSTATUS_OK;

            case OleDbPropIds.Updatability:
                if (!OleDbVariantHelper.TryGetI4(val, out int updMask) || (updMask & ~OleDbConstants.DBPROPVAL_UP_ALL) != 0)
                {
                    return OleDbConstants.DBPROPSTATUS_BADVALUE;
                }
                if (updMask != 0 && !allowUpdates)
                {
                    return OleDbConstants.DBPROPSTATUS_NOTSUPPORTED;
                }
                reqUpdatability = updMask;
                updatabilityRequired |= isRequired;
                (updatabilityPropRefs ??= []).Add((setIndex, propIndex));
                return OleDbConstants.DBPROPSTATUS_OK;

            case OleDbPropIds.OwnInsert:
                if (!OleDbVariantHelper.TryGetBool(val, out bool ownIns))
                {
                    return OleDbConstants.DBPROPSTATUS_BADVALUE;
                }
                if (ownIns && !allowUpdates)
                {
                    return OleDbConstants.DBPROPSTATUS_NOTSUPPORTED;
                }
                reqOwnInsert = ownIns;
                return OleDbConstants.DBPROPSTATUS_OK;

            case OleDbPropIds.OwnUpdateDelete:
                if (!OleDbVariantHelper.TryGetBool(val, out bool ownUpdDel))
                {
                    return OleDbConstants.DBPROPSTATUS_BADVALUE;
                }
                if (ownUpdDel && !allowUpdates)
                {
                    return OleDbConstants.DBPROPSTATUS_NOTSUPPORTED;
                }
                reqOwnUpdateDelete = ownUpdDel;
                return OleDbConstants.DBPROPSTATUS_OK;

            case OleDbPropIds.CommitPreserve:
                if (!OleDbVariantHelper.TryGetBool(val, out bool commitPres))
                {
                    return OleDbConstants.DBPROPSTATUS_BADVALUE;
                }
                reqCommitPreserve = commitPres;
                return OleDbConstants.DBPROPSTATUS_OK;

            case OleDbPropIds.AbortPreserve:
                if (!OleDbVariantHelper.TryGetBool(val, out bool abortPres))
                {
                    return OleDbConstants.DBPROPSTATUS_BADVALUE;
                }
                reqAbortPreserve = abortPres;
                return OleDbConstants.DBPROPSTATUS_OK;

            case OleDbPropIds.CanHoldRows:
                if (!OleDbVariantHelper.TryGetBool(val, out bool hold))
                {
                    return OleDbConstants.DBPROPSTATUS_BADVALUE;
                }
                reqCanHoldRows = hold;
                return OleDbConstants.DBPROPSTATUS_OK;

            case OleDbPropIds.CanFetchBackwards:
                if (!OleDbVariantHelper.TryGetBool(val, out bool fetchBack))
                {
                    return OleDbConstants.DBPROPSTATUS_BADVALUE;
                }
                reqCanFetchBackwards = fetchBack;
                fetchBackRequired |= isRequired;
                (fetchBackPropRefs ??= []).Add((setIndex, propIndex));
                return OleDbConstants.DBPROPSTATUS_OK;

            case OleDbPropIds.CanScrollBackwards:
                if (!OleDbVariantHelper.TryGetBool(val, out bool scrollBack))
                {
                    return OleDbConstants.DBPROPSTATUS_BADVALUE;
                }
                reqCanScrollBackwards = scrollBack;
                scrollBackRequired |= isRequired;
                (scrollBackPropRefs ??= []).Add((setIndex, propIndex));
                return OleDbConstants.DBPROPSTATUS_OK;

            case OleDbPropIds.MaxOpenRows:
                if (!OleDbVariantHelper.TryGetI4(val, out int maxOpen) || maxOpen < 0)
                {
                    return OleDbConstants.DBPROPSTATUS_BADVALUE;
                }
                maxOpenRows = maxOpen;
                return OleDbConstants.DBPROPSTATUS_OK;

            case OleDbPropIds.MaxRows:
                if (!OleDbVariantHelper.TryGetI4(val, out int maxR) || maxR < 0)
                {
                    return OleDbConstants.DBPROPSTATUS_BADVALUE;
                }
                maxRows = maxR;
                return OleDbConstants.DBPROPSTATUS_OK;

            // Read-only / non-settable rowset properties (r-oledb-odbc/prop-command-set-execute).
            case OleDbPropIds.ImmobileRows:
            case OleDbPropIds.LiteralBookmarks:
            case OleDbPropIds.OrderedBookmarks:
                return OleDbConstants.DBPROPSTATUS_NOTSETTABLE;

            case OleDbPropIds.OtherInsert:
            case OleDbPropIds.OtherUpdateDelete:
                if (!OleDbVariantHelper.TryGetBool(val, out bool otherFlag))
                {
                    return OleDbConstants.DBPROPSTATUS_BADVALUE;
                }
                return !otherFlag ? OleDbConstants.DBPROPSTATUS_OK : OleDbConstants.DBPROPSTATUS_NOTSUPPORTED;

            default:
                return OleDbConstants.DBPROPSTATUS_NOTSUPPORTED;
        }
    }

    public int GetProperties(uint idSetCount, DbPropIdSet* idSets, uint* outSetCount, DbPropSet** outSets)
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

        uint[] allIds =
        [
            OleDbPropIds.IRowset,
            OleDbPropIds.IRowsetInfo,
            OleDbPropIds.IAccessor,
            OleDbPropIds.IColumnsInfo,
            OleDbPropIds.IRowsetLocate,
            OleDbPropIds.IRowsetChange,
            OleDbPropIds.IRowsetUpdate,
            OleDbPropIds.Bookmarks,
            OleDbPropIds.LiteralBookmarks,
            OleDbPropIds.OrderedBookmarks,
            OleDbPropIds.CanHoldRows,
            OleDbPropIds.CanFetchBackwards,
            OleDbPropIds.CanScrollBackwards,
            OleDbPropIds.ImmobileRows,
            OleDbPropIds.StrongIdentity,
            OleDbPropIds.MaxOpenRows,
            OleDbPropIds.MaxRows,
            OleDbPropIds.Updatability,
            OleDbPropIds.OwnInsert,
            OleDbPropIds.OwnUpdateDelete,
            OleDbPropIds.OtherInsert,
            OleDbPropIds.OtherUpdateDelete,
            OleDbPropIds.CommitPreserve,
            OleDbPropIds.AbortPreserve,
        ];

        var requests = new List<(Guid SetGuid, uint[] Ids)>();
        if (idSetCount == 0)
        {
            requests.Add((OleDbPropSetGuids.Rowset, allIds));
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
                if (req.PropertySetGuid == OleDbPropSetGuids.RowsetAll || (req.PropertySetGuid == OleDbPropSetGuids.Rowset && req.PropertyIdCount == 0))
                {
                    requests.Add((OleDbPropSetGuids.Rowset, allIds));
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
                    if (setGuid != OleDbPropSetGuids.Rowset)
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
                    if (setGuid == OleDbPropSetGuids.Rowset && TryReadRowsetProp(ids[p], out NativeVariant val))
                    {
                        props[p].Value = val;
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

    private bool TryReadRowsetProp(uint propId, out NativeVariant value)
    {
        switch (propId)
        {
            case OleDbPropIds.IRowset:
            case OleDbPropIds.IRowsetInfo:
            case OleDbPropIds.IAccessor:
            case OleDbPropIds.IColumnsInfo:
            case OleDbPropIds.StrongIdentity:
                value = OleDbVariantHelper.FromBool(true);
                return true;
            case OleDbPropIds.IRowsetLocate:
                value = OleDbVariantHelper.FromBool(IRowsetLocate);
                return true;
            case OleDbPropIds.Bookmarks:
                value = OleDbVariantHelper.FromBool(Bookmarks);
                return true;
            case OleDbPropIds.LiteralBookmarks:
            case OleDbPropIds.OrderedBookmarks:
                value = OleDbVariantHelper.FromBool(Bookmarks);
                return true;
            case OleDbPropIds.ImmobileRows:
            case OleDbPropIds.OtherInsert:
            case OleDbPropIds.OtherUpdateDelete:
                value = OleDbVariantHelper.FromBool(false);
                return true;
            case OleDbPropIds.IRowsetChange:
                value = OleDbVariantHelper.FromBool(IRowsetChange);
                return true;
            case OleDbPropIds.IRowsetUpdate:
                value = OleDbVariantHelper.FromBool(IRowsetUpdate);
                return true;
            case OleDbPropIds.OwnInsert:
                value = OleDbVariantHelper.FromBool(OwnInsert);
                return true;
            case OleDbPropIds.OwnUpdateDelete:
                value = OleDbVariantHelper.FromBool(OwnUpdateDelete);
                return true;
            case OleDbPropIds.CommitPreserve:
                value = OleDbVariantHelper.FromBool(CommitPreserve);
                return true;
            case OleDbPropIds.AbortPreserve:
                value = OleDbVariantHelper.FromBool(AbortPreserve);
                return true;
            case OleDbPropIds.CanHoldRows:
                value = OleDbVariantHelper.FromBool(CanHoldRows);
                return true;
            case OleDbPropIds.CanFetchBackwards:
                value = OleDbVariantHelper.FromBool(CanFetchBackwards);
                return true;
            case OleDbPropIds.CanScrollBackwards:
                value = OleDbVariantHelper.FromBool(CanScrollBackwards);
                return true;
            case OleDbPropIds.MaxOpenRows:
                value = OleDbVariantHelper.FromI4(MaxOpenRows);
                return true;
            case OleDbPropIds.MaxRows:
                value = OleDbVariantHelper.FromI4(MaxRows);
                return true;
            case OleDbPropIds.Updatability:
                value = OleDbVariantHelper.FromI4(Updatability);
                return true;
            default:
                value = default;
                return false;
        }
    }
}
