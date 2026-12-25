using System.Diagnostics;
using System.Runtime.InteropServices;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Foundation;
using CalcDb.Com.Ado;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 135 Track 1 managed COM parity tests inheriting <see cref="ComManagedTestBase"/>:
/// <list type="bullet">
/// <item>CP38 ADO events regression (<c>R-ADO-1</c>,
/// <c>evidence/r-q65-ready-gate/lithuanian-collation-like-order-and-czech-compact-accdb</c> <c>61637487c6.a1</c> calls 110-133,
/// <c>evidence/r-q79-ready-gate/ado-open-event-order-accdb</c> <c>9b4998bcdf.a1</c> calls 14-17,
/// <c>evidence/r-q2-ado-misc/ado-events-recordset-moves</c> <c>20f6a17c9a.a1</c> calls 30-31):
/// client cursors do not realize deferred initial position on <c>Close</c> (emitting only <c>RecordsetChangeComplete(9,1)</c>),
/// while preserving Wave 132 synchronous <c>adUseClient</c> deferred <c>EOF</c>/<c>BOF</c> realization and server cursor <c>Close</c> realization.</item>
/// <item><c>BUG-SMP-049</c> (<c>R-FMT-2</c>, <c>R-DAO-1</c>,
/// <c>evidence/r-q53-conv-abspos-subq-loc/conv-dao-scalars-accdb</c> <c>542d439fda.a1</c>,
/// <c>evidence/r-wire/put-tags-text</c> <c>662c462ba7.a1</c>):
/// SQL <c>SELECT</c> DAO dynaset <c>Field.Value</c> puts pass <c>allowDaoConversions: true</c> across <c>AddNew</c> and <c>Edit</c>,
/// admitting <c>VT_EMPTY</c> (<c>False</c> on <c>YesNo</c>, <c>Null</c> on <c>Short</c>/<c>Long</c>/<c>Currency</c>/<c>DateTime</c>/<c>Text</c>),
/// <c>VT_I4</c> -&gt; <c>Text</c>, and <c>VT_BOOL</c> -&gt; <c>Text</c>, while preserving <c>3421</c>, <c>3163</c>, and <c>0x80020004</c> boundaries.</item>
/// <item><c>BUG-HRV-092</c> (<c>R-COMPLEX-1</c>,
/// <c>evidence/r-cplx-rebuild/read-cx-mv-text</c> <c>833023e918.a1</c>,
/// <c>evidence/r-cplx-rebuild/read-cx-attach</c> <c>5350cdaed9.a1</c>,
/// <c>evidence/r-cplx-rebuild/read-cx-types</c> <c>2adde0682f.a1</c>,
/// <c>evidence/r-q63-ready-gate/complex-fields-and-column-history-accdb</c> <c>r-q63-ready-gate.complex-fields-and-column-history-accdb.a1</c>):
/// <c>SelectRecordset</c> <c>Field.Size</c> returns <c>4</c> for complex / MVF / Attachment base columns (<c>101</c> through <c>109</c>)
/// across dynaset/snapshot/forward-only cursors while keeping genuinely unrecorded computed columns refused with <c>NotModelled.FieldSize*</c>.</item>
/// </list>
/// </summary>
[Collection(AdoAsyncHooksSuite.Name)]
public sealed unsafe class Wave135ComAdoEventsSmp049Hrv092Tests : ComManagedTestBase
{
    private static readonly Guid DiidConnectionEvents = new("00001400-0000-0010-8000-00AA006D2EA4");
    private static readonly Guid DiidRecordsetEvents = new("00001266-0000-0010-8000-00AA006D2EA4");

    private static (nint Cp, uint Cookie) Advise(DispatchObject source, Guid eventIid, RecordingEventSink sink)
    {
        Assert.Equal(HResults.S_OK, NativeRoute.QueryInterface(source.Identity, ComIids.IConnectionPointContainer, out nint cpc));
        try
        {
            Guid iid = eventIid;
            nint cp = 0;
            Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, Guid*, nint*, int>)NativeRoute.Vtable(cpc)[4])(cpc, &iid, &cp));
            uint cookie = 0;
            Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, nint, uint*, int>)NativeRoute.Vtable(cp)[5])(cp, sink.Pointer, &cookie));
            Assert.True(cookie > 0);
            return (cp, cookie);
        }
        finally
        {
            Marshal.Release(cpc);
        }
    }

    private static void Unadvise(nint cp, uint cookie)
    {
        Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, uint, int>)NativeRoute.Vtable(cp)[6])(cp, cookie));
        Marshal.Release(cp);
    }

    // -------------------------------------------------------------------------
    // 1. CP38 ADO events regression: async & sync adUseClient Close + server Requery->Close
    // -------------------------------------------------------------------------

    [Fact]
    public void AdoClientClose_AsyncFetchNonBlockingAndSync_EmitsOnlyRecordsetChangeComplete_WhilePreservingSyncDeferAndServerClose()
    {
        string path = TempPath("w135_ado_client_close_events.accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE K (ID LONG CONSTRAINT PK_K PRIMARY KEY, Name TEXT(20))", DbVersion120));
        for (int i = 1; i <= 10; i++)
        {
            Ok(Method(db, "Execute", $"INSERT INTO K VALUES ({i}, 'k{i}')", DbVersion120));
        }
        Ok(Method(db, "Close"));

        const string crossJoinSql = "SELECT a.ID AS x FROM K AS a, K AS b, K AS c, K AS d ORDER BY a.ID, b.ID, c.ID, d.ID";

        var timeline = new List<(string Sink, int DispId, IReadOnlyList<RecordedArg> Args)>();
        AdoConnectionObject cn = CreateAdoConnection();
        using var cev = new RecordingEventSink(DiidConnectionEvents, (dispId, args) => timeline.Add(("cev", dispId, args)));
        (nint cnCp, uint cnCookie) = Advise(cn, DiidConnectionEvents, cev);
        try
        {
            Ok(Put(cn, "Provider", AceProvider));
            DispatchObject props = Recover<DispatchObject>(Ok(Get(cn, "Properties")));
            DispatchObject ds = Recover<DispatchObject>(Ok(Get(props, "Item", "Data Source")));
            Ok(Put(ds, "Value", path));
            Ok(Method(cn, "Open"));

            // (a) Async adUseClient adAsyncFetchNonBlocking (61637487c6.a1 calls 123-133):
            // Open(3, 1, 65) emits [15(10,3), 16(10,1)]; after background fetch completes, Close() emits ONLY [14(9,1)].
            AdoRecordsetObject rf2 = CreateAdoRecordset();
            using var ev2 = new RecordingEventSink(DiidRecordsetEvents);
            (nint cp2, uint c2) = Advise(rf2, DiidRecordsetEvents, ev2);
            try
            {
                Ok(Put(rf2, "CursorLocation", 3));
                using (AdoAsyncTestHooks.PauseScope fetchGate = AdoAsyncTestHooks.PauseAsyncCompletion())
                {
                    Ok(Method(rf2, "Open", crossJoinSql, cn, 3, 1, 65));
                    Assert.Equal([15, 16], ev2.Calls.Select(c => c.DispId).ToArray());
                    Assert.Equal(10, ev2.Calls[0].Args[0].Value);
                    Assert.Equal(3, ev2.Calls[0].Args[1].Value); // adStatusCantDeny
                    Assert.Equal(10, ev2.Calls[1].Args[0].Value);
                    Assert.Equal(1, ev2.Calls[1].Args[2].Value); // adStatusOK

                    Assert.Equal(9, Int32Value(Ok(Get(rf2, "State")))); // adStateOpen | adStateFetching
                    int partial = Int32Value(Ok(Get(rf2, "RecordCount")));
                    Assert.InRange(partial, 1, 9999);
                    fetchGate.Release();
                }

                var sw = Stopwatch.StartNew();
                while (Int32Value(Ok(Get(rf2, "State"))) != 1 && sw.ElapsedMilliseconds < 15_000)
                {
                    Thread.Sleep(20);
                }
                Assert.Equal(1, Int32Value(Ok(Get(rf2, "State"))));
                Assert.Equal(10000, Int32Value(Ok(Get(rf2, "RecordCount"))));

                ev2.Calls.Clear();
                Ok(Method(rf2, "Close"));
                Assert.Equal([14], ev2.Calls.Select(c => c.DispId).ToArray());
                Assert.Equal(9, ev2.Calls[0].Args[0].Value); // adRsnClose
                Assert.Equal(1, ev2.Calls[0].Args[2].Value); // adStatusOK
            }
            finally
            {
                Unadvise(cp2, c2);
            }

            // (b) Async adUseClient adAsyncFetch (61637487c6.a1 calls 110-122):
            // Open(3, 1, 33) -> [15, 16]; MoveLast -> [15(15), 16(15)]; Close -> [14(9)].
            AdoRecordsetObject rf1 = CreateAdoRecordset();
            using var ev1 = new RecordingEventSink(DiidRecordsetEvents);
            (nint cp1, uint c1) = Advise(rf1, DiidRecordsetEvents, ev1);
            try
            {
                Ok(Put(rf1, "CursorLocation", 3));
                Ok(Method(rf1, "Open", crossJoinSql, cn, 3, 1, 33));
                Assert.Equal([15, 16], ev1.Calls.Select(c => c.DispId).ToArray());
                Assert.Equal(1, Int32Value(Ok(Get(rf1, "State"))));
                Assert.Equal(10000, Int32Value(Ok(Get(rf1, "RecordCount"))));

                ev1.Calls.Clear();
                Ok(Method(rf1, "MoveLast"));
                Assert.Equal([15, 16], ev1.Calls.Select(c => c.DispId).ToArray());
                Assert.Equal(15, ev1.Calls[0].Args[0].Value); // adRsnMoveLast

                ev1.Calls.Clear();
                Ok(Method(rf1, "Close"));
                Assert.Equal([14], ev1.Calls.Select(c => c.DispId).ToArray());
                Assert.Equal(9, ev1.Calls[0].Args[0].Value);
            }
            finally
            {
                Unadvise(cp1, c1);
            }

            // (c) Sync adUseClient Open -> RecordCount -> EOF -> Close (9b4998bcdf.a1 calls 14-17):
            // Preserves Wave 132 WillMove/MoveComplete before ExecuteComplete AND deferred initial realization on EOF.
            timeline.Clear();
            AdoRecordsetObject rsSync = CreateAdoRecordset();
            using var revSync = new RecordingEventSink(DiidRecordsetEvents, (dispId, args) => timeline.Add(("revSync", dispId, args)));
            (nint cpSync, uint cSync) = Advise(rsSync, DiidRecordsetEvents, revSync);
            try
            {
                Ok(Put(rsSync, "CursorLocation", 3));
                Ok(Method(rsSync, "Open", "SELECT ID, Name FROM K ORDER BY ID", cn, 3, 3, 1));
                Assert.Equal(
                    [("cev", 4), ("revSync", 15), ("revSync", 16), ("cev", 5)],
                    timeline.Select(e => (e.Sink, e.DispId)).ToArray());

                timeline.Clear();
                Assert.Equal(10, Int32Value(Ok(Get(rsSync, "RecordCount"))));
                Assert.Empty(timeline);

                Assert.False(BoolValue(Ok(Get(rsSync, "EOF"))));
                Assert.Equal(
                    [("revSync", 15), ("revSync", 16)],
                    timeline.Select(e => (e.Sink, e.DispId)).ToArray());
                Assert.Equal(1, timeline[0].Args[1].Value); // adStatusOK

                timeline.Clear();
                Ok(Method(rsSync, "Close"));
                Assert.Equal([("revSync", 14)], timeline.Select(e => (e.Sink, e.DispId)).ToArray());
                Assert.Equal(9, timeline[0].Args[0].Value);
            }
            finally
            {
                Unadvise(cpSync, cSync);
            }

            // (d) Sync adUseClient empty cursor Open -> RecordCount -> BOF -> Close (9b4998bcdf.a1 calls 41-45):
            // Preserves Wave 132 EndOfRecordset(17) before WillMove(15)/MoveComplete(16) on first BOF, then Close -> [14(9)].
            timeline.Clear();
            AdoRecordsetObject rsSyncEmpty = CreateAdoRecordset();
            using var revEmpty = new RecordingEventSink(DiidRecordsetEvents, (dispId, args) => timeline.Add(("revEmpty", dispId, args)));
            (nint cpEmpty, uint cEmpty) = Advise(rsSyncEmpty, DiidRecordsetEvents, revEmpty);
            try
            {
                Ok(Put(rsSyncEmpty, "CursorLocation", 3));
                Ok(Method(rsSyncEmpty, "Open", "SELECT ID, Name FROM K WHERE ID < 0", cn, 3, 3, 1));
                Assert.Equal(
                    [("cev", 4), ("revEmpty", 15), ("revEmpty", 16), ("cev", 5)],
                    timeline.Select(e => (e.Sink, e.DispId)).ToArray());

                timeline.Clear();
                Assert.Equal(0, Int32Value(Ok(Get(rsSyncEmpty, "RecordCount"))));
                Assert.Empty(timeline);

                Assert.True(BoolValue(Ok(Get(rsSyncEmpty, "BOF"))));
                Assert.Equal(
                    [("revEmpty", 17), ("revEmpty", 15), ("revEmpty", 16)],
                    timeline.Select(e => (e.Sink, e.DispId)).ToArray());

                timeline.Clear();
                Ok(Method(rsSyncEmpty, "Close"));
                Assert.Equal([("revEmpty", 14)], timeline.Select(e => (e.Sink, e.DispId)).ToArray());
                Assert.Equal(9, timeline[0].Args[0].Value);
            }
            finally
            {
                Unadvise(cpEmpty, cEmpty);
            }

            // (e) Server keyset Requery -> Close still realizes initial position before Close (20f6a17c9a.a1 calls 30-31).
            AdoRecordsetObject rsSrv = CreateAdoRecordset();
            using var revSrv = new RecordingEventSink(DiidRecordsetEvents);
            (nint cpSrv, uint cSrv) = Advise(rsSrv, DiidRecordsetEvents, revSrv);
            try
            {
                Ok(Put(rsSrv, "CursorLocation", 2));
                Ok(Method(rsSrv, "Open", "SELECT ID, Name FROM K ORDER BY ID", cn, 1, 3, 1));
                Ok(Method(rsSrv, "MoveFirst"));
                Ok(Method(rsSrv, "Requery"));

                revSrv.Calls.Clear();
                Ok(Method(rsSrv, "Close"));
                Assert.Equal([15, 16, 14], revSrv.Calls.Select(c => c.DispId).ToArray());
                Assert.Equal(10, revSrv.Calls[0].Args[0].Value);
                Assert.Equal(10, revSrv.Calls[1].Args[0].Value);
                Assert.Equal(9, revSrv.Calls[2].Args[0].Value);
            }
            finally
            {
                Unadvise(cpSrv, cSrv);
            }

            Ok(Method(cn, "Close"));
        }
        finally
        {
            Unadvise(cnCp, cnCookie);
        }
    }

    // -------------------------------------------------------------------------
    // 2. BUG-SMP-049: SQL SELECT DAO dynaset Field.Value puts with allowDaoConversions: true
    // -------------------------------------------------------------------------

    [Fact]
    public void BugSmp049_SelectDynasetFieldPut_AllowsDaoConversions_AndEnforcesRefusalBoundaries()
    {
        string path = TempPath("w135_bug_smp049_select_put.accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(
            db,
            "Execute",
            "CREATE TABLE T (ID COUNTER CONSTRAINT PK_T PRIMARY KEY, FShort SHORT, FLong LONG, FCur CURRENCY, FBool YESNO, FDate DATETIME, FText TEXT(10))",
            DbVersion120));
        Ok(Method(
            db,
            "Execute",
            "INSERT INTO T (FShort, FLong, FCur, FBool, FDate, FText) VALUES (7, 100, 12.5, True, #2026-03-15#, 'seed')",
            DbVersion120));

        SelectRecordsetObject rs = Recover<SelectRecordsetObject>(
            Ok(Method(db, "OpenRecordset", "SELECT ID, FShort, FLong, FCur, FBool, FDate, FText FROM T ORDER BY ID", DbOpenDynaset)));
        DispatchObject fl = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject fShort = Item(fl, "FShort");
        DispatchObject fLong = Item(fl, "FLong");
        DispatchObject fCur = Item(fl, "FCur");
        DispatchObject fBool = Item(fl, "FBool");
        DispatchObject fDate = Item(fl, "FDate");
        DispatchObject fText = Item(fl, "FText");

        // (a) AddNew with VT_EMPTY across Short, Long, Currency, YesNo (-> False), DateTime, Text (542d439fda.a1 #247-#361).
        Ok(Method(rs, "AddNew"));
        Ok(Put(fShort, "Value", Empty()));
        Ok(Put(fLong, "Value", Empty()));
        Ok(Put(fCur, "Value", Empty()));
        Ok(Put(fBool, "Value", Empty()));
        Ok(Put(fDate, "Value", Empty()));
        Ok(Put(fText, "Value", Empty()));
        Ok(Method(rs, "Update"));

        // (b) AddNew with VT_I4 -> Text ("12345") (542d439fda.a1 #88) and VT_BOOL True -> Text ("-1") (542d439fda.a1 #171, #230; 662c462ba7.a1 #22).
        Ok(Method(rs, "AddNew"));
        Ok(Put(fText, "Value", 12345));
        Ok(Method(rs, "Update"));

        Ok(Method(rs, "AddNew"));
        Ok(Put(fText, "Value", true));
        Ok(Method(rs, "Update"));

        Ok(Method(rs, "AddNew"));
        Ok(Put(fText, "Value", false));
        Ok(Method(rs, "Update"));

        // (c) Edit row 1: overwrite populated fields with VT_EMPTY, plus VT_I4 -> Text and VT_BOOL -> Text.
        Ok(Method(rs, "MoveFirst"));
        Ok(Method(rs, "Edit"));
        Ok(Put(fShort, "Value", Empty()));
        Ok(Put(fLong, "Value", Empty()));
        Ok(Put(fCur, "Value", Empty()));
        Ok(Put(fBool, "Value", Empty()));
        Ok(Put(fDate, "Value", Empty()));
        Ok(Put(fText, "Value", 9876));
        Ok(Method(rs, "Update"));

        // (d) Refusal / overflow boundaries during Edit:
        // - Non-numeric text -> Long fails 3421 (DAO.Field)
        // - Overflow VT_I4 40000 -> Short fails 3421 (DAO.Field)
        // - Over-length numeric/text -> Text(10) fails 3163 (DAO.Field)
        // - VT_ARRAY|VT_UI1 -> Text fails 3421 (DAO.Field; 662c462ba7.a1 #66)
        // - Missing (VT_ERROR DISP_E_PARAMNOTFOUND) -> Text fails 0x80020004 (542d439fda.a1 #471, #567)
        Ok(Method(rs, "Edit"));
        AssertDaoError(Put(fLong, "Value", "abc"), 3421);
        AssertDaoError(Put(fShort, "Value", 40000), 3421);
        AssertDaoError(Put(fText, "Value", "01234567890"), 3163);
        AssertDaoError(Put(fText, "Value", 12345678901.0), 3163);
        AssertDaoError(Put(fText, "Value", new byte[] { 0x07 }), 3421);
        Failure missingFail = Fail(Put(fText, "Value", Missing()));
        Assert.Equal(unchecked((int)0x80020004), missingFail.Scode);
        Assert.True(missingFail.NullExcepStrings);
        // Real COM IDispatch::Invoke / dual vtables pass args[k] = 0 for VT_ERROR DISP_E_PARAMNOTFOUND (Gate 4 Finding 1).
        var putValueDecl = fText.Declaration.Member("Value", CalcDb.Com.Declarations.InvokeKind.PropertyPut);
        Failure zeroArgMissingFail = Fail(fText.Run(putValueDecl, [0]));
        Assert.Equal(unchecked((int)0x80020004), zeroArgMissingFail.Scode);
        Assert.True(zeroArgMissingFail.NullExcepStrings);
        Ok(Method(rs, "CancelUpdate"));
        Ok(Method(rs, "Close"));

        // Gate 4 Finding 2: Decimal(38, 0) puts on SQL SELECT dynasets remain refused (NotModelled.Edit.ColumnType).
        DispatchObject tdefs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tdefs, "Refresh"));
        DispatchObject td = Item(tdefs, "T");
        DispatchObject tdFields = Recover<DispatchObject>(Ok(Get(td, "Fields")));
        DispatchObject fDecDef = Recover<DispatchObject>(Ok(Method(td, "CreateField", "FDec38", 20)));
        Ok(Method(tdFields, "Append", fDecDef));
        Ok(Method(db, "Close"));

        DatabaseObject reopenedDec = OpenDaoPath(path, readOnly: false);
        SelectRecordsetObject decRs = Recover<SelectRecordsetObject>(
            Ok(Method(reopenedDec, "OpenRecordset", "SELECT ID, FDec38 FROM T ORDER BY ID", DbOpenDynaset)));
        DispatchObject decFl = Recover<DispatchObject>(Ok(Get(decRs, "Fields")));
        DispatchObject fDec38 = Item(decFl, "FDec38");
        Ok(Method(decRs, "Edit"));
        Failure dec38Fail = Fail(Put(fDec38, "Value", 7));
        Assert.Equal(HResults.E_NOTIMPL, dec38Fail.Scode);
        Assert.Contains("NotModelled.Edit.ColumnType", dec38Fail.Description);
        Ok(Method(decRs, "CancelUpdate"));
        Ok(Method(decRs, "Close"));

        // Verify persisted values via fresh snapshot.
        SelectRecordsetObject check = Recover<SelectRecordsetObject>(
            Ok(Method(reopenedDec, "OpenRecordset", "SELECT ID, FShort, FLong, FCur, FBool, FDate, FText FROM T ORDER BY ID", DbOpenSnapshot)));
        DispatchObject cfl = Recover<DispatchObject>(Ok(Get(check, "Fields")));

        // Row 1 (edited): all scalar columns cleared via VT_EMPTY (YesNo -> False), FText -> "9876".
        Assert.Equal(1, Int32Value(Ok(Get(Item(cfl, "ID"), "Value"))));
        Assert.Equal(DBNull.Value, VariantScalar(Ok(Get(Item(cfl, "FShort"), "Value"))));
        Assert.Equal(DBNull.Value, VariantScalar(Ok(Get(Item(cfl, "FLong"), "Value"))));
        Assert.Equal(DBNull.Value, VariantScalar(Ok(Get(Item(cfl, "FCur"), "Value"))));
        Assert.Equal(false, VariantScalar(Ok(Get(Item(cfl, "FBool"), "Value"))));
        Assert.Equal(DBNull.Value, VariantScalar(Ok(Get(Item(cfl, "FDate"), "Value"))));
        Assert.Equal("9876", TextValue(Ok(Get(Item(cfl, "FText"), "Value"))));

        // Row 2 (AddNew with VT_EMPTY): Null on nullable columns, False on YesNo.
        Ok(Method(check, "MoveNext"));
        Assert.Equal(2, Int32Value(Ok(Get(Item(cfl, "ID"), "Value"))));
        Assert.Equal(DBNull.Value, VariantScalar(Ok(Get(Item(cfl, "FShort"), "Value"))));
        Assert.Equal(DBNull.Value, VariantScalar(Ok(Get(Item(cfl, "FLong"), "Value"))));
        Assert.Equal(DBNull.Value, VariantScalar(Ok(Get(Item(cfl, "FCur"), "Value"))));
        Assert.Equal(false, VariantScalar(Ok(Get(Item(cfl, "FBool"), "Value"))));
        Assert.Equal(DBNull.Value, VariantScalar(Ok(Get(Item(cfl, "FDate"), "Value"))));
        Assert.Equal(DBNull.Value, VariantScalar(Ok(Get(Item(cfl, "FText"), "Value"))));

        // Row 3 (VT_I4 12345 -> Text): "12345".
        Ok(Method(check, "MoveNext"));
        Assert.Equal("12345", TextValue(Ok(Get(Item(cfl, "FText"), "Value"))));

        // Row 4 (VT_BOOL True -> Text): "-1".
        Ok(Method(check, "MoveNext"));
        Assert.Equal("-1", TextValue(Ok(Get(Item(cfl, "FText"), "Value"))));

        // Row 5 (VT_BOOL False -> Text): "0".
        Ok(Method(check, "MoveNext"));
        Assert.Equal("0", TextValue(Ok(Get(Item(cfl, "FText"), "Value"))));

        Ok(Method(check, "Close"));
        Ok(Method(reopenedDec, "Close"));
    }

    // -------------------------------------------------------------------------
    // 3. BUG-HRV-092: SelectRecordset Field.Size on MVF / Complex columns (101..109)
    // -------------------------------------------------------------------------

    [Fact]
    public void BugHrv092_SelectFieldSize_ComplexColumnsReturn4_AndUnrecordedComputedColumnsStillRefuse()
    {
        string path = TempPath("w135_bug_hrv092_complex_size.accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID COUNTER CONSTRAINT PK_T PRIMARY KEY, Name TEXT(20))", DbVersion120));

        DispatchObject tdefs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tdefs, "Refresh"));
        DispatchObject td = Item(tdefs, "T");
        DispatchObject tdFields = Recover<DispatchObject>(Ok(Get(td, "Fields")));

        // Append Attachment (101), ComplexByte (102), ComplexLong (104), and ComplexText (109).
        (string Name, int DaoType)[] complexSpecs =
        [
            ("Att", 101),
            ("Bytes", 102),
            ("Nums", 104),
            ("Tags", 109),
        ];
        foreach ((string colName, int daoType) in complexSpecs)
        {
            DispatchObject f = Recover<DispatchObject>(Ok(Method(td, "CreateField", colName, daoType)));
            Ok(Method(tdFields, "Append", f));
        }

        Ok(Method(db, "Execute", "INSERT INTO T (Name) VALUES ('row1')", DbVersion120));

        // Verify on both Dynaset (2) and Snapshot (4) SQL SELECT recordsets.
        foreach (int rsType in new[] { DbOpenDynaset, DbOpenSnapshot })
        {
            SelectRecordsetObject rs = Recover<SelectRecordsetObject>(
                Ok(Method(db, "OpenRecordset", "SELECT ID, Name, Att, Bytes, Nums, Tags FROM T ORDER BY ID", rsType)));
            DispatchObject fl = Recover<DispatchObject>(Ok(Get(rs, "Fields")));

            Assert.Equal((short)4, Int16Value(Ok(Get(Item(fl, "ID"), "Type"))));
            Assert.Equal(4, Int32Value(Ok(Get(Item(fl, "ID"), "Size"))));
            Assert.Equal((short)10, Int16Value(Ok(Get(Item(fl, "Name"), "Type"))));
            Assert.Equal(20, Int32Value(Ok(Get(Item(fl, "Name"), "Size"))));

            foreach ((string colName, int expectedType) in complexSpecs)
            {
                DispatchObject field = Item(fl, colName);
                Assert.Equal((short)expectedType, Int16Value(Ok(Get(field, "Type"))));
                Assert.Equal(4, Int32Value(Ok(Get(field, "Size"))));
            }

            Ok(Method(rs, "Close"));
        }

        // Genuinely unrecorded computed / group-key columns still refuse honestly with NotModelled.FieldSize.
        DispatchObject decField = Recover<DispatchObject>(Ok(Method(td, "CreateField", "FDec", 20)));
        Ok(Method(tdFields, "Append", decField));
        Ok(Method(db, "Close"));

        DatabaseObject reopened = OpenDaoPath(path, readOnly: true);
        SelectRecordsetObject decGrpRs = Recover<SelectRecordsetObject>(
            Ok(Method(reopened, "OpenRecordset", "SELECT FDec, Count(*) AS n FROM T GROUP BY FDec", DbOpenSnapshot)));
        DispatchObject decGrpFields = Recover<DispatchObject>(Ok(Get(decGrpRs, "Fields")));
        Failure decGrpSizeFail = Fail(Get(Item(decGrpFields, "FDec"), "Size"));
        Assert.Equal(HResults.E_NOTIMPL, decGrpSizeFail.Scode);
        Assert.Contains("NotModelled.FieldSize", decGrpSizeFail.Description);
        Ok(Method(decGrpRs, "Close"));
        Ok(Method(reopened, "Close"));
    }
}
