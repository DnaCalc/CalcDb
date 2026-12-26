using System.Runtime.InteropServices;
using System.Text.Json;

using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 201 Track 2b (<c>R-ADO-1</c>, <c>ADO-SCHEMA</c>, <c>ADO-PARAM</c>, <c>ADO-CMD</c>, <c>R-OLEDB-1</c>,
/// <c>II-09</c>, <c>II-12</c>): replays every call of
/// <c>evidence/r-q111-ready-gate/ado-openschema-extended-and-command-refresh-accdb-mdb/r-q111-ready-gate.ado-openschema-extended-and-command-refresh-accdb-mdb.46c36f97ba.a1.json</c>
/// against the retained ACE 16 ACCDB (<c>hda0</c>) and Jet 4 MDB (<c>hdm0</c>) full-file snapshots:
/// <list type="number">
/// <item>All 13 <c>ADODB.Connection.OpenSchema(schemaId)</c> calls: <c>9</c> (<c>adSchemaReferentialConstraints</c>),
/// <c>10</c> (<c>adSchemaTableConstraints</c>), <c>8</c> (<c>adSchemaKeyColumnUsage</c>),
/// <c>6</c> (<c>adSchemaConstraintColumnUsage</c>) with <c>Attributes = 4352 (0x1100)</c> CASCADE/CASCADE,
/// <c>19</c> (<c>adSchemaStatistics</c>/<c>adSchemaTablesInfo</c>), <c>16</c> (<c>adSchemaProcedures</c>),
/// <c>23</c> (<c>adSchemaViews</c>), <c>22</c> (<c>adSchemaProviderTypes</c>), and exact <c>0x800A0CB3</c>
/// (<c>ADODB.Connection</c>, <c>HelpContext = 1240648</c>, <c>_Connection</c> IID) for unsupported IDs
/// <c>1</c>, <c>24</c>, <c>25</c>, <c>14</c>, <c>13</c>.</item>
/// <item><c>ADODB.Command</c> <c>Parameters.Refresh()</c> + <c>Execute()</c> for <c>adCmdStoredProc (4)</c> on
/// parameterized saved <c>SELECT</c> (<c>QSel</c>) and <c>UPDATE</c> (<c>QUpd</c>, omitted <c>Options</c> returning
/// a closed <c>_Recordset</c> and <c>ByRef RecordsAffected = 1</c>), followed by <c>adCmdText (1)</c>
/// <c>SELECT ID, Name FROM P WHERE ID &gt;= ? ORDER BY ID</c> deriving <c>("?", 202, 1, 510)</c> on both ACCDB
/// and Jet 4 MDB.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave201R111OpenSchemaAndCommandRefreshTests : ComManagedTestBase
{
    private const string RecordRelPath =
        @"evidence\r-q111-ready-gate\ado-openschema-extended-and-command-refresh-accdb-mdb\r-q111-ready-gate.ado-openschema-extended-and-command-refresh-accdb-mdb.46c36f97ba.a1.json";

    private static readonly Guid IidConnection = new("00001550-0000-0010-8000-00AA006D2EA4");
    private const int HResultOperationNotSupported = unchecked((int)0x800A0CB3);
    private const string OperationNotSupportedText = "Object or provider is not capable of performing requested operation.";

    [Theory]
    [InlineData(".accdb", "hda0", true)]
    [InlineData(".mdb", "hdm0", false)]
    public void Replay_46c36f97ba_all_13_OpenSchema_calls_and_Command_Refresh_Execute_match_ace16(
        string ext,
        string snapshotHandle,
        bool isAccdb)
    {
        string dbPath = TempPath(ext);
        File.WriteAllBytes(dbPath, ExtractNativeReadBytes(RecordRelPath, snapshotHandle));

        ConnectionObject cn = OpenAceConnection(dbPath);
        try
        {
            // 1. OpenSchema(9) — adSchemaReferentialConstraints (10 cols, 1 row: FK_C_Cas FULL / CASCADE / CASCADE).
            {
                DispatchObject rs = Recover<DispatchObject>(Ok(Method(cn, "OpenSchema", 9)));
                AssertFieldSpecs(rs,
                [
                    ("CONSTRAINT_CATALOG", 202),
                    ("CONSTRAINT_SCHEMA", 202),
                    ("CONSTRAINT_NAME", 202),
                    ("UNIQUE_CONSTRAINT_CATALOG", 202),
                    ("UNIQUE_CONSTRAINT_SCHEMA", 202),
                    ("UNIQUE_CONSTRAINT_NAME", 202),
                    ("MATCH_OPTION", 202),
                    ("UPDATE_RULE", 202),
                    ("DELETE_RULE", 202),
                    ("DESCRIPTION", 202),
                ]);
                List<object?[]> rows = ReadAllRows(rs);
                Assert.Single(rows);
                Assert.Equal(
                    new object?[] { null, null, "FK_C_Cas", null, null, "FK_C_Cas", "FULL", "CASCADE", "CASCADE", null },
                    rows[0]);
                Ok(Method(rs, "Close"));
            }

            // 2. OpenSchema(10) — adSchemaTableConstraints (10 cols, 3 rows: FK_C_Cas, PK_C, PK_P).
            {
                DispatchObject rs = Recover<DispatchObject>(Ok(Method(cn, "OpenSchema", 10)));
                AssertFieldSpecs(rs,
                [
                    ("CONSTRAINT_CATALOG", 202),
                    ("CONSTRAINT_SCHEMA", 202),
                    ("CONSTRAINT_NAME", 202),
                    ("TABLE_CATALOG", 202),
                    ("TABLE_SCHEMA", 202),
                    ("TABLE_NAME", 202),
                    ("CONSTRAINT_TYPE", 202),
                    ("IS_DEFERRABLE", 11),
                    ("INITIALLY_DEFERRED", 11),
                    ("DESCRIPTION", 202),
                ]);
                List<object?[]> rows = ReadAllRows(rs);
                Assert.Equal(3, rows.Count);
                Assert.Equal(new object?[] { null, null, "FK_C_Cas", null, null, "C", "FOREIGN KEY", false, false, null }, rows[0]);
                Assert.Equal(new object?[] { null, null, "PK_C", null, null, "C", "PRIMARY KEY", false, false, null }, rows[1]);
                Assert.Equal(new object?[] { null, null, "PK_P", null, null, "P", "PRIMARY KEY", false, false, null }, rows[2]);
                Ok(Method(rs, "Close"));
            }

            // 3. OpenSchema(8) — adSchemaKeyColumnUsage (10 cols, 3 rows: FK_C_Cas/C/PID/1.0, PK_C/C/ID/1.0, PK_P/P/ID/1.0).
            {
                DispatchObject rs = Recover<DispatchObject>(Ok(Method(cn, "OpenSchema", 8)));
                AssertFieldSpecs(rs,
                [
                    ("CONSTRAINT_CATALOG", 202),
                    ("CONSTRAINT_SCHEMA", 202),
                    ("CONSTRAINT_NAME", 202),
                    ("TABLE_CATALOG", 202),
                    ("TABLE_SCHEMA", 202),
                    ("TABLE_NAME", 202),
                    ("COLUMN_NAME", 202),
                    ("COLUMN_GUID", 72),
                    ("COLUMN_PROPID", 19),
                    ("ORDINAL_POSITION", 19),
                ]);
                List<object?[]> rows = ReadAllRows(rs);
                Assert.Equal(3, rows.Count);
                Assert.Equal(new object?[] { null, null, "FK_C_Cas", null, null, "C", "PID", null, null, 1.0 }, rows[0]);
                Assert.Equal(new object?[] { null, null, "PK_C", null, null, "C", "ID", null, null, 1.0 }, rows[1]);
                Assert.Equal(new object?[] { null, null, "PK_P", null, null, "P", "ID", null, null, 1.0 }, rows[2]);
                Ok(Method(rs, "Close"));
            }

            // 4. OpenSchema(6) — adSchemaConstraintColumnUsage (9 cols, 3 rows: C/ID/PK_C, C/PID/FK_C_Cas, P/ID/PK_P).
            {
                DispatchObject rs = Recover<DispatchObject>(Ok(Method(cn, "OpenSchema", 6)));
                AssertFieldSpecs(rs,
                [
                    ("TABLE_CATALOG", 202),
                    ("TABLE_SCHEMA", 202),
                    ("TABLE_NAME", 202),
                    ("COLUMN_NAME", 202),
                    ("COLUMN_GUID", 72),
                    ("COLUMN_PROPID", 19),
                    ("CONSTRAINT_CATALOG", 202),
                    ("CONSTRAINT_SCHEMA", 202),
                    ("CONSTRAINT_NAME", 202),
                ]);
                List<object?[]> rows = ReadAllRows(rs);
                Assert.Equal(3, rows.Count);
                Assert.Equal(new object?[] { null, null, "C", "ID", null, null, null, null, "PK_C" }, rows[0]);
                Assert.Equal(new object?[] { null, null, "C", "PID", null, null, null, null, "FK_C_Cas" }, rows[1]);
                Assert.Equal(new object?[] { null, null, "P", "ID", null, null, null, null, "PK_P" }, rows[2]);
                Ok(Method(rs, "Close"));
            }

            // 5. OpenSchema(1) — adSchemaCatalogs -> exact ACE 0x800A0CB3.
            AssertUnsupportedSchemaError(Fail(Method(cn, "OpenSchema", 1)));

            // 6. OpenSchema(19) — adSchemaStatistics / adSchemaTablesInfo (4 cols, ACCDB 7 rows / MDB 6 rows).
            {
                DispatchObject rs = Recover<DispatchObject>(Ok(Method(cn, "OpenSchema", 19)));
                AssertFieldSpecs(rs,
                [
                    ("TABLE_CATALOG", 202),
                    ("TABLE_SCHEMA", 202),
                    ("TABLE_NAME", 202),
                    ("CARDINALITY", 21),
                ]);
                List<object?[]> rows = ReadAllRows(rs);
                (string Table, decimal Card)[] expected = isAccdb
                    ? [
                        ("C", 2m),
                        ("MSysACEs", 48m),
                        ("MSysComplexColumns", 0m),
                        ("MSysObjects", 24m),
                        ("MSysQueries", 21m),
                        ("MSysRelationships", 1m),
                        ("P", 3m),
                    ]
                    : [
                        ("C", 2m),
                        ("MSysACEs", 28m),
                        ("MSysObjects", 14m),
                        ("MSysQueries", 21m),
                        ("MSysRelationships", 1m),
                        ("P", 3m),
                    ];
                Assert.Equal(expected.Length, rows.Count);
                for (int i = 0; i < expected.Length; i++)
                {
                    Assert.Null(rows[i][0]);
                    Assert.Null(rows[i][1]);
                    Assert.Equal(expected[i].Table, rows[i][2]);
                    Assert.Equal(expected[i].Card, Assert.IsType<decimal>(rows[i][3]));
                }
                Ok(Method(rs, "Close"));
            }

            // 7. OpenSchema(16) — adSchemaProcedures (8 cols, 2 rows: QSel type 3, QUpd type 2).
            {
                DispatchObject rs = Recover<DispatchObject>(Ok(Method(cn, "OpenSchema", 16)));
                AssertFieldSpecs(rs,
                [
                    ("PROCEDURE_CATALOG", 202),
                    ("PROCEDURE_SCHEMA", 202),
                    ("PROCEDURE_NAME", 202),
                    ("PROCEDURE_TYPE", 2),
                    ("PROCEDURE_DEFINITION", 203),
                    ("DESCRIPTION", 203),
                    ("DATE_CREATED", 7),
                    ("DATE_MODIFIED", 7),
                ]);
                List<object?[]> rows = ReadAllRows(rs);
                Assert.Equal(2, rows.Count);

                Assert.Null(rows[0][0]);
                Assert.Null(rows[0][1]);
                Assert.Equal("QSel", rows[0][2]);
                Assert.Equal((short)3, Assert.IsType<short>(rows[0][3]));
                Assert.Equal("PARAMETERS pMin Long;\r\nSELECT ID, Name\r\nFROM P\r\nWHERE ID >= pMin\r\nORDER BY ID;\r\n", rows[0][4]);
                Assert.Null(rows[0][5]);
                Assert.Equal(isAccdb ? 46382.61170887732 : 46382.61171056713, Assert.IsType<DateTime>(rows[0][6]).ToOADate());
                Assert.Equal(isAccdb ? 46382.61170887732 : 46382.61171056713, Assert.IsType<DateTime>(rows[0][7]).ToOADate());

                Assert.Null(rows[1][0]);
                Assert.Null(rows[1][1]);
                Assert.Equal("QUpd", rows[1][2]);
                Assert.Equal((short)2, Assert.IsType<short>(rows[1][3]));
                Assert.Equal("PARAMETERS pName Text ( 40 ), pId Long;\r\nUPDATE P SET Name = pName\r\nWHERE ID = pId;\r\n", rows[1][4]);
                Assert.Null(rows[1][5]);
                Assert.Equal(isAccdb ? 46382.611708888886 : 46382.611710578705, Assert.IsType<DateTime>(rows[1][6]).ToOADate());
                Assert.Equal(isAccdb ? 46382.611708888886 : 46382.611710578705, Assert.IsType<DateTime>(rows[1][7]).ToOADate());

                Ok(Method(rs, "Close"));
            }

            // 8. OpenSchema(23) — adSchemaViews (9 cols, 1 row: V_P, IS_UPDATABLE = True).
            {
                DispatchObject rs = Recover<DispatchObject>(Ok(Method(cn, "OpenSchema", 23)));
                AssertFieldSpecs(rs,
                [
                    ("TABLE_CATALOG", 202),
                    ("TABLE_SCHEMA", 202),
                    ("TABLE_NAME", 202),
                    ("VIEW_DEFINITION", 203),
                    ("CHECK_OPTION", 11),
                    ("IS_UPDATABLE", 11),
                    ("DESCRIPTION", 203),
                    ("DATE_CREATED", 7),
                    ("DATE_MODIFIED", 7),
                ]);
                List<object?[]> rows = ReadAllRows(rs);
                Assert.Single(rows);
                Assert.Null(rows[0][0]);
                Assert.Null(rows[0][1]);
                Assert.Equal("V_P", rows[0][2]);
                Assert.Equal("SELECT ID, Name\r\nFROM P;\r\n", rows[0][3]);
                Assert.Null(rows[0][4]);
                Assert.Equal(true, rows[0][5]);
                Assert.Null(rows[0][6]);
                Assert.Equal(isAccdb ? 46382.611708715274 : 46382.61171045139, Assert.IsType<DateTime>(rows[0][7]).ToOADate());
                Assert.Equal(isAccdb ? 46382.61170872685 : 46382.61171045139, Assert.IsType<DateTime>(rows[0][8]).ToOADate());
                Ok(Method(rs, "Close"));
            }

            // 9–12. Unsupported schema IDs 24, 25, 14, 13 -> exact ACE 0x800A0CB3 (no provider error added).
            foreach (int unsupportedId in new[] { 24, 25, 14, 13 })
            {
                AssertUnsupportedSchemaError(Fail(Method(cn, "OpenSchema", unsupportedId)));
                Assert.Equal(0, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(cn, "Errors"))), "Count"))));
            }

            // 13. OpenSchema(22) — adSchemaProviderTypes (21 cols, 15 fixed rows matching ACE 16).
            {
                DispatchObject rs = Recover<DispatchObject>(Ok(Method(cn, "OpenSchema", 22)));
                AssertFieldSpecs(rs,
                [
                    ("TYPE_NAME", 202),
                    ("DATA_TYPE", 18),
                    ("COLUMN_SIZE", 19),
                    ("LITERAL_PREFIX", 202),
                    ("LITERAL_SUFFIX", 202),
                    ("CREATE_PARAMS", 202),
                    ("IS_NULLABLE", 11),
                    ("CASE_SENSITIVE", 11),
                    ("SEARCHABLE", 19),
                    ("UNSIGNED_ATTRIBUTE", 11),
                    ("FIXED_PREC_SCALE", 11),
                    ("AUTO_UNIQUE_VALUE", 11),
                    ("LOCAL_TYPE_NAME", 202),
                    ("MINIMUM_SCALE", 2),
                    ("MAXIMUM_SCALE", 2),
                    ("GUID", 72),
                    ("TYPELIB", 202),
                    ("VERSION", 202),
                    ("IS_LONG", 11),
                    ("BEST_MATCH", 11),
                    ("IS_FIXEDLENGTH", 11),
                ]);
                List<object?[]> rows = ReadAllRows(rs);
                object?[][] expectedProviderTypes =
                [
                    ["Short",      2,   5.0,          null,  null, null,              true,  false, 4.0, false, true,  false, null, null,     null,      null, null, null, false, true,  true],
                    ["Long",       3,   10.0,         null,  null, null,              true,  false, 4.0, false, true,  true,  null, null,     null,      null, null, null, false, true,  true],
                    ["Single",     4,   7.0,          null,  null, null,              true,  false, 4.0, false, false, false, null, null,     null,      null, null, null, false, true,  true],
                    ["Double",     5,   15.0,         null,  null, null,              true,  false, 4.0, false, false, false, null, null,     null,      null, null, null, false, true,  true],
                    ["Currency",   6,   19.0,         null,  null, null,              true,  false, 4.0, false, true,  false, null, null,     null,      null, null, null, false, true,  true],
                    ["DateTime",   7,   8.0,          "#",   "#",  null,              true,  false, 4.0, true,  true,  false, null, null,     null,      null, null, null, false, true,  true],
                    ["Bit",        11,  2.0,          null,  null, null,              false, false, 4.0, true,  true,  false, null, null,     null,      null, null, null, false, true,  true],
                    ["Byte",       17,  3.0,          null,  null, null,              true,  false, 4.0, true,  true,  false, null, null,     null,      null, null, null, false, true,  true],
                    ["GUID",       72,  16.0,         null,  null, null,              true,  false, 4.0, true,  true,  false, null, null,     null,      null, null, null, false, true,  true],
                    ["BigBinary",  128, 4000.0,       "0x",  null, null,              true,  false, 4.0, true,  false, false, null, null,     null,      null, null, null, false, false, false],
                    ["LongBinary", 128, 1073741823.0, "0x",  null, null,              true,  false, 4.0, true,  true,  false, null, null,     null,      null, null, null, true,  false, false],
                    ["VarBinary",  128, 510.0,        "0x",  null, "max length",      true,  false, 4.0, true,  true,  false, null, null,     null,      null, null, null, false, true,  false],
                    ["LongText",   130, 536870910.0,  "'",   "'",  null,              true,  false, 4.0, true,  true,  false, null, null,     null,      null, null, null, true,  false, false],
                    ["VarChar",    130, 255.0,        "'",   "'",  "max length",      true,  false, 4.0, true,  true,  false, null, null,     null,      null, null, null, false, true,  false],
                    ["Decimal",    131, 28.0,         null,  null, "precision,scale", true,  false, 4.0, false, true,  false, null, (short)0, (short)28, null, null, null, false, true,  true],
                ];
                Assert.Equal(expectedProviderTypes.Length, rows.Count);
                for (int i = 0; i < expectedProviderTypes.Length; i++)
                {
                    Assert.Equal(expectedProviderTypes[i], rows[i]);
                }
                Ok(Method(rs, "Close"));
            }

            // 14. ADODB.Command: adCmdStoredProc(4) QSel -> Refresh (Count=0) -> Append pMin=2 -> Execute -> rows 2, 3.
            CommandObject cmd = CreateAdoCommand();
            Ok(PutRef(cmd, "ActiveConnection", cn));
            Ok(Put(cmd, "CommandType", 4));
            Ok(Put(cmd, "CommandText", "QSel"));
            DispatchObject prs = Recover<DispatchObject>(Ok(Get(cmd, "Parameters")));
            Ok(Method(prs, "Refresh"));
            Assert.Equal(0, Int32Value(Ok(Get(prs, "Count"))));

            DispatchObject pMin = Recover<DispatchObject>(Ok(Method(cmd, "CreateParameter", "pMin", 3, 1, 4, 2)));
            Ok(Method(prs, "Append", pMin));
            DispatchObject rsSel = Recover<DispatchObject>(Ok(Method(cmd, "Execute")));
            List<object?[]> selRows = ReadAllRows(rsSel);
            Assert.Equal(2, selRows.Count);
            Assert.Equal(new object?[] { 2, "Bob" }, selRows[0]);
            Assert.Equal(new object?[] { 3, "Carol" }, selRows[1]);
            Ok(Method(rsSel, "Close"));

            // 15. ADODB.Command: adCmdStoredProc(4) QUpd -> Refresh (Count=0) -> Append (pName="Bobby", pId=2) ->
            //     Execute(ByRef ra=0) -> returns closed _Recordset (State=0), ByRef ra=1, updates row 2 to "Bobby".
            Ok(Put(cmd, "CommandText", "QUpd"));
            Ok(Method(prs, "Refresh"));
            Assert.Equal(0, Int32Value(Ok(Get(prs, "Count"))));

            DispatchObject pName = Recover<DispatchObject>(Ok(Method(cmd, "CreateParameter", "pName", 202, 1, 40, "Bobby")));
            Ok(Method(prs, "Append", pName));
            DispatchObject pId = Recover<DispatchObject>(Ok(Method(cmd, "CreateParameter", "pId", 3, 1, 4, 2)));
            Ok(Method(prs, "Append", pId));

            int affected = 0;
            CallResult updRes = ExecuteWithByRefInt32(cmd, ref affected);
            DispatchObject rsUpd = Recover<DispatchObject>(Ok(updRes));
            Assert.Equal(0, Int32Value(Ok(Get(rsUpd, "State"))));
            Assert.Equal(1, affected);

            DispatchObject rsChk = Recover<DispatchObject>(Ok(Method(cn, "Execute", "SELECT ID, Name FROM P ORDER BY ID")));
            List<object?[]> chkRows = ReadAllRows(rsChk);
            Assert.Equal(3, chkRows.Count);
            Assert.Equal(new object?[] { 1, "Alice" }, chkRows[0]);
            Assert.Equal(new object?[] { 2, "Bobby" }, chkRows[1]);
            Assert.Equal(new object?[] { 3, "Carol" }, chkRows[2]);
            Ok(Method(rsChk, "Close"));

            // 16. ADODB.Command: adCmdText(1) "SELECT ID, Name FROM P WHERE ID >= ? ORDER BY ID" ->
            //     Refresh() -> Count=1, Item(0) = ("?", 202, 1, 510) -> Item(0).Value = 2 -> Execute() -> rows 2, 3.
            Ok(Put(cmd, "CommandType", 1));
            Ok(Put(cmd, "CommandText", "SELECT ID, Name FROM P WHERE ID >= ? ORDER BY ID"));
            Ok(Method(prs, "Refresh"));
            Assert.Equal(1, Int32Value(Ok(Get(prs, "Count"))));
            DispatchObject pDerived = Item(prs, 0);
            Assert.Equal("?", TextValue(Ok(Get(pDerived, "Name"))));
            Assert.Equal(202, Int32Value(Ok(Get(pDerived, "Type"))));
            Assert.Equal(1, Int32Value(Ok(Get(pDerived, "Direction"))));
            Assert.Equal(510, Int32Value(Ok(Get(pDerived, "Size"))));
            Ok(Put(pDerived, "Value", 2));

            DispatchObject rsTxt = Recover<DispatchObject>(Ok(Method(cmd, "Execute")));
            List<object?[]> txtRows = ReadAllRows(rsTxt);
            Assert.Equal(2, txtRows.Count);
            Assert.Equal(new object?[] { 2, "Bobby" }, txtRows[0]);
            Assert.Equal(new object?[] { 3, "Carol" }, txtRows[1]);
            Ok(Method(rsTxt, "Close"));
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }
    }

    [Theory]
    [InlineData(".accdb", DbVersion120, 256)]   // dbRelationUpdateCascade alone
    [InlineData(".accdb", DbVersion120, 4096)]  // dbRelationDeleteCascade alone
    [InlineData(".accdb", DbVersion120, 2)]     // dbRelationDontEnforce
    [InlineData(".accdb", DbVersion120, 1)]     // dbRelationUnique
    [InlineData(".mdb", DbVersion40, 256)]
    [InlineData(".mdb", DbVersion40, 4096)]
    [InlineData(".mdb", DbVersion40, 2)]
    [InlineData(".mdb", DbVersion40, 1)]
    public void OpenSchema_relationship_rowsets_refuse_unrecorded_attribute_masks_on_accdb_and_mdb(
        string ext,
        int dbVersion,
        int attributes)
    {
        string dbPath = TempPath(ext);
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", dbPath, DbLangGeneral, dbVersion)));
        Ok(Method(db, "Execute", "CREATE TABLE P (ID LONG CONSTRAINT PK_P PRIMARY KEY)", 128));
        Ok(Method(db, "Execute", "CREATE TABLE C (ID LONG CONSTRAINT PK_C PRIMARY KEY, PID LONG)", 128));
        DispatchObject rels = Recover<DispatchObject>(Ok(Get(db, "Relations")));
        DispatchObject rel = Recover<DispatchObject>(Ok(Method(db, "CreateRelation", "FK_Unrec", "P", "C", attributes)));
        DispatchObject rf = Recover<DispatchObject>(Ok(Method(rel, "CreateField", "ID")));
        Ok(Put(rf, "ForeignName", "PID"));
        Ok(Method(Recover<DispatchObject>(Ok(Get(rel, "Fields"))), "Append", rf));
        Ok(Method(rels, "Append", rel));
        Ok(Method(db, "Close"));

        ConnectionObject cn = OpenAceConnection(dbPath);
        try
        {
            foreach (int schemaId in new[] { 9, 10, 8, 6, 27 })
            {
                Failure f = Fail(Method(cn, "OpenSchema", schemaId));
                Assert.Equal(FailureKind.NotModelled, f.Kind);
                Assert.StartsWith("NotModelled.AdoOpenSchemaForeignKeyAttributes", f.Description, StringComparison.Ordinal);
            }
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }
    }

    [Theory]
    [InlineData(".accdb", DbVersion120)]
    [InlineData(".mdb", DbVersion40)]
    public void Command_storedproc_saved_action_refuses_unrecorded_neighbours_on_accdb_and_mdb(string ext, int dbVersion)
    {
        string dbPath = TempPath(ext);
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", dbPath, DbLangGeneral, dbVersion)));
        Ok(Method(db, "Execute", "CREATE TABLE P (ID LONG CONSTRAINT PK_P PRIMARY KEY, Name TEXT(40))", 128));
        Ok(Method(db, "Execute", "INSERT INTO P VALUES (1, 'Alice')", 128));
        _ = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef", "QUpd", "PARAMETERS pName TEXT(40), pId LONG; UPDATE P SET Name = pName WHERE ID = pId")));
        _ = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef", "QDel", "PARAMETERS pId LONG; DELETE FROM P WHERE ID = pId")));
        _ = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef", "QIns", "PARAMETERS pId LONG, pName TEXT(40); INSERT INTO P (ID, Name) VALUES (pId, pName)")));
        Ok(Method(db, "Close"));

        ConnectionObject cn = OpenAceConnection(dbPath);
        try
        {
            // 1. Saved DELETE and INSERT without adExecuteNoRecords remain refused on both ACCDB & MDB.
            {
                CommandObject cmdDel = CreateAdoCommand();
                Ok(PutRef(cmdDel, "ActiveConnection", cn));
                Ok(Put(cmdDel, "CommandType", 4));
                Ok(Put(cmdDel, "CommandText", "QDel"));
                DispatchObject ps = Recover<DispatchObject>(Ok(Get(cmdDel, "Parameters")));
                Ok(Method(ps, "Append", Recover<DispatchObject>(Ok(Method(cmdDel, "CreateParameter", "pId", 3, 1, 4, 1)))));
                int ra = 0;
                Failure f = Fail(ExecuteWithByRefInt32(cmdDel, ref ra));
                Assert.Equal(FailureKind.NotModelled, f.Kind);
                Assert.StartsWith("NotModelled.AdoSavedActionQuery", f.Description, StringComparison.Ordinal);
            }
            {
                CommandObject cmdIns = CreateAdoCommand();
                Ok(PutRef(cmdIns, "ActiveConnection", cn));
                Ok(Put(cmdIns, "CommandType", 4));
                Ok(Put(cmdIns, "CommandText", "QIns"));
                DispatchObject ps = Recover<DispatchObject>(Ok(Get(cmdIns, "Parameters")));
                Ok(Method(ps, "Append", Recover<DispatchObject>(Ok(Method(cmdIns, "CreateParameter", "pId", 3, 1, 4, 2)))));
                Ok(Method(ps, "Append", Recover<DispatchObject>(Ok(Method(cmdIns, "CreateParameter", "pName", 202, 1, 40, "Bob")))));
                int ra = 0;
                Failure f = Fail(ExecuteWithByRefInt32(cmdIns, ref ra));
                Assert.Equal(FailureKind.NotModelled, f.Kind);
                Assert.StartsWith("NotModelled.AdoSavedActionQuery", f.Description, StringComparison.Ordinal);
            }

            // 2. Prepared = True on saved UPDATE without adExecuteNoRecords remains refused.
            {
                CommandObject cmdPrep = CreateAdoCommand();
                Ok(PutRef(cmdPrep, "ActiveConnection", cn));
                Ok(Put(cmdPrep, "CommandType", 4));
                Ok(Put(cmdPrep, "CommandText", "QUpd"));
                Ok(Put(cmdPrep, "Prepared", true));
                DispatchObject ps = Recover<DispatchObject>(Ok(Get(cmdPrep, "Parameters")));
                Ok(Method(ps, "Append", Recover<DispatchObject>(Ok(Method(cmdPrep, "CreateParameter", "pName", 202, 1, 40, "X")))));
                Ok(Method(ps, "Append", Recover<DispatchObject>(Ok(Method(cmdPrep, "CreateParameter", "pId", 3, 1, 4, 1)))));
                int ra = 0;
                Failure f = Fail(ExecuteWithByRefInt32(cmdPrep, ref ra));
                Assert.Equal(FailureKind.NotModelled, f.Kind);
                Assert.StartsWith("NotModelled.AdoSavedActionQuery", f.Description, StringComparison.Ordinal);
            }

            // 3. Explicit Options = 0 on saved UPDATE remains refused (only omitted Options is recorded in 46c36f97ba.a1).
            {
                CommandObject cmdOpt0 = CreateAdoCommand();
                Ok(PutRef(cmdOpt0, "ActiveConnection", cn));
                Ok(Put(cmdOpt0, "CommandType", 4));
                Ok(Put(cmdOpt0, "CommandText", "QUpd"));
                DispatchObject ps = Recover<DispatchObject>(Ok(Get(cmdOpt0, "Parameters")));
                Ok(Method(ps, "Append", Recover<DispatchObject>(Ok(Method(cmdOpt0, "CreateParameter", "pName", 202, 1, 40, "X")))));
                Ok(Method(ps, "Append", Recover<DispatchObject>(Ok(Method(cmdOpt0, "CreateParameter", "pId", 3, 1, 4, 1)))));
                int ra = 0;
                Failure f = Fail(ExecuteWithByRefInt32AndOptions(cmdOpt0, ref ra, options: 0));
                Assert.Equal(FailureKind.NotModelled, f.Kind);
                Assert.StartsWith("NotModelled.AdoSavedActionQuery", f.Description, StringComparison.Ordinal);
            }

            // 4. CommandType = adCmdUnknown (8) with Options = adCmdStoredProc (4) remains refused.
            {
                CommandObject cmdUnk = CreateAdoCommand();
                Ok(PutRef(cmdUnk, "ActiveConnection", cn));
                Ok(Put(cmdUnk, "CommandType", 8));
                Ok(Put(cmdUnk, "CommandText", "QUpd"));
                DispatchObject ps = Recover<DispatchObject>(Ok(Get(cmdUnk, "Parameters")));
                Ok(Method(ps, "Append", Recover<DispatchObject>(Ok(Method(cmdUnk, "CreateParameter", "pName", 202, 1, 40, "X")))));
                Ok(Method(ps, "Append", Recover<DispatchObject>(Ok(Method(cmdUnk, "CreateParameter", "pId", 3, 1, 4, 1)))));
                int ra = 0;
                Failure f = Fail(ExecuteWithByRefInt32AndOptions(cmdUnk, ref ra, options: 4));
                Assert.Equal(FailureKind.NotModelled, f.Kind);
                Assert.StartsWith("NotModelled.AdoSavedActionQuery", f.Description, StringComparison.Ordinal);
            }
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }

        // 5. Read-only Connection (Mode = adModeRead = 1) remains refused on parameterized saved UPDATE.
        {
            ConnectionObject cnRo = CreateAdoConnection();
            Ok(Put(cnRo, "Provider", AceProvider));
            DispatchObject roProps = Recover<DispatchObject>(Ok(Get(cnRo, "Properties")));
            Ok(Put(Recover<DispatchObject>(Ok(Get(roProps, "Item", "Data Source"))), "Value", dbPath));
            Ok(Put(cnRo, "Mode", 1));
            Ok(Method(cnRo, "Open"));
            try
            {
                CommandObject cmdRo = CreateAdoCommand();
                Ok(PutRef(cmdRo, "ActiveConnection", cnRo));
                Ok(Put(cmdRo, "CommandType", 4));
                Ok(Put(cmdRo, "CommandText", "QUpd"));
                DispatchObject ps = Recover<DispatchObject>(Ok(Get(cmdRo, "Parameters")));
                Ok(Method(ps, "Append", Recover<DispatchObject>(Ok(Method(cmdRo, "CreateParameter", "pName", 202, 1, 40, "X")))));
                Ok(Method(ps, "Append", Recover<DispatchObject>(Ok(Method(cmdRo, "CreateParameter", "pId", 3, 1, 4, 1)))));
                int ra = 0;
                Failure f = Fail(ExecuteWithByRefInt32(cmdRo, ref ra));
                Assert.Equal(FailureKind.NotModelled, f.Kind);
                Assert.StartsWith("NotModelled.AdoSavedActionQuery", f.Description, StringComparison.Ordinal);
            }
            finally
            {
                Ok(Method(cnRo, "Close"));
            }
        }

        // 6. Client-cursor Connection (CursorLocation = adUseClient = 3) remains refused on parameterized saved UPDATE.
        {
            ConnectionObject cnCli = CreateAdoConnection();
            Ok(Put(cnCli, "Provider", AceProvider));
            DispatchObject cliProps = Recover<DispatchObject>(Ok(Get(cnCli, "Properties")));
            Ok(Put(Recover<DispatchObject>(Ok(Get(cliProps, "Item", "Data Source"))), "Value", dbPath));
            Ok(Put(cnCli, "CursorLocation", 3));
            Ok(Method(cnCli, "Open"));
            try
            {
                CommandObject cmdCli = CreateAdoCommand();
                Ok(PutRef(cmdCli, "ActiveConnection", cnCli));
                Ok(Put(cmdCli, "CommandType", 4));
                Ok(Put(cmdCli, "CommandText", "QUpd"));
                DispatchObject ps = Recover<DispatchObject>(Ok(Get(cmdCli, "Parameters")));
                Ok(Method(ps, "Append", Recover<DispatchObject>(Ok(Method(cmdCli, "CreateParameter", "pName", 202, 1, 40, "X")))));
                Ok(Method(ps, "Append", Recover<DispatchObject>(Ok(Method(cmdCli, "CreateParameter", "pId", 3, 1, 4, 1)))));
                int ra = 0;
                Failure f = Fail(ExecuteWithByRefInt32(cmdCli, ref ra));
                Assert.Equal(FailureKind.NotModelled, f.Kind);
                Assert.StartsWith("NotModelled.AdoSavedActionQuery", f.Description, StringComparison.Ordinal);
            }
            finally
            {
                Ok(Method(cnCli, "Close"));
            }
        }
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static void AssertUnsupportedSchemaError(Failure f)
    {
        Assert.Equal(FailureKind.Ado, f.Kind);
        Assert.Equal(HResultOperationNotSupported, f.Scode);
        Assert.Equal("ADODB.Connection", f.Source);
        Assert.Equal(OperationNotSupportedText, f.Description);
        Assert.Equal(1240648, f.HelpContext);
        Assert.Equal(IidConnection, f.ErrorInfoIid);
        Assert.True(f.PublishesErrorInfo);
    }

    private void AssertFieldSpecs(DispatchObject rs, (string Name, int Type)[] expected)
    {
        DispatchObject fields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        Assert.Equal(expected.Length, Int32Value(Ok(Get(fields, "Count"))));
        for (int i = 0; i < expected.Length; i++)
        {
            DispatchObject f = Item(fields, i);
            Assert.Equal(expected[i].Name, TextValue(Ok(Get(f, "Name"))));
            Assert.Equal(expected[i].Type, Int32Value(Ok(Get(f, "Type"))));
        }
    }

    private List<object?[]> ReadAllRows(DispatchObject rs)
    {
        var rows = new List<object?[]>();
        while (!BoolValue(Ok(Get(rs, "EOF"))))
        {
            DispatchObject fields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
            int count = Int32Value(Ok(Get(fields, "Count")));
            object?[] row = new object?[count];
            for (int i = 0; i < count; i++)
            {
                DispatchObject f = Item(fields, i);
                row[i] = ReadManagedValue(Ok(Get(f, "Value")));
            }
            rows.Add(row);
            Ok(Method(rs, "MoveNext"));
        }
        return rows;
    }

    private static object? ReadManagedValue(CallResult res)
    {
        try
        {
            NativeVariant v = res.HasScalar ? res.Scalar : *res.Value!.Pointer;
            return v.Type switch
            {
                VarType.Null => null,
                VarType.Bstr => v.Pointer == 0 ? "" : new string(Bstrs.Chars(v.Pointer)),
                VarType.I2 => unchecked((short)v.Int64),
                VarType.I4 => unchecked((int)v.Int64),
                VarType.R8 => BitConverter.Int64BitsToDouble(v.Int64),
                VarType.Bool => unchecked((short)v.Int64) != 0,
                VarType.Date => DateTime.FromOADate(BitConverter.Int64BitsToDouble(v.Int64)),
                VarType.Decimal => ReadDecimal(in v),
                _ => throw new InvalidOperationException($"Unexpected schema variant type {v.Type}."),
            };
        }
        finally
        {
            res.ReleaseUntaken();
            res.Value?.Dispose();
        }
    }

    private static decimal ReadDecimal(in NativeVariant v)
    {
        // VARIANT DECIMAL layout: wReserved1=scale/sign at byte offset 2..3, Hi32 at offset 4, Lo64 at offset 8.
        fixed (NativeVariant* p = &v)
        {
            byte* b = (byte*)p;
            byte scale = b[2];
            bool neg = (b[3] & 0x80) != 0;
            int hi = *(int*)(b + 4);
            int lo = *(int*)(b + 8);
            int mid = *(int*)(b + 12);
            return new decimal(lo, mid, hi, neg, scale);
        }
    }

    private CallResult ExecuteWithByRefInt32(CommandObject cmd, ref int recordsAffected)
    {
        NativeVariant target = new() { Vt = (ushort)VarType.I4, Int64 = (uint)recordsAffected };
        NativeVariant byRef = new() { Vt = (ushort)(VarType.ByRef | VarType.Variant), Pointer = (nint)(&target) };
        MemberDecl exec = cmd.Declaration.Member("Execute", InvokeKind.Method);
        CallResult res = cmd.Run(exec, [(nint)(&byRef), 0, 0]);
        if (res.Failure is null && target.Type == VarType.I4)
        {
            recordsAffected = unchecked((int)target.Int64);
        }
        return res;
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

    private CallResult ExecuteWithByRefInt32AndOptions(CommandObject cmd, ref int recordsAffected, int options)
    {
        NativeVariant target = new() { Vt = (ushort)VarType.I4, Int64 = (uint)recordsAffected };
        NativeVariant byRef = new() { Vt = (ushort)(VarType.ByRef | VarType.Variant), Pointer = (nint)(&target) };
        NativeVariant optVar = new() { Vt = (ushort)VarType.I4, Int64 = (uint)options };
        MemberDecl exec = cmd.Declaration.Member("Execute", InvokeKind.Method);
        CallResult res = cmd.Run(exec, [(nint)(&byRef), 0, (nint)(&optVar)]);
        if (res.Failure is null && target.Type == VarType.I4)
        {
            recordsAffected = unchecked((int)target.Int64);
        }
        return res;
    }
}
