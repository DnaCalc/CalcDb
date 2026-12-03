using System.Runtime.InteropServices;

using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Values;

using AdoCommandObject = CalcDb.Com.Ado.CommandObject;
using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 49 Track B Phase 2 COM/DAO/ADO parity tests covering retained <c>evidence/r-q67-ready-gate</c> records:
/// <list type="bullet">
/// <item><c>coll-append-and-enum-mutation-accdb</c> (<c>9757512bd7.a1</c>): populated <c>Parent.Fields.Append</c> reading <c>VT_NULL</c>.</item>
/// <item><c>fgi-fgp-fold-and-locale-extra-accdb</c> (<c>2beab66e9a.a1</c>) &amp; <c>sort3-np-and-delete-burst-accdb</c> (<c>ed7353154e.a1</c>):
/// <c>CreateDatabase(..., 256)</c> (<c>Version="14.0"</c>, <c>CollatingOrder=1033</c>), <c>0x0406</c> Danish / <c>0x0414</c> Norwegian sorts,
/// <c>DX1..7</c>, <c>NP1..10</c> (<c>3314</c>), and <c>NI/NU/NR</c> (<c>3058</c>/<c>3022</c>/<c>3314</c>).</item>
/// <item><c>calc-recompute-and-text-date-accdb</c> (<c>69ae3fe147.a1</c>): calculated text/date admission &amp; <c>3859</c>, <c>CD2</c> rename/<c>3191</c>/<c>3883</c>/<c>DROP COLUMN C</c>,
/// <c>AG</c> <c>Attributes=16</c> <c>3001</c>, DAO <c>AG2</c> <c>3292</c>/<c>AG3</c> <c>3290</c>, and <c>AR</c> <c>NewValues="Random"</c> + <c>3367</c>.</item>
/// <item><c>ado-fields-meta-and-read-frozen-accdb</c> (<c>407ca4cf1d.a1</c>): synchronous <c>CommandTimeout</c> lock-wait <c>0x80004005</c> (<c>5003218</c>)
/// plus lock-release recovery within the 2.15s wait window, and <c>3624</c>/<c>3262</c> locked errors.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave49TrackBComTests : IDisposable
{
    private const string Cat1EmptyAccdb = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string Ado2MiscMainAccdb = "dfe5bf3ce6e08aeb6e9f3b4edb71b33feda26e2cd4b1380709b9bfb6ef642c5b";
    private const string AceProvider = "Microsoft.ACE.OLEDB.12.0";

    private static int s_nextIdentity;
    private readonly HostBinding _daoBinding = new(unchecked((uint)(0xDA04_9B00 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
    private readonly HostBinding _adoBinding = new(unchecked((uint)(0xAD04_9B00 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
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
    public void R_q67_dao_populated_fields_append_and_calc_text_date_and_auto_guid_random()
    {
        // 1. Populated Parent.Fields.Append (9757512bd7.a1)
        string popPath = CopyFixture(Cat1EmptyAccdb, ".accdb");
        DatabaseObject dbPop = OpenDaoPath(popPath, readOnly: false);
        Ok(Method(dbPop, "Execute", "CREATE TABLE Parent (ID COUNTER CONSTRAINT PK_P PRIMARY KEY, N LONG)", 128));
        for (int i = 1; i <= 5; i++)
        {
            Ok(Method(dbPop, "Execute", $"INSERT INTO Parent (N) VALUES ({i * 10})", 128));
        }
        DispatchObject tdefsPop = Recover<DispatchObject>(Ok(Get(dbPop, "TableDefs")));
        DispatchObject parentTd = Item(tdefsPop, "Parent");
        DispatchObject parentFlds = Recover<DispatchObject>(Ok(Get(parentTd, "Fields")));

        DispatchObject fZReq = Recover<DispatchObject>(Ok(Method(parentTd, "CreateField", "ZReq", 4)));
        Ok(Put(fZReq, "Required", true));
        Ok(Method(parentFlds, "Append", fZReq));

        DispatchObject fZOpt = Recover<DispatchObject>(Ok(Method(parentTd, "CreateField", "ZOpt", 4)));
        Ok(Put(fZOpt, "Required", false));
        Ok(Method(parentFlds, "Append", fZOpt));

        DispatchObject fZTxt = Recover<DispatchObject>(Ok(Method(parentTd, "CreateField", "ZTxt", 10, 20)));
        Ok(Put(fZTxt, "AllowZeroLength", true));
        Ok(Method(parentFlds, "Append", fZTxt));

        DispatchObject rsPop = Recover<DispatchObject>(Ok(Method(dbPop, "OpenRecordset", "SELECT ID, ZReq, ZOpt, ZTxt FROM Parent ORDER BY ID", 4)));
        int popRows = 0;
        while (!BoolValue(Ok(Get(rsPop, "EOF"))))
        {
            popRows++;
            DispatchObject flds = Recover<DispatchObject>(Ok(Get(rsPop, "Fields")));
            Assert.Equal(VarType.Null, VariantType(Ok(Get(Item(flds, "ZReq"), "Value"))));
            Assert.Equal(VarType.Null, VariantType(Ok(Get(Item(flds, "ZOpt"), "Value"))));
            Assert.Equal(VarType.Null, VariantType(Ok(Get(Item(flds, "ZTxt"), "Value"))));
            Ok(Method(rsPop, "MoveNext"));
        }
        Assert.Equal(5, popRows);
        Ok(Method(rsPop, "Close"));
        Ok(Method(dbPop, "Close"));

        // 2. calc-text-date-accdb + CD2 rename/3191/3883/DROP COLUMN C + auto-guid-random (69ae3fe147.a1)
        string calcPath = TempPath(".accdb");
        DatabaseObject dbCalc = CreateDaoDatabase(calcPath, ";LANGID=0x0409;CP=1252;COUNTRY=0", 256);
        Assert.Equal("14.0", TextValue(Ok(Get(dbCalc, "Version"))));
        Assert.Equal(1033, Int32Value(Ok(Get(dbCalc, "CollatingOrder"))));

        DispatchObject tdefsCalc = Recover<DispatchObject>(Ok(Get(dbCalc, "TableDefs")));
        DispatchObject ct1 = Recover<DispatchObject>(Ok(Method(dbCalc, "CreateTableDef", "CT1")));
        DispatchObject ct1Flds = Recover<DispatchObject>(Ok(Get(ct1, "Fields")));
        void AddDraftField(DispatchObject td, DispatchObject flds, string name, int type, int? size = null, string? expr = null, int? attrs = null)
        {
            DispatchObject f = size is { } s
                ? Recover<DispatchObject>(Ok(Method(td, "CreateField", name, type, s)))
                : Recover<DispatchObject>(Ok(Method(td, "CreateField", name, type)));
            if (expr is not null) { Ok(Put(f, "Expression", expr)); }
            if (attrs is { } a) { Ok(Put(f, "Attributes", a)); }
            Ok(Method(flds, "Append", f));
        }

        AddDraftField(ct1, ct1Flds, "ID", 4);
        AddDraftField(ct1, ct1Flds, "A", 4);
        AddDraftField(ct1, ct1Flds, "B", 10, 20);
        AddDraftField(ct1, ct1Flds, "D", 8);
        AddDraftField(ct1, ct1Flds, "CTT1", 10, 255, "[B] & '-calc'");
        AddDraftField(ct1, ct1Flds, "CTT2", 10, 255, "[B] & '-' & [A]");
        AddDraftField(ct1, ct1Flds, "CTT3", 10, 255, "UCase([B])");
        AddDraftField(ct1, ct1Flds, "CTT4", 10, 255, "Left([B], 1)");
        AddDraftField(ct1, ct1Flds, "CTM1", 12, null, "[B] & 'x'");
        AddDraftField(ct1, ct1Flds, "CTD1", 8, null, "[D] + 1");
        AddDraftField(ct1, ct1Flds, "CTD2", 8, null, "#1/1/2000# + [A]");
        AddDraftField(ct1, ct1Flds, "CTD4", 8, null, "DateSerial(2000, 1, 5)");
        Ok(Method(tdefsCalc, "Append", ct1));

        Ok(Method(dbCalc, "Execute", "INSERT INTO CT1 (ID, A, B, D) VALUES (1, 5, 'xy', #2000-01-01#)", 128));
        DispatchObject rsCt = Recover<DispatchObject>(Ok(Method(dbCalc, "OpenRecordset", "SELECT CTT1, CTT2, CTT3, CTT4, CTM1, CTD1, CTD2, CTD4 FROM CT1 WHERE ID = 1", 4)));
        DispatchObject ctRowFlds = Recover<DispatchObject>(Ok(Get(rsCt, "Fields")));
        Assert.Equal("xy-calc", TextValue(Ok(Get(Item(ctRowFlds, "CTT1"), "Value"))));
        Assert.Equal("xy-5", TextValue(Ok(Get(Item(ctRowFlds, "CTT2"), "Value"))));
        Assert.Equal("XY", TextValue(Ok(Get(Item(ctRowFlds, "CTT3"), "Value"))));
        Assert.Equal("x", TextValue(Ok(Get(Item(ctRowFlds, "CTT4"), "Value"))));
        Assert.Equal("xyx", TextValue(Ok(Get(Item(ctRowFlds, "CTM1"), "Value"))));
        Assert.Equal(36527.0, DateValue(Ok(Get(Item(ctRowFlds, "CTD1"), "Value"))));
        Assert.Equal(36531.0, DateValue(Ok(Get(Item(ctRowFlds, "CTD2"), "Value"))));
        Assert.Equal(36530.0, DateValue(Ok(Get(Item(ctRowFlds, "CTD4"), "Value"))));
        Ok(Method(rsCt, "Close"));

        foreach (string badExpr in new[] { "Format([A], '000')", "CStr([A])", "DateAdd('d', [A], [D])", "Date()" })
        {
            DispatchObject badTd = Recover<DispatchObject>(Ok(Method(dbCalc, "CreateTableDef", "BadCalc")));
            DispatchObject badFlds = Recover<DispatchObject>(Ok(Get(badTd, "Fields")));
            AddDraftField(badTd, badFlds, "ID", 4);
            AddDraftField(badTd, badFlds, "B", 10, 20);
            AddDraftField(badTd, badFlds, "D", 8);
            AddDraftField(badTd, badFlds, "X", 10, 255, badExpr);
            Failure f3859 = Fail(Method(tdefsCalc, "Append", badTd));
            Assert.Equal(3859, f3859.Number);
        }

        // CD2: rename A -> A2, immutable Expression (3191), SELECT -> 3883 (0x800A0F2B), DROP COLUMN C succeeds:
        DispatchObject cd2 = Recover<DispatchObject>(Ok(Method(dbCalc, "CreateTableDef", "CD2")));
        DispatchObject cd2Flds = Recover<DispatchObject>(Ok(Get(cd2, "Fields")));
        AddDraftField(cd2, cd2Flds, "ID", 4);
        AddDraftField(cd2, cd2Flds, "A", 4);
        AddDraftField(cd2, cd2Flds, "B", 10, 20);
        AddDraftField(cd2, cd2Flds, "C", 10, 255, "[B] & '-calc'");
        AddDraftField(cd2, cd2Flds, "N", 4, null, "[A] * 2");
        Ok(Method(tdefsCalc, "Append", cd2));
        Ok(Method(dbCalc, "Execute", "INSERT INTO CD2 (ID, A, B) VALUES (1, 5, 'x')", 128));
        Ok(Method(tdefsCalc, "Refresh"));
        DispatchObject cd2Attached = Item(tdefsCalc, "CD2");
        DispatchObject cd2AttFlds = Recover<DispatchObject>(Ok(Get(cd2Attached, "Fields")));
        Ok(Put(Item(cd2AttFlds, "A"), "Name", "A2"));
        Failure f3191 = Fail(Put(Item(cd2AttFlds, "N"), "Expression", "[A2] * 3"));
        Assert.Equal(3191, f3191.Number);
        Failure f3883 = Fail(Method(dbCalc, "OpenRecordset", "SELECT * FROM CD2 ORDER BY ID", 4));
        Assert.Equal(3883, f3883.Number);
        Assert.Equal(unchecked((int)0x800A0F2B), f3883.Scode);
        Assert.Equal(-1, f3883.HelpContext);
        Ok(Method(dbCalc, "Execute", "ALTER TABLE CD2 DROP COLUMN C", 128));

        // AG / AG2 / AG3 / AR (auto-guid-random, 69ae3fe147.a1 calls 486-540):
        DispatchObject agTd = Recover<DispatchObject>(Ok(Method(dbCalc, "CreateTableDef", "AG")));
        DispatchObject agFlds = Recover<DispatchObject>(Ok(Get(agTd, "Fields")));
        AddDraftField(agTd, agFlds, "ID", 4);
        AddDraftField(agTd, agFlds, "G", 15, attrs: 16);
        Failure f3001 = Fail(Method(tdefsCalc, "Append", agTd));
        Assert.Equal(3001, f3001.Number);
        Assert.Equal("DAO.TableDef", f3001.Source);

        Failure f3292 = Fail(Method(dbCalc, "Execute", "CREATE TABLE AG2 (ID LONG CONSTRAINT PK_AG2 PRIMARY KEY, G UNIQUEIDENTIFIER DEFAULT GenGUID())", 128));
        Assert.Equal(3292, f3292.Number);
        Failure f3290 = Fail(Method(dbCalc, "Execute", "CREATE TABLE AG3 (ID LONG CONSTRAINT PK_AG3 PRIMARY KEY, G GUID DEFAULT GenGUID())", 128));
        Assert.Equal(3290, f3290.Number);

        Ok(Method(dbCalc, "Execute", "CREATE TABLE AR (ID COUNTER CONSTRAINT PK_AR PRIMARY KEY, S TEXT(10))", 128));
        Ok(Method(tdefsCalc, "Refresh"));
        DispatchObject arId = Item(Recover<DispatchObject>(Ok(Get(Item(tdefsCalc, "AR"), "Fields"))), "ID");
        DispatchObject arProps = Recover<DispatchObject>(Ok(Get(arId, "Properties")));
        DispatchObject pNv1 = Recover<DispatchObject>(Ok(Method(arId, "CreateProperty", "NewValues", 10, "Random")));
        Ok(Method(arProps, "Append", pNv1));
        DispatchObject pNv2 = Recover<DispatchObject>(Ok(Method(arId, "CreateProperty", "NewValues", 4, 1)));
        Failure f3367 = Fail(Method(arProps, "Append", pNv2));
        Assert.Equal(3367, f3367.Number);
        Assert.Equal("DAO.Property", f3367.Source);

        Ok(Method(dbCalc, "Execute", "INSERT INTO AR (S) VALUES ('r1')", 128));
        Ok(Method(dbCalc, "Execute", "INSERT INTO AR (S) VALUES ('r2')", 128));
        Ok(Method(dbCalc, "Execute", "INSERT INTO AR (S) VALUES ('r3')", 128));
        DispatchObject rsAr = Recover<DispatchObject>(Ok(Method(dbCalc, "OpenRecordset", "SELECT ID FROM AR ORDER BY S", 4)));
        for (int expectedId = 1; expectedId <= 3; expectedId++)
        {
            Assert.Equal(expectedId, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rsAr, "Fields"))), "ID"), "Value"))));
            Ok(Method(rsAr, "MoveNext"));
        }
        Ok(Method(rsAr, "Close"));
        Ok(Method(dbCalc, "Close"));
    }

    [Fact]
    public void R_q67_locales_0406_0414_and_dx_np_nulls_parity()
    {
        // 0x0414 Norwegian (ed7353154e.a1 calls 48-67): Null, a, z, æ, ø, Ø, å, Å, aa, Aa
        string noPath = TempPath(".accdb");
        DatabaseObject dbNo = CreateDaoDatabase(noPath, ";LANGID=0x0414;CP=1252;COUNTRY=0", 128);
        Assert.Equal(1044, Int32Value(Ok(Get(dbNo, "CollatingOrder"))));
        Ok(Method(dbNo, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, K TEXT(20))", 128));
        Ok(Method(dbNo, "Execute", "CREATE INDEX IX_K ON T (K)", 128));
        Ok(Method(dbNo, "Execute", "INSERT INTO T VALUES (1, 'a')", 128));
        Ok(Method(dbNo, "Execute", "INSERT INTO T VALUES (2, 'z')", 128));
        Ok(Method(dbNo, "Execute", "INSERT INTO T VALUES (3, '\u00E6')", 128));
        Ok(Method(dbNo, "Execute", "INSERT INTO T VALUES (4, '\u00F8')", 128));
        Ok(Method(dbNo, "Execute", "INSERT INTO T VALUES (5, '\u00E5')", 128));
        Ok(Method(dbNo, "Execute", "INSERT INTO T VALUES (6, 'aa')", 128));
        Ok(Method(dbNo, "Execute", "INSERT INTO T VALUES (7, 'Aa')", 128));
        Ok(Method(dbNo, "Execute", "INSERT INTO T VALUES (8, '\u00D8')", 128));
        Ok(Method(dbNo, "Execute", "INSERT INTO T VALUES (9, '\u00C5')", 128));
        Ok(Method(dbNo, "Execute", "INSERT INTO T VALUES (10, Null)", 128));

        DispatchObject rsNo = Recover<DispatchObject>(Ok(Method(dbNo, "OpenRecordset", "SELECT ID FROM T ORDER BY K, ID", 4)));
        int[] expectedIds = [10, 1, 2, 3, 4, 8, 5, 9, 6, 7];
        foreach (int id in expectedIds)
        {
            Assert.False(BoolValue(Ok(Get(rsNo, "EOF"))));
            Assert.Equal(id, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rsNo, "Fields"))), "ID"), "Value"))));
            Ok(Method(rsNo, "MoveNext"));
        }
        Assert.True(BoolValue(Ok(Get(rsNo, "EOF"))));
        Ok(Method(rsNo, "Close"));

        // NP (sort3-np, ed7353154e.a1) & NI/NU/NR (create-nulls): 3058, 3022, 3314
        Ok(Method(dbNo, "Execute", "CREATE TABLE NI1 (ID LONG CONSTRAINT PK_NI1 PRIMARY KEY, K LONG)", 128));
        Ok(Method(dbNo, "Execute", "CREATE TABLE NI8 (ID LONG, K TEXT(10), N LONG, CONSTRAINT PK_NI8 PRIMARY KEY (K, N))", 128));
        Assert.Equal(3058, Fail(Method(dbNo, "Execute", "INSERT INTO NI8 VALUES (1, Null, Null)", 128)).Number);
        Ok(Method(dbNo, "Execute", "CREATE TABLE NRCheck (ID LONG CONSTRAINT PK_NRC PRIMARY KEY, R LONG NOT NULL)", 128));
        Assert.Equal(3314, Fail(Method(dbNo, "Execute", "INSERT INTO NRCheck (ID, R) VALUES (1, Null)", 128)).Number);
        Ok(Method(dbNo, "Execute", "CREATE UNIQUE INDEX IX_U ON NI1 (K)", 128));
        Ok(Method(dbNo, "Execute", "INSERT INTO NI1 (ID, K) VALUES (1, 10)", 128));
        Assert.Equal(3022, Fail(Method(dbNo, "Execute", "INSERT INTO NI1 (ID, K) VALUES (2, 10)", 128)).Number);
        Ok(Method(dbNo, "Execute", "INSERT INTO NI1 (ID, K) VALUES (3, Null)", 128));
        Ok(Method(dbNo, "Execute", "INSERT INTO NI1 (ID, K) VALUES (4, Null)", 128));
        Ok(Method(dbNo, "Execute", "CREATE TABLE NU_UPD (ID LONG CONSTRAINT PK_NUU PRIMARY KEY, K LONG)", 128));
        Ok(Method(dbNo, "Execute", "CREATE INDEX IX_NUU ON NU_UPD (K) WITH IGNORE NULL", 128));
        Ok(Method(dbNo, "Execute", "INSERT INTO NU_UPD (ID, K) VALUES (1, Null)", 128));
        Ok(Method(dbNo, "Execute", "UPDATE NU_UPD SET K = 42 WHERE ID = 1", 128));
        DispatchObject rsNuu1 = Recover<DispatchObject>(Ok(Method(dbNo, "OpenRecordset", "SELECT ID FROM NU_UPD WHERE K = 42", 4)));
        Assert.False(BoolValue(Ok(Get(rsNuu1, "EOF"))));
        Ok(Method(rsNuu1, "Close"));
        Ok(Method(dbNo, "Execute", "UPDATE NU_UPD SET K = Null WHERE ID = 1", 128));
        DispatchObject rsNuu2 = Recover<DispatchObject>(Ok(Method(dbNo, "OpenRecordset", "SELECT ID FROM NU_UPD WHERE K = 42", 4)));
        Assert.True(BoolValue(Ok(Get(rsNuu2, "EOF"))));
        Ok(Method(rsNuu2, "Close"));
        Ok(Method(dbNo, "Close"));
    }

    [Fact]
    public void R_q67_ado_sync_timeout_lock_wait_and_frozen_error_messages()
    {
        // results-timeout-lock-wait (407ca4cf1d.a1 calls 157-189):
        string lockPath = CopyFixture(Ado2MiscMainAccdb, ".accdb");
        AdoConnectionObject locker = OpenAdoPath(lockPath);
        AdoConnectionObject cn = OpenAdoPath(lockPath);
        try
        {
            _ = Int32Value(Ok(Method(locker, "BeginTrans")));
            Ok(Method(locker, "Execute", "UPDATE K SET L = L + 1 WHERE ID = 1", null, 129));

            // 1. Lock held past 2.15s -> CommandTimeout=1 fails 0x80004005 (5003218, "Could not update; currently locked."):
            Ok(Put(cn, "CommandTimeout", 1));
            Failure syncCnFail = Fail(Method(cn, "Execute", "UPDATE K SET L = L + 10 WHERE ID = 1", null, 129));
            Assert.Equal(unchecked((int)0x80004005), syncCnFail.Scode);
            Assert.Equal(5003218, syncCnFail.HelpContext);
            Assert.Equal("Could not update; currently locked.", syncCnFail.Description);

            // 2. Command.Execute with CommandTimeout=2 also waits ~2.15s and fails 0x80004005 (5003218):
            AdoCommandObject cmd = CreateAdoCommand();
            Ok(Put(cmd, "ActiveConnection", cn));
            Ok(Put(cmd, "CommandText", "UPDATE K SET L = L + 10 WHERE ID = 1"));
            Ok(Put(cmd, "CommandType", 1));
            Ok(Put(cmd, "CommandTimeout", 2));
            Failure syncCmdFail = Fail(Method(cmd, "Execute", null, null, 129));
            Assert.Equal(unchecked((int)0x80004005), syncCmdFail.Scode);
            Assert.Equal(5003218, syncCmdFail.HelpContext);

            // 3. Releasing lock within 250ms allows synchronous Connection.Execute to succeed after waiting:
            using var releaseDone = new ManualResetEventSlim(false);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                Thread.Sleep(250);
                _ = Method(locker, "RollbackTrans");
                releaseDone.Set();
            });
            Ok(Put(cn, "CommandTimeout", 0));
            Ok(Method(cn, "Execute", "UPDATE K SET L = L + 10 WHERE ID = 1", null, 129));
            Assert.True(releaseDone.Wait(5000));
        }
        finally
        {
            if (cn.IsOpen) { _ = Method(cn, "Close"); }
            if (locker.IsOpen) { _ = Method(locker, "Close"); }
        }

        Assert.Equal("Could not read the record; currently locked by another user.", DaoErrors.RecordLockedRead);
        Assert.Equal("Could not lock table 'Big'; currently in use by user 'admin' on machine 'PC'.", DaoErrors.TableLockedByUser("Big", "admin", "PC"));
    }

    private string TempPath(string extension)
    {
        string dst = Path.Combine(Path.GetTempPath(), $"calcdb-w49b-{Guid.NewGuid():N}{extension}");
        _files.Add(dst);
        return dst;
    }

    private string CopyFixture(string sha256, string extension)
    {
        ArtifactStore store = ArtifactStore.ForRepository(DeclarationGenerationTests.Root());
        string dst = TempPath(extension);
        File.WriteAllBytes(dst, store.ReadAll(sha256));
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

    private DatabaseObject OpenDaoPath(string path, bool readOnly)
    {
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(OpenEngine(), "OpenDatabase", path, false, readOnly)));
        _databases.Add(db);
        return db;
    }

    private DatabaseObject CreateDaoDatabase(string path, string locale, int options)
    {
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(OpenEngine(), "CreateDatabase", path, locale, options)));
        _databases.Add(db);
        return db;
    }

    private AdoConnectionObject OpenAdoPath(string path)
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoConnectionObject.Create(_adoBinding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        AdoConnectionObject cn = ComObject.Recover<AdoConnectionObject>(ptr);
        _connections.Add(cn);
        Ok(Method(cn, "Open", $"Provider={AceProvider};Data Source={path};", "", "", -1));
        return cn;
    }

    private AdoCommandObject CreateAdoCommand()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoCommandObject.Create(_adoBinding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        return ComObject.Recover<AdoCommandObject>(ptr);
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
            case string str:
                cell->Vt = (ushort)VarType.Bstr;
                cell->Pointer = Marshal.StringToBSTR(str);
                break;
            case ComObject obj:
                nint disp;
                Assert.Equal(HResults.S_OK, obj.QueryInterface(ComIids.IDispatch, &disp));
                _held.Add(disp);
                cell->Vt = (ushort)VarType.Dispatch;
                cell->Pointer = disp;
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

    private static VarType VariantType(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        VarType vt = (VarType)v.Vt;
        result.ReleaseUntaken();
        return vt;
    }

    private static bool BoolValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bool, (VarType)v.Vt);
        bool val = unchecked((short)v.Int64) != 0;
        result.ReleaseUntaken();
        return val;
    }

    private static string TextValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bstr, (VarType)v.Vt);
        string text = Marshal.PtrToStringBSTR(v.Pointer);
        result.ReleaseUntaken();
        return text;
    }

    private static double DateValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Date, (VarType)v.Vt);
        double val = BitConverter.Int64BitsToDouble(v.Int64);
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
}
