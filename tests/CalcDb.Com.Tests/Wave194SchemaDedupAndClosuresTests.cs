using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using CalcDb.Com.Activation;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.OleDb;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 194 Track 2 tests covering:
/// <list type="number">
///   <item>Shared <see cref="SchemaCatalogMetadata"/> deduplication with exact ADO (<c>OpenSchema</c>) vs OLE DB
///     (<c>IDBSchemaRowset</c>) peer-adapter parity across <c>Tables</c>, <c>Columns</c>, <c>Indexes</c>, and
///     <c>PrimaryKeys</c> (<c>evidence/r-q54-excl-ddl-ix-cmd/ado-openschema-accdb</c>,
///     <c>evidence/r-q54-excl-ddl-ix-cmd/ado-openschema-mdb</c>, <c>evidence/r-oledb-odbc/schema-tables</c>,
///     <c>evidence/r-oledb-odbc/schema-columns</c>, <c>evidence/r-oledb-odbc/schema-keys-indexes</c>).</item>
///   <item>Transactional DAO <c>TableDef.Fields.Delete</c> inside depth-1 <c>BeginTrans</c> with <c>Rollback</c> and
///     <c>CommitTrans</c> (<c>evidence/r-q102-ready-gate/ddl-txn-overlay-inuse-and-draft-props-accdb-mdb</c>
///     <c>6ca1ce97e1.a1</c> steps 77–102) plus negative depth-2 and MDB boundaries.</item>
///   <item>COM DAO <c>SelectRecordset.Delete</c> and <c>TableRecordset.Delete</c> on complex/MVF/Attachment/VersionHistory
///     tables inside and outside transactions (<c>evidence/r-q101-ready-gate/edit-complex-row-delete-accdb</c>
///     <c>c0d0f99ec8.a1</c> steps 338–422).</item>
///   <item>Dynamic <c>DBEngine.SetOption(dbMaxBufferSize = 8, kb)</c> wiring to <c>PageCache.FrameCount</c>
///     (<c>evidence/r-q51-codecs-props-compact/setoption-matrix-accdb</c>,
///     <c>evidence/r-q51-codecs-props-compact/setoption-matrix-mdb</c>).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave194SchemaDedupAndClosuresTests : ComManagedTestBase
{
    // =========================================================================
    // 1. Shared SchemaCatalogMetadata: ADO OpenSchema vs OLE DB IDBSchemaRowset parity
    // =========================================================================

    [Theory]
    [InlineData(".accdb", DbVersion120)]
    [InlineData(".mdb", DbVersion40)]
    public void Ado_OpenSchema_and_OleDb_IDBSchemaRowset_have_exact_parity_for_Tables_Columns_Indexes_and_PrimaryKeys(string ext, int version)
    {
        string path = TempPath(ext);
        DatabaseObject db = CreateDaoDatabase(path, version);
        Ok(Method(db, "Close"));

        // Create tables and view via ADO ANSI-92 DDL so DECIMAL(10,2) and DEFAULT 42 are covered on ACCDB and MDB.
        AdoConnectionObject cnSetup = OpenAceConnection(path);
        Ok(Method(cnSetup, "Execute",
            "CREATE TABLE Alpha (ID COUNTER CONSTRAINT PK_Alpha PRIMARY KEY, Code TEXT(20) NOT NULL, Amount CURRENCY, Price DECIMAL(10,2), Created DATETIME, Active YESNO, Notes MEMO, RawBin BINARY(16))"));
        Ok(Method(cnSetup, "Execute",
            "CREATE TABLE Beta (B1 LONG, B2 LONG, Label TEXT(30), Score LONG DEFAULT 42, CONSTRAINT PK_Beta PRIMARY KEY (B1, B2))"));
        Ok(Method(cnSetup, "Execute", "CREATE VIEW VAlpha AS SELECT ID, Code, Amount FROM Alpha"));
        Ok(Method(cnSetup, "Close"));

        // Create secondary indexes via DAO SQL (recorded for both ACCDB tables with LVAL columns and MDB).
        DatabaseObject dbIx = OpenDaoPath(path);
        Ok(Method(dbIx, "Execute", "CREATE UNIQUE INDEX UQ_Alpha_Code ON Alpha (Code)", 128));
        Ok(Method(dbIx, "Execute", "CREATE INDEX IX_Beta_Score_Desc ON Beta (Score DESC, B1 ASC)", 128));
        Ok(Method(dbIx, "Close"));

        // Collect ADO OpenSchema rows for Tables(20), Columns(4), Indexes(12), PrimaryKeys(28).
        List<(string Name, string Type, string? Desc)> adoTables;
        List<(string Table, string Col, int Ord, bool HasDef, string? Def, int Flags, bool Nullable, int DataType, long? CharMax, long? CharOctet, int? NumPrec, int? NumScale, int? DtPrec, string? Desc)> adoColumns;
        List<(string Table, string IxName, bool Pk, bool Unique, int Ord, string Col, int Collation, long Card)> adoIndexes;
        List<(string Table, string Col, int Ord, string PkName)> adoPrimaryKeys;

        AdoConnectionObject cn = OpenAceConnection(path);
        try
        {
            adoTables = ReadAdoTables(cn);
            adoColumns = ReadAdoColumns(cn);
            adoIndexes = ReadAdoIndexes(cn);
            adoPrimaryKeys = ReadAdoPrimaryKeys(cn);
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }

        // Collect OLE DB IDBSchemaRowset rows directly over the same file (zero ADO -> OLE DB routing).
        (nint dso, nint session) = OpenOleDbSession(path);
        try
        {
            Assert.Equal(HResults.S_OK, Qi(session, OleDbIids.IDBSchemaRowset, out nint sr));
            try
            {
                var oleTables = ReadOleDbTables(sr);
                var oleColumns = ReadOleDbColumns(sr);
                var oleIndexes = ReadOleDbIndexes(sr);
                var olePrimaryKeys = ReadOleDbPrimaryKeys(sr);

                Assert.Equal(adoTables, oleTables);
                Assert.Contains(oleTables, t => t.Name == "Alpha" && t.Type == "TABLE");
                Assert.Contains(oleTables, t => t.Name == "Beta" && t.Type == "TABLE");
                Assert.Contains(oleTables, t => t.Name == "VAlpha" && t.Type == "VIEW");

                Assert.Equal(adoColumns, oleColumns);
                Assert.Contains(oleColumns, c => c.Table == "Beta" && c.Col == "Score" && c.HasDef && c.Def == "42");
                Assert.Contains(oleColumns, c => c.Table == "Alpha" && c.Col == "Code" && !c.Nullable && c.CharMax == 20 && c.CharOctet == 40);
                Assert.Contains(oleColumns, c => c.Table == "Alpha" && c.Col == "Price" && c.NumPrec == 10 && c.NumScale == 2);
                Assert.Contains(oleColumns, c => c.Table == "VAlpha" && c.Col == "ID");

                Assert.Equal(adoIndexes, oleIndexes);
                Assert.Contains(oleIndexes, ix => ix.Table == "Alpha" && ix.IxName == "PK_Alpha" && ix.Pk && ix.Unique);
                Assert.Contains(oleIndexes, ix => ix.Table == "Alpha" && ix.IxName == "UQ_Alpha_Code" && !ix.Pk && ix.Unique);
                Assert.Contains(oleIndexes, ix => ix.Table == "Beta" && ix.IxName == "IX_Beta_Score_Desc" && ix.Col == "Score" && ix.Collation == 2);

                Assert.Equal(adoPrimaryKeys, olePrimaryKeys);
                Assert.Equal(3, olePrimaryKeys.Count); // Alpha(ID) + Beta(B1, B2)
            }
            finally
            {
                Release(sr);
            }
        }
        finally
        {
            Release(session);
            Release(dso);
        }
    }

    // =========================================================================
    // 2. r-q102/ddl-txn-overlay (6ca1ce97e1.a1) steps 77-102: transactional Fields.Delete
    // =========================================================================

    [Fact]
    public void Dao_TableDef_Fields_Delete_inside_depth1_BeginTrans_rolls_back_and_commits_matching_r_q102()
    {
        // evidence/r-q102-ready-gate/ddl-txn-overlay-inuse-and-draft-props-accdb-mdb (6ca1ce97e1.a1 steps 77-102).
        string path = TempPath(".accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject initDb = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, DbLangGeneral, DbVersion120)));
        Ok(Method(initDb, "Execute", "CREATE TABLE TxKeep (ID LONG CONSTRAINT PK_TxK PRIMARY KEY, V LONG)", 128));
        Ok(Method(initDb, "Close"));

        DispatchObject workspaces = Recover<DispatchObject>(Ok(Get(eng, "Workspaces")));
        DispatchObject ws = Item(workspaces, 0);
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(ws, "OpenDatabase", path, false, false)));
        try
        {
            DispatchObject tdefs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
            Ok(Method(tdefs, "Refresh"));
            DispatchObject td = Item(tdefs, "TxKeep");
            DispatchObject fields = Recover<DispatchObject>(Ok(Get(td, "Fields")));

            // Steps 77-84: Append DaoColRb inside BeginTrans -> Count 3 -> Rollback -> Refresh -> Count 2.
            Ok(Method(ws, "BeginTrans"));
            DispatchObject fRb = Recover<DispatchObject>(Ok(Method(td, "CreateField", "DaoColRb", 4)));
            Ok(Method(fields, "Append", fRb));
            Assert.Equal((short)3, Int16Value(Ok(Get(fields, "Count"))));
            Ok(Method(ws, "Rollback"));
            Ok(Method(fields, "Refresh"));
            Assert.Equal((short)2, Int16Value(Ok(Get(fields, "Count"))));

            // Steps 85-91: Append DaoColOk inside BeginTrans -> CommitTrans -> Refresh -> Count 3.
            Ok(Method(ws, "BeginTrans"));
            DispatchObject fOk = Recover<DispatchObject>(Ok(Method(td, "CreateField", "DaoColOk", 4)));
            Ok(Method(fields, "Append", fOk));
            Ok(Method(ws, "CommitTrans"));
            Ok(Method(fields, "Refresh"));
            Assert.Equal((short)3, Int16Value(Ok(Get(fields, "Count"))));

            // Steps 92-96: Delete DaoColOk inside BeginTrans -> Rollback -> Refresh -> Count 3.
            Ok(Method(ws, "BeginTrans"));
            Ok(Method(fields, "Delete", "DaoColOk"));
            Assert.Equal((short)2, Int16Value(Ok(Get(fields, "Count"))));
            Ok(Method(ws, "Rollback"));
            Ok(Method(fields, "Refresh"));
            Assert.Equal((short)3, Int16Value(Ok(Get(fields, "Count"))));

            // Steps 97-101: Delete DaoColOk inside BeginTrans -> CommitTrans -> Refresh -> Count 2.
            Ok(Method(ws, "BeginTrans"));
            Ok(Method(fields, "Delete", "DaoColOk"));
            Ok(Method(ws, "CommitTrans"));
            Ok(Method(fields, "Refresh"));
            Assert.Equal((short)2, Int16Value(Ok(Get(fields, "Count"))));

            // Negative boundary: nested BeginTrans depth 2 refuses TableDef.Fields.Delete cleanly.
            Ok(Method(ws, "BeginTrans"));
            Ok(Method(ws, "BeginTrans"));
            Failure nestedFail = Fail(Method(fields, "Delete", "V"));
            Assert.Equal(FailureKind.NotImplemented, nestedFail.Kind);
            Ok(Method(ws, "Rollback"));
            Ok(Method(ws, "Rollback"));
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
    }

    [Fact]
    public void Dao_TableDef_Fields_Delete_inside_depth1_BeginTrans_on_MDB_remains_refused()
    {
        // evidence/r-q102-ready-gate/ddl-txn-overlay-inuse-and-draft-props-accdb-mdb only records ACCDB depth-1 Fields.Delete.
        string path = TempPath(".mdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject initDb = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, DbLangGeneral, DbVersion40)));
        Ok(Method(initDb, "Execute", "CREATE TABLE TxKeep (ID LONG CONSTRAINT PK_TxK PRIMARY KEY, V LONG)", 128));
        Ok(Method(initDb, "Close"));

        DispatchObject ws = Item(Recover<DispatchObject>(Ok(Get(eng, "Workspaces"))), 0);
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(ws, "OpenDatabase", path, false, false)));
        try
        {
            DispatchObject td = Item(Recover<DispatchObject>(Ok(Get(db, "TableDefs"))), "TxKeep");
            DispatchObject fields = Recover<DispatchObject>(Ok(Get(td, "Fields")));
            Ok(Method(ws, "BeginTrans"));
            Failure mdbFail = Fail(Method(fields, "Delete", "V"));
            Assert.Equal(FailureKind.NotImplemented, mdbFail.Kind);
            Ok(Method(ws, "Rollback"));
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
    }

    // =========================================================================
    // 3. r-q101/edit-complex-row-delete-accdb (c0d0f99ec8.a1) steps 338-422
    // =========================================================================

    [Fact]
    public void Dao_SelectRecordset_and_TableRecordset_Delete_on_complex_table_matches_r_q101_steps_338_to_422()
    {
        // evidence/r-q101-ready-gate/edit-complex-row-delete-accdb (c0d0f99ec8.a1 steps 338-422).
        byte[] beforeDeletes = ExtractEvidenceSnapshot(
            "r-q101-ready-gate",
            "edit-complex-row-delete-accdb",
            "before-deletes");
        string path = TempPath(".accdb");
        File.WriteAllBytes(path, beforeDeletes);

        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DispatchObject ws = Item(Recover<DispatchObject>(Ok(Get(eng, "Workspaces"))), 0);

        // Steps 338-355: BeginTrans -> SELECT * FROM TMix WHERE ID = 1 (dynaset) -> Delete -> Rollback -> row 1 & MVF restored.
        DatabaseObject db1 = Recover<DatabaseObject>(Ok(Method(ws, "OpenDatabase", path, false, false)));
        try
        {
            Ok(Method(ws, "BeginTrans"));
            DispatchObject rd1 = Recover<DispatchObject>(Ok(Method(db1, "OpenRecordset", "SELECT * FROM TMix WHERE ID = 1", 2)));
            Ok(Method(rd1, "Delete"));
            Ok(Method(rd1, "Close"));
            Ok(Method(ws, "Rollback"));

            DispatchObject chkRb = Recover<DispatchObject>(Ok(Method(db1, "OpenRecordset", "SELECT ID, Title, Notes FROM TMix WHERE ID = 1", 4)));
            Assert.Equal(1, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(chkRb, "Fields"))), "ID"), "Value"))));
            Assert.Equal("r1", NullableText(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(chkRb, "Fields"))), "Title"), "Value"))));
            Assert.Equal("n1v2", NullableText(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(chkRb, "Fields"))), "Notes"), "Value"))));
            Ok(Method(chkRb, "Close"));

            DispatchObject chkRbt = Recover<DispatchObject>(Ok(Method(db1, "OpenRecordset", "SELECT ID, Tags.Value AS TagVal FROM TMix WHERE ID = 1 ORDER BY Tags.Value", 4)));
            List<string> tags = [];
            while (!BoolValue(Ok(Get(chkRbt, "EOF"))))
            {
                tags.Add(NullableText(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(chkRbt, "Fields"))), "TagVal"), "Value")))!);
                Ok(Method(chkRbt, "MoveNext"));
            }
            Assert.Equal(["t1a", "t1b"], tags);
            Ok(Method(chkRbt, "Close"));
        }
        finally
        {
            Ok(Method(db1, "Close"));
        }
        Assert.Equal(beforeDeletes, File.ReadAllBytes(path));

        // Steps 359-375: BeginTrans -> dynaset Delete(ID=1) -> CommitTrans; TableRecordset Seek(ID=2) -> Delete.
        DatabaseObject db2 = Recover<DatabaseObject>(Ok(Method(ws, "OpenDatabase", path, false, false)));
        try
        {
            Ok(Method(ws, "BeginTrans"));
            DispatchObject rd2 = Recover<DispatchObject>(Ok(Method(db2, "OpenRecordset", "SELECT * FROM TMix WHERE ID = 1", 2)));
            Ok(Method(rd2, "Delete"));
            Ok(Method(rd2, "Close"));
            Ok(Method(ws, "CommitTrans"));

            DispatchObject rt2 = Recover<DispatchObject>(Ok(Method(db2, "OpenRecordset", "TMix", 1)));
            Ok(Put(rt2, "Index", "PK_TMix"));
            Ok(Method(rt2, "Seek", "=", 2));
            Assert.False(BoolValue(Ok(Get(rt2, "NoMatch"))));
            Ok(Method(rt2, "Delete"));
            Ok(Method(rt2, "Close"));

            // Negative boundaries: transactional table-type Delete and nested depth-2 dynaset Delete remain refused.
            Ok(Method(ws, "BeginTrans"));
            DispatchObject rtTxn = Recover<DispatchObject>(Ok(Method(db2, "OpenRecordset", "TMix", 1)));
            Ok(Put(rtTxn, "Index", "PK_TMix"));
            Ok(Method(rtTxn, "Seek", "=", 3));
            Failure txnTblFail = Fail(Method(rtTxn, "Delete"));
            Assert.Contains("NotModelled.Edit.ComplexRowDelete", txnTblFail.Description, StringComparison.Ordinal);
            Ok(Method(rtTxn, "Close"));

            DispatchObject rdD2 = Recover<DispatchObject>(Ok(Method(db2, "OpenRecordset", "SELECT * FROM TMix WHERE ID = 3", 2)));
            Ok(Method(ws, "BeginTrans"));
            Failure d2Fail = Fail(Method(rdD2, "Delete"));
            Assert.Contains("NotModelled.Edit.ComplexRowDelete", d2Fail.Description, StringComparison.Ordinal);
            Ok(Method(ws, "Rollback"));
            Ok(Method(rdD2, "Close"));
            Ok(Method(ws, "Rollback"));
        }
        finally
        {
            Ok(Method(db2, "Close"));
        }

        // Steps 379-397: SQL DELETE single, multi, and unfiltered TAll.
        DatabaseObject db3 = Recover<DatabaseObject>(Ok(Method(ws, "OpenDatabase", path, false, false)));
        try
        {
            Ok(Method(db3, "Execute", "DELETE FROM TMix WHERE ID = 3", 128));
            Assert.Equal(1, Int32Value(Ok(Get(db3, "RecordsAffected"))));
            Ok(Method(db3, "Execute", "DELETE FROM TMix WHERE ID IN (4, 5)", 0));
            Assert.Equal(2, Int32Value(Ok(Get(db3, "RecordsAffected"))));
            Ok(Method(db3, "Execute", "DELETE FROM TAll", 0));
            Assert.Equal(2, Int32Value(Ok(Get(db3, "RecordsAffected"))));
            Ok(Method(db3, "Execute", "DELETE FROM TAll", 128));
            Assert.Equal(0, Int32Value(Ok(Get(db3, "RecordsAffected"))));
        }
        finally
        {
            Ok(Method(db3, "Close"));
        }

        // Steps 401-422: Verify surviving row 6 (scalar, MVF text, MVF long, Attachment) and TAll empty.
        DatabaseObject dbr = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", path, false, true)));
        try
        {
            DispatchObject q1 = Recover<DispatchObject>(Ok(Method(dbr, "OpenRecordset", "SELECT ID, Title, Notes FROM TMix ORDER BY ID", 4)));
            Assert.Equal(6, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(q1, "Fields"))), "ID"), "Value"))));
            Assert.Equal("r6", NullableText(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(q1, "Fields"))), "Title"), "Value"))));
            Assert.Equal("n6v2", NullableText(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(q1, "Fields"))), "Notes"), "Value"))));
            Ok(Method(q1, "MoveNext"));
            Assert.True(BoolValue(Ok(Get(q1, "EOF"))));
            Ok(Method(q1, "Close"));

            DispatchObject q1a = Recover<DispatchObject>(Ok(Method(dbr, "OpenRecordset", "SELECT COUNT(*) AS C FROM TAll", 4)));
            Assert.Equal(0, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(q1a, "Fields"))), "C"), "Value"))));
            Ok(Method(q1a, "Close"));

            DispatchObject q2 = Recover<DispatchObject>(Ok(Method(dbr, "OpenRecordset", "SELECT ID, Tags.Value AS TagVal FROM TMix ORDER BY ID, Tags.Value", 4)));
            List<string> survivingTags = [];
            while (!BoolValue(Ok(Get(q2, "EOF"))))
            {
                survivingTags.Add(NullableText(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(q2, "Fields"))), "TagVal"), "Value")))!);
                Ok(Method(q2, "MoveNext"));
            }
            Assert.Equal(["t6a", "t6b"], survivingTags);
            Ok(Method(q2, "Close"));

            DispatchObject q4 = Recover<DispatchObject>(Ok(Method(dbr, "OpenRecordset", "SELECT ID, Docs.FileName AS FName FROM TMix ORDER BY ID, Docs.FileName", 4)));
            Assert.Equal("att2.bin", NullableText(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(q4, "Fields"))), "FName"), "Value"))));
            Ok(Method(q4, "Close"));
        }
        finally
        {
            Ok(Method(dbr, "Close"));
        }

        // Also verify autocommit depth-0 SelectRecordset.Delete on surviving row 6.
        DatabaseObject db5 = Recover<DatabaseObject>(Ok(Method(ws, "OpenDatabase", path, false, false)));
        try
        {
            DispatchObject rd5 = Recover<DispatchObject>(Ok(Method(db5, "OpenRecordset", "SELECT * FROM TMix WHERE ID = 6", 2)));
            Ok(Method(rd5, "Delete"));
            Ok(Method(rd5, "Close"));

            DispatchObject qEmpty = Recover<DispatchObject>(Ok(Method(db5, "OpenRecordset", "SELECT COUNT(*) AS C FROM TMix", 4)));
            Assert.Equal(0, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(qEmpty, "Fields"))), "C"), "Value"))));
            Ok(Method(qEmpty, "Close"));
        }
        finally
        {
            Ok(Method(db5, "Close"));
        }
    }

    // =========================================================================
    // 4. DBEngine.SetOption(dbMaxBufferSize = 8, kb) -> dynamic PageCache.FrameCount
    // =========================================================================

    [Fact]
    public void SetOption_dbMaxBufferSize_dynamically_configures_PageCache_FrameCount_on_opened_DAO_sessions()
    {
        // evidence/r-q51-codecs-props-compact/setoption-matrix-accdb, setoption-matrix-mdb.
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        string path = TempPath(".accdb");
        try
        {
            // Default: 16,384 frames (64 MiB demand-allocated slabs).
            Assert.Equal(16_384, eng.Engine.CacheFrames);
            DatabaseObject dbDefault = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, DbLangGeneral, DbVersion120)));
            Assert.Equal(16_384, dbDefault.Session.Cache.FrameCount);
            Ok(Method(dbDefault, "Close"));

            // Positive KiB (1024 KiB -> 256 frames).
            Ok(Method(eng, "SetOption", 8, 1024));
            Assert.Equal(1024, eng.Engine.MaxBufferSizeKb);
            Assert.Equal(256, eng.Engine.CacheFrames);
            DatabaseObject db1024 = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", path, false, false)));
            Assert.Equal(256, db1024.Session.Cache.FrameCount);
            Ok(Method(db1024, "Close"));

            // Numeric BSTR ("2048" -> 512 frames).
            Ok(Method(eng, "SetOption", 8, "2048"));
            Assert.Equal(512, eng.Engine.CacheFrames);
            DatabaseObject db2048 = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", path, false, true)));
            Assert.Equal(512, db2048.Session.Cache.FrameCount);
            Ok(Method(db2048, "Close"));

            // Lower clamp (< 256 KiB -> 64 frames).
            Ok(Method(eng, "SetOption", 8, 100));
            Assert.Equal(64, eng.Engine.CacheFrames);
            DatabaseObject dbMin = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", path, false, true)));
            Assert.Equal(64, dbMin.Session.Cache.FrameCount);
            Ok(Method(dbMin, "Close"));

            // Mid-high setting (1,000,000 KiB = 250,000 frames on 64-bit, clamped to 131,072 on 32-bit; A-04 §6.6 P5).
            int expectedAt1GB = Environment.Is64BitProcess ? 250_000 : 131_072;
            Ok(Method(eng, "SetOption", 8, 1_000_000));
            Assert.Equal(expectedAt1GB, eng.Engine.CacheFrames);
            DatabaseObject db1GB = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", path, false, true)));
            Assert.Equal(expectedAt1GB, db1GB.Session.Cache.FrameCount);
            Ok(Method(db1GB, "Close"));

            // Upper clamp (> 4 GiB = 4,194,304 KiB -> 1,048,576 frames on 64-bit; > 512 MiB -> 131,072 on 32-bit; A-04 §6.6 P5).
            int expectedMaxFrames = Environment.Is64BitProcess ? 1_048_576 : 131_072;
            Ok(Method(eng, "SetOption", 8, 5_000_000));
            Assert.Equal(expectedMaxFrames, eng.Engine.CacheFrames);
            DatabaseObject dbMax = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", path, false, true)));
            Assert.Equal(expectedMaxFrames, dbMax.Session.Cache.FrameCount);
            Ok(Method(dbMax, "Close"));

            // Invalid values still fail 3421 without altering the configured buffer cap.
            Failure nullFail = Fail(Method(eng, "SetOption", 8, DbNull()));
            Assert.Equal(unchecked((int)0x800A0D5D), nullFail.Scode); // 3421
            Failure badFail = Fail(Method(eng, "SetOption", 8, "bad"));
            Assert.Equal(unchecked((int)0x800A0D5D), badFail.Scode); // 3421
            Assert.Equal(expectedMaxFrames, eng.Engine.CacheFrames);

            // Reset to default via 0, negative, or VT_EMPTY.
            Ok(Method(eng, "SetOption", 8, 0));
            Assert.Equal(0, eng.Engine.MaxBufferSizeKb);
            Assert.Equal(16_384, eng.Engine.CacheFrames);
            DatabaseObject dbReset = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", path, false, true)));
            Assert.Equal(16_384, dbReset.Session.Cache.FrameCount);
            Ok(Method(dbReset, "Close"));

            Ok(Method(eng, "SetOption", 8, 512));
            Assert.Equal(128, eng.Engine.CacheFrames);
            Ok(Method(eng, "SetOption", 8, -1));
            Assert.Equal(16_384, eng.Engine.CacheFrames);

            Ok(Method(eng, "SetOption", 8, 512));
            Ok(Method(eng, "SetOption", 8, Empty())); // VT_EMPTY -> 0
            Assert.Equal(16_384, eng.Engine.CacheFrames);
        }
        finally
        {
            Ok(Method(eng, "SetOption", 8, 0));
        }
    }

    // =========================================================================
    // Helpers: ADO schema readers, OLE DB schema readers, evidence extractor
    // =========================================================================

    private static string? NullableText(CallResult r)
    {
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        if ((VarType)v.Vt == VarType.Null)
        {
            r.ReleaseUntaken();
            return null;
        }
        Assert.Equal(VarType.Bstr, (VarType)v.Vt);
        string s = new(Bstrs.Chars(v.Pointer));
        r.ReleaseUntaken();
        return s;
    }

    private static long? NullableNumber(CallResult r)
    {
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        VarType vt = (VarType)v.Vt;
        long? val = vt switch
        {
            VarType.Null => null,
            VarType.I2 => (short)v.Int64,
            VarType.I4 => (int)v.Int64,
            VarType.I8 => v.Int64,
            VarType.R8 => (long)BitConverter.Int64BitsToDouble(v.Int64),
            VarType.Decimal => (long)OwnedVariant.ReadDecimal(v).Low64,
            _ => throw new Xunit.Sdk.XunitException($"Unexpected numeric VarType {vt}"),
        };
        r.ReleaseUntaken();
        return val;
    }

    private bool BoolField(DispatchObject fields, string name) =>
        BoolValue(Ok(Get(Item(fields, name), "Value")));

    private List<(string Name, string Type, string? Desc)> ReadAdoTables(AdoConnectionObject cn)
    {
        var list = new List<(string, string, string?)>();
        AdoRecordsetObject rs = Recover<AdoRecordsetObject>(Ok(Method(cn, "OpenSchema", 20)));
        try
        {
            DispatchObject fields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
            while (!BoolValue(Ok(Get(rs, "EOF"))))
            {
                list.Add((
                    NullableText(Ok(Get(Item(fields, "TABLE_NAME"), "Value")))!,
                    NullableText(Ok(Get(Item(fields, "TABLE_TYPE"), "Value")))!,
                    NullableText(Ok(Get(Item(fields, "DESCRIPTION"), "Value")))));
                Ok(Method(rs, "MoveNext"));
            }
        }
        finally
        {
            Ok(Method(rs, "Close"));
        }
        return list;
    }

    private List<(string Table, string Col, int Ord, bool HasDef, string? Def, int Flags, bool Nullable, int DataType, long? CharMax, long? CharOctet, int? NumPrec, int? NumScale, int? DtPrec, string? Desc)> ReadAdoColumns(AdoConnectionObject cn)
    {
        var list = new List<(string, string, int, bool, string?, int, bool, int, long?, long?, int?, int?, int?, string?)>();
        AdoRecordsetObject rs = Recover<AdoRecordsetObject>(Ok(Method(cn, "OpenSchema", 4)));
        try
        {
            DispatchObject fields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
            while (!BoolValue(Ok(Get(rs, "EOF"))))
            {
                list.Add((
                    NullableText(Ok(Get(Item(fields, "TABLE_NAME"), "Value")))!,
                    NullableText(Ok(Get(Item(fields, "COLUMN_NAME"), "Value")))!,
                    (int)NullableNumber(Ok(Get(Item(fields, "ORDINAL_POSITION"), "Value")))!,
                    BoolField(fields, "COLUMN_HASDEFAULT"),
                    NullableText(Ok(Get(Item(fields, "COLUMN_DEFAULT"), "Value"))),
                    (int)NullableNumber(Ok(Get(Item(fields, "COLUMN_FLAGS"), "Value")))!,
                    BoolField(fields, "IS_NULLABLE"),
                    (int)NullableNumber(Ok(Get(Item(fields, "DATA_TYPE"), "Value")))!,
                    NullableNumber(Ok(Get(Item(fields, "CHARACTER_MAXIMUM_LENGTH"), "Value"))),
                    NullableNumber(Ok(Get(Item(fields, "CHARACTER_OCTET_LENGTH"), "Value"))),
                    (int?)NullableNumber(Ok(Get(Item(fields, "NUMERIC_PRECISION"), "Value"))),
                    (int?)NullableNumber(Ok(Get(Item(fields, "NUMERIC_SCALE"), "Value"))),
                    (int?)NullableNumber(Ok(Get(Item(fields, "DATETIME_PRECISION"), "Value"))),
                    NullableText(Ok(Get(Item(fields, "DESCRIPTION"), "Value")))));
                Ok(Method(rs, "MoveNext"));
            }
        }
        finally
        {
            Ok(Method(rs, "Close"));
        }
        return list;
    }

    private List<(string Table, string IxName, bool Pk, bool Unique, int Ord, string Col, int Collation, long Card)> ReadAdoIndexes(AdoConnectionObject cn)
    {
        var list = new List<(string, string, bool, bool, int, string, int, long)>();
        AdoRecordsetObject rs = Recover<AdoRecordsetObject>(Ok(Method(cn, "OpenSchema", 12)));
        try
        {
            DispatchObject fields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
            while (!BoolValue(Ok(Get(rs, "EOF"))))
            {
                list.Add((
                    NullableText(Ok(Get(Item(fields, "TABLE_NAME"), "Value")))!,
                    NullableText(Ok(Get(Item(fields, "INDEX_NAME"), "Value")))!,
                    BoolField(fields, "PRIMARY_KEY"),
                    BoolField(fields, "UNIQUE"),
                    (int)NullableNumber(Ok(Get(Item(fields, "ORDINAL_POSITION"), "Value")))!,
                    NullableText(Ok(Get(Item(fields, "COLUMN_NAME"), "Value")))!,
                    (int)NullableNumber(Ok(Get(Item(fields, "COLLATION"), "Value")))!,
                    NullableNumber(Ok(Get(Item(fields, "CARDINALITY"), "Value")))!.Value));
                Ok(Method(rs, "MoveNext"));
            }
        }
        finally
        {
            Ok(Method(rs, "Close"));
        }
        return list;
    }

    private List<(string Table, string Col, int Ord, string PkName)> ReadAdoPrimaryKeys(AdoConnectionObject cn)
    {
        var list = new List<(string, string, int, string)>();
        AdoRecordsetObject rs = Recover<AdoRecordsetObject>(Ok(Method(cn, "OpenSchema", 28)));
        try
        {
            DispatchObject fields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
            while (!BoolValue(Ok(Get(rs, "EOF"))))
            {
                list.Add((
                    NullableText(Ok(Get(Item(fields, "TABLE_NAME"), "Value")))!,
                    NullableText(Ok(Get(Item(fields, "COLUMN_NAME"), "Value")))!,
                    (int)NullableNumber(Ok(Get(Item(fields, "ORDINAL"), "Value")))!,
                    NullableText(Ok(Get(Item(fields, "PK_NAME"), "Value")))!));
                Ok(Method(rs, "MoveNext"));
            }
        }
        finally
        {
            Ok(Method(rs, "Close"));
        }
        return list;
    }

    // --- Raw OLE DB vtable helpers ---

    private static int Qi(nint unk, Guid iid, out nint ppv)
    {
        nint res = 0;
        int hr = ((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)unk)[0])(unk, &iid, &res);
        ppv = res;
        return hr;
    }

    private static uint Release(nint unk) =>
        unk == 0 ? 0 : ((delegate* unmanaged<nint, uint>)(*(nint**)unk)[2])(unk);

    private static (nint Dso, nint Session) OpenOleDbSession(string dbPath)
    {
        Guid clsid = OleDbDataSourceObject.OwnClsid;
        Guid cfIid = ComIids.IClassFactory;
        nint cf = 0;
        delegate* unmanaged<Guid*, Guid*, nint*, int> getClass = &Exports.DllGetClassObject;
        Assert.Equal(HResults.S_OK, getClass(&clsid, &cfIid, &cf));
        try
        {
            Guid initIid = OleDbIids.IDBInitialize;
            nint dso = 0;
            Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, nint, Guid*, nint*, int>)(*(nint**)cf)[3])(cf, 0, &initIid, &dso));
            Assert.Equal(HResults.S_OK, Qi(dso, OleDbIids.IDBProperties, out nint props));
            try
            {
                var initProps = stackalloc DbProp[1];
                initProps[0] = new DbProp { PropertyId = OleDbPropIds.InitDataSource, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromBstr(dbPath) };
                try
                {
                    var set = new DbPropSet { Properties = initProps, PropertyCount = 1, PropertySetGuid = OleDbPropSetGuids.DbInit };
                    Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, uint, DbPropSet*, int>)(*(nint**)props)[5])(props, 1, &set));
                }
                finally
                {
                    OleDbTaskMem.ClearVariant(&initProps[0].Value);
                }
            }
            finally
            {
                Release(props);
            }
            Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, int>)(*(nint**)dso)[3])(dso));
            Assert.Equal(HResults.S_OK, Qi(dso, OleDbIids.IDBCreateSession, out nint cs));
            try
            {
                Guid openIid = OleDbIids.IOpenRowset;
                nint session = 0;
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, nint, Guid*, nint*, int>)(*(nint**)cs)[3])(cs, 0, &openIid, &session));
                return (dso, session);
            }
            finally
            {
                Release(cs);
            }
        }
        finally
        {
            Release(cf);
        }
    }

    private static int SchemaGetRowset(nint sr, Guid schema, out nint rs)
    {
        nint r = 0;
        Guid iid = OleDbIids.IRowset;
        int hr = ((delegate* unmanaged<nint, nint, Guid*, uint, NativeVariant*, Guid*, uint, DbPropSet*, nint*, int>)(*(nint**)sr)[3])(sr, 0, &schema, 0, null, &iid, 0, null, &r);
        rs = r;
        return hr;
    }

    private static List<object?[]> ReadOleDbRowset(nint rs, (ulong Ordinal, ushort DbType)[] cols)
    {
        var results = new List<object?[]>();
        Assert.Equal(HResults.S_OK, Qi(rs, OleDbIids.IAccessor, out nint acc));
        try
        {
            const int slotStride = 560;
            var bindings = new DbBinding[cols.Length];
            for (int i = 0; i < cols.Length; i++)
            {
                ulong baseOff = (ulong)(i * slotStride);
                bindings[i] = new DbBinding
                {
                    Ordinal = cols[i].Ordinal,
                    ObStatus = baseOff,
                    ObLength = baseOff + 8,
                    ObValue = baseOff + 16,
                    MaxLen = cols[i].DbType == OleDbConstants.DBTYPE_WSTR ? 512UL : 16UL,
                    Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_LENGTH | OleDbConstants.DBPART_VALUE,
                    Type = cols[i].DbType,
                };
            }
            nuint hAcc = 0;
            fixed (DbBinding* pb = bindings)
            {
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, uint, ulong, DbBinding*, ulong, nuint*, uint*, int>)(*(nint**)acc)[4])(acc, OleDbConstants.DBACCESSOR_ROWDATA, (ulong)cols.Length, pb, 0, &hAcc, null));
            }
            try
            {
                byte[] bufArr = new byte[cols.Length * slotStride];
                fixed (byte* buf = bufArr)
                {
                    while (true)
                    {
                        ulong got = 0;
                        nuint* handles = null;
                        int hr = ((delegate* unmanaged<nint, nuint, long, long, ulong*, nuint**, int>)(*(nint**)rs)[5])(rs, 0, 0, 32, &got, &handles);
                        Assert.True(hr is HResults.S_OK or OleDbHResults.DB_S_ENDOFROWSET);
                        if (got == 0)
                        {
                            break;
                        }
                        try
                        {
                            for (ulong r = 0; r < got; r++)
                            {
                                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, nuint, nuint, byte*, int>)(*(nint**)rs)[4])(rs, handles[r], hAcc, buf));
                                var vals = new object?[cols.Length];
                                for (int i = 0; i < cols.Length; i++)
                                {
                                    int baseOff = i * slotStride;
                                    uint status = Unsafe.ReadUnaligned<uint>(buf + baseOff);
                                    if (status == OleDbConstants.DBSTATUS_S_ISNULL)
                                    {
                                        vals[i] = null;
                                        continue;
                                    }
                                    byte* valPtr = buf + baseOff + 16;
                                    vals[i] = cols[i].DbType switch
                                    {
                                        OleDbConstants.DBTYPE_WSTR => Marshal.PtrToStringUni((nint)valPtr),
                                        OleDbConstants.DBTYPE_BOOL => Unsafe.ReadUnaligned<short>(valPtr) != 0,
                                        OleDbConstants.DBTYPE_I2 => (int)Unsafe.ReadUnaligned<short>(valPtr),
                                        OleDbConstants.DBTYPE_UI2 => (int)Unsafe.ReadUnaligned<ushort>(valPtr),
                                        OleDbConstants.DBTYPE_I4 => Unsafe.ReadUnaligned<int>(valPtr),
                                        OleDbConstants.DBTYPE_UI4 => (long)Unsafe.ReadUnaligned<uint>(valPtr),
                                        OleDbConstants.DBTYPE_UI8 => (long)Unsafe.ReadUnaligned<ulong>(valPtr),
                                        _ => throw new InvalidOperationException($"Unsupported test DBTYPE {cols[i].DbType}"),
                                    };
                                }
                                results.Add(vals);
                            }
                        }
                        finally
                        {
                            Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, ulong, nuint*, uint*, uint*, uint*, int>)(*(nint**)rs)[6])(rs, got, handles, null, null, null));
                            OleDbTaskMem.CoTaskMemFree(handles);
                        }
                    }
                }
            }
            finally
            {
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, nuint, uint*, int>)(*(nint**)acc)[6])(acc, hAcc, null));
            }
        }
        finally
        {
            Release(acc);
        }
        return results;
    }

    private static List<(string Name, string Type, string? Desc)> ReadOleDbTables(nint sr)
    {
        Assert.Equal(HResults.S_OK, SchemaGetRowset(sr, OleDbSchemaGuids.Tables, out nint rs));
        try
        {
            var rows = ReadOleDbRowset(rs, [(3, OleDbConstants.DBTYPE_WSTR), (4, OleDbConstants.DBTYPE_WSTR), (6, OleDbConstants.DBTYPE_WSTR)]);
            return [.. rows.Select(r => ((string)r[0]!, (string)r[1]!, (string?)r[2]))];
        }
        finally
        {
            Release(rs);
        }
    }

    private static List<(string Table, string Col, int Ord, bool HasDef, string? Def, int Flags, bool Nullable, int DataType, long? CharMax, long? CharOctet, int? NumPrec, int? NumScale, int? DtPrec, string? Desc)> ReadOleDbColumns(nint sr)
    {
        Assert.Equal(HResults.S_OK, SchemaGetRowset(sr, OleDbSchemaGuids.Columns, out nint rs));
        try
        {
            var rows = ReadOleDbRowset(rs,
            [
                (3, OleDbConstants.DBTYPE_WSTR),  // TABLE_NAME
                (4, OleDbConstants.DBTYPE_WSTR),  // COLUMN_NAME
                (7, OleDbConstants.DBTYPE_UI4),   // ORDINAL_POSITION
                (8, OleDbConstants.DBTYPE_BOOL),  // COLUMN_HASDEFAULT
                (9, OleDbConstants.DBTYPE_WSTR),  // COLUMN_DEFAULT
                (10, OleDbConstants.DBTYPE_UI4),  // COLUMN_FLAGS
                (11, OleDbConstants.DBTYPE_BOOL), // IS_NULLABLE
                (12, OleDbConstants.DBTYPE_UI2),  // DATA_TYPE
                (14, OleDbConstants.DBTYPE_UI4),  // CHARACTER_MAXIMUM_LENGTH
                (15, OleDbConstants.DBTYPE_UI4),  // CHARACTER_OCTET_LENGTH
                (16, OleDbConstants.DBTYPE_UI2),  // NUMERIC_PRECISION
                (17, OleDbConstants.DBTYPE_I2),   // NUMERIC_SCALE
                (18, OleDbConstants.DBTYPE_UI4),  // DATETIME_PRECISION
                (19, OleDbConstants.DBTYPE_WSTR), // DESCRIPTION
            ]);
            return [.. rows.Select(r => (
                (string)r[0]!,
                (string)r[1]!,
                (int)(long)r[2]!,
                (bool)r[3]!,
                (string?)r[4],
                (int)(long)r[5]!,
                (bool)r[6]!,
                (int)r[7]!,
                (long?)r[8],
                (long?)r[9],
                (int?)r[10],
                (int?)r[11],
                r[12] is long dp ? (int?)dp : null,
                (string?)r[13]))];
        }
        finally
        {
            Release(rs);
        }
    }

    private static List<(string Table, string IxName, bool Pk, bool Unique, int Ord, string Col, int Collation, long Card)> ReadOleDbIndexes(nint sr)
    {
        Assert.Equal(HResults.S_OK, SchemaGetRowset(sr, OleDbSchemaGuids.Indexes, out nint rs));
        try
        {
            var rows = ReadOleDbRowset(rs,
            [
                (3, OleDbConstants.DBTYPE_WSTR),  // TABLE_NAME
                (6, OleDbConstants.DBTYPE_WSTR),  // INDEX_NAME
                (7, OleDbConstants.DBTYPE_BOOL),  // PRIMARY_KEY
                (8, OleDbConstants.DBTYPE_BOOL),  // UNIQUE
                (11, OleDbConstants.DBTYPE_UI4),  // ORDINAL_POSITION
                (12, OleDbConstants.DBTYPE_WSTR), // COLUMN_NAME
                (13, OleDbConstants.DBTYPE_I2),   // COLLATION
                (14, OleDbConstants.DBTYPE_UI8),  // CARDINALITY
            ]);
            return [.. rows.Select(r => (
                (string)r[0]!,
                (string)r[1]!,
                (bool)r[2]!,
                (bool)r[3]!,
                (int)(long)r[4]!,
                (string)r[5]!,
                (int)r[6]!,
                (long)r[7]!))];
        }
        finally
        {
            Release(rs);
        }
    }

    private static List<(string Table, string Col, int Ord, string PkName)> ReadOleDbPrimaryKeys(nint sr)
    {
        Assert.Equal(HResults.S_OK, SchemaGetRowset(sr, OleDbSchemaGuids.PrimaryKeys, out nint rs));
        try
        {
            var rows = ReadOleDbRowset(rs,
            [
                (3, OleDbConstants.DBTYPE_WSTR), // TABLE_NAME
                (4, OleDbConstants.DBTYPE_WSTR), // COLUMN_NAME
                (7, OleDbConstants.DBTYPE_UI4),  // ORDINAL
                (8, OleDbConstants.DBTYPE_WSTR), // PK_NAME
            ]);
            return [.. rows.Select(r => (
                (string)r[0]!,
                (string)r[1]!,
                (int)(long)r[2]!,
                (string)r[3]!))];
        }
        finally
        {
            Release(rs);
        }
    }

    private static byte[] ExtractEvidenceSnapshot(string folder, string question, string targetLabel)
    {
        string dir = Path.Combine(DeclarationGenerationTests.Root(), "evidence", folder, question);
        string recordPath = Directory.GetFiles(dir, "*.json").OrderBy(f => f, StringComparer.Ordinal).First();
        using FileStream stream = File.OpenRead(recordPath);
        using JsonDocument doc = JsonDocument.Parse(stream);
        string? currentLabel = null;
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            string kind = ev.GetProperty("event").GetString()!;
            if (kind == "files")
            {
                currentLabel = ev.GetProperty("label").GetString()!;
            }
            else if (kind == "handle"
                && string.Equals(currentLabel, targetLabel, StringComparison.Ordinal)
                && ev.TryGetProperty("op", out JsonElement op) && op.GetString() == "read"
                && ev.TryGetProperty("bytes", out JsonElement bytesEl))
            {
                byte[] bytes = Convert.FromHexString(bytesEl.GetString()!);
                if (bytes.Length >= 4096)
                {
                    return bytes;
                }
            }
        }
        throw new InvalidOperationException($"Snapshot '{targetLabel}' not found in {recordPath}.");
    }
}
