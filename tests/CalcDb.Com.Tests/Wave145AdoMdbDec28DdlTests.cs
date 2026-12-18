using AdoCommandObject = CalcDb.Com.Ado.CommandObject;
using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoObject = CalcDb.Com.Ado.AdoObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 145 Track 2 (<c>R-CAT-1</c>, <c>R-REBUILD-1</c>, <c>R-SQL-2</c>, <c>W-07/ddl-full-coverage</c>):
/// managed COM replays of:
/// <list type="bullet">
/// <item><c>evidence/r-q57-ready-gate/ddl-alter-add-dec28-sql-mdb</c> (<c>751e6d834e.a1</c>): Jet 4 MDB DAO
/// <c>3001</c>/<c>3292</c> and ADO <c>Connection.Execute</c> <c>ALTER TABLE ADD COLUMN BIGINT/DATETIME2</c>
/// (<c>0x80004005</c>, <c>helpContext=5003001</c>, <c>IID_ICommand</c>) plus <c>DECIMAL(28,0)</c> success and
/// DAO readback (<c>Type=20, Size=16</c>), with negative-boundary guard on <c>Command.Execute</c>.</item>
/// <item><c>evidence/r-q80-ready-gate/compact-complex-all-deleted-rows-accdb</c> (<c>d1d4396056.a1</c>):
/// full DAO <c>CreateDatabase</c> + <c>dbComplexText(109)</c> + unfiltered <c>DELETE FROM TAllDel</c> + filtered
/// <c>DELETE FROM TAllDelWhere WHERE ID &gt; 0</c> / <c>TEmptyAfterEmptyInsert</c> + <c>CompactDatabase</c> +
/// <c>SELECT COUNT(*)</c> verification.</item>
/// <item><c>evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-accdb</c> and
/// <c>evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-mdb</c>: full ADO + DAO managed COM replay from
/// <c>CREATE TABLE P</c> through <c>CREATE TABLE Child</c>, DAO schema inspection, enforcement errors
/// (<c>3316</c>/<c>3022</c>/<c>3201</c>), cascade <c>UPDATE</c>/<c>DELETE</c>, and final <c>SELECT</c>.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave145AdoMdbDec28DdlTests : ComManagedTestBase
{
    private const int DbFailOnError = 128;
    private const int DbComplexText = 109;
    private const int AdCmdText = 1;
    private const int AdExecuteNoRecords = 128;

    [Fact]
    public void Replay_r_q57_ddl_alter_add_dec28_sql_mdb_matches_ace16_and_keeps_command_negative_boundary()
    {
        // evidence/r-q57-ready-gate/ddl-alter-add-dec28-sql-mdb/r-q57-ready-gate.ddl-alter-add-dec28-sql-mdb.751e6d834e.a1.json
        string dbPath = TempPath(".mdb");
        DatabaseObject db0 = CreateDaoDatabase(dbPath, DbVersion40);
        Ok(Method(db0, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY)", DbFailOnError));
        Ok(Method(db0, "Close"));

        // Calls 15..39: DAO ALTER TABLE ADD COLUMN BIGINT (3001), DATETIME2 (3001), DECIMAL(28,0) (3292).
        DatabaseObject db = OpenDaoPath(dbPath, readOnly: false);
        Failure daoBig = Fail(Method(db, "Execute", "ALTER TABLE T ADD COLUMN V BIGINT", DbFailOnError));
        Assert.Equal(unchecked((int)0x800A0BB9), daoBig.Scode);
        Assert.Equal("Invalid argument.", daoBig.Description);
        Assert.Equal(5003001, daoBig.HelpContext);

        Failure daoDt2 = Fail(Method(db, "Execute", "ALTER TABLE T ADD COLUMN V DATETIME2", DbFailOnError));
        Assert.Equal(unchecked((int)0x800A0BB9), daoDt2.Scode);
        Assert.Equal("Invalid argument.", daoDt2.Description);
        Assert.Equal(5003001, daoDt2.HelpContext);

        Failure daoDec = Fail(Method(db, "Execute", "ALTER TABLE T ADD COLUMN V DECIMAL(28,0)", DbFailOnError));
        Assert.Equal(unchecked((int)0x800A0CDC), daoDec.Scode);
        Assert.Equal("Syntax error in field definition.", daoDec.Description);
        Assert.Equal(5003292, daoDec.HelpContext);
        Ok(Method(db, "Close"));

        // Calls 45..65: ADO Connection.Execute ALTER TABLE ADD COLUMN BIGINT/DATETIME2 (0x80004005, 5003001, IID_ICommand),
        // then DECIMAL(28,0) succeeds returning closed Recordset.
        AdoConnectionObject cn = OpenAceConnection(dbPath, mode: 3);
        try
        {
            Failure adoBig = Fail(Method(cn, "Execute", "ALTER TABLE T ADD COLUMN V BIGINT"));
            Assert.Equal(AdoObject.HResultFail, adoBig.Scode);
            Assert.Equal(AceErrorSource, adoBig.Source);
            Assert.Equal("Invalid argument.", adoBig.Description);
            Assert.Equal(5003001, adoBig.HelpContext);
            Assert.Equal(AdoObject.IidCommand, adoBig.ErrorInfoIid);

            Failure adoDt2 = Fail(Method(cn, "Execute", "ALTER TABLE T ADD COLUMN V DATETIME2"));
            Assert.Equal(AdoObject.HResultFail, adoDt2.Scode);
            Assert.Equal(AceErrorSource, adoDt2.Source);
            Assert.Equal("Invalid argument.", adoDt2.Description);
            Assert.Equal(5003001, adoDt2.HelpContext);
            Assert.Equal(AdoObject.IidCommand, adoDt2.ErrorInfoIid);

            // Negative boundary (Review #12): Command.Execute ALTER TABLE ADD COLUMN BIGINT on MDB is unprobed -> E_NOTIMPL.
            AdoCommandObject cmd = CreateAdoCommand();
            Ok(PutRef(cmd, "ActiveConnection", cn));
            Ok(Put(cmd, "CommandType", AdCmdText));
            Ok(Put(cmd, "CommandText", "ALTER TABLE T ADD COLUMN V BIGINT"));
            Failure cmdBig = Fail(Method(cmd, "Execute"));
            Assert.Equal(unchecked((int)0x80004001), cmdBig.Scode);

            // Call 60: ADO Connection.Execute ALTER TABLE T ADD COLUMN Fm DECIMAL(28,0) succeeds!
            AdoRecordsetObject closedRs = Recover<AdoRecordsetObject>(Ok(Method(cn, "Execute", "ALTER TABLE T ADD COLUMN Fm DECIMAL(28,0)")));
            Assert.Equal(0, Int32Value(Ok(Get(closedRs, "State"))));
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }

        // Calls 71..79: DAO readback verifies ID (Type=4, Size=4) and Fm (Type=20, Size=16).
        DatabaseObject db2 = OpenDaoPath(dbPath, readOnly: true);
        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db2, "TableDefs")));
        DispatchObject td = Recover<DispatchObject>(Ok(Get(tds, "Item", "T")));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(td, "Fields")));
        Assert.Equal(2, Int16Value(Ok(Get(flds, "Count"))));

        DispatchObject f0 = Recover<DispatchObject>(Ok(Get(flds, "Item", 0)));
        Assert.Equal("ID", TextValue(Ok(Get(f0, "Name"))));
        Assert.Equal(4, Int16Value(Ok(Get(f0, "Type"))));
        Assert.Equal(4, Int32Value(Ok(Get(f0, "Size"))));

        DispatchObject f1 = Recover<DispatchObject>(Ok(Get(flds, "Item", 1)));
        Assert.Equal("Fm", TextValue(Ok(Get(f1, "Name"))));
        Assert.Equal(20, Int16Value(Ok(Get(f1, "Type"))));
        Assert.Equal(16, Int32Value(Ok(Get(f1, "Size"))));

        Ok(Method(db2, "Close"));
    }

    [Fact]
    public void Replay_r_q80_compact_complex_all_deleted_rows_accdb_end_to_end()
    {
        // evidence/r-q80-ready-gate/compact-complex-all-deleted-rows-accdb/r-q80-ready-gate.compact-complex-all-deleted-rows-accdb.d1d4396056.a1.json
        string srcPath = TempPath(".accdb");
        string dstPath = TempPath(".accdb");

        DatabaseObject db = CreateDaoDatabase(srcPath, DbVersion120);
        Ok(Method(db, "Execute", "CREATE TABLE TAllDel (ID COUNTER CONSTRAINT PK_TAllDel PRIMARY KEY, Name TEXT(20))", DbFailOnError));
        Ok(Method(db, "Execute", "CREATE TABLE TAllDelWhere (ID COUNTER CONSTRAINT PK_TAllDelWhere PRIMARY KEY, Name TEXT(20))", DbFailOnError));
        Ok(Method(db, "Execute", "CREATE TABLE TEmptyAfterEmptyInsert (ID COUNTER CONSTRAINT PK_TEmptyAfterEmptyInsert PRIMARY KEY, Name TEXT(20))", DbFailOnError));

        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tds, "Refresh"));
        foreach (string tableName in new[] { "TAllDel", "TAllDelWhere", "TEmptyAfterEmptyInsert" })
        {
            DispatchObject td = Recover<DispatchObject>(Ok(Get(tds, "Item", tableName)));
            DispatchObject flds = Recover<DispatchObject>(Ok(Get(td, "Fields")));
            DispatchObject f = Recover<DispatchObject>(Ok(Method(td, "CreateField", "Tags", DbComplexText)));
            Ok(Method(flds, "Append", f));
        }

        InsertComplexRows(db, "TAllDel", [("r1", "a"), ("r2", "b"), ("r3", "c")]);
        // Call 79: unfiltered DELETE FROM TAllDel (dbFailOnError=128)
        Ok(Method(db, "Execute", "DELETE FROM TAllDel", DbFailOnError));

        InsertComplexRows(db, "TAllDelWhere", [("w1", "x"), ("w2", "y"), ("w3", "z")]);
        // Call 128: filtered multi-row DELETE FROM TAllDelWhere WHERE ID > 0 (dbFailOnError=128)
        Ok(Method(db, "Execute", "DELETE FROM TAllDelWhere WHERE ID > 0", DbFailOnError));

        InsertPlainRows(db, "TEmptyAfterEmptyInsert", ["e1", "e2"]);
        // Call 142: filtered multi-row DELETE FROM TEmptyAfterEmptyInsert WHERE ID > 0 (dbFailOnError=128)
        Ok(Method(db, "Execute", "DELETE FROM TEmptyAfterEmptyInsert WHERE ID > 0", DbFailOnError));
        Ok(Method(db, "Close"));

        // Call 149: CompactDatabase
        DBEngineObject eng = CreateDaoEngine();
        Ok(Method(eng, "CompactDatabase", srcPath, dstPath));

        // Calls 154..167: Open compacted database read-only and verify COUNT(*) == 0 on all three tables.
        DatabaseObject dbr = OpenDaoPath(dstPath, readOnly: true);
        foreach (string tableName in new[] { "TAllDel", "TAllDelWhere", "TEmptyAfterEmptyInsert" })
        {
            DispatchObject rs = Recover<DispatchObject>(Ok(Method(dbr, "OpenRecordset", $"SELECT COUNT(*) AS C FROM {tableName}", DbOpenSnapshot)));
            DispatchObject rsf = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
            DispatchObject cFld = Recover<DispatchObject>(Ok(Get(rsf, "Item", 0)));
            Assert.Equal(0, Int32Value(Ok(Get(cFld, "Value"))));
            Ok(Method(rs, "Close"));
        }
        Ok(Method(dbr, "Close"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Replay_r_q50_ddl_multi_constraint_table_com_end_to_end(bool isAccdb)
    {
        // evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-accdb (43e345d671.a1)
        // evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-mdb (9aca92bcb7.a1)
        string dbPath = TempPath(isAccdb ? ".accdb" : ".mdb");
        DatabaseObject seed = CreateDaoDatabase(dbPath, isAccdb ? DbVersion120 : DbVersion40);
        Ok(Method(seed, "Close"));

        // Calls 17..25: ADO CREATE TABLE P (NOT NULL PK + NOT NULL UNIQUE) + 2 INSERTs.
        AdoConnectionObject cn0 = OpenAceConnection(dbPath, mode: 3);
        Ok(Method(cn0, "Execute", "CREATE TABLE P (ID LONG NOT NULL CONSTRAINT PK_P PRIMARY KEY, Code TEXT(10) NOT NULL CONSTRAINT UQ_P UNIQUE)", Missing(), AdCmdText | AdExecuteNoRecords));
        Ok(Method(cn0, "Execute", "INSERT INTO P (ID, Code) VALUES (1, 'p1')", Missing(), AdCmdText | AdExecuteNoRecords));
        Ok(Method(cn0, "Execute", "INSERT INTO P (ID, Code) VALUES (2, 'p2')", Missing(), AdCmdText | AdExecuteNoRecords));
        Ok(Method(cn0, "Close"));

        // Calls 41..56: ADO CREATE TABLE Child with PK + FK CASCADE + DEFAULT + UNIQUE + CHECK.
        AdoConnectionObject cn1 = OpenAceConnection(dbPath, mode: 3);
        Ok(Method(
            cn1,
            "Execute",
            "CREATE TABLE Child (ID LONG NOT NULL CONSTRAINT PK_Child PRIMARY KEY, PID LONG NOT NULL CONSTRAINT FK_Child_P REFERENCES P(ID) ON DELETE CASCADE ON UPDATE CASCADE, Code TEXT(20) NOT NULL DEFAULT 'def' CONSTRAINT UQ_Child_Code UNIQUE, Score LONG NOT NULL DEFAULT 10, CONSTRAINT CK_Child_Score CHECK (Score >= 0 AND Score <= 100))",
            Missing(),
            AdCmdText | AdExecuteNoRecords));
        Ok(Method(cn1, "Close"));

        // Calls 62..81: DAO read-only inspection of Child fields, indexes (3), and Relations (1, Attributes=4352).
        DatabaseObject dbro = OpenDaoPath(dbPath, readOnly: true);
        DispatchObject tds = Recover<DispatchObject>(Ok(Get(dbro, "TableDefs")));
        DispatchObject tdc = Recover<DispatchObject>(Ok(Get(tds, "Item", "Child")));
        Assert.Equal("", TextValue(Ok(Get(tdc, "ValidationRule"))));
        DispatchObject ixs = Recover<DispatchObject>(Ok(Get(tdc, "Indexes")));
        Assert.Equal(3, Int16Value(Ok(Get(ixs, "Count"))));
        DispatchObject rels = Recover<DispatchObject>(Ok(Get(dbro, "Relations")));
        Assert.Equal(1, Int16Value(Ok(Get(rels, "Count"))));
        DispatchObject rel0 = Recover<DispatchObject>(Ok(Get(rels, "Item", 0)));
        Assert.Equal("FK_Child_P", TextValue(Ok(Get(rel0, "Name"))));
        Assert.Equal(4352, Int32Value(Ok(Get(rel0, "Attributes"))));
        Ok(Method(dbro, "Close"));

        // Calls 93..144: ADO enforcement (defaults, 3316 CHECK, 3022 UNIQUE, 3201 FK, cascade UPDATE/DELETE, SELECT).
        AdoConnectionObject cn2 = OpenAceConnection(dbPath, mode: 3);
        try
        {
            Ok(Method(cn2, "Execute", "INSERT INTO Child (ID, PID) VALUES (1, 1)", Missing(), AdCmdText | AdExecuteNoRecords));
            Ok(Method(cn2, "Execute", "INSERT INTO Child (ID, PID, Code, Score) VALUES (2, 2, 'c2', 50)", Missing(), AdCmdText | AdExecuteNoRecords));

            Failure chkFail = Fail(Method(cn2, "Execute", "INSERT INTO Child (ID, PID, Code, Score) VALUES (3, 1, 'badchk', -1)", Missing(), AdCmdText | AdExecuteNoRecords));
            Assert.Equal(AdoObject.HResultFail, chkFail.Scode);
            AssertAdoError0(cn2, AdoObject.HResultFail, "3316", -541462135, "One or more values are prohibited by the validation rule 'CK_Child_Score' set for 'Child'. Enter a value that the expression for this field can accept.");
            ClearAdoErrors(cn2);

            Failure uqFail = Fail(Method(cn2, "Execute", "INSERT INTO Child (ID, PID, Code, Score) VALUES (4, 1, 'def', 20)", Missing(), AdCmdText | AdExecuteNoRecords));
            Assert.Equal(AdoObject.HResultFail, uqFail.Scode);
            AssertAdoError0(cn2, AdoObject.HResultFail, "3022", -105121349, "The changes you requested to the table were not successful because they would create duplicate values in the index, primary key, or relationship. Change the data in the field or fields that contain duplicate data, remove the index, or redefine the index to permit duplicate entries and try again.");
            ClearAdoErrors(cn2);

            Failure fkFail = Fail(Method(cn2, "Execute", "INSERT INTO Child (ID, PID, Code, Score) VALUES (5, 99, 'badfk', 20)", Missing(), AdCmdText | AdExecuteNoRecords));
            Assert.Equal(AdoObject.HResultFail, fkFail.Scode);
            AssertAdoError0(cn2, AdoObject.HResultFail, "3201", -535037517, "You cannot add or change a record because a related record is required in table 'P'.");
            ClearAdoErrors(cn2);

            Ok(Method(cn2, "Execute", "UPDATE P SET ID = 10 WHERE ID = 1", Missing(), AdCmdText | AdExecuteNoRecords));
            Ok(Method(cn2, "Execute", "DELETE FROM P WHERE ID = 2", Missing(), AdCmdText | AdExecuteNoRecords));

            AdoRecordsetObject rs = Recover<AdoRecordsetObject>(Ok(Method(cn2, "Execute", "SELECT ID, PID, Code, Score FROM Child ORDER BY ID")));
            Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
            DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
            Assert.Equal(1, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(flds, "Item", 0))), "Value"))));
            Assert.Equal(10, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(flds, "Item", 1))), "Value"))));
            Assert.Equal("def", TextValue(Ok(Get(Recover<DispatchObject>(Ok(Get(flds, "Item", 2))), "Value"))));
            Assert.Equal(10, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(flds, "Item", 3))), "Value"))));
            Ok(Method(rs, "MoveNext"));
            Assert.True(BoolValue(Ok(Get(rs, "EOF"))));
            Ok(Method(rs, "Close"));
        }
        finally
        {
            Ok(Method(cn2, "Close"));
        }
    }

    private void InsertComplexRows(DatabaseObject db, string tableName, (string Name, string Tag)[] rows)
    {
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", tableName, DbOpenDynaset)));
        DispatchObject rf = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject rn = Recover<DispatchObject>(Ok(Get(rf, "Item", "Name")));
        DispatchObject rt = Recover<DispatchObject>(Ok(Get(rf, "Item", "Tags")));
        foreach ((string name, string tag) in rows)
        {
            Ok(Method(rs, "AddNew"));
            Ok(Put(rn, "Value", name));
            DispatchObject child = Recover<DispatchObject>(Ok(Get(rt, "Value")));
            DispatchObject cf = Recover<DispatchObject>(Ok(Get(child, "Fields")));
            DispatchObject cv = Recover<DispatchObject>(Ok(Get(cf, "Item", "Value")));
            Ok(Method(child, "AddNew"));
            Ok(Put(cv, "Value", tag));
            Ok(Method(child, "Update"));
            Ok(Method(child, "Close"));
            Ok(Method(rs, "Update"));
        }
        Ok(Method(rs, "Close"));
    }

    private void InsertPlainRows(DatabaseObject db, string tableName, string[] names)
    {
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", tableName, DbOpenDynaset)));
        DispatchObject rf = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject rn = Recover<DispatchObject>(Ok(Get(rf, "Item", "Name")));
        foreach (string name in names)
        {
            Ok(Method(rs, "AddNew"));
            Ok(Put(rn, "Value", name));
            Ok(Method(rs, "Update"));
        }
        Ok(Method(rs, "Close"));
    }

    private void AssertAdoError0(AdoConnectionObject cn, int number, string sqlState, int nativeError, string description)
    {
        DispatchObject errs = Recover<DispatchObject>(Ok(Get(cn, "Errors")));
        Assert.Equal(1, Int32Value(Ok(Get(errs, "Count"))));
        DispatchObject err0 = Recover<DispatchObject>(Ok(Get(errs, "Item", 0)));
        Assert.Equal(number, Int32Value(Ok(Get(err0, "Number"))));
        Assert.Equal(sqlState, TextValue(Ok(Get(err0, "SQLState"))));
        Assert.Equal(nativeError, Int32Value(Ok(Get(err0, "NativeError"))));
        Assert.Equal(description, TextValue(Ok(Get(err0, "Description"))));
    }

    private void ClearAdoErrors(AdoConnectionObject cn)
    {
        DispatchObject errs = Recover<DispatchObject>(Ok(Get(cn, "Errors")));
        Ok(Method(errs, "Clear"));
    }
}
