using System.Runtime.InteropServices;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using AdoxCatalogObject = CalcDb.Com.Ado.AdoxCatalogObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 66 managed COM parity &amp; state-machine tests inheriting <see cref="ComManagedTestBase"/>:
/// <list type="bullet">
/// <item><c>BUG-SMP-041</c>: Client <c>Recordset.Save</c> respects active <c>Filter</c> and <c>Sort</c> (ADTG &amp; XML).</item>
/// <item><c>BUG-SMP-045</c>: <c>adSchemaKeyColumnUsage</c> sorts compound keys by <c>ORDINAL_POSITION</c> before <c>COLUMN_NAME</c>.</item>
/// <item><c>BUG-SMP-059</c>: Client <c>Recordset.Filter</c> supports grouped DNF <c>(A AND B) OR (C AND D)</c> while rejecting <c>(A OR B) AND C</c> (<c>0x800A0BB9</c>).</item>
/// <item><c>BUG-HRV-026</c>: Connectionless <c>Recordset.Open(filePath)</c> without <c>adCmdFile</c> loads persisted ADTG/XML files.</item>
/// <item><c>BUG-HRV-016</c>: <c>ADOX.Tables.Item(i)</c> and <c>ADOX.Columns.Item(i)</c> resolve ordinal indices.</item>
/// <item><c>BUG-SMP-056</c>: Server Keyset writable <c>Attributes</c> (<c>adFldUpdatable</c>), Client Static <c>DateTime2</c> open, <c>adBigInt</c>/<c>adDBTimeStamp</c> <c>ActualSize</c>, Client <c>(3,3,4)</c> binary <c>Value</c>/<c>ActualSize</c>.</item>
/// <item><c>BUG-SMP-038</c> &amp; <c>BUG-CRB-039</c>: 1:N JOIN dynaset <c>AddNew</c>/<c>Update</c>/<c>MoveLast</c>/<c>Delete</c>, AutoNumber <c>DataUpdatable</c>, tombstoned appended slots, <c>GetRows</c> stepping, and <c>Edit</c> chunk reset.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave66ComAdoDaoFixesTests : ComManagedTestBase
{
    private AdoxCatalogObject CreateAdoxCatalog()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoxCatalogObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        DispatchObject obj = Recover<DispatchObject>(CallResult.OfScalar(VarType.Dispatch, ptr));
        return (AdoxCatalogObject)obj;
    }

    private static DateTime DateValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Date, (VarType)v.Vt);
        DateTime val = DateTime.FromOADate(v.Double);
        result.ReleaseUntaken();
        return val;
    }

    private static decimal DecimalValueOf(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Decimal, (VarType)v.Vt);
        decimal val = OwnedVariant.ReadDecimal(v).ToDecimal();
        result.ReleaseUntaken();
        return val;
    }

    private static byte[] BytesValueOf(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Array | VarType.UI1, (VarType)v.Vt);
        (int Lower, int Count)[] shape = SafeArrays.Shape(v.Pointer);
        Assert.Single(shape);
        byte[] bytes = new ReadOnlySpan<byte>(SafeArrays.ElementPointer(v.Pointer, shape[0].Lower), shape[0].Count).ToArray();
        result.ReleaseUntaken();
        return bytes;
    }

    // -------------------------------------------------------------------------
    // 1 & 4. BUG-SMP-041 & BUG-HRV-026: Client Save respects Filter/Sort; connectionless Open(filePath)
    // -------------------------------------------------------------------------

    [Fact]
    public void BugSmp041_And_BugHrv026_ClientSaveRespectsFilterSort_And_ConnectionlessOpenLoadsFiles()
    {
        string path = TempPath("w66_persist_filter_sort.accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE Items (Id LONG CONSTRAINT PK_Items PRIMARY KEY, City TEXT(20), Score LONG)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO Items VALUES (1, 'Paris', 20)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO Items VALUES (2, 'Berlin', 90)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO Items VALUES (3, 'Paris', 50)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO Items VALUES (4, 'Paris', 10)", DbVersion120));
        Ok(Method(db, "Close"));

        string adtgPath = TempPath("w66_filtered.adtg");
        string xmlPath = TempPath("w66_filtered.xml");

        AdoConnectionObject cn = OpenAceConnection(path);
        AdoRecordsetObject rs = CreateAdoRecordset();
        Ok(Put(rs, "CursorLocation", 3));
        Ok(Method(rs, "Open", "SELECT Id, City, Score FROM Items ORDER BY Id", cn, 3, 4, 1));
        Ok(Put(rs, "Filter", "City = 'Paris'"));
        Ok(Put(rs, "Sort", "Score DESC"));
        Assert.Equal(3, Int32Value(Ok(Get(rs, "RecordCount"))));

        Ok(Method(rs, "Save", adtgPath, 0));
        Ok(Method(rs, "Save", xmlPath, 1));
        Ok(Method(rs, "Close"));
        Ok(Method(cn, "Close"));

        // BUG-HRV-026: Reopen without ActiveConnection and without explicit adCmdFile (256)
        foreach (string persistedFile in new[] { adtgPath, xmlPath })
        {
            AdoRecordsetObject reopened = CreateAdoRecordset();
            Ok(Method(reopened, "Open", persistedFile));
            Assert.Equal(1, Int32Value(Ok(Get(reopened, "State"))));
            Assert.Equal(4, Int32Value(Ok(Get(reopened, "LockType"))));
            Assert.Equal(3, Int32Value(Ok(Get(reopened, "RecordCount"))));
            List<Dictionary<string, object?>> rows = ReadAdoRows(reopened);
            Assert.Equal([3, 50], [rows[0]["Id"], rows[0]["Score"]]);
            Assert.Equal([1, 20], [rows[1]["Id"], rows[1]["Score"]]);
            Assert.Equal([4, 10], [rows[2]["Id"], rows[2]["Score"]]);
            Ok(Method(reopened, "Close"));
        }

        // r-q79-ready-gate/ado-open-persisted-no-adcmdfile (d6a0684fb6.a1 #45-#46):
        // 1-arg connectionless Open(nonExistentPath/SQL text) with omitted Options fails 0x800A0E7D (ConnectionCannotBeUsed) with State = 0.
        AdoRecordsetObject badNoConn = CreateAdoRecordset();
        Failure noConnFail = Fail(Method(badNoConn, "Open", "SELECT * FROM Items"));
        Assert.Equal(unchecked((int)0x800A0E7D), noConnFail.Scode);
        Assert.Equal(0, Int32Value(Ok(Get(badNoConn, "State"))));

        // BUG-SMP-041 (read-only Client Static 3,3,1 / MemoryRowSource): Save respects active _viewMap (Filter / Sort).
        string roAdtgPath = TempPath("w66_filtered_readonly.adtg");
        AdoConnectionObject cnRo = OpenAceConnection(path);
        AdoRecordsetObject rsRo = CreateAdoRecordset();
        Ok(Put(rsRo, "CursorLocation", 3));
        Ok(Method(rsRo, "Open", "SELECT Id, City, Score FROM Items ORDER BY Id", cnRo, 3, 1, 1));
        Ok(Put(rsRo, "Filter", "City = 'Paris'"));
        Ok(Method(rsRo, "Save", roAdtgPath, 0));
        Ok(Method(rsRo, "Close"));

        AdoRecordsetObject roReopened = CreateAdoRecordset();
        Ok(Method(roReopened, "Open", roAdtgPath));
        Assert.Equal(1, Int32Value(Ok(Get(roReopened, "LockType"))));
        Assert.Equal(3, Int32Value(Ok(Get(roReopened, "RecordCount"))));
        List<Dictionary<string, object?>> roRows = ReadAdoRows(roReopened);
        Assert.Equal([1, 3, 4], [roRows[0]["Id"], roRows[1]["Id"], roRows[2]["Id"]]);
        Ok(Method(roReopened, "Close"));

        string roSortedAdtgPath = TempPath("w66_sorted_readonly.adtg");
        AdoRecordsetObject rsRoSort = CreateAdoRecordset();
        Ok(Put(rsRoSort, "CursorLocation", 3));
        Ok(Method(rsRoSort, "Open", "SELECT Id, City, Score FROM Items ORDER BY Id", cnRo, 3, 1, 1));
        Ok(Put(rsRoSort, "Sort", "Score DESC"));
        Ok(Method(rsRoSort, "Save", roSortedAdtgPath, 0));
        Ok(Method(rsRoSort, "Close"));
        Ok(Method(cnRo, "Close"));

        AdoRecordsetObject roSortedReopened = CreateAdoRecordset();
        Ok(Method(roSortedReopened, "Open", roSortedAdtgPath));
        Assert.Equal(4, Int32Value(Ok(Get(roSortedReopened, "RecordCount"))));
        List<Dictionary<string, object?>> roSortRows = ReadAdoRows(roSortedReopened);
        Assert.Equal([2, 3, 1, 4], [roSortRows[0]["Id"], roSortRows[1]["Id"], roSortRows[2]["Id"], roSortRows[3]["Id"]]);
        Ok(Method(roSortedReopened, "Close"));
    }

    // -------------------------------------------------------------------------
    // 2. BUG-SMP-045: adSchemaKeyColumnUsage sorts compound keys by Ordinal before ColumnName
    // -------------------------------------------------------------------------

    [Fact]
    public void BugSmp045_AdSchemaKeyColumnUsage_SortsCompoundKeysByOrdinalBeforeColumnName()
    {
        string path = TempPath("w66_keycolusage.accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        // ZCol is Ordinal 1, ACol is Ordinal 2 (alphabetical order would invert them).
        Ok(Method(db, "Execute", "CREATE TABLE CompKey (ZCol LONG, ACol LONG, ValText TEXT(20), CONSTRAINT PK_Comp PRIMARY KEY (ZCol, ACol))", DbVersion120));
        Ok(Method(db, "Close"));

        AdoConnectionObject cn = OpenAceConnection(path);
        AdoRecordsetObject schema = Recover<AdoRecordsetObject>(Ok(Method(cn, "OpenSchema", 8)));
        List<Dictionary<string, object?>> rows = ReadAdoRows(schema);
        Assert.Equal(2, rows.Count);
        Assert.Equal("PK_Comp", rows[0]["CONSTRAINT_NAME"]);
        Assert.Equal("CompKey", rows[0]["TABLE_NAME"]);
        Assert.Equal("ZCol", rows[0]["COLUMN_NAME"]);
        Assert.Equal(1d, rows[0]["ORDINAL_POSITION"]);

        Assert.Equal("PK_Comp", rows[1]["CONSTRAINT_NAME"]);
        Assert.Equal("CompKey", rows[1]["TABLE_NAME"]);
        Assert.Equal("ACol", rows[1]["COLUMN_NAME"]);
        Assert.Equal(2d, rows[1]["ORDINAL_POSITION"]);

        Ok(Method(schema, "Close"));
        Ok(Method(cn, "Close"));
    }

    // -------------------------------------------------------------------------
    // 3. BUG-SMP-059: Client Filter grouped (A AND B) OR (C AND D) & invalid (A OR B) AND C
    // -------------------------------------------------------------------------

    [Fact]
    public void BugSmp059_ClientFilter_AcceptsGroupedAndOrClauses_And_RejectsOrInsideAnd()
    {
        string path = TempPath("w66_filter_parens.accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE Customers (Id LONG CONSTRAINT PK_Cust PRIMARY KEY, Name TEXT(20), City TEXT(20), Credit LONG)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO Customers VALUES (1, 'Alice', 'Paris', 200)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO Customers VALUES (2, 'Bob', 'Paris', 50)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO Customers VALUES (3, 'Cara', 'Berlin', 400)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO Customers VALUES (4, 'Frank', 'Berlin', 600)", DbVersion120));
        Ok(Method(db, "Close"));

        AdoConnectionObject cn = OpenAceConnection(path);
        AdoRecordsetObject rs = CreateAdoRecordset();
        Ok(Put(rs, "CursorLocation", 3));
        Ok(Method(rs, "Open", "SELECT Id, Name, City, Credit FROM Customers ORDER BY Id", cn, 3, 4, 1));

        Ok(Put(rs, "Filter", "(City = 'Paris' AND Credit > 100) OR (City = 'Berlin' AND Credit > 500)"));
        Assert.Equal(2, Int32Value(Ok(Get(rs, "RecordCount"))));
        List<Dictionary<string, object?>> matched = ReadAdoRows(rs);
        Assert.Equal([1, "Alice"], [matched[0]["Id"], matched[0]["Name"]]);
        Assert.Equal([4, "Frank"], [matched[1]["Id"], matched[1]["Name"]]);

        // Non-DNF (OR inside AND) must still fail 0x800A0BB9 leaving the prior filter active.
        Failure badFilter = Fail(Put(rs, "Filter", "(City = 'Paris' OR City = 'Berlin') AND Credit > 100"));
        Assert.Equal(unchecked((int)0x800A0BB9), badFilter.Scode);
        Assert.Equal(2, Int32Value(Ok(Get(rs, "RecordCount"))));

        Ok(Method(rs, "Close"));
        Ok(Method(cn, "Close"));
    }

    // -------------------------------------------------------------------------
    // 5. BUG-HRV-016: ADOX.Tables.Item(ordinal) & ADOX.Columns.Item(ordinal)
    // -------------------------------------------------------------------------

    [Fact]
    public void BugHrv016_AdoxTablesAndColumnsItem_ResolveIntegerOrdinals()
    {
        string path = TempPath("w66_adox_ordinals.accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE Alpha (FirstId LONG CONSTRAINT PK_A PRIMARY KEY, Label TEXT(30))", DbVersion120));
        Ok(Method(db, "Execute", "CREATE TABLE Beta (SecondId LONG CONSTRAINT PK_B PRIMARY KEY)", DbVersion120));
        Ok(Method(db, "Close"));

        AdoConnectionObject cn = OpenAceConnection(path);
        AdoxCatalogObject cat = CreateAdoxCatalog();
        Ok(PutRef(cat, "ActiveConnection", cn));

        DispatchObject tables = Recover<DispatchObject>(Ok(Get(cat, "Tables")));
        // BUG-HRV-058 (r-q74-lab-ready-gate 8cfe58fbd6.a1 call 35): ADOX.Tables includes the 5 MSys* SYSTEM TABLE entries alongside Alpha/Beta.
        Assert.Equal(7, Int32Value(Ok(Get(tables, "Count"))));

        DispatchObject tbl0 = Item(tables, 0);
        DispatchObject tbl1 = Item(tables, 1);
        DispatchObject tblByName = Item(tables, "Beta");
        Assert.Equal("Alpha", TextValue(Ok(Get(tbl0, "Name"))));
        Assert.Equal("Beta", TextValue(Ok(Get(tbl1, "Name"))));
        Assert.Equal("Beta", TextValue(Ok(Get(tblByName, "Name"))));

        DispatchObject cols = Recover<DispatchObject>(Ok(Get(tbl0, "Columns")));
        Assert.Equal(2, Int32Value(Ok(Get(cols, "Count"))));
        Assert.Equal("FirstId", TextValue(Ok(Get(Item(cols, 0), "Name"))));
        Assert.Equal("Label", TextValue(Ok(Get(Item(cols, 1), "Name"))));

        Ok(Method(cn, "Close"));
    }

    // -------------------------------------------------------------------------
    // 6. BUG-SMP-056: Server Keyset Attributes, Client DT2 Open, ActualSize, Client Binary Value
    // -------------------------------------------------------------------------

    [Fact]
    public void BugSmp056_ServerKeysetAttributes_ClientDt2Open_ActualSize_And_ClientBinary()
    {
        string path = TempPath("w66_smp056_types.accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Close"));

        AdoConnectionObject cn = OpenAceConnection(path);
        Ok(Method(cn, "Execute", "CREATE TABLE ModernTypes (Id COUNTER CONSTRAINT PK_M PRIMARY KEY, BigVal BIGINT, PreciseTs DATETIME2, Label TEXT(30))", Missing(), 129));
        Ok(Method(cn, "Execute", "INSERT INTO ModernTypes (BigVal, PreciseTs, Label) VALUES (9000000000123, '2025-05-15 14:30:45.1234567', 'high-pos')", Missing(), 129));
        Ok(Method(cn, "Execute", "CREATE TABLE NumBin (Id COUNTER CONSTRAINT PK_N PRIMARY KEY, FlagByte BYTE, Ratio SINGLE, DecAmt DECIMAL(18, 4), FixedBin BINARY(8), Blob LONGBINARY)", Missing(), 129));
        Ok(Method(cn, "Execute", "INSERT INTO NumBin (FlagByte, Ratio, DecAmt, FixedBin, Blob) VALUES (0, 1.5, 12.3456, 0x0102030405060708, 0xDEADBEEFCAFEBABE)", Missing(), 129));

        // 1) Server Keyset (2, 1, 3): writable nullable columns carry adFldUpdatable (4): 102/118/230; AutoNumber keeps 90.
        //    ActualSize: adBigInt(20)=8, non-Null adDBTimeStamp(135)=42 even while Value fails 0x80040E21.
        AdoRecordsetObject rsMs = CreateAdoRecordset();
        Ok(Put(rsMs, "CursorLocation", 2));
        Ok(Method(rsMs, "Open", "SELECT Id, BigVal, PreciseTs, Label FROM ModernTypes ORDER BY Id", cn, 1, 3, 1));
        DispatchObject fMs = Recover<DispatchObject>(Ok(Get(rsMs, "Fields")));
        Assert.Equal(90, Int32Value(Ok(Get(Item(fMs, "Id"), "Attributes"))));
        Assert.Equal(102, Int32Value(Ok(Get(Item(fMs, "BigVal"), "Attributes"))));
        Assert.Equal(8, Int32Value(Ok(Get(Item(fMs, "BigVal"), "ActualSize"))));
        Assert.Equal(102, Int32Value(Ok(Get(Item(fMs, "PreciseTs"), "Attributes"))));
        Assert.Equal(42, Int32Value(Ok(Get(Item(fMs, "PreciseTs"), "ActualSize"))));
        Failure dt2ServerValFail = Fail(Get(Item(fMs, "PreciseTs"), "Value"));
        Assert.Equal(unchecked((int)0x80040E21), dt2ServerValFail.Scode);
        Assert.Equal(102, Int32Value(Ok(Get(Item(fMs, "Label"), "Attributes"))));
        Ok(Method(rsMs, "Close"));

        AdoRecordsetObject rsNs = CreateAdoRecordset();
        Ok(Put(rsNs, "CursorLocation", 2));
        Ok(Method(rsNs, "Open", "SELECT Id, FlagByte, Ratio, DecAmt, FixedBin, Blob FROM NumBin ORDER BY Id", cn, 1, 3, 1));
        DispatchObject fNs = Recover<DispatchObject>(Ok(Get(rsNs, "Fields")));
        Assert.Equal(90, Int32Value(Ok(Get(Item(fNs, "Id"), "Attributes"))));
        Assert.Equal(118, Int32Value(Ok(Get(Item(fNs, "FlagByte"), "Attributes"))));
        Assert.Equal(118, Int32Value(Ok(Get(Item(fNs, "Ratio"), "Attributes"))));
        Assert.Equal(118, Int32Value(Ok(Get(Item(fNs, "DecAmt"), "Attributes"))));
        Assert.Equal(102, Int32Value(Ok(Get(Item(fNs, "FixedBin"), "Attributes"))));
        Assert.Equal(230, Int32Value(Ok(Get(Item(fNs, "Blob"), "Attributes"))));
        Ok(Method(rsNs, "Close"));

        // 2) Client Static (3, 3, 4) on ModernTypes: opens cleanly, reads VT_DECIMAL and VT_DATE (truncating fractional seconds), ActualSize=16/8.
        AdoRecordsetObject rsMc = CreateAdoRecordset();
        Ok(Put(rsMc, "CursorLocation", 3));
        Ok(Method(rsMc, "Open", "SELECT Id, BigVal, PreciseTs, Label FROM ModernTypes ORDER BY Id", cn, 3, 4, 1));
        DispatchObject fMc = Recover<DispatchObject>(Ok(Get(rsMc, "Fields")));
        Assert.Equal(106, Int32Value(Ok(Get(Item(fMc, "BigVal"), "Attributes"))));
        Assert.Equal(8, Int32Value(Ok(Get(Item(fMc, "BigVal"), "ActualSize"))));
        Assert.Equal(9000000000123m, DecimalValueOf(Ok(Get(Item(fMc, "BigVal"), "Value"))));
        Assert.Equal(106, Int32Value(Ok(Get(Item(fMc, "PreciseTs"), "Attributes"))));
        Assert.Equal(16, Int32Value(Ok(Get(Item(fMc, "PreciseTs"), "ActualSize"))));
        Assert.Equal(new DateTime(2025, 5, 15, 14, 30, 45), DateValue(Ok(Get(Item(fMc, "PreciseTs"), "Value"))));
        Ok(Method(rsMc, "Close"));

        // 3) Client Static (3, 3, 4) on NumBin: Attributes=90/122/106/234, Binary(204) & OLE(205) Value/ActualSize readable.
        AdoRecordsetObject rsNc = CreateAdoRecordset();
        Ok(Put(rsNc, "CursorLocation", 3));
        Ok(Method(rsNc, "Open", "SELECT Id, FlagByte, Ratio, DecAmt, FixedBin, Blob FROM NumBin ORDER BY Id", cn, 3, 4, 1));
        DispatchObject fNc = Recover<DispatchObject>(Ok(Get(rsNc, "Fields")));
        Assert.Equal(122, Int32Value(Ok(Get(Item(fNc, "FlagByte"), "Attributes"))));
        Assert.Equal(106, Int32Value(Ok(Get(Item(fNc, "FixedBin"), "Attributes"))));
        Assert.Equal(234, Int32Value(Ok(Get(Item(fNc, "Blob"), "Attributes"))));
        Assert.Equal(8, Int32Value(Ok(Get(Item(fNc, "FixedBin"), "ActualSize"))));
        Assert.Equal(new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08 }, BytesValueOf(Ok(Get(Item(fNc, "FixedBin"), "Value"))));
        Assert.Equal(8, Int32Value(Ok(Get(Item(fNc, "Blob"), "ActualSize"))));
        Assert.Equal(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0xCA, 0xFE, 0xBA, 0xBE }, BytesValueOf(Ok(Get(Item(fNc, "Blob"), "Value"))));
        // OriginalValue & UnderlyingValue on live (3,3,4) binary/OLE columns stay refused.
        Failure origBinFail = Fail(Get(Item(fNc, "Blob"), "OriginalValue"));
        Assert.Contains("NotModelled.AdoSqlBinaryCursor", origBinFail.Description);
        Failure underBinFail = Fail(Get(Item(fNc, "Blob"), "UnderlyingValue"));
        Assert.Contains("NotModelled.AdoSqlBinaryCursor", underBinFail.Description);
        Ok(Method(rsNc, "Close"));

        Ok(Method(cn, "Close"));
    }

    // -------------------------------------------------------------------------
    // 7. BUG-SMP-038 + BUG-CRB-039: Join dynaset AddNew/MoveLast/Delete, AutoNumber DataUpdatable,
    //    tombstoned appended slots, GetRows stepping, and Edit chunk reset
    // -------------------------------------------------------------------------

    [Fact]
    public void BugSmp038_JoinDynasetAddNewMoveLastDelete_And_AutoNumberDataUpdatable()
    {
        string path = TempPath("w66_join_dynaset.accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE Customers (CustomerID LONG CONSTRAINT PK_Cust PRIMARY KEY, CustName TEXT(20), City TEXT(20))", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO Customers VALUES (1, 'Alice', 'Paris')", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO Customers VALUES (2, 'Bob', 'Berlin')", DbVersion120));
        Ok(Method(db, "Execute", "CREATE TABLE Orders (OrderID COUNTER CONSTRAINT PK_Ord PRIMARY KEY, CustomerID LONG, Freight CURRENCY)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO Orders (CustomerID, Freight) VALUES (1, 10)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO Orders (CustomerID, Freight) VALUES (2, 20)", DbVersion120));

        SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset",
            "SELECT Orders.OrderID, Orders.CustomerID, Orders.Freight, Customers.CustName, Customers.City FROM Customers INNER JOIN Orders ON Customers.CustomerID = Orders.CustomerID ORDER BY Orders.OrderID",
            DbOpenDynaset)));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));

        // BUG-SMP-038(b): AutoNumber field on writable dynaset reports DataUpdatable = True.
        Assert.True(BoolValue(Ok(Get(Item(flds, "OrderID"), "DataUpdatable"))));

        // Repeated RecordCount before movement exercises cached join count cleanly.
        Assert.Equal(2, Int32Value(Ok(Get(rs, "RecordCount"))));
        Assert.Equal(2, Int32Value(Ok(Get(rs, "RecordCount"))));

        // BUG-SMP-038(a): AddNew -> Update -> MoveLast lands on inserted row (OrderID=3), not OrderID=2.
        Ok(Method(rs, "AddNew"));
        Ok(Put(Item(flds, "CustomerID"), "Value", 2));
        Ok(Put(Item(flds, "Freight"), "Value", 55));
        Ok(Method(rs, "Update"));
        Assert.Equal(3, Int32Value(Ok(Get(rs, "RecordCount"))));

        Ok(Method(rs, "MoveLast"));
        Assert.Equal(3, Int32Value(Ok(Get(rs, "RecordCount"))));
        Assert.Equal(3, Int32Value(Ok(Get(Item(flds, "OrderID"), "Value"))));
        Assert.Equal("Bob", TextValue(Ok(Get(Item(flds, "CustName"), "Value"))));
        Assert.Equal("Berlin", TextValue(Ok(Get(Item(flds, "City"), "Value"))));

        // Deleting newly appended join row deletes OrderID=3 cleanly, leaving 1 & 2 untouched.
        Ok(Method(rs, "Delete"));
        Assert.Equal(2, Int32Value(Ok(Get(rs, "RecordCount"))));
        Ok(Method(rs, "Close"));

        SelectRecordsetObject verify = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT COUNT(*) FROM Orders WHERE OrderID >= 3", DbOpenSnapshot)));
        Assert.Equal(0, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(verify, "Fields"))), 0), "Value"))));
        Ok(Method(verify, "Close"));
        Ok(Method(db, "Close"));
    }

    [Fact]
    public void BugCrb039_SingleTableSelectDynaset_TombstonedAddedSlots_GetRows_And_EditChunkReset()
    {
        string path = TempPath("w66_crb039.accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V TEXT(20), M MEMO)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO T VALUES (1, 'a', 'init1')", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO T VALUES (2, 'b', 'init2')", DbVersion120));

        // 1) Tombstoned appended slots keep higher bookmarks valid, block deleted-bookmark aliasing,
        //    allocate fresh LastModified ordinals, and reset chunk appends on Edit().
        SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, V, M FROM T ORDER BY ID", DbOpenDynaset)));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));

        Ok(Method(rs, "AddNew"));
        Ok(Put(Item(flds, "ID"), "Value", 3));
        Ok(Put(Item(flds, "V"), "Value", "c"));
        Ok(Put(Item(flds, "M"), "Value", "init"));
        Ok(Method(rs, "Update"));
        Ok(Method(rs, "MoveLast"));
        byte[] bm3 = BytesValueOf(Ok(Get(rs, "Bookmark")));

        Ok(Method(rs, "AddNew"));
        Ok(Put(Item(flds, "ID"), "Value", 4));
        Ok(Put(Item(flds, "V"), "Value", "d"));
        Ok(Put(Item(flds, "M"), "Value", "init4"));
        Ok(Method(rs, "Update"));
        Ok(Method(rs, "MoveLast"));
        byte[] bm4 = BytesValueOf(Ok(Get(rs, "Bookmark")));

        // Delete row 3 (first appended slot): bm4 must remain bound to ID=4 and bm3 must refuse as deleted.
        Ok(Method(rs, "MovePrevious"));
        Assert.Equal(3, Int32Value(Ok(Get(Item(flds, "ID"), "Value"))));
        Ok(Method(rs, "Delete"));
        Assert.Equal(3, Int32Value(Ok(Get(rs, "RecordCount"))));

        // BUG-SMP-037 (r-q74-lab-ready-gate 09ce34c140.a1 calls 254-256): Bookmark put onto deleted row fails DAO 3167.
        Failure deletedBmFail = Fail(Put(rs, "Bookmark", bm3));
        Assert.Equal(3167, deletedBmFail.Number);
        Assert.Equal("Record is deleted.", deletedBmFail.Description);

        Ok(Put(rs, "Bookmark", bm4));
        Assert.Equal(4, Int32Value(Ok(Get(Item(flds, "ID"), "Value"))));
        Ok(Put(rs, "AbsolutePosition", 2));
        Assert.Equal(4, Int32Value(Ok(Get(Item(flds, "ID"), "Value"))));

        // Next AddNew must allocate a fresh LastModified ordinal strictly distinct from bm4 (not reuse bm4).
        Ok(Method(rs, "AddNew"));
        Ok(Put(Item(flds, "ID"), "Value", 5));
        Ok(Put(Item(flds, "V"), "Value", "e"));
        Ok(Method(rs, "Update"));
        byte[] lm5 = BytesValueOf(Ok(Get(rs, "LastModified")));
        Assert.NotEqual(bm4, lm5);
        Ok(Put(rs, "Bookmark", lm5));
        Assert.Equal(5, Int32Value(Ok(Get(Item(flds, "ID"), "Value"))));

        // Edit() + AppendChunk -> CancelUpdate/Update cycle on an appended row cleanly overwrites Memo value.
        Ok(Put(rs, "Bookmark", bm4));
        Ok(Method(rs, "Edit"));
        Ok(Method(Item(flds, "M"), "AppendChunk", "first"));
        Ok(Method(rs, "CancelUpdate"));
        Ok(Method(rs, "Edit"));
        Ok(Method(Item(flds, "M"), "AppendChunk", "second"));
        Ok(Method(rs, "Update"));
        Assert.Equal("second", TextValue(Ok(Get(Item(flds, "M"), "Value"))));
        Ok(Method(rs, "Close"));

        // 2) GetRows advances through base + appended rows cleanly (including empty-initial SELECT + AddNew).
        Ok(Method(db, "Execute", "CREATE TABLE EmptyT (ID LONG CONSTRAINT PK_E PRIMARY KEY, V TEXT(20))", DbVersion120));
        SelectRecordsetObject emptyRs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, V FROM EmptyT ORDER BY ID", DbOpenDynaset)));
        DispatchObject emptyFlds = Recover<DispatchObject>(Ok(Get(emptyRs, "Fields")));
        Ok(Method(emptyRs, "AddNew"));
        Ok(Put(Item(emptyFlds, "ID"), "Value", 10));
        Ok(Put(Item(emptyFlds, "V"), "Value", "ten"));
        Ok(Method(emptyRs, "Update"));
        Ok(Method(emptyRs, "MoveFirst"));
        CallResult rowsRes = Ok(Method(emptyRs, "GetRows", 5));
        NativeVariant rv = rowsRes.HasScalar ? rowsRes.Scalar : *rowsRes.Value!.Pointer;
        Assert.Equal(VarType.Array | VarType.Variant, (VarType)rv.Vt);
        (int Lower, int Count)[] shape = SafeArrays.Shape(rv.Pointer);
        Assert.Equal(2, shape.Length);
        Assert.Equal(2, shape[0].Count); // 2 columns
        Assert.Equal(1, shape[1].Count); // 1 appended row
        NativeVariant* baseCell = (NativeVariant*)SafeArrays.ElementPointer(rv.Pointer, 0, 0);
        Assert.Equal(VarType.I4, (VarType)baseCell[0].Vt);
        Assert.Equal(10, (int)baseCell[0].Int64);
        rowsRes.ReleaseUntaken();
        Assert.True(BoolValue(Ok(Get(emptyRs, "EOF"))));
        Ok(Method(emptyRs, "Close"));

        Ok(Method(db, "Close"));
    }
}
