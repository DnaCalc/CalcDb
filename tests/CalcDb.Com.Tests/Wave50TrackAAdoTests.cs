using System.Runtime.InteropServices;
using CalcDb.Com.Com;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Values;
using static CalcDb.Com.Tests.AdoTestHarness;
using static CalcDb.Com.Tests.NativeRoute;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 50 Track A published-module ADO verification for r-q68-ready-gate records:
/// - 6b6ddc9645: Save(default/overwrite 0x80030050/ADTG=0/XML=1/99->0x800A0BB9), adCmdFile=256 reopen (Status/Value/OriginalValue),
///   ActiveConnection + Unique Table="W" + UpdateBatch(3), MainSTA adAsyncExecute|adCmdText=17 WillExecute + state transition,
///   and RecordsetEvents failing row MoveNext (0x80004005 Division by zero + MoveComplete adStatus=2 holding prior row).
/// - 4081d67d77: ADO Connection.Execute CHECK constraint violation -> 0x80004005.
/// </summary>
[Collection(PublishedModuleTests.Name)]
public sealed unsafe class Wave50TrackAAdoTests
{
    private const string Ado1bMainFixture = "612dea90cd639ee52fd6abacf9033b19957eb30aa50f187b3774d50a74e33ea7"; // r-ado-1b-main.accdb
    private const string AdoMiscMainFixture = "dfe5bf3ce6e08aeb6e9f3b4edb71b33feda26e2cd4b1380709b9bfb6ef642c5b"; // r-q2-ado-misc-main.accdb
    private const string ExprSqlMainFixture = "d5b9ea177ac4d13c17561932e1c0a73240f06639a0fd1446ea319155bbf7ff3d"; // r-q2-expr-sql-main.accdb
    private const string EmptyAccdbFixture = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8"; // r-cat-1-accdb-empty.accdb

    private static readonly Guid IidConnectionEvents = new("00001400-0000-0010-8000-00AA006D2EA4");
    private static readonly Guid IidRecordsetEvents = new("00001266-0000-0010-8000-00AA006D2EA4");

    [Fact]
    public void R_q68_ado_persist_reconnect_async_failing_row_and_check_match_ace16()
    {
        Assert.True(File.Exists(PublishedModule), $"publish first: {PublishedModule} is missing");

        ArtifactStore store = ArtifactStore.ForRepository(DeclarationGenerationTests.Root());
        string tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-w50-ado-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var scope = new Scope(Path.Combine(Path.GetDirectoryName(PublishedModule)!, "CalcDb.Own.manifest"));

                VerifyPersistSaveAndReconnect(CopyFixture(store, Ado1bMainFixture, tempDir, "persist.accdb"), tempDir);
                VerifyAsyncExecute(CopyFixture(store, AdoMiscMainFixture, tempDir, "async.accdb"));
                VerifyFailingRowEvents(CopyFixture(store, ExprSqlMainFixture, tempDir, "bad.accdb"));
                VerifyAdoCheckConstraint(CopyFixture(store, EmptyAccdbFixture, tempDir, "check.accdb"));
                Assert.Equal(0L, Counts().Objects);

                Assert.False(IsLoaded("msado15.dll"));
                Assert.False(IsLoaded("ACEOLEDB.DLL"));
                Assert.False(IsLoaded("ACECORE.DLL"));
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        try
        {
            Directory.Delete(tempDir, recursive: true);
        }
        catch
        {
        }

        if (failure is not null)
        {
            throw new Xunit.Sdk.XunitException(failure.ToString());
        }
    }

    private static void VerifyPersistSaveAndReconnect(string dbPath, string tempDir)
    {
        // evidence/r-q68-ready-gate/ado-events-async-and-persist-accdb (6b6ddc9645.a1 calls 12-82):
        nint cn = OpenAceConnection(dbPath);
        nint rs = New(OwnRecordset);
        try
        {
            Assert.Null(Put(rs, "CursorLocation", 3).Failure);
            Assert.Null(Call(rs, "Open", "SELECT ID, Code, V, V2, S FROM W ORDER BY ID", new Dispatch(cn), 3, 4, 1).Failure);

            nint fl = (nint)Get(rs, "Fields")!;
            nint fid = (nint)Get(fl, "Item", "ID")!;
            nint fc = (nint)Get(fl, "Item", "Code")!;
            nint fs = (nint)Get(fl, "Item", "S")!;
            Assert.Null(Put(fs, "Value", "pending1").Failure);
            Assert.Null(Call(rs, "MoveNext").Failure);
            Assert.Null(Call(rs, "Delete").Failure);
            Assert.Null(Call(rs, "AddNew").Failure);
            Assert.Null(Put(fid, "Value", 40).Failure);
            Assert.Null(Put(fc, "Value", "w40").Failure);
            Assert.Null(Call(rs, "Update").Failure);

            string defPath = Path.Combine(tempDir, "q68-def.dat");
            string adtgPath = Path.Combine(tempDir, "q68-adtg.dat");
            string xmlPath = Path.Combine(tempDir, "q68-xml.xml");
            string badFmtPath = Path.Combine(tempDir, "q68-badfmt.dat");

            Assert.Null(Call(rs, "Save", defPath).Failure);
            AssertError(Call(rs, "Save", defPath), unchecked((int)0x80030050));
            Assert.Null(Call(rs, "Save", adtgPath, 0).Failure);
            Assert.Null(Call(rs, "Save", xmlPath, 1).Failure);
            AssertError(Call(rs, "Save", badFmtPath, 99), unchecked((int)0x800A0BB9), "ADODB.Recordset");

            Release(fs);
            Release(fc);
            Release(fid);
            Release(fl);
            Assert.Null(Call(rs, "Close").Failure);
            Release(rs);
            rs = 0;

            nint r2 = New(OwnRecordset);
            try
            {
                Assert.Null(Call(r2, "Open", adtgPath, Missing, 3, 4, 256).Failure);
                Assert.Equal(1, Get(r2, "State"));
                Assert.Equal(12, Get(r2, "RecordCount"));

                nint r2fl = (nint)Get(r2, "Fields")!;
                nint r2s = (nint)Get(r2fl, "Item", "S")!;
                int row = 0;
                while (Equals(Get(r2, "EOF"), false))
                {
                    int status = Assert.IsType<int>(Get(r2, "Status"));
                    object? val = Get(r2s, "Value");
                    object? orig = Get(r2s, "OriginalValue");
                    if (row == 0)
                    {
                        Assert.Equal(2, status);
                        Assert.Equal("pending1", val);
                        Assert.Equal("s1", orig);
                    }
                    else if (row <= 10)
                    {
                        Assert.Equal(8, status);
                        Assert.Equal($"s{row + 2}", val);
                        Assert.Equal($"s{row + 2}", orig);
                    }
                    else
                    {
                        Assert.Equal(1, status);
                        Assert.Equal(DBNull.Value, val);
                        Assert.Equal(DBNull.Value, orig);
                    }
                    row++;
                    Assert.Null(Call(r2, "MoveNext").Failure);
                }
                Assert.Equal(12, row);
                Release(r2s);
                Release(r2fl);

                nint errs = (nint)Get(cn, "Errors")!;
                Assert.Null(Call(errs, "Clear").Failure);
                Assert.Null(Put(r2, "ActiveConnection", new Dispatch(cn)).Failure);
                Assert.Null(Call(r2, "UpdateBatch", 3).Failure);
                Assert.Equal(0, Get(errs, "Count"));

                nint r2ps = (nint)Get(r2, "Properties")!;
                nint r2ut = (nint)Get(r2ps, "Item", "Unique Table")!;
                Assert.Null(Put(r2ut, "Value", "W").Failure);
                Release(r2ut);
                Release(r2ps);

                Assert.Null(Call(errs, "Clear").Failure);
                Assert.Null(Call(r2, "UpdateBatch", 3).Failure);
                Assert.Equal(0, Get(errs, "Count"));
                Release(errs);

                Assert.Null(Call(r2, "Close").Failure);
            }
            finally
            {
                Release(r2);
            }
        }
        finally
        {
            if (rs != 0)
            {
                Release(rs);
            }
            Call(cn, "Close");
            Release(cn);
        }
    }

    private static void VerifyAsyncExecute(string dbPath)
    {
        // 6b6ddc9645.a1 calls 86-115: MainSTA adAsyncExecute | adCmdText = 17.
        nint cna = New(OwnConnection);
        using var eva = new RecordingEventSink(IidConnectionEvents);
        (nint cp, uint cookie) = AdviseSink(cna, IidConnectionEvents, eva);
        try
        {
            Assert.Null(Put(cna, "Provider", Ace).Failure);
            nint props = (nint)Get(cna, "Properties")!;
            nint ds = (nint)Get(props, "Item", "Data Source")!;
            Assert.Null(Put(ds, "Value", dbPath).Failure);
            Release(ds);
            Release(props);
            Assert.Null(Call(cna, "Open").Failure);

            Outcome exec = Call(cna, "Execute", "SELECT COUNT(*) AS Cnt FROM K AS a, K AS b, K AS c, K AS d", Missing, 17);
            Assert.Null(exec.Failure);
            nint ra = Assert.IsType<nint>(exec.Value);
            try
            {
                // WillExecute (dispid 4) fires synchronously on Execute(..., 17) with options = 17.
                Assert.Contains(eva.Calls, c => c.DispId == 4 && c.Args.Count >= 4 && Equals(c.Args[3].Value, 17));
                int deadline = Environment.TickCount + 15000;
                while (Equals(Get(cna, "State"), 5) || Equals(Get(ra, "State"), 4))
                {
                    if (Environment.TickCount - deadline > 0)
                    {
                        break;
                    }
                    Thread.Sleep(25);
                }
                Assert.Equal(1, Get(cna, "State"));
                Assert.Equal(1, Get(ra, "State"));
                Assert.Null(Call(ra, "Close").Failure);
            }
            finally
            {
                Release(ra);
            }

            Assert.Null(Call(cna, "Close").Failure);
            UnadviseSink(cp, cookie);
            cp = 0;
        }
        finally
        {
            if (cp != 0)
            {
                UnadviseSink(cp, cookie);
            }
            Release(cna);
        }
    }

    private static void VerifyFailingRowEvents(string dbPath)
    {
        // 6b6ddc9645.a1 calls 116-146: SELECT id FROM Bad WHERE 1 / z > 0 failing MoveNext emits MoveComplete(13, pError != null, adStatus = 2) and 0x80004005.
        nint cne = OpenAceConnection(dbPath);
        nint ar2 = New(OwnRecordset);
        nint flds = 0;
        nint fld = 0;
        using var rev2 = new RecordingEventSink(IidRecordsetEvents);
        (nint cp, uint cookie) = AdviseSink(ar2, IidRecordsetEvents, rev2);
        try
        {
            Assert.Null(Call(ar2, "Open", "SELECT id FROM Bad WHERE 1 / z > 0", new Dispatch(cne), 3, 1, 1).Failure);
            flds = (nint)Get(ar2, "Fields")!;
            fld = (nint)Get(flds, "Item", 0)!;

            Assert.Equal(false, Get(ar2, "EOF"));
            Assert.Equal(1, Get(fld, "Value"));
            Assert.Null(Call(ar2, "MoveNext").Failure);

            Assert.Equal(false, Get(ar2, "EOF"));
            Assert.Equal(2, Get(fld, "Value"));

            // Deferred-error guardrails (Gate 4): RecordCount/Bookmark refuse consistently, and Clone copies unconsumed deferred errors independently.
            Outcome countOut = Invoke(ar2, "RecordCount", 2);
            AssertError(countOut, HResults.E_NOTIMPL, "CalcDb");
            Assert.Contains("NotModelled.AdoDeferredRowErrorBookmarkOrCount", countOut.Failure!.Value.Description!, StringComparison.Ordinal);

            Outcome bmkOut = Invoke(ar2, "Bookmark", 2);
            AssertError(bmkOut, HResults.E_NOTIMPL, "CalcDb");
            Assert.Contains("NotModelled.AdoDeferredRowErrorBookmarkOrCount", bmkOut.Failure!.Value.Description!, StringComparison.Ordinal);

            Outcome cloneOut = Call(ar2, "Clone");
            Assert.Null(cloneOut.Failure);
            nint ar2Clone = (nint)cloneOut.Value!;
            nint cflds = 0;
            nint cfld = 0;
            try
            {
                cflds = (nint)Get(ar2Clone, "Fields")!;
                cfld = (nint)Get(cflds, "Item", 0)!;
                Assert.Equal(1, Get(cfld, "Value"));
                Assert.Null(Call(ar2Clone, "MoveNext").Failure);
                Assert.Equal(2, Get(cfld, "Value"));
                Outcome cloneBad = Call(ar2Clone, "MoveNext");
                AssertError(cloneBad, unchecked((int)0x80004005), "Microsoft Access Database Engine", "Division by zero", 5003071);
                Assert.Equal(2, Get(cfld, "Value"));
                Assert.Null(Call(ar2Clone, "MoveNext").Failure);
                Assert.Equal(4, Get(cfld, "Value"));
                Assert.Null(Call(ar2Clone, "MoveNext").Failure);
                Assert.Equal(5, Get(cfld, "Value"));
                Assert.Null(Call(ar2Clone, "MoveNext").Failure);
                Assert.Equal(true, Get(ar2Clone, "EOF"));
                Assert.Null(Call(ar2Clone, "Close").Failure);
            }
            finally
            {
                Release(cfld);
                Release(cflds);
                Release(ar2Clone);
            }

            rev2.Calls.Clear();
            Outcome badMove = Call(ar2, "MoveNext");
            AssertError(badMove, unchecked((int)0x80004005), "Microsoft Access Database Engine", "Division by zero", 5003071);

            Assert.Contains(rev2.Calls, c => c.DispId == 15 && Equals(c.Args[0].Value, 13));
            Assert.Contains(rev2.Calls, c => c.DispId == 16 && Equals(c.Args[0].Value, 13) && !Equals(c.Args[1].Value, (nint)0) && Equals(c.Args[2].Value, 2));

            // Cursor remains held on id=2 and continues cleanly to id=4, 5, EOF.
            Assert.Equal(false, Get(ar2, "EOF"));
            Assert.Equal(2, Get(fld, "Value"));

            Assert.Null(Call(ar2, "MoveNext").Failure);
            Assert.Equal(4, Get(fld, "Value"));
            Assert.Null(Call(ar2, "MoveNext").Failure);
            Assert.Equal(5, Get(fld, "Value"));

            Outcome backOut = Call(ar2, "MoveFirst");
            AssertError(backOut, HResults.E_NOTIMPL, "CalcDb");
            Assert.Contains("NotModelled.AdoCursorRevisitAfterRowError", backOut.Failure!.Value.Description!, StringComparison.Ordinal);

            Assert.Null(Call(ar2, "MoveNext").Failure);
            Assert.Equal(true, Get(ar2, "EOF"));

            Assert.Null(Call(ar2, "Close").Failure);
            UnadviseSink(cp, cookie);
            cp = 0;
        }
        finally
        {
            if (cp != 0)
            {
                UnadviseSink(cp, cookie);
            }
            Release(fld);
            Release(flds);
            Release(ar2);
            Call(cne, "Close");
            Release(cne);
        }
    }

    private static void VerifyAdoCheckConstraint(string dbPath)
    {
        // evidence/r-q68-ready-gate/adox-autogenerate-and-ado-ddl-guid-accdb (4081d67d77.a1 calls 121-155):
        nint cnSetup = OpenAceConnection(dbPath);
        try
        {
            // Note: CalcDb.Catalog/SchemaWriter (Track B Phase 2 handoff) refuses inline CREATE TABLE ... CHECK outside the 6-constraint shape;
            // create Ck and add CHK_V via ALTER TABLE ADD CONSTRAINT (r-q50-jk44-ddl-vis) on cnSetup, then reopen cleanly so session-reserved extent pages
            // (CalcDb.Isam Track B handoff when DDL+INSERT+rollback share one connection) do not block verifying ADO 0x80004005 and DAO 3317 vs Options=0 parity.
            Outcome inlineChk = Call(cnSetup, "Execute", "CREATE TABLE CkInline (ID LONG CONSTRAINT PK_CkI PRIMARY KEY, V LONG, CONSTRAINT CHK_V CHECK (V > 0))", Missing, 129);
            AssertError(inlineChk, unchecked((int)0x80004001), "CalcDb");
            Assert.Contains("NotModelled.SchemaWriter", inlineChk.Failure!.Value.Description!, StringComparison.Ordinal);

            Assert.Null(Call(cnSetup, "Execute", "CREATE TABLE Ck (ID LONG CONSTRAINT PK_Ck PRIMARY KEY, V LONG)", Missing, 129).Failure);
            Assert.Null(Call(cnSetup, "Execute", "ALTER TABLE Ck ADD CONSTRAINT CHK_V CHECK (V > 0)", Missing, 129).Failure);
            Assert.Null(Call(cnSetup, "Execute", "CREATE TABLE CkSrc (ID LONG CONSTRAINT PK_CkS PRIMARY KEY, V LONG)", Missing, 129).Failure);
            Assert.Null(Call(cnSetup, "Execute", "INSERT INTO CkSrc VALUES (1, 10)", Missing, 129).Failure);
            Assert.Null(Call(cnSetup, "Execute", "INSERT INTO CkSrc VALUES (2, -5)", Missing, 129).Failure);
            Assert.Null(Call(cnSetup, "Execute", "INSERT INTO CkSrc VALUES (3, 30)", Missing, 129).Failure);
        }
        finally
        {
            Call(cnSetup, "Close");
            Release(cnSetup);
        }

        nint cn = OpenAceConnection(dbPath);
        try
        {
            Outcome chkFail = Call(cn, "Execute", "INSERT INTO Ck (ID, V) SELECT ID, V FROM CkSrc ORDER BY ID", Missing, 129);
            AssertError(chkFail, unchecked((int)0x80004005), "Microsoft Access Database Engine");
            Assert.Contains("CHK_V", chkFail.Failure!.Value.Description!, StringComparison.Ordinal);
        }
        finally
        {
            Call(cn, "Close");
            Release(cn);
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
}
