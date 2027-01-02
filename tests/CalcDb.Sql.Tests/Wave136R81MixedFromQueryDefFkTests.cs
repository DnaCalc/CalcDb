using System.Security.Cryptography;
using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Storage;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 136 Track 2 parity tests replaying all 3 retained <c>r-q81-ready-gate</c> ACE 16 records:
/// <list type="bullet">
/// <item><c>BUG-SMP-093</c>: <c>evidence/r-q81-ready-gate/mixed-from-join-and-comma-accdb</c> (<c>356242f726.a1</c>) — mixed <c>INNER JOIN</c> + comma cross-join admitted in all 3 forms; <c>LEFT JOIN</c> + comma refused with DAO 3296.</item>
/// <item><c>BUG-SMP-094</c> + <c>BUG-HRV-095</c> + <c>BUG-HRV-089</c>: <c>evidence/r-q81-ready-gate/createquerydef-aliased-join-and-derived-from-accdb</c> (<c>f35ce21199.a1</c>) — <c>CreateQueryDef</c>, <c>MSysQueries</c> structural parity, and <c>QueryDef.SQL</c> readback for aliased joins, comma multi-table <c>[Section]</c>, and derived-table <c>UNION</c>.</item>
/// <item><c>BUG-SMP-098</c>: <c>evidence/r-q81-ready-gate/alter-table-add-fk-text-column-accdb</c> (<c>032a4b69bb.a1</c>) — <c>ALTER TABLE ADD CONSTRAINT FOREIGN KEY</c> on <c>TEXT</c>/<c>SHORT</c>/<c>GUID</c>, ANSI-89 (DAO 3289) vs ANSI-92 (ADO <c>CASCADE</c>), <c>TEXT</c> RI (<c>3201</c>/<c>3200</c>/cascades), and <c>MSysRelationships</c>/FK index parity.</item>
/// </list>
/// </summary>
public sealed class Wave136R81MixedFromQueryDefFkTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    private const string R81MixedFromRelPath =
        "evidence/r-q81-ready-gate/mixed-from-join-and-comma-accdb/r-q81-ready-gate.mixed-from-join-and-comma-accdb.356242f726.a1.json";

    private const string R81QueryDefRelPath =
        "evidence/r-q81-ready-gate/createquerydef-aliased-join-and-derived-from-accdb/r-q81-ready-gate.createquerydef-aliased-join-and-derived-from-accdb.f35ce21199.a1.json";

    private const string R81AlterFkRelPath =
        "evidence/r-q81-ready-gate/alter-table-add-fk-text-column-accdb/r-q81-ready-gate.alter-table-add-fk-text-column-accdb.032a4b69bb.a1.json";

    private static byte[] ReadHandle(string relPath, string handleName)
    {
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(SqlFixture.Root(), relPath));
        HandleEvent ev = record.Capture!.Events.OfType<HandleEvent>()
            .First(e => e.Op == "read" && e.Handle == handleName && e.Bytes is { Length: > 0 });
        byte[] bytes = Convert.FromHexString(ev.Bytes!);
        Assert.Equal(ev.BytesSha256, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        return bytes;
    }

    private static QueryCatalog ReadQueries(byte[] fileBytes)
    {
        using var file = new MemoryDatabaseFile(fileBytes, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 256);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? catFail, readProperties: true)
            ?? throw new InvalidOperationException($"CatalogBootstrap.Open failed: {catFail}");
        return QueryCatalog.Read(cache, D, cat, file.PageCount, out string? qFail)
            ?? throw new InvalidOperationException($"QueryCatalog.Read failed: {qFail}");
    }

    private static IReadOnlyList<Relationship> ReadRelationships(byte[] fileBytes)
    {
        using var file = new MemoryDatabaseFile(fileBytes, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 256);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? catFail, readProperties: true)
            ?? throw new InvalidOperationException($"CatalogBootstrap.Open failed: {catFail}");
        return RelationshipCatalog.Read(cache, D, cat, file.PageCount, out string? relFail)
            ?? throw new InvalidOperationException($"RelationshipCatalog.Read failed: {relFail}");
    }

    private static SqlFailure ExpectSelectFailure(WritableSqlFixture db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        if (plan is null)
        {
            Assert.NotNull(bindFail);
            return bindFail!;
        }
        using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
        if (cur is null)
        {
            Assert.NotNull(openFail);
            return openFail!;
        }
        cur.MoveFirst();
        if (cur.FetchFailure is { } fetchFail)
        {
            return fetchFail;
        }
        if (!cur.Eof && !cur.Read(0, out _, out SqlFailure? readFail))
        {
            Assert.NotNull(readFail);
            return readFail!;
        }
        Assert.Fail($"Expected failure for SQL: {sql}");
        return null!;
    }

    private static string Val(CapturedValue v) => v.VtName switch
    {
        "VT_NULL" => "NULL",
        "VT_BSTR" => v.Text!,
        "VT_I2" or "VT_I4" or "VT_I8" or "VT_UI1" or "VT_BOOL" => v.Integer!,
        _ => v.Display!,
    };

    [Fact]
    public void R81_mixed_from_join_and_comma_matches_ace16()
    {
        // evidence/r-q81-ready-gate/mixed-from-join-and-comma-accdb (356242f726.a1):
        // p0 is after-seed (Employees, PayStubs, TaxBrackets).
        byte[] seed = ReadHandle(R81MixedFromRelPath, "p0");
        using var db = new WritableSqlFixture(seed, readOnly: true);

        static void AssertFourPayrollRows(WritableSqlFixture fixture, string sql)
        {
            using BoundSelect? plan = BoundSelect.Prepare(sql, fixture, out SqlFailure? bindFail);
            Assert.Null(bindFail);
            Assert.NotNull(plan);
            Assert.Equal(["StubID", "EmpName", "GrossPay", "TierName", "ExpectedTax", "TaxWithheld", "CalcNet"], [.. plan!.Columns.Select(c => c.Name)]);
            Assert.Equal(7, plan.Columns[4].FieldType); // dbDouble
            Assert.Equal(5, plan.Columns[6].FieldType); // dbCurrency

            List<CapturedValue[]> rows = fixture.ReadSelect(sql);
            Assert.Equal(4, rows.Count);
            string[] expected =
            [
                "VT_I4:10|VT_BSTR:Alice|VT_CY:0|VT_BSTR:Low|VT_R8:0|VT_CY:0|VT_CY:0",
                "VT_I4:11|VT_BSTR:Alice|VT_CY:1000|VT_BSTR:Mid|VT_R8:200|VT_CY:200|VT_CY:800",
                "VT_I4:12|VT_BSTR:Bob|VT_CY:2500.5|VT_BSTR:Mid|VT_R8:500.1|VT_CY:500.1|VT_CY:2000.4",
                "VT_I4:13|VT_BSTR:Carol|VT_CY:5000|VT_BSTR:High|VT_R8:1500|VT_CY:1500|VT_CY:3500",
            ];
            Assert.Equal<string>(
                expected,
                [.. rows.Select(r => string.Join('|', r.Select(c => $"{c.VtName}:{Val(c)}")))]);
        }

        // Call 26: parenthesized INNER JOIN, comma table
        AssertFourPayrollRows(
            db,
            "SELECT p.StubID, e.EmpName, p.GrossPay, b.TierName, Round(p.GrossPay * b.TaxRate, 2) AS ExpectedTax, p.TaxWithheld, p.GrossPay - p.TaxWithheld AS CalcNet FROM (PayStubs AS p INNER JOIN Employees AS e ON p.EmpID = e.EmpID), TaxBrackets AS b WHERE p.GrossPay >= b.MinGross AND p.GrossPay < b.MaxGross ORDER BY p.StubID");

        // Call 30: reversed order — table, parenthesized INNER JOIN
        AssertFourPayrollRows(
            db,
            "SELECT p.StubID, e.EmpName, p.GrossPay, b.TierName, Round(p.GrossPay * b.TaxRate, 2) AS ExpectedTax, p.TaxWithheld, p.GrossPay - p.TaxWithheld AS CalcNet FROM TaxBrackets AS b, (PayStubs AS p INNER JOIN Employees AS e ON p.EmpID = e.EmpID) WHERE p.GrossPay >= b.MinGross AND p.GrossPay < b.MaxGross ORDER BY p.StubID");

        // Call 37: unparenthesized INNER JOIN, comma table
        List<CapturedValue[]> call37Rows = db.ReadSelect(
            "SELECT p.StubID, e.EmpName, b.TierName FROM PayStubs AS p INNER JOIN Employees AS e ON p.EmpID = e.EmpID, TaxBrackets AS b WHERE p.GrossPay >= b.MinGross AND p.GrossPay < b.MaxGross ORDER BY p.StubID");
        Assert.Equal<string>(
            ["10|Alice|Low", "11|Alice|Mid", "12|Bob|Mid", "13|Carol|High"],
            [.. call37Rows.Select(r => $"{Val(r[0])}|{Val(r[1])}|{Val(r[2])}")]);

        // Calls 34, 35, 36: LEFT JOIN mixed with comma cross-join -> DAO 3296 ("JOIN expression not supported.")
        string[] leftCommaSqls =
        [
            "SELECT e.EmpID, e.EmpName, p.StubID, p.GrossPay, b.TierName FROM (Employees AS e LEFT JOIN PayStubs AS p ON e.EmpID = p.EmpID), TaxBrackets AS b WHERE (p.GrossPay IS NULL AND b.BracketID = 1) OR (p.GrossPay >= b.MinGross AND p.GrossPay < b.MaxGross) ORDER BY e.EmpID, p.StubID",
            "SELECT e.EmpID, e.EmpName, p.StubID, p.GrossPay, b.TierName FROM (Employees AS e LEFT JOIN PayStubs AS p ON e.EmpID = p.EmpID), TaxBrackets AS b WHERE b.BracketID = 1 ORDER BY e.EmpID, p.StubID",
            "SELECT e.EmpID, e.EmpName, p.StubID, b.TierName FROM Employees AS e LEFT JOIN PayStubs AS p ON e.EmpID = p.EmpID, TaxBrackets AS b WHERE b.BracketID = 1 ORDER BY e.EmpID, p.StubID",
        ];
        foreach (string leftSql in leftCommaSqls)
        {
            SqlFailure fail = ExpectSelectFailure(db, leftSql);
            Assert.False(fail.IsNotModelled);
            Assert.Equal(3296, fail.Number);
            Assert.Equal("JOIN expression not supported.", fail.Message);
        }

        // Unrecorded RIGHT JOIN + comma stays refused by name (NotModelled.MixedFrom).
        SqlFailure rightFail = ExpectSelectFailure(
            db,
            "SELECT e.EmpID, b.TierName FROM (PayStubs AS p RIGHT JOIN Employees AS e ON p.EmpID = e.EmpID), TaxBrackets AS b ORDER BY e.EmpID");
        Assert.Equal("NotModelled.MixedFrom", rightFail.NotModelled);

        // Book v1.3 RC-66 (SemanticContract): unordered mixed INNER JOIN + comma executes deterministically
        // with exact 4-row multiset matching call 37.
        List<CapturedValue[]> unorderedRows = db.ReadSelect(
            "SELECT p.StubID, e.EmpName, b.TierName FROM (PayStubs AS p INNER JOIN Employees AS e ON p.EmpID = e.EmpID), TaxBrackets AS b WHERE p.GrossPay >= b.MinGross AND p.GrossPay < b.MaxGross");
        Assert.Equal<string>(
            ["10|Alice|Low", "11|Alice|Mid", "12|Bob|Mid", "13|Carol|High"],
            [.. unorderedRows.Select(r => $"{Val(r[0])}|{Val(r[1])}|{Val(r[2])}").Order(StringComparer.Ordinal)]);
    }

    [Fact]
    public void R81_createquerydef_aliased_join_comma_section_and_derived_union_matches_ace16()
    {
        // evidence/r-q81-ready-gate/createquerydef-aliased-join-and-derived-from-accdb (f35ce21199.a1):
        // p0 = before-querydefs, p1 = after-querydefs.
        byte[] beforeBytes = ReadHandle(R81QueryDefRelPath, "p0");
        byte[] aceAfterBytes = ReadHandle(R81QueryDefRelPath, "p1");

        (string Name, string InputSql, string ExpectedSql)[] cases =
        [
            (
                "qDeptPayroll",
                "SELECT e.Dept, Count(*) AS StubCnt, Sum(p.GrossPay) AS TotalGross FROM Employees AS e INNER JOIN PayStubs AS p ON e.EmpID = p.EmpID GROUP BY e.Dept ORDER BY e.Dept",
                "SELECT e.Dept, Count(*) AS StubCnt, Sum(p.GrossPay) AS TotalGross\r\nFROM Employees AS e INNER JOIN PayStubs AS p ON e.EmpID = p.EmpID\r\nGROUP BY e.Dept\r\nORDER BY e.Dept;\r\n"
            ),
            (
                "qLeftAliased",
                "SELECT e.EmpID, e.EmpName, p.StubID, p.GrossPay FROM Employees AS e LEFT JOIN PayStubs AS p ON e.EmpID = p.EmpID ORDER BY e.EmpID, p.StubID",
                "SELECT e.EmpID, e.EmpName, p.StubID, p.GrossPay\r\nFROM Employees AS e LEFT JOIN PayStubs AS p ON e.EmpID = p.EmpID\r\nORDER BY e.EmpID, p.StubID;\r\n"
            ),
            (
                "qCommaReserved",
                "SELECT Instructor.InstName, Course.Code AS CourseCode, [Section].Code AS SecCode FROM Instructor, Course, [Section], Teaches WHERE Instructor.InstID = Teaches.InstID AND Teaches.SecID = [Section].SecID AND [Section].CourseID = Course.CourseID ORDER BY Instructor.InstID",
                "SELECT Instructor.InstName, Course.Code AS CourseCode, [Section].Code AS SecCode\r\nFROM Instructor, Course, [Section], Teaches\r\nWHERE Instructor.InstID = Teaches.InstID AND Teaches.SecID = [Section].SecID AND [Section].CourseID = Course.CourseID\r\nORDER BY Instructor.InstID;\r\n"
            ),
            (
                "qSectionAlias",
                "SELECT Course.Code FROM [Section] AS Course ORDER BY Course.SecID",
                "SELECT Course.Code\r\nFROM [Section] AS Course\r\nORDER BY Course.SecID;\r\n"
            ),
            (
                "qDerivedUnion",
                "SELECT u.City, u.CompanyName, u.Relationship FROM (SELECT City, CompanyName, 'Customers' AS Relationship FROM Customers UNION SELECT City, CompanyName, 'Suppliers' AS Relationship FROM Suppliers) AS u ORDER BY u.City, u.CompanyName",
                "SELECT u.City, u.CompanyName, u.Relationship\r\nFROM (SELECT City, CompanyName, 'Customers' AS Relationship FROM Customers UNION SELECT City, CompanyName, 'Suppliers' AS Relationship FROM Suppliers)  AS u\r\nORDER BY u.City, u.CompanyName;\r\n"
            ),
        ];

        // 1. Verify QuerySql.Render directly on ACE 16's retained p1 snapshot matches calls 56[0..4].2 verbatim.
        QueryCatalog aceCat = ReadQueries(aceAfterBytes);
        foreach ((string name, _, string expectedSql) in cases)
        {
            SavedQuery aceQuery = aceCat.Queries.Single(q => q.Name == name);
            RenderedSql rendered = QuerySql.Render(aceQuery);
            Assert.Null(rendered.NotModelled);
            Assert.Equal(expectedSql, rendered.Text);
        }

        // 2. Compile and persist all 5 QueryDefs onto ACE's p0 snapshot via QueryDefinitionCompiler + SchemaWriter,
        //    asserting 100% MSysQueries structural parity and exact QuerySql.Render readback.
        using var db = new WritableSqlFixture(beforeBytes);
        ulong ts = BitConverter.DoubleToUInt64Bits(new DateTime(2026, 12, 18).ToOADate());
        foreach ((string name, string inputSql, _) in cases)
        {
            QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile(inputSql);
            Assert.True(compiled.Succeeded, $"{name}: {compiled.Failure}");
            Assert.Equal(QueryFamily.Select, compiled.Family);

            SavedQuery aceQuery = aceCat.Queries.Single(q => q.Name == name);
            Assert.Equal(aceQuery.Rows.Count, compiled.Rows!.Count);
            for (int i = 0; i < aceQuery.Rows.Count; i++)
            {
                QueryRow exp = aceQuery.Rows[i];
                QueryRow act = compiled.Rows[i];
                Assert.Equal(exp.Attribute, act.Attribute);
                Assert.Equal(exp.Flag, act.Flag);
                Assert.Equal(exp.LvExtra, act.LvExtra);
                Assert.Equal(exp.Name1, act.Name1);
                Assert.Equal(exp.Name2, act.Name2);
                Assert.Equal(exp.Expression, act.Expression);
                Assert.Equal(exp.Order, act.Order);
            }

            SchemaOutcome created = db.OpenSchemaWriter(out string? wFail)!.CreateQueryDef(
                db.Workspace,
                new CreateQueryDefRequest(name, compiled.Family, compiled.Rows),
                ts,
                ts,
                out _);
            Assert.Null(wFail);
            Assert.True(created.Succeeded, $"{name}: {created.Refused?.NotWritten ?? created.Accepted.Detail}");
            db.OnSchemaPublished(created.ExtentPages);
        }

        QueryCatalog createdCat = ReadQueries(db.Image.Snapshot());
        foreach ((string name, _, string expectedSql) in cases)
        {
            SavedQuery createdQuery = createdCat.Queries.Single(q => q.Name == name);
            RenderedSql rendered = QuerySql.Render(createdQuery);
            Assert.Null(rendered.NotModelled);
            Assert.Equal(expectedSql, rendered.Text);
        }

        // 3. Execute all 5 saved queries via their rendered SQL and assert exact ACE 16 results (calls 58-75).
        List<CapturedValue[]> r1 = db.ReadSelect(db.SavedSelectSql("qDeptPayroll")!);
        Assert.Equal<string>(["Eng|3|3700"], [.. r1.Select(r => $"{Val(r[0])}|{Val(r[1])}|{Val(r[2])}")]);

        List<CapturedValue[]> r2 = db.ReadSelect(db.SavedSelectSql("qLeftAliased")!);
        Assert.Equal<string>(
            [
                "1|Alice|10|1000",
                "1|Alice|11|1200",
                "2|Bob|12|1500",
                "3|Carol|NULL|NULL",
            ],
            [.. r2.Select(r => $"{Val(r[0])}|{Val(r[1])}|{Val(r[2])}|{Val(r[3])}")]);

        List<CapturedValue[]> r3 = db.ReadSelect(db.SavedSelectSql("qCommaReserved")!);
        Assert.Equal<string>(["Prof A|CS101|SEC-A", "Prof B|MATH201|SEC-B"], [.. r3.Select(r => $"{Val(r[0])}|{Val(r[1])}|{Val(r[2])}")]);

        List<CapturedValue[]> r4 = db.ReadSelect(db.SavedSelectSql("qSectionAlias")!);
        Assert.Equal<string>(["SEC-A", "SEC-B"], [.. r4.Select(r => Val(r[0]))]);

        List<CapturedValue[]> r5 = db.ReadSelect(db.SavedSelectSql("qDerivedUnion")!);
        Assert.Equal<string>(
            [
                "Berlin|Delta|Suppliers",
                "London|Acme|Customers",
                "London|SupplyCo|Suppliers",
                "Paris|Beta|Customers",
            ],
            [.. r5.Select(r => $"{Val(r[0])}|{Val(r[1])}|{Val(r[2])}")]);

        // 4. Conservative refusals for unrecorded neighbours (aliased non-UNION derived FROM and INNER JOIN
        // over derived FROM are now admitted for DAO ACCDB per evidence/r-q114-engine-edges/querydef-complex-shapes-accdb e2b8846bfb.a1).
        Assert.Equal("NotModelled.QueryDefSubquery", QueryDefinitionCompiler.Compile("SELECT u.City FROM [SELECT City FROM Customers]. AS u").Failure?.NotModelled);
        Assert.Equal("NotModelled.QueryDefSubquery", QueryDefinitionCompiler.Compile("SELECT u.City FROM (SELECT City FROM Customers) AS u LEFT JOIN Suppliers AS s ON u.City = s.City").Failure?.NotModelled);
        Assert.Equal("NotModelled.QueryDefOwnerAccess", QueryDefinitionCompiler.Compile("SELECT A.ID FROM A, B WITH OWNERACCESS OPTION").Failure?.NotModelled);
        Assert.Equal("NotModelled.QueryDefMultipleSources", QueryDefinitionCompiler.Compile("TRANSFORM Count(A.ID) SELECT A.X FROM A, B GROUP BY A.X PIVOT B.Y").Failure?.NotModelled);
        Assert.Equal("NotModelled.QueryDefSubquery", QueryDefinitionCompiler.Compile("TRANSFORM Count(u.ID) SELECT u.X FROM (SELECT ID, X FROM A) AS u GROUP BY u.X PIVOT u.X").Failure?.NotModelled);
    }

    [Fact]
    public void R81_alter_table_add_fk_text_short_guid_and_ansi89_vs_ansi92_cascade_matches_ace16()
    {
        // evidence/r-q81-ready-gate/alter-table-add-fk-text-column-accdb (032a4b69bb.a1):
        // p0 = before-alter-1, p1 = after-alter-fxrates, p2 = after-alter-fxtrades, p3 = after-all.
        byte[] p0 = ReadHandle(R81AlterFkRelPath, "p0");
        byte[] p1 = ReadHandle(R81AlterFkRelPath, "p1");
        byte[] p2 = ReadHandle(R81AlterFkRelPath, "p2");
        byte[] p3 = ReadHandle(R81AlterFkRelPath, "p3");

        using var db = new WritableSqlFixture(p0);

        // Call 25 (DAO): ALTER TABLE FxRates ADD CONSTRAINT FK_FxR_Ccy FOREIGN KEY (CcyCode) REFERENCES Currencies (CcyCode)
        ActionOutcome c25 = ActionExecutor.Execute(
            "ALTER TABLE FxRates ADD CONSTRAINT FK_FxR_Ccy FOREIGN KEY (CcyCode) REFERENCES Currencies (CcyCode)",
            db,
            options: 128);
        Assert.True(c25.Succeeded, c25.Failure?.ToString());
        AssertRelationshipsAndFkIndexesMatch(p1, db.Image.Snapshot(), ["Currencies", "FxRates"]);

        // Call 33 (DAO ANSI-89): ON UPDATE CASCADE ON DELETE CASCADE -> fails 3289, 0 bytes written.
        byte[] beforeCall33 = db.Image.Snapshot();
        ActionOutcome c33 = ActionExecutor.Execute(
            "ALTER TABLE FxTrades ADD CONSTRAINT FK_FxT_Ccy FOREIGN KEY (CcyCode) REFERENCES Currencies (CcyCode) ON UPDATE CASCADE ON DELETE CASCADE",
            db,
            options: 128,
            source: ActionErrorSource.Database);
        Assert.False(c33.Succeeded);
        Assert.False(c33.Failure!.IsNotModelled);
        Assert.Equal(3289, c33.Failure.Number);
        Assert.Equal("Syntax error in CONSTRAINT clause.", c33.Failure.Message);
        Assert.Equal(beforeCall33, db.Image.Snapshot());

        // Call 44 (ADO ANSI-92): ON UPDATE CASCADE ON DELETE CASCADE -> succeeds (Attributes = 4352 = 0x1100).
        ActionOutcome c44 = ActionExecutor.Execute(
            "ALTER TABLE FxTrades ADD CONSTRAINT FK_FxT_Ccy FOREIGN KEY (CcyCode) REFERENCES Currencies (CcyCode) ON UPDATE CASCADE ON DELETE CASCADE",
            db,
            options: 128,
            source: ActionErrorSource.Ado);
        Assert.True(c44.Succeeded, c44.Failure?.ToString());

        // Call 45 (ADO ANSI-92): ON DELETE CASCADE -> succeeds (Attributes = 4096 = 0x1000).
        ActionOutcome c45 = ActionExecutor.Execute(
            "ALTER TABLE FxAudit ADD CONSTRAINT FK_FxA_Ccy FOREIGN KEY (CcyCode) REFERENCES Currencies (CcyCode) ON DELETE CASCADE",
            db,
            options: 128,
            source: ActionErrorSource.Ado);
        Assert.True(c45.Succeeded, c45.Failure?.ToString());
        AssertRelationshipsAndFkIndexesMatch(p2, db.Image.Snapshot(), ["Currencies", "FxRates", "FxTrades", "FxAudit"]);

        // Calls 53-54: valid TEXT(3) child inserts succeed.
        Assert.True(ActionExecutor.Execute("INSERT INTO FxRates (CcyCode, Rate) VALUES ('USD', 1.0)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO FxTrades (CcyCode, Amount) VALUES ('EUR', 250.00)", db, options: 128).Succeeded);

        // Call 55: orphan TEXT(3) child insert -> 3201.
        ActionOutcome c55 = ActionExecutor.Execute("INSERT INTO FxRates (CcyCode, Rate) VALUES ('JPY', 150.0)", db, options: 128);
        Assert.False(c55.Succeeded);
        Assert.Equal(3201, c55.Failure!.Number);

        // Call 56: parent UPDATE with non-cascading TEXT(3) child -> 3200.
        ActionOutcome c56 = ActionExecutor.Execute("UPDATE Currencies SET CcyCode = 'USX' WHERE CcyCode = 'USD'", db, options: 128);
        Assert.False(c56.Succeeded);
        Assert.Equal(3200, c56.Failure!.Number);

        // Call 57: parent DELETE with non-cascading TEXT(3) child -> 3200.
        ActionOutcome c57 = ActionExecutor.Execute("DELETE FROM Currencies WHERE CcyCode = 'USD'", db, options: 128);
        Assert.False(c57.Succeeded);
        Assert.Equal(3200, c57.Failure!.Number);

        // Calls 58-60: parent UPDATE cascades TEXT(3) key 'EUR' -> 'EUX' into FxTrades.
        ActionOutcome c58 = ActionExecutor.Execute("UPDATE Currencies SET CcyCode = 'EUX' WHERE CcyCode = 'EUR'", db, options: 128);
        Assert.True(c58.Succeeded, c58.Failure?.ToString());
        List<CapturedValue[]> tradesAfterUpdate = db.ReadSelect("SELECT TradeID, CcyCode, Amount FROM FxTrades ORDER BY TradeID");
        Assert.Equal<string>(["1|EUX|250"], [.. tradesAfterUpdate.Select(r => $"{Val(r[0])}|{Val(r[1])}|{Val(r[2])}")]);

        // Calls 63-65: parent DELETE cascades deletion of FxTrades row.
        ActionOutcome c63 = ActionExecutor.Execute("DELETE FROM Currencies WHERE CcyCode = 'EUX'", db, options: 128);
        Assert.True(c63.Succeeded, c63.Failure?.ToString());
        Assert.Empty(db.ReadSelect("SELECT TradeID, CcyCode, Amount FROM FxTrades ORDER BY TradeID"));

        // Calls 68-70: TEXT(5)->TEXT(3), SHORT->SHORT, GUID->GUID.
        ActionOutcome c68 = ActionExecutor.Execute(
            "ALTER TABLE FxWide ADD CONSTRAINT FK_FxW_Ccy FOREIGN KEY (CcyCode) REFERENCES Currencies (CcyCode)",
            db,
            options: 128);
        Assert.True(c68.Succeeded, c68.Failure?.ToString());

        ActionOutcome c69 = ActionExecutor.Execute(
            "ALTER TABLE ShortChild ADD CONSTRAINT FK_SC_SP FOREIGN KEY (SID) REFERENCES ShortParent (SID)",
            db,
            options: 128);
        Assert.True(c69.Succeeded, c69.Failure?.ToString());

        ActionOutcome c70 = ActionExecutor.Execute(
            "ALTER TABLE GuidChild ADD CONSTRAINT FK_GC_GP FOREIGN KEY (GID) REFERENCES GuidParent (GID)",
            db,
            options: 128);
        Assert.True(c70.Succeeded, c70.Failure?.ToString());

        AssertRelationshipsAndFkIndexesMatch(
            p3,
            db.Image.Snapshot(),
            ["Currencies", "FxRates", "FxTrades", "FxAudit", "FxWide", "ShortParent", "ShortChild", "GuidParent", "GuidChild"]);
    }

    [Fact]
    public void R81_text_update_cascade_handles_multiple_case_variant_child_rows()
    {
        byte[] p0 = ReadHandle(R81AlterFkRelPath, "p0");
        using var db = new WritableSqlFixture(p0);
        Assert.True(ActionExecutor.Execute(
            "ALTER TABLE FxTrades ADD CONSTRAINT FK_FxT_Ccy FOREIGN KEY (CcyCode) REFERENCES Currencies (CcyCode) ON UPDATE CASCADE ON DELETE CASCADE",
            db,
            options: 128,
            source: ActionErrorSource.Ado).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO FxTrades (CcyCode, Amount) VALUES ('EUR', 100.00)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO FxTrades (CcyCode, Amount) VALUES ('eur', 200.00)", db, options: 128).Succeeded);

        ActionOutcome upd = ActionExecutor.Execute("UPDATE Currencies SET CcyCode = 'EUX' WHERE CcyCode = 'EUR'", db, options: 128);
        Assert.True(upd.Succeeded, upd.Failure?.ToString());
        List<CapturedValue[]> rows = db.ReadSelect("SELECT TradeID, CcyCode FROM FxTrades ORDER BY TradeID");
        Assert.Equal<string>(["1|EUX", "2|EUX"], [.. rows.Select(r => $"{Val(r[0])}|{Val(r[1])}")]);
    }

    [Fact]
    public void R81_jet4_mdb_refuses_unrecorded_non_long_and_ado_alter_fk()
    {
        ulong ts = BitConverter.DoubleToUInt64Bits(new DateTime(2026, 12, 18).ToOADate());
        byte[] blankMdb = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Jet4, new TextSortOrder(1033, 0, 0), 1252, ts),
            D);
        using var db = new WritableSqlFixture(blankMdb);
        // evidence/r-q128-ddl-targeted/fk-create-and-alter-{dao,ado}-mdb now records Jet 4 MDB Text/DateTime/Currency/Double/Guid
        // SQL & ADO ALTER FK; unrecorded Jet 4 MDB Short ALTER FK (SQL and ADO CASCADE) stays refused by name.
        Assert.True(ActionExecutor.Execute("CREATE TABLE P (Code SHORT CONSTRAINT PK_P PRIMARY KEY)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE C (ID COUNTER CONSTRAINT PK_C PRIMARY KEY, Code SHORT)", db).Succeeded);

        ActionOutcome sqlShort = ActionExecutor.Execute(
            "ALTER TABLE C ADD CONSTRAINT FK_C_P FOREIGN KEY (Code) REFERENCES P (Code)",
            db,
            options: 128,
            source: ActionErrorSource.Database);
        Assert.False(sqlShort.Succeeded);
        Assert.True(sqlShort.Failure!.IsNotModelled);

        ActionOutcome adoCascade = ActionExecutor.Execute(
            "ALTER TABLE C ADD CONSTRAINT FK_C_P FOREIGN KEY (Code) REFERENCES P (Code) ON DELETE CASCADE",
            db,
            options: 128,
            source: ActionErrorSource.Ado);
        Assert.False(adoCascade.Succeeded);
        Assert.True(adoCascade.Failure!.IsNotModelled);
    }

    private static void AssertRelationshipsAndFkIndexesMatch(byte[] aceBytes, byte[] candidateBytes, string[] tableNames)
    {
        IReadOnlyList<Relationship> aceRels = ReadRelationships(aceBytes);
        IReadOnlyList<Relationship> candRels = ReadRelationships(candidateBytes);
        Assert.Equal(aceRels.Count, candRels.Count);
        for (int i = 0; i < aceRels.Count; i++)
        {
            Assert.Equal(aceRels[i].Name, candRels[i].Name);
            Assert.Equal(aceRels[i].Table, candRels[i].Table);
            Assert.Equal(aceRels[i].ForeignTable, candRels[i].ForeignTable);
            Assert.Equal(aceRels[i].Attributes, candRels[i].Attributes);
            Assert.Equal(aceRels[i].Columns, candRels[i].Columns);
        }

        using var aceDb = new WritableSqlFixture(aceBytes, readOnly: true);
        using var candDb = new WritableSqlFixture(candidateBytes, readOnly: true);
        foreach (string tableName in tableNames)
        {
            TableDefinition aceTd = aceDb.Table(tableName)!;
            TableDefinition candTd = candDb.Table(tableName)!;
            Assert.Equal(aceTd.PhysicalIndexes.Count, candTd.PhysicalIndexes.Count);
            for (int i = 0; i < aceTd.PhysicalIndexes.Count; i++)
            {
                PhysicalIndex ap = aceTd.PhysicalIndexes[i];
                PhysicalIndex cp = candTd.PhysicalIndexes[i];
                Assert.Equal(ap.Number, cp.Number);
                Assert.Equal(ap.Flags, cp.Flags);
                Assert.Equal(ap.Columns.Count, cp.Columns.Count);
                for (int c = 0; c < ap.Columns.Count; c++)
                {
                    Assert.Equal(ap.Columns[c].PhysicalNumber, cp.Columns[c].PhysicalNumber);
                    Assert.Equal(ap.Columns[c].Ascending, cp.Columns[c].Ascending);
                }
            }
            Assert.Equal(aceTd.LogicalIndexes.Count, candTd.LogicalIndexes.Count);
            for (int i = 0; i < aceTd.LogicalIndexes.Count; i++)
            {
                LogicalIndex al = aceTd.LogicalIndexes[i];
                LogicalIndex cl = candTd.LogicalIndexes[i];
                Assert.Equal(al.Name, cl.Name);
                Assert.Equal(al.Number, cl.Number);
                Assert.Equal(al.PhysicalNumber, cl.PhysicalNumber);
                Assert.Equal(al.IndexType, cl.IndexType);
                Assert.Equal(al.RelatedTableType, cl.RelatedTableType);
                Assert.Equal(al.RelatedIndex, cl.RelatedIndex);
                Assert.Equal(al.UpdateAction, cl.UpdateAction);
                Assert.Equal(al.DeleteAction, cl.DeleteAction);
            }
        }
    }

    [Fact]
    public void R81_gate4_guards_refuse_unrecorded_neighbours_honestly()
    {
        // Finding 1: mixed FROM in UPDATE/DELETE and nested/multi-JOIN comma lists stay refused as NotModelled.MixedFrom.
        byte[] seedMixed = ReadHandle(R81MixedFromRelPath, "p0");
        using (var dbMixed = new WritableSqlFixture(seedMixed))
        {
            ActionOutcome mixedUpdate = ActionExecutor.Execute(
                "UPDATE (PayStubs AS p INNER JOIN Employees AS e ON p.EmpID = e.EmpID), TaxBrackets AS b SET p.GrossPay = 10 WHERE p.StubID = 10",
                dbMixed,
                options: 128);
            Assert.False(mixedUpdate.Succeeded);
            Assert.Equal("NotModelled.MixedFrom", mixedUpdate.Failure?.NotModelled);

            SqlFailure nestedMixed = ExpectSelectFailure(
                dbMixed,
                "SELECT p.StubID FROM ((PayStubs AS p INNER JOIN Employees AS e ON p.EmpID = e.EmpID) INNER JOIN Employees AS e2 ON p.EmpID = e2.EmpID), TaxBrackets AS b ORDER BY p.StubID");
            Assert.Equal("NotModelled.MixedFrom", nestedMixed.NotModelled);

            SqlFailure multiJoinMixed = ExpectSelectFailure(
                dbMixed,
                "SELECT p.StubID FROM (PayStubs AS p INNER JOIN Employees AS e ON p.EmpID = e.EmpID), (TaxBrackets AS b INNER JOIN TaxBrackets AS b2 ON b.BracketID = b2.BracketID) ORDER BY p.StubID");
            Assert.Equal("NotModelled.MixedFrom", multiJoinMixed.NotModelled);
        }

        // Non-UNION derived table in DAO ACCDB CreateQueryDef is now admitted per
        // evidence/r-q114-engine-edges/querydef-complex-shapes-accdb (e2b8846bfb.a1 QSubqFrom); ADO DDL stays refused.
        Assert.Equal(
            "NotModelled.QueryDefSubquery",
            QueryDefinitionCompiler.Compile("SELECT u.City FROM (SELECT City FROM Customers) AS u", isAdoDdl: true).Failure?.NotModelled);

        // Findings 3, 4, 5, 6: TEXT cascade width guard, collation-equal TEXT PK edit, child TEXT UPDATE,
        // populated/self-ref/PK-overlap non-Long ALTER FK, and DAO 3289 precedence over ValidateForeignKey.
        byte[] p0 = ReadHandle(R81AlterFkRelPath, "p0");
        using var db = new WritableSqlFixture(p0);

        // Finding 6: pre-parsed DAO ALTER TABLE ... REFERENCES MissingTable(ID) ON DELETE CASCADE hits 3289 before 3371.
        DdlStatement? preParsed = DdlParser.Parse(
            "ALTER TABLE FxRates ADD CONSTRAINT FK_Bad FOREIGN KEY (CcyCode) REFERENCES MissingTable (CcyCode) ON DELETE CASCADE",
            out SqlFailure? parseFail,
            allowAdoCheck: true);
        Assert.Null(parseFail);
        Assert.NotNull(preParsed);
        BoundDdl? boundDao = DdlBinder.Bind(preParsed!, db, out SqlFailure? bindDaoFail, SchemaRoute.Sql);
        Assert.Null(boundDao);
        Assert.NotNull(bindDaoFail);
        Assert.False(bindDaoFail!.IsNotModelled);
        Assert.Equal(3289, bindDaoFail.Number);

        // Finding 5: populated child, self-ref TEXT, and 1-to-1 PK-overlapping TEXT ALTER FK refuse cleanly.
        Assert.True(ActionExecutor.Execute("CREATE TABLE SelfText (Code TEXT(3) CONSTRAINT PK_ST PRIMARY KEY, ParentCode TEXT(3))", db).Succeeded);
        ActionOutcome selfTextFk = ActionExecutor.Execute(
            "ALTER TABLE SelfText ADD CONSTRAINT FK_ST FOREIGN KEY (ParentCode) REFERENCES SelfText (Code)",
            db,
            options: 128);
        Assert.False(selfTextFk.Succeeded);
        Assert.True(selfTextFk.Failure!.IsNotModelled);

        Assert.True(ActionExecutor.Execute("CREATE TABLE OneText (CcyCode TEXT(3) CONSTRAINT PK_OT PRIMARY KEY)", db).Succeeded);
        ActionOutcome oneToOneTextFk = ActionExecutor.Execute(
            "ALTER TABLE OneText ADD CONSTRAINT FK_OT FOREIGN KEY (CcyCode) REFERENCES Currencies (CcyCode)",
            db,
            options: 128);
        Assert.False(oneToOneTextFk.Succeeded);
        Assert.True(oneToOneTextFk.Failure!.IsNotModelled);

        // evidence/r-q128-ddl-targeted/fk-create-and-alter-{dao,ado}-{accdb,mdb} now records populated Text/DateTime/Currency/Double/Guid ALTER FK;
        // populated Short ALTER FK stays refused by name.
        Assert.True(ActionExecutor.Execute("CREATE TABLE PopShortParent (S SHORT CONSTRAINT PK_PSP PRIMARY KEY)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO PopShortParent (S) VALUES (1)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE PopShortChild (ID LONG CONSTRAINT PK_PSC PRIMARY KEY, S SHORT)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO PopShortChild (ID, S) VALUES (1, 1)", db).Succeeded);
        ActionOutcome populatedShortFk = ActionExecutor.Execute(
            "ALTER TABLE PopShortChild ADD CONSTRAINT FK_PopShort FOREIGN KEY (S) REFERENCES PopShortParent (S)",
            db,
            options: 128);
        Assert.False(populatedShortFk.Succeeded);
        Assert.True(populatedShortFk.Failure!.IsNotModelled);

        // Finding 3: cascading parent TEXT(5) -> child TEXT(3) refuses when new key exceeds child width.
        Assert.True(ActionExecutor.Execute("CREATE TABLE WideParent (Code TEXT(5) CONSTRAINT PK_WP PRIMARY KEY)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE NarrowChild (ID COUNTER CONSTRAINT PK_NC PRIMARY KEY, Code TEXT(3))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO WideParent (Code) VALUES ('EUR')", db).Succeeded);
        Assert.True(ActionExecutor.Execute(
            "ALTER TABLE NarrowChild ADD CONSTRAINT FK_NC_WP FOREIGN KEY (Code) REFERENCES WideParent (Code) ON UPDATE CASCADE ON DELETE CASCADE",
            db,
            options: 128,
            source: ActionErrorSource.Ado).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO NarrowChild (Code) VALUES ('EUR')", db).Succeeded);
        ActionOutcome overflowCascade = ActionExecutor.Execute("UPDATE WideParent SET Code = 'EUROX' WHERE Code = 'EUR'", db, options: 128);
        Assert.False(overflowCascade.Succeeded);
        Assert.True(overflowCascade.Failure!.IsNotModelled);

        // Finding 4: collation-equal parent TEXT PK edit ('EUR' -> 'eur') and child TEXT FK UPDATE refuse cleanly.
        ActionOutcome caseOnlyParent = ActionExecutor.Execute("UPDATE WideParent SET Code = 'eur' WHERE Code = 'EUR'", db, options: 128);
        Assert.False(caseOnlyParent.Succeeded);
        Assert.True(caseOnlyParent.Failure!.IsNotModelled);

        ActionOutcome childTextUpdate = ActionExecutor.Execute("UPDATE NarrowChild SET Code = 'USD' WHERE ID = 1", db, options: 128);
        Assert.False(childTextUpdate.Succeeded);
        Assert.True(childTextUpdate.Failure!.IsNotModelled);
    }
}
