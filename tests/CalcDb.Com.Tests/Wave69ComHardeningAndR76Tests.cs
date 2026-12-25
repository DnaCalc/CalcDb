using System.Runtime.InteropServices;

using AdoCommandObject = CalcDb.Com.Ado.CommandObject;
using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using AdoStreamObject = CalcDb.Com.Ado.StreamObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 69 COM lifetime/async/refcount hardening (BUG-REV-070, BUG-REV-071, BUG-REV-072,
/// BUG-REV-065, BUG-REV-068) and <c>r-q76-lab-ready-gate</c> parity closures (BUG-HRV-084,
/// BUG-SMP-083, BUG-SMP-089, BUG-SMP-078, BUG-SMP-087).
/// </summary>
[Collection(AdoAsyncHooksSuite.Name)]
public sealed unsafe class Wave69ComHardeningAndR76Tests : ComManagedTestBase
{
    private const string MvTextFixture = "2233efae95e2757c5009cbf3df66b9232d3440de6b5176e0ec4ed8ff730d81ba"; // r-cplx-rebuild-cx-mv-text.accdb
    private static readonly Guid IidOleDbCommand = new("0C733A63-2A1C-11CE-ADE5-00AA0044773D");
    private static readonly Guid IidOleDbRecordset = new("00001556-0000-0010-8000-00AA006D2EA4");

    private sealed class StubAsyncOperation(
        bool stillExecuting = true,
        Failure? pollFailure = null,
        Failure? cancelFailure = null,
        bool throwOnCancel = false)
        : AdoConnectionObject.IConnectionAsyncOperation
    {
        public bool CancelCalled { get; private set; }

        public bool TryPoll(out bool isStillExecuting, out Failure? failure)
        {
            isStillExecuting = stillExecuting;
            failure = pollFailure;
            return !stillExecuting && failure is null;
        }

        public void Cancel(out Failure? failure)
        {
            CancelCalled = true;
            if (throwOnCancel)
            {
                throw new InvalidOperationException("Simulated async cancel exception.");
            }
            failure = cancelFailure;
        }
    }

    private AdoStreamObject CreateAdoStream()
    {
        nint trackedPtr;
        Assert.Equal(HResults.S_OK, AdoStreamObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &trackedPtr));
        return Recover<AdoStreamObject>(CallResult.OfOwnedObject(trackedPtr));
    }

    private nint AllocNullBstrCell()
    {
        // Note: Raw BSTR NULL pointer (0) — ComManagedTestBase does not free 0 pointers.
        return AllocArg("") is nint p ? ZeroBstr(p) : 0;

        static nint ZeroBstr(nint cellPtr)
        {
            var v = (NativeVariant*)cellPtr;
            if (v->Pointer != 0)
            {
                Marshal.FreeBSTR(v->Pointer);
                v->Pointer = 0;
            }
            return cellPtr;
        }
    }

    // -------------------------------------------------------------------------
    // 1. Part A: BUG-REV-070, BUG-REV-071, BUG-REV-072 (ADO lifetime / async / guards)
    // -------------------------------------------------------------------------

    [Fact]
    public void BugRev070_BugRev071_BugRev072_AdoLifetime_AsyncStateCancel_And_Guards()
    {
        string dbPath = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(dbPath);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V TEXT(20))", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO T VALUES (1, 'one')", DbVersion120));
        Ok(Method(db, "Close"));

        // BUG-REV-070 #2: PutProvider after Close releases stale _properties without leaking refcount.
        nint cnPtr;
        Assert.Equal(HResults.S_OK, AdoConnectionObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &cnPtr));
        AdoConnectionObject cnIsolated = ComObject.Recover<AdoConnectionObject>(cnPtr);
        Ok(Put(cnIsolated, "Provider", AceProvider));
        nint propsPtr = Ok(Get(cnIsolated, "Properties")).Scalar.Pointer;
        DispatchObject propsObj = ComObject.Recover<DispatchObject>(propsPtr);
        nint dsPtr = Ok(Get(propsObj, "Item", "Data Source")).Scalar.Pointer;
        DispatchObject dsProp = ComObject.Recover<DispatchObject>(dsPtr);
        Ok(Put(dsProp, "Value", dbPath));
        Ok(Method(cnIsolated, "Open"));
        Ok(Method(cnIsolated, "Close"));
        Ok(Put(cnIsolated, "Provider", "Microsoft.ACE.OLEDB.16.0"));
        nint props2Ptr = Ok(Get(cnIsolated, "Properties")).Scalar.Pointer;
        Assert.NotEqual(propsPtr, props2Ptr);
        Marshal.Release(props2Ptr);
        Marshal.Release(dsPtr);
        Marshal.Release(propsPtr);
        Assert.Equal(0, Marshal.Release(cnPtr));

        // BUG-REV-070 #1: CreateOpenForExecute failure releases internal RecordsetObject cleanly.
        AdoConnectionObject cn = OpenAceConnection(dbPath, mode: 3);
        Failure missingExec = Fail(Method(cn, "Execute", "SELECT * FROM MissingTable"));
        Assert.Equal(unchecked((int)0x80040E37), missingExec.Scode);

        // BUG-REV-070 #3: Encrypted invalid file path disposes encryptedFile on open failure (file can be deleted immediately).
        string corruptPath = TempPath(".accdb");
        File.WriteAllBytes(corruptPath, new byte[64]);
        AdoConnectionObject cnBad = CreateAdoConnection();
        Ok(Put(cnBad, "Provider", AceProvider));
        DispatchObject badProps = Recover<DispatchObject>(Ok(Get(cnBad, "Properties")));
        Ok(Put(Item(badProps, "Data Source"), "Value", corruptPath));
        Ok(Put(Item(badProps, "Jet OLEDB:Database Password"), "Value", "secret"));
        Failure badOpen = Fail(Method(cnBad, "Open"));
        Assert.NotEqual(0, badOpen.Scode);
        File.Delete(corruptPath);
        Assert.False(File.Exists(corruptPath));

        // BUG-REV-071 #1: Connection.State returns 5 (adStateOpen | adStateExecuting) while an async Recordset executes.
        var asyncStub = new StubAsyncOperation(stillExecuting: true);
        cn.EnterAsyncRecordset(asyncStub);
        try
        {
            Assert.Equal(5, Int32Value(Ok(Get(cn, "State"))));
        }
        finally
        {
            cn.LeaveAsyncRecordset(asyncStub);
        }
        Assert.Equal(1, Int32Value(Ok(Get(cn, "State"))));

        // BUG-REV-072 #2: AdoLookup.Find treats null BSTR as "" -> 0x800A0CC1 (NotFound) instead of NotAsked/NotModelled.
        DispatchObject cnProps = Recover<DispatchObject>(Ok(Get(cn, "Properties")));
        MemberDecl itemDecl = cnProps.Declaration.Member("Item", InvokeKind.PropertyGet);
        Failure nullLookup = Fail(cnProps.Run(itemDecl, [AllocNullBstrCell()]));
        Assert.Equal(unchecked((int)0x800A0CC1), nullLookup.Scode);
        Ok(Method(cn, "Close"));

        // BUG-REV-071 #2 & BUG-REV-072 #1: adAsyncConnect (Options=16) guards properties with 0x800A0E81 while connecting,
        // and Connection.Cancel() cancels the async connect cleanly instead of failing 0x800A0E81.
        AdoConnectionObject cnAsync = CreateAdoConnection();
        Ok(Put(cnAsync, "Provider", AceProvider));
        Ok(Put(cnAsync, "ConnectionString", $"Provider={AceProvider};Data Source={dbPath}"));
        using (CalcDb.Com.Ado.AdoAsyncTestHooks.PauseScope connectGate = CalcDb.Com.Ado.AdoAsyncTestHooks.PauseAsyncCompletion())
        {
            Ok(Method(cnAsync, "Open", Missing(), Missing(), Missing(), 16)); // adAsyncConnect = 16
            Assert.Equal(2, Int32Value(Ok(Get(cnAsync, "State")))); // adStateConnecting

            Assert.Equal(unchecked((int)0x800A0E81), Fail(Put(cnAsync, "Provider", AceProvider)).Scode);
            Assert.Equal(unchecked((int)0x800A0E81), Fail(Get(cnAsync, "ConnectionString")).Scode);
            Assert.Equal(unchecked((int)0x800A0E81), Fail(Put(cnAsync, "ConnectionString", "x")).Scode);
            Assert.Equal(unchecked((int)0x800A0E81), Fail(Put(cnAsync, "Mode", 3)).Scode);
            Assert.Equal(unchecked((int)0x800A0E81), Fail(Get(cnAsync, "DefaultDatabase")).Scode);
            Assert.Equal(unchecked((int)0x800A0E81), Fail(Put(cnAsync, "DefaultDatabase", "db")).Scode);
            Assert.Equal(unchecked((int)0x800A0E81), Fail(Get(cnAsync, "Properties")).Scode);

            Ok(Method(cnAsync, "Cancel"));
            connectGate.Release();
        }
        Assert.Equal(0, Int32Value(Ok(Get(cnAsync, "State"))));

        // Properties work again after Cancel completes.
        Assert.Equal(AceProvider, TextValue(Ok(Get(cnAsync, "Provider"))));

        // BUG-REV-072 #3: OnFinalRelease swallows exceptions thrown by cancelling active async operations.
        nint cnThrowPtr;
        Assert.Equal(HResults.S_OK, AdoConnectionObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &cnThrowPtr));
        AdoConnectionObject cnThrow = ComObject.Recover<AdoConnectionObject>(cnThrowPtr);
        var throwOp = new StubAsyncOperation(stillExecuting: true, throwOnCancel: true);
        cnThrow.EnterAsyncRecordset(throwOp);
        Assert.Equal(0, Marshal.Release(cnThrowPtr));
        Assert.True(throwOp.CancelCalled);
    }

    // -------------------------------------------------------------------------
    // 2. Part A: BUG-REV-065 & BUG-REV-068 (DAO SeeChanges row-token + GetRows + linked complex child)
    // -------------------------------------------------------------------------

    [Fact]
    public void BugRev065_BugRev068_DaoSeeChanges_Repositioning_GetRows_And_LinkedComplexChild()
    {
        string dbPath = TempPath(".accdb");
        DatabaseObject seed = CreateDaoDatabase(dbPath);
        Ok(Method(seed, "Execute", "CREATE TABLE Items (ID LONG CONSTRAINT PK_Items PRIMARY KEY, Code TEXT(20), Val LONG)", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO Items VALUES (1, 'A', 10)", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO Items VALUES (2, 'B', 20)", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO Items VALUES (3, 'C', 30)", DbVersion120));
        Ok(Method(seed, "Close"));

        // BUG-REV-065: TableCursor ChildRowToken increments on SetIndex, Seek, SetPercentPosition, GetRows;
        // and Dynaset RecordsetObject + dbSeeChanges(512) captures row baseline on SetPercentPosition and GetRows.
        DatabaseObject db1 = OpenDaoPath(dbPath);
        DatabaseObject db2 = OpenDaoPath(dbPath);

        RecordsetObject rsTable = Recover<RecordsetObject>(Ok(Method(db1, "OpenRecordset", "Items", DbOpenTable)));
        int tok0 = rsTable.ChildRowToken;
        Ok(Put(rsTable, "Index", "PK_Items"));
        Assert.True(rsTable.ChildRowToken > tok0);
        int tok1 = rsTable.ChildRowToken;
        Ok(Method(rsTable, "Seek", "=", 2));
        Assert.True(rsTable.ChildRowToken > tok1);
        int tok2 = rsTable.ChildRowToken;
        Ok(Put(rsTable, "PercentPosition", 0.0));
        Assert.True(rsTable.ChildRowToken > tok2);
        int tok3 = rsTable.ChildRowToken;
        Ok(Method(rsTable, "GetRows", 1)).ReleaseUntaken();
        Assert.True(rsTable.ChildRowToken > tok3);
        Ok(Method(rsTable, "Close"));

        RecordsetObject rsSeeTable = Recover<RecordsetObject>(Ok(Method(db1, "OpenRecordset", "Items", DbOpenDynaset, 512)));
        Ok(Put(rsSeeTable, "PercentPosition", 0.0));
        Ok(Method(db2, "Execute", "UPDATE Items SET Val = 100 WHERE ID = 1", DbVersion120));
        Assert.Equal(3197, Fail(Method(rsSeeTable, "Edit")).Number);
        Ok(Method(rsSeeTable, "Close"));

        // BUG-REV-068 #2: SelectRecordset.GetRows advances row token, family population, and EOF consistently.
        SelectRecordsetObject rsDyn = Recover<SelectRecordsetObject>(Ok(Method(db1, "OpenRecordset", "SELECT ID, Code, Val FROM Items ORDER BY ID", DbOpenDynaset, 512)));
        Ok(Method(rsDyn, "GetRows", 1)).ReleaseUntaken(); // reads row 1 and stops on row 2
        Ok(Method(db2, "Execute", "UPDATE Items SET Val = 222 WHERE ID = 2", DbVersion120));
        Assert.Equal(3197, Fail(Method(rsDyn, "Edit")).Number);

        // Reading remaining rows via GetRows to EOF sets EOF = true and marks family populated cleanly.
        Ok(Method(rsDyn, "GetRows", 10)).ReleaseUntaken();
        Assert.True(BoolValue(Ok(Get(rsDyn, "EOF"))));
        Ok(Method(rsDyn, "Close"));

        // BUG-REV-068 #1: Linked-table SELECT with Complex column reads ComplexChildRecordset through _linkedTargetSession.
        string targetPath = CopyFixture(MvTextFixture, ".accdb");
        string frontEndPath = TempPath(".accdb");
        DatabaseObject fe = CreateDaoDatabase(frontEndPath);
        DispatchObject tdf = Recover<DispatchObject>(Ok(Method(fe, "CreateTableDef", "LinkedComplex")));
        Ok(Put(tdf, "Connect", $";DATABASE={targetPath}"));
        Ok(Put(tdf, "SourceTableName", "T"));
        Ok(Method(Recover<DispatchObject>(Ok(Get(fe, "TableDefs"))), "Append", tdf));

        SelectRecordsetObject rsLinked = Recover<SelectRecordsetObject>(Ok(Method(fe, "OpenRecordset", "SELECT ID, Tags FROM LinkedComplex ORDER BY ID", DbOpenSnapshot)));
        DispatchObject childField = Item(Recover<DispatchObject>(Ok(Get(rsLinked, "Fields"))), "Tags");
        ComplexChildRecordsetObject childRs = Recover<ComplexChildRecordsetObject>(Ok(Get(childField, "Value")));
        DispatchObject valField = Item(Recover<DispatchObject>(Ok(Get(childRs, "Fields"))), "Value");
        Assert.False(BoolValue(Ok(Get(childRs, "EOF"))));
        string firstTag = TextValue(Ok(Get(valField, "Value")));
        Assert.False(string.IsNullOrEmpty(firstTag));
        Ok(Method(childRs, "Close"));
        Ok(Method(rsLinked, "Close"));
        Ok(Method(fe, "Close"));
        Ok(Method(db2, "Close"));
        Ok(Method(db1, "Close"));
    }

    // -------------------------------------------------------------------------
    // 3. Part B: BUG-HRV-084 (c6bc00e0c6.a1) — Command parameter reuse
    // -------------------------------------------------------------------------

    [Fact]
    public void BugHrv084_AdoCommand_ParameterReuse_And_BooleanMismatchParity()
    {
        string dbPath = TempPath(".accdb");
        DatabaseObject seed = CreateDaoDatabase(dbPath);
        Ok(Method(seed, "Close"));

        AdoConnectionObject cn = OpenAceConnection(dbPath, mode: 3);
        Ok(Method(cn, "Execute", "CREATE TABLE TNum (ID LONG CONSTRAINT PK_TNum PRIMARY KEY, N DECIMAL(18, 4))", Missing(), 129));
        Ok(Method(cn, "Execute", "CREATE TABLE TBool (ID LONG CONSTRAINT PK_TBool PRIMARY KEY, B BIT)", Missing(), 129));

        // cNum (c6bc00e0c6.a1 calls 183-194): adNumeric (131) reused with VT_NULL SUCCEEDS!
        AdoCommandObject cmdNum = CreateAdoCommand();
        Ok(PutRef(cmdNum, "ActiveConnection", cn));
        Ok(Put(cmdNum, "CommandType", 1));
        Ok(Put(cmdNum, "CommandText", "INSERT INTO TNum (ID, N) VALUES (?, ?)"));
        DispatchObject pNumColl = Recover<DispatchObject>(Ok(Get(cmdNum, "Parameters")));
        DispatchObject pId = Recover<DispatchObject>(Ok(Method(cmdNum, "CreateParameter", "id", 3, 1, 0, 1)));
        Ok(Method(pNumColl, "Append", pId));
        DispatchObject pN = Recover<DispatchObject>(Ok(Method(cmdNum, "CreateParameter", "n", 131, 1, 0, "12.34")));
        Ok(Put(pN, "Precision", 18));
        Ok(Put(pN, "NumericScale", 4));
        Ok(Method(pNumColl, "Append", pN));
        Ok(Method(cmdNum, "Execute", Missing(), Missing(), 128));

        Ok(Put(pId, "Value", 2));
        Ok(Put(pN, "Value", DbNull()));
        Ok(Method(cmdNum, "Execute", Missing(), Missing(), 128));

        // cBl (c6bc00e0c6.a1): adBoolean True -> True ok, True -> Null ok, True -> False 0x80040E07, False -> True 0x80040E07.
        AdoCommandObject cmdBool = CreateAdoCommand();
        Ok(PutRef(cmdBool, "ActiveConnection", cn));
        Ok(Put(cmdBool, "CommandType", 1));
        Ok(Put(cmdBool, "CommandText", "INSERT INTO TBool (ID, B) VALUES (?, ?)"));
        DispatchObject pBoolColl = Recover<DispatchObject>(Ok(Get(cmdBool, "Parameters")));
        DispatchObject pbId = Recover<DispatchObject>(Ok(Method(cmdBool, "CreateParameter", "id", 3, 1, 0, 1)));
        DispatchObject pbFlag = Recover<DispatchObject>(Ok(Method(cmdBool, "CreateParameter", "b", 11, 1, 0, true)));
        Ok(Method(pBoolColl, "Append", pbId));
        Ok(Method(pBoolColl, "Append", pbFlag));
        Ok(Method(cmdBool, "Execute", Missing(), Missing(), 128));

        // Same bool succeeds:
        Ok(Put(pbId, "Value", 2));
        Ok(Put(pbFlag, "Value", true));
        Ok(Method(cmdBool, "Execute", Missing(), Missing(), 128));

        // Null bool succeeds:
        Ok(Put(pbId, "Value", 3));
        Ok(Put(pbFlag, "Value", DbNull()));
        Ok(Method(cmdBool, "Execute", Missing(), Missing(), 128));

        // Opposite bool False refuses 0x80040E07:
        Ok(Put(pbId, "Value", 4));
        Ok(Put(pbFlag, "Value", false));
        Failure flipFail = Fail(Method(cmdBool, "Execute", Missing(), Missing(), 128));
        Assert.Equal(unchecked((int)0x80040E07), flipFail.Scode);
        Assert.Equal(AceErrorSource, flipFail.Source);
        Assert.Equal(5003071, flipFail.HelpContext);
        Assert.Equal(IidOleDbCommand, flipFail.ErrorInfoIid);

        // Sticky non-null after mutation still refuses 0x80040E07:
        Ok(Put(pbFlag, "Value", true));
        Assert.Equal(unchecked((int)0x80040E07), Fail(Method(cmdBool, "Execute", Missing(), Missing(), 128)).Scode);
        Ok(Method(cn, "Close"));
    }

    // -------------------------------------------------------------------------
    // 4. Part B: BUG-SMP-083 (c6bc00e0c6.a1) — Stream LineSeparator, ReadText(-2), SkipLine, ascii, CopyTo
    // -------------------------------------------------------------------------

    [Fact]
    public void BugSmp083_AdoStream_LineSeparator_Ascii_ReadLine_SkipLine_And_BoundedBinaryCopyTo()
    {
        // ASCII + LineSeparator before Open + adWriteLine (1) + ReadText(-1)
        AdoStreamObject stAscii = CreateAdoStream();
        Ok(Put(stAscii, "Type", 2));
        Ok(Put(stAscii, "Charset", "ascii"));
        Ok(Put(stAscii, "LineSeparator", 10)); // adLF before Open succeeds
        Ok(Method(stAscii, "Open"));
        Ok(Method(stAscii, "WriteText", "alpha", 1)); // adWriteLine appends "\n"
        Ok(Method(stAscii, "WriteText", "beta", 0));
        Ok(Put(stAscii, "Position", 0));
        Assert.Equal("alpha\nbeta", TextValue(Ok(Method(stAscii, "ReadText", -1))));
        Ok(Method(stAscii, "Close"));

        // Unicode + adCR (13): ReadText(-2) + SkipLine + EOS
        AdoStreamObject stUni = CreateAdoStream();
        Ok(Put(stUni, "Type", 2));
        Ok(Put(stUni, "LineSeparator", 13));
        Ok(Method(stUni, "Open"));
        Ok(Method(stUni, "WriteText", "r1\rr2\rr3", 0));
        Ok(Put(stUni, "Position", 0));
        Assert.Equal("r1", TextValue(Ok(Method(stUni, "ReadText", -2))));
        Ok(Method(stUni, "SkipLine"));
        Assert.False(BoolValue(Ok(Get(stUni, "EOS"))));
        Assert.Equal("r3", TextValue(Ok(Method(stUni, "ReadText", -2))));
        Assert.True(BoolValue(Ok(Get(stUni, "EOS"))));
        Ok(Method(stUni, "Close"));

        // UTF-8 + adCRLF (-1): ReadText(-2) + SkipLine
        AdoStreamObject stUtf8 = CreateAdoStream();
        Ok(Put(stUtf8, "Type", 2));
        Ok(Put(stUtf8, "Charset", "utf-8"));
        Ok(Put(stUtf8, "LineSeparator", -1));
        Ok(Method(stUtf8, "Open"));
        Ok(Method(stUtf8, "WriteText", "u1", 1));
        Ok(Method(stUtf8, "WriteText", "u2", 1));
        Ok(Method(stUtf8, "WriteText", "u3", 0));
        Ok(Put(stUtf8, "Position", 0));
        Assert.Equal("u1", TextValue(Ok(Method(stUtf8, "ReadText", -2))));
        Ok(Method(stUtf8, "SkipLine"));
        Assert.Equal("u3", TextValue(Ok(Method(stUtf8, "ReadText", -2))));
        Assert.True(BoolValue(Ok(Get(stUtf8, "EOS"))));
        Ok(Method(stUtf8, "Close"));

        // Bounded binary CopyTo (c6bc00e0c6.a1 call 248)
        AdoStreamObject bSrc = CreateAdoStream();
        AdoStreamObject bDst = CreateAdoStream();
        Ok(Put(bSrc, "Type", 1));
        Ok(Put(bDst, "Type", 1));
        Ok(Method(bSrc, "Open"));
        Ok(Method(bDst, "Open"));
        Ok(Method(bSrc, "Write", new byte[] { 1, 2, 3, 4, 5 }));
        Ok(Put(bSrc, "Position", 1));
        Ok(Method(bSrc, "CopyTo", bDst, 2));
        Assert.Equal(3, Int32Value(Ok(Get(bSrc, "Position"))));
        Assert.Equal(2, Int32Value(Ok(Get(bDst, "Size"))));
        Ok(Put(bDst, "Position", 0));
        Assert.Equal([2, 3], BytesValueOf(Ok(Method(bDst, "Read", -1))));
        Ok(Method(bSrc, "Close"));
        Ok(Method(bDst, "Close"));
    }

    // -------------------------------------------------------------------------
    // 5. Part B: BUG-SMP-089 (c6bc00e0c6.a1) & BUG-SMP-078 (b14a7ad016.a1) — Disconnected ADTG/XML + closed Stream
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(0)] // adPersistADTG
    [InlineData(1)] // adPersistXML
    public void BugSmp089_BugSmp078_DisconnectedPersisted_EditAddNewFilterReconnectUpdateBatch_And_ClosedStream(int persistFormat)
    {
        string dbPath = TempPath(".accdb");
        DatabaseObject seed = CreateDaoDatabase(dbPath);
        Ok(Method(seed, "Execute", "CREATE TABLE TP (ID LONG CONSTRAINT PK_TP PRIMARY KEY, Name TEXT(20))", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO TP VALUES (1, 'One')", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO TP VALUES (2, 'Two')", DbVersion120));
        Ok(Method(seed, "Close"));

        AdoConnectionObject cn1 = OpenAceConnection(dbPath, mode: 3);
        AdoRecordsetObject rsSave = CreateAdoRecordset();
        Ok(Put(rsSave, "CursorLocation", 3));
        Ok(Method(rsSave, "Open", "SELECT ID, Name FROM TP ORDER BY ID", cn1, 3, 4, 1));

        AdoStreamObject stm = CreateAdoStream();
        Ok(Method(rsSave, "Save", stm, persistFormat));
        Ok(Method(rsSave, "Close"));
        Ok(Method(cn1, "Close"));

        // Closed stream refuses rs.Open with 0x800A0BB9 (BUG-SMP-078 b14a7ad016.a1 call 126).
        AdoStreamObject closedStm = CreateAdoStream();
        AdoRecordsetObject rsClosedStm = CreateAdoRecordset();
        Failure closedFail = Fail(Method(rsClosedStm, "Open", closedStm, Missing(), 3, 1, Missing()));
        Assert.Equal(unchecked((int)0x800A0BB9), closedFail.Scode);
        Assert.Equal("ADODB.Recordset", closedFail.Source);
        Assert.Equal(1240641, closedFail.HelpContext);
        Assert.Equal(IidOleDbRecordset, closedFail.ErrorInfoIid);

        // Reopen disconnected persisted Stream with omitted LockType -> defaults to 4 (adLockBatchOptimistic).
        Ok(Put(stm, "Position", 0));
        AdoRecordsetObject rsOff = CreateAdoRecordset();
        Ok(Method(rsOff, "Open", stm));
        Assert.Equal(3, Int32Value(Ok(Get(rsOff, "CursorLocation"))));
        Assert.Equal(4, Int32Value(Ok(Get(rsOff, "LockType"))));

        // Offline edit row 1 + Update
        DispatchObject fOff = Recover<DispatchObject>(Ok(Get(rsOff, "Fields")));
        Ok(Put(Item(fOff, "Name"), "Value", "OneEdited"));
        Ok(Method(rsOff, "Update"));

        // Offline AddNew + Update
        Ok(Method(rsOff, "AddNew"));
        Ok(Put(Item(fOff, "ID"), "Value", 3));
        Ok(Put(Item(fOff, "Name"), "Value", "ThreeAdded"));
        Ok(Method(rsOff, "Update"));

        // Filter = 1 (adFilterPendingRecords) sees 2 pending rows
        Ok(Put(rsOff, "Filter", 1));
        Assert.Equal(2, Int32Value(Ok(Get(rsOff, "RecordCount"))));
        Ok(Put(rsOff, "Filter", 0));

        // Reconnect and UpdateBatch(3)
        AdoConnectionObject cn2 = OpenAceConnection(dbPath, mode: 3);
        Ok(PutRef(rsOff, "ActiveConnection", cn2));
        Ok(Method(rsOff, "UpdateBatch", 3));
        Ok(Method(rsOff, "Close"));

        // Verify in database
        AdoRecordsetObject rsCheck = CreateAdoRecordset();
        Ok(Method(rsCheck, "Open", "SELECT ID, Name FROM TP ORDER BY ID", cn2, 0, 1, 1));
        DispatchObject fCheck = Recover<DispatchObject>(Ok(Get(rsCheck, "Fields")));
        Assert.Equal(1, Int32Value(Ok(Get(Item(fCheck, "ID"), "Value"))));
        Assert.Equal("OneEdited", TextValue(Ok(Get(Item(fCheck, "Name"), "Value"))));
        Ok(Method(rsCheck, "MoveNext"));
        Assert.Equal(2, Int32Value(Ok(Get(Item(fCheck, "ID"), "Value"))));
        Assert.Equal("Two", TextValue(Ok(Get(Item(fCheck, "Name"), "Value"))));
        Ok(Method(rsCheck, "MoveNext"));
        Assert.Equal(3, Int32Value(Ok(Get(Item(fCheck, "ID"), "Value"))));
        Assert.Equal("ThreeAdded", TextValue(Ok(Get(Item(fCheck, "Name"), "Value"))));
        Ok(Method(rsCheck, "Close"));
        Ok(Method(cn2, "Close"));
        Ok(Method(stm, "Close"));
    }

    // -------------------------------------------------------------------------
    // 6. Part B: BUG-SMP-087 (589e0df79e.a1 calls 113-120) — Jet 4 .mdb saved UNION snapshot
    // -------------------------------------------------------------------------

    [Fact]
    public void BugSmp087_Jet4Mdb_SavedUnionAndUnionAll_OpenSnapshot_Succeeds_And_DynasetRemainsRefused()
    {
        string mdbPath = TempPath(".mdb");
        DatabaseObject db = CreateDaoDatabase(mdbPath, DbVersion40);
        Ok(Method(db, "Execute", "CREATE TABLE TA (ID LONG, N TEXT(10))", 128));
        Ok(Method(db, "Execute", "CREATE TABLE TB (ID LONG, N TEXT(10))", 128));
        Ok(Method(db, "Execute", "INSERT INTO TA VALUES (1, 'a')", 128));
        Ok(Method(db, "Execute", "INSERT INTO TB VALUES (1, 'a')", 128));
        Ok(Method(db, "Execute", "INSERT INTO TB VALUES (2, 'b')", 128));

        _ = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef", "QUnion", "SELECT ID, N FROM TA UNION SELECT ID, N FROM TB")));
        _ = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef", "QUnionAll", "SELECT ID, N FROM TA UNION ALL SELECT ID, N FROM TB")));

        // Snapshot (type = 4, options = 0) via Database.OpenRecordset and QueryDef.OpenRecordset succeed on Jet 4 .mdb:
        SelectRecordsetObject rsU = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "QUnion", DbOpenSnapshot)));
        var uIds = new List<int>();
        while (!BoolValue(Ok(Get(rsU, "EOF"))))
        {
            uIds.Add(Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rsU, "Fields"))), "ID"), "Value"))));
            Ok(Method(rsU, "MoveNext"));
        }
        Assert.Equal([1, 2], [.. uIds.OrderBy(x => x)]);
        Ok(Method(rsU, "Close"));

        DispatchObject qUnionAll = Item(Recover<DispatchObject>(Ok(Get(db, "QueryDefs"))), "QUnionAll");
        SelectRecordsetObject rsUa = Recover<SelectRecordsetObject>(Ok(Method(qUnionAll, "OpenRecordset", DbOpenSnapshot)));
        int uaCount = 0;
        while (!BoolValue(Ok(Get(rsUa, "EOF"))))
        {
            uaCount++;
            Ok(Method(rsUa, "MoveNext"));
        }
        Assert.Equal(3, uaCount);
        Ok(Method(rsUa, "Close"));

        // Dynaset (type = 2) on Jet 4 .mdb saved UNION remains honestly unrecorded (NotImplemented):
        Failure dynFail = Fail(Method(db, "OpenRecordset", "QUnion", DbOpenDynaset));
        Assert.Equal(unchecked((int)0x80004001), dynFail.Scode);
        Ok(Method(db, "Close"));
    }

    private static byte[] BytesValueOf(CallResult result)
    {
        try
        {
            NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
            Assert.Equal(VarType.Array | VarType.UI1, (VarType)v.Vt);
            if (v.Pointer == 0)
            {
                return [];
            }
            (int Lower, int Count)[] shape = SafeArrays.Shape(v.Pointer);
            Assert.Single(shape);
            return new ReadOnlySpan<byte>(SafeArrays.ElementPointer(v.Pointer, shape[0].Lower), shape[0].Count).ToArray();
        }
        finally
        {
            result.ReleaseUntaken();
        }
    }
}
