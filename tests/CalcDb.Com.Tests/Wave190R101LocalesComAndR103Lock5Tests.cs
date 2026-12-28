using System.Security.Cryptography;
using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Storage.Windows;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 190 Track 2 COM regression tests replaying sealed ACE 16 records:
/// <list type="bullet">
/// <item><c>evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb</c> (<c>6c8cade405.a1</c>):
/// <c>CreateDatabase</c>, <c>Database.CollatingOrder</c>, SQL <c>ORDER BY</c>, table-type <c>Index</c>+<c>Seek</c>,
/// <c>CompactDatabase</c> (Finnish, Slovenian, Hebrew, and <c>0xFFFF</c> -&gt; DAO <c>3228</c>), and the malformed
/// locale matrix (<c>;BOGUS=1</c> -&gt; <c>3424</c>, <c>0x0000</c> -&gt; <c>3228</c>, <c>LANGID=BAD</c> -&gt; <c>3001</c>,
/// <c>CP=BAD</c>/<c>COUNTRY=BAD</c> -&gt; <c>1033</c>, <c>0xFFFF</c> ACCDB/MDB -&gt; <c>65279</c>).</item>
/// <item><c>evidence/r-q100-ready-gate/sql-mixed-order-subquery-and-distinct-memo-accdb</c> (<c>d1cd977115.a1</c>
/// calls <c>89..105</c>): <c>SelectRecordset.Collect</c> on <c>Field.Type = 9</c> (<c>dbBinary</c>) non-text mixed
/// <c>Switch</c> arms returning raw VARIANT payload bytes.</item>
/// <item><c>evidence/r-q103-ready-gate/lock-xproc-3proc-slots-and-ado-dao-interop-accdb-mdb</c> (<c>312b016bb8.a1</c>):
/// Multi-User Locking Wave 5 across ACCDB and Jet 4 MDB (3-session <c>.laccdb</c>/<c>.ldb</c> 64B-&gt;128B-&gt;192B
/// slot reuse, ADO <c>Mode=0</c> &amp; <c>Mode=1</c> &lt;-&gt; DAO interop including sibling-row row-level locking,
/// DAO <c>dbPessimistic</c> &lt;-&gt; ADO interop, <c>CancelUpdate()</c> immediate lock release, and
/// <c>dbOptimistic</c> inside <c>BeginTrans</c> <c>3260</c>/<c>3197</c>/commit/rollback conflict cycle).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave190R101LocalesComAndR103Lock5Tests : ComManagedTestBase
{
    private const int HResultDao3001 = unchecked((int)0x800A0BB9);
    private const int HResultDao3020 = unchecked((int)0x800A0BCC);
    private const int HResultDao3197 = unchecked((int)0x800A0C7D);
    private const int HResultDao3218 = unchecked((int)0x800A0C92);
    private const int HResultDao3228 = unchecked((int)0x800A0C9C);
    private const int HResultDao3260 = unchecked((int)0x800A0CBC);
    private const int HResultDao3424 = unchecked((int)0x800A0D60);
    private const int HResultFail = unchecked((int)0x80004005);

    [Theory]
    [InlineData(";LANGID=0x040B;CP=1252;COUNTRY=0", 1035, "ä", "z")]
    [InlineData(";LANGID=0x0424;CP=1250;COUNTRY=0", 1060, "č", "ž")]
    [InlineData(";LANGID=0x040D;CP=1255;COUNTRY=0", 1037, "ב", "ת")]
    [InlineData(";LANGID=0x0401;CP=1256;COUNTRY=0", 1025, "ب", "ي")]
    [InlineData(";LANGID=0x041E;CP=874;COUNTRY=0", 1054, "ข", "ฮ")]
    [InlineData(";LANGID=0x0804;CP=936;COUNTRY=0", 2052, "国", "中")]
    [InlineData(";LANGID=0x0412;CP=949;COUNTRY=0", 1042, "가", "하")]
    public void Remaining_seven_locales_create_collating_order_index_and_seek_accdb_and_mdb(
        string locale,
        int expectedCollatingOrder,
        string midSample,
        string highSample)
    {
        // evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb (6c8cade405.a1 calls 84-394).
        DBEngineObject eng = CreateDaoEngine(fresh: true);

        // ACCDB (dbVersion120 = 128)
        string accdbPath = TempPath(".accdb");
        DatabaseObject dbA = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", accdbPath, locale, DbVersion120)));
        Assert.Equal(expectedCollatingOrder, Int32Value(Ok(Get(dbA, "CollatingOrder"))));
        Ok(Method(dbA, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, W TEXT(30))", 128));
        Ok(Method(dbA, "Execute", "CREATE INDEX IX_W ON T (W)", 128));
        Ok(Method(dbA, "Execute", "INSERT INTO T VALUES (1, 'a')", 128));
        Ok(Method(dbA, "Execute", $"INSERT INTO T VALUES (2, '{midSample}')", 128));
        Ok(Method(dbA, "Execute", $"INSERT INTO T VALUES (3, '{highSample}')", 128));

        DispatchObject rsA = Recover<DispatchObject>(Ok(Method(dbA, "OpenRecordset", "SELECT ID, W FROM T ORDER BY W, ID", DbOpenSnapshot)));
        CallResult rowsA = Ok(Method(rsA, "GetRows", 10));
        try
        {
            nint psa = rowsA.Value!.Pointer->Pointer;
            int[] ids = [GetRowsInt32(psa, 0, 0), GetRowsInt32(psa, 0, 1), GetRowsInt32(psa, 0, 2)];
            Assert.Equal(3, ids.Distinct().Count());
            if (expectedCollatingOrder == 1035)
            {
                // Finnish 0x040B: 'a' < 'z' < 'ä' (6c8cade405.a1 call 99).
                Assert.Equal([1, 3, 2], ids);
            }
            else if (expectedCollatingOrder == 1042)
            {
                // Korean 0x0412: Hangul sorts before Latin ('가' < '하' < 'a').
                Assert.Equal([2, 3, 1], ids);
            }
            else
            {
                Assert.Equal([1, 2, 3], ids);
            }
        }
        finally
        {
            rowsA.Value?.Dispose();
        }
        Ok(Method(rsA, "Close"));

        DispatchObject tblA = Recover<DispatchObject>(Ok(Method(dbA, "OpenRecordset", "T", DbOpenTable)));
        Ok(Put(tblA, "Index", "IX_W"));
        Ok(Method(tblA, "Seek", "=", midSample));
        Assert.False(BoolValue(Ok(Get(tblA, "NoMatch"))));
        Assert.Equal(2, Int32Value(Ok(Get(tblA, "Collect", 0))));
        Ok(Method(tblA, "Close"));
        Ok(Method(dbA, "Close"));

        // Jet 4 MDB (dbVersion40 = 64)
        string mdbPath = TempPath(".mdb");
        DatabaseObject dbM = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", mdbPath, locale, DbVersion40)));
        Assert.Equal(expectedCollatingOrder, Int32Value(Ok(Get(dbM, "CollatingOrder"))));
        Ok(Method(dbM, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, W TEXT(30))", 128));
        Ok(Method(dbM, "Execute", "CREATE INDEX IX_W ON T (W)", 128));
        Ok(Method(dbM, "Execute", "INSERT INTO T VALUES (1, 'a')", 128));
        Ok(Method(dbM, "Execute", $"INSERT INTO T VALUES (2, '{midSample}')", 128));
        Ok(Method(dbM, "Execute", $"INSERT INTO T VALUES (3, '{highSample}')", 128));

        DispatchObject rsM = Recover<DispatchObject>(Ok(Method(dbM, "OpenRecordset", "SELECT ID, W FROM T ORDER BY W, ID", DbOpenSnapshot)));
        CallResult rowsM = Ok(Method(rsM, "GetRows", 10));
        try
        {
            nint psa = rowsM.Value!.Pointer->Pointer;
            int[] ids = [GetRowsInt32(psa, 0, 0), GetRowsInt32(psa, 0, 1), GetRowsInt32(psa, 0, 2)];
            Assert.Equal(3, ids.Distinct().Count());
            if (expectedCollatingOrder == 1035)
            {
                Assert.Equal([1, 3, 2], ids);
            }
            else if (expectedCollatingOrder == 1042)
            {
                Assert.Equal([2, 3, 1], ids);
            }
            else
            {
                Assert.Equal([1, 2, 3], ids);
            }
        }
        finally
        {
            rowsM.Value?.Dispose();
        }
        Ok(Method(rsM, "Close"));
        Ok(Method(dbM, "Close"));
    }

    [Fact]
    public void Locale_malformed_matrix_and_compact_database_targets_match_r_q101()
    {
        // evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb (6c8cade405.a1 calls 4-30, 395-447).
        DBEngineObject eng = CreateDaoEngine(fresh: true);

        // 0xFFFF succeeds on ACCDB (128) and Jet 4 MDB (64) with CollatingOrder = 65279 (bit 8 cleared).
        string ffffAccdb = TempPath(".accdb");
        DatabaseObject dbFfffA = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", ffffAccdb, ";LANGID=0xFFFF;CP=1252;COUNTRY=0", DbVersion120)));
        Assert.Equal(65279, Int32Value(Ok(Get(dbFfffA, "CollatingOrder"))));
        Ok(Method(dbFfffA, "Close"));

        string ffffMdb = TempPath(".mdb");
        DatabaseObject dbFfffM = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", ffffMdb, ";LANGID=0xFFFF;CP=1252;COUNTRY=0", DbVersion40)));
        Assert.Equal(65279, Int32Value(Ok(Get(dbFfffM, "CollatingOrder"))));
        Ok(Method(dbFfffM, "Close"));

        // CP=BAD and COUNTRY=BAD succeed on ACCDB (128) with CollatingOrder = 1033.
        string badCpPath = TempPath(".accdb");
        DatabaseObject dbBadCp = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", badCpPath, ";LANGID=0x0409;CP=BAD;COUNTRY=0", DbVersion120)));
        Assert.Equal(1033, Int32Value(Ok(Get(dbBadCp, "CollatingOrder"))));
        Ok(Method(dbBadCp, "Close"));

        string badCountryPath = TempPath(".accdb");
        DatabaseObject dbBadCountry = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", badCountryPath, ";LANGID=0x0409;CP=1252;COUNTRY=BAD", DbVersion120)));
        Assert.Equal(1033, Int32Value(Ok(Get(dbBadCountry, "CollatingOrder"))));
        Ok(Method(dbBadCountry, "Close"));

        // ;BOGUS=1 -> DAO 3424; LANGID=0x0000 -> DAO 3228; LANGID=BAD -> DAO 3001.
        Failure fBogus = Fail(Method(eng, "CreateDatabase", TempPath(".accdb"), ";BOGUS=1", DbVersion120));
        AssertDaoError(fBogus, 3424, HResultDao3424, "DAO.Workspace", "Cannot create database because the locale is invalid.", 5003424);

        Failure fZero = Fail(Method(eng, "CreateDatabase", TempPath(".accdb"), ";LANGID=0x0000;CP=1252;COUNTRY=0", DbVersion120));
        AssertDaoError(fZero, 3228, HResultDao3228, "DAO.Workspace", "Selected collating sequence not supported by the operating system.", 5003228);

        Failure fBadLang = Fail(Method(eng, "CreateDatabase", TempPath(".accdb"), ";LANGID=BAD;CP=1252;COUNTRY=0", DbVersion120));
        AssertDaoError(fBadLang, 3001, HResultDao3001, "DAO.Workspace", "Invalid argument.", 5003001);

        // CompactDatabase: General -> Finnish (ACCDB), Slovenian (ACCDB & MDB), Hebrew (ACCDB), and 0xFFFF -> DAO 3228.
        string genAccdb = TempPath(".accdb");
        DatabaseObject dbGenA = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", genAccdb, ";LANGID=0x0409;CP=1252;COUNTRY=0", DbVersion120)));
        Ok(Method(dbGenA, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, W TEXT(30))", 128));
        Ok(Method(dbGenA, "Execute", "CREATE INDEX IX_W ON T (W)", 128));
        Ok(Method(dbGenA, "Execute", "INSERT INTO T VALUES (1, 'a')", 128));
        Ok(Method(dbGenA, "Execute", "INSERT INTO T VALUES (2, 'z')", 128));
        Ok(Method(dbGenA, "Execute", "INSERT INTO T VALUES (3, 'ä')", 128));
        Ok(Method(dbGenA, "Close"));

        string cmpFi = TempPath(".accdb");
        Ok(Method(eng, "CompactDatabase", genAccdb, cmpFi, ";LANGID=0x040B;CP=1252;COUNTRY=0", DbVersion120));
        DatabaseObject dcFi = OpenDaoPath(cmpFi, exclusive: false, readOnly: true, engine: eng);
        Assert.Equal(1035, Int32Value(Ok(Get(dcFi, "CollatingOrder"))));
        Ok(Method(dcFi, "Close"));

        string cmpSl = TempPath(".accdb");
        Ok(Method(eng, "CompactDatabase", genAccdb, cmpSl, ";LANGID=0x0424;CP=1250;COUNTRY=0", DbVersion120));
        DatabaseObject dcSl = OpenDaoPath(cmpSl, exclusive: false, readOnly: true, engine: eng);
        Assert.Equal(1060, Int32Value(Ok(Get(dcSl, "CollatingOrder"))));
        Ok(Method(dcSl, "Close"));

        string cmpHe = TempPath(".accdb");
        Ok(Method(eng, "CompactDatabase", genAccdb, cmpHe, ";LANGID=0x040D;CP=1255;COUNTRY=0", DbVersion120));
        DatabaseObject dcHe = OpenDaoPath(cmpHe, exclusive: false, readOnly: true, engine: eng);
        Assert.Equal(1037, Int32Value(Ok(Get(dcHe, "CollatingOrder"))));
        Ok(Method(dcHe, "Close"));

        string genMdb = TempPath(".mdb");
        DatabaseObject dbGenM = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", genMdb, ";LANGID=0x0409;CP=1252;COUNTRY=0", DbVersion40)));
        Ok(Method(dbGenM, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, W TEXT(30))", 128));
        Ok(Method(dbGenM, "Execute", "INSERT INTO T VALUES (1, 'c')", 128));
        Ok(Method(dbGenM, "Execute", "INSERT INTO T VALUES (2, 'č')", 128));
        Ok(Method(dbGenM, "Close"));

        string cmpSlMdb = TempPath(".mdb");
        Ok(Method(eng, "CompactDatabase", genMdb, cmpSlMdb, ";LANGID=0x0424;CP=1250;COUNTRY=0", DbVersion40));
        DatabaseObject dcSlM = OpenDaoPath(cmpSlMdb, exclusive: false, readOnly: true, engine: eng);
        Assert.Equal(1060, Int32Value(Ok(Get(dcSlM, "CollatingOrder"))));
        Ok(Method(dcSlM, "Close"));

        Failure fCmpFfff = Fail(Method(eng, "CompactDatabase", genAccdb, TempPath(".accdb"), ";LANGID=0xFFFF;CP=1252;COUNTRY=0", DbVersion120));
        AssertDaoError(fCmpFfff, 3228, HResultDao3228, "DAO.DbEngine", "Selected collating sequence not supported by the operating system.", 5003228);

        // Negative boundaries stay cleanly refused by name (Gate 4 Findings #1 & #2).
        AssertNotModelled(Method(eng, "CreateDatabase", TempPath(".accdb"), ";LANGID=0x0424", DbVersion120), "NotModelled.CreateLocale");
        AssertNotModelled(Method(eng, "CreateDatabase", TempPath(".accdb"), ";LANGID=0x0424;CP=1250;COUNTRY=0", 256), "NotModelled.CreateLocale");
        AssertNotModelled(Method(eng, "CreateDatabase", TempPath(".accdb"), ";LANGID=0x0424;CP=1250;COUNTRY=1", DbVersion120), "NotModelled.CreateLocale");
        AssertNotModelled(Method(eng, "CreateDatabase", TempPath(".accdb"), ";LANGID=0x0409;CP=BAD", DbVersion120), "NotModelled.CreateLocale");
        AssertNotModelled(Method(eng, "CreateDatabase", TempPath(".accdb"), ";LANGID=0x0409;COUNTRY=BAD", DbVersion120), "NotModelled.CreateLocale");
        AssertNotModelled(Method(eng, "CreateDatabase", TempPath(".accdb"), ";LANGID=0x0409;CP=BAD;COUNTRY=BAD", DbVersion120), "NotModelled.CreateLocale");
        AssertNotModelled(Method(eng, "CreateDatabase", TempPath(".accdb"), ";LANGID=0x0409;CP=BAD;COUNTRY=1", DbVersion120), "NotModelled.CreateLocale");
        AssertNotModelled(Method(eng, "CreateDatabase", TempPath(".accdb"), ";LANGID=0xFFFF;CP=1252;COUNTRY=0", 256), "NotModelled.CreateLocale");
        AssertNotModelled(Method(eng, "CreateDatabase", TempPath(".mdb"), ";LANGID=0x0409;CP=BAD;COUNTRY=0", DbVersion40), "NotModelled.CreateLocale");
        AssertNotModelled(Method(eng, "CreateDatabase", TempPath(".mdb"), ";LANGID=0xFFFF;CP=0;COUNTRY=0", DbVersion40), "NotModelled.CreateLocale");
        AssertNotModelled(Method(eng, "CreateDatabase", TempPath(".mdb"), ";LANGID=0x040B;CP=1252;COUNTRY=1", DbVersion40), "NotModelled.CreateLocale");
        AssertNotModelled(Method(eng, "CompactDatabase", genMdb, TempPath(".mdb"), ";LANGID=0x040B;CP=1252;COUNTRY=0", DbVersion40), "NotModelled.SortOrder");
        AssertNotModelled(Method(eng, "CompactDatabase", genAccdb, TempPath(".accdb"), ";LANGID=0x0401;CP=1256;COUNTRY=0", DbVersion120), "NotModelled.CompactLocale");
        AssertNotModelled(Method(eng, "CompactDatabase", genAccdb, TempPath(".accdb"), ";LANGID=0xFFFF", DbVersion120), "NotModelled.CompactLocale");
        AssertNotModelled(Method(eng, "CompactDatabase", genMdb, TempPath(".mdb"), ";LANGID=0xFFFF;CP=1252;COUNTRY=0", DbVersion40), "NotModelled.CompactLocale");
    }

    [Fact]
    public void SelectRecordset_collect_returns_binary_payload_for_accdb_switch_non_text_mixed_arms()
    {
        // evidence/r-q100-ready-gate/sql-mixed-order-subquery-and-distinct-memo-accdb (d1cd977115.a1 calls 89..105).
        string accdbPath = TempPath(".accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = CreateDaoDatabase(accdbPath, options: DbVersion120, engine: eng);
        Ok(Method(db, "Execute", "CREATE TABLE MO (ID LONG CONSTRAINT PK_MO PRIMARY KEY)", 128));
        for (int i = 1; i <= 5; i++)
        {
            Ok(Method(db, "Execute", $"INSERT INTO MO VALUES ({i})", 128));
        }

        // Query 1: Switch with mixed non-text arms (Long, Date, Double, Null, Boolean) -> Field.Type = 9 (dbBinary).
        DispatchObject mo4 = Recover<DispatchObject>(Ok(Method(
            db,
            "OpenRecordset",
            "SELECT ID, Switch(ID=1, 10, ID=2, #2024-03-05#, ID=3, 2.5, ID=4, Null, ID=5, True) AS V FROM MO ORDER BY 2, ID",
            DbOpenSnapshot)));
        DispatchObject mo4f = Recover<DispatchObject>(Ok(Get(mo4, "Fields")));
        DispatchObject mo4v = Item(mo4f, 1);
        Assert.Equal(9, Int16Value(Ok(Get(mo4v, "Type"))));

        // Row 0: ID=4, Null
        Assert.False(BoolValue(Ok(Get(mo4, "EOF"))));
        Assert.Equal(4, Int32Value(Ok(Get(mo4, "Collect", 0))));
        AssertNull(Ok(Get(mo4, "Collect", 1)));
        Ok(Method(mo4, "MoveNext"));

        // Row 1: ID=5, True -> [0xFF, 0xFF]
        Assert.Equal(5, Int32Value(Ok(Get(mo4, "Collect", 0))));
        Assert.Equal(new byte[] { 0xFF, 0xFF }, ByteArrayValue(Ok(Get(mo4, "Collect", 1))));
        Ok(Method(mo4, "MoveNext"));

        // Row 2: ID=1, 10 -> [0x0A, 0x00, 0x00, 0x00]
        Assert.Equal(1, Int32Value(Ok(Get(mo4, "Collect", 0))));
        Assert.Equal(new byte[] { 0x0A, 0x00, 0x00, 0x00 }, ByteArrayValue(Ok(Get(mo4, "Collect", 1))));
        Ok(Method(mo4, "MoveNext"));

        // Row 3: ID=3, 2.5 -> UTF-16LE "2.5" [0x32, 0x00, 0x2E, 0x00, 0x35, 0x00]
        Assert.Equal(3, Int32Value(Ok(Get(mo4, "Collect", 0))));
        Assert.Equal(new byte[] { 0x32, 0x00, 0x2E, 0x00, 0x35, 0x00 }, ByteArrayValue(Ok(Get(mo4, "Collect", 1))));
        Ok(Method(mo4, "MoveNext"));

        // Row 4: ID=2, #2024-03-05# -> [0x00, 0x00, 0x00, 0x00, 0x80, 0x25, 0xE6, 0x40]
        Assert.Equal(2, Int32Value(Ok(Get(mo4, "Collect", 0))));
        Assert.Equal(new byte[] { 0x00, 0x00, 0x00, 0x00, 0x80, 0x25, 0xE6, 0x40 }, ByteArrayValue(Ok(Get(mo4, "Collect", 1))));
        Ok(Method(mo4, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(mo4, "EOF"))));
        Ok(Method(mo4, "Close"));

        // Query 2: Switch with all-Int32 arms + Null -> Field.Type = 9, Collect(1) returns 4-byte LE payloads.
        DispatchObject mo4b = Recover<DispatchObject>(Ok(Method(
            db,
            "OpenRecordset",
            "SELECT ID, Switch(ID=1, 100, ID=2, 2, ID=3, 10, ID=4, Null, ID=5, -5) AS V FROM MO ORDER BY 2, ID",
            DbOpenSnapshot)));
        Assert.Equal(4, Int32Value(Ok(Get(mo4b, "Collect", 0))));
        AssertNull(Ok(Get(mo4b, "Collect", 1)));
        Ok(Method(mo4b, "MoveNext"));
        Assert.Equal(3, Int32Value(Ok(Get(mo4b, "Collect", 0))));
        Assert.Equal(new byte[] { 0x0A, 0x00, 0x00, 0x00 }, ByteArrayValue(Ok(Get(mo4b, "Collect", 1))));
        Ok(Method(mo4b, "MoveNext"));
        Assert.Equal(1, Int32Value(Ok(Get(mo4b, "Collect", 0))));
        Assert.Equal(new byte[] { 0x64, 0x00, 0x00, 0x00 }, ByteArrayValue(Ok(Get(mo4b, "Collect", 1))));
        Ok(Method(mo4b, "MoveNext"));
        Assert.Equal(2, Int32Value(Ok(Get(mo4b, "Collect", 0))));
        Assert.Equal(new byte[] { 0x02, 0x00, 0x00, 0x00 }, ByteArrayValue(Ok(Get(mo4b, "Collect", 1))));
        Ok(Method(mo4b, "MoveNext"));
        Assert.Equal(5, Int32Value(Ok(Get(mo4b, "Collect", 0))));
        Assert.Equal(new byte[] { 0xFB, 0xFF, 0xFF, 0xFF }, ByteArrayValue(Ok(Get(mo4b, "Collect", 1))));
        Ok(Method(mo4b, "Close"));
        Ok(Method(db, "Close"));

        // Negative boundary: MDB Snapshot Collect on non-base Switch binary expression stays refused by name.
        string mdbPath = TempPath(".mdb");
        DatabaseObject dbM = CreateDaoDatabase(mdbPath, options: DbVersion40, engine: eng);
        Ok(Method(dbM, "Execute", "CREATE TABLE MO (ID LONG CONSTRAINT PK_MO PRIMARY KEY)", 128));
        Ok(Method(dbM, "Execute", "INSERT INTO MO VALUES (1)", 128));
        Ok(Method(dbM, "Execute", "INSERT INTO MO VALUES (2)", 128));
        DispatchObject mo4m = Recover<DispatchObject>(Ok(Method(
            dbM,
            "OpenRecordset",
            "SELECT ID, Switch(ID=1, 10, ID=2, #2024-03-05#, ID=3, 2.5, ID=4, Null, ID=5, True) AS V FROM MO ORDER BY 2, ID",
            DbOpenSnapshot)));
        AssertNotModelled(Get(mo4m, "Collect", 1), "NotModelled.CollectByteArray");
        Ok(Method(mo4m, "Close"));
        Ok(Method(dbM, "Close"));
    }

    [Theory]
    [InlineData(DbVersion120, ".accdb", ".laccdb")]
    [InlineData(DbVersion40, ".mdb", ".ldb")]
    public void Lock_wave5_three_session_slot_reuse_ado_dao_interop_cancelupdate_and_optimistic_txn(
        int createVersion,
        string ext,
        string lockExt)
    {
        // evidence/r-q103-ready-gate/lock-xproc-3proc-slots-and-ado-dao-interop-accdb-mdb (312b016bb8.a1).
        string path = TempPath(ext);
        string lockPath = Path.ChangeExtension(path, lockExt);
        string machine = Environment.MachineName;

        // Setup table TL with 4 rows on one 4 KB data page.
        DBEngineObject engSetup = CreateDaoEngine(fresh: true);
        DatabaseObject dbSetup = CreateDaoDatabase(path, options: createVersion, engine: engSetup);
        Ok(Method(dbSetup, "Execute", "CREATE TABLE TL (ID LONG CONSTRAINT PK_TL PRIMARY KEY, V LONG, Pad TEXT(20))", 128));
        Ok(Method(dbSetup, "Execute", "INSERT INTO TL VALUES (1, 10, 'r1')", 128));
        Ok(Method(dbSetup, "Execute", "INSERT INTO TL VALUES (2, 20, 'r2')", 128));
        Ok(Method(dbSetup, "Execute", "INSERT INTO TL VALUES (3, 30, 'r3')", 128));
        Ok(Method(dbSetup, "Execute", "INSERT INTO TL VALUES (4, 40, 'r4')", 128));
        Ok(Method(dbSetup, "Close"));

        // --- Scenario 1: 3-session .laccdb/.ldb 64B -> 128B -> 192B slot reuse lifecycle ---
        DBEngineObject engA = CreateDaoEngine(fresh: true);
        DBEngineObject engB = CreateDaoEngine(fresh: true);
        DBEngineObject engC = CreateDaoEngine(fresh: true);
        Ok(Method(engA, "SetOption", 57, 1));
        Ok(Method(engA, "SetOption", 63, 5));
        Ok(Method(engB, "SetOption", 57, 1));
        Ok(Method(engB, "SetOption", 63, 5));

        DatabaseObject as1 = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engA);
        Assert.Equal(64, ReadSharedLockBytes(lockPath).Length);

        DatabaseObject bs1 = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engB);
        Assert.Equal(128, ReadSharedLockBytes(lockPath).Length);

        DatabaseObject cs1 = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engC);
        byte[] slot3Bytes = ReadSharedLockBytes(lockPath);
        Assert.Equal(192, slot3Bytes.Length);
        byte[] slot3Hash = SHA256.HashData(slot3Bytes);

        // b closes -> 192B unchanged; b reopens -> reuses slot 2 (stays 192B, identical bytes!).
        Ok(Method(bs1, "Close"));
        Assert.Equal(slot3Hash, SHA256.HashData(ReadSharedLockBytes(lockPath)));

        DatabaseObject bs2 = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engB);
        Assert.Equal(slot3Hash, SHA256.HashData(ReadSharedLockBytes(lockPath)));

        // a closes, c closes -> stays 192B; b closes (last) -> lock file deleted.
        Ok(Method(as1, "Close"));
        Assert.Equal(slot3Hash, SHA256.HashData(ReadSharedLockBytes(lockPath)));
        Ok(Method(cs1, "Close"));
        Assert.Equal(slot3Hash, SHA256.HashData(ReadSharedLockBytes(lockPath)));
        Ok(Method(bs2, "Close"));
        Assert.False(File.Exists(lockPath));

        // --- Scenario 2a: ADO Mode=0 (page) adLockPessimistic <-> DAO ---
        ConnectionObject acn0 = OpenAceWithLockingMode(path, lockingMode: 0);
        CalcDb.Com.Ado.RecordsetObject ars0 = CreateAdoRecordset();
        Ok(Method(ars0, "Open", "SELECT ID, V FROM TL ORDER BY ID", acn0, 1, 2, 1));
        DispatchObject ars0V = Item(Recover<DispatchObject>(Ok(Get(ars0, "Fields"))), "V");
        Ok(Put(ars0V, "Value", 101));

        DatabaseObject bdb2a = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engB);
        DispatchObject bp2a = Recover<DispatchObject>(Ok(Method(bdb2a, "OpenRecordset", "SELECT ID, V FROM TL ORDER BY ID", DbOpenDynaset, 0, 2)));
        AssertDaoError(Fail(Method(bp2a, "Edit")), 3260, HResultDao3260, "DAO.Recordset", $"Could not update; currently locked by user 'Admin' on machine '{machine}'.", 5003260);
        AssertDaoError(Fail(Method(bp2a, "CancelUpdate")), 3020, HResultDao3020, "DAO.Recordset", "Update or CancelUpdate without AddNew or Edit.", 5003020);
        Ok(Method(bp2a, "MoveNext"));
        AssertDaoError(Fail(Method(bp2a, "Edit")), 3260, HResultDao3260, "DAO.Recordset", $"Could not update; currently locked by user 'Admin' on machine '{machine}'.", 5003260);
        AssertDaoError(Fail(Method(bp2a, "CancelUpdate")), 3020, HResultDao3020, "DAO.Recordset", "Update or CancelUpdate without AddNew or Edit.", 5003020);
        Ok(Method(bp2a, "Close"));

        DispatchObject bo2a = Recover<DispatchObject>(Ok(Method(bdb2a, "OpenRecordset", "SELECT ID, V FROM TL ORDER BY ID", DbOpenDynaset, 0, 3)));
        DispatchObject bo2aV = Item(Recover<DispatchObject>(Ok(Get(bo2a, "Fields"))), "V");
        Ok(Method(bo2a, "Edit"));
        Ok(Put(bo2aV, "Value", 102));
        AssertDaoError(Fail(Method(bo2a, "Update")), 3260, HResultDao3260, "DAO.Recordset", $"Could not update; currently locked by user 'Admin' on machine '{machine}'.", 5003260);
        Ok(Method(bo2a, "CancelUpdate"));
        Ok(Method(bo2a, "MoveNext"));
        Ok(Method(bo2a, "Edit"));
        Ok(Put(bo2aV, "Value", 202));
        AssertDaoError(Fail(Method(bo2a, "Update")), 3260, HResultDao3260, "DAO.Recordset", $"Could not update; currently locked by user 'Admin' on machine '{machine}'.", 5003260);
        Ok(Method(bo2a, "CancelUpdate"));
        Ok(Method(bo2a, "Close"));

        AssertDaoError(Fail(Method(bdb2a, "Execute", "UPDATE TL SET V = 103 WHERE ID = 2", 128)), 3260, HResultDao3260, "DAO.Database", $"Could not update; currently locked by user 'Admin' on machine '{machine}'.", 5003260);
        AssertDaoError(Fail(Method(bdb2a, "Execute", "UPDATE TL SET V = 104 WHERE ID = 1", 128)), 3260, HResultDao3260, "DAO.Database", $"Could not update; currently locked by user 'Admin' on machine '{machine}'.", 5003260);
        Ok(Method(bdb2a, "Close"));

        Ok(Method(ars0, "CancelUpdate"));
        Ok(Method(ars0, "Close"));
        Ok(Method(acn0, "Close"));

        // --- Scenario 2b: ADO Mode=1 (row) adLockPessimistic <-> DAO ---
        ConnectionObject acn1 = OpenAceWithLockingMode(path, lockingMode: 1);
        CalcDb.Com.Ado.RecordsetObject ars1 = CreateAdoRecordset();
        Ok(Method(ars1, "Open", "SELECT ID, V FROM TL ORDER BY ID", acn1, 1, 2, 1));
        DispatchObject ars1V = Item(Recover<DispatchObject>(Ok(Get(ars1, "Fields"))), "V");
        Ok(Put(ars1V, "Value", 111));

        DatabaseObject bdb2b = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engB);
        // DAO dbPessimistic: same row fails 3218; sibling row 2 on same 4 KB page SUCCEEDS!
        DispatchObject bp2b = Recover<DispatchObject>(Ok(Method(bdb2b, "OpenRecordset", "SELECT ID, V FROM TL ORDER BY ID", DbOpenDynaset, 0, 2)));
        DispatchObject bp2bV = Item(Recover<DispatchObject>(Ok(Get(bp2b, "Fields"))), "V");
        AssertDaoError(Fail(Method(bp2b, "Edit")), 3218, HResultDao3218, "DAO.Recordset", "Could not update; currently locked.", 5003218);
        AssertDaoError(Fail(Method(bp2b, "CancelUpdate")), 3020, HResultDao3020, "DAO.Recordset", "Update or CancelUpdate without AddNew or Edit.", 5003020);
        Ok(Method(bp2b, "MoveNext")); // ID=2
        Ok(Method(bp2b, "Edit"));
        Ok(Put(bp2bV, "Value", 21));
        Ok(Method(bp2b, "Update"));
        AssertDaoError(Fail(Method(bp2b, "CancelUpdate")), 3020, HResultDao3020, "DAO.Recordset", "Update or CancelUpdate without AddNew or Edit.", 5003020);
        Ok(Method(bp2b, "Close"));

        // DAO dbOptimistic: same row fails 3218; sibling row 3 on same 4 KB page SUCCEEDS!
        DispatchObject bo2b = Recover<DispatchObject>(Ok(Method(bdb2b, "OpenRecordset", "SELECT ID, V FROM TL ORDER BY ID", DbOpenDynaset, 0, 3)));
        DispatchObject bo2bV = Item(Recover<DispatchObject>(Ok(Get(bo2b, "Fields"))), "V");
        Ok(Method(bo2b, "Edit"));
        Ok(Put(bo2bV, "Value", 112));
        AssertDaoError(Fail(Method(bo2b, "Update")), 3218, HResultDao3218, "DAO.Recordset", "Could not update; currently locked.", 5003218);
        Ok(Method(bo2b, "CancelUpdate"));
        Ok(Method(bo2b, "MoveNext")); // ID=2
        Ok(Method(bo2b, "MoveNext")); // ID=3
        Ok(Method(bo2b, "Edit"));
        Ok(Put(bo2bV, "Value", 31));
        Ok(Method(bo2b, "Update"));
        AssertDaoError(Fail(Method(bo2b, "CancelUpdate")), 3020, HResultDao3020, "DAO.Recordset", "Update or CancelUpdate without AddNew or Edit.", 5003020);
        Ok(Method(bo2b, "Close"));

        // DAO Execute UPDATE fails 3218 on BOTH row 4 and row 1.
        AssertDaoError(Fail(Method(bdb2b, "Execute", "UPDATE TL SET V = 41 WHERE ID = 4", 128)), 3218, HResultDao3218, "DAO.Database", "Could not update; currently locked.", 5003218);
        AssertDaoError(Fail(Method(bdb2b, "Execute", "UPDATE TL SET V = 113 WHERE ID = 1", 128)), 3218, HResultDao3218, "DAO.Database", "Could not update; currently locked.", 5003218);
        Ok(Method(bdb2b, "Close"));

        Ok(Method(ars1, "CancelUpdate"));
        Ok(Method(ars1, "Close"));
        Ok(Method(acn1, "Close"));

        // --- Scenario 2c & 3: DAO dbPessimistic <-> ADO & CancelUpdate immediate release ---
        DispatchObject wsA = Item(Recover<DispatchObject>(Ok(Get(engA, "Workspaces"))), 0);
        DatabaseObject adb = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engA);
        DispatchObject ap = Recover<DispatchObject>(Ok(Method(adb, "OpenRecordset", "SELECT ID, V FROM TL ORDER BY ID", DbOpenDynaset, 0, 2)));
        DispatchObject apV = Item(Recover<DispatchObject>(Ok(Get(ap, "Fields"))), "V");
        Ok(Method(ap, "Edit"));
        Ok(Put(apV, "Value", 121));

        ConnectionObject bcn2c = OpenAceDefault(path);
        CalcDb.Com.Ado.RecordsetObject brs2c = CreateAdoRecordset();
        Ok(Method(brs2c, "Open", "SELECT ID, V FROM TL ORDER BY ID", bcn2c, 1, 2, 1));
        DispatchObject brs2cV = Item(Recover<DispatchObject>(Ok(Get(brs2c, "Fields"))), "V");
        AssertAdoLockError(Fail(Put(brs2cV, "Value", 122)), $"Could not update; currently locked by user 'admin' on machine '{machine}'.", AdoObject.IidRowset);
        Ok(Method(brs2c, "CancelUpdate"));
        Ok(Method(brs2c, "MoveNext"));
        AssertAdoLockError(Fail(Put(brs2cV, "Value", 22)), $"Could not update; currently locked by user 'admin' on machine '{machine}'.", AdoObject.IidRowset);
        Ok(Method(brs2c, "Update"));
        Ok(Method(brs2c, "CancelUpdate"));
        Ok(Method(brs2c, "Close"));

        AssertAdoLockError(Fail(Method(bcn2c, "Execute", "UPDATE TL SET V = 42 WHERE ID = 4")), $"Could not update; currently locked by user 'admin' on machine '{machine}'.", AdoObject.IidCommand);
        AssertAdoLockError(Fail(Method(bcn2c, "Execute", "UPDATE TL SET V = 123 WHERE ID = 1")), $"Could not update; currently locked by user 'admin' on machine '{machine}'.", AdoObject.IidCommand);
        Ok(Method(bcn2c, "Close"));

        // Scenario 3: peer DAO Edit fails 3260 while ap holds Edit; ap.CancelUpdate() releases immediately!
        DatabaseObject bdb3 = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engB);
        DispatchObject bp3 = Recover<DispatchObject>(Ok(Method(bdb3, "OpenRecordset", "SELECT ID, V FROM TL WHERE ID = 1", DbOpenDynaset, 0, 2)));
        DispatchObject bp3V = Item(Recover<DispatchObject>(Ok(Get(bp3, "Fields"))), "V");
        AssertDaoError(Fail(Method(bp3, "Edit")), 3260, HResultDao3260, "DAO.Recordset", $"Could not update; currently locked by user 'admin' on machine '{machine}'.", 5003260);
        Ok(Method(ap, "CancelUpdate"));
        Ok(Method(bp3, "Edit"));
        Ok(Put(bp3V, "Value", 130));
        Ok(Method(bp3, "Update"));
        Ok(Method(bp3, "Close"));
        Ok(Method(ap, "Close"));

        // --- Scenario 4: dbOptimistic inside BeginTrans cross-session conflict cycle ---
        Ok(Method(adb, "Execute", "UPDATE TL SET V = 100 WHERE ID = 1", 128));
        Ok(Method(adb, "Execute", "UPDATE TL SET V = 200 WHERE ID = 2", 128));
        DispatchObject ao = Recover<DispatchObject>(Ok(Method(adb, "OpenRecordset", "SELECT ID, V FROM TL ORDER BY ID", DbOpenDynaset, 0, 3)));
        DispatchObject aoV = Item(Recover<DispatchObject>(Ok(Get(ao, "Fields"))), "V");

        Ok(Method(engB, "Idle", 8));
        DispatchObject bo4 = Recover<DispatchObject>(Ok(Method(bdb3, "OpenRecordset", "SELECT ID, V FROM TL ORDER BY ID", DbOpenDynaset, 0, 3)));
        DispatchObject bo4V = Item(Recover<DispatchObject>(Ok(Get(bo4, "Fields"))), "V");
        Assert.Equal(100, Int32Value(Ok(Get(bo4V, "Value"))));

        // 4a: uncommitted -> b Update fails 3260 -> a commits -> fresh b Edit+Update (170) SUCCEEDS!
        Ok(Method(wsA, "BeginTrans"));
        Ok(Method(ao, "Edit"));
        Ok(Put(aoV, "Value", 150));
        Ok(Method(ao, "Update"));

        Ok(Method(bo4, "Edit"));
        Ok(Put(bo4V, "Value", 160));
        AssertDaoError(Fail(Method(bo4, "Update")), 3260, HResultDao3260, "DAO.Recordset", $"Could not update; currently locked by user 'admin' on machine '{machine}'.", 5003260);
        Ok(Method(bo4, "CancelUpdate"));

        Ok(Method(wsA, "CommitTrans"));
        Ok(Method(bo4, "Edit"));
        Ok(Put(bo4V, "Value", 170));
        Ok(Method(bo4, "Update"));
        AssertDaoError(Fail(Method(bo4, "CancelUpdate")), 3020, HResultDao3020, "DAO.Recordset", "Update or CancelUpdate without AddNew or Edit.", 5003020);

        // 4b: uncommitted -> b Update fails 3260 -> a rolls back -> fresh b Edit+Update (270) SUCCEEDS!
        Ok(Method(bo4, "MoveNext"));
        Assert.Equal(200, Int32Value(Ok(Get(bo4V, "Value"))));
        Ok(Method(ao, "MoveNext"));
        Ok(Method(wsA, "BeginTrans"));
        Ok(Method(ao, "Edit"));
        Ok(Put(aoV, "Value", 250));
        Ok(Method(ao, "Update"));

        Ok(Method(bo4, "Edit"));
        Ok(Put(bo4V, "Value", 260));
        AssertDaoError(Fail(Method(bo4, "Update")), 3260, HResultDao3260, "DAO.Recordset", $"Could not update; currently locked by user 'admin' on machine '{machine}'.", 5003260);
        Ok(Method(bo4, "CancelUpdate"));

        Ok(Method(wsA, "Rollback"));
        Ok(Method(bo4, "Edit"));
        Ok(Put(bo4V, "Value", 270));
        Ok(Method(bo4, "Update"));
        AssertDaoError(Fail(Method(bo4, "CancelUpdate")), 3020, HResultDao3020, "DAO.Recordset", "Update or CancelUpdate without AddNew or Edit.", 5003020);

        // 4c: b starts Edit BEFORE a commits -> a commits 350 -> b Update fails 3197!
        Ok(Method(bo4, "MoveNext"));
        Ok(Method(bo4, "Edit"));
        Ok(Put(bo4V, "Value", 360));

        Ok(Method(ao, "MoveNext"));
        Ok(Method(wsA, "BeginTrans"));
        Ok(Method(ao, "Edit"));
        Ok(Put(aoV, "Value", 350));
        Ok(Method(ao, "Update"));
        Ok(Method(wsA, "CommitTrans"));

        AssertDaoError(
            Fail(Method(bo4, "Update")),
            3197,
            HResultDao3197,
            "DAO.Recordset",
            "The Microsoft Access database engine stopped the process because you and another user are attempting to change the same data at the same time.",
            5003197);
        Ok(Method(bo4, "CancelUpdate"));
        Ok(Method(bo4, "Close"));
        Ok(Method(bdb3, "Close"));
        Ok(Method(ao, "Close"));

        // Final check: (1,170), (2,270), (3,350), (4,40).
        DispatchObject fchk = Recover<DispatchObject>(Ok(Method(adb, "OpenRecordset", "SELECT ID, V FROM TL ORDER BY ID", DbOpenSnapshot)));
        CallResult finalRows = Ok(Method(fchk, "GetRows", 10));
        try
        {
            nint psa = finalRows.Value!.Pointer->Pointer;
            Assert.Equal((1, 170), (GetRowsInt32(psa, 0, 0), GetRowsInt32(psa, 1, 0)));
            Assert.Equal((2, 270), (GetRowsInt32(psa, 0, 1), GetRowsInt32(psa, 1, 1)));
            Assert.Equal((3, 350), (GetRowsInt32(psa, 0, 2), GetRowsInt32(psa, 1, 2)));
            Assert.Equal((4, 40), (GetRowsInt32(psa, 0, 3), GetRowsInt32(psa, 1, 3)));
        }
        finally
        {
            finalRows.Value?.Dispose();
        }
        Ok(Method(fchk, "Close"));
        Ok(Method(adb, "Close"));
    }

    [Theory]
    [InlineData(DbVersion120, ".accdb")]
    [InlineData(DbVersion40, ".mdb")]
    public void Database_lock_mode_sentinel_first_opener_wins_and_external_ado_execute_conflict_attribution(
        int createVersion,
        string ext)
    {
        // Verify ACE 16 II-09 §20 row-lock mode marker band (0x1000_0100 + (slot - 1)),
        // concurrent IsDatabaseRowLockModeActive() stability in page mode, and direct Connection.cs external
        // page-lock conflict attribution (DAO-first page-mode -> user/machine vs ADO-first row-mode -> bare).
        string path = TempPath(ext);
        string machine = Environment.MachineName;

        DBEngineObject engSetup = CreateDaoEngine(fresh: true);
        DatabaseObject dbSetup = CreateDaoDatabase(path, options: createVersion, engine: engSetup);
        Ok(Method(dbSetup, "Execute", "CREATE TABLE TL (ID LONG CONSTRAINT PK_TL PRIMARY KEY, V LONG)", 128));
        Ok(Method(dbSetup, "Execute", "INSERT INTO TL VALUES (1, 10)", 128));
        var tlDef = dbSetup.Sql.Table("TL")!;
        ulong dataPage;
        using (var cursor = dbSetup.Sql.OpenCursor(tlDef, out _)!)
        {
            Assert.Equal(CalcDb.Isam.MoveOutcome.Moved, cursor.MoveFirst());
            dataPage = cursor.CurrentRow!.Value.Page;
        }
        Ok(Method(dbSetup, "Close"));

        // Case 1: DAO opens first -> page-level mode established; concurrent checks stay false; external OS page lock
        // on dataPage surfaces peer user & machine on ADO default Connection.Execute UPDATE (312b016bb8.a1 Scenario 2c).
        DBEngineObject engDao1 = CreateDaoEngine(fresh: true);
        DatabaseObject daoFirst = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engDao1);
        Assert.False(daoFirst.Session.IsDatabaseRowLockModeActive());

        DBEngineObject engDao2 = CreateDaoEngine(fresh: true);
        DatabaseObject daoSecond = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engDao2);
        Assert.False(daoSecond.Session.IsDatabaseRowLockModeActive());
        Assert.False(daoFirst.Session.IsDatabaseRowLockModeActive());

        ConnectionObject adoAfterDao = OpenAceDefault(path);
        using (LockFile? extPeer = LockFile.Join(path, machine, "admin", out int? joinErr))
        {
            Assert.NotNull(extPeer);
            Assert.Null(joinErr);
            LockReceipt extLock = extPeer!.File.Lock(LockFile.PageLockOffset(dataPage), LockFile.PageLockLength, exclusive: true, failImmediately: true);
            Assert.Equal(LockOutcome.Granted, extLock.Outcome);
            try
            {
                Failure fExtPage = Fail(Method(adoAfterDao, "Execute", "UPDATE TL SET V = 99 WHERE ID = 1"));
                AssertAdoLockError(fExtPage, $"Could not update; currently locked by user 'admin' on machine '{machine}'.", AdoObject.IidCommand);
            }
            finally
            {
                extPeer.File.Unlock(extLock);
            }
        }
        Ok(Method(adoAfterDao, "Close"));
        Ok(Method(daoSecond, "Close"));
        Ok(Method(daoFirst, "Close"));

        // Case 2: ADO default (Mode=1) opens first -> row-level mode established; subsequent DAO joins row-level mode;
        // external OS page lock on dataPage surfaces bare "Could not update; currently locked." (2e260b57a7.a1 / 5e012e129f.a1).
        ConnectionObject adoFirst = OpenAceDefault(path);
        DatabaseObject daoAfterAdo = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engDao1);
        Assert.True(daoAfterAdo.Session.IsDatabaseRowLockModeActive());

        using (LockFile? extPeer = LockFile.Join(path, machine, "admin", out int? joinErr))
        {
            Assert.NotNull(extPeer);
            Assert.Null(joinErr);
            LockReceipt extLock = extPeer!.File.Lock(LockFile.PageLockOffset(dataPage), LockFile.PageLockLength, exclusive: true, failImmediately: true);
            Assert.Equal(LockOutcome.Granted, extLock.Outcome);
            try
            {
                Failure fExtRowMode = Fail(Method(adoFirst, "Execute", "UPDATE TL SET V = 88 WHERE ID = 1"));
                AssertAdoLockError(fExtRowMode, "Could not update; currently locked.", AdoObject.IidCommand);
            }
            finally
            {
                extPeer.File.Unlock(extLock);
            }
        }
        Ok(Method(daoAfterAdo, "Close"));
        Ok(Method(adoFirst, "Close"));
    }

    private ConnectionObject OpenAceWithLockingMode(string path, int lockingMode)
    {
        ConnectionObject cn = CreateAdoConnection();
        Ok(Put(cn, "Provider", AceProvider));
        DispatchObject props = Recover<DispatchObject>(Ok(Get(cn, "Properties")));
        DispatchObject ds = Item(props, "Data Source");
        Ok(Put(ds, "Value", path));
        DispatchObject lm = Item(props, "Jet OLEDB:Database Locking Mode");
        Ok(Put(lm, "Value", lockingMode));
        Ok(Method(cn, "Open"));
        return cn;
    }

    private ConnectionObject OpenAceDefault(string path)
    {
        ConnectionObject cn = CreateAdoConnection();
        Ok(Put(cn, "Provider", AceProvider));
        DispatchObject props = Recover<DispatchObject>(Ok(Get(cn, "Properties")));
        DispatchObject ds = Item(props, "Data Source");
        Ok(Put(ds, "Value", path));
        Ok(Method(cn, "Open"));
        return cn;
    }

    private static byte[] ReadSharedLockBytes(string lockPath)
    {
        using var fs = new FileStream(lockPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] buf = new byte[fs.Length];
        fs.ReadExactly(buf);
        return buf;
    }

    private static byte[] ByteArrayValue(CallResult result)
    {
        try
        {
            Assert.NotNull(result.Value);
            Assert.Equal((ushort)(VarType.Array | VarType.UI1), result.Value!.Pointer->Vt);
            nint psa = result.Value.Pointer->Pointer;
            (int lower, int count) = SafeArrays.Shape(psa)[0];
            byte[] bytes = new byte[count];
            for (int i = 0; i < count; i++)
            {
                bytes[i] = *(byte*)SafeArrays.ElementPointer(psa, lower + i);
            }
            return bytes;
        }
        finally
        {
            result.Value?.Dispose();
        }
    }

    private static int GetRowsInt32(nint psa, int col, int row)
    {
        NativeVariant* cell = (NativeVariant*)SafeArrays.ElementPointer(psa, col, row);
        Assert.Equal((ushort)VarType.I4, cell->Vt);
        return (int)cell->Int64;
    }

    private static void AssertNull(CallResult result)
    {
        Assert.True(IsNullValue(result));
    }

    private static void AssertDaoError(Failure f, int number, int scode, string source, string description, int helpContext)
    {
        Assert.Equal(FailureKind.Dao, f.Kind);
        Assert.Equal(number, f.Number);
        Assert.Equal(scode, f.Scode);
        Assert.Equal(source, f.Source);
        Assert.Equal(description, f.Description);
        Assert.Equal(helpContext, f.HelpContext);
        Assert.False(f.PublishesErrorInfo);
    }

    private static void AssertAdoLockError(Failure f, string expectedDescription, Guid expectedInfoGuid)
    {
        Assert.Equal(HResultFail, f.Scode);
        Assert.Equal("Microsoft Access Database Engine", f.Source);
        Assert.Equal(expectedDescription, f.Description);
        Assert.Equal(5003218, f.HelpContext);
        Assert.True(f.PublishesErrorInfo);
        Assert.Equal(expectedInfoGuid, f.ErrorInfoIid);
    }

    private static void AssertNotModelled(CallResult result, string expectedCode)
    {
        Failure f = Fail(result);
        Assert.Equal(FailureKind.NotModelled, f.Kind);
        Assert.StartsWith(expectedCode, f.Description, StringComparison.Ordinal);
    }
}
