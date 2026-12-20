using System.Globalization;

using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 152 Track 1 SQL &amp; QueryDef parity tests covering:
/// <list type="bullet">
/// <item><c>evidence/r-sql-2-3/pivot-headings</c> (<c>68d1c68c44.a1</c> calls 5..74):
/// full replay of all 9 crosstab queries including call 53 <c>PIVOT PN IN (1, '2', 3.0)</c> over Long column
/// <c>PN</c> coercing integer text literal <c>'2'</c> to Long <c>2</c> while keeping heading <c>"2"</c>.</item>
/// <item><c>evidence/r-sql-2-3/create-sel-accdb</c> (<c>4f8e6789fe.a1</c> calls 83..91; sealed output artifact
/// <c>r-sql-2-3-sel-accdb.accdb</c>): exact <c>MSysQueries</c> row-for-row compilation, persistence, SQL readback,
/// and execution of <c>QXtab</c> (<c>PARAMETERS pMin Long; TRANSFORM ...</c>) and <c>QXFixed</c>
/// (<c>TRANSFORM ... PIVOT Piv IN ('b', 'a', 'zz')</c>).</item>
/// <item><c>evidence/r-q-expr-sql/sub-corr-shapes</c> (<c>e9e8b6b82d.a1</c> calls 7..77):
/// all 7 correlated queries including call 51 (<c>EXISTS (SELECT TOP 1 ...)</c> -> <c>[1]</c>, decided by
/// <c>evidence/r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb</c>).</item>
/// <item><c>evidence/r-sql-1/union-types</c> (<c>319d8d2279.a1</c>) and <c>evidence/r-sql-1/union-types-mdb</c>
/// (<c>63df53cfcd.a1</c>): Text UNION <c>Field.Size = 255</c> for stored Text+Text arms (<c>ut5</c> bind metadata
/// and <c>r-sql-1/union-binding</c> <c>ub6</c>/<c>ub7</c>/<c>ub8</c>), all decidable UNION arms across ACCDB and
/// Jet 4 MDB, including 19-row <c>ut5</c> and 32-row Memo <c>ut6</c> exact ACE 16 representative spellings.</item>
/// </list>
/// </summary>
public sealed class Wave152SqlPivotQueryDefTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string Sql23SelAccdbSha = "5d31b97ff489f35a6ad7ed5ffe8265894faeb8f5d3eed2c2d1840bd8ee0bbc34";
    private const string QExprSqlMainSha = "bd6c4e90988859170c0750bd1982c30a7ea8e484c1fbc81478c25ffcf7198f5a";
    private const string Sql1AccdbMainSha = "994665d7ae99924b0265535182f532d2f9ebfeb67690b4fa241efcc539f28c65";
    private const string Sql1MdbMainSha = "64d22d8d6148f353a24a7bb060e7e9f632ea9b902a9512284656fc76e144a20b";

    // ---- 1. r-sql-2-3/pivot-headings (68d1c68c44.a1) ---------------------------------------------------------------

    [Fact]
    public void Pivot_headings_all_nine_queries_including_long_in_quoted_int_match_oracle()
    {
        // evidence/r-sql-2-3/pivot-headings (68d1c68c44.a1 calls 5..74) over r-sql-2-3-sel-accdb.accdb.
        using var db = new WritableSqlFixture(Sql23SelAccdbSha, readOnly: true);

        // Call 5: dynamic Text PIVOT Piv.
        AssertCrosstab(
            db,
            "TRANSFORM Sum(Amt) AS SA SELECT Grp FROM S GROUP BY Grp PIVOT Piv",
            expectedNames: ["Grp", "<>", "a", "b", "c"],
            expectedTypes: [10, 7, 7, 7, 7],
            expectedSizes: [10, 8, 8, 8, 8],
            expectedRows:
            [
                "g1|NULL|1|2|NULL",
                "g2|5|7|NULL|NULL",
                "g3|NULL|NULL|NULL|NULL",
                "g4|NULL|NULL|NULL|NULL",
            ]);

        // Calls 13 & 21: duplicate fixed headings fail ACE 3104 quoting first spelling.
        Assert.Null(BoundSelect.Prepare("TRANSFORM Sum(Amt) AS SA SELECT Grp FROM S GROUP BY Grp PIVOT Piv IN ('c', 'b', 'a', 'zz', 'a')", db, out SqlFailure? dup1));
        Assert.Equal(3104, dup1!.Number);
        Assert.Contains("'a'", dup1.Message, StringComparison.Ordinal);

        Assert.Null(BoundSelect.Prepare("TRANSFORM Sum(Amt) AS SA SELECT Grp FROM S GROUP BY Grp PIVOT Piv IN ('A', 'a')", db, out SqlFailure? dup2));
        Assert.Equal(3104, dup2!.Number);
        Assert.Contains("'A'", dup2.Message, StringComparison.Ordinal);

        // Call 29: dynamic Long PIVOT PN.
        AssertCrosstab(
            db,
            "TRANSFORM Sum(Amt) AS SA SELECT Grp FROM S GROUP BY Grp PIVOT PN",
            expectedNames: ["Grp", "<>", "1", "2", "3"],
            expectedTypes: [10, 7, 7, 7, 7],
            expectedSizes: [10, 8, 8, 8, 8],
            expectedRows:
            [
                "g1|NULL|1|2|NULL",
                "g2|NULL|3|5|4",
                "g3|NULL|NULL|NULL|NULL",
                "g4|NULL|NULL|NULL|NULL",
            ]);

        // Call 37: PIVOT CStr(PN) fails 94 ("Invalid use of Null") at open.
        using (BoundSelect? cstrPlan = BoundSelect.Prepare("TRANSFORM Sum(Amt) AS SA SELECT Grp FROM S GROUP BY Grp PIVOT CStr(PN)", db, out SqlFailure? cstrBindFail))
        {
            Assert.Null(cstrBindFail);
            Assert.Null(SelectCursor.Open(cstrPlan!, db, ResultKind.Snapshot, null, out SqlFailure? cstrOpenFail));
            Assert.Equal(94, cstrOpenFail!.Number);
        }

        // Call 45: mixed Long/Text IIf PIVOT.
        AssertCrosstab(
            db,
            "TRANSFORM Sum(Amt) AS SA SELECT Grp FROM S GROUP BY Grp PIVOT IIf(ID Mod 2 = 0, PN, CStr(PN))",
            expectedNames: ["Grp", "<>", "1", "2", "3"],
            expectedTypes: [10, 7, 7, 7, 7],
            expectedSizes: [10, 8, 8, 8, 8],
            expectedRows:
            [
                "g1|NULL|1|2|NULL",
                "g2|NULL|3|5|4",
                "g3|NULL|NULL|NULL|NULL",
                "g4|NULL|NULL|NULL|NULL",
            ]);

        // Call 53..58: PIVOT PN IN (1, '2', 3.0) over Long column PN matches '2' -> PN = 2 (g1: 2, g2: 5).
        AssertCrosstab(
            db,
            "TRANSFORM Sum(Amt) AS SA SELECT Grp FROM S GROUP BY Grp PIVOT PN IN (1, '2', 3.0)",
            expectedNames: ["Grp", "1", "2", "3_0"],
            expectedTypes: [10, 7, 7, 7],
            expectedSizes: [10, 8, 8, 8],
            expectedRows:
            [
                "g1|1|2|NULL",
                "g2|3|5|4",
                "g3|NULL|NULL|NULL",
                "g4|NULL|NULL|NULL",
            ]);

        // Call 61: Date PIVOT PD.
        AssertCrosstab(
            db,
            "TRANSFORM Sum(Amt) AS SA SELECT Grp FROM S GROUP BY Grp PIVOT PD",
            expectedNames: ["Grp", "<>", "2024/01/02", "2024/03/04"],
            expectedTypes: [10, 7, 7, 7],
            expectedSizes: [10, 8, 8, 8],
            expectedRows:
            [
                "g1|NULL|1|2",
                "g2|4|3|5",
                "g3|NULL|NULL|NULL",
                "g4|NULL|NULL|NULL",
            ]);

        // Call 69: Odd heading sanitization/truncation/sorting.
        AssertCrosstab(
            db,
            "TRANSFORM Sum(Amt) AS SA SELECT Grp FROM S GROUP BY Grp PIVOT Odd",
            expectedNames: ["Grp", "<>", "lead", "e_f", "p_q", "sp ace", new string('w', 64), "x_y"],
            expectedTypes: [10, 7, 7, 7, 7, 7, 7, 7],
            expectedSizes: [10, 8, 8, 8, 8, 8, 8, 8],
            expectedRows:
            [
                "g1|1|NULL|NULL|NULL|NULL|NULL|2",
                "g2|NULL|NULL|4|3|NULL|5|NULL",
                "g3|NULL|NULL|NULL|NULL|NULL|NULL|NULL",
                "g4|NULL|NULL|NULL|NULL|NULL|NULL|NULL",
            ]);
    }

    [Fact]
    public void Pivot_in_quoted_int_coercion_stays_scoped_to_long_and_plain_integers()
    {
        // Non-Long numeric pivot (Double) and non-integer/padded text literals stay Text (not widened beyond r-sql-2-3/pivot-headings call 53).
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE P (Grp TEXT(10), PN LONG, PD DOUBLE, PT TEXT(10), Amt DOUBLE)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO P VALUES ('g1', 2, 2.0, '01', 10)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO P VALUES ('g1', 2, 2.0, '1', 20)", db).Succeeded);

        // Text column keeps '1' and '01' distinct (r-q-expr-sql/pivot-typed-collisions).
        AssertCrosstab(
            db,
            "TRANSFORM Sum(Amt) SELECT Grp FROM P GROUP BY Grp PIVOT PT IN ('1', '01')",
            expectedNames: ["Grp", "1", "01"],
            expectedTypes: [10, 7, 7],
            expectedSizes: [10, 8, 8],
            expectedRows: ["g1|20|10"]);

        // Scoping boundary (unprobed neighbours stay Text rather than coercing to Long):
        // padded, fractional, signed, or zero-padded quoted text on Long does not coerce to PN = 2.
        AssertCrosstab(
            db,
            "TRANSFORM Sum(Amt) SELECT Grp FROM P GROUP BY Grp PIVOT PN IN (' 2 ', '2.0', '+2', '02')",
            expectedNames: ["Grp", "2 ", "2_0", "+2", "02"],
            expectedTypes: [10, 7, 7, 7, 7],
            expectedSizes: [10, 8, 8, 8, 8],
            expectedRows: ["g1|NULL|NULL|NULL|NULL"]);

        // Scoping boundary: Double pivot column does not coerce quoted '2' (only Long is recorded).
        AssertCrosstab(
            db,
            "TRANSFORM Sum(Amt) SELECT Grp FROM P GROUP BY Grp PIVOT PD IN ('2')",
            expectedNames: ["Grp", "2"],
            expectedTypes: [10, 7],
            expectedSizes: [10, 8],
            expectedRows: ["g1|NULL"]);
    }

    // ---- 2. r-sql-2-3/create-sel-accdb (4f8e6789fe.a1) -------------------------------------------------------------

    [Fact]
    public void Create_sel_accdb_all_five_querydefs_match_ace16_msysqueries_rows_and_execute()
    {
        // evidence/r-sql-2-3/create-sel-accdb (4f8e6789fe.a1 calls 83..91) and its sealed output artifact r-sql-2-3-sel-accdb.accdb:
        // Verify QueryDefinitionCompiler produces the exact MSysQueries QueryRow sequence ACE 16 wrote for all 5 QueryDefs,
        // including QXtab (PARAMETERS pMin Long; TRANSFORM ...) and QXFixed (TRANSFORM ... PIVOT Piv IN ('b', 'a', 'zz')).
        using var aceFixture = new WritableSqlFixture(Sql23SelAccdbSha, readOnly: true);
        QueryCatalog aceCatalog = ReadQueries(aceFixture.Image.Snapshot());

        (string Name, string Sql)[] defs =
        [
            ("QAB", "SELECT A.Label, A.Hidden, B.Tag FROM A INNER JOIN B ON A.Label = B.Label;"),
            ("QParam", "PARAMETERS pK Long, pT Text ( 10 ); SELECT ID, K, T FROM N WHERE K = pK OR T = pT;"),
            ("QImplicit", "SELECT ID FROM N WHERE K = [Which K];"),
            ("QXtab", "PARAMETERS pMin Long; TRANSFORM Sum(Amt) AS SA SELECT Grp FROM S WHERE Amt >= pMin GROUP BY Grp PIVOT Piv;"),
            ("QXFixed", "TRANSFORM Sum(Amt) AS SA SELECT Grp FROM S GROUP BY Grp PIVOT Piv IN ('b', 'a', 'zz');"),
        ];

        foreach ((string name, string sql) in defs)
        {
            SavedQuery aceQuery = Assert.Single(aceCatalog.Queries, q => q.Name == name);
            QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile(sql);
            Assert.True(compiled.Succeeded, $"{name}: {compiled.Failure}");
            Assert.Equal(aceQuery.Family, compiled.Family);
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
        }

        // Persist QXtab and QXFixed into a fresh writable ACCDB, verify QuerySql readback, and execute both saved queries.
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE S (ID LONG, Grp TEXT(10), Piv TEXT(10), Amt DOUBLE)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO S VALUES (1, 'g1', 'a', 1)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO S VALUES (2, 'g1', 'b', 2)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO S VALUES (3, 'g2', 'a', 3)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO S VALUES (4, 'g2', 'A', 4)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO S VALUES (5, 'g2', Null, 5)", db).Succeeded);

        ulong ts = SchemaWriter.DateBits(new DateTime(2026, 12, 18, 20, 0, 0));
        foreach ((string name, string sql) in new[] { defs[3], defs[4] })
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
                out _);
            Assert.True(created.Succeeded, $"{name}: {created.Refused?.NotWritten ?? created.Accepted.Detail}");
            db.OnSchemaPublished(created.ExtentPages);
        }
        (MutationOpen flushOpen, string? flushDetail) = db.Workspace.FlushDeferredCatalogCommit(db.Cache);
        Assert.Equal(MutationOpen.None, flushOpen);
        Assert.Null(flushDetail);
        db.OnSchemaPublished(Math.Max(db.PageCount, db.Cache.KnownExtentPages));

        QueryCatalog createdCatalog = ReadQueries(db.Image.Snapshot());
        SavedQuery savedXtab = Assert.Single(createdCatalog.Queries, q => q.Name == "QXtab");
        SavedQuery savedXFixed = Assert.Single(createdCatalog.Queries, q => q.Name == "QXFixed");

        RenderedSql renderedXtab = QuerySql.Render(savedXtab);
        Assert.Null(renderedXtab.NotModelled);
        Assert.Equal(
            "PARAMETERS pMin Long;\r\nTRANSFORM Sum(Amt) AS SA\r\nSELECT Grp\r\nFROM S\r\nWHERE Amt >= pMin\r\nGROUP BY Grp\r\nPIVOT Piv;\r\n",
            renderedXtab.Text);

        RenderedSql renderedXFixed = QuerySql.Render(savedXFixed);
        Assert.Null(renderedXFixed.NotModelled);
        Assert.Equal(
            "TRANSFORM Sum(Amt) AS SA\r\nSELECT Grp\r\nFROM S\r\nGROUP BY Grp\r\nPIVOT Piv IN ('b', 'a', 'zz');\r\n",
            renderedXFixed.Text);

        using (BoundSelect? planXtab = BoundSelect.Prepare(renderedXtab.Text!, db, out SqlFailure? pxFail))
        {
            Assert.Null(pxFail);
            QueryParameter p = Assert.Single(planXtab!.Parameters);
            Assert.Equal("pMin", p.Name);
            Assert.Equal(4, p.DaoType);
            NativeVariant?[] pVals = [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 2 }];
            using SelectCursor? cur = SelectCursor.Open(planXtab, db, ResultKind.Snapshot, pVals, out SqlFailure? oxFail);
            Assert.Null(oxFail);
            Assert.Equal(["Grp", "<>", "a", "b"], cur!.Columns.Select(c => c.Name).ToArray());
            Assert.Equal(["g1|NULL|NULL|2", "g2|5|7|NULL"], ReadRows(cur));
        }

        AssertCrosstab(
            db,
            renderedXFixed.Text!,
            expectedNames: ["Grp", "b", "a", "zz"],
            expectedTypes: [10, 7, 7, 7],
            expectedSizes: [10, 8, 8, 8],
            expectedRows: ["g1|2|1|NULL", "g2|NULL|7|NULL"]);
    }

    [Theory]
    [InlineData("PARAMETERS pMin Long; TRANSFORM Sum(Amt) AS SA SELECT Grp FROM S WHERE Amt >= pMin GROUP BY Grp PIVOT Piv IN ('a', 'b');", false, "NotModelled.QueryDefPivotIn")]
    [InlineData("PARAMETERS p1 Long, p2 Long; TRANSFORM Sum(Amt) AS SA SELECT Grp FROM S WHERE Amt >= p1 AND Amt <= p2 GROUP BY Grp PIVOT Piv;", false, "NotModelled.QueryDefCrosstabParameters")]
    [InlineData("PARAMETERS pText Text(10); TRANSFORM Sum(Amt) AS SA SELECT Grp FROM S WHERE Grp = pText GROUP BY Grp PIVOT Piv;", false, "NotModelled.QueryDefCrosstabParameters")]
    [InlineData("PARAMETERS pDt DateTime; TRANSFORM Sum(Amt) AS SA SELECT Grp FROM S GROUP BY Grp PIVOT Piv;", false, "NotModelled.QueryDefCrosstabParameters")]
    [InlineData("PARAMETERS pVal Value; TRANSFORM Sum(Amt) AS SA SELECT Grp FROM S GROUP BY Grp PIVOT Piv;", false, "NotModelled.QueryDefCrosstabParameters")]
    [InlineData("PARAMETERS [p Min] Long; TRANSFORM Sum(Amt) AS SA SELECT Grp FROM S WHERE Amt >= [p Min] GROUP BY Grp PIVOT Piv;", false, "NotModelled.QueryDefCrosstabParameters")]
    [InlineData("PARAMETERS Forms!F!p Long; TRANSFORM Sum(Amt) AS SA SELECT Grp FROM S WHERE Amt >= Forms!F!p GROUP BY Grp PIVOT Piv;", false, "NotModelled.QueryDefCrosstabParameters")]
    [InlineData("PARAMETERS pMin Long; TRANSFORM Sum(Amt) AS SA SELECT Grp FROM S WHERE Amt >= pMin GROUP BY Grp PIVOT Piv;", true, "NotModelled.QueryDefCrosstabParameters")]
    [InlineData("TRANSFORM Sum(Amt) AS SA SELECT Grp FROM S GROUP BY Grp PIVOT Piv IN ('b', \"a\");", false, "NotModelled.QueryDefPivotIn")]
    [InlineData("TRANSFORM Sum(Amt) AS SA SELECT Grp FROM S GROUP BY Grp PIVOT Piv IN ('');", false, "NotModelled.QueryDefPivotIn")]
    [InlineData("TRANSFORM Sum(Amt) AS SA SELECT Grp FROM S GROUP BY Grp PIVOT Piv IN (' ');", false, "NotModelled.QueryDefPivotIn")]
    [InlineData("TRANSFORM Sum(Amt) AS SA SELECT Grp FROM S GROUP BY Grp PIVOT Piv IN ('a''b');", false, "NotModelled.QueryDefPivotIn")]
    [InlineData("TRANSFORM Sum(Amt) AS SA SELECT Grp FROM S GROUP BY Grp PIVOT Piv IN (\"a\"\"b\");", false, "NotModelled.QueryDefPivotIn")]
    [InlineData("TRANSFORM Sum(Amt) AS SA SELECT Grp FROM S GROUP BY Grp PIVOT Piv IN ('b', 'a', 'zz');", true, "NotModelled.QueryDefPivotIn")]
    public void Create_sel_accdb_unrecorded_crosstab_querydef_neighbours_stay_refused(string sql, bool isAdoDdl, string expectedNotModelled)
    {
        QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile(sql, isAdoDdl: isAdoDdl);
        Assert.False(compiled.Succeeded);
        Assert.NotNull(compiled.Failure);
        Assert.True(compiled.Failure!.IsNotModelled);
        Assert.Equal(expectedNotModelled, compiled.Failure.NotModelled);
    }

    // ---- 3. r-q-expr-sql/sub-corr-shapes (e9e8b6b82d.a1) -----------------------------------------------------------

    [Fact]
    public void Sub_corr_shapes_all_seven_queries_match_oracle()
    {
        // evidence/r-q-expr-sql/sub-corr-shapes (e9e8b6b82d.a1 calls 7, 18, 29, 40, 51, 62, 73).
        var db = new SqlFixture(QExprSqlMainSha);

        // Call 7: correlated Count(*) through alias e2 -> (1,1), (2,2), (3,3).
        Assert.Equal(["1|1", "2|2", "3|3"], ExecuteRows(db, "SELECT Id, (SELECT Count(*) FROM Ev AS e2 WHERE e2.Id <= Ev.Id) AS c FROM Ev"));

        // Call 18: inner Ev shadows outer Ev -> (1,3), (2,3), (3,3).
        Assert.Equal(["1|3", "2|3", "3|3"], ExecuteRows(db, "SELECT Id, (SELECT Count(*) FROM Ev WHERE Id <= Ev.Id) AS c FROM Ev"));

        // Call 29: 3-level nested correlated EXISTS -> 1, 2, 3.
        Assert.Equal(["1", "2", "3"], ExecuteRows(db, "SELECT Id FROM Ev AS a WHERE EXISTS (SELECT 1 FROM Ev AS b WHERE b.Id = a.Id AND EXISTS (SELECT 1 FROM Ev AS c WHERE c.Id = a.Id))"));

        // Call 40: correlated EXISTS (SELECT DISTINCT ...) -> 1, 2, 3.
        Assert.Equal(["1", "2", "3"], ExecuteRows(db, "SELECT Id FROM Ev WHERE EXISTS (SELECT DISTINCT x.Id FROM Ev AS x WHERE x.Id = Ev.Id)"));

        // Call 51: correlated EXISTS (SELECT TOP 1 ...) decorrelates TOP 1 before the equality semi-join -> [1]
        // (evidence/r-q-expr-sql/sub-corr-shapes e9e8b6b82d.a1 call 51; evidence/r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb 6aafb0903c.a1 call 22).
        Assert.Equal(["1"], ExecuteRows(db, "SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id = Ev.Id)"));

        // Call 62: correlated EXISTS with GROUP BY -> 1, 2, 3.
        Assert.Equal(["1", "2", "3"], ExecuteRows(db, "SELECT Id FROM Ev WHERE EXISTS (SELECT x.Id FROM Ev AS x WHERE x.Id = Ev.Id GROUP BY x.Id)"));

        // Call 73: correlated EXISTS ignores failing inner projection 1 / x.Denominator -> 1, 2, 3.
        Assert.Equal(["1", "2", "3"], ExecuteRows(db, "SELECT Id FROM Ev WHERE EXISTS (SELECT 1 / x.Denominator FROM Ev AS x WHERE x.Id = Ev.Id)"));
    }

    // ---- 4. r-sql-1/union-types (319d8d2279.a1) & union-types-mdb (63df53cfcd.a1) ----------------------------------

    [Theory]
    [InlineData(Sql1AccdbMainSha)]
    [InlineData(Sql1MdbMainSha)]
    public void Union_types_text_size_255_and_all_decidable_arms_match_accdb_and_mdb(string sha)
    {
        // evidence/r-sql-1/union-types (319d8d2279.a1) & evidence/r-sql-1/union-types-mdb (63df53cfcd.a1).
        var db = new SqlFixture(sha);

        // ut1 & ut2 (calls 6, 16): missing table ND -> ACE 3078.
        Assert.Null(BoundSelect.Prepare("SELECT c AS v FROM N UNION SELECT x FROM ND", db, out SqlFailure? f1));
        Assert.Equal(3078, f1!.Number);
        Assert.Null(BoundSelect.Prepare("SELECT x AS v FROM ND UNION SELECT c FROM N", db, out SqlFailure? f2));
        Assert.Equal(3078, f2!.Number);

        // ut3 (call 26): Long UNION Text -> Type 10, Size 255.
        using (BoundSelect? p3 = BoundSelect.Prepare("SELECT l AS v FROM N UNION SELECT t FROM N", db, out SqlFailure? f3))
        {
            Assert.Null(f3);
            Assert.Equal(10, p3!.Columns[0].FieldType);
            Assert.Equal(255, p3.Columns[0].Size);
            Assert.Equal(["NULL", "0", "0.1", "1", "2147483647", "max"], ExecuteRows(db, p3));
        }

        // ut4 (call 36): Date UNION Double -> Type 10, Size 255.
        using (BoundSelect? p4 = BoundSelect.Prepare("SELECT dt AS v FROM N UNION SELECT d FROM N", db, out SqlFailure? f4))
        {
            Assert.Null(f4);
            Assert.Equal(10, p4!.Columns[0].FieldType);
            Assert.Equal(255, p4.Columns[0].Size);
            Assert.Equal(
                ["NULL", "-0", "0.1", "00:00:00", "02:24:00", "1", "1899/12/31", "1E+308", "9999/12/31"],
                ExecuteRows(db, p4));
        }

        // ut5 (call 46): TEXT(20) UNION TEXT(60) binds as Type 10, Size 255 (#48[0].1, #48[0].2),
        // and matches ACE 16's exact 13-row quicksort output (#50[0..12], choosing 'æ' at [8]).
        using (BoundSelect? p5 = BoundSelect.Prepare("SELECT name AS v FROM L UNION SELECT t FROM S", db, out SqlFailure? f5))
        {
            Assert.Null(f5);
            Assert.Equal(10, p5!.Columns[0].FieldType);
            Assert.Equal(255, p5.Columns[0].Size);
            Assert.Equal(
                ["NULL", "", " abc", "a", "abc", "\u00E4bc", "abc\0x", "abc\0y", "\u00E6", "b", "c", new string('p', 55) + "1", new string('p', 55) + "2"],
                ExecuteRows(db, p5));
        }

        // Small (<= 15-row) stored Text UNION stored Text opens and preserves Type 10, Size 255 (r-sql-1/union-binding #78[1].2).
        using (BoundSelect? p5Small = BoundSelect.Prepare("SELECT name AS v FROM L UNION SELECT t FROM S WHERE id <= 3", db, out SqlFailure? f5s))
        {
            Assert.Null(f5s);
            Assert.Equal(10, p5Small!.Columns[0].FieldType);
            Assert.Equal(255, p5Small.Columns[0].Size);
            Assert.Equal(["NULL", "", "a", "abc", "b", "c"], ExecuteRows(db, p5Small));
        }

        // Unrecorded neighbour: stored Text(<255) UNION ALL stored Text(<255) keeps Size null (not widened beyond pure distinct UNION).
        using (BoundSelect? p5All = BoundSelect.Prepare("SELECT name AS v FROM L UNION ALL SELECT t FROM S", db, out SqlFailure? f5All))
        {
            Assert.Null(f5All);
            Assert.Equal(10, p5All!.Columns[0].FieldType);
            Assert.Null(p5All.Columns[0].Size);
        }

        // ut6 (call 56): Text UNION Memo binds as Type 12, Size 0 (#58[0].1, #58[0].2) and matches ACE 16's 12 rows (#60[0..11]).
        using (BoundSelect? p6 = BoundSelect.Prepare("SELECT t AS v FROM S UNION SELECT m FROM S", db, out SqlFailure? f6))
        {
            Assert.Null(f6);
            Assert.Equal(12, p6!.Columns[0].FieldType);
            Assert.Equal(0, p6.Columns[0].Size);
            Assert.Equal(
                ["NULL", "", " abc", "abc ", "\u00E4bc", "abc\0x", "abc\0y", "ae", "b", new string('p', 55) + "1", new string('p', 55) + "2", new string('p', 255)],
                ExecuteRows(db, p6));
        }

        // ut7 (call 66): Text UNION ALL Memo -> Type 12, Size 120, 32 full rows (including 301-char memo strings).
        using (BoundSelect? p7 = BoundSelect.Prepare("SELECT t AS v FROM S UNION ALL SELECT m FROM S", db, out SqlFailure? f7))
        {
            Assert.Null(f7);
            Assert.Equal(12, p7!.Columns[0].FieldType);
            Assert.Equal(120, p7.Columns[0].Size);
            List<string> rows7 = ExecuteRows(db, p7);
            Assert.Equal(32, rows7.Count);
            Assert.Equal(new string('p', 300) + "1", rows7[25]);
            Assert.Equal(new string('p', 300) + "2", rows7[26]);
        }

        // ut8 (call 76): Null UNION Currency -> Type 10, Size 255, 5 rows with raw Currency UTF-16 bytes.
        using (BoundSelect? p8 = BoundSelect.Prepare("SELECT Null AS v FROM L UNION SELECT c FROM N", db, out SqlFailure? f8))
        {
            Assert.Null(f8);
            Assert.Equal(10, p8!.Columns[0].FieldType);
            Assert.Equal(255, p8.Columns[0].Size);
            Assert.Equal(
                ["NULL", "\u0000\u0000\u0000\u0000", "\u03E8\u0000\u0000\u0000", "\u2710\u0000\u0000\u0000", "\uFFFF\uFFFF\uFFFF\u7FFF"],
                ExecuteRows(db, p8));
        }

        // ut9 (call 86): Currency UNION Null -> Type 5, Size 8, 5 rows.
        using (BoundSelect? p9 = BoundSelect.Prepare("SELECT c AS v FROM N UNION SELECT Null FROM L", db, out SqlFailure? f9))
        {
            Assert.Null(f9);
            Assert.Equal(5, p9!.Columns[0].FieldType);
            Assert.Equal(8, p9.Columns[0].Size);
            Assert.Equal(["NULL", "0", "0.1", "1", "922337203685477.5807"], ExecuteRows(db, p9));
        }
    }

    // ---- Helpers ---------------------------------------------------------------------------------------------------

    private static QueryCatalog ReadQueries(byte[] image)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 64);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? cf)!;
        Assert.Null(cf);
        QueryCatalog qcat = QueryCatalog.Read(cache, D, cat, file.PageCount, out string? qf)!;
        Assert.Null(qf);
        return qcat;
    }

    private static void AssertCrosstab(
        ISqlDatabase db,
        string sql,
        string[] expectedNames,
        int[] expectedTypes,
        int[] expectedSizes,
        string[] expectedRows)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
        Assert.Null(openFail);
        Assert.Equal(expectedNames, cur!.Columns.Select(c => c.Name).ToArray());
        Assert.Equal(expectedTypes, Enumerable.Range(0, cur.Columns.Count).Select(i => cur.FieldType(i, out _)!.Value).ToArray());
        Assert.Equal(expectedSizes, cur.Columns.Select(c => c.Size!.Value).ToArray());
        Assert.Equal(expectedRows, ReadRows(cur));
    }

    private static List<string> ExecuteRows(ISqlDatabase db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        return ExecuteRows(db, plan!);
    }

    private static List<string> ExecuteRows(ISqlDatabase db, BoundSelect plan)
    {
        using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
        Assert.Null(openFail);
        return ReadRows(cur!);
    }

    private static List<string> ReadRows(SelectCursor cur)
    {
        var rows = new List<string>();
        while (!cur.Eof)
        {
            var cells = new string[cur.Columns.Count];
            for (int i = 0; i < cells.Length; i++)
            {
                Assert.True(cur.Read(i, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
                cells[i] = FormatCell(v);
            }
            rows.Add(string.Join('|', cells));
            cur.MoveNext();
        }
        return rows;
    }

    private static string FormatCell(in NativeVariant v) => v.Vt switch
    {
        (ushort)VarType.Null or (ushort)VarType.Empty => "NULL",
        (ushort)VarType.Bstr => Bstrs.Chars(v.Pointer).ToString(),
        (ushort)VarType.I2 => ((short)v.Int64).ToString(CultureInfo.InvariantCulture),
        (ushort)VarType.I4 => ((int)v.Int64).ToString(CultureInfo.InvariantCulture),
        (ushort)VarType.R8 => v.Double.ToString("G17", CultureInfo.InvariantCulture),
        (ushort)VarType.Currency => (v.Int64 / 10000m).ToString("0.####", CultureInfo.InvariantCulture),
        _ => $"vt{v.Vt}:{v.Int64}",
    };
}
