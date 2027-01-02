using System.Runtime.InteropServices;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Values;
using Xunit;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 164 Track 2 managed COM replay tests:
/// <list type="number">
/// <item>DAO ACCDB 1-column <c>dbOpenForwardOnly</c> (<c>type 8</c>) <c>GetRows(&lt;= 300)</c>
/// (<c>evidence/r-par-1/order-recordset-types/r-par-1.order-recordset-types.e232632274.a1.json</c> calls 69..88).</item>
/// <item>DAO ACCDB single-table <c>SELECT</c> dynaset <c>AddNew</c> <c>Collect</c> GET before <c>Update</c>
/// (<c>evidence/r-q93-ready-gate/expr-financial-math-bitexact-and-notmodelled-accdb/r-q93-ready-gate.expr-financial-math-bitexact-and-notmodelled-accdb.b4ce3ced09.a1.json</c> calls 234..254).</item>
/// <item>ADO server <c>adCmdTableDirect</c> (<c>512</c>) <c>Supports(adIndex/adSeek)</c>, <c>Index</c>, all 6 <c>SeekEnum</c> modes,
/// <c>0x80040E25</c>/<c>0x80040E35</c>/<c>0x800A0CB3</c> errors, and <c>Recordset.Collect</c> GET
/// (<c>evidence/r-q93-ready-gate/ado-tabledirect-seek-conflict-and-persist-bytes-accdb/r-q93-ready-gate.ado-tabledirect-seek-conflict-and-persist-bytes-accdb.0102a9877d.a1.json</c> calls 29..143).</item>
/// <item>ADO two-connection server keyset <c>adLockOptimistic</c> stale-row (<c>0x80040E21</c>/<c>3197</c>) and deleted-row
/// (<c>0x80004005</c>/<c>3197</c> then <c>0x80040E23</c>/<c>3167</c>) conflict handling
/// (<c>evidence/r-q93-ready-gate/ado-tabledirect-seek-conflict-and-persist-bytes-accdb/r-q93-ready-gate.ado-tabledirect-seek-conflict-and-persist-bytes-accdb.0102a9877d.a1.json</c> calls 152..189;
/// <c>evidence/r-oledb-odbc/update-optimistic-conflict/r-oledb-odbc.update-optimistic-conflict.4d846096e5.a1.json</c> calls 10..77).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave164AdoTableDirectConflictAndDaoCollectPar1Tests : IDisposable
{
    private const string Par1OrderAccdbSha = "4c5b5b2f7749e6bf94d2725f63b2f224bbffed751e1d154af2b2f20a220560b8";
    private const string OledbOdbcAccdbSha = "db670a316a8bb69b6827d8670b76c3881f47a3b61d8399c2a320fddcf3301e40";

    private const string AceProvider = "Microsoft.ACE.OLEDB.12.0";
    private const string AceSource = "Microsoft Access Database Engine";
    private const int AdUseServer = 2;
    private const int AdUseClient = 3;
    private const int AdOpenKeyset = 1;
    private const int AdOpenStatic = 3;
    private const int AdLockOptimistic = 3;
    private const int AdLockBatchOptimistic = 4;
    private const int AdCmdText = 1;
    private const int AdCmdTableDirect = 512;
    private const int AdSeek = 4194304;
    private const int AdIndex = 8388608;
    private const int AdSeekFirstEQ = 1;
    private const int AdSeekLastEQ = 2;
    private const int AdSeekAfterEQ = 4;
    private const int AdSeekAfter = 8;
    private const int AdSeekBeforeEQ = 16;
    private const int AdSeekBefore = 32;

    private static readonly Guid IidRowsetCurrentIndex = new("0C733ABD-2A1C-11CE-ADE5-00AA0044773D");
    private static readonly Guid IidRowsetUpdate = new("0C733A6D-2A1C-11CE-ADE5-00AA0044773D");
    private static readonly Guid IidRowset = new("0C733A7C-2A1C-11CE-ADE5-00AA0044773D");
    private static readonly Guid IidRecordset = new("00001556-0000-0010-8000-00AA006D2EA4");
    private static readonly Guid IidField = new("00001569-0000-0010-8000-00AA006D2EA4");

    private static int s_nextIdentity;
    private readonly HostBinding _daoBinding = new(unchecked((uint)(0xDA16_4000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
    private readonly HostBinding _adoBinding = new(unchecked((uint)(0xAD16_4000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
    private readonly string _tempDir;
    private readonly List<nint> _cells = [];
    private readonly List<nint> _bstrs = [];
    private readonly List<nint> _held = [];

    public Wave164AdoTableDirectConflictAndDaoCollectPar1Tests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "calcdb-w164-t2-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            if (_held[i] != 0)
            {
                ComObject.Recover<ComObject>(_held[i]).Release();
            }
        }
        _held.Clear();
        for (int i = 0; i < _bstrs.Count; i++)
        {
            if (_bstrs[i] != 0)
            {
                Marshal.FreeBSTR(_bstrs[i]);
            }
        }
        _bstrs.Clear();
        for (int i = 0; i < _cells.Count; i++)
        {
            if (_cells[i] != 0)
            {
                NativeMemory.Free((void*)_cells[i]);
            }
        }
        _cells.Clear();
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    // =========================================================================
    // Deliverable 1: r-par-1/order-recordset-types forward-only GetRows(<= 300)
    // =========================================================================

    [Fact]
    public void Dao_par1_order_recordset_types_forward_only_getrows_replay()
    {
        // Replays evidence/r-par-1/order-recordset-types/r-par-1.order-recordset-types.e232632274.a1.json calls 69..99.
        string dbPath = CopyArtifact(Par1OrderAccdbSha, "r-par-1-order.accdb");
        DBEngineObject eng = CreateDaoEngine();
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", dbPath, false, true)));
        try
        {
            // r9: SELECT TOP 20 ins FROM OT3 ORDER BY k (type 8) -> GetRows(300) -> [1, 36]
            (int cols9, int rows9, int first9) = RunForwardOnlyGetRows(db, "SELECT TOP 20 ins FROM OT3 ORDER BY k", 300);
            Assert.Equal(1, cols9);
            Assert.Equal(36, rows9);
            Assert.Equal(112, first9);

            // r10: SELECT ins FROM OT3 WHERE k = 2 (type 8) -> GetRows(300) -> [1, 37]
            (int cols10, int rows10, int first10) = RunForwardOnlyGetRows(db, "SELECT ins FROM OT3 WHERE k = 2", 300);
            Assert.Equal(1, cols10);
            Assert.Equal(37, rows10);
            Assert.Equal(2, first10);

            // r11: SELECT ins FROM OT3 (type 8) -> GetRows(300) -> [1, 256]
            (int cols11, int rows11, int first11) = RunForwardOnlyGetRows(db, "SELECT ins FROM OT3", 300);
            Assert.Equal(1, cols11);
            Assert.Equal(256, rows11);
            Assert.Equal(1, first11);

            // r12: SELECT k, Count(*) AS n FROM OT3 GROUP BY k (type 8) -> GetRows(300) -> [2, 7]
            (int cols12, int rows12, int first12) = RunForwardOnlyGetRows(db, "SELECT k, Count(*) AS n FROM OT3 GROUP BY k", 300);
            Assert.Equal(2, cols12);
            Assert.Equal(7, rows12);
            Assert.Equal(0, first12);

            // r-q124-getrows-ceiling: ACCDB type 8 admits shrunk GetRows(65_537) and enforces exact x64 3035 ceiling.
            (int colsOver, int rowsOver, _) = RunForwardOnlyGetRows(db, "SELECT ins FROM OT3", 65_537);
            Assert.Equal(1, colsOver);
            Assert.Equal(256, rowsOver);

            (int cols3, int rows3, _) = RunForwardOnlyGetRows(db, "SELECT ins, k, k + 1 AS k2 FROM OT3", 65_537);
            Assert.Equal(3, cols3);
            Assert.Equal(256, rows3);

            DispatchObject errs = Recover<DispatchObject>(Ok(Get(eng, "Errors")));
            Assert.Equal((short)0, Int16Val(Get(errs, "Count")));

            // Verify exact 3035 threshold leaves Errors populated with 3035.
            SelectRecordsetObject rsOver3035 = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT ins, k, k + 1 AS k2 FROM OT3", 8)));
            Failure overFail = Fail(Method(rsOver3035, "GetRows", 59_652_324));
            Assert.Equal(FailureKind.Dao, overFail.Kind);
            Assert.Equal(3035, overFail.Number);
            OkVoid(Method(rsOver3035, "Close"));
        }
        finally
        {
            OkVoid(Method(db, "Close"));
        }
    }

    // =========================================================================
    // Deliverable 2: DAO SELECT dynaset AddNew Collect GET before Update
    // =========================================================================

    [Fact]
    public void Dao_select_dynaset_addnew_collect_get_before_update_replay()
    {
        // Replays evidence/r-q93-ready-gate/expr-financial-math-bitexact-and-notmodelled-accdb/r-q93-ready-gate.expr-financial-math-bitexact-and-notmodelled-accdb.b4ce3ced09.a1.json calls 234..254.
        string accdbPath = Path.Combine(_tempDir, "collect-addnew.accdb");
        string mdbPath = Path.Combine(_tempDir, "collect-addnew.mdb");
        DBEngineObject eng = CreateDaoEngine();
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", accdbPath, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128)));
        try
        {
            OkVoid(Method(db, "Execute", "CREATE TABLE T1 (ID LONG, N LONG, S TEXT(20))", 128));
            OkVoid(Method(db, "Execute", "INSERT INTO T1 (ID, N, S) VALUES (1, 10, 'one')", 128));

            // Calls 234..247: T1 AddNew -> Collect GET returns VT_NULL before put, staged value after put, restores previous row on CancelUpdate.
            SelectRecordsetObject rcadd = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, N, S FROM T1 ORDER BY ID", 2)));
            Assert.Equal(1, Int32Val(Get(rcadd, "Collect", 0)));
            OkVoid(Method(rcadd, "AddNew"));
            Assert.Equal((short)2, Int16Val(Get(rcadd, "EditMode")));
            Assert.True(IsNullVal(Get(rcadd, "Collect", 0)));
            Assert.True(IsNullVal(Get(rcadd, "Collect", "S")));
            OkVoid(Put(rcadd, "Collect", 0, 99));
            OkVoid(Put(rcadd, "Collect", "S", "staged"));
            Assert.Equal(99, Int32Val(Get(rcadd, "Collect", 0)));
            Assert.Equal("staged", StrVal(Get(rcadd, "Collect", "S")));
            OkVoid(Method(rcadd, "CancelUpdate"));
            Assert.Equal(1, Int32Val(Get(rcadd, "Collect", 0)));
            OkVoid(Method(rcadd, "Close"));

            // Calls 248..254: TDV with evaluated DefaultValue before put during AddNew (reopen shared for TableDefs.Append).
            OkVoid(Method(db, "Close"));
            db = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", accdbPath, false, false)));
            DispatchObject tdv = Recover<DispatchObject>(Ok(Method(db, "CreateTableDef", "TDV")));
            DispatchObject tdvFields = Recover<DispatchObject>(Ok(Get(tdv, "Fields")));
            DispatchObject fId = Recover<DispatchObject>(Ok(Method(tdv, "CreateField", "ID", 4)));
            OkVoid(Method(tdvFields, "Append", fId));
            DispatchObject fConst = Recover<DispatchObject>(Ok(Method(tdv, "CreateField", "LConst", 4)));
            OkVoid(Put(fConst, "DefaultValue", "=42"));
            OkVoid(Method(tdvFields, "Append", fConst));
            DispatchObject tdefs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
            OkVoid(Method(tdefs, "Append", tdv));

            OkVoid(Method(db, "Execute", "INSERT INTO TDV (ID) VALUES (1)", 128));
            SelectRecordsetObject rcadd2 = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, LConst FROM TDV ORDER BY ID", 2)));
            OkVoid(Method(rcadd2, "AddNew"));
            Assert.True(IsNullVal(Get(rcadd2, "Collect", 0)));
            Assert.Equal(42, Int32Val(Get(rcadd2, "Collect", 1)));
            OkVoid(Method(rcadd2, "CancelUpdate"));
            OkVoid(Method(rcadd2, "Close"));

            // Negative boundaries: dbAppendOnly and expression columns during AddNew remain refused by name.
            SelectRecordsetObject rsApp = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, S FROM T1", 2, 8)));
            OkVoid(Method(rsApp, "AddNew"));
            AssertNotModelled(Get(rsApp, "Collect", 0), "NotModelled.CollectDuringEdit");
            OkVoid(Method(rsApp, "CancelUpdate"));
            OkVoid(Method(rsApp, "Close"));

            SelectRecordsetObject rsExpr = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, ID + 1 AS NextId FROM T1", 2)));
            OkVoid(Method(rsExpr, "AddNew"));
            AssertNotModelled(Get(rsExpr, "Collect", 1), "NotModelled.CollectDuringEdit");
            OkVoid(Method(rsExpr, "CancelUpdate"));
            OkVoid(Method(rsExpr, "Close"));
        }
        finally
        {
            OkVoid(Method(db, "Close"));
        }

        // MDB SELECT dynaset AddNew Collect GET reads VT_NULL (evidence/r-q127-dao-ado-cursor/dao-collect-put-edit-mdb calls 161..170).
        DatabaseObject mdb = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", mdbPath, ";LANGID=0x0409;CP=1252;COUNTRY=0", 64)));
        try
        {
            OkVoid(Method(mdb, "Execute", "CREATE TABLE T1 (ID LONG, S TEXT(20))", 128));
            OkVoid(Method(mdb, "Execute", "INSERT INTO T1 (ID, S) VALUES (1, 'one')", 128));
            SelectRecordsetObject rsMdb = Recover<SelectRecordsetObject>(Ok(Method(mdb, "OpenRecordset", "SELECT ID, S FROM T1", 2)));
            OkVoid(Method(rsMdb, "AddNew"));
            Assert.True(IsNullVal(Get(rsMdb, "Collect", 0)));
            OkVoid(Method(rsMdb, "CancelUpdate"));
            OkVoid(Method(rsMdb, "Close"));
        }
        finally
        {
            OkVoid(Method(mdb, "Close"));
        }
    }

    // =========================================================================
    // Deliverable 3: ADO TableDirect Index & Seek + Collect GET (0102a9877d.a1)
    // =========================================================================

    [Fact]
    public void Ado_tabledirect_index_seek_and_collect_replay()
    {
        // Replays evidence/r-q93-ready-gate/ado-tabledirect-seek-conflict-and-persist-bytes-accdb/r-q93-ready-gate.ado-tabledirect-seek-conflict-and-persist-bytes-accdb.0102a9877d.a1.json calls 29..143.
        string dbPath = CreateQ93AdoDb("q93-tabledirect.accdb");
        AdoConnectionObject c1 = OpenAdo(dbPath);
        try
        {
            // (a) PrimaryKey (LONG) across all 6 SeekEnum modes + misses + post-Seek Index change -> 0x80040E25.
            AdoRecordsetObject rs = CreateAdoRecordset();
            OkVoid(Put(rs, "CursorLocation", AdUseServer));
            OkVoid(Method(rs, "Open", "T", c1, AdOpenKeyset, AdLockOptimistic, AdCmdTableDirect));
            Assert.True(BoolVal(Method(rs, "Supports", AdIndex)));
            Assert.True(BoolVal(Method(rs, "Supports", AdSeek)));
            Assert.Equal("", StrVal(Get(rs, "Index")));

            OkVoid(Put(rs, "Index", "PrimaryKey"));
            Assert.Equal("PrimaryKey", StrVal(Get(rs, "Index")));
            Assert.Equal(10, Int32Val(Get(rs, "Collect", "ID")));

            OkVoid(Method(rs, "Seek", 20, AdSeekFirstEQ));
            Assert.False(BoolVal(Get(rs, "EOF")));
            Assert.False(BoolVal(Get(rs, "BOF")));
            Assert.Equal(20, Int32Val(Get(rs, "Collect", "ID")));
            Assert.Equal("banana", StrVal(Get(rs, "Collect", "K")));

            OkVoid(Method(rs, "Seek", 20, AdSeekLastEQ));
            Assert.False(BoolVal(Get(rs, "EOF")));
            Assert.Equal(20, Int32Val(Get(rs, "Collect", "ID")));

            OkVoid(Method(rs, "Seek", 25, AdSeekFirstEQ));
            Assert.True(BoolVal(Get(rs, "EOF")));
            Assert.False(BoolVal(Get(rs, "BOF")));

            OkVoid(Method(rs, "Seek", 25, AdSeekAfterEQ));
            Assert.False(BoolVal(Get(rs, "EOF")));
            Assert.Equal(30, Int32Val(Get(rs, "Collect", "ID")));

            OkVoid(Method(rs, "Seek", 30, AdSeekAfterEQ));
            Assert.False(BoolVal(Get(rs, "EOF")));
            Assert.Equal(30, Int32Val(Get(rs, "Collect", "ID")));

            OkVoid(Method(rs, "Seek", 30, AdSeekAfter));
            Assert.False(BoolVal(Get(rs, "EOF")));
            Assert.Equal(40, Int32Val(Get(rs, "Collect", "ID")));

            OkVoid(Method(rs, "Seek", 50, AdSeekAfter));
            Assert.True(BoolVal(Get(rs, "EOF")));
            Assert.False(BoolVal(Get(rs, "BOF")));

            OkVoid(Method(rs, "Seek", 25, AdSeekBeforeEQ));
            Assert.False(BoolVal(Get(rs, "EOF")));
            Assert.Equal(20, Int32Val(Get(rs, "Collect", "ID")));

            OkVoid(Method(rs, "Seek", 20, AdSeekBeforeEQ));
            Assert.False(BoolVal(Get(rs, "EOF")));
            Assert.Equal(20, Int32Val(Get(rs, "Collect", "ID")));

            OkVoid(Method(rs, "Seek", 20, AdSeekBefore));
            Assert.False(BoolVal(Get(rs, "EOF")));
            Assert.Equal(10, Int32Val(Get(rs, "Collect", "ID")));

            OkVoid(Method(rs, "Seek", 10, AdSeekBefore));
            Assert.True(BoolVal(Get(rs, "EOF")));
            Assert.False(BoolVal(Get(rs, "BOF")));

            // Call 73..74: Changing rs.Index after Seek fails 0x80040E25 and keeps Index="PrimaryKey".
            Failure chgFail = Fail(Put(rs, "Index", "IX_K"));
            Assert.Equal(unchecked((int)0x80040E25), chgFail.Scode);
            Assert.Equal(AceSource, chgFail.Source);
            Assert.Equal("Row handles must all be released before new ones can be obtained.", chgFail.Description);
            Assert.Equal(5000000, chgFail.HelpContext);
            Assert.Equal(IidRowsetCurrentIndex, chgFail.ErrorInfoIid);
            Assert.Equal("PrimaryKey", StrVal(Get(rs, "Index")));
            OkVoid(Method(rs, "Close"));

            // (b) Non-unique TEXT index IX_K across all 6 SeekEnum modes + duplicates + misses (calls 78..117).
            AdoRecordsetObject rsIxk = CreateAdoRecordset();
            OkVoid(Put(rsIxk, "CursorLocation", AdUseServer));
            OkVoid(Method(rsIxk, "Open", "T", c1, AdOpenKeyset, AdLockOptimistic, AdCmdTableDirect));
            OkVoid(Put(rsIxk, "Index", "IX_K"));
            Assert.Equal("IX_K", StrVal(Get(rsIxk, "Index")));

            OkVoid(Method(rsIxk, "Seek", "banana", AdSeekFirstEQ));
            Assert.Equal(20, Int32Val(Get(rsIxk, "Collect", "ID")));
            Assert.Equal("banana", StrVal(Get(rsIxk, "Collect", "K")));

            OkVoid(Method(rsIxk, "Seek", "banana", AdSeekLastEQ));
            Assert.Equal(30, Int32Val(Get(rsIxk, "Collect", "ID")));
            Assert.Equal("banana", StrVal(Get(rsIxk, "Collect", "K")));

            OkVoid(Method(rsIxk, "Seek", "banana", AdSeekAfterEQ));
            Assert.Equal(20, Int32Val(Get(rsIxk, "Collect", "ID")));

            OkVoid(Method(rsIxk, "Seek", "banana", AdSeekAfter));
            Assert.Equal(40, Int32Val(Get(rsIxk, "Collect", "ID")));

            // BeforeEQ (16) on duplicates lands on the FIRST matching duplicate (ID=20).
            OkVoid(Method(rsIxk, "Seek", "banana", AdSeekBeforeEQ));
            Assert.Equal(20, Int32Val(Get(rsIxk, "Collect", "ID")));

            OkVoid(Method(rsIxk, "Seek", "banana", AdSeekBefore));
            Assert.Equal(10, Int32Val(Get(rsIxk, "Collect", "ID")));

            OkVoid(Method(rsIxk, "Seek", "date", AdSeekFirstEQ));
            Assert.True(BoolVal(Get(rsIxk, "EOF")));
            Assert.False(BoolVal(Get(rsIxk, "BOF")));

            OkVoid(Method(rsIxk, "Seek", "date", AdSeekAfterEQ));
            Assert.Equal(50, Int32Val(Get(rsIxk, "Collect", "ID")));

            OkVoid(Method(rsIxk, "Seek", "date", AdSeekBeforeEQ));
            Assert.Equal(40, Int32Val(Get(rsIxk, "Collect", "ID")));

            OkVoid(Method(rsIxk, "Seek", "zzz", AdSeekAfterEQ));
            Assert.True(BoolVal(Get(rsIxk, "EOF")));
            Assert.False(BoolVal(Get(rsIxk, "BOF")));

            OkVoid(Method(rsIxk, "Seek", "aaa", AdSeekBeforeEQ));
            Assert.True(BoolVal(Get(rsIxk, "EOF")));
            Assert.False(BoolVal(Get(rsIxk, "BOF")));
            OkVoid(Method(rsIxk, "Close"));

            // (c) Invalid index name on fresh TableDirect -> 0x80040E35 (calls 120..127).
            AdoRecordsetObject rsBad = CreateAdoRecordset();
            OkVoid(Put(rsBad, "CursorLocation", AdUseServer));
            OkVoid(Method(rsBad, "Open", "T", c1, AdOpenKeyset, AdLockOptimistic, AdCmdTableDirect));
            Failure badIx = Fail(Put(rsBad, "Index", "NoSuchIndex"));
            Assert.Equal(unchecked((int)0x80040E35), badIx.Scode);
            Assert.Equal(AceSource, badIx.Source);
            Assert.Equal("'NoSuchIndex' is not an index in this table.", badIx.Description);
            Assert.Equal(5003015, badIx.HelpContext);
            Assert.Equal(IidRowsetCurrentIndex, badIx.ErrorInfoIid);
            AssertConnectionError0(c1, -2147217867, "3800", -544343420, AceSource, "'NoSuchIndex' is not an index in this table.", 5003015);
            Assert.Equal("", StrVal(Get(rsBad, "Index")));
            OkVoid(Method(rsBad, "Close"));

            // (d) Non-TableDirect (adCmdText) Supports(adIndex/adSeek)=False, Index/Seek -> 0x800A0CB3, Errors.Count=0 (calls 130..142).
            AdoRecordsetObject rsNtd = CreateAdoRecordset();
            OkVoid(Put(rsNtd, "CursorLocation", AdUseServer));
            OkVoid(Method(rsNtd, "Open", "SELECT ID, K, V FROM T ORDER BY ID", c1, AdOpenKeyset, AdLockOptimistic, AdCmdText));
            Assert.False(BoolVal(Method(rsNtd, "Supports", AdIndex)));
            Assert.False(BoolVal(Method(rsNtd, "Supports", AdSeek)));

            Failure ntdIx = Fail(Put(rsNtd, "Index", "PrimaryKey"));
            Assert.Equal(unchecked((int)0x800A0CB3), ntdIx.Scode);
            Assert.Equal("ADODB.Recordset", ntdIx.Source);
            Assert.Equal("Current provider does not support the necessary interface for Index functionality.", ntdIx.Description);
            Assert.Equal(1240648, ntdIx.HelpContext);
            Assert.Equal(IidRecordset, ntdIx.ErrorInfoIid);
            Assert.Equal(0, Int32Val(Get(Recover<DispatchObject>(Ok(Get(c1, "Errors"))), "Count")));

            Failure ntdSeek = Fail(Method(rsNtd, "Seek", 20, AdSeekFirstEQ));
            Assert.Equal(unchecked((int)0x800A0CB3), ntdSeek.Scode);
            Assert.Equal("ADODB.Recordset", ntdSeek.Source);
            Assert.Equal("Current provider does not support the necessary interface for Index functionality.", ntdSeek.Description);
            Assert.Equal(1240648, ntdSeek.HelpContext);
            Assert.Equal(IidRecordset, ntdSeek.ErrorInfoIid);
            Assert.Equal(0, Int32Val(Get(Recover<DispatchObject>(Ok(Get(c1, "Errors"))), "Count")));
            OkVoid(Method(rsNtd, "Close"));
        }
        finally
        {
            OkVoid(Method(c1, "Close"));
        }
    }

    // =========================================================================
    // Deliverable 4: ADO two-connection adLockOptimistic conflict
    // =========================================================================

    [Fact]
    public void Ado_optimistic_keyset_two_connection_update_and_delete_conflict_replay()
    {
        // Part 1: Replays evidence/r-q93-ready-gate/ado-tabledirect-seek-conflict-and-persist-bytes-accdb/r-q93-ready-gate.ado-tabledirect-seek-conflict-and-persist-bytes-accdb.0102a9877d.a1.json calls 152..189.
        string dbPath = CreateQ93AdoDb("q93-conflict.accdb");
        AdoConnectionObject c1 = OpenAdo(dbPath);
        AdoConnectionObject c2 = OpenAdo(dbPath);
        try
        {
            AdoRecordsetObject rk1 = CreateAdoRecordset();
            OkVoid(Put(rk1, "CursorLocation", AdUseServer));
            OkVoid(Method(rk1, "Open", "SELECT ID, K, V FROM T ORDER BY ID", c1, AdOpenKeyset, AdLockOptimistic, AdCmdText));
            Assert.Equal(10, Int32Val(Get(rk1, "Collect", "ID")));
            Assert.Equal("apple", StrVal(Get(rk1, "Collect", "K")));
            Assert.Equal(100, Int32Val(Get(rk1, "Collect", "V")));

            OkVoid(Method(c2, "Execute", "UPDATE T SET V = 111, K = 'apple_c2' WHERE ID = 10"));
            OkVoid(Method(c2, "Execute", "DELETE FROM T WHERE ID = 20"));

            DispatchObject flds = Recover<DispatchObject>(Ok(Get(rk1, "Fields")));
            DispatchObject fV = Recover<DispatchObject>(Ok(Get(flds, "Item", "V")));
            OkVoid(Put(fV, "Value", 122));
            Assert.Equal(122, Int32Val(Get(fV, "Value")));
            Assert.Equal(100, Int32Val(Get(fV, "OriginalValue")));

            Failure undFail = Fail(Get(fV, "UnderlyingValue"));
            Assert.Equal(unchecked((int)0x800A0CB3), undFail.Scode);
            Assert.Equal("ADODB.Field", undFail.Source);
            Assert.Equal(IidField, undFail.ErrorInfoIid);

            Failure updFail = Fail(Method(rk1, "Update"));
            Assert.Equal(unchecked((int)0x80040E21), updFail.Scode);
            Assert.Equal(AceSource, updFail.Source);
            Assert.Equal(5003197, updFail.HelpContext);
            Assert.Equal(IidRowsetUpdate, updFail.ErrorInfoIid);
            Assert.Equal(1, Int32Val(Get(rk1, "EditMode")));
            Assert.Equal(16, Int32Val(Get(rk1, "Status")));
            AssertConnectionError0(c1, -2147217887, "3197", -105514571, AceSource, null, 5003197);

            OkVoid(Method(rk1, "CancelUpdate"));
            Assert.Equal(0, Int32Val(Get(rk1, "EditMode")));
            Assert.Equal(0, Int32Val(Get(rk1, "Status")));

            // Move to externally deleted row ID=20: Field.Value put fails 0x80004005 (3197 on IID_IRowset), Update() is a no-op S_OK.
            OkVoid(Method(rk1, "MoveNext"));
            Assert.Equal(0, Int32Val(Get(rk1, "Status")));
            Failure delPutFail = Fail(Put(fV, "Value", 222));
            Assert.Equal(unchecked((int)0x80004005), delPutFail.Scode);
            Assert.Equal(AceSource, delPutFail.Source);
            Assert.Equal(5003197, delPutFail.HelpContext);
            Assert.Equal(IidRowset, delPutFail.ErrorInfoIid);

            OkVoid(Method(rk1, "Update"));
            Assert.Equal(0, Int32Val(Get(rk1, "Status")));
            AssertConnectionError0(c1, -2147467259, "3197", -105514571, AceSource, null, 5003197);

            OkVoid(Method(rk1, "CancelUpdate"));
            OkVoid(Method(rk1, "Close"));
        }
        finally
        {
            OkVoid(Method(c2, "Close"));
            OkVoid(Method(c1, "Close"));
        }

        // Part 2: Replays evidence/r-oledb-odbc/update-optimistic-conflict/r-oledb-odbc.update-optimistic-conflict.4d846096e5.a1.json calls 10..77.
        string conflictPath = CopyArtifact(OledbOdbcAccdbSha, "r-oledb-odbc-accdb.accdb");
        AdoConnectionObject cnA = OpenAdo(conflictPath);
        AdoConnectionObject cnB = OpenAdo(conflictPath);
        try
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            OkVoid(Put(rs, "CursorLocation", AdUseServer));
            OkVoid(Method(rs, "Open", "SELECT ID, Code, Txt FROM Items ORDER BY ID", cnA, AdOpenKeyset, AdLockOptimistic, AdCmdText));
            DispatchObject fl = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
            DispatchObject ft = Recover<DispatchObject>(Ok(Get(fl, "Item", "Txt")));
            Assert.Equal("alpha", StrVal(Get(ft, "Value")));

            // Participant B modifies ID=1 and deletes ID=3.
            OkVoid(Method(cnB, "Execute", "UPDATE Items SET Txt = 'B-value' WHERE ID = 1", Missing(), 129));
            OkVoid(Method(cnB, "Execute", "DELETE FROM Items WHERE ID = 3", Missing(), 129));

            // Call 18..20: ft.Value still reads cached "alpha"; UnderlyingValue fails 0x800A0CB3; put stages "A-value" with OriginalValue="alpha".
            Assert.Equal("alpha", StrVal(Get(ft, "Value")));
            Assert.Equal(unchecked((int)0x800A0CB3), Fail(Get(ft, "UnderlyingValue")).Scode);
            OkVoid(Put(ft, "Value", "A-value"));
            Assert.Equal("A-value", StrVal(Get(ft, "Value")));
            Assert.Equal("alpha", StrVal(Get(ft, "OriginalValue")));
            Assert.Equal(unchecked((int)0x800A0CB3), Fail(Get(ft, "UnderlyingValue")).Scode);

            // Call 24..34: Update fails 0x80040E21 (3197, EditMode=1, Status=16); CancelUpdate refreshes to "B-value".
            Assert.Equal(unchecked((int)0x80040E21), Fail(Method(rs, "Update")).Scode);
            Assert.Equal(1, Int32Val(Get(rs, "EditMode")));
            Assert.Equal(16, Int32Val(Get(rs, "Status")));
            AssertConnectionError0(cnA, -2147217887, "3197", -105514571, AceSource, null, 5003197);

            DispatchObject cnErrs = Recover<DispatchObject>(Ok(Get(cnA, "Errors")));
            OkVoid(Method(cnErrs, "Clear"));
            Assert.Equal(0, Int32Val(Get(cnErrs, "Count")));

            OkVoid(Method(rs, "CancelUpdate"));
            Assert.Equal("B-value", StrVal(Get(ft, "Value")));
            Assert.Equal("B-value", StrVal(Get(ft, "OriginalValue")));
            Assert.Equal(unchecked((int)0x800A0CB3), Fail(Get(ft, "UnderlyingValue")).Scode);
            Assert.Equal(unchecked((int)0x800A0CB3), Fail(Method(rs, "Resync", 1, 1)).Scode);
            Assert.Equal("B-value", StrVal(Get(ft, "Value")));
            Assert.Equal("B-value", StrVal(Get(ft, "OriginalValue")));

            // Call 42..47: Retry succeeds cleanly.
            OkVoid(Put(ft, "Value", "A-retry"));
            OkVoid(Method(rs, "Update"));
            Assert.Equal(0, Int32Val(Get(rs, "EditMode")));
            Assert.Equal(0, Int32Val(Get(rs, "Status")));
            Assert.Equal(0, Int32Val(Get(cnErrs, "Count")));

            // Call 53..71: Move to externally deleted row ID=3 -> put fails 0x80004005 (3197 on IID_IRowset), Update S_OK, CancelUpdate, Resync 0x800A0CB3, Value GET fails 0x80040E23 (3167).
            OkVoid(Method(rs, "MoveNext"));
            OkVoid(Method(rs, "MoveNext"));
            Failure delPut = Fail(Put(ft, "Value", "A-on-deleted"));
            Assert.Equal(unchecked((int)0x80004005), delPut.Scode);
            Assert.Equal(IidRowset, delPut.ErrorInfoIid);
            OkVoid(Method(rs, "Update"));
            Assert.Equal(0, Int32Val(Get(rs, "EditMode")));
            Assert.Equal(0, Int32Val(Get(rs, "Status")));
            AssertConnectionError0(cnA, -2147467259, "3197", -105514571, AceSource, null, 5003197);

            OkVoid(Method(cnErrs, "Clear"));
            OkVoid(Method(rs, "CancelUpdate"));
            Assert.Equal(unchecked((int)0x800A0CB3), Fail(Method(rs, "Resync", 1, 1)).Scode);
            Assert.Equal(0, Int32Val(Get(rs, "Status")));

            Failure readDel = Fail(Get(ft, "Value"));
            Assert.Equal(unchecked((int)0x80040E23), readDel.Scode);
            Assert.Equal("Record is deleted.", readDel.Description);
            Assert.Equal(5003167, readDel.HelpContext);
            Assert.Equal(IidRowset, readDel.ErrorInfoIid);
            AssertConnectionError0(cnA, -2147217885, "3167", -66585593, AceSource, "Record is deleted.", 5003167);
            OkVoid(Method(rs, "Close"));
        }
        finally
        {
            OkVoid(Method(cnB, "Close"));
            OkVoid(Method(cnA, "Close"));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Ado_two_unpooled_connections_stale_cache_update_without_prior_read_still_raises_3197(bool isAccdb)
    {
        // Regression guard for CrossEngineVisibilityTests.VerifyTwoAdoConnections (vis-two-ado-txn-accdb / -mdb):
        // when cn1 commits an update to row 3 while cn2 holds a stale cache, rs2k moving to row 3 and writing
        // Field.Value without a prior Field.Value read must capture cn2's stale row in Edit() and fail 3197 on Update().
        string path = Path.Combine(_tempDir, isAccdb ? "stale-two-conn.accdb" : "stale-two-conn.mdb");
        DBEngineObject eng = CreateDaoEngine();
        DatabaseObject db0 = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, ";LANGID=0x0409;CP=1252;COUNTRY=0", isAccdb ? 128 : 64)));
        try
        {
            OkVoid(Method(db0, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V LONG, S TEXT(20))", 128));
            OkVoid(Method(db0, "Execute", "INSERT INTO T (ID, V, S) VALUES (1, 10, 'a1')", 128));
            OkVoid(Method(db0, "Execute", "INSERT INTO T (ID, V, S) VALUES (2, 20, 'a2')", 128));
            OkVoid(Method(db0, "Execute", "INSERT INTO T (ID, V, S) VALUES (3, 30, 'a3')", 128));
            OkVoid(Method(db0, "Execute", "INSERT INTO T (ID, V, S) VALUES (4, 40, 'a4')", 128));
        }
        finally
        {
            OkVoid(Method(db0, "Close"));
        }

        // Open two separate unpooled ADO sessions (distinct HostBindings, Mode=3).
        AdoConnectionObject cn1 = OpenAdoIsolated(path, mode: 3);
        AdoConnectionObject cn2 = OpenAdoIsolated(path, mode: 3);
        try
        {
            AdoRecordsetObject rs2k = CreateAdoRecordset();
            OkVoid(Put(rs2k, "CursorLocation", AdUseServer));
            OkVoid(Method(rs2k, "Open", "SELECT ID, V, S FROM T ORDER BY ID", cn2, AdOpenKeyset, AdLockOptimistic, AdCmdText));

            OkVoid(Method(cn1, "BeginTrans"));
            OkVoid(Method(cn1, "Execute", "UPDATE T SET V = 503 WHERE ID = 3", Missing(), 129));
            OkVoid(Method(cn1, "CommitTrans"));

            // Move to row 3 on rs2k without reading Field.Value first, stage 633, and Update -> must fail 0x80040E21 (3197).
            OkVoid(Method(rs2k, "MoveFirst"));
            OkVoid(Method(rs2k, "Move", 2));
            DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs2k, "Fields")));
            DispatchObject fV = Recover<DispatchObject>(Ok(Get(flds, "Item", "V")));
            OkVoid(Put(fV, "Value", 633));

            Failure staleUpd = Fail(Method(rs2k, "Update"));
            Assert.Equal(unchecked((int)0x80040E21), staleUpd.Scode);
            Assert.Equal(AceSource, staleUpd.Source);
            Assert.Equal(5003197, staleUpd.HelpContext);
            Assert.Equal(IidRowsetUpdate, staleUpd.ErrorInfoIid);
            AssertConnectionError0(cn2, -2147217887, "3197", -105514571, AceSource, null, 5003197);

            OkVoid(Method(rs2k, "CancelUpdate"));
            OkVoid(Method(rs2k, "Close"));
        }
        finally
        {
            OkVoid(Method(cn2, "Close"));
            OkVoid(Method(cn1, "Close"));
        }
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private (int Cols, int Rows, int FirstCell) RunForwardOnlyGetRows(DatabaseObject db, string sql, int count)
    {
        SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", sql, 8)));
        try
        {
            CallResult res = Ok(Method(rs, "GetRows", count));
            try
            {
                Assert.True(BoolVal(Get(rs, "EOF")));
                NativeVariant v = res.HasScalar ? res.Scalar : *res.Value!.Pointer;
                Assert.Equal(VarType.Array | VarType.Variant, v.Type);
                (int Lower, int Count)[] shape = SafeArrays.Shape(v.Pointer);
                Assert.Equal(2, shape.Length);
                int cols = shape[0].Count;
                int rows = shape[1].Count;
                NativeVariant* first = (NativeVariant*)SafeArrays.ElementPointer(v.Pointer, shape[0].Lower, shape[1].Lower);
                Assert.Equal(VarType.I4, first->Type);
                return (cols, rows, unchecked((int)first->Int64));
            }
            finally
            {
                res.ReleaseUntaken();
                res.Value?.Dispose();
            }
        }
        finally
        {
            OkVoid(Method(rs, "Close"));
        }
    }

    private string CreateQ93AdoDb(string fileName)
    {
        string path = Path.Combine(_tempDir, fileName);
        DBEngineObject eng = CreateDaoEngine();
        DatabaseObject db0 = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128)));
        try
        {
            OkVoid(Method(db0, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PrimaryKey PRIMARY KEY, K TEXT(20), V LONG)", 128));
            OkVoid(Method(db0, "Execute", "CREATE INDEX IX_K ON T (K)", 128));
            OkVoid(Method(db0, "Execute", "INSERT INTO T (ID, K, V) VALUES (10, 'apple', 100)", 128));
            OkVoid(Method(db0, "Execute", "INSERT INTO T (ID, K, V) VALUES (20, 'banana', 200)", 128));
            OkVoid(Method(db0, "Execute", "INSERT INTO T (ID, K, V) VALUES (30, 'banana', 300)", 128));
            OkVoid(Method(db0, "Execute", "INSERT INTO T (ID, K, V) VALUES (40, 'cherry', 400)", 128));
            OkVoid(Method(db0, "Execute", "INSERT INTO T (ID, K, V) VALUES (50, 'elder', 500)", 128));
        }
        finally
        {
            OkVoid(Method(db0, "Close"));
        }
        return path;
    }

    // =========================================================================
    // Wave 170: ADO client-cursor batch-optimistic Clone() Collect(VT_I4) GET
    // =========================================================================

    [Fact]
    public void Ado_client_batch_clone_collect_and_deleted_row_replay()
    {
        // Replays evidence/r-q93-ready-gate/ado-batch-edits-kept-pages-discriminator-accdb/r-q93-ready-gate.ado-batch-edits-kept-pages-discriminator-accdb.1c60aa37fc.a1.json
        // calls 4..106 (focusing on calls 49..105: Filter=1, Filter=3, Clone(), cl.Filter, cl.RecordCount, cl.Status, cl.Collect(0), cl.Collect(1)).
        string accdbPath = Path.Combine(_tempDir, "q93-p4-batch.accdb");
        DBEngineObject eng = CreateDaoEngine();
        DatabaseObject db0 = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", accdbPath, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128)));
        OkVoid(Method(db0, "Execute", "CREATE TABLE W (Id LONG CONSTRAINT PK_W PRIMARY KEY, V LONG, Name TEXT(20))", 128));
        OkVoid(Method(db0, "Execute", "INSERT INTO W (Id, V, Name) VALUES (1, 10, 'one')", 128));
        OkVoid(Method(db0, "Execute", "INSERT INTO W (Id, V, Name) VALUES (2, 20, 'two')", 128));
        OkVoid(Method(db0, "Execute", "INSERT INTO W (Id, V, Name) VALUES (3, 30, 'three')", 128));
        OkVoid(Method(db0, "Execute", "INSERT INTO W (Id, V, Name) VALUES (4, 40, 'four')", 128));
        OkVoid(Method(db0, "Close"));

        AdoConnectionObject cn = OpenAdo(accdbPath);
        try
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            OkVoid(Put(rs, "CursorLocation", AdUseClient));
            OkVoid(Method(rs, "Open", "SELECT Id, V, Name FROM W ORDER BY Id", cn, AdOpenStatic, AdLockBatchOptimistic, AdCmdText));
            Assert.Equal(4, Int32Val(Get(rs, "RecordCount")));

            DispatchObject fs = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
            DispatchObject fId = Recover<DispatchObject>(Ok(Get(fs, "Item", "Id")));
            DispatchObject fV = Recover<DispatchObject>(Ok(Get(fs, "Item", "V")));
            DispatchObject fN = Recover<DispatchObject>(Ok(Get(fs, "Item", "Name")));

            // Stage modified row 1, deleted row 2, modified row 3, new row 5 (calls 32..49).
            OkVoid(Put(fV, "Value", 11));
            OkVoid(Put(fN, "Value", "one_mod"));
            OkVoid(Method(rs, "Update"));
            Assert.Equal(2, Int32Val(Get(rs, "Status")));

            OkVoid(Method(rs, "MoveNext"));
            OkVoid(Method(rs, "Delete", 1));
            Assert.Equal(4, Int32Val(Get(rs, "Status")));

            OkVoid(Method(rs, "MoveNext"));
            OkVoid(Put(fV, "Value", 33));
            OkVoid(Put(fN, "Value", "three_mod"));
            OkVoid(Method(rs, "Update"));
            Assert.Equal(2, Int32Val(Get(rs, "Status")));

            OkVoid(Method(rs, "AddNew"));
            OkVoid(Put(fId, "Value", 5));
            OkVoid(Put(fV, "Value", 50));
            OkVoid(Put(fN, "Value", "five"));
            OkVoid(Method(rs, "Update"));
            Assert.Equal(1, Int32Val(Get(rs, "Status")));

            // Filter = adFilterPendingRecords (1) (calls 50..76).
            OkVoid(Put(rs, "Filter", 1));
            Assert.Equal(4, Int32Val(Get(rs, "RecordCount")));

            Assert.False(BoolVal(Get(rs, "EOF")));
            Assert.Equal(2, Int32Val(Get(rs, "Status")));
            Assert.Equal(1, Int32Val(Get(fId, "Value")));
            Assert.Equal(11, Int32Val(Get(fV, "Value")));
            Assert.Equal("one_mod", StrVal(Get(fN, "Value")));
            OkVoid(Method(rs, "MoveNext"));

            Assert.False(BoolVal(Get(rs, "EOF")));
            Assert.Equal(4, Int32Val(Get(rs, "Status")));
            Failure delFieldFail = Fail(Get(fId, "Value"));
            Assert.Equal(unchecked((int)0x80040E23), delFieldFail.Scode);
            Assert.Equal("Microsoft Cursor Engine", delFieldFail.Source);
            Assert.Equal("Row handle referred to a deleted row or a row marked for deletion.", delFieldFail.Description);
            Assert.True(delFieldFail.PublishesErrorInfo);
            // Unrecorded neighbour: Collect on a deleted row under Filter=1 stays refused as NotModelled.AdoCollectError.
            AssertNotModelled(Get(rs, "Collect", 0), "NotModelled.AdoCollectError");
            OkVoid(Method(rs, "MoveNext"));

            Assert.False(BoolVal(Get(rs, "EOF")));
            Assert.Equal(2, Int32Val(Get(rs, "Status")));
            Assert.Equal(3, Int32Val(Get(fId, "Value")));
            Assert.Equal(33, Int32Val(Get(fV, "Value")));
            Assert.Equal("three_mod", StrVal(Get(fN, "Value")));
            OkVoid(Method(rs, "MoveNext"));

            Assert.False(BoolVal(Get(rs, "EOF")));
            Assert.Equal(1, Int32Val(Get(rs, "Status")));
            Assert.Equal(5, Int32Val(Get(fId, "Value")));
            Assert.Equal(50, Int32Val(Get(fV, "Value")));
            Assert.Equal("five", StrVal(Get(fN, "Value")));
            OkVoid(Method(rs, "MoveNext"));
            Assert.True(BoolVal(Get(rs, "EOF")));

            // Filter = adFilterFetchedRecords (3), then back to 1 (calls 77..79).
            OkVoid(Put(rs, "Filter", 3));
            Assert.Equal(4, Int32Val(Get(rs, "RecordCount")));
            OkVoid(Put(rs, "Filter", 1));

            // Clone() and iterate cl.Status + cl.Collect(0) + cl.Collect(1) (calls 80..105).
            AdoRecordsetObject cl = Recover<AdoRecordsetObject>(Ok(Method(rs, "Clone")));
            Assert.Equal(0, Int32Val(Get(cl, "Filter")));
            Assert.Equal(4, Int32Val(Get(cl, "RecordCount")));

            (int status, int id, int v)[] expected =
            [
                (2, 1, 11),
                (2, 3, 33),
                (8, 4, 40),
                (1, 5, 50),
            ];
            for (int i = 0; i < expected.Length; i++)
            {
                Assert.False(BoolVal(Get(cl, "EOF")));
                Assert.Equal(expected[i].status, Int32Val(Get(cl, "Status")));
                Assert.Equal(expected[i].id, Int32Val(Get(cl, "Collect", 0)));
                Assert.Equal(expected[i].v, Int32Val(Get(cl, "Collect", 1)));
                OkVoid(Method(cl, "MoveNext"));
            }
            Assert.True(BoolVal(Get(cl, "EOF")));

            // Negative boundary at EOF.
            AssertNotModelled(Get(cl, "Collect", 0), "NotModelled.AdoCollectError");

            // cl.Filter = 1 -> RecordCount = 4 (calls 104..105); deleted row at index 1 keeps Collect refused by name.
            OkVoid(Put(cl, "Filter", 1));
            Assert.Equal(4, Int32Val(Get(cl, "RecordCount")));
            OkVoid(Method(cl, "MoveNext"));
            Assert.Equal(4, Int32Val(Get(cl, "Status")));
            AssertNotModelled(Get(cl, "Collect", 0), "NotModelled.AdoCollectError");

            // Negative boundaries on cl: non-VT_I4 index, out-of-range ordinal, Put Collect, zero-put AddNew, unposted put, disconnected.
            OkVoid(Put(cl, "Filter", 0));
            Assert.Equal(FailureKind.NotImplemented, Fail(Get(cl, "Collect", "Id")).Kind);
            Assert.Equal(FailureKind.NotImplemented, Fail(Get(cl, "Collect", (short)0)).Kind);
            AssertNotModelled(Get(cl, "Collect", 99), "NotModelled.AdoCollectError");
            AssertNotModelled(Get(cl, "Collect", -1), "NotModelled.AdoCollectError");
            Assert.Equal(FailureKind.NotImplemented, Fail(Put(cl, "Collect", 0, 123)).Kind);

            OkVoid(Method(cl, "AddNew"));
            Assert.Equal(FailureKind.NotImplemented, Fail(Get(cl, "Collect", 0)).Kind);
            OkVoid(Method(cl, "CancelUpdate"));

            OkVoid(Method(cl, "MoveFirst"));
            DispatchObject clFs = Recover<DispatchObject>(Ok(Get(cl, "Fields")));
            DispatchObject clFV = Recover<DispatchObject>(Ok(Get(clFs, "Item", "V")));
            OkVoid(Put(clFV, "Value", 999));
            Assert.Equal(FailureKind.NotImplemented, Fail(Get(cl, "Collect", 0)).Kind);
            OkVoid(Method(cl, "CancelUpdate"));

            OkVoid(Method(cl, "Close"));
            OkVoid(Method(rs, "Close"));

            // Negative boundary: fabricated connectionless client batch cursor (_activeConnection is null) stays refused.
            AdoRecordsetObject rsFab = CreateAdoRecordset();
            DispatchObject fabFields = Recover<DispatchObject>(Ok(Get(rsFab, "Fields")));
            OkVoid(Method(fabFields, "Append", "Id", 3));
            OkVoid(Method(rsFab, "Open"));
            OkVoid(Method(rsFab, "AddNew"));
            OkVoid(Put(Recover<DispatchObject>(Ok(Get(fabFields, "Item", "Id"))), "Value", 1));
            OkVoid(Method(rsFab, "Update"));
            Assert.Equal(FailureKind.NotImplemented, Fail(Get(rsFab, "Collect", 0)).Kind);
            OkVoid(Method(rsFab, "Close"));

            // Negative boundary: client non-batch cursor (LockType=3 adLockOptimistic) stays refused.
            AdoRecordsetObject rsOpt = CreateAdoRecordset();
            OkVoid(Put(rsOpt, "CursorLocation", AdUseClient));
            OkVoid(Method(rsOpt, "Open", "SELECT Id, V, Name FROM W ORDER BY Id", cn, AdOpenStatic, AdLockOptimistic, AdCmdText));
            Assert.Equal(FailureKind.NotImplemented, Fail(Get(rsOpt, "Collect", 0)).Kind);
            OkVoid(Method(rsOpt, "Close"));
        }
        finally
        {
            OkVoid(Method(cn, "Close"));
        }

        // Negative boundary: Jet 4 MDB client batch cursor (3, 3, 4) stays refused.
        string mdbPath = Path.Combine(_tempDir, "q93-p4-batch.mdb");
        DatabaseObject mdb0 = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", mdbPath, ";LANGID=0x0409;CP=1252;COUNTRY=0", 64)));
        OkVoid(Method(mdb0, "Execute", "CREATE TABLE W (Id LONG CONSTRAINT PK_W PRIMARY KEY, V LONG, Name TEXT(20))", 128));
        OkVoid(Method(mdb0, "Execute", "INSERT INTO W (Id, V, Name) VALUES (1, 10, 'one')", 128));
        OkVoid(Method(mdb0, "Close"));

        AdoConnectionObject cnMdb = OpenAdo(mdbPath);
        try
        {
            AdoRecordsetObject rsMdb = CreateAdoRecordset();
            OkVoid(Put(rsMdb, "CursorLocation", AdUseClient));
            OkVoid(Method(rsMdb, "Open", "SELECT Id, V, Name FROM W ORDER BY Id", cnMdb, AdOpenStatic, AdLockBatchOptimistic, AdCmdText));
            Assert.Equal(FailureKind.NotImplemented, Fail(Get(rsMdb, "Collect", 0)).Kind);
            OkVoid(Method(rsMdb, "Close"));
        }
        finally
        {
            OkVoid(Method(cnMdb, "Close"));
        }
    }

    private DBEngineObject CreateDaoEngine()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, DBEngineObject.Create(_daoBinding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        return ComObject.Recover<DBEngineObject>(ptr);
    }

    private AdoConnectionObject OpenAdo(string dbPath)
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoConnectionObject.Create(_adoBinding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        AdoConnectionObject cn = ComObject.Recover<AdoConnectionObject>(ptr);
        OkVoid(Put(cn, "Provider", AceProvider));
        DispatchObject props = Recover<DispatchObject>(Ok(Get(cn, "Properties")));
        DispatchObject ds = Recover<DispatchObject>(Ok(Get(props, "Item", "Data Source")));
        OkVoid(Put(ds, "Value", dbPath));
        OkVoid(Method(cn, "Open"));
        return cn;
    }

    private AdoConnectionObject OpenAdoIsolated(string dbPath, int mode)
    {
        var isolatedBinding = new HostBinding(unchecked((uint)(0xAD16_5000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoConnectionObject.Create(isolatedBinding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        AdoConnectionObject cn = ComObject.Recover<AdoConnectionObject>(ptr);
        OkVoid(Put(cn, "Provider", AceProvider));
        OkVoid(Put(cn, "Mode", mode));
        DispatchObject props = Recover<DispatchObject>(Ok(Get(cn, "Properties")));
        DispatchObject ds = Recover<DispatchObject>(Ok(Get(props, "Item", "Data Source")));
        OkVoid(Put(ds, "Value", dbPath));
        OkVoid(Method(cn, "Open"));
        return cn;
    }

    private AdoRecordsetObject CreateAdoRecordset()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoRecordsetObject.Create(_adoBinding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        return ComObject.Recover<AdoRecordsetObject>(ptr);
    }

    private string CopyArtifact(string sha256, string fileName)
    {
        string dst = Path.Combine(_tempDir, fileName);
        File.WriteAllBytes(dst, ArtifactStore.ForRepository(RepoRoot()).ReadAll(sha256));
        return dst;
    }

    private static string RepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CalcDb.slnx")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new DirectoryNotFoundException("CalcDb.slnx not found");
    }

    private void AssertConnectionError0(
        AdoConnectionObject cn,
        int expectedNumber,
        string expectedSqlState,
        int expectedNativeError,
        string expectedSource,
        string? expectedDescription,
        int expectedHelpContext)
    {
        DispatchObject errs = Recover<DispatchObject>(Ok(Get(cn, "Errors")));
        Assert.Equal(1, Int32Val(Get(errs, "Count")));
        DispatchObject err = Recover<DispatchObject>(Ok(Get(errs, "Item", 0)));
        Assert.Equal(expectedNumber, Int32Val(Get(err, "Number")));
        Assert.Equal(expectedSqlState, StrVal(Get(err, "SQLState")));
        Assert.Equal(expectedNativeError, Int32Val(Get(err, "NativeError")));
        Assert.Equal(expectedSource, StrVal(Get(err, "Source")));
        if (expectedDescription is not null)
        {
            Assert.Equal(expectedDescription, StrVal(Get(err, "Description")));
        }
        Assert.Equal(expectedHelpContext, Int32Val(Get(err, "HelpContext")));
    }

    private T Recover<T>(CallResult r) where T : ComObject
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        Assert.True(r.HasScalar && (VarType)r.Scalar.Vt == VarType.Dispatch, "Expected VT_DISPATCH");
        Assert.NotEqual(0, r.Scalar.Pointer);
        T obj = ComObject.Recover<T>(r.Scalar.Pointer);
        _held.Add(r.Scalar.Pointer);
        return obj;
    }

    private static CallResult Ok(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        return r;
    }

    private static void OkVoid(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        r.ReleaseUntaken();
        r.Value?.Dispose();
    }

    private static Failure Fail(CallResult r)
    {
        Assert.NotNull(r.Failure);
        return r.Failure!;
    }

    private static void AssertNotModelled(CallResult r, string expectedName)
    {
        Failure f = Fail(r);
        Assert.Equal(FailureKind.NotModelled, f.Kind);
        Assert.Equal(HResults.E_NOTIMPL, f.Scode);
        Assert.StartsWith(expectedName, f.Description, StringComparison.Ordinal);
    }

    private CallResult Get(DispatchObject obj, string member, params object?[] args) =>
        Invoke(obj, member, InvokeKind.PropertyGet, args);

    private CallResult Put(DispatchObject obj, string member, params object?[] args) =>
        Invoke(obj, member, InvokeKind.PropertyPut, args);

    private CallResult Method(DispatchObject obj, string member, params object?[] args) =>
        Invoke(obj, member, InvokeKind.Method, args);

    private static object Missing() => MissingArg.Instance;

    private sealed class MissingArg
    {
        public static readonly MissingArg Instance = new();
    }

    private CallResult Invoke(DispatchObject target, string member, InvokeKind kind, object?[] args)
    {
        MemberDecl decl = target.Declaration.Member(member, kind);
        nint[] cells = new nint[decl.Parameters.Count];
        for (int i = 0; i < args.Length; i++)
        {
            cells[i] = Arg(args[i]);
        }
        return target.Run(decl, cells);
    }

    private nint Arg(object? value)
    {
        NativeVariant* cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        _cells.Add((nint)cell);
        switch (value)
        {
            case null:
                cell->Vt = (ushort)VarType.Null;
                break;
            case MissingArg:
                cell->Vt = (ushort)VarType.Error;
                cell->Int64 = unchecked((int)0x80020004);
                break;
            case bool b:
                cell->Vt = (ushort)VarType.Bool;
                cell->Int64 = b ? -1 : 0;
                break;
            case int i:
                cell->Vt = (ushort)VarType.I4;
                cell->Int64 = i;
                break;
            case short s:
                cell->Vt = (ushort)VarType.I2;
                cell->Int64 = s;
                break;
            case string str:
                nint bstr = Marshal.StringToBSTR(str);
                _bstrs.Add(bstr);
                cell->Vt = (ushort)VarType.Bstr;
                cell->Pointer = bstr;
                break;
            case ComObject obj:
                nint disp;
                Assert.Equal(HResults.S_OK, obj.QueryInterface(ComIids.IDispatch, &disp));
                _held.Add(disp);
                cell->Vt = (ushort)VarType.Dispatch;
                cell->Pointer = disp;
                break;
            default:
                throw new NotSupportedException($"Unsupported argument type {value.GetType()}");
        }
        return (nint)cell;
    }

    private static bool IsNullVal(CallResult r)
    {
        Ok(r);
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        bool isNull = v.Type == VarType.Null;
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return isNull;
    }

    private static int Int32Val(CallResult r)
    {
        Ok(r);
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.I4, v.Type);
        int val = unchecked((int)v.Int64);
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return val;
    }

    private static short Int16Val(CallResult r)
    {
        Ok(r);
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.I2, v.Type);
        short val = unchecked((short)v.Int64);
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return val;
    }

    private static bool BoolVal(CallResult r)
    {
        Ok(r);
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.Bool, v.Type);
        bool val = unchecked((short)v.Int64) != 0;
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return val;
    }

    private static string StrVal(CallResult r)
    {
        Ok(r);
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.Bstr, v.Type);
        string val = v.Pointer == 0 ? "" : new(Bstrs.Chars(v.Pointer));
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return val;
    }
}
