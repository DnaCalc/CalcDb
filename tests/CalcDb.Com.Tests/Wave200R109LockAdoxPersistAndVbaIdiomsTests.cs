using System.Runtime.InteropServices;

using AdoCommandObject = CalcDb.Com.Ado.CommandObject;
using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using AdoxCatalogObject = CalcDb.Com.Ado.AdoxCatalogObject;
using AdoxKeyObject = CalcDb.Com.Ado.AdoxKeyObject;
using AdoxTableObject = CalcDb.Com.Ado.AdoxTableObject;
using CalcDb.Com.Activation;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Storage.Windows;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 200 Track 2 (<c>R-LOCK-1..4</c>, <c>R-ADO-1</c>, <c>R-DAO-1</c>, <c>W-09</c>, <c>W-12</c>):
/// Replays both sealed <c>r-q109-ready-gate</c> records across ACCDB (<c>dbVersion120=128</c>) and Jet 4 MDB (<c>dbVersion40=64</c>):
/// <list type="bullet">
///   <item><c>evidence/r-q109-ready-gate/lock-xproc-v12-and-adox-persist-edges-accdb-mdb</c> (<c>8efbd67ea8.a1</c>):
///     Part A v1.2 locking matrix (<c>.laccdb</c>/<c>.ldb</c> 64B -&gt; 128B -&gt; deleted; exclusive <c>3045</c>;
///     shared vs exclusive <c>3704</c> ACCDB / <c>3045</c> MDB; <c>dbDenyWrite</c>/<c>dbDenyRead</c> <c>3262</c>;
///     <c>dbPessimistic</c> <c>3260</c> vs <c>dbOptimistic</c> <c>3197</c>; <c>BeginTrans</c>/<c>CommitTrans</c>/<c>Idle(8)</c>;
///     DAO shared RW vs ADO <c>Mode=12/8/4/3</c>) and Part B <c>ADOX.Catalog</c> + <c>MSPersist</c> ADTG/XML 10-type round-trip.</item>
///   <item><c>evidence/r-q109-ready-gate/vba-dao-ado-idioms-and-recordcount-matrix-accdb-mdb</c> (<c>765275189b.a1</c>):
///     Part C real-world VBA DAO/ADO idioms (parameterized <c>QueryDef</c> Snapshot + chunked <c>GetRows(2)</c>,
///     <c>FindFirst/Next/Prev/Last</c> + <c>Clone</c>/<c>Bookmark</c>, <c>Filter</c>+<c>Sort</c>-&gt;<c>OpenRecordset</c>,
///     <c>BeginTrans</c>/<c>CancelUpdate</c>/<c>CommitTrans</c>/<c>Rollback</c>, ADO <c>Command</c>+<c>CreateParameter</c>+<c>GetString</c>,
///     and Server Keyset <c>adLockOptimistic</c> insert + read loop).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave200R109LockAdoxPersistAndVbaIdiomsTests : ComManagedTestBase
{
    private const int DbFailOnError = 128;
    private readonly List<nint> _adoxHeld = [];

    private AdoxCatalogObject CreateAdoxCatalog()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoxCatalogObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        _adoxHeld.Add(ptr);
        return ComObject.Recover<AdoxCatalogObject>(ptr);
    }

    private AdoxTableObject CreateAdoxTable()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoxTableObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        _adoxHeld.Add(ptr);
        return ComObject.Recover<AdoxTableObject>(ptr);
    }

    private AdoxKeyObject CreateAdoxKey()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoxKeyObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        _adoxHeld.Add(ptr);
        return ComObject.Recover<AdoxKeyObject>(ptr);
    }

    public override void Dispose()
    {
        for (int i = _adoxHeld.Count - 1; i >= 0; i--)
        {
            Marshal.Release(_adoxHeld[i]);
        }
        _adoxHeld.Clear();
        base.Dispose();
    }

    private static nint AllocCurrencyVariant(decimal amount)
    {
        var cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        cell->Vt = (ushort)VarType.Currency;
        cell->Int64 = decimal.ToOACurrency(amount);
        return (nint)cell;
    }

    private static nint AllocDateVariant(double oaDate)
    {
        var cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        cell->Vt = (ushort)VarType.Date;
        cell->Double = oaDate;
        return (nint)cell;
    }

    private static void FreeSingleVariant(nint cell)
    {
        NativeMemory.Free((void*)cell);
    }

    private CallResult PutRawVariant(DispatchObject target, string member, nint variantCell)
    {
        MemberDecl decl = target.Declaration.Member(member, InvokeKind.PropertyPut);
        return target.Run(decl, [variantCell]);
    }

    private static NativeVariant ReadRawVariant(CallResult result, Action<NativeVariant> inspect)
    {
        Assert.True(result.Failure is null, result.Failure?.Description);
        try
        {
            NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
            inspect(v);
            return v;
        }
        finally
        {
            result.ReleaseUntaken();
        }
    }

    private static byte[] ExtractSafeArrayBytes(in NativeVariant variant)
    {
        Assert.Equal((ushort)(VarType.Array | VarType.UI1), variant.Vt);
        Assert.NotEqual(0, variant.Pointer);
        Assert.Equal(0, SafeArrayGetLBound(variant.Pointer, 1, out int lb));
        Assert.Equal(0, SafeArrayGetUBound(variant.Pointer, 1, out int ub));
        int len = ub - lb + 1;
        byte[] result = new byte[len];
        Assert.Equal(0, SafeArrayAccessData(variant.Pointer, out nint data));
        try
        {
            Marshal.Copy(data, result, 0, len);
        }
        finally
        {
            _ = SafeArrayUnaccessData(variant.Pointer);
        }
        return result;
    }

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayGetLBound(nint psa, uint dim, out int lBound);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayGetUBound(nint psa, uint dim, out int uBound);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayAccessData(nint psa, out nint data);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayUnaccessData(nint psa);

    // -------------------------------------------------------------------------
    // Part A: v1.2 Multi-User Locking & DAO vs ADO Mode Matrix (8efbd67ea8.a1)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(".accdb", DbVersion120, ".laccdb", 3704)]
    [InlineData(".mdb", DbVersion40, ".ldb", 3045)]
    public void PartA_v12_locking_matrix_and_dao_vs_ado_modes_match_8efbd67ea8(
        string ext,
        int dbVersion,
        string lockExt,
        int expectedSharedVsExclDaoErr)
    {
        // evidence/r-q109-ready-gate/lock-xproc-v12-and-adox-persist-edges-accdb-mdb (8efbd67ea8.a1 Part A):
        string dir = CreateTempDir("calcdb-w200-parta-");
        string path = Path.Combine(dir, "q109-p3" + ext);
        string lockPath = Path.ChangeExtension(path, lockExt);

        DBEngineObject engA = CreateDaoEngine(fresh: true);
        DBEngineObject engB = CreateDaoEngine(fresh: true);
        Ok(Method(engA, "SetOption", 58, "Yes"));
        Ok(Method(engA, "SetOption", 59, "Yes"));
        Ok(Method(engB, "SetOption", 58, "Yes"));
        Ok(Method(engB, "SetOption", 59, "Yes"));
        // Short retry delay for fast deterministic unit execution while preserving conflict semantics.
        Ok(Method(engA, "SetOption", 57, 1));
        Ok(Method(engA, "SetOption", 63, 5));
        Ok(Method(engB, "SetOption", 57, 1));
        Ok(Method(engB, "SetOption", 63, 5));

        DatabaseObject initDb = CreateDaoDatabase(path, dbVersion, engine: engA);
        Ok(Method(initDb, "Execute", "CREATE TABLE TL (ID LONG CONSTRAINT PK_TL PRIMARY KEY, V LONG, Tag TEXT(10))", DbFailOnError));
        Ok(Method(initDb, "Execute", "INSERT INTO TL VALUES (1, 10, 'r1')", DbFailOnError));
        Ok(Method(initDb, "Execute", "INSERT INTO TL VALUES (2, 20, 'r2')", DbFailOnError));
        Ok(Method(initDb, "Close"));

        // S1: 1-user (64B) -> 2-user (128B) -> deleted after both close.
        DatabaseObject a1 = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engA);
        Assert.True(File.Exists(lockPath));
        Assert.Equal(64L, new FileInfo(lockPath).Length);

        DatabaseObject b1 = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engB);
        Assert.Equal(128L, new FileInfo(lockPath).Length);

        Ok(Method(b1, "Close"));
        Assert.True(File.Exists(lockPath));
        Ok(Method(a1, "Close"));
        Assert.False(File.Exists(lockPath));

        // S2: A exclusive RW -> B shared RW, shared RO, exclusive RW all fail DAO 3045 (0x800A0BE5).
        DatabaseObject aEx = OpenDaoPath(path, exclusive: true, readOnly: false, engine: engA);
        Assert.Equal(3045, Fail(Method(engB, "OpenDatabase", path, false, false)).Number);
        Assert.Equal(3045, Fail(Method(engB, "OpenDatabase", path, false, true)).Number);
        Assert.Equal(3045, Fail(Method(engB, "OpenDatabase", path, true, false)).Number);
        Ok(Method(aEx, "Close"));

        // S3: A shared RW + open table TL -> B OpenDatabase(excl=true) fails 3704 (ACCDB) / 3045 (MDB),
        // and B OpenRecordset("TL", dbOpenTable=1, dbDenyWrite=1 / dbDenyRead=2) fails 3262.
        DatabaseObject a2 = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engA);
        DispatchObject aHold = Recover<DispatchObject>(Ok(Method(a2, "OpenRecordset", "TL", DbOpenTable)));

        Failure exclFail = Fail(Method(engB, "OpenDatabase", path, true, false));
        Assert.Equal(expectedSharedVsExclDaoErr, exclFail.Number);

        DatabaseObject b2 = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engB);
        Assert.Equal(3262, Fail(Method(b2, "OpenRecordset", "TL", DbOpenTable, 1)).Number); // dbDenyWrite
        Assert.Equal(3262, Fail(Method(b2, "OpenRecordset", "TL", DbOpenTable, 2)).Number); // dbDenyRead
        Ok(Method(b2, "Close"));
        Ok(Method(aHold, "Close"));

        // S4: dbPessimistic (LockEdits=True, 3260).
        DispatchObject aPess = Recover<DispatchObject>(Ok(Method(a2, "OpenRecordset", "SELECT ID, V FROM TL ORDER BY ID", DbOpenDynaset, 0, 2)));
        Assert.True(BoolValue(Ok(Get(aPess, "LockEdits"))));
        DispatchObject aPessV = Item(Recover<DispatchObject>(Ok(Get(aPess, "Fields"))), "V");
        Ok(Method(aPess, "Edit"));
        Ok(Put(aPessV, "Value", 11));

        DatabaseObject b3 = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engB);
        DispatchObject bPess = Recover<DispatchObject>(Ok(Method(b3, "OpenRecordset", "SELECT ID, V FROM TL ORDER BY ID", DbOpenDynaset, 0, 2)));
        Assert.True(BoolValue(Ok(Get(bPess, "LockEdits"))));
        Assert.Equal(3260, Fail(Method(bPess, "Edit")).Number);
        Ok(Method(bPess, "Close"));
        Ok(Method(aPess, "Update"));
        Ok(Method(aPess, "Close"));

        // S5: dbOptimistic (LockEdits=False, 3197 on stale update, CancelUpdate succeeds).
        DispatchObject aOpt = Recover<DispatchObject>(Ok(Method(a2, "OpenRecordset", "SELECT ID, V FROM TL ORDER BY ID", DbOpenDynaset, 0, 3)));
        Assert.False(BoolValue(Ok(Get(aOpt, "LockEdits"))));
        DispatchObject aOptV = Item(Recover<DispatchObject>(Ok(Get(aOpt, "Fields"))), "V");
        Ok(Method(aOpt, "Edit"));
        Ok(Put(aOptV, "Value", 12));

        DispatchObject bOpt = Recover<DispatchObject>(Ok(Method(b3, "OpenRecordset", "SELECT ID, V FROM TL ORDER BY ID", DbOpenDynaset, 0, 3)));
        DispatchObject bOptV = Item(Recover<DispatchObject>(Ok(Get(bOpt, "Fields"))), "V");
        Ok(Method(bOpt, "Edit"));
        Ok(Put(bOptV, "Value", 19));
        Ok(Method(bOpt, "Update"));
        Ok(Method(bOpt, "Close"));

        Assert.Equal(3197, Fail(Method(aOpt, "Update")).Number);
        Ok(Method(aOpt, "CancelUpdate"));
        Ok(Method(aOpt, "Close"));

        // S6: BeginTrans uncommitted UPDATE isolation -> Idle(8) sees 20 -> CommitTrans -> Idle(8) sees 55.
        DispatchObject wsA = Item(Recover<DispatchObject>(Ok(Get(engA, "Workspaces"))), 0);
        Ok(Method(wsA, "BeginTrans"));
        Ok(Method(a2, "Execute", "UPDATE TL SET V = 55 WHERE ID = 2", DbFailOnError));

        Ok(Method(engB, "Idle", 8));
        DispatchObject bTx1 = Recover<DispatchObject>(Ok(Method(b3, "OpenRecordset", "SELECT V FROM TL WHERE ID = 2", DbOpenSnapshot)));
        Assert.Equal(20, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(bTx1, "Fields"))), "V"), "Value"))));
        Ok(Method(bTx1, "Close"));

        Ok(Method(wsA, "CommitTrans"));
        Ok(Method(engB, "Idle", 8));
        DispatchObject bTx2 = Recover<DispatchObject>(Ok(Method(b3, "OpenRecordset", "SELECT V FROM TL WHERE ID = 2", DbOpenSnapshot)));
        Assert.Equal(55, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(bTx2, "Fields"))), "V"), "Value"))));
        Ok(Method(bTx2, "Close"));
        Ok(Method(b3, "Close"));

        // S7: DAO shared RW held by A vs ADO Connection Mode=12, Mode=4, Mode=8, Mode=3.
        foreach (int denyMode in new[] { 12, 8 })
        {
            AdoConnectionObject cnDeny = CreateAdoConnection();
            Ok(Put(cnDeny, "Provider", AceProvider));
            DispatchObject props = Recover<DispatchObject>(Ok(Get(cnDeny, "Properties")));
            Ok(Put(Item(props, "Data Source"), "Value", path));
            Ok(Put(cnDeny, "Mode", denyMode));
            Failure f = Fail(Method(cnDeny, "Open"));
            Assert.Equal(unchecked((int)0x80004005), f.Scode);
            Assert.Equal(5003045, f.HelpContext);
            Assert.Equal(AceErrorSource, f.Source);
            if (dbVersion == DbVersion120)
            {
                Assert.Contains("already opened by user", f.Description, StringComparison.Ordinal);
            }
            else
            {
                Assert.Equal("Could not use ''; file already in use.", f.Description);
            }
            Assert.Equal(0, Int32Value(Ok(Get(cnDeny, "State"))));
        }

        // Mode=4 (adModeShareDenyRead) -> 0x80040E21 Provider Multiple-step error.
        {
            AdoConnectionObject cn4 = CreateAdoConnection();
            Ok(Put(cn4, "Provider", AceProvider));
            DispatchObject props = Recover<DispatchObject>(Ok(Get(cn4, "Properties")));
            Ok(Put(Item(props, "Data Source"), "Value", path));
            Ok(Put(cn4, "Mode", 4));
            Failure f4 = Fail(Method(cn4, "Open"));
            Assert.Equal(unchecked((int)0x80040E21), f4.Scode);
            Assert.Equal("Provider", f4.Source);
            Assert.Equal(1240640, f4.HelpContext);
            Assert.Equal(0, Int32Value(Ok(Get(cn4, "State"))));
        }

        // Mode=3 (adModeReadWrite) -> opens cleanly and reads [(1, 19), (2, 55)].
        {
            AdoConnectionObject cn3 = OpenAceConnection(path, mode: 3);
            DispatchObject rs = Recover<DispatchObject>(Ok(Method(cn3, "Execute", "SELECT ID, V FROM TL ORDER BY ID")));
            var rows = new List<(int Id, int V)>();
            DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
            while (!BoolValue(Ok(Get(rs, "EOF"))))
            {
                rows.Add((Int32Value(Ok(Get(Item(flds, "ID"), "Value"))), Int32Value(Ok(Get(Item(flds, "V"), "Value")))));
                Ok(Method(rs, "MoveNext"));
            }
            Assert.Equal([(1, 19), (2, 55)], rows);
            Ok(Method(rs, "Close"));
            Ok(Method(cn3, "Close"));
        }

        Ok(Method(a2, "Close"));

        // Cross-process OS sharing violation path (outside FileSessionPool) for ADO Mode=12 and Mode=8:
        // simulates an external process holding SharedReadWrite + .laccdb/.ldb slot.
        OpenResult extOpen = WindowsFile.Open(path, Admission.SharedReadWrite);
        Assert.True(extOpen.Succeeded);
        using (WindowsFile extFile = extOpen.File!)
        using (LockFile extLock = LockFile.Join(path, "EXT-HOST", "admin", out _)!)
        {
            foreach (int denyMode in new[] { 12, 8 })
            {
                AdoConnectionObject cnExt = CreateAdoConnection();
                Ok(Put(cnExt, "Provider", AceProvider));
                DispatchObject props = Recover<DispatchObject>(Ok(Get(cnExt, "Properties")));
                Ok(Put(Item(props, "Data Source"), "Value", path));
                Ok(Put(cnExt, "Mode", denyMode));
                Failure f = Fail(Method(cnExt, "Open"));
                Assert.Equal(unchecked((int)0x80004005), f.Scode);
                Assert.Equal(5003045, f.HelpContext);
                Assert.Equal(AceErrorSource, f.Source);
                if (dbVersion == DbVersion120)
                {
                    Assert.Contains("user 'admin' on machine 'EXT-HOST'", f.Description, StringComparison.Ordinal);
                }
                else
                {
                    Assert.Equal("Could not use ''; file already in use.", f.Description);
                }
            }
        }

        // Negative boundary: Mode=8 on an unheld file is not recorded and stays refused by name.
        {
            AdoConnectionObject cnUnheld8 = CreateAdoConnection();
            Ok(Put(cnUnheld8, "Provider", AceProvider));
            DispatchObject props = Recover<DispatchObject>(Ok(Get(cnUnheld8, "Properties")));
            Ok(Put(Item(props, "Data Source"), "Value", path));
            Ok(Put(cnUnheld8, "Mode", 8));
            Failure fUnheld = Fail(Method(cnUnheld8, "Open"));
            Assert.Equal(FailureKind.NotModelled, fUnheld.Kind);
            Assert.StartsWith("NotModelled.AdoModeShareDenyWriteUnheld:", fUnheld.Description, StringComparison.Ordinal);
        }
    }

    // -------------------------------------------------------------------------
    // Part B: ADOX.Catalog Enumeration, PK+FK Tables.Append, & MSPersist 10-Type Round-Trip
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(".accdb", DbVersion120, 8)]
    [InlineData(".mdb", DbVersion40, 7)]
    public void PartB_adox_enumeration_pk_fk_append_and_mspersist_10_types_match_8efbd67ea8(
        string ext,
        int dbVersion,
        int expectedTableCount)
    {
        // evidence/r-q109-ready-gate/lock-xproc-v12-and-adox-persist-edges-accdb-mdb (8efbd67ea8.a1 Part B):
        string dir = CreateTempDir("calcdb-w200-partb-");
        string path = Path.Combine(dir, "q109-p3-adox" + ext);
        string adtgPath = Path.Combine(dir, "q109-rich.adtg");
        string xmlPath = Path.Combine(dir, "q109-rich.xml");

        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = CreateDaoDatabase(path, dbVersion, engine: eng);
        Ok(Method(db, "Execute", "CREATE TABLE Parent (PID LONG CONSTRAINT PK_Parent PRIMARY KEY, Label TEXT(30))", DbFailOnError));
        Ok(Method(db, "Execute", "INSERT INTO Parent VALUES (1, 'P1')", DbFailOnError));
        Ok(Method(db, "CreateQueryDef", "vParent", "SELECT PID, Label FROM Parent"));
        Ok(Method(db, "CreateQueryDef", "pParentById", "PARAMETERS pId LONG; SELECT PID, Label FROM Parent WHERE PID = pId"));
        Ok(Method(db, "Close"));

        AdoConnectionObject cn = OpenAceConnection(path);
        Ok(Method(cn, "Execute",
            "CREATE TABLE Rich (ID LONG CONSTRAINT PK_Rich PRIMARY KEY, Dbl DOUBLE, Cur CURRENCY, DecCol DECIMAL(10, 2), Dt DATETIME, Bln YESNO, Txt TEXT(30), Mem MEMO, Gid GUID, Bin VARBINARY(16))"));

        // Insert row 1 (all 10 rich types) and row 2 (ID=2, Bln=False, 8 Nulls) via server Keyset adLockOptimistic.
        AdoRecordsetObject rw = CreateAdoRecordset();
        Ok(Put(rw, "CursorLocation", 2));
        Ok(Method(rw, "Open", "SELECT ID, Dbl, Cur, DecCol, Dt, Bln, Txt, Mem, Gid, Bin FROM Rich", cn, 1, 3, 1));
        DispatchObject rwf = Recover<DispatchObject>(Ok(Get(rw, "Fields")));
        Ok(Method(rw, "AddNew"));
        Ok(Put(Item(rwf, "ID"), "Value", 1));
        Ok(Put(Item(rwf, "Dbl"), "Value", 3.25));
        nint cyCell = AllocCurrencyVariant(12.34m);
        nint dtCell = AllocDateVariant(46023.0);
        try
        {
            Ok(PutRawVariant(Item(rwf, "Cur"), "Value", cyCell));
            Ok(Put(Item(rwf, "DecCol"), "Value", "12345.67"));
            Ok(PutRawVariant(Item(rwf, "Dt"), "Value", dtCell));
        }
        finally
        {
            FreeSingleVariant(cyCell);
            FreeSingleVariant(dtCell);
        }
        Ok(Put(Item(rwf, "Bln"), "Value", true));
        Ok(Put(Item(rwf, "Txt"), "Value", "hello"));
        Ok(Put(Item(rwf, "Mem"), "Value", "memo payload"));
        Ok(Put(Item(rwf, "Gid"), "Value", "{11223344-5566-7788-99AA-BBCCDDEEFF00}"));
        Ok(Put(Item(rwf, "Bin"), "Value", new byte[] { 0x01, 0x02, 0x03, 0x04 }));
        Ok(Method(rw, "Update"));

        Ok(Method(rw, "AddNew"));
        Ok(Put(Item(rwf, "ID"), "Value", 2));
        Ok(Put(Item(rwf, "Bln"), "Value", false));
        Ok(Method(rw, "Update"));
        Ok(Method(rw, "Close"));

        // ADOX.Catalog enumeration: Tables, Columns, Indexes, Keys, Views, Procedures.
        AdoxCatalogObject cat = CreateAdoxCatalog();
        Ok(PutRef(cat, "ActiveConnection", cn));
        DispatchObject tbs = Recover<DispatchObject>(Ok(Get(cat, "Tables")));
        Assert.Equal(expectedTableCount, Int32Value(Ok(Get(tbs, "Count"))));

        DispatchObject tRich = Item(tbs, "Rich");
        DispatchObject rCols = Recover<DispatchObject>(Ok(Get(tRich, "Columns")));
        Assert.Equal(10, Int32Value(Ok(Get(rCols, "Count"))));
        (string Name, int Type, int DefinedSize, int Attrs)[] expectedCols =
        [
            ("Bin", 204, 16, 2),
            ("Bln", 11, 2, 1),
            ("Cur", 6, 0, 3),
            ("Dbl", 5, 0, 3),
            ("DecCol", 131, 0, 3),
            ("Dt", 7, 0, 3),
            ("Gid", 72, 0, 3),
            ("ID", 3, 0, 3),
            ("Mem", 203, 0, 2),
            ("Txt", 202, 30, 2),
        ];
        for (int i = 0; i < expectedCols.Length; i++)
        {
            DispatchObject col = Item(rCols, i);
            Assert.Equal(expectedCols[i].Name, TextValue(Ok(Get(col, "Name"))));
            Assert.Equal(expectedCols[i].Type, Int32Value(Ok(Get(col, "Type"))));
            Assert.Equal(expectedCols[i].DefinedSize, Int32Value(Ok(Get(col, "DefinedSize"))));
            Assert.Equal(expectedCols[i].Attrs, Int32Value(Ok(Get(col, "Attributes"))));
            DispatchObject colProps = Recover<DispatchObject>(Ok(Get(col, "Properties")));
            Assert.Equal(15, Int32Value(Ok(Get(colProps, "Count"))));
        }

        DispatchObject rIdxs = Recover<DispatchObject>(Ok(Get(tRich, "Indexes")));
        Assert.Equal(1, Int32Value(Ok(Get(rIdxs, "Count"))));
        DispatchObject rIdx = Item(rIdxs, 0);
        Assert.Equal("PK_Rich", TextValue(Ok(Get(rIdx, "Name"))));
        Assert.True(BoolValue(Ok(Get(rIdx, "PrimaryKey"))));
        Assert.True(BoolValue(Ok(Get(rIdx, "Unique"))));

        DispatchObject rKeys = Recover<DispatchObject>(Ok(Get(tRich, "Keys")));
        Assert.Equal(1, Int32Value(Ok(Get(rKeys, "Count"))));
        DispatchObject rKey = Item(rKeys, 0);
        Assert.Equal("PK_Rich", TextValue(Ok(Get(rKey, "Name"))));
        Assert.Equal(1, Int32Value(Ok(Get(rKey, "Type"))));
        // evidence/r-q109-ready-gate/lock-xproc-v12-and-adox-persist-edges-accdb-mdb (8efbd67ea8.a1 calls 238[0].2, 383[0].2):
        // ADOX.Key.RelatedTable on PK_Rich returns VT_BSTR with a null BSTR pointer (bstrVal == 0), not an allocated "".
        ReadRawVariant(Get(rKey, "RelatedTable"), v =>
        {
            Assert.Equal((ushort)VarType.Bstr, v.Vt);
            Assert.Equal(0, v.Pointer);
        });

        DispatchObject views = Recover<DispatchObject>(Ok(Get(cat, "Views")));
        Assert.Equal(1, Int32Value(Ok(Get(views, "Count"))));
        Assert.Equal("vParent", TextValue(Ok(Get(Item(views, 0), "Name"))));

        DispatchObject procs = Recover<DispatchObject>(Ok(Get(cat, "Procedures")));
        Assert.Equal(1, Int32Value(Ok(Get(procs, "Count"))));
        Assert.Equal("pParentById", TextValue(Ok(Get(Item(procs, 0), "Name"))));

        // ADOX.Table + ADOX.Key PK + FK creation (ChildAx) -> Tables.Append on ACCDB & Jet 4 MDB.
        AdoxTableObject child = CreateAdoxTable();
        Ok(Put(child, "Name", "ChildAx"));
        Ok(PutRef(child, "ParentCatalog", cat));
        DispatchObject childCols = Recover<DispatchObject>(Ok(Get(child, "Columns")));
        Ok(Method(childCols, "Append", "CID", 3));
        Ok(Method(childCols, "Append", "PID", 3));
        Ok(Method(childCols, "Append", "Note", 202, 20));

        DispatchObject childKeys = Recover<DispatchObject>(Ok(Get(child, "Keys")));
        AdoxKeyObject pk = CreateAdoxKey();
        Ok(Put(pk, "Name", "PK_ChildAx"));
        Ok(Put(pk, "Type", 1));
        Ok(Method(Recover<DispatchObject>(Ok(Get(pk, "Columns"))), "Append", "CID"));
        Ok(Method(childKeys, "Append", pk));

        AdoxKeyObject fk = CreateAdoxKey();
        Ok(Put(fk, "Name", "FK_ChildAx_Parent"));
        Ok(Put(fk, "Type", 2));
        Ok(Put(fk, "RelatedTable", "Parent"));
        DispatchObject fkCols = Recover<DispatchObject>(Ok(Get(fk, "Columns")));
        Ok(Method(fkCols, "Append", "PID"));
        Ok(Put(Item(fkCols, "PID"), "RelatedColumn", "PID"));
        Ok(Method(childKeys, "Append", fk));

        Ok(Method(tbs, "Append", child));

        // Verify ChildAx is live with enforced PK (duplicate CID=10 fails) and FK (valid PID=1 succeeds; missing PID=999 fails).
        Ok(Method(cn, "Execute", "INSERT INTO ChildAx VALUES (10, 1, 'ok')"));
        Assert.True(Method(cn, "Execute", "INSERT INTO ChildAx VALUES (10, 1, 'dup')").Failure is not null);
        Assert.True(Method(cn, "Execute", "INSERT INTO ChildAx VALUES (11, 999, 'bad')").Failure is not null);

        // Verify refreshed ADOX.Tables sees ChildAx with PK+FK Keys and Indexes enumerated (86a16034a8.a1).
        Ok(Method(tbs, "Refresh"));
        DispatchObject tChild = Item(tbs, "ChildAx");
        Assert.Equal("ChildAx", TextValue(Ok(Get(tChild, "Name"))));
        DispatchObject tChildKeys = Recover<DispatchObject>(Ok(Get(tChild, "Keys")));
        Assert.Equal(2, Int32Value(Ok(Get(tChildKeys, "Count"))));
        Assert.Equal("PK_ChildAx", TextValue(Ok(Get(Item(tChildKeys, 0), "Name"))));
        Assert.Equal(1, Int32Value(Ok(Get(Item(tChildKeys, 0), "Type"))));
        Assert.Equal("FK_ChildAx_Parent", TextValue(Ok(Get(Item(tChildKeys, 1), "Name"))));
        Assert.Equal(2, Int32Value(Ok(Get(Item(tChildKeys, 1), "Type"))));
        Assert.Equal("Parent", TextValue(Ok(Get(Item(tChildKeys, 1), "RelatedTable"))));
        DispatchObject tChildIdx = Recover<DispatchObject>(Ok(Get(tChild, "Indexes")));
        Assert.Equal(2, Int32Value(Ok(Get(tChildIdx, "Count"))));
        Assert.Equal("PK_ChildAx", TextValue(Ok(Get(Item(tChildIdx, 0), "Name"))));
        Assert.True(BoolValue(Ok(Get(Item(tChildIdx, 0), "PrimaryKey"))));
        Assert.Equal("FK_ChildAx_Parent", TextValue(Ok(Get(Item(tChildIdx, 1), "Name"))));
        Assert.False(BoolValue(Ok(Get(Item(tChildIdx, 1), "PrimaryKey"))));

        // MSPersist Save (adPersistADTG=0 and adPersistXML=1) + adCmdFile reopen across all 10 rich types.
        AdoRecordsetObject rsSave = CreateAdoRecordset();
        Ok(Put(rsSave, "CursorLocation", 3));
        Ok(Method(rsSave, "Open", "SELECT ID, Dbl, Cur, DecCol, Dt, Bln, Txt, Mem, Gid, Bin FROM Rich ORDER BY ID", cn, 3, 1, 1));
        Ok(Method(rsSave, "Save", adtgPath, 0));
        Ok(Method(rsSave, "Save", xmlPath, 1));
        Ok(Method(rsSave, "Close"));
        Ok(Method(cn, "Close"));

        foreach (string persistedPath in new[] { adtgPath, xmlPath })
        {
            AdoRecordsetObject reopened = CreateAdoRecordset();
            Ok(Method(reopened, "Open", persistedPath, Missing(), 3, 1, 256));
            Assert.Equal(2, Int32Value(Ok(Get(reopened, "RecordCount"))));
            DispatchObject flds = Recover<DispatchObject>(Ok(Get(reopened, "Fields")));
            Assert.Equal(10, Int32Value(Ok(Get(flds, "Count"))));

            // Row 1
            Assert.False(BoolValue(Ok(Get(reopened, "EOF"))));
            Assert.Equal(1, Int32Value(Ok(Get(Item(flds, 0), "Value"))));
            Assert.Equal(3.25, DoubleValue(Ok(Get(Item(flds, 1), "Value"))));
            ReadRawVariant(Get(Item(flds, 2), "Value"), static vCur =>
            {
                Assert.Equal(VarType.Currency, (VarType)vCur.Vt);
                Assert.Equal(12.34m, decimal.FromOACurrency(vCur.Int64));
            });
            ReadRawVariant(Get(Item(flds, 3), "Value"), static vDec =>
            {
                Assert.Equal(VarType.Decimal, (VarType)vDec.Vt);
                Assert.Equal(12345.67m, OwnedVariant.ReadDecimal(vDec).ToDecimal());
            });
            ReadRawVariant(Get(Item(flds, 4), "Value"), static vDt =>
            {
                Assert.Equal(VarType.Date, (VarType)vDt.Vt);
                Assert.Equal(46023.0, vDt.Double);
            });
            Assert.True(BoolValue(Ok(Get(Item(flds, 5), "Value"))));
            Assert.Equal("hello", TextValue(Ok(Get(Item(flds, 6), "Value"))));
            Assert.Equal("memo payload", TextValue(Ok(Get(Item(flds, 7), "Value"))));
            Assert.Equal("{11223344-5566-7788-99AA-BBCCDDEEFF00}", TextValue(Ok(Get(Item(flds, 8), "Value"))));
            ReadRawVariant(Get(Item(flds, 9), "Value"), static vBin =>
            {
                Assert.Equal([0x01, 0x02, 0x03, 0x04], ExtractSafeArrayBytes(vBin));
            });

            // Row 2 (ID=2, Bln=False, all other 8 columns VT_NULL)
            Ok(Method(reopened, "MoveNext"));
            Assert.False(BoolValue(Ok(Get(reopened, "EOF"))));
            Assert.Equal(2, Int32Value(Ok(Get(Item(flds, 0), "Value"))));
            Assert.False(BoolValue(Ok(Get(Item(flds, 5), "Value"))));
            foreach (int nullIdx in new[] { 1, 2, 3, 4, 6, 7, 8, 9 })
            {
                Assert.True(IsNullValue(Ok(Get(Item(flds, nullIdx), "Value"))));
            }

            Ok(Method(reopened, "MoveNext"));
            Assert.True(BoolValue(Ok(Get(reopened, "EOF"))));
            Ok(Method(reopened, "Close"));
        }
    }

    [Fact]
    public void AdoxKey_coclass_is_registered_as_Active_host_only_compatibility_class()
    {
        Assert.Equal(new Guid("00000621-0000-0010-8000-00AA006D2EA4"), ActivationProfile.CompatibilityKey.Clsid);
        Assert.Contains(ActivationProfile.CompatibilityKey, ActivationProfile.Classes);
        Assert.Equal(HResults.CLASS_E_CLASSNOTAVAILABLE, ActivationProfile.Resolve(ActivationProfile.CompatibilityKey.Clsid, out _, out HostBinding? binding));
        Assert.Null(binding);
    }

    // -------------------------------------------------------------------------
    // Part C: Real-World VBA DAO & ADO Idioms (765275189b.a1)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(".accdb", DbVersion120)]
    [InlineData(".mdb", DbVersion40)]
    public void PartC_real_world_vba_dao_and_ado_idioms_match_765275189b(string ext, int dbVersion)
    {
        // evidence/r-q109-ready-gate/vba-dao-ado-idioms-and-recordcount-matrix-accdb-mdb (765275189b.a1 Part C):
        string dir = CreateTempDir("calcdb-w200-partc-");
        string path = Path.Combine(dir, "q109-p1" + ext);

        DBEngineObject eng = CreateDaoEngine(fresh: true);
        Ok(Method(eng, "SetOption", 58, "Yes"));
        Ok(Method(eng, "SetOption", 59, "Yes"));

        DatabaseObject setup = CreateDaoDatabase(path, dbVersion, engine: eng);
        Ok(Method(setup, "Execute", "CREATE TABLE TSales (ID LONG CONSTRAINT PK_TSales PRIMARY KEY, Name TEXT(20), Amt LONG)", DbFailOnError));
        Ok(Method(setup, "Execute", "INSERT INTO TSales VALUES (1, 'Delta', 5)", DbFailOnError));
        Ok(Method(setup, "Execute", "INSERT INTO TSales VALUES (2, 'Alpha', 20)", DbFailOnError));
        Ok(Method(setup, "Execute", "INSERT INTO TSales VALUES (3, 'Charlie', 15)", DbFailOnError));
        Ok(Method(setup, "Execute", "INSERT INTO TSales VALUES (4, 'Bravo', 30)", DbFailOnError));
        Ok(Method(setup, "Execute", "INSERT INTO TSales VALUES (5, NULL, 10)", DbFailOnError));
        Ok(Method(setup, "CreateQueryDef", "qSalesMin", "PARAMETERS pMin LONG; SELECT ID, Name, Amt FROM TSales WHERE Amt >= pMin ORDER BY ID"));
        Ok(Method(setup, "Close"));

        DispatchObject ws = Item(Recover<DispatchObject>(Ok(Get(eng, "Workspaces"))), 0);
        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng);

        // 1. Parameterized QueryDef Snapshot MoveLast/RecordCount/MoveFirst + chunked GetRows(2).
        DispatchObject qds = Recover<DispatchObject>(Ok(Get(db, "QueryDefs")));
        DispatchObject qsm = Item(qds, "qSalesMin");
        DispatchObject qsmp = Recover<DispatchObject>(Ok(Get(qsm, "Parameters")));
        Ok(Put(Item(qsmp, "pMin"), "Value", 10));
        DispatchObject qrs = Recover<DispatchObject>(Ok(Method(qsm, "OpenRecordset", DbOpenSnapshot)));
        Ok(Method(qrs, "MoveLast"));
        Assert.Equal(4, Int32Value(Ok(Get(qrs, "RecordCount"))));
        Ok(Method(qrs, "MoveFirst"));
        int chunks = 0;
        var chunkIds = new List<int>();
        while (!BoolValue(Ok(Get(qrs, "EOF"))))
        {
            chunks++;
            ReadRawVariant(Method(qrs, "GetRows", 2), chunk =>
            {
                Assert.Equal((ushort)(VarType.Array | VarType.Variant), chunk.Vt);
                Assert.Equal(0, SafeArrayGetUBound(chunk.Pointer, 2, out int rowUb));
                Assert.Equal(1, rowUb); // 2 rows per chunk
                Assert.Equal(0, SafeArrayAccessData(chunk.Pointer, out nint data));
                try
                {
                    var vars = (NativeVariant*)data;
                    chunkIds.Add((int)vars[0].Int64);
                    chunkIds.Add((int)vars[3].Int64);
                }
                finally
                {
                    _ = SafeArrayUnaccessData(chunk.Pointer);
                }
            });
        }
        Assert.Equal(2, chunks);
        Assert.Equal([2, 3, 4, 5], chunkIds);
        Ok(Method(qrs, "Close"));

        // 2. Dynaset FindFirst/Next/Prev/Last + Clone + Bookmark + Filter+Sort->OpenRecordset.
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, Name, Amt FROM TSales ORDER BY ID", DbOpenDynaset)));
        Ok(Method(rs, "FindFirst", "Amt >= 15"));
        Assert.False(BoolValue(Ok(Get(rs, "NoMatch"))));
        Assert.Equal(2, Int32Value(Ok(Get(rs, "Collect", 0))));
        byte[] bm2 = [];
        ReadRawVariant(Get(rs, "Bookmark"), v => bm2 = ExtractSafeArrayBytes(v));

        Ok(Method(rs, "FindNext", "Amt >= 15"));
        Assert.False(BoolValue(Ok(Get(rs, "NoMatch"))));
        Assert.Equal(3, Int32Value(Ok(Get(rs, "Collect", 0))));
        byte[] bm3 = [];
        ReadRawVariant(Get(rs, "Bookmark"), v => bm3 = ExtractSafeArrayBytes(v));

        Ok(Method(rs, "FindNext", "Amt >= 15"));
        Assert.False(BoolValue(Ok(Get(rs, "NoMatch"))));
        Assert.Equal(4, Int32Value(Ok(Get(rs, "Collect", 0))));

        Ok(Method(rs, "FindNext", "Amt >= 15"));
        Assert.True(BoolValue(Ok(Get(rs, "NoMatch"))));

        Ok(Method(rs, "FindPrevious", "Amt >= 15"));
        Assert.False(BoolValue(Ok(Get(rs, "NoMatch"))));
        Assert.Equal(3, Int32Value(Ok(Get(rs, "Collect", 0))));

        Ok(Method(rs, "FindLast", "Amt <= 15"));
        Assert.False(BoolValue(Ok(Get(rs, "NoMatch"))));
        Assert.Equal(5, Int32Value(Ok(Get(rs, "Collect", 0))));

        DispatchObject clone = Recover<DispatchObject>(Ok(Method(rs, "Clone")));
        Assert.Equal(1, Int32Value(Ok(Get(clone, "Collect", 0))));
        Ok(Put(clone, "Bookmark", bm3));
        Assert.Equal(3, Int32Value(Ok(Get(clone, "Collect", 0))));
        Ok(Put(rs, "Bookmark", bm2));
        Assert.Equal(2, Int32Value(Ok(Get(rs, "Collect", 0))));
        Ok(Method(clone, "MoveLast"));
        Assert.Equal(5, Int32Value(Ok(Get(clone, "Collect", 0))));
        Ok(Method(clone, "Close"));

        // Filter + Sort -> rs.OpenRecordset() -> [(3,'Charlie',15), (4,'Bravo',30), (2,'Alpha',20)].
        Ok(Put(rs, "Filter", "Amt > 10"));
        Ok(Put(rs, "Sort", "Name DESC"));
        DispatchObject rsFiltered = Recover<DispatchObject>(Ok(Method(rs, "OpenRecordset")));
        var filteredRows = new List<(int Id, string Name, int Amt)>();
        while (!BoolValue(Ok(Get(rsFiltered, "EOF"))))
        {
            filteredRows.Add((
                Int32Value(Ok(Get(rsFiltered, "Collect", 0))),
                TextValue(Ok(Get(rsFiltered, "Collect", 1))),
                Int32Value(Ok(Get(rsFiltered, "Collect", 2)))));
            Ok(Method(rsFiltered, "MoveNext"));
        }
        Assert.Equal([(3, "Charlie", 15), (4, "Bravo", 30), (2, "Alpha", 20)], filteredRows);
        Ok(Method(rsFiltered, "Close"));

        // 3. BeginTrans/Edit/Update + AddNew/CancelUpdate + CommitTrans, then BeginTrans/Edit/AddNew/Rollback.
        Ok(Method(rs, "MoveFirst"));
        DispatchObject rsf = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject fId = Item(rsf, "ID");
        DispatchObject fNm = Item(rsf, "Name");
        DispatchObject fAmt = Item(rsf, "Amt");

        Ok(Method(ws, "BeginTrans"));
        Ok(Method(rs, "Edit"));
        Ok(Put(fAmt, "Value", 55));
        Ok(Method(rs, "Update"));
        Ok(Method(rs, "AddNew"));
        Ok(Put(fId, "Value", 99));
        Ok(Put(fNm, "Value", "Cancelled"));
        Ok(Put(fAmt, "Value", 999));
        Ok(Method(rs, "CancelUpdate"));
        Ok(Method(ws, "CommitTrans"));

        Ok(Method(ws, "BeginTrans"));
        Ok(Method(rs, "MoveFirst"));
        Ok(Method(rs, "Edit"));
        Ok(Put(fAmt, "Value", 777));
        Ok(Method(rs, "Update"));
        Ok(Method(rs, "AddNew"));
        Ok(Put(fId, "Value", 88));
        Ok(Put(fNm, "Value", "RolledBack"));
        Ok(Put(fAmt, "Value", 888));
        Ok(Method(rs, "Update"));
        Ok(Method(ws, "Rollback"));
        Ok(Method(rs, "Close"));

        // Verify persisted DAO rows.
        DispatchObject chk = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, Name, Amt FROM TSales ORDER BY ID", DbOpenSnapshot)));
        var committed = new List<(int Id, string? Name, int Amt)>();
        while (!BoolValue(Ok(Get(chk, "EOF"))))
        {
            string? nm = null;
            ReadRawVariant(Get(chk, "Collect", 1), v => nm = (VarType)v.Vt == VarType.Null ? null : Marshal.PtrToStringBSTR(v.Pointer));
            committed.Add((Int32Value(Ok(Get(chk, "Collect", 0))), nm, Int32Value(Ok(Get(chk, "Collect", 2)))));
            Ok(Method(chk, "MoveNext"));
        }
        Assert.Equal([(1, "Delta", 55), (2, "Alpha", 20), (3, "Charlie", 15), (4, "Bravo", 30), (5, null, 10)], committed);
        Ok(Method(chk, "Close"));
        Ok(Method(db, "Close"));

        // 4. ADO Command + CreateParameter + Execute + GetString + Server Keyset adLockOptimistic insert & read loop.
        AdoConnectionObject cn = OpenAceConnection(path);
        AdoCommandObject cmd = CreateAdoCommand();
        Ok(PutRef(cmd, "ActiveConnection", cn));
        Ok(Put(cmd, "CommandType", 1));
        Ok(Put(cmd, "CommandText", "SELECT ID, Name, Amt FROM TSales WHERE Amt >= ? ORDER BY ID"));
        DispatchObject cmdParams = Recover<DispatchObject>(Ok(Get(cmd, "Parameters")));
        DispatchObject pMin = Recover<DispatchObject>(Ok(Method(cmd, "CreateParameter", "pMin", 3, 1, 4, 10)));
        Ok(Method(cmdParams, "Append", pMin));
        DispatchObject crs = Recover<DispatchObject>(Ok(Method(cmd, "Execute", 0, Missing(), 1)));
        string clipped = TextValue(Ok(Method(crs, "GetString", 2, -1, ",", "|", "<NULL>")));
        Assert.Equal("1,Delta,55|2,Alpha,20|3,Charlie,15|4,Bravo,30|5,<NULL>,10|", clipped);
        Ok(Method(crs, "Close"));

        AdoRecordsetObject rks = CreateAdoRecordset();
        Ok(Put(rks, "CursorLocation", 2));
        Ok(Method(rks, "Open", "SELECT ID, Name, Amt FROM TSales ORDER BY ID", cn, 1, 3, 1));
        DispatchObject rksf = Recover<DispatchObject>(Ok(Get(rks, "Fields")));
        DispatchObject rkId = Item(rksf, "ID");
        DispatchObject rkNm = Item(rksf, "Name");
        DispatchObject rkAmt = Item(rksf, "Amt");
        Ok(Method(rks, "AddNew"));
        Ok(Put(rkId, "Value", 6));
        Ok(Put(rkNm, "Value", "Foxtrot"));
        Ok(Put(rkAmt, "Value", 42));
        Ok(Method(rks, "Update"));
        Ok(Method(rks, "MoveFirst"));

        var adoRows = new List<(int Id, string? Name, int Amt)>();
        while (!BoolValue(Ok(Get(rks, "EOF"))))
        {
            string? nm = null;
            ReadRawVariant(Get(rkNm, "Value"), v => nm = (VarType)v.Vt == VarType.Null ? null : Marshal.PtrToStringBSTR(v.Pointer));
            adoRows.Add((Int32Value(Ok(Get(rkId, "Value"))), nm, Int32Value(Ok(Get(rkAmt, "Value")))));
            Ok(Method(rks, "MoveNext"));
        }
        Assert.Equal(
            [(1, "Delta", 55), (2, "Alpha", 20), (3, "Charlie", 15), (4, "Bravo", 30), (5, null, 10), (6, "Foxtrot", 42)],
            adoRows);
        Ok(Method(rks, "Close"));
        Ok(Method(cn, "Close"));
    }
}
