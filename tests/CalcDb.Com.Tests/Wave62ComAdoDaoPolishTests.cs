using System.Runtime.InteropServices;

using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Values;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using DaoRecordsetObject = CalcDb.Com.Dao.RecordsetObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Replay tests for W-09/W-08 COM ADO/DAO parity polish:
/// <list type="bullet">
/// <item>Deliverable 1 (<c>r-q-wire/thread-ado-data-read-main-sta</c>, <c>-new-mta</c> for <c>MAX(ID)</c> value;
/// generalized with <c>Count(4)</c>/<c>Min|Max</c> pattern in <c>r-ado-1b/fields-meta-expressions</c>):
/// <c>MIN/MAX(LONG)</c> ADO Field metadata (<c>Type=3</c>, <c>DefinedSize=4</c>, <c>Precision=10</c>,
/// <c>NumericScale=255</c>, <c>Attributes=122</c>).</item>
/// <item>Deliverable 2 (<c>r-str-ado-act/ado-open-provider-property</c>, <c>r-fix-wire-ado/ado-provider-pin-isolated</c>,
/// <c>r-q67-ready-gate/ado-provider-async-and-errors-accdb</c>): 14-item <c>MSDASQL</c> <c>Connection.Properties</c>,
/// pinning to <c>MSDASQL.1</c>, <c>0x800A0C94</c> on subsequent provider switch, and <c>NotModelled.AdoProvider</c> on <c>Open()</c>.</item>
/// <item>Deliverable 3 (<c>r-str-ado-act/ado-async</c>, <c>r-q2-wire/events-ado-async-main-sta</c>, <c>-new-mta</c>):
/// <c>Connection.Cancel()</c> on row-returning <c>Connection.Execute(..., adAsyncExecute)</c> completes without discarding rows,
/// and fast <c>adAsyncExecute</c> queries report immediate <c>State == 5</c>.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave62ComAdoDaoPolishTests : IDisposable
{
    private const string AdoMiscMainAccdb = "8ce44b486c3496e0903cdeae890bbe83fc1709ca82f353ca7c0175c34a91fbea"; // r-q-ado-misc-main.accdb
    private const string AceProvider = "Microsoft.ACE.OLEDB.12.0";

    private static int s_nextIdentity;
    private readonly HostBinding _daoBinding = new(unchecked((uint)(0xDA06_2000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
    private readonly HostBinding _adoBinding = new(unchecked((uint)(0xAD06_2000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
    private readonly List<string> _files = [];
    private readonly List<DatabaseObject> _databases = [];
    private readonly List<AdoConnectionObject> _connections = [];
    private readonly List<nint> _cells = [];
    private readonly List<nint> _held = [];
    private DBEngineObject? _eng;

    public void Dispose()
    {
        for (int i = _connections.Count - 1; i >= 0; i--)
        {
            if (_connections[i].IsOpen)
            {
                _ = Method(_connections[i], "Cancel");
                _ = Method(_connections[i], "Close");
            }
        }
        for (int i = _databases.Count - 1; i >= 0; i--)
        {
            if (!_databases[i].Closed)
            {
                _ = Method(_databases[i], "Close");
            }
        }
        foreach (nint ptr in _held)
        {
            Marshal.Release(ptr);
        }
        foreach (nint cell in _cells)
        {
            var v = (NativeVariant*)cell;
            if (v->Vt == (ushort)VarType.Bstr && v->Pointer != 0)
            {
                Marshal.FreeBSTR(v->Pointer);
            }
            else if (v->Vt == (ushort)VarType.Dispatch && v->Pointer != 0)
            {
                Marshal.Release(v->Pointer);
            }
            NativeMemory.Free(v);
        }
        foreach (string path in _files)
        {
            try { if (File.Exists(path)) { File.Delete(path); } } catch { }
            string laccdb = Path.ChangeExtension(path, ".laccdb");
            try { if (File.Exists(laccdb)) { File.Delete(laccdb); } } catch { }
        }
    }

    [Fact]
    public void Deliverable1_AdoAggregateFieldMetadata_MinMaxLong()
    {
        // Replays r-q-wire/thread-ado-data-read-main-sta (2292d51a58.a1) & -new-mta (1b1df395f9.a1) for MAX(ID) value,
        // and verifies Long Min/Max Field metadata generalized from Count(4) (r-ado-1b/fields-meta-expressions).
        string path = NewTempAccdbPath();
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(OpenEngine(), "CreateDatabase", path, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128)));
        _databases.Add(db);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, N TEXT(10))", 128));
        Ok(Method(db, "Execute", "INSERT INTO T VALUES (1, 'a')", 128));
        Ok(Method(db, "Execute", "INSERT INTO T VALUES (2, 'b')", 128));
        Ok(Method(db, "Execute", "INSERT INTO T VALUES (3, 'c')", 128));
        Ok(Method(db, "Close"));

        AdoConnectionObject cn = OpenAdoPath(path);
        AdoRecordsetObject rs = Recover<AdoRecordsetObject>(Ok(Method(cn, "Execute", "SELECT COUNT(*) AS N, MAX(ID) AS MX, MIN(ID) AS MN FROM T")));
        Assert.Equal(0, BoolValue(Ok(Get(rs, "EOF"))));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        Assert.Equal(3, Int32Value(Ok(Get(flds, "Count"))));

        DispatchObject fN = Item(flds, 0);
        Assert.Equal(3, Int32Value(Ok(Get(fN, "Value"))));

        DispatchObject fMx = Item(flds, 1);
        Assert.Equal("MX", TextValue(Ok(Get(fMx, "Name"))));
        Assert.Equal(3, Int32Value(Ok(Get(fMx, "Type"))));
        Assert.Equal(4, Int32Value(Ok(Get(fMx, "DefinedSize"))));
        Assert.Equal(10, ByteValue(Ok(Get(fMx, "Precision"))));
        Assert.Equal(255, ByteValue(Ok(Get(fMx, "NumericScale"))));
        Assert.Equal(122, Int32Value(Ok(Get(fMx, "Attributes"))));
        Assert.Equal(3, Int32Value(Ok(Get(fMx, "Value"))));

        DispatchObject fMn = Item(flds, 2);
        Assert.Equal("MN", TextValue(Ok(Get(fMn, "Name"))));
        Assert.Equal(3, Int32Value(Ok(Get(fMn, "Type"))));
        Assert.Equal(4, Int32Value(Ok(Get(fMn, "DefinedSize"))));
        Assert.Equal(10, ByteValue(Ok(Get(fMn, "Precision"))));
        Assert.Equal(255, ByteValue(Ok(Get(fMn, "NumericScale"))));
        Assert.Equal(122, Int32Value(Ok(Get(fMn, "Attributes"))));
        Assert.Equal(1, Int32Value(Ok(Get(fMn, "Value"))));

        Ok(Method(rs, "Close"));
        Ok(Method(cn, "Close"));
    }

    [Fact]
    public void Deliverable2_MsdasqlPropertiesAndProviderPin()
    {
        // Replays r-fix-wire-ado/ado-provider-pin-isolated (aa5101744f.a1) & r-str-ado-act/ado-open-provider-property (ee63adca87.a1).
        // 1. Reading Provider / State / ConnectionString / Mode does not pin MSDASQL.
        foreach (string probeProp in new[] { "Provider", "State", "ConnectionString", "Mode" })
        {
            AdoConnectionObject unpinned = CreateAdoConnection();
            Assert.Equal("MSDASQL", TextValue(Ok(Get(unpinned, "Provider"))));
            _ = Ok(Get(unpinned, probeProp));
            Ok(Put(unpinned, "Provider", AceProvider));
            Assert.Equal(0, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(unpinned, "Errors"))), "Count"))));
            Assert.Equal(AceProvider, TextValue(Ok(Get(unpinned, "Provider"))));
        }

        // 2. Properties() on MSDASQL exposes 14 items (Attributes=1537) and pins "MSDASQL.1".
        AdoConnectionObject cn = CreateAdoConnection();
        Assert.Equal("MSDASQL", TextValue(Ok(Get(cn, "Provider"))));
        Assert.Equal("", TextValue(Ok(Get(cn, "ConnectionString"))));

        DispatchObject props = Recover<DispatchObject>(Ok(Get(cn, "Properties")));
        Assert.Equal(14, Int32Value(Ok(Get(props, "Count"))));

        (string Name, int Type, object? ExpectedValue)[] expected =
        [
            ("Password", 8, null),
            ("Persist Security Info", 11, null),
            ("User ID", 8, null),
            ("Data Source", 8, null),
            ("Window Handle", 20, null),
            ("Location", 8, null),
            ("Mode", 3, null),
            ("Prompt", 2, (short)4),
            ("Connect Timeout", 3, 15),
            ("Extended Properties", 8, null),
            ("Locale Identifier", 3, unchecked((int)SessionLocale.Lcid)),
            ("Initial Catalog", 8, null),
            ("OLE DB Services", 3, -5),
            ("General Timeout", 3, null),
        ];

        for (int i = 0; i < expected.Length; i++)
        {
            DispatchObject item = Item(props, i);
            Assert.Equal(expected[i].Name, TextValue(Ok(Get(item, "Name"))));
            Assert.Equal(expected[i].Type, Int32Value(Ok(Get(item, "Type"))));
            Assert.Equal(1537, Int32Value(Ok(Get(item, "Attributes"))));

            CallResult val = Ok(Get(item, "Value"));
            NativeVariant v = val.HasScalar ? val.Scalar : *val.Value!.Pointer;
            if (expected[i].ExpectedValue is null)
            {
                Assert.Equal(VarType.Empty, (VarType)v.Vt);
                val.ReleaseUntaken();
            }
            else if (expected[i].ExpectedValue is short s)
            {
                Assert.Equal(VarType.I2, (VarType)v.Vt);
                Assert.Equal(s, unchecked((short)v.Int64));
                val.ReleaseUntaken();
            }
            else if (expected[i].ExpectedValue is int iv)
            {
                Assert.Equal(VarType.I4, (VarType)v.Vt);
                Assert.Equal(iv, unchecked((int)v.Int64));
                val.ReleaseUntaken();
            }
        }

        // Subsequent Provider = ACE refuses 0x800A0C94 without adding to Errors; Provider/ConnectionString report MSDASQL.1.
        Failure diffFail = Fail(Put(cn, "Provider", AceProvider));
        Assert.Equal(unchecked((int)0x800A0C94), diffFail.Scode);
        Assert.Equal("ADODB.Connection", diffFail.Source);
        Assert.Equal("Supplied provider is different from the one already in use.", diffFail.Description);
        Assert.Equal(1241171, diffFail.HelpContext);
        Assert.Equal(0, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(cn, "Errors"))), "Count"))));
        Assert.Equal("MSDASQL.1", TextValue(Ok(Get(cn, "Provider"))));
        Assert.Equal("Provider=MSDASQL.1", TextValue(Ok(Get(cn, "ConnectionString"))));

        // Setting Data Source & Mode succeeds, while Open() on MSDASQL stays NotModelled.AdoProvider per Charter.
        DispatchObject ds = Item(props, "Data Source");
        string dummyPath = NewTempAccdbPath();
        Ok(Put(ds, "Value", dummyPath));
        Assert.Equal(dummyPath, TextValue(Ok(Get(ds, "Value"))));
        Ok(Put(cn, "Mode", 1));
        Failure openRefusal = Fail(Method(cn, "Open", null, null, null, -1));
        Assert.Equal(FailureKind.NotModelled, openRefusal.Kind);
        Assert.StartsWith("NotModelled.AdoProvider:", openRefusal.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void Deliverable3_AsyncExecuteCancelKeepsRows_AndImmediateStateIs5()
    {
        // 1. Replays r-str-ado-act/ado-async (#10-19): Cancel() on running row-returning Connection.Execute(..., 17)
        // completes without discarding the query's result rows (EOF = 0, Value = 10_000_000).
        string miscPath = CopyFixture(AdoMiscMainAccdb, ".accdb");
        AdoConnectionObject cn = OpenAdoPath(miscPath);
        const string cross7Sql = "SELECT COUNT(*) AS Cnt FROM K AS a, K AS b, K AS c, K AS d, K AS e, K AS f, K AS g";

        AdoRecordsetObject ra = Recover<AdoRecordsetObject>(Ok(Method(cn, "Execute", cross7Sql, null, 17)));
        Assert.Equal(5, Int32Value(Ok(Get(cn, "State"))));
        Assert.Equal(4, Int32Value(Ok(Get(ra, "State"))));
        Ok(Method(cn, "Cancel"));
        Assert.Equal(1, Int32Value(Ok(Get(cn, "State"))));
        Assert.Equal(1, Int32Value(Ok(Get(ra, "State"))));
        Assert.Equal(0, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(cn, "Errors"))), "Count"))));
        Assert.Equal(0, BoolValue(Ok(Get(ra, "EOF"))));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(ra, "Fields")));
        Assert.Equal(1, Int32Value(Ok(Get(flds, "Count"))));
        Assert.Equal(10_000_000, Int32Value(Ok(Get(Item(flds, 0), "Value"))));
        Ok(Method(ra, "MoveNext"));
        Assert.Equal(-1, BoolValue(Ok(Get(ra, "EOF"))));
        Ok(Method(ra, "Close"));
        Ok(Method(cn, "Close"));

        // 2. Replays r-q2-wire/events-ado-async-main-sta (#59-64) & -new-mta (#50.9-50.14):
        // immediate Connection.State() after fast 3-way cross join COUNT(*) with adAsyncExecute (17) is 5.
        string wirePath = NewTempAccdbPath();
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(OpenEngine(), "CreateDatabase", wirePath, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128)));
        _databases.Add(db);
        Ok(Method(db, "Execute", "CREATE TABLE S (n LONG)", 128));
        for (int i = 0; i < 40; i++)
        {
            Ok(Method(db, "Execute", $"INSERT INTO S VALUES ({i})", 128));
        }
        Ok(Method(db, "Close"));

        AdoConnectionObject cw = OpenAdoPath(wirePath);
        AdoRecordsetObject rw = Recover<AdoRecordsetObject>(Ok(Method(cw, "Execute", "SELECT COUNT(*) FROM S AS a, S AS b, S AS c", null, 17)));
        Assert.Equal(5, Int32Value(Ok(Get(cw, "State"))));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (Int32Value(Ok(Get(cw, "State"))) != 1)
        {
            Assert.True(sw.ElapsedMilliseconds < 5_000, "adAsyncExecute did not finish within 5 s");
            Thread.Sleep(15);
        }
        Assert.Equal(0, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(cw, "Errors"))), "Count"))));
        Assert.Equal(64_000, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rw, "Fields"))), 0), "Value"))));
        Ok(Method(rw, "Close"));
        Ok(Method(cw, "Close"));
    }

    [Fact]
    public void Deliverable4_TimerEndToEnd_R_q72_q4()
    {
        // Replays evidence/r-q72-polish-ready-gate/timer-find-ado-dao-defaults-accdb (r-q72-q4.a1.json):
        // #19/#27 ADO SELECT Timer() AS T1 (CursorLocation=2 & 3), #36 DAO SELECT Timer() AS T1,
        // #41-#45 DAO FindFirst Timer() & Timer(1)->3077, #58/#62/#74/#82-#93 DefaultValue/ValidationRule.
        var fixedNow = new DateTime(2026, 12, 5, 2, 53, 48, 900);
        float expectedSingle = (float)fixedNow.TimeOfDay.TotalSeconds;
        double expectedDouble = expectedSingle;
        using IDisposable clock = CalcDb.Expressions.BoundExpression.PushClock(() => fixedNow);

        string path = NewTempAccdbPath();
        DatabaseObject seedDb = Recover<DatabaseObject>(Ok(Method(OpenEngine(), "CreateDatabase", path, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128)));
        _databases.Add(seedDb);
        Ok(Method(seedDb, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V TEXT(10))", 128));
        Ok(Method(seedDb, "Execute", "INSERT INTO T VALUES (1, 'a')", 128));
        Ok(Method(seedDb, "Close"));

        // 1. ADO SELECT Timer() AS T1 under CursorLocation=2 (server) & CursorLocation=3 (client): Type=5, DefinedSize=8, Precision=15, NumericScale=255, Attributes=114, ActualSize=8, VT_R8.
        AdoConnectionObject cn = OpenAdoPath(path);
        foreach (int cursorLocation in new[] { 2, 3 })
        {
            AdoRecordsetObject rs = Recover<AdoRecordsetObject>(Ok(Method(cn, "Execute", "SELECT Timer() AS T1 FROM T WHERE ID = 1")));
            if (cursorLocation == 3)
            {
                Ok(Method(rs, "Close"));
                Ok(Put(cn, "CursorLocation", 3));
                rs = Recover<AdoRecordsetObject>(Ok(Method(cn, "Execute", "SELECT Timer() AS T1 FROM T WHERE ID = 1")));
            }
            Assert.Equal(0, BoolValue(Ok(Get(rs, "EOF"))));
            DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
            DispatchObject f = Item(flds, 0);
            Assert.Equal("T1", TextValue(Ok(Get(f, "Name"))));
            Assert.Equal(5, Int32Value(Ok(Get(f, "Type"))));
            Assert.Equal(8, Int32Value(Ok(Get(f, "DefinedSize"))));
            Assert.Equal(15, ByteValue(Ok(Get(f, "Precision"))));
            Assert.Equal(255, ByteValue(Ok(Get(f, "NumericScale"))));
            Assert.Equal(114, Int32Value(Ok(Get(f, "Attributes"))));
            Assert.Equal(8, Int32Value(Ok(Get(f, "ActualSize"))));
            Assert.Equal(expectedDouble, DoubleValue(Ok(Get(f, "Value"))));
            Ok(Method(rs, "Close"));
        }
        Ok(Method(cn, "Close"));

        // 2. DAO SELECT Timer() AS T1 (#36) & FindFirst (#41-#45).
        DatabaseObject daoDb = Recover<DatabaseObject>(Ok(Method(OpenEngine(), "OpenDatabase", path, false, false)));
        _databases.Add(daoDb);

        SelectRecordsetObject qRs = Recover<SelectRecordsetObject>(Ok(Method(daoDb, "OpenRecordset", "SELECT Timer() AS T1 FROM T WHERE ID = 1", 4)));
        DispatchObject qFlds = Recover<DispatchObject>(Ok(Get(qRs, "Fields")));
        DispatchObject qFld = Item(qFlds, 0);
        Assert.Equal("T1", TextValue(Ok(Get(qFld, "Name"))));
        Assert.Equal(7, Int16Value(Ok(Get(qFld, "Type"))));
        Assert.Equal(8, Int32Value(Ok(Get(qFld, "Size"))));
        Assert.Equal(1, Int32Value(Ok(Get(qFld, "Attributes"))));
        Assert.Equal(0, BoolValue(Ok(Get(qFld, "DataUpdatable"))));
        Assert.Equal("", TextValue(Ok(Get(qFld, "SourceTable"))));
        Assert.Equal("", TextValue(Ok(Get(qFld, "SourceField"))));
        Assert.Equal(1033, Int32Value(Ok(Get(qFld, "CollatingOrder"))));
        Assert.Equal(0, BoolValue(Ok(Get(qFld, "Required"))));
        Assert.Equal(0, Int16Value(Ok(Get(qFld, "OrdinalPosition"))));
        Assert.Equal(expectedDouble, DoubleValue(Ok(Get(qFld, "Value"))));
        Ok(Method(qRs, "Close"));

        DaoRecordsetObject findRs = Recover<DaoRecordsetObject>(Ok(Method(daoDb, "OpenRecordset", "T", 2)));
        Ok(Method(findRs, "FindFirst", "Timer() >= 0"));
        Assert.Equal(0, BoolValue(Ok(Get(findRs, "NoMatch"))));
        Ok(Method(findRs, "FindFirst", "Timer() < 0"));
        Assert.Equal(-1, BoolValue(Ok(Get(findRs, "NoMatch"))));
        Failure badFind = Fail(Method(findRs, "FindFirst", "Timer(1) >= 0"));
        Assert.Equal(unchecked((int)0x800A0C05), badFind.Scode);
        Assert.Equal("DAO.Recordset", badFind.Source);
        Assert.Equal("Wrong number of arguments used with function in expression.", badFind.Description);
        Assert.Equal("jeterr40.chm", badFind.HelpFile);
        Assert.Equal(5003077, badFind.HelpContext);
        Assert.False(badFind.PublishesErrorInfo);
        Ok(Method(findRs, "Close"));

        // 3. DAO DefaultValue="Timer()" (Single VT_R4 & Text VT_BSTR pre/post-Update) and ValidationRule="<= Timer()".
        NewTableDefObject td = Recover<NewTableDefObject>(Ok(Method(daoDb, "CreateTableDef", "D")));
        NewFieldsObject tdFlds = Recover<NewFieldsObject>(Ok(Get(td, "Fields")));
        NewFieldObject fId = Recover<NewFieldObject>(Ok(Method(td, "CreateField", "ID", 4)));
        NewFieldObject fS1 = Recover<NewFieldObject>(Ok(Method(td, "CreateField", "S1", 6)));
        Ok(Put(fS1, "DefaultValue", "Timer()"));
        NewFieldObject fT1 = Recover<NewFieldObject>(Ok(Method(td, "CreateField", "T1", 10, 40)));
        Ok(Put(fT1, "DefaultValue", "Timer()"));
        NewFieldObject fX = Recover<NewFieldObject>(Ok(Method(td, "CreateField", "X", 6)));
        Ok(Put(fX, "ValidationRule", "<= Timer()"));
        Ok(Method(tdFlds, "Append", fId));
        Ok(Method(tdFlds, "Append", fS1));
        Ok(Method(tdFlds, "Append", fT1));
        Ok(Method(tdFlds, "Append", fX));
        DefinitionCollection tds = Recover<DefinitionCollection>(Ok(Get(daoDb, "TableDefs")));
        Ok(Method(tds, "Append", td));

        DaoRecordsetObject dRs = Recover<DaoRecordsetObject>(Ok(Method(daoDb, "OpenRecordset", "D", 1)));
        FieldsObject dFlds = Recover<FieldsObject>(Ok(Get(dRs, "Fields")));
        FieldObject rsId = Recover<FieldObject>(Ok(Get(dFlds, "Item", "ID")));
        FieldObject rsS1 = Recover<FieldObject>(Ok(Get(dFlds, "Item", "S1")));
        FieldObject rsT1 = Recover<FieldObject>(Ok(Get(dFlds, "Item", "T1")));
        FieldObject rsX = Recover<FieldObject>(Ok(Get(dFlds, "Item", "X")));

        string expectedBstr = expectedSingle.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Ok(Method(dRs, "AddNew"));
        Assert.Equal(expectedSingle, SingleValue(Ok(Get(rsS1, "Value"))));
        Assert.Equal(expectedBstr, TextValue(Ok(Get(rsT1, "Value"))));
        Ok(Put(rsId, "Value", 1));
        Ok(Put(rsX, "Value", 100f));
        Ok(Method(dRs, "Update"));
        Ok(Method(dRs, "MoveFirst"));
        Assert.Equal(expectedSingle, SingleValue(Ok(Get(rsS1, "Value"))));
        Assert.Equal(expectedBstr, TextValue(Ok(Get(rsT1, "Value"))));

        // ValidationRule = "<= Timer()" rejects values strictly above Timer() on Update (3317).
        Ok(Method(dRs, "AddNew"));
        Ok(Put(rsId, "Value", 2));
        Ok(Put(rsX, "Value", 20000f));
        Failure ruleFail = Fail(Method(dRs, "Update"));
        Assert.Equal(unchecked((int)0x800A0CF5), ruleFail.Scode);
        Assert.Equal("DAO.Recordset", ruleFail.Source);
        Ok(Method(dRs, "CancelUpdate"));

        Ok(Method(dRs, "Close"));
        Ok(Method(daoDb, "Close"));
    }

    [Fact]
    public void Deliverable5_AdoIMarshalFreeThreadedMarshaler()
    {
        // Replays r-q2-wire/act-ado-clsctx-iids #6 & r-q64-ready-gate/dao-ado-event-sinks-and-activation-accdb #6, #11:
        // ADODB.Connection and ADODB.Recordset answer QI for IID_IMarshal via CoCreateFreeThreadedMarshaler and
        // preserve outer identity; DAO.DBEngine continues refusing IID_IMarshal with E_NOINTERFACE.
        AdoConnectionObject cn = CreateAdoConnection();
        nint cnMarshal = 0;
        Assert.Equal(HResults.S_OK, cn.QueryInterface(ComIids.IMarshal, &cnMarshal));
        Assert.NotEqual((nint)0, cnMarshal);
        Guid iidDisp = ComIids.IDispatch;
        nint cnDispFromMarshal = 0;
        Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)cnMarshal)[0])(cnMarshal, &iidDisp, &cnDispFromMarshal));
        Assert.Equal(cn.Identity, cnDispFromMarshal);
        Marshal.Release(cnDispFromMarshal);
        Marshal.Release(cnMarshal);

        string path = CopyFixture(AdoMiscMainAccdb, ".accdb");
        AdoConnectionObject cnOpen = OpenAdoPath(path);
        AdoRecordsetObject rs = Recover<AdoRecordsetObject>(Ok(Method(cnOpen, "Execute", "SELECT 1 AS X")));
        nint rsMarshal = 0;
        Assert.Equal(HResults.S_OK, rs.QueryInterface(ComIids.IMarshal, &rsMarshal));
        Assert.NotEqual((nint)0, rsMarshal);
        nint rsDispFromMarshal = 0;
        Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)rsMarshal)[0])(rsMarshal, &iidDisp, &rsDispFromMarshal));
        Assert.Equal(rs.Identity, rsDispFromMarshal);
        Marshal.Release(rsDispFromMarshal);
        Marshal.Release(rsMarshal);
        Ok(Method(rs, "Close"));
        Ok(Method(cnOpen, "Close"));

        DBEngineObject eng = OpenEngine();
        nint daoMarshal = 0;
        Assert.Equal(HResults.E_NOINTERFACE, eng.QueryInterface(ComIids.IMarshal, &daoMarshal));
        Assert.Equal((nint)0, daoMarshal);
    }

    private string NewTempAccdbPath()
    {
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-w62-{Guid.NewGuid():N}.accdb");
        _files.Add(path);
        return path;
    }

    private string CopyFixture(string sha256, string extension)
    {
        ArtifactStore store = ArtifactStore.ForRepository(DeclarationGenerationTests.Root());
        string dst = Path.Combine(Path.GetTempPath(), $"calcdb-w62-{Guid.NewGuid():N}{extension}");
        File.WriteAllBytes(dst, store.ReadAll(sha256));
        _files.Add(dst);
        return dst;
    }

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

    private AdoConnectionObject CreateAdoConnection()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoConnectionObject.Create(_adoBinding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        AdoConnectionObject cn = ComObject.Recover<AdoConnectionObject>(ptr);
        _connections.Add(cn);
        return cn;
    }

    private AdoConnectionObject OpenAdoPath(string path)
    {
        AdoConnectionObject cn = CreateAdoConnection();
        Ok(Method(cn, "Open", $"Provider={AceProvider};Data Source={path};", "", "", -1));
        return cn;
    }

    private DispatchObject Item(DispatchObject collection, object key) =>
        Recover<DispatchObject>(Ok(Get(collection, "Item", key)));

    private CallResult Method(DispatchObject target, string member, params object?[] args) =>
        Call(target, member, InvokeKind.Method, args);

    private CallResult Get(DispatchObject target, string member, params object?[] args) =>
        Call(target, member, InvokeKind.PropertyGet, args);

    private CallResult Put(DispatchObject target, string member, params object?[] args) =>
        Call(target, member, InvokeKind.PropertyPut, args);

    private CallResult Call(DispatchObject target, string member, InvokeKind kind, params object?[] args)
    {
        MemberDecl decl = target.Declaration.Member(member, kind);
        nint[] cells = new nint[decl.Parameters.Count];
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] is not null)
            {
                cells[i] = AllocArg(args[i]);
            }
        }
        return target.Run(decl, cells);
    }

    private nint AllocArg(object? value)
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
            case float f:
                cell->Vt = (ushort)VarType.R4;
                cell->Int64 = BitConverter.SingleToUInt32Bits(f);
                break;
            case ComObject obj:
                cell->Vt = (ushort)VarType.Dispatch;
                nint disp;
                Assert.Equal(HResults.S_OK, obj.QueryInterface(ComIids.IDispatch, &disp));
                cell->Pointer = disp;
                break;
            case string str:
                cell->Vt = (ushort)VarType.Bstr;
                cell->Pointer = Marshal.StringToBSTR(str);
                break;
            default:
                throw new NotSupportedException(value.GetType().FullName);
        }
        return (nint)cell;
    }

    private T Recover<T>(CallResult result) where T : ComObject
    {
        Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.Dispatch, result.Failure?.Description);
        T obj = ComObject.Recover<T>(result.Scalar.Pointer);
        _held.Add(result.Scalar.Pointer);
        return obj;
    }

    private static CallResult Ok(CallResult result)
    {
        Assert.True(result.Failure is null, result.Failure?.Description);
        return result;
    }

    private static Failure Fail(CallResult result)
    {
        Assert.NotNull(result.Failure);
        return result.Failure!;
    }

    private static string TextValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bstr, (VarType)v.Vt);
        string text = v.Pointer == 0 ? "" : Marshal.PtrToStringBSTR(v.Pointer);
        result.ReleaseUntaken();
        return text;
    }

    private static byte ByteValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.UI1, (VarType)v.Vt);
        byte val = unchecked((byte)v.Int64);
        result.ReleaseUntaken();
        return val;
    }

    private static short Int16Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I2, (VarType)v.Vt);
        short val = unchecked((short)v.Int64);
        result.ReleaseUntaken();
        return val;
    }

    private static float SingleValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.R4, (VarType)v.Vt);
        float val = BitConverter.UInt32BitsToSingle(unchecked((uint)v.Int64));
        result.ReleaseUntaken();
        return val;
    }

    private static double DoubleValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.R8, (VarType)v.Vt);
        double val = v.Double;
        result.ReleaseUntaken();
        return val;
    }

    private static int Int32Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I4, (VarType)v.Vt);
        int val = unchecked((int)v.Int64);
        result.ReleaseUntaken();
        return val;
    }

    private static short BoolValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bool, (VarType)v.Vt);
        short val = unchecked((short)v.Int64);
        result.ReleaseUntaken();
        return val;
    }
}
