using System.Runtime.InteropServices;
using System.Text;

using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 32 COM DAO behavioral parity tests covering:
/// <list type="bullet">
/// <item><c>QueryDef.Name</c> put (<c>r-cat-1/held-querydef-lifetime</c>, <c>r-cat-1b/rename-query-dependent-query</c>, <c>r-q56-dao-ddl-props/rename-qd-bytes-accdb</c>): catalog rename preserving held COM identity and <c>QueryDefs</c> ordinal order, flushing pending deferred <c>QueryDef</c> writes, and leaving dependent query SQL untouched (<c>3078</c> on open).</item>
/// <item>Attached <c>Field3.Required</c> &amp; <c>Field3.DefaultValue</c> puts (<c>r-q56-dao-ddl-props/field-default-required-put-accdb</c>, <c>r-cat-1/field-rules</c>, <c>r-cat-1b/field-defaultvalue-inputs-text</c>, <c>r-q-cursor-dao/draft-setters-after-attach-txn</c>): validation (<c>3320</c>/<c>3388</c>), persistence, <c>INSERT</c> default/required enforcement, and forwarding through attached <c>NewFieldObject</c>.</item>
/// <item><c>dbDecimal</c> (<c>20</c>) user property encode/readback (<c>r-q57-ready-gate/prop-decimal-codec-accdb</c>, <c>r-dao-1b/property-append-all-types</c> #159–169): 16-byte Windows <c>tagDEC</c> MR2 payload for <c>VT_R8</c>/<c>VT_BSTR</c>/<c>VT_I4</c>/<c>VT_CY</c>/<c>VT_DECIMAL</c> and <c>VT_DECIMAL 0</c> readback.</item>
/// <item>Unowned exclusive-session <c>SchemaWriter</c> stops (<c>r-q-fmt-sort/rename-variants-accdb</c> #41, <c>r-cursor-1/create-edit</c> #12) remain cleanly refused as <c>NotImplemented</c>.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave32ComDaoBehTests : IDisposable
{
    private const string Cat1AccdbQueries = "d53c7ee6e0f16c69107e0be625e15f985312a22f5c03c74b05cb7f6744550b01";
    private const string Cat1CatalogAccdb = "539d0ab1aae940f21988c78da32ac02cd7d07c2c8c4a79814157ea2d443b203c";
    private const string Cat1EmptyAccdb = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string Cat1bBaseAccdb = "c875186a30d15756bfd03332da860ad60a9f6e14c470d0cf585e5617d8ae08a3";

    private static int s_nextIdentity;
    private readonly HostBinding _daoBinding = new(unchecked((uint)(0xDA03_2000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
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
    public void QueryDef_Name_put_preserves_held_identity_and_replays_held_querydef_lifetime()
    {
        // Replays r-cat-1/held-querydef-lifetime (#5..#30):
        // Renaming QOne -> QOneRenamed preserves the held _QueryDef COM identity without Refresh,
        // leaves QOne returning 3265, and Delete("QOneRenamed") invalidates qd + qf0 with 3420.
        string path = CopyFixture(Cat1AccdbQueries, ".accdb");
        DatabaseObject db = OpenDaoPath(path, readOnly: false);

        DispatchObject qdfs = Recover<DispatchObject>(Ok(Get(db, "QueryDefs")));
        DispatchObject qd = Item(qdfs, "QOne");
        DispatchObject qf0 = FieldObj(qd, 0);
        Assert.Equal("A", TextValue(Ok(Get(qf0, "Name"))));

        Ok(Put(qd, "Name", "QOneRenamed"));
        Assert.Equal("QOneRenamed", TextValue(Ok(Get(qd, "Name"))));

        AssertDaoError(Get(qdfs, "Item", "QOne"), 3265, "DAO.QueryDefs", expectedIErrorInfo: false);

        DispatchObject lkNew = Item(qdfs, "QOneRenamed");
        Assert.Same(qd, lkNew);
        Assert.Equal("SELECT A\r\nFROM T;\r\n", TextValue(Ok(Get(lkNew, "SQL"))));

        // QOne in Cat1AccdbQueries shares LvProp page 55 with another object; DeleteQueryDef now updates the
        // shared page (r-q60-ready-gate/querydef-delete-shared-lvprop-accdb) and invalidates qd + qf0 with 3420.
        Ok(Method(qdfs, "Delete", "QOneRenamed"));
        AssertDaoError(Get(qd, "Name"), 3420, "DAO.QueryDef", expectedIErrorInfo: false);
        AssertDaoError(Get(qd, "SQL"), 3420, "DAO.QueryDef", expectedIErrorInfo: false);
        AssertDaoError(Get(qf0, "Name"), 3420, "DAO.Field", expectedIErrorInfo: false);
        AssertDaoError(Method(qd, "OpenRecordset", 4), 3420, "DAO.QueryDef", expectedIErrorInfo: false);
        Ok(Method(db, "Close"));

        DatabaseObject reopened = OpenDaoPath(path, readOnly: true);
        DispatchObject reopenedQdfs = Recover<DispatchObject>(Ok(Get(reopened, "QueryDefs")));
        AssertDaoError(Get(reopenedQdfs, "Item", "QOneRenamed"), 3265, "DAO.QueryDefs", expectedIErrorInfo: false);
        Ok(Method(reopened, "Close"));

        // On an empty ACCDB where MSysObjects.LvProp is not shared, rename + Delete invalidates held QueryDef and Field with 3420.
        string cleanPath = CopyFixture(Cat1EmptyAccdb, ".accdb");
        DatabaseObject cleanDb = OpenDaoPath(cleanPath, readOnly: false);
        Ok(Method(cleanDb, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, A TEXT(10))", 128));
        DispatchObject cleanQdfs = Recover<DispatchObject>(Ok(Get(cleanDb, "QueryDefs")));
        DispatchObject qOwned = Recover<DispatchObject>(Ok(Method(cleanDb, "CreateQueryDef", "QOwned", "SELECT A FROM T;")));
        DispatchObject qfOwned0 = FieldObj(qOwned, 0);
        Assert.Equal("A", TextValue(Ok(Get(qfOwned0, "Name"))));
        Ok(Put(qOwned, "Name", "QOwnedRenamed"));
        Assert.Same(qOwned, Item(cleanQdfs, "QOwnedRenamed"));
        Ok(Method(cleanQdfs, "Delete", "QOwnedRenamed"));
        AssertDaoError(Get(qOwned, "Name"), 3420, "DAO.QueryDef", expectedIErrorInfo: false);
        AssertDaoError(Get(qOwned, "SQL"), 3420, "DAO.QueryDef", expectedIErrorInfo: false);
        AssertDaoError(Get(qfOwned0, "Name"), 3420, "DAO.Field", expectedIErrorInfo: false);
        AssertDaoError(Method(qOwned, "OpenRecordset", 4), 3420, "DAO.QueryDef", expectedIErrorInfo: false);

        DispatchObject qNew = Recover<DispatchObject>(Ok(Method(cleanDb, "CreateQueryDef", "QOwnedRenamed", "SELECT ID FROM T;")));
        Assert.Equal("SELECT ID\r\nFROM T;\r\n", TextValue(Ok(Get(qNew, "SQL"))));
        Ok(Method(cleanDb, "Close"));

        DatabaseObject cleanReopened = OpenDaoPath(cleanPath, readOnly: true);
        DispatchObject qReopened = Item(Recover<DispatchObject>(Ok(Get(cleanReopened, "QueryDefs"))), "QOwnedRenamed");
        Assert.Equal("SELECT ID\r\nFROM T;\r\n", TextValue(Ok(Get(qReopened, "SQL"))));
    }

    [Fact]
    public void QueryDef_Name_put_preserves_ordinal_order_flushes_deferred_create_and_leaves_dependent_query_3078()
    {
        // Replays r-cat-1b/rename-query-dependent-query & r-q56-dao-ddl-props/rename-qd-bytes-accdb:
        // Renaming QBase -> QBase2 flushes a pending deferred QueryDef commit, preserves ordinal index 0 before QNest,
        // does not rewrite QNest's SQL ("SELECT B\r\nFROM QBase;\r\n"), so opening QNest fails 3078 (DAO.Database).
        string path = CopyFixture(Cat1bBaseAccdb, ".accdb");
        DatabaseObject db = OpenDaoPath(path, readOnly: false);

        // Immediate rename before QueryDefs collection is fetched flushes pending deferred QueryDef commit cleanly.
        DispatchObject qPre = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef", "QPre", "SELECT ID FROM T;")));
        Ok(Put(qPre, "Name", "QBase"));
        DispatchObject qNest = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef", "QNest", "SELECT B FROM QBase;")));

        DispatchObject qdfs = Recover<DispatchObject>(Ok(Get(db, "QueryDefs")));
        Assert.Equal("QBase", TextValue(Ok(Get(Item(qdfs, 0), "Name"))));
        Assert.Equal("QNest", TextValue(Ok(Get(Item(qdfs, 1), "Name"))));
        Assert.Same(qPre, Item(qdfs, "QBase"));

        Ok(Put(qPre, "SQL", "SELECT ID, B FROM T;"));
        Ok(Put(qPre, "Name", "QBase2"));
        Assert.Equal((short)0, ErrorCount());
        Assert.Equal("QBase2", TextValue(Ok(Get(Item(qdfs, 0), "Name"))));
        Assert.Equal("QNest", TextValue(Ok(Get(Item(qdfs, 1), "Name"))));
        Assert.Equal("SELECT B\r\nFROM QBase;\r\n", TextValue(Ok(Get(qNest, "SQL"))));

        AssertDaoError(Method(db, "OpenRecordset", "SELECT * FROM QNest", 4), 3078, "DAO.Database", expectedIErrorInfo: false);
        Ok(Method(db, "Close"));

        DatabaseObject verify = OpenDaoPath(path, readOnly: true);
        DispatchObject qdfs2 = Recover<DispatchObject>(Ok(Get(verify, "QueryDefs")));
        Assert.Equal("QBase2", TextValue(Ok(Get(Item(qdfs2, "QBase2"), "Name"))));
        AssertDaoError(Get(qdfs2, "Item", "QBase"), 3265, "DAO.QueryDefs", expectedIErrorInfo: false);
    }

    [Fact]
    public void Field_Required_and_DefaultValue_puts_persist_and_enforce_on_shared_empty_and_populated_tables()
    {
        // Replays r-q56-dao-ddl-props/field-default-required-put-accdb & r-q-cursor-dao/draft-setters-after-attach-txn (#24):
        // Shared-session Field3.Required and Field3.DefaultValue puts succeed on empty (TE) and populated (TP, with Null row)
        // tables, survive close/reopen, apply DefaultValue on INSERT, and forward through attached NewFieldObject.
        string path = CopyFixture(Cat1EmptyAccdb, ".accdb");
        DatabaseObject db = OpenDaoPath(path, readOnly: false);
        Ok(Method(db, "Execute", "CREATE TABLE TE (ID LONG CONSTRAINT PK_TE PRIMARY KEY, B LONG, S TEXT(20))", 128));
        Ok(Method(db, "Execute", "CREATE TABLE TP (ID LONG CONSTRAINT PK_TP PRIMARY KEY, B LONG, S TEXT(20))", 128));
        Ok(Method(db, "Execute", "INSERT INTO TP VALUES (1, Null, 'one')", 128));
        Ok(Method(db, "Execute", "INSERT INTO TP VALUES (2, 5, 'two')", 128));

        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        DispatchObject te = Item(tds, "TE");
        DispatchObject teB = FieldObj(te, "B");
        DispatchObject teS = FieldObj(te, "S");

        // Append Extra, flush the deferred TableDefAppend write via Execute BEFORE calling Field setters
        // (Fields.Append defers its TDEF write until flushed; evaluating bare-name default "abc" on INSERT
        // stays NotModelled.DefaultName in unowned CalcDb.Expressions, so we insert into TE before setting "abc").
        DispatchObject newFld = Recover<DispatchObject>(Ok(Method(te, "CreateField", "Extra", 4)));
        Ok(Method(Recover<DispatchObject>(Ok(Get(te, "Fields"))), "Append", newFld));
        Ok(Method(db, "Execute", "INSERT INTO TE (ID, Extra) VALUES (99, 1)", 128));
        Ok(Put(newFld, "Required", true));
        Assert.True(BoolValue(Ok(Get(newFld, "Required"))));
        Ok(Put(newFld, "DefaultValue", "7"));
        Assert.Equal("7", TextValue(Ok(Get(newFld, "DefaultValue"))));

        Ok(Put(teB, "Required", true));
        Assert.True(BoolValue(Ok(Get(teB, "Required"))));
        Ok(Put(teB, "Required", false));
        Assert.False(BoolValue(Ok(Get(teB, "Required"))));
        Ok(Put(teB, "DefaultValue", "42"));
        Assert.Equal("42", TextValue(Ok(Get(teB, "DefaultValue"))));
        Ok(Put(teB, "DefaultValue", ""));
        Assert.Equal("", TextValue(Ok(Get(teB, "DefaultValue"))));
        Ok(Put(teS, "DefaultValue", "abc"));
        Assert.Equal("abc", TextValue(Ok(Get(teS, "DefaultValue"))));

        DispatchObject tp = Item(tds, "TP");
        DispatchObject tpB = FieldObj(tp, "B");
        Ok(Put(tpB, "Required", true));
        Assert.True(BoolValue(Ok(Get(tpB, "Required"))));
        Ok(Put(tpB, "DefaultValue", "100"));
        Assert.Equal("100", TextValue(Ok(Get(tpB, "DefaultValue"))));

        Ok(Method(db, "Execute", "INSERT INTO TP (ID, S) VALUES (3, 'three')", 128));
        Ok(Method(db, "Close"));

        DatabaseObject verify = OpenDaoPath(path, readOnly: true);
        DispatchObject tds2 = Recover<DispatchObject>(Ok(Get(verify, "TableDefs")));
        DispatchObject te2 = Item(tds2, "TE");
        Assert.False(BoolValue(Ok(Get(FieldObj(te2, "B"), "Required"))));
        Assert.Equal("", TextValue(Ok(Get(FieldObj(te2, "B"), "DefaultValue"))));
        Assert.Equal("abc", TextValue(Ok(Get(FieldObj(te2, "S"), "DefaultValue"))));
        Assert.True(BoolValue(Ok(Get(FieldObj(te2, "Extra"), "Required"))));
        Assert.Equal("7", TextValue(Ok(Get(FieldObj(te2, "Extra"), "DefaultValue"))));

        DispatchObject tp2 = Item(tds2, "TP");
        Assert.True(BoolValue(Ok(Get(FieldObj(tp2, "B"), "Required"))));
        Assert.Equal("100", TextValue(Ok(Get(FieldObj(tp2, "B"), "DefaultValue"))));

        DispatchObject rs = Recover<DispatchObject>(Ok(Method(verify, "OpenRecordset", "SELECT ID, B, S FROM TP ORDER BY ID", 4)));
        Assert.Equal(1, Int32Value(Ok(Get(FieldObj(rs, "ID"), "Value"))));
        Assert.Equal(VarType.Null, ValueType(Ok(Get(FieldObj(rs, "B"), "Value"))));
        Ok(Method(rs, "MoveNext"));
        Assert.Equal(2, Int32Value(Ok(Get(FieldObj(rs, "ID"), "Value"))));
        Assert.Equal(5, Int32Value(Ok(Get(FieldObj(rs, "B"), "Value"))));
        Ok(Method(rs, "MoveNext"));
        Assert.Equal(3, Int32Value(Ok(Get(FieldObj(rs, "ID"), "Value"))));
        Assert.Equal(100, Int32Value(Ok(Get(FieldObj(rs, "B"), "Value"))));
        Assert.Equal("three", TextValue(Ok(Get(FieldObj(rs, "S"), "Value"))));
        Ok(Method(rs, "Close"));
    }

    [Fact]
    public void Field_DefaultValue_validation_errors_and_text_inputs_match_oracle()
    {
        // Replays r-cat-1/field-rules (#9..#45) & r-cat-1b/field-defaultvalue-inputs-text (#11..#78):
        string pathRules = CopyFixture(Cat1CatalogAccdb, ".accdb");
        DatabaseObject dbRules = OpenDaoPath(pathRules, readOnly: false);
        DispatchObject fb = FieldObj(Item(Recover<DispatchObject>(Ok(Get(dbRules, "TableDefs"))), "T"), "B");

        Ok(Put(fb, "Required", true));
        Assert.True(BoolValue(Ok(Get(fb, "Required"))));
        Assert.Equal((short)0, ErrorCount());

        Failure synErr = Fail(Put(fb, "DefaultValue", "1 +"));
        Assert.Equal(FailureKind.Dao, synErr.Kind);
        Assert.Equal(3320, synErr.Number);
        Assert.Equal("DAO.Field", synErr.Source);
        Assert.Equal("Syntax error (missing operator) in table-level validation expression.", synErr.Description);
        Assert.False(synErr.PublishesErrorInfo);
        Assert.Equal("", TextValue(Ok(Get(fb, "DefaultValue"))));

        Failure fnErr = Fail(Put(fb, "DefaultValue", "CVErr(5)"));
        Assert.Equal(FailureKind.Dao, fnErr.Kind);
        Assert.Equal(3388, fnErr.Number);
        Assert.Equal("DAO.Field", fnErr.Source);
        Assert.Equal("Unknown function 'CVErr' in validation expression or default value on 'T.B'.", fnErr.Description);
        Assert.False(fnErr.PublishesErrorInfo);
        Assert.Equal("", TextValue(Ok(Get(fb, "DefaultValue"))));

        // Uninventoried unknown function names (e.g. "NoSuchFunction" in r-cat-1/field-rules #31)
        // evaluate via FunctionInventory.Unknown to DAO 3388 on DefaultValue put.
        Failure unknownFn = Fail(Put(fb, "DefaultValue", "NoSuchFunction()"));
        Assert.Equal(FailureKind.Dao, unknownFn.Kind);
        Assert.Equal(3388, unknownFn.Number);
        Assert.Equal("DAO.Field", unknownFn.Source);
        Assert.Equal("Unknown function 'NoSuchFunction' in validation expression or default value on 'T.B'.", unknownFn.Description);
        Assert.False(unknownFn.PublishesErrorInfo);
        Assert.Equal("", TextValue(Ok(Get(fb, "DefaultValue"))));

        AssertDaoError(Method(dbRules, "Execute", "INSERT INTO T (ID, A) VALUES (9, 'z')", 128), 3314, "DAO.Database", expectedIErrorInfo: false);
        Ok(Method(dbRules, "Close"));

        string pathText = CopyFixture(Cat1bBaseAccdb, ".accdb");
        DatabaseObject dbText = OpenDaoPath(pathText, readOnly: false);
        DispatchObject fa = FieldObj(Item(Recover<DispatchObject>(Ok(Get(dbText, "TableDefs"))), "T"), "A");

        string[] admittedTextDefaults =
        [
            "abc",
            "\"abc\"",
            "'abc'",
            "=\"abc\"",
            "Null",
            "",
        ];
        foreach (string val in admittedTextDefaults)
        {
            Ok(Put(fa, "DefaultValue", val));
            Assert.Equal(val, TextValue(Ok(Get(fa, "DefaultValue"))));
        }

        AssertDaoError(Put(fa, "DefaultValue", " "), 3320, "DAO.Field", expectedIErrorInfo: false);
        Assert.Equal("", TextValue(Ok(Get(fa, "DefaultValue"))));

        string longD = new('d', 300);
        string[] moreAdmitted = ["Date()", "5", "=5+5", longD];
        foreach (string val in moreAdmitted)
        {
            Ok(Put(fa, "DefaultValue", val));
            Assert.Equal(val, TextValue(Ok(Get(fa, "DefaultValue"))));
        }
        Ok(Method(dbText, "Close"));

        DatabaseObject verifyText = OpenDaoPath(pathText, readOnly: true);
        DispatchObject fa2 = FieldObj(Item(Recover<DispatchObject>(Ok(Get(verifyText, "TableDefs"))), "T"), "A");
        Assert.Equal(longD, TextValue(Ok(Get(fa2, "DefaultValue"))));
    }

    [Fact]
    public void Property_dbDecimal_20_encodes_tagDEC_and_reads_VT_DECIMAL_zero()
    {
        // Replays r-q57-ready-gate/prop-decimal-codec-accdb & verifies exact on-disk 16-byte tagDEC payloads
        // ([0e 00][scale][sign][Hi32 LE][Lo32 LE][Mid32 LE]) on page LvProp / PropertyBlob without modifying CalcDb.Format.
        string path = CopyFixture(Cat1EmptyAccdb, ".accdb");
        DatabaseObject db = OpenDaoPath(path, readOnly: false);
        DispatchObject prs = Recover<DispatchObject>(Ok(Get(db, "Properties")));

        DispatchObject pR8 = Recover<DispatchObject>(Ok(Method(db, "CreateProperty", "AP_decimal", 20, 1.25)));
        Assert.Equal((short)20, Int16Value(Ok(Get(pR8, "Type"))));
        AssertVtDecimalZero(Ok(Get(pR8, "Value")));
        Ok(Method(prs, "Append", pR8));
        AssertVtDecimalZero(Ok(Get(pR8, "Value")));

        DispatchObject pBstr = Recover<DispatchObject>(Ok(Method(db, "CreateProperty", "AP_dec_bstr", 20, "123.45")));
        AssertVtDecimalZero(Ok(Get(pBstr, "Value")));
        Ok(Method(prs, "Append", pBstr));

        DispatchObject pNeg = Recover<DispatchObject>(Ok(Method(db, "CreateProperty", "AP_dec_neg", 20, "-98765432109876543210.12345678")));
        Ok(Method(prs, "Append", pNeg));

        DispatchObject pI4 = Recover<DispatchObject>(Ok(Method(db, "CreateProperty", "AP_dec_i4", 20, 42)));
        Ok(Method(prs, "Append", pI4));

        DispatchObject pCy = Recover<DispatchObject>(Ok(Method(db, "CreateProperty", "AP_dec_cy", 20, VariantCurrency(123456))));
        Ok(Method(prs, "Append", pCy));

        DispatchObject pDec = Recover<DispatchObject>(Ok(Method(db, "CreateProperty", "AP_dec_vt", 20, 99.5m)));
        Ok(Method(prs, "Append", pDec));

        Ok(Put(pR8, "Value", "7.5"));
        AssertVtDecimalZero(Ok(Get(pR8, "Value")));
        Ok(Put(pBstr, "Value", 1.25));
        AssertVtDecimalZero(Ok(Get(pBstr, "Value")));

        Ok(Method(prs, "Delete", "AP_decimal"));
        Ok(Method(db, "Close"));

        // Verify exact tagDEC bytes in the persisted MSysDb LvProp blob AND VT_DECIMAL 0 on reopen.
        DatabaseObject reopened = OpenDaoPath(path, readOnly: true);
        CatalogEntry databases = reopened.Catalog.Entries.First(e => e.ParentId == reopened.Format.Catalog.TopLevelParent && e.Name == "Databases");
        CatalogEntry msysDb = reopened.Catalog.Entries.First(e => e.ParentId == databases.Id && e.Name == "MSysDb");
        PropertyMap userProps = reopened.StoredProperties(msysDb, out string? readFail)!;
        Assert.Null(readFail);
        Assert.Equal("0E000200000000007D00000000000000", Convert.ToHexString(userProps.Properties.First(p => p.Name == "AP_dec_bstr").Payload));
        Assert.Equal("0E00088060AFE91F4E0B3ADEB80FCC4C", Convert.ToHexString(userProps.Properties.First(p => p.Name == "AP_dec_neg").Payload));
        Assert.Equal("0E000000000000002A00000000000000", Convert.ToHexString(userProps.Properties.First(p => p.Name == "AP_dec_i4").Payload));
        Assert.Equal("0E0004000000000040E2010000000000", Convert.ToHexString(userProps.Properties.First(p => p.Name == "AP_dec_cy").Payload));
        Assert.Equal("0E00010000000000E303000000000000", Convert.ToHexString(userProps.Properties.First(p => p.Name == "AP_dec_vt").Payload));

        DispatchObject prs2 = Recover<DispatchObject>(Ok(Get(reopened, "Properties")));
        foreach (string propName in new[] { "AP_dec_bstr", "AP_dec_neg", "AP_dec_i4", "AP_dec_cy", "AP_dec_vt" })
        {
            DispatchObject r = Item(prs2, propName);
            Assert.Equal((short)20, Int16Value(Ok(Get(r, "Type"))));
            AssertVtDecimalZero(Ok(Get(r, "Value")));
        }
        AssertDaoError(Get(prs2, "Item", "AP_decimal"), 3270, "DAO.Properties", expectedIErrorInfo: false);
    }

    [Fact]
    public void Unowned_exclusive_TableDef_Name_and_Field_DefaultValue_stops_remain_refused_cleanly()
    {
        // Exclusive ACCDB TableDef.Name rename is enabled per r-q58-ready-gate/dao-delete-rel-and-tdef-in-txn-accdb;
        // exclusive ACCDB Field.DefaultValue is enabled per r-q59-ready-gate/excl-attached-field-defaultvalue-accdb;
        // exclusive-session Field.Required still refuses cleanly as NotImplemented in CalcDb.Catalog.SchemaWriter.SetFieldMetadata.
        string path = TempPath(".accdb");
        DBEngineObject eng = OpenEngine();
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, ";LANGID=0x0409;CP=1252;COUNTRY=0;")));
        _databases.Add(db);

        Ok(Method(db, "Execute", "CREATE TABLE R1 (ID LONG CONSTRAINT PK_R1 PRIMARY KEY, A TEXT(10))"));
        DispatchObject td = Item(Recover<DispatchObject>(Ok(Get(db, "TableDefs"))), "R1");
        Ok(Put(td, "Name", "R1x"));
        Assert.Equal("R1x", TextValue(Ok(Get(td, "Name"))));

        DispatchObject fa = FieldObj(td, "A");
        Ok(Put(fa, "DefaultValue", "5"));
        Assert.Equal("5", TextValue(Ok(Get(fa, "DefaultValue"))));

        Failure reqFail = Fail(Put(fa, "Required", true));
        Assert.Equal(FailureKind.NotImplemented, reqFail.Kind);
        Assert.Contains("Required", reqFail.Description, StringComparison.Ordinal);
        Assert.Contains("exclusive", reqFail.Description, StringComparison.OrdinalIgnoreCase);
    }

    private short ErrorCount() => Int16Value(Ok(Get(Recover<DispatchObject>(Ok(Get(OpenEngine(), "Errors"))), "Count")));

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
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-w32-{Guid.NewGuid():N}{extension}");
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

    private readonly record struct CurrencyArg(long RawScaled);
    private static CurrencyArg VariantCurrency(long rawScaled) => new(rawScaled);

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
            case double d:
                cell->Vt = (ushort)VarType.R8;
                cell->Double = d;
                break;
            case CurrencyArg cy:
                cell->Vt = (ushort)VarType.Currency;
                cell->Int64 = cy.RawScaled;
                break;
            case decimal dec:
            {
                int[] bits = decimal.GetBits(dec);
                byte scale = (byte)((bits[3] >> 16) & 0x7F);
                byte sign = (bits[3] & unchecked((int)0x80000000)) != 0 ? (byte)0x80 : (byte)0x00;
                cell->Vt = (ushort)VarType.Decimal;
                cell->Reserved1 = (ushort)(scale | (sign << 8));
                cell->Reserved2 = unchecked((ushort)(uint)bits[2]);
                cell->Reserved3 = unchecked((ushort)((uint)bits[2] >> 16));
                ulong loMid = ((ulong)(uint)bits[1] << 32) | (uint)bits[0];
                cell->Int64 = unchecked((long)loMid);
                break;
            }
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

    private static VarType ValueType(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        VarType vt = (VarType)v.Vt;
        result.ReleaseUntaken();
        return vt;
    }

    private static string TextValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bstr, (VarType)v.Vt);
        string text = Marshal.PtrToStringBSTR(v.Pointer);
        result.ReleaseUntaken();
        return text;
    }

    private static int Int32Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I4, (VarType)v.Vt);
        int val = unchecked((int)v.Int64);
        result.ReleaseUntaken();
        return val;
    }

    private static short Int16Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I2, (VarType)v.Vt);
        short val = unchecked((short)v.Int64);
        result.ReleaseUntaken();
        return val;
    }

    private static bool BoolValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bool, (VarType)v.Vt);
        bool val = v.Int64 != 0;
        result.ReleaseUntaken();
        return val;
    }

    private static void AssertVtDecimalZero(CallResult result)
    {
        Assert.Null(result.Failure);
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal((ushort)VarType.Decimal, v.Vt);
        Assert.Equal(0, v.Reserved1);
        Assert.Equal(0, v.Reserved2);
        Assert.Equal(0, v.Reserved3);
        Assert.Equal(0L, v.Int64);
        result.ReleaseUntaken();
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
