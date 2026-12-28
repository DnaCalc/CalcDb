using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using CalcDb.Com.Activation;
using CalcDb.Com.Com;
using CalcDb.Com.Host;
using CalcDb.Com.OleDb;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Construction-slice tests for <c>W-L5/commands-updates-consumers</c> (<c>wqqp</c>; II-14 §§27–30, §38;
/// II-16 §23; A-02 R-OLEDB-1: <c>OLE-PARAM</c>, <c>OLE-UPDATE</c>, <c>OLE-TXN</c>, <c>OLE-STREAM</c>,
/// <c>OLE-ERROR</c>, <c>OLE-MANAGED</c>; <c>T-PLAT-51</c>, <c>T-PLAT-54..57</c>).
/// Exercises CalcDb's independent x64 OLE DB provider directly over real <c>.accdb</c> and Jet 4 <c>.mdb</c> copies
/// with canary-guarded buffers, verifying zero coupling to DAO/ADO/ODBC and honest provenance
/// (<see cref="OleDbVerificationLane.DirectVtableConstructedModel"/>; external .NET 4.8 / .NET 10
/// <c>System.Data.OleDb</c> COM activation stays a separate consumer qualification lane).
/// </summary>
public sealed unsafe class OleDbCommandsUpdatesTests
{
    private const string OleDbV2AccdbSha = "3616122cce29bd4b057713e17102cbcde53bad9f8f4f28fb479849313e87615e"; // r-oledb-odbc-v2-accdb.accdb
    private const string OleDbV2MdbSha = "7bd7ceb48b5ea4897446fa758617b0f44b31a4aa4fe744c07dcb05ddbc8a523c";   // r-oledb-odbc-v2-mdb.mdb

    private static string ExtractFixture(string dir, string fileName, string sha256)
    {
        byte[] bytes = ArtifactStore.ForRepository(DeclarationGenerationTests.Root()).ReadAll(sha256);
        string path = Path.Combine(dir, fileName);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    // --- Raw x64 COM vtable helpers ---

    private static int Qi(nint unk, Guid iid, out nint ppv)
    {
        nint res = 0;
        int hr = ((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)unk)[0])(unk, &iid, &res);
        ppv = res;
        return hr;
    }

    private static uint Release(nint unk) =>
        unk == 0 ? 0 : ((delegate* unmanaged<nint, uint>)(*(nint**)unk)[2])(unk);

    private static int CfCreateInstance(nint cf, nint outer, Guid iid, out nint ppv)
    {
        nint res = 0;
        int hr = ((delegate* unmanaged<nint, nint, Guid*, nint*, int>)(*(nint**)cf)[3])(cf, outer, &iid, &res);
        ppv = res;
        return hr;
    }

    private static int DbInitInitialize(nint dbInit) =>
        ((delegate* unmanaged<nint, int>)(*(nint**)dbInit)[3])(dbInit);

    private static int DbPropsSetProperties(nint dbProps, uint setCount, DbPropSet* sets) =>
        ((delegate* unmanaged<nint, uint, DbPropSet*, int>)(*(nint**)dbProps)[5])(dbProps, setCount, sets);

    private static int CreateSession(nint createSess, nint outer, Guid iid, out nint sessOut)
    {
        nint s = 0;
        int hr = ((delegate* unmanaged<nint, nint, Guid*, nint*, int>)(*(nint**)createSess)[3])(createSess, outer, &iid, &s);
        sessOut = s;
        return hr;
    }

    private static int CreateCommand(nint createCmd, nint outer, Guid iid, out nint cmdOut)
    {
        nint c = 0;
        int hr = ((delegate* unmanaged<nint, nint, Guid*, nint*, int>)(*(nint**)createCmd)[3])(createCmd, outer, &iid, &c);
        cmdOut = c;
        return hr;
    }

    private static int OpenRowset(nint openRs, nint outer, DbId* tableId, DbId* indexId, Guid iid, uint propSetCount, DbPropSet* propSets, out nint rsOut)
    {
        nint r = 0;
        int hr = ((delegate* unmanaged<nint, nint, DbId*, DbId*, Guid*, uint, DbPropSet*, nint*, int>)(*(nint**)openRs)[3])(openRs, outer, tableId, indexId, &iid, propSetCount, propSets, &r);
        rsOut = r;
        return hr;
    }

    // ICommand / ICommandText
    private static int CmdCancel(nint cmd) => ((delegate* unmanaged<nint, int>)(*(nint**)cmd)[3])(cmd);
    private static int CmdExecute(nint cmd, nint outer, Guid iid, DbParams* pParams, out long rowsAffected, out nint rowset)
    {
        long ra = 0;
        nint rs = 0;
        int hr = ((delegate* unmanaged<nint, nint, Guid*, DbParams*, long*, nint*, int>)(*(nint**)cmd)[4])(cmd, outer, &iid, pParams, &ra, &rs);
        rowsAffected = ra;
        rowset = rs;
        return hr;
    }
    private static int CmdSetText(nint cmdText, Guid dialect, string? sql)
    {
        fixed (char* pSql = sql)
        {
            return ((delegate* unmanaged<nint, Guid*, char*, int>)(*(nint**)cmdText)[7])(cmdText, &dialect, pSql);
        }
    }
    private static int CmdGetText(nint cmdText, ref Guid dialect, out string? sql)
    {
        Guid d = dialect;
        char* p = null;
        int hr = ((delegate* unmanaged<nint, Guid*, char**, int>)(*(nint**)cmdText)[6])(cmdText, &d, &p);
        dialect = d;
        sql = p is null ? null : Marshal.PtrToStringUni((nint)p);
        if (p is not null) OleDbTaskMem.CoTaskMemFree(p);
        return hr;
    }

    // ICommandProperties / ICommandPrepare / ICommandWithParameters
    private static int CmdPropsSet(nint cp, uint setCount, DbPropSet* sets) =>
        ((delegate* unmanaged<nint, uint, DbPropSet*, int>)(*(nint**)cp)[4])(cp, setCount, sets);
    private static int CmdPrepare(nint prep, uint expectedRuns) =>
        ((delegate* unmanaged<nint, uint, int>)(*(nint**)prep)[3])(prep, expectedRuns);
    private static int CmdUnprepare(nint prep) =>
        ((delegate* unmanaged<nint, int>)(*(nint**)prep)[4])(prep);
    private static int CmdGetParamInfo(nint cwp, out ulong count, out DbParamInfo* infos, out char* namesBuf)
    {
        ulong c = 0;
        DbParamInfo* inf = null;
        char* nb = null;
        int hr = ((delegate* unmanaged<nint, ulong*, DbParamInfo**, char**, int>)(*(nint**)cwp)[3])(cwp, &c, &inf, &nb);
        count = c;
        infos = inf;
        namesBuf = nb;
        return hr;
    }
    private static int CmdMapParamNames(nint cwp, ulong count, char** names, long* ordinals) =>
        ((delegate* unmanaged<nint, ulong, char**, long*, int>)(*(nint**)cwp)[4])(cwp, count, names, ordinals);
    private static int CmdSetParamInfo(nint cwp, ulong count, ulong* ordinals, DbParamBindInfo* infos) =>
        ((delegate* unmanaged<nint, ulong, ulong*, DbParamBindInfo*, int>)(*(nint**)cwp)[5])(cwp, count, ordinals, infos);

    // IAccessor / IColumnsInfo / IRowset / IRowsetInfo / IRowsetLocate
    private static int AccCreate(nint acc, uint flags, ulong count, DbBinding* bindings, ulong cbRowSize, out nuint handle, uint* statuses = null)
    {
        nuint h = 0;
        int hr = ((delegate* unmanaged<nint, uint, ulong, DbBinding*, ulong, nuint*, uint*, int>)(*(nint**)acc)[4])(acc, flags, count, bindings, cbRowSize, &h, statuses);
        handle = h;
        return hr;
    }
    private static int AccRelease(nint acc, nuint handle, out uint refCount)
    {
        uint rc = 0;
        int hr = ((delegate* unmanaged<nint, nuint, uint*, int>)(*(nint**)acc)[6])(acc, handle, &rc);
        refCount = rc;
        return hr;
    }
    private static int ColsGetInfo(nint ci, out ulong count, out DbColumnInfo* infos, out char* strings)
    {
        ulong c = 0;
        DbColumnInfo* inf = null;
        char* s = null;
        int hr = ((delegate* unmanaged<nint, ulong*, DbColumnInfo**, char**, int>)(*(nint**)ci)[3])(ci, &c, &inf, &s);
        count = c;
        infos = inf;
        strings = s;
        return hr;
    }
    private static int RsGetData(nint rs, nuint hRow, nuint hAcc, byte* pData) =>
        ((delegate* unmanaged<nint, nuint, nuint, byte*, int>)(*(nint**)rs)[4])(rs, hRow, hAcc, pData);
    private static int RsGetNextRows(nint rs, nuint chapter, long offset, long cRows, out ulong obtained, ref nuint* handles)
    {
        ulong obt = 0;
        nuint* h = handles;
        int hr = ((delegate* unmanaged<nint, nuint, long, long, ulong*, nuint**, int>)(*(nint**)rs)[5])(rs, chapter, offset, cRows, &obt, &h);
        obtained = obt;
        handles = h;
        return hr;
    }
    private static int RsReleaseRows(nint rs, ulong count, nuint* handles, uint* statuses = null) =>
        ((delegate* unmanaged<nint, ulong, nuint*, uint*, uint*, uint*, int>)(*(nint**)rs)[6])(rs, count, handles, null, null, statuses);
    private static int RsRestartPosition(nint rs, nuint chapter = 0) =>
        ((delegate* unmanaged<nint, nuint, int>)(*(nint**)rs)[7])(rs, chapter);
    private static int RsInfoGetProps(nint rsInfo, uint idSetCount, DbPropIdSet* idSets, out uint outCount, out DbPropSet* outSets)
    {
        uint c = 0;
        DbPropSet* s = null;
        int hr = ((delegate* unmanaged<nint, uint, DbPropIdSet*, uint*, DbPropSet**, int>)(*(nint**)rsInfo)[3])(rsInfo, idSetCount, idSets, &c, &s);
        outCount = c;
        outSets = s;
        return hr;
    }
    private static int RsLocateGetRowsByBookmark(nint loc, nuint chapter, ulong count, ulong* cbs, byte** bms, nuint* handles, uint* statuses) =>
        ((delegate* unmanaged<nint, nuint, ulong, ulong*, byte**, nuint*, uint*, int>)(*(nint**)loc)[10])(loc, chapter, count, cbs, bms, handles, statuses);

    // IRowsetChange / IRowsetUpdate
    private static int RsChangeDeleteRows(nint rc, nuint chapter, ulong count, nuint* handles, uint* statuses) =>
        ((delegate* unmanaged<nint, nuint, ulong, nuint*, uint*, int>)(*(nint**)rc)[3])(rc, chapter, count, handles, statuses);
    private static int RsChangeSetData(nint rc, nuint hRow, nuint hAcc, byte* pData) =>
        ((delegate* unmanaged<nint, nuint, nuint, byte*, int>)(*(nint**)rc)[4])(rc, hRow, hAcc, pData);
    private static int RsChangeInsertRow(nint rc, nuint chapter, nuint hAcc, byte* pData, out nuint hRow)
    {
        nuint h = 0;
        int hr = ((delegate* unmanaged<nint, nuint, nuint, byte*, nuint*, int>)(*(nint**)rc)[5])(rc, chapter, hAcc, pData, &h);
        hRow = h;
        return hr;
    }
    private static int RsUpdGetOriginalData(nint ru, nuint hRow, nuint hAcc, byte* pData) =>
        ((delegate* unmanaged<nint, nuint, nuint, byte*, int>)(*(nint**)ru)[6])(ru, hRow, hAcc, pData);
    private static int RsUpdGetPendingRows(nint ru, nuint chapter, uint statusMask, out ulong count, out nuint* handles, out uint* statuses)
    {
        ulong c = 0;
        nuint* h = null;
        uint* s = null;
        int hr = ((delegate* unmanaged<nint, nuint, uint, ulong*, nuint**, uint**, int>)(*(nint**)ru)[7])(ru, chapter, statusMask, &c, &h, &s);
        count = c;
        handles = h;
        statuses = s;
        return hr;
    }
    private static int RsUpdGetRowStatus(nint ru, nuint chapter, ulong count, nuint* handles, uint* statuses) =>
        ((delegate* unmanaged<nint, nuint, ulong, nuint*, uint*, int>)(*(nint**)ru)[8])(ru, chapter, count, handles, statuses);
    private static int RsUpdUndo(nint ru, nuint chapter, ulong cRows, nuint* rghRows, out ulong undone, out nuint* undoneRows, out uint* statuses)
    {
        ulong c = 0;
        nuint* h = null;
        uint* s = null;
        int hr = ((delegate* unmanaged<nint, nuint, ulong, nuint*, ulong*, nuint**, uint**, int>)(*(nint**)ru)[9])(ru, chapter, cRows, rghRows, &c, &h, &s);
        undone = c;
        undoneRows = h;
        statuses = s;
        return hr;
    }
    private static int RsUpdUpdate(nint ru, nuint chapter, ulong cRows, nuint* rghRows, out ulong count, out nuint* rows, out uint* statuses)
    {
        ulong c = 0;
        nuint* h = null;
        uint* s = null;
        int hr = ((delegate* unmanaged<nint, nuint, ulong, nuint*, ulong*, nuint**, uint**, int>)(*(nint**)ru)[10])(ru, chapter, cRows, rghRows, &c, &h, &s);
        count = c;
        rows = h;
        statuses = s;
        return hr;
    }

    // ITransactionLocal / ITransaction
    private static int TxnCommit(nint tx, int fRetaining = 0, uint grfTC = 0, uint grfRM = 0) =>
        ((delegate* unmanaged<nint, int, uint, uint, int>)(*(nint**)tx)[3])(tx, fRetaining, grfTC, grfRM);
    private static int TxnAbort(nint tx, nint reason = 0, int fRetaining = 0, int fAsync = 0) =>
        ((delegate* unmanaged<nint, nint, int, int, int>)(*(nint**)tx)[4])(tx, reason, fRetaining, fAsync);
    private static int TxnGetInfo(nint tx, out XactTransInfo info)
    {
        XactTransInfo i = default;
        int hr = ((delegate* unmanaged<nint, XactTransInfo*, int>)(*(nint**)tx)[5])(tx, &i);
        info = i;
        return hr;
    }
    private static int TxnGetOptionsObject(nint tx, out nint opts)
    {
        nint o = 0;
        int hr = ((delegate* unmanaged<nint, nint*, int>)(*(nint**)tx)[6])(tx, &o);
        opts = o;
        return hr;
    }
    private static int TxnStart(nint tx, int isoLevel, uint isoFlags, nint otherOpts, out uint level)
    {
        uint l = 0;
        int hr = ((delegate* unmanaged<nint, int, uint, nint, uint*, int>)(*(nint**)tx)[7])(tx, isoLevel, isoFlags, otherOpts, &l);
        level = l;
        return hr;
    }

    // IDBSchemaRowset
    private static int SchemaGetRowset(nint sr, nint outer, Guid schema, uint cRestr, NativeVariant* restr, Guid iid, uint cProps, DbPropSet* props, out nint rs)
    {
        nint r = 0;
        int hr = ((delegate* unmanaged<nint, nint, Guid*, uint, NativeVariant*, Guid*, uint, DbPropSet*, nint*, int>)(*(nint**)sr)[3])(sr, outer, &schema, cRestr, restr, &iid, cProps, props, &r);
        rs = r;
        return hr;
    }
    private static int SchemaGetSchemas(nint sr, out uint count, out Guid* guids, out uint* masks)
    {
        uint c = 0;
        Guid* g = null;
        uint* m = null;
        int hr = ((delegate* unmanaged<nint, uint*, Guid**, uint**, int>)(*(nint**)sr)[4])(sr, &c, &g, &m);
        count = c;
        guids = g;
        masks = m;
        return hr;
    }

    // ISequentialStream
    private static int StreamRead(nint stm, byte* pv, uint cb, out uint read)
    {
        uint r = 0;
        int hr = ((delegate* unmanaged<nint, byte*, uint, uint*, int>)(*(nint**)stm)[3])(stm, pv, cb, &r);
        read = r;
        return hr;
    }
    private static int StreamWrite(nint stm, byte* pv, uint cb, out uint written)
    {
        uint w = 0;
        int hr = ((delegate* unmanaged<nint, byte*, uint, uint*, int>)(*(nint**)stm)[4])(stm, pv, cb, &w);
        written = w;
        return hr;
    }

    // IErrorInfo / IErrorRecords
    private static int ErrInfoGetGuid(nint ei, out Guid g) { Guid tmp = default; int hr = ((delegate* unmanaged<nint, Guid*, int>)(*(nint**)ei)[3])(ei, &tmp); g = tmp; return hr; }
    private static int ErrInfoGetSource(nint ei, out string s)
    {
        nint b = 0;
        int hr = ((delegate* unmanaged<nint, nint*, int>)(*(nint**)ei)[4])(ei, &b);
        s = b == 0 ? string.Empty : new string(Bstrs.Chars(b));
        if (b != 0) Bstrs.Free(b);
        return hr;
    }
    private static int ErrInfoGetDesc(nint ei, out string s)
    {
        nint b = 0;
        int hr = ((delegate* unmanaged<nint, nint*, int>)(*(nint**)ei)[5])(ei, &b);
        s = b == 0 ? string.Empty : new string(Bstrs.Chars(b));
        if (b != 0) Bstrs.Free(b);
        return hr;
    }
    private static int ErrRecAdd(nint er, OleDbErrorInfoRecord* info, uint lookupId, OleDbDispParams* dp, nint custom, uint dynId) =>
        ((delegate* unmanaged<nint, OleDbErrorInfoRecord*, uint, OleDbDispParams*, nint, uint, int>)(*(nint**)er)[3])(er, info, lookupId, dp, custom, dynId);
    private static int ErrRecGetBasic(nint er, uint idx, out OleDbErrorInfoRecord info)
    {
        OleDbErrorInfoRecord tmp = default;
        int hr = ((delegate* unmanaged<nint, uint, OleDbErrorInfoRecord*, int>)(*(nint**)er)[4])(er, idx, &tmp);
        info = tmp;
        return hr;
    }
    private static int ErrRecGetCustom(nint er, uint idx, Guid iid, out nint obj)
    {
        nint o = 0;
        int hr = ((delegate* unmanaged<nint, uint, Guid*, nint*, int>)(*(nint**)er)[5])(er, idx, &iid, &o);
        obj = o;
        return hr;
    }
    private static int ErrRecGetErrorInfo(nint er, uint idx, uint lcid, out nint ei)
    {
        nint o = 0;
        int hr = ((delegate* unmanaged<nint, uint, uint, nint*, int>)(*(nint**)er)[6])(er, idx, lcid, &o);
        ei = o;
        return hr;
    }
    private static int ErrRecGetCount(nint er, out uint count)
    {
        uint c = 0;
        int hr = ((delegate* unmanaged<nint, uint*, int>)(*(nint**)er)[8])(er, &c);
        count = c;
        return hr;
    }

    private static int GetClassObject(Guid clsid, Guid iid, out nint ppv)
    {
        nint res = 0;
        delegate* unmanaged<Guid*, Guid*, nint*, int> fn = &Exports.DllGetClassObject;
        int hr = fn(&clsid, &iid, &res);
        ppv = res;
        return hr;
    }

    private static (nint Dso, nint Session) OpenSession(string dbPath, int mode = 0)
    {
        Assert.Equal(HResults.S_OK, GetClassObject(OleDbDataSourceObject.OwnClsid, ComIids.IClassFactory, out nint cf));
        try
        {
            Assert.Equal(HResults.S_OK, CfCreateInstance(cf, 0, OleDbIids.IDBInitialize, out nint dso));
            Assert.Equal(HResults.S_OK, Qi(dso, OleDbIids.IDBProperties, out nint props));
            try
            {
                var initProps = stackalloc DbProp[2];
                initProps[0] = new DbProp { PropertyId = OleDbPropIds.InitDataSource, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromBstr(dbPath) };
                initProps[1] = new DbProp { PropertyId = OleDbPropIds.InitMode, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromI4(mode) };
                try
                {
                    var set = new DbPropSet { Properties = initProps, PropertyCount = 2, PropertySetGuid = OleDbPropSetGuids.DbInit };
                    Assert.Equal(HResults.S_OK, DbPropsSetProperties(props, 1, &set));
                }
                finally
                {
                    OleDbTaskMem.ClearVariant(&initProps[0].Value);
                }
            }
            finally
            {
                Release(props);
            }
            Assert.Equal(HResults.S_OK, DbInitInitialize(dso));
            Assert.Equal(HResults.S_OK, Qi(dso, OleDbIids.IDBCreateSession, out nint cs));
            try
            {
                Assert.Equal(HResults.S_OK, CreateSession(cs, 0, OleDbIids.IOpenRowset, out nint session));
                return (dso, session);
            }
            finally
            {
                Release(cs);
            }
        }
        finally
        {
            Release(cf);
        }
    }

    private static List<(int Id, string? Txt)> QueryIdAndTxt(nint session, string sql)
    {
        Assert.Equal(HResults.S_OK, Qi(session, OleDbIids.IDBCreateCommand, out nint cc));
        try
        {
            Assert.Equal(HResults.S_OK, CreateCommand(cc, 0, OleDbIids.ICommandText, out nint cmd));
            try
            {
                Assert.Equal(HResults.S_OK, CmdSetText(cmd, OleDbDialectGuids.Sql, sql));
                Assert.Equal(HResults.S_OK, CmdExecute(cmd, 0, OleDbIids.IRowset, null, out _, out nint rs));
                try
                {
                    return ReadIdAndTxtRows(rs);
                }
                finally { Release(rs); }
            }
            finally { Release(cmd); }
        }
        finally { Release(cc); }
    }

    private static List<(int Id, string? Txt)> ReadIdAndTxtRows(nint rs)
    {
        var results = new List<(int, string?)>();
        Assert.Equal(HResults.S_OK, Qi(rs, OleDbIids.IAccessor, out nint acc));
        try
        {
            var bindings = stackalloc DbBinding[2];
            bindings[0] = new DbBinding { Ordinal = 1, ObStatus = 0, ObLength = 8, ObValue = 16, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_LENGTH | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_I4 };
            bindings[1] = new DbBinding { Ordinal = 2, ObStatus = 24, ObLength = 32, ObValue = 40, MaxLen = 3000, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_LENGTH | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_WSTR };
            Assert.Equal(HResults.S_OK, AccCreate(acc, OleDbConstants.DBACCESSOR_ROWDATA, 2, bindings, 0, out nuint hAcc));
            try
            {
                byte[] bufArr = new byte[3200];
                fixed (byte* buf = bufArr)
                    while (true)
                    {
                        nuint* handles = null;
                        int hr = RsGetNextRows(rs, 0, 0, 16, out ulong got, ref handles);
                        if (got == 0) break;
                        try
                        {
                            for (ulong i = 0; i < got; i++)
                            {
                                Assert.Equal(HResults.S_OK, RsGetData(rs, handles[i], hAcc, buf));
                                int id = Unsafe.ReadUnaligned<int>(buf + 16);
                                uint txtSt = Unsafe.ReadUnaligned<uint>(buf + 24);
                                string? txt = txtSt == OleDbConstants.DBSTATUS_S_ISNULL ? null : Marshal.PtrToStringUni((nint)(buf + 40));
                                results.Add((id, txt));
                            }
                        }
                        finally
                        {
                            Assert.Equal(HResults.S_OK, RsReleaseRows(rs, got, handles));
                            OleDbTaskMem.CoTaskMemFree(handles);
                        }
                        if (hr == OleDbHResults.DB_S_ENDOFROWSET) break;
                    }
            }
            finally { Assert.Equal(HResults.S_OK, AccRelease(acc, hAcc, out _)); }
        }
        finally { Release(acc); }
        return results;
    }

    // =========================================================================
    // 1. T-PLAT-51 & OLE-MANAGED: ABI Structs, IDBSchemaRowset, Prepare,
    //    Property Generation Isolation, Inherited Accessors & Positional '?'
    // =========================================================================

    [Theory]
    [InlineData("accdb")]
    [InlineData("mdb")]
    public void TPlat51_abi_schema_rowsets_prepare_generation_isolation_and_positional_params(string formatKind)
    {
        // Independent x64 ABI struct layout checks (Windows SDK 10.0.26100.0\um\oledb.h & transact.h).
        Assert.Equal(24, sizeof(DbParams));
        Assert.Equal(32, sizeof(DbParamBindInfo));
        Assert.Equal(48, sizeof(DbParamInfo));
        Assert.Equal(44, sizeof(OleDbErrorInfoRecord));
        Assert.Equal(40, sizeof(XactTransInfo));
        Assert.Equal(24, sizeof(OleDbDispParams));

        string work = Directory.CreateTempSubdirectory("calcdb-oledb-t51-").FullName;
        try
        {
            string path = formatKind == "accdb"
                ? ExtractFixture(work, "v2.accdb", OleDbV2AccdbSha)
                : ExtractFixture(work, "v2.mdb", OleDbV2MdbSha);
            {
                (nint dso, nint session) = OpenSession(path);
                try
                {
                    // (A) IDBSchemaRowset: GetSchemas + TABLES / COLUMNS / INDEXES / PRIMARY_KEYS + honest refusal.
                    Assert.Equal(HResults.S_OK, Qi(session, OleDbIids.IDBSchemaRowset, out nint sr));
                    try
                    {
                        Assert.Equal(HResults.S_OK, SchemaGetSchemas(sr, out uint scCount, out Guid* scGuids, out uint* scMasks));
                        try
                        {
                            Assert.Equal(4u, scCount);
                            Assert.Equal(OleDbSchemaGuids.Tables, scGuids[0]);
                            Assert.Equal(OleDbSchemaGuids.Columns, scGuids[1]);
                            Assert.Equal(OleDbSchemaGuids.Indexes, scGuids[2]);
                            Assert.Equal(OleDbSchemaGuids.PrimaryKeys, scGuids[3]);
                            Assert.Equal(0x0Fu, scMasks[0]);
                        }
                        finally
                        {
                            OleDbTaskMem.CoTaskMemFree(scGuids);
                            OleDbTaskMem.CoTaskMemFree(scMasks);
                        }

                        // DBSCHEMA_TABLES with TABLE_TYPE = "TABLE" restriction.
                        var tblRestr = stackalloc NativeVariant[4];
                        tblRestr[3] = OleDbVariantHelper.FromBstr("TABLE");
                        try
                        {
                            Assert.Equal(HResults.S_OK, SchemaGetRowset(sr, 0, OleDbSchemaGuids.Tables, 4, tblRestr, OleDbIids.IRowset, 0, null, out nint tblRs));
                            try
                            {
                                List<string> names = ReadSingleStringColumn(tblRs, ordinal: 3);
                                Assert.Contains("Items", names, StringComparer.OrdinalIgnoreCase);
                                Assert.DoesNotContain(names, n => n.StartsWith("MSys", StringComparison.OrdinalIgnoreCase));
                            }
                            finally { Release(tblRs); }
                        }
                        finally { OleDbTaskMem.ClearVariant(&tblRestr[3]); }

                        // DBSCHEMA_COLUMNS restricted to TABLE_NAME = "Items".
                        var colRestr = stackalloc NativeVariant[4];
                        colRestr[2] = OleDbVariantHelper.FromBstr("Items");
                        try
                        {
                            Assert.Equal(HResults.S_OK, SchemaGetRowset(sr, 0, OleDbSchemaGuids.Columns, 4, colRestr, OleDbIids.IRowset, 0, null, out nint colRs));
                            try
                            {
                                List<string> colNames = ReadSingleStringColumn(colRs, ordinal: 4);
                                Assert.Contains("ID", colNames, StringComparer.OrdinalIgnoreCase);
                                Assert.Contains("Txt", colNames, StringComparer.OrdinalIgnoreCase);
                            }
                            finally { Release(colRs); }
                        }
                        finally { OleDbTaskMem.ClearVariant(&colRestr[2]); }

                        // DBSCHEMA_INDEXES & DBSCHEMA_PRIMARY_KEYS on Items.
                        var idxRestr = stackalloc NativeVariant[5];
                        idxRestr[4] = OleDbVariantHelper.FromBstr("Items");
                        try
                        {
                            Assert.Equal(HResults.S_OK, SchemaGetRowset(sr, 0, OleDbSchemaGuids.Indexes, 5, idxRestr, OleDbIids.IRowset, 0, null, out nint idxRs));
                            try { Assert.NotEmpty(ReadSingleStringColumn(idxRs, ordinal: 6)); }
                            finally { Release(idxRs); }
                        }
                        finally { OleDbTaskMem.ClearVariant(&idxRestr[4]); }

                        var pkRestr = stackalloc NativeVariant[3];
                        pkRestr[2] = OleDbVariantHelper.FromBstr("Items");
                        try
                        {
                            Assert.Equal(HResults.S_OK, SchemaGetRowset(sr, 0, OleDbSchemaGuids.PrimaryKeys, 3, pkRestr, OleDbIids.IRowset, 0, null, out nint pkRs));
                            try
                            {
                                List<string> pkCols = ReadSingleStringColumn(pkRs, ordinal: 4);
                                Assert.Contains("ID", pkCols, StringComparer.OrdinalIgnoreCase);
                            }
                            finally { Release(pkRs); }
                        }
                        finally { OleDbTaskMem.ClearVariant(&pkRestr[2]); }

                        // Unknown schema GUID -> E_INVALIDARG (0x80070057) per sealed r-oledb-1-native/oledb-act-props-and-schema-accdb-mdb.
                        Guid unknownSchema = new("11111111-2222-3333-4444-555555555555");
                        Assert.Equal(HResults.E_INVALIDARG, SchemaGetRowset(sr, 0, unknownSchema, 0, null, OleDbIids.IRowset, 0, null, out nint noRs));
                        Assert.Equal(0, noRs);
                    }
                    finally { Release(sr); }

                    // (B) OLE-MANAGED positional '?' parameter discriminator (II-14 §30), ICommandPrepare + pre-Execute IColumnsInfo,
                    //     inherited command row accessors, property-generation isolation, and independent rowset lifetime!
                    Assert.Equal(HResults.S_OK, Qi(session, OleDbIids.IDBCreateCommand, out nint cc));
                    try
                    {
                        Assert.Equal(HResults.S_OK, CreateCommand(cc, 0, OleDbIids.ICommandText, out nint cmd));
                        Assert.Equal(HResults.S_OK, Qi(cmd, OleDbIids.ICommandPrepare, out nint prep));
                        Assert.Equal(HResults.S_OK, Qi(cmd, OleDbIids.ICommandWithParameters, out nint cwp));
                        Assert.Equal(HResults.S_OK, Qi(cmd, OleDbIids.ICommandProperties, out nint cmdProps));
                        Assert.Equal(HResults.S_OK, Qi(cmd, OleDbIids.IColumnsInfo, out nint cmdCols));
                        Assert.Equal(HResults.S_OK, Qi(cmd, OleDbIids.IAccessor, out nint cmdAcc));

                        // Unprepared GetColumnInfo -> DB_E_NOCOMMAND then DB_E_NOTPREPARED.
                        Assert.Equal(OleDbHResults.DB_E_NOCOMMAND, ColsGetInfo(cmdCols, out _, out _, out _));

                        string sql = "SELECT ID, Txt FROM Items WHERE ID = ? AND Txt = ?";
                        Assert.Equal(HResults.S_OK, CmdSetText(cmd, OleDbDialectGuids.Sql, sql));
                        Guid readBackDialect = OleDbDialectGuids.Default;
                        Assert.Equal(HResults.S_OK, CmdGetText(cmd, ref readBackDialect, out string? readBackSql));
                        Assert.Equal(sql, readBackSql);
                        Assert.Equal(OleDbHResults.DB_E_NOTPREPARED, ColsGetInfo(cmdCols, out _, out _, out _));

                        // Prepare -> IColumnsInfo works BEFORE Execute!
                        Assert.Equal(HResults.S_OK, CmdPrepare(prep, 1));
                        Assert.Equal(HResults.S_OK, ColsGetInfo(cmdCols, out ulong colCount, out DbColumnInfo* colInfos, out char* colStrs));
                        try
                        {
                            Assert.Equal(2UL, colCount);
                            Assert.Equal("ID", Marshal.PtrToStringUni((nint)colInfos[0].Name));
                            Assert.Equal("Txt", Marshal.PtrToStringUni((nint)colInfos[1].Name));
                        }
                        finally
                        {
                            OleDbTaskMem.CoTaskMemFree(colInfos);
                            OleDbTaskMem.CoTaskMemFree(colStrs);
                        }

                        // Deliberately reversed parameter names: ordinal 1 named "pTxt" (I4), ordinal 2 named "pId" (WSTR)!
                        // Positional '?' binding MUST bind ordinal 1 -> first '?' (ID=4) and ordinal 2 -> second '?' (Txt="AΩ")!
                        fixed (char* pTypeI4 = "DBTYPE_I4")
                        fixed (char* pTypeWstr = "DBTYPE_WSTR")
                        fixed (char* pName1 = "pTxt")
                        fixed (char* pName2 = "pId")
                        {
                            var ords = stackalloc ulong[2];
                            ords[0] = 1;
                            ords[1] = 2;
                            var pbi = stackalloc DbParamBindInfo[2];
                            pbi[0] = new DbParamBindInfo { DataSourceType = pTypeI4, Name = pName1, ParamSize = 4, Flags = OleDbConstants.DBPARAMFLAGS_ISINPUT };
                            pbi[1] = new DbParamBindInfo { DataSourceType = pTypeWstr, Name = pName2, ParamSize = 32, Flags = OleDbConstants.DBPARAMFLAGS_ISINPUT };
                            Assert.Equal(HResults.S_OK, CmdSetParamInfo(cwp, 2, ords, pbi));

                            Assert.Equal(HResults.S_OK, CmdGetParamInfo(cwp, out ulong pCount, out DbParamInfo* pInfos, out char* pNames));
                            try
                            {
                                Assert.Equal(2UL, pCount);
                                Assert.Equal("pTxt", Marshal.PtrToStringUni((nint)pInfos[0].Name));
                                Assert.Equal(OleDbConstants.DBTYPE_I4, pInfos[0].Type);
                                Assert.Equal("pId", Marshal.PtrToStringUni((nint)pInfos[1].Name));
                                Assert.Equal(OleDbConstants.DBTYPE_WSTR, pInfos[1].Type);
                            }
                            finally
                            {
                                OleDbTaskMem.CoTaskMemFree(pInfos);
                                OleDbTaskMem.CoTaskMemFree(pNames);
                            }

                            var lookupNames = stackalloc char*[2];
                            lookupNames[0] = pName2;
                            lookupNames[1] = pName1;
                            var mappedOrds = stackalloc long[2];
                            Assert.Equal(HResults.S_OK, CmdMapParamNames(cwp, 2, lookupNames, mappedOrds));
                            Assert.Equal(2L, mappedOrds[0]);
                            Assert.Equal(1L, mappedOrds[1]);
                        }

                        // Create BOTH a parameter accessor AND an inherited row accessor on the command!
                        var pBind = stackalloc DbBinding[2];
                        pBind[0] = new DbBinding { Ordinal = 1, ObStatus = 0, ObValue = 8, ParamIO = OleDbConstants.DBPARAMIO_INPUT, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_I4 };
                        pBind[1] = new DbBinding { Ordinal = 2, ObStatus = 16, ObLength = 24, ObValue = 32, MaxLen = 32, ParamIO = OleDbConstants.DBPARAMIO_INPUT, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_LENGTH | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_WSTR };
                        Assert.Equal(HResults.S_OK, AccCreate(cmdAcc, OleDbConstants.DBACCESSOR_PARAMETERDATA, 2, pBind, 64, out nuint hParamAcc));

                        var rBind = stackalloc DbBinding[2];
                        rBind[0] = new DbBinding { Ordinal = 1, ObStatus = 0, ObValue = 8, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_I4 };
                        rBind[1] = new DbBinding { Ordinal = 2, ObStatus = 16, ObValue = 24, MaxLen = 32, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_WSTR };
                        Assert.Equal(HResults.S_OK, AccCreate(cmdAcc, OleDbConstants.DBACCESSOR_ROWDATA, 2, rBind, 0, out nuint hInheritedRowAcc));

                        byte* paramBuf = stackalloc byte[64];
                        NativeMemory.Clear(paramBuf, 64);
                        Unsafe.WriteUnaligned(paramBuf + 0, OleDbConstants.DBSTATUS_S_OK);
                        Unsafe.WriteUnaligned(paramBuf + 8, 4); // ID = 4
                        Unsafe.WriteUnaligned(paramBuf + 16, OleDbConstants.DBSTATUS_S_OK);
                        Unsafe.WriteUnaligned(paramBuf + 24, 4UL); // "AΩ" = 4 UTF-16LE bytes
                        "AΩ\0".AsSpan().CopyTo(new Span<char>(paramBuf + 32, 3));

                        var dbParams = new DbParams { Data = paramBuf, ParamSets = 1, Accessor = hParamAcc };
                        Assert.Equal(HResults.S_OK, CmdExecute(cmd, 0, OleDbIids.IRowset, &dbParams, out long rowsAff, out nint rs));
                        Assert.Equal(-1L, rowsAff);
                        Assert.NotEqual(0, rs);

                        // Mutate command properties AFTER Execute (enable Bookmarks=true) — MUST NOT mutate already-issued rs (II-14 §27)!
                        var bmProp = new DbProp { PropertyId = OleDbPropIds.Bookmarks, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromBool(true) };
                        var bmSet = new DbPropSet { Properties = &bmProp, PropertyCount = 1, PropertySetGuid = OleDbPropSetGuids.Rowset };
                        Assert.Equal(HResults.S_OK, CmdPropsSet(cmdProps, 1, &bmSet));
                        Assert.Equal(HResults.E_NOINTERFACE, Qi(rs, OleDbIids.IRowsetLocate, out _));

                        // Release the command completely BEFORE reading from rs (independent lifetime, II-14 §27)!
                        Assert.Equal(HResults.S_OK, CmdUnprepare(prep));
                        Release(cmdAcc);
                        Release(cmdCols);
                        Release(cmdProps);
                        Release(cwp);
                        Release(prep);
                        Release(cmd);

                        // Read from rs using the INHERITED command row accessor handle!
                        nuint* hRows = null;
                        Assert.Equal(HResults.S_OK, RsGetNextRows(rs, 0, 0, 1, out ulong got, ref hRows));
                        Assert.Equal(1UL, got);
                        try
                        {
                            byte* rowBuf = stackalloc byte[64];
                            Assert.Equal(HResults.S_OK, RsGetData(rs, hRows[0], hInheritedRowAcc, rowBuf));
                            Assert.Equal(4, Unsafe.ReadUnaligned<int>(rowBuf + 8));
                            Assert.Equal("AΩ", Marshal.PtrToStringUni((nint)(rowBuf + 24)));
                        }
                        finally
                        {
                            Assert.Equal(HResults.S_OK, RsReleaseRows(rs, 1, hRows));
                            OleDbTaskMem.CoTaskMemFree(hRows);
                        }
                        Release(rs);
                    }
                    finally { Release(cc); }
                }
                finally
                {
                    Release(session);
                    Release(dso);
                }
            }
        }
        finally { Directory.Delete(work, recursive: true); }
    }

    // =========================================================================
    // 2. T-PLAT-54 & OLE-PARAM: Multi-Set DBPARAMS, Explicit Stride, 0xA5 Canaries,
    //    ISNULL / DEFAULT / IGNORE, Partial Outcomes & DDL Persistence
    // =========================================================================

    [Theory]
    [InlineData("accdb")]
    [InlineData("mdb")]
    public void TPlat54_multiset_dbparams_stride_canaries_and_partial_outcomes(string formatKind)
    {
        const byte Canary = 0xA5;
        string work = Directory.CreateTempSubdirectory("calcdb-oledb-t54-").FullName;
        try
        {
            string path = formatKind == "accdb"
                ? ExtractFixture(work, "v2.accdb", OleDbV2AccdbSha)
                : ExtractFixture(work, "v2.mdb", OleDbV2MdbSha);
            {
                (nint dso, nint session) = OpenSession(path);
                try
                {
                    Assert.Equal(HResults.S_OK, Qi(session, OleDbIids.IDBCreateCommand, out nint cc));
                    try
                    {
                        Assert.Equal(HResults.S_OK, CreateCommand(cc, 0, OleDbIids.ICommandText, out nint cmd));
                        Assert.Equal(HResults.S_OK, Qi(cmd, OleDbIids.IAccessor, out nint cmdAcc));
                        try
                        {
                            // DDL: CREATE TABLE T54 (K LONG PRIMARY KEY, V TEXT(50))
                            Assert.Equal(HResults.S_OK, CmdSetText(cmd, OleDbDialectGuids.Sql, "CREATE TABLE T54 (K LONG PRIMARY KEY, V TEXT(50))"));
                            Assert.Equal(HResults.S_OK, CmdExecute(cmd, 0, Guid.Empty, null, out _, out _));

                            // Output parameter direction on '?' command refused DB_E_ERRORSOCCURRED (r-oledb-odbc/param-edge).
                            var outBind = new DbBinding { Ordinal = 1, ObValue = 0, ParamIO = OleDbConstants.DBPARAMIO_OUTPUT, Part = OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_I4 };
                            Assert.Equal(HResults.S_OK, AccCreate(cmdAcc, OleDbConstants.DBACCESSOR_PARAMETERDATA, 1, &outBind, 8, out nuint hOutAcc));
                            byte* dummyBuf = stackalloc byte[8];
                            var outParams = new DbParams { Data = dummyBuf, ParamSets = 1, Accessor = hOutAcc };
                            Assert.Equal(HResults.S_OK, CmdSetText(cmd, OleDbDialectGuids.Sql, "INSERT INTO T54 (K, V) VALUES (?, 'x')"));
                            Assert.Equal(OleDbHResults.DB_E_ERRORSOCCURRED, CmdExecute(cmd, 0, Guid.Empty, &outParams, out _, out _));
                            Assert.Equal(HResults.S_OK, AccRelease(cmdAcc, hOutAcc, out _));

                            // Multi-set DBPARAMS (4 sets, explicit cbRowSize = 48, leading/trailing + gap 0xA5 canaries!).
                            // Layout per 48-byte set:
                            //   [0..4)  ord1 status, [4..8) canary gap, [8..12) ord1 I4, [12..16) canary gap,
                            //   [16..20) ord2 status, [20..24) canary gap, [24..32) ord2 length, [32..44) ord2 WSTR(12), [44..48) canary gap
                            var binds = stackalloc DbBinding[2];
                            binds[0] = new DbBinding { Ordinal = 1, ObStatus = 0, ObValue = 8, ParamIO = OleDbConstants.DBPARAMIO_INPUT, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_I4 };
                            binds[1] = new DbBinding { Ordinal = 2, ObStatus = 16, ObLength = 24, ObValue = 32, MaxLen = 12, ParamIO = OleDbConstants.DBPARAMIO_INPUT, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_LENGTH | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_WSTR };
                            Assert.Equal(HResults.S_OK, AccCreate(cmdAcc, OleDbConstants.DBACCESSOR_PARAMETERDATA, 2, binds, 48, out nuint hMultiAcc));

                            Assert.Equal(HResults.S_OK, CmdSetText(cmd, OleDbDialectGuids.Sql, "INSERT INTO T54 (K, V) VALUES (?, ?)"));

                            byte[] guarded = new byte[16 + (4 * 48) + 16];
                            Array.Fill(guarded, Canary);
                            fixed (byte* raw = guarded)
                            {
                                byte* basePtr = raw + 16;

                                // Set 0: (101, "Alpha") -> OK
                                Unsafe.WriteUnaligned(basePtr + 0, OleDbConstants.DBSTATUS_S_OK);
                                Unsafe.WriteUnaligned(basePtr + 8, 101);
                                Unsafe.WriteUnaligned(basePtr + 16, OleDbConstants.DBSTATUS_S_OK);
                                Unsafe.WriteUnaligned(basePtr + 24, 10UL);
                                "Alpha".AsSpan().CopyTo(new Span<char>(basePtr + 32, 5));

                                // Set 1: (102, DBSTATUS_S_ISNULL) -> OK (Null value)
                                byte* s1 = basePtr + 48;
                                Unsafe.WriteUnaligned(s1 + 0, OleDbConstants.DBSTATUS_S_OK);
                                Unsafe.WriteUnaligned(s1 + 8, 102);
                                Unsafe.WriteUnaligned(s1 + 16, OleDbConstants.DBSTATUS_S_ISNULL);

                                // Set 2: (101, "DupPK") -> PK duplicate violation!
                                byte* s2 = basePtr + 96;
                                Unsafe.WriteUnaligned(s2 + 0, OleDbConstants.DBSTATUS_S_OK);
                                Unsafe.WriteUnaligned(s2 + 8, 101);
                                Unsafe.WriteUnaligned(s2 + 16, OleDbConstants.DBSTATUS_S_OK);
                                Unsafe.WriteUnaligned(s2 + 24, 10UL);
                                "DupPK".AsSpan().CopyTo(new Span<char>(s2 + 32, 5));

                                // Set 3: invalid status 777 on ordinal 1 -> DBSTATUS_E_BADSTATUS!
                                byte* s3 = basePtr + 144;
                                Unsafe.WriteUnaligned(s3 + 0, 777u);
                                Unsafe.WriteUnaligned(s3 + 8, 104);
                                Unsafe.WriteUnaligned(s3 + 16, OleDbConstants.DBSTATUS_S_DEFAULT);

                                var multi = new DbParams { Data = basePtr, ParamSets = 4, Accessor = hMultiAcc };
                                OleDbErrorPublisher.Clear();
                                int hr = CmdExecute(cmd, 0, Guid.Empty, &multi, out long affected, out _);
                                Assert.Equal(OleDbHResults.DB_S_ERRORSOCCURRED, hr);
                                Assert.Equal(2L, affected); // Set 0 and Set 1 succeeded!

                                // Verify status cells & untouched 0xA5 canaries across ALL 4 sets!
                                for (int i = 0; i < 16; i++) Assert.Equal(Canary, raw[i]);
                                for (int i = 16 + (4 * 48); i < guarded.Length; i++) Assert.Equal(Canary, raw[i]);
                                for (int s = 0; s < 4; s++)
                                {
                                    byte* p = basePtr + (s * 48);
                                    for (int g = 4; g < 8; g++) Assert.Equal(Canary, p[g]);
                                    for (int g = 12; g < 16; g++) Assert.Equal(Canary, p[g]);
                                    for (int g = 20; g < 24; g++) Assert.Equal(Canary, p[g]);
                                    for (int g = 44; g < 48; g++) Assert.Equal(Canary, p[g]);
                                }
                                Assert.Equal(OleDbConstants.DBSTATUS_S_OK, Unsafe.ReadUnaligned<uint>(basePtr + 0));
                                Assert.Equal(OleDbConstants.DBSTATUS_S_ISNULL, Unsafe.ReadUnaligned<uint>(s1 + 16));
                                Assert.Equal(OleDbConstants.DBSTATUS_E_BADSTATUS, Unsafe.ReadUnaligned<uint>(s3 + 0));
                                Assert.Equal(OleDbConstants.DBSTATUS_S_DEFAULT, Unsafe.ReadUnaligned<uint>(s3 + 16));

                                // Extended error object contains >= 2 records (Set 2 PK violation + Set 3 BADSTATUS)!
                                Assert.Equal(HResults.S_OK, OleDbErrorPublisher.GetThreadErrorInfo(out nint errInfo));
                                Assert.Equal(HResults.S_OK, Qi(errInfo, OleDbIids.IErrorRecords, out nint errRecs));
                                Assert.Equal(HResults.S_OK, ErrRecGetCount(errRecs, out uint recCount));
                                Assert.True(recCount >= 2u, $"Expected >= 2 error records, got {recCount}");
                                Release(errRecs);
                                Release(errInfo);
                            }

                            Assert.Equal(HResults.S_OK, AccRelease(cmdAcc, hMultiAcc, out _));
                        }
                        finally
                        {
                            Release(cmdAcc);
                            Release(cmd);
                        }
                    }
                    finally { Release(cc); }
                }
                finally
                {
                    Release(session);
                    Release(dso);
                }

                // Independent persistence verification on fresh reopen!
                (nint dso2, nint session2) = OpenSession(path, mode: 1);
                try
                {
                    List<(int Id, string? Txt)> rows = QueryIdAndTxt(session2, "SELECT K, V FROM T54 ORDER BY K");
                    Assert.Equal(2, rows.Count);
                    Assert.Equal((101, "Alpha"), rows[0]);
                    Assert.Equal((102, (string?)null), rows[1]);
                }
                finally
                {
                    Release(session2);
                    Release(dso2);
                }
            }
        }
        finally { Directory.Delete(work, recursive: true); }
    }

    // =========================================================================
    // 3. T-PLAT-55 & OLE-ROWLIFE: HROW Retention, Bookmarks, RestartPosition &
    //    CommitPreserve / AbortPreserve vs Zombie Post-Transaction Rowsets
    // =========================================================================

    [Fact]
    public void TPlat55_hrow_retention_bookmarks_and_commit_abort_preserve_vs_zombie()
    {
        string work = Directory.CreateTempSubdirectory("calcdb-oledb-t55-").FullName;
        try
        {
            string accdb = ExtractFixture(work, "v2.accdb", OleDbV2AccdbSha);
            (nint dso, nint session) = OpenSession(accdb);
            try
            {
                Assert.Equal(HResults.S_OK, Qi(session, OleDbIids.ITransactionLocal, out nint tx));
                try
                {
                    fixed (char* pItems = "Items")
                    {
                        DbId itemsId = DbId.FromName(pItems);

                        // Rowset A: CommitPreserve=true, AbortPreserve=true, Bookmarks=true, CanHoldRows=true.
                        var preserveProps = stackalloc DbProp[4];
                        preserveProps[0] = new DbProp { PropertyId = OleDbPropIds.CommitPreserve, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromBool(true) };
                        preserveProps[1] = new DbProp { PropertyId = OleDbPropIds.AbortPreserve, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromBool(true) };
                        preserveProps[2] = new DbProp { PropertyId = OleDbPropIds.Bookmarks, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromBool(true) };
                        preserveProps[3] = new DbProp { PropertyId = OleDbPropIds.CanHoldRows, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromBool(true) };
                        var preserveSet = new DbPropSet { Properties = preserveProps, PropertyCount = 4, PropertySetGuid = OleDbPropSetGuids.Rowset };

                        // Rowset B: CommitPreserve=false, AbortPreserve=false, CanHoldRows=true (becomes zombie on Commit/Abort!).
                        var zombieProps = stackalloc DbProp[3];
                        zombieProps[0] = new DbProp { PropertyId = OleDbPropIds.CommitPreserve, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromBool(false) };
                        zombieProps[1] = new DbProp { PropertyId = OleDbPropIds.AbortPreserve, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromBool(false) };
                        zombieProps[2] = new DbProp { PropertyId = OleDbPropIds.CanHoldRows, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromBool(true) };
                        var zombieSet = new DbPropSet { Properties = zombieProps, PropertyCount = 3, PropertySetGuid = OleDbPropSetGuids.Rowset };

                        Assert.Equal(HResults.S_OK, TxnStart(tx, OleDbConstants.ISOLATIONLEVEL_READCOMMITTED, 0, 0, out uint level));
                        Assert.Equal(1u, level);

                        Assert.Equal(HResults.S_OK, OpenRowset(session, 0, &itemsId, null, OleDbIids.IRowset, 1, &preserveSet, out nint rsPres));
                        Assert.Equal(HResults.S_OK, OpenRowset(session, 0, &itemsId, null, OleDbIids.IRowset, 1, &zombieSet, out nint rsZomb));

                        Assert.Equal(HResults.S_OK, Qi(rsPres, OleDbIids.IAccessor, out nint accPres));
                        Assert.Equal(HResults.S_OK, Qi(rsPres, OleDbIids.IRowsetLocate, out nint locPres));
                        Assert.Equal(HResults.S_OK, Qi(rsZomb, OleDbIids.IAccessor, out nint accZomb));
                        Assert.Equal(HResults.S_OK, Qi(rsZomb, OleDbIids.IRowsetInfo, out nint infoZomb));

                        // Bind bookmark + ID on rsPres, ID on rsZomb.
                        var bmBinds = stackalloc DbBinding[2];
                        bmBinds[0] = new DbBinding { Ordinal = 0, ObValue = 0, MaxLen = 8, Part = OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_BYTES };
                        bmBinds[1] = new DbBinding { Ordinal = 1, ObValue = 8, Part = OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_I4 };
                        Assert.Equal(HResults.S_OK, AccCreate(accPres, OleDbConstants.DBACCESSOR_ROWDATA, 2, bmBinds, 0, out nuint hAccPres));

                        var idBind = new DbBinding { Ordinal = 1, ObValue = 0, Part = OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_I4 };
                        Assert.Equal(HResults.S_OK, AccCreate(accZomb, OleDbConstants.DBACCESSOR_ROWDATA, 1, &idBind, 0, out nuint hAccZomb));

                        nuint* hPres = null;
                        nuint* hZomb = null;
                        Assert.Equal(HResults.S_OK, RsGetNextRows(rsPres, 0, 0, 2, out ulong gotPres, ref hPres));
                        Assert.Equal(HResults.S_OK, RsGetNextRows(rsZomb, 0, 0, 1, out ulong gotZomb, ref hZomb));
                        Assert.Equal(2UL, gotPres);
                        Assert.Equal(1UL, gotZomb);

                        byte* bmRowBuf = stackalloc byte[16];
                        Assert.Equal(HResults.S_OK, RsGetData(rsPres, hPres[1], hAccPres, bmRowBuf));
                        byte[] savedBm = new ReadOnlySpan<byte>(bmRowBuf, 8).ToArray();
                        int savedId = Unsafe.ReadUnaligned<int>(bmRowBuf + 8);

                        // Commit transaction!
                        Assert.Equal(HResults.S_OK, TxnCommit(tx));

                        // rsPres survives Commit: GetData, RestartPosition, and IRowsetLocate::GetRowsByBookmark all work!
                        Assert.Equal(HResults.S_OK, RsGetData(rsPres, hPres[1], hAccPres, bmRowBuf));
                        Assert.Equal(savedId, Unsafe.ReadUnaligned<int>(bmRowBuf + 8));
                        Assert.Equal(HResults.S_OK, RsRestartPosition(rsPres));
                        fixed (byte* pBm = savedBm)
                        {
                            ulong cb = 8;
                            byte* bmPtr = pBm;
                            nuint bmHrow = 0;
                            uint bmSt = 0;
                            Assert.Equal(HResults.S_OK, RsLocateGetRowsByBookmark(locPres, 0, 1, &cb, &bmPtr, &bmHrow, &bmSt));
                            Assert.Equal(OleDbConstants.DBROWSTATUS_S_OK, bmSt);
                            Assert.Equal(hPres[1], bmHrow);
                            Assert.Equal(HResults.S_OK, RsReleaseRows(rsPres, 1, &bmHrow));
                        }

                        // rsZomb is now ZOMBIE: data/fetch/restart return E_UNEXPECTED, while ReleaseRows/ReleaseAccessor/GetProperties/Release stay safe!
                        byte* zBuf = stackalloc byte[8];
                        Assert.Equal(HResults.E_UNEXPECTED, RsGetData(rsZomb, hZomb[0], hAccZomb, zBuf));
                        nuint* zNext = null;
                        Assert.Equal(HResults.E_UNEXPECTED, RsGetNextRows(rsZomb, 0, 0, 1, out _, ref zNext));
                        Assert.Equal(HResults.E_UNEXPECTED, RsRestartPosition(rsZomb));
                        Assert.Equal(HResults.S_OK, RsInfoGetProps(infoZomb, 0, null, out uint zpCount, out DbPropSet* zpSets));
                        OleDbTaskMem.FreePropSets(zpCount, zpSets);
                        Assert.Equal(HResults.S_OK, RsReleaseRows(rsZomb, 1, hZomb));
                        OleDbTaskMem.CoTaskMemFree(hZomb);
                        Assert.Equal(HResults.S_OK, AccRelease(accZomb, hAccZomb, out uint zAccRef));
                        Assert.Equal(0u, zAccRef);
                        Release(infoZomb);
                        Release(accZomb);
                        Release(rsZomb);

                        // Also test AbortPreserve=true vs false on ITransaction::Abort!
                        Assert.Equal(HResults.S_OK, TxnStart(tx, OleDbConstants.ISOLATIONLEVEL_READCOMMITTED, 0, 0, out _));
                        Assert.Equal(HResults.S_OK, OpenRowset(session, 0, &itemsId, null, OleDbIids.IRowset, 1, &zombieSet, out nint rsAbortZomb));
                        Assert.Equal(HResults.S_OK, TxnAbort(tx));

                        // rsPres STILL usable after Abort; rsAbortZomb is zombie!
                        Assert.Equal(HResults.S_OK, RsGetData(rsPres, hPres[0], hAccPres, bmRowBuf));
                        Assert.Equal(HResults.E_UNEXPECTED, RsRestartPosition(rsAbortZomb));

                        Assert.Equal(HResults.S_OK, RsReleaseRows(rsPres, 2, hPres));
                        OleDbTaskMem.CoTaskMemFree(hPres);
                        Assert.Equal(HResults.S_OK, AccRelease(accPres, hAccPres, out _));
                        Release(rsAbortZomb);
                        Release(locPres);
                        Release(accPres);
                        Release(rsPres);
                    }
                }
                finally { Release(tx); }
            }
            finally
            {
                Release(session);
                Release(dso);
            }
        }
        finally { Directory.Delete(work, recursive: true); }
    }

    // =========================================================================
    // 4. T-PLAT-56 & OLE-UPDATE / OLE-TXN: IRowsetChange Immediate, IRowsetUpdate
    //    Deferred Batch, Partial-Receipt Non-Replay, Concurrency & Local Txns
    // =========================================================================

    [Theory]
    [InlineData("accdb")]
    [InlineData("mdb")]
    public void TPlat56_rowset_change_update_partial_receipt_non_replay_and_local_transactions(string formatKind)
    {
        string work = Directory.CreateTempSubdirectory("calcdb-oledb-t56-").FullName;
        try
        {
            string path = formatKind == "accdb"
                ? ExtractFixture(work, "v2.accdb", OleDbV2AccdbSha)
                : ExtractFixture(work, "v2.mdb", OleDbV2MdbSha);
            {
                (nint dso, nint session) = OpenSession(path);
                try
                {
                    // Create test table U56 (ID LONG PRIMARY KEY, Txt TEXT(50)) via Command DDL.
                    Assert.Equal(HResults.S_OK, Qi(session, OleDbIids.IDBCreateCommand, out nint cc));
                    Assert.Equal(HResults.S_OK, CreateCommand(cc, 0, OleDbIids.ICommandText, out nint cmd));
                    try
                    {
                        Assert.Equal(HResults.S_OK, CmdSetText(cmd, OleDbDialectGuids.Sql, "CREATE TABLE U56 (ID LONG PRIMARY KEY, Txt TEXT(50))"));
                        Assert.Equal(HResults.S_OK, CmdExecute(cmd, 0, Guid.Empty, null, out _, out _));
                    }
                    finally
                    {
                        Release(cmd);
                        Release(cc);
                    }

                    fixed (char* pTbl = "U56")
                    {
                        DbId tblId = DbId.FromName(pTbl);

                        // --- (A) Immediate IRowsetChange (InsertRow, SetData with IGNORE/ISNULL, DeleteRows) ---
                        var immProps = stackalloc DbProp[2];
                        immProps[0] = new DbProp { PropertyId = OleDbPropIds.IRowsetChange, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromBool(true) };
                        immProps[1] = new DbProp { PropertyId = OleDbPropIds.CanHoldRows, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromBool(true) };
                        var immSet = new DbPropSet { Properties = immProps, PropertyCount = 2, PropertySetGuid = OleDbPropSetGuids.Rowset };

                        Assert.Equal(HResults.S_OK, OpenRowset(session, 0, &tblId, null, OleDbIids.IRowset, 1, &immSet, out nint rsImm));
                        Assert.Equal(HResults.S_OK, Qi(rsImm, OleDbIids.IRowsetChange, out nint rcImm));
                        Assert.Equal(HResults.E_NOINTERFACE, Qi(rsImm, OleDbIids.IRowsetUpdate, out _)); // QI agreement!
                        Assert.Equal(HResults.S_OK, Qi(rsImm, OleDbIids.IAccessor, out nint accImm));
                        try
                        {
                            var b = stackalloc DbBinding[2];
                            b[0] = new DbBinding { Ordinal = 1, ObStatus = 0, ObValue = 8, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_I4 };
                            b[1] = new DbBinding { Ordinal = 2, ObStatus = 16, ObLength = 24, ObValue = 32, MaxLen = 40, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_LENGTH | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_WSTR };
                            Assert.Equal(HResults.S_OK, AccCreate(accImm, OleDbConstants.DBACCESSOR_ROWDATA, 2, b, 0, out nuint hAcc));

                            byte* buf = stackalloc byte[80];
                            NativeMemory.Clear(buf, 80);
                            Unsafe.WriteUnaligned(buf + 0, OleDbConstants.DBSTATUS_S_OK);
                            Unsafe.WriteUnaligned(buf + 8, 10);
                            Unsafe.WriteUnaligned(buf + 16, OleDbConstants.DBSTATUS_S_OK);
                            Unsafe.WriteUnaligned(buf + 24, 8UL);
                            "Init".AsSpan().CopyTo(new Span<char>(buf + 32, 4));
                            Assert.Equal(HResults.S_OK, RsChangeInsertRow(rcImm, 0, hAcc, buf, out nuint h10));

                            // SetData with IGNORE on ID and new text "Updated" on Txt.
                            Unsafe.WriteUnaligned(buf + 0, OleDbConstants.DBSTATUS_S_IGNORE);
                            Unsafe.WriteUnaligned(buf + 16, OleDbConstants.DBSTATUS_S_OK);
                            Unsafe.WriteUnaligned(buf + 24, 14UL);
                            "Updated".AsSpan().CopyTo(new Span<char>(buf + 32, 7));
                            Assert.Equal(HResults.S_OK, RsChangeSetData(rcImm, h10, hAcc, buf));

                            // Insert row 20 and delete it immediately.
                            Unsafe.WriteUnaligned(buf + 0, OleDbConstants.DBSTATUS_S_OK);
                            Unsafe.WriteUnaligned(buf + 8, 20);
                            Unsafe.WriteUnaligned(buf + 16, OleDbConstants.DBSTATUS_S_ISNULL);
                            Assert.Equal(HResults.S_OK, RsChangeInsertRow(rcImm, 0, hAcc, buf, out nuint h20));
                            uint delSt = 0;
                            Assert.Equal(HResults.S_OK, RsChangeDeleteRows(rcImm, 0, 1, &h20, &delSt));
                            Assert.Equal(OleDbConstants.DBROWSTATUS_S_OK, delSt);

                            Assert.Equal(HResults.S_OK, RsReleaseRows(rsImm, 1, &h10));
                            Assert.Equal(HResults.S_OK, RsReleaseRows(rsImm, 1, &h20));
                            Assert.Equal(HResults.S_OK, AccRelease(accImm, hAcc, out _));
                        }
                        finally
                        {
                            Release(accImm);
                            Release(rcImm);
                            Release(rsImm);
                        }

                        // --- (B) Deferred IRowsetUpdate: Staging, GetOriginalData, Undo, Partial Failure Non-Replay & Concurrency ---
                        var defProps = stackalloc DbProp[2];
                        defProps[0] = new DbProp { PropertyId = OleDbPropIds.IRowsetUpdate, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromBool(true) };
                        defProps[1] = new DbProp { PropertyId = OleDbPropIds.CanHoldRows, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromBool(true) };
                        var defSet = new DbPropSet { Properties = defProps, PropertyCount = 2, PropertySetGuid = OleDbPropSetGuids.Rowset };

                        Assert.Equal(HResults.S_OK, OpenRowset(session, 0, &tblId, null, OleDbIids.IRowset, 1, &defSet, out nint rsDef));
                        Assert.Equal(HResults.S_OK, Qi(rsDef, OleDbIids.IRowsetUpdate, out nint ru));
                        Assert.Equal(HResults.S_OK, Qi(rsDef, OleDbIids.IAccessor, out nint accDef));
                        try
                        {
                            var b = stackalloc DbBinding[2];
                            b[0] = new DbBinding { Ordinal = 1, ObStatus = 0, ObValue = 8, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_I4 };
                            b[1] = new DbBinding { Ordinal = 2, ObStatus = 16, ObLength = 24, ObValue = 32, MaxLen = 40, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_LENGTH | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_WSTR };
                            Assert.Equal(HResults.S_OK, AccCreate(accDef, OleDbConstants.DBACCESSOR_ROWDATA, 2, b, 0, out nuint hAcc));

                            nuint* existingH = null;
                            Assert.Equal(HResults.S_OK, RsGetNextRows(rsDef, 0, 0, 1, out ulong got, ref existingH));
                            Assert.Equal(1UL, got);
                            nuint hExisting = existingH[0];
                            OleDbTaskMem.CoTaskMemFree(existingH);

                            byte* buf = stackalloc byte[80];
                            // Stage deferred edit on row 10: "Updated" -> "Staged" (durable storage still has "Updated"!).
                            NativeMemory.Clear(buf, 80);
                            Unsafe.WriteUnaligned(buf + 0, OleDbConstants.DBSTATUS_S_IGNORE);
                            Unsafe.WriteUnaligned(buf + 16, OleDbConstants.DBSTATUS_S_OK);
                            Unsafe.WriteUnaligned(buf + 24, 12UL);
                            "Staged".AsSpan().CopyTo(new Span<char>(buf + 32, 6));
                            Assert.Equal(HResults.S_OK, RsChangeSetData(ru, hExisting, hAcc, buf));

                            // Visible GetData == "Staged", GetOriginalData == "Updated", GetRowStatus == CHANGED!
                            Assert.Equal(HResults.S_OK, RsGetData(rsDef, hExisting, hAcc, buf));
                            Assert.Equal("Staged", Marshal.PtrToStringUni((nint)(buf + 32)));
                            Assert.Equal(HResults.S_OK, RsUpdGetOriginalData(ru, hExisting, hAcc, buf));
                            Assert.Equal("Updated", Marshal.PtrToStringUni((nint)(buf + 32)));

                            uint pendSt = 0;
                            Assert.Equal(HResults.S_OK, RsUpdGetRowStatus(ru, 0, 1, &hExisting, &pendSt));
                            Assert.Equal(OleDbConstants.DBPENDINGSTATUS_CHANGED, pendSt);

                            // Durable table still reads "Updated" before Update()!
                            Assert.Equal([(10, "Updated")], QueryIdAndTxt(session, "SELECT ID, Txt FROM U56 ORDER BY ID"));

                            // Undo discards pending edit cleanly!
                            Assert.Equal(HResults.S_OK, RsUpdUndo(ru, 0, 1, &hExisting, out ulong undone, out nuint* undoneRows, out uint* undoneSt));
                            Assert.Equal(1UL, undone);
                            Assert.Equal(OleDbConstants.DBROWSTATUS_S_OK, undoneSt[0]);
                            Assert.Equal(HResults.S_OK, RsReleaseRows(rsDef, undone, undoneRows));
                            OleDbTaskMem.CoTaskMemFree(undoneRows);
                            OleDbTaskMem.CoTaskMemFree(undoneSt);

                            Assert.Equal(HResults.S_OK, RsUpdGetRowStatus(ru, 0, 1, &hExisting, &pendSt));
                            Assert.Equal(OleDbConstants.DBPENDINGSTATUS_UNCHANGED, pendSt);

                            // Partial-failure non-replay (T-PLAT-56, II-14 §29):
                            // Stage 2 pending inserts: row A (30, "RowA") OK, row B (10, "Dup10") duplicate PK!
                            NativeMemory.Clear(buf, 80);
                            Unsafe.WriteUnaligned(buf + 0, OleDbConstants.DBSTATUS_S_OK);
                            Unsafe.WriteUnaligned(buf + 8, 30);
                            Unsafe.WriteUnaligned(buf + 16, OleDbConstants.DBSTATUS_S_OK);
                            Unsafe.WriteUnaligned(buf + 24, 8UL);
                            "RowA".AsSpan().CopyTo(new Span<char>(buf + 32, 4));
                            Assert.Equal(HResults.S_OK, RsChangeInsertRow(ru, 0, hAcc, buf, out nuint hRowA));

                            NativeMemory.Clear(buf, 80);
                            Unsafe.WriteUnaligned(buf + 0, OleDbConstants.DBSTATUS_S_OK);
                            Unsafe.WriteUnaligned(buf + 8, 10); // collides with existing PK 10!
                            Unsafe.WriteUnaligned(buf + 16, OleDbConstants.DBSTATUS_S_OK);
                            Unsafe.WriteUnaligned(buf + 24, 10UL);
                            "Dup10".AsSpan().CopyTo(new Span<char>(buf + 32, 5));
                            Assert.Equal(HResults.S_OK, RsChangeInsertRow(ru, 0, hAcc, buf, out nuint hRowB));

                            // GetPendingRows sees both NEW rows.
                            Assert.Equal(HResults.S_OK, RsUpdGetPendingRows(ru, 0, OleDbConstants.DBPENDINGSTATUS_NEW, out ulong pCnt, out nuint* pH, out uint* pS));
                            Assert.Equal(2UL, pCnt);
                            Assert.Equal(HResults.S_OK, RsReleaseRows(rsDef, pCnt, pH));
                            OleDbTaskMem.CoTaskMemFree(pH);
                            OleDbTaskMem.CoTaskMemFree(pS);

                            // Submit Update(all pending) -> DB_S_ERRORSOCCURRED! Row A settles OK, Row B fails INTEGRITYVIOLATION!
                            Assert.Equal(OleDbHResults.DB_S_ERRORSOCCURRED, RsUpdUpdate(ru, 0, 0, null, out ulong updCnt, out nuint* updH, out uint* updSt));
                            Assert.Equal(2UL, updCnt);
                            Assert.Equal(OleDbConstants.DBROWSTATUS_S_OK, updSt[0]);
                            Assert.Equal(OleDbConstants.DBROWSTATUS_E_INTEGRITYVIOLATION, updSt[1]);
                            Assert.Equal(HResults.S_OK, RsReleaseRows(rsDef, updCnt, updH));
                            OleDbTaskMem.CoTaskMemFree(updH);
                            OleDbTaskMem.CoTaskMemFree(updSt);

                            // Row A is now UNCHANGED (settled receipt!), Row B stays NEW!
                            var pairH = stackalloc nuint[2];
                            pairH[0] = hRowA;
                            pairH[1] = hRowB;
                            var pairSt = stackalloc uint[2];
                            Assert.Equal(HResults.S_OK, RsUpdGetRowStatus(ru, 0, 2, pairH, pairSt));
                            Assert.Equal(OleDbConstants.DBPENDINGSTATUS_UNCHANGED, pairSt[0]);
                            Assert.Equal(OleDbConstants.DBPENDINGSTATUS_NEW, pairSt[1]);

                            // Fix Row B's PK -> 40 and retry Update(all pending): Row A is NEVER replayed, Row B succeeds!
                            NativeMemory.Clear(buf, 80);
                            Unsafe.WriteUnaligned(buf + 0, OleDbConstants.DBSTATUS_S_OK);
                            Unsafe.WriteUnaligned(buf + 8, 40);
                            Unsafe.WriteUnaligned(buf + 16, OleDbConstants.DBSTATUS_S_IGNORE);
                            Assert.Equal(HResults.S_OK, RsChangeSetData(ru, hRowB, hAcc, buf));

                            Assert.Equal(HResults.S_OK, RsUpdUpdate(ru, 0, 0, null, out ulong retryCnt, out nuint* retryH, out uint* retrySt));
                            Assert.Equal(1UL, retryCnt); // ONLY Row B! Row A was NOT replayed!
                            Assert.Equal(OleDbConstants.DBROWSTATUS_S_OK, retrySt[0]);
                            Assert.Equal(HResults.S_OK, RsReleaseRows(rsDef, retryCnt, retryH));
                            OleDbTaskMem.CoTaskMemFree(retryH);
                            OleDbTaskMem.CoTaskMemFree(retrySt);

                            // Optimistic concurrency conflict test: stage edit on hExisting, mutate row 10 via SQL, then Update -> CONCURRENCYVIOLATION!
                            NativeMemory.Clear(buf, 80);
                            Unsafe.WriteUnaligned(buf + 0, OleDbConstants.DBSTATUS_S_IGNORE);
                            Unsafe.WriteUnaligned(buf + 16, OleDbConstants.DBSTATUS_S_OK);
                            Unsafe.WriteUnaligned(buf + 24, 10UL);
                            "Stale".AsSpan().CopyTo(new Span<char>(buf + 32, 5));
                            Assert.Equal(HResults.S_OK, RsChangeSetData(ru, hExisting, hAcc, buf));

                            Assert.Equal(HResults.S_OK, Qi(session, OleDbIids.IDBCreateCommand, out nint cc2));
                            Assert.Equal(HResults.S_OK, CreateCommand(cc2, 0, OleDbIids.ICommandText, out nint updCmd));
                            Assert.Equal(HResults.S_OK, CmdSetText(updCmd, OleDbDialectGuids.Sql, "UPDATE U56 SET Txt = 'Concurrent' WHERE ID = 10"));
                            Assert.Equal(HResults.S_OK, CmdExecute(updCmd, 0, Guid.Empty, null, out _, out _));
                            Release(updCmd);
                            Release(cc2);

                            Assert.Equal(OleDbHResults.DB_E_ERRORSOCCURRED, RsUpdUpdate(ru, 0, 1, &hExisting, out ulong confCnt, out nuint* confH, out uint* confSt));
                            Assert.Equal(1UL, confCnt);
                            Assert.Equal(OleDbConstants.DBROWSTATUS_E_CONCURRENCYVIOLATION, confSt[0]);
                            Assert.Equal(HResults.S_OK, RsReleaseRows(rsDef, confCnt, confH));
                            OleDbTaskMem.CoTaskMemFree(confH);
                            OleDbTaskMem.CoTaskMemFree(confSt);

                            Assert.Equal(HResults.S_OK, RsReleaseRows(rsDef, 1, &hExisting));
                            Assert.Equal(HResults.S_OK, RsReleaseRows(rsDef, 1, &hRowA));
                            Assert.Equal(HResults.S_OK, RsReleaseRows(rsDef, 1, &hRowB));
                            Assert.Equal(HResults.S_OK, AccRelease(accDef, hAcc, out _));
                        }
                        finally
                        {
                            Release(accDef);
                            Release(ru);
                            Release(rsDef);
                        }
                    }

                    // --- (C) ITransactionLocal: Isolation Negotiation, Nesting Refusal, Abort Rollback & Commit Persistence ---
                    Assert.Equal(HResults.S_OK, Qi(session, OleDbIids.ITransactionLocal, out nint tx));
                    try
                    {
                        // Unsupported isolation level -> XACT_E_ISOLATIONLEVEL; GetOptionsObject -> DB_E_NOTSUPPORTED; ITransactionJoin -> E_NOINTERFACE.
                        Assert.Equal(OleDbHResults.XACT_E_ISOLATIONLEVEL, TxnStart(tx, OleDbConstants.ISOLATIONLEVEL_SERIALIZABLE, 0, 0, out _));
                        Assert.Equal(OleDbHResults.DB_E_NOTSUPPORTED, TxnGetOptionsObject(tx, out _));
                        Assert.Equal(HResults.E_NOINTERFACE, Qi(session, OleDbIids.ITransactionJoin, out _));
                        Assert.Equal(OleDbHResults.XACT_E_NOTRANSACTION, TxnCommit(tx));
                        Assert.Equal(OleDbHResults.XACT_E_NOTRANSACTION, TxnAbort(tx));

                        // Start txn -> nested start succeeds at level 2 (sealed r-oledb-1-native/oledb-params-update-and-txn-accdb),
                        // then abort inner level 2 so outer level 1 stays active; GetTransactionInfo reports READCOMMITTED.
                        Assert.Equal(HResults.S_OK, TxnStart(tx, OleDbConstants.ISOLATIONLEVEL_READCOMMITTED, 0, 0, out uint lvl));
                        Assert.Equal(1u, lvl);
                        Assert.Equal(HResults.S_OK, TxnStart(tx, OleDbConstants.ISOLATIONLEVEL_READCOMMITTED, 0, 0, out uint nestedLvl));
                        Assert.Equal(2u, nestedLvl);
                        Assert.Equal(HResults.S_OK, TxnAbort(tx));
                        Assert.Equal(HResults.S_OK, TxnGetInfo(tx, out XactTransInfo xinfo));
                        Assert.Equal(OleDbConstants.ISOLATIONLEVEL_READCOMMITTED, xinfo.IsoLevel);
                        Assert.NotEqual(Guid.Empty, xinfo.Uow);

                        // Insert row 50 inside txn, verify visible inside txn, then ABORT -> rolled back!
                        Assert.Equal(HResults.S_OK, Qi(session, OleDbIids.IDBCreateCommand, out nint ccTx));
                        Assert.Equal(HResults.S_OK, CreateCommand(ccTx, 0, OleDbIids.ICommandText, out nint cmdTx));
                        try
                        {
                            Assert.Equal(HResults.S_OK, CmdSetText(cmdTx, OleDbDialectGuids.Sql, "INSERT INTO U56 (ID, Txt) VALUES (50, 'RolledBack')"));
                            Assert.Equal(HResults.S_OK, CmdExecute(cmdTx, 0, Guid.Empty, null, out long ra, out _));
                            Assert.Equal(1L, ra);
                            Assert.Contains((50, "RolledBack"), QueryIdAndTxt(session, "SELECT ID, Txt FROM U56 ORDER BY ID"));

                            Assert.Equal(HResults.S_OK, TxnAbort(tx));
                            Assert.DoesNotContain(QueryIdAndTxt(session, "SELECT ID, Txt FROM U56 ORDER BY ID"), r => r.Id == 50);

                            // Start txn, insert row 60, COMMIT with fRetaining = 1, insert row 70, COMMIT -> both persisted!
                            Assert.Equal(HResults.S_OK, TxnStart(tx, OleDbConstants.ISOLATIONLEVEL_READCOMMITTED, 0, 0, out _));
                            Assert.Equal(HResults.S_OK, CmdSetText(cmdTx, OleDbDialectGuids.Sql, "INSERT INTO U56 (ID, Txt) VALUES (60, 'Committed1')"));
                            Assert.Equal(HResults.S_OK, CmdExecute(cmdTx, 0, Guid.Empty, null, out _, out _));
                            Assert.Equal(HResults.S_OK, TxnCommit(tx, fRetaining: 1));

                            Assert.Equal(HResults.S_OK, CmdSetText(cmdTx, OleDbDialectGuids.Sql, "INSERT INTO U56 (ID, Txt) VALUES (70, 'Committed2')"));
                            Assert.Equal(HResults.S_OK, CmdExecute(cmdTx, 0, Guid.Empty, null, out _, out _));
                            Assert.Equal(HResults.S_OK, TxnCommit(tx, fRetaining: 0));
                        }
                        finally
                        {
                            Release(cmdTx);
                            Release(ccTx);
                        }
                    }
                    finally { Release(tx); }
                }
                finally
                {
                    Release(session);
                    Release(dso);
                }

                // Independent reopen confirms exact settled rows: 10(Concurrent), 30(RowA), 40(Dup10), 60(Committed1), 70(Committed2)!
                (nint dso2, nint session2) = OpenSession(path, mode: 1);
                try
                {
                    List<(int Id, string? Txt)> finalRows = QueryIdAndTxt(session2, "SELECT ID, Txt FROM U56 ORDER BY ID");
                    Assert.Equal(5, finalRows.Count);
                    Assert.Equal((10, "Concurrent"), finalRows[0]);
                    Assert.Equal((30, "RowA"), finalRows[1]);
                    Assert.Equal((40, "Dup10"), finalRows[2]);
                    Assert.Equal((60, "Committed1"), finalRows[3]);
                    Assert.Equal((70, "Committed2"), finalRows[4]);
                }
                finally
                {
                    Release(session2);
                    Release(dso2);
                }
            }
        }
        finally { Directory.Delete(work, recursive: true); }
    }

    // =========================================================================
    // 5. T-PLAT-57 & OLE-STREAM / OLE-ERROR: Output & Input ISequentialStream,
    //    Mid-Stream Failure Safety, ICommand::Cancel & Retained IErrorRecords
    // =========================================================================

    [Fact]
    public void TPlat57_sequential_stream_io_cancel_and_retained_error_records()
    {
        string work = Directory.CreateTempSubdirectory("calcdb-oledb-t57-").FullName;
        try
        {
            string accdb = ExtractFixture(work, "v2.accdb", OleDbV2AccdbSha);
            (nint dso, nint session) = OpenSession(accdb);
            try
            {
                // --- (A) Output ISequentialStream survives rowset move, HROW release, zombie & rowset release! ---
                nint retainedOutStream = 0;
                fixed (char* pItems = "Items")
                {
                    DbId itemsId = DbId.FromName(pItems);
                    Assert.Equal(HResults.S_OK, OpenRowset(session, 0, &itemsId, null, OleDbIids.IRowset, 0, null, out nint rs));
                    nint acc = 0, ci = 0;
                    nuint hStmAcc = 0;
                    ulong totalStreamBytes = 0;
                    try
                    {
                        Assert.Equal(HResults.S_OK, Qi(rs, OleDbIids.IAccessor, out acc));
                        Assert.Equal(HResults.S_OK, Qi(rs, OleDbIids.IColumnsInfo, out ci));

                        // Locate the Memo column (DBTYPE_WSTR + DBCOLUMNFLAGS_ISLONG) dynamically from IColumnsInfo.
                        Assert.Equal(HResults.S_OK, ColsGetInfo(ci, out ulong cCols, out DbColumnInfo* cInfos, out char* cStrs));
                        ulong memoOrd = 0;
                        for (ulong i = 0; i < cCols; i++)
                        {
                            if (cInfos[i].Type == OleDbConstants.DBTYPE_WSTR && (cInfos[i].Flags & OleDbConstants.DBCOLUMNFLAGS_ISLONG) != 0)
                            {
                                memoOrd = cInfos[i].Ordinal;
                                break;
                            }
                        }
                        OleDbTaskMem.CoTaskMemFree(cInfos);
                        OleDbTaskMem.CoTaskMemFree(cStrs);
                        Assert.True(memoOrd > 0, "Items Memo column (DBTYPE_WSTR + ISLONG) not found.");

                        var streamObj = new DbObject { Flags = OleDbConstants.STGM_READ, Iid = OleDbIids.ISequentialStream };
                        var stmBind = new DbBinding
                        {
                            Ordinal = memoOrd,
                            ObStatus = 0,
                            ObLength = 8,
                            ObValue = 16,
                            Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_LENGTH | OleDbConstants.DBPART_VALUE,
                            Type = OleDbConstants.DBTYPE_IUNKNOWN,
                            Object = &streamObj,
                        };
                        Assert.Equal(HResults.S_OK, AccCreate(acc, OleDbConstants.DBACCESSOR_ROWDATA, 1, &stmBind, 0, out hStmAcc));

                        nuint* hRows = null;
                        Assert.Equal(HResults.S_OK, RsGetNextRows(rs, 0, 0, 1, out ulong got, ref hRows));
                        Assert.Equal(1UL, got);
                        try
                        {
                            byte* buf = stackalloc byte[32];
                            Assert.Equal(HResults.S_OK, RsGetData(rs, hRows[0], hStmAcc, buf));
                            Assert.Equal(OleDbConstants.DBSTATUS_S_OK, Unsafe.ReadUnaligned<uint>(buf + 0));
                            totalStreamBytes = Unsafe.ReadUnaligned<ulong>(buf + 8);
                            retainedOutStream = Unsafe.ReadUnaligned<nint>(buf + 16);
                            Assert.NotEqual(0, retainedOutStream);
                            Assert.True(totalStreamBytes > 0);
                        }
                        finally
                        {
                            Assert.Equal(HResults.S_OK, RsReleaseRows(rs, 1, hRows));
                            OleDbTaskMem.CoTaskMemFree(hRows);
                        }
                    }
                    finally
                    {
                        if (hStmAcc != 0 && acc != 0) _ = AccRelease(acc, hStmAcc, out _);
                        Release(ci);
                        Release(acc);
                        Release(rs);
                    }

                    // Stream STILL reads chunk-by-chunk cleanly AFTER rowset, HROW & accessor release (II-14 §28, T-PLAT-57)!
                    try
                    {
                        using var ms = new MemoryStream();
                        byte* chunk = stackalloc byte[128];
                        while (true)
                        {
                            int rhr = StreamRead(retainedOutStream, chunk, 128, out uint r);
                            if (r > 0) ms.Write(new ReadOnlySpan<byte>(chunk, (int)r));
                            if (rhr == OleDbHResults.S_FALSE || r == 0) break;
                            Assert.Equal(HResults.S_OK, rhr);
                        }
                        Assert.Equal((long)totalStreamBytes, ms.Length);
                        // Read-only output stream refuses Write with STG_E_ACCESSDENIED.
                        Assert.Equal(OleDbHResults.STG_E_ACCESSDENIED, StreamWrite(retainedOutStream, chunk, 4, out _));
                    }
                    finally { Release(retainedOutStream); }
                }

                // --- (B) Deferred Input ISequentialStream in ICommand::Execute + mid-stream failure safety ---
                Assert.Equal(HResults.S_OK, Qi(session, OleDbIids.IDBCreateCommand, out nint cc));
                Assert.Equal(HResults.S_OK, CreateCommand(cc, 0, OleDbIids.ICommandText, out nint cmd));
                Assert.Equal(HResults.S_OK, Qi(cmd, OleDbIids.IAccessor, out nint cmdAcc));
                try
                {
                    Assert.Equal(HResults.S_OK, CmdSetText(cmd, OleDbDialectGuids.Sql, "CREATE TABLE S57 (ID LONG PRIMARY KEY, Body MEMO)"));
                    Assert.Equal(HResults.S_OK, CmdExecute(cmd, 0, Guid.Empty, null, out _, out _));

                    var inObj = new DbObject { Flags = OleDbConstants.STGM_READ, Iid = OleDbIids.ISequentialStream };
                    var inBinds = stackalloc DbBinding[2];
                    inBinds[0] = new DbBinding { Ordinal = 1, ObStatus = 0, ObValue = 8, ParamIO = OleDbConstants.DBPARAMIO_INPUT, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_I4 };
                    inBinds[1] = new DbBinding { Ordinal = 2, ObStatus = 16, ObValue = 24, ParamIO = OleDbConstants.DBPARAMIO_INPUT, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_IUNKNOWN, Object = &inObj };
                    Assert.Equal(HResults.S_OK, AccCreate(cmdAcc, OleDbConstants.DBACCESSOR_PARAMETERDATA, 2, inBinds, 32, out nuint hInAcc));

                    Assert.Equal(HResults.S_OK, CmdSetText(cmd, OleDbDialectGuids.Sql, "INSERT INTO S57 (ID, Body) VALUES (?, ?)"));

                    // 1. Successful chunked input stream (1000 chars across multiple chunks).
                    string bigText = new string('X', 500) + "Ω" + new string('Y', 500);
                    var okStream = TestInputStream.Create(Encoding.Unicode.GetBytes(bigText), chunkLimit: 256, failOnChunk: -1, out nint okStmPtr);
                    try
                    {
                        byte* pBuf = stackalloc byte[32];
                        Unsafe.WriteUnaligned(pBuf + 0, OleDbConstants.DBSTATUS_S_OK);
                        Unsafe.WriteUnaligned(pBuf + 8, 1);
                        Unsafe.WriteUnaligned(pBuf + 16, OleDbConstants.DBSTATUS_S_OK);
                        Unsafe.WriteUnaligned(pBuf + 24, okStmPtr);

                        var dp = new DbParams { Data = pBuf, ParamSets = 1, Accessor = hInAcc };
                        Assert.Equal(HResults.S_OK, CmdExecute(cmd, 0, Guid.Empty, &dp, out long affected, out _));
                        Assert.Equal(1L, affected);
                        Assert.True(okStream.ReadCalls >= 4);
                        Assert.Equal(okStream.AddRefCount, okStream.ReleaseCount); // Provider balanced AddRef/Release!
                    }
                    finally { Release(okStmPtr); }

                    Assert.Equal([(1, bigText)], QueryIdAndTxt(session, "SELECT ID, Body FROM S57 ORDER BY ID"));

                    // 2. Failing mid-stream input callback (STG_E_READFAULT on chunk 2):
                    //    Must release stream cleanly (balanced AddRef/Release!), return DB_E_ERRORSOCCURRED,
                    //    write DBSTATUS_E_CANTCONVERTVALUE, and leave ZERO partial corrupt row in S57!
                    var badStream = TestInputStream.Create(Encoding.Unicode.GetBytes("Chunk1Chunk2Chunk3"), chunkLimit: 6, failOnChunk: 2, out nint badStmPtr);
                    try
                    {
                        byte* pBuf = stackalloc byte[32];
                        Unsafe.WriteUnaligned(pBuf + 0, OleDbConstants.DBSTATUS_S_OK);
                        Unsafe.WriteUnaligned(pBuf + 8, 2);
                        Unsafe.WriteUnaligned(pBuf + 16, OleDbConstants.DBSTATUS_S_OK);
                        Unsafe.WriteUnaligned(pBuf + 24, badStmPtr);

                        var dp = new DbParams { Data = pBuf, ParamSets = 1, Accessor = hInAcc };
                        Assert.Equal(OleDbHResults.DB_E_ERRORSOCCURRED, CmdExecute(cmd, 0, Guid.Empty, &dp, out long affected, out _));
                        Assert.Equal(0L, affected);
                        Assert.Equal(OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE, Unsafe.ReadUnaligned<uint>(pBuf + 16));
                        Assert.Equal(badStream.AddRefCount, badStream.ReleaseCount); // Zero COM leak on failure!
                    }
                    finally { Release(badStmPtr); }

                    // Row 2 was NEVER written!
                    Assert.Single(QueryIdAndTxt(session, "SELECT ID, Body FROM S57"));

                    // --- (C) ICommand::Cancel (idle + armed cancellation returning DB_E_CANCELED without replay) ---
                    Assert.Equal(HResults.S_OK, CmdCancel(cmd));
                    ComObject.Recover<OleDbCommandObject>(cmd).ArmCancelBeforeNextExecute();
                    Assert.Equal(HResults.S_OK, CmdSetText(cmd, OleDbDialectGuids.Sql, "INSERT INTO S57 (ID, Body) VALUES (3, 'NeverInserted')"));
                    Assert.Equal(OleDbHResults.DB_E_CANCELED, CmdExecute(cmd, 0, Guid.Empty, null, out _, out _));
                    Assert.DoesNotContain(QueryIdAndTxt(session, "SELECT ID, Body FROM S57"), r => r.Id == 3);

                    // --- (D) Retained multi-record IErrorRecords + IErrorInfo surviving command & session release! ---
                    Assert.Equal(HResults.S_OK, CmdSetText(cmd, OleDbDialectGuids.Sql, "SELECT * FROM NoSuchTableForErrorTest"));
                    OleDbErrorPublisher.Clear();
                    Assert.Equal(OleDbHResults.DB_E_NOTABLE, CmdExecute(cmd, 0, OleDbIids.IRowset, null, out _, out _));

                    Assert.Equal(HResults.S_OK, AccRelease(cmdAcc, hInAcc, out _));
                }
                finally
                {
                    Release(cmdAcc);
                    Release(cmd);
                    Release(cc);
                }

                // Retrieve error object BEFORE releasing session, confirm thread slot cleared on retrieval!
                Assert.Equal(HResults.S_OK, OleDbErrorPublisher.GetThreadErrorInfo(out nint retainedErr));
                Assert.Equal(OleDbHResults.S_FALSE, OleDbErrorPublisher.GetThreadErrorInfo(out nint emptyErr));
                Assert.Equal(0, emptyErr);

                // Release session & data source BEFORE inspecting retained error object (II-14 §30, OLE-ERROR)!
                Release(session);
                Release(dso);
                session = 0;
                dso = 0;

                try
                {
                    Assert.Equal(HResults.S_OK, ErrInfoGetGuid(retainedErr, out Guid errIid));
                    Assert.Equal(OleDbIids.ICommand, errIid);
                    Assert.Equal(HResults.S_OK, ErrInfoGetSource(retainedErr, out string src));
                    Assert.Equal(OleDbDataSourceObject.OwnProgId, src);
                    Assert.Equal(HResults.S_OK, ErrInfoGetDesc(retainedErr, out string desc));
                    Assert.NotEmpty(desc);

                    Assert.Equal(HResults.S_OK, Qi(retainedErr, OleDbIids.IErrorRecords, out nint errRecs));
                    try
                    {
                        Assert.Equal(HResults.S_OK, ErrRecGetCount(errRecs, out uint cnt));
                        Assert.Equal(1u, cnt);

                        // Add a second record via IErrorRecords::AddErrorRecord -> LIFO order (new record at index 0!).
                        var extra = new OleDbErrorInfoRecord { HrError = OleDbHResults.DB_E_INTEGRITYVIOLATION, Minor = 3022, Clsid = OleDbDataSourceObject.OwnClsid, Iid = OleDbIids.IRowsetUpdate };
                        Assert.Equal(HResults.S_OK, ErrRecAdd(errRecs, &extra, 0, null, 0, 0));

                        Assert.Equal(HResults.S_OK, ErrRecGetCount(errRecs, out cnt));
                        Assert.Equal(2u, cnt);

                        Assert.Equal(HResults.S_OK, ErrRecGetBasic(errRecs, 0, out OleDbErrorInfoRecord r0));
                        Assert.Equal(OleDbHResults.DB_E_INTEGRITYVIOLATION, r0.HrError);
                        Assert.Equal(3022u, r0.Minor);

                        Assert.Equal(HResults.S_OK, ErrRecGetBasic(errRecs, 1, out OleDbErrorInfoRecord r1));
                        Assert.Equal(OleDbHResults.DB_E_NOTABLE, r1.HrError);

                        // Out-of-range record -> DB_E_BADRECORDNUM.
                        Assert.Equal(OleDbHResults.DB_E_BADRECORDNUM, ErrRecGetBasic(errRecs, 99, out _));

                        // GetCustomErrorObject returns S_OK with null when none attached.
                        Assert.Equal(HResults.S_OK, ErrRecGetCustom(errRecs, 0, ComIids.IUnknown, out nint customObj));
                        Assert.Equal(0, customObj);

                        // GetErrorInfo(1, 1033) returns an independent IErrorInfo for record 1!
                        Assert.Equal(HResults.S_OK, ErrRecGetErrorInfo(errRecs, 1, 1033, out nint subEi));
                        Assert.Equal(HResults.S_OK, ErrInfoGetDesc(subEi, out string subDesc));
                        Assert.Equal(desc, subDesc);
                        Release(subEi);
                    }
                    finally { Release(errRecs); }
                }
                finally { Release(retainedErr); }
            }
            finally
            {
                if (session != 0) Release(session);
                if (dso != 0) Release(dso);
            }
        }
        finally { Directory.Delete(work, recursive: true); }
    }

    /// <summary>
    /// Gate 4 review regression checks (<c>wqqp</c>):
    /// (A) Out-of-order SQL binder parameters (<c>SELECT ? + 1, Txt FROM ... WHERE ID = ?</c>) bind strictly in SQL-text left-to-right order;
    /// (B) Incremental <c>ICommandProperties::SetProperties</c> merges properties across calls, and <c>Execute(..., IID_IRowsetLocate)</c>
    ///     implicitly enables bookmarks unless explicitly disabled;
    /// (C) Already-open table rowsets refresh cursors onto active transaction overlays on <c>StartTransaction</c> and retaining <c>Commit</c>,
    ///     and <c>IRowsetInfo::GetSpecification</c> stays valid after the caller releases its command handle;
    /// (D) <c>IDBSchemaRowset</c> enforces advertised <c>TABLE_CATALOG</c>, <c>TABLE_SCHEMA</c>, and <c>DBSCHEMA_INDEXES</c> <c>TYPE</c> restrictions.
    /// </summary>
    [Fact]
    public void Gate4ReviewRegressions_OutOfOrderParams_IncrementalProps_TxnOverlay_SchemaRestrictions_CommandLifetime()
    {
        string work = Path.Combine(Path.GetTempPath(), $"calcdb-w93-g4-{Guid.NewGuid():N}");
        Directory.CreateDirectory(work);
        try
        {
            string path = ExtractFixture(work, "g4.accdb", OleDbV2AccdbSha);
            (nint dso, nint session) = OpenSession(path, OleDbConstants.DB_MODE_READWRITE);
            try
            {
                Assert.Equal(HResults.S_OK, Qi(session, OleDbIids.IDBCreateCommand, out nint cc));
                Assert.Equal(HResults.S_OK, Qi(session, OleDbIids.IOpenRowset, out nint openRs));
                Assert.Equal(HResults.S_OK, Qi(session, OleDbIids.ITransactionLocal, out nint tx));
                Assert.Equal(HResults.S_OK, Qi(session, OleDbIids.IDBSchemaRowset, out nint schema));
                try
                {
                    // Setup test table with 2 rows.
                    ExecuteDml(session, "CREATE TABLE G4Items (ID LONG PRIMARY KEY, Txt TEXT(50))");
                    ExecuteDml(session, "INSERT INTO G4Items (ID, Txt) VALUES (10, 'Alpha')");
                    ExecuteDml(session, "INSERT INTO G4Items (ID, Txt) VALUES (20, 'Beta')");

                    // --- (A) Out-of-order SQL binder parameters (SELECT projection '?' vs WHERE '?') ---
                    Assert.Equal(HResults.S_OK, CreateCommand(cc, 0, OleDbIids.ICommandText, out nint cmd));
                    try
                    {
                        Assert.Equal(HResults.S_OK, Qi(cmd, OleDbIids.ICommandPrepare, out nint prep));
                        Assert.Equal(HResults.S_OK, Qi(cmd, OleDbIids.ICommandWithParameters, out nint cwp));
                        Assert.Equal(HResults.S_OK, Qi(cmd, OleDbIids.IAccessor, out nint cmdAcc));
                        Assert.Equal(HResults.S_OK, Qi(cmd, OleDbIids.ICommandProperties, out nint cmdProps));
                        try
                        {
                            // SQL text order: Param1 = 100 (in SELECT ? + 1), Param2 = 20 (in WHERE ID = ?).
                            // SqlBinder binds WHERE before SELECT projection; provider must still bind strictly by SQL-text ordinal!
                            Assert.Equal(HResults.S_OK, CmdSetText(cmd, OleDbDialectGuids.Sql, "SELECT ? + 1 AS PlusOne, Txt FROM G4Items WHERE ID = ?"));
                            Assert.Equal(HResults.S_OK, CmdPrepare(prep, 1));

                            Assert.Equal(HResults.S_OK, CmdGetParamInfo(cwp, out ulong pCount, out DbParamInfo* pInfos, out char* pNames));
                            try
                            {
                                Assert.Equal(2UL, pCount);
                                Assert.Equal(1UL, pInfos[0].Ordinal);
                                Assert.Equal(2UL, pInfos[1].Ordinal);
                            }
                            finally
                            {
                                OleDbTaskMem.CoTaskMemFree(pInfos);
                                OleDbTaskMem.CoTaskMemFree(pNames);
                            }

                            DbBinding* pBinds = stackalloc DbBinding[2];
                            pBinds[0] = new DbBinding
                            {
                                Ordinal = 1,
                                ObStatus = 0,
                                ObValue = 8,
                                MaxLen = 4,
                                Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_VALUE,
                                ParamIO = OleDbConstants.DBPARAMIO_INPUT,
                                Type = OleDbConstants.DBTYPE_I4,
                            };
                            pBinds[1] = new DbBinding
                            {
                                Ordinal = 2,
                                ObStatus = 16,
                                ObValue = 24,
                                MaxLen = 4,
                                Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_VALUE,
                                ParamIO = OleDbConstants.DBPARAMIO_INPUT,
                                Type = OleDbConstants.DBTYPE_I4,
                            };
                            Assert.Equal(HResults.S_OK, AccCreate(cmdAcc, OleDbConstants.DBACCESSOR_PARAMETERDATA, 2, pBinds, 32, out nuint hPAcc));
                            try
                            {
                                byte* pBuf = stackalloc byte[32];
                                Unsafe.WriteUnaligned(pBuf + 0, OleDbConstants.DBSTATUS_S_OK);
                                Unsafe.WriteUnaligned(pBuf + 8, 100);  // Param 1 -> PlusOne = 101
                                Unsafe.WriteUnaligned(pBuf + 16, OleDbConstants.DBSTATUS_S_OK);
                                Unsafe.WriteUnaligned(pBuf + 24, 20);  // Param 2 -> WHERE ID = 20 ('Beta')

                                var dp = new DbParams { Data = pBuf, ParamSets = 1, Accessor = hPAcc };
                                // Also test (B2) Execute(..., IID_IRowsetLocate) implicitly enabling bookmarks without prior SetProperties!
                                Assert.Equal(HResults.S_OK, CmdExecute(cmd, 0, OleDbIids.IRowsetLocate, &dp, out _, out nint rsLoc));
                                try
                                {
                                    Assert.Equal(HResults.S_OK, Qi(rsLoc, OleDbIids.IRowset, out nint rs));
                                    try
                                    {
                                        List<(int Id, string? Txt)> got = ReadIdAndTxtRows(rs);
                                        Assert.Single(got);
                                        Assert.Equal((101, "Beta"), got[0]);
                                    }
                                    finally { Release(rs); }
                                }
                                finally { Release(rsLoc); }
                            }
                            finally { Assert.Equal(HResults.S_OK, AccRelease(cmdAcc, hPAcc, out _)); }

                            // --- (B1) Incremental ICommandProperties::SetProperties preserves earlier properties ---
                            DbProp p1 = new() { PropertyId = OleDbPropIds.CommitPreserve, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromBool(true) };
                            DbPropSet ps1 = new() { Properties = &p1, PropertyCount = 1, PropertySetGuid = OleDbPropSetGuids.Rowset };
                            Assert.Equal(HResults.S_OK, CmdPropsSet(cmdProps, 1, &ps1));

                            DbProp p2 = new() { PropertyId = OleDbPropIds.CanHoldRows, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromBool(true) };
                            DbPropSet ps2 = new() { Properties = &p2, PropertyCount = 1, PropertySetGuid = OleDbPropSetGuids.Rowset };
                            Assert.Equal(HResults.S_OK, CmdPropsSet(cmdProps, 1, &ps2));

                            Assert.Equal(HResults.S_OK, CmdSetText(cmd, OleDbDialectGuids.Sql, "SELECT ID, Txt FROM G4Items"));
                            Assert.Equal(HResults.S_OK, CmdExecute(cmd, 0, OleDbIids.IRowset, null, out _, out nint rsProps));
                            try
                            {
                                Assert.Equal(HResults.S_OK, Qi(rsProps, OleDbIids.IRowsetInfo, out nint rsInfo));
                                try
                                {
                                    uint* wanted = stackalloc uint[2];
                                    wanted[0] = OleDbPropIds.CommitPreserve;
                                    wanted[1] = OleDbPropIds.CanHoldRows;
                                    var idSet = new DbPropIdSet { PropertyIds = wanted, PropertyIdCount = 2, PropertySetGuid = OleDbPropSetGuids.Rowset };
                                    Assert.Equal(HResults.S_OK, RsInfoGetProps(rsInfo, 1, &idSet, out uint outCnt, out DbPropSet* outSets));
                                    try
                                    {
                                        Assert.Equal(1u, outCnt);
                                        Assert.True(OleDbVariantHelper.TryGetBool(outSets[0].Properties[0].Value, out bool cpVal) && cpVal);
                                        Assert.True(OleDbVariantHelper.TryGetBool(outSets[0].Properties[1].Value, out bool chrVal) && chrVal);
                                    }
                                    finally { OleDbTaskMem.FreePropSets(outCnt, outSets); }
                                }
                                finally { Release(rsInfo); }
                            }
                            finally { Release(rsProps); }

                            // Explicitly disabling IRowsetLocate must still cause Execute(..., IID_IRowsetLocate) to return E_NOINTERFACE.
                            DbProp pNoLoc = new() { PropertyId = OleDbPropIds.IRowsetLocate, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromBool(false) };
                            DbPropSet psNoLoc = new() { Properties = &pNoLoc, PropertyCount = 1, PropertySetGuid = OleDbPropSetGuids.Rowset };
                            Assert.Equal(HResults.S_OK, CmdPropsSet(cmdProps, 1, &psNoLoc));
                            Assert.Equal(HResults.E_NOINTERFACE, CmdExecute(cmd, 0, OleDbIids.IRowsetLocate, null, out _, out nint noLocRs));
                            Assert.Equal(0, noLocRs);
                        }
                        finally
                        {
                            Release(cmdProps);
                            Release(cmdAcc);
                            Release(cwp);
                            Release(prep);
                        }

                        // --- (C2) IRowsetInfo::GetSpecification survives caller Release(cmd) with zero UAF ---
                        Assert.Equal(HResults.S_OK, CmdSetText(cmd, OleDbDialectGuids.Sql, "SELECT ID, Txt FROM G4Items"));
                        Assert.Equal(HResults.S_OK, CmdExecute(cmd, 0, OleDbIids.IRowsetInfo, null, out _, out nint rsSpec));
                        Release(cmd);
                        cmd = 0;
                        try
                        {
                            Guid iCmdIid = OleDbIids.ICommand;
                            nint specCmd = 0;
                            int specHr = ((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)rsSpec)[5])(rsSpec, &iCmdIid, &specCmd);
                            Assert.Equal(HResults.S_OK, specHr);
                            Assert.NotEqual(0, specCmd);
                            Assert.Equal(HResults.S_OK, CmdCancel(specCmd));
                            Release(specCmd);
                        }
                        finally { Release(rsSpec); }
                    }
                    finally { if (cmd != 0) Release(cmd); }

                    // --- (C1) Already-open table rowset sees writes inside StartTransaction & across retaining Commit ---
                    DbProp* openProps = stackalloc DbProp[2];
                    openProps[0] = new DbProp { PropertyId = OleDbPropIds.CommitPreserve, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromBool(true) };
                    openProps[1] = new DbProp { PropertyId = OleDbPropIds.CanHoldRows, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromBool(true) };
                    DbPropSet openPropSet = new() { Properties = openProps, PropertyCount = 2, PropertySetGuid = OleDbPropSetGuids.Rowset };

                    nint tblPtr = Marshal.StringToCoTaskMemUni("G4Items");
                    try
                    {
                        var tblId = DbId.FromName((char*)tblPtr);
                        Assert.Equal(HResults.S_OK, OpenRowset(openRs, 0, &tblId, null, OleDbIids.IRowset, 1, &openPropSet, out nint openTblRs));
                        try
                        {
                            // Open before StartTransaction: sees 2 rows.
                            Assert.Equal(2, ReadIdAndTxtRows(openTblRs).Count);

                            // Start local transaction & insert row 30 via SQL command; already-open rowset must see row 30!
                            Assert.Equal(HResults.S_OK, TxnStart(tx, OleDbConstants.ISOLATIONLEVEL_READCOMMITTED, 0, 0, out _));
                            ExecuteDml(session, "INSERT INTO G4Items (ID, Txt) VALUES (30, 'GammaInTxn')");
                            Assert.Equal(HResults.S_OK, RsRestartPosition(openTblRs));
                            List<(int Id, string? Txt)> inTxnRows = ReadIdAndTxtRows(openTblRs);
                            Assert.Contains(inTxnRows, r => r.Id == 30 && r.Txt == "GammaInTxn");

                            // Retaining commit: starts a new transaction immediately; insert row 40 -> already-open rowset sees row 40!
                            Assert.Equal(HResults.S_OK, TxnCommit(tx, fRetaining: 1));
                            ExecuteDml(session, "INSERT INTO G4Items (ID, Txt) VALUES (40, 'DeltaRetained')");
                            Assert.Equal(HResults.S_OK, RsRestartPosition(openTblRs));
                            List<(int Id, string? Txt)> retainedRows = ReadIdAndTxtRows(openTblRs);
                            Assert.Contains(retainedRows, r => r.Id == 40 && r.Txt == "DeltaRetained");

                            Assert.Equal(HResults.S_OK, TxnCommit(tx, fRetaining: 0));
                        }
                        finally { Release(openTblRs); }
                    }
                    finally { Marshal.FreeCoTaskMem(tblPtr); }

                    // --- (D) IDBSchemaRowset enforces TABLE_CATALOG, TABLE_SCHEMA, and Indexes TYPE restrictions ---
                    NativeVariant* catRestr = stackalloc NativeVariant[4];
                    catRestr[0] = OleDbVariantHelper.FromBstr("NonExistentCatalog");
                    catRestr[1] = default;
                    catRestr[2] = default;
                    catRestr[3] = default;
                    try
                    {
                        Assert.Equal(HResults.S_OK, SchemaGetRowset(schema, 0, OleDbSchemaGuids.Tables, 4, catRestr, OleDbIids.IRowset, 0, null, out nint emptyCatRs));
                        try { Assert.Empty(ReadSingleStringColumn(emptyCatRs, 3)); }
                        finally { Release(emptyCatRs); }
                    }
                    finally { OleDbTaskMem.ClearVariant(&catRestr[0]); }

                    // Indexes TYPE restriction: TYPE=2 (hash) returns 0 rows, TYPE=1 (B-Tree) returns rows.
                    NativeVariant* idxRestr = stackalloc NativeVariant[5];
                    idxRestr[0] = default;
                    idxRestr[1] = default;
                    idxRestr[2] = default;
                    idxRestr[3] = OleDbVariantHelper.FromI2(2);
                    idxRestr[4] = OleDbVariantHelper.FromBstr("G4Items");
                    try
                    {
                        Assert.Equal(HResults.S_OK, SchemaGetRowset(schema, 0, OleDbSchemaGuids.Indexes, 5, idxRestr, OleDbIids.IRowset, 0, null, out nint hashIdxRs));
                        try { Assert.Empty(ReadSingleStringColumn(hashIdxRs, 6)); }
                        finally { Release(hashIdxRs); }

                        idxRestr[3] = OleDbVariantHelper.FromI2(1);
                        Assert.Equal(HResults.S_OK, SchemaGetRowset(schema, 0, OleDbSchemaGuids.Indexes, 5, idxRestr, OleDbIids.IRowset, 0, null, out nint btreeIdxRs));
                        try { Assert.NotEmpty(ReadSingleStringColumn(btreeIdxRs, 6)); }
                        finally { Release(btreeIdxRs); }
                    }
                    finally { OleDbTaskMem.ClearVariant(&idxRestr[4]); }
                }
                finally
                {
                    Release(schema);
                    Release(tx);
                    Release(openRs);
                    Release(cc);
                }
            }
            finally
            {
                Release(session);
                Release(dso);
            }
        }
        finally { Directory.Delete(work, recursive: true); }
    }

    private static void ExecuteDml(nint session, string sql)
    {
        Assert.Equal(HResults.S_OK, Qi(session, OleDbIids.IDBCreateCommand, out nint cc));
        try
        {
            Assert.Equal(HResults.S_OK, CreateCommand(cc, 0, OleDbIids.ICommandText, out nint cmd));
            try
            {
                Assert.Equal(HResults.S_OK, CmdSetText(cmd, OleDbDialectGuids.Sql, sql));
                Assert.Equal(HResults.S_OK, CmdExecute(cmd, 0, Guid.Empty, null, out _, out _));
            }
            finally { Release(cmd); }
        }
        finally { Release(cc); }
    }

    private static List<string> ReadSingleStringColumn(nint rs, ulong ordinal)
    {
        var list = new List<string>();
        Assert.Equal(HResults.S_OK, Qi(rs, OleDbIids.IAccessor, out nint acc));
        try
        {
            var b = new DbBinding
            {
                Ordinal = ordinal,
                ObStatus = 0,
                ObLength = 8,
                ObValue = 16,
                MaxLen = 256,
                Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_LENGTH | OleDbConstants.DBPART_VALUE,
                Type = OleDbConstants.DBTYPE_WSTR,
            };
            Assert.Equal(HResults.S_OK, AccCreate(acc, OleDbConstants.DBACCESSOR_ROWDATA, 1, &b, 0, out nuint hAcc));
            try
            {
                byte* buf = stackalloc byte[280];
                while (true)
                {
                    nuint* handles = null;
                    int hr = RsGetNextRows(rs, 0, 0, 32, out ulong got, ref handles);
                    if (got == 0) break;
                    try
                    {
                        for (ulong i = 0; i < got; i++)
                        {
                            Assert.Equal(HResults.S_OK, RsGetData(rs, handles[i], hAcc, buf));
                            if (Unsafe.ReadUnaligned<uint>(buf + 0) != OleDbConstants.DBSTATUS_S_ISNULL)
                            {
                                list.Add(Marshal.PtrToStringUni((nint)(buf + 16)) ?? string.Empty);
                            }
                        }
                    }
                    finally
                    {
                        Assert.Equal(HResults.S_OK, RsReleaseRows(rs, got, handles));
                        OleDbTaskMem.CoTaskMemFree(handles);
                    }
                    if (hr == OleDbHResults.DB_S_ENDOFROWSET) break;
                }
            }
            finally { Assert.Equal(HResults.S_OK, AccRelease(acc, hAcc, out _)); }
        }
        finally { Release(acc); }
        return list;
    }

    /// <summary>
    /// Controlled COM <c>ISequentialStream</c> test double that tracks provider <c>AddRef</c>/<c>Release</c> balance
    /// and <c>Read</c> chunk callbacks, with optional mid-stream failure injection (<c>T-PLAT-57</c>, <c>OLE-STREAM</c>).
    /// </summary>
    private sealed unsafe class TestInputStream : ComObject
    {
        private static readonly nint Vtable = BuildVtable();
        private readonly byte[] _bytes;
        private readonly int _chunkLimit;
        private readonly int _failOnChunk;
        private int _pos;

        public int AddRefCount;
        public int ReleaseCount;
        public int ReadCalls;

        private TestInputStream(byte[] bytes, int chunkLimit, int failOnChunk)
            : base(Vtable)
        {
            _bytes = bytes;
            _chunkLimit = chunkLimit;
            _failOnChunk = failOnChunk;
        }

        public static TestInputStream Create(byte[] bytes, int chunkLimit, int failOnChunk, out nint ptr)
        {
            var inst = new TestInputStream(bytes, chunkLimit, failOnChunk);
            nint p = 0;
            Assert.Equal(HResults.S_OK, inst.Publish(OleDbIids.ISequentialStream, &p));
            ptr = p;
            return inst;
        }

        protected override int HeadFor(in Guid iid) => iid == OleDbIids.ISequentialStream ? 0 : -1;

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

        [UnmanagedCallersOnly]
        private static int QiEntry(nint self, Guid* riid, nint* ppv)
        {
            TestInputStream inst = Recover<TestInputStream>(self);
            int hr = inst.QueryInterface(*riid, ppv);
            if (hr == HResults.S_OK) Interlocked.Increment(ref inst.AddRefCount);
            return hr;
        }

        [UnmanagedCallersOnly]
        private static uint AddRefEntry(nint self)
        {
            TestInputStream inst = Recover<TestInputStream>(self);
            Interlocked.Increment(ref inst.AddRefCount);
            return inst.AddRef();
        }

        [UnmanagedCallersOnly]
        private static uint ReleaseEntry(nint self)
        {
            TestInputStream inst = Recover<TestInputStream>(self);
            Interlocked.Increment(ref inst.ReleaseCount);
            return inst.Release();
        }

        [UnmanagedCallersOnly]
        private static int ReadEntry(nint self, byte* pv, uint cb, uint* pcbRead)
        {
            TestInputStream inst = Recover<TestInputStream>(self);
            int callNum = Interlocked.Increment(ref inst.ReadCalls);
            if (inst._failOnChunk > 0 && callNum == inst._failOnChunk)
            {
                if (pcbRead is not null) *pcbRead = 0;
                return OleDbHResults.STG_E_READFAULT;
            }
            int remaining = inst._bytes.Length - inst._pos;
            if (remaining <= 0)
            {
                if (pcbRead is not null) *pcbRead = 0;
                return OleDbHResults.S_FALSE;
            }
            int take = Math.Min(Math.Min(remaining, inst._chunkLimit), (int)Math.Min(cb, int.MaxValue));
            inst._bytes.AsSpan(inst._pos, take).CopyTo(new Span<byte>(pv, take));
            inst._pos += take;
            if (pcbRead is not null) *pcbRead = (uint)take;
            return HResults.S_OK;
        }

        [UnmanagedCallersOnly]
        private static int WriteEntry(nint self, byte* pv, uint cb, uint* pcbWritten) => OleDbHResults.STG_E_ACCESSDENIED;
    }
}
