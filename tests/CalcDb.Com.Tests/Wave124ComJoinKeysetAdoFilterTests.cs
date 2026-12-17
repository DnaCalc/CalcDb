using System.Runtime.InteropServices;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 124 Track 1 (<c>BUG-CRB-104</c>) regression tests covering:
/// <list type="bullet">
/// <item>DAO updatable 1:N <c>JOIN</c> dynaset base-row <c>Delete</c> live <c>RecordCount</c>,
/// <c>Move*</c> / <c>GetRows</c> skipping <c>_deletedJoinChildRows</c>, and <c>CachedUnmovedJoinCount</c>
/// invalidation across in-transaction overlays and linked child-session commits
/// (<c>evidence/r-cursor-1b/option-join-addnew-delete</c>, <c>evidence/r-q54-excl-ddl-ix-cmd/join-dynaset-edit-accdb</c>,
/// <c>evidence/r-q32-dao-select-lv/q4-getrows-deleted-accdb</c>).</item>
/// <item>DAO updatable 1:N <c>JOIN</c> dynaset 4-direction <c>FindFirst</c>/<c>FindNext</c>/<c>FindLast</c>/<c>FindPrevious</c>
/// scanning appended <c>SelectKeysetState</c> slots alongside base rows and <c>NoMatch</c> boundary restoration
/// (<c>evidence/r-q74-lab-ready-gate/com-stream-dao-readonly-find-olechunk-accdb</c>).</item>
/// <item>DAO updatable 1:N <c>JOIN</c> dynaset <c>Edit</c> + <c>Update</c> assigning <c>LastModified</c>
/// on both base and appended rows.</item>
/// <item>ADO <c>AdoFilterExpression</c> recursive parenthesized DNF conjuncts while preserving <c>0x800A0BB9</c>
/// rejection for <c>OR</c> nested inside <c>AND</c> (<c>evidence/r-ado-1b/view-filter-operators</c> call 42,
/// <c>evidence/r-ado-1b/view-find-client</c>).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave124ComJoinKeysetAdoFilterTests : ComManagedTestBase
{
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

    private static List<object?[]> ExtractGetRows(CallResult result)
    {
        NativeVariant rv = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Array | VarType.Variant, (VarType)rv.Vt);
        (int Lower, int Count)[] shape = SafeArrays.Shape(rv.Pointer);
        Assert.Equal(2, shape.Length);
        int colCount = shape[0].Count;
        int rowCount = shape[1].Count;
        var rows = new List<object?[]>(rowCount);
        for (int r = 0; r < rowCount; r++)
        {
            var row = new object?[colCount];
            for (int c = 0; c < colCount; c++)
            {
                var cell = (NativeVariant*)SafeArrays.ElementPointer(rv.Pointer, c, r);
                row[c] = (VarType)cell->Vt switch
                {
                    VarType.Null or VarType.Empty => null,
                    VarType.I4 => (int)cell->Int64,
                    VarType.I2 => (short)cell->Int64,
                    VarType.Currency => decimal.FromOACurrency(cell->Int64),
                    VarType.R8 => cell->Double,
                    VarType.Bstr => cell->Pointer == 0 ? "" : Marshal.PtrToStringBSTR(cell->Pointer),
                    var other => throw new InvalidOperationException($"Unexpected GetRows cell VarType {other}"),
                };
            }
            rows.Add(row);
        }
        result.ReleaseUntaken();
        return rows;
    }

    private string CreateCustomersOrdersDb(string name)
    {
        string path = TempPath(name);
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE Customers (CustomerID LONG CONSTRAINT PK_Cust PRIMARY KEY, CustName TEXT(20), City TEXT(20))", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO Customers VALUES (1, 'Alice', 'Paris')", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO Customers VALUES (2, 'Bob', 'Berlin')", DbVersion120));
        Ok(Method(db, "Execute", "CREATE TABLE Orders (OrderID LONG CONSTRAINT PK_Ord PRIMARY KEY, CustomerID LONG, Freight LONG, CONSTRAINT FK_Ord_Cust FOREIGN KEY (CustomerID) REFERENCES Customers (CustomerID))", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO Orders VALUES (1, 1, 10)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO Orders VALUES (2, 1, 20)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO Orders VALUES (3, 2, 30)", DbVersion120));
        Ok(Method(db, "Close"));
        return path;
    }

    // -------------------------------------------------------------------------
    // 1. 1:N JOIN base-row Delete: RecordCount, Move*, GetRows skipping _deletedJoinChildRows
    // -------------------------------------------------------------------------

    [Fact]
    public void JoinDynaset_BaseRowDelete_UpdatesRecordCount_And_MoveAndGetRowsSkipDeletedRows()
    {
        string path = CreateCustomersOrdersDb("w124_join_del_rc.accdb");
        const string joinSql =
            "SELECT Orders.OrderID, Orders.CustomerID, Orders.Freight, Customers.CustName " +
            "FROM Customers INNER JOIN Orders ON Customers.CustomerID = Orders.CustomerID " +
            "ORDER BY Orders.OrderID";

        DatabaseObject db = OpenDaoPath(path);

        // 1A: MoveLast -> Delete base row -> RecordCount decrements accurately from 3 to 2.
        SelectRecordsetObject rs1 = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", joinSql, DbOpenDynaset)));
        Ok(Method(rs1, "MoveLast"));
        Assert.Equal(3, Int32Value(Ok(Get(rs1, "RecordCount"))));
        Ok(Method(rs1, "Delete"));
        Assert.Equal(2, Int32Value(Ok(Get(rs1, "RecordCount"))));
        Ok(Method(rs1, "Close"));

        // Re-insert OrderID=3 for the next checks.
        Ok(Method(db, "Execute", "INSERT INTO Orders VALUES (3, 2, 30)", DbVersion120));

        // 1B & 1C: Delete middle base row (OrderID=2), add appended row (OrderID=4),
        // verify MoveFirst/MoveNext/MovePrevious/MoveLast/RecordCount and GetRows skip OrderID=2 cleanly.
        SelectRecordsetObject rs2 = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", joinSql, DbOpenDynaset)));
        DispatchObject flds2 = Recover<DispatchObject>(Ok(Get(rs2, "Fields")));
        Ok(Method(rs2, "FindFirst", "OrderID = 2"));
        Assert.False(BoolValue(Ok(Get(rs2, "NoMatch"))));
        Ok(Method(rs2, "Delete"));

        Ok(Method(rs2, "MoveLast"));
        Assert.Equal(3, Int32Value(Ok(Get(Item(flds2, "OrderID"), "Value"))));
        Assert.Equal(2, Int32Value(Ok(Get(rs2, "RecordCount"))));

        Ok(Method(rs2, "MoveFirst"));
        Assert.Equal(1, Int32Value(Ok(Get(Item(flds2, "OrderID"), "Value"))));
        Ok(Method(rs2, "MoveNext"));
        Assert.Equal(3, Int32Value(Ok(Get(Item(flds2, "OrderID"), "Value"))));
        Ok(Method(rs2, "MovePrevious"));
        Assert.Equal(1, Int32Value(Ok(Get(Item(flds2, "OrderID"), "Value"))));

        // Append OrderID=4, then GetRows(10) from row 0 skips self-deleted OrderID=2 and steps into OrderID=4.
        Ok(Method(rs2, "AddNew"));
        Ok(Put(Item(flds2, "OrderID"), "Value", 4));
        Ok(Put(Item(flds2, "CustomerID"), "Value", 2));
        Ok(Put(Item(flds2, "Freight"), "Value", 40));
        Ok(Method(rs2, "Update"));
        Assert.Equal(3, Int32Value(Ok(Get(rs2, "RecordCount"))));

        Ok(Method(rs2, "MoveFirst"));
        List<object?[]> fetched = ExtractGetRows(Ok(Method(rs2, "GetRows", 10)));
        Assert.Equal(3, fetched.Count);
        Assert.Equal([1, 1, 10, "Alice"], fetched[0]);
        Assert.Equal([3, 2, 30, "Bob"], fetched[1]);
        Assert.Equal([4, 2, 40, "Bob"], fetched[2]);
        Assert.True(BoolValue(Ok(Get(rs2, "EOF"))));
        Ok(Method(rs2, "Close"));

        // 1D: Join dynaset with projected expression column skips self-deleted base row in GetRows
        // without hitting 3167 or NotModelled.GetRowsDeletedRowExpression.
        const string exprJoinSql =
            "SELECT Orders.OrderID, Orders.Freight * 2 AS DoubleFreight, Customers.CustName " +
            "FROM Customers INNER JOIN Orders ON Customers.CustomerID = Orders.CustomerID " +
            "ORDER BY Orders.OrderID";
        SelectRecordsetObject rsExpr = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", exprJoinSql, DbOpenDynaset)));
        Ok(Method(rsExpr, "FindFirst", "OrderID = 3"));
        Assert.False(BoolValue(Ok(Get(rsExpr, "NoMatch"))));
        Ok(Method(rsExpr, "Delete"));
        Ok(Method(rsExpr, "MoveFirst"));
        List<object?[]> exprRows = ExtractGetRows(Ok(Method(rsExpr, "GetRows", 10)));
        Assert.Equal(2, exprRows.Count);
        Assert.Equal(1, exprRows[0][0]);
        Assert.Equal(20, exprRows[0][1]);
        Assert.Equal("Alice", exprRows[0][2]);
        Assert.Equal(4, exprRows[1][0]);
        Assert.Equal(80, exprRows[1][1]);
        Assert.Equal("Bob", exprRows[1][2]);

        // 1E: Deleting all remaining base rows and stepping past EOF via MoveNext sets BOF=EOF=True,
        // refuses MovePrevious/MoveLast with 3021, and leaves RecordCount == 0.
        Ok(Method(rsExpr, "MoveFirst"));
        Ok(Method(rsExpr, "Delete"));
        Ok(Method(rsExpr, "MoveNext"));
        Ok(Method(rsExpr, "Delete"));
        Ok(Method(rsExpr, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(rsExpr, "BOF"))));
        Assert.True(BoolValue(Ok(Get(rsExpr, "EOF"))));
        Assert.Equal(3021, Fail(Method(rsExpr, "MovePrevious")).Number);
        Assert.Equal(3021, Fail(Method(rsExpr, "MoveLast")).Number);
        Assert.Equal(0, Int32Value(Ok(Get(rsExpr, "RecordCount"))));
        Ok(Method(rsExpr, "Close"));

        // 1F: LEFT JOIN ... ORDER BY after Delete() + MoveNext() keeps AbsolutePosition and PercentPosition
        // refused cleanly instead of returning unadjusted raw ordinals/percentages.
        Ok(Method(db, "Execute", "INSERT INTO Orders VALUES (10, 1, 10)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO Orders VALUES (11, 2, 20)", DbVersion120));
        const string leftJoinSql =
            "SELECT Customers.CustomerID, Customers.CustName, Orders.OrderID " +
            "FROM Customers LEFT JOIN Orders ON Customers.CustomerID = Orders.CustomerID " +
            "ORDER BY Customers.CustomerID, Orders.OrderID";
        SelectRecordsetObject rsLeft = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", leftJoinSql, DbOpenDynaset)));
        Ok(Method(rsLeft, "Delete"));
        Ok(Method(rsLeft, "MoveNext"));
        Failure absFail = Fail(Get(rsLeft, "AbsolutePosition"));
        Assert.Contains("NotModelled.QueryRecordsetAbsolutePosition", absFail.Description);
        Failure pctFail = Fail(Get(rsLeft, "PercentPosition"));
        Assert.Contains("NotModelled.QueryRecordsetPercentPosition", pctFail.Description);
        Ok(Method(rsLeft, "Close"));
        Ok(Method(db, "Close"));
    }

    // -------------------------------------------------------------------------
    // 2. CachedUnmovedJoinCount: in-transaction overlay & linked child-session commits
    // -------------------------------------------------------------------------

    [Fact]
    public void JoinDynaset_CachedUnmovedJoinCount_TracksInTransactionDeletesAndLinkedChildCommits()
    {
        // 2A: In-transaction mutations (same PrivateOverlay reference, unchanged PublishedSerial).
        string path = CreateCustomersOrdersDb("w124_join_cache_txn.accdb");
        const string joinSql =
            "SELECT Orders.OrderID, Orders.CustomerID, Orders.Freight, Customers.CustName " +
            "FROM Customers INNER JOIN Orders ON Customers.CustomerID = Orders.CustomerID " +
            "ORDER BY Orders.OrderID";

        DispatchObject workspaces = Recover<DispatchObject>(Ok(Get(CreateDaoEngine(), "Workspaces")));
        WorkspaceObject ws = Recover<WorkspaceObject>(Ok(Get(workspaces, "Item", 0)));
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(ws, "OpenDatabase", path, false, false)));

        Ok(Method(ws, "BeginTrans"));
        SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", joinSql, DbOpenDynaset)));
        Assert.Equal(3, Int32Value(Ok(Get(rs, "RecordCount"))));

        // First in-transaction delete creates the PrivateOverlay; RecordCount must see 2.
        Ok(Method(db, "Execute", "DELETE FROM Orders WHERE OrderID = 2", DbVersion120));
        Assert.Equal(2, Int32Value(Ok(Get(rs, "RecordCount"))));

        // Second in-transaction delete reuses the exact same PrivateOverlay and PublishedSerial; RecordCount must see 1.
        Ok(Method(db, "Execute", "DELETE FROM Orders WHERE OrderID = 3", DbVersion120));
        Assert.Equal(1, Int32Value(Ok(Get(rs, "RecordCount"))));

        // Local delete on the unmoved join cursor inside the same overlay; RecordCount must see 0.
        Ok(Method(rs, "Delete"));
        Assert.Equal(0, Int32Value(Ok(Get(rs, "RecordCount"))));

        Ok(Method(rs, "Close"));
        Ok(Method(ws, "Rollback"));

        // After Rollback, all 3 base rows are back.
        SelectRecordsetObject rsAfter = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", joinSql, DbOpenDynaset)));
        Assert.Equal(3, Int32Value(Ok(Get(rsAfter, "RecordCount"))));
        Ok(Method(rsAfter, "Close"));
        Ok(Method(db, "Close"));

        // 2B: Linked child backend commit (SessionOfSource(_joinChildSource) != PrimarySession).
        string backPath = TempPath("w124_join_cache_back.accdb");
        DatabaseObject backCreate = CreateDaoDatabase(backPath);
        Ok(Method(backCreate, "Execute", "CREATE TABLE Orders (OrderID LONG CONSTRAINT PK_Ord PRIMARY KEY, CustomerID LONG, Freight LONG)", DbVersion120));
        Ok(Method(backCreate, "Execute", "INSERT INTO Orders VALUES (1, 1, 10)", DbVersion120));
        Ok(Method(backCreate, "Execute", "INSERT INTO Orders VALUES (2, 1, 20)", DbVersion120));
        Ok(Method(backCreate, "Execute", "INSERT INTO Orders VALUES (3, 2, 30)", DbVersion120));
        Ok(Method(backCreate, "Close"));

        string frontPath = TempPath("w124_join_cache_front.accdb");
        DatabaseObject frontCreate = CreateDaoDatabase(frontPath);
        Ok(Method(frontCreate, "Execute", "CREATE TABLE Customers (CustomerID LONG CONSTRAINT PK_Cust PRIMARY KEY, CustName TEXT(20))", DbVersion120));
        Ok(Method(frontCreate, "Execute", "INSERT INTO Customers VALUES (1, 'Alice')", DbVersion120));
        Ok(Method(frontCreate, "Execute", "INSERT INTO Customers VALUES (2, 'Bob')", DbVersion120));
        DispatchObject linkTd = Recover<DispatchObject>(Ok(Method(frontCreate, "CreateTableDef", "Orders")));
        Ok(Put(linkTd, "Connect", ";DATABASE=" + backPath));
        Ok(Put(linkTd, "SourceTableName", "Orders"));
        DispatchObject frontTds = Recover<DispatchObject>(Ok(Get(frontCreate, "TableDefs")));
        Ok(Method(frontTds, "Append", linkTd));
        Ok(Method(frontCreate, "Close"));

        DatabaseObject frontDb = OpenDaoPath(frontPath);
        DatabaseObject backDb = OpenDaoPath(backPath);

        SelectRecordsetObject linkedRs = Recover<SelectRecordsetObject>(Ok(Method(frontDb, "OpenRecordset", joinSql, DbOpenDynaset)));
        // Populate CachedUnmovedJoinCount on the unmoved frontend join dynaset.
        Assert.Equal(3, Int32Value(Ok(Get(linkedRs, "RecordCount"))));
        Assert.Equal(3, Int32Value(Ok(Get(linkedRs, "RecordCount"))));

        // Commit a delete directly on the linked child backend; frontend PublishedSerial is unchanged,
        // child session PublishedSerial advances -> RecordCount must refresh to 2.
        Ok(Method(backDb, "Execute", "DELETE FROM Orders WHERE OrderID = 2", DbVersion120));
        Assert.Equal(2, Int32Value(Ok(Get(linkedRs, "RecordCount"))));

        // Commit an insert directly on the linked child backend -> RecordCount must refresh to 3.
        Ok(Method(backDb, "Execute", "INSERT INTO Orders VALUES (4, 2, 40)", DbVersion120));
        Assert.Equal(3, Int32Value(Ok(Get(linkedRs, "RecordCount"))));

        Ok(Method(linkedRs, "Close"));
        Ok(Method(backDb, "Close"));
        Ok(Method(frontDb, "Close"));
    }

    // -------------------------------------------------------------------------
    // 3. 1:N JOIN FindFirst/FindNext/FindLast/FindPrevious across base + appended keyset slots
    // -------------------------------------------------------------------------

    [Fact]
    public void JoinDynaset_FindRow_AllFourDirections_ScansAppendedSlotsAndPreservesNoMatchRules()
    {
        string path = CreateCustomersOrdersDb("w124_join_find4.accdb");
        const string joinSql =
            "SELECT Orders.OrderID, Orders.CustomerID, Orders.Freight, Customers.CustName, Customers.City " +
            "FROM Customers INNER JOIN Orders ON Customers.CustomerID = Orders.CustomerID " +
            "ORDER BY Orders.OrderID";

        DatabaseObject db = OpenDaoPath(path);
        SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", joinSql, DbOpenDynaset)));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));

        // Append two join rows: slot 0 -> OrderID=4 (Alice/Paris, Freight=40), slot 1 -> OrderID=5 (Bob/Berlin, Freight=50).
        Ok(Method(rs, "AddNew"));
        Ok(Put(Item(flds, "OrderID"), "Value", 4));
        Ok(Put(Item(flds, "CustomerID"), "Value", 1));
        Ok(Put(Item(flds, "Freight"), "Value", 40));
        Ok(Method(rs, "Update"));

        Ok(Method(rs, "AddNew"));
        Ok(Put(Item(flds, "OrderID"), "Value", 5));
        Ok(Put(Item(flds, "CustomerID"), "Value", 2));
        Ok(Put(Item(flds, "Freight"), "Value", 50));
        Ok(Method(rs, "Update"));

        // FindFirst reaches appended slot 0 using combined parent + child criteria.
        Ok(Method(rs, "FindFirst", "CustName = 'Alice' AND Freight = 40"));
        Assert.False(BoolValue(Ok(Get(rs, "NoMatch"))));
        Assert.Equal(4, Int32Value(Ok(Get(Item(flds, "OrderID"), "Value"))));
        Assert.Equal("Paris", TextValue(Ok(Get(Item(flds, "City"), "Value"))));

        // FindNext from slot 0 reaches slot 1 on parent column criteria.
        Ok(Method(rs, "FindNext", "City = 'Berlin'"));
        Assert.False(BoolValue(Ok(Get(rs, "NoMatch"))));
        Assert.Equal(5, Int32Value(Ok(Get(Item(flds, "OrderID"), "Value"))));
        Assert.Equal("Bob", TextValue(Ok(Get(Item(flds, "CustName"), "Value"))));

        // FindNext past end sets NoMatch = True and restores saved added-row position (OrderID=5).
        Ok(Method(rs, "FindNext", "City = 'Berlin'"));
        Assert.True(BoolValue(Ok(Get(rs, "NoMatch"))));
        Assert.Equal(5, Int32Value(Ok(Get(Item(flds, "OrderID"), "Value"))));

        // FindFirst -> FindNext -> FindNext crosses seamlessly from base rows (1, 2) into added slot 0 (4).
        Ok(Method(rs, "FindFirst", "CustName = 'Alice'"));
        Assert.False(BoolValue(Ok(Get(rs, "NoMatch"))));
        Assert.Equal(1, Int32Value(Ok(Get(Item(flds, "OrderID"), "Value"))));
        Ok(Method(rs, "FindNext", "CustName = 'Alice'"));
        Assert.False(BoolValue(Ok(Get(rs, "NoMatch"))));
        Assert.Equal(2, Int32Value(Ok(Get(Item(flds, "OrderID"), "Value"))));
        Ok(Method(rs, "FindNext", "CustName = 'Alice'"));
        Assert.False(BoolValue(Ok(Get(rs, "NoMatch"))));
        Assert.Equal(4, Int32Value(Ok(Get(Item(flds, "OrderID"), "Value"))));

        // FindLast scans added rows backwards first: matches slot 0 (OrderID=4) before base rows.
        Ok(Method(rs, "FindLast", "CustName = 'Alice'"));
        Assert.False(BoolValue(Ok(Get(rs, "NoMatch"))));
        Assert.Equal(4, Int32Value(Ok(Get(Item(flds, "OrderID"), "Value"))));

        // FindPrevious crosses backwards from added slot 0 into base rows (2 -> 1 -> NoMatch preserving 1).
        Ok(Method(rs, "FindPrevious", "CustName = 'Alice'"));
        Assert.False(BoolValue(Ok(Get(rs, "NoMatch"))));
        Assert.Equal(2, Int32Value(Ok(Get(Item(flds, "OrderID"), "Value"))));
        Ok(Method(rs, "FindPrevious", "CustName = 'Alice'"));
        Assert.False(BoolValue(Ok(Get(rs, "NoMatch"))));
        Assert.Equal(1, Int32Value(Ok(Get(Item(flds, "OrderID"), "Value"))));
        Ok(Method(rs, "FindPrevious", "CustName = 'Alice'"));
        Assert.True(BoolValue(Ok(Get(rs, "NoMatch"))));
        Assert.Equal(1, Int32Value(Ok(Get(Item(flds, "OrderID"), "Value"))));

        // FindLast -> FindPrevious inside added rows (slot 1 -> slot 0 -> base row 3).
        Ok(Method(rs, "FindLast", "Freight >= 30"));
        Assert.False(BoolValue(Ok(Get(rs, "NoMatch"))));
        Assert.Equal(5, Int32Value(Ok(Get(Item(flds, "OrderID"), "Value"))));
        Ok(Method(rs, "FindPrevious", "Freight >= 30"));
        Assert.False(BoolValue(Ok(Get(rs, "NoMatch"))));
        Assert.Equal(4, Int32Value(Ok(Get(Item(flds, "OrderID"), "Value"))));
        Ok(Method(rs, "FindPrevious", "Freight >= 30"));
        Assert.False(BoolValue(Ok(Get(rs, "NoMatch"))));
        Assert.Equal(3, Int32Value(Ok(Get(Item(flds, "OrderID"), "Value"))));

        // Tombstone appended slot 0 (OrderID=4); FindFirst/FindLast must skip tombstoned slot and respect NoMatch boundaries.
        Ok(Method(rs, "FindFirst", "OrderID = 4"));
        Assert.False(BoolValue(Ok(Get(rs, "NoMatch"))));
        Ok(Method(rs, "Delete"));

        Ok(Method(rs, "FindFirst", "OrderID = 4"));
        Assert.True(BoolValue(Ok(Get(rs, "NoMatch"))));
        Assert.Equal(1, Int32Value(Ok(Get(Item(flds, "OrderID"), "Value"))));

        Ok(Method(rs, "FindLast", "OrderID = 999"));
        Assert.True(BoolValue(Ok(Get(rs, "NoMatch"))));
        Assert.Equal(5, Int32Value(Ok(Get(Item(flds, "OrderID"), "Value"))));

        // Forward FindFirst NoMatch populates _familyPopulatedHere so RecordCount succeeds on an unmoved join cursor.
        SelectRecordsetObject rsNoMatchCount = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", joinSql, DbOpenDynaset)));
        Ok(Method(rsNoMatchCount, "FindFirst", "OrderID = 999"));
        Assert.True(BoolValue(Ok(Get(rsNoMatchCount, "NoMatch"))));
        Assert.Equal(4, Int32Value(Ok(Get(rsNoMatchCount, "RecordCount"))));
        Ok(Method(rsNoMatchCount, "Close"));

        // Parent-only appended slot (Secondary == null) evaluates child columns as Null via AddedJoinExpressionRow.
        const string parentOnlyJoinSql =
            "SELECT Customers.CustomerID AS PID, Customers.CustName, Orders.OrderID, Orders.Freight " +
            "FROM Customers INNER JOIN Orders ON Customers.CustomerID = Orders.CustomerID " +
            "ORDER BY Orders.OrderID";
        SelectRecordsetObject rsParentAdd = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", parentOnlyJoinSql, DbOpenDynaset)));
        DispatchObject fldsParentAdd = Recover<DispatchObject>(Ok(Get(rsParentAdd, "Fields")));
        Ok(Method(rsParentAdd, "AddNew"));
        Ok(Put(Item(fldsParentAdd, "PID"), "Value", 99));
        Ok(Put(Item(fldsParentAdd, "CustName"), "Value", "Zara"));
        Ok(Method(rsParentAdd, "Update"));

        Ok(Method(rsParentAdd, "FindFirst", "CustName = 'Zara' AND OrderID IS NULL"));
        Assert.False(BoolValue(Ok(Get(rsParentAdd, "NoMatch"))));
        Assert.Equal(99, Int32Value(Ok(Get(Item(fldsParentAdd, "PID"), "Value"))));
        Assert.Equal("Zara", TextValue(Ok(Get(Item(fldsParentAdd, "CustName"), "Value"))));

        Ok(Method(rsParentAdd, "FindLast", "PID = 99 AND Freight IS NULL"));
        Assert.False(BoolValue(Ok(Get(rsParentAdd, "NoMatch"))));
        Assert.Equal(99, Int32Value(Ok(Get(Item(fldsParentAdd, "PID"), "Value"))));
        Ok(Method(rsParentAdd, "Close"));

        Ok(Method(rs, "Close"));
        Ok(Method(db, "Close"));
    }

    // -------------------------------------------------------------------------
    // 4. 1:N JOIN EditMode.Edit Update() updates _lastModifiedRow (base & added)
    // -------------------------------------------------------------------------

    [Fact]
    public void JoinDynaset_EditUpdate_AssignsLastModified_OnBaseAndAppendedRows()
    {
        string path = CreateCustomersOrdersDb("w124_join_lastmodified.accdb");
        const string joinSql =
            "SELECT Orders.OrderID, Orders.CustomerID, Orders.Freight, Customers.CustName " +
            "FROM Customers INNER JOIN Orders ON Customers.CustomerID = Orders.CustomerID " +
            "ORDER BY Orders.OrderID";

        DatabaseObject db = OpenDaoPath(path);
        SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", joinSql, DbOpenDynaset)));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));

        // Edit base row 0 (child column) -> LastModified encodes ordinal 0.
        Ok(Method(rs, "Edit"));
        Ok(Put(Item(flds, "Freight"), "Value", 15));
        Ok(Method(rs, "Update"));
        byte[] lm0 = BytesValueOf(Ok(Get(rs, "LastModified")));
        Assert.Equal(KeysetBookmark.Encode(KeysetBookmark.FirstBase, 0), lm0);

        // MoveNext to base row 1, edit parent column -> LastModified encodes ordinal 1.
        Ok(Method(rs, "MoveNext"));
        Ok(Method(rs, "Edit"));
        Ok(Put(Item(flds, "CustName"), "Value", "Alice-Upd"));
        Ok(Method(rs, "Update"));
        byte[] lm1 = BytesValueOf(Ok(Get(rs, "LastModified")));
        Assert.Equal(KeysetBookmark.Encode(KeysetBookmark.FirstBase, 1), lm1);
        Assert.NotEqual(lm0, lm1);

        // AddNew appended row (slot 0 -> ordinal 3 after 3 base rows) -> LastModified encodes ordinal 3.
        Ok(Method(rs, "AddNew"));
        Ok(Put(Item(flds, "OrderID"), "Value", 4));
        Ok(Put(Item(flds, "CustomerID"), "Value", 2));
        Ok(Put(Item(flds, "Freight"), "Value", 45));
        Ok(Method(rs, "Update"));
        byte[] lmAdd = BytesValueOf(Ok(Get(rs, "LastModified")));
        Assert.Equal(KeysetBookmark.Encode(KeysetBookmark.FirstBase, 3), lmAdd);

        // Edit base row 0 again -> LastModified moves back to ordinal 0.
        Ok(Method(rs, "MoveFirst"));
        Ok(Method(rs, "Edit"));
        Ok(Put(Item(flds, "Freight"), "Value", 18));
        Ok(Method(rs, "Update"));
        Assert.Equal(lm0, BytesValueOf(Ok(Get(rs, "LastModified"))));

        // MoveLast onto appended row (IsOnAddedRow, slot 0 -> ordinal 3), Edit + Update -> LastModified encodes ordinal 3.
        Ok(Method(rs, "MoveLast"));
        Assert.Equal(4, Int32Value(Ok(Get(Item(flds, "OrderID"), "Value"))));
        Ok(Method(rs, "Edit"));
        Ok(Put(Item(flds, "Freight"), "Value", 65));
        Ok(Method(rs, "Update"));
        Assert.Equal(lmAdd, BytesValueOf(Ok(Get(rs, "LastModified"))));
        Assert.Equal(65, Int32Value(Ok(Get(Item(flds, "Freight"), "Value"))));

        Ok(Method(rs, "Close"));
        Ok(Method(db, "Close"));
    }

    // -------------------------------------------------------------------------
    // 5. ADO AdoFilterExpression recursive parenthesized DNF conjuncts
    // -------------------------------------------------------------------------

    [Fact]
    public void AdoFilterExpression_AcceptsParenthesizedConjuncts_And_PreservesOrInsideAndRejection()
    {
        string path = TempPath("w124_ado_filter_parens.accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE Items (Id LONG CONSTRAINT PK_Items PRIMARY KEY, City TEXT(20), Credit LONG, Tier LONG)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO Items VALUES (1, 'Paris', 200, 1)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO Items VALUES (2, 'Paris', 50, 1)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO Items VALUES (3, 'Paris', 300, 2)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO Items VALUES (4, 'Berlin', 600, 1)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO Items VALUES (5, 'Rome', 10, 2)", DbVersion120));
        Ok(Method(db, "Close"));

        AdoConnectionObject cn = OpenAceConnection(path);
        AdoRecordsetObject rs = CreateAdoRecordset();
        Ok(Put(rs, "CursorLocation", 3));
        Ok(Method(rs, "Open", "SELECT Id, City, Credit, Tier FROM Items ORDER BY Id", cn, 3, 4, 1));

        // Valid parenthesized conjuncts & nested DNF forms.
        (string Filter, int[] ExpectedIds)[] validCases =
        [
            ("(City = 'Paris') AND (Credit > 100)", [1, 3]),
            ("City = 'Paris' AND (Credit > 100)", [1, 3]),
            ("(City = 'Paris') AND Credit > 100", [1, 3]),
            ("((City = 'Paris' AND Credit > 100))", [1, 3]),
            ("(((City = 'Paris') AND (Credit > 100)) AND (Tier = 1))", [1]),
            ("(City = 'Paris')AND(Credit > 100)", [1, 3]),
            ("((City = 'Paris') AND (Credit > 100)) OR ((City = 'Berlin') AND (Credit > 500))", [1, 3, 4]),
            ("(City = 'Rome' OR City = 'Berlin') OR ((City = 'Paris') AND (Tier = 2))", [3, 4, 5]),
            ("((City = 'Rome' OR (City = 'Berlin' AND Credit > 500)))", [4, 5]),
            ("(City = 'Rome') OR (City = 'Paris') AND Credit > 100", [1, 3, 5]),
        ];

        foreach ((string filter, int[] expectedIds) in validCases)
        {
            Ok(Put(rs, "Filter", filter));
            Assert.Equal(expectedIds.Length, Int32Value(Ok(Get(rs, "RecordCount"))));
            List<Dictionary<string, object?>> rows = ReadAdoRows(rs);
            Assert.Equal(expectedIds, rows.Select(static r => (int)r["Id"]!).ToArray());
        }

        // Preserve active filter across syntax failures.
        Ok(Put(rs, "Filter", "(City = 'Paris') AND (Tier = 1)"));
        Assert.Equal(2, Int32Value(Ok(Get(rs, "RecordCount"))));

        // Non-DNF (OR nested inside AND) and malformed parentheses must fail 0x800A0BB9
        // (evidence/r-ado-1b/view-filter-operators call 42).
        string[] invalidCases =
        [
            "(City = 'Paris' OR City = 'Berlin') AND Credit > 100",
            "Credit > 100 AND (City = 'Paris' OR City = 'Berlin')",
            "((City = 'Paris' OR City = 'Berlin')) AND Credit > 100",
            "(City = 'Paris' AND (Credit > 100 OR Tier = 1)) OR City = 'Rome'",
            "()",
            "(City = 'Paris'",
            "City = 'Paris')",
            "((City = 'Paris')",
            "(City = 'Paris') AND ",
            "(City = 'Paris') OR ",
            "(BadCol = 1 OR City = 'Paris') AND Credit > 100",
            new string('(', 65) + "City = 'Paris'" + new string(')', 65),
        ];

        foreach (string badFilter in invalidCases)
        {
            Failure err = Fail(Put(rs, "Filter", badFilter));
            Assert.Equal(unchecked((int)0x800A0BB9), err.Scode);
            Assert.Equal("ADODB.Recordset", err.Source);
            Assert.Equal(2, Int32Value(Ok(Get(rs, "RecordCount"))));
        }

        // Valid parenthesized syntax with an unknown column still resolves to 0x800A0CC1 after syntax validation.
        Failure unknownCol = Fail(Put(rs, "Filter", "(BadCol = 1) AND (Credit > 100)"));
        Assert.Equal(unchecked((int)0x800A0CC1), unknownCol.Scode);
        Assert.Equal("ADODB.Recordset", unknownCol.Source);
        Assert.Equal(2, Int32Value(Ok(Get(rs, "RecordCount"))));

        // Recordset.Find (singleClauseOnly: true) keeps rejecting parenthesized / compound criteria with 0x800A0BB9
        // (evidence/r-ado-1b/view-find-client).
        Ok(Put(rs, "Filter", 0));
        Ok(Method(rs, "MoveFirst"));
        Assert.Equal(unchecked((int)0x800A0BB9), Fail(Method(rs, "Find", "(City = 'Paris')")).Scode);
        Assert.Equal(unchecked((int)0x800A0BB9), Fail(Method(rs, "Find", "City = 'Paris' AND Credit > 100")).Scode);

        Ok(Method(rs, "Close"));
        Ok(Method(cn, "Close"));
    }
}
