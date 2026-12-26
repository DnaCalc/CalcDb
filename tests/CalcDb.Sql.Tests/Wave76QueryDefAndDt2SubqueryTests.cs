using System.Text.Json;
using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 76 regression tests for:
/// <list type="bullet">
/// <item><c>BUG-CRB-117</c>: <see cref="QueryDefinitionCompiler"/> joined <c>UPDATE</c>/<c>DELETE</c>,
/// action <c>WHERE</c> subqueries, <c>DELETE DISTINCTROW</c>, explicit <c>DELETE D.X</c>/<c>D.*</c>
/// (<c>evidence/r-q73-lab-ready-gate/querysql-attr4-aliases-multijoin-groupby-params-accdb/r-q73-q3.a1.json</c>
/// <c>QDelCol</c>, <c>QDelStar</c>), <see cref="QuerySql"/> identifier bracketing with interior <c>]</c>, and
/// honest <c>NotModelled.FieldType</c> refusal on unprobed <c>GUID = GUID</c> / <c>GUID IS NULL</c>.</item>
/// <item>Wave 75 follow-up: <see cref="BoundSelect"/> scalar <c>DATETIME2</c> subquery <c>IsExtendedDateTime</c>
/// propagation (<c>evidence/r-q49-dt2-draftprops/dt2-select-*</c>, <c>evidence/r-q77-lab-ready-gate/sql-replace-default-dt2-forms-and-guid-where</c>).</item>
/// </list>
/// </summary>
public sealed class Wave76QueryDefAndDt2SubqueryTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    [Fact]
    public void QueryDefinitionCompiler_QDelCol_and_QDelStar_match_r_q73_q3_MSysQueries_rows_and_roundtrip()
    {
        // evidence/r-q73-lab-ready-gate/querysql-attr4-aliases-multijoin-groupby-params-accdb/r-q73-q3.a1.json
        // (calls 30, 32, 74, 78): QDelCol ("DELETE D.X FROM D WHERE D.X = 10") and QDelStar ("DELETE D.* FROM D WHERE D.ID = 2").
        byte[] aceClosed = ReadSnapshot(
            Path.Combine("r-q73-lab-ready-gate", "querysql-attr4-aliases-multijoin-groupby-params-accdb"),
            "after-qdefs-close");
        QueryCatalog aceCat = ReadQueries(aceClosed);

        AssertMatchesAceDeleteRows(aceCat, "QDelCol", "DELETE D.X FROM D WHERE D.X = 10", "DELETE D.X\r\nFROM D\r\nWHERE D.X = 10;\r\n");
        AssertMatchesAceDeleteRows(aceCat, "QDelStar", "DELETE D.* FROM D WHERE D.ID = 2", "DELETE D.*\r\nFROM D\r\nWHERE D.ID = 2;\r\n");

        // Bare DELETE FROM / DELETE * FROM remain admitted (r-q39-querydef-bytes/action-delete-accdb,
        // r-fix-expr-sql/querydef-create-texts-reopen Rf3).
        QueryDefinitionCompilation bareStar = QueryDefinitionCompiler.Compile("DELETE * FROM One");
        Assert.True(bareStar.Succeeded, bareStar.Failure?.ToString());
        Assert.Equal(QueryFamily.Delete, bareStar.Family);
        Assert.DoesNotContain(bareStar.Rows!, static r => r.Attribute == QueryAttributes.Output);

        QueryDefinitionCompilation bareFrom = QueryDefinitionCompiler.Compile("DELETE FROM T WHERE ID = 1");
        Assert.True(bareFrom.Succeeded, bareFrom.Failure?.ToString());
        Assert.Equal(QueryFamily.Delete, bareFrom.Family);
        Assert.DoesNotContain(bareFrom.Rows!, static r => r.Attribute == QueryAttributes.Output);
    }

    [Theory]
    [InlineData("UPDATE A INNER JOIN B ON A.ID = B.ID SET V = 1", "NotModelled.QueryDefJoinedUpdate")]
    [InlineData("UPDATE (A INNER JOIN B ON A.ID = B.ID) SET V = 1 WHERE A.ID = 1", "NotModelled.QueryDefJoinedUpdate")]
    [InlineData("DELETE A.* FROM A INNER JOIN B ON A.ID = B.ID", "NotModelled.QueryDefJoinedDelete")]
    [InlineData("DELETE DISTINCTROW FROM D WHERE D.ID = 1", "NotModelled.QueryDefDeleteDistinctRow")]
    [InlineData("DELETE DISTINCTROW D.* FROM D WHERE D.ID = 1", "NotModelled.QueryDefDeleteDistinctRow")]
    [InlineData("DELETE X FROM D WHERE X = 1", "NotModelled.QueryDefDeleteTarget")]
    [InlineData("DELETE [D].[X] FROM D WHERE D.X = 1", "NotModelled.QueryDefDelimitedIdentifier")]
    [InlineData("DELETE D . X FROM D WHERE D.X = 1", "NotModelled.QueryDefDelimitedIdentifier")]
    [InlineData("PARAMETERS p Long; DELETE D.* FROM D WHERE D.ID = p", "NotModelled.QueryDefActionParameters")]
    [InlineData("UPDATE T SET V = 1 WHERE ID IN (SELECT ID FROM U)", "NotModelled.QueryDefActionSubquery")]
    [InlineData("UPDATE T SET V = 1 WHERE EXISTS (SELECT 1 FROM U WHERE U.ID = T.ID)", "NotModelled.QueryDefActionSubquery")]
    [InlineData("DELETE FROM T WHERE ID = (SELECT Max(ID) FROM U)", "NotModelled.QueryDefActionSubquery")]
    [InlineData("DELETE FROM T WHERE EXISTS (SELECT 1 FROM U WHERE U.ID = T.ID)", "NotModelled.QueryDefActionSubquery")]
    [InlineData("INSERT INTO T (ID) SELECT ID FROM U WHERE ID IN (SELECT ID FROM W)", "NotModelled.QueryDefActionSubquery")]
    [InlineData("INSERT INTO T (V) SELECT (SELECT Max(V) FROM W) FROM U", "NotModelled.QueryDefActionSubquery")]
    [InlineData("SELECT ID INTO Dst FROM Src WHERE ID IN (SELECT ID FROM U)", "NotModelled.QueryDefActionSubquery")]
    [InlineData("SELECT (SELECT Max(ID) FROM U) AS M INTO Dst FROM Src", "NotModelled.QueryDefActionSubquery")]
    public void QueryDefinitionCompiler_refuses_unprobed_joined_action_distinctrow_and_subquery_shapes(
        string sql,
        string expectedNotModelled)
    {
        QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile(sql);
        Assert.False(compiled.Succeeded, $"Expected refusal {expectedNotModelled} for: {sql}");
        Assert.NotNull(compiled.Failure);
        Assert.Equal(expectedNotModelled, compiled.Failure!.NotModelled);
    }

    [Fact]
    public void QuerySql_QuoteIdentifier_brackets_names_containing_interior_closing_bracket()
    {
        // BUG-CRB-117: QuoteIdentifier must not treat "[A]B]" as already bracketed when an interior ']' appears.
        var rows = new List<QueryRow>
        {
            new(default, 0, QueryAttributes.Start, null, 0, null, null, null, [0, 0, 0, 1]),
            new(default, 0, QueryAttributes.End, null, null, null, null, null, [0, 0, 0, 1]),
            new(default, 0, QueryAttributes.Output, "ID", 0, null, "[A]B]", null, [0, 0, 0, 1]),
            new(default, 0, QueryAttributes.Source, null, null, null, "[T]X]", null, [0, 0, 0, 1]),
        };
        byte[] emptyAccdb = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Ace2007, NewDatabaseRequest.GeneralLegacySort, NewDatabaseRequest.WesternCodePage, 0),
            D);
        using var db = new WritableSqlFixture(emptyAccdb);
        SchemaWriter writer = db.OpenSchemaWriter(out _)!;
        SchemaOutcome outcome = writer.CreateQueryDef(db.Workspace, new CreateQueryDefRequest("QBracket", QueryFamily.Select, rows), 0, 0, out _);
        Assert.True(outcome.Succeeded, $"{outcome.Refused?.NotWritten ?? outcome.Accepted.Detail}");
        db.OnSchemaPublished(outcome.ExtentPages);
        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        }

        CatalogSnapshot cat = CatalogBootstrap.Open(db.Cache, D, db.PageCount, out _)!;
        QueryCatalog qcat = QueryCatalog.Read(db.Cache, D, cat, db.PageCount, out _)!;
        SavedQuery saved = qcat.Queries.Single(q => q.Name == "QBracket");
        RenderedSql rendered = QuerySql.Render(saved);
        Assert.Null(rendered.NotModelled);
        Assert.Equal("SELECT ID AS [[A]B]]\r\nFROM [[T]X]];\r\n", rendered.Text);
    }

    [Fact]
    public void Scalar_DATETIME2_subquery_preserves_ExtendedDateTimeTag_in_comparison_and_date_functions()
    {
        // Wave 75 follow-up (evidence/r-q49-dt2-draftprops/dt2-select-compare-accdb, dt2-select-funcs-convert-dao-ado-accdb;
        // evidence/r-q77-lab-ready-gate/sql-replace-default-dt2-forms-and-guid-where c92cc58be8.a1 handle p1).
        byte[] dt2Bytes = ReadHandle(
            Path.Combine("r-q77-lab-ready-gate", "sql-replace-default-dt2-forms-and-guid-where"),
            "p1");
        using var db = new WritableSqlFixture(dt2Bytes, readOnly: true);

        // TDT2 rows in c92cc58be8.a1 p1:
        // Id=1: 2026-06-01 08:09:10.0000000
        // Id=2: 2026-06-02 00:00:00.0000000
        // Id=3: 0001-01-01 00:00:00.0000000
        // Id=4: 9999-12-31 23:59:59.9999999
        // Id=5: 2026-03-05 13:45:01.0000000
        // Id=6: 2026-03-05 00:00:00.0000000
        // Id=7: NULL (two DATETIME2 operands with Null fail ACE 3464 per dt2-select-compare-accdb).
        using (BoundSelect? nullFailPlan = BoundSelect.Prepare("SELECT Id FROM TDT2 WHERE D = (SELECT D FROM TDT2 WHERE Id = 1) ORDER BY Id", db, out SqlFailure? bindFail))
        {
            Assert.Null(bindFail);
            using SelectCursor? nullFailCur = SelectCursor.Open(nullFailPlan!, db, ResultKind.Snapshot, out SqlFailure? openFail);
            Assert.Null(nullFailCur);
            Assert.NotNull(openFail);
            Assert.Equal(3464, openFail!.Number);
        }

        // Delete the NULL row (Id=7) on a writable copy so chronological DATETIME2 = and > against a scalar
        // DATETIME2 subquery evaluate cleanly across every non-null boundary row.
        using var nonNullDb = new WritableSqlFixture(dt2Bytes);
        Assert.True(ActionExecutor.Execute("DELETE FROM TDT2 WHERE Id = 7", nonNullDb, options: 128).Succeeded);

        Assert.Equal([1], ReadIds(nonNullDb, "SELECT Id FROM TDT2 WHERE D = (SELECT D FROM TDT2 WHERE Id = 1) ORDER BY Id"));
        Assert.Equal([3], ReadIds(nonNullDb, "SELECT Id FROM TDT2 WHERE D = (SELECT D FROM TDT2 WHERE Id = 3) ORDER BY Id"));
        Assert.Equal([4], ReadIds(nonNullDb, "SELECT Id FROM TDT2 WHERE D = (SELECT D FROM TDT2 WHERE Id = 4) ORDER BY Id"));
        Assert.Equal([2, 4], ReadIds(nonNullDb, "SELECT Id FROM TDT2 WHERE D > (SELECT D FROM TDT2 WHERE Id = 1) ORDER BY Id"));

        // Date functions over a scalar DATETIME2 subquery (Year / Month / Day) must decode via ExtendedDateTimeTag.
        Assert.Equal("2026", db.ReadSelect("SELECT Year((SELECT D FROM TDT2 WHERE Id = 1)) AS Y FROM TDT2 WHERE Id = 1")[0][0].Integer);
        Assert.Equal("6", db.ReadSelect("SELECT Month((SELECT D FROM TDT2 WHERE Id = 1)) AS M FROM TDT2 WHERE Id = 1")[0][0].Integer);
        Assert.Equal("1", db.ReadSelect("SELECT Day((SELECT D FROM TDT2 WHERE Id = 1)) AS Dy FROM TDT2 WHERE Id = 1")[0][0].Integer);
        Assert.Equal("9999", db.ReadSelect("SELECT Year((SELECT D FROM TDT2 WHERE Id = 4)) AS Y FROM TDT2 WHERE Id = 4")[0][0].Integer);

        // DATETIME2 IN subquery is now admitted (evidence/r-q108-ready-gate/sql-aggregates-mixed-order-and-subquery-types-accdb-mdb
        // 3ea204a5af.a1 call 1416); unprobed NOT IN / ANY / ALL subqueries over DATETIME2 stay refused cleanly at bind time.
        Assert.Equal([], ReadIds(db, "SELECT Id FROM TDT2 WHERE D IN (SELECT D FROM TDT2 WHERE Id = 999)"));
        foreach (string unprobedSql in new[]
        {
            "SELECT Id FROM TDT2 WHERE D NOT IN (SELECT D FROM TDT2 WHERE Id = 999)",
            "SELECT Id FROM TDT2 WHERE D = ANY (SELECT D FROM TDT2 WHERE Id = 1)",
        })
        {
            using BoundSelect? bad = BoundSelect.Prepare(unprobedSql, db, out SqlFailure? badFail);
            Assert.Null(bad);
            Assert.NotNull(badFail);
            Assert.Equal("NotModelled.FieldType", badFail!.NotModelled);
        }
    }

    [Fact]
    public void Unprobed_GUID_column_to_column_equality_and_IsNull_remain_honestly_refused()
    {
        // evidence/r-q77-lab-ready-gate/sql-replace-default-dt2-forms-and-guid-where (c92cc58be8.a1 handle p0):
        // TG(Id PK, R GUID). GUID = GUID, GUID <> GUID, and GUID IS NULL lack deciding ACE records and stay NotModelled.FieldType.
        byte[] baseBytes = ReadHandle(
            Path.Combine("r-q77-lab-ready-gate", "sql-replace-default-dt2-forms-and-guid-where"),
            "p0");
        using var db = new WritableSqlFixture(baseBytes, readOnly: true);

        foreach (string sql in new[]
        {
            "SELECT Id FROM TG WHERE R = R",
            "SELECT Id FROM TG WHERE R <> R",
            "SELECT Id FROM TG WHERE R Is Null",
            "SELECT Id FROM TG WHERE R Is Not Null",
        })
        {
            using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? failure);
            Assert.Null(plan);
            Assert.NotNull(failure);
            Assert.Equal("NotModelled.FieldType", failure!.NotModelled);
        }
    }

    private static void AssertMatchesAceDeleteRows(QueryCatalog aceCat, string name, string inputSql, string expectedRenderedSql)
    {
        SavedQuery aceQuery = aceCat.Queries.Single(q => string.Equals(q.Name, name, StringComparison.OrdinalIgnoreCase));
        QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile(inputSql);
        Assert.True(compiled.Succeeded, $"{name}: {compiled.Failure}");
        Assert.Equal(QueryFamily.Delete, compiled.Family);

        IReadOnlyList<QueryRow> actualRows = compiled.Rows!;
        Assert.Equal(aceQuery.Rows.Count, actualRows.Count);
        for (int i = 0; i < aceQuery.Rows.Count; i++)
        {
            QueryRow e = aceQuery.Rows[i];
            QueryRow a = actualRows[i];
            Assert.Equal((e.Attribute, e.Flag, e.LvExtra, e.Name1, e.Name2, e.Expression), (a.Attribute, a.Flag, a.LvExtra, a.Name1, a.Name2, a.Expression));
            Assert.Equal(e.Order, a.Order);
        }

        // Round-trip through SchemaWriter.CreateQueryDef + QueryCatalog.Read + QuerySql.Render.
        byte[] emptyAccdb = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Ace2007, NewDatabaseRequest.GeneralLegacySort, NewDatabaseRequest.WesternCodePage, 0),
            D);
        using var db = new WritableSqlFixture(emptyAccdb);
        SchemaWriter writer = db.OpenSchemaWriter(out _)!;
        SchemaOutcome outcome = writer.CreateQueryDef(db.Workspace, new CreateQueryDefRequest(name, compiled.Family, actualRows), 0, 0, out _);
        Assert.True(outcome.Succeeded, $"{name}: {outcome.Refused?.NotWritten ?? outcome.Accepted.Detail}");
        db.OnSchemaPublished(outcome.ExtentPages);
        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        }

        CatalogSnapshot cat = CatalogBootstrap.Open(db.Cache, D, db.PageCount, out _)!;
        QueryCatalog qcat = QueryCatalog.Read(db.Cache, D, cat, db.PageCount, out _)!;
        SavedQuery saved = qcat.Queries.Single(q => string.Equals(q.Name, name, StringComparison.OrdinalIgnoreCase));
        RenderedSql rendered = QuerySql.Render(saved);
        Assert.Null(rendered.NotModelled);
        Assert.Equal(expectedRenderedSql, rendered.Text);
    }

    private static int[] ReadIds(WritableSqlFixture db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.True(plan is not null && bindFail is null, $"Bind failed for '{sql}': {bindFail}");
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? openFail);
        Assert.True(cur is not null && openFail is null, $"Open failed for '{sql}': {openFail}");
        var ids = new List<int>();
        for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
            ids.Add((int)v.Int64);
        }
        return [.. ids];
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

    private static byte[] ReadSnapshot(string evidenceRelativeDir, string label)
    {
        string dir = Path.Combine(SqlFixture.Root(), "evidence", evidenceRelativeDir);
        string recordPath = Directory.EnumerateFiles(dir, "*.a1.json").Single();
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
        throw new InvalidOperationException($"Label '{label}' not found in {recordPath}.");
    }

    private static byte[] ReadHandle(string evidenceRelativeDir, string handleName)
    {
        string dir = Path.Combine(SqlFixture.Root(), "evidence", evidenceRelativeDir);
        string recordPath = Directory.EnumerateFiles(dir, "*.a1.json").Single();
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(recordPath));
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            if (ev.TryGetProperty("op", out JsonElement op) && op.ValueKind == JsonValueKind.String && op.GetString() == "read"
                && ev.TryGetProperty("handle", out JsonElement h) && h.ValueKind == JsonValueKind.String && h.GetString() == handleName
                && ev.TryGetProperty("bytes", out JsonElement bytesEl))
            {
                return Convert.FromHexString(bytesEl.GetString()!);
            }
        }
        throw new InvalidOperationException($"Handle '{handleName}' not found in {recordPath}.");
    }
}
