using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using CalcDb.Evidence;

namespace CalcDb.Oracle.Worker;

/// <summary>
/// Direct Windows x64 COM vtable ground-truth oracle probes against <c>Microsoft.ACE.OLEDB.12.0</c>
/// (<c>ACEOLEDB.DLL</c> and <c>oledb32.dll</c> <c>MSDAINITIALIZE</c>; Book v1.2 P0.2: <c>OLE-ACT</c>,
/// <c>OLE-PROP</c>, <c>OLE-ERROR</c>, <c>IDBSchemaRowset</c>, <c>OLE-ACCESS</c>, <c>OLE-BUFFER</c>,
/// <c>OLE-FETCH</c>, <c>OLE-ROWLIFE</c>, <c>OLE-STREAM</c>, <c>OLE-PARAM</c>, <c>OLE-UPDATE</c>, <c>OLE-TXN</c>).
/// </summary>
internal static unsafe class NativeOleDbProbes
{
    private const string AceProvider = "Microsoft.ACE.OLEDB.12.0";
    private const uint CLSCTX_INPROC_SERVER = 1;

    // CLSIDs & IIDs (Windows SDK 10.0.26100.0\um\oledb.h & msdasc.h)
    private static readonly Guid CLSID_MSDAINITIALIZE = new("2206CDB0-19C1-11D1-89E0-00C04FD7A829");
    private static readonly Guid IID_IDataInitialize = new("2206CCB1-19C1-11D1-89E0-00C04FD7A829");

    private static readonly Guid IID_IUnknown = new("00000000-0000-0000-C000-000000000046");
    private static readonly Guid IID_IDBInitialize = new("0C733A8B-2A1C-11CE-ADE5-00AA0044773D");
    private static readonly Guid IID_IDBProperties = new("0C733A8A-2A1C-11CE-ADE5-00AA0044773D");
    private static readonly Guid IID_IDBCreateSession = new("0C733A5D-2A1C-11CE-ADE5-00AA0044773D");
    private static readonly Guid IID_IOpenRowset = new("0C733A69-2A1C-11CE-ADE5-00AA0044773D");
    private static readonly Guid IID_IDBCreateCommand = new("0C733A1D-2A1C-11CE-ADE5-00AA0044773D");
    private static readonly Guid IID_IDBSchemaRowset = new("0C733A7B-2A1C-11CE-ADE5-00AA0044773D");
    private static readonly Guid IID_ITransactionLocal = new("0C733A5F-2A1C-11CE-ADE5-00AA0044773D");
    private static readonly Guid IID_ICommandText = new("0C733A27-2A1C-11CE-ADE5-00AA0044773D");
    private static readonly Guid IID_ICommandProperties = new("0C733A79-2A1C-11CE-ADE5-00AA0044773D");
    private static readonly Guid IID_ICommandPrepare = new("0C733A26-2A1C-11CE-ADE5-00AA0044773D");
    private static readonly Guid IID_ICommandWithParameters = new("0C733A64-2A1C-11CE-ADE5-00AA0044773D");
    private static readonly Guid IID_IRowset = new("0C733A7C-2A1C-11CE-ADE5-00AA0044773D");
    private static readonly Guid IID_IAccessor = new("0C733A8C-2A1C-11CE-ADE5-00AA0044773D");
    private static readonly Guid IID_IColumnsInfo = new("0C733A11-2A1C-11CE-ADE5-00AA0044773D");
    private static readonly Guid IID_IRowsetLocate = new("0C733A7D-2A1C-11CE-ADE5-00AA0044773D");
    private static readonly Guid IID_IRowsetChange = new("0C733A05-2A1C-11CE-ADE5-00AA0044773D");
    private static readonly Guid IID_IRowsetUpdate = new("0C733A6D-2A1C-11CE-ADE5-00AA0044773D");
    private static readonly Guid IID_ISequentialStream = new("0C733A30-2A1C-11CE-ADE5-00AA0044773D");
    private static readonly Guid IID_IErrorRecords = new("0C733A67-2A1C-11CE-ADE5-00AA0044773D");
    private static readonly Guid IID_ISQLErrorInfo = new("0C733A74-2A1C-11CE-ADE5-00AA0044773D");

    // Dialects
    private static readonly Guid DBGUID_DEFAULT = new("C8B521FB-5CF3-11CE-ADE5-00AA0044773D");

    // Schema GUIDs
    private static readonly Guid DBSCHEMA_TABLES = new("C8B52229-5CF3-11CE-ADE5-00AA0044773D");
    private static readonly Guid DBSCHEMA_COLUMNS = new("C8B52214-5CF3-11CE-ADE5-00AA0044773D");
    private static readonly Guid DBSCHEMA_INDEXES = new("C8B5221E-5CF3-11CE-ADE5-00AA0044773D");
    private static readonly Guid DBSCHEMA_PRIMARY_KEYS = new("C8B522C5-5CF3-11CE-ADE5-00AA0044773D");
    private static readonly Guid DBSCHEMA_FOREIGN_KEYS = new("C8B522C4-5CF3-11CE-ADE5-00AA0044773D");
    private static readonly Guid DBSCHEMA_PROCEDURES = new("C8B52224-5CF3-11CE-ADE5-00AA0044773D");
    private static readonly Guid DBSCHEMA_PROVIDER_TYPES = new("C8B5222C-5CF3-11CE-ADE5-00AA0044773D");
    private static readonly Guid DBSCHEMA_VIEWS = new("C8B5222D-5CF3-11CE-ADE5-00AA0044773D");
    private static readonly Guid DBSCHEMA_BOGUS = new("11111111-2222-3333-4444-555555555555");

    // PropSet GUIDs
    private static readonly Guid DBPROPSET_DBINIT = new("C8B522BC-5CF3-11CE-ADE5-00AA0044773D");
    private static readonly Guid DBPROPSET_DATASOURCEINFO = new("C8B522BB-5CF3-11CE-ADE5-00AA0044773D");
    private static readonly Guid DBPROPSET_ROWSET = new("C8B522BE-5CF3-11CE-ADE5-00AA0044773D");
    private static readonly Guid DBPROPSET_JETOLEDB_DBINIT = new("D75E3850-C26C-11D0-95B5-00C04FB68104");

    // Property IDs
    private const uint DBPROP_AUTH_PASSWORD = 0x09;
    private const uint DBPROP_INIT_DATASOURCE = 0x3B;
    private const uint DBPROP_INIT_MODE = 0x3F;
    private const uint DBPROP_INIT_PROVIDERSTRING = 0xA0;
    private const uint DBPROP_INIT_OLEDBSERVICES = 0xF8;
    private const uint DBPROP_JETOLEDB_DATABASEPASSWORD = 0x02;
    private const uint DBPROP_JETOLEDB_ENGINETYPE = 0x03;

    private const uint DBPROP_DBMSNAME = 0x28;
    private const uint DBPROP_DBMSVER = 0x29;
    private const uint DBPROP_PROVIDERNAME = 0x60;
    private const uint DBPROP_PROVIDEROLEDBVER = 0x61;

    private const uint DBPROP_BOOKMARKS = 0x0E;
    private const uint DBPROP_CANFETCHBACKWARDS = 0x12;
    private const uint DBPROP_CANSCROLLBACKWARDS = 0x15;
    private const uint DBPROP_UPDATABILITY = 0x75;
    private const uint DBPROP_IRowsetChange = 0x7F;
    private const uint DBPROP_IRowsetLocate = 0x82;
    private const uint DBPROP_IRowsetUpdate = 0x86;

    // DBTYPE / DBPART / DBACCESSOR / DBMEMOWNER
    private const ushort DBTYPE_I4 = 3;
    private const ushort DBTYPE_IUNKNOWN = 13;
    private const ushort DBTYPE_BYTES = 128;
    private const ushort DBTYPE_WSTR = 130;
    private const ushort DBTYPE_VECTOR = 0x1000;
    private const ushort DBTYPE_ARRAY = 0x2000;
    private const ushort DBTYPE_BYREF = 0x4000;

    private const uint DBACCESSOR_ROWDATA = 0x2;
    private const uint DBACCESSOR_PARAMETERDATA = 0x4;
    private const uint DBPART_VALUE = 0x1;
    private const uint DBPART_LENGTH = 0x2;
    private const uint DBPART_STATUS = 0x4;
    private const uint DBMEMOWNER_CLIENTOWNED = 0;
    private const uint DBMEMOWNER_PROVIDEROWNED = 1;
    private const uint DBPARAMIO_INPUT = 0x1;

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static NativeProbeEvent Run(int seq, string programPath, NativeApiProbe probe, string attemptDir, Question question)
    {
        var steps = new List<NativeProbeStep>();
        string InputPath(string role)
        {
            FixtureInput fi = question.Inputs.First(i => i.Role == role);
            return Path.Combine(attemptDir, "inputs", fi.FileName);
        }

        switch (probe.Scenario)
        {
            case "act-props-schema":
                RunActPropsSchema(steps, InputPath("accdb"), InputPath("mdb"), InputPath("pwd"), attemptDir);
                break;
            case "accessor-rowset-stream":
                RunAccessorRowsetStream(steps, InputPath("accdb"));
                break;
            case "params-update-txn":
                RunParamsUpdateTxn(steps, InputPath("accdb"));
                break;
            default:
                throw new InvalidOperationException($"Unknown oledb-com scenario '{probe.Scenario}'.");
        }

        return new NativeProbeEvent
        {
            Seq = seq,
            ProgramPath = programPath,
            Surface = probe.Surface,
            Scenario = probe.Scenario,
            Steps = steps,
        };
    }

    private static JsonElement ToJson(object value) => JsonSerializer.SerializeToElement(value, JsonOpts);
    private static string Hr(int hr) => Native.Hr(hr);

    // --- Scenario 1: OLE-ACT, OLE-PROP, OLE-ERROR, IDBSchemaRowset ---
    private static void RunActPropsSchema(List<NativeProbeStep> steps, string accdbPath, string mdbPath, string pwdPath, string attemptDir)
    {
        // 1. Direct CoCreateInstance(Microsoft.ACE.OLEDB.12.0) + IDBProperties Set/Get + IDBInitialize
        {
            int hrClsid = Native.CLSIDFromProgID(AceProvider, out Guid aceClsid);
            nint ds = 0;
            Guid iidInit = IID_IDBInitialize;
            int hrCreate = hrClsid >= 0 ? CoCreateInstance(ref aceClsid, 0, CLSCTX_INPROC_SERVER, ref iidInit, out ds) : hrClsid;
            var propSteps = new List<object>();

            try
            {
                if (hrCreate >= 0 && ds != 0)
                {
                    // Set DBPROP_INIT_DATASOURCE, DBPROP_INIT_MODE=3, DBPROP_INIT_OLEDBSERVICES=-1 (test provider response!), DBPROP_AUTH_PASSWORD=""
                    nint propsPtr = Qi(ds, IID_IDBProperties);
                    try
                    {
                        DbProp* initProps = stackalloc DbProp[4];
                        NativeMemory.Clear(initProps, (nuint)(4 * sizeof(DbProp)));
                        initProps[0] = MakeBstrProp(DBPROP_INIT_DATASOURCE, accdbPath, required: true);
                        initProps[1] = MakeI4Prop(DBPROP_INIT_MODE, 3 /* DB_MODE_READWRITE */, required: false);
                        initProps[2] = MakeI4Prop(DBPROP_INIT_OLEDBSERVICES, -1 /* DBPROPVAL_OS_ENABLEALL */, required: false);
                        initProps[3] = MakeBstrProp(DBPROP_AUTH_PASSWORD, "", required: false);

                        DbPropSet set = new() { Properties = initProps, PropertyCount = 4, PropertySetGuid = DBPROPSET_DBINIT };
                        int hrSet = IdBProperties_SetProperties(propsPtr, 1, &set);
                        propSteps.Add(new
                        {
                            call = "SetProperties(DBINIT)",
                            hr = Hr(hrSet),
                            statuses = new[]
                            {
                                new { prop = "DBPROP_INIT_DATASOURCE", status = initProps[0].Status },
                                new { prop = "DBPROP_INIT_MODE", status = initProps[1].Status },
                                new { prop = "DBPROP_INIT_OLEDBSERVICES", status = initProps[2].Status },
                                new { prop = "DBPROP_AUTH_PASSWORD", status = initProps[3].Status },
                            },
                        });
                        FreePropVariants(initProps, 4);

                        int hrInit = IDBInitialize_Initialize(ds);
                        propSteps.Add(new { call = "IDBInitialize::Initialize(accdb)", hr = Hr(hrInit), errors = hrInit < 0 ? ReadOleDbErrors() : null });

                        if (hrInit >= 0)
                        {
                            // Read back DBINIT, JETOLEDB_DBINIT, and DATASOURCEINFO properties
                            var dbInitRead = ReadProperties(propsPtr, DBPROPSET_DBINIT, [DBPROP_INIT_DATASOURCE, DBPROP_INIT_MODE, DBPROP_INIT_OLEDBSERVICES, DBPROP_INIT_PROVIDERSTRING], attemptDir);
                            var jetRead = ReadProperties(propsPtr, DBPROPSET_JETOLEDB_DBINIT, [DBPROP_JETOLEDB_ENGINETYPE, DBPROP_JETOLEDB_DATABASEPASSWORD], attemptDir);
                            var dsiRead = ReadProperties(propsPtr, DBPROPSET_DATASOURCEINFO, [DBPROP_PROVIDERNAME, DBPROP_PROVIDEROLEDBVER, DBPROP_DBMSNAME, DBPROP_DBMSVER], attemptDir);
                            propSteps.Add(new { call = "GetProperties(after-init)", dbInitRead, jetRead, dsiRead });
                        }
                    }
                    finally { Rel(propsPtr); }
                }
            }
            finally { Rel(ds); }

            steps.Add(new NativeProbeStep
            {
                Name = "DirectCoCreate.IDBProperties-and-Initialize",
                Status = hrCreate >= 0 ? "OK" : "FAILED",
                Hresult = Hr(hrCreate),
                Data = ToJson(new { aceClsid = aceClsid.ToString("B"), hrClsid = Hr(hrClsid), hrCreate = Hr(hrCreate), propSteps }),
            });
        }

        // 2. IDataInitialize (MSDAINITIALIZE / oledb32.dll) activation + password DB via Jet OLEDB:Database Password
        {
            Guid clsidDi = CLSID_MSDAINITIALIZE;
            Guid iidDi = IID_IDataInitialize;
            int hrDi = CoCreateInstance(ref clsidDi, 0, CLSCTX_INPROC_SERVER, ref iidDi, out nint dataInit);
            object? serviceConn = null;
            object? pwdConn = null;
            try
            {
                if (hrDi >= 0 && dataInit != 0)
                {
                    string initStr = $"Provider={AceProvider};Data Source={accdbPath};OLE DB Services=-1;";
                    Guid iidInit = IID_IDBInitialize;
                    int hrGetDs;
                    nint svcDs = 0;
                    fixed (char* pStr = initStr)
                    {
                        hrGetDs = IDataInitialize_GetDataSource(dataInit, 0, CLSCTX_INPROC_SERVER, pStr, &iidInit, &svcDs);
                    }
                    int hrSvcInit = hrGetDs >= 0 && svcDs != 0 ? IDBInitialize_Initialize(svcDs) : hrGetDs;
                    object? svcOledbProp = null;
                    if (svcDs != 0)
                    {
                        nint pProps = Qi(svcDs, IID_IDBProperties);
                        if (pProps != 0)
                        {
                            svcOledbProp = ReadProperties(pProps, DBPROPSET_DBINIT, [DBPROP_INIT_OLEDBSERVICES, DBPROP_INIT_MODE], attemptDir);
                            Rel(pProps);
                        }
                        Rel(svcDs);
                    }
                    serviceConn = new { hrGetDs = Hr(hrGetDs), hrInit = Hr(hrSvcInit), props = svcOledbProp };

                    // Password-protected ACCDB via IDataInitialize
                    string pwdStr = $"Provider={AceProvider};Data Source={pwdPath};Jet OLEDB:Database Password=secret1;";
                    nint pDs = 0;
                    int hrPwdGet;
                    fixed (char* pStr = pwdStr)
                    {
                        hrPwdGet = IDataInitialize_GetDataSource(dataInit, 0, CLSCTX_INPROC_SERVER, pStr, &iidInit, &pDs);
                    }
                    int hrPwdInit = hrPwdGet >= 0 && pDs != 0 ? IDBInitialize_Initialize(pDs) : hrPwdGet;
                    Rel(pDs);
                    pwdConn = new { hrGetDs = Hr(hrPwdGet), hrInit = Hr(hrPwdInit) };
                }
            }
            finally { Rel(dataInit); }

            steps.Add(new NativeProbeStep
            {
                Name = "IDataInitialize.oledb32-services-and-password",
                Status = hrDi >= 0 ? "OK" : "FAILED",
                Hresult = Hr(hrDi),
                Data = ToJson(new { hrCreateDataInit = Hr(hrDi), serviceConn, pwdConn }),
            });
        }

        // 3. IErrorInfo / IErrorRecords / ISQLErrorInfo on missing file + bad SQL
        {
            var errCases = new List<object>();
            // Missing file
            {
                nint ds = OpenDataSource(Path.Combine(attemptDir, "work", "no-such-ole.accdb"), out int hrInit);
                var errs = ReadOleDbErrors();
                errCases.Add(new { caseName = "missing-file-Initialize", hr = Hr(hrInit), errors = errs });
                Rel(ds);
            }
            // Bad SQL on valid ACCDB
            {
                nint ds = OpenDataSource(accdbPath, out int hrInit);
                nint sess = CreateSession(ds, out _);
                nint cmd = CreateCommand(sess, out _);
                try
                {
                    Guid dialect = DBGUID_DEFAULT;
                    fixed (char* sql = "SELECT * FROM NoSuchOleTableXYZ")
                    {
                        _ = ICommandText_SetCommandText(cmd, &dialect, sql);
                    }
                    Guid iidRowset = IID_IRowset;
                    long rowsAff = 0;
                    nint rs = 0;
                    int hrExec = ICommandText_Execute(cmd, 0, &iidRowset, null, &rowsAff, &rs);
                    var errs = ReadOleDbErrors();
                    errCases.Add(new { caseName = "invalid-table-Execute", hr = Hr(hrExec), errors = errs });
                    Rel(rs);
                }
                finally
                {
                    Rel(cmd);
                    Rel(sess);
                    Rel(ds);
                }
            }
            steps.Add(new NativeProbeStep
            {
                Name = "IErrorInfo.IErrorRecords-and-ISQLErrorInfo",
                Status = "OK",
                Data = ToJson(errCases),
            });
        }

        // 4. IDBSchemaRowset::GetSchemas + GetRowset across ACCDB and MDB + unsupported GUID
        foreach ((string flavor, string path) in new[] { ("accdb", accdbPath), ("mdb", mdbPath) })
        {
            nint ds = OpenDataSource(path, out int hrInit);
            nint sess = CreateSession(ds, out int hrSess);
            nint schema = Qi(sess, IID_IDBSchemaRowset);
            try
            {
                uint cSchemas = 0;
                Guid* pSchemas = null;
                uint* pMasks = null;
                int hrGetSchemas = IDBSchemaRowset_GetSchemas(schema, &cSchemas, &pSchemas, &pMasks);
                var supportedSchemas = new List<object>();
                if (hrGetSchemas >= 0 && pSchemas is not null)
                {
                    for (uint i = 0; i < cSchemas; i++)
                    {
                        supportedSchemas.Add(new { guid = pSchemas[i].ToString("D"), restrictions = pMasks is not null ? $"0x{pMasks[i]:X}" : null });
                    }
                    Marshal.FreeCoTaskMem((nint)pSchemas);
                    if (pMasks is not null) Marshal.FreeCoTaskMem((nint)pMasks);
                }

                (string Name, Guid Guid)[] targets =
                [
                    ("TABLES", DBSCHEMA_TABLES),
                    ("COLUMNS", DBSCHEMA_COLUMNS),
                    ("INDEXES", DBSCHEMA_INDEXES),
                    ("PRIMARY_KEYS", DBSCHEMA_PRIMARY_KEYS),
                    ("FOREIGN_KEYS", DBSCHEMA_FOREIGN_KEYS),
                    ("PROCEDURES", DBSCHEMA_PROCEDURES),
                    ("VIEWS", DBSCHEMA_VIEWS),
                    ("PROVIDER_TYPES", DBSCHEMA_PROVIDER_TYPES),
                    ("UNSUPPORTED_BOGUS", DBSCHEMA_BOGUS),
                ];
                var schemaDumps = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach ((string name, Guid g) in targets)
                {
                    Guid sg = g;
                    Guid iidRs = IID_IRowset;
                    nint rs = 0;
                    int hrGr = IDBSchemaRowset_GetRowset(schema, 0, &sg, 0, null, &iidRs, 0, null, &rs);
                    if (hrGr < 0 || rs == 0)
                    {
                        schemaDumps[name] = new { hr = Hr(hrGr), errors = ReadOleDbErrors() };
                    }
                    else
                    {
                        try
                        {
                            var dump = DumpRowset(rs, maxRows: name == "COLUMNS" ? 40 : 60, attemptDir);
                            schemaDumps[name] = new { hr = Hr(hrGr), cols = dump.Columns.Count, rows = dump.Rows.Count, truncated = dump.Truncated, columns = dump.Columns, sampleRows = dump.Rows };
                        }
                        finally { Rel(rs); }
                    }
                }

                steps.Add(new NativeProbeStep
                {
                    Name = $"{flavor}.IDBSchemaRowset.GetSchemas-and-GetRowset",
                    Status = Hr(hrGetSchemas),
                    Hresult = Hr(hrGetSchemas),
                    Detail = $"supportedSchemas={supportedSchemas.Count}",
                    Data = ToJson(new { hrInit = Hr(hrInit), hrSess = Hr(hrSess), supportedSchemas, rowsets = schemaDumps }),
                });
            }
            finally
            {
                Rel(schema);
                Rel(sess);
                Rel(ds);
            }
        }
    }

    // --- Scenario 2: OLE-ACCESS, OLE-BUFFER, OLE-FETCH, OLE-ROWLIFE, OLE-STREAM ---
    private static void RunAccessorRowsetStream(List<NativeProbeStep> steps, string accdbPath)
    {
        nint ds = OpenDataSource(accdbPath, out int hrInit);
        nint sess = CreateSession(ds, out _);
        nint openRs = Qi(sess, IID_IOpenRowset);
        try
        {
            // Open Items with Bookmarks + IRowsetLocate + IRowsetChange + Backwards
            DbProp* rsProps = stackalloc DbProp[5];
            NativeMemory.Clear(rsProps, (nuint)(5 * sizeof(DbProp)));
            rsProps[0] = MakeBoolProp(DBPROP_BOOKMARKS, true, required: false);
            rsProps[1] = MakeBoolProp(DBPROP_IRowsetLocate, true, required: false);
            rsProps[2] = MakeBoolProp(DBPROP_CANFETCHBACKWARDS, true, required: false);
            rsProps[3] = MakeBoolProp(DBPROP_CANSCROLLBACKWARDS, true, required: false);
            rsProps[4] = MakeBoolProp(DBPROP_IRowsetChange, true, required: false);
            DbPropSet pset = new() { Properties = rsProps, PropertyCount = 5, PropertySetGuid = DBPROPSET_ROWSET };

            nint rs = 0;
            int hrOpen;
            Guid iidRs = IID_IRowset;
            fixed (char* tblName = "Items")
            {
                DbId tblId = new() { Kind = 2 /* DBKIND_NAME */, Name = tblName };
                hrOpen = IOpenRowset_OpenRowset(openRs, 0, &tblId, null, &iidRs, 1, &pset, &rs);
            }
            var openPropStatuses = new[]
            {
                new { prop = "BOOKMARKS", status = rsProps[0].Status },
                new { prop = "IRowsetLocate", status = rsProps[1].Status },
                new { prop = "CANFETCHBACKWARDS", status = rsProps[2].Status },
                new { prop = "CANSCROLLBACKWARDS", status = rsProps[3].Status },
                new { prop = "IRowsetChange", status = rsProps[4].Status },
            };
            FreePropVariants(rsProps, 5);

            nint acc = Qi(rs, IID_IAccessor);
            nint colsInfo = Qi(rs, IID_IColumnsInfo);
            nint locate = Qi(rs, IID_IRowsetLocate);
            nint change = Qi(rs, IID_IRowsetChange);
            try
            {
                // 1. IColumnsInfo
                var cols = ReadColumnsInfo(colsInfo);
                ulong idOrd = FindOrdinal(cols, "ID");
                ulong txtOrd = FindOrdinal(cols, "Txt");
                ulong memoOrd = FindOrdinal(cols, "M");
                ulong binOrd = FindOrdinal(cols, "B");

                steps.Add(new NativeProbeStep
                {
                    Name = "IOpenRowset.IColumnsInfo-Items",
                    Status = Hr(hrOpen),
                    Hresult = Hr(hrOpen),
                    Detail = $"cols={cols.Count}, hasLocate={locate != 0}, hasChange={change != 0}",
                    Data = ToJson(new { hrInit = Hr(hrInit), openPropStatuses, hasLocate = locate != 0, hasChange = change != 0, columns = cols }),
                });

                // 2. IAccessor::CreateAccessor matrix (truncation, PROVIDEROWNED vs CLIENTOWNED, BYREF/VECTOR/ARRAY, bad ordinal)
                {
                    var accMatrix = new List<object>();

                    // (a) Short WSTR (cbMaxLen = 6 bytes = 2 chars + NUL) -> DBSTATUS_S_TRUNCATED
                    DbBinding* bTrunc = stackalloc DbBinding[2];
                    NativeMemory.Clear(bTrunc, (nuint)(2 * sizeof(DbBinding)));
                    bTrunc[0] = new DbBinding { Ordinal = idOrd, ObValue = 0, ObLength = 8, ObStatus = 16, Part = DBPART_VALUE | DBPART_LENGTH | DBPART_STATUS, MemOwner = DBMEMOWNER_CLIENTOWNED, MaxLen = 4, Type = DBTYPE_I4 };
                    bTrunc[1] = new DbBinding { Ordinal = txtOrd, ObValue = 24, ObLength = 40, ObStatus = 48, Part = DBPART_VALUE | DBPART_LENGTH | DBPART_STATUS, MemOwner = DBMEMOWNER_CLIENTOWNED, MaxLen = 6, Type = DBTYPE_WSTR };
                    uint* stTrunc = stackalloc uint[2];
                    int hrAccT = IAccessor_CreateAccessor(acc, DBACCESSOR_ROWDATA, 2, bTrunc, 0, out nuint hAccT, stTrunc);

                    // Fetch first 2 rows to test GetData, AddRefRows, ReleaseRows, RestartPosition
                    ulong got = 0;
                    nuint* hRows = null;
                    int hrNext = IRowset_GetNextRows(rs, 0, 0, 2, &got, &hRows);
                    object? truncRow1 = null;
                    object? rowLife = null;
                    if (hrNext >= 0 && got > 0 && hRows is not null)
                    {
                        byte* rowBuf = stackalloc byte[64];
                        NativeMemory.Clear(rowBuf, 64);
                        int hrGd = IRowset_GetData(rs, hRows[0], hAccT, rowBuf);
                        int idVal = *(int*)(rowBuf + 0);
                        uint idStatus = *(uint*)(rowBuf + 16);
                        string txtVal = Marshal.PtrToStringUni((nint)(rowBuf + 24)) ?? "";
                        ulong txtLen = *(ulong*)(rowBuf + 40);
                        uint txtStatus = *(uint*)(rowBuf + 48);
                        truncRow1 = new { hrGetData = Hr(hrGd), idVal, idStatus, txtVal, txtLenBytes = txtLen, txtStatus };

                        // AddRefRows + ReleaseRows refcount check
                        uint* rc1 = stackalloc uint[1];
                        uint* rs1 = stackalloc uint[1];
                        int hrAdd = IRowset_AddRefRows(rs, 1, hRows, rc1, rs1);
                        uint* rc2 = stackalloc uint[1];
                        uint* rs2 = stackalloc uint[1];
                        int hrRel1 = IRowset_ReleaseRows(rs, 1, hRows, null, rc2, rs2);
                        uint* rc3 = stackalloc uint[1];
                        uint* rs3 = stackalloc uint[1];
                        int hrRel2 = IRowset_ReleaseRows(rs, 1, hRows, null, rc3, rs3);
                        if (got > 1) _ = IRowset_ReleaseRows(rs, got - 1, hRows + 1, null, null, null);
                        Marshal.FreeCoTaskMem((nint)hRows);

                        int hrRestart = IRowset_RestartPosition(rs, 0);
                        rowLife = new { hrNext = Hr(hrNext), got, addRef = new { hr = Hr(hrAdd), refCount = rc1[0], status = rs1[0] }, release1 = new { hr = Hr(hrRel1), refCount = rc2[0], status = rs2[0] }, release2 = new { hr = Hr(hrRel2), refCount = rc3[0], status = rs3[0] }, hrRestart = Hr(hrRestart) };
                    }
                    if (hAccT != 0) _ = IAccessor_ReleaseAccessor(acc, hAccT, null);
                    accMatrix.Add(new { caseName = "short-wstr-truncation-6B", hrCreate = Hr(hrAccT), bindStatuses = new[] { stTrunc[0], stTrunc[1] }, row1 = truncRow1, rowLife });

                    // (b) PROVIDEROWNED vs CLIENTOWNED, BYREF, VECTOR, ARRAY, invalid ordinal
                    (string Name, ulong Ord, ushort DbType, uint MemOwner)[] probes =
                    [
                        ("PROVIDEROWNED-WSTR", txtOrd, DBTYPE_WSTR, DBMEMOWNER_PROVIDEROWNED),
                        ("PROVIDEROWNED-WSTR-BYREF", txtOrd, (ushort)(DBTYPE_WSTR | DBTYPE_BYREF), DBMEMOWNER_PROVIDEROWNED),
                        ("CLIENTOWNED-WSTR-BYREF", txtOrd, (ushort)(DBTYPE_WSTR | DBTYPE_BYREF), DBMEMOWNER_CLIENTOWNED),
                        ("CLIENTOWNED-BYTES-VECTOR", binOrd, (ushort)(DBTYPE_BYTES | DBTYPE_VECTOR), DBMEMOWNER_CLIENTOWNED),
                        ("CLIENTOWNED-I4-ARRAY", idOrd, (ushort)(DBTYPE_I4 | DBTYPE_ARRAY), DBMEMOWNER_CLIENTOWNED),
                        ("BAD-ORDINAL-999", 999, DBTYPE_I4, DBMEMOWNER_CLIENTOWNED),
                    ];
                    foreach ((string pname, ulong ord, ushort dbt, uint owner) in probes)
                    {
                        DbBinding b = new() { Ordinal = ord, ObValue = 0, ObLength = 16, ObStatus = 24, Part = DBPART_VALUE | DBPART_LENGTH | DBPART_STATUS, MemOwner = owner, MaxLen = 32, Type = dbt };
                        uint bSt = 0;
                        int hrC = IAccessor_CreateAccessor(acc, DBACCESSOR_ROWDATA, 1, &b, 0, out nuint hA, &bSt);
                        if (hA != 0) _ = IAccessor_ReleaseAccessor(acc, hA, null);
                        accMatrix.Add(new { caseName = pname, hrCreate = Hr(hrC), bindStatus = bSt });
                    }

                    steps.Add(new NativeProbeStep
                    {
                        Name = "IAccessor.and-IRowset-lifecycle-matrix",
                        Status = "OK",
                        Data = ToJson(accMatrix),
                    });
                }

                // 3. IRowsetLocate bookmarks (read col 0, Compare, GetRowsByBookmark, GetRowsAt)
                if (locate != 0)
                {
                    DbBinding* bBmk = stackalloc DbBinding[2];
                    NativeMemory.Clear(bBmk, (nuint)(2 * sizeof(DbBinding)));
                    bBmk[0] = new DbBinding { Ordinal = 0, ObValue = 0, ObLength = 16, ObStatus = 24, Part = DBPART_VALUE | DBPART_LENGTH | DBPART_STATUS, MemOwner = DBMEMOWNER_CLIENTOWNED, MaxLen = 16, Type = DBTYPE_BYTES };
                    bBmk[1] = new DbBinding { Ordinal = idOrd, ObValue = 32, ObLength = 40, ObStatus = 48, Part = DBPART_VALUE | DBPART_LENGTH | DBPART_STATUS, MemOwner = DBMEMOWNER_CLIENTOWNED, MaxLen = 4, Type = DBTYPE_I4 };
                    int hrAccB = IAccessor_CreateAccessor(acc, DBACCESSOR_ROWDATA, 2, bBmk, 0, out nuint hAccB, null);

                    _ = IRowset_RestartPosition(rs, 0);
                    ulong got = 0;
                    nuint* hRows = null;
                    _ = IRowset_GetNextRows(rs, 0, 0, 5, &got, &hRows);
                    var bmks = new List<byte[]>();
                    var ids = new List<int>();
                    byte* buf = stackalloc byte[64];
                    for (ulong i = 0; i < got; i++)
                    {
                        NativeMemory.Clear(buf, 64);
                        _ = IRowset_GetData(rs, hRows[i], hAccB, buf);
                        ulong bLen = *(ulong*)(buf + 16);
                        bmks.Add(new ReadOnlySpan<byte>(buf, (int)Math.Min(bLen, 16)).ToArray());
                        ids.Add(*(int*)(buf + 32));
                    }
                    if (got > 0 && hRows is not null)
                    {
                        _ = IRowset_ReleaseRows(rs, got, hRows, null, null, null);
                        Marshal.FreeCoTaskMem((nint)hRows);
                    }

                    uint cmp13 = 99, cmp33 = 99;
                    int hrCmp13 = -1, hrCmp33 = -1, hrByBmk = -1, hrAt = -1;
                    int byBmkId = -1, atPlus1Id = -1;
                    if (bmks.Count >= 4)
                    {
                        fixed (byte* p1 = bmks[0])
                        fixed (byte* p3 = bmks[2])
                        {
                            hrCmp13 = IRowsetLocate_Compare(locate, 0, (ulong)bmks[0].Length, p1, (ulong)bmks[2].Length, p3, &cmp13);
                            hrCmp33 = IRowsetLocate_Compare(locate, 0, (ulong)bmks[2].Length, p3, (ulong)bmks[2].Length, p3, &cmp33);

                            ulong bLen = (ulong)bmks[2].Length;
                            byte* pBmkPtr = p3;
                            nuint hOut = 0;
                            uint stOut = 0;
                            hrByBmk = IRowsetLocate_GetRowsByBookmark(locate, 0, 1, &bLen, &pBmkPtr, &hOut, &stOut);
                            if (hrByBmk >= 0 && hOut != 0)
                            {
                                NativeMemory.Clear(buf, 64);
                                _ = IRowset_GetData(rs, hOut, hAccB, buf);
                                byBmkId = *(int*)(buf + 32);
                                _ = IRowset_ReleaseRows(rs, 1, &hOut, null, null, null);
                            }

                            ulong gotAt = 0;
                            nuint* hAt = null;
                            hrAt = IRowsetLocate_GetRowsAt(locate, 0, 0, (ulong)bmks[2].Length, p3, 1, 1, &gotAt, &hAt);
                            if (hrAt >= 0 && gotAt > 0 && hAt is not null)
                            {
                                NativeMemory.Clear(buf, 64);
                                _ = IRowset_GetData(rs, hAt[0], hAccB, buf);
                                atPlus1Id = *(int*)(buf + 32);
                                _ = IRowset_ReleaseRows(rs, gotAt, hAt, null, null, null);
                                Marshal.FreeCoTaskMem((nint)hAt);
                            }
                        }
                    }
                    if (hAccB != 0) _ = IAccessor_ReleaseAccessor(acc, hAccB, null);

                    steps.Add(new NativeProbeStep
                    {
                        Name = "IRowsetLocate.bookmarks-Compare-GetRowsByBookmark-GetRowsAt",
                        Status = "OK",
                        Data = ToJson(new
                        {
                            hrCreateAcc = Hr(hrAccB),
                            fetchedIds = ids,
                            bookmarksHex = bmks.Select(Convert.ToHexStringLower).ToArray(),
                            compareRow0VsRow2 = new { hr = Hr(hrCmp13), dbCompare = cmp13 },
                            compareRow2VsRow2 = new { hr = Hr(hrCmp33), dbCompare = cmp33 },
                            getRowsByBookmarkRow2 = new { hr = Hr(hrByBmk), id = byBmkId },
                            getRowsAtRow2Plus1 = new { hr = Hr(hrAt), id = atPlus1Id },
                        }),
                    });
                }

                // 4. DBTYPE_IUNKNOWN / ISequentialStream read on Memo & LongBinary (Row 4) + write via SetData
                {
                    _ = IRowset_RestartPosition(rs, 0);
                    ulong got = 0;
                    nuint* hRows = null;
                    _ = IRowset_GetNextRows(rs, 0, 3 /* skip to row 4 */, 1, &got, &hRows);
                    object? memoRead = null;
                    object? binRead = null;
                    object? memoWrite = null;
                    if (got == 1 && hRows is not null)
                    {
                        // Read Memo as ISequentialStream
                        memoRead = ReadColumnAsStream(rs, acc, hRows[0], memoOrd, isUnicodeText: true);
                        // Read LongBinary as ISequentialStream
                        binRead = ReadColumnAsStream(rs, acc, hRows[0], binOrd, isUnicodeText: false);

                        // Write Memo via ISequentialStream + IRowsetChange::SetData
                        if (change != 0)
                        {
                            byte[] newMemoBytes = Encoding.Unicode.GetBytes("StreamWrittenMemo_12345");
                            using var inStream = new ComMemorySequentialStream(newMemoBytes);
                            DbObject dbObj = new() { Flags = 0 /* STGM_READ */, Iid = IID_ISequentialStream };
                            DbBinding bW = new()
                            {
                                Ordinal = memoOrd,
                                ObValue = 0,
                                ObLength = 8,
                                ObStatus = 16,
                                Object = &dbObj,
                                Part = DBPART_VALUE | DBPART_LENGTH | DBPART_STATUS,
                                MemOwner = DBMEMOWNER_CLIENTOWNED,
                                MaxLen = (ulong)sizeof(nint),
                                Type = DBTYPE_IUNKNOWN,
                            };
                            uint bSt = 0;
                            int hrAccW = IAccessor_CreateAccessor(acc, DBACCESSOR_ROWDATA, 1, &bW, 0, out nuint hAccW, &bSt);
                            byte* wBuf = stackalloc byte[32];
                            NativeMemory.Clear(wBuf, 32);
                            *(nint*)(wBuf + 0) = inStream.InterfacePtr;
                            *(ulong*)(wBuf + 8) = (ulong)newMemoBytes.Length;
                            *(uint*)(wBuf + 16) = 0; // DBSTATUS_S_OK
                            int hrSetData = hrAccW >= 0 ? IRowsetChange_SetData(change, hRows[0], hAccW, wBuf) : hrAccW;
                            uint writeStatus = *(uint*)(wBuf + 16);
                            if (hAccW != 0) _ = IAccessor_ReleaseAccessor(acc, hAccW, null);
                            var verifyRead = hrSetData >= 0 ? ReadColumnAsStream(rs, acc, hRows[0], memoOrd, isUnicodeText: true) : null;
                            memoWrite = new { hrCreateAcc = Hr(hrAccW), bindStatus = bSt, hrSetData = Hr(hrSetData), writeStatus, streamReadsCalled = inStream.ReadCalls, verifyRead };
                        }

                        _ = IRowset_ReleaseRows(rs, 1, hRows, null, null, null);
                        Marshal.FreeCoTaskMem((nint)hRows);
                    }
                    steps.Add(new NativeProbeStep
                    {
                        Name = "ISequentialStream.read-and-write-Memo-LongBinary",
                        Status = "OK",
                        Data = ToJson(new { memoRead, binRead, memoWrite }),
                    });
                }
            }
            finally
            {
                Rel(change);
                Rel(locate);
                Rel(colsInfo);
                Rel(acc);
                Rel(rs);
            }
        }
        finally
        {
            Rel(openRs);
            Rel(sess);
            Rel(ds);
        }
    }

    private static object ReadColumnAsStream(nint rs, nint acc, nuint hRow, ulong ordinal, bool isUnicodeText)
    {
        DbObject dbObj = new() { Flags = 0 /* STGM_READ */, Iid = IID_ISequentialStream };
        DbBinding b = new()
        {
            Ordinal = ordinal,
            ObValue = 0,
            ObLength = 8,
            ObStatus = 16,
            Object = &dbObj,
            Part = DBPART_VALUE | DBPART_LENGTH | DBPART_STATUS,
            MemOwner = DBMEMOWNER_CLIENTOWNED,
            MaxLen = (ulong)sizeof(nint),
            Type = DBTYPE_IUNKNOWN,
        };
        uint bSt = 0;
        int hrAcc = IAccessor_CreateAccessor(acc, DBACCESSOR_ROWDATA, 1, &b, 0, out nuint hAcc, &bSt);
        if (hrAcc < 0) return new { hrCreateAcc = Hr(hrAcc), bindStatus = bSt };
        try
        {
            byte* buf = stackalloc byte[32];
            NativeMemory.Clear(buf, 32);
            int hrGd = IRowset_GetData(rs, hRow, hAcc, buf);
            nint pStream = *(nint*)(buf + 0);
            ulong reportedLen = *(ulong*)(buf + 8);
            uint status = *(uint*)(buf + 16);
            if (hrGd < 0 || pStream == 0)
            {
                return new { hrCreateAcc = Hr(hrAcc), hrGetData = Hr(hrGd), reportedLen, status, streamPtrNonZero = pStream != 0 };
            }
            try
            {
                var chunkHresults = new List<string>();
                using var ms = new MemoryStream();
                byte* chunk = stackalloc byte[256];
                for (int k = 0; k < 200; k++)
                {
                    uint cbRead = 0;
                    int hrR = ISequentialStream_Read(pStream, chunk, 256, &cbRead);
                    if (chunkHresults.Count < 4 || hrR != 0 || cbRead < 256)
                    {
                        chunkHresults.Add($"{Hr(hrR)}:{cbRead}");
                    }
                    if (cbRead > 0) ms.Write(new ReadOnlySpan<byte>(chunk, (int)cbRead));
                    if (hrR != 0 || cbRead == 0) break;
                }
                byte[] all = ms.ToArray();
                string preview = isUnicodeText
                    ? Encoding.Unicode.GetString(all, 0, Math.Min(all.Length, 80))
                    : Convert.ToHexStringLower(all.AsSpan(0, Math.Min(all.Length, 24)));
                return new { hrCreateAcc = Hr(hrAcc), hrGetData = Hr(hrGd), reportedLen, status, totalBytesRead = all.Length, chunkSummary = chunkHresults, preview };
            }
            finally { Rel(pStream); }
        }
        finally { _ = IAccessor_ReleaseAccessor(acc, hAcc, null); }
    }

    // --- Scenario 3: OLE-PARAM, OLE-UPDATE, OLE-TXN ---
    private static void RunParamsUpdateTxn(List<NativeProbeStep> steps, string accdbPath)
    {
        nint ds = OpenDataSource(accdbPath, out int hrInit);
        nint sess = CreateSession(ds, out _);
        try
        {
            // 1. ICommandWithParameters (SetParameterInfo / GetParameterInfo / MapParameterNames) + Multi-Param-Set on Action & SELECT (NotModelled.OleDbMultiSetSelect)
            {
                var paramResults = new List<object>();

                // (a) Positional ? on SELECT + SetParameterInfo + GetParameterInfo + Execute
                {
                    nint cmd = CreateCommand(sess, out _);
                    nint prep = Qi(cmd, IID_ICommandPrepare);
                    nint cwp = Qi(cmd, IID_ICommandWithParameters);
                    nint acc = Qi(cmd, IID_IAccessor);
                    try
                    {
                        Guid dialect = DBGUID_DEFAULT;
                        fixed (char* sql = "SELECT ID, Code, Txt FROM Items WHERE ID = ?")
                        {
                            _ = ICommandText_SetCommandText(cmd, &dialect, sql);
                        }
                        int hrPrep = ICommandPrepare_Prepare(prep, 0);
                        ulong cntBefore = 0;
                        DbParamInfo* pInfoBefore = null;
                        char* pStrBefore = null;
                        int hrGetBefore = ICommandWithParameters_GetParameterInfo(cwp, &cntBefore, &pInfoBefore, &pStrBefore);
                        if (pInfoBefore is not null) Marshal.FreeCoTaskMem((nint)pInfoBefore);
                        if (pStrBefore is not null) Marshal.FreeCoTaskMem((nint)pStrBefore);

                        ulong ord1 = 1;
                        int hrSetInfo;
                        fixed (char* dsType = "DBTYPE_I4")
                        fixed (char* pName = "pId")
                        {
                            DbParamBindInfo pbi = new() { DataSourceType = dsType, Name = pName, ParamSize = 4, Flags = 1 /* ISINPUT */ };
                            hrSetInfo = ICommandWithParameters_SetParameterInfo(cwp, 1, &ord1, &pbi);
                        }
                        ulong cntAfter = 0;
                        DbParamInfo* pInfoAfter = null;
                        char* pStrAfter = null;
                        int hrGetAfter = ICommandWithParameters_GetParameterInfo(cwp, &cntAfter, &pInfoAfter, &pStrAfter);
                        var afterInfos = new List<object>();
                        if (hrGetAfter >= 0 && pInfoAfter is not null)
                        {
                            for (ulong i = 0; i < cntAfter; i++)
                            {
                                afterInfos.Add(new { ordinal = pInfoAfter[i].Ordinal, name = pInfoAfter[i].Name is not null ? Marshal.PtrToStringUni((nint)pInfoAfter[i].Name) : null, type = pInfoAfter[i].Type, paramSize = pInfoAfter[i].ParamSize, flags = pInfoAfter[i].Flags });
                            }
                            Marshal.FreeCoTaskMem((nint)pInfoAfter);
                            if (pStrAfter is not null) Marshal.FreeCoTaskMem((nint)pStrAfter);
                        }

                        // Multi-parameter set (cParamSets = 2) on SELECT -> settles NotModelled.OleDbMultiSetSelect!
                        DbBinding pb = new() { Ordinal = 1, ObValue = 0, ObStatus = 4, Part = DBPART_VALUE | DBPART_STATUS, MemOwner = DBMEMOWNER_CLIENTOWNED, ParamIO = DBPARAMIO_INPUT, MaxLen = 4, Type = DBTYPE_I4 };
                        _ = IAccessor_CreateAccessor(acc, DBACCESSOR_PARAMETERDATA, 1, &pb, 8, out nuint hParamAcc, null);
                        byte* pData = stackalloc byte[16];
                        *(int*)(pData + 0) = 1; *(uint*)(pData + 4) = 0;
                        *(int*)(pData + 8) = 2; *(uint*)(pData + 12) = 0;
                        DbParams dbpMulti = new() { Data = pData, ParamSets = 2, Accessor = hParamAcc };
                        Guid iidRs = IID_IRowset;
                        long aff = 0;
                        nint rsMulti = 0;
                        int hrMultiSel = ICommandText_Execute(cmd, 0, &iidRs, &dbpMulti, &aff, &rsMulti);
                        var multiSelErrs = hrMultiSel < 0 ? ReadOleDbErrors() : null;
                        int multiSelRows = 0;
                        if (hrMultiSel >= 0 && rsMulti != 0)
                        {
                            multiSelRows = DumpRowset(rsMulti, 10, "").Rows.Count;
                            Rel(rsMulti);
                        }
                        if (hParamAcc != 0) _ = IAccessor_ReleaseAccessor(acc, hParamAcc, null);

                        paramResults.Add(new
                        {
                            caseName = "positional-select-and-multi-set-select",
                            hrPrep = Hr(hrPrep),
                            getBeforeSetInfo = new { hr = Hr(hrGetBefore), count = cntBefore },
                            hrSetInfo = Hr(hrSetInfo),
                            getAfterSetInfo = new { hr = Hr(hrGetAfter), count = cntAfter, infos = afterInfos },
                            multiSetSelect = new { hr = Hr(hrMultiSel), rowsReturned = multiSelRows, errors = multiSelErrs },
                        });
                    }
                    finally { Rel(acc); Rel(cwp); Rel(prep); Rel(cmd); }
                }

                // (b) Multi-parameter set on Action INSERT INTO Seq (ID) VALUES (?)
                {
                    nint cmd = CreateCommand(sess, out _);
                    nint acc = Qi(cmd, IID_IAccessor);
                    try
                    {
                        Guid dialect = DBGUID_DEFAULT;
                        fixed (char* sql = "INSERT INTO Seq (ID) VALUES (?)")
                        {
                            _ = ICommandText_SetCommandText(cmd, &dialect, sql);
                        }
                        DbBinding pb = new() { Ordinal = 1, ObValue = 0, ObStatus = 4, Part = DBPART_VALUE | DBPART_STATUS, MemOwner = DBMEMOWNER_CLIENTOWNED, ParamIO = DBPARAMIO_INPUT, MaxLen = 4, Type = DBTYPE_I4 };
                        _ = IAccessor_CreateAccessor(acc, DBACCESSOR_PARAMETERDATA, 1, &pb, 8, out nuint hParamAcc, null);
                        byte* pData = stackalloc byte[16];
                        *(int*)(pData + 0) = 501; *(uint*)(pData + 4) = 0;
                        *(int*)(pData + 8) = 502; *(uint*)(pData + 12) = 0;
                        DbParams dbp = new() { Data = pData, ParamSets = 2, Accessor = hParamAcc };
                        Guid iidNull = Guid.Empty;
                        long aff = 0;
                        int hrAct = ICommandText_Execute(cmd, 0, &iidNull, &dbp, &aff, null);
                        if (hParamAcc != 0) _ = IAccessor_ReleaseAccessor(acc, hParamAcc, null);
                        paramResults.Add(new { caseName = "multi-set-action-insert", hr = Hr(hrAct), rowsAffected = aff, errors = hrAct < 0 ? ReadOleDbErrors() : null });
                    }
                    finally { Rel(acc); Rel(cmd); }
                }

                // (c) Named parameters on saved query QMulti (GetParameterInfo + MapParameterNames)
                {
                    nint cmd = CreateCommand(sess, out _);
                    nint prep = Qi(cmd, IID_ICommandPrepare);
                    nint cwp = Qi(cmd, IID_ICommandWithParameters);
                    try
                    {
                        Guid dialect = DBGUID_DEFAULT;
                        fixed (char* sql = "EXEC QMulti ?, ?, ?, ?, ?")
                        {
                            _ = ICommandText_SetCommandText(cmd, &dialect, sql);
                        }
                        int hrPrep = ICommandPrepare_Prepare(prep, 0);
                        ulong cnt = 0;
                        DbParamInfo* pInfo = null;
                        char* pStr = null;
                        int hrGet = ICommandWithParameters_GetParameterInfo(cwp, &cnt, &pInfo, &pStr);
                        var qmParams = new List<object>();
                        if (hrGet >= 0 && pInfo is not null)
                        {
                            for (ulong i = 0; i < cnt; i++)
                            {
                                qmParams.Add(new { ordinal = pInfo[i].Ordinal, name = pInfo[i].Name is not null ? Marshal.PtrToStringUni((nint)pInfo[i].Name) : null, type = pInfo[i].Type });
                            }
                            Marshal.FreeCoTaskMem((nint)pInfo);
                            if (pStr is not null) Marshal.FreeCoTaskMem((nint)pStr);
                        }
                        paramResults.Add(new { caseName = "saved-query-QMulti-GetParameterInfo", hrPrep = Hr(hrPrep), hrGet = Hr(hrGet), count = cnt, paramsInfo = qmParams });
                    }
                    finally { Rel(cwp); Rel(prep); Rel(cmd); }
                }

                steps.Add(new NativeProbeStep { Name = "ICommandWithParameters.and-multi-set", Status = "OK", Data = ToJson(paramResults) });
            }

            // 2. IRowsetChange (immediate SetData/InsertRow/DeleteRows) + IRowsetUpdate (Undo & Update)
            {
                nint openRs = Qi(sess, IID_IOpenRowset);
                try
                {
                    DbProp* updProps = stackalloc DbProp[3];
                    NativeMemory.Clear(updProps, (nuint)(3 * sizeof(DbProp)));
                    updProps[0] = MakeBoolProp(DBPROP_IRowsetChange, true, required: true);
                    updProps[1] = MakeBoolProp(DBPROP_IRowsetUpdate, true, required: false);
                    updProps[2] = MakeI4Prop(DBPROP_UPDATABILITY, 7 /* ALL */, required: false);
                    DbPropSet pset = new() { Properties = updProps, PropertyCount = 3, PropertySetGuid = DBPROPSET_ROWSET };
                    Guid iidRs = IID_IRowset;
                    nint rs = 0;
                    int hrOpen;
                    fixed (char* tbl = "Seq")
                    {
                        DbId tid = new() { Kind = 2, Name = tbl };
                        hrOpen = IOpenRowset_OpenRowset(openRs, 0, &tid, null, &iidRs, 1, &pset, &rs);
                    }
                    uint stChg = updProps[0].Status, stUpd = updProps[1].Status, stUpdatability = updProps[2].Status;
                    FreePropVariants(updProps, 3);

                    nint acc = Qi(rs, IID_IAccessor);
                    nint change = Qi(rs, IID_IRowsetChange);
                    nint update = Qi(rs, IID_IRowsetUpdate);
                    try
                    {
                        DbBinding bId = new() { Ordinal = 1, ObValue = 0, ObStatus = 4, Part = DBPART_VALUE | DBPART_STATUS, MemOwner = DBMEMOWNER_CLIENTOWNED, MaxLen = 4, Type = DBTYPE_I4 };
                        _ = IAccessor_CreateAccessor(acc, DBACCESSOR_ROWDATA, 1, &bId, 0, out nuint hAcc, null);
                        byte* buf = stackalloc byte[16];
                        *(int*)(buf + 0) = 701; *(uint*)(buf + 4) = 0;
                        int hrIns701 = IRowsetChange_InsertRow(change, 0, hAcc, buf, out nuint hNew701);

                        int hrUndo = -1;
                        int hrIns702 = -1, hrUpd = -1, hrDel = -1;
                        uint delStatus = 99;
                        if (update != 0)
                        {
                            ulong cUndo = 0; nuint* rUndo = null; uint* sUndo = null;
                            hrUndo = IRowsetUpdate_Undo(update, 0, 1, &hNew701, &cUndo, &rUndo, &sUndo);
                            if (rUndo is not null) Marshal.FreeCoTaskMem((nint)rUndo);
                            if (sUndo is not null) Marshal.FreeCoTaskMem((nint)sUndo);

                            *(int*)(buf + 0) = 702; *(uint*)(buf + 4) = 0;
                            hrIns702 = IRowsetChange_InsertRow(change, 0, hAcc, buf, out nuint hNew702);
                            ulong cUpd = 0; nuint* rUpd = null; uint* sUpd = null;
                            hrUpd = IRowsetUpdate_Update(update, 0, 1, &hNew702, &cUpd, &rUpd, &sUpd);
                            if (rUpd is not null) Marshal.FreeCoTaskMem((nint)rUpd);
                            if (sUpd is not null) Marshal.FreeCoTaskMem((nint)sUpd);
                            if (hNew702 != 0) _ = IRowset_ReleaseRows(rs, 1, &hNew702, null, null, null);
                        }
                        else
                        {
                            // Immediate mode: delete the inserted row 701 and insert 702
                            hrDel = IRowsetChange_DeleteRows(change, 0, 1, &hNew701, &delStatus);
                            *(int*)(buf + 0) = 702; *(uint*)(buf + 4) = 0;
                            hrIns702 = IRowsetChange_InsertRow(change, 0, hAcc, buf, out nuint hNew702);
                            if (hNew702 != 0) _ = IRowset_ReleaseRows(rs, 1, &hNew702, null, null, null);
                        }
                        if (hNew701 != 0) _ = IRowset_ReleaseRows(rs, 1, &hNew701, null, null, null);
                        if (hAcc != 0) _ = IAccessor_ReleaseAccessor(acc, hAcc, null);

                        steps.Add(new NativeProbeStep
                        {
                            Name = "IRowsetChange.and-IRowsetUpdate",
                            Status = Hr(hrOpen),
                            Hresult = Hr(hrOpen),
                            Data = ToJson(new
                            {
                                propStatuses = new { change = stChg, update = stUpd, updatability = stUpdatability },
                                hasIRowsetChange = change != 0,
                                hasIRowsetUpdate = update != 0,
                                hrInsert701 = Hr(hrIns701),
                                hrUndo701 = Hr(hrUndo),
                                hrDelete701 = Hr(hrDel),
                                delStatus,
                                hrInsert702 = Hr(hrIns702),
                                hrUpdate702 = Hr(hrUpd),
                            }),
                        });
                    }
                    finally { Rel(update); Rel(change); Rel(acc); Rel(rs); }
                }
                finally { Rel(openRs); }
            }

            // 3. ITransactionLocal: isolation levels, nested transactions, Commit/Abort options (settling all 3 NotModelled.OleDb*Transaction*!)
            {
                nint txn = Qi(sess, IID_ITransactionLocal);
                var txnCases = new List<object>();
                try
                {
                    // (a) Isolation levels matrix
                    foreach ((string isoName, int isoVal) in new[]
                    {
                        ("ISOLATIONLEVEL_CHAOS", 0x0010),
                        ("ISOLATIONLEVEL_READUNCOMMITTED", 0x0100),
                        ("ISOLATIONLEVEL_READCOMMITTED", 0x1000),
                        ("ISOLATIONLEVEL_REPEATABLEREAD", 0x10000),
                        ("ISOLATIONLEVEL_SERIALIZABLE", 0x100000),
                        ("ISOLATIONLEVEL_UNSPECIFIED", -1),
                    })
                    {
                        uint level = 0;
                        int hrStart = ITransactionLocal_StartTransaction(txn, isoVal, 0, 0, &level);
                        XactTransInfo xinfo = default;
                        int hrInfo = hrStart >= 0 ? ITransactionLocal_GetTransactionInfo(txn, &xinfo) : -1;
                        int hrAbort = hrStart >= 0 ? ITransactionLocal_Abort(txn, 0, 0, 0) : -1;
                        txnCases.Add(new
                        {
                            test = "isolation-" + isoName,
                            requestedIso = $"0x{isoVal:X}",
                            hrStart = Hr(hrStart),
                            level,
                            hrGetInfo = Hr(hrInfo),
                            effectiveIso = hrInfo >= 0 ? $"0x{xinfo.IsoLevel:X}" : null,
                            grfTcSupported = hrInfo >= 0 ? $"0x{xinfo.GrfTcSupported:X}" : null,
                            grfTcSupportedRetaining = hrInfo >= 0 ? $"0x{xinfo.GrfTcSupportedRetaining:X}" : null,
                            hrAbort = Hr(hrAbort),
                        });
                    }

                    // (b) Nested StartTransaction (settling NotModelled.OleDbNestedTransaction)
                    {
                        uint lvl1 = 0, lvl2 = 0, lvl3 = 0;
                        int hr1 = ITransactionLocal_StartTransaction(txn, 0x1000, 0, 0, &lvl1);
                        ExecActionSql(sess, "INSERT INTO Seq (ID) VALUES (801)");
                        int hr2 = ITransactionLocal_StartTransaction(txn, 0x1000, 0, 0, &lvl2);
                        ExecActionSql(sess, "INSERT INTO Seq (ID) VALUES (802)");
                        int hr3 = ITransactionLocal_StartTransaction(txn, 0x1000, 0, 0, &lvl3);
                        int hrAbort3 = hr3 >= 0 ? ITransactionLocal_Abort(txn, 0, 0, 0) : -1;
                        int hrAbort2 = hr2 >= 0 ? ITransactionLocal_Abort(txn, 0, 0, 0) : -1; // rollback 802, keep 801
                        int hrCommit1 = hr1 >= 0 ? ITransactionLocal_Commit(txn, 0, 2 /* XACTTC_SYNC */, 0) : -1;
                        txnCases.Add(new
                        {
                            test = "nested-transactions",
                            hrStart1 = Hr(hr1),
                            lvl1,
                            hrStart2 = Hr(hr2),
                            lvl2,
                            hrStart3 = Hr(hr3),
                            lvl3,
                            hrAbort3 = Hr(hrAbort3),
                            hrAbort2 = Hr(hrAbort2),
                            hrCommit1 = Hr(hrCommit1),
                        });
                    }

                    // (c) Commit/Abort options: fRetaining=1, grfTC=XACTTC_NONE(0)/SYNC_PHASEONE(1)/SYNC(2)/ASYNC(4)
                    foreach ((string optName, int retaining, uint grfTc, bool doCommit) in new[]
                    {
                        ("Commit-fRetaining=1-SYNC", 1, 2u, true),
                        ("Commit-fRetaining=0-NONE", 0, 0u, true),
                        ("Commit-fRetaining=0-PHASEONE", 0, 1u, true),
                        ("Commit-fRetaining=0-ASYNC", 0, 4u, true),
                        ("Abort-fRetaining=1", 1, 0u, false),
                    })
                    {
                        uint lvl = 0;
                        int hrS = ITransactionLocal_StartTransaction(txn, 0x1000, 0, 0, &lvl);
                        int hrOp = doCommit
                            ? ITransactionLocal_Commit(txn, retaining, grfTc, 0)
                            : ITransactionLocal_Abort(txn, 0, retaining, 0);
                        // Clean up any retained or still-active transaction
                        int hrCleanup = ITransactionLocal_Abort(txn, 0, 0, 0);
                        txnCases.Add(new { test = optName, hrStart = Hr(hrS), hrOp = Hr(hrOp), hrCleanup = Hr(hrCleanup) });
                    }
                }
                finally { Rel(txn); }

                // Verify persistence of 501, 502, 701, 702, 801, 802
                nint cmdChk = CreateCommand(sess, out _);
                object? persistedSeq = null;
                try
                {
                    Guid dialect = DBGUID_DEFAULT;
                    fixed (char* sql = "SELECT ID FROM Seq WHERE ID >= 500 ORDER BY ID")
                    {
                        _ = ICommandText_SetCommandText(cmdChk, &dialect, sql);
                    }
                    Guid iidRs = IID_IRowset;
                    long aff = 0;
                    nint rsChk = 0;
                    if (ICommandText_Execute(cmdChk, 0, &iidRs, null, &aff, &rsChk) >= 0 && rsChk != 0)
                    {
                        persistedSeq = DumpRowset(rsChk, 50, "").Rows;
                        Rel(rsChk);
                    }
                }
                finally { Rel(cmdChk); }

                steps.Add(new NativeProbeStep
                {
                    Name = "ITransactionLocal.isolation-nested-and-options",
                    Status = "OK",
                    Data = ToJson(new { hrInit = Hr(hrInit), txnCases, persistedIdsAbove500 = persistedSeq }),
                });
            }
        }
        finally
        {
            Rel(sess);
            Rel(ds);
        }
    }

    // --- Helpers ---
    private static nint OpenDataSource(string dbPath, out int hrInit)
    {
        hrInit = Native.CLSIDFromProgID(AceProvider, out Guid clsid);
        if (hrInit < 0) return 0;
        Guid iidInit = IID_IDBInitialize;
        hrInit = CoCreateInstance(ref clsid, 0, CLSCTX_INPROC_SERVER, ref iidInit, out nint ds);
        if (hrInit < 0 || ds == 0) return 0;

        nint props = Qi(ds, IID_IDBProperties);
        try
        {
            DbProp p = MakeBstrProp(DBPROP_INIT_DATASOURCE, dbPath, required: true);
            DbPropSet pset = new() { Properties = &p, PropertyCount = 1, PropertySetGuid = DBPROPSET_DBINIT };
            _ = IdBProperties_SetProperties(props, 1, &pset);
            FreePropVariants(&p, 1);
        }
        finally { Rel(props); }

        hrInit = IDBInitialize_Initialize(ds);
        return ds;
    }

    private static nint CreateSession(nint ds, out int hr)
    {
        hr = -1;
        if (ds == 0) return 0;
        nint cs = Qi(ds, IID_IDBCreateSession);
        if (cs == 0) return 0;
        try
        {
            Guid iid = IID_IUnknown;
            hr = IDBCreateSession_CreateSession(cs, 0, &iid, out nint sess);
            return sess;
        }
        finally { Rel(cs); }
    }

    private static nint CreateCommand(nint sess, out int hr)
    {
        hr = -1;
        if (sess == 0) return 0;
        nint cc = Qi(sess, IID_IDBCreateCommand);
        if (cc == 0) return 0;
        try
        {
            Guid iid = IID_ICommandText;
            hr = IDBCreateCommand_CreateCommand(cc, 0, &iid, out nint cmd);
            return cmd;
        }
        finally { Rel(cc); }
    }

    private static void ExecActionSql(nint sess, string sql)
    {
        nint cmd = CreateCommand(sess, out _);
        if (cmd == 0) return;
        try
        {
            Guid dialect = DBGUID_DEFAULT;
            fixed (char* pSql = sql) _ = ICommandText_SetCommandText(cmd, &dialect, pSql);
            Guid iidNull = Guid.Empty;
            long aff = 0;
            _ = ICommandText_Execute(cmd, 0, &iidNull, null, &aff, null);
        }
        finally { Rel(cmd); }
    }

    private static List<object> ReadProperties(nint propsPtr, Guid propSetGuid, uint[] propIds, string attemptDir)
    {
        var list = new List<object>();
        fixed (uint* pIds = propIds)
        {
            DbPropIdSet idSet = new() { PropertyIds = pIds, PropertyIdCount = (uint)propIds.Length, PropertySetGuid = propSetGuid };
            uint outCount = 0;
            DbPropSet* outSets = null;
            int hr = IDBProperties_GetProperties(propsPtr, 1, &idSet, &outCount, &outSets);
            if (hr >= 0 && outSets is not null)
            {
                for (uint s = 0; s < outCount; s++)
                {
                    DbProp* ps = outSets[s].Properties;
                    for (uint i = 0; i < outSets[s].PropertyCount; i++)
                    {
                        string? valStr = FormatVariant(&ps[i].Value, attemptDir);
                        list.Add(new { propId = $"0x{ps[i].PropertyId:X}", status = ps[i].Status, vt = ps[i].Value.Vt, value = valStr });
                        _ = VariantClear(&ps[i].Value);
                    }
                    if (ps is not null) Marshal.FreeCoTaskMem((nint)ps);
                }
                Marshal.FreeCoTaskMem((nint)outSets);
            }
            else
            {
                list.Add(new { hr = Hr(hr) });
            }
        }
        return list;
    }

    private static string? FormatVariant(OleVariant* v, string attemptDir) => v->Vt switch
    {
        0 => null, // VT_EMPTY
        1 => "<NULL>",
        2 => v->I2.ToString(CultureInfo.InvariantCulture),
        3 => v->I4.ToString(CultureInfo.InvariantCulture),
        11 => v->I2 != 0 ? "true" : "false",
        8 => v->Ptr != 0 ? (Marshal.PtrToStringBSTR(v->Ptr) ?? "").Replace(attemptDir, "<attempt>", StringComparison.OrdinalIgnoreCase) : "",
        _ => $"vt={v->Vt}",
    };

    private static object ReadOleDbErrors()
    {
        int hrGet = GetErrorInfo(0, out nint errInfo);
        if (hrGet != 0 || errInfo == 0)
        {
            return new { getErrorInfoHr = Hr(hrGet), present = false };
        }
        try
        {
            string? topDesc = ReadBstrGetter(errInfo, 5);
            string? topSrc = ReadBstrGetter(errInfo, 4);
            Guid topGuid = default;
            _ = ((delegate* unmanaged<nint, Guid*, int>)(*(nint**)errInfo)[3])(errInfo, &topGuid);

            nint errRecs = Qi(errInfo, IID_IErrorRecords);
            var records = new List<object>();
            if (errRecs != 0)
            {
                try
                {
                    uint count = 0;
                    int hrCnt = IErrorRecords_GetRecordCount(errRecs, &count);
                    for (uint i = 0; i < count; i++)
                    {
                        OleDbErrorInfoRec basic = default;
                        int hrBasic = IErrorRecords_GetBasicErrorInfo(errRecs, i, &basic);
                        nint recEi = 0;
                        int hrRecEi = IErrorRecords_GetErrorInfo(errRecs, i, 0x0409, &recEi);
                        string? desc = null, src = null;
                        if (hrRecEi >= 0 && recEi != 0)
                        {
                            desc = ReadBstrGetter(recEi, 5);
                            src = ReadBstrGetter(recEi, 4);
                            Rel(recEi);
                        }
                        nint sqlErr = 0;
                        Guid iidSqlErr = IID_ISQLErrorInfo;
                        int hrCust = IErrorRecords_GetCustomErrorObject(errRecs, i, &iidSqlErr, &sqlErr);
                        string? sqlState = null;
                        int nativeErr = 0;
                        if (hrCust >= 0 && sqlErr != 0)
                        {
                            nint bstrState = 0;
                            int hrSql = ((delegate* unmanaged<nint, nint*, int*, int>)(*(nint**)sqlErr)[3])(sqlErr, &bstrState, &nativeErr);
                            if (hrSql >= 0 && bstrState != 0)
                            {
                                sqlState = Marshal.PtrToStringBSTR(bstrState);
                                Marshal.FreeBSTR(bstrState);
                            }
                            Rel(sqlErr);
                        }
                        records.Add(new
                        {
                            index = i,
                            hrBasic = Hr(hrBasic),
                            hrError = Hr(basic.HrError),
                            minor = basic.Minor,
                            clsid = basic.Clsid.ToString("D"),
                            iid = basic.Iid.ToString("D"),
                            source = src,
                            description = desc,
                            customSqlErrorHr = Hr(hrCust),
                            sqlState,
                            nativeError = nativeErr,
                        });
                    }
                }
                finally { Rel(errRecs); }
            }
            return new { present = true, topGuid = topGuid.ToString("D"), topSource = topSrc, topDescription = topDesc, recordCount = records.Count, records };
        }
        finally { Rel(errInfo); }
    }

    private static string? ReadBstrGetter(nint errInfo, int slot)
    {
        nint bstr = 0;
        int hr = ((delegate* unmanaged<nint, nint*, int>)(*(nint**)errInfo)[slot])(errInfo, &bstr);
        if (hr < 0 || bstr == 0) return null;
        try { return Marshal.PtrToStringBSTR(bstr); }
        finally { Marshal.FreeBSTR(bstr); }
    }

    private sealed record ColDesc(ulong Ordinal, string Name, ushort Type, ulong Size, uint Flags);
    private sealed record RowsetDump(List<object> Columns, List<Dictionary<string, string?>> Rows, bool Truncated);

    private static List<ColDesc> ReadColumnsInfo(nint colsInfo)
    {
        var list = new List<ColDesc>();
        if (colsInfo == 0) return list;
        ulong count = 0;
        DbColumnInfo* infos = null;
        char* strings = null;
        int hr = IColumnsInfo_GetColumnInfo(colsInfo, &count, &infos, &strings);
        if (hr >= 0 && infos is not null)
        {
            for (ulong i = 0; i < count; i++)
            {
                string name = infos[i].Name is not null ? (Marshal.PtrToStringUni((nint)infos[i].Name) ?? "") : $"col{infos[i].Ordinal}";
                list.Add(new ColDesc(infos[i].Ordinal, name, infos[i].Type, infos[i].ColumnSize, infos[i].Flags));
            }
            Marshal.FreeCoTaskMem((nint)infos);
            if (strings is not null) Marshal.FreeCoTaskMem((nint)strings);
        }
        return list;
    }

    private static ulong FindOrdinal(List<ColDesc> cols, string name) =>
        cols.First(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)).Ordinal;

    private static RowsetDump DumpRowset(nint rs, int maxRows, string attemptDir)
    {
        nint colsInfo = Qi(rs, IID_IColumnsInfo);
        nint acc = Qi(rs, IID_IAccessor);
        try
        {
            List<ColDesc> allCols = ReadColumnsInfo(colsInfo);
            List<ColDesc> dataCols = allCols.Where(c => c.Ordinal > 0).ToList();
            var colJson = allCols.Select(c => (object)new { ordinal = c.Ordinal, name = c.Name, dbType = c.Type, size = c.Size, flags = $"0x{c.Flags:X}" }).ToList();
            if (dataCols.Count == 0) return new RowsetDump(colJson, [], false);

            // Bind every column as WSTR(256 chars = 512 bytes) + status + length (stride 528)
            const int Stride = 528;
            DbBinding[] bindings = new DbBinding[dataCols.Count];
            for (int i = 0; i < dataCols.Count; i++)
            {
                ulong baseOff = (ulong)(i * Stride);
                bindings[i] = new DbBinding
                {
                    Ordinal = dataCols[i].Ordinal,
                    ObValue = baseOff,
                    ObLength = baseOff + 512,
                    ObStatus = baseOff + 520,
                    Part = DBPART_VALUE | DBPART_LENGTH | DBPART_STATUS,
                    MemOwner = DBMEMOWNER_CLIENTOWNED,
                    MaxLen = 512,
                    Type = DBTYPE_WSTR,
                };
            }
            nuint hAcc;
            fixed (DbBinding* pB = bindings)
            {
                int hrAcc = IAccessor_CreateAccessor(acc, DBACCESSOR_ROWDATA, (ulong)bindings.Length, pB, 0, out hAcc, null);
                if (hrAcc < 0 || hAcc == 0) return new RowsetDump(colJson, [], false);
            }
            byte[] rowBuf = new byte[dataCols.Count * Stride];
            var rows = new List<Dictionary<string, string?>>();
            bool truncated = false;
            try
            {
                while (true)
                {
                    ulong got = 0;
                    nuint* hRows = null;
                    int hrN = IRowset_GetNextRows(rs, 0, 0, 16, &got, &hRows);
                    if (hrN < 0 || got == 0 || hRows is null) break;
                    try
                    {
                        for (ulong r = 0; r < got; r++)
                        {
                            if (rows.Count >= maxRows) { truncated = true; break; }
                            Array.Clear(rowBuf);
                            fixed (byte* pBuf = rowBuf)
                            {
                                _ = IRowset_GetData(rs, hRows[r], hAcc, pBuf);
                                var dict = new Dictionary<string, string?>(StringComparer.Ordinal);
                                for (int c = 0; c < dataCols.Count; c++)
                                {
                                    int off = c * Stride;
                                    uint status = *(uint*)(pBuf + off + 520);
                                    string? val = status switch
                                    {
                                        0 or 4 => Marshal.PtrToStringUni((nint)(pBuf + off)),
                                        3 => null, // DBSTATUS_S_ISNULL
                                        _ => $"<status:{status}>",
                                    };
                                    if (val is not null && !string.IsNullOrEmpty(attemptDir))
                                    {
                                        val = val.Replace(attemptDir, "<attempt>", StringComparison.OrdinalIgnoreCase);
                                    }
                                    dict[dataCols[c].Name] = val;
                                }
                                rows.Add(dict);
                            }
                        }
                    }
                    finally
                    {
                        _ = IRowset_ReleaseRows(rs, got, hRows, null, null, null);
                        Marshal.FreeCoTaskMem((nint)hRows);
                    }
                    if (truncated) break;
                }
            }
            finally { _ = IAccessor_ReleaseAccessor(acc, hAcc, null); }
            return new RowsetDump(colJson, rows, truncated);
        }
        finally { Rel(acc); Rel(colsInfo); }
    }

    private static DbProp MakeBstrProp(uint id, string value, bool required) => new()
    {
        PropertyId = id,
        Options = required ? 0u : 1u,
        Value = new OleVariant { Vt = 8, Ptr = Marshal.StringToBSTR(value) },
    };

    private static DbProp MakeI4Prop(uint id, int value, bool required) => new()
    {
        PropertyId = id,
        Options = required ? 0u : 1u,
        Value = new OleVariant { Vt = 3, I4 = value },
    };

    private static DbProp MakeBoolProp(uint id, bool value, bool required) => new()
    {
        PropertyId = id,
        Options = required ? 0u : 1u,
        Value = new OleVariant { Vt = 11, I2 = value ? (short)-1 : (short)0 },
    };

    private static void FreePropVariants(DbProp* props, int count)
    {
        for (int i = 0; i < count; i++) _ = VariantClear(&props[i].Value);
    }

    private static nint Qi(nint unk, Guid iid)
    {
        if (unk == 0) return 0;
        return Native.QueryInterface(unk, iid, out nint p) >= 0 ? p : 0;
    }

    private static void Rel(nint unk)
    {
        if (unk != 0) _ = Native.Release(unk);
    }

    // --- COM vtable call wrappers (verified against Windows SDK 10.0.26100.0\um\oledb.h & msdasc.h) ---
    private static int IDataInitialize_GetDataSource(nint self, nint outer, uint clsCtx, char* initStr, Guid* iid, nint* dsOut) =>
        ((delegate* unmanaged<nint, nint, uint, char*, Guid*, nint*, int>)(*(nint**)self)[3])(self, outer, clsCtx, initStr, iid, dsOut);

    private static int IDBInitialize_Initialize(nint self) =>
        ((delegate* unmanaged<nint, int>)(*(nint**)self)[3])(self);

    private static int IDBProperties_GetProperties(nint self, uint idSetCount, DbPropIdSet* idSets, uint* outCount, DbPropSet** outSets) =>
        ((delegate* unmanaged<nint, uint, DbPropIdSet*, uint*, DbPropSet**, int>)(*(nint**)self)[3])(self, idSetCount, idSets, outCount, outSets);

    private static int IdBProperties_SetProperties(nint self, uint setCount, DbPropSet* sets) =>
        ((delegate* unmanaged<nint, uint, DbPropSet*, int>)(*(nint**)self)[5])(self, setCount, sets);

    private static int IDBCreateSession_CreateSession(nint self, nint outer, Guid* iid, out nint sess)
    {
        nint p = 0;
        int hr = ((delegate* unmanaged<nint, nint, Guid*, nint*, int>)(*(nint**)self)[3])(self, outer, iid, &p);
        sess = p;
        return hr;
    }

    private static int IOpenRowset_OpenRowset(nint self, nint outer, DbId* tbl, DbId* idx, Guid* iid, uint pCount, DbPropSet* pSets, nint* rsOut) =>
        ((delegate* unmanaged<nint, nint, DbId*, DbId*, Guid*, uint, DbPropSet*, nint*, int>)(*(nint**)self)[3])(self, outer, tbl, idx, iid, pCount, pSets, rsOut);

    private static int IDBCreateCommand_CreateCommand(nint self, nint outer, Guid* iid, out nint cmd)
    {
        nint p = 0;
        int hr = ((delegate* unmanaged<nint, nint, Guid*, nint*, int>)(*(nint**)self)[3])(self, outer, iid, &p);
        cmd = p;
        return hr;
    }

    private static int IDBSchemaRowset_GetRowset(nint self, nint outer, Guid* schema, uint cRes, OleVariant* rRes, Guid* iid, uint cSets, DbPropSet* pSets, nint* rsOut) =>
        ((delegate* unmanaged<nint, nint, Guid*, uint, OleVariant*, Guid*, uint, DbPropSet*, nint*, int>)(*(nint**)self)[3])(self, outer, schema, cRes, rRes, iid, cSets, pSets, rsOut);

    private static int IDBSchemaRowset_GetSchemas(nint self, uint* cSchemas, Guid** pSchemas, uint** pMasks) =>
        ((delegate* unmanaged<nint, uint*, Guid**, uint**, int>)(*(nint**)self)[4])(self, cSchemas, pSchemas, pMasks);

    private static int ITransactionLocal_Commit(nint self, int retaining, uint grfTc, uint grfRm) =>
        ((delegate* unmanaged<nint, int, uint, uint, int>)(*(nint**)self)[3])(self, retaining, grfTc, grfRm);

    private static int ITransactionLocal_Abort(nint self, nint reason, int retaining, int async) =>
        ((delegate* unmanaged<nint, nint, int, int, int>)(*(nint**)self)[4])(self, reason, retaining, async);

    private static int ITransactionLocal_GetTransactionInfo(nint self, XactTransInfo* info) =>
        ((delegate* unmanaged<nint, XactTransInfo*, int>)(*(nint**)self)[5])(self, info);

    private static int ITransactionLocal_StartTransaction(nint self, int isoLevel, uint isoFlags, nint options, uint* level) =>
        ((delegate* unmanaged<nint, int, uint, nint, uint*, int>)(*(nint**)self)[7])(self, isoLevel, isoFlags, options, level);

    private static int ICommandText_Execute(nint self, nint outer, Guid* iid, DbParams* pParams, long* rowsAff, nint* rsOut) =>
        ((delegate* unmanaged<nint, nint, Guid*, DbParams*, long*, nint*, int>)(*(nint**)self)[4])(self, outer, iid, pParams, rowsAff, rsOut);

    private static int ICommandText_SetCommandText(nint self, Guid* dialect, char* cmdText) =>
        ((delegate* unmanaged<nint, Guid*, char*, int>)(*(nint**)self)[7])(self, dialect, cmdText);

    private static int ICommandPrepare_Prepare(nint self, uint expectedRuns) =>
        ((delegate* unmanaged<nint, uint, int>)(*(nint**)self)[3])(self, expectedRuns);

    private static int ICommandWithParameters_GetParameterInfo(nint self, ulong* cParams, DbParamInfo** pInfo, char** pNames) =>
        ((delegate* unmanaged<nint, ulong*, DbParamInfo**, char**, int>)(*(nint**)self)[3])(self, cParams, pInfo, pNames);

    private static int ICommandWithParameters_SetParameterInfo(nint self, ulong cParams, ulong* ordinals, DbParamBindInfo* infos) =>
        ((delegate* unmanaged<nint, ulong, ulong*, DbParamBindInfo*, int>)(*(nint**)self)[5])(self, cParams, ordinals, infos);

    private static int IAccessor_CreateAccessor(nint self, uint flags, ulong cBindings, DbBinding* bindings, ulong rowSize, out nuint hAcc, uint* statuses)
    {
        nuint h = 0;
        int hr = ((delegate* unmanaged<nint, uint, ulong, DbBinding*, ulong, nuint*, uint*, int>)(*(nint**)self)[4])(self, flags, cBindings, bindings, rowSize, &h, statuses);
        hAcc = h;
        return hr;
    }

    private static int IAccessor_ReleaseAccessor(nint self, nuint hAcc, uint* refCount) =>
        ((delegate* unmanaged<nint, nuint, uint*, int>)(*(nint**)self)[6])(self, hAcc, refCount);

    private static int IColumnsInfo_GetColumnInfo(nint self, ulong* cCols, DbColumnInfo** pInfo, char** pStrings) =>
        ((delegate* unmanaged<nint, ulong*, DbColumnInfo**, char**, int>)(*(nint**)self)[3])(self, cCols, pInfo, pStrings);

    private static int IRowset_AddRefRows(nint self, ulong cRows, nuint* hRows, uint* refCounts, uint* statuses) =>
        ((delegate* unmanaged<nint, ulong, nuint*, uint*, uint*, int>)(*(nint**)self)[3])(self, cRows, hRows, refCounts, statuses);

    private static int IRowset_GetData(nint self, nuint hRow, nuint hAcc, byte* pData) =>
        ((delegate* unmanaged<nint, nuint, nuint, byte*, int>)(*(nint**)self)[4])(self, hRow, hAcc, pData);

    private static int IRowset_GetNextRows(nint self, nuint hChapter, long offset, long cRows, ulong* obtained, nuint** hRows) =>
        ((delegate* unmanaged<nint, nuint, long, long, ulong*, nuint**, int>)(*(nint**)self)[5])(self, hChapter, offset, cRows, obtained, hRows);

    private static int IRowset_ReleaseRows(nint self, ulong cRows, nuint* hRows, uint* options, uint* refCounts, uint* statuses) =>
        ((delegate* unmanaged<nint, ulong, nuint*, uint*, uint*, uint*, int>)(*(nint**)self)[6])(self, cRows, hRows, options, refCounts, statuses);

    private static int IRowset_RestartPosition(nint self, nuint hChapter) =>
        ((delegate* unmanaged<nint, nuint, int>)(*(nint**)self)[7])(self, hChapter);

    private static int IRowsetLocate_Compare(nint self, nuint hChapter, ulong cb1, byte* b1, ulong cb2, byte* b2, uint* comp) =>
        ((delegate* unmanaged<nint, nuint, ulong, byte*, ulong, byte*, uint*, int>)(*(nint**)self)[8])(self, hChapter, cb1, b1, cb2, b2, comp);

    private static int IRowsetLocate_GetRowsAt(nint self, nuint hRes, nuint hChapter, ulong cbBmk, byte* pBmk, long offset, long cRows, ulong* obtained, nuint** hRows) =>
        ((delegate* unmanaged<nint, nuint, nuint, ulong, byte*, long, long, ulong*, nuint**, int>)(*(nint**)self)[9])(self, hRes, hChapter, cbBmk, pBmk, offset, cRows, obtained, hRows);

    private static int IRowsetLocate_GetRowsByBookmark(nint self, nuint hChapter, ulong cRows, ulong* cbBmks, byte** pBmks, nuint* hRows, uint* statuses) =>
        ((delegate* unmanaged<nint, nuint, ulong, ulong*, byte**, nuint*, uint*, int>)(*(nint**)self)[10])(self, hChapter, cRows, cbBmks, pBmks, hRows, statuses);

    private static int IRowsetChange_DeleteRows(nint self, nuint hChapter, ulong cRows, nuint* hRows, uint* statuses) =>
        ((delegate* unmanaged<nint, nuint, ulong, nuint*, uint*, int>)(*(nint**)self)[3])(self, hChapter, cRows, hRows, statuses);

    private static int IRowsetChange_SetData(nint self, nuint hRow, nuint hAcc, byte* pData) =>
        ((delegate* unmanaged<nint, nuint, nuint, byte*, int>)(*(nint**)self)[4])(self, hRow, hAcc, pData);

    private static int IRowsetChange_InsertRow(nint self, nuint hChapter, nuint hAcc, byte* pData, out nuint hRow)
    {
        nuint h = 0;
        int hr = ((delegate* unmanaged<nint, nuint, nuint, byte*, nuint*, int>)(*(nint**)self)[5])(self, hChapter, hAcc, pData, &h);
        hRow = h;
        return hr;
    }

    private static int IRowsetUpdate_Undo(nint self, nuint hChapter, ulong cRows, nuint* hRows, ulong* cUndone, nuint** rUndone, uint** statuses) =>
        ((delegate* unmanaged<nint, nuint, ulong, nuint*, ulong*, nuint**, uint**, int>)(*(nint**)self)[9])(self, hChapter, cRows, hRows, cUndone, rUndone, statuses);

    private static int IRowsetUpdate_Update(nint self, nuint hChapter, ulong cRows, nuint* hRows, ulong* cFailed, nuint** rFailed, uint** statuses) =>
        ((delegate* unmanaged<nint, nuint, ulong, nuint*, ulong*, nuint**, uint**, int>)(*(nint**)self)[10])(self, hChapter, cRows, hRows, cFailed, rFailed, statuses);

    private static int ISequentialStream_Read(nint self, byte* pv, uint cb, uint* pcbRead) =>
        ((delegate* unmanaged<nint, byte*, uint, uint*, int>)(*(nint**)self)[3])(self, pv, cb, pcbRead);

    private static int IErrorRecords_GetBasicErrorInfo(nint self, uint recNum, OleDbErrorInfoRec* info) =>
        ((delegate* unmanaged<nint, uint, OleDbErrorInfoRec*, int>)(*(nint**)self)[4])(self, recNum, info);

    private static int IErrorRecords_GetCustomErrorObject(nint self, uint recNum, Guid* iid, nint* ppObj) =>
        ((delegate* unmanaged<nint, uint, Guid*, nint*, int>)(*(nint**)self)[5])(self, recNum, iid, ppObj);

    private static int IErrorRecords_GetErrorInfo(nint self, uint recNum, uint lcid, nint* ppErrInfo) =>
        ((delegate* unmanaged<nint, uint, uint, nint*, int>)(*(nint**)self)[6])(self, recNum, lcid, ppErrInfo);

    private static int IErrorRecords_GetRecordCount(nint self, uint* count) =>
        ((delegate* unmanaged<nint, uint*, int>)(*(nint**)self)[8])(self, count);

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(ref Guid clsid, nint unkOuter, uint clsCtx, ref Guid iid, out nint ppv);

    [DllImport("oleaut32.dll")]
    private static extern int VariantClear(OleVariant* pvarg);

    [DllImport("oleaut32.dll")]
    private static extern int GetErrorInfo(uint dwReserved, out nint pperrinfo);

    // --- Minimal COM ISequentialStream implementation for testing IRowsetChange::SetData stream write ---
    private sealed class ComMemorySequentialStream : IDisposable
    {
        private static readonly nint Vtable = BuildVtable();
        private readonly byte[] _data;
        private int _pos;
        private int _refCount = 1;
        private GCHandle _handle;
        private nint* _comObj;

        public int ReadCalls { get; private set; }
        public nint InterfacePtr => (nint)_comObj;

        public ComMemorySequentialStream(byte[] data)
        {
            _data = data;
            _handle = GCHandle.Alloc(this);
            _comObj = (nint*)NativeMemory.AllocZeroed(2, (nuint)sizeof(nint));
            _comObj[0] = Vtable;
            _comObj[1] = GCHandle.ToIntPtr(_handle);
        }

        public void Dispose()
        {
            if (_comObj is not null)
            {
                NativeMemory.Free(_comObj);
                _comObj = null;
            }
            if (_handle.IsAllocated) _handle.Free();
        }

        private static nint BuildVtable()
        {
            nint* t = (nint*)NativeMemory.AllocZeroed(5, (nuint)sizeof(nint));
            t[0] = (nint)(delegate* unmanaged<nint, Guid*, nint*, int>)&QiEntry;
            t[1] = (nint)(delegate* unmanaged<nint, uint>)&AddRefEntry;
            t[2] = (nint)(delegate* unmanaged<nint, uint>)&ReleaseEntry;
            t[3] = (nint)(delegate* unmanaged<nint, byte*, uint, uint*, int>)&ReadEntry;
            t[4] = (nint)(delegate* unmanaged<nint, byte*, uint, uint*, int>)&WriteEntry;
            return (nint)t;
        }

        private static ComMemorySequentialStream Recover(nint self) => (ComMemorySequentialStream)GCHandle.FromIntPtr(((nint*)self)[1]).Target!;

        [UnmanagedCallersOnly]
        private static int QiEntry(nint self, Guid* iid, nint* ppv)
        {
            if (*iid == IID_IUnknown || *iid == IID_ISequentialStream)
            {
                *ppv = self;
                Interlocked.Increment(ref Recover(self)._refCount);
                return 0;
            }
            *ppv = 0;
            return unchecked((int)0x80004002); // E_NOINTERFACE
        }

        [UnmanagedCallersOnly]
        private static uint AddRefEntry(nint self) => (uint)Interlocked.Increment(ref Recover(self)._refCount);

        [UnmanagedCallersOnly]
        private static uint ReleaseEntry(nint self) => (uint)Interlocked.Decrement(ref Recover(self)._refCount);

        [UnmanagedCallersOnly]
        private static int ReadEntry(nint self, byte* pv, uint cb, uint* pcbRead)
        {
            ComMemorySequentialStream s = Recover(self);
            s.ReadCalls++;
            int avail = Math.Max(0, s._data.Length - s._pos);
            int take = (int)Math.Min((uint)avail, cb);
            if (take > 0)
            {
                s._data.AsSpan(s._pos, take).CopyTo(new Span<byte>(pv, take));
                s._pos += take;
            }
            if (pcbRead is not null) *pcbRead = (uint)take;
            return (uint)take == cb ? 0 : 1; // S_OK or S_FALSE
        }

        [UnmanagedCallersOnly]
        private static int WriteEntry(nint self, byte* pv, uint cb, uint* pcbWritten) => unchecked((int)0x80030005);
    }

    // --- Windows x64 OLE DB ABI structs (matching oledb.h) ---
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct OleVariant
    {
        [FieldOffset(0)] public ushort Vt;
        [FieldOffset(8)] public short I2;
        [FieldOffset(8)] public int I4;
        [FieldOffset(8)] public nint Ptr;
    }

    [StructLayout(LayoutKind.Explicit, Size = 32)]
    private struct DbId
    {
        [FieldOffset(0)] public Guid Guid;
        [FieldOffset(16)] public uint Kind;
        [FieldOffset(24)] public char* Name;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DbProp
    {
        public uint PropertyId;
        public uint Options;
        public uint Status;
        public DbId ColId;
        public OleVariant Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DbPropSet
    {
        public DbProp* Properties;
        public uint PropertyCount;
        public Guid PropertySetGuid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DbPropIdSet
    {
        public uint* PropertyIds;
        public uint PropertyIdCount;
        public Guid PropertySetGuid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DbObject
    {
        public uint Flags;
        public Guid Iid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DbBinding
    {
        public ulong Ordinal;
        public ulong ObValue;
        public ulong ObLength;
        public ulong ObStatus;
        public nint TypeInfo;
        public DbObject* Object;
        public nint BindExt;
        public uint Part;
        public uint MemOwner;
        public uint ParamIO;
        public ulong MaxLen;
        public uint Flags;
        public ushort Type;
        public byte Precision;
        public byte Scale;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DbColumnInfo
    {
        public char* Name;
        public nint TypeInfo;
        public ulong Ordinal;
        public uint Flags;
        public ulong ColumnSize;
        public ushort Type;
        public byte Precision;
        public byte Scale;
        public DbId ColumnId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DbParams
    {
        public byte* Data;
        public ulong ParamSets;
        public nuint Accessor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DbParamBindInfo
    {
        public char* DataSourceType;
        public char* Name;
        public ulong ParamSize;
        public uint Flags;
        public byte Precision;
        public byte Scale;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DbParamInfo
    {
        public uint Flags;
        public ulong Ordinal;
        public char* Name;
        public nint TypeInfo;
        public ulong ParamSize;
        public ushort Type;
        public byte Precision;
        public byte Scale;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OleDbErrorInfoRec
    {
        public int HrError;
        public uint Minor;
        public Guid Clsid;
        public Guid Iid;
        public int DispId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XactTransInfo
    {
        public Guid Uow;
        public int IsoLevel;
        public uint IsoFlags;
        public uint GrfTcSupported;
        public uint GrfRmSupported;
        public uint GrfTcSupportedRetaining;
        public uint GrfRmSupportedRetaining;
    }
}
