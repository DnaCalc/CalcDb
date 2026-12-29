using System.Runtime.InteropServices;

using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Odbc;
using CalcDb.Com.OleDb;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Transactions;
using CalcDb.Values;

using static CalcDb.Com.Odbc.OdbcAbiConstants;
using CalcDb.Storage;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 130 Track 1 COM parity and hygiene tests covering:
/// <list type="bullet">
///   <item>Bundle A1: <c>SelectRecordset.GetRows</c> and <c>Recordset.GetRows</c> propagate underlying
///     <c>FailureKind.NotModelled</c> refusals directly (e.g. <c>NotModelled.RowOrder</c> on
///     <c>r-par-1/err-join-excludes-bad-row</c> and <c>r-par-1/order-ties-order-by-k</c>) instead of masking them
///     under <c>NotModelled.GetRowsCell</c>, while preserving ACCDB projected-expression error stopping
///     (<c>r-par-1/err-getrows-chunks</c>).</item>
///   <item>Bundle A2: DAO <c>CreateQueryDef</c> for scalar <c>PARAMETERS ...; SELECT * FROM T WHERE ...;</c> on both
///     ACCDB and MDB (<c>r-cplx-rebuild/create-rb-rich-accdb</c>, <c>r-cplx-rebuild/create-rb-rich-mdb</c>) and
///     <c>PARAMETERS ... BigInt/DateTime2</c> on ACCDB (<c>r-q47-bigint-expr-edges/bi-params-dao-querydef-accdb</c>,
///     <c>r-q49-dt2-draftprops/dt2-params-dao-querydef-accdb</c>) with explicit MDB refusal
///     <c>NotModelled.QueryDefParameterTypeMdb</c>.</item>
///   <item>Bundle B3: OLE DB (<see cref="OleDbDataSourceObject"/>) and ODBC (<see cref="OdbcOpenDatabase"/>) open with
///     <c>Admission.SharedReadOnly</c>, coexisting beside a live DAO <c>SharedReadWrite</c> handle while still refusing
///     a live DAO <c>Exclusive</c> handle.</item>
///   <item>Bundle B4 (<c>W128-F5</c>): <c>Database.CloseCommitSession</c> cleans up non-commit per-cache obligations on
///     surviving <see cref="TransactionCoordinator"/> instances when final file close does not emit a closing commit,
///     without changing page-0 commit counters.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave130GetRowsCellAndComSessionTests : ComManagedTestBase
{
    private const string RPar1ErrorSha = "4100848678f01a94f57d313b3d3d95161cbcc8d130d4b4af32deb3ad6364b016"; // r-par-1-error.accdb
    private const string RPar1OrderSha = "4c5b5b2f7749e6bf94d2725f63b2f224bbffed751e1d154af2b2f20a220560b8"; // r-par-1-order.accdb

    private static readonly OdbcFunctionTable OdbcApi = OdbcExports.GetFunctionTable();

    private string CreateSampleDatabase(string ext, int version)
    {
        string path = TempPath(ext);
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = CreateDaoDatabase(path, options: version, engine: eng);
        Ok(Method(db, "Execute", "CREATE TABLE Parent (ID LONG CONSTRAINT PK_Parent PRIMARY KEY, Name TEXT(50), Amount CURRENCY)", 128));
        Ok(Method(db, "Execute", "INSERT INTO Parent (ID, Name, Amount) VALUES (1, 'Alpha', 100)", 128));
        Ok(Method(db, "Execute", "INSERT INTO Parent (ID, Name, Amount) VALUES (2, 'Beta', 250)", 128));
        Ok(Method(db, "Close"));
        return path;
    }

    private static void AssertNotModelled(CallResult result, string expectedName)
    {
        Assert.NotNull(result.Failure);
        Assert.Equal(FailureKind.NotModelled, result.Failure!.Kind);
        Assert.StartsWith(expectedName + ":", result.Failure.Description, StringComparison.Ordinal);
    }

    private static OwnedVariant TakeArray(CallResult result)
    {
        Assert.NotNull(result.Value);
        Assert.Equal((ushort)(VarType.Array | VarType.Variant), result.Value!.Pointer->Vt);
        return result.Value;
    }

    // -------------------------------------------------------------------------
    // Bundle A1 — GetRows preserves underlying NotModelled.RowOrder (no GetRowsCell masking)
    // -------------------------------------------------------------------------

    [Fact]
    public void BundleA1_GetRows_PreservesUnderlyingNotModelledRowOrder_AndKeepsProjectedExprErrorBehavior()
    {
        string errPath = CopyFixture(RPar1ErrorSha, ".accdb");
        string orderPath = CopyFixture(RPar1OrderSha, ".accdb");

        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject errDb = OpenDaoPath(errPath, exclusive: false, readOnly: true, engine: eng);
        try
        {
            // r-par-1/err-join-excludes-bad-row call 6: Wave 161 Track 2 admitted Snapshot two-table unique-PK
            // LONG equality joins (ER INNER JOIN SM), so GetRows(300) now returns all 49 matched rows with EOF=True.
            SelectRecordsetObject rsJoin = Recover<SelectRecordsetObject>(Ok(Method(
                errDb,
                "OpenRecordset",
                "SELECT ER.id, 1 / ER.zm AS e FROM ER INNER JOIN SM ON ER.id = SM.id",
                4)));
            using (OwnedVariant joinRows = TakeArray(Ok(Method(rsJoin, "GetRows", 300))))
            {
                Assert.Equal([(0, 2), (0, 49)], SafeArrays.Shape(joinRows.Pointer->Pointer));
            }
            Assert.True(BoolValue(Ok(Get(rsJoin, "EOF"))));
            Ok(Method(rsJoin, "Close"));

            // Book v1.3 RC-66 (SemanticContract): multi-page RIGHT JOIN succeeds deterministically with exact row-multiset completeness.
            SelectRecordsetObject rsRightJoin = Recover<SelectRecordsetObject>(Ok(Method(
                errDb,
                "OpenRecordset",
                "SELECT ER.id, 1 / ER.zm AS e FROM ER RIGHT JOIN SM ON ER.id = SM.id",
                4)));
            using (OwnedVariant rightJoinRows = TakeArray(Ok(Method(rsRightJoin, "GetRows", 300))))
            {
                Assert.Equal([(0, 2), (0, 49)], SafeArrays.Shape(rightJoinRows.Pointer->Pointer));
            }
            Assert.True(BoolValue(Ok(Get(rsRightJoin, "EOF"))));
            Ok(Method(rsRightJoin, "Close"));

            // r-par-1/err-snapshot-first-bad-row & err-getrows-chunks (zf = 0 at id 3):
            // ACCDB projected expression error stops before the failing row (returning rows 1..2 on first GetRows,
            // then degenerate [0+0, 0+2] on bad row 3 with EOF=False).
            SelectRecordsetObject rsFirstBad = Recover<SelectRecordsetObject>(Ok(Method(
                errDb,
                "OpenRecordset",
                "SELECT id, 1 / zf AS e FROM ER ORDER BY id",
                4)));
            using (OwnedVariant firstTwo = TakeArray(Ok(Method(rsFirstBad, "GetRows", 10))))
            {
                Assert.Equal([(0, 2), (0, 2)], SafeArrays.Shape(firstTwo.Pointer->Pointer));
            }
            Assert.False(BoolValue(Ok(Get(rsFirstBad, "EOF"))));
            using (OwnedVariant badRow = TakeArray(Ok(Method(rsFirstBad, "GetRows", 10))))
            {
                Assert.Equal([(0, 0), (0, 2)], SafeArrays.Shape(badRow.Pointer->Pointer));
            }
            Assert.False(BoolValue(Ok(Get(rsFirstBad, "EOF"))));
            Ok(Method(rsFirstBad, "Close"));
        }
        finally
        {
            Ok(Method(errDb, "Close"));
        }

        DatabaseObject orderDb = OpenDaoPath(orderPath, exclusive: false, readOnly: true, engine: eng);
        try
        {
            // r-par-1/order-ties-order-by-k call 6: Wave 159 Track 2 implemented ACE 16's >= 16-row quicksort order,
            // so GetRows(300) now succeeds with all 256 rows and advances EOF to true.
            SelectRecordsetObject rsOrder = Recover<SelectRecordsetObject>(Ok(Method(
                orderDb,
                "OpenRecordset",
                "SELECT ins FROM OT5 ORDER BY k",
                4)));
            using (OwnedVariant orderRows = TakeArray(Ok(Method(rsOrder, "GetRows", 300))))
            {
                Assert.Equal([(0, 1), (0, 256)], SafeArrays.Shape(orderRows.Pointer->Pointer));
            }
            Assert.True(BoolValue(Ok(Get(rsOrder, "EOF"))));
            Ok(Method(rsOrder, "Close"));
        }
        finally
        {
            Ok(Method(orderDb, "Close"));
        }
    }

    // -------------------------------------------------------------------------
    // Bundle A2 — DAO CreateQueryDef for PARAMETERS SELECT * WHERE and BigInt/DateTime2
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(".accdb", DbVersion120)]
    [InlineData(".mdb", DbVersion40)]
    public void BundleA2_DaoCreateQueryDef_ParametersSelectStarWhere_RoundTripsAndExecutes(string ext, int version)
    {
        // r-cplx-rebuild/create-rb-rich-accdb & create-rb-rich-mdb call 68
        string path = CreateSampleDatabase(ext, version);
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng);
        try
        {
            const string sql = "PARAMETERS pMin Currency; SELECT * FROM Parent WHERE Amount >= pMin;";
            QueryDefObject qd = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "QParam", sql)));
            Assert.Equal("PARAMETERS pMin Currency;\r\nSELECT *\r\nFROM Parent\r\nWHERE Amount >= pMin;\r\n", TextValue(Ok(Get(qd, "SQL"))));

            DispatchObject prms = Recover<DispatchObject>(Ok(Get(qd, "Parameters")));
            DispatchObject pMin = Item(prms, "pMin");
            Ok(Put(pMin, "Value", 150));
            SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(qd, "OpenRecordset", 4)));
            using (OwnedVariant rows = TakeArray(Ok(Method(rs, "GetRows", 10))))
            {
                Assert.Equal([(0, 3), (0, 1)], SafeArrays.Shape(rows.Pointer->Pointer));
                Assert.Equal(2, *(int*)&((NativeVariant*)SafeArrays.ElementPointer(rows.Pointer->Pointer, 0, 0))->Int64);
            }
            Ok(Method(rs, "Close"));
            Ok(Method(qd, "Close"));
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
    }

    [Fact]
    public void BundleA2_DaoCreateQueryDef_BigIntAndDateTime2_AdmittedOnAccdb_RefusedOnMdb()
    {
        // ACCDB: r-q47-bigint-expr-edges/bi-params-dao-querydef-accdb & r-q49-dt2-draftprops/dt2-params-dao-querydef-accdb
        string accdbPath = TempPath(".accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject accdb = CreateDaoDatabase(accdbPath, options: DbVersion120, engine: eng);
        try
        {
            Ok(Method(accdb, "Execute", "CREATE TABLE TBi (ID LONG CONSTRAINT PK_TBi PRIMARY KEY, B BIGINT)", 128));
            Ok(Method(accdb, "Execute", "CREATE TABLE TDt (ID LONG CONSTRAINT PK_TDt PRIMARY KEY, D DATETIME2)", 128));

            QueryDefObject qBi = Recover<QueryDefObject>(Ok(Method(
                accdb,
                "CreateQueryDef",
                "QBiSel",
                "PARAMETERS p BigInt; SELECT ID, B, p AS pv FROM TBi WHERE B = p ORDER BY ID;")));
            QueryDefObject qDt = Recover<QueryDefObject>(Ok(Method(
                accdb,
                "CreateQueryDef",
                "QDtSel",
                "PARAMETERS p DateTime2; SELECT ID, D, p AS pv FROM TDt WHERE D = p ORDER BY ID;")));
            QueryDefObject qAccdbPlain = Recover<QueryDefObject>(Ok(Method(accdb, "CreateQueryDef", "QPlainAccdb", "SELECT ID FROM TBi;")));
            AssertNotModelled(
                Put(qAccdbPlain, "SQL", "PARAMETERS p BigInt; SELECT ID FROM TBi WHERE B = p;"),
                "NotModelled.QueryDefSqlPutParameterType");
            AssertNotModelled(
                Put(qAccdbPlain, "SQL", "PARAMETERS p DateTime2; SELECT ID FROM TDt WHERE D = p;"),
                "NotModelled.QueryDefSqlPutParameterType");
            Ok(Method(qAccdbPlain, "Close"));
            Ok(Method(qBi, "Close"));
            Ok(Method(qDt, "Close"));
        }
        finally
        {
            Ok(Method(accdb, "Close"));
        }

        // MDB: PARAMETERS BigInt / DateTime2 stays refused by name on CreateQueryDef (NotModelled.QueryDefParameterTypeMdb)
        // and QueryDef.SQL put (NotModelled.QueryDefSqlPutParameterType).
        string mdbPath = CreateSampleDatabase(".mdb", DbVersion40);
        DatabaseObject mdb = OpenDaoPath(mdbPath, exclusive: false, readOnly: false, engine: eng);
        try
        {
            AssertNotModelled(
                Method(mdb, "CreateQueryDef", "QBiMdb", "PARAMETERS p BigInt; SELECT ID FROM Parent WHERE ID = p;"),
                "NotModelled.QueryDefParameterTypeMdb");
            AssertNotModelled(
                Method(mdb, "CreateQueryDef", "QDtMdb", "PARAMETERS p DateTime2; SELECT ID FROM Parent WHERE ID = p;"),
                "NotModelled.QueryDefParameterTypeMdb");

            QueryDefObject qPlain = Recover<QueryDefObject>(Ok(Method(mdb, "CreateQueryDef", "QPlain", "SELECT ID FROM Parent;")));
            AssertNotModelled(
                Put(qPlain, "SQL", "PARAMETERS p BigInt; SELECT ID FROM Parent WHERE ID = p;"),
                "NotModelled.QueryDefSqlPutParameterType");
            AssertNotModelled(
                Put(qPlain, "SQL", "PARAMETERS p DateTime2; SELECT ID FROM Parent WHERE ID = p;"),
                "NotModelled.QueryDefSqlPutParameterType");
            Ok(Method(qPlain, "Close"));
        }
        finally
        {
            Ok(Method(mdb, "Close"));
        }
    }

    // -------------------------------------------------------------------------
    // Bundle B3 — OLE DB & ODBC SharedReadOnly coexistence beside live DAO SharedReadWrite
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(".accdb", DbVersion120)]
    [InlineData(".mdb", DbVersion40)]
    public void BundleB3_OleDbAndOdbc_CoexistWithLiveDaoSharedReadWrite_AndRespectExclusive(string ext, int version)
    {
        string path = CreateSampleDatabase(ext, version);
        DBEngineObject eng = CreateDaoEngine(fresh: true);

        // 1. Live DAO SharedReadWrite handle (GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE)
        DatabaseObject daoRw = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng);
        try
        {
            // OLE DB initializes cleanly beside live DAO SharedReadWrite (previously failed with ReaderOnly FILE_SHARE_READ).
            int oleDbHr = TryInitializeOleDb(path, out nint dso);
            try
            {
                Assert.Equal(HResults.S_OK, oleDbHr);
                Assert.NotEqual(0, dso);
            }
            finally
            {
                if (dso != 0)
                {
                    ComRelease(dso);
                }
            }

            // OLE DB Mode=DB_MODE_SHARE_EXCLUSIVE (12) MUST still fail beside live DAO SharedReadWrite (Gate 4 F2a).
            int oleDbExclModeHr = TryInitializeOleDb(path, out nint exclModeDso, mode: OleDbConstants.DB_MODE_SHARE_EXCLUSIVE);
            if (exclModeDso != 0)
            {
                ComRelease(exclModeDso);
            }
            Assert.NotEqual(HResults.S_OK, oleDbExclModeHr);

            // ODBC connects cleanly beside live DAO SharedReadWrite, reads rows, and refuses uncoordinated writes (Gate 4 F2b).
            Assert.Equal(SQL_SUCCESS, TryConnectOdbc(path, out nint hEnv, out nint hDbc));
            try
            {
                nint hStmt = 0;
                Assert.Equal(SQL_SUCCESS, OdbcApi.SQLAllocHandle(SQL_HANDLE_STMT, hDbc, &hStmt));
                try
                {
                    const string query = "SELECT COUNT(*) FROM Parent";
                    fixed (char* pSql = query)
                    {
                        Assert.Equal(SQL_SUCCESS, OdbcApi.SQLExecDirectW(hStmt, (ushort*)pSql, query.Length));
                    }
                    Assert.Equal(SQL_SUCCESS, OdbcApi.SQLFetch(hStmt));
                    int count = 0;
                    nint indicator = 0;
                    Assert.Equal(SQL_SUCCESS, OdbcApi.SQLGetData(hStmt, 1, SQL_C_SLONG, &count, sizeof(int), &indicator));
                    Assert.Equal(2, count);
                }
                finally
                {
                    OdbcApi.SQLFreeHandle(SQL_HANDLE_STMT, hStmt);
                }

                nint hWriteStmt = 0;
                Assert.Equal(SQL_SUCCESS, OdbcApi.SQLAllocHandle(SQL_HANDLE_STMT, hDbc, &hWriteStmt));
                try
                {
                    const string insertSql = "INSERT INTO Parent (ID, Name, Amount) VALUES (99, 'OdbcBlocked', 1)";
                    fixed (char* pSql = insertSql)
                    {
                        Assert.Equal(SQL_ERROR, OdbcApi.SQLExecDirectW(hWriteStmt, (ushort*)pSql, insertSql.Length));
                    }
                }
                finally
                {
                    OdbcApi.SQLFreeHandle(SQL_HANDLE_STMT, hWriteStmt);
                }
            }
            finally
            {
                DisconnectAndFreeOdbc(hEnv, hDbc);
            }
        }
        finally
        {
            Ok(Method(daoRw, "Close"));
        }

        // 2. Live DAO Exclusive+ReadWrite handle (FILE_SHARE_NONE) blocks both OLE DB and ODBC.
        DatabaseObject daoExcl = OpenDaoPath(path, exclusive: true, readOnly: false, engine: eng);
        try
        {
            int oleDbExclHr = TryInitializeOleDb(path, out nint exclDso);
            if (exclDso != 0)
            {
                ComRelease(exclDso);
            }
            Assert.NotEqual(HResults.S_OK, oleDbExclHr);

            short odbcExclRc = TryConnectOdbc(path, out nint exclEnv, out nint exclDbc);
            DisconnectAndFreeOdbc(exclEnv, exclDbc);
            Assert.Equal(SQL_ERROR, odbcExclRc);
        }
        finally
        {
            Ok(Method(daoExcl, "Close"));
        }

        // 3. Live DAO Exclusive+ReadOnly handle (Admission.ReaderOnly) blocks writable OLE DB and writable ODBC via FileSessionPool (Gate 4 F2c).
        DatabaseObject daoExclRo = OpenDaoPath(path, exclusive: true, readOnly: true, engine: eng);
        try
        {
            int oleDbWrHr = TryInitializeOleDb(path, out nint wrDso, mode: OleDbConstants.DB_MODE_READWRITE);
            if (wrDso != 0)
            {
                ComRelease(wrDso);
            }
            Assert.NotEqual(HResults.S_OK, oleDbWrHr);

            short odbcWrRc = TryConnectOdbc(path, out nint wrEnv, out nint wrDbc);
            DisconnectAndFreeOdbc(wrEnv, wrDbc);
            Assert.Equal(SQL_ERROR, odbcWrRc);
        }
        finally
        {
            Ok(Method(daoExclRo, "Close"));
        }
    }

    // -------------------------------------------------------------------------
    // Bundle B4 (W128-F5) — CloseCommitSession drains non-commit PooledCloseObligations
    // -------------------------------------------------------------------------

    [Fact]
    public void BundleB4_CloseCommitSession_DrainsNonCommitObligationsWithoutRetainingCacheOrAdvancingCommitCounter()
    {
        string path = CreateSampleDatabase(".mdb", DbVersion40);
        DBEngineObject eng = CreateDaoEngine(fresh: true);

        WorkspacesObject workspaces = Recover<WorkspacesObject>(Ok(Get(eng, "Workspaces")));
        WorkspaceObject ws1 = Recover<WorkspaceObject>(Ok(Get(workspaces, "Item", 0)));
        WorkspaceObject ws2 = Recover<WorkspaceObject>(Ok(Method(eng, "CreateWorkspace", "W130Ws2", "Admin", "")));

        DatabaseObject db1 = Recover<DatabaseObject>(Ok(Method(ws1, "OpenDatabase", path, false, false)));
        DatabaseObject db2 = Recover<DatabaseObject>(Ok(Method(ws2, "OpenDatabase", path, false, false)));

        PageCache sharedCache = db1.Session.Cache;
        Assert.Same(sharedCache, db2.Session.Cache);

        // Seed a non-commit-only obligation on ws1 (Jet4MdbRollbackPending triggers HasPendingRollbackGuard and
        // PooledCloseObligations.HasWork, while NeedsCloseCommit remains false).
        var seed = new PooledCloseObligations { Jet4MdbRollbackPending = true };
        ws1.Transactions.AdoptCloseObligations(sharedCache, seed);
        Assert.True(ws1.Transactions.HasPendingRollbackGuard(sharedCache));
        Assert.False(ws1.Transactions.NeedsCloseCommit(sharedCache));

        uint commitCounterBefore = ReadPage0CommitCounter(path);

        // Close db1 first: transfers non-commit obligation to pooled.DeferredObligations (ws2 still open).
        Ok(Method(db1, "Close"));
        Assert.False(ws1.Transactions.HasPendingRollbackGuard(sharedCache));

        // Close db2 (last holder): CloseCommitSession adopts pooled.DeferredObligations onto surviving ws2,
        // sees NeedsCloseCommit == false, emits no commit, and MUST drain ws2 so sharedCache is not retained.
        Ok(Method(db2, "Close"));

        Assert.False(ws2.Transactions.HasPendingRollbackGuard(sharedCache));
        Assert.False(ws2.Transactions.NeedsCloseCommit(sharedCache));
        Assert.False(ws1.Transactions.HasPendingRollbackGuard(sharedCache));
        Assert.Equal(commitCounterBefore, ReadPage0CommitCounter(path));

        Ok(Method(ws2, "Close"));
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static uint ReadPage0CommitCounter(string dbPath)
    {
        using var fs = new FileStream(dbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        byte[] header = new byte[128];
        int read = fs.Read(header, 0, header.Length);
        Assert.True(read >= 0x66);
        return BitConverter.ToUInt32(header, 0x62);
    }

    private static int TryInitializeOleDb(string dbPath, out nint dataSourceOut, int? mode = null)
    {
        dataSourceOut = 0;
        Guid clsid = OleDbDataSourceObject.OwnClsid;
        Guid iidCf = ComIids.IClassFactory;
        nint cf = 0;
        delegate* unmanaged<Guid*, Guid*, nint*, int> getClassObject = &Exports.DllGetClassObject;
        int hr = getClassObject(&clsid, &iidCf, &cf);
        if (hr != HResults.S_OK)
        {
            return hr;
        }
        try
        {
            nint dso = 0;
            Guid iidInit = OleDbIids.IDBInitialize;
            delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int> createInst =
                *(delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>*)((*(nint*)cf) + 3 * sizeof(nint));
            hr = createInst(cf, 0, &iidInit, &dso);
            if (hr != HResults.S_OK)
            {
                return hr;
            }
            dataSourceOut = dso;

            nint props = 0;
            Guid iidProps = OleDbIids.IDBProperties;
            delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int> qi =
                *(delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>*)((*(nint*)dso) + 0 * sizeof(nint));
            hr = qi(dso, &iidProps, &props);
            if (hr != HResults.S_OK)
            {
                return hr;
            }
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
                        delegate* unmanaged[Stdcall]<nint, uint, DbPropSet*, int> setProps =
                            *(delegate* unmanaged[Stdcall]<nint, uint, DbPropSet*, int>*)((*(nint*)props) + 5 * sizeof(nint));
                        hr = setProps(props, 1, &set);
                        if (hr != HResults.S_OK)
                        {
                            return hr;
                        }
                    }
                }
                finally
                {
                    fixed (DbProp* pProps = propArr)
                    {
                        for (int i = 0; i < propArr.Length; i++)
                        {
                            OleDbTaskMem.ClearVariant(&pProps[i].Value);
                        }
                    }
                }
            }
            finally
            {
                ComRelease(props);
            }

            delegate* unmanaged[Stdcall]<nint, int> initialize =
                *(delegate* unmanaged[Stdcall]<nint, int>*)((*(nint*)dso) + 3 * sizeof(nint));
            return initialize(dso);
        }
        finally
        {
            ComRelease(cf);
        }
    }

    private static void ComRelease(nint punk)
    {
        delegate* unmanaged[Stdcall]<nint, uint> release =
            *(delegate* unmanaged[Stdcall]<nint, uint>*)((*(nint*)punk) + 2 * sizeof(nint));
        _ = release(punk);
    }

    private static short TryConnectOdbc(string dbPath, out nint hEnv, out nint hDbc)
    {
        nint env = 0;
        nint dbc = 0;
        Assert.Equal(SQL_SUCCESS, OdbcApi.SQLAllocHandle(SQL_HANDLE_ENV, SQL_NULL_HANDLE, &env));
        Assert.Equal(SQL_SUCCESS, OdbcApi.SQLSetEnvAttr(env, SQL_ATTR_ODBC_VERSION, (void*)(nuint)SQL_OV_ODBC3_80, 0));
        Assert.Equal(SQL_SUCCESS, OdbcApi.SQLAllocHandle(SQL_HANDLE_DBC, env, &dbc));
        hEnv = env;
        hDbc = dbc;

        string connStr = $"Driver={{Microsoft Access Driver (*.mdb, *.accdb)}};DBQ={dbPath};";
        fixed (char* pIn = connStr)
        {
            ushort* pOut = stackalloc ushort[512];
            short outLen = 0;
            return OdbcApi.SQLDriverConnectW(dbc, 0, (ushort*)pIn, (short)connStr.Length, pOut, 512, &outLen, SQL_DRIVER_NOPROMPT);
        }
    }

    private static void DisconnectAndFreeOdbc(nint hEnv, nint hDbc)
    {
        if (hDbc != 0)
        {
            _ = OdbcApi.SQLDisconnect(hDbc);
            _ = OdbcApi.SQLFreeHandle(SQL_HANDLE_DBC, hDbc);
        }
        if (hEnv != 0)
        {
            _ = OdbcApi.SQLFreeHandle(SQL_HANDLE_ENV, hEnv);
        }
    }
}
