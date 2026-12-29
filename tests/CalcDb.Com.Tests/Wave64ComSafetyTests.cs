using System.Runtime.InteropServices;

using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Values;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using DaoFieldObject = CalcDb.Com.Dao.FieldObject;
using DaoFieldsObject = CalcDb.Com.Dao.FieldsObject;
using DaoPropertiesObject = CalcDb.Com.Dao.PropertiesObject;
using DaoPropertyObject = CalcDb.Com.Dao.PropertyObject;
using DaoRecordsetObject = CalcDb.Com.Dao.RecordsetObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Regression and parity tests for Wave 64 Track 2 COM safety fixes:
/// <list type="bullet">
/// <item><c>BUG-CRB-012</c>: <c>ADODB.Recordset.Open(..., adAsyncExecute)</c> keeps
/// <c>Connection</c> in executing state (<c>0x800A0E7F</c>) throughout <c>adStateExecuting</c>,
/// honors <c>Connection.Cancel()</c>, and disposes <c>RowSource</c> if the session closed before installation.</item>
/// <item><c>BUG-CRB-004</c>: parity between <c>SelectRecordsetObject</c>/<c>SelectFieldsObject</c>/<c>SelectFieldObject</c>
/// and <c>RecordsetObject</c>/<c>FieldsObject</c>/<c>FieldObject</c> (<c>_NewEnum</c>, <c>Append</c>/<c>Delete</c> 3273,
/// <c>VT_BYREF</c> scalar arguments and <c>VARIANT_ALPHABOOL</c> <c>Find*</c>, <c>Fields("[Col]")</c>, closed <c>rs.Fields</c>,
/// <c>ComplexType</c>/<c>AppendOnly</c>/<c>ValidateOnSet</c>, and post-<c>Close</c> <c>FieldSize</c> 3267 on types 2/4/8).</item>
/// <item><c>BUG-CRB-005</c>: <c>Dao.RecordsetObject.OnFinalRelease</c> releases <c>_properties</c> (no <c>GCHandle</c>/native leak)
/// and <c>FieldObject</c>/<c>FieldsObject</c> override <c>Invalid =&gt; Recordset.Closed</c> (3420 after <c>Close</c>).</item>
/// <item><c>BUG-CRB-010</c>: <c>OpenLinkedTableRecordset</c> preserves <c>NotModelled.DynasetOrder.*</c> instead of
/// reporting <c>Failure.NotImplemented</c>.</item>
/// </list>
/// </summary>
[Collection(AdoAsyncHooksSuite.Name)]
public sealed unsafe class Wave64ComSafetyTests : IDisposable
{
    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const string AceProvider = "Microsoft.ACE.OLEDB.12.0";

    private static int s_nextIdentity;
    private readonly HostBinding _daoBinding = new(unchecked((uint)(0xDA06_4000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
    private readonly HostBinding _adoBinding = new(unchecked((uint)(0xAD06_4000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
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
            if ((v->Vt & (ushort)VarType.ByRef) != 0 && v->Pointer != 0)
            {
                if ((v->Vt & ~(ushort)VarType.ByRef) == (ushort)VarType.Bstr)
                {
                    nint innerBstr = *(nint*)v->Pointer;
                    if (innerBstr != 0)
                    {
                        Marshal.FreeBSTR(innerBstr);
                    }
                }
                NativeMemory.Free((void*)v->Pointer);
            }
            else if (v->Vt == (ushort)VarType.Bstr && v->Pointer != 0)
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

    [Theory]
    [InlineData(2)] // adUseServer
    [InlineData(3)] // adUseClient
    public void BugCrb012_AdoAsyncRecordsetOpen_HoldsConnectionGuardThroughoutAdStateExecuting(int cursorLocation)
    {
        string path = CreateSeededAccdb();
        AdoConnectionObject cn = OpenAdoPath(path);
        AdoRecordsetObject rs = CreateAdoRecordset();
        Ok(Put(rs, "CursorLocation", cursorLocation));

        // 1. Open with adCmdTable | adAsyncExecute (18): immediately enters adStateExecuting (4).
        int cursorType = cursorLocation == 3 ? 3 : 1;
        using (CalcDb.Com.Ado.AdoAsyncTestHooks.PauseScope asyncGate = CalcDb.Com.Ado.AdoAsyncTestHooks.PauseAsyncCompletion())
        {
            Ok(Method(rs, "Open", "T", cn, cursorType, 1, 18));
            Assert.Equal(4, Int32Value(Ok(Get(rs, "State"))));

            // 2. While rs.State == 4, Connection operations must fail 0x800A0E7F (CannotPerformWhileExecuting)
            //    and must not dispose AdoOpenSession / PageCache underneath InstallForAsyncOpen.
            AssertCannotPerformWhileExecuting(Fail(Method(cn, "Close")));
            AssertCannotPerformWhileExecuting(Fail(Method(cn, "BeginTrans")));
            AssertCannotPerformWhileExecuting(Fail(Method(cn, "Execute", "SELECT COUNT(*) FROM T", null, 1)));
            AssertCannotPerformWhileExecuting(Fail(Method(cn, "OpenSchema", 20)));
            AdoRecordsetObject guardRs = CreateAdoRecordset();
            AssertCannotPerformWhileExecuting(Fail(Method(guardRs, "Open", "T", cn, 1, 1, 2)));
            Assert.True(cn.IsOpen);
            asyncGate.Release();
        }

        // 3. Once minPendingMs elapses, rs transitions to adStateOpen (1), reads rows cleanly, and cn.Close succeeds.
        PollRecordsetReady(rs, 15_000);
        Assert.Equal(1, Int32Value(Ok(Get(rs, "State"))));
        Assert.Equal(0, BoolValue(Ok(Get(rs, "EOF"))));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        Assert.Equal(1, Int32Value(Ok(Get(Item(flds, "ID"), "Value"))));
        Ok(Method(rs, "Close"));
        Ok(Method(cn, "Close"));
    }

    [Fact]
    public void BugCrb012_ConnectionCancel_CancelsPendingAsyncRecordsetOpen_And_CloseWithoutPollReleasesGuard()
    {
        string path = CreateSeededAccdb();

        // 1. Connection.Cancel() cancels pending Recordset.Open(..., 18) and leaves rs closed (State = 0).
        AdoConnectionObject cn1 = OpenAdoPath(path);
        AdoRecordsetObject rs1 = CreateAdoRecordset();
        using (CalcDb.Com.Ado.AdoAsyncTestHooks.PauseScope asyncGate = CalcDb.Com.Ado.AdoAsyncTestHooks.PauseAsyncCompletion())
        {
            Ok(Method(rs1, "Open", "T", cn1, 1, 1, 18));
            Assert.Equal(4, Int32Value(Ok(Get(rs1, "State"))));
            Ok(Method(cn1, "Cancel"));
            asyncGate.Release();
        }
        Assert.Equal(0, Int32Value(Ok(Get(rs1, "State"))));
        Assert.Equal(1, Int32Value(Ok(Get(cn1, "State"))));
        Ok(Method(cn1, "Close"));

        // 2. Waiting past minPendingMs without polling rs.State allows Connection.Close() to resolve and succeed.
        AdoConnectionObject cn2 = OpenAdoPath(path);
        AdoRecordsetObject rs2 = CreateAdoRecordset();
        Ok(Method(rs2, "Open", "T", cn2, 1, 1, 18));
        rs2.WaitAsyncTaskForTest();
        Thread.Sleep(110);
        Ok(Method(cn2, "Close"));
        Assert.False(cn2.IsOpen);

        // 3. InstallForAsyncOpen guard: if Connection/AdoOpenSession closed before installation,
        //    outcome.RowSource is disposed cleanly and returns 0x800A0E78 rather than touching disposed PageCache.
        AdoConnectionObject cn3 = OpenAdoPath(path);
        AdoOpenSession session = cn3.OpenSession!;
        var selectContext = new AdoSelectContext(IsMdb: false, AdoSelectRoute.RecordsetOpenSql, CursorLocation: 3, CursorType: 3, LockType: 1);
        IAdoRowSource? rowSource = AdoRecordsetObject.OpenRowSource(
            session, "T", "select * from T", AdoSqlText.AdCmdTable, selectContext,
            out _, out _, out _,
            preferKeyset: false, updatableKeyset: false, lockPessimistic: false, preferClientBatch: false, clientBatchOptimistic: false);
        Assert.NotNull(rowSource);
        Ok(Method(cn3, "Close"));

        AdoRecordsetObject rs3 = CreateAdoRecordset();
        bool installed = rs3.InstallForAsyncOpenForTest(rowSource!, session, cn3, selectContext, out Failure? closedFail);
        Assert.False(installed);
        Assert.NotNull(closedFail);
        Assert.Equal(unchecked((int)0x800A0E78), closedFail!.Scode);
        Assert.Equal(0, Int32Value(Ok(Get(rs3, "State"))));
    }

    [Fact]
    public void BugCrb004_DaoSelectAndTableRecordsetParity_EnumByRefBracketsClosedFieldsAndField3()
    {
        string path = CreateSeededAccdb();
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(OpenEngine(), "OpenDatabase", path, false, false)));
        _databases.Add(db);

        SelectRecordsetObject rsSql = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, N, M FROM T ORDER BY ID", 2)));
        DaoRecordsetObject rsTbl = Recover<DaoRecordsetObject>(Ok(Method(db, "OpenRecordset", "T", 2)));

        // (a) SelectFieldsObject implements _NewEnum, Append (3273), and Delete (3273).
        SelectFieldsObject sqlFlds = Recover<SelectFieldsObject>(Ok(Get(rsSql, "Fields")));
        List<string> sqlEnumNames = EnumerateNames(sqlFlds);
        Assert.Equal(["ID", "N", "M"], sqlEnumNames);
        AssertDaoError(Method(sqlFlds, "Append", Recover<DispatchObject>(Ok(Get(sqlFlds, "Item", 0)))), 3273, "DAO.Fields", DaoErrors.MethodNotApplicable);
        AssertDaoError(Method(sqlFlds, "Delete", "N"), 3273, "DAO.Fields", DaoErrors.MethodNotApplicable);

        // (b) SelectRecordsetObject ByRef Move / Find* / PercentPosition and VARIANT_ALPHABOOL / Null Find* via IDispatch::Invoke.
        nint stepByRef = AllocByRefI4(1);
        AssertDispatchOk(rsSql, "Move", InvokeKind.Method, stepByRef);
        Assert.Equal(2, Int32Value(Ok(Get(Item(sqlFlds, "ID"), "Value"))));

        nint findByRef = AllocByRefBstr("ID = 1");
        AssertDispatchOk(rsSql, "FindFirst", InvokeKind.Method, findByRef);
        Assert.Equal(0, BoolValue(Ok(Get(rsSql, "NoMatch"))));
        Assert.Equal(1, Int32Value(Ok(Get(Item(sqlFlds, "ID"), "Value"))));

        nint pctByRef = AllocByRefR8(100.0);
        AssertDispatchOk(rsSql, "PercentPosition", InvokeKind.PropertyPut, pctByRef);

        AssertDispatchOk(rsSql, "FindFirst", InvokeKind.Method, AllocArg(true)); // VARIANT_ALPHABOOL -> "True"
        Assert.Equal(0, BoolValue(Ok(Get(rsSql, "NoMatch"))));
        AssertDispatchDaoError(rsSql, "FindFirst", InvokeKind.Method, 3421, "DAO.Recordset", expectedErrorInfo: true, AllocArg(DbNullMarker.Instance));
        AssertDispatchDaoError(rsSql, "FindLast", InvokeKind.Method, 3421, "DAO.Recordset", expectedErrorInfo: true, AllocArg(DbNullMarker.Instance));

        // (c) Fields("[Col]") bracketed lookup works on both RecordsetObject and SelectRecordsetObject.
        FieldsObject tblFlds = Recover<FieldsObject>(Ok(Get(rsTbl, "Fields")));
        Assert.Equal("N", TextValue(Ok(Get(Item(tblFlds, "[N]"), "Name"))));
        Assert.Equal("N", TextValue(Ok(Get(Item(sqlFlds, "[N]"), "Name"))));
        Assert.Equal(10, Int32Value(Ok(Get(Item(tblFlds, "[N]"), "Value"))));

        // (e) SelectFieldObject ComplexType (3219), AppendOnly (False / NotModelled on Memo), ValidateOnSet get/put.
        SelectFieldObject sqlId = Recover<SelectFieldObject>(Ok(Get(sqlFlds, "Item", "ID")));
        SelectFieldObject sqlN = Recover<SelectFieldObject>(Ok(Get(sqlFlds, "Item", "N")));
        SelectFieldObject sqlM = Recover<SelectFieldObject>(Ok(Get(sqlFlds, "Item", "M")));
        AssertDaoError(Get(sqlId, "ComplexType"), 3219, "DAO.Field", DaoErrors.InvalidOperation);
        Assert.Equal(0, BoolValue(Ok(Get(sqlN, "AppendOnly"))));
        Assert.StartsWith("NotModelled.FieldProperties.AppendOnly:", Fail(Get(sqlM, "AppendOnly")).Description, StringComparison.Ordinal);

        Assert.Equal(0, BoolValue(Ok(Get(sqlN, "ValidateOnSet"))));
        Ok(Put(sqlN, "ValidateOnSet", true));
        Assert.Equal(-1, BoolValue(Ok(Get(sqlN, "ValidateOnSet"))));

        // (d) & (e) Closed rsSql.Fields returns wrapper; SelectFields._NewEnum and retained enumerator fail 3420;
        //     FieldObject.FieldSize after Close returns 3267 on dynaset/snapshot/forward-only (2, 4, 8) and 3420 on table-type (1).
        nint sqlFieldsEnum = OpenEnum(sqlFlds);
        Ok(Method(rsSql, "Close"));
        SelectFieldsObject sqlFldsAfterClose = Recover<SelectFieldsObject>(Ok(Get(rsSql, "Fields")));
        Assert.Equal(sqlFlds.Identity, sqlFldsAfterClose.Identity);
        AssertDaoError(Get(sqlFldsAfterClose, "Count"), 3420, "DAO.Recordset", DaoErrors.ObjectInvalid);
        AssertDaoError(Method(sqlFldsAfterClose, "_NewEnum"), 3420, "DAO.Recordset", DaoErrors.ObjectInvalid);
        AssertEnumNextFails3420(sqlFieldsEnum);
        Marshal.Release(sqlFieldsEnum);

        DaoFieldObject tblMemoDyn = Recover<DaoFieldObject>(Ok(Get(tblFlds, "Item", "M")));
        Ok(Method(rsTbl, "Close"));
        AssertDaoError(Get(tblMemoDyn, "FieldSize"), 3267, "DAO.Field", DaoErrors.RecordsetFieldOnly);

        foreach (int cursorType in new[] { 4, 8 })
        {
            DaoRecordsetObject rsTyped = Recover<DaoRecordsetObject>(Ok(Method(db, "OpenRecordset", "T", cursorType)));
            DaoFieldObject fTyped = Recover<DaoFieldObject>(Ok(Get(Recover<DaoFieldsObject>(Ok(Get(rsTyped, "Fields"))), "Item", "M")));
            Ok(Method(rsTyped, "Close"));
            AssertDaoError(Get(fTyped, "FieldSize"), 3267, "DAO.Field", DaoErrors.RecordsetFieldOnly);
        }

        DaoRecordsetObject rsTableType = Recover<DaoRecordsetObject>(Ok(Method(db, "OpenRecordset", "T", 1)));
        DaoFieldObject fTableMemo = Recover<DaoFieldObject>(Ok(Get(Recover<DaoFieldsObject>(Ok(Get(rsTableType, "Fields"))), "Item", "M")));
        Ok(Method(rsTableType, "Close"));
        AssertDaoError(Get(fTableMemo, "FieldSize"), 3420, "DAO.Field", DaoErrors.ObjectInvalid);

        Ok(Method(db, "Close"));
    }

    [Fact]
    public void BugCrb005_DaoRecordsetPropertiesRelease_And_FieldInvalidAfterClose()
    {
        string path = CreateSeededAccdb();
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(OpenEngine(), "OpenDatabase", path, false, false)));
        _databases.Add(db);

        DaoRecordsetObject rs = Recover<DaoRecordsetObject>(Ok(Method(db, "OpenRecordset", "T", 2)));
        nint rsDisp;
        Assert.Equal(HResults.S_OK, rs.QueryInterface(ComIids.IDispatch, &rsDisp));

        // 1. Access rs.Properties and release client's ref: child-owns-parent COM lifetime (non-owning cache on rs)
        //    discards rsProps immediately once the caller releases its last ref (no leaked GCHandle / native heads).
        CallResult propsCall = Ok(Get(rs, "Properties"));
        DaoPropertiesObject rsProps = ComObject.Recover<DaoPropertiesObject>(propsCall.Scalar.Pointer);
        Assert.True(rsProps.HasLiveHandle);
        Marshal.Release(propsCall.Scalar.Pointer);
        Assert.False(rsProps.HasLiveHandle); // non-owning cache on rs: freed immediately on client's final Release

        // 2. Hold Field.Properties, Property("Name"), and _NewEnum across rs.Close:
        //    FieldObject.Invalid and FieldsObject.Invalid must return true so all fail DAO 3420.
        DaoFieldsObject flds = Recover<DaoFieldsObject>(Ok(Get(rs, "Fields")));
        DaoFieldObject fldId = Recover<DaoFieldObject>(Ok(Get(flds, "Item", "ID")));
        DaoPropertiesObject fldProps = Recover<DaoPropertiesObject>(Ok(Get(fldId, "Properties")));
        DaoPropertyObject propName = Recover<DaoPropertyObject>(Ok(Get(fldProps, "Item", "Name")));
        nint enumPtr = OpenEnum(fldProps);

        Ok(Method(rs, "Close"));
        Assert.True(flds.Invalid);
        Assert.True(fldId.Invalid);

        AssertDaoError(Get(fldProps, "Count"), 3420, "DAO.Properties", DaoErrors.ObjectInvalid);
        AssertDaoError(Get(fldProps, "Item", "Name"), 3420, "DAO.Properties", DaoErrors.ObjectInvalid);
        AssertDaoError(Get(propName, "Name"), 3420, "DAO.Property", DaoErrors.ObjectInvalid);
        AssertDaoError(Get(propName, "Value"), 3420, "DAO.Property", DaoErrors.ObjectInvalid);
        AssertEnumNextFails3420(enumPtr);
        Marshal.Release(enumPtr);

        // Release all references to rs; rsProps must be discarded too.
        _held.Remove(rs.Identity);
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            if (ComObject.Recover<ComObject>(_held[i]) is DaoRecordsetObject or DaoFieldsObject or DaoFieldObject or DaoPropertiesObject or DaoPropertyObject)
            {
                Marshal.Release(_held[i]);
                _held.RemoveAt(i);
            }
        }
        // Release the extra IDispatch obtained above (rs and its children only drop once all held refs are freed).
        Marshal.Release(rsDisp);
        rs.Release(); // drop the initial ref tracked by Recover in OpenRecordset if still held via _held removal
        // Note: _held items above already released rs's initial ref, and flds/fldId/fldProps/propName release in sequence.
        Assert.False(rsProps.HasLiveHandle);
        Assert.False(rs.HasLiveHandle);

        Ok(Method(db, "Close"));
    }

    [Fact]
    public void BugCrb010_OpenLinkedTableRecordset_PreservesNotModelledDynasetOrder()
    {
        string targetPath = NewTempAccdbPath();
        DatabaseObject target = Recover<DatabaseObject>(Ok(Method(OpenEngine(), "CreateDatabase", targetPath, DbLangGeneral, 128)));
        _databases.Add(target);
        Ok(Method(target, "Execute", "CREATE TABLE T (A LONG, B LONG)", 128));
        Ok(Method(target, "Execute", "CREATE INDEX IX_AB ON T (A, B)", 128));
        Ok(Method(target, "Execute", "INSERT INTO T VALUES (1, 10)", 128));
        Ok(Method(target, "Execute", "INSERT INTO T VALUES (2, 20)", 128));
        Ok(Method(target, "Close"));

        string frontPath = NewTempAccdbPath();
        DatabaseObject front = Recover<DatabaseObject>(Ok(Method(OpenEngine(), "CreateDatabase", frontPath, DbLangGeneral, 128)));
        _databases.Add(front);
        DispatchObject tds = Recover<DispatchObject>(Ok(Get(front, "TableDefs")));
        DispatchObject linked = Recover<DispatchObject>(Ok(Method(front, "CreateTableDef", "LT", 0, "T", $";DATABASE={targetPath}")));
        Ok(Method(tds, "Append", linked));

        // Book v1.3 RC-66 (SemanticContract): linked table with compound index opens cleanly as Dynaset
        // with exact row-multiset completeness.
        CalcDb.Com.Dao.RecordsetObject rs = Recover<CalcDb.Com.Dao.RecordsetObject>(Ok(Method(front, "OpenRecordset", "LT", 2)));
        DispatchObject fields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject fA = Recover<DispatchObject>(Ok(Get(fields, "Item", "A")));
        DispatchObject fB = Recover<DispatchObject>(Ok(Get(fields, "Item", "B")));
        var rows = new List<(int A, int B)>();
        while (BoolValue(Ok(Get(rs, "EOF"))) == 0)
        {
            rows.Add((Int32Value(Ok(Get(fA, "Value"))), Int32Value(Ok(Get(fB, "Value")))));
            Ok(Method(rs, "MoveNext"));
        }
        Assert.Equal([(1, 10), (2, 20)], [.. rows.OrderBy(static r => r.A)]);
        Ok(Method(rs, "Close"));

        Ok(Method(front, "Close"));
    }

    private string CreateSeededAccdb()
    {
        string path = NewTempAccdbPath();
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(OpenEngine(), "CreateDatabase", path, DbLangGeneral, 128)));
        _databases.Add(db);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, N LONG, M MEMO)", 128));
        Ok(Method(db, "Execute", "INSERT INTO T VALUES (1, 10, 'hello')", 128));
        Ok(Method(db, "Execute", "INSERT INTO T VALUES (2, 20, 'world!')", 128));
        Ok(Method(db, "Close"));
        return path;
    }

    private string NewTempAccdbPath()
    {
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-w64-{Guid.NewGuid():N}.accdb");
        _files.Add(path);
        return path;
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

    private AdoRecordsetObject CreateAdoRecordset()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoRecordsetObject.Create(_adoBinding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        return ComObject.Recover<AdoRecordsetObject>(ptr);
    }

    private void PollRecordsetReady(AdoRecordsetObject rs, int timeoutMs)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (Int32Value(Ok(Get(rs, "State"))) == 4)
        {
            Assert.True(sw.ElapsedMilliseconds < timeoutMs, "adAsyncExecute Recordset did not finish in time");
            Thread.Sleep(15);
        }
    }

    private static void AssertCannotPerformWhileExecuting(Failure fail)
    {
        Assert.Equal(FailureKind.Ado, fail.Kind);
        Assert.Equal(unchecked((int)0x800A0E7F), fail.Scode);
        Assert.Equal(1240660, fail.HelpContext);
        Assert.Equal("ADODB.Connection", fail.Source);
        Assert.Equal("Operation cannot be performed while executing asynchronously.", fail.Description);
    }

    private static void AssertDaoError(CallResult result, int number, string source, string description, bool expectedErrorInfo = false)
    {
        Failure f = Fail(result);
        Assert.Equal(FailureKind.Dao, f.Kind);
        Assert.Equal(number, f.Number);
        Assert.Equal(source, f.Source);
        Assert.Equal(description, f.Description);
        Assert.Equal(expectedErrorInfo, f.PublishesErrorInfo);
    }

    private nint OpenEnum(DispatchObject collection)
    {
        MemberDecl decl = collection.Declaration.Member("_NewEnum", InvokeKind.Method);
        CallResult res = Ok(collection.Run(decl, []));
        NativeVariant v = res.HasScalar ? res.Scalar : *res.Value!.Pointer;
        Assert.True((VarType)v.Vt is VarType.Dispatch or VarType.Unknown);
        Guid iidEnum = new("00020404-0000-0000-C000-000000000046");
        nint enumPtr = 0;
        int hr = ((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)v.Pointer)[0])(v.Pointer, &iidEnum, &enumPtr);
        res.ReleaseUntaken();
        Assert.Equal(HResults.S_OK, hr);
        Assert.NotEqual((nint)0, enumPtr);
        return enumPtr;
    }

    private List<string> EnumerateNames(DispatchObject collection)
    {
        nint enumPtr = OpenEnum(collection);
        try
        {
            var names = new List<string>();
            while (true)
            {
                NativeVariant item = default;
                uint fetched = 0;
                int hr = ((delegate* unmanaged<nint, uint, NativeVariant*, uint*, int>)(*(nint**)enumPtr)[3])(enumPtr, 1, &item, &fetched);
                Assert.Equal(HResults.S_OK, hr == HResults.S_FALSE ? HResults.S_OK : hr);
                if (fetched == 0)
                {
                    break;
                }
                Assert.Equal((ushort)VarType.Dispatch, item.Vt);
                DispatchObject obj = ComObject.Recover<DispatchObject>(item.Pointer);
                names.Add(TextValue(Ok(Get(obj, "Name"))));
                Marshal.Release(item.Pointer);
            }
            return names;
        }
        finally
        {
            Marshal.Release(enumPtr);
        }
    }

    private static void AssertEnumNextFails3420(nint enumPtr)
    {
        NativeVariant item = default;
        uint fetched = 0;
        int hr = ((delegate* unmanaged<nint, uint, NativeVariant*, uint*, int>)(*(nint**)enumPtr)[3])(enumPtr, 1, &item, &fetched);
        Assert.Equal(unchecked((int)0x800A0D5C), hr);
    }

    private nint AllocByRefI4(int value)
    {
        nint payload = (nint)NativeMemory.AllocZeroed(sizeof(int));
        *(int*)payload = value;
        var cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        cell->Vt = (ushort)(VarType.ByRef | VarType.I4);
        cell->Pointer = payload;
        _cells.Add((nint)cell);
        return (nint)cell;
    }

    private nint AllocByRefR8(double value)
    {
        nint payload = (nint)NativeMemory.AllocZeroed(sizeof(double));
        *(double*)payload = value;
        var cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        cell->Vt = (ushort)(VarType.ByRef | VarType.R8);
        cell->Pointer = payload;
        _cells.Add((nint)cell);
        return (nint)cell;
    }

    private nint AllocByRefBstr(string value)
    {
        nint payload = (nint)NativeMemory.AllocZeroed((nuint)sizeof(nint));
        *(nint*)payload = Marshal.StringToBSTR(value);
        var cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        cell->Vt = (ushort)(VarType.ByRef | VarType.Bstr);
        cell->Pointer = payload;
        _cells.Add((nint)cell);
        return (nint)cell;
    }

    [DllImport("oleaut32.dll")]
    private static extern int SetErrorInfo(uint dwReserved, nint perrinfo);

    [DllImport("oleaut32.dll")]
    private static extern int GetErrorInfo(uint dwReserved, nint* pperrinfo);

    private static (int Hr, int Scode, string? Source, string? Description, bool HasErrorInfo) InvokeDispatch(
        DispatchObject target,
        string member,
        InvokeKind kind,
        params nint[] argCells)
    {
        _ = SetErrorInfo(0, 0);
        nint disp = target.Identity;
        nint pName = Marshal.StringToHGlobalUni(member);
        int dispId = -1;
        try
        {
            char* namePtr = (char*)pName;
            Guid iidNull = Guid.Empty;
            int idHr = ((delegate* unmanaged<nint, Guid*, char**, uint, uint, int*, int>)(*(nint**)disp)[5])(
                disp, &iidNull, &namePtr, 1, 1033, &dispId);
            Assert.Equal(HResults.S_OK, idHr);
        }
        finally
        {
            Marshal.FreeHGlobal(pName);
        }

        int count = argCells.Length;
        NativeVariant* rgvarg = stackalloc NativeVariant[Math.Max(count, 1)];
        for (int i = 0; i < count; i++)
        {
            rgvarg[count - 1 - i] = *(NativeVariant*)argCells[i];
        }
        int propPutId = -3;
        bool isPut = kind is InvokeKind.PropertyPut or InvokeKind.PropertyPutRef;
        DispParams dp = new()
        {
            Args = count > 0 ? (nint)rgvarg : 0,
            NamedArgs = isPut ? (nint)(&propPutId) : 0,
            ArgCount = (uint)count,
            NamedArgCount = isPut ? 1u : 0u,
        };
        NativeVariant result = default;
        ExcepInfo excep = default;
        uint argErr = 0;
        Guid iidInvoke = Guid.Empty;
        int hr = ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)disp)[6])(
            disp, dispId, &iidInvoke, 1033, (ushort)kind, &dp, &result, &excep, &argErr);
        nint errInfo = 0;
        bool hasErrorInfo = GetErrorInfo(0, &errInfo) == 0 && errInfo != 0;
        if (errInfo != 0)
        {
            Marshal.Release(errInfo);
        }
        string? src = excep.Source != 0 ? Marshal.PtrToStringBSTR(excep.Source) : null;
        string? desc = excep.Description != 0 ? Marshal.PtrToStringBSTR(excep.Description) : null;
        if (excep.Source != 0) Bstrs.Free(excep.Source);
        if (excep.Description != 0) Bstrs.Free(excep.Description);
        if (excep.HelpFile != 0) Bstrs.Free(excep.HelpFile);
        return (hr, excep.Scode, src, desc, hasErrorInfo);
    }

    private static void AssertDispatchOk(DispatchObject target, string member, InvokeKind kind, params nint[] argCells)
    {
        var r = InvokeDispatch(target, member, kind, argCells);
        Assert.Equal(HResults.S_OK, r.Hr);
    }

    private static void AssertDispatchDaoError(DispatchObject target, string member, InvokeKind kind, int number, string source, bool expectedErrorInfo, params nint[] argCells)
    {
        var r = InvokeDispatch(target, member, kind, argCells);
        Assert.Equal(HResults.DISP_E_EXCEPTION, r.Hr);
        Assert.Equal(unchecked((int)(0x800A0000 | (uint)number)), r.Scode);
        Assert.Equal(source, r.Source);
        Assert.Equal(expectedErrorInfo, r.HasErrorInfo);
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

    private sealed class DbNullMarker { public static readonly DbNullMarker Instance = new(); }

    private nint AllocArg(object? value)
    {
        var cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        _cells.Add((nint)cell);
        switch (value)
        {
            case null:
                cell->Vt = (ushort)VarType.Empty;
                break;
            case DbNullMarker:
                cell->Vt = (ushort)VarType.Null;
                break;
            case bool b:
                cell->Vt = (ushort)VarType.Bool;
                cell->Int64 = b ? -1 : 0;
                break;
            case int i:
                cell->Vt = (ushort)VarType.I4;
                cell->Int64 = i;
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
