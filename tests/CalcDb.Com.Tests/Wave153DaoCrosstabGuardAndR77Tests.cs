using System.Text.Json;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using AdoxCatalogObject = CalcDb.Com.Ado.AdoxCatalogObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 153 Track 2 tests covering:
/// <list type="bullet">
/// <item>Wave 152 Track 1 Gate 4 Finding 1 companion guard: refusing crosstab <c>PARAMETERS</c> on Jet 4 MDB
/// <c>CreateQueryDef</c> and on <c>QueryDef.SQL</c> put (<c>NotModelled.QueryDefCrosstabParameters</c>;
/// <c>evidence/r-sql-2-3/create-sel-accdb</c>).</item>
/// <item>Full COM replay of <c>evidence/r-q77-lab-ready-gate/adox-columns-order-ado-find-skip-and-relations-order</c>
/// (<c>5b8e327f08.a1</c> calls 65-340 against retained <c>after-setup-close</c> snapshot + live <c>CreateQueryDef</c>
/// braced/underscore names).</item>
/// <item>COM fixes and full replay of <c>evidence/r-q77-lab-ready-gate/querydef-action-params-tabledefs-append-and-ansi92-ddl</c>
/// (<c>d131660665.a1</c>): action <c>QueryDef</c> parameter execution + <c>Byte</c> parameter <c>Size</c>/bounds,
/// ACCDB draft <c>Field.Attributes = 17</c> (<c>dbFixedField | dbAutoIncrField</c>) on <c>TableDefs.Append</c>, and
/// ADO ANSI-92 DDL <c>AnsiT1</c> with <c>NCHAR(10)</c> surfacing <c>adWChar</c> (<c>130</c>) on Client Static ReadOnly
/// plus negative boundaries.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave153DaoCrosstabGuardAndR77Tests : ComManagedTestBase
{
    private AdoxCatalogObject CreateAdoxCatalog()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoxCatalogObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        return (AdoxCatalogObject)Recover<DispatchObject>(CallResult.OfScalar(VarType.Dispatch, ptr));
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
    // 1. Wave 152 Track 1 Gate 4 Finding 1 companion guard:
    //    crosstab PARAMETERS refused on Jet 4 MDB CreateQueryDef and QueryDef.SQL put
    // -------------------------------------------------------------------------

    [Fact]
    public void CrosstabParameters_AdmittedOnAccdbCreateQueryDef_RefusedOnMdbAndSqlPut()
    {
        // evidence/r-sql-2-3/create-sel-accdb (QXtab): crosstab PARAMETERS is recorded for ACCDB CreateQueryDef only.
        const string xtabParamSql = "PARAMETERS pMin Long; TRANSFORM Sum(Amt) AS SA SELECT Grp FROM S WHERE Amt >= pMin GROUP BY Grp PIVOT Piv;";
        const string xtabPlainSql = "TRANSFORM Sum(Amt) AS SA SELECT Grp FROM S GROUP BY Grp PIVOT Piv;";

        string accdbPath = TempPath("w153_xtab_param.accdb");
        DatabaseObject accdb = CreateDaoDatabase(accdbPath, DbVersion120);
        Ok(Method(accdb, "Execute", "CREATE TABLE S (Grp TEXT(10), Piv TEXT(10), Amt LONG)", DbVersion120));

        // ACCDB CreateQueryDef admits crosstab PARAMETERS (same-session Type is 0 until reopen, r-cat-1b/qd-sql-change-type-tracking).
        QueryDefObject qAccdb = Recover<QueryDefObject>(Ok(Method(accdb, "CreateQueryDef", "QXtabP", xtabParamSql)));
        Assert.Equal((short)0, Int16Value(Ok(Get(qAccdb, "Type"))));

        // ACCDB QueryDef.SQL put refuses crosstab PARAMETERS with NotModelled.QueryDefCrosstabParameters.
        QueryDefObject qPlain = Recover<QueryDefObject>(Ok(Method(accdb, "CreateQueryDef", "QPlain", "SELECT Grp FROM S;")));
        Failure accdbSqlPutFail = Fail(Put(qPlain, "SQL", xtabParamSql));
        Assert.Equal(FailureKind.NotModelled, accdbSqlPutFail.Kind);
        Assert.StartsWith("NotModelled.QueryDefCrosstabParameters:", accdbSqlPutFail.Description);
        Assert.Contains("evidence/r-sql-2-3/create-sel-accdb", accdbSqlPutFail.Description);

        // Plain non-parameterized crosstab QueryDef.SQL put stays admitted on ACCDB (evidence/r-cat-1/sql-round-trip).
        Ok(Put(qPlain, "SQL", xtabPlainSql));
        Ok(Method(accdb, "Close"));

        // Reopen ACCDB and confirm both QXtabP and QPlain persisted as dbQCrosstab (16).
        DatabaseObject accdbReopened = OpenDaoPath(accdbPath, readOnly: true);
        DispatchObject accdbQds = Recover<DispatchObject>(Ok(Get(accdbReopened, "QueryDefs")));
        Assert.Equal((short)16, Int16Value(Ok(Get(Item(accdbQds, "QXtabP"), "Type"))));
        Assert.Equal((short)16, Int16Value(Ok(Get(Item(accdbQds, "QPlain"), "Type"))));
        Ok(Method(accdbReopened, "Close"));

        // Jet 4 MDB CreateQueryDef refuses crosstab PARAMETERS with NotModelled.QueryDefCrosstabParametersMdb.
        string mdbPath = TempPath("w153_xtab_param.mdb");
        DatabaseObject mdb = CreateDaoDatabase(mdbPath, DbVersion40);
        Ok(Method(mdb, "Execute", "CREATE TABLE S (Grp TEXT(10), Piv TEXT(10), Amt LONG)", DbVersion120));

        Failure mdbCreateFail = Fail(Method(mdb, "CreateQueryDef", "QXtabP", xtabParamSql));
        Assert.Equal(FailureKind.NotModelled, mdbCreateFail.Kind);
        Assert.StartsWith("NotModelled.QueryDefCrosstabParametersMdb:", mdbCreateFail.Description);
        Assert.Contains("evidence/r-sql-2-3/create-sel-accdb", mdbCreateFail.Description);

        // Jet 4 MDB QueryDef.SQL put also refuses crosstab PARAMETERS with NotModelled.QueryDefCrosstabParameters.
        QueryDefObject qMdb = Recover<QueryDefObject>(Ok(Method(mdb, "CreateQueryDef", "QMdbPlain", "SELECT Grp FROM S;")));
        Failure mdbSqlPutFail = Fail(Put(qMdb, "SQL", xtabParamSql));
        Assert.Equal(FailureKind.NotModelled, mdbSqlPutFail.Kind);
        Assert.StartsWith("NotModelled.QueryDefCrosstabParameters:", mdbSqlPutFail.Description);
        Assert.Contains("evidence/r-sql-2-3/create-sel-accdb", mdbSqlPutFail.Description);
        Ok(Method(mdb, "Close"));
    }

    // -------------------------------------------------------------------------
    // 2. r-q77-lab-ready-gate/adox-columns-order-ado-find-skip-and-relations-order
    //    (5b8e327f08.a1): full post-setup replay against kept after-setup-close
    // -------------------------------------------------------------------------

    [Fact]
    public void R77_AdoxColumnsAdoFindAndRelationsOrder_FullReplayFromKeptSnapshot_MatchesAce16()
    {
        // evidence/r-q77-lab-ready-gate/adox-columns-order-ado-find-skip-and-relations-order (5b8e327f08.a1 calls 65-340)
        string path = TempPath("w153_q77_q3.accdb");
        File.WriteAllBytes(path, ReadKeptSnapshot(
            "r-q77-lab-ready-gate",
            "adox-columns-order-ado-find-skip-and-relations-order",
            "5b8e327f08.a1",
            "after-setup-close"));

        // Steps 65-99: DAO Relations and QueryDefs collation order
        DatabaseObject db = OpenDaoPath(path, readOnly: true);
        DispatchObject rels = Recover<DispatchObject>(Ok(Get(db, "Relations")));
        Assert.Equal((short)4, Int16Value(Ok(Get(rels, "Count"))));
        string[] expectedRelations = ["_Under", "{11111111-1111-1111-1111-111111111111}", "A_Rel", "M_Rel"];
        Assert.Equal(expectedRelations, ReadIndexedNames(rels, 4));
        Assert.Equal(expectedRelations, EnumerateNames(rels));

        DispatchObject qds = Recover<DispatchObject>(Ok(Get(db, "QueryDefs")));
        Assert.Equal((short)4, Int16Value(Ok(Get(qds, "Count"))));
        string[] expectedQueries = ["_UnderQry", "{BraceQry}", "A_Qry", "M_Qry"];
        Assert.Equal(expectedQueries, ReadIndexedNames(qds, 4));
        Assert.Equal(expectedQueries, EnumerateNames(qds));
        Ok(Method(db, "Close"));

        // Steps 100-127: ADOX.Catalog.Tables("Emp").Columns alphabetical order
        AdoConnectionObject cn = OpenAceConnection(path, mode: 1);
        AdoxCatalogObject cat = CreateAdoxCatalog();
        Ok(PutRef(cat, "ActiveConnection", cn));
        DispatchObject cols = Recover<DispatchObject>(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(cat, "Tables"))), "Emp"), "Columns")));
        Assert.Equal(3, Int32Value(Ok(Get(cols, "Count"))));
        Assert.Equal(["DeptId", "EmpId", "EName"], ReadIndexedNames(cols, 3));

        // Steps 128-304: ADODB.Recordset Client Static (3, 3, 1) 24-case BOF/EOF Find matrix
        AdoRecordsetObject rs = CreateAdoRecordset();
        Ok(Put(rs, "CursorLocation", 3));
        Ok(Method(rs, "Open", "SELECT Id, K FROM TFind ORDER BY Id", cn, 3, 1, 1));
        DispatchObject idField = Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "Id");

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
        foreach (int skip in new[] { 0, 1, 2 })
        {
            Ok(Method(rs, "MoveFirst"));
            Ok(Method(rs, "MovePrevious"));
            Failure findFail = Fail(Method(rs, "Find", "K = 10", skip, 1, 0));
            Assert.Equal(unchecked((int)0x800A0BCD), findFail.Scode);
            Assert.Equal("ADODB.Recordset", findFail.Source);
            Assert.Equal(-2, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
            Failure valFail = Fail(Get(idField, "Value"));
            Assert.Equal(unchecked((int)0x800A0BCD), valFail.Scode);
            Assert.Equal("ADODB.Field", valFail.Source);
        }
        foreach (int skip in new[] { 0, 1, 2 })
        {
            Ok(Method(rs, "MoveFirst"));
            Ok(Method(rs, "MovePrevious"));
            Ok(Method(rs, "Find", "K = 10", skip, -1));
            Assert.True(BoolValue(Ok(Get(rs, "BOF"))));
            Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
            Assert.Equal(-2, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
            Failure valFail = Fail(Get(idField, "Value"));
            Assert.Equal(unchecked((int)0x800A0BCD), valFail.Scode);
            Assert.Equal("ADODB.Field", valFail.Source);
        }
        foreach (int skip in new[] { 0, 1, 2 })
        {
            Ok(Method(rs, "MoveFirst"));
            Ok(Method(rs, "MovePrevious"));
            Failure findFail = Fail(Method(rs, "Find", "K = 10", skip, -1, 0));
            Assert.Equal(unchecked((int)0x800A0BCD), findFail.Scode);
            Assert.Equal("ADODB.Recordset", findFail.Source);
            Assert.Equal(-2, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
            Failure valFail = Fail(Get(idField, "Value"));
            Assert.Equal(unchecked((int)0x800A0BCD), valFail.Scode);
            Assert.Equal("ADODB.Field", valFail.Source);
        }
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
        foreach (int skip in new[] { 0, 1, 2 })
        {
            Ok(Method(rs, "MoveLast"));
            Ok(Method(rs, "MoveNext"));
            Failure findFail = Fail(Method(rs, "Find", "K = 10", skip, -1, 0));
            Assert.Equal(unchecked((int)0x800A0BCD), findFail.Scode);
            Assert.Equal("ADODB.Recordset", findFail.Source);
            Assert.Equal(-3, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
            Failure valFail = Fail(Get(idField, "Value"));
            Assert.Equal(unchecked((int)0x800A0BCD), valFail.Scode);
            Assert.Equal("ADODB.Field", valFail.Source);
        }
        foreach (int skip in new[] { 0, 1, 2 })
        {
            Ok(Method(rs, "MoveLast"));
            Ok(Method(rs, "MoveNext"));
            Ok(Method(rs, "Find", "K = 10", skip, 1));
            Assert.False(BoolValue(Ok(Get(rs, "BOF"))));
            Assert.True(BoolValue(Ok(Get(rs, "EOF"))));
            Assert.Equal(-3, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
            Failure valFail = Fail(Get(idField, "Value"));
            Assert.Equal(unchecked((int)0x800A0BCD), valFail.Scode);
            Assert.Equal("ADODB.Field", valFail.Source);
        }
        foreach (int skip in new[] { 0, 1, 2 })
        {
            Ok(Method(rs, "MoveLast"));
            Ok(Method(rs, "MoveNext"));
            Failure findFail = Fail(Method(rs, "Find", "K = 10", skip, 1, 0));
            Assert.Equal(unchecked((int)0x800A0BCD), findFail.Scode);
            Assert.Equal("ADODB.Recordset", findFail.Source);
            Assert.Equal(-3, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
            Failure valFail = Fail(Get(idField, "Value"));
            Assert.Equal(unchecked((int)0x800A0BCD), valFail.Scode);
            Assert.Equal("ADODB.Field", valFail.Source);
        }
        Ok(Method(rs, "Close"));

        // Steps 305-338: ADODB.Recordset Server Keyset (2, 1, 1) 4-case BOF/EOF subset
        AdoRecordsetObject rss = CreateAdoRecordset();
        Ok(Put(rss, "CursorLocation", 2));
        Ok(Method(rss, "Open", "SELECT Id, K FROM TFind ORDER BY Id", cn, 1, 1, 1));
        DispatchObject rssId = Item(Recover<DispatchObject>(Ok(Get(rss, "Fields"))), "Id");

        foreach ((int skip, int expectedId) in new[] { (0, 1), (1, 3) })
        {
            Ok(Method(rss, "MoveFirst"));
            Ok(Method(rss, "MovePrevious"));
            Ok(Method(rss, "Find", "K = 10", skip, 1));
            Assert.Equal(expectedId, Int32Value(Ok(Get(rssId, "Value"))));
        }
        foreach ((int skip, int expectedId) in new[] { (0, 4), (1, 4) })
        {
            Ok(Method(rss, "MoveLast"));
            Ok(Method(rss, "MoveNext"));
            Ok(Method(rss, "Find", "K = 10", skip, -1));
            Assert.Equal(expectedId, Int32Value(Ok(Get(rssId, "Value"))));
        }
        Ok(Method(rss, "Close"));
        Ok(Method(cn, "Close"));

        // Live CreateQueryDef braced/underscore names + Close/Reopen collation order (5b8e327f08.a1 seq 52-59, 95-121)
        string liveQdPath = TempPath("w153_q77_q3_liveqd.accdb");
        DatabaseObject liveDb = CreateDaoDatabase(liveQdPath, DbVersion120);
        Ok(Method(liveDb, "Execute", "CREATE TABLE Emp (EmpId LONG CONSTRAINT PK_Emp PRIMARY KEY)", DbVersion120));
        Ok(Method(liveDb, "CreateQueryDef", "M_Qry", "SELECT EmpId FROM Emp"));
        Ok(Method(liveDb, "CreateQueryDef", "{BraceQry}", "SELECT EmpId FROM Emp"));
        Ok(Method(liveDb, "CreateQueryDef", "_UnderQry", "SELECT EmpId FROM Emp"));
        Ok(Method(liveDb, "CreateQueryDef", "A_Qry", "SELECT EmpId FROM Emp"));
        Ok(Method(liveDb, "Close"));

        DatabaseObject liveReopened = OpenDaoPath(liveQdPath, readOnly: true);
        DispatchObject liveQds = Recover<DispatchObject>(Ok(Get(liveReopened, "QueryDefs")));
        Assert.Equal(expectedQueries, ReadIndexedNames(liveQds, 4));
        Ok(Method(liveReopened, "Close"));
    }

    // -------------------------------------------------------------------------
    // 3. r-q77-lab-ready-gate/querydef-action-params-tabledefs-append-and-ansi92-ddl
    //    (d131660665.a1): Part 1 (QueryDef action params & Byte param),
    //    Part 2 (draft Field.Attributes = 17 on ACCDB TableDefs.Append),
    //    Part 3 (ADO ANSI-92 DDL AnsiT1 + adWChar 130 + DAO readback)
    // -------------------------------------------------------------------------

    [Fact]
    public void R77_QueryDefActionParamsAndByteParameter_MatchesAce16()
    {
        // evidence/r-q77-lab-ready-gate/querydef-action-params-tabledefs-append-and-ansi92-ddl (d131660665.a1 calls 3-76)
        string path = TempPath("w153_q77_qd.accdb");
        DatabaseObject dqd = CreateDaoDatabase(path, DbVersion120);
        Ok(Method(dqd, "Execute", "CREATE TABLE TQ (Id LONG CONSTRAINT PK_TQ PRIMARY KEY, B BYTE, Tag TEXT(20))", DbVersion120));

        // QInsP: parameterized INSERT
        QueryDefObject qins = Recover<QueryDefObject>(Ok(Method(
            dqd, "CreateQueryDef", "QInsP",
            "PARAMETERS pId Long, pB Byte, pTag Text(20); INSERT INTO TQ (Id, B, Tag) VALUES ([pId], [pB], [pTag])")));
        DispatchObject qinsp = Recover<DispatchObject>(Ok(Get(qins, "Parameters")));
        Assert.Equal((short)3, Int16Value(Ok(Get(qinsp, "Count"))));
        (string Name, short Type, short Dir)[] expectedExplicit = [("pId", 4, 1), ("pB", 2, 1), ("pTag", 10, 1)];
        for (int i = 0; i < expectedExplicit.Length; i++)
        {
            DispatchObject p = Item(qinsp, i);
            Assert.Equal(expectedExplicit[i].Name, TextValue(Ok(Get(p, "Name"))));
            Assert.Equal(expectedExplicit[i].Type, Int16Value(Ok(Get(p, "Type"))));
            Assert.Equal(expectedExplicit[i].Dir, Int16Value(Ok(Get(p, "Direction"))));
        }
        DispatchObject piId = Item(qinsp, "pId");
        DispatchObject piB = Item(qinsp, "pB");
        DispatchObject piTag = Item(qinsp, "pTag");
        Ok(Put(piId, "Value", 1));
        Ok(Put(piB, "Value", 42));
        Ok(Put(piTag, "Value", "row1"));
        Ok(Method(qins, "Execute", 128));
        Assert.Equal(1, Int32Value(Ok(Get(qins, "RecordsAffected"))));
        Ok(Put(piId, "Value", 2));
        Ok(Put(piB, "Value", 255));
        Ok(Put(piTag, "Value", "row2"));
        Ok(Method(qins, "Execute", 128));
        Assert.Equal(1, Int32Value(Ok(Get(qins, "RecordsAffected"))));

        // QDelP: parameterized DELETE
        QueryDefObject qdel = Recover<QueryDefObject>(Ok(Method(
            dqd, "CreateQueryDef", "QDelP",
            "PARAMETERS pB Byte; DELETE FROM TQ WHERE B = [pB]")));
        DispatchObject pdB = Item(Recover<DispatchObject>(Ok(Get(qdel, "Parameters"))), "pB");
        Assert.Equal((short)2, Int16Value(Ok(Get(pdB, "Type"))));
        Ok(Put(pdB, "Value", 42));
        Ok(Method(qdel, "Execute", 128));
        Assert.Equal(1, Int32Value(Ok(Get(qdel, "RecordsAffected"))));

        // QInsImp: implicit bracketed parameters resolved without brackets
        QueryDefObject qimp = Recover<QueryDefObject>(Ok(Method(
            dqd, "CreateQueryDef", "QInsImp",
            "INSERT INTO TQ (Id, B, Tag) VALUES ([pId], [pB], [pTag])")));
        DispatchObject qimpp = Recover<DispatchObject>(Ok(Get(qimp, "Parameters")));
        Assert.Equal((short)3, Int16Value(Ok(Get(qimpp, "Count"))));
        string[] expectedImplicitNames = ["[pId]", "[pB]", "[pTag]"];
        for (int i = 0; i < expectedImplicitNames.Length; i++)
        {
            DispatchObject p = Item(qimpp, i);
            Assert.Equal(expectedImplicitNames[i], TextValue(Ok(Get(p, "Name"))));
            Assert.Equal((short)10, Int16Value(Ok(Get(p, "Type"))));
            Assert.Equal((short)1, Int16Value(Ok(Get(p, "Direction"))));
        }
        Ok(Put(Item(qimpp, "pId"), "Value", 3));
        Ok(Put(Item(qimpp, "pB"), "Value", 77));
        Ok(Put(Item(qimpp, "pTag"), "Value", "imp"));
        Ok(Method(qimp, "Execute", 128));
        Assert.Equal(1, Int32Value(Ok(Get(qimp, "RecordsAffected"))));

        // Temp QueryDef with PARAMETERS p Byte: Field(0).Type = 2, Size = 1, Value = VT_UI1 255; 256 / -1 -> DAO 3421
        QueryDefObject qpb = Recover<QueryDefObject>(Ok(Method(
            dqd, "CreateQueryDef", "",
            "PARAMETERS p Byte; SELECT p AS POut, Id, B FROM TQ WHERE B = p")));
        DispatchObject pbP = Item(Recover<DispatchObject>(Ok(Get(qpb, "Parameters"))), "p");
        Assert.Equal((short)2, Int16Value(Ok(Get(pbP, "Type"))));
        Ok(Put(pbP, "Value", 255));
        SelectRecordsetObject rqpb = Recover<SelectRecordsetObject>(Ok(Method(qpb, "OpenRecordset", DbOpenSnapshot)));
        DispatchObject rqpbf = Recover<DispatchObject>(Ok(Get(rqpb, "Fields")));
        DispatchObject rqpbf0 = Item(rqpbf, 0);
        Assert.Equal((short)2, Int16Value(Ok(Get(rqpbf0, "Type"))));
        Assert.Equal(1, Int32Value(Ok(Get(rqpbf0, "Size"))));
        CallResult pOut = Ok(Get(rqpbf0, "Value"));
        Assert.Equal(VarType.UI1, (VarType)pOut.Scalar.Vt);
        Assert.Equal(255, (byte)pOut.Scalar.Int64);
        Assert.Equal(2, Int32Value(Ok(Get(Item(rqpbf, 1), "Value"))));
        CallResult bCol = Ok(Get(Item(rqpbf, 2), "Value"));
        Assert.Equal(VarType.UI1, (VarType)bCol.Scalar.Vt);
        Assert.Equal(255, (byte)bCol.Scalar.Int64);
        Ok(Method(rqpb, "Close"));

        foreach (int outOfRange in new[] { 256, -1 })
        {
            Failure f = Fail(Put(pbP, "Value", outOfRange));
            Assert.Equal(3421, f.Number);
            Assert.Equal(unchecked((int)0x800A0D5D), f.Scode);
            Assert.Equal("DAO.Parameter", f.Source);
            Assert.False(f.PublishesErrorInfo);
        }
        Ok(Method(qpb, "Close"));
        Ok(Method(dqd, "Close"));
    }

    [Fact]
    public void R77_DraftFieldAttributes17_AdmittedOnAccdbTableDefsAppend_RefusedOnMdbAndInvalidTypes()
    {
        // evidence/r-q77-lab-ready-gate/querydef-action-params-tabledefs-append-and-ansi92-ddl (d131660665.a1 calls 225-249):
        // Shared ACCDB TableDefs.Append with 6 scalar+Counter (Attributes=17) fields and PrimaryKey index succeeds.
        string accdbPath = TempPath("w153_q77_attrs17.accdb");
        DatabaseObject d0 = CreateDaoDatabase(accdbPath, DbVersion120);
        Ok(Method(d0, "Close"));

        DatabaseObject dsh = OpenDaoPath(accdbPath, readOnly: false);
        DispatchObject tdsh = Recover<DispatchObject>(Ok(Get(dsh, "TableDefs")));
        DispatchObject ts1 = Recover<DispatchObject>(Ok(Method(dsh, "CreateTableDef", "T1Ix")));
        DispatchObject ts1f = Recover<DispatchObject>(Ok(Get(ts1, "Fields")));
        DispatchObject idField = Recover<DispatchObject>(Ok(Method(ts1, "CreateField", "Id", 4)));
        Ok(Put(idField, "Attributes", 17));
        Ok(Method(ts1f, "Append", idField));
        Ok(Method(ts1f, "Append", Recover<DispatchObject>(Ok(Method(ts1, "CreateField", "B", 2)))));
        Ok(Method(ts1f, "Append", Recover<DispatchObject>(Ok(Method(ts1, "CreateField", "S", 3)))));
        Ok(Method(ts1f, "Append", Recover<DispatchObject>(Ok(Method(ts1, "CreateField", "D", 7)))));
        Ok(Method(ts1f, "Append", Recover<DispatchObject>(Ok(Method(ts1, "CreateField", "Dt", 8)))));
        Ok(Method(ts1f, "Append", Recover<DispatchObject>(Ok(Method(ts1, "CreateField", "T", 10, 30)))));

        DispatchObject ts1ixs = Recover<DispatchObject>(Ok(Get(ts1, "Indexes")));
        DispatchObject pk = Recover<DispatchObject>(Ok(Method(ts1, "CreateIndex", "PrimaryKey")));
        Ok(Put(pk, "Primary", true));
        Ok(Put(pk, "Unique", true));
        DispatchObject pkf = Recover<DispatchObject>(Ok(Get(pk, "Fields")));
        Ok(Method(pkf, "Append", Recover<DispatchObject>(Ok(Method(pk, "CreateField", "Id")))));
        Ok(Method(ts1ixs, "Append", pk));
        Ok(Method(tdsh, "Append", ts1));

        // Negative boundary 1: ACCDB draft dbText with Attributes=17 stays refused (NotModelled.DraftFieldAttributesAppend).
        DispatchObject badTextTd = Recover<DispatchObject>(Ok(Method(dsh, "CreateTableDef", "TBadTxt17")));
        DispatchObject badTextFld = Recover<DispatchObject>(Ok(Method(badTextTd, "CreateField", "C", 10, 20)));
        Ok(Put(badTextFld, "Attributes", 17));
        Ok(Method(Recover<DispatchObject>(Ok(Get(badTextTd, "Fields"))), "Append", badTextFld));
        Failure badTextFail = Fail(Method(tdsh, "Append", badTextTd));
        Assert.Equal(FailureKind.NotModelled, badTextFail.Kind);
        Assert.StartsWith("NotModelled.DraftFieldAttributesAppend:", badTextFail.Description);

        // Negative boundary 2: ACCDB draft dbByte with Attributes=17 stays refused (NotModelled.DraftFieldAutoIncrInvalidTypeAppend).
        DispatchObject badByteTd = Recover<DispatchObject>(Ok(Method(dsh, "CreateTableDef", "TBadByte17")));
        DispatchObject badByteFld = Recover<DispatchObject>(Ok(Method(badByteTd, "CreateField", "C", 2)));
        Ok(Put(badByteFld, "Attributes", 17));
        Ok(Method(Recover<DispatchObject>(Ok(Get(badByteTd, "Fields"))), "Append", badByteFld));
        Failure badByteFail = Fail(Method(tdsh, "Append", badByteTd));
        Assert.Equal(FailureKind.NotModelled, badByteFail.Kind);
        Assert.StartsWith("NotModelled.DraftFieldAutoIncrInvalidTypeAppend:", badByteFail.Description);

        // Negative boundary 3: attached TableDef.Fields.Append with Attributes=17 stays refused.
        DispatchObject liveT1 = Item(tdsh, "T1Ix");
        DispatchObject attachedAuto = Recover<DispatchObject>(Ok(Method(liveT1, "CreateField", "ExtraId", 4)));
        Ok(Put(attachedAuto, "Attributes", 17));
        Failure attachedFail = Fail(Method(Recover<DispatchObject>(Ok(Get(liveT1, "Fields"))), "Append", attachedAuto));
        Assert.Equal(FailureKind.NotImplemented, attachedFail.Kind);
        Ok(Method(dsh, "Close"));

        // Reopen and confirm Id persisted as AutoNumber (Attributes = 17) with PrimaryKey index.
        DatabaseObject reopened = OpenDaoPath(accdbPath, readOnly: true);
        DispatchObject rt1 = Item(Recover<DispatchObject>(Ok(Get(reopened, "TableDefs"))), "T1Ix");
        DispatchObject rt1Id = Item(Recover<DispatchObject>(Ok(Get(rt1, "Fields"))), "Id");
        Assert.Equal((short)4, Int16Value(Ok(Get(rt1Id, "Type"))));
        Assert.Equal(17, Int32Value(Ok(Get(rt1Id, "Attributes"))));
        DispatchObject rt1Pk = Item(Recover<DispatchObject>(Ok(Get(rt1, "Indexes"))), "PrimaryKey");
        Assert.True(BoolValue(Ok(Get(rt1Pk, "Primary"))));
        Assert.True(BoolValue(Ok(Get(rt1Pk, "Unique"))));
        Ok(Method(reopened, "Close"));

        // Negative boundary 4: Jet 4 MDB draft dbLong with Attributes=17 stays refused (NotModelled.DraftFieldAttributesAppend).
        string mdbPath = TempPath("w153_q77_attrs17.mdb");
        DatabaseObject mdb = CreateDaoDatabase(mdbPath, DbVersion40);
        DispatchObject mdbTds = Recover<DispatchObject>(Ok(Get(mdb, "TableDefs")));
        DispatchObject mdbTd = Recover<DispatchObject>(Ok(Method(mdb, "CreateTableDef", "TMdb17")));
        DispatchObject mdbId = Recover<DispatchObject>(Ok(Method(mdbTd, "CreateField", "Id", 4)));
        Ok(Put(mdbId, "Attributes", 17));
        Ok(Method(Recover<DispatchObject>(Ok(Get(mdbTd, "Fields"))), "Append", mdbId));
        Failure mdbFail = Fail(Method(mdbTds, "Append", mdbTd));
        Assert.Equal(FailureKind.NotModelled, mdbFail.Kind);
        Assert.StartsWith("NotModelled.DraftFieldAttributesAppend:", mdbFail.Description);

        // Negative boundary 5 (Gate 4 Finding 4): ACCDB-created draft dbLong with Attributes=17 appended to a Jet 4 MDB TableDef stays refused.
        DatabaseObject accdbSrc = OpenDaoPath(accdbPath, readOnly: false);
        DispatchObject accdbDraftTd = Recover<DispatchObject>(Ok(Method(accdbSrc, "CreateTableDef", "TSrc")));
        DispatchObject crossDbField = Recover<DispatchObject>(Ok(Method(accdbDraftTd, "CreateField", "Id", 4)));
        Ok(Put(crossDbField, "Attributes", 17));
        DispatchObject mdbCrossTd = Recover<DispatchObject>(Ok(Method(mdb, "CreateTableDef", "TMdbCross17")));
        Ok(Method(Recover<DispatchObject>(Ok(Get(mdbCrossTd, "Fields"))), "Append", crossDbField));
        Failure crossDbFail = Fail(Method(mdbTds, "Append", mdbCrossTd));
        Assert.Equal(FailureKind.NotModelled, crossDbFail.Kind);
        Assert.StartsWith("NotModelled.DraftFieldAttributesAppend:", crossDbFail.Description);
        Ok(Method(accdbSrc, "Close"));
        Ok(Method(mdb, "Close"));
    }

    [Fact]
    public void R77_AdoAnsi92Ddl_MetadataValuesDaoReadbackAndFixedCharBoundaries_MatchAce16()
    {
        // evidence/r-q77-lab-ready-gate/querydef-action-params-tabledefs-append-and-ansi92-ddl (d131660665.a1 calls 290-347)
        string path = TempPath("w153_q77_ansi.accdb");
        DatabaseObject dan0 = CreateDaoDatabase(path, DbVersion120);
        Ok(Method(dan0, "Close"));

        AdoConnectionObject cn = OpenAceConnection(path, mode: 3);
        Ok(Method(cn, "Execute",
            "CREATE TABLE AnsiT1 (Id INT CONSTRAINT PK_Ansi1 PRIMARY KEY, C_Tiny TINYINT, C_SmallDt SMALLDATETIME, C_NChar NCHAR(10), C_NVarChar NVARCHAR(20), C_NText NTEXT, C_Num NUMERIC(8, 3))",
            Missing(), 128));
        Ok(Method(cn, "Execute",
            "INSERT INTO AnsiT1 VALUES (1, 200, '2026-05-01 12:30:00', 'abc', 'def', 'longtext', 12345.678)",
            Missing(), 128));
        Ok(Method(cn, "Execute",
            "INSERT INTO AnsiT1 VALUES (2, -1, '2026-05-01', 'x', 'y', 'z', 1.5)",
            Missing(), 128));
        Ok(Method(cn, "Execute",
            "INSERT INTO AnsiT1 VALUES (3, 256, '2026-05-01', 'x', 'y', 'z', 1.5)",
            Missing(), 128));

        // Client Static ReadOnly (3, 3, 1): Field metadata (calls 344-393)
        AdoRecordsetObject ars = CreateAdoRecordset();
        Ok(Put(ars, "CursorLocation", 3));
        Ok(Method(ars, "Open", "SELECT * FROM AnsiT1 ORDER BY Id", cn, 3, 1, 1));
        DispatchObject arsf = Recover<DispatchObject>(Ok(Get(ars, "Fields")));
        Assert.Equal(7, Int32Value(Ok(Get(arsf, "Count"))));

        (string Name, int Type, int DefinedSize, byte Precision, byte Scale)[] expectedAdoMeta =
        [
            ("Id", 3, 4, 10, 255),
            ("C_Tiny", 17, 1, 3, 255),
            ("C_SmallDt", 7, 8, 255, 255),
            ("C_NChar", 130, 10, 255, 255),
            ("C_NVarChar", 202, 20, 255, 255),
            ("C_NText", 203, 536870910, 255, 255),
            ("C_Num", 131, 19, 8, 3),
        ];
        for (int i = 0; i < expectedAdoMeta.Length; i++)
        {
            DispatchObject af = Item(arsf, i);
            Assert.Equal(expectedAdoMeta[i].Name, TextValue(Ok(Get(af, "Name"))));
            Assert.Equal(expectedAdoMeta[i].Type, Int32Value(Ok(Get(af, "Type"))));
            Assert.Equal(expectedAdoMeta[i].DefinedSize, Int32Value(Ok(Get(af, "DefinedSize"))));
            CallResult precRes = Ok(Get(af, "Precision"));
            Assert.Equal(VarType.UI1, (VarType)precRes.Scalar.Vt);
            Assert.Equal(expectedAdoMeta[i].Precision, (byte)precRes.Scalar.Int64);
            CallResult scaleRes = Ok(Get(af, "NumericScale"));
            Assert.Equal(VarType.UI1, (VarType)scaleRes.Scalar.Vt);
            Assert.Equal(expectedAdoMeta[i].Scale, (byte)scaleRes.Scalar.Int64);
        }

        // Row values (calls 401-428)
        DispatchObject afId = Item(arsf, "Id");
        DispatchObject afTi = Item(arsf, "C_Tiny");
        DispatchObject afSd = Item(arsf, "C_SmallDt");
        DispatchObject afNc = Item(arsf, "C_NChar");
        DispatchObject afNv = Item(arsf, "C_NVarChar");
        DispatchObject afNt = Item(arsf, "C_NText");
        DispatchObject afNu = Item(arsf, "C_Num");

        // Unrecorded adWChar (130) members and operations stay refused by name on Client Static ReadOnly:
        Failure attrFail = Fail(Get(afNc, "Attributes"));
        Assert.Equal(FailureKind.NotModelled, attrFail.Kind);
        Assert.StartsWith("NotModelled.AdoFixedCharAttributes:", attrFail.Description);

        Failure actualSizeFail = Fail(Get(afNc, "ActualSize"));
        Assert.Equal(FailureKind.NotModelled, actualSizeFail.Kind);
        Assert.StartsWith("NotModelled.AdoFixedCharActualSize:", actualSizeFail.Description);

        Failure propsFail = Fail(Get(afNc, "Properties"));
        Assert.Equal(FailureKind.NotModelled, propsFail.Kind);
        Assert.StartsWith("NotModelled.AdoFixedCharProperties:", propsFail.Description);

        Failure findFixedFail = Fail(Method(ars, "Find", "C_NChar = 'abc'"));
        Assert.Equal(FailureKind.NotModelled, findFixedFail.Kind);
        Assert.StartsWith("NotModelled.AdoFixedCharFind:", findFixedFail.Description);

        Failure filterFixedFail = Fail(Put(ars, "Filter", "C_NChar = 'abc'"));
        Assert.Equal(FailureKind.NotModelled, filterFixedFail.Kind);
        Assert.StartsWith("NotModelled.AdoFixedCharFilter:", filterFixedFail.Description);

        Failure sortFixedFail = Fail(Put(ars, "Sort", "C_NChar"));
        Assert.Equal(FailureKind.NotModelled, sortFixedFail.Kind);
        Assert.StartsWith("NotModelled.AdoFixedCharSort:", sortFixedFail.Description);

        Failure getRowsFixedFail = Fail(Method(ars, "GetRows", -1));
        Assert.Equal(FailureKind.NotModelled, getRowsFixedFail.Kind);
        Assert.StartsWith("NotModelled.AdoFixedCharGetRows:", getRowsFixedFail.Description);

        Failure getStringFixedFail = Fail(Method(ars, "GetString", 2, -1));
        Assert.Equal(FailureKind.NotModelled, getStringFixedFail.Kind);
        Assert.StartsWith("NotModelled.AdoFixedCharGetString:", getStringFixedFail.Description);

        (int Id, byte Tiny, double DateBits, string NChar, string NVarChar, string NText, decimal Num, byte Scale)[] expectedRows =
        [
            (1, 200, 46143.520833333336, "abc       ", "def", "longtext", 12345.678m, 3),
            (2, 255, 46143.0, "x         ", "y", "z", 1.500m, 3),
            (3, 0, 46143.0, "x         ", "y", "z", 1.500m, 3),
        ];
        foreach (var exp in expectedRows)
        {
            Assert.False(BoolValue(Ok(Get(ars, "EOF"))));
            Assert.Equal(exp.Id, Int32Value(Ok(Get(afId, "Value"))));
            CallResult tinyVal = Ok(Get(afTi, "Value"));
            Assert.Equal(VarType.UI1, (VarType)tinyVal.Scalar.Vt);
            Assert.Equal(exp.Tiny, (byte)tinyVal.Scalar.Int64);
            CallResult sdVal = Ok(Get(afSd, "Value"));
            Assert.Equal(VarType.Date, (VarType)sdVal.Scalar.Vt);
            Assert.Equal(exp.DateBits, BitConverter.Int64BitsToDouble(sdVal.Scalar.Int64), precision: 12);
            Assert.Equal(exp.NChar, TextValue(Ok(Get(afNc, "Value"))));
            Assert.Equal(exp.NVarChar, TextValue(Ok(Get(afNv, "Value"))));
            Assert.Equal(exp.NText, TextValue(Ok(Get(afNt, "Value"))));
            CallResult numVal = Ok(Get(afNu, "Value"));
            Assert.NotNull(numVal.Value);
            using (numVal.Value)
            {
                DecimalValue dv = numVal.Value.AsDecimal();
                Assert.Equal(exp.Scale, dv.Scale);
                Assert.Equal(exp.Num, dv.ToDecimal());
            }
            Ok(Method(ars, "MoveNext"));
        }
        Assert.True(BoolValue(Ok(Get(ars, "EOF"))));
        Ok(Method(ars, "Close"));

        // Unrecorded Server ForwardOnly (2, 0, 1) cursor over NCHAR stays refused by name (NotModelled.AdoFixedCharCursor).
        AdoRecordsetObject srvRs = CreateAdoRecordset();
        Ok(Put(srvRs, "CursorLocation", 2));
        Ok(Method(srvRs, "Open", "SELECT C_NChar FROM AnsiT1 ORDER BY Id", cn, 0, 1, 1));
        DispatchObject srvNc = Item(Recover<DispatchObject>(Ok(Get(srvRs, "Fields"))), 0);
        Failure srvTypeFail = Fail(Get(srvNc, "Type"));
        Assert.Equal(FailureKind.NotModelled, srvTypeFail.Kind);
        Assert.StartsWith("NotModelled.AdoFixedCharCursor:", srvTypeFail.Description);
        Failure srvValFail = Fail(Get(srvNc, "Value"));
        Assert.Equal(FailureKind.NotModelled, srvValFail.Kind);
        Assert.StartsWith("NotModelled.AdoFixedCharCursor:", srvValFail.Description);
        Ok(Method(srvRs, "Close"));

        // Unrecorded ADOX.Column on fixed-length NCHAR stays refused by name (NotModelled.AdoxColumnFixedChar).
        AdoxCatalogObject cat = CreateAdoxCatalog();
        Ok(PutRef(cat, "ActiveConnection", cn));
        DispatchObject adoxNc = Item(
            Recover<DispatchObject>(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(cat, "Tables"))), "AnsiT1"), "Columns"))),
            "C_NChar");
        Failure adoxTypeFail = Fail(Get(adoxNc, "Type"));
        Assert.Equal(FailureKind.NotModelled, adoxTypeFail.Kind);
        Assert.StartsWith("NotModelled.AdoxColumnFixedChar:", adoxTypeFail.Description);

        // Unrecorded OpenSchema(adSchemaColumns) on fixed-length NCHAR stays refused by name (Gate 4 Finding 5).
        Failure schemaColsFail = Fail(Method(cn, "OpenSchema", 4));
        Assert.Equal(FailureKind.NotModelled, schemaColsFail.Kind);
        Assert.StartsWith("NotModelled.AdoOpenSchemaColumnFixedChar:", schemaColsFail.Description);

        // Unrecorded ActualSize on a NULL NCHAR cell stays refused by name (Gate 4 Finding 3).
        Ok(Method(cn, "Execute", "INSERT INTO AnsiT1 (Id, C_NChar) VALUES (4, NULL)", Missing(), 128));
        AdoRecordsetObject nullRs = CreateAdoRecordset();
        Ok(Put(nullRs, "CursorLocation", 3));
        Ok(Method(nullRs, "Open", "SELECT C_NChar FROM AnsiT1 WHERE Id = 4", cn, 3, 1, 1));
        DispatchObject nullNc = Item(Recover<DispatchObject>(Ok(Get(nullRs, "Fields"))), 0);
        Failure nullActualSizeFail = Fail(Get(nullNc, "ActualSize"));
        Assert.Equal(FailureKind.NotModelled, nullActualSizeFail.Kind);
        Assert.StartsWith("NotModelled.AdoFixedCharActualSize:", nullActualSizeFail.Description);
        Ok(Method(nullRs, "Close"));

        Ok(Method(cn, "Close"));

        // DAO TableDefs("AnsiT1").Fields readback (calls 445-496)
        DatabaseObject danr = OpenDaoPath(path, readOnly: true);
        DispatchObject dafs = Recover<DispatchObject>(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(danr, "TableDefs"))), "AnsiT1"), "Fields")));
        Assert.Equal((short)7, Int16Value(Ok(Get(dafs, "Count"))));
        (string Name, short Type, int Size, int Attrs)[] expectedDaoMeta =
        [
            ("Id", 4, 4, 1),
            ("C_Tiny", 2, 1, 1),
            ("C_SmallDt", 8, 8, 1),
            ("C_NChar", 10, 10, 1),
            ("C_NVarChar", 10, 20, 2),
            ("C_NText", 12, 0, 2),
            ("C_Num", 20, 16, 1),
        ];
        for (int i = 0; i < expectedDaoMeta.Length; i++)
        {
            DispatchObject df = Item(dafs, i);
            Assert.Equal(expectedDaoMeta[i].Name, TextValue(Ok(Get(df, "Name"))));
            Assert.Equal(expectedDaoMeta[i].Type, Int16Value(Ok(Get(df, "Type"))));
            Assert.Equal(expectedDaoMeta[i].Size, Int32Value(Ok(Get(df, "Size"))));
            Assert.Equal(expectedDaoMeta[i].Attrs, Int32Value(Ok(Get(df, "Attributes"))));
        }
        Ok(Method(danr, "Close"));
    }
}
