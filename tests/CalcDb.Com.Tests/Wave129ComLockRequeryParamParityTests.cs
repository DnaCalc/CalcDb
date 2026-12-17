using System.Runtime.InteropServices;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Foundation;
using CalcDb.Storage.Windows;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 129 Track 1 parity tests covering:
/// <list type="bullet">
///   <item>Bundle A1: <c>r-q2-ado-misc/book-static-exchange</c> op 92 (client batch <c>Requery</c> with live <c>Clone</c>).</item>
///   <item>Bundle A2: <c>r-def-expr-sql/str-parameter-compare-and-length</c> op 178-181 and <c>r-fix-wire-ado/param-select-text-fresh</c> (DAO <c>Text</c> odd-byte BSTR truncation vs <c>LongText</c> 3061).</item>
///   <item>Bundle B3: cross-process OS file-sharing admission matrix (<c>r-lock-1-2</c> EX-OPEN / RO-PAIR / RO-ACTUAL, <c>r-lock-perm</c> EX-PERM / RO-PERM 3050/3051, and <c>r-q-cat-txn-lock/ex-life-child-and-transaction-owner</c> 7-state lifetime).</item>
///   <item>Bundle B4: <c>r-crash-1-kill/*-compact-first</c> orphaned <c>.laccdb</c>/<c>.ldb</c> cleanup on <c>DBEngine.CompactDatabase</c>.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave129ComLockRequeryParamParityTests : ComManagedTestBase
{
    [DllImport("oleaut32.dll", ExactSpelling = true)]
    private static extern nint SysAllocStringByteLen(byte* psz, uint len);

    private nint AllocOddByteBstrCell(ReadOnlySpan<byte> rawBytes)
    {
        nint bstr;
        fixed (byte* p = rawBytes)
        {
            bstr = SysAllocStringByteLen(p, (uint)rawBytes.Length);
        }
        Assert.NotEqual(0, bstr);
        var cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        cell->Vt = (ushort)VarType.Bstr;
        cell->Pointer = bstr;
        return (nint)cell;
    }

    private static void FreeRawVariantCell(nint cellPtr)
    {
        var cell = (NativeVariant*)cellPtr;
        if ((VarType)cell->Vt == VarType.Bstr && cell->Pointer != 0)
        {
            Marshal.FreeBSTR(cell->Pointer);
        }
        NativeMemory.Free(cell);
    }

    private string CreateSampleDatabase(string ext, int version)
    {
        string path = TempPath(ext);
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = CreateDaoDatabase(path, options: version, engine: eng);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, N LONG, S TEXT(50))", 128));
        for (int i = 1; i <= 6; i++)
        {
            Ok(Method(db, "Execute", $"INSERT INTO T (ID, N, S) VALUES ({i}, {i * 10}, 'row')", 128));
        }
        Ok(Method(db, "Close"));
        return path;
    }

    // -------------------------------------------------------------------------
    // Bundle A1 — r-q2-ado-misc/book-static-exchange ops 14..108
    // -------------------------------------------------------------------------

    [Fact]
    public void BundleA1_BookStaticExchange_ClientBatchRequeryWithActiveClone_MatchesSealedRecord()
    {
        string path = CreateSampleDatabase(".accdb", DbVersion120);
        AdoConnectionObject cn = OpenAceConnection(path, mode: 3);

        // ops 13-16: client batch (3,3,4) rc
        AdoRecordsetObject rc = CreateAdoRecordset();
        Ok(Put(rc, "CursorLocation", 3));
        Ok(Method(rc, "Open", "SELECT ID, S FROM T WHERE ID <= 6 ORDER BY ID", cn, 3, 4, 1));
        Assert.Equal(1, Int32Value(Ok(Get(rc, "State"))));

        // ops 17-20: independent client static (3,3,1) oc
        AdoRecordsetObject oc = CreateAdoRecordset();
        Ok(Put(oc, "CursorLocation", 3));
        Ok(Method(oc, "Open", "SELECT ID, S FROM T WHERE ID <= 6 ORDER BY ID", cn, 3, 1, 1));

        // ops 21-33: Bookmark=3 -> ID=3, Clone cc, cc.Bookmark=3 -> ID=3
        Ok(Put(rc, "Bookmark", 3.0));
        Assert.Equal(3, ReadAdoInt32Field(rc, "ID"));
        AdoRecordsetObject cc = Recover<AdoRecordsetObject>(Ok(Method(rc, "Clone")));
        Ok(Put(cc, "Bookmark", 3.0));
        Assert.Equal(3, ReadAdoInt32Field(cc, "ID"));

        // ops 46-47: CompareBookmarks
        Assert.Equal(0, Int32Value(Ok(Method(rc, "CompareBookmarks", 1.0, 3.0))));
        Assert.Equal(1, Int32Value(Ok(Method(rc, "CompareBookmarks", 3.0, 3.0))));

        // ops 54-63: oc.Bookmark=3 -> ID=3
        Ok(Put(oc, "Bookmark", 3.0));
        Assert.Equal(3, ReadAdoInt32Field(oc, "ID"));

        // ops 66-90: rc deletes ID=2 via UpdateBatch(3), rc.Bookmark=3 still reads ID=3 before Requery
        Ok(Put(rc, "Bookmark", 2.0));
        Ok(Method(rc, "Delete"));
        Ok(Method(rc, "UpdateBatch", 3));
        Ok(Put(rc, "Bookmark", 3.0));
        Assert.Equal(3, ReadAdoInt32Field(rc, "ID"));

        // ops 92-108: rc.Requery() succeeds with cc open; rc.Bookmark=3 now reads ID=4!
        Ok(Method(rc, "Requery"));
        Ok(Put(rc, "Bookmark", 3.0));
        Assert.Equal(4, ReadAdoInt32Field(rc, "ID"));

        // cc stays open/coherent on its refcounted buffer until closed, then closes cleanly.
        Assert.Equal(1, Int32Value(Ok(Get(cc, "State"))));
        Ok(Method(cc, "Close"));
        Ok(Method(oc, "Close"));
        Ok(Method(rc, "Close"));
        Ok(Method(cn, "Close"));
    }

    private int ReadAdoInt32Field(AdoRecordsetObject rs, string name)
    {
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject fld = Recover<DispatchObject>(Ok(Get(flds, "Item", name)));
        return Int32Value(Ok(Get(fld, "Value")));
    }

    private static nint TakeDispatchPtr(CallResult result)
    {
        Assert.Null(result.Failure);
        if (result.HasScalar)
        {
            Assert.Equal(VarType.Dispatch, (VarType)result.Scalar.Vt);
            Assert.NotEqual(0, result.Scalar.Pointer);
            return result.Scalar.Pointer;
        }
        using OwnedVariant owned = result.Value!;
        NativeVariant transferred = default;
        owned.TransferTo(&transferred);
        Assert.Equal(VarType.Dispatch, (VarType)transferred.Vt);
        Assert.NotEqual(0, transferred.Pointer);
        return transferred.Pointer;
    }

    // -------------------------------------------------------------------------
    // Bundle A2 — r-def-expr-sql/str-parameter-compare-and-length ops 178-181
    //             & r-fix-wire-ado/param-select-text-fresh #167-205, #311-329
    // -------------------------------------------------------------------------

    [Fact]
    public void BundleA2_DaoTextParameterOddByteBstr_TruncatesToWholeUtf16CodeUnits_PreservesLongText3061()
    {
        string path = TempPath(".accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = CreateDaoDatabase(path, options: DbVersion120, engine: eng);
        Ok(Method(db, "Execute", "CREATE TABLE One (ID LONG)", 128));
        Ok(Method(db, "Execute", "INSERT INTO One VALUES (1)", 128));

        // 1. r-def-expr-sql/str-parameter-compare-and-length (4eef9022d1.a1 ops 151, 178-181):
        //    3-byte odd BSTR 41 00 42 assigned to Text(255) parameter reads back "A" and evaluates LenB(pp) == 2.
        DispatchObject qd = Recover<DispatchObject>(Ok(Method(
            db,
            "CreateQueryDef",
            "",
            "PARAMETERS pp Text(255); SELECT Len(pp) AS l, LenB(pp) AS lb, pp & '' AS c, UCase(pp) AS u, Asc(pp) AS a FROM One;")));
        DispatchObject ps = Recover<DispatchObject>(Ok(Get(qd, "Parameters")));
        DispatchObject p = Item(ps, "pp");

        nint odd3 = AllocOddByteBstrCell([0x41, 0x00, 0x42]);
        try
        {
            Ok(p.Run(CalcDb.Com.Declarations.DaoTypes.Parameter.Member("Value", InvokeKind.PropertyPut), [odd3]));
        }
        finally
        {
            FreeRawVariantCell(odd3);
        }

        Assert.Equal("A", TextValue(Ok(Get(p, "Value"))));
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(qd, "OpenRecordset", DbOpenSnapshot)));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        Assert.Equal(1, Int32Value(Ok(Get(Item(flds, "l"), "Value"))));
        Assert.Equal(2, Int32Value(Ok(Get(Item(flds, "lb"), "Value"))));
        Assert.Equal("A", TextValue(Ok(Get(Item(flds, "c"), "Value"))));
        Assert.Equal("A", TextValue(Ok(Get(Item(flds, "u"), "Value"))));
        Assert.Equal((short)65, Int16Value(Ok(Get(Item(flds, "a"), "Value"))));
        Ok(Method(rs, "Close"));

        // 2. r-fix-wire-ado/param-select-text-fresh #167-#173: 1-byte odd BSTR 0x41 stores VT_BSTR "" (NOT VT_NULL),
        //    and #199-#205: 3-byte odd BSTR FF FE FD stores "\uFEFF" (LenB == 2).
        nint odd1 = AllocOddByteBstrCell([0x41]);
        try
        {
            Ok(p.Run(CalcDb.Com.Declarations.DaoTypes.Parameter.Member("Value", InvokeKind.PropertyPut), [odd1]));
        }
        finally
        {
            FreeRawVariantCell(odd1);
        }
        Assert.Equal("", TextValue(Ok(Get(p, "Value"))));

        DispatchObject qSel = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef", "", "PARAMETERS pV Text(255); SELECT pV AS V, LenB(pV) AS LB FROM One;")));
        DispatchObject pSel = Item(Recover<DispatchObject>(Ok(Get(qSel, "Parameters"))), "pV");
        nint oddBom = AllocOddByteBstrCell([0xFF, 0xFE, 0xFD]);
        try
        {
            Ok(pSel.Run(CalcDb.Com.Declarations.DaoTypes.Parameter.Member("Value", InvokeKind.PropertyPut), [oddBom]));
        }
        finally
        {
            FreeRawVariantCell(oddBom);
        }
        Assert.Equal("\uFEFF", TextValue(Ok(Get(pSel, "Value"))));
        DispatchObject rsBom = Recover<DispatchObject>(Ok(Method(qSel, "OpenRecordset", DbOpenSnapshot)));
        DispatchObject bomFlds = Recover<DispatchObject>(Ok(Get(rsBom, "Fields")));
        Assert.Equal("\uFEFF", TextValue(Ok(Get(Item(bomFlds, "V"), "Value"))));
        Assert.Equal(2, Int32Value(Ok(Get(Item(bomFlds, "LB"), "Value"))));
        Ok(Method(rsBom, "Close"));

        // 3. r-fix-wire-ado/param-select-text-fresh #311-#329: LongText (DaoType 12) odd-byte BSTR still fails 3061 on OpenRecordset.
        DispatchObject qLong = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef", "", "PARAMETERS pV LongText; SELECT pV AS V FROM One;")));
        DispatchObject pLong = Item(Recover<DispatchObject>(Ok(Get(qLong, "Parameters"))), "pV");
        nint oddLong = AllocOddByteBstrCell([0x41, 0x00, 0x42, 0x00, 0x43]);
        try
        {
            Ok(pLong.Run(CalcDb.Com.Declarations.DaoTypes.Parameter.Member("Value", InvokeKind.PropertyPut), [oddLong]));
        }
        finally
        {
            FreeRawVariantCell(oddLong);
        }
        Assert.Equal("AB", TextValue(Ok(Get(pLong, "Value"))));
        Failure longFail = Fail(Method(qLong, "OpenRecordset", DbOpenSnapshot));
        Assert.Equal(3061, longFail.Number);

        Ok(Method(qLong, "Close"));
        Ok(Method(qSel, "Close"));
        Ok(Method(qd, "Close"));
        Ok(Method(db, "Close"));
    }

    // -------------------------------------------------------------------------
    // Bundle B3a — r-lock-1-2 cross-process EX-OPEN / RO-PAIR / RO-ACTUAL matrix
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(".accdb", DbVersion120, false)]
    [InlineData(".mdb", DbVersion40, true)]
    public void BundleB3_CrossProcessOpenMatrix_Matches_r_lock_1_2_ForAccdbAndMdb(string ext, int version, bool isMdb)
    {
        string path = CreateSampleDatabase(ext, version);
        DBEngineObject eng = CreateDaoEngine(fresh: true);

        // 1. External holder = Exclusive RW (Admission.Exclusive) -> every DAO mode fails 3045; native R|ShareRead fails Win32 32.
        using (WindowsFile extExclRw = WindowsFile.Open(path, Admission.Exclusive).File!)
        {
            AssertOpenDaoFailure(eng, path, exclusive: true, readOnly: false, expectedNumber: 3045);
            AssertOpenDaoFailure(eng, path, exclusive: false, readOnly: false, expectedNumber: 3045);
            AssertOpenDaoFailure(eng, path, exclusive: true, readOnly: true, expectedNumber: 3045);
            AssertOpenDaoFailure(eng, path, exclusive: false, readOnly: true, expectedNumber: 3045);
        }

        // 2. External holder = Exclusive RO / native R|ShareRead (Admission.ReaderOnly) ->
        //    DAO excl-rw & shared-rw fail 3045; DAO excl-ro & shared-ro succeed!
        using (WindowsFile extExclRo = WindowsFile.Open(path, Admission.ReaderOnly).File!)
        {
            AssertOpenDaoFailure(eng, path, exclusive: true, readOnly: false, expectedNumber: 3045);
            AssertOpenDaoFailure(eng, path, exclusive: false, readOnly: false, expectedNumber: 3045);

            DatabaseObject dExclRo = OpenDaoPath(path, exclusive: true, readOnly: true, engine: eng);
            Ok(Method(dExclRo, "Close"));

            DatabaseObject dSharedRo = OpenDaoPath(path, exclusive: false, readOnly: true, engine: eng);
            Assert.True(File.Exists(LockFile.PathFor(path)));
            Ok(Method(dSharedRo, "Close"));
            Assert.False(File.Exists(LockFile.PathFor(path)));
        }

        // 3. External holder = Shared RO (Admission.SharedReadOnly + active LockFile slot 1) ->
        //    DAO excl-rw fails 3704 (ACCDB) / 3045 (MDB); DAO shared-rw, excl-ro, shared-ro all succeed!
        using (WindowsFile extSharedRo = WindowsFile.Open(path, Admission.SharedReadOnly).File!)
        using (LockFile extLock = LockFile.Join(path, "PEERBOX", "admin", out _)!)
        {
            AssertOpenDaoFailure(eng, path, exclusive: true, readOnly: false, expectedNumber: isMdb ? 3045 : 3704, expectedContains: isMdb ? "already in use" : "PEERBOX");

            DatabaseObject dSharedRw = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng);
            Assert.Equal(128L, new FileInfo(LockFile.PathFor(path)).Length);
            Ok(Method(dSharedRw, "Close"));

            DatabaseObject dExclRo = OpenDaoPath(path, exclusive: true, readOnly: true, engine: eng);
            Ok(Method(dExclRo, "Close"));
        }

        // 4. External holder = Shared RW (Admission.SharedReadWrite + active LockFile slot 1) ->
        //    DAO excl-rw & excl-ro fail 3704 (ACCDB) / 3045 (MDB); DAO shared-rw & shared-ro succeed!
        using (WindowsFile extSharedRw = WindowsFile.Open(path, Admission.SharedReadWrite).File!)
        using (LockFile extLock = LockFile.Join(path, "WRITERBOX", "admin", out _)!)
        {
            AssertOpenDaoFailure(eng, path, exclusive: true, readOnly: false, expectedNumber: isMdb ? 3045 : 3704, expectedContains: isMdb ? "already in use" : "WRITERBOX");
            AssertOpenDaoFailure(eng, path, exclusive: true, readOnly: true, expectedNumber: isMdb ? 3045 : 3704, expectedContains: isMdb ? "already in use" : "WRITERBOX");

            DatabaseObject dSharedRw = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng);
            Assert.Equal(128L, new FileInfo(LockFile.PathFor(path)).Length);
            Ok(Method(dSharedRw, "Close"));
        }

        // 5. Reverse direction: DAO open first, then native GENERIC_READ|FILE_SHARE_READ (Admission.ReaderOnly) probe!
        //    DAO excl-rw & shared-rw refuse native R|ShareRead (Win32 32); DAO excl-ro & shared-ro admit it!
        {
            DatabaseObject dExclRw = OpenDaoPath(path, exclusive: true, readOnly: false, engine: eng);
            Assert.False(File.Exists(LockFile.PathFor(path)));
            OpenResult nat = WindowsFile.Open(path, Admission.ReaderOnly);
            Assert.False(nat.Succeeded);
            Assert.Equal(32, nat.NativeError);
            Ok(Method(dExclRw, "Close"));
        }
        {
            DatabaseObject dSharedRw = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng);
            Assert.Equal(64L, new FileInfo(LockFile.PathFor(path)).Length);
            OpenResult nat = WindowsFile.Open(path, Admission.ReaderOnly);
            Assert.False(nat.Succeeded);
            Assert.Equal(32, nat.NativeError);
            Ok(Method(dSharedRw, "Close"));
        }
        {
            DatabaseObject dExclRo = OpenDaoPath(path, exclusive: true, readOnly: true, engine: eng);
            Assert.False(File.Exists(LockFile.PathFor(path)));
            OpenResult nat = WindowsFile.Open(path, Admission.ReaderOnly);
            Assert.True(nat.Succeeded);
            nat.File!.Dispose();
            Ok(Method(dExclRo, "Close"));
        }
        {
            DatabaseObject dSharedRo = OpenDaoPath(path, exclusive: false, readOnly: true, engine: eng);
            Assert.Equal(64L, new FileInfo(LockFile.PathFor(path)).Length);
            OpenResult nat = WindowsFile.Open(path, Admission.ReaderOnly);
            Assert.True(nat.Succeeded);
            nat.File!.Dispose();
            Ok(Method(dSharedRo, "Close"));
        }
    }

    // -------------------------------------------------------------------------
    // Bundle B3b — r-lock-perm EX-PERM / RO-PERM (3050 / 3051)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(".accdb", DbVersion120)]
    [InlineData(".mdb", DbVersion40)]
    public void BundleB3_ReadOnlyPermissions_Matches_r_lock_perm_Matrix(string ext, int version)
    {
        string path = CreateSampleDatabase(ext, version);
        string lockPath = LockFile.PathFor(path);
        DBEngineObject eng = CreateDaoEngine(fresh: true);

        try
        {
            // Case 1: Read-only DB with an external Shared RO reader (r-lock-perm/*-readonly-db-two-readers)
            File.SetAttributes(path, FileAttributes.ReadOnly);
            using (WindowsFile extRo = WindowsFile.Open(path, Admission.SharedReadOnly).File!)
            using (LockFile extLock = LockFile.Join(path, "READER1", "admin", out _)!)
            {
                DatabaseObject bSharedRo = OpenDaoPath(path, exclusive: false, readOnly: true, engine: eng);
                Assert.False(BoolValue(Ok(Get(bSharedRo, "Updatable"))));
                Assert.Equal(128L, new FileInfo(lockPath).Length);
                Ok(Method(bSharedRo, "Close"));

                // b:18 shared-rw on read-only DB -> 3051 naming database path!
                AssertOpenDaoFailure(eng, path, exclusive: false, readOnly: false, expectedNumber: 3051, expectedContains: path);
                // excl-rw on read-only DB -> 3051 naming database path!
                AssertOpenDaoFailure(eng, path, exclusive: true, readOnly: false, expectedNumber: 3051, expectedContains: path);

                // b:33 excl-ro beside shared-ro on read-only DB -> succeeds, Updatable=False!
                DatabaseObject bExclRo = OpenDaoPath(path, exclusive: true, readOnly: true, engine: eng);
                Assert.False(BoolValue(Ok(Get(bExclRo, "Updatable"))));
                Ok(Method(bExclRo, "Close"));
            }

            // Case 2: Writable DB + Read-only lockfile (r-lock-perm/*-readonly-lockfile-all-modes)
            File.SetAttributes(path, FileAttributes.Normal);
            File.WriteAllBytes(lockPath, LockFile.Record("STALE", "admin"));
            File.SetAttributes(lockPath, FileAttributes.ReadOnly);

            AssertOpenDaoFailure(eng, path, exclusive: false, readOnly: false, expectedNumber: 3051, expectedContains: lockPath);
            AssertOpenDaoFailure(eng, path, exclusive: false, readOnly: true, expectedNumber: 3050, expectedContains: "Could not lock file.");

            DatabaseObject exclRw = OpenDaoPath(path, exclusive: true, readOnly: false, engine: eng);
            Assert.True(BoolValue(Ok(Get(exclRw, "Updatable"))));
            Ok(Method(exclRw, "Close"));

            DatabaseObject exclRo = OpenDaoPath(path, exclusive: true, readOnly: true, engine: eng);
            Assert.False(BoolValue(Ok(Get(exclRo, "Updatable"))));
            Ok(Method(exclRo, "Close"));

            // Case 3: Both DB and lockfile read-only (r-lock-perm/*-db-and-lockfile-readonly)
            File.SetAttributes(path, FileAttributes.ReadOnly);
            AssertOpenDaoFailure(eng, path, exclusive: false, readOnly: false, expectedNumber: 3051, expectedContains: path);
            AssertOpenDaoFailure(eng, path, exclusive: false, readOnly: true, expectedNumber: 3050, expectedContains: "Could not lock file.");
            AssertOpenDaoFailure(eng, path, exclusive: true, readOnly: false, expectedNumber: 3051, expectedContains: path);

            DatabaseObject bothExclRo = OpenDaoPath(path, exclusive: true, readOnly: true, engine: eng);
            Assert.False(BoolValue(Ok(Get(bothExclRo, "Updatable"))));
            Ok(Method(bothExclRo, "Close"));
        }
        finally
        {
            if (File.Exists(path))
            {
                File.SetAttributes(path, FileAttributes.Normal);
            }
            if (File.Exists(lockPath))
            {
                File.SetAttributes(lockPath, FileAttributes.Normal);
                File.Delete(lockPath);
            }
        }
    }

    // -------------------------------------------------------------------------
    // Bundle B3c — r-q-cat-txn-lock/ex-life-child-and-transaction-owner (a1..a7)
    // -------------------------------------------------------------------------

    [Fact]
    public void BundleB3_ExLifeChildAndTransactionOwner_MatchesAllSevenStates()
    {
        string path = CreateSampleDatabase(".accdb", DbVersion120);
        DBEngineObject engA = CreateDaoEngine(fresh: true);

        // Phase 1 (a1..a4): db excl-rw + rs (table) + td (TableDef)
        nint dbPtr = TakeDispatchPtr(Ok(Method(engA, "OpenDatabase", path, true, false)));
        DatabaseObject db = ComObject.Recover<DatabaseObject>(dbPtr);

        nint rsPtr = TakeDispatchPtr(Ok(Method(db, "OpenRecordset", "T", DbOpenTable)));
        DispatchObject rs = ComObject.Recover<DispatchObject>(rsPtr);

        nint tdsPtr = TakeDispatchPtr(Ok(Get(db, "TableDefs")));
        DispatchObject tds = ComObject.Recover<DispatchObject>(tdsPtr);
        Ok(Method(tds, "Refresh"));
        nint tdPtr = TakeDispatchPtr(Ok(Get(tds, "Item", "T")));
        Marshal.Release(tdsPtr);

        // a1: db + rs + td all held -> external open refused (Win32 32).
        AssertExternalSharedRwBlocked(path);

        // a2: release db without Close (rs + td still held) -> exclusive handle STILL held!
        Marshal.Release(dbPtr);
        AssertExternalSharedRwBlocked(path);

        // a3: rs.Close() + release rs (td still held) -> exclusive handle RELEASED!
        Ok(Method(rs, "Close"));
        Marshal.Release(rsPtr);
        AssertExternalSharedRwAdmitted(path);

        // a4: release td -> still admitted!
        Marshal.Release(tdPtr);
        AssertExternalSharedRwAdmitted(path);

        // Phase 2 (a5..a7): created Workspace w + d2 excl-rw + BeginTrans + UPDATE + r2 ->
        // release d2 & r2 -> w's open transaction keeps exclusive handle held until w.Rollback()!
        nint wPtr = TakeDispatchPtr(Ok(Method(engA, "CreateWorkspace", "rqlife", "Admin", "")));
        DispatchObject w = ComObject.Recover<DispatchObject>(wPtr);

        nint d2Ptr = TakeDispatchPtr(Ok(Method(w, "OpenDatabase", path, true, false)));
        DatabaseObject d2 = ComObject.Recover<DatabaseObject>(d2Ptr);

        Ok(Method(w, "BeginTrans"));
        Ok(Method(d2, "Execute", "UPDATE T SET S = 'owner' WHERE ID = 1", 128));
        Assert.Equal(1, Int32Value(Ok(Get(d2, "RecordsAffected"))));

        nint r2Ptr = TakeDispatchPtr(Ok(Method(d2, "OpenRecordset", "SELECT ID FROM T WHERE ID = 2", DbOpenDynaset)));

        // Release d2 and r2 without Close -> w still holds the active transaction!
        Marshal.Release(d2Ptr);
        Marshal.Release(r2Ptr);

        // a5: external open MUST still be refused (Win32 32)!
        AssertExternalSharedRwBlocked(path);

        // a6: w.Rollback() settles the transaction and releases the exclusive handle immediately!
        Ok(Method(w, "Rollback"));
        AssertExternalSharedRwAdmitted(path);

        // a7: release w -> still admitted, and ID=1 S is rolled back to 'row'!
        Marshal.Release(wPtr);
        DBEngineObject engCheck = CreateDaoEngine(fresh: true);
        DatabaseObject verify = OpenDaoPath(path, exclusive: false, readOnly: true, engine: engCheck);
        DispatchObject checkRs = Recover<DispatchObject>(Ok(Method(verify, "OpenRecordset", "SELECT S FROM T WHERE ID = 1", DbOpenSnapshot)));
        DispatchObject checkFlds = Recover<DispatchObject>(Ok(Get(checkRs, "Fields")));
        Assert.Equal("row", TextValue(Ok(Get(Item(checkFlds, "S"), "Value"))));
        Ok(Method(checkRs, "Close"));
        Ok(Method(verify, "Close"));
    }

    private static void AssertExternalSharedRwBlocked(string path)
    {
        OpenResult res = WindowsFile.Open(path, Admission.SharedReadWrite);
        try
        {
            Assert.False(res.Succeeded);
            Assert.True(res.SharingViolation);
        }
        finally
        {
            res.File?.Dispose();
        }
    }

    private static void AssertExternalSharedRwAdmitted(string path)
    {
        OpenResult res = WindowsFile.Open(path, Admission.SharedReadWrite);
        Assert.True(res.Succeeded, $"Expected external SharedReadWrite open to succeed, got Win32 {res.NativeError}");
        res.File!.Dispose();
    }

    // -------------------------------------------------------------------------
    // Bundle B4 — r-crash-1-kill/*-compact-first (orphaned lockfile cleanup)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(".accdb", DbVersion120)]
    [InlineData(".mdb", DbVersion40)]
    public void BundleB4_CompactDatabase_DeletesOrphanedLockFileAndPreservesLiveLockFile(string ext, int version)
    {
        string srcPath = CreateSampleDatabase(ext, version);
        string lockPath = LockFile.PathFor(srcPath);
        string dstPath = TempPath(ext);
        DBEngineObject eng = CreateDaoEngine(fresh: true);

        // 1. Orphaned 64-byte .laccdb/.ldb left behind after a killed shared writer -> CompactDatabase removes it!
        File.WriteAllBytes(lockPath, LockFile.Record("KILLEDBOX", "admin"));
        Assert.True(File.Exists(lockPath));

        Ok(Method(eng, "CompactDatabase", srcPath, dstPath));
        Assert.True(File.Exists(dstPath));
        Assert.False(File.Exists(lockPath));

        // Verify compacted output opens and reads all 6 rows cleanly.
        DatabaseObject compacted = OpenDaoPath(dstPath, exclusive: false, readOnly: true, engine: eng);
        DispatchObject countRs = Recover<DispatchObject>(Ok(Method(compacted, "OpenRecordset", "SELECT COUNT(*) FROM T", DbOpenSnapshot)));
        Assert.Equal(6, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(countRs, "Fields"))), 0), "Value"))));
        Ok(Method(countRs, "Close"));
        Ok(Method(compacted, "Close"));

        // 2. Live shared holder holding .laccdb/.ldb -> CompactDatabase refuses (3704 ACCDB / 3045 MDB) and leaves lockfile intact!
        string dstBlocked = TempPath(ext);
        using (WindowsFile extHolder = WindowsFile.Open(srcPath, Admission.SharedReadWrite).File!)
        using (LockFile extLock = LockFile.Join(srcPath, "ALIVEBOX", "admin", out _)!)
        {
            Failure f = Fail(Method(eng, "CompactDatabase", srcPath, dstBlocked));
            Assert.Equal(version == DbVersion40 ? 3045 : 3704, f.Number);
            Assert.False(File.Exists(dstBlocked));
            Assert.True(File.Exists(lockPath));
        }
    }

    private void AssertOpenDaoFailure(
        DBEngineObject eng,
        string path,
        bool exclusive,
        bool readOnly,
        int expectedNumber,
        string? expectedContains = null)
    {
        Failure f = Fail(Method(eng, "OpenDatabase", path, exclusive, readOnly));
        Assert.Equal(FailureKind.Dao, f.Kind);
        Assert.Equal(expectedNumber, f.Number);
        Assert.Equal("DAO.Workspace", f.Source);
        Assert.False(f.PublishesErrorInfo);
        if (expectedContains is not null)
        {
            Assert.Contains(expectedContains, f.Description, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Gate4_MultiHandleCloseDuringActiveTransaction_ReleasesAllDeferredHoldersOnRollback()
    {
        string path = CreateSampleDatabase(".accdb", DbVersion120);
        DBEngineObject eng = CreateDaoEngine(fresh: true);

        nint wPtr = TakeDispatchPtr(Ok(Method(eng, "CreateWorkspace", "g4multi", "Admin", "")));
        DispatchObject w = ComObject.Recover<DispatchObject>(wPtr);

        // Open db1 exclusive RW, start txn, mutate, close db1 (deferred holder #1).
        DatabaseObject db1 = Recover<DatabaseObject>(Ok(Method(w, "OpenDatabase", path, true, false)));
        Ok(Method(w, "BeginTrans"));
        Ok(Method(db1, "Execute", "UPDATE T SET S = 'tx1' WHERE ID = 1", 128));
        Ok(Method(db1, "Close"));
        AssertExternalSharedRwBlocked(path);

        // Open db2 on the same file in the same Workspace while txn is still open, then close db2 (deferred holder #2).
        DatabaseObject db2 = Recover<DatabaseObject>(Ok(Method(w, "OpenDatabase", path, false, false)));
        Ok(Method(db2, "Close"));
        AssertExternalSharedRwBlocked(path);

        // Rollback must release ALL deferred holders so external open immediately succeeds with zero handle leak!
        Ok(Method(w, "Rollback"));
        AssertExternalSharedRwAdmitted(path);
        Marshal.Release(wPtr);
    }

    [Fact]
    public void Gate4_LinkedTargetSessionAndAdoSqlRead_CoexistWithSharedReadWriteTarget()
    {
        string targetPath = CreateSampleDatabase(".accdb", DbVersion120);
        string hostPath = TempPath(".accdb");

        DBEngineObject engHost = CreateDaoEngine(fresh: true);
        DatabaseObject hostCreate = CreateDaoDatabase(hostPath, options: DbVersion120, engine: engHost);
        NewTableDefObject linkDraft = Recover<NewTableDefObject>(Ok(Method(hostCreate, "CreateTableDef", "LK")));
        Ok(Put(linkDraft, "Connect", $";DATABASE={targetPath}"));
        Ok(Put(linkDraft, "SourceTableName", "T"));
        Ok(Method(Recover<DispatchObject>(Ok(Get(hostCreate, "TableDefs"))), "Append", linkDraft));
        Ok(Method(hostCreate, "Close"));

        // Hold targetPath SharedReadWrite via an external handle (simulating another ACE/DAO/ADO shared writer).
        using WindowsFile extSharedRw = WindowsFile.Open(targetPath, Admission.SharedReadWrite).File!;
        using LockFile extLock = LockFile.Join(targetPath, "EXTWRITER", "admin", out _)!;

        // LinkedTargetSession.Open (SharedReadOnly) must coexist with SharedReadWrite!
        using (LinkedTargetSession? direct = LinkedTargetSession.Open(targetPath, out LinkedTargetError err, out _))
        {
            Assert.NotNull(direct);
            Assert.Equal(LinkedTargetError.None, err);
        }

        // ADO SQL SELECT over the linked table must also succeed while targetPath is held SharedReadWrite!
        AdoConnectionObject adoHost = OpenAceConnection(hostPath, mode: 3);
        AdoRecordsetObject adoRs = CreateAdoRecordset();
        Ok(Method(adoRs, "Open", "SELECT ID, S FROM LK WHERE ID = 1", adoHost, 0, 1, 1));
        Assert.Equal(1, ReadAdoInt32Field(adoRs, "ID"));
        Ok(Method(adoRs, "Close"));
        Ok(Method(adoHost, "Close"));
    }

    [Fact]
    public void Gate4_PooledJoinUpgradeLockFileFailure_PreservesSharedReadOnlyHandleForExternalReaders()
    {
        string path = CreateSampleDatabase(".accdb", DbVersion120);
        string lockPath = LockFile.PathFor(path);
        DBEngineObject eng = CreateDaoEngine(fresh: true);

        DatabaseObject ro = OpenDaoPath(path, exclusive: false, readOnly: true, engine: eng);
        try
        {
            // Flip the active .laccdb read-only so joining a second writable binding fails LockFile.Join with Win32 5 -> DAO 3051.
            File.SetAttributes(lockPath, FileAttributes.ReadOnly);
            AssertOpenDaoFailure(eng, path, exclusive: false, readOnly: false, expectedNumber: 3051, expectedContains: lockPath);

            // Because upgrade is atomic, ro must STILL hold SharedReadOnly (GENERIC_READ), NOT SharedReadWrite:
            // an external Admission.ReaderOnly (GENERIC_READ | FILE_SHARE_READ) open must still succeed!
            OpenResult extReader = WindowsFile.Open(path, Admission.ReaderOnly);
            Assert.True(extReader.Succeeded, $"Expected external ReaderOnly open to succeed after failed Join upgrade, got Win32 {extReader.NativeError}");
            extReader.File!.Dispose();
        }
        finally
        {
            if (File.Exists(lockPath))
            {
                File.SetAttributes(lockPath, FileAttributes.Normal);
            }
            Ok(Method(ro, "Close"));
        }
    }
}
