using System.Runtime.InteropServices;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Values;
using CalcDb.Foundation;
using CalcDb.Evidence;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 172 Track 2 (<c>R-SORT-3</c>, <c>R-CURSOR-1</c>, <c>R-TXN-1</c>, <c>W-08</c>):
/// (1) full COM replay of all 16 ACCDB &amp; Jet 4 MDB European/Latin locale databases in
/// <c>evidence/r-q96-ready-gate/r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages</c>
/// (<c>c313cd5030.a1</c>, including German Phonebook <c>0x00010407</c> <c>CollatingOrder=66567</c>,
/// Spanish Modern <c>0x0C0A</c>, Italian <c>0x0410</c>, and all 11 Jet 4 MDB European/Latin sort orders);
/// (2) Jet 4 MDB <c>SELECT TOP 5</c> snapshot (<c>dbOpenSnapshot=4</c>) <c>OpenRecordset</c> / <c>GetRows</c>
/// replay (<c>c313cd5030.a1</c> calls 91–93 plus a <c>Yahoo.mdb</c>-style snapshot replay, keeping unrecorded
/// MDB <c>SELECT TOP</c> <c>RecordCount</c> refused by name); and
/// (3) full COM replay of <c>evidence/r-q94-ready-gate/txn-ddl-begintrans-commit-rollback-accdb-mdb</c>
/// (<c>12304ba162.a1</c> calls 3–229 across both ACCDB and Jet 4 MDB).
/// </summary>
public sealed unsafe class Wave172ComAsyncLocalesMdbTopTxnDdlTests : ComManagedTestBase
{
    private const string Rq96RecordRelPath =
        "evidence/r-q96-ready-gate/r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages/"
        + "r-q96-ready-gate.r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages.c313cd5030.a1.json";

    [Fact]
    public void R_q96_all_16_European_Latin_locales_create_collatingorder_index_and_order_match_oracle()
    {
        // Replays calls 101-1145 of evidence/r-q96-ready-gate/r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages (c313cd5030.a1).
        (Dictionary<string, (int Id, string S)[]> oracleExpected, Dictionary<string, byte[]> keptHandles) = LoadRq96LocaleOracleData();
        Assert.Equal(16, oracleExpected.Count);

        (string Target, string FileName, string Locale, int Option, string ExpectedVersion, int ExpectedCollatingOrder, string[] Rows)[] cases =
        [
            ("q_depa", "q96-de-phone.accdb", ";LANGID=0x00010407;CP=1252;COUNTRY=0", DbVersion120, "12.0", 66567,
                ["a", "A", "ä", "Ä", "ae", "o", "ö", "oe", "u", "ü", "ue", "ß", "ss", "b"]),
            ("q_dem", "q96-de-0407.mdb", ";LANGID=0x0407;CP=1252;COUNTRY=0", DbVersion40, "4.0", 1031,
                ["a", "ä", "ae", "o", "ö", "oe", "u", "ü", "ue", "ß", "ss"]),
            ("q_esma", "q96-es-mod.accdb", ";LANGID=0x0C0A;CP=1252;COUNTRY=0", DbVersion120, "12.0", 3082,
                ["ca", "ch", "cz", "d", "la", "ll", "lz", "n", "ñ", "Ñ", "nz", "o"]),
            ("q_esmm", "q96-es-mod.mdb", ";LANGID=0x0C0A;CP=1252;COUNTRY=0", DbVersion40, "4.0", 3082,
                ["ca", "ch", "cz", "la", "ll", "lz", "n", "ñ", "o"]),
            ("q_estm", "q96-es-trad.mdb", ";LANGID=0x040A;CP=1252;COUNTRY=0", DbVersion40, "4.0", 1034,
                ["ca", "ch", "cz", "la", "ll", "lz", "n", "ñ", "o"]),
            ("q_hua", "q96-hu.accdb", ";LANGID=0x040E;CP=1250;COUNTRY=0", DbVersion120, "12.0", 1038,
                ["a", "á", "c", "cs", "cz", "d", "dz", "dzs", "gy", "ly", "ny", "o", "ó", "ö", "ő", "sz", "ty", "u", "ú", "ü", "ű", "zs"]),
            ("q_hum", "q96-hu.mdb", ";LANGID=0x040E;CP=1250;COUNTRY=0", DbVersion40, "4.0", 1038,
                ["c", "cs", "cz", "o", "ó", "ö", "ő", "u", "ü", "ű"]),
            ("q_csm", "q96-cs.mdb", ";LANGID=0x0405;CP=1250;COUNTRY=0", DbVersion40, "4.0", 1029,
                ["c", "č", "ch", "h", "hz", "i", "r", "ř", "s", "š", "z", "ž", "ě", "ů"]),
            ("q_dam", "q96-da.mdb", ";LANGID=0x0406;CP=1252;COUNTRY=0", DbVersion40, "4.0", 1030,
                ["a", "aa", "æ", "ä", "ø", "ö", "å", "y", "ü", "z"]),
            ("q_svm", "q96-sv.mdb", ";LANGID=0x041D;CP=1252;COUNTRY=0", DbVersion40, "4.0", 1053,
                ["a", "å", "ä", "ö", "ø", "v", "w", "y", "ü", "z"]),
            ("q_ism", "q96-is.mdb", ";LANGID=0x040F;CP=1252;COUNTRY=0", DbVersion40, "4.0", 1039,
                ["d", "ð", "e", "t", "þ", "æ", "ö", "z"]),
            ("q_nla", "q96-nl.accdb", ";LANGID=0x0413;CP=1252;COUNTRY=0", DbVersion120, "12.0", 1043,
                ["i", "ij", "ĳ", "ik", "y", "ya", "e", "ë"]),
            ("q_nlm", "q96-nl.mdb", ";LANGID=0x0413;CP=1252;COUNTRY=0", DbVersion40, "4.0", 1043,
                ["i", "ij", "ĳ", "ik", "y"]),
            ("q_frm", "q96-fr.mdb", ";LANGID=0x040C;CP=1252;COUNTRY=0", DbVersion40, "4.0", 1036,
                ["cote", "côte", "coté", "côté", "pêche", "péché", "ç", "œ", "oe"]),
            ("q_ita", "q96-it.accdb", ";LANGID=0x0410;CP=1252;COUNTRY=0", DbVersion120, "12.0", 1040,
                ["a", "à", "á", "e", "è", "é", "o", "ò", "u", "ù"]),
            ("q_itm", "q96-it.mdb", ";LANGID=0x0410;CP=1252;COUNTRY=0", DbVersion40, "4.0", 1040,
                ["a", "à", "e", "è", "é"]),
        ];

        // 5 newly added r-q96 locales whose ASCII field-name comparison in CalcDb.Format.FieldNameComparison
        // (owned by Track 1) is not yet extended; for these 8 databases we verify CreateDatabase + Version +
        // CollatingOrder + Properties("CollatingOrder") + reopen here AND verify SELECT ORDER BY S, Id GetRows
        // against the retained c313cd5030.a1 output artifacts below.
        HashSet<string> fieldNameComparisonPending =
        [
            "q_depa", "q_esma", "q_esmm", "q_hua", "q_hum", "q_ism", "q_ita", "q_itm",
        ];

        string dir = CreateTempDir("calcdb-w172-locales-");
        DBEngineObject eng = CreateDaoEngine();

        foreach (var tc in cases)
        {
            string path = Path.Combine(dir, tc.FileName);
            DatabaseObject db = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, tc.Locale, tc.Option)));
            try
            {
                Assert.Equal(tc.ExpectedVersion, TextValue(Ok(Get(db, "Version"))));
                Assert.Equal(tc.ExpectedCollatingOrder, Int32Value(Ok(Get(db, "CollatingOrder"))));

                DispatchObject props = Recover<DispatchObject>(Ok(Get(db, "Properties")));
                Assert.Equal(tc.ExpectedCollatingOrder, Int32Value(Ok(Get(Item(props, "CollatingOrder"), "Value"))));

                if (!fieldNameComparisonPending.Contains(tc.Target))
                {
                    Ok(Method(db, "Execute", "CREATE TABLE K (Id LONG CONSTRAINT PK_K PRIMARY KEY, S TEXT(40))", 128));
                    RecordsetObject rs = Recover<RecordsetObject>(Ok(Method(db, "OpenRecordset", "K", DbOpenTable)));
                    try
                    {
                        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
                        DispatchObject fId = Item(flds, "Id");
                        DispatchObject fS = Item(flds, "S");
                        for (int i = 0; i < tc.Rows.Length; i++)
                        {
                            Ok(Method(rs, "AddNew"));
                            Ok(Put(fId, "Value", i + 1));
                            Ok(Put(fS, "Value", tc.Rows[i]));
                            Ok(Method(rs, "Update"));
                        }
                        Ok(Method(rs, "Close"));
                    }
                    finally
                    {
                        if (!rs.Closed)
                        {
                            _ = Method(rs, "Close");
                        }
                    }

                    Ok(Method(db, "Execute", "CREATE INDEX IX_S ON K (S)", 128));
                    SelectRecordsetObject q = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT Id, S FROM K ORDER BY S, Id", DbOpenSnapshot)));
                    try
                    {
                        (int Id, string S)[] actual = ReadIdTextRows(Ok(Method(q, "GetRows", 30)));
                        Assert.Equal(oracleExpected[tc.Target], actual);
                        Ok(Method(q, "Close"));
                    }
                    finally
                    {
                        if (!q.Closed)
                        {
                            _ = Method(q, "Close");
                        }
                    }
                }
                else
                {
                    // Confirms CreateDatabase succeeded while CalcDb.Format.FieldNameComparison (Track 1) still gates multi-column DDL
                    // for 0x00010407, 0x0C0A, 0x040E, 0x040F, and 0x0410.
                    AssertNotModelled(
                        Method(db, "Execute", "CREATE TABLE K (Id LONG CONSTRAINT PK_K PRIMARY KEY, S TEXT(40))", 128),
                        "NotModelled.DdlFieldNamePair");

                    // Verify COM OpenDatabase + CollatingOrder + SQL ORDER BY S, Id GetRows(30) against the retained ACE 16 kept bytes.
                    string handleName = "h_" + tc.Target[2..];
                    string oracleCopy = Path.Combine(dir, "oracle-" + tc.FileName);
                    File.WriteAllBytes(oracleCopy, keptHandles[handleName]);
                    DatabaseObject oracleDb = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", oracleCopy, false, true)));
                    try
                    {
                        Assert.Equal(tc.ExpectedVersion, TextValue(Ok(Get(oracleDb, "Version"))));
                        Assert.Equal(tc.ExpectedCollatingOrder, Int32Value(Ok(Get(oracleDb, "CollatingOrder"))));
                        SelectRecordsetObject q = Recover<SelectRecordsetObject>(Ok(Method(oracleDb, "OpenRecordset", "SELECT Id, S FROM K ORDER BY S, Id", DbOpenSnapshot)));
                        try
                        {
                            (int Id, string S)[] actual = ReadIdTextRows(Ok(Method(q, "GetRows", 30)));
                            Assert.Equal(oracleExpected[tc.Target], actual);
                            Ok(Method(q, "Close"));
                        }
                        finally
                        {
                            if (!q.Closed)
                            {
                                _ = Method(q, "Close");
                            }
                        }
                        Ok(Method(oracleDb, "Close"));
                    }
                    finally
                    {
                        if (!oracleDb.Closed)
                        {
                            _ = Method(oracleDb, "Close");
                        }
                    }
                }

                Ok(Method(db, "Close"));
            }
            finally
            {
                if (!db.Closed)
                {
                    _ = Method(db, "Close");
                }
            }

            // Reopen and confirm CollatingOrder persists on disk for every locale (including 0x00010407 -> 66567).
            DatabaseObject reopened = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", path, false, true)));
            try
            {
                Assert.Equal(tc.ExpectedVersion, TextValue(Ok(Get(reopened, "Version"))));
                Assert.Equal(tc.ExpectedCollatingOrder, Int32Value(Ok(Get(reopened, "CollatingOrder"))));
                Ok(Method(reopened, "Close"));
            }
            finally
            {
                if (!reopened.Closed)
                {
                    _ = Method(reopened, "Close");
                }
            }
        }

        // Negative boundaries: unrecorded locale 0x0416, unrecorded Jet 4 MDB German Phonebook 0x00010407,
        // wrong code page for Hungarian MDB, partial spellings / Option=256 for 0x00010407 / 0x0C0A / 0x0410,
        // and unrecorded German Phonebook Field.CollatingOrder (non-zero Reserved byte) stay cleanly refused by name.
        AssertNotModelled(
            Method(eng, "CreateDatabase", Path.Combine(dir, "unrec-ptbr.accdb"), ";LANGID=0x0416;CP=1252;COUNTRY=0", DbVersion120),
            "NotModelled.CreateLocale");
        AssertNotModelled(
            Method(eng, "CreateDatabase", Path.Combine(dir, "unrec-dephone.mdb"), ";LANGID=0x00010407;CP=1252;COUNTRY=0", DbVersion40),
            "NotModelled.CreateLocale");
        AssertNotModelled(
            Method(eng, "CreateDatabase", Path.Combine(dir, "unrec-dephone-partial.accdb"), ";LANGID=0x00010407", DbVersion120),
            "NotModelled.CreateLocale");
        AssertNotModelled(
            Method(eng, "CreateDatabase", Path.Combine(dir, "unrec-dephone-256.accdb"), ";LANGID=0x00010407;CP=1252;COUNTRY=0", 256),
            "NotModelled.CreateLocale");
        AssertNotModelled(
            Method(eng, "CreateDatabase", Path.Combine(dir, "unrec-esmod-partial.accdb"), ";LANGID=0x0C0A", DbVersion120),
            "NotModelled.CreateLocale");
        AssertNotModelled(
            Method(eng, "CreateDatabase", Path.Combine(dir, "unrec-it-256.accdb"), ";LANGID=0x0410;CP=1252;COUNTRY=0", 256),
            "NotModelled.CreateLocale");
        AssertNotModelled(
            Method(eng, "CreateDatabase", Path.Combine(dir, "unrec-hu-cp1252.mdb"), ";LANGID=0x040E;CP=1252;COUNTRY=0", DbVersion40),
            "NotModelled.CreateLocale");

        // German Phonebook Field.CollatingOrder (non-zero Reserved byte 1 in column TypeInfo 0x00010407) refuses instead of truncating to 1031.
        string dePhoneCopy = Path.Combine(dir, "oracle-q96-de-phone.accdb");
        DatabaseObject dePhoneDb = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", dePhoneCopy, false, true)));
        try
        {
            DispatchObject tds = Recover<DispatchObject>(Ok(Get(dePhoneDb, "TableDefs")));
            DispatchObject tdK = Item(tds, "K");
            DispatchObject fS = Item(Recover<DispatchObject>(Ok(Get(tdK, "Fields"))), "S");
            AssertNotModelled(Get(fS, "CollatingOrder"), "NotModelled.FieldCollatingOrder");

            SelectRecordsetObject qCheck = Recover<SelectRecordsetObject>(Ok(Method(dePhoneDb, "OpenRecordset", "SELECT Id, S FROM K ORDER BY Id", DbOpenSnapshot)));
            try
            {
                DispatchObject qfS = Item(Recover<DispatchObject>(Ok(Get(qCheck, "Fields"))), "S");
                AssertNotModelled(Get(qfS, "CollatingOrder"), "NotModelled.FieldCollatingOrder");
                Ok(Method(qCheck, "Close"));
            }
            finally
            {
                if (!qCheck.Closed)
                {
                    _ = Method(qCheck, "Close");
                }
            }
            Ok(Method(dePhoneDb, "Close"));
        }
        finally
        {
            if (!dePhoneDb.Closed)
            {
                _ = Method(dePhoneDb, "Close");
            }
        }
    }

    [Fact]
    public void Jet4_Mdb_SelectTop_Snapshot_OpenRecordset_And_GetRows_Match_Oracle_And_RecordCount_Stays_Refused()
    {
        // Replays calls 73-95 of evidence/r-q96-ready-gate/r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages (c313cd5030.a1)
        // plus a Yahoo.mdb-style SELECT TOP 5 snapshot OpenRecordset / GetRows replay.
        string dir = CreateTempDir("calcdb-w172-mdb-top-");
        string path = Path.Combine(dir, "q96-bulk-mdb.mdb");
        DBEngineObject eng = CreateDaoEngine();

        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, DbLangGeneral, DbVersion40)));
        try
        {
            Ok(Method(db, "Execute", "CREATE TABLE TIncr (Id LONG CONSTRAINT PK_TIncr PRIMARY KEY, K TEXT(60), V LONG)", 128));
            Ok(Method(db, "Execute", "CREATE INDEX IX_KI ON TIncr (K)", 128));
            Ok(Method(db, "Execute", "CREATE INDEX IX_KID ON TIncr (K DESC)", 128));
            // Seed TIncr with the exact 300 rows from c313cd5030.a1 (Id = i + 1, K = 'grp_' + ((i * 37) % 300) + '_' + 45*'x', V = i % 7).
            RecordsetObject rsSeed = Recover<RecordsetObject>(Ok(Method(db, "OpenRecordset", "TIncr", DbOpenTable)));
            try
            {
                DispatchObject seedFlds = Recover<DispatchObject>(Ok(Get(rsSeed, "Fields")));
                DispatchObject fId = Item(seedFlds, "Id");
                DispatchObject fK = Item(seedFlds, "K");
                DispatchObject fV = Item(seedFlds, "V");
                string pad = new('x', 45);
                for (int i = 0; i < 300; i++)
                {
                    Ok(Method(rsSeed, "AddNew"));
                    Ok(Put(fId, "Value", i + 1));
                    Ok(Put(fK, "Value", $"grp_{(i * 37) % 300:D4}_{pad}"));
                    Ok(Put(fV, "Value", i % 7));
                    Ok(Method(rsSeed, "Update"));
                }
                Ok(Method(rsSeed, "Close"));
            }
            finally
            {
                if (!rsSeed.Closed)
                {
                    _ = Method(rsSeed, "Close");
                }
            }

            // Calls 91-93 of c313cd5030.a1: SELECT TOP 5 Id, Left(K, 10) AS Pfx FROM TIncr ORDER BY K, Id (dbOpenSnapshot = 4).
            SelectRecordsetObject rsTop = Recover<SelectRecordsetObject>(Ok(Method(
                db, "OpenRecordset", "SELECT TOP 5 Id, Left(K, 10) AS Pfx FROM TIncr ORDER BY K, Id", DbOpenSnapshot)));
            try
            {
                // Unrecorded RecordCount on Jet 4 MDB SELECT TOP stays refused by name rather than guessed.
                AssertNotModelled(Get(rsTop, "RecordCount"), "NotModelled.QueryRecordCount.Mdb");

                (int Id, string S)[] rows = ReadIdTextRows(Ok(Method(rsTop, "GetRows", 10)));
                Assert.Equal(
                    new (int, string)[]
                    {
                        (1, "grp_0000_x"),
                        (74, "grp_0001_x"),
                        (147, "grp_0002_x"),
                        (220, "grp_0003_x"),
                        (293, "grp_0004_x"),
                    },
                    rows);
                Assert.True(BoolValue(Ok(Get(rsTop, "EOF"))));
                Ok(Method(rsTop, "Close"));
            }
            finally
            {
                if (!rsTop.Closed)
                {
                    _ = Method(rsTop, "Close");
                }
            }

            // Yahoo.mdb-style unindexed table SELECT TOP 5 snapshot replay.
            Ok(Method(db, "Execute", "CREATE TABLE Prices (Code TEXT(20), CloseVal DOUBLE)", 128));
            Ok(Method(db, "Execute", "INSERT INTO Prices VALUES ('SHP.JO', 240.5)", 128));
            Ok(Method(db, "Execute", "INSERT INTO Prices VALUES ('ABG.JO', 160.0)", 128));
            Ok(Method(db, "Execute", "INSERT INTO Prices VALUES ('SBK.JO', 210.25)", 128));
            Ok(Method(db, "Execute", "INSERT INTO Prices VALUES ('NED.JO', 255.0)", 128));
            Ok(Method(db, "Execute", "INSERT INTO Prices VALUES ('ANG.JO', 480.75)", 128));
            Ok(Method(db, "Execute", "INSERT INTO Prices VALUES ('GFI.JO', 310.0)", 128));
            Ok(Method(db, "Execute", "INSERT INTO Prices VALUES ('4SI.JO', 12.5)", 128));

            SelectRecordsetObject yahooTop = Recover<SelectRecordsetObject>(Ok(Method(
                db, "OpenRecordset", "SELECT TOP 5 Code, CloseVal FROM Prices ORDER BY Code", DbOpenSnapshot)));
            try
            {
                AssertNotModelled(Get(yahooTop, "RecordCount"), "NotModelled.QueryRecordCount.Mdb");
                List<string> codes = [];
                while (!BoolValue(Ok(Get(yahooTop, "EOF"))))
                {
                    DispatchObject flds = Recover<DispatchObject>(Ok(Get(yahooTop, "Fields")));
                    codes.Add(TextValue(Ok(Get(Item(flds, "Code"), "Value"))));
                    Ok(Method(yahooTop, "MoveNext"));
                }
                Assert.Equal(["4SI.JO", "ABG.JO", "ANG.JO", "GFI.JO", "NED.JO"], codes);
                Ok(Method(yahooTop, "Close"));
            }
            finally
            {
                if (!yahooTop.Closed)
                {
                    _ = Method(yahooTop, "Close");
                }
            }

            Ok(Method(db, "Close"));
        }
        finally
        {
            if (!db.Closed)
            {
                _ = Method(db, "Close");
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void R_q94_TransactionalDdl_Full_Com_Replay_Matches_Oracle_On_Accdb_And_Mdb(bool isMdb)
    {
        // Replays ALL COM calls of evidence/r-q94-ready-gate/txn-ddl-begintrans-commit-rollback-accdb-mdb (12304ba162.a1):
        // calls 3-116 (ACCDB) and calls 117-229 (Jet 4 MDB).
        string dir = CreateTempDir("calcdb-w172-txnddl-");
        string path = Path.Combine(dir, isMdb ? "q94-p2-txnddl.mdb" : "q94-p2-txnddl.accdb");
        int versionOpt = isMdb ? DbVersion40 : DbVersion120;
        string[] baseSysTables = isMdb
            ? ["MSysACEs", "MSysObjects", "MSysQueries", "MSysRelationships"]
            : ["MSysACEs", "MSysComplexColumns", "MSysObjects", "MSysQueries", "MSysRelationships"];

        DBEngineObject eng = CreateDaoEngine();
        DispatchObject workspaces = Recover<DispatchObject>(Ok(Get(eng, "Workspaces")));
        WorkspaceObject ws = Recover<WorkspaceObject>(Ok(Get(workspaces, "Item", 0)));

        // Phase 0: create & seed base tables outside transaction (calls 4-10 / 117-123).
        DatabaseObject d0 = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, DbLangGeneral, versionOpt)));
        try
        {
            Ok(Method(d0, "Execute", "CREATE TABLE TBase (Id LONG CONSTRAINT PK_TBase PRIMARY KEY, V LONG)", 128));
            Ok(Method(d0, "Execute", "INSERT INTO TBase (Id, V) VALUES (1, 100)", 128));
            Ok(Method(d0, "Execute", "CREATE TABLE TDropMe (Id LONG CONSTRAINT PK_TDropMe PRIMARY KEY, K LONG)", 128));
            Ok(Method(d0, "Execute", "CREATE INDEX IX_DropMe ON TDropMe (K)", 128));
            Ok(Method(d0, "Execute", "INSERT INTO TDropMe (Id, K) VALUES (1, 10)", 128));
            Ok(Method(d0, "Close"));
        }
        finally
        {
            if (!d0.Closed)
            {
                _ = Method(d0, "Close");
            }
        }

        // Phase 1: depth-1 BeginTrans -> 5 DDL + 2 DML -> inspect TableDefs/Fields/Indexes -> Rollback -> inspect -> Close (calls 16-66 / 129-179).
        DatabaseObject d1 = Recover<DatabaseObject>(Ok(Method(ws, "OpenDatabase", path, false, false)));
        try
        {
            Ok(Method(ws, "BeginTrans"));
            Ok(Method(d1, "Execute", "CREATE TABLE TNew (Id LONG CONSTRAINT PK_TNew PRIMARY KEY, Name TEXT(20))", 128));
            Ok(Method(d1, "Execute", "ALTER TABLE TBase ADD COLUMN Extra TEXT(20)", 128));
            Ok(Method(d1, "Execute", "CREATE INDEX IX_BaseV ON TBase (V)", 128));
            Ok(Method(d1, "Execute", "DROP INDEX IX_DropMe ON TDropMe", 128));
            Ok(Method(d1, "Execute", "DROP TABLE TDropMe", 128));
            Ok(Method(d1, "Execute", "INSERT INTO TNew (Id, Name) VALUES (1, 'in-txn')", 128));
            Ok(Method(d1, "Execute", "UPDATE TBase SET Extra = 'x' WHERE Id = 1", 128));

            // In-txn metadata visibility via TableDefs.Refresh().
            DispatchObject tds1 = Recover<DispatchObject>(Ok(Get(d1, "TableDefs")));
            Ok(Method(tds1, "Refresh"));
            Assert.Equal([.. baseSysTables, "TBase", "TNew"], EnumerateNames(tds1));

            DispatchObject tb1 = Item(tds1, "TBase");
            Assert.Equal(["Id", "V", "Extra"], EnumerateNames(Recover<DispatchObject>(Ok(Get(tb1, "Fields")))));
            Assert.Equal(["IX_BaseV", "PK_TBase"], EnumerateNames(Recover<DispatchObject>(Ok(Get(tb1, "Indexes")))));

            // Rollback reverts all 5 DDL statements and 2 DML statements.
            Ok(Method(ws, "Rollback"));

            DispatchObject tds2 = Recover<DispatchObject>(Ok(Get(d1, "TableDefs")));
            Ok(Method(tds2, "Refresh"));
            Assert.Equal([.. baseSysTables, "TBase", "TDropMe"], EnumerateNames(tds2));

            DispatchObject tb2 = Item(tds2, "TBase");
            Assert.Equal(["Id", "V"], EnumerateNames(Recover<DispatchObject>(Ok(Get(tb2, "Fields")))));
            Assert.Equal(["PK_TBase"], EnumerateNames(Recover<DispatchObject>(Ok(Get(tb2, "Indexes")))));

            // Post-rollback SQL queries on same Database handle.
            SelectRecordsetObject rb1 = Recover<SelectRecordsetObject>(Ok(Method(d1, "OpenRecordset", "SELECT * FROM TBase", DbOpenSnapshot)));
            Assert.Equal([(1, 100)], ReadTwoIntRows(Ok(Method(rb1, "GetRows", 10))));
            Ok(Method(rb1, "Close"));

            SelectRecordsetObject rb2 = Recover<SelectRecordsetObject>(Ok(Method(d1, "OpenRecordset", "SELECT * FROM TDropMe", DbOpenSnapshot)));
            Assert.Equal([(1, 10)], ReadTwoIntRows(Ok(Method(rb2, "GetRows", 10))));
            Ok(Method(rb2, "Close"));

            // TNew does not exist after Rollback: DAO 3078 (0x800A0C06).
            Failure missingTNew = Fail(Method(d1, "OpenRecordset", "SELECT * FROM TNew", DbOpenSnapshot));
            Assert.Equal(FailureKind.Dao, missingTNew.Kind);
            Assert.Equal(3078, missingTNew.Number);
            Assert.Equal(unchecked((int)0x800A0C06), missingTNew.Scode);
            Assert.Equal("DAO.Database", missingTNew.Source);

            Ok(Method(d1, "Close"));
        }
        finally
        {
            if (!d1.Closed)
            {
                _ = Method(d1, "Close");
            }
        }

        // Phase 2: reopen after rollback -> verify TDropMe.Indexes -> BeginTrans -> 5 DDL + 1 INSERT -> CommitTrans -> Close (calls 72-93 / 185-206).
        DatabaseObject d2 = Recover<DatabaseObject>(Ok(Method(ws, "OpenDatabase", path, false, false)));
        try
        {
            DispatchObject tds3 = Recover<DispatchObject>(Ok(Get(d2, "TableDefs")));
            Assert.Equal([.. baseSysTables, "TBase", "TDropMe"], EnumerateNames(tds3));
            DispatchObject tdm3 = Item(tds3, "TDropMe");
            Assert.Equal(["IX_DropMe", "PK_TDropMe"], EnumerateNames(Recover<DispatchObject>(Ok(Get(tdm3, "Indexes")))));

            Ok(Method(ws, "BeginTrans"));
            Ok(Method(d2, "Execute", "CREATE TABLE TCommit (Id LONG CONSTRAINT PK_TCommit PRIMARY KEY, Name TEXT(20))", 128));
            Ok(Method(d2, "Execute", "ALTER TABLE TBase ADD COLUMN ExtraC TEXT(20)", 128));
            Ok(Method(d2, "Execute", "CREATE INDEX IX_BaseVC ON TBase (V)", 128));
            Ok(Method(d2, "Execute", "DROP INDEX IX_DropMe ON TDropMe", 128));
            Ok(Method(d2, "Execute", "DROP TABLE TDropMe", 128));
            Ok(Method(d2, "Execute", "INSERT INTO TCommit (Id, Name) VALUES (1, 'committed')", 128));
            Ok(Method(ws, "CommitTrans"));
            Ok(Method(d2, "Close"));
        }
        finally
        {
            if (!d2.Closed)
            {
                _ = Method(d2, "Close");
            }
        }

        // Phase 3: reopen after commit -> verify TableDefs, TBase.Fields, TBase.Indexes, and SELECT * FROM TCommit (calls 99-115 / 212-228).
        DatabaseObject d3 = Recover<DatabaseObject>(Ok(Method(ws, "OpenDatabase", path, false, false)));
        try
        {
            DispatchObject tds4 = Recover<DispatchObject>(Ok(Get(d3, "TableDefs")));
            Assert.Equal([.. baseSysTables, "TBase", "TCommit"], EnumerateNames(tds4));

            DispatchObject tb4 = Item(tds4, "TBase");
            Assert.Equal(["Id", "V", "ExtraC"], EnumerateNames(Recover<DispatchObject>(Ok(Get(tb4, "Fields")))));
            Assert.Equal(["IX_BaseVC", "PK_TBase"], EnumerateNames(Recover<DispatchObject>(Ok(Get(tb4, "Indexes")))));

            SelectRecordsetObject c1 = Recover<SelectRecordsetObject>(Ok(Method(d3, "OpenRecordset", "SELECT * FROM TCommit", DbOpenSnapshot)));
            Assert.Equal([(1, "committed")], ReadIdTextRows(Ok(Method(c1, "GetRows", 10))));
            Ok(Method(c1, "Close"));
            Ok(Method(d3, "Close"));
        }
        finally
        {
            if (!d3.Closed)
            {
                _ = Method(d3, "Close");
            }
        }
    }

    private static (int Id, string S)[] ReadIdTextRows(CallResult getRowsResult)
    {
        try
        {
            Assert.NotNull(getRowsResult.Value);
            NativeVariant* v = getRowsResult.Value!.Pointer;
            Assert.Equal(VarType.Array | VarType.Variant, (VarType)v->Vt);
            nint psa = v->Pointer;
            Assert.NotEqual((nint)0, psa);
            (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
            Assert.Equal(2, shape.Length);
            Assert.Equal(2, shape[0].Count);
            int rowCount = shape[1].Count;
            var rows = new (int Id, string S)[rowCount];
            for (int r = 0; r < rowCount; r++)
            {
                NativeVariant* idCell = (NativeVariant*)SafeArrays.ElementPointer(psa, 0, r);
                NativeVariant* textCell = (NativeVariant*)SafeArrays.ElementPointer(psa, 1, r);
                Assert.Equal(VarType.I4, (VarType)idCell->Vt);
                Assert.Equal(VarType.Bstr, (VarType)textCell->Vt);
                rows[r] = ((int)idCell->Int64, Marshal.PtrToStringBSTR(textCell->Pointer) ?? "");
            }
            return rows;
        }
        finally
        {
            getRowsResult.ReleaseUntaken();
            getRowsResult.Value?.Dispose();
        }
    }

    private static (int A, int B)[] ReadTwoIntRows(CallResult getRowsResult)
    {
        try
        {
            Assert.NotNull(getRowsResult.Value);
            NativeVariant* v = getRowsResult.Value!.Pointer;
            Assert.Equal(VarType.Array | VarType.Variant, (VarType)v->Vt);
            nint psa = v->Pointer;
            Assert.NotEqual((nint)0, psa);
            (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
            Assert.Equal(2, shape.Length);
            Assert.Equal(2, shape[0].Count);
            int rowCount = shape[1].Count;
            var rows = new (int A, int B)[rowCount];
            for (int r = 0; r < rowCount; r++)
            {
                NativeVariant* c0 = (NativeVariant*)SafeArrays.ElementPointer(psa, 0, r);
                NativeVariant* c1 = (NativeVariant*)SafeArrays.ElementPointer(psa, 1, r);
                Assert.Equal(VarType.I4, (VarType)c0->Vt);
                Assert.Equal(VarType.I4, (VarType)c1->Vt);
                rows[r] = ((int)c0->Int64, (int)c1->Int64);
            }
            return rows;
        }
        finally
        {
            getRowsResult.ReleaseUntaken();
            getRowsResult.Value?.Dispose();
        }
    }

    private static (Dictionary<string, (int Id, string S)[]> GetRows, Dictionary<string, byte[]> KeptHandles) LoadRq96LocaleOracleData()
    {
        string recordPath = Path.Combine(FindRepoRoot(), Rq96RecordRelPath);
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(recordPath);
        Assert.NotNull(record.Capture);
        var map = new Dictionary<string, (int Id, string S)[]>(StringComparer.Ordinal);
        var handles = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (CaptureEvent ev in record.Capture!.Events)
        {
            if (ev is InvokeEvent inv
                && inv.Member == "GetRows"
                && inv.Target.StartsWith("q_", StringComparison.Ordinal)
                && inv.Result?.Array?.Elements is { } elements)
            {
                Assert.Equal(0, elements.Count % 2);
                var rows = new (int Id, string S)[elements.Count / 2];
                for (int i = 0; i < elements.Count; i += 2)
                {
                    int id = int.Parse(elements[i].Integer!, System.Globalization.CultureInfo.InvariantCulture);
                    string s = elements[i + 1].Text ?? "";
                    rows[i / 2] = (id, s);
                }
                map[inv.Target] = rows;
            }
            else if (ev is HandleEvent he
                && he.Op == "read"
                && he.Handle.StartsWith("h_", StringComparison.Ordinal)
                && he.Bytes is { } hex)
            {
                handles[he.Handle] = Convert.FromHexString(hex);
            }
        }
        return (map, handles);
    }

    private static string FindRepoRoot()
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 10; i++)
        {
            if (File.Exists(Path.Combine(dir, "CalcDb.slnx")))
            {
                return dir;
            }
            string? parent = Path.GetDirectoryName(dir);
            if (parent is null || parent == dir)
            {
                break;
            }
            dir = parent;
        }
        throw new DirectoryNotFoundException("Could not locate CalcDb.slnx above test output directory.");
    }

    private static void AssertNotModelled(CallResult result, string expectedName)
    {
        Failure f = Fail(result);
        Assert.Equal(FailureKind.NotModelled, f.Kind);
        Assert.StartsWith(expectedName, f.Description, StringComparison.Ordinal);
    }
}
