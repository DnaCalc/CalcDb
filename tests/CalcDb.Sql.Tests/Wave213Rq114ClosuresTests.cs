using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 213 Track 1 (<c>r-q114-engine-edges</c> CP67 closures):
/// <list type="bullet">
///   <item><c>evidence/r-q114-engine-edges/expr-nesting-and-getstring-accdb</c> (<c>97bcd163cb.a1</c> call 106):
///     <c>Choose(15, 1..29)</c> fails ACE 3075 with exact closing-<c>')'</c>-omitted description.</item>
///   <item><c>evidence/r-q114-engine-edges/querydef-complex-shapes-accdb</c> (<c>e2b8846bfb.a1</c> calls 11..70):
///     all 12 complex QueryDef shapes compile, persist, and render SQL identically to ACE 16.</item>
///   <item><c>evidence/r-q114-engine-edges/global-map-multiblock-promotion-accdb</c> (<c>d1e84b9e43.a1</c> calls 5..20):
///     repeated chain-to-chain <c>UPDATE Big SET M = M &amp; M</c> doubling followed by <c>INSERT INTO Big (M) SELECT M FROM Big</c>.</item>
/// </list>
/// </summary>
public sealed class Wave213Rq114ClosuresTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly DateTime FixedTimestamp = new(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc);

    private static WritableSqlFixture CreateFreshAccdb(bool exclusive = true)
    {
        byte[] bytes = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        return new WritableSqlFixture(bytes, exclusive: exclusive, minCacheFrames: 2048);
    }

    [Fact]
    public void ExprNesting_Choose29Choices_matches_ACE16_call106_exact_3075_description()
    {
        using WritableSqlFixture db = CreateFreshAccdb();
        Assert.True(ActionExecutor.Execute("CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, A LONG, B TEXT(20))", db, 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO T VALUES (1, 10, 'alpha')", db, 128).Succeeded);

        // r-q114-engine-edges/expr-nesting-and-getstring-accdb (97bcd163cb.a1 call 74): 28 choices (29 args) succeeds.
        using (BoundSelect? ok28 = BoundSelect.Prepare(
            "SELECT Choose(28,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,23,24,25,26,27,28) FROM T WHERE ID=1",
            db,
            out SqlFailure? okFail))
        {
            Assert.Null(okFail);
            Assert.NotNull(ok28);
            using SelectCursor? cursor = SelectCursor.Open(ok28!, db, ResultKind.Snapshot, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.NotNull(cursor);
            Assert.Equal(MoveOutcome.Moved, cursor!.MoveFirst());
            Assert.True(cursor.Read(0, out NativeVariant v28, out SqlFailure? r28Fail), r28Fail?.ToString());
            Assert.Equal(28, v28.Int64);
        }

        // r-q114-engine-edges/expr-nesting-and-getstring-accdb (97bcd163cb.a1 call 106):
        // 29 choices (30 args) fails ACE 3075 with exact closing ')' omitted from quoted expression.
        using BoundSelect? fail29 = BoundSelect.Prepare(
            "SELECT Choose(15,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,23,24,25,26,27,28,29), Choose(30,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,23,24,25,26,27,28,29,30) FROM T WHERE ID=1",
            db,
            out SqlFailure? fail);
        Assert.Null(fail29);
        Assert.NotNull(fail);
        Assert.False(fail!.IsNotModelled);
        Assert.Equal(3075, fail.Number);
        Assert.Equal(
            "Expression too complex in query expression 'Choose(15,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,23,24,25,26,27,28,29'.",
            fail.Message);
    }

    [Theory]
    [InlineData(
        "QHavingNoGroup",
        "SELECT COUNT(*) AS C FROM T1 HAVING COUNT(*) > 0",
        QueryFamily.Select,
        "SELECT COUNT(*) AS C\r\nFROM T1\r\nHAVING COUNT(*) > 0;\r\n")]
    [InlineData(
        "QHavingGroup",
        "SELECT G, COUNT(*) AS C FROM T1 GROUP BY G HAVING COUNT(*) > 1",
        QueryFamily.Select,
        "SELECT G, COUNT(*) AS C\r\nFROM T1\r\nGROUP BY G\r\nHAVING COUNT(*) > 1;\r\n")]
    [InlineData(
        "QMixedStarJoin",
        "SELECT T1.*, T2.B FROM T1 INNER JOIN T2 ON T1.ID = T2.ID",
        QueryFamily.Select,
        "SELECT T1.*, T2.B\r\nFROM T1 INNER JOIN T2 ON T1.ID = T2.ID;\r\n")]
    [InlineData(
        "QMixedStarExpr",
        "SELECT *, ID + 1 AS X FROM T1",
        QueryFamily.Select,
        "SELECT ID + 1 AS X, *\r\nFROM T1;\r\n")]
    [InlineData(
        "QMixedStarWhere",
        "SELECT T1.*, * FROM T1 WHERE ID > 0",
        QueryFamily.Select,
        "SELECT T1.*, *\r\nFROM T1\r\nWHERE ID > 0;\r\n")]
    [InlineData(
        "QSubqFrom",
        "SELECT s.ID FROM (SELECT ID FROM T1 WHERE V > 0) AS s",
        QueryFamily.Select,
        "SELECT s.ID\r\nFROM (SELECT ID FROM T1 WHERE V > 0)  AS s;\r\n")]
    [InlineData(
        "QSubqJoined",
        "SELECT s.ID, T2.B FROM (SELECT ID FROM T1 WHERE V > 0) AS s INNER JOIN T2 ON s.ID = T2.ID",
        QueryFamily.Select,
        "SELECT s.ID, T2.B\r\nFROM (SELECT ID FROM T1 WHERE V > 0)  AS s INNER JOIN T2 ON s.ID = T2.ID;\r\n")]
    [InlineData(
        "QSubqScalarIn",
        "SELECT ID, (SELECT MAX(B) FROM T2 WHERE T2.ID = T1.ID) AS MB FROM T1 WHERE ID IN (SELECT ID FROM T2 WHERE B > 0)",
        QueryFamily.Select,
        "SELECT ID, (SELECT MAX(B) FROM T2 WHERE T2.ID = T1.ID) AS MB\r\nFROM T1\r\nWHERE ID IN (SELECT ID FROM T2 WHERE B > 0);\r\n")]
    [InlineData(
        "QJoinedUpd",
        "UPDATE T1 INNER JOIN T2 ON T1.ID = T2.ID SET T1.V = T2.B WHERE T2.B > 10",
        QueryFamily.Update,
        "UPDATE T1 INNER JOIN T2 ON T1.ID = T2.ID SET T1.V = T2.B\r\nWHERE T2.B > 10;\r\n")]
    [InlineData(
        "QJoinedUpdLeft",
        "UPDATE T1 LEFT JOIN T2 ON T1.ID = T2.ID SET T1.V = 99 WHERE T2.B IS NULL",
        QueryFamily.Update,
        "UPDATE T1 LEFT JOIN T2 ON T1.ID = T2.ID SET T1.V = 99\r\nWHERE T2.B IS NULL;\r\n")]
    [InlineData(
        "QUnionParams",
        "PARAMETERS [p1] LONG; SELECT ID, V FROM T1 WHERE V > [p1] UNION SELECT ID, B FROM T2 WHERE B > [p1]",
        QueryFamily.Union,
        "PARAMETERS [p1] Long;\r\nSELECT ID, V FROM T1 WHERE V > [p1] UNION SELECT ID, B FROM T2 WHERE B > [p1];\r\n")]
    [InlineData(
        "QCrosstabParams",
        "PARAMETERS [pMin] LONG, [pTag] TEXT(20); TRANSFORM SUM(V) SELECT G FROM T1 WHERE V >= [pMin] AND Tag = [pTag] GROUP BY G PIVOT Cat IN ('A', 'B')",
        QueryFamily.Crosstab,
        "PARAMETERS [pMin] Long, [pTag] Text ( 20 );\r\nTRANSFORM SUM(V)\r\nSELECT G\r\nFROM T1\r\nWHERE V >= [pMin] AND Tag = [pTag]\r\nGROUP BY G\r\nPIVOT Cat IN ('A', 'B');\r\n")]
    public void QueryDefComplexShapes_all_12_shapes_compile_persist_and_render_identically_to_ACE16(
        string name,
        string sql,
        QueryFamily expectedFamily,
        string expectedRenderedSql)
    {
        using WritableSqlFixture db = CreateFreshAccdb();
        Assert.True(ActionExecutor.Execute("CREATE TABLE T1 (ID LONG CONSTRAINT PK_T1 PRIMARY KEY, G LONG, V LONG, Cat TEXT(10), Tag TEXT(20))", db, 128).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE T2 (ID LONG CONSTRAINT PK_T2 PRIMARY KEY, B LONG)", db, 128).Succeeded);

        QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile(sql);
        Assert.True(compiled.Succeeded, $"{name}: {compiled.Failure}");
        Assert.Equal(expectedFamily, compiled.Family);

        SchemaWriter? writer = db.OpenSchemaWriter(out string? writerFail);
        Assert.NotNull(writer);
        ulong nowBits = db.NowDateBits();
        SchemaOutcome outcome = writer!.CreateQueryDef(db.Workspace, new CreateQueryDefRequest(name, compiled.Family, compiled.Rows!), nowBits, nowBits, out int createdId);
        Assert.True(outcome.Succeeded, $"{name}: refused={outcome.Refused?.NotWritten} accept={outcome.Accepted.Detail}");
        db.OnSchemaPublished(outcome.ExtentPages);
        // Flush deferred MSysObjects.Flags (r-q39: ACE writes Flags=0 initially and publishes the true QueryFamily
        // on close/5th commit, matching e2b8846bfb.a1 calls 70[0..11] on reopen).
        (CalcDb.Isam.Edit.MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
        Assert.Equal(CalcDb.Isam.Edit.MutationOpen.None, closeOpen);
        Assert.Null(closeDetail);
        db.OnSchemaPublished(db.PageCount);

        QueryCatalog? queries = QueryCatalog.Read(db.Cache, D, db.Catalog, db.PageCount, out string? qFail);
        Assert.Null(qFail);
        Assert.NotNull(queries);
        SavedQuery saved = Assert.Single(queries!.Queries, q => q.Entry.Id == createdId);
        Assert.Equal(expectedFamily, saved.Family);

        // Wave 214 Track 1: QuerySql.Render itself renders all 12 r-q114 shapes (used by SchemaCatalogMetadata, ADO, ODBC)
        // identically to QueryDefinitionCompiler.RenderSql.
        RenderedSql catalogRendered = QuerySql.Render(saved);
        Assert.Null(catalogRendered.NotModelled);
        Assert.Equal(expectedRenderedSql, catalogRendered.Text);

        RenderedSql rendered = QueryDefinitionCompiler.RenderSql(saved);
        Assert.Null(rendered.NotModelled);
        Assert.Equal(expectedRenderedSql, rendered.Text);
    }

    [Theory]
    [InlineData("SELECT *, t.ID + 1 AS X FROM T1 AS t", "NotModelled.QueryDefMixedStar")]
    [InlineData("SELECT s.ID FROM ((SELECT ID FROM T1) AS s INNER JOIN T2 ON s.ID = T2.ID) INNER JOIN T3 ON T2.ID = T3.ID", "NotModelled.QueryDefSubquery")]
    [InlineData("SELECT DISTINCT s.ID, T2.B FROM (SELECT ID FROM T1 WHERE V > 0) AS s INNER JOIN T2 ON s.ID = T2.ID", "NotModelled.QueryDefSubquery")]
    [InlineData("SELECT s1.ID, s2.B FROM (SELECT ID FROM T1) AS s1 INNER JOIN (SELECT ID, B FROM T2) AS s2 ON s1.ID = s2.ID", "NotModelled.QueryDefSubquery")]
    public void QueryDefComplexShapes_unrecorded_neighbours_stay_refused(string sql, string expectedNotModelled)
    {
        QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile(sql);
        Assert.False(compiled.Succeeded);
        Assert.Equal(expectedNotModelled, compiled.Failure?.NotModelled);
    }

    [Fact]
    public void GlobalMapMultiblockPromotion_chain_doubling_sequence_succeeds()
    {
        using WritableSqlFixture db = CreateFreshAccdb(exclusive: true);

        void Exec(string sql)
        {
            ActionOutcome res = ActionExecutor.Execute(sql, db, 128);
            Assert.True(res.Succeeded, $"SQL failed: {sql} -> {res.Failure}");
        }

        Exec("CREATE TABLE Big (ID AUTOINCREMENT CONSTRAINT PK_Big PRIMARY KEY, M MEMO)");
        Exec("CREATE TABLE Chunk1P (ID LONG CONSTRAINT PK_C1 PRIMARY KEY, M MEMO)");
        Exec("INSERT INTO Chunk1P (ID, M) VALUES (1, '0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF')");
        for (int i = 0; i < 5; i++)
        {
            Exec("UPDATE Chunk1P SET M = M & M");
        }
        Exec("INSERT INTO Big (M) SELECT M FROM Chunk1P");
        // Calls 14..17 of d1e84b9e43.a1: 4x chain-to-chain Memo doubling on Big.
        for (int i = 0; i < 4; i++)
        {
            Exec("UPDATE Big SET M = M & M");
        }
        // First 4 doublings via INSERT INTO Big (M) SELECT M FROM Big (1 -> 2 -> 4 -> 8 -> 16 rows of 32 KiB chars).
        for (int i = 0; i < 4; i++)
        {
            Exec("INSERT INTO Big (M) SELECT M FROM Big");
        }

        using BoundSelect? check = BoundSelect.Prepare("SELECT COUNT(*), MAX(Len(M)) FROM Big", db, out SqlFailure? f);
        Assert.Null(f);
        using SelectCursor? cur = SelectCursor.Open(check!, db, ResultKind.Snapshot, out SqlFailure? of);
        Assert.Null(of);
        Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
        Assert.True(cur.Read(0, out NativeVariant c0, out SqlFailure? f0), f0?.ToString());
        Assert.True(cur.Read(1, out NativeVariant c1, out SqlFailure? f1), f1?.ToString());
        Assert.Equal(16, c0.Int64);
        Assert.Equal(32768, c1.Int64);
    }

    [Fact]
    public void QuerySql_Render_refuses_unrecorded_rq114_neighbors()
    {
        using WritableSqlFixture db = CreateFreshAccdb();
        Assert.True(ActionExecutor.Execute("CREATE TABLE T1 (ID LONG CONSTRAINT PK_T1 PRIMARY KEY, V LONG)", db, 128).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE T2 (ID LONG CONSTRAINT PK_T2 PRIMARY KEY, B LONG)", db, 128).Succeeded);

        SchemaWriter? writer = db.OpenSchemaWriter(out string? writerFail);
        Assert.True(writer is not null, writerFail);
        ulong nowBits = db.NowDateBits();

        static QueryRow Row(byte attr, string? expr = null, short? flag = null, string? n1 = null, string? n2 = null, byte ord = 1) =>
            new(default, 0, attr, expr, flag, null, n1, n2, [0, 0, 0, ord]);

        // Unrecorded neighbor 1: UPDATE with RIGHT JOIN (only INNER/LEFT JOIN without DISTINCTROW is observed in r-q114).
        QueryRow[] updRightRows =
        [
            Row(QueryAttributes.Start, flag: 0),
            Row(QueryAttributes.End),
            Row(QueryAttributes.Type, flag: 48),
            Row(QueryAttributes.Source, n1: "T1", ord: 1),
            Row(QueryAttributes.Source, n1: "T2", ord: 2),
            Row(QueryAttributes.Output, expr: "T2.B", flag: 0, n2: "T1.V"),
            Row(QueryAttributes.Join, expr: "T1.ID = T2.ID", flag: 3, n1: "T1", n2: "T2"),
        ];
        SchemaOutcome o1 = writer!.CreateQueryDef(db.Workspace, new CreateQueryDefRequest("QUpdRight", QueryFamily.Update, updRightRows), nowBits, nowBits, out int id1);
        Assert.True(o1.Succeeded, o1.Refused?.NotWritten);
        db.OnSchemaPublished(o1.ExtentPages);

        // Unrecorded neighbor 2: SELECT with derived-table source inside a LEFT JOIN (only INNER JOIN is observed in r-q114).
        QueryRow[] derivedLeftRows =
        [
            Row(QueryAttributes.Start, flag: 0),
            Row(QueryAttributes.End),
            Row(QueryAttributes.Source, expr: "SELECT ID FROM T1", flag: 0, n2: "s", ord: 1),
            Row(QueryAttributes.Source, n1: "T2", ord: 2),
            Row(QueryAttributes.Output, expr: "s.ID", flag: 0),
            Row(QueryAttributes.Join, expr: "s.ID = T2.ID", flag: 2, n1: "s", n2: "T2"),
        ];
        writer = db.OpenSchemaWriter(out writerFail);
        Assert.True(writer is not null, writerFail);
        SchemaOutcome o2 = writer!.CreateQueryDef(db.Workspace, new CreateQueryDefRequest("QSubqLeft", QueryFamily.Select, derivedLeftRows), nowBits, nowBits, out int id2);
        Assert.True(o2.Succeeded, o2.Refused?.NotWritten);
        db.OnSchemaPublished(o2.ExtentPages);

        // Unrecorded neighbor 3: SELECT DISTINCT with mixed * and expression (only plain Options=Star is observed).
        QueryRow[] distinctMixedStarRows =
        [
            Row(QueryAttributes.Start, flag: 0),
            Row(QueryAttributes.End),
            Row(QueryAttributes.Options, flag: 3),
            Row(QueryAttributes.Source, n1: "T1"),
            Row(QueryAttributes.Output, expr: "ID + 1", flag: 0, n1: "X"),
        ];
        writer = db.OpenSchemaWriter(out writerFail);
        Assert.True(writer is not null, writerFail);
        SchemaOutcome o3 = writer!.CreateQueryDef(db.Workspace, new CreateQueryDefRequest("QDistinctStar", QueryFamily.Select, distinctMixedStarRows), nowBits, nowBits, out int id3);
        Assert.True(o3.Succeeded, o3.Refused?.NotWritten);
        db.OnSchemaPublished(o3.ExtentPages);

        (CalcDb.Isam.Edit.MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
        Assert.Equal(CalcDb.Isam.Edit.MutationOpen.None, closeOpen);
        Assert.Null(closeDetail);
        db.OnSchemaPublished(db.PageCount);

        QueryCatalog? queries = QueryCatalog.Read(db.Cache, D, db.Catalog, db.PageCount, out string? qFail);
        Assert.True(queries is not null, qFail);

        Assert.NotNull(QuerySql.Render(Assert.Single(queries!.Queries, q => q.Entry.Id == id1)).NotModelled);
        Assert.NotNull(QuerySql.Render(Assert.Single(queries.Queries, q => q.Entry.Id == id2)).NotModelled);
        Assert.NotNull(QuerySql.Render(Assert.Single(queries.Queries, q => q.Entry.Id == id3)).NotModelled);
    }
}
