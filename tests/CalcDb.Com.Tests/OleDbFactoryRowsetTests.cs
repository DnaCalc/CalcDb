using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using CalcDb.Catalog;
using CalcDb.Com.Activation;
using CalcDb.Com.Com;
using CalcDb.Com.Host;
using CalcDb.Com.OleDb;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Construction-slice tests for <c>W-L5/factory-rowset</c> (<c>mzxs</c>; II-14 §§27–30; II-16 §23; A-02 R-OLEDB-1:
/// <c>OLE-ACT</c>, <c>OLE-PROP</c>, <c>OLE-ACCESS</c>, <c>OLE-BUFFER</c>, <c>OLE-FETCH</c>, <c>OLE-ROWLIFE</c>;
/// <c>T-PLAT-51..53/55</c>, <c>T-INT-02..04</c>).
/// Exercises CalcDb's genuine x64 OLE DB provider directly through hand-laid-out COM vtables over frozen
/// <c>.accdb</c> and <c>.mdb</c> fixtures, comparing every bound buffer read against native <c>CalcDb.Isam</c>
/// ground truth without forwarding through DAO or ADO.
/// </summary>
public sealed unsafe class OleDbFactoryRowsetTests
{
    // Frozen repository fixtures (probes/fixtures.json):
    private const string OleDbV2AccdbSha = "3616122cce29bd4b057713e17102cbcde53bad9f8f4f28fb479849313e87615e"; // r-oledb-odbc-v2-accdb.accdb
    private const string OleDbV2MdbSha = "7bd7ceb48b5ea4897446fa758617b0f44b31a4aa4fe744c07dcb05ddbc8a523c";   // r-oledb-odbc-v2-mdb.mdb
    private const string BigIntAccdbSha = "b3d92d52ac8e5ec84585b25d656969a06c0eda71bbdadfe9244a637a4f54c606";  // r-fmt-1-accdb-bigint.accdb
    private const string EncAccdbPwdSha = "a600315c68381483bc92930fd03bec53617bea16c059f904e3132f298815b610";  // r-enc-link-enc-accdb-pwd.accdb (pwd=secret1)

    private static string ExtractFixture(string dir, string fileName, string sha256)
    {
        byte[] bytes = ArtifactStore.ForRepository(DeclarationGenerationTests.Root()).ReadAll(sha256);
        string path = Path.Combine(dir, fileName);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    // --- Raw x64 COM vtable invocation helpers ---

    private static int Qi(nint unk, Guid iid, out nint ppv)
    {
        nint res = 0;
        int hr = ((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)unk)[0])(unk, &iid, &res);
        ppv = res;
        return hr;
    }

    private static uint AddRef(nint unk) =>
        ((delegate* unmanaged<nint, uint>)(*(nint**)unk)[1])(unk);

    private static uint Release(nint unk) =>
        unk == 0 ? 0 : ((delegate* unmanaged<nint, uint>)(*(nint**)unk)[2])(unk);

    private static nint IdentityOf(nint unk)
    {
        Assert.Equal(HResults.S_OK, Qi(unk, ComIids.IUnknown, out nint id));
        Release(id);
        return id;
    }

    private static int CfCreateInstance(nint cf, nint outer, Guid iid, out nint ppv)
    {
        nint res = 0;
        int hr = ((delegate* unmanaged<nint, nint, Guid*, nint*, int>)(*(nint**)cf)[3])(cf, outer, &iid, &res);
        ppv = res;
        return hr;
    }

    private static int CfLockServer(nint cf, bool lockServer) =>
        ((delegate* unmanaged<nint, int, int>)(*(nint**)cf)[4])(cf, lockServer ? 1 : 0);

    private static int DbInitInitialize(nint dbInit) =>
        ((delegate* unmanaged<nint, int>)(*(nint**)dbInit)[3])(dbInit);

    private static int DbInitUninitialize(nint dbInit) =>
        ((delegate* unmanaged<nint, int>)(*(nint**)dbInit)[4])(dbInit);

    private static int DbPropsGetProperties(nint dbProps, uint idSetCount, DbPropIdSet* idSets, out uint outCount, out DbPropSet* outSets)
    {
        uint c = 0;
        DbPropSet* s = null;
        int hr = ((delegate* unmanaged<nint, uint, DbPropIdSet*, uint*, DbPropSet**, int>)(*(nint**)dbProps)[3])(dbProps, idSetCount, idSets, &c, &s);
        outCount = c;
        outSets = s;
        return hr;
    }

    private static int DbPropsGetPropertyInfo(nint dbProps, uint idSetCount, DbPropIdSet* idSets, out uint outCount, out DbPropInfoSet* outSets, out char* descBuf)
    {
        uint c = 0;
        DbPropInfoSet* s = null;
        char* buf = null;
        int hr = ((delegate* unmanaged<nint, uint, DbPropIdSet*, uint*, DbPropInfoSet**, char**, int>)(*(nint**)dbProps)[4])(dbProps, idSetCount, idSets, &c, &s, &buf);
        outCount = c;
        outSets = s;
        descBuf = buf;
        return hr;
    }

    private static int DbPropsSetProperties(nint dbProps, uint setCount, DbPropSet* sets) =>
        ((delegate* unmanaged<nint, uint, DbPropSet*, int>)(*(nint**)dbProps)[5])(dbProps, setCount, sets);

    private static int DbCreateSession(nint createSession, nint outer, Guid iid, out nint session)
    {
        nint s = 0;
        int hr = ((delegate* unmanaged<nint, nint, Guid*, nint*, int>)(*(nint**)createSession)[3])(createSession, outer, &iid, &s);
        session = s;
        return hr;
    }

    private static int PersistGetClassId(nint persist, out Guid clsid)
    {
        Guid g = default;
        int hr = ((delegate* unmanaged<nint, Guid*, int>)(*(nint**)persist)[3])(persist, &g);
        clsid = g;
        return hr;
    }

    private static int OpenRowset(nint openRowset, nint outer, DbId* tableId, DbId* indexId, Guid iid, uint setCount, DbPropSet* sets, out nint rowset)
    {
        nint rs = 0;
        int hr = ((delegate* unmanaged<nint, nint, DbId*, DbId*, Guid*, uint, DbPropSet*, nint*, int>)(*(nint**)openRowset)[3])(
            openRowset, outer, tableId, indexId, &iid, setCount, sets, &rs);
        rowset = rs;
        return hr;
    }

    private static int SessionGetProperties(nint sessProps, uint idSetCount, DbPropIdSet* idSets, out uint outCount, out DbPropSet* outSets)
    {
        uint c = 0;
        DbPropSet* s = null;
        int hr = ((delegate* unmanaged<nint, uint, DbPropIdSet*, uint*, DbPropSet**, int>)(*(nint**)sessProps)[3])(sessProps, idSetCount, idSets, &c, &s);
        outCount = c;
        outSets = s;
        return hr;
    }

    private static int SessionSetProperties(nint sessProps, uint setCount, DbPropSet* sets) =>
        ((delegate* unmanaged<nint, uint, DbPropSet*, int>)(*(nint**)sessProps)[4])(sessProps, setCount, sets);

    private static int SessionGetDataSource(nint getDs, Guid iid, out nint ds)
    {
        nint d = 0;
        int hr = ((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)getDs)[3])(getDs, &iid, &d);
        ds = d;
        return hr;
    }

    private static int RowsetAddRefRows(nint rs, ulong count, nuint* handles, uint* refs, uint* statuses) =>
        ((delegate* unmanaged<nint, ulong, nuint*, uint*, uint*, int>)(*(nint**)rs)[3])(rs, count, handles, refs, statuses);

    private static int RowsetGetData(nint rs, nuint hRow, nuint hAccessor, byte* pData) =>
        ((delegate* unmanaged<nint, nuint, nuint, byte*, int>)(*(nint**)rs)[4])(rs, hRow, hAccessor, pData);

    private static int RowsetGetNextRows(nint rs, nuint chapter, long offset, long cRows, out ulong obtained, ref nuint* handles)
    {
        ulong got = 0;
        nuint* ptr = handles;
        int hr = ((delegate* unmanaged<nint, nuint, long, long, ulong*, nuint**, int>)(*(nint**)rs)[5])(rs, chapter, offset, cRows, &got, &ptr);
        obtained = got;
        handles = ptr;
        return hr;
    }

    private static int RowsetReleaseRows(nint rs, ulong count, nuint* handles, uint* options, uint* refs, uint* statuses) =>
        ((delegate* unmanaged<nint, ulong, nuint*, uint*, uint*, uint*, int>)(*(nint**)rs)[6])(rs, count, handles, options, refs, statuses);

    private static int RowsetRestartPosition(nint rs, nuint chapter) =>
        ((delegate* unmanaged<nint, nuint, int>)(*(nint**)rs)[7])(rs, chapter);

    private static int RowsetInfoGetProperties(nint rsInfo, uint idSetCount, DbPropIdSet* idSets, out uint outCount, out DbPropSet* outSets)
    {
        uint c = 0;
        DbPropSet* s = null;
        int hr = ((delegate* unmanaged<nint, uint, DbPropIdSet*, uint*, DbPropSet**, int>)(*(nint**)rsInfo)[3])(rsInfo, idSetCount, idSets, &c, &s);
        outCount = c;
        outSets = s;
        return hr;
    }

    private static int RowsetInfoGetReferencedRowset(nint rsInfo, ulong ordinal, Guid iid, out nint refRs)
    {
        nint r = 0;
        int hr = ((delegate* unmanaged<nint, ulong, Guid*, nint*, int>)(*(nint**)rsInfo)[4])(rsInfo, ordinal, &iid, &r);
        refRs = r;
        return hr;
    }

    private static int RowsetInfoGetSpecification(nint rsInfo, Guid iid, out nint spec)
    {
        nint s = 0;
        int hr = ((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)rsInfo)[5])(rsInfo, &iid, &s);
        spec = s;
        return hr;
    }

    private static int AccessorAddRef(nint acc, nuint hAcc, out uint refs)
    {
        uint r = 0;
        int hr = ((delegate* unmanaged<nint, nuint, uint*, int>)(*(nint**)acc)[3])(acc, hAcc, &r);
        refs = r;
        return hr;
    }

    private static int AccessorCreate(nint acc, uint flags, ulong count, DbBinding* bindings, ulong cbRowSize, out nuint hAcc, uint* statuses)
    {
        nuint h = 0;
        int hr = ((delegate* unmanaged<nint, uint, ulong, DbBinding*, ulong, nuint*, uint*, int>)(*(nint**)acc)[4])(acc, flags, count, bindings, cbRowSize, &h, statuses);
        hAcc = h;
        return hr;
    }

    private static int AccessorGetBindings(nint acc, nuint hAcc, out uint flags, out ulong count, out DbBinding* bindings)
    {
        uint f = 0;
        ulong c = 0;
        DbBinding* b = null;
        int hr = ((delegate* unmanaged<nint, nuint, uint*, ulong*, DbBinding**, int>)(*(nint**)acc)[5])(acc, hAcc, &f, &c, &b);
        flags = f;
        count = c;
        bindings = b;
        return hr;
    }

    private static int AccessorRelease(nint acc, nuint hAcc, out uint refs)
    {
        uint r = 0;
        int hr = ((delegate* unmanaged<nint, nuint, uint*, int>)(*(nint**)acc)[6])(acc, hAcc, &r);
        refs = r;
        return hr;
    }

    private static int ColumnsInfoGetColumnInfo(nint colInfo, out ulong count, out DbColumnInfo* infos, out char* strBuf)
    {
        ulong c = 0;
        DbColumnInfo* i = null;
        char* s = null;
        int hr = ((delegate* unmanaged<nint, ulong*, DbColumnInfo**, char**, int>)(*(nint**)colInfo)[3])(colInfo, &c, &i, &s);
        count = c;
        infos = i;
        strBuf = s;
        return hr;
    }

    private static int ColumnsInfoMapColumnIds(nint colInfo, ulong count, DbId* ids, ulong* ordinals) =>
        ((delegate* unmanaged<nint, ulong, DbId*, ulong*, int>)(*(nint**)colInfo)[4])(colInfo, count, ids, ordinals);

    private static int LocateCompare(nint locate, nuint chapter, ulong cb1, byte* b1, ulong cb2, byte* b2, out uint cmp)
    {
        uint c = 0;
        int hr = ((delegate* unmanaged<nint, nuint, ulong, byte*, ulong, byte*, uint*, int>)(*(nint**)locate)[8])(locate, chapter, cb1, b1, cb2, b2, &c);
        cmp = c;
        return hr;
    }

    private static int LocateGetRowsAt(nint locate, nuint watch, nuint chapter, ulong cbBm, byte* pBm, long offset, long cRows, out ulong obtained, ref nuint* handles)
    {
        ulong got = 0;
        nuint* ptr = handles;
        int hr = ((delegate* unmanaged<nint, nuint, nuint, ulong, byte*, long, long, ulong*, nuint**, int>)(*(nint**)locate)[9])(
            locate, watch, chapter, cbBm, pBm, offset, cRows, &got, &ptr);
        obtained = got;
        handles = ptr;
        return hr;
    }

    private static int LocateGetRowsByBookmark(nint locate, nuint chapter, ulong count, ulong* cbs, byte** bms, nuint* handles, uint* statuses) =>
        ((delegate* unmanaged<nint, nuint, ulong, ulong*, byte**, nuint*, uint*, int>)(*(nint**)locate)[10])(locate, chapter, count, cbs, bms, handles, statuses);

    private static int LocateHash(nint locate, nuint chapter, ulong count, ulong* cbs, byte** bms, ulong* hashes, uint* statuses) =>
        ((delegate* unmanaged<nint, nuint, ulong, ulong*, byte**, ulong*, uint*, int>)(*(nint**)locate)[11])(locate, chapter, count, cbs, bms, hashes, statuses);

    private static int GetClassObject(Guid clsid, Guid iid, out nint ppv)
    {
        nint res = 0;
        delegate* unmanaged<Guid*, Guid*, nint*, int> fn = &Exports.DllGetClassObject;
        int hr = fn(&clsid, &iid, &res);
        ppv = res;
        return hr;
    }

    private static (nint DataSource, nint Session) OpenInitializedSession(string dbPath, int? mode = null, string? dbPassword = null)
    {
        Assert.Equal(HResults.S_OK, GetClassObject(OleDbDataSourceObject.OwnClsid, ComIids.IClassFactory, out nint cf));
        try
        {
            Assert.Equal(HResults.S_OK, CfCreateInstance(cf, 0, OleDbIids.IDBInitialize, out nint dso));
            Assert.Equal(HResults.S_OK, Qi(dso, OleDbIids.IDBProperties, out nint props));
            try
            {
                var propList = new List<DbProp>
                {
                    new()
                    {
                        PropertyId = OleDbPropIds.InitDataSource,
                        Options = OleDbConstants.DBPROPOPTIONS_REQUIRED,
                        Value = OleDbVariantHelper.FromBstr(dbPath),
                    },
                };
                if (mode is { } m)
                {
                    propList.Add(new DbProp
                    {
                        PropertyId = OleDbPropIds.InitMode,
                        Options = OleDbConstants.DBPROPOPTIONS_REQUIRED,
                        Value = OleDbVariantHelper.FromI4(m),
                    });
                }

                DbProp[] propArr = [.. propList];
                try
                {
                    fixed (DbProp* pProps = propArr)
                    {
                        var set = new DbPropSet { Properties = pProps, PropertyCount = (uint)propArr.Length, PropertySetGuid = OleDbPropSetGuids.DbInit };
                        Assert.Equal(HResults.S_OK, DbPropsSetProperties(props, 1, &set));
                    }
                }
                finally
                {
                    for (int i = 0; i < propArr.Length; i++)
                    {
                        fixed (NativeVariant* pv = &propArr[i].Value)
                        {
                            OleDbTaskMem.ClearVariant(pv);
                        }
                    }
                }

                if (dbPassword is not null)
                {
                    var pwdProp = new DbProp
                    {
                        PropertyId = OleDbPropIds.JetDatabasePassword,
                        Options = OleDbConstants.DBPROPOPTIONS_REQUIRED,
                        Value = OleDbVariantHelper.FromBstr(dbPassword),
                    };
                    try
                    {
                        var jetSet = new DbPropSet { Properties = &pwdProp, PropertyCount = 1, PropertySetGuid = OleDbPropSetGuids.JetOleDbInit };
                        Assert.Equal(HResults.S_OK, DbPropsSetProperties(props, 1, &jetSet));
                    }
                    finally
                    {
                        OleDbTaskMem.ClearVariant(&pwdProp.Value);
                    }
                }
            }
            finally
            {
                Release(props);
            }

            Assert.Equal(HResults.S_OK, DbInitInitialize(dso));
            Assert.Equal(HResults.S_OK, Qi(dso, OleDbIids.IDBCreateSession, out nint createSess));
            try
            {
                Assert.Equal(HResults.S_OK, DbCreateSession(createSess, 0, OleDbIids.IOpenRowset, out nint session));
                return (dso, session);
            }
            finally
            {
                Release(createSess);
            }
        }
        finally
        {
            Release(cf);
        }
    }

    /// <summary>Controlled outer IUnknown for COM aggregation testing (<c>OLE-ACT</c>; <c>r-q2-ado-misc/ole-act-datasource-routes</c>).</summary>
    private sealed class TestOuterAggregator : ComObject
    {
        private static readonly nint Vtable = BuildVtable();
        public int OuterQiCalls;
        public int OuterAddRefCalls;
        public int OuterReleaseCalls;

        public TestOuterAggregator() : base(Vtable)
        {
        }

        protected override int HeadFor(in Guid iid) => -1;

        private static nint BuildVtable()
        {
            nint* t = (nint*)NativeMemory.AllocZeroed(3, (nuint)sizeof(nint));
            t[0] = (nint)(delegate* unmanaged<nint, Guid*, nint*, int>)&OuterQi;
            t[1] = (nint)(delegate* unmanaged<nint, uint>)&OuterAddRef;
            t[2] = (nint)(delegate* unmanaged<nint, uint>)&OuterRelease;
            return (nint)t;
        }

        [UnmanagedCallersOnly]
        private static int OuterQi(nint self, Guid* iid, nint* res)
        {
            TestOuterAggregator outer = Recover<TestOuterAggregator>(self);
            outer.OuterQiCalls++;
            return outer.QueryInterface(*iid, res);
        }

        [UnmanagedCallersOnly]
        private static uint OuterAddRef(nint self)
        {
            TestOuterAggregator outer = Recover<TestOuterAggregator>(self);
            outer.OuterAddRefCalls++;
            return outer.AddRef();
        }

        [UnmanagedCallersOnly]
        private static uint OuterRelease(nint self)
        {
            TestOuterAggregator outer = Recover<TestOuterAggregator>(self);
            outer.OuterReleaseCalls++;
            return outer.Release();
        }
    }

    // =========================================================================
    // 1. x64 ABI Layout Assertions (T-INT-02..04, T-PLAT-53, A-02 R-OLEDB-1)
    // =========================================================================

    [Fact]
    public void X64_oledb_struct_sizes_and_offsets_match_windows_sdk_headers()
    {
        // Verified against Windows SDK 10.0.26100.0\um\oledb.h (_WIN64, pack 8).
        Assert.Equal(8, IntPtr.Size);
        Assert.Equal(4, sizeof(uint));  // DBSTATUS / DBREFCOUNT
        Assert.Equal(8, sizeof(ulong)); // DBLENGTH / DBBYTEOFFSET / DBORDINAL / DBBKMARK / DBCOUNTITEM

        Assert.Equal(32, sizeof(DbId));
        Assert.Equal(72, sizeof(DbProp));
        Assert.Equal(32, sizeof(DbPropSet));
        Assert.Equal(32, sizeof(DbPropIdSet));
        Assert.Equal(48, sizeof(DbPropInfo));
        Assert.Equal(32, sizeof(DbPropInfoSet));
        Assert.Equal(20, sizeof(DbObject));
        Assert.Equal(16, sizeof(DbBindExt));
        Assert.Equal(88, sizeof(DbBinding));
        Assert.Equal(80, sizeof(DbColumnInfo));
        Assert.Equal(19, sizeof(DbNumeric));
        Assert.Equal(6, sizeof(DbDate));
        Assert.Equal(6, sizeof(DbTime));
        Assert.Equal(16, sizeof(DbTimeStamp));

        Assert.Equal(16, Marshal.OffsetOf<DbProp>(nameof(DbProp.ColId)).ToInt32());
        Assert.Equal(48, Marshal.OffsetOf<DbProp>(nameof(DbProp.Value)).ToInt32());

        Assert.Equal(0, Marshal.OffsetOf<DbBinding>(nameof(DbBinding.Ordinal)).ToInt32());
        Assert.Equal(8, Marshal.OffsetOf<DbBinding>(nameof(DbBinding.ObValue)).ToInt32());
        Assert.Equal(16, Marshal.OffsetOf<DbBinding>(nameof(DbBinding.ObLength)).ToInt32());
        Assert.Equal(24, Marshal.OffsetOf<DbBinding>(nameof(DbBinding.ObStatus)).ToInt32());
        Assert.Equal(56, Marshal.OffsetOf<DbBinding>(nameof(DbBinding.Part)).ToInt32());
        Assert.Equal(60, Marshal.OffsetOf<DbBinding>(nameof(DbBinding.MemOwner)).ToInt32());
        Assert.Equal(64, Marshal.OffsetOf<DbBinding>(nameof(DbBinding.ParamIO)).ToInt32());
        Assert.Equal(72, Marshal.OffsetOf<DbBinding>(nameof(DbBinding.MaxLen)).ToInt32());
        Assert.Equal(84, Marshal.OffsetOf<DbBinding>(nameof(DbBinding.Type)).ToInt32());
        Assert.Equal(86, Marshal.OffsetOf<DbBinding>(nameof(DbBinding.Precision)).ToInt32());
        Assert.Equal(87, Marshal.OffsetOf<DbBinding>(nameof(DbBinding.Scale)).ToInt32());

        Assert.Equal(16, Marshal.OffsetOf<DbColumnInfo>(nameof(DbColumnInfo.Ordinal)).ToInt32());
        Assert.Equal(24, Marshal.OffsetOf<DbColumnInfo>(nameof(DbColumnInfo.Flags)).ToInt32());
        Assert.Equal(32, Marshal.OffsetOf<DbColumnInfo>(nameof(DbColumnInfo.ColumnSize)).ToInt32());
        Assert.Equal(40, Marshal.OffsetOf<DbColumnInfo>(nameof(DbColumnInfo.Type)).ToInt32());
        Assert.Equal(48, Marshal.OffsetOf<DbColumnInfo>(nameof(DbColumnInfo.ColumnId)).ToInt32());
    }

    // =========================================================================
    // 2. OLE-ACT: Factory, Aggregation, Hierarchy & Open Refusals (T-PLAT-51/52)
    // =========================================================================

    [Fact]
    public void OleAct_factory_aggregation_and_hierarchy_match_recorded_ace_routes()
    {
        // Records: evidence/r-q2-ado-misc/ole-act-datasource-routes (5e42b5bbdd.a1),
        //          evidence/r-q2-ado-misc/ole-act-datasource-interfaces (d76129418f.a1).
        Guid ownClsid = OleDbDataSourceObject.OwnClsid;
        Guid compatClsid = OleDbDataSourceObject.CompatibilityClsid;
        Guid cfIid = ComIids.IClassFactory;

        // Compatibility identity (Microsoft.ACE.OLEDB.12.0) is refused standalone without an active host binding.
        Assert.Equal(HResults.CLASS_E_CLASSNOTAVAILABLE, GetClassObject(compatClsid, cfIid, out nint compatCf));
        Assert.Equal(0, compatCf);

        // Own identity (CalcDb.OLEDB.12.0) activates standalone via DllGetClassObject.
        Assert.Equal(HResults.S_OK, GetClassObject(ownClsid, cfIid, out nint cf));
        Assert.NotEqual(0, cf);
        try
        {
            long underflowsBefore = ModuleLifetime.LockUnderflows;
            Assert.Equal(HResults.S_OK, CfLockServer(cf, true));
            Assert.True(ModuleLifetime.Locks >= 1);
            Assert.Equal(HResults.S_OK, CfLockServer(cf, false));
            Assert.Equal(underflowsBefore, ModuleLifetime.LockUnderflows);

            // Plain creation: IUnknown, IDBInitialize, IDBProperties succeed; IDispatch fails E_NOINTERFACE (0x80004002).
            Assert.Equal(HResults.S_OK, CfCreateInstance(cf, 0, ComIids.IUnknown, out nint dUnk));
            Assert.Equal(HResults.E_NOINTERFACE, Qi(dUnk, ComIids.IDispatch, out nint badDisp));
            Assert.Equal(0, badDisp);
            Assert.Equal(HResults.S_OK, Qi(dUnk, OleDbIids.IDBInitialize, out nint dInit));
            Assert.Equal(HResults.S_OK, Qi(dUnk, OleDbIids.IDBProperties, out nint dProps));
            Assert.Equal(HResults.S_OK, Qi(dUnk, OleDbIids.IDBCreateSession, out nint dCreateSess));
            Assert.Equal(HResults.S_OK, Qi(dUnk, OleDbIids.IPersist, out nint dPersist));
            Assert.Equal(HResults.S_OK, PersistGetClassId(dPersist, out Guid reportedClsid));
            Assert.Equal(ownClsid, reportedClsid);

            // Unmodelled/unexposed DataSource interfaces cleanly return E_NOINTERFACE.
            Assert.Equal(HResults.E_NOINTERFACE, Qi(dUnk, OleDbIids.IDBInfo, out _));
            Assert.Equal(HResults.E_NOINTERFACE, Qi(dUnk, OleDbIids.IDBDataSourceAdmin, out _));

            // CreateSession before Initialize returns E_UNEXPECTED.
            Assert.Equal(HResults.E_UNEXPECTED, DbCreateSession(dCreateSess, 0, OleDbIids.IOpenRowset, out nint earlySess));
            Assert.Equal(0, earlySess);

            // Uninitialize before Initialize is S_OK (idempotent).
            Assert.Equal(HResults.S_OK, DbInitUninitialize(dInit));

            // Release all plain DataSource pointers.
            Release(dPersist);
            Release(dCreateSess);
            Release(dProps);
            Release(dInit);
            Assert.Equal(0u, Release(dUnk));

            // Direct CreateInstance(IDispatch) returns E_NOINTERFACE (r-q2-ado-misc/ole-act-datasource-routes step 8).
            Assert.Equal(HResults.E_NOINTERFACE, CfCreateInstance(cf, 0, ComIids.IDispatch, out nint noDisp));
            Assert.Equal(0, noDisp);

            // Aggregation (r-q2-ado-misc/ole-act-datasource-routes steps 6, 7, 9):
            var outer = new TestOuterAggregator();
            try
            {
                // Outer + non-IUnknown (IDBInitialize or IDispatch) -> DB_E_NOAGGREGATION (0x80040E22)!
                Assert.Equal(OleDbHResults.DB_E_NOAGGREGATION, CfCreateInstance(cf, outer.Identity, OleDbIids.IDBInitialize, out nint aggBad1));
                Assert.Equal(0, aggBad1);
                Assert.Equal(OleDbHResults.DB_E_NOAGGREGATION, CfCreateInstance(cf, outer.Identity, ComIids.IDispatch, out nint aggBad2));
                Assert.Equal(0, aggBad2);

                // Outer + IUnknown -> S_OK, returns non-delegating inner IUnknown; inner QI(IDBInitialize) delegates IUnknown to outer.
                Assert.Equal(HResults.S_OK, CfCreateInstance(cf, outer.Identity, ComIids.IUnknown, out nint innerUnk));
                Assert.NotEqual(0, innerUnk);
                Assert.Equal(HResults.S_OK, Qi(innerUnk, OleDbIids.IDBInitialize, out nint innerInit));
                Assert.Equal(1, outer.OuterAddRefCalls); // delegated AddRef through outer
                Assert.Equal(HResults.E_NOINTERFACE, Qi(innerInit, ComIids.IDispatch, out _));
                Assert.True(outer.OuterQiCalls >= 1);
                Release(innerInit); // delegated Release through outer
                Assert.Equal(1, outer.OuterReleaseCalls);
                Assert.Equal(0u, Release(innerUnk)); // final release on non-delegating inner
            }
            finally
            {
                outer.Release();
            }
        }
        finally
        {
            Assert.Equal(0u, Release(cf));
        }
    }

    [Fact]
    public void OleAct_open_failure_matrix_and_uninitialize_with_open_session()
    {
        // Records: evidence/r-oledb-odbc/error-open-failures (f7cd849588.a1),
        //          evidence/r-oledb-odbc/prop-modes (6dc4bf3de7.a1).
        string work = Directory.CreateTempSubdirectory("calcdb-oledb-act-").FullName;
        try
        {
            string accdb = ExtractFixture(work, "v2.accdb", OleDbV2AccdbSha);
            Assert.Equal(HResults.S_OK, GetClassObject(OleDbDataSourceObject.OwnClsid, ComIids.IClassFactory, out nint cf));
            try
            {
                // (a) Missing DataSource -> DB_SEC_E_AUTH_FAILED (0x80040E4D)
                Assert.Equal(HResults.S_OK, CfCreateInstance(cf, 0, OleDbIids.IDBInitialize, out nint d1));
                Assert.Equal(OleDbHResults.DB_SEC_E_AUTH_FAILED, DbInitInitialize(d1));
                Release(d1);

                // (b) Absent file -> E_FAIL (0x80004005)
                Assert.Equal(HResults.S_OK, CfCreateInstance(cf, 0, OleDbIids.IDBInitialize, out nint d2));
                SetSingleInitString(d2, OleDbPropIds.InitDataSource, Path.Combine(work, "absent.accdb"));
                Assert.Equal(OleDbHResults.E_FAIL, DbInitInitialize(d2));
                Release(d2);

                // (c) Non-Admin User ID -> DB_SEC_E_AUTH_FAILED (0x80040E4D, workgroup security excluded)
                Assert.Equal(HResults.S_OK, CfCreateInstance(cf, 0, OleDbIids.IDBInitialize, out nint d3));
                SetSingleInitString(d3, OleDbPropIds.InitDataSource, accdb);
                SetSingleInitString(d3, OleDbPropIds.AuthUserId, "Alice");
                Assert.Equal(OleDbHResults.DB_SEC_E_AUTH_FAILED, DbInitInitialize(d3));
                Release(d3);

                // (d) External ISAM Extended Properties ("Excel 12.0 Xml;HDR=Yes") -> E_FAIL (0x80004005)
                Assert.Equal(HResults.S_OK, CfCreateInstance(cf, 0, OleDbIids.IDBInitialize, out nint d4));
                SetSingleInitString(d4, OleDbPropIds.InitDataSource, accdb);
                SetSingleInitString(d4, OleDbPropIds.InitProviderString, "Excel 12.0 Xml;HDR=Yes");
                Assert.Equal(OleDbHResults.E_FAIL, DbInitInitialize(d4));
                Release(d4);

                // (e) Unsupported ACE Modes 2, 5, 11, 15 -> DB_E_ERRORSOCCURRED (0x80040E21; r-oledb-odbc/prop-modes)
                foreach (int badMode in new[] { 2, 5, 11, 15 })
                {
                    Assert.Equal(HResults.S_OK, CfCreateInstance(cf, 0, OleDbIids.IDBInitialize, out nint dm));
                    SetSingleInitString(dm, OleDbPropIds.InitDataSource, accdb);
                    SetSingleInitInt(dm, OleDbPropIds.InitMode, badMode);
                    Assert.Equal(OleDbHResults.DB_E_ERRORSOCCURRED, DbInitInitialize(dm));
                    Release(dm);
                }

                // (f) Valid open: double Initialize -> DB_E_ALREADYINITIALIZED; Uninitialize while session live -> DB_E_OBJECTOPEN.
                (nint dso, nint session) = OpenInitializedSession(accdb, mode: 1);
                try
                {
                    Assert.Equal(OleDbHResults.DB_E_ALREADYINITIALIZED, DbInitInitialize(dso));
                    Assert.Equal(OleDbHResults.DB_E_OBJECTOPEN, DbInitUninitialize(dso));

                    // Session hierarchy & wqqp interfaces: IDBCreateCommand / ITransactionLocal now supported; distributed ITransactionJoin & IDispatch -> E_NOINTERFACE.
                    Assert.Equal(HResults.S_OK, Qi(session, OleDbIids.IGetDataSource, out nint getDs));
                    Assert.Equal(HResults.S_OK, SessionGetDataSource(getDs, OleDbIids.IDBInitialize, out nint dsoBack));
                    Assert.Equal(IdentityOf(dso), IdentityOf(dsoBack));
                    Release(dsoBack);
                    Release(getDs);

                    Assert.Equal(HResults.S_OK, Qi(session, OleDbIids.IDBCreateCommand, out nint createCmd));
                    Release(createCmd);
                    Assert.Equal(HResults.S_OK, Qi(session, OleDbIids.ITransactionLocal, out nint txnLocal));
                    Release(txnLocal);
                    Assert.Equal(HResults.E_NOINTERFACE, Qi(session, OleDbIids.ITransactionJoin, out _));
                    Assert.Equal(HResults.E_NOINTERFACE, Qi(session, ComIids.IDispatch, out _));

                    // ISessionProperties: ISOLATIONLEVEL_READCOMMITTED (4096) reported and validated.
                    Assert.Equal(HResults.S_OK, Qi(session, OleDbIids.ISessionProperties, out nint sessProps));
                    Assert.Equal(HResults.S_OK, SessionGetProperties(sessProps, 0, null, out uint spCount, out DbPropSet* spSets));
                    try
                    {
                        Assert.Equal(1u, spCount);
                        Assert.Equal(OleDbPropSetGuids.Session, spSets[0].PropertySetGuid);
                        Assert.Equal(OleDbConstants.ISOLATIONLEVEL_READCOMMITTED, unchecked((int)spSets[0].Properties[0].Value.Int64));
                    }
                    finally
                    {
                        OleDbTaskMem.FreePropSets(spCount, spSets);
                    }
                    Release(sessProps);
                }
                finally
                {
                    Release(session);
                }

                // Now session is closed -> Uninitialize succeeds!
                Assert.Equal(HResults.S_OK, DbInitUninitialize(dso));
                Release(dso);
            }
            finally
            {
                Release(cf);
            }
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    private static void SetSingleInitString(nint dso, uint propId, string text)
    {
        Assert.Equal(HResults.S_OK, Qi(dso, OleDbIids.IDBProperties, out nint props));
        var p = new DbProp { PropertyId = propId, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromBstr(text) };
        try
        {
            var set = new DbPropSet { Properties = &p, PropertyCount = 1, PropertySetGuid = OleDbPropSetGuids.DbInit };
            Assert.Equal(HResults.S_OK, DbPropsSetProperties(props, 1, &set));
        }
        finally
        {
            OleDbTaskMem.ClearVariant(&p.Value);
            Release(props);
        }
    }

    private static void SetSingleInitInt(nint dso, uint propId, int value)
    {
        Assert.Equal(HResults.S_OK, Qi(dso, OleDbIids.IDBProperties, out nint props));
        var p = new DbProp { PropertyId = propId, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromI4(value) };
        try
        {
            var set = new DbPropSet { Properties = &p, PropertyCount = 1, PropertySetGuid = OleDbPropSetGuids.DbInit };
            Assert.Equal(HResults.S_OK, DbPropsSetProperties(props, 1, &set));
        }
        finally
        {
            Release(props);
        }
    }

    // =========================================================================
    // 3. OLE-PROP: Property Negotiation & QueryInterface Agreement (T-PLAT-52)
    // =========================================================================

    [Fact]
    public void OleProp_datasource_and_rowset_property_negotiation_and_qi_agreement()
    {
        // Records: evidence/r-oledb-odbc/prop-jet-options (9b2779ebed.a1),
        //          evidence/r-oledb-odbc/prop-command-set-execute (bb46830709.a1),
        //          evidence/r-oledb-odbc/prop-rowset-requests (2862dd72da.a1).
        string work = Directory.CreateTempSubdirectory("calcdb-oledb-prop-").FullName;
        try
        {
            string accdb = ExtractFixture(work, "v2.accdb", OleDbV2AccdbSha);
            string mdb = ExtractFixture(work, "v2.mdb", OleDbV2MdbSha);

            // DataSource property negotiation: optional unsupported + valid -> DB_S_ERRORSOCCURRED; required bad -> DB_E_ERRORSOCCURRED.
            Assert.Equal(HResults.S_OK, GetClassObject(OleDbDataSourceObject.OwnClsid, ComIids.IClassFactory, out nint cf));
            try
            {
                Assert.Equal(HResults.S_OK, CfCreateInstance(cf, 0, OleDbIids.IDBInitialize, out nint dso));
                Assert.Equal(HResults.S_OK, Qi(dso, OleDbIids.IDBProperties, out nint dProps));
                try
                {
                    // GetPropertyInfo returns descriptions in CoTaskMemAlloc buffer.
                    Assert.Equal(HResults.S_OK, DbPropsGetPropertyInfo(dProps, 0, null, out uint infoCount, out DbPropInfoSet* infoSets, out char* descBuf));
                    try
                    {
                        Assert.Equal(3u, infoCount);
                        Assert.True(descBuf is not null);
                        Assert.Equal("Data Source", Marshal.PtrToStringUni((nint)infoSets[0].PropertyInfos[0].Description));
                    }
                    finally
                    {
                        OleDbTaskMem.FreePropInfoSets(infoCount, infoSets, descBuf);
                    }

                    // Mix valid DataSource + optional unknown property -> DB_S_ERRORSOCCURRED (0x00040EDA)
                    var mixed = new DbProp[2];
                    mixed[0] = new DbProp { PropertyId = OleDbPropIds.InitDataSource, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromBstr(accdb) };
                    mixed[1] = new DbProp { PropertyId = 0xFFFF, Options = OleDbConstants.DBPROPOPTIONS_OPTIONAL, Value = OleDbVariantHelper.FromI4(1) };
                    try
                    {
                        fixed (DbProp* pm = mixed)
                        {
                            var set = new DbPropSet { Properties = pm, PropertyCount = 2, PropertySetGuid = OleDbPropSetGuids.DbInit };
                            Assert.Equal(OleDbHResults.DB_S_ERRORSOCCURRED, DbPropsSetProperties(dProps, 1, &set));
                        }
                        Assert.Equal(OleDbConstants.DBPROPSTATUS_OK, mixed[0].Status);
                        Assert.Equal(OleDbConstants.DBPROPSTATUS_NOTSUPPORTED, mixed[1].Status);
                    }
                    finally
                    {
                        fixed (NativeVariant* pv = &mixed[0].Value)
                        {
                            OleDbTaskMem.ClearVariant(pv);
                        }
                    }

                    // Mode 99 exceeds standard OLE DB DB_MODE_* bitmask (0x00..0x1F, oledb.h) -> DBPROPSTATUS_BADVALUE + DB_E_ERRORSOCCURRED.
                    var badMode = new DbProp { PropertyId = OleDbPropIds.InitMode, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromI4(99) };
                    var badSet = new DbPropSet { Properties = &badMode, PropertyCount = 1, PropertySetGuid = OleDbPropSetGuids.DbInit };
                    Assert.Equal(OleDbHResults.DB_E_ERRORSOCCURRED, DbPropsSetProperties(dProps, 1, &badSet));
                    Assert.Equal(OleDbConstants.DBPROPSTATUS_BADVALUE, badMode.Status);

                    // Request Engine Type = 5 on ACCDB -> after Initialize, reads back 6 (r-oledb-odbc/prop-jet-options)!
                    var reqEng = new DbProp { PropertyId = OleDbPropIds.JetEngineType, Options = OleDbConstants.DBPROPOPTIONS_OPTIONAL, Value = OleDbVariantHelper.FromI4(5) };
                    var jetSet = new DbPropSet { Properties = &reqEng, PropertyCount = 1, PropertySetGuid = OleDbPropSetGuids.JetOleDbInit };
                    Assert.Equal(HResults.S_OK, DbPropsSetProperties(dProps, 1, &jetSet));
                    Assert.Equal(HResults.S_OK, DbInitInitialize(dso));

                    // After Initialize: setting DBINIT is NOTSETTABLE; DATASOURCEINFO returns honest CalcDb identity and Engine Type == 6.
                    var lateMode = new DbProp { PropertyId = OleDbPropIds.InitMode, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromI4(1) };
                    var lateSet = new DbPropSet { Properties = &lateMode, PropertyCount = 1, PropertySetGuid = OleDbPropSetGuids.DbInit };
                    Assert.Equal(OleDbHResults.DB_E_ERRORSOCCURRED, DbPropsSetProperties(dProps, 1, &lateSet));
                    Assert.Equal(OleDbConstants.DBPROPSTATUS_NOTSETTABLE, lateMode.Status);

                    uint engId = OleDbPropIds.JetEngineType;
                    uint provId = OleDbPropIds.ProviderName;
                    var idSets = stackalloc DbPropIdSet[2];
                    idSets[0] = new DbPropIdSet { PropertyIds = &engId, PropertyIdCount = 1, PropertySetGuid = OleDbPropSetGuids.JetOleDbInit };
                    idSets[1] = new DbPropIdSet { PropertyIds = &provId, PropertyIdCount = 1, PropertySetGuid = OleDbPropSetGuids.DataSourceInfo };
                    Assert.Equal(HResults.S_OK, DbPropsGetProperties(dProps, 2, idSets, out uint outCount, out DbPropSet* outSets));
                    try
                    {
                        Assert.Equal(6, unchecked((int)outSets[0].Properties[0].Value.Int64));
                        Assert.Equal(OleDbDataSourceObject.OwnProgId, new string(Bstrs.Chars(outSets[1].Properties[0].Value.Pointer)));
                    }
                    finally
                    {
                        OleDbTaskMem.FreePropSets(outCount, outSets);
                    }
                }
                finally
                {
                    Release(dProps);
                    Release(dso);
                }

                // Verify MDB reports Jet Engine Type == 5.
                (nint mdbDso, nint mdbSess) = OpenInitializedSession(mdb);
                try
                {
                    Assert.Equal(HResults.S_OK, Qi(mdbDso, OleDbIids.IDBProperties, out nint mProps));
                    uint engId = OleDbPropIds.JetEngineType;
                    var idSet = new DbPropIdSet { PropertyIds = &engId, PropertyIdCount = 1, PropertySetGuid = OleDbPropSetGuids.JetOleDbInit };
                    Assert.Equal(HResults.S_OK, DbPropsGetProperties(mProps, 1, &idSet, out uint c, out DbPropSet* s));
                    try
                    {
                        Assert.Equal(5, unchecked((int)s[0].Properties[0].Value.Int64));
                    }
                    finally
                    {
                        OleDbTaskMem.FreePropSets(c, s);
                        Release(mProps);
                    }
                }
                finally
                {
                    Release(mdbSess);
                    Release(mdbDso);
                }
            }
            finally
            {
                Release(cf);
            }

            // Rowset property negotiation & QueryInterface agreement:
            (nint dso2, nint session) = OpenInitializedSession(accdb);
            try
            {
                fixed (char* pItems = "Items")
                fixed (char* pMissing = "NoSuchTable")
                {
                    DbId itemsId = DbId.FromName(pItems);
                    DbId missingId = DbId.FromName(pMissing);

                    // Missing table -> DB_E_NOTABLE (0x80040E37)
                    Assert.Equal(OleDbHResults.DB_E_NOTABLE, OpenRowset(session, 0, &missingId, null, OleDbIids.IRowset, 0, null, out nint noRs));
                    Assert.Equal(0, noRs);

                    // Index-only rowset -> DB_E_NOTSUPPORTED
                    Assert.Equal(OleDbHResults.DB_E_NOTSUPPORTED, OpenRowset(session, 0, &itemsId, &itemsId, OleDbIids.IRowset, 0, null, out _));

                    // Unsupported interface directly -> E_NOINTERFACE; requesting IRowsetChange on writable session succeeds with QI agreement.
                    Assert.Equal(HResults.E_NOINTERFACE, OpenRowset(session, 0, &itemsId, null, ComIids.IDispatch, 0, null, out _));
                    Assert.Equal(HResults.S_OK, OpenRowset(session, 0, &itemsId, null, OleDbIids.IRowsetChange, 0, null, out nint rsDirectChange));
                    Assert.NotEqual(0, rsDirectChange);
                    Release(rsDirectChange);

                    // Default rowset: IRowsetLocate/IRowsetChange/IRowsetUpdate are NOT exposed -> QI returns E_NOINTERFACE, in agreement with IRowsetInfo.
                    Assert.Equal(HResults.S_OK, OpenRowset(session, 0, &itemsId, null, OleDbIids.IRowset, 0, null, out nint rsDefault));
                    Assert.Equal(HResults.E_NOINTERFACE, Qi(rsDefault, OleDbIids.IRowsetLocate, out _));
                    Assert.Equal(HResults.E_NOINTERFACE, Qi(rsDefault, OleDbIids.IRowsetChange, out _));
                    Assert.Equal(HResults.E_NOINTERFACE, Qi(rsDefault, OleDbIids.IRowsetUpdate, out _));
                    Release(rsDefault);

                    // Conflicting REQUIRED properties: IRowsetLocate=true + Bookmarks=false -> DBPROPSTATUS_CONFLICTING, DB_E_ERRORSOCCURRED, no rowset.
                    var conflictProps = stackalloc DbProp[2];
                    conflictProps[0] = new DbProp { PropertyId = OleDbPropIds.IRowsetLocate, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromBool(true) };
                    conflictProps[1] = new DbProp { PropertyId = OleDbPropIds.Bookmarks, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromBool(false) };
                    var conflictSet = new DbPropSet { Properties = conflictProps, PropertyCount = 2, PropertySetGuid = OleDbPropSetGuids.Rowset };
                    Assert.Equal(OleDbHResults.DB_E_ERRORSOCCURRED, OpenRowset(session, 0, &itemsId, null, OleDbIids.IRowset, 1, &conflictSet, out nint rsConflict));
                    Assert.Equal(0, rsConflict);
                    Assert.Equal(OleDbConstants.DBPROPSTATUS_CONFLICTING, conflictProps[0].Status);
                    Assert.Equal(OleDbConstants.DBPROPSTATUS_CONFLICTING, conflictProps[1].Status);

                    // Required OtherInsert=true -> DBPROPSTATUS_NOTSUPPORTED, DB_E_ERRORSOCCURRED, no rowset.
                    var reqOther = new DbProp { PropertyId = OleDbPropIds.OtherInsert, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromBool(true) };
                    var reqOtherSet = new DbPropSet { Properties = &reqOther, PropertyCount = 1, PropertySetGuid = OleDbPropSetGuids.Rowset };
                    Assert.Equal(OleDbHResults.DB_E_ERRORSOCCURRED, OpenRowset(session, 0, &itemsId, null, OleDbIids.IRowset, 1, &reqOtherSet, out nint rsOther));
                    Assert.Equal(0, rsOther);
                    Assert.Equal(OleDbConstants.DBPROPSTATUS_NOTSUPPORTED, reqOther.Status);

                    // Optional OtherInsert=true + Required Bookmarks=true + Optional ImmobileRows -> DB_S_ERRORSOCCURRED, rowset created, IRowsetLocate QI succeeds!
                    var optProps = stackalloc DbProp[3];
                    optProps[0] = new DbProp { PropertyId = OleDbPropIds.Bookmarks, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromBool(true) };
                    optProps[1] = new DbProp { PropertyId = OleDbPropIds.OtherInsert, Options = OleDbConstants.DBPROPOPTIONS_OPTIONAL, Value = OleDbVariantHelper.FromBool(true) };
                    optProps[2] = new DbProp { PropertyId = OleDbPropIds.ImmobileRows, Options = OleDbConstants.DBPROPOPTIONS_OPTIONAL, Value = OleDbVariantHelper.FromBool(true) };
                    var optSet = new DbPropSet { Properties = optProps, PropertyCount = 3, PropertySetGuid = OleDbPropSetGuids.Rowset };
                    Assert.Equal(OleDbHResults.DB_S_ERRORSOCCURRED, OpenRowset(session, 0, &itemsId, null, OleDbIids.IRowset, 1, &optSet, out nint rsOpt));
                    Assert.NotEqual(0, rsOpt);
                    Assert.Equal(OleDbConstants.DBPROPSTATUS_OK, optProps[0].Status);
                    Assert.Equal(OleDbConstants.DBPROPSTATUS_NOTSUPPORTED, optProps[1].Status);
                    Assert.Equal(OleDbConstants.DBPROPSTATUS_NOTSETTABLE, optProps[2].Status);

                    // QI agreement: IRowsetLocate is S_OK, IRowsetChange is E_NOINTERFACE.
                    Assert.Equal(HResults.S_OK, Qi(rsOpt, OleDbIids.IRowsetLocate, out nint loc));
                    Assert.Equal(HResults.E_NOINTERFACE, Qi(rsOpt, OleDbIids.IRowsetChange, out _));
                    Release(loc);
                    Release(rsOpt);
                }
            }
            finally
            {
                Release(session);
                Release(dso2);
            }
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    // =========================================================================
    // 4. OLE-ACCESS: Accessor Validation, Deep Copy & Refcount (T-PLAT-53)
    // =========================================================================

    [Fact]
    public void OleAccess_validation_statuses_copied_declarations_and_refcounts()
    {
        string work = Directory.CreateTempSubdirectory("calcdb-oledb-acc-").FullName;
        try
        {
            string accdb = ExtractFixture(work, "v2.accdb", OleDbV2AccdbSha);
            (nint dso, nint session) = OpenInitializedSession(accdb);
            try
            {
                fixed (char* pItems = "Items")
                {
                    DbId itemsId = DbId.FromName(pItems);
                    Assert.Equal(HResults.S_OK, OpenRowset(session, 0, &itemsId, null, OleDbIids.IRowset, 0, null, out nint rs));
                    Assert.Equal(HResults.S_OK, Qi(rs, OleDbIids.IAccessor, out nint acc));
                    try
                    {
                        // Bad flags: 0 and DBACCESSOR_PARAMETERDATA -> DB_E_BADACCESSORFLAGS
                        Assert.Equal(OleDbHResults.DB_E_BADACCESSORFLAGS, AccessorCreate(acc, 0, 0, null, 0, out nuint badH, null));
                        Assert.Equal(OleDbConstants.DB_NULL_HACCESSOR, badH);
                        Assert.Equal(OleDbHResults.DB_E_BADACCESSORFLAGS, AccessorCreate(acc, OleDbConstants.DBACCESSOR_PARAMETERDATA, 0, null, 0, out _, null));

                        // Null accessor (cBindings == 0, ROWDATA) is legal.
                        Assert.Equal(HResults.S_OK, AccessorCreate(acc, OleDbConstants.DBACCESSOR_ROWDATA, 0, null, 0, out nuint nullAcc, null));
                        Assert.NotEqual(OleDbConstants.DB_NULL_HACCESSOR, nullAcc);
                        Assert.Equal(HResults.S_OK, AccessorRelease(acc, nullAcc, out uint zeroRef));
                        Assert.Equal(0u, zeroRef);

                        // Per-binding validation statuses across 6 distinct errors:
                        DbObject badStorageObj = new() { Flags = 0, Iid = ComIids.IDispatch };
                        var invalid = stackalloc DbBinding[6];
                        // [0] ordinal 0 without bookmarks -> BADORDINAL
                        invalid[0] = new DbBinding { Ordinal = 0, Part = OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_BYTES, MaxLen = 8 };
                        // [1] ordinal 999 -> BADORDINAL
                        invalid[1] = new DbBinding { Ordinal = 999, Part = OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_I4 };
                        // [2] eParamIO != NOTPARAM -> BADBINDINFO
                        invalid[2] = new DbBinding { Ordinal = 1, Part = OleDbConstants.DBPART_VALUE, ParamIO = OleDbConstants.DBPARAMIO_INPUT, Type = OleDbConstants.DBTYPE_I4 };
                        // [3] DBMEMOWNER_PROVIDEROWNED -> BADBINDINFO
                        invalid[3] = new DbBinding { Ordinal = 1, Part = OleDbConstants.DBPART_VALUE, MemOwner = OleDbConstants.DBMEMOWNER_PROVIDEROWNED, Type = OleDbConstants.DBTYPE_I4 };
                        // [4] overlapping status & length within same binding -> BADBINDINFO
                        invalid[4] = new DbBinding { Ordinal = 1, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_LENGTH, ObStatus = 4, ObLength = 6, Type = OleDbConstants.DBTYPE_I4 };
                        // [5] DBTYPE_IUNKNOWN + unsupported DBOBJECT(IDispatch) -> NOINTERFACE (ISequentialStream is now supported in wqqp)
                        invalid[5] = new DbBinding { Ordinal = 8, Part = OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_IUNKNOWN, Object = &badStorageObj };

                        var statuses = stackalloc uint[6];
                        Assert.Equal(OleDbHResults.DB_E_ERRORSOCCURRED, AccessorCreate(acc, OleDbConstants.DBACCESSOR_ROWDATA, 6, invalid, 0, out nuint failedAcc, statuses));
                        Assert.Equal(OleDbConstants.DB_NULL_HACCESSOR, failedAcc);
                        Assert.Equal(OleDbConstants.DBBINDSTATUS_BADORDINAL, statuses[0]);
                        Assert.Equal(OleDbConstants.DBBINDSTATUS_BADORDINAL, statuses[1]);
                        Assert.Equal(OleDbConstants.DBBINDSTATUS_BADBINDINFO, statuses[2]);
                        Assert.Equal(OleDbConstants.DBBINDSTATUS_BADBINDINFO, statuses[3]);
                        Assert.Equal(OleDbConstants.DBBINDSTATUS_BADBINDINFO, statuses[4]);
                        Assert.Equal(OleDbConstants.DBBINDSTATUS_NOINTERFACE, statuses[5]);

                        // Copied temporary declarations + AddRefAccessor/ReleaseAccessor + GetBindings:
                        var temp = stackalloc DbBinding[1];
                        temp[0] = new DbBinding
                        {
                            Ordinal = 1,
                            ObStatus = 0,
                            ObLength = 8,
                            ObValue = 16,
                            Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_LENGTH | OleDbConstants.DBPART_VALUE,
                            Type = OleDbConstants.DBTYPE_I4,
                        };
                        Assert.Equal(HResults.S_OK, AccessorCreate(acc, OleDbConstants.DBACCESSOR_ROWDATA, 1, temp, 0, out nuint hAcc, null));
                        // Mutate/zero caller's temporary binding immediately after CreateAccessor!
                        temp[0] = default;

                        Assert.Equal(HResults.S_OK, AccessorGetBindings(acc, hAcc, out uint outFlags, out ulong outCount, out DbBinding* outBindings));
                        try
                        {
                            Assert.Equal(OleDbConstants.DBACCESSOR_ROWDATA, outFlags);
                            Assert.Equal(1UL, outCount);
                            Assert.Equal(1UL, outBindings[0].Ordinal);
                            Assert.Equal(16UL, outBindings[0].ObValue);
                            Assert.Equal(OleDbConstants.DBTYPE_I4, outBindings[0].Type);
                        }
                        finally
                        {
                            OleDbTaskMem.CoTaskMemFree(outBindings);
                        }

                        // Refcounting: 1 -> 2 -> 1 -> 0, then DB_E_BADACCESSORHANDLE.
                        Assert.Equal(HResults.S_OK, AccessorAddRef(acc, hAcc, out uint rc2));
                        Assert.Equal(2u, rc2);
                        Assert.Equal(HResults.S_OK, AccessorRelease(acc, hAcc, out uint rc1));
                        Assert.Equal(1u, rc1);
                        Assert.Equal(HResults.S_OK, AccessorRelease(acc, hAcc, out uint rc0));
                        Assert.Equal(0u, rc0);
                        Assert.Equal(OleDbHResults.DB_E_BADACCESSORHANDLE, AccessorRelease(acc, hAcc, out _));
                        Assert.Equal(OleDbHResults.DB_E_BADACCESSORHANDLE, AccessorGetBindings(acc, hAcc, out _, out _, out _));
                    }
                    finally
                    {
                        Release(acc);
                        Release(rs);
                    }
                }
            }
            finally
            {
                Release(session);
                Release(dso);
            }
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    // =========================================================================
    // 5. OLE-BUFFER: Figure F-177 48-Byte Guarded Buffer, Truncation, Nulls,
    //    Errors & Full 15-Type Parity Against CalcDb.Isam (.accdb + .mdb)
    // =========================================================================

    [Fact]
    public void OleBuffer_figure_f177_48byte_guarded_buffer_truncation_unaligned_and_errors()
    {
        // II-14 §28 Figure F-177 & A-02 R-OLEDB-1 OLE-BUFFER on real frozen fixture r-oledb-odbc-v2-accdb.accdb:
        // Items row 4 has ID = 4, L = 2147483647, Txt = "AΩ" (41 00 A9 03).
        // Items row 2 has Null for L, Txt, etc.
        string work = Directory.CreateTempSubdirectory("calcdb-oledb-buf-").FullName;
        try
        {
            string accdb = ExtractFixture(work, "v2.accdb", OleDbV2AccdbSha);
            (nint dso, nint session) = OpenInitializedSession(accdb);
            try
            {
                fixed (char* pItems = "Items")
                {
                    DbId itemsId = DbId.FromName(pItems);
                    var holdProp = new DbProp { PropertyId = OleDbPropIds.CanHoldRows, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromBool(true) };
                    var propSet = new DbPropSet { Properties = &holdProp, PropertyCount = 1, PropertySetGuid = OleDbPropSetGuids.Rowset };
                    Assert.Equal(HResults.S_OK, OpenRowset(session, 0, &itemsId, null, OleDbIids.IRowset, 1, &propSet, out nint rs));
                    Assert.Equal(HResults.S_OK, Qi(rs, OleDbIids.IAccessor, out nint acc));
                    Assert.Equal(HResults.S_OK, Qi(rs, OleDbIids.IColumnsInfo, out nint colInfo));
                    try
                    {
                        // Resolve ordinals of ID, L, Txt via IColumnsInfo::MapColumnIDs.
                        ulong ordId, ordL, ordTxt;
                        fixed (char* sId = "ID")
                        fixed (char* sL = "L")
                        fixed (char* sTxt = "Txt")
                        {
                            var ids = stackalloc DbId[3];
                            ids[0] = DbId.FromName(sId);
                            ids[1] = DbId.FromName(sL);
                            ids[2] = DbId.FromName(sTxt);
                            var ords = stackalloc ulong[3];
                            Assert.Equal(HResults.S_OK, ColumnsInfoMapColumnIds(colInfo, 3, ids, ords));
                            ordId = ords[0];
                            ordL = ords[1];
                            ordTxt = ords[2];
                        }

                        // Fetch all 5 rows of Items.
                        nuint* hRows = null;
                        Assert.Equal(OleDbHResults.DB_S_ENDOFROWSET, RowsetGetNextRows(rs, 0, 0, 10, out ulong got, ref hRows));
                        Assert.Equal(5UL, got);
                        try
                        {
                            // --- (A) Figure F-177 48-byte buffer: (0,8,16) I4 and (24,32,40) WSTR cbMaxLen=6 on row 4 ("AΩ") ---
                            // Pass intentionally tiny cbRowSize=4 to prove cbRowSize is NOT invented as a GetData bound (T-PLAT-53)!
                            var f177 = stackalloc DbBinding[2];
                            f177[0] = new DbBinding
                            {
                                Ordinal = ordId,
                                ObStatus = 0,
                                ObLength = 8,
                                ObValue = 16,
                                Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_LENGTH | OleDbConstants.DBPART_VALUE,
                                Type = OleDbConstants.DBTYPE_I4,
                                MaxLen = 1, // misleading tiny capacity on fixed I4 must still write full 4-byte int (II-14 §28)!
                            };
                            f177[1] = new DbBinding
                            {
                                Ordinal = ordTxt,
                                ObStatus = 24,
                                ObLength = 32,
                                ObValue = 40,
                                Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_LENGTH | OleDbConstants.DBPART_VALUE,
                                Type = OleDbConstants.DBTYPE_WSTR,
                                MaxLen = 6,
                            };
                            Assert.Equal(HResults.S_OK, AccessorCreate(acc, OleDbConstants.DBACCESSOR_ROWDATA, 2, f177, cbRowSize: 4, out nuint hF177, null));

                            const byte Canary = 0xCC;
                            byte[] guarded = new byte[16 + 48 + 16];
                            Array.Fill(guarded, Canary);
                            fixed (byte* raw = guarded)
                            {
                                byte* rowBuf = raw + 16;
                                Assert.Equal(HResults.S_OK, RowsetGetData(rs, hRows[3], hF177, rowBuf));

                                // Leading & trailing canaries completely untouched.
                                for (int i = 0; i < 16; i++) Assert.Equal(Canary, raw[i]);
                                for (int i = 64; i < 80; i++) Assert.Equal(Canary, raw[i]);

                                // Padding gaps (4..7, 20..23, 28..31, 46..47) completely untouched!
                                for (int i = 4; i < 8; i++) Assert.Equal(Canary, rowBuf[i]);
                                for (int i = 20; i < 24; i++) Assert.Equal(Canary, rowBuf[i]);
                                for (int i = 28; i < 32; i++) Assert.Equal(Canary, rowBuf[i]);
                                for (int i = 46; i < 48; i++) Assert.Equal(Canary, rowBuf[i]);

                                // Ordinal 1 (ID = 4)
                                Assert.Equal(OleDbConstants.DBSTATUS_S_OK, Unsafe.ReadUnaligned<uint>(rowBuf + 0));
                                Assert.Equal(4UL, Unsafe.ReadUnaligned<ulong>(rowBuf + 8));
                                Assert.Equal(4, Unsafe.ReadUnaligned<int>(rowBuf + 16));

                                // Ordinal 2 (Txt = "AΩ": 41 00 A9 03 00 00, obLength = 4 payload bytes without NUL)
                                Assert.Equal(OleDbConstants.DBSTATUS_S_OK, Unsafe.ReadUnaligned<uint>(rowBuf + 24));
                                Assert.Equal(4UL, Unsafe.ReadUnaligned<ulong>(rowBuf + 32));
                                Assert.Equal(new byte[] { 0x41, 0x00, 0xA9, 0x03, 0x00, 0x00 }, new ReadOnlySpan<byte>(rowBuf + 40, 6).ToArray());

                                // --- (B) Null row (row 2): DBSTATUS_S_ISNULL written, value and length canaries UNTOUCHED! ---
                                Array.Fill(guarded, Canary);
                                Assert.Equal(HResults.S_OK, RowsetGetData(rs, hRows[1], hF177, rowBuf));
                                Assert.Equal(OleDbConstants.DBSTATUS_S_OK, Unsafe.ReadUnaligned<uint>(rowBuf + 0));
                                Assert.Equal(2, Unsafe.ReadUnaligned<int>(rowBuf + 16));
                                Assert.Equal(OleDbConstants.DBSTATUS_S_ISNULL, Unsafe.ReadUnaligned<uint>(rowBuf + 24));
                                // Length & Value slices of Null binding remain untouched 0xCC canaries!
                                for (int i = 32; i < 48; i++) Assert.Equal(Canary, rowBuf[i]);
                            }
                            Assert.Equal(HResults.S_OK, AccessorRelease(acc, hF177, out _));

                            // --- (C) Truncation variant (cbMaxLen = 4 for "AΩ"): 41 00 00 00, obLength=4, DBSTATUS_S_TRUNCATED, guard byte 44 untouched! ---
                            f177[1].MaxLen = 4;
                            Assert.Equal(HResults.S_OK, AccessorCreate(acc, OleDbConstants.DBACCESSOR_ROWDATA, 2, f177, 0, out nuint hTrunc4, null));
                            Array.Fill(guarded, Canary);
                            fixed (byte* raw = guarded)
                            {
                                byte* rowBuf = raw + 16;
                                Assert.Equal(HResults.S_OK, RowsetGetData(rs, hRows[3], hTrunc4, rowBuf));
                                Assert.Equal(OleDbConstants.DBSTATUS_S_TRUNCATED, Unsafe.ReadUnaligned<uint>(rowBuf + 24));
                                Assert.Equal(4UL, Unsafe.ReadUnaligned<ulong>(rowBuf + 32));
                                Assert.Equal(new byte[] { 0x41, 0x00, 0x00, 0x00 }, new ReadOnlySpan<byte>(rowBuf + 40, 4).ToArray());
                                Assert.Equal(Canary, rowBuf[44]);
                                Assert.Equal(Canary, rowBuf[45]);
                            }
                            Assert.Equal(HResults.S_OK, AccessorRelease(acc, hTrunc4, out _));

                            // --- (D) Unaligned offsets + status-only / length-only parts ---
                            var unaligned = stackalloc DbBinding[3];
                            unaligned[0] = new DbBinding { Ordinal = ordId, ObStatus = 1, ObLength = 5, ObValue = 13, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_LENGTH | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_I4 };
                            unaligned[1] = new DbBinding { Ordinal = ordTxt, ObStatus = 19, Part = OleDbConstants.DBPART_STATUS, Type = OleDbConstants.DBTYPE_WSTR, MaxLen = 16 };
                            unaligned[2] = new DbBinding { Ordinal = ordTxt, ObLength = 25, Part = OleDbConstants.DBPART_LENGTH, Type = OleDbConstants.DBTYPE_WSTR, MaxLen = 16 };
                            Assert.Equal(HResults.S_OK, AccessorCreate(acc, OleDbConstants.DBACCESSOR_ROWDATA, 3, unaligned, 0, out nuint hUnal, null));
                            Array.Fill(guarded, Canary);
                            fixed (byte* raw = guarded)
                            {
                                byte* rowBuf = raw + 16;
                                Assert.Equal(HResults.S_OK, RowsetGetData(rs, hRows[3], hUnal, rowBuf));
                                Assert.Equal(Canary, rowBuf[0]);
                                Assert.Equal(OleDbConstants.DBSTATUS_S_OK, Unsafe.ReadUnaligned<uint>(rowBuf + 1));
                                Assert.Equal(4UL, Unsafe.ReadUnaligned<ulong>(rowBuf + 5));
                                Assert.Equal(4, Unsafe.ReadUnaligned<int>(rowBuf + 13));
                                Assert.Equal(Canary, rowBuf[17]);
                                Assert.Equal(Canary, rowBuf[18]);
                                Assert.Equal(OleDbConstants.DBSTATUS_S_OK, Unsafe.ReadUnaligned<uint>(rowBuf + 19));
                                Assert.Equal(Canary, rowBuf[23]);
                                Assert.Equal(Canary, rowBuf[24]);
                                Assert.Equal(4UL, Unsafe.ReadUnaligned<ulong>(rowBuf + 25));
                                Assert.Equal(Canary, rowBuf[33]);
                            }
                            Assert.Equal(HResults.S_OK, AccessorRelease(acc, hUnal, out _));

                            // --- (E) Runtime conversion errors: overflow (L=2147483647 -> I2) + cantconvert ("alpha" -> I4) + mixed S_OK -> DB_S_ERRORSOCCURRED ---
                            var errBindings = stackalloc DbBinding[3];
                            errBindings[0] = new DbBinding { Ordinal = ordId, ObStatus = 0, ObValue = 4, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_I4 };
                            errBindings[1] = new DbBinding { Ordinal = ordL, ObStatus = 8, ObValue = 12, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_I2 };
                            errBindings[2] = new DbBinding { Ordinal = ordTxt, ObStatus = 16, ObValue = 20, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_I4 };
                            Assert.Equal(HResults.S_OK, AccessorCreate(acc, OleDbConstants.DBACCESSOR_ROWDATA, 3, errBindings, 0, out nuint hErr, null));
                            Array.Fill(guarded, Canary);
                            fixed (byte* raw = guarded)
                            {
                                byte* rowBuf = raw + 16;
                                // Row 4: ID=4 (OK), L=2147483647 -> I2 (DATAOVERFLOW), Txt="AΩ" -> I4 (CANTCONVERTVALUE) => DB_S_ERRORSOCCURRED
                                Assert.Equal(OleDbHResults.DB_S_ERRORSOCCURRED, RowsetGetData(rs, hRows[3], hErr, rowBuf));
                                Assert.Equal(OleDbConstants.DBSTATUS_S_OK, Unsafe.ReadUnaligned<uint>(rowBuf + 0));
                                Assert.Equal(4, Unsafe.ReadUnaligned<int>(rowBuf + 4));
                                Assert.Equal(OleDbConstants.DBSTATUS_E_DATAOVERFLOW, Unsafe.ReadUnaligned<uint>(rowBuf + 8));
                                Assert.Equal(Canary, rowBuf[12]); // untouched on error
                                Assert.Equal(OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE, Unsafe.ReadUnaligned<uint>(rowBuf + 16));
                                Assert.Equal(Canary, rowBuf[20]); // untouched on error
                            }
                            Assert.Equal(HResults.S_OK, AccessorRelease(acc, hErr, out _));

                            // All-failed single binding (missing status on Null row 2) -> DB_E_ERRORSOCCURRED
                            var noStatNull = new DbBinding { Ordinal = ordTxt, ObValue = 0, Part = OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_WSTR, MaxLen = 16 };
                            Assert.Equal(HResults.S_OK, AccessorCreate(acc, OleDbConstants.DBACCESSOR_ROWDATA, 1, &noStatNull, 0, out nuint hNoStat, null));
                            Array.Fill(guarded, Canary);
                            fixed (byte* raw = guarded)
                            {
                                Assert.Equal(OleDbHResults.DB_E_ERRORSOCCURRED, RowsetGetData(rs, hRows[1], hNoStat, raw + 16));
                                Assert.Equal(Canary, raw[16]);
                            }
                            Assert.Equal(HResults.S_OK, AccessorRelease(acc, hNoStat, out _));
                        }
                        finally
                        {
                            Assert.Equal(HResults.S_OK, RowsetReleaseRows(rs, got, hRows, null, null, null));
                            OleDbTaskMem.CoTaskMemFree(hRows);
                        }
                    }
                    finally
                    {
                        Release(colInfo);
                        Release(acc);
                        Release(rs);
                    }
                }
            }
            finally
            {
                Release(session);
                Release(dso);
            }
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [Theory]
    [InlineData("v2.accdb", OleDbV2AccdbSha)]
    [InlineData("v2.mdb", OleDbV2MdbSha)]
    public void OleBuffer_all_access_column_types_match_isam_ground_truth_on_accdb_and_mdb(string fileName, string sha256)
    {
        // Verifies Boolean, Byte, Int16, Int32, Single, Double, Currency, DateTime (+DBTIMESTAMP), Decimal (DB_NUMERIC & DECIMAL),
        // Text, Memo, Binary, Ole (LongBinary), Guid across all 5 rows of Items against native CalcDb.Isam ground truth!
        string work = Directory.CreateTempSubdirectory("calcdb-oledb-types-").FullName;
        try
        {
            string dbPath = ExtractFixture(work, fileName, sha256);

            // 1. Collect ground-truth rows directly via CalcDb.Storage + CalcDb.Catalog + CalcDb.Isam.
            List<NativeValue[]> groundTruth = ReadAllRowsViaIsam(dbPath, "Items", out TableDefinition isamTable);
            Assert.Equal(5, groundTruth.Count);

            // 2. Read the same table through CalcDb's OLE DB provider vtables and compare EVERY column of EVERY row!
            (nint dso, nint session) = OpenInitializedSession(dbPath);
            try
            {
                fixed (char* pItems = "Items")
                {
                    DbId itemsId = DbId.FromName(pItems);
                    Assert.Equal(HResults.S_OK, OpenRowset(session, 0, &itemsId, null, OleDbIids.IRowset, 0, null, out nint rs));
                    Assert.Equal(HResults.S_OK, Qi(rs, OleDbIids.IAccessor, out nint acc));
                    Assert.Equal(HResults.S_OK, Qi(rs, OleDbIids.IColumnsInfo, out nint colInfo));
                    try
                    {
                        Assert.Equal(HResults.S_OK, ColumnsInfoGetColumnInfo(colInfo, out ulong colCount, out DbColumnInfo* cols, out char* strBuf));
                        try
                        {
                            Assert.Equal((ulong)isamTable.Columns.Count, colCount);

                            // Build one accessor binding every column at its native DBTYPE with 32KB value slot per column (fits 12000-char Memo & 4KB OLE).
                            const int SlotStride = 32768;
                            var bindings = new DbBinding[colCount];
                            for (int i = 0; i < (int)colCount; i++)
                            {
                                ulong baseOff = (ulong)(i * SlotStride);
                                bindings[i] = new DbBinding
                                {
                                    Ordinal = cols[i].Ordinal,
                                    ObStatus = baseOff,
                                    ObLength = baseOff + 8,
                                    ObValue = baseOff + 16,
                                    Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_LENGTH | OleDbConstants.DBPART_VALUE,
                                    Type = cols[i].Type,
                                    MaxLen = SlotStride - 32,
                                    Precision = cols[i].Precision,
                                    Scale = cols[i].Scale,
                                };
                            }

                            nuint hAcc;
                            fixed (DbBinding* pBindings = bindings)
                            {
                                Assert.Equal(HResults.S_OK, AccessorCreate(acc, OleDbConstants.DBACCESSOR_ROWDATA, colCount, pBindings, 0, out hAcc, null));
                            }

                            try
                            {
                                byte[] buffer = new byte[(int)colCount * SlotStride];
                                int rowIndex = 0;
                                while (true)
                                {
                                    nuint* hRows = null;
                                    int fetchHr = RowsetGetNextRows(rs, 0, 0, 1, out ulong got, ref hRows);
                                    if (got == 0)
                                    {
                                        Assert.Equal(OleDbHResults.DB_S_ENDOFROWSET, fetchHr);
                                        break;
                                    }
                                    try
                                    {
                                        fixed (byte* pBuf = buffer)
                                        {
                                            Assert.Equal(HResults.S_OK, RowsetGetData(rs, hRows[0], hAcc, pBuf));
                                            NativeValue[] expectedRow = groundTruth[rowIndex];
                                            for (int c = 0; c < (int)colCount; c++)
                                            {
                                                byte* slot = pBuf + (c * SlotStride);
                                                uint st = Unsafe.ReadUnaligned<uint>(slot + 0);
                                                ulong len = Unsafe.ReadUnaligned<ulong>(slot + 8);
                                                byte* valPtr = slot + 16;
                                                VerifyBoundValueMatchesIsam(expectedRow[c], cols[c].Type, st, len, valPtr);
                                            }
                                        }
                                        rowIndex++;
                                    }
                                    finally
                                    {
                                        Assert.Equal(HResults.S_OK, RowsetReleaseRows(rs, got, hRows, null, null, null));
                                        OleDbTaskMem.CoTaskMemFree(hRows);
                                    }
                                }
                                Assert.Equal(groundTruth.Count, rowIndex);
                            }
                            finally
                            {
                                Assert.Equal(HResults.S_OK, AccessorRelease(acc, hAcc, out _));
                            }
                        }
                        finally
                        {
                            OleDbTaskMem.CoTaskMemFree(cols);
                            OleDbTaskMem.CoTaskMemFree(strBuf);
                        }
                    }
                    finally
                    {
                        Release(colInfo);
                        Release(acc);
                        Release(rs);
                    }
                }
            }
            finally
            {
                Release(session);
                Release(dso);
            }
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [Fact]
    public void OleBuffer_bigint_column_matches_isam_ground_truth()
    {
        string work = Directory.CreateTempSubdirectory("calcdb-oledb-bigint-").FullName;
        try
        {
            string dbPath = ExtractFixture(work, "bigint.accdb", BigIntAccdbSha);
            List<NativeValue[]> groundTruth = ReadAllRowsViaIsam(dbPath, "T", out TableDefinition table);
            Assert.NotEmpty(groundTruth);

            (nint dso, nint session) = OpenInitializedSession(dbPath);
            try
            {
                fixed (char* pT = "T")
                {
                    DbId tId = DbId.FromName(pT);
                    Assert.Equal(HResults.S_OK, OpenRowset(session, 0, &tId, null, OleDbIids.IRowset, 0, null, out nint rs));
                    Assert.Equal(HResults.S_OK, Qi(rs, OleDbIids.IAccessor, out nint acc));
                    Assert.Equal(HResults.S_OK, Qi(rs, OleDbIids.IColumnsInfo, out nint colInfo));
                    try
                    {
                        Assert.Equal(HResults.S_OK, ColumnsInfoGetColumnInfo(colInfo, out ulong colCount, out DbColumnInfo* cols, out char* strBuf));
                        try
                        {
                            int bigIdx = -1;
                            for (int i = 0; i < (int)colCount; i++)
                            {
                                if (cols[i].Type == OleDbConstants.DBTYPE_I8)
                                {
                                    bigIdx = i;
                                    break;
                                }
                            }
                            Assert.True(bigIdx >= 0, "Expected DBTYPE_I8 column in r-fmt-1-accdb-bigint.accdb");

                            var binding = new DbBinding
                            {
                                Ordinal = cols[bigIdx].Ordinal,
                                ObStatus = 0,
                                ObLength = 8,
                                ObValue = 16,
                                Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_LENGTH | OleDbConstants.DBPART_VALUE,
                                Type = OleDbConstants.DBTYPE_I8,
                            };
                            Assert.Equal(HResults.S_OK, AccessorCreate(acc, OleDbConstants.DBACCESSOR_ROWDATA, 1, &binding, 0, out nuint hAcc, null));
                            try
                            {
                                byte* rowBuf = stackalloc byte[32];
                                for (int r = 0; r < groundTruth.Count; r++)
                                {
                                    nuint* hRows = null;
                                    Assert.Equal(HResults.S_OK, RowsetGetNextRows(rs, 0, 0, 1, out ulong got, ref hRows));
                                    Assert.Equal(1UL, got);
                                    try
                                    {
                                        Assert.Equal(HResults.S_OK, RowsetGetData(rs, hRows[0], hAcc, rowBuf));
                                        VerifyBoundValueMatchesIsam(groundTruth[r][bigIdx], OleDbConstants.DBTYPE_I8, Unsafe.ReadUnaligned<uint>(rowBuf), Unsafe.ReadUnaligned<ulong>(rowBuf + 8), rowBuf + 16);
                                    }
                                    finally
                                    {
                                        RowsetReleaseRows(rs, got, hRows, null, null, null);
                                        OleDbTaskMem.CoTaskMemFree(hRows);
                                    }
                                }
                            }
                            finally
                            {
                                AccessorRelease(acc, hAcc, out _);
                            }
                        }
                        finally
                        {
                            OleDbTaskMem.CoTaskMemFree(cols);
                            OleDbTaskMem.CoTaskMemFree(strBuf);
                        }
                    }
                    finally
                    {
                        Release(colInfo);
                        Release(acc);
                        Release(rs);
                    }
                }
            }
            finally
            {
                Release(session);
                Release(dso);
            }
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    // =========================================================================
    // 6. OLE-FETCH & OLE-ROWLIFE: Batches, Offsets, Refcounts, Bookmarks (T-PLAT-55)
    // =========================================================================

    [Fact]
    public void OleFetch_and_OleRowlife_batches_offsets_limits_refcounting_and_bookmarks()
    {
        // Uses frozen fixture r-oledb-odbc-v2-accdb.accdb table Seq (32 rows) and verifies:
        // - CANHOLDROWS=false -> DB_E_ROWSNOTRELEASED on GetNextRows & RestartPosition while row held
        // - CANHOLDROWS=true + MAXOPENROWS=3 -> DB_S_ROWLIMITEXCEEDED
        // - CANSCROLLBACKWARDS / CANFETCHBACKWARDS enforcement & backward fetch
        // - AddRefRows / ReleaseRows / duplicate release -> DBROWSTATUS_E_INVALID / stale GetData -> DB_E_BADROWHANDLE
        // - IRowsetLocate (Compare, GetRowsAt, GetRowsByBookmark, Hash) + STRONGIDENTITY same HROW
        // - IRowsetInfo (GetSpecification, GetReferencedRowset)
        // - Zero COM object leaks on final Release
        string work = Directory.CreateTempSubdirectory("calcdb-oledb-fetch-").FullName;
        try
        {
            string accdb = ExtractFixture(work, "v2.accdb", OleDbV2AccdbSha);

            (nint dso, nint session) = OpenInitializedSession(accdb);
            try
            {
                fixed (char* pSeq = "Seq")
                {
                    DbId seqId = DbId.FromName(pSeq);

                    // --- (A) Default rowset (CANHOLDROWS=false, CANSCROLLBACKWARDS=false, CANFETCHBACKWARDS=false) ---
                    Assert.Equal(HResults.S_OK, OpenRowset(session, 0, &seqId, null, OleDbIids.IRowset, 0, null, out nint rsFwd));
                    try
                    {
                        // Backward scroll/fetch refused with exact OLE DB HRESULTs.
                        nuint* hTmp = null;
                        Assert.Equal(OleDbHResults.DB_E_CANTSCROLLBACKWARDS, RowsetGetNextRows(rsFwd, 0, -1, 1, out _, ref hTmp));
                        Assert.Equal(OleDbHResults.DB_E_CANTFETCHBACKWARDS, RowsetGetNextRows(rsFwd, 0, 0, -1, out _, ref hTmp));

                        // cRows == 0 -> S_OK, 0 obtained.
                        Assert.Equal(HResults.S_OK, RowsetGetNextRows(rsFwd, 0, 0, 0, out ulong got0, ref hTmp));
                        Assert.Equal(0UL, got0);

                        // Fetch 1 row -> holds row 1 -> second GetNextRows & RestartPosition fail DB_E_ROWSNOTRELEASED (0x80040E25).
                        nuint* hOne = null;
                        Assert.Equal(HResults.S_OK, RowsetGetNextRows(rsFwd, 0, 0, 1, out ulong got1, ref hOne));
                        Assert.Equal(1UL, got1);
                        Assert.Equal(OleDbHResults.DB_E_ROWSNOTRELEASED, RowsetGetNextRows(rsFwd, 0, 0, 1, out _, ref hTmp));
                        Assert.Equal(OleDbHResults.DB_E_ROWSNOTRELEASED, RowsetRestartPosition(rsFwd, 0));

                        // AddRefRows (1 -> 2), ReleaseRows (2 -> 1 -> 0), duplicate release -> DBROWSTATUS_E_INVALID!
                        uint refOut = 0, stOut = 0;
                        Assert.Equal(HResults.S_OK, RowsetAddRefRows(rsFwd, 1, hOne, &refOut, &stOut));
                        Assert.Equal(2u, refOut);
                        Assert.Equal(OleDbConstants.DBROWSTATUS_S_OK, stOut);

                        Assert.Equal(HResults.S_OK, RowsetReleaseRows(rsFwd, 1, hOne, null, &refOut, &stOut));
                        Assert.Equal(1u, refOut);
                        Assert.Equal(OleDbConstants.DBROWSTATUS_S_OK, stOut);

                        Assert.Equal(HResults.S_OK, RowsetReleaseRows(rsFwd, 1, hOne, null, &refOut, &stOut));
                        Assert.Equal(0u, refOut);
                        Assert.Equal(OleDbConstants.DBROWSTATUS_S_OK, stOut);

                        // Duplicate release of now-released handle -> DB_E_ERRORSOCCURRED + DBROWSTATUS_E_INVALID (12).
                        Assert.Equal(OleDbHResults.DB_E_ERRORSOCCURRED, RowsetReleaseRows(rsFwd, 1, hOne, null, &refOut, &stOut));
                        Assert.Equal(0u, refOut);
                        Assert.Equal(OleDbConstants.DBROWSTATUS_E_INVALID, stOut);

                        // Released handle rejected by GetData with DB_E_BADROWHANDLE.
                        Assert.Equal(OleDbHResults.DB_E_BADROWHANDLE, RowsetGetData(rsFwd, hOne[0], 1, null));
                        OleDbTaskMem.CoTaskMemFree(hOne);

                        // Now 0 held rows -> RestartPosition succeeds and skip offset + partial end-of-rowset fetch works.
                        Assert.Equal(HResults.S_OK, RowsetRestartPosition(rsFwd, 0));
                        nuint* hTail = null;
                        Assert.Equal(OleDbHResults.DB_S_ENDOFROWSET, RowsetGetNextRows(rsFwd, 0, 30, 10, out ulong gotTail, ref hTail));
                        Assert.Equal(2UL, gotTail); // 32 rows total, skipped 30 -> 2 remaining
                        Assert.Equal(HResults.S_OK, RowsetReleaseRows(rsFwd, gotTail, hTail, null, null, null));
                        OleDbTaskMem.CoTaskMemFree(hTail);
                    }
                    finally
                    {
                        Release(rsFwd);
                    }

                    // --- (B) Rich rowset: CANHOLDROWS=true, CANFETCHBACKWARDS=true, BOOKMARKS=true, MAXOPENROWS=3 ---
                    var richProps = stackalloc DbProp[4];
                    richProps[0] = new DbProp { PropertyId = OleDbPropIds.CanHoldRows, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromBool(true) };
                    richProps[1] = new DbProp { PropertyId = OleDbPropIds.CanFetchBackwards, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromBool(true) };
                    richProps[2] = new DbProp { PropertyId = OleDbPropIds.Bookmarks, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromBool(true) };
                    richProps[3] = new DbProp { PropertyId = OleDbPropIds.MaxOpenRows, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromI4(3) };
                    var richSet = new DbPropSet { Properties = richProps, PropertyCount = 4, PropertySetGuid = OleDbPropSetGuids.Rowset };

                    Assert.Equal(HResults.S_OK, OpenRowset(session, 0, &seqId, null, OleDbIids.IRowsetLocate, 1, &richSet, out nint locate));
                    Assert.Equal(HResults.S_OK, Qi(locate, OleDbIids.IAccessor, out nint acc));
                    Assert.Equal(HResults.S_OK, Qi(locate, OleDbIids.IRowsetInfo, out nint rsInfo));
                    try
                    {
                        // IRowsetInfo: GetSpecification returns owning Session; GetReferencedRowset returns DB_E_NOTAREFERENCECOLUMN / DB_E_BADORDINAL.
                        Assert.Equal(HResults.S_OK, RowsetInfoGetSpecification(rsInfo, OleDbIids.IOpenRowset, out nint specSess));
                        Assert.Equal(IdentityOf(session), IdentityOf(specSess));
                        Release(specSess);
                        Assert.Equal(OleDbHResults.DB_E_NOTAREFERENCECOLUMN, RowsetInfoGetReferencedRowset(rsInfo, 1, OleDbIids.IRowset, out _));
                        Assert.Equal(OleDbHResults.DB_E_BADORDINAL, RowsetInfoGetReferencedRowset(rsInfo, 999, OleDbIids.IRowset, out _));

                        // Bind bookmark (ordinal 0) + ID (ordinal 1).
                        var b = stackalloc DbBinding[2];
                        b[0] = new DbBinding { Ordinal = 0, ObStatus = 0, ObLength = 8, ObValue = 16, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_LENGTH | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_BYTES, MaxLen = 8 };
                        b[1] = new DbBinding { Ordinal = 1, ObStatus = 24, ObLength = 32, ObValue = 40, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_LENGTH | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_I4 };
                        Assert.Equal(HResults.S_OK, AccessorCreate(acc, OleDbConstants.DBACCESSOR_ROWDATA, 2, b, 0, out nuint hAcc, null));
                        try
                        {
                            // Request 5 rows with MAXOPENROWS=3 -> returns 3 rows + DB_S_ROWLIMITEXCEEDED (0x00040EC0)!
                            nuint* hBatch = null;
                            Assert.Equal(OleDbHResults.DB_S_ROWLIMITEXCEEDED, RowsetGetNextRows(locate, 0, 0, 5, out ulong got3, ref hBatch));
                            Assert.Equal(3UL, got3);

                            byte* rowBuf = stackalloc byte[48];
                            byte[] bm1 = new byte[8];
                            byte[] bm3 = new byte[8];
                            Assert.Equal(HResults.S_OK, RowsetGetData(locate, hBatch[0], hAcc, rowBuf));
                            Assert.Equal(1, Unsafe.ReadUnaligned<int>(rowBuf + 40));
                            new ReadOnlySpan<byte>(rowBuf + 16, 8).CopyTo(bm1);

                            Assert.Equal(HResults.S_OK, RowsetGetData(locate, hBatch[2], hAcc, rowBuf));
                            Assert.Equal(3, Unsafe.ReadUnaligned<int>(rowBuf + 40));
                            new ReadOnlySpan<byte>(rowBuf + 16, 8).CopyTo(bm3);

                            // IRowsetLocate::Compare & Hash on real RowId bookmarks:
                            fixed (byte* pBm1 = bm1)
                            fixed (byte* pBm3 = bm3)
                            {
                                Assert.Equal(HResults.S_OK, LocateCompare(locate, 0, 8, pBm1, 8, pBm3, out uint cmpLt));
                                Assert.Equal(OleDbConstants.DBCOMPARE_LT, cmpLt);
                                Assert.Equal(HResults.S_OK, LocateCompare(locate, 0, 8, pBm3, 8, pBm3, out uint cmpEq));
                                Assert.Equal(OleDbConstants.DBCOMPARE_EQ, cmpEq);

                                ulong* cbs = stackalloc ulong[2] { 8, 8 };
                                byte** bms = stackalloc byte*[2] { pBm1, pBm3 };
                                ulong* hashes = stackalloc ulong[2];
                                uint* hStats = stackalloc uint[2];
                                Assert.Equal(HResults.S_OK, LocateHash(locate, 0, 2, cbs, bms, hashes, hStats));
                                Assert.NotEqual(hashes[0], hashes[1]);

                                // STRONGIDENTITY: GetRowsByBookmark on already-held row 1 returns the EXACT same HROW with bumped refcount!
                                nuint* bmHandles = stackalloc nuint[1];
                                uint* bmStats = stackalloc uint[1];
                                Assert.Equal(HResults.S_OK, LocateGetRowsByBookmark(locate, 0, 1, cbs, bms, bmHandles, bmStats));
                                Assert.Equal(hBatch[0], bmHandles[0]);
                                Assert.Equal(OleDbConstants.DBROWSTATUS_S_OK, bmStats[0]);

                                // Release that extra ref on row 1 (2 -> 1), then release rows 2 and 3 while keeping row 1 held!
                                uint rc = 0;
                                Assert.Equal(HResults.S_OK, RowsetReleaseRows(locate, 1, bmHandles, null, &rc, null));
                                Assert.Equal(1u, rc);
                            }

                            // Release rows 2 & 3, keep row 1 alive; fetch backwards from current position (row 3 -> row 2)!
                            Assert.Equal(HResults.S_OK, RowsetReleaseRows(locate, 2, hBatch + 1, null, null, null));
                            nuint* hBack = null;
                            Assert.Equal(HResults.S_OK, RowsetGetNextRows(locate, 0, 0, -1, out ulong gotBack, ref hBack));
                            Assert.Equal(1UL, gotBack);
                            Assert.Equal(HResults.S_OK, RowsetGetData(locate, hBack[0], hAcc, rowBuf));
                            Assert.Equal(3, Unsafe.ReadUnaligned<int>(rowBuf + 40));

                            // Held row 1 is STILL readable with its exact original data after cursor moved!
                            Assert.Equal(HResults.S_OK, RowsetGetData(locate, hBatch[0], hAcc, rowBuf));
                            Assert.Equal(1, Unsafe.ReadUnaligned<int>(rowBuf + 40));

                            // IRowsetLocate::GetRowsAt with DBBMK_LAST fetches row 32!
                            byte bmkLast = OleDbConstants.DBBMK_LAST;
                            nuint* hLast = null;
                            Assert.Equal(HResults.S_OK, LocateGetRowsAt(locate, 0, 0, 1, &bmkLast, 0, 1, out ulong gotLast, ref hLast));
                            Assert.Equal(1UL, gotLast);
                            Assert.Equal(HResults.S_OK, RowsetGetData(locate, hLast[0], hAcc, rowBuf));
                            Assert.Equal(32, Unsafe.ReadUnaligned<int>(rowBuf + 40));

                            // Release all held rows cleanly.
                            Assert.Equal(HResults.S_OK, RowsetReleaseRows(locate, 1, hLast, null, null, null));
                            OleDbTaskMem.CoTaskMemFree(hLast);
                            Assert.Equal(HResults.S_OK, RowsetReleaseRows(locate, 1, hBack, null, null, null));
                            OleDbTaskMem.CoTaskMemFree(hBack);
                            Assert.Equal(HResults.S_OK, RowsetReleaseRows(locate, 1, hBatch, null, null, null));
                            OleDbTaskMem.CoTaskMemFree(hBatch);
                        }
                        finally
                        {
                            Assert.Equal(HResults.S_OK, AccessorRelease(acc, hAcc, out _));
                        }
                    }
                    finally
                    {
                        Release(rsInfo);
                        Release(acc);
                        Assert.Equal(0u, Release(locate));
                    }
                }
            }
            finally
            {
                Assert.Equal(0u, Release(session));
                Assert.Equal(0u, Release(dso));
            }
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [Fact]
    public void OleAct_encrypted_accdb_password_authentication_and_persist_security_info()
    {
        // Records: evidence/r-enc-link/create-enc-accdb-pwd (662616842c.a1),
        //          evidence/r-oledb-odbc/error-open-failures (f7cd849588.a1).
        string work = Directory.CreateTempSubdirectory("calcdb-oledb-pwd-").FullName;
        try
        {
            string encPath = ExtractFixture(work, "enc.accdb", EncAccdbPwdSha);
            Assert.Equal(HResults.S_OK, GetClassObject(OleDbDataSourceObject.OwnClsid, ComIids.IClassFactory, out nint cf));
            try
            {
                // Wrong password -> DB_SEC_E_AUTH_FAILED (0x80040E4D)
                Assert.Equal(HResults.S_OK, CfCreateInstance(cf, 0, OleDbIids.IDBInitialize, out nint dBad));
                SetSingleInitString(dBad, OleDbPropIds.InitDataSource, encPath);
                Assert.Equal(HResults.S_OK, Qi(dBad, OleDbIids.IDBProperties, out nint pBad));
                var wrongPwd = new DbProp { PropertyId = OleDbPropIds.JetDatabasePassword, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromBstr("wrong") };
                try
                {
                    var s = new DbPropSet { Properties = &wrongPwd, PropertyCount = 1, PropertySetGuid = OleDbPropSetGuids.JetOleDbInit };
                    Assert.Equal(HResults.S_OK, DbPropsSetProperties(pBad, 1, &s));
                }
                finally
                {
                    OleDbTaskMem.ClearVariant(&wrongPwd.Value);
                    Release(pBad);
                }
                Assert.Equal(OleDbHResults.DB_SEC_E_AUTH_FAILED, DbInitInitialize(dBad));
                Release(dBad);
            }
            finally
            {
                Release(cf);
            }

            // Correct password "secret1": opens Agile-encrypted ACCDB, reads Unicode "Bä€" from table U,
            // and masks Jet OLEDB:Database Password after Initialize when Persist Security Info is false!
            (nint dso, nint session) = OpenInitializedSession(encPath, dbPassword: "secret1");
            try
            {
                Assert.Equal(HResults.S_OK, Qi(dso, OleDbIids.IDBProperties, out nint props));
                uint pwdId = OleDbPropIds.JetDatabasePassword;
                var idSet = new DbPropIdSet { PropertyIds = &pwdId, PropertyIdCount = 1, PropertySetGuid = OleDbPropSetGuids.JetOleDbInit };
                Assert.Equal(HResults.S_OK, DbPropsGetProperties(props, 1, &idSet, out uint c, out DbPropSet* s));
                try
                {
                    Assert.Equal(string.Empty, new string(Bstrs.Chars(s[0].Properties[0].Value.Pointer)));
                }
                finally
                {
                    OleDbTaskMem.FreePropSets(c, s);
                    Release(props);
                }

                fixed (char* pU = "U")
                {
                    DbId uId = DbId.FromName(pU);
                    Assert.Equal(HResults.S_OK, OpenRowset(session, 0, &uId, null, OleDbIids.IRowset, 0, null, out nint rs));
                    Assert.Equal(HResults.S_OK, Qi(rs, OleDbIids.IAccessor, out nint acc));
                    try
                    {
                        var b = new DbBinding { Ordinal = 1, ObStatus = 0, ObLength = 8, ObValue = 16, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_LENGTH | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_WSTR, MaxLen = 64 };
                        Assert.Equal(HResults.S_OK, AccessorCreate(acc, OleDbConstants.DBACCESSOR_ROWDATA, 1, &b, 0, out nuint hAcc, null));
                        nuint* hRows = null;
                        Assert.Equal(OleDbHResults.DB_S_ENDOFROWSET, RowsetGetNextRows(rs, 0, 0, 10, out ulong got, ref hRows));
                        Assert.Equal(2UL, got);
                        var values = new List<string>();
                        byte* buf = stackalloc byte[96];
                        for (ulong i = 0; i < got; i++)
                        {
                            Assert.Equal(HResults.S_OK, RowsetGetData(rs, hRows[i], hAcc, buf));
                            ulong len = Unsafe.ReadUnaligned<ulong>(buf + 8);
                            values.Add(Encoding.Unicode.GetString(new ReadOnlySpan<byte>(buf + 16, (int)len)));
                        }
                        Assert.Contains("k1", values);
                        Assert.Contains("Bä€", values);
                        Assert.Equal(HResults.S_OK, RowsetReleaseRows(rs, got, hRows, null, null, null));
                        OleDbTaskMem.CoTaskMemFree(hRows);
                        Assert.Equal(HResults.S_OK, AccessorRelease(acc, hAcc, out _));
                    }
                    finally
                    {
                        Release(acc);
                        Release(rs);
                    }
                }
            }
            finally
            {
                Release(session);
                Release(dso);
            }
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [Fact]
    public void OleBuffer_target_conversions_bstr_str_timestamp_decimal_variant_and_signmismatch()
    {
        string work = Directory.CreateTempSubdirectory("calcdb-oledb-conv-").FullName;
        try
        {
            string accdb = ExtractFixture(work, "v2.accdb", OleDbV2AccdbSha);
            (nint dso, nint session) = OpenInitializedSession(accdb);
            try
            {
                fixed (char* pItems = "Items")
                {
                    DbId itemsId = DbId.FromName(pItems);
                    var holdProp = new DbProp { PropertyId = OleDbPropIds.CanHoldRows, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromBool(true) };
                    var propSet = new DbPropSet { Properties = &holdProp, PropertyCount = 1, PropertySetGuid = OleDbPropSetGuids.Rowset };
                    Assert.Equal(HResults.S_OK, OpenRowset(session, 0, &itemsId, null, OleDbIids.IRowset, 1, &propSet, out nint rs));
                    Assert.Equal(HResults.S_OK, Qi(rs, OleDbIids.IAccessor, out nint acc));
                    Assert.Equal(HResults.S_OK, Qi(rs, OleDbIids.IColumnsInfo, out nint colInfo));
                    try
                    {
                        ulong ordTxt, ordDt, ordC, ordN, ordB, ordY;
                        fixed (char* sTxt = "Txt")
                        fixed (char* sDt = "Dt")
                        fixed (char* sC = "C")
                        fixed (char* sN = "N")
                        fixed (char* sB = "B")
                        fixed (char* sY = "Y")
                        {
                            var ids = stackalloc DbId[6];
                            ids[0] = DbId.FromName(sTxt);
                            ids[1] = DbId.FromName(sDt);
                            ids[2] = DbId.FromName(sC);
                            ids[3] = DbId.FromName(sN);
                            ids[4] = DbId.FromName(sB);
                            ids[5] = DbId.FromName(sY);
                            var ords = stackalloc ulong[6];
                            Assert.Equal(HResults.S_OK, ColumnsInfoMapColumnIds(colInfo, 6, ids, ords));
                            ordTxt = ords[0];
                            ordDt = ords[1];
                            ordC = ords[2];
                            ordN = ords[3];
                            ordB = ords[4];
                            ordY = ords[5];
                        }

                        nuint* hRows = null;
                        Assert.Equal(OleDbHResults.DB_S_ENDOFROWSET, RowsetGetNextRows(rs, 0, 0, 10, out ulong got, ref hRows));
                        Assert.Equal(5UL, got);
                        try
                        {
                            // r-oledb-odbc/create-v2-accdb: Row 1 has Txt="alpha", Dt=40e61d8000000000, C=2.25 (scaled 22500),
                            // N=Null (f_N="3.125" failed 0x800A0EAF at creation), B=00..09; Row 3 has N=0 (seq 64).
                            // Test BSTR, STR (truncated to 4 bytes => "alp\0"), DBTIMESTAMP, DBDATE, DECIMAL (from Currency 2.25), VARIANT (SAFEARRAY UI1)
                            var bindings = stackalloc DbBinding[6];
                            bindings[0] = new DbBinding { Ordinal = ordTxt, ObStatus = 0, ObLength = 8, ObValue = 16, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_LENGTH | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_BSTR };
                            bindings[1] = new DbBinding { Ordinal = ordTxt, ObStatus = 24, ObLength = 32, ObValue = 40, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_LENGTH | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_STR, MaxLen = 4 };
                            bindings[2] = new DbBinding { Ordinal = ordDt, ObStatus = 48, ObLength = 56, ObValue = 64, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_LENGTH | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_DBTIMESTAMP };
                            bindings[3] = new DbBinding { Ordinal = ordDt, ObStatus = 80, ObLength = 88, ObValue = 96, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_LENGTH | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_DBDATE };
                            bindings[4] = new DbBinding { Ordinal = ordC, ObStatus = 104, ObLength = 112, ObValue = 120, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_LENGTH | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_DECIMAL };
                            bindings[5] = new DbBinding { Ordinal = ordB, ObStatus = 136, ObLength = 144, ObValue = 152, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_LENGTH | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_VARIANT };

                            Assert.Equal(HResults.S_OK, AccessorCreate(acc, OleDbConstants.DBACCESSOR_ROWDATA, 6, bindings, 0, out nuint hAcc, null));
                            byte[] buf = new byte[192];
                            fixed (byte* pBuf = buf)
                            {
                                Assert.Equal(HResults.S_OK, RowsetGetData(rs, hRows[0], hAcc, pBuf));

                                // [0] BSTR "alpha"
                                Assert.Equal(OleDbConstants.DBSTATUS_S_OK, Unsafe.ReadUnaligned<uint>(pBuf + 0));
                                Assert.Equal(10UL, Unsafe.ReadUnaligned<ulong>(pBuf + 8));
                                nint bstr = Unsafe.ReadUnaligned<nint>(pBuf + 16);
                                Assert.Equal("alpha", new string(Bstrs.Chars(bstr)));
                                Bstrs.Free(bstr);

                                // [1] STR truncated to MaxLen=4 -> "alp\0", obLength=5, DBSTATUS_S_TRUNCATED
                                Assert.Equal(OleDbConstants.DBSTATUS_S_TRUNCATED, Unsafe.ReadUnaligned<uint>(pBuf + 24));
                                Assert.Equal(5UL, Unsafe.ReadUnaligned<ulong>(pBuf + 32));
                                Assert.Equal(new byte[] { (byte)'a', (byte)'l', (byte)'p', 0 }, new ReadOnlySpan<byte>(pBuf + 40, 4).ToArray());

                                // [2] & [3] DBTIMESTAMP and DBDATE
                                Assert.Equal(OleDbConstants.DBSTATUS_S_OK, Unsafe.ReadUnaligned<uint>(pBuf + 48));
                                Assert.Equal(16UL, Unsafe.ReadUnaligned<ulong>(pBuf + 56));
                                DbTimeStamp ts = Unsafe.ReadUnaligned<DbTimeStamp>(pBuf + 64);
                                DbDate dt = Unsafe.ReadUnaligned<DbDate>(pBuf + 96);
                                Assert.Equal(ts.Year, dt.Year);
                                Assert.Equal(ts.Month, dt.Month);
                                Assert.Equal(ts.Day, dt.Day);

                                // [4] DECIMAL 2.25 (from Currency scaled 22500 via decimal.FromOACurrency): scale 2, positive sign (0), low64 == 225
                                Assert.Equal(OleDbConstants.DBSTATUS_S_OK, Unsafe.ReadUnaligned<uint>(pBuf + 104));
                                Assert.Equal(16UL, Unsafe.ReadUnaligned<ulong>(pBuf + 112));
                                Assert.Equal((byte)2, pBuf[120 + 2]);
                                Assert.Equal((byte)0, pBuf[120 + 3]);
                                Assert.Equal(0u, Unsafe.ReadUnaligned<uint>(pBuf + 120 + 4));
                                Assert.Equal(225UL, Unsafe.ReadUnaligned<ulong>(pBuf + 120 + 8));

                                // [5] VARIANT VT_ARRAY|VT_UI1 (10 bytes: 00..09)
                                Assert.Equal(OleDbConstants.DBSTATUS_S_OK, Unsafe.ReadUnaligned<uint>(pBuf + 136));
                                Assert.Equal(24UL, Unsafe.ReadUnaligned<ulong>(pBuf + 144));
                                NativeVariant vBin = Unsafe.ReadUnaligned<NativeVariant>(pBuf + 152);
                                Assert.Equal((ushort)(VarType.Array | VarType.UI1), vBin.Vt);
                                Assert.Equal(10, SafeArrays.Shape(vBin.Pointer)[0].Count);
                                OleDbTaskMem.ClearVariant(&vBin);
                            }
                            Assert.Equal(HResults.S_OK, AccessorRelease(acc, hAcc, out _));

                            // Also verify native Decimal column N: Row 1 is Null (DBSTATUS_S_ISNULL), Row 3 is 0 (DBTYPE_DECIMAL OK)!
                            var decN = new DbBinding { Ordinal = ordN, ObStatus = 0, ObLength = 8, ObValue = 16, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_LENGTH | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_DECIMAL };
                            Assert.Equal(HResults.S_OK, AccessorCreate(acc, OleDbConstants.DBACCESSOR_ROWDATA, 1, &decN, 0, out nuint hDecN, null));
                            byte* dnBuf = stackalloc byte[32];
                            Assert.Equal(HResults.S_OK, RowsetGetData(rs, hRows[0], hDecN, dnBuf));
                            Assert.Equal(OleDbConstants.DBSTATUS_S_ISNULL, Unsafe.ReadUnaligned<uint>(dnBuf));
                            Assert.Equal(HResults.S_OK, RowsetGetData(rs, hRows[2], hDecN, dnBuf));
                            Assert.Equal(OleDbConstants.DBSTATUS_S_OK, Unsafe.ReadUnaligned<uint>(dnBuf));
                            Assert.Equal(0UL, Unsafe.ReadUnaligned<ulong>(dnBuf + 16 + 8));
                            Assert.Equal(HResults.S_OK, AccessorRelease(acc, hDecN, out _));

                            // Row 1 has Y = True (Access Boolean = -1) -> binding to DBTYPE_UI4 fails DBSTATUS_E_SIGNMISMATCH (5)!
                            var signBind = new DbBinding { Ordinal = ordY, ObStatus = 0, ObValue = 8, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_UI4 };
                            Assert.Equal(HResults.S_OK, AccessorCreate(acc, OleDbConstants.DBACCESSOR_ROWDATA, 1, &signBind, 0, out nuint hSign, null));
                            byte* sBuf = stackalloc byte[16];
                            new Span<byte>(sBuf, 16).Fill(0xCC);
                            Assert.Equal(OleDbHResults.DB_E_ERRORSOCCURRED, RowsetGetData(rs, hRows[0], hSign, sBuf));
                            Assert.Equal(OleDbConstants.DBSTATUS_E_SIGNMISMATCH, Unsafe.ReadUnaligned<uint>(sBuf));
                            Assert.Equal((byte)0xCC, sBuf[8]);

                            // DBTYPE_VARIANT value-only binding on Null row 2 -> VT_NULL succeeds!
                            var varNullBind = new DbBinding { Ordinal = ordTxt, ObValue = 0, Part = OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_VARIANT };
                            Assert.Equal(HResults.S_OK, AccessorCreate(acc, OleDbConstants.DBACCESSOR_ROWDATA, 1, &varNullBind, 0, out nuint hVarNull, null));
                            byte* vnBuf = stackalloc byte[24];
                            Assert.Equal(HResults.S_OK, RowsetGetData(rs, hRows[1], hVarNull, vnBuf));
                            Assert.Equal((ushort)VarType.Null, Unsafe.ReadUnaligned<NativeVariant>(vnBuf).Vt);
                            Assert.Equal(HResults.S_OK, AccessorRelease(acc, hVarNull, out _));
                            Assert.Equal(HResults.S_OK, AccessorRelease(acc, hSign, out _));
                        }
                        finally
                        {
                            Assert.Equal(HResults.S_OK, RowsetReleaseRows(rs, got, hRows, null, null, null));
                            OleDbTaskMem.CoTaskMemFree(hRows);
                        }
                    }
                    finally
                    {
                        Release(colInfo);
                        Release(acc);
                        Release(rs);
                    }
                }
            }
            finally
            {
                Release(session);
                Release(dso);
            }
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [Fact]
    public void OleRowlife_preallocated_hrow_array_and_cross_rowset_handle_isolation()
    {
        string work = Directory.CreateTempSubdirectory("calcdb-oledb-iso-").FullName;
        try
        {
            string accdb = ExtractFixture(work, "v2.accdb", OleDbV2AccdbSha);
            (nint dso, nint session) = OpenInitializedSession(accdb);
            try
            {
                fixed (char* pSeq = "Seq")
                {
                    DbId seqId = DbId.FromName(pSeq);
                    Assert.Equal(HResults.S_OK, OpenRowset(session, 0, &seqId, null, OleDbIids.IRowset, 0, null, out nint rsA));
                    Assert.Equal(HResults.S_OK, OpenRowset(session, 0, &seqId, null, OleDbIids.IRowset, 0, null, out nint rsB));
                    Assert.Equal(HResults.S_OK, Qi(rsA, OleDbIids.IAccessor, out nint accA));
                    Assert.Equal(HResults.S_OK, Qi(rsB, OleDbIids.IAccessor, out nint accB));
                    try
                    {
                        var b = new DbBinding { Ordinal = 1, ObValue = 0, Part = OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_I4 };
                        Assert.Equal(HResults.S_OK, AccessorCreate(accA, OleDbConstants.DBACCESSOR_ROWDATA, 1, &b, 0, out nuint hAccA, null));
                        Assert.Equal(HResults.S_OK, AccessorCreate(accB, OleDbConstants.DBACCESSOR_ROWDATA, 1, &b, 0, out nuint hAccB, null));
                        Assert.NotEqual(hAccA, hAccB);

                        // Pre-allocated HROW array: caller owns stack array, provider writes directly without CoTaskMemAlloc.
                        nuint* stackHandlesA = stackalloc nuint[2];
                        nuint* pHandlesA = stackHandlesA;
                        Assert.Equal(HResults.S_OK, RowsetGetNextRows(rsA, 0, 0, 2, out ulong gotA, ref pHandlesA));
                        Assert.Equal(2UL, gotA);
                        Assert.Equal((nint)stackHandlesA, (nint)pHandlesA); // same pointer, not overwritten

                        nuint* stackHandlesB = stackalloc nuint[1];
                        nuint* pHandlesB = stackHandlesB;
                        Assert.Equal(HResults.S_OK, RowsetGetNextRows(rsB, 0, 0, 1, out ulong gotB, ref pHandlesB));
                        Assert.Equal(1UL, gotB);
                        Assert.NotEqual(stackHandlesA[0], stackHandlesB[0]);

                        // Cross-rowset handle isolation (II-14 §§28–29): handle from A is rejected by B and vice versa!
                        byte* valBuf = stackalloc byte[8];
                        Assert.Equal(OleDbHResults.DB_E_BADROWHANDLE, RowsetGetData(rsB, stackHandlesA[0], hAccB, valBuf));
                        Assert.Equal(OleDbHResults.DB_E_BADACCESSORHANDLE, RowsetGetData(rsB, stackHandlesB[0], hAccA, valBuf));
                        Assert.Equal(HResults.S_OK, RowsetGetData(rsA, stackHandlesA[0], hAccA, valBuf));
                        Assert.Equal(1, Unsafe.ReadUnaligned<int>(valBuf));

                        Assert.Equal(HResults.S_OK, RowsetReleaseRows(rsA, gotA, stackHandlesA, null, null, null));
                        Assert.Equal(HResults.S_OK, RowsetReleaseRows(rsB, gotB, stackHandlesB, null, null, null));
                        Assert.Equal(HResults.S_OK, AccessorRelease(accA, hAccA, out _));
                        Assert.Equal(HResults.S_OK, AccessorRelease(accB, hAccB, out _));
                    }
                    finally
                    {
                        Release(accB);
                        Release(accA);
                        Release(rsB);
                        Release(rsA);
                    }
                }
            }
            finally
            {
                Release(session);
                Release(dso);
            }
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [Fact]
    public void OleDb_gate4_review_regressions_null_propids_maxopenrows_backward_conflicts_overflow_and_acp()
    {
        string work = Directory.CreateTempSubdirectory("calcdb-oledb-g4-").FullName;
        try
        {
            string accdb = ExtractFixture(work, "v2.accdb", OleDbV2AccdbSha);
            string encPath = ExtractFixture(work, "enc.accdb", EncAccdbPwdSha);

            (nint dso, nint session) = OpenInitializedSession(accdb);
            try
            {
                // Finding #1: GetPropertyInfo with PropertyIdCount > 0 and PropertyIds == null returns E_INVALIDARG (no AV).
                Assert.Equal(HResults.S_OK, Qi(dso, OleDbIids.IDBProperties, out nint dProps));
                try
                {
                    var nullIdReq = new DbPropIdSet { PropertyIds = null, PropertyIdCount = 1, PropertySetGuid = OleDbPropSetGuids.DbInit };
                    Assert.Equal(HResults.E_INVALIDARG, DbPropsGetPropertyInfo(dProps, 1, &nullIdReq, out _, out _, out _));

                    // Finding #10: Unknown PropertySetGuid with PropertyIdCount == 0 returns DB_E_ERRORSOCCURRED (not S_OK).
                    var unknownSet = new DbPropIdSet { PropertyIds = null, PropertyIdCount = 0, PropertySetGuid = new Guid("11111111-2222-3333-4444-555555555555") };
                    Assert.Equal(OleDbHResults.DB_E_ERRORSOCCURRED, DbPropsGetProperties(dProps, 1, &unknownSet, out uint uCount, out DbPropSet* uSets));
                    OleDbTaskMem.FreePropSets(uCount, uSets);
                }
                finally
                {
                    Release(dProps);
                }

                fixed (char* pSeq = "Seq")
                fixed (char* pItems = "Items")
                {
                    DbId seqId = DbId.FromName(pSeq);
                    DbId itemsId = DbId.FromName(pItems);

                    // Finding #4: Winning REQUIRED Bookmarks=false keeps DBPROPSTATUS_OK; losing OPTIONAL IRowsetLocate=true gets CONFLICTING.
                    var optConflict = stackalloc DbProp[2];
                    optConflict[0] = new DbProp { PropertyId = OleDbPropIds.Bookmarks, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromBool(false) };
                    optConflict[1] = new DbProp { PropertyId = OleDbPropIds.IRowsetLocate, Options = OleDbConstants.DBPROPOPTIONS_OPTIONAL, Value = OleDbVariantHelper.FromBool(true) };
                    var optSet = new DbPropSet { Properties = optConflict, PropertyCount = 2, PropertySetGuid = OleDbPropSetGuids.Rowset };
                    Assert.Equal(OleDbHResults.DB_S_ERRORSOCCURRED, OpenRowset(session, 0, &seqId, null, OleDbIids.IRowset, 1, &optSet, out nint rsOptWin));
                    Assert.NotEqual(0, rsOptWin);
                    Assert.Equal(OleDbConstants.DBPROPSTATUS_OK, optConflict[0].Status);
                    Assert.Equal(OleDbConstants.DBPROPSTATUS_CONFLICTING, optConflict[1].Status);
                    Assert.Equal(HResults.E_NOINTERFACE, Qi(rsOptWin, OleDbIids.IRowsetLocate, out _));
                    Release(rsOptWin);

                    // Findings #2, #3, #7: MAXOPENROWS=2 preservation across 0-row limit hit, backward out-of-range & long.MaxValue offset,
                    // DBPROP_ORDEREDBOOKMARKS=true, and DBROWSTATUS_E_LIMITREACHED on GetRowsByBookmark!
                    var props = stackalloc DbProp[4];
                    props[0] = new DbProp { PropertyId = OleDbPropIds.CanHoldRows, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromBool(true) };
                    props[1] = new DbProp { PropertyId = OleDbPropIds.CanFetchBackwards, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromBool(true) };
                    props[2] = new DbProp { PropertyId = OleDbPropIds.Bookmarks, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromBool(true) };
                    props[3] = new DbProp { PropertyId = OleDbPropIds.MaxOpenRows, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromI4(2) };
                    var pSet = new DbPropSet { Properties = props, PropertyCount = 4, PropertySetGuid = OleDbPropSetGuids.Rowset };
                    Assert.Equal(HResults.S_OK, OpenRowset(session, 0, &seqId, null, OleDbIids.IRowsetLocate, 1, &pSet, out nint loc));
                    Assert.Equal(HResults.S_OK, Qi(loc, OleDbIids.IAccessor, out nint acc));
                    Assert.Equal(HResults.S_OK, Qi(loc, OleDbIids.IRowsetInfo, out nint rsInfo));
                    Assert.Equal(HResults.S_OK, Qi(loc, OleDbIids.IColumnsInfo, out nint colInfo));
                    try
                    {
                        // Finding #7: DBPROP_ORDEREDBOOKMARKS agrees with Compare() returning LT/GT.
                        uint obId = OleDbPropIds.OrderedBookmarks;
                        var obReq = new DbPropIdSet { PropertyIds = &obId, PropertyIdCount = 1, PropertySetGuid = OleDbPropSetGuids.Rowset };
                        Assert.Equal(HResults.S_OK, RowsetInfoGetProperties(rsInfo, 1, &obReq, out uint oc, out DbPropSet* os));
                        try
                        {
                            Assert.True(OleDbVariantHelper.TryGetBool(os[0].Properties[0].Value, out bool ordered) && ordered);
                        }
                        finally
                        {
                            OleDbTaskMem.FreePropSets(oc, os);
                        }

                        // Finding #13: MapColumnIDs rejects PGUID with null GuidPtr or non-empty bogus GUID.
                        fixed (char* pIdName = "ID")
                        {
                            Guid bogus = new("AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE");
                            var badIds = stackalloc DbId[2];
                            badIds[0] = new DbId { Kind = OleDbConstants.DBKIND_PGUID_NAME, GuidPtr = null, Name = pIdName };
                            badIds[1] = new DbId { Kind = OleDbConstants.DBKIND_GUID_NAME, Guid = bogus, Name = pIdName };
                            var badOrds = stackalloc ulong[2];
                            Assert.Equal(OleDbHResults.DB_E_ERRORSOCCURRED, ColumnsInfoMapColumnIds(colInfo, 2, badIds, badOrds));
                            Assert.Equal(OleDbConstants.DB_INVALIDCOLUMN, badOrds[0]);
                            Assert.Equal(OleDbConstants.DB_INVALIDCOLUMN, badOrds[1]);
                        }

                        var b = new DbBinding { Ordinal = 1, ObValue = 0, Part = OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_I4 };
                        Assert.Equal(HResults.S_OK, AccessorCreate(acc, OleDbConstants.DBACCESSOR_ROWDATA, 1, &b, 0, out nuint hAcc, null));
                        try
                        {
                            // Fill MAXOPENROWS=2 with rows 1 & 2.
                            nuint* h12 = null;
                            Assert.Equal(HResults.S_OK, RowsetGetNextRows(loc, 0, 0, 2, out ulong got2, ref h12));
                            Assert.Equal(2UL, got2);

                            // Finding #2: Next fetch hits MAXOPENROWS with 0 rows, must NOT corrupt fetch cursor to EOF!
                            nuint* hZero = null;
                            Assert.Equal(OleDbHResults.DB_S_ROWLIMITEXCEEDED, RowsetGetNextRows(loc, 0, 0, 2, out ulong got0, ref hZero));
                            Assert.Equal(0UL, got0);

                            // Finding #7: GetRowsByBookmark for row 32 (DBBMK_LAST) while MAXOPENROWS is full returns DBROWSTATUS_E_LIMITREACHED (17).
                            byte bmkLast = OleDbConstants.DBBMK_LAST;
                            ulong cbLast = 1;
                            byte* pLast = &bmkLast;
                            nuint hLim = 0;
                            uint stLim = 0;
                            Assert.Equal(OleDbHResults.DB_E_ERRORSOCCURRED, LocateGetRowsByBookmark(loc, 0, 1, &cbLast, &pLast, &hLim, &stLim));
                            Assert.Equal(OleDbConstants.DBROWSTATUS_E_LIMITREACHED, stLim);

                            // Release rows 1 & 2, then retry GetNextRows -> MUST yield row 3 (not EOF)!
                            Assert.Equal(HResults.S_OK, RowsetReleaseRows(loc, 2, h12, null, null, null));
                            OleDbTaskMem.CoTaskMemFree(h12);

                            nuint* h3 = null;
                            Assert.Equal(HResults.S_OK, RowsetGetNextRows(loc, 0, 0, 1, out ulong got3, ref h3));
                            Assert.Equal(1UL, got3);
                            byte* idBuf = stackalloc byte[8];
                            Assert.Equal(HResults.S_OK, RowsetGetData(loc, h3[0], hAcc, idBuf));
                            Assert.Equal(3, Unsafe.ReadUnaligned<int>(idBuf));
                            Assert.Equal(HResults.S_OK, RowsetReleaseRows(loc, 1, h3, null, null, null));
                            OleDbTaskMem.CoTaskMemFree(h3);

                            // Finding #3: Out-of-range positive offset with backward fetch returns DB_S_ENDOFROWSET (not clamped!),
                            // and long.MaxValue offset does not wrap around!
                            Assert.Equal(HResults.S_OK, RowsetRestartPosition(loc, 0));
                            nuint* hOut = null;
                            Assert.Equal(OleDbHResults.DB_S_ENDOFROWSET, RowsetGetNextRows(loc, 0, 100, -1, out ulong gotOut1, ref hOut));
                            Assert.Equal(0UL, gotOut1);
                            Assert.Equal(OleDbHResults.DB_S_ENDOFROWSET, RowsetGetNextRows(loc, 0, long.MaxValue, 1, out ulong gotOut2, ref hOut));
                            Assert.Equal(0UL, gotOut2);
                        }
                        finally
                        {
                            Assert.Equal(HResults.S_OK, AccessorRelease(acc, hAcc, out _));
                        }
                    }
                    finally
                    {
                        Release(colInfo);
                        Release(rsInfo);
                        Release(acc);
                        Release(loc);
                    }

                    // Findings #5 & #8: Positive Double overflow (+1e300 in Items row 4 D) -> DBTYPE_UI4 returns DATAOVERFLOW (not SIGNMISMATCH),
                    // and DB_NUMERIC honors bScale / bPrecision digit bounds!
                    Assert.Equal(HResults.S_OK, OpenRowset(session, 0, &itemsId, null, OleDbIids.IRowset, 0, null, out nint rsItems));
                    Assert.Equal(HResults.S_OK, Qi(rsItems, OleDbIids.IAccessor, out nint accItems));
                    Assert.Equal(HResults.S_OK, Qi(rsItems, OleDbIids.IColumnsInfo, out nint colItems));
                    try
                    {
                        ulong ordD, ordC;
                        fixed (char* sD = "D")
                        fixed (char* sC = "C")
                        {
                            var ids = stackalloc DbId[2] { DbId.FromName(sD), DbId.FromName(sC) };
                            var ords = stackalloc ulong[2];
                            Assert.Equal(HResults.S_OK, ColumnsInfoMapColumnIds(colItems, 2, ids, ords));
                            ordD = ords[0];
                            ordC = ords[1];
                        }

                        // Row 4 (offset 3): D = 1e300 (7e37e43c8800759c) -> DBTYPE_UI4 and DBTYPE_DECIMAL both report DATAOVERFLOW!
                        var ovfBinds = stackalloc DbBinding[2];
                        ovfBinds[0] = new DbBinding { Ordinal = ordD, ObStatus = 0, ObValue = 8, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_UI4 };
                        ovfBinds[1] = new DbBinding { Ordinal = ordD, ObStatus = 16, ObValue = 24, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_DECIMAL };
                        Assert.Equal(HResults.S_OK, AccessorCreate(accItems, OleDbConstants.DBACCESSOR_ROWDATA, 2, ovfBinds, 0, out nuint hOvf, null));

                        nuint* hRow4 = null;
                        Assert.Equal(HResults.S_OK, RowsetGetNextRows(rsItems, 0, 3, 1, out ulong got4, ref hRow4));
                        byte* ovfBuf = stackalloc byte[48];
                        Assert.Equal(OleDbHResults.DB_E_ERRORSOCCURRED, RowsetGetData(rsItems, hRow4[0], hOvf, ovfBuf));
                        Assert.Equal(OleDbConstants.DBSTATUS_E_DATAOVERFLOW, Unsafe.ReadUnaligned<uint>(ovfBuf + 0));
                        Assert.Equal(OleDbConstants.DBSTATUS_E_DATAOVERFLOW, Unsafe.ReadUnaligned<uint>(ovfBuf + 16));
                        Assert.Equal(HResults.S_OK, RowsetReleaseRows(rsItems, got4, hRow4, null, null, null));
                        OleDbTaskMem.CoTaskMemFree(hRow4);
                        Assert.Equal(HResults.S_OK, AccessorRelease(accItems, hOvf, out _));

                        // Row 1: C = 2.25 -> DBTYPE_NUMERIC(p=5, s=1) rescales to 2.2 (mag=22, scale=1); DBTYPE_NUMERIC(p=1, s=0) fits (2); DBTYPE_NUMERIC(p=2, s=2) overflows (225 >= 100)!
                        Assert.Equal(HResults.S_OK, RowsetRestartPosition(rsItems, 0));
                        var numBinds = stackalloc DbBinding[2];
                        numBinds[0] = new DbBinding { Ordinal = ordC, ObStatus = 0, ObValue = 8, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_NUMERIC, Precision = 5, Scale = 1 };
                        numBinds[1] = new DbBinding { Ordinal = ordC, ObStatus = 32, ObValue = 40, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_NUMERIC, Precision = 2, Scale = 2 };
                        Assert.Equal(HResults.S_OK, AccessorCreate(accItems, OleDbConstants.DBACCESSOR_ROWDATA, 2, numBinds, 0, out nuint hNum, null));

                        nuint* hRow1 = null;
                        Assert.Equal(HResults.S_OK, RowsetGetNextRows(rsItems, 0, 0, 1, out ulong got1, ref hRow1));
                        byte* numBuf = stackalloc byte[64];
                        Assert.Equal(OleDbHResults.DB_S_ERRORSOCCURRED, RowsetGetData(rsItems, hRow1[0], hNum, numBuf));
                        Assert.Equal(OleDbConstants.DBSTATUS_S_OK, Unsafe.ReadUnaligned<uint>(numBuf + 0));
                        DbNumeric rescaled = Unsafe.ReadUnaligned<DbNumeric>(numBuf + 8);
                        Assert.Equal((byte)5, rescaled.Precision);
                        Assert.Equal((byte)1, rescaled.Scale);
                        Assert.Equal((byte)1, rescaled.Sign);
                        Assert.Equal(22UL, BinaryPrimitives.ReadUInt64LittleEndian(new ReadOnlySpan<byte>(rescaled.Val, 8)));
                        Assert.Equal(OleDbConstants.DBSTATUS_E_DATAOVERFLOW, Unsafe.ReadUnaligned<uint>(numBuf + 32));
                        Assert.Equal(HResults.S_OK, RowsetReleaseRows(rsItems, got1, hRow1, null, null, null));
                        OleDbTaskMem.CoTaskMemFree(hRow1);
                        Assert.Equal(HResults.S_OK, AccessorRelease(accItems, hNum, out _));
                    }
                    finally
                    {
                        Release(colItems);
                        Release(accItems);
                        Release(rsItems);
                    }
                }
            }
            finally
            {
                Release(session);
                Release(dso);
            }

            // Finding #9: DBTYPE_STR uses Windows ACP (CP 1252 maps '€' U+20AC to 0x80, not '?') on encrypted fixture U ("Bä€").
            (nint encDso, nint encSess) = OpenInitializedSession(encPath, dbPassword: "secret1");
            try
            {
                fixed (char* pU = "U")
                {
                    DbId uId = DbId.FromName(pU);
                    Assert.Equal(HResults.S_OK, OpenRowset(encSess, 0, &uId, null, OleDbIids.IRowset, 0, null, out nint rsU));
                    Assert.Equal(HResults.S_OK, Qi(rsU, OleDbIids.IAccessor, out nint accU));
                    try
                    {
                        var strBind = new DbBinding { Ordinal = 1, ObStatus = 0, ObLength = 8, ObValue = 16, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_LENGTH | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_STR, MaxLen = 16 };
                        Assert.Equal(HResults.S_OK, AccessorCreate(accU, OleDbConstants.DBACCESSOR_ROWDATA, 1, &strBind, 0, out nuint hStr, null));
                        nuint* hRows = null;
                        Assert.Equal(OleDbHResults.DB_S_ENDOFROWSET, RowsetGetNextRows(rsU, 0, 0, 10, out ulong got, ref hRows));
                        byte* buf = stackalloc byte[32];
                        bool foundEuro = false;
                        for (ulong i = 0; i < got; i++)
                        {
                            Assert.Equal(HResults.S_OK, RowsetGetData(rsU, hRows[i], hStr, buf));
                            ulong len = Unsafe.ReadUnaligned<ulong>(buf + 8);
                            byte[] raw = new ReadOnlySpan<byte>(buf + 16, (int)len).ToArray();
                            if (raw.Length == 3 && raw[0] == (byte)'B' && raw[1] == 0xE4 && raw[2] == 0x80)
                            {
                                foundEuro = true;
                            }
                        }
                        Assert.True(foundEuro, "Expected Windows-1252 ACP encoding of 'Bä€' as [0x42, 0xE4, 0x80].");
                        Assert.Equal(HResults.S_OK, RowsetReleaseRows(rsU, got, hRows, null, null, null));
                        OleDbTaskMem.CoTaskMemFree(hRows);
                        Assert.Equal(HResults.S_OK, AccessorRelease(accU, hStr, out _));
                    }
                    finally
                    {
                        Release(accU);
                        Release(rsU);
                    }
                }
            }
            finally
            {
                Release(encSess);
                Release(encDso);
            }
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    // --- Ground-truth ISAM reader & field comparator ---

    private static List<NativeValue[]> ReadAllRowsViaIsam(string dbPath, string tableName, out TableDefinition definition)
    {
        using SessionFile file = SessionFile.OpenReader(dbPath, out _)!;
        byte[] header = new byte[4096];
        Assert.Equal(TransferStatus.Complete, file.ReadAt(0, header).Status);
        Assert.Equal(ProfileRefusal.None, ProfileSelector.Select(header, out FileProfile? profile));
        FormatDescriptor format = profile!.Descriptor;
        ulong pageCount = file.GetExtent() / (ulong)format.PageSize;
        PageCache cache = file.CreateCache(format.PageSize, 256);
        CatalogSnapshot catalog = CatalogBootstrap.Open(cache, format, pageCount, out _, readProperties: true)!;
        CatalogEntry entry = catalog.LocalTables(format).First(e => string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase));

        TableDefSegmentView view = TableDefSegmentView.Open((uint)entry.Id, p =>
        {
            using PagePin? pin = cache.Pin(p).Pin;
            return pin is null ? null : (ReadOnlyMemory<byte>?)pin.Bytes.ToArray();
        }, format, 64, out _)!;
        definition = TableDefDecoder.Decode(view, (uint)entry.Id, format, out _)!;

        using TableCursor cursor = TableCursor.Open(new PageSource(cache), format, definition, pageCount, (ulong)entry.Id, out _)!;
        var rows = new List<NativeValue[]>();
        if (cursor.MoveFirst() == MoveOutcome.Moved)
        {
            do
            {
                var values = new NativeValue[definition.Columns.Count];
                for (int i = 0; i < definition.Columns.Count; i++)
                {
                    FieldResult fr = cursor.Read(definition.Columns[i]);
                    Assert.Null(fr.Failure);
                    values[i] = fr.Value;
                }
                rows.Add(values);
            } while (cursor.MoveNext() == MoveOutcome.Moved);
        }
        return rows;
    }

    private static void VerifyBoundValueMatchesIsam(NativeValue expected, ushort dbType, uint status, ulong length, byte* valPtr)
    {
        if (expected.Kind == NativeKind.Null)
        {
            Assert.Equal(OleDbConstants.DBSTATUS_S_ISNULL, status);
            return;
        }

        Assert.Equal(OleDbConstants.DBSTATUS_S_OK, status);
        switch (expected.Kind)
        {
            case NativeKind.Boolean:
                Assert.Equal(OleDbConstants.DBTYPE_BOOL, dbType);
                Assert.Equal(2UL, length);
                Assert.Equal(expected.Boolean ? (short)-1 : (short)0, Unsafe.ReadUnaligned<short>(valPtr));
                break;

            case NativeKind.Byte:
                Assert.Equal(OleDbConstants.DBTYPE_UI1, dbType);
                Assert.Equal(1UL, length);
                Assert.Equal((byte)expected.Integer, *valPtr);
                break;

            case NativeKind.Integer:
                Assert.Equal(OleDbConstants.DBTYPE_I2, dbType);
                Assert.Equal(2UL, length);
                Assert.Equal((short)expected.Integer, Unsafe.ReadUnaligned<short>(valPtr));
                break;

            case NativeKind.Long:
                Assert.Equal(OleDbConstants.DBTYPE_I4, dbType);
                Assert.Equal(4UL, length);
                Assert.Equal((int)expected.Integer, Unsafe.ReadUnaligned<int>(valPtr));
                break;

            case NativeKind.BigInt:
                Assert.Equal(OleDbConstants.DBTYPE_I8, dbType);
                Assert.Equal(8UL, length);
                Assert.Equal(expected.Integer, Unsafe.ReadUnaligned<long>(valPtr));
                break;

            case NativeKind.Single:
                Assert.Equal(OleDbConstants.DBTYPE_R4, dbType);
                Assert.Equal(4UL, length);
                Assert.Equal((uint)expected.Bits, Unsafe.ReadUnaligned<uint>(valPtr));
                break;

            case NativeKind.Double:
                Assert.Equal(OleDbConstants.DBTYPE_R8, dbType);
                Assert.Equal(8UL, length);
                Assert.Equal(expected.Bits, Unsafe.ReadUnaligned<ulong>(valPtr));
                break;

            case NativeKind.Currency:
                Assert.Equal(OleDbConstants.DBTYPE_CY, dbType);
                Assert.Equal(8UL, length);
                Assert.Equal(expected.Integer, Unsafe.ReadUnaligned<long>(valPtr));
                break;

            case NativeKind.DateTime:
                Assert.Equal(OleDbConstants.DBTYPE_DATE, dbType);
                Assert.Equal(8UL, length);
                Assert.Equal(expected.Bits, Unsafe.ReadUnaligned<ulong>(valPtr));
                break;

            case NativeKind.Guid:
                Assert.Equal(OleDbConstants.DBTYPE_GUID, dbType);
                Assert.Equal(16UL, length);
                Assert.Equal(new Guid(expected.Bytes!), Unsafe.ReadUnaligned<Guid>(valPtr));
                break;

            case NativeKind.Decimal:
                Assert.Equal(OleDbConstants.DBTYPE_NUMERIC, dbType);
                Assert.Equal(19UL, length);
                DbNumeric actualNum = Unsafe.ReadUnaligned<DbNumeric>(valPtr);
                NativeDecimal nd = expected.Decimal;
                Assert.Equal(nd.Scale, actualNum.Scale);
                Assert.Equal((nd.Negative && nd.Magnitude != 0) ? (byte)0 : (byte)1, actualNum.Sign);
                ReadOnlySpan<byte> magBytes = new ReadOnlySpan<byte>(actualNum.Val, 16);
                UInt128 actualMag = ((UInt128)BinaryPrimitives.ReadUInt64LittleEndian(magBytes[8..]) << 64)
                    | BinaryPrimitives.ReadUInt64LittleEndian(magBytes[..8]);
                Assert.Equal(nd.Magnitude, actualMag);
                break;

            case NativeKind.Text:
                Assert.Equal(OleDbConstants.DBTYPE_WSTR, dbType);
                string expectedText = expected.Text ?? string.Empty;
                Assert.Equal((ulong)expectedText.Length * 2, length);
                string actualText = Encoding.Unicode.GetString(new ReadOnlySpan<byte>(valPtr, (int)length));
                Assert.Equal(expectedText, actualText);
                Assert.Equal((ushort)0, Unsafe.ReadUnaligned<ushort>(valPtr + (int)length)); // NUL terminated
                break;

            case NativeKind.Binary or NativeKind.LongBinary:
                Assert.Equal(OleDbConstants.DBTYPE_BYTES, dbType);
                byte[] expectedBytes = expected.Bytes ?? [];
                Assert.Equal((ulong)expectedBytes.Length, length);
                Assert.Equal(expectedBytes, new ReadOnlySpan<byte>(valPtr, (int)length).ToArray());
                break;

            default:
                Assert.Fail($"Unexpected ISAM NativeKind: {expected.Kind}");
                break;
        }
    }
}
