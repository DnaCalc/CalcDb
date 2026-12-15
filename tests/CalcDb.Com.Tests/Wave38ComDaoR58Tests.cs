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
/// Wave 38 COM DAO parity tests wiring Wave 37 (<c>r-q58</c>) <c>SchemaWriter</c> APIs and pure-COM stops:
/// <list type="bullet">
/// <item><c>TableDef.ValidationRule</c> / <c>ValidationText</c> &amp; populated ACCDB <c>Field.ValidationRule</c> (<c>evidence/r-q58-ready-gate/field-rules-and-tdef-valrule-accdb</c>, <c>evidence/r-cat-1/field-rules</c>, <c>evidence/r-cat-1b/tabledef-validation-text-in-error</c>).</item>
/// <item><c>Field.OrdinalPosition</c> get/put, same-session <c>TableDef.Fields</c> order preservation across <c>Fields.Refresh()</c>, same-session <c>OpenRecordset</c> reordering, <c>-1</c> DAO 3219 refusal, and reopen persistence (<c>evidence/r-q58-ready-gate/coll-fields-ordinalposition-accdb</c>, <c>evidence/r-dao-1b/coll-fields-ordinalposition</c>).</item>
/// <item>Populated <c>Relations.Delete</c> unblocking <c>Indexes.Delete</c> (3281 -> OK) and depth-1 <c>BeginTrans</c> <c>TableDefs.Delete</c> rollback/refresh/commit (<c>evidence/r-q58-ready-gate/dao-delete-rel-and-tdef-in-txn-accdb</c>).</item>
/// <item><c>OpenDatabase</c> DAO 3343 for short/non-Access files (<c>evidence/r-q-ado-misc/rebuild-repair-variants</c> #21, <c>evidence/r-cplx-rebuild/negative-open-and-compact</c> #27, #36).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave38ComDaoR58Tests : IDisposable
{
    private const string Cat1EmptyAccdb = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8"; // r-cat-1-accdb-empty.accdb
    private const string Dao1bRichAccdb = "3b512c8f10e3ab22e434d9d6e69435bf231a310044b20cdb1c03069c1be34e95"; // r-dao-1b-rich.accdb

    private static int s_nextIdentity;
    private readonly HostBinding _daoBinding = new(unchecked((uint)(0xDA03_8000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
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
    public void Field_and_tabledef_validation_rules_and_texts_replay_r_q58_empty_and_populated_tables()
    {
        // Replays evidence/r-q58-ready-gate/field-rules-and-tdef-valrule-accdb (#6-#146)
        // plus r-cat-1b/tabledef-validation-text-in-error and r-cat-1/field-rules.
        string path = CopyFixture(Cat1EmptyAccdb, ".accdb");
        DatabaseObject db0 = OpenDaoPath(path, readOnly: false);
        Ok(Method(db0, "Execute", "CREATE TABLE TE (ID LONG CONSTRAINT PK_TE PRIMARY KEY, B LONG, S TEXT(20))", 128));
        Ok(Method(db0, "Execute", "CREATE TABLE TP (ID LONG CONSTRAINT PK_TP PRIMARY KEY, B LONG, S TEXT(20))", 128));
        Ok(Method(db0, "Execute", "INSERT INTO TP VALUES (1, Null, 'one')", 128));
        Ok(Method(db0, "Execute", "INSERT INTO TP VALUES (2, 5, 'two')", 128));
        Ok(Method(db0, "Close"));

        DatabaseObject db = OpenDaoPath(path, readOnly: false);
        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        DispatchObject te = Item(tds, "TE");
        DispatchObject teb = FieldObj(te, "B");

        Ok(Put(teb, "ValidationRule", "> 0"));
        Assert.Equal("> 0\0", TextValue(Ok(Get(teb, "ValidationRule"))));
        Ok(Put(teb, "ValidationText", "B must be > 0"));
        Assert.Equal("B must be > 0", TextValue(Ok(Get(teb, "ValidationText"))));

        // Syntax error on Field.ValidationRule -> 3320 (DAO.Field, no IErrorInfo), previous rule preserved.
        CallResult badFieldRule = Put(teb, "ValidationRule", "[B] >");
        AssertDaoError(badFieldRule, 3320, "DAO.Field", expectedIErrorInfo: false);
        Assert.Equal(FieldValidationRuleValidator.SyntaxErrorDescription, badFieldRule.Failure!.Description);
        Assert.Equal("> 0\0", TextValue(Ok(Get(teb, "ValidationRule"))));

        // TableDef.ValidationRule & ValidationText on empty TE (no trailing NUL).
        Ok(Put(te, "ValidationRule", "[B] <> [ID]"));
        Assert.Equal("[B] <> [ID]", TextValue(Ok(Get(te, "ValidationRule"))));
        Ok(Put(te, "ValidationText", "B must differ from ID"));
        Assert.Equal("B must differ from ID", TextValue(Ok(Get(te, "ValidationText"))));

        // Populated TP: Field.ValidationRule & TableDef.ValidationRule/ValidationText.
        DispatchObject tp = Item(tds, "TP");
        DispatchObject tpb = FieldObj(tp, "B");
        Ok(Put(tpb, "ValidationRule", "[B] > 100"));
        Assert.Equal("[B] > 100\0", TextValue(Ok(Get(tpb, "ValidationRule"))));
        Ok(Put(tpb, "ValidationText", "B too small"));
        Assert.Equal("B too small", TextValue(Ok(Get(tpb, "ValidationText"))));

        Ok(Put(tp, "ValidationRule", "[ID] < 100"));
        Assert.Equal("[ID] < 100", TextValue(Ok(Get(tp, "ValidationRule"))));
        Ok(Put(tp, "ValidationText", "ID must be below 100"));
        Assert.Equal("ID must be below 100", TextValue(Ok(Get(tp, "ValidationText"))));

        // Populated TP ValidationRule clear succeeds per r-q59-ready-gate/valrule-clear-and-field-edges-accdb
        // (tested after immediate 3316 enforcement below); clearing TableDef.ValidationText, constant rules without
        // column refs, and BeginTrans stay NotImplemented.
        Assert.Equal(FailureKind.NotImplemented, Fail(Put(tp, "ValidationText", "")).Kind);
        Assert.Equal(FailureKind.NotImplemented, Fail(Put(tp, "ValidationRule", "True")).Kind);
        Ok(Method(OpenEngine(), "BeginTrans"));
        Assert.Equal(FailureKind.NotImplemented, Fail(Put(tp, "ValidationRule", "[ID] < 200")).Kind);
        Ok(Method(OpenEngine(), "Rollback"));

        // Immediate enforcement in the same session.
        CallResult teViol = Method(db, "Execute", "INSERT INTO TE VALUES (5, 5, 'bad')", 128);
        AssertDaoError(teViol, 3316, "DAO.Database", expectedIErrorInfo: false);
        Assert.Equal("B must differ from ID", teViol.Failure!.Description);

        CallResult tpTblViol = Method(db, "Execute", "INSERT INTO TP VALUES (200, 200, 'x')", 128);
        AssertDaoError(tpTblViol, 3316, "DAO.Database", expectedIErrorInfo: false);
        Assert.Equal("ID must be below 100", tpTblViol.Failure!.Description);

        CallResult tpFieldViol = Method(db, "Execute", "INSERT INTO TP VALUES (11, 50, 'x')", 128);
        AssertDaoError(tpFieldViol, 3316, "DAO.Database", expectedIErrorInfo: false);
        Assert.Equal("B too small", tpFieldViol.Failure!.Description);

        Ok(Method(db, "Execute", "INSERT INTO TP VALUES (11, 500, 'ok')", 128));
        Ok(Put(tp, "ValidationRule", ""));
        Assert.Equal("", TextValue(Ok(Get(tp, "ValidationRule"))));
        Ok(Put(tp, "ValidationRule", "[ID] < 100"));
        // Pending deferred OrdinalPosition close edit blocks immediate LvProp commit cleanly (Finding #3).
        DispatchObject fS = FieldObj(te, "S");
        Ok(Put(fS, "OrdinalPosition", 0));
        Assert.Equal(FailureKind.NotModelled, Fail(Put(te, "ValidationText", "would-be-clobbered")).Kind);

        Ok(Method(db, "Close"));

        // Reopen read-only and verify persistence on both tables.
        DatabaseObject db2 = OpenDaoPath(path, readOnly: true);
        DispatchObject tds2 = Recover<DispatchObject>(Ok(Get(db2, "TableDefs")));
        DispatchObject te2 = Item(tds2, "TE");
        Assert.Equal("[B] <> [ID]", TextValue(Ok(Get(te2, "ValidationRule"))));
        Assert.Equal("B must differ from ID", TextValue(Ok(Get(te2, "ValidationText"))));
        Assert.Equal("> 0\0", TextValue(Ok(Get(FieldObj(te2, "B"), "ValidationRule"))));
        Assert.Equal("B must be > 0", TextValue(Ok(Get(FieldObj(te2, "B"), "ValidationText"))));

        DispatchObject tp2 = Item(tds2, "TP");
        Assert.Equal("[ID] < 100", TextValue(Ok(Get(tp2, "ValidationRule"))));
        Assert.Equal("ID must be below 100", TextValue(Ok(Get(tp2, "ValidationText"))));
        Assert.Equal("[B] > 100\0", TextValue(Ok(Get(FieldObj(tp2, "B"), "ValidationRule"))));
        Assert.Equal("B too small", TextValue(Ok(Get(FieldObj(tp2, "B"), "ValidationText"))));
        Ok(Method(db2, "Close"));
    }

    [Fact]
    public void Field_ordinal_position_replays_r_q58_and_r_dao_1b_same_session_and_reopen()
    {
        // Replays evidence/r-q58-ready-gate/coll-fields-ordinalposition-accdb and r-dao-1b/coll-fields-ordinalposition.
        string path = CopyFixture(Dao1bRichAccdb, ".accdb");
        DatabaseObject db = OpenDaoPath(path, readOnly: false);
        DispatchObject t = Item(Recover<DispatchObject>(Ok(Get(db, "TableDefs"))), "Typed");
        DispatchObject tf = Recover<DispatchObject>(Ok(Get(t, "Fields")));

        string[] initialNames = ["K", "TText", "TMemo", "TByte", "TInt", "TLong", "TSingle", "TDouble", "TCur", "TDate", "TBool", "TOle", "TGuid", "TDec"];
        Assert.Equal((short)14, Int16Value(Ok(Get(tf, "Count"))));
        for (int i = 0; i < initialNames.Length; i++)
        {
            DispatchObject f = Item(tf, i);
            Assert.Equal(initialNames[i], TextValue(Ok(Get(f, "Name"))));
            Assert.Equal((short)i, Int16Value(Ok(Get(f, "OrdinalPosition"))));
        }

        DispatchObject oTLong = Item(tf, "TLong");
        Ok(Put(oTLong, "OrdinalPosition", 0));
        DispatchObject oTText = Item(tf, "TText");
        Ok(Put(oTText, "OrdinalPosition", 99));

        // Negative OrdinalPosition fails DAO 3219 from DAO.Field without an IErrorInfo.
        DispatchObject oK = Item(tf, "K");
        CallResult negFail = Put(oK, "OrdinalPosition", -1);
        AssertDaoError(negFail, 3219, "DAO.Field", expectedIErrorInfo: false);
        Assert.Equal(DaoErrors.InvalidOperation, negFail.Failure!.Description);
        Assert.Equal("jeterr40.chm", negFail.Failure.HelpFile);
        Assert.Equal(5003219, negFail.Failure.HelpContext);

        DispatchObject oTInt = Item(tf, "TInt");
        Ok(Put(oTInt, "OrdinalPosition", 2));

        // Same-session TableDef.Fields keeps its initial order both before and after Fields.Refresh(),
        // while reading the updated OrdinalPosition values.
        short[] updatedOrdinals = [0, 99, 2, 3, 2, 0, 6, 7, 8, 9, 10, 11, 12, 13];
        Ok(Method(tf, "Refresh"));
        for (int i = 0; i < initialNames.Length; i++)
        {
            DispatchObject f = Item(tf, i);
            Assert.Equal(initialNames[i], TextValue(Ok(Get(f, "Name"))));
            Assert.Equal(updatedOrdinals[i], Int16Value(Ok(Get(f, "OrdinalPosition"))));
        }

        // Same-session OpenRecordset("Typed", 4) reads columns in the new OrdinalPosition-sorted order.
        string[] reorderedNames = ["K", "TLong", "TInt", "TMemo", "TByte", "TSingle", "TDouble", "TCur", "TDate", "TBool", "TOle", "TGuid", "TDec", "TText"];
        short[] persistedOrdinals = [0, 0, 2, 2, 3, 6, 7, 8, 9, 10, 11, 12, 13, 99];
        DispatchObject rsSame = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "Typed", 4)));
        DispatchObject rflSame = Recover<DispatchObject>(Ok(Get(rsSame, "Fields")));
        Assert.Equal((short)14, Int16Value(Ok(Get(rflSame, "Count"))));
        for (int i = 0; i < reorderedNames.Length; i++)
        {
            Assert.Equal(reorderedNames[i], TextValue(Ok(Get(Item(rflSame, i), "Name"))));
        }
        Ok(Method(rsSame, "Close"));

        // Draft CreateField OrdinalPosition put/get now matches r-q49-dt2-draftprops/draft-field-attrs-ordpos-accdb
        // and r-q49-dt2-draftprops/draft-props-errors-accdb (0..32767 accepted on draft; Append with explicit
        // OrdinalPosition stays refused as NotModelled.DraftFieldOrdinalPositionAppend pending Catalog support);
        // attached NewFieldObject rejects non-integer OrdinalPosition put (NotImplemented) and receives updated
        // ColumnId when Fields.Refresh() runs.
        DispatchObject draftCol = Recover<DispatchObject>(Ok(Method(t, "CreateField", "ExtraCol", 4)));
        Ok(Put(draftCol, "OrdinalPosition", 0));
        Assert.Equal((short)0, Int16Value(Ok(Get(draftCol, "OrdinalPosition"))));
        Assert.Equal(FailureKind.NotModelled, Fail(Method(tf, "Append", draftCol)).Kind);
        string path2 = CopyFixture(Dao1bRichAccdb, ".accdb");
        DatabaseObject dbAttach = OpenDaoPath(path2, readOnly: false);
        DispatchObject tAttach = Item(Recover<DispatchObject>(Ok(Get(dbAttach, "TableDefs"))), "Typed");
        DispatchObject tfAttach = Recover<DispatchObject>(Ok(Get(tAttach, "Fields")));
        DispatchObject attachedCol = Recover<DispatchObject>(Ok(Method(tAttach, "CreateField", "ExtraCol", 4)));
        Ok(Method(tfAttach, "Append", attachedCol));
        Assert.Equal(FailureKind.NotImplemented, Fail(Put(attachedCol, "OrdinalPosition", "bad")).Kind);
        Ok(Method(tfAttach, "Refresh"));
        Assert.Equal((short)14, Int16Value(Ok(Get(attachedCol, "OrdinalPosition"))));
        Ok(Method(dbAttach, "Close"));

        Ok(Method(db, "Close"));

        // Reopen read-only: TableDef.Fields and OpenRecordset both expose persisted reordered columns & ColumnIds.
        DatabaseObject db2 = OpenDaoPath(path, readOnly: true);
        DispatchObject tf2 = Recover<DispatchObject>(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(db2, "TableDefs"))), "Typed"), "Fields")));
        for (int i = 0; i < reorderedNames.Length; i++)
        {
            DispatchObject g = Item(tf2, i);
            Assert.Equal(reorderedNames[i], TextValue(Ok(Get(g, "Name"))));
            Assert.Equal(persistedOrdinals[i], Int16Value(Ok(Get(g, "OrdinalPosition"))));
        }

        DispatchObject rs2 = Recover<DispatchObject>(Ok(Method(db2, "OpenRecordset", "Typed", 4)));
        DispatchObject rfl2 = Recover<DispatchObject>(Ok(Get(rs2, "Fields")));
        for (int i = 0; i < reorderedNames.Length; i++)
        {
            Assert.Equal(reorderedNames[i], TextValue(Ok(Get(Item(rfl2, i), "Name"))));
        }
        Ok(Method(rs2, "Close"));
        Ok(Method(db2, "Close"));
    }

    [Fact]
    public void Dao_delete_relation_and_depth1_tabledef_delete_rollback_and_commit_replay_r_q58()
    {
        // Replays evidence/r-q58-ready-gate/dao-delete-rel-and-tdef-in-txn-accdb (#6-#75).
        string path = CopyFixture(Dao1bRichAccdb, ".accdb");
        DBEngineObject eng = OpenEngine();
        DispatchObject ws = Item(Recover<DispatchObject>(Ok(Get(eng, "Workspaces"))), 0);
        DatabaseObject db = OpenDaoPath(path, readOnly: false);
        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        DispatchObject tp = Item(tds, "Parent");
        DispatchObject tpi = Recover<DispatchObject>(Ok(Get(tp, "Indexes")));
        DispatchObject rels = Recover<DispatchObject>(Ok(Get(db, "Relations")));

        // Deleting PK_Parent while RelMain references it fails DAO 3281; deleting RelMain unblocks it.
        AssertDaoError(Method(tpi, "Delete", "PK_Parent"), 3281, "DAO.Indexes", expectedIErrorInfo: false);
        Ok(Method(rels, "Delete", "RelMain"));
        Ok(Method(tpi, "Delete", "PK_Parent"));

        Ok(Method(db, "Execute", "CREATE TABLE TDel (ID LONG CONSTRAINT PK_TDel PRIMARY KEY)", 128));
        Ok(Method(tds, "Refresh"));
        short countBefore = Int16Value(Ok(Get(tds, "Count")));
        DispatchObject tdel = Item(tds, "TDel");

        // Depth-1 BeginTrans: TableDefs.Delete invalidates held tdel (3420) and reduces Count;
        // Rollback keeps held tdel invalid (3420) and Count stale until TableDefs.Refresh() restores it.
        Ok(Method(ws, "BeginTrans"));
        Ok(Method(tds, "Delete", "TDel"));
        AssertDaoError(Get(tdel, "Name"), 3420, "DAO.TableDef", expectedIErrorInfo: false);
        Assert.Equal((short)(countBefore - 1), Int16Value(Ok(Get(tds, "Count"))));

        Ok(Method(ws, "Rollback"));
        AssertDaoError(Get(tdel, "Name"), 3420, "DAO.TableDef", expectedIErrorInfo: false);
        Assert.Equal((short)(countBefore - 1), Int16Value(Ok(Get(tds, "Count"))));
        Ok(Method(tds, "Refresh"));
        Assert.Equal(countBefore, Int16Value(Ok(Get(tds, "Count"))));

        // Second depth-1 BeginTrans -> TableDefs.Delete -> CommitTrans drops TDel durably.
        Ok(Method(ws, "BeginTrans"));
        Ok(Method(tds, "Delete", "TDel"));
        Ok(Method(ws, "CommitTrans"));
        Assert.Equal((short)(countBefore - 1), Int16Value(Ok(Get(tds, "Count"))));
        AssertDaoError(Get(tds, "Item", "TDel"), 3265, "DAO.TableDefs", expectedIErrorInfo: false);
        Ok(Method(db, "Close"));
    }

    [Fact]
    public void OpenDatabase_unrecognized_format_returns_3343_matching_rebuild_repair_variants()
    {
        // Replays evidence/r-q-ado-misc/rebuild-repair-variants call 21 and
        // evidence/r-cplx-rebuild/negative-open-and-compact calls 27, 36.
        DBEngineObject eng = OpenEngine();

        string empty = TempPath(".accdb");
        File.WriteAllBytes(empty, []);
        CallResult rEmpty = Method(eng, "OpenDatabase", empty, false, true);
        AssertDaoError(rEmpty, 3343, "DAO.Workspace", expectedIErrorInfo: false);
        Assert.Equal($"Unrecognized database format '{empty}'.", rEmpty.Failure!.Description);
        Assert.Equal("jeterr40.chm", rEmpty.Failure.HelpFile);
        Assert.Equal(5003343, rEmpty.Failure.HelpContext);

        string garbage22 = TempPath(".accdb");
        File.WriteAllBytes(garbage22, "not an access database"u8.ToArray());
        CallResult rGarbage = Method(eng, "OpenDatabase", garbage22, false, true);
        AssertDaoError(rGarbage, 3343, "DAO.Workspace", expectedIErrorInfo: false);
        Assert.Equal($"Unrecognized database format '{garbage22}'.", rGarbage.Failure!.Description);

        string badMagicPage = TempPath(".accdb");
        File.WriteAllBytes(badMagicPage, new byte[4096]);
        Assert.Equal(FailureKind.NotImplemented, Fail(Method(eng, "OpenDatabase", badMagicPage, false, true)).Kind);

        // Jet 3 header stays excluded (NotImplemented), never misclassified as 3343.
        string jet3 = TempPath(".mdb");
        byte[] jet3Header = new byte[4096];
        jet3Header[0] = 0x00;
        jet3Header[1] = 0x01;
        jet3Header[2] = 0x00;
        jet3Header[3] = 0x00;
        "Standard Jet DB\0"u8.CopyTo(jet3Header.AsSpan(4));
        File.WriteAllBytes(jet3, jet3Header);
        Assert.Equal(FailureKind.NotImplemented, Fail(Method(eng, "OpenDatabase", jet3, false, true)).Kind);
    }

    [Fact]
    public void R_q59_ready_gate_com_table_rule_3320_draft_expression_3270_and_attached_expression_3191()
    {
        DBEngineObject eng = OpenEngine();

        // 1. TableDef.ValidationRule = "[B] >" fails DAO 3320 from DAO.TableDef without IErrorInfo and writes 0 bytes
        // on both ACCDB (128) and Jet 4 MDB (64) (evidence/r-q59-ready-gate/valrule-clear-and-field-edges-accdb #20,
        // valrule-mdb-table-and-field #20).
        foreach ((string ext, int version) in new[] { (".accdb", 128), (".mdb", 64) })
        {
            string path = TempPath(ext);
            DatabaseObject dbFmt = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, ";LANGID=0x0409;CP=1252;COUNTRY=0", version)));
            Ok(Method(dbFmt, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, B LONG)", 128));
            Ok(Method(dbFmt, "Close"));

            byte[] beforeBytes = File.ReadAllBytes(path);
            DatabaseObject dbReopen = OpenDaoPath(path, readOnly: false);
            TableDefObject td = Item(Recover<DispatchObject>(Ok(Get(dbReopen, "TableDefs"))), "T") as TableDefObject
                ?? throw new InvalidOperationException("Expected TableDefObject");
            CallResult fail3320 = Put(td, "ValidationRule", "[B] >");
            AssertDaoError(fail3320, 3320, "DAO.TableDef", expectedIErrorInfo: false);
            Assert.Equal("Syntax error (missing operator) in table-level validation expression.", fail3320.Failure!.Description);
            Assert.Equal("jeterr40.chm", fail3320.Failure.HelpFile);
            Assert.Equal(5003320, fail3320.Failure.HelpContext);

            // Empty string clear delegates past FieldValidationRuleValidator (refused by SchemaWriter when T has no
            // MSysObjects.LvProp blob); non-empty whitespace stays refused by FieldValidationRuleValidator.
            CallResult clearAttempt = Put(td, "ValidationRule", "");
            Assert.Equal(FailureKind.NotImplemented, Fail(clearAttempt).Kind);
            Assert.Contains("clearing TableDef.ValidationRule", clearAttempt.Failure!.Description, StringComparison.Ordinal);
            Assert.Equal(FailureKind.NotImplemented, Fail(Put(td, "ValidationRule", "   ")).Kind);
            Ok(Method(dbReopen, "Close"));
            Assert.Equal(beforeBytes, File.ReadAllBytes(path));
        }

        // 2. Calculated Field Expression COM surface (evidence/r-q59-ready-gate/calc-field-expression-accdb #16-19, #65):
        // - Draft NewFieldObject: Expression put/get succeeds, Properties("ResultType") fails DAO 3270 without IErrorInfo.
        // - Appended TableDef DefinitionFieldObject & attached NewFieldObject: Expression put fails DAO 3191 without IErrorInfo.
        string accdbPath = CopyFixture(Cat1EmptyAccdb, ".accdb");
        DatabaseObject db = OpenDaoPath(accdbPath, readOnly: false);

        DispatchObject draftTd = Recover<DispatchObject>(Ok(Method(db, "CreateTableDef", "CD")));
        DispatchObject draftFields = Recover<DispatchObject>(Ok(Get(draftTd, "Fields")));
        DispatchObject fc = Recover<DispatchObject>(Ok(Method(draftTd, "CreateField", "C", 10, 255)));

        Assert.Equal(FailureKind.NotModelled, Fail(Get(fc, "Expression")).Kind);
        Ok(Put(fc, "Expression", "[B] & '-' & [A]"));
        Assert.Equal("[B] & '-' & [A]", TextValue(Ok(Get(fc, "Expression"))));

        DispatchObject fcProps = Recover<DispatchObject>(Ok(Get(fc, "Properties")));
        CallResult rtFail = Get(fcProps, "Item", "ResultType");
        AssertDaoError(rtFail, 3270, "DAO.Properties", expectedIErrorInfo: false);
        Assert.Equal("Property not found.", rtFail.Failure!.Description);
        Assert.Equal("jeterr40.chm", rtFail.Failure.HelpFile);
        Assert.Equal(5003270, rtFail.Failure.HelpContext);

        // Non-BSTR Expression on draft Field refuses cleanly without touching state.
        Assert.Equal(FailureKind.NotModelled, Fail(Put(fc, "Expression", 123)).Kind);
        Assert.Equal("[B] & '-' & [A]", TextValue(Ok(Get(fc, "Expression"))));

        // Appending a draft TableDef with a calculated Expression on field 0 (badIndex == 0) stays cleanly refused
        // until a kept-page rollback record exists for badIndex == 0 (r-q59/calc-dependency record badIndex >= 1 -> 3859).
        Ok(Method(draftFields, "Append", fc));
        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Assert.Equal(FailureKind.NotImplemented, Fail(Method(tds, "Append", draftTd)).Kind);

        // Attached TableDef Field.Expression put fails DAO 3191 ("Cannot define field more than once.", DAO.Field, no IErrorInfo).
        Ok(Method(db, "Execute", "CREATE TABLE Existing (ID LONG CONSTRAINT PK_Existing PRIMARY KEY, B TEXT(20))", 128));
        Ok(Method(tds, "Refresh"));
        DispatchObject existingTd = Item(tds, "Existing");
        DispatchObject existingFields = Recover<DispatchObject>(Ok(Get(existingTd, "Fields")));
        DispatchObject fb = Item(existingFields, "B");
        CallResult attachedExprFail = Put(fb, "Expression", "[B] & ':' & [ID]");
        AssertDaoError(attachedExprFail, 3191, "DAO.Field", expectedIErrorInfo: false);
        Assert.Equal("Cannot define field more than once.", attachedExprFail.Failure!.Description);
        Assert.Equal("jeterr40.chm", attachedExprFail.Failure.HelpFile);
        Assert.Equal(5003191, attachedExprFail.Failure.HelpContext);
        Assert.Equal(FailureKind.NotImplemented, Fail(Put(fb, "Expression", 123)).Kind);

        // Attached NewFieldObject via TableDef.Fields.Append forwards Expression put to DefinitionFieldObject -> 3191.
        DispatchObject fExtra = Recover<DispatchObject>(Ok(Method(existingTd, "CreateField", "Extra", 10, 20)));
        Ok(Method(existingFields, "Append", fExtra));
        CallResult attachedNewExprFail = Put(fExtra, "Expression", "[B] & ':' & [ID]");
        AssertDaoError(attachedNewExprFail, 3191, "DAO.Field", expectedIErrorInfo: false);
        Assert.Equal(FailureKind.NotImplemented, Fail(Put(fExtra, "Expression", 123)).Kind);

        Ok(Method(db, "Close"));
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
        string path = TempPath(extension);
        File.WriteAllBytes(path, ArtifactStore.ForRepository(RepoRoot()).ReadAll(sha256));
        return path;
    }

    private string TempPath(string extension)
    {
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-w38-{Guid.NewGuid():N}{extension}");
        _files.Add(path);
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
            cells[i] = Arg(args[i]);
        }
        return target.Run(decl, cells);
    }

    private nint Arg(object? value)
    {
        NativeVariant* cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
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

    private static void AssertDaoError(CallResult result, int number, string expectedSource, bool expectedIErrorInfo)
    {
        Assert.NotNull(result.Failure);
        Assert.True(result.Failure!.Kind == FailureKind.Dao, $"Expected Dao {number}, got {result.Failure.Kind}: {result.Failure.Description}");
        Assert.Equal(number, result.Failure.Number);
        Assert.Equal(expectedSource, result.Failure.Source);
        Assert.Equal(expectedIErrorInfo, result.Failure.PublishesErrorInfo);
    }
}
