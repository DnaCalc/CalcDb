using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 137 Track 1 managed COM (DAO + ADO) parity tests replaying every call of
/// <c>evidence/r-q81-ready-gate/chained-calc-column-and-zero-len-ole-accdb</c> (<c>0ed0144840.a1</c>,
/// <c>BUG-HRV-094</c> + <c>BUG-HRV-097</c>):
/// <list type="bullet">
/// <item>Part A: 2-deep (<c>AllNames</c> referencing <c>[LastFirst]</c>) and 3-deep (<c>Summary</c> referencing
/// <c>[AllNames]</c>) chained calculated Text/Memo columns via attached <c>TableDef.Fields.Append</c>, self-reference
/// refusal with DAO <c>3866</c> (<c>0x800A0F1A</c>), <c>INSERT</c> evaluation, and <c>UPDATE</c> cascade recompute
/// across <c>dbOpenTable</c> and <c>SELECT</c>.</item>
/// <item>Part B: <c>Bins (ID LONG PK, BinCol BINARY(4), OleCol LONGBINARY)</c> with <c>Null</c>, 0-length
/// <c>VT_ARRAY|VT_UI1</c>, and 3-byte writes via DAO <c>AddNew</c>/<c>Update</c>, verifying <c>VT_NULL</c> readback,
/// <c>FieldSize</c> (<c>0</c>/<c>3</c> on <c>OleCol</c>, <c>3259</c> on <c>ID</c>/<c>BinCol</c>), and ADO
/// <c>Type</c>/<c>DefinedSize</c>/<c>ActualSize</c>/<c>Value</c>.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave137ComChainedCalcAndZeroLenOleTests : ComManagedTestBase
{
    [Fact]
    public void R_q81_chained_calc_column_and_zero_len_ole_accdb_full_replay()
    {
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path);

        // --- Part A: chained calculated columns (0ed0144840.a1 calls 4..41) ---
        Ok(Method(db, "Execute", "CREATE TABLE People (ID COUNTER CONSTRAINT PK_People PRIMARY KEY, FirstName TEXT(30), LastName TEXT(30))", 128));

        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tds, "Refresh"));
        DispatchObject td = Item(tds, "People");
        DispatchObject tdf = Recover<DispatchObject>(Ok(Get(td, "Fields")));

        DispatchObject f1 = Recover<DispatchObject>(Ok(Method(td, "CreateField", "LastFirst", 10, 100)));
        Ok(Put(f1, "Expression", "[LastName] & ', ' & [FirstName]"));
        Ok(Method(tdf, "Append", f1));

        DispatchObject f2 = Recover<DispatchObject>(Ok(Method(td, "CreateField", "AllNames", 12)));
        Ok(Put(f2, "Expression", "[LastName] & ', ' & [FirstName] & '=' & [LastFirst]"));
        Ok(Method(tdf, "Append", f2));

        DispatchObject f3 = Recover<DispatchObject>(Ok(Method(td, "CreateField", "Summary", 12)));
        Ok(Put(f3, "Expression", "'Summary: ' & [AllNames]"));
        Ok(Method(tdf, "Append", f3));

        // Call 23: self-referencing BadSelf fails DAO 3866 (0x800A0F1A, DAO.TableDef).
        DispatchObject fBad = Recover<DispatchObject>(Ok(Method(td, "CreateField", "BadSelf", 10, 50)));
        Ok(Put(fBad, "Expression", "[BadSelf] & 'x'"));
        Failure selfFail = Fail(Method(tdf, "Append", fBad));
        Assert.Equal(FailureKind.Dao, selfFail.Kind);
        Assert.Equal(3866, selfFail.Number);
        Assert.Equal(unchecked((int)0x800A0F1A), selfFail.Scode);
        Assert.Equal("DAO.TableDef", selfFail.Source);
        Assert.Equal("The expression cannot be saved because it refers to itself.", selfFail.Description);
        Assert.Null(selfFail.HelpFile);
        Assert.Equal(-1, selfFail.HelpContext);

        // Calls 28..29: INSERT two rows.
        Ok(Method(db, "Execute", "INSERT INTO People (FirstName, LastName) VALUES ('Ada', 'Lovelace')", 128));
        Ok(Method(db, "Execute", "INSERT INTO People (FirstName, LastName) VALUES ('Alan', 'Turing')", 128));

        // Calls 30..32: dbOpenTable readback before UPDATE.
        DispatchObject rp1 = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "People", DbOpenTable)));
        AssertPeopleRow(rp1, checkTypes: true, 1, "Ada", "Lovelace", "Lovelace, Ada", "Lovelace, Ada=Lovelace, Ada", "Summary: Lovelace, Ada=Lovelace, Ada");
        Ok(Method(rp1, "MoveNext"));
        AssertPeopleRow(rp1, checkTypes: true, 2, "Alan", "Turing", "Turing, Alan", "Turing, Alan=Turing, Alan", "Summary: Turing, Alan=Turing, Alan");
        Ok(Method(rp1, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(rp1, "EOF"))));
        Ok(Method(rp1, "Close"));

        // Call 34: UPDATE FirstName = 'Augusta' WHERE ID = 1.
        Ok(Method(db, "Execute", "UPDATE People SET FirstName = 'Augusta' WHERE ID = 1", 128));

        // Calls 35..37: dbOpenTable readback after UPDATE (cascade recompute across all 3 levels).
        DispatchObject rp2 = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "People", DbOpenTable)));
        AssertPeopleRow(rp2, checkTypes: false, 1, "Augusta", "Lovelace", "Lovelace, Augusta", "Lovelace, Augusta=Lovelace, Augusta", "Summary: Lovelace, Augusta=Lovelace, Augusta");
        Ok(Method(rp2, "MoveNext"));
        AssertPeopleRow(rp2, checkTypes: false, 2, "Alan", "Turing", "Turing, Alan", "Turing, Alan=Turing, Alan", "Summary: Turing, Alan=Turing, Alan");
        Ok(Method(rp2, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(rp2, "EOF"))));
        Ok(Method(rp2, "Close"));

        // Calls 39..41: SELECT snapshot readback.
        DispatchObject rp3 = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, LastFirst, AllNames, Summary FROM People ORDER BY ID", DbOpenSnapshot)));
        AssertPeopleSelectRow(rp3, 1, "Lovelace, Augusta", "Lovelace, Augusta=Lovelace, Augusta", "Summary: Lovelace, Augusta=Lovelace, Augusta");
        Ok(Method(rp3, "MoveNext"));
        AssertPeopleSelectRow(rp3, 2, "Turing, Alan", "Turing, Alan=Turing, Alan", "Summary: Turing, Alan=Turing, Alan");
        Ok(Method(rp3, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(rp3, "EOF"))));
        Ok(Method(rp3, "Close"));

        // --- Part B: Bins BINARY(4) & LONGBINARY 0-length VT_ARRAY|VT_UI1 (0ed0144840.a1 calls 43..103) ---
        Ok(Method(db, "Execute", "CREATE TABLE Bins (ID LONG CONSTRAINT PK_Bins PRIMARY KEY, BinCol BINARY(4), OleCol LONGBINARY)", 128));
        DispatchObject rb = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "Bins", DbOpenTable)));
        DispatchObject rbf = Recover<DispatchObject>(Ok(Get(rb, "Fields")));
        DispatchObject bid = Item(rbf, "ID");
        DispatchObject bbin = Item(rbf, "BinCol");
        DispatchObject bole = Item(rbf, "OleCol");

        // Row 1: Null, Null.
        Ok(Method(rb, "AddNew"));
        Ok(Put(bid, "Value", 1));
        Ok(Put(bbin, "Value", DbNull()));
        Ok(Put(bole, "Value", DbNull()));
        Ok(Method(rb, "Update"));

        // Row 2: 0-length VT_ARRAY|VT_UI1 on both BinCol and OleCol.
        Ok(Method(rb, "AddNew"));
        Ok(Put(bid, "Value", 2));
        Ok(Put(bbin, "Value", Array.Empty<byte>()));
        Ok(Put(bole, "Value", Array.Empty<byte>()));
        Ok(Method(rb, "Update"));

        // Row 3: 3-byte arrays on both BinCol (right-zero-padded to 4) and OleCol (kept at 3).
        Ok(Method(rb, "AddNew"));
        Ok(Put(bid, "Value", 3));
        Ok(Put(bbin, "Value", new byte[] { 0x01, 0x02, 0x03 }));
        Ok(Put(bole, "Value", new byte[] { 0x0A, 0x14, 0x1E }));
        Ok(Method(rb, "Update"));

        Ok(Method(rb, "Close"));
        Ok(Method(db, "Close"));

        // Calls 76..85: Re-open read-only with DAO and verify dbOpenTable and SELECT snapshot.
        DatabaseObject dbr = OpenDaoPath(path, exclusive: false, readOnly: true);

        DispatchObject rb1 = Recover<DispatchObject>(Ok(Method(dbr, "OpenRecordset", "Bins", DbOpenTable)));
        AssertDaoBinsRows(rb1);
        Ok(Method(rb1, "Close"));

        DispatchObject rb2 = Recover<DispatchObject>(Ok(Method(dbr, "OpenRecordset", "SELECT ID, BinCol, OleCol FROM Bins ORDER BY ID", DbOpenSnapshot)));
        AssertDaoBinsRows(rb2);
        Ok(Method(rb2, "Close"));
        Ok(Method(dbr, "Close"));

        // Calls 88..103: Re-open with ADO (CursorLocation=2, Open(sql, cn, 1, 1, 1)) and verify metadata + values.
        AdoConnectionObject cn = OpenAceConnection(path);
        AdoRecordsetObject ars = CreateAdoRecordset();
        Ok(Put(ars, "CursorLocation", 2));
        Ok(Method(ars, "Open", "SELECT ID, BinCol, OleCol FROM Bins ORDER BY ID", cn, 1, 1, 1));

        for (int expectedId = 1; expectedId <= 3; expectedId++)
        {
            Assert.False(BoolValue(Ok(Get(ars, "EOF"))));
            DispatchObject afs = Recover<DispatchObject>(Ok(Get(ars, "Fields")));
            Assert.Equal(3, Int32Value(Ok(Get(afs, "Count"))));

            DispatchObject fId = Item(afs, 0);
            Assert.Equal("ID", TextValue(Ok(Get(fId, "Name"))));
            Assert.Equal(3, Int32Value(Ok(Get(fId, "Type"))));
            Assert.Equal(4, Int32Value(Ok(Get(fId, "DefinedSize"))));
            Assert.Equal(4, Int32Value(Ok(Get(fId, "ActualSize"))));
            Assert.Equal(expectedId, Int32Value(Ok(Get(fId, "Value"))));

            DispatchObject fBin = Item(afs, 1);
            Assert.Equal("BinCol", TextValue(Ok(Get(fBin, "Name"))));
            Assert.Equal(204, Int32Value(Ok(Get(fBin, "Type"))));
            Assert.Equal(4, Int32Value(Ok(Get(fBin, "DefinedSize"))));

            DispatchObject fOle = Item(afs, 2);
            Assert.Equal("OleCol", TextValue(Ok(Get(fOle, "Name"))));
            Assert.Equal(205, Int32Value(Ok(Get(fOle, "Type"))));
            Assert.Equal(1073741823, Int32Value(Ok(Get(fOle, "DefinedSize"))));

            if (expectedId <= 2)
            {
                Assert.Equal(0, Int32Value(Ok(Get(fBin, "ActualSize"))));
                Assert.True(IsNullValue(Ok(Get(fBin, "Value"))));
                Assert.Equal(0, Int32Value(Ok(Get(fOle, "ActualSize"))));
                Assert.True(IsNullValue(Ok(Get(fOle, "Value"))));
            }
            else
            {
                Assert.Equal(4, Int32Value(Ok(Get(fBin, "ActualSize"))));
                Assert.Equal(new byte[] { 0x01, 0x02, 0x03, 0x00 }, Assert.IsType<byte[]>(VariantScalar(Ok(Get(fBin, "Value")))));
                Assert.Equal(3, Int32Value(Ok(Get(fOle, "ActualSize"))));
                Assert.Equal(new byte[] { 0x0A, 0x14, 0x1E }, Assert.IsType<byte[]>(VariantScalar(Ok(Get(fOle, "Value")))));
            }
            Ok(Method(ars, "MoveNext"));
        }
        Assert.True(BoolValue(Ok(Get(ars, "EOF"))));
        Ok(Method(ars, "Close"));
        Ok(Method(cn, "Close"));
    }

    [Fact]
    public void Dao_edit_and_addnew_recompute_chained_calculated_columns_live_and_persisted()
    {
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE People (ID COUNTER CONSTRAINT PK_People PRIMARY KEY, FirstName TEXT(30), LastName TEXT(30))", 128));

        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tds, "Refresh"));
        DispatchObject td = Item(tds, "People");
        DispatchObject tdf = Recover<DispatchObject>(Ok(Get(td, "Fields")));

        DispatchObject f1 = Recover<DispatchObject>(Ok(Method(td, "CreateField", "LastFirst", 10, 100)));
        Ok(Put(f1, "Expression", "[LastName] & ', ' & [FirstName]"));
        Ok(Method(tdf, "Append", f1));

        DispatchObject f2 = Recover<DispatchObject>(Ok(Method(td, "CreateField", "AllNames", 12)));
        Ok(Put(f2, "Expression", "[LastName] & ', ' & [FirstName] & '=' & [LastFirst]"));
        Ok(Method(tdf, "Append", f2));

        DispatchObject f3 = Recover<DispatchObject>(Ok(Method(td, "CreateField", "Summary", 12)));
        Ok(Put(f3, "Expression", "'Summary: ' & [AllNames]"));
        Ok(Method(tdf, "Append", f3));

        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "People", DbOpenTable)));
        DispatchObject fs = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        Ok(Method(rs, "AddNew"));
        Ok(Put(Item(fs, "FirstName"), "Value", "Grace"));
        Ok(Put(Item(fs, "LastName"), "Value", "Hopper"));
        Assert.Equal("Hopper, Grace", TextValue(Ok(Get(Item(fs, "LastFirst"), "Value"))));
        Assert.Equal("Hopper, Grace=Hopper, Grace", TextValue(Ok(Get(Item(fs, "AllNames"), "Value"))));
        Assert.Equal("Summary: Hopper, Grace=Hopper, Grace", TextValue(Ok(Get(Item(fs, "Summary"), "Value"))));
        Ok(Method(rs, "Update"));
        Ok(Method(rs, "Close"));

        DispatchObject rsEdit = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "People", DbOpenTable)));
        DispatchObject fsEdit = Recover<DispatchObject>(Ok(Get(rsEdit, "Fields")));
        Ok(Method(rsEdit, "MoveFirst"));
        Ok(Method(rsEdit, "Edit"));
        Ok(Put(Item(fsEdit, "FirstName"), "Value", "Rear Admiral Grace"));
        Assert.Equal("Hopper, Rear Admiral Grace", TextValue(Ok(Get(Item(fsEdit, "LastFirst"), "Value"))));
        Assert.Equal("Hopper, Rear Admiral Grace=Hopper, Rear Admiral Grace", TextValue(Ok(Get(Item(fsEdit, "AllNames"), "Value"))));
        Assert.Equal("Summary: Hopper, Rear Admiral Grace=Hopper, Rear Admiral Grace", TextValue(Ok(Get(Item(fsEdit, "Summary"), "Value"))));
        Ok(Method(rsEdit, "Update"));

        Ok(Method(rsEdit, "MoveFirst"));
        Assert.Equal("Summary: Hopper, Rear Admiral Grace=Hopper, Rear Admiral Grace", TextValue(Ok(Get(Item(fsEdit, "Summary"), "Value"))));
        Ok(Method(rsEdit, "Close"));

        // Dropping FirstName breaks LastFirst and propagates InvalidExpression to AllNames and Summary:
        // SELECT ID, Summary fails DAO 3883 while SELECT ID, LastName still succeeds.
        Ok(Method(db, "Execute", "ALTER TABLE People DROP COLUMN FirstName", 128));
        Failure brokenSummary = Fail(Method(db, "OpenRecordset", "SELECT ID, Summary FROM People ORDER BY ID", DbOpenSnapshot));
        Assert.Equal(FailureKind.Dao, brokenSummary.Kind);
        Assert.Equal(3883, brokenSummary.Number);
        Assert.Equal("This calculated column contains an invalid expression.", brokenSummary.Description);

        DispatchObject okBase = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, LastName FROM People ORDER BY ID", DbOpenSnapshot)));
        Assert.Equal("Hopper", TextValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(okBase, "Fields"))), "LastName"), "Value"))));
        Ok(Method(okBase, "Close"));
        Ok(Method(db, "Close"));
    }

    private void AssertPeopleRow(
        DispatchObject rs,
        bool checkTypes,
        int expectedId,
        string expectedFirst,
        string expectedLast,
        string expectedLastFirst,
        string expectedAllNames,
        string expectedSummary)
    {
        Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
        DispatchObject fs = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        Assert.Equal((short)6, Int16Value(Ok(Get(fs, "Count"))));

        (string Name, short Type, object Value)[] expected =
        [
            ("ID", 4, expectedId),
            ("FirstName", 10, expectedFirst),
            ("LastName", 10, expectedLast),
            ("LastFirst", 10, expectedLastFirst),
            ("AllNames", 12, expectedAllNames),
            ("Summary", 12, expectedSummary),
        ];
        for (int i = 0; i < expected.Length; i++)
        {
            DispatchObject f = Item(fs, i);
            Assert.Equal(expected[i].Name, TextValue(Ok(Get(f, "Name"))));
            if (checkTypes)
            {
                Assert.Equal(expected[i].Type, Int16Value(Ok(Get(f, "Type"))));
            }
            Assert.Equal(expected[i].Value, VariantScalar(Ok(Get(f, "Value"))));
        }
    }

    private void AssertPeopleSelectRow(
        DispatchObject rs,
        int expectedId,
        string expectedLastFirst,
        string expectedAllNames,
        string expectedSummary)
    {
        Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
        DispatchObject fs = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        Assert.Equal((short)4, Int16Value(Ok(Get(fs, "Count"))));

        (string Name, short Type, object Value)[] expected =
        [
            ("ID", 4, expectedId),
            ("LastFirst", 10, expectedLastFirst),
            ("AllNames", 12, expectedAllNames),
            ("Summary", 12, expectedSummary),
        ];
        for (int i = 0; i < expected.Length; i++)
        {
            DispatchObject f = Item(fs, i);
            Assert.Equal(expected[i].Name, TextValue(Ok(Get(f, "Name"))));
            Assert.Equal(expected[i].Type, Int16Value(Ok(Get(f, "Type"))));
            Assert.Equal(expected[i].Value, VariantScalar(Ok(Get(f, "Value"))));
        }
    }

    private void AssertDaoBinsRows(DispatchObject rs)
    {
        for (int expectedId = 1; expectedId <= 3; expectedId++)
        {
            Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
            DispatchObject fs = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
            Assert.Equal((short)3, Int16Value(Ok(Get(fs, "Count"))));

            DispatchObject fId = Item(fs, 0);
            Assert.Equal("ID", TextValue(Ok(Get(fId, "Name"))));
            Assert.Equal((short)4, Int16Value(Ok(Get(fId, "Type"))));
            Assert.Equal(4, Int32Value(Ok(Get(fId, "Size"))));
            AssertFieldSize3259(Get(fId, "FieldSize"));
            Assert.Equal(expectedId, Int32Value(Ok(Get(fId, "Value"))));

            DispatchObject fBin = Item(fs, 1);
            Assert.Equal("BinCol", TextValue(Ok(Get(fBin, "Name"))));
            Assert.Equal((short)9, Int16Value(Ok(Get(fBin, "Type"))));
            Assert.Equal(4, Int32Value(Ok(Get(fBin, "Size"))));
            AssertFieldSize3259(Get(fBin, "FieldSize"));

            DispatchObject fOle = Item(fs, 2);
            Assert.Equal("OleCol", TextValue(Ok(Get(fOle, "Name"))));
            Assert.Equal((short)11, Int16Value(Ok(Get(fOle, "Type"))));
            Assert.Equal(0, Int32Value(Ok(Get(fOle, "Size"))));

            if (expectedId <= 2)
            {
                Assert.True(IsNullValue(Ok(Get(fBin, "Value"))));
                Assert.Equal(0, Int32Value(Ok(Get(fOle, "FieldSize"))));
                Assert.True(IsNullValue(Ok(Get(fOle, "Value"))));
            }
            else
            {
                Assert.Equal(new byte[] { 0x01, 0x02, 0x03, 0x00 }, Assert.IsType<byte[]>(VariantScalar(Ok(Get(fBin, "Value")))));
                Assert.Equal(3, Int32Value(Ok(Get(fOle, "FieldSize"))));
                Assert.Equal(new byte[] { 0x0A, 0x14, 0x1E }, Assert.IsType<byte[]>(VariantScalar(Ok(Get(fOle, "Value")))));
            }
            Ok(Method(rs, "MoveNext"));
        }
        Assert.True(BoolValue(Ok(Get(rs, "EOF"))));
    }

    private static void AssertFieldSize3259(CallResult result)
    {
        Failure f = Fail(result);
        Assert.Equal(FailureKind.Dao, f.Kind);
        Assert.Equal(3259, f.Number);
        Assert.Equal(unchecked((int)0x800A0CBB), f.Scode);
        Assert.Equal("DAO.Field", f.Source);
        Assert.Equal("Invalid field data type.", f.Description);
        Assert.Equal("jeterr40.chm", f.HelpFile);
        Assert.Equal(5003259, f.HelpContext);
    }
}
