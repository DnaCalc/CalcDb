using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoErrorsObject = CalcDb.Com.Ado.AdoErrorsObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Storage;
using CalcDb.Storage.Windows;
using CalcDb.Values;
using System.Globalization;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 210 Track 2 (<c>P0.7</c> <c>W-12/mixed-native-ranges</c> &amp; <c>P0.3</c> <c>W-09/async-operation-semantics</c>):
/// <list type="bullet">
///   <item><c>P0.7</c> (<c>II-09 §20</c>, <c>evidence/r-lock-mixed-engine/</c> <c>87ff383cba.a1</c>, <c>e1c4869c22.a1</c>):
///     exact ACE 16 <c>.laccdb</c>/<c>.ldb</c> byte-range lock offsets &amp; lengths across Windows, POSIX, ISAM, and COM,
///     plus live <c>ACE 16 ↔ CalcDb</c> shared-open slot coexistence and mutual page-mode lock blocking.</item>
///   <item><c>P0.3</c> (<c>evidence/r-ado-async-pumped/</c> <c>526ac63ad6.a1</c>, <c>938aa30921.a1</c>, <c>v2.a1</c>,
///     <c>81b07b43a5.a1</c>, <c>85f1d7a740.a1</c>, <c>c18b1393d4.a1</c>, <c>325b7b8ef3.a1</c>):
///     genuine Win32 <c>HWND_MESSAGE</c> STA message-queue delivery of <c>ConnectComplete(7)</c>, <c>ExecuteComplete(5)</c>,
///     <c>FetchProgress(18)</c>, and <c>FetchComplete(19)</c> across Controls 1, 2, and 3.</item>
/// </list>
/// </summary>
[Collection(AdoAsyncHooksSuite.Name)]
public sealed unsafe class Wave210PumpedAsyncAndMixedLockTests : ComManagedTestBase
{
    private const int AdAsyncConnect = 16;
    private const int AdAsyncExecuteSelect = 17;      // adCmdText (1) | adAsyncExecute (16)
    private const int AdAsyncFetch = 33;              // adCmdText (1) | adAsyncFetch (32)
    private const int AdAsyncFetchNonBlocking = 65;   // adCmdText (1) | adAsyncFetchNonBlocking (64)
    private const int AdAsyncExecuteNoRecords = 145;  // adCmdText (1) | adAsyncExecute (16) | adExecuteNoRecords (128)

    private static readonly Guid IidConnectionEvents = new("00001400-0000-0010-8000-00AA006D2EA4");
    private static readonly Guid IidRecordsetEvents = new("00001266-0000-0010-8000-00AA006D2EA4");

    // -------------------------------------------------------------------------
    // 1. P0.7 — Exact II-09 §20 byte-range formulas, sentinel attribution, and dbDenyWrite
    // -------------------------------------------------------------------------

    [Fact]
    public void P07_II09_Section20_LockOffsets_PageVsRowCollision_And_DenyWrite_Protocol()
    {
        // Exact ACE 16 formulas (identical on ACCDB & Jet 4 MDB; evidence/r-lock-mixed-engine/ 87ff383cba.a1, e1c4869c22.a1):
        Assert.Equal(0x1000_0001UL, CompanionLockOffsets.SlotLockBase + 1UL);
        Assert.Equal(0x1000_0100UL, CompanionLockOffsets.RowLockModeMarkerOffset(1));
        Assert.Equal(0x1000_0101UL, CompanionLockOffsets.RowLockModeMarkerOffset(2));
        Assert.Equal(0x2000_0000UL + (22UL << 9) + 1UL, CompanionLockOffsets.PageLockOffset(22UL));
        Assert.Equal(257UL, CompanionLockOffsets.PageLockLength);
        Assert.Equal(0x2000_0000UL + (22UL << 9) + 1UL + 256UL, CompanionLockOffsets.PageLockSentinelOffset(22UL));
        Assert.Equal(0x2000_0000UL + (22UL << 9) + 1UL, CompanionLockOffsets.RowLockOffset(22UL, 0));
        Assert.Equal(0x2000_0000UL + (22UL << 9) + 1UL + 255UL, CompanionLockOffsets.RowLockOffset(22UL, 255));
        Assert.Throws<ArgumentOutOfRangeException>(() => CompanionLockOffsets.RowLockOffset(22UL, 256));
        Assert.Throws<ArgumentOutOfRangeException>(() => CompanionLockOffsets.RowLockOffset(22UL, -1));
        Assert.Equal(0x4000_0000UL + (42UL << 9) + 1UL, CompanionLockOffsets.TableReadLockOffset(42UL, 1));
        Assert.Equal(0x5000_0000UL + (42UL << 9) + 1UL, CompanionLockOffsets.TableWriteIntentLockOffset(42UL, 1));
        Assert.Equal(0x6000_0000UL + (42UL << 9) + 1UL, CompanionLockOffsets.TableDenyWriteLockOffset(42UL, 1));
        Assert.Equal(0x4000_0000UL + (42UL << 9) + 1UL, CompanionLockOffsets.TableExclusiveRangeOffset(42UL));
        Assert.Equal(257UL, CompanionLockOffsets.TableExclusiveRangeLength);

        // LockFile (Windows) parity with CompanionLockOffsets on every II-09 §20 formula.
        Assert.Equal(CompanionLockOffsets.RowLockModeMarkerOffset(3), LockFile.RowLockModeMarkerOffset(3));
        Assert.Equal(CompanionLockOffsets.PageLockOffset(19UL), LockFile.PageLockOffset(19UL));
        Assert.Equal(CompanionLockOffsets.PageLockLength, LockFile.PageLockLength);
        Assert.Equal(CompanionLockOffsets.RowLockOffset(19UL, 4), LockFile.RowLockOffset(19UL, 4));
        Assert.Equal(CompanionLockOffsets.TableDenyWriteLockOffset(42UL, 3), LockFile.TableDenyWriteLockOffset(42UL, 3));
        Assert.Equal(CompanionLockOffsets.TableExclusiveRangeLength, LockFile.TableExclusiveRangeLength);

        string path = TempPath(".accdb");
        DBEngineObject engSetup = CreateDaoEngine(fresh: true);
        DatabaseObject dbSetup = CreateDaoDatabase(path, options: DbVersion120, engine: engSetup);
        Ok(Method(dbSetup, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V LONG)", 128));
        Ok(Method(dbSetup, "Execute", "INSERT INTO T VALUES (1, 10)", 128));
        Ok(Method(dbSetup, "Execute", "INSERT INTO T VALUES (2, 20)", 128));
        ulong tdefPage = (ulong)dbSetup.Catalog.LocalTables(dbSetup.Format).Single(e => e.Name.Equals("T", StringComparison.OrdinalIgnoreCase)).Id;
        ulong dataPage = FindFirstDataPage(dbSetup, "T");
        Ok(Method(dbSetup, "Close"));

        // Open two separate DAO sessions (each with its own OS .laccdb slot handle).
        DBEngineObject eng1 = CreateDaoEngine(fresh: true);
        DatabaseObject db1 = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng1);
        DBEngineObject eng2 = CreateDaoEngine(fresh: true);
        DatabaseObject db2 = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng2);
        try
        {
            // (a) Row locks on different rows of the same page succeed concurrently; same row collides as RowLocked.
            Assert.True(db1.Session.TryAcquireExternalRowLock(dataPage, 0, LockWaitPolicy.NoWait, out _, out _, out _));
            Assert.True(db2.Session.TryAcquireExternalRowLock(dataPage, 1, LockWaitPolicy.NoWait, out _, out _, out _));
            Assert.False(db2.Session.TryAcquireExternalRowLock(dataPage, 0, LockWaitPolicy.NoWait, out _, out _, out ExternalPageLockConflict sameRowConflict));
            Assert.Equal(ExternalPageLockConflict.RowLocked, sameRowConflict);

            // (b) Page lock collides with a held row lock AND classifies it as RowLocked via sentinel byte +0x101.
            Assert.False(db2.Session.TryAcquireExternalPageLock(dataPage, LockWaitPolicy.NoWait, out _, out _, out ExternalPageLockConflict pageVsRowConflict));
            Assert.Equal(ExternalPageLockConflict.RowLocked, pageVsRowConflict);

            db1.Session.ReleaseExternalRowLock(dataPage, 0);
            db2.Session.ReleaseExternalRowLock(dataPage, 1);

            // (c) Page lock [base+1, +257) collides with peer page lock AND peer row lock as PageLocked!
            Assert.True(db1.Session.TryAcquireExternalPageLock(dataPage, LockWaitPolicy.NoWait, out _, out _, out _));
            Assert.False(db2.Session.TryAcquireExternalPageLock(dataPage, LockWaitPolicy.NoWait, out _, out _, out ExternalPageLockConflict pageVsPageConflict));
            Assert.Equal(ExternalPageLockConflict.PageLocked, pageVsPageConflict);
            Assert.False(db2.Session.TryAcquireExternalRowLock(dataPage, 7, LockWaitPolicy.NoWait, out _, out _, out ExternalPageLockConflict rowVsPageConflict));
            Assert.Equal(ExternalPageLockConflict.PageLocked, rowVsPageConflict);
            db1.Session.ReleaseExternalPageLock(dataPage);

            // (d) Simulated ACE 16 slot-2 page lock (len 258 at PageLockOffset) blocks CalcDb as PageLocked!
            using (LockFile aceSim = LockFile.Join(path, "ACE-SIM", "aceuser", out int? joinErr)!)
            {
                Assert.Null(joinErr);
                LockReceipt acePage = aceSim.File.Lock(LockFile.PageLockOffset(dataPage), 258UL, exclusive: true, failImmediately: true);
                Assert.Equal(LockOutcome.Granted, acePage.Outcome);
                try
                {
                    Assert.False(db1.Session.TryAcquireExternalPageLock(dataPage, LockWaitPolicy.NoWait, out _, out _, out ExternalPageLockConflict aceConflict));
                    Assert.Equal(ExternalPageLockConflict.PageLocked, aceConflict);
                }
                finally
                {
                    aceSim.File.Unlock(acePage);
                }
            }

            // (e) dbDenyWrite holds 0x6000+(tdef<<9)+slot (plus 0x4000+s & 0x5000+s): blocks peer table-type open &
            // second dbDenyWrite with InUse, while downgrading peer rw dynaset to read-only.
            Assert.True(db1.Session.TryAcquireExternalTableDenyWriteLock(tdefPage, LockWaitPolicy.NoWait, out _, out _, out _));
            try
            {
                Assert.False(db2.Session.TryAcquireExternalTableOpenLock(tdefPage, LockWaitPolicy.NoWait, readOnly: false, isTableType: true, out _, out ExternalTableLockConflict tblConflict, out _, out _));
                Assert.Equal(ExternalTableLockConflict.InUse, tblConflict);

                Assert.False(db2.Session.TryAcquireExternalTableDenyWriteLock(tdefPage, LockWaitPolicy.NoWait, out ExternalTableLockConflict dwConflict, out _, out _));
                Assert.Equal(ExternalTableLockConflict.InUse, dwConflict);

                Assert.True(db2.Session.TryAcquireExternalTableOpenLock(tdefPage, LockWaitPolicy.NoWait, readOnly: false, isTableType: false, out bool downgraded, out _, out _, out _));
                Assert.True(downgraded);
                db2.Session.ReleaseExternalTableOpenLock(tdefPage, releaseRead: true, releaseIntent: false);
            }
            finally
            {
                db1.Session.ReleaseExternalTableDenyWriteLock(tdefPage);
            }

            // (f) Gate 4 Finding #8: TryFindTableLockHolder prioritizes 0x6000 dbDenyWrite over a lower-slot 0x4000 RO open.
            using (LockFile aliceRo = LockFile.Join(path, "HOST-ALICE", "alice", out _)!)
            using (LockFile bobDw = LockFile.Join(path, "HOST-BOB", "bob", out _)!)
            using (LockFile probe = LockFile.Join(path, "HOST-PROBE", "probe", out _)!)
            {
                ulong probeTdef = tdefPage + 100UL;
                LockReceipt aRead = aliceRo.File.Lock(LockFile.TableReadLockOffset(probeTdef, aliceRo.Slot), 1UL, exclusive: true, failImmediately: true);
                LockReceipt bRead = bobDw.File.Lock(LockFile.TableReadLockOffset(probeTdef, bobDw.Slot), 1UL, exclusive: true, failImmediately: true);
                LockReceipt bIntent = bobDw.File.Lock(LockFile.TableWriteIntentLockOffset(probeTdef, bobDw.Slot), 1UL, exclusive: true, failImmediately: true);
                LockReceipt bDeny = bobDw.File.Lock(LockFile.TableDenyWriteLockOffset(probeTdef, bobDw.Slot), 1UL, exclusive: true, failImmediately: true);
                try
                {
                    Assert.True(probe.TryFindTableLockHolder(probeTdef, out string? dwUser, out string? dwMachine));
                    Assert.Equal(("bob", "HOST-BOB"), (dwUser, dwMachine));
                }
                finally
                {
                    bobDw.File.Unlock(bDeny);
                    bobDw.File.Unlock(bIntent);
                    bobDw.File.Unlock(bRead);
                    aliceRo.File.Unlock(aRead);
                }
            }
        }
        finally
        {
            Ok(Method(db2, "Close"));
            Ok(Method(db1, "Close"));
        }
    }

    [Fact]
    public void P07_LiveAce16_And_CalcDb_SharedOpen_SlotCoexistence_And_MutualPageLockBlocking()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        Type? aceType = Type.GetTypeFromProgID("DAO.DBEngine.120");
        if (aceType is null)
        {
            // Gracefully skip on machines without Microsoft Access Database Engine 16 installed.
            return;
        }

        string path = TempPath(".accdb");
        DBEngineObject engSetup = CreateDaoEngine(fresh: true);
        DatabaseObject dbSetup = CreateDaoDatabase(path, options: DbVersion120, engine: engSetup);
        Ok(Method(dbSetup, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V LONG)", 128));
        Ok(Method(dbSetup, "Execute", "INSERT INTO T VALUES (1, 10)", 128));
        ulong dataPage = FindFirstDataPage(dbSetup, "T");
        Ok(Method(dbSetup, "Close"));

        RunOnStaThread(staTid =>
        {
            object? aceEngine = null;
            try
            {
                aceEngine = Activator.CreateInstance(aceType);
            }
            catch (COMException)
            {
                // ACE COM class registered but not instantiable in this architecture/environment.
                return;
            }
            if (aceEngine is null)
            {
                return;
            }

            string lockPath = LockFile.PathFor(path, isJet4: false);
            try
            {
                // Order A: ACE 16 opens shared RW first (slot 1), then CalcDb opens shared RW (slot 2) — ZERO Win32 32!
                object aceWs = GetComProperty(aceEngine, "Workspaces", 0)!;
                object aceDb = InvokeComMethod(aceWs, "OpenDatabase", path, false, false)!;
                try
                {
                    Assert.True(File.Exists(lockPath));
                    Assert.Equal(64L, new FileInfo(lockPath).Length);

                    // CalcDb opens the SAME .accdb simultaneously via WindowsCompanionOpener + DatabaseObject!
                    DBEngineObject calcEng = CreateDaoEngine(fresh: true);
                    DatabaseObject calcDb = OpenDaoPath(path, exclusive: false, readOnly: false, engine: calcEng);
                    try
                    {
                        Assert.True(calcDb.Session.HasExternalLockFile);
                        Assert.Equal(128L, new FileInfo(lockPath).Length);

                        // A1. ACE BeginTrans + UPDATE holds ACE's real 0x2000_0000+(dataPage<<9)+1 len 257 page lock
                        // -> CalcDb TryAcquireExternalPageLock MUST see PageLocked!
                        InvokeComMethod(aceWs, "BeginTrans");
                        try
                        {
                            InvokeComMethod(aceDb, "Execute", "UPDATE T SET V = 100 WHERE ID = 1", 128);
                            bool calcGot = calcDb.Session.TryAcquireExternalPageLock(
                                dataPage,
                                LockWaitPolicy.NoWait,
                                out _,
                                out _,
                                out ExternalPageLockConflict acePageConflict);
                            Assert.False(calcGot);
                            Assert.Equal(ExternalPageLockConflict.PageLocked, acePageConflict);
                        }
                        finally
                        {
                            InvokeComMethod(aceWs, "Rollback");
                        }

                        // A2. After ACE Rollback, CalcDb acquires page lock [0x2000+(dataPage<<9)+1, +257)
                        // -> ACE UPDATE MUST fail with DAO 3260 (TargetInvocationException wrapping COMException)!
                        Assert.True(calcDb.Session.TryAcquireExternalPageLock(dataPage, LockWaitPolicy.NoWait, out _, out _, out _));
                        try
                        {
                            TargetInvocationException ex = Assert.Throws<TargetInvocationException>(() =>
                                InvokeComMethod(aceDb, "Execute", "UPDATE T SET V = 200 WHERE ID = 1", 128));
                            Assert.IsType<COMException>(ex.InnerException);
                        }
                        finally
                        {
                            calcDb.Session.ReleaseExternalPageLock(dataPage);
                        }

                        // Once CalcDb releases, ACE UPDATE succeeds cleanly!
                        InvokeComMethod(aceDb, "Execute", "UPDATE T SET V = 300 WHERE ID = 1", 128);
                    }
                    finally
                    {
                        Ok(Method(calcDb, "Close"));
                    }
                }
                finally
                {
                    InvokeComMethod(aceDb, "Close");
                    Marshal.FinalReleaseComObject(aceDb);
                    Marshal.FinalReleaseComObject(aceWs);
                }

                // Order B: CalcDb opens shared RW first (slot 1), then ACE 16 opens shared RW (slot 2) — ZERO Win32 32!
                DBEngineObject calcEngFirst = CreateDaoEngine(fresh: true);
                DatabaseObject calcDbFirst = OpenDaoPath(path, exclusive: false, readOnly: false, engine: calcEngFirst);
                try
                {
                    Assert.True(calcDbFirst.Session.HasExternalLockFile);
                    Assert.Equal(64L, new FileInfo(lockPath).Length);

                    object aceDbSecond = InvokeComMethod(aceEngine, "OpenDatabase", path, false, false)!;
                    try
                    {
                        Assert.Equal(128L, new FileInfo(lockPath).Length);

                        // CalcDb page lock blocks ACE second opener too!
                        Assert.True(calcDbFirst.Session.TryAcquireExternalPageLock(dataPage, LockWaitPolicy.NoWait, out _, out _, out _));
                        try
                        {
                            TargetInvocationException ex = Assert.Throws<TargetInvocationException>(() =>
                                InvokeComMethod(aceDbSecond, "Execute", "UPDATE T SET V = 400 WHERE ID = 1", 128));
                            Assert.IsType<COMException>(ex.InnerException);
                        }
                        finally
                        {
                            calcDbFirst.Session.ReleaseExternalPageLock(dataPage);
                        }
                    }
                    finally
                    {
                        InvokeComMethod(aceDbSecond, "Close");
                        Marshal.FinalReleaseComObject(aceDbSecond);
                    }
                }
                finally
                {
                    Ok(Method(calcDbFirst, "Close"));
                }
            }
            finally
            {
                Marshal.FinalReleaseComObject(aceEngine);
            }
        });
    }

    // -------------------------------------------------------------------------
    // 2. P0.3 — Pumped-STA vs Non-Pumping-STA ADO-ASYNC event delivery
    // -------------------------------------------------------------------------

    [Fact]
    public void P03_AsyncConnect_Controls1_2_3_NonPump_Vs_Pumped_Success_And_Failure()
    {
        string path = TempPath(".accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = CreateDaoDatabase(path, options: DbVersion120, engine: eng);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY)", 128));
        Ok(Method(db, "Close"));
        string missingPath = Path.Combine(Path.GetDirectoryName(path)!, "does-not-exist-w210.accdb");

        int baselineWindows = StaEventDispatcher.ActiveWindowCountForTest;

        // Control 1 (non-pumping STA; evidence/r-ado-async-pumped/async-connect-4controls-accdb 526ac63ad6.a1 seq 12-17):
        // WillConnect(6) fires synchronously; polling State without pumping settles State=1 with ZERO ConnectComplete(7).
        RunOnStaThread(staTid =>
        {
            AdoConnectionObject cn = CreateAdoConnection();
            using var sink = new RecordingEventSink(IidConnectionEvents);
            (nint cp, uint cookie) = AdviseManagedSink(cn, IidConnectionEvents, sink);
            try
            {
                ConfigureAceDataSource(cn, path);
                Ok(Method(cn, "Open", null, null, null, AdAsyncConnect));
                Assert.Equal([AdoEvents.DispIdWillConnect], sink.Calls.Select(c => c.DispId).ToArray());

                WaitUntil(() => Int32Value(Ok(Get(cn, "State"))) == 1, pump: false, timeoutMs: 5000);
                Assert.Equal(1, Int32Value(Ok(Get(cn, "State"))));
                Assert.DoesNotContain(sink.Calls, c => c.DispId == AdoEvents.DispIdConnectComplete);

                Ok(Method(cn, "Close"));
                Assert.Contains(sink.Calls, c => c.DispId == AdoEvents.DispIdDisconnect);
            }
            finally
            {
                UnadviseManagedSink(cp, cookie);
            }
        });

        // Control 2 (pumping STA, no State poll; 526ac63ad6.a1 seq 28-34):
        // ConnectComplete(7) (pError=null, adStatus=1) fires on owning STA thread during pumped wait without calling State.
        RunOnStaThread(staTid =>
        {
            AdoConnectionObject cn = CreateAdoConnection();
            using var sink = new RecordingEventSink(IidConnectionEvents);
            (nint cp, uint cookie) = AdviseManagedSink(cn, IidConnectionEvents, sink);
            try
            {
                ConfigureAceDataSource(cn, path);
                Ok(Method(cn, "Open", null, null, null, AdAsyncConnect));
                Assert.Equal([AdoEvents.DispIdWillConnect], sink.Calls.Select(c => c.DispId).ToArray());

                PumpMessages(timeoutMs: 5000, stopWhen: () => sink.Calls.Any(c => c.DispId == AdoEvents.DispIdConnectComplete));
                RecordedCall cc = Assert.Single(sink.Calls, c => c.DispId == AdoEvents.DispIdConnectComplete);
                Assert.Equal(staTid, cc.ThreadId);
                Assert.Equal(VarType.Unknown, cc.Args[0].BaseVarType);
                Assert.Equal((nint)0, cc.Args[0].Value);
                Assert.True(cc.Args[1].IsByRef);
                Assert.Equal(AdoEventStatus.Ok, cc.Args[1].Value);

                Assert.Equal(1, Int32Value(Ok(Get(cn, "State"))));
                Ok(Method(cn, "Close"));
            }
            finally
            {
                UnadviseManagedSink(cp, cookie);
            }
        });

        // Control 3 (pumping STA with State poll + failed absent-file async connect; 526ac63ad6.a1 seq 46-57 & 69-73):
        RunOnStaThread(staTid =>
        {
            // 3a. Valid path: immediate State=2 under pause, then pumped ConnectComplete(7) on STA, then State=1.
            AdoConnectionObject cnOk = CreateAdoConnection();
            using var sinkOk = new RecordingEventSink(IidConnectionEvents);
            (nint cpOk, uint cookieOk) = AdviseManagedSink(cnOk, IidConnectionEvents, sinkOk);
            try
            {
                ConfigureAceDataSource(cnOk, path);
                using (AdoAsyncTestHooks.PauseScope gate = AdoAsyncTestHooks.PauseAsyncCompletion())
                {
                    Ok(Method(cnOk, "Open", null, null, null, AdAsyncConnect));
                    Assert.Equal(2, Int32Value(Ok(Get(cnOk, "State"))));
                    gate.Release();
                }
                PumpMessages(timeoutMs: 5000, stopWhen: () => sinkOk.Calls.Any(c => c.DispId == AdoEvents.DispIdConnectComplete));
                RecordedCall ccOk = Assert.Single(sinkOk.Calls, c => c.DispId == AdoEvents.DispIdConnectComplete);
                Assert.Equal(staTid, ccOk.ThreadId);
                Assert.Equal(AdoEventStatus.Ok, ccOk.Args[1].Value);
                Assert.Equal(1, Int32Value(Ok(Get(cnOk, "State"))));
                Ok(Method(cnOk, "Close"));
            }
            finally
            {
                UnadviseManagedSink(cpOk, cookieOk);
            }

            // 3a-race (Gate 4 Finding #2): Control 3 State poll settles State=1 BEFORE PumpMessages() runs;
            // subsequent pump MUST still deliver ConnectComplete(7) exactly once!
            AdoConnectionObject cnRace = CreateAdoConnection();
            using var sinkRace = new RecordingEventSink(IidConnectionEvents);
            (nint cpRace, uint cookieRace) = AdviseManagedSink(cnRace, IidConnectionEvents, sinkRace);
            try
            {
                ConfigureAceDataSource(cnRace, path);
                Ok(Method(cnRace, "Open", null, null, null, AdAsyncConnect));
                WaitUntil(() => Int32Value(Ok(Get(cnRace, "State"))) == 1, pump: false, timeoutMs: 5000);
                Assert.Equal(1, Int32Value(Ok(Get(cnRace, "State"))));
                Assert.DoesNotContain(sinkRace.Calls, c => c.DispId == AdoEvents.DispIdConnectComplete);

                PumpMessages(timeoutMs: 2000, stopWhen: () => sinkRace.Calls.Any(c => c.DispId == AdoEvents.DispIdConnectComplete));
                RecordedCall ccRace = Assert.Single(sinkRace.Calls, c => c.DispId == AdoEvents.DispIdConnectComplete);
                Assert.Equal(staTid, ccRace.ThreadId);
                Assert.Equal(AdoEventStatus.Ok, ccRace.Args[1].Value);
                Ok(Method(cnRace, "Close"));
            }
            finally
            {
                UnadviseManagedSink(cpRace, cookieRace);
            }

            // 3b. Absent file (c3bad, seq 69-73): ConnectComplete(7) fires with non-null pError & adStatus=2 during
            // pumped wait, AND subsequent State read STILL throws 0x80004005 (5003024) once while Errors.Count == 1!
            AdoConnectionObject cnBad = CreateAdoConnection();
            using var sinkBad = new RecordingEventSink(IidConnectionEvents);
            (nint cpBad, uint cookieBad) = AdviseManagedSink(cnBad, IidConnectionEvents, sinkBad);
            try
            {
                ConfigureAceDataSource(cnBad, missingPath);
                Ok(Method(cnBad, "Open", null, null, null, AdAsyncConnect));
                PumpMessages(timeoutMs: 5000, stopWhen: () => sinkBad.Calls.Any(c => c.DispId == AdoEvents.DispIdConnectComplete));

                RecordedCall ccBad = Assert.Single(sinkBad.Calls, c => c.DispId == AdoEvents.DispIdConnectComplete);
                Assert.Equal(staTid, ccBad.ThreadId);
                Assert.Equal(VarType.Unknown, ccBad.Args[0].BaseVarType);
                Assert.NotEqual((nint)0, ccBad.Args[0].Value);
                Assert.True(ccBad.Args[1].IsByRef);
                Assert.Equal(AdoEventStatus.ErrorsOccurred, ccBad.Args[1].Value);

                Failure stateFail = Fail(Get(cnBad, "State"));
                Assert.Equal(AdoObject.HResultFail, stateFail.Scode);
                Assert.Equal(5003024, stateFail.HelpContext);

                AdoErrorsObject errs = Recover<AdoErrorsObject>(Ok(Get(cnBad, "Errors")));
                Assert.Equal(1, Int32Value(Ok(Get(errs, "Count"))));
                Assert.Equal(0, Int32Value(Ok(Get(cnBad, "State"))));
            }
            finally
            {
                UnadviseManagedSink(cpBad, cookieBad);
            }
        });

        Assert.Equal(baselineWindows, StaEventDispatcher.ActiveWindowCountForTest);
    }

    [Fact]
    public void P03_AsyncExecuteSelect_Cancel_And_AsyncFetch_NonPump_Vs_Pumped()
    {
        string path = TempPath(".accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = CreateDaoDatabase(path, options: DbVersion120, engine: eng);
        Ok(Method(db, "Execute", "CREATE TABLE Items (ID LONG CONSTRAINT PK_Items PRIMARY KEY, V LONG)", 128));
        for (int i = 1; i <= 40; i++)
        {
            Ok(Method(db, "Execute", $"INSERT INTO Items VALUES ({i}, {i * 10})", 128));
        }
        Ok(Method(db, "Close"));

        int baselineWindows = StaEventDispatcher.ActiveWindowCountForTest;

        // Control 1 (non-pumping STA; evidence/r-ado-async-pumped/async-execute-nonpump-sta-accdb 938aa30921.a1):
        // ZERO async ExecuteComplete(5), ZERO FetchProgress(18), ZERO FetchComplete(19).
        RunOnStaThread(staTid =>
        {
            AdoConnectionObject cn = OpenAdoAce(path);
            using var cnSink = new RecordingEventSink(IidConnectionEvents);
            (nint cpCn, uint cCn) = AdviseManagedSink(cn, IidConnectionEvents, cnSink);
            try
            {
                AdoRecordsetObject rsSel = Recover<AdoRecordsetObject>(Ok(Method(cn, "Execute", "SELECT ID, V FROM Items ORDER BY ID", Missing(), AdAsyncExecuteSelect)));
                WaitUntil(() => Int32Value(Ok(Get(cn, "State"))) == 1, pump: false, timeoutMs: 5000);
                Assert.Equal([AdoEvents.DispIdWillExecute], cnSink.Calls.Select(c => c.DispId).ToArray());
                Ok(Method(rsSel, "Close"));

                // Non-pumping Cancel() mid-execute: ZERO ExecuteComplete(5).
                cnSink.Calls.Clear();
                AdoRecordsetObject rsCancel;
                using (AdoAsyncTestHooks.PauseScope gate = AdoAsyncTestHooks.PauseAsyncCompletion())
                {
                    rsCancel = Recover<AdoRecordsetObject>(Ok(Method(cn, "Execute", "SELECT ID, V FROM Items ORDER BY ID", Missing(), AdAsyncExecuteSelect)));
                    Assert.Equal(5, Int32Value(Ok(Get(cn, "State"))));
                    Ok(Method(cn, "Cancel"));
                    gate.Release();
                }
                Assert.Equal([AdoEvents.DispIdWillExecute], cnSink.Calls.Select(c => c.DispId).ToArray());
                Ok(Method(rsCancel, "Close"));

                // Non-pumping adAsyncFetch (33) & adAsyncFetchNonBlocking (65): ZERO FetchProgress(18) / FetchComplete(19).
                foreach (int fetchOpt in new[] { AdAsyncFetch, AdAsyncFetchNonBlocking })
                {
                    AdoRecordsetObject rf = CreateAdoRecordset();
                    using var rsSink = new RecordingEventSink(IidRecordsetEvents);
                    (nint cpRs, uint cRs) = AdviseManagedSink(rf, IidRecordsetEvents, rsSink);
                    try
                    {
                        Ok(Put(rf, "CursorLocation", 3));
                        Ok(Method(rf, "Open", "SELECT ID, V FROM Items ORDER BY ID", cn, 3, 1, fetchOpt));
                        Thread.Sleep(50);
                        Assert.DoesNotContain(rsSink.Calls, c => c.DispId is AdoEvents.DispIdFetchProgress or AdoEvents.DispIdFetchComplete);
                        Ok(Method(rf, "Close"));
                    }
                    finally
                    {
                        UnadviseManagedSink(cpRs, cRs);
                    }
                }

                Ok(Method(cn, "Close"));
            }
            finally
            {
                UnadviseManagedSink(cpCn, cCn);
            }
        });

        // Controls 2 & 3 (pumping STA; evidence/r-ado-async-pumped/async-execute-pumped-nopoll-accdb v2.a1 & polled 81b07b43a5.a1):
        RunOnStaThread(staTid =>
        {
            AdoConnectionObject cn = OpenAdoAce(path);
            using var cnSink = new RecordingEventSink(IidConnectionEvents);
            (nint cpCn, uint cCn) = AdviseManagedSink(cn, IidConnectionEvents, cnSink);
            try
            {
                // 1. adAsyncExecute SELECT (17): ExecuteComplete(5) fires on owning STA during pumped wait!
                AdoRecordsetObject rsSel = Recover<AdoRecordsetObject>(Ok(Method(cn, "Execute", "SELECT ID, V FROM Items ORDER BY ID", Missing(), AdAsyncExecuteSelect)));
                PumpMessages(timeoutMs: 5000, stopWhen: () => cnSink.Calls.Any(c => c.DispId == AdoEvents.DispIdExecuteComplete));
                RecordedCall ec = Assert.Single(cnSink.Calls, c => c.DispId == AdoEvents.DispIdExecuteComplete);
                Assert.Equal(staTid, ec.ThreadId);
                Assert.Equal(AdoEventStatus.Ok, ec.Args[2].Value);
                Assert.NotEqual((nint)0, ec.Args[4].Value); // pRecordset
                Assert.Equal(1, Int32Value(Ok(Get(cn, "State"))));
                Assert.Equal(1, Int32Value(Ok(Get(rsSel, "State"))));
                Ok(Method(rsSel, "Close"));

                // 2. adAsyncExecute SELECT + Connection.Cancel() (v2.a1 seq 321-325):
                // ExecuteComplete(5) fires synchronously BEFORE Cancel() returns!
                cnSink.Calls.Clear();
                AdoRecordsetObject rsCancel;
                bool firedDuringCancel = false;
                using (AdoAsyncTestHooks.PauseScope gate = AdoAsyncTestHooks.PauseAsyncCompletion())
                {
                    rsCancel = Recover<AdoRecordsetObject>(Ok(Method(cn, "Execute", "SELECT ID, V FROM Items ORDER BY ID", Missing(), AdAsyncExecuteSelect)));
                    Assert.DoesNotContain(cnSink.Calls, c => c.DispId == AdoEvents.DispIdExecuteComplete);
                    Ok(Method(cn, "Cancel"));
                    firedDuringCancel = cnSink.Calls.Any(c => c.DispId == AdoEvents.DispIdExecuteComplete);
                    gate.Release();
                }
                Assert.True(firedDuringCancel);
                RecordedCall ecCancel = Assert.Single(cnSink.Calls, c => c.DispId == AdoEvents.DispIdExecuteComplete);
                Assert.Equal(staTid, ecCancel.ThreadId);
                Assert.Equal(AdoEventStatus.Ok, ecCancel.Args[2].Value);
                Assert.Equal(1, Int32Value(Ok(Get(rsCancel, "State"))));
                Ok(Method(rsCancel, "Close"));

                // 3. adAsyncFetch (33) & adAsyncFetchNonBlocking (65) on 40-row cursor (v2.a1 seq 37..166 & 183..313):
                // FetchProgress(18) fires at (15,30), (30,45), (40,40), followed by FetchComplete(19) (adStatus=1)!
                foreach (int fetchOpt in new[] { AdAsyncFetch, AdAsyncFetchNonBlocking })
                {
                    AdoRecordsetObject rf = CreateAdoRecordset();
                    using var rsSink = new RecordingEventSink(IidRecordsetEvents);
                    (nint cpRs, uint cRs) = AdviseManagedSink(rf, IidRecordsetEvents, rsSink);
                    try
                    {
                        Ok(Put(rf, "CursorLocation", 3));
                        Ok(Method(rf, "Open", "SELECT ID, V FROM Items ORDER BY ID", cn, 3, 1, fetchOpt));
                        Assert.Equal([AdoEvents.DispIdWillMove, AdoEvents.DispIdMoveComplete], rsSink.Calls.Select(c => c.DispId).ToArray());

                        PumpMessages(timeoutMs: 5000, stopWhen: () => rsSink.Calls.Any(c => c.DispId == AdoEvents.DispIdFetchComplete));

                        RecordedCall[] progressCalls = rsSink.Calls.Where(c => c.DispId == AdoEvents.DispIdFetchProgress).ToArray();
                        Assert.Equal(3, progressCalls.Length);
                        Assert.All(progressCalls, p =>
                        {
                            Assert.Equal(staTid, p.ThreadId);
                            Assert.True(p.Args[2].IsByRef);
                            Assert.Equal(AdoEventStatus.Ok, p.Args[2].Value);
                            Assert.NotEqual((nint)0, p.Args[3].Value);
                        });
                        Assert.Equal((15, 30), ((int)progressCalls[0].Args[0].Value!, (int)progressCalls[0].Args[1].Value!));
                        Assert.Equal((30, 45), ((int)progressCalls[1].Args[0].Value!, (int)progressCalls[1].Args[1].Value!));
                        Assert.Equal((40, 40), ((int)progressCalls[2].Args[0].Value!, (int)progressCalls[2].Args[1].Value!));

                        RecordedCall fc = Assert.Single(rsSink.Calls, c => c.DispId == AdoEvents.DispIdFetchComplete);
                        Assert.Equal(staTid, fc.ThreadId);
                        Assert.Equal((nint)0, fc.Args[0].Value);
                        Assert.True(fc.Args[1].IsByRef);
                        Assert.Equal(AdoEventStatus.Ok, fc.Args[1].Value);
                        Assert.NotEqual((nint)0, fc.Args[2].Value);

                        Assert.Equal(1, Int32Value(Ok(Get(rf, "State"))));
                        Assert.Equal(40, Int32Value(Ok(Get(rf, "RecordCount"))));
                        Ok(Method(rf, "Close"));
                    }
                    finally
                    {
                        UnadviseManagedSink(cpRs, cRs);
                    }
                }

                // 4. Gate 4 Finding #3 (81b07b43a5.a1 seq 46-51): reading RecordCount on adAsyncFetch (33)
                // forces completion before pumping -> pumping delivers ONLY single terminal FetchProgress(40,40) + FetchComplete(19)!
                AdoRecordsetObject rfForced = CreateAdoRecordset();
                using var rsForcedSink = new RecordingEventSink(IidRecordsetEvents);
                (nint cpForced, uint cForced) = AdviseManagedSink(rfForced, IidRecordsetEvents, rsForcedSink);
                try
                {
                    Ok(Put(rfForced, "CursorLocation", 3));
                    Ok(Method(rfForced, "Open", "SELECT ID, V FROM Items ORDER BY ID", cn, 3, 1, AdAsyncFetch));
                    Assert.Equal(40, Int32Value(Ok(Get(rfForced, "RecordCount"))));
                    PumpMessages(timeoutMs: 2000, stopWhen: () => rsForcedSink.Calls.Any(c => c.DispId == AdoEvents.DispIdFetchComplete));
                    RecordedCall singleFp = Assert.Single(rsForcedSink.Calls, c => c.DispId == AdoEvents.DispIdFetchProgress);
                    Assert.Equal((40, 40), ((int)singleFp.Args[0].Value!, (int)singleFp.Args[1].Value!));
                    Assert.Single(rsForcedSink.Calls, c => c.DispId == AdoEvents.DispIdFetchComplete);
                    Ok(Method(rfForced, "Close"));
                }
                finally
                {
                    UnadviseManagedSink(cpForced, cForced);
                }

                // 5. Gate 4 Finding #4: Recordset.Open(..., adCmdTable|adAsyncExecute = 18) with ONLY RecordsetEvents
                // advised (no ConnectionEvents sink) still delivers WillMove/MoveComplete on a pumping STA!
                AdoConnectionObject cnNoSink = OpenAdoAce(path);
                AdoRecordsetObject rfOnlyRsSink = CreateAdoRecordset();
                using var onlyRsSink = new RecordingEventSink(IidRecordsetEvents);
                (nint cpOnlyRs, uint cOnlyRs) = AdviseManagedSink(rfOnlyRsSink, IidRecordsetEvents, onlyRsSink);
                try
                {
                    Ok(Put(rfOnlyRsSink, "CursorLocation", 3));
                    Ok(Method(rfOnlyRsSink, "Open", "Items", cnNoSink, 3, 1, 18)); // adCmdTable (2) | adAsyncExecute (16)
                    PumpMessages(timeoutMs: 5000, stopWhen: () => onlyRsSink.Calls.Any(c => c.DispId == AdoEvents.DispIdMoveComplete));
                    Assert.Contains(onlyRsSink.Calls, c => c.DispId == AdoEvents.DispIdWillMove && c.ThreadId == staTid);
                    Assert.Contains(onlyRsSink.Calls, c => c.DispId == AdoEvents.DispIdMoveComplete && c.ThreadId == staTid);
                    Ok(Method(rfOnlyRsSink, "Close"));
                    Ok(Method(cnNoSink, "Close"));
                }
                finally
                {
                    UnadviseManagedSink(cpOnlyRs, cOnlyRs);
                }

                // 6. Close() before pumping suppresses queued FetchProgress/FetchComplete and leaks zero HWNDs!
                AdoRecordsetObject rfClosed = CreateAdoRecordset();
                using var rsClosedSink = new RecordingEventSink(IidRecordsetEvents);
                (nint cpClosed, uint cClosed) = AdviseManagedSink(rfClosed, IidRecordsetEvents, rsClosedSink);
                try
                {
                    Ok(Put(rfClosed, "CursorLocation", 3));
                    Ok(Method(rfClosed, "Open", "SELECT ID, V FROM Items ORDER BY ID", cn, 3, 1, AdAsyncFetch));
                    Ok(Method(rfClosed, "Close"));
                    PumpMessages(timeoutMs: 100);
                    Assert.DoesNotContain(rsClosedSink.Calls, c => c.DispId is AdoEvents.DispIdFetchProgress or AdoEvents.DispIdFetchComplete);
                }
                finally
                {
                    UnadviseManagedSink(cpClosed, cClosed);
                }

                Ok(Method(cn, "Close"));
            }
            finally
            {
                UnadviseManagedSink(cpCn, cCn);
            }
        });

        Assert.Equal(baselineWindows, StaEventDispatcher.ActiveWindowCountForTest);
    }

    [Fact]
    public void P03_AsyncActionLockWait_And_Cancel_NonPump_Vs_Pumped()
    {
        string path = TempPath(".accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = CreateDaoDatabase(path, options: DbVersion120, engine: eng);
        Ok(Method(db, "Execute", "CREATE TABLE K (ID LONG CONSTRAINT PK_K PRIMARY KEY, L LONG)", 128));
        Ok(Method(db, "Execute", "INSERT INTO K VALUES (1, 10)", 128));
        ulong dataPage = FindFirstDataPage(db, "K");
        Ok(Method(db, "Close"));

        int baselineWindows = StaEventDispatcher.ActiveWindowCountForTest;

        // Control 1 (non-pumping STA; evidence/r-ado-async-pumped/async-lock-wait-cancel-nonpump-accdb 85f1d7a740.a1):
        // Locked Cancel() and unlocked completion fire ZERO ExecuteComplete(5).
        RunOnStaThread(staTid =>
        {
            AdoConnectionObject cn = OpenAdoAce(path);
            using var sink = new RecordingEventSink(IidConnectionEvents);
            (nint cp, uint cookie) = AdviseManagedSink(cn, IidConnectionEvents, sink);
            try
            {
                using (LockFile peer = LockFile.Join(path, Environment.MachineName, "admin", out _)!)
                {
                    LockReceipt pageLock = peer.File.Lock(LockFile.PageLockOffset(dataPage), LockFile.PageLockLength, exclusive: true, failImmediately: true);
                    Assert.Equal(LockOutcome.Granted, pageLock.Outcome);
                    try
                    {
                        Ok(Method(cn, "Execute", "UPDATE K SET L = L + 10 WHERE ID = 1", Missing(), AdAsyncExecuteNoRecords));
                        Assert.Equal(5, Int32Value(Ok(Get(cn, "State"))));
                        Thread.Sleep(100);
                        Ok(Method(cn, "Cancel"));
                        Assert.Equal(1, Int32Value(Ok(Get(cn, "State"))));
                        Assert.Equal([AdoEvents.DispIdWillExecute], sink.Calls.Select(c => c.DispId).ToArray());
                    }
                    finally
                    {
                        peer.File.Unlock(pageLock);
                    }
                }

                sink.Calls.Clear();
                Ok(Method(cn, "Execute", "UPDATE K SET L = L + 1 WHERE ID = 1", Missing(), AdAsyncExecuteNoRecords));
                WaitUntil(() => Int32Value(Ok(Get(cn, "State"))) == 1, pump: false, timeoutMs: 5000);
                Assert.Equal([AdoEvents.DispIdWillExecute], sink.Calls.Select(c => c.DispId).ToArray());

                Ok(Method(cn, "Close"));
            }
            finally
            {
                UnadviseManagedSink(cp, cookie);
            }
        });

        // Controls 2 & 3 (pumping STA; evidence/r-ado-async-pumped/async-lock-wait-cancel-pumped-nopoll-accdb c18b1393d4.a1
        // & polled 325b7b8ef3.a1):
        RunOnStaThread(staTid =>
        {
            AdoConnectionObject cn = OpenAdoAce(path);
            using var sink = new RecordingEventSink(IidConnectionEvents);
            (nint cp, uint cookie) = AdviseManagedSink(cn, IidConnectionEvents, sink);
            try
            {
                using (LockFile peer = LockFile.Join(path, Environment.MachineName, "admin", out _)!)
                {
                    LockReceipt pageLock = peer.File.Lock(LockFile.PageLockOffset(dataPage), LockFile.PageLockLength, exclusive: true, failImmediately: true);
                    Assert.Equal(LockOutcome.Granted, pageLock.Outcome);
                    try
                    {
                        // 1. Locked UPDATE times out after ~2.15 s -> ExecuteComplete(5) (adStatus=2, pError!=null)
                        // fires during pumped wait, AND subsequent cn.State STILL throws 0x80004005 (5003218) once!
                        Ok(Method(cn, "Execute", "UPDATE K SET L = L + 10 WHERE ID = 1", Missing(), AdAsyncExecuteNoRecords));
                        PumpMessages(timeoutMs: 6000, stopWhen: () => sink.Calls.Any(c => c.DispId == AdoEvents.DispIdExecuteComplete));

                        RecordedCall ecTimeout = Assert.Single(sink.Calls, c => c.DispId == AdoEvents.DispIdExecuteComplete);
                        Assert.Equal(staTid, ecTimeout.ThreadId);
                        Assert.Equal(0L, ecTimeout.Args[0].Value);
                        Assert.NotEqual((nint)0, ecTimeout.Args[1].Value); // pError
                        Assert.Equal(AdoEventStatus.ErrorsOccurred, ecTimeout.Args[2].Value);

                        Failure stateFail = Fail(Get(cn, "State"));
                        Assert.Equal(AdoObject.HResultFail, stateFail.Scode);
                        Assert.Equal(5003218, stateFail.HelpContext);

                        // 2. Locked UPDATE + Connection.Cancel() (c18b1393d4.a1 seq 31-37):
                        // ExecuteComplete(5) (adStatus=2, pError!=null) fires synchronously BEFORE Cancel() returns,
                        // Connection.Errors stays empty, and State == 1!
                        sink.Calls.Clear();
                        Ok(Method(cn, "Execute", "UPDATE K SET L = L + 10 WHERE ID = 1", Missing(), AdAsyncExecuteNoRecords));
                        PumpMessages(timeoutMs: 120);
                        Assert.DoesNotContain(sink.Calls, c => c.DispId == AdoEvents.DispIdExecuteComplete);
                        Ok(Method(cn, "Cancel"));

                        RecordedCall ecCancel = Assert.Single(sink.Calls, c => c.DispId == AdoEvents.DispIdExecuteComplete);
                        Assert.Equal(staTid, ecCancel.ThreadId);
                        Assert.NotEqual((nint)0, ecCancel.Args[1].Value);
                        Assert.Equal(AdoEventStatus.ErrorsOccurred, ecCancel.Args[2].Value);
                        Assert.Equal(1, Int32Value(Ok(Get(cn, "State"))));
                        AdoErrorsObject errs = Recover<AdoErrorsObject>(Ok(Get(cn, "Errors")));
                        Assert.Equal(0, Int32Value(Ok(Get(errs, "Count"))));
                    }
                    finally
                    {
                        peer.File.Unlock(pageLock);
                    }
                }

                // 3. Unlocked UPDATE (c18b1393d4.a1 seq 41-45): ExecuteComplete(5) (RecordsAffected=1, adStatus=1, pError=null) on STA!
                sink.Calls.Clear();
                Ok(Method(cn, "Execute", "UPDATE K SET L = L + 5 WHERE ID = 1", Missing(), AdAsyncExecuteNoRecords));
                PumpMessages(timeoutMs: 5000, stopWhen: () => sink.Calls.Any(c => c.DispId == AdoEvents.DispIdExecuteComplete));

                RecordedCall ecOk = Assert.Single(sink.Calls, c => c.DispId == AdoEvents.DispIdExecuteComplete);
                Assert.Equal(staTid, ecOk.ThreadId);
                Assert.Equal(1L, ecOk.Args[0].Value);
                Assert.Equal((nint)0, ecOk.Args[1].Value);
                Assert.Equal(AdoEventStatus.Ok, ecOk.Args[2].Value);
                Assert.Equal(1, Int32Value(Ok(Get(cn, "State"))));

                Ok(Method(cn, "Close"));
            }
            finally
            {
                UnadviseManagedSink(cp, cookie);
            }
        });

        Assert.Equal(baselineWindows, StaEventDispatcher.ActiveWindowCountForTest);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private void ConfigureAceDataSource(AdoConnectionObject cn, string path)
    {
        Ok(Put(cn, "Provider", AceProvider));
        DispatchObject props = Recover<DispatchObject>(Ok(Get(cn, "Properties")));
        DispatchObject ds = Recover<DispatchObject>(Ok(Get(props, "Item", "Data Source")));
        Ok(Put(ds, "Value", path));
    }

    private AdoConnectionObject OpenAdoAce(string path)
    {
        AdoConnectionObject cn = CreateAdoConnection();
        ConfigureAceDataSource(cn, path);
        Ok(Method(cn, "Open"));
        return cn;
    }

    private static ulong FindFirstDataPage(DatabaseObject db, string tableName)
    {
        var table = db.Sql.Table(tableName)!;
        using var cursor = db.Sql.OpenCursor(table, out _)!;
        Assert.Equal(MoveOutcome.Moved, cursor.MoveFirst());
        return cursor.CurrentRow!.Value.Page;
    }

    private static (nint Cp, uint Cookie) AdviseManagedSink(ComObject source, Guid eventIid, RecordingEventSink sink)
    {
        nint unk = source.Head(0);
        Guid cpcIid = ComIids.IConnectionPointContainer;
        nint cpc = 0;
        Assert.Equal(0, ((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)unk)[0])(unk, &cpcIid, &cpc));
        try
        {
            Guid iid = eventIid;
            nint cp = 0;
            uint cookie = 0;
            Assert.Equal(0, ((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)cpc)[4])(cpc, &iid, &cp));
            Assert.Equal(0, ((delegate* unmanaged<nint, nint, uint*, int>)(*(nint**)cp)[5])(cp, sink.Pointer, &cookie));
            return (cp, cookie);
        }
        finally
        {
            _ = ((delegate* unmanaged<nint, uint>)(*(nint**)cpc)[2])(cpc);
        }
    }

    private static void UnadviseManagedSink(nint cp, uint cookie)
    {
        _ = ((delegate* unmanaged<nint, uint, int>)(*(nint**)cp)[6])(cp, cookie);
        _ = ((delegate* unmanaged<nint, uint>)(*(nint**)cp)[2])(cp);
    }

    private static void RunOnStaThread(Action<uint> body)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                body(GetCurrentThreadId());
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        if (OperatingSystem.IsWindows())
        {
            thread.SetApartmentState(ApartmentState.STA);
        }
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "STA worker thread timed out.");
        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    private static void WaitUntil(Func<bool> predicate, bool pump, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (!predicate() && sw.ElapsedMilliseconds < timeoutMs)
        {
            if (pump)
            {
                PumpMessages(timeoutMs: 25, stopWhen: predicate);
            }
            else
            {
                Thread.Sleep(15);
            }
        }
    }

    private static void PumpMessages(int timeoutMs, Func<bool>? stopWhen = null)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (stopWhen?.Invoke() == true)
            {
                return;
            }
            while (PeekMessageW(out WinMsg msg, 0, 0, 0, PmRemove))
            {
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
                if (stopWhen?.Invoke() == true)
                {
                    return;
                }
            }
            int remaining = (int)Math.Clamp(timeoutMs - sw.ElapsedMilliseconds, 1, 25);
            _ = MsgWaitForMultipleObjectsEx(0, 0, (uint)remaining, QsAllInput, MwmoInputAvailable);
        }
    }

    private static object? InvokeComMethod(object target, string name, params object[] args) =>
        target.GetType().InvokeMember(name, BindingFlags.InvokeMethod, null, target, args, CultureInfo.InvariantCulture);

    private static object? GetComProperty(object target, string name, params object[] args) =>
        target.GetType().InvokeMember(name, BindingFlags.GetProperty, null, target, args, CultureInfo.InvariantCulture);

    private const uint PmRemove = 0x0001;
    private const uint QsAllInput = 0x04FF;
    private const uint MwmoInputAvailable = 0x0004;

    [StructLayout(LayoutKind.Sequential)]
    private struct WinMsg
    {
        public nint hwnd;
        public uint message;
        public nuint wParam;
        public nint lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessageW(out WinMsg lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref WinMsg lpMsg);

    [DllImport("user32.dll")]
    private static extern nint DispatchMessageW(ref WinMsg lpMsg);

    [DllImport("user32.dll")]
    private static extern uint MsgWaitForMultipleObjectsEx(uint nCount, nint pHandles, uint dwMilliseconds, uint dwWakeMask, uint dwFlags);
}
