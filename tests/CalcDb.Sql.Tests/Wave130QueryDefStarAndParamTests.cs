using System.Text.Json;

using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Storage;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 130 Track 1 SQL parity tests covering <see cref="QueryDefinitionCompiler"/>:
/// <list type="bullet">
///   <item>Scalar <c>PARAMETERS ...; SELECT * FROM T WHERE ...;</c> byte-exact <c>MSysQueries</c> row parity against
///     sealed ACE 16 fixtures <c>r-cplx-rebuild/create-rb-rich-accdb</c>, <c>r-cplx-rebuild/create-rb-rich-mdb</c>,
///     <c>r-fmt-1/create-accdb-querydef</c>, <c>r-fmt-1/create-mdb-querydef</c>, and
///     <c>r-fmt-2-pres-1/create-pres-accdb</c>.</item>
///   <item>ACCDB <c>PARAMETERS ... BigInt</c> (<c>Flag = 19</c>) and <c>PARAMETERS ... DateTime2</c> (<c>Flag = 20</c>)
///     <c>MSysQueries</c> row parity against the sealed kept pages of
///     <c>r-q47-bigint-expr-edges/bi-params-dao-querydef-accdb</c>,
///     <c>r-q47-bigint-expr-edges/bi-params-ado-cmd-accdb</c>,
///     <c>r-q49-dt2-draftprops/dt2-params-dao-querydef-accdb</c>, and
///     <c>r-q49-dt2-draftprops/dt2-params-ado-cmd-accdb</c>.</item>
///   <item>Refusal-by-name checks for every unrecorded neighbouring <c>SELECT *</c> clause and parameter type.</item>
/// </list>
/// </summary>
public sealed class Wave130QueryDefStarAndParamTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    [Theory]
    [InlineData(
        "be26b1952dbc0bace03265d53203571b9b39a169d32f575c68563ba8e16ca572",
        "QParam",
        "PARAMETERS pMin Currency; SELECT * FROM Parent WHERE Amount >= pMin;",
        "PARAMETERS pMin Currency;\r\nSELECT *\r\nFROM Parent\r\nWHERE Amount >= pMin;\r\n")]
    [InlineData(
        "08fa09985711660d4c8492455bd5cb5ffadc96a062b5bf2ed41a7ca6c54d6fd7",
        "QParam",
        "PARAMETERS pMin Currency; SELECT * FROM Parent WHERE Amount >= pMin;",
        "PARAMETERS pMin Currency;\r\nSELECT *\r\nFROM Parent\r\nWHERE Amount >= pMin;\r\n")]
    [InlineData(
        "6b5197f3c2967d8c4fff5da35b2cec1ed89ac9a1adff713d843c6a9b1dd19b5e",
        "QParam",
        "PARAMETERS pId Long; SELECT * FROM T WHERE ID = pId;",
        "PARAMETERS pId Long;\r\nSELECT *\r\nFROM T\r\nWHERE ID = pId;\r\n")]
    [InlineData(
        "35d3988f095266d7d0563f6cc071525af43f6a41a63f3a14b4ddda3583c0edfa",
        "QParam",
        "PARAMETERS pId Long; SELECT * FROM T WHERE ID = pId;",
        "PARAMETERS pId Long;\r\nSELECT *\r\nFROM T\r\nWHERE ID = pId;\r\n")]
    [InlineData(
        "066cecc96ecc2ee10ddc6ebdbf8bbfc83e65c729e5e0852f7c5c462c9f0eeaeb",
        "QParam",
        "PARAMETERS pId Long; SELECT * FROM T WHERE ID = pId;",
        "PARAMETERS pId Long;\r\nSELECT *\r\nFROM T\r\nWHERE ID = pId;\r\n")]
    public void Parameters_select_star_where_matches_sealed_ace_msysqueries_rows_and_roundtrips(
        string fixtureSha256,
        string queryName,
        string sql,
        string expectedRenderedSql)
    {
        byte[] aceImage = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(fixtureSha256);
        SavedQuery aceQuery = ReadSavedQuery(aceImage, queryName);

        QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile(sql);
        Assert.True(compiled.Succeeded, $"Compile failed for '{sql}': {compiled.Failure}");
        Assert.Equal(aceQuery.Family, compiled.Family);
        AssertRowsEqual(aceQuery.Rows, compiled.Rows!);

        // Publish into a fresh ACCDB empty image and verify QueryCatalog + QuerySql.Render round-trip.
        byte[] emptyAccdb = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(
            "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8");
        using var db = new WritableSqlFixture(emptyAccdb);
        SchemaWriter? writer = db.OpenSchemaWriter(out string? writerFailure);
        Assert.NotNull(writer);
        Assert.Null(writerFailure);

        SchemaOutcome outcome = writer!.CreateQueryDef(
            db.Workspace,
            new CreateQueryDefRequest(queryName, compiled.Family, compiled.Rows!),
            0x40E6A2B93C4A6224UL,
            0x40E6A2B93C4A6224UL,
            out _);
        Assert.True(outcome.Succeeded, outcome.Refused?.NotWritten ?? $"{outcome.Accepted.Open}: {outcome.Accepted.Detail}");
        db.OnSchemaPublished(outcome.ExtentPages);

        SavedQuery roundTripped = ReadSavedQuery(db.Image.Snapshot(), queryName);
        AssertRowsEqual(aceQuery.Rows, roundTripped.Rows);
        RenderedSql rendered = QuerySql.Render(roundTripped);
        Assert.Null(rendered.NotModelled);
        Assert.Equal(expectedRenderedSql, rendered.Text);
    }

    [Fact]
    public void BigInt_parameters_match_sealed_ace_msysqueries_rows_in_r_q47()
    {
        // r-q47-bigint-expr-edges/bi-params-dao-querydef-accdb (pg5 = after-close, with QBiIns MSysObjects.Flags = 0x40 flushed)
        byte[] daoImage = ReadRecordNativeImage("r-q47-bigint-expr-edges", "bi-params-dao-querydef-accdb", "pg5");
        VerifyAgainstRecordQuery(
            daoImage,
            "QBiSel",
            "PARAMETERS p BigInt; SELECT ID, B, p AS pv, VarType(p) AS vt, TypeName(p) AS tn FROM T WHERE B = p ORDER BY ID;",
            expectedParamFlags: [19]);
        VerifyAgainstRecordQuery(
            daoImage,
            "QBiRange",
            "PARAMETERS pLo BigInt, pHi BigInt; SELECT ID, B FROM T WHERE B BETWEEN pLo AND pHi ORDER BY ID;",
            expectedParamFlags: [19, 19]);
        VerifyAgainstRecordQuery(
            daoImage,
            "QBiIns",
            "PARAMETERS pid Long, pv BigInt; INSERT INTO T (ID, B) VALUES (pid, pv);",
            expectedParamFlags: [4, 19]);

        // r-q47-bigint-expr-edges/bi-params-ado-cmd-accdb (after-setup)
        byte[] adoImage = ReadRecordNativeImage("r-q47-bigint-expr-edges", "bi-params-ado-cmd-accdb", "pg1");
        VerifyAgainstRecordQuery(
            adoImage,
            "QBiSel",
            "PARAMETERS p BigInt; SELECT ID, B, p AS pv FROM T WHERE B = p ORDER BY ID;",
            expectedParamFlags: [19]);
    }

    [Fact]
    public void DateTime2_parameters_match_sealed_ace_msysqueries_rows_in_r_q49()
    {
        // r-q49-dt2-draftprops/dt2-params-dao-querydef-accdb (pg3 = after-create-qdefs-live, page 47)
        byte[] daoImage = ReadRecordNativeImage("r-q49-dt2-draftprops", "dt2-params-dao-querydef-accdb", "pg3");
        VerifyAgainstRecordQuery(
            daoImage,
            "QDtSel",
            "PARAMETERS p DateTime2; SELECT ID, D, p AS pv, VarType(p) AS vt, TypeName(p) AS tn FROM T WHERE D = p ORDER BY ID;",
            expectedParamFlags: [20]);
        VerifyAgainstRecordQuery(
            daoImage,
            "QDtRange",
            "PARAMETERS pLo DateTime2, pHi DateTime2; SELECT ID, D FROM T WHERE D BETWEEN pLo AND pHi ORDER BY ID;",
            expectedParamFlags: [20, 20]);
        VerifyAgainstRecordQuery(
            daoImage,
            "QDtIns",
            "PARAMETERS pid Long, pv DateTime2; INSERT INTO T (ID, D) VALUES (pid, pv);",
            expectedParamFlags: [4, 20]);

        // r-q49-dt2-draftprops/dt2-params-ado-cmd-accdb (pg2 = after-setup)
        byte[] adoImage = ReadRecordNativeImage("r-q49-dt2-draftprops", "dt2-params-ado-cmd-accdb", "pg2");
        VerifyAgainstRecordQuery(
            adoImage,
            "QDtSel",
            "PARAMETERS p DateTime2; SELECT ID, D, p AS pv FROM T WHERE D = p ORDER BY ID;",
            expectedParamFlags: [20]);
    }

    [Theory]
    [InlineData("SELECT * FROM T WHERE ID > 1 ORDER BY ID", "NotModelled.QueryDefStarWithClauses")]
    [InlineData("SELECT DISTINCT * FROM T", "NotModelled.QueryDefStarWithClauses")]
    [InlineData("SELECT TOP 5 * FROM T", "NotModelled.QueryDefStarWithClauses")]
    [InlineData("SELECT * FROM T GROUP BY ID", "NotModelled.QueryDefStarWithClauses")]
    [InlineData("SELECT * FROM T WITH OWNERACCESS OPTION", "NotModelled.QueryDefStarWithClauses")]
    [InlineData("PARAMETERS pId Long; SELECT * FROM T;", "NotModelled.QueryDefStarWithClauses")]
    [InlineData("PARAMETERS pName Text(20); SELECT * FROM T WHERE Name = pName;", "NotModelled.QueryDefStarWithClauses")]
    [InlineData("PARAMETERS p BigInt; SELECT * FROM T WHERE B = p;", "NotModelled.QueryDefStarWithClauses")]
    [InlineData("PARAMETERS p DateTime2; SELECT * FROM T WHERE D = p;", "NotModelled.QueryDefStarWithClauses")]
    [InlineData("PARAMETERS p1 Long, p2 Long; SELECT * FROM T WHERE ID = p1 OR ID = p2;", "NotModelled.QueryDefStarWithClauses")]
    [InlineData("PARAMETERS pD Double; SELECT * FROM T WHERE V = pD;", "NotModelled.QueryDefStarWithClauses")]
    [InlineData("PARAMETERS pDt DateTime; SELECT * FROM T WHERE D = pDt;", "NotModelled.QueryDefStarWithClauses")]
    [InlineData("PARAMETERS pB Bit; SELECT * FROM T WHERE F = pB;", "NotModelled.QueryDefStarWithClauses")]
    [InlineData("PARAMETERS p BigInt; UPDATE T SET B = p WHERE ID = 1;", "NotModelled.QueryDefParameterType")]
    [InlineData("PARAMETERS p DateTime2; UPDATE T SET D = p WHERE ID = 1;", "NotModelled.QueryDefParameterType")]
    [InlineData("PARAMETERS p BigInt; DELETE FROM T WHERE B = p;", "NotModelled.QueryDefParameterType")]
    [InlineData("PARAMETERS p DateTime2; DELETE FROM T WHERE D = p;", "NotModelled.QueryDefParameterType")]
    // PARAMETERS ... Value is admitted for DAO SELECT per evidence/r-q82-ready-gate/querydef-bracketed-params-form-path-and-pivot-in-accdb (8117ccb851.a1);
    // action queries with Value and unrecorded types (Single, Guid, LongText, unsized Text) stay refused.
    [InlineData("PARAMETERS pVal Value; UPDATE T SET V = pVal WHERE ID = 1;", "NotModelled.QueryDefParameterType")]
    [InlineData("PARAMETERS pS Single; SELECT ID FROM T;", "NotModelled.QueryDefParameterType")]
    [InlineData("PARAMETERS pG Guid; SELECT ID FROM T;", "NotModelled.QueryDefParameterType")]
    [InlineData("PARAMETERS pM LongText; SELECT ID FROM T;", "NotModelled.QueryDefParameterType")]
    [InlineData("PARAMETERS pT Text; SELECT ID FROM T;", "NotModelled.QueryDefParameterType")]
    public void Unrecorded_star_clauses_and_parameter_types_stay_refused_by_name(string sql, string expectedNotModelled)
    {
        QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile(sql);
        Assert.False(compiled.Succeeded);
        Assert.NotNull(compiled.Failure);
        Assert.Equal(expectedNotModelled, compiled.Failure!.NotModelled);
    }

    [Theory]
    [InlineData("PARAMETERS pId Long; SELECT * FROM T WHERE ID = pId;", "NotModelled.QueryDefStarWithClauses")]
    [InlineData("PARAMETERS p BigInt; SELECT ID FROM T WHERE B = p;", "NotModelled.QueryDefParameterType")]
    [InlineData("PARAMETERS p DateTime2; SELECT ID FROM T WHERE D = p;", "NotModelled.QueryDefParameterType")]
    [InlineData("PARAMETERS pid Long, pv BigInt; INSERT INTO T (ID, B) VALUES (pid, pv);", "NotModelled.QueryDefParameterType")]
    [InlineData("PARAMETERS pid Long, pv DateTime2; INSERT INTO T (ID, D) VALUES (pid, pv);", "NotModelled.QueryDefParameterType")]
    public void Ado_ddl_start_flag_refuses_dao_only_star_params_and_bigint_datetime2_params(string sql, string expectedNotModelled)
    {
        QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile(sql, isAdoDdl: true);
        Assert.False(compiled.Succeeded);
        Assert.NotNull(compiled.Failure);
        Assert.Equal(expectedNotModelled, compiled.Failure!.NotModelled);
    }

    [Fact]
    public void Create_procedure_inline_parameters_in_body_is_refused_by_name()
    {
        byte[] emptyAccdb = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(
            "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8");
        using var db = new WritableSqlFixture(emptyAccdb);
        DdlStatement? stmt = DdlParser.Parse(
            "CREATE PROCEDURE PInline AS PARAMETERS p Long; SELECT ID FROM T WHERE ID = p;",
            out SqlFailure? parseFailure,
            allowAdoCheck: true);
        Assert.NotNull(stmt);
        Assert.Null(parseFailure);
        BoundDdl? bound = DdlBinder.Bind(
            stmt!,
            db,
            out SqlFailure? failure,
            route: SchemaRoute.Ado);
        Assert.Null(bound);
        Assert.NotNull(failure);
        Assert.Equal("NotModelled.DdlCreateProcedureInlineParameters", failure!.NotModelled);
    }

    private static void VerifyAgainstRecordQuery(byte[] aceImage, string queryName, string sql, short[] expectedParamFlags)
    {
        SavedQuery aceQuery = ReadSavedQuery(aceImage, queryName);
        QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile(sql);
        Assert.True(compiled.Succeeded, $"{queryName}: {compiled.Failure}");
        Assert.Equal(aceQuery.Family, compiled.Family);
        AssertRowsEqual(aceQuery.Rows, compiled.Rows!);

        short[] actualFlags = [.. compiled.Rows!.Where(static r => r.Attribute == QueryAttributes.Parameter).Select(static r => r.Flag!.Value)];
        Assert.Equal(expectedParamFlags, actualFlags);
        Assert.All(compiled.Rows!.Where(static r => r.Attribute == QueryAttributes.Parameter), static r => Assert.Null(r.LvExtra));
    }

    private static SavedQuery ReadSavedQuery(byte[] image, string queryName)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 64);
        CatalogSnapshot catalog = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? catFail)!;
        Assert.Null(catFail);
        QueryCatalog qcat = QueryCatalog.Read(cache, D, catalog, file.PageCount, out string? qFail)!;
        Assert.Null(qFail);
        return qcat.Queries.Single(q => string.Equals(q.Name, queryName, StringComparison.OrdinalIgnoreCase));
    }

    private static byte[] ReadRecordNativeImage(string folderName, string questionName, string handleName)
    {
        string folder = Path.Combine(SqlFixture.Root(), "evidence", folderName, questionName);
        string recordPath = Directory.GetFiles(folder, "*.json").OrderByDescending(static p => p, StringComparer.Ordinal).First();
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(recordPath));
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            if (ev.TryGetProperty("op", out JsonElement op)
                && op.ValueKind == JsonValueKind.String
                && op.GetString() == "read"
                && ev.TryGetProperty("handle", out JsonElement handle)
                && handle.ValueKind == JsonValueKind.String
                && handle.GetString() == handleName
                && ev.TryGetProperty("bytes", out JsonElement bytes)
                && bytes.ValueKind == JsonValueKind.String)
            {
                return Convert.FromHexString(bytes.GetString()!);
            }
        }
        throw new InvalidOperationException($"Native read handle '{handleName}' not found in {recordPath}.");
    }

    private static void AssertRowsEqual(IReadOnlyList<QueryRow> expected, IReadOnlyList<QueryRow> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < expected.Count; i++)
        {
            QueryRow e = expected[i];
            QueryRow a = actual[i];
            Assert.Equal(e.Attribute, a.Attribute);
            Assert.Equal(e.Flag, a.Flag);
            Assert.Equal(e.LvExtra, a.LvExtra);
            Assert.Equal(e.Name1, a.Name1);
            Assert.Equal(e.Name2, a.Name2);
            Assert.Equal(e.Expression, a.Expression);
            Assert.Equal(e.Order, a.Order);
        }
    }
}
