using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Values.Scalar;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 186 Track 2 multi-user and cross-process locking regression tests replaying sealed ACE 16 records in
/// <c>evidence/r-q99-ready-gate/</c>, <c>evidence/r-fix-cat-txn/</c>, and <c>evidence/r-lock-3-4-txn/</c>:
/// <list type="bullet">
/// <item><c>evidence/r-q99-ready-gate/lock-xproc-pessimistic-seechanges-ddl-accdb-mdb</c> (<c>b54d52d4a0.a1</c>) and
/// <c>evidence/r-fix-cat-txn/write-ddl-vs-open-transaction-ddl-first</c> (<c>b883d321ff.a1</c> call b:40):
/// ACCDB and Jet 4 MDB <c>(2, 512, 3)</c> optimistic <c>dbSeeChanges</c> conflict/retry/<c>Move(0)</c> parity,
/// DDL-first transactional peer <c>SELECT</c>/<c>OpenRecordset</c> DAO <c>3261</c> (<c>0x800A0CBD</c>) vs DML-touched
/// peer <c>SELECT</c> admission, and held descriptor vs open cursor DDL <c>3262</c>/<c>3800</c>/<c>3011</c> parity.</item>
/// <item><c>evidence/r-lock-3-4-txn/read-schema-held-descriptors</c> (<c>f506c177f9.a1</c> call 74) and
/// <c>evidence/r-lock-3-4-txn/read-schema-index-held-cursor</c> (<c>8acc9e0d99.a1</c> calls 33-46):
/// non-<c>Idle(8)</c> TableDef refresh on <c>OpenRecordset</c> detecting peer drop+recreate (<c>3011</c>) while
/// preserving held descriptors and detecting peer <c>DROP INDEX</c>/<c>CREATE INDEX</c> (<c>3800</c> / live seek).</item>
/// <item><c>evidence/r-q99-ready-gate/lock-xproc-slot-reuse-and-refresh-ladder-accdb-mdb</c> (<c>4445970ffd.a1</c>) and
/// <c>evidence/r-lock-3-4-txn/read-refresh-elapsed</c> (<c>98d338940d.a1</c> calls 34, 40):
/// <c>DBEngine.Idle(8)</c> immediate refresh on held dynaset + table-type cursors on ACCDB and Jet 4 MDB before
/// <c>Move(0)</c>, <c>Requery()</c> (<c>3251</c> on table-type, admitted on MDB dynaset), and <c>dbPageTimeout</c>
/// elapsed refresh on live <c>Field.Value</c>/<c>Collect</c> reads.</item>
/// <item><c>evidence/r-lock-3-4-txn/txn-stmt-blocked-in-txn</c> (<c>3f3c4fb253.a1</c>) and
/// <c>evidence/r-lock-3-4-txn/txn-stmt-blocked-no-scope</c> (<c>11dfd6e300.a1</c>):
/// non-<c>dbFailOnError</c> <c>UPDATE</c> skipping externally OS-locked pages (<c>RecordsAffected = 0</c>, no error)
/// vs <c>dbFailOnError</c> failing <c>3260</c>.</item>
/// <item><c>evidence/r-q99-ready-gate/expr-clock-default-and-find-accdb</c> (<c>c68b9d07f5.a1</c> calls 28-313):
/// <see cref="FieldValidationRuleValidator.ValidateDefaultValue"/> admitting <c>=Timer()</c>, <c>=Date()</c>,
/// <c>=Now()</c>, <c>=Time()</c> on <c>Byte</c>, <c>YesNo</c>, <c>Single</c>, <c>Decimal</c>, <c>Memo</c>, and
/// <c>BigInt</c> while failing DAO <c>6</c> Overflow when out of range on <c>Byte</c> or <c>YesNo</c>.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave186MultiUserLockingWave2Tests : ComManagedTestBase
{
    private const string RLock34TxnMainAccdbSha = "d13aa3a9aa41e0498f91377b1d936ddef59367392f9827944b37c17c0a7a6a44";

    [Theory]
    [InlineData(128, ".accdb")]
    [InlineData(64, ".mdb")]
    public void Lock_xproc_pessimistic_seechanges_ddl_accdb_and_mdb_parity(int createVersion, string ext)
    {
        // evidence/r-q99-ready-gate/lock-xproc-pessimistic-seechanges-ddl-accdb-mdb (b54d52d4a0.a1):
        // Part 1 (calls 28-57 ACCDB, 121-150 MDB): (2, 512, 3) dbSeeChanges optimistic conflict 3197, retry overwrite,
        // and Move(0) discard/refresh.
        // Part 2 (calls 62-78, b:25-b:47 ACCDB; 155-171, b:111-b:133 MDB): DML-first U vs DDL-first U2 inside BeginTrans,
        // peer DDL 3262 on both, peer SELECT succeeds on U and fails DAO 3261 on U2.
        // Part 3 (calls 80-89, b:53-b:80 ACCDB; 173-182, b:139-b:166 MDB): held Recordset blocks peer DDL with 3262;
        // held TableDef/Index alone allow peer DDL; after Idle(8), old Index fails 3800, SELECT * sees new columns,
        // and dropped H2 fails 3011.
        string path = TempPath(ext);
        DBEngineObject engSetup = CreateDaoEngine(fresh: true);
        DatabaseObject dbSetup = CreateDaoDatabase(path, options: createVersion, engine: engSetup);
        Ok(Method(dbSetup, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, N LONG, V LONG, Pad TEXT(255))", 128));
        Ok(Method(dbSetup, "Execute", "INSERT INTO T (ID, N, V, Pad) VALUES (1, 101, 10, String(200, 'a'))", 128));
        Ok(Method(dbSetup, "Execute", "INSERT INTO T (ID, N, V, Pad) VALUES (2, 102, 20, String(200, 'b'))", 128));
        Ok(Method(dbSetup, "Execute", "INSERT INTO T (ID, N, V, Pad) VALUES (3, 103, 30, String(200, 'c'))", 128));
        Ok(Method(dbSetup, "Execute", "INSERT INTO T (ID, N, V, Pad) VALUES (4, 104, 40, String(200, 'd'))", 128));
        Ok(Method(dbSetup, "Execute", "INSERT INTO T (ID, N, V, Pad) SELECT ID + 4, N + 4, V, Pad FROM T", 128));
        Ok(Method(dbSetup, "Execute", "INSERT INTO T (ID, N, V, Pad) SELECT ID + 8, N + 8, V, Pad FROM T", 128));
        Ok(Method(dbSetup, "Execute", "INSERT INTO T (ID, N, V, Pad) SELECT ID + 16, N + 16, V, Pad FROM T", 128));
        Ok(Method(dbSetup, "Execute", "INSERT INTO T (ID, N, V, Pad) SELECT ID + 32, N + 32, V, Pad FROM T", 128));
        Ok(Method(dbSetup, "Execute", "CREATE TABLE U (ID LONG CONSTRAINT PK_U PRIMARY KEY, N LONG, W TEXT(50))", 128));
        Ok(Method(dbSetup, "Execute", "INSERT INTO U (ID, N, W) VALUES (1, 10, 'u1')", 128));
        Ok(Method(dbSetup, "Execute", "INSERT INTO U (ID, N, W) VALUES (2, 20, 'u2')", 128));
        Ok(Method(dbSetup, "Execute", "CREATE TABLE U2 (ID LONG CONSTRAINT PK_U2 PRIMARY KEY, N LONG, W TEXT(50))", 128));
        Ok(Method(dbSetup, "Execute", "INSERT INTO U2 (ID, N, W) VALUES (1, 10, 'u2a')", 128));
        Ok(Method(dbSetup, "Execute", "CREATE TABLE H (ID LONG CONSTRAINT PK_H PRIMARY KEY, K LONG, W TEXT(50))", 128));
        Ok(Method(dbSetup, "Execute", "CREATE INDEX IX_HK ON H (K)", 128));
        Ok(Method(dbSetup, "Execute", "INSERT INTO H (ID, K, W) VALUES (1, 100, 'h1')", 128));
        Ok(Method(dbSetup, "Execute", "INSERT INTO H (ID, K, W) VALUES (2, 200, 'h2')", 128));
        Ok(Method(dbSetup, "Execute", "CREATE TABLE H2 (ID LONG CONSTRAINT PK_H2 PRIMARY KEY, V LONG)", 128));
        Ok(Method(dbSetup, "Execute", "INSERT INTO H2 (ID, V) VALUES (1, 11)", 128));
        Ok(Method(dbSetup, "Close"));

        DBEngineObject engA = CreateDaoEngine(fresh: true);
        Ok(Method(engA, "SetOption", 57, 1));
        Ok(Method(engA, "SetOption", 63, 5));
        DispatchObject wsA = Item(Recover<DispatchObject>(Ok(Get(engA, "Workspaces"))), 0);
        DatabaseObject dbA = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engA);

        DBEngineObject engB = CreateDaoEngine(fresh: true);
        Ok(Method(engB, "SetOption", 57, 1));
        Ok(Method(engB, "SetOption", 63, 5));
        DispatchObject wsB = Item(Recover<DispatchObject>(Ok(Get(engB, "Workspaces"))), 0);
        DatabaseObject dbB = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engB);

        // --- Part 1: (2, 512, 3) dbSeeChanges optimistic conflict & Move(0) ---
        DispatchObject ra = Recover<DispatchObject>(Ok(Method(dbA, "OpenRecordset", "SELECT * FROM T WHERE ID = 1", 2, 512, 3)));
        DispatchObject raf = Recover<DispatchObject>(Ok(Get(ra, "Fields")));
        DispatchObject raN = Item(raf, "N");
        DispatchObject raV = Item(raf, "V");

        Ok(Method(ra, "Edit"));
        Ok(Put(raN, "Value", 9001));
        Assert.Equal((short)1, Int16Value(Ok(Get(ra, "EditMode"))));

        Ok(Method(wsB, "BeginTrans"));
        Ok(Method(dbB, "Execute", "UPDATE T SET N = 2002 WHERE ID = 2", 128));
        Ok(Method(dbB, "Execute", "UPDATE T SET N = 6400 WHERE ID = 64", 128));
        Ok(Method(dbB, "Execute", "UPDATE T SET V = 777 WHERE ID = 1", 128));
        Ok(Method(wsB, "CommitTrans"));

        Assert.Equal(3197, Fail(Method(ra, "Update")).Number);
        Assert.Equal((short)1, Int16Value(Ok(Get(ra, "EditMode"))));
        Ok(Method(ra, "Update"));
        Assert.Equal((short)0, Int16Value(Ok(Get(ra, "EditMode"))));
        Ok(Method(ra, "Move", 0));
        Assert.Equal((short)0, Int16Value(Ok(Get(ra, "EditMode"))));
        Assert.Equal(3020, Fail(Method(ra, "CancelUpdate")).Number);
        Assert.Equal(9001, Int32Value(Ok(Get(raN, "Value"))));
        Assert.Equal(10, Int32Value(Ok(Get(raV, "Value"))));

        Ok(Method(ra, "Edit"));
        Ok(Put(raN, "Value", 9002));
        Ok(Method(wsB, "BeginTrans"));
        Ok(Method(dbB, "Execute", "UPDATE T SET N = 5555 WHERE ID = 1", 128));
        Ok(Method(wsB, "CommitTrans"));

        Assert.Equal(3197, Fail(Method(ra, "Update")).Number);
        Assert.Equal((short)1, Int16Value(Ok(Get(ra, "EditMode"))));
        Ok(Method(ra, "Move", 0));
        Assert.Equal((short)0, Int16Value(Ok(Get(ra, "EditMode"))));
        Assert.Equal(3020, Fail(Method(ra, "CancelUpdate")).Number);
        Assert.Equal(5555, Int32Value(Ok(Get(raN, "Value"))));
        Assert.Equal(10, Int32Value(Ok(Get(raV, "Value"))));
        Ok(Method(ra, "Close"));

        // --- Part 2: DML-first U vs DDL-first U2 inside BeginTrans ---
        Ok(Method(wsA, "BeginTrans"));
        Ok(Method(dbA, "Execute", "INSERT INTO U (ID, N, W) VALUES (10, 100, 'txn')", 128));
        Assert.Equal(3211, Fail(Method(dbA, "Execute", "ALTER TABLE U ADD COLUMN Za LONG", 128)).Number);
        Assert.Equal(3211, Fail(Method(dbA, "Execute", "CREATE INDEX IX_UN ON U (N)", 128)).Number);
        Ok(Method(dbA, "Execute", "ALTER TABLE U2 ADD COLUMN Za LONG", 128));

        // Peer DDL fails 3262 on both U and U2.
        Assert.Equal(3262, Fail(Method(dbB, "Execute", "ALTER TABLE U ADD COLUMN Zb LONG", 128)).Number);
        Assert.Equal(3262, Fail(Method(dbB, "Execute", "CREATE INDEX IX_UW ON U (W)", 128)).Number);
        Assert.Equal(3262, Fail(Method(dbB, "Execute", "DROP TABLE U", 128)).Number);
        Assert.Equal(3262, Fail(Method(dbB, "Execute", "ALTER TABLE U2 ADD COLUMN Zb LONG", 128)).Number);
        Assert.Equal(3262, Fail(Method(dbB, "Execute", "CREATE INDEX IX_U2W ON U2 (W)", 128)).Number);
        Assert.Equal(3262, Fail(Method(dbB, "Execute", "DROP TABLE U2", 128)).Number);

        // Peer SELECT on DML-touched U succeeds and sees committed rows.
        Assert.Equal(2, ReadSingleInt32(dbB, "SELECT COUNT(*) FROM U"));

        // Peer SELECT / OpenRecordset on DDL-first U2 fails DAO 3261 (0x800A0CBD).
        Failure select3261 = Fail(Method(dbB, "OpenRecordset", "SELECT * FROM U2 ORDER BY ID", 4));
        Assert.Equal(FailureKind.Dao, select3261.Kind);
        Assert.Equal(3261, select3261.Number);
        Assert.Equal(unchecked((int)0x800A0CBD), select3261.Scode);
        Assert.Equal("DAO.Database", select3261.Source);
        Assert.StartsWith("Table 'U2' is exclusively locked by user '", select3261.Description, StringComparison.Ordinal);
        Assert.Equal("jeterr40.chm", select3261.HelpFile);
        Assert.Equal(5003261, select3261.HelpContext);
        Assert.False(select3261.PublishesErrorInfo);

        Failure table3261 = Fail(Method(dbB, "OpenRecordset", "U2", 1));
        Assert.Equal(3261, table3261.Number);
        Failure dynaset3261 = Fail(Method(dbB, "OpenRecordset", "SELECT * FROM U2 ORDER BY ID", 2));
        Assert.Equal(3261, dynaset3261.Number);

        Ok(Method(wsA, "Rollback"));

        // After Rollback, peer SELECT on U2 succeeds.
        Assert.Equal(1, ReadSingleInt32(dbB, "SELECT COUNT(*) FROM U2"));

        // Also verify transactional CREATE INDEX on U2 holds the same exclusive table lock -> peer SELECT 3261.
        Ok(Method(wsA, "BeginTrans"));
        Ok(Method(dbA, "Execute", "CREATE INDEX IX_U2N ON U2 (N)", 128));
        Assert.Equal(3261, Fail(Method(dbB, "OpenRecordset", "SELECT * FROM U2 ORDER BY ID", 4)).Number);
        Assert.Equal(3261, Fail(Method(dbB, "OpenRecordset", "U2", 1)).Number);
        Ok(Method(wsA, "Rollback"));
        Assert.Equal(1, ReadSingleInt32(dbB, "SELECT COUNT(*) FROM U2"));

        // --- Part 3: Held descriptors vs open Recordset against peer DDL ---
        DispatchObject bTds = Recover<DispatchObject>(Ok(Get(dbB, "TableDefs")));
        DispatchObject bTh = Item(bTds, "H");
        DispatchObject bThIx = Recover<DispatchObject>(Ok(Get(bTh, "Indexes")));
        DispatchObject bThIxK = Item(bThIx, "IX_HK");
        Assert.Equal("IX_HK", TextValue(Ok(Get(bThIxK, "Name"))));
        DispatchObject bTh2 = Item(bTds, "H2");

        DispatchObject bRh = Recover<DispatchObject>(Ok(Method(dbB, "OpenRecordset", "H", 1)));
        Ok(Put(bRh, "Index", "IX_HK"));
        Ok(Method(bRh, "MoveFirst"));

        // Holding an open Recordset blocks peer DROP INDEX / ALTER TABLE / DROP TABLE with 3262.
        Assert.Equal(3262, Fail(Method(dbA, "Execute", "DROP INDEX IX_HK ON H", 128)).Number);
        Assert.Equal(3262, Fail(Method(dbA, "Execute", "ALTER TABLE H ADD COLUMN Z1 LONG", 128)).Number);
        Assert.Equal(3262, Fail(Method(dbA, "Execute", "DROP TABLE H", 128)).Number);

        // Close Recordset while keeping TableDef("H"), Index("IX_HK"), TableDef("H2") alive -> peer DDL succeeds.
        Ok(Method(bRh, "Close"));
        Ok(Method(dbA, "Execute", "DROP INDEX IX_HK ON H", 128));
        Ok(Method(dbA, "Execute", "ALTER TABLE H ADD COLUMN Z1 LONG", 128));
        Ok(Method(dbA, "Execute", "ALTER TABLE H DROP COLUMN W", 128));
        Ok(Method(dbA, "Execute", "DROP TABLE H2", 128));

        // After Idle(8): held Index/TableDef wrappers keep cached names, new OpenRecordset("H", 1) fails 3800 on IX_HK,
        // SELECT * FROM H sees ["ID", "K", "Z1"], and OpenRecordset("H2", 1) fails 3011.
        Ok(Method(engB, "Idle", 8));
        Assert.Equal("IX_HK", TextValue(Ok(Get(bThIxK, "Name"))));

        DispatchObject bRh2 = Recover<DispatchObject>(Ok(Method(dbB, "OpenRecordset", "H", 1)));
        Failure idx3800 = Fail(Put(bRh2, "Index", "IX_HK"));
        Assert.Equal(FailureKind.Dao, idx3800.Kind);
        Assert.Equal(3800, idx3800.Number);
        Assert.Equal(unchecked((int)0x800A0ED8), idx3800.Scode);
        Ok(Method(bRh2, "Close"));

        DispatchObject bRhs = Recover<DispatchObject>(Ok(Method(dbB, "OpenRecordset", "SELECT * FROM H ORDER BY ID", 4)));
        DispatchObject bRhsf = Recover<DispatchObject>(Ok(Get(bRhs, "Fields")));
        Assert.Equal((short)3, Int16Value(Ok(Get(bRhsf, "Count"))));
        Assert.Equal("ID", TextValue(Ok(Get(Item(bRhsf, 0), "Name"))));
        Assert.Equal("K", TextValue(Ok(Get(Item(bRhsf, 1), "Name"))));
        Assert.Equal("Z1", TextValue(Ok(Get(Item(bRhsf, 2), "Name"))));
        Ok(Method(bRhs, "Close"));

        Assert.Equal("H2", TextValue(Ok(Get(bTh2, "Name"))));
        Failure drop3011 = Fail(Method(dbB, "OpenRecordset", "H2", 1));
        Assert.Equal(FailureKind.Dao, drop3011.Kind);
        Assert.Equal(3011, drop3011.Number);
        Assert.Equal(unchecked((int)0x800A0BC3), drop3011.Scode);

        Ok(Method(dbB, "Close"));
        Ok(Method(dbA, "Close"));
        Assert.Equal(0, ComDatabaseSession.ActiveSameThreadLockCountForTest(path));
    }

    [Fact]
    public void Read_schema_held_descriptors_and_index_held_cursor_without_idle8()
    {
        // --- Case 1: evidence/r-lock-3-4-txn/read-schema-held-descriptors (f506c177f9.a1 call 74) ---
        string path1 = CopyFixture(RLock34TxnMainAccdbSha, "w186-held-descriptors.accdb");
        DBEngineObject engA1 = CreateDaoEngine(fresh: true);
        DatabaseObject dbA1 = OpenDaoPath(path1, exclusive: false, readOnly: false, engine: engA1);

        DBEngineObject engB1 = CreateDaoEngine(fresh: true);
        Ok(Method(engB1, "SetOption", 57, 1));
        Ok(Method(engB1, "SetOption", 63, 5));
        DatabaseObject dbB1 = OpenDaoPath(path1, exclusive: false, readOnly: false, engine: engB1);

        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(dbA1, "TableDefs")));
        DispatchObject tdfU = Item(tdfs, "U");
        DispatchObject tflU = Recover<DispatchObject>(Ok(Get(tdfU, "Fields")));
        DispatchObject tixU = Recover<DispatchObject>(Ok(Get(tdfU, "Indexes")));
        DispatchObject qdfs = Recover<DispatchObject>(Ok(Get(dbA1, "QueryDefs")));
        DispatchObject qdT = Item(qdfs, "QT");

        DispatchObject ru = Recover<DispatchObject>(Ok(Method(dbA1, "OpenRecordset", "SELECT ID, N, W FROM U ORDER BY ID", 2)));
        DispatchObject rq = Recover<DispatchObject>(Ok(Method(qdT, "OpenRecordset", 4)));

        // Peer DDL on U blocked by open ru with 3262.
        Assert.Equal(3262, Fail(Method(dbB1, "Execute", "ALTER TABLE U ADD COLUMN Z1 LONG", 128)).Number);
        Assert.Equal(3262, Fail(Method(dbB1, "Execute", "CREATE INDEX IX_U1 ON U (N)", 128)).Number);

        // Close cursors while holding tdfU/tflU/tixU/qdT.
        Ok(Method(ru, "Close"));
        Ok(Method(rq, "Close"));

        // Peer drops U and recreates U with a new schema at a new TDEF page.
        Ok(Method(dbB1, "Execute", "ALTER TABLE U ADD COLUMN Z2 LONG", 128));
        Ok(Method(dbB1, "Execute", "ALTER TABLE U DROP COLUMN W", 128));
        Ok(Method(dbB1, "Execute", "DROP TABLE U", 128));
        Ok(Method(dbB1, "Execute", "CREATE TABLE U (ID TEXT(10) CONSTRAINT PK_U PRIMARY KEY, Q DOUBLE)", 128));
        Ok(Method(dbB1, "Execute", "INSERT INTO U VALUES ('x', 1.5)", 128));

        // Without Idle(8), held descriptors keep old schema; TableDefs.Refresh within timeout keeps them;
        // call 74: OpenRecordset("SELECT * FROM U", 4) fails DAO 3011 while qdT.OpenRecordset(4) on T succeeds.
        Ok(Method(tdfs, "Refresh"));
        Assert.Equal("U", TextValue(Ok(Get(tdfU, "Name"))));
        Assert.Equal((short)3, Int16Value(Ok(Get(tflU, "Count"))));
        Assert.Equal((short)1, Int16Value(Ok(Get(tixU, "Count"))));

        Failure selectDropped = Fail(Method(dbA1, "OpenRecordset", "SELECT * FROM U", 4));
        Assert.Equal(FailureKind.Dao, selectDropped.Kind);
        Assert.Equal(3011, selectDropped.Number);
        Assert.Equal(unchecked((int)0x800A0BC3), selectDropped.Scode);

        DispatchObject rq2 = Recover<DispatchObject>(Ok(Method(qdT, "OpenRecordset", 4)));
        Assert.False(BoolValue(Ok(Get(rq2, "EOF"))));
        Ok(Method(rq2, "Close"));
        Ok(Method(dbB1, "Close"));
        Ok(Method(dbA1, "Close"));

        // --- Case 2: evidence/r-lock-3-4-txn/read-schema-index-held-cursor (8acc9e0d99.a1 calls 33-46) ---
        string path2 = CopyFixture(RLock34TxnMainAccdbSha, "w186-index-held-cursor.accdb");
        DBEngineObject engA2 = CreateDaoEngine(fresh: true);
        DatabaseObject dbA2 = OpenDaoPath(path2, exclusive: false, readOnly: false, engine: engA2);

        DBEngineObject engB2 = CreateDaoEngine(fresh: true);
        Ok(Method(engB2, "SetOption", 57, 1));
        Ok(Method(engB2, "SetOption", 63, 5));
        DatabaseObject dbB2 = OpenDaoPath(path2, exclusive: false, readOnly: false, engine: engB2);

        DispatchObject rt = Recover<DispatchObject>(Ok(Method(dbA2, "OpenRecordset", "T", 1)));
        Ok(Put(rt, "Index", "IX_N"));
        Ok(Method(rt, "MoveFirst"));

        Assert.Equal(3262, Fail(Method(dbB2, "Execute", "DROP INDEX IX_N ON T", 128)).Number);
        Assert.Equal(3262, Fail(Method(dbB2, "Execute", "CREATE INDEX IX_V ON T (V)", 128)).Number);

        Ok(Method(rt, "Close"));
        Ok(Method(dbB2, "Execute", "DROP INDEX IX_N ON T", 128));
        Ok(Method(dbB2, "Execute", "CREATE INDEX IX_V2 ON T (V DESC)", 128));

        // Without Idle(8), reopening T sees IX_N dropped (3800), IX_V absent (3800), and IX_V2 usable.
        DispatchObject rt2 = Recover<DispatchObject>(Ok(Method(dbA2, "OpenRecordset", "T", 1)));
        Assert.Equal(3800, Fail(Put(rt2, "Index", "IX_N")).Number);
        Assert.Equal("", TextValue(Ok(Get(rt2, "Index"))));
        Assert.Equal(3800, Fail(Put(rt2, "Index", "IX_V")).Number);
        Ok(Put(rt2, "Index", "IX_V2"));
        Assert.Equal("IX_V2", TextValue(Ok(Get(rt2, "Index"))));
        Ok(Method(rt2, "MoveFirst"));
        Assert.False(BoolValue(Ok(Get(rt2, "EOF"))));

        Ok(Method(rt2, "Close"));
        Ok(Method(dbB2, "Close"));
        Ok(Method(dbA2, "Close"));
    }

    [Theory]
    [InlineData(128, ".accdb")]
    [InlineData(64, ".mdb")]
    public void Lock_xproc_refresh_ladder_and_elapsed_timeout_accdb_and_mdb(int createVersion, string ext)
    {
        // evidence/r-q99-ready-gate/lock-xproc-slot-reuse-and-refresh-ladder-accdb-mdb (4445970ffd.a1 calls b:60-b:105, b:169-b:214)
        // and evidence/r-lock-3-4-txn/read-refresh-elapsed (98d338940d.a1 calls 34, 37, 40):
        string path = TempPath(ext);
        DBEngineObject engSetup = CreateDaoEngine(fresh: true);
        DatabaseObject dbSetup = CreateDaoDatabase(path, options: createVersion, engine: engSetup);
        Ok(Method(dbSetup, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, N LONG)", 128));
        Ok(Method(dbSetup, "Execute", "INSERT INTO T (ID, N) VALUES (1, 11)", 128));
        Ok(Method(dbSetup, "Execute", "INSERT INTO T (ID, N) VALUES (2, 20)", 128));
        Ok(Method(dbSetup, "Close"));

        DBEngineObject engA = CreateDaoEngine(fresh: true);
        DispatchObject wsA = Item(Recover<DispatchObject>(Ok(Get(engA, "Workspaces"))), 0);
        DatabaseObject dbA = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engA);

        DBEngineObject engB = CreateDaoEngine(fresh: true);
        DatabaseObject dbB = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engB);

        DispatchObject bd = Recover<DispatchObject>(Ok(Method(dbB, "OpenRecordset", "SELECT ID, N FROM T WHERE ID = 1", 2)));
        DispatchObject bs = Recover<DispatchObject>(Ok(Method(dbB, "OpenRecordset", "SELECT ID, N FROM T WHERE ID = 1 ORDER BY ID", 4)));
        DispatchObject bt = Recover<DispatchObject>(Ok(Method(dbB, "OpenRecordset", "T", 1)));
        Ok(Put(bt, "Index", "PK_T"));
        Ok(Method(bt, "MoveFirst"));
        Assert.Equal(11, Int32Value(Ok(Get(bd, "Collect", "N"))));
        Assert.Equal(11, Int32Value(Ok(Get(bt, "Collect", "N"))));

        // Step 1: committed peer update 201 -> held cursors stay stale before Idle(8) / timeout.
        CommitUpdate(wsA, dbA, 201);
        Assert.Equal(11, Int32Value(Ok(Get(bd, "Collect", "N"))));
        Assert.Equal(11, Int32Value(Ok(Get(bt, "Collect", "N"))));

        // Step 2: committed peer update 202 -> Move(0) within timeout stays stale.
        CommitUpdate(wsA, dbA, 202);
        Ok(Method(bd, "Move", 0));
        Ok(Method(bt, "Move", 0));
        Assert.Equal(11, Int32Value(Ok(Get(bd, "Collect", "N"))));
        Assert.Equal(11, Int32Value(Ok(Get(bt, "Collect", "N"))));

        // Step 3: committed peer update 203 -> DBEngine.Idle(8) refreshes bd and bt immediately BEFORE Move(0)!
        CommitUpdate(wsA, dbA, 203);
        Ok(Method(engB, "Idle", 8));
        Assert.Equal(203, Int32Value(Ok(Get(bd, "Collect", "N"))));
        Assert.Equal(203, Int32Value(Ok(Get(bt, "Collect", "N"))));
        Ok(Method(bd, "Move", 0));
        Ok(Method(bt, "Move", 0));
        Assert.Equal(203, Int32Value(Ok(Get(bd, "Collect", "N"))));
        Assert.Equal(203, Int32Value(Ok(Get(bt, "Collect", "N"))));

        // Step 4: committed peer update 204 -> Requery alone stays at 203 on bd and fails 3251 on bt;
        // Idle(8) + Requery refreshes both to 204 (bt.Requery still fails 3251).
        CommitUpdate(wsA, dbA, 204);
        Ok(Method(bd, "Requery"));
        Assert.Equal(3251, Fail(Method(bt, "Requery")).Number);
        Assert.Equal(203, Int32Value(Ok(Get(bd, "Collect", "N"))));
        Assert.Equal(203, Int32Value(Ok(Get(bt, "Collect", "N"))));
        Ok(Method(engB, "Idle", 8));
        Ok(Method(bd, "Requery"));
        Assert.Equal(3251, Fail(Method(bt, "Requery")).Number);
        Assert.Equal(204, Int32Value(Ok(Get(bd, "Collect", "N"))));
        Assert.Equal(204, Int32Value(Ok(Get(bt, "Collect", "N"))));

        // Step 5: SetOption(6, 100) + update 205 -> within default 5000ms timeout stays 204 on both ACCDB and MDB;
        // on ACCDB, once dbPageTimeout (5000 ms) elapses (read-refresh-elapsed calls 34, 37, 40), direct Field.Value /
        // Collect refreshes bd and bt to 205 without Move(0) or Idle(8), while snapshot bs remains frozen at 11.
        Ok(Method(engB, "SetOption", 6, 100));
        CommitUpdate(wsA, dbA, 205);
        Ok(Method(bd, "Move", 0));
        Ok(Method(bt, "Move", 0));
        Assert.Equal(204, Int32Value(Ok(Get(bd, "Collect", "N"))));
        Assert.Equal(204, Int32Value(Ok(Get(bt, "Collect", "N"))));

        if (createVersion == DbVersion120)
        {
            dbB.Session.AdvanceDiskRefreshClockForTest(6500);
            Assert.Equal(205, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(bd, "Fields"))), "N"), "Value"))));
            Assert.Equal(11, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(bs, "Fields"))), "N"), "Value"))));
            Assert.Equal(205, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(bt, "Fields"))), "N"), "Value"))));
        }

        Ok(Method(engB, "SetOption", 6, 5000));
        Ok(Method(bd, "Close"));
        Ok(Method(bs, "Close"));
        Ok(Method(bt, "Close"));
        Ok(Method(dbB, "Close"));
        Ok(Method(dbA, "Close"));
    }

    [Fact]
    public void Txn_stmt_blocked_in_txn_and_no_scope_skip_locked_non_failonerror_and_fail_3260_with_failonerror()
    {
        // --- Case 1: evidence/r-lock-3-4-txn/txn-stmt-blocked-in-txn (3f3c4fb253.a1) ---
        string path1 = CopyFixture(RLock34TxnMainAccdbSha, "w186-stmt-blocked-in-txn.accdb");
        DBEngineObject engA1 = CreateDaoEngine(fresh: true);
        DatabaseObject dbA1 = OpenDaoPath(path1, exclusive: false, readOnly: false, engine: engA1);

        DBEngineObject engB1 = CreateDaoEngine(fresh: true);
        Ok(Method(engB1, "SetOption", 57, 1));
        Ok(Method(engB1, "SetOption", 63, 5));
        DispatchObject wsB1 = Item(Recover<DispatchObject>(Ok(Get(engB1, "Workspaces"))), 0);
        DatabaseObject dbB1 = OpenDaoPath(path1, exclusive: false, readOnly: false, engine: engB1);

        // a holds pessimistic Edit on ID = 30 (locking page containing IDs 30..32).
        DispatchObject ra1 = Recover<DispatchObject>(Ok(Method(dbA1, "OpenRecordset", "SELECT * FROM T WHERE ID = 30", 2, 0, 2)));
        Ok(Method(ra1, "Edit"));
        Ok(Put(Item(Recover<DispatchObject>(Ok(Get(ra1, "Fields"))), "N"), "Value", 7030));

        // b inside BeginTrans: UPDATE 1 (128) -> 1; UPDATE 30..32 (options=0, no FailOnError) -> succeeds, RecordsAffected=0, Errors=0;
        // UPDATE 50 (128) -> 1; CommitTrans.
        Ok(Method(wsB1, "BeginTrans"));
        Ok(Method(dbB1, "Execute", "UPDATE T SET V = V + 1 WHERE ID = 1", 128));
        Assert.Equal(1, Int32Value(Ok(Get(dbB1, "RecordsAffected"))));

        Ok(Method(dbB1, "Execute", "UPDATE T SET V = V + 100 WHERE ID BETWEEN 30 AND 32"));
        Assert.Equal(0, Int32Value(Ok(Get(dbB1, "RecordsAffected"))));
        Assert.Equal((short)0, Int16Value(Ok(Get(Recover<DispatchObject>(Ok(Get(engB1, "Errors"))), "Count"))));

        // Negative boundary: mixed unlocked + locked pages in non-dbFailOnError UPDATE stays refused by name.
        Failure mixed = Fail(Method(dbB1, "Execute", "UPDATE T SET V = V + 100 WHERE ID IN (1, 30)"));
        Assert.Equal(FailureKind.NotModelled, mixed.Kind);
        Assert.StartsWith("NotModelled.ExternalUpdateSkipLockedPages", mixed.Description, StringComparison.Ordinal);

        Ok(Method(dbB1, "Execute", "UPDATE T SET V = V + 1 WHERE ID = 50", 128));
        Assert.Equal(1, Int32Value(Ok(Get(dbB1, "RecordsAffected"))));
        Ok(Method(wsB1, "CommitTrans"));

        Ok(Method(ra1, "CancelUpdate"));
        Ok(Method(ra1, "Close"));

        // Phase 2: a holds pessimistic Edit on ID = 42; b runs UPDATE 40..42 WITH dbFailOnError (128) -> 3260.
        DispatchObject ra2 = Recover<DispatchObject>(Ok(Method(dbA1, "OpenRecordset", "SELECT * FROM T WHERE ID = 42", 2, 0, 2)));
        Ok(Method(ra2, "Edit"));
        Ok(Put(Item(Recover<DispatchObject>(Ok(Get(ra2, "Fields"))), "N"), "Value", 7042));

        Ok(Method(wsB1, "BeginTrans"));
        Ok(Method(dbB1, "Execute", "UPDATE T SET V = V + 1 WHERE ID = 2", 128));
        Assert.Equal(3260, Fail(Method(dbB1, "Execute", "UPDATE T SET V = V + 100 WHERE ID BETWEEN 40 AND 42", 128)).Number);
        Assert.Equal(0, Int32Value(Ok(Get(dbB1, "RecordsAffected"))));
        Ok(Method(dbB1, "Execute", "UPDATE T SET V = V + 1 WHERE ID = 51", 128));
        Ok(Method(wsB1, "Rollback"));

        Ok(Method(ra2, "CancelUpdate"));
        Ok(Method(ra2, "Close"));
        Ok(Method(dbB1, "Close"));
        Ok(Method(dbA1, "Close"));

        DBEngineObject engCheck1 = CreateDaoEngine(fresh: true);
        DatabaseObject dbCheck1 = OpenDaoPath(path1, exclusive: false, readOnly: true, engine: engCheck1);
        Assert.Equal(1, ReadSingleInt32(dbCheck1, "SELECT V FROM T WHERE ID = 1"));
        Assert.Equal(0, ReadSingleInt32(dbCheck1, "SELECT V FROM T WHERE ID = 2"));
        Assert.Equal(0, ReadSingleInt32(dbCheck1, "SELECT V FROM T WHERE ID = 30"));
        Assert.Equal(0, ReadSingleInt32(dbCheck1, "SELECT V FROM T WHERE ID = 42"));
        Assert.Equal(1, ReadSingleInt32(dbCheck1, "SELECT V FROM T WHERE ID = 50"));
        Assert.Equal(0, ReadSingleInt32(dbCheck1, "SELECT V FROM T WHERE ID = 51"));
        Ok(Method(dbCheck1, "Close"));

        // --- Case 2: evidence/r-lock-3-4-txn/txn-stmt-blocked-no-scope (11dfd6e300.a1) ---
        string path2 = CopyFixture(RLock34TxnMainAccdbSha, "w186-stmt-blocked-no-scope.accdb");
        DBEngineObject engA2 = CreateDaoEngine(fresh: true);
        DatabaseObject dbA2 = OpenDaoPath(path2, exclusive: false, readOnly: false, engine: engA2);

        DBEngineObject engB2 = CreateDaoEngine(fresh: true);
        Ok(Method(engB2, "SetOption", 57, 1));
        Ok(Method(engB2, "SetOption", 63, 5));
        DatabaseObject dbB2 = OpenDaoPath(path2, exclusive: false, readOnly: false, engine: engB2);

        DispatchObject ra3 = Recover<DispatchObject>(Ok(Method(dbA2, "OpenRecordset", "SELECT * FROM T WHERE ID = 11", 2, 0, 2)));
        Ok(Method(ra3, "Edit"));
        Ok(Put(Item(Recover<DispatchObject>(Ok(Get(ra3, "Fields"))), "N"), "Value", 7011));

        Ok(Method(dbB2, "Execute", "UPDATE T SET V = V + 1 WHERE ID = 1", 128));
        Ok(Method(dbB2, "Execute", "UPDATE T SET V = V + 100 WHERE ID BETWEEN 10 AND 12"));
        Assert.Equal(0, Int32Value(Ok(Get(dbB2, "RecordsAffected"))));
        Assert.Equal((short)0, Int16Value(Ok(Get(Recover<DispatchObject>(Ok(Get(engB2, "Errors"))), "Count"))));
        Ok(Method(dbB2, "Execute", "UPDATE T SET V = V + 1 WHERE ID = 40", 128));

        Ok(Method(ra3, "CancelUpdate"));
        Ok(Method(ra3, "Close"));

        DispatchObject ra4 = Recover<DispatchObject>(Ok(Method(dbA2, "OpenRecordset", "SELECT * FROM T WHERE ID = 21", 2, 0, 2)));
        Ok(Method(ra4, "Edit"));
        Ok(Put(Item(Recover<DispatchObject>(Ok(Get(ra4, "Fields"))), "N"), "Value", 7021));

        Ok(Method(dbB2, "Execute", "UPDATE T SET V = V + 1 WHERE ID = 1", 128));
        Assert.Equal(3260, Fail(Method(dbB2, "Execute", "UPDATE T SET V = V + 100 WHERE ID BETWEEN 20 AND 22", 128)).Number);
        Assert.Equal(0, Int32Value(Ok(Get(dbB2, "RecordsAffected"))));
        Ok(Method(dbB2, "Execute", "UPDATE T SET V = V + 1 WHERE ID = 41", 128));

        Ok(Method(ra4, "CancelUpdate"));
        Ok(Method(ra4, "Close"));
        Ok(Method(dbB2, "Close"));
        Ok(Method(dbA2, "Close"));

        DBEngineObject engCheck2 = CreateDaoEngine(fresh: true);
        DatabaseObject dbCheck2 = OpenDaoPath(path2, exclusive: false, readOnly: true, engine: engCheck2);
        Assert.Equal(2, ReadSingleInt32(dbCheck2, "SELECT V FROM T WHERE ID = 1"));
        Assert.Equal(0, ReadSingleInt32(dbCheck2, "SELECT V FROM T WHERE ID = 11"));
        Assert.Equal(0, ReadSingleInt32(dbCheck2, "SELECT V FROM T WHERE ID = 21"));
        Assert.Equal(1, ReadSingleInt32(dbCheck2, "SELECT V FROM T WHERE ID = 40"));
        Assert.Equal(1, ReadSingleInt32(dbCheck2, "SELECT V FROM T WHERE ID = 41"));
        Ok(Method(dbCheck2, "Close"));
    }

    [Fact]
    public void FieldValidationRuleValidator_clock_defaults_and_overflow_accdb()
    {
        // evidence/r-q99-ready-gate/expr-clock-default-and-find-accdb (c68b9d07f5.a1 calls 28-313):
        string path = TempPath(".accdb");
        DBEngineObject engInit = CreateDaoEngine(fresh: true);
        DatabaseObject dbInit = CreateDaoDatabase(path, options: DbVersion120, engine: engInit);
        Ok(Method(dbInit, "Close"));

        // Create BigInt and ExtendedDateTime single-column tables on shared sessions closed between appends
        // (matching bi-dao-createfield-addnew-accdb and dt2-dao-createfield-addnew-accdb).
        DBEngineObject engBi = CreateDaoEngine(fresh: true);
        DatabaseObject dbBi = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engBi);
        DispatchObject tdBi = Recover<DispatchObject>(Ok(Method(dbBi, "CreateTableDef", "TBi")));
        DispatchObject tdBiFlds = Recover<DispatchObject>(Ok(Get(tdBi, "Fields")));
        Ok(Method(tdBiFlds, "Append", Recover<DispatchObject>(Ok(Method(tdBi, "CreateField", "ID", 4)))));
        Ok(Method(tdBiFlds, "Append", Recover<DispatchObject>(Ok(Method(tdBi, "CreateField", "BI", 16)))));
        Ok(Method(Recover<DispatchObject>(Ok(Get(dbBi, "TableDefs"))), "Append", tdBi));
        Ok(Method(dbBi, "Close"));

        DBEngineObject engDt2 = CreateDaoEngine(fresh: true);
        DatabaseObject dbDt2 = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engDt2);
        DispatchObject tdDt2 = Recover<DispatchObject>(Ok(Method(dbDt2, "CreateTableDef", "TDt2")));
        DispatchObject tdDt2Flds = Recover<DispatchObject>(Ok(Get(tdDt2, "Fields")));
        Ok(Method(tdDt2Flds, "Append", Recover<DispatchObject>(Ok(Method(tdDt2, "CreateField", "ID", 4)))));
        Ok(Method(tdDt2Flds, "Append", Recover<DispatchObject>(Ok(Method(tdDt2, "CreateField", "DT2", 26)))));
        Ok(Method(Recover<DispatchObject>(Ok(Get(dbDt2, "TableDefs"))), "Append", tdDt2));
        Ok(Method(dbDt2, "Close"));

        // Create DECIMAL(18, 4) and Byte/YesNo/Single/Memo/Binary columns via ADO.
        ConnectionObject cn = CreateAdoConnection();
        Ok(Method(cn, "Open", $"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={path};", "", "", -1));
        Ok(Method(cn, "Execute", "CREATE TABLE TClock (ID LONG CONSTRAINT PK_TC PRIMARY KEY, D DECIMAL(18, 4), B BYTE, Y YESNO, S SINGLE, M MEMO, Bin BINARY(16))", null, 128));
        Ok(Method(cn, "Close"));

        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng);

        var ctx = db.CreateExpressionContext(ExpressionUse.DefaultValue);
        TableDefinition tClockDef = db.Definition(db.Catalog.LocalTables(db.Format).First(e => e.Name == "TClock"), out _)!;
        TableDefinition tBiDef = db.Definition(db.Catalog.LocalTables(db.Format).First(e => e.Name == "TBi"), out _)!;
        TableDefinition tDt2Def = db.Definition(db.Catalog.LocalTables(db.Format).First(e => e.Name == "TDt2"), out _)!;

        ColumnDescriptor dec18_4 = tClockDef.Columns.First(c => c.Name == "D");
        ColumnDescriptor byteCol = tClockDef.Columns.First(c => c.Name == "B");
        ColumnDescriptor yesNoCol = tClockDef.Columns.First(c => c.Name == "Y");
        ColumnDescriptor singleCol = tClockDef.Columns.First(c => c.Name == "S");
        ColumnDescriptor memoCol = tClockDef.Columns.First(c => c.Name == "M");
        ColumnDescriptor binCol = tClockDef.Columns.First(c => c.Name == "Bin");
        ColumnDescriptor bigIntCol = tBiDef.Columns.First(c => c.Name == "BI");
        ColumnDescriptor dt2Col = tDt2Def.Columns.First(c => c.Name == "DT2");

        // Admitted clock defaults across Decimal(18,4), Single, Memo, BigInt.
        foreach (string expr in new[] { "=Timer()", "=Date()", "=Now()", "=Time()" })
        {
            Assert.Null(FieldValidationRuleValidator.ValidateDefaultValue("TClock", dec18_4, expr, ctx));
            Assert.Null(FieldValidationRuleValidator.ValidateDefaultValue("TClock", singleCol, expr, ctx));
            Assert.Null(FieldValidationRuleValidator.ValidateDefaultValue("TClock", memoCol, expr, ctx));
            Assert.Null(FieldValidationRuleValidator.ValidateDefaultValue("TBi", bigIntCol, expr, ctx));
        }

        // In-range Byte and YesNo clock defaults succeed.
        Assert.Null(FieldValidationRuleValidator.ValidateDefaultValue("TClock", byteCol, "=Timer() / 1000", ctx));
        Assert.Null(FieldValidationRuleValidator.ValidateDefaultValue("TClock", byteCol, "=Time()", ctx));
        Assert.Null(FieldValidationRuleValidator.ValidateDefaultValue("TClock", yesNoCol, "=Timer() / 1000", ctx));
        Assert.Null(FieldValidationRuleValidator.ValidateDefaultValue("TClock", yesNoCol, "=Time()", ctx));

        // Out-of-range Byte and YesNo clock defaults fail DAO 6 Overflow (DAO.Field, HelpFile=null, HelpContext=-1).
        foreach (ColumnDescriptor col in new[] { byteCol, yesNoCol })
        {
            foreach (string expr in new[] { "=Timer() + 40000", "=Date()", "=Now()" })
            {
                Failure? ovf = FieldValidationRuleValidator.ValidateDefaultValue("TClock", col, expr, ctx);
                Assert.NotNull(ovf);
                Assert.Equal(FailureKind.Dao, ovf!.Kind);
                Assert.Equal(6, ovf.Number);
                Assert.Equal(unchecked((int)0x800A0006), ovf.Scode);
                Assert.Equal("DAO.Field", ovf.Source);
                Assert.Equal("Overflow", ovf.Description);
                Assert.Null(ovf.HelpFile);
                Assert.Equal(-1, ovf.HelpContext);
                Assert.False(ovf.PublishesErrorInfo);
            }
        }

        // Negative boundary: unrecorded column types, non-18/4 DECIMAL precision/scale, and MDB stay refused by name.
        Failure? dt2Fail = FieldValidationRuleValidator.ValidateDefaultValue("TDt2", dt2Col, "=Timer()", ctx);
        Assert.NotNull(dt2Fail);
        Assert.Equal(FailureKind.NotModelled, dt2Fail!.Kind);
        Assert.StartsWith("NotModelled.ExtendedDateTimeClockDefault", dt2Fail.Description, StringComparison.Ordinal);

        // evidence/r-q129-expr-funcs/func-availability-contexts-accdb, func-availability-contexts-mdb (after_clk_bin_timer):
        // Binary admits Timer() and Date(); unrecorded Binary + Now() stays refused by name.
        Assert.Null(FieldValidationRuleValidator.ValidateDefaultValue("TClock", binCol, "=Timer()", ctx));
        Failure? binFail = FieldValidationRuleValidator.ValidateDefaultValue("TClock", binCol, "=Now()", ctx);
        Assert.NotNull(binFail);
        Assert.Equal(FailureKind.NotModelled, binFail!.Kind);
        Assert.StartsWith("NotModelled.Function", binFail.Description, StringComparison.Ordinal);

        ColumnDescriptor dec4_2 = dec18_4 with { NumericPrecision = 4, NumericScale = 2 };
        Failure? dec4_2Fail = FieldValidationRuleValidator.ValidateDefaultValue("TClock", dec4_2, "=Date()", ctx);
        Assert.NotNull(dec4_2Fail);
        Assert.Equal(FailureKind.NotModelled, dec4_2Fail!.Kind);
        Assert.StartsWith("NotModelled.Function", dec4_2Fail.Description, StringComparison.Ordinal);

        Failure? mdbTimerFail = FieldValidationRuleValidator.ValidateDefaultValue("TClock", singleCol, "=Timer()", ctx, isAccdb: false);
        Assert.NotNull(mdbTimerFail);
        Assert.Equal(FailureKind.NotModelled, mdbTimerFail!.Kind);
        Assert.StartsWith("NotModelled.Function", mdbTimerFail.Description, StringComparison.Ordinal);

        Failure? mdbByteFail = FieldValidationRuleValidator.ValidateDefaultValue("TClock", byteCol, "=Now()", ctx, isAccdb: false);
        Assert.NotNull(mdbByteFail);
        Assert.Equal(FailureKind.NotModelled, mdbByteFail!.Kind);
        Assert.StartsWith("NotModelled.Function", mdbByteFail.Description, StringComparison.Ordinal);

        // Live DAO Field.DefaultValue puts on existing ACCDB table (calls 28, 35, 42, 49 of c68b9d07f5.a1;
        // exercises FieldValidationRuleValidator.ValidateDefaultValue via Database.cs).
        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        DispatchObject td = Item(tds, "TClock");
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(td, "Fields")));

        Ok(Put(Item(flds, "D"), "DefaultValue", "=Timer()"));
        Ok(Put(Item(flds, "D"), "DefaultValue", "=Date()"));
        Ok(Put(Item(flds, "D"), "DefaultValue", "=Now()"));
        Ok(Put(Item(flds, "D"), "DefaultValue", "=Time()"));
        Ok(Put(Item(flds, "S"), "DefaultValue", "=Timer()"));
        Ok(Put(Item(flds, "M"), "DefaultValue", "=Timer()"));
        Ok(Put(Item(flds, "B"), "DefaultValue", "=Timer() / 1000"));
        Ok(Put(Item(flds, "Y"), "DefaultValue", "=Timer() / 1000"));

        Failure byteOvf = Fail(Put(Item(flds, "B"), "DefaultValue", "=Timer() + 40000"));
        Assert.Equal(6, byteOvf.Number);
        Assert.Equal("DAO.Field", byteOvf.Source);
        Assert.Equal("Overflow", byteOvf.Description);

        Failure yesNoOvf = Fail(Put(Item(flds, "Y"), "DefaultValue", "=Date()"));
        Assert.Equal(6, yesNoOvf.Number);
        Assert.Equal("DAO.Field", yesNoOvf.Source);
        Assert.Equal("Overflow", yesNoOvf.Description);

        Ok(Method(db, "Close"));
    }

    private void CommitUpdate(DispatchObject ws, DatabaseObject db, int newN)
    {
        Ok(Method(ws, "BeginTrans"));
        Ok(Method(db, "Execute", $"UPDATE T SET N = {newN} WHERE ID = 1", 128));
        Ok(Method(ws, "CommitTrans"));
    }

    private int ReadSingleInt32(DatabaseObject db, string sql)
    {
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", sql, DbOpenSnapshot)));
        try
        {
            Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
            DispatchObject fields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
            DispatchObject field = Item(fields, 0);
            return Int32Value(Ok(Get(field, "Value")));
        }
        finally
        {
            Ok(Method(rs, "Close"));
        }
    }
}
