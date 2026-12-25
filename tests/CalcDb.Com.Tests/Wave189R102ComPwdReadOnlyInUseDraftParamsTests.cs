using AdoCommandObject = CalcDb.Com.Ado.CommandObject;
using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Foundation;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 189 Track 2 COM regression tests covering all four <c>r-q102-ready-gate</c> deliverables across ACCDB and Jet 4 MDB:
/// <list type="bullet">
/// <item><c>Database.NewPassword</c> error and state matrix (<c>evidence/r-q102-ready-gate/pwd-newpassword-and-compact-fragmented-accdb-mdb</c> <c>7874121c9e.a1</c>).</item>
/// <item>Read-only <c>OpenDatabase(path, False, True)</c> 4-way error split and external <c>IN '...'</c> DML/SELECT <c>3251</c>
/// (<c>evidence/r-q102-ready-gate/action-joined-readonly-and-external-in-accdb-mdb</c> <c>8d25b5407e.a1</c>).</item>
/// <item>Same-process table-in-use DDL precedence (<c>3211</c> across table-type/dynaset/snapshot) and draft <c>Field</c> property mutations
/// (<c>evidence/r-q102-ready-gate/ddl-txn-overlay-inuse-and-draft-props-accdb-mdb</c> <c>6ca1ce97e1.a1</c>).</item>
/// <item>Parameter markers (<c>?</c>, <c>[p1]</c>, mixed, <c>PARAMETERS</c>) in DAO <c>QueryDef</c> and ADO <c>Command</c>
/// (<c>evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb</c> <c>3ecc609562.a1</c>).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave189R102ComPwdReadOnlyInUseDraftParamsTests : ComManagedTestBase
{
    private const int DbFailOnError = 128;

    private static void AssertDaoError(CallResult result, int expectedNumber, string expectedSource, string expectedDescription)
    {
        Failure f = Fail(result);
        Assert.Equal(FailureKind.Dao, f.Kind);
        Assert.Equal(expectedNumber, f.Number);
        Assert.Equal(expectedSource, f.Source);
        Assert.Equal(expectedDescription, f.Description);
    }

    private static void AssertNotModelled(CallResult result, string expectedPrefix)
    {
        Failure f = Fail(result);
        Assert.Equal(FailureKind.NotModelled, f.Kind);
        Assert.StartsWith(expectedPrefix, f.Description, StringComparison.Ordinal);
    }

    private List<object?[]> ReadDaoRows(DatabaseObject db, string sql)
    {
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", sql, DbOpenSnapshot)));
        try
        {
            DispatchObject fields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
            int fieldCount = Int16Value(Ok(Get(fields, "Count")));
            List<object?[]> rows = [];
            while (!BoolValue(Ok(Get(rs, "EOF"))))
            {
                object?[] row = new object?[fieldCount];
                for (int i = 0; i < fieldCount; i++)
                {
                    DispatchObject f = Item(fields, i);
                    CallResult val = Ok(Get(f, "Value"));
                    VarType vt = val.HasScalar ? (VarType)val.Scalar.Vt : val.Value?.Type ?? VarType.Empty;
                    row[i] = vt switch
                    {
                        VarType.Null or VarType.Empty => null,
                        VarType.I4 => Int32Value(val),
                        VarType.I2 => Int16Value(val),
                        VarType.Bstr => TextValue(val),
                        VarType.Bool => BoolValue(val),
                        _ => vt.ToString(),
                    };
                }
                rows.Add(row);
                Ok(Method(rs, "MoveNext"));
            }
            return rows;
        }
        finally
        {
            Ok(Method(rs, "Close"));
        }
    }

    // -------------------------------------------------------------------------
    // 1. Database.NewPassword error & state matrix (7874121c9e.a1)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void R102_NewPassword_ErrorAndStateMatrix_MatchesAce16_AccdbAndMdb(bool isMdb)
    {
        // evidence/r-q102-ready-gate/pwd-newpassword-and-compact-fragmented-accdb-mdb (7874121c9e.a1 calls 3-94 ACCDB, 95-162 MDB).
        string path = TempPath(isMdb ? ".mdb" : ".accdb");
        int dbVersion = isMdb ? DbVersion40 : DbVersion120;
        DBEngineObject eng = CreateDaoEngine();

        DatabaseObject initDb = CreateDaoDatabase(path, dbVersion);
        Ok(Method(initDb, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, S TEXT(40))", DbFailOnError));
        Ok(Method(initDb, "Execute", "INSERT INTO T (ID, S) VALUES (1, 'alpha')", DbFailOnError));
        Ok(Method(initDb, "Execute", "INSERT INTO T (ID, S) VALUES (2, 'beta')", DbFailOnError));
        Ok(Method(initDb, "Execute", "INSERT INTO T (ID, S) VALUES (3, 'gamma')", DbFailOnError));
        Ok(Method(initDb, "Close"));

        // Shared open -> DAO 3621 (DAO.Database).
        DatabaseObject shDb = OpenDaoPath(path, exclusive: false, readOnly: false);
        AssertDaoError(
            Method(shDb, "NewPassword", "", "pw1"),
            3621,
            "DAO.Database",
            "Cannot change password on a shared open database.");
        Ok(Method(shDb, "Close"));

        // Read-only exclusive open -> DAO 3027 (DAO.Database; recorded on ACCDB in 7874121c9e.a1 calls 21-22).
        if (!isMdb)
        {
            DatabaseObject roDb = OpenDaoPath(path, exclusive: true, readOnly: true);
            AssertDaoError(
                Method(roDb, "NewPassword", "", "pw1"),
                3027,
                "DAO.Database",
                DaoErrors.ReadOnly);
            Ok(Method(roDb, "Close"));
        }

        // Exclusive read/write open: wrong old password -> 3031; 21-char new password -> 3031; 20-char max succeeds.
        DatabaseObject exDb = OpenDaoPath(path, exclusive: true, readOnly: false);
        AssertDaoError(Method(exDb, "NewPassword", "wrong", "pw1"), 3031, "DAO.Database", "Not a valid password.");
        AssertDaoError(Method(exDb, "NewPassword", "", "123456789012345678901"), 3031, "DAO.Database", "Not a valid password.");
        Ok(Method(exDb, "NewPassword", "", "12345678901234567890"));
        Ok(Method(exDb, "Close"));

        // Reopen with 20-char password, read rows, clear back to "".
        DatabaseObject db20 = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", path, true, false, ";pwd=12345678901234567890")));
        List<object?[]> rows20 = ReadDaoRows(db20, "SELECT ID, S FROM T ORDER BY ID");
        Assert.Equal(3, rows20.Count);
        Assert.Equal("alpha", rows20[0][1]);
        Assert.Equal("gamma", rows20[2][1]);
        Ok(Method(db20, "NewPassword", "12345678901234567890", ""));
        Ok(Method(db20, "Close"));

        // Full roundtrip: "" -> "pw1" -> "pw2" -> "", with wrong/missing reopen failing 3031 from DAO.Workspace.
        DatabaseObject s1 = OpenDaoPath(path, exclusive: true, readOnly: false);
        Ok(Method(s1, "NewPassword", "", "pw1"));
        Ok(Method(s1, "Close"));

        AssertDaoError(Method(eng, "OpenDatabase", path, false, true), 3031, "DAO.Workspace", "Not a valid password.");
        AssertDaoError(Method(eng, "OpenDatabase", path, false, true, ";pwd=nope"), 3031, "DAO.Workspace", "Not a valid password.");

        DatabaseObject s2 = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", path, true, false, ";pwd=pw1")));
        Assert.Equal(3, ReadDaoRows(s2, "SELECT ID, S FROM T ORDER BY ID").Count);
        AssertDaoError(Method(s2, "NewPassword", "bad", "pw2"), 3031, "DAO.Database", "Not a valid password.");
        Ok(Method(s2, "NewPassword", "pw1", "pw2"));
        Ok(Method(s2, "Close"));

        AssertDaoError(Method(eng, "OpenDatabase", path, false, true, ";pwd=pw1"), 3031, "DAO.Workspace", "Not a valid password.");

        DatabaseObject s3 = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", path, true, false, ";pwd=pw2")));
        Assert.Equal(3, ReadDaoRows(s3, "SELECT ID, S FROM T ORDER BY ID").Count);
        Ok(Method(s3, "NewPassword", "pw2", ""));
        Ok(Method(s3, "Close"));

        DatabaseObject cleared = OpenDaoPath(path, exclusive: false, readOnly: true);
        List<object?[]> finalRows = ReadDaoRows(cleared, "SELECT ID, S FROM T ORDER BY ID");
        Assert.Equal(3, finalRows.Count);
        Assert.Equal("beta", finalRows[1][1]);
        Ok(Method(cleared, "Close"));
    }

    // -------------------------------------------------------------------------
    // 2. Read-only 4-way error split & external IN '...' 3251 (8d25b5407e.a1)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void R102_ReadOnlyFourWaySplitAndExternalIn3251_MatchesAce16_AccdbAndMdb(bool isMdb)
    {
        // evidence/r-q102-ready-gate/action-joined-readonly-and-external-in-accdb-mdb (8d25b5407e.a1 calls 124-192 ACCDB, 292-360 MDB).
        string ext = isMdb ? ".mdb" : ".accdb";
        int dbVersion = isMdb ? DbVersion40 : DbVersion120;
        string mainPath = TempPath(ext);
        string extPath = TempPath(ext);

        DatabaseObject mainInit = CreateDaoDatabase(mainPath, dbVersion);
        Ok(Method(mainInit, "Execute", "CREATE TABLE A (ID LONG CONSTRAINT PK_A PRIMARY KEY, K LONG, V LONG, Label TEXT(20))", DbFailOnError));
        Ok(Method(mainInit, "Execute", "INSERT INTO A (ID, K, V, Label) VALUES (1, 10, 100, 'a1')", DbFailOnError));
        Ok(Method(mainInit, "Execute", "INSERT INTO A (ID, K, V, Label) VALUES (2, 20, 200, 'a2')", DbFailOnError));
        Ok(Method(mainInit, "Execute", "INSERT INTO A (ID, K, V, Label) VALUES (3, 30, 300, 'a3')", DbFailOnError));
        Ok(Method(mainInit, "Close"));

        DatabaseObject extInit = CreateDaoDatabase(extPath, dbVersion);
        Ok(Method(extInit, "Execute", "CREATE TABLE ExtT (ID LONG CONSTRAINT PK_ExtT PRIMARY KEY, V LONG, S TEXT(20))", DbFailOnError));
        Ok(Method(extInit, "Execute", "INSERT INTO ExtT (ID, V, S) VALUES (1, 10, 'e1')", DbFailOnError));
        Ok(Method(extInit, "Execute", "INSERT INTO ExtT (ID, V, S) VALUES (2, 20, 'e2')", DbFailOnError));
        Ok(Method(extInit, "Execute", "INSERT INTO ExtT (ID, V, S) VALUES (3, 30, 'e3')", DbFailOnError));
        Ok(Method(extInit, "Close"));

        // Part A: Shared read-only OpenDatabase(path, False, True) 4-way split (calls 125-162 ACCDB, 293-330 MDB).
        DatabaseObject roDb = OpenDaoPath(mainPath, exclusive: false, readOnly: true);
        AssertDaoError(Method(roDb, "Execute", "INSERT INTO A (ID, K, V, Label) VALUES (99, 99, 99, 'ro')", DbFailOnError),
            3073, "DAO.Database", "Operation must use an updateable query.");
        AssertDaoError(Method(roDb, "Execute", "UPDATE A SET V = 999 WHERE ID = 1", DbFailOnError),
            3073, "DAO.Database", "Operation must use an updateable query.");
        AssertDaoError(Method(roDb, "Execute", "DELETE FROM A WHERE ID = 1", DbFailOnError),
            3086, "DAO.Database", "Could not delete from specified tables.");
        AssertDaoError(Method(roDb, "Execute", "SELECT * INTO A_Copy FROM A", DbFailOnError),
            3027, "DAO.Database", DaoErrors.ReadOnly);
        AssertDaoError(Method(roDb, "Execute", "CREATE TABLE RO_New (ID LONG)", DbFailOnError),
            3370, "DAO.Database", "Cannot modify the design of table 'RO_New'. It is in a read-only database.");
        AssertDaoError(Method(roDb, "Execute", "ALTER TABLE A ADD COLUMN RO_Col LONG", DbFailOnError),
            3370, "DAO.Database", "Cannot modify the design of table 'A'. It is in a read-only database.");
        AssertDaoError(Method(roDb, "Execute", "DROP TABLE A", DbFailOnError),
            3370, "DAO.Database", "Cannot modify the design of table 'A'. It is in a read-only database.");
        AssertDaoError(Method(roDb, "Execute", "CREATE INDEX IX_A_K ON A (K)", DbFailOnError),
            3370, "DAO.Database", "Cannot modify the design of table 'A'. It is in a read-only database.");

        DispatchObject roTd = Recover<DispatchObject>(Ok(Method(roDb, "CreateTableDef", "RO_Td")));
        DispatchObject roFld = Recover<DispatchObject>(Ok(Method(roTd, "CreateField", "ID", 4)));
        Ok(Method(Recover<DispatchObject>(Ok(Get(roTd, "Fields"))), "Append", roFld));
        DispatchObject roTds = Recover<DispatchObject>(Ok(Get(roDb, "TableDefs")));
        AssertDaoError(Method(roTds, "Append", roTd), 3027, "DAO.TableDefs", DaoErrors.ReadOnly);
        Ok(Method(roDb, "Close"));

        // Negative boundary: exclusive read-only TableDefs.Append stays refused (unrecorded).
        DatabaseObject exRoDb = OpenDaoPath(mainPath, exclusive: true, readOnly: true);
        DispatchObject exRoTd = Recover<DispatchObject>(Ok(Method(exRoDb, "CreateTableDef", "RO_ExTd")));
        DispatchObject exRoFld = Recover<DispatchObject>(Ok(Method(exRoTd, "CreateField", "ID", 4)));
        Ok(Method(Recover<DispatchObject>(Ok(Get(exRoTd, "Fields"))), "Append", exRoFld));
        Failure exRoAppendFail = Fail(Method(Recover<DispatchObject>(Ok(Get(exRoDb, "TableDefs"))), "Append", exRoTd));
        Assert.Equal(FailureKind.NotImplemented, exRoAppendFail.Kind);
        Ok(Method(exRoDb, "Close"));

        // Part B: External IN '<file>' DML + SELECT -> 3251 with RecordsAffected=0 and target unchanged (calls 173-192, 341-360).
        DatabaseObject rwDb = OpenDaoPath(mainPath, exclusive: false, readOnly: false);
        AssertDaoError(Method(rwDb, "Execute", $"INSERT INTO ExtT (ID, V, S) IN '{extPath}' VALUES (4, 40, 'e4')", DbFailOnError),
            3251, "DAO.Database", DaoErrors.NotSupportedForType);
        Assert.Equal(0, Int32Value(Ok(Get(rwDb, "RecordsAffected"))));

        AssertDaoError(Method(rwDb, "Execute", $"INSERT INTO ExtT (ID, V, S) IN '{extPath}' SELECT ID + 10, V, Label FROM A WHERE ID <= 2", DbFailOnError),
            3251, "DAO.Database", DaoErrors.NotSupportedForType);
        Assert.Equal(0, Int32Value(Ok(Get(rwDb, "RecordsAffected"))));

        AssertDaoError(Method(rwDb, "Execute", $"UPDATE ExtT IN '{extPath}' SET V = V + 5, S = 'upd' WHERE ID = 1", DbFailOnError),
            3251, "DAO.Database", DaoErrors.NotSupportedForType);
        Assert.Equal(0, Int32Value(Ok(Get(rwDb, "RecordsAffected"))));

        AssertDaoError(Method(rwDb, "Execute", $"DELETE FROM ExtT IN '{extPath}' WHERE ID = 2", DbFailOnError),
            3251, "DAO.Database", DaoErrors.NotSupportedForType);
        Assert.Equal(0, Int32Value(Ok(Get(rwDb, "RecordsAffected"))));

        AssertDaoError(Method(rwDb, "Execute", $"SELECT ID, V, Label INTO ExtT2 IN '{extPath}' FROM A WHERE ID <= 3", DbFailOnError),
            3251, "DAO.Database", DaoErrors.NotSupportedForType);
        Assert.Equal(0, Int32Value(Ok(Get(rwDb, "RecordsAffected"))));

        AssertDaoError(Method(rwDb, "OpenRecordset", $"SELECT ID, V, S FROM ExtT IN '{extPath}' ORDER BY ID", DbOpenSnapshot),
            3251, "DAO.Database", DaoErrors.NotSupportedForType);

        // Negative boundaries: options=0, WHERE-less DELETE IN, and missing local source table stay refused by name.
        AssertNotModelled(Method(rwDb, "Execute", $"DELETE FROM ExtT IN '{extPath}' WHERE ID = 2", 0), "NotModelled.ExternalDatabaseAction");
        AssertNotModelled(Method(rwDb, "Execute", $"DELETE FROM ExtT IN '{extPath}'", DbFailOnError), "NotModelled.ExternalDatabaseAction");
        AssertNotModelled(Method(rwDb, "Execute", $"SELECT ID, V, Label INTO ExtT2 IN '{extPath}' FROM A WHERE ID <= 3", 0), "NotModelled.ExternalDatabase");
        AssertNotModelled(Method(rwDb, "Execute", $"SELECT ID, V, Label INTO ExtT2 IN '{extPath}' FROM NoSuchLocal WHERE ID <= 3", DbFailOnError), "NotModelled.ExternalDatabase");
        AssertNotModelled(Method(rwDb, "Execute", $"INSERT INTO ExtT (ID, V, S) IN '{extPath}' SELECT ID, V, Label FROM NoSuchLocal WHERE ID <= 2", DbFailOnError), "NotModelled.ExternalDatabaseAction");
        Ok(Method(rwDb, "Close"));

        // Target DB remained completely unchanged.
        DatabaseObject extChk = OpenDaoPath(extPath, exclusive: false, readOnly: true);
        List<object?[]> extRows = ReadDaoRows(extChk, "SELECT ID, V, S FROM ExtT ORDER BY ID");
        Assert.Equal(3, extRows.Count);
        Assert.Equal(10, extRows[0][1]);
        Assert.Equal("e2", extRows[1][2]);
        Assert.Equal(30, extRows[2][1]);
        Ok(Method(extChk, "Close"));
    }

    // -------------------------------------------------------------------------
    // 3A. Same-process Table-In-Use DDL precedence 3211 (6ca1ce97e1.a1)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void R102_TableInUseDdlPrecedence3211_TableDynasetSnapshot_MatchesAce16_AccdbAndMdb(bool isMdb)
    {
        // evidence/r-q102-ready-gate/ddl-txn-overlay-inuse-and-draft-props-accdb-mdb (6ca1ce97e1.a1 calls 112-151 ACCDB, 270-288 MDB).
        string path = TempPath(isMdb ? ".mdb" : ".accdb");
        DatabaseObject db = CreateDaoDatabase(path, isMdb ? DbVersion40 : DbVersion120);
        Ok(Method(db, "Execute", "CREATE TABLE TUse (ID LONG CONSTRAINT PK_TUse PRIMARY KEY, A LONG, B TEXT(20))", DbFailOnError));
        Ok(Method(db, "Execute", "CREATE INDEX IX_TUse_A ON TUse (A)", DbFailOnError));
        Ok(Method(db, "Execute", "INSERT INTO TUse (ID, A, B) VALUES (1, 10, 'x')", DbFailOnError));
        Ok(Method(db, "Execute", "INSERT INTO TUse (ID, A, B) VALUES (2, 20, 'y')", DbFailOnError));
        Ok(Method(db, "Close"));

        DatabaseObject d = OpenDaoPath(path, exclusive: false, readOnly: false);
        DispatchObject tds = Recover<DispatchObject>(Ok(Get(d, "TableDefs")));
        string inUseMsg = DaoErrors.TableInUse("TUse");

        // ACCDB recorded all three holders (table-type 1, dynaset 2, SELECT snapshot 4) across all 8 DDL ops (calls 117-146);
        // Jet 4 MDB recorded table-type (1) across ADD/DROP indexed/DROP INDEX/DROP TABLE/TableDefs.Delete (calls 275-280)
        // and SELECT snapshot (4) for ADD COLUMN / DROP TABLE (calls 283-286).
        (string Source, int RsType, bool FullMatrixRecorded)[] holders = isMdb
            ? [
                ("TUse", DbOpenTable, true),
                ("SELECT * FROM TUse", DbOpenSnapshot, false),
            ]
            : [
                ("TUse", DbOpenTable, true),
                ("SELECT * FROM TUse", DbOpenDynaset, true),
                ("SELECT * FROM TUse", DbOpenSnapshot, true),
            ];

        foreach ((string source, int rsType, bool fullMatrixRecorded) in holders)
        {
            DispatchObject rs = Recover<DispatchObject>(Ok(Method(d, "OpenRecordset", source, rsType)));
            AssertDaoError(Method(d, "Execute", "ALTER TABLE TUse ADD COLUMN C LONG", DbFailOnError), 3211, "DAO.Database", inUseMsg);
            AssertDaoError(Method(d, "Execute", "DROP TABLE TUse", DbFailOnError), 3211, "DAO.Database", inUseMsg);
            if (fullMatrixRecorded)
            {
                AssertDaoError(Method(d, "Execute", "ALTER TABLE TUse DROP COLUMN B", DbFailOnError), 3211, "DAO.Database", inUseMsg);
                AssertDaoError(Method(d, "Execute", "ALTER TABLE TUse DROP COLUMN A", DbFailOnError), 3211, "DAO.Database", inUseMsg);
                AssertDaoError(Method(d, "Execute", "ALTER TABLE TUse DROP COLUMN NoSuchCol", DbFailOnError), 3211, "DAO.Database", inUseMsg);
                AssertDaoError(Method(d, "Execute", "CREATE INDEX IX_TUse_B ON TUse (B)", DbFailOnError), 3211, "DAO.Database", inUseMsg);
                AssertDaoError(Method(d, "Execute", "DROP INDEX IX_TUse_A ON TUse", DbFailOnError), 3211, "DAO.Database", inUseMsg);
                AssertDaoError(Method(tds, "Delete", "TUse"), 3211, "DAO.TableDefs", inUseMsg);
            }
            else
            {
                // Unrecorded Jet 4 MDB snapshot TableDefs.Delete and DROP COLUMN <indexed> stay refused by name.
                AssertNotModelled(Method(d, "Execute", "ALTER TABLE TUse DROP COLUMN A", DbFailOnError), "NotModelled.DdlTableInUsePrecedence");
                AssertNotModelled(Method(tds, "Delete", "TUse"), "NotModelled.TableDefsDeleteInUse");
            }
            Ok(Method(rs, "Close"));
        }

        // Once all cursors are closed: DROP COLUMN A -> 3280; DROP TABLE NoSuchTable -> 3376.
        AssertDaoError(
            Method(d, "Execute", "ALTER TABLE TUse DROP COLUMN A", DbFailOnError),
            3280,
            "DAO.Database",
            "Cannot delete a field that is part of an index or is needed by the system.");
        AssertDaoError(
            Method(d, "Execute", "DROP TABLE NoSuchTable", DbFailOnError),
            3376,
            "DAO.Database",
            "Table 'NoSuchTable' does not exist.");

        Ok(Method(d, "Close"));
    }

    // -------------------------------------------------------------------------
    // 3B. Draft Field Property Mutations (6ca1ce97e1.a1)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void R102_DraftFieldPropertyMutations_PreAndPostAppend_MatchesAce16_AccdbAndMdb(bool isMdb)
    {
        // evidence/r-q102-ready-gate/ddl-txn-overlay-inuse-and-draft-props-accdb-mdb (6ca1ce97e1.a1 calls 158-212 ACCDB, 289-316 MDB).
        string path = TempPath(isMdb ? ".mdb" : ".accdb");
        DatabaseObject init = CreateDaoDatabase(path, isMdb ? DbVersion40 : DbVersion120);
        Ok(Method(init, "Close"));

        DatabaseObject d = OpenDaoPath(path, exclusive: false, readOnly: false);
        DispatchObject td = Recover<DispatchObject>(Ok(Method(d, "CreateTableDef", "DraftT")));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(td, "Fields")));

        // Text field S1: default reads, pre-Fields.Append mutations incl. Size=300 and Type 10->12->10.
        DispatchObject f1 = Recover<DispatchObject>(Ok(Method(td, "CreateField", "S1", 10, 30)));
        Assert.Equal("", TextValue(Ok(Get(f1, "DefaultValue"))));
        Assert.Equal("", TextValue(Ok(Get(f1, "ValidationRule"))));
        Assert.Equal("", TextValue(Ok(Get(f1, "ValidationText"))));
        Assert.False(BoolValue(Ok(Get(f1, "Required"))));
        Assert.False(BoolValue(Ok(Get(f1, "AllowZeroLength"))));
        Assert.Equal((short)0, Int16Value(Ok(Get(f1, "OrdinalPosition"))));
        Assert.Equal(0, Int32Value(Ok(Get(f1, "Attributes"))));
        Assert.Equal(30, Int32Value(Ok(Get(f1, "Size"))));

        Ok(Put(f1, "DefaultValue", "'abc'"));
        Ok(Put(f1, "ValidationRule", "<>'bad'"));
        Ok(Put(f1, "ValidationText", "not bad"));
        Ok(Put(f1, "Required", true));
        Ok(Put(f1, "AllowZeroLength", true));
        Ok(Put(f1, "OrdinalPosition", (short)(isMdb ? 1 : 2)));
        Ok(Put(f1, "Size", 50));
        if (!isMdb)
        {
            Ok(Put(f1, "Attributes", 2));
            Ok(Put(f1, "Size", 300));
        }
        else
        {
            // Unrecorded Jet 4 MDB Text Size > 255 stays refused by name.
            AssertNotModelled(Put(f1, "Size", 300), "NotModelled.DraftFieldSizePut");
        }
        Ok(Put(f1, "Type", (short)12));
        Ok(Put(f1, "Type", (short)10));
        Ok(Put(f1, "Size", 45));

        // Post-Fields.Append, pre-TableDefs.Append mutations on S1 (recorded on ACCDB calls 182-184; MDB Size stays refused).
        Ok(Method(flds, "Append", f1));
        if (!isMdb)
        {
            Ok(Put(f1, "Size", 60));
            Ok(Put(f1, "DefaultValue", "'def'"));
            Ok(Put(f1, "OrdinalPosition", (short)1));
        }
        else
        {
            AssertNotModelled(Put(f1, "Size", 60), "NotModelled.DraftFieldSizePut");
        }
        AssertNotModelled(Put(f1, "Type", (short)12), "NotModelled.DraftFieldType");

        // Long AutoNumber field ID: OrdinalPosition=0 reorders ahead of S1; ACCDB records Size=8 -> 4, AllowZeroLength -> 3219, Type=999 -> 3259.
        DispatchObject f0 = Recover<DispatchObject>(Ok(Method(td, "CreateField", "ID", 4)));
        Ok(Put(f0, "Attributes", 17));
        Ok(Put(f0, "OrdinalPosition", (short)0));
        if (!isMdb)
        {
            Ok(Put(f0, "Size", 8));
            AssertDaoError(Put(f0, "AllowZeroLength", true), 3219, "DAO.Field", DaoErrors.InvalidOperation);
            AssertDaoError(Put(f0, "Type", (short)999), 3259, "DAO.Field", DaoErrors.InvalidFieldType);
        }
        else
        {
            AssertNotModelled(Put(f0, "Size", 8), "NotModelled.DraftFieldSizePut");
            AssertNotModelled(Put(f0, "Type", (short)999), "NotModelled.DraftFieldType");
        }
        Ok(Method(flds, "Append", f0));

        // Long field N2: OrdinalPosition=2 (note: Required=True on DAO-appended Long is a CalcDb.Catalog SchemaWriter.cs:1107 dependency).
        DispatchObject f2 = Recover<DispatchObject>(Ok(Method(td, "CreateField", "N2", 4)));
        Ok(Put(f2, "DefaultValue", "42"));
        Ok(Put(f2, "ValidationRule", ">0"));
        Ok(Put(f2, "ValidationText", "pos"));
        Ok(Put(f2, "OrdinalPosition", (short)2));
        Ok(Method(flds, "Append", f2));

        // Negative boundaries: Size <= 0 and non-integer VARIANT Size/Type stay refused.
        DispatchObject fNeg = Recover<DispatchObject>(Ok(Method(td, "CreateField", "Neg", 10, 10)));
        AssertNotModelled(Put(fNeg, "Size", 0), "NotModelled.DraftFieldSizePut");
        AssertNotModelled(Put(fNeg, "Size", -5), "NotModelled.DraftFieldSizePut");
        AssertNotModelled(Put(fNeg, "Size", "50"), "NotModelled.DraftFieldSizePut");
        AssertNotModelled(Put(fNeg, "Type", "999"), "NotModelled.DraftFieldType");

        // TableDefs.Append persists table.
        DispatchObject tds = Recover<DispatchObject>(Ok(Get(d, "TableDefs")));
        Ok(Method(tds, "Append", td));

        // Negative boundary: attached TableDef.CreateField unappended Field.Size/Type=12 stay refused.
        DispatchObject liveTd = Item(tds, "DraftT");
        DispatchObject attachedNewFld = Recover<DispatchObject>(Ok(Method(liveTd, "CreateField", "ExtraTxt", 10, 20)));
        AssertNotModelled(Put(attachedNewFld, "Size", 40), "NotModelled.DraftFieldSizePut");
        AssertNotModelled(Put(attachedNewFld, "Type", (short)12), "NotModelled.DraftFieldType");

        // Verify draft Long Field.Required=True: ACCDB now persists Required=True via SchemaWriter (r-q102 6ca1ce97e1.a1 calls 192-201),
        // while Jet 4 MDB still refuses honestly as unrecorded.
        DispatchObject tdReqLong = Recover<DispatchObject>(Ok(Method(d, "CreateTableDef", "DraftReqLong")));
        DispatchObject fReqLong = Recover<DispatchObject>(Ok(Method(tdReqLong, "CreateField", "N2", 4)));
        Ok(Put(fReqLong, "Required", true));
        Assert.True(BoolValue(Ok(Get(fReqLong, "Required"))));
        Ok(Method(Recover<DispatchObject>(Ok(Get(tdReqLong, "Fields"))), "Append", fReqLong));
        if (!isMdb)
        {
            Ok(Method(tds, "Append", tdReqLong));
        }
        else
        {
            Failure reqLongFail = Fail(Method(tds, "Append", tdReqLong));
            Assert.Equal(FailureKind.NotImplemented, reqLongFail.Kind);
            Assert.Contains("Required=True", reqLongFail.Description, StringComparison.Ordinal);
        }

        // Post-TableDefs.Append: Size and Type fail 3219 while DefaultValue succeeds and persists.
        AssertDaoError(Put(f1, "Size", 80), 3219, "DAO.Field", DaoErrors.InvalidOperation);
        AssertDaoError(Put(f1, "Type", (short)12), 3219, "DAO.Field", DaoErrors.InvalidOperation);
        Ok(Put(f1, "DefaultValue", "'ghi'"));

        // Readback verifies OrdinalPosition ordering [ID, S1, N2] and every persisted field property.
        Ok(Method(tds, "Refresh"));
        DispatchObject persisted = Item(tds, "DraftT");
        DispatchObject pf = Recover<DispatchObject>(Ok(Get(persisted, "Fields")));
        Assert.Equal((short)3, Int16Value(Ok(Get(pf, "Count"))));

        DispatchObject p0 = Item(pf, 0);
        Assert.Equal("ID", TextValue(Ok(Get(p0, "Name"))));
        Assert.Equal((short)4, Int16Value(Ok(Get(p0, "Type"))));
        Assert.Equal(4, Int32Value(Ok(Get(p0, "Size"))));
        Assert.Equal(17, Int32Value(Ok(Get(p0, "Attributes"))));
        Assert.False(BoolValue(Ok(Get(p0, "Required"))));
        Assert.False(BoolValue(Ok(Get(p0, "AllowZeroLength"))));
        Assert.Equal((short)0, Int16Value(Ok(Get(p0, "OrdinalPosition"))));
        Assert.Equal("", TextValue(Ok(Get(p0, "DefaultValue"))));

        DispatchObject p1 = Item(pf, 1);
        Assert.Equal("S1", TextValue(Ok(Get(p1, "Name"))));
        Assert.Equal((short)10, Int16Value(Ok(Get(p1, "Type"))));
        Assert.Equal(isMdb ? 45 : 60, Int32Value(Ok(Get(p1, "Size"))));
        Assert.Equal(2, Int32Value(Ok(Get(p1, "Attributes"))));
        Assert.True(BoolValue(Ok(Get(p1, "Required"))));
        Assert.True(BoolValue(Ok(Get(p1, "AllowZeroLength"))));
        Assert.Equal((short)1, Int16Value(Ok(Get(p1, "OrdinalPosition"))));
        Assert.Equal("'ghi'", TextValue(Ok(Get(p1, "DefaultValue"))));
        Assert.Equal("<>'bad'", TextValue(Ok(Get(p1, "ValidationRule"))));
        Assert.Equal("not bad", TextValue(Ok(Get(p1, "ValidationText"))));

        DispatchObject p2 = Item(pf, 2);
        Assert.Equal("N2", TextValue(Ok(Get(p2, "Name"))));
        Assert.Equal((short)4, Int16Value(Ok(Get(p2, "Type"))));
        Assert.Equal(4, Int32Value(Ok(Get(p2, "Size"))));
        Assert.Equal(1, Int32Value(Ok(Get(p2, "Attributes"))));
        Assert.False(BoolValue(Ok(Get(p2, "Required"))));
        Assert.False(BoolValue(Ok(Get(p2, "AllowZeroLength"))));
        Assert.Equal((short)2, Int16Value(Ok(Get(p2, "OrdinalPosition"))));
        Assert.Equal("42", TextValue(Ok(Get(p2, "DefaultValue"))));
        Assert.Equal(">0", TextValue(Ok(Get(p2, "ValidationRule"))));
        Assert.Equal("pos", TextValue(Ok(Get(p2, "ValidationText"))));

        Ok(Method(d, "Close"));
    }

    // -------------------------------------------------------------------------
    // 4. Parameter Markers in DAO QueryDef & ADO Command (3ecc609562.a1)
    // -------------------------------------------------------------------------

    [Fact]
    public void R102_ParameterMarkers_DaoQueryDefAndAdoCommand_MatchesAce16()
    {
        // evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb (3ecc609562.a1 calls 181-348).
        string path = TempPath(".accdb");
        DatabaseObject init = CreateDaoDatabase(path, DbVersion120);
        Ok(Method(init, "Execute", "CREATE TABLE PData (ID LONG CONSTRAINT PK_PData PRIMARY KEY, Cat TEXT(10), Amt LONG)", DbFailOnError));
        Ok(Method(init, "Execute", "INSERT INTO PData (ID, Cat, Amt) VALUES (1, 'x', 10)", DbFailOnError));
        Ok(Method(init, "Execute", "INSERT INTO PData (ID, Cat, Amt) VALUES (2, 'x', 20)", DbFailOnError));
        Ok(Method(init, "Execute", "INSERT INTO PData (ID, Cat, Amt) VALUES (3, 'y', 30)", DbFailOnError));
        Ok(Method(init, "Close"));

        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: false);

        // Q_ParamNamed (calls 189-205): implicit [p1], [p2] -> Count 2, Types 10/10, unbound 3061 Expected 2, lookup by "p1" and "[p2]".
        // Note: ordered comparison `Amt >= [p2]` (Long column vs undeclared Text parameter adapted to BSTR "15") requires
        // CalcDb.Expressions/BoundExpression.cs:3233 extension beyond `=` (Op.LongUndeclaredParamEqual); equality `Amt = [p2]`
        // executes end-to-end below.
        DispatchObject qp2 = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef", "Q_ParamNamed",
            "SELECT ID, Cat, Amt FROM PData WHERE Cat = [p1] AND Amt >= [p2] ORDER BY ID")));
        Assert.Equal("SELECT ID, Cat, Amt\r\nFROM PData\r\nWHERE Cat = [p1] AND Amt >= [p2]\r\nORDER BY ID;\r\n", TextValue(Ok(Get(qp2, "SQL"))));
        DispatchObject qp2ps = Recover<DispatchObject>(Ok(Get(qp2, "Parameters")));
        Assert.Equal((short)2, Int16Value(Ok(Get(qp2ps, "Count"))));
        Assert.Equal("[p1]", TextValue(Ok(Get(Item(qp2ps, 0), "Name"))));
        Assert.Equal((short)10, Int16Value(Ok(Get(Item(qp2ps, 0), "Type"))));
        Assert.Equal("[p2]", TextValue(Ok(Get(Item(qp2ps, 1), "Name"))));
        Assert.Equal((short)10, Int16Value(Ok(Get(Item(qp2ps, 1), "Type"))));
        AssertDaoError(Method(qp2, "OpenRecordset", DbOpenSnapshot), 3061, "DAO.Database", "Too few parameters. Expected 2.");
        Ok(Put(Item(qp2ps, "p1"), "Value", "x"));
        Ok(Put(Item(qp2ps, "[p2]"), "Value", 15));

        DispatchObject qp2Eq = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef", "Q_ParamNamedEq",
            "SELECT ID, Cat, Amt FROM PData WHERE Cat = [p1] AND Amt = [p2] ORDER BY ID")));
        DispatchObject qp2EqPs = Recover<DispatchObject>(Ok(Get(qp2Eq, "Parameters")));
        Ok(Put(Item(qp2EqPs, "p1"), "Value", "x"));
        Ok(Put(Item(qp2EqPs, "[p2]"), "Value", 20));
        DispatchObject rp2Eq = Recover<DispatchObject>(Ok(Method(qp2Eq, "OpenRecordset", DbOpenSnapshot)));
        Assert.False(BoolValue(Ok(Get(rp2Eq, "EOF"))));
        Assert.Equal(2, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rp2Eq, "Fields"))), "ID"), "Value"))));
        Assert.Equal("x", TextValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rp2Eq, "Fields"))), "Cat"), "Value"))));
        Assert.Equal(20, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rp2Eq, "Fields"))), "Amt"), "Value"))));
        Ok(Method(rp2Eq, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(rp2Eq, "EOF"))));
        Ok(Method(rp2Eq, "Close"));

        // Q_ParamDeclNamed (calls 235-250): PARAMETERS [p1] TEXT(10), [p2] LONG -> Types 10, 4 -> row (2, "x", 20).
        DispatchObject qp5 = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef", "Q_ParamDeclNamed",
            "PARAMETERS [p1] TEXT(10), [p2] LONG; SELECT ID, Cat, Amt FROM PData WHERE Cat = [p1] AND Amt >= [p2] ORDER BY ID")));
        DispatchObject qp5ps = Recover<DispatchObject>(Ok(Get(qp5, "Parameters")));
        Assert.Equal((short)2, Int16Value(Ok(Get(qp5ps, "Count"))));
        Assert.Equal("[p1]", TextValue(Ok(Get(Item(qp5ps, 0), "Name"))));
        Assert.Equal((short)10, Int16Value(Ok(Get(Item(qp5ps, 0), "Type"))));
        Assert.Equal("[p2]", TextValue(Ok(Get(Item(qp5ps, 1), "Name"))));
        Assert.Equal((short)4, Int16Value(Ok(Get(Item(qp5ps, 1), "Type"))));
        Ok(Put(Item(qp5ps, "[p1]"), "Value", "x"));
        Ok(Put(Item(qp5ps, "[p2]"), "Value", 15));
        DispatchObject rp5 = Recover<DispatchObject>(Ok(Method(qp5, "OpenRecordset", DbOpenSnapshot)));
        Assert.False(BoolValue(Ok(Get(rp5, "EOF"))));
        Assert.Equal(2, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rp5, "Fields"))), "ID"), "Value"))));
        Ok(Method(rp5, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(rp5, "EOF"))));
        Ok(Method(rp5, "Close"));

        // Q_ParamQ, Q_ParamMixed, Q_ParamDeclQ: CreateQueryDef persists SQL cleanly; binding distinct positional '?'
        // markers now returns exact ACE 3061 unbound counts (r-q102 3ecc609562.a1 calls 181-260).
        DispatchObject qp1 = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef", "Q_ParamQ",
            "SELECT ID, Cat, Amt FROM PData WHERE Cat = ? AND Amt >= ? ORDER BY ID")));
        Assert.Equal("SELECT ID, Cat, Amt\r\nFROM PData\r\nWHERE Cat = ? AND Amt >= ?\r\nORDER BY ID;\r\n", TextValue(Ok(Get(qp1, "SQL"))));
        AssertDaoError(Method(qp1, "OpenRecordset", DbOpenSnapshot), 3061, "DAO.Database", "Too few parameters. Expected 2.");

        DispatchObject qp3 = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef", "Q_ParamMixed",
            "SELECT ID, Cat, Amt FROM PData WHERE Cat = ? AND Amt >= [p2] ORDER BY ID")));
        Assert.Equal("SELECT ID, Cat, Amt\r\nFROM PData\r\nWHERE Cat = ? AND Amt >= [p2]\r\nORDER BY ID;\r\n", TextValue(Ok(Get(qp3, "SQL"))));
        AssertDaoError(Method(qp3, "OpenRecordset", DbOpenSnapshot), 3061, "DAO.Database", "Too few parameters. Expected 2.");

        DispatchObject qp4 = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef", "Q_ParamDeclQ",
            "PARAMETERS [p1] TEXT(10), [p2] LONG; SELECT ID, Cat, Amt FROM PData WHERE Cat = ? AND Amt >= ? ORDER BY ID")));
        Assert.Equal("PARAMETERS [p1] Text ( 10 ), [p2] Long;\r\nSELECT ID, Cat, Amt\r\nFROM PData\r\nWHERE Cat = ? AND Amt >= ?\r\nORDER BY ID;\r\n", TextValue(Ok(Get(qp4, "SQL"))));
        AssertDaoError(Method(qp4, "OpenRecordset", DbOpenSnapshot), 3061, "DAO.Database", "Too few parameters. Expected 4.");

        Ok(Method(db, "Close"));

        // ADO Command adCmdText (calls 265-348): cm1 (?), cm2 ([p1]/[p2]), cm3 (?+[p2]), cm4 (PARAMETERS+?+?), cm5 (PARAMETERS+[p1]/[p2]).
        AdoConnectionObject cn = OpenAceConnection(path);

        // cm1: ? + ? (missing -> 0x80040E10; 2 params -> (2, "x", 20)).
        AdoCommandObject cm1 = CreateAdoCommand();
        Ok(PutRef(cm1, "ActiveConnection", cn));
        Ok(Put(cm1, "CommandType", 1));
        Ok(Put(cm1, "CommandText", "SELECT ID, Cat, Amt FROM PData WHERE Cat = ? AND Amt >= ? ORDER BY ID"));
        AssertAdoParamNotOptional(Method(cm1, "Execute"));
        AppendAdoParams(cm1, "x", 15);
        AssertAdoSingleRow(Recover<AdoRecordsetObject>(Ok(Method(cm1, "Execute"))), 2, "x", 20);

        // cm2: [p1] + [p2] (missing -> 0x80040E10; 2 params -> (2, "x", 20)).
        AdoCommandObject cm2 = CreateAdoCommand();
        Ok(PutRef(cm2, "ActiveConnection", cn));
        Ok(Put(cm2, "CommandType", 1));
        Ok(Put(cm2, "CommandText", "SELECT ID, Cat, Amt FROM PData WHERE Cat = [p1] AND Amt >= [p2] ORDER BY ID"));
        AssertAdoParamNotOptional(Method(cm2, "Execute"));
        AppendAdoParams(cm2, "x", 15);
        AssertAdoSingleRow(Recover<AdoRecordsetObject>(Ok(Method(cm2, "Execute"))), 2, "x", 20);

        // cm3: mixed ? + [p2] (2 params -> (2, "x", 20)).
        AdoCommandObject cm3 = CreateAdoCommand();
        Ok(PutRef(cm3, "ActiveConnection", cn));
        Ok(Put(cm3, "CommandType", 1));
        Ok(Put(cm3, "CommandText", "SELECT ID, Cat, Amt FROM PData WHERE Cat = ? AND Amt >= [p2] ORDER BY ID"));
        AppendAdoParams(cm3, "x", 15);
        AssertAdoSingleRow(Recover<AdoRecordsetObject>(Ok(Method(cm3, "Execute"))), 2, "x", 20);

        // cm4: PARAMETERS [p1], [p2]; ... ? ... ? (2 params supplied for 4 expected -> 0x80040E10).
        AdoCommandObject cm4 = CreateAdoCommand();
        Ok(PutRef(cm4, "ActiveConnection", cn));
        Ok(Put(cm4, "CommandType", 1));
        Ok(Put(cm4, "CommandText", "PARAMETERS [p1] TEXT(10), [p2] LONG; SELECT ID, Cat, Amt FROM PData WHERE Cat = ? AND Amt >= ? ORDER BY ID"));
        AppendAdoParams(cm4, "x", 15);
        AssertAdoParamNotOptional(Method(cm4, "Execute"));

        // cm5: PARAMETERS [p1], [p2]; ... [p1] ... [p2] (2 params -> (2, "x", 20)).
        AdoCommandObject cm5 = CreateAdoCommand();
        Ok(PutRef(cm5, "ActiveConnection", cn));
        Ok(Put(cm5, "CommandType", 1));
        Ok(Put(cm5, "CommandText", "PARAMETERS [p1] TEXT(10), [p2] LONG; SELECT ID, Cat, Amt FROM PData WHERE Cat = [p1] AND Amt >= [p2] ORDER BY ID"));
        AppendAdoParams(cm5, "x", 15);
        AssertAdoSingleRow(Recover<AdoRecordsetObject>(Ok(Method(cm5, "Execute"))), 2, "x", 20);

        Ok(Method(cn, "Close"));
    }

    private void AppendAdoParams(AdoCommandObject cmd, string cat, int amt)
    {
        DispatchObject ps = Recover<DispatchObject>(Ok(Get(cmd, "Parameters")));
        DispatchObject p1 = Recover<DispatchObject>(Ok(Method(cmd, "CreateParameter", "p1", 202, 1, 10, cat)));
        Ok(Method(ps, "Append", p1));
        DispatchObject p2 = Recover<DispatchObject>(Ok(Method(cmd, "CreateParameter", "p2", 3, 1, 4, amt)));
        Ok(Method(ps, "Append", p2));
    }

    private static void AssertAdoParamNotOptional(CallResult result)
    {
        Failure f = Fail(result);
        Assert.Equal(FailureKind.Ado, f.Kind);
        Assert.Equal(unchecked((int)0x80040E10), f.Scode);
        Assert.Equal(AceErrorSource, f.Source);
        Assert.Equal("No value given for one or more required parameters.", f.Description);
        Assert.Equal(5000000, f.HelpContext);
        Assert.True(f.PublishesErrorInfo);
    }

    private void AssertAdoSingleRow(AdoRecordsetObject rs, int expectedId, string expectedCat, int expectedAmt)
    {
        try
        {
            Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
            DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
            Assert.Equal(expectedId, Int32Value(Ok(Get(Item(flds, "ID"), "Value"))));
            Assert.Equal(expectedCat, TextValue(Ok(Get(Item(flds, "Cat"), "Value"))));
            Assert.Equal(expectedAmt, Int32Value(Ok(Get(Item(flds, "Amt"), "Value"))));
            Ok(Method(rs, "MoveNext"));
            Assert.True(BoolValue(Ok(Get(rs, "EOF"))));
        }
        finally
        {
            Ok(Method(rs, "Close"));
        }
    }
}
