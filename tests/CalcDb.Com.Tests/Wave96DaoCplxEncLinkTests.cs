using System.Runtime.InteropServices;

using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 96 Track 2 parity tests across <c>evidence/r-cplx-rebuild/</c>, <c>evidence/r-enc-link/</c>,
/// and <c>evidence/r-fix-cat-txn/</c>: attachments, multi-value complex fields (101..109),
/// calculated columns, password encryption, linked tables with <c>dbAttachSavePWD</c> and cross-handle
/// lock detection, and composite <c>(Text, DateTime DESC)</c> SQL indexes.
/// </summary>
public sealed unsafe class Wave96DaoCplxEncLinkTests : IDisposable
{
    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const int DbVersion120 = 128;
    private const int DbVersion40 = 64;
    private const int DbEncrypt = 2;
    private const int DbAttachedTable = 0x40000000;
    private const int DbAttachSavePwd = 0x00020000;

    private static int s_nextIdentity;
    private readonly HostBinding _daoBinding = new(unchecked((uint)(0xDB96_0000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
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

    // -------------------------------------------------------------------------
    // Cluster 1: Attachments & Multi-Value Complex Fields
    // -------------------------------------------------------------------------

    [Fact]
    public void Cluster1_attachment_file_failures_save_load_locked_and_parent_invalidation()
    {
        // evidence/r-cplx-rebuild/att-file-failures & evidence/r-fix-cat-txn/att-file-failures-reacquired
        DBEngineObject eng = OpenEngine();
        string dbPath = TempPath(".accdb");
        string smallFile = TempPath(".txt");
        string existsFile = TempPath(".bin");
        string outNewFile = TempPath(".bin");
        string absentFile = TempPath(".bin");
        string outEofFile = TempPath(".bin");
        File.WriteAllText(smallFile, "hello");
        File.WriteAllText(existsFile, "pre-existing");
        if (File.Exists(outNewFile)) File.Delete(outNewFile);
        if (File.Exists(absentFile)) File.Delete(absentFile);
        if (File.Exists(outEofFile)) File.Delete(outEofFile);

        DatabaseObject db = CreateDb(eng, dbPath, DbVersion120);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID COUNTER CONSTRAINT PK_T PRIMARY KEY, Name TEXT(20))", 128));
        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tdfs, "Refresh"));
        DispatchObject td = Item(tdfs, "T");
        DispatchObject fAtt = Recover<DispatchObject>(Ok(Method(td, "CreateField", "Att", 101)));
        Ok(Method(Recover<DispatchObject>(Ok(Get(td, "Fields"))), "Append", fAtt));

        Ok(Method(db, "Execute", "INSERT INTO T (Name) VALUES ('p1')", 128));
        Ok(Method(db, "Execute", "INSERT INTO T (Name) VALUES ('p3')", 128));

        // Seed p1 with one attachment.
        SelectRecordsetObject rsSeed = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM T WHERE Name = 'p1'", 2)));
        Ok(Method(rsSeed, "Edit"));
        DispatchObject chSeed = Recover<DispatchObject>(Ok(Get(FieldObj(rsSeed, "Att"), "Value")));
        Ok(Method(chSeed, "AddNew"));
        Ok(Method(FieldObj(chSeed, "FileData"), "LoadFromFile", smallFile));
        Ok(Method(chSeed, "Update"));
        Ok(Method(chSeed, "Close"));
        Ok(Method(rsSeed, "Update"));
        Ok(Method(rsSeed, "Close"));

        // SaveToFile new succeeds; SaveToFile existing fails 3839 (0x800A0EFF, DAO.Field, HelpContext=-1) and leaves destination intact.
        SelectRecordsetObject rs1 = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM T WHERE Name = 'p1'", 2)));
        DispatchObject ch1 = Recover<DispatchObject>(Ok(Get(FieldObj(rs1, "Att"), "Value")));
        DispatchObject fd1 = FieldObj(ch1, "FileData");
        Ok(Method(fd1, "SaveToFile", outNewFile));
        Assert.Equal("hello", File.ReadAllText(outNewFile));

        Failure existsFail = Fail(Method(fd1, "SaveToFile", existsFile));
        Assert.Equal(3839, existsFail.Number);
        Assert.Equal(unchecked((int)0x800A0EFF), existsFail.Scode);
        Assert.Equal("DAO.Field", existsFail.Source);
        Assert.Equal("The specified file exists already.", existsFail.Description);
        Assert.Null(existsFail.HelpFile);
        Assert.Equal(-1, existsFail.HelpContext);
        Assert.False(existsFail.PublishesErrorInfo);
        Assert.Equal("pre-existing", File.ReadAllText(existsFile));

        // LoadFromFile missing fails 3024 (DAO.Field); subsequent ch.Update() succeeds silently, ch.CancelUpdate() fails 3020.
        Ok(Method(rs1, "Edit"));
        Ok(Method(ch1, "AddNew"));
        Failure missingFail = Fail(Method(fd1, "LoadFromFile", absentFile));
        Assert.Equal(3024, missingFail.Number);
        Assert.Equal("DAO.Field", missingFail.Source);
        Assert.Contains(Path.GetFullPath(absentFile), missingFail.Description, StringComparison.OrdinalIgnoreCase);
        Ok(Method(ch1, "Update"));
        Failure cancelAfterCleanUpdate = Fail(Method(ch1, "CancelUpdate"));
        Assert.Equal(3020, cancelAfterCleanUpdate.Number);
        Assert.Equal("DAO.Recordset", cancelAfterCleanUpdate.Source);

        // Parent CancelUpdate invalidates held child recordset and its fields (3420 on AddNew, Close, SaveToFile).
        Ok(Method(rs1, "CancelUpdate"));
        Assert.Equal(3420, Fail(Method(ch1, "AddNew")).Number);
        Assert.Equal(3420, Fail(Method(ch1, "Close")).Number);
        Failure fdInvalid = Fail(Method(fd1, "SaveToFile", existsFile));
        Assert.Equal(3420, fdInvalid.Number);
        Assert.Equal("DAO.Field", fdInvalid.Source);
        Ok(Method(rs1, "Close"));

        // SaveToFile on empty/EOF attachment child (p3) fails 3021 from DAO.Field.
        SelectRecordsetObject rs3 = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM T WHERE Name = 'p3'", 2)));
        DispatchObject ch3 = Recover<DispatchObject>(Ok(Get(FieldObj(rs3, "Att"), "Value")));
        Failure eofFail = Fail(Method(FieldObj(ch3, "FileData"), "SaveToFile", outEofFile));
        Assert.Equal(3021, eofFail.Number);
        Assert.Equal("DAO.Field", eofFail.Source);
        Assert.Equal("No current record.", eofFail.Description);
        Ok(Method(ch3, "Close"));
        Ok(Method(rs3, "Close"));

        // Reacquired child: LoadFromFile on currently open .accdb fails 0x800C000E (Number=-30020, CDAO.Field, HelpContext=4969980),
        // leaving AddNew dirty so ch.Update() fails 3058 and ch.CancelUpdate() succeeds.
        SelectRecordsetObject rs5 = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM T WHERE Name = 'p1'", 2)));
        Ok(Method(rs5, "Edit"));
        DispatchObject ch5 = Recover<DispatchObject>(Ok(Get(FieldObj(rs5, "Att"), "Value")));
        Ok(Method(ch5, "AddNew"));
        Failure lockFail = Fail(Method(FieldObj(ch5, "FileData"), "LoadFromFile", dbPath));
        Assert.Equal(unchecked((int)0x800C000E), lockFail.Scode);
        Assert.Equal("CDAO.Field", lockFail.Source);
        Assert.Equal("<Unknown Error-message> HRESULT: &H800C000E", lockFail.Description);
        Assert.Equal("jeterr40.chm", lockFail.HelpFile);
        Assert.Equal(4969980, lockFail.HelpContext);

        DispatchObject errs = Recover<DispatchObject>(Ok(Get(eng, "Errors")));
        Assert.Equal((short)1, Int16Value(Ok(Get(errs, "Count"))));
        DispatchObject err0 = Item(errs, 0);
        Assert.Equal(-30020, Int32Value(Ok(Get(err0, "Number"))));

        // Non-empty AutoNumber complex flat table 3058 is now backed by kept bytes in
        // evidence/r-q78-dao-inproc-ready-gate/att-nonempty-3058-pages (fce50923ad.a1) and
        // evidence/r-fix-cat-txn/att-file-failures-reacquired (e2ec85ed63.a1 call 100), so Update returns DAO 3058.
        Failure nullPkFail = Fail(Method(ch5, "Update"));
        Assert.Equal(3058, nullPkFail.Number);
        Assert.Equal("Index or primary key cannot contain a Null value.", nullPkFail.Description);
        Ok(Method(ch5, "CancelUpdate"));
        Ok(Method(rs5, "CancelUpdate"));
        Assert.Equal(3420, Fail(Method(ch5, "Close")).Number);
        Ok(Method(rs5, "Close"));
    }

    [Fact]
    public void Cluster1_attachment_replace_filedata_put_3001_duplicate_3820_lazy_recordcount_and_parent_update_invalidation()
    {
        // evidence/r-cplx-rebuild/att-replace-remove, att-load-variants, create-cx-mv-text,
        // evidence/r-fix-cat-txn/edit-workspace-transactions-child-only & edit-workspace-transactions-with-parent-update
        DBEngineObject eng = OpenEngine();
        string dbPath = TempPath(".accdb");
        string binFile = TempPath(".bin");
        File.WriteAllBytes(binFile, [1, 2, 3, 4, 5]);

        DatabaseObject db = CreateDb(eng, dbPath, DbVersion120);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID COUNTER CONSTRAINT PK_T PRIMARY KEY, Name TEXT(20))", 128));
        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tdfs, "Refresh"));
        DispatchObject td = Item(tdfs, "T");
        DispatchObject tdf = Recover<DispatchObject>(Ok(Get(td, "Fields")));
        Ok(Method(tdf, "Append", Recover<DispatchObject>(Ok(Method(td, "CreateField", "Att", 101)))));
        Ok(Method(tdf, "Append", Recover<DispatchObject>(Ok(Method(td, "CreateField", "Tags", 109)))));
        Ok(Method(db, "Execute", "INSERT INTO T (Name) VALUES ('p1')", 128));

        SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM T WHERE Name = 'p1'", 2)));
        Ok(Method(rs, "Edit"));
        DispatchObject chAtt = Recover<DispatchObject>(Ok(Get(FieldObj(rs, "Att"), "Value")));
        DispatchObject fd = FieldObj(chAtt, "FileData");
        DispatchObject fnm = FieldObj(chAtt, "FileName");

        // Load attachment, rename to renamed.dat -> FileType becomes "dat".
        Ok(Method(chAtt, "AddNew"));
        Ok(Method(fd, "LoadFromFile", binFile));
        Ok(Put(fnm, "Value", "renamed.dat"));
        Ok(Method(chAtt, "Update"));

        // Direct FileData.Value put fails 3001 (DAO.Field, IErrorInfo); FileName="bytes.bin" with FileData=Null succeeds with FileType="bin".
        Ok(Method(chAtt, "AddNew"));
        Failure putDataFail = Fail(Put(fd, "Value", new byte[] { 1, 2, 3 }));
        Assert.Equal(3001, putDataFail.Number);
        Assert.Equal("DAO.Field", putDataFail.Source);
        Assert.True(putDataFail.PublishesErrorInfo);
        Ok(Put(fnm, "Value", "bytes.bin"));
        Ok(Method(chAtt, "Update"));

        // Duplicate FileName fails 3820 (0x800A0EEC, DAO.Recordset, HelpContext=-1).
        Ok(Method(chAtt, "AddNew"));
        Ok(Put(fnm, "Value", "bytes.bin"));
        Failure dupAtt = Fail(Method(chAtt, "Update"));
        Assert.Equal(3820, dupAtt.Number);
        Assert.Equal(unchecked((int)0x800A0EEC), dupAtt.Scode);
        Assert.Equal("DAO.Recordset", dupAtt.Source);
        Assert.Null(dupAtt.HelpFile);
        Assert.Equal(-1, dupAtt.HelpContext);
        Ok(Method(chAtt, "CancelUpdate"));

        // Duplicate MV text value also fails 3820; AddNew+Update preserves pre-AddNew current row (edit-parent-update-vs-cancel seq 12-25).
        DispatchObject chTags = Recover<DispatchObject>(Ok(Get(FieldObj(rs, "Tags"), "Value")));
        DispatchObject tv = FieldObj(chTags, "Value");
        Ok(Method(chTags, "AddNew"));
        Ok(Put(tv, "Value", "alpha"));
        Ok(Method(chTags, "Update"));
        Ok(Method(chTags, "MoveFirst"));
        Assert.Equal("alpha", TextValue(Ok(Get(tv, "Value"))));
        Ok(Method(chTags, "AddNew"));
        Ok(Put(tv, "Value", "beta"));
        Ok(Method(chTags, "Update"));
        Assert.Equal(2, Int32Value(Ok(Get(chTags, "RecordCount"))));
        Assert.Equal("alpha", TextValue(Ok(Get(tv, "Value"))));
        Ok(Method(chTags, "AddNew"));
        Ok(Put(tv, "Value", "alpha"));
        Failure dupTag = Fail(Method(chTags, "Update"));
        Assert.Equal(3820, dupTag.Number);
        Assert.Equal(unchecked((int)0x800A0EEC), dupTag.Scode);
        Ok(Method(chTags, "CancelUpdate"));

        // Parent Update() invalidates held child recordsets: RecordCount/MoveFirst fail 3420;
        // ch.Fields still returns S_OK while ch.Fields.Count fails 3420 from DAO.Recordset (edit-parent-update-vs-cancel seq 36-37).
        Ok(Method(rs, "Update"));
        Assert.Equal(3420, Fail(Get(chAtt, "RecordCount")).Number);
        Assert.Equal(3420, Fail(Method(chAtt, "MoveFirst")).Number);
        Assert.Equal(3420, Fail(Get(chTags, "RecordCount")).Number);
        DispatchObject invalidatedFields = Recover<DispatchObject>(Ok(Get(chTags, "Fields")));
        Failure invFieldsCount = Fail(Get(invalidatedFields, "Count"));
        Assert.Equal(3420, invFieldsCount.Number);
        Assert.Equal("DAO.Recordset", invFieldsCount.Source);
        Ok(Method(rs, "Close"));

        // Fresh read checks IdxFKPrimaryScalar order ("bytes.bin" before "renamed.dat"), FileType derivation, and lazy RecordCount (1 -> 2).
        SelectRecordsetObject rsRead = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM T WHERE Name = 'p1'", 2)));
        DispatchObject chRead = Recover<DispatchObject>(Ok(Get(FieldObj(rsRead, "Att"), "Value")));
        Assert.Equal(1, Int32Value(Ok(Get(chRead, "RecordCount"))));
        Assert.Equal("bytes.bin", TextValue(Ok(Get(FieldObj(chRead, "FileName"), "Value"))));
        Assert.Equal("bin", TextValue(Ok(Get(FieldObj(chRead, "FileType"), "Value"))));
        Assert.Null(NullableBytesOrNull(Ok(Get(FieldObj(chRead, "FileData"), "Value"))));
        Ok(Method(chRead, "MoveNext"));
        Assert.Equal("renamed.dat", TextValue(Ok(Get(FieldObj(chRead, "FileName"), "Value"))));
        Assert.Equal("dat", TextValue(Ok(Get(FieldObj(chRead, "FileType"), "Value"))));
        Ok(Method(chRead, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(chRead, "EOF"))));
        Assert.Equal(2, Int32Value(Ok(Get(chRead, "RecordCount"))));
        Ok(Method(chRead, "Close"));
        Ok(Method(rsRead, "Close"));
    }

    [Fact]
    public void Cluster1_all_complex_scalar_types_102_to_109_on_accdb_and_refused_neighbours()
    {
        // evidence/r-fix-cat-txn/create-cx-types-accdb (4bc0cb15ada7)
        DBEngineObject eng = OpenEngine();
        string dbPath = TempPath(".accdb");
        DatabaseObject db = CreateDb(eng, dbPath, DbVersion120);

        (string Table, int DaoType, object FirstVal, object SecondVal, bool ExpectSecondFirst)[] cases =
        [
            ("MByte", 102, (byte)1, (byte)255, false),
            ("MInteger", 103, (short)-1, (short)32767, false),
            ("MLong", 104, -1, int.MaxValue, false),
            ("MSingle", 105, 1.5f, -0.0f, true),
            ("MDouble", 106, 0.1d, 1e300d, false),
            ("MGuid", 107, "{00112233-4455-6677-8899-AABBCCDDEEFF}", "{FFFFFFFF-FFFF-FFFF-FFFF-FFFFFFFFFFFF}", false),
            ("MText", 109, "alpha", "Bä€", false),
        ];

        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        foreach (var c in cases)
        {
            Ok(Method(db, "Execute", $"CREATE TABLE {c.Table} (ID COUNTER CONSTRAINT PK_{c.Table} PRIMARY KEY, Name TEXT(20))", 128));
            Ok(Method(tdfs, "Refresh"));
            DispatchObject td = Item(tdfs, c.Table);
            DispatchObject f = Recover<DispatchObject>(Ok(Method(td, "CreateField", "V", c.DaoType)));
            Ok(Method(Recover<DispatchObject>(Ok(Get(td, "Fields"))), "Append", f));
            Ok(Method(db, "Execute", $"INSERT INTO {c.Table} (Name) VALUES ('p1')", 128));

            SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", $"SELECT * FROM {c.Table} WHERE Name = 'p1'", 2)));
            Ok(Method(rs, "Edit"));
            DispatchObject ch = Recover<DispatchObject>(Ok(Get(FieldObj(rs, "V"), "Value")));
            DispatchObject fv = FieldObj(ch, "Value");
            Ok(Method(ch, "AddNew"));
            Ok(Put(fv, "Value", c.FirstVal));
            Ok(Method(ch, "Update"));
            Ok(Method(ch, "AddNew"));
            Ok(Put(fv, "Value", c.SecondVal));
            Ok(Method(ch, "Update"));
            Ok(Method(ch, "Close"));
            Ok(Method(rs, "Update"));
            Ok(Method(rs, "Close"));

            SelectRecordsetObject rsCheck = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", $"SELECT * FROM {c.Table} WHERE Name = 'p1'", 2)));
            DispatchObject chCheck = Recover<DispatchObject>(Ok(Get(FieldObj(rsCheck, "V"), "Value")));
            Assert.Equal(1, Int32Value(Ok(Get(chCheck, "RecordCount"))));
            if (c.DaoType == 105)
            {
                // create-cx-types-accdb call 408[0]: IdxFKPrimaryScalar orders -0 before 1.5.
                Assert.Equal(0.0f, SingleValue(Ok(Get(FieldObj(chCheck, "Value"), "Value"))));
                Ok(Method(chCheck, "MoveNext"));
                Assert.Equal(1.5f, SingleValue(Ok(Get(FieldObj(chCheck, "Value"), "Value"))));
            }
            else
            {
                Ok(Method(chCheck, "MoveNext"));
            }
            Ok(Method(chCheck, "MoveNext"));
            Assert.True(BoolValue(Ok(Get(chCheck, "EOF"))));
            Assert.Equal(2, Int32Value(Ok(Get(chCheck, "RecordCount"))));
            Ok(Method(chCheck, "Close"));
            Ok(Method(rsCheck, "Close"));
        }

        // dbComplexDecimal (108): scale=0 rejects fractional Decimal/Currency with 3759 (DAO.Field, IErrorInfo), subsequent Update -> 3058.
        Ok(Method(db, "Execute", "CREATE TABLE MDecimal (ID COUNTER CONSTRAINT PK_MDecimal PRIMARY KEY, Name TEXT(20))", 128));
        Ok(Method(tdfs, "Refresh"));
        DispatchObject tdDec = Item(tdfs, "MDecimal");
        Ok(Method(Recover<DispatchObject>(Ok(Get(tdDec, "Fields"))), "Append", Recover<DispatchObject>(Ok(Method(tdDec, "CreateField", "V", 108)))));
        Ok(Method(db, "Execute", "INSERT INTO MDecimal (Name) VALUES ('p1')", 128));
        SelectRecordsetObject rsDec = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM MDecimal WHERE Name = 'p1'", 2)));
        Ok(Method(rsDec, "Edit"));
        DispatchObject chDec = Recover<DispatchObject>(Ok(Get(FieldObj(rsDec, "V"), "Value")));
        Ok(Method(chDec, "AddNew"));
        Failure truncFail = Fail(Put(FieldObj(chDec, "Value"), "Value", 12345.6789m));
        Assert.Equal(3759, truncFail.Number);
        Assert.Equal("DAO.Field", truncFail.Source);
        Assert.True(truncFail.PublishesErrorInfo);
        Failure decNullFail = Fail(Method(chDec, "Update"));
        Assert.True(decNullFail.Number == 3058, $"Expected 3058, got {decNullFail.Kind} {decNullFail.Number}: {decNullFail.Description}");
        Ok(Method(chDec, "CancelUpdate"));
        Ok(Method(chDec, "Close"));
        Ok(Method(rsDec, "Update"));
        Ok(Method(rsDec, "Close"));

        // Refused neighbour: MDB CreateField with complex type 102 remains NotModelled.DaoCreateFieldComplexType.
        string mdbPath = TempPath(".mdb");
        DatabaseObject mdb = CreateDb(eng, mdbPath, DbVersion40);
        Ok(Method(mdb, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY)", 128));
        DispatchObject mdbTdfs = Recover<DispatchObject>(Ok(Get(mdb, "TableDefs")));
        Ok(Method(mdbTdfs, "Refresh"));
        Failure mdbCxFail = Fail(Method(Item(mdbTdfs, "T"), "CreateField", "V", 102));
        Assert.Equal(FailureKind.NotModelled, mdbCxFail.Kind);
        Assert.StartsWith("NotModelled.DaoCreateFieldComplexType:", mdbCxFail.Description, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // Cluster 2: Calculated Columns & Hidden Complex TableDefs
    // -------------------------------------------------------------------------

    [Fact]
    public void Cluster2_calculated_admission_3859_attached_append_live_edit_and_hidden_complex_tabledefs()
    {
        // evidence/r-cplx-rebuild/calc-admission, r-fix-cat-txn/calc-admission-refreshed,
        // r-cplx-rebuild/create-cx-calc, calc-source-data-change, r-fix-cat-txn/cx-drop-complex-column-refreshed
        DBEngineObject eng = OpenEngine();
        string dbPath = TempPath(".accdb");
        DatabaseObject db = CreateDb(eng, dbPath, DbVersion120);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID COUNTER CONSTRAINT PK_T PRIMARY KEY, A LONG, B DOUBLE, S TEXT(30), D DATETIME)", 128));

        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tdfs, "Refresh"));
        DispatchObject td = Item(tdfs, "T");
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(td, "Fields")));

        // Disallowed expressions fail 3859 (0x800A0F13, DAO.TableDef, HelpFile=null, HelpContext=-1) without modifying the table.
        foreach ((string name, int type, string expr) in new (string, int, string)[]
        {
            ("BadNow", 8, "Now()"),
            ("BadDate", 8, "Date()"),
            ("BadDateAdd", 8, "DateAdd(\"d\",1,[D])"),
            ("BadCCur", 5, "CCur([A])*1.1"),
        })
        {
            DispatchObject badF = Recover<DispatchObject>(Ok(Method(td, "CreateField", name, type)));
            Ok(Put(badF, "Expression", expr));
            Failure f3859 = Fail(Method(flds, "Append", badF));
            Assert.Equal(3859, f3859.Number);
            Assert.Equal(unchecked((int)0x800A0F13), f3859.Scode);
            Assert.Equal("DAO.TableDef", f3859.Source);
            Assert.Equal($"The expression {expr} cannot be used in a calculated column.", f3859.Description);
            Assert.Null(f3859.HelpFile);
            Assert.Equal(-1, f3859.HelpContext);
        }

        // Qualified table ref -> 3867 (0x800A0F1B); self-ref -> 3866 (0x800A0F1A) (calc-admission-refreshed seq 678 & 837).
        DispatchObject fOtherTbl = Recover<DispatchObject>(Ok(Method(td, "CreateField", "BadOther", 4)));
        Ok(Put(fOtherTbl, "Expression", "[T].[A]"));
        Failure f3867 = Fail(Method(flds, "Append", fOtherTbl));
        Assert.Equal(3867, f3867.Number);
        Assert.Equal(unchecked((int)0x800A0F1B), f3867.Scode);
        Assert.Equal("DAO.TableDef", f3867.Source);
        Assert.Equal("The expression cannot be saved because it refers to another table.", f3867.Description);
        Assert.Null(f3867.HelpFile);
        Assert.Equal(-1, f3867.HelpContext);

        DispatchObject fSelf = Recover<DispatchObject>(Ok(Method(td, "CreateField", "X", 4)));
        Ok(Put(fSelf, "Expression", "[X]+1"));
        Failure f3866 = Fail(Method(flds, "Append", fSelf));
        Assert.Equal(3866, f3866.Number);
        Assert.Equal(unchecked((int)0x800A0F1A), f3866.Scode);
        Assert.Equal("DAO.TableDef", f3866.Source);
        Assert.Equal("The expression cannot be saved because it refers to itself.", f3866.Description);
        Assert.Null(f3866.HelpFile);
        Assert.Equal(-1, f3866.HelpContext);

        // Admitted calculated columns append cleanly on empty ACCDB table (create-cx-calc).
        DispatchObject fCLong = Recover<DispatchObject>(Ok(Method(td, "CreateField", "C_long", 4)));
        Ok(Put(fCLong, "Expression", "[A]*2"));
        Ok(Method(flds, "Append", fCLong));

        DispatchObject fCDouble = Recover<DispatchObject>(Ok(Method(td, "CreateField", "C_double", 7)));
        Ok(Put(fCDouble, "Expression", "[B]*2"));
        Ok(Method(flds, "Append", fCDouble));

        DispatchObject fCText = Recover<DispatchObject>(Ok(Method(td, "CreateField", "C_text", 10, 40)));
        Ok(Put(fCText, "Expression", "[S] & \"-x\""));
        Ok(Method(flds, "Append", fCText));

        DispatchObject fCBool = Recover<DispatchObject>(Ok(Method(td, "CreateField", "C_bool", 1)));
        Ok(Put(fCBool, "Expression", "[A]>1"));
        Ok(Method(flds, "Append", fCBool));

        DispatchObject fCDec = Recover<DispatchObject>(Ok(Method(td, "CreateField", "C_dec", 20)));
        Ok(Put(fCDec, "Expression", "[A]/7"));
        Ok(Method(flds, "Append", fCDec));

        DispatchObject fCIif = Recover<DispatchObject>(Ok(Method(td, "CreateField", "C_iif", 10, 20)));
        Ok(Put(fCIif, "Expression", "IIf([A] Is Null,\"null\",\"set\")"));
        Ok(Method(flds, "Append", fCIif));

        // Insert a row and verify live calculated evaluation during Edit before Update (calc-source-data-change call 29).
        Ok(Method(db, "Execute", "INSERT INTO T (A, B, S, D) VALUES (100, 1.5, 'abc', #2024-01-02#)", 128));
        SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM T WHERE ID = 1", 2)));
        Assert.Equal(200, Int32Value(Ok(Get(FieldObj(rs, "C_long"), "Value"))));
        Assert.Equal("abc-x", TextValue(Ok(Get(FieldObj(rs, "C_text"), "Value"))));
        Assert.True(BoolValue(Ok(Get(FieldObj(rs, "C_bool"), "Value"))));
        Assert.Equal("set", TextValue(Ok(Get(FieldObj(rs, "C_iif"), "Value"))));

        Ok(Method(rs, "Edit"));
        Ok(Put(FieldObj(rs, "A"), "Value", 7));
        Assert.Equal(14, Int32Value(Ok(Get(FieldObj(rs, "C_long"), "Value"))));
        Ok(Method(rs, "CancelUpdate"));
        Assert.Equal(200, Int32Value(Ok(Get(FieldObj(rs, "C_long"), "Value"))));
        Ok(Method(rs, "Close"));

        // Refused neighbour: appending an admitted calculated column on a non-empty table stays refused.
        DispatchObject fLate = Recover<DispatchObject>(Ok(Method(td, "CreateField", "C_late", 4)));
        Ok(Put(fLate, "Expression", "[A]+1"));
        Failure nonEmptyRefusal = Fail(Method(flds, "Append", fLate));
        Assert.Equal(FailureKind.NotImplemented, nonEmptyRefusal.Kind);

        // Appending a complex column hides its f_* backing table from db.TableDefs (cx-drop-complex-column-refreshed call 63: Count=6).
        Ok(Method(flds, "Append", Recover<DispatchObject>(Ok(Method(td, "CreateField", "Tags", 109)))));
        Ok(Method(tdfs, "Refresh"));
        Assert.Equal((short)6, Int16Value(Ok(Get(tdfs, "Count"))));
    }

    // -------------------------------------------------------------------------
    // Cluster 3: Encryption & Linked Tables
    // -------------------------------------------------------------------------

    [Fact]
    public void Cluster3_create_enc_accdb_130_fails_3001_and_newpassword_after_querydef_succeeds_accdb_and_mdb()
    {
        // evidence/r-enc-link/create-enc-accdb-enc call 4; create-enc-accdb-newpwd & create-enc-mdb-newpwd call 32
        DBEngineObject eng = OpenEngine();

        string badPath = TempPath(".accdb");
        Failure enc130 = Fail(Method(eng, "CreateDatabase", badPath, DbLangGeneral, DbVersion120 | DbEncrypt));
        Assert.Equal(3001, enc130.Number);
        Assert.Equal("DAO.Workspace", enc130.Source);
        Assert.False(File.Exists(badPath));

        foreach ((int version, string ext) in new[] { (DbVersion120, ".accdb"), (DbVersion40, ".mdb") })
        {
            string path = TempPath(ext);
            DatabaseObject db = CreateDb(eng, path, version);
            Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, S TEXT(50))", 128));
            Ok(Method(db, "Execute", "INSERT INTO T (ID, S) VALUES (1, 'r1')", 128));
            _ = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef", "Q_T", "SELECT ID, S FROM T ORDER BY ID;")));
            Ok(Method(db, "NewPassword", "", "secret2"));
            Ok(Method(db, "Close"));

            // Reopening without password fails 3031; reopening with secret2 succeeds and reads rows.
            Assert.Equal(3031, Fail(Method(eng, "OpenDatabase", path, false, false)).Number);
            DatabaseObject reopened = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", path, false, false, ";PWD=secret2")));
            SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(reopened, "OpenRecordset", "SELECT S FROM T WHERE ID = 1", 4)));
            Assert.Equal("r1", TextValue(Ok(Get(FieldObj(rs, "S"), "Value"))));
            Ok(Method(rs, "Close"));
            Ok(Method(reopened, "Close"));
        }
    }

    [Fact]
    public void Cluster3_linked_dbAttachSavePWD_credentials_refreshlink_and_cross_handle_ddl_lock()
    {
        // evidence/r-enc-link/create-linked, link-credentials, meta-source-absent,
        // evidence/r-fix-cat-txn/link-relink-bad-targets-own-link & link-schema-change-own-source
        DBEngineObject eng = OpenEngine();
        string srcPath = TempPath(".accdb");
        string srcPwdPath = TempPath(".accdb");
        string hostPath = TempPath(".accdb");

        DatabaseObject src = CreateDb(eng, srcPath, DbVersion120);
        Ok(Method(src, "Execute", "CREATE TABLE SRC (ID LONG CONSTRAINT PK_SRC PRIMARY KEY, V TEXT(20))", 128));
        Ok(Method(src, "Execute", "INSERT INTO SRC (ID, V) VALUES (1, 'plain')", 128));
        Ok(Method(src, "Close"));

        DatabaseObject srcPwd = CreateDb(eng, srcPwdPath, DbVersion120);
        Ok(Method(srcPwd, "Execute", "CREATE TABLE SRC (ID LONG CONSTRAINT PK_SRC PRIMARY KEY, V TEXT(20))", 128));
        Ok(Method(srcPwd, "Execute", "INSERT INTO SRC (ID, V) VALUES (1, 'secret-row')", 128));
        Ok(Method(srcPwd, "NewPassword", "", "secret1"));
        Ok(Method(srcPwd, "Close"));

        DatabaseObject host = CreateDb(eng, hostPath, DbVersion120);
        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(host, "TableDefs")));

        // Append LK (plain) and LKP (password-protected with dbAttachSavePWD).
        DispatchObject lkDraft = Recover<DispatchObject>(Ok(Method(host, "CreateTableDef", "LK", 0, "SRC", $";DATABASE={srcPath}")));
        Ok(Method(tdfs, "Append", lkDraft));
        Assert.Equal(DbAttachedTable, Int32Value(Ok(Get(lkDraft, "Attributes"))));

        DispatchObject lkpDraft = Recover<DispatchObject>(Ok(Method(host, "CreateTableDef", "LKP", 0, "SRC", $";DATABASE={srcPwdPath};PWD=secret1")));
        Ok(Put(lkpDraft, "Attributes", DbAttachSavePwd));
        Assert.Equal(DbAttachSavePwd, Int32Value(Ok(Get(lkpDraft, "Attributes"))));
        Ok(Method(tdfs, "Append", lkpDraft));
        Assert.Equal(DbAttachedTable | DbAttachSavePwd, Int32Value(Ok(Get(lkpDraft, "Attributes"))));

        // TableDefs.Refresh clears session linked-Connect overrides (link-relink-bad-targets-own-link call 23).
        Ok(Method(tdfs, "Refresh"));
        DispatchObject lk = Item(tdfs, "LK");
        DispatchObject lkp = Item(tdfs, "LKP");
        Assert.Equal($";DATABASE={Path.GetFullPath(srcPath)}", TextValue(Ok(Get(lk, "Connect"))));
        Assert.Equal($"MS Access;PWD=secret1;DATABASE={Path.GetFullPath(srcPwdPath)}", TextValue(Ok(Get(lkp, "Connect"))));
        Assert.Equal(DbAttachedTable | DbAttachSavePwd, Int32Value(Ok(Get(lkp, "Attributes"))));

        // RefreshLink with extra key ;FOO=bar;DATABASE=... succeeds (link-relink-bad-targets-own-link call 60).
        Ok(Put(lk, "Connect", $";FOO=bar;DATABASE={srcPath}"));
        Ok(Method(lk, "RefreshLink"));

        // RefreshLink with wrong or omitted password fails 3031 (DAO.TableDef), leaving persisted LKP usable for SELECT.
        Ok(Put(lkp, "Connect", $";DATABASE={srcPwdPath};PWD=wrong-pass"));
        Failure wrongPwd = Fail(Method(lkp, "RefreshLink"));
        Assert.Equal(3031, wrongPwd.Number);
        Assert.Equal("DAO.TableDef", wrongPwd.Source);
        Assert.Equal("Not a valid password.", wrongPwd.Description);

        Ok(Put(lkp, "Connect", $";DATABASE={srcPwdPath}"));
        Failure noPwd = Fail(Method(lkp, "RefreshLink"));
        Assert.Equal(3031, noPwd.Number);
        Assert.Equal("DAO.TableDef", noPwd.Source);

        SelectRecordsetObject rsLkp = Recover<SelectRecordsetObject>(Ok(Method(host, "OpenRecordset", "SELECT V FROM LKP ORDER BY ID", 4)));
        Assert.Equal("secret-row", TextValue(Ok(Get(FieldObj(rsLkp, "V"), "Value"))));
        Ok(Method(rsLkp, "Close"));

        Ok(Put(lkp, "Connect", $";DATABASE={srcPwdPath};PWD=secret1"));
        Ok(Method(lkp, "RefreshLink"));

        // Cross-handle DDL lock: holding open recordset over LK locks SRC against ALTER TABLE on source DB (3211).
        RecordsetObject rsLk = Recover<RecordsetObject>(Ok(Method(host, "OpenRecordset", "LK", 2)));
        DatabaseObject srcOpen = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", srcPath, false, false)));
        Failure lock3211 = Fail(Method(srcOpen, "Execute", "ALTER TABLE SRC ADD COLUMN X LONG", 128));
        Assert.Equal(3211, lock3211.Number);
        Assert.Equal("DAO.Database", lock3211.Source);
        Ok(Method(rsLk, "Close"));
        Ok(Method(srcOpen, "Execute", "ALTER TABLE SRC ADD COLUMN X LONG", 128));
        Ok(Method(srcOpen, "Close"));
        // Append a second link to srcPwdPath WITHOUT dbAttachSavePWD: after reopen it must NOT borrow LKP's saved password (3031).
        DispatchObject lkpNoPwdDraft = Recover<DispatchObject>(Ok(Method(host, "CreateTableDef", "LKP_NoPwd", 0, "SRC", $";DATABASE={srcPwdPath};PWD=secret1")));
        Ok(Method(tdfs, "Append", lkpNoPwdDraft));
        Ok(Method(host, "Close"));

        DatabaseObject hostCheckPwd = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", hostPath, false, false)));
        Failure noPwdLinkFail = Fail(Method(hostCheckPwd, "OpenRecordset", "LKP_NoPwd", 2));
        Assert.Equal(3031, noPwdLinkFail.Number);
        Assert.Equal("Not a valid password.", noPwdLinkFail.Description);
        Ok(Method(hostCheckPwd, "Close"));

        // meta-source-absent: after deleting password-protected source, host still reports Attributes=0x40020000 and full Connect.
        File.Delete(srcPwdPath);
        DatabaseObject hostReopened = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", hostPath, false, false)));
        DispatchObject lkpAbsent = Item(Recover<DispatchObject>(Ok(Get(hostReopened, "TableDefs"))), "LKP");
        Assert.Equal(DbAttachedTable | DbAttachSavePwd, Int32Value(Ok(Get(lkpAbsent, "Attributes"))));
        Assert.Equal($"MS Access;PWD=secret1;DATABASE={Path.GetFullPath(srcPwdPath)}", TextValue(Ok(Get(lkpAbsent, "Connect"))));
        Ok(Method(hostReopened, "Close"));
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

    private DatabaseObject CreateDb(DBEngineObject eng, string path, int version) =>
        Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, DbLangGeneral, version)));

    private string TempPath(string ext)
    {
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-w96-{Guid.NewGuid():N}{ext}");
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
            case DBNull:
                cell->Vt = (ushort)VarType.Null;
                break;
            case bool b:
                cell->Vt = (ushort)VarType.Bool;
                cell->Int64 = b ? -1 : 0;
                break;
            case byte u8:
                cell->Vt = (ushort)VarType.UI1;
                cell->Int64 = u8;
                break;
            case short s16:
                cell->Vt = (ushort)VarType.I2;
                cell->Int64 = s16;
                break;
            case int i:
                cell->Vt = (ushort)VarType.I4;
                cell->Int64 = i;
                break;
            case float f:
                cell->Vt = (ushort)VarType.R4;
                cell->Int64 = BitConverter.SingleToInt32Bits(f);
                break;
            case double d:
                cell->Vt = (ushort)VarType.R8;
                cell->Double = d;
                break;
            case decimal dec:
                cell->Vt = (ushort)VarType.Currency;
                cell->Int64 = decimal.ToOACurrency(dec);
                break;
            case string str:
                cell->Vt = (ushort)VarType.Bstr;
                cell->Pointer = Marshal.StringToBSTR(str);
                break;
            case byte[] bytes:
                nint arr = SafeArrays.Create(VarType.UI1, (0, bytes.Length));
                bytes.CopyTo(new Span<byte>(SafeArrays.ElementPointer(arr, 0), bytes.Length));
                cell->Vt = (ushort)(VarType.Array | VarType.UI1);
                cell->Pointer = arr;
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

    private static short Int16Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I2, (VarType)v.Vt);
        short value = unchecked((short)v.Int64);
        result.ReleaseUntaken();
        return value;
    }

    private static int Int32Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I4, (VarType)v.Vt);
        int value = unchecked((int)v.Int64);
        result.ReleaseUntaken();
        return value;
    }

    private static bool BoolValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bool, (VarType)v.Vt);
        bool value = (short)v.Int64 != 0;
        result.ReleaseUntaken();
        return value;
    }

    private static float SingleValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.R4, (VarType)v.Vt);
        float value = BitConverter.Int32BitsToSingle(unchecked((int)v.Int64));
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

    private static byte[]? NullableBytesOrNull(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        if ((VarType)v.Vt == VarType.Null)
        {
            result.ReleaseUntaken();
            return null;
        }
        Assert.Equal((ushort)(VarType.Array | VarType.UI1), v.Vt);
        (int Lower, int Count)[] shape = SafeArrays.Shape(v.Pointer);
        int count = checked((int)SafeArrays.ElementCount(shape));
        byte[] bytes = new ReadOnlySpan<byte>(SafeArrays.ElementPointer(v.Pointer, shape[0].Lower), count).ToArray();
        result.ReleaseUntaken();
        return bytes;
    }
}
