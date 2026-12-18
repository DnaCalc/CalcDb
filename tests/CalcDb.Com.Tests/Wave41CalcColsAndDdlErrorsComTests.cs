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
    private const string LinkedAccdb = "71871f1208eafe91bc87a34e249585fe670567ff3718d44f829471df00e2e70e"; // r-enc-link-linked.accdb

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

        // r-q59 call 117: SELECT projecting dropped column A on broken calculated table raises 3799 ("Could not find field 'A'.").
        CallResult selMissing = Method(dbr, "OpenRecordset", "SELECT ID, A, B, C, D, E FROM CD ORDER BY ID", 4);
        AssertDaoError(selMissing, 3799, "DAO.Database", expectedIErrorInfo: false);
        Assert.Equal("Could not find field 'A'.", selMissing.Failure!.Description);
        Assert.Equal("jeterr40.chm", selMissing.Failure.HelpFile);
        Assert.Equal(5003799, selMissing.Failure.HelpContext);

        Ok(Method(dbr, "Close"));
    }

    [Fact]
    public void R_q61_broken_calculated_column_select_3799_vs_3883_precedence()
    {
        // evidence/r-q61-ready-gate/calc-excl-and-eval-errors-accdb (2cc45b2b5b.a1 calls 118-180).
        string path = CopyFixture(Cat1EmptyAccdb, ".accdb");
        DatabaseObject db = OpenDaoPath(path, readOnly: false);
        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        DispatchObject td = Recover<DispatchObject>(Ok(Method(db, "CreateTableDef", "CD")));
        DispatchObject fields = Recover<DispatchObject>(Ok(Get(td, "Fields")));
        DispatchObject fId = Recover<DispatchObject>(Ok(Method(td, "CreateField", "ID", 4)));
        DispatchObject fA = Recover<DispatchObject>(Ok(Method(td, "CreateField", "A", 4)));
        DispatchObject fB = Recover<DispatchObject>(Ok(Method(td, "CreateField", "B", 10, 20)));
        DispatchObject fC = Recover<DispatchObject>(Ok(Method(td, "CreateField", "C", 10, 255)));
        Ok(Put(fC, "Expression", "[B] & ':' & [A]"));
        Ok(Method(fields, "Append", fId));
        Ok(Method(fields, "Append", fA));
        Ok(Method(fields, "Append", fB));
        Ok(Method(fields, "Append", fC));
        Ok(Method(tds, "Append", td));

        Ok(Method(db, "Execute", "INSERT INTO CD (ID, A, B) VALUES (1, 5, 'x')", 128));
        Ok(Put(fA, "Name", "A2"));
        Ok(Method(db, "Close"));

        DatabaseObject dbr = OpenDaoPath(path, readOnly: true);

        // Call 147 & 152: SELECT * and SELECT naming broken C raise 3883 (HelpFile=null, HelpContext=-1).
        CallResult rsStar = Method(dbr, "OpenRecordset", "SELECT * FROM CD ORDER BY ID", 4);
        AssertDaoError(rsStar, 3883, "DAO.Database", expectedIErrorInfo: false);
        Assert.Equal("This calculated column contains an invalid expression.", rsStar.Failure!.Description);
        Assert.Null(rsStar.Failure.HelpFile);
        Assert.Equal(-1, rsStar.Failure.HelpContext);

        CallResult rsWithC = Method(dbr, "OpenRecordset", "SELECT ID, A2, B, C FROM CD ORDER BY ID", 4);
        AssertDaoError(rsWithC, 3883, "DAO.Database", expectedIErrorInfo: false);
        Assert.Equal("This calculated column contains an invalid expression.", rsWithC.Failure!.Description);
        Assert.Null(rsWithC.Failure.HelpFile);
        Assert.Equal(-1, rsWithC.Failure.HelpContext);

        // Call 157: SELECT omitting C and naming only existing fields succeeds.
        SelectRecordsetObject rsNoC = Recover<SelectRecordsetObject>(Ok(Method(dbr, "OpenRecordset", "SELECT ID, A2, B FROM CD ORDER BY ID", 4)));
        Assert.False(BoolValue(Ok(Get(rsNoC, "EOF"))));
        DispatchObject rsNoCFields = Recover<DispatchObject>(Ok(Get(rsNoC, "Fields")));
        Assert.Equal((short)3, Int16Value(Ok(Get(rsNoCFields, "Count"))));
        Assert.Equal(1, Int32Value(Ok(Get(Item(rsNoCFields, 0), "Value"))));
        Assert.Equal(5, Int32Value(Ok(Get(Item(rsNoCFields, 1), "Value"))));
        Assert.Equal("x", TextValue(Ok(Get(Item(rsNoCFields, 2), "Value"))));
        Ok(Method(rsNoC, "Close"));

        // Calls 161, 166, 171, 176: any unbound field/parameter on table with missing calc dependency raises 3799 ("Could not find field 'A'.").
        foreach (string sql in new[]
        {
            "SELECT ID, A FROM CD ORDER BY ID",
            "SELECT ID, A, C FROM CD ORDER BY ID",
            "SELECT ID, [P_Missing] FROM CD",
            "SELECT ID, [P_Missing], C FROM CD",
        })
        {
            CallResult fail3799 = Method(dbr, "OpenRecordset", sql, 4);
            AssertDaoError(fail3799, 3799, "DAO.Database", expectedIErrorInfo: false);
            Assert.Equal("Could not find field 'A'.", fail3799.Failure!.Description);
            Assert.Equal("jeterr40.chm", fail3799.Failure.HelpFile);
            Assert.Equal(5003799, fail3799.Failure.HelpContext);
        }

        Ok(Method(dbr, "Close"));

        // Bound-parameter query over a broken calculated table is distinct from unbound parameters (not recorded).
        DatabaseObject dbRw = OpenDaoPath(path, readOnly: false);
        DispatchObject qdParam = Recover<DispatchObject>(Ok(Method(dbRw, "CreateQueryDef", "", "PARAMETERS P LONG; SELECT ID, A2, B FROM CD WHERE ID = [P]")));
        DispatchObject qdParams = Recover<DispatchObject>(Ok(Get(qdParam, "Parameters")));
        Ok(Put(Item(qdParams, "P"), "Value", 1));
        Failure boundFail = Fail(Method(qdParam, "OpenRecordset", 4));
        Assert.Equal(FailureKind.NotModelled, boundFail.Kind);
        Assert.Contains("NotModelled.ParameterizedSelectOnBrokenCalculatedTable", boundFail.Description);
        Ok(Method(dbRw, "Close"));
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

        // Acyclic backward-referenced chained calculated columns share the chained expression admission rule recorded on
        // attached TableDef.Fields.Append (evidence/r-q81-ready-gate/chained-calc-column-and-zero-len-ole-accdb
        // 0ed0144840.a1 calls 15, 19), while a 3859 failure with a calculated prefix stays cleanly NotImplemented.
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
        Ok(Method(tdsDep, "Append", tdChain));

        DispatchObject tdPrefixBad = Recover<DispatchObject>(Ok(Method(dbDep, "CreateTableDef", "DepPrefixBad")));
        DispatchObject pbFields = Recover<DispatchObject>(Ok(Get(tdPrefixBad, "Fields")));
        DispatchObject pbA = Recover<DispatchObject>(Ok(Method(tdPrefixBad, "CreateField", "A", 4)));
        DispatchObject pbC1 = Recover<DispatchObject>(Ok(Method(tdPrefixBad, "CreateField", "C1", 4)));
        Ok(Put(pbC1, "Expression", "[A] + 1"));
        DispatchObject pbC2 = Recover<DispatchObject>(Ok(Method(tdPrefixBad, "CreateField", "C2", 10, 50)));
        Ok(Put(pbC2, "Expression", "CStr([A])"));
        Ok(Method(pbFields, "Append", pbA));
        Ok(Method(pbFields, "Append", pbC1));
        Ok(Method(pbFields, "Append", pbC2));
        Assert.Equal(FailureKind.NotImplemented, Fail(Method(tdsDep, "Append", tdPrefixBad)).Kind);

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

    [Fact]
    public void R_q61_dao_draft_setters_after_attach_txn_and_linked_fields_append_3057()
    {
        // evidence/r-q61-ready-gate/dao-draft-setters-after-attach-txn-accdb (0ce50534c5.a1):
        // draft TableDef/Fields/Field objects attached via TableDefs.Append remain live for setters/txn,
        // attached Field.Size put returns 3219, and attached linked TableDef.Fields.Append returns 3057.
        string path = CopyFixture(Cat1EmptyAccdb, ".accdb");
        DBEngineObject eng = OpenEngine();
        DispatchObject wss = Recover<DispatchObject>(Ok(Get(eng, "Workspaces")));
        DispatchObject ws = Item(wss, 0);
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(ws, "OpenDatabase", path, false, false)));
        _databases.Add(db);

        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, N LONG)", 128));
        Ok(Method(db, "Execute", "CREATE TABLE PA (ID LONG CONSTRAINT PK_PA PRIMARY KEY)", 128));
        Ok(Method(db, "Execute", "CREATE TABLE CH (CID LONG CONSTRAINT PK_CH PRIMARY KEY, PID LONG)", 128));

        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        DispatchObject sa = Recover<DispatchObject>(Ok(Method(db, "CreateTableDef", "Sa")));
        DispatchObject saf = Recover<DispatchObject>(Ok(Get(sa, "Fields")));
        DispatchObject fa = Recover<DispatchObject>(Ok(Method(sa, "CreateField", "A", 4)));
        Ok(Method(saf, "Append", fa));
        DispatchObject fb = Recover<DispatchObject>(Ok(Method(sa, "CreateField", "B", 10, 10)));
        Ok(Method(saf, "Append", fb));
        Ok(Method(tds, "Append", sa));

        // Call 29-30: draft TableDef.Name put after TableDefs.Append renames the persisted table.
        Ok(Put(sa, "Name", "Sa2"));
        Assert.Equal("Sa2", TextValue(Ok(Get(sa, "Name"))));

        // Call 35: attached draft Field.Size/Type/Attributes puts return 3219 (DAO.Field, no IErrorInfo) live
        // and 3420 after Database.Close() when forwarded to DefinitionFieldObject.
        CallResult sizeFail = Put(fb, "Size", 20);
        AssertDaoError(sizeFail, 3219, "DAO.Field", expectedIErrorInfo: false);
        Assert.Equal(DaoErrors.InvalidOperation, sizeFail.Failure!.Description);
        AssertDaoError(Put(fb, "Type", 4), 3219, "DAO.Field", expectedIErrorInfo: false);
        AssertDaoError(Put(fb, "Attributes", 16), 3219, "DAO.Field", expectedIErrorInfo: false);

        // Call 39-40: attached draft Field.Required & Field.Name puts persist on the attached table.
        Ok(Put(fb, "Required", true));
        Ok(Put(fb, "Name", "B2"));

        // Call 45-87: BeginTrans -> draft TableDefs.Append(Sb) -> Rollback (0 extra bytes) and TableDefs.Append(Sc) -> CommitTrans
        // (evidence/r-q61-ready-gate/dao-draft-setters-after-attach-txn-accdb 0ce50534c5.a1).
        Ok(Method(ws, "BeginTrans"));
        DispatchObject sb = Recover<DispatchObject>(Ok(Method(db, "CreateTableDef", "Sb")));
        DispatchObject sbf = Recover<DispatchObject>(Ok(Get(sb, "Fields")));
        Ok(Method(sbf, "Append", Recover<DispatchObject>(Ok(Method(sb, "CreateField", "F1", 4)))));
        Ok(Method(tds, "Append", sb));
        Ok(Method(ws, "Rollback"));
        Ok(Method(tds, "Refresh"));
        AssertDaoError(Get(tds, "Item", "Sb"), 3265, "DAO.TableDefs", expectedIErrorInfo: false);

        Ok(Method(ws, "BeginTrans"));
        DispatchObject sc = Recover<DispatchObject>(Ok(Method(db, "CreateTableDef", "Sc")));
        DispatchObject scf = Recover<DispatchObject>(Ok(Get(sc, "Fields")));
        Ok(Method(scf, "Append", Recover<DispatchObject>(Ok(Method(sc, "CreateField", "F1", 4)))));
        Ok(Method(tds, "Append", sc));
        Ok(Method(ws, "CommitTrans"));
        Ok(Method(tds, "Refresh"));
        _ = Item(tds, "Sc");

        // Call 66-76: BeginTrans -> sa.CreateField("Cx", 4) -> saf.Append(cx) -> Rollback -> saf.Refresh.
        Ok(Method(ws, "BeginTrans"));
        DispatchObject cx = Recover<DispatchObject>(Ok(Method(sa, "CreateField", "Cx", 4)));
        Ok(Method(saf, "Append", cx));
        Assert.Equal((short)3, Int16Value(Ok(Get(saf, "Count"))));
        Ok(Method(ws, "Rollback"));
        Ok(Method(saf, "Refresh"));
        Assert.Equal((short)2, Int16Value(Ok(Get(saf, "Count"))));

        // Call 96-137: empty TableDef (3264), invalid TableDef name (3125), empty Index (3264), empty Relation (3366).
        DispatchObject dr1 = Recover<DispatchObject>(Ok(Method(db, "CreateTableDef", "Dr1")));
        AssertDaoError(Method(tds, "Append", dr1), 3264, "DAO.TableDefs", expectedIErrorInfo: false);
        DispatchObject dr2 = Recover<DispatchObject>(Ok(Method(db, "CreateTableDef", "Dr2")));
        DispatchObject d2f = Recover<DispatchObject>(Ok(Get(dr2, "Fields")));
        Ok(Method(d2f, "Append", Recover<DispatchObject>(Ok(Method(dr2, "CreateField", "F1", 4)))));
        Ok(Put(dr2, "Name", "bad!name"));
        AssertDaoError(Method(tds, "Append", dr2), 3125, "DAO.TableDefs", expectedIErrorInfo: false);
        Ok(Put(dr2, "Name", "Dr2"));
        Ok(Method(tds, "Append", dr2));

        DispatchObject tt = Item(tds, "T");
        DispatchObject tix = Recover<DispatchObject>(Ok(Get(tt, "Indexes")));
        DispatchObject ix = Recover<DispatchObject>(Ok(Method(tt, "CreateIndex", "IxDraft")));
        AssertDaoError(Method(tix, "Append", ix), 3264, "DAO.Indexes", expectedIErrorInfo: false);

        DispatchObject rels = Recover<DispatchObject>(Ok(Get(db, "Relations")));
        DispatchObject rl = Recover<DispatchObject>(Ok(Method(db, "CreateRelation", "RelDraft", "PA", "CH", 0)));
        AssertDaoError(Method(rels, "Append", rl), 3366, "DAO.Relations", expectedIErrorInfo: false);

        // Missing target file in linked TableDefs.Append returns DAO 3024 from DAO.TableDef (f814d88706.a1 call 47).
        DispatchObject lnkDraft = Recover<DispatchObject>(Ok(Method(db, "CreateTableDef", "Lnk1")));
        Ok(Put(lnkDraft, "Connect", ";DATABASE=inputs\\r-enc-link-src.accdb"));
        Ok(Put(lnkDraft, "SourceTableName", "SRC"));
        Failure lnkFail = Fail(Method(tds, "Append", lnkDraft));
        Assert.Equal(3024, lnkFail.Number);
        Assert.Equal("DAO.TableDef", lnkFail.Source);

        Ok(Method(db, "Close"));
        AssertDaoError(Put(fb, "Type", 4), 3420, "DAO.Field", expectedIErrorInfo: false);
        AssertDaoError(Put(fb, "Attributes", 16), 3420, "DAO.Field", expectedIErrorInfo: false);

        // Reopen read-only: verify persisted Sa2/B2 (Size=10, Required=True), committed Sc, and rolled-back Sb/Cx.
        DatabaseObject dbr = OpenDaoPath(path, readOnly: true);
        DispatchObject tdsr = Recover<DispatchObject>(Ok(Get(dbr, "TableDefs")));
        DispatchObject sar = Item(tdsr, "Sa2");
        DispatchObject fbr = FieldObj(sar, "B2");
        Assert.Equal("B2", TextValue(Ok(Get(fbr, "Name"))));
        Assert.Equal(10, Int32Value(Ok(Get(fbr, "Size"))));
        Assert.True(BoolValue(Ok(Get(fbr, "Required"))));
        _ = Item(tdsr, "Sc");
        AssertDaoError(Get(tdsr, "Item", "Sb"), 3265, "DAO.TableDefs", expectedIErrorInfo: false);
        Ok(Method(dbr, "Close"));

        // Call 174 + 178: attached linked TableDef.Fields.Append fails 3057; attached linked TableDef.Name put renames cleanly (0ce50534c5.a1).
        string linkedPath = CopyFixture(LinkedAccdb, ".accdb");
        DatabaseObject dbLnk = OpenDaoPath(linkedPath, readOnly: false);
        string linkedTableName = dbLnk.Catalog.Entries.First(e => e.Type == 6).Name;
        DispatchObject tdsLnk = Recover<DispatchObject>(Ok(Get(dbLnk, "TableDefs")));
        DispatchObject tdLinked = Item(tdsLnk, linkedTableName);
        DispatchObject linkedFields = Recover<DispatchObject>(Ok(Get(tdLinked, "Fields")));
        DispatchObject extraField = Recover<DispatchObject>(Ok(Method(tdLinked, "CreateField", "Extra", 4)));
        CallResult linkedAppendFail = Method(linkedFields, "Append", extraField);
        AssertDaoError(linkedAppendFail, 3057, "DAO.Fields", expectedIErrorInfo: false);
        Assert.Equal(DaoErrors.NotSupportedOnLinkedTables, linkedAppendFail.Failure!.Description);
        // f814d88706.a1: Connect/Attributes/Name on linked TableDef match ACE parity; Fields/Indexes stay
        // unavailable (DefinitionFailure) only when the external fixture target file is absent from disk;
        // r-enc-link-linked.accdb stores a chained Long Binary Lv on its MSysObjects row, so Delete stays
        // honestly refused as NotModelled.Edit.Publication (clean linked TableDefs delete succeeds in Wave45TrackBComTests).
        Assert.Equal(";DATABASE=" + dbLnk.Catalog.Entries.First(e => e.Type == 6).Database, TextValue(Ok(Get(tdLinked, "Connect"))));
        Assert.Equal(0x40000000L, Int32Value(Ok(Get(tdLinked, "Attributes"))));
        Ok(Put(tdLinked, "Name", "LnkRenamed"));
        Assert.Equal("LnkRenamed", TextValue(Ok(Get(tdLinked, "Name"))));
        Failure chainedLvDelete = Fail(Method(tdsLnk, "Delete", "LnkRenamed"));
        Assert.Equal(FailureKind.NotModelled, chainedLvDelete.Kind);
        Assert.StartsWith("NotModelled.Edit.Publication:", chainedLvDelete.Description);
        Ok(Method(dbLnk, "Close"));

        DatabaseObject dbLnkRo = OpenDaoPath(linkedPath, readOnly: true);
        DispatchObject tdsLnkRo = Recover<DispatchObject>(Ok(Get(dbLnkRo, "TableDefs")));
        _ = Item(tdsLnkRo, "LnkRenamed");
        Ok(Method(dbLnkRo, "Close"));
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

    [Fact]
    public void R_q61_exclusive_calculated_3859_and_runtime_eval_errors_match_2cc45b2b5b()
    {
        // evidence/r-q61-ready-gate/calc-excl-and-eval-errors-accdb (2cc45b2b5b.a1 calls 19, 93, 183..297):
        DBEngineObject eng = OpenEngine();

        // 1. Exclusive CreateDatabase(..., 128) calculated badIdx == 0 -> 3859 rollback (42p -> 44p = 180224B).
        string bad0Path = Path.Combine(Path.GetTempPath(), $"calcdb-q61-bad0-{Guid.NewGuid():N}.accdb");
        _files.Add(bad0Path);
        DatabaseObject dbBad0 = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", bad0Path, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128)));
        _databases.Add(dbBad0);
        DispatchObject td0 = Recover<DispatchObject>(Ok(Method(dbBad0, "CreateTableDef", "CDbad0")));
        DispatchObject flds0 = Recover<DispatchObject>(Ok(Get(td0, "Fields")));
        DispatchObject fc0 = Recover<DispatchObject>(Ok(Method(td0, "CreateField", "C", 10, 255)));
        Ok(Put(fc0, "Expression", "CStr(1)"));
        Ok(Method(flds0, "Append", fc0));
        Ok(Method(flds0, "Append", Recover<DispatchObject>(Ok(Method(td0, "CreateField", "A", 4)))));
        CallResult bad0Fail = Method(Recover<DispatchObject>(Ok(Get(dbBad0, "TableDefs"))), "Append", td0);
        AssertDaoError(bad0Fail, 3859, "DAO.TableDef", expectedIErrorInfo: false);
        Assert.Null(bad0Fail.Failure!.HelpFile);
        Assert.Equal(-1, bad0Fail.Failure.HelpContext);
        Ok(Method(dbBad0, "Close"));
        Assert.Equal(180224L, new FileInfo(bad0Path).Length);

        // 2. Exclusive OpenDatabase(..., true, false) calculated badIdx == 1 -> 3859 rollback.
        string bad1Path = Path.Combine(Path.GetTempPath(), $"calcdb-q61-bad1-{Guid.NewGuid():N}.accdb");
        _files.Add(bad1Path);
        DatabaseObject dbBad1Setup = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", bad1Path, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128)));
        Ok(Method(dbBad1Setup, "Close"));
        DatabaseObject dbBad1 = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", bad1Path, true, false)));
        _databases.Add(dbBad1);
        DispatchObject td1 = Recover<DispatchObject>(Ok(Method(dbBad1, "CreateTableDef", "CDbad1")));
        DispatchObject flds1 = Recover<DispatchObject>(Ok(Get(td1, "Fields")));
        Ok(Method(flds1, "Append", Recover<DispatchObject>(Ok(Method(td1, "CreateField", "A", 4)))));
        DispatchObject fc1 = Recover<DispatchObject>(Ok(Method(td1, "CreateField", "C", 10, 255)));
        Ok(Put(fc1, "Expression", "CStr(1)"));
        Ok(Method(flds1, "Append", fc1));
        CallResult bad1Fail = Method(Recover<DispatchObject>(Ok(Get(dbBad1, "TableDefs"))), "Append", td1);
        AssertDaoError(bad1Fail, 3859, "DAO.TableDef", expectedIErrorInfo: false);
        Ok(Method(dbBad1, "Close"));

        // 3. calc-eval: INSERT overflow (6), type mismatch (13), div0 (11) with 128 & 0, and SELECT/table Field.Value readback.
        string evalPath = Path.Combine(Path.GetTempPath(), $"calcdb-q61-eval-{Guid.NewGuid():N}.accdb");
        _files.Add(evalPath);
        DatabaseObject dbEvSetup = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", evalPath, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128)));
        DispatchObject evTds = Recover<DispatchObject>(Ok(Get(dbEvSetup, "TableDefs")));
        DispatchObject ctsimp = Recover<DispatchObject>(Ok(Method(dbEvSetup, "CreateTableDef", "CTSimp")));
        DispatchObject tsf = Recover<DispatchObject>(Ok(Get(ctsimp, "Fields")));
        Ok(Method(tsf, "Append", Recover<DispatchObject>(Ok(Method(ctsimp, "CreateField", "ID", 4)))));
        Ok(Method(tsf, "Append", Recover<DispatchObject>(Ok(Method(ctsimp, "CreateField", "A", 4)))));
        DispatchObject fsc = Recover<DispatchObject>(Ok(Method(ctsimp, "CreateField", "COvf", 4)));
        Ok(Put(fsc, "Expression", "[A] * 1000000"));
        Ok(Method(tsf, "Append", fsc));
        Ok(Method(evTds, "Append", ctsimp));

        DispatchObject ctmix = Recover<DispatchObject>(Ok(Method(dbEvSetup, "CreateTableDef", "CTMix")));
        DispatchObject tmf = Recover<DispatchObject>(Ok(Get(ctmix, "Fields")));
        Ok(Method(tmf, "Append", Recover<DispatchObject>(Ok(Method(ctmix, "CreateField", "ID", 4)))));
        Ok(Method(tmf, "Append", Recover<DispatchObject>(Ok(Method(ctmix, "CreateField", "A", 4)))));
        Ok(Method(tmf, "Append", Recover<DispatchObject>(Ok(Method(ctmix, "CreateField", "B", 10, 20)))));
        DispatchObject fmtm = Recover<DispatchObject>(Ok(Method(ctmix, "CreateField", "CTm", 4)));
        Ok(Put(fmtm, "Expression", "[B] * 2"));
        Ok(Method(tmf, "Append", fmtm));
        DispatchObject fmdiv = Recover<DispatchObject>(Ok(Method(ctmix, "CreateField", "CDiv", 7)));
        Ok(Put(fmdiv, "Expression", "[A] / [B]"));
        Ok(Method(tmf, "Append", fmdiv));
        Ok(Method(evTds, "Append", ctmix));
        Ok(Method(dbEvSetup, "Close"));

        DatabaseObject dbEv = OpenDaoPath(evalPath, readOnly: false);
        Ok(Method(dbEv, "Execute", "INSERT INTO CTSimp (ID, A) VALUES (1, 5)", 128));
        Ok(Method(dbEv, "Execute", "INSERT INTO CTSimp (ID, A) VALUES (2, 3000000)", 128));
        Ok(Method(dbEv, "Execute", "INSERT INTO CTSimp (ID, A) VALUES (3, 3000000)", 0));
        Ok(Method(dbEv, "Execute", "INSERT INTO CTMix (ID, A, B) VALUES (1, 6, '3')", 128));
        Ok(Method(dbEv, "Execute", "INSERT INTO CTMix (ID, A, B) VALUES (2, 6, 'abc')", 128));
        Ok(Method(dbEv, "Execute", "INSERT INTO CTMix (ID, A, B) VALUES (3, 6, '0')", 128));
        Ok(Method(dbEv, "Execute", "INSERT INTO CTMix (ID, A, B) VALUES (4, 6, 'abc')", 0));
        Ok(Method(dbEv, "Close"));

        DatabaseObject dbRo = OpenDaoPath(evalPath, readOnly: true);
        DispatchObject rss = Recover<DispatchObject>(Ok(Method(dbRo, "OpenRecordset", "SELECT ID, A, COvf FROM CTSimp ORDER BY ID", 4)));
        Assert.Equal(5000000, Int32Value(Ok(Get(FieldObj(rss, "COvf"), "Value"))));
        Ok(Method(rss, "MoveNext"));
        CallResult ovfRead = Get(FieldObj(rss, "COvf"), "Value");
        AssertDaoError(ovfRead, 6, "DAO.Field", expectedIErrorInfo: true);
        Assert.Equal("Overflow", ovfRead.Failure!.Description);
        Assert.Null(ovfRead.Failure.HelpFile);
        Assert.Equal(-1, ovfRead.Failure.HelpContext);
        Ok(Method(rss, "Close"));

        DispatchObject rsm = Recover<DispatchObject>(Ok(Method(dbRo, "OpenRecordset", "SELECT ID, A, B, CTm, CDiv FROM CTMix ORDER BY ID", 4)));
        Assert.Equal(6, Int32Value(Ok(Get(FieldObj(rsm, "CTm"), "Value"))));
        Ok(Method(rsm, "MoveNext"));
        CallResult tmRead = Get(FieldObj(rsm, "CTm"), "Value");
        AssertDaoError(tmRead, 13, "DAO.Field", expectedIErrorInfo: true);
        Assert.Equal("Type mismatch", tmRead.Failure!.Description);
        Assert.Null(tmRead.Failure.HelpFile);
        Assert.Equal(-1, tmRead.Failure.HelpContext);
        CallResult tmDivRead = Get(FieldObj(rsm, "CDiv"), "Value");
        AssertDaoError(tmDivRead, 13, "DAO.Field", expectedIErrorInfo: true);
        Ok(Method(rsm, "MoveNext"));
        Assert.Equal(0, Int32Value(Ok(Get(FieldObj(rsm, "CTm"), "Value"))));
        CallResult div0Read = Get(FieldObj(rsm, "CDiv"), "Value");
        AssertDaoError(div0Read, 11, "DAO.Field", expectedIErrorInfo: true);
        Assert.Equal("Division by zero", div0Read.Failure!.Description);
        Assert.Null(div0Read.Failure.HelpFile);
        Assert.Equal(-1, div0Read.Failure.HelpContext);
        Ok(Method(rsm, "Close"));

        // Direct table cursor Field.Value also surfaces stored runtime evaluation errors.
        DispatchObject tblRs = Recover<DispatchObject>(Ok(Method(dbRo, "OpenRecordset", "CTMix")));
        Ok(Method(tblRs, "MoveNext"));
        CallResult tblTm = Get(FieldObj(tblRs, "CTm"), "Value");
        AssertDaoError(tblTm, 13, "DAO.Field", expectedIErrorInfo: true);
        Assert.Equal("Type mismatch", tblTm.Failure!.Description);
        Ok(Method(tblRs, "Close"));
        Ok(Method(dbRo, "Close"));
    }

    [Fact]
    public void R_q61_exclusive_guid_autoincr_3001_and_ddl_null_indexes_match_d4ec3b6579()
    {
        // evidence/r-q61-ready-gate/excl-guid-autoincr-3001-and-ddl-null-indexes-accdb (d4ec3b6579.a1):
        DBEngineObject eng = OpenEngine();
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-q61-excl-{Guid.NewGuid():N}.accdb");
        _files.Add(path);
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128)));
        _databases.Add(db);

        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        DispatchObject td = Recover<DispatchObject>(Ok(Method(db, "CreateTableDef", "GAuto")));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(td, "Fields")));
        Ok(Method(flds, "Append", Recover<DispatchObject>(Ok(Method(td, "CreateField", "ID", 4)))));
        DispatchObject fGuid = Recover<DispatchObject>(Ok(Method(td, "CreateField", "G", 15)));
        Ok(Put(fGuid, "Attributes", 16));
        Ok(Method(flds, "Append", fGuid));
        CallResult guidFail = Method(tds, "Append", td);
        AssertDaoError(guidFail, 3001, "DAO.TableDef", expectedIErrorInfo: false);
        Assert.Equal(DaoErrors.InvalidArgument, guidFail.Failure!.Description);

        // DDL UNIQUE index over multiple NULLs + '' succeeds; second '' fails 3022; DISALLOW NULL over NULL fails 3058.
        Ok(Method(db, "Execute", "CREATE TABLE TU (ID LONG, K TEXT(20))", 128));
        Ok(Method(db, "Execute", "INSERT INTO TU VALUES (1, NULL)", 128));
        Ok(Method(db, "Execute", "INSERT INTO TU VALUES (2, NULL)", 128));
        Ok(Method(db, "Execute", "INSERT INTO TU VALUES (3, '')", 128));
        Ok(Method(db, "Execute", "INSERT INTO TU VALUES (4, 'a')", 128));
        Ok(Method(db, "Execute", "CREATE UNIQUE INDEX UX1 ON TU (K)", 128));

        CallResult dupInsert = Method(db, "Execute", "INSERT INTO TU VALUES (5, '')", 128);
        AssertDaoError(dupInsert, 3022, "DAO.Database", expectedIErrorInfo: false);

        CallResult disFail = Method(db, "Execute", "CREATE INDEX IX_Dis ON TU (K) WITH DISALLOW NULL", 128);
        AssertDaoError(disFail, 3058, "DAO.Database", expectedIErrorInfo: false);

        Ok(Method(db, "Execute", "CREATE TABLE TU2 (ID LONG, K TEXT(20))", 128));
        Ok(Method(db, "Execute", "INSERT INTO TU2 VALUES (1, '')", 128));
        Ok(Method(db, "Execute", "INSERT INTO TU2 VALUES (2, '')", 128));
        CallResult uxDup = Method(db, "Execute", "CREATE UNIQUE INDEX UX_Dup ON TU2 (K)", 128);
        AssertDaoError(uxDup, 3022, "DAO.Database", expectedIErrorInfo: false);

        Ok(Method(db, "Close"));
        Assert.True(new FileInfo(path).Length > 172032L);
    }

    [Fact]
    public void R_q61_properties_append_mixed_ddl_dml_and_ado_schema_sort_order()
    {
        // 1. evidence/r-q61-ready-gate/edit-publication-and-ado-txn-edges-accdb (478e34a475.a1):
        // Database.Properties.Append, TableDef.Properties.Append, and mixed DDL+DML page flushing.
        string path = CopyFixture(Cat1EmptyAccdb, ".accdb");
        DatabaseObject db = OpenDaoPath(path, readOnly: false);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V TEXT(20))", 128));

        DispatchObject dbProps = Recover<DispatchObject>(Ok(Get(db, "Properties")));
        DispatchObject pDb = Recover<DispatchObject>(Ok(Method(db, "CreateProperty", "CalcDbProbe", 10, "value of a user property")));
        Ok(Method(dbProps, "Append", pDb));

        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        DispatchObject tdT = Item(tds, "T");
        DispatchObject tdProps = Recover<DispatchObject>(Ok(Get(tdT, "Properties")));
        DispatchObject pTd = Recover<DispatchObject>(Ok(Method(tdT, "CreateProperty", "Description", 10, "table description")));
        Ok(Method(tdProps, "Append", pTd));

        Ok(Method(db, "Execute", "CREATE TABLE MixedT (ID LONG CONSTRAINT PK_M PRIMARY KEY, S TEXT(20))", 128));
        Ok(Method(db, "Execute", "INSERT INTO MixedT VALUES (1, 'row1')", 128));
        Ok(Method(db, "Close"));

        DatabaseObject dbRo = OpenDaoPath(path, readOnly: true);
        Assert.Equal("value of a user property", TextValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(dbRo, "Properties"))), "CalcDbProbe"), "Value"))));
        DispatchObject tdTRo = Item(Recover<DispatchObject>(Ok(Get(dbRo, "TableDefs"))), "T");
        Assert.Equal("table description", TextValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(tdTRo, "Properties"))), "Description"), "Value"))));
        DispatchObject rsMixed = Recover<DispatchObject>(Ok(Method(dbRo, "OpenRecordset", "SELECT S FROM MixedT WHERE ID = 1", 4)));
        Assert.Equal("row1", TextValue(Ok(Get(FieldObj(rsMixed, "S"), "Value"))));
        Ok(Method(rsMixed, "Close"));
        Ok(Method(dbRo, "Close"));

        // 2. Track A handoff: ComSqlDatabase.SchemaSortOrder exposes Header.SortOrder on ADODB.Connection DDL
        //    (1033/1 General v1 vs 1033/0 General v0 differs on P7V1 ä/á and P9V1 d/đ; 3380 on Fé/Fe\u0301).
        string v1Path = CopyFixture(Cat1EmptyAccdb, ".accdb");
        byte[] v1Bytes = File.ReadAllBytes(v1Path);
        v1Bytes[CalcDb.Format.FormatDescriptor.Jet4Family.Header.SortVersion.Offset] ^= 1;
        File.WriteAllBytes(v1Path, v1Bytes);

        var adoBinding = new HostBinding(unchecked((uint)(0xAD04_1000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
        nint connPtr;
        Assert.Equal(HResults.S_OK, CalcDb.Com.Ado.ConnectionObject.Create(adoBinding, 0, ComIids.IDispatch, &connPtr));
        _held.Add(connPtr);
        var conn = ComObject.Recover<CalcDb.Com.Ado.ConnectionObject>(connPtr);
        Ok(Method(conn, "Open", $"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={v1Path};", "", "", -1));
        Ok(Method(conn, "Execute", "CREATE TABLE P7V1 ([\u00E4] LONG, [\u00E1] TEXT(10))", null, 129));
        Ok(Method(conn, "Execute", "CREATE TABLE P9V1 (d LONG, [\u0111] TEXT(10))", null, 129));
        CallResult v1Dup = Method(conn, "Execute", "CREATE TABLE P6V1 ([F\u00E9] LONG, [Fe\u0301] TEXT(10))", null, 129);
        Assert.NotNull(v1Dup.Failure);
        Assert.Contains("already exists in table 'P6V1'", v1Dup.Failure!.Description);
        Ok(Method(conn, "Close"));
    }
}
