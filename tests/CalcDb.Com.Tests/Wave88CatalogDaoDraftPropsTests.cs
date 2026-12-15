using System.Runtime.InteropServices;

using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 88 Track 2 (<c>W-07/W-08/2mww/R-CAT-1/R-DAO-1</c>) end-to-end DAO COM tests closing all 10
/// <c>r-q49-dt2-draftprops/draft-*</c> ACCDB &amp; MDB cases plus the Wave 86 <c>SelectRecordset</c>
/// <c>UNION ALL</c> <c>3071</c> cursor ordinal follow-up (<c>r-sql-1/union-error-order</c>).
/// </summary>
public sealed unsafe class Wave88CatalogDaoDraftPropsTests : IDisposable
{
    private const string CatEmptyAccdb = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8"; // r-cat-1-accdb-empty.accdb
    private const string CatEmptyMdb = "99da59149c57559b5658a9a08625236a936808d2be0ead100da977bd3716bdb4"; // r-cat-1-mdb-empty.mdb
    private const string Sql1Accdb = "994665d7ae99924b0265535182f532d2f9ebfeb67690b4fa241efcc539f28c65"; // r-sql-1-accdb-main.accdb

    private readonly List<string> _files = [];
    private readonly List<DatabaseObject> _databases = [];
    private readonly List<nint> _cells = [];
    private readonly List<(ComObject Obj, nint Ptr)> _held = [];
    private readonly Dictionary<ComObject, nint> _ptrs = new(ReferenceEqualityComparer.Instance);
    private readonly EngineState _engine = new(new HostBinding(0xDA0_8888, Standalone: true, 0, 0, 0, 0, 0));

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

    [Theory]
    [InlineData(CatEmptyAccdb, ".accdb", 49)]
    [InlineData(CatEmptyMdb, ".mdb", 26)]
    public void Item2_DraftFieldOrdPos_FullSequence_TOrdAndTOrdSame_MatchesOracle(string fixture, string ext, int expectedPages)
    {
        // evidence/r-q49-dt2-draftprops/draft-field-attrs-ordpos-accdb (1fea7c97d8.a1 #8..#166)
        // evidence/r-q49-dt2-draftprops/draft-field-attrs-ordpos-mdb   (533d24c993.a1 #8..#166)
        string path = CopyFixture(fixture, ext);
        DatabaseObject db = OpenPath(path, readOnly: false);
        DefinitionCollection tds = Recover<DefinitionCollection>(Ok(Get(db, "TableDefs")));

        // TAttr
        NewTableDefObject t1 = Recover<NewTableDefObject>(Ok(Method(db, "CreateTableDef", "TAttr")));
        NewFieldsObject t1fs = Recover<NewFieldsObject>(Ok(Get(t1, "Fields")));
        NewFieldObject fId = Recover<NewFieldObject>(Ok(Method(t1, "CreateField", "ID", 4)));
        Ok(Put(fId, "Attributes", 16));
        Ok(Method(t1fs, "Append", fId));
        NewFieldObject fFixed = Recover<NewFieldObject>(Ok(Method(t1, "CreateField", "F", 4)));
        Ok(Put(fFixed, "Attributes", 1));
        Ok(Method(t1fs, "Append", fFixed));
        NewFieldObject fVar = Recover<NewFieldObject>(Ok(Method(t1, "CreateField", "V", 10, 10)));
        Ok(Put(fVar, "Attributes", 2));
        Ok(Method(t1fs, "Append", fVar));
        Ok(Method(tds, "Append", t1));

        // TOrd: A=2, B=0, C=1 -> persisted order B(0), C(1), A(2)
        NewTableDefObject t2 = Recover<NewTableDefObject>(Ok(Method(db, "CreateTableDef", "TOrd")));
        NewFieldsObject t2fs = Recover<NewFieldsObject>(Ok(Get(t2, "Fields")));
        NewFieldObject o1 = Recover<NewFieldObject>(Ok(Method(t2, "CreateField", "A", 4)));
        Ok(Put(o1, "OrdinalPosition", (short)2));
        Ok(Method(t2fs, "Append", o1));
        NewFieldObject o2 = Recover<NewFieldObject>(Ok(Method(t2, "CreateField", "B", 10, 10)));
        Ok(Put(o2, "OrdinalPosition", (short)0));
        Ok(Method(t2fs, "Append", o2));
        NewFieldObject o3 = Recover<NewFieldObject>(Ok(Method(t2, "CreateField", "C", 4)));
        Ok(Put(o3, "OrdinalPosition", (short)1));
        Ok(Method(t2fs, "Append", o3));
        Ok(Method(tds, "Append", t2));

        // Verify held draft fields forward to the right attached columns after Append.
        Assert.Equal("A", TextValue(Ok(Get(o1, "Name"))));
        Assert.Equal((short)2, Int16Value(Ok(Get(o1, "OrdinalPosition"))));
        Assert.Equal("B", TextValue(Ok(Get(o2, "Name"))));
        Assert.Equal((short)0, Int16Value(Ok(Get(o2, "OrdinalPosition"))));
        Assert.Equal("C", TextValue(Ok(Get(o3, "Name"))));
        Assert.Equal((short)1, Int16Value(Ok(Get(o3, "OrdinalPosition"))));

        // TOrdSame: X=5, Y=5, Z(unset) -> persisted X(5), Y(5), Z(6)
        NewTableDefObject t3 = Recover<NewTableDefObject>(Ok(Method(db, "CreateTableDef", "TOrdSame")));
        NewFieldsObject t3fs = Recover<NewFieldsObject>(Ok(Get(t3, "Fields")));
        NewFieldObject s1 = Recover<NewFieldObject>(Ok(Method(t3, "CreateField", "X", 4)));
        Ok(Put(s1, "OrdinalPosition", (short)5));
        Ok(Method(t3fs, "Append", s1));
        NewFieldObject s2 = Recover<NewFieldObject>(Ok(Method(t3, "CreateField", "Y", 4)));
        Ok(Put(s2, "OrdinalPosition", (short)5));
        Ok(Method(t3fs, "Append", s2));
        NewFieldObject s3 = Recover<NewFieldObject>(Ok(Method(t3, "CreateField", "Z", 4)));
        Ok(Method(t3fs, "Append", s3));
        Ok(Method(tds, "Append", t3));
        Ok(Method(db, "Close"));

        Assert.Equal(expectedPages * FormatDescriptor.Jet4Family.PageSize, new FileInfo(path).Length);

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
        AssertTableFields(tdsr, "TOrdSame",
            ("X", 4, 4, 1, 5, false, false, "", "", ""),
            ("Y", 4, 4, 1, 5, false, false, "", "", ""),
            ("Z", 4, 4, 1, 6, false, false, "", "", ""));
        Ok(Method(dbro, "Close"));
    }

    [Theory]
    [InlineData(CatEmptyAccdb, ".accdb", 49)]
    [InlineData(CatEmptyMdb, ".mdb", 26)]
    public void Item3_DraftFieldValRule_AllThreeTablesAndEnforcement_MatchesOracle(string fixture, string ext, int expectedPages)
    {
        // evidence/r-q49-dt2-draftprops/draft-field-valrule-accdb (c9c4c57207.a1 #8..#166)
        // evidence/r-q49-dt2-draftprops/draft-field-valrule-mdb   (50d5bf52d8.a1 #8..#166)
        string path = CopyFixture(fixture, ext);
        DatabaseObject db = OpenPath(path, readOnly: false);
        DefinitionCollection tds = Recover<DefinitionCollection>(Ok(Get(db, "TableDefs")));

        // TFVal
        NewTableDefObject t1 = Recover<NewTableDefObject>(Ok(Method(db, "CreateTableDef", "TFVal")));
        NewFieldsObject t1fs = Recover<NewFieldsObject>(Ok(Get(t1, "Fields")));
        Ok(Method(t1fs, "Append", Recover<NewFieldObject>(Ok(Method(t1, "CreateField", "ID", 4)))));
        NewFieldObject t1f2 = Recover<NewFieldObject>(Ok(Method(t1, "CreateField", "Qty", 4)));
        Ok(Put(t1f2, "ValidationRule", "> 0"));
        Ok(Put(t1f2, "ValidationText", "Qty must be positive"));
        Ok(Method(t1fs, "Append", t1f2));
        Ok(Method(tds, "Append", t1));

        // TTVal
        NewTableDefObject t2 = Recover<NewTableDefObject>(Ok(Method(db, "CreateTableDef", "TTVal")));
        NewFieldsObject t2fs = Recover<NewFieldsObject>(Ok(Get(t2, "Fields")));
        Ok(Method(t2fs, "Append", Recover<NewFieldObject>(Ok(Method(t2, "CreateField", "A", 4)))));
        Ok(Method(t2fs, "Append", Recover<NewFieldObject>(Ok(Method(t2, "CreateField", "B", 4)))));
        Ok(Put(t2, "ValidationRule", "[A] < [B]"));
        Ok(Put(t2, "ValidationText", "A must be less than B"));
        Ok(Method(tds, "Append", t2));
        Assert.Equal("[A] < [B]", TextValue(Ok(Get(t2, "ValidationRule"))));
        Assert.Equal("A must be less than B", TextValue(Ok(Get(t2, "ValidationText"))));

        // TBoth
        NewTableDefObject t3 = Recover<NewTableDefObject>(Ok(Method(db, "CreateTableDef", "TBoth")));
        NewFieldsObject t3fs = Recover<NewFieldsObject>(Ok(Get(t3, "Fields")));
        NewFieldObject t3f1 = Recover<NewFieldObject>(Ok(Method(t3, "CreateField", "A", 4)));
        Ok(Put(t3f1, "ValidationRule", ">= 0"));
        Ok(Put(t3f1, "ValidationText", "A non-negative"));
        Ok(Method(t3fs, "Append", t3f1));
        Ok(Method(t3fs, "Append", Recover<NewFieldObject>(Ok(Method(t3, "CreateField", "B", 4)))));
        Ok(Put(t3, "ValidationRule", "[A] < [B]"));
        Ok(Put(t3, "ValidationText", "A lt B"));
        Ok(Method(tds, "Append", t3));
        Ok(Method(db, "Close"));

        Assert.Equal(expectedPages * FormatDescriptor.Jet4Family.PageSize, new FileInfo(path).Length);

        DatabaseObject dbro = OpenPath(path, readOnly: true);
        DefinitionCollection tdsr = Recover<DefinitionCollection>(Ok(Get(dbro, "TableDefs")));
        AssertTableFields(tdsr, "TFVal",
            ("ID", 4, 4, 1, 0, false, false, "", "", ""),
            ("Qty", 4, 4, 1, 1, false, false, "", "> 0", "Qty must be positive"));
        TableDefObject tdr1 = Recover<TableDefObject>(Ok(Get(tdsr, "Item", "TTVal")));
        Assert.Equal("[A] < [B]", TextValue(Ok(Get(tdr1, "ValidationRule"))));
        Assert.Equal("A must be less than B", TextValue(Ok(Get(tdr1, "ValidationText"))));
        TableDefObject tdr2 = Recover<TableDefObject>(Ok(Get(tdsr, "Item", "TBoth")));
        Assert.Equal("[A] < [B]", TextValue(Ok(Get(tdr2, "ValidationRule"))));
        Assert.Equal("A lt B", TextValue(Ok(Get(tdr2, "ValidationText"))));
        AssertTableFields(tdsr, "TBoth",
            ("A", 4, 4, 1, 0, false, false, "", ">= 0", "A non-negative"),
            ("B", 4, 4, 1, 1, false, false, "", "", ""));
        Ok(Method(dbro, "Close"));

        DatabaseObject db2 = OpenPath(path, readOnly: false);
        Ok(Method(db2, "Execute", "INSERT INTO TFVal VALUES (1, 5)", 128));
        AssertDaoError(Method(db2, "Execute", "INSERT INTO TFVal VALUES (2, 0)", 128), 3316, "DAO.Database", "Qty must be positive");
        Ok(Method(db2, "Execute", "INSERT INTO TTVal VALUES (1, 5)", 128));
        AssertDaoError(Method(db2, "Execute", "INSERT INTO TTVal VALUES (5, 1)", 128), 3316, "DAO.Database", "A must be less than B");
        Ok(Method(db2, "Execute", "INSERT INTO TBoth VALUES (1, 5)", 128));
        AssertDaoError(Method(db2, "Execute", "INSERT INTO TBoth VALUES (-1, 5)", 128), 3316, "DAO.Database", "A non-negative");
        AssertDaoError(Method(db2, "Execute", "INSERT INTO TBoth VALUES (5, 1)", 128), 3316, "DAO.Database", "A lt B");
        Ok(Method(db2, "Close"));
    }

    [Theory]
    [InlineData(CatEmptyAccdb, ".accdb", 45)]
    [InlineData(CatEmptyMdb, ".mdb", 22)]
    public void Item3_DraftPropsFull_All10FieldsAndTableValidation_MatchesOracle(string fixture, string ext, int expectedPages)
    {
        // evidence/r-q49-dt2-draftprops/draft-props-full-accdb (eb52645892.a1 #7..#185)
        // evidence/r-q49-dt2-draftprops/draft-props-full-mdb   (f1f7ca2177.a1 #7..#185)
        string path = CopyFixture(fixture, ext);
        DatabaseObject db = OpenPath(path, readOnly: false);
        DefinitionCollection tds = Recover<DefinitionCollection>(Ok(Get(db, "TableDefs")));

        NewTableDefObject tp = Recover<NewTableDefObject>(Ok(Method(db, "CreateTableDef", "TP")));
        NewFieldsObject tpf = Recover<NewFieldsObject>(Ok(Get(tp, "Fields")));

        NewFieldObject f1 = Recover<NewFieldObject>(Ok(Method(tp, "CreateField", "ID", 4)));
        Ok(Put(f1, "Attributes", 16));
        Ok(Method(tpf, "Append", f1));

        NewFieldObject f2 = Recover<NewFieldObject>(Ok(Method(tp, "CreateField", "TxtDef", 10, 20)));
        Ok(Put(f2, "DefaultValue", "\"abc\""));
        Ok(Method(tpf, "Append", f2));

        NewFieldObject f3 = Recover<NewFieldObject>(Ok(Method(tp, "CreateField", "NumDef", 4)));
        Ok(Put(f3, "DefaultValue", "5"));
        Ok(Method(tpf, "Append", f3));

        NewFieldObject f4 = Recover<NewFieldObject>(Ok(Method(tp, "CreateField", "Req", 10, 10)));
        Ok(Put(f4, "Required", true));
        Ok(Method(tpf, "Append", f4));

        NewFieldObject f5 = Recover<NewFieldObject>(Ok(Method(tp, "CreateField", "ZlOn", 10, 10)));
        Ok(Put(f5, "AllowZeroLength", true));
        Ok(Method(tpf, "Append", f5));

        NewFieldObject f6 = Recover<NewFieldObject>(Ok(Method(tp, "CreateField", "ZlOff", 10, 10)));
        Ok(Put(f6, "AllowZeroLength", false));
        Ok(Method(tpf, "Append", f6));

        NewFieldObject f7 = Recover<NewFieldObject>(Ok(Method(tp, "CreateField", "Qty", 4)));
        Ok(Put(f7, "ValidationRule", "> 0"));
        Ok(Put(f7, "ValidationText", "Qty must be positive"));
        Ok(Method(tpf, "Append", f7));

        NewFieldObject f8 = Recover<NewFieldObject>(Ok(Method(tp, "CreateField", "Memo1", 12)));
        Ok(Put(f8, "AllowZeroLength", true));
        Ok(Method(tpf, "Append", f8));

        NewFieldObject f9 = Recover<NewFieldObject>(Ok(Method(tp, "CreateField", "DateF", 8)));
        Ok(Put(f9, "DefaultValue", "Date()"));
        Ok(Method(tpf, "Append", f9));

        NewFieldObject f10 = Recover<NewFieldObject>(Ok(Method(tp, "CreateField", "BoolF", 1)));
        Ok(Method(tpf, "Append", f10));

        Ok(Put(tp, "ValidationRule", "[Qty] < 1000"));
        Ok(Put(tp, "ValidationText", "Qty too large"));
        Ok(Method(tds, "Append", tp));
        Ok(Method(db, "Close"));

        Assert.Equal(expectedPages * FormatDescriptor.Jet4Family.PageSize, new FileInfo(path).Length);

        DatabaseObject dbro = OpenPath(path, readOnly: true);
        DefinitionCollection tdsr = Recover<DefinitionCollection>(Ok(Get(dbro, "TableDefs")));
        TableDefObject tdr = Recover<TableDefObject>(Ok(Get(tdsr, "Item", "TP")));
        Assert.Equal("[Qty] < 1000", TextValue(Ok(Get(tdr, "ValidationRule"))));
        Assert.Equal("Qty too large", TextValue(Ok(Get(tdr, "ValidationText"))));
        AssertTableFields(tdsr, "TP",
            ("ID", 4, 4, 17, 0, false, false, "", "", ""),
            ("TxtDef", 10, 20, 2, 1, false, false, "\"abc\"", "", ""),
            ("NumDef", 4, 4, 1, 2, false, false, "5", "", ""),
            ("Req", 10, 10, 2, 3, true, false, "", "", ""),
            ("ZlOn", 10, 10, 2, 4, false, true, "", "", ""),
            ("ZlOff", 10, 10, 2, 5, false, false, "", "", ""),
            ("Qty", 4, 4, 1, 6, false, false, "", "> 0", "Qty must be positive"),
            ("Memo1", 12, 0, 2, 7, false, true, "", "", ""),
            ("DateF", 8, 8, 1, 8, false, false, "Date()", "", ""),
            ("BoolF", 1, 1, 1, 9, false, false, "", "", ""));
        Ok(Method(dbro, "Close"));

        DatabaseObject db2 = OpenPath(path, readOnly: false);
        Ok(Method(db2, "Execute", "INSERT INTO TP (Req, ZlOn, ZlOff, Qty, Memo1) VALUES ('ok', '', 'x', 50, '')", 128));
        AssertDaoError(
            Method(db2, "Execute", "INSERT INTO TP (Req, ZlOn, ZlOff, Qty, Memo1) VALUES ('ok', '', 'x', 0, '')", 128),
            3316, "DAO.Database", "Qty must be positive");
        AssertDaoError(
            Method(db2, "Execute", "INSERT INTO TP (Req, ZlOn, ZlOff, Qty, Memo1) VALUES ('ok', '', 'x', 1000, '')", 128),
            3316, "DAO.Database", "Qty too large");
        Ok(Method(db2, "Close"));
    }

    [Theory]
    [InlineData(CatEmptyAccdb, ".accdb", 62)]
    [InlineData(CatEmptyMdb, ".mdb", 39)]
    public void Item4_DraftPropsErrors_All7FailedAppendsAndPageCounts_MatchesOracle(string fixture, string ext, int expectedPages)
    {
        // evidence/r-q49-dt2-draftprops/draft-props-errors-accdb (066ec0fdba.a1 #115..#271)
        // evidence/r-q49-dt2-draftprops/draft-props-errors-mdb   (32b0ac2b30.a1 #115..#271)
        string path = CopyFixture(fixture, ext);
        DatabaseObject db = OpenPath(path, readOnly: false);
        DefinitionCollection tds = Recover<DefinitionCollection>(Ok(Get(db, "TableDefs")));

        // 1. E_ZlenLong succeeds
        NewTableDefObject tZlen = Recover<NewTableDefObject>(Ok(Method(db, "CreateTableDef", "E_ZlenLong")));
        NewFieldsObject tZlenFs = Recover<NewFieldsObject>(Ok(Get(tZlen, "Fields")));
        NewFieldObject fZlen = Recover<NewFieldObject>(Ok(Method(tZlen, "CreateField", "N", 4)));
        AssertDaoError(Put(fZlen, "AllowZeroLength", true), 3219, "DAO.Field", "Invalid operation.");
        Ok(Method(tZlenFs, "Append", fZlen));
        Ok(Method(tds, "Append", tZlen));

        // 2. E_AutoText -> 3001 from DAO.TableDef
        NewTableDefObject tAutoText = Recover<NewTableDefObject>(Ok(Method(db, "CreateTableDef", "E_AutoText")));
        NewFieldsObject tAutoTextFs = Recover<NewFieldsObject>(Ok(Get(tAutoText, "Fields")));
        NewFieldObject fAutoText = Recover<NewFieldObject>(Ok(Method(tAutoText, "CreateField", "S", 10, 10)));
        Ok(Put(fAutoText, "Attributes", 16));
        Ok(Method(tAutoTextFs, "Append", fAutoText));
        AssertDaoError(Method(tds, "Append", tAutoText), 3001, "DAO.TableDef", "Invalid argument.", helpFile: "jeterr40.chm", helpContext: 5003001);

        // 3. E_TwoAuto -> 3090 from DAO.TableDef
        NewTableDefObject tTwoAuto = Recover<NewTableDefObject>(Ok(Method(db, "CreateTableDef", "E_TwoAuto")));
        NewFieldsObject tTwoAutoFs = Recover<NewFieldsObject>(Ok(Get(tTwoAuto, "Fields")));
        NewFieldObject fAuto1 = Recover<NewFieldObject>(Ok(Method(tTwoAuto, "CreateField", "A", 4)));
        Ok(Put(fAuto1, "Attributes", 16));
        Ok(Method(tTwoAutoFs, "Append", fAuto1));
        NewFieldObject fAuto2 = Recover<NewFieldObject>(Ok(Method(tTwoAuto, "CreateField", "B", 4)));
        Ok(Put(fAuto2, "Attributes", 16));
        Ok(Method(tTwoAutoFs, "Append", fAuto2));
        AssertDaoError(Method(tds, "Append", tTwoAuto), 3090, "DAO.TableDef", "Resultant table not allowed to have more than one AutoNumber field.", helpFile: "jeterr40.chm", helpContext: 5003090);

        // 4. E_FValSyn -> 3320 from DAO.Field
        NewTableDefObject tFValSyn = Recover<NewTableDefObject>(Ok(Method(db, "CreateTableDef", "E_FValSyn")));
        NewFieldsObject tFValSynFs = Recover<NewFieldsObject>(Ok(Get(tFValSyn, "Fields")));
        NewFieldObject fFValSyn = Recover<NewFieldObject>(Ok(Method(tFValSyn, "CreateField", "A", 4)));
        Ok(Put(fFValSyn, "ValidationRule", "> > ???"));
        Ok(Method(tFValSynFs, "Append", fFValSyn));
        AssertDaoError(Method(tds, "Append", tFValSyn), 3320, "DAO.Field", "Syntax error (missing operator) in table-level validation expression.", helpFile: "jeterr40.chm", helpContext: 5003320);

        // 5. E_FValCross -> 3783 from DAO.Field with HelpFile=null, HelpContext=-1
        NewTableDefObject tFValCross = Recover<NewTableDefObject>(Ok(Method(db, "CreateTableDef", "E_FValCross")));
        NewFieldsObject tFValCrossFs = Recover<NewFieldsObject>(Ok(Get(tFValCross, "Fields")));
        Ok(Method(tFValCrossFs, "Append", Recover<NewFieldObject>(Ok(Method(tFValCross, "CreateField", "A", 4)))));
        NewFieldObject fFValCrossB = Recover<NewFieldObject>(Ok(Method(tFValCross, "CreateField", "B", 4)));
        Ok(Put(fFValCrossB, "ValidationRule", "[A] > 0"));
        Ok(Method(tFValCrossFs, "Append", fFValCrossB));
        CallResult r3783 = Method(tds, "Append", tFValCross);
        AssertDaoError(r3783, 3783, "DAO.Field", "Invalid SQL syntax - cannot use multiple columns in a column-level CHECK constraint.", helpFile: null, helpContext: -1);

        // 6. E_ValTextOnly -> succeeds
        NewTableDefObject tValText = Recover<NewTableDefObject>(Ok(Method(db, "CreateTableDef", "E_ValTextOnly")));
        NewFieldsObject tValTextFs = Recover<NewFieldsObject>(Ok(Get(tValText, "Fields")));
        NewFieldObject fValText = Recover<NewFieldObject>(Ok(Method(tValText, "CreateField", "A", 4)));
        Ok(Put(fValText, "ValidationText", "orphan text"));
        Ok(Method(tValTextFs, "Append", fValText));
        Ok(Method(tds, "Append", tValText));

        // 7. E_BadDefSyn -> 3320 from DAO.Field
        NewTableDefObject tBadDef = Recover<NewTableDefObject>(Ok(Method(db, "CreateTableDef", "E_BadDefSyn")));
        NewFieldsObject tBadDefFs = Recover<NewFieldsObject>(Ok(Get(tBadDef, "Fields")));
        NewFieldObject fBadDef = Recover<NewFieldObject>(Ok(Method(tBadDef, "CreateField", "A", 4)));
        Ok(Put(fBadDef, "DefaultValue", "1 +"));
        Ok(Method(tBadDefFs, "Append", fBadDef));
        AssertDaoError(Method(tds, "Append", tBadDef), 3320, "DAO.Field", "Syntax error (missing operator) in table-level validation expression.", helpFile: "jeterr40.chm", helpContext: 5003320);

        // 8. E_TdValMiss -> 3799 from DAO.TableDef
        NewTableDefObject tTdValMiss = Recover<NewTableDefObject>(Ok(Method(db, "CreateTableDef", "E_TdValMiss")));
        NewFieldsObject tTdValMissFs = Recover<NewFieldsObject>(Ok(Get(tTdValMiss, "Fields")));
        Ok(Method(tTdValMissFs, "Append", Recover<NewFieldObject>(Ok(Method(tTdValMiss, "CreateField", "A", 4)))));
        Ok(Put(tTdValMiss, "ValidationRule", "[NoSuchCol] > 0"));
        AssertDaoError(Method(tds, "Append", tTdValMiss), 3799, "DAO.TableDef", "Could not find field 'NoSuchCol'.", helpFile: "jeterr40.chm", helpContext: 5003799);

        // 9. E_Text256 -> 3017 from DAO.TableDef
        NewTableDefObject tText256 = Recover<NewTableDefObject>(Ok(Method(db, "CreateTableDef", "E_Text256")));
        NewFieldsObject tText256Fs = Recover<NewFieldsObject>(Ok(Get(tText256, "Fields")));
        Ok(Method(tText256Fs, "Append", Recover<NewFieldObject>(Ok(Method(tText256, "CreateField", "S", 10, 256)))));
        AssertDaoError(Method(tds, "Append", tText256), 3017, "DAO.TableDef", "The size of a field is too long.", helpFile: "jeterr40.chm", helpContext: 5003017);

        Ok(Method(db, "Close"));

        Assert.Equal(expectedPages * FormatDescriptor.Jet4Family.PageSize, new FileInfo(path).Length);

        // Verify ONLY E_ZlenLong and E_ValTextOnly survived in TableDefs.
        DatabaseObject dbro = OpenPath(path, readOnly: true);
        DefinitionCollection tdsr = Recover<DefinitionCollection>(Ok(Get(dbro, "TableDefs")));
        AssertTableFields(tdsr, "E_ZlenLong", ("N", 4, 4, 1, 0, false, false, "", "", ""));
        AssertTableFields(tdsr, "E_ValTextOnly", ("A", 4, 4, 1, 0, false, false, "", "", "orphan text"));
        foreach (string dropped in new[] { "E_AutoText", "E_TwoAuto", "E_FValSyn", "E_FValCross", "E_BadDefSyn", "E_TdValMiss", "E_Text256" })
        {
            AssertDaoError(Get(tdsr, "Item", dropped), 3265, "DAO.TableDefs");
        }
        Ok(Method(dbro, "Close"));
    }

    [Fact]
    public void Item5_SelectRecordset_UnionAllFetchFailure3071_AdvancesSelectOrdinal()
    {
        // evidence/r-sql-1/union-error-order (706a77244a.a1 calls #16..#22):
        // SELECT CLng(t) AS v FROM TX UNION ALL SELECT id FROM L (dbOpenSnapshot = 4) hits a 3071 fetch failure on row 2
        // (MoveNext from row 1 to row 2 fails DAO 3071 while leaving the cursor positioned on row 2, NOT EOF).
        // SelectRecordset._selectOrdinal must advance to 2 on the failing row and stay aligned across rows 3..7
        // (so AbsolutePosition/PercentPosition will not drift once UNION ALL RecordCount is modelled).
        DatabaseObject db = Open(Sql1Accdb, readOnly: true);
        SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT CLng(t) AS v FROM TX UNION ALL SELECT id FROM L", 4)));

        // Row 0: v = 1
        Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
        Assert.Equal(0, rs.CurrentSelectOrdinal);
        Assert.Equal(1, IntValue(Ok(SelectFieldValue(rs, "v"))));

        // Row 1: v = 1
        Ok(Method(rs, "MoveNext"));
        Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
        Assert.Equal(1, rs.CurrentSelectOrdinal);
        Assert.Equal(1, IntValue(Ok(SelectFieldValue(rs, "v"))));

        // Row 2: MoveNext fails 3071; cursor is on row 2 (v = Null, _selectOrdinal = 2)
        AssertDaoError(Method(rs, "MoveNext"), 3071, "DAO.Recordset");
        Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
        Assert.Equal(2, rs.CurrentSelectOrdinal);
        CallResult row2Val = Ok(SelectFieldValue(rs, "v"));
        Assert.Equal(VarType.Null, (VarType)(row2Val.HasScalar ? row2Val.Scalar.Vt : row2Val.Value!.Pointer->Vt));
        row2Val.ReleaseUntaken();

        // Rows 3..7: values [1, 2, 1, 2, 3] at ordinals 3, 4, 5, 6, 7
        int[] expectedRemaining = [1, 2, 1, 2, 3];
        for (int i = 0; i < expectedRemaining.Length; i++)
        {
            Ok(Method(rs, "MoveNext"));
            Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
            Assert.Equal(3 + i, rs.CurrentSelectOrdinal);
            Assert.Equal(expectedRemaining[i], IntValue(Ok(SelectFieldValue(rs, "v"))));
        }

        // MoveNext past row 7 -> EOF
        Ok(Method(rs, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(rs, "EOF"))));
        Assert.Equal(-1, rs.CurrentSelectOrdinal);

        Ok(Method(rs, "Close"));
        Ok(Method(db, "Close"));
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private string CopyFixture(string sha256, string extension)
    {
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-w88-{Guid.NewGuid():N}{extension}");
        File.WriteAllBytes(path, CalcDb.Evidence.ArtifactStore.ForRepository(DeclarationGenerationTests.Root()).ReadAll(sha256));
        _files.Add(path);
        return path;
    }

    private DatabaseObject Open(string sha256, bool readOnly, string extension = ".accdb") =>
        OpenPath(CopyFixture(sha256, extension), readOnly);

    private DatabaseObject OpenPath(string path, bool readOnly)
    {
        DatabaseObject db = Recover<DatabaseObject>(Ok(_engine.DefaultWorkspace.OpenDatabase([Variant(path), Variant(false), Variant(readOnly)])));
        _databases.Add(db);
        return db;
    }

    private void AssertTableFields(
        DefinitionCollection tds,
        string tableName,
        params (string Name, short Type, int Size, int Attrs, short OrdPos, bool Required, bool Azl, string DefaultValue, string ValRule, string ValText)[] expected)
    {
        TableDefObject td = Recover<TableDefObject>(Ok(Get(tds, "Item", tableName)));
        DefinitionCollection fields = Recover<DefinitionCollection>(Ok(Get(td, "Fields")));
        Assert.Equal((short)expected.Length, Int16Value(Ok(Get(fields, "Count"))));
        for (int i = 0; i < expected.Length; i++)
        {
            DefinitionFieldObject f = Recover<DefinitionFieldObject>(Ok(Get(fields, "Item", i)));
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

    private CallResult SelectFieldValue(SelectRecordsetObject rs, string name)
    {
        SelectFieldsObject fields = Recover<SelectFieldsObject>(Ok(Get(rs, "Fields")));
        SelectFieldObject field = Recover<SelectFieldObject>(Ok(Get(fields, "Item", name)));
        return Get(field, "Value");
    }

    private nint Variant(object? value)
    {
        var cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        _cells.Add((nint)cell);
        switch (value)
        {
            case null:
                cell->Vt = (ushort)VarType.Error;
                cell->Int64 = unchecked((int)0x80020004);
                break;
            case string s:
                cell->Vt = (ushort)VarType.Bstr;
                cell->Pointer = Marshal.StringToBSTR(s);
                break;
            case bool b:
                cell->Vt = (ushort)VarType.Bool;
                cell->Int64 = b ? -1 : 0;
                break;
            case short s:
                cell->Vt = (ushort)VarType.I2;
                cell->Int64 = s;
                break;
            case int i:
                cell->Vt = (ushort)VarType.I4;
                cell->Int64 = i;
                break;
            case ComObject obj:
                cell->Vt = (ushort)VarType.Dispatch;
                cell->Pointer = _ptrs[obj];
                break;
            default:
                throw new NotSupportedException(value.GetType().Name);
        }
        return (nint)cell;
    }

    private CallResult Call(DispatchObject target, string member, InvokeKind kind, params object?[] args)
    {
        nint[] cells = new nint[args.Length];
        for (int i = 0; i < args.Length; i++)
        {
            cells[i] = Variant(args[i]);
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

    private static void AssertDaoError(
        CallResult result,
        int expectedNumber,
        string expectedSource,
        string? expectedDescription = null,
        string? helpFile = "jeterr40.chm",
        int? helpContext = null)
    {
        Assert.NotNull(result.Failure);
        Assert.Equal(FailureKind.Dao, result.Failure!.Kind);
        Assert.Equal(expectedNumber, result.Failure.Number);
        Assert.Equal(expectedSource, result.Failure.Source);
        Assert.False(result.Failure.PublishesErrorInfo);
        if (expectedDescription is not null)
        {
            Assert.Equal(expectedDescription, result.Failure.Description);
        }
        if (helpContext is int expectedCtx)
        {
            Assert.Equal(helpFile, result.Failure.HelpFile);
            Assert.Equal(expectedCtx, result.Failure.HelpContext);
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

    private static float SingleValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.R4, (VarType)v.Vt);
        float value = BitConverter.Int32BitsToSingle(unchecked((int)v.Int64));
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
