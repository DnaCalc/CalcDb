using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Storage;
using CalcDb.Storage.Windows;
using CalcDb.Values;

using AdoErrorsObject = CalcDb.Com.Ado.AdoErrorsObject;
using AdoFieldObject = CalcDb.Com.Ado.AdoFieldObject;
using AdoFieldsObject = CalcDb.Com.Ado.AdoFieldsObject;
using AdoPropertiesObject = CalcDb.Com.Ado.PropertiesObject;
using AdoPropertyObject = CalcDb.Com.Ado.PropertyObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 199 Track 2 (<c>R-FMT-2</c>, <c>R-SORT-3</c>, <c>R-ADO-1</c>; <c>W-09</c>):
/// <list type="bullet">
///   <item><c>evidence/r-q2-fmt-sort/adox-autogenerate-accdb</c> (<c>683bf498b2.a1</c>) &amp;
///     <c>evidence/r-q74-lab-ready-gate/adox-types-create-views-delete-and-parentcatalog-accdb</c> (<c>8cfe58fbd6.a1</c>):
///     <c>ADOX.Column.Properties</c> dispatches <c>Count</c> on DISPID <c>1610743808</c> (<c>Refresh</c> <c>1610743810</c>)
///     and <c>Property.Name</c>/<c>Type</c>/<c>Attributes</c> on DISPID <c>1</c>/<c>2</c>/<c>3</c> per <see cref="AdoxTypes"/>,
///     while <c>ADODB.Connection.Properties</c> retains <see cref="AdoTypes"/> DISPIDs (<c>1</c>/<c>2</c> and <c>1610743810</c>/<c>1610743811</c>/<c>1610743812</c>).</item>
///   <item><c>evidence/r-sort-3/ado-order-seek-accdb</c> (<c>cc19e0a086.a1</c> calls 30-247):
///     ACCDB server <c>adCmdTableDirect</c> read-only <c>(2, 1, 1, 512)</c> <c>Recordset.Index</c> put and <c>Seek</c>
///     (<c>adSeekFirstEQ=1</c>, <c>adSeekLastEQ=2</c>, <c>adSeekAfterEQ=4</c>) across the full General-Legacy sort-order corpus.</item>
///   <item><c>evidence/r-q2-ado-misc/async-lock-wait-cancel</c> (<c>fbc13f5702.a1</c> calls 14-55):
///     async <c>Connection.Execute</c> (<c>adCmdText | adAsyncExecute | adExecuteNoRecords = 145</c>) waits against an
///     external cross-process <c>.laccdb</c> OS page lock (<c>State=5</c> at 500 ms, timeout <c>0x80004005</c>/<c>3218</c>/<c>-72156238</c>/<c>IID_ICommand</c>
///     at ~2.15 s) and interrupts immediately on <c>Connection.Cancel()</c>.</item>
/// </list>
/// </summary>
[Collection(AdoAsyncHooksSuite.Name)]
public sealed unsafe class Wave199AdoAdoxSeekAsyncLockTests : IDisposable
{
    private const string EmptyAccdbFixture = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8"; // r-cat-1-accdb-empty.accdb
    private const string Sort3CorpusAccdbFixture = "433b610ae464f91cac0b1c0fe1b261b3db57b1e01e0177cd2045591ead422f3a"; // r-sort-3-corpus-accdb.accdb
    private const string Q2AdoMiscMainFixture = "dfe5bf3ce6e08aeb6e9f3b4edb71b33feda26e2cd4b1380709b9bfb6ef642c5b"; // r-q2-ado-misc-main.accdb

    private const int AdOpenKeyset = 1;
    private const int AdLockReadOnly = 1;
    private const int AdCmdTableDirect = 512;
    private const int AdAsyncExecuteNoRecords = 145; // adCmdText (1) | adAsyncExecute (16) | adExecuteNoRecords (128)
    private const int AdSyncNoRecords = 129;         // adCmdText (1) | adExecuteNoRecords (128)

    private sealed class MissingArg;
    private static readonly MissingArg Missing = new();
    private readonly record struct Held(nint Pointer);

    private readonly string _dir = Directory.CreateTempSubdirectory("calcdb-w199-t2-").FullName;
    private readonly List<nint> _cells = [];
    private readonly List<nint> _held = [];
    private readonly Dictionary<ComObject, nint> _ptrs = new(ReferenceEqualityComparer.Instance);
    private readonly HostBinding _binding = new(0xDA0_1992, Standalone: true, 0, 0, 0, 0, 0);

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
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public void AdoxColumnPropertiesUseAdoxDispIdsWhileAdoConnectionPropertiesKeepAdoDispIds()
    {
        // evidence/r-q2-fmt-sort/adox-autogenerate-accdb (683bf498b2.a1 calls 10-56) and
        // evidence/r-q74-lab-ready-gate/adox-types-create-views-delete-and-parentcatalog-accdb (8cfe58fbd6.a1):
        string path = CopyFixture(EmptyAccdbFixture, "adox-dispids.accdb");
        ConnectionObject cn = CreateConnection();
        try
        {
            Ok(Put(cn, "Provider", "Microsoft.ACE.OLEDB.12.0"));
            AdoPropertiesObject cnp = Object<AdoPropertiesObject>(cn, "Properties");
            Assert.Equal(1, GetDispId(cnp, "Count"));
            Assert.Equal(2, GetDispId(cnp, "Refresh"));
            Assert.Equal(0, GetDispId(cnp, "Item"));

            AdoPropertyObject cds = Object<AdoPropertyObject>(cnp, "Item", "Data Source");
            Assert.Equal(0, GetDispId(cds, "Value"));
            Assert.Equal(1610743810, GetDispId(cds, "Name"));
            Assert.Equal(1610743811, GetDispId(cds, "Type"));
            Assert.Equal(1610743812, GetDispId(cds, "Attributes"));

            Ok(Put(cds, "Value", path));
            Ok(Method(cn, "Open", Missing, Missing, Missing, -1));

            AdoxCatalogObject cat = CreateAdoxCatalog();
            Ok(Call(cat, "ActiveConnection", InvokeKind.PropertyPutRef, Hold(cn)));
            DispatchObject tbs = Object<DispatchObject>(cat, "Tables");

            // Unbound Column.Properties (before ParentCatalog is set) also uses AdoxTypes.Properties DISPID 1610743808.
            AdoxTableObject unbound = CreateAdoxTable();
            Ok(Put(unbound, "Name", "AXUnbound"));
            DispatchObject uCols = Object<DispatchObject>(unbound, "Columns");
            Ok(Method(uCols, "Append", "ID", 3));
            DispatchObject uCol = Object<DispatchObject>(uCols, "Item", "ID");
            AdoPropertiesObject uProps = Object<AdoPropertiesObject>(uCol, "Properties");
            Assert.Equal(1610743808, GetDispId(uProps, "Count"));
            Assert.Equal(1610743810, GetDispId(uProps, "Refresh"));
            Assert.Equal(0, Int32Val(Ok(Get(uProps, "Count"))));

            // AX1: ID (adInteger=3), ParentCatalog bound -> 15 properties with ADOX DISPIDs.
            AdoxTableObject t1 = CreateAdoxTable();
            Ok(Put(t1, "Name", "AX1"));
            Ok(Call(t1, "ParentCatalog", InvokeKind.PropertyPutRef, Hold(cat)));
            DispatchObject c1s = Object<DispatchObject>(t1, "Columns");
            Ok(Method(c1s, "Append", "ID", 3));
            DispatchObject c1 = Object<DispatchObject>(c1s, "Item", "ID");
            AdoPropertiesObject c1p = Object<AdoPropertiesObject>(c1, "Properties");

            Assert.Equal(1610743808, GetDispId(c1p, "Count"));
            Assert.Equal(1610743810, GetDispId(c1p, "Refresh"));
            Assert.Equal(0, GetDispId(c1p, "Item"));
            Assert.Equal(15, Int32Val(Ok(Get(c1p, "Count"))));

            string[] expectedPropNames =
            [
                "Autoincrement",
                "Default",
                "Description",
                "Nullable",
                "Fixed Length",
                "Seed",
                "Increment",
                "Jet OLEDB:Column Validation Text",
                "Jet OLEDB:Column Validation Rule",
                "Jet OLEDB:IISAM Not Last Column",
                "Jet OLEDB:AutoGenerate",
                "Jet OLEDB:One BLOB per Page",
                "Jet OLEDB:Compressed UNICODE Strings",
                "Jet OLEDB:Allow Zero Length",
                "Jet OLEDB:Hyperlink",
            ];
            for (int i = 0; i < expectedPropNames.Length; i++)
            {
                AdoPropertyObject prop = Object<AdoPropertyObject>(c1p, "Item", i);
                Assert.Equal(1, GetDispId(prop, "Name"));
                Assert.Equal(2, GetDispId(prop, "Type"));
                Assert.Equal(3, GetDispId(prop, "Attributes"));
                Assert.Equal(0, GetDispId(prop, "Value"));
                Assert.Equal(expectedPropNames[i], TextVal(Ok(Get(prop, "Name"))));
                Assert.Equal(VarType.Empty, VariantVal(Ok(Get(prop, "Value"))).Type);
            }

            AdoPropertyObject c1a = Object<AdoPropertyObject>(c1p, "Item", "Autoincrement");
            Assert.Equal(1, GetDispId(c1a, "Name"));
            Ok(Put(c1a, "Value", true));
            Assert.True(BoolVal(Ok(Get(c1a, "Value"))));
            Ok(Method(tbs, "Append", Hold(t1)));

            // AX2: ID (adInteger=3), G (adGUID=72), Jet OLEDB:AutoGenerate=True.
            AdoxTableObject t2 = CreateAdoxTable();
            Ok(Put(t2, "Name", "AX2"));
            Ok(Call(t2, "ParentCatalog", InvokeKind.PropertyPutRef, Hold(cat)));
            DispatchObject c2s = Object<DispatchObject>(t2, "Columns");
            Ok(Method(c2s, "Append", "ID", 3));
            Ok(Method(c2s, "Append", "G", 72));
            DispatchObject c2g = Object<DispatchObject>(c2s, "Item", "G");
            AdoPropertiesObject c2p = Object<AdoPropertiesObject>(c2g, "Properties");
            Assert.Equal(1610743808, GetDispId(c2p, "Count"));
            Assert.Equal(15, Int32Val(Ok(Get(c2p, "Count"))));
            AdoPropertyObject c2a = Object<AdoPropertyObject>(c2p, "Item", "Jet OLEDB:AutoGenerate");
            Assert.Equal(1, GetDispId(c2a, "Name"));
            Ok(Put(c2a, "Value", true));
            Assert.True(BoolVal(Ok(Get(c2a, "Value"))));
            Ok(Method(tbs, "Append", Hold(t2)));
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }
    }

    [Fact]
    public void AdoTableDirectReadOnlyOrderSeekMatchesRecordedSort3Corpus()
    {
        // evidence/r-sort-3/ado-order-seek-accdb (cc19e0a086.a1 seq 29-247):
        // Replays every sk.Seek(key, 1|2|4) call against r-sort-3-corpus-accdb.accdb and verifies exact EOF + ID.
        string recordPath = Path.Combine(
            DeclarationGenerationTests.Root(),
            "evidence",
            "r-sort-3",
            "ado-order-seek-accdb",
            "r-sort-3.ado-order-seek-accdb.cc19e0a086.a1.json");
        var expectedSeeks = new List<(string Key, int SeekOption, bool ExpectedEof, int? ExpectedId)>();
        using (JsonDocument doc = JsonDocument.Parse(File.ReadAllText(recordPath)))
        {
            JsonElement events = doc.RootElement.GetProperty("capture").GetProperty("events");
            int count = events.GetArrayLength();
            for (int i = 0; i < count; i++)
            {
                JsonElement ev = events[i];
                if (!ev.TryGetProperty("target", out JsonElement t) || t.GetString() != "sk")
                {
                    continue;
                }
                if (!ev.TryGetProperty("member", out JsonElement m) || m.GetString() != "Seek")
                {
                    continue;
                }
                JsonElement args = ev.GetProperty("args");
                string key = args[0].GetProperty("text").GetString() ?? "";
                int seekOpt = int.Parse(args[1].GetProperty("integer").GetString()!, System.Globalization.CultureInfo.InvariantCulture);

                JsonElement eofEv = events[i + 1];
                Assert.Equal("EOF", eofEv.GetProperty("member").GetString());
                bool eof = eofEv.GetProperty("result").GetProperty("integer").GetString() != "0";

                int? id = null;
                if (!eof)
                {
                    JsonElement idEv = events[i + 2];
                    Assert.Equal("skid", idEv.GetProperty("target").GetString());
                    Assert.Equal("Value", idEv.GetProperty("member").GetString());
                    id = int.Parse(idEv.GetProperty("result").GetProperty("integer").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
                }
                expectedSeeks.Add((key, seekOpt, eof, id));
            }
        }

        Assert.True(expectedSeeks.Count >= 70, $"Expected >= 70 recorded Seek calls in cc19e0a086.a1, found {expectedSeeks.Count}.");

        string path = CopyFixture(Sort3CorpusAccdbFixture, "sort3-seek.accdb");
        ConnectionObject cn = OpenAdoAceConnection(path, mode: 1);
        try
        {
            AdoRecordsetObject sk = CreateRecordset();
            Ok(Method(sk, "Open", "T", Hold(cn), AdOpenKeyset, AdLockReadOnly, AdCmdTableDirect));
            // Get("Index") on (2, 1, 1, 512) is not recorded and stays refused.
            Assert.Equal(HResults.E_NOTIMPL, Fail(Get(sk, "Index")).Scode);

            Ok(Put(sk, "Index", "IX_K"));
            AdoFieldsObject skf = Object<AdoFieldsObject>(sk, "Fields");
            AdoFieldObject skid = Object<AdoFieldObject>(skf, "Item", "ID");

            for (int i = 0; i < expectedSeeks.Count; i++)
            {
                (string key, int seekOpt, bool expectedEof, int? expectedId) = expectedSeeks[i];
                Ok(Method(sk, "Seek", key, seekOpt));
                bool actualEof = BoolVal(Ok(Get(sk, "EOF")));
                Assert.True(
                    expectedEof == actualEof,
                    $"Seek[{i}] key='{key}' opt={seekOpt}: expected EOF={expectedEof}, actual EOF={actualEof}.");
                if (!expectedEof)
                {
                    int actualId = Int32Val(Ok(Get(skid, "Value")));
                    Assert.True(
                        expectedId == actualId,
                        $"Seek[{i}] key='{key}' opt={seekOpt}: expected ID={expectedId}, actual ID={actualId}.");
                }
            }

            Ok(Method(sk, "Close"));
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }
    }

    [Fact]
    public void AdoAsyncExecuteUpdateRespectsExternalCrossProcessOsPageLockAndCancel()
    {
        // evidence/r-q2-ado-misc/async-lock-wait-cancel (fbc13f5702.a1 calls 14-55):
        // Participant A opens ADO default (row-level mode active), peer process holds an OS exclusive page lock
        // on table K's data page via .laccdb: async UPDATE keeps State=5 past 500 ms, fails 0x80004005 / SQLState 3218 /
        // NativeError -72156238 / IID_ICommand after ~2.15 s, and a second async UPDATE cancels immediately on Cancel().
        string path = CopyFixture(Q2AdoMiscMainFixture, "async-lock-wait.accdb");
        ConnectionObject cn = OpenAdoAceConnection(path, mode: null);
        try
        {
            Assert.True(cn.OpenSession!.Core.IsDatabaseRowLockModeActive());

            ulong kDataPage = FindRowPage(cn.OpenSession, "K");
            Assert.NotEqual(0UL, kDataPage);

            string machine = Environment.MachineName;
            using (LockFile? extPeer = LockFile.Join(path, machine, "admin", out int? joinErr))
            {
                Assert.NotNull(extPeer);
                Assert.Null(joinErr);
                LockReceipt extLock = extPeer!.File.Lock(LockFile.PageLockOffset(kDataPage), LockFile.PageLockLength, exclusive: true, failImmediately: true);
                Assert.Equal(LockOutcome.Granted, extLock.Outcome);
                try
                {
                    // 1. Async UPDATE blocks against external OS page lock: State=5 immediately and after 500 ms;
                    // after ~2.15 s, polling State surfaces 0x80004005 / 3218 / -72156238 / IID_ICommand.
                    CallResult exec1 = Ok(Method(cn, "Execute", "UPDATE K SET L = L + 10 WHERE ID = 1", Missing, AdAsyncExecuteNoRecords));
                    Assert.Equal(VarType.Dispatch, (VarType)exec1.Scalar.Vt);
                    Assert.Equal(0, exec1.Scalar.Pointer);

                    Assert.Equal(5, Int32Val(Ok(Get(cn, "State"))));
                    Thread.Sleep(500);
                    Assert.Equal(5, Int32Val(Ok(Get(cn, "State"))));

                    AdoErrorsObject errs = Object<AdoErrorsObject>(cn, "Errors");
                    Assert.Equal(0, Int32Val(Ok(Get(errs, "Count"))));

                    Thread.Sleep(2100);
                    Failure lockFail = Fail(Get(cn, "State"));
                    Assert.Equal(AdoObject.HResultFail, lockFail.Scode);
                    Assert.Equal("Microsoft Access Database Engine", lockFail.Source);
                    Assert.Equal("Could not update; currently locked.", lockFail.Description);
                    Assert.Equal(5003218, lockFail.HelpContext);
                    Assert.Equal(AdoObject.IidCommand, lockFail.ErrorInfoIid);

                    Assert.Equal(1, Int32Val(Ok(Get(errs, "Count"))));
                    DispatchObject err0 = Object<DispatchObject>(errs, "Item", 0);
                    Assert.Equal(AdoObject.HResultFail, Int32Val(Ok(Get(err0, "Number"))));
                    Assert.Equal("Could not update; currently locked.", TextVal(Ok(Get(err0, "Description"))));
                    Assert.Equal("Microsoft Access Database Engine", TextVal(Ok(Get(err0, "Source"))));
                    Assert.Equal("3218", TextVal(Ok(Get(err0, "SQLState"))));
                    Assert.Equal(-72156238, Int32Val(Ok(Get(err0, "NativeError"))));
                    Ok(Method(errs, "Clear"));

                    // Once settled, State returns to 1 (adStateOpen).
                    Assert.Equal(1, Int32Val(Ok(Get(cn, "State"))));

                    // 2. Second async UPDATE under the same external lock cancels promptly on Connection.Cancel().
                    Ok(Method(cn, "Execute", "UPDATE K SET L = L + 20 WHERE ID = 1", Missing, AdAsyncExecuteNoRecords));
                    Assert.Equal(5, Int32Val(Ok(Get(cn, "State"))));

                    var cancelSw = Stopwatch.StartNew();
                    Ok(Method(cn, "Cancel"));
                    cancelSw.Stop();
                    Assert.True(cancelSw.ElapsedMilliseconds < 1500, $"Expected prompt Cancel(), took {cancelSw.ElapsedMilliseconds} ms.");
                    Assert.Equal(1, Int32Val(Ok(Get(cn, "State"))));
                    Assert.Equal(0, Int32Val(Ok(Get(errs, "Count"))));
                }
                finally
                {
                    extPeer.File.Unlock(extLock);
                }
            }

            // 3. After external peer releases the lock, synchronous UPDATE succeeds and persists L + 30.
            Ok(Method(cn, "Execute", "UPDATE K SET L = L + 30 WHERE ID = 1", Missing, AdSyncNoRecords));
            AdoErrorsObject errsAfter = Object<AdoErrorsObject>(cn, "Errors");
            Assert.Equal(0, Int32Val(Ok(Get(errsAfter, "Count"))));
            Assert.Equal(1, Int32Val(Ok(Get(cn, "State"))));

            AdoRecordsetObject check = Object<AdoRecordsetObject>(cn, "Execute", "SELECT L FROM K WHERE ID = 1", Missing, -1);
            AdoFieldsObject cf = Object<AdoFieldsObject>(check, "Fields");
            AdoFieldObject cl = Object<AdoFieldObject>(cf, "Item", 0);
            // r-q2-ado-misc-main.accdb K(ID=1) starts at L = 10; timed-out +10 and canceled +20 did not apply, only +30 persisted (40).
            Assert.Equal(40, Int32Val(Ok(Get(cl, "Value"))));
            Ok(Method(check, "Close"));
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }
    }

    private static ulong FindRowPage(AdoOpenSession session, string tableName)
    {
        CalcDb.Format.TableDefinition? table = session.Sql.Table(tableName);
        Assert.NotNull(table);
        using TableCursor? cursor = session.Sql.OpenCursor(table!, out _);
        Assert.NotNull(cursor);
        Assert.Equal(MoveOutcome.Moved, cursor!.MoveFirst());
        Assert.NotNull(cursor.CurrentRow);
        return cursor.CurrentRow!.Value.Page;
    }

    private string CopyFixture(string sha256, string fileName)
    {
        string path = Path.Combine(_dir, fileName);
        File.WriteAllBytes(path, ArtifactStore.ForRepository(DeclarationGenerationTests.Root()).ReadAll(sha256));
        return path;
    }

    private ConnectionObject CreateConnection()
    {
        nint ptr = 0;
        Assert.Equal(0, ConnectionObject.Create(_binding, 0, ComIids.IDispatch, &ptr));
        return Recover<ConnectionObject>(ptr);
    }

    private ConnectionObject OpenAdoAceConnection(string dbPath, int? mode)
    {
        ConnectionObject cn = CreateConnection();
        Ok(Put(cn, "Provider", "Microsoft.ACE.OLEDB.12.0"));
        if (mode is int m)
        {
            Ok(Put(cn, "Mode", m));
        }
        AdoPropertiesObject props = Object<AdoPropertiesObject>(cn, "Properties");
        AdoPropertyObject ds = Object<AdoPropertyObject>(props, "Item", "Data Source");
        Ok(Put(ds, "Value", dbPath));
        Ok(Method(cn, "Open", Missing, Missing, Missing, -1));
        return cn;
    }

    private AdoRecordsetObject CreateRecordset()
    {
        nint ptr = 0;
        Assert.Equal(0, AdoRecordsetObject.Create(_binding, 0, ComIids.IDispatch, &ptr));
        return Recover<AdoRecordsetObject>(ptr);
    }

    private AdoxCatalogObject CreateAdoxCatalog()
    {
        nint ptr = 0;
        Assert.Equal(0, AdoxCatalogObject.Create(_binding, 0, ComIids.IDispatch, &ptr));
        return Recover<AdoxCatalogObject>(ptr);
    }

    private AdoxTableObject CreateAdoxTable()
    {
        nint ptr = 0;
        Assert.Equal(0, AdoxTableObject.Create(_binding, 0, ComIids.IDispatch, &ptr));
        return Recover<AdoxTableObject>(ptr);
    }

    private int GetDispId(DispatchObject target, string memberName)
    {
        nint disp = _ptrs[target];
        Guid iidNull = Guid.Empty;
        nint namePtr = Marshal.StringToHGlobalUni(memberName);
        try
        {
            int dispId = -1;
            nint* names = &namePtr;
            int hr = ((delegate* unmanaged<nint, Guid*, nint*, uint, uint, int*, int>)(*(nint**)disp)[5])(
                disp,
                &iidNull,
                names,
                1,
                1033,
                &dispId);
            Assert.Equal(0, hr);
            return dispId;
        }
        finally
        {
            Marshal.FreeHGlobal(namePtr);
        }
    }

    private Held Hold(ComObject obj) => new(_ptrs[obj]);

    private T Recover<T>(nint ptr) where T : ComObject
    {
        Assert.NotEqual(0, ptr);
        _held.Add(ptr);
        T obj = ComObject.Recover<T>(ptr);
        _ptrs[obj] = ptr;
        return obj;
    }

    private T Object<T>(DispatchObject target, string member, params object?[] args) where T : ComObject
    {
        CallResult r = member == "Item" || member == "Execute"
            ? Ok(Call(target, member, member == "Execute" ? InvokeKind.Method : InvokeKind.PropertyGet, args))
            : Ok(Get(target, member, args));
        Assert.True(r.HasScalar && (VarType)r.Scalar.Vt == VarType.Dispatch);
        return Recover<T>(r.Scalar.Pointer);
    }

    private CallResult Call(DispatchObject target, string member, InvokeKind kind, params object?[] args)
    {
        nint[] cells = [.. args.Select(Arg)];
        return target.Run(target.Declaration.Member(member, kind), cells);
    }

    private CallResult Get(DispatchObject target, string member, params object?[] args) => Call(target, member, InvokeKind.PropertyGet, args);
    private CallResult Put(DispatchObject target, string member, object? value) => Call(target, member, InvokeKind.PropertyPut, value);
    private CallResult Method(DispatchObject target, string member, params object?[] args) => Call(target, member, InvokeKind.Method, args);

    private nint Arg(object? value)
    {
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        switch (value)
        {
            case MissingArg:
                v->Vt = (ushort)VarType.Error;
                v->Int64 = unchecked((uint)HResults.DISP_E_PARAMNOTFOUND);
                break;
            case int i:
                v->Vt = (ushort)VarType.I4;
                v->Int64 = (uint)i;
                break;
            case bool b:
                v->Vt = (ushort)VarType.Bool;
                v->Int64 = b ? 0xFFFF : 0;
                break;
            case string s:
                v->Vt = (ushort)VarType.Bstr;
                v->Pointer = Marshal.StringToBSTR(s);
                break;
            case Held held:
                v->Vt = (ushort)VarType.Dispatch;
                v->Pointer = held.Pointer;
                break;
        }
        _cells.Add((nint)v);
        return (nint)v;
    }

    private static CallResult Ok(CallResult result)
    {
        Assert.True(result.Failure is null, result.Failure?.ToString());
        return result;
    }

    private static Failure Fail(CallResult result)
    {
        Assert.NotNull(result.Failure);
        return result.Failure!;
    }

    private static int Int32Val(CallResult r)
    {
        NativeVariant v = VariantVal(r);
        Assert.Equal(VarType.I4, v.Type);
        return (int)v.Int64;
    }

    private static bool BoolVal(CallResult r)
    {
        NativeVariant v = VariantVal(r);
        Assert.Equal(VarType.Bool, v.Type);
        return (short)v.Int64 != 0;
    }

    private static string TextVal(CallResult r)
    {
        Assert.True(r.HasScalar && (VarType)r.Scalar.Vt == VarType.Bstr);
        string text = r.Scalar.Pointer == 0 ? "" : Marshal.PtrToStringBSTR(r.Scalar.Pointer);
        r.ReleaseUntaken();
        return text;
    }

    private static NativeVariant VariantVal(CallResult r)
    {
        try
        {
            if (r.HasScalar)
            {
                return r.Scalar;
            }
            Assert.NotNull(r.Value);
            return *r.Value!.Pointer;
        }
        finally
        {
            r.ReleaseUntaken();
        }
    }
}
