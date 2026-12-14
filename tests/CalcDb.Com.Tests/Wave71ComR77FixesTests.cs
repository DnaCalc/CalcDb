using System.Text.Json;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using AdoxCatalogObject = CalcDb.Com.Ado.AdoxCatalogObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Foundation;

namespace CalcDb.Com.Tests;

/// <summary>
/// Parity tests for <c>r-q77-lab-ready-gate</c> COM fixes
/// (<c>evidence/r-q77-lab-ready-gate/adox-columns-order-ado-find-skip-and-relations-order</c>, <c>5b8e327f08.a1</c>):
/// <list type="bullet">
/// <item><c>BUG-HRV-165</c>: <c>ADOX.Table.Columns</c> on catalog-bound tables enumerates in alphabetical column-name order.</item>
/// <item><c>BUG-HRV-174</c>: <c>DAO.Database.Relations</c> enumerates using database text collation order.</item>
/// <item><c>BUG-SMP-095</c>: <c>ADODB.Recordset.Find</c> BOF/EOF boundary, <c>SkipRecords</c>, and explicit <c>adBookmarkCurrent</c> (<c>0</c>) matrix.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave71ComR77FixesTests : ComManagedTestBase
{
    private AdoxCatalogObject CreateAdoxCatalog()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoxCatalogObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        return (AdoxCatalogObject)Recover<DispatchObject>(CallResult.OfScalar(VarType.Dispatch, ptr));
    }

    private DispatchObject CreateAdoxTable()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, CalcDb.Com.Ado.AdoxTableObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        return Recover<DispatchObject>(CallResult.OfScalar(VarType.Dispatch, ptr));
    }

    private string[] ReadIndexedNames(DispatchObject collection, int count)
    {
        var names = new string[count];
        for (int i = 0; i < count; i++)
        {
            names[i] = TextValue(Ok(Get(Item(collection, i), "Name")));
        }
        return names;
    }

    // -------------------------------------------------------------------------
    // 1. BUG-HRV-165: ADOX.Table.Columns alphabetical order
    // -------------------------------------------------------------------------

    [Fact]
    public void BugHrv165_AdoxTableColumns_AreSortedAlphabetically_WhileDraftAppendKeepsOrderUntilRefresh()
    {
        // evidence/r-q77-lab-ready-gate/adox-columns-order-ado-find-skip-and-relations-order (5b8e327f08.a1 seq 5, 135-156):
        // CREATE TABLE Emp (EmpId LONG ..., DeptId LONG NOT NULL, EName TEXT(40))
        // -> ADOX.Catalog.Tables("Emp").Columns enumerates as ("DeptId", "EmpId", "EName").
        string path = TempPath("w71_adox_cols.accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE Emp (EmpId LONG CONSTRAINT PK_Emp PRIMARY KEY, DeptId LONG NOT NULL, EName TEXT(40))", DbVersion120));
        Ok(Method(db, "Close"));

        AdoConnectionObject cn = OpenAceConnection(path, mode: 3);
        AdoxCatalogObject cat = CreateAdoxCatalog();
        Ok(PutRef(cat, "ActiveConnection", cn));

        DispatchObject tables = Recover<DispatchObject>(Ok(Get(cat, "Tables")));
        DispatchObject emp = Item(tables, "Emp");
        DispatchObject cols = Recover<DispatchObject>(Ok(Get(emp, "Columns")));

        Assert.Equal(3, Int32Value(Ok(Get(cols, "Count"))));
        Assert.Equal(["DeptId", "EmpId", "EName"], ReadIndexedNames(cols, 3));

        // Draft ADOX.Table keeps Columns.Append declaration order until Tables.Refresh() reloads catalog metadata.
        DispatchObject draft = CreateAdoxTable();
        Ok(Put(draft, "Name", "DraftEmp"));
        DispatchObject draftCols = Recover<DispatchObject>(Ok(Get(draft, "Columns")));
        Ok(Method(draftCols, "Append", "ZCol", 3));
        Ok(Method(draftCols, "Append", "ACol", 202, 20));
        Assert.Equal(["ZCol", "ACol"], ReadIndexedNames(draftCols, 2));

        Ok(Method(tables, "Append", draft));
        Assert.Equal(["ZCol", "ACol"], ReadIndexedNames(draftCols, 2));
        Ok(Method(tables, "Refresh"));
        Assert.Equal(["ACol", "ZCol"], ReadIndexedNames(Recover<DispatchObject>(Ok(Get(Item(tables, "DraftEmp"), "Columns"))), 2));
        Ok(Method(cn, "Close"));

        // Underlying persisted DAO TableDef.Fields remains in declaration order ("ZCol", "ACol").
        DatabaseObject daoCheck = OpenDaoPath(path, readOnly: true);
        DispatchObject tds = Recover<DispatchObject>(Ok(Get(daoCheck, "TableDefs")));
        DispatchObject draftTd = Item(tds, "DraftEmp");
        Assert.Equal(["ZCol", "ACol"], ReadIndexedNames(Recover<DispatchObject>(Ok(Get(draftTd, "Fields"))), 2));
        Ok(Method(daoCheck, "Close"));
    }

    // -------------------------------------------------------------------------
    // 2. BUG-HRV-174: DAO Database.Relations collation order
    // -------------------------------------------------------------------------

    [Fact]
    public void BugHrv174_DatabaseRelationsAndQueryDefs_EnumerateInDatabaseCollationOrder()
    {
        // evidence/r-q77-lab-ready-gate/adox-columns-order-ado-find-skip-and-relations-order (5b8e327f08.a1 seq 14-120):
        // Relations created in ACE as M_Rel, {1111...}, _Under, A_Rel enumerate as _Under, {1111...}, A_Rel, M_Rel.
        // Replay the retained ACE 16 file snapshot (seq 64, after-setup-close) directly:
        string acePath = TempPath("w71_ace_q77.accdb");
        File.WriteAllBytes(acePath, ReadKeptSnapshot(
            "r-q77-lab-ready-gate",
            "adox-columns-order-ado-find-skip-and-relations-order",
            "5b8e327f08.a1",
            "after-setup-close"));

        string[] expectedRelations = ["_Under", "{11111111-1111-1111-1111-111111111111}", "A_Rel", "M_Rel"];
        string[] expectedQueries = ["_UnderQry", "{BraceQry}", "A_Qry", "M_Qry"];

        DatabaseObject db = OpenDaoPath(acePath, readOnly: true);
        DispatchObject rels = Recover<DispatchObject>(Ok(Get(db, "Relations")));
        Assert.Equal(4, Int16Value(Ok(Get(rels, "Count"))));
        Assert.Equal(expectedRelations, ReadIndexedNames(rels, 4));
        Assert.Equal(expectedRelations, EnumerateNames(rels));

        DispatchObject qds = Recover<DispatchObject>(Ok(Get(db, "QueryDefs")));
        Assert.Equal(4, Int16Value(Ok(Get(qds, "Count"))));
        Assert.Equal(expectedQueries, ReadIndexedNames(qds, 4));
        Assert.Equal(expectedQueries, EnumerateNames(qds));
        Ok(Method(db, "Close"));

        // Also verify live Relations.Append + Close/Reopen with ASCII names (including leading underscore):
        string path = TempPath("w71_rel_order.accdb");
        DatabaseObject db0 = CreateDaoDatabase(path);
        Ok(Method(db0, "Execute", "CREATE TABLE RelP (Id LONG CONSTRAINT PK_RelP PRIMARY KEY)", DbVersion120));
        Ok(Method(db0, "Execute", "CREATE TABLE RelC (Id LONG CONSTRAINT PK_RelC PRIMARY KEY, P1 LONG, P2 LONG, P3 LONG, P4 LONG)", DbVersion120));

        DispatchObject rels0 = Recover<DispatchObject>(Ok(Get(db0, "Relations")));
        (string RelName, string ForeignCol)[] relDefs =
        [
            ("M_Rel", "P1"),
            ("Z_Rel", "P2"),
            ("_Under", "P3"),
            ("A_Rel", "P4"),
        ];
        foreach ((string relName, string foreignCol) in relDefs)
        {
            DispatchObject rel = Recover<DispatchObject>(Ok(Method(db0, "CreateRelation", relName, "RelP", "RelC", 0)));
            DispatchObject fld = Recover<DispatchObject>(Ok(Method(rel, "CreateField", "Id")));
            Ok(Put(fld, "ForeignName", foreignCol));
            Ok(Method(Recover<DispatchObject>(Ok(Get(rel, "Fields"))), "Append", fld));
            Ok(Method(rels0, "Append", rel));
        }

        // Before Close/Refresh, ACE keeps appended relations in append order
        // (evidence/r-def-cat-txn/create-rel-accdb a26b4fd7f6.a1 calls 25, 36, 47, 55-56);
        // after Close/Reopen (5b8e327f08.a1 calls 66-80), Database.Relations enumerates in database collation order.
        string[] expectedAppendOrder = ["M_Rel", "Z_Rel", "_Under", "A_Rel"];
        string[] expectedAscii = ["_Under", "A_Rel", "M_Rel", "Z_Rel"];
        Assert.Equal(expectedAppendOrder, ReadIndexedNames(rels0, 4));
        Ok(Method(db0, "Close"));

        DatabaseObject dbReopened = OpenDaoPath(path, readOnly: true);
        DispatchObject relsReopened = Recover<DispatchObject>(Ok(Get(dbReopened, "Relations")));
        Assert.Equal(expectedAscii, ReadIndexedNames(relsReopened, 4));
        Assert.Equal(expectedAscii, EnumerateNames(relsReopened));
        Ok(Method(dbReopened, "Close"));
    }

    private static byte[] ReadKeptSnapshot(string folder, string probe, string attemptSuffix, string label)
    {
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "CalcDb.slnx")))
        {
            root = Path.GetDirectoryName(root)!;
        }
        string recordPath = Path.Combine(root, "evidence", folder, probe, $"{folder}.{probe}.{attemptSuffix}.json");
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(recordPath));
        string? currentLabel = null;
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            string kind = ev.GetProperty("event").GetString()!;
            if (kind == "files")
            {
                currentLabel = ev.GetProperty("label").GetString()!;
            }
            else if (kind == "handle"
                && currentLabel == label
                && ev.TryGetProperty("op", out JsonElement op) && op.GetString() == "read"
                && ev.TryGetProperty("bytes", out JsonElement bytesEl))
            {
                return Convert.FromHexString(bytesEl.GetString()!);
            }
        }
        throw new InvalidOperationException($"Kept snapshot '{label}' not found in {recordPath}");
    }

    // -------------------------------------------------------------------------
    // 3. BUG-SMP-095: ADODB.Recordset.Find BOF/EOF + SkipRecords + adBookmarkCurrent(0)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(1)] // Client Static read-only (MemoryRowSource): CursorLocation=3, CursorType=3, LockType=1
    [InlineData(4)] // Client Static batch-optimistic (ClientBatchRowSource): CursorLocation=3, CursorType=3, LockType=4
    public void BugSmp095_AdoClientFind_BofEofMatrix_MatchesAce16(int lockType)
    {
        // evidence/r-q77-lab-ready-gate/adox-columns-order-ado-find-skip-and-relations-order (5b8e327f08.a1 seq 6-11, 163-338)
        string path = TempPath($"w71_find_client_{lockType}.accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE TFind (Id LONG CONSTRAINT PK_TFind PRIMARY KEY, K LONG)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO TFind VALUES (1, 10)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO TFind VALUES (2, 20)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO TFind VALUES (3, 10)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO TFind VALUES (4, 10)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO TFind VALUES (5, 30)", DbVersion120));
        Ok(Method(db, "Close"));

        AdoConnectionObject cn = OpenAceConnection(path, mode: 3);
        AdoRecordsetObject rs = CreateAdoRecordset();
        Ok(Put(rs, "CursorLocation", 3));
        Ok(Method(rs, "Open", "SELECT Id, K FROM TFind ORDER BY Id", cn, 3, lockType, 1));
        DispatchObject idField = Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "Id");

        // 1) BOF + Forward + Start omitted: Skip = 0 -> Id=1, Skip = 1 -> Id=3, Skip = 2 -> Id=3 (seq 169-187)
        foreach ((int skip, int expectedId) in new[] { (0, 1), (1, 3), (2, 3) })
        {
            Ok(Method(rs, "MoveFirst"));
            Ok(Method(rs, "MovePrevious"));
            Ok(Method(rs, "Find", "K = 10", skip, 1));
            Assert.False(BoolValue(Ok(Get(rs, "BOF"))));
            Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
            Assert.Equal(expectedId, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
            Assert.Equal(expectedId, Int32Value(Ok(Get(idField, "Value"))));
        }

        // 2) BOF + Forward + Start = adBookmarkCurrent (0): fails 0x800A0BCD across Skip = 0, 1, 2 (seq 190-208)
        foreach (int skip in new[] { 0, 1, 2 })
        {
            Ok(Method(rs, "MoveFirst"));
            Ok(Method(rs, "MovePrevious"));
            AssertNoCurrentRecordFail(Fail(Method(rs, "Find", "K = 10", skip, 1, 0)));
            Assert.True(BoolValue(Ok(Get(rs, "BOF"))));
            Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
            Assert.Equal(-2, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
        }

        // 3) BOF + Backward + Start omitted: stays at BOF with hr=0 across Skip = 0, 1, 2 (seq 211-229)
        foreach (int skip in new[] { 0, 1, 2 })
        {
            Ok(Method(rs, "MoveFirst"));
            Ok(Method(rs, "MovePrevious"));
            Ok(Method(rs, "Find", "K = 10", skip, -1));
            Assert.True(BoolValue(Ok(Get(rs, "BOF"))));
            Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
            Assert.Equal(-2, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
        }

        // 4) BOF + Backward + Start = adBookmarkCurrent (0): fails 0x800A0BCD across Skip = 0, 1, 2 (seq 232-250)
        foreach (int skip in new[] { 0, 1, 2 })
        {
            Ok(Method(rs, "MoveFirst"));
            Ok(Method(rs, "MovePrevious"));
            AssertNoCurrentRecordFail(Fail(Method(rs, "Find", "K = 10", skip, -1, 0)));
            Assert.True(BoolValue(Ok(Get(rs, "BOF"))));
            Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
            Assert.Equal(-2, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
        }

        // 5) EOF + Backward + Start omitted: Skip = 0 -> Id=4, Skip = 1 -> Id=4, Skip = 2 -> Id=3 (seq 253-271)
        foreach ((int skip, int expectedId) in new[] { (0, 4), (1, 4), (2, 3) })
        {
            Ok(Method(rs, "MoveLast"));
            Ok(Method(rs, "MoveNext"));
            Ok(Method(rs, "Find", "K = 10", skip, -1));
            Assert.False(BoolValue(Ok(Get(rs, "BOF"))));
            Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
            Assert.Equal(expectedId, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
            Assert.Equal(expectedId, Int32Value(Ok(Get(idField, "Value"))));
        }

        // 6) EOF + Backward + Start = adBookmarkCurrent (0): fails 0x800A0BCD across Skip = 0, 1, 2 (seq 274-292)
        foreach (int skip in new[] { 0, 1, 2 })
        {
            Ok(Method(rs, "MoveLast"));
            Ok(Method(rs, "MoveNext"));
            AssertNoCurrentRecordFail(Fail(Method(rs, "Find", "K = 10", skip, -1, 0)));
            Assert.False(BoolValue(Ok(Get(rs, "BOF"))));
            Assert.True(BoolValue(Ok(Get(rs, "EOF"))));
            Assert.Equal(-3, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
        }

        // 7) EOF + Forward + Start omitted: stays at EOF with hr=0 across Skip = 0, 1, 2 (seq 295-313)
        foreach (int skip in new[] { 0, 1, 2 })
        {
            Ok(Method(rs, "MoveLast"));
            Ok(Method(rs, "MoveNext"));
            Ok(Method(rs, "Find", "K = 10", skip, 1));
            Assert.False(BoolValue(Ok(Get(rs, "BOF"))));
            Assert.True(BoolValue(Ok(Get(rs, "EOF"))));
            Assert.Equal(-3, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
        }

        // 8) EOF + Forward + Start = adBookmarkCurrent (0): fails 0x800A0BCD across Skip = 0, 1, 2 (seq 316-334)
        foreach (int skip in new[] { 0, 1, 2 })
        {
            Ok(Method(rs, "MoveLast"));
            Ok(Method(rs, "MoveNext"));
            AssertNoCurrentRecordFail(Fail(Method(rs, "Find", "K = 10", skip, 1, 0)));
            Assert.False(BoolValue(Ok(Get(rs, "BOF"))));
            Assert.True(BoolValue(Ok(Get(rs, "EOF"))));
            Assert.Equal(-3, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
        }

        Ok(Method(rs, "Close"));
        Ok(Method(cn, "Close"));
    }

    [Fact]
    public void BugSmp095_AdoServerKeysetFind_BofEofMatrix_MatchesAce16()
    {
        // evidence/r-q77-lab-ready-gate/adox-columns-order-ado-find-skip-and-relations-order (5b8e327f08.a1 seq 340-370)
        string path = TempPath("w71_find_server.accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE TFind (Id LONG CONSTRAINT PK_TFind PRIMARY KEY, K LONG)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO TFind VALUES (1, 10)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO TFind VALUES (2, 20)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO TFind VALUES (3, 10)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO TFind VALUES (4, 10)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO TFind VALUES (5, 30)", DbVersion120));
        Ok(Method(db, "Close"));

        AdoConnectionObject cn = OpenAceConnection(path, mode: 1);
        AdoRecordsetObject rss = CreateAdoRecordset();
        Ok(Put(rss, "CursorLocation", 2));
        Ok(Method(rss, "Open", "SELECT Id, K FROM TFind ORDER BY Id", cn, 1, 1, 1));
        DispatchObject idField = Item(Recover<DispatchObject>(Ok(Get(rss, "Fields"))), "Id");

        // BOF + Forward + Start omitted: Skip = 0 -> Id=1, Skip = 1 -> Id=3 (seq 344-355)
        foreach ((int skip, int expectedId) in new[] { (0, 1), (1, 3) })
        {
            Ok(Method(rss, "MoveFirst"));
            Ok(Method(rss, "MovePrevious"));
            Ok(Method(rss, "Find", "K = 10", skip, 1));
            Assert.False(BoolValue(Ok(Get(rss, "BOF"))));
            Assert.False(BoolValue(Ok(Get(rss, "EOF"))));
            Assert.Equal(expectedId, Int32Value(Ok(Get(idField, "Value"))));
        }

        // EOF + Backward + Start omitted: Skip = 0 -> Id=4, Skip = 1 -> Id=4 (seq 356-367)
        foreach ((int skip, int expectedId) in new[] { (0, 4), (1, 4) })
        {
            Ok(Method(rss, "MoveLast"));
            Ok(Method(rss, "MoveNext"));
            Ok(Method(rss, "Find", "K = 10", skip, -1));
            Assert.False(BoolValue(Ok(Get(rss, "BOF"))));
            Assert.False(BoolValue(Ok(Get(rss, "EOF"))));
            Assert.Equal(expectedId, Int32Value(Ok(Get(idField, "Value"))));
        }

        // Server Keyset explicit Start = adBookmarkCurrent (0) at BOF and EOF fails 0x800A0BCD
        Ok(Method(rss, "MoveFirst"));
        Ok(Method(rss, "MovePrevious"));
        AssertNoCurrentRecordFail(Fail(Method(rss, "Find", "K = 10", 0, 1, 0)));
        Assert.True(BoolValue(Ok(Get(rss, "BOF"))));

        // BOF + Backward + Start omitted stays BOF (hr = 0)
        Ok(Method(rss, "Find", "K = 10", 0, -1));
        Assert.True(BoolValue(Ok(Get(rss, "BOF"))));
        Assert.False(BoolValue(Ok(Get(rss, "EOF"))));

        Ok(Method(rss, "MoveLast"));
        Ok(Method(rss, "MoveNext"));
        AssertNoCurrentRecordFail(Fail(Method(rss, "Find", "K = 10", 0, -1, 0)));
        Assert.True(BoolValue(Ok(Get(rss, "EOF"))));

        // EOF + Forward + Start omitted stays EOF (hr = 0)
        Ok(Method(rss, "Find", "K = 10", 0, 1));
        Assert.False(BoolValue(Ok(Get(rss, "BOF"))));
        Assert.True(BoolValue(Ok(Get(rss, "EOF"))));

        Ok(Method(rss, "Close"));
        Ok(Method(cn, "Close"));
    }

    private static void AssertNoCurrentRecordFail(Failure failure)
    {
        Assert.Equal(unchecked((int)0x800A0BCD), failure.Scode);
        Assert.Equal("ADODB.Recordset", failure.Source);
        Assert.True(failure.PublishesErrorInfo);
    }
}
