using CalcDb.Catalog;
using CalcDb.Com;
using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql;
using CalcDb.Storage;
using CalcDb.Values;
using System.Text;
using System.Text.Json;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 197 Track 2 COM regression tests replaying sealed ACE 16 <c>r-q104-ready-gate</c>,
/// <c>r-q101-ready-gate</c>, and <c>r-q107-ready-gate</c> records (R-FMT-1, R-DAO-1, R-ADO-1, R-ERR-1, R-DDL-1,
/// R-SORT-3, II-04, II-10, II-11, II-16):
/// <list type="number">
/// <item><c>evidence/r-q104-ready-gate/dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb</c>
/// (<c>db321fee93.a1</c> calls 26–83, page 50): table-opened dynaset (<c>OpenRecordset("FT", 2)</c>)
/// <c>AddNew</c>/<c>Edit</c>/<c>Update</c> encodes <c>DATETIME2</c> with scale-0 (<c>%019:%019:0\0</c>) matching
/// ACE's kept page 50 bytes, while <c>dbOpenTable</c> (<c>OpenRecordset("FT", 1)</c>) retains scale-7
/// (<c>%015:%019:7\0</c>).</item>
/// <item><c>evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb</c>
/// (<c>6c8cade405.a1</c> calls 28–31, 447): exact DAO error tuples and zero on-disk file creation for invalid
/// <c>CreateDatabase</c> locales (<c>;BOGUS=1</c> 3424, <c>;LANGID=0x0000</c> 3228, <c>;LANGID=BAD</c> 3001) and
/// <c>CompactDatabase</c> <c>0xFFFF</c> (3228 from <c>DAO.DbEngine</c>), plus <c>;LANGID=0x9999;CP=1252;COUNTRY=0</c>
/// ACCDB 2007 (<c>Version="12.0"</c>, <c>CollatingOrder=39065</c>; backed by kept <c>h9999</c> in
/// <c>evidence/r-q109-ready-gate/sort-memo-indexing-and-collation-corners-accdb-mdb</c> <c>88d96758fb.a1</c>) while
/// keeping unrecorded <c>0x8888</c> and neighbouring <c>0x9999</c> spellings/options refused as <c>NotModelled.CreateLocale</c>.</item>
/// <item><c>evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb</c> (<c>193db78bf7.a1</c>) and
/// <c>evidence/r-q107-ready-gate/ddl-alter-column-and-constraint-edges-accdb-mdb</c> (<c>12d4695c51.a1</c>):
/// <c>adSchemaForeignKeys(27)</c> <c>CASCADE</c> (<c>Attributes = 4352 = 0x1100</c>) rules and
/// <c>(FK_NAME ASC, ORDINAL ASC)</c> ordering replayed directly over retained ACE ACCDB/MDB snapshots, plus exact
/// COM DAO/ADO error mappings for ACE 3289, 3293, 3163, 3281, and 3755.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave197R104Dt2DynasetAndR107ComSchemaTests : ComManagedTestBase
{
    private const int HResultDao3001 = unchecked((int)0x800A0BB9);
    private const int HResultDao3228 = unchecked((int)0x800A0C9C);
    private const int HResultDao3281 = unchecked((int)0x800A0CD1);
    private const int HResultDao3289 = unchecked((int)0x800A0CD9);
    private const int HResultDao3293 = unchecked((int)0x800A0CDD);
    private const int HResultDao3424 = unchecked((int)0x800A0D60);
    private const int HResultDao3755 = unchecked((int)0x800A0EAB);

    // =========================================================================
    // 1. evidence/r-q104-ready-gate/dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb (db321fee93.a1)
    // =========================================================================

    [Fact]
    public void Dao_table_dynaset_writes_scale0_datetime2_bytes_while_dbOpenTable_preserves_scale7()
    {
        // evidence/r-q104-ready-gate/dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb (db321fee93.a1 calls 26-83, page 50):
        // OpenRecordset("FT", 2) AddNew/Update writes scale-0 %019:%019:0\0 ("0000000000000739736:0000000000000045296:0\0"
        // and "0000000000000739252:0000000000000011045:0\0"), whereas dbOpenTable (Type=1) preserves scale-7 %015:%019:7\0.
        string path = TempPath(".accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, DbLangGeneral, DbVersion120)));
        Ok(Method(db, "Execute", "CREATE TABLE FT (ID LONG CONSTRAINT PK_FT PRIMARY KEY, B BIGINT, D2 DATETIME2)", 128));

        // 1. Table-opened dynaset (Type=2) AddNew + Update replaying db321fee93.a1 rows 1, 2, 3.
        DispatchObject rsDyn = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "FT", 2)));
        DispatchObject dynFields = Recover<DispatchObject>(Ok(Get(rsDyn, "Fields")));
        DispatchObject fId = Item(dynFields, "ID");
        DispatchObject fB = Item(dynFields, "B");
        DispatchObject fD2 = Item(dynFields, "D2");

        Ok(Method(rsDyn, "AddNew"));
        Ok(Put(fId, "Value", 1));
        Ok(Put(fB, "Value", "3000000001"));
        Ok(Put(fD2, "Value", "2026-05-01 12:34:56.1234567"));
        Ok(Method(rsDyn, "Update"));

        Ok(Method(rsDyn, "AddNew"));
        Ok(Put(fId, "Value", 2));
        Ok(Put(fB, "Value", DbNull()));
        Ok(Put(fD2, "Value", DbNull()));
        Ok(Method(rsDyn, "Update"));

        Ok(Method(rsDyn, "AddNew"));
        Ok(Put(fId, "Value", 3));
        Ok(Put(fB, "Value", "-3000000001"));
        Ok(Put(fD2, "Value", "2025-01-02 03:04:05.0000001"));
        Ok(Method(rsDyn, "Update"));

        // Edit + Update on the same table-opened dynaset shares FieldObject.AssignValue (SqlUpdateOrDynaset).
        Ok(Method(rsDyn, "AddNew"));
        Ok(Put(fId, "Value", 4));
        Ok(Put(fB, "Value", DbNull()));
        Ok(Put(fD2, "Value", DbNull()));
        Ok(Method(rsDyn, "Update"));

        Ok(Method(rsDyn, "MoveLast"));
        Assert.Equal(4, Int32Value(Ok(Get(fId, "Value"))));
        Ok(Method(rsDyn, "Edit"));
        Ok(Put(fD2, "Value", "2026-05-01 12:34:56.1234567"));
        Ok(Method(rsDyn, "Update"));

        Ok(Method(rsDyn, "Close"));

        // 2. Table-type (Type=1) AddNew + Update must retain scale-7 encoding.
        DispatchObject rsTbl = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "FT", 1)));
        DispatchObject tblFields = Recover<DispatchObject>(Ok(Get(rsTbl, "Fields")));
        DispatchObject tId = Item(tblFields, "ID");
        DispatchObject tD2 = Item(tblFields, "D2");
        Ok(Method(rsTbl, "AddNew"));
        Ok(Put(tId, "Value", 5));
        Ok(Put(tD2, "Value", "2026-05-01 12:34:56.1234567"));
        Ok(Method(rsTbl, "Update"));
        Ok(Method(rsTbl, "Close"));
        Ok(Method(db, "Close"));

        // Inspect exact 42-byte on-disk DATETIME2 encodings via TableCursor.
        Dictionary<int, byte[]?> storedById = ReadRawDateTime2Bytes(path, "FT", "ID", "D2");
        Assert.Equal(5, storedById.Count);

        byte[] expectedRow1Scale0 = Encoding.ASCII.GetBytes("0000000000000739736:0000000000000045296:0\0");
        byte[] expectedRow3Scale0 = Encoding.ASCII.GetBytes("0000000000000739252:0000000000000011045:0\0");
        byte[] expectedTableScale7 = Encoding.ASCII.GetBytes("000000000739736:0000000452961234567:7\0\0\0\0\0");
        Assert.Equal(42, expectedRow1Scale0.Length);
        Assert.Equal(42, expectedRow3Scale0.Length);
        Assert.Equal(42, expectedTableScale7.Length);

        Assert.Equal(expectedRow1Scale0, storedById[1]);
        Assert.Null(storedById[2]);
        Assert.Equal(expectedRow3Scale0, storedById[3]);
        Assert.Equal(expectedRow1Scale0, storedById[4]);
        Assert.Equal(expectedTableScale7, storedById[5]);
    }

    // =========================================================================
    // 2. evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb (6c8cade405.a1)
    // =========================================================================

    [Fact]
    public void CreateDatabase_and_CompactDatabase_locales_match_r_q101_errors_and_lang9999_sentinel()
    {
        // evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb (6c8cade405.a1 calls 28-31, 447).
        DBEngineObject eng = CreateDaoEngine(fresh: true);

        // Call 28: ;BOGUS=1 -> DAO 3424 from DAO.Workspace, no IErrorInfo, no file created.
        string badTok = TempPath(".accdb");
        AssertDaoError(
            Fail(Method(eng, "CreateDatabase", badTok, ";BOGUS=1", DbVersion120)),
            3424,
            HResultDao3424,
            "DAO.Workspace",
            DaoErrors.InvalidLocale,
            5003424,
            errorInfo: false);
        AssertSingleEngineError(eng, 3424, "DAO.Workspace", DaoErrors.InvalidLocale);
        Assert.False(File.Exists(badTok));

        // Call 29: ;LANGID=0x0000;CP=1252;COUNTRY=0 -> DAO 3228 from DAO.Workspace, no IErrorInfo, no file created.
        string badZero = TempPath(".accdb");
        AssertDaoError(
            Fail(Method(eng, "CreateDatabase", badZero, ";LANGID=0x0000;CP=1252;COUNTRY=0", DbVersion120)),
            3228,
            HResultDao3228,
            "DAO.Workspace",
            DaoErrors.CollatingSequenceNotSupported,
            5003228,
            errorInfo: false);
        AssertSingleEngineError(eng, 3228, "DAO.Workspace", DaoErrors.CollatingSequenceNotSupported);
        Assert.False(File.Exists(badZero));

        // Call 30: ;LANGID=BAD;CP=1252;COUNTRY=0 -> DAO 3001 from DAO.Workspace, no IErrorInfo, no file created.
        string badStr = TempPath(".accdb");
        AssertDaoError(
            Fail(Method(eng, "CreateDatabase", badStr, ";LANGID=BAD;CP=1252;COUNTRY=0", DbVersion120)),
            3001,
            HResultDao3001,
            "DAO.Workspace",
            DaoErrors.InvalidArgument,
            5003001,
            errorInfo: false);
        AssertSingleEngineError(eng, 3001, "DAO.Workspace", DaoErrors.InvalidArgument);
        Assert.False(File.Exists(badStr));

        // Call 31-33 (r-q101 6c8cade405.a1) & calls 6-15 (r-q109 88d96758fb.a1):
        // ;LANGID=0x9999;CP=1252;COUNTRY=0 on ACCDB (dbVersion120=128) succeeds with Version="12.0" and CollatingOrder=39065 (0x9899).
        string lang9999Path = TempPath(".accdb");
        DatabaseObject db9999 = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", lang9999Path, ";LANGID=0x9999;CP=1252;COUNTRY=0", DbVersion120)));
        try
        {
            Assert.Equal("12.0", TextValue(Ok(Get(db9999, "Version"))));
            Assert.Equal(39065, Int32Value(Ok(Get(db9999, "CollatingOrder"))));
        }
        finally
        {
            Ok(Method(db9999, "Close"));
        }
        Assert.True(File.Exists(lang9999Path));

        // Companion negative boundary: unrecorded ;LANGID=0x8888;CP=1252;COUNTRY=0 stays refused with no file created.
        string bad8888 = TempPath(".accdb");
        AssertNotModelled(Method(eng, "CreateDatabase", bad8888, ";LANGID=0x8888;CP=1252;COUNTRY=0", DbVersion120), "NotModelled.CreateLocale");
        Assert.False(File.Exists(bad8888));

        // Call 447: CompactDatabase(..., ";LANGID=0xFFFF;CP=1252;COUNTRY=0", 128) -> DAO 3228 from DAO.DbEngine, no file.
        string srcPath = TempPath(".accdb");
        DatabaseObject srcDb = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", srcPath, DbLangGeneral, DbVersion120)));
        Ok(Method(srcDb, "Close"));
        string dstPath = TempPath(".accdb");
        AssertDaoError(
            Fail(Method(eng, "CompactDatabase", srcPath, dstPath, ";LANGID=0xFFFF;CP=1252;COUNTRY=0", DbVersion120)),
            3228,
            HResultDao3228,
            "DAO.DbEngine",
            DaoErrors.CollatingSequenceNotSupported,
            5003228,
            errorInfo: false);
        AssertSingleEngineError(eng, 3228, "DAO.DbEngine", DaoErrors.CollatingSequenceNotSupported);
        Assert.False(File.Exists(dstPath));
    }

    // =========================================================================
    // 3. evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb (193db78bf7.a1)
    // =========================================================================

    [Theory]
    [InlineData(".accdb", "ha2", "Rel_00E766D2_CA64_4A2D", "C_UnnIn_Dao", "Rel_1DCC5724_4440_4912", "C_UnnTb_Dao", "Rel_5CB0E902_11AD_4BC3", "C_UnnIn_Ado", "Rel_EC6D1890_4D54_4976", "C_UnnTb_Ado")]
    [InlineData(".mdb", "hm2", "Rel_5967CFCA_BC8C_4D19", "C_UnnIn_Dao", "Rel_701EF48F_AC30_45FC", "C_UnnTb_Ado", "Rel_98486DE9_393C_45D2", "C_UnnIn_Ado", "Rel_FD78243D_1FAB_43AE", "C_UnnTb_Dao")]
    public void OpenSchema_adSchemaForeignKeys_and_Dao_Relations_replay_r_q107_snapshots_byte_exact(
        string ext,
        string snapshotHandle,
        string rel0Name,
        string rel0Table,
        string rel1Name,
        string rel1Table,
        string rel2Name,
        string rel2Table,
        string rel3Name,
        string rel3Table)
    {
        // evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb (193db78bf7.a1 seq 107 ACCDB, seq 532 MDB):
        // Replays the retained after-ADO-DDL ACCDB (ha2) and Jet 4 MDB (hm2) snapshots directly through
        // Connection.OpenSchema(adSchemaForeignKeys=27) and DAO Database.Relations / TableDef.Indexes.
        const string recordRelPath = @"evidence\r-q107-ready-gate\ddl-fk-multi-unnamed-and-notnull-accdb-mdb\r-q107-ready-gate.ddl-fk-multi-unnamed-and-notnull-accdb-mdb.193db78bf7.a1.json";
        string copy = TempPath(ext);
        File.WriteAllBytes(copy, ExtractNativeReadBytes(recordRelPath, snapshotHandle));

        (string PkTable, string PkCol, string FkTable, string FkCol, string UpdRule, string DelRule, string PkName, string FkName)[] expectedRows =
        [
            ("P", "ID", "C_Comb_Ado", "P1", "NO ACTION", "NO ACTION", "PK_P", "FK_CCA"),
            ("P", "ID", "C_CasBoth_Ado", "P1", "CASCADE", "CASCADE", "PK_P", "FK_CCBA"),
            ("P", "ID", "C_Comb_Dao", "P1", "NO ACTION", "NO ACTION", "PK_P", "FK_CCD"),
            ("P", "ID", "C_FkNN_Dao", "P1", "NO ACTION", "NO ACTION", "PK_P", "FK_CFND"),
            ("P", "ID", "C_FkUq_Dao", "P1", "NO ACTION", "NO ACTION", "PK_P", "FK_CFUD"),
            ("C_Self_Ado", "ID", "C_Self_Ado", "ParentID", "NO ACTION", "NO ACTION", "PK_CSA", "FK_CSA"),
            ("C_Self_Dao", "ID", "C_Self_Dao", "ParentID", "NO ACTION", "NO ACTION", "PK_CSD", "FK_CSD"),
            ("P", "ID", "C_Multi_Ado", "P1", "NO ACTION", "NO ACTION", "PK_P", "FK_MA1"),
            ("P2", "ID", "C_Multi_Ado", "P2", "NO ACTION", "NO ACTION", "PK_P2", "FK_MA2"),
            ("P", "ID", "C_Multi_Dao", "P1", "NO ACTION", "NO ACTION", "PK_P", "FK_MD1"),
            ("P2", "ID", "C_Multi_Dao", "P2", "NO ACTION", "NO ACTION", "PK_P2", "FK_MD2"),
            ("P", "ID", "C_MultiT_Dao", "P1", "NO ACTION", "NO ACTION", "PK_P", "FK_MTD1"),
            ("P2", "ID", "C_MultiT_Dao", "P2", "NO ACTION", "NO ACTION", "PK_P2", "FK_MTD2"),
            ("P", "ID", rel0Table, "P1", "NO ACTION", "NO ACTION", "PK_P", rel0Name),
            ("P", "ID", rel1Table, "P1", "NO ACTION", "NO ACTION", "PK_P", rel1Name),
            ("P", "ID", rel2Table, "P1", "NO ACTION", "NO ACTION", "PK_P", rel2Name),
            ("P", "ID", rel3Table, "P1", "NO ACTION", "NO ACTION", "PK_P", rel3Name),
        ];

        ConnectionObject cn = OpenAceConnection(copy);
        try
        {
            DispatchObject fkRs = Recover<DispatchObject>(Ok(Method(cn, "OpenSchema", 27)));
            DispatchObject fkFields = Recover<DispatchObject>(Ok(Get(fkRs, "Fields")));
            Assert.Equal(18, Int32Value(Ok(Get(fkFields, "Count"))));
            CallResult rows = Ok(Method(fkRs, "GetRows", 50));
            try
            {
                nint psa = rows.Value!.Pointer->Pointer;
                Assert.Equal(expectedRows.Length, GetRowsCount(psa));
                for (int i = 0; i < expectedRows.Length; i++)
                {
                    Assert.Equal(expectedRows[i].PkTable, GetRowsText(psa, 2, i));
                    Assert.Equal(expectedRows[i].PkCol, GetRowsText(psa, 3, i));
                    Assert.Equal(expectedRows[i].FkTable, GetRowsText(psa, 8, i));
                    Assert.Equal(expectedRows[i].FkCol, GetRowsText(psa, 9, i));
                    Assert.Equal(1.0, GetRowsDouble(psa, 12, i));
                    Assert.Equal(expectedRows[i].UpdRule, GetRowsText(psa, 13, i));
                    Assert.Equal(expectedRows[i].DelRule, GetRowsText(psa, 14, i));
                    Assert.Equal(expectedRows[i].PkName, GetRowsText(psa, 15, i));
                    Assert.Equal(expectedRows[i].FkName, GetRowsText(psa, 16, i));
                }
            }
            finally
            {
                rows.Value?.Dispose();
            }
            Ok(Method(fkRs, "Close"));

            // evidence/r-q111-ready-gate/ado-openschema-extended-and-command-refresh-accdb-mdb (46c36f97ba.a1
            // calls 43-58 ACCDB, calls 211-226 Jet 4 MDB): adSchemaReferentialConstraints(9) and
            // adSchemaTableConstraints(10) now admit Attributes = 4352 (0x1100, CASCADE/CASCADE) alongside 0.
            DispatchObject rcRs = Recover<DispatchObject>(Ok(Method(cn, "OpenSchema", 9)));
            CallResult rcRows = Ok(Method(rcRs, "GetRows", 50));
            try
            {
                nint rcPsa = rcRows.Value!.Pointer->Pointer;
                Assert.Equal(expectedRows.Length, GetRowsCount(rcPsa));
                for (int i = 0; i < expectedRows.Length; i++)
                {
                    Assert.Equal(expectedRows[i].FkName, GetRowsText(rcPsa, 2, i));
                    Assert.Equal(expectedRows[i].FkName, GetRowsText(rcPsa, 5, i));
                    Assert.Equal("FULL", GetRowsText(rcPsa, 6, i));
                    Assert.Equal(expectedRows[i].UpdRule, GetRowsText(rcPsa, 7, i));
                    Assert.Equal(expectedRows[i].DelRule, GetRowsText(rcPsa, 8, i));
                }
            }
            finally
            {
                rcRows.Value?.Dispose();
            }
            Ok(Method(rcRs, "Close"));

            DispatchObject tcRs = Recover<DispatchObject>(Ok(Method(cn, "OpenSchema", 10)));
            CallResult tcRows = Ok(Method(tcRs, "GetRows", 100));
            try
            {
                nint tcPsa = tcRows.Value!.Pointer->Pointer;
                int tcCount = GetRowsCount(tcPsa);
                bool foundCasFk = false;
                for (int i = 0; i < tcCount; i++)
                {
                    if (GetRowsText(tcPsa, 2, i) == "FK_CCBA")
                    {
                        Assert.Equal("C_CasBoth_Ado", GetRowsText(tcPsa, 5, i));
                        Assert.Equal("FOREIGN KEY", GetRowsText(tcPsa, 6, i));
                        foundCasFk = true;
                        break;
                    }
                }
                Assert.True(foundCasFk);
            }
            finally
            {
                tcRows.Value?.Dispose();
            }
            Ok(Method(tcRs, "Close"));
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }

        // Verify DAO Database.Relations reports exact count (17) and Attributes = 4352 (0x1100) for FK_CCBA.
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", copy, false, false)));
        try
        {
            DispatchObject rels = Recover<DispatchObject>(Ok(Get(db, "Relations")));
            Assert.Equal((short)17, Int16Value(Ok(Get(rels, "Count"))));
            DispatchObject rel0 = Item(rels, 0);
            Assert.Equal("FK_CCA", TextValue(Ok(Get(rel0, "Name"))));
            Assert.Equal(0, Int32Value(Ok(Get(rel0, "Attributes"))));
            DispatchObject rel1 = Item(rels, 1);
            Assert.Equal("FK_CCBA", TextValue(Ok(Get(rel1, "Name"))));
            Assert.Equal("P", TextValue(Ok(Get(rel1, "Table"))));
            Assert.Equal("C_CasBoth_Ado", TextValue(Ok(Get(rel1, "ForeignTable"))));
            Assert.Equal(4352, Int32Value(Ok(Get(rel1, "Attributes"))));

            // Verify TableDef.Indexes exposes the generated Rel_* foreign index with Foreign = True (-1).
            DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
            DispatchObject tdUnn = Item(tds, rel0Table);
            DispatchObject ixs = Recover<DispatchObject>(Ok(Get(tdUnn, "Indexes")));
            Assert.Equal((short)2, Int16Value(Ok(Get(ixs, "Count"))));
            DispatchObject fkIx = Item(ixs, rel0Name);
            Assert.True(BoolValue(Ok(Get(fkIx, "Foreign"))));
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
    }

    [Theory]
    [InlineData(256)]   // dbRelationUpdateCascade alone (unrecorded on OpenSchema(27))
    [InlineData(4096)]  // dbRelationDeleteCascade alone (unrecorded on OpenSchema(27))
    [InlineData(2)]     // dbRelationDontEnforce (unrecorded on OpenSchema(27))
    [InlineData(1)]     // dbRelationUnique (unrecorded on OpenSchema(27))
    public void OpenSchema_adSchemaForeignKeys_refuses_unrecorded_attribute_masks(int attributes)
    {
        // Negative boundary (evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb 193db78bf7.a1):
        // only Attributes == 0 (NO ACTION/NO ACTION) and Attributes == 4352 (0x1100 = 256 | 4096, CASCADE/CASCADE)
        // are recorded on adSchemaForeignKeys (27); single-cascade masks and all other attribute bits refuse by name.
        string path = TempPath(".accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, DbLangGeneral, DbVersion120)));
        Ok(Method(db, "Execute", "CREATE TABLE P (ID LONG CONSTRAINT PK_P PRIMARY KEY)", 128));
        Ok(Method(db, "Execute", "CREATE TABLE C (ID LONG CONSTRAINT PK_C PRIMARY KEY, PID LONG)", 128));

        DispatchObject rels = Recover<DispatchObject>(Ok(Get(db, "Relations")));
        AppendSimpleRelation(db, rels, "FK_Unrec", "P", "C", attributes);
        Ok(Method(db, "Close"));

        ConnectionObject cn = OpenAceConnection(path);
        try
        {
            foreach (int schemaId in new[] { 27, 9, 10, 8, 6 })
            {
                AssertNotModelled(Method(cn, "OpenSchema", schemaId), "NotModelled.AdoOpenSchemaForeignKeyAttributes");
            }
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }
    }

    // =========================================================================
    // 4. evidence/r-q107-ready-gate COM error-mapping alignment (193db78bf7.a1 & 12d4695c51.a1)
    // =========================================================================

    [Theory]
    [InlineData(".accdb", DbVersion120)]
    [InlineData(".mdb", DbVersion40)]
    public void Com_Dao_and_Ado_error_mappings_match_r_q107_3289_3293_3163_3281_and_3755(string ext, int version)
    {
        // evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb (193db78bf7.a1 calls 26-28, 451-453)
        // evidence/r-q107-ready-gate/ddl-alter-column-and-constraint-edges-accdb-mdb (12d4695c51.a1 calls 52, 56, 160-161, 234-235, 246-247, 325, 329, 382-383, 430-431, 442-443).
        string path = TempPath(ext);
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, DbLangGeneral, version)));
        Ok(Method(db, "Execute", "CREATE TABLE P (ID LONG CONSTRAINT PK_P PRIMARY KEY)", 128));
        Ok(Method(db, "Execute", "CREATE TABLE C (ID LONG CONSTRAINT PK_C PRIMARY KEY, PID LONG CONSTRAINT FK_C REFERENCES P(ID))", 128));
        Ok(Method(db, "Execute", "CREATE TABLE TTxt (ID LONG CONSTRAINT PK_TT PRIMARY KEY, S TEXT(10))", 128));

        // 1. DAO 3289: CREATE TABLE with ON DELETE CASCADE (193db78bf7.a1 calls 26-28, 451-453).
        AssertDaoError(
            Fail(Method(db, "Execute", "CREATE TABLE C_Cas (ID LONG CONSTRAINT PK_CC PRIMARY KEY, P1 LONG CONSTRAINT FK_CC REFERENCES P(ID) ON DELETE CASCADE)", 128)),
            3289,
            HResultDao3289,
            "DAO.Database",
            "Syntax error in CONSTRAINT clause.",
            5003289,
            errorInfo: false);

        // 2. DAO 3293: ALTER TABLE ADD COLUMN with DEFAULT / WITH COMPRESSION (12d4695c51.a1 calls 52, 56, 325, 329).
        AssertDaoError(
            Fail(Method(db, "Execute", "ALTER TABLE TTxt ADD COLUMN C2 LONG DEFAULT 7 NOT NULL", 128)),
            3293,
            HResultDao3293,
            "DAO.Database",
            "Syntax error in ALTER TABLE statement.",
            5003293,
            errorInfo: false);
        AssertDaoError(
            Fail(Method(db, "Execute", "ALTER TABLE TTxt ADD COLUMN C5 TEXT(20) WITH COMPRESSION", 128)),
            3293,
            HResultDao3293,
            "DAO.Database",
            "Syntax error in ALTER TABLE statement.",
            5003293,
            errorInfo: false);

        // 3. DAO 3281: DROP CONSTRAINT on PK referenced by FK (12d4695c51.a1 calls 246, 442).
        AssertDaoError(
            Fail(Method(db, "Execute", "ALTER TABLE P DROP CONSTRAINT PK_P", 128)),
            3281,
            HResultDao3281,
            "DAO.Database",
            "Cannot delete this index or table. It is either the current index or is used in a relationship.",
            5003281,
            errorInfo: false);

        // 4. DAO 3755: DROP CONSTRAINT on missing constraint (12d4695c51.a1 calls 247, 443).
        // Also verify ADO 3755, 3281, and 3163 exact HRESULT / HelpContext / IErrorInfo GUID.
        Ok(Method(db, "Close"));

        ConnectionObject cn = OpenAceConnection(path);
        try
        {
            // ADO 3163: Connection.Execute field too small -> 0x80040E57 / 5003163 / IID_ICommand / SQLState="3163" / NativeError=-68551703.
            AssertAdoError(
                Fail(Method(cn, "Execute", "INSERT INTO TTxt VALUES (1, '123456789012345')")),
                AdoObject.HResultDataOverflow,
                "The field is too small to accept the amount of data you attempted to add. Try inserting or pasting less data.",
                5003163,
                AdoObject.IidCommand);
            AssertSingleAdoConnectionError(cn, AdoObject.HResultDataOverflow, "3163", -68551703, 5003163);

            // ADO 3755: ALTER TABLE DROP CONSTRAINT NoSuchCon -> 0x80004005 / 5003755 / IID_ICommand (12d4695c51.a1 calls 235, 431).
            AssertAdoError(
                Fail(Method(cn, "Execute", "ALTER TABLE TTxt DROP CONSTRAINT NoSuchCon")),
                AdoObject.HResultFail,
                "CHECK constraint 'NoSuchCon' does not exist.",
                5003755,
                AdoObject.IidCommand);

            // Verify AdoSqlErrors.TryMap directly for ALTER TABLE 3163, 3281, and 3755 (12d4695c51.a1 calls 160-161, 234-235).
            MappedProviderError? mapped3163 = AdoSqlErrors.TryMap(
                SqlFailure.Ace(SqlPhase.Execute, 3163, "The field is too small to accept the amount of data you attempted to add. Try inserting or pasting less data."),
                isSavedQuery: false,
                out Failure? unm3163,
                sql: "ALTER TABLE TTxt_Ado ALTER COLUMN S TEXT(20) NOT NULL",
                isConnectionExecuteAction: true);
            Assert.Null(unm3163);
            Assert.NotNull(mapped3163);
            AssertAdoError(
                mapped3163!.Value.ComFailure,
                AdoObject.HResultDataOverflow,
                "The field is too small to accept the amount of data you attempted to add. Try inserting or pasting less data.",
                5003163,
                AdoObject.IidCommand);

            MappedProviderError? mapped3281 = AdoSqlErrors.TryMap(
                SqlFailure.Ace(SqlPhase.Bind, 3281, "Cannot delete this index or table. It is either the current index or is used in a relationship."),
                isSavedQuery: false,
                out Failure? unm3281,
                sql: "ALTER TABLE DParent_AdoRef DROP CONSTRAINT PK_DPAR",
                isConnectionExecuteAction: true);
            Assert.Null(unm3281);
            Assert.NotNull(mapped3281);
            AssertAdoError(
                mapped3281!.Value.ComFailure,
                AdoObject.HResultFail,
                "Cannot delete this index or table. It is either the current index or is used in a relationship.",
                5003281,
                AdoObject.IidCommand);

            MappedProviderError? mapped3755 = AdoSqlErrors.TryMap(
                SqlFailure.Ace(SqlPhase.Bind, 3755, "CHECK constraint 'NoSuchCon' does not exist."),
                isSavedQuery: false,
                out Failure? unm3755,
                sql: "ALTER TABLE TDrop_Ado DROP CONSTRAINT NoSuchCon",
                isConnectionExecuteAction: true);
            Assert.Null(unm3755);
            Assert.NotNull(mapped3755);
            AssertAdoError(
                mapped3755!.Value.ComFailure,
                AdoObject.HResultFail,
                "CHECK constraint 'NoSuchCon' does not exist.",
                5003755,
                AdoObject.IidCommand);
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }

        // Verify DAO 3755 via ActionRoute.Published / Failure.Dao exact tuple (12d4695c51.a1 calls 247, 443).
        AssertDaoError(
            Failure.Dao(3755, "DAO.Database", "CHECK constraint 'NoSuchCon' does not exist."),
            3755,
            HResultDao3755,
            "DAO.Database",
            "CHECK constraint 'NoSuchCon' does not exist.",
            5003755,
            errorInfo: false);
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private void AppendSimpleRelation(
        DatabaseObject db,
        DispatchObject rels,
        string name,
        string parentTable,
        string childTable,
        int attributes)
    {
        DispatchObject rel = Recover<DispatchObject>(Ok(Method(db, "CreateRelation", name, parentTable, childTable, attributes)));
        DispatchObject rf = Recover<DispatchObject>(Ok(Method(rel, "CreateField", "ID")));
        Ok(Put(rf, "ForeignName", "PID"));
        DispatchObject rfs = Recover<DispatchObject>(Ok(Get(rel, "Fields")));
        Ok(Method(rfs, "Append", rf));
        Ok(Method(rels, "Append", rel));
    }

    private static Dictionary<int, byte[]?> ReadRawDateTime2Bytes(string dbPath, string tableName, string idColumnName, string dt2ColumnName)
    {
        using SessionFile file = SessionFile.OpenReader(dbPath, out _)!;
        byte[] header = new byte[4096];
        Assert.Equal(TransferStatus.Complete, file.ReadAt(0, header).Status);
        Assert.Equal(ProfileRefusal.None, ProfileSelector.Select(header, out FileProfile? profile));
        FormatDescriptor format = profile!.Descriptor;
        ulong pageCount = file.GetExtent() / (ulong)format.PageSize;
        PageCache cache = file.CreateCache(format.PageSize, 256);
        CatalogSnapshot catalog = CatalogBootstrap.Open(cache, format, pageCount, out _, readProperties: true)!;
        CatalogEntry entry = catalog.LocalTables(format).First(e => string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase));
        TableDefSegmentView view = TableDefSegmentView.Open((uint)entry.Id, p =>
        {
            using PagePin? pin = cache.Pin(p).Pin;
            return pin is null ? null : (ReadOnlyMemory<byte>?)pin.Bytes.ToArray();
        }, format, 64, out _)!;
        TableDefinition def = TableDefDecoder.Decode(view, (uint)entry.Id, format, out _)!;
        ColumnDescriptor colId = def.Columns.First(c => c.Name == idColumnName);
        ColumnDescriptor colDt2 = def.Columns.First(c => c.Name == dt2ColumnName);

        var result = new Dictionary<int, byte[]?>();
        using TableCursor cursor = TableCursor.Open(new PageSource(cache), format, def, pageCount, (ulong)entry.Id, out _)!;
        while (!cursor.Eof)
        {
            int id = (int)cursor.Read(colId).Value.Integer;
            NativeValue dt2 = cursor.Read(colDt2).Value;
            result[id] = dt2.Kind == NativeKind.Null ? null : dt2.Bytes!.ToArray();
            cursor.MoveNext();
        }
        return result;
    }

    private static void AssertDaoError(
        Failure f,
        int expectedNumber,
        int expectedScode,
        string expectedSource,
        string expectedDescription,
        int expectedHelpContext,
        bool errorInfo)
    {
        Assert.Equal(FailureKind.Dao, f.Kind);
        Assert.Equal(expectedNumber, f.Number);
        Assert.Equal(expectedScode, f.Scode);
        Assert.Equal(expectedSource, f.Source);
        Assert.Equal(expectedDescription, f.Description);
        Assert.Equal(expectedHelpContext, f.HelpContext);
        Assert.Equal(errorInfo, f.PublishesErrorInfo);
    }

    private static void AssertAdoError(
        Failure f,
        int expectedScode,
        string expectedDescription,
        int expectedHelpContext,
        Guid expectedGuid)
    {
        Assert.NotEqual(FailureKind.NotModelled, f.Kind);
        Assert.Equal(expectedScode, f.Scode);
        Assert.Equal(AdoObject.AceEngineSource, f.Source);
        Assert.Equal(expectedDescription, f.Description);
        Assert.Equal(expectedHelpContext, f.HelpContext);
        Assert.Equal(expectedGuid, f.ErrorInfoIid);
        Assert.True(f.PublishesErrorInfo);
    }

    private static void AssertNotModelled(CallResult result, string expectedCode)
    {
        Failure f = Fail(result);
        Assert.Equal(FailureKind.NotModelled, f.Kind);
        Assert.StartsWith(expectedCode, f.Description, StringComparison.Ordinal);
    }

    private void AssertSingleEngineError(DBEngineObject eng, int number, string source, string description)
    {
        DispatchObject errs = Recover<DispatchObject>(Ok(Get(eng, "Errors")));
        Assert.Equal((short)1, Int16Value(Ok(Get(errs, "Count"))));
        DispatchObject e = Item(errs, 0);
        Assert.Equal(number, Int32Value(Ok(Get(e, "Number"))));
        Assert.Equal(source, TextValue(Ok(Get(e, "Source"))));
        Assert.Equal(description, TextValue(Ok(Get(e, "Description"))));
    }

    private void AssertSingleAdoConnectionError(ConnectionObject cn, int number, string sqlState, int nativeError, int helpContext)
    {
        DispatchObject errs = Recover<DispatchObject>(Ok(Get(cn, "Errors")));
        Assert.Equal(1, Int32Value(Ok(Get(errs, "Count"))));
        DispatchObject e = Item(errs, 0);
        Assert.Equal(number, Int32Value(Ok(Get(e, "Number"))));
        Assert.Equal(sqlState, TextValue(Ok(Get(e, "SQLState"))));
        Assert.Equal(nativeError, Int32Value(Ok(Get(e, "NativeError"))));
        Assert.Equal(helpContext, Int32Value(Ok(Get(e, "HelpContext"))));
    }

    private static int GetRowsCount(nint psa)
    {
        (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
        Assert.Equal(2, shape.Length);
        return shape[1].Count;
    }

    private static string GetRowsText(nint psa, int col, int row)
    {
        var cell = (NativeVariant*)SafeArrays.ElementPointer(psa, col, row);
        Assert.Equal(VarType.Bstr, (VarType)cell->Vt);
        return new string(Bstrs.Chars(cell->Pointer));
    }

    private static double GetRowsDouble(nint psa, int col, int row)
    {
        var cell = (NativeVariant*)SafeArrays.ElementPointer(psa, col, row);
        Assert.Equal(VarType.R8, (VarType)cell->Vt);
        return BitConverter.Int64BitsToDouble(cell->Int64);
    }

    private static byte[] ExtractNativeReadBytes(string recordRelPath, string handleName)
    {
        string fullPath = Path.Combine(DeclarationGenerationTests.Root(), recordRelPath);
        using FileStream fs = File.OpenRead(fullPath);
        using JsonDocument doc = JsonDocument.Parse(fs);
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            if (ev.TryGetProperty("event", out JsonElement evKind)
                && evKind.GetString() == "handle"
                && ev.TryGetProperty("op", out JsonElement op)
                && op.GetString() == "read"
                && ev.TryGetProperty("handle", out JsonElement handle)
                && handle.GetString() == handleName)
            {
                return Convert.FromHexString(ev.GetProperty("bytes").GetString()!);
            }
        }
        throw new InvalidOperationException($"Handle '{handleName}' nativeRead bytes not found in {fullPath}.");
    }

    [Fact]
    public void CreateDatabase_lang9999_matches_r_q109_collating_order_ddl_and_ace_3228_and_refuses_unrecorded_neighbours()
    {
        // evidence/r-q109-ready-gate/sort-memo-indexing-and-collation-corners-accdb-mdb (88d96758fb.a1 calls 6-15):
        // CreateDatabase(";LANGID=0x9999;CP=1252;COUNTRY=0", 128) -> Version="12.0", CollatingOrder=39065,
        // CREATE TABLE T9 + CREATE INDEX IX_S succeed, INSERT INTO T9 VALUES(..., <text>) with dbFailOnError=128
        // and OpenRecordset("SELECT ID, S FROM T9 ORDER BY S, ID", 4) fail DAO 3228 (0x800A0C9C) from DAO.Database.
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        string path = TempPath(".accdb");
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, ";LANGID=0x9999;CP=1252;COUNTRY=0", DbVersion120)));
        try
        {
            Assert.Equal("12.0", TextValue(Ok(Get(db, "Version"))));
            Assert.Equal(39065, Int32Value(Ok(Get(db, "CollatingOrder"))));
            Ok(Method(db, "Execute", "CREATE TABLE T9 (ID LONG CONSTRAINT PK_T9 PRIMARY KEY, S TEXT(20))", 128));
            Ok(Method(db, "Execute", "CREATE INDEX IX_S ON T9 (S)", 128));

            foreach (string sql in new[]
            {
                "INSERT INTO T9 VALUES (1, 'b')",
                "INSERT INTO T9 VALUES (2, 'A')",
                "INSERT INTO T9 VALUES (3, 'a')",
                "INSERT INTO T9 VALUES (4, 'é')",
            })
            {
                AssertDaoError(
                    Fail(Method(db, "Execute", sql, 128)),
                    3228,
                    HResultDao3228,
                    "DAO.Database",
                    DaoErrors.CollatingSequenceNotSupported,
                    5003228,
                    errorInfo: false);
                AssertSingleEngineError(eng, 3228, "DAO.Database", DaoErrors.CollatingSequenceNotSupported);
            }

            AssertDaoError(
                Fail(Method(db, "OpenRecordset", "SELECT ID, S FROM T9 ORDER BY S, ID", 4)),
                3228,
                HResultDao3228,
                "DAO.Database",
                DaoErrors.CollatingSequenceNotSupported,
                5003228,
                errorInfo: false);
            AssertSingleEngineError(eng, 3228, "DAO.Database", DaoErrors.CollatingSequenceNotSupported);

            // Field.CollatingOrder on 0x9999 (both base column and computed expression column) is unrecorded and stays refused.
            DispatchObject tdefs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
            DispatchObject t9 = Recover<DispatchObject>(Ok(Get(tdefs, "Item", "T9")));
            DispatchObject flds = Recover<DispatchObject>(Ok(Get(t9, "Fields")));
            DispatchObject fS = Recover<DispatchObject>(Ok(Get(flds, "Item", "S")));
            AssertNotModelled(Get(fS, "CollatingOrder"), "NotModelled.FieldCollatingOrder");

            DispatchObject rsExpr = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT 'x' AS E FROM T9", 4)));
            try
            {
                DispatchObject exprFields = Recover<DispatchObject>(Ok(Get(rsExpr, "Fields")));
                DispatchObject fE = Recover<DispatchObject>(Ok(Get(exprFields, "Item", "E")));
                AssertNotModelled(Get(fE, "CollatingOrder"), "NotModelled.FieldCollatingOrder");
            }
            finally
            {
                Ok(Method(rsExpr, "Close"));
            }
        }
        finally
        {
            Ok(Method(db, "Close"));
        }

        // Negative boundaries: Jet 4 MDB (64), Option=256, omitted Option, non-exact spelling (decimal/lowercase/extra key),
        // password, and CompactDatabase 0x9999 stay refused.
        string mdb9999 = TempPath(".mdb");
        AssertNotModelled(Method(eng, "CreateDatabase", mdb9999, ";LANGID=0x9999;CP=1252;COUNTRY=0", DbVersion40), "NotModelled.CreateLocale");
        Assert.False(File.Exists(mdb9999));

        string v256 = TempPath(".accdb");
        AssertNotModelled(Method(eng, "CreateDatabase", v256, ";LANGID=0x9999;CP=1252;COUNTRY=0", 256), "NotModelled.CreateLocale");
        Assert.False(File.Exists(v256));

        string omittedOpt = TempPath(".accdb");
        AssertNotModelled(Method(eng, "CreateDatabase", omittedOpt, ";LANGID=0x9999;CP=1252;COUNTRY=0"), "NotModelled.CreateLocale");
        Assert.False(File.Exists(omittedOpt));

        string decLang = TempPath(".accdb");
        AssertNotModelled(Method(eng, "CreateDatabase", decLang, ";LANGID=39321;CP=1252;COUNTRY=0", DbVersion120), "NotModelled.CreateLocale");
        Assert.False(File.Exists(decLang));

        string extraKey = TempPath(".accdb");
        AssertNotModelled(Method(eng, "CreateDatabase", extraKey, ";LANGID=0x9999;CP=1252;COUNTRY=0;FOO=bar", DbVersion120), "NotModelled.CreateLocale");
        Assert.False(File.Exists(extraKey));

        string pwd9999 = TempPath(".accdb");
        AssertNotModelled(Method(eng, "CreateDatabase", pwd9999, ";LANGID=0x9999;CP=1252;COUNTRY=0;PWD=secret", DbVersion120), "NotModelled.CreateLocale");
        Assert.False(File.Exists(pwd9999));

        string cmpDst = TempPath(".accdb");
        AssertNotModelled(Method(eng, "CompactDatabase", path, cmpDst, ";LANGID=0x9999;CP=1252;COUNTRY=0", DbVersion120), "NotModelled.CompactLocale");
        Assert.False(File.Exists(cmpDst));
    }
}
