using System.Security.Cryptography;
using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Storage;
using CalcDb.Isam.Edit;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 137 Track 2 parity tests replaying retained ACE 16 record
/// <c>evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb</c> (<c>be9be34e8c.a1</c>):
/// <list type="bullet">
/// <item><c>BUG-HRV-090</c>: <see cref="QueryCatalog.Read"/> excludes hidden internal MVF helper queries
/// (<c>Type = 5</c>, <c>Flags = 0x80020100</c> / <c>-2147352320</c>) by default without leaking orphan rows, while
/// <c>includeInternalHelpers: true</c> preserves them for <see cref="NativeImageInspector"/> and
/// <see cref="NativeImageComparison"/>.</item>
/// <item><c>BUG-HRV-093</c>: 3-part MVF <c>.Value</c> joins (<c>INNER JOIN</c> 1-MVF and 2-MVF with table-qualified
/// output field names; <c>LEFT JOIN</c> 1-MVF with unqualified output field names), saved <c>CreateQueryDef</c> +
/// companion hidden helper query emission matching ACE 16's <c>after-querydefs</c>/<c>after-close</c> image structurally,
/// <see cref="QuerySql.Render"/> readback, and named refusals for unrecorded neighbours.</item>
/// </list>
/// </summary>
public sealed class Wave137MvfJoinAndHelperQueryTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    private const string R81MvfRelPath =
        "evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb/r-q81-ready-gate.mvf-join-on-value-and-helper-query-flags-accdb.be9be34e8c.a1.json";

    private const string SqlBorrowOne =
        "SELECT Book.Title, Borrow.BRW_ID FROM Book INNER JOIN Borrow ON Book.BK_ID = Borrow.Books.Value ORDER BY Borrow.BRW_ID, Book.BK_ID";

    private const string SqlBorrowTwo =
        "SELECT Book.Title, Member.MName, Borrow.BRW_ID FROM Member INNER JOIN (Book INNER JOIN Borrow ON Book.BK_ID = Borrow.Books.Value) ON Member.M_ID = Borrow.Members.Value ORDER BY Borrow.BRW_ID, Book.BK_ID, Member.M_ID";

    private const string SqlBorrowLeft =
        "SELECT Borrow.BRW_ID, Book.Title FROM Borrow LEFT JOIN Book ON Borrow.Books.Value = Book.BK_ID ORDER BY Borrow.BRW_ID, Book.BK_ID";

    private static byte[] ReadHandle(string relPath, string handleName)
    {
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(SqlFixture.Root(), relPath));
        HandleEvent ev = record.Capture!.Events.OfType<HandleEvent>()
            .First(e => e.Op == "read" && e.Handle == handleName && e.Bytes is { Length: > 0 });
        byte[] bytes = Convert.FromHexString(ev.Bytes!);
        Assert.Equal(ev.BytesSha256, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        return bytes;
    }

    private static QueryCatalog ReadQueries(byte[] fileBytes, bool includeInternalHelpers = false)
    {
        using var file = new MemoryDatabaseFile(fileBytes, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 256);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? catFail, readProperties: true)
            ?? throw new InvalidOperationException($"CatalogBootstrap.Open failed: {catFail}");
        return QueryCatalog.Read(cache, D, cat, file.PageCount, out string? qFail, includeInternalHelpers: includeInternalHelpers)
            ?? throw new InvalidOperationException($"QueryCatalog.Read failed: {qFail}");
    }

    private static (string[] FieldNames, int[] FieldTypes, string[] Rows) ExecuteSelect(WritableSqlFixture db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        Assert.NotNull(plan);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
        Assert.Null(openFail);
        Assert.NotNull(cur);

        string[] names = new string[cur!.Columns.Count];
        int[] types = new int[cur.Columns.Count];
        for (int i = 0; i < cur.Columns.Count; i++)
        {
            names[i] = cur.Columns[i].Name;
            Assert.NotNull(cur.FieldType(i, out string? ftOpen));
            Assert.Null(ftOpen);
            types[i] = cur.FieldType(i, out _)!.Value;
        }

        List<string> rows = [];
        cur.MoveFirst();
        while (!cur.Eof)
        {
            Assert.Null(cur.FetchFailure);
            string[] cells = new string[cur.Columns.Count];
            for (int i = 0; i < cur.Columns.Count; i++)
            {
                Assert.True(cur.Read(i, out CalcDb.Values.NativeVariant v, out SqlFailure? readFail), readFail?.ToString());
                cells[i] = FormatCaptured(SqlFixture.Capture(v));
            }
            rows.Add(string.Join("|", cells));
            cur.MoveNext();
        }
        Assert.Null(cur.FetchFailure);
        return (names, types, [.. rows]);
    }

    private static string FormatCaptured(CapturedValue v) => v.VtName switch
    {
        "VT_NULL" => "NULL",
        "VT_BSTR" => v.Text!,
        "VT_I2" or "VT_I4" or "VT_I8" or "VT_UI1" or "VT_BOOL" => v.Integer!,
        _ => v.Display!,
    };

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
        Assert.Fail($"Expected failure for SQL: {sql}");
        return null!;
    }

    [Fact]
    public void R81_query_catalog_excludes_mvf_helper_queries_by_default_and_preserves_sql_readback()
    {
        // evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb (be9be34e8c.a1 calls 127-128):
        // p1 (after-querydefs) holds 6 Type=5 rows in MSysObjects (3 user + 3 Flags=0x80020100 helpers),
        // while db.QueryDefs exposes only the 3 user queries with zero MSysQueries orphans.
        byte[] p1 = ReadHandle(R81MvfRelPath, "p1");

        QueryCatalog userQueries = ReadQueries(p1, includeInternalHelpers: false);
        Assert.Empty(userQueries.Orphans);
        Assert.Equal(3, userQueries.Queries.Count);
        Assert.Equal<string>(
            ["qBorrowLeft", "qBorrowOne", "qBorrowTwo"],
            [.. userQueries.Queries.Select(static q => q.Name).OrderBy(static n => n, StringComparer.OrdinalIgnoreCase)]);

        // Verify exact QueryDef.SQL readback from calls 128[0].2, 128[1].2, 128[2].2.
        Assert.Equal(
            "SELECT Borrow.BRW_ID, Book.Title\r\nFROM Borrow LEFT JOIN Book ON Borrow.Books.Value = Book.BK_ID\r\nORDER BY Borrow.BRW_ID, Book.BK_ID;\r\n",
            QuerySql.Render(userQueries.Queries.Single(q => q.Name == "qBorrowLeft")).Text);
        Assert.Equal(
            "SELECT Book.Title, Borrow.BRW_ID\r\nFROM Book INNER JOIN Borrow ON Book.BK_ID = Borrow.Books.Value\r\nORDER BY Borrow.BRW_ID, Book.BK_ID;\r\n",
            QuerySql.Render(userQueries.Queries.Single(q => q.Name == "qBorrowOne")).Text);
        Assert.Equal(
            "SELECT Book.Title, Member.MName, Borrow.BRW_ID\r\nFROM Member INNER JOIN (Book INNER JOIN Borrow ON Book.BK_ID = Borrow.Books.Value) ON Member.M_ID = Borrow.Members.Value\r\nORDER BY Borrow.BRW_ID, Book.BK_ID, Member.M_ID;\r\n",
            QuerySql.Render(userQueries.Queries.Single(q => q.Name == "qBorrowTwo")).Text);

        // Inspector mode includes all 6 Type=5 queries (3 user + 3 0x80020100 internal helpers) with 0 orphans.
        QueryCatalog allQueries = ReadQueries(p1, includeInternalHelpers: true);
        Assert.Empty(allQueries.Orphans);
        Assert.Equal(6, allQueries.Queries.Count);
        Assert.Equal(3, allQueries.Queries.Count(static q => QueryCatalog.IsInternalMvfHelper(q.Entry)));
    }

    [Fact]
    public void R81_mvf_join_execution_matches_ace16_field_names_types_and_rows()
    {
        // evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb (be9be34e8c.a1 calls 130-143):
        byte[] p1 = ReadHandle(R81MvfRelPath, "p1");
        using var db = new WritableSqlFixture(p1);

        // 1. Saved qBorrowOne (calls 130-131): 1-MVF INNER JOIN -> table-qualified field names.
        (string[] n1, int[] t1, string[] r1) = ExecuteSelect(db, db.SavedSelectSql("qBorrowOne")!);
        Assert.Equal(["Book.Title", "Borrow.BRW_ID"], n1);
        Assert.Equal([10, 4], t1);
        Assert.Equal(["Dune|1", "Foundation|1", "Foundation|2"], r1);

        // 2. Saved qBorrowTwo (calls 134-135): 2-MVF nested INNER JOIN -> table-qualified field names, Cartesian product.
        (string[] n2, int[] t2, string[] r2) = ExecuteSelect(db, db.SavedSelectSql("qBorrowTwo")!);
        Assert.Equal(["Book.Title", "Member.MName", "Borrow.BRW_ID"], n2);
        Assert.Equal([10, 10, 4], t2);
        Assert.Equal(
            [
                "Dune|Alice|1",
                "Foundation|Alice|1",
                "Foundation|Alice|2",
                "Foundation|Bob|2",
            ],
            r2);

        // 3. Saved qBorrowLeft (calls 138-139): 1-MVF LEFT JOIN -> unqualified field names, BRW_ID=3 preserved with NULL.
        (string[] n3, int[] t3, string[] r3) = ExecuteSelect(db, db.SavedSelectSql("qBorrowLeft")!);
        Assert.Equal(["BRW_ID", "Title"], n3);
        Assert.Equal([4, 10], t3);
        Assert.Equal(
            [
                "1|Dune",
                "1|Foundation",
                "2|Foundation",
                "3|NULL",
            ],
            r3);

        // 4. Ad-hoc INNER JOIN on Borrow.Books.Value (calls 142-143): matches saved qBorrowOne.
        (string[] n4, int[] t4, string[] r4) = ExecuteSelect(db, SqlBorrowOne);
        Assert.Equal(["Book.Title", "Borrow.BRW_ID"], n4);
        Assert.Equal([10, 4], t4);
        Assert.Equal(["Dune|1", "Foundation|1", "Foundation|2"], r4);

        // 5. Reversed ON operand order and bracketed 3-part identifier.
        (string[] nRev, int[] tRev, string[] rRev) = ExecuteSelect(
            db,
            "SELECT Book.Title, Borrow.BRW_ID FROM Book INNER JOIN Borrow ON [Borrow].[Books].[Value] = Book.BK_ID ORDER BY Borrow.BRW_ID, Book.BK_ID");
        Assert.Equal(["Book.Title", "Borrow.BRW_ID"], nRev);
        Assert.Equal([10, 4], tRev);
        Assert.Equal(["Dune|1", "Foundation|1", "Foundation|2"], rRev);

        (string[] nLeftRev, int[] tLeftRev, string[] rLeftRev) = ExecuteSelect(
            db,
            "SELECT Borrow.BRW_ID, Book.Title FROM Borrow LEFT JOIN Book ON Book.BK_ID = Borrow.Books.Value ORDER BY Borrow.BRW_ID, Book.BK_ID");
        Assert.Equal(["BRW_ID", "Title"], nLeftRev);
        Assert.Equal([4, 10], tLeftRev);
        Assert.Equal(["1|Dune", "1|Foundation", "2|Foundation", "3|NULL"], rLeftRev);
    }

    [Fact]
    public void R81_create_querydef_mvf_joins_matches_ace16_after_close_structurally()
    {
        // evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb (be9be34e8c.a1):
        // Start from ACE's before-querydefs (p0), create qBorrowOne, qBorrowTwo, qBorrowLeft via
        // QueryDefinitionCompiler + SchemaWriter.CreateQueryDef, flush deferred Close commit, and verify
        // full II-15 §14 structural parity against ACE's after-querydefs/after-close image (p1).
        byte[] p0 = ReadHandle(R81MvfRelPath, "p0");
        byte[] p1 = ReadHandle(R81MvfRelPath, "p1");

        using var db = new WritableSqlFixture(p0);
        (string Name, string Sql)[] defs =
        [
            ("qBorrowOne", SqlBorrowOne),
            ("qBorrowTwo", SqlBorrowTwo),
            ("qBorrowLeft", SqlBorrowLeft),
        ];

        ulong ts = SchemaWriter.DateBits(new DateTime(2026, 12, 18, 2, 21, 34));
        foreach ((string name, string sql) in defs)
        {
            QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile(sql);
            Assert.True(compiled.Succeeded, $"{name}: {compiled.Failure}");
            SchemaWriter writer = db.OpenSchemaWriter(out string? wFail)!;
            Assert.Null(wFail);
            SchemaOutcome created = writer.CreateQueryDef(
                db.Workspace,
                new CreateQueryDefRequest(name, compiled.Family, compiled.Rows!),
                ts,
                ts,
                out int createdId);
            Assert.True(created.Succeeded, $"{name}: {created.Refused?.NotWritten ?? created.Accepted.Detail}");
            Assert.True(createdId < 0);
            db.OnSchemaPublished(created.ExtentPages);
        }

        // Flush final deferred QueryDef MSysQueries TableDef count commit (as Database.Close does).
        (MutationOpen flushOpen, string? flushDetail) = db.Workspace.FlushDeferredCatalogCommit(db.Cache);
        Assert.Equal(MutationOpen.None, flushOpen);
        Assert.Null(flushDetail);
        db.OnSchemaPublished(Math.Max(db.PageCount, db.Cache.KnownExtentPages));

        byte[] candidateBytes = db.Image.Snapshot();

        // Full 4-view structural comparison against ACE 16's p1 must match with 0 findings.
        NativeImageVerdict verdict = NativeImageComparison.Compare(p1, candidateBytes);
        Assert.True(
            verdict.Matched,
            $"Expected structural match against be9be34e8c.a1 p1, got {verdict.Status}:\n" +
            string.Join("\n", verdict.Findings.Select(f => $"  [{f.Code}] {f.Path}: {f.Message} (exp={f.Expected}, act={f.Actual})")));

        // Verify QueryCatalog.Read hides the 3 internal helpers while all 3 saved queries execute identically.
        QueryCatalog userQueries = ReadQueries(candidateBytes, includeInternalHelpers: false);
        Assert.Equal(3, userQueries.Queries.Count);
        Assert.Empty(userQueries.Orphans);

        (string[] n1, _, string[] r1) = ExecuteSelect(db, db.SavedSelectSql("qBorrowOne")!);
        Assert.Equal(["Book.Title", "Borrow.BRW_ID"], n1);
        Assert.Equal(["Dune|1", "Foundation|1", "Foundation|2"], r1);

        (string[] n2, _, string[] r2) = ExecuteSelect(db, db.SavedSelectSql("qBorrowTwo")!);
        Assert.Equal(["Book.Title", "Member.MName", "Borrow.BRW_ID"], n2);
        Assert.Equal(["Dune|Alice|1", "Foundation|Alice|1", "Foundation|Alice|2", "Foundation|Bob|2"], r2);

        (string[] n3, _, string[] r3) = ExecuteSelect(db, db.SavedSelectSql("qBorrowLeft")!);
        Assert.Equal(["BRW_ID", "Title"], n3);
        Assert.Equal(["1|Dune", "1|Foundation", "2|Foundation", "3|NULL"], r3);
    }

    [Fact]
    public void R81_mvf_join_unrecorded_neighbours_are_honestly_refused()
    {
        byte[] p1 = ReadHandle(R81MvfRelPath, "p1");
        using var db = new WritableSqlFixture(p1);

        // RIGHT JOIN on MVF .Value (direct and wrapping an MVF INNER JOIN) -> NotModelled.MvfRightJoin.
        Assert.Equal(
            "NotModelled.MvfRightJoin",
            ExpectSelectFailure(db, "SELECT Book.Title, Borrow.BRW_ID FROM Book RIGHT JOIN Borrow ON Book.BK_ID = Borrow.Books.Value ORDER BY Borrow.BRW_ID").NotModelled);
        Assert.Equal(
            "NotModelled.MvfRightJoin",
            ExpectSelectFailure(db, "SELECT Member.MName, Book.Title, Borrow.BRW_ID FROM Member RIGHT JOIN (Book INNER JOIN Borrow ON Book.BK_ID = Borrow.Books.Value) ON Member.M_ID = Borrow.BRW_ID ORDER BY Borrow.BRW_ID").NotModelled);

        // Mixed LEFT JOIN + MVF INNER JOIN -> NotModelled.MvfMixedJoinKind.
        Assert.Equal(
            "NotModelled.MvfMixedJoinKind",
            ExpectSelectFailure(db, "SELECT Member.MName, Book.Title, Borrow.BRW_ID FROM (Book INNER JOIN Borrow ON Book.BK_ID = Borrow.Books.Value) LEFT JOIN Member ON Borrow.BRW_ID = Member.M_ID ORDER BY Borrow.BRW_ID").NotModelled);

        // SELECT * / table.* and unqualified unaliased bare outputs in MVF INNER JOIN -> NotModelled.
        Assert.Equal(
            "NotModelled.MvfInnerJoinStar",
            ExpectSelectFailure(db, "SELECT * FROM Book INNER JOIN Borrow ON Book.BK_ID = Borrow.Books.Value ORDER BY Borrow.BRW_ID").NotModelled);
        Assert.Equal(
            "NotModelled.MvfInnerJoinStar",
            ExpectSelectFailure(db, "SELECT Book.*, Borrow.BRW_ID FROM Book INNER JOIN Borrow ON Book.BK_ID = Borrow.Books.Value ORDER BY Borrow.BRW_ID").NotModelled);
        Assert.Equal(
            "NotModelled.MvfInnerJoinUnqualifiedOutput",
            ExpectSelectFailure(db, "SELECT Title, BRW_ID FROM Book INNER JOIN Borrow ON Book.BK_ID = Borrow.Books.Value ORDER BY Borrow.BRW_ID").NotModelled);

        // Referencing the same MVF .Value already bound in JOIN ON inside SELECT/WHERE/GROUP BY/ORDER BY is now admitted
        // per evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb (3ecc609562.a1 calls 84-102);
        // referencing a DIFFERENT (non-joined) 3-part MVF .Value outside JOIN ON stays NotModelled.MvfJoinClause.
        Assert.Equal(
            "NotModelled.MvfJoinClause",
            ExpectSelectFailure(db, "SELECT Book.Title, Borrow.Members.Value FROM Book INNER JOIN Borrow ON Book.BK_ID = Borrow.Books.Value ORDER BY Borrow.BRW_ID").NotModelled);
        Assert.Equal(
            "NotModelled.MvfJoinClause",
            ExpectSelectFailure(db, "SELECT Book.Title, Borrow.BRW_ID FROM Book INNER JOIN Borrow ON Book.BK_ID = Borrow.Books.Value WHERE Borrow.Members.Value = 1 ORDER BY Borrow.BRW_ID").NotModelled);

        // LEFT JOIN with MVF .Value on Null-extended right side -> NotModelled.MvfLeftJoinRightSide.
        Assert.Equal(
            "NotModelled.MvfLeftJoinRightSide",
            ExpectSelectFailure(db, "SELECT Book.Title, Borrow.BRW_ID FROM Book LEFT JOIN Borrow ON Book.BK_ID = Borrow.Books.Value ORDER BY Book.BK_ID").NotModelled);

        // MVF .Value joined to another MVF .Value -> NotModelled.MvfToMvfJoin.
        Assert.Equal(
            "NotModelled.MvfToMvfJoin",
            ExpectSelectFailure(db, "SELECT a.BRW_ID, b.BRW_ID FROM Borrow AS a INNER JOIN Borrow AS b ON a.Books.Value = b.Members.Value ORDER BY a.BRW_ID").NotModelled);

        // Non-equality JOIN ON on MVF .Value -> NotModelled.MvfJoinPredicate.
        Assert.Equal(
            "NotModelled.MvfJoinPredicate",
            ExpectSelectFailure(db, "SELECT Book.Title, Borrow.BRW_ID FROM Book INNER JOIN Borrow ON Book.BK_ID < Borrow.Books.Value ORDER BY Borrow.BRW_ID").NotModelled);

        // Non-.Value 3-part complex member name -> NotModelled.MvfJoinMember.
        Assert.Equal(
            "NotModelled.MvfJoinMember",
            ExpectSelectFailure(db, "SELECT Book.Title, Borrow.BRW_ID FROM Book INNER JOIN Borrow ON Book.BK_ID = Borrow.Books.Other ORDER BY Borrow.BRW_ID").NotModelled);

        // Type mismatch (Text = Long MVF .Value) -> DAO 3615.
        SqlFailure typeMismatch = ExpectSelectFailure(db, "SELECT Book.Title, Borrow.BRW_ID FROM Book INNER JOIN Borrow ON Book.Title = Borrow.Books.Value ORDER BY Borrow.BRW_ID");
        Assert.False(typeMismatch.IsNotModelled);
        Assert.Equal(3615, typeMismatch.Number);

        // Joined DML UPDATE / DELETE on MVF .Value -> NotModelled.MvfJoinAction.
        ActionOutcome upd = ActionExecutor.Execute(
            "UPDATE Book INNER JOIN Borrow ON Book.BK_ID = Borrow.Books.Value SET Book.Title = 'X'",
            db,
            options: 128);
        Assert.False(upd.Succeeded);
        Assert.Equal("NotModelled.MvfJoinAction", upd.Failure?.NotModelled);

        ActionOutcome del = ActionExecutor.Execute(
            "DELETE Book.* FROM Book INNER JOIN Borrow ON Book.BK_ID = Borrow.Books.Value",
            db,
            options: 128);
        Assert.False(del.Succeeded);
        Assert.Equal("NotModelled.MvfJoinAction", del.Failure?.NotModelled);

        // SchemaWriter refuses unrecorded MVF CreateQueryDef shapes (RIGHT JOIN, ADO CREATE VIEW/PROC, comma + MVF INNER JOIN),
        // UpdateQueryDefSql to an MVF JOIN, and Delete/Rename/UpdateSql on an existing 0x0C query.
        QueryDefinitionCompilation rightComp = QueryDefinitionCompiler.Compile(
            "SELECT Book.Title, Borrow.BRW_ID FROM Book RIGHT JOIN Borrow ON Book.BK_ID = Borrow.Books.Value ORDER BY Borrow.BRW_ID");
        Assert.True(rightComp.Succeeded);
        SchemaWriter writer = db.OpenSchemaWriter(out _)!;
        ulong ts = SchemaWriter.DateBits(new DateTime(2026, 12, 18, 2, 21, 34));
        SchemaOutcome rightOut = writer.CreateQueryDef(db.Workspace, new CreateQueryDefRequest("qBadRight", rightComp.Family, rightComp.Rows!), ts, ts, out _);
        Assert.False(rightOut.Succeeded);
        Assert.Contains("NotModelled.QueryDefMvfJoin", rightOut.Refused?.NotWritten ?? "");

        QueryDefinitionCompilation adoViewComp = QueryDefinitionCompiler.Compile(SqlBorrowOne, isAdoDdl: true);
        Assert.True(adoViewComp.Succeeded);
        SchemaOutcome adoViewOut = writer.CreateQueryDef(db.Workspace, new CreateQueryDefRequest("vBadMvf", adoViewComp.Family, adoViewComp.Rows!, IsAdoDdl: true), ts, ts, out _);
        Assert.False(adoViewOut.Succeeded);
        Assert.Contains("NotModelled.QueryDefMvfJoin", adoViewOut.Refused?.NotWritten ?? "");

        QueryDefinitionCompilation commaMvfComp = QueryDefinitionCompiler.Compile(SqlBorrowOne);
        Assert.True(commaMvfComp.Succeeded);
        List<QueryRow> commaMvfRows = [.. commaMvfComp.Rows!, new QueryRow(default, 0, QueryAttributes.Source, null, null, null, "Member", null, [0, 0, 0, 3])];
        SchemaOutcome commaMvfOut = writer.CreateQueryDef(db.Workspace, new CreateQueryDefRequest("qBadCommaMvf", commaMvfComp.Family, commaMvfRows), ts, ts, out _);
        Assert.False(commaMvfOut.Succeeded);
        Assert.Contains("NotModelled.QueryDefMvfJoin", commaMvfOut.Refused?.NotWritten ?? "");

        QueryDefinitionCompilation simpleSql = QueryDefinitionCompiler.Compile("SELECT BK_ID FROM Book");
        SchemaOutcome delQd = writer.DeleteQueryDef(db.Workspace, "qBorrowOne", out _, isAdoDdl: false);
        Assert.False(delQd.Succeeded);
        Assert.Contains("0x0C", delQd.Accepted.Detail ?? delQd.Refused?.NotWritten ?? "");

        SchemaOutcome renQd = writer.RenameQueryDef(db.Workspace, new RenameQueryDefRequest("qBorrowOne", "qBorrowOneRenamed", SchemaRoute.Dao), ts);
        Assert.False(renQd.Succeeded);
        Assert.Contains("0x0C", renQd.Refused?.NotWritten ?? "");

        SchemaOutcome updQd = writer.UpdateQueryDefSql(db.Workspace, new UpdateQueryDefSqlRequest("qBorrowOne", simpleSql.Family, simpleSql.Rows!), ts);
        Assert.False(updQd.Succeeded);
        Assert.Contains("0x0C", updQd.Accepted.Detail ?? updQd.Refused?.NotWritten ?? "");

        // Create a plain non-MVF query and verify UpdateQueryDefSql refuses rewriting it to an MVF JOIN.
        SchemaOutcome plainCreated = writer.CreateQueryDef(db.Workspace, new CreateQueryDefRequest("qPlain", simpleSql.Family, simpleSql.Rows!), ts, ts, out _);
        Assert.True(plainCreated.Succeeded, plainCreated.Refused?.NotWritten ?? plainCreated.Accepted.Detail);
        db.OnSchemaPublished(plainCreated.ExtentPages);
        writer = db.OpenSchemaWriter(out _)!;
        SchemaOutcome updPlainToMvf = writer.UpdateQueryDefSql(db.Workspace, new UpdateQueryDefSqlRequest("qPlain", commaMvfComp.Family, commaMvfComp.Rows!), ts);
        Assert.False(updPlainToMvf.Succeeded);
        Assert.Contains("NotModelled.QueryDefMvfJoin", updPlainToMvf.Refused?.NotWritten ?? "");
        Assert.Equal(MutationOpen.None, db.Workspace.FlushDeferredCatalogCommit(db.Cache).Open);
        db.OnSchemaPublished(Math.Max(db.PageCount, db.Cache.KnownExtentPages));
        writer = db.OpenSchemaWriter(out _)!;

        // Attachment .FileName join -> NotModelled.MvfJoinAttachment.
        SchemaOutcome addAtt = writer.AddField(
            db.Workspace,
            new AddFieldRequest("Borrow", new NewField("Doc", NewFieldType.Attachment), SchemaRoute.Dao),
            ts);
        Assert.True(addAtt.Succeeded, addAtt.Refused?.NotWritten ?? addAtt.Accepted.Detail);
        db.OnSchemaPublished(addAtt.ExtentPages);
        Assert.Equal(
            "NotModelled.MvfJoinAttachment",
            ExpectSelectFailure(db, "SELECT Book.Title, Borrow.BRW_ID FROM Book INNER JOIN Borrow ON Book.Title = Borrow.Doc.FileName ORDER BY Borrow.BRW_ID").NotModelled);
    }
}
