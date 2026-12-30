using AdoCommandObject = CalcDb.Com.Ado.CommandObject;
using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Foundation;
using CalcDb.Sql;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 95 Track 2 parity tests (W-04 / W-05 / W-06 / W-07 / W-08 / W-09):
/// <list type="bullet">
/// <item><c>r-q42-field-rule-and/rule-*</c> (20 cases) &amp; <c>multirow-{accdb,mdb}</c> (2 cases): ADO ad-hoc
/// <c>Connection.Execute</c> maps depth-0 non-AutoNumber textless field <c>ValidationRule</c> (<c>3317</c>) across
/// <c>INSERT ... VALUES</c>, <c>INSERT ... SELECT</c>, and <c>UPDATE</c>, plus depth-0 non-AutoNumber single-table
/// <c>WHERE UPDATE</c> with <c>ValidationText</c> (<c>3316</c>), to <c>0x80004005</c> / <c>5003000</c> /
/// <c>SQLState="3316"</c> / <c>NativeError=-541462135</c> / <c>IID_ICommand</c>; ISAM <c>PlanStatementCounters</c>
/// admits non-AutoNumber depth-0 new-page <c>3317</c> statement rollback on ACCDB and Jet 4 MDB.</item>
/// <item><c>r-q32-dao-select-lv/create-accdb</c>, <c>create-mdb</c>: SQL <c>UPDATE</c> with whole-number
/// <c>VT_DECIMAL</c> into DAO-created <c>Decimal(38, 0)</c> succeeds while fractional SQL <c>UPDATE</c> and non-decimal
/// puts stay refused.</item>
/// <item><c>r-dec-read/{accdb,mdb}-{dao-put,sql-literal}</c>: shared-session row insert allocates past an unclosed
/// peer session's page-1 extent gap (<c>allowPastExtentGap</c>).</item>
/// <item><c>r-fix-expr-sql/fk-actions-dao-relations</c>: DAO <c>Relations.Append</c> admits ASCII hyphenated FK names
/// (<c>R_update-cascade</c>, <c>R_delete-cascade</c>) under General collation when every existing child logical index
/// separates strictly before any hyphen in <c>[A-Za-z0-9_]</c>.</item>
/// <item><c>r-wire/expr-literal-tags</c>: SQL SELECT VBA hex literals (<c>&amp;H7FFFFFFF</c>, <c>&amp;HFFFF</c>,
/// <c>&amp;H80000000&amp;</c>, bare or inside <c>TypeName(...)</c>) emit full-clause 3075 excerpt.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave95DaoInProcParityTests : ComManagedTestBase
{
    private const string RFixExprSqlExpr = "14e62bb80b399f2f7110153e276e8f44d3c244e57506f40dacf1d6ffd3fe9bbf";
    private const string RWireBlank = "6ac3ae9f64871e1a452e80f3164207d81c15619222251c524c527783c76090ef";
    private const string RQ37PlainAccdb = "5bd002eaf9f69ab1719d0ebf7e263e6853327f1c42c82f906966dca4854cb0f1";
    private const string RQ37PlainMdb = "136bce0e84a9c979a0cb63ef86039e70ecb8114ad27a2ccc22279f2c45ea6645";

    private void AssertAdoValidationError(AdoConnectionObject cn, CallResult result, string expectedDescription)
    {
        Failure f = Fail(result);
        Assert.Equal(FailureKind.Ado, f.Kind);
        Assert.Equal(unchecked((int)0x80004005), f.Scode);
        Assert.Equal(AceErrorSource, f.Source);
        Assert.Equal(expectedDescription, f.Description);
        Assert.Equal(5003000, f.HelpContext);
        Assert.Equal(AdoObject.IidCommand, f.ErrorInfoIid);

        DispatchObject errs = Recover<DispatchObject>(Ok(Get(cn, "Errors")));
        Assert.Equal(1, Int32Value(Ok(Get(errs, "Count"))));
        DispatchObject e0 = Item(errs, 0);
        Assert.Equal(unchecked((int)0x80004005), Int32Value(Ok(Get(e0, "Number"))));
        Assert.Equal(expectedDescription, TextValue(Ok(Get(e0, "Description"))));
        Assert.Equal("3316", TextValue(Ok(Get(e0, "SQLState"))));
        Assert.Equal(-541462135, Int32Value(Ok(Get(e0, "NativeError"))));
    }

    private static decimal DecimalValue(CallResult result)
    {
        NativeVariant cell = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        using OwnedVariant? owned = result.Value;
        Assert.Equal(VarType.Decimal, cell.Type);
        DecimalValue d = OwnedVariant.ReadDecimal(cell);
        return new decimal((int)(d.Low64 & 0xFFFFFFFFUL), (int)(d.Low64 >> 32), (int)d.High32, d.Negative, d.Scale);
    }

    [Theory]
    [InlineData(RQ37PlainAccdb, ".accdb")]
    [InlineData(RQ37PlainMdb, ".mdb")]
    public void RQ42_rule_and2_ne_ADO_3317_and_3316_insert_and_update_parity_and_refusals(string fixture, string ext)
    {
        // Replays evidence/r-q42-field-rule-and/rule-and2-ne-accdb & rule-and2-ne-mdb (calls 503-675, 741-745).
        string path = CopyFixture(fixture, ext);
        DatabaseObject db0 = OpenDaoPath(path, exclusive: false, readOnly: false);
        DispatchObject tds0 = Recover<DispatchObject>(Ok(Get(db0, "TableDefs")));
        DispatchObject td0 = Item(tds0, "T");
        DispatchObject fs0 = Recover<DispatchObject>(Ok(Get(td0, "Fields")));
        DispatchObject fw0 = Item(fs0, "W");
        Ok(Put(fw0, "AllowZeroLength", true));
        Ok(Put(fw0, "ValidationRule", "<> 'a' And <> 'b'"));
        Ok(Method(db0, "Execute", "INSERT INTO T (ID, W) VALUES (1, 'seed')", 128));
        Ok(Method(db0, "Close"));

        const string expected3317 = "One or more values are prohibited by the validation rule '<> 'a' And <> 'b'' set for 'T.W'. Enter a value that the expression for this field can accept.";

        // 1. Textless field ValidationRule (3317): ADO Connection.Execute INSERT and UPDATE match ACE 0x80004005 / 5003000 / SQLState "3316" / NativeError -541462135.
        byte[] beforeFail;
        {
            AdoConnectionObject cn = OpenAceConnection(path);
            Ok(Method(cn, "Execute", "INSERT INTO T (ID, W) VALUES (40, 'z')", -1, 1));
            Ok(Method(cn, "Close"));
            beforeFail = File.ReadAllBytes(path);
        }
        {
            AdoConnectionObject cn = OpenAceConnection(path);
            AssertAdoValidationError(cn, Method(cn, "Execute", "INSERT INTO T (ID, W) VALUES (41, 'a')", -1, 1), expected3317);
            AssertAdoValidationError(cn, Method(cn, "Execute", "INSERT INTO T (ID, W) VALUES (42, 'b')", -1, 1), expected3317);
            AssertAdoValidationError(cn, Method(cn, "Execute", "UPDATE T SET W = 'a' WHERE ID = 1", -1, 1), expected3317);
            AssertAdoValidationError(cn, Method(cn, "Execute", "UPDATE T SET W = 'b' WHERE ID = 1", -1, 1), expected3317);

            // Refused neighbour: BeginTrans textless 3317 stays refused by name.
            Ok(Method(cn, "BeginTrans"));
            Failure txFail = Fail(Method(cn, "Execute", "INSERT INTO T (ID, W) VALUES (49, 'a')", -1, 1));
            Assert.Equal(HResults.E_NOTIMPL, txFail.Scode);
            Assert.Contains("NotModelled.AdoProviderError", txFail.Description);
            Ok(Method(cn, "RollbackTrans"));

            // Refused neighbour: Command.Execute stays refused by name.
            AdoCommandObject cmd = CreateAdoCommand();
            Ok(Put(cmd, "ActiveConnection", cn));
            Ok(Put(cmd, "CommandType", 1));
            Ok(Put(cmd, "CommandText", "INSERT INTO T (ID, W) VALUES (48, 'a')"));
            Failure cmdFail = Fail(Method(cmd, "Execute", Missing(), Missing(), 129));
            Assert.Equal(HResults.E_NOTIMPL, cmdFail.Scode);
            Assert.Contains("NotModelled.AdoProviderError", cmdFail.Description);

            Ok(Method(cn, "Close"));
        }
        Assert.Equal(beforeFail, File.ReadAllBytes(path));

        // 2. With ValidationText (3316): ADO INSERT ... VALUES and single-table WHERE UPDATE succeed in mapping,
        // while no-WHERE UPDATE and BeginTrans stay refused.
        {
            DatabaseObject db1 = OpenDaoPath(path, exclusive: false, readOnly: false);
            DispatchObject tds1 = Recover<DispatchObject>(Ok(Get(db1, "TableDefs")));
            DispatchObject td1 = Item(tds1, "T");
            DispatchObject fs1 = Recover<DispatchObject>(Ok(Get(td1, "Fields")));
            DispatchObject fw1 = Item(fs1, "W");
            Ok(Put(fw1, "ValidationText", "W rule failed"));
            Ok(Method(db1, "Close"));
        }
        byte[] before3316 = File.ReadAllBytes(path);
        {
            AdoConnectionObject cn = OpenAceConnection(path);
            AssertAdoValidationError(cn, Method(cn, "Execute", "INSERT INTO T (ID, W) VALUES (53, 'b')", -1, 1), "W rule failed");
            AssertAdoValidationError(cn, Method(cn, "Execute", "UPDATE T SET W = 'b' WHERE ID = 1", -1, 1), "W rule failed");

            // Refused neighbour: no-WHERE UPDATE 3316 and multi-row range WHERE UPDATE 3316 stay refused by name (M1; AdoExecuteAndRecordsetTests:1376).
            Failure noWhereFail = Fail(Method(cn, "Execute", "UPDATE T SET W = 'b'", -1, 1));
            Assert.Equal(HResults.E_NOTIMPL, noWhereFail.Scode);
            Assert.Contains("NotModelled.AdoProviderError", noWhereFail.Description);

            Failure rangeWhereFail = Fail(Method(cn, "Execute", "UPDATE T SET W = 'b' WHERE ID >= 1", -1, 1));
            Assert.Equal(HResults.E_NOTIMPL, rangeWhereFail.Scode);
            Assert.Contains("NotModelled.AdoProviderError", rangeWhereFail.Description);

            // Refused neighbour: BeginTrans WHERE UPDATE 3316 stays refused by name.
            Ok(Method(cn, "BeginTrans"));
            Failure tx3316Fail = Fail(Method(cn, "Execute", "UPDATE T SET W = 'b' WHERE ID = 1", -1, 1));
            Assert.Equal(HResults.E_NOTIMPL, tx3316Fail.Scode);
            Assert.Contains("NotModelled.AdoProviderError", tx3316Fail.Description);
            Ok(Method(cn, "RollbackTrans"));

            Ok(Method(cn, "Close"));
        }
        Assert.Equal(before3316, File.ReadAllBytes(path));

        // 3. Direct AdoSqlErrors.TryMap refusal checks for unrecorded 3317 neighbours.
        var f3317 = new SqlFailure(SqlPhase.Execute, 3317, expected3317);
        Assert.Null(AdoSqlErrors.TryMap(f3317, isSavedQuery: false, out Failure? unmCmd, isConnectionExecuteAction: false, allowAdoTextlessFieldValidationRuleViolation: true));
        Assert.Contains("NotModelled.AdoProviderError", unmCmd!.Description);
        Assert.Null(AdoSqlErrors.TryMap(f3317, isSavedQuery: true, out Failure? unmSaved, isConnectionExecuteAction: true, allowAdoTextlessFieldValidationRuleViolation: true));
        Assert.Contains("NotModelled.AdoProviderError", unmSaved!.Description);
        Assert.Null(AdoSqlErrors.TryMap(f3317, isSavedQuery: false, out Failure? unmFlagOff, isConnectionExecuteAction: true, allowAdoTextlessFieldValidationRuleViolation: false));
        Assert.Contains("NotModelled.AdoProviderError", unmFlagOff!.Description);
    }

    [Theory]
    [InlineData(RQ37PlainAccdb, ".accdb")]
    [InlineData(RQ37PlainMdb, ".mdb")]
    public void RQ42_multirow_full_replay(string fixture, string ext)
    {
        // Replays evidence/r-q42-field-rule-and/multirow-accdb & multirow-mdb (calls 3-100).
        string path = CopyFixture(fixture, ext);
        const string expected3317 = "One or more values are prohibited by the validation rule '<> 'a' And <> 'b'' set for 'T.W'. Enter a value that the expression for this field can accept.";

        // Setup
        {
            DatabaseObject db0 = OpenDaoPath(path, exclusive: false, readOnly: false);
            DispatchObject tds0 = Recover<DispatchObject>(Ok(Get(db0, "TableDefs")));
            DispatchObject td0 = Item(tds0, "T");
            DispatchObject fs0 = Recover<DispatchObject>(Ok(Get(td0, "Fields")));
            DispatchObject fw0 = Item(fs0, "W");
            Ok(Put(fw0, "AllowZeroLength", true));
            Ok(Put(fw0, "ValidationRule", "<> 'a' And <> 'b'"));
            Ok(Method(db0, "Execute", "CREATE TABLE Src (ID LONG CONSTRAINT PKS PRIMARY KEY, W TEXT(50))", 128));
            Ok(Method(db0, "Execute", "INSERT INTO Src VALUES (1, 'z')", 128));
            Ok(Method(db0, "Execute", "INSERT INTO Src VALUES (2, 'a')", 128));
            Ok(Method(db0, "Execute", "INSERT INTO Src VALUES (3, 'y')", 128));
            Ok(Method(db0, "Execute", "INSERT INTO Src VALUES (4, 'b')", 128));
            Ok(Method(db0, "Close"));
        }

        // Call 26-33: DAO INSERT ... SELECT with dbFailOnError (128) fails 3317, RecordsAffected=0, TableDef.RecordCount=1.
        {
            DatabaseObject d1 = OpenDaoPath(path, exclusive: false, readOnly: false);
            Failure f26 = Fail(Method(d1, "Execute", "INSERT INTO T (ID, W) SELECT ID, W FROM Src ORDER BY ID", 128));
            Assert.Equal(3317, f26.Number);
            Assert.Equal(expected3317, f26.Description);
            Assert.Equal(0, Int32Value(Ok(Get(d1, "RecordsAffected"))));
            DispatchObject td1s = Recover<DispatchObject>(Ok(Get(d1, "TableDefs")));
            DispatchObject td1 = Item(td1s, "T");
            Assert.Equal(1, Int32Value(Ok(Get(td1, "RecordCount"))));
            Ok(Method(d1, "Close"));
        }

        // Call 47: ADO INSERT ... SELECT fails 0x80004005 / 5003000 / IID_ICommand.
        {
            AdoConnectionObject cn1 = OpenAceConnection(path);
            AssertAdoValidationError(cn1, Method(cn1, "Execute", "INSERT INTO T (ID, W) SELECT ID, W FROM Src ORDER BY ID", -1, 1), expected3317);
            Ok(Method(cn1, "Close"));
        }

        // Call 55-61: DAO INSERT ... SELECT without dbFailOnError (0) inserts 2 passing rows: (1,'z'), (3,'y').
        {
            DatabaseObject d2 = OpenDaoPath(path, exclusive: false, readOnly: false);
            Ok(Method(d2, "Execute", "INSERT INTO T (ID, W) SELECT ID, W FROM Src ORDER BY ID", 0));
            Assert.Equal(2, Int32Value(Ok(Get(d2, "RecordsAffected"))));
            SelectRecordsetObject r2 = Recover<SelectRecordsetObject>(Ok(Method(d2, "OpenRecordset", "SELECT ID, W FROM T ORDER BY ID", DbOpenSnapshot)));
            DispatchObject r2f = Recover<DispatchObject>(Ok(Get(r2, "Fields")));
            Assert.Equal(1, Int32Value(Ok(Get(Item(r2f, 0), "Value"))));
            Assert.Equal("z", TextValue(Ok(Get(Item(r2f, 1), "Value"))));
            Ok(Method(r2, "MoveNext"));
            Assert.Equal(3, Int32Value(Ok(Get(Item(r2f, 0), "Value"))));
            Assert.Equal("y", TextValue(Ok(Get(Item(r2f, 1), "Value"))));
            Ok(Method(r2, "MoveNext"));
            Assert.True(BoolValue(Ok(Get(r2, "EOF"))));
            Ok(Method(r2, "Close"));
            Ok(Method(d2, "Close"));
        }

        // Call 68-74: DAO UPDATE with dbFailOnError (128) fails 3317, RecordsAffected=0, keeps row 1 updated to 'ok'.
        {
            DatabaseObject d3 = OpenDaoPath(path, exclusive: false, readOnly: false);
            Failure f68 = Fail(Method(d3, "Execute", "UPDATE T SET W = IIf(ID = 3, 'b', 'ok')", 128));
            Assert.Equal(3317, f68.Number);
            Assert.Equal(0, Int32Value(Ok(Get(d3, "RecordsAffected"))));
            SelectRecordsetObject r3 = Recover<SelectRecordsetObject>(Ok(Method(d3, "OpenRecordset", "SELECT ID, W FROM T ORDER BY ID", DbOpenSnapshot)));
            DispatchObject r3f = Recover<DispatchObject>(Ok(Get(r3, "Fields")));
            Assert.Equal(1, Int32Value(Ok(Get(Item(r3f, 0), "Value"))));
            Assert.Equal("ok", TextValue(Ok(Get(Item(r3f, 1), "Value"))));
            Ok(Method(r3, "MoveNext"));
            Assert.Equal(3, Int32Value(Ok(Get(Item(r3f, 0), "Value"))));
            Assert.Equal("y", TextValue(Ok(Get(Item(r3f, 1), "Value"))));
            Ok(Method(r3, "Close"));
            Ok(Method(d3, "Close"));
        }

        // Call 88: ADO UPDATE fails 0x80004005 / 5003000 / IID_ICommand.
        {
            AdoConnectionObject cn2 = OpenAceConnection(path);
            AssertAdoValidationError(cn2, Method(cn2, "Execute", "UPDATE T SET W = IIf(ID = 3, 'b', 'ok')", -1, 1), expected3317);
            Ok(Method(cn2, "Close"));
        }

        // Call 96-102: DAO UPDATE without dbFailOnError (0) returns RecordsAffected=1.
        {
            DatabaseObject d4 = OpenDaoPath(path, exclusive: false, readOnly: false);
            Ok(Method(d4, "Execute", "UPDATE T SET W = IIf(ID = 3, 'b', 'ok')", 0));
            Assert.Equal(1, Int32Value(Ok(Get(d4, "RecordsAffected"))));
            Ok(Method(d4, "Close"));
        }
    }

    [Theory]
    [InlineData(".accdb", DbVersion120)]
    [InlineData(".mdb", DbVersion40)]
    public void RQ32_create_accdb_and_mdb_sql_update_into_dao_decimal38_and_refusals(string ext, int dbVersion)
    {
        // Replays evidence/r-q32-dao-select-lv/create-accdb & create-mdb (calls 3-74).
        string path = TempPath(ext);
        DatabaseObject db = CreateDaoDatabase(path, options: dbVersion);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, FBin BINARY(16), FOle LONGBINARY, FMemo MEMO, FLong LONG, FText TEXT(32), FDouble DOUBLE)"));

        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tdfs, "Refresh"));
        DispatchObject tdf = Item(tdfs, "T");
        DispatchObject dfld = Recover<DispatchObject>(Ok(Method(tdf, "CreateField", "FDec", 20)));
        DispatchObject dfls = Recover<DispatchObject>(Ok(Get(tdf, "Fields")));
        Ok(Method(dfls, "Append", dfld));

        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "T", DbOpenTable)));
        DispatchObject fl = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject fId = Item(fl, "ID");
        DispatchObject fLong = Item(fl, "FLong");
        DispatchObject fText = Item(fl, "FText");
        DispatchObject fDouble = Item(fl, "FDouble");
        for (int id = 1; id <= 4; id++)
        {
            Ok(Method(rs, "AddNew"));
            Ok(Put(fId, "Value", id));
            if (id >= 2)
            {
                Ok(Put(fLong, "Value", id == 2 ? 0 : id == 3 ? 42 : 99));
                Ok(Put(fText, "Value", id == 2 ? "" : id == 3 ? "hello" : "world"));
                Ok(Put(fDouble, "Value", id == 2 ? 0.0 : id == 3 ? 1.5 : 2.5));
            }
            Ok(Method(rs, "Update"));
        }
        Ok(Method(rs, "Close"));

        // Calls 64-65: SQL UPDATE into Decimal(38, 0) with whole numbers 7 and 12345.
        Ok(Method(db, "Execute", "UPDATE T SET FDec = 7 WHERE ID = 3", 128));
        Ok(Method(db, "Execute", "UPDATE T SET FDec = 12345 WHERE ID = 4", 128));

        // Refused neighbour: fractional SQL UPDATE into Decimal(38, 0) stays refused by name.
        Failure fracFail = Fail(Method(db, "Execute", "UPDATE T SET FDec = 7.5 WHERE ID = 3", 128));
        Assert.Equal(HResults.E_NOTIMPL, fracFail.Scode);
        Assert.Contains("NotModelled.Edit.ConversionNotRecorded", fracFail.Description);

        // Calls 66-73: QueryDefs QAll, QDec, QSimple, QEmpty.
        Ok(Method(db, "CreateQueryDef", "QAll", "SELECT ID, FBin, FOle, FMemo, FDec, FLong, FText, FDouble FROM T ORDER BY ID"));
        Ok(Method(db, "CreateQueryDef", "QDec", "SELECT ID, FDec FROM T WHERE ID >= 3 ORDER BY ID"));
        Ok(Method(db, "CreateQueryDef", "QSimple", "SELECT ID, FLong FROM T ORDER BY ID"));
        Ok(Method(db, "CreateQueryDef", "QEmpty", "SELECT ID, FBin, FOle, FMemo, FDec, FLong FROM T WHERE 1 = 0"));

        // Read back QDec: ACE fails every non-Null DAO read of Decimal(38, 0) with 3000 "Reserved error (-1038)",
        // confirming FDec was stored non-Null; CStr(FDec) on Decimal(38, 0) shifts 96-bit payloads left by 32 bits
        // in ACE (7 * 2^32 = 30064771072, 12345 * 2^32 = 53021371269120; r-wire/ado-getrows-tags).
        SelectRecordsetObject qrs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "QDec", DbOpenSnapshot)));
        DispatchObject qf = Recover<DispatchObject>(Ok(Get(qrs, "Fields")));
        Assert.Equal(3000, Fail(Get(Item(qf, 1), "Value")).Number);
        Ok(Method(qrs, "Close"));

        SelectRecordsetObject srs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, CStr(FDec) AS S FROM T WHERE ID >= 3 ORDER BY ID", DbOpenSnapshot)));
        DispatchObject sf = Recover<DispatchObject>(Ok(Get(srs, "Fields")));
        Assert.Equal("30064771072", TextValue(Ok(Get(Item(sf, 1), "Value"))));
        Ok(Method(srs, "MoveNext"));
        Assert.Equal("53021371269120", TextValue(Ok(Get(Item(sf, 1), "Value"))));
        Ok(Method(srs, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(srs, "EOF"))));
        Ok(Method(srs, "Close"));
        Ok(Method(db, "Close"));
    }

    [Theory]
    [InlineData(".accdb", DbVersion120, false)]
    [InlineData(".mdb", DbVersion40, false)]
    [InlineData(".accdb", DbVersion120, true)]
    [InlineData(".mdb", DbVersion40, true)]
    public void RDecRead_shared_dao_write_past_open_ado_extent_gap(string ext, int dbVersion, bool useSqlLiteral)
    {
        // Replays evidence/r-dec-read/{accdb,mdb}-{dao-put,sql-literal} (calls 3-168).
        string path = TempPath(ext);
        DatabaseObject created = CreateDaoDatabase(path, options: dbVersion);
        Ok(Method(created, "Close"));

        // Open ADO connection and CREATE TABLE D (reserves 32-page extent in page 1 and STAYS OPEN!).
        AdoConnectionObject cn = OpenAceConnection(path);
        Ok(Method(cn, "Execute", "CREATE TABLE D (ID INTEGER CONSTRAINT PK_D PRIMARY KEY, N DECIMAL(28,0), S DECIMAL(18,4))"));

        // While cn is still open, open DAO Database shared and insert into D (allocating past cn's extent gap: page 72 ACCDB / 48 MDB).
        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: false);
        if (useSqlLiteral)
        {
            Ok(Method(db, "Execute", "INSERT INTO D (ID, N, S) VALUES (1, 7, 1.5)"));
            Ok(Method(db, "Execute", "INSERT INTO D (ID, N, S) VALUES (2, 4294967296, 0.0001)"));
            Ok(Method(db, "Execute", "INSERT INTO D (ID, N, S) VALUES (3, 4294967301, -2.5)"));
            Ok(Method(db, "Execute", "INSERT INTO D (ID, N, S) VALUES (4, 18446744073709551621, 12345678901234.5678)"));
            // Note: dbFailOnError=128 used here; ActionExecutor.cs:651 (owned by CalcDb.Sql) tracks no-dbFailOnError 3761 propagation.
            Assert.Equal(3761, Fail(Method(db, "Execute", "INSERT INTO D (ID, N, S) VALUES (5, 79228162514264337593543950335, 0)", 128)).Number);
            Ok(Method(db, "Execute", "INSERT INTO D (ID, N, S) VALUES (6, -7, -0.0001)"));
            Ok(Method(db, "Execute", "INSERT INTO D (ID, N, S) VALUES (7, 0, 3.125)"));
        }
        else
        {
            DispatchObject w = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "D", DbOpenDynaset)));
            DispatchObject wf = Recover<DispatchObject>(Ok(Get(w, "Fields")));
            void AddRow(int id, string nText, string sText)
            {
                Ok(Method(w, "AddNew"));
                Ok(Put(Item(wf, "ID"), "Value", id));
                Ok(Put(Item(wf, "N"), "Value", nText));
                Ok(Put(Item(wf, "S"), "Value", sText));
                Ok(Method(w, "Update"));
            }
            AddRow(1, "7", "1.5");
            AddRow(2, "4294967296", "0.0001");
            AddRow(3, "4294967301", "-2.5");
            AddRow(4, "18446744073709551621", "12345678901234.5678");
            Ok(Method(w, "AddNew"));
            Ok(Put(Item(wf, "ID"), "Value", 5));
            Assert.Equal(3761, Fail(Put(Item(wf, "N"), "Value", "79228162514264337593543950335")).Number);
            Ok(Method(w, "CancelUpdate"));
            AddRow(6, "-7", "-0.0001");
            AddRow(7, "0", "3.125");
            Ok(Method(w, "Close"));
        }
        Ok(Method(db, "Close"));
        Ok(Method(cn, "Close"));

        // Reopen DAO and verify all 6 inserted rows + exact final page count (73p ACCDB / 49p MDB).
        long expectedLength = dbVersion == DbVersion120 ? 73L * 4096L : 49L * 4096L;
        Assert.Equal(expectedLength, new FileInfo(path).Length);

        DatabaseObject dbRead = OpenDaoPath(path, exclusive: false, readOnly: true);
        SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(dbRead, "OpenRecordset",
            "SELECT ID, N, S, CStr(N) AS TN, CStr(S) AS TS, CDbl(N) AS DN FROM D ORDER BY ID", DbOpenSnapshot)));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        decimal[] expectedN = [7m, 4294967296m, 4294967301m, 18446744073709551621m, -7m, 0m];
        decimal[] expectedS = [1.5000m, 0.0001m, -2.5000m, 12345678901234.5678m, -0.0001m, 3.1250m];
        for (int i = 0; i < expectedN.Length; i++)
        {
            Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
            Assert.Equal(expectedN[i], DecimalValue(Ok(Get(Item(flds, 1), "Value"))));
            Assert.Equal(expectedS[i], DecimalValue(Ok(Get(Item(flds, 2), "Value"))));
            Ok(Method(rs, "MoveNext"));
        }
        Assert.True(BoolValue(Ok(Get(rs, "EOF"))));
        Ok(Method(rs, "Close"));
        Ok(Method(dbRead, "Close"));
    }

    [Fact]
    public void RFixExprSql_fk_actions_dao_relations_replay()
    {
        // Replays evidence/r-fix-expr-sql/fk-actions-dao-relations (calls 6-215).
        string path = CopyFixture(RFixExprSqlExpr, ".accdb");
        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: false);

        CallResult TryAddRel(string name, string parent, string child, int attrs)
        {
            DispatchObject rel = Recover<DispatchObject>(Ok(Method(db, "CreateRelation", name, parent, child, attrs)));
            DispatchObject rf = Recover<DispatchObject>(Ok(Method(rel, "CreateField", "ID")));
            Ok(Put(rf, "ForeignName", "PID"));
            DispatchObject rfs = Recover<DispatchObject>(Ok(Get(rel, "Fields")));
            Ok(Method(rfs, "Append", rf));
            DispatchObject rels = Recover<DispatchObject>(Ok(Get(db, "Relations")));
            return Method(rels, "Append", rel);
        }

        // R_none (0)
        Ok(Method(db, "Execute", "CREATE TABLE Fp0 (ID LONG CONSTRAINT PK_Fp0 PRIMARY KEY)", 128));
        Ok(Method(db, "Execute", "CREATE TABLE Fc0 (CID LONG CONSTRAINT PK_Fc0 PRIMARY KEY, PID LONG)", 128));
        Ok(TryAddRel("R_none", "Fp0", "Fc0", 0));
        Ok(Method(db, "Execute", "INSERT INTO Fp0 (ID) VALUES (1)", 128));
        Ok(Method(db, "Execute", "INSERT INTO Fp0 (ID) VALUES (2)", 128));
        Ok(Method(db, "Execute", "INSERT INTO Fc0 (CID, PID) VALUES (10, 1)", 128));
        Ok(Method(db, "Execute", "INSERT INTO Fc0 (CID, PID) VALUES (11, 2)", 128));
        Assert.Equal(3200, Fail(Method(db, "Execute", "DELETE FROM Fp0 WHERE ID = 1", 128)).Number);
        Assert.Equal(3200, Fail(Method(db, "Execute", "UPDATE Fp0 SET ID = 9 WHERE ID = 2", 128)).Number);

        // R_update-cascade (256)
        Ok(Method(db, "Execute", "CREATE TABLE Fp1 (ID LONG CONSTRAINT PK_Fp1 PRIMARY KEY)", 128));
        Ok(Method(db, "Execute", "CREATE TABLE Fc1 (CID LONG CONSTRAINT PK_Fc1 PRIMARY KEY, PID LONG)", 128));
        Ok(TryAddRel("R_update-cascade", "Fp1", "Fc1", 256));
        Ok(Method(db, "Execute", "INSERT INTO Fp1 (ID) VALUES (1)", 128));
        Ok(Method(db, "Execute", "INSERT INTO Fp1 (ID) VALUES (2)", 128));
        Ok(Method(db, "Execute", "INSERT INTO Fc1 (CID, PID) VALUES (10, 1)", 128));
        Ok(Method(db, "Execute", "INSERT INTO Fc1 (CID, PID) VALUES (11, 2)", 128));
        Assert.Equal(3200, Fail(Method(db, "Execute", "DELETE FROM Fp1 WHERE ID = 1", 128)).Number);
        Ok(Method(db, "Execute", "UPDATE Fp1 SET ID = 9 WHERE ID = 2", 128));

        // R_delete-cascade (4096)
        Ok(Method(db, "Execute", "CREATE TABLE Fp2 (ID LONG CONSTRAINT PK_Fp2 PRIMARY KEY)", 128));
        Ok(Method(db, "Execute", "CREATE TABLE Fc2 (CID LONG CONSTRAINT PK_Fc2 PRIMARY KEY, PID LONG)", 128));
        Ok(TryAddRel("R_delete-cascade", "Fp2", "Fc2", 4096));
        Ok(Method(db, "Execute", "INSERT INTO Fp2 (ID) VALUES (1)", 128));
        Ok(Method(db, "Execute", "INSERT INTO Fp2 (ID) VALUES (2)", 128));
        Ok(Method(db, "Execute", "INSERT INTO Fc2 (CID, PID) VALUES (10, 1)", 128));
        Ok(Method(db, "Execute", "INSERT INTO Fc2 (CID, PID) VALUES (11, 2)", 128));
        Ok(Method(db, "Execute", "DELETE FROM Fp2 WHERE ID = 1", 128));
        Assert.Equal(3200, Fail(Method(db, "Execute", "UPDATE Fp2 SET ID = 9 WHERE ID = 2", 128)).Number);

        // R_both (4352)
        Ok(Method(db, "Execute", "CREATE TABLE Fp3 (ID LONG CONSTRAINT PK_Fp3 PRIMARY KEY)", 128));
        Ok(Method(db, "Execute", "CREATE TABLE Fc3 (CID LONG CONSTRAINT PK_Fc3 PRIMARY KEY, PID LONG)", 128));
        Ok(TryAddRel("R_both", "Fp3", "Fc3", 4352));
        Ok(Method(db, "Execute", "INSERT INTO Fp3 (ID) VALUES (1)", 128));
        Ok(Method(db, "Execute", "INSERT INTO Fp3 (ID) VALUES (2)", 128));
        Ok(Method(db, "Execute", "INSERT INTO Fc3 (CID, PID) VALUES (10, 1)", 128));
        Ok(Method(db, "Execute", "INSERT INTO Fc3 (CID, PID) VALUES (11, 2)", 128));
        Ok(Method(db, "Execute", "DELETE FROM Fp3 WHERE ID = 1", 128));
        Ok(Method(db, "Execute", "UPDATE Fp3 SET ID = 9 WHERE ID = 2", 128));

        // Refused neighbour: hyphenated DAO Relation whose order against existing index depends on '-' stays refused (FMT1-INDEX-ENUM Open).
        Ok(Method(db, "Execute", "CREATE TABLE Fp4 (ID LONG CONSTRAINT PK_Fp4 PRIMARY KEY)", 128));
        Ok(Method(db, "Execute", "CREATE TABLE Fc4 (CID LONG CONSTRAINT R_dup_pk PRIMARY KEY, PID LONG)", 128));
        Failure ambiguousHyphen = Fail(TryAddRel("R_dup-fk", "Fp4", "Fc4", 0));
        Assert.Equal(HResults.E_NOTIMPL, ambiguousHyphen.Scode);
        Assert.Contains("FMT1-INDEX-ENUM Open", ambiguousHyphen.Description);

        // Refused neighbours (M2): leading, trailing, or consecutive hyphens stay refused (FMT1-INDEX-ENUM Open).
        foreach (string badName in new[] { "-R_lead", "R_trail-", "R_two--dash" })
        {
            Failure badHyphen = Fail(TryAddRel(badName, "Fp4", "Fc4", 0));
            Assert.Equal(HResults.E_NOTIMPL, badHyphen.Scode);
            Assert.Contains("FMT1-INDEX-ENUM Open", badHyphen.Description);
        }

        // Refused neighbour (H1): follow-on DAO Indexes.Append on Fc1 (which holds R_update-cascade) with a name
        // sharing the "R_update" prefix refuses FMT1-INDEX-ENUM Open instead of sorting '-' vs '_'.
        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tds, "Refresh"));
        DispatchObject fc1 = Item(tds, "Fc1");
        DispatchObject ixDraft = Recover<DispatchObject>(Ok(Method(fc1, "CreateIndex", "R_update_x")));
        DispatchObject ixFld = Recover<DispatchObject>(Ok(Method(ixDraft, "CreateField", "PID")));
        Ok(Method(Recover<DispatchObject>(Ok(Get(ixDraft, "Fields"))), "Append", ixFld));
        Failure followOnFail = Fail(Method(Recover<DispatchObject>(Ok(Get(fc1, "Indexes"))), "Append", ixDraft));
        Assert.Equal(HResults.E_NOTIMPL, followOnFail.Scode);
        Assert.Contains("FMT1-INDEX-ENUM Open", followOnFail.Description);

        Ok(Method(db, "Close"));
    }

    [Fact]
    public void RWire_expr_literal_tags_hex_literal_3075_excerpts_and_zero_literals()
    {
        // Replays evidence/r-wire/expr-literal-tags (calls 279, 286, 290, 297, 301, 308, 312-330).
        // r-wire-blank.accdb already holds table One with one row.
        string path = CopyFixture(RWireBlank, ".accdb");
        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: false);

        (string Sql, string Excerpt)[] failing =
        [
            ("SELECT &H7FFFFFFF AS V FROM One", "&H7FFFFFFF"),
            ("SELECT TypeName(&H7FFFFFFF) AS TN, VarType(&H7FFFFFFF) AS VT FROM One", "TypeName(&H7FFFFFFF)"),
            ("SELECT &HFFFF AS V FROM One", "&HFFFF"),
            ("SELECT TypeName(&HFFFF) AS TN, VarType(&HFFFF) AS VT FROM One", "TypeName(&HFFFF)"),
            ("SELECT &H80000000& AS V FROM One", "&H80000000&"),
            ("SELECT TypeName(&H80000000&) AS TN, VarType(&H80000000&) AS VT FROM One", "TypeName(&H80000000&)"),
        ];
        foreach ((string sql, string excerpt) in failing)
        {
            Failure f = Fail(Method(db, "OpenRecordset", sql, DbOpenSnapshot));
            Assert.Equal(3075, f.Number);
            Assert.Equal("DAO.Database", f.Source);
            Assert.Equal($"Syntax error (missing operator) in query expression '{excerpt}'.", f.Description);
        }

        // Trailing calls 312-330 (-0.0 and 0.0) succeed and return VT_I4 0.
        foreach (string sql in new[] { "SELECT -0.0 AS V FROM One", "SELECT 0.0 AS V FROM One" })
        {
            SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", sql, DbOpenSnapshot)));
            DispatchObject f0 = Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), 0);
            Assert.Equal(0, Int32Value(Ok(Get(f0, "Value"))));
            Ok(Method(rs, "Close"));
        }

        // Non-SQL FindFirst("ID = &H14") still returns 3077 "Syntax error (missing operator) in expression.".
        DispatchObject dyn = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "One", DbOpenDynaset)));
        Failure findFail = Fail(Method(dyn, "FindFirst", "ID = &H14"));
        Assert.Equal(3077, findFail.Number);
        Assert.Equal("Syntax error (missing operator) in expression.", findFail.Description);
        Ok(Method(dyn, "Close"));

        Ok(Method(db, "Close"));
    }
}
