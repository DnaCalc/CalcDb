using System.Runtime.InteropServices;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoOpenSession = CalcDb.Com.Ado.AdoOpenSession;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using AdoSelectContext = CalcDb.Com.Ado.AdoSelectContext;
using AdoSelectRoute = CalcDb.Com.Ado.AdoSelectRoute;
using AdoStreamObject = CalcDb.Com.Ado.StreamObject;
using AdoxCatalogObject = CalcDb.Com.Ado.AdoxCatalogObject;
using AdoxTableObject = CalcDb.Com.Ado.AdoxTableObject;
using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 77 Track 2 COM / ADO / ADOX / DAO regression tests (II-12, R-ADO-1, R-ADOX-1, R-DAO-1, R-CURSOR-1, W-08, W-09):
/// <list type="bullet">
///   <item>BUG-REV-083: <c>CancelBatch(adAffectGroup)</c> empty-view BOF/EOF, <c>ClientAddNew</c> rollback on
///     client immediate optimistic <c>(3,3,3)</c> update failure and deleted-current view exhaustion,
///     <c>TryPollAsyncExecute</c> <c>ExecuteComplete</c> pairing on <c>!OpenedFromOpen</c> provider errors,
///     <c>CancelAsyncExecute</c> fault unwedging, and <c>CreateOpenFromPersisted</c> error propagation.</item>
///   <item>BUG-REV-080 + BUG-CRB-113 (ADOX): existing <c>DECIMAL(p, s)</c> <c>Precision</c>/<c>NumericScale</c> readback,
///     standalone <c>Table</c>/<c>Column</c> <c>ParentCatalog</c> binding on <c>Tables.Append</c>, negative
///     <c>DefinedSize</c> and <c>NumericScale &gt; Precision</c>/<c>Precision &gt; 28</c> validation, <c>LINK</c> /
///     <c>VIEW</c> <c>Columns</c> honest refusals, and <c>ActiveConnection</c> / <c>Tables.Delete</c> cache eviction.</item>
///   <item>BUG-CRB-113 (Stream, ADO Find/Filter, DAO SelectRecordset Find): BOM-only and empty-ASCII <c>Stream.CopyTo</c>
///     honest refusals without premature <c>Position</c> mutation, server <c>adOpenKeyset</c> <c>Find</c>/<c>Filter</c>
///     pending-edit guards, and DAO <c>SelectRecordset</c> all-deleted <c>FindFirst</c>/<c>FindLast</c> BOF+EOF,
///     appended-row <c>FindPrevious</c> NoMatch cursor re-park, and mid-scan <c>RowTest.Failed</c> cursor restoration.</item>
/// </list>
/// </summary>
[Collection(AdoAsyncHooksSuite.Name)]
public sealed unsafe class Wave77ComAdoDaoFixesTests : ComManagedTestBase
{
    private AdoStreamObject CreateAdoStream()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoStreamObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        return Recover<AdoStreamObject>(CallResult.OfScalar(VarType.Dispatch, ptr));
    }

    private AdoxCatalogObject CreateAdoxCatalog()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoxCatalogObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        return Recover<AdoxCatalogObject>(CallResult.OfScalar(VarType.Dispatch, ptr));
    }

    private AdoxTableObject CreateAdoxTable()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoxTableObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        return Recover<AdoxTableObject>(CallResult.OfScalar(VarType.Dispatch, ptr));
    }

    private string[] ReadIndexedNames(DispatchObject collection)
    {
        int count = Int32Value(Ok(Get(collection, "Count")));
        var names = new string[count];
        for (int i = 0; i < count; i++)
        {
            names[i] = TextValue(Ok(Get(Item(collection, i), "Name")));
        }
        return names;
    }

    // -------------------------------------------------------------------------
    // 1. BUG-REV-083: ClientAddNew (3,3,3) failure rollback, deleted-current recovery,
    //    CancelBatch(2), async ExecuteComplete pairing, CreateOpenFromPersisted
    // -------------------------------------------------------------------------

    [Fact]
    public void BugRev083_ClientAddNewImmediateRollback_DeletedCurrentRecovery_And_AsyncProviderErrorEvent()
    {
        string dbPath = TempPath(".accdb");
        DatabaseObject seed = CreateDaoDatabase(dbPath);
        Ok(Method(seed, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V TEXT(20) NOT NULL)", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO T VALUES (1, 'one')", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO T VALUES (2, 'two')", DbVersion120));
        Ok(Method(seed, "Close"));

        AdoConnectionObject cn = OpenAceConnection(dbPath, mode: 3);

        // (a) Client immediate optimistic (3,3,3): AddNew("ID", 1) fails ClientUpdate (duplicate PK / NOT NULL V)
        // and must cancel the newly staged row and restore pre-AddNew position + EditMode == 0.
        AdoRecordsetObject rsImm = CreateAdoRecordset();
        Ok(Put(rsImm, "CursorLocation", 3));
        Ok(Method(rsImm, "Open", "SELECT ID, V FROM T ORDER BY ID", cn, 3, 3, 1));
        Ok(Method(rsImm, "MoveLast"));
        Assert.Equal(2, Int32Value(Ok(Get(rsImm, "AbsolutePosition"))));

        Failure dupAdd = Fail(Method(rsImm, "AddNew", "ID", 1));
        Assert.NotEqual(0, dupAdd.Scode);
        Assert.Equal(0, Int32Value(Ok(Get(rsImm, "EditMode"))));
        Assert.Equal(2, Int32Value(Ok(Get(rsImm, "RecordCount"))));
        Assert.Equal(2, Int32Value(Ok(Get(rsImm, "AbsolutePosition"))));
        DispatchObject immFields = Recover<DispatchObject>(Ok(Get(rsImm, "Fields")));
        Assert.Equal(2, Int32Value(Ok(Get(Item(immFields, "ID"), "Value"))));
        Ok(Method(rsImm, "Close"));

        // (b) Client batch (3,3,4): CancelBatch(adAffectGroup = 2) on pending filter empties view -> BOF=True/EOF=True;
        // single-row filtered view where current row is deleted (IsDeletedCurrent == true, cb.View.Count == 0), then
        // AddNew("ID", "bad") fails TryStageFieldPut -> restores clean BOF=True/EOF=True and parameterless Update()
        // does not act on the purged row.
        AdoRecordsetObject rsDel = CreateAdoRecordset();
        Ok(Put(rsDel, "CursorLocation", 3));
        Ok(Method(rsDel, "Open", "SELECT ID, V FROM T ORDER BY ID", cn, 3, 4, 1));
        Ok(Method(rsDel, "AddNew"));
        DispatchObject delFields = Recover<DispatchObject>(Ok(Get(rsDel, "Fields")));
        Ok(Put(Item(delFields, "ID"), "Value", 99));
        Ok(Put(Item(delFields, "V"), "Value", "staged"));
        Ok(Method(rsDel, "Update"));
        Ok(Put(rsDel, "Filter", 1)); // adFilterPendingRecords
        Assert.Equal(1, Int32Value(Ok(Get(rsDel, "RecordCount"))));
        Ok(Method(rsDel, "CancelBatch", 2)); // adAffectGroup
        Assert.Equal(0, Int32Value(Ok(Get(rsDel, "RecordCount"))));
        Assert.True(BoolValue(Ok(Get(rsDel, "BOF"))));
        Assert.True(BoolValue(Ok(Get(rsDel, "EOF"))));
        Ok(Put(rsDel, "Filter", 0));

        Ok(Put(rsDel, "Filter", "ID = 1"));
        Assert.Equal(1, Int32Value(Ok(Get(rsDel, "RecordCount"))));
        Ok(Method(rsDel, "Delete", 1));
        Failure badOnDeleted = Fail(Method(rsDel, "AddNew", "ID", "not-an-integer"));
        Assert.NotEqual(0, badOnDeleted.Scode);
        Assert.Equal(0, Int32Value(Ok(Get(rsDel, "RecordCount"))));
        Assert.True(BoolValue(Ok(Get(rsDel, "BOF"))));
        Assert.True(BoolValue(Ok(Get(rsDel, "EOF"))));
        Ok(Method(rsDel, "Update")); // Must no-op on BOF/EOF without acting on purged newRow
        Ok(Method(rsDel, "CancelBatch", 3));
        Ok(Put(rsDel, "Filter", 0));
        Assert.Equal(2, Int32Value(Ok(Get(rsDel, "RecordCount"))));
        Ok(Method(rsDel, "Close"));

        // (c) CancelAsyncExecute on a faulted AsyncExecuteOperation cleans up ConnectionObject without wedging State == 5.
        AdoOpenSession faultSession = cn.OpenSession!;
        var faultCtx = new AdoSelectContext(IsMdb: false, AdoSelectRoute.ConnectionExecuteSql, CursorLocation: 2, CursorType: 0, LockType: 1);
        using var faultCts = new CancellationTokenSource();
        var faultTcs = new TaskCompletionSource<AdoRecordsetObject.AsyncExecuteOutcome>();
        var faultOp = new AdoRecordsetObject.AsyncExecuteOperation(cn, faultSession, faultCtx, [], faultCts)
        {
            OpenedFromOpen = false,
            Task = faultTcs.Task
        };
        AdoRecordsetObject rsFault = AdoRecordsetObject.CreatePendingForAsyncExecute(cn, "SELECT ID FROM T", faultOp);
        cn.EnterAsyncRecordset(faultOp);
        faultOp.MarkConnectionEntered();
        Assert.Equal(5, Int32Value(Ok(Get(cn, "State"))));
        faultTcs.SetException(new InvalidOperationException("injected w77 fault"));
        rsFault.CancelAsyncExecute(out Failure? cancelFaultFail, abort: true);
        Assert.NotNull(cancelFaultFail);
        Assert.Equal(1, Int32Value(Ok(Get(cn, "State"))));

        // (d) CreateOpenFromPersisted propagates OpenFromPersisted failure instead of returning a half-open Recordset.
        using var emptyPersist = new PersistedRecordsetData([], [], null, isUpdatable: false);
        Failure persistFail = Fail(AdoRecordsetObject.CreateOpenFromPersisted(emptyPersist, null, requestedLockType: 3));
        Assert.StartsWith("NotModelled.AdoPersistLockType", persistFail.Description, StringComparison.Ordinal);

        // (e) TryPollAsyncExecute on !OpenedFromOpen (Connection.Execute(..., adAsyncExecute)) with ProviderError
        // sets Connection.Errors, emits ExecuteComplete(ErrorsOccurred), and unwedges Connection.State == 1.
        var observedEvents = new List<(int DispId, int Status, bool HasError)>();
        var sink = new ConnectionEventCaptureSink(observedEvents);
        nint cnPtr;
        Assert.Equal(HResults.S_OK, cn.QueryInterface(NativeRoute.IidIDispatch, &cnPtr));
        uint cookie = AdviseConnectionEvents(cnPtr, sink);
        try
        {
            AdoOpenSession session = cn.OpenSession!;
            var selectContext = new AdoSelectContext(IsMdb: false, AdoSelectRoute.ConnectionExecuteSql, CursorLocation: 2, CursorType: 0, LockType: 1);
            using var cts = new CancellationTokenSource();
            MappedProviderError providerErr = AdoSqlErrors.CommandTextNotSet();
            var opTcs = new TaskCompletionSource<AdoRecordsetObject.AsyncExecuteOutcome>();
            var op = new AdoRecordsetObject.AsyncExecuteOperation(cn, session, selectContext, [], cts)
            {
                OpenedFromOpen = false,
                Task = opTcs.Task
            };
            AdoRecordsetObject rsAsync = AdoRecordsetObject.CreatePendingForAsyncExecute(cn, "SELECT FROM", op);
            cn.EnterAsyncRecordset(op);
            op.MarkConnectionEntered();
            Assert.Equal(5, Int32Value(Ok(Get(cn, "State"))));

            opTcs.SetResult(new AdoRecordsetObject.AsyncExecuteOutcome(null, providerErr, null, Canceled: false));
            op.CompletionRequested = true;
            // evidence/r-ado-async-pumped (P0.3): ExecuteComplete(5) delivers via STA completion callback while
            // retaining the pending provider failure for the next poll, then unwedging Connection.State == 1.
            rsAsync.OnStaAsyncExecuteCompleted(op);
            bool polled = rsAsync.TryPollAsyncExecute(out bool stillExecuting, out Failure? pollFail);
            Assert.False(polled);
            Assert.False(stillExecuting);
            Assert.NotNull(pollFail);
            Assert.Equal(providerErr.ComFailure.Scode, pollFail!.Scode);
            Assert.Equal(1, Int32Value(Ok(Get(cn, "State"))));
            Assert.Contains(observedEvents, e => e.DispId == 5 && e.Status == (int)AdoEventStatus.ErrorsOccurred && e.HasError);
        }
        finally
        {
            UnadviseConnectionEvents(cnPtr, cookie);
            Marshal.Release(cnPtr);
            sink.Dispose();
        }
    }

    // -------------------------------------------------------------------------
    // 2. BUG-REV-080 + BUG-CRB-113 (ADOX): DECIMAL(p, s) readback, standalone draft
    //    ParentCatalog binding on Append, negative DefinedSize across types, LINK Columns refusal
    // -------------------------------------------------------------------------

    [Fact]
    public void BugRev080_BugCrb113_AdoxDecimalReadback_DraftBinding_NegativeSize_And_LinkedTableRefusal()
    {
        string backEnd = TempPath(".accdb");
        DatabaseObject beDb = CreateDaoDatabase(backEnd);
        Ok(Method(beDb, "Execute", "CREATE TABLE RemoteT (ID LONG CONSTRAINT PK_R PRIMARY KEY, V TEXT(20))", DbVersion120));
        Ok(Method(beDb, "Close"));

        string frontEnd = TempPath(".accdb");
        DatabaseObject feDb = CreateDaoDatabase(frontEnd);
        Ok(Method(feDb, "Execute", "CREATE TABLE TBase (ID LONG CONSTRAINT PK_B PRIMARY KEY)", DbVersion120));
        // Create a linked table (MSysObjects Type = 6) pointing to backEnd.
        DispatchObject lnk = Recover<DispatchObject>(Ok(Method(feDb, "CreateTableDef", "LinkedRemote")));
        Ok(Put(lnk, "Connect", ";DATABASE=" + backEnd));
        Ok(Put(lnk, "SourceTableName", "RemoteT"));
        DispatchObject feTds = Recover<DispatchObject>(Ok(Get(feDb, "TableDefs")));
        Ok(Method(feTds, "Append", lnk));
        Ok(Method(feDb, "Close"));

        AdoConnectionObject cn = OpenAceConnection(frontEnd, mode: 3);
        // Create DECIMAL(12, 3) via ADO DDL (r-q21 / r-q74 8cfe58fbd6.a1).
        Ok(Method(cn, "Execute", "CREATE TABLE TDec (ID LONG PRIMARY KEY, Amt DECIMAL(12, 3))", Missing(), 129));

        AdoxCatalogObject cat = CreateAdoxCatalog();
        Ok(PutRef(cat, "ActiveConnection", cn));
        DispatchObject tables = Recover<DispatchObject>(Ok(Get(cat, "Tables")));

        // (a) Existing DECIMAL(12, 3) column exposes Type=131, Precision=12, NumericScale=3.
        DispatchObject tDec = Item(tables, "TDec");
        DispatchObject tDecCols = Recover<DispatchObject>(Ok(Get(tDec, "Columns")));
        DispatchObject amtCol = Item(tDecCols, "Amt");
        Assert.Equal(131, Int32Value(Ok(Get(amtCol, "Type"))));
        Assert.Equal(12, Int32Value(Ok(Get(amtCol, "Precision"))));
        CallResult scaleRes = Ok(Get(amtCol, "NumericScale"));
        NativeVariant scaleVal = scaleRes.HasScalar ? scaleRes.Scalar : *scaleRes.Value!.Pointer;
        Assert.Equal(VarType.UI1, (VarType)scaleVal.Vt);
        Assert.Equal((byte)3, (byte)scaleVal.Int64);
        scaleRes.ReleaseUntaken();

        // (b) Native linked table (MSysObjects Type=6) appears with Type="LINK" and refuses Columns honestly.
        Assert.Contains("LinkedRemote", ReadIndexedNames(tables));
        DispatchObject linkedTbl = Item(tables, "LinkedRemote");
        Assert.Equal("LINK", TextValue(Ok(Get(linkedTbl, "Type"))));
        DispatchObject linkedCols = Recover<DispatchObject>(Ok(Get(linkedTbl, "Columns")));
        Failure linkedColsFail = Fail(Get(linkedCols, "Count"));
        Assert.StartsWith("NotModelled.AdoxLinkedTableColumns", linkedColsFail.Description, StringComparison.Ordinal);

        // (c) Standalone draft Table appended without prior ParentCatalog binds Table and Column children to cat.
        AdoxTableObject draft = CreateAdoxTable();
        Ok(Put(draft, "Name", "TStandalone"));
        DispatchObject draftCols = Recover<DispatchObject>(Ok(Get(draft, "Columns")));
        Ok(Method(draftCols, "Append", "ID", 3));
        Ok(Method(draftCols, "Append", "Label", 202, 40));
        // Touch ID.Properties BEFORE binding -> permanently empty (r-q74 8cfe58fbd6.a1 calls 48-68),
        // leave Label.Properties untouched so Append's BindCatalog populates its 15-entry Properties.
        DispatchObject idCol = Item(draftCols, "ID");
        DispatchObject idPropsBefore = Recover<DispatchObject>(Ok(Get(idCol, "Properties")));
        Assert.Equal(0, Int32Value(Ok(Get(idPropsBefore, "Count"))));
        DispatchObject labelCol = Item(draftCols, "Label");

        Ok(Method(tables, "Append", draft));
        Assert.Same(cat, Recover<DispatchObject>(Ok(Get(draft, "ParentCatalog"))));
        Assert.Same(cat, Recover<DispatchObject>(Ok(Get(labelCol, "ParentCatalog"))));
        DispatchObject labelProps = Recover<DispatchObject>(Ok(Get(labelCol, "Properties")));
        Assert.Equal(15, Int32Value(Ok(Get(labelProps, "Count"))));
        Assert.Equal(0, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(idCol, "Properties"))), "Count"))));

        // (d) Negative DefinedSize is refused consistently across all column types (including adInteger and adVarBinary),
        // and adNumeric Precision > 28 / NumericScale > Precision refuse via NotModelled.AdoxColumn.
        AdoxTableObject badIntSize = CreateAdoxTable();
        Ok(Put(badIntSize, "Name", "BadIntSize"));
        Ok(Method(Recover<DispatchObject>(Ok(Get(badIntSize, "Columns"))), "Append", "N", 3, -1));
        Assert.StartsWith("NotModelled.AdoxColumn", Fail(Method(tables, "Append", badIntSize)).Description, StringComparison.Ordinal);

        AdoxTableObject badBinSize = CreateAdoxTable();
        Ok(Put(badBinSize, "Name", "BadBinSize"));
        Ok(Method(Recover<DispatchObject>(Ok(Get(badBinSize, "Columns"))), "Append", "B", 204, -4));
        Assert.StartsWith("NotModelled.AdoxColumn", Fail(Method(tables, "Append", badBinSize)).Description, StringComparison.Ordinal);

        AdoxTableObject badPrec = CreateAdoxTable();
        Ok(Put(badPrec, "Name", "BadPrec"));
        DispatchObject badPrecCols = Recover<DispatchObject>(Ok(Get(badPrec, "Columns")));
        Ok(Method(badPrecCols, "Append", "D", 131));
        Ok(Put(Item(badPrecCols, "D"), "Precision", 29));
        Assert.StartsWith("NotModelled.AdoxColumn", Fail(Method(tables, "Append", badPrec)).Description, StringComparison.Ordinal);

        AdoxTableObject badScale = CreateAdoxTable();
        Ok(Put(badScale, "Name", "BadScale"));
        DispatchObject badScaleCols = Recover<DispatchObject>(Ok(Get(badScale, "Columns")));
        Ok(Method(badScaleCols, "Append", "D", 131));
        Ok(Put(Item(badScaleCols, "D"), "Precision", 6));
        Ok(Put(Item(badScaleCols, "D"), "NumericScale", 7));
        Assert.StartsWith("NotModelled.AdoxColumn", Fail(Method(tables, "Append", badScale)).Description, StringComparison.Ordinal);

        // (e) Already-bound and cross-catalog Tables.Append refuse honestly rather than splitting Table/Column ParentCatalog.
        Assert.StartsWith("NotModelled.AdoxAlreadyBoundTableAppend", Fail(Method(tables, "Append", draft)).Description, StringComparison.Ordinal);

        AdoxCatalogObject otherCat = CreateAdoxCatalog();
        AdoxTableObject crossTbl = CreateAdoxTable();
        Ok(Put(crossTbl, "Name", "CrossCatTbl"));
        Ok(PutRef(crossTbl, "ParentCatalog", otherCat));
        Ok(Method(Recover<DispatchObject>(Ok(Get(crossTbl, "Columns"))), "Append", "ID", 3));
        Assert.StartsWith("NotModelled.AdoxCrossCatalogAppend", Fail(Method(tables, "Append", crossTbl)).Description, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 3. BUG-CRB-113 (Stream): BOM-only and empty-ASCII CopyTo honest refusals
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb113_StreamCopyTo_BomOnlyAndEmptyAsciiRefuseWithoutPositionMutation()
    {
        // (a) UTF-8 BOM-only 0-char stream -> empty UTF-8 destination refuses honestly without mutating Position or dest.
        AdoStreamObject utf8BomOnly = CreateAdoStream();
        Ok(Put(utf8BomOnly, "Type", 1));
        Ok(Method(utf8BomOnly, "Open"));
        Ok(Method(utf8BomOnly, "Write", new byte[] { 0xEF, 0xBB, 0xBF }));
        Ok(Put(utf8BomOnly, "Position", 0));
        Ok(Put(utf8BomOnly, "Type", 2));
        Ok(Put(utf8BomOnly, "Charset", "utf-8"));

        AdoStreamObject utf8Dest = CreateAdoStream();
        Ok(Put(utf8Dest, "Type", 2));
        Ok(Put(utf8Dest, "Charset", "utf-8"));
        Ok(Method(utf8Dest, "Open"));

        Failure utf8AllFail = Fail(Method(utf8BomOnly, "CopyTo", utf8Dest, -1));
        Assert.StartsWith("NotModelled.AdoStreamCopyToBomOnly", utf8AllFail.Description, StringComparison.Ordinal);
        Assert.Equal(0, Int32Value(Ok(Get(utf8BomOnly, "Position"))));
        Assert.Equal(0, Int32Value(Ok(Get(utf8Dest, "Size"))));

        Failure utf8OneFail = Fail(Method(utf8BomOnly, "CopyTo", utf8Dest, 1));
        Assert.StartsWith("NotModelled.AdoStreamCopyToBomOnly", utf8OneFail.Description, StringComparison.Ordinal);
        Assert.Equal(0, Int32Value(Ok(Get(utf8BomOnly, "Position"))));
        Assert.Equal(0, Int32Value(Ok(Get(utf8Dest, "Size"))));

        Ok(Method(utf8Dest, "Close"));
        Ok(Method(utf8BomOnly, "Close"));

        // (b) Unicode BOM-only 0-char stream -> empty Unicode destination refuses honestly without mutating Position or dest.
        AdoStreamObject uniBomOnly = CreateAdoStream();
        Ok(Put(uniBomOnly, "Type", 1));
        Ok(Method(uniBomOnly, "Open"));
        Ok(Method(uniBomOnly, "Write", new byte[] { 0xFF, 0xFE }));
        Ok(Put(uniBomOnly, "Position", 0));
        Ok(Put(uniBomOnly, "Type", 2));
        Ok(Put(uniBomOnly, "Charset", "Unicode"));

        AdoStreamObject uniDest = CreateAdoStream();
        Ok(Put(uniDest, "Type", 2));
        Ok(Put(uniDest, "Charset", "Unicode"));
        Ok(Method(uniDest, "Open"));

        Failure uniFail = Fail(Method(uniBomOnly, "CopyTo", uniDest, -1));
        Assert.StartsWith("NotModelled.AdoStreamCopyToBomOnly", uniFail.Description, StringComparison.Ordinal);
        Assert.Equal(0, Int32Value(Ok(Get(uniBomOnly, "Position"))));
        Assert.Equal(0, Int32Value(Ok(Get(uniDest, "Size"))));

        Ok(Method(uniDest, "Close"));
        Ok(Method(uniBomOnly, "Close"));

        // (c) Empty 0-byte ASCII stream -> empty Unicode destination refuses instead of fabricating a 2B BOM;
        // non-empty 3-byte ASCII -> Unicode still produces Size=8 (r-q-ado-misc/stream-text-ops #45-47).
        AdoStreamObject asciiEmpty = CreateAdoStream();
        Ok(Put(asciiEmpty, "Type", 2));
        Ok(Put(asciiEmpty, "Charset", "ascii"));
        Ok(Method(asciiEmpty, "Open"));

        AdoStreamObject uniDest2 = CreateAdoStream();
        Ok(Put(uniDest2, "Type", 2));
        Ok(Put(uniDest2, "Charset", "Unicode"));
        Ok(Method(uniDest2, "Open"));

        Failure asciiEmptyFail = Fail(Method(asciiEmpty, "CopyTo", uniDest2, -1));
        Assert.StartsWith("NotModelled.AdoStreamCopyToEmptyText", asciiEmptyFail.Description, StringComparison.Ordinal);
        Assert.Equal(0, Int32Value(Ok(Get(uniDest2, "Size"))));

        Ok(Method(asciiEmpty, "WriteText", "abc", 0));
        Ok(Put(asciiEmpty, "Position", 0));
        Ok(Method(asciiEmpty, "CopyTo", uniDest2, -1));
        Assert.Equal(8, Int32Value(Ok(Get(uniDest2, "Size"))));

        Ok(Method(uniDest2, "Close"));
        Ok(Method(asciiEmpty, "Close"));
    }

    // -------------------------------------------------------------------------
    // 4. BUG-CRB-113 (ADO Recordset): Server adOpenKeyset Find/Filter pending-edit guard
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb113_AdoServerKeysetFindAndFilter_RefuseWhileEditPendingWithoutSeekingUnderBuffer()
    {
        string dbPath = TempPath(".accdb");
        DatabaseObject seed = CreateDaoDatabase(dbPath);
        Ok(Method(seed, "Execute", "CREATE TABLE TS (ID LONG PRIMARY KEY, K TEXT(10), V LONG)", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO TS VALUES (1, 'a', 10)", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO TS VALUES (2, 'b', 20)", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO TS VALUES (3, 'c', 30)", DbVersion120));
        Ok(Method(seed, "Close"));

        AdoConnectionObject cn = OpenAceConnection(dbPath, mode: 3);
        AdoRecordsetObject rs = CreateAdoRecordset();
        Ok(Put(rs, "CursorLocation", 2)); // adUseServer
        Ok(Method(rs, "Open", "SELECT ID, K, V FROM TS ORDER BY ID", cn, 1, 3, 1)); // adOpenKeyset, adLockOptimistic, adCmdText

        DispatchObject fields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject idFld = Item(fields, "ID");
        DispatchObject kFld = Item(fields, "K");
        DispatchObject vFld = Item(fields, "V");

        // Enter EditMode = 1 without posting Update.
        Ok(Put(kFld, "Value", "edited"));
        Assert.Equal(1, Int32Value(Ok(Get(rs, "EditMode"))));

        // Find and Filter (string, 0, "") must refuse honestly rather than seeking KeysetRowSource under open edit buffer.
        Assert.StartsWith("NotModelled.AdoServerKeysetFindWhileEditing", Fail(Method(rs, "Find", "V = 20")).Description, StringComparison.Ordinal);
        Assert.StartsWith("NotModelled.AdoServerKeysetFilterWhileEditing", Fail(Put(rs, "Filter", "V >= 20")).Description, StringComparison.Ordinal);
        Assert.StartsWith("NotModelled.AdoServerKeysetFilterWhileEditing", Fail(Put(rs, "Filter", 0)).Description, StringComparison.Ordinal);
        Assert.StartsWith("NotModelled.AdoServerKeysetFilterWhileEditing", Fail(Put(rs, "Filter", "")).Description, StringComparison.Ordinal);

        // Current row and pending edit buffer remain intact.
        Assert.Equal(1, Int32Value(Ok(Get(rs, "EditMode"))));
        Assert.Equal(1, Int32Value(Ok(Get(idFld, "Value"))));
        Assert.Equal("edited", TextValue(Ok(Get(kFld, "Value"))));

        // After Update, Find and Filter work normally (r-q74-lab-ready-gate 09ce34c140.a1 calls 167-179).
        Ok(Method(rs, "Update"));
        Assert.Equal(0, Int32Value(Ok(Get(rs, "EditMode"))));
        Ok(Method(rs, "Find", "V = 20"));
        Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
        Assert.Equal(2, Int32Value(Ok(Get(idFld, "Value"))));
        Ok(Put(rs, "Filter", "V >= 20"));
        Assert.Equal(2, Int32Value(Ok(Get(rs, "RecordCount"))));
        Ok(Method(rs, "Close"));
    }

    // -------------------------------------------------------------------------
    // 5. BUG-CRB-113 (DAO SelectRecordset): All-deleted FindFirst/FindLast BOF+EOF,
    //    appended-row FindPrevious NoMatch cursor re-park, mid-scan RowTest.Failed restore
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb113_DaoSelectRecordsetFind_AllDeletedBofEof_AddedRowFindPrevious_And_MidScanErrorRestore()
    {
        string dbPath = TempPath(".accdb");
        DatabaseObject seed = CreateDaoDatabase(dbPath);
        Ok(Method(seed, "Execute", "CREATE TABLE T (ID LONG PRIMARY KEY, N LONG)", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO T VALUES (1, 10)", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO T VALUES (2, 0)", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO T VALUES (3, 30)", DbVersion120));
        Ok(Method(seed, "Close"));
        DatabaseObject db = OpenDaoPath(dbPath);

        // (a) Mid-scan RowTest.Failed restores Cursor to savedOrdinal so Field.Value stays aligned with Bookmark.
        DispatchObject rsErr = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, N FROM T ORDER BY ID", DbOpenDynaset)));
        DispatchObject errFields = Recover<DispatchObject>(Ok(Get(rsErr, "Fields")));
        DispatchObject errId = Item(errFields, "ID");
        Ok(Method(rsErr, "MoveFirst"));
        Assert.Equal(1, Int32Value(Ok(Get(errId, "Value"))));

        // Criteria fails with division-by-zero (DAO 11) on row 2 (N = 0) during FindFirst and FindNext.
        Failure findFirstDiv0 = Fail(Method(rsErr, "FindFirst", "100 / N = 999"));
        Assert.NotEqual(0, findFirstDiv0.Scode);
        Assert.Equal(1, Int32Value(Ok(Get(errId, "Value"))));

        Failure findNextDiv0 = Fail(Method(rsErr, "FindNext", "100 / N = 999"));
        Assert.NotEqual(0, findNextDiv0.Scode);
        Assert.Equal(1, Int32Value(Ok(Get(errId, "Value"))));

        // Move to row 3 and trigger FindPrevious mid-scan failure on row 2 -> restores to row 3.
        Ok(Method(rsErr, "MoveLast"));
        Assert.Equal(3, Int32Value(Ok(Get(errId, "Value"))));
        Failure findPrevDiv0 = Fail(Method(rsErr, "FindPrevious", "100 / N = 999"));
        Assert.NotEqual(0, findPrevDiv0.Scode);
        Assert.Equal(3, Int32Value(Ok(Get(errId, "Value"))));
        Ok(Method(rsErr, "Close"));

        // (b) Appended row + FindPrevious NoMatch re-parks Cursor at Eof so subsequent MovePrevious transitions cleanly to base rows.
        DispatchObject rsAdd = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, N FROM T ORDER BY ID", DbOpenDynaset)));
        DispatchObject addFields = Recover<DispatchObject>(Ok(Get(rsAdd, "Fields")));
        DispatchObject addId = Item(addFields, "ID");
        DispatchObject addN = Item(addFields, "N");

        Ok(Method(rsAdd, "AddNew"));
        Ok(Put(addId, "Value", 10));
        Ok(Put(addN, "Value", 100));
        Ok(Method(rsAdd, "Update"));
        Ok(Method(rsAdd, "MoveLast")); // Now sitting on appended row ID=10
        Assert.Equal(10, Int32Value(Ok(Get(addId, "Value"))));

        Ok(Method(rsAdd, "FindPrevious", "ID = 999"));
        Assert.True(BoolValue(Ok(Get(rsAdd, "NoMatch"))));
        Assert.False(BoolValue(Ok(Get(rsAdd, "BOF"))));
        Assert.False(BoolValue(Ok(Get(rsAdd, "EOF"))));
        Assert.Equal(10, Int32Value(Ok(Get(addId, "Value"))));

        // Subsequent MovePrevious must land cleanly on the last base row (ID=3), and MoveNext returns to appended row (ID=10).
        Ok(Method(rsAdd, "MovePrevious"));
        Assert.Equal(3, Int32Value(Ok(Get(addId, "Value"))));
        Ok(Method(rsAdd, "MoveNext"));
        Assert.Equal(10, Int32Value(Ok(Get(addId, "Value"))));

        // (b2) FindNext on a deleted added row must advance to the next added row (not restart base scan at ordinal 0).
        Ok(Method(rsAdd, "AddNew"));
        Ok(Put(addId, "Value", 11));
        Ok(Put(addN, "Value", 10)); // Matches N = 10 (same as base row ID = 1)
        Ok(Method(rsAdd, "Update"));
        // Currently still sitting on added row 0 (ID = 10); delete it and call FindNext("N = 10") -> must land on ID = 11, not ID = 1!
        Ok(Method(rsAdd, "Delete"));
        Ok(Method(rsAdd, "FindNext", "N = 10"));
        Assert.False(BoolValue(Ok(Get(rsAdd, "NoMatch"))));
        Assert.Equal(11, Int32Value(Ok(Get(addId, "Value"))));
        // Delete added row 1 (ID = 11) and call FindNext("N = 10") -> must return NoMatch=True (not jump back to base row ID = 1).
        Ok(Method(rsAdd, "Delete"));
        Ok(Method(rsAdd, "FindNext", "N = 10"));
        Assert.True(BoolValue(Ok(Get(rsAdd, "NoMatch"))));
        Assert.False(BoolValue(Ok(Get(rsAdd, "BOF"))));
        Assert.False(BoolValue(Ok(Get(rsAdd, "EOF"))));
        Ok(Method(rsAdd, "Close"));
        Ok(Method(db, "Close"));

        // (c) Delete every base row in a dynaset, then invoke FindFirst/FindLast ->
        // NoMatch=True AND BOF=True AND EOF=True (not stuck on _deletedCurrent with BOF=False/EOF=False).
        DatabaseObject dbAllDel = OpenDaoPath(dbPath);
        DispatchObject rsAllDel = Recover<DispatchObject>(Ok(Method(dbAllDel, "OpenRecordset", "SELECT ID, N FROM T ORDER BY ID", DbOpenDynaset)));
        Ok(Method(rsAllDel, "MoveFirst"));
        int deletedCount = 0;
        while (!BoolValue(Ok(Get(rsAllDel, "EOF"))))
        {
            deletedCount++;
            Assert.True(deletedCount <= 10, $"Unexpectedly deleting more than 10 rows (at {deletedCount})");
            Ok(Method(rsAllDel, "Delete"));
            Ok(Method(rsAllDel, "MoveNext"));
        }
        Assert.Equal(3, deletedCount);
        Ok(Method(rsAllDel, "FindFirst", "ID = 999"));
        Assert.True(BoolValue(Ok(Get(rsAllDel, "NoMatch"))));
        Assert.True(BoolValue(Ok(Get(rsAllDel, "BOF"))));
        Assert.True(BoolValue(Ok(Get(rsAllDel, "EOF"))));

        Ok(Method(rsAllDel, "FindLast", "ID = 999"));
        Assert.True(BoolValue(Ok(Get(rsAllDel, "NoMatch"))));
        Assert.True(BoolValue(Ok(Get(rsAllDel, "BOF"))));
        Assert.True(BoolValue(Ok(Get(rsAllDel, "EOF"))));
        Ok(Method(rsAllDel, "Close"));

        // Stand directly on a single deleted row (without MoveNext after Delete) and call FindFirst/FindLast.
        Ok(Method(dbAllDel, "Close"));
        DatabaseObject seed2 = OpenDaoPath(dbPath);
        Ok(Method(seed2, "Execute", "INSERT INTO T VALUES (50, 500)", DbVersion120));
        Ok(Method(seed2, "Close"));
        DatabaseObject db2 = OpenDaoPath(dbPath);
        DispatchObject rsOneDel = Recover<DispatchObject>(Ok(Method(db2, "OpenRecordset", "SELECT ID, N FROM T ORDER BY ID", DbOpenDynaset)));
        Ok(Method(rsOneDel, "MoveFirst"));
        Ok(Method(rsOneDel, "Delete")); // _deletedCurrent == true, BOF == false, EOF == false
        Ok(Method(rsOneDel, "FindFirst", "ID = 999"));
        Assert.True(BoolValue(Ok(Get(rsOneDel, "NoMatch"))));
        Assert.True(BoolValue(Ok(Get(rsOneDel, "BOF"))));
        Assert.True(BoolValue(Ok(Get(rsOneDel, "EOF"))));
        Ok(Method(rsOneDel, "Close"));
        Ok(Method(db2, "Close"));

        // Repeat for FindLast starting directly from _deletedCurrent.
        DatabaseObject seed3 = OpenDaoPath(dbPath);
        Ok(Method(seed3, "Execute", "INSERT INTO T VALUES (60, 600)", DbVersion120));
        Ok(Method(seed3, "Close"));
        DatabaseObject db3 = OpenDaoPath(dbPath);
        DispatchObject rsOneDelLast = Recover<DispatchObject>(Ok(Method(db3, "OpenRecordset", "SELECT ID, N FROM T ORDER BY ID", DbOpenDynaset)));
        Ok(Method(rsOneDelLast, "MoveFirst"));
        Ok(Method(rsOneDelLast, "Delete"));
        Ok(Method(rsOneDelLast, "FindLast", "ID = 999"));
        Assert.True(BoolValue(Ok(Get(rsOneDelLast, "NoMatch"))));
        Assert.True(BoolValue(Ok(Get(rsOneDelLast, "BOF"))));
        Assert.True(BoolValue(Ok(Get(rsOneDelLast, "EOF"))));
        Ok(Method(rsOneDelLast, "Close"));
        Ok(Method(db3, "Close"));
    }

    // -------------------------------------------------------------------------
    // Minimal ConnectionEventsVt / dispinterface sink for ExecuteComplete verification
    // -------------------------------------------------------------------------

    private static readonly Guid IidIConnectionPointContainer = new("B196B284-BAB4-101A-B69C-00AA00341D07");
    private static readonly Guid IidConnectionEvents = new("00001400-0000-0010-8000-00AA006D2EA4");

    private static uint AdviseConnectionEvents(nint cnPtr, ConnectionEventCaptureSink sink)
    {
        nint cpc = 0;
        Guid iidCpc = IidIConnectionPointContainer;
        int hrQi = ((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)cnPtr)[0])(cnPtr, &iidCpc, &cpc);
        Assert.Equal(HResults.S_OK, hrQi);
        try
        {
            nint cp = 0;
            Guid iidEv = IidConnectionEvents;
            int hrFind = ((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)cpc)[4])(cpc, &iidEv, &cp);
            Assert.Equal(HResults.S_OK, hrFind);
            try
            {
                uint cookie = 0;
                int hrAdv = ((delegate* unmanaged<nint, nint, uint*, int>)(*(nint**)cp)[5])(cp, sink.Pointer, &cookie);
                Assert.Equal(HResults.S_OK, hrAdv);
                return cookie;
            }
            finally
            {
                Marshal.Release(cp);
            }
        }
        finally
        {
            Marshal.Release(cpc);
        }
    }

    private static void UnadviseConnectionEvents(nint cnPtr, uint cookie)
    {
        nint cpc = 0;
        Guid iidCpc = IidIConnectionPointContainer;
        if (((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)cnPtr)[0])(cnPtr, &iidCpc, &cpc) != HResults.S_OK)
        {
            return;
        }
        try
        {
            nint cp = 0;
            Guid iidEv = IidConnectionEvents;
            if (((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)cpc)[4])(cpc, &iidEv, &cp) != HResults.S_OK)
            {
                return;
            }
            try
            {
                _ = ((delegate* unmanaged<nint, uint, int>)(*(nint**)cp)[6])(cp, cookie);
            }
            finally
            {
                Marshal.Release(cp);
            }
        }
        finally
        {
            Marshal.Release(cpc);
        }
    }

    private sealed class ConnectionEventCaptureSink : IDisposable
    {
        private static readonly nint* s_vtable = BuildVtable();
        private readonly GCHandle _handle;
        private readonly nint* _comObject;
        private readonly List<(int DispId, int Status, bool HasError)> _events;

        public ConnectionEventCaptureSink(List<(int DispId, int Status, bool HasError)> events)
        {
            _events = events;
            _handle = GCHandle.Alloc(this);
            _comObject = (nint*)NativeMemory.Alloc((nuint)(2 * sizeof(nint)));
            _comObject[0] = (nint)s_vtable;
            _comObject[1] = GCHandle.ToIntPtr(_handle);
        }

        public nint Pointer => (nint)_comObject;

        public void Dispose()
        {
            NativeMemory.Free(_comObject);
            if (_handle.IsAllocated)
            {
                _handle.Free();
            }
        }

        private static nint* BuildVtable()
        {
            var vt = (nint*)NativeMemory.Alloc((nuint)(7 * sizeof(nint)));
            vt[0] = (nint)(delegate* unmanaged<nint, Guid*, nint*, int>)&QueryInterface;
            vt[1] = (nint)(delegate* unmanaged<nint, uint>)&AddRef;
            vt[2] = (nint)(delegate* unmanaged<nint, uint>)&Release;
            vt[3] = (nint)(delegate* unmanaged<nint, uint*, int>)&GetTypeInfoCount;
            vt[4] = (nint)(delegate* unmanaged<nint, uint, uint, nint*, int>)&GetTypeInfo;
            vt[5] = (nint)(delegate* unmanaged<nint, Guid*, nint*, uint, uint, int*, int>)&GetIDsOfNames;
            vt[6] = (nint)(delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, nint, nint, uint*, int>)&Invoke;
            return vt;
        }

        [UnmanagedCallersOnly]
        private static int QueryInterface(nint self, Guid* riid, nint* ppv)
        {
            if (ppv is null)
            {
                return HResults.E_POINTER;
            }
            *ppv = self;
            return HResults.S_OK;
        }

        [UnmanagedCallersOnly]
        private static uint AddRef(nint self) => 1;

        [UnmanagedCallersOnly]
        private static uint Release(nint self) => 1;

        [UnmanagedCallersOnly]
        private static int GetTypeInfoCount(nint self, uint* count)
        {
            if (count is not null)
            {
                *count = 0;
            }
            return HResults.S_OK;
        }

        [UnmanagedCallersOnly]
        private static int GetTypeInfo(nint self, uint index, uint lcid, nint* info) => HResults.E_NOTIMPL;

        [UnmanagedCallersOnly]
        private static int GetIDsOfNames(nint self, Guid* riid, nint* names, uint count, uint lcid, int* ids) => HResults.E_NOTIMPL;

        [UnmanagedCallersOnly]
        private static int Invoke(nint self, int dispId, Guid* riid, uint lcid, ushort flags, DispParams* dp, nint result, nint excepInfo, uint* argErr)
        {
            var sink = (ConnectionEventCaptureSink)GCHandle.FromIntPtr(((nint*)self)[1]).Target!;
            if (dispId == 5 && dp is not null && dp->ArgCount >= 6)
            {
                // ExecuteComplete(RecordsAffected, pError, adStatus, pCommand, pRecordset, pConnection) in reverse DISPPARAMS order.
                NativeVariant* args = (NativeVariant*)dp->Args;
                NativeVariant pError = args[4];
                NativeVariant adStatus = args[3];
                bool hasError = ((VarType)pError.Vt is VarType.Dispatch or VarType.Unknown) && pError.Pointer != 0;
                int status = (VarType)adStatus.Vt == (VarType.ByRef | VarType.I4)
                    ? *(int*)adStatus.Pointer
                    : (int)adStatus.Int64;
                sink._events.Add((dispId, status, hasError));
            }
            return HResults.S_OK;
        }
    }
}
