using System.Runtime.InteropServices;
using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Odbc;
using CalcDb.Com.OleDb;
using CalcDb.Format;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Storage.Windows;
using Microsoft.Win32.SafeHandles;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 211 Track 1 (<c>W-13/large-file-com-and-lock</c>, Book v1.2 Extension Addendum A-04 §§2–4, 6.6;
/// <c>D-LARGE-2</c>, <c>D-LARGE-3</c>, <c>D-LARGE-4</c>, <c>Astra C1</c>, <c>Astra C2</c>, <c>T-LARGE-01</c>,
/// <c>T-LARGE-02</c>, <c>T-LARGE-04</c>, <c>T-LARGE-11</c>, <c>T-LARGE-15</c>):
/// <list type="bullet">
///   <item><c>DBEngine.CreateDatabase</c> <c>;LANGID=...;CalcDbLargeFile=1|0</c> matrix (42-page inline 63 B
///     <c>CalcDbLargeMode=True</c>, standalone <c>DAO 3424</c>, <c>0x20000000</c>/<c>0x40000000</c> <c>DAO 3001</c>,
///     Jet 4 MDB <c>DAO 3001</c>, last-wins duplicate tokens, invalid value <c>DAO 3001</c>).</item>
///   <item><c>Database.Properties("CalcDbLargeMode")</c> read/write/delete, <c>DAO 3246</c> in <c>BeginTrans</c>,
///     <c>DAO 3219</c> disabling on <c>LargeActive</c>, and <c>DAO 3001</c> on Jet 4 MDB.</item>
///   <item><c>Astra C1</c> unsealed oversized (<c>&gt; 524,287</c> pages, bit <c>0x80</c> clear) shared-RW refusal
///     across DAO, OLE DB, and ODBC, read-only inspection admission, and explicit exclusive recovery sealing via
///     <see cref="LargeFileSealTool.SealExplicitly"/>.</item>
///   <item><c>Astra C2</c> live two-phase seal on <see cref="ComDatabaseSession"/>: peer-held <c>DAO 3704</c> block
///     (0 bytes modified) vs clean exclusive seal + post-seal monotonicity across transaction rollback.</item>
///   <item>OLE DB and ODBC admission of sealed <c>LargeActive</c> ACCDBs and benign <c>;CalcDbLargeFile=1|0</c> tokens.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave211LargeFileComAndLockTests : ComManagedTestBase
{
    private const uint FsctlSetSparse = 0x000900C4;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        nint lpInBuffer,
        uint nInBufferSize,
        nint lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        nint lpOverlapped);

    private static void GrowSparseAccdbBeyondStandardCeiling(string path, ulong targetPages)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        _ = DeviceIoControl(fs.SafeFileHandle, FsctlSetSparse, 0, 0, 0, 0, out _, 0);
        fs.SetLength(checked((long)(targetPages * 4096UL)));
        fs.Flush(flushToDisk: true);
    }

    // -------------------------------------------------------------------------
    // 1. CreateDatabase & CompactDatabase ;CalcDbLargeFile=1|0 matrix (lfm-opts-create-matrix-accdb 2c8268e005.a1)
    // -------------------------------------------------------------------------

    [Fact]
    public void CreateDatabase_CalcDbLargeFile_matrix_matches_sealed_evidence_and_A04_rules()
    {
        DBEngineObject eng = CreateDaoEngine(fresh: true);

        // (a) ;LANGID=...;CalcDbLargeFile=1 -> exact 42-page LargeCapable ACCDB with 63-byte inline CalcDbLargeMode=True (0xFF).
        string largePath = TempPath(".accdb");
        DatabaseObject dbLarge = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", largePath, DbLangGeneral + ";CalcDbLargeFile=1", DbVersion120)));
        Assert.Equal(LargeFileState.LargeCapable, dbLarge.Session.LargeFileState);
        Assert.False(dbLarge.Profile.IsLargeFileSealed);
        Assert.Equal(42UL, dbLarge.Session.PageCount);
        DispatchObject largeProps = Recover<DispatchObject>(Ok(Get(dbLarge, "Properties")));
        DispatchObject largeProp = Item(largeProps, LargeFileMode.LargeModePropertyName);
        Assert.True(BoolValue(Ok(Get(largeProp, "Value"))));
        Ok(Method(dbLarge, "Close"));
        Assert.Equal(42L * 4096L, new FileInfo(largePath).Length);
        Assert.Equal((byte)0x02, File.ReadAllBytes(largePath)[20]);

        // (b) ;LANGID=...;CalcDbLargeFile=0 -> Standard ACCDB (no CalcDbLargeMode property).
        string stdPath = TempPath(".accdb");
        DatabaseObject dbStd = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", stdPath, DbLangGeneral + ";CalcDbLargeFile=0", DbVersion120)));
        Assert.Equal(LargeFileState.Standard, dbStd.Session.LargeFileState);
        Ok(Method(dbStd, "Close"));

        // (c) Duplicate / conflicting tokens use last-wins (=1;=0 -> Standard; =0;=1 -> LargeCapable; =1;=1 -> LargeCapable).
        string last0Path = TempPath(".accdb");
        DatabaseObject dbLast0 = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", last0Path, DbLangGeneral + ";CalcDbLargeFile=1;CalcDbLargeFile=0", DbVersion120)));
        Assert.Equal(LargeFileState.Standard, dbLast0.Session.LargeFileState);
        Ok(Method(dbLast0, "Close"));

        string last1Path = TempPath(".accdb");
        DatabaseObject dbLast1 = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", last1Path, DbLangGeneral + ";CalcDbLargeFile=0;CalcDbLargeFile=1", DbVersion120)));
        Assert.Equal(LargeFileState.LargeCapable, dbLast1.Session.LargeFileState);
        Ok(Method(dbLast1, "Close"));

        string dup1Path = TempPath(".accdb");
        DatabaseObject dbDup1 = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", dup1Path, DbLangGeneral + ";CalcDbLargeFile=1;CalcDbLargeFile=1", DbVersion120)));
        Assert.Equal(LargeFileState.LargeCapable, dbDup1.Session.LargeFileState);
        Ok(Method(dbDup1, "Close"));

        // (d) Standalone ;CalcDbLargeFile=1|0 without ;LANGID fails DAO 3424 (lfm-opts-create-matrix-accdb 2c8268e005.a1).
        string noLang1 = TempPath(".accdb");
        AssertDaoError(Method(eng, "CreateDatabase", noLang1, ";CalcDbLargeFile=1", DbVersion120), 3424);
        Assert.False(File.Exists(noLang1));

        string noLang0 = TempPath(".accdb");
        AssertDaoError(Method(eng, "CreateDatabase", noLang0, ";CalcDbLargeFile=0", DbVersion120), 3424);
        Assert.False(File.Exists(noLang0));

        // (e) Invalid value ;CalcDbLargeFile=2 fails DAO 3001 (A-04 §3.2).
        string badValPath = TempPath(".accdb");
        AssertDaoError(Method(eng, "CreateDatabase", badValPath, DbLangGeneral + ";CalcDbLargeFile=2", DbVersion120), 3001);
        Assert.False(File.Exists(badValPath));

        // (f) High Option flags 0x20000000 / 0x40000000 (alone or combined) fail DAO 3001 (lfm-opts-create-matrix-accdb 2c8268e005.a1).
        foreach (int opt in new[] { 0x2000_0000, 0x4000_0000, 128 | 0x2000_0000, 128 | 0x4000_0000, 128 | 0x6000_0000, 64 | 0x2000_0000 })
        {
            string optPath = TempPath(".accdb");
            AssertDaoError(Method(eng, "CreateDatabase", optPath, DbLangGeneral, opt), 3001);
            Assert.False(File.Exists(optPath));
        }

        // (g) Jet 4 MDB (dbVersion40 = 64) with ;CalcDbLargeFile=1 fails DAO 3001 (A-04 D-LARGE-1).
        string mdbPath = TempPath(".mdb");
        AssertDaoError(Method(eng, "CreateDatabase", mdbPath, DbLangGeneral + ";CalcDbLargeFile=1", DbVersion40), 3001);
        Assert.False(File.Exists(mdbPath));

        // (h) OpenDatabase Connect string accepts & strips ;CalcDbLargeFile=1|0 cleanly; invalid value fails DAO 3001.
        DatabaseObject reopened = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", largePath, false, false, ";CalcDbLargeFile=1")));
        Assert.Equal(LargeFileState.LargeCapable, reopened.Session.LargeFileState);
        Ok(Method(reopened, "Close"));
        AssertDaoError(Method(eng, "OpenDatabase", largePath, false, false, ";CalcDbLargeFile=2"), 3001);

        // (i) CompactDatabase accepts standalone ;CalcDbLargeFile=1|0, rejects 0x20000000/0x40000000, =2, and Jet 4 opt-in with DAO 3001.
        string cmpOk = TempPath(".accdb");
        Ok(Method(eng, "CompactDatabase", stdPath, cmpOk, ";CalcDbLargeFile=1"));
        Assert.True(File.Exists(cmpOk));
        AssertDaoError(Method(eng, "CompactDatabase", stdPath, TempPath(".accdb"), ";CalcDbLargeFile=2"), 3001);
        AssertDaoError(Method(eng, "CompactDatabase", stdPath, TempPath(".accdb"), DbLangGeneral, 0x2000_0000), 3001);
        AssertDaoError(Method(eng, "CompactDatabase", stdPath, TempPath(".accdb"), DbLangGeneral, 0x4000_0000), 3001);
        AssertDaoError(Method(eng, "CompactDatabase", stdPath, TempPath(".mdb"), ";CalcDbLargeFile=1", DbVersion40), 3001);
    }

    // -------------------------------------------------------------------------
    // 2. Database.Properties("CalcDbLargeMode") lifecycle + 3246 / 3219 / 3001
    // -------------------------------------------------------------------------

    [Fact]
    public void Database_Properties_CalcDbLargeMode_enforces_3246_in_txn_3219_on_LargeActive_and_3001_on_MDB()
    {
        string accdbPath = TempPath(".accdb");
        string mdbPath = TempPath(".mdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);

        // (a) Standard ACCDB -> Append CalcDbLargeMode=True transitions live session to LargeCapable.
        DatabaseObject db = CreateDaoDatabase(accdbPath, options: DbVersion120, engine: eng);
        Assert.Equal(LargeFileState.Standard, db.Session.LargeFileState);

        // Mutating inside BeginTrans fails DAO 3246 (A-04 §2.2).
        DispatchObject ws = db.Workspace;
        Ok(Method(ws, "BeginTrans"));
        DispatchObject propsInTxn = Recover<DispatchObject>(Ok(Get(db, "Properties")));
        DispatchObject propInTxn = Recover<DispatchObject>(Ok(Method(db, "CreateProperty", LargeFileMode.LargeModePropertyName, 1, true)));
        AssertDaoError(Method(propsInTxn, "Append", propInTxn), 3246);
        Ok(Method(ws, "Rollback"));

        // Outside transaction: Append succeeds and updates live LargeFileState -> LargeCapable.
        DispatchObject props = Recover<DispatchObject>(Ok(Get(db, "Properties")));
        DispatchObject prop = Recover<DispatchObject>(Ok(Method(db, "CreateProperty", LargeFileMode.LargeModePropertyName, 1, true)));
        Ok(Method(props, "Append", prop));
        Assert.Equal(LargeFileState.LargeCapable, db.Session.LargeFileState);

        // Toggle to False -> back to Standard; toggle back to True -> LargeCapable.
        DispatchObject liveProp = Item(props, LargeFileMode.LargeModePropertyName);
        Ok(Put(liveProp, "Value", false));
        Assert.Equal(LargeFileState.Standard, db.Session.LargeFileState);
        Ok(Put(liveProp, "Value", true));
        Assert.Equal(LargeFileState.LargeCapable, db.Session.LargeFileState);

        // Seal to LargeActive -> disabling or deleting CalcDbLargeMode MUST fail DAO 3219 (A-04 §3.1)!
        LargeFileSealOutcome seal = db.Session.TrySealLargeFileMode();
        Assert.True(seal.Succeeded);
        Assert.Equal(LargeFileState.LargeActive, db.Session.LargeFileState);
        AssertDaoError(Put(liveProp, "Value", false), 3219);
        AssertDaoError(Method(props, "Delete", LargeFileMode.LargeModePropertyName), 3219);
        Ok(Method(db, "Close"));

        // (b) Jet 4 MDB refuses CalcDbLargeMode property append with DAO 3001 (A-04 D-LARGE-1).
        DatabaseObject mdb = CreateDaoDatabase(mdbPath, options: DbVersion40, engine: eng);
        DispatchObject mdbProps = Recover<DispatchObject>(Ok(Get(mdb, "Properties")));
        DispatchObject mdbProp = Recover<DispatchObject>(Ok(Method(mdb, "CreateProperty", LargeFileMode.LargeModePropertyName, 1, true)));
        AssertDaoError(Method(mdbProps, "Append", mdbProp), 3001);
        Ok(Method(mdb, "Close"));
    }

    // -------------------------------------------------------------------------
    // 3. Astra C1: UnsealedOversizedRecovery shared-RW refusal + explicit exclusive recovery seal
    // -------------------------------------------------------------------------

    [Fact]
    public void AstraC1_unsealed_oversized_accdb_refuses_shared_RW_across_DAO_OLEDB_ODBC_admits_RO_and_seals_via_tool()
    {
        string path = TempPath(".accdb");
        DBEngineObject engSetup = CreateDaoEngine(fresh: true);
        DatabaseObject setup = Recover<DatabaseObject>(Ok(Method(engSetup, "CreateDatabase", path, DbLangGeneral + ";CalcDbLargeFile=1", DbVersion120)));
        Ok(Method(setup, "Execute", "CREATE TABLE Items (ID LONG CONSTRAINT PK_Items PRIMARY KEY, Label TEXT(40))", 128));
        Ok(Method(setup, "Execute", "INSERT INTO Items VALUES (1, 'alpha')", 128));
        Ok(Method(setup, "Close"));

        // Grow sparse file beyond ACE's 524,287-page wall WITHOUT setting Page 0 bit 0x80 -> Astra C1 UnsealedOversizedRecovery!
        GrowSparseAccdbBeyondStandardCeiling(path, LargeFileMode.StandardMaxPages + 13UL);

        LargeFileAdmissionDecision statusBefore = LargeFileSealTool.InspectStatus(path);
        Assert.Equal(LargeFileState.UnsealedOversizedRecovery, statusBefore.State);
        Assert.False(statusBefore.AllowsSharedReadWrite);
        Assert.True(statusBefore.AllowsReadOnlyInspection);
        Assert.True(statusBefore.AllowsExclusiveRecoveryAndSeal);

        // (a) DAO shared RW open MUST be refused with DAO 3049!
        DBEngineObject eng1 = CreateDaoEngine(fresh: true);
        AssertDaoError(Method(eng1, "OpenDatabase", path, false, false), 3049);

        // (b) OLE DB shared RW open MUST be refused with E_FAIL + Refused.UnsealedOversizedRecovery!
        int oleRwHr = TryOpenOleDb(path, OleDbConstants.DB_MODE_READWRITE, providerString: null, out nint oleRwDso, out string? oleRefusal);
        try
        {
            Assert.Equal(OleDbHResults.E_FAIL, oleRwHr);
            Assert.Equal("Refused.UnsealedOversizedRecovery", oleRefusal);
        }
        finally
        {
            ReleaseIfNonZero(oleRwDso);
        }

        // (c) ODBC shared RW open MUST be refused with Refused.UnsealedOversizedRecovery!
        Assert.False(OdbcOpenDatabase.TryOpen(path, "", isReadOnly: false, isTableInUse: null, out OdbcOpenDatabase? odbcRw, out _, out _, out _, out string? odbcRefusal));
        Assert.Null(odbcRw);
        Assert.Equal("Refused.UnsealedOversizedRecovery", odbcRefusal);

        // (d) Read-only inspection IS admitted across DAO, OLE DB, and ODBC; joining DAO RO with shared RW MUST refuse 3049!
        DatabaseObject daoRo = OpenDaoPath(path, exclusive: false, readOnly: true, engine: eng1);
        Assert.Equal(LargeFileState.UnsealedOversizedRecovery, daoRo.Session.LargeFileState);
        AssertDaoError(Method(eng1, "OpenDatabase", path, false, false), 3049);

        // While DAO RO holds the file open, LargeFileSealTool.SealExplicitly MUST fail ExclusiveDenied (DAO 3704), 0 bytes modified!
        LargeFileSealOutcome blockedSeal = LargeFileSealTool.SealExplicitly(path);
        Assert.False(blockedSeal.Succeeded);
        Assert.Equal(LargeFileSealOutcomeKind.ExclusiveDenied, blockedSeal.Kind);
        Assert.Equal(MutationError.ExclusiveAccessRequired, blockedSeal.Error!.Value.Number);
        Assert.False(blockedSeal.Page0SealDurablyFlushed);
        Assert.Equal((byte)0x02, ReadPage0VersionByte(path));
        Ok(Method(daoRo, "Close"));

        // OLE DB and ODBC read-only inspection succeed cleanly.
        int oleRoHr = TryOpenOleDb(path, OleDbConstants.DB_MODE_READ, providerString: ";CalcDbLargeFile=1", out nint oleRoDso, out _);
        try
        {
            Assert.Equal(HResults.S_OK, oleRoHr);
            OleDbDataSourceObject dso = ComObject.Recover<OleDbDataSourceObject>(oleRoDso);
            Assert.Equal(LargeFileState.UnsealedOversizedRecovery, dso.Database!.Session.LargeFileState);
        }
        finally
        {
            ReleaseIfNonZero(oleRoDso);
        }

        Assert.True(OdbcOpenDatabase.TryOpen(path, "", isReadOnly: true, isTableInUse: null, out OdbcOpenDatabase? odbcRo, out _, out _, out _, out _));
        Assert.NotNull(odbcRo);
        Assert.Equal(LargeFileState.UnsealedOversizedRecovery, odbcRo!.Session.LargeFileState);
        odbcRo.Dispose();

        // (e) Explicit exclusive recovery seal via LargeFileSealTool.SealExplicitly succeeds when unheld!
        LargeFileSealOutcome recoveredSeal = LargeFileSealTool.SealExplicitly(path);
        Assert.True(recoveredSeal.Succeeded);
        Assert.Equal(LargeFileSealOutcomeKind.Sealed, recoveredSeal.Kind);
        Assert.True(recoveredSeal.Page0SealDurablyFlushed);
        Assert.Equal((byte)0x82, ReadPage0VersionByte(path));

        LargeFileAdmissionDecision statusAfter = LargeFileSealTool.InspectStatus(path);
        Assert.Equal(LargeFileState.LargeActive, statusAfter.State);
        Assert.True(statusAfter.AllowsSharedReadWrite);

        // (f) Now DAO shared RW, OLE DB shared RW (with ;CalcDbLargeFile=1), and ODBC shared RW ALL admit the sealed LargeActive ACCDB!
        DBEngineObject eng2 = CreateDaoEngine(fresh: true);
        DatabaseObject daoActive = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng2);
        Assert.Equal(LargeFileState.LargeActive, daoActive.Session.LargeFileState);
        Assert.Equal(LargeFileMode.LargeFileMaxExtentBytes, daoActive.Session.ExtentPolicy.CurrentMaxExtentBytes);
        Ok(Method(daoActive, "Execute", "INSERT INTO Items VALUES (2, 'beta')", 128));
        Ok(Method(daoActive, "Close"));

        int oleActiveHr = TryOpenOleDb(path, OleDbConstants.DB_MODE_READWRITE, providerString: ";CalcDbLargeFile=1", out nint oleActiveDso, out _);
        try
        {
            Assert.Equal(HResults.S_OK, oleActiveHr);
            OleDbDataSourceObject dso = ComObject.Recover<OleDbDataSourceObject>(oleActiveDso);
            Assert.Equal(LargeFileState.LargeActive, dso.Database!.Session.LargeFileState);
        }
        finally
        {
            ReleaseIfNonZero(oleActiveDso);
        }

        Assert.True(OdbcOpenDatabase.TryOpen(path, "", isReadOnly: false, isTableInUse: null, out OdbcOpenDatabase? odbcActive, out _, out _, out _, out _));
        Assert.NotNull(odbcActive);
        Assert.Equal(LargeFileState.LargeActive, odbcActive!.Session.LargeFileState);
        odbcActive.Dispose();
    }

    // -------------------------------------------------------------------------
    // 4. Astra C2: Live two-phase seal on ComDatabaseSession (peer 3704 vs clean seal + rollback monotonicity)
    // -------------------------------------------------------------------------

    [Fact]
    public void AstraC2_live_session_two_phase_seal_blocks_with_3704_when_peer_holds_file_and_seals_monotonically_when_clear()
    {
        string path = TempPath(".accdb");
        DBEngineObject engSetup = CreateDaoEngine(fresh: true);
        DatabaseObject setup = Recover<DatabaseObject>(Ok(Method(engSetup, "CreateDatabase", path, DbLangGeneral + ";CalcDbLargeFile=1", DbVersion120)));
        Ok(Method(setup, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V LONG)", 128));
        Ok(Method(setup, "Execute", "INSERT INTO T VALUES (1, 10)", 128));
        Ok(Method(setup, "Close"));

        // Open shared session 1 (CalcDb).
        DBEngineObject eng1 = CreateDaoEngine(fresh: true);
        DatabaseObject db1 = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng1);
        Assert.Equal(LargeFileState.LargeCapable, db1.Session.LargeFileState);

        // Simulate an external peer holding .accdb open (like ACE 16 with FILE_SHARE_READ | FILE_SHARE_WRITE).
        OpenResult peerOpen = WindowsFile.Open(path, Admission.SharedReadWrite);
        Assert.True(peerOpen.Succeeded);
        using (WindowsFile peerHandle = peerOpen.File!)
        {
            LargeFileSealOutcome denied = db1.Session.TrySealLargeFileMode();
            Assert.False(denied.Succeeded);
            Assert.Equal(LargeFileSealOutcomeKind.ExclusiveDenied, denied.Kind);
            Assert.Equal(MutationError.ExclusiveAccessRequired, denied.Error!.Value.Number);
            Assert.False(denied.Page0SealDurablyFlushed);
            Assert.Equal(LargeFileState.LargeCapable, db1.Session.LargeFileState);
            Assert.Equal((byte)0x02, ReadPage0VersionByte(path));
        }

        // Session 1 remains completely healthy after the refused seal attempt!
        Ok(Method(db1, "Execute", "INSERT INTO T VALUES (2, 20)", 128));

        // Now with no peer holding .accdb, live two-phase seal transitions shared db1 -> exclusive FILE_SHARE_NONE -> Page 0 0x82 flush -> shared reopen -> fresh base rebase!
        LargeFileSealOutcome sealedOutcome = db1.Session.TrySealLargeFileMode();
        Assert.True(sealedOutcome.Succeeded);
        Assert.Equal(LargeFileSealOutcomeKind.Sealed, sealedOutcome.Kind);
        Assert.True(sealedOutcome.Page0SealDurablyFlushed);
        Assert.Equal(LargeFileState.LargeActive, db1.Session.LargeFileState);
        Assert.True(db1.Profile.IsLargeFileSealed);
        Assert.Equal(LargeFileMode.LargeFileMaxExtentBytes, db1.Session.ExtentPolicy.CurrentMaxExtentBytes);
        Assert.Equal((byte)0x82, ReadPage0VersionByte(path));

        // Astra C2 monotonicity: rolling back a subsequent transaction NEVER clears Page 0 bit 0x80!
        DispatchObject ws = db1.Workspace;
        Ok(Method(ws, "BeginTrans"));
        Ok(Method(db1, "Execute", "INSERT INTO T VALUES (3, 30)", 128));
        Ok(Method(ws, "Rollback"));
        Assert.Equal((byte)0x82, ReadPage0VersionByte(path));
        Assert.Equal(LargeFileState.LargeActive, db1.Session.LargeFileState);
        Ok(Method(db1, "Close"));

        // Reopen and verify row 2 persisted, row 3 rolled back, and Page 0 seal stayed monotonic!
        DBEngineObject eng2 = CreateDaoEngine(fresh: true);
        DatabaseObject db2 = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng2);
        Assert.Equal(LargeFileState.LargeActive, db2.Session.LargeFileState);
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db2, "OpenRecordset", "SELECT COUNT(*) AS C FROM T")));
        DispatchObject fields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject cField = Item(fields, "C");
        Assert.Equal(2, Int32Value(Ok(Get(cField, "Value"))));
        Ok(Method(rs, "Close"));
        Ok(Method(db2, "Close"));
    }

    [Fact]
    public void Odbc_DriverConnectW_ignores_CalcDbLargeFile_token_and_admits_sealed_LargeActive_accdb()
    {
        string path = TempPath(".accdb");
        DBEngineObject engSetup = CreateDaoEngine(fresh: true);
        DatabaseObject setup = Recover<DatabaseObject>(Ok(Method(engSetup, "CreateDatabase", path, DbLangGeneral + ";CalcDbLargeFile=1", DbVersion120)));
        Ok(Method(setup, "Execute", "CREATE TABLE K (ID LONG CONSTRAINT PK_K PRIMARY KEY)", 128));
        Ok(Method(setup, "Execute", "INSERT INTO K VALUES (42)", 128));
        Ok(Method(setup, "Close"));

        LargeFileSealOutcome sealedRes = LargeFileSealTool.SealExplicitly(path);
        Assert.True(sealedRes.Succeeded);
        Assert.Equal((byte)0x82, ReadPage0VersionByte(path));

        // Connect via OdbcConnectionString with ;CalcDbLargeFile=1 token.
        string rawConn = $"Driver={{Microsoft Access Driver (*.mdb, *.accdb)}};DBQ={path};CalcDbLargeFile=1;";
        Assert.True(OdbcConnectionString.TryParse(rawConn, out OdbcConnectionString? parsed, out _));
        Assert.NotNull(parsed);
        string completed = parsed!.FormatCompleted(path, effectiveReadOnly: false);
        Assert.DoesNotContain("CalcDbLargeFile", completed, StringComparison.OrdinalIgnoreCase);

        Assert.True(OdbcOpenDatabase.TryOpen(parsed.Dbq, parsed.Password, isReadOnly: false, isTableInUse: null, out OdbcOpenDatabase? odbcDb, out _, out _, out _, out _));
        Assert.NotNull(odbcDb);
        Assert.Equal(LargeFileState.LargeActive, odbcDb!.Session.LargeFileState);
        odbcDb.Dispose();
    }

    [Fact]
    public void Encrypted_Agile_LargeCapable_accdb_seals_cleanly_via_LargeFileSealTool_and_reopens_across_DAO_and_ODBC()
    {
        string path = TempPath(".accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject created = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, DbLangGeneral + ";pwd=secret;CalcDbLargeFile=1", DbVersion120)));
        Assert.Equal(LargeFileState.LargeCapable, created.Session.LargeFileState);
        Ok(Method(created, "Execute", "CREATE TABLE E (ID LONG CONSTRAINT PK_E PRIMARY KEY)", 128));
        Ok(Method(created, "Execute", "INSERT INTO E VALUES (7)", 128));
        Ok(Method(created, "Close"));

        // Wrong password fails cleanly as NotEligible (DAO 3031, never IdentityMismatch) without sealing,
        // and InspectStatus never silently misclassifies an unauthenticated encrypted ACCDB as Standard (Gate 4 Finding #5).
        LargeFileSealOutcome wrongPwd = LargeFileSealTool.SealExplicitly(path, "wrong");
        Assert.False(wrongPwd.Succeeded);
        Assert.Equal(LargeFileSealOutcomeKind.NotEligible, wrongPwd.Kind);
        Assert.Equal(3031, wrongPwd.Error!.Value.Number);
        Assert.Equal((byte)0x03, ReadPage0VersionByte(path));

        LargeFileAdmissionDecision badInspect = LargeFileSealTool.InspectStatus(path, "wrong");
        Assert.False(badInspect.AllowsSharedReadWrite);
        Assert.False(badInspect.AllowsReadOnlyInspection);
        Assert.NotNull(badInspect.FailureDetail);

        // Correct password seals Agile 0x03 -> 0x83 cleanly while preserving Agile encryption!
        LargeFileSealOutcome okSeal = LargeFileSealTool.SealExplicitly(path, "secret");
        Assert.True(okSeal.Succeeded, okSeal.Detail);
        Assert.Equal((byte)0x83, ReadPage0VersionByte(path));

        // Reopen with password in DAO and ODBC.
        DatabaseObject reopened = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", path, false, false, ";pwd=secret")));
        Assert.Equal(LargeFileState.LargeActive, reopened.Session.LargeFileState);
        Ok(Method(reopened, "Close"));

        Assert.True(OdbcOpenDatabase.TryOpen(path, "secret", isReadOnly: false, isTableInUse: null, out OdbcOpenDatabase? odbcEnc, out _, out _, out _, out _));
        Assert.NotNull(odbcEnc);
        Assert.Equal(LargeFileState.LargeActive, odbcEnc!.Session.LargeFileState);
        odbcEnc.Dispose();
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static byte ReadPage0VersionByte(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] hdr = new byte[24];
        fs.ReadExactly(hdr);
        return hdr[20];
    }

    private static int TryOpenOleDb(string dbPath, int mode, string? providerString, out nint dataSourceOut, out string? refusalReason)
    {
        nint rawDso = 0;
        Assert.Equal(HResults.S_OK, OleDbDataSourceObject.CreateOwn(Host.HostAnchor.Standalone, 0, OleDbIids.IDBInitialize, &rawDso));
        dataSourceOut = rawDso;
        OleDbDataSourceObject dso = ComObject.Recover<OleDbDataSourceObject>(rawDso);
        nint props = dso.Head(1); // IDBProperties

        var propList = new List<DbProp>
        {
            new()
            {
                PropertyId = OleDbPropIds.InitDataSource,
                Options = OleDbConstants.DBPROPOPTIONS_REQUIRED,
                Value = OleDbVariantHelper.FromBstr(dbPath),
            },
            new()
            {
                PropertyId = OleDbPropIds.InitMode,
                Options = OleDbConstants.DBPROPOPTIONS_REQUIRED,
                Value = OleDbVariantHelper.FromI4(mode),
            },
        };
        if (providerString is not null)
        {
            propList.Add(new DbProp
            {
                PropertyId = OleDbPropIds.InitProviderString,
                Options = OleDbConstants.DBPROPOPTIONS_REQUIRED,
                Value = OleDbVariantHelper.FromBstr(providerString),
            });
        }
        DbProp[] propArr = [.. propList];
        try
        {
            fixed (DbProp* pProps = propArr)
            {
                var set = new DbPropSet { Properties = pProps, PropertyCount = (uint)propArr.Length, PropertySetGuid = OleDbPropSetGuids.DbInit };
                delegate* unmanaged[Stdcall]<nint, uint, DbPropSet*, int> setProps =
                    *(delegate* unmanaged[Stdcall]<nint, uint, DbPropSet*, int>*)((*(nint*)props) + 5 * sizeof(nint));
                int hrSet = setProps(props, 1, &set);
                if (hrSet != HResults.S_OK)
                {
                    refusalReason = dso.LastRefusalReason;
                    return hrSet;
                }
            }
        }
        finally
        {
            fixed (DbProp* pProps = propArr)
            {
                for (int i = 0; i < propArr.Length; i++)
                {
                    OleDbTaskMem.ClearVariant(&pProps[i].Value);
                }
            }
        }

        nint init = dso.Head(0); // IDBInitialize
        delegate* unmanaged[Stdcall]<nint, int> initialize =
            *(delegate* unmanaged[Stdcall]<nint, int>*)((*(nint*)init) + 3 * sizeof(nint));
        int hr = initialize(init);
        refusalReason = dso.LastRefusalReason;
        return hr;
    }

    private static void ReleaseIfNonZero(nint comPtr)
    {
        if (comPtr != 0)
        {
            delegate* unmanaged[Stdcall]<nint, uint> release =
                *(delegate* unmanaged[Stdcall]<nint, uint>*)((*(nint*)comPtr) + 2 * sizeof(nint));
            _ = release(comPtr);
        }
    }
}
