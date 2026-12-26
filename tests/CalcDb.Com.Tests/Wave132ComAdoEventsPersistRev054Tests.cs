using System.Runtime.InteropServices;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Foundation;
using CalcDb.Storage.Windows;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 132 Track 1 managed COM parity &amp; safety tests inheriting <see cref="ComManagedTestBase"/>:
/// <list type="bullet">
/// <item><c>BUG-SMP-008</c> (<c>R-ADO-1</c>, <c>evidence/r-q79-ready-gate/ado-open-event-order-accdb</c> <c>9b4998bcdf.a1</c>):
/// synchronous <c>Recordset.Open</c> event firing order (<c>WillExecute</c> -&gt; <c>WillMove(10,3)</c> -&gt; <c>MoveComplete(10,1)</c> -&gt; <c>ExecuteComplete</c>),
/// <c>RecordCount</c> silence, lazy <c>EOF</c>/<c>BOF</c> realization (with <c>EndOfRecordset</c> before <c>WillMove</c>/<c>MoveComplete</c> on empty cursors),
/// and <c>Close</c> <c>RecordsetChangeComplete(9,1)</c> across all 5 recorded cursor tuples.</item>
/// <item><c>BUG-SMP-009</c> (<c>R-ADO-1</c>, <c>evidence/r-q79-ready-gate/ado-open-persisted-no-adcmdfile</c> <c>d6a0684fb6.a1</c>):
/// connectionless 1-arg <c>Recordset.Open("out.adtg" | "out.xml")</c> without <c>adCmdFile</c> defaults read-only persisted
/// files to <c>LockType = 1</c> (<c>adLockReadOnly</c>), and 1-arg <c>Recordset.Open(missingPath)</c> fails <c>0x800A0E7D</c>
/// (<c>AdoErrors.ConnectionCannotBeUsed</c>) with <c>State = 0</c>.</item>
/// <item><c>BUG-REV-054</c> (<c>I-09</c>, <c>R-LOCK-2 RO-PAIR</c>, <c>R-LOCK-3</c>):
/// <c>ComDatabaseSession.AdmitWriter</c> updates <c>InProcessFileCoordinator</c> session <c>ReadOnly</c> to <c>false</c>
/// so subsequent in-process exclusive read-only opens cannot bypass <c>RO-PAIR</c>, and disposes any prior
/// <c>_writerLockFile</c> when replaced.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave132ComAdoEventsPersistRev054Tests : ComManagedTestBase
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
    // 1. BUG-SMP-008: Replay evidence/r-q79-ready-gate/ado-open-event-order-accdb (9b4998bcdf.a1)
    // -------------------------------------------------------------------------

    [Fact]
    public void BugSmp008_AdoOpenEventOrder_Matches_R_q79_AdoOpenEventOrderAccdb()
    {
        string path = TempPath("w132_ado_open_event_order.accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, Code TEXT(20), L LONG)", DbVersion120));
        for (int i = 1; i <= 7; i++)
        {
            Ok(Method(db, "Execute", $"INSERT INTO T VALUES ({i}, 'c{i}', {i * 10})", DbVersion120));
        }
        Ok(Method(db, "Close"));

        var timeline = new List<(string Sink, int DispId, IReadOnlyList<RecordedArg> Args)>();
        AdoConnectionObject cn = CreateAdoConnection();
        using var cev = new RecordingEventSink(DiidConnectionEvents, (dispId, args) => timeline.Add(("cev", dispId, args)));
        (nint cnCp, uint cnCookie) = Advise(cn, DiidConnectionEvents, cev);
        try
        {
            Ok(Put(cn, "Provider", "Microsoft.ACE.OLEDB.12.0"));
            DispatchObject props = Recover<DispatchObject>(Ok(Get(cn, "Properties")));
            DispatchObject ds = Recover<DispatchObject>(Ok(Get(props, "Item", "Data Source")));
            Ok(Put(ds, "Value", path));
            Ok(Method(cn, "Open"));

            // 9b4998bcdf.a1 #10: cn.Open() fires WillConnect(6), ConnectComplete(7).
            Assert.Equal([("cev", 6), ("cev", 7)], timeline.Select(e => (e.Sink, e.DispId)).ToArray());

            // 9b4998bcdf.a1 cases 1..3 (non-empty):
            // rs1: CursorLocation=3, CursorType=3, LockType=3
            // rs2: CursorLocation=2, CursorType=3, LockType=3
            // rs3: CursorLocation=2, CursorType=1, LockType=3
            (string Name, int CursorLocation, int CursorType)[] nonEmptyCases =
            [
                ("rev1", 3, 3),
                ("rev2", 2, 3),
                ("rev3", 2, 1),
            ];
            foreach ((string sinkName, int cursorLocation, int cursorType) in nonEmptyCases)
            {
                timeline.Clear();
                AdoRecordsetObject rs = CreateAdoRecordset();
                Ok(Put(rs, "CursorLocation", cursorLocation));
                using var rev = new RecordingEventSink(DiidRecordsetEvents, (dispId, args) => timeline.Add((sinkName, dispId, args)));
                (nint rsCp, uint rsCookie) = Advise(rs, DiidRecordsetEvents, rev);
                try
                {
                    // #14/#23/#32: WillExecute(4) -> WillMove(15: 10, 3) -> MoveComplete(16: 10, null, 1) -> ExecuteComplete(5: 0, null, 1)
                    Ok(Method(rs, "Open", "SELECT ID, Code, L FROM T ORDER BY ID", cn, cursorType, 3, 1));
                    Assert.Equal(
                        [("cev", 4), (sinkName, 15), (sinkName, 16), ("cev", 5)],
                        timeline.Select(e => (e.Sink, e.DispId)).ToArray());
                    Assert.Equal(10, timeline[1].Args[0].Value);
                    Assert.Equal(3, timeline[1].Args[1].Value); // adStatusCantDeny
                    Assert.Equal(10, timeline[2].Args[0].Value);
                    Assert.Equal((nint)0, timeline[2].Args[1].Value);
                    Assert.Equal(1, timeline[2].Args[2].Value); // adStatusOK
                    Assert.Equal(0L, timeline[3].Args[0].Value); // RecordsAffected = 0
                    Assert.Equal((nint)0, timeline[3].Args[1].Value);
                    Assert.Equal(1, timeline[3].Args[2].Value); // adStatusOK

                    // #15/#24/#33: RecordCount emits no events.
                    timeline.Clear();
                    Assert.Equal(7, Int32Value(Ok(Get(rs, "RecordCount"))));
                    Assert.Empty(timeline);

                    // #16/#25/#34: First EOF() realizes initial position -> WillMove(15: 10, 1), MoveComplete(16: 10, null, 1).
                    Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
                    Assert.Equal(
                        [(sinkName, 15), (sinkName, 16)],
                        timeline.Select(e => (e.Sink, e.DispId)).ToArray());
                    Assert.Equal(10, timeline[0].Args[0].Value);
                    Assert.Equal(1, timeline[0].Args[1].Value); // adStatusOK
                    Assert.Equal(10, timeline[1].Args[0].Value);
                    Assert.Equal(1, timeline[1].Args[2].Value);

                    // #17/#26/#35: Close() emits only RecordsetChangeComplete(14: adRsnClose=9, null, 1).
                    timeline.Clear();
                    Ok(Method(rs, "Close"));
                    Assert.Equal([(sinkName, 14)], timeline.Select(e => (e.Sink, e.DispId)).ToArray());
                    Assert.Equal(9, timeline[0].Args[0].Value);
                    Assert.Equal((nint)0, timeline[0].Args[1].Value);
                    Assert.Equal(1, timeline[0].Args[2].Value);
                }
                finally
                {
                    Unadvise(rsCp, rsCookie);
                }
                Assert.Equal(5, rev.Calls.Count);
            }

            // 9b4998bcdf.a1 cases 4..5 (empty):
            // rs4: CursorLocation=3, CursorType=3, LockType=3
            // rs5: CursorLocation=2, CursorType=1, LockType=3
            (string Name, int CursorLocation, int CursorType)[] emptyCases =
            [
                ("rev4", 3, 3),
                ("rev5", 2, 1),
            ];
            foreach ((string sinkName, int cursorLocation, int cursorType) in emptyCases)
            {
                timeline.Clear();
                AdoRecordsetObject rs = CreateAdoRecordset();
                Ok(Put(rs, "CursorLocation", cursorLocation));
                using var rev = new RecordingEventSink(DiidRecordsetEvents, (dispId, args) => timeline.Add((sinkName, dispId, args)));
                (nint rsCp, uint rsCookie) = Advise(rs, DiidRecordsetEvents, rev);
                try
                {
                    // #41/#51: WillExecute(4) -> WillMove(15: 10, 3) -> MoveComplete(16: 10, null, 1) -> ExecuteComplete(5: 0, null, 1)
                    Ok(Method(rs, "Open", "SELECT ID, Code, L FROM T WHERE ID < 0", cn, cursorType, 3, 1));
                    Assert.Equal(
                        [("cev", 4), (sinkName, 15), (sinkName, 16), ("cev", 5)],
                        timeline.Select(e => (e.Sink, e.DispId)).ToArray());
                    Assert.Equal(10, timeline[1].Args[0].Value);
                    Assert.Equal(3, timeline[1].Args[1].Value);
                    Assert.Equal(0L, timeline[3].Args[0].Value);

                    // #42/#52: RecordCount emits no events.
                    timeline.Clear();
                    Assert.Equal(0, Int32Value(Ok(Get(rs, "RecordCount"))));
                    Assert.Empty(timeline);

                    // #43/#53: First BOF() on empty cursor fires EndOfRecordset(17: false, 1) BEFORE WillMove(15: 10, 1) / MoveComplete(16: 10, null, 1).
                    Assert.True(BoolValue(Ok(Get(rs, "BOF"))));
                    Assert.Equal(
                        [(sinkName, 17), (sinkName, 15), (sinkName, 16)],
                        timeline.Select(e => (e.Sink, e.DispId)).ToArray());
                    Assert.Equal(false, timeline[0].Args[0].Value);
                    Assert.Equal(1, timeline[0].Args[1].Value);
                    Assert.Equal(10, timeline[1].Args[0].Value);
                    Assert.Equal(1, timeline[1].Args[1].Value);
                    Assert.Equal(10, timeline[2].Args[0].Value);
                    Assert.Equal(1, timeline[2].Args[2].Value);

                    // #44/#54: Subsequent EOF() emits no events.
                    timeline.Clear();
                    Assert.True(BoolValue(Ok(Get(rs, "EOF"))));
                    Assert.Empty(timeline);

                    // #45/#55: Close() emits only RecordsetChangeComplete(14: 9, null, 1).
                    Ok(Method(rs, "Close"));
                    Assert.Equal([(sinkName, 14)], timeline.Select(e => (e.Sink, e.DispId)).ToArray());
                    Assert.Equal(9, timeline[0].Args[0].Value);
                }
                finally
                {
                    Unadvise(rsCp, rsCookie);
                }
                Assert.Equal(6, rev.Calls.Count);
            }

            // #58-#59: cn.Close() fires Disconnect(8); total 13 ConnectionEvents calls recorded.
            timeline.Clear();
            Ok(Method(cn, "Close"));
            Assert.Equal([("cev", 8)], timeline.Select(e => (e.Sink, e.DispId)).ToArray());
        }
        finally
        {
            Unadvise(cnCp, cnCookie);
        }
        Assert.Equal(13, cev.Calls.Count);
    }

    // -------------------------------------------------------------------------
    // 2. BUG-SMP-009: Replay evidence/r-q79-ready-gate/ado-open-persisted-no-adcmdfile (d6a0684fb6.a1)
    // -------------------------------------------------------------------------

    [Fact]
    public void BugSmp009_ConnectionlessPersistedOpen_DefaultsReadOnlyLockType_And_MissingFileFails0x800A0E7D()
    {
        string dbPath = TempPath("w132_persist_no_adcmdfile.accdb");
        DatabaseObject db = CreateDaoDatabase(dbPath);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, L LONG, S TEXT(20), C CURRENCY, Dt DATETIME, Y YESNO)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO T VALUES (1, 10, 'alpha', 2.25, #2024-01-02#, True)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO T VALUES (2, 20, 'Beta', 0, #2024-03-04 12:00:00#, False)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO T VALUES (3, 30, 'gamma', 1234.5678, #1999-12-31#, True)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO T VALUES (4, 20, 'alpha', NULL, NULL, False)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO T VALUES (5, NULL, NULL, NULL, NULL, False)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO T VALUES (6, 50, 'it''s', NULL, NULL, False)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO T VALUES (7, 5, '', NULL, NULL, False)", DbVersion120));
        Ok(Method(db, "Close"));

        string adtgPath = TempPath("out.adtg");
        string xmlPath = TempPath("out.xml");
        string missingPath = TempPath("does-not-exist.adtg");

        // d6a0684fb6.a1 #3-#19: open Mode=1, Client Static ReadOnly (3,3,1), Save ADTG & XML, close.
        AdoConnectionObject cn = CreateAdoConnection();
        Ok(Put(cn, "Provider", "Microsoft.ACE.OLEDB.12.0"));
        DispatchObject props = Recover<DispatchObject>(Ok(Get(cn, "Properties")));
        DispatchObject ds = Recover<DispatchObject>(Ok(Get(props, "Item", "Data Source")));
        Ok(Put(ds, "Value", dbPath));
        Ok(Put(cn, "Mode", 1));
        Ok(Method(cn, "Open"));

        AdoRecordsetObject rs = CreateAdoRecordset();
        Ok(Put(rs, "CursorLocation", 3));
        Ok(Method(rs, "Open", "SELECT ID, L, S, C, Dt, Y FROM T ORDER BY ID", cn, 3, 1, 1));
        Ok(Method(rs, "Save", adtgPath, 0));
        Ok(Method(rs, "Save", xmlPath, 1));
        Ok(Method(rs, "Close"));
        Ok(Method(cn, "Close"));

        // d6a0684fb6.a1 #21-#30 (ADTG) and #33-#42 (XML): 1-arg Open(path) defaults to LockType = 1 (adLockReadOnly).
        foreach (string persistedPath in new[] { adtgPath, xmlPath })
        {
            AdoRecordsetObject reopened = CreateAdoRecordset();
            Ok(Method(reopened, "Open", persistedPath));
            Assert.Equal(1, Int32Value(Ok(Get(reopened, "State"))));
            Assert.Equal(7, Int32Value(Ok(Get(reopened, "RecordCount"))));
            Assert.Equal(3, Int32Value(Ok(Get(reopened, "CursorLocation"))));
            Assert.Equal(3, Int32Value(Ok(Get(reopened, "CursorType"))));
            Assert.Equal(1, Int32Value(Ok(Get(reopened, "LockType"))));
            Assert.False(BoolValue(Ok(Get(reopened, "BOF"))));
            Assert.False(BoolValue(Ok(Get(reopened, "EOF"))));
            var ids = new List<int>();
            var strs = new List<string?>();
            var bools = new List<bool>();
            while (!BoolValue(Ok(Get(reopened, "EOF"))))
            {
                DispatchObject flds = Recover<DispatchObject>(Ok(Get(reopened, "Fields")));
                ids.Add(Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(flds, "Item", "ID"))), "Value"))));
                object? sVal = VariantScalar(Ok(Get(Recover<DispatchObject>(Ok(Get(flds, "Item", "S"))), "Value")));
                strs.Add(sVal is DBNull ? null : (string?)sVal);
                bools.Add(BoolValue(Ok(Get(Recover<DispatchObject>(Ok(Get(flds, "Item", "Y"))), "Value"))));
                Ok(Method(reopened, "MoveNext"));
            }
            Assert.Equal([1, 2, 3, 4, 5, 6, 7], ids);
            Assert.Equal(["alpha", "Beta", "gamma", "alpha", null, "it's", ""], strs);
            Assert.Equal([true, false, true, false, false, false, false], bools);
            Ok(Method(reopened, "Close"));
        }

        // d6a0684fb6.a1 #45-#46: 1-arg Open(does-not-exist.adtg) without adCmdFile fails 0x800A0E7D with State = 0.
        AdoRecordsetObject rsMissing = CreateAdoRecordset();
        Failure missingFail = Fail(Method(rsMissing, "Open", missingPath));
        Assert.Equal(unchecked((int)0x800A0E7D), missingFail.Scode);
        Assert.Equal("ADODB.Recordset", missingFail.Source);
        Assert.Equal(1240658, missingFail.HelpContext);
        Assert.Equal(0, Int32Value(Ok(Get(rsMissing, "State"))));
    }

    // -------------------------------------------------------------------------
    // 3. BUG-REV-054: ComDatabaseSession.AdmitWriter syncs InProcessFileCoordinator.ReadOnly & disposes prior writer lock
    // -------------------------------------------------------------------------

    [Fact]
    public void BugRev054_AdmitWriter_UpdatesCoordinatorReadOnly_And_DisposesPriorWriterLockFile()
    {
        string dbPath = TempPath("w132_rev054_admit_writer.accdb");
        DatabaseObject seed = CreateDaoDatabase(dbPath);
        Ok(Method(seed, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY)", DbVersion120));
        Ok(Method(seed, "Close"));

        string fullPath = Path.GetFullPath(dbPath);

        // (a) Open DAO shared RO first -> coordinator registers session with ReadOnly = true, so RO-PAIR permits Exclusive RO.
        DatabaseObject dbRo = OpenDaoPath(dbPath, exclusive: false, readOnly: true);
        try
        {
            InProcessFileCoordinator? coord = FileSessionPool.FindCoordinator(fullPath);
            Assert.NotNull(coord);
            Assert.False(coord.HasExclusiveConflict(
                EngineKind.Ado,
                exclusive: true,
                readOnly: true,
                out _,
                out _,
                out _,
                out _));

            // Upgrade same pooled DAO session by opening shared RW -> AdmitWriter must update coordinator ReadOnly = false.
            DatabaseObject dbRw = OpenDaoPath(dbPath, exclusive: false, readOnly: false);
            try
            {
                Assert.False(dbRo.Session.ReadOnly);
                Assert.True(coord.HasExclusiveConflict(
                    EngineKind.Ado,
                    exclusive: true,
                    readOnly: true,
                    out EngineKind holderKind,
                    out bool holderExclusive,
                    out bool holderReadOnly,
                    out _));
                Assert.Equal(EngineKind.Dao, holderKind);
                Assert.False(holderExclusive);
                Assert.False(holderReadOnly);

                // In-process ADO exclusive (Mode=12) also detects the coordinator conflict and fails with the recorded
                // ACE conflict error (evidence/r-q109-ready-gate/lock-xproc-v12-and-adox-persist-edges-accdb-mdb 8efbd67ea8.a1 b:70-72).
                AdoConnectionObject cnExcl = CreateAdoConnection();
                Ok(Put(cnExcl, "Provider", "Microsoft.ACE.OLEDB.12.0"));
                Ok(Put(cnExcl, "Mode", 12));
                DispatchObject props = Recover<DispatchObject>(Ok(Get(cnExcl, "Properties")));
                DispatchObject ds = Recover<DispatchObject>(Ok(Get(props, "Item", "Data Source")));
                Ok(Put(ds, "Value", dbPath));
                Failure exclFail = Fail(Method(cnExcl, "Open"));
                Assert.Equal(unchecked((int)0x80004005), exclFail.Scode);
                Assert.Equal(5003045, exclFail.HelpContext);
                Assert.Contains("already opened by user 'admin'", exclFail.Description, StringComparison.Ordinal);

                // (b) Calling AdmitWriter with a replacement LockFile disposes the prior _writerLockFile cleanly
                // (leaving only one replacement slot active rather than leaking a handle), and same-reference is a no-op.
                LockFile? extraSlot1 = LockFile.Join(fullPath, Environment.MachineName, "w132-slot1", out int? err1);
                Assert.NotNull(extraSlot1);
                Assert.Null(err1);
                dbRo.Session.AdmitWriter(extraSlot1);
                // Same-reference call must NOT dispose extraSlot1.
                dbRo.Session.AdmitWriter(extraSlot1);

                LockFile? extraSlot2 = LockFile.Join(fullPath, Environment.MachineName, "w132-slot2", out int? err2);
                Assert.NotNull(extraSlot2);
                Assert.Null(err2);
                // Replacing extraSlot1 with extraSlot2 disposes extraSlot1; its lock slot becomes immediately reusable.
                int slot1Index = extraSlot1.Slot;
                dbRo.Session.AdmitWriter(extraSlot2);

                using LockFile? probeReuse = LockFile.Join(fullPath, Environment.MachineName, "w132-reuse", out int? err3);
                Assert.NotNull(probeReuse);
                Assert.Null(err3);
                Assert.True(probeReuse.Slot <= slot1Index, $"Expected disposed slot {slot1Index} (or earlier freed slot) to be reusable, got slot {probeReuse.Slot}.");
            }
            finally
            {
                Ok(Method(dbRw, "Close"));
            }
        }
        finally
        {
            Ok(Method(dbRo, "Close"));
        }

        // Verify the lock file is removed cleanly after final Close (no leaked LockFile handles).
        Assert.False(File.Exists(LockFile.PathFor(fullPath)));
    }
}
