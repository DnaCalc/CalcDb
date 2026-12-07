using System.Text.Json;

using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Storage;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Regression tests for Wave 67 QuerySql reconstruction parity and the SQL parse-render round-trip invariant:
/// - <c>evidence/r-q73-lab-ready-gate/querysql-attr4-aliases-multijoin-groupby-params-accdb/r-q73-q3.a1.json</c>
/// - <c>evidence/r-q75-lab-ready-gate/createquerydef-params-joins-groupby-accdb/*.0d71580177.a1.json</c>
/// - Full sweep over <c>evidence/r-q39-querydef-bytes/*.a1.json</c> verifying every non-PassThrough rendered SQL re-parses cleanly.
/// </summary>
public sealed class QuerySqlWave67Tests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    [Fact]
    public void R_q73_q3_querydef_sql_matches_ace_and_roundtrips()
    {
        byte[] bytes = ReadSnapshot(
            Path.Combine("r-q73-lab-ready-gate", "querysql-attr4-aliases-multijoin-groupby-params-accdb"),
            "after-qdefs-close");
        QueryCatalog qcat = ReadQueries(bytes);

        AssertSql(qcat, "QJoin3",
            "SELECT a.ID, b.Price AS [Ex Tax], c.Label\r\nFROM (A AS a INNER JOIN B AS b ON a.Bid = b.ID) LEFT JOIN C AS c ON b.Cid = c.ID;\r\n");
        AssertSql(qcat, "QGroupTop",
            "SELECT DISTINCTROW TOP 5 a.Bid, b.Cid, Sum(a.Qty) AS TotalQty, Count(*) AS Cnt\r\nFROM A AS a INNER JOIN B AS b ON a.Bid = b.ID\r\nGROUP BY a.Bid, b.Cid\r\nORDER BY a.Bid;\r\n");
        AssertSql(qcat, "QParams",
            "PARAMETERS [User Name] Text ( 255 ), [D] DateTime, [PVal] Value;\r\nSELECT ID, Name\r\nFROM A\r\nWHERE Name = [User Name] OR ID = [PVal];\r\n");
        AssertSql(qcat, "QUnion3",
            "SELECT ID, Name AS Label FROM A UNION ALL SELECT ID, CStr(Price) FROM B UNION SELECT ID, Label FROM C;\r\n");
        AssertSql(qcat, "QDelCol",
            "DELETE D.X\r\nFROM D\r\nWHERE D.X = 10;\r\n");
        AssertSql(qcat, "QDelStar",
            "DELETE D.*\r\nFROM D\r\nWHERE D.ID = 2;\r\n");

        foreach (SavedQuery q in qcat.Queries)
        {
            AssertRoundTripParses(q);
        }
    }

    [Fact]
    public void R_q75_createquerydef_params_joins_groupby_sql_matches_ace_and_roundtrips()
    {
        byte[] bytes = ReadSnapshot(
            Path.Combine("r-q75-lab-ready-gate", "createquerydef-params-joins-groupby-accdb"),
            "after-qdefs-close");
        QueryCatalog qcat = ReadQueries(bytes);

        AssertSql(qcat, "QParamsSel",
            "PARAMETERS [P Cur] Currency, [P Dbl] IEEEDouble, [P Bool] Bit, [P Dt] DateTime, [PTxt] Text ( 20 );\r\nSELECT Id, Code, Amt, Weight, Active, Dt\r\nFROM A\r\nWHERE Amt >= [P Cur] AND Weight >= [P Dbl] AND Active = [P Bool] AND Dt >= [P Dt] AND Code = [PTxt]\r\nORDER BY Id;\r\n");
        AssertSql(qcat, "QParamsUpd",
            "PARAMETERS [pCode] Text ( 20 ), [pDelta] Currency;\r\nUPDATE A SET Amt = Amt + [pDelta]\r\nWHERE Code = [pCode];\r\n");
        AssertSql(qcat, "QJoinLeft",
            "SELECT a.Id, a.Code, b.Tag, b.Val\r\nFROM A AS a LEFT JOIN B AS b ON a.Id = b.AId\r\nORDER BY a.Id, b.Id;\r\n");
        AssertSql(qcat, "QJoinRight",
            "SELECT a.Code, b.Tag\r\nFROM A AS a RIGHT JOIN B AS b ON a.Id = b.AId\r\nORDER BY b.Id;\r\n");
        AssertSql(qcat, "QJoinNested",
            "SELECT a.Code, b.Tag, c.CNote\r\nFROM (A AS a INNER JOIN B AS b ON a.Id = b.AId) LEFT JOIN C AS c ON b.Id = c.BId\r\nORDER BY a.Id, b.Id, c.Id;\r\n");
        AssertSql(qcat, "QJoinRightNested",
            "SELECT a.Code, b.Tag, c.CNote\r\nFROM A AS a RIGHT JOIN (B AS b RIGHT JOIN C AS c ON b.Id = c.BId) ON a.Id = b.AId\r\nORDER BY c.Id;\r\n");
        AssertSql(qcat, "QGroupMulti",
            "SELECT a.Id, a.Code, Count(b.Id) AS Cnt, Sum(b.Val) AS TotalVal\r\nFROM A AS a LEFT JOIN B AS b ON a.Id = b.AId\r\nGROUP BY a.Id, a.Code\r\nORDER BY a.Id;\r\n");
        AssertSql(qcat, "QXtUnaliased",
            "TRANSFORM Count(b.Id)\r\nSELECT a.Code\r\nFROM A AS a LEFT JOIN B AS b ON a.Id = b.AId\r\nGROUP BY a.Code\r\nPIVOT b.Tag;\r\n");

        foreach (SavedQuery q in qcat.Queries)
        {
            AssertRoundTripParses(q);
        }
    }

    [Fact]
    public void All_retained_r_q39_and_r_q50_non_passthrough_queries_render_and_reparse()
    {
        string evidenceRoot = Path.Combine(SqlFixture.Root(), "evidence");
        List<string> records =
        [
            .. Directory.EnumerateFiles(Path.Combine(evidenceRoot, "r-q39-querydef-bytes"), "*.a1.json", SearchOption.AllDirectories),
            .. Directory.EnumerateFiles(Path.Combine(evidenceRoot, "r-q50-jk44-ddl-vis"), "*.a1.json", SearchOption.AllDirectories)
                .Where(p => p.Contains("ddl-view-", StringComparison.OrdinalIgnoreCase)
                         || p.Contains("ddl-proc-", StringComparison.OrdinalIgnoreCase)),
        ];

        Assert.NotEmpty(records);
        int checkedQueries = 0;

        foreach (string recordPath in records)
        {
            byte[]? snapshot = ReadFinalSnapshot(recordPath);
            if (snapshot is null)
            {
                continue;
            }
            QueryCatalog qcat = ReadQueries(snapshot);
            foreach (SavedQuery q in qcat.Queries)
            {
                if (q.Name.StartsWith("~sq_", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                AssertRoundTripParses(q, Path.GetFileName(recordPath));
                checkedQueries++;
            }
        }

        Assert.True(checkedQueries >= 20, $"Expected >= 20 retained saved queries across r-q39 and r-q50, got {checkedQueries}.");
    }

    private static void AssertSql(QueryCatalog qcat, string name, string expected)
    {
        SavedQuery q = qcat.Queries.Single(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        RenderedSql rendered = QuerySql.Render(q);
        Assert.True(rendered.NotModelled is null, $"{name} refused: {rendered.NotModelled}");
        Assert.Equal(expected, rendered.Text);
    }

    private static void AssertRoundTripParses(SavedQuery q, string? context = null)
    {
        RenderedSql rendered = QuerySql.Render(q);
        Assert.True(rendered.NotModelled is null, $"{context ?? q.Name} ({q.Family}): Render failed with {rendered.NotModelled}");
        Assert.NotNull(rendered.Text);

        string sql = rendered.Text!;
        if (q.Family == QueryFamily.PassThrough)
        {
            Assert.False(sql.EndsWith('\0'), $"{q.Name}: PassThrough SQL retained trailing NUL.");
            return;
        }
        if (q.Family == QueryFamily.DataDefinition)
        {
            Assert.False(sql.EndsWith('\0'), $"{q.Name}: DDL SQL retained trailing NUL.");
            DdlStatement? ddl = DdlParser.Parse(sql, out SqlFailure? ddlFailure);
            Assert.True(ddl is not null, $"{context ?? q.Name}: DdlParser failed on:\n{sql}\nFailure: {ddlFailure}");
            return;
        }
        if (q.Family is QueryFamily.Update or QueryFamily.Delete or QueryFamily.Append)
        {
            using ActionSyntax? action = ActionParser.Parse(sql, out SqlFailure? actFailure);
            Assert.True(action is not null, $"{context ?? q.Name}: ActionParser failed on:\n{sql}\nFailure: {actFailure}");
            return;
        }

        using SelectSyntax? select = SqlParser.ParseForDefinition(sql, out SqlFailure? selFailure);
        Assert.True(select is not null, $"{context ?? q.Name} ({q.Family}): SqlParser.ParseForDefinition failed on:\n{sql}\nFailure: {selFailure}");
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

    private static byte[]? ReadFinalSnapshot(string recordPath)
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(recordPath));
        byte[]? last = null;
        string? currentLabel = null;
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            string kind = ev.GetProperty("event").GetString()!;
            if (kind == "files")
            {
                currentLabel = ev.GetProperty("label").GetString()!;
            }
            else if (kind == "handle"
                && currentLabel is not null
                && ev.TryGetProperty("op", out JsonElement op) && op.GetString() == "read"
                && ev.TryGetProperty("bytes", out JsonElement bytesEl))
            {
                last = Convert.FromHexString(bytesEl.GetString()!);
                currentLabel = null;
            }
        }
        return last;
    }
}
