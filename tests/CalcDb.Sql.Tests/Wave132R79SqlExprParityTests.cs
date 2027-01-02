using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 132 parity tests backed by sealed ACE 16 records in <c>evidence/r-q79-ready-gate/</c>:
/// <list type="bullet">
/// <item><c>BUG-HRV-118</c> (<c>R-SQL-1</c>): derived-table and saved-query <c>Sum</c>/<c>Avg</c>/<c>Min</c>/<c>Max</c>
/// truth table plus grouped <c>DISTINCTROW</c> over a derived table or saved query
/// (<c>evidence/r-q79-ready-gate/derived-table-aggregates-truth-table</c>, <c>64115f5026.a1</c>).</item>
/// <item><c>R-EXPR-1</c>, <c>R-SQL-1</c>, <c>R-FMT-2</c>: <c>CStr(GUID)</c>, <c>WHERE U = {guid {...}}</c>, and SQL
/// <c>INSERT</c>/<c>UPDATE</c> invalid GUID text coercion
/// (<c>evidence/r-q79-ready-gate/guid-wrapper-and-sql-literal</c>, <c>a17424bd21.a1</c>).</item>
/// <item><c>R-CAT-1</c>, <c>R-SQL-3</c>: <c>QuerySql.Render</c> readback of <c>PARAMETERS p BigInt;</c> and
/// <c>PARAMETERS p DateTime2;</c> (<c>evidence/r-q79-ready-gate/querydef-bigint-dt2-sql-readback</c>, <c>121853796c.a1</c>).</item>
/// </list>
/// </summary>
public sealed class Wave132R79SqlExprParityTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    [Fact]
    public void BUG_HRV_118_Derived_table_and_saved_query_aggregates_and_distinctrow_match_64115f5026()
    {
        // evidence/r-q79-ready-gate/derived-table-aggregates-truth-table (64115f5026.a1 calls 7-31).
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute(
            "CREATE TABLE T (ID LONG, S SHORT, B BYTE, R SINGLE, D DOUBLE, C CURRENCY, Dt DATETIME, Tx TEXT(20))",
            db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute(
            "INSERT INTO T VALUES (1, 10, 2, 1.5, 2.5, 100.25, #2026-01-10#, 'alpha')",
            db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute(
            "INSERT INTO T VALUES (2, 20, 4, 2.5, 3.5, Null, #2026-06-20#, 'beta')",
            db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute(
            "INSERT INTO T VALUES (Null, Null, Null, Null, Null, 50.25, Null, 'alpha')",
            db, options: 128).Succeeded);

        SaveQuery(db, "QSub", "SELECT ID, S, B, R, D, C, Dt, Tx FROM T");

        string[] all16Queries =
        [
            "SELECT Sum(sub.C) AS SumC, Avg(sub.C) AS AvgC, Min(sub.C) AS MinC, Max(sub.C) AS MaxC, " +
            "Sum(sub.ID) AS SumID, Sum(sub.S) AS SumS, Sum(sub.B) AS SumB, Avg(sub.ID) AS AvgID, " +
            "Min(sub.ID) AS MinID, Max(sub.ID) AS MaxID, Sum(sub.R) AS SumR, Sum(sub.D) AS SumD, " +
            "Min(sub.Dt) AS MinDt, Max(sub.Dt) AS MaxDt, Min(sub.Tx) AS MinTx, Max(sub.Tx) AS MaxTx " +
            "FROM (SELECT ID, S, B, R, D, C, Dt, Tx FROM T) AS sub",

            "SELECT Sum(QSub.C) AS SumC, Avg(QSub.C) AS AvgC, Min(QSub.C) AS MinC, Max(QSub.C) AS MaxC, " +
            "Sum(QSub.ID) AS SumID, Sum(QSub.S) AS SumS, Sum(QSub.B) AS SumB, Avg(QSub.ID) AS AvgID, " +
            "Min(QSub.ID) AS MinID, Max(QSub.ID) AS MaxID, Sum(QSub.R) AS SumR, Sum(QSub.D) AS SumD, " +
            "Min(QSub.Dt) AS MinDt, Max(QSub.Dt) AS MaxDt, Min(QSub.Tx) AS MinTx, Max(QSub.Tx) AS MaxTx " +
            "FROM QSub",

            "SELECT Sum(T.C) AS SumC, Avg(T.C) AS AvgC, Min(T.C) AS MinC, Max(T.C) AS MaxC, " +
            "Sum(T.ID) AS SumID, Sum(T.S) AS SumS, Sum(T.B) AS SumB, Avg(T.ID) AS AvgID, " +
            "Min(T.ID) AS MinID, Max(T.ID) AS MaxID, Sum(T.R) AS SumR, Sum(T.D) AS SumD, " +
            "Min(T.Dt) AS MinDt, Max(T.Dt) AS MaxDt, Min(T.Tx) AS MinTx, Max(T.Tx) AS MaxTx " +
            "FROM T",
        ];

        int[] expectedTypes = [5, 5, 5, 5, 7, 7, 7, 7, 4, 4, 7, 7, 8, 8, 10, 10];
        int[] expectedSizes = [8, 8, 8, 8, 8, 8, 8, 8, 4, 4, 8, 8, 8, 8, 0, 0];

        foreach (string sql in all16Queries)
        {
            List<Cell[]> rows = ReadAllRows(db, sql, out IReadOnlyList<ResultColumn> cols);
            Assert.Single(rows);
            Assert.Equal(16, cols.Count);
            Assert.Equal(expectedTypes, cols.Select(static c => c.FieldType!.Value).ToArray());
            Assert.Equal(expectedSizes, cols.Select(static c => c.Size!.Value).ToArray());

            Cell[] r = rows[0];
            Assert.Equal((VarType.Currency, 1505000L), (r[0].Vt, r[0].Cy));
            Assert.Equal((VarType.Currency, 752500L), (r[1].Vt, r[1].Cy));
            Assert.Equal((VarType.Currency, 502500L), (r[2].Vt, r[2].Cy));
            Assert.Equal((VarType.Currency, 1002500L), (r[3].Vt, r[3].Cy));
            Assert.Equal((VarType.R8, 3.0), (r[4].Vt, r[4].R8));
            Assert.Equal((VarType.R8, 30.0), (r[5].Vt, r[5].R8));
            Assert.Equal((VarType.R8, 6.0), (r[6].Vt, r[6].R8));
            Assert.Equal((VarType.R8, 1.5), (r[7].Vt, r[7].R8));
            Assert.Equal((VarType.I4, 1), (r[8].Vt, r[8].I4));
            Assert.Equal((VarType.I4, 2), (r[9].Vt, r[9].I4));
            Assert.Equal((VarType.R8, 4.0), (r[10].Vt, r[10].R8));
            Assert.Equal((VarType.R8, 6.0), (r[11].Vt, r[11].R8));
            Assert.Equal((VarType.Date, 46032.0), (r[12].Vt, r[12].Date));
            Assert.Equal((VarType.Date, 46193.0), (r[13].Vt, r[13].Date));
            Assert.Equal((VarType.Bstr, "alpha"), (r[14].Vt, r[14].Text));
            Assert.Equal((VarType.Bstr, "beta"), (r[15].Vt, r[15].Text));
        }

        // Calls 25 & 29: SELECT DISTINCTROW sub.Tx, Sum(sub.C) AS SumC ... GROUP BY ... ORDER BY ...
        string[] distinctRowQueries =
        [
            "SELECT DISTINCTROW sub.Tx, Sum(sub.C) AS SumC FROM (SELECT Tx, C FROM T) AS sub GROUP BY sub.Tx ORDER BY sub.Tx",
            "SELECT DISTINCTROW QSub.Tx, Sum(QSub.C) AS SumC FROM QSub GROUP BY QSub.Tx ORDER BY QSub.Tx",
        ];

        foreach (string sql in distinctRowQueries)
        {
            List<Cell[]> rows = ReadAllRows(db, sql, out IReadOnlyList<ResultColumn> cols);
            Assert.Equal(2, rows.Count);
            Assert.Equal(["Tx", "SumC"], cols.Select(static c => c.Name).ToArray());
            Assert.Equal([10, 5], cols.Select(static c => c.FieldType!.Value).ToArray());
            Assert.Equal([20, 8], cols.Select(static c => c.Size!.Value).ToArray());

            Assert.Equal((VarType.Bstr, "alpha"), (rows[0][0].Vt, rows[0][0].Text));
            Assert.Equal((VarType.Currency, 1505000L), (rows[0][1].Vt, rows[0][1].Cy));
            Assert.Equal((VarType.Bstr, "beta"), (rows[1][0].Vt, rows[1][0].Text));
            Assert.Equal(VarType.Null, rows[1][1].Vt);
        }

        // evidence/r-q126-order-agg-union/agg-mixed-and-edge-types-{accdb,mdb} (a50, a51):
        // Derived-table aggregates over Single/DateTime/computed-Currency columns bind with ACE's uniform type matrix.
        foreach ((string sql, int expectedType) in new (string, int)[]
        {
            ("SELECT Avg(sub.S) AS a FROM (SELECT S FROM T) AS sub", 7),
            ("SELECT Sum(sub.Dt) AS a FROM (SELECT Dt FROM T) AS sub", 7),
            ("SELECT Min(sub.S) AS a FROM (SELECT S FROM T) AS sub", 3),
            ("SELECT Sum(sub.C2) AS a FROM (SELECT C + 0 AS C2 FROM T) AS sub", 5),
        })
        {
            using BoundSelect? aggPlan = BoundSelect.Prepare(sql, db, out SqlFailure? aggFail);
            Assert.Null(aggFail);
            Assert.Equal(expectedType, aggPlan!.Columns[0].FieldType);
        }

        using BoundSelect? groupedBase = BoundSelect.Prepare("SELECT DISTINCTROW Tx, Sum(C) AS SumC FROM T GROUP BY Tx", db, out SqlFailure? gbFail);
        Assert.Null(gbFail);
        using SelectCursor? gbCur = SelectCursor.Open(groupedBase!, db, ResultKind.Snapshot, null, out SqlFailure? gbOpen);
        Assert.Null(gbCur);
        Assert.Equal("NotModelled.DistinctRow", gbOpen?.NotModelled);
    }

    [Fact]
    public void Guid_cstr_where_literal_and_invalid_sql_coercion_match_a17424bd21()
    {
        // evidence/r-q79-ready-gate/guid-wrapper-and-sql-literal (a17424bd21.a1 calls 7-33, 64-65).
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE G (ID LONG CONSTRAINT PK_G PRIMARY KEY, U GUID)", db, options: 128).Succeeded);

        ActionOutcome ins10 = ActionExecutor.Execute(
            "INSERT INTO G (ID, U) VALUES (10, {guid {11111111-0000-0000-0000-000000000001}})",
            db, options: 128);
        Assert.True(ins10.Succeeded, ins10.Failure?.ToString());
        Assert.Equal(1, ins10.RecordsAffected);

        // Call 10: SELECT ID, U, CStr(U) AS S FROM G WHERE U = {guid {11111111-0000-0000-0000-000000000001}}
        List<Cell[]> filtered = ReadAllRows(
            db,
            "SELECT ID, U, CStr(U) AS S FROM G WHERE U = {guid {11111111-0000-0000-0000-000000000001}}",
            out IReadOnlyList<ResultColumn> fCols);
        Assert.Single(filtered);
        Assert.Equal(["ID", "U", "S"], fCols.Select(static c => c.Name).ToArray());
        Assert.Equal([4, 15, 10], fCols.Select(static c => c.FieldType!.Value).ToArray());
        Assert.Equal([4, 16, null], fCols.Select(static c => c.Size).ToArray());
        Assert.Equal(ColumnOrigin.Expression, fCols[2].Origin);
        Assert.Equal(10, filtered[0][0].I4);
        Assert.Equal("{guid {11111111-0000-0000-0000-000000000001}}", filtered[0][1].Text);
        Assert.Equal("{11111111-0000-0000-0000-000000000001}", filtered[0][2].Text);

        // Calls 14, 19, 24, 29: invalid GUID strings in SQL INSERT/UPDATE silently store Guid.Empty
        // both with (128) and without (0) dbFailOnError.
        ActionOutcome ins11 = ActionExecutor.Execute("INSERT INTO G (ID, U) VALUES (11, 'not-a-guid')", db, options: 128);
        Assert.True(ins11.Succeeded, ins11.Failure?.ToString());
        Assert.Equal(1, ins11.RecordsAffected);

        ActionOutcome ins12 = ActionExecutor.Execute("INSERT INTO G (ID, U) VALUES (12, 'not-a-guid')", db, options: 0);
        Assert.True(ins12.Succeeded, ins12.Failure?.ToString());
        Assert.Equal(1, ins12.RecordsAffected);

        ActionOutcome upd10FailOnErr = ActionExecutor.Execute("UPDATE G SET U = 'bad' WHERE ID = 10", db, options: 128);
        Assert.True(upd10FailOnErr.Succeeded, upd10FailOnErr.Failure?.ToString());
        Assert.Equal(1, upd10FailOnErr.RecordsAffected);

        ActionOutcome upd10Plain = ActionExecutor.Execute("UPDATE G SET U = 'bad' WHERE ID = 10", db, options: 0);
        Assert.True(upd10Plain.Succeeded, upd10Plain.Failure?.ToString());
        Assert.Equal(1, upd10Plain.RecordsAffected);

        // Call 64: SELECT ID, U, CStr(U) AS S FROM G ORDER BY ID
        List<Cell[]> allRows = ReadAllRows(db, "SELECT ID, U, CStr(U) AS S FROM G ORDER BY ID", out _);
        Assert.Equal(3, allRows.Count);
        foreach ((Cell[] row, int expectedId) in allRows.Zip([10, 11, 12]))
        {
            Assert.Equal(expectedId, row[0].I4);
            Assert.Equal("{guid {00000000-0000-0000-0000-000000000000}}", row[1].Text);
            Assert.Equal("{00000000-0000-0000-0000-000000000000}", row[2].Text);
        }

        // Unrecorded GUID expression operations stay refused as NotModelled.FieldType.
        AssertBindNotModelled(db, "SELECT U + 1 AS X FROM G", "NotModelled.FieldType");
        AssertBindNotModelled(db, "SELECT Len(U) AS L FROM G", "NotModelled.FieldType");
        AssertBindNotModelled(db, "SELECT ID FROM G WHERE U IS NULL", "NotModelled.FieldType");
    }

    [Fact]
    public void QuerySql_Render_emits_BigInt_and_DateTime2_parameters_matching_121853796c()
    {
        // evidence/r-q79-ready-gate/querydef-bigint-dt2-sql-readback (121853796c.a1 calls 10, 14, 37, 70):
        // 1. Replay ACE 16's own retained post-CreateQueryDef snapshot directly through QueryCatalog + QuerySql.Render.
        string recordPath = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q79-ready-gate",
            "querydef-bigint-dt2-sql-readback",
            "r-q79-ready-gate.querydef-bigint-dt2-sql-readback.121853796c.a1.json");
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(recordPath);
        Assert.NotNull(record.Capture);
        HandleEvent[] reads = [.. record.Capture.Events.OfType<HandleEvent>().Where(static e => e.Op == "read" && e.Bytes is { Length: > 0 })];
        Assert.True(reads.Length >= 2);
        byte[] aceAfterCreate = Convert.FromHexString(reads[1].Bytes!);

        using (var file = new MemoryDatabaseFile(aceAfterCreate, D.PageSize))
        {
            var cache = new PageCache(file, file.Incarnation, D.PageSize, 128);
            CatalogSnapshot? cat = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? catFail);
            Assert.Null(catFail);
            QueryCatalog? qc = QueryCatalog.Read(cache, D, cat!, file.PageCount, out string? qcFail);
            Assert.Null(qcFail);

            SavedQuery qBi = qc!.Queries.Single(static q => q.Name == "QBi");
            RenderedSql rBi = QuerySql.Render(qBi);
            Assert.Null(rBi.NotModelled);
            Assert.Equal("PARAMETERS p BigInt;\r\nSELECT ID, B, p AS pv\r\nFROM T\r\nWHERE B = p\r\nORDER BY ID;\r\n", rBi.Text);

            SavedQuery qDt = qc.Queries.Single(static q => q.Name == "QDt");
            RenderedSql rDt = QuerySql.Render(qDt);
            Assert.Null(rDt.NotModelled);
            Assert.Equal("PARAMETERS p DateTime2;\r\nSELECT ID, D, p AS pv\r\nFROM T\r\nWHERE D = p\r\nORDER BY ID;\r\n", rDt.Text);
        }

        // 2. Round-trip CreateQueryDef through CalcDb's own QueryDefinitionCompiler + SchemaWriter + QuerySql.Render.
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute(
            "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, B BIGINT, D DATETIME2)",
            db, options: 128).Succeeded);

        SaveQuery(db, "QBi", "PARAMETERS p BigInt; SELECT ID, B, p AS pv FROM T WHERE B = p ORDER BY ID;");
        SaveQuery(db, "QDt", "PARAMETERS p DateTime2; SELECT ID, D, p AS pv FROM T WHERE D = p ORDER BY ID;");

        CatalogSnapshot localCat = CatalogBootstrap.Open(db.Cache, D, db.PageCount, out CatalogFailure? localCatFail)!;
        Assert.Null(localCatFail);
        QueryCatalog localQc = QueryCatalog.Read(db.Cache, D, localCat, db.PageCount, out string? localQcFail)!;
        Assert.Null(localQcFail);

        RenderedSql localBi = QuerySql.Render(localQc.Queries.Single(static q => q.Name == "QBi"));
        Assert.Null(localBi.NotModelled);
        Assert.Equal("PARAMETERS p BigInt;\r\nSELECT ID, B, p AS pv\r\nFROM T\r\nWHERE B = p\r\nORDER BY ID;\r\n", localBi.Text);

        RenderedSql localDt = QuerySql.Render(localQc.Queries.Single(static q => q.Name == "QDt"));
        Assert.Null(localDt.NotModelled);
        Assert.Equal("PARAMETERS p DateTime2;\r\nSELECT ID, D, p AS pv\r\nFROM T\r\nWHERE D = p\r\nORDER BY ID;\r\n", localDt.Text);
    }

    private readonly record struct Cell(
        VarType Vt,
        int I4 = 0,
        double R8 = 0,
        long Cy = 0,
        double Date = 0,
        string? Text = null);

    private static void SaveQuery(WritableSqlFixture db, string name, string sql)
    {
        QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile(sql);
        Assert.True(compiled.Succeeded, $"{name}: {compiled.Failure}");
        SchemaWriter writer = db.OpenSchemaWriter(out _)!;
        SchemaOutcome outcome = writer.CreateQueryDef(
            db.Workspace,
            new CreateQueryDefRequest(name, compiled.Family, compiled.Rows!),
            0,
            0,
            out _);
        Assert.True(outcome.Succeeded, $"{name}: {outcome.Refused?.NotWritten ?? outcome.Accepted.Detail}");
        db.OnSchemaPublished(outcome.ExtentPages);
        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        }
    }

    private static List<Cell[]> ReadAllRows(ISqlDatabase db, string sql, out IReadOnlyList<ResultColumn> columns)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.True(bindFail is null, bindFail?.ToString());
        columns = [.. plan!.Columns];
        using SelectCursor? cursor = SelectCursor.Open(plan, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
        Assert.True(openFail is null, openFail?.ToString());
        Assert.NotNull(cursor);
        var rows = new List<Cell[]>();
        while (!cursor!.Eof)
        {
            var row = new Cell[columns.Count];
            for (int i = 0; i < columns.Count; i++)
            {
                Assert.True(cursor.Read(i, out NativeVariant v, out SqlFailure? readFail), readFail?.ToString());
                row[i] = (VarType)v.Vt switch
                {
                    VarType.I4 => new Cell(VarType.I4, I4: (int)v.Int64),
                    VarType.R8 => new Cell(VarType.R8, R8: v.Double),
                    VarType.Currency => new Cell(VarType.Currency, Cy: v.Int64),
                    VarType.Date => new Cell(VarType.Date, Date: v.Double),
                    VarType.Bstr => new Cell(VarType.Bstr, Text: new string(Bstrs.Chars(v.Pointer))),
                    _ => new Cell((VarType)v.Vt),
                };
            }
            rows.Add(row);
            cursor.MoveNext();
        }
        return rows;
    }

    private static void AssertBindNotModelled(ISqlDatabase db, string sql, string expectedTag)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? fail);
        Assert.Null(plan);
        Assert.Equal(expectedTag, fail?.NotModelled);
    }

    private static string RepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir, "evidence")) && File.Exists(Path.Combine(dir, "CalcDb.slnx")))
            {
                return dir;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new DirectoryNotFoundException("Repository root not found.");
    }
}
