using System.Security.Cryptography;
using System.Text.Json;

using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Storage;
using CalcDb.Values;
using System.Runtime.InteropServices;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 100 Track 2 COM/DAO wiring parity tests over the sealed <c>r-q78-dao-inproc-ready-gate</c> records
/// (<c>R-COMPLEX-1</c>, <c>R-CALC-1</c>, <c>R-LINK-1</c>, <c>R-DAO-1</c>):
/// <list type="bullet">
///   <item><c>evidence/r-q78-dao-inproc-ready-gate/att-nonempty-3058-pages</c> (<c>fce50923ad.a1</c>) and
///     <c>evidence/r-fix-cat-txn/att-file-failures-reacquired</c> (<c>e2ec85ed63.a1</c>)</item>
///   <item><c>evidence/r-q78-dao-inproc-ready-gate/link-clear-savepwd-pages</c> (<c>0509ce8de5.a1</c>) and
///     <c>evidence/r-enc-link/link-credentials</c> (<c>08abb7d03d.a1</c>)</item>
///   <item><c>evidence/r-q78-dao-inproc-ready-gate/cplx-calc-rename-pages</c> (<c>6ab1f9442f.a1</c>) and
///     <c>evidence/r-cplx-rebuild/desc-rename-drop</c> (<c>3644cd1ae0.a1</c>)</item>
/// </list>
/// </summary>
public sealed unsafe class Wave100DaoQ78ComWiringTests : IDisposable
{
    private const int DbAttachedTable = 0x40000000;
    private const int DbAttachSavePwd = 0x00020000;
    private const int DbVersion120 = 128;
    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";

    private static int s_nextIdentity;
    private readonly HostBinding _daoBinding = new(unchecked((uint)(0xDB10_0000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
    private readonly List<string> _files = [];
    private readonly List<DatabaseObject> _databases = [];
    private readonly List<nint> _cells = [];
    private readonly List<nint> _held = [];
    private DBEngineObject? _eng;

    public void Dispose()
    {
        for (int i = _databases.Count - 1; i >= 0; i--)
        {
            if (!_databases[i].Closed)
            {
                _ = Method(_databases[i], "Close");
            }
        }
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            Marshal.Release(_held[i]);
        }
        foreach (nint cell in _cells)
        {
            var v = (NativeVariant*)cell;
            if (v->Vt == (ushort)VarType.Bstr && v->Pointer != 0)
            {
                Marshal.FreeBSTR(v->Pointer);
            }
            else if (v->Vt == (ushort)(VarType.Array | VarType.UI1) && v->Pointer != 0)
            {
                using OwnedVariant owned = OwnedVariant.TakeArray(v->Pointer, VarType.UI1);
            }
            NativeMemory.Free(v);
        }
        foreach (string path in _files)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // Temp cleanup best-effort.
            }
        }
    }

    [Fact]
    public void Target1_AttachmentAddNew_DistinguishesMissingFileNoOpFromLockedAndUnmodified3058_ExactSha256()
    {
        // evidence/r-q78-dao-inproc-ready-gate/att-nonempty-3058-pages (fce50923ad.a1):
        // s1 (calls 14-26): LoadFromFile(absent) -> 3024, cs1.Update() -> S_OK no-op, cs1.CancelUpdate() -> 3020.
        // s2 (calls 45-64): LoadFromFile(open accdb) -> 0x800C000E (-30020), cs2.Update() -> 3058, Close matches p5.
        // s3 (calls 81-88): unmodified cs3.AddNew(); cs3.Update() (no LoadFromFile) -> 3058, Close matches p6.
        string rec = Path.Combine(
            "evidence",
            "r-q78-dao-inproc-ready-gate",
            "att-nonempty-3058-pages",
            "r-q78-dao-inproc-ready-gate.att-nonempty-3058-pages.fce50923ad.a1.json");
        byte[] p0 = LoadKeptHandleBytes(rec, "p0");
        byte[] p2 = LoadKeptHandleBytes(rec, "p2");
        byte[] expectedP5 = LoadKeptHandleBytes(rec, "p5");
        byte[] expectedP6 = LoadKeptHandleBytes(rec, "p6");

        DBEngineObject eng = OpenEngine();

        // Session 1: missing file LoadFromFile(absent) -> 3024, then Update() succeeds silently preserving
        // DBEngine.Errors (e2ec85ed63.a1 calls 46, 50, 52), CancelUpdate() -> 3020, and 0 bytes change while open
        // (p1 == p0). Note: ACE's Close-time p0 -> p2 f_*_Att TDEF +0x10/+0x14/+0x43/+0x5B bump after missing-file
        // LoadFromFile is an open CalcDb.Isam EditFrame follow-up outside this COM-only slice.
        string s1Path = WriteTempDb(p0);
        string absentFile = TempPath(".bin");
        if (File.Exists(absentFile)) File.Delete(absentFile);
        DatabaseObject db1 = OpenDb(eng, s1Path);
        SelectRecordsetObject rs1 = Recover<SelectRecordsetObject>(Ok(Method(db1, "OpenRecordset", "SELECT * FROM T WHERE Name = 'p1'", 2)));
        Ok(Method(rs1, "Edit"));
        DispatchObject cs1 = Recover<DispatchObject>(Ok(Get(FieldObj(rs1, "Att"), "Value")));
        DispatchObject ds1 = FieldObj(cs1, "FileData");
        Ok(Method(cs1, "AddNew"));
        Failure missingFail = Fail(Method(ds1, "LoadFromFile", absentFile));
        Assert.Equal(3024, missingFail.Number);
        Assert.Equal("DAO.Field", missingFail.Source);
        DispatchObject errs1Before = Recover<DispatchObject>(Ok(Get(eng, "Errors")));
        Assert.Equal((short)1, Int16Value(Ok(Get(errs1Before, "Count"))));
        Assert.Equal(3024, Int32Value(Ok(Get(Item(errs1Before, 0), "Number"))));

        Ok(Method(cs1, "Update"));
        DispatchObject errs1After = Recover<DispatchObject>(Ok(Get(eng, "Errors")));
        Assert.Equal((short)1, Int16Value(Ok(Get(errs1After, "Count"))));
        Assert.Equal(3024, Int32Value(Ok(Get(Item(errs1After, 0), "Number"))));
        Assert.Equal(Sha256Hex(p0), Sha256Hex(ReadSharedBytes(s1Path)));

        Failure cancelAfterNoOp = Fail(Method(cs1, "CancelUpdate"));
        Assert.Equal(3020, cancelAfterNoOp.Number);
        Assert.Equal("DAO.Recordset", cancelAfterNoOp.Source);
        Ok(Method(rs1, "CancelUpdate"));
        Assert.Equal(3420, Fail(Method(cs1, "Close")).Number);
        Ok(Method(rs1, "Close"));
        Ok(Method(db1, "Close"));

        // Session 2 (starting from p2 = after-s1-close): locked-file LoadFromFile -> 0x800C000E (Errors(0).Number == -30020),
        // Update -> 3058 (Errors(0).Number == 3058), Close matches p5 byte-for-byte!
        string s23Path = WriteTempDb(p2);
        DatabaseObject db2 = OpenDb(eng, s23Path);
        SelectRecordsetObject rs2 = Recover<SelectRecordsetObject>(Ok(Method(db2, "OpenRecordset", "SELECT * FROM T WHERE Name = 'p1'", 2)));
        Ok(Method(rs2, "Edit"));
        DispatchObject cs2 = Recover<DispatchObject>(Ok(Get(FieldObj(rs2, "Att"), "Value")));
        DispatchObject ds2 = FieldObj(cs2, "FileData");
        Ok(Method(cs2, "AddNew"));
        Failure lockedFail = Fail(Method(ds2, "LoadFromFile", s23Path));
        Assert.Equal(unchecked((int)0x800C000E), lockedFail.Scode);
        Assert.Equal("CDAO.Field", lockedFail.Source);
        DispatchObject errs2Locked = Recover<DispatchObject>(Ok(Get(eng, "Errors")));
        Assert.Equal((short)1, Int16Value(Ok(Get(errs2Locked, "Count"))));
        Assert.Equal(-30020, Int32Value(Ok(Get(Item(errs2Locked, 0), "Number"))));

        Failure s2Fail = Fail(Method(cs2, "Update"));
        Assert.Equal(3058, s2Fail.Number);
        Assert.Equal(unchecked((int)0x800A0BF2), s2Fail.Scode);
        Assert.Equal("DAO.Recordset", s2Fail.Source);
        Assert.Equal("Index or primary key cannot contain a Null value.", s2Fail.Description);
        DispatchObject errs2Update = Recover<DispatchObject>(Ok(Get(eng, "Errors")));
        Assert.Equal((short)1, Int16Value(Ok(Get(errs2Update, "Count"))));
        Assert.Equal(3058, Int32Value(Ok(Get(Item(errs2Update, 0), "Number"))));

        Ok(Method(cs2, "CancelUpdate"));
        Ok(Method(rs2, "CancelUpdate"));
        Assert.Equal(3420, Fail(Method(cs2, "Close")).Number);
        Ok(Method(rs2, "Close"));
        Assert.Equal(Sha256Hex(p2), Sha256Hex(ReadSharedBytes(s23Path)));
        Ok(Method(db2, "Close"));
        Assert.Equal(Sha256Hex(expectedP5), Sha256Hex(File.ReadAllBytes(s23Path)));

        // Session 3 (continuing from p5): unmodified cs3.AddNew(); cs3.Update() with NO LoadFromFile -> 3058, Close matches p6!
        DatabaseObject db3 = OpenDb(eng, s23Path);
        SelectRecordsetObject rs3 = Recover<SelectRecordsetObject>(Ok(Method(db3, "OpenRecordset", "SELECT * FROM T WHERE Name = 'p1'", 2)));
        Ok(Method(rs3, "Edit"));
        DispatchObject cs3 = Recover<DispatchObject>(Ok(Get(FieldObj(rs3, "Att"), "Value")));
        Ok(Method(cs3, "AddNew"));

        Failure s3Fail = Fail(Method(cs3, "Update"));
        Assert.Equal(3058, s3Fail.Number);
        Assert.Equal(unchecked((int)0x800A0BF2), s3Fail.Scode);
        Assert.Equal("DAO.Recordset", s3Fail.Source);
        Assert.Equal("Index or primary key cannot contain a Null value.", s3Fail.Description);

        Ok(Method(cs3, "CancelUpdate"));
        Ok(Method(rs3, "CancelUpdate"));
        Assert.Equal(3420, Fail(Method(cs3, "Close")).Number);
        Ok(Method(rs3, "Close"));
        Ok(Method(db3, "Close"));
        Assert.Equal(Sha256Hex(expectedP6), Sha256Hex(File.ReadAllBytes(s23Path)));
    }

    [Fact]
    public void Target2_LinkedTableAttributesZero_ClearsSavePwdFlagAndPreservesConnect()
    {
        // evidence/r-q78-dao-inproc-ready-gate/link-clear-savepwd-pages (0509ce8de5.a1 calls 19-22, 37-38)
        // and evidence/r-enc-link/link-credentials (08abb7d03d.a1 calls 58, 62-63).
        string rec = Path.Combine(
            "evidence",
            "r-q78-dao-inproc-ready-gate",
            "link-clear-savepwd-pages",
            "r-q78-dao-inproc-ready-gate.link-clear-savepwd-pages.0509ce8de5.a1.json");
        byte[] p2 = LoadKeptHandleBytes(rec, "p2");

        string dbPath = WriteTempDb(p2);
        DBEngineObject eng = OpenEngine();
        DatabaseObject db = OpenDb(eng, dbPath);
        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        DispatchObject lkp = Item(tds, "LKP");

        // p2 has MSysObjects.Flags == 0x00200000 -> DAO exposes dbAttachedTable | dbAttachSavePWD (0x40020000).
        Assert.Equal(DbAttachedTable | DbAttachSavePwd, Int32Value(Ok(Get(lkp, "Attributes"))));
        string connectBefore = TextValue(Ok(Get(lkp, "Connect")));
        Assert.Contains("MS Access;PWD=secret1;DATABASE=", connectBefore, StringComparison.Ordinal);

        // Setting Attributes = 0 on attached linked table LKP succeeds, updates Attributes to 0x40000000,
        // leaves Connect untouched, and writes 0 bytes while open (deferred until Close).
        Ok(Put(lkp, "Attributes", 0));
        Assert.Equal(DbAttachedTable, Int32Value(Ok(Get(lkp, "Attributes"))));
        Assert.Equal(connectBefore, TextValue(Ok(Get(lkp, "Connect"))));
        Assert.Equal(Sha256Hex(p2), Sha256Hex(ReadSharedBytes(dbPath)));

        // Refused neighbours: Attributes = 1 on LKP or Attributes = 0 on LK (no saved password) stay honestly refused;
        // plain LK (Connect == null, Flags == 0x00200000) still exposes Attributes == 0x40000000 without dbAttachSavePWD.
        Assert.Equal(FailureKind.NotImplemented, Fail(Put(lkp, "Attributes", 1)).Kind);
        DispatchObject lk = Item(tds, "LK");
        Assert.Equal(DbAttachedTable, Int32Value(Ok(Get(lk, "Attributes"))));
        Assert.Equal(FailureKind.NotImplemented, Fail(Put(lk, "Attributes", 0)).Kind);

        Ok(Method(db, "Close"));

        // After Close + reopen: Flags is 0 (Attributes == 0x40000000) and Connect still holds PWD=secret1.
        DatabaseObject reopened = OpenDb(eng, dbPath);
        DispatchObject lkpAfter = Item(Recover<DispatchObject>(Ok(Get(reopened, "TableDefs"))), "LKP");
        Assert.Equal(DbAttachedTable, Int32Value(Ok(Get(lkpAfter, "Attributes"))));
        Assert.Equal(connectBefore, TextValue(Ok(Get(lkpAfter, "Connect"))));
        CatalogEntry entryAfter = reopened.Catalog.Entries.Single(e => e.Name == "LKP");
        Assert.Equal(0, entryAfter.Flags);
        Assert.Equal("MS Access;PWD=secret1;", entryAfter.Connect);
        Ok(Method(reopened, "Close"));

        // Gate 4 Finding 2: same-session Attributes = 0 followed by RefreshLink() is refused honestly rather than
        // overwriting the old MSysObjects row with a stale deferred Close edit.
        string srcPath = TempPath(".accdb");
        DatabaseObject srcDb = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", srcPath, DbLangGeneral, DbVersion120)));
        Ok(Method(srcDb, "Execute", "CREATE TABLE SRC (ID LONG CONSTRAINT PK_SRC PRIMARY KEY)", 128));
        Ok(Method(srcDb, "Close"));

        string deferPath = WriteTempDb(p2);
        DatabaseObject deferDb = OpenDb(eng, deferPath);
        DispatchObject deferLkp = Item(Recover<DispatchObject>(Ok(Get(deferDb, "TableDefs"))), "LKP");
        Ok(Put(deferLkp, "Attributes", 0));
        Ok(Put(deferLkp, "Connect", $";DATABASE={srcPath}"));
        Failure refreshAfterAttr = Fail(Method(deferLkp, "RefreshLink"));
        Assert.Equal(FailureKind.NotModelled, refreshAfterAttr.Kind);
        Assert.StartsWith("NotModelled.Edit.Publication:", refreshAfterAttr.Description, StringComparison.Ordinal);
        Ok(Method(deferDb, "Close"));
    }

    [Fact]
    public void Target3_ComplexFieldRenameAndComplexCalcTableRename_ForwardThroughDaoAndRefreshMetadata()
    {
        // evidence/r-q78-dao-inproc-ready-gate/cplx-calc-rename-pages (6ab1f9442f.a1 calls 54-95)
        // and evidence/r-cplx-rebuild/desc-rename-drop (3644cd1ae0.a1 calls 17-78).
        string rec = Path.Combine(
            "evidence",
            "r-q78-dao-inproc-ready-gate",
            "cplx-calc-rename-pages",
            "r-q78-dao-inproc-ready-gate.cplx-calc-rename-pages.6ab1f9442f.a1.json");
        byte[] p0 = LoadKeptHandleBytes(rec, "p0");

        string dbPath = WriteTempDb(p0);
        DBEngineObject eng = OpenEngine();

        // Step 1: Rename complex field T.Tags -> Tags2 (cplx-calc-rename-pages calls 55-64).
        DatabaseObject db1 = OpenDb(eng, dbPath);
        DispatchObject tds1 = Recover<DispatchObject>(Ok(Get(db1, "TableDefs")));
        DispatchObject td1 = Item(tds1, "T");
        DispatchObject tf1 = Recover<DispatchObject>(Ok(Get(td1, "Fields")));
        DispatchObject ftag = Item(tf1, "Tags");

        // Refused neighbours: renaming CalcCol or non-complex Name on a complex-owning table stays refused.
        Assert.Equal(FailureKind.NotImplemented, Fail(Put(Item(tf1, "CalcCol"), "Name", "CalcCol2")).Kind);
        Assert.Equal(FailureKind.NotImplemented, Fail(Put(Item(tf1, "Name"), "Name", "Name2")).Kind);

        Ok(Put(ftag, "Name", "Tags2"));
        Assert.Equal("Tags2", TextValue(Ok(Get(ftag, "Name"))));
        Assert.Equal("Tags2", TextValue(Ok(Get(Item(tf1, "Tags2"), "Name"))));
        Assert.Equal(3265, Fail(Get(tf1, "Item", "Tags")).Number);

        // Same-session read through renamed complex column Tags2 works immediately (desc-rename-drop calls 33-41).
        SelectRecordsetObject rsMid = Recover<SelectRecordsetObject>(Ok(Method(db1, "OpenRecordset", "SELECT * FROM T WHERE ID = 1", 2)));
        DispatchObject chMid = Recover<DispatchObject>(Ok(Get(FieldObj(rsMid, "Tags2"), "Value")));
        Assert.Equal("alpha", TextValue(Ok(Get(FieldObj(chMid, "Value"), "Value"))));
        Ok(Method(chMid, "Close"));
        Ok(Method(rsMid, "Close"));
        Ok(Method(db1, "Close"));

        // Step 2: Reopen and rename table T -> T2 (cplx-calc-rename-pages calls 70-80).
        DatabaseObject db2 = OpenDb(eng, dbPath);
        DispatchObject tds2 = Recover<DispatchObject>(Ok(Get(db2, "TableDefs")));
        DispatchObject td2 = Item(tds2, "T");
        Ok(Put(td2, "Name", "T2"));
        Assert.Equal("T2", TextValue(Ok(Get(td2, "Name"))));
        Assert.Equal("T2", TextValue(Ok(Get(Item(tds2, "T2"), "Name"))));
        Assert.Equal(3265, Fail(Get(tds2, "Item", "T")).Number);

        // Same-session query on T2 sees CalcCol and Tags2.Value cleanly.
        SelectRecordsetObject rsSame = Recover<SelectRecordsetObject>(Ok(Method(db2, "OpenRecordset", "SELECT ID, Name, CalcCol, Tags2.Value AS TagVal FROM T2", 4)));
        Assert.Equal(1, Int32Value(Ok(Get(FieldObj(rsSame, "ID"), "Value"))));
        Assert.Equal("p1", TextValue(Ok(Get(FieldObj(rsSame, "Name"), "Value"))));
        Assert.Equal("p1-calc", TextValue(Ok(Get(FieldObj(rsSame, "CalcCol"), "Value"))));
        Assert.Equal("alpha", TextValue(Ok(Get(FieldObj(rsSame, "TagVal"), "Value"))));
        Ok(Method(rsSame, "Close"));
        Ok(Method(db2, "Close"));

        // Step 3: Reopen read-only and verify query + CalcCol.Expression preserved (cplx-calc-rename-pages calls 86-95).
        DatabaseObject db3 = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", dbPath, false, true)));
        SelectRecordsetObject rsCheck = Recover<SelectRecordsetObject>(Ok(Method(db3, "OpenRecordset", "SELECT ID, Name, CalcCol, Tags2.Value AS TagVal FROM T2", 4)));
        Assert.Equal(1, Int32Value(Ok(Get(FieldObj(rsCheck, "ID"), "Value"))));
        Assert.Equal("p1", TextValue(Ok(Get(FieldObj(rsCheck, "Name"), "Value"))));
        Assert.Equal("p1-calc", TextValue(Ok(Get(FieldObj(rsCheck, "CalcCol"), "Value"))));
        Assert.Equal("alpha", TextValue(Ok(Get(FieldObj(rsCheck, "TagVal"), "Value"))));
        Ok(Method(rsCheck, "Close"));

        DispatchObject td3 = Item(Recover<DispatchObject>(Ok(Get(db3, "TableDefs"))), "T2");
        DispatchObject fc3 = FieldObj(td3, "CalcCol");
        Assert.Equal("[Name] & \"-calc\"", TextValue(Ok(Get(fc3, "Expression"))));
        Ok(Method(db3, "Close"));
    }

    [Fact]
    public void Target4_ComplexChildRepeatedAddNew_AdmitsPostFailedUpdateAndRefusesDirectRepeat()
    {
        // evidence/r-fix-cat-txn/create-cx-types-accdb (d4240bae17.a1 calls 255-261):
        // after AddNew -> Value (3759) -> Update (3058) on a scalar MVF child Recordset2, a subsequent AddNew()
        // resets the staged buffer and succeeds (call 258); calling AddNew() directly during AddNew without an
        // intervening failed Update() still refuses honestly (NotModelled.Edit.RepeatedAddNew).
        DBEngineObject eng = OpenEngine();
        string dbPath = TempPath(".accdb");
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", dbPath, DbLangGeneral, DbVersion120)));
        Ok(Method(db, "Execute", "CREATE TABLE MDecimal (ID COUNTER CONSTRAINT PK_MDecimal PRIMARY KEY, Name TEXT(20))", 128));
        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tdfs, "Refresh"));
        DispatchObject td = Item(tdfs, "MDecimal");
        Ok(Method(Recover<DispatchObject>(Ok(Get(td, "Fields"))), "Append", Recover<DispatchObject>(Ok(Method(td, "CreateField", "V", 108)))));
        Ok(Method(db, "Execute", "INSERT INTO MDecimal (Name) VALUES ('p1')", 128));

        SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM MDecimal WHERE Name = 'p1'", 2)));
        Ok(Method(rs, "Edit"));
        DispatchObject ch = Recover<DispatchObject>(Ok(Get(FieldObj(rs, "V"), "Value")));
        Ok(Method(ch, "AddNew"));

        // Direct repeated AddNew during AddNew (no intervening failed Update) stays refused by name.
        Failure directRepeatedAdd = Fail(Method(ch, "AddNew"));
        Assert.Equal(FailureKind.NotModelled, directRepeatedAdd.Kind);
        Assert.StartsWith("NotModelled.Edit.RepeatedAddNew:", directRepeatedAdd.Description, StringComparison.Ordinal);

        Assert.Equal(3759, Fail(Put(FieldObj(ch, "Value"), "Value", 12345.6789m)).Number);
        Assert.Equal(3058, Fail(Method(ch, "Update")).Number);

        // Recorded path (d4240bae17.a1 call 258): AddNew after failed 3058 Update succeeds and resets the buffer.
        Ok(Method(ch, "AddNew"));
        Assert.Equal(3759, Fail(Put(FieldObj(ch, "Value"), "Value", -0.0001m)).Number);
        Assert.Equal(3058, Fail(Method(ch, "Update")).Number);

        Ok(Method(ch, "CancelUpdate"));
        Ok(Method(ch, "Close"));
        Ok(Method(rs, "CancelUpdate"));
        Ok(Method(rs, "Close"));
        Ok(Method(db, "Close"));
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private DBEngineObject OpenEngine()
    {
        if (_eng is not null)
        {
            return _eng;
        }
        nint ptr;
        Assert.Equal(HResults.S_OK, DBEngineObject.Create(_daoBinding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        _eng = ComObject.Recover<DBEngineObject>(ptr);
        return _eng;
    }

    private DatabaseObject OpenDb(DBEngineObject eng, string path) =>
        Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", path, false, false)));

    private string WriteTempDb(byte[] bytes)
    {
        string path = TempPath(".accdb");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private string TempPath(string ext)
    {
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-w100-{Guid.NewGuid():N}{ext}");
        _files.Add(path);
        return path;
    }

    private T Recover<T>(CallResult result) where T : ComObject
    {
        Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.Dispatch, result.Failure?.Description);
        T obj = ComObject.Recover<T>(result.Scalar.Pointer);
        _held.Add(result.Scalar.Pointer);
        if (obj is DatabaseObject db && !_databases.Contains(db))
        {
            _databases.Add(db);
        }
        return obj;
    }

    private static CallResult Ok(CallResult result)
    {
        Assert.True(result.Failure is null, $"Expected S_OK, got {result.Failure?.Kind} {result.Failure?.Number} ({result.Failure?.Source}): {result.Failure?.Description}");
        return result;
    }

    private static Failure Fail(CallResult result)
    {
        Assert.NotNull(result.Failure);
        return result.Failure!;
    }

    private DispatchObject Item(DispatchObject coll, object key) =>
        Recover<DispatchObject>(Ok(Get(coll, "Item", key)));

    private DispatchObject FieldObj(DispatchObject owner, object key) =>
        Item(Recover<DispatchObject>(Ok(Get(owner, "Fields"))), key);

    private CallResult Method(DispatchObject target, string member, params object?[] args) =>
        Call(target, member, InvokeKind.Method, args);

    private CallResult Get(DispatchObject target, string member, params object?[] args) =>
        Call(target, member, InvokeKind.PropertyGet, args);

    private CallResult Put(DispatchObject target, string member, object? value) =>
        Call(target, member, InvokeKind.PropertyPut, value);

    private CallResult Call(DispatchObject target, string member, InvokeKind kind, params object?[] args)
    {
        MemberDecl decl = target.Declaration.Member(member, kind);
        nint[] cells = new nint[decl.Parameters.Count];
        for (int i = 0; i < args.Length; i++)
        {
            cells[i] = Arg(args[i]);
        }
        return target.Run(decl, cells);
    }

    private nint Arg(object? value)
    {
        var cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        _cells.Add((nint)cell);
        switch (value)
        {
            case null:
                cell->Vt = (ushort)VarType.Empty;
                break;
            case bool b:
                cell->Vt = (ushort)VarType.Bool;
                cell->Int64 = b ? -1 : 0;
                break;
            case int i:
                cell->Vt = (ushort)VarType.I4;
                cell->Int64 = i;
                break;
            case decimal dec:
                cell->Vt = (ushort)VarType.Currency;
                cell->Int64 = decimal.ToOACurrency(dec);
                break;
            case string str:
                cell->Vt = (ushort)VarType.Bstr;
                cell->Pointer = Marshal.StringToBSTR(str);
                break;
            case ComObject obj:
                nint disp;
                Assert.Equal(HResults.S_OK, obj.QueryInterface(ComIids.IDispatch, &disp));
                _held.Add(disp);
                cell->Vt = (ushort)VarType.Dispatch;
                cell->Pointer = disp;
                break;
            default:
                throw new NotSupportedException(value.GetType().FullName);
        }
        return (nint)cell;
    }

    private static int Int32Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I4, (VarType)v.Vt);
        int value = unchecked((int)v.Int64);
        result.ReleaseUntaken();
        return value;
    }

    private static string TextValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bstr, (VarType)v.Vt);
        string text = Bstrs.Chars(v.Pointer).ToString();
        result.ReleaseUntaken();
        return text;
    }

    private static string RepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "CalcDb.slnx")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Repository root not found");
    }

    private static byte[] LoadKeptHandleBytes(string relativeRecordPath, string handleName)
    {
        string path = Path.Combine(RepoRoot(), relativeRecordPath);
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            if (ev.TryGetProperty("event", out JsonElement ek) && ek.GetString() == "handle"
                && ev.TryGetProperty("op", out JsonElement op) && op.GetString() == "read"
                && ev.TryGetProperty("handle", out JsonElement h) && h.GetString() == handleName)
            {
                return Convert.FromHexString(ev.GetProperty("bytes").GetString()!);
            }
        }
        throw new InvalidOperationException($"Handle '{handleName}' not found in {relativeRecordPath}");
    }

    private static string Sha256Hex(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static short Int16Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I2, (VarType)v.Vt);
        short value = unchecked((short)v.Int64);
        result.ReleaseUntaken();
        return value;
    }

    private static byte[] ReadSharedBytes(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] data = new byte[fs.Length];
        fs.ReadExactly(data);
        return data;
    }
}
