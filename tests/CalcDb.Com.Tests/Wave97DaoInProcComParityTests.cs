using System.Runtime.InteropServices;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 97 Track 2 DAO/ADO/Core in-process COM parity tests grounded in sealed ACE 16 evidence records
/// (R-DAO-1, R-ADO-1, R-SQL-1, R-SQL-2, R-CAT-1, R-LINK-1, R-CALC-1, R-TXN-1).
/// </summary>
public sealed unsafe class Wave97DaoInProcComParityTests : ComManagedTestBase
{
    private const string Sql1Accdb = "994665d7ae99924b0265535182f532d2f9ebfeb67690b4fa241efcc539f28c65"; // r-sql-1-accdb-main.accdb
    private const string FixExprSql1Accdb = "4da03bd3e91da6cc916cb2d6d6eb9473c38d7d54b8276baa0cf941167dfe6ff7"; // r-fix-expr-sql-sql1.accdb
    private const string CalcRebuildAccdb = "da6db6ad8b79a461db18ca2d4392132713ea644815152641ef6193290c5fdfd5"; // r-cplx-rebuild-cx-calc.accdb
    private const string EncLinkSrcAccdb = "e330c1b86c6cd50bfe15b1e93e15289b6edf463786508db9df099f8f8d9c8866"; // r-enc-link-src.accdb
    private const string EncLinkSrcPwdAccdb = "ba1dede8f00e31c58d0a2c725758c1047398aa342e9c97755d138b9a412a4b5d"; // r-enc-link-srcpwd.accdb
    private const string LockAccdb = "3151e8ba5ecdcea3d9100e9f2f047d7ed4c355d43f2c7cf34b309481ff9e7bad"; // r-q-cat-txn-lock-lock-accdb.accdb

    [Fact]
    public void Demand_saved_querydef_where_div_zero_maps_to_3071_and_3021_until_next_row()
    {
        // evidence/r-q-expr-sql/demand-saved-querydefs call 35[1].3: mid-scan WHERE 1 / z > 0 division by zero
        // (SqlPhase.Fetch 11) on Snapshot MoveNext surfaces DAO 3071 without IErrorInfo, enters temporary 3021 state
        // on Field.Value with EOF=False, and recovers on the next MoveNext.
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE Bad (id LONG CONSTRAINT PK_Bad PRIMARY KEY, z LONG)", 128));
        Ok(Method(db, "Execute", "INSERT INTO Bad (id, z) VALUES (1, 1)", 128));
        Ok(Method(db, "Execute", "INSERT INTO Bad (id, z) VALUES (2, 1)", 128));
        Ok(Method(db, "Execute", "INSERT INTO Bad (id, z) VALUES (3, 0)", 128));
        Ok(Method(db, "Execute", "INSERT INTO Bad (id, z) VALUES (4, 1)", 128));
        _ = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "QWhere", "SELECT id FROM Bad WHERE 1 / z > 0;")));

        SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "QWhere", DbOpenSnapshot)));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject fId = Item(flds, 0);

        Assert.Equal(1, Int32Value(Ok(Get(fId, "Value"))));
        Ok(Method(rs, "MoveNext"));
        Assert.Equal(2, Int32Value(Ok(Get(fId, "Value"))));

        CallResult divFail = Method(rs, "MoveNext");
        Assert.NotNull(divFail.Failure);
        Assert.Equal(FailureKind.Dao, divFail.Failure!.Kind);
        Assert.Equal(3071, divFail.Failure.Number);
        Assert.Equal("DAO.Recordset", divFail.Failure.Source);
        Assert.False(divFail.Failure.PublishesErrorInfo);

        Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
        CallResult lostVal = Get(fId, "Value");
        Assert.NotNull(lostVal.Failure);
        Assert.Equal(3021, lostVal.Failure!.Number);
        Assert.True(lostVal.Failure.PublishesErrorInfo);

        Ok(Method(rs, "MoveNext"));
        Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
        Assert.Equal(4, Int32Value(Ok(Get(fId, "Value"))));

        Ok(Method(rs, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(rs, "EOF"))));
        Ok(Method(rs, "Close"));
    }

    [Fact]
    public void Bind_param_fresh_open_snapshot_survives_QueryDef_SQL_put_and_MoveFirst()
    {
        // evidence/r-q-expr-sql/bind-param-fresh-open calls 41 & 43: snapshots opened from a parameterized saved
        // QueryDef projecting only an expression ("SELECT pl + 1 AS v FROM One;") succeed on MoveFirst() and keep
        // their open-time bound parameter values after QueryDef.SQL is rewritten.
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE One (id LONG CONSTRAINT PK_One PRIMARY KEY)", 128));
        Ok(Method(db, "Execute", "INSERT INTO One (id) VALUES (1)", 128));

        QueryDefObject qbp = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "QBp", "PARAMETERS pl Long; SELECT pl + 1 AS v FROM One;")));
        DispatchObject prms = Recover<DispatchObject>(Ok(Get(qbp, "Parameters")));
        DispatchObject pPl = Item(prms, "pl");

        Ok(Put(pPl, "Value", 1));
        SelectRecordsetObject qrs0 = Recover<SelectRecordsetObject>(Ok(Method(qbp, "OpenRecordset", DbOpenSnapshot)));
        Assert.Equal(2, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(qrs0, "Fields"))), 0), "Value"))));

        Ok(Put(pPl, "Value", 2));
        SelectRecordsetObject qrs1 = Recover<SelectRecordsetObject>(Ok(Method(qbp, "OpenRecordset", DbOpenSnapshot)));
        Assert.Equal(3, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(qrs1, "Fields"))), 0), "Value"))));

        Ok(Method(qrs0, "MoveFirst"));
        Assert.Equal(2, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(qrs0, "Fields"))), 0), "Value"))));

        Ok(Put(qbp, "SQL", "PARAMETERS pl Long; SELECT pl + 10 AS v FROM One;"));
        SelectRecordsetObject qrs2 = Recover<SelectRecordsetObject>(Ok(Method(qbp, "OpenRecordset", DbOpenSnapshot)));
        Assert.Equal(12, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(qrs2, "Fields"))), 0), "Value"))));

        Ok(Method(qrs0, "MoveFirst"));
        Assert.Equal(2, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(qrs0, "Fields"))), 0), "Value"))));
        Ok(Method(qrs1, "MoveFirst"));
        Assert.Equal(3, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(qrs1, "Fields"))), 0), "Value"))));

        Ok(Method(qrs2, "Close"));
        Ok(Method(qrs1, "Close"));
        Ok(Method(qrs0, "Close"));
    }

    [Fact]
    public void Ado_decimal_and_currency_union_report_Attributes_122()
    {
        // evidence/r-fix-expr-sql/ado-decimal-union calls 22 & 35: UNION of Currency + Decimal reports
        // adCurrency(6)/Prec=19/Scale=255/Attributes=122, and Decimal + Currency reports adNumeric(131)/DefinedSize=19/Prec=22/Scale=4/Attributes=122.
        string path = CopyFixture(FixExprSql1Accdb, ".accdb");
        AdoConnectionObject cn = OpenAceConnection(path, mode: 1);

        AdoRecordsetObject ar0 = Recover<AdoRecordsetObject>(Ok(Method(cn, "Execute", "SELECT c AS v FROM N UNION SELECT x FROM ND")));
        DispatchObject f0 = Item(Recover<DispatchObject>(Ok(Get(ar0, "Fields"))), 0);
        Assert.Equal(6, Int32Value(Ok(Get(f0, "Type"))));
        Assert.Equal(8, Int32Value(Ok(Get(f0, "DefinedSize"))));
        Assert.Equal((byte)19, ByteValue(Ok(Get(f0, "Precision"))));
        Assert.Equal((byte)255, ByteValue(Ok(Get(f0, "NumericScale"))));
        Assert.Equal(122, Int32Value(Ok(Get(f0, "Attributes"))));
        Ok(Method(ar0, "Close"));

        AdoRecordsetObject ar1 = Recover<AdoRecordsetObject>(Ok(Method(cn, "Execute", "SELECT x AS v FROM ND UNION SELECT c FROM N")));
        DispatchObject f1 = Item(Recover<DispatchObject>(Ok(Get(ar1, "Fields"))), 0);
        Assert.Equal(131, Int32Value(Ok(Get(f1, "Type"))));
        Assert.Equal(19, Int32Value(Ok(Get(f1, "DefinedSize"))));
        Assert.Equal((byte)22, ByteValue(Ok(Get(f1, "Precision"))));
        Assert.Equal((byte)4, ByteValue(Ok(Get(f1, "NumericScale"))));
        Assert.Equal(122, Int32Value(Ok(Get(f1, "Attributes"))));
        Ok(Method(ar1, "Close"));
    }

    [Fact]
    public void Dao_decimal_union_snapshot_reports_Precision_22_and_Scale_4()
    {
        // evidence/r-fix-expr-sql/union-types-decimal calls 34, 49, 64, 79: DAO snapshot over Decimal UNION Currency
        // reports Type=20, Size=16, Precision=22, Scale=4.
        string path = CopyFixture(FixExprSql1Accdb, ".accdb");
        DatabaseObject db = OpenDaoPath(path, readOnly: true);

        SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT x AS v FROM ND UNION SELECT c FROM N", DbOpenSnapshot)));
        DispatchObject fld = Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), 0);
        Assert.Equal((short)20, Int16Value(Ok(Get(fld, "Type"))));
        Assert.Equal(16, Int32Value(Ok(Get(fld, "Size"))));
        DispatchObject props = Recover<DispatchObject>(Ok(Get(fld, "Properties")));
        Assert.Equal((short)22, Int16Value(Ok(Get(Item(props, "Precision"), "Value"))));
        Assert.Equal((short)4, Int16Value(Ok(Get(Item(props, "Scale"), "Value"))));
        Ok(Method(rs, "Close"));
    }

    [Fact]
    public void Temp_QueryDef_ungrouped_aggregate_Precision_and_Scale_fail_3078_while_adhoc_fails_3021()
    {
        // evidence/r-sql-1/agg-arg-kinds call 63 (akqrs) vs call 8 (ak1):
        // temporary QueryDef ungrouped aggregate snapshot fails DAO 3078 naming '#Temporary QueryDef#' on Precision/Scale,
        // while ad-hoc Database.OpenRecordset still fails DAO 3021 ("No current record.").
        string path = CopyFixture(Sql1Accdb, ".accdb");
        DatabaseObject db = OpenDaoPath(path, readOnly: true);

        QueryDefObject akq = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", "PARAMETERS pc Currency, pd Double, pl Long; SELECT Sum(pc) AS sc, Sum(pd) AS sd, Sum(pl) AS sl FROM N;")));
        DispatchObject prms = Recover<DispatchObject>(Ok(Get(akq, "Parameters")));
        Ok(Put(Item(prms, "pc"), "Value", 1.5d));
        Ok(Put(Item(prms, "pd"), "Value", 2.5d));
        Ok(Put(Item(prms, "pl"), "Value", 3));
        SelectRecordsetObject akqrs = Recover<SelectRecordsetObject>(Ok(Method(akq, "OpenRecordset", DbOpenSnapshot)));
        DispatchObject props = Recover<DispatchObject>(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(akqrs, "Fields"))), 0), "Properties")));

        CallResult precFail = Get(Item(props, "Precision"), "Value");
        Assert.NotNull(precFail.Failure);
        Assert.Equal(3078, precFail.Failure!.Number);
        Assert.Equal("DAO.Field", precFail.Failure.Source);
        Assert.Contains("#Temporary QueryDef#", precFail.Failure.Description);
        Assert.False(precFail.Failure.PublishesErrorInfo);

        CallResult scaleFail = Get(Item(props, "Scale"), "Value");
        Assert.NotNull(scaleFail.Failure);
        Assert.Equal(3078, scaleFail.Failure!.Number);
        Assert.Equal("DAO.Field", scaleFail.Failure.Source);
        Assert.Contains("#Temporary QueryDef#", scaleFail.Failure.Description);
        Ok(Method(akqrs, "Close"));

        SelectRecordsetObject adhoc = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT Sum(1) AS s1 FROM N", DbOpenSnapshot)));
        DispatchObject adhocProps = Recover<DispatchObject>(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(adhoc, "Fields"))), 0), "Properties")));
        CallResult adhocPrec = Get(Item(adhocProps, "Precision"), "Value");
        Assert.NotNull(adhocPrec.Failure);
        Assert.Equal(3021, adhocPrec.Failure!.Number);
        Ok(Method(adhoc, "Close"));
    }

    [Fact]
    public void Crosstab_fixed_pivot_IN_reports_1033_and_dynamic_pivot_fails_3018()
    {
        // evidence/r-sql-1/b-in-contexts calls 28 (in3: fixed PIVOT IN) & 38 (in4: dynamic PIVOT):
        // fixed IN(...) pivot columns report Precision=1033, Scale=0; dynamic pivot columns fail DAO 3018
        // ("Could not find field.") from DAO.Field without IErrorInfo.
        string path = CopyFixture(Sql1Accdb, ".accdb");
        DatabaseObject db = OpenDaoPath(path, readOnly: true);

        SelectRecordsetObject in3 = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "TRANSFORM Sum(qty) AS s SELECT lid FROM R GROUP BY lid PIVOT rid IN (10, 12, 99)", DbOpenSnapshot)));
        DispatchObject f3 = Recover<DispatchObject>(Ok(Get(in3, "Fields")));
        for (int i = 0; i < 4; i++)
        {
            DispatchObject p = Recover<DispatchObject>(Ok(Get(Item(f3, i), "Properties")));
            Assert.Equal((short)1033, Int16Value(Ok(Get(Item(p, "Precision"), "Value"))));
            Assert.Equal((short)0, Int16Value(Ok(Get(Item(p, "Scale"), "Value"))));
        }
        Ok(Method(in3, "Close"));

        SelectRecordsetObject in4 = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "TRANSFORM Sum(qty) AS s SELECT lid FROM R GROUP BY lid PIVOT rid", DbOpenSnapshot)));
        DispatchObject f4 = Recover<DispatchObject>(Ok(Get(in4, "Fields")));
        DispatchObject rowKeyProps = Recover<DispatchObject>(Ok(Get(Item(f4, 0), "Properties")));
        Assert.Equal((short)1033, Int16Value(Ok(Get(Item(rowKeyProps, "Precision"), "Value"))));
        Assert.Equal((short)0, Int16Value(Ok(Get(Item(rowKeyProps, "Scale"), "Value"))));

        DispatchObject dynPivotProps = Recover<DispatchObject>(Ok(Get(Item(f4, 1), "Properties")));
        CallResult dynPrec = Get(Item(dynPivotProps, "Precision"), "Value");
        Assert.NotNull(dynPrec.Failure);
        Assert.Equal(3018, dynPrec.Failure!.Number);
        Assert.Equal("DAO.Field", dynPrec.Failure.Source);
        Assert.Equal("Could not find field.", dynPrec.Failure.Description);
        Assert.False(dynPrec.Failure.PublishesErrorInfo);

        CallResult dynScale = Get(Item(dynPivotProps, "Scale"), "Value");
        Assert.NotNull(dynScale.Failure);
        Assert.Equal(3018, dynScale.Failure!.Number);
        Assert.Equal("DAO.Field", dynScale.Failure.Source);
        Assert.Equal("Could not find field.", dynScale.Failure.Description);
        Ok(Method(in4, "Close"));
    }

    [Fact]
    public void Sql_length_limit_3035_sets_null_HelpFile_and_negative_one_HelpContext()
    {
        // evidence/r-sql-1/b-limit-length calls 106 & 116; evidence/r-q-expr-sql/sqlb-limit-length calls 29 & 40:
        // OpenRecordset and temporary CreateQueryDef("", longSql) at >= 65534 chars fail DAO 3035 from DAO.Database
        // with HelpFile=null, HelpContext=-1 (0xFFFFFFFF), and no IErrorInfo.
        string path = CopyFixture(Sql1Accdb, ".accdb");
        DatabaseObject db = OpenDaoPath(path, readOnly: true);
        string longSql = "SELECT " + new string(' ', 65600) + "id FROM L";

        CallResult openFail = Method(db, "OpenRecordset", longSql, DbOpenSnapshot);
        Assert.NotNull(openFail.Failure);
        Assert.Equal(3035, openFail.Failure!.Number);
        Assert.Equal("DAO.Database", openFail.Failure.Source);
        Assert.Equal("System resource exceeded.", openFail.Failure.Description);
        Assert.Null(openFail.Failure.HelpFile);
        Assert.Equal(-1, openFail.Failure.HelpContext);
        Assert.False(openFail.Failure.PublishesErrorInfo);

        CallResult qdFail = Method(db, "CreateQueryDef", "", longSql);
        Assert.NotNull(qdFail.Failure);
        Assert.Equal(3035, qdFail.Failure!.Number);
        Assert.Equal("DAO.Database", qdFail.Failure.Source);
        Assert.Equal("System resource exceeded.", qdFail.Failure.Description);
        Assert.Null(qdFail.Failure.HelpFile);
        Assert.Equal(-1, qdFail.Failure.HelpContext);
        Assert.False(qdFail.Failure.PublishesErrorInfo);
    }

    [Fact]
    public void Mixed_credential_linked_table_SQL_threads_entry_Connect_into_AcquireLinkedSession()
    {
        // evidence/r-enc-link/link-credentials, pushdown-link-vs-local, update-through-link:
        // ComSqlDatabase threads linkedEntry.Connect into ISqlSessionHost.AcquireLinkedSession so a database holding
        // both an unencrypted linked table (LK) and a password-protected linked table (LKP, PWD=secret1) queries both cleanly.
        string dir = CreateTempDir("calcdb-w97-link-");
        ArtifactStore store = ArtifactStore.ForRepository(DeclarationGenerationTests.Root());
        string srcPath = Path.Combine(dir, "src.accdb");
        string srcPwdPath = Path.Combine(dir, "srcpwd.accdb");
        string frontPath = Path.Combine(dir, "front.accdb");
        File.WriteAllBytes(srcPath, store.ReadAll(EncLinkSrcAccdb));
        File.WriteAllBytes(srcPwdPath, store.ReadAll(EncLinkSrcPwdAccdb));

        DatabaseObject db = CreateDaoDatabase(frontPath);
        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));

        DispatchObject lk = Recover<DispatchObject>(Ok(Method(db, "CreateTableDef", "LK")));
        Ok(Put(lk, "Connect", $";DATABASE={srcPath}"));
        Ok(Put(lk, "SourceTableName", "SRC"));
        Ok(Method(tds, "Append", lk));

        DispatchObject lkp = Recover<DispatchObject>(Ok(Method(db, "CreateTableDef", "LKP")));
        Ok(Put(lkp, "Connect", $";DATABASE={srcPwdPath};PWD=secret1"));
        Ok(Put(lkp, "SourceTableName", "SRC"));
        Ok(Put(lkp, "Attributes", 131072)); // dbAttachSavePWD
        Ok(Method(tds, "Append", lkp));

        // Verify SQL queries over both the password-protected link (LKP, using linkedEntry.Connect) and the
        // unencrypted link (LK) succeed on the same Database session, plus DML update through LK.
        SelectRecordsetObject rsPwd = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, V FROM LKP ORDER BY ID", DbOpenSnapshot)));
        Assert.Equal(1, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rsPwd, "Fields"))), 0), "Value"))));
        Ok(Method(rsPwd, "Close"));

        SelectRecordsetObject rsPlain = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, V FROM LK WHERE V = 'a' ORDER BY ID", DbOpenSnapshot)));
        Assert.Equal(1, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rsPlain, "Fields"))), 0), "Value"))));
        Ok(Method(rsPlain, "Close"));

        Ok(Method(db, "Execute", "UPDATE LK SET N = 'upd' WHERE D = 10", 128));
        Assert.Equal(3, Int32Value(Ok(Get(db, "RecordsAffected"))));
    }

    [Fact]
    public void Calc_schema_change_keeps_TableDef_Fields_cached_across_SQL_ALTER_DROP_COLUMN_until_Refresh()
    {
        // evidence/r-cplx-rebuild/calc-schema-change calls 43, 62, 69, 92, 99, 112, 127:
        // TableDef.Fields stays cached across SQL ALTER TABLE DROP COLUMN without Refresh() (Count remains 12 with D
        // and C_text still present including C_text.Expression), DAO Field.Name put updates it in place (A -> A2),
        // DAO Fields.Append appends C_new to the cached 12 -> Count 13, and Fields.Refresh() reloads live columns (11).
        string path = CopyFixture(CalcRebuildAccdb, ".accdb");
        DatabaseObject db = OpenDaoPath(path, readOnly: false);

        // Initial fetch populates session TableDef.Fields cache (12 columns).
        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Assert.Equal((short)12, Int16Value(Ok(Get(Recover<DispatchObject>(Ok(Get(Item(tds, "T"), "Fields"))), "Count"))));

        // DAO rename A -> A2 is immediately reflected.
        Ok(Put(Item(Recover<DispatchObject>(Ok(Get(Item(tds, "T"), "Fields"))), "A"), "Name", "A2"));
        Assert.Equal("A2", TextValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(Item(tds, "T"), "Fields"))), 1), "Name"))));

        // SQL ALTER TABLE DROP COLUMN D and C_text leave cached TableDef.Fields at Count=12 until Refresh.
        Ok(Method(db, "Execute", "ALTER TABLE T DROP COLUMN D"));
        DispatchObject fAfterDropD = Recover<DispatchObject>(Ok(Get(Item(tds, "T"), "Fields")));
        Assert.Equal((short)12, Int16Value(Ok(Get(fAfterDropD, "Count"))));
        Assert.Equal("D", TextValue(Ok(Get(Item(fAfterDropD, 4), "Name"))));

        Ok(Method(db, "Execute", "ALTER TABLE T DROP COLUMN C_text"));
        DispatchObject fAfterDropCalc = Recover<DispatchObject>(Ok(Get(Item(tds, "T"), "Fields")));
        Assert.Equal((short)12, Int16Value(Ok(Get(fAfterDropCalc, "Count"))));
        Assert.Equal("[S] & \"-x\"", TextValue(Ok(Get(Item(fAfterDropCalc, 8), "Expression"))));

        // Explicit Fields.Refresh() on T reloads live columns (12 - 2 dropped = 10).
        Ok(Method(fAfterDropCalc, "Refresh"));
        Assert.Equal((short)10, Int16Value(Ok(Get(fAfterDropCalc, "Count"))));

        // Verify Fields.Refresh() also reloads live columns after SQL ALTER TABLE DROP COLUMN on a regular table.
        string scratchPath = TempPath(".accdb");
        DatabaseObject scratchDb = CreateDaoDatabase(scratchPath);
        Ok(Method(scratchDb, "Execute", "CREATE TABLE S (ID LONG CONSTRAINT PK_S PRIMARY KEY, A LONG, B LONG)"));
        DispatchObject stdfs = Recover<DispatchObject>(Ok(Get(scratchDb, "TableDefs")));
        Ok(Method(stdfs, "Refresh"));
        DispatchObject sFields = Recover<DispatchObject>(Ok(Get(Item(stdfs, "S"), "Fields")));
        Assert.Equal((short)3, Int16Value(Ok(Get(sFields, "Count"))));

        Ok(Method(scratchDb, "Execute", "ALTER TABLE S DROP COLUMN B"));
        Assert.Equal((short)3, Int16Value(Ok(Get(Recover<DispatchObject>(Ok(Get(Item(stdfs, "S"), "Fields"))), "Count"))));

        Ok(Method(sFields, "Refresh"));
        Assert.Equal((short)2, Int16Value(Ok(Get(sFields, "Count"))));
        Assert.Equal("A", TextValue(Ok(Get(Item(sFields, 1), "Name"))));
    }

    [Fact]
    public void Select_Field_Properties_admits_snapshot_single_col_expr_derived_GroupKey_and_Decimal_GroupKey()
    {
        // evidence/r-sql-1/b-output-names call 50, r-sql-1/eq-cross-type calls 8/18/48,
        // and r-fix-expr-sql/eq-decimal-bigint-groups call 49.
        string path = CopyFixture(Sql1Accdb, ".accdb");
        DatabaseObject db = OpenDaoPath(path, readOnly: true);

        // 1. b-output-names call 50: snapshot single-column expressions (id + 1 AS e, name & 'x' AS f) -> Precision=1033, Scale=0.
        SelectRecordsetObject on = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT id + 1 AS e, name & 'x' AS f FROM L WHERE 1 = 0", DbOpenSnapshot)));
        DispatchObject onFields = Recover<DispatchObject>(Ok(Get(on, "Fields")));
        for (int i = 0; i < 2; i++)
        {
            DispatchObject p = Recover<DispatchObject>(Ok(Get(Item(onFields, i), "Properties")));
            Assert.Equal((short)1033, Int16Value(Ok(Get(Item(p, "Precision"), "Value"))));
            Assert.Equal((short)0, Int16Value(Ok(Get(Item(p, "Scale"), "Value"))));
        }
        Ok(Method(on, "Close"));

        // 2. eq-cross-type call 8: derived UNION GroupKey (SourceColumn == null) -> Precision=1033, Scale=0.
        SelectRecordsetObject eq = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT v, Count(*) AS n FROM (SELECT i AS v FROM N UNION ALL SELECT d FROM N) GROUP BY v", DbOpenSnapshot)));
        DispatchObject eqFields = Recover<DispatchObject>(Ok(Get(eq, "Fields")));
        for (int i = 0; i < 2; i++)
        {
            DispatchObject p = Recover<DispatchObject>(Ok(Get(Item(eqFields, i), "Properties")));
            Assert.Equal((short)1033, Int16Value(Ok(Get(Item(p, "Precision"), "Value"))));
            Assert.Equal((short)0, Int16Value(Ok(Get(Item(p, "Scale"), "Value"))));
        }
        Ok(Method(eq, "Close"));

        // 2b. eq-cross-type call 48: SELECT DISTINCT over derived UNION (DerivedColumn, SourceTable/Field="") -> Precision=1033, Scale=0.
        SelectRecordsetObject eqDist = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT DISTINCT v FROM (SELECT dt AS v FROM N UNION ALL SELECT d FROM N)", DbOpenSnapshot)));
        DispatchObject eqDistProps = Recover<DispatchObject>(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(eqDist, "Fields"))), 0), "Properties")));
        Assert.Equal((short)1033, Int16Value(Ok(Get(Item(eqDistProps, "Precision"), "Value"))));
        Assert.Equal((short)0, Int16Value(Ok(Get(Item(eqDistProps, "Scale"), "Value"))));
        Ok(Method(eqDist, "Close"));

        // 3. eq-decimal-bigint-groups calls 49 & 103:
        // call 49: GroupKey over stored Decimal(18,4) -> Precision=18, Scale=4; Count(*) -> Precision=1033, Scale=0.
        // call 103: GroupKey over derived Decimal UNION -> Precision=22, Scale=4; Count(*) -> Precision=1033, Scale=0.
        string fixPath = CopyFixture(FixExprSql1Accdb, ".accdb");
        DatabaseObject fixDb = OpenDaoPath(fixPath, readOnly: true);
        SelectRecordsetObject dg = Recover<SelectRecordsetObject>(Ok(Method(fixDb, "OpenRecordset", "SELECT x, Count(*) AS n FROM ND GROUP BY x", DbOpenSnapshot)));
        DispatchObject dgFields = Recover<DispatchObject>(Ok(Get(dg, "Fields")));
        DispatchObject pX = Recover<DispatchObject>(Ok(Get(Item(dgFields, 0), "Properties")));
        Assert.Equal((short)18, Int16Value(Ok(Get(Item(pX, "Precision"), "Value"))));
        Assert.Equal((short)4, Int16Value(Ok(Get(Item(pX, "Scale"), "Value"))));
        DispatchObject pN = Recover<DispatchObject>(Ok(Get(Item(dgFields, 1), "Properties")));
        Assert.Equal((short)1033, Int16Value(Ok(Get(Item(pN, "Precision"), "Value"))));
        Assert.Equal((short)0, Int16Value(Ok(Get(Item(pN, "Scale"), "Value"))));
        Ok(Method(dg, "Close"));

        SelectRecordsetObject dgUnion = Recover<SelectRecordsetObject>(Ok(Method(fixDb, "OpenRecordset", "SELECT v, Count(*) AS n FROM (SELECT x AS v FROM ND UNION ALL SELECT c FROM N) GROUP BY v", DbOpenSnapshot)));
        DispatchObject dgUnionFields = Recover<DispatchObject>(Ok(Get(dgUnion, "Fields")));
        DispatchObject pUv = Recover<DispatchObject>(Ok(Get(Item(dgUnionFields, 0), "Properties")));
        Assert.Equal((short)22, Int16Value(Ok(Get(Item(pUv, "Precision"), "Value"))));
        Assert.Equal((short)4, Int16Value(Ok(Get(Item(pUv, "Scale"), "Value"))));
        DispatchObject pUn = Recover<DispatchObject>(Ok(Get(Item(dgUnionFields, 1), "Properties")));
        Assert.Equal((short)1033, Int16Value(Ok(Get(Item(pUn, "Precision"), "Value"))));
        Assert.Equal((short)0, Int16Value(Ok(Get(Item(pUn, "Scale"), "Value"))));
        Ok(Method(dgUnion, "Close"));
    }

    [Fact]
    public void CreateField_and_CreateRelation_reject_over_64_char_names_with_3001()
    {
        // evidence/r-q-cat-txn-lock/cat-b-names-fields-indexes-relations calls 105, 114, 196:
        // 64-char CreateField succeeds; 65-char CreateField fails 3001 (DAO.TableDef); 65-char CreateRelation fails 3001 (DAO.Database).
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE NF (ID LONG CONSTRAINT PK_NF PRIMARY KEY)", 128));
        Ok(Method(db, "Execute", "CREATE TABLE NP (ID LONG CONSTRAINT PK_NP PRIMARY KEY)", 128));
        Ok(Method(db, "Execute", "CREATE TABLE NC (ID LONG CONSTRAINT PK_NC PRIMARY KEY, PID LONG)", 128));

        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tds, "Refresh"));
        DispatchObject nt = Item(tds, "NF");
        DispatchObject f64 = Recover<DispatchObject>(Ok(Method(nt, "CreateField", new string('f', 64), 4)));
        Ok(Method(Recover<DispatchObject>(Ok(Get(nt, "Fields"))), "Append", f64));

        CallResult field65 = Method(nt, "CreateField", new string('g', 65), 4);
        Assert.NotNull(field65.Failure);
        Assert.Equal(3001, field65.Failure!.Number);
        Assert.Equal("DAO.TableDef", field65.Failure.Source);
        Assert.Equal(DaoErrors.InvalidArgument, field65.Failure.Description);
        Assert.False(field65.Failure.PublishesErrorInfo);

        CallResult rel65 = Method(db, "CreateRelation", new string('r', 65), "NP", "NC", 0);
        Assert.NotNull(rel65.Failure);
        Assert.Equal(3001, rel65.Failure!.Number);
        Assert.Equal("DAO.Database", rel65.Failure.Source);
        Assert.Equal(DaoErrors.InvalidArgument, rel65.Failure.Description);
        Assert.False(rel65.Failure.PublishesErrorInfo);

        // Unrecorded draft CreateField >64 chars stays refused by name.
        DispatchObject draftTd = Recover<DispatchObject>(Ok(Method(db, "CreateTableDef", "DraftT")));
        CallResult draftField65 = Method(draftTd, "CreateField", new string('g', 65), 4);
        Assert.NotNull(draftField65.Failure);
        Assert.Equal(FailureKind.NotModelled, draftField65.Failure!.Kind);
        Assert.StartsWith("NotModelled.DaoCreateFieldNameOver64:", draftField65.Failure.Description);
    }

    [Fact]
    public void Database_Execute_DDL_after_QueryDef_Execute_DML_reports_last_DML_RecordsAffected()
    {
        // evidence/r-q-cat-txn-lock/cat-i-saved-append-after-rule-change calls 18, 69, 86, 110-111 &
        // evidence/r-cat-1b/qd-execute-action-saved: QueryDef.Execute leaves Database.RecordsAffected unchanged (0)
        // immediately after running, while a later Database.Execute DDL reports that remembered DML count (1).
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, B LONG)"));
        QueryDefObject qh = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "QIns", "PARAMETERS pId Long, pB Long; INSERT INTO T (ID, B) VALUES ([pId], [pB]);")));
        DispatchObject prms = Recover<DispatchObject>(Ok(Get(qh, "Parameters")));

        Ok(Put(Item(prms, "pId"), "Value", 1));
        Ok(Put(Item(prms, "pB"), "Value", 5));
        Ok(Method(qh, "Execute", 128));
        Assert.Equal(1, Int32Value(Ok(Get(qh, "RecordsAffected"))));
        Assert.Equal(0, Int32Value(Ok(Get(db, "RecordsAffected"))));

        // A failed QueryDef.Execute clears qh.RecordsAffected to 0 without clearing the remembered DML count for later DDL.
        Ok(Put(Item(prms, "pId"), "Value", 1));
        Ok(Put(Item(prms, "pB"), "Value", 9));
        CallResult dupFail = Method(qh, "Execute", 128);
        Assert.NotNull(dupFail.Failure);
        Assert.Equal(0, Int32Value(Ok(Get(qh, "RecordsAffected"))));

        Ok(Method(db, "Execute", "CREATE UNIQUE INDEX UX_B ON T (B)"));
        Assert.Equal(1, Int32Value(Ok(Get(db, "RecordsAffected"))));

        // Subsequent Database.Execute of a saved DML query updates Database.RecordsAffected (clearing DDL override).
        _ = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "QUpd", "UPDATE T SET B = 6 WHERE ID = 999;")));
        Ok(Method(db, "Execute", "QUpd", 128));
        Assert.Equal(0, Int32Value(Ok(Get(db, "RecordsAffected"))));
    }

    [Fact]
    public void Cross_workspace_rollback_succeeds_beside_rollback_invalidated_peer_recordsets()
    {
        // evidence/r-q-cat-txn-lock/txn-close-recordset-close-variants calls 48-63, 113-129, 160-176:
        // depth-1 ACCDB rollback on peer workspaces w6 (Modify) and w8 (AddNew) succeeds even while w3 leaves an
        // unclosed SELECT dynaset that was already invalidated by w3's own depth-1 rollback.
        string path = CopyFixture(LockAccdb, ".accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);

        DispatchObject w3 = Recover<DispatchObject>(Ok(Method(eng, "CreateWorkspace", "rqc3", "Admin", "")));
        DatabaseObject d3 = Recover<DatabaseObject>(Ok(Method(w3, "OpenDatabase", path, false, false)));
        Ok(Method(w3, "BeginTrans"));
        SelectRecordsetObject rs3 = Recover<SelectRecordsetObject>(Ok(Method(d3, "OpenRecordset", "SELECT * FROM T WHERE ID = 13", DbOpenDynaset)));
        Ok(Method(rs3, "Edit"));
        Ok(Put(Item(Recover<DispatchObject>(Ok(Get(rs3, "Fields"))), "V"), "Value", 7777));
        Ok(Method(rs3, "Update"));
        Ok(Method(w3, "Rollback"));
        // Leave rs3 open (invalidated by w3.Rollback).

        DispatchObject w6 = Recover<DispatchObject>(Ok(Method(eng, "CreateWorkspace", "rqc6", "Admin", "")));
        DatabaseObject d6 = Recover<DatabaseObject>(Ok(Method(w6, "OpenDatabase", path, false, false)));
        Ok(Method(w6, "BeginTrans"));
        DispatchObject rs6 = Recover<DispatchObject>(Ok(Method(d6, "OpenRecordset", "T", DbOpenTable)));
        Ok(Put(rs6, "Index", "PK_T"));
        Ok(Method(rs6, "Seek", "=", 16));
        Ok(Method(rs6, "Edit"));
        Ok(Put(Item(Recover<DispatchObject>(Ok(Get(rs6, "Fields"))), "V"), "Value", 7777));
        Ok(Method(rs6, "Update"));
        Ok(Method(rs6, "Close"));
        Ok(Method(w6, "Rollback"));

        DispatchObject w8 = Recover<DispatchObject>(Ok(Method(eng, "CreateWorkspace", "rqc8", "Admin", "")));
        DatabaseObject d8 = Recover<DatabaseObject>(Ok(Method(w8, "OpenDatabase", path, false, false)));
        Ok(Method(w8, "BeginTrans"));
        SelectRecordsetObject rs8 = Recover<SelectRecordsetObject>(Ok(Method(d8, "OpenRecordset", "SELECT * FROM T WHERE ID = 18", DbOpenDynaset)));
        Ok(Method(rs8, "AddNew"));
        DispatchObject f8 = Recover<DispatchObject>(Ok(Get(rs8, "Fields")));
        Ok(Put(Item(f8, "ID"), "Value", 908));
        Ok(Put(Item(f8, "V"), "Value", 8888));
        Ok(Method(rs8, "Update"));
        Ok(Method(rs8, "Close"));
        Ok(Method(w8, "Rollback"));

        Ok(Method(rs3, "Close"));
        Ok(Method(d8, "Close"));
        Ok(Method(d6, "Close"));
        Ok(Method(d3, "Close"));
    }

    private static byte ByteValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.UI1, (VarType)v.Vt);
        return (byte)v.Int64;
    }
}
