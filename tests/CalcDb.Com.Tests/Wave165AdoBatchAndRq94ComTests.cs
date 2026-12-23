using System.Runtime.InteropServices;

using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Values;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoFieldObject = CalcDb.Com.Ado.AdoFieldObject;
using AdoFieldsObject = CalcDb.Com.Ado.AdoFieldsObject;
using AdoPropertiesObject = CalcDb.Com.Ado.PropertiesObject;
using AdoPropertyObject = CalcDb.Com.Ado.PropertyObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using DaoDatabaseObject = CalcDb.Com.Dao.DatabaseObject;
using DaoPropertiesObject = CalcDb.Com.Dao.PropertiesObject;
using DaoPropertyObject = CalcDb.Com.Dao.PropertyObject;
using DaoWorkspaceObject = CalcDb.Com.Dao.WorkspaceObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 165 Track 2 (<c>R-ADO-1</c>, <c>R-CURSOR-1</c>, <c>R-DAO-1</c>):
/// replays and guards the COM closures backed by:
/// <list type="bullet">
/// <item><c>evidence/r-q93-ready-gate/ado-batch-edits-kept-pages-discriminator-accdb</c> (<c>1c60aa37fc.a1</c> calls 24-134)</item>
/// <item><c>evidence/r-q94-ready-gate/distinct-memo-and-w163-com-edges-accdb-mdb</c> (<c>8c2c193330.a1</c> calls 40-66, 129-168)</item>
/// <item><c>evidence/r-par-1/create-fold</c> (<c>5441f0887c.a1</c> call 825) and <c>evidence/r-par-1/create-fold2</c> (<c>d4013c5c6f.a1</c> call 726)</item>
/// <item><c>evidence/r-q94-ready-gate/realworld-vba-dao-ado-idioms-accdb-mdb</c> (<c>19c4f19c1c.a1</c> calls 260-272)</item>
/// </list>
/// </summary>
public sealed unsafe class Wave165AdoBatchAndRq94ComTests : IDisposable
{
    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const int DbVersion40 = 64;
    private const int DbVersion120 = 128;
    private const int DbFailOnError = 128;

    private readonly string _dir = Directory.CreateTempSubdirectory("calcdb-w165-com-").FullName;
    private readonly List<nint> _cells = [];
    private readonly List<nint> _held = [];
    private readonly Dictionary<ComObject, nint> _ptrs = new(ReferenceEqualityComparer.Instance);
    private readonly EngineState _engine = new(new HostBinding(0xDA0_1650, Standalone: true, 0, 0, 0, 0, 0));

    public void Dispose()
    {
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            Marshal.Release(_held[i]);
        }
        foreach (nint cell in _cells)
        {
            var v = (NativeVariant*)cell;
            if ((VarType)v->Vt == VarType.Bstr && v->Pointer != 0)
            {
                Marshal.FreeBSTR(v->Pointer);
            }
            NativeMemory.Free((void*)cell);
        }
        if (Directory.Exists(_dir))
        {
            try
            {
                Directory.Delete(_dir, recursive: true);
            }
            catch
            {
            }
        }
    }

    [Fact]
    public void Rq93_AdoBatchEdits_FilterFetchedRecords_CancelBatchCurrent_And_UpdateBatchScopes()
    {
        string dbPath = Path.Combine(_dir, "q93-p4-batch.accdb");
        DaoDatabaseObject db0 = CreateDaoDatabase(dbPath, DbVersion120);
        OkVoid(Method(db0, "Execute", "CREATE TABLE W (Id LONG CONSTRAINT PK_W PRIMARY KEY, V LONG, Name TEXT(20))", DbFailOnError));
        OkVoid(Method(db0, "Execute", "INSERT INTO W (Id, V, Name) VALUES (1, 10, 'one')", DbFailOnError));
        OkVoid(Method(db0, "Execute", "INSERT INTO W (Id, V, Name) VALUES (2, 20, 'two')", DbFailOnError));
        OkVoid(Method(db0, "Execute", "INSERT INTO W (Id, V, Name) VALUES (3, 30, 'three')", DbFailOnError));
        OkVoid(Method(db0, "Execute", "INSERT INTO W (Id, V, Name) VALUES (4, 40, 'four')", DbFailOnError));
        OkVoid(Method(db0, "Close"));

        AdoConnectionObject cn = OpenAceConnection(dbPath);
        AdoRecordsetObject rs = CreateAdoRecordset();
        OkVoid(Put(rs, "CursorLocation", 3));
        OkVoid(Method(rs, "Open", "SELECT Id, V, Name FROM W ORDER BY Id", cn, 3, 4, 1));
        Assert.Equal(4, Int32Val(Get(rs, "RecordCount")));

        AdoFieldsObject fs = As<AdoFieldsObject>(Get(rs, "Fields"));
        AdoFieldObject fId = As<AdoFieldObject>(Get(fs, "Item", "Id"));
        AdoFieldObject fV = As<AdoFieldObject>(Get(fs, "Item", "V"));
        AdoFieldObject fN = As<AdoFieldObject>(Get(fs, "Item", "Name"));

        // Calls 31-48: edit row 1, delete row 2, edit row 3, AddNew row 5.
        OkVoid(Put(fV, "Value", 11));
        OkVoid(Put(fN, "Value", "one_mod"));
        OkVoid(Method(rs, "Update"));
        Assert.Equal(2, Int32Val(Get(rs, "Status")));

        OkVoid(Method(rs, "MoveNext"));
        OkVoid(Method(rs, "Delete", 1));
        Assert.Equal(4, Int32Val(Get(rs, "Status")));

        OkVoid(Method(rs, "MoveNext"));
        OkVoid(Put(fV, "Value", 33));
        OkVoid(Put(fN, "Value", "three_mod"));
        OkVoid(Method(rs, "Update"));
        Assert.Equal(2, Int32Val(Get(rs, "Status")));

        OkVoid(Method(rs, "AddNew"));
        OkVoid(Put(fId, "Value", 5));
        OkVoid(Put(fV, "Value", 50));
        OkVoid(Put(fN, "Value", "five"));
        OkVoid(Method(rs, "Update"));
        Assert.Equal(1, Int32Val(Get(rs, "Status")));

        // Calls 49-53: Filter = 1 (4 pending rows including pending-deleted row 2) -> Filter = 3 keeps all 4 rows.
        OkVoid(Put(rs, "Filter", 1));
        Assert.Equal(4, Int32Val(Get(rs, "RecordCount")));

        Assert.False(BoolVal(Get(rs, "EOF")));
        Assert.Equal(2, Int32Val(Get(rs, "Status")));
        Assert.Equal(1, Int32Val(Get(fId, "Value")));
        OkVoid(Method(rs, "MoveNext"));

        Assert.False(BoolVal(Get(rs, "EOF")));
        Assert.Equal(4, Int32Val(Get(rs, "Status")));
        Failure delRead = Fail(Get(fId, "Value"));
        Assert.Equal(unchecked((int)0x80040E23), delRead.Scode);
        OkVoid(Method(rs, "MoveNext"));

        Assert.Equal(2, Int32Val(Get(rs, "Status")));
        Assert.Equal(3, Int32Val(Get(fId, "Value")));
        OkVoid(Method(rs, "MoveNext"));

        Assert.Equal(1, Int32Val(Get(rs, "Status")));
        Assert.Equal(5, Int32Val(Get(fId, "Value")));
        OkVoid(Method(rs, "MoveNext"));
        Assert.True(BoolVal(Get(rs, "EOF")));

        // Call 52-53 (CP50 stop): Filter = adFilterFetchedRecords (3) retains the pending-deleted row from Filter = 1.
        OkVoid(Put(rs, "Filter", 3));
        Assert.Equal(4, Int32Val(Get(rs, "RecordCount")));

        // Calls 54-61: Filter = 1, Clone has Filter = 0 (4 non-deleted rows) and Filter = 1 (4 pending rows).
        OkVoid(Put(rs, "Filter", 1));
        AdoRecordsetObject cl = As<AdoRecordsetObject>(Method(rs, "Clone"));
        Assert.Equal(0, Int32Val(Get(cl, "Filter")));
        Assert.Equal(4, Int32Val(Get(cl, "RecordCount")));
        OkVoid(Put(cl, "Filter", 1));
        Assert.Equal(4, Int32Val(Get(cl, "RecordCount")));
        OkVoid(Method(cl, "Close"));

        // Calls 63-72: CancelBatch(1) on Modified row 3 keeps RecordCount=4 under Filter=1, and Filter=2 shows row 3 (Status=8, V=30).
        OkVoid(Method(rs, "MoveFirst"));
        OkVoid(Method(rs, "MoveNext"));
        OkVoid(Method(rs, "MoveNext"));
        Assert.Equal(3, Int32Val(Get(fId, "Value")));
        Assert.Equal(2, Int32Val(Get(rs, "Status")));
        OkVoid(Method(rs, "CancelBatch", 1));
        Assert.Equal(4, Int32Val(Get(rs, "RecordCount")));
        OkVoid(Put(rs, "Filter", 2));
        Assert.Equal(1, Int32Val(Get(rs, "RecordCount")));
        Assert.Equal(8, Int32Val(Get(rs, "Status")));
        Assert.Equal(3, Int32Val(Get(fId, "Value")));
        Assert.Equal(30, Int32Val(Get(fV, "Value")));

        // Calls 77-89: string Filter = "Id = 1" refuses UpdateBatch(2) with 0x800A0C93; UpdateBatch(1) commits and populates Filter=2.
        OkVoid(Put(rs, "Filter", "Id = 1"));
        Assert.Equal(1, Int32Val(Get(rs, "RecordCount")));
        Failure ubGroupStr = Fail(Method(rs, "UpdateBatch", 2));
        Assert.Equal(unchecked((int)0x800A0C93), ubGroupStr.Scode);
        Assert.Equal(2, Int32Val(Get(rs, "Status")));
        OkVoid(Method(rs, "UpdateBatch", 1));
        Assert.Equal(8, Int32Val(Get(rs, "Status")));
        OkVoid(Put(rs, "Filter", 2));
        Assert.Equal(1, Int32Val(Get(rs, "RecordCount")));
        Assert.Equal(8, Int32Val(Get(rs, "Status")));
        Assert.Equal(1, Int32Val(Get(fId, "Value")));
        Assert.Equal(11, Int32Val(Get(fV, "Value")));

        // Calls 90-94: Filter = 0 -> Filter = 1 (row 2 Deleted + row 5 New) -> UpdateBatch(2) succeeds.
        OkVoid(Put(rs, "Filter", 0));
        OkVoid(Put(rs, "Filter", 1));
        Assert.Equal(2, Int32Val(Get(rs, "RecordCount")));
        Assert.Equal(4, Int32Val(Get(rs, "Status")));
        Assert.Equal(unchecked((int)0x80040E23), Fail(Get(fId, "Value")).Scode);
        OkVoid(Method(rs, "MoveNext"));
        Assert.Equal(1, Int32Val(Get(rs, "Status")));
        Assert.Equal(5, Int32Val(Get(fId, "Value")));
        OkVoid(Method(rs, "UpdateBatch", 2));

        // Calls 99-119: modify row 4, UpdateBatch(3), verify Filter=2 (1 row), Filter=1 (0 rows), Filter=0 (4 rows).
        OkVoid(Put(rs, "Filter", 0));
        OkVoid(Method(rs, "MoveFirst"));
        OkVoid(Method(rs, "MoveNext"));
        OkVoid(Method(rs, "MoveNext"));
        Assert.Equal(4, Int32Val(Get(fId, "Value")));
        OkVoid(Put(fV, "Value", 44));
        OkVoid(Put(fN, "Value", "four_mod"));
        OkVoid(Method(rs, "Update"));
        OkVoid(Method(rs, "UpdateBatch", 3));

        OkVoid(Put(rs, "Filter", 2));
        Assert.Equal(1, Int32Val(Get(rs, "RecordCount")));
        Assert.Equal(4, Int32Val(Get(fId, "Value")));
        Assert.Equal(44, Int32Val(Get(fV, "Value")));
        OkVoid(Put(rs, "Filter", 1));
        Assert.Equal(0, Int32Val(Get(rs, "RecordCount")));
        OkVoid(Put(rs, "Filter", 0));
        Assert.Equal(4, Int32Val(Get(rs, "RecordCount")));
        OkVoid(Method(rs, "Close"));
        OkVoid(Method(cn, "Close"));

        // Calls 132-135: reopen with DAO snapshot and verify persisted rows.
        DaoDatabaseObject dbv = OpenDaoDatabase(dbPath, readOnly: true);
        SelectRecordsetObject rv = As<SelectRecordsetObject>(Method(dbv, "OpenRecordset", "SELECT Id, V, Name FROM W ORDER BY Id", 4));
        var actual = new List<(int Id, int V, string Name)>();
        while (!BoolVal(Get(rv, "EOF")))
        {
            actual.Add((Int32Val(Get(rv, "Collect", 0)), Int32Val(Get(rv, "Collect", 1)), TextVal(Get(rv, "Collect", 2))));
            OkVoid(Method(rv, "MoveNext"));
        }
        Assert.Equal([(1, 11, "one_mod"), (3, 30, "three"), (4, 44, "four_mod"), (5, 50, "five")], actual);
        OkVoid(Method(rv, "Close"));
        OkVoid(Method(dbv, "Close"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Rq94_DaoRecordset_ByRefMoveLast_And_MdbByRefMove_Replay_And_Refusals(bool isMdb)
    {
        string dbPath = Path.Combine(_dir, isMdb ? "q94-p1-byref.mdb" : "q94-p1-byref.accdb");
        DaoDatabaseObject db = CreateDaoDatabase(dbPath, isMdb ? DbVersion40 : DbVersion120);
        OkVoid(Method(db, "Execute", "CREATE TABLE TDist (Id LONG CONSTRAINT PK_TDist PRIMARY KEY)", DbFailOnError));
        for (int i = 1; i <= 7; i++)
        {
            OkVoid(Method(db, "Execute", $"INSERT INTO TDist (Id) VALUES ({i})", DbFailOnError));
        }

        SelectRecordsetObject rs = As<SelectRecordsetObject>(Method(db, "OpenRecordset", "SELECT Id FROM TDist ORDER BY Id", 2));

        int zeroI4 = 0;
        int oneI4 = 1;
        int negOneI4 = -1;
        short zeroI2 = 0;
        float zeroR4 = 0f;
        nint bstrZero = Marshal.StringToBSTR("0");
        nint bstrBad = Marshal.StringToBSTR("bad");
        nint bstrOne = Marshal.StringToBSTR("1");
        try
        {
            NativeVariant varZeroI4 = MakeI4(0);
            NativeVariant varOneI4 = MakeI4(1);
            NativeVariant varEmpty = default;
            NativeVariant varNull = new() { Vt = (ushort)VarType.Null };
            NativeVariant varBstrZero = new() { Vt = (ushort)VarType.Bstr, Pointer = bstrZero };
            NativeVariant varMissing = new() { Vt = (ushort)VarType.Error, Int64 = unchecked((uint)HResults.DISP_E_PARAMNOTFOUND) };

            // MoveLast(ByRef I4 0) typed and variant -> S_OK, lands on Id=7.
            OkVoid(Method(rs, "MoveFirst"));
            AssertInvokeOk(rs, "MoveLast", RawByRef(VarType.I4, (nint)(&zeroI4)));
            Assert.Equal(7, Int32Val(Get(rs, "Collect", 0)));

            OkVoid(Method(rs, "MoveFirst"));
            AssertInvokeOk(rs, "MoveLast", RawByRef(VarType.Variant, (nint)(&varZeroI4)));
            Assert.Equal(7, Int32Val(Get(rs, "Collect", 0)));

            // MoveLast(ByRef I4 1) typed and variant -> 3001 (0x800A0BB9), IErrorInfo absent, stays on Id=1.
            OkVoid(Method(rs, "MoveFirst"));
            AssertInvokeDaoError(rs, "MoveLast", unchecked((int)0x800A0BB9), "Invalid argument.", expectErrorInfo: false, RawByRef(VarType.I4, (nint)(&oneI4)));
            Assert.Equal(1, Int32Val(Get(rs, "Collect", 0)));

            OkVoid(Method(rs, "MoveFirst"));
            AssertInvokeDaoError(rs, "MoveLast", unchecked((int)0x800A0BB9), "Invalid argument.", expectErrorInfo: false, RawByRef(VarType.Variant, (nint)(&varOneI4)));
            Assert.Equal(1, Int32Val(Get(rs, "Collect", 0)));

            // MoveLast(ByRef Variant Empty) -> S_OK, lands on Id=7.
            OkVoid(Method(rs, "MoveFirst"));
            AssertInvokeOk(rs, "MoveLast", RawByRef(VarType.Variant, (nint)(&varEmpty)));
            Assert.Equal(7, Int32Val(Get(rs, "Collect", 0)));

            // MoveLast(ByRef BSTR "0") typed and variant -> S_OK, lands on Id=7.
            OkVoid(Method(rs, "MoveFirst"));
            AssertInvokeOk(rs, "MoveLast", RawByRef(VarType.Bstr, (nint)(&bstrZero)));
            Assert.Equal(7, Int32Val(Get(rs, "Collect", 0)));

            OkVoid(Method(rs, "MoveFirst"));
            AssertInvokeOk(rs, "MoveLast", RawByRef(VarType.Variant, (nint)(&varBstrZero)));
            Assert.Equal(7, Int32Val(Get(rs, "Collect", 0)));

            // MoveLast(ByRef BSTR "bad") -> 3421 (0x800A0D5D), IErrorInfo present, stays on Id=1.
            OkVoid(Method(rs, "MoveFirst"));
            AssertInvokeDaoError(rs, "MoveLast", unchecked((int)0x800A0D5D), "Data type conversion error.", expectErrorInfo: true, RawByRef(VarType.Bstr, (nint)(&bstrBad)));
            Assert.Equal(1, Int32Val(Get(rs, "Collect", 0)));

            // Unrecorded MoveLast ByRef and by-value VarTypes stay refused as NotModelled.MoveLastOptionsType.
            AssertInvokeNotModelled(rs, "MoveLast", "NotModelled.MoveLastOptionsType", RawByRef(VarType.I2, (nint)(&zeroI2)));
            AssertInvokeNotModelled(rs, "MoveLast", "NotModelled.MoveLastOptionsType", RawByRef(VarType.R4, (nint)(&zeroR4)));
            AssertInvokeNotModelled(rs, "MoveLast", "NotModelled.MoveLastOptionsType", RawByRef(VarType.Variant, (nint)(&varNull)));
            AssertInvokeNotModelled(rs, "MoveLast", "NotModelled.MoveLastOptionsType", varEmpty);
            AssertInvokeNotModelled(rs, "MoveLast", "NotModelled.MoveLastOptionsType", varBstrZero);

            // Jet 4 MDB (and ACCDB) ByRef I4 Move(1), Move(1 var), Move(0), Move(0 var), Move(-1), Move(1, Missing).
            OkVoid(Method(rs, "MoveFirst"));
            AssertInvokeOk(rs, "Move", RawByRef(VarType.I4, (nint)(&oneI4)));
            Assert.Equal(2, Int32Val(Get(rs, "Collect", 0)));
            AssertInvokeOk(rs, "Move", RawByRef(VarType.Variant, (nint)(&varOneI4)));
            Assert.Equal(3, Int32Val(Get(rs, "Collect", 0)));
            AssertInvokeOk(rs, "Move", RawByRef(VarType.I4, (nint)(&zeroI4)));
            Assert.Equal(3, Int32Val(Get(rs, "Collect", 0)));
            AssertInvokeOk(rs, "Move", RawByRef(VarType.Variant, (nint)(&varZeroI4)));
            Assert.Equal(3, Int32Val(Get(rs, "Collect", 0)));
            AssertInvokeOk(rs, "Move", RawByRef(VarType.I4, (nint)(&negOneI4)));
            Assert.Equal(2, Int32Val(Get(rs, "Collect", 0)));
            AssertInvokeOk(rs, "Move", RawByRef(VarType.I4, (nint)(&oneI4)), varMissing);
            Assert.Equal(3, Int32Val(Get(rs, "Collect", 0)));

            if (isMdb)
            {
                // Unrecorded MDB Move(ByRef BSTR) stays refused by name.
                AssertInvokeNotModelled(rs, "Move", "NotModelled.MoveArgumentType", RawByRef(VarType.Bstr, (nint)(&bstrOne)));
            }
        }
        finally
        {
            Marshal.FreeBSTR(bstrZero);
            Marshal.FreeBSTR(bstrBad);
            Marshal.FreeBSTR(bstrOne);
        }

        OkVoid(Method(rs, "Close"));
        OkVoid(Method(db, "Close"));
    }

    [Fact]
    public void RPar1_WritableAccdbSnapshot_FieldProperties_PrecisionScale_And_MdbRefusal()
    {
        // Replay evidence/r-par-1/create-fold (5441f0887c.a1 call 825: DAO CreateField("x", 20) -> Precision=38, Scale=0)
        // and evidence/r-par-1/create-fold2 (d4013c5c6f.a1 call 726: ADO DECIMAL(28, 4) -> Precision=28, Scale=4).
        string accdbPath = Path.Combine(_dir, "par1-snap-props.accdb");
        DaoDatabaseObject db = CreateDaoDatabase(accdbPath, DbVersion120);
        OkVoid(Method(db, "Execute", "CREATE TABLE FD1 (id LONG CONSTRAINT PK_FD1 PRIMARY KEY, g LONG)", DbFailOnError));
        DispatchObject tdefs = As<DispatchObject>(Get(db, "TableDefs"));
        DispatchObject td1 = As<DispatchObject>(Get(tdefs, "Item", "FD1"));
        DispatchObject td1Fields = As<DispatchObject>(Get(td1, "Fields"));
        DispatchObject xField = As<DispatchObject>(Method(td1, "CreateField", "x", 20));
        OkVoid(Method(td1Fields, "Append", xField));
        OkVoid(Method(db, "Execute", "CREATE TABLE FD2 (id LONG CONSTRAINT PK_FD2 PRIMARY KEY, g LONG)", DbFailOnError));
        OkVoid(Method(db, "Close"));

        AdoConnectionObject cn = OpenAceConnection(accdbPath);
        OkVoid(Method(cn, "Execute", "ALTER TABLE FD2 ADD COLUMN x DECIMAL(28, 4)"));
        OkVoid(Method(cn, "Close"));

        DaoDatabaseObject dbWritable = OpenDaoDatabase(accdbPath, readOnly: false);
        AssertWritableSnapshotProperties(dbWritable, "SELECT id, g, x FROM FD1", expectedPrecision: 38, expectedScale: 0);
        AssertWritableSnapshotProperties(dbWritable, "SELECT id, g, x FROM FD2", expectedPrecision: 28, expectedScale: 4);

        // Negative boundary (Gate 4 Finding #1): direct Field.* getters on FD1.x (which has stored LvProp Required=False)
        // stay refused by name as NotModelled.FieldProperties.StoredColumnProperties.
        SelectRecordsetObject fd1Snap = As<SelectRecordsetObject>(Method(dbWritable, "OpenRecordset", "SELECT id, g, x FROM FD1", 4));
        SelectFieldObject fd1X = As<SelectFieldObject>(Get(As<SelectFieldsObject>(Get(fd1Snap, "Fields")), "Item", 2));
        Failure directRefused = Fail(Get(fd1X, "AllowZeroLength"));
        Assert.Equal(FailureKind.NotModelled, directRefused.Kind);
        Assert.StartsWith("NotModelled.FieldProperties.StoredColumnProperties:", directRefused.Description, StringComparison.Ordinal);
        OkVoid(Method(fd1Snap, "Close"));
        OkVoid(Method(dbWritable, "Close"));

        // Negative boundary: writable MDB snapshot base column Properties remains refused by name.
        string mdbPath = Path.Combine(_dir, "par1-snap-props.mdb");
        DaoDatabaseObject mdb = CreateDaoDatabase(mdbPath, DbVersion40);
        OkVoid(Method(mdb, "Execute", "CREATE TABLE FM (id LONG)", DbFailOnError));
        SelectRecordsetObject mdbSnap = As<SelectRecordsetObject>(Method(mdb, "OpenRecordset", "SELECT id FROM FM", 4));
        SelectFieldsObject mdbFields = As<SelectFieldsObject>(Get(mdbSnap, "Fields"));
        SelectFieldObject mdbId = As<SelectFieldObject>(Get(mdbFields, "Item", 0));
        Failure mdbRefused = Fail(Get(mdbId, "Properties"));
        Assert.Equal(FailureKind.NotModelled, mdbRefused.Kind);
        Assert.StartsWith("NotModelled.FieldProperties.CursorType:", mdbRefused.Description, StringComparison.Ordinal);
        OkVoid(Method(mdbSnap, "Close"));
        OkVoid(Method(mdb, "Close"));
    }

    [Fact]
    public void Rq94_MdbSelectDynaset_Clone_And_Bookmark_Sharing_And_Depth1Refusal()
    {
        // Replay evidence/r-q94-ready-gate/realworld-vba-dao-ado-idioms-accdb-mdb (19c4f19c1c.a1 calls 260-272).
        string mdbPath = Path.Combine(_dir, "q94-p4-mdb-clone.mdb");
        DaoDatabaseObject db = CreateDaoDatabase(mdbPath, DbVersion40);
        OkVoid(Method(db, "Execute", "CREATE TABLE Items (Id LONG CONSTRAINT PK_Items PRIMARY KEY, Label TEXT(20))", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO Items (Id, Label) VALUES (1, 'Alpha')", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO Items (Id, Label) VALUES (2, 'Beta')", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO Items (Id, Label) VALUES (3, 'Gamma')", DbFailOnError));

        SelectRecordsetObject rs = As<SelectRecordsetObject>(Method(db, "OpenRecordset", "SELECT Id, Label FROM Items ORDER BY Id", 2));
        OkVoid(Method(rs, "MoveNext")); // Id=2
        Assert.Equal(2, Int32Val(Get(rs, "Collect", 0)));
        CallResult bmRes = Get(rs, "Bookmark");
        Assert.Null(bmRes.Failure);
        using OwnedVariant bm2 = bmRes.Value!;
        OkVoid(Method(rs, "MoveNext")); // Id=3
        Assert.Equal(3, Int32Val(Get(rs, "Collect", 0)));

        SelectRecordsetObject cl = As<SelectRecordsetObject>(Method(rs, "Clone"));
        Assert.Equal(1, Int32Val(Get(cl, "Collect", 0)));
        OkVoid(PutRaw(cl, "Bookmark", bm2.Pointer));
        Assert.Equal(2, Int32Val(Get(cl, "Collect", 0)));
        Assert.Equal(3, Int32Val(Get(rs, "Collect", 0)));
        OkVoid(Method(cl, "Close"));
        OkVoid(Method(rs, "Close"));

        // Negative boundary: Jet 4 MDB SELECT dynaset Clone inside BeginTrans (depth 1) remains refused by name.
        DaoWorkspaceObject ws = _engine.DefaultWorkspace;
        OkVoid(Method(ws, "BeginTrans"));
        SelectRecordsetObject txRs = As<SelectRecordsetObject>(Method(db, "OpenRecordset", "SELECT Id, Label FROM Items ORDER BY Id", 2));
        Failure txCloneFail = Fail(Method(txRs, "Clone"));
        Assert.Equal(FailureKind.NotModelled, txCloneFail.Kind);
        Assert.StartsWith("NotModelled.QueryRecordsetClone:", txCloneFail.Description, StringComparison.Ordinal);
        OkVoid(Method(txRs, "Close"));
        OkVoid(Method(ws, "Rollback"));
        OkVoid(Method(db, "Close"));
    }

    private void AssertWritableSnapshotProperties(DaoDatabaseObject db, string sql, short expectedPrecision, short expectedScale)
    {
        SelectRecordsetObject snap = As<SelectRecordsetObject>(Method(db, "OpenRecordset", sql, 4));
        SelectFieldsObject fields = As<SelectFieldsObject>(Get(snap, "Fields"));
        Assert.Equal((short)3, Int16Val(Get(fields, "Count")));

        for (int i = 0; i < 3; i++)
        {
            SelectFieldObject fld = As<SelectFieldObject>(Get(fields, "Item", i));
            DaoPropertiesObject props = As<DaoPropertiesObject>(Get(fld, "Properties"));
            DaoPropertyObject pPrec = As<DaoPropertyObject>(Get(props, "Item", "Precision"));
            DaoPropertyObject pScale = As<DaoPropertyObject>(Get(props, "Item", "Scale"));
            short wantPrec = i == 2 ? expectedPrecision : (short)1033;
            short wantScale = i == 2 ? expectedScale : (short)0;
            Assert.Equal(wantPrec, Int16Val(Get(pPrec, "Value")));
            Assert.Equal(wantScale, Int16Val(Get(pScale, "Value")));
            Failure dpFail = Fail(Get(props, "Item", "DecimalPlaces"));
            Assert.Equal(FailureKind.Dao, dpFail.Kind);
            Assert.Equal(3270, dpFail.Number);
            Assert.Equal("DAO.Properties", dpFail.Source);
        }

        OkVoid(Method(snap, "Close"));
    }

    private DaoDatabaseObject CreateDaoDatabase(string path, int versionOption) =>
        As<DaoDatabaseObject>(Method(_engine.DefaultWorkspace, "CreateDatabase", path, DbLangGeneral, versionOption));

    private DaoDatabaseObject OpenDaoDatabase(string path, bool readOnly) =>
        As<DaoDatabaseObject>(Method(_engine.DefaultWorkspace, "OpenDatabase", path, false, readOnly));

    private AdoConnectionObject OpenAceConnection(string path)
    {
        nint ptr;
        Assert.Equal(0, AdoConnectionObject.Create(_engine.Binding, 0, NativeRoute.IidIDispatch, &ptr));
        _held.Add(ptr);
        AdoConnectionObject cn = ComObject.Recover<AdoConnectionObject>(ptr);
        _ptrs[cn] = ptr;
        OkVoid(Put(cn, "Provider", "Microsoft.ACE.OLEDB.12.0"));
        AdoPropertiesObject props = As<AdoPropertiesObject>(Get(cn, "Properties"));
        AdoPropertyObject ds = As<AdoPropertyObject>(Get(props, "Item", "Data Source"));
        OkVoid(Put(ds, "Value", path));
        OkVoid(Method(cn, "Open"));
        return cn;
    }

    private AdoRecordsetObject CreateAdoRecordset()
    {
        nint ptr;
        Assert.Equal(0, AdoRecordsetObject.Create(_engine.Binding, 0, NativeRoute.IidIDispatch, &ptr));
        _held.Add(ptr);
        AdoRecordsetObject rs = ComObject.Recover<AdoRecordsetObject>(ptr);
        _ptrs[rs] = ptr;
        return rs;
    }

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

    private nint Arg(object? value)
    {
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        switch (value)
        {
            case null:
                v->Vt = (ushort)VarType.Null;
                break;
            case int i:
                v->Vt = (ushort)VarType.I4;
                v->Int64 = (uint)i;
                break;
            case short s:
                v->Vt = (ushort)VarType.I2;
                v->Int64 = (ushort)s;
                break;
            case bool b:
                v->Vt = (ushort)VarType.Bool;
                v->Int64 = b ? unchecked((ushort)(-1)) : 0;
                break;
            case string str:
                v->Vt = (ushort)VarType.Bstr;
                v->Pointer = Marshal.StringToBSTR(str);
                break;
            case ComObject obj:
                v->Vt = (ushort)VarType.Dispatch;
                v->Pointer = _ptrs[obj];
                break;
            default:
                throw new InvalidOperationException($"Unsupported test argument type {value.GetType().Name}");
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

    private static CallResult PutRaw(DispatchObject target, string name, NativeVariant* value) =>
        target.Run(target.Declaration.Member(name, InvokeKind.PropertyPut), [(nint)value]);

    private static void OkVoid(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        r.ReleaseUntaken();
        r.Value?.Dispose();
    }

    private static Failure Fail(CallResult r)
    {
        Assert.NotNull(r.Failure);
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return r.Failure!;
    }

    private static int Int32Val(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        if (r.HasScalar)
        {
            Assert.Equal(VarType.I4, (VarType)r.Scalar.Vt);
            return unchecked((int)r.Scalar.Int64);
        }
        using OwnedVariant v = r.Value!;
        Assert.Equal(VarType.I4, v.Type);
        return unchecked((int)v.Pointer->Int64);
    }

    private static short Int16Val(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        if (r.HasScalar)
        {
            Assert.Equal(VarType.I2, (VarType)r.Scalar.Vt);
            return unchecked((short)r.Scalar.Int64);
        }
        using OwnedVariant v = r.Value!;
        Assert.Equal(VarType.I2, v.Type);
        return unchecked((short)v.Pointer->Int64);
    }

    private static bool BoolVal(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        if (r.HasScalar)
        {
            Assert.Equal(VarType.Bool, (VarType)r.Scalar.Vt);
            return unchecked((short)r.Scalar.Int64) != 0;
        }
        using OwnedVariant v = r.Value!;
        Assert.Equal(VarType.Bool, v.Type);
        return unchecked((short)v.Pointer->Int64) != 0;
    }

    private static string TextVal(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        if (r.HasScalar)
        {
            Assert.Equal(VarType.Bstr, (VarType)r.Scalar.Vt);
            string s = r.Scalar.Pointer == 0 ? "" : (Marshal.PtrToStringBSTR(r.Scalar.Pointer) ?? "");
            r.ReleaseUntaken();
            return s;
        }
        using OwnedVariant v = r.Value!;
        Assert.Equal(VarType.Bstr, v.Type);
        return v.Pointer->Pointer == 0 ? "" : (Marshal.PtrToStringBSTR(v.Pointer->Pointer) ?? "");
    }

    private static NativeVariant MakeI4(int value) => new() { Vt = (ushort)VarType.I4, Int64 = (uint)value };

    private static NativeVariant RawByRef(VarType inner, nint ptr) => new() { Vt = (ushort)(VarType.ByRef | inner), Pointer = ptr };

    private static int InvokeLate(DispatchObject target, string name, out NativeVariant result, out ExcepInfo excep, out bool hasErrorInfo, params NativeVariant[] args)
    {
        result = default;
        excep = default;
        ClearErrorInfo();
        int dispId = 0;
        fixed (char* pName = name)
        {
            char* ptr = pName;
            Assert.Equal(HResults.S_OK, target.GetIds(&ptr, 1, &dispId));
        }
        NativeVariant[] reversed = new NativeVariant[args.Length];
        for (int i = 0; i < args.Length; i++)
        {
            reversed[args.Length - 1 - i] = args[i];
        }

        fixed (NativeVariant* pArgs = reversed)
        fixed (NativeVariant* pRes = &result)
        fixed (ExcepInfo* pEx = &excep)
        {
            DispParams dp = new()
            {
                Args = args.Length > 0 ? (nint)pArgs : 0,
                NamedArgs = 0,
                ArgCount = (uint)args.Length,
                NamedArgCount = 0,
            };
            uint argErr = 0;
            int hr = target.Invoke(dispId, (ushort)InvokeKind.Method, &dp, pRes, pEx, &argErr);
            hasErrorInfo = TakeHasErrorInfo();
            return hr;
        }
    }

    private static void AssertInvokeOk(DispatchObject target, string name, params NativeVariant[] args)
    {
        int hr = InvokeLate(target, name, out NativeVariant res, out ExcepInfo ex, out _, args);
        try
        {
            Assert.True(hr == HResults.S_OK, $"Expected S_OK from {name}, got 0x{hr:X8} (scode=0x{ex.Scode:X8} desc={ReadBstr(ex.Description)})");
        }
        finally
        {
            FreeExcepInfo(ref ex);
            ClearVariant(ref res);
        }
    }

    private static void AssertInvokeDaoError(DispatchObject target, string name, int expectedScode, string expectedDescription, bool expectErrorInfo, params NativeVariant[] args)
    {
        int hr = InvokeLate(target, name, out NativeVariant res, out ExcepInfo ex, out bool hasErrInfo, args);
        try
        {
            Assert.Equal(HResults.DISP_E_EXCEPTION, hr);
            Assert.Equal(expectedScode, ex.Scode);
            Assert.Equal(expectedDescription, ReadBstr(ex.Description));
            Assert.Equal(expectErrorInfo, hasErrInfo);
        }
        finally
        {
            FreeExcepInfo(ref ex);
            ClearVariant(ref res);
        }
    }

    private static void AssertInvokeNotModelled(DispatchObject target, string name, string expectedTag, params NativeVariant[] args)
    {
        int hr = InvokeLate(target, name, out NativeVariant res, out ExcepInfo ex, out _, args);
        try
        {
            Assert.Equal(HResults.DISP_E_EXCEPTION, hr);
            Assert.Equal(HResults.E_NOTIMPL, ex.Scode);
            Assert.StartsWith(expectedTag + ":", ReadBstr(ex.Description), StringComparison.Ordinal);
        }
        finally
        {
            FreeExcepInfo(ref ex);
            ClearVariant(ref res);
        }
    }

    private static string ReadBstr(nint ptr) => ptr == 0 ? "" : (Marshal.PtrToStringBSTR(ptr) ?? "");

    private static void FreeExcepInfo(ref ExcepInfo ex)
    {
        if (ex.Source != 0) Bstrs.Free(ex.Source);
        if (ex.Description != 0) Bstrs.Free(ex.Description);
        if (ex.HelpFile != 0) Bstrs.Free(ex.HelpFile);
        ex = default;
    }

    private static void ClearVariant(ref NativeVariant v)
    {
        if ((VarType)v.Vt == VarType.Bstr && v.Pointer != 0) Bstrs.Free(v.Pointer);
        else if ((VarType)v.Vt is VarType.Dispatch or VarType.Unknown && v.Pointer != 0) Marshal.Release(v.Pointer);
        v = default;
    }

    private static void ClearErrorInfo()
    {
        _ = OleAutGetErrorInfo(0, out nint p);
        if (p != 0) Marshal.Release(p);
    }

    private static bool TakeHasErrorInfo()
    {
        int hr = OleAutGetErrorInfo(0, out nint p);
        if (p != 0)
        {
            Marshal.Release(p);
            return hr == HResults.S_OK;
        }
        return false;
    }

    [DllImport("oleaut32.dll", EntryPoint = "GetErrorInfo")]
    private static extern int OleAutGetErrorInfo(uint dwReserved, out nint ppIErrorInfo);
}
