using System.Runtime.InteropServices;
using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Storage.Windows;
using Microsoft.Win32.SafeHandles;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 213 Track 1 (<c>W-13</c> live automatic <c>LargeCapable -&gt; LargeActive</c> Page 0 seal on <c>DAO 3049</c>
/// crossing; Book v1.2.1 Extension Addendum <c>A-04 §4.3</c>, <c>PRD-v1.2-04</c>, <c>T-LARGE-03</c>, <c>T-LARGE-04</c>,
/// <c>T-LARGE-11</c>, <c>T-LARGE-18</c>):
/// <list type="bullet">
///   <item><c>Standard</c> ACCDB crossing <c>524,287</c> pages fails <c>DAO 3049</c> with atomic rollback and
///     <c>page0[20] &amp; 0x80 == 0</c>; Jet 4 MDB never triggers Large-File Mode auto-seal.</item>
///   <item><c>LargeCapable</c> ACCDB (unheld) crossing <c>524,287</c> pages via DAO <c>Execute</c> DML,
///     <c>Recordset.AddNew/Update</c>, and DDL (<c>CREATE TABLE</c>) auto-seals monotonically
///     (<c>page0[20] &amp; 0x80 != 0</c>), retries once cleanly, commits rows past <c>2 GiB</c>, and reads them back
///     cleanly both directly and via a <c>&lt; 2 GiB</c> linked-table front-end.</item>
///   <item><c>LargeCapable</c> ACCDB held open by a second handle/peer fails auto-seal with <c>DAO 3704</c> and
///     <c>0</c> bytes modified on Page 0 (<c>(page0[20] &amp; 0x80) == 0</c>).</item>
///   <item>Post-seal monotonicity (<c>A-04 §4.3</c>, <c>T-LARGE-04</c>, <c>T-LARGE-18</c>): once auto-seal succeeds
///     inside <c>BeginTrans</c>, rolling back (explicit <c>Rollback</c> or after <c>DAO 3022</c> unique-key violation)
///     keeps <c>page0[20] &amp; 0x80 != 0</c> durably on disk.</item>
///   <item><see cref="NativeCompanionSession"/> live auto-seal on <c>3049</c> crossing (exclusive auto-seals and
///     retries past <c>524,287</c> pages; shared fails <c>3704</c> with 0 bytes written; <c>Standard</c> preserves
///     <c>3049</c>).</item>
///   <item>ACE 16 interop layout verification (<c>T-LARGE-03</c>/<c>T-LARGE-04</c>): CalcDb-created <c>LargeCapable</c>
///     stays exact 42 pages unsealed (<c>0x02</c>) with inline 63 B <c>CalcDbLargeMode</c>, and once sealed to
///     <c>LargeActive</c> flips only <c>page0[20]</c> by <c>0x80</c> (<c>0x82</c>).</item>
/// </list>
/// All crossing tests use NTFS sparse files (<c>&lt; 2 MiB</c> real disk allocation, <c>&lt; 5 s</c> runtime).
/// </summary>
public sealed class Wave213LargeFileAutoSealTests : ComManagedTestBase
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const uint FsctlSetSparse = 0x000900C4;
    private const uint Block16BasePage = 523_776u; // 16 * 32,736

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

    /// <summary>
    /// Creates a real ACCDB via DAO, populates table <c>T</c>, and positions it via NTFS sparse extent at the exact
    /// ACE <c>LFM-LIMIT</c> ceiling (<c>524,287</c> pages = <c>2,147,479,552</c> B) with Page 1 carrying a valid
    /// 17-pointer <c>Type 0x01</c> map whose Block 16 (<c>523,776</c>) marks pages <c>0..524,286</c> allocated and
    /// page <c>524,287+</c> (bit 511 = <c>0x80</c> at byte <c>0x43</c>) free, matching <c>LFM-PAGE1</c>
    /// (<c>700870f244.a1</c>).
    /// </summary>
    private string CreateSparseAccdbAtStandardWall(bool largeFileMode, int seedRows = 8)
    {
        string path = TempPath(".accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        string locale = largeFileMode ? DbLangGeneral + ";CalcDbLargeFile=1" : DbLangGeneral + ";CalcDbLargeFile=0";
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, locale, DbVersion120)));
        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, Payload TEXT(255), BigMemo MEMO)", 128));
        string payload = new('\u20AC', 240); // 480 bytes UTF-16LE (uncompressed) so each row takes ~500 B
        for (int i = 1; i <= seedRows; i++)
        {
            Ok(Method(db, "Execute", $"INSERT INTO T (ID, Payload, BigMemo) VALUES ({i}, '{payload}', 'seed-{i}')", 128));
        }
        Ok(Method(db, "Close"));

        // Convert to NTFS sparse file at exact 524,287 pages (2,147,479,552 B = 2 GiB - 4 KiB).
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            _ = DeviceIoControl(fs.SafeFileHandle, FsctlSetSparse, 0, 0, 0, 0, out _, 0);
            ulong basePages = (ulong)(fs.Length / D.PageSize);
            Assert.True(basePages < 200UL, $"Unexpectedly large base fixture: {basePages} pages");

            uint[] ptrs17 = new uint[17];
            for (int b = 0; b < 16; b++)
            {
                ptrs17[b] = (uint)(basePages + (ulong)b);
            }
            ptrs17[16] = Block16BasePage;

            // Write Page 1 global usage map (17 pointers, slot 1 empty inline map).
            byte[] page1 = new byte[D.PageSize];
            DataPages.Initialize(page1, owner: 1, D);
            Assert.True(DataPages.TryAppendRow(page1, MapDeclaration.EncodeReference(ptrs17, D), D, out _, out _));
            Assert.True(DataPages.TryAppendRow(page1, MapDeclaration.EncodeInline(0, [], D), D, out _, out _));
            fs.Position = D.PageSize;
            fs.Write(page1);

            // Write 16 full 0x05 bitmap pages for blocks 0..15 (all bits 0 = allocated).
            byte[] fullBmp = new byte[D.PageSize];
            fullBmp[0] = 0x05;
            fullBmp[1] = 0x01;
            for (int b = 0; b < 16; b++)
            {
                fs.Position = (long)ptrs17[b] * D.PageSize;
                fs.Write(fullBmp);
            }

            // Write Block 16 bitmap page at page 523,776: bits 0..510 = 0 (pages 523,776..524,286 allocated);
            // bits 511..32,735 = 1 (page 524,287+ free; exact LFM-PAGE1 700870f244.a1 bit layout).
            byte[] bmp16 = new byte[D.PageSize];
            bmp16[0] = 0x05;
            bmp16[1] = 0x01;
            bmp16.AsSpan(D.Map.BitmapPageBodyOffset).Fill(0xFF);
            for (int bit = 0; bit <= 510; bit++)
            {
                bmp16[D.Map.BitmapPageBodyOffset + (bit / 8)] &= (byte)~(1 << (bit % 8));
            }
            fs.Position = (long)Block16BasePage * D.PageSize;
            fs.Write(bmp16);

            // Set exact 524,287-page extent (2,147,479,552 bytes).
            fs.SetLength(checked((long)(LargeFileMode.StandardMaxPages * (ulong)D.PageSize)));
            fs.Flush(flushToDisk: true);
        }

        Assert.Equal((byte)0x02, ReadPage0VersionByte(path));
        Assert.Equal((long)(LargeFileMode.StandardMaxPages * (ulong)D.PageSize), new FileInfo(path).Length);
        return path;
    }

    /// <summary>Generates a 5,000-character Memo literal (&gt; SingleRowPayloadMax) that always allocates new LVAL chain pages from Page 1.</summary>
    private static string ChainMemoLiteral(char ch = 'X') => new(ch, 5000);

    private static byte[] ReadPage0Bytes(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] page0 = new byte[D.PageSize];
        fs.ReadExactly(page0);
        return page0;
    }

    private static byte ReadPage0VersionByte(string path) => ReadPage0Bytes(path)[20];

    // -------------------------------------------------------------------------
    // 1. Standard ACCDB & Jet 4 MDB: strict DAO 3049 wall, rollback, 0x80 clear
    // -------------------------------------------------------------------------

    [Fact]
    public void Standard_ACCDB_crossing_524287_pages_fails_DAO_3049_with_rollback_and_0x80_clear()
    {
        string path = CreateSparseAccdbAtStandardWall(largeFileMode: false);
        long wallBytes = (long)(LargeFileMode.StandardMaxPages * (ulong)D.PageSize);

        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng);
        Assert.Equal(LargeFileState.Standard, db.Session.LargeFileState);
        Assert.False(db.Profile.IsLargeFileSealed);

        // (a) SQL DML INSERT requiring allocation past 524,287 fails DAO 3049 (never auto-seals Standard!).
        string chainMemo = ChainMemoLiteral('S');
        AssertDaoError(Method(db, "Execute", $"INSERT INTO T (ID, Payload, BigMemo) VALUES (1000, 'std-block', '{chainMemo}')", 128), 3049);
        Assert.Equal(LargeFileState.Standard, db.Session.LargeFileState);
        Assert.Equal((byte)0x02, ReadPage0VersionByte(path));
        Assert.Equal(wallBytes, new FileInfo(path).Length);

        // (b) Recordset.AddNew/Update requiring allocation past 524,287 fails DAO 3049.
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "T", 1))); // dbOpenTable
        Ok(Method(rs, "AddNew"));
        DispatchObject fields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        Ok(Put(Item(fields, "ID"), "Value", 1001));
        Ok(Put(Item(fields, "Payload"), "Value", "rs-std-block"));
        Ok(Put(Item(fields, "BigMemo"), "Value", chainMemo));
        AssertDaoError(Method(rs, "Update"), 3049);
        Ok(Method(rs, "CancelUpdate"));
        Ok(Method(rs, "Close"));
        Assert.Equal((byte)0x02, ReadPage0VersionByte(path));

        // (c) SQL DDL CREATE TABLE requiring allocation past 524,287 fails DAO 3049.
        AssertDaoError(Method(db, "Execute", "CREATE TABLE OverflowTbl (ID LONG)", 128), 3049);
        Assert.Equal((byte)0x02, ReadPage0VersionByte(path));
        Assert.Equal(wallBytes, new FileInfo(path).Length);

        // Verify original 8 rows are completely intact after atomic rollbacks.
        DispatchObject checkRs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT COUNT(*) AS C FROM T", 4)));
        Assert.Equal(8, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(checkRs, "Fields"))), "C"), "Value"))));
        Ok(Method(checkRs, "Close"));
        Ok(Method(db, "Close"));

        // (d) Jet 4 MDB never triggers Large-File Mode auto-seal.
        string mdbPath = TempPath(".mdb");
        DatabaseObject mdb = CreateDaoDatabase(mdbPath, options: DbVersion40, engine: eng);
        Assert.Null(mdb.Session.TryAutoSealLargeFileMode(mdb.Cache));
        Assert.Equal(LargeFileState.Standard, mdb.Session.LargeFileState);
        Ok(Method(mdb, "Close"));
    }

    // -------------------------------------------------------------------------
    // 2. LargeCapable (unheld) crossing 524,287: auto-seal, retry, commit > 2 GiB,
    //    readback directly AND via < 2 GiB linked-table front-end (T-LARGE-04/11/18)
    // -------------------------------------------------------------------------

    [Fact]
    public void LargeCapable_ACCDB_unheld_crossing_524287_auto_seals_retries_commits_and_reads_direct_and_via_linked_frontend()
    {
        // (a) SQL DML Execute crossing 524,287 pages on a shared LargeCapable ACCDB.
        string backendPath = CreateSparseAccdbAtStandardWall(largeFileMode: true);
        long wallBytes = (long)(LargeFileMode.StandardMaxPages * (ulong)D.PageSize);

        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(backendPath, exclusive: false, readOnly: false, engine: eng);
        Assert.Equal(LargeFileState.LargeCapable, db.Session.LargeFileState);
        Assert.False(db.Profile.IsLargeFileSealed);

        string chainMemo = ChainMemoLiteral('L');
        Ok(Method(db, "Execute", $"INSERT INTO T (ID, Payload, BigMemo) VALUES (1000, 'past-2gib-dml', '{chainMemo}')", 128));

        Assert.Equal(LargeFileState.LargeActive, db.Session.LargeFileState);
        Assert.True(db.Profile.IsLargeFileSealed);
        Assert.Equal((byte)0x82, ReadPage0VersionByte(backendPath));
        Assert.True(new FileInfo(backendPath).Length > wallBytes, "Expected file extent to grow past 524,287 pages");

        // Also insert enough wide rows to allocate a data page physically past 524,287.
        string widePayload = new('\u20AC', 240);
        for (int id = 1001; id <= 1012; id++)
        {
            Ok(Method(db, "Execute", $"INSERT INTO T (ID, Payload, BigMemo) VALUES ({id}, '{widePayload}', 'row-{id}')", 128));
        }
        Ok(Method(db, "Close"));

        // Direct readback on fresh reopen of the sealed > 2 GiB LargeActive ACCDB.
        DBEngineObject engRead = CreateDaoEngine(fresh: true);
        DatabaseObject reopened = OpenDaoPath(backendPath, exclusive: false, readOnly: false, engine: engRead);
        Assert.Equal(LargeFileState.LargeActive, reopened.Session.LargeFileState);
        DispatchObject directRs = Recover<DispatchObject>(Ok(Method(reopened, "OpenRecordset", "SELECT ID, Payload, Len(BigMemo) AS MLen FROM T WHERE ID = 1000", 4)));
        DispatchObject directFields = Recover<DispatchObject>(Ok(Get(directRs, "Fields")));
        Assert.Equal(1000, Int32Value(Ok(Get(Item(directFields, "ID"), "Value"))));
        Assert.Equal("past-2gib-dml", TextValue(Ok(Get(Item(directFields, "Payload"), "Value"))));
        Assert.Equal(5000, Int32Value(Ok(Get(Item(directFields, "MLen"), "Value"))));
        Ok(Method(directRs, "Close"));
        Ok(Method(reopened, "Close"));

        // Linked-table readback from a < 2 GiB Standard front-end ACCDB!
        string frontendPath = TempPath(".accdb");
        DBEngineObject engLink = CreateDaoEngine(fresh: true);
        DatabaseObject frontend = CreateDaoDatabase(frontendPath, options: DbVersion120, engine: engLink);
        Assert.Equal(LargeFileState.Standard, frontend.Session.LargeFileState);
        Assert.True(new FileInfo(frontendPath).Length < 256 * 1024);

        DispatchObject linkTd = Recover<DispatchObject>(Ok(Method(frontend, "CreateTableDef", "LinkedT")));
        Ok(Put(linkTd, "Connect", ";DATABASE=" + backendPath));
        Ok(Put(linkTd, "SourceTableName", "T"));
        DispatchObject frontTds = Recover<DispatchObject>(Ok(Get(frontend, "TableDefs")));
        Ok(Method(frontTds, "Append", linkTd));

        DispatchObject linkedRs = Recover<DispatchObject>(Ok(Method(frontend, "OpenRecordset", "SELECT ID, Payload, Len(BigMemo) AS MLen FROM LinkedT WHERE ID IN (1000, 1012) ORDER BY ID", 4)));
        DispatchObject linkedFields = Recover<DispatchObject>(Ok(Get(linkedRs, "Fields")));
        Assert.Equal(1000, Int32Value(Ok(Get(Item(linkedFields, "ID"), "Value"))));
        Assert.Equal("past-2gib-dml", TextValue(Ok(Get(Item(linkedFields, "Payload"), "Value"))));
        Assert.Equal(5000, Int32Value(Ok(Get(Item(linkedFields, "MLen"), "Value"))));
        Ok(Method(linkedRs, "MoveNext"));
        Assert.Equal(1012, Int32Value(Ok(Get(Item(linkedFields, "ID"), "Value"))));
        Assert.Equal(widePayload, TextValue(Ok(Get(Item(linkedFields, "Payload"), "Value"))));
        Ok(Method(linkedRs, "Close"));
        Ok(Method(frontend, "Close"));

        // (b) Recordset.AddNew/Update crossing 524,287 pages auto-seals and commits cleanly.
        string rsPath = CreateSparseAccdbAtStandardWall(largeFileMode: true);
        DBEngineObject engRs = CreateDaoEngine(fresh: true);
        DatabaseObject dbRs = OpenDaoPath(rsPath, exclusive: false, readOnly: false, engine: engRs);
        Assert.Equal(LargeFileState.LargeCapable, dbRs.Session.LargeFileState);
        DispatchObject tblRs = Recover<DispatchObject>(Ok(Method(dbRs, "OpenRecordset", "T", 1)));
        Ok(Method(tblRs, "AddNew"));
        DispatchObject tblFields = Recover<DispatchObject>(Ok(Get(tblRs, "Fields")));
        Ok(Put(Item(tblFields, "ID"), "Value", 2000));
        Ok(Put(Item(tblFields, "Payload"), "Value", "past-2gib-rs"));
        Ok(Put(Item(tblFields, "BigMemo"), "Value", chainMemo));
        Ok(Method(tblRs, "Update"));
        Ok(Method(tblRs, "Close"));
        Assert.Equal(LargeFileState.LargeActive, dbRs.Session.LargeFileState);
        Assert.Equal((byte)0x82, ReadPage0VersionByte(rsPath));
        Assert.True(new FileInfo(rsPath).Length > wallBytes);
        Ok(Method(dbRs, "Close"));

        // (c) SQL DDL CREATE TABLE crossing 524,287 pages auto-seals and succeeds cleanly.
        string ddlPath = CreateSparseAccdbAtStandardWall(largeFileMode: true);
        DBEngineObject engDdl = CreateDaoEngine(fresh: true);
        DatabaseObject dbDdl = OpenDaoPath(ddlPath, exclusive: false, readOnly: false, engine: engDdl);
        Assert.Equal(LargeFileState.LargeCapable, dbDdl.Session.LargeFileState);
        Ok(Method(dbDdl, "Execute", "CREATE TABLE Beyond2G (ID LONG CONSTRAINT PK_B2G PRIMARY KEY, Label TEXT(40))", 128));
        Assert.Equal(LargeFileState.LargeActive, dbDdl.Session.LargeFileState);
        Assert.Equal((byte)0x82, ReadPage0VersionByte(ddlPath));
        Ok(Method(dbDdl, "Execute", "INSERT INTO Beyond2G VALUES (1, 'created-past-2g')", 128));
        DispatchObject b2gRs = Recover<DispatchObject>(Ok(Method(dbDdl, "OpenRecordset", "SELECT Label FROM Beyond2G WHERE ID = 1", 4)));
        Assert.Equal("created-past-2g", TextValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(b2gRs, "Fields"))), "Label"), "Value"))));
        Ok(Method(b2gRs, "Close"));
        Ok(Method(dbDdl, "Close"));

        // (d) SelectRecordset (OpenRecordset("SELECT * FROM T", dbOpenDynaset)) AddNew/Update crossing 524,287 auto-seals cleanly (Gate 4 Finding #3).
        string dynPath = CreateSparseAccdbAtStandardWall(largeFileMode: true);
        DBEngineObject engDyn = CreateDaoEngine(fresh: true);
        DatabaseObject dbDyn = OpenDaoPath(dynPath, exclusive: false, readOnly: false, engine: engDyn);
        Assert.Equal(LargeFileState.LargeCapable, dbDyn.Session.LargeFileState);
        DispatchObject dynRs = Recover<DispatchObject>(Ok(Method(dbDyn, "OpenRecordset", "SELECT ID, Payload, BigMemo FROM T", 2))); // dbOpenDynaset
        Ok(Method(dynRs, "AddNew"));
        DispatchObject dynFields = Recover<DispatchObject>(Ok(Get(dynRs, "Fields")));
        Ok(Put(Item(dynFields, "ID"), "Value", 2500));
        Ok(Put(Item(dynFields, "Payload"), "Value", "past-2gib-dynaset"));
        Ok(Put(Item(dynFields, "BigMemo"), "Value", chainMemo));
        Ok(Method(dynRs, "Update"));
        Ok(Method(dynRs, "Close"));
        Assert.Equal(LargeFileState.LargeActive, dbDyn.Session.LargeFileState);
        Assert.Equal((byte)0x82, ReadPage0VersionByte(dynPath));
        Assert.True(new FileInfo(dynPath).Length > wallBytes);
        Ok(Method(dbDyn, "Close"));

        // (e) Read-only LargeCapable session returns null from TryAutoSealLargeFileMode (Gate 4 Finding #7).
        DatabaseObject roDb = OpenDaoPath(CreateSparseAccdbAtStandardWall(largeFileMode: true), exclusive: false, readOnly: true, engine: engDyn);
        Assert.Null(roDb.Session.TryAutoSealLargeFileMode(roDb.Cache));
        Ok(Method(roDb, "Close"));
    }

    // -------------------------------------------------------------------------
    // 3. LargeCapable held open by a peer: DAO 3704 + 0 bytes written to Page 0
    // -------------------------------------------------------------------------

    [Fact]
    public void LargeCapable_ACCDB_held_by_peer_fails_auto_seal_with_DAO_3704_and_zero_bytes_written()
    {
        string path = CreateSparseAccdbAtStandardWall(largeFileMode: true);
        long wallBytes = (long)(LargeFileMode.StandardMaxPages * (ulong)D.PageSize);
        string chainMemo = ChainMemoLiteral('P');

        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng);
        Assert.Equal(LargeFileState.LargeCapable, db.Session.LargeFileState);

        byte[] page0Before = ReadPage0Bytes(path);
        Assert.Equal((byte)0x02, page0Before[20]);

        // Hold .accdb open from an external handle (simulating live ACE 16 or another process holding .accdb).
        OpenResult peerOpen = WindowsFile.Open(path, Admission.SharedReadWrite);
        Assert.True(peerOpen.Succeeded);
        using (WindowsFile peerHandle = peerOpen.File!)
        {
            // (a) SQL DML INSERT crossing 524,287 MUST fail DAO 3704 with 0 bytes written!
            AssertDaoError(Method(db, "Execute", $"INSERT INTO T (ID, Payload, BigMemo) VALUES (3000, 'peer-blocked', '{chainMemo}')", 128), 3704);
            Assert.Equal(LargeFileState.LargeCapable, db.Session.LargeFileState);
            Assert.Equal(page0Before, ReadPage0Bytes(path));
            Assert.Equal(wallBytes, new FileInfo(path).Length);

            // (b) Recordset.AddNew/Update crossing 524,287 MUST fail DAO 3704 with 0 bytes written!
            DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "T", 1)));
            Ok(Method(rs, "AddNew"));
            DispatchObject fields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
            Ok(Put(Item(fields, "ID"), "Value", 3001));
            Ok(Put(Item(fields, "Payload"), "Value", "rs-peer-blocked"));
            Ok(Put(Item(fields, "BigMemo"), "Value", chainMemo));
            AssertDaoError(Method(rs, "Update"), 3704);
            Ok(Method(rs, "CancelUpdate"));
            Ok(Method(rs, "Close"));
            Assert.Equal(page0Before, ReadPage0Bytes(path));

            // (c) SQL DDL CREATE TABLE crossing 524,287 MUST fail DAO 3704 with 0 bytes written!
            AssertDaoError(Method(db, "Execute", "CREATE TABLE BlockedTbl (ID LONG)", 128), 3704);
            Assert.Equal(page0Before, ReadPage0Bytes(path));
            Assert.Equal(wallBytes, new FileInfo(path).Length);
        }

        // Once the peer releases .accdb, the exact same session remains healthy and auto-seals cleanly!
        Ok(Method(db, "Execute", $"INSERT INTO T (ID, Payload, BigMemo) VALUES (3000, 'peer-cleared', '{chainMemo}')", 128));
        Assert.Equal(LargeFileState.LargeActive, db.Session.LargeFileState);
        Assert.Equal((byte)0x82, ReadPage0VersionByte(path));
        Assert.True(new FileInfo(path).Length > wallBytes);
        Ok(Method(db, "Close"));
    }

    // -------------------------------------------------------------------------
    // 4. Post-seal monotonicity: Rollback / 3022 NEVER unseals Page 0 bit 0x80
    //    (A-04 §4.3, T-LARGE-04, T-LARGE-18)
    // -------------------------------------------------------------------------

    [Fact]
    public void PostSeal_monotonicity_keeps_0x80_durably_sealed_after_explicit_Rollback_and_3022_failure()
    {
        string chainMemo = ChainMemoLiteral('M');

        // Subcase A: Auto-seal triggered inside BeginTrans, followed by explicit Rollback.
        string pathRollback = CreateSparseAccdbAtStandardWall(largeFileMode: true);
        DBEngineObject eng1 = CreateDaoEngine(fresh: true);
        DatabaseObject db1 = OpenDaoPath(pathRollback, exclusive: false, readOnly: false, engine: eng1);
        Assert.Equal(LargeFileState.LargeCapable, db1.Session.LargeFileState);

        DispatchObject ws1 = db1.Workspace;
        Ok(Method(ws1, "BeginTrans"));
        Ok(Method(db1, "Execute", $"INSERT INTO T (ID, Payload, BigMemo) VALUES (4000, 'rolled-back', '{chainMemo}')", 128));
        Assert.Equal(LargeFileState.LargeActive, db1.Session.LargeFileState);
        Assert.Equal((byte)0x82, ReadPage0VersionByte(pathRollback));

        Ok(Method(ws1, "Rollback"));
        Assert.Equal((byte)0x82, ReadPage0VersionByte(pathRollback));
        Assert.Equal(LargeFileState.LargeActive, db1.Session.LargeFileState);

        // Verify row 4000 was rolled back while Page 0 remains durably sealed (0x82).
        DispatchObject rs1 = Recover<DispatchObject>(Ok(Method(db1, "OpenRecordset", "SELECT COUNT(*) AS C FROM T WHERE ID = 4000", 4)));
        Assert.Equal(0, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rs1, "Fields"))), "C"), "Value"))));
        Ok(Method(rs1, "Close"));
        Ok(Method(db1, "Close"));

        // Reopen fresh and confirm 0x82 seal survived Close + Reopen.
        DBEngineObject eng1Reopen = CreateDaoEngine(fresh: true);
        DatabaseObject db1Reopen = OpenDaoPath(pathRollback, exclusive: false, readOnly: false, engine: eng1Reopen);
        Assert.Equal(LargeFileState.LargeActive, db1Reopen.Session.LargeFileState);
        Assert.Equal((byte)0x82, ReadPage0VersionByte(pathRollback));
        Ok(Method(db1Reopen, "Close"));

        // Subcase B: Auto-seal triggered inside BeginTrans, followed by DAO 3022 duplicate-PK failure and Rollback.
        string pathDup = CreateSparseAccdbAtStandardWall(largeFileMode: true);
        DBEngineObject eng2 = CreateDaoEngine(fresh: true);
        DatabaseObject db2 = OpenDaoPath(pathDup, exclusive: false, readOnly: false, engine: eng2);
        DispatchObject ws2 = db2.Workspace;
        Ok(Method(ws2, "BeginTrans"));
        Ok(Method(db2, "Execute", $"INSERT INTO T (ID, Payload, BigMemo) VALUES (4001, 'before-3022', '{chainMemo}')", 128));
        Assert.Equal((byte)0x82, ReadPage0VersionByte(pathDup));
        AssertDaoError(Method(db2, "Execute", "INSERT INTO T (ID, Payload, BigMemo) VALUES (1, 'dup-pk', 'dup')", 128), 3022);
        Ok(Method(ws2, "Rollback"));
        Assert.Equal((byte)0x82, ReadPage0VersionByte(pathDup));
        Assert.Equal(LargeFileState.LargeActive, db2.Session.LargeFileState);
        Ok(Method(db2, "Close"));
    }

    // -------------------------------------------------------------------------
    // 5. NativeCompanionSession live auto-seal on 3049 crossing
    // -------------------------------------------------------------------------

    [Fact]
    public void NativeCompanionSession_auto_seal_on_3049_crossing_exclusive_vs_shared_vs_standard()
    {
        static bool ReadLargeModeProp(IPositionedFile file)
        {
            ulong extentPages = file.GetExtent() / (ulong)D.PageSize;
            var src = new FilePageSource(file, (uint)D.PageSize, LargeFileMode.LargeFileMaxPageNumber, LargeFileMode.LargeFileMaxExtentBytes);
            var probeCache = new PageCache(src, file.Incarnation, D.PageSize, 64);
            probeCache.NoteExtent(extentPages);
            return LargeFileProperty.TryRead(probeCache, D, extentPages, out bool? enabled, out _) && enabled == true;
        }

        // (a) Exclusive LargeCapable NativeCompanionSession auto-seals on 3049 and allocates page 524,287 on retry!
        string exclPath = CreateSparseAccdbAtStandardWall(largeFileMode: true);
        OpenResult exclOpen = WindowsFile.Open(exclPath, Admission.Exclusive);
        Assert.True(exclOpen.Succeeded);
        Assert.True(NativeCompanionSession.TryOpen(
            exclOpen.File!,
            lockFile: null,
            readOnly: false,
            exclusive: true,
            out NativeCompanionSession? exclSession,
            out string? exclFail,
            readHasLargeModeProperty: ReadLargeModeProp), exclFail);
        Assert.NotNull(exclSession);
        using (exclSession)
        {
            Assert.Equal(LargeFileState.LargeCapable, exclSession.LargeFileState);
            NativeCompanionSession activeExcl = exclSession;
            (uint Page, MutationError? Err) result = activeExcl.ExecuteWithAutoSealRetry<(uint Page, MutationError? Err)>(
                action: () =>
                {
                    var alloc = new PageAllocator(activeExcl.Cache, D, activeExcl.PageCount);
                    List<PageEdit> edits = [];
                    if (alloc.TryAllocate(seen: null, edits, out uint p, out _))
                    {
                        return (p, (MutationError?)null);
                    }
                    return (0u, alloc.HitDatabaseSizeLimit ? new MutationError(MutationError.DatabaseSizeLimit, MutationErrorSource.Database) : (MutationError?)null);
                },
                getError: r => r.Err,
                onSealFailure: (err, _) => (0u, (MutationError?)err));

            Assert.Null(result.Err);
            Assert.Equal(524_287u, result.Page);
            Assert.Equal(LargeFileState.LargeActive, activeExcl.LargeFileState);
            Assert.True(activeExcl.Profile.IsLargeFileSealed);
        }
        Assert.Equal((byte)0x82, ReadPage0VersionByte(exclPath));

        // (b) Shared LargeCapable NativeCompanionSession cannot acquire exclusive OS handle -> DAO 3704, 0 bytes modified!
        string sharedPath = CreateSparseAccdbAtStandardWall(largeFileMode: true);
        OpenResult sharedOpen = WindowsFile.Open(sharedPath, Admission.SharedReadWrite);
        Assert.True(sharedOpen.Succeeded);
        LockFile? lf = LockFile.Join(sharedPath, Environment.MachineName, "admin", out int? lockErr);
        Assert.NotNull(lf);
        Assert.Null(lockErr);
        Assert.True(NativeCompanionSession.TryOpen(
            sharedOpen.File!,
            lf!,
            readOnly: false,
            exclusive: false,
            out NativeCompanionSession? sharedSession,
            out string? sharedFail,
            readHasLargeModeProperty: ReadLargeModeProp), sharedFail);
        Assert.NotNull(sharedSession);
        using (sharedSession)
        {
            NativeCompanionSession activeShared = sharedSession;
            Assert.Equal(LargeFileState.LargeCapable, activeShared.LargeFileState);
            MutationError? deniedErr = activeShared.ExecuteWithAutoSealRetry(
                action: () => (MutationError?)new MutationError(MutationError.DatabaseSizeLimit, MutationErrorSource.Database),
                getError: e => e,
                onSealFailure: (err, _) => (MutationError?)err);
            Assert.Equal(MutationError.ExclusiveAccessRequired, deniedErr!.Value.Number);
            Assert.Equal(LargeFileState.LargeCapable, activeShared.LargeFileState);
        }
        Assert.Equal((byte)0x02, ReadPage0VersionByte(sharedPath));

        // (c) Standard exclusive NativeCompanionSession preserves DAO 3049 without sealing.
        string stdPath = CreateSparseAccdbAtStandardWall(largeFileMode: false);
        OpenResult stdOpen = WindowsFile.Open(stdPath, Admission.Exclusive);
        Assert.True(stdOpen.Succeeded);
        Assert.True(NativeCompanionSession.TryOpen(
            stdOpen.File!,
            lockFile: null,
            readOnly: false,
            exclusive: true,
            out NativeCompanionSession? stdSession,
            out string? stdFail,
            readHasLargeModeProperty: ReadLargeModeProp), stdFail);
        Assert.NotNull(stdSession);
        using (stdSession)
        {
            NativeCompanionSession activeStd = stdSession;
            Assert.Equal(LargeFileState.Standard, activeStd.LargeFileState);
            MutationError? kept3049 = activeStd.ExecuteWithAutoSealRetry(
                action: () => (MutationError?)new MutationError(MutationError.DatabaseSizeLimit, MutationErrorSource.Database),
                getError: e => e,
                onSealFailure: (err, _) => (MutationError?)err);
            Assert.Equal(MutationError.DatabaseSizeLimit, kept3049!.Value.Number);
            Assert.Equal(LargeFileState.Standard, activeStd.LargeFileState);
        }
        Assert.Equal((byte)0x02, ReadPage0VersionByte(stdPath));
    }

    // -------------------------------------------------------------------------
    // 6. ACE 16 Interop Layout Check (T-LARGE-03 / T-LARGE-04; LFM-PROP b1675b0488.a1, LFM-SEAL c7628215cf.a1)
    // -------------------------------------------------------------------------

    [Fact]
    public void Ace16_interop_LargeCapable_stays_42_pages_unsealed_and_seal_flips_only_page0_byte20_bit0x80()
    {
        string path = TempPath(".accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, DbLangGeneral + ";CalcDbLargeFile=1", DbVersion120)));
        Assert.Equal(LargeFileState.LargeCapable, db.Session.LargeFileState);
        Assert.Equal(42UL, db.Session.PageCount);
        Ok(Method(db, "Close"));

        // Unsealed LargeCapable < 2 GiB: exact 42 pages, Page 0[20] == 0x02 (ACE 16 native compatible per LFM-PROP).
        byte[] beforeSealPage0 = ReadPage0Bytes(path);
        Assert.Equal(42L * D.PageSize, new FileInfo(path).Length);
        Assert.Equal((byte)0x02, beforeSealPage0[20]);

        // Seal to LargeActive: flips ONLY Page 0 byte 20 by | 0x80 (0x02 -> 0x82; ACE 16 rejects 3956 w/ 0 bytes written per LFM-SEAL).
        DatabaseObject dbSeal = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng);
        LargeFileSealOutcome seal = dbSeal.Session.TrySealLargeFileMode();
        Assert.True(seal.Succeeded, seal.Detail);
        Assert.Equal(LargeFileState.LargeActive, dbSeal.Session.LargeFileState);
        Ok(Method(dbSeal, "Close"));

        byte[] afterSealPage0 = ReadPage0Bytes(path);
        Assert.Equal((byte)(beforeSealPage0[20] | 0x80), afterSealPage0[20]);
        for (int i = 0; i < D.PageSize; i++)
        {
            if (i == 20)
            {
                continue;
            }
            Assert.Equal(beforeSealPage0[i], afterSealPage0[i]);
        }
    }

    // -------------------------------------------------------------------------
    // 7. PoolCoordinatedPublicationTarget.TryAutoSealLargeFileMode (W-13 seam)
    // -------------------------------------------------------------------------

    private sealed class StubAutoSealTarget(LargeFileSealOutcome? nextOutcome) : IPublicationTarget
    {
        public LargeFileSealOutcome? NextOutcome { get; set; } = nextOutcome;

        public int TryAutoSealCalls { get; private set; }

        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return null;
        }

        public LargeFileSealOutcome? TryAutoSealLargeFileMode(PageCache cache)
        {
            TryAutoSealCalls++;
            return NextOutcome;
        }
    }

    [Fact]
    public void PoolCoordinatedPublicationTarget_delegates_auto_seal_when_unshared_and_returns_ExclusiveDenied_when_inproc_session_held()
    {
        string path = TempPath(".accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject setup = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, DbLangGeneral + ";CalcDbLargeFile=1", DbVersion120)));
        Ok(Method(setup, "Close"));

        string fullPath = Path.GetFullPath(path);
        Assert.Null(FileSessionPool.FindCoordinator(fullPath));

        var sealedOutcome = new LargeFileSealOutcome(
            LargeFileSealOutcomeKind.Sealed,
            LargeFileSealState.Sealed,
            Page0SealDurablyFlushed: true,
            RequiresQuarantine: false,
            Error: null,
            Detail: "stub sealed",
            Transitions: [LargeFileSealState.Idle, LargeFileSealState.Sealed]);

        var inner = new StubAutoSealTarget(sealedOutcome);
        IPublicationTarget target = new PoolCoordinatedPublicationTarget(fullPath, inner, "ODBC");
        using var mem = new MemoryDatabaseFile([], D.PageSize);
        var cache = new PageCache(
            new FilePageSource(mem, (uint)D.PageSize, LargeFileMode.LargeFileMaxPageNumber, LargeFileMode.LargeFileMaxExtentBytes),
            mem.Incarnation,
            D.PageSize,
            8);

        // (a) Unshared (no FileSessionPool coordinator): delegates cleanly to inner (both Sealed and null).
        LargeFileSealOutcome? unsharedResult = target.TryAutoSealLargeFileMode(cache);
        Assert.Same(sealedOutcome, unsharedResult);
        Assert.Equal(1, inner.TryAutoSealCalls);

        inner.NextOutcome = null;
        Assert.Null(target.TryAutoSealLargeFileMode(cache));
        Assert.Equal(2, inner.TryAutoSealCalls);

        // (b) Sibling in-process DAO session registered in FileSessionPool -> ExclusiveDenied (DAO 3704), inner NOT invoked!
        inner.NextOutcome = sealedOutcome;
        DatabaseObject sibling = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng);
        try
        {
            Assert.NotNull(FileSessionPool.FindCoordinator(fullPath));
            LargeFileSealOutcome? denied = target.TryAutoSealLargeFileMode(cache);
            Assert.NotNull(denied);
            Assert.False(denied!.Succeeded);
            Assert.Equal(LargeFileSealOutcomeKind.ExclusiveDenied, denied.Kind);
            Assert.Equal(LargeFileSealState.AbortedBeforeSeal, denied.FinalState);
            Assert.False(denied.Page0SealDurablyFlushed);
            Assert.Equal(MutationError.ExclusiveAccessRequired, denied.Error!.Value.Number);
            Assert.Equal(2, inner.TryAutoSealCalls);
        }
        finally
        {
            Ok(Method(sibling, "Close"));
        }

        // (c) After sibling closes (coordinator removed), delegates cleanly again.
        Assert.Null(FileSessionPool.FindCoordinator(fullPath));
        LargeFileSealOutcome? resumed = target.TryAutoSealLargeFileMode(cache);
        Assert.Same(sealedOutcome, resumed);
        Assert.Equal(3, inner.TryAutoSealCalls);
    }
}
