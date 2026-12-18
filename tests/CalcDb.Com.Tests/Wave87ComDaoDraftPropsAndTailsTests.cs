using System.Runtime.InteropServices;

using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 87 Track 2 (W-08/R-DAO-1/R-SQL-1/R-SQL-2): ACE 16 parity across two pure-DAO clusters:
/// <list type="number">
/// <item><c>2mww</c> draft <c>TableDef</c> &amp; <c>Field</c> properties
/// (<c>r-q49-dt2-draftprops/draft-field-defaults-accdb</c>, <c>r-q49-dt2-draftprops/draft-field-defaults-mdb</c>,
/// <c>r-q49-dt2-draftprops/draft-field-attrs-ordpos-accdb</c>, <c>r-q49-dt2-draftprops/draft-field-attrs-ordpos-mdb</c>,
/// <c>r-q49-dt2-draftprops/draft-field-valrule-accdb</c>, <c>r-q49-dt2-draftprops/draft-field-valrule-mdb</c>,
/// <c>r-q49-dt2-draftprops/draft-props-errors-accdb</c>, <c>r-q49-dt2-draftprops/draft-props-errors-mdb</c>,
/// <c>r-q49-dt2-draftprops/draft-props-full-accdb</c>, <c>r-q49-dt2-draftprops/draft-props-full-mdb</c>).</item>
/// <item>Wave 85 Track 1 pinpointed <c>CalcDb.Com.Dao</c> SQL handoffs:
/// <c>r-sql-13b/params-declared-type-names</c>,
/// <c>r-sql-1/demand-conversion</c> (<c>#54</c>),
/// <c>r-sql-13b/sub-in-list-null-forms</c> (<c>#49</c>), and
/// <c>r-sql-2-3/dr-updatable</c> (<c>#5..#36</c>).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave87ComDaoDraftPropsAndTailsTests : IDisposable
{
    private const string CatEmptyAccdb = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8"; // r-cat-1-accdb-empty.accdb
    private const string CatEmptyMdb = "99da59149c57559b5658a9a08625236a936808d2be0ead100da977bd3716bdb4"; // r-cat-1-mdb-empty.mdb
    private const string Sql13bMain = "930a84695c32fb2984135ed60e828bf6f54288bcac39ced94ff8abeeb401100a"; // r-sql-13b-main.accdb
    private const string Sql1Accdb = "994665d7ae99924b0265535182f532d2f9ebfeb67690b4fa241efcc539f28c65"; // r-sql-1-accdb-main.accdb
    private const string Sql23SelAccdb = "5d31b97ff489f35a6ad7ed5ffe8265894faeb8f5d3eed2c2d1840bd8ee0bbc34"; // r-sql-2-3-sel-accdb.accdb

    private readonly List<string> _files = [];
    private readonly List<DatabaseObject> _databases = [];
    private readonly List<nint> _cells = [];
    private readonly List<(ComObject Obj, nint Ptr)> _held = [];
    private readonly Dictionary<ComObject, nint> _ptrs = new(ReferenceEqualityComparer.Instance);
    private readonly EngineState _engine = new(new HostBinding(0xDA0_8787, Standalone: true, 0, 0, 0, 0, 0));

    public void Dispose()
    {
        for (int i = _databases.Count - 1; i >= 0; i--)
        {
            if (!_databases[i].Closed)
            {
                _ = Method(_databases[i], "Close");
            }
        }
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            Marshal.Release(_held[i].Ptr);
        }
        foreach (nint cell in _cells)
        {
            var v = (NativeVariant*)cell;
            if ((VarType)v->Vt == VarType.Bstr)
            {
                Marshal.FreeBSTR(v->Pointer);
            }
            NativeMemory.Free((void*)cell);
        }
        foreach (string file in _files)
        {
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }
    }

    // -------------------------------------------------------------------------
    // Cluster 1 — 2mww Draft TableDef & Field Properties
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(CatEmptyAccdb, ".accdb")]
    [InlineData(CatEmptyMdb, ".mdb")]
    public void Cluster1_DraftFieldDefaults_FullReplay_MatchesOracle(string fixture, string ext)
    {
        // evidence/r-q49-dt2-draftprops/draft-field-defaults-accdb (5654960d01.a1 calls #6..#260)
        // evidence/r-q49-dt2-draftprops/draft-field-defaults-mdb   (fa38b6a3b0.a1 calls #6..#260)
        string path = CopyFixture(fixture, ext);
        DatabaseObject db = OpenPath(path, readOnly: false);
        DefinitionCollection tds = Recover<DefinitionCollection>(Ok(Get(db, "TableDefs")));

        // TDefNum: ID Long, N Long DefaultValue="5" (calls #8..#23)
        NewTableDefObject t1 = Recover<NewTableDefObject>(Ok(Method(db, "CreateTableDef", "TDefNum")));
        NewFieldsObject t1fs = Recover<NewFieldsObject>(Ok(Get(t1, "Fields")));
        NewFieldObject t1f1 = Recover<NewFieldObject>(Ok(Method(t1, "CreateField", "ID", 4)));
        Ok(Method(t1fs, "Append", t1f1));
        NewFieldObject t1f2 = Recover<NewFieldObject>(Ok(Method(t1, "CreateField", "N", 4)));
        Assert.Equal("", TextValue(Ok(Get(t1f2, "DefaultValue"))));
        Ok(Put(t1f2, "DefaultValue", "5"));
        Assert.Empty(_engine.Errors);
        Assert.Equal("5", TextValue(Ok(Get(t1f2, "DefaultValue"))));
        Ok(Method(t1fs, "Append", t1f2));
        Ok(Method(tds, "Append", t1));
        Assert.Empty(_engine.Errors);

        // Shared MSysObjects.LvProp LVAL page reuse (Wave 88 Item 1): all 4 tables append in the SAME database
        // (evidence/r-q49-dt2-draftprops/draft-field-defaults-accdb & -mdb calls #8..#125).
        // TDefTxt: ID Long, S Text(20) DefaultValue="\"abc\"" (calls #32..#47)
        NewTableDefObject t2 = Recover<NewTableDefObject>(Ok(Method(db, "CreateTableDef", "TDefTxt")));
        NewFieldsObject t2fs = Recover<NewFieldsObject>(Ok(Get(t2, "Fields")));
        NewFieldObject t2f1 = Recover<NewFieldObject>(Ok(Method(t2, "CreateField", "ID", 4)));
        Ok(Method(t2fs, "Append", t2f1));
        NewFieldObject t2f2 = Recover<NewFieldObject>(Ok(Method(t2, "CreateField", "S", 10, 20)));
        Assert.Equal("", TextValue(Ok(Get(t2f2, "DefaultValue"))));
        Ok(Put(t2f2, "DefaultValue", "\"abc\""));
        Assert.Equal("\"abc\"", TextValue(Ok(Get(t2f2, "DefaultValue"))));
        Ok(Method(t2fs, "Append", t2f2));
        Ok(Method(tds, "Append", t2));

        // TDefExpr: ID Long, D DateTime DefaultValue="Date()" (calls #56..#70)
        NewTableDefObject t3 = Recover<NewTableDefObject>(Ok(Method(db, "CreateTableDef", "TDefExpr")));
        NewFieldsObject t3fs = Recover<NewFieldsObject>(Ok(Get(t3, "Fields")));
        NewFieldObject t3f1 = Recover<NewFieldObject>(Ok(Method(t3, "CreateField", "ID", 4)));
        Ok(Method(t3fs, "Append", t3f1));
        NewFieldObject t3f2 = Recover<NewFieldObject>(Ok(Method(t3, "CreateField", "D", 8)));
        Ok(Put(t3f2, "DefaultValue", "Date()"));
        Assert.Equal("Date()", TextValue(Ok(Get(t3f2, "DefaultValue"))));
        Ok(Method(t3fs, "Append", t3f2));
        Ok(Method(tds, "Append", t3));

        // TReqZlen: ID Long, Req Text(10) Required=True, ZlOn Text(10) AZL=True, ZlOff Text(10) AZL=False, Mem Memo AZL=True (calls #79..#120)
        NewTableDefObject t4 = Recover<NewTableDefObject>(Ok(Method(db, "CreateTableDef", "TReqZlen")));
        NewFieldsObject t4fs = Recover<NewFieldsObject>(Ok(Get(t4, "Fields")));
        NewFieldObject t4f0 = Recover<NewFieldObject>(Ok(Method(t4, "CreateField", "ID", 4)));
        Ok(Method(t4fs, "Append", t4f0));

        NewFieldObject t4f1 = Recover<NewFieldObject>(Ok(Method(t4, "CreateField", "Req", 10, 10)));
        Assert.False(BoolValue(Ok(Get(t4f1, "Required"))));
        Assert.False(BoolValue(Ok(Get(t4f1, "AllowZeroLength"))));
        Ok(Put(t4f1, "Required", true));
        Assert.True(BoolValue(Ok(Get(t4f1, "Required"))));
        Ok(Method(t4fs, "Append", t4f1));

        NewFieldObject t4f2 = Recover<NewFieldObject>(Ok(Method(t4, "CreateField", "ZlOn", 10, 10)));
        Ok(Put(t4f2, "AllowZeroLength", true));
        Assert.True(BoolValue(Ok(Get(t4f2, "AllowZeroLength"))));
        Ok(Method(t4fs, "Append", t4f2));

        NewFieldObject t4f3 = Recover<NewFieldObject>(Ok(Method(t4, "CreateField", "ZlOff", 10, 10)));
        Ok(Put(t4f3, "AllowZeroLength", false));
        Assert.False(BoolValue(Ok(Get(t4f3, "AllowZeroLength"))));
        Ok(Method(t4fs, "Append", t4f3));

        NewFieldObject t4f4 = Recover<NewFieldObject>(Ok(Method(t4, "CreateField", "Mem", 12)));
        Assert.False(BoolValue(Ok(Get(t4f4, "AllowZeroLength"))));
        Ok(Put(t4f4, "AllowZeroLength", true));
        Assert.True(BoolValue(Ok(Get(t4f4, "AllowZeroLength"))));
        Ok(Method(t4fs, "Append", t4f4));

        Ok(Method(tds, "Append", t4));
        Ok(Method(db, "Close"));

        // Reopen read-only and verify all 4 tables' persisted Field metadata (calls #141..#192)
        DatabaseObject dbro = OpenPath(path, readOnly: true);
        DefinitionCollection tdsr = Recover<DefinitionCollection>(Ok(Get(dbro, "TableDefs")));
        AssertTableFields(tdsr, "TDefNum",
            ("ID", 4, 4, 1, 0, false, false, "", "", ""),
            ("N", 4, 4, 1, 1, false, false, "5", "", ""));
        AssertTableFields(tdsr, "TDefTxt",
            ("ID", 4, 4, 1, 0, false, false, "", "", ""),
            ("S", 10, 20, 2, 1, false, false, "\"abc\"", "", ""));
        AssertTableFields(tdsr, "TDefExpr",
            ("ID", 4, 4, 1, 0, false, false, "", "", ""),
            ("D", 8, 8, 1, 1, false, false, "Date()", "", ""));
        AssertTableFields(tdsr, "TReqZlen",
            ("ID", 4, 4, 1, 0, false, false, "", "", ""),
            ("Req", 10, 10, 2, 1, true, false, "", "", ""),
            ("ZlOn", 10, 10, 2, 2, false, true, "", "", ""),
            ("ZlOff", 10, 10, 2, 3, false, false, "", "", ""),
            ("Mem", 12, 0, 2, 4, false, true, "", "", ""));
        Ok(Method(dbro, "Close"));

        // Reopen read-write and test DML enforcement + readback (calls #194..#260)
        DatabaseObject db2 = OpenPath(path, readOnly: false);
        Ok(Method(db2, "Execute", "INSERT INTO TDefNum (ID) VALUES (1)", 128));
        Ok(Method(db2, "Execute", "INSERT INTO TDefTxt (ID) VALUES (1)", 128));
        Ok(Method(db2, "Execute", "INSERT INTO TReqZlen (ID, Req, ZlOn, ZlOff, Mem) VALUES (1, 'ok', '', 'x', '')", 128));
        AssertDaoError(
            Method(db2, "Execute", "INSERT INTO TReqZlen (ID, ZlOn, ZlOff) VALUES (2, '', 'x')", 128),
            3314, "DAO.Database", "You must enter a value in the 'TReqZlen.Req' field.", publishesErrorInfo: false);
        AssertDaoError(
            Method(db2, "Execute", "INSERT INTO TReqZlen (ID, Req, ZlOff) VALUES (3, 'ok', '')", 128),
            3315, "DAO.Database", "Field 'TReqZlen.ZlOff' cannot be a zero-length string.", publishesErrorInfo: false);
        Ok(Method(db2, "Close"));

        DatabaseObject dbr = OpenPath(path, readOnly: true);
        SelectRecordsetObject rsNum = OpenSelect(dbr, "SELECT ID, N FROM TDefNum ORDER BY ID", 4);
        Assert.Equal(1, IntValue(Ok(SelectFieldValue(rsNum, "ID"))));
        Assert.Equal(5, IntValue(Ok(SelectFieldValue(rsNum, "N"))));
        Ok(Method(rsNum, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(rsNum, "EOF"))));
        Ok(Method(rsNum, "Close"));

        SelectRecordsetObject rsTxt = OpenSelect(dbr, "SELECT ID, S FROM TDefTxt ORDER BY ID", 4);
        Assert.Equal(1, IntValue(Ok(SelectFieldValue(rsTxt, "ID"))));
        Assert.Equal("abc", TextValue(Ok(SelectFieldValue(rsTxt, "S"))));
        Ok(Method(rsTxt, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(rsTxt, "EOF"))));
        Ok(Method(rsTxt, "Close"));

        SelectRecordsetObject rsReq = OpenSelect(dbr, "SELECT ID, Req, ZlOn, ZlOff, Mem FROM TReqZlen ORDER BY ID", 4);
        Assert.Equal(1, IntValue(Ok(SelectFieldValue(rsReq, "ID"))));
        Assert.Equal("ok", TextValue(Ok(SelectFieldValue(rsReq, "Req"))));
        Assert.Equal("", TextValue(Ok(SelectFieldValue(rsReq, "ZlOn"))));
        Assert.Equal("x", TextValue(Ok(SelectFieldValue(rsReq, "ZlOff"))));
        Assert.Equal("", TextValue(Ok(SelectFieldValue(rsReq, "Mem"))));
        Ok(Method(rsReq, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(rsReq, "EOF"))));
        Ok(Method(rsReq, "Close"));
        Ok(Method(dbr, "Close"));
    }

    [Theory]
    [InlineData(CatEmptyAccdb, ".accdb")]
    [InlineData(CatEmptyMdb, ".mdb")]
    public void Cluster1_DraftFieldAttrsAndOrdPos_MatchesOracleAndRefusesUnmodelledOrdPosAppend(string fixture, string ext)
    {
        // evidence/r-q49-dt2-draftprops/draft-field-attrs-ordpos-accdb (8635fc0a51.a1 calls #8..#148)
        // evidence/r-q49-dt2-draftprops/draft-field-attrs-ordpos-mdb   (b1be569959.a1 calls #8..#148)
        string path = CopyFixture(fixture, ext);
        DatabaseObject db = OpenPath(path, readOnly: false);
        DefinitionCollection tds = Recover<DefinitionCollection>(Ok(Get(db, "TableDefs")));

        // TAttr: ID Long Attributes=16 (AutoIncr), F Long Attributes=1 (FixedField), V Text(10) Attributes=2 (VariableField)
        NewTableDefObject t1 = Recover<NewTableDefObject>(Ok(Method(db, "CreateTableDef", "TAttr")));
        NewFieldsObject t1fs = Recover<NewFieldsObject>(Ok(Get(t1, "Fields")));

        NewFieldObject fId = Recover<NewFieldObject>(Ok(Method(t1, "CreateField", "ID", 4)));
        Assert.Equal(0, IntValue(Ok(Get(fId, "Attributes"))));
        Ok(Put(fId, "Attributes", 16));
        Assert.Equal(16, IntValue(Ok(Get(fId, "Attributes"))));
        Ok(Method(t1fs, "Append", fId));

        NewFieldObject fFixed = Recover<NewFieldObject>(Ok(Method(t1, "CreateField", "F", 4)));
        Assert.Equal(0, IntValue(Ok(Get(fFixed, "Attributes"))));
        Ok(Put(fFixed, "Attributes", 1));
        Assert.Equal(1, IntValue(Ok(Get(fFixed, "Attributes"))));
        Ok(Method(t1fs, "Append", fFixed));

        NewFieldObject fVar = Recover<NewFieldObject>(Ok(Method(t1, "CreateField", "V", 10, 10)));
        Assert.Equal(0, IntValue(Ok(Get(fVar, "Attributes"))));
        Ok(Put(fVar, "Attributes", 2));
        Assert.Equal(2, IntValue(Ok(Get(fVar, "Attributes"))));
        Ok(Method(t1fs, "Append", fVar));

        Ok(Method(tds, "Append", t1));

        // TOrd: draft OrdinalPosition ordering (Wave 88 Item 2; r-q49-dt2-draftprops/draft-field-attrs-ordpos-*)
        NewTableDefObject t2 = Recover<NewTableDefObject>(Ok(Method(db, "CreateTableDef", "TOrd")));
        NewFieldsObject t2fs = Recover<NewFieldsObject>(Ok(Get(t2, "Fields")));
        NewFieldObject fA = Recover<NewFieldObject>(Ok(Method(t2, "CreateField", "A", 4)));
        Assert.Equal((short)0, Int16Value(Ok(Get(fA, "OrdinalPosition"))));
        Ok(Put(fA, "OrdinalPosition", (short)2));
        Assert.Equal((short)2, Int16Value(Ok(Get(fA, "OrdinalPosition"))));
        Ok(Method(t2fs, "Append", fA));

        NewFieldObject fB = Recover<NewFieldObject>(Ok(Method(t2, "CreateField", "B", 10, 10)));
        Ok(Put(fB, "OrdinalPosition", (short)0));
        Assert.Equal((short)0, Int16Value(Ok(Get(fB, "OrdinalPosition"))));
        Ok(Method(t2fs, "Append", fB));

        NewFieldObject fC = Recover<NewFieldObject>(Ok(Method(t2, "CreateField", "C", 4)));
        Ok(Put(fC, "OrdinalPosition", (short)1));
        Assert.Equal((short)1, Int16Value(Ok(Get(fC, "OrdinalPosition"))));
        Ok(Method(t2fs, "Append", fC));

        Ok(Method(tds, "Append", t2));

        // Attached TableDef.Fields.Append with explicit OrdinalPosition remains unrecorded and refused by name.
        DispatchObject attachedAttr = Recover<DispatchObject>(Ok(Get(tds, "Item", "TAttr")));
        DefinitionCollection attachedAttrFields = Recover<DefinitionCollection>(Ok(Get(attachedAttr, "Fields")));
        NewFieldObject attachedOrdField = Recover<NewFieldObject>(Ok(Method(attachedAttr, "CreateField", "Extra", 4)));
        Ok(Put(attachedOrdField, "OrdinalPosition", (short)0));
        AssertNotModelled(Method(attachedAttrFields, "Append", attachedOrdField), "NotModelled.DraftFieldOrdinalPositionAppend");
        Ok(Method(db, "Close"));

        // Verify persisted TAttr & TOrd metadata after reopen.
        DatabaseObject dbro = OpenPath(path, readOnly: true);
        DefinitionCollection tdsr = Recover<DefinitionCollection>(Ok(Get(dbro, "TableDefs")));
        AssertTableFields(tdsr, "TAttr",
            ("ID", 4, 4, 17, 0, false, false, "", "", ""),
            ("F", 4, 4, 1, 1, false, false, "", "", ""),
            ("V", 10, 10, 2, 2, false, false, "", "", ""));
        AssertTableFields(tdsr, "TOrd",
            ("B", 10, 10, 2, 0, false, false, "", "", ""),
            ("C", 4, 4, 1, 1, false, false, "", "", ""),
            ("A", 4, 4, 1, 2, false, false, "", "", ""));
        Ok(Method(dbro, "Close"));
    }

    [Theory]
    [InlineData(CatEmptyAccdb, ".accdb")]
    [InlineData(CatEmptyMdb, ".mdb")]
    public void Cluster1_DraftFieldValRule_MatchesOracleAndRefusesUnmodelledTableValAppend(string fixture, string ext)
    {
        // evidence/r-q49-dt2-draftprops/draft-field-valrule-accdb (a4bc82c96c.a1 calls #8..#215)
        // evidence/r-q49-dt2-draftprops/draft-field-valrule-mdb   (be75ddbb9e.a1 calls #8..#215)
        string path = CopyFixture(fixture, ext);
        DatabaseObject db = OpenPath(path, readOnly: false);
        DefinitionCollection tds = Recover<DefinitionCollection>(Ok(Get(db, "TableDefs")));

        // TFVal: field-level ValidationRule=">0", ValidationText="Qty must be positive"
        NewTableDefObject t1 = Recover<NewTableDefObject>(Ok(Method(db, "CreateTableDef", "TFVal")));
        NewFieldsObject t1fs = Recover<NewFieldsObject>(Ok(Get(t1, "Fields")));
        NewFieldObject fId = Recover<NewFieldObject>(Ok(Method(t1, "CreateField", "ID", 4)));
        Ok(Method(t1fs, "Append", fId));

        NewFieldObject fQty = Recover<NewFieldObject>(Ok(Method(t1, "CreateField", "Qty", 4)));
        Assert.Equal("", TextValue(Ok(Get(fQty, "ValidationRule"))));
        Assert.Equal("", TextValue(Ok(Get(fQty, "ValidationText"))));
        Ok(Put(fQty, "ValidationRule", ">0"));
        Assert.Equal(">0", TextValue(Ok(Get(fQty, "ValidationRule"))));
        Ok(Put(fQty, "ValidationText", "Qty must be positive"));
        Assert.Equal("Qty must be positive", TextValue(Ok(Get(fQty, "ValidationText"))));
        Ok(Method(t1fs, "Append", fQty));
        Ok(Method(tds, "Append", t1));

        // TTVal: draft TableDef ValidationRule/ValidationText append (Wave 88 Item 3; r-q49-dt2-draftprops/draft-field-valrule-*)
        NewTableDefObject t2 = Recover<NewTableDefObject>(Ok(Method(db, "CreateTableDef", "TTVal")));
        Assert.Equal("", TextValue(Ok(Get(t2, "ValidationRule"))));
        Assert.Equal("", TextValue(Ok(Get(t2, "ValidationText"))));
        Ok(Put(t2, "ValidationRule", "[A] < [B]"));
        Assert.Equal("[A] < [B]", TextValue(Ok(Get(t2, "ValidationRule"))));
        Ok(Put(t2, "ValidationText", "A must be less than B"));
        Assert.Equal("A must be less than B", TextValue(Ok(Get(t2, "ValidationText"))));
        NewFieldsObject t2fs = Recover<NewFieldsObject>(Ok(Get(t2, "Fields")));
        Ok(Method(t2fs, "Append", Recover<NewFieldObject>(Ok(Method(t2, "CreateField", "A", 4)))));
        Ok(Method(t2fs, "Append", Recover<NewFieldObject>(Ok(Method(t2, "CreateField", "B", 4)))));
        Ok(Method(tds, "Append", t2));
        Assert.Equal("[A] < [B]", TextValue(Ok(Get(t2, "ValidationRule"))));
        Assert.Equal("A must be less than B", TextValue(Ok(Get(t2, "ValidationText"))));

        // Unrecorded table-level ValidationText without ValidationRule stays refused by name.
        NewTableDefObject tTextOnly = Recover<NewTableDefObject>(Ok(Method(db, "CreateTableDef", "TTextOnly")));
        Ok(Put(tTextOnly, "ValidationText", "orphan table text"));
        NewFieldsObject tTextOnlyFs = Recover<NewFieldsObject>(Ok(Get(tTextOnly, "Fields")));
        Ok(Method(tTextOnlyFs, "Append", Recover<NewFieldObject>(Ok(Method(tTextOnly, "CreateField", "A", 4)))));
        AssertNotModelled(Method(tds, "Append", tTextOnly), "NotModelled.DraftTableDefValidationAppend");
        Ok(Method(db, "Close"));

        // Verify TFVal & TTVal persisted metadata & runtime validation enforcement.
        DatabaseObject dbro = OpenPath(path, readOnly: true);
        DefinitionCollection tdsr = Recover<DefinitionCollection>(Ok(Get(dbro, "TableDefs")));
        AssertTableFields(tdsr, "TFVal",
            ("ID", 4, 4, 1, 0, false, false, "", "", ""),
            ("Qty", 4, 4, 1, 1, false, false, "", ">0", "Qty must be positive"));
        TableDefObject tdr1 = Recover<TableDefObject>(Ok(Get(tdsr, "Item", "TTVal")));
        Assert.Equal("[A] < [B]", TextValue(Ok(Get(tdr1, "ValidationRule"))));
        Assert.Equal("A must be less than B", TextValue(Ok(Get(tdr1, "ValidationText"))));
        Ok(Method(dbro, "Close"));

        DatabaseObject db2 = OpenPath(path, readOnly: false);
        Ok(Method(db2, "Execute", "INSERT INTO TFVal (ID, Qty) VALUES (1, 5)", 128));
        AssertDaoError(
            Method(db2, "Execute", "INSERT INTO TFVal (ID, Qty) VALUES (2, 0)", 128),
            3316, "DAO.Database", "Qty must be positive", publishesErrorInfo: false);
        Ok(Method(db2, "Execute", "INSERT INTO TTVal (A, B) VALUES (1, 5)", 128));
        AssertDaoError(
            Method(db2, "Execute", "INSERT INTO TTVal (A, B) VALUES (5, 1)", 128),
            3316, "DAO.Database", "A must be less than B", publishesErrorInfo: false);
        Ok(Method(db2, "Close"));
    }

    [Theory]
    [InlineData(CatEmptyAccdb, ".accdb")]
    [InlineData(CatEmptyMdb, ".mdb")]
    public void Cluster1_DraftPropsErrorsAndFull_PreAppendMatrix_MatchesOracle(string fixture, string ext)
    {
        // evidence/r-q49-dt2-draftprops/draft-props-errors-accdb (066ec0fdba.a1 calls #8..#129)
        // evidence/r-q49-dt2-draftprops/draft-props-errors-mdb   (b90e3a2104.a1 calls #8..#129)
        // evidence/r-q49-dt2-draftprops/draft-props-full-accdb   (7e25614e36.a1 draft puts)
        string path = CopyFixture(fixture, ext);
        DatabaseObject db = OpenPath(path, readOnly: false);
        DefinitionCollection tds = Recover<DefinitionCollection>(Ok(Get(db, "TableDefs")));

        // DraftRead: draft TableDef default reads (#8..#31)
        NewTableDefObject td0 = Recover<NewTableDefObject>(Ok(Method(db, "CreateTableDef", "DraftRead")));
        Assert.Equal("DraftRead", TextValue(Ok(Get(td0, "Name"))));
        Assert.Equal("", TextValue(Ok(Get(td0, "ValidationRule"))));
        Assert.Equal("", TextValue(Ok(Get(td0, "ValidationText"))));
        Assert.Equal(0, IntValue(Ok(Get(td0, "Attributes"))));
        Assert.Equal("", TextValue(Ok(Get(td0, "Connect"))));
        Assert.Equal("", TextValue(Ok(Get(td0, "SourceTableName"))));
        AssertDaoError(Get(td0, "DateCreated"), 3219, "DAO.TableDef", "Invalid operation.", publishesErrorInfo: false);
        AssertDaoError(Get(td0, "LastUpdated"), 3219, "DAO.TableDef", "Invalid operation.", publishesErrorInfo: false);
        Assert.Equal(0, IntValue(Ok(Get(td0, "RecordCount"))));
        AssertLastEngineError(3219, "DAO.TableDef");
        Assert.True(BoolValue(Ok(Get(td0, "Updatable"))));

        // Draft TableDef CreateProperty / Properties.Append -> 3219 from DAO.Properties (#46..#51)
        PropertiesObject tdProps = Recover<PropertiesObject>(Ok(Get(td0, "Properties")));
        PropertyObject dpTd = Recover<PropertyObject>(Ok(Method(td0, "CreateProperty", "Description", 10, "draft-desc")));
        AssertDaoError(Method(tdProps, "Append", dpTd), 3219, "DAO.Properties", "Invalid operation.", publishesErrorInfo: false);

        // Fresh draft Field default reads (#31..#42)
        NewFieldObject fd0 = Recover<NewFieldObject>(Ok(Method(td0, "CreateField", "C1", 4)));
        Assert.Equal("C1", TextValue(Ok(Get(fd0, "Name"))));
        Assert.Equal((short)4, Int16Value(Ok(Get(fd0, "Type"))));
        Assert.Equal(4, IntValue(Ok(Get(fd0, "Size"))));
        Assert.Equal(0, IntValue(Ok(Get(fd0, "Attributes"))));
        Assert.Equal((short)0, Int16Value(Ok(Get(fd0, "OrdinalPosition"))));
        Assert.False(BoolValue(Ok(Get(fd0, "Required"))));
        Assert.False(BoolValue(Ok(Get(fd0, "AllowZeroLength"))));
        Assert.Equal("", TextValue(Ok(Get(fd0, "DefaultValue"))));
        Assert.Equal("", TextValue(Ok(Get(fd0, "ValidationRule"))));
        Assert.Equal("", TextValue(Ok(Get(fd0, "ValidationText"))));
        Assert.Equal(1024, IntValue(Ok(Get(fd0, "CollatingOrder"))));

        // Draft Field CreateProperty / Properties.Append -> 3219 from DAO.Property (#57..#62)
        PropertiesObject fdProps = Recover<PropertiesObject>(Ok(Get(fd0, "Properties")));
        PropertyObject dpFd = Recover<PropertyObject>(Ok(Method(fd0, "CreateProperty", "Caption", 10, "draft-cap")));
        AssertDaoError(Method(fdProps, "Append", dpFd), 3219, "DAO.Property", "Invalid operation.", publishesErrorInfo: false);

        // CreateField invalid Type / Size matrix (#63..#87)
        AssertDaoError(Method(td0, "CreateField", "B1", -1), 3259, "DAO.Field", "Invalid field data type.", publishesErrorInfo: false);
        AssertDaoError(Method(td0, "CreateField", "B2", "bad"), 3421, "DAO.TableDef", "Data type conversion error.", publishesErrorInfo: false);
        NewFieldObject fb3 = Recover<NewFieldObject>(Ok(Method(td0, "CreateField", "B3", 10, -1)));
        Assert.NotNull(fb3);
        AssertLastEngineError(3421, "DAO.TableDef");
        AssertDaoError(Method(td0, "CreateField", "B4", 10, "bad"), 3421, "DAO.TableDef", "Data type conversion error.", publishesErrorInfo: false);

        // AllowZeroLength=True on Long -> 3219 (#88..#92)
        AssertDaoError(Put(fd0, "AllowZeroLength", true), 3219, "DAO.Field", "Invalid operation.", publishesErrorInfo: false);
        Assert.False(BoolValue(Ok(Get(fd0, "AllowZeroLength"))));

        // Attributes accepts -1 and 9999 verbatim (#93..#102)
        Ok(Put(fd0, "Attributes", -1));
        Assert.Equal(-1, IntValue(Ok(Get(fd0, "Attributes"))));
        Ok(Put(fd0, "Attributes", 9999));
        Assert.Equal(9999, IntValue(Ok(Get(fd0, "Attributes"))));

        // OrdinalPosition = -1 -> 3219 (no IErrorInfo); OrdinalPosition = 32768 (VT_I4 overflow via IDispatch::Invoke) -> 3001 WITH IErrorInfo (#103..#112)
        AssertDaoError(Put(fd0, "OrdinalPosition", (short)-1), 3219, "DAO.Field", "Invalid operation.", publishesErrorInfo: false);
        Assert.Equal((short)0, Int16Value(Ok(Get(fd0, "OrdinalPosition"))));
        AssertInvokePropertyPutDaoError(fd0, "OrdinalPosition", 32768, 3001, "DAO.Field", "Invalid argument.", publishesErrorInfo: true);
        AssertLastEngineError(3001, "DAO.Field");
        Assert.Equal((short)0, Int16Value(Ok(Get(fd0, "OrdinalPosition"))));

        // E_ZlenLong: failed AllowZeroLength=True put does not prevent Append (#115..#129)
        NewTableDefObject etd = Recover<NewTableDefObject>(Ok(Method(db, "CreateTableDef", "E_ZlenLong")));
        NewFieldsObject efs = Recover<NewFieldsObject>(Ok(Get(etd, "Fields")));
        NewFieldObject ef1 = Recover<NewFieldObject>(Ok(Method(etd, "CreateField", "N", 4)));
        AssertDaoError(Put(ef1, "AllowZeroLength", true), 3219, "DAO.Field", "Invalid operation.", publishesErrorInfo: false);
        Ok(Method(efs, "Append", ef1));
        Ok(Method(tds, "Append", etd));
        AssertLastEngineError(3219, "DAO.Field");

        // Unrecorded non-Long/non-Decimal numeric AllowZeroLength=True stays refused by name.
        NewFieldObject fInt = Recover<NewFieldObject>(Ok(Method(td0, "CreateField", "I", 3)));
        AssertNotModelled(Put(fInt, "AllowZeroLength", true), "NotModelled.DraftFieldAllowZeroLengthType");

        // Recorded Text AutoIncr fails DAO 3001 (Wave 88 Item 4; r-q49-dt2-draftprops/draft-props-errors-* call #144);
        // unrecorded non-Text/non-Long/non-GUID AutoIncr (e.g., DbInteger) stays refused cleanly by name.
        NewTableDefObject eAuto = Recover<NewTableDefObject>(Ok(Method(db, "CreateTableDef", "E_AutoText")));
        NewFieldsObject eAutoFs = Recover<NewFieldsObject>(Ok(Get(eAuto, "Fields")));
        NewFieldObject eAutoF = Recover<NewFieldObject>(Ok(Method(eAuto, "CreateField", "S", 10, 10)));
        Ok(Put(eAutoF, "Attributes", 16));
        Ok(Method(eAutoFs, "Append", eAutoF));
        AssertDaoError(Method(tds, "Append", eAuto), 3001, "DAO.TableDef", "Invalid argument.", publishesErrorInfo: false);

        NewTableDefObject eAutoInt = Recover<NewTableDefObject>(Ok(Method(db, "CreateTableDef", "E_AutoInt")));
        NewFieldsObject eAutoIntFs = Recover<NewFieldsObject>(Ok(Get(eAutoInt, "Fields")));
        NewFieldObject eAutoIntF = Recover<NewFieldObject>(Ok(Method(eAutoInt, "CreateField", "N", 3)));
        Ok(Put(eAutoIntF, "Attributes", 16));
        Ok(Method(eAutoIntFs, "Append", eAutoIntF));
        AssertNotModelled(Method(tds, "Append", eAutoInt), "NotModelled.DraftFieldAutoIncrInvalidTypeAppend");

        Ok(Method(db, "Close"));
    }

    // -------------------------------------------------------------------------
    // Cluster 2 — Wave 85 Track 1 Pinpointed CalcDb.Com.Dao Handoffs
    // -------------------------------------------------------------------------

    [Fact]
    public void Cluster2_ParamsDeclaredTypeNames_All39Queries_MatchesOracle()
    {
        // evidence/r-sql-13b/params-declared-type-names (52dc4d76c0.a1 calls #5..#431)
        DatabaseObject db = Open(Sql13bMain, readOnly: true);

        (string TypeClause, short? ParamType, short? FieldType, int? FieldSize)[] cases =
        [
            ("Bit", 1, 1, 1),
            ("Byte", 2, 2, 1),
            ("Short", 3, 3, 2),
            ("Long", 4, 4, 4),
            ("Currency", 5, 5, 8),
            ("IEEESingle", 6, 6, 4),
            ("IEEEDouble", 7, 7, 8),
            ("DateTime", 8, 8, 8),
            ("Text", 10, 10, 0),
            ("Text ( 10 )", 10, 10, 0),
            ("LongText", 12, 12, 4),
            ("LongBinary", 11, 11, 4),
            ("Binary", 9, 9, 0),
            ("Binary ( 4 )", 9, 9, 0),
            ("Guid", 15, 15, 16),
            ("Decimal", null, null, null),
            ("Decimal ( 10, 2 )", null, null, null),
            ("Value", 10, 0, 0),
            ("Integer", 4, 4, 4),
            ("Single", 6, 6, 4),
            ("Double", 7, 7, 8),
            ("Float", 7, 7, 8),
            ("Real", 6, 6, 4),
            ("Memo", null, null, null),
            ("Counter", null, null, null),
            ("Date", 8, 8, 8),
            ("Boolean", null, null, null),
            ("YesNo", 1, 1, 1),
            ("Numeric", 7, 7, 8),
            ("Char", 10, 10, 0),
            ("VarChar ( 5 )", 10, 10, 0),
            ("BigInt", 19, 16, 8),
            ("Variant", null, null, null),
            ("Object", null, null, null),
            ("OLEObject", null, null, null),
            ("TinyInt", null, null, null),
            ("SmallInt", 3, 3, 2),
            ("Int", 4, 4, 4),
            ("Money", 5, 5, 8),
        ];

        bool sawFailure = false;
        foreach ((string typeClause, short? expectedParamType, short? expectedFieldType, int? expectedFieldSize) in cases)
        {
            string sql = $"PARAMETERS pX {typeClause}; SELECT pX AS v FROM ONE;";
            CallResult createResult = Method(db, "CreateQueryDef", "", sql);
            if (expectedParamType is null)
            {
                AssertDaoError(createResult, 3139, "DAO.Database", "Syntax error in PARAMETER clause.", publishesErrorInfo: false);
                sawFailure = true;
                continue;
            }

            QueryDefObject qd = Recover<QueryDefObject>(Ok(createResult));
            if (sawFailure)
            {
                AssertLastEngineError(3139, "DAO.Database");
            }
            else
            {
                Assert.Empty(_engine.Errors);
            }

            DefinitionCollection ps = Recover<DefinitionCollection>(Ok(Get(qd, "Parameters")));
            Assert.Equal((short)1, Int16Value(Ok(Get(ps, "Count"))));
            ParameterObject p = Recover<ParameterObject>(Ok(Get(ps, "Item", 0)));
            Assert.Equal("pX", TextValue(Ok(Get(p, "Name"))));
            Assert.Equal(expectedParamType.Value, Int16Value(Ok(Get(p, "Type"))));
            Assert.Equal((short)1, Int16Value(Ok(Get(p, "Direction"))));

            QueryFieldsObject fs = Recover<QueryFieldsObject>(Ok(Get(qd, "Fields")));
            Assert.Equal((short)1, Int16Value(Ok(Get(fs, "Count"))));
            QueryFieldObject f = Recover<QueryFieldObject>(Ok(Get(fs, "Item", 0)));
            Assert.Equal("v", TextValue(Ok(Get(f, "Name"))));
            Assert.Equal(expectedFieldType!.Value, Int16Value(Ok(Get(f, "Type"))));
            Assert.Equal(expectedFieldSize!.Value, IntValue(Ok(Get(f, "Size"))));
        }
    }

    [Fact]
    public void Cluster2_DemandConversion_And_SubInListNullForms_MidScanWhere3071And3021_MatchesOracle()
    {
        // evidence/r-sql-1/demand-conversion (4541b663f0.a1 dm5 calls #50..#59)
        DatabaseObject dbSql1 = Open(Sql1Accdb, readOnly: true);
        SelectRecordsetObject dm5 = OpenSelect(dbSql1, "SELECT id FROM TX WHERE CLng(t) > 0", 4);

        Assert.False(BoolValue(Ok(Get(dm5, "EOF"))));
        Assert.Equal(1, IntValue(Ok(SelectFieldValue(dm5, "id"))));
        Ok(Method(dm5, "MoveNext"));

        Assert.False(BoolValue(Ok(Get(dm5, "EOF"))));
        Assert.Equal(2, IntValue(Ok(SelectFieldValue(dm5, "id"))));

        // #54[1].3: row 3 fails WHERE CLng(t) > 0 -> DAO 3071 (no IErrorInfo), EOF remains false, Field.Value -> 3021 (with IErrorInfo)
        AssertDaoError(Method(dm5, "MoveNext"), 3071, "DAO.Recordset", DaoErrors.ExpressionTooComplex, publishesErrorInfo: false);
        Assert.False(BoolValue(Ok(Get(dm5, "EOF"))));
        AssertNotModelled(Get(dm5, "BOF"), "NotModelled.QueryRecordsetAfterWhereFailure");
        AssertNotModelled(Get(dm5, "AbsolutePosition"), "NotModelled.QueryRecordsetAfterWhereFailure");
        AssertNotModelled(Method(dm5, "MoveFirst"), "NotModelled.QueryRecordsetAfterWhereFailure");
        AssertDaoError(SelectFieldValue(dm5, "id"), 3021, "DAO.Field", "No current record.", publishesErrorInfo: true);

        // #54[2].3: next MoveNext recovers cleanly to row 4, then row 5, then EOF; DBEngine.Errors keeps 3021.
        Ok(Method(dm5, "MoveNext"));
        Assert.False(BoolValue(Ok(Get(dm5, "EOF"))));
        Assert.Equal(4, IntValue(Ok(SelectFieldValue(dm5, "id"))));
        Ok(Method(dm5, "MoveNext"));
        Assert.False(BoolValue(Ok(Get(dm5, "EOF"))));
        Assert.Equal(5, IntValue(Ok(SelectFieldValue(dm5, "id"))));
        Ok(Method(dm5, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(dm5, "EOF"))));
        Ok(Method(dm5, "Close"));
        AssertLastEngineError(3021, "DAO.Field");

        // evidence/r-sql-13b/sub-in-list-null-forms (267e400a2a.a1 qs5 calls #45..#54)
        DatabaseObject dbSql13b = Open(Sql13bMain, readOnly: true);
        SelectRecordsetObject qs5 = OpenSelect(dbSql13b, "SELECT a FROM JA WHERE a IN (1, '2')", 4);

        Assert.False(BoolValue(Ok(Get(qs5, "EOF"))));
        Assert.Equal(1, IntValue(Ok(SelectFieldValue(qs5, "a"))));

        // #49[0].3 & #49[1]: first type mismatch in IN list -> 3071, EOF=false, Value -> 3021 + IErrorInfo
        AssertDaoError(Method(qs5, "MoveNext"), 3071, "DAO.Recordset", DaoErrors.ExpressionTooComplex, publishesErrorInfo: false);
        Assert.False(BoolValue(Ok(Get(qs5, "EOF"))));
        AssertDaoError(SelectFieldValue(qs5, "a"), 3021, "DAO.Field", "No current record.", publishesErrorInfo: true);

        // #49[1].3 & #49[2]: second consecutive type mismatch -> 3071, EOF=false, Value -> 3021 + IErrorInfo
        AssertDaoError(Method(qs5, "MoveNext"), 3071, "DAO.Recordset", DaoErrors.ExpressionTooComplex, publishesErrorInfo: false);
        Assert.False(BoolValue(Ok(Get(qs5, "EOF"))));
        AssertDaoError(SelectFieldValue(qs5, "a"), 3021, "DAO.Field", "No current record.", publishesErrorInfo: true);

        // #49[2].3 & #49[3]: final MoveNext reaches EOF cleanly; DBEngine.Errors keeps 3021.
        Ok(Method(qs5, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(qs5, "EOF"))));
        Ok(Method(qs5, "Close"));
        AssertLastEngineError(3021, "DAO.Field");
    }

    [Fact]
    public void Cluster2_DistinctRowUpdatable_FullReplay_MatchesOracle()
    {
        // evidence/r-sql-2-3/dr-updatable (f2a07c3654.a1 calls #5..#36)
        DatabaseObject db = Open(Sql23SelAccdb, readOnly: false);

        // #5..#19: DISTINCTROW inner join on keyless A & B projecting only A columns -> Updatable=True; Edit/Update row 0, Delete row 1.
        SelectRecordsetObject ru = OpenSelect(db, "SELECT DISTINCTROW A.Label, A.Hidden FROM A INNER JOIN B ON A.Label = B.Label", 2);
        Assert.True(BoolValue(Ok(Get(ru, "Updatable"))));
        SelectFieldsObject ruf = Recover<SelectFieldsObject>(Ok(Get(ru, "Fields")));
        SelectFieldObject ruh = Recover<SelectFieldObject>(Ok(Get(ruf, "Item", "Hidden")));

        Ok(Method(ru, "Edit"));
        Ok(Put(ruh, "Value", "e"));
        Ok(Method(ru, "Update"));
        Ok(Method(ru, "MoveNext"));
        Ok(Method(ru, "Delete"));
        // Edit on deleted row and AddNew on keyless DISTINCTROW join remain refused by name.
        AssertNotModelled(Method(ru, "Edit"), "NotModelled.QueryRecordsetEditNoCurrentRecord");
        AssertNotModelled(Method(ru, "AddNew"), "NotModelled.QueryRecordsetJoinCardinality");
        Ok(Method(ru, "Close"));
        Assert.Empty(_engine.Errors);

        // #21..#28: plain join and DISTINCT join stay Updatable=False.
        SelectRecordsetObject rp = OpenSelect(db, "SELECT A.Label, A.Hidden FROM A INNER JOIN B ON A.Label = B.Label", 2);
        Assert.False(BoolValue(Ok(Get(rp, "Updatable"))));
        Ok(Method(rp, "Close"));

        SelectRecordsetObject rd2 = OpenSelect(db, "SELECT DISTINCT A.Label, A.Hidden FROM A INNER JOIN B ON A.Label = B.Label", 2);
        Assert.False(BoolValue(Ok(Get(rd2, "Updatable"))));
        Ok(Method(rd2, "Close"));

        // #29..#32: SELECT * FROM A -> 4 rows: ("x","e"), ("x","k"), ("z","h"), (Null,Null)
        SelectRecordsetObject rsA = OpenSelect(db, "SELECT * FROM A", 4);
        AssertRows(rsA,
            ("x", "e"),
            ("x", "k"),
            ("z", "h"),
            (null, null));
        Ok(Method(rsA, "Close"));

        // #33..#36: SELECT * FROM B -> unchanged 2 rows: ("x","b1"), ("x","b2")
        SelectRecordsetObject rsB = OpenSelect(db, "SELECT * FROM B", 4);
        AssertRows(rsB,
            ("x", "b1"),
            ("x", "b2"));
        Ok(Method(rsB, "Close"));
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private string CopyFixture(string sha256, string extension)
    {
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-w87-{Guid.NewGuid():N}{extension}");
        File.WriteAllBytes(path, CalcDb.Evidence.ArtifactStore.ForRepository(DeclarationGenerationTests.Root()).ReadAll(sha256));
        _files.Add(path);
        return path;
    }

    private DatabaseObject Open(string sha256, bool readOnly, string extension = ".accdb")
        => OpenPath(CopyFixture(sha256, extension), readOnly);

    private DatabaseObject OpenPath(string path, bool readOnly)
    {
        DatabaseObject db = Recover<DatabaseObject>(Ok(_engine.DefaultWorkspace.OpenDatabase([Arg(path), Arg(false), Arg(readOnly)])));
        _databases.Add(db);
        return db;
    }

    private SelectRecordsetObject OpenSelect(DatabaseObject db, string sql, int type)
        => Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", sql, type)));

    private CallResult SelectFieldValue(SelectRecordsetObject rs, string name)
    {
        SelectFieldsObject fields = Recover<SelectFieldsObject>(Ok(Get(rs, "Fields")));
        SelectFieldObject field = Recover<SelectFieldObject>(Ok(Get(fields, "Item", name)));
        return Get(field, "Value");
    }

    private void AssertTableFields(
        DefinitionCollection tds,
        string tableName,
        params (string Name, short Type, int Size, int Attrs, short OrdPos, bool Required, bool Azl, string DefaultValue, string ValRule, string ValText)[] expected)
    {
        TableDefObject td = Recover<TableDefObject>(Ok(Get(tds, "Item", tableName)));
        Assert.Equal(tableName, TextValue(Ok(Get(td, "Name"))));
        Assert.Equal("", TextValue(Ok(Get(td, "ValidationRule"))));
        Assert.Equal("", TextValue(Ok(Get(td, "ValidationText"))));
        DefinitionCollection fs = Recover<DefinitionCollection>(Ok(Get(td, "Fields")));
        Assert.Equal((short)expected.Length, Int16Value(Ok(Get(fs, "Count"))));
        for (int i = 0; i < expected.Length; i++)
        {
            DefinitionFieldObject f = Recover<DefinitionFieldObject>(Ok(Get(fs, "Item", i)));
            var e = expected[i];
            Assert.Equal(e.Name, TextValue(Ok(Get(f, "Name"))));
            Assert.Equal(e.Type, Int16Value(Ok(Get(f, "Type"))));
            Assert.Equal(e.Size, IntValue(Ok(Get(f, "Size"))));
            Assert.Equal(e.Attrs, IntValue(Ok(Get(f, "Attributes"))));
            Assert.Equal(e.OrdPos, Int16Value(Ok(Get(f, "OrdinalPosition"))));
            Assert.Equal(e.Required, BoolValue(Ok(Get(f, "Required"))));
            Assert.Equal(e.Azl, BoolValue(Ok(Get(f, "AllowZeroLength"))));
            Assert.Equal(e.DefaultValue, TextValue(Ok(Get(f, "DefaultValue"))));
            Assert.Equal(e.ValRule, TextValue(Ok(Get(f, "ValidationRule"))));
            Assert.Equal(e.ValText, TextValue(Ok(Get(f, "ValidationText"))));
        }
    }

    private void AssertRows(SelectRecordsetObject rs, params (string? Col0, string? Col1)[] expected)
    {
        for (int i = 0; i < expected.Length; i++)
        {
            Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
            SelectFieldsObject flds = Recover<SelectFieldsObject>(Ok(Get(rs, "Fields")));
            Assert.Equal((short)2, Int16Value(Ok(Get(flds, "Count"))));
            SelectFieldObject f0 = Recover<SelectFieldObject>(Ok(Get(flds, "Item", 0)));
            SelectFieldObject f1 = Recover<SelectFieldObject>(Ok(Get(flds, "Item", 1)));
            AssertNullableText(Ok(Get(f0, "Value")), expected[i].Col0);
            AssertNullableText(Ok(Get(f1, "Value")), expected[i].Col1);
            Ok(Method(rs, "MoveNext"));
        }
        Assert.True(BoolValue(Ok(Get(rs, "EOF"))));
    }

    private static void AssertNullableText(CallResult result, string? expected)
    {
        if (expected is null)
        {
            NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
            Assert.Equal(VarType.Null, (VarType)v.Vt);
            result.ReleaseUntaken();
        }
        else
        {
            Assert.Equal(expected, TextValue(result));
        }
    }

    private void AssertInvokePropertyPutDaoError(
        DispatchObject target,
        string member,
        object? value,
        int expectedNumber,
        string expectedSource,
        string expectedDescription,
        bool publishesErrorInfo)
    {
        NativeVariant* argBuf = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        int namedDispId = -3; // DISPID_PROPERTYPUT
        try
        {
            *argBuf = *(NativeVariant*)Arg(value);
            DispParams dp = new()
            {
                Args = (nint)argBuf,
                NamedArgs = (nint)(&namedDispId),
                ArgCount = 1,
                NamedArgCount = 1,
            };
            ExcepInfo excep = default;
            uint argError = uint.MaxValue;
            MemberDecl decl = target.Declaration.Member(member, InvokeKind.PropertyPut);
            int hr = target.Invoke(decl.MemberId, (ushort)InvokeKind.PropertyPut, &dp, null, &excep, &argError);
            try
            {
                Assert.Equal(HResults.DISP_E_EXCEPTION, hr);
                Assert.Equal(unchecked((int)(0x800A0000 | (uint)expectedNumber)), excep.Scode);
                Assert.Equal(expectedSource, Marshal.PtrToStringBSTR(excep.Source));
                Assert.Equal(expectedDescription, Marshal.PtrToStringBSTR(excep.Description));
                int hasInfo = OleAut32GetErrorInfo(0, out nint errorInfo);
                if (publishesErrorInfo)
                {
                    Assert.Equal(0, hasInfo);
                    Assert.NotEqual(0, errorInfo);
                    Marshal.Release(errorInfo);
                }
                else
                {
                    Assert.Equal(1, hasInfo);
                }
            }
            finally
            {
                if (excep.Source != 0)
                {
                    Marshal.FreeBSTR(excep.Source);
                }
                if (excep.Description != 0)
                {
                    Marshal.FreeBSTR(excep.Description);
                }
                if (excep.HelpFile != 0)
                {
                    Marshal.FreeBSTR(excep.HelpFile);
                }
            }
        }
        finally
        {
            NativeMemory.Free(argBuf);
        }
    }

    [DllImport("oleaut32.dll", EntryPoint = "GetErrorInfo")]
    private static extern int OleAut32GetErrorInfo(uint dwReserved, out nint pperrinfo);

    private void AssertLastEngineError(int expectedNumber, string expectedSource)
    {
        IReadOnlyList<Failure> errors = _engine.Errors;
        Assert.Single(errors);
        Assert.Equal(expectedNumber, errors[0].Number);
        Assert.Equal(expectedSource, errors[0].Source);
    }

    private nint Arg(object? value)
    {
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        _cells.Add((nint)v);
        switch (value)
        {
            case null:
                v->Vt = (ushort)VarType.Empty;
                break;
            case DBNull:
                v->Vt = (ushort)VarType.Null;
                break;
            case bool b:
                v->Vt = (ushort)VarType.Bool;
                v->Int64 = b ? -1 : 0;
                break;
            case short s16:
                v->Vt = (ushort)VarType.I2;
                v->Int64 = s16;
                break;
            case int i:
                v->Vt = (ushort)VarType.I4;
                v->Int64 = i;
                break;
            case string s:
                v->Vt = (ushort)VarType.Bstr;
                v->Pointer = Marshal.StringToBSTR(s);
                break;
            case ComObject obj:
                v->Vt = (ushort)VarType.Dispatch;
                v->Pointer = _ptrs[obj];
                break;
            default:
                throw new NotSupportedException(value.GetType().Name);
        }
        return (nint)v;
    }

    private CallResult Call(DispatchObject target, string member, InvokeKind kind, params object?[] args)
    {
        var cells = new nint[args.Length];
        for (int i = 0; i < args.Length; i++)
        {
            cells[i] = Arg(args[i]);
        }
        return target.Run(target.Declaration.Member(member, kind), cells);
    }

    private CallResult Get(DispatchObject target, string member, params object?[] args) => Call(target, member, InvokeKind.PropertyGet, args);

    private CallResult Put(DispatchObject target, string member, params object?[] args) => Call(target, member, InvokeKind.PropertyPut, args);

    private CallResult Method(DispatchObject target, string member, params object?[] args) => Call(target, member, InvokeKind.Method, args);

    private static CallResult Ok(CallResult result)
    {
        Assert.True(result.Failure is null, result.Failure?.Description);
        return result;
    }

    private static void AssertNotModelled(CallResult result, string expectedName)
    {
        Assert.NotNull(result.Failure);
        Assert.Equal(FailureKind.NotModelled, result.Failure!.Kind);
        Assert.StartsWith(expectedName + ":", result.Failure.Description);
    }

    private static void AssertDaoError(CallResult result, int expectedNumber, string expectedSource, string? expectedDescription = null, bool? publishesErrorInfo = null)
    {
        Assert.NotNull(result.Failure);
        Assert.Equal(FailureKind.Dao, result.Failure!.Kind);
        Assert.Equal(expectedNumber, result.Failure.Number);
        Assert.Equal(expectedSource, result.Failure.Source);
        if (expectedDescription is not null)
        {
            Assert.Equal(expectedDescription, result.Failure.Description);
        }
        if (publishesErrorInfo is bool expectedInfo)
        {
            Assert.Equal(expectedInfo, result.Failure.PublishesErrorInfo);
        }
    }

    private static short Int16Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I2, (VarType)v.Vt);
        short value = unchecked((short)v.Int64);
        result.ReleaseUntaken();
        return value;
    }

    private static int IntValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I4, (VarType)v.Vt);
        int value = unchecked((int)v.Int64);
        result.ReleaseUntaken();
        return value;
    }

    private static bool BoolValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bool, (VarType)v.Vt);
        bool value = v.Int64 != 0;
        result.ReleaseUntaken();
        return value;
    }

    private static string TextValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bstr, (VarType)v.Vt);
        string text = Marshal.PtrToStringBSTR(v.Pointer);
        result.ReleaseUntaken();
        return text;
    }

    private T Recover<T>(CallResult result) where T : ComObject
    {
        Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.Dispatch, result.Failure?.Description);
        T obj = ComObject.Recover<T>(result.Scalar.Pointer);
        _held.Add((obj, result.Scalar.Pointer));
        _ptrs[obj] = result.Scalar.Pointer;
        return obj;
    }
}
