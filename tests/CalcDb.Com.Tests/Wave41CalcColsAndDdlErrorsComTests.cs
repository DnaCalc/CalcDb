using System.Runtime.InteropServices;

using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 41 Track B COM/DAO parity tests covering calculated columns and recorded ISAM/Catalog/DDL errors:
/// <list type="bullet">
/// <item><c>evidence/r-q59-ready-gate/calc-field-expression-accdb</c>: draft <c>Field.Expression</c>, <c>TableDefs.Append</c>,
/// <c>Properties("ResultType")</c>, <c>Size</c>/<c>Attributes</c>/<c>Precision</c>/<c>Scale</c>, <c>INSERT</c>/<c>UPDATE</c> recompute,
/// SQL <c>UPDATE</c> <c>3113</c>, <c>ALTER TABLE DROP COLUMN</c>, attached <c>Expression</c> put <c>3191</c>, and invalid expression <c>3859</c>.</item>
/// <item><c>evidence/r-q-fmt-sort/calc-types-accdb</c> and <c>calc-dependency-accdb</c>: all recorded calculated result types
/// (<c>YesNo</c>, <c>Byte</c>, <c>Short</c>, <c>Long</c>, <c>Currency</c>, <c>Single</c>, <c>Double</c>, <c>DateTime</c>, <c>Text</c>, <c>Memo</c>, <c>Decimal</c>)
/// and circular/dependent/unresolved <c>3859</c> refusals.</item>
/// <item><c>evidence/r-q2-fmt-sort/calc-recompute-accdb</c>: DAO <c>Field.Value</c> put <c>3164</c> (<c>IErrorInfo</c>), base-column rename on a calculated table,
/// and <c>SELECT *</c> <c>3883</c> after dropping or renaming a referenced base column.</item>
/// <item><c>evidence/r-q-fmt-sort/wide-accdb</c> (<c>3047</c>) and <c>evidence/r-def-cursor-dao/prov-inconsistent-referential-integrity</c> call 29 (<c>3058</c>).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave41CalcColsAndDdlErrorsComTests : IDisposable
{
    private const string Cat1EmptyAccdb = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8"; // r-cat-1-accdb-empty.accdb
    private const string DefCursorDaoMainAccdb = "e6c0d23cc00a646991cc7c6cabd74305f2bc15ce8267745527e686ac13dd8dc0"; // r-def-cursor-dao-main.accdb

    private static int s_nextIdentity;
    private readonly HostBinding _daoBinding = new(unchecked((uint)(0xDA04_1000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
    private readonly List<string> _files = [];
    private readonly List<DatabaseObject> _databases = [];
    private readonly List<nint> _cells = [];
    private readonly List<nint> _held = [];
    private DBEngineObject? _eng;

    public void Dispose()
    {
        for (int i = _databases.Count - 1; i >= 0; i--)
        {
            if (!_databases[i].Closed)
            {
                _ = Method(_databases[i], "Close");
            }
        }
        foreach (nint ptr in _held)
        {
            Marshal.Release(ptr);
        }
        foreach (nint cell in _cells)
        {
            var v = (NativeVariant*)cell;
            if (v->Vt == (ushort)VarType.Bstr && v->Pointer != 0)
            {
                Marshal.FreeBSTR(v->Pointer);
            }
            NativeMemory.Free(v);
        }
        foreach (string path in _files)
        {
            try { if (File.Exists(path)) { File.Delete(path); } } catch { }
        }
    }

    [Fact]
    public void R_q59_calculated_columns_create_metadata_insert_recompute_sql_3113_drop_and_3859()
    {
        string path = CopyFixture(Cat1EmptyAccdb, ".accdb");
        DatabaseObject db = OpenDaoPath(path, readOnly: false);

        // 1. Create CD with ID (Long), A (Long), B (Text(20)), C (Text calc), D (Long calc), E (Decimal calc) -> TableDefs.Append.
        DispatchObject td = Recover<DispatchObject>(Ok(Method(db, "CreateTableDef", "CD")));
        DispatchObject fields = Recover<DispatchObject>(Ok(Get(td, "Fields")));
        DispatchObject idField = Recover<DispatchObject>(Ok(Method(td, "CreateField", "ID", 4)));
        DispatchObject aField = Recover<DispatchObject>(Ok(Method(td, "CreateField", "A", 4)));
        DispatchObject bField = Recover<DispatchObject>(Ok(Method(td, "CreateField", "B", 10, 20)));
        DispatchObject cField = Recover<DispatchObject>(Ok(Method(td, "CreateField", "C", 10, 255)));
        Ok(Put(cField, "Expression", "[B] & '-' & [A]"));
        DispatchObject dField = Recover<DispatchObject>(Ok(Method(td, "CreateField", "D", 4)));
        Ok(Put(dField, "Expression", "[A] * 2"));
        DispatchObject eField = Recover<DispatchObject>(Ok(Method(td, "CreateField", "E", 20)));
        Ok(Put(eField, "Expression", "[A] + 0.25"));

        Ok(Method(fields, "Append", idField));
        Ok(Method(fields, "Append", aField));
        Ok(Method(fields, "Append", bField));
        Ok(Method(fields, "Append", cField));
        Ok(Method(fields, "Append", dField));
        Ok(Method(fields, "Append", eField));

        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tds, "Append", td));

        // 2. Insert and UPDATE base column -> calculated columns compute and recompute; SQL UPDATE of C -> 3113.
        Ok(Method(db, "Execute", "INSERT INTO CD (ID, A, B) VALUES (1, 5, 'hi')", 128));
        SelectRecordsetObject rs1 = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM CD ORDER BY ID", 4)));
        DispatchObject f1 = Recover<DispatchObject>(Ok(Get(rs1, "Fields")));
        Assert.Equal("hi-5", TextValue(Ok(Get(Item(f1, "C"), "Value"))));
        Assert.Equal(10, Int32Value(Ok(Get(Item(f1, "D"), "Value"))));
        Assert.Equal(5.25m, DecimalValue(Ok(Get(Item(f1, "E"), "Value"))));
        Ok(Method(rs1, "Close"));

        Ok(Method(db, "Execute", "UPDATE CD SET A = 6 WHERE ID = 1", 128));
        SelectRecordsetObject rs2 = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM CD ORDER BY ID", 4)));
        DispatchObject f2 = Recover<DispatchObject>(Ok(Get(rs2, "Fields")));
        Assert.Equal("hi-6", TextValue(Ok(Get(Item(f2, "C"), "Value"))));
        Assert.Equal(12, Int32Value(Ok(Get(Item(f2, "D"), "Value"))));
        Assert.Equal(6.25m, DecimalValue(Ok(Get(Item(f2, "E"), "Value"))));
        Ok(Method(rs2, "Close"));

        CallResult sqlUpdCalc = Method(db, "Execute", "UPDATE CD SET C = 'direct' WHERE ID = 1", 128);
        AssertDaoError(sqlUpdCalc, 3113, "DAO.Database", expectedIErrorInfo: false);
        Assert.Equal("Cannot update 'C'; field not updateable.", sqlUpdCalc.Failure!.Description);

        // Unprobed SQL INSERT targeting calculated columns and CREATE INDEX on calculated columns stay explicitly refused.
        CallResult insNoList = Method(db, "Execute", "INSERT INTO CD VALUES (2, 1, 'a', 'x', 2, 1.25)", 128);
        Assert.Equal(FailureKind.NotModelled, Fail(insNoList).Kind);
        CallResult insExplicit = Method(db, "Execute", "INSERT INTO CD (ID, A, B, C) VALUES (2, 1, 'a', 'x')", 128);
        Assert.Equal(FailureKind.NotModelled, Fail(insExplicit).Kind);
        CallResult idxCalc = Method(db, "Execute", "CREATE INDEX IX_CD_D ON CD (D)", 128);
        Assert.Equal(FailureKind.NotModelled, Fail(idxCalc).Kind);

        // 3. ALTER TABLE DROP COLUMN A succeeds; attached Field.Expression put fails 3191.
        Ok(Method(db, "Execute", "ALTER TABLE CD DROP COLUMN A", 128));
        Ok(Method(tds, "Refresh"));
        DispatchObject attachedC = FieldObj(Item(tds, "CD"), "C");
        CallResult attachedPut = Put(attachedC, "Expression", "[B] & ':' & [A]");
        AssertDaoError(attachedPut, 3191, "DAO.Field", expectedIErrorInfo: false);
        Assert.Equal("Cannot define field more than once.", attachedPut.Failure!.Description);

        // 4. Invalid / unrecorded calculated expression on draft TableDefs.Append -> 3859 (DAO.TableDef, HelpFile=null, HelpContext=-1).
        DispatchObject badTd = Recover<DispatchObject>(Ok(Method(db, "CreateTableDef", "CDbad")));
        DispatchObject badFields = Recover<DispatchObject>(Ok(Get(badTd, "Fields")));
        DispatchObject badA = Recover<DispatchObject>(Ok(Method(badTd, "CreateField", "A", 4)));
        DispatchObject badC = Recover<DispatchObject>(Ok(Method(badTd, "CreateField", "C", 10, 255)));
        Assert.Equal(FailureKind.NotModelled, Fail(Put(badC, "Expression", "")).Kind);
        Ok(Put(badC, "Expression", "[Missing] & '!'"));
        Ok(Method(badFields, "Append", badA));
        Ok(Method(badFields, "Append", badC));
        CallResult badAppend = Method(tds, "Append", badTd);
        AssertDaoError(badAppend, 3859, "DAO.TableDef", expectedIErrorInfo: false);
        Assert.Equal("The expression [Missing] & '!' cannot be used in a calculated column.", badAppend.Failure!.Description);
        Assert.Null(badAppend.Failure.HelpFile);
        Assert.Equal(-1, badAppend.Failure.HelpContext);

        Ok(Method(db, "Close"));

        // 5. Reopen read-only and verify TableDef.Fields metadata matches r-q59 call 113.
        DatabaseObject dbr = OpenDaoPath(path, readOnly: true);
        DispatchObject tdsr = Recover<DispatchObject>(Ok(Get(dbr, "TableDefs")));
        DispatchObject flr = Recover<DispatchObject>(Ok(Get(Item(tdsr, "CD"), "Fields")));
        Assert.Equal((short)5, Int16Value(Ok(Get(flr, "Count"))));

        DispatchObject fc = Item(flr, "C");
        Assert.Equal((short)10, Int16Value(Ok(Get(fc, "Type"))));
        Assert.Equal(243, Int32Value(Ok(Get(fc, "Size"))));
        Assert.Equal(2, Int32Value(Ok(Get(fc, "Attributes"))));
        Assert.Equal("[B] & '-' & [A]", TextValue(Ok(Get(fc, "Expression"))));
        DispatchObject fcProps = Recover<DispatchObject>(Ok(Get(fc, "Properties")));
        Assert.Equal((short)25, Int16Value(Ok(Get(fcProps, "Count"))));
        Assert.Equal((byte)10, ByteValue(Ok(Get(Item(fcProps, "ResultType"), "Value"))));

        DispatchObject fd = Item(flr, "D");
        Assert.Equal((short)4, Int16Value(Ok(Get(fd, "Type"))));
        Assert.Equal(4, Int32Value(Ok(Get(fd, "Size"))));
        Assert.Equal(2, Int32Value(Ok(Get(fd, "Attributes"))));
        Assert.Equal("[A] * 2", TextValue(Ok(Get(fd, "Expression"))));
        Assert.Equal((byte)4, ByteValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(fd, "Properties"))), "ResultType"), "Value"))));

        DispatchObject fe = Item(flr, "E");
        Assert.Equal((short)20, Int16Value(Ok(Get(fe, "Type"))));
        Assert.Equal(16, Int32Value(Ok(Get(fe, "Size"))));
        Assert.Equal(2, Int32Value(Ok(Get(fe, "Attributes"))));
        Assert.Equal(1024, Int32Value(Ok(Get(fe, "CollatingOrder"))));
        Assert.Equal((short)0, Int16Value(Ok(Get(fe, "Precision"))));
        Assert.Equal((short)0, Int16Value(Ok(Get(fe, "Scale"))));
        Assert.Equal("[A] + 0.25", TextValue(Ok(Get(fe, "Expression"))));
        Assert.Equal((byte)16, ByteValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(fe, "Properties"))), "ResultType"), "Value"))));

        // SELECT projecting missing column A on broken calculated table stays explicitly refused (3799 vs 3883 boundary).
        CallResult selMissing = Method(dbr, "OpenRecordset", "SELECT ID, A, B, C, D, E FROM CD ORDER BY ID", 4);
        Assert.Equal(FailureKind.NotModelled, Fail(selMissing).Kind);

        Ok(Method(dbr, "Close"));
    }

    [Fact]
    public void Calc_types_and_dependencies_match_recorded_result_types_and_3859()
    {
        string path = CopyFixture(Cat1EmptyAccdb, ".accdb");
        DatabaseObject db = OpenDaoPath(path, readOnly: false);
        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));

        // 1. All 11 recorded result types (evidence/r-q-fmt-sort/calc-types-accdb).
        DispatchObject td = Recover<DispatchObject>(Ok(Method(db, "CreateTableDef", "CT")));
        DispatchObject fields = Recover<DispatchObject>(Ok(Get(td, "Fields")));
        void Add(string name, int type, int? size = null, string? expr = null)
        {
            DispatchObject f = size is int s
                ? Recover<DispatchObject>(Ok(Method(td, "CreateField", name, type, s)))
                : Recover<DispatchObject>(Ok(Method(td, "CreateField", name, type)));
            if (expr is not null)
            {
                Ok(Put(f, "Expression", expr));
            }
            Ok(Method(fields, "Append", f));
        }

        Add("ID", 4);
        Add("A", 4);
        Add("B", 10, 20);
        Add("CTBool", 1, expr: "[A] > 0");
        Add("CTByte", 2, expr: "[A] + 1");
        Add("CTInt", 3, expr: "[A] * 2");
        Add("CTLong", 4, expr: "[A] * 10");
        Add("CTCurr", 5, expr: "[A] * 1.5");
        Add("CTSingle", 6, expr: "[A] / 2");
        Add("CTDouble", 7, expr: "[A] * 0.5");
        Add("CTDate", 8, expr: "#2020-01-01# + [A]");
        Add("CTText", 10, 255, expr: "[B] & '!'");
        Add("CTMemo", 12, expr: "[B] & ' memo'");
        Add("CTDec", 20, expr: "[A] + 0.125");
        Ok(Method(tds, "Append", td));
        Ok(Method(db, "Execute", "INSERT INTO CT (ID, A, B) VALUES (1, 4, 'ok')", 128));

        DispatchObject ctFields = Recover<DispatchObject>(Ok(Get(Item(tds, "CT"), "Fields")));
        (string Name, short DaoType, int Size, byte ResultType)[] expectedMeta =
        [
            ("CTBool", 1, 1, 1),
            ("CTByte", 2, 1, 2),
            ("CTInt", 3, 2, 3),
            ("CTLong", 4, 4, 4),
            ("CTCurr", 5, 8, 5),
            ("CTSingle", 6, 4, 6),
            ("CTDouble", 7, 8, 7),
            ("CTDate", 8, 8, 8),
            ("CTText", 10, 243, 10),
            ("CTMemo", 12, 0, 12),
            ("CTDec", 20, 16, 16),
        ];
        foreach ((string name, short daoType, int size, byte rt) in expectedMeta)
        {
            DispatchObject f = Item(ctFields, name);
            Assert.Equal(daoType, Int16Value(Ok(Get(f, "Type"))));
            Assert.Equal(size, Int32Value(Ok(Get(f, "Size"))));
            Assert.Equal(2, Int32Value(Ok(Get(f, "Attributes"))));
            Assert.Equal(rt, ByteValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(f, "Properties"))), "ResultType"), "Value"))));
        }

        SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM CT ORDER BY ID", 4)));
        DispatchObject row = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        Assert.True(BoolValue(Ok(Get(Item(row, "CTBool"), "Value"))));
        Assert.Equal((byte)5, ByteValue(Ok(Get(Item(row, "CTByte"), "Value"))));
        Assert.Equal((short)8, Int16Value(Ok(Get(Item(row, "CTInt"), "Value"))));
        Assert.Equal(40, Int32Value(Ok(Get(Item(row, "CTLong"), "Value"))));
        Assert.Equal("ok!", TextValue(Ok(Get(Item(row, "CTText"), "Value"))));
        Assert.Equal("ok memo", TextValue(Ok(Get(Item(row, "CTMemo"), "Value"))));
        Assert.Equal(4.125m, DecimalValue(Ok(Get(Item(row, "CTDec"), "Value"))));
        Ok(Method(rs, "Close"));

        Ok(Method(db, "Close"));

        // 2. Disallowed CStr() and self-reference at field 1 fail 3859 (evidence/r-q59-ready-gate/calc-field-expression-accdb call 93,
        // r-q-fmt-sort/calc-dependency-accdb), while a multi-field or calculated-prefix rollback stays cleanly NotImplemented.
        string pathDep = CopyFixture(Cat1EmptyAccdb, ".accdb");
        DatabaseObject dbDep = OpenDaoPath(pathDep, readOnly: false);
        DispatchObject tdsDep = Recover<DispatchObject>(Ok(Get(dbDep, "TableDefs")));
        DispatchObject tdDep = Recover<DispatchObject>(Ok(Method(dbDep, "CreateTableDef", "DepBad")));
        DispatchObject depFields = Recover<DispatchObject>(Ok(Get(tdDep, "Fields")));
        DispatchObject depA = Recover<DispatchObject>(Ok(Method(tdDep, "CreateField", "A", 4)));
        DispatchObject depC = Recover<DispatchObject>(Ok(Method(tdDep, "CreateField", "C", 10, 255)));
        Ok(Put(depC, "Expression", "CStr([A])"));
        Ok(Method(depFields, "Append", depA));
        Ok(Method(depFields, "Append", depC));
        CallResult depFail = Method(tdsDep, "Append", tdDep);
        AssertDaoError(depFail, 3859, "DAO.TableDef", expectedIErrorInfo: false);
        Assert.Equal("The expression CStr([A]) cannot be used in a calculated column.", depFail.Failure!.Description);
        Assert.Null(depFail.Failure.HelpFile);
        Assert.Equal(-1, depFail.Failure.HelpContext);

        DispatchObject tdSelf = Recover<DispatchObject>(Ok(Method(dbDep, "CreateTableDef", "DepSelf")));
        DispatchObject selfFields = Recover<DispatchObject>(Ok(Get(tdSelf, "Fields")));
        DispatchObject selfA = Recover<DispatchObject>(Ok(Method(tdSelf, "CreateField", "A", 4)));
        DispatchObject selfC = Recover<DispatchObject>(Ok(Method(tdSelf, "CreateField", "C", 4)));
        Ok(Put(selfC, "Expression", "[C] + 1"));
        Ok(Method(selfFields, "Append", selfA));
        Ok(Method(selfFields, "Append", selfC));
        CallResult selfFail = Method(tdsDep, "Append", tdSelf);
        AssertDaoError(selfFail, 3859, "DAO.TableDef", expectedIErrorInfo: false);
        Assert.Equal("The expression [C] + 1 cannot be used in a calculated column.", selfFail.Failure!.Description);
        Assert.Null(selfFail.Failure.HelpFile);
        Assert.Equal(-1, selfFail.Failure.HelpContext);

        DispatchObject tdChain = Recover<DispatchObject>(Ok(Method(dbDep, "CreateTableDef", "DepChain")));
        DispatchObject chFields = Recover<DispatchObject>(Ok(Get(tdChain, "Fields")));
        DispatchObject chA = Recover<DispatchObject>(Ok(Method(tdChain, "CreateField", "A", 4)));
        DispatchObject chC1 = Recover<DispatchObject>(Ok(Method(tdChain, "CreateField", "C1", 4)));
        Ok(Put(chC1, "Expression", "[A] + 1"));
        DispatchObject chC2 = Recover<DispatchObject>(Ok(Method(tdChain, "CreateField", "C2", 4)));
        Ok(Put(chC2, "Expression", "[C1] + 1"));
        Ok(Method(chFields, "Append", chA));
        Ok(Method(chFields, "Append", chC1));
        Ok(Method(chFields, "Append", chC2));
        Assert.Equal(FailureKind.NotImplemented, Fail(Method(tdsDep, "Append", tdChain)).Kind);

        Ok(Method(dbDep, "Close"));
    }

    [Fact]
    public void Calc_recompute_3164_rename_base_column_and_3883_select()
    {
        void CreateCd(DatabaseObject targetDb, DispatchObject targetTds, string name)
        {
            DispatchObject td = Recover<DispatchObject>(Ok(Method(targetDb, "CreateTableDef", name)));
            DispatchObject fields = Recover<DispatchObject>(Ok(Get(td, "Fields")));
            DispatchObject fId = Recover<DispatchObject>(Ok(Method(td, "CreateField", "ID", 4)));
            DispatchObject fA = Recover<DispatchObject>(Ok(Method(td, "CreateField", "A", 4)));
            DispatchObject fB = Recover<DispatchObject>(Ok(Method(td, "CreateField", "B", 10, 20)));
            DispatchObject fC = Recover<DispatchObject>(Ok(Method(td, "CreateField", "C", 10, 255)));
            Ok(Put(fC, "Expression", "[B] & '-' & [A]"));
            DispatchObject fN = Recover<DispatchObject>(Ok(Method(td, "CreateField", "N", 4)));
            Ok(Put(fN, "Expression", "[A] * 2"));
            Ok(Method(fields, "Append", fId));
            Ok(Method(fields, "Append", fA));
            Ok(Method(fields, "Append", fB));
            Ok(Method(fields, "Append", fC));
            Ok(Method(fields, "Append", fN));
            Ok(Method(targetTds, "Append", td));
        }

        string path1 = CopyFixture(Cat1EmptyAccdb, ".accdb");
        DatabaseObject db1 = OpenDaoPath(path1, readOnly: false);
        DispatchObject tds1 = Recover<DispatchObject>(Ok(Get(db1, "TableDefs")));
        CreateCd(db1, tds1, "CD");
        Ok(Method(db1, "Execute", "INSERT INTO CD (ID, A, B) VALUES (1, 7, 'v')", 128));

        // 1. DAO Field.Value assignment on calculated field during Edit -> 3164 ("Field cannot be updated.", DAO.Field, IErrorInfo=true).
        DispatchObject rsEdit = Recover<DispatchObject>(Ok(Method(db1, "OpenRecordset", "CD", 2)));
        Ok(Method(rsEdit, "MoveFirst"));
        Ok(Method(rsEdit, "Edit"));
        CallResult putCalc = Put(FieldObj(rsEdit, "N"), "Value", 99);
        AssertDaoError(putCalc, 3164, "DAO.Field", expectedIErrorInfo: true);
        Assert.Equal("Field cannot be updated.", putCalc.Failure!.Description);
        Ok(Method(rsEdit, "CancelUpdate"));
        Ok(Method(rsEdit, "Close"));

        // 2. Drop referenced column A -> SELECT * FROM CD fails 3883 (DAO.Database, HelpFile=null, HelpContext=-1).
        Ok(Method(db1, "Execute", "ALTER TABLE CD DROP COLUMN A", 128));
        CallResult selAfterDrop = Method(db1, "OpenRecordset", "SELECT * FROM CD ORDER BY ID", 4);
        AssertDaoError(selAfterDrop, 3883, "DAO.Database", expectedIErrorInfo: false);
        Assert.Equal("This calculated column contains an invalid expression.", selAfterDrop.Failure!.Description);
        Assert.Null(selAfterDrop.Failure.HelpFile);
        Assert.Equal(-1, selAfterDrop.Failure.HelpContext);
        Ok(Method(db1, "Close"));

        // 3. Rename base column A -> A2 on CD2 succeeds, and subsequent SELECT * FROM CD2 fails 3883.
        string path2 = CopyFixture(Cat1EmptyAccdb, ".accdb");
        DatabaseObject db2 = OpenDaoPath(path2, readOnly: false);
        DispatchObject tds2 = Recover<DispatchObject>(Ok(Get(db2, "TableDefs")));
        CreateCd(db2, tds2, "CD2");
        Ok(Method(db2, "Execute", "INSERT INTO CD2 (ID, A, B) VALUES (1, 7, 'v')", 128));
        DispatchObject cd2A = FieldObj(Item(tds2, "CD2"), "A");
        Ok(Put(cd2A, "Name", "A2"));
        CallResult selAfterRename = Method(db2, "OpenRecordset", "SELECT * FROM CD2 ORDER BY ID", 4);
        AssertDaoError(selAfterRename, 3883, "DAO.Database", expectedIErrorInfo: false);
        Assert.Equal("This calculated column contains an invalid expression.", selAfterRename.Failure!.Description);
        Assert.Null(selAfterRename.Failure.HelpFile);
        Assert.Equal(-1, selAfterRename.Failure.HelpContext);

        Ok(Method(db2, "Close"));
    }

    [Fact]
    public void Wide_table_3047_and_null_pk_3058_surface_recorded_dao_errors()
    {
        // 1. evidence/r-q-fmt-sort/wide-accdb: row exceeding 4000-byte record payload -> 3047 ("Record is too large.", DAO.Database).
        string widePath = CopyFixture(Cat1EmptyAccdb, ".accdb");
        DatabaseObject dbWide = OpenDaoPath(widePath, readOnly: false);
        Ok(Method(dbWide, "Execute",
            "CREATE TABLE WideT (ID LONG CONSTRAINT PK_WideT PRIMARY KEY, C1 TEXT(255), C2 TEXT(255), C3 TEXT(255), C4 TEXT(255), C5 TEXT(255), C6 TEXT(255), C7 TEXT(255), C8 TEXT(255), C9 TEXT(255))",
            128));
        string s250 = new('x', 250);
        CallResult wideFail = Method(dbWide, "Execute",
            $"INSERT INTO WideT (ID, C1, C2, C3, C4, C5, C6, C7, C8, C9) VALUES (1, '{s250}', '{s250}', '{s250}', '{s250}', '{s250}', '{s250}', '{s250}', '{s250}', '{s250}')",
            128);
        AssertDaoError(wideFail, 3047, "DAO.Database", expectedIErrorInfo: false);
        Assert.Equal("Record is too large.", wideFail.Failure!.Description);

        // Unrecorded AutoNumber wide row stays refused cleanly rather than emitting 3047 without a counter rollback record.
        Ok(Method(dbWide, "Execute",
            "CREATE TABLE WideAuto (ID COUNTER CONSTRAINT PK_WideAuto PRIMARY KEY, C1 TEXT(255), C2 TEXT(255), C3 TEXT(255), C4 TEXT(255), C5 TEXT(255), C6 TEXT(255), C7 TEXT(255), C8 TEXT(255), C9 TEXT(255))",
            128));
        CallResult wideAutoFail = Method(dbWide, "Execute",
            $"INSERT INTO WideAuto (C1, C2, C3, C4, C5, C6, C7, C8, C9) VALUES ('{s250}', '{s250}', '{s250}', '{s250}', '{s250}', '{s250}', '{s250}', '{s250}', '{s250}')",
            128);
        Assert.Equal(FailureKind.NotModelled, Fail(wideAutoFail).Kind);
        Ok(Method(dbWide, "Close"));

        // 2. evidence/r-def-cursor-dao/prov-inconsistent-referential-integrity call 29:
        // AddNew on joined dynaset omitting CH.ID (leaving Null in PK) -> Update fails 3058 (DAO.Recordset).
        string relPath = CopyFixture(DefCursorDaoMainAccdb, ".accdb");
        DatabaseObject dbRel = OpenDaoPath(relPath, readOnly: false);
        const string sql = "SELECT PA.ID AS PAID, PA.V, CH.ID AS CHID, CH.PID, CH.W FROM PA INNER JOIN CH ON PA.ID = CH.PID ORDER BY CH.ID";
        SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(dbRel, "OpenRecordset", sql, 2)));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        Ok(Method(rs, "AddNew"));
        Ok(Put(Item(flds, "PID"), "Value", 1));
        Ok(Put(Item(flds, "W"), "Value", "missing-pk"));
        CallResult nullPkFail = Method(rs, "Update");
        AssertDaoError(nullPkFail, 3058, "DAO.Recordset", expectedIErrorInfo: false);
        Assert.Equal("Index or primary key cannot contain a Null value.", nullPkFail.Failure!.Description);
        Ok(Method(rs, "CancelUpdate"));
        Ok(Method(rs, "Close"));
        Ok(Method(dbRel, "Close"));
    }

    private DBEngineObject OpenEngine()
    {
        if (_eng is not null)
        {
            return _eng;
        }
        nint ptr;
        Assert.Equal(HResults.S_OK, DBEngineObject.Create(_daoBinding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        _eng = ComObject.Recover<DBEngineObject>(ptr);
        return _eng;
    }

    private DatabaseObject OpenDaoPath(string path, bool readOnly)
    {
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(OpenEngine(), "OpenDatabase", path, false, readOnly)));
        _databases.Add(db);
        return db;
    }

    private string CopyFixture(string sha256, string extension)
    {
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-w41-{Guid.NewGuid():N}{extension}");
        _files.Add(path);
        File.WriteAllBytes(path, ArtifactStore.ForRepository(RepoRoot()).ReadAll(sha256));
        return path;
    }

    private static string RepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CalcDb.slnx")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new DirectoryNotFoundException("CalcDb.slnx not found");
    }

    private DispatchObject Item(DispatchObject coll, object key) =>
        Recover<DispatchObject>(Ok(Get(coll, "Item", key)));

    private DispatchObject FieldObj(DispatchObject owner, object key) =>
        Item(Recover<DispatchObject>(Ok(Get(owner, "Fields"))), key);

    private CallResult Method(DispatchObject target, string member, params object?[] args) =>
        Call(target, member, InvokeKind.Method, args);

    private CallResult Get(DispatchObject target, string member, params object?[] args) =>
        Call(target, member, InvokeKind.PropertyGet, args);

    private CallResult Put(DispatchObject target, string member, object? value) =>
        Call(target, member, InvokeKind.PropertyPut, value);

    private CallResult Call(DispatchObject target, string member, InvokeKind kind, params object?[] args)
    {
        MemberDecl decl = target.Declaration.Member(member, kind);
        nint[] cells = new nint[decl.Parameters.Count];
        for (int i = 0; i < args.Length; i++)
        {
            cells[i] = AllocArg(args[i]);
        }
        return target.Run(decl, cells);
    }

    private nint AllocArg(object? value)
    {
        var cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        _cells.Add((nint)cell);
        switch (value)
        {
            case null:
                cell->Vt = (ushort)VarType.Empty;
                break;
            case DBNull:
                cell->Vt = (ushort)VarType.Null;
                break;
            case bool b:
                cell->Vt = (ushort)VarType.Bool;
                cell->Int64 = b ? -1 : 0;
                break;
            case int i:
                cell->Vt = (ushort)VarType.I4;
                cell->Int64 = i;
                break;
            case string str:
                cell->Vt = (ushort)VarType.Bstr;
                cell->Pointer = Marshal.StringToBSTR(str);
                break;
            case ComObject obj:
                nint disp;
                Assert.Equal(HResults.S_OK, obj.QueryInterface(ComIids.IDispatch, &disp));
                _held.Add(disp);
                cell->Vt = (ushort)VarType.Dispatch;
                cell->Pointer = disp;
                break;
            default:
                throw new NotSupportedException(value.GetType().FullName);
        }
        return (nint)cell;
    }

    private static CallResult Ok(CallResult result)
    {
        Assert.True(result.Failure is null, result.Failure?.Description);
        return result;
    }

    private static Failure Fail(CallResult result)
    {
        Assert.NotNull(result.Failure);
        return result.Failure!;
    }

    private T Recover<T>(CallResult result) where T : ComObject
    {
        Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.Dispatch, result.Failure?.Description);
        T obj = ComObject.Recover<T>(result.Scalar.Pointer);
        _held.Add(result.Scalar.Pointer);
        return obj;
    }

    private static string TextValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bstr, (VarType)v.Vt);
        string text = Marshal.PtrToStringBSTR(v.Pointer);
        result.ReleaseUntaken();
        return text;
    }

    private static short Int16Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I2, (VarType)v.Vt);
        short val = unchecked((short)v.Int64);
        result.ReleaseUntaken();
        return val;
    }

    private static int Int32Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I4, (VarType)v.Vt);
        int val = unchecked((int)v.Int64);
        result.ReleaseUntaken();
        return val;
    }

    private static byte ByteValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.UI1, (VarType)v.Vt);
        byte val = unchecked((byte)v.Int64);
        result.ReleaseUntaken();
        return val;
    }

    private static bool BoolValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bool, (VarType)v.Vt);
        bool val = unchecked((short)v.Int64) != 0;
        result.ReleaseUntaken();
        return val;
    }

    private static decimal DecimalValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Decimal, (VarType)v.Vt);
        VariantDecimal raw = *(VariantDecimal*)&v;
        decimal val = raw.ToDecimal();
        result.ReleaseUntaken();
        return val;
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private readonly struct VariantDecimal
    {
        [FieldOffset(2)] public readonly byte Scale;
        [FieldOffset(3)] public readonly byte Sign;
        [FieldOffset(4)] public readonly uint Hi32;
        [FieldOffset(8)] public readonly uint Lo32;
        [FieldOffset(12)] public readonly uint Mid32;

        public decimal ToDecimal() =>
            new(unchecked((int)Lo32), unchecked((int)Mid32), unchecked((int)Hi32), (Sign & 0x80) != 0, Scale);
    }

    private static void AssertDaoError(CallResult result, int number, string expectedSource, bool expectedIErrorInfo)
    {
        Assert.NotNull(result.Failure);
        Assert.True(result.Failure!.Kind == FailureKind.Dao, $"Expected Dao {number}, got {result.Failure.Kind}: {result.Failure.Description}");
        Assert.Equal(number, result.Failure.Number);
        Assert.Equal(expectedSource, result.Failure.Source);
        Assert.Equal(expectedIErrorInfo, result.Failure.PublishesErrorInfo);
    }
}
