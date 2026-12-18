using System.Runtime.InteropServices;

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
/// Wave 144 Track 2 (<c>R-ADO-1</c>, <c>W-09/native-read-query</c>, <c>II-12 §17</c>):
/// replays <c>evidence/r-q49-dt2-draftprops/dt2-params-ado-cmd-accdb</c> (<c>c6166978f0.a2</c>) and
/// <c>evidence/r-q47-bigint-expr-edges/bi-params-ado-cmd-accdb</c> (<c>5400569f97.a2</c>) end-to-end
/// and asserts explicit <c>NotModelled.*</c> boundaries on unrecorded neighbouring routes, types,
/// predicates, actions, and Jet 4 MDB.
/// </summary>
public sealed unsafe class Wave144AdoDt2BigIntVisTests : ComManagedTestBase
{
    private const int DbFailOnError = 128;
    private const int AdCmdText = 1;
    private const int AdCmdStoredProc = 4;
    private const int AdCmdUnknown = 8;
    private const int AdExecuteNoRecords = 128;
    private const int AdUseClient = 3;
    private const int AdParamInput = 1;
    private const int AdInteger = 3;
    private const int AdDate = 7;
    private const int AdBigInt = 20;
    private const int AdDBTimeStamp = 135;
    private const int AdVarWChar = 202;

    [Fact]
    public void Replay_c6166978f0_dt2_params_ado_cmd_accdb_matches_ace16()
    {
        // evidence/r-q49-dt2-draftprops/dt2-params-ado-cmd-accdb/r-q49-dt2-draftprops.dt2-params-ado-cmd-accdb.c6166978f0.a2.json
        string dbPath = TempPath(".accdb");
        DatabaseObject db0 = CreateDaoDatabase(dbPath, DbVersion120);
        Ok(Method(db0, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, D DATETIME2)", DbFailOnError));
        Ok(Method(db0, "Execute", "INSERT INTO T VALUES (1, '0001-01-01 00:00:00.0000000')", DbFailOnError));
        Ok(Method(db0, "Execute", "INSERT INTO T VALUES (2, '1899-12-30 00:00:00.0000000')", DbFailOnError));
        Ok(Method(db0, "Execute", "INSERT INTO T VALUES (3, '2026-03-05 13:45:01.1234567')", DbFailOnError));
        Ok(Method(db0, "Execute", "INSERT INTO T VALUES (4, '2026-03-05 13:45:01.1234568')", DbFailOnError));
        Ok(Method(db0, "Execute", "INSERT INTO T VALUES (5, '9999-12-31 23:59:59.9999999')", DbFailOnError));
        Ok(Method(db0, "Execute", "INSERT INTO T VALUES (6, Null)", DbFailOnError));
        _ = Ok(Method(db0, "CreateQueryDef", "QDtSel", "PARAMETERS p DateTime2; SELECT ID, D, p AS pv FROM T WHERE D = p ORDER BY ID;"));
        Ok(Method(db0, "Close"));

        AdoConnectionObject cn = OpenAceConnection(dbPath, mode: 1);
        try
        {
            // Part 1 (calls #36-#71): adCmdStoredProc "QDtSel" -> Refresh leaves Count=0, Execute fails 0x80040E10 (3061).
            AdoCommandObject cmd1 = CreateAdoCommand();
            Ok(PutRef(cmd1, "ActiveConnection", cn));
            Ok(Put(cmd1, "CommandType", AdCmdStoredProc));
            Ok(Put(cmd1, "CommandText", "QDtSel"));
            DispatchObject prms1 = Recover<DispatchObject>(Ok(Get(cmd1, "Parameters")));
            Ok(Method(prms1, "Refresh"));
            Assert.Equal(0, Int32Value(Ok(Get(prms1, "Count"))));
            Failure item0Fail = Fail(Get(prms1, "Item", 0));
            Assert.Equal(unchecked((int)0x800A0CC1), item0Fail.Scode);

            Failure exec1Fail = Fail(Method(cmd1, "Execute"));
            Assert.Equal(unchecked((int)0x80040E10), exec1Fail.Scode);
            Assert.Equal(AceErrorSource, exec1Fail.Source);
            Assert.Equal("Too few parameters. Expected 1.", exec1Fail.Description);
            Assert.Equal(5003061, exec1Fail.HelpContext);
            Assert.Equal(AdoObject.IidCommand, exec1Fail.ErrorInfoIid);
            AssertAdoError0(cn, unchecked((int)0x80040E10), "3061", -531565506, "Too few parameters. Expected 1.");
            ClearAdoErrors(cn);

            // Part 2 (calls #72-#171): adCmdText with adVarWChar(202, Size=42).
            AdoCommandObject cmdVwc = CreateAdoCommand();
            Ok(PutRef(cmdVwc, "ActiveConnection", cn));
            Ok(Put(cmdVwc, "CommandType", AdCmdText));
            Ok(Put(cmdVwc, "CommandText", "SELECT ID, D FROM T WHERE D = ? ORDER BY ID"));
            DispatchObject pmVwc = Recover<DispatchObject>(Ok(Method(cmdVwc, "CreateParameter", "p", AdVarWChar, AdParamInput, 42)));
            DispatchObject prmsVwc = Recover<DispatchObject>(Ok(Get(cmdVwc, "Parameters")));
            Ok(Method(prmsVwc, "Append", pmVwc));

            foreach ((string iso, int expectedId) in new[]
            {
                ("0001-01-01 00:00:00.0000000", 1),
                ("2026-03-05 13:45:01.1234567", 3),
                ("9999-12-31 23:59:59.9999999", 5),
            })
            {
                Ok(Put(pmVwc, "Value", iso));
                Assert.Equal(iso, TextValue(Ok(Get(pmVwc, "Value"))));
                AdoRecordsetObject rs = Recover<AdoRecordsetObject>(Ok(Method(cmdVwc, "Execute")));
                AssertDt2SingleRowMatch(rs, expectedId);
                Ok(Method(rs, "Close"));
                AssertAdoError0(cn, unchecked((int)0x80040E21), "", 0, "Multiple-step OLE DB operation generated errors. Check each OLE DB status value, if available. No work was done.");
                ClearAdoErrors(cn);
            }

            // Call #149-#160: adVarWChar(202) VT_NULL -> 0x80040E07 / 3464 "Data type mismatch in criteria expression."
            Ok(Put(pmVwc, "Value", DbNull()));
            AssertVarType(Ok(Get(pmVwc, "Value")), VarType.Null);
            AssertDt2NullCriteriaFailure(cn, Fail(Method(cmdVwc, "Execute")));
            ClearAdoErrors(cn);

            // Part 3 (calls #172-#251): adCmdText with adDBTimeStamp(135, Size=0).
            AdoCommandObject cmdTs = CreateAdoCommand();
            Ok(PutRef(cmdTs, "ActiveConnection", cn));
            Ok(Put(cmdTs, "CommandType", AdCmdText));
            Ok(Put(cmdTs, "CommandText", "SELECT ID, D FROM T WHERE D = ? ORDER BY ID"));
            DispatchObject pmTs = Recover<DispatchObject>(Ok(Method(cmdTs, "CreateParameter", "p", AdDBTimeStamp, AdParamInput, 0)));
            DispatchObject prmsTs = Recover<DispatchObject>(Ok(Get(cmdTs, "Parameters")));
            Ok(Method(prmsTs, "Append", pmTs));

            // Call #189: fractional ISO BSTR rejected 0x800A0D5D; Value stays VT_EMPTY; Execute fails 3748.
            Failure badTsPut = Fail(Put(pmTs, "Value", "2026-03-05 13:45:01.1234567"));
            Assert.Equal(unchecked((int)0x800A0D5D), badTsPut.Scode);
            AssertVarType(Ok(Get(pmTs, "Value")), VarType.Empty);
            Failure unsetTsExec = Fail(Method(cmdTs, "Execute"));
            Assert.Equal(unchecked((int)0x80040E10), unsetTsExec.Scode);
            Assert.Equal(5003747, unsetTsExec.HelpContext);
            AssertAdoError0(cn, unchecked((int)0x80040E10), "3748", -542379020, "Parameter ?_1 has no default value.");
            ClearAdoErrors(cn);

            // Calls #209-#228: VT_DATE 0 -> matches row ID=2; D.Value fails 0x80040E21.
            Ok(PutDate(pmTs, "Value", 0.0));
            AssertDateValue(Ok(Get(pmTs, "Value")), 0.0);
            AdoRecordsetObject rsTs = Recover<AdoRecordsetObject>(Ok(Method(cmdTs, "Execute")));
            AssertDt2SingleRowMatch(rsTs, 2);
            Ok(Method(rsTs, "Close"));
            ClearAdoErrors(cn);

            // Calls #229-#241: adDBTimeStamp(135) VT_NULL -> 0x80040E07 / 3464.
            Ok(Put(pmTs, "Value", DbNull()));
            AssertVarType(Ok(Get(pmTs, "Value")), VarType.Null);
            AssertDt2NullCriteriaFailure(cn, Fail(Method(cmdTs, "Execute")));
            ClearAdoErrors(cn);

            // Part 4 (calls #252-#311): adCmdText with adDate(7, Size=0).
            AdoCommandObject cmdDt = CreateAdoCommand();
            Ok(PutRef(cmdDt, "ActiveConnection", cn));
            Ok(Put(cmdDt, "CommandType", AdCmdText));
            Ok(Put(cmdDt, "CommandText", "SELECT ID, D FROM T WHERE D = ? ORDER BY ID"));
            DispatchObject pmDt = Recover<DispatchObject>(Ok(Method(cmdDt, "CreateParameter", "p", AdDate, AdParamInput, 0)));
            DispatchObject prmsDt = Recover<DispatchObject>(Ok(Get(cmdDt, "Parameters")));
            Ok(Method(prmsDt, "Append", pmDt));

            Ok(PutDate(pmDt, "Value", 0.0));
            AssertDateValue(Ok(Get(pmDt, "Value")), 0.0);
            AdoRecordsetObject rsDt = Recover<AdoRecordsetObject>(Ok(Method(cmdDt, "Execute")));
            AssertDt2SingleRowMatch(rsDt, 2);
            Ok(Method(rsDt, "Close"));
            ClearAdoErrors(cn);

            // Calls #289-#301: adDate(7) VT_NULL -> 0x80040E07 / 3464.
            Ok(Put(pmDt, "Value", DbNull()));
            AssertVarType(Ok(Get(pmDt, "Value")), VarType.Null);
            AssertDt2NullCriteriaFailure(cn, Fail(Method(cmdDt, "Execute")));
            ClearAdoErrors(cn);
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }
    }

    [Fact]
    public void Replay_5400569f97_bi_params_ado_cmd_accdb_matches_ace16()
    {
        // evidence/r-q47-bigint-expr-edges/bi-params-ado-cmd-accdb/r-q47-bigint-expr-edges.bi-params-ado-cmd-accdb.5400569f97.a2.json
        string dbPath = TempPath(".accdb");
        DatabaseObject db0 = CreateDaoDatabase(dbPath, DbVersion120);
        Ok(Method(db0, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, B BIGINT)", DbFailOnError));
        Ok(Method(db0, "Execute", "INSERT INTO T VALUES (1, -9223372036854775808)", DbFailOnError));
        Ok(Method(db0, "Execute", "INSERT INTO T VALUES (2, 0)", DbFailOnError));
        Ok(Method(db0, "Execute", "INSERT INTO T VALUES (3, 1)", DbFailOnError));
        Ok(Method(db0, "Execute", "INSERT INTO T VALUES (4, 2147483647)", DbFailOnError));
        Ok(Method(db0, "Execute", "INSERT INTO T VALUES (5, 2147483648)", DbFailOnError));
        Ok(Method(db0, "Execute", "INSERT INTO T VALUES (6, 9223372036854775807)", DbFailOnError));
        Ok(Method(db0, "Execute", "INSERT INTO T VALUES (7, Null)", DbFailOnError));
        Ok(Method(db0, "Execute", "INSERT INTO T VALUES (8, -2147483648)", DbFailOnError));
        _ = Ok(Method(db0, "CreateQueryDef", "QBiSel", "PARAMETERS p BigInt; SELECT ID, B, p AS pv FROM T WHERE B = p ORDER BY ID;"));
        Ok(Method(db0, "Close"));

        AdoConnectionObject cn = OpenAceConnection(dbPath, mode: 1);
        try
        {
            // Part 1 (calls #38-#56): adCmdStoredProc "QBiSel" -> Refresh leaves Count=0, Execute fails 0x80040E10 (3061).
            AdoCommandObject cmd1 = CreateAdoCommand();
            Ok(PutRef(cmd1, "ActiveConnection", cn));
            Ok(Put(cmd1, "CommandType", AdCmdStoredProc));
            Ok(Put(cmd1, "CommandText", "QBiSel"));
            DispatchObject prms1 = Recover<DispatchObject>(Ok(Get(cmd1, "Parameters")));
            Ok(Method(prms1, "Refresh"));
            Assert.Equal(0, Int32Value(Ok(Get(prms1, "Count"))));
            Failure exec1Fail = Fail(Method(cmd1, "Execute"));
            Assert.Equal(unchecked((int)0x80040E10), exec1Fail.Scode);
            Assert.Equal(AceErrorSource, exec1Fail.Source);
            Assert.Equal("Too few parameters. Expected 1.", exec1Fail.Description);
            Assert.Equal(5003061, exec1Fail.HelpContext);
            Assert.Equal(AdoObject.IidCommand, exec1Fail.ErrorInfoIid);
            ClearAdoErrors(cn);

            // Part 2 (calls #57-#173): adCmdText with adBigInt(20, Size=8).
            AdoCommandObject cmd2 = CreateAdoCommand();
            Ok(PutRef(cmd2, "ActiveConnection", cn));
            Ok(Put(cmd2, "CommandType", AdCmdText));
            Ok(Put(cmd2, "CommandText", "SELECT ID, B FROM T WHERE B = ? ORDER BY ID"));
            DispatchObject pm2 = Recover<DispatchObject>(Ok(Method(cmd2, "CreateParameter", "p", AdBigInt, AdParamInput, 8, 0)));
            Assert.Equal(AdBigInt, Int32Value(Ok(Get(pm2, "Type"))));
            Assert.Equal(8, Int32Value(Ok(Get(pm2, "Size"))));
            Assert.Equal((byte)0, ByteValue(Ok(Get(pm2, "Precision"))));
            Assert.Equal((byte)0, ByteValue(Ok(Get(pm2, "NumericScale"))));
            Assert.Equal(0L, Int64Value(Ok(Get(pm2, "Value"))));
            DispatchObject prms2 = Recover<DispatchObject>(Ok(Get(cmd2, "Parameters")));
            Ok(Method(prms2, "Append", pm2));

            // Calls #75-#154: Parameter.Value preserves exact VT_I8 while ACE OLE DB evaluates non-Null adBigInt as 0.
            foreach ((object putArg, long expectedParamI8) in new (object, long)[]
            {
                (0, 0L),
                (2147483647, 2147483647L),
                ("2147483648", 2147483648L),
                ("9223372036854775807", 9223372036854775807L),
                ("-9223372036854775808", -9223372036854775808L),
            })
            {
                Ok(Put(pm2, "Value", putArg));
                Assert.Equal(expectedParamI8, Int64Value(Ok(Get(pm2, "Value"))));
                AdoRecordsetObject rs = Recover<AdoRecordsetObject>(Ok(Method(cmd2, "Execute")));
                Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
                DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
                Assert.Equal(2, Int32Value(Ok(Get(flds, "Count"))));
                DispatchObject fId = Item(flds, 0);
                DispatchObject fB = Item(flds, 1);
                Assert.Equal(AdBigInt, Int32Value(Ok(Get(fB, "Type"))));
                Assert.Equal(8, Int32Value(Ok(Get(fB, "DefinedSize"))));
                Assert.Equal(106, Int32Value(Ok(Get(fB, "Attributes"))));
                Assert.Equal(2, Int32Value(Ok(Get(fId, "Value"))));
                AssertDecimalZero(Ok(Get(fB, "Value")));
                Ok(Method(rs, "MoveNext"));
                Assert.True(BoolValue(Ok(Get(rs, "EOF"))));
                Ok(Method(rs, "Close"));
            }

            // Calls #155-#170: VT_NULL binds NULL -> EOF = true (0 rows).
            Ok(Put(pm2, "Value", DbNull()));
            AssertVarType(Ok(Get(pm2, "Value")), VarType.Null);
            AdoRecordsetObject rsNull = Recover<AdoRecordsetObject>(Ok(Method(cmd2, "Execute")));
            Assert.True(BoolValue(Ok(Get(rsNull, "EOF"))));
            Ok(Method(rsNull, "Close"));
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }
    }

    [Fact]
    public void NegativeBoundaries_unrecorded_adBigInt_and_datetime2_null_parameter_routes_refuse_by_name()
    {
        // ACCDB negative boundaries for unrecorded adBigInt(20) and DATETIME2 VT_NULL shapes/routes.
        string accdbPath = TempPath(".accdb");
        DatabaseObject dbA = CreateDaoDatabase(accdbPath, DbVersion120);
        Ok(Method(dbA, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, B BIGINT, D DATETIME2)", DbFailOnError));
        Ok(Method(dbA, "Execute", "INSERT INTO T VALUES (1, 0, '1899-12-30 00:00:00.0000000')", DbFailOnError));
        _ = Ok(Method(dbA, "CreateQueryDef", "QDtUndecl", "SELECT ID, D FROM T WHERE D = p"));
        Ok(Method(dbA, "Close"));

        AdoConnectionObject cn = OpenAceConnection(accdbPath, mode: 3);
        try
        {
            // 1. adBigInt(20) on non-equality predicate (WHERE B > ?) -> NotModelled.AdoBigIntParameter.
            AdoCommandObject cmdGt = CreateAdoCommand();
            Ok(PutRef(cmdGt, "ActiveConnection", cn));
            Ok(Put(cmdGt, "CommandType", AdCmdText));
            Ok(Put(cmdGt, "CommandText", "SELECT ID, B FROM T WHERE B > ?"));
            DispatchObject pGt = Recover<DispatchObject>(Ok(Method(cmdGt, "CreateParameter", "p", AdBigInt, AdParamInput, 8, 0)));
            Ok(Method(Recover<DispatchObject>(Ok(Get(cmdGt, "Parameters"))), "Append", pGt));
            AssertNotModelled(Method(cmdGt, "Execute"), "NotModelled.AdoBigIntParameter");

            // 2. adBigInt(20) against non-BigInt column (WHERE ID = ?) -> NotModelled.AdoBigIntParameter.
            AdoCommandObject cmdNonBi = CreateAdoCommand();
            Ok(PutRef(cmdNonBi, "ActiveConnection", cn));
            Ok(Put(cmdNonBi, "CommandType", AdCmdText));
            Ok(Put(cmdNonBi, "CommandText", "SELECT ID, B FROM T WHERE ID = ?"));
            DispatchObject pNonBi = Recover<DispatchObject>(Ok(Method(cmdNonBi, "CreateParameter", "p", AdBigInt, AdParamInput, 8, 1)));
            Ok(Method(Recover<DispatchObject>(Ok(Get(cmdNonBi, "Parameters"))), "Append", pNonBi));
            AssertNotModelled(Method(cmdNonBi, "Execute"), "NotModelled.AdoBigIntParameter");

            // 3. adBigInt(20) via Recordset.Open(cmd, ...) stays refused as E_NOTIMPL.
            AdoCommandObject cmdRsBi = CreateAdoCommand();
            Ok(PutRef(cmdRsBi, "ActiveConnection", cn));
            Ok(Put(cmdRsBi, "CommandType", AdCmdText));
            Ok(Put(cmdRsBi, "CommandText", "SELECT ID, B FROM T WHERE B = ?"));
            DispatchObject pRsBi = Recover<DispatchObject>(Ok(Method(cmdRsBi, "CreateParameter", "p", AdBigInt, AdParamInput, 8, 0)));
            Ok(Method(Recover<DispatchObject>(Ok(Get(cmdRsBi, "Parameters"))), "Append", pRsBi));
            AdoRecordsetObject rsBi = CreateAdoRecordset();
            Failure rsBiFail = Fail(Method(rsBi, "Open", cmdRsBi, Missing(), 0, 1, AdCmdText));
            Assert.Equal(HResults.E_NOTIMPL, rsBiFail.Scode);

            // 4. adBigInt(20) on ad-hoc INSERT action -> NotModelled.AdoBigIntParameter.
            AdoCommandObject cmdInsBi = CreateAdoCommand();
            Ok(PutRef(cmdInsBi, "ActiveConnection", cn));
            Ok(Put(cmdInsBi, "CommandType", AdCmdText));
            Ok(Put(cmdInsBi, "CommandText", "INSERT INTO T (ID, B) VALUES (2, ?)"));
            DispatchObject pInsBi = Recover<DispatchObject>(Ok(Method(cmdInsBi, "CreateParameter", "p", AdBigInt, AdParamInput, 8, 42)));
            Ok(Method(Recover<DispatchObject>(Ok(Get(cmdInsBi, "Parameters"))), "Append", pInsBi));
            AssertNotModelled(Method(cmdInsBi, "Execute", Missing(), Missing(), AdCmdText | AdExecuteNoRecords), "NotModelled.AdoBigIntParameter");

            // 5. DATETIME2 VT_NULL with unrecorded parameter type (adInteger=3) -> NotModelled.AdoDateTime2NullParameter.
            AdoCommandObject cmdDtInt = CreateAdoCommand();
            Ok(PutRef(cmdDtInt, "ActiveConnection", cn));
            Ok(Put(cmdDtInt, "CommandType", AdCmdText));
            Ok(Put(cmdDtInt, "CommandText", "SELECT ID, D FROM T WHERE D = ?"));
            DispatchObject pDtInt = Recover<DispatchObject>(Ok(Method(cmdDtInt, "CreateParameter", "p", AdInteger, AdParamInput, 4, DbNull())));
            Ok(Method(Recover<DispatchObject>(Ok(Get(cmdDtInt, "Parameters"))), "Append", pDtInt));
            AssertNotModelled(Method(cmdDtInt, "Execute"), "NotModelled.AdoDateTime2NullParameter");

            // 6. DATETIME2 VT_NULL via scalar Command.Execute(..., VT_NULL) (unspecified ADO type) -> NotModelled.AdoDateTime2NullParameter.
            AdoCommandObject cmdDtScalar = CreateAdoCommand();
            Ok(PutRef(cmdDtScalar, "ActiveConnection", cn));
            Ok(Put(cmdDtScalar, "CommandType", AdCmdText));
            Ok(Put(cmdDtScalar, "CommandText", "SELECT ID, D FROM T WHERE D = ?"));
            AssertNotModelled(Method(cmdDtScalar, "Execute", Missing(), DbNull(), AdCmdText), "NotModelled.AdoDateTime2NullParameter");

            // 7. Non-DATETIME2 (Long) equality with VT_NULL (even when D is in SELECT list) still succeeds with 0 rows.
            AdoCommandObject cmdLongNull = CreateAdoCommand();
            Ok(PutRef(cmdLongNull, "ActiveConnection", cn));
            Ok(Put(cmdLongNull, "CommandType", AdCmdText));
            Ok(Put(cmdLongNull, "CommandText", "SELECT ID, D FROM T WHERE ID = ?"));
            DispatchObject pLongNull = Recover<DispatchObject>(Ok(Method(cmdLongNull, "CreateParameter", "p", AdInteger, AdParamInput, 4, DbNull())));
            Ok(Method(Recover<DispatchObject>(Ok(Get(cmdLongNull, "Parameters"))), "Append", pLongNull));
            AdoRecordsetObject rsLongNull = Recover<AdoRecordsetObject>(Ok(Method(cmdLongNull, "Execute")));
            Assert.True(BoolValue(Ok(Get(rsLongNull, "EOF"))));
            Ok(Method(rsLongNull, "Close"));

            // 8. Declared PARAMETERS query with adBigInt(20) -> NotModelled.AdoBigIntParameter (Finding 1).
            AdoCommandObject cmdDeclBi = CreateAdoCommand();
            Ok(PutRef(cmdDeclBi, "ActiveConnection", cn));
            Ok(Put(cmdDeclBi, "CommandType", AdCmdText));
            Ok(Put(cmdDeclBi, "CommandText", "PARAMETERS p Long; SELECT ID FROM T WHERE ID = p"));
            DispatchObject pDeclBi = Recover<DispatchObject>(Ok(Method(cmdDeclBi, "CreateParameter", "p", AdBigInt, AdParamInput, 8, 1)));
            Ok(Method(Recover<DispatchObject>(Ok(Get(cmdDeclBi, "Parameters"))), "Append", pDeclBi));
            AssertNotModelled(Method(cmdDeclBi, "Execute"), "NotModelled.AdoBigIntParameter");

            // 9. Scalar VT_I8 via Command.Execute(..., 2147483648L, AdCmdText) -> NotModelled.AdoBigIntParameter (Finding 3).
            AdoCommandObject cmdScalarBi = CreateAdoCommand();
            Ok(PutRef(cmdScalarBi, "ActiveConnection", cn));
            Ok(Put(cmdScalarBi, "CommandType", AdCmdText));
            Ok(Put(cmdScalarBi, "CommandText", "SELECT ID, B FROM T WHERE B = ?"));
            AssertNotModelled(Method(cmdScalarBi, "Execute", Missing(), 2147483648L, AdCmdText), "NotModelled.AdoBigIntParameter");

            // 10. Multi-parameter query with adBigInt(20) -> NotModelled.AdoBigIntParameter (Finding 3).
            AdoCommandObject cmdMultiBi = CreateAdoCommand();
            Ok(PutRef(cmdMultiBi, "ActiveConnection", cn));
            Ok(Put(cmdMultiBi, "CommandType", AdCmdText));
            Ok(Put(cmdMultiBi, "CommandText", "SELECT ID, ? AS pv, B FROM T WHERE B = ?"));
            DispatchObject pMulti1 = Recover<DispatchObject>(Ok(Method(cmdMultiBi, "CreateParameter", "p1", AdInteger, AdParamInput, 4, 1)));
            DispatchObject pMulti2 = Recover<DispatchObject>(Ok(Method(cmdMultiBi, "CreateParameter", "p2", AdBigInt, AdParamInput, 8, 0)));
            DispatchObject prmsMultiBi = Recover<DispatchObject>(Ok(Get(cmdMultiBi, "Parameters")));
            Ok(Method(prmsMultiBi, "Append", pMulti1));
            Ok(Method(prmsMultiBi, "Append", pMulti2));
            AssertNotModelled(Method(cmdMultiBi, "Execute"), "NotModelled.AdoBigIntParameter");

            // 11. adBigInt(20) with Prepared = True -> NotModelled.AdoBigIntParameter (Finding 3).
            AdoCommandObject cmdPrepBi = CreateAdoCommand();
            Ok(PutRef(cmdPrepBi, "ActiveConnection", cn));
            Ok(Put(cmdPrepBi, "CommandType", AdCmdText));
            Ok(Put(cmdPrepBi, "Prepared", true));
            Ok(Put(cmdPrepBi, "CommandText", "SELECT ID, B FROM T WHERE B = ?"));
            DispatchObject pPrepBi = Recover<DispatchObject>(Ok(Method(cmdPrepBi, "CreateParameter", "p", AdBigInt, AdParamInput, 8, 0)));
            Ok(Method(Recover<DispatchObject>(Ok(Get(cmdPrepBi, "Parameters"))), "Append", pPrepBi));
            AssertNotModelled(Method(cmdPrepBi, "Execute"), "NotModelled.AdoBigIntParameter");

            // 12. adBigInt(20) with CommandType = adCmdUnknown(8) -> NotModelled.AdoBigIntParameter (Finding 3).
            AdoCommandObject cmdUnkBi = CreateAdoCommand();
            Ok(PutRef(cmdUnkBi, "ActiveConnection", cn));
            Ok(Put(cmdUnkBi, "CommandType", AdCmdUnknown));
            Ok(Put(cmdUnkBi, "CommandText", "SELECT ID, B FROM T WHERE B = ?"));
            DispatchObject pUnkBi = Recover<DispatchObject>(Ok(Method(cmdUnkBi, "CreateParameter", "p", AdBigInt, AdParamInput, 8, 0)));
            Ok(Method(Recover<DispatchObject>(Ok(Get(cmdUnkBi, "Parameters"))), "Append", pUnkBi));
            AssertNotModelled(Method(cmdUnkBi, "Execute"), "NotModelled.AdoBigIntParameter");

            // 13. adBigInt(20) with adExecuteNoRecords -> NotModelled.AdoBigIntParameter (Finding 3).
            AdoCommandObject cmdNoRecBi = CreateAdoCommand();
            Ok(PutRef(cmdNoRecBi, "ActiveConnection", cn));
            Ok(Put(cmdNoRecBi, "CommandType", AdCmdText));
            Ok(Put(cmdNoRecBi, "CommandText", "SELECT ID, B FROM T WHERE B = ?"));
            DispatchObject pNoRecBi = Recover<DispatchObject>(Ok(Method(cmdNoRecBi, "CreateParameter", "p", AdBigInt, AdParamInput, 8, 0)));
            Ok(Method(Recover<DispatchObject>(Ok(Get(cmdNoRecBi, "Parameters"))), "Append", pNoRecBi));
            AssertNotModelled(Method(cmdNoRecBi, "Execute", Missing(), Missing(), AdCmdText | AdExecuteNoRecords), "NotModelled.AdoBigIntParameter");

            // 14. adBigInt(20) on UNION SELECT and named ad-hoc parameter -> NotModelled.AdoBigIntParameter (Finding 3).
            AdoCommandObject cmdUnionBi = CreateAdoCommand();
            Ok(PutRef(cmdUnionBi, "ActiveConnection", cn));
            Ok(Put(cmdUnionBi, "CommandType", AdCmdText));
            Ok(Put(cmdUnionBi, "CommandText", "SELECT ID FROM T WHERE B = ? UNION ALL SELECT ID FROM T WHERE ID = 1"));
            DispatchObject pUnionBi = Recover<DispatchObject>(Ok(Method(cmdUnionBi, "CreateParameter", "p", AdBigInt, AdParamInput, 8, 0)));
            Ok(Method(Recover<DispatchObject>(Ok(Get(cmdUnionBi, "Parameters"))), "Append", pUnionBi));
            AssertNotModelled(Method(cmdUnionBi, "Execute"), "NotModelled.AdoBigIntParameter");

            AdoCommandObject cmdNamedBi = CreateAdoCommand();
            Ok(PutRef(cmdNamedBi, "ActiveConnection", cn));
            Ok(Put(cmdNamedBi, "CommandType", AdCmdText));
            Ok(Put(cmdNamedBi, "CommandText", "SELECT ID, B FROM T WHERE B = p"));
            DispatchObject pNamedBi = Recover<DispatchObject>(Ok(Method(cmdNamedBi, "CreateParameter", "p", AdBigInt, AdParamInput, 8, 0)));
            Ok(Method(Recover<DispatchObject>(Ok(Get(cmdNamedBi, "Parameters"))), "Append", pNamedBi));
            AssertNotModelled(Method(cmdNamedBi, "Execute"), "NotModelled.AdoBigIntParameter");

            // 15. DATETIME2 VT_NULL in compound WHERE (WHERE D = ? AND ID = 1) -> NotModelled.AdoDateTime2NullParameter (Finding 2).
            AdoCommandObject cmdDtCompound = CreateAdoCommand();
            Ok(PutRef(cmdDtCompound, "ActiveConnection", cn));
            Ok(Put(cmdDtCompound, "CommandType", AdCmdText));
            Ok(Put(cmdDtCompound, "CommandText", "SELECT ID, D FROM T WHERE D = ? AND ID = 1"));
            DispatchObject pDtCompound = Recover<DispatchObject>(Ok(Method(cmdDtCompound, "CreateParameter", "p", AdVarWChar, AdParamInput, 42, DbNull())));
            Ok(Method(Recover<DispatchObject>(Ok(Get(cmdDtCompound, "Parameters"))), "Append", pDtCompound));
            AssertNotModelled(Method(cmdDtCompound, "Execute"), "NotModelled.AdoDateTime2NullParameter");

            // 16. DATETIME2 VT_NULL in non-equality predicate (WHERE D > ?) -> NotModelled.AdoDateTime2NullParameter (Finding 2).
            AdoCommandObject cmdDtGt = CreateAdoCommand();
            Ok(PutRef(cmdDtGt, "ActiveConnection", cn));
            Ok(Put(cmdDtGt, "CommandType", AdCmdText));
            Ok(Put(cmdDtGt, "CommandText", "SELECT ID, D FROM T WHERE D > ?"));
            DispatchObject pDtGt = Recover<DispatchObject>(Ok(Method(cmdDtGt, "CreateParameter", "p", AdVarWChar, AdParamInput, 42, DbNull())));
            Ok(Method(Recover<DispatchObject>(Ok(Get(cmdDtGt, "Parameters"))), "Append", pDtGt));
            AssertNotModelled(Method(cmdDtGt, "Execute"), "NotModelled.AdoDateTime2NullParameter");

            // 17. DATETIME2 VT_NULL on multi-parameter SELECT and surplus-parameter SELECT -> NotModelled.AdoDateTime2NullParameter (Finding 3).
            AdoCommandObject cmdDtMulti = CreateAdoCommand();
            Ok(PutRef(cmdDtMulti, "ActiveConnection", cn));
            Ok(Put(cmdDtMulti, "CommandType", AdCmdText));
            Ok(Put(cmdDtMulti, "CommandText", "SELECT ID, ? AS pv, D FROM T WHERE D = ?"));
            DispatchObject pDtM1 = Recover<DispatchObject>(Ok(Method(cmdDtMulti, "CreateParameter", "p1", AdVarWChar, AdParamInput, 42, DbNull())));
            DispatchObject pDtM2 = Recover<DispatchObject>(Ok(Method(cmdDtMulti, "CreateParameter", "p2", AdVarWChar, AdParamInput, 42, DbNull())));
            DispatchObject prmsDtMulti = Recover<DispatchObject>(Ok(Get(cmdDtMulti, "Parameters")));
            Ok(Method(prmsDtMulti, "Append", pDtM1));
            Ok(Method(prmsDtMulti, "Append", pDtM2));
            AssertNotModelled(Method(cmdDtMulti, "Execute"), "NotModelled.AdoDateTime2NullParameter");

            AdoCommandObject cmdDtSurplus = CreateAdoCommand();
            Ok(PutRef(cmdDtSurplus, "ActiveConnection", cn));
            Ok(Put(cmdDtSurplus, "CommandType", AdCmdText));
            Ok(Put(cmdDtSurplus, "CommandText", "SELECT ID, D FROM T WHERE D = ?"));
            DispatchObject pDtS1 = Recover<DispatchObject>(Ok(Method(cmdDtSurplus, "CreateParameter", "p1", AdVarWChar, AdParamInput, 42, DbNull())));
            DispatchObject pDtS2 = Recover<DispatchObject>(Ok(Method(cmdDtSurplus, "CreateParameter", "p2", AdInteger, AdParamInput, 4, 1)));
            DispatchObject prmsDtSurplus = Recover<DispatchObject>(Ok(Get(cmdDtSurplus, "Parameters")));
            Ok(Method(prmsDtSurplus, "Append", pDtS1));
            Ok(Method(prmsDtSurplus, "Append", pDtS2));
            AssertNotModelled(Method(cmdDtSurplus, "Execute"), "NotModelled.AdoDateTime2NullParameter");

            // 18. DATETIME2 VT_NULL with Prepared = True -> NotModelled.AdoDateTime2NullParameter (Finding 3).
            AdoCommandObject cmdDtPrep = CreateAdoCommand();
            Ok(PutRef(cmdDtPrep, "ActiveConnection", cn));
            Ok(Put(cmdDtPrep, "CommandType", AdCmdText));
            Ok(Put(cmdDtPrep, "Prepared", true));
            Ok(Put(cmdDtPrep, "CommandText", "SELECT ID, D FROM T WHERE D = ?"));
            DispatchObject pDtPrep = Recover<DispatchObject>(Ok(Method(cmdDtPrep, "CreateParameter", "p", AdVarWChar, AdParamInput, 42, DbNull())));
            Ok(Method(Recover<DispatchObject>(Ok(Get(cmdDtPrep, "Parameters"))), "Append", pDtPrep));
            AssertNotModelled(Method(cmdDtPrep, "Execute"), "NotModelled.AdoDateTime2NullParameter");

            // 19. DATETIME2 VT_NULL on UNION SELECT and named ad-hoc parameter -> NotModelled.AdoDateTime2NullParameter (Finding 3).
            AdoCommandObject cmdDtUnion = CreateAdoCommand();
            Ok(PutRef(cmdDtUnion, "ActiveConnection", cn));
            Ok(Put(cmdDtUnion, "CommandType", AdCmdText));
            Ok(Put(cmdDtUnion, "CommandText", "SELECT ID FROM T WHERE D = ? UNION ALL SELECT ID FROM T WHERE ID = 1"));
            DispatchObject pDtUnion = Recover<DispatchObject>(Ok(Method(cmdDtUnion, "CreateParameter", "p", AdVarWChar, AdParamInput, 42, DbNull())));
            Ok(Method(Recover<DispatchObject>(Ok(Get(cmdDtUnion, "Parameters"))), "Append", pDtUnion));
            AssertNotModelled(Method(cmdDtUnion, "Execute"), "NotModelled.AdoDateTime2NullParameter");

            AdoCommandObject cmdDtNamed = CreateAdoCommand();
            Ok(PutRef(cmdDtNamed, "ActiveConnection", cn));
            Ok(Put(cmdDtNamed, "CommandType", AdCmdText));
            Ok(Put(cmdDtNamed, "CommandText", "SELECT ID, D FROM T WHERE D = p"));
            DispatchObject pDtNamed = Recover<DispatchObject>(Ok(Method(cmdDtNamed, "CreateParameter", "p", AdVarWChar, AdParamInput, 42, DbNull())));
            Ok(Method(Recover<DispatchObject>(Ok(Get(cmdDtNamed, "Parameters"))), "Append", pDtNamed));
            AssertNotModelled(Method(cmdDtNamed, "Execute"), "NotModelled.AdoDateTime2NullParameter");

            // 20. DATETIME2 VT_NULL on saved undeclared query (adCmdStoredProc) -> NotModelled.AdoDateTime2NullParameter (Finding 2).
            AdoCommandObject cmdDtSaved = CreateAdoCommand();
            Ok(PutRef(cmdDtSaved, "ActiveConnection", cn));
            Ok(Put(cmdDtSaved, "CommandType", AdCmdStoredProc));
            Ok(Put(cmdDtSaved, "CommandText", "QDtUndecl"));
            DispatchObject pDtSaved = Recover<DispatchObject>(Ok(Method(cmdDtSaved, "CreateParameter", "p", AdVarWChar, AdParamInput, 42, DbNull())));
            Ok(Method(Recover<DispatchObject>(Ok(Get(cmdDtSaved, "Parameters"))), "Append", pDtSaved));
            AssertNotModelled(Method(cmdDtSaved, "Execute"), "NotModelled.AdoDateTime2NullParameter");
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }

        // 21. adUseClient(3) cursor location refuses both adBigInt(20) and DATETIME2 VT_NULL (Finding 3).
        AdoConnectionObject cnClient = CreateAdoConnection();
        Ok(Put(cnClient, "Provider", "Microsoft.ACE.OLEDB.16.0"));
        Ok(Put(cnClient, "CursorLocation", AdUseClient));
        Ok(Method(cnClient, "Open", $"Data Source={accdbPath};"));
        try
        {
            AdoCommandObject cmdClientBi = CreateAdoCommand();
            Ok(PutRef(cmdClientBi, "ActiveConnection", cnClient));
            Ok(Put(cmdClientBi, "CommandType", AdCmdText));
            Ok(Put(cmdClientBi, "CommandText", "SELECT ID, B FROM T WHERE B = ?"));
            DispatchObject pClientBi = Recover<DispatchObject>(Ok(Method(cmdClientBi, "CreateParameter", "p", AdBigInt, AdParamInput, 8, 0)));
            Ok(Method(Recover<DispatchObject>(Ok(Get(cmdClientBi, "Parameters"))), "Append", pClientBi));
            AssertNotModelled(Method(cmdClientBi, "Execute"), "NotModelled.AdoBigIntParameter");

            AdoCommandObject cmdClientDt = CreateAdoCommand();
            Ok(PutRef(cmdClientDt, "ActiveConnection", cnClient));
            Ok(Put(cmdClientDt, "CommandType", AdCmdText));
            Ok(Put(cmdClientDt, "CommandText", "SELECT ID, D FROM T WHERE D = ?"));
            DispatchObject pClientDt = Recover<DispatchObject>(Ok(Method(cmdClientDt, "CreateParameter", "p", AdVarWChar, AdParamInput, 42, DbNull())));
            Ok(Method(Recover<DispatchObject>(Ok(Get(cmdClientDt, "Parameters"))), "Append", pClientDt));
            AssertNotModelled(Method(cmdClientDt, "Execute"), "NotModelled.AdoDateTime2NullParameter");
        }
        finally
        {
            Ok(Method(cnClient, "Close"));
        }

        // 22. Jet 4 MDB: adBigInt(20) against Long column -> NotModelled.AdoBigIntParameter.
        string mdbPath = TempPath(".mdb");
        DatabaseObject dbM = CreateDaoDatabase(mdbPath, DbVersion40);
        Ok(Method(dbM, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY)", DbFailOnError));
        Ok(Method(dbM, "Execute", "INSERT INTO T VALUES (1)", DbFailOnError));
        Ok(Method(dbM, "Close"));

        AdoConnectionObject cnM = OpenAceConnection(mdbPath, mode: 1);
        try
        {
            AdoCommandObject cmdMdbBi = CreateAdoCommand();
            Ok(PutRef(cmdMdbBi, "ActiveConnection", cnM));
            Ok(Put(cmdMdbBi, "CommandType", AdCmdText));
            Ok(Put(cmdMdbBi, "CommandText", "SELECT ID FROM T WHERE ID = ?"));
            DispatchObject pMdbBi = Recover<DispatchObject>(Ok(Method(cmdMdbBi, "CreateParameter", "p", AdBigInt, AdParamInput, 8, 1)));
            Ok(Method(Recover<DispatchObject>(Ok(Get(cmdMdbBi, "Parameters"))), "Append", pMdbBi));
            AssertNotModelled(Method(cmdMdbBi, "Execute"), "NotModelled.AdoBigIntParameter");
        }
        finally
        {
            Ok(Method(cnM, "Close"));
        }
    }

    private void AssertDt2SingleRowMatch(AdoRecordsetObject rs, int expectedId)
    {
        Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        Assert.Equal(2, Int32Value(Ok(Get(flds, "Count"))));
        DispatchObject fId = Item(flds, 0);
        DispatchObject fD = Item(flds, 1);
        Assert.Equal(AdDBTimeStamp, Int32Value(Ok(Get(fD, "Type"))));
        Assert.Equal(42, Int32Value(Ok(Get(fD, "DefinedSize"))));
        Assert.Equal(106, Int32Value(Ok(Get(fD, "Attributes"))));
        Assert.Equal(expectedId, Int32Value(Ok(Get(fId, "Value"))));
        Failure readFail = Fail(Get(fD, "Value"));
        Assert.Equal(unchecked((int)0x80040E21), readFail.Scode);
        Assert.Equal(AceErrorSource, readFail.Source);
        Assert.Equal(5000000, readFail.HelpContext);
        Assert.Equal(AdoObject.IidRowset, readFail.ErrorInfoIid);
        Ok(Method(rs, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(rs, "EOF"))));
    }

    private void AssertDt2NullCriteriaFailure(AdoConnectionObject cn, Failure fail)
    {
        Assert.Equal(unchecked((int)0x80040E07), fail.Scode);
        Assert.Equal(AceErrorSource, fail.Source);
        Assert.Equal("Data type mismatch in criteria expression.", fail.Description);
        Assert.Equal(5003071, fail.HelpContext);
        Assert.Equal(AdoObject.IidCommand, fail.ErrorInfoIid);
        AssertAdoError0(cn, unchecked((int)0x80040E07), "3464", -539888598, "Data type mismatch in criteria expression.");
    }

    private void AssertAdoError0(AdoConnectionObject cn, int expectedNumber, string expectedSqlState, int expectedNativeError, string expectedDescription)
    {
        DispatchObject errs = Recover<DispatchObject>(Ok(Get(cn, "Errors")));
        Assert.Equal(1, Int32Value(Ok(Get(errs, "Count"))));
        DispatchObject e0 = Item(errs, 0);
        Assert.Equal(expectedNumber, Int32Value(Ok(Get(e0, "Number"))));
        Assert.Equal(expectedSqlState, TextValue(Ok(Get(e0, "SQLState"))));
        Assert.Equal(expectedNativeError, Int32Value(Ok(Get(e0, "NativeError"))));
        Assert.Equal(AceErrorSource, TextValue(Ok(Get(e0, "Source"))));
        Assert.Equal(expectedDescription, TextValue(Ok(Get(e0, "Description"))));
    }

    private void ClearAdoErrors(AdoConnectionObject cn)
    {
        DispatchObject errs = Recover<DispatchObject>(Ok(Get(cn, "Errors")));
        Ok(Method(errs, "Clear"));
    }

    private CallResult PutDate(DispatchObject target, string member, double oleDate)
    {
        MemberDecl decl = target.Declaration.Member(member, InvokeKind.PropertyPut);
        NativeVariant cell = new() { Vt = (ushort)VarType.Date, Double = oleDate };
        nint[] cells = [(nint)(&cell)];
        return target.Run(decl, cells);
    }

    private static byte ByteValue(CallResult result)
    {
        try
        {
            NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
            Assert.Equal(VarType.UI1, (VarType)v.Vt);
            return (byte)v.Int64;
        }
        finally
        {
            result.ReleaseUntaken();
        }
    }

    private static long Int64Value(CallResult result)
    {
        try
        {
            NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
            Assert.Equal(VarType.I8, (VarType)v.Vt);
            return v.Int64;
        }
        finally
        {
            result.ReleaseUntaken();
        }
    }

    private static void AssertDateValue(CallResult result, double expected)
    {
        try
        {
            NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
            Assert.Equal(VarType.Date, (VarType)v.Vt);
            Assert.Equal(expected, v.Double);
        }
        finally
        {
            result.ReleaseUntaken();
        }
    }

    private static void AssertVarType(CallResult result, VarType expected)
    {
        try
        {
            NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
            Assert.Equal(expected, (VarType)v.Vt);
        }
        finally
        {
            result.ReleaseUntaken();
        }
    }

    private static void AssertDecimalZero(CallResult result)
    {
        try
        {
            NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
            Assert.Equal(VarType.Decimal, (VarType)v.Vt);
            decimal dec = *(decimal*)&v;
            Assert.Equal(0m, dec);
        }
        finally
        {
            result.ReleaseUntaken();
        }
    }

    private static void AssertNotModelled(CallResult result, string expectedKey)
    {
        Failure fail = Fail(result);
        Assert.Equal(FailureKind.NotModelled, fail.Kind);
        Assert.Equal(HResults.E_NOTIMPL, fail.Scode);
        Assert.StartsWith(expectedKey + ":", fail.Description, StringComparison.Ordinal);
    }
}
