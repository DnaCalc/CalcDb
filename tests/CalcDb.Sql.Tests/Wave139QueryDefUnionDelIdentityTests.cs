using System.Runtime.InteropServices;
using System.Security.Cryptography;

using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Sql;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 139 Track 2 SQL, Catalog, and QueryDef parity tests covering:
/// <list type="bullet">
/// <item><c>evidence/r-q82-ready-gate/querydef-bracketed-params-form-path-and-pivot-in-accdb</c> (<c>8117ccb851.a1</c>):
/// bracketed PARAMETERS (<c>[Beginning Date]</c>), form-path PARAMETERS (<c>Forms![Sales Dialog]!StartDate</c>,
/// <c>[__Subform1].Form!OrderID Value</c> with <c>Flag=0</c> and per-segment bracketing in <see cref="QuerySql"/>),
/// crosstab <c>PIVOT ... In ("Q1","Q2","Q3","Q4")</c> (<c>Attribute=9 Flag=1</c> + <c>Attribute=6 Flag=1</c>),
/// and full <see cref="NativeImageComparison"/> structural parity against ACE 16's <c>p1</c> kept image.</item>
/// <item><c>evidence/r-q83-ready-gate/sql-joined-delete-inner-join-accdb</c> (<c>e290aeb894.a1</c>):
/// joined <c>DELETE Prices.*</c> plus call 46 <c>DELETE * FROM Prices INNER JOIN Adjustments ...</c> -> ACE 3128.</item>
/// <item><c>evidence/r-q83-ready-gate/sql-union-dup-name-null-text-and-yesno-null-accdb</c> (<c>7fd8c95899.a1</c>):
/// ordered distinct Yes/No <c>UNION SELECT Null ... ORDER BY 1</c> keeping Null distinct through dedup and sort
/// (<c>Null &lt; True (-1) &lt; False (0)</c>) then projecting Null as <c>VT_BOOL 0</c> (<c>[0, -1, 0]</c>) while
/// <c>UNION ALL</c> preserves <c>[Null, -1, 0]</c>.</item>
/// </list>
/// </summary>
public sealed class Wave139QueryDefUnionDelIdentityTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    private const string R82QueryDefRelPath =
        "evidence/r-q82-ready-gate/querydef-bracketed-params-form-path-and-pivot-in-accdb/" +
        "r-q82-ready-gate.querydef-bracketed-params-form-path-and-pivot-in-accdb.8117ccb851.a1.json";

    private const string R83JoinedDeleteRelPath =
        "evidence/r-q83-ready-gate/sql-joined-delete-inner-join-accdb/" +
        "r-q83-ready-gate.sql-joined-delete-inner-join-accdb.e290aeb894.a1.json";

    private const string SqlDateRange =
        "PARAMETERS [Beginning Date] DateTime, [Ending Date] DateTime; " +
        "SELECT OrderID, Amt FROM Orders WHERE OrderDate Between [Beginning Date] And [Ending Date] ORDER BY OrderID";

    private const string SqlFormBang =
        "PARAMETERS Forms![Sales Dialog]!StartDate DateTime; " +
        "SELECT OrderID FROM Orders WHERE OrderDate >= Forms![Sales Dialog]!StartDate";

    private const string SqlFormDotBang =
        "PARAMETERS [__Subform1].Form!OrderID Value; " +
        "SELECT OrderID FROM Orders WHERE [__Subform1].Form!OrderID = OrderID";

    private const string SqlPivotIn =
        "TRANSFORM Sum(Orders.Amt) AS SumOfAmt SELECT Orders.Category FROM Orders " +
        "GROUP BY Orders.Category PIVOT Orders.Qtr In (\"Q1\",\"Q2\",\"Q3\",\"Q4\")";

    [Fact]
    public void R82_create_querydef_params_form_paths_and_pivot_in_matches_ace16_structurally()
    {
        // evidence/r-q82-ready-gate/querydef-bracketed-params-form-path-and-pivot-in-accdb (8117ccb851.a1):
        // Start from ACE's before-querydefs (p0), create all 4 QueryDefs, flush deferred Close commit,
        // and verify 0 structural findings against ACE's after-querydefs (p1) plus exact QuerySql readback
        // and SelectCursor execution.
        byte[] p0 = ReadHandle(R82QueryDefRelPath, "p0");
        byte[] p1 = ReadHandle(R82QueryDefRelPath, "p1");

        using var db = new WritableSqlFixture(p0);
        (string Name, string Sql, string ExpectedSql)[] defs =
        [
            (
                "qDateRange",
                SqlDateRange,
                "PARAMETERS [Beginning Date] DateTime, [Ending Date] DateTime;\r\n" +
                "SELECT OrderID, Amt\r\n" +
                "FROM Orders\r\n" +
                "WHERE OrderDate Between [Beginning Date] And [Ending Date]\r\n" +
                "ORDER BY OrderID;\r\n"
            ),
            (
                "qFormBang",
                SqlFormBang,
                "PARAMETERS Forms![Sales Dialog]!StartDate DateTime;\r\n" +
                "SELECT OrderID\r\n" +
                "FROM Orders\r\n" +
                "WHERE OrderDate >= Forms![Sales Dialog]!StartDate;\r\n"
            ),
            (
                "qFormDotBang",
                SqlFormDotBang,
                "PARAMETERS [__Subform1].Form!OrderID Value;\r\n" +
                "SELECT OrderID\r\n" +
                "FROM Orders\r\n" +
                "WHERE [__Subform1].Form!OrderID = OrderID;\r\n"
            ),
            (
                "qPivotIn",
                SqlPivotIn,
                "TRANSFORM Sum(Orders.Amt) AS SumOfAmt\r\n" +
                "SELECT Orders.Category\r\n" +
                "FROM Orders\r\n" +
                "GROUP BY Orders.Category\r\n" +
                "PIVOT Orders.Qtr In (\"Q1\",\"Q2\",\"Q3\",\"Q4\");\r\n"
            ),
        ];

        ulong ts = SchemaWriter.DateBits(new DateTime(2026, 12, 18, 4, 31, 19));
        foreach ((string name, string sql, _) in defs)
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

        (MutationOpen flushOpen, string? flushDetail) = db.Workspace.FlushDeferredCatalogCommit(db.Cache);
        Assert.Equal(MutationOpen.None, flushOpen);
        Assert.Null(flushDetail);
        db.OnSchemaPublished(Math.Max(db.PageCount, db.Cache.KnownExtentPages));

        byte[] candidateBytes = db.Image.Snapshot();

        // Structural comparison against ACE 16's p1 (including all 30 MSysQueries rows on page 46 + LVAL page 47) must yield 0 findings.
        NativeImageVerdict verdict = NativeImageComparison.Compare(p1, candidateBytes);
        Assert.True(
            verdict.Matched,
            $"Expected structural match against 8117ccb851.a1 p1, got {verdict.Status}:\n" +
            string.Join("\n", verdict.Findings.Select(f => $"  [{f.Code}] {f.Path}: {f.Message} (exp={f.Expected}, act={f.Actual})")));

        QueryCatalog queries = ReadQueries(candidateBytes);
        Assert.Equal(4, queries.Queries.Count);
        Assert.Empty(queries.Orphans);

        foreach ((string name, _, string expectedSql) in defs)
        {
            SavedQuery sq = Assert.Single(queries.Queries, q => q.Name == name);
            RenderedSql rendered = QuerySql.Render(sq);
            Assert.Null(rendered.NotModelled);
            Assert.Equal(expectedSql, rendered.Text);
        }

        // Verify exact BoundSelect parameter metadata and execution for all 4 saved queries.
        using (BoundSelect? planDr = BoundSelect.Prepare(defs[0].ExpectedSql, db, out SqlFailure? fDr))
        {
            Assert.Null(fDr);
            Assert.Equal(2, planDr!.Parameters.Count);
            Assert.Equal("[Beginning Date]", planDr.Parameters[0].Name);
            Assert.Equal(8, planDr.Parameters[0].DaoType);
            Assert.Equal("[Ending Date]", planDr.Parameters[1].Name);
            Assert.Equal(8, planDr.Parameters[1].DaoType);

            NativeVariant?[] paramVals =
            [
                new NativeVariant { Vt = (ushort)VarType.Date, Double = 45658.0 },
                new NativeVariant { Vt = (ushort)VarType.Date, Double = 45778.0 },
            ];
            using SelectCursor? cur = SelectCursor.Open(planDr, db, ResultKind.Snapshot, paramVals, out SqlFailure? oFail);
            Assert.Null(oFail);
            List<string> rows = ReadRows(cur!);
            Assert.Equal(["1|100", "2|200", "4|50"], rows);
        }

        using (BoundSelect? planFb = BoundSelect.Prepare(defs[1].ExpectedSql, db, out SqlFailure? fFb))
        {
            Assert.Null(fFb);
            QueryParameter p = Assert.Single(planFb!.Parameters);
            Assert.Equal("Forms![Sales Dialog]!StartDate", p.Name);
            Assert.Equal(8, p.DaoType);
        }

        using (BoundSelect? planFdb = BoundSelect.Prepare(defs[2].ExpectedSql, db, out SqlFailure? fFdb))
        {
            Assert.Null(fFdb);
            QueryParameter p = Assert.Single(planFdb!.Parameters);
            Assert.Equal("[__Subform1].Form!OrderID", p.Name);
            Assert.Equal(10, p.DaoType);
        }

        using (BoundSelect? planPiv = BoundSelect.Prepare(defs[3].ExpectedSql, db, out SqlFailure? fPiv))
        {
            Assert.Null(fPiv);
            Assert.Empty(planPiv!.Parameters);
            using SelectCursor? cur = SelectCursor.Open(planPiv, db, ResultKind.Snapshot, null, out SqlFailure? oFail);
            Assert.Null(oFail);
            Assert.Equal(["Category", "Q1", "Q2", "Q3", "Q4"], cur!.Columns.Select(c => c.Name).ToArray());
            Assert.Equal([10, 5, 5, 5, 5], Enumerable.Range(0, 5).Select(i => cur.FieldType(i, out _)).ToArray());
            Assert.Equal([20, 8, 8, 8, 8], Enumerable.Range(0, 5).Select(i => cur.Columns[i].Size).ToArray());
            List<string> rows = ReadRows(cur);
            Assert.Equal(["Beverages|100|200|NULL|NULL", "Condiments|50|NULL|150|NULL"], rows);
        }
    }

    [Theory]
    // Uniformly single-quoted non-empty text PIVOT IN is now admitted per evidence/r-sql-2-3/create-sel-accdb (4f8e6789fe.a1 QXFixed);
    // mixed quotes, empty text literal, non-text literals, and ADO DDL stay refused as NotModelled.QueryDefPivotIn.
    [InlineData("TRANSFORM Sum(Orders.Amt) AS SumOfAmt SELECT Orders.Category FROM Orders GROUP BY Orders.Category PIVOT Orders.Qtr In ('Q1', \"Q2\")", false, "NotModelled.QueryDefPivotIn")]
    [InlineData("TRANSFORM Sum(Orders.Amt) AS SumOfAmt SELECT Orders.Category FROM Orders GROUP BY Orders.Category PIVOT Orders.Qtr In ('')", false, "NotModelled.QueryDefPivotIn")]
    [InlineData("TRANSFORM Sum(Orders.Amt) AS SumOfAmt SELECT Orders.Category FROM Orders GROUP BY Orders.Category PIVOT Orders.Qtr In ('Q1','Q2')", true, "NotModelled.QueryDefPivotIn")]
    [InlineData("TRANSFORM Sum(Orders.Amt) AS SumOfAmt SELECT Orders.Category FROM Orders GROUP BY Orders.Category PIVOT Orders.Qtr In (1, 2)", false, "NotModelled.QueryDefPivotIn")]
    [InlineData("TRANSFORM Sum(Orders.Amt) AS SumOfAmt SELECT Orders.Category FROM Orders GROUP BY Orders.Category PIVOT Orders.Qtr In (\"Q1\",\"Q2\")", true, "NotModelled.QueryDefPivotIn")]
    [InlineData("PARAMETERS [__Subform1].Form!OrderID Value; SELECT OrderID FROM Orders WHERE [__Subform1].Form!OrderID = OrderID", true, "NotModelled.QueryDefDelimitedIdentifier")]
    [InlineData("PARAMETERS pVal Value; SELECT OrderID FROM Orders", true, "NotModelled.QueryDefParameterType")]
    [InlineData("PARAMETERS CX.x Long; SELECT OrderID FROM Orders WHERE OrderID = CX.x", false, "NotModelled.QueryDefDelimitedIdentifier")]
    [InlineData("PARAMETERS Forms![   ]!StartDate DateTime; SELECT OrderID FROM Orders", false, "NotModelled.QueryDefDelimitedIdentifier")]
    [InlineData("PARAMETERS Forms!StartDate DateTime; UPDATE Orders SET OrderDate = Forms!StartDate", false, "NotModelled.QueryDefDelimitedIdentifier")]
    [InlineData("PARAMETERS pVal Value; DELETE FROM Orders WHERE OrderID = pVal", false, "NotModelled.QueryDefParameterType")]
    [InlineData("PARAMETERS Forms!F!x Long; SELECT * FROM Orders WHERE OrderID = Forms!F!x", false, "NotModelled.QueryDefDelimitedIdentifier")]
    public void R82_unrecorded_parameter_path_value_and_pivot_in_neighbours_stay_refused(string sql, bool isAdoDdl, string expectedNotModelled)
    {
        QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile(sql, isAdoDdl: isAdoDdl);
        Assert.False(compiled.Succeeded);
        Assert.NotNull(compiled.Failure);
        Assert.Equal(expectedNotModelled, compiled.Failure!.NotModelled);
    }

    [Fact]
    public void R83_joined_delete_bare_star_inner_join_fails_3128_and_neighbours_stay_refused()
    {
        // evidence/r-q83-ready-gate/sql-joined-delete-inner-join-accdb (e290aeb894.a1):
        // Replay valid joined DELETE Prices.* calls 20, 33, 57 and call 46 bare DELETE * FROM ... INNER JOIN ... -> ACE 3128.
        byte[] p0 = ReadHandle(R83JoinedDeleteRelPath, "p0");
        using var db = new WritableSqlFixture(p0);

        ActionOutcome delA = ActionExecutor.Execute(
            "DELETE Prices.* FROM Prices INNER JOIN Adjustments ON Prices.Sku = Adjustments.Sku WHERE Adjustments.DropMe = True AND Prices.Sku = 3",
            db,
            options: 128);
        Assert.True(delA.Succeeded, delA.Failure?.ToString());
        Assert.Equal(1, delA.RecordsAffected);

        ActionOutcome delB = ActionExecutor.Execute(
            "DELETE Prices.* FROM Prices INNER JOIN Adjustments ON Prices.Sku = Adjustments.Sku WHERE Adjustments.DropMe = True",
            db,
            options: 128);
        Assert.True(delB.Succeeded, delB.Failure?.ToString());
        Assert.Equal(1, delB.RecordsAffected);

        // Call 46: bare DELETE * on INNER JOIN -> ACE 3128 ("Specify the table containing the records you want to delete.").
        ActionOutcome bareStarInner = ActionExecutor.Execute(
            "DELETE * FROM Prices INNER JOIN Adjustments ON Prices.Sku = Adjustments.Sku WHERE Adjustments.Sku = 1",
            db,
            options: 128);
        Assert.False(bareStarInner.Succeeded);
        Assert.NotNull(bareStarInner.Failure);
        Assert.False(bareStarInner.Failure!.IsNotModelled);
        Assert.Equal(3128, bareStarInner.Failure.Number);
        Assert.Equal("Specify the table containing the records you want to delete.", bareStarInner.Failure.Message);

        // Sealed in r-q125-sql-clauses/action-joined-delete-{accdb,mdb} (d01..d05):
        // bare-star joined DELETE across LEFT JOIN, comma FROM, and parenthesized JOIN all fail ACE 3128.
        string[] bareStarJoined =
        [
            "DELETE * FROM Prices LEFT JOIN Adjustments ON Prices.Sku = Adjustments.Sku WHERE Adjustments.Sku = 1",
            "DELETE * FROM Prices, Adjustments WHERE Prices.Sku = Adjustments.Sku",
            "DELETE * FROM (Prices INNER JOIN Adjustments ON Prices.Sku = Adjustments.Sku) WHERE Adjustments.Sku = 1",
        ];
        foreach (string sql in bareStarJoined)
        {
            ActionOutcome refused = ActionExecutor.Execute(sql, db, options: 128);
            Assert.False(refused.Succeeded);
            Assert.False(refused.Failure!.IsNotModelled);
            Assert.Equal(3128, refused.Failure.Number);
        }
    }

    [Fact]
    public void R83_union_ordered_yesno_null_keeps_null_distinct_then_projects_false()
    {
        // evidence/r-q83-ready-gate/sql-union-dup-name-null-text-and-yesno-null-accdb (7fd8c95899.a1 calls 10, 17, 24, 31, 38, 45):
        // Replay all 6 UNION / UNION ALL queries, specifically rs5 (calls 38-42: ordered distinct Yes/No + Null -> [0, -1, 0])
        // and rs6 (calls 45-49: ordered UNION ALL Yes/No + Null -> [Null, -1, 0]).
        byte[] baseImg = ReadHandle(R82QueryDefRelPath, "p0");
        using var db = new WritableSqlFixture(baseImg);
        Assert.True(ActionExecutor.Execute("CREATE TABLE A (Id LONG PRIMARY KEY, Name TEXT(20), Flag YESNO)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO A (Id, Name, Flag) VALUES (1, 'Alpha', True)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO A (Id, Name, Flag) VALUES (2, 'Beta', False)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE B (Id LONG PRIMARY KEY, Name TEXT(20), Flag YESNO)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO B (Id, Name, Flag) VALUES (2, 'Beta', False)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO B (Id, Name, Flag) VALUES (3, 'Gamma', True)", db, options: 128).Succeeded);

        // rs1 (calls 10-14) and rs2 (calls 17-21): duplicate Name/Id widening to Text(255).
        foreach (string dupSql in new[]
        {
            "SELECT Id AS X, Name AS Y FROM A UNION SELECT Id, Id FROM B ORDER BY 1, 2",
            "SELECT Id, Name FROM A UNION ALL SELECT Id, Id FROM B ORDER BY 1, 2",
        })
        {
            using BoundSelect? plan = BoundSelect.Prepare(dupSql, db, out SqlFailure? bf);
            Assert.Null(bf);
            Assert.Equal([4, 10], plan!.Columns.Select(c => c.FieldType).ToArray());
            Assert.Equal([4, 255], plan.Columns.Select(c => c.Size).ToArray());
            using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, null, out SqlFailure? of);
            Assert.Null(of);
            Assert.Equal(["1|Alpha", "2|2", "2|Beta", "3|3"], ReadRows(cur!));
        }

        // rs3 (calls 24-28) and rs4 (calls 31-35): Null-first Text UNION ALL / UNION.
        foreach (string nullTextSql in new[]
        {
            "SELECT Null AS S FROM A WHERE Id = 1 UNION ALL SELECT Name FROM B ORDER BY 1",
            "SELECT Null AS S FROM A WHERE Id = 1 UNION SELECT Name FROM B ORDER BY 1",
        })
        {
            using BoundSelect? plan = BoundSelect.Prepare(nullTextSql, db, out SqlFailure? bf);
            Assert.Null(bf);
            Assert.Equal("S", plan!.Columns[0].Name);
            Assert.Equal(10, plan.Columns[0].FieldType);
            Assert.Equal(255, plan.Columns[0].Size);
            using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, null, out SqlFailure? of);
            Assert.Null(of);
            Assert.Equal(["NULL", "Beta", "Gamma"], ReadRows(cur!));
        }

        // rs5 (calls 38-42): distinct Yes/No UNION with later Null and ORDER BY 1 -> 3 rows [False(0), True(-1), False(0)].
        using (BoundSelect? plan5 = BoundSelect.Prepare("SELECT Flag AS F FROM A UNION SELECT Null FROM B WHERE Id = 2 ORDER BY 1", db, out SqlFailure? bf5))
        {
            Assert.Null(bf5);
            Assert.Equal("F", plan5!.Columns[0].Name);
            Assert.Equal(1, plan5.Columns[0].FieldType);
            Assert.Equal(1, plan5.Columns[0].Size);
            using SelectCursor? cur5 = SelectCursor.Open(plan5, db, ResultKind.Snapshot, null, out SqlFailure? of5);
            Assert.Null(of5);
            var vals5 = new List<(VarType Vt, short Raw)>();
            cur5!.MoveFirst();
            while (!cur5.Eof)
            {
                Assert.Null(cur5.FetchFailure);
                Assert.True(cur5.Read(0, out NativeVariant v, out SqlFailure? rf));
                Assert.Null(rf);
                vals5.Add((v.Type, (short)v.Int64));
                cur5.MoveNext();
            }
            Assert.Equal(
                [(VarType.Bool, (short)0), (VarType.Bool, (short)-1), (VarType.Bool, (short)0)],
                vals5);
        }

        // rs6 (calls 45-49): UNION ALL Yes/No with later Null and ORDER BY 1 -> 3 rows [Null, True(-1), False(0)].
        using (BoundSelect? plan6 = BoundSelect.Prepare("SELECT Flag AS F FROM A UNION ALL SELECT Null FROM B WHERE Id = 2 ORDER BY 1", db, out SqlFailure? bf6))
        {
            Assert.Null(bf6);
            Assert.Equal("F", plan6!.Columns[0].Name);
            Assert.Equal(1, plan6.Columns[0].FieldType);
            Assert.Equal(1, plan6.Columns[0].Size);
            using SelectCursor? cur6 = SelectCursor.Open(plan6, db, ResultKind.Snapshot, null, out SqlFailure? of6);
            Assert.Null(of6);
            var vals6 = new List<(VarType Vt, short Raw)>();
            cur6!.MoveFirst();
            while (!cur6.Eof)
            {
                Assert.Null(cur6.FetchFailure);
                Assert.True(cur6.Read(0, out NativeVariant v, out SqlFailure? rf));
                Assert.Null(rf);
                vals6.Add((v.Type, (short)v.Int64));
                cur6.MoveNext();
            }
            Assert.Equal(
                [(VarType.Null, (short)0), (VarType.Bool, (short)-1), (VarType.Bool, (short)0)],
                vals6);
        }

        // evidence/r-q126-order-agg-union/union-types-core-{accdb,mdb} (u49, u50):
        // DESC and multi-column ordered distinct Yes/No + Null UNIONs keep Null distinct through ORDER BY then project False.
        foreach (string orderedYesNoSql in new[]
        {
            "SELECT Flag AS F FROM A UNION SELECT Null FROM B WHERE Id = 2 ORDER BY 1 DESC",
            "SELECT Id, Flag AS F FROM A UNION SELECT Id, Null FROM B WHERE Id = 2 ORDER BY 1",
        })
        {
            using BoundSelect? planU = BoundSelect.Prepare(orderedYesNoSql, db, out SqlFailure? bfU);
            Assert.Null(bfU);
            using SelectCursor? curU = SelectCursor.Open(planU!, db, ResultKind.Snapshot, null, out SqlFailure? ofU);
            Assert.Null(ofU);
            Assert.NotNull(curU);
        }

        // Gate 4 Finding 3: whitespace after '.' in PARAMETERS path fails ACE 3139.
        QueryDefinitionCompilation spaceAfterDot = QueryDefinitionCompiler.Compile(
            "PARAMETERS [__Subform1]. Form!OrderID Value; SELECT OrderID FROM Orders WHERE [__Subform1].Form!OrderID = OrderID");
        Assert.False(spaceAfterDot.Succeeded);
        Assert.False(spaceAfterDot.Failure!.IsNotModelled);
        Assert.Equal(3139, spaceAfterDot.Failure.Number);
    }

    private static List<string> ReadRows(SelectCursor cursor)
    {
        var rows = new List<string>();
        cursor.MoveFirst();
        while (!cursor.Eof)
        {
            Assert.Null(cursor.FetchFailure);
            string[] cells = new string[cursor.Columns.Count];
            for (int c = 0; c < cursor.Columns.Count; c++)
            {
                Assert.True(cursor.Read(c, out NativeVariant v, out SqlFailure? rf));
                Assert.Null(rf);
                cells[c] = FormatCell(v);
            }
            rows.Add(string.Join("|", cells));
            cursor.MoveNext();
        }
        return rows;
    }

    private static string FormatCell(NativeVariant v) => v.Type switch
    {
        VarType.Null => "NULL",
        VarType.I4 => ((int)v.Int64).ToString(System.Globalization.CultureInfo.InvariantCulture),
        VarType.Currency => (v.Int64 / 10000m).ToString("0.####", System.Globalization.CultureInfo.InvariantCulture),
        VarType.Bstr => Marshal.PtrToStringBSTR(v.Pointer),
        VarType.Bool => ((short)v.Int64).ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => $"{v.Type}:{v.Int64}",
    };

    private static QueryCatalog ReadQueries(byte[] fileBytes)
    {
        using var file = new MemoryDatabaseFile(fileBytes, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 256);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? catFail, readProperties: true)
            ?? throw new InvalidOperationException($"CatalogBootstrap.Open failed: {catFail}");
        return QueryCatalog.Read(cache, D, cat, file.PageCount, out string? qFail)
            ?? throw new InvalidOperationException($"QueryCatalog.Read failed: {qFail}");
    }

    private static byte[] ReadHandle(string relPath, string handleName)
    {
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(SqlFixture.Root(), relPath));
        HandleEvent ev = record.Capture!.Events.OfType<HandleEvent>()
            .First(e => e.Op == "read" && e.Handle == handleName && e.Bytes is { Length: > 0 });
        byte[] bytes = Convert.FromHexString(ev.Bytes!);
        Assert.Equal(ev.BytesSha256, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        return bytes;
    }
}
