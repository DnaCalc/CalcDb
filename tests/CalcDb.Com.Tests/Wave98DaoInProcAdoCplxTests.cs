using System.Runtime.InteropServices;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 98 Track 2 in-process DAO/ADO COM parity tests backed by sealed ACE 16 evidence across
/// <c>evidence/r-dec-read/</c>, <c>evidence/r-fix-expr-sql/</c>, <c>evidence/r-cplx-rebuild/</c>,
/// and <c>evidence/r-fix-cat-txn/</c>.
/// </summary>
public sealed unsafe class Wave98DaoInProcAdoCplxTests : ComManagedTestBase
{
    private const int AdUseServer = 2;
    private const int AdOpenKeyset = 1;
    private const int AdOpenStatic = 3;
    private const int AdLockReadOnly = 1;
    private const int AdLockOptimistic = 3;

    private const int HrMultipleStep = unchecked((int)0x80040E21);
    private const int HrUnspecified = unchecked((int)0x80004005);
    private const int HrInvalidOperation = unchecked((int)0x800A0C93);

    private readonly record struct CurrencyArg(long Scaled10000);

    private CallResult PutCurrency(DispatchObject target, string member, long scaled10000)
    {
        MemberDecl decl = target.Declaration.Member(member, InvokeKind.PropertyPut);
        nint[] cells = new nint[decl.Parameters.Count];
        cells[0] = AllocSpecial(new CurrencyArg(scaled10000));
        return target.Run(decl, cells);
    }

    private readonly List<nint> _specialCells = [];

    private nint AllocSpecial(CurrencyArg cy)
    {
        var cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        _specialCells.Add((nint)cell);
        cell->Vt = (ushort)VarType.Currency;
        cell->Int64 = cy.Scaled10000;
        return (nint)cell;
    }

    public override void Dispose()
    {
        foreach (nint cell in _specialCells)
        {
            NativeMemory.Free((void*)cell);
        }
        base.Dispose();
    }

    private static DecimalValue RawDecimalValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Decimal, (VarType)v.Vt);
        DecimalValue dv = OwnedVariant.ReadDecimal(v);
        result.ReleaseUntaken();
        return dv;
    }

    private static VarType ResultVarType(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        VarType vt = (VarType)v.Vt;
        result.ReleaseUntaken();
        return vt;
    }

    private DispatchObject FieldObj(DispatchObject rs, object key) =>
        Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), key);

    // -------------------------------------------------------------------------
    // Group 1: r-dec-read ADO Decimal Put / Precision-38 Poison / Server Read
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(".accdb", DbVersion120)]
    [InlineData(".mdb", DbVersion40)]
    public void Group1_ado_decimal_put_bstr_cy_overflow_3761_and_poisoned_addnew(string ext, int version)
    {
        // evidence/r-dec-read/accdb-ado-put & evidence/r-dec-read/mdb-ado-put (calls 16-48)
        string path = TempPath(ext);
        DatabaseObject db = CreateDaoDatabase(path, version);
        Ok(Method(db, "Close"));

        AdoConnectionObject cn = OpenAceConnection(path);
        Ok(Method(cn, "Execute", "CREATE TABLE T (ID LONG PRIMARY KEY, D28 DECIMAL(28,0), D18 DECIMAL(18,4))"));
        AdoRecordsetObject rs = CreateAdoRecordset();
        Ok(Put(rs, "CursorLocation", AdUseServer));
        Ok(Method(rs, "Open", "SELECT ID, D28, D18 FROM T ORDER BY ID", cn, AdOpenKeyset, AdLockOptimistic));

        DispatchObject fId = FieldObj(rs, "ID");
        DispatchObject fD28 = FieldObj(rs, "D28");
        DispatchObject fD18 = FieldObj(rs, "D18");

        // Row 1: VT_BSTR into DECIMAL(28,0) and DECIMAL(18,4)
        Ok(Method(rs, "AddNew"));
        Ok(Put(fId, "Value", 1));
        Ok(Put(fD28, "Value", "1234567890123456789012345678"));
        Ok(Put(fD18, "Value", "12345.6789"));
        Ok(Method(rs, "Update"));

        // Row 2: VT_CY into DECIMAL(18,4) and negative 28-digit VT_BSTR into DECIMAL(28,0)
        Ok(Method(rs, "AddNew"));
        Ok(Put(fId, "Value", 2));
        Ok(Put(fD28, "Value", "-9999999999999999999999999999"));
        Ok(PutCurrency(fD18, "Value", 987654321L)); // 98765.4321
        Ok(Method(rs, "Update"));

        // Row 3: 29-digit VT_BSTR overflows DECIMAL(28,0) -> ACE 3761 / 0x80040E21, poisoning AddNew
        Ok(Method(rs, "AddNew"));
        Ok(Put(fId, "Value", 3));
        Failure overflow = Fail(Put(fD28, "Value", "79228162514264337593543950335"));
        Assert.Equal(HrMultipleStep, overflow.Scode);
        Assert.Equal(AceErrorSource, overflow.Source);
        Assert.Equal(5003761, overflow.HelpContext);
        Assert.Equal("The decimal field's precision is too small to accept the numeric you attempted to add.", overflow.Description);

        // First read of poisoned column returns VT_EMPTY (vt=0); subsequent read fails ACE 0x80004005.
        Assert.Equal(VarType.Empty, ResultVarType(Ok(Get(fD28, "Value"))));

        Failure secondRead = Fail(Get(fD28, "Value"));
        Assert.Equal(HrUnspecified, secondRead.Scode);
        Assert.Equal(AceErrorSource, secondRead.Source);
        Assert.Equal(5000000, secondRead.HelpContext);

        // Subsequent write fails Provider 0x80004005; AddNew fails Provider 0x80040E21; Close fails 0x800A0C93.
        Failure putAfterRead = Fail(Put(fD28, "Value", "1"));
        Assert.Equal(HrUnspecified, putAfterRead.Scode);
        Assert.Equal("Provider", putAfterRead.Source);

        Failure addNewWhilePoisoned = Fail(Method(rs, "AddNew"));
        Assert.Equal(HrMultipleStep, addNewWhilePoisoned.Scode);
        Assert.Equal("Provider", addNewWhilePoisoned.Source);

        Failure closeWhilePoisoned = Fail(Method(rs, "Close"));
        Assert.Equal(HrInvalidOperation, closeWhilePoisoned.Scode);

        Ok(Method(rs, "CancelUpdate"));
        Ok(Method(rs, "Close"));

        // Read back committed rows via static cursor.
        AdoRecordsetObject rd = CreateAdoRecordset();
        Ok(Put(rd, "CursorLocation", AdUseServer));
        Ok(Method(rd, "Open", "SELECT ID, D28, D18 FROM T ORDER BY ID", cn, AdOpenStatic, AdLockReadOnly));
        List<Dictionary<string, object?>> rows = ReadAdoRows(rd);
        Assert.Equal(2, rows.Count);
        Assert.Equal(1, rows[0]["ID"]);
        Assert.Equal(DecimalValue.FromDecimal(1234567890123456789012345678m), rows[0]["D28"]);
        Assert.Equal(DecimalValue.FromDecimal(12345.6789m), rows[0]["D18"]);
        Assert.Equal(2, rows[1]["ID"]);
        Assert.Equal(DecimalValue.FromDecimal(-9999999999999999999999999999m), rows[1]["D28"]);
        Assert.Equal(DecimalValue.FromDecimal(98765.4321m), rows[1]["D18"]);
        Ok(Method(rd, "Close"));
    }

    [Theory]
    [InlineData(".accdb", DbVersion120)]
    [InlineData(".mdb", DbVersion40)]
    public void Group1_ado_daofield_precision38_put_poisons_addnew_with_vt_empty_readback(string ext, int version)
    {
        // evidence/r-dec-read/accdb-daofield-ado-put & evidence/r-dec-read/mdb-daofield-ado-put (calls 39-52)
        string path = TempPath(ext);
        DatabaseObject db = CreateDaoDatabase(path, version);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG PRIMARY KEY)", 128));
        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tdfs, "Refresh"));
        DispatchObject td = Item(tdfs, "T");
        DispatchObject fN = Recover<DispatchObject>(Ok(Method(td, "CreateField", "N", 20)));
        Ok(Method(Recover<DispatchObject>(Ok(Get(td, "Fields"))), "Append", fN));
        Ok(Method(db, "Close"));

        AdoConnectionObject cn = OpenAceConnection(path);
        AdoRecordsetObject rs = CreateAdoRecordset();
        Ok(Put(rs, "CursorLocation", AdUseServer));
        Ok(Method(rs, "Open", "SELECT ID, N FROM T", cn, AdOpenKeyset, AdLockOptimistic));

        DispatchObject fId = FieldObj(rs, "ID");
        DispatchObject fColN = FieldObj(rs, "N");

        Ok(Method(rs, "AddNew"));
        Ok(Put(fId, "Value", 1));
        Failure putFail = Fail(Put(fColN, "Value", "123"));
        Assert.Equal(HrMultipleStep, putFail.Scode);
        Assert.Equal("Provider", putFail.Source);

        // Call 44: first read of poisoned Precision=38 column returns VT_EMPTY (vt=0), NOT VT_NULL (vt=1).
        Assert.Equal(VarType.Empty, ResultVarType(Ok(Get(fColN, "Value"))));

        // Subsequent read -> ACE 0x80004005; subsequent put -> Provider 0x80004005; AddNew -> 0x80040E21; Close -> 0x800A0C93.
        Assert.Equal(HrUnspecified, Fail(Get(fColN, "Value")).Scode);
        Assert.Equal(HrUnspecified, Fail(Put(fColN, "Value", "456")).Scode);
        Assert.Equal(HrMultipleStep, Fail(Method(rs, "AddNew")).Scode);
        Assert.Equal(HrInvalidOperation, Fail(Method(rs, "Close")).Scode);

        Ok(Method(rs, "CancelUpdate"));
        Ok(Method(rs, "Close"));
    }

    [Theory]
    [InlineData(".accdb", DbVersion120)]
    [InlineData(".mdb", DbVersion40)]
    public void Group1_ado_server_cursor_reads_daofield_precision38_decimal_bit_layout(string ext, int version)
    {
        // evidence/r-dec-read/{accdb,mdb}-daofield-{dao-put,sql-literal} (calls 115, 204+)
        string path = TempPath(ext);
        DatabaseObject db = CreateDaoDatabase(path, version);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG PRIMARY KEY)", 128));
        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tdfs, "Refresh"));
        DispatchObject td = Item(tdfs, "T");
        DispatchObject tdFields = Recover<DispatchObject>(Ok(Get(td, "Fields")));
        Ok(Method(tdFields, "Append", Recover<DispatchObject>(Ok(Method(td, "CreateField", "N", 20)))));
        Ok(Method(tdFields, "Append", Recover<DispatchObject>(Ok(Method(td, "CreateField", "S", 20)))));

        // Seed rows via SQL literal and DAO VT_DECIMAL (including -0 with sign 0x80).
        Ok(Method(db, "Execute", "INSERT INTO T (ID, N, S) VALUES (1, 0, 12345678901234)", 128));
        Ok(Method(db, "Execute", "INSERT INTO T (ID, N, S) VALUES (2, 4294967296, 18446744073709551621)", 128));
        Ok(Method(db, "Execute", "INSERT INTO T (ID, N, S) VALUES (3, 79228162514264337593543950335, 5)", 128));

        RecordsetObject daoRs = Recover<RecordsetObject>(Ok(Method(db, "OpenRecordset", "T", DbOpenDynaset)));
        Ok(Method(daoRs, "AddNew"));
        Ok(Put(FieldObj(daoRs, "ID"), "Value", 4));
        Ok(Put(FieldObj(daoRs, "N"), "Value", "-4294967296")); // -2^32 drops Mid32=1 -> -0 preserving sign bit 0x80
        Ok(Put(FieldObj(daoRs, "S"), "Value", "-7")); // -7 -> -7 * 2^32
        Ok(Method(daoRs, "Update"));
        Ok(Method(daoRs, "Close"));
        Ok(Method(db, "Close"));

        AdoConnectionObject cn = OpenAceConnection(path);
        AdoRecordsetObject rs = CreateAdoRecordset();
        Ok(Put(rs, "CursorLocation", AdUseServer));
        Ok(Method(rs, "Open", "SELECT ID, N, S FROM T ORDER BY ID", cn, AdOpenStatic, AdLockReadOnly));

        DispatchObject fId = FieldObj(rs, "ID");
        DispatchObject fN = FieldObj(rs, "N");
        DispatchObject fS = FieldObj(rs, "S");

        // Row 1: N=0 -> 0; S=12345678901234 (0xB3A_73CE2FF2) -> 0x73CE2FF2_00000000 = 8344659875992698880
        Assert.Equal(1, Int32Value(Ok(Get(fId, "Value"))));
        DecimalValue r1N = RawDecimalValue(Ok(Get(fN, "Value")));
        DecimalValue r1S = RawDecimalValue(Ok(Get(fS, "Value")));
        Assert.Equal(new DecimalValue(0, false, 0, 0), r1N);
        Assert.Equal(new DecimalValue(0, false, 0, 0x73CE_2FF2_0000_0000UL), r1S);

        // Row 2: N=2^32 (Lo32=0, Mid32=1, Hi32=0) -> 0; S=2^64+5 (Hi32=1, Mid32=0, Lo32=5) -> (Hi32=1, Mid32=5, Lo32=0)
        Ok(Method(rs, "MoveNext"));
        Assert.Equal(2, Int32Value(Ok(Get(fId, "Value"))));
        Assert.Equal(new DecimalValue(0, false, 0, 0), RawDecimalValue(Ok(Get(fN, "Value"))));
        Assert.Equal(new DecimalValue(0, false, 1, 5UL << 32), RawDecimalValue(Ok(Get(fS, "Value"))));

        // Row 3: N=2^96-1 -> 79228162514264337589248983040 (Lo32 zeroed); S=5 -> 5 * 2^32
        Ok(Method(rs, "MoveNext"));
        Assert.Equal(3, Int32Value(Ok(Get(fId, "Value"))));
        Assert.Equal(new DecimalValue(0, false, 0xFFFF_FFFFU, 0xFFFF_FFFF_0000_0000UL), RawDecimalValue(Ok(Get(fN, "Value"))));
        Assert.Equal(new DecimalValue(0, false, 0, 5UL << 32), RawDecimalValue(Ok(Get(fS, "Value"))));

        // Row 4: N=-2^32 drops Mid32 -> -0 preserving sign bit (Negative=true); S=-7 -> -7 * 2^32
        Ok(Method(rs, "MoveNext"));
        Assert.Equal(4, Int32Value(Ok(Get(fId, "Value"))));
        DecimalValue r4N = RawDecimalValue(Ok(Get(fN, "Value")));
        Assert.True(r4N.Negative);
        Assert.Equal(0u, r4N.High32);
        Assert.Equal(0UL, r4N.Low64);
        Assert.Equal(new DecimalValue(0, true, 0, 7UL << 32), RawDecimalValue(Ok(Get(fS, "Value"))));

        Ok(Method(rs, "Close"));
    }

    // -------------------------------------------------------------------------
    // Group 2: r-fix-expr-sql QueryDef Fields.Refresh & Bracketed Parameters
    // -------------------------------------------------------------------------

    [Fact]
    public void Group2_querydef_fields_refresh_sees_alter_table_columns()
    {
        // evidence/r-fix-expr-sql/parameter-lifecycle-no-requery-argument (calls 90-100)
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path, DbVersion120);
        Ok(Method(db, "Execute", "CREATE TABLE One (A LONG)", 128));
        Ok(Method(db, "Execute", "INSERT INTO One VALUES (1)", 128));

        DispatchObject qSaved = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef", "QSaved", "SELECT * FROM One")));
        DispatchObject fieldsBefore = Recover<DispatchObject>(Ok(Get(qSaved, "Fields")));
        Assert.Equal((short)1, Int16Value(Ok(Get(fieldsBefore, "Count"))));

        Ok(Method(db, "Execute", "ALTER TABLE One ADD COLUMN X LONG", 128));
        DispatchObject qdefs = Recover<DispatchObject>(Ok(Get(db, "QueryDefs")));
        Ok(Method(qdefs, "Refresh"));
        DispatchObject qRefreshed = Item(qdefs, "QSaved");
        DispatchObject fieldsAfter = Recover<DispatchObject>(Ok(Get(qRefreshed, "Fields")));
        Ok(Method(fieldsAfter, "Refresh"));
        Assert.Equal((short)2, Int16Value(Ok(Get(fieldsAfter, "Count"))));
        Assert.Equal("A", TextValue(Ok(Get(Item(fieldsAfter, 0), "Name"))));
        Assert.Equal("X", TextValue(Ok(Get(Item(fieldsAfter, 1), "Name"))));
    }

    [Fact]
    public void Group2_querydef_bracketed_parameter_lookup_accepts_bracketed_and_unbracketed_names()
    {
        // evidence/r-fix-expr-sql/parameters-values-set (calls 20-35) & d131660665.a1 (calls 72-74)
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path, DbVersion120);
        Ok(Method(db, "Execute", "CREATE TABLE L (id LONG)", 128));
        Ok(Method(db, "Execute", "INSERT INTO L VALUES (1)", 128));
        Ok(Method(db, "Execute", "INSERT INTO L VALUES (2)", 128));
        Ok(Method(db, "Execute", "INSERT INTO L VALUES (3)", 128));

        DispatchObject qd = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef", "", "SELECT id FROM L WHERE id = [p] OR id = [P] + 1;")));
        DispatchObject parms = Recover<DispatchObject>(Ok(Get(qd, "Parameters")));
        Assert.Equal((short)1, Int16Value(Ok(Get(parms, "Count"))));

        DispatchObject p0 = Item(parms, 0);
        Assert.Equal("[p]", TextValue(Ok(Get(p0, "Name"))));

        // Lookup by exact bracketed name "[p]" and unbracketed name "p" both resolve to the same parameter.
        DispatchObject pBracket = Item(parms, "[p]");
        Ok(Put(pBracket, "Value", 2));
        DispatchObject pPlain = Item(parms, "p");
        Assert.Equal("2", TextValue(Ok(Get(pPlain, "Value"))));

        SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(qd, "OpenRecordset", DbOpenSnapshot)));
        List<int> ids = [];
        while (!BoolValue(Ok(Get(rs, "EOF"))))
        {
            ids.Add(Int32Value(Ok(Get(FieldObj(rs, "id"), "Value"))));
            Ok(Method(rs, "MoveNext"));
        }
        Assert.Equal([2, 3], ids);
        Ok(Method(rs, "Close"));

        // Rebinding a saved QueryDef's SQL to a parameterless query clears AlternateNameLookup (no stale ordinal lookup).
        DispatchObject qdSaved = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef", "QParamRebind", "SELECT id FROM L WHERE id = [p];")));
        DispatchObject savedParms = Recover<DispatchObject>(Ok(Get(qdSaved, "Parameters")));
        Assert.Equal((short)1, Int16Value(Ok(Get(savedParms, "Count"))));
        _ = Item(savedParms, "[p]");
        Ok(Put(qdSaved, "SQL", "SELECT id FROM L;"));
        Assert.Equal((short)0, Int16Value(Ok(Get(savedParms, "Count"))));
        AssertDaoError(Get(savedParms, "Item", "[p]"), 3265);
    }

    // -------------------------------------------------------------------------
    // Group 3: r-cplx-rebuild & r-fix-cat-txn Complex Field / Hold / Edit / Txn
    // -------------------------------------------------------------------------

    [Fact]
    public void Group3_tabledef_complex_field_properties_report_type_18()
    {
        // evidence/r-cplx-rebuild/{read-cx-attach,read-cx-mv-text,read-cx-types} (calls 18[*].15[0,22,23].1)
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path, DbVersion120);
        Ok(Method(db, "Execute", "CREATE TABLE C (ID COUNTER CONSTRAINT PK_C PRIMARY KEY)", 128));
        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tdfs, "Refresh"));
        DispatchObject td = Item(tdfs, "C");
        DispatchObject tdFields = Recover<DispatchObject>(Ok(Get(td, "Fields")));
        Ok(Method(tdFields, "Append", Recover<DispatchObject>(Ok(Method(td, "CreateField", "Att", 101)))));
        Ok(Method(tdFields, "Append", Recover<DispatchObject>(Ok(Method(td, "CreateField", "MvByte", 102)))));
        Ok(Method(tdFields, "Append", Recover<DispatchObject>(Ok(Method(td, "CreateField", "MvLong", 104)))));
        Ok(Method(tdFields, "Append", Recover<DispatchObject>(Ok(Method(td, "CreateField", "MvText", 109, 20)))));

        foreach (string col in new[] { "Att", "MvByte", "MvLong", "MvText" })
        {
            DispatchObject f = Item(tdFields, col);
            DispatchObject props = Recover<DispatchObject>(Ok(Get(f, "Properties")));
            Assert.Equal((short)18, Int16Value(Ok(Get(Item(props, "Value"), "Type"))));
            Assert.Equal((short)18, Int16Value(Ok(Get(Item(props, "Precision"), "Type"))));
            Assert.Equal((short)18, Int16Value(Ok(Get(Item(props, "Scale"), "Type"))));
        }
    }

    [Fact]
    public void Group3_complex_child_parentrecordset_clone_and_release_order_invalidation()
    {
        // evidence/r-cplx-rebuild/{read-cx-mv-text,hold-parent-requery-delete-close,hold-release-orders,hold-surfaces-parent-movement}
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path, DbVersion120);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID COUNTER CONSTRAINT PK_T PRIMARY KEY, Name TEXT(20))", 128));
        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tdfs, "Refresh"));
        DispatchObject td = Item(tdfs, "T");
        Ok(Method(Recover<DispatchObject>(Ok(Get(td, "Fields"))), "Append",
            Recover<DispatchObject>(Ok(Method(td, "CreateField", "Tags", 109, 20)))));

        Ok(Method(db, "Execute", "INSERT INTO T (Name) VALUES ('r1')", 128));
        Ok(Method(db, "Execute", "INSERT INTO T (Name) VALUES ('r2')", 128));

        // Seed r1 with two tags.
        SelectRecordsetObject rsSeed = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM T ORDER BY ID", DbOpenDynaset)));
        Ok(Method(rsSeed, "Edit"));
        DispatchObject chSeed = Recover<DispatchObject>(Ok(Get(FieldObj(rsSeed, "Tags"), "Value")));
        Ok(Method(chSeed, "AddNew"));
        Ok(Put(FieldObj(chSeed, "Value"), "Value", "alpha"));
        Ok(Method(chSeed, "Update"));
        Ok(Method(chSeed, "AddNew"));
        Ok(Put(FieldObj(chSeed, "Value"), "Value", "beta"));
        Ok(Method(chSeed, "Update"));
        Ok(Method(chSeed, "Close"));
        Ok(Method(rsSeed, "Update"));
        Ok(Method(rsSeed, "Close"));

        // Live ParentRecordset + Clone independent cursor + parent MoveNext invalidates both (3219 / 0x800A0C93).
        SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM T ORDER BY ID", DbOpenDynaset)));
        DispatchObject c1 = Recover<DispatchObject>(Ok(Get(FieldObj(rs, "Tags"), "Value")));
        DispatchObject parent = Recover<DispatchObject>(Ok(Get(c1, "ParentRecordset")));
        Assert.Equal("r1", TextValue(Ok(Get(FieldObj(parent, "Name"), "Value"))));

        DispatchObject cl = Recover<DispatchObject>(Ok(Method(c1, "Clone")));
        Assert.Equal("alpha", TextValue(Ok(Get(FieldObj(c1, "Value"), "Value"))));
        Assert.Equal("alpha", TextValue(Ok(Get(FieldObj(cl, "Value"), "Value"))));
        Ok(Method(cl, "MoveNext"));
        Assert.Equal("beta", TextValue(Ok(Get(FieldObj(cl, "Value"), "Value"))));
        Assert.Equal("alpha", TextValue(Ok(Get(FieldObj(c1, "Value"), "Value"))));

        // Direct close on a clone fails 3420 on Fields.
        DispatchObject clDirectClose = Recover<DispatchObject>(Ok(Method(c1, "Clone")));
        Ok(Method(clDirectClose, "Close"));
        AssertDaoError(Get(clDirectClose, "Fields"), 3420);

        // Parent movement invalidates c1 and cl -> ParentRecordset fails 3219 without IErrorInfo.
        Ok(Method(rs, "MoveNext"));
        Failure fParentC1 = Fail(Get(c1, "ParentRecordset"));
        Assert.Equal(HrInvalidOperation, fParentC1.Scode);
        Assert.Equal(3219, fParentC1.Number);
        Assert.False(fParentC1.PublishesErrorInfo);
        Failure fParentCl = Fail(Get(cl, "ParentRecordset"));
        Assert.Equal(HrInvalidOperation, fParentCl.Scode);
        Assert.Equal(3219, fParentCl.Number);
        Ok(Method(rs, "Close"));

        // hold-release-orders: parent Close + db Close -> child.Fields returns S_OK, Fields.Count -> 3420, child.Close -> 3420.
        DatabaseObject db2 = OpenDaoPath(path);
        SelectRecordsetObject rb = Recover<SelectRecordsetObject>(Ok(Method(db2, "OpenRecordset", "SELECT * FROM T ORDER BY ID", DbOpenDynaset)));
        DispatchObject cb = Recover<DispatchObject>(Ok(Get(FieldObj(rb, "Tags"), "Value")));
        Ok(Method(rb, "Close"));
        Ok(Method(db2, "Close"));
        DispatchObject cbFields = Recover<DispatchObject>(Ok(Get(cb, "Fields")));
        AssertDaoError(Get(cbFields, "Count"), 3420);
        AssertDaoError(Method(cb, "Close"), 3420);
    }

    [Fact]
    public void Group3_complex_child_admission_edit_delete_addnew_counter_and_parent_cancel()
    {
        // evidence/r-cplx-rebuild/{edit-child-admission,edit-child-edit-delete,edit-parent-addnew-counter,edit-parent-update-vs-cancel}
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path, DbVersion120);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID COUNTER(100, 1) CONSTRAINT PK_T PRIMARY KEY, Name TEXT(20))", 128));
        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tdfs, "Refresh"));
        DispatchObject td = Item(tdfs, "T");
        Ok(Method(Recover<DispatchObject>(Ok(Get(td, "Fields"))), "Append",
            Recover<DispatchObject>(Ok(Method(td, "CreateField", "Tags", 109, 20)))));

        Ok(Method(db, "Execute", "INSERT INTO T (Name) VALUES ('p1')", 128));

        // 1. edit-child-admission: 300-char (3163), Null, byte[] (3421 w/ IErrorInfo), unmodified AddNew -> all fail 3058 on Update.
        SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM T ORDER BY ID", DbOpenDynaset)));
        Ok(Method(rs, "Edit"));
        DispatchObject c1 = Recover<DispatchObject>(Ok(Get(FieldObj(rs, "Tags"), "Value")));

        Ok(Method(c1, "AddNew"));
        AssertDaoError(Put(FieldObj(c1, "Value"), "Value", new string('x', 300)), 3163);
        AssertDaoError(Method(c1, "Update"), 3058);
        Ok(Method(c1, "CancelUpdate"));

        Ok(Method(c1, "AddNew"));
        Ok(Put(FieldObj(c1, "Value"), "Value", DbNull()));
        AssertDaoError(Method(c1, "Update"), 3058);
        Ok(Method(c1, "CancelUpdate"));

        Ok(Method(c1, "AddNew"));
        Failure fBytes = Fail(Put(FieldObj(c1, "Value"), "Value", new byte[] { 1, 2, 3 }));
        Assert.Equal(3421, fBytes.Number);
        Assert.True(fBytes.PublishesErrorInfo);
        Assert.Equal("DAO.Field", fBytes.Source);
        AssertDaoError(Method(c1, "Update"), 3058);
        Ok(Method(c1, "CancelUpdate"));

        Ok(Method(c1, "AddNew"));
        AssertDaoError(Method(c1, "Update"), 3058);
        Ok(Method(c1, "CancelUpdate"));

        // Seed two valid items ("alpha", "beta") and commit parent.
        Ok(Method(c1, "AddNew"));
        Ok(Put(FieldObj(c1, "Value"), "Value", "alpha"));
        Ok(Method(c1, "Update"));
        Ok(Method(c1, "AddNew"));
        Ok(Put(FieldObj(c1, "Value"), "Value", "beta"));
        Ok(Method(c1, "Update"));
        Ok(Method(c1, "Close"));
        Ok(Method(rs, "Update"));

        // 2. edit-child-edit-delete: Edit+Update preserves slot order; Delete marks deleted slot (BOF=0, EOF=0, Value->3021); Delete works without parent Edit.
        Ok(Method(rs, "Edit"));
        DispatchObject cEdit = Recover<DispatchObject>(Ok(Get(FieldObj(rs, "Tags"), "Value")));
        Ok(Method(cEdit, "Edit"));
        Ok(Put(FieldObj(cEdit, "Value"), "Value", "zzz-changed"));
        Ok(Method(cEdit, "Update"));
        // Stays on slot 0 even though "zzz-changed" sorts after "beta".
        Assert.Equal("zzz-changed", TextValue(Ok(Get(FieldObj(cEdit, "Value"), "Value"))));
        Ok(Method(cEdit, "MoveNext"));
        Assert.Equal("beta", TextValue(Ok(Get(FieldObj(cEdit, "Value"), "Value"))));
        Ok(Method(cEdit, "Delete"));
        Assert.Equal(1, Int32Value(Ok(Get(cEdit, "RecordCount"))));
        Assert.False(BoolValue(Ok(Get(cEdit, "BOF"))));
        Assert.False(BoolValue(Ok(Get(cEdit, "EOF"))));
        AssertDaoError(Get(FieldObj(cEdit, "Value"), "Value"), 3021);
        Ok(Method(cEdit, "Close"));
        Ok(Method(rs, "Update"));

        // Delete without parent Edit succeeds.
        DispatchObject cNoEdit = Recover<DispatchObject>(Ok(Get(FieldObj(rs, "Tags"), "Value")));
        Ok(Method(cNoEdit, "Delete"));
        Assert.Equal(0, Int32Value(Ok(Get(cNoEdit, "RecordCount"))));
        Assert.False(BoolValue(Ok(Get(cNoEdit, "BOF"))));
        Assert.False(BoolValue(Ok(Get(cNoEdit, "EOF"))));
        AssertDaoError(Get(FieldObj(cNoEdit, "Value"), "Value"), 3021);
        Ok(Method(cNoEdit, "Close"));

        // 3. edit-parent-addnew-counter: AddNew+Update on empty child leaves RecordCount=1, BOF=0, EOF=-1; CancelUpdate burns AutoNumber (101).
        Ok(Method(rs, "AddNew"));
        Ok(Put(FieldObj(rs, "Name"), "Value", "canceled"));
        DispatchObject cEmpty = Recover<DispatchObject>(Ok(Get(FieldObj(rs, "Tags"), "Value")));
        Ok(Method(cEmpty, "AddNew"));
        Ok(Put(FieldObj(cEmpty, "Value"), "Value", "n1"));
        Ok(Method(cEmpty, "Update"));
        Assert.Equal(1, Int32Value(Ok(Get(cEmpty, "RecordCount"))));
        Assert.False(BoolValue(Ok(Get(cEmpty, "BOF"))));
        Assert.True(BoolValue(Ok(Get(cEmpty, "EOF"))));
        AssertDaoError(Get(cEmpty, "Bookmark"), 3021);
        AssertDaoError(Get(FieldObj(cEmpty, "Value"), "Value"), 3021);
        Ok(Method(cEmpty, "Close"));
        Ok(Method(rs, "CancelUpdate"));

        // Next committed row gets ID=102 (100 was p1, 101 was burned by CancelUpdate).
        Ok(Method(rs, "AddNew"));
        Ok(Put(FieldObj(rs, "Name"), "Value", "p2"));
        DispatchObject cKeep = Recover<DispatchObject>(Ok(Get(FieldObj(rs, "Tags"), "Value")));
        Ok(Method(cKeep, "AddNew"));
        Ok(Put(FieldObj(cKeep, "Value"), "Value", "seed"));
        Ok(Method(cKeep, "Update"));
        Ok(Method(cKeep, "Close"));
        Ok(Method(rs, "Update"));

        // 4. edit-parent-update-vs-cancel: CancelUpdate undoes single-step and multi-step depth-0 child edits (AddNew, Edit+Delete, AddNew+Delete).
        Ok(Method(rs, "MoveLast"));
        Assert.Equal(102, Int32Value(Ok(Get(FieldObj(rs, "ID"), "Value"))));
        Ok(Method(rs, "Edit"));
        DispatchObject cUndo = Recover<DispatchObject>(Ok(Get(FieldObj(rs, "Tags"), "Value")));
        Ok(Method(cUndo, "AddNew"));
        Ok(Put(FieldObj(cUndo, "Value"), "Value", "should-undo"));
        Ok(Method(cUndo, "Update"));
        // Non-empty child stays on pre-AddNew row ("seed").
        Assert.Equal("seed", TextValue(Ok(Get(FieldObj(cUndo, "Value"), "Value"))));
        // Edit "seed" -> "seed-temp", then delete it; also delete the newly added row; verify Bookmark doesn't inflate RecordCount.
        Ok(Method(cUndo, "Edit"));
        Ok(Put(FieldObj(cUndo, "Value"), "Value", "seed-temp"));
        Ok(Method(cUndo, "Update"));
        Ok(Method(cUndo, "MoveNext"));
        CallResult bmRes = Ok(Get(cUndo, "Bookmark"));
        NativeVariant bmVar = bmRes.HasScalar ? bmRes.Scalar : *bmRes.Value!.Pointer;
        byte[] bmBytes = new Span<byte>(SafeArrays.ElementPointer(bmVar.Pointer, 0), SafeArrays.Shape(bmVar.Pointer)[0].Count).ToArray();
        bmRes.ReleaseUntaken();
        // Move back to slot 0, delete slot 0, then seek to slot 1 via Bookmark: RecordCount stays 1 (not 2).
        Ok(Method(cUndo, "MoveFirst"));
        Ok(Method(cUndo, "Delete"));
        Ok(Put(cUndo, "Bookmark", bmBytes));
        Assert.Equal("should-undo", TextValue(Ok(Get(FieldObj(cUndo, "Value"), "Value"))));
        Assert.Equal(1, Int32Value(Ok(Get(cUndo, "RecordCount"))));
        Ok(Method(cUndo, "Delete"));
        Assert.Equal(0, Int32Value(Ok(Get(cUndo, "RecordCount"))));
        Ok(Method(cUndo, "Close"));
        Ok(Method(rs, "CancelUpdate"));
        Ok(Method(rs, "Close"));

        // Reopen and verify p2 has only "seed" (not "should-undo").
        SelectRecordsetObject rsCheck = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM T WHERE ID = 102", DbOpenDynaset)));
        DispatchObject cCheck = Recover<DispatchObject>(Ok(Get(FieldObj(rsCheck, "Tags"), "Value")));
        Assert.Equal("seed", TextValue(Ok(Get(FieldObj(cCheck, "Value"), "Value"))));
        Ok(Method(cCheck, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(cCheck, "EOF"))));
        Ok(Method(cCheck, "Close"));
        Ok(Method(rsCheck, "Close"));
    }

    [Fact]
    public void Group3_complex_parent_update_aborts_pre_txn_workspace_transactions_while_child_only_and_in_txn_preserve()
    {
        // evidence/r-cplx-rebuild/{edit-workspace-transactions,cx-edit-commit-variant} &
        // evidence/r-fix-cat-txn/{edit-workspace-transactions-with-parent-update,edit-workspace-transactions-child-only}
        string path = TempPath(".accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = CreateDaoDatabase(path, DbVersion120, engine: eng);
        DispatchObject ws = Item(Recover<DispatchObject>(Ok(Get(eng, "Workspaces"))), 0);

        Ok(Method(db, "Execute", "CREATE TABLE T (ID COUNTER CONSTRAINT PK_T PRIMARY KEY, Name TEXT(20))", 128));
        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tdfs, "Refresh"));
        DispatchObject td = Item(tdfs, "T");
        Ok(Method(Recover<DispatchObject>(Ok(Get(td, "Fields"))), "Append",
            Recover<DispatchObject>(Ok(Method(td, "CreateField", "Tags", 109, 20)))));
        Ok(Method(db, "Execute", "INSERT INTO T (Name) VALUES ('p1')", 128));

        // 1. Pre-txn opened parent: BeginTrans -> Edit -> child AddNew+Update -> parent Update aborts workspace txn -> Rollback fails 3034.
        SelectRecordsetObject rsPre = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM T ORDER BY ID", DbOpenDynaset)));
        Ok(Method(ws, "BeginTrans"));
        Ok(Method(rsPre, "Edit"));
        DispatchObject cPre = Recover<DispatchObject>(Ok(Get(FieldObj(rsPre, "Tags"), "Value")));
        Ok(Method(cPre, "AddNew"));
        Ok(Put(FieldObj(cPre, "Value"), "Value", "aborted-tx"));
        Ok(Method(cPre, "Update"));
        Ok(Method(cPre, "Close"));
        Ok(Method(rsPre, "Update"));
        AssertDaoError(Method(ws, "Rollback"), 3034);

        // Nested depth-2 transactions also aborted by pre-txn parent Update with complex child mutation.
        Ok(Method(ws, "BeginTrans"));
        Ok(Method(ws, "BeginTrans"));
        Ok(Method(rsPre, "Edit"));
        DispatchObject cPre2 = Recover<DispatchObject>(Ok(Get(FieldObj(rsPre, "Tags"), "Value")));
        Ok(Method(cPre2, "AddNew"));
        Ok(Put(FieldObj(cPre2, "Value"), "Value", "aborted-nested"));
        Ok(Method(cPre2, "Update"));
        Ok(Method(cPre2, "Close"));
        Ok(Method(rsPre, "Update"));
        AssertDaoError(Method(ws, "Rollback"), 3034);

        // Parent remains usable for normal non-child Edit + Update inside a fresh transaction.
        Ok(Method(ws, "BeginTrans"));
        Ok(Method(rsPre, "Edit"));
        Ok(Put(FieldObj(rsPre, "Name"), "Value", "p1-renamed"));
        Ok(Method(rsPre, "Update"));
        Ok(Method(ws, "CommitTrans"));

        // 2. Child-only inside BeginTrans without parent Update: Rollback succeeds cleanly,
        // and does not leak stale complex-child state into a subsequent normal transaction on the same parent.
        Ok(Method(ws, "BeginTrans"));
        Ok(Method(rsPre, "Edit"));
        DispatchObject cChildOnly = Recover<DispatchObject>(Ok(Get(FieldObj(rsPre, "Tags"), "Value")));
        Ok(Method(cChildOnly, "AddNew"));
        Ok(Put(FieldObj(cChildOnly, "Value"), "Value", "child-only-rb"));
        Ok(Method(cChildOnly, "Update"));
        Ok(Method(cChildOnly, "Close"));
        Ok(Method(ws, "Rollback"));

        Ok(Method(ws, "BeginTrans"));
        Ok(Method(rsPre, "Edit"));
        Ok(Put(FieldObj(rsPre, "Name"), "Value", "p1-renamed"));
        Ok(Method(rsPre, "Update"));
        Ok(Method(ws, "CommitTrans"));
        Ok(Method(rsPre, "Close"));

        // 3. Inside-txn opened parent: BeginTrans -> OpenRecordset -> child edit -> parent Update -> CommitTrans persists.
        Ok(Method(ws, "BeginTrans"));
        SelectRecordsetObject rsIn = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM T ORDER BY ID", DbOpenDynaset)));
        Ok(Method(rsIn, "Edit"));
        DispatchObject cIn = Recover<DispatchObject>(Ok(Get(FieldObj(rsIn, "Tags"), "Value")));
        Ok(Method(cIn, "AddNew"));
        Ok(Put(FieldObj(cIn, "Value"), "Value", "committed-in-tx"));
        Ok(Method(cIn, "Update"));
        Ok(Method(cIn, "Close"));
        Ok(Method(rsIn, "Update"));
        Ok(Method(ws, "CommitTrans"));
        Ok(Method(rsIn, "Close"));

        // Verify persisted state: Name == "p1-renamed" and only "committed-in-tx" exists.
        SelectRecordsetObject rsVerify = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM T ORDER BY ID", DbOpenDynaset)));
        Assert.Equal("p1-renamed", TextValue(Ok(Get(FieldObj(rsVerify, "Name"), "Value"))));
        DispatchObject cVerify = Recover<DispatchObject>(Ok(Get(FieldObj(rsVerify, "Tags"), "Value")));
        List<string> tags = [];
        while (!BoolValue(Ok(Get(cVerify, "EOF"))))
        {
            tags.Add(TextValue(Ok(Get(FieldObj(cVerify, "Value"), "Value"))));
            Ok(Method(cVerify, "MoveNext"));
        }
        Assert.Equal(["committed-in-tx"], tags);
        Ok(Method(cVerify, "Close"));
        Ok(Method(rsVerify, "Close"));
    }
}
