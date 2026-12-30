using System.Runtime.InteropServices;

using CalcDb.Expressions;
using CalcDb.Foundation;
using CalcDb.Sql.Execution;
using CalcDb.Sql.Planning;
using CalcDb.Sql.Specialization;
using CalcDb.Sql.Spill;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave R8 acceptance tests:
/// <list type="bullet">
///   <item>Live Family 4 <see cref="IPhysicalOperator"/>s: <see cref="SetOp"/>, <see cref="SubqueryApplyOp"/>, <see cref="CrosstabOp"/>, and <see cref="PhysicalPlanBuilder.TryBuildFamily1To4"/>.</item>
///   <item>Honest live <c>K-PLAN</c> telemetry populated directly at <see cref="SelectCursor.Open"/> (zero shadow recompile).</item>
///   <item>Bulk batch read API (<see cref="SelectCursor.TryReadCurrentRow"/> and <see cref="SelectCursor.ReadBatch"/>) ready for DAO/ADO <c>GetRows</c>.</item>
/// </list>
/// </summary>
public sealed unsafe class W14Family4AndMonolithRetirementTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";

    private static void ExecOk(WritableSqlFixture db, string sql)
    {
        ActionOutcome res = ActionExecutor.Execute(sql, db, options: 128);
        Assert.True(res.Succeeded, $"DDL/DML failed for '{sql}': {res.Failure}");
    }

    private static string FormatVariant(in NativeVariant v) => (VarType)v.Vt switch
    {
        VarType.Null => "<NULL>",
        VarType.Empty => "<EMPTY>",
        VarType.UI1 => ((byte)v.Int64).ToString(),
        VarType.I2 => ((short)v.Int64).ToString(),
        VarType.I4 => ((int)v.Int64).ToString(),
        VarType.I8 => v.Int64.ToString(),
        VarType.Bool => v.Int64 != 0 ? "True" : "False",
        VarType.Currency => (v.Int64 / 10000m).ToString("0.####", System.Globalization.CultureInfo.InvariantCulture),
        VarType.R4 => BitConverter.Int32BitsToSingle((int)v.Int64).ToString("G9", System.Globalization.CultureInfo.InvariantCulture),
        VarType.R8 => v.Double.ToString("G15", System.Globalization.CultureInfo.InvariantCulture),
        VarType.Date => v.Double.ToString("G15", System.Globalization.CultureInfo.InvariantCulture),
        VarType.Decimal => OwnedVariant.ReadDecimal(in v).ToDecimal().ToString(System.Globalization.CultureInfo.InvariantCulture),
        VarType.Bstr => v.Pointer == 0 ? "" : MemoryMarshal.Cast<byte, char>(Bstrs.Bytes(v.Pointer)).ToString(),
        _ => $"{(VarType)v.Vt}:{v.Int64}",
    };

    private static List<string[]> DrainStrings(SelectCursor cursor)
    {
        var rows = new List<string[]>();
        cursor.MoveFirst();
        while (!cursor.Eof)
        {
            Assert.Null(cursor.FetchFailure);
            var row = new string[cursor.Columns.Count];
            for (int c = 0; c < cursor.Columns.Count; c++)
            {
                Assert.True(cursor.Read(c, out NativeVariant v, out SqlFailure? rf), $"Read({c}) failed: {rf}");
                row[c] = FormatVariant(v);
            }
            rows.Add(row);
            cursor.MoveNext();
        }
        return rows;
    }

    private static List<string[]> DrainOperatorStrings(IPhysicalOperator op, PhysicalExecutionContext ctx)
    {
        Assert.True(op.Open(ctx, out SqlFailure? openFail), $"Operator.Open failed: {openFail}");
        var rows = new List<string[]>();
        while (true)
        {
            PullStatus st = op.PullNext(ctx, out PhysicalRow pr, out SqlFailure? pullFail);
            Assert.Null(pullFail);
            if (st == PullStatus.End)
            {
                break;
            }
            Assert.Equal(PullStatus.Row, st);
            Assert.NotNull(pr.MaterializedValues);
            var row = new string[pr.MaterializedValues!.Length];
            for (int i = 0; i < row.Length; i++)
            {
                row[i] = FormatVariant(pr.MaterializedValues[i]);
                SelectValues.Clear(ref pr.MaterializedValues[i]);
            }
            rows.Add(row);
        }
        return rows;
    }

    // =========================================================================
    // 1. Live SetOp: UNION, UNION ALL, Spilled UNION, TOP N early stop, Decimal rescaling
    // =========================================================================

    [Fact]
    public void Family4_SetOp_Union_UnionAll_SpilledUnion_TopEarlyStop_AndDecimalRescaling()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE A (Id LONG, Label TEXT(30))");
        ExecOk(db, "CREATE TABLE B (Id LONG, Label TEXT(30))");
        ExecOk(db, "CREATE TABLE BadArm (Id LONG, Txt TEXT(20))");
        Assert.True(ActionExecutor.Execute("CREATE TABLE DecT (Amt DECIMAL(18, 4))", db, options: 128, source: ActionErrorSource.Ado).Succeeded);
        ExecOk(db, "CREATE TABLE CurT (Amt CURRENCY)");

        for (int i = 1; i <= 40; i++)
        {
            ExecOk(db, $"INSERT INTO A VALUES ({i}, 'Row{i}')");
            ExecOk(db, $"INSERT INTO B VALUES ({i + 20}, 'Row{i + 20}')");
        }
        ExecOk(db, "INSERT INTO BadArm VALUES (1, 'not_a_number')");
        ExecOk(db, "INSERT INTO DecT VALUES (12.3400)");
        ExecOk(db, "INSERT INTO CurT VALUES (56.78)");
        db.OnSchemaPublished(db.PageCount);

        // 1a. Live UNION ALL via SelectCursor AND standalone SetOp via PhysicalPlanBuilder.TryBuildFamily1To4
        using (BoundSelect? unionAll = BoundSelect.Prepare("SELECT Id, Label FROM A UNION ALL SELECT Id, Label FROM B", db, out SqlFailure? f1))
        {
            Assert.Null(f1);
            using SelectCursor? cur = SelectCursor.Open(unionAll!, db, ResultKind.Snapshot, out SqlFailure? of1);
            Assert.Null(of1);
            Assert.NotNull(cur!.InstalledPhysicalPlan);
            Assert.True(PhysicalPlanBuilder.IsFamily1To4PlanTree(cur.InstalledPhysicalPlan!.Root));
            List<string[]> cursorRows = DrainStrings(cur);
            Assert.Equal(80, cursorRows.Count);

            Assert.True(PhysicalPlanBuilder.TryBuildFamily1To4(
                cur.InstalledPhysicalPlan.Root, unionAll!, db, out IPhysicalOperator? op, out Family1PipelineInfo info));
            Assert.True(info.UsesSetOp);
            Assert.IsType<SetOp>(op);
            using (op!)
            {
                var ctx = new PhysicalExecutionContext(db, unionAll!, ResultKind.Snapshot);
                List<string[]> opRows = DrainOperatorStrings(op, ctx);
                Assert.Equal(80, opRows.Count);
                Assert.Equal(cursorRows[0], opRows[0]);
                Assert.Equal(cursorRows[79], opRows[79]);
            }
        }

        // 1b. Live spilled UNION distinct under tight SqlExecutionBudget -> exact 60 unique rows + HashStateTransferred!
        using (BoundSelect? unionDistinct = BoundSelect.Prepare("SELECT Id, Label FROM A UNION SELECT Id, Label FROM B", db, out SqlFailure? f2))
        {
            Assert.Null(f2);
            using var store = new MemorySqlTempStore();
            var opts = new SqlExecutionOptions
            {
                Budget = new SqlExecutionBudget(ordinaryLimitBytes: 512, cleanupReserveBytes: 8192, residentDirectoryLimitBytes: 512),
                TempStore = store,
                MaxDirectoryEntries = 4,
            };
            using SelectCursor? cur = SelectCursor.Open(unionDistinct!, db, ResultKind.Snapshot, null, opts, out SqlFailure? of2);
            Assert.Null(of2);
            List<string[]> rows = DrainStrings(cur!);
            Assert.Equal(60, rows.Count);
            Assert.Equal("1", rows[0][0]);
            Assert.Equal("60", rows[59][0]);

            InstalledPlanDiagnostic diag = cur!.CaptureInstalledPlanDiagnostic();
            Assert.True(diag.HasExecuted);
            Assert.Contains(diag.ContinuationEvents, static e => e.Kind == PlanContinuationEventKind.HashStateTransferred);
            Assert.Equal(store.CreatedCount, store.DeletedCount);
        }

        // 1c. TOP N early-stop over derived UNION ALL: late failing arm (`CLng(Txt)`) is NEVER reached!
        using (BoundSelect? topEarly = BoundSelect.Prepare(
            "SELECT TOP 5 Id FROM (SELECT Id FROM A UNION ALL SELECT CLng(Txt) AS Id FROM BadArm) AS U", db, out SqlFailure? f3))
        {
            Assert.Null(f3);
            using SelectCursor? cur = SelectCursor.Open(topEarly!, db, ResultKind.Snapshot, out SqlFailure? of3);
            Assert.Null(of3);
            List<string[]> rows = DrainStrings(cur!);
            Assert.Equal(5, rows.Count);
            Assert.Equal("1", rows[0][0]);
            Assert.Equal("5", rows[4][0]);
        }

        // 1d. Decimal + Currency UNION rescaling (DECIMAL(18,4) + CURRENCY -> VT_DECIMAL preserved exactly)
        using (BoundSelect? decUnion = BoundSelect.Prepare("SELECT Amt FROM DecT UNION SELECT Amt FROM CurT", db, out SqlFailure? f4))
        {
            Assert.Null(f4);
            using SelectCursor? cur = SelectCursor.Open(decUnion!, db, ResultKind.Snapshot, out SqlFailure? of4);
            Assert.Null(of4);
            cur!.MoveFirst();
            Assert.True(cur.Read(0, out NativeVariant v0, out SqlFailure? r0));
            Assert.Null(r0);
            Assert.Equal((ushort)VarType.Decimal, v0.Vt);
            Assert.Equal(12.34m, OwnedVariant.ReadDecimal(in v0).ToDecimal());
            cur.MoveNext();
            Assert.True(cur.Read(0, out NativeVariant v1, out SqlFailure? r1));
            Assert.Null(r1);
            Assert.Equal((ushort)VarType.Decimal, v1.Vt);
            Assert.Equal(56.78m, OwnedVariant.ReadDecimal(in v1).ToDecimal());
        }
    }

    // =========================================================================
    // 2. Live SubqueryApplyOp: Correlated EXISTS, DecorrelatedExistsTop, Scalar 3354, Cached IN/NOT IN
    // =========================================================================

    [Fact]
    public void Family4_SubqueryApplyOp_Exists_DecorrelatedTop_Scalar3354_AndCachedSetInNotIn()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE OuterT (Id LONG CONSTRAINT PK_Outer PRIMARY KEY, Dept LONG, Name TEXT(20))");
        ExecOk(db, "CREATE TABLE InnerT (Id LONG CONSTRAINT PK_Inner PRIMARY KEY, OuterId LONG, Val LONG)");

        for (int i = 1; i <= 10; i++)
        {
            ExecOk(db, $"INSERT INTO OuterT VALUES ({i}, {i % 3}, 'O{i}')");
        }
        ExecOk(db, "INSERT INTO InnerT VALUES (1, 2, 200)");
        ExecOk(db, "INSERT INTO InnerT VALUES (2, 4, 400)");
        ExecOk(db, "INSERT INTO InnerT VALUES (3, 4, 401)");
        ExecOk(db, "INSERT INTO InnerT VALUES (4, 6, 600)");
        db.OnSchemaPublished(db.PageCount);

        // 2a. Correlated EXISTS (live cursor + standalone SubqueryApplyOp via PhysicalPlanBuilder.TryBuildFamily1To4)
        using (BoundSelect? existsPlan = BoundSelect.Prepare(
            "SELECT Id FROM OuterT WHERE EXISTS (SELECT 1 FROM InnerT WHERE InnerT.OuterId = OuterT.Id) ORDER BY Id", db, out SqlFailure? f1))
        {
            Assert.Null(f1);
            using SelectCursor? cur = SelectCursor.Open(existsPlan!, db, ResultKind.Snapshot, out SqlFailure? of1);
            Assert.Null(of1);
            Assert.NotNull(cur!.InstalledPhysicalPlan);
            Assert.True(PhysicalPlanBuilder.IsFamily1To4PlanTree(cur.InstalledPhysicalPlan!.Root));
            List<string[]> rows = DrainStrings(cur);
            Assert.Equal(["2", "4", "6"], rows.Select(static r => r[0]).ToArray());

            InstalledPlanDiagnostic diag = cur.CaptureInstalledPlanDiagnostic();
            Assert.True(diag.HasExecuted);
            Assert.Contains(diag.OperatorGraph, static n => n.Kind == PlanOperatorKind.Subquery && n.WasExecuted);
        }

        // 2b. Standalone SubqueryApplyOp direct pull execution
        using (BoundSelect? directExists = BoundSelect.Prepare(
            "SELECT Id FROM OuterT WHERE EXISTS (SELECT 1 FROM InnerT WHERE InnerT.OuterId = OuterT.Id)", db, out SqlFailure? f2))
        {
            Assert.Null(f2);
            (PhysicalPlan phys, _) = SelectCursor.ExplainPlan(directExists!, db, ResultKind.Snapshot);
            Assert.True(PhysicalPlanBuilder.TryBuildFamily1To4(
                phys.Root, directExists!, db, out IPhysicalOperator? op, out Family1PipelineInfo info));
            Assert.True(info.UsesSubqueryApply);
            Assert.NotNull(op);
            using (op!)
            {
                var ctx = new PhysicalExecutionContext(db, directExists!, ResultKind.Snapshot);
                List<string[]> rows = DrainOperatorStrings(op!, ctx);
                Assert.Equal(["2", "4", "6"], rows.Select(static r => r[0]).OrderBy(int.Parse).ToArray());
            }
        }

        // 2c. DecorrelatedExistsTop: correlated EXISTS with TOP 2 ORDER BY
        using (BoundSelect? topExists = BoundSelect.Prepare(
            "SELECT Id FROM OuterT WHERE EXISTS (SELECT TOP 2 OuterId FROM InnerT WHERE InnerT.OuterId = OuterT.Id ORDER BY Val DESC) ORDER BY Id", db, out SqlFailure? f3))
        {
            Assert.Null(f3);
            using SelectCursor? cur = SelectCursor.Open(topExists!, db, ResultKind.Snapshot, out SqlFailure? of3);
            Assert.Null(of3);
            List<string[]> rows = DrainStrings(cur!);
            Assert.Equal(["4", "6"], rows.Select(static r => r[0]).ToArray());
        }

        // 2d. Multi-row scalar subquery fails with ACE 3354 at SelectCursor.Open (T-SQL-26..30)
        using (BoundSelect? multiScalar = BoundSelect.Prepare(
            "SELECT Id, (SELECT Val FROM InnerT WHERE InnerT.OuterId = OuterT.Id) AS S FROM OuterT WHERE Id = 4", db, out SqlFailure? f4))
        {
            Assert.Null(f4);
            using SelectCursor? cur = SelectCursor.Open(multiScalar!, db, ResultKind.Snapshot, out SqlFailure? of4);
            Assert.Null(cur);
            Assert.NotNull(of4);
            Assert.Equal(3354, of4!.Number);
        }

        // 2e. Cached uncorrelated IN / NOT IN via SubqueryExecutionCache
        using (BoundSelect? inPlan = BoundSelect.Prepare("SELECT Id FROM OuterT WHERE Id IN (SELECT OuterId FROM InnerT) ORDER BY Id", db, out SqlFailure? f5))
        using (BoundSelect? notInPlan = BoundSelect.Prepare("SELECT Id FROM OuterT WHERE Id NOT IN (SELECT OuterId FROM InnerT) ORDER BY Id", db, out SqlFailure? f6))
        {
            Assert.Null(f5);
            Assert.Null(f6);
            using SelectCursor? inCur = SelectCursor.Open(inPlan!, db, ResultKind.Snapshot, out SqlFailure? of5);
            using SelectCursor? notInCur = SelectCursor.Open(notInPlan!, db, ResultKind.Snapshot, out SqlFailure? of6);
            Assert.Null(of5);
            Assert.Null(of6);
            Assert.Equal(["2", "4", "6"], DrainStrings(inCur!).Select(static r => r[0]).ToArray());
            Assert.Equal(["1", "3", "5", "7", "8", "9", "10"], DrainStrings(notInCur!).Select(static r => r[0]).ToArray());
        }
    }

    // =========================================================================
    // 3. Live CrosstabOp: Dynamic Pivot & Fixed IN (...) Pivot
    // =========================================================================

    [Fact]
    public void Family4_CrosstabOp_DynamicAndFixedInPivots_ExactHeadingsAndValues()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE Sales (Region TEXT(20), Quarter TEXT(10), Amount LONG)");
        ExecOk(db, "INSERT INTO Sales VALUES ('East', 'Q1', 100)");
        ExecOk(db, "INSERT INTO Sales VALUES ('East', 'Q1', 50)");
        ExecOk(db, "INSERT INTO Sales VALUES ('East', 'Q2', 200)");
        ExecOk(db, "INSERT INTO Sales VALUES ('West', 'Q2', 300)");
        ExecOk(db, "INSERT INTO Sales VALUES ('West', 'Q3', 400)");
        db.OnSchemaPublished(db.PageCount);

        // 3a. Dynamic pivot via SelectCursor + standalone CrosstabOp via PhysicalPlanBuilder.TryBuildFamily1To4
        using (BoundSelect? dynXtab = BoundSelect.Prepare(
            "TRANSFORM Sum(Amount) SELECT Region FROM Sales GROUP BY Region PIVOT Quarter", db, out SqlFailure? f1))
        {
            Assert.Null(f1);
            using SelectCursor? cur = SelectCursor.Open(dynXtab!, db, ResultKind.Snapshot, out SqlFailure? of1);
            Assert.Null(of1);
            Assert.NotNull(cur!.InstalledPhysicalPlan);
            Assert.True(PhysicalPlanBuilder.IsFamily1To4PlanTree(cur.InstalledPhysicalPlan!.Root));
            Assert.Equal(["Region", "Q1", "Q2", "Q3"], cur.Columns.Select(static c => c.Name).ToArray());

            List<string[]> rows = DrainStrings(cur);
            Assert.Equal(2, rows.Count);
            Assert.Equal(["East", "150", "200", "<NULL>"], rows[0]);
            Assert.Equal(["West", "<NULL>", "300", "400"], rows[1]);

            InstalledPlanDiagnostic diag = cur.CaptureInstalledPlanDiagnostic();
            Assert.True(diag.HasExecuted);
            Assert.Contains(diag.OperatorGraph, static n => n.Kind == PlanOperatorKind.Crosstab && n.WasExecuted);

            Assert.True(PhysicalPlanBuilder.TryBuildFamily1To4(
                cur.InstalledPhysicalPlan.Root, dynXtab!, db, out IPhysicalOperator? op, out Family1PipelineInfo info));
            Assert.True(info.UsesCrosstab);
            CrosstabOp xtabOp = Assert.IsType<CrosstabOp>(op);
            using (xtabOp)
            {
                var ctx = new PhysicalExecutionContext(db, dynXtab!, ResultKind.Snapshot);
                List<string[]> opRows = DrainOperatorStrings(xtabOp, ctx);
                Assert.Equal(1, xtabOp.RowHeadingCount);
                Assert.Equal(3, xtabOp.PivotWidth);
                Assert.Equal(["Region", "Q1", "Q2", "Q3"], xtabOp.RuntimeColumns!.Select(static c => c.Name).ToArray());
                Assert.Equal(rows[0], opRows[0]);
                Assert.Equal(rows[1], opRows[1]);
            }
        }

        // 3b. Fixed IN (...) pivot preserves explicit column order including empty bucket 'Q4'
        using (BoundSelect? fixedXtab = BoundSelect.Prepare(
            "TRANSFORM Sum(Amount) SELECT Region FROM Sales GROUP BY Region PIVOT Quarter IN ('Q3', 'Q1', 'Q4')", db, out SqlFailure? f2))
        {
            Assert.Null(f2);
            using SelectCursor? cur = SelectCursor.Open(fixedXtab!, db, ResultKind.Snapshot, out SqlFailure? of2);
            Assert.Null(of2);
            Assert.Equal(["Region", "Q3", "Q1", "Q4"], cur!.Columns.Select(static c => c.Name).ToArray());
            List<string[]> rows = DrainStrings(cur);
            Assert.Equal(2, rows.Count);
            Assert.Equal(["East", "<NULL>", "150", "<NULL>"], rows[0]);
            Assert.Equal(["West", "400", "<NULL>", "<NULL>"], rows[1]);
        }
    }

    // =========================================================================
    // 4. Honest Live K-PLAN: Populated Directly at Open (Zero Shadow Recompile)
    // =========================================================================

    [Fact]
    public void LiveKPlan_InstalledPhysicalPlanPopulatedAtOpen_ExactSameInstanceAndHonestTelemetry()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE Orders (OrderId LONG CONSTRAINT PK_Orders PRIMARY KEY, CustId LONG, Amount LONG)");
        ExecOk(db, "CREATE INDEX IX_Orders_Cust ON Orders (CustId)");
        ExecOk(db, "CREATE TABLE Customers (CustId LONG CONSTRAINT PK_Cust PRIMARY KEY, Name TEXT(30))");
        for (int c = 1; c <= 10; c++)
        {
            ExecOk(db, $"INSERT INTO Customers VALUES ({c}, 'C{c}')");
        }
        for (int o = 1; o <= 100; o++)
        {
            ExecOk(db, $"INSERT INTO Orders VALUES ({o}, {(o % 10) + 1}, {o * 5})");
        }
        db.OnSchemaPublished(db.PageCount);

        // 4a. Single-table indexed seek: InstalledPhysicalPlan is NON-NULL immediately after Open (BEFORE CaptureInstalledPlanDiagnostic!)
        using (BoundSelect? plan = BoundSelect.Prepare("SELECT OrderId, Amount FROM Orders WHERE CustId = 3", db, out SqlFailure? bf))
        {
            Assert.Null(bf);
            using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
            Assert.Null(of);
            Assert.NotNull(cur);

            PhysicalPlan? planAtOpen = cur!.InstalledPhysicalPlan;
            Assert.NotNull(planAtOpen); // Wave R8 contract: populated directly at Open!

            InstalledPlanDiagnostic midDiag = cur.CaptureInstalledPlanDiagnostic();
            Assert.Same(planAtOpen, cur.InstalledPhysicalPlan); // Zero shadow recompile!
            Assert.True(midDiag.HasExecuted);
            Assert.Equal("Running", midDiag.CompletionDisposition);
            InstalledOperatorNode seekNode = Assert.Single(midDiag.OperatorGraph, static n => n.Kind == PlanOperatorKind.IndexSeek);
            Assert.True(midDiag.ExecutedIndexSeek(seekNode.OperatorId));

            List<string[]> rows = DrainStrings(cur);
            Assert.Equal(10, rows.Count);

            InstalledPlanDiagnostic endDiag = cur.CaptureInstalledPlanDiagnostic();
            Assert.Same(planAtOpen, cur.InstalledPhysicalPlan);
            Assert.Equal(midDiag.ExecutionId, endDiag.ExecutionId);
            Assert.Equal("Completed", endDiag.CompletionDisposition);
            Assert.Equal(10, endDiag.ExportSqlPlanCounters().DemandedRows);
        }

        // 4b. Multi-table join + spill: live InstalledPhysicalPlan at Open + live INLJ/GraceHash spill telemetry
        using (BoundSelect? joinPlan = BoundSelect.Prepare(
            "SELECT o.OrderId, c.Name FROM Orders AS o INNER JOIN Customers AS c ON o.CustId = c.CustId ORDER BY o.OrderId", db, out SqlFailure? jbf))
        {
            Assert.Null(jbf);
            using var store = new MemorySqlTempStore();
            var opts = new SqlExecutionOptions
            {
                Budget = new SqlExecutionBudget(ordinaryLimitBytes: 1024, cleanupReserveBytes: 8192),
                TempStore = store,
                PlanCache = db.PlanCache,
            };
            using SelectCursor? cur = SelectCursor.Open(joinPlan!, db, ResultKind.Snapshot, null, opts, out SqlFailure? jof);
            Assert.Null(jof);
            PhysicalPlan? joinPlanAtOpen = cur!.InstalledPhysicalPlan;
            Assert.NotNull(joinPlanAtOpen);

            List<string[]> rows = DrainStrings(cur);
            Assert.Equal(100, rows.Count);

            InstalledPlanDiagnostic diag = cur.CaptureInstalledPlanDiagnostic();
            Assert.Same(joinPlanAtOpen, cur.InstalledPhysicalPlan);
            Assert.True(diag.HasExecuted);
            Assert.Equal("Completed", diag.CompletionDisposition);
            Assert.Equal(100, diag.ExportSqlPlanCounters().DemandedRows);
            Assert.True(diag.ExportSqlPlanCounters().SpillBytes > 0);
        }
    }

    // =========================================================================
    // 5. Bulk Batch Read API: TryReadCurrentRow & ReadBatch
    // =========================================================================

    [Fact]
    public void BulkBatchReadApi_TryReadCurrentRowAndReadBatch_ExactParity_Boundaries_AndZeroLeakOnError()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE Items (Id LONG CONSTRAINT PK_Items PRIMARY KEY, Label TEXT(30), Price CURRENCY, Flag YESNO, Denom LONG)");
        ExecOk(db, "INSERT INTO Items VALUES (1, 'Alpha', 10.25, True, 2)");
        ExecOk(db, "INSERT INTO Items VALUES (2, 'Beta', 20.50, False, 4)");
        ExecOk(db, "INSERT INTO Items VALUES (3, NULL, 30.75, True, 0)"); // Denom = 0 for error test
        ExecOk(db, "INSERT INTO Items VALUES (4, 'Delta', 40.00, False, 5)");
        ExecOk(db, "INSERT INTO Items VALUES (5, 'Epsilon', 50.125, True, 1)");
        db.OnSchemaPublished(db.PageCount);

        // 5a. Multi-type exact parity across full batches, partial final batch, and EOF boundary
        using (BoundSelect? plan = BoundSelect.Prepare("SELECT Id, Label, Price, Flag FROM Items ORDER BY Id", db, out SqlFailure? bf))
        {
            Assert.Null(bf);

            List<string[]> expected;
            using (SelectCursor? scalarCur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? sf))
            {
                Assert.Null(sf);
                expected = DrainStrings(scalarCur!);
            }

            using SelectCursor? batchCur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
            Assert.Null(of);
            int cols = batchCur!.Columns.Count;
            Assert.Equal(4, cols);

            var collected = new List<string[]>();
            var buffer = new NativeVariant[2 * cols];

            // Batch 1: 2 rows -> cursor sits on row 2 (Id = 3)
            Assert.True(batchCur.ReadBatch(2, buffer, out int read1, out SqlFailure? f1));
            Assert.Null(f1);
            Assert.Equal(2, read1);
            Assert.False(batchCur.Eof);
            Assert.Equal(2, batchCur.CurrentOrdinal);
            AppendAndClearBatch(buffer, read1, cols, collected);

            // Single-row TryReadCurrentRow on row 2 (Id = 3) then advance
            var singleRow = new NativeVariant[cols];
            Assert.True(batchCur.TryReadCurrentRow(singleRow, out SqlFailure? sfRow));
            Assert.Null(sfRow);
            AppendAndClearBatch(singleRow, 1, cols, collected);
            batchCur.MoveNext();

            // Batch 2: ask for 4 rows when only 2 remain -> partial final batch (rowsRead == 2), cursor now at EOF
            var bigBuf = new NativeVariant[4 * cols];
            Assert.True(batchCur.ReadBatch(4, bigBuf, out int read2, out SqlFailure? f2));
            Assert.Null(f2);
            Assert.Equal(2, read2);
            Assert.True(batchCur.Eof);
            AppendAndClearBatch(bigBuf, read2, cols, collected);

            // Batch 3 at EOF -> succeeds with 0 rows
            Assert.True(batchCur.ReadBatch(3, bigBuf, out int read3, out SqlFailure? f3));
            Assert.Null(f3);
            Assert.Equal(0, read3);

            // TryReadCurrentRow at EOF -> fails ACE 3021 (No current record)
            Assert.False(batchCur.TryReadCurrentRow(singleRow, out SqlFailure? eofFail));
            Assert.NotNull(eofFail);
            Assert.Equal(3021, eofFail!.Number);

            Assert.Equal(expected.Count, collected.Count);
            for (int r = 0; r < expected.Count; r++)
            {
                Assert.Equal(expected[r], collected[r]);
            }
        }

        // 5b. 0-row cursor ReadBatch returns true with rowsRead == 0
        using (BoundSelect? emptyPlan = BoundSelect.Prepare("SELECT Id, Label FROM Items WHERE Id > 999", db, out SqlFailure? ebf))
        {
            Assert.Null(ebf);
            using SelectCursor? emptyCur = SelectCursor.Open(emptyPlan!, db, ResultKind.Snapshot, out SqlFailure? eof);
            Assert.Null(eof);
            Assert.True(emptyCur!.Eof);
            var buf = new NativeVariant[4 * 2];
            Assert.True(emptyCur.ReadBatch(4, buf, out int rowsRead, out SqlFailure? rf));
            Assert.Null(rf);
            Assert.Equal(0, rowsRead);
        }

        // 5c. Mid-batch read error (row 2 col 1 = 100 / 0 after BSTR col 0): exact rowsRead == 2 & zero leaked variants in row 2!
        using (BoundSelect? errPlan = BoundSelect.Prepare("SELECT Label & '_tag' AS L, 100 / Denom AS Q FROM Items ORDER BY Id", db, out SqlFailure? errBf))
        {
            Assert.Null(errBf);
            using SelectCursor? errCur = SelectCursor.Open(errPlan!, db, ResultKind.Snapshot, out SqlFailure? errOf);
            Assert.Null(errOf);
            var buf = new NativeVariant[5 * 2];
            Assert.False(errCur!.ReadBatch(5, buf, out int rowsRead, out SqlFailure? batchFail));
            Assert.NotNull(batchFail);
            Assert.Equal(11, batchFail!.Number); // ACE Division by zero
            Assert.Equal(2, rowsRead); // Exactly 2 complete rows written before failing row 2
            Assert.Equal(2, errCur.CurrentOrdinal); // Cursor still positioned on failing row 2

            // Row 2 column 0 MUST have been cleaned up (Vt == 0, Pointer == 0 -> zero BSTR leak!)
            Assert.Equal((ushort)VarType.Empty, buf[2 * 2].Vt);
            Assert.Equal(0, buf[2 * 2].Pointer);

            // Rows 0 and 1 are intact and owned by caller
            Assert.Equal("Alpha_tag", FormatVariant(buf[0]));
            Assert.Equal("Beta_tag", FormatVariant(buf[2]));
            for (int i = 0; i < rowsRead * 2; i++)
            {
                SelectValues.Clear(ref buf[i]);
            }
        }
    }

    private static void AppendAndClearBatch(NativeVariant[] buf, int rowsRead, int cols, List<string[]> dest)
    {
        for (int r = 0; r < rowsRead; r++)
        {
            var row = new string[cols];
            for (int c = 0; c < cols; c++)
            {
                int idx = (r * cols) + c;
                row[c] = FormatVariant(buf[idx]);
                SelectValues.Clear(ref buf[idx]);
            }
            dest.Add(row);
        }
    }

    // =========================================================================
    // 6. Gate 4 B-1 & M-3: Exact SpillFiles & SpillBytes (Zero 2x Inflation) + SetOp Spill Props
    // =========================================================================

    [Fact]
    public void Gate4_B1_M3_SpillTelemetry_NoDoubleCounting_AcrossUnionSortGroupByDistinct_AndStandaloneSetOp()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE BigT (Id LONG, Grp TEXT(40), Pad TEXT(60))");
        ExecOk(db, "CREATE TABLE BigU (Id LONG, Grp TEXT(40), Pad TEXT(60))");
        for (int i = 1; i <= 120; i++)
        {
            string padT = $"P{i:D4}_" + new string('X', 40);
            int uId = i + 60;
            string padU = $"P{uId:D4}_" + new string('X', 40);
            ExecOk(db, $"INSERT INTO BigT VALUES ({i}, 'G{i % 90:D3}_GRP_KEY_PAD', '{padT}')");
            ExecOk(db, $"INSERT INTO BigU VALUES ({uId}, 'G{uId % 90:D3}_GRP_KEY_PAD', '{padU}')");
        }
        db.OnSchemaPublished(db.PageCount);

        // 6a. Spilled UNION: SpillBytes == store.TotalBytesWritten (NOT 2x) and SpillFiles == runs (NOT 2x)
        using (BoundSelect? unionPlan = BoundSelect.Prepare(
            "SELECT Id, Grp, Pad FROM BigT UNION SELECT Id, Grp, Pad FROM BigU", db, out SqlFailure? f1))
        {
            Assert.Null(f1);
            using var store = new MemorySqlTempStore();
            var opts = new SqlExecutionOptions
            {
                Budget = new SqlExecutionBudget(2048, 8192, 2048),
                TempStore = store,
            };
            using SelectCursor? cur = SelectCursor.Open(unionPlan!, db, ResultKind.Snapshot, null, opts, out SqlFailure? of1);
            Assert.Null(of1);
            List<string[]> rows = DrainStrings(cur!);
            Assert.Equal(180, rows.Count);

            InstalledPlanDiagnostic diag = cur!.CaptureInstalledPlanDiagnostic();
            SqlPlanCounterExport exp = diag.ExportSqlPlanCounters();
            PlanContinuationEvent spillEv = Assert.Single(diag.ContinuationEvents, static e => e.Kind == PlanContinuationEventKind.HashStateTransferred);
            long expectedRuns = ParseReceiptLong(spillEv.RetainedInputReceipt, "runs=");
            long expectedWriteBytes = ParseReceiptLong(spillEv.RetainedInputReceipt, "writeBytes=");
            Assert.True(expectedRuns > 0);
            Assert.True(expectedWriteBytes > 0);
            Assert.Equal(expectedRuns, exp.SpillFiles);
            Assert.Equal(expectedWriteBytes, exp.SpillBytes);
            Assert.Equal(store.TotalBytesWritten, exp.SpillBytes);
            Assert.True(exp.DemandedBytes > 0);

            // Standalone SetOp via PhysicalPlanBuilder.TryBuildFamily1To4 populates DidSpill / SpillTempWriteBytes / SpillRunPartitionCount
            // and propagates spill counters onto context.Tracker when ExecutionOptions.PlanTracker is null (Gate 4 M-3).
            using var opStore = new MemorySqlTempStore();
            var opOpts = new SqlExecutionOptions
            {
                Budget = new SqlExecutionBudget(2048, 8192, 2048),
                TempStore = opStore,
            };
            Assert.True(PhysicalPlanBuilder.TryBuildFamily1To4(
                cur.InstalledPhysicalPlan!.Root, unionPlan!, db, out IPhysicalOperator? op, out _));
            SetOp setOp = Assert.IsType<SetOp>(op);
            using (setOp)
            {
                PlanExecutionTracker tracker = cur.InstalledPhysicalPlan.Template.BeginExecution();
                var ctx = new PhysicalExecutionContext(db, unionPlan!, ResultKind.Snapshot, executionOptions: opOpts, tracker: tracker);
                List<string[]> opRows = DrainOperatorStrings(setOp, ctx);
                Assert.Equal(180, opRows.Count);
                Assert.True(setOp.DidSpill);
                Assert.Equal(opStore.TotalBytesWritten, setOp.SpillTempWriteBytes);
                Assert.Equal(expectedRuns, setOp.SpillRunPartitionCount);
                SqlPlanCounterExport trackerExp = tracker.CaptureSnapshot().ExportSqlPlanCounters();
                Assert.Equal(setOp.SpillTempWriteBytes, trackerExp.SpillBytes);
                Assert.Equal(setOp.SpillRunPartitionCount, trackerExp.SpillFiles);
            }
        }

        // 6b. Spilled ORDER BY: exact 1x SpillFiles & SpillBytes
        using (BoundSelect? sortPlan = BoundSelect.Prepare(
            "SELECT Id, Pad FROM BigT ORDER BY Pad DESC, Id ASC", db, out SqlFailure? f2))
        {
            Assert.Null(f2);
            using var store = new MemorySqlTempStore();
            var opts = new SqlExecutionOptions
            {
                Budget = new SqlExecutionBudget(2048, 8192, 2048),
                TempStore = store,
            };
            using SelectCursor? cur = SelectCursor.Open(sortPlan!, db, ResultKind.Snapshot, null, opts, out SqlFailure? of2);
            Assert.Null(of2);
            Assert.Equal(120, DrainStrings(cur!).Count);
            InstalledPlanDiagnostic diag = cur!.CaptureInstalledPlanDiagnostic();
            SqlPlanCounterExport exp = diag.ExportSqlPlanCounters();
            PlanContinuationEvent spillEv = Assert.Single(diag.ContinuationEvents, static e => e.Kind == PlanContinuationEventKind.RunSpilled);
            long expectedRuns = ParseReceiptLong(spillEv.RetainedInputReceipt, "runs=");
            long expectedWriteBytes = ParseReceiptLong(spillEv.RetainedInputReceipt, "writeBytes=");
            Assert.True(expectedRuns > 0);
            Assert.True(expectedWriteBytes > 0);
            Assert.Equal(expectedRuns, exp.SpillFiles);
            Assert.Equal(expectedWriteBytes, exp.SpillBytes);
            Assert.Equal(store.TotalBytesWritten, exp.SpillBytes);
        }

        // 6c. Spilled GROUP BY: exact 1x SpillFiles & SpillBytes
        using (BoundSelect? grpPlan = BoundSelect.Prepare(
            "SELECT Grp, COUNT(*) AS C FROM BigT GROUP BY Grp", db, out SqlFailure? f3))
        {
            Assert.Null(f3);
            using var store = new MemorySqlTempStore();
            var opts = new SqlExecutionOptions
            {
                Budget = new SqlExecutionBudget(2048, 8192, 2048),
                TempStore = store,
            };
            using SelectCursor? cur = SelectCursor.Open(grpPlan!, db, ResultKind.Snapshot, null, opts, out SqlFailure? of3);
            Assert.Null(of3);
            Assert.Equal(90, DrainStrings(cur!).Count);
            InstalledPlanDiagnostic diag = cur!.CaptureInstalledPlanDiagnostic();
            SqlPlanCounterExport exp = diag.ExportSqlPlanCounters();
            PlanContinuationEvent spillEv = Assert.Single(diag.ContinuationEvents, static e => e.Kind == PlanContinuationEventKind.RunSpilled);
            long runs = ParseReceiptLong(spillEv.RetainedInputReceipt, "runs=");
            long evictions = ParseReceiptLong(spillEv.RetainedInputReceipt, "evictions=");
            long expectedWriteBytes = ParseReceiptLong(spillEv.RetainedInputReceipt, "writeBytes=");
            Assert.True(expectedWriteBytes > 0);
            Assert.Equal(Math.Max(1, Math.Max(runs, evictions)), exp.SpillFiles);
            Assert.Equal(expectedWriteBytes, exp.SpillBytes);
            Assert.Equal(store.TotalBytesWritten, exp.SpillBytes);
        }

        // 6d. Spilled DISTINCT: exact 1x SpillFiles & SpillBytes
        using (BoundSelect? distPlan = BoundSelect.Prepare(
            "SELECT DISTINCT Grp, Pad FROM BigT", db, out SqlFailure? f4))
        {
            Assert.Null(f4);
            using var store = new MemorySqlTempStore();
            var opts = new SqlExecutionOptions
            {
                Budget = new SqlExecutionBudget(2048, 8192, 2048),
                TempStore = store,
            };
            using SelectCursor? cur = SelectCursor.Open(distPlan!, db, ResultKind.Snapshot, null, opts, out SqlFailure? of4);
            Assert.Null(of4);
            Assert.Equal(120, DrainStrings(cur!).Count);
            InstalledPlanDiagnostic diag = cur!.CaptureInstalledPlanDiagnostic();
            SqlPlanCounterExport exp = diag.ExportSqlPlanCounters();
            PlanContinuationEvent spillEv = Assert.Single(diag.ContinuationEvents, static e => e.Kind == PlanContinuationEventKind.HashStateTransferred);
            long expectedRuns = ParseReceiptLong(spillEv.RetainedInputReceipt, "runs=");
            long expectedWriteBytes = ParseReceiptLong(spillEv.RetainedInputReceipt, "writeBytes=");
            Assert.True(expectedRuns > 1);
            Assert.True(expectedWriteBytes > 0);
            Assert.Equal(expectedRuns, exp.SpillFiles);
            Assert.Equal(expectedWriteBytes, exp.SpillBytes);
            Assert.Equal(store.TotalBytesWritten, exp.SpillBytes);
        }
    }

    // =========================================================================
    // 7. Gate 4 B-2 & M-1: GraceHashJoin Single RunSpilled + 3-Table Per-Operator Telemetry
    // =========================================================================

    [Fact]
    public void Gate4_B2_M1_GraceHashJoinSingleRunSpilled_AndThreeTablePerOperatorJoinTelemetry()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE Fact (Id LONG, DimAId LONG, DimBId LONG, Payload TEXT(50))");
        ExecOk(db, "CREATE TABLE DimA (Id LONG CONSTRAINT PK_DimA PRIMARY KEY, TagA TEXT(30))");
        ExecOk(db, "CREATE TABLE DimB (Id LONG CONSTRAINT PK_DimB PRIMARY KEY, TagB TEXT(30))");
        ExecOk(db, "CREATE TABLE LeftJ (K LONG, Pay TEXT(60))");
        ExecOk(db, "CREATE TABLE RightJ (K LONG, Pay TEXT(60))");

        for (int i = 1; i <= 30; i++)
        {
            ExecOk(db, $"INSERT INTO DimA VALUES ({i}, 'A{i}')");
            ExecOk(db, $"INSERT INTO DimB VALUES ({i}, 'B{i}')");
        }
        for (int i = 1; i <= 40; i++)
        {
            ExecOk(db, $"INSERT INTO Fact VALUES ({i}, {(i % 30) + 1}, {((i + 5) % 30) + 1}, 'F{i}')");
        }
        for (int i = 1; i <= 140; i++)
        {
            string pad = $"J{i:D4}_" + new string('Z', 40);
            ExecOk(db, $"INSERT INTO LeftJ VALUES ({i}, '{pad}')");
            ExecOk(db, $"INSERT INTO RightJ VALUES ({i}, '{pad}')");
        }
        db.OnSchemaPublished(db.PageCount);

        // 7a. Spilled 3-table / 2-table GraceHashJoin emits RunSpilled AT MOST ONCE per join operator (no duplicate!)
        using (BoundSelect? ghjPlan = BoundSelect.Prepare(
            "SELECT LeftJ.K, LeftJ.Pay, RightJ.Pay FROM LeftJ INNER JOIN RightJ ON LeftJ.K = RightJ.K", db, out SqlFailure? f1))
        {
            Assert.Null(f1);
            using var store = new MemorySqlTempStore();
            var opts = new SqlExecutionOptions
            {
                Budget = new SqlExecutionBudget(2048, 8192, 2048),
                TempStore = store,
            };
            using SelectCursor? cur = SelectCursor.Open(ghjPlan!, db, ResultKind.Snapshot, null, opts, out SqlFailure? of1);
            Assert.Null(of1);
            Assert.Equal(140, DrainStrings(cur!).Count);
            InstalledPlanDiagnostic diag = cur!.CaptureInstalledPlanDiagnostic();
            int runSpilledCount = diag.ContinuationEvents.Count(static e => e.Kind == PlanContinuationEventKind.RunSpilled);
            Assert.Equal(1, runSpilledCount);
            SqlPlanCounterExport exp = diag.ExportSqlPlanCounters();
            Assert.True(exp.SpillBytes > 0);
            Assert.True(exp.SpillFiles > 0);
        }

        // 7b. 3-table star join (Fact -> DimA -> DimB): per-operator INLJ seeks sum exactly once (no 2x inflation!)
        using (BoundSelect? starPlan = BoundSelect.Prepare(
            "SELECT Fact.Id, DimA.TagA, DimB.TagB FROM (Fact INNER JOIN DimA ON Fact.DimAId = DimA.Id) INNER JOIN DimB ON Fact.DimBId = DimB.Id",
            db, out SqlFailure? f2))
        {
            Assert.Null(f2);
            using SelectCursor? cur = SelectCursor.Open(starPlan!, db, ResultKind.Snapshot, out SqlFailure? of2);
            Assert.Null(of2);
            Assert.Equal(40, DrainStrings(cur!).Count);
            InstalledPlanDiagnostic diag = cur!.CaptureInstalledPlanDiagnostic();
            if (cur.ExecutedIndexedNestedLoopJoin && cur.ExecutedInljSeekCount > 0)
            {
                long totalProbesOnJoinNodes = diag.OperatorGraph
                    .Where(static n => n.Kind == PlanOperatorKind.Join && n.WasExecuted)
                    .Sum(n => diag.OperatorCounters[n.OperatorId].ComparisonHashProbes);
                Assert.Equal(cur.ExecutedInljSeekCount, totalProbesOnJoinNodes);
            }
        }
    }

    // =========================================================================
    // 8. Gate 4 B-3: SubqueryApply (NOT EXISTS, OR, multi-subquery) & ProjectOp UsesSubqueries
    // =========================================================================

    [Fact]
    public void Gate4_B3_SubqueryApply_NotExists_OrDisjunction_MultiSubquery_AndProjectOpUsesSubqueries()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE OuterT (Id LONG CONSTRAINT PK_Outer PRIMARY KEY, Name TEXT(20))");
        ExecOk(db, "CREATE TABLE InnerT (Id LONG CONSTRAINT PK_Inner PRIMARY KEY, OuterId LONG, Val LONG)");

        for (int i = 1; i <= 8; i++)
        {
            ExecOk(db, $"INSERT INTO OuterT VALUES ({i}, 'O{i}')");
        }
        ExecOk(db, "INSERT INTO InnerT VALUES (1, 2, 200)");
        ExecOk(db, "INSERT INTO InnerT VALUES (2, 4, 400)");
        ExecOk(db, "INSERT INTO InnerT VALUES (3, 4, 401)");
        ExecOk(db, "INSERT INTO InnerT VALUES (4, 6, 600)");
        db.OnSchemaPublished(db.PageCount);

        (string Sql, string[] Expected)[] cases =
        [
            (
                "SELECT Id FROM OuterT WHERE NOT EXISTS (SELECT 1 FROM InnerT WHERE InnerT.OuterId = OuterT.Id)",
                ["1", "3", "5", "7", "8"]
            ),
            (
                "SELECT Id FROM OuterT WHERE EXISTS (SELECT 1 FROM InnerT WHERE InnerT.OuterId = OuterT.Id) OR Id = 1",
                ["1", "2", "4", "6"]
            ),
            (
                "SELECT Id FROM OuterT WHERE EXISTS (SELECT 1 FROM InnerT WHERE InnerT.OuterId = OuterT.Id) AND NOT EXISTS (SELECT 1 FROM InnerT WHERE InnerT.OuterId = OuterT.Id AND InnerT.Val > 500)",
                ["2", "4"]
            ),
            (
                "SELECT (SELECT COUNT(*) FROM InnerT WHERE InnerT.OuterId = OuterT.Id) AS Cnt FROM OuterT WHERE Id IN (2, 4, 5)",
                ["0", "1", "2"]
            ),
        ];

        foreach ((string sql, string[] expectedSorted) in cases)
        {
            using BoundSelect? bound = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
            Assert.Null(bf);

            // Live SelectCursor
            using SelectCursor? cur = SelectCursor.Open(bound!, db, ResultKind.Snapshot, out SqlFailure? of);
            Assert.Null(of);
            string[] cursorActual = [.. DrainStrings(cur!).Select(static r => r[0]).OrderBy(int.Parse)];
            Assert.Equal(expectedSorted, cursorActual);

            // Standalone PhysicalPlanBuilder.TryBuildFamily1To4 exact parity!
            Assert.NotNull(cur!.InstalledPhysicalPlan);
            Assert.True(PhysicalPlanBuilder.TryBuildFamily1To4(
                cur.InstalledPhysicalPlan!.Root, bound!, db, out IPhysicalOperator? op, out Family1PipelineInfo info));
            Assert.True(info.UsesSubqueryApply);
            Assert.NotNull(op);
            using (op!)
            {
                var ctx = new PhysicalExecutionContext(db, bound!, ResultKind.Snapshot);
                string[] opActual = [.. DrainOperatorStrings(op!, ctx).Select(static r => r[0]).OrderBy(int.Parse)];
                Assert.Equal(expectedSorted, opActual);
            }
        }
    }

    // =========================================================================
    // 9. Gate 4 m-1 & m-2: ReadBatch Boundaries / Streaming WHERE Error + OpenCore Terminal Tracker
    // =========================================================================

    [Fact]
    public void Gate4_m1_m2_ReadBatchBoundaries_StreamingWhereFailure_AndOpenCoreFailureTrackerDisposition()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE BatchT (Id LONG, Label TEXT(20), Denom LONG)");
        ExecOk(db, "INSERT INTO BatchT VALUES (1, 'One', 2)");
        ExecOk(db, "INSERT INTO BatchT VALUES (2, 'Two', 4)");
        ExecOk(db, "INSERT INTO BatchT VALUES (3, 'Boom', 0)");
        ExecOk(db, "INSERT INTO BatchT VALUES (4, 'Four', 5)");
        ExecOk(db, "CREATE TABLE MultiSub (Id LONG, OuterId LONG, Val LONG)");
        ExecOk(db, "INSERT INTO MultiSub VALUES (1, 1, 10)");
        ExecOk(db, "INSERT INTO MultiSub VALUES (2, 1, 20)");
        db.OnSchemaPublished(db.PageCount);

        // 9a. ReadBatch boundary checks: negative maxRows, undersized destination, maxRows == 0, BOF -> ACE 3021
        using (BoundSelect? plan = BoundSelect.Prepare("SELECT Id, Label FROM BatchT ORDER BY Id", db, out SqlFailure? bf))
        {
            Assert.Null(bf);
            using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
            Assert.Null(of);

            Assert.Throws<ArgumentOutOfRangeException>(() =>
            {
                var buf = new NativeVariant[4];
                cur!.ReadBatch(-1, buf, out _, out _);
            });
            Assert.Throws<ArgumentException>(() =>
            {
                var tiny = new NativeVariant[3]; // needs 2 * 2 = 4
                cur!.ReadBatch(2, tiny, out _, out _);
            });

            // maxRows == 0 returns true with 0 rows and preserves cursor position
            var emptyBuf = new NativeVariant[2];
            Assert.True(cur!.ReadBatch(0, emptyBuf, out int zeroRead, out SqlFailure? zf));
            Assert.Null(zf);
            Assert.Equal(0, zeroRead);
            Assert.Equal(0, cur.CurrentOrdinal);

            // MovePrevious() to BOF -> ReadBatch fails with ACE 3021 (No current record)
            cur.MovePrevious();
            Assert.True(cur.Bof);
            Assert.False(cur.Eof);
            var bofBuf = new NativeVariant[4];
            Assert.False(cur.ReadBatch(2, bofBuf, out int bofRead, out SqlFailure? bofFail));
            Assert.Equal(0, bofRead);
            Assert.NotNull(bofFail);
            Assert.Equal(3021, bofFail!.Number);
        }

        // 9b. Mid-batch MoveNext() streaming WHERE fetch failure (ForwardOnly streams row-by-row; row 3 has Denom = 0)
        using (BoundSelect? whereFailPlan = BoundSelect.Prepare("SELECT Id, Label FROM BatchT WHERE 100 / Denom > 0", db, out SqlFailure? wbf))
        {
            Assert.Null(wbf);
            using SelectCursor? cur = SelectCursor.Open(whereFailPlan!, db, ResultKind.ForwardOnly, out SqlFailure? wof);
            Assert.Null(wof);
            var buf = new NativeVariant[4 * 2];
            Assert.False(cur!.ReadBatch(4, buf, out int rowsRead, out SqlFailure? fetchFail));
            Assert.NotNull(fetchFail);
            Assert.Equal(11, fetchFail!.Number); // ACE Division by zero
            Assert.Equal(2, rowsRead); // Rows 1 and 2 succeeded before MoveNext() hit row 3 WHERE failure
            var kept = new List<string[]>();
            AppendAndClearBatch(buf, rowsRead, 2, kept);
            Assert.Equal(["1", "One"], kept[0]);
            Assert.Equal(["2", "Two"], kept[1]);
        }

        // 9c. Caller-supplied PlanExecutionTracker is marked terminal ("Failed" / "Cancelled") when SelectCursor.Open fails (Gate 4 m-2)
        using (BoundSelect? scalarFailPlan = BoundSelect.Prepare(
            "SELECT Id, (SELECT Val FROM MultiSub WHERE MultiSub.OuterId = BatchT.Id) AS S FROM BatchT WHERE Id = 1", db, out SqlFailure? sbf))
        {
            Assert.Null(sbf);
            (PhysicalPlan phys, _) = SelectCursor.ExplainPlan(scalarFailPlan!, db, ResultKind.Snapshot);
            PlanExecutionTracker failTracker = phys.Template.BeginExecution();
            var failOpts = new SqlExecutionOptions { PlanTracker = failTracker };
            using SelectCursor? cur = SelectCursor.Open(scalarFailPlan!, db, ResultKind.Snapshot, null, failOpts, out SqlFailure? sof);
            Assert.Null(cur);
            Assert.NotNull(sof);
            Assert.Equal(3354, sof!.Number);
            Assert.Equal("Failed", failTracker.CaptureSnapshot().CompletionDisposition);
        }

        using (BoundSelect? cancelPlan = BoundSelect.Prepare("SELECT Id, Label FROM BatchT ORDER BY Id", db, out SqlFailure? cbf))
        {
            Assert.Null(cbf);
            (PhysicalPlan phys, _) = SelectCursor.ExplainPlan(cancelPlan!, db, ResultKind.Snapshot);
            PlanExecutionTracker cancelTracker = phys.Template.BeginExecution();
            var cancelOpts = new SqlExecutionOptions { PlanTracker = cancelTracker };
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            using SelectCursor? cur = SelectCursor.Open(cancelPlan!, db, ResultKind.Snapshot, null, cancelOpts, out SqlFailure? cof, cancellationToken: cts.Token);
            Assert.Null(cur);
            Assert.NotNull(cof);
            Assert.Equal(SqlFailureKind.Canceled, cof!.Kind);
            Assert.Equal("Cancelled", cancelTracker.CaptureSnapshot().CompletionDisposition);
        }
    }

    private static long ParseReceiptLong(string receipt, string prefix)
    {
        int start = receipt.IndexOf(prefix, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Receipt '{receipt}' missing '{prefix}'.");
        start += prefix.Length;
        int end = receipt.IndexOf(',', start);
        ReadOnlySpan<char> slice = end >= 0 ? receipt.AsSpan(start, end - start) : receipt.AsSpan(start);
        return long.Parse(slice, System.Globalization.CultureInfo.InvariantCulture);
    }
}
