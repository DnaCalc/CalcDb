using System.Globalization;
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
/// Wave 141 Track 2 SQL &amp; Catalog replay tests covering the 6th <c>r-q84-ready-gate</c> ACE 16 record
/// (<c>evidence/r-q84-ready-gate/createquerydef-multi-groupby-update-distinctrow-and-diamond-join-accdb</c>,
/// <c>b7e897c326.a1</c>; <c>R-CAT-1</c>, <c>R-SQL-1</c>, <c>R-SQL-2</c>):
/// <list type="bullet">
/// <item><c>BUG-SMP-068</c> (<c>qDoctorRevenue</c>): 2-column <c>GROUP BY</c> over <c>LEFT JOIN</c> with <c>Count</c> and <c>Sum(CURRENCY)</c>.</item>
/// <item><c>BUG-HRV-153</c> (<c>qUpdDistinctRow</c>, <c>qUpdJoinDistinctRow</c>): single-table and 2-table <c>INNER JOIN</c> <c>UPDATE DISTINCTROW</c>
/// with qualified <c>SET</c> targets, <c>MSysQueries</c> <c>Attribute=3 Flag=0x0008</c>, <c>QueryDef.Type=48</c>, and execution.</item>
/// <item><c>BUG-HRV-138</c> (<c>qDiamondJoin</c>): 2-predicate equality <c>INNER JOIN ON (A.x = B.x) AND (A.y = B.y)</c> writing two
/// <c>Attribute=7</c> rows in encounter order and rendering LIFO <c>ON (expr2) AND (expr1)</c>.</item>
/// <item><c>BUG-HRV-143</c> (<c>qDigitId</c>, <c>qTableStarPlusStar</c>): digit-leading bracketed column identifiers <c>[1stCol]</c>/<c>[2025Sales]</c>
/// and single-table <c>SELECT T.*, *</c> (<c>Attribute=6 Output("T.*")</c> + <c>Attribute=3 Options(Flag=0x0001)</c>, deduplicated to 2 output fields).</item>
/// </list>
/// </summary>
public sealed class Wave141R84QueryDefGroupByUpdDiamondStarTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    private const string RecordRelPath =
        "evidence/r-q84-ready-gate/createquerydef-multi-groupby-update-distinctrow-and-diamond-join-accdb/" +
        "r-q84-ready-gate.createquerydef-multi-groupby-update-distinctrow-and-diamond-join-accdb.b7e897c326.a1.json";

    [Fact]
    public void R84_replays_all_six_querydefs_and_matches_ace_p1_and_p2_with_zero_findings()
    {
        byte[] p0 = ReadHandle(RecordRelPath, "p0");
        byte[] p1 = ReadHandle(RecordRelPath, "p1");
        byte[] p2 = ReadHandle(RecordRelPath, "p2");

        (string Name, string InputSql, QueryFamily ExpectedFamily, string ExpectedSql)[] defs =
        [
            (
                "qDoctorRevenue",
                "SELECT Doctors.DoctorId, Doctors.FullName, Count(Appointments.ApptId) AS Appts, Sum(Appointments.Fee) AS TotalFees FROM Doctors LEFT JOIN Appointments ON Doctors.DoctorId = Appointments.DoctorId GROUP BY Doctors.DoctorId, Doctors.FullName ORDER BY Doctors.DoctorId",
                QueryFamily.Select,
                "SELECT Doctors.DoctorId, Doctors.FullName, Count(Appointments.ApptId) AS Appts, Sum(Appointments.Fee) AS TotalFees\r\nFROM Doctors LEFT JOIN Appointments ON Doctors.DoctorId = Appointments.DoctorId\r\nGROUP BY Doctors.DoctorId, Doctors.FullName\r\nORDER BY Doctors.DoctorId;\r\n"
            ),
            (
                "qUpdDistinctRow",
                "UPDATE DISTINCTROW Appointments SET Appointments.Status = 2 WHERE Appointments.Status = 1",
                QueryFamily.Update,
                "UPDATE DISTINCTROW Appointments SET Appointments.Status = 2\r\nWHERE Appointments.Status = 1;\r\n"
            ),
            (
                "qUpdJoinDistinctRow",
                "UPDATE DISTINCTROW Doctors INNER JOIN Appointments ON Doctors.DoctorId = Appointments.DoctorId SET Appointments.Status = 3 WHERE Appointments.Status = 2",
                QueryFamily.Update,
                "UPDATE DISTINCTROW Doctors INNER JOIN Appointments ON Doctors.DoctorId = Appointments.DoctorId SET Appointments.Status = 3\r\nWHERE Appointments.Status = 2;\r\n"
            ),
            (
                "qDiamondJoin",
                "SELECT Heats.Heat, Heats.F_Lev, CompEvents.Bonus FROM Heats INNER JOIN CompEvents ON (Heats.Heat = CompEvents.Heat) AND (Heats.F_Lev = CompEvents.F_Lev) ORDER BY Heats.Heat, Heats.F_Lev",
                QueryFamily.Select,
                "SELECT Heats.Heat, Heats.F_Lev, CompEvents.Bonus\r\nFROM Heats INNER JOIN CompEvents ON (Heats.F_Lev = CompEvents.F_Lev) AND (Heats.Heat = CompEvents.Heat)\r\nORDER BY Heats.Heat, Heats.F_Lev;\r\n"
            ),
            (
                "qDigitId",
                "SELECT [1stCol], [2025Sales] FROM TNum ORDER BY [1stCol]",
                QueryFamily.Select,
                "SELECT [1stCol], [2025Sales]\r\nFROM TNum\r\nORDER BY [1stCol];\r\n"
            ),
            (
                "qTableStarPlusStar",
                "SELECT Doctors.*, * FROM Doctors ORDER BY Doctors.DoctorId",
                QueryFamily.Select,
                "SELECT Doctors.*, *\r\nFROM Doctors\r\nORDER BY Doctors.DoctorId;\r\n"
            ),
        ];

        using var db = new WritableSqlFixture(p0);
        ulong ts = SchemaWriter.DateBits(new DateTime(2026, 12, 18, 6, 37, 57));

        foreach ((string name, string sql, QueryFamily expectedFamily, _) in defs)
        {
            QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile(sql);
            Assert.True(compiled.Succeeded, $"{name}: {compiled.Failure}");
            Assert.Equal(expectedFamily, compiled.Family);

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

        // Flush deferred catalog commit and verify 0 structural findings against ACE 16's p1 (after-querydefs) image.
        (MutationOpen flushOpen, string? flushDetail) = db.Workspace.FlushDeferredCatalogCommit(db.Cache);
        Assert.Equal(MutationOpen.None, flushOpen);
        Assert.Null(flushDetail);
        db.OnSchemaPublished(Math.Max(db.PageCount, db.Cache.KnownExtentPages));

        byte[] afterQueryDefsBytes = db.Image.Snapshot();
        NativeImageVerdict p1Verdict = NativeImageComparison.Compare(p1, afterQueryDefsBytes);
        Assert.True(
            p1Verdict.Matched,
            $"Expected structural match against b7e897c326.a1 p1, got {p1Verdict.Status}:\n" +
            string.Join("\n", p1Verdict.Findings.Select(f => $"  [{f.Code}] {f.Path}: {f.Message} (exp={f.Expected}, act={f.Actual})")));

        // Calls 50..51: verify QueryDefs.Count = 6, exact Family (0 vs 48), and exact QueryDef.SQL readback.
        QueryCatalog queries = ReadQueries(afterQueryDefsBytes);
        Assert.Equal(6, queries.Queries.Count);
        Assert.Empty(queries.Orphans);
        var renderedByName = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach ((string name, _, QueryFamily expectedFamily, string expectedSql) in defs)
        {
            SavedQuery sq = Assert.Single(queries.Queries, q => q.Name == name);
            Assert.Equal(expectedFamily, sq.Family);
            RenderedSql rendered = QuerySql.Render(sq);
            Assert.Null(rendered.NotModelled);
            Assert.Equal(expectedSql, rendered.Text);
            renderedByName[name] = rendered.Text!;
        }

        // Calls 53..57: execute qDoctorRevenue.
        using (BoundSelect? plan = BoundSelect.Prepare(renderedByName["qDoctorRevenue"], db, out SqlFailure? bindFail))
        {
            Assert.Null(bindFail);
            Assert.Equal(
                [("DoctorId", 4, (int?)4), ("FullName", 10, (int?)30), ("Appts", 4, (int?)4), ("TotalFees", 5, (int?)8)],
                plan!.Columns.Select(c => (c.Name, c.FieldType, c.Size)).ToArray());
            using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.Equal(
                ["1|Dr. Adams|2|350.5", "2|Dr. Baker|1|100", "3|Dr. Clark|0|NULL"],
                ReadRows(cur!));
        }

        // Calls 60..64: execute qDiamondJoin.
        using (BoundSelect? plan = BoundSelect.Prepare(renderedByName["qDiamondJoin"], db, out SqlFailure? bindFail))
        {
            Assert.Null(bindFail);
            Assert.Equal(
                [("Heat", 4, (int?)4), ("F_Lev", 4, (int?)4), ("Bonus", 4, (int?)4)],
                plan!.Columns.Select(c => (c.Name, c.FieldType, c.Size)).ToArray());
            using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.Equal(["1|1|5", "1|2|15"], ReadRows(cur!));
        }

        // Calls 67..71: execute qDigitId.
        using (BoundSelect? plan = BoundSelect.Prepare(renderedByName["qDigitId"], db, out SqlFailure? bindFail))
        {
            Assert.Null(bindFail);
            Assert.Equal(
                [("1stCol", 4, (int?)4), ("2025Sales", 5, (int?)8)],
                plan!.Columns.Select(c => (c.Name, c.FieldType, c.Size)).ToArray());
            using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.Equal(["10|1234.5", "20|5678"], ReadRows(cur!));
        }

        // Calls 74..78: execute qTableStarPlusStar -> Fields.Count = 2 (DoctorId, FullName), NOT 4, with ORDER BY bound.
        using (BoundSelect? plan = BoundSelect.Prepare(renderedByName["qTableStarPlusStar"], db, out SqlFailure? bindFail))
        {
            Assert.Null(bindFail);
            Assert.Single(plan!.Order);
            Assert.Equal(
                [("DoctorId", 4, (int?)4), ("FullName", 10, (int?)30)],
                plan.Columns.Select(c => (c.Name, c.FieldType, c.Size)).ToArray());
            using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.Equal(["1|Dr. Adams", "2|Dr. Baker", "3|Dr. Clark"], ReadRows(cur!));
        }

        // Verify ORDER BY DESC actually sorts on SELECT T.*, * (Gate 4 Finding 1 regression test).
        using (BoundSelect? descPlan = BoundSelect.Prepare("SELECT Doctors.*, * FROM Doctors ORDER BY Doctors.DoctorId DESC", db, out SqlFailure? descFail))
        {
            Assert.Null(descFail);
            Assert.Single(descPlan!.Order);
            using SelectCursor? cur = SelectCursor.Open(descPlan, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.Equal(["3|Dr. Clark", "2|Dr. Baker", "1|Dr. Adams"], ReadRows(cur!));
        }

        // Calls 81..84: execute qUpdDistinctRow -> RecordsAffected = 2, Appointments: (10,2),(11,2),(12,0).
        using (BoundAction? act1 = BoundAction.Prepare(renderedByName["qUpdDistinctRow"], db, out SqlFailure? bind1))
        {
            Assert.Null(bind1);
            Assert.True(act1!.UpdateDistinctRow);
            ActionOutcome out1 = ActionExecutor.Execute(act1, db, options: 128);
            Assert.True(out1.Succeeded, out1.Failure?.ToString());
            Assert.Equal(2, out1.RecordsAffected);
        }
        Assert.Equal(["10|2", "11|2", "12|0"], ReadQuery(db, "SELECT ApptId, Status FROM Appointments ORDER BY ApptId"));

        // Calls 87..90: execute qUpdJoinDistinctRow -> RecordsAffected = 2, Appointments: (10,3),(11,3),(12,0).
        using (BoundAction? act2 = BoundAction.Prepare(renderedByName["qUpdJoinDistinctRow"], db, out SqlFailure? bind2))
        {
            Assert.Null(bind2);
            Assert.True(act2!.UpdateDistinctRow);
            ActionOutcome out2 = ActionExecutor.Execute(act2, db, options: 128);
            Assert.True(out2.Succeeded, out2.Failure?.ToString());
            Assert.Equal(2, out2.RecordsAffected);
        }
        Assert.Equal(["10|3", "11|3", "12|0"], ReadQuery(db, "SELECT ApptId, Status FROM Appointments ORDER BY ApptId"));

        // Verify 0 structural findings against ACE 16's p2 (after-exec) image.
        byte[] afterExecBytes = db.Image.Snapshot();
        NativeImageVerdict p2Verdict = NativeImageComparison.Compare(p2, afterExecBytes);
        Assert.True(
            p2Verdict.Matched,
            $"Expected structural match against b7e897c326.a1 p2, got {p2Verdict.Status}:\n" +
            string.Join("\n", p2Verdict.Findings.Select(f => $"  [{f.Code}] {f.Path}: {f.Message} (exp={f.Expected}, act={f.Actual})")));
    }

    [Theory]
    // Unrecorded UPDATE DISTINCTROW & joined UPDATE CreateQueryDef boundaries
    // (DAO ACCDB UPDATE ... INNER/LEFT JOIN without DISTINCTROW is now admitted per evidence/r-q114-engine-edges/querydef-complex-shapes-accdb e2b8846bfb.a1 QJoinedUpd, QJoinedUpdLeft)
    [InlineData("UPDATE Doctors RIGHT JOIN Appointments ON Doctors.DoctorId = Appointments.DoctorId SET Appointments.Status = 3", false, "NotModelled.QueryDefJoinedUpdate")]
    [InlineData("UPDATE DISTINCTROW Doctors LEFT JOIN Appointments ON Doctors.DoctorId = Appointments.DoctorId SET Appointments.Status = 3", false, "NotModelled.QueryDefJoinedUpdate")]
    [InlineData("UPDATE DISTINCTROW Doctors RIGHT JOIN Appointments ON Doctors.DoctorId = Appointments.DoctorId SET Appointments.Status = 3", false, "NotModelled.QueryDefJoinedUpdate")]
    [InlineData("UPDATE DISTINCTROW Doctors INNER JOIN Appointments ON Doctors.DoctorId = Appointments.DoctorId SET Status = 3", false, "NotModelled.QueryDefJoinedUpdate")]
    [InlineData("UPDATE DISTINCTROW Doctors AS d INNER JOIN Appointments ON d.DoctorId = Appointments.DoctorId SET Appointments.Status = 3", false, "NotModelled.QueryDefJoinedUpdate")]
    [InlineData("UPDATE DISTINCTROW Doctors, Appointments SET Appointments.Status = 3 WHERE Doctors.DoctorId = Appointments.DoctorId", false, "NotModelled.QueryDefJoinedUpdate")]
    [InlineData("UPDATE DISTINCTROW Doctors INNER JOIN Appointments ON (Doctors.DoctorId = Appointments.DoctorId) AND (Doctors.DoctorId = Appointments.ApptId) SET Appointments.Status = 3", false, "NotModelled.QueryDefJoin")]
    [InlineData("PARAMETERS p Long; UPDATE DISTINCTROW Appointments SET Appointments.Status = p", false, "NotModelled.QueryDefUpdateDistinctRow")]
    [InlineData("UPDATE DISTINCTROW Appointments SET Appointments.Status = 2", true, "NotModelled.QueryDefUpdateDistinctRow")]
    [InlineData("UPDATE DISTINCTROW Doctors INNER JOIN Appointments ON Doctors.DoctorId = Appointments.DoctorId SET Appointments.Status = 3", true, "NotModelled.QueryDefJoinedUpdate")]
    [InlineData("UPDATE Appointments SET Appointments.Status = 2", false, "NotModelled.QueryDefQualifiedSet")]
    [InlineData("UPDATE DISTINCTROW Appointments SET Doctors.Status = 2", false, "NotModelled.QueryDefQualifiedSet")]
    [InlineData("UPDATE DISTINCTROW Doctors INNER JOIN Appointments ON Doctors.DoctorId = Appointments.DoctorId SET Other.Status = 3", false, "NotModelled.QueryDefJoinedUpdate")]
    [InlineData("DELETE DISTINCTROW FROM Appointments WHERE Status = 1", false, "NotModelled.QueryDefDeleteDistinctRow")]
    // Unrecorded compound JOIN ON CreateQueryDef boundaries
    [InlineData("SELECT Heats.Heat FROM Heats INNER JOIN CompEvents ON (Heats.Heat = CompEvents.Heat) OR (Heats.F_Lev = CompEvents.F_Lev)", false, "NotModelled.QueryDefJoin")]
    [InlineData("SELECT Heats.Heat FROM Heats INNER JOIN CompEvents ON (Heats.Heat = CompEvents.Heat) AND (Heats.F_Lev = CompEvents.F_Lev) AND (Heats.Pts = CompEvents.Bonus)", false, "NotModelled.QueryDefJoin")]
    [InlineData("SELECT Heats.Heat FROM Heats INNER JOIN CompEvents ON (Heats.Heat = CompEvents.Heat) AND (Heats.F_Lev <> CompEvents.F_Lev)", false, "NotModelled.QueryDefJoin")]
    [InlineData("SELECT Heats.Heat FROM Heats LEFT JOIN CompEvents ON (Heats.Heat = CompEvents.Heat) AND (Heats.F_Lev = CompEvents.F_Lev)", false, "NotModelled.QueryDefJoin")]
    [InlineData("SELECT Heats.Heat FROM Heats RIGHT JOIN CompEvents ON (Heats.Heat = CompEvents.Heat) AND (Heats.F_Lev = CompEvents.F_Lev)", false, "NotModelled.QueryDefJoin")]
    [InlineData("SELECT h.Heat FROM Heats AS h INNER JOIN CompEvents AS c ON (h.Heat = c.Heat) AND (h.F_Lev = c.F_Lev)", false, "NotModelled.QueryDefJoin")]
    [InlineData("SELECT Heats.Heat FROM Heats INNER JOIN CompEvents ON (CompEvents.Heat = Heats.Heat) AND (Heats.F_Lev = CompEvents.F_Lev)", false, "NotModelled.QueryDefJoin")]
    [InlineData("SELECT Heats.Heat FROM Heats INNER JOIN CompEvents ON (Heats.Tags.Value = CompEvents.Heat) AND (Heats.F_Lev = CompEvents.F_Lev)", false, "NotModelled.QueryDefJoin")]
    [InlineData("SELECT Heats.Heat FROM Heats INNER JOIN CompEvents ON (Heats.Heat = CompEvents.Heat) AND (Heats.F_Lev = CompEvents.F_Lev)", true, "NotModelled.QueryDefJoin")]
    // Unrecorded mixed-star CreateQueryDef boundaries
    [InlineData("SELECT *, Doctors.* FROM Doctors", false, "NotModelled.QueryDefMixedStar")]
    [InlineData("SELECT Doctors.* FROM Doctors", false, "NotModelled.QueryDefMixedStar")]
    [InlineData("SELECT Doctors.DoctorId, * FROM Doctors", false, "NotModelled.QueryDefMixedStar")]
    // SELECT T.*, * FROM T WHERE ... is now admitted for DAO ACCDB per evidence/r-q114-engine-edges/querydef-complex-shapes-accdb (e2b8846bfb.a1 QMixedStarWhere).
    [InlineData("SELECT Doctors.*, * FROM Doctors WHERE Doctors.DoctorId > 0", true, "NotModelled.QueryDefMixedStar")]
    [InlineData("SELECT DISTINCT Doctors.*, * FROM Doctors", false, "NotModelled.QueryDefMixedStar")]
    [InlineData("SELECT Doctors.*, * FROM Doctors INNER JOIN Appointments ON Doctors.DoctorId = Appointments.DoctorId", false, "NotModelled.QueryDefJoin")]
    [InlineData("SELECT Other.*, * FROM Doctors", false, "NotModelled.QueryDefMixedStar")]
    [InlineData("SELECT Doctors.*, * FROM Doctors", true, "NotModelled.QueryDefMixedStar")]
    // Digit-leading aliases & table names stay refused as delimited identifiers (only column expressions are recorded)
    [InlineData("SELECT [1stCol] AS [2ndCol] FROM TNum", false, "NotModelled.QueryDefDelimitedIdentifier")]
    [InlineData("SELECT [1stCol] FROM [1stTable]", false, "NotModelled.QueryDefDelimitedIdentifier")]
    public void QueryDefinitionCompiler_refuses_unrecorded_r84_neighbours(string sql, bool isAdoDdl, string expectedNotModelled)
    {
        QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile(sql, isAdoDdl: isAdoDdl);
        Assert.False(compiled.Succeeded, $"Expected {expectedNotModelled} for: {sql}");
        Assert.Equal(expectedNotModelled, compiled.Failure?.NotModelled);
    }

    [Fact]
    public void SqlBinder_preserves_multitable_star_and_refuses_unrecorded_star_duplicates()
    {
        byte[] p0 = ReadHandle(RecordRelPath, "p0");
        using var db = new WritableSqlFixture(p0);

        // Multi-table SELECT A.*, B.* still expands both tables and qualifies colliding DoctorId.
        using (BoundSelect? multi = BoundSelect.Prepare(
            "SELECT Doctors.*, Appointments.* FROM Doctors INNER JOIN Appointments ON Doctors.DoctorId = Appointments.DoctorId ORDER BY Appointments.ApptId",
            db,
            out SqlFailure? multiFail))
        {
            Assert.Null(multiFail);
            Assert.Equal(6, multi!.Columns.Count);
            Assert.Equal("Doctors.DoctorId", multi.Columns[0].Name);
            Assert.Equal("Appointments.DoctorId", multi.Columns[3].Name);
        }

        // Unrecorded star duplicate shapes stay refused as NotModelled.DuplicateOutputName.
        foreach (string unrecordedSql in new[]
        {
            "SELECT *, Doctors.* FROM Doctors",
            "SELECT Doctors.*, Doctors.* FROM Doctors",
            "SELECT Doctors.DoctorId, * FROM Doctors",
            "SELECT Doctors.*, * FROM Doctors INNER JOIN Appointments ON Doctors.DoctorId = Appointments.DoctorId",
            "SELECT DISTINCT Doctors.*, * FROM Doctors",
            "SELECT d.*, * FROM Doctors AS d",
            "SELECT Doctors.*, * FROM Doctors WHERE Doctors.DoctorId > 0",
        })
        {
            using BoundSelect? bad = BoundSelect.Prepare(unrecordedSql, db, out SqlFailure? badFail);
            Assert.Null(bad);
            Assert.Equal("NotModelled.DuplicateOutputName", badFail?.NotModelled);
        }

        // Joined UPDATE DISTINCTROW that matches the same target row twice stays refused by name.
        using (BoundAction? dupTarget = BoundAction.Prepare(
            "UPDATE DISTINCTROW Doctors INNER JOIN Appointments ON Doctors.DoctorId = Appointments.DoctorId SET Doctors.FullName = 'X'",
            db,
            out SqlFailure? bindFail))
        {
            Assert.Null(bindFail);
            ActionOutcome outcome = ActionExecutor.Execute(dupTarget!, db, options: 128);
            Assert.False(outcome.Succeeded);
            Assert.Equal("NotModelled.DuplicateJoinedUpdateTarget", outcome.Failure?.NotModelled);
        }
    }

    [Fact]
    public void QuerySql_refuses_unrecorded_update_star_and_multipredicate_join_rows()
    {
        byte[] p0 = ReadHandle(RecordRelPath, "p0");
        using var db = new WritableSqlFixture(p0);
        ulong ts = SchemaWriter.DateBits(new DateTime(2026, 12, 18, 6, 37, 57));

        // 1. UPDATE with DISTINCT (Flag=2) instead of DISTINCTROW (Flag=8) -> refused.
        AssertQuerySqlRefused(db, ts, "qBadUpdDistinct", QueryFamily.Update,
        [
            Row(QueryAttributes.Start, flag: 0),
            Row(QueryAttributes.End),
            Row(QueryAttributes.Type, flag: 4),
            Row(QueryAttributes.Source, name1: "Appointments"),
            Row(QueryAttributes.Output, flag: 0, name2: "Appointments.Status", expression: "2"),
            Row(QueryAttributes.Options, flag: 2),
        ]);

        // 2. Joined UPDATE with RIGHT JOIN (Flag=3) -> refused (plain INNER/LEFT JOIN is now admitted by
        //    evidence/r-q114-engine-edges/querydef-complex-shapes-accdb e2b8846bfb.a1 QJoinedUpd / QJoinedUpdLeft).
        AssertQuerySqlRefused(db, ts, "qBadUpdRightJoin", QueryFamily.Update,
        [
            Row(QueryAttributes.Start, flag: 0),
            Row(QueryAttributes.End),
            Row(QueryAttributes.Type, flag: 4),
            Row(QueryAttributes.Join, flag: 3, name1: "Doctors", name2: "Appointments", expression: "Doctors.DoctorId = Appointments.DoctorId"),
            Row(QueryAttributes.Source, name1: "Doctors"),
            Row(QueryAttributes.Source, name1: "Appointments"),
            Row(QueryAttributes.Output, flag: 0, name2: "Appointments.Status", expression: "3"),
        ]);

        // 3. SELECT DISTINCT with Star + extra output (Flag=3) -> refused (plain Options=Star with extra outputs
        //    is now admitted by evidence/r-q114-engine-edges/querydef-complex-shapes-accdb e2b8846bfb.a1 QMixedStarExpr).
        AssertQuerySqlRefused(db, ts, "qBadDistinctStarCol", QueryFamily.Select,
        [
            Row(QueryAttributes.Start, flag: 0),
            Row(QueryAttributes.End),
            Row(QueryAttributes.Output, flag: 0, expression: "Doctors.DoctorId"),
            Row(QueryAttributes.Source, name1: "Doctors"),
            Row(QueryAttributes.Options, flag: 3),
        ]);

        // 3b. SELECT with Star + mismatched table.* qualifier -> refused (Gate 4 Finding 3).
        AssertQuerySqlRefused(db, ts, "qBadStarOtherTable", QueryFamily.Select,
        [
            Row(QueryAttributes.Start, flag: 0),
            Row(QueryAttributes.End),
            Row(QueryAttributes.Output, flag: 0, expression: "Other.*"),
            Row(QueryAttributes.Source, name1: "Doctors"),
            Row(QueryAttributes.Options, flag: 1),
        ]);

        // 4. SELECT with 2 same-pair LEFT JOIN (Flag=2) rows -> refused.
        AssertQuerySqlRefused(db, ts, "qBadLeft2", QueryFamily.Select,
        [
            Row(QueryAttributes.Start, flag: 0),
            Row(QueryAttributes.End),
            Row(QueryAttributes.Output, flag: 0, expression: "Heats.Heat"),
            Row(QueryAttributes.Join, flag: 2, name1: "Heats", name2: "CompEvents", expression: "Heats.Heat = CompEvents.Heat", ord: 1),
            Row(QueryAttributes.Join, flag: 2, name1: "Heats", name2: "CompEvents", expression: "Heats.F_Lev = CompEvents.F_Lev", ord: 2),
            Row(QueryAttributes.Source, name1: "Heats", ord: 1),
            Row(QueryAttributes.Source, name1: "CompEvents", ord: 2),
        ]);

        // 5. SELECT with 3 same-pair INNER JOIN rows -> refused.
        AssertQuerySqlRefused(db, ts, "qBadInner3", QueryFamily.Select,
        [
            Row(QueryAttributes.Start, flag: 0),
            Row(QueryAttributes.End),
            Row(QueryAttributes.Output, flag: 0, expression: "Heats.Heat"),
            Row(QueryAttributes.Join, flag: 1, name1: "Heats", name2: "CompEvents", expression: "Heats.Heat = CompEvents.Heat", ord: 1),
            Row(QueryAttributes.Join, flag: 1, name1: "Heats", name2: "CompEvents", expression: "Heats.F_Lev = CompEvents.F_Lev", ord: 2),
            Row(QueryAttributes.Join, flag: 1, name1: "Heats", name2: "CompEvents", expression: "Heats.Pts = CompEvents.Bonus", ord: 3),
            Row(QueryAttributes.Source, name1: "Heats", ord: 1),
            Row(QueryAttributes.Source, name1: "CompEvents", ord: 2),
        ]);
    }

    private static void AssertQuerySqlRefused(WritableSqlFixture db, ulong ts, string name, QueryFamily family, IReadOnlyList<QueryRow> rows)
    {
        SchemaWriter writer = db.OpenSchemaWriter(out string? wFail)!;
        Assert.Null(wFail);
        SchemaOutcome outcome = writer.CreateQueryDef(db.Workspace, new CreateQueryDefRequest(name, family, rows), ts, ts, out _);
        Assert.True(outcome.Succeeded, outcome.Refused?.NotWritten ?? outcome.Accepted.Detail);
        db.OnSchemaPublished(outcome.ExtentPages);
        (MutationOpen flushOpen, _) = db.Workspace.FlushDeferredCatalogCommit(db.Cache);
        Assert.Equal(MutationOpen.None, flushOpen);
        db.OnSchemaPublished(Math.Max(db.PageCount, db.Cache.KnownExtentPages));
        QueryCatalog qcat = ReadQueries(db.Image.Snapshot());
        SavedQuery sq = Assert.Single(qcat.Queries, q => q.Name == name);
        RenderedSql rendered = QuerySql.Render(sq);
        Assert.Null(rendered.Text);
        Assert.NotNull(rendered.NotModelled);
    }

    private static QueryRow Row(byte attr, short? flag = null, string? name1 = null, string? name2 = null, string? expression = null, int ord = 1) =>
        new(default, 0, attr, expression, flag, null, name1, name2, [0, 0, 0, (byte)ord]);

    private static List<string> ReadQuery(ISqlDatabase db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
        Assert.Null(openFail);
        return ReadRows(cur!);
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
                Assert.True(cursor.Read(c, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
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
        VarType.I4 => ((int)v.Int64).ToString(CultureInfo.InvariantCulture),
        VarType.R8 => v.Double.ToString("R", CultureInfo.InvariantCulture),
        VarType.Currency => (v.Int64 / 10000m).ToString("0.####", CultureInfo.InvariantCulture),
        VarType.Bstr => Marshal.PtrToStringBSTR(v.Pointer),
        VarType.Bool => ((short)v.Int64).ToString(CultureInfo.InvariantCulture),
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
