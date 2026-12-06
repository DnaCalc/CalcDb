using System.Runtime.InteropServices;
using CalcDb.Com.Com;
using CalcDb.Foundation;
using CalcDb.Values;
using static CalcDb.Com.Tests.AdoTestHarness;
using static CalcDb.Com.Tests.NativeRoute;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 46 Track A COM activation and ADO event-sink parity tests through published <c>CalcDb.dll</c> under
/// <c>CalcDb.Own.manifest</c>:
/// <list type="bullet">
/// <item><c>r-q2-wire/act-ado-clsctx-iids</c> (<c>d39a26c9a3.a1</c> #2): <c>ADODB.Connection</c> activation and
/// <c>QueryInterface</c> for <c>Connection15_Deprecated</c> (<c>{00000515-0000-0010-8000-00AA006D2EA4}</c>),
/// <c>ISupportErrorInfo</c> support, and <c>CLSCTX_LOCAL_SERVER</c> / wrong-IID refusals.</item>
/// <item><c>evidence/r-q64-ready-gate/dao-ado-event-sinks-and-activation-accdb</c> (<c>deaec11688.a1</c> #1-#16, #69-#154):
/// multi-sink <c>ConnectionEvents</c> (<c>ev1</c> = 11, <c>ev2</c> = 20), <c>Unadvise</c> + reopen via
/// <c>Properties("Data Source")</c>, server keyset <c>RecordsetEvents</c> (<c>evr</c> = 44), and client batch conflict
/// <c>UpdateBatch(3)</c> <c>0x80040E38</c> + <c>Resync(3, 1)</c> (<c>evb</c> = 27).</item>
/// </list>
/// </summary>
[Collection(PublishedModuleTests.Name)]
[Trait("Category", "NativeAot")]
public sealed unsafe class Wave46TrackAComTests
{
    private static readonly Guid OwnDbEngine = new("D44A3A3E-4FD9-4426-A7B7-8351E8421EBF");
    private static readonly Guid OwnConnection = new("B29F5595-8BF1-4AA8-9397-1F2F10F3A101");
    private static readonly Guid OwnRecordset = new("892D19AC-84CA-4F73-8A3E-00B7C066245A");
    private static readonly Guid IidConnection = new("00001550-0000-0010-8000-00AA006D2EA4");
    private static readonly Guid IidConnection15Deprecated = new("00000515-0000-0010-8000-00AA006D2EA4");
    private static readonly Guid IidRecordset = new("00001556-0000-0010-8000-00AA006D2EA4");
    private static readonly Guid IidConnectionEvents = new("00001400-0000-0010-8000-00AA006D2EA4");
    private static readonly Guid IidRecordsetEvents = new("00001266-0000-0010-8000-00AA006D2EA4");
    private static readonly Guid IidISupportErrorInfo = new("DF0B3D60-548F-101B-8E65-08002B2BD119");
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private static readonly int[] ExpectedEv1DispIds = [6, 7, 4, 5, 4, 5, 1, 3, 1, 2, 8];

    [Fact]
    public void R_q2_and_r_q64_ado_connection15_deprecated_activation_and_error_info_match_oracle()
    {
        Assert.True(File.Exists(PublishedModule), $"publish first: dotnet publish src/CalcDb.Com -r win-x64 -c Release -o artifacts/native ({PublishedModule} is missing)");
        RunSta(() =>
        {
            using var scope = new Scope(Path.Combine(Path.GetDirectoryName(PublishedModule)!, "CalcDb.Own.manifest"));

            // d39a26c9a3.a1 #2 & deaec11688.a1 #2: CoCreateInstance ADODB.Connection for Connection15_Deprecated {00000515-...}.
            Assert.Equal(HResults.S_OK, Create(OwnConnection, 0, ClsctxInprocServer, IidConnection15Deprecated, out nint c2));
            try
            {
                Assert.Equal(Path.GetFullPath(PublishedModule), ModuleOf(Vtable(c2)[6]), ignoreCase: true);

                // Controlling identity & QI consistency across _Connection, IDispatch, IUnknown, and Connection15_Deprecated.
                Assert.Equal(HResults.S_OK, QueryInterface(c2, IidIUnknown, out nint unkFromC2));
                Assert.Equal(HResults.S_OK, QueryInterface(c2, IidConnection, out nint connFromC2));
                Assert.Equal(HResults.S_OK, QueryInterface(c2, IidIDispatch, out nint dispFromC2));
                Assert.Equal(unkFromC2, connFromC2);
                Assert.Equal(unkFromC2, dispFromC2);

                // Vtable slot at offset 112 (slot 14) is Connection15_Deprecated::get_Version -> "10.0".
                nint verBstr = 0;
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, nint*, int>)Vtable(c2)[112 / 8])(c2, &verBstr));
                Assert.Equal("10.0", Marshal.PtrToStringBSTR(verBstr));
                Marshal.FreeBSTR(verBstr);

                // ISupportErrorInfo answers S_OK for Connection15_Deprecated too.
                Assert.Equal(HResults.S_OK, QueryInterface(c2, IidISupportErrorInfo, out nint sei));
                Guid depIid = IidConnection15Deprecated;
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, Guid*, int>)Vtable(sei)[3])(sei, &depIid));
                Release(sei);

                // Wrong interface on Connection returns E_NOINTERFACE (0x80004002).
                Assert.Equal(HResults.E_NOINTERFACE, QueryInterface(c2, IidRecordset, out nint badQi));
                Assert.Equal(0, badQi);

                Release(dispFromC2);
                Release(connFromC2);
                Release(unkFromC2);
            }
            finally
            {
                Release(c2);
            }

            // d39a26c9a3.a1 #7-#9 & deaec11688.a1 #7-#9: CLSCTX_LOCAL_SERVER -> 0x80040154, CLSCTX_ALL -> S_OK, wrong IID -> 0x80004002.
            Assert.Equal(RegdbEClassNotReg, Create(OwnConnection, 0, ClsctxLocalServer, IidIDispatch, out nint local));
            Assert.Equal(0, local);
            Assert.Equal(HResults.S_OK, Create(OwnConnection, 0, ClsctxAll, IidIDispatch, out nint ctxAll));
            Assert.Equal("10.0", Get(ctxAll, "Version"));
            Release(ctxAll);
            Assert.Equal(HResults.E_NOINTERFACE, Create(OwnConnection, 0, ClsctxInprocServer, IidRecordset, out nint wrong));
            Assert.Equal(0, wrong);

            // d39a26c9a3.a1 #6 & deaec11688.a1 #6, #11: ADODB.Connection and ADODB.Recordset expose IID_IMarshal (FTM).
            Assert.Equal(HResults.S_OK, Create(OwnConnection, 0, ClsctxInprocServer, IidIMarshal, out nint cnMarshal));
            Assert.NotEqual((nint)0, cnMarshal);
            Assert.Equal(HResults.S_OK, QueryInterface(cnMarshal, IidConnection, out nint cnViaMarshal));
            Assert.NotEqual((nint)0, cnViaMarshal);
            Release(cnViaMarshal);
            Release(cnMarshal);

            Assert.Equal(HResults.S_OK, Create(OwnRecordset, 0, ClsctxInprocServer, IidIMarshal, out nint rsMarshal));
            Assert.NotEqual((nint)0, rsMarshal);
            Assert.Equal(HResults.S_OK, QueryInterface(rsMarshal, IidRecordset, out nint rsViaMarshal));
            Assert.NotEqual((nint)0, rsViaMarshal);
            Release(rsViaMarshal);
            Release(rsMarshal);

            // deaec11688.a1 #15-#16: DAO.DBEngine refuses IMarshal and _Connection with E_NOINTERFACE.
            Assert.Equal(HResults.E_NOINTERFACE, Create(OwnDbEngine, 0, ClsctxInprocServer, IidIMarshal, out nint daoMarshal));
            Assert.Equal(0, daoMarshal);
            Assert.Equal(HResults.E_NOINTERFACE, Create(OwnDbEngine, 0, ClsctxInprocServer, IidConnection, out nint daoConn));
            Assert.Equal(0, daoConn);
        });
    }

    [Fact]
    public void R_q64_dao_ado_event_sinks_multi_sink_lifecycle_edit_and_batch_conflict_match_oracle()
    {
        Assert.True(File.Exists(PublishedModule), $"publish first: dotnet publish src/CalcDb.Com -r win-x64 -c Release -o artifacts/native ({PublishedModule} is missing)");
        string tempDb = CopyFixtureToTemp(EmptyAccdbSha);
        try
        {
            RunSta(() =>
            {
                using var scope = new Scope(Path.Combine(Path.GetDirectoryName(PublishedModule)!, "CalcDb.Own.manifest"));

                nint cn0 = New(OwnConnection);
                try
                {
                    Assert.Null(Put(cn0, "Provider", "Microsoft.ACE.OLEDB.12.0").Failure);
                    Assert.Null(Put(cn0, "Mode", 3).Failure);
                    SetDataSource(cn0, tempDb);
                    Assert.Null(Call(cn0, "Open").Failure);
                    Assert.Null(Call(cn0, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V TEXT(20))", Missing, 129).Failure);
                    Assert.Null(Call(cn0, "Execute", "INSERT INTO T VALUES (1, 'one')", Missing, 129).Failure);
                    Assert.Null(Call(cn0, "Execute", "INSERT INTO T VALUES (2, 'two')", Missing, 129).Failure);
                    Assert.Null(Call(cn0, "Execute", "INSERT INTO T VALUES (3, 'three')", Missing, 129).Failure);
                    Assert.Null(Call(cn0, "Close").Failure);
                }
                finally
                {
                    Release(cn0);
                }
                Assert.Equal(0L, Counts().Objects);

                using var ev1 = new RecordingEventSink(IidConnectionEvents);
                using var ev2 = new RecordingEventSink(IidConnectionEvents);
                using var evr = new RecordingEventSink(IidRecordsetEvents);
                using var evb = new RecordingEventSink(IidRecordsetEvents);

                nint cn = New(OwnConnection);
                (nint cp1, uint cookie1) = AdviseSink(cn, IidConnectionEvents, ev1);
                (nint cp2, uint cookie2) = AdviseSink(cn, IidConnectionEvents, ev2);
                Assert.Equal(1u, cookie1);
                Assert.Equal(2u, cookie2);

                Assert.Null(Put(cn, "Provider", "Microsoft.ACE.OLEDB.12.0").Failure);
                Assert.Null(Put(cn, "Mode", 3).Failure);
                SetDataSource(cn, tempDb);
                Assert.Null(Call(cn, "Open").Failure);

                // Execute action SQL (deaec11688.a1 #79) + failing SELECT (#80) -> ev1 & ev2 both see WillExecute/ExecuteComplete.
                Assert.Null(Call(cn, "Execute", "UPDATE T SET V = V WHERE ID = 1", Missing, 129).Failure);
                Outcome failExec = Call(cn, "Execute", "SELECT * FROM NoSuchTable");
                Assert.Equal(unchecked((int)0x80040E37), failExec.Failure?.Scode);
                nint cne = (nint)Get(cn, "Errors")!;
                Assert.Equal(1, Get(cne, "Count"));
                Release(cne);

                // Transactions + Close (#84-#88) -> ev1 & ev2 receive BeginTransComplete/CommitTransComplete/RollbackTransComplete/Disconnect.
                Assert.Equal(1, Call(cn, "BeginTrans").Value);
                Assert.Null(Call(cn, "CommitTrans").Failure);
                Assert.Equal(1, Call(cn, "BeginTrans").Value);
                Assert.Null(Call(cn, "RollbackTrans").Failure);
                Assert.Null(Call(cn, "Close").Failure);

                // Unadvise ev1 (#89): 11 calls recorded on ev1; reopen via Properties("Data Source") (#90-#95) -> only ev2 sees WillConnect/ConnectComplete.
                UnadviseSink(cp1, cookie1);
                Assert.Equal(11, ev1.Calls.Count);
                Assert.Equal(ExpectedEv1DispIds, ev1.Calls.Select(c => c.DispId));
                Assert.Equal(2, ev1.Calls[5].Args[2].Value); // ExecuteComplete after failing SELECT has adStatusErrorsOccurred (2)
                Assert.NotEqual((nint)0, ev1.Calls[5].Args[1].Value);

                SetDataSource(cn, tempDb);
                Assert.Null(Call(cn, "Open").Failure);
                Assert.Equal(11, ev1.Calls.Count);
                Assert.Equal(13, ev2.Calls.Count); // 11 + WillConnect(6) + ConnectComplete(7)

                // Server keyset RecordsetEvents (#96-#122): Open, MoveNext/Last/First, Move(100), MoveNext 0x800A0BCD, AddNew/Update, CancelUpdate, Delete(1), Requery, Close.
                nint rs = New(OwnRecordset);
                (nint cpr, uint cookier) = AdviseSink(rs, IidRecordsetEvents, evr);
                Assert.Null(Put(rs, "CursorLocation", 2).Failure);
                Assert.Null(Call(rs, "Open", "SELECT ID, V FROM T ORDER BY ID", cn, 1, 3, 1).Failure);
                Assert.Null(Call(rs, "MoveNext").Failure);
                Assert.Null(Call(rs, "MoveLast").Failure);
                Assert.Null(Call(rs, "MoveFirst").Failure);
                Assert.Null(Call(rs, "Move", 100).Failure);
                Outcome eofMove = Call(rs, "MoveNext");
                Assert.Equal(unchecked((int)0x800A0BCD), eofMove.Failure?.Scode);
                Assert.Null(Call(rs, "AddNew").Failure);
                nint rf = (nint)Get(rs, "Fields")!;
                nint rfi = (nint)Get(rf, "Item", "ID")!;
                nint rfv = (nint)Get(rf, "Item", "V")!;
                Assert.Null(Put(rfi, "Value", 4).Failure);
                Assert.Null(Put(rfv, "Value", "four").Failure);
                Assert.Null(Call(rs, "Update").Failure);
                Assert.Null(Call(rs, "MoveFirst").Failure);
                Assert.Null(Put(rfv, "Value", "cancel_me").Failure);
                Assert.Null(Call(rs, "CancelUpdate").Failure);
                Assert.Null(Call(rs, "MoveLast").Failure);
                Assert.Null(Call(rs, "Delete", 1).Failure);
                Assert.Null(Call(rs, "Requery").Failure);
                Release(rfv);
                Release(rfi);
                Release(rf);
                Assert.Null(Call(rs, "Close").Failure);
                UnadviseSink(cpr, cookier);
                Release(rs);
                Assert.Equal(44, evr.Calls.Count);

                // Client batch conflict + Resync + retry UpdateBatch (#124-#154): 27 calls on evb, 20 calls total on ev2.
                nint cn2 = New(OwnConnection);
                Assert.Null(Put(cn2, "Provider", "Microsoft.ACE.OLEDB.12.0").Failure);
                Assert.Null(Put(cn2, "Mode", 3).Failure);
                SetDataSource(cn2, tempDb);
                Assert.Null(Call(cn2, "Open").Failure);

                nint rsb = New(OwnRecordset);
                (nint cpb, uint cookieb) = AdviseSink(rsb, IidRecordsetEvents, evb);
                Assert.Null(Put(rsb, "CursorLocation", 3).Failure);
                Assert.Null(Call(rsb, "Open", "SELECT ID, V FROM T ORDER BY ID", cn, 3, 4, 1).Failure);
                nint rbf = (nint)Get(rsb, "Fields")!;
                nint rbfv = (nint)Get(rbf, "Item", "V")!;
                Assert.Null(Put(rbfv, "Value", "b1").Failure);
                Assert.Null(Call(rsb, "MoveNext").Failure);
                Assert.Null(Put(rbfv, "Value", "b2").Failure);
                Release(rbfv);
                Release(rbf);

                Assert.Null(Call(cn2, "Execute", "UPDATE T SET V = 'other' WHERE ID = 2", Missing, 129).Failure);
                Outcome conflictBatch = Call(rsb, "UpdateBatch", 3);
                Assert.Equal(unchecked((int)0x80040E38), conflictBatch.Failure?.Scode);
                Assert.Null(Call(rsb, "Resync", 3, 1).Failure);
                Assert.Null(Call(rsb, "UpdateBatch", 3).Failure);
                Assert.Null(Call(rsb, "Close").Failure);
                UnadviseSink(cpb, cookieb);
                Release(rsb);
                Assert.Equal(27, evb.Calls.Count);

                Assert.Null(Call(cn2, "Close").Failure);
                Release(cn2);

                Assert.Null(Call(cn, "Close").Failure);
                UnadviseSink(cp2, cookie2);
                Release(cn);
                Assert.Equal(20, ev2.Calls.Count);
                Assert.Equal(0L, Counts().Objects);
            });
        }
        finally
        {
            TryDeleteDb(tempDb);
        }
    }

    private static void SetDataSource(nint cn, string path)
    {
        nint props = (nint)Get(cn, "Properties")!;
        nint item = (nint)Get(props, "Item", "Data Source")!;
        try
        {
            Assert.Null(Put(item, "Value", path).Failure);
        }
        finally
        {
            Release(item);
            Release(props);
        }
    }

    private static (nint Cp, uint Cookie) AdviseSink(nint source, Guid eventIid, RecordingEventSink sink)
    {
        Assert.Equal(0, QueryInterface(source, ComIids.IConnectionPointContainer, out nint cpc));
        try
        {
            Guid iid = eventIid;
            nint cp = 0;
            uint cookie = 0;
            Assert.Equal(0, ((delegate* unmanaged<nint, Guid*, nint*, int>)Vtable(cpc)[4])(cpc, &iid, &cp));
            Assert.Equal(0, ((delegate* unmanaged<nint, nint, uint*, int>)Vtable(cp)[5])(cp, sink.Pointer, &cookie));
            return (cp, cookie);
        }
        finally
        {
            Release(cpc);
        }
    }

    private static void UnadviseSink(nint cp, uint cookie)
    {
        Assert.Equal(0, ((delegate* unmanaged<nint, uint, int>)Vtable(cp)[6])(cp, cookie));
        Release(cp);
    }

    private static void RunSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception e) { failure = e; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            throw new Xunit.Sdk.XunitException(failure.ToString());
        }
    }

    private static string CopyFixtureToTemp(string sha256)
    {
        byte[] bytes = CalcDb.Evidence.ArtifactStore.ForRepository(SqlFixtureRoot()).ReadAll(sha256);
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-w46-{Guid.NewGuid():N}.accdb");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static string SqlFixtureRoot() => DeclarationGenerationTests.Root();

    private static void TryDeleteDb(string path)
    {
        try { if (File.Exists(path)) { File.Delete(path); } } catch { }
        string laccdb = Path.ChangeExtension(path, ".laccdb");
        try { if (File.Exists(laccdb)) { File.Delete(laccdb); } } catch { }
    }
}
