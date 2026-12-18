using System.Runtime.InteropServices;
using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Values;
using AdoFieldObject = CalcDb.Com.Ado.AdoFieldObject;
using AdoFieldsObject = CalcDb.Com.Ado.AdoFieldsObject;
using AdoPropertiesObject = CalcDb.Com.Ado.PropertiesObject;
using AdoPropertyObject = CalcDb.Com.Ado.PropertyObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using DaoDatabaseObject = CalcDb.Com.Dao.DatabaseObject;
using DaoRecordsetObject = CalcDb.Com.Dao.RecordsetObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 150 Track 1 DAO tests (<c>R-DAO-1</c>, <c>EXT-READ</c>, <c>R-COMPLEX-1</c>, <c>CX-ATT</c>):
/// <list type="bullet">
/// <item>DAO Snapshot (<c>type=4</c>), SELECT Dynaset (<c>type=2</c>), and Table (<c>type=1</c>) <c>Field.Value</c> readback
/// of non-ASCII 42-byte raw <c>DBTIMESTAMP</c> <c>DATETIME2</c> payloads written via ADO <c>VT_DATE</c>
/// (<c>evidence/r-q49-dt2-draftprops/dt2-ado-addnew-edit-accdb</c>, <c>312634245f.a2</c> steps <c>177</c>, <c>185[0..7]</c>;
/// <c>evidence/r-q87-ready-gate/dao-readback-corrupt-dt2-and-indexed-ado-dt2-accdb</c>, <c>1f7121b281.a1</c> #251, #283, #315)
/// returning null-pointer <c>VT_BSTR</c> with zero <c>DBEngine.Errors</c>, while keeping unrecorded neighbours
/// (<c>ForwardOnly</c>, <c>Collect</c>, <c>GetRows</c>, Table-opened <c>Dynaset</c>/<c>Snapshot</c>) refused by name
/// (<c>NotModelled.DaoNonAsciiDateTime2Read</c>).</item>
/// <item>Complex child <c>Recordset2.AddNew()</c> after a failed <c>Update()</c> on Attachment duplicate <c>3820</c>
/// (<c>evidence/r-cplx-rebuild/att-load-variants</c>, <c>c481913d20.a1</c> calls <c>74..166</c>) and scalar MVF
/// <c>NullInIndex</c> <c>3058</c>, while keeping direct repeated <c>AddNew()</c>, post-mutation <c>AddNew()</c>, and
/// post-Attachment-<c>3058</c> <c>AddNew()</c> refused by name (<c>NotModelled.Edit.RepeatedAddNew</c>).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave150DaoDateTime2AndComplexAddNewTests : IDisposable
{
    private const string AccdbEmptyFixture = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8"; // r-cat-1-accdb-empty.accdb
    private const string CxAttachFixture = "971cacdd54cbb1bad8f9a18b022f5e0949d442fee63430a3165e9ddef5e61485"; // r-cplx-rebuild-cx-attach.accdb

    private const int DbFailOnError = 128;
    private const int AdUseServer = 2;
    private const int AdOpenKeyset = 1;
    private const int AdLockOptimistic = 3;
    private const int AdCmdText = 1;
    private static ulong s_nextBinding = 0xDA0_1500;

    private readonly string _tempDir;
    private readonly List<nint> _held = [];
    private readonly Dictionary<ComObject, nint> _ptrs = [];
    private readonly List<nint> _cells = [];

    public Wave150DaoDateTime2AndComplexAddNewTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-w150-t1-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            if (_held[i] != 0)
            {
                Marshal.Release(_held[i]);
            }
        }
        foreach (nint cell in _cells)
        {
            var v = (NativeVariant*)cell;
            if (v->Type == VarType.Bstr && v->Pointer != 0)
            {
                Marshal.FreeBSTR(v->Pointer);
            }
            NativeMemory.Free(v);
        }
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Best effort cleanup for temp test files.
        }
    }

    // -------------------------------------------------------------------------
    // Target 2: DAO Snapshot VT_BSTR "" readback on non-ASCII 42-byte DATETIME2
    // -------------------------------------------------------------------------

    [Fact]
    public void Dao_snapshot_reads_non_ascii_dbtimestamp_datetime2_as_empty_bstr_and_refuses_unrecorded_neighbours()
    {
        // evidence/r-q49-dt2-draftprops/dt2-ado-addnew-edit-accdb (312634245f.a2 steps 6..189):
        // ID=1 (ASCII '1899-12-30 00:00:00.0000000'), ID=2 (Null), ID=3 (ADO VT_DATE 46086.57292824074),
        // ID=13 (ADO VT_DATE 0.0), ID=14 (Null).
        string dbPath = CopyFixture(AccdbEmptyFixture, "dt2-dao-readback.accdb");

        DBEngineObject eng = OpenDaoEngine();
        DaoDatabaseObject dbSetup = As<DaoDatabaseObject>(Method(eng, "OpenDatabase", dbPath, false, false));
        OkVoid(Method(dbSetup, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, D DATETIME2)", DbFailOnError));
        OkVoid(Method(dbSetup, "Execute", "INSERT INTO T VALUES (1, '1899-12-30 00:00:00.0000000')", DbFailOnError));
        OkVoid(Method(dbSetup, "Execute", "INSERT INTO T VALUES (2, Null)", DbFailOnError));
        OkVoid(Method(dbSetup, "Execute", "INSERT INTO T VALUES (3, Null)", DbFailOnError));
        OkVoid(Method(dbSetup, "Close"));

        // Write non-ASCII 42-byte DBTIMESTAMP payloads on ID=3 (Edit) and ID=13 (AddNew) via ADO VT_DATE.
        ConnectionObject cn = OpenAdoConnection(dbPath);
        AdoRecordsetObject ars = OpenAdoRecordset();
        OkVoid(Put(ars, "CursorLocation", AdUseServer));
        OkVoid(Method(ars, "Open", "SELECT ID, D FROM T ORDER BY ID", cn, AdOpenKeyset, AdLockOptimistic, AdCmdText));
        AdoFieldsObject afl = As<AdoFieldsObject>(Get(ars, "Fields"));
        AdoFieldObject afId = As<AdoFieldObject>(Get(afl, "Item", "ID"));
        AdoFieldObject afD = As<AdoFieldObject>(Get(afl, "Item", "D"));

        OkVoid(Method(ars, "MoveNext")); // ID=2
        OkVoid(Method(ars, "MoveNext")); // ID=3
        OkVoid(Put(afD, "Value", new OleDateArg(46086.57292824074)));
        OkVoid(Method(ars, "Update"));

        OkVoid(Method(ars, "AddNew"));
        OkVoid(Put(afId, "Value", 13));
        OkVoid(Put(afD, "Value", new OleDateArg(0.0)));
        OkVoid(Method(ars, "Update"));

        OkVoid(Method(ars, "AddNew"));
        OkVoid(Put(afId, "Value", 14));
        OkVoid(Put(afD, "Value", null));
        OkVoid(Method(ars, "Update"));

        OkVoid(Method(ars, "Close"));
        OkVoid(Method(cn, "Close"));

        // Recorded DAO Snapshot (type=4) readback: steps 176..189 of 312634245f.a2.
        DaoDatabaseObject dbr = As<DaoDatabaseObject>(Method(eng, "OpenDatabase", dbPath, false, true));
        SelectRecordsetObject drs = As<SelectRecordsetObject>(Method(dbr, "OpenRecordset", "SELECT ID, D FROM T ORDER BY ID", 4));
        (int Id, bool IsNull, bool ExpectNullBstr, string? Text)[] expectedRows =
        [
            (1, false, false, "12/30/1899 00:00:00.0000000"),
            (2, true, false, null),
            (3, false, true, ""),
            (13, false, true, ""),
            (14, true, false, null),
        ];

        int rowIndex = 0;
        while (!BoolOf(Get(drs, "EOF")))
        {
            DispatchObject flds = As<DispatchObject>(Get(drs, "Fields"));
            DispatchObject fId = As<DispatchObject>(Get(flds, "Item", 0));
            DispatchObject fD = As<DispatchObject>(Get(flds, "Item", 1));
            Assert.Equal(expectedRows[rowIndex].Id, Int32Of(Get(fId, "Value")));
            Assert.Equal(0, DaoErrorCount(eng));

            CallResult dVal = Get(fD, "Value");
            Assert.True(dVal.Failure is null, dVal.Failure?.Description);
            Assert.Equal(0, DaoErrorCount(eng));
            if (expectedRows[rowIndex].IsNull)
            {
                AssertNull(dVal);
            }
            else if (expectedRows[rowIndex].ExpectNullBstr)
            {
                // 312634245f.a2 steps 185[2].1[1].1 & 185[6].1[1].1: {"vt":8,"byteLength":0,"text":"","display":"null BSTR pointer"}.
                AssertNullBstr(dVal);
            }
            else
            {
                Assert.Equal(expectedRows[rowIndex].Text, TextOf(dVal));
            }

            OkVoid(Method(drs, "MoveNext"));
            rowIndex++;
        }
        Assert.Equal(expectedRows.Length, rowIndex);
        OkVoid(Method(drs, "Close"));

        // Unrecorded neighbours: Snapshot Collect & GetRows on non-ASCII 42-byte DATETIME2 stay refused by name.
        SelectRecordsetObject snap3 = As<SelectRecordsetObject>(Method(dbr, "OpenRecordset", "SELECT ID, D FROM T WHERE ID = 3", 4));
        Failure collectRefusal = Fail(Get(snap3, "Collect", "D"));
        Assert.Equal(FailureKind.NotModelled, collectRefusal.Kind);
        Assert.StartsWith("NotModelled.DaoNonAsciiDateTime2Read:", collectRefusal.Description, StringComparison.Ordinal);
        Failure getRowsRefusal = Fail(Method(snap3, "GetRows", 1));
        Assert.Equal(FailureKind.NotModelled, getRowsRefusal.Kind);
        Assert.StartsWith("NotModelled.DaoNonAsciiDateTime2Read:", getRowsRefusal.Description, StringComparison.Ordinal);
        OkVoid(Method(snap3, "Close"));

        // Recorded neighbour (evidence/r-q87-ready-gate/dao-readback-corrupt-dt2-and-indexed-ado-dt2-accdb 1f7121b281.a1 #283):
        // SELECT Dynaset (type=2) Field.Value on non-ASCII DATETIME2 returns null-pointer VT_BSTR with zero DBEngine.Errors.
        SelectRecordsetObject dyn = As<SelectRecordsetObject>(Method(dbr, "OpenRecordset", "SELECT ID, D FROM T WHERE ID = 3", 2));
        DispatchObject dynD = As<DispatchObject>(Get(As<DispatchObject>(Get(dyn, "Fields")), "Item", "D"));
        CallResult dynVal = Get(dynD, "Value");
        Assert.True(dynVal.Failure is null, dynVal.Failure?.Description);
        AssertNullBstr(dynVal);
        Assert.Equal(0, DaoErrorCount(eng));
        OkVoid(Method(dyn, "Close"));

        // Unrecorded neighbour: SELECT ForwardOnly (type=8) Field.Value on non-ASCII DATETIME2 stays refused by name.
        SelectRecordsetObject fwd = As<SelectRecordsetObject>(Method(dbr, "OpenRecordset", "SELECT ID, D FROM T WHERE ID = 3", 8));
        DispatchObject fwdD = As<DispatchObject>(Get(As<DispatchObject>(Get(fwd, "Fields")), "Item", "D"));
        Failure fwdRefusal = Fail(Get(fwdD, "Value"));
        Assert.Equal(FailureKind.NotModelled, fwdRefusal.Kind);
        Assert.StartsWith("NotModelled.DaoNonAsciiDateTime2Read:", fwdRefusal.Description, StringComparison.Ordinal);
        OkVoid(Method(fwd, "Close"));

        // Recorded neighbour (evidence/r-q87-ready-gate/dao-readback-corrupt-dt2-and-indexed-ado-dt2-accdb 1f7121b281.a1 #251):
        // Table-direct DAO Recordset (type=1) Field.Value on non-ASCII DATETIME2 returns null-pointer VT_BSTR with zero DBEngine.Errors.
        DaoRecordsetObject tbl = As<DaoRecordsetObject>(Method(dbr, "OpenRecordset", "T", 1));
        while (!BoolOf(Get(tbl, "EOF")) && Int32Of(Get(As<DispatchObject>(Get(As<DispatchObject>(Get(tbl, "Fields")), "Item", "ID")), "Value")) != 3)
        {
            OkVoid(Method(tbl, "MoveNext"));
        }
        Assert.False(BoolOf(Get(tbl, "EOF")));
        DispatchObject tblD = As<DispatchObject>(Get(As<DispatchObject>(Get(tbl, "Fields")), "Item", "D"));
        CallResult tblVal = Get(tblD, "Value");
        Assert.True(tblVal.Failure is null, tblVal.Failure?.Description);
        AssertNullBstr(tblVal);
        Assert.Equal(0, DaoErrorCount(eng));
        // Unrecorded neighbours on Table-type: Collect & GetRows stay refused by name.
        Failure tblCollectRefusal = Fail(Get(tbl, "Collect", "D"));
        Assert.Equal(FailureKind.NotModelled, tblCollectRefusal.Kind);
        Assert.StartsWith("NotModelled.DaoNonAsciiDateTime2Read:", tblCollectRefusal.Description, StringComparison.Ordinal);
        Failure tblGetRowsRefusal = Fail(Method(tbl, "GetRows", 1));
        Assert.Equal(FailureKind.NotModelled, tblGetRowsRefusal.Kind);
        Assert.StartsWith("NotModelled.DaoNonAsciiDateTime2Read:", tblGetRowsRefusal.Description, StringComparison.Ordinal);
        OkVoid(Method(tbl, "Close"));

        OkVoid(Method(dbr, "Close"));
    }

    // -------------------------------------------------------------------------
    // Target 3: r-cplx-rebuild/att-load-variants (Attachment AddNew after failed Update)
    // -------------------------------------------------------------------------

    [Fact]
    public void Att_load_variants_replays_addnew_after_duplicate_3820_and_persists_all_seven_attachments()
    {
        // evidence/r-cplx-rebuild/att-load-variants (c481913d20.a1 calls 74..166):
        // Load 10 work files into empty attachment group p3 (ext.txt, ext.TXT [3820], ext.zip, ext.ZIP [3820],
        // ext.jpg, ext.JPG [3820], ext-noext, ext.bin, empty.txt, noise.bin); child AddNew() after failed 3820
        // Update() resets the staged buffer, succeeds, and leaves Engine.Errors holding 3820 until next error.
        string dbPath = CopyFixture(CxAttachFixture, "att-load-variants.accdb");
        byte[] pattern = new byte[9000];
        for (int i = 0; i < pattern.Length; i++)
        {
            pattern[i] = (byte)(i % 251);
        }
        byte[] noise = new byte[9000];
        new Random(12345).NextBytes(noise);

        string workDir = Path.Combine(_tempDir, "att-work");
        Directory.CreateDirectory(workDir);
        string pTxt = Path.Combine(workDir, "ext.txt");
        string pTxtUpper = Path.Combine(workDir, "ext.TXT");
        string pZip = Path.Combine(workDir, "ext.zip");
        string pZipUpper = Path.Combine(workDir, "ext.ZIP");
        string pJpg = Path.Combine(workDir, "ext.jpg");
        string pJpgUpper = Path.Combine(workDir, "ext.JPG");
        string pNoExt = Path.Combine(workDir, "ext-noext");
        string pBin = Path.Combine(workDir, "ext.bin");
        string pEmpty = Path.Combine(workDir, "empty.txt");
        string pNoise = Path.Combine(workDir, "noise.bin");
        File.WriteAllBytes(pTxt, pattern);
        File.WriteAllBytes(pZip, pattern);
        File.WriteAllBytes(pJpg, pattern);
        File.WriteAllBytes(pNoExt, pattern);
        File.WriteAllBytes(pBin, pattern);
        File.WriteAllBytes(pEmpty, []);
        File.WriteAllBytes(pNoise, noise);

        DBEngineObject eng = OpenDaoEngine();
        DaoDatabaseObject db = As<DaoDatabaseObject>(Method(eng, "OpenDatabase", dbPath, false, false));
        SelectRecordsetObject rs = As<SelectRecordsetObject>(Method(db, "OpenRecordset", "SELECT * FROM T WHERE Name = 'p3'", 2));
        DispatchObject fl = As<DispatchObject>(Get(rs, "Fields"));
        DispatchObject ft = As<DispatchObject>(Get(fl, "Item", "Att"));
        OkVoid(Method(rs, "Edit"));
        DispatchObject ch = As<DispatchObject>(Get(ft, "Value"));
        DispatchObject chf = As<DispatchObject>(Get(ch, "Fields"));
        DispatchObject fd = As<DispatchObject>(Get(chf, "Item", "FileData"));

        // 1. ext.txt -> succeeds, 0 errors (calls 82..86)
        OkVoid(Method(ch, "AddNew"));
        OkVoid(Method(fd, "LoadFromFile", pTxt));
        OkVoid(Method(ch, "Update"));
        Assert.Equal(0, DaoErrorCount(eng));

        // 2. ext.TXT -> Update fails 3820 (calls 88..92)
        OkVoid(Method(ch, "AddNew"));
        OkVoid(Method(fd, "LoadFromFile", pTxtUpper));
        Failure dup1 = Fail(Method(ch, "Update"));
        Assert.Equal(3820, dup1.Number);
        Assert.Equal(1, DaoErrorCount(eng));
        Assert.Equal(3820, FirstDaoErrorNumber(eng));

        // 3. ext.zip -> AddNew after failed 3820 Update succeeds; Engine.Errors preserves 3820 (calls 94..98)
        OkVoid(Method(ch, "AddNew"));
        OkVoid(Method(fd, "LoadFromFile", pZip));
        OkVoid(Method(ch, "Update"));
        Assert.Equal(1, DaoErrorCount(eng));
        Assert.Equal(3820, FirstDaoErrorNumber(eng));

        // 4. ext.ZIP -> Update fails 3820 (calls 100..104)
        OkVoid(Method(ch, "AddNew"));
        OkVoid(Method(fd, "LoadFromFile", pZipUpper));
        Assert.Equal(3820, Fail(Method(ch, "Update")).Number);

        // 5. ext.jpg -> AddNew after failed 3820 Update succeeds (calls 106..110)
        OkVoid(Method(ch, "AddNew"));
        OkVoid(Method(fd, "LoadFromFile", pJpg));
        OkVoid(Method(ch, "Update"));
        Assert.Equal(3820, FirstDaoErrorNumber(eng));

        // 6. ext.JPG -> Update fails 3820 (calls 112..116)
        OkVoid(Method(ch, "AddNew"));
        OkVoid(Method(fd, "LoadFromFile", pJpgUpper));
        Assert.Equal(3820, Fail(Method(ch, "Update")).Number);

        // 7..10. ext-noext, ext.bin, empty.txt, noise.bin -> all succeed (calls 118..141)
        foreach (string nextFile in new[] { pNoExt, pBin, pEmpty, pNoise })
        {
            OkVoid(Method(ch, "AddNew"));
            OkVoid(Method(fd, "LoadFromFile", nextFile));
            OkVoid(Method(ch, "Update"));
            Assert.Equal(3820, FirstDaoErrorNumber(eng));
        }

        // Parent Update commits; subsequent child Close fails 3420 (calls 142, 148).
        OkVoid(Method(rs, "Update"));
        Assert.Equal(3420, Fail(Method(ch, "Close")).Number);

        // Fresh readback: 7 rows in exact ACE order (calls 152..165).
        SelectRecordsetObject gpv = As<SelectRecordsetObject>(Method(db, "OpenRecordset", "SELECT * FROM T WHERE Name = 'p3'", 2));
        DispatchObject gfv = As<DispatchObject>(Get(gpv, "Fields"));
        DispatchObject gcv = As<DispatchObject>(Get(gfv, "Item", "Att"));
        DispatchObject ghv = As<DispatchObject>(Get(gcv, "Value"));

        (string FileName, string FileType, int FileDataLength)[] expected =
        [
            ("empty.txt", "txt", 20),
            ("ext.bin", "bin", 9020),
            ("ext.jpg", "jpg", 9020),
            ("ext.txt", "txt", 9020),
            ("ext.zip", "zip", 9020),
            ("ext-noext", "", 9014),
            ("noise.bin", "bin", 9020),
        ];

        int count = 0;
        while (!BoolOf(Get(ghv, "EOF")))
        {
            DispatchObject flds = As<DispatchObject>(Get(ghv, "Fields"));
            DispatchObject fData = As<DispatchObject>(Get(flds, "Item", "FileData"));
            DispatchObject fName = As<DispatchObject>(Get(flds, "Item", "FileName"));
            DispatchObject fType = As<DispatchObject>(Get(flds, "Item", "FileType"));
            Assert.Equal(expected[count].FileName, TextOf(Get(fName, "Value")));
            Assert.Equal(expected[count].FileType, TextOf(Get(fType, "Value")));
            Assert.Equal(expected[count].FileDataLength, ByteArrayLengthOf(Get(fData, "Value")));
            OkVoid(Method(ghv, "MoveNext"));
            count++;
        }
        Assert.Equal(expected.Length, count);
        Assert.Equal(7, Int32Of(Get(ghv, "RecordCount")));

        OkVoid(Method(ghv, "Close"));
        OkVoid(Method(gpv, "Close"));
        OkVoid(Method(rs, "Close"));
        OkVoid(Method(db, "Close"));
    }

    [Fact]
    public void Attachment_unrecorded_repeated_addnew_neighbours_stay_refused_by_name()
    {
        string dbPath = CopyFixture(CxAttachFixture, "att-repeated-addnew-neg.accdb");
        string workDir = Path.Combine(_tempDir, "att-neg");
        Directory.CreateDirectory(workDir);
        string p1 = Path.Combine(workDir, "a.txt");
        string p1Upper = Path.Combine(workDir, "a.TXT");
        string p2 = Path.Combine(workDir, "b.txt");
        File.WriteAllBytes(p1, [1, 2, 3]);
        File.WriteAllBytes(p2, [4, 5, 6]);

        DBEngineObject eng = OpenDaoEngine();
        DaoDatabaseObject db = As<DaoDatabaseObject>(Method(eng, "OpenDatabase", dbPath, false, false));
        SelectRecordsetObject rs = As<SelectRecordsetObject>(Method(db, "OpenRecordset", "SELECT * FROM T WHERE Name = 'p1'", 2));
        DispatchObject fl = As<DispatchObject>(Get(rs, "Fields"));
        DispatchObject ft = As<DispatchObject>(Get(fl, "Item", "Att"));
        OkVoid(Method(rs, "Edit"));
        DispatchObject ch = As<DispatchObject>(Get(ft, "Value"));
        DispatchObject chf = As<DispatchObject>(Get(ch, "Fields"));
        DispatchObject fd = As<DispatchObject>(Get(chf, "Item", "FileData"));

        // Seed one row so duplicate 3820 can fire.
        OkVoid(Method(ch, "AddNew"));
        OkVoid(Method(fd, "LoadFromFile", p1));
        OkVoid(Method(ch, "Update"));

        // Neighbour 1: direct AddNew -> AddNew without failed Update refuses NotModelled.Edit.RepeatedAddNew.
        OkVoid(Method(ch, "AddNew"));
        Failure direct = Fail(Method(ch, "AddNew"));
        Assert.Equal(FailureKind.NotModelled, direct.Kind);
        Assert.StartsWith("NotModelled.Edit.RepeatedAddNew:", direct.Description, StringComparison.Ordinal);

        // Neighbour 2: AddNew -> Update(3058 on empty Attachment) -> AddNew refuses NotModelled.Edit.RepeatedAddNew.
        Assert.Equal(3058, Fail(Method(ch, "Update")).Number);
        Failure afterAtt3058 = Fail(Method(ch, "AddNew"));
        Assert.Equal(FailureKind.NotModelled, afterAtt3058.Kind);
        Assert.StartsWith("NotModelled.Edit.RepeatedAddNew:", afterAtt3058.Description, StringComparison.Ordinal);
        OkVoid(Method(ch, "CancelUpdate"));

        // Neighbour 3: AddNew -> LoadFromFile(dup) -> Update(3820) -> LoadFromFile(b.txt) -> AddNew refuses NotModelled.Edit.RepeatedAddNew.
        OkVoid(Method(ch, "AddNew"));
        OkVoid(Method(fd, "LoadFromFile", p1Upper));
        Assert.Equal(3820, Fail(Method(ch, "Update")).Number);
        OkVoid(Method(fd, "LoadFromFile", p2));
        Failure afterMutation = Fail(Method(ch, "AddNew"));
        Assert.Equal(FailureKind.NotModelled, afterMutation.Kind);
        Assert.StartsWith("NotModelled.Edit.RepeatedAddNew:", afterMutation.Description, StringComparison.Ordinal);
        OkVoid(Method(ch, "CancelUpdate"));

        // Neighbour 4: AddNew -> LoadFromFile(dup) -> Update(3820) -> LoadFromFile(missing) (3024) -> AddNew refuses NotModelled.Edit.RepeatedAddNew.
        OkVoid(Method(ch, "AddNew"));
        OkVoid(Method(fd, "LoadFromFile", p1Upper));
        Assert.Equal(3820, Fail(Method(ch, "Update")).Number);
        Assert.Equal(3024, Fail(Method(fd, "LoadFromFile", Path.Combine(workDir, "no-such-file.bin"))).Number);
        Failure afterFailedLoad = Fail(Method(ch, "AddNew"));
        Assert.Equal(FailureKind.NotModelled, afterFailedLoad.Kind);
        Assert.StartsWith("NotModelled.Edit.RepeatedAddNew:", afterFailedLoad.Description, StringComparison.Ordinal);

        OkVoid(Method(ch, "CancelUpdate"));
        OkVoid(Method(ch, "Close"));
        OkVoid(Method(rs, "CancelUpdate"));
        OkVoid(Method(rs, "Close"));
        OkVoid(Method(db, "Close"));
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private readonly record struct OleDateArg(double Value);

    private static string RepoRoot()
    {
        for (string? dir = AppContext.BaseDirectory; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            if (File.Exists(Path.Combine(dir, "CalcDb.slnx")))
            {
                return dir;
            }
        }
        throw new InvalidOperationException("Repository root not found.");
    }

    private string CopyFixture(string sha256, string destName)
    {
        string artifacts = Path.Combine(RepoRoot(), "evidence", "artifacts");
        var store = new ArtifactStore(artifacts, Path.Combine(_tempDir, "cas"));
        string path = Path.Combine(_tempDir, destName);
        File.WriteAllBytes(path, store.ReadAll(sha256));
        return path;
    }

    private DBEngineObject OpenDaoEngine()
    {
        nint raw = 0;
        ulong id = Interlocked.Increment(ref s_nextBinding);
        Assert.Equal(0, DBEngineObject.Create(new HostBinding(id, Standalone: true, 0, 0, 0, 0, 0), 0, in ComIids.IDispatch, &raw));
        _held.Add(raw);
        DBEngineObject obj = ComObject.Recover<DBEngineObject>(raw);
        _ptrs[obj] = raw;
        return obj;
    }

    private ConnectionObject OpenAdoConnection(string dbPath)
    {
        nint raw = 0;
        Assert.Equal(0, ConnectionObject.Create(new HostBinding(0xAD0_1500, Standalone: true, 0, 0, 0, 0, 0), 0, in ComIids.IDispatch, &raw));
        _held.Add(raw);
        ConnectionObject cn = ComObject.Recover<ConnectionObject>(raw);
        _ptrs[cn] = raw;
        OkVoid(Put(cn, "Provider", "Microsoft.ACE.OLEDB.12.0"));
        AdoPropertiesObject props = As<AdoPropertiesObject>(Get(cn, "Properties"));
        AdoPropertyObject ds = As<AdoPropertyObject>(Get(props, "Item", "Data Source"));
        OkVoid(Put(ds, "Value", dbPath));
        OkVoid(Method(cn, "Open"));
        return cn;
    }

    private AdoRecordsetObject OpenAdoRecordset()
    {
        nint raw = 0;
        Assert.Equal(0, AdoRecordsetObject.Create(new HostBinding(0xAD0_1501, Standalone: true, 0, 0, 0, 0, 0), 0, in ComIids.IDispatch, &raw));
        _held.Add(raw);
        AdoRecordsetObject rs = ComObject.Recover<AdoRecordsetObject>(raw);
        _ptrs[rs] = raw;
        return rs;
    }

    private int DaoErrorCount(DBEngineObject eng)
    {
        DispatchObject errs = As<DispatchObject>(Get(eng, "Errors"));
        return Int16Of(Get(errs, "Count"));
    }

    private int FirstDaoErrorNumber(DBEngineObject eng)
    {
        DispatchObject errs = As<DispatchObject>(Get(eng, "Errors"));
        DispatchObject err = As<DispatchObject>(Get(errs, "Item", 0));
        return Int32Of(Get(err, "Number"));
    }

    private nint Arg(object? value)
    {
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        switch (value)
        {
            case null:
                v->Vt = (ushort)VarType.Null;
                break;
            case bool b:
                v->Vt = (ushort)VarType.Bool;
                v->Int64 = b ? unchecked((ushort)(-1)) : 0;
                break;
            case int i:
                v->Vt = (ushort)VarType.I4;
                v->Int64 = (uint)i;
                break;
            case OleDateArg d:
                v->Vt = (ushort)VarType.Date;
                v->Double = d.Value;
                break;
            case string s:
                v->Vt = (ushort)VarType.Bstr;
                v->Pointer = Marshal.StringToBSTR(s);
                break;
            case ComObject obj:
                v->Vt = (ushort)VarType.Dispatch;
                v->Pointer = _ptrs[obj];
                break;
            default:
                throw new NotSupportedException($"Unsupported argument type {value.GetType()}.");
        }
        _cells.Add((nint)v);
        return (nint)v;
    }

    private CallResult Method(DispatchObject target, string name, params object?[] args)
    {
        MemberDecl member = target.Declaration.Member(name, InvokeKind.Method);
        nint[] padded = new nint[Math.Max(args.Length, member.Parameters.Count)];
        for (int i = 0; i < args.Length; i++)
        {
            padded[i] = Arg(args[i]);
        }
        return target.Run(member, padded);
    }

    private CallResult Get(DispatchObject target, string name, params object?[] args) =>
        target.Run(target.Declaration.Member(name, InvokeKind.PropertyGet), [.. args.Select(Arg)]);

    private CallResult Put(DispatchObject target, string name, object? value) =>
        target.Run(target.Declaration.Member(name, InvokeKind.PropertyPut), [Arg(value)]);

    private T As<T>(CallResult r) where T : ComObject
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        nint ptr = r.OwnsScalar ? r.Scalar.Pointer : r.Value!.Pointer->Pointer;
        Assert.NotEqual(0, ptr);
        if (!r.OwnsScalar)
        {
            Marshal.AddRef(ptr);
            r.Value!.Dispose();
        }
        _held.Add(ptr);
        T obj = ComObject.Recover<T>(ptr);
        _ptrs[obj] = ptr;
        return obj;
    }

    private static void OkVoid(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        r.ReleaseUntaken();
        r.Value?.Dispose();
    }

    private static Failure Fail(CallResult r)
    {
        Assert.NotNull(r.Failure);
        return r.Failure!;
    }

    private static void AssertNull(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.Null, v.Type);
        r.ReleaseUntaken();
        r.Value?.Dispose();
    }

    private static void AssertNullBstr(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.Bstr, v.Type);
        Assert.Equal(0, v.Pointer);
        r.ReleaseUntaken();
        r.Value?.Dispose();
    }

    private static bool BoolOf(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.Bool, v.Type);
        bool val = unchecked((short)v.Int64) != 0;
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return val;
    }

    private static short Int16Of(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.I2, v.Type);
        short val = unchecked((short)v.Int64);
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return val;
    }

    private static int Int32Of(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.I4, v.Type);
        int val = unchecked((int)v.Int64);
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return val;
    }

    private static string TextOf(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.Bstr, v.Type);
        string s = v.Pointer == 0 ? "" : new(Bstrs.Chars(v.Pointer));
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return s;
    }

    private static int ByteArrayLengthOf(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.Array | VarType.UI1, v.Type);
        (int Lower, int Count)[] shape = SafeArrays.Shape(v.Pointer);
        Assert.Single(shape);
        int count = shape[0].Count;
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return count;
    }
}
