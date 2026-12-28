using System.Text.Json;

using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Corpus;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Byte-for-byte replay of every stretch-1 <c>evidence/r-q39-querydef-bytes</c> question through
/// <see cref="QueryDefinitionCompiler.Compile"/>, <see cref="SchemaWriter.CreateQueryDef"/>, and
/// <see cref="TransactionCoordinator.PublishCloseCommit"/>, asserting every byte of every page both while the
/// database is still open (<c>pg1</c>/<c>pg2</c>) and after <c>Close</c> (<c>pg2</c>/<c>pg3</c>).
/// </summary>
public sealed class QueryDefBytesReplayTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    [Theory]
    [InlineData("select-star-accdb", "Q1", "SELECT * FROM T", null)]
    [InlineData("select-star-mdb", "Q1", "SELECT * FROM T", null)]
    [InlineData("select-cols-accdb", "Q1", "SELECT ID, V AS Val FROM T", null)]
    [InlineData("select-where-order-accdb", "Q1", "SELECT ID, V FROM T WHERE V > 10 ORDER BY ID DESC, V", null)]
    [InlineData("select-where-order-mdb", "Q1", "SELECT ID, V FROM T WHERE V > 10 ORDER BY ID DESC, V", null)]
    [InlineData("select-params-accdb", "Q1", "PARAMETERS pId Long, pW Text(20); SELECT ID, V FROM T WHERE ID = pId AND W = pW", null)]
    [InlineData("select-params-mdb", "Q1", "PARAMETERS pId Long, pW Text(20); SELECT ID, V FROM T WHERE ID = pId AND W = pW", null)]
    [InlineData("expr-len-32-accdb", "Q1", "SELECT ID FROM T WHERE W = 'aaaaaaaaaaaaaaaaaaaaaaaaaa'", null)]
    [InlineData("expr-len-33-accdb", "Q1", "SELECT ID FROM T WHERE W = 'aaaaaaaaaaaaaaaaaaaaaaaaaaa'", null)]
    [InlineData("long-expr-accdb", "Q1", "SELECT ID FROM T WHERE W = 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa'", null)]
    [InlineData("long-expr-mdb", "Q1", "SELECT ID FROM T WHERE W = 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa'", null)]
    [InlineData("action-delete-accdb", "QDel", "DELETE FROM T WHERE ID = 1", null)]
    [InlineData("action-update-accdb", "QUpd", "UPDATE T SET V = 1, W = 'x' WHERE ID = 1", null)]
    [InlineData("action-update-mdb", "QUpd", "UPDATE T SET V = 1, W = 'x' WHERE ID = 1", null)]
    [InlineData("action-insert-values-accdb", "QInsVal", "INSERT INTO T (ID, V, W) VALUES (1, 10, 'a')", null)]
    [InlineData("action-insert-select-accdb", "QInsSel", "INSERT INTO T (ID, V) SELECT ID, V FROM T WHERE V > 0", null)]
    [InlineData("action-select-into-accdb", "QMake", "SELECT ID, V INTO T2 FROM T WHERE V > 0", null)]
    [InlineData("crosstab-accdb", "QXtab", "TRANSFORM Count(ID) AS Cnt SELECT V FROM T GROUP BY V PIVOT W", null)]
    [InlineData("ddl-accdb", "QDdl", "CREATE TABLE T2 (A LONG)", null)]
    [InlineData("passthrough-accdb", "QPass", "SELECT 1", "ODBC;DSN=CalcDbProbeNoSuchDsn;")]
    [InlineData("union-accdb", "QUnion", "SELECT ID FROM T UNION SELECT V FROM T", null)]
    [InlineData("union-all-accdb", "QUnionAll", "SELECT ID FROM T UNION ALL SELECT V FROM T", null)]
    public void Single_query_matches_ace_byte_exact_open_and_close(string question, string name, string sql, string? connect)
    {
        Dictionary<string, byte[]> snaps = ReadSnapshots(question);
        byte[] before = snaps["pg0"];
        byte[] aceOpen = snaps["pg1"];
        byte[] aceClose = snaps["pg2"];

        (ulong created, ulong vacUpdated, ulong liveUpdated) = ExtractQueryDates(aceOpen, name);

        QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile(sql, connect);
        Assert.True(compiled.Succeeded, $"{question}: compile failed: {compiled.Failure}");

        using var db = new WritableSqlFixture(before);
        SchemaWriter? writer = db.OpenSchemaWriter(out string? writerFailure);
        Assert.NotNull(writer);
        Assert.Null(writerFailure);

        var request = new CreateQueryDefRequest(name, compiled.Family, compiled.Rows!);
        SchemaOutcome outcome = writer!.CreateQueryDef(db.Workspace, request, created, liveUpdated, out int objectId, initialDateUpdateBits: vacUpdated);
        Assert.True(outcome.Succeeded, $"{question}: CreateQueryDef failed: {outcome.Refused?.NotWritten ?? outcome.Accepted.Detail}");
        Assert.Equal(int.MinValue, objectId);
        db.OnSchemaPublished(outcome.ExtentPages);

        AssertImageEqual($"{question} (after-create-open)", aceOpen, db.Image.Snapshot());

        (MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
        Assert.Equal(MutationOpen.None, closeOpen);
        Assert.Null(closeDetail);

        AssertImageEqual($"{question} (after-close)", aceClose, db.Image.Snapshot());

        // Round-trip readback through QueryCatalog and QuerySql.Render.
        using var verifyFile = new MemoryDatabaseFile(db.Image.Snapshot(), D.PageSize);
        var verifyCache = new PageCache(verifyFile, verifyFile.Incarnation, D.PageSize, 64);
        CatalogSnapshot catalog = CatalogBootstrap.Open(verifyCache, D, verifyFile.PageCount, out CatalogFailure? catFail)!;
        Assert.Null(catFail);
        QueryCatalog qcat = QueryCatalog.Read(verifyCache, D, catalog, verifyFile.PageCount, out string? qFail)!;
        Assert.Null(qFail);
        SavedQuery saved = Assert.Single(qcat.Queries);
        Assert.Equal(name, saved.Name);
        Assert.Equal(compiled.Family, saved.Family);
        RenderedSql rendered = QuerySql.Render(saved);
        Assert.Null(rendered.NotModelled);
        if (ReadRecordedSql(question) is { } recordedSql)
        {
            Assert.Equal(recordedSql, rendered.Text);
        }
        else
        {
            // expr-len-32-accdb, expr-len-33-accdb, long-expr-mdb do not reopen to read qdr.SQL; check the WHERE literal round-trip.
            Assert.Contains("WHERE W = 'aaa", rendered.Text, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("two-queries-accdb")]
    [InlineData("two-queries-mdb")]
    public void Two_queries_match_ace_byte_exact_at_every_step(string question)
    {
        Dictionary<string, byte[]> snaps = ReadSnapshots(question);
        byte[] before = snaps["pg0"];
        byte[] aceAfterQ1 = snaps["pg1"];
        byte[] aceAfterQ2 = snaps["pg2"];
        byte[] aceClose = snaps["pg3"];

        (ulong q1Created, ulong q1VacUpd, ulong q1LiveUpd) = ExtractQueryDates(aceAfterQ1, "Q1");
        (ulong q2Created, ulong q2VacUpd, ulong q2LiveUpd) = ExtractQueryDates(aceAfterQ2, "Q2");

        QueryDefinitionCompilation c1 = QueryDefinitionCompiler.Compile("SELECT * FROM T");
        QueryDefinitionCompilation c2 = QueryDefinitionCompiler.Compile("SELECT ID FROM T WHERE V > 0");
        Assert.True(c1.Succeeded);
        Assert.True(c2.Succeeded);

        using var db = new WritableSqlFixture(before);

        SchemaWriter w1 = db.OpenSchemaWriter(out _)!;
        SchemaOutcome o1 = w1.CreateQueryDef(db.Workspace, new CreateQueryDefRequest("Q1", c1.Family, c1.Rows!), q1Created, q1LiveUpd, out int id1, initialDateUpdateBits: q1VacUpd);
        Assert.True(o1.Succeeded, $"{question} Q1 failed: {o1.Refused?.NotWritten ?? o1.Accepted.Detail}");
        Assert.Equal(int.MinValue, id1);
        db.OnSchemaPublished(o1.ExtentPages);
        AssertImageEqual($"{question} (after Q1 open)", aceAfterQ1, db.Image.Snapshot());

        SchemaWriter w2 = db.OpenSchemaWriter(out _)!;
        SchemaOutcome o2 = w2.CreateQueryDef(db.Workspace, new CreateQueryDefRequest("Q2", c2.Family, c2.Rows!), q2Created, q2LiveUpd, out int id2, initialDateUpdateBits: q2VacUpd);
        Assert.True(o2.Succeeded, $"{question} Q2 failed: {o2.Refused?.NotWritten ?? o2.Accepted.Detail}");
        Assert.Equal(int.MinValue + 1, id2);
        db.OnSchemaPublished(o2.ExtentPages);
        AssertImageEqual($"{question} (after Q2 open)", aceAfterQ2, db.Image.Snapshot());

        (MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
        Assert.Equal(MutationOpen.None, closeOpen);
        Assert.Null(closeDetail);
        AssertImageEqual($"{question} (after close)", aceClose, db.Image.Snapshot());
    }

    [Theory]
    [InlineData("draft-append-accdb")]
    [InlineData("temp-then-named-accdb")]
    [InlineData("temp-then-named-mdb")]
    public void Draft_and_temp_then_named_write_no_bytes_until_named_create_then_match_ace_byte_exact(string question)
    {
        Dictionary<string, byte[]> snaps = ReadSnapshots(question);
        byte[] before = snaps["pg0"];
        byte[] afterNoWrite = snaps["pg1"];
        byte[] aceOpen = snaps["pg2"];
        byte[] aceClose = snaps["pg3"];

        // Draft creation / temporary QueryDef changes zero bytes in ACE (r-q39).
        AssertImageEqual($"{question} (before-write)", before, afterNoWrite);

        (ulong created, ulong vacUpdated, ulong liveUpdated) = ExtractQueryDates(aceOpen, "Q1");

        QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile("SELECT * FROM T");
        Assert.True(compiled.Succeeded);

        using var db = new WritableSqlFixture(before);
        SchemaWriter writer = db.OpenSchemaWriter(out _)!;
        SchemaOutcome outcome = writer.CreateQueryDef(db.Workspace, new CreateQueryDefRequest("Q1", compiled.Family, compiled.Rows!), created, liveUpdated, out int objectId, initialDateUpdateBits: vacUpdated);
        Assert.True(outcome.Succeeded, $"{question}: CreateQueryDef failed: {outcome.Refused?.NotWritten ?? outcome.Accepted.Detail}");
        Assert.Equal(int.MinValue, objectId);
        db.OnSchemaPublished(outcome.ExtentPages);

        AssertImageEqual($"{question} (after-create-open)", aceOpen, db.Image.Snapshot());

        (MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
        Assert.Equal(MutationOpen.None, closeOpen);
        Assert.Null(closeDetail);

        AssertImageEqual($"{question} (after-close)", aceClose, db.Image.Snapshot());
    }

    /// <summary>
    /// Oracle-fixture invariant check for <c>r-q39-querydef-bytes/temp-querydef-accdb</c>: confirms ACE itself wrote
    /// zero bytes open or closed (DAO-side zero-byte verification lives in <c>DaoCreateQueryDefTests</c>).
    /// </summary>
    [Fact]
    public void Temp_querydef_oracle_record_changes_no_bytes()
    {
        Dictionary<string, byte[]> snaps = ReadSnapshots("temp-querydef-accdb");
        AssertImageEqual("temp-querydef-accdb (open)", snaps["pg0"], snaps["pg1"]);
        AssertImageEqual("temp-querydef-accdb (close)", snaps["pg0"], snaps["pg2"]);
    }

    [Theory]
    [InlineData("sql-put-accdb", "SELECT ID, V FROM T WHERE V > 5 ORDER BY ID", QueryFamily.Select)]
    [InlineData("sql-put-mdb", "SELECT ID, V FROM T WHERE V > 5 ORDER BY ID", QueryFamily.Select)]
    [InlineData("sql-put-type-change-accdb", "UPDATE T SET V = 1 WHERE ID = 1", QueryFamily.Update)]
    public void Sql_put_matches_ace_byte_exact_open_and_close(string question, string newSql, QueryFamily expectedFamily)
    {
        Dictionary<string, byte[]> snaps = ReadSnapshots(question);
        byte[] before = snaps["pg0"];
        byte[] aceAfterS1 = snaps["pg1"];
        byte[] acePutOpen = snaps["pg2"];
        byte[] aceClose = snaps["pg3"];

        // Session 1: CreateQueryDef("Q1", "SELECT * FROM T") + Close.
        (ulong s1Created, ulong s1VacUpd, ulong s1LiveUpd) = ExtractQueryDates(aceAfterS1, "Q1");
        QueryDefinitionCompilation c1 = QueryDefinitionCompiler.Compile("SELECT * FROM T");
        Assert.True(c1.Succeeded);

        byte[] afterS1;
        using (var db1 = new WritableSqlFixture(before))
        {
            SchemaWriter w1 = db1.OpenSchemaWriter(out _)!;
            SchemaOutcome o1 = w1.CreateQueryDef(db1.Workspace, new CreateQueryDefRequest("Q1", c1.Family, c1.Rows!), s1Created, s1LiveUpd, out int id1, initialDateUpdateBits: s1VacUpd);
            Assert.True(o1.Succeeded, $"{question} s1 failed: {o1.Refused?.NotWritten ?? o1.Accepted.Detail}");
            Assert.Equal(int.MinValue, id1);
            db1.OnSchemaPublished(o1.ExtentPages);
            (MutationOpen close1, string? close1Detail) = db1.Workspace.PublishCloseCommit(db1.Cache);
            Assert.Equal(MutationOpen.None, close1);
            Assert.Null(close1Detail);
            afterS1 = db1.Image.Snapshot();
            AssertImageEqual($"{question} (after-s1)", aceAfterS1, afterS1);
        }

        // Session 2: QueryDef.SQL put + Close.
        (_, _, ulong s2Updated) = ExtractQueryDates(acePutOpen, "Q1");
        QueryDefinitionCompilation c2 = QueryDefinitionCompiler.Compile(newSql);
        Assert.True(c2.Succeeded, $"{question}: compile new SQL failed: {c2.Failure}");
        Assert.Equal(expectedFamily, c2.Family);

        using var db2 = new WritableSqlFixture(afterS1);
        SchemaWriter w2 = db2.OpenSchemaWriter(out _)!;
        SchemaOutcome o2 = w2.UpdateQueryDefSql(db2.Workspace, new UpdateQueryDefSqlRequest("Q1", c2.Family, c2.Rows!), s2Updated);
        Assert.True(o2.Succeeded, $"{question} sql-put failed: {o2.Refused?.NotWritten ?? o2.Accepted.Detail}");
        db2.OnSchemaPublished(o2.ExtentPages);
        AssertImageEqual($"{question} (after-put-open)", acePutOpen, db2.Image.Snapshot());

        (MutationOpen close2, string? close2Detail) = db2.Workspace.PublishCloseCommit(db2.Cache);
        Assert.Equal(MutationOpen.None, close2);
        Assert.Null(close2Detail);
        AssertImageEqual($"{question} (after-s2-close)", aceClose, db2.Image.Snapshot());

        // Round-trip readback through QueryCatalog and QuerySql.Render.
        using var verifyFile = new MemoryDatabaseFile(db2.Image.Snapshot(), D.PageSize);
        var verifyCache = new PageCache(verifyFile, verifyFile.Incarnation, D.PageSize, 64);
        CatalogSnapshot catalog = CatalogBootstrap.Open(verifyCache, D, verifyFile.PageCount, out CatalogFailure? catFail)!;
        Assert.Null(catFail);
        QueryCatalog qcat = QueryCatalog.Read(verifyCache, D, catalog, verifyFile.PageCount, out string? qFail)!;
        Assert.Null(qFail);
        SavedQuery saved = Assert.Single(qcat.Queries);
        Assert.Equal("Q1", saved.Name);
        Assert.Equal(expectedFamily, saved.Family);
        RenderedSql rendered = QuerySql.Render(saved);
        Assert.Null(rendered.NotModelled);
        Assert.Equal(ReadRecordedSql(question), rendered.Text);
    }

    [Theory]
    [InlineData("delete-querydef-accdb")]
    [InlineData("delete-querydef-mdb")]
    public void Delete_querydef_matches_ace_byte_exact_open_and_close(string question)
    {
        Dictionary<string, byte[]> snaps = ReadSnapshots(question);
        byte[] before = snaps["pg0"];
        byte[] aceAfterS1 = snaps["pg1"];
        byte[] aceDeleteOpen = snaps["pg2"];
        byte[] aceClose = snaps["pg3"];

        // Session 1: CreateQueryDef("Q1", "SELECT * FROM T") + Close.
        (ulong s1Created, ulong s1VacUpd, ulong s1LiveUpd) = ExtractQueryDates(aceAfterS1, "Q1");
        QueryDefinitionCompilation c1 = QueryDefinitionCompiler.Compile("SELECT * FROM T");
        Assert.True(c1.Succeeded);

        byte[] afterS1;
        using (var db1 = new WritableSqlFixture(before))
        {
            SchemaWriter w1 = db1.OpenSchemaWriter(out _)!;
            SchemaOutcome o1 = w1.CreateQueryDef(db1.Workspace, new CreateQueryDefRequest("Q1", c1.Family, c1.Rows!), s1Created, s1LiveUpd, out int id1, initialDateUpdateBits: s1VacUpd);
            Assert.True(o1.Succeeded, $"{question} s1 failed: {o1.Refused?.NotWritten ?? o1.Accepted.Detail}");
            Assert.Equal(int.MinValue, id1);
            db1.OnSchemaPublished(o1.ExtentPages);
            (MutationOpen close1, string? close1Detail) = db1.Workspace.PublishCloseCommit(db1.Cache);
            Assert.Equal(MutationOpen.None, close1);
            Assert.Null(close1Detail);
            afterS1 = db1.Image.Snapshot();
            AssertImageEqual($"{question} (after-s1)", aceAfterS1, afterS1);
        }

        // Session 2: QueryDefs.Delete("Q1") + Close.
        using var db2 = new WritableSqlFixture(afterS1);
        SchemaWriter w2 = db2.OpenSchemaWriter(out _)!;
        SchemaOutcome o2 = w2.DeleteQueryDef(db2.Workspace, "Q1", out int deletedId);
        Assert.True(o2.Succeeded, $"{question} delete failed: {o2.Refused?.NotWritten ?? o2.Accepted.Detail}");
        Assert.Equal(int.MinValue, deletedId);
        db2.OnSchemaPublished(o2.ExtentPages);
        AssertImageEqual($"{question} (after-delete-open)", aceDeleteOpen, db2.Image.Snapshot());

        (MutationOpen close2, string? close2Detail) = db2.Workspace.PublishCloseCommit(db2.Cache);
        Assert.Equal(MutationOpen.None, close2);
        Assert.Null(close2Detail);
        AssertImageEqual($"{question} (after-s2-close)", aceClose, db2.Image.Snapshot());

        // Verify zero queries remain on reopen.
        using var verifyFile = new MemoryDatabaseFile(db2.Image.Snapshot(), D.PageSize);
        var verifyCache = new PageCache(verifyFile, verifyFile.Incarnation, D.PageSize, 64);
        CatalogSnapshot catalog = CatalogBootstrap.Open(verifyCache, D, verifyFile.PageCount, out CatalogFailure? catFail)!;
        Assert.Null(catFail);
        QueryCatalog qcat = QueryCatalog.Read(verifyCache, D, catalog, verifyFile.PageCount, out string? qFail)!;
        Assert.Null(qFail);
        Assert.Empty(qcat.Queries);
    }

    [Fact]
    public void Delete_then_create_matches_ace_byte_exact_at_every_step()
    {
        const string question = "delete-then-create-accdb";
        Dictionary<string, byte[]> snaps = ReadSnapshots(question);
        byte[] before = snaps["pg0"];
        byte[] aceAfterS1 = snaps["pg1"];
        byte[] aceAfterDelete = snaps["pg2"];
        byte[] aceAfterQ2 = snaps["pg3"];
        byte[] aceClose = snaps["pg4"];

        // Session 1: CreateQueryDef("Q1", "SELECT * FROM T") + Close.
        (ulong s1Created, ulong s1VacUpd, ulong s1LiveUpd) = ExtractQueryDates(aceAfterS1, "Q1");
        QueryDefinitionCompilation c1 = QueryDefinitionCompiler.Compile("SELECT * FROM T");
        Assert.True(c1.Succeeded);

        byte[] afterS1;
        using (var db1 = new WritableSqlFixture(before))
        {
            SchemaWriter w1 = db1.OpenSchemaWriter(out _)!;
            SchemaOutcome o1 = w1.CreateQueryDef(db1.Workspace, new CreateQueryDefRequest("Q1", c1.Family, c1.Rows!), s1Created, s1LiveUpd, out int id1, initialDateUpdateBits: s1VacUpd);
            Assert.True(o1.Succeeded);
            Assert.Equal(int.MinValue, id1);
            db1.OnSchemaPublished(o1.ExtentPages);
            (MutationOpen close1, _) = db1.Workspace.PublishCloseCommit(db1.Cache);
            Assert.Equal(MutationOpen.None, close1);
            afterS1 = db1.Image.Snapshot();
            AssertImageEqual($"{question} (after-s1)", aceAfterS1, afterS1);
        }

        // Session 2: Delete("Q1"), CreateQueryDef("Q2", "SELECT ID FROM T"), Close.
        (ulong q2Created, ulong q2VacUpd, ulong q2LiveUpd) = ExtractQueryDates(aceAfterQ2, "Q2");
        QueryDefinitionCompilation c2 = QueryDefinitionCompiler.Compile("SELECT ID FROM T");
        Assert.True(c2.Succeeded);

        using var db2 = new WritableSqlFixture(afterS1);
        SchemaWriter wDel = db2.OpenSchemaWriter(out _)!;
        SchemaOutcome oDel = wDel.DeleteQueryDef(db2.Workspace, "Q1", out int deletedId);
        Assert.True(oDel.Succeeded, $"{question} delete failed: {oDel.Refused?.NotWritten ?? oDel.Accepted.Detail}");
        Assert.Equal(int.MinValue, deletedId);
        db2.OnSchemaPublished(oDel.ExtentPages);
        AssertImageEqual($"{question} (after-delete-open)", aceAfterDelete, db2.Image.Snapshot());

        SchemaWriter wQ2 = db2.OpenSchemaWriter(out _)!;
        SchemaOutcome oQ2 = wQ2.CreateQueryDef(db2.Workspace, new CreateQueryDefRequest("Q2", c2.Family, c2.Rows!), q2Created, q2LiveUpd, out int id2, initialDateUpdateBits: q2VacUpd);
        Assert.True(oQ2.Succeeded, $"{question} create Q2 failed: {oQ2.Refused?.NotWritten ?? oQ2.Accepted.Detail}");
        Assert.Equal(int.MinValue, id2);
        db2.OnSchemaPublished(oQ2.ExtentPages);
        AssertImageEqual($"{question} (after-q2-open)", aceAfterQ2, db2.Image.Snapshot());

        (MutationOpen close2, string? close2Detail) = db2.Workspace.PublishCloseCommit(db2.Cache);
        Assert.Equal(MutationOpen.None, close2);
        Assert.Null(close2Detail);
        AssertImageEqual($"{question} (after-s2-close)", aceClose, db2.Image.Snapshot());
    }

    [Fact]
    public void Stretch2_refusals_fail_by_name_without_writing()
    {
        byte[] afterQ1 = ReadSnapshots("sql-put-accdb")["pg1"];
        // 1b. SQL put to UNION succeeds (r-q62-ready-gate/querydef-union-sql-rewrite-and-orderby-accdb 083e1da065.a1).
        using (var udb = new WritableSqlFixture(afterQ1))
        {
            QueryDefinitionCompilation unionSql = QueryDefinitionCompiler.Compile("SELECT ID FROM T UNION SELECT V FROM T");
            Assert.True(unionSql.Succeeded);
            SchemaOutcome unionRes = udb.OpenSchemaWriter(out _)!.UpdateQueryDefSql(udb.Workspace, new UpdateQueryDefSqlRequest("Q1", unionSql.Family, unionSql.Rows!), 0);
            Assert.True(unionRes.Succeeded, unionRes.Refused?.NotWritten ?? unionRes.Accepted.Detail);
            udb.OnSchemaPublished(unionRes.ExtentPages);
            CatalogSnapshot catAfterUnion = CatalogBootstrap.Open(udb.Cache, D, udb.PageCount, out _)!;
            SavedQuery qAfterUnion = QueryCatalog.Read(udb.Cache, D, catAfterUnion, udb.PageCount, out _)!.Queries.Single(q => q.Name == "Q1");
            Assert.Equal("SELECT ID FROM T UNION SELECT V FROM T;\r\n", QuerySql.Render(qAfterUnion).Text);
        }

        // 1. SQL put introducing a single SingleRow external LVAL Expression (> 32 UTF-16 units) now succeeds
        //    (evidence/r-q45-querydef-stream-rollback/qd-sql-inline-to-lval-accdb); chained (> 3816 bytes) still refuses without writing.
        using (var db = new WritableSqlFixture(afterQ1))
        {
            string chainedLiteral = new('a', 2000);
            QueryDefinitionCompilation chainedExpr = QueryDefinitionCompiler.Compile($"SELECT ID FROM T WHERE W = '{chainedLiteral}'");
            Assert.True(chainedExpr.Succeeded);
            SchemaOutcome res = db.OpenSchemaWriter(out _)!.UpdateQueryDefSql(db.Workspace, new UpdateQueryDefSqlRequest("Q1", chainedExpr.Family, chainedExpr.Rows!), 0);
            Assert.NotNull(res.Refused);
            Assert.Contains("chained", res.Refused.Value.NotWritten, StringComparison.Ordinal);
            AssertImageEqual("sql-put-chained-expr-refused", afterQ1, db.Image.Snapshot());

            // SQL put inside BeginTrans refuses without writing.
            Assert.Null(db.Workspace.BeginTrans());
            QueryDefinitionCompilation plain = QueryDefinitionCompiler.Compile("SELECT ID FROM T");
            SchemaOutcome txnPut = db.OpenSchemaWriter(out _)!.UpdateQueryDefSql(db.Workspace, new UpdateQueryDefSqlRequest("Q1", plain.Family, plain.Rows!), 0);
            Assert.NotNull(txnPut.Refused);
            Assert.Contains("BeginTrans", txnPut.Refused.Value.NotWritten, StringComparison.Ordinal);

            // Delete inside nested BeginTrans (Depth > 1) refuses without writing; depth-1 Rollback reverts 0 disk bytes.
            Assert.Null(db.Workspace.BeginTrans());
            SchemaOutcome nestedDel = db.OpenSchemaWriter(out _)!.DeleteQueryDef(db.Workspace, "Q1", out _);
            Assert.NotNull(nestedDel.Refused);
            Assert.Contains("Depth > 1", nestedDel.Refused.Value.NotWritten, StringComparison.Ordinal);
            db.Workspace.Rollback();
            SchemaOutcome txnDel = db.OpenSchemaWriter(out _)!.DeleteQueryDef(db.Workspace, "Q1", out _);
            Assert.True(txnDel.Succeeded, txnDel.Refused?.NotWritten ?? txnDel.Accepted.Detail);
            db.Workspace.Rollback();
            AssertImageEqual("txn-refusals-no-bytes", afterQ1, db.Image.Snapshot());
        }

        // BUG-CRB-062: DeleteQueryDef inside BeginTrans (Depth == 1) must not clear an outer depth-0 QueryDef deferred commit.
        byte[] twoQueriesOpenSource = ReadSnapshots("two-queries-accdb")["pg0"];
        using (var dbQd = new WritableSqlFixture(twoQueriesOpenSource))
        {
            QueryDefinitionCompilation q1 = QueryDefinitionCompiler.Compile("SELECT * FROM T");
            Assert.True(q1.Succeeded);
            SchemaOutcome createQ1 = dbQd.OpenSchemaWriter(out _)!.CreateQueryDef(dbQd.Workspace, new CreateQueryDefRequest("Q1", q1.Family, q1.Rows!), 0x40E6A2B93C4A6224UL, 0x40E6A2B93C4A6224UL, out _);
            Assert.True(createQ1.Succeeded);
            dbQd.OnSchemaPublished(createQ1.ExtentPages);
            Assert.True(dbQd.Workspace.TryPeekDeferredCatalogCommit(dbQd.Cache, out _));

            Assert.Null(dbQd.Workspace.BeginTrans());
            SchemaOutcome innerDel = dbQd.OpenSchemaWriter(out _)!.DeleteQueryDef(dbQd.Workspace, "Q1", out _);
            Assert.False(innerDel.Succeeded);
            Assert.True(dbQd.Workspace.TryPeekDeferredCatalogCommit(dbQd.Cache, out _));
            Assert.Equal(MutationOpen.None, dbQd.Workspace.Rollback().Open);
            Assert.True(dbQd.Workspace.TryPeekDeferredCatalogCommit(dbQd.Cache, out _));
        }

        // 2. Delete of a query sharing its LvProp LVAL page succeeds (r-q60-ready-gate/querydef-delete-shared-lvprop-accdb).
        byte[] twoQueriesClosed = ReadSnapshots("two-queries-accdb")["pg3"];
        using (var db = new WritableSqlFixture(twoQueriesClosed))
        {
            SchemaOutcome sharedDel = db.OpenSchemaWriter(out _)!.DeleteQueryDef(db.Workspace, "Q1", out _);
            Assert.True(sharedDel.Succeeded, sharedDel.Refused?.NotWritten ?? sharedDel.Accepted.Detail);
            CatalogSnapshot cat = CatalogBootstrap.Open(db.Cache, D, sharedDel.ExtentPages, out _)!;
            Assert.DoesNotContain(cat.Entries, e => e.Name == "Q1");
            Assert.Contains(cat.Entries, e => e.Name == "Q2");
        }

        // 3. Delete on a query owning an external Expression LVAL page succeeds (r-q60); SQL put replacing
        //    SingleRow external Expression LVAL with inline also succeeds on SELECT -> SELECT (r-q45), while
        //    replacing it on a family change (SELECT -> UPDATE) still refuses without writing.
        byte[] longExprClosed = ReadSnapshots("expr-len-33-accdb")["pg2"];
        using (var db = new WritableSqlFixture(longExprClosed))
        {
            QueryDefinitionCompilation updSql = QueryDefinitionCompiler.Compile("UPDATE T SET V = 1 WHERE ID = 1");
            SchemaOutcome exprPut = db.OpenSchemaWriter(out _)!.UpdateQueryDefSql(db.Workspace, new UpdateQueryDefSqlRequest("Q1", updSql.Family, updSql.Rows!), 0);
            Assert.False(exprPut.Succeeded);
            Assert.Contains("non-SELECT transition", exprPut.Accepted.Detail ?? exprPut.Refused?.NotWritten, StringComparison.Ordinal);
            AssertImageEqual("sql-put-replace-expr-lval-nonselect-refused", longExprClosed, db.Image.Snapshot());

            SchemaOutcome exprDel = db.OpenSchemaWriter(out _)!.DeleteQueryDef(db.Workspace, "Q1", out _);
            Assert.True(exprDel.Succeeded, exprDel.Refused?.NotWritten ?? exprDel.Accepted.Detail);
            CatalogSnapshot cat = CatalogBootstrap.Open(db.Cache, D, exprDel.ExtentPages, out _)!;
            Assert.DoesNotContain(cat.Entries, e => e.Name == "Q1");
        }

        // 4. SQL put from a UNION query to SELECT and back to UNION ... ORDER BY succeeds (083e1da065.a1).
        byte[] unionClosed = ReadSnapshots("union-accdb")["pg2"];
        using (var db = new WritableSqlFixture(unionClosed))
        {
            QueryDefinitionCompilation shortSql = QueryDefinitionCompiler.Compile("SELECT ID FROM T");
            SchemaOutcome fromUnion = db.OpenSchemaWriter(out _)!.UpdateQueryDefSql(db.Workspace, new UpdateQueryDefSqlRequest("QUnion", shortSql.Family, shortSql.Rows!), 0);
            Assert.True(fromUnion.Succeeded, fromUnion.Refused?.NotWritten ?? fromUnion.Accepted.Detail);
            db.OnSchemaPublished(fromUnion.ExtentPages);

            QueryDefinitionCompilation backUnionOrd = QueryDefinitionCompiler.Compile("SELECT ID, A FROM T UNION ALL SELECT ID, A FROM W ORDER BY A DESC, ID ASC;");
            Assert.True(backUnionOrd.Succeeded, backUnionOrd.Failure?.ToString());
            SchemaOutcome toUnion = db.OpenSchemaWriter(out _)!.UpdateQueryDefSql(db.Workspace, new UpdateQueryDefSqlRequest("QUnion", backUnionOrd.Family, backUnionOrd.Rows!), 0);
            Assert.True(toUnion.Succeeded, toUnion.Refused?.NotWritten ?? toUnion.Accepted.Detail);
            db.OnSchemaPublished(toUnion.ExtentPages);
            CatalogSnapshot cat = CatalogBootstrap.Open(db.Cache, D, db.PageCount, out _)!;
            SavedQuery q = QueryCatalog.Read(db.Cache, D, cat, db.PageCount, out _)!.Queries.Single(x => x.Name == "QUnion");
            Assert.Equal("SELECT ID, A FROM T UNION ALL SELECT ID, A FROM W\r\nORDER BY A DESC , ID;\r\n", QuerySql.Render(q).Text);
        }
    }

    // Multi-col GROUP BY, RIGHT JOIN, Currency/Double/Bit/DateTime/Value PARAMETERS, and unaliased TRANSFORM
    // are now admitted per evidence/r-q75-lab-ready-gate/createquerydef-params-joins-groupby-accdb (0d71580177.a1);
    // DAO ACCDB SELECT ... HAVING without GROUP BY is now admitted per evidence/r-q114-engine-edges/querydef-complex-shapes-accdb (e2b8846bfb.a1 QHavingNoGroup).
    [Theory]
    // Comma-joined multi-table FROM and aliased parenthesized derived-table FROM are now admitted per
    // evidence/r-q81-ready-gate/createquerydef-aliased-join-and-derived-from-accdb (f35ce21199.a1);
    // mixed comma+JOIN and unaliased derived-table FROM remain refused by name.
    [InlineData("SELECT ID FROM (T INNER JOIN U ON T.ID = U.ID), V", "NotModelled.QueryDefMultipleSources")]
    [InlineData("SELECT ID FROM (SELECT ID FROM T)", "NotModelled.QueryDefSubquery")]
    // Plain SELECT ... WITH OWNERACCESS OPTION is admitted per r-q-expr-sql/act-owneraccess-routes (#41 ACCDB, #181 MDB);
    // combining WITH OWNERACCESS OPTION with WHERE/clauses stays refused as NotModelled.QueryDefOwnerAccess.
    [InlineData("SELECT ID FROM T WHERE ID = 1 WITH OWNERACCESS OPTION", "NotModelled.QueryDefOwnerAccess")]
    // Uniformly single- or double-quoted text PIVOT IN (...) is admitted per evidence/r-q82-ready-gate/querydef-bracketed-params-form-path-and-pivot-in-accdb
    // and evidence/r-sql-2-3/create-sel-accdb (QXFixed); non-text PIVOT IN remains refused as NotModelled.QueryDefPivotIn.
    [InlineData("TRANSFORM Count(ID) SELECT V FROM T GROUP BY V PIVOT W IN (1, 2)", "NotModelled.QueryDefPivotIn")]
    [InlineData("SELECT ID FROM T UNION SELECT ID FROM T UNION SELECT ID FROM T UNION SELECT ID FROM T", "NotModelled.QueryDefMultiUnion")]
    // DROP TABLE and ALTER TABLE QueryDefs are now admitted per evidence/r-def-expr-sql/sql-querydef-create-texts
    // (de3cc11c88.a1 Q29, Q30); DROP INDEX / GRANT / REVOKE remain refused as NotModelled.QueryDefDdlStatement.
    [InlineData("DROP INDEX IX ON T", "NotModelled.QueryDefDdlStatement")]
    [InlineData("GRANT SELECT ON T TO Admin", "NotModelled.QueryDefDdlStatement")]
    // Single-table FROM [My Table] is now admitted per evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb (3ecc609562.a1 calls 132-133);
    // delimited aliases and unrecorded punctuation ('!') stay refused as NotModelled.QueryDefDelimitedIdentifier.
    [InlineData("SELECT [A] AS [My Col] FROM T", "NotModelled.QueryDefDelimitedIdentifier")]
    [InlineData("SELECT ID FROM [My!Table]", "NotModelled.QueryDefDelimitedIdentifier")]
    [InlineData("SELECT * FROM T WHERE ID > 1 ORDER BY ID", "NotModelled.QueryDefStarWithClauses")]
    [InlineData("TRANSFORM Count(ID) AS C SELECT V FROM T GROUP BY V, W PIVOT W", "NotModelled.QueryDefCrosstabClause")]
    // PARAMETERS ... Value is now admitted for DAO SELECT per evidence/r-q82-ready-gate/querydef-bracketed-params-form-path-and-pivot-in-accdb (8117ccb851.a1);
    // GUID remains an unrecorded parameter type.
    [InlineData("PARAMETERS pGuid Guid; SELECT ID FROM T", "NotModelled.QueryDefParameterType")]
    [InlineData("PARAMETERS [   ] Long; SELECT ID FROM T", "NotModelled.QueryDefDelimitedIdentifier")]
    public void Undecided_shapes_refuse_by_name(string sql, string expectedNotModelled)
    {
        QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile(sql);
        Assert.False(compiled.Succeeded);
        Assert.NotNull(compiled.Failure);
        Assert.True(compiled.Failure!.IsNotModelled);
        Assert.Equal(expectedNotModelled, compiled.Failure.NotModelled);
    }

    [Fact]
    public void Recorded_star_where_join_distinct_groupby_and_top_shapes_match_saved_query_rows()
    {
        byte[] emptyAccdb = ReadSnapshots("select-star-accdb")["pg0"];

        // r-fix-wire-ado/create-ado5 QEmpty (`SELECT * FROM K WHERE 1=0;`)
        QueryDefinitionCompilation starWhere = QueryDefinitionCompiler.Compile("SELECT * FROM K WHERE 1=0;");
        Assert.True(starWhere.Succeeded, starWhere.Failure?.ToString());
        Assert.Equal(QueryFamily.Select, starWhere.Family);
        Assert.Collection(starWhere.Rows!,
            r => Assert.Equal((QueryAttributes.Start, (short?)0), (r.Attribute, r.Flag)),
            r => Assert.Equal(QueryAttributes.End, r.Attribute),
            r => Assert.Equal((QueryAttributes.Source, "K"), (r.Attribute, r.Name1)),
            r => Assert.Equal((QueryAttributes.Where, "1=0"), (r.Attribute, r.Expression)),
            r => Assert.Equal((QueryAttributes.Options, (short?)1), (r.Attribute, r.Flag)));
        AssertSavedQueryRoundTrip(emptyAccdb, "QEmpty", starWhere, "SELECT *\r\nFROM K\r\nWHERE 1=0;\r\n");

        // r-cat-1b/qd-updatable-by-shape QU2 + r-cat-1/querydefs QOuter/QDistinct/QDistinctRow/QGroup/QTop/QTopPercent:
        (string Name, string Sql, string ExpectedRendered)[] cases =
        [
            ("QU2", "SELECT T.ID, T.A, U.V FROM T INNER JOIN U ON T.ID = U.TID;", "SELECT T.ID, T.A, U.V\r\nFROM T INNER JOIN U ON T.ID = U.TID;\r\n"),
            ("QOuter", "SELECT T.ID, U.V FROM T LEFT JOIN U ON T.ID = U.TID;", "SELECT T.ID, U.V\r\nFROM T LEFT JOIN U ON T.ID = U.TID;\r\n"),
            ("QDistinct", "SELECT DISTINCT A FROM T;", "SELECT DISTINCT A\r\nFROM T;\r\n"),
            ("QDistinctRow", "SELECT DISTINCTROW T.A FROM T INNER JOIN U ON T.ID = U.TID;", "SELECT DISTINCTROW T.A\r\nFROM T INNER JOIN U ON T.ID = U.TID;\r\n"),
            ("QGroup", "SELECT A, Count(*) AS N, Sum(B) AS SB FROM T GROUP BY A HAVING Count(*) > 0;", "SELECT A, Count(*) AS N, Sum(B) AS SB\r\nFROM T\r\nGROUP BY A\r\nHAVING Count(*) > 0;\r\n"),
            ("QTop", "SELECT TOP 2 ID FROM T ORDER BY ID;", "SELECT TOP 2 ID\r\nFROM T\r\nORDER BY ID;\r\n"),
            ("QTopPct", "SELECT TOP 50 PERCENT ID FROM T ORDER BY ID;", "SELECT TOP 50 PERCENT ID\r\nFROM T\r\nORDER BY ID;\r\n"),
            ("QUnicode", "SELECT ID AS [Bä€] FROM T WHERE A <> 'Bä€ \U0001D11E';", "SELECT ID AS Bä€\r\nFROM T\r\nWHERE A <> 'Bä€ \U0001D11E';\r\n"),
            ("QParamTypes", "PARAMETERS pId Short, pName Text ( 10 ); SELECT ID, A FROM T WHERE ID = pId OR A = pName;", "PARAMETERS pId Short, pName Text ( 10 );\r\nSELECT ID, A\r\nFROM T\r\nWHERE ID = pId OR A = pName;\r\n"),
            // r-q62-ready-gate/querydef-union-sql-rewrite-and-orderby-accdb (083e1da065.a1): single DESC, ASC+ASC, ASC+DESC, DESC+DESC, 3-term ORDER BY.
            ("QOrd1D", "SELECT ID, A FROM T ORDER BY A DESC;", "SELECT ID, A\r\nFROM T\r\nORDER BY A DESC;\r\n"),
            ("QOrdA", "SELECT A, B FROM T ORDER BY A, B;", "SELECT A, B\r\nFROM T\r\nORDER BY A, B;\r\n"),
            ("QOrdAD", "SELECT A, B FROM T ORDER BY A ASC, B DESC;", "SELECT A, B\r\nFROM T\r\nORDER BY A, B DESC;\r\n"),
            ("QOrdDD", "SELECT A, B FROM T ORDER BY A DESC, B DESC;", "SELECT A, B\r\nFROM T\r\nORDER BY A DESC , B DESC;\r\n"),
            ("QOrd3", "SELECT ID, A, B FROM T ORDER BY A ASC, B DESC, ID ASC;", "SELECT ID, A, B\r\nFROM T\r\nORDER BY A, B DESC , ID;\r\n"),
        ];
        foreach ((string name, string sql, string expected) in cases)
        {
            QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile(sql);
            Assert.True(compiled.Succeeded, $"{sql}: {compiled.Failure}");
            Assert.Equal(QueryFamily.Select, compiled.Family);
            AssertSavedQueryRoundTrip(emptyAccdb, name, compiled, expected);
        }

        // r-cat-1/create-accdb-queries #52 (QUnion3): multi-arm UNION places arms 0..N-2 in X7YZ_____1 (trailing space) and last arm in X7YZ_____2.
        QueryDefinitionCompilation union3 = QueryDefinitionCompiler.Compile("SELECT ID, A FROM T UNION SELECT ID, A FROM W UNION ALL SELECT ID, V FROM U;");
        Assert.True(union3.Succeeded, union3.Failure?.ToString());
        Assert.Equal(QueryFamily.Union, union3.Family);
        Assert.Collection(union3.Rows!,
            r => Assert.Equal((QueryAttributes.Start, (short?)0), (r.Attribute, r.Flag)),
            r => Assert.Equal(QueryAttributes.End, r.Attribute),
            r => Assert.Equal((QueryAttributes.Source, "X7YZ_____1", "SELECT ID, A FROM T UNION SELECT ID, A FROM W "), (r.Attribute, r.Name2, r.Expression)),
            r => Assert.Equal((QueryAttributes.Type, (short?)9), (r.Attribute, r.Flag)),
            r => Assert.Equal((QueryAttributes.Source, "X7YZ_____2", "SELECT ID, V FROM U"), (r.Attribute, r.Name2, r.Expression)),
            r => Assert.Equal((QueryAttributes.Options, (short?)1), (r.Attribute, r.Flag)));
        AssertSavedQueryRoundTrip(emptyAccdb, "QUnion3", union3, "SELECT ID, A FROM T UNION SELECT ID, A FROM W UNION ALL SELECT ID, V FROM U;\r\n");

        // r-q62-ready-gate/querydef-union-sql-rewrite-and-orderby-accdb (083e1da065.a1): UNION with ORDER BY compiles & round-trips cleanly.
        QueryDefinitionCompilation unionOrd = QueryDefinitionCompiler.Compile("SELECT ID, A FROM T UNION SELECT ID, A FROM W ORDER BY A DESC, ID ASC;");
        Assert.True(unionOrd.Succeeded, unionOrd.Failure?.ToString());
        Assert.Equal(QueryFamily.Union, unionOrd.Family);
        AssertSavedQueryRoundTrip(emptyAccdb, "QUnionOrd", unionOrd, "SELECT ID, A FROM T UNION SELECT ID, A FROM W\r\nORDER BY A DESC , ID;\r\n");

        // r-cat-1b/create-qd (QParamUpd): DAO CreateQueryDef of parameterized UPDATE.
        QueryDefinitionCompilation paramUpd = QueryDefinitionCompiler.Compile("PARAMETERS pId Long, pV Long; UPDATE T SET V = pV WHERE ID = pId;");
        Assert.True(paramUpd.Succeeded, paramUpd.Failure?.ToString());
        Assert.Equal(QueryFamily.Update, paramUpd.Family);
        AssertSavedQueryRoundTrip(emptyAccdb, "QParamUpd", paramUpd, "PARAMETERS pId Long, pV Long;\r\nUPDATE T SET V = pV\r\nWHERE ID = pId;\r\n");

        // r-ado-1b/create-main & create-mdb (QSet): UPDATE with Text(50) followed by Long parameter sets LvExtra=50 on pS and sticky 0 on pI and subsequent rows.
        QueryDefinitionCompilation qSet = QueryDefinitionCompiler.Compile("PARAMETERS pS Text(50), pI Long; UPDATE T SET S = pS WHERE ID = pI;");
        Assert.True(qSet.Succeeded, qSet.Failure?.ToString());
        Assert.Equal(QueryFamily.Update, qSet.Family);
        Assert.Collection(qSet.Rows!,
            r => Assert.Equal((QueryAttributes.Start, (short?)0, (int?)null), (r.Attribute, r.Flag, r.LvExtra)),
            r => Assert.Equal((QueryAttributes.End, (int?)null), (r.Attribute, r.LvExtra)),
            r => Assert.Equal((QueryAttributes.Parameter, "pS", (short?)10, (int?)50), (r.Attribute, r.Name1, r.Flag, r.LvExtra)),
            r => Assert.Equal((QueryAttributes.Parameter, "pI", (short?)4, (int?)0), (r.Attribute, r.Name1, r.Flag, r.LvExtra)),
            r => Assert.Equal((QueryAttributes.Type, (short?)4, (int?)0), (r.Attribute, r.Flag, r.LvExtra)),
            r => Assert.Equal((QueryAttributes.Source, "T", (int?)0), (r.Attribute, r.Name1, r.LvExtra)),
            r => Assert.Equal((QueryAttributes.Output, "S", "pS", (int?)0), (r.Attribute, r.Name2, r.Expression, r.LvExtra)),
            r => Assert.Equal((QueryAttributes.Where, "ID = pI", (int?)0), (r.Attribute, r.Expression, r.LvExtra)));
        AssertSavedQueryRoundTrip(emptyAccdb, "QSet", qSet, "PARAMETERS pS Text ( 50 ), pI Long;\r\nUPDATE T SET S = pS\r\nWHERE ID = pI;\r\n");

        // r-dao-1-err-1/query-sql-rewrite call 30: Text(10) followed by Long on SELECT.
        QueryDefinitionCompilation qOrd = QueryDefinitionCompiler.Compile("PARAMETERS pT Text(10), pL Long; SELECT ID FROM T");
        Assert.True(qOrd.Succeeded, qOrd.Failure?.ToString());
        Assert.Equal(QueryFamily.Select, qOrd.Family);
        AssertSavedQueryRoundTrip(emptyAccdb, "QOrd", qOrd, "PARAMETERS pT Text ( 10 ), pL Long;\r\nSELECT ID\r\nFROM T;\r\n");
    }

    private static void AssertSavedQueryRoundTrip(byte[] emptyImage, string name, QueryDefinitionCompilation compiled, string expectedRendered)
    {
        using var db = new WritableSqlFixture(emptyImage);
        SchemaWriter? writer = db.OpenSchemaWriter(out _);
        Assert.NotNull(writer);
        SchemaOutcome outcome = writer!.CreateQueryDef(db.Workspace, new CreateQueryDefRequest(name, compiled.Family, compiled.Rows!), 0, 0, out _);
        Assert.True(outcome.Succeeded, $"{name}: {outcome.Refused?.NotWritten ?? outcome.Accepted.Detail}");
        db.OnSchemaPublished(outcome.ExtentPages);
        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        }
        CatalogSnapshot cat = CatalogBootstrap.Open(db.Cache, D, db.PageCount, out _)!;
        QueryCatalog qcat = QueryCatalog.Read(db.Cache, D, cat, db.PageCount, out _)!;
        SavedQuery q = qcat.Queries.Single(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
        RenderedSql rendered = QuerySql.Render(q);
        Assert.True(rendered.Text is not null, $"{name} (family={q.Family}, flagClass=0x{q.FlagClass:X2}): {rendered.NotModelled}");
        Assert.Equal(expectedRendered, rendered.Text);
    }

    private static string? ReadRecordedSql(string question)
    {
        string folder = Path.Combine(SqlFixture.Root(), "evidence", "r-q39-querydef-bytes", question);
        string record = Directory.GetFiles(folder, "*.a1.json").Single();
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(record));
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            if (ev.TryGetProperty("event", out JsonElement kind) && kind.ValueKind == JsonValueKind.String && kind.GetString() == "invoke"
                && ev.TryGetProperty("target", out JsonElement target) && target.ValueKind == JsonValueKind.String && target.GetString() == "qdr"
                && ev.TryGetProperty("member", out JsonElement member) && member.ValueKind == JsonValueKind.String && member.GetString() == "SQL"
                && ev.TryGetProperty("result", out JsonElement result)
                && result.TryGetProperty("text", out JsonElement text) && text.ValueKind == JsonValueKind.String)
            {
                return text.GetString();
            }
        }
        return null;
    }

    private static Dictionary<string, byte[]> ReadSnapshots(string question, string card = "r-q39-querydef-bytes")
    {
        string folder = Path.Combine(SqlFixture.Root(), "evidence", card, question);
        string record = Directory.GetFiles(folder, "*.a1.json").Single();
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(record));
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            if (ev.TryGetProperty("op", out JsonElement op) && op.ValueKind == JsonValueKind.String && op.GetString() == "read"
                && ev.TryGetProperty("handle", out JsonElement handle) && handle.ValueKind == JsonValueKind.String
                && ev.TryGetProperty("bytes", out JsonElement bytes) && bytes.ValueKind == JsonValueKind.String)
            {
                result[handle.GetString()!] = Convert.FromHexString(bytes.GetString()!);
            }
        }
        return result;
    }

    private static (ulong Created, ulong VacatedUpdated, ulong LiveUpdated) ExtractQueryDates(byte[] aceImage, string name)
    {
        using var file = new MemoryDatabaseFile(aceImage, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 64);
        CatalogSnapshot catalog = CatalogBootstrap.Open(cache, D, file.PageCount, out _)!;
        CatalogEntry entry = catalog.Entries.Single(e => e.Name == name && e.ParentId == catalog.TablesContainer);
        ulong created = entry.DateCreateBits!.Value;
        ulong liveUpdated = entry.DateUpdateBits!.Value;

        // Read the vacated copy's DateUpdate 56 bytes before the shrunk live row on the same page.
        using PagePin pin = cache.Pin(entry.Root.Page).Pin!;
        SlotView slot = DataPages.CheckedSlot(pin.Bytes, entry.Root.Row, D, out _)!.Value;
        int dateUpdateOffset = D.Row.FixedBase + catalog.ObjectTable.Columns.Single(c => c.Name == "DateUpdate").FixedOffset;
        int vacStart = slot.Start - 56;
        ulong vacUpdated = vacStart >= 0 && vacStart + dateUpdateOffset + 8 <= pin.Bytes.Length
            ? BitConverter.ToUInt64(pin.Bytes.Slice(vacStart + dateUpdateOffset, 8))
            : liveUpdated;
        return (created, vacUpdated, liveUpdated);
    }

    private static void AssertImageEqual(string label, byte[] ace, byte[] ours)
    {
        Assert.True(ace.Length == ours.Length, $"{label}: file length ours {ours.Length} ({ours.Length / D.PageSize} pages), ACE {ace.Length} ({ace.Length / D.PageSize} pages)");
        List<string> diffs = [];
        int pages = ace.Length / D.PageSize;
        for (int p = 0; p < pages; p++)
        {
            ReadOnlySpan<byte> a = ace.AsSpan(p * D.PageSize, D.PageSize);
            ReadOnlySpan<byte> o = ours.AsSpan(p * D.PageSize, D.PageSize);
            if (a.SequenceEqual(o))
            {
                continue;
            }
            int pageDiffs = 0;
            for (int i = 0; i < D.PageSize; i++)
            {
                if (o[i] != a[i])
                {
                    if (pageDiffs < 12)
                    {
                        diffs.Add($"page {p} +0x{i:X3} ({i}): ours {o[i]:X2}, ACE {a[i]:X2}");
                    }
                    pageDiffs++;
                }
            }
            if (pageDiffs > 12)
            {
                diffs.Add($"page {p}: ... ({pageDiffs} total byte diffs on page)");
            }
        }
        Assert.True(diffs.Count == 0, $"{label}: {diffs.Count} diff line(s):\n" + string.Join("\n", diffs.Take(60)));
    }

    [Theory]
    [InlineData("qd-sql-inline-to-lval-accdb", "SELECT ID FROM T WHERE W = 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa'")]
    [InlineData("qd-sql-lval-to-inline-accdb", "SELECT ID FROM T WHERE W = 'short'")]
    [InlineData("qd-sql-lval-to-lval-accdb", "SELECT ID FROM T WHERE W = 'bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb'")]
    public void R_q45_sql_put_lval_accdb_matches_ace_byte_exact_and_native_image(string question, string newSql)
    {
        Dictionary<string, byte[]> snaps = ReadSnapshots(question, "r-q45-querydef-stream-rollback");
        byte[] pg1 = snaps["pg1"];
        byte[] pg2o = snaps["pg2o"];
        byte[] pg2c = snaps["pg2c"];

        (_, _, ulong upd) = ExtractQueryDates(pg2o, "Q1");
        QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile(newSql, connect: null);
        Assert.True(compiled.Succeeded, compiled.Failure?.ToString());

        using var db = new WritableSqlFixture(pg1);
        SchemaOutcome outcome = db.OpenSchemaWriter(out _)!.UpdateQueryDefSql(
            db.Workspace,
            new UpdateQueryDefSqlRequest("Q1", compiled.Family, compiled.Rows!),
            upd);
        Assert.True(outcome.Succeeded, outcome.Refused?.NotWritten ?? outcome.Accepted.Detail);
        db.OnSchemaPublished(outcome.ExtentPages);

        AssertImageEqual($"{question} (pg2o)", pg2o, db.Image.Snapshot());
        NativeImageVerdict openVerdict = NativeImageComparison.Compare(pg2o, db.Image.Snapshot(), D);
        Assert.All(openVerdict.Findings, f => Assert.Equal("AllocationUnreachableAllocatedPage", f.Code));

        (MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
        Assert.Equal(MutationOpen.None, closeOpen);
        Assert.Null(closeDetail);

        AssertImageEqual($"{question} (pg2c)", pg2c, db.Image.Snapshot());
        Assert.Empty(NativeImageComparison.Compare(pg2c, db.Image.Snapshot(), D).Findings);
    }

    [Fact]
    public void R_q45_sql_put_lval_roundtrip_mdb_matches_ace_byte_exact_and_native_image()
    {
        Dictionary<string, byte[]> snaps = ReadSnapshots("qd-sql-lval-roundtrip-mdb", "r-q45-querydef-stream-rollback");
        string longSql = "SELECT ID FROM T WHERE W = '" + new string('a', 164) + "'";
        string shortSql = "SELECT ID FROM T WHERE W = 'short'";

        // Session 2: inline -> LVAL
        (_, _, ulong upd1) = ExtractQueryDates(snaps["pg2o"], "Q1");
        QueryDefinitionCompilation comp1 = QueryDefinitionCompiler.Compile(longSql, connect: null);
        Assert.True(comp1.Succeeded);
        byte[] afterS2;
        using (var db2 = new WritableSqlFixture(snaps["pg1"]))
        {
            SchemaOutcome o1 = db2.OpenSchemaWriter(out _)!.UpdateQueryDefSql(db2.Workspace, new UpdateQueryDefSqlRequest("Q1", comp1.Family, comp1.Rows!), upd1);
            Assert.True(o1.Succeeded, o1.Refused?.NotWritten ?? o1.Accepted.Detail);
            db2.OnSchemaPublished(o1.ExtentPages);
            AssertImageEqual("qd-sql-lval-roundtrip-mdb (pg2o)", snaps["pg2o"], db2.Image.Snapshot());
            Assert.Empty(NativeImageComparison.Compare(snaps["pg2o"], db2.Image.Snapshot(), D).Findings);
            Assert.Equal(MutationOpen.None, db2.Workspace.PublishCloseCommit(db2.Cache).Open);
            afterS2 = db2.Image.Snapshot();
            AssertImageEqual("qd-sql-lval-roundtrip-mdb (pg2c)", snaps["pg2c"], afterS2);
            Assert.Empty(NativeImageComparison.Compare(snaps["pg2c"], afterS2, D).Findings);
        }

        // Session 3: LVAL -> inline
        (_, _, ulong upd2) = ExtractQueryDates(snaps["pg3o"], "Q1");
        QueryDefinitionCompilation comp2 = QueryDefinitionCompiler.Compile(shortSql, connect: null);
        Assert.True(comp2.Succeeded);
        using (var db3 = new WritableSqlFixture(afterS2))
        {
            SchemaOutcome o2 = db3.OpenSchemaWriter(out _)!.UpdateQueryDefSql(db3.Workspace, new UpdateQueryDefSqlRequest("Q1", comp2.Family, comp2.Rows!), upd2);
            Assert.True(o2.Succeeded, o2.Refused?.NotWritten ?? o2.Accepted.Detail);
            db3.OnSchemaPublished(o2.ExtentPages);
            AssertImageEqual("qd-sql-lval-roundtrip-mdb (pg3o)", snaps["pg3o"], db3.Image.Snapshot());
            Assert.All(
                NativeImageComparison.Compare(snaps["pg3o"], db3.Image.Snapshot(), D).Findings,
                f => Assert.Equal("AllocationUnreachableAllocatedPage", f.Code));
            Assert.Equal(MutationOpen.None, db3.Workspace.PublishCloseCommit(db3.Cache).Open);
            AssertImageEqual("qd-sql-lval-roundtrip-mdb (pg3c)", snaps["pg3c"], db3.Image.Snapshot());
            Assert.Empty(NativeImageComparison.Compare(snaps["pg3c"], db3.Image.Snapshot(), D).Findings);
        }
    }

    [Fact]
    public void R_q45_put_name_mdb_matches_ace_byte_exact_and_native_image()
    {
        Dictionary<string, byte[]> snaps = ReadSnapshots("qd-put-name-mdb", "r-q45-querydef-stream-rollback");
        (_, _, ulong upd) = ExtractQueryDates(snaps["pg2"], "Q1Renamed");
        using var db = new WritableSqlFixture(snaps["pg1"]);
        SchemaOutcome o = db.OpenSchemaWriter(out _)!.RenameQueryDef(
            db.Workspace,
            new RenameQueryDefRequest("Q1", "Q1Renamed", SchemaRoute.Dao),
            upd);
        Assert.True(o.Succeeded, o.Refused?.NotWritten ?? o.Accepted.Detail);
        db.OnSchemaPublished(o.ExtentPages);
        AssertImageEqual("qd-put-name-mdb (pg2)", snaps["pg2"], db.Image.Snapshot());
        Assert.Empty(NativeImageComparison.Compare(snaps["pg2"], db.Image.Snapshot(), D).Findings);
        Assert.False(db.Workspace.NeedsCloseCommit(db.Cache));
        AssertImageEqual("qd-put-name-mdb (pg3)", snaps["pg3"], db.Image.Snapshot());
        Assert.Empty(NativeImageComparison.Compare(snaps["pg3"], db.Image.Snapshot(), D).Findings);
    }

    [Theory]
    [InlineData("qd-put-connect-returns-accdb")]
    [InlineData("qd-put-connect-returns-mdb")]
    public void R_q45_put_connect_matches_ace_byte_exact_and_native_image(string question)
    {
        Dictionary<string, byte[]> snaps = ReadSnapshots(question, "r-q45-querydef-stream-rollback");

        // S2: SELECT -> PassThrough ("ODBC;DSN=CalcDbProbeNoSuchDsn;")
        (_, _, ulong upd2) = ExtractQueryDates(snaps["pg2o"], "Q1");
        QueryDefinitionCompilation c2 = QueryDefinitionCompiler.Compile("SELECT *\r\nFROM T;\r\n", connect: "ODBC;DSN=CalcDbProbeNoSuchDsn;");
        Assert.True(c2.Succeeded);
        byte[] afterS2;
        using (var db2 = new WritableSqlFixture(snaps["pg1"]))
        {
            SchemaOutcome o2 = db2.OpenSchemaWriter(out _)!.UpdateQueryDefSql(db2.Workspace, new UpdateQueryDefSqlRequest("Q1", c2.Family, c2.Rows!), upd2);
            Assert.True(o2.Succeeded, o2.Refused?.NotWritten ?? o2.Accepted.Detail);
            db2.OnSchemaPublished(o2.ExtentPages);
            AssertImageEqual($"{question} (pg2o)", snaps["pg2o"], db2.Image.Snapshot());
            Assert.Empty(NativeImageComparison.Compare(snaps["pg2o"], db2.Image.Snapshot(), D).Findings);
            Assert.Equal(MutationOpen.None, db2.Workspace.PublishCloseCommit(db2.Cache).Open);
            afterS2 = db2.Image.Snapshot();
            AssertImageEqual($"{question} (pg2c)", snaps["pg2c"], afterS2);
            Assert.Empty(NativeImageComparison.Compare(snaps["pg2c"], afterS2, D).Findings);
        }

        // S4: PassThrough -> PassThrough ("ODBC;DSN=CalcDbProbeOtherDsn;")
        (_, _, ulong upd4) = ExtractQueryDates(snaps["pg4o"], "Q1");
        QueryDefinitionCompilation c4 = QueryDefinitionCompiler.Compile("SELECT *\r\nFROM T;\r\n", connect: "ODBC;DSN=CalcDbProbeOtherDsn;");
        Assert.True(c4.Succeeded);
        byte[] afterS4;
        using (var db4 = new WritableSqlFixture(afterS2))
        {
            SchemaOutcome o4 = db4.OpenSchemaWriter(out _)!.UpdateQueryDefSql(db4.Workspace, new UpdateQueryDefSqlRequest("Q1", c4.Family, c4.Rows!), upd4);
            Assert.True(o4.Succeeded, o4.Refused?.NotWritten ?? o4.Accepted.Detail);
            db4.OnSchemaPublished(o4.ExtentPages);
            AssertImageEqual($"{question} (pg4o)", snaps["pg4o"], db4.Image.Snapshot());
            Assert.Empty(NativeImageComparison.Compare(snaps["pg4o"], db4.Image.Snapshot(), D).Findings);
            Assert.Equal(MutationOpen.None, db4.Workspace.PublishCloseCommit(db4.Cache).Open);
            afterS4 = db4.Image.Snapshot();
            AssertImageEqual($"{question} (pg4c)", snaps["pg4c"], afterS4);
            Assert.Empty(NativeImageComparison.Compare(snaps["pg4c"], afterS4, D).Findings);
        }

        // S5: PassThrough -> SELECT (Connect = "")
        (_, _, ulong upd5) = ExtractQueryDates(snaps["pg5o"], "Q1");
        QueryDefinitionCompilation c5 = QueryDefinitionCompiler.Compile("SELECT *\r\nFROM T;\r\n", connect: null);
        Assert.True(c5.Succeeded);
        using (var db5 = new WritableSqlFixture(afterS4))
        {
            SchemaOutcome o5 = db5.OpenSchemaWriter(out _)!.UpdateQueryDefSql(db5.Workspace, new UpdateQueryDefSqlRequest("Q1", c5.Family, c5.Rows!), upd5);
            Assert.True(o5.Succeeded, o5.Refused?.NotWritten ?? o5.Accepted.Detail);
            db5.OnSchemaPublished(o5.ExtentPages);
            AssertImageEqual($"{question} (pg5o)", snaps["pg5o"], db5.Image.Snapshot());
            Assert.Empty(NativeImageComparison.Compare(snaps["pg5o"], db5.Image.Snapshot(), D).Findings);
            Assert.Equal(MutationOpen.None, db5.Workspace.PublishCloseCommit(db5.Cache).Open);
            AssertImageEqual($"{question} (pg5c)", snaps["pg5c"], db5.Image.Snapshot());
            Assert.Empty(NativeImageComparison.Compare(snaps["pg5c"], db5.Image.Snapshot(), D).Findings);
        }
    }

    [Fact]
    public void R_q45_sql_put_passthrough_accdb_matches_ace_byte_exact_and_native_image()
    {
        Dictionary<string, byte[]> snaps = ReadSnapshots("qd-sql-put-passthrough-accdb", "r-q45-querydef-stream-rollback");

        // S2: QPass.SQL = "SELECT 2"
        (_, _, ulong upd2) = ExtractQueryDates(snaps["pg2"], "QPass");
        QueryDefinitionCompilation c2 = QueryDefinitionCompiler.Compile("SELECT 2", connect: "ODBC;DSN=CalcDbProbeNoSuchDsn;");
        Assert.True(c2.Succeeded);
        byte[] afterS2;
        using (var db2 = new WritableSqlFixture(snaps["pg1"]))
        {
            SchemaOutcome o2 = db2.OpenSchemaWriter(out _)!.UpdateQueryDefSql(db2.Workspace, new UpdateQueryDefSqlRequest("QPass", c2.Family, c2.Rows!), upd2);
            Assert.True(o2.Succeeded, o2.Refused?.NotWritten ?? o2.Accepted.Detail);
            db2.OnSchemaPublished(o2.ExtentPages);
            AssertImageEqual("qd-sql-put-passthrough-accdb (pg2)", snaps["pg2"], db2.Image.Snapshot());
            Assert.Empty(NativeImageComparison.Compare(snaps["pg2"], db2.Image.Snapshot(), D).Findings);
            Assert.Equal(MutationOpen.None, db2.Workspace.PublishCloseCommit(db2.Cache).Open);
            afterS2 = db2.Image.Snapshot();
            AssertImageEqual("qd-sql-put-passthrough-accdb (pg3)", snaps["pg3"], afterS2);
            Assert.Empty(NativeImageComparison.Compare(snaps["pg3"], afterS2, D).Findings);
        }

        // S4: QPass.SQL = "SELECT 3"
        (_, _, ulong upd4) = ExtractQueryDates(snaps["pg6"], "QPass");
        QueryDefinitionCompilation c4 = QueryDefinitionCompiler.Compile("SELECT 3", connect: "ODBC;DSN=CalcDbProbeNoSuchDsn;");
        Assert.True(c4.Succeeded);
        using (var db4 = new WritableSqlFixture(afterS2))
        {
            SchemaOutcome o4 = db4.OpenSchemaWriter(out _)!.UpdateQueryDefSql(db4.Workspace, new UpdateQueryDefSqlRequest("QPass", c4.Family, c4.Rows!), upd4);
            Assert.True(o4.Succeeded, o4.Refused?.NotWritten ?? o4.Accepted.Detail);
            db4.OnSchemaPublished(o4.ExtentPages);
            AssertImageEqual("qd-sql-put-passthrough-accdb (pg6)", snaps["pg6"], db4.Image.Snapshot());
            Assert.Empty(NativeImageComparison.Compare(snaps["pg6"], db4.Image.Snapshot(), D).Findings);
            Assert.Equal(MutationOpen.None, db4.Workspace.PublishCloseCommit(db4.Cache).Open);
            AssertImageEqual("qd-sql-put-passthrough-accdb (pg7)", snaps["pg7"], db4.Image.Snapshot());
            Assert.Empty(NativeImageComparison.Compare(snaps["pg7"], db4.Image.Snapshot(), D).Findings);
        }
    }
}
