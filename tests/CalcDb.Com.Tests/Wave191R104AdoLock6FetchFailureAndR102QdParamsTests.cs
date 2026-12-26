using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Foundation;
using CalcDb.Values;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 191 Track 2 COM regression tests grounded in sealed ACE 16 records:
/// <list type="bullet">
/// <item><c>evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb</c> (<c>3ecc609562.a1</c>
/// calls 197-298): <c>QueryDef.Parameters</c> visibility of positional <c>?</c> vs declared/named parameters
/// (<c>Q_ParamQ</c>, <c>Q_ParamDeclQ</c>, <c>Q_ParamMixed</c>).</item>
/// <item><c>evidence/r-q104-ready-gate/ado-odbc-fetch-batches-and-cursor-edges-accdb</c> (<c>9a5522abcf.a1</c>),
/// <c>evidence/r-oledb-odbc/fetch-batches</c> (<c>171708dbdc.a1</c>, <c>7b88684c5b.a1</c>), and
/// <c>evidence/r-oledb-odbc/odbc-path-free-connections</c> (<c>5e580a45cb.a1</c>): ADO <c>GetRows</c>,
/// <c>CacheSize</c>, <c>Command.Execute(130)</c>, <c>NextRecordset</c>, and invalid/path-free
/// <c>Connection.Open</c> error matrix.</item>
/// <item><c>evidence/r-q104-ready-gate/lock-xproc-compact-and-ddl-under-ado-accdb-mdb</c> (<c>41c3afcc2c.a1</c>):
/// Multi-User Locking Wave 6 (<c>CompactDatabase</c> contention <c>3704</c>/<c>3045</c> across DAO and ADO
/// <c>Mode=1</c>/<c>Mode=16</c>; cross-session DDL under ADO <c>Connection</c>, Server Keyset <c>(2,1,3)</c>
/// blocking with DAO <c>3211</c> / ADO <c>0x80040E14</c> <c>SQLState="3211"</c>, Client Static <c>(3,3,1)</c>,
/// and Client Batch <c>(3,3,4)</c> <c>ActiveConnection=Empty</c>).</item>
/// <item><c>evidence/r-q104-ready-gate/dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb</c>
/// (<c>db321fee93.a1</c>): projection-failing <c>RecordCount</c> / lazy <c>Field.Value</c> / silent-stop
/// <c>GetRows</c> and eager <c>WHERE</c> failure in <c>OpenRecordset</c> across ACCDB and Jet 4 MDB.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave191R104AdoLock6FetchFailureAndR102QdParamsTests : ComManagedTestBase
{
    private const string LangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const int DbOpenForwardOnly = 8;

    private const int HResultFail = unchecked((int)0x80004005);
    private const int HResultErrorsInCommand = unchecked((int)0x80040E14);
    private const int HResultCannotFetchBackwards = unchecked((int)0x80040E24);
    private const int HResultAuthFailed = unchecked((int)0x80040E4D);
    private const int HResultOperationCanceled = unchecked((int)0x80040E4E);
    private const int HResultArgumentsWrongType = unchecked((int)0x800A0BB9);
    private const int HResultNoCurrentRecord = unchecked((int)0x800A0BCD);
    private const int HResultNotAllowedInContext = unchecked((int)0x800A0C93);
    private const int HResultMultipleRecordsetsNotSupported = unchecked((int)0x800A0CB3);
    private const int HResultItemNotFound = unchecked((int)0x800A0CC1);
    private const int HResultObjectClosed = unchecked((int)0x800A0E78);
    private const int HResultProviderNotFound = unchecked((int)0x800A0E7A);

    private const int HResultDao11 = unchecked((int)0x800A000B);
    private const int HResultDao3045 = unchecked((int)0x800A0BE5);
    private const int HResultDao3061 = unchecked((int)0x800A0BF5);
    private const int HResultDao3211 = unchecked((int)0x800A0C8B);
    private const int HResultDao3265 = unchecked((int)0x800A0CC1);
    private const int HResultDao3464 = unchecked((int)0x800A0D88);
    private const int HResultDao3704 = unchecked((int)0x800A0E78);

    // =========================================================================
    // 1. r-q102: QueryDef.Parameters `?`-visibility rule
    // =========================================================================

    [Fact]
    public void R102_QueryDef_Parameters_QMark_Visibility_And_Execution_Accdb()
    {
        // evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb (3ecc609562.a1 calls 197-298).
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        string path = TempPath(".accdb");
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, LangGeneral, DbVersion120)));
        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, Name TEXT(20), Amt LONG)", 128));
        Ok(Method(db, "Execute", "INSERT INTO T VALUES (1, 'x', 10)", 128));
        Ok(Method(db, "Execute", "INSERT INTO T VALUES (2, 'x', 20)", 128));
        Ok(Method(db, "Execute", "INSERT INTO T VALUES (3, 'y', 30)", 128));

        _ = Ok(Method(db, "CreateQueryDef", "Q_ParamQ", "SELECT ID FROM T WHERE Name = ? AND Amt > ?"));
        _ = Ok(Method(db, "CreateQueryDef", "Q_ParamDeclQ", "PARAMETERS [p1] TEXT(20), [p2] LONG; SELECT ID FROM T WHERE Name = ? AND Amt > ?"));
        _ = Ok(Method(db, "CreateQueryDef", "Q_ParamMixed", "SELECT ID, Name, Amt FROM T WHERE Name = ? AND Amt >= [p2] ORDER BY ID"));

        void VerifyQueryDefs(DatabaseObject targetDb)
        {
            DispatchObject qdefs = Recover<DispatchObject>(Ok(Get(targetDb, "QueryDefs")));

            // Q_ParamQ: `?`-only -> Parameters.Count = 0, Item(0) -> 3265, OpenRecordset -> 3061 Expected 2.
            DispatchObject qOnly = Recover<DispatchObject>(Ok(Get(qdefs, "Item", "Q_ParamQ")));
            DispatchObject qOnlyParams = Recover<DispatchObject>(Ok(Get(qOnly, "Parameters")));
            Assert.Equal((short)0, Int16Value(Ok(Get(qOnlyParams, "Count"))));
            Failure f3265 = Fail(Get(qOnlyParams, "Item", 0));
            Assert.Equal(HResultDao3265, f3265.Scode);
            Failure f3061a = Fail(Method(qOnly, "OpenRecordset", DbOpenSnapshot));
            Assert.Equal(HResultDao3061, f3061a.Scode);
            Assert.Equal("Too few parameters. Expected 2.", f3061a.Description);

            // Q_ParamDeclQ: PARAMETERS [p1], [p2] + ? + ? -> Parameters.Count = 2 ([p1], [p2]), OpenRecordset -> 3061 Expected 4.
            DispatchObject qDecl = Recover<DispatchObject>(Ok(Get(qdefs, "Item", "Q_ParamDeclQ")));
            DispatchObject qDeclParams = Recover<DispatchObject>(Ok(Get(qDecl, "Parameters")));
            Assert.Equal((short)2, Int16Value(Ok(Get(qDeclParams, "Count"))));
            DispatchObject dp0 = Recover<DispatchObject>(Ok(Get(qDeclParams, "Item", 0)));
            DispatchObject dp1 = Recover<DispatchObject>(Ok(Get(qDeclParams, "Item", 1)));
            Assert.Equal("[p1]", TextValue(Ok(Get(dp0, "Name"))));
            Assert.Equal("[p2]", TextValue(Ok(Get(dp1, "Name"))));
            Ok(Put(dp0, "Value", "x"));
            Ok(Put(dp1, "Value", 5));
            Failure f3061b = Fail(Method(qDecl, "OpenRecordset", DbOpenSnapshot));
            Assert.Equal(HResultDao3061, f3061b.Scode);
            Assert.Equal("Too few parameters. Expected 4.", f3061b.Description);

            // Q_ParamMixed: ? + undeclared [p2] -> Parameters.Count = 2 ("?", "[p2]"), executes cleanly returning (2, "x", 20).
            DispatchObject qMix = Recover<DispatchObject>(Ok(Get(qdefs, "Item", "Q_ParamMixed")));
            DispatchObject qMixParams = Recover<DispatchObject>(Ok(Get(qMix, "Parameters")));
            Assert.Equal((short)2, Int16Value(Ok(Get(qMixParams, "Count"))));
            DispatchObject mp0 = Recover<DispatchObject>(Ok(Get(qMixParams, "Item", 0)));
            DispatchObject mp1 = Recover<DispatchObject>(Ok(Get(qMixParams, "Item", 1)));
            Assert.Equal("?", TextValue(Ok(Get(mp0, "Name"))));
            Assert.Equal("[p2]", TextValue(Ok(Get(mp1, "Name"))));
            Ok(Put(mp0, "Value", "x"));
            Ok(Put(mp1, "Value", 15));
            DispatchObject rs = Recover<DispatchObject>(Ok(Method(qMix, "OpenRecordset", DbOpenSnapshot)));
            CallResult rows = Ok(Method(rs, "GetRows", 5));
            try
            {
                nint psa = rows.Value!.Pointer->Pointer;
                Assert.Equal(1, SafeArrayRowCount(psa));
                Assert.Equal(2, GetRowsInt32(psa, 0, 0));
                Assert.Equal("x", GetRowsString(psa, 1, 0));
                Assert.Equal(20, GetRowsInt32(psa, 2, 0));
            }
            finally
            {
                rows.Value?.Dispose();
            }
            Ok(Method(rs, "Close"));
        }

        // Verify both immediately after CreateQueryDef and after reopening from disk.
        VerifyQueryDefs(db);
        Ok(Method(db, "Close"));

        DatabaseObject reopened = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", path, false, false)));
        VerifyQueryDefs(reopened);
        Ok(Method(reopened, "Close"));
    }

    // =========================================================================
    // 2. r-q104 + r-oledb-odbc: ADO GetRows, CacheSize, Command, NextRecordset & Open errors
    // =========================================================================

    [Fact]
    public void R104_And_OledbOdbc_Ado_GetRows_CacheSize_Command_NextRecordset_And_OpenErrors()
    {
        // evidence/r-q104-ready-gate/ado-odbc-fetch-batches-and-cursor-edges-accdb (9a5522abcf.a1),
        // evidence/r-oledb-odbc/fetch-batches (171708dbdc.a1, 7b88684c5b.a1),
        // evidence/r-oledb-odbc/odbc-path-free-connections (5e580a45cb.a1).
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        string path = TempPath(".accdb");
        DatabaseObject seed = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, LangGeneral, DbVersion120)));
        Ok(Method(seed, "Execute", "CREATE TABLE Seq (ID LONG CONSTRAINT PK_Seq PRIMARY KEY, Code TEXT(20), Val LONG)", 128));
        for (int i = 1; i <= 7; i++)
        {
            char c = (char)('a' + i - 1);
            Ok(Method(seed, "Execute", $"INSERT INTO Seq VALUES ({i}, '{c}', {i * 10})", 128));
        }
        Ok(Method(seed, "Close"));

        ConnectionObject cn = CreateAdoConnection();
        Ok(Method(cn, "Open", $"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={path};"));

        // 1) CacheSize on Server ForwardOnly (2, 0, 1) and Client Static (3, 3, 1).
        AdoRecordsetObject rfCs = CreateAdoRecordset();
        Ok(Put(rfCs, "CursorLocation", 2));
        Ok(Method(rfCs, "Open", "SELECT ID, Code, Val FROM Seq ORDER BY ID", cn, 0, 1, 1));
        Assert.Equal(1, Int32Value(Ok(Get(rfCs, "CacheSize"))));
        Assert.Equal(HResultArgumentsWrongType, Fail(Put(rfCs, "CacheSize", 2)).Scode);
        Assert.Equal(1, Int32Value(Ok(Get(rfCs, "CacheSize"))));
        Assert.Equal(HResultArgumentsWrongType, Fail(Put(rfCs, "CacheSize", 0)).Scode);
        Ok(Put(rfCs, "CacheSize", -1));
        Assert.Equal(-1, Int32Value(Ok(Get(rfCs, "CacheSize"))));
        // r-oledb-odbc/fetch-batches: CacheSize=-1 GetRows(0) fails 0x800A0C93 and arms 0x80040E24 on EOF.
        Assert.Equal(HResultNotAllowedInContext, Fail(Method(rfCs, "GetRows", 0)).Scode);
        Assert.Equal(HResultCannotFetchBackwards, Fail(Get(rfCs, "EOF")).Scode);
        Ok(Method(rfCs, "Close"));

        AdoRecordsetObject rcCs = CreateAdoRecordset();
        Ok(Put(rcCs, "CursorLocation", 3));
        Ok(Method(rcCs, "Open", "SELECT ID, Code, Val FROM Seq ORDER BY ID", cn, 3, 1, 1));
        Assert.Equal(1, Int32Value(Ok(Get(rcCs, "CacheSize"))));
        Assert.Equal(HResultArgumentsWrongType, Fail(Put(rcCs, "CacheSize", 0)).Scode);
        Ok(Put(rcCs, "CacheSize", -1));
        Ok(Method(rcCs, "Close"));

        // 2) Server ForwardOnly (CacheSize=1): GetRows(0) -> 0x800A0C93 without arming backwards-fetch error,
        //    then batched GetRows(2) x4 -> EOF -> GetRows(2)/GetRows(-1) -> 0x800A0BCD.
        AdoRecordsetObject rf1 = CreateAdoRecordset();
        Ok(Put(rf1, "CursorLocation", 2));
        Ok(Method(rf1, "Open", "SELECT ID, Code, Val FROM Seq ORDER BY ID", cn, 0, 1, 1));
        Assert.Equal(HResultNotAllowedInContext, Fail(Method(rf1, "GetRows", 0)).Scode);
        Assert.False(BoolValue(Ok(Get(rf1, "BOF"))));
        Assert.False(BoolValue(Ok(Get(rf1, "EOF"))));
        AssertGetRowsBatch(rf1, 2, [1, 2]);
        Assert.False(BoolValue(Ok(Get(rf1, "EOF"))));
        Assert.Equal(-1, Int32Value(Ok(Get(rf1, "AbsolutePosition"))));
        AssertGetRowsBatch(rf1, 2, [3, 4]);
        AssertGetRowsBatch(rf1, 2, [5, 6]);
        AssertGetRowsBatch(rf1, 2, [7]);
        Assert.True(BoolValue(Ok(Get(rf1, "EOF"))));
        Assert.Equal(HResultNoCurrentRecord, Fail(Method(rf1, "GetRows", 2)).Scode);
        Assert.Equal(HResultNoCurrentRecord, Fail(Method(rf1, "GetRows", -1)).Scode);
        Ok(Method(rf1, "Close"));

        // 3) Server Keyset (2, 1, 3): GetRows(0), batched GetRows, Start/Fields matrix, Filter, NextRecordset.
        AdoRecordsetObject rk1 = CreateAdoRecordset();
        Ok(Put(rk1, "CursorLocation", 2));
        Ok(Method(rk1, "Open", "SELECT ID, Code, Val FROM Seq ORDER BY ID", cn, 1, 3, 1));
        Assert.Equal(HResultNotAllowedInContext, Fail(Method(rk1, "GetRows", 0)).Scode);
        AssertGetRowsBatch(rk1, 2, [1, 2]);
        Assert.Equal(3, Int32Value(Ok(Get(rk1, "AbsolutePosition"))));
        AssertGetRowsBatch(rk1, 2, [3, 4]);
        AssertGetRowsBatch(rk1, 2, [5, 6]);
        AssertGetRowsBatch(rk1, 2, [7]);
        Assert.True(BoolValue(Ok(Get(rk1, "EOF"))));
        Assert.Equal(HResultNoCurrentRecord, Fail(Method(rk1, "GetRows", -1)).Scode);

        Ok(Method(rk1, "MoveFirst"));
        Ok(Method(rk1, "MoveNext"));
        AssertGetRowsBatch(rk1, -1, [2, 3, 4, 5, 6, 7]);

        // Start=1 (adBookmarkFirst) + Fields="Code" -> ["a", "b"]; Start=2 (adBookmarkLast) + Fields=0 -> [7].
        CallResult grFirstCode = Ok(Method(rk1, "GetRows", 2, 1, "Code"));
        try
        {
            nint psa = grFirstCode.Value!.Pointer->Pointer;
            Assert.Equal(2, SafeArrayRowCount(psa));
            Assert.Equal("a", GetRowsString(psa, 0, 0));
            Assert.Equal("b", GetRowsString(psa, 0, 1));
        }
        finally
        {
            grFirstCode.Value?.Dispose();
        }
        CallResult grLastOrd = Ok(Method(rk1, "GetRows", 2, 2, 0));
        try
        {
            nint psa = grLastOrd.Value!.Pointer->Pointer;
            Assert.Equal(1, SafeArrayRowCount(psa));
            Assert.Equal(7, GetRowsInt32(psa, 0, 0));
        }
        finally
        {
            grLastOrd.Value?.Dispose();
        }

        // Start=99 -> 0x800A0BB9; Fields="NoSuchField" -> 0x800A0CC1.
        Assert.Equal(HResultArgumentsWrongType, Fail(Method(rk1, "GetRows", 2, 99)).Scode);
        Assert.Equal(HResultItemNotFound, Fail(Method(rk1, "GetRows", 2, 1, "NoSuchField")).Scode);

        // Negative boundaries: Start=0 on live row and out-of-range int Fields on live row stay refused.
        Ok(Method(rk1, "MoveFirst"));
        Assert.Equal(HResults.E_NOTIMPL, Fail(Method(rk1, "GetRows", 2, 0)).Scode);
        Assert.Equal(HResults.E_NOTIMPL, Fail(Method(rk1, "GetRows", 2, 1, 99)).Scode);

        Ok(Put(rk1, "Filter", "ID >= 3 AND ID <= 6"));
        Assert.Equal(4, Int32Value(Ok(Get(rk1, "RecordCount"))));
        AssertGetRowsBatch(rk1, 2, [3, 4]);
        AssertGetRowsBatch(rk1, 2, [5, 6]);
        Assert.True(BoolValue(Ok(Get(rk1, "EOF"))));
        Assert.Equal(HResultNoCurrentRecord, Fail(Method(rk1, "GetRows", 2)).Scode);
        Assert.Equal(HResultMultipleRecordsetsNotSupported, Fail(Method(rk1, "NextRecordset")).Scode);
        Ok(Method(rk1, "Close"));

        // 4) Client Static (3, 3, 1): GetRows(0), Start=2+Fields=0 -> EOF, then Start=0 at EOF -> 0x800A0BCD before Fields=99.
        AdoRecordsetObject rc1 = CreateAdoRecordset();
        Ok(Put(rc1, "CursorLocation", 3));
        Ok(Method(rc1, "Open", "SELECT ID, Code, Val FROM Seq ORDER BY ID", cn, 3, 1, 1));
        Assert.Equal(HResultNotAllowedInContext, Fail(Method(rc1, "GetRows", 0)).Scode);
        CallResult rcLast = Ok(Method(rc1, "GetRows", 2, 2, 0));
        try
        {
            Assert.Equal(7, GetRowsInt32(rcLast.Value!.Pointer->Pointer, 0, 0));
        }
        finally
        {
            rcLast.Value?.Dispose();
        }
        Assert.Equal(HResultNoCurrentRecord, Fail(Method(rc1, "GetRows", 2, 0, 99)).Scode);
        Assert.Equal(HResultMultipleRecordsetsNotSupported, Fail(Method(rc1, "NextRecordset")).Scode);
        Ok(Method(rc1, "Close"));

        // 5) Client Batch (3, 3, 4): GetRows(0) -> 0x800A0C93 + filtered GetRows.
        AdoRecordsetObject rb1 = CreateAdoRecordset();
        Ok(Put(rb1, "CursorLocation", 3));
        Ok(Method(rb1, "Open", "SELECT ID, Code, Val FROM Seq ORDER BY ID", cn, 3, 4, 1));
        Assert.Equal(HResultNotAllowedInContext, Fail(Method(rb1, "GetRows", 0)).Scode);
        AssertGetRowsBatch(rb1, 2, [1, 2]);
        Ok(Method(rb1, "Close"));

        // 6) Command.Execute(adCmdTable | adExecuteNoRecords = 130) -> 0x800A0BB9 (ADODB.Command),
        //    and NextRecordset on closed UPDATE Command.Execute RS -> 0x800A0CB3.
        CommandObject cmd = CreateAdoCommand();
        Ok(PutRef(cmd, "ActiveConnection", cn));
        Ok(Put(cmd, "CommandText", "UPDATE Seq SET Val = Val + 1 WHERE ID <= 2"));
        DispatchObject crUpd = Recover<DispatchObject>(Ok(Method(cmd, "Execute", Missing(), Missing(), 1)));
        Assert.Equal(0, Int32Value(Ok(Get(crUpd, "State"))));
        Assert.Equal(HResultMultipleRecordsetsNotSupported, Fail(Method(crUpd, "NextRecordset")).Scode);

        Ok(Put(cmd, "CommandText", "Seq"));
        DispatchObject crTbl = Recover<DispatchObject>(Ok(Method(cmd, "Execute", Missing(), Missing(), 2)));
        Assert.Equal(1, Int32Value(Ok(Get(crTbl, "State"))));
        Ok(Method(crTbl, "Close"));
        Failure f130 = Fail(Method(cmd, "Execute", Missing(), Missing(), 130));
        Assert.Equal(HResultArgumentsWrongType, f130.Scode);
        Assert.Equal("ADODB.Command", f130.Source);
        Ok(Method(cn, "Close"));

        // 7) Invalid / path-free Connection.Open error matrix (9a5522abcf.a1 e1-e5 & 5e580a45cb.a1 o1-o7).
        // e1 / o1: MSDASQL Access driver without Dbq -> 0x80040E4E, Errors.Count = 1 (clears to 0 on Properties miss).
        ConnectionObject e1 = CreateAdoConnection();
        Ok(Put(e1, "ConnectionString", "Provider=MSDASQL;Driver={Microsoft Access Driver (*.mdb, *.accdb)};"));
        Failure fe1 = Fail(Method(e1, "Open"));
        Assert.Equal(HResultOperationCanceled, fe1.Scode);
        Assert.Equal("Microsoft OLE DB Provider for ODBC Drivers", fe1.Source);
        Assert.Equal("Operation was canceled.", fe1.Description);
        Assert.Equal(0, Int32Value(Ok(Get(e1, "State"))));
        DispatchObject e1Errs = Recover<DispatchObject>(Ok(Get(e1, "Errors")));
        Assert.Equal(1, Int32Value(Ok(Get(e1Errs, "Count"))));
        DispatchObject e1Props = Recover<DispatchObject>(Ok(Get(e1, "Properties")));
        Assert.Equal(HResultItemNotFound, Fail(Get(e1Props, "Item", "Provider Name")).Scode);
        Assert.Equal(0, Int32Value(Ok(Get(e1Errs, "Count"))));

        // e2 / o2 / o6 / o7: Access ODBC driver with missing-directory Dbq -> 0x80004005, Errors.Count = 2 (S1009/-1023 + IM006/0).
        string[] missingDirConnStrings =
        [
            @"Provider=MSDASQL;Driver={Microsoft Access Driver (*.mdb, *.accdb)};Dbq=C:\NoSuchDir_q104\missing.accdb;",
            @"Driver={Microsoft Access Driver (*.mdb, *.accdb)};Dbq=C:\CalcDbProbe\absent\absent.accdb;",
            @"Provider=MSDASQL;Extended Properties=""Driver={Microsoft Access Driver (*.mdb, *.accdb)};Dbq=C:\CalcDbProbe\absent\absent.accdb;""",
        ];
        foreach (string cs in missingDirConnStrings)
        {
            ConnectionObject ec = CreateAdoConnection();
            Ok(Put(ec, "ConnectionString", cs));
            Failure fe = Fail(Method(ec, "Open"));
            Assert.Equal(HResultFail, fe.Scode);
            Assert.Equal("Microsoft OLE DB Provider for ODBC Drivers", fe.Source);
            Assert.Contains("'(unknown)' is not a valid path", fe.Description, StringComparison.Ordinal);
            DispatchObject errs = Recover<DispatchObject>(Ok(Get(ec, "Errors")));
            Assert.Equal(2, Int32Value(Ok(Get(errs, "Count"))));
            DispatchObject err0 = Recover<DispatchObject>(Ok(Get(errs, "Item", 0)));
            DispatchObject err1 = Recover<DispatchObject>(Ok(Get(errs, "Item", 1)));
            Assert.Equal("S1009", TextValue(Ok(Get(err0, "SQLState"))));
            Assert.Equal(-1023, Int32Value(Ok(Get(err0, "NativeError"))));
            Assert.Equal("IM006", TextValue(Ok(Get(err1, "SQLState"))));
            Assert.Equal(0, Int32Value(Ok(Get(err1, "NativeError"))));
        }

        // o3 / o4 / o5: unregistered legacy/unknown ODBC driver or unregistered DSN -> 0x80004005, Errors.Count = 1
        // (SQLState/NativeError were not observed on ADODB.Error in 5e580a45cb.a1 and refuse as NotModelled.AdoErrorDetail).
        string[] absentDriverOrDsnConnStrings =
        [
            @"Provider=MSDASQL;Driver={Microsoft Access Driver (*.mdb)};Dbq=C:\CalcDbProbe\absent\absent.mdb;",
            @"Provider=MSDASQL;Driver={CalcDb No Such Driver};",
            @"Provider=MSDASQL;DSN=CalcDbNoSuchDsn;",
        ];
        foreach (string cs in absentDriverOrDsnConnStrings)
        {
            ConnectionObject ec = CreateAdoConnection();
            Ok(Put(ec, "ConnectionString", cs));
            Failure fe = Fail(Method(ec, "Open"));
            Assert.Equal(HResultFail, fe.Scode);
            Assert.Equal("[Microsoft][ODBC Driver Manager] Data source name not found and no default driver specified", fe.Description);
            DispatchObject errs = Recover<DispatchObject>(Ok(Get(ec, "Errors")));
            Assert.Equal(1, Int32Value(Ok(Get(errs, "Count"))));
            DispatchObject err0 = Recover<DispatchObject>(Ok(Get(errs, "Item", 0)));
            Assert.Equal(HResultFail, Int32Value(Ok(Get(err0, "Number"))));
            AssertNotModelled(Get(err0, "SQLState"), "NotModelled.AdoErrorDetail");
            AssertNotModelled(Get(err0, "NativeError"), "NotModelled.AdoErrorDetail");
        }

        // e3: ACE missing Data Source -> 0x80040E4D "Authentication failed.", Errors.Count = 1.
        ConnectionObject e3 = CreateAdoConnection();
        Ok(Put(e3, "ConnectionString", "Provider=Microsoft.ACE.OLEDB.12.0;"));
        Failure fe3 = Fail(Method(e3, "Open"));
        Assert.Equal(HResultAuthFailed, fe3.Scode);
        Assert.Equal("Authentication failed.", fe3.Description);
        Assert.Equal(1, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(e3, "Errors"))), "Count"))));

        // e4: unregistered provider -> 0x800A0E7A, ADODB.Connection, Errors.Count = 0.
        ConnectionObject e4 = CreateAdoConnection();
        Ok(Put(e4, "ConnectionString", "Provider=NoSuchProvider.CalcDb.99;Data Source=dummy.accdb;"));
        Failure fe4 = Fail(Method(e4, "Open"));
        Assert.Equal(HResultProviderNotFound, fe4.Scode);
        Assert.Equal("ADODB.Connection", fe4.Source);
        Assert.Equal(1240655, fe4.HelpContext);
        Assert.Equal(0, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(e4, "Errors"))), "Count"))));

        // e5: explicit empty Open("") -> 0x80004005, Errors.Count = 1 (SQLState/NativeError unrecorded -> NotModelled.AdoErrorDetail).
        ConnectionObject e5 = CreateAdoConnection();
        Failure fe5 = Fail(Method(e5, "Open", ""));
        Assert.Equal(HResultFail, fe5.Scode);
        Assert.Equal("Microsoft OLE DB Provider for ODBC Drivers", fe5.Source);
        DispatchObject e5Errs = Recover<DispatchObject>(Ok(Get(e5, "Errors")));
        Assert.Equal(1, Int32Value(Ok(Get(e5Errs, "Count"))));
        DispatchObject e5Err0 = Recover<DispatchObject>(Ok(Get(e5Errs, "Item", 0)));
        AssertNotModelled(Get(e5Err0, "SQLState"), "NotModelled.AdoErrorDetail");
        AssertNotModelled(Get(e5Err0, "NativeError"), "NotModelled.AdoErrorDetail");

        // Negative boundaries: omitted Open(), MSDASQL;Data Source=..., registered non-Access ODBC driver ({SQL Server}),
        // and registered non-ACE OLE DB provider (SQLOLEDB) stay NotModelled.AdoProvider.
        ConnectionObject nOmit = CreateAdoConnection();
        AssertNotModelled(Method(nOmit, "Open"), "NotModelled.AdoProvider");
        ConnectionObject nDs = CreateAdoConnection();
        Ok(Put(nDs, "ConnectionString", "Provider=MSDASQL;Data Source=CalcDbNoSuchDsn"));
        AssertNotModelled(Method(nDs, "Open"), "NotModelled.AdoProvider");
        ConnectionObject nSqlDriver = CreateAdoConnection();
        Ok(Put(nSqlDriver, "ConnectionString", "Provider=MSDASQL;Driver={SQL Server};"));
        AssertNotModelled(Method(nSqlDriver, "Open"), "NotModelled.AdoProvider");
        ConnectionObject nSql = CreateAdoConnection();
        Ok(Put(nSql, "ConnectionString", "Provider=SQLOLEDB;Data Source=localhost;"));
        AssertNotModelled(Method(nSql, "Open"), "NotModelled.AdoProvider");
    }

    // =========================================================================
    // 3. r-q104: Multi-User Locking Wave 6 (CompactDatabase contention & DDL under ADO)
    // =========================================================================

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void R104_LockWave6_CompactContention_And_DdlUnderAdo_Accdb_And_Mdb(bool isMdb)
    {
        // evidence/r-q104-ready-gate/lock-xproc-compact-and-ddl-under-ado-accdb-mdb (41c3afcc2c.a1).
        string ext = isMdb ? ".mdb" : ".accdb";
        int dbVer = isMdb ? DbVersion40 : DbVersion120;
        int expectedCompactScode = isMdb ? HResultDao3045 : HResultDao3704;

        DBEngineObject engA = CreateDaoEngine(fresh: true);
        DBEngineObject engB = CreateDaoEngine(fresh: true);

        // ---- Part 1: CompactDatabase contention under DAO DB, DAO Snapshot, ADO Mode=1, ADO Mode=16 ----
        string cPath = TempPath(ext);
        DatabaseObject cSeed = Recover<DatabaseObject>(Ok(Method(engA, "CreateDatabase", cPath, LangGeneral, dbVer)));
        Ok(Method(cSeed, "Execute", "CREATE TABLE TC (ID LONG CONSTRAINT PK_TC PRIMARY KEY, V TEXT(40))", 128));
        Ok(Method(cSeed, "Execute", "INSERT INTO TC VALUES (1, 'one')", 128));
        Ok(Method(cSeed, "Close"));

        // 1a) Shared DAO Database open -> 3704 (ACCDB, 'admin') vs 3045 (MDB).
        DatabaseObject dbPeer = Recover<DatabaseObject>(Ok(Method(engB, "OpenDatabase", cPath, false, false)));
        Failure fDaoDb = Fail(Method(engA, "CompactDatabase", cPath, TempPath(ext)));
        Assert.Equal(expectedCompactScode, fDaoDb.Scode);
        if (!isMdb)
        {
            Assert.Contains("'admin'", fDaoDb.Description, StringComparison.Ordinal);
        }

        // 1b) DAO Snapshot Recordset open -> same contention error.
        DispatchObject snapPeer = Recover<DispatchObject>(Ok(Method(dbPeer, "OpenRecordset", "SELECT ID, V FROM TC ORDER BY ID", DbOpenSnapshot)));
        Assert.Equal(expectedCompactScode, Fail(Method(engA, "CompactDatabase", cPath, TempPath(ext))).Scode);
        Ok(Method(snapPeer, "Close"));
        Ok(Method(dbPeer, "Close"));

        // 1c) ADO Connection Mode=1 (adModeRead) -> 3704 (ACCDB, 'Admin') vs 3045 (MDB).
        ConnectionObject cnMode1 = CreateAdoConnection();
        Ok(Put(cnMode1, "Provider", "Microsoft.ACE.OLEDB.12.0"));
        Ok(Put(cnMode1, "Mode", 1));
        Ok(Put(cnMode1, "ConnectionString", $"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={cPath};"));
        Ok(Method(cnMode1, "Open"));
        Failure fAdo1 = Fail(Method(engA, "CompactDatabase", cPath, TempPath(ext)));
        Assert.Equal(expectedCompactScode, fAdo1.Scode);
        if (!isMdb)
        {
            Assert.Contains("'Admin'", fAdo1.Description, StringComparison.Ordinal);
        }
        Ok(Method(cnMode1, "Close"));

        // 1d) ADO Connection explicit Mode=16 (adModeShareDenyNone) -> opens cleanly on BOTH ACCDB & MDB, blocks CompactDatabase.
        ConnectionObject cnMode16 = CreateAdoConnection();
        Ok(Put(cnMode16, "Provider", "Microsoft.ACE.OLEDB.12.0"));
        Ok(Put(cnMode16, "Mode", 16));
        Ok(Put(cnMode16, "ConnectionString", $"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={cPath};"));
        Ok(Method(cnMode16, "Open"));
        Failure fAdo16 = Fail(Method(engA, "CompactDatabase", cPath, TempPath(ext)));
        Assert.Equal(expectedCompactScode, fAdo16.Scode);
        if (!isMdb)
        {
            Assert.Contains("'Admin'", fAdo16.Description, StringComparison.Ordinal);
        }
        Ok(Method(cnMode16, "Close"));

        // 1e) Once peer closes, CompactDatabase succeeds.
        string compactedPath = TempPath(ext);
        Ok(Method(engA, "CompactDatabase", cPath, compactedPath));
        Assert.True(File.Exists(compactedPath));

        // ---- Part 2: DDL under open ADO handles ----
        string lPath = TempPath(ext);
        DatabaseObject lSeed = Recover<DatabaseObject>(Ok(Method(engA, "CreateDatabase", lPath, LangGeneral, dbVer)));
        Ok(Method(lSeed, "Execute", "CREATE TABLE TL (ID LONG CONSTRAINT PK_TL PRIMARY KEY, V LONG, Pad TEXT(40))", 128));
        Ok(Method(lSeed, "Execute", "INSERT INTO TL VALUES (1, 10, 'p1')", 128));
        Ok(Method(lSeed, "Execute", "INSERT INTO TL VALUES (2, 20, 'p2')", 128));
        Ok(Method(lSeed, "Close"));

        // 2a) Open ADO Connection alone does NOT hold table lock; peer DDL succeeds and OpenSchema(20) / SELECT * see it.
        ConnectionObject cnB = CreateAdoConnection();
        Ok(Method(cnB, "Open", $"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={lPath};"));
        DatabaseObject d2a = Recover<DatabaseObject>(Ok(Method(engA, "OpenDatabase", lPath, false, false)));
        Ok(Method(d2a, "Execute", "CREATE TABLE TNew1 (ID LONG CONSTRAINT PK_TN1 PRIMARY KEY)", 128));
        Ok(Method(d2a, "Execute", "CREATE INDEX IX_TL_V ON TL (V)", 128));
        Ok(Method(d2a, "Execute", "ALTER TABLE TL ADD COLUMN Extra1 LONG", 128));
        Ok(Method(d2a, "Execute", "DROP TABLE TNew1", 128));
        Ok(Method(d2a, "Close"));

        AdoRecordsetObject rsVis = CreateAdoRecordset();
        Ok(Method(rsVis, "Open", "SELECT * FROM TL ORDER BY ID", cnB, 3, 1, 1));
        DispatchObject visFields = Recover<DispatchObject>(Ok(Get(rsVis, "Fields")));
        Assert.Equal(4, Int32Value(Ok(Get(visFields, "Count"))));
        Ok(Method(rsVis, "Close"));

        // 2b) Open ADO Server Keyset (2, 1, 3) on TL blocks peer DAO DDL with 3211 and peer ADO ALTER TABLE with 0x80040E14 (SQLState="3211"),
        //     while allowing CREATE TABLE TNew2, and unblocks immediately on Recordset.Close().
        AdoRecordsetObject rsKeyset = CreateAdoRecordset();
        Ok(Put(rsKeyset, "CursorLocation", 2));
        Ok(Method(rsKeyset, "Open", "SELECT ID, V, Pad, Extra1 FROM TL ORDER BY ID", cnB, 1, 3, 1));

        DatabaseObject d2b = Recover<DatabaseObject>(Ok(Method(engA, "OpenDatabase", lPath, false, false)));
        Assert.Equal(HResultDao3211, Fail(Method(d2b, "Execute", "ALTER TABLE TL ADD COLUMN Extra2 LONG", 128)).Scode);
        Assert.Equal(HResultDao3211, Fail(Method(d2b, "Execute", "CREATE INDEX IX_TL_Pad ON TL (Pad)", 128)).Scode);
        Assert.Equal(HResultDao3211, Fail(Method(d2b, "Execute", "DROP TABLE TL", 128)).Scode);
        Ok(Method(d2b, "Execute", "CREATE TABLE TNew2 (ID LONG CONSTRAINT PK_TN2 PRIMARY KEY)", 128));

        ConnectionObject cnPeerAdo = CreateAdoConnection();
        Ok(Method(cnPeerAdo, "Open", $"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={lPath};"));
        Failure fAdo3211 = Fail(Method(cnPeerAdo, "Execute", "ALTER TABLE TL ADD COLUMN Extra2A LONG"));
        Assert.Equal(HResultErrorsInCommand, fAdo3211.Scode);
        Assert.Equal(5003009, fAdo3211.HelpContext);
        DispatchObject peerErrs = Recover<DispatchObject>(Ok(Get(cnPeerAdo, "Errors")));
        Assert.Equal(1, Int32Value(Ok(Get(peerErrs, "Count"))));
        DispatchObject peerErr0 = Recover<DispatchObject>(Ok(Get(peerErrs, "Item", 0)));
        Assert.Equal("3211", TextValue(Ok(Get(peerErr0, "SQLState"))));
        Assert.Equal(-534316312, Int32Value(Ok(Get(peerErr0, "NativeError"))));
        // Unrecorded ADO DDL 3211 shape (DROP TABLE) stays refused by name.
        AssertNotModelled(Method(cnPeerAdo, "Execute", "DROP TABLE TL"), "NotModelled.AdoProviderError");
        Ok(Method(cnPeerAdo, "Close"));

        // Close Server Keyset -> peer DDL on TL succeeds immediately.
        Ok(Method(rsKeyset, "Close"));
        Ok(Method(d2b, "Execute", "ALTER TABLE TL ADD COLUMN Extra2 LONG", 128));
        Ok(Method(d2b, "Execute", "CREATE INDEX IX_TL_Pad ON TL (Pad)", 128));
        Ok(Method(d2b, "Close"));

        // 2c) Open ADO Client Static (3, 3, 1) on TL (with ActiveConnection attached) does NOT hold server table lock.
        AdoRecordsetObject rsClientStatic = CreateAdoRecordset();
        Ok(Put(rsClientStatic, "CursorLocation", 3));
        Ok(Method(rsClientStatic, "Open", "SELECT ID, V FROM TL ORDER BY ID", cnB, 3, 1, 1));
        DatabaseObject d2c = Recover<DatabaseObject>(Ok(Method(engA, "OpenDatabase", lPath, false, false)));
        Ok(Method(d2c, "Execute", "ALTER TABLE TL ADD COLUMN Extra3 LONG", 128));
        Ok(Method(d2c, "Execute", "CREATE INDEX IX_TL_E2 ON TL (Extra2)", 128));
        Ok(Method(d2c, "Execute", "DROP TABLE TNew2", 128));
        Ok(Method(d2c, "Close"));
        Ok(Method(rsClientStatic, "Close"));

        // 2d) Client Batch (3, 3, 4): Put(ActiveConnection, Empty) fails 0x800A0BB9; Connection.Close() closes rs -> 0x800A0E78.
        AdoRecordsetObject rsBatch = CreateAdoRecordset();
        Ok(Put(rsBatch, "CursorLocation", 3));
        Ok(Method(rsBatch, "Open", "SELECT ID, V FROM TL ORDER BY ID", cnB, 3, 4, 1));
        Assert.Equal(HResultArgumentsWrongType, Fail(Put(rsBatch, "ActiveConnection", (object?)null)).Scode);
        Ok(Method(cnB, "Close"));
        Assert.Equal(HResultObjectClosed, Fail(Get(rsBatch, "EOF")).Scode);

        DatabaseObject d2d = Recover<DatabaseObject>(Ok(Method(engA, "OpenDatabase", lPath, false, false)));
        Ok(Method(d2d, "Execute", "ALTER TABLE TL ADD COLUMN Extra4 LONG", 128));
        Ok(Method(d2d, "Execute", "DROP TABLE TL", 128));
        Ok(Method(d2d, "Close"));
    }

    // =========================================================================
    // 4. r-q104: DAO RecordCount, FetchFailure, and GetRows silent stop
    // =========================================================================

    [Fact]
    public void R104_Dao_RecordCount_FetchFailure_And_GetRows_SilentStop_Accdb_And_Mdb()
    {
        // evidence/r-q104-ready-gate/dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb (db321fee93.a1).
        DBEngineObject eng = CreateDaoEngine(fresh: true);

        // ---- ACCDB ----
        string aPath = TempPath(".accdb");
        DatabaseObject aSeed = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", aPath, LangGeneral, DbVersion120)));
        Ok(Method(aSeed, "Execute", "CREATE TABLE TFail (ID LONG CONSTRAINT PK_TFail PRIMARY KEY, S TEXT(20))", 128));
        Ok(Method(aSeed, "Execute", "INSERT INTO TFail VALUES (1, '10')", 128));
        Ok(Method(aSeed, "Execute", "INSERT INTO TFail VALUES (2, 'bad')", 128));
        Ok(Method(aSeed, "Execute", "INSERT INTO TFail VALUES (3, '30')", 128));
        Ok(Method(aSeed, "Execute", "INSERT INTO TFail VALUES (4, '40')", 128));
        Ok(Method(aSeed, "Close"));

        DatabaseObject adb = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", aPath, false, true)));

        // Projection 1/(ID-2): Dynaset 1->4, lazy DAO.Field 11, MoveLast->4; Snapshot 4; ForwardOnly 1->2 & GetRows(10)->[0+0,0+2].
        DispatchObject rq1d = Recover<DispatchObject>(Ok(Method(adb, "OpenRecordset", "SELECT ID, 1 / (ID - 2) AS Q FROM TFail ORDER BY ID", DbOpenDynaset)));
        Assert.Equal(1, Int32Value(Ok(Get(rq1d, "RecordCount"))));
        DispatchObject rq1dFields = Recover<DispatchObject>(Ok(Get(rq1d, "Fields")));
        DispatchObject rq1dF0 = Recover<DispatchObject>(Ok(Get(rq1dFields, "Item", 0)));
        DispatchObject rq1dF1 = Recover<DispatchObject>(Ok(Get(rq1dFields, "Item", 1)));
        Assert.Equal(1, Int32Value(Ok(Get(rq1dF0, "Value"))));
        Assert.Equal(-1.0, DoubleValue(Ok(Get(rq1dF1, "Value"))));
        Ok(Method(rq1d, "MoveNext"));
        Assert.Equal(4, Int32Value(Ok(Get(rq1d, "RecordCount"))));
        Assert.Equal(2, Int32Value(Ok(Get(rq1dF0, "Value"))));
        Failure fDiv0 = Fail(Get(rq1dF1, "Value"));
        Assert.Equal(HResultDao11, fDiv0.Scode);
        Assert.Equal("DAO.Field", fDiv0.Source);
        Ok(Method(rq1d, "MoveLast"));
        Assert.Equal(4, Int32Value(Ok(Get(rq1d, "RecordCount"))));
        Assert.Equal(4, Int32Value(Ok(Get(rq1dF0, "Value"))));
        Ok(Method(rq1d, "Close"));

        DispatchObject rq1s = Recover<DispatchObject>(Ok(Method(adb, "OpenRecordset", "SELECT ID, 1 / (ID - 2) AS Q FROM TFail ORDER BY ID", DbOpenSnapshot)));
        Assert.Equal(4, Int32Value(Ok(Get(rq1s, "RecordCount"))));
        Ok(Method(rq1s, "MoveLast"));
        Assert.Equal(4, Int32Value(Ok(Get(rq1s, "RecordCount"))));
        Ok(Method(rq1s, "Close"));

        DispatchObject rq1f = Recover<DispatchObject>(Ok(Method(adb, "OpenRecordset", "SELECT ID, 1 / (ID - 2) AS Q FROM TFail ORDER BY ID", DbOpenForwardOnly)));
        Assert.Equal(1, Int32Value(Ok(Get(rq1f, "RecordCount"))));
        Ok(Method(rq1f, "MoveNext"));
        Assert.Equal(2, Int32Value(Ok(Get(rq1f, "RecordCount"))));
        CallResult grEmpty = Ok(Method(rq1f, "GetRows", 10));
        try
        {
            nint psa = grEmpty.Value!.Pointer->Pointer;
            (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
            Assert.Equal(2, shape.Length);
            Assert.Equal(0, shape[0].Count);
            Assert.Equal(2, shape[1].Count);
        }
        finally
        {
            grEmpty.Value?.Dispose();
        }
        Assert.Equal(2, Int32Value(Ok(Get(rq1f, "RecordCount"))));
        Ok(Method(rq1f, "Close"));

        // Projection CInt(S): Dynaset lazy DAO.Field 3464; Snapshot GetRows(10) stops silently returning 1 row (1, 10).
        DispatchObject rq2d = Recover<DispatchObject>(Ok(Method(adb, "OpenRecordset", "SELECT ID, CInt(S) AS N FROM TFail ORDER BY ID", DbOpenDynaset)));
        Assert.Equal(1, Int32Value(Ok(Get(rq2d, "RecordCount"))));
        Ok(Method(rq2d, "MoveNext"));
        Assert.Equal(4, Int32Value(Ok(Get(rq2d, "RecordCount"))));
        Failure f3464Field = Fail(Get(Recover<DispatchObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(rq2d, "Fields"))), "Item", 1))), "Value"));
        Assert.Equal(HResultDao3464, f3464Field.Scode);
        Assert.Equal("DAO.Field", f3464Field.Source);
        Ok(Method(rq2d, "Close"));

        DispatchObject rq2s = Recover<DispatchObject>(Ok(Method(adb, "OpenRecordset", "SELECT ID, CInt(S) AS N FROM TFail ORDER BY ID", DbOpenSnapshot)));
        Assert.Equal(4, Int32Value(Ok(Get(rq2s, "RecordCount"))));
        CallResult grPartial = Ok(Method(rq2s, "GetRows", 10));
        try
        {
            nint psa = grPartial.Value!.Pointer->Pointer;
            Assert.Equal(1, SafeArrayRowCount(psa));
            Assert.Equal(1, GetRowsInt32(psa, 0, 0));
            Assert.Equal(10, GetRowsInt16(psa, 1, 0));
        }
        finally
        {
            grPartial.Value?.Dispose();
        }
        Ok(Method(rq2s, "Close"));

        // Projection IIf(ID = 2, 1 / 0, ID): Dynaset opens cleanly, lazy DAO.Field 11 on row 2, MoveLast->4.
        DispatchObject rq3d = Recover<DispatchObject>(Ok(Method(adb, "OpenRecordset", "SELECT ID, IIf(ID = 2, 1 / 0, ID) AS V FROM TFail ORDER BY ID", DbOpenDynaset)));
        Assert.Equal(1, Int32Value(Ok(Get(rq3d, "RecordCount"))));
        Ok(Method(rq3d, "MoveNext"));
        Assert.Equal(HResultDao11, Fail(Get(Recover<DispatchObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(rq3d, "Fields"))), "Item", 1))), "Value")).Scode);
        Ok(Method(rq3d, "MoveLast"));
        Assert.Equal(4, Int32Value(Ok(Get(rq3d, "RecordCount"))));
        Ok(Method(rq3d, "Close"));

        // Eager WHERE failures across Dynaset (2), Snapshot (4), and ForwardOnly (8):
        // evidence/r-q104-ready-gate/dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb (db321fee93.a1
        // calls 162, 171, 177, 183, 191, 195): 1/(ID-2) <> 0 fails DAO 11 and CInt(S) > 0 fails DAO 3464 at OpenRecordset.
        foreach (int rsType in new[] { DbOpenDynaset, DbOpenSnapshot, DbOpenForwardOnly })
        {
            Assert.Equal(
                HResultDao11,
                Fail(Method(adb, "OpenRecordset", "SELECT ID FROM TFail WHERE 1 / (ID - 2) <> 0 ORDER BY ID", rsType)).Scode);
            Assert.Equal(
                HResultDao3464,
                Fail(Method(adb, "OpenRecordset", "SELECT ID FROM TFail WHERE CInt(S) > 0 ORDER BY ID", rsType)).Scode);
        }
        Ok(Method(adb, "Close"));

        // ---- Jet 4 MDB ----
        string mPath = TempPath(".mdb");
        DatabaseObject mSeed = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", mPath, LangGeneral, DbVersion40)));
        Ok(Method(mSeed, "Execute", "CREATE TABLE TFail (ID LONG CONSTRAINT PK_TFail PRIMARY KEY, S TEXT(20))", 128));
        Ok(Method(mSeed, "Execute", "INSERT INTO TFail VALUES (1, '10')", 128));
        Ok(Method(mSeed, "Execute", "INSERT INTO TFail VALUES (2, 'bad')", 128));
        Ok(Method(mSeed, "Execute", "INSERT INTO TFail VALUES (3, '30')", 128));
        Ok(Method(mSeed, "Close"));

        DatabaseObject mdb = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", mPath, false, true)));
        DispatchObject mrq1d = Recover<DispatchObject>(Ok(Method(mdb, "OpenRecordset", "SELECT ID, 1 / (ID - 2) AS Q FROM TFail ORDER BY ID", DbOpenDynaset)));
        Assert.Equal(1, Int32Value(Ok(Get(mrq1d, "RecordCount"))));
        Ok(Method(mrq1d, "MoveLast"));
        Assert.Equal(3, Int32Value(Ok(Get(mrq1d, "RecordCount"))));
        Ok(Method(mrq1d, "Close"));

        // evidence/r-q104-ready-gate/dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb (db321fee93.a1 call 334):
        // Jet 4 MDB Dynaset ordered WHERE CInt(S) > 0 fails DAO 3464 at OpenRecordset.
        Assert.Equal(
            HResultDao3464,
            Fail(Method(mdb, "OpenRecordset", "SELECT ID FROM TFail WHERE CInt(S) > 0 ORDER BY ID", DbOpenDynaset)).Scode);

        // evidence/r-q109-ready-gate/vba-dao-ado-idioms-and-recordcount-matrix-accdb-mdb (765275189b.a1 calls 471-476):
        // Jet 4 MDB plain single-table ORDER BY ForwardOnly reports RecordCount = 1 at open; unordered MDB ForwardOnly stays refused.
        DispatchObject mFwd = Recover<DispatchObject>(Ok(Method(mdb, "OpenRecordset", "SELECT ID, 1 / (ID - 2) AS Q FROM TFail ORDER BY ID", DbOpenForwardOnly)));
        Assert.Equal(1, Int32Value(Ok(Get(mFwd, "RecordCount"))));
        Ok(Method(mFwd, "Close"));
        DispatchObject mFwdUnordered = Recover<DispatchObject>(Ok(Method(mdb, "OpenRecordset", "SELECT ID, 1 / (ID - 2) AS Q FROM TFail", DbOpenForwardOnly)));
        AssertNotModelled(Get(mFwdUnordered, "RecordCount"), "NotModelled.QueryRecordCount.Mdb");
        Ok(Method(mFwdUnordered, "Close"));
        Ok(Method(mdb, "Close"));
    }

    // ---- local helpers ----

    private void AssertGetRowsBatch(AdoRecordsetObject rs, int count, int[] expectedIds)
    {
        CallResult gr = Ok(Method(rs, "GetRows", count));
        try
        {
            nint psa = gr.Value!.Pointer->Pointer;
            Assert.Equal(expectedIds.Length, SafeArrayRowCount(psa));
            for (int r = 0; r < expectedIds.Length; r++)
            {
                Assert.Equal(expectedIds[r], GetRowsInt32(psa, 0, r));
            }
        }
        finally
        {
            gr.Value?.Dispose();
        }
    }

    private static int SafeArrayRowCount(nint psa) => SafeArrays.Shape(psa)[1].Count;

    private static int GetRowsInt32(nint psa, int col, int row)
    {
        NativeVariant* cell = (NativeVariant*)SafeArrays.ElementPointer(psa, col, row);
        Assert.Equal((ushort)VarType.I4, cell->Vt);
        return (int)cell->Int64;
    }

    private static short GetRowsInt16(nint psa, int col, int row)
    {
        NativeVariant* cell = (NativeVariant*)SafeArrays.ElementPointer(psa, col, row);
        Assert.Equal((ushort)VarType.I2, cell->Vt);
        return (short)cell->Int64;
    }

    private static string GetRowsString(nint psa, int col, int row)
    {
        NativeVariant* cell = (NativeVariant*)SafeArrays.ElementPointer(psa, col, row);
        Assert.Equal((ushort)VarType.Bstr, cell->Vt);
        return Bstrs.Chars(cell->Pointer).ToString();
    }

    private static void AssertNotModelled(CallResult result, string expectedCode)
    {
        Failure f = Fail(result);
        Assert.Equal(FailureKind.NotModelled, f.Kind);
        Assert.StartsWith(expectedCode, f.Description, StringComparison.Ordinal);
    }
}
